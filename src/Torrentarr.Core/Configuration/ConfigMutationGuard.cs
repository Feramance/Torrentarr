using System.Collections.Concurrent;
using System.Diagnostics;

namespace Torrentarr.Core.Configuration;

public class ConfigurationBusyException(string message, bool transient = false) : InvalidOperationException(message)
{
    internal bool IsTransient { get; } = transient;
}

public static class ConfigMutationGuard
{
    private enum LeaseKind { Processing, Publication, Mutation, ActionAdmission }
    private sealed class State { public int Readers; public int ActionReaders; public bool Publishing; public bool Writing; public bool CoordinateProcesses; public object Gate { get; } = new(); }
    private sealed class Lease(Action release, string path, LeaseKind kind) : IDisposable
    {
        public string Path { get; } = path;
        public LeaseKind Kind { get; } = kind;
        public bool Disposed { get; private set; }
        public void Dispose() { if (Disposed) return; Disposed = true; release(); }
    }
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly ConcurrentDictionary<string, State> States = new(Paths);
    private static readonly AsyncLocal<Lease?> Owner = new();
    private sealed record ProcessingScope(string Path, ProcessingScope? Previous)
    {
        public bool Disposed { get; set; }
    }
    private static readonly AsyncLocal<ProcessingScope?> Processing = new();
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(100);
    private sealed record ActionScope(string Path, long Revision, string? Component,
        long ComponentRevision, CancellationToken Invalidated);
    private static readonly AsyncLocal<ActionScope?> CurrentAction = new();
    private sealed record DispatchCancellation(CancellationToken Cycle, CancellationToken Lifetime, long? Deadline);
    private static readonly AsyncLocal<DispatchCancellation?> DispatchTokens = new();
    private sealed class ScopeLease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    // Revision cancellation stops new decisions, not a request already admitted to the
    // remote service. Retain the caller's shutdown/deadline cancellation for that request.
    public static IDisposable PreserveDispatchedActions(CancellationToken cycle, CancellationToken lifetime, TimeSpan? timeout = null)
    {
        var previous = DispatchTokens.Value;
        long? deadline = previous?.Deadline;
        if (timeout is { } limit && limit != Timeout.InfiniteTimeSpan)
        {
            var own = Stopwatch.GetTimestamp() + (long)(limit.TotalSeconds * Stopwatch.Frequency);
            deadline = deadline.HasValue ? Math.Min(deadline.Value, own) : own;
        }
        DispatchTokens.Value = new(cycle, lifetime, deadline);
        return new ScopeLease(() => DispatchTokens.Value = previous);
    }

    public static bool HasCycleBudget(TimeSpan duration) => DispatchTokens.Value?.Deadline is not { } deadline
        || deadline - Stopwatch.GetTimestamp() >= duration.TotalSeconds * Stopwatch.Frequency;

    public static CancellationToken DispatchedActionToken(CancellationToken ct) =>
        DispatchTokens.Value is { } tokens && tokens.Cycle == ct ? tokens.Lifetime : ct;

    internal static IDisposable BeginActionScope(string path, long revision, string? component,
        long componentRevision, CancellationToken invalidated)
    {
        var previous = CurrentAction.Value;
        CurrentAction.Value = new(path, revision, component, componentRevision, invalidated);
        return new ScopeLease(() => CurrentAction.Value = previous);
    }

    // The publication lease is cross-process. Hold it only while admitting an action,
    // not while awaiting the remote response. The on-disk revision is authoritative
    // even if the worker has not received its reload notification yet.
    public static IDisposable? EnterActionAdmission(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (CurrentAction.Value is not { } scope) return null;
        var lease = Enter(scope.Path, LeaseKind.ActionAdmission, false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var snapshotPath = Path.Combine(ConfigurationLoader.GetDataDirectoryPath(scope.Path), "active-config.json");
            using var stream = File.OpenRead(snapshotPath);
            using var reader = new Newtonsoft.Json.JsonTextReader(new StreamReader(stream));
            if (scope.Invalidated.IsCancellationRequested || !MatchesPublishedRevision(reader, scope))
                throw new ConfigurationBusyException("Configuration changed before action admission.");
            return lease;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or Newtonsoft.Json.JsonException)
        {
            lease.Dispose();
            throw new ConfigurationBusyException("The current configuration could not be verified before action admission.");
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static bool MatchesPublishedRevision(Newtonsoft.Json.JsonTextReader reader, ActionScope scope)
    {
        // The small header precedes Config in the atomic snapshot. Never parse the full
        // credential-bearing configuration during mutation admission.
        if (!reader.Read() || reader.TokenType != Newtonsoft.Json.JsonToken.StartObject) return false;
        if (!reader.Read() || !Equals(reader.Value, "Revision") || !reader.Read()
            || reader.TokenType != Newtonsoft.Json.JsonToken.Integer) return false;
        var published = Convert.ToInt64(reader.Value);
        if (published == scope.Revision) return true;
        if (published < scope.Revision || scope.Component == null) return false;
        if (!reader.Read() || !Equals(reader.Value, "Components") || !reader.Read()
            || reader.TokenType != Newtonsoft.Json.JsonToken.StartObject) return false;
        var components = Newtonsoft.Json.Linq.JObject.Load(reader);
        return (long?)components.GetValue(scope.Component, StringComparison.OrdinalIgnoreCase)?["Revision"] == scope.ComponentRevision;
    }

    public static T AdmitAction<T>(Func<T> dispatch, CancellationToken ct = default)
    {
        using var admission = EnterActionAdmission(ct);
        return dispatch();
    }

    public static void AdmitAction(Action dispatch, CancellationToken ct = default)
    {
        using var admission = EnterActionAdmission(ct);
        dispatch();
    }

    public static bool IsSharingConflict(IOException error) =>
        (error.HResult & 0xFFFF) is 11 or 32 or 33 or 35;

    public static bool IsRenamePending(string? path = null)
    {
        path ??= ConfigurationLoader.GetDefaultConfigPath();
        if (!File.Exists(path + ".rename-intent-lock")) return false;
        try
        {
            using var intent = OpenIntent(path, exclusive: false);
            return false;
        }
        catch (IOException ex) when (IsSharingConflict(ex)) { return true; }
    }

    private static FileStream OpenIntent(string path, bool exclusive) =>
        new(path + ".rename-intent-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            exclusive ? FileShare.None : FileShare.ReadWrite);

    public static Task<T> RunPublicationAsync<T>(string path, Func<Task<T>> action, CancellationToken ct) =>
        RunAsync(() => EnterPublication(path), action, ct);

    public static Task<T> RunProcessingAsync<T>(string path, Func<Task<T>> action, CancellationToken ct) =>
        RunAsync(() => EnterProcessing(path), action, ct);

    public static async Task<T> RunQueuedRenameAsync<T>(string path, Func<Task<T>> action, CancellationToken ct)
    {
        using var intent = await WaitAsync(() =>
        {
            try { return OpenIntent(path, exclusive: true); }
            catch (IOException ex) when (IsSharingConflict(ex))
            {
                throw new ConfigurationBusyException("Another rename is pending.", transient: true);
            }
        }, ct);
        return await RunAsync(() => EnterMutation(path), action, ct);
    }

    private static async Task<T> RunAsync<T>(Func<IDisposable> acquire, Func<Task<T>> action, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            IDisposable lease;
            try { lease = acquire(); }
            catch (ConfigurationBusyException ex) when (ex.IsTransient)
            {
                await Task.Delay(RetryInterval, ct);
                continue;
            }
            using (lease)
            {
                ct.ThrowIfCancellationRequested();
                return await action();
            }
        }
    }

    private static async Task<FileStream> WaitAsync(Func<FileStream> acquire, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return acquire(); }
            catch (ConfigurationBusyException ex) when (ex.IsTransient) { await Task.Delay(RetryInterval, ct); }
        }
    }

    public static void EnableProcessCoordination(string path)
    {
        var state = States.GetOrAdd(Path.GetFullPath(path), _ => new());
        lock (state.Gate) state.CoordinateProcesses = true;
    }

    public static bool OwnsMutation(string path) => Owner.Value is { Disposed: false, Kind: LeaseKind.Mutation } owner
        && Paths.Equals(owner.Path, Path.GetFullPath(path));

    public static bool OwnsPublication(string path) => Owner.Value is { Disposed: false } owner
        && owner.Kind is LeaseKind.Publication or LeaseKind.Mutation && Paths.Equals(owner.Path, Path.GetFullPath(path));

    public static IDisposable EnterProcessing(string? path = null) => Enter(path, LeaseKind.Processing, false);
    public static IDisposable EnterPublication(string path) => Enter(path, LeaseKind.Publication, false);
    public static IDisposable EnterMutation(string path, bool recovery = false) => Enter(path, LeaseKind.Mutation, recovery);

    private static IDisposable Enter(string? path, LeaseKind kind, bool recovery)
    {
        path = Path.GetFullPath(path ?? ConfigurationLoader.GetDefaultConfigPath());
        var ownsMutation = OwnsMutation(path);
        var ownsPublication = OwnsPublication(path);
        if ((kind == LeaseKind.Publication || kind == LeaseKind.ActionAdmission) && ownsPublication || kind == LeaseKind.Mutation && ownsMutation)
            return new Lease(() => { }, path, kind);
        var state = States.GetOrAdd(path, _ => new());
        FileStream? processingLock = null;
        FileStream? publicationLock = null;
        var previousProcessing = Processing.Value;
        var nestedProcessing = false;
        for (var scope = previousProcessing; scope != null; scope = scope.Previous)
            if (!scope.Disposed && Paths.Equals(scope.Path, path)) { nestedProcessing = true; break; }
        var processingScope = kind == LeaseKind.Processing ? new ProcessingScope(path, previousProcessing) : null;
        lock (state.Gate)
        {
            if (state.Writing && !ownsMutation
                || kind == LeaseKind.Mutation && (state.Readers > 0 || state.Publishing)
                || kind == LeaseKind.Publication && (state.Publishing || state.ActionReaders > 0)
                || kind == LeaseKind.ActionAdmission && state.Publishing)
                throw new ConfigurationBusyException("Configuration is busy. Retry after the current configuration change or exclusive operation completes.", transient: true);
            try
            {
                if (kind != LeaseKind.Processing || state.CoordinateProcesses && !ownsPublication)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var intent = kind == LeaseKind.Processing && !nestedProcessing
                        ? OpenIntent(path, exclusive: false) : null;
                    // Publications share the processing barrier; renames exclude every reader and publisher.
                    processingLock = new FileStream(path + ".write-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                        kind == LeaseKind.Mutation ? FileShare.None : FileShare.ReadWrite);
                    if (kind != LeaseKind.Processing)
                        publicationLock = new FileStream(path + ".publish-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                            kind == LeaseKind.ActionAdmission ? FileShare.ReadWrite : FileShare.None);
                }
                // Check after taking the barrier so a crashed rename cannot leave a journal between the check and acquisition.
                if (!recovery && !ownsPublication && File.Exists(path + ".rename.json"))
                    throw new ConfigurationBusyException("An instance rename requires recovery before processing or configuration changes.");
            }
            catch (IOException ex) when (IsSharingConflict(ex))
            {
                publicationLock?.Dispose();
                processingLock?.Dispose();
                throw new ConfigurationBusyException("Another process is changing configuration or performing an exclusive operation.", transient: true);
            }
            catch
            {
                publicationLock?.Dispose();
                processingLock?.Dispose();
                throw;
            }
            if (kind == LeaseKind.Mutation) state.Writing = true;
            else if (kind == LeaseKind.Publication) state.Publishing = true;
            else
            {
                state.Readers++;
                if (kind == LeaseKind.ActionAdmission) state.ActionReaders++;
            }
        }
        var previous = Owner.Value;
        var lease = new Lease(() =>
        {
            lock (state.Gate)
            {
                if (kind == LeaseKind.Mutation) state.Writing = false;
                else if (kind == LeaseKind.Publication) state.Publishing = false;
                else
                {
                    state.Readers--;
                    if (kind == LeaseKind.ActionAdmission) state.ActionReaders--;
                }
                publicationLock?.Dispose();
                processingLock?.Dispose();
            }
            if (processingScope != null)
            {
                processingScope.Disposed = true;
                Processing.Value = previousProcessing;
            }
            else Owner.Value = previous;
        }, path, kind);
        if (processingScope != null) Processing.Value = processingScope;
        else Owner.Value = lease;
        return lease;
    }

    public static void WriteAtomic(string path, string text)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                using var writer = new StreamWriter(stream, leaveOpen: true);
                writer.Write(text);
                writer.Flush();
                stream.Flush(true);
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, File.Exists(path) ? File.GetUnixFileMode(path)
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (OperatingSystem.IsWindows() && File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

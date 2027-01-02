using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using RestSharp;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Worker identity follows async calls, including calls through shared clients.</summary>
public static class WorkerHistory
{
    private sealed record SourceIdentity(string Server, string? ArrType)
    {
        public static SourceIdentity From(ArrInstanceConfig config) => new(ArrActivityTracking.ServerKey(config), config.Type);
    }
    private sealed record Context(IServiceScopeFactory Scopes, ILogger Logger, string Instance, string Loop, SourceIdentity Identity, bool Host = false);
    private static readonly AsyncLocal<Context?> Current = new();
    private sealed record Subject(string Type, string Id, string Title, string Reason, string RunId);
    private static readonly AsyncLocal<Subject?> CurrentSubject = new();
    internal static IDisposable ForSubject(string type, string id, string title, string reason = "", string runId = "")
    {
        var previous = CurrentSubject.Value;
        CurrentSubject.Value = new(type, id, SafeText(title), SafeText(reason), runId);
        return new Release(() => CurrentSubject.Value = previous);
    }
    private sealed record RemovalAuthorization(string Client, string Hash, TorrentRemovalIntent Intent, bool? RegistrationLossRetirement, bool RegistrationCleanup);
    private static readonly AsyncLocal<RemovalAuthorization?> CurrentRemoval = new();
    internal static IDisposable ForRemoval(TorrentInfo target, TorrentRemovalIntent intent, RemovalDecision? decision, bool registrationCleanup = false)
    {
        var previous = CurrentRemoval.Value;
        CurrentRemoval.Value = new(target.ClientInstanceId, target.Hash, intent, decision?.RegistrationLossRetirement, registrationCleanup);
        return new Release(() => CurrentRemoval.Value = previous);
    }
    private static readonly AsyncLocal<bool> Catalog = new();
    private static readonly AsyncLocal<string?> ProfileOperation = new();
    internal static IDisposable ForProfileOperation(string operation)
    {
        var previous = ProfileOperation.Value;
        ProfileOperation.Value = operation;
        return new Release(() => ProfileOperation.Value = previous);
    }
    private static readonly AsyncLocal<(int? Before, int After)?> Profile = new();
    internal static IDisposable ProfileChange(int? before, int after)
    {
        var previous = Profile.Value;
        Profile.Value = (before, after);
        return new Release(() => Profile.Value = previous);
    }
    internal static IDisposable ObserveCatalog()
    {
        var previous = Catalog.Value;
        Catalog.Value = true;
        return new Release(() => Catalog.Value = previous);
    }
    private sealed record Activity(string Summary, DateTimeOffset At);
    private sealed record Progress(SourceIdentity Identity, Activity? Current, Activity? Last);
    private static readonly ConcurrentDictionary<(string, string), Progress> ProgressByLoop = new();
    public static IDisposable Begin(IServiceScopeFactory scopes, ILogger logger, string instance, string loop, ArrInstanceConfig config)
    {
        var previous = Current.Value;
        var identity = SourceIdentity.From(config);
        Current.Value = new(scopes, logger, instance, loop, identity);
        ProgressByLoop.AddOrUpdate((instance, loop), new Progress(identity, null, null),
            (_, previousProgress) => previousProgress.Identity == identity ? previousProgress : new Progress(identity, null, null));
        return new Release(() => Current.Value = previous);
    }
    internal static IDisposable? BeginHostRemoval(IServiceScopeFactory? scopes, ILogger logger, bool maintenance)
    {
        if (scopes == null || Current.Value != null) return null;
        Current.Value = new(scopes, logger, maintenance ? "Maintenance" : "Torrentarr", maintenance ? "maintenance" : "torrent",
            new SourceIdentity("", null), Host: true);
        return new Release(() => Current.Value = null);
    }
    private sealed class Release(Action release) : IDisposable { public void Dispose() => release(); }

    public static WorkerLoopProgress Describe(string instance, string loop, WorkerLoopProgress progress, ArrInstanceConfig? settings)
    {
        var action = ProgressByLoop.GetValueOrDefault((instance, loop));
        if (settings == null || action?.Identity != SourceIdentity.From(settings)) action = null;
        return progress with
        {
            CurrentAction = action?.Current?.Summary,
            CurrentActionAt = action?.Current?.At,
            LastAction = action?.Last?.Summary,
            LastActionAt = action?.Last?.At
        };
    }

    public static async Task<Dictionary<(string, string), WorkerHistoryEvent>> LastActionsAsync(TorrentarrDbContext db,
        IReadOnlyDictionary<string, ArrInstanceConfig> instances, CancellationToken ct = default)
    {
        var result = new Dictionary<(string, string), WorkerHistoryEvent>();
        foreach (var (instance, settings) in instances)
        {
            var identity = SourceIdentity.From(settings);
            foreach (var loop in new[] { "search", "torrent" })
            {
                var entry = await db.WorkerHistory.AsNoTracking().Where(e => (e.ReconciliationInstance ?? e.Instance) == instance
                        && e.Loop == loop && e.Server == identity.Server && e.ArrType == identity.ArrType)
                    .OrderByDescending(e => e.Id).FirstOrDefaultAsync(ct);
                if (entry != null) result[(instance, loop)] = entry;
            }
        }
        return result;
    }

    public static WorkerLoopProgress? RestoreLast(WorkerLoopProgress? progress, bool alive, string instance, string loop,
        IReadOnlyDictionary<(string, string), WorkerHistoryEvent> last, bool progressSourceCurrent = true)
    {
        if (!progressSourceCurrent && progress != null)
            progress = progress with { CurrentAction = null, CurrentActionAt = null, LastAction = null, LastActionAt = null };
        var entry = last.GetValueOrDefault((instance, loop));
        if (progress == null && entry == null) return null;
        progress ??= new(alive ? "Running" : "Stopped", DateTimeOffset.UtcNow);
        if (entry != null && (progress.LastActionAt == null || entry.Timestamp > progress.LastActionAt))
            progress = progress with { LastAction = entry.Summary, LastActionAt = entry.Timestamp };
        var active = alive && !progress.IsStalled(DateTimeOffset.UtcNow);
        return progress with
        {
            CurrentAction = active ? progress.CurrentAction : null,
            CurrentActionAt = active ? progress.CurrentActionAt : null,
            LastAction = progress.LastAction ?? entry?.Summary,
            LastActionAt = progress.LastActionAt ?? entry?.Timestamp
        };
    }

    internal static bool IsRecording => Current.Value != null;
    internal static IDisposable Active(string summary)
    {
        if (Current.Value is not { Host: false } context) return new Release(() => { });
        var key = (context.Instance, context.Loop);
        var activity = new Activity(DiagnosticText.Safe(summary), DateTimeOffset.UtcNow);
        var existing = ProgressByLoop.GetValueOrDefault(key);
        var previous = existing?.Identity == context.Identity ? existing.Current : null;
        ProgressByLoop.AddOrUpdate(key, new Progress(context.Identity, activity, null),
            (_, value) => value.Identity == context.Identity ? value with { Current = activity } : value);
        return new Release(() => ProgressByLoop.AddOrUpdate(key, new Progress(context.Identity, previous, activity),
            (_, value) => value.Identity == context.Identity ? value with { Current = previous, Last = value.Last ?? activity } : value));
    }

    internal static Task RecordAsync(WorkerHistoryEvent entry) => RecordBatchAsync([entry]);

    internal static async Task RecordBatchAsync(IReadOnlyList<WorkerHistoryEvent> entries)
    {
        if (Current.Value is not { } context || entries.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in entries)
        {
            entry.Instance = context.Instance;
            entry.Loop = context.Loop;
            entry.Server = context.Identity.Server;
            entry.ArrType = context.Identity.ArrType;
            if (context.Host) entry.Source = "host";
            entry.Timestamp = now;
            entry.Summary = SafeText(entry.Summary);
            entry.SubjectId = SafeText(entry.SubjectId);
        }
        try
        {
            using var scope = context.Scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            var issues = scope.ServiceProvider.GetService<IOperationalIssueReporter>();
            foreach (var batch in entries.Chunk(100))
            {
                await SqliteWriteRetry.RunAsync(db, "save worker history", async token =>
                {
                    try
                    {
                        foreach (var entry in batch) entry.Id = 0;
                        db.WorkerHistory.AddRange(batch);
                        return await db.SaveChangesAsync(token);
                    }
                    finally { db.ChangeTracker.Clear(); }
                }, CancellationToken.None, context.Logger, issues, context.Host ? "" : context.Instance,
                    client: context.Host ? batch[0].ClientInstance : "");
            }
            if (!context.Host)
            {
                var activity = new Activity(entries[^1].Summary, now);
                ProgressByLoop.AddOrUpdate((context.Instance, context.Loop), new Progress(context.Identity, null, activity),
                    (_, value) => value.Identity == context.Identity ? value with { Last = activity } : value);
            }
        }
        catch (SqliteWriteBusyException) { }
        catch (Exception ex)
        {
            // An audit failure must never turn an accepted mutation into a retry.
            context.Logger.LogWarning("Worker history unavailable for {Instance}: {ErrorType}", context.Instance, ex.GetType().Name);
        }
    }

    private static string SafeText(string value)
    {
        var safe = DiagnosticText.Safe(value);
        return safe[..Math.Min(500, safe.Length)];
    }

    internal sealed record RequestInfo(string Type, string SubjectType, string SubjectId, string Summary, string Details, string? CommandName = null);
    internal static RequestInfo? DescribeRequest(RestRequest request, string? client = null)
    {
        if (!IsRecording || request.Method is Method.Get or Method.Head or Method.Options) return null;
        var parts = request.Resource.Split('?', '#')[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (client != null)
        {
            if (!parts.Contains("torrents") || parts.Length == 0) return null;
            var operation = parts[^1];
            var type = operation switch
            {
                "delete" => "torrent-removal",
                "add" => "torrent-add",
                "pause" or "stop" => "pause",
                "resume" or "start" => "resume",
                "addTags" or "removeTags" or "createTags" => "tags",
                "addTrackers" or "removeTrackers" => "trackers",
                "setCategory" => "category",
                "recheck" => "recheck",
                _ => "torrent-update"
            };
            var hash = request.Parameters.FirstOrDefault(p => p.Name is "hash" or "hashes")?.Value?.ToString() ?? "";
            var metadata = new Dictionary<string, string>();
            foreach (var parameter in request.Parameters.Where(p => p.Name is "deleteFiles" or "category" or "tags" or "priority" or "ratioLimit" or "seedingTimeLimit" or "inactiveSeedingTimeLimit" or "limit" or "value" or "enable"))
                metadata[parameter.Name!] = SafeText(parameter.Value?.ToString() ?? "");
            if (operation == "delete" && CurrentRemoval.Value is { } removal
                && StringComparer.OrdinalIgnoreCase.Equals(client, removal.Client)
                && StringComparer.OrdinalIgnoreCase.Equals(hash, removal.Hash))
            {
                metadata["intent"] = removal.Intent.ToString();
                if (removal.RegistrationCleanup) metadata["trigger"] = "RegistrationCleanup";
                if (removal.RegistrationLossRetirement is { } registrationLoss)
                    metadata["registrationLossRetirement"] = registrationLoss ? "true" : "false";
            }
            return new(type, "torrent", hash, $"{operation} · {SafeText(hash)}", JsonSerializer.Serialize(metadata));
        }
        if (parts.Length < 3) return null;
        var subject = parts[2];
        if (subject is "history" or "system") return null;
        JObject? body = null;
        try
        {
            var value = request.Parameters.FirstOrDefault(p => p.Type == ParameterType.RequestBody)?.Value;
            if (value != null) body = value is string text ? JObject.Parse(text) : JObject.FromObject(value);
        }
        catch (Exception) { /* Only optional, allowlisted metadata is used. */ }
        var command = body?["name"]?.Value<string>() ?? "";
        var action = subject == "command" ? command.Contains("Search", StringComparison.OrdinalIgnoreCase) ? "search"
                : command.Contains("Import", StringComparison.OrdinalIgnoreCase) || command.Contains("Downloaded", StringComparison.OrdinalIgnoreCase) ? "import" : "command"
            : subject == "queue" ? "queue-removal"
            : subject == "manualimport" ? "import"
            : subject is "movie" or "series" or "episode" or "artist" or "album" or "track" or "author" or "book"
                ? request.Method == Method.Delete ? "delete" : request.Method == Method.Post ? "add" : "update" : "command";
        var id = parts.Length > 3 ? parts[3] : "";
        var details = new JObject();
        foreach (var field in new[] { "movieIds", "episodeIds", "seriesId", "artistId", "albumIds", "authorId", "bookIds", "qualityProfileId", "downloadClientId", "downloadId", "importMode" })
            if (body?[field] is { } token) details[field] = token is JArray array ? new JArray(array.Take(100)) : token.DeepClone();
        if (command == "ManualImport" && body?["files"] is JArray importFiles)
        {
            details["method"] = command;
            details["fileCount"] = importFiles.Count;
            details["downloadId"] = importFiles.FirstOrDefault()?["downloadId"]?.DeepClone();
        }
        foreach (var parameter in request.Parameters.Where(p => p.Name is "blocklist" or "removeFromClient" or "skipRedownload"))
            details[parameter.Name!] = parameter.Value?.ToString();
        if (Profile.Value is { } profile)
        {
            action = "temp-profile";
            details["operation"] = ProfileOperation.Value ?? "change";
            details["previousProfileId"] = profile.Before;
            details["qualityProfileId"] = profile.After;
        }
        var label = subject == "command" ? command : $"{request.Method} {subject} {id}";
        if (CurrentSubject.Value is { } subjectInfo)
        {
            label += " · " + subjectInfo.Title;
            details["reason"] = subjectInfo.Reason;
        }
        if (Profile.Value is { } target) label = $"Profile {ProfileOperation.Value ?? "change"} · {subject} {id} → {target.After}";
        return new(action, subject, id, label, details.ToString(Newtonsoft.Json.Formatting.None), command.Length == 0 ? null : command);
    }

    private static string SafeOperation(RestRequest request)
        => DiagnosticText.Safe($"{request.Method} {request.Resource.Split('?', '#')[0]}");

    // Inventory reads can race a user removing a torrent. Hold only that exact
    // per-hash 404 until the inventory caller verifies absence on the same client.
    private static readonly AsyncLocal<InventoryNotFoundObservation?> InventoryNotFound = new();
    internal sealed class InventoryNotFoundObservation : IDisposable
    {
        private readonly InventoryNotFoundObservation? _previous = InventoryNotFound.Value;
        private readonly string _client, _hash, _resource;
        private FailureDiagnosis? _pending;
        internal InventoryNotFoundObservation(string client, string hash, string resource)
        {
            _client = client; _hash = hash; _resource = resource;
            InventoryNotFound.Value = this;
        }
        internal bool TryDefer(RestRequest request, string? client, FailureDiagnosis failure)
        {
            if (failure.HttpStatus != 404 || request.Method != Method.Get || client != _client
                || request.Resource != _resource || !request.Parameters.Any(p => p.Name == "hash" && p.Value?.ToString() == _hash)) return false;
            _pending = failure;
            return true;
        }
        internal bool HasPendingNotFound => _pending != null;
        internal void ConfirmAbsent() => _pending = null;
        public void Dispose()
        {
            InventoryNotFound.Value = _previous;
            if (_pending is { } failure) ReportDependencyFailure(failure);
        }
    }

    private static void ReportDependencyFailure(FailureDiagnosis failure)
    {
        FailureObservation.Record(failure);
        if (Current.Value == null) Serilog.Log.Warning("Dependency failure: {Dependency}; operation={Operation}; cause={Cause}; HTTP={Status}; transport={Transport}; retryAt={RetryAt}",
            failure.Dependency, failure.Operation, failure.Cause, failure.HttpStatus, failure.TransportStatus, failure.RetryAt);
        (Current.Value?.Logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).LogWarning("Dependency failure: {Dependency}; operation={Operation}; cause={Cause}; confidence={Confidence}; HTTP={Status}; transport={Transport}; retryAt={RetryAt}",
            failure.Dependency, failure.Operation, failure.Cause, failure.Confidence, failure.HttpStatus, failure.TransportStatus, failure.RetryAt);
    }

    internal static async Task<RestResponse> ExecuteAsync(RestRequest request, Func<Task<RestResponse>> execute, string? client = null, CancellationToken ct = default)
    {
        var info = DescribeRequest(request, client);
        var submission = client == null ? ArrActivityTracking.PrepareCommand(request, info?.CommandName) : null;
        using var action = info == null ? null : Active(info.Summary);
        try
        {
            var response = await execute();
            var completedToken = HttpRetryHelper.IsRead(request) ? ct : ConfigMutationGuard.DispatchedActionToken(ct);
            if (!completedToken.IsCancellationRequested && ResponseFailure.Diagnose(response, client == null ? "Arr" : "qBittorrent", SafeOperation(request)) is { } failure)
            {
                if (InventoryNotFound.Value?.TryDefer(request, client, failure) != true) ReportDependencyFailure(failure);
            }
            else if (response.IsSuccessful) FailureObservation.Complete(client == null ? "Arr" : "qBittorrent", SafeOperation(request));
            await RecordResponseAsync(info, response, client ?? "", completedToken.IsCancellationRequested, SafeOperation(request),
                ArrActivityTracking.BindResponse(response, submission));
            return response;
        }
        catch (Exception ex)
        {
            var failure = ex is MutationNotDispatchedException || ex is OperationCanceledException && ct.IsCancellationRequested ? null
                : FailureDiagnostics.FromException(ex, client == null ? "Arr" : "qBittorrent", SafeOperation(request));
            if (failure != null) FailureObservation.Record(failure);
            var details = info == null ? null : JObject.Parse(info.Details);
            if (failure != null && details != null) details["failure"] = JObject.FromObject(failure);
            var subject = info?.Type == "torrent-removal" ? null : CurrentSubject.Value;
            if (info != null) await RecordAsync(new()
            {
                Type = info.Type,
                SubjectType = subject?.Type ?? info.SubjectType,
                SubjectId = subject?.Id ?? info.SubjectId,
                RunId = CurrentSubject.Value?.RunId ?? "",
                Summary = info.Summary,
                Details = details!.ToString(Newtonsoft.Json.Formatting.None),
                Outcome = ex is MutationNotDispatchedException ? "skipped" : "unknown",
                ClientInstance = client ?? ArrActivityTracking.ClientInstance
            });
            throw;
        }
    }

    internal static async Task RecordResponseAsync(RequestInfo? info, RestResponse response, string client = "", bool cancelled = false, string? operation = null, ArrActivityTracking.CommandSubmission? submission = null)
    {
        if (info == null) return;
        int? commandId = null;
        if (info.SubjectType == "command" && response.IsSuccessful)
            commandId = ArrCommandReceipt.ReadId(response.Content);
        var outcome = response.IsSuccessful ? info.SubjectType == "command" ? commandId.HasValue ? "submitted" : "unknown" : "completed"
            : response.ResponseStatus != ResponseStatus.Completed || (int)response.StatusCode == 0 ? "unknown" : "failed";
        if (info.Type == "recheck" && response.IsSuccessful) outcome = "accepted";
        if (info.Type is "torrent-removal" or "recheck" && !response.IsSuccessful)
            outcome = ResponseFailure.IsExplicitMutationRefusal(response) ? "failed" : "unknown";
        if (info.Type == "torrent-add" && response.IsSuccessful && response.Content != "Ok.") outcome = "failed";
        var details = JObject.Parse(info.Details);
        details["httpStatus"] = (int)response.StatusCode;
        if (!cancelled && ResponseFailure.Diagnose(response, client.Length == 0 ? "Arr" : "qBittorrent", operation ?? info.Type) is { } failure)
            details["failure"] = JObject.FromObject(failure);
        if (outcome is "failed" or "unknown") details["responseStatus"] = response.ResponseStatus.ToString();
        // The native deletion target and actual manual-import torrent are authoritative
        // even when a command was invoked from another subject's workflow.
        var subject = info.Type == "torrent-removal" ? null : CurrentSubject.Value;
        var importHash = info.Type == "import" && info.SubjectType == "command" ? ArrActivityTracking.TorrentHash : "";
        await RecordAsync(new()
        {
            Type = info.Type,
            SubjectType = importHash.Length > 0 ? "torrent" : subject?.Type ?? info.SubjectType,
            SubjectId = importHash.Length > 0 ? importHash : subject?.Id ?? info.SubjectId,
            RunId = CurrentSubject.Value?.RunId ?? "",
            Summary = info.Summary,
            Details = details.ToString(Newtonsoft.Json.Formatting.None),
            Outcome = outcome,
            ClientInstance = client.Length > 0 ? client : ArrActivityTracking.ClientInstance,
            CommandId = commandId,
            SubmittedAt = commandId.HasValue ? submission?.SubmittedAt ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : null,
            SubmissionId = commandId.HasValue ? submission?.Id : null,
            CommandName = commandId.HasValue ? submission?.Name : null,
            NativeQueuedAt = commandId.HasValue ? submission?.NativeQueuedAt : null,
            TorrentAddedOn = commandId.HasValue ? submission?.TorrentAddedOn : null,
            ClientEndpointBinding = commandId.HasValue ? submission?.ClientEndpointBinding : null,
            CompletedAt = outcome == "completed" ? DateTimeOffset.UtcNow : null
        });
    }

    private static object? BoundedValue(object? value) => value is string text ? SafeText(text) : value;

    internal static List<WorkerHistoryEvent> CatalogChanges(TorrentarrDbContext db)
    {
        if (!IsRecording || !Catalog.Value) return [];
        var types = new Dictionary<Type, string>
        {
            [typeof(MoviesFilesModel)] = "movie",
            [typeof(SeriesFilesModel)] = "series",
            [typeof(EpisodeFilesModel)] = "episode",
            [typeof(ArtistFilesModel)] = "artist",
            [typeof(AlbumFilesModel)] = "album",
            [typeof(TrackFilesModel)] = "track",
            [typeof(AuthorFilesModel)] = "author",
            [typeof(BookFilesModel)] = "book"
        };
        string[] fields = ["Title", "SeriesTitle", "Name", "Monitored", "Year", "HasFile", "MovieFileId", "EpisodeFileId", "AlbumFileId", "TrackFileId", "BookFileId", "TrackNumber", "Duration", "BookCount", "ArtistTitle", "AuthorTitle", "ForeignAlbumId", "ForeignBookId", "QualityProfileId", "CustomFormatScore", "AirDateUtc", "ReleaseDate", "InCinemas", "DigitalRelease", "PhysicalRelease", "MinimumAvailability", "SeasonNumber", "EpisodeNumber"];
        var events = new List<WorkerHistoryEvent>();
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            if (!types.TryGetValue(entry.Metadata.ClrType, out var type)) continue;
            var instance = entry.Properties.FirstOrDefault(p => p.Metadata.Name == "ArrInstance")?.CurrentValue?.ToString();
            if (instance != Current.Value!.Instance) continue;
            var changes = entry.Properties.Where(p =>
                    (fields.Contains(p.Metadata.Name)
                        || (entry.Metadata.ClrType == typeof(AlbumFilesModel) || entry.Metadata.ClrType == typeof(BookFilesModel))
                            && entry.State == EntityState.Modified
                            && p.Metadata.Name == "Reason" && p.OriginalValue is SonarrSearchScope.FileMetadataUnavailable
                            && p.CurrentValue is string reason && reason != SonarrSearchScope.FileMetadataUnavailable)
                    && (entry.State != EntityState.Modified || !Equals(p.OriginalValue, p.CurrentValue)))
                .ToDictionary(p => p.Metadata.Name, p => new { before = entry.State == EntityState.Added ? null : BoundedValue(p.OriginalValue), after = entry.State == EntityState.Deleted ? null : BoundedValue(p.CurrentValue) });
            if (entry.State == EntityState.Modified && changes.Count == 0) continue;
            var action = entry.State == EntityState.Added ? "add" : entry.State == EntityState.Deleted ? "delete" : "update";
            var id = entry.Properties.FirstOrDefault(p => p.Metadata.Name == "ArrId")?.CurrentValue?.ToString() ?? "";
            var title = entry.Properties.FirstOrDefault(p => p.Metadata.Name is "Title" or "SeriesTitle" or "Name")?.CurrentValue?.ToString() ?? id;
            events.Add(new()
            {
                Type = action,
                Source = "observed",
                SubjectType = type,
                SubjectId = id,
                Summary = $"{type} {action}: {DiagnosticText.Safe(title)}",
                Outcome = "completed",
                Details = JsonSerializer.Serialize(changes)
            });
        }
        return events;
    }
}

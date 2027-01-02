using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static class SharedFileFilterPriorities
{
    internal sealed class State
    {
        public long AddedOn { get; set; }
        public string? EndpointBinding { get; set; }
        public string? ReceiptId { get; set; }
        public List<Entry> Entries { get; set; } = [];
    }
    internal sealed record Entry(int Index, string Name, int Priority, long? Size = null)
    {
        internal bool Matches(TorrentFileRecord file) => Index == file.Index && Name == file.Name
            && (!Size.HasValue || Size == file.Size);

        internal bool LegacyAliasNameMatches(TorrentFileRecord file)
        {
            if (Index != file.Index || !NativeClientPath.TryNormalizeRelative(Name, false, out _)) return false;
            var separator = Name.LastIndexOf('/');
            var parent = separator < 0 ? "" : Name[..separator];
            if (parent == ".unwanted" || parent.EndsWith("/.unwanted", StringComparison.Ordinal)) return false;
            return file.Name == Name.Insert(separator + 1, ".unwanted/");
        }
    }

    internal static State Read(TorrentarrDbContext db, TorrentInfo torrent) => Read(torrent, MaintenancePersistence.ReadRaw(db, Key(torrent)));

    private static State Read(TorrentInfo torrent, string? json)
    {
        var state = json == null ? new State() : JsonConvert.DeserializeObject<State>(json)
            ?? throw new InvalidDataException("Invalid file priority receipt.");
        return state.AddedOn == torrent.AddedOn && torrent.AddedOn > 0
            && state.EndpointBinding == torrent.EndpointBinding
            ? state : new() { AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding };
    }

    private static async Task<bool> SwapAsync(TorrentarrDbContext db, string key, string? before, string? after, CancellationToken ct)
    {
        if (before == after) return MaintenancePersistence.ReadRaw(db, key) == before;
        if (before != null) return await MaintenancePersistence.FinishClaimAsync(db, key, before, after);
        return (await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {after}) ON CONFLICT(Key) DO NOTHING", ct)) == 1;
    }

    private static string Key(TorrentInfo torrent)
        => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, torrent.EndpointBinding == null
            ? "shared-filter-priorities" : "endpoint:" + torrent.EndpointBinding + "|shared-filter-priorities");

    // A null value is a possible native alias without sufficient evidence to restore or classify it.
    internal static async Task<Dictionary<int, string?>> ResolveLegacyAliasesAsync(ITorrentClient client, TorrentInfo torrent,
        IReadOnlyList<Entry> entries, IReadOnlyList<TorrentFileRecord> files, CancellationToken ct)
    {
        if (entries.Count == 0 || !files.Any(file => file.Name.Contains(".unwanted/", StringComparison.Ordinal))) return new();
        var byIndex = files.ToLookup(file => file.Index);
        var candidates = entries.SelectMany(entry => byIndex[entry.Index].Where(entry.LegacyAliasNameMatches)
            .Select(file => (Entry: entry, File: file))).ToArray();
        var aliases = candidates.Select(candidate => candidate.Entry.Index).Distinct().ToDictionary(index => index, _ => (string?)null);
        if (aliases.Count == 0 || torrent.AddedOn <= 0 || !QueueReceiptEndpointScope.Known(torrent.EndpointBinding)
            || !string.Equals(client.Identity?.Type, "qbittorrent", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(client.Identity?.InstanceId, torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)) return aliases;
        // qBittorrent 4.1/4.2 inserts .unwanted before the basename when it drops priority;
        // 4.3 removed that behavior and migrates older file names back on startup.
        if (await ReadVersionAsync(client, ct) is not ({ Major: 4, Minor: 1, Build: >= 0 and <= 9, Revision: -1 }
                or { Major: 4, Minor: 2, Build: >= 0 and <= 5, Revision: -1 }
                or { Major: 4, Minor: 1, Build: 9, Revision: 1 })) return aliases;

        var fileNames = files.ToLookup(file => file.Name, StringComparer.Ordinal);
        var entryNames = entries.ToLookup(entry => entry.Name, StringComparer.Ordinal);
        var entryIndexes = entries.ToLookup(entry => entry.Index);
        foreach (var (entry, file) in candidates)
            if (entry.Priority > 0 && entry.Size == file.Size && entry.LegacyAliasNameMatches(file) && byIndex[entry.Index].Count() == 1
                && entryIndexes[entry.Index].Count() == 1 && fileNames[entry.Name].Count() == 0
                && fileNames[file.Name].Count() == 1 && entryNames[entry.Name].Count() == 1 && entryNames[file.Name].Count() == 0)
                aliases[entry.Index] = entry.Name;
        return aliases;
    }

    private static async Task<Version?> ReadVersionAsync(ITorrentClient client, CancellationToken ct)
    {
        try
        {
            var text = (await client.GetVersionAsync(ct))?.Trim();
            ct.ThrowIfCancellationRequested();
            if (text is { Length: > 0 } && text[0] is 'v' or 'V') text = text[1..];
            return Version.TryParse(text, out var version) && text == version.ToString() ? version : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<bool> HasModernFilePathsAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
        => string.Equals(client.Identity?.Type, "qbittorrent", StringComparison.OrdinalIgnoreCase)
            && string.Equals(client.Identity?.InstanceId, torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
            && await ReadVersionAsync(client, ct) is { Major: 4, Minor: >= 3, Build: >= 0, Revision: -1 }
                or { Major: 5, Build: >= 0, Revision: -1 };

    // Stock 4.1/4.2 applies the full resulting vector, including files absent from the POST.
    private static bool LegacyVectorSafe(IReadOnlyList<TorrentFileRecord> files, int[] targets, int priority,
        IReadOnlyDictionary<int, string?> aliases, bool windows)
    {
        var requested = targets.ToHashSet();
        foreach (var file in files)
        {
            if (!NativeClientPath.TryNormalizeRelative(file.Name, windows, out var name)) return false;
            var separator = name.LastIndexOf('/');
            var parent = separator < 0 ? "" : name[..separator];
            var unwanted = parent == ".unwanted" || parent.EndsWith("/.unwanted", StringComparison.Ordinal);
            var targeted = requested.Contains(file.Index);
            if ((targeted ? priority : file.Priority) == 0)
            {
                // A genuine .unwanted path cannot be safely restored after our own exclusion.
                if (targeted ? unwanted : !unwanted) return false;
            }
            else if (unwanted && (!targeted || !aliases.TryGetValue(file.Index, out var original) || original == null))
                return false;
        }
        return true;
    }

    internal static async Task<bool> ReconcileAsync(TorrentarrDbContext db, ITorrentClient client, TorrentInfo torrent,
        IReadOnlyList<TorrentFileRecord> files, IReadOnlyList<TorrentFileRecord> excluded, Func<bool> configurationCurrent,
        Func<TorrentInfo, Task<bool>>? canExclude, CancellationToken ct,
        Func<TorrentInfo, IReadOnlyDictionary<int, int>, SharedStorageGuard.ProjectionTicket, CancellationToken, Task<bool>>? verifyStorage = null)
    {
        if (!configurationCurrent() || SharedStorageGuard.IsShared(db, torrent) || NativeAliasRecovery.HasUnverified(db, torrent)) return false;
        var key = Key(torrent);
        var receipt = MaintenancePersistence.ReadRaw(db, key);
        var state = Read(torrent, receipt);
        var aliases = await ResolveLegacyAliasesAsync(client, torrent, state.Entries, files, ct);
        var excludedIds = excluded.Select(file => file.Index).ToHashSet();
        var windows = NativeClientPath.IsWindows(torrent.SavePath);
        // One batch per original priority: every mutation gets fresh endpoint/identity/file evidence.
        foreach (var group in state.Entries.Where(entry => !excludedIds.Contains(entry.Index)
            && (!aliases.TryGetValue(entry.Index, out var original) || original == entry.Name)).GroupBy(entry => entry.Priority).ToArray())
        {
            int[] RestoreIndexes(IReadOnlyList<TorrentFileRecord> observed) => observed.Where(file => file.Priority == 0
                && group.Any(entry => entry.Matches(file)
                    || aliases.TryGetValue(entry.Index, out var original) && original == entry.Name && entry.LegacyAliasNameMatches(file)))
                .Select(file => file.Index).ToArray();
            var restore = RestoreIndexes(files);
            var modern = restore.Length > 0 && !LegacyVectorSafe(files, restore, group.Key, aliases, windows)
                && await HasModernFilePathsAsync(client, torrent, ct);
            var current = await ReadVerifiedAsync(client, torrent, files, ct);
            if (current == null || !configurationCurrent() || SharedStorageGuard.IsShared(db, current.Value.Torrent)
                || MaintenancePersistence.ReadRaw(db, key) != receipt) return false;
            restore = RestoreIndexes(current.Value.Files);
            ct.ThrowIfCancellationRequested();
            if (restore.Length > 0)
            {
                if (!modern && !LegacyVectorSafe(current.Value.Files, restore, group.Key, aliases, windows)) return false;
                var projection = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "priority");
                var projectionOutcome = "not-dispatched";
                try
                {
                    if (verifyStorage != null && !await verifyStorage(current.Value.Torrent, restore.ToDictionary(index => index, _ => group.Key), projection, ct)) return false;
                    if (!configurationCurrent() || MaintenancePersistence.ReadRaw(db, key) != receipt || SharedStorageGuard.IsShared(db, current.Value.Torrent)
                        || NativeAliasRecovery.HasUnverified(db, current.Value.Torrent)) return false;
                    using var failure = FailureObservation.Begin();
                    projectionOutcome = "uncertain";
                    if (!await client.SetFilePriorityAsync(torrent.Hash, restore, group.Key, ct))
                    {
                        if (failure.Failure is { } diagnosis && TorrentStateCommands.IsDefinitiveRejection(diagnosis)) projectionOutcome = "rejected";
                        throw PriorityFailure(failure.Failure, "restore");
                    }
                    projectionOutcome = "accepted";
                }
                catch (MutationNotDispatchedException) { projectionOutcome = "not-dispatched"; throw; }
                finally { if (verifyStorage != null) await SharedStorageGuard.FinishProjectionSafelyAsync(db, projection, projectionOutcome); }
            }
            foreach (var entry in group) state.Entries.Remove(entry);
            state.ReceiptId = Guid.NewGuid().ToString("N");
            var next = state.Entries.Count > 0 ? JsonConvert.SerializeObject(state) : null;
            if (!await SwapAsync(db, key, receipt, next, ct)) return false;
            receipt = next;
        }

        if (aliases.Values.Any(name => name == null)) return false;
        if (!excluded.Any(file => file.Priority > 0)) return true;
        var inspected = await ReadVerifiedAsync(client, torrent, files, ct);
        if (inspected == null || inspected.Value.Torrent.SuperSeeding || !configurationCurrent()) return false;
        var targets = inspected.Value.Files.Where(file => excludedIds.Contains(file.Index) && file.Priority > 0)
            .Select(file => new Entry(file.Index, file.Name, file.Priority, file.Size)).ToArray();
        if (targets.Length == 0) return true;
        if (canExclude == null || !await canExclude(inspected.Value.Torrent)) return false;
        var targetIds = targets.Select(file => file.Index).ToArray();
        var legacySafe = LegacyVectorSafe(inspected.Value.Files, targetIds, 0, aliases, windows);
        var modernPaths = !legacySafe && await HasModernFilePathsAsync(client, torrent, ct);
        if (!legacySafe && !modernPaths) return false;
        foreach (var file in targets)
        {
            state.Entries.RemoveAll(entry => entry.Index == file.Index);
            state.Entries.Add(file);
        }
        // Persist the original priority before dispatch so a lost response remains recoverable.
        state.ReceiptId = Guid.NewGuid().ToString("N");
        var staged = JsonConvert.SerializeObject(state);
        if (!await SwapAsync(db, key, receipt, staged, ct)) return false;
        var dispatched = false;
        var excludeProjection = new SharedStorageGuard.ProjectionTicket(state.ReceiptId!, "priority");
        var excludeOutcome = "not-dispatched";
        try
        {
            // Tracker inspection and receipt persistence can outlive the observed target.
            var final = await ReadVerifiedAsync(client, torrent, files, ct, inspected.Value.Torrent);
            if (!StillEligible(final, inspected.Value.Torrent, targets) || !configurationCurrent() || MaintenancePersistence.ReadRaw(db, key) != staged) return false;
            // Tracker acceptance can change while the priority receipt is being persisted.
            // Recheck the final target, also resolving legacy native properties when needed.
            if (verifyStorage != null && !await verifyStorage(final!.Value.Torrent, targetIds.ToDictionary(index => index, _ => 0), excludeProjection, ct)) return false;
            final = await ReadVerifiedAsync(client, torrent, files, ct, inspected.Value.Torrent);
            if (!StillEligible(final, inspected.Value.Torrent, targets) || !configurationCurrent() || MaintenancePersistence.ReadRaw(db, key) != staged) return false;
            if (!await canExclude(final!.Value.Torrent)) return false;
            // The protection callback can itself await network I/O; no file index from its
            // pre-dispatch observation may be applied to a replacement or changed payload.
            var authorized = final.Value.Torrent;
            final = await ReadVerifiedAsync(client, torrent, files, ct, authorized);
            if (!StillEligible(final, authorized, targets) || !configurationCurrent() || SharedStorageGuard.IsShared(db, final!.Value.Torrent)
                || NativeAliasRecovery.HasUnverified(db, final!.Value.Torrent) || MaintenancePersistence.ReadRaw(db, key) != staged
                || !modernPaths && !LegacyVectorSafe(final!.Value.Files, targetIds, 0, aliases, windows)) return false;
            ct.ThrowIfCancellationRequested();
            using var failure = FailureObservation.Begin();
            dispatched = true;
            excludeOutcome = "uncertain";
            var accepted = await client.SetFilePriorityAsync(torrent.Hash, targetIds, 0, ct);
            if (!accepted)
            {
                if (failure.Failure is { } diagnosis && TorrentStateCommands.IsDefinitiveRejection(diagnosis)) { dispatched = false; excludeOutcome = "rejected"; }
                throw PriorityFailure(failure.Failure, "exclude");
            }
            excludeOutcome = "accepted";
            return true;
        }
        catch (RetiredTorrentClientException)
        {
            dispatched = false;
            excludeOutcome = "not-dispatched";
            throw;
        }
        catch (MutationNotDispatchedException)
        {
            dispatched = false;
            excludeOutcome = "not-dispatched";
            return false;
        }
        finally
        {
            if (verifyStorage != null) await SharedStorageGuard.FinishProjectionSafelyAsync(db, excludeProjection, excludeOutcome);
            if (!dispatched)
            {
                await SwapAsync(db, key, staged, receipt, CancellationToken.None);
            }
        }
    }

    private static Exception PriorityFailure(FailureDiagnosis? diagnosis, string operation)
        => diagnosis is { } observed ? new DependencyHttpException(observed)
            : new IOException($"Torrent client did not confirm the requested file priority {operation} action.");

    private static bool StillEligible((TorrentInfo Torrent, List<TorrentFileRecord> Files)? final,
        TorrentInfo authorized, IReadOnlyList<Entry> targets)
    {
        if (final == null) return false;
        var current = final.Value.Torrent;
        return !current.SuperSeeding && (!authorized.HasObservedSuperSeeding || current.HasObservedSuperSeeding)
            && current.Progress == authorized.Progress
            && current.State == authorized.State && current.CompletionOn == authorized.CompletionOn
            && current.LastActivity >= authorized.LastActivity
            && current.ObservedAmountLeft == authorized.ObservedAmountLeft
            && current.ObservedDownloaded == authorized.ObservedDownloaded
            && (!authorized.ObservedUploaded.HasValue || current.ObservedUploaded >= authorized.ObservedUploaded)
            && current.Tags == authorized.Tags
            && double.IsFinite(current.Ratio) && current.Ratio >= authorized.Ratio
            && (authorized.SeedingTime < 0 || current.SeedingTime >= authorized.SeedingTime)
            && (!authorized.IsPrivate.HasValue || current.IsPrivate == authorized.IsPrivate)
            && targets.All(target => final.Value.Files.Any(file => target.Matches(file) && file.Priority == target.Priority));
    }

    private static async Task<(TorrentInfo Torrent, List<TorrentFileRecord> Files)?> ReadVerifiedAsync(
        ITorrentClient client, TorrentInfo expected, IReadOnlyList<TorrentFileRecord> files, CancellationToken ct, TorrentInfo? authorized = null)
    {
        bool VerifiedFiles(TorrentInfo torrent, List<TorrentFileRecord> observed) => TorrentInventoryService.HasUsableFiles(torrent, observed)
            && files.Select(file => (file.Index, file.Name, file.Size)).ToHashSet()
                .SetEquals(observed.Select(file => (file.Index, file.Name, file.Size)));
        var currentFiles = await client.GetTorrentFilesAsync(expected.Hash, ct);
        var current = await ReadTargetAsync(client, expected, ct);
        if (current == null || !VerifiedFiles(current, currentFiles)) return null;
        if (authorized != null && (authorized.IsPrivate.HasValue && !current.IsPrivate.HasValue
            || authorized.SeedingTime >= 0 && current.SeedingTime < 0))
        {
            try { await TrackerObservation.RefreshPropertiesAsync(client, current, ct, readPrivacy: true, readSeedingTime: true); }
            catch (NativeTorrentAbsentException) { return null; }
            currentFiles = await client.GetTorrentFilesAsync(expected.Hash, ct);
            var latest = await ReadTargetAsync(client, expected, ct);
            if (latest == null || !VerifiedFiles(latest, currentFiles)) return null;
            // Legacy inventory can omit these fields; the intervening properties read verified
            // the same addition time, and the final target read still fences replacement.
            latest.IsPrivate ??= current.IsPrivate;
            if (latest.SeedingTime < 0) latest.SeedingTime = current.SeedingTime;
            current = latest;
        }
        return (current, currentFiles);
    }

    private static async Task<TorrentInfo?> ReadTargetAsync(ITorrentClient client, TorrentInfo expected, CancellationToken ct)
    {
        var current = await client.GetTorrentAsync(expected.Hash, ct);
        if (current == null || expected.AddedOn <= 0 || current.AddedOn != expected.AddedOn
            || !current.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)
            || current.EndpointBinding != expected.EndpointBinding || current.Category != expected.Category
            || current.EndpointBinding != null && (!current.HasObservedCategory || client.Capabilities.Tags && !current.HasObservedTags)
            || current.SavePath != expected.SavePath || current.ContentPath != expected.ContentPath
            || current.IsAutomationExcluded()) return null;
        current.ClientInstanceId = expected.ClientInstanceId;
        return current;
    }
}

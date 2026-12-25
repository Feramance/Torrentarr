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
    }

    internal static State Read(TorrentarrDbContext db, TorrentInfo torrent) => Read(torrent, ReadJson(db, Key(torrent)));

    private static State Read(TorrentInfo torrent, string? json)
    {
        var state = json == null ? new State() : JsonConvert.DeserializeObject<State>(json)
            ?? throw new InvalidDataException("Invalid file priority receipt.");
        return state.AddedOn == torrent.AddedOn && torrent.AddedOn > 0
            && state.EndpointBinding == torrent.EndpointBinding
            ? state : new() { AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding };
    }

    private static string? ReadJson(TorrentarrDbContext db, string key) =>
        db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefault();

    private static async Task<bool> SwapAsync(TorrentarrDbContext db, string key, string? before, string? after, CancellationToken ct)
    {
        if (before == after) return ReadJson(db, key) == before;
        if (before != null) return await MaintenancePersistence.FinishClaimAsync(db, key, before, after);
        return (await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {after}) ON CONFLICT(Key) DO NOTHING", ct)) == 1;
    }

    private static string Key(TorrentInfo torrent)
        => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, torrent.EndpointBinding == null
            ? "shared-filter-priorities" : "endpoint:" + torrent.EndpointBinding + "|shared-filter-priorities");

    internal static async Task<bool> ReconcileAsync(TorrentarrDbContext db, ITorrentClient client, TorrentInfo torrent,
        IReadOnlyList<TorrentFileRecord> files, IReadOnlyList<TorrentFileRecord> excluded, Func<bool> configurationCurrent,
        Func<TorrentInfo, Task<bool>>? canExclude, CancellationToken ct)
    {
        if (!configurationCurrent()) return false;
        var key = Key(torrent);
        var receipt = ReadJson(db, key);
        var state = Read(torrent, receipt);
        var excludedIds = excluded.Select(file => file.Index).ToHashSet();
        // One batch per original priority: every mutation gets fresh endpoint/identity/file evidence.
        foreach (var group in state.Entries.Where(entry => !excludedIds.Contains(entry.Index)).GroupBy(entry => entry.Priority).ToArray())
        {
            var current = await ReadVerifiedAsync(client, torrent, files, ct);
            if (current == null || !configurationCurrent() || ReadJson(db, key) != receipt) return false;
            var restore = current.Value.Files.Where(file => file.Priority == 0 && group.Any(entry => entry.Matches(file)))
                .Select(file => file.Index).ToArray();
            if (restore.Length > 0 && !await client.SetFilePriorityAsync(torrent.Hash, restore, group.Key, ct)) return false;
            foreach (var entry in group) state.Entries.Remove(entry);
            state.ReceiptId = Guid.NewGuid().ToString("N");
            var next = state.Entries.Count > 0 ? JsonConvert.SerializeObject(state) : null;
            if (!await SwapAsync(db, key, receipt, next, ct)) return false;
            receipt = next;
        }

        if (!excluded.Any(file => file.Priority > 0)) return true;
        var inspected = await ReadVerifiedAsync(client, torrent, files, ct);
        if (inspected == null || inspected.Value.Torrent.SuperSeeding || !configurationCurrent()) return false;
        var targets = inspected.Value.Files.Where(file => excludedIds.Contains(file.Index) && file.Priority > 0)
            .Select(file => new Entry(file.Index, file.Name, file.Priority, file.Size)).ToArray();
        if (targets.Length == 0) return true;
        if (canExclude == null || !await canExclude(inspected.Value.Torrent)) return false;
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
        try
        {
            // Tracker inspection and receipt persistence can outlive the observed target.
            var final = await ReadVerifiedAsync(client, torrent, files, ct, inspected.Value.Torrent);
            if (!StillEligible(final, inspected.Value.Torrent, targets) || !configurationCurrent() || ReadJson(db, key) != staged) return false;
            // Tracker acceptance can change while the priority receipt is being persisted.
            // Recheck the final target, also resolving legacy native properties when needed.
            if (!await canExclude(final!.Value.Torrent)) return false;
            // The protection callback can itself await network I/O; no file index from its
            // pre-dispatch observation may be applied to a replacement or changed payload.
            var authorized = final.Value.Torrent;
            final = await ReadVerifiedAsync(client, torrent, files, ct, authorized);
            if (!StillEligible(final, authorized, targets) || !configurationCurrent() || ReadJson(db, key) != staged) return false;
            ct.ThrowIfCancellationRequested();
            using var failure = FailureObservation.Begin();
            dispatched = true;
            var accepted = await client.SetFilePriorityAsync(torrent.Hash, targets.Select(file => file.Index).ToArray(), 0, ct);
            if (!accepted && TorrentStateCommands.IsDefinitiveRejection(failure.Failure)) dispatched = false;
            return accepted;
        }
        catch (MutationNotDispatchedException)
        {
            dispatched = false;
            return false;
        }
        finally
        {
            if (!dispatched)
            {
                await SwapAsync(db, key, staged, receipt, CancellationToken.None);
            }
        }
    }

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
            await TrackerObservation.RefreshPropertiesAsync(client, current, ct, readPrivacy: true, readSeedingTime: true);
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

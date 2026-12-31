using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public sealed record TagMigrationResult(string ClientId, int TagsMigrated, int TorrentsUpdated, string? Error = null);

internal static class TorrentTagMigration
{
    private static readonly HashSet<string> AutomationTags = new(StringComparer.OrdinalIgnoreCase)
    {
        TorrentTags.AllowedSeeding, TorrentTags.AllowedStalled, TorrentTags.FreeSpacePaused,
        TorrentTags.HnrActive, TorrentTags.Imported
    };
    internal static bool IsAutomaticTag(string tag) => TorrentTags.IsLegacy(tag) && AutomationTags.Contains(TorrentTags.Canonical(tag));

    internal static async Task<TagMigrationResult> ApplyAsync(string id, ITorrentClient client,
        IReadOnlySet<string> confirmedTags, TorrentarrDbContext db, CancellationToken ct, Action? confirmTarget = null,
        string? scope = null, string? endpointBinding = null, Func<TorrentInfo, bool>? automaticScope = null)
    {
        if (automaticScope != null && !QueueReceiptEndpointScope.Known(endpointBinding))
            return new(id, 0, 0, "Automatic tag migration requires a verified native endpoint.");
        IEnumerable<string> LegacyTags(TorrentInfo torrent) => TorrentTags.Split(torrent.Tags)
            .Where(tag => TorrentTags.IsLegacy(tag) && (automaticScope == null || IsAutomaticTag(tag) && automaticScope(torrent)))
            .Distinct(StringComparer.Ordinal);
        scope ??= TagAssignmentCommands.Scope(id);
        confirmTarget?.Invoke();
        var inventory = await client.GetTagsAsync(ct);
        var torrents = await client.GetTorrentsAsync(cancellationToken: ct);
        var legacy = torrents.SelectMany(LegacyTags).Distinct(StringComparer.Ordinal).ToList();
        if (automaticScope == null && legacy.Any(tag => !confirmedTags.Contains(tag)))
            return new(id, 0, 0, "New legacy tag assignments were found. Review the updated list and retry.");
        if (legacy.Count == 0) return new(id, 0, 0);

        var source = torrents.SelectMany(torrent => LegacyTags(torrent)
            .Select(tag => (Torrent: torrent, Legacy: tag))).ToList();
        if (source.Any(entry => entry.Torrent.Hash.Length is not (40 or 64) || !entry.Torrent.Hash.All(Uri.IsHexDigit)
            || entry.Torrent.AddedOn <= 0))
            return new(id, 0, 0, "qBittorrent returned an invalid torrent identity. Check the client inventory and retry.");

        var destinationByName = inventory.Where(tag => !TorrentTags.IsLegacy(tag))
            .Order(StringComparer.Ordinal).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(tag => tag, StringComparer.OrdinalIgnoreCase);
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var tag in legacy.Order(StringComparer.Ordinal))
        {
            var name = TorrentTags.Canonical(tag);
            if (!destinationByName.TryGetValue(name, out var replacement))
            {
                replacement = name;
                destinationByName.Add(name, name);
                missing.Add(name);
            }
            replacements.Add(tag, replacement);
        }
        if (missing.Count > 0)
        {
            confirmTarget?.Invoke();
            if (!await client.CreateTagsAsync(missing, ct))
                return new(id, 0, 0, "qBittorrent rejected destination tag creation.");
        }

        var updated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var migrated = new HashSet<string>(StringComparer.Ordinal);
        var incomplete = false;
        foreach (var entry in source)
        {
            ct.ThrowIfCancellationRequested();
            confirmTarget?.Invoke();
            var hash = entry.Torrent.Hash;
            var destination = replacements[entry.Legacy];
            var command = await TagAssignmentCommands.TryDispatchAsync(db, scope, client, hash, destination, "migrate", ct, entry.Legacy);
            if (command == null) { incomplete = true; continue; }

            var outcome = "not-dispatched";
            var legacyKey = MaintenancePersistence.Key(id, hash, "tag:" + entry.Legacy.ToUpperInvariant());
            var canonicalKey = MaintenancePersistence.Key(id, hash, "tag:" + destination.ToUpperInvariant());
            string? stagedCanonical = null, previousCanonical = null;
            var keepTransfer = false;
            bool CurrentTarget(TorrentInfo? candidate) => SameTarget(entry.Torrent, candidate, endpointBinding)
                && (automaticScope == null || candidate!.Category == entry.Torrent.Category && automaticScope(candidate));
            try
            {
                var current = await client.GetTorrentAsync(hash, ct);
                if (!CurrentTarget(current)
                    || !TorrentTags.Split(current!.Tags).Contains(entry.Legacy, StringComparer.Ordinal)
                    || !TagAssignmentCommands.IsCurrent(db, command))
                {
                    incomplete = true;
                    continue; // Removed or re-added torrents must not receive stale assignments.
                }

                var destinationCreated = !HasDestination(current!, destination);
                if (destinationCreated)
                {
                    confirmTarget?.Invoke();
                    ct.ThrowIfCancellationRequested();
                    outcome = "uncertain";
                    using var failure = FailureObservation.Begin();
                    if (!await client.AddTagsAsync([hash], [destination], ct))
                    {
                        if (TorrentStateCommands.IsDefinitiveRejection(failure.Failure)) outcome = "rejected";
                        incomplete = true;
                        continue;
                    }
                    updated.Add(hash);
                }
                current = await client.GetTorrentAsync(hash, ct);
                if (!CurrentTarget(current) || !HasDestination(current!, destination))
                {
                    incomplete = true;
                    continue;
                }
                confirmTarget?.Invoke();
                var verifiedTags = TorrentTags.Split(current!.Tags).ToHashSet(StringComparer.Ordinal);
                var legacyEvidence = MaintenancePersistence.ReadRaw(db, legacyKey);
                var ownership = ParseOwnership(legacyEvidence);
                var binding = endpointBinding ?? entry.Torrent.EndpointBinding;
                var ownsLegacy = ownership.Matches(entry.Torrent.AddedOn, binding, entry.Legacy);
                if (destinationCreated && ownsLegacy)
                {
                    previousCanonical = MaintenancePersistence.ReadRaw(db, canonicalKey);
                    // A distinct claim permits rolling back only our own ownership, even if a newer command supersedes it.
                    var transfer = new TagAssignmentReceipt
                    {
                        Owned = true,
                        AddedOn = entry.Torrent.AddedOn,
                        EndpointBinding = binding,
                        Tag = destination,
                        MigrationClaim = command.Receipt.Id
                    };
                    stagedCanonical = JsonConvert.SerializeObject(transfer);
                    if (!await WriteOwnershipAsync(db, canonicalKey, previousCanonical, transfer, legacyKey, legacyEvidence!, command, ct))
                    {
                        incomplete = true;
                        continue;
                    }
                }

                // Ownership access can wait for SQLite. Re-read the same incarnation and exact assignments after those writes.
                if (MaintenancePersistence.ReadRaw(db, legacyKey) != legacyEvidence
                    || stagedCanonical != null && MaintenancePersistence.ReadRaw(db, canonicalKey) != stagedCanonical
                    || !TagAssignmentCommands.IsCurrent(db, command))
                {
                    incomplete = true;
                    continue;
                }
                current = await client.GetTorrentAsync(hash, ct);
                if (!CurrentTarget(current) || !HasDestination(current!, destination)
                    || !verifiedTags.SetEquals(TorrentTags.Split(current!.Tags)))
                {
                    incomplete = true;
                    continue;
                }
                if (!TagAssignmentCommands.IsCurrent(db, command)) { incomplete = true; continue; }
                confirmTarget?.Invoke();
                ct.ThrowIfCancellationRequested();
                keepTransfer = true;

                // Never delete a legacy tag globally: other torrents may acquire it while
                // migration runs. Only remove the assignment whose replacement was verified.
                if (verifiedTags.Contains(entry.Legacy))
                {
                    outcome = "uncertain";
                    using var failure = FailureObservation.Begin();
                    if (!await client.RemoveTagsAsync([hash], [entry.Legacy], ct))
                    {
                        if (TorrentStateCommands.IsDefinitiveRejection(failure.Failure)) outcome = "rejected";
                        incomplete = true;
                        continue;
                    }
                }
                current = await client.GetTorrentAsync(hash, ct);
                if (!CurrentTarget(current) || !HasDestination(current!, destination)
                    || TorrentTags.Split(current!.Tags).Contains(entry.Legacy, StringComparer.Ordinal))
                {
                    incomplete = true;
                    continue;
                }
                confirmTarget?.Invoke();
                if (!TagAssignmentCommands.IsCurrent(db, command)) { incomplete = true; continue; }
                outcome = "confirmed";
                if (ownsLegacy)
                {
                    using var finalizeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    if (!await WriteOwnershipAsync(db, legacyKey, legacyEvidence,
                        new TagAssignmentReceipt { AddedOn = entry.Torrent.AddedOn, EndpointBinding = binding, Tag = entry.Legacy },
                        legacyKey, legacyEvidence!, command, finalizeDeadline.Token))
                    {
                        incomplete = true;
                        continue;
                    }
                }
                migrated.Add(entry.Legacy);
            }
            finally
            {
                try
                {
                    if (stagedCanonical != null && !keepTransfer)
                    {
                        if (db.Database.IsSqlite())
                            await MaintenancePersistence.FinishClaimAsync(db, canonicalKey, stagedCanonical, previousCanonical);
                        else if (MaintenancePersistence.ReadRaw(db, canonicalKey) == stagedCanonical)
                        {
                            if (previousCanonical == null) await MaintenancePersistence.DeleteAsync(db, canonicalKey, CancellationToken.None);
                            else MaintenancePersistence.Write(db, canonicalKey, ParseOwnership(previousCanonical));
                        }
                    }
                }
                finally { await TagAssignmentCommands.RecordOutcomeAsync(db, command, outcome); }
            }
        }

        confirmTarget?.Invoke();
        if ((await client.GetTorrentsAsync(cancellationToken: ct)).Any(t => LegacyTags(t).Any()))
            incomplete = true;
        return new(id, migrated.Count, updated.Count, incomplete ? automaticScope == null
            ? "Some legacy assignments remain unverified. Review the updated list and retry."
            : "Some automatic tag migrations remain unverified; retrying on a later scan." : null);
    }

    private static TagAssignmentReceipt ParseOwnership(string? raw) => raw == null ? new()
        : JsonConvert.DeserializeObject<TagAssignmentReceipt>(raw) ?? throw new InvalidDataException("Invalid tag attribution evidence.");

    private static async Task<bool> WriteOwnershipAsync(TorrentarrDbContext db, string key, string? previous, TagAssignmentReceipt next,
        string legacyKey, string legacyEvidence, TagAssignmentCommands.Dispatch command, CancellationToken ct)
    {
        if (!db.Database.IsSqlite())
        {
            if (MaintenancePersistence.ReadRaw(db, key) != previous || MaintenancePersistence.ReadRaw(db, legacyKey) != legacyEvidence) return false;
            MaintenancePersistence.Write(db, key, next);
            return true;
        }
        var data = JsonConvert.SerializeObject(next);
        var receipt = JsonConvert.SerializeObject(command.Receipt);
        // Both the original ownership and the admitted logical assignment must still be ours; never overwrite newer evidence.
        var changed = previous == null
            ? await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO torrentarr_maintenance_state (Key, Data) SELECT {key}, {data}
                WHERE EXISTS(SELECT 1 FROM torrentarr_maintenance_state WHERE Key={legacyKey} AND Data={legacyEvidence})
                AND EXISTS(SELECT 1 FROM torrentarr_maintenance_state WHERE Key={command.Key} AND Data={receipt})
                ON CONFLICT(Key) DO NOTHING
                """, ct)
            : await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={previous}
                AND EXISTS(SELECT 1 FROM torrentarr_maintenance_state WHERE Key={legacyKey} AND Data={legacyEvidence})
                AND EXISTS(SELECT 1 FROM torrentarr_maintenance_state WHERE Key={command.Key} AND Data={receipt})
                """, ct);
        return changed == 1;
    }

    private static bool SameTarget(TorrentInfo expected, TorrentInfo? current, string? endpointBinding)
        => current != null && string.Equals(current.Hash, expected.Hash, StringComparison.OrdinalIgnoreCase)
            && current.AddedOn == expected.AddedOn
            && (endpointBinding == null || expected.EndpointBinding == null || expected.EndpointBinding == endpointBinding)
            && (current.EndpointBinding ?? endpointBinding) == (expected.EndpointBinding ?? endpointBinding);

    private static bool HasDestination(TorrentInfo torrent, string destination) =>
        TorrentTags.Split(torrent.Tags).Contains(destination, StringComparer.Ordinal);
}

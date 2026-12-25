using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public sealed record TagMigrationResult(string ClientId, int TagsMigrated, int TorrentsUpdated, string? Error = null);

internal static class TorrentTagMigration
{
    internal static async Task<TagMigrationResult> ApplyAsync(string id, ITorrentClient client,
        IReadOnlySet<string> confirmedTags, TorrentarrDbContext db, CancellationToken ct, Action? confirmTarget = null,
        string? scope = null, string? endpointBinding = null)
    {
        scope ??= TagAssignmentCommands.Scope(id);
        confirmTarget?.Invoke();
        var inventory = await client.GetTagsAsync(ct);
        var torrents = await client.GetTorrentsAsync(cancellationToken: ct);
        var legacy = torrents.SelectMany(t => TorrentTags.Split(t.Tags)).Where(TorrentTags.IsLegacy)
            .Distinct(StringComparer.Ordinal).ToList();
        if (legacy.Any(tag => !confirmedTags.Contains(tag)))
            return new(id, 0, 0, "New legacy tag assignments were found. Review the updated list and retry.");
        if (legacy.Count == 0) return new(id, 0, 0);

        var source = torrents.SelectMany(torrent => TorrentTags.Split(torrent.Tags).Where(legacy.Contains)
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
            try
            {
                var current = await client.GetTorrentAsync(hash, ct);
                if (!SameTarget(entry.Torrent, current, endpointBinding)
                    || !TorrentTags.Split(current!.Tags).Contains(entry.Legacy, StringComparer.Ordinal))
                    continue; // Removed or re-added torrents must not receive stale assignments.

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
                if (!SameTarget(entry.Torrent, current, endpointBinding) || !HasDestination(current!, destination))
                {
                    incomplete = true;
                    continue;
                }
                confirmTarget?.Invoke();
                var ownership = MaintenancePersistence.Read<TagOwnership>(db,
                    MaintenancePersistence.Key(id, hash, "tag:" + entry.Legacy.ToUpperInvariant()));
                var binding = endpointBinding ?? entry.Torrent.EndpointBinding;
                var ownsLegacy = ownership.Matches(entry.Torrent.AddedOn, binding, entry.Legacy);
                if (destinationCreated && ownsLegacy)
                    MaintenancePersistence.Write(db, MaintenancePersistence.Key(id, hash, "tag:" + destination.ToUpperInvariant()),
                        new TagOwnership { Owned = true, AddedOn = entry.Torrent.AddedOn, EndpointBinding = binding, Tag = destination });

                // Never delete a legacy tag globally: other torrents may acquire it while
                // migration runs. Only remove the assignment whose replacement was verified.
                if (TorrentTags.Split(current!.Tags).Contains(entry.Legacy, StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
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
                if (!SameTarget(entry.Torrent, current, endpointBinding) || !HasDestination(current!, destination)
                    || TorrentTags.Split(current!.Tags).Contains(entry.Legacy, StringComparer.Ordinal))
                {
                    incomplete = true;
                    continue;
                }
                if (ownsLegacy)
                    MaintenancePersistence.Write(db, MaintenancePersistence.Key(id, hash, "tag:" + entry.Legacy.ToUpperInvariant()),
                        new TagOwnership { AddedOn = entry.Torrent.AddedOn, EndpointBinding = binding, Tag = entry.Legacy });
                outcome = "confirmed";
                migrated.Add(entry.Legacy);
            }
            finally
            {
                await TagAssignmentCommands.RecordOutcomeAsync(db, command, outcome);
            }
        }

        confirmTarget?.Invoke();
        if ((await client.GetTorrentsAsync(cancellationToken: ct)).Any(t => TorrentTags.Split(t.Tags).Any(TorrentTags.IsLegacy)))
            incomplete = true;
        return new(id, migrated.Count, updated.Count, incomplete ? "Some legacy assignments remain unverified. Review the updated list and retry." : null);
    }

    private static bool SameTarget(TorrentInfo expected, TorrentInfo? current, string? endpointBinding)
        => current != null && string.Equals(current.Hash, expected.Hash, StringComparison.OrdinalIgnoreCase)
            && current.AddedOn == expected.AddedOn
            && (endpointBinding == null || expected.EndpointBinding == null || expected.EndpointBinding == endpointBinding)
            && (current.EndpointBinding ?? endpointBinding) == (expected.EndpointBinding ?? endpointBinding);

    private static bool HasDestination(TorrentInfo torrent, string destination) =>
        TorrentTags.Split(torrent.Tags).Contains(destination, StringComparer.Ordinal);
}

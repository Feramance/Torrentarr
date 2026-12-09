using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public sealed record TagMigrationResult(string ClientId, int TagsMigrated, int TorrentsUpdated, string? Error = null);

internal static class TorrentTagMigration
{
    internal static async Task<TagMigrationResult> ApplyAsync(string id, ITorrentClient client,
        IReadOnlySet<string> confirmedTags, TorrentarrDbContext db, CancellationToken ct, Action? confirmTarget = null)
    {
        confirmTarget?.Invoke();
        var inventory = await client.GetTagsAsync(ct);
        var legacy = inventory.Where(TorrentTags.IsLegacy).Distinct(StringComparer.Ordinal).ToList();
        if (legacy.Any(tag => !confirmedTags.Contains(tag)))
            return new(id, 0, 0, "New legacy tags were found. Review the updated list and retry.");
        if (legacy.Count == 0) return new(id, 0, 0);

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

        var torrents = await client.GetTorrentsAsync(cancellationToken: ct);
        var source = torrents.SelectMany(torrent => TorrentTags.Split(torrent.Tags)
            .Where(replacements.ContainsKey)
            .Select(tag => (Torrent: torrent, Legacy: tag, Destination: replacements[tag]))).ToList();

        if (source.Any(entry => entry.Torrent.Hash.Length is not (40 or 64) || !entry.Torrent.Hash.All(Uri.IsHexDigit)))
            return new(id, 0, 0, "qBittorrent returned an invalid torrent hash. Check the client inventory and retry.");

        if (missing.Count > 0)
        {
            confirmTarget?.Invoke();
            if (!await client.CreateTagsAsync(missing, ct))
                return new(id, 0, 0, "qBittorrent rejected destination tag creation.");
        }

        var updates = source.Where(entry => !HasDestination(entry.Torrent, entry.Destination)).ToList();
        foreach (var group in updates.GroupBy(entry => entry.Destination, StringComparer.Ordinal))
        {
            foreach (var hashes in group.Select(entry => entry.Torrent.Hash).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(250))
            {
                confirmTarget?.Invoke();
                if (!await client.AddTagsAsync(hashes.ToList(), [group.Key], ct))
                    return new(id, 0, 0, "qBittorrent rejected a destination tag assignment. Retry to finish migrating.");
            }
        }

        var verifiedTags = await client.GetTagsAsync(ct);
        if (verifiedTags.Any(tag => TorrentTags.IsLegacy(tag) && !replacements.ContainsKey(tag))
            || replacements.Values.Any(tag => !verifiedTags.Contains(tag, StringComparer.Ordinal)))
            return new(id, 0, 0, "The tag inventory changed during migration. Review the updated list and retry.");

        var current = (await client.GetTorrentsAsync(cancellationToken: ct))
            .ToDictionary(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase);
        if (source.Any(entry => current.TryGetValue(entry.Torrent.Hash, out var torrent)
                && torrent.AddedOn == entry.Torrent.AddedOn && !HasDestination(torrent, entry.Destination))
            || current.Values.Any(torrent => TorrentTags.Split(torrent.Tags)
                .Any(tag => TorrentTags.IsLegacy(tag) && (!replacements.TryGetValue(tag, out var destination) || !HasDestination(torrent, destination)))))
            return new(id, 0, 0, "Some torrent assignments could not be verified. Retry to finish migrating.");

        confirmTarget?.Invoke();
        foreach (var entry in updates)
        {
            var torrent = entry.Torrent;
            if (torrent.AddedOn <= 0 || !current.TryGetValue(torrent.Hash, out var observed) || observed.AddedOn != torrent.AddedOn)
                continue;
            var ownership = MaintenancePersistence.Read<TagOwnership>(db,
                MaintenancePersistence.Key(id, torrent.Hash, "tag:" + entry.Legacy.ToUpperInvariant()));
            if (ownership.Owned && ownership.AddedOn == torrent.AddedOn)
                MaintenancePersistence.Write(db, MaintenancePersistence.Key(id, torrent.Hash, "tag:" + entry.Destination.ToUpperInvariant()), ownership);
        }

        confirmTarget?.Invoke();
        if (!await client.DeleteTagsAsync(legacy, ct)
            || (await client.GetTagsAsync(ct)).Any(tag => TorrentTags.IsLegacy(tag)))
            return new(id, 0, 0, "qBittorrent did not confirm removal of all legacy tags. Retry to finish migrating.");
        return new(id, legacy.Count, updates.Select(entry => entry.Torrent.Hash).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    private static bool HasDestination(TorrentInfo torrent, string destination) =>
        TorrentTags.Split(torrent.Tags).Contains(destination, StringComparer.Ordinal);
}

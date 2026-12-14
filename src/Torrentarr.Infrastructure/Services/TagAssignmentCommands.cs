using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

// A receipt represents one logical tag assignment, never an endpoint or torrent lease.
// All writes are atomic compare-and-swap statements; HTTP calls occur outside SQLite transactions.
internal static class TagAssignmentCommands
{
    internal sealed record Receipt(string Id, string Kind, string Tag, string? Legacy, long RecordedAt, string Stage);
    internal sealed record Dispatch(string Key, Receipt Receipt, bool Persisted);

    internal static string Scope(string endpoint) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
    private static string Key(string scope, string hash, string tag) =>
        MaintenancePersistence.Key(scope, hash, "tag-command:" + TorrentTags.Canonical(tag).ToUpperInvariant());

    private static bool Observed(Receipt receipt, TorrentInfo torrent) => receipt.Kind switch
    {
        "add" => TorrentTags.Has(torrent.Tags, receipt.Tag),
        "remove" => !TorrentTags.Has(torrent.Tags, receipt.Tag),
        "migrate" => TorrentTags.Split(torrent.Tags).Contains(receipt.Tag, StringComparer.Ordinal)
            && !TorrentTags.Split(torrent.Tags).Contains(receipt.Legacy, StringComparer.Ordinal),
        _ => false
    };

    internal static async Task<Dispatch?> TryDispatchAsync(TorrentarrDbContext db, string scope, ITorrentClient client,
        string hash, string tag, string kind, CancellationToken ct, string? legacy = null)
    {
        var key = Key(scope, hash, tag);
        var receipt = new Receipt(Guid.NewGuid().ToString("N"), kind, tag, legacy, DateTime.UtcNow.Ticks, "dispatching");
        if (!db.Database.IsSqlite()) return new(key, receipt, false);

        var previousRaw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        if (previousRaw != null)
        {
            var previous = JsonConvert.DeserializeObject<Receipt>(previousRaw)
                ?? throw new InvalidDataException("Invalid tag command evidence.");
            if (previous.Stage != "confirmed")
            {
                // A fresh observation may settle an uncertain outcome. Same-direction
                // idempotent commands can be retried after the request timeout window.
                if (DateTime.UtcNow.Ticks - previous.RecordedAt < TimeSpan.FromSeconds(60).Ticks) return null;
                var current = await client.GetTorrentAsync(hash, ct);
                if (current != null && !Observed(previous, current)
                    && (previous.Kind != kind || previous.Tag != tag || previous.Legacy != legacy)) return null;
            }
        }
        receipt = receipt with { RecordedAt = DateTime.UtcNow.Ticks };
        var data = JsonConvert.SerializeObject(receipt);
        var changed = previousRaw == null
            ? await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data})
                ON CONFLICT(Key) DO NOTHING
                """, ct)
            : await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={previousRaw}
                """, ct);
        return changed == 1 ? new(key, receipt, true) : null;
    }

    internal static async Task ConfirmAsync(TorrentarrDbContext db, Dispatch dispatch, CancellationToken ct)
    {
        if (!dispatch.Persisted) return;
        var old = JsonConvert.SerializeObject(dispatch.Receipt);
        var data = JsonConvert.SerializeObject(dispatch.Receipt with { Stage = "confirmed" });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={dispatch.Key} AND Data={old}
            """, ct);
    }

    internal static async Task<bool> ApplyAsync(TorrentarrDbContext db, string scope, ITorrentClient client,
        List<string> hashes, List<string> tags, bool adding, CancellationToken ct)
    {
        var success = true;
        var ordinary = tags.Where(tag => !TorrentTags.Canonical(tag).StartsWith("torrentarr-", StringComparison.OrdinalIgnoreCase)).ToList();
        if (ordinary.Count > 0)
            success = adding ? await client.AddTagsAsync(hashes, ordinary, ct) : await client.RemoveTagsAsync(hashes, ordinary, ct);

        var managed = tags.Except(ordinary, StringComparer.Ordinal).GroupBy(tag => TorrentTags.Canonical(tag), StringComparer.OrdinalIgnoreCase);
        foreach (var group in managed)
        {
            // A removal of a logical managed tag must also remove any aliases created by
            // an earlier migration. Restrict changes to explicitly requested tag families.
            var names = adding ? group.ToList()
                : (await client.GetTagsAsync(ct)).Where(tag => TorrentTags.Equivalent(tag, group.Key))
                    .Concat(group).Append(group.Key).Distinct(StringComparer.Ordinal).ToList();
            var dispatches = new List<(string Hash, Dispatch Command)>();
            foreach (var hash in hashes.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var command = await TryDispatchAsync(db, scope, client, hash, group.Key, adding ? "add" : "remove", ct);
                if (command == null) success = false;
                else dispatches.Add((hash, command));
            }
            if (dispatches.Count == 0) continue;
            var admitted = dispatches.Select(item => item.Hash).ToList();
            var accepted = adding ? await client.AddTagsAsync(admitted, names, ct) : await client.RemoveTagsAsync(admitted, names, ct);
            if (!accepted) { success = false; continue; }
            foreach (var item in dispatches) await ConfirmAsync(db, item.Command, ct);
        }
        return success;
    }
}

using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

// A receipt represents one logical tag assignment, never an endpoint or torrent lease.
// All writes are atomic compare-and-swap statements; HTTP calls occur outside SQLite transactions.
internal static class TagAssignmentCommands
{
    internal sealed record Receipt(string Id, string Kind, string Tag, string? Legacy, long RecordedAt, string Stage,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Owner = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? ExactRemoval = null);
    internal sealed record Dispatch(string Key, Receipt Receipt, bool Persisted);

    internal static string Scope(string endpoint) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
    private static string Key(string scope, string hash, string tag) =>
        MaintenancePersistence.Key(scope, hash, "tag-command:" + TorrentTags.Canonical(tag).ToUpperInvariant());

    private static bool Observed(Receipt receipt, TorrentInfo torrent) => receipt.Kind switch
    {
        "add" => TorrentTags.Has(torrent.Tags, receipt.Tag),
        "remove" => receipt.ExactRemoval == null ? !TorrentTags.Has(torrent.Tags, receipt.Tag)
            : !TorrentTags.Split(torrent.Tags).Contains(receipt.ExactRemoval, StringComparer.Ordinal),
        "migrate" => TorrentTags.Split(torrent.Tags).Contains(receipt.Tag, StringComparer.Ordinal)
            && !TorrentTags.Split(torrent.Tags).Contains(receipt.Legacy, StringComparer.Ordinal),
        _ => false
    };

    internal static async Task<Dispatch?> TryDispatchAsync(TorrentarrDbContext db, string scope, ITorrentClient client,
        string hash, string tag, string kind, CancellationToken ct, string? legacy = null, string? exactRemoval = null)
    {
        var key = Key(scope, hash, tag);
        var receipt = new Receipt(Guid.NewGuid().ToString("N"), kind, tag, legacy, DateTime.UtcNow.Ticks, "dispatching", TorrentCommandProcessOwner.Id, exactRemoval);
        if (!db.Database.IsSqlite()) return new(key, receipt, false);

        var previousRaw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        if (previousRaw != null)
        {
            var previous = JsonConvert.DeserializeObject<Receipt>(previousRaw)
                ?? throw new InvalidDataException("Invalid tag command evidence.");
            if (previous.Stage is not ("confirmed" or "rejected" or "not-dispatched"))
            {
                // The original transport may retry even when the target is already visible.
                if (previous.Stage != "uncertain"
                    || DateTime.UtcNow.Ticks - previous.RecordedAt < TimeSpan.FromSeconds(60).Ticks) return null;
                var current = await client.GetTorrentAsync(hash, ct);
                if (current != null && !Observed(previous, current)
                    && (previous.Kind != kind || previous.Tag != tag || previous.Legacy != legacy || previous.ExactRemoval != exactRemoval)) return null;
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

    internal static bool IsCurrent(TorrentarrDbContext db, Dispatch dispatch)
        => !dispatch.Persisted || db.MaintenanceState.AsNoTracking().Where(row => row.Key == dispatch.Key)
            .Select(row => row.Data).SingleOrDefault() == JsonConvert.SerializeObject(dispatch.Receipt);

    internal static async Task RecordOutcomeAsync(TorrentarrDbContext db, Dispatch dispatch, string stage)
    {
        if (!dispatch.Persisted) return;
        var old = JsonConvert.SerializeObject(dispatch.Receipt);
        var data = JsonConvert.SerializeObject(dispatch.Receipt with { Stage = stage, RecordedAt = DateTime.UtcNow.Ticks });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={dispatch.Key} AND Data={old}
            """, CancellationToken.None);
    }

    internal static async Task<bool> ApplyAsync(TorrentarrDbContext db, string scope, ITorrentClient client,
        List<string> hashes, List<string> tags, bool adding, CancellationToken ct, Func<Task<bool>>? canDispatch = null, bool exactRemoval = false)
    {
        var success = true;
        var ordinary = tags.Where(tag => !TorrentTags.Canonical(tag).StartsWith("torrentarr-", StringComparison.OrdinalIgnoreCase)).ToList();
        if (ordinary.Count > 0)
            success = (canDispatch == null || await canDispatch())
                && (adding ? await client.AddTagsAsync(hashes, ordinary, ct) : await client.RemoveTagsAsync(hashes, ordinary, ct));

        var managed = tags.Except(ordinary, StringComparer.Ordinal).GroupBy(tag => TorrentTags.Canonical(tag), StringComparer.OrdinalIgnoreCase);
        foreach (var group in managed)
        {
            // Logical removal normally includes aliases, but a rollback owns only the exact assignment it made.
            var exactName = !adding && exactRemoval ? group.Single() : null;
            var names = adding || exactName != null ? group.ToList()
                : (await client.GetTagsAsync(ct)).Where(tag => TorrentTags.Equivalent(tag, group.Key))
                    .Concat(group).Append(group.Key).Distinct(StringComparer.Ordinal).ToList();
            var dispatches = new List<(string Hash, Dispatch Command)>();
            var outcome = "not-dispatched";
            try
            {
                foreach (var hash in hashes.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var command = await TryDispatchAsync(db, scope, client, hash, group.Key, adding ? "add" : "remove", ct, exactRemoval: exactName);
                    if (command == null) success = false;
                    else dispatches.Add((hash, command));
                }
                if (dispatches.Count == 0) continue;
                if (canDispatch != null && !await canDispatch()) { success = false; continue; }
                if (ct.IsCancellationRequested) throw new MutationNotDispatchedException("Tag assignment was cancelled before dispatch.");
                var admitted = dispatches.Select(item => item.Hash).ToList();
                outcome = "uncertain";
                bool accepted;
                FailureDiagnosis? diagnosis;
                using (var failure = FailureObservation.Begin())
                {
                    accepted = adding ? await client.AddTagsAsync(admitted, names, ct) : await client.RemoveTagsAsync(admitted, names, ct);
                    diagnosis = failure.Failure;
                }
                if (accepted) outcome = "confirmed";
                else
                {
                    if (diagnosis != null && TorrentStateCommands.IsDefinitiveRejection(diagnosis)) outcome = "rejected";
                    if (diagnosis != null) FailureObservation.Record(diagnosis);
                }
                success &= accepted;
            }
            catch (MutationNotDispatchedException)
            {
                outcome = "not-dispatched";
                throw;
            }
            finally
            {
                foreach (var item in dispatches)
                    await RecordOutcomeAsync(db, item.Command, outcome);
            }
        }
        return success;
    }
}

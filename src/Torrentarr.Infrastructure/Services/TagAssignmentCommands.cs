using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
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

    private sealed record Completion(string Original, string Outcome);
    private sealed class PendingSet : ConcurrentDictionary<(string Database, string Key, string Id), Completion> { }
    // Store only outstanding receipts, not an empty dictionary for every file path ever opened.
    private static readonly PendingSet SharedPending = new();
    private static readonly ConditionalWeakTable<DbConnection, PendingSet> PrivatePending = new();

    private static (PendingSet Pending, string Database) PendingFor(TorrentarrDbContext db)
    {
        var connection = db.Database.GetDbConnection();
        var settings = new SqliteConnectionStringBuilder(connection.ConnectionString);
        if (settings.Mode == SqliteOpenMode.Memory && settings.Cache == SqliteCacheMode.Shared
            && settings.DataSource is not ("" or ":memory:"))
            return (SharedPending, "memory:" + settings.DataSource);
        // Unnamed/private SQLite databases are connection-local, never just a shared ":memory:" key.
        if (settings.Mode == SqliteOpenMode.Memory || settings.DataSource is "" or ":memory:")
            return (PrivatePending.GetValue(connection, _ => new()), "");
        return (SharedPending, "file:" + Path.GetFullPath(settings.DataSource));
    }

    private static void RememberOutcome(PendingSet pending, string database, Dispatch dispatch, string stage)
    {
        if (!dispatch.Persisted) return;
        pending.TryAdd((database, dispatch.Key, dispatch.Receipt.Id), new(JsonConvert.SerializeObject(dispatch.Receipt),
            JsonConvert.SerializeObject(dispatch.Receipt with { Stage = stage, RecordedAt = DateTime.UtcNow.Ticks })));
    }

    // Only the process that completed the transport has this proof. A failed
    // write must leave the durable dispatching hold in place, not allow replay.
    // After a process exit, the existing owner sweep conservatively marks it uncertain.
    internal static Task FlushPendingAsync(TorrentarrDbContext db, CancellationToken ct)
        => FlushPendingAsync(db, ct, null, null);

    private static async Task FlushPendingAsync(TorrentarrDbContext db, CancellationToken ct,
        string? commandKey, IReadOnlySet<string>? receiptIds)
    {
        if (!db.Database.IsSqlite()) return;
        var (pending, database) = PendingFor(db);
        if (pending.IsEmpty) return;
        var entries = pending.Where(entry => entry.Key.Database == database
            && (commandKey == null || entry.Key.Key == commandKey)
            && (receiptIds == null || receiptIds.Contains(entry.Key.Id))).ToArray();
        if (entries.Length == 0) return;
        var failures = new Dictionary<(string Database, string Key, string Id), Exception>();
        try
        {
            await SqliteWriteRetry.RunAsync(db, "persist tag command outcomes", async token =>
            {
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (failures.ContainsKey(entry.Key) || !pending.TryGetValue(entry.Key, out var saved) || saved != entry.Value) continue;
                    try
                    {
                        await db.Database.ExecuteSqlInterpolatedAsync($"""
                            UPDATE torrentarr_maintenance_state SET Data={entry.Value.Outcome}
                            WHERE Key={entry.Key.Key} AND Data={entry.Value.Original}
                            """, token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException
                        && SqliteWriteRetry.FindSqlite(ex) is not { SqliteErrorCode: 5 or 6 })
                    {
                        // A specific broken receipt must not prevent siblings being settled.
                        failures.Add(entry.Key, ex);
                        continue;
                    }
                    // Zero affected rows means the original receipt no longer exists;
                    // never overwrite newer evidence or keep retrying a superseded CAS.
                    pending.TryRemove(entry);
                }
                return true;
            }, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // The bounded persistence attempt can expire without cancelling its caller.
            // Keep the remaining receipts and treat this as incomplete database work.
            throw new IOException("Tag command outcomes could not be persisted within the retry budget.", ex);
        }
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures.Values.Single()).Throw();
        if (failures.Count > 1) throw new AggregateException(failures.Values);
    }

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
        string hash, string tag, string kind, CancellationToken ct, string? legacy = null, string? exactRemoval = null,
        Action? onAdmissionDeferred = null)
    {
        var key = Key(scope, hash, tag);
        var receipt = new Receipt(Guid.NewGuid().ToString("N"), kind, tag, legacy, DateTime.UtcNow.Ticks, "dispatching", TorrentCommandProcessLease.Id, exactRemoval);
        if (!db.Database.IsSqlite()) return new(key, receipt, false);
        // Only this logical assignment can block its admission. A failed
        // completion for another item is retried by the regular sweep.
        await FlushPendingAsync(db, ct, key, null);

        var previousRaw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        if (previousRaw != null)
        {
            var previous = JsonConvert.DeserializeObject<Receipt>(previousRaw)
                ?? throw new InvalidDataException("Invalid tag command evidence.");
            if (previous.Stage is not ("confirmed" or "rejected" or "not-dispatched"))
            {
                // The original transport may retry even when the target is already visible.
                var now = DateTime.UtcNow.Ticks;
                if (previous.Stage != "uncertain" || now - previous.RecordedAt < TimeSpan.FromSeconds(60).Ticks)
                {
                    // A recent, well-formed outstanding receipt is routine reconciliation, not a
                    // refused tag assignment. Old or malformed holds remain visible as failures.
                    if (previous.RecordedAt > 0 && previous.RecordedAt <= now
                        && Guid.TryParseExact(previous.Id, "N", out _) && TorrentTags.Equivalent(previous.Tag, tag)
                        && previous.Kind is "add" or "remove" or "migrate"
                        && (previous.Stage == "uncertain" && now - previous.RecordedAt < TimeSpan.FromSeconds(60).Ticks
                            || previous.Stage == "dispatching" && Guid.TryParseExact(previous.Owner, "N", out _)
                                && now - previous.RecordedAt < TimeSpan.FromMinutes(2).Ticks))
                        onAdmissionDeferred?.Invoke();
                    return null;
                }
                var current = await client.GetTorrentAsync(hash, ct);
                if (current != null && !Observed(previous, current)
                    && (previous.Kind != kind || previous.Tag != tag || previous.Legacy != legacy || previous.ExactRemoval != exactRemoval)) return null;
            }
        }
        receipt = receipt with { RecordedAt = DateTime.UtcNow.Ticks };
        var data = JsonConvert.SerializeObject(receipt);
        var command = new Dispatch(key, receipt, true);
        try
        {
            var changed = previousRaw == null
                ? await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data})
                    ON CONFLICT(Key) DO NOTHING
                    """, ct)
                : await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={previousRaw}
                    """, ct);
            if (changed == 1) return command;
            onAdmissionDeferred?.Invoke(); // another writer changed the exact receipt; re-observe next cycle
            return null;
        }
        catch
        {
            // The claim could have committed before the local acknowledgement was
            // lost, but no caller received a command and no transport was invoked.
            var (pending, database) = PendingFor(db);
            RememberOutcome(pending, database, command, "not-dispatched");
            throw;
        }
    }

    internal static bool IsCurrent(TorrentarrDbContext db, Dispatch dispatch)
        => !dispatch.Persisted || db.MaintenanceState.AsNoTracking().Where(row => row.Key == dispatch.Key)
            .Select(row => row.Data).SingleOrDefault() == JsonConvert.SerializeObject(dispatch.Receipt);

    internal static Task RecordOutcomeAsync(TorrentarrDbContext db, Dispatch dispatch, string stage)
        => RecordOutcomesAsync(db, [dispatch], stage);

    private static async Task RecordOutcomesAsync(TorrentarrDbContext db, IEnumerable<Dispatch> dispatches, string stage)
    {
        if (!db.Database.IsSqlite()) return;
        var (pending, database) = PendingFor(db);
        // Remember the entire batch before any DB write can fail. Every member
        // is independently guarded by its exact original durable receipt.
        var recorded = new HashSet<string>();
        foreach (var dispatch in dispatches)
        {
            if (!dispatch.Persisted) continue;
            RememberOutcome(pending, database, dispatch, stage);
            recorded.Add(dispatch.Receipt.Id);
        }
        if (recorded.Count > 0) await FlushPendingAsync(db, CancellationToken.None, null, recorded);
    }

    internal static async Task<bool> ApplyAsync(TorrentarrDbContext db, string scope, ITorrentClient client,
        List<string> hashes, List<string> tags, bool adding, CancellationToken ct, Func<Task<bool>>? canDispatch = null, bool exactRemoval = false,
        Action? onAdmissionDeferred = null)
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
                    var command = await TryDispatchAsync(db, scope, client, hash, group.Key, adding ? "add" : "remove", ct, exactRemoval: exactName, onAdmissionDeferred: onAdmissionDeferred);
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
                await RecordOutcomesAsync(db, dispatches.Select(item => item.Command), outcome);
            }
        }
        return success;
    }
}

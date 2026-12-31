using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

// Only the active coordination gates live in memory. Pacing and refusal evidence survives worker restarts.
public sealed class SearchSubmissionTiming
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    internal SemaphoreSlim Gate(string instance) => _gates.GetOrAdd(instance, _ => new(1, 1));
    internal const string CadenceKind = "search-cadence:v1";
    internal const string RejectionKind = "search-rejection:v1:";
    private const string RejectionSeparator = "||" + RejectionKind;
    private sealed record Cadence(long LastAtTicks, Guid? Pending, string? Owner);
    internal readonly record struct CandidateScope(string Instance, string Server, string Command, string Subject);
    private sealed record Rejection(string Server, string Command, string Subject, long UntilTicks);
    internal const int RejectionLimit = 2048;

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string CadenceKey(string instance) => MaintenancePersistence.Key(instance, "", CadenceKind);
    private static string RejectionKey(CandidateScope scope) => MaintenancePersistence.Key(scope.Instance, "", RejectionKind + Digest(JsonConvert.SerializeObject(new { scope.Server, scope.Command, scope.Subject })));
    private static Cadence Parse(string? raw)
    {
        if (raw == null) return new(0, null, null);
        using var document = System.Text.Json.JsonDocument.Parse(raw);
        var root = document.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object || root.EnumerateObject().Select(property => property.Name)
            .Order(StringComparer.Ordinal).SequenceEqual(new[] { "LastAtTicks", "Owner", "Pending" }) == false
            || root.GetProperty("LastAtTicks").ValueKind != System.Text.Json.JsonValueKind.Number
            || !root.GetProperty("LastAtTicks").TryGetInt64(out _)
            || root.GetProperty("Pending").ValueKind is not (System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Null)
            || root.GetProperty("Owner").ValueKind is not (System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Null))
            throw new InvalidDataException("Invalid persisted search submission timing; refusing to discard pacing evidence.");
        return JsonConvert.DeserializeObject<Cadence>(raw) is { } state && state.LastAtTicks is >= 0 and <= 3155378975999999999L
            && (state.Pending == null && state.Owner == null || state.Pending is { } id && id != Guid.Empty
                && (state.Owner == SearchPredispatchOwnership.ExitedOwner || Guid.TryParseExact(state.Owner, "N", out var owner) && owner != Guid.Empty))
                ? state : throw new InvalidDataException("Invalid persisted search submission timing; refusing to discard pacing evidence.");
    }

    private static async Task<bool> CompareExchangeAsync(TorrentarrDbContext db, string key, string? expected, string next, CancellationToken ct)
    {
        if (db.Database.IsSqlite()) return (expected == null
            ? await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {next}) ON CONFLICT(Key) DO NOTHING", ct)
            : await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={key} AND Data={expected}", ct)) == 1;
        if (MaintenancePersistence.ReadRaw(db, key) != expected) return false;
        var row = db.MaintenanceState.Find(key);
        if (row == null) { row = new() { Key = key, Data = next }; db.MaintenanceState.Add(row); } else row.Data = next;
        db.SaveChanges();
        db.Entry(row).State = EntityState.Detached;
        return true;
    }

    internal async Task<TimeSpan> RemainingDelayAsync(TorrentarrDbContext db, string instance, DateTimeOffset now, TimeSpan interval, CancellationToken ct)
    {
        var key = CadenceKey(instance);
        var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct);
        var state = Parse(raw);
        if (state.Pending is Guid id)
        {
            // Lost final acknowledgement after a potential POST: wait one complete interval
            // from recovery, only after the previous executing scope is proved inactive.
            if (!SearchPredispatchOwnership.CanTakeOver(id, state.Owner)) throw new IOException("Search submission timing is still owned by an active or unverified scope.");
            state = new(Math.Max(state.LastAtTicks, now.UtcTicks), null, null);
            if (!await CompareExchangeAsync(db, key, raw, JsonConvert.SerializeObject(state), ct)) throw new IOException("Search submission timing changed during recovery.");
        }
        if (state.LastAtTicks == 0) return TimeSpan.Zero;
        var remaining = new DateTimeOffset(state.LastAtTicks, TimeSpan.Zero) + interval - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    internal sealed record Reservation(string Key, string Raw, long LastAtTicks);
    internal async Task<Reservation> ReserveAsync(TorrentarrDbContext db, string instance, Guid id, DateTimeOffset now, TimeSpan interval, CancellationToken ct)
    {
        var key = CadenceKey(instance);
        var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct);
        var prior = Parse(raw);
        if (prior.Pending != null) throw new IOException("Another search submission has unresolved pacing evidence.");
        if (prior.LastAtTicks != 0 && new DateTimeOffset(prior.LastAtTicks, TimeSpan.Zero) + interval > now)
            throw new IOException("Another search submission renewed the pacing interval before dispatch.");
        var next = JsonConvert.SerializeObject(new Cadence(prior.LastAtTicks, id, SearchPredispatchOwnership.CurrentOwner));
        if (!await CompareExchangeAsync(db, key, raw, next, ct)) throw new IOException("Search submission timing changed before dispatch.");
        return new(key, next, prior.LastAtTicks);
    }

    internal async Task CompleteAsync(TorrentarrDbContext db, Reservation reservation, DateTimeOffset completedAt, bool charge)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var next = JsonConvert.SerializeObject(new Cadence(charge ? Math.Max(reservation.LastAtTicks, completedAt.UtcTicks) : reservation.LastAtTicks, null, null));
        if (!await CompareExchangeAsync(db, reservation.Key, reservation.Raw, next, timeout.Token)) throw new IOException("Search submission timing reservation changed before completion.");
    }

    internal static async Task<int> MarkRecoverableAsync(TorrentarrDbContext db, string? owner, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || string.IsNullOrEmpty(owner)) return 0;
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith("||" + CadenceKind))
            .Select(row => new { row.Key, row.Data }).ToListAsync(ct);
        var changed = 0;
        foreach (var row in rows)
        {
            Cadence state; try { state = Parse(row.Data); } catch (Exception ex) when (ex is JsonException or System.Text.Json.JsonException or InvalidDataException) { continue; }
            if (state.Pending == null || state.Owner != owner) continue;
            if (await CompareExchangeAsync(db, row.Key, row.Data, JsonConvert.SerializeObject(state with { Owner = SearchPredispatchOwnership.ExitedOwner }), ct)) changed++;
        }
        return changed;
    }

    // A standalone SQLite backup has no process-owner leases. Only the unpublished copy
    // is marked recoverable for cadence. Candidate-specific dispatch authority is
    // handled separately by SearchPredispatchOwnership.NormalizeBackupAsync.
    internal static async Task NormalizeBackupAsync(SqliteConnection backup, CancellationToken ct)
    {
        var rows = new List<(string Key, string Data)>();
        await using (var read = backup.CreateCommand())
        {
            read.CommandText = "SELECT Key, Data FROM torrentarr_maintenance_state WHERE Key LIKE '%||search-cadence:v1'";
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetString(0), reader.GetString(1)));
        }
        foreach (var row in rows)
        {
            Cadence state; try { state = Parse(row.Data); }
            catch (Exception ex) when (ex is JsonException or System.Text.Json.JsonException or InvalidDataException) { continue; }
            if (state.Pending == null || state.Owner == SearchPredispatchOwnership.ExitedOwner) continue;
            await using var update = backup.CreateCommand();
            update.CommandText = "UPDATE torrentarr_maintenance_state SET Data=$next WHERE Key=$key AND Data=$original";
            update.Parameters.AddWithValue("$next", JsonConvert.SerializeObject(state with { Owner = SearchPredispatchOwnership.ExitedOwner }));
            update.Parameters.AddWithValue("$key", row.Key); update.Parameters.AddWithValue("$original", row.Data);
            await update.ExecuteNonQueryAsync(ct);
        }
    }

    private static (CandidateScope Scope, long UntilTicks)? ParseRejection(string key, string raw)
    {
        try
        {
            var separator = key.IndexOf(RejectionSeparator, StringComparison.Ordinal);
            if (separator <= 0 || JsonConvert.DeserializeObject<Rejection>(raw) is not { } value || value.UntilTicks is <= 0 or > 3155378975999999999L) return null;
            var scope = new CandidateScope(key[..separator], value.Server, value.Command, value.Subject);
            return RejectionKey(scope) == key ? (scope, value.UntilTicks) : null;
        }
        catch (JsonException) { return null; }
    }

    internal async Task<HashSet<CandidateScope>> RejectedAsync(TorrentarrDbContext db, string instance, CancellationToken ct)
    {
        var prefix = instance.ToUpperInvariant() + RejectionSeparator;
        var result = new HashSet<CandidateScope>();
        await foreach (var row in db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix))
            .Select(row => new { row.Key, row.Data }).AsAsyncEnumerable().WithCancellation(ct))
            if (ParseRejection(row.Key, row.Data) is { } rejection) result.Add(rejection.Scope);
        return result;
    }

    internal async Task<bool> RejectionCoolingDownAsync(TorrentarrDbContext db, CandidateScope scope, DateTimeOffset now, CancellationToken ct)
    {
        var key = RejectionKey(scope);
        var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct);
        return raw != null && ParseRejection(key, raw) is { } state && now.UtcTicks < state.UntilTicks;
    }

    internal async Task RememberRejectionAsync(TorrentarrDbContext db, CandidateScope scope, DateTimeOffset now, int tickSeconds, CancellationToken ct)
    {
        var key = RejectionKey(scope);
        var state = new Rejection(scope.Server, scope.Command, scope.Subject, now.AddSeconds(Math.Max(900L, 2L * tickSeconds)).UtcTicks);
        var prefix = scope.Instance.ToUpperInvariant() + RejectionSeparator;
        if (db.Database.IsSqlite())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key == key, ct)
                && await db.MaintenanceState.AsNoTracking().CountAsync(row => row.Key.StartsWith(prefix), ct) >= RejectionLimit)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE FROM torrentarr_maintenance_state WHERE Key IN (
                        SELECT Key FROM torrentarr_maintenance_state WHERE substr(Key,1,length({prefix}))={prefix}
                        ORDER BY CASE WHEN json_valid(Data) THEN json_extract(Data,'$.UntilTicks') END, Key LIMIT 1)
                    """, ct);
            var data = JsonConvert.SerializeObject(state);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data", ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            var rows = db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix)).ToArray();
            if (rows.Length >= RejectionLimit && !rows.Any(row => row.Key == key))
            {
                var oldest = rows.OrderBy(row => ParseRejection(row.Key, row.Data)?.UntilTicks ?? 0).ThenBy(row => row.Key).First();
                await MaintenancePersistence.DeleteAsync(db, oldest.Key, ct);
            }
            MaintenancePersistence.Write(db, key, state);
        }
    }

    internal Task ClearRejectionAsync(TorrentarrDbContext db, CandidateScope scope, CancellationToken ct) => MaintenancePersistence.DeleteAsync(db, RejectionKey(scope), ct);
}

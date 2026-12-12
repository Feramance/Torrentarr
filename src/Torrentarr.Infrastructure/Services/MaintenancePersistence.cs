using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static class MaintenancePersistence
{
    public static string Key(string client, string hash, string kind) => $"{client.ToUpperInvariant()}|{hash.ToUpperInvariant()}|{kind}";
    public static T Read<T>(TorrentarrDbContext db, string key) where T : new()
    {
        var json = db.MaintenanceState.AsNoTracking().Where(s => s.Key == key).Select(s => s.Data).FirstOrDefault();
        return json == null ? new() : JsonConvert.DeserializeObject<T>(json) ?? throw new InvalidDataException("Invalid maintenance state; refusing to discard protection evidence.");
    }
    public static void Write<T>(TorrentarrDbContext db, string key, T state)
    {
        var json = JsonConvert.SerializeObject(state);
        if (!db.Database.IsRelational())
        {
            var record = db.MaintenanceState.Find(key);
            if (record == null) db.MaintenanceState.Add(new() { Key = key, Data = json });
            else record.Data = json;
            db.SaveChanges(); return;
        }
        db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {json}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data");
    }
    public static async Task DeleteAsync(TorrentarrDbContext db, string key, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            var record = await db.MaintenanceState.FindAsync([key], ct);
            if (record != null) { db.MaintenanceState.Remove(record); await db.SaveChangesAsync(ct); }
            return;
        }
        // Raw delete stays idempotent when another worker clears the same row concurrently.
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key = {key}", ct);
    }

    internal const int TrackerObservationBatchSize = 32;

    internal static Task UpdateTrackerIssueAsync(TorrentarrDbContext db, string key, TorrentAutomationIssue? issue,
        DateTimeOffset observedAt, CancellationToken ct)
        => UpdateTrackerIssuesAsync(db, [new(key, issue, observedAt)], ct);

    internal static async Task UpdateTrackerIssuesAsync(TorrentarrDbContext db,
        IReadOnlyList<TrackerIssueObservation> observations, CancellationToken ct)
    {
        if (observations.Count == 0) return;
        if (!db.Database.IsSqlite())
        {
            await ApplyTrackerIssuesAsync(db, observations, ct);
            return;
        }

        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var previousTimeout = connection.DefaultTimeout;
        var keys = observations.Select(o => o.Key).Distinct().ToArray();
        connection.DefaultTimeout = 2;
        try
        {
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        // Skip empty clears without taking the writer lock. Re-read under the lock before writing.
                        if (observations.All(o => o.Issue == null)
                            && !await db.MaintenanceState.AsNoTracking().AnyAsync(s => keys.Contains(s.Key), ct))
                            return;

                        // A deferred read snapshot cannot be upgraded after any other WAL writer commits.
                        await using var transaction = connection.BeginTransaction(deferred: false);
                        await using var enlisted = await db.Database.UseTransactionAsync(transaction, ct);
                        await ApplyTrackerIssuesAsync(db, observations, ct);
                        await transaction.CommitAsync(ct);
                        return;
                    }
                    catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
                    {
                        if (attempt == 2) throw new TrackerIssueStorageBusyException(ex);
                        await Task.Delay(TimeSpan.FromMilliseconds(125 * (attempt + 1)), ct);
                    }
                }
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }
        finally { connection.DefaultTimeout = previousTimeout; }
    }

    private static async Task ApplyTrackerIssuesAsync(TorrentarrDbContext db, IReadOnlyList<TrackerIssueObservation> observations,
        CancellationToken ct)
    {
        var keys = observations.Select(o => o.Key).Distinct().ToArray();
        var previous = await db.MaintenanceState.AsNoTracking().Where(s => keys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => JsonConvert.DeserializeObject<TorrentAutomationIssue>(s.Data)
                ?? throw new InvalidDataException("Invalid tracker issue evidence."), ct);
        foreach (var observation in observations)
        {
            var current = previous.GetValueOrDefault(observation.Key);
            if (current?.ObservedAt > observation.ObservedAt
                || observation.Issue == null && current == null)
                continue;

            // Retain a clear watermark for known incidents so a delayed rejection cannot reopen them.
            var updated = (observation.Issue ?? (current! with { Cleared = true })) with { ObservedAt = observation.ObservedAt };
            if (db.Database.IsSqlite())
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({observation.Key}, {JsonConvert.SerializeObject(updated)})
                    ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data
                    """, ct);
            else
                Write(db, observation.Key, updated);
            previous[observation.Key] = updated;
        }
    }

    private sealed class TrackerIssueStorageBusyException(SqliteException cause)
        : IOException("SQLite remained busy while saving the tracker observation.", cause), IFailureDiagnostic
    {
        public FailureDiagnosis Diagnosis { get; } = FailureDiagnostics.Create("SQLite", "save tracker observation",
            "database-busy", transport: cause.SqliteErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}

internal sealed record TrackerIssueObservation(string Key, TorrentAutomationIssue? Issue, DateTimeOffset ObservedAt);

internal sealed class ScanCursor { public string Position { get; set; } = ""; }
internal sealed class TagOwnership { public bool Owned { get; set; } public long AddedOn { get; set; } }

internal sealed class PauseOwnership { public bool Owned { get; set; } public long AddedOn { get; set; } }

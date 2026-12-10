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

    internal static async Task UpdateTrackerIssueAsync(TorrentarrDbContext db, string key, TorrentAutomationIssue? issue,
        DateTimeOffset observedAt, CancellationToken ct)
    {
        var records = db.MaintenanceState.AsNoTracking().Where(s => s.Key == key);
        var relational = db.Database.IsRelational();
        var previousTimeout = relational ? db.Database.GetCommandTimeout() : null;
        if (relational) db.Database.SetCommandTimeout(1);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var previous = await records.Select(s => s.Data).SingleOrDefaultAsync(ct);
                    if (previous == null && issue == null
                        || previous != null && JsonConvert.DeserializeObject<TorrentAutomationIssue>(previous)?.ObservedAt > observedAt)
                        return;
                    if (!relational)
                    {
                        if (issue == null) await DeleteAsync(db, key, ct);
                        else Write(db, key, issue);
                        return;
                    }

                    // Compare the entire observation so a concurrent report survives an older healthy check.
                    var written = issue == null
                        ? await records.Where(s => s.Data == previous).ExecuteDeleteAsync(ct)
                        : await db.Database.ExecuteSqlInterpolatedAsync($"""
                            INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {JsonConvert.SerializeObject(issue)})
                            ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data WHERE Data={previous}
                            """, ct);
                    if (written != 0 || attempt != 0) return;
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
                {
                    if (attempt != 0) throw new TrackerIssueStorageBusyException(ex);
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                }
            }
        }
        finally
        {
            if (relational) db.Database.SetCommandTimeout(previousTimeout);
        }
    }

    private sealed class TrackerIssueStorageBusyException(SqliteException cause)
        : IOException("SQLite remained busy while saving the tracker observation.", cause), IFailureDiagnostic
    {
        public FailureDiagnosis Diagnosis { get; } = FailureDiagnostics.Create("SQLite", "save tracker observation",
            "database-busy", transport: cause.SqliteErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}

internal sealed class ScanCursor { public string Position { get; set; } = ""; }
internal sealed class TagOwnership { public bool Owned { get; set; } public long AddedOn { get; set; } }

internal sealed class PauseOwnership { public bool Owned { get; set; } public long AddedOn { get; set; } }

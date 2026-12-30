using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Durable maintenance history, bounded to the existing 500 completed runs.</summary>
internal sealed class MaintenanceHistoryStore(IServiceScopeFactory scopes, ILogger logger, string? directory = null, Action<string>? removePending = null)
{
    private readonly object _journalGate = new();
    private const string PendingReceiptPrefix = "maintenance-history-replayed:v1:";
    private const string MigrationKey = "migration:maintenance-history:v1";
    private string LegacyPath => Path.Combine(directory ?? ConfigurationLoader.GetDataDirectoryPath(), "maintenance-history.jsonl");
    private string PendingPath => Path.Combine(directory ?? ConfigurationLoader.GetDataDirectoryPath(), "maintenance-history.pending.jsonl");

    internal IReadOnlyList<MaintenanceRunSummary> Read(int limit)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        if (db.Database.IsRelational()) db.Database.SetCommandTimeout(2);
        lock (_journalGate) { TryMigrate(db); TryReplayPending(db); }
        var rows = db.MaintenanceHistory.AsNoTracking().OrderByDescending(row => row.StartedAtTicks).ThenBy(row => row.Sequence)
            .Take(Math.Clamp(limit, 1, 500)).Select(row => row.Data).ToArray();
        return Decode(rows);
    }

    internal MaintenanceRunSummary? Last()
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        if (db.Database.IsRelational()) db.Database.SetCommandTimeout(2);
        lock (_journalGate) { TryMigrate(db); TryReplayPending(db); }
        var raw = db.MaintenanceHistory.AsNoTracking().OrderByDescending(row => row.CompletedAtTicks).ThenByDescending(row => row.Sequence).Select(row => row.Data).FirstOrDefault();
        return raw == null ? null : Decode([raw]).FirstOrDefault();
    }

    internal void Append(MaintenanceRunSummary run)
    {
        try
        {
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            if (db.Database.IsRelational()) db.Database.SetCommandTimeout(2);
            lock (_journalGate) { TryMigrate(db); TryReplayPending(db); WriteBatch(db, [run]); }
        }
        catch (Exception ex)
        {
            // No in-memory final history is retained. A rare database failure is journaled on disk
            // and replayed idempotently once SQLite recovers; never silently lose an admitted run.
            logger.LogWarning(ex, "Unable to save maintenance history; retaining a pending run receipt");
            try { lock (_journalGate) MaintenanceCoordinator.WriteHistory(PendingPath, run); }
            catch (Exception fallback) { logger.LogError(fallback, "Unable to persist the pending maintenance history receipt"); }
        }
    }

    private void TryMigrate(TorrentarrDbContext db)
    {
        try { EnsureMigrated(db); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Legacy read failure must never isolate healthy new database history.
            logger.LogWarning(ex, "Legacy maintenance history is unavailable; retrying migration independently");
        }
    }

    private void EnsureMigrated(TorrentarrDbContext db)
    {
        if (db.MaintenanceState.AsNoTracking().Any(row => row.Key == MigrationKey)) return;
        using var transaction = db.Database.IsRelational() ? db.Database.BeginTransaction() : null;
        if (!db.MaintenanceState.AsNoTracking().Any(row => row.Key == MigrationKey))
        {
            if (Exists(LegacyPath))
                foreach (var run in MaintenanceCoordinator.ReadHistory(LegacyPath, logger)) Insert(db, run);
            Prune(db);
            if (db.Database.IsSqlite()) db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({MigrationKey}, '1') ON CONFLICT(Key) DO NOTHING");
            else { db.MaintenanceState.Add(new() { Key = MigrationKey, Data = "1" }); db.SaveChanges(); }
        }
        transaction?.Commit();
    }

    private void TryReplayPending(TorrentarrDbContext db)
    {
        try { ReplayPending(db); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { logger.LogWarning(ex, "Pending maintenance history is unavailable; retaining it for a later replay"); }
    }

    private static string ReplayKey(MaintenanceRunSummary run) => PendingReceiptPrefix + Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(run.RunId) ? JsonConvert.SerializeObject(run) : run.RunId)));

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private void ReplayPending(TorrentarrDbContext db)
    {
        if (Exists(PendingPath))
        {
            using (var transaction = db.Database.IsRelational() ? db.Database.BeginTransaction() : null)
            {
                foreach (var run in MaintenanceCoordinator.ReadHistory(PendingPath, logger))
                {
                    var key = ReplayKey(run);
                    if (db.MaintenanceState.AsNoTracking().Any(row => row.Key == key)) continue;
                    Insert(db, run);
                    if (db.Database.IsSqlite()) db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, '1') ON CONFLICT(Key) DO NOTHING");
                    else { db.MaintenanceState.Add(new() { Key = key, Data = "1" }); db.SaveChanges(); }
                }
                Prune(db); transaction?.Commit();
            }
            // Keep replay acknowledgements if removal fails: retained history may already have pruned the run.
            (removePending ?? File.Delete)(PendingPath);
        }
        if (!db.MaintenanceState.AsNoTracking().Any(row => row.Key.StartsWith(PendingReceiptPrefix))) return;
        if (db.Database.IsSqlite()) db.MaintenanceState.Where(row => row.Key.StartsWith(PendingReceiptPrefix)).ExecuteDelete();
        else { db.MaintenanceState.RemoveRange(db.MaintenanceState.Where(row => row.Key.StartsWith(PendingReceiptPrefix))); db.SaveChanges(); }
    }

    private static void WriteBatch(TorrentarrDbContext db, IEnumerable<MaintenanceRunSummary> runs)
    {
        using var transaction = db.Database.IsRelational() ? db.Database.BeginTransaction() : null;
        foreach (var run in runs) Insert(db, run);
        Prune(db); transaction?.Commit();
    }

    private static void Insert(TorrentarrDbContext db, MaintenanceRunSummary run)
    {
        var data = JsonConvert.SerializeObject(run);
        var runId = run.RunId;
        if (string.IsNullOrWhiteSpace(runId))
        {
            runId = "legacy:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(data)));
            var record = Newtonsoft.Json.Linq.JObject.Parse(data); record["RunId"] = runId;
            data = record.ToString(Newtonsoft.Json.Formatting.None);
        }
        if (db.Database.IsSqlite())
            db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_history (RunId, StartedAtTicks, CompletedAtTicks, Data) VALUES ({runId}, {run.StartedAt.UtcTicks}, {(run.CompletedAt ?? run.StartedAt).UtcTicks}, {data}) ON CONFLICT(RunId) DO NOTHING");
        else if (!db.MaintenanceHistory.Any(row => row.RunId == runId))
        { db.MaintenanceHistory.Add(new() { RunId = runId, StartedAtTicks = run.StartedAt.UtcTicks, CompletedAtTicks = (run.CompletedAt ?? run.StartedAt).UtcTicks, Data = data }); db.SaveChanges(); }
    }

    private static void Prune(TorrentarrDbContext db)
    {
        if (db.Database.IsSqlite()) db.Database.ExecuteSqlRaw("DELETE FROM torrentarr_maintenance_history WHERE Sequence NOT IN (SELECT Sequence FROM torrentarr_maintenance_history ORDER BY CompletedAtTicks DESC, Sequence DESC LIMIT 500)");
        else { db.MaintenanceHistory.RemoveRange(db.MaintenanceHistory.OrderByDescending(row => row.CompletedAtTicks).ThenByDescending(row => row.Sequence).Skip(500)); db.SaveChanges(); }
    }

    private List<MaintenanceRunSummary> Decode(IEnumerable<string> rows)
    {
        var result = new List<MaintenanceRunSummary>(); var malformed = 0;
        foreach (var raw in rows)
        {
            try
            {
                if (JsonConvert.DeserializeObject<MaintenanceRunSummary>(raw) is { } run) result.Add(run);
                else malformed++;
            }
            catch (JsonException) { malformed++; }
        }
        if (malformed > 0) logger.LogWarning("Skipped {Count} unreadable maintenance history records", malformed);
        return result;
    }
}

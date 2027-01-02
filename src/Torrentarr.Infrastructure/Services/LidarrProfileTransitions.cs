using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

// Registered only in a dedicated Arr worker. A restart loses optimization, not profile intent.
public sealed class LidarrProfileTransitions
{
    internal sealed record Receipt(long Revision, int From, int To, HashSet<(int Id, string ForeignId)> Children,
        long RecordedAt);

    private sealed record Snapshot(string Session, Dictionary<int, Receipt> Receipts);
    private readonly object _gate = new();
    private string _session = Guid.NewGuid().ToString("N");
    internal static string CacheKey(string instance) => $"{instance}||lidarr-profile-transition-cache";

    private Snapshot Read(TorrentarrDbContext db, string instance)
    {
        var raw = MaintenancePersistence.ReadRaw(db, CacheKey(instance));
        if (raw != null)
        {
            try
            {
                var snapshot = JsonConvert.DeserializeObject<Snapshot>(raw);
                if (snapshot?.Session == _session && snapshot.Receipts != null) return snapshot;
            }
            catch (JsonException) { }
        }
        if (raw != null)
            db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={CacheKey(instance)} AND Data={raw}");
        return new(_session, []);
    }

    private static bool Valid(Receipt receipt, long revision) => receipt.Revision == revision
        && receipt.From > 0 && receipt.To > 0 && receipt.From != receipt.To
        && receipt.RecordedAt > 0 && receipt.RecordedAt <= Stopwatch.GetTimestamp()
        && Stopwatch.GetElapsedTime(receipt.RecordedAt) <= TimeSpan.FromMinutes(10)
        && receipt.Children is { Count: > 0 and <= 256 }
        && receipt.Children.All(child => child.Id > 0 && !string.IsNullOrWhiteSpace(child.ForeignId))
        && receipt.Children.Select(child => child.Id).Distinct().Count() == receipt.Children.Count
        && receipt.Children.Select(child => child.ForeignId).Distinct(StringComparer.Ordinal).Count() == receipt.Children.Count;

    private T UseCache<T>(TorrentarrDbContext db, string instance, Func<Snapshot, T> action, T fallback, ILogger? logger)
    {
        if (!db.Database.IsSqlite()) return fallback;
        lock (_gate)
        {
            var previous = db.Database.GetCommandTimeout();
            // Optional optimization must not stall or change an actual remote profile update.
            db.Database.SetCommandTimeout(1);
            try
            {
                using var recovery = SqliteFailureLogging.EnterRecovery("Lidarr profile transition cache");
                return action(Read(db, instance));
            }
            catch (Exception ex) when (ex is SqliteException or JsonException or InvalidOperationException or IOException)
            {
                // A failed consume or supersede must never permit reuse of the old evidence.
                _session = Guid.NewGuid().ToString("N");
                logger?.LogDebug("Lidarr profile transition cache unavailable ({ErrorType}); using normal catalog reconciliation", ex.GetType().Name);
                return fallback;
            }
            finally { db.Database.SetCommandTimeout(previous); }
        }
    }

    internal void Remember(TorrentarrDbContext db, string instance, int artist, Receipt receipt, ILogger? logger = null)
    {
        if (!Valid(receipt, receipt.Revision))
        {
            Discard(db, instance, artist, logger);
            return;
        }
        UseCache(db, instance, snapshot =>
        {
            if (snapshot.Receipts.Count >= 32) snapshot.Receipts.Clear();
            snapshot.Receipts[artist] = receipt;
            MaintenancePersistence.Write(db, CacheKey(instance), snapshot);
            return true;
        }, false, logger);
    }

    internal Dictionary<int, Receipt> TakeForCatalog(TorrentarrDbContext db, string instance, long revision, ILogger? logger = null) =>
        UseCache(db, instance, snapshot =>
        {
            if (snapshot.Receipts.Count == 0) return [];
            // A catalog can use this evidence only once, and only after durable consumption.
            MaintenancePersistence.Write(db, CacheKey(instance), new Snapshot(_session, []));
            return snapshot.Receipts.Where(pair => pair.Value != null && Valid(pair.Value, revision))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
        }, new Dictionary<int, Receipt>(), logger);

    internal void Discard(TorrentarrDbContext db, string instance, int artist, ILogger? logger = null) =>
        UseCache(db, instance, snapshot =>
        {
            if (snapshot.Receipts.Remove(artist)) MaintenancePersistence.Write(db, CacheKey(instance), snapshot);
            return true;
        }, false, logger);
}

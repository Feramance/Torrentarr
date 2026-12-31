using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static class WorkerRuntimeCachePruning
{
    internal static string[] RetainedKeys(IReadOnlyDictionary<string, ArrInstanceConfig> arrs) =>
        arrs.SelectMany(pair => pair.Value.Type.Equals("lidarr", StringComparison.OrdinalIgnoreCase)
                ? new[] { SearchYearCursor.CacheKey(pair.Key), SearchRecoveryEvidence.CacheKey(pair.Key), LidarrProfileTransitions.CacheKey(pair.Key), ArrSyncService.LidarrMetadataRetryKey(pair.Key) }
                : new[] { SearchYearCursor.CacheKey(pair.Key), SearchRecoveryEvidence.CacheKey(pair.Key) }).ToArray();

    internal static async Task<bool> PruneRetiredAsync(TorrentarrDbContext db, string[] retained, ILogger logger, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return true;
        var previous = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(1);
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("retired worker cache pruning");
            await db.MaintenanceState.Where(row => (row.Key.EndsWith("||lidarr-profile-transition-cache") || row.Key.EndsWith("||search-year-runtime")
                || row.Key.EndsWith("||lidarr-metadata-retry-cursor") || row.Key.EndsWith("||search-year")
                || row.Key.EndsWith("||" + SearchRecoveryEvidence.Kind))
                && !retained.Contains(row.Key)).ExecuteDeleteAsync(ct);
            return true;
        }
        catch (SqliteException ex)
        {
            logger.LogDebug("Retired worker cache could not be pruned ({Code}); normal reconciliation continues", ex.SqliteErrorCode);
            return false;
        }
        finally { db.Database.SetCommandTimeout(previous); }
    }
}

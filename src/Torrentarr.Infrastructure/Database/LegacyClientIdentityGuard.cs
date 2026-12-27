using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Database;

public static class LegacyClientIdentityGuard
{
    public static string? Error(TorrentarrDbContext db, TorrentarrConfig config)
    {
        if (ConfigValidationHelper.PersistedClientIdentityError(config) is { } invalid) return invalid;
        if (!db.Database.IsSqlite() || config.TorrentClients.Count == 0) return null;
        var keys = config.TorrentClients.Keys.Select(id => id.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        // Raw client names prove historical collisions; normalized timer and receipt keys alone cannot.
        var names = db.Database.SqlQueryRaw<string>("""
            SELECT Value FROM (
                SELECT QbitInstance AS Value FROM torrentlibrary
                UNION SELECT ClientInstance FROM torrentarr_operational_issues
                UNION SELECT ClientInstance FROM torrentarr_transfer_samples
                UNION SELECT ClientInstance FROM torrentarr_worker_history
                UNION SELECT ClientInstance FROM torrentarr_arr_operations
                UNION SELECT Instance FROM torrentarr_issue_alert_events
                UNION SELECT CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Client') END FROM torrentarr_maintenance_state
                UNION SELECT CASE WHEN json_valid(Data) THEN json_extract(Data, '$.ClientInstanceId') END FROM torrentarr_maintenance_state
                UNION SELECT CASE WHEN json_valid(Data) THEN json_extract(Data, '$.client') END FROM torrentarr_maintenance_state
                UNION SELECT CASE WHEN json_valid(Data) THEN json_extract(Data, '$.clientInstanceId') END FROM torrentarr_maintenance_state
                UNION SELECT entry.value FROM torrentarr_maintenance_state AS state,
                    json_each(CASE WHEN json_valid(state.Data) THEN state.Data ELSE '[]' END, '$.ClientInstanceIds') AS entry
                    WHERE entry.type = 'text'
            ) WHERE typeof(Value) = 'text' AND Value <> ''
            """).AsEnumerable();
        return names.Any(id => !ConfigValidationHelper.IsPersistedClientIdSafe(id) && keys.Contains(id.ToUpperInvariant()))
            ? "A configured client shares a persisted automation identity with a distinct historical client. Automation is held; preserve the database and manually reconcile the affected client identity, timers and pending receipts before resuming."
            : null;
    }

    public static void EnsureSafe(TorrentarrDbContext db, TorrentarrConfig config)
    {
        if (Error(db, config) is { } error) throw new InvalidDataException(error);
    }
}

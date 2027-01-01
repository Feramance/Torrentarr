using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal static class ImportReceiptScope
{
    // Arr endpoint and family scope the receipt; the JSON still verifies the native incarnation.
    // The existing suffix keeps recovery scans and their SQLite indexes applicable.
    internal static string Key(TorrentInfo torrent, string server, string arrType, string kind)
    {
        var type = arrType.ToLowerInvariant();
        if (!QueueReceiptEndpointScope.Known(server) || type is not ("radarr" or "sonarr" or "lidarr" or "readarr")
            || kind is not ("import-plan" or "import-rescue"))
            throw new InvalidDataException("Invalid Arr receipt scope.");
        return MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, $"arr:{server.ToUpperInvariant()}:{type}|{kind}");
    }

    internal static IQueryable<MaintenanceState> Rows(TorrentarrDbContext db, TorrentInfo torrent, string kind)
    {
        var historical = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, kind);
        var prefix = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "arr:");
        var suffix = "|" + kind;
        return db.MaintenanceState.AsNoTracking().Where(row => row.Key == historical
            || row.Key.StartsWith(prefix) && row.Key.EndsWith(suffix));
    }

    internal static string ResolveKey(TorrentarrDbContext db, TorrentInfo torrent, ArrInstanceConfig arr, string kind)
    {
        var server = ArrActivityTracking.ServerKey(arr);
        var scoped = Key(torrent, server, arr.Type, kind);
        if (MaintenancePersistence.ReadRaw(db, scoped) != null) return scoped;
        var historical = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, kind);
        if (MaintenancePersistence.ReadRaw(db, historical) is not { } raw) return scoped;
        try
        {
            // Retain compatibility when recovering a pre-migration claim from this endpoint.
            // An unreadable historical claim must still fail closed at the normal receipt parser.
            var value = JObject.Parse(raw);
            if (value["Server"]?.Type != JTokenType.String || !QueueReceiptEndpointScope.Known(value.Value<string>("Server")))
                return historical;
            return value.Value<string>("Server") == server && (kind == "import-rescue" || value.Value<string>("Type") == arr.Type.ToLowerInvariant())
                ? historical : scoped;
        }
        catch (JsonException) { return historical; }
    }

    internal static bool HasConflictingLegacyScope(TorrentarrDbContext db, TorrentInfo torrent, ArrInstanceConfig arr, string kind)
        => HasConflictingLegacyRows(db, torrent, kind, ArrActivityTracking.ServerKey(arr), arr.Type.ToLowerInvariant());

    internal static bool HasConflictingLegacyRows(TorrentarrDbContext db, TorrentInfo torrent, string kind,
        string? server = null, string? type = null)
    {
        var historicalKey = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, kind);
        var historical = MaintenancePersistence.ReadRaw(db, historicalKey);
        if (historical == null) return false;
        var scopedRows = Rows(db, torrent, kind).Where(row => row.Key != historicalKey).ToArray();
        if (scopedRows.Length == 0) return false;
        try
        {
            static (string Server, string Type, long Added, string? Endpoint) Scope(string data, string kind)
            {
                if (kind == "import-plan")
                {
                    var plan = ImportPlanReceipt.Parse(data);
                    return (plan.Server, plan.Type, plan.AddedOn, plan.ClientEndpointBinding);
                }
                var rescue = ImportRescueReceipt.Parse(data);
                return (rescue.Server, "radarr", rescue.AddedOn, rescue.ClientEndpointBinding);
            }
            var prior = Scope(historical, kind);
            if (server != null && (prior.Server != server || prior.Type != type)) return false;
            foreach (var row in scopedRows)
            {
                if (row.Data == historical) continue;
                var scoped = Scope(row.Data, kind);
                if (scoped.Server == prior.Server && scoped.Type == prior.Type && scoped.Added == prior.Added
                    && (torrent.AddedOn <= 0 || prior.Added == torrent.AddedOn)
                    && (scoped.Endpoint == null || prior.Endpoint == null || scoped.Endpoint == prior.Endpoint)
                    && (torrent.EndpointBinding == null || prior.Endpoint == null || scoped.Endpoint == null
                        || prior.Endpoint == torrent.EndpointBinding)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
    }

    // Arr history lacks client/endpoint/incarnation attribution. Even terminal older
    // submissions can publish history after re-add; qBit and Arr clocks need not agree.
    internal static bool HasAmbiguousHistoryIncarnation(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite()) return true;
        var hash = torrent.Hash.ToUpperInvariant();
        var lower = hash + "|";
        var upper = hash + "}";
        var prefix = torrent.ClientInstanceId.ToUpperInvariant() + "|";
        bool Conflicts(long added, string? endpoint) => added > torrent.AddedOn
            || QueueReceiptEndpointScope.Known(endpoint) && endpoint != torrent.EndpointBinding;
        try
        {
            // Include retired client IDs, not only currently configured clients. The expression
            // index seeks the exact hash token while preserving independent scoped receipts.
            var rows = db.MaintenanceState.FromSqlInterpolated($"""
                SELECT Key, Data FROM torrentarr_maintenance_state
                WHERE (substr(Key, -12) = '|import-plan' OR substr(Key, -14) = '|import-rescue')
                    AND substr(Key, instr(Key, '|') + 1) >= {lower}
                    AND substr(Key, instr(Key, '|') + 1) < {upper}
                """).AsNoTracking().ToArray();
            foreach (var row in rows)
            {
                var otherClient = !row.Key.StartsWith(prefix, StringComparison.Ordinal);
                if (row.Key.EndsWith("|import-plan", StringComparison.Ordinal))
                {
                    var receipt = ImportPlanReceipt.Parse(row.Data);
                    if (!receipt.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)
                        || !row.Key.StartsWith(receipt.Client.ToUpperInvariant() + "|", StringComparison.Ordinal)
                        || Conflicts(receipt.AddedOn, receipt.ClientEndpointBinding)
                        || (otherClient || receipt.AddedOn != torrent.AddedOn) && (receipt.Files.Any(file => file.SubmittedAt > 0)
                            || SharedStorageGuard.HasActiveImportSource(db, receipt))) return true;
                }
                else
                {
                    var receipt = ImportRescueReceipt.Parse(row.Data);
                    if (otherClient || Conflicts(receipt.AddedOn, receipt.ClientEndpointBinding) || receipt.AddedOn != torrent.AddedOn) return true;
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
    }

    internal static string ResolveCurrentKey(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo torrent, string kind)
    {
        var route = TorrentLibraryIdentity.ResolveProcessingScope(config, torrent);
        return config.ArrInstances.TryGetValue(route.Arr, out var arr) ? ResolveKey(db, torrent, arr, kind)
            : MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, kind);
    }

    // Called inside the durable submission transaction. Other Arrs' completed
    // receipts can coexist; unresolved submissions or source claims fence dispatch.
    internal static bool OtherUnsettled(TorrentarrDbContext db, TorrentInfo torrent, string currentKey)
    {
        foreach (var row in Rows(db, torrent, "import-plan").Where(row => row.Key != currentKey).ToArray())
        {
            try
            {
                var plan = ImportPlanReceipt.Parse(row.Data);
                if (plan.State == "pending" || SharedStorageGuard.HasActiveImportSource(db, plan)) return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
        }
        foreach (var row in Rows(db, torrent, "import-rescue").Where(row => row.Key != currentKey).ToArray())
        {
            try { if (ImportRescueReceipt.Parse(row.Data).Stage == "pending") return true; }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
        }
        return false;
    }

    internal static void MigrateHistoricalKeys(TorrentarrDbContext db)
    {
        var historical = db.MaintenanceState.FromSqlRaw("""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE length(Key) - length(replace(Key, '|', '')) = 2
                AND (substr(Key, -12) = '|import-plan' OR substr(Key, -14) = '|import-rescue')
            """).AsNoTracking().ToArray();
        foreach (var row in historical)
        {
            var parts = row.Key.Split('|');
            if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1])) continue;
            var torrent = new TorrentInfo { ClientInstanceId = parts[0], Hash = parts[1] };
            string scoped;
            try
            {
                if (parts[2] == "import-plan")
                {
                    var plan = ImportPlanReceipt.Parse(row.Data);
                    if (!plan.Client.Equals(parts[0], StringComparison.OrdinalIgnoreCase) || !plan.Hash.Equals(parts[1], StringComparison.OrdinalIgnoreCase)) continue;
                    scoped = Key(torrent, plan.Server, plan.Type, parts[2]);
                }
                else scoped = Key(torrent, ImportRescueReceipt.Parse(row.Data).Server, "radarr", parts[2]);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { continue; }
            // Preserve a conflicting or unverifiable claim; an exact byte-for-byte duplicate
            // is redundant and can be retired only while both saved rows still match.
            if (db.Database.ExecuteSqlInterpolated($"UPDATE OR IGNORE torrentarr_maintenance_state SET Key={scoped} WHERE Key={row.Key} AND Data={row.Data}") == 0)
                db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={row.Key} AND Data={row.Data} AND EXISTS (SELECT 1 FROM torrentarr_maintenance_state WHERE Key={scoped} AND Data={row.Data})");
        }
    }
}

using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Keep the original case of an Arr's persisted identity without moving unverified state.</summary>
public static class ArrIdentityPersistence
{
    public static string? RestorePublishedSpelling(TorrentarrConfig candidate, string configPath)
    {
        var snapshotPath = Path.Combine(ConfigurationLoader.GetDataDirectoryPath(configPath), "active-config.json");
        if (!File.Exists(snapshotPath)) return null;
        ConfigurationSnapshot? snapshot;
        try { snapshot = JsonConvert.DeserializeObject<ConfigurationSnapshot>(File.ReadAllText(snapshotPath)); }
        catch (JsonException) { return null; } // No usable prior publication; persisted aliases are checked before automation starts.
        if (snapshot?.Config?.ArrInstances == null || ConfigValidationHelper.ArrIdentityError(snapshot.Config) != null) return null;
        return PreserveSpelling(candidate, snapshot.Config.ArrInstances);
    }

    internal static string? PreserveSpelling(TorrentarrConfig candidate, IReadOnlyDictionary<string, ArrInstanceConfig> previous)
    {
        if (ConfigValidationHelper.ArrIdentityError(candidate) is { } invalid) return invalid;
        var keys = previous.ToDictionary(pair => pair.Key, pair => pair, StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, ArrInstanceConfig>(candidate.ArrInstances.Comparer);
        foreach (var (name, settings) in candidate.ArrInstances)
        {
            var canonical = name;
            if (keys.TryGetValue(name, out var prior) && prior.Key != name)
            {
                // The old spelling denotes the same published integration, not a way to adopt another endpoint's history.
                if (!string.Equals(settings.URI?.TrimEnd('/'), prior.Value.URI?.TrimEnd('/'), StringComparison.Ordinal))
                    return "An Arr section changed its spelling and endpoint together. Restore its exact previous spelling before changing the endpoint.";
                canonical = prior.Key;
            }
            names.Add(canonical, settings);
        }
        candidate.ArrInstances = names;
        return null;
    }

    private sealed class StoredIdentity
    {
        public string Value { get; set; } = "";
        public string? LegacyType { get; set; }
    }

    public static string? Error(TorrentarrDbContext db, TorrentarrConfig config)
    {
        if (!db.Database.IsSqlite() || config.ArrInstances.Count == 0) return null;
        var configured = config.ArrInstances.ToDictionary(pair => pair.Key, pair => pair, StringComparer.OrdinalIgnoreCase);
        // qBitrr category-keyed cache rows are supported by catalog queries. Never treat a profile claim,
        // endpoint-bound torrent, or operation receipt as mere cache data, even when its spelling matches a category.
        var names = db.Database.SqlQueryRaw<StoredIdentity>("""
            SELECT Value, LegacyType FROM (
                SELECT arrinstance COLLATE BINARY AS Value, CASE WHEN clientendpointbinding IS NULL AND arrserverbinding IS NULL
                    AND clientcategory IS NULL AND (torrentaddedon IS NULL OR torrentaddedon = 0)
                    AND importsubmittedat IS NULL AND autodeletependingaddedon IS NULL
                    AND category = arrinstance COLLATE BINARY THEN '*' END AS LegacyType FROM torrentlibrary
                UNION SELECT arrinstance, CASE WHEN ProfileRecoveryBinding IS NULL AND originalprofileid IS NULL THEN 'radarr' END FROM moviesfilesmodel
                UNION SELECT arrinstance, CASE WHEN originalprofileid IS NULL THEN 'sonarr' END FROM episodefilesmodel
                UNION SELECT arrinstance, CASE WHEN ProfileRecoveryBinding IS NULL AND originalprofileid IS NULL THEN 'sonarr' END FROM seriesfilesmodel
                UNION SELECT arrinstance, CASE WHEN originalprofileid IS NULL THEN 'lidarr' END FROM albumfilesmodel
                UNION SELECT arrinstance, CASE WHEN ProfileRecoveryBinding IS NULL AND originalprofileid IS NULL THEN 'lidarr' END FROM artistfilesmodel
                UNION SELECT arrinstance, 'lidarr' FROM trackfilesmodel
                UNION SELECT arrinstance, CASE WHEN originalprofileid IS NULL THEN 'readarr' END FROM bookfilesmodel
                UNION SELECT arrinstance, CASE WHEN ProfileRecoveryBinding IS NULL AND originalprofileid IS NULL THEN 'readarr' END FROM authorfilesmodel
                UNION SELECT arrinstance, 'radarr' FROM moviequeuemodel
                UNION SELECT arrinstance, 'sonarr' FROM episodequeuemodel
                UNION SELECT arrinstance, 'lidarr' FROM albumqueuemodel
                UNION SELECT arrinstance, 'readarr' FROM bookqueuemodel
                UNION SELECT arrinstance, '*' FROM filesqueued
                UNION SELECT ArrInstance, NULL FROM torrentarr_sonarr_search_retries
                UNION SELECT Instance, NULL FROM torrentarr_arr_operations
                UNION SELECT Instance, NULL FROM torrentarr_arr_samples
                UNION SELECT Instance, NULL FROM torrentarr_search_decisions
                UNION SELECT CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Instance') END, NULL FROM torrentarr_maintenance_state
                    WHERE Key GLOB '*|import-plan' OR Key GLOB 'OTHER-ARR-SEARCH|*'
                UNION SELECT CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Arr') END, NULL FROM torrentarr_maintenance_state
                    WHERE Key GLOB '*|stalled-queue*'
            ) WHERE typeof(Value) = 'text' AND Value <> ''
            """).AsEnumerable();
        bool IsLegacyCategory(StoredIdentity row, KeyValuePair<string, ArrInstanceConfig> owner)
            => row.LegacyType != null && (row.LegacyType == "*" || row.LegacyType == ArrSectionHelper.ArrTypeFromSectionName(owner.Key))
                && row.Value == owner.Value.Category
                && ArrCatalogIdentity.QueryKeys(config, owner.Key).Contains(row.Value, StringComparer.Ordinal)
                && config.ArrInstances.Values.Count(arr => string.Equals(CategoryPathHelper.NormalizeCategory(arr.Category),
                    CategoryPathHelper.NormalizeCategory(row.Value), StringComparison.OrdinalIgnoreCase)) == 1;
        return names.Any(row => configured.TryGetValue(row.Value, out var owner) && owner.Key != row.Value && !IsLegacyCategory(row, owner))
            ? "An Arr integration has historical state under a different exact spelling. Restore the original published name or reconcile the affected catalog and receipts before automation resumes."
            : null;
    }

    public static void EnsureSafe(TorrentarrDbContext db, TorrentarrConfig config)
    {
        if (Error(db, config) is { } error) throw new InvalidDataException(error);
    }
}

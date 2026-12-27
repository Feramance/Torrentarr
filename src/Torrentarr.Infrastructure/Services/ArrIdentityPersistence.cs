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

    public static string? Error(TorrentarrDbContext db, TorrentarrConfig config)
    {
        if (!db.Database.IsSqlite() || config.ArrInstances.Count == 0) return null;
        var configured = config.ArrInstances.Keys.ToDictionary(name => name, StringComparer.OrdinalIgnoreCase);
        // Binary catalog/queue/recovery keys need exact spelling. A stale or missing snapshot cannot prove which alias is canonical.
        var names = db.Database.SqlQueryRaw<string>("""
            SELECT Value FROM (
                SELECT arrinstance AS Value FROM torrentlibrary
                UNION SELECT arrinstance FROM moviesfilesmodel
                UNION SELECT arrinstance FROM episodefilesmodel
                UNION SELECT arrinstance FROM seriesfilesmodel
                UNION SELECT arrinstance FROM albumfilesmodel
                UNION SELECT arrinstance FROM artistfilesmodel
                UNION SELECT arrinstance FROM trackfilesmodel
                UNION SELECT arrinstance FROM bookfilesmodel
                UNION SELECT arrinstance FROM authorfilesmodel
                UNION SELECT arrinstance FROM moviequeuemodel
                UNION SELECT arrinstance FROM episodequeuemodel
                UNION SELECT arrinstance FROM albumqueuemodel
                UNION SELECT arrinstance FROM bookqueuemodel
                UNION SELECT arrinstance FROM filesqueued
                UNION SELECT ArrInstance FROM torrentarr_sonarr_search_retries
                UNION SELECT Instance FROM torrentarr_arr_operations
                UNION SELECT Instance FROM torrentarr_arr_samples
                UNION SELECT Instance FROM torrentarr_search_decisions
                UNION SELECT CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Instance') END FROM torrentarr_maintenance_state
                    WHERE Key GLOB '*|import-plan' OR Key GLOB 'OTHER-ARR-SEARCH|*'
                UNION SELECT CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Arr') END FROM torrentarr_maintenance_state
                    WHERE Key GLOB '*|stalled-queue*'
            ) WHERE typeof(Value) = 'text' AND Value <> ''
            """).AsEnumerable();
        return names.Any(name => configured.TryGetValue(name, out var canonical) && canonical != name)
            ? "An Arr integration has historical state under a different exact spelling. Restore the original published name or reconcile the affected catalog and receipts before automation resumes."
            : null;
    }

    public static void EnsureSafe(TorrentarrDbContext db, TorrentarrConfig config)
    {
        if (Error(db, config) is { } error) throw new InvalidDataException(error);
    }
}

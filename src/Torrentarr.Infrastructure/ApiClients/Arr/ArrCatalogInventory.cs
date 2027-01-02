using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrCatalogInventory
{
    internal static List<T> Read<T>(string? content, string entity, string? externalId = null, bool numericExternalId = false,
        string? parentId = null, int? expectedParent = null, string? secondParentId = null, int? expectedSecondParent = null,
        Func<JObject, bool>? additionalEvidence = null, bool streamRows = false)
        => ReadCore<T>(() => ArrEvidenceJson.Read(content, DateParseHandling.None),
            () => ArrEvidenceJson.ReadArrayRows(content), entity, externalId, numericExternalId, parentId, expectedParent,
            secondParentId, expectedSecondParent, additionalEvidence, streamRows);

    internal static List<T> Read<T>(ArrCatalogBody body, string entity, string? externalId = null, bool numericExternalId = false,
        string? parentId = null, int? expectedParent = null, string? secondParentId = null, int? expectedSecondParent = null,
        Func<JObject, bool>? additionalEvidence = null, bool streamRows = true, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (body.TryGetBufferedContent(out var content))
            return Read<T>(content, entity, externalId, numericExternalId, parentId, expectedParent,
                secondParentId, expectedSecondParent, additionalEvidence, streamRows);
        return ReadCore<T>(() => ArrEvidenceJson.Read(body.OpenReader, ct),
            () => ArrEvidenceJson.ReadArrayRows(body.OpenReader, ct), entity, externalId, numericExternalId, parentId, expectedParent,
            secondParentId, expectedSecondParent, additionalEvidence, streamRows);
    }

    // A stage is private until the entire inventory validates. Reset discards a partial
    // streaming pass when Newtonsoft list-level metadata requires the existing fallback.
    internal static void Visit<T>(ArrCatalogBody body, string entity, string? externalId, bool numericExternalId,
        Func<JObject, bool> additionalEvidence, Action<T> add, Action reset, CancellationToken ct,
        string? parentId = null, int? expectedParent = null, string? secondParentId = null, int? expectedSecondParent = null)
    {
        ct.ThrowIfCancellationRequested();
        if (body.TryGetBufferedContent(out var content))
            ReadCore<T>(() => ArrEvidenceJson.Read(content, DateParseHandling.None), () => ArrEvidenceJson.ReadArrayRows(content),
                entity, externalId, numericExternalId, parentId, expectedParent, secondParentId, expectedSecondParent, additionalEvidence, true, add, reset);
        else
            ReadCore<T>(() => ArrEvidenceJson.Read(body.OpenReader, ct), () => ArrEvidenceJson.ReadArrayRows(body.OpenReader, ct),
                entity, externalId, numericExternalId, parentId, expectedParent, secondParentId, expectedSecondParent, additionalEvidence, true, add, reset);
    }

    private static List<T> ReadCore<T>(Func<JToken> readAll, Func<IEnumerable<JObject>> readRows, string entity, string? externalId,
        bool numericExternalId, string? parentId, int? expectedParent, string? secondParentId, int? expectedSecondParent,
        Func<JObject, bool>? additionalEvidence, bool streamRows, Action<T>? add = null, Action? reset = null)
    {
        try
        {
            var ids = new HashSet<int>();
            var externalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Validate(JObject item)
            {
                if (ArrQueuePaging.HasAmbiguousFields(item)
                    || !PositiveInteger(item["id"]) || !ids.Add(item["id"]!.Value<int>())
                    || !ValidParent(item, parentId, expectedParent) || !ValidParent(item, secondParentId, expectedSecondParent)
                    || additionalEvidence?.Invoke(item) == false)
                    throw new JsonSerializationException("Invalid or repeated catalog identity or state evidence.");

                if (externalId != null)
                {
                    var token = item[externalId];
                    if ((numericExternalId ? !PositiveInteger(token) : token?.Type != JTokenType.String || string.IsNullOrWhiteSpace(token.Value<string>()))
                        || !externalIds.Add(token!.ToString()))
                        throw new JsonSerializationException("Invalid or repeated external catalog identity.");
                }
            }
            if (streamRows && JsonConvert.DefaultSettings == null)
            {
                var items = new List<T>();
                var serializer = JsonSerializer.CreateDefault();
                foreach (var item in readRows())
                {
                    // Preserve list-level Newtonsoft metadata/reference semantics if a provider uses them.
                    if (item.Descendants().OfType<JProperty>().Any(property => property.Name is "$id" or "$ref" or "$type" or "$values" or "$value"))
                    {
                        items.Clear();
                        reset?.Invoke();
                        return ReadCore<T>(readAll, readRows, entity, externalId, numericExternalId, parentId, expectedParent,
                            secondParentId, expectedSecondParent, additionalEvidence, streamRows: false, add, reset);
                    }
                    Validate(item);
                    var converted = item.ToObject<T>(serializer);
                    if (converted is null) throw new JsonSerializationException("Invalid catalog payload.");
                    if (add == null) items.Add(converted);
                    else add(converted);
                }
                return items;
            }
            if (readAll() is not JArray rows)
                throw new JsonSerializationException("Invalid catalog.");
            foreach (var row in rows)
            {
                if (row is not JObject item) throw new JsonSerializationException("Invalid catalog row.");
                Validate(item);
            }
            var convertedRows = rows.ToObject<List<T>>() ?? throw new JsonSerializationException("Invalid catalog payload.");
            if (add == null) return convertedRows;
            foreach (var row in convertedRows) add(row);
            return [];
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            throw new IOException($"Arr {entity} inventory lacks complete valid identity or state evidence; preserving stored catalog.");
        }
    }

    internal static bool ValidMovieState(JObject item)
        => ValidMonitoredProfile(item) && ValidMediaPresence(item, "movieFileId", "movieFile", legacyMovie: true);

    internal static bool ValidEpisodeState(JObject item)
        => ValidMonitoring(item) && item["seasonNumber"] != null && item["seasonNumber"]!.Type != JTokenType.Null
            && OptionalInteger(item["seasonNumber"], 0) && ValidMediaPresence(item, "episodeFileId", "episodeFile", legacyMovie: false);

    internal static bool ValidOptionalExternalIdentity(JObject item, string field)
        => (item.Property(field, StringComparison.OrdinalIgnoreCase) is not { } property || property.Name == field)
            && item[field]?.Type is null or JTokenType.Null or JTokenType.String;

    internal static bool ValidMonitoredProfile(JObject item)
        => ValidMonitoring(item) && PositiveInteger(item["qualityProfileId"]);

    internal static bool ValidSeriesState(JObject item)
    {
        if (!ValidMonitoredProfile(item) || item.Property("seasons", StringComparison.OrdinalIgnoreCase)?.Name is not (null or "seasons"))
            return false;
        var seasons = item["seasons"];
        if (seasons == null || seasons.Type == JTokenType.Null) return true;
        if (seasons is not JArray rows) return false;
        var numbers = new HashSet<int>();
        return rows.All(row => row is JObject season && !ArrQueuePaging.HasAmbiguousFields(season) && ValidMonitoring(season)
            && season["seasonNumber"] is { Type: not JTokenType.Null } number && OptionalInteger(number, 0) && numbers.Add(number.Value<int>()));
    }

    internal static bool ValidAlbumState(JObject item)
    {
        if (!ValidOptionalProfile(item) || !ValidFileCount(item, "trackFileCount", percent: true)
            || item.Property("artist", StringComparison.OrdinalIgnoreCase)?.Name is not (null or "artist")) return false;
        var artist = item["artist"];
        // Stock Lidarr albums inherit the artist profile. Its optional embedded artist is corroborating evidence.
        return artist == null || artist.Type == JTokenType.Null || artist is JObject owner && !ArrQueuePaging.HasAmbiguousFields(owner)
            && PositiveInteger(owner["id"]) && owner["id"]!.Value<int>() == item["artistId"]!.Value<int>()
            && PositiveInteger(owner["qualityProfileId"]);
    }

    internal static bool ValidBookState(JObject item)
        => ValidOptionalProfile(item) && ValidFileCount(item, "bookFileCount")
            && item.Property("hasFile", StringComparison.OrdinalIgnoreCase)?.Name is null or "hasFile"
            && OptionalBoolean(item["hasFile"]);

    private static bool ValidMonitoring(JObject item) => item["monitored"]?.Type == JTokenType.Boolean;

    private static bool ValidOptionalProfile(JObject item)
        => ValidMonitoring(item) && item.Property("qualityProfileId", StringComparison.OrdinalIgnoreCase)?.Name is null or "qualityProfileId"
            && (item["qualityProfileId"] == null || item["qualityProfileId"]!.Type == JTokenType.Null || PositiveInteger(item["qualityProfileId"]));

    private static bool ValidMediaPresence(JObject item, string fileIdName, string fileName, bool legacyMovie)
    {
        if (item.Property("hasFile", StringComparison.OrdinalIgnoreCase)?.Name is not (null or "hasFile")
            || item.Property(fileIdName, StringComparison.OrdinalIgnoreCase)?.Name is { } idName && idName != fileIdName
            || item.Property(fileName, StringComparison.OrdinalIgnoreCase)?.Name is { } embeddedName && embeddedName != fileName)
            return false;

        var hasFile = item["hasFile"];
        var fileId = item[fileIdName];
        var embedded = item[fileName];
        var embeddedPresent = embedded != null && embedded.Type != JTokenType.Null;
        if (fileId != null && (fileId.Type == JTokenType.Null || !OptionalInteger(fileId, 0))
            || embeddedPresent && (embedded is not JObject file || !PositiveInteger(file["id"])
                || ArrQueuePaging.HasAmbiguousFields(file)))
            return false;

        if (hasFile?.Type == JTokenType.Boolean)
        {
            var installed = hasFile.Value<bool>();
            if (fileId != null && (fileId.Value<int>() > 0) != installed || !installed && embeddedPresent)
                return false;
            // Radarr v3 exposes the boolean but may omit a top-level file ID; Sonarr maps both.
            return legacyMovie || !installed || fileId != null && fileId.Value<int>() > 0;
        }

        // Newer Radarr links nullable hasFile from a separate statistics read; its native movieFileId
        // is the same evidence used for that statistic, including during a concurrent catalog addition.
        if (!legacyMovie || hasFile != null && hasFile.Type != JTokenType.Null || fileId == null
            || fileId.Value<int>() == 0 && embeddedPresent) return false;
        item["hasFile"] = fileId.Value<int>() > 0;
        return true;
    }

    internal static bool OptionalInteger(JToken? value, int minimum = int.MinValue)
        => value == null || value.Type == JTokenType.Null
            || value is JValue { Type: JTokenType.Integer, Value: long number } && number >= minimum && number <= int.MaxValue;

    private static bool OptionalBoolean(JToken? value)
        => value == null || value.Type is JTokenType.Null or JTokenType.Boolean;

    internal static bool ValidFileCount(JObject item, string count, bool percent = false)
    {
        if (item.Property("statistics", StringComparison.OrdinalIgnoreCase)?.Name is not (null or "statistics")) return false;
        var stats = item["statistics"];
        if (stats == null || stats.Type == JTokenType.Null) return true;
        if (stats is not JObject fields || ArrQueuePaging.HasAmbiguousFields(fields)
            || fields.Property(count, StringComparison.OrdinalIgnoreCase)?.Name is { } countName && countName != count
            || !OptionalInteger(fields[count], 0)) return false;
        if (!percent) return true;
        if (fields.Property("percentOfTracks", StringComparison.OrdinalIgnoreCase)?.Name is not (null or "percentOfTracks")) return false;
        var value = fields["percentOfTracks"];
        return value == null || value.Type == JTokenType.Null
            || value.Type is JTokenType.Integer or JTokenType.Float && value.Value<double>() is >= 0 and <= 100;
    }

    internal static bool ValidFileMetadata(JObject item)
        => OptionalBoolean(item["qualityCutoffNotMet"]) && OptionalInteger(item["customFormatScore"])
            && item.Property("qualityCutoffNotMet", StringComparison.OrdinalIgnoreCase)?.Name is null or "qualityCutoffNotMet"
            && item.Property("customFormatScore", StringComparison.OrdinalIgnoreCase)?.Name is null or "customFormatScore";

    internal static bool LidarrFileLinksMatch(int? advertised, IEnumerable<int?> trackFileIds, IEnumerable<int> fileIds)
    {
        var links = trackFileIds.ToArray();
        if (links.Any(link => link is null or < 0)) return false;
        var linked = links.Where(link => link > 0).Select(link => link!.Value).ToArray();
        return (!advertised.HasValue || linked.Length == advertised.Value)
            && linked.ToHashSet().SetEquals(fileIds);
    }

    private static bool PositiveInteger(JToken? value)
        => value is JValue { Type: JTokenType.Integer, Value: long number } && number > 0 && number <= int.MaxValue;

    private static bool ValidParent(JObject item, string? key, int? expected)
        => key == null || PositiveInteger(item[key]) && (!expected.HasValue || item[key]!.Value<int>() == expected.Value);
}

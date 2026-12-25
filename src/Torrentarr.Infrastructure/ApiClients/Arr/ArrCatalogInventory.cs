using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrCatalogInventory
{
    internal static List<T> Read<T>(string? content, string entity, string? externalId = null, bool numericExternalId = false,
        string? parentId = null, int? expectedParent = null, string? secondParentId = null, int? expectedSecondParent = null,
        Func<JObject, bool>? additionalEvidence = null)
    {
        try
        {
            if (ArrEvidenceJson.Read(content, DateParseHandling.None) is not JArray rows)
                throw new JsonSerializationException("Invalid catalog.");

            var ids = new HashSet<int>();
            var externalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (row is not JObject item || item.Properties().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != item.Count
                    || !PositiveInteger(item["id"]) || !ids.Add(item["id"]!.Value<int>())
                    || !ValidParent(item, parentId, expectedParent) || !ValidParent(item, secondParentId, expectedSecondParent)
                    || additionalEvidence?.Invoke(item) == false)
                    throw new JsonSerializationException("Invalid or repeated catalog identity.");

                if (externalId != null)
                {
                    var token = item[externalId];
                    if ((numericExternalId ? !PositiveInteger(token) : token?.Type != JTokenType.String || string.IsNullOrWhiteSpace(token.Value<string>()))
                        || !externalIds.Add(token!.ToString()))
                        throw new JsonSerializationException("Invalid or repeated external catalog identity.");
                }
            }
            return rows.ToObject<List<T>>() ?? throw new JsonSerializationException("Invalid catalog payload.");
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            throw new IOException($"Arr {entity} inventory lacks complete valid identities; preserving stored catalog.");
        }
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
        if (stats is not JObject fields || fields.Properties().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Count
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

    private static bool PositiveInteger(JToken? value)
        => value is JValue { Type: JTokenType.Integer, Value: long number } && number > 0 && number <= int.MaxValue;

    private static bool ValidParent(JObject item, string? key, int? expected)
        => key == null || PositiveInteger(item[key]) && (!expected.HasValue || item[key]!.Value<int>() == expected.Value);
}

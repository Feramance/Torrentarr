using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrQueuePaging
{
    internal static T ReadPage<T>(string? content, int requestedPage) where T : class
    {
        try
        {
            using var reader = new JsonTextReader(new StringReader(content ?? "")) { DateParseHandling = DateParseHandling.None };
            if (JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error }) is not JObject page
                || reader.Read() || HasAmbiguousFields(page)
                || !IsInteger(page["page"], 1) || page["page"]!.Value<int>() != requestedPage
                || !IsInteger(page["pageSize"], 1) || !IsInteger(page["totalRecords"], 0)
                || page["records"] is not JArray records)
                throw new JsonSerializationException("Invalid queue envelope.");

            var size = page["pageSize"]!.Value<int>();
            var total = page["totalRecords"]!.Value<int>();
            var remaining = Math.Max(0L, (long)total - (long)(requestedPage - 1) * size);
            if (records.Count != Math.Min(size, remaining)
                || records.Any(row => row is not JObject item || HasAmbiguousFields(item)
                    || !IsInteger(item["id"], 1)
                    || item.Property("downloadId", StringComparison.OrdinalIgnoreCase) is { } download
                        && (download.Name != "downloadId" || download.Value.Type is not (JTokenType.String or JTokenType.Null)))
                || records.Select(row => row["id"]!.Value<int>()).Distinct().Count() != records.Count)
                throw new JsonSerializationException("Invalid or incomplete queue records.");

            return page.ToObject<T>() ?? throw new JsonSerializationException("Invalid queue payload.");
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            // Missing or coerced evidence must not become an empty snapshot that prunes local queue state.
            throw new IOException("Arr queue response lacks complete valid evidence; preserving previous queue state.");
        }
    }

    private static bool IsInteger(JToken? value, int minimum)
        => value is JValue { Type: JTokenType.Integer, Value: long number } && number >= minimum && number <= int.MaxValue;

    private static bool HasAmbiguousFields(JObject value)
        => value.Properties().Select(property => property.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.Count;

    internal static async Task<List<T>> ReadAllAsync<T>(Func<int, int, Task<(int Page, int PageSize, int Total, List<T> Records)>> fetch,
        Func<T, int> identity, CancellationToken ct)
    {
        var items = new List<T>();
        var seen = new HashSet<int>();
        int? total = null;
        var size = 1000;
        for (var page = 1; ; page++)
        {
            ct.ThrowIfCancellationRequested();
            var response = await fetch(page, size);
            if (response.Page != page || response.PageSize <= 0 || page > 1 && response.PageSize != size || response.Total < 0 || total.HasValue && response.Total != total
                || response.Records.Count > response.PageSize)
                throw new IOException("Arr queue pagination is inconsistent; preserving previous queue state.");
            total ??= response.Total;
            size = response.PageSize;
            foreach (var item in response.Records)
            {
                var id = identity(item);
                if (id <= 0 || !seen.Add(id)) throw new IOException("Arr queue page has an invalid or repeated identity; snapshot is incomplete.");
            }
            items.AddRange(response.Records);
            if (items.Count == total) return items;
            if (items.Count > total || response.Records.Count == 0 || response.Records.Count < size)
                throw new IOException("Arr queue ended before its advertised total; snapshot is incomplete.");
        }
    }
}

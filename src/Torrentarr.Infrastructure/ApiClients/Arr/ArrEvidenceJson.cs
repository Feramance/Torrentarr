using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrEvidenceJson
{
    internal static JToken Read(string? content, DateParseHandling dateParseHandling = DateParseHandling.DateTime)
    {
        var json = content ?? "";
        RequireStandardJson(json);
        using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = dateParseHandling };
        var evidence = JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read()) throw new JsonSerializationException("Unexpected trailing Arr evidence.");
        return evidence;
    }

    internal static IEnumerable<JObject> ReadArrayRows(string? content)
    {
        var json = content ?? "";
        RequireStandardJson(json);
        using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
        if (!reader.Read() || reader.TokenType != JsonToken.StartArray)
            throw new JsonSerializationException("Invalid Arr array evidence.");
        var settings = new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
        while (reader.Read())
        {
            if (reader.TokenType == JsonToken.EndArray)
            {
                if (reader.Read()) throw new JsonSerializationException("Unexpected trailing Arr evidence.");
                yield break;
            }
            if (reader.TokenType != JsonToken.StartObject) throw new JsonSerializationException("Invalid Arr array row.");
            yield return JObject.Load(reader, settings);
        }
        throw new JsonSerializationException("Incomplete Arr array evidence.");
    }

    internal static JArray ReadHistory(string? content)
    {
        if (Read(content, DateParseHandling.None) is not JArray rows)
            throw new JsonSerializationException("Invalid Arr history inventory.");
        var ids = new HashSet<long>();
        foreach (var row in rows)
            if (row is not JObject item || item["id"] is not JValue { Type: JTokenType.Integer, Value: long id }
                || id is <= 0 or > int.MaxValue || !ids.Add(id)
                || ArrQueuePaging.HasAmbiguousFields(item))
                throw new JsonSerializationException("Invalid or repeated Arr history identity.");
        return rows;
    }

    private static void RequireStandardJson(string content)
    {
        // JsonTextReader accepts JavaScript extensions (single quotes, comments, hexadecimal
        // numbers, trailing commas). Validate JSON syntax without allocating a second DOM.
        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(content));
            while (reader.Read()) { }
        }
        catch (System.Text.Json.JsonException)
        {
            throw new JsonSerializationException("Invalid Arr JSON evidence.");
        }
    }
}

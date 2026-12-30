using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrEvidenceJson
{
    // Stock Arr command/history evidence uses an ISO timestamp with an explicit UTC/offset.
    internal static DateTimeOffset? ExplicitTime(JToken? token) => token switch
    {
        JValue { Value: DateTime date } when date.Kind != DateTimeKind.Unspecified => new DateTimeOffset(date),
        JValue { Value: DateTimeOffset date } => date,
        JValue { Value: string text } when (text.EndsWith('Z') || text.Length > 6 && text[^6] is '+' or '-' && text[^3] == ':')
            && DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date) => date,
        _ => null
    };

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
            // Keep the UTF-8 validation buffer bounded by the largest individual token, not
            // the complete catalog. Carry the reader state and any unfinished token forward.
            if (content.Length <= 16 * 1024)
            {
                var smallReader = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(content));
                while (smallReader.Read()) { }
                return;
            }
            var encoder = Encoding.UTF8.GetEncoder();
            var buffer = new byte[64 * 1024];
            var state = new System.Text.Json.JsonReaderState();
            var offset = 0;
            var buffered = 0;
            while (true)
            {
                encoder.Convert(content.AsSpan(offset), buffer.AsSpan(buffered), flush: true,
                    out var charsUsed, out var bytesUsed, out var complete);
                offset += charsUsed;
                buffered += bytesUsed;
                var reader = new System.Text.Json.Utf8JsonReader(buffer.AsSpan(0, buffered), complete, state);
                while (reader.Read()) { }
                if (complete) return;
                state = reader.CurrentState;
                var consumed = checked((int)reader.BytesConsumed);
                buffered -= consumed;
                buffer.AsSpan(consumed, buffered).CopyTo(buffer);
                // A long token or whitespace run may fill a buffer without consuming anything.
                // Leave room for a complete UTF-8 scalar on the next encoding call.
                if (buffer.Length - buffered < 4)
                    Array.Resize(ref buffer, checked(buffer.Length * 2));
            }
        }
        catch (System.Text.Json.JsonException)
        {
            throw new JsonSerializationException("Invalid Arr JSON evidence.");
        }
    }
}

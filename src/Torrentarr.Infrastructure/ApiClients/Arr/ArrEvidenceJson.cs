using System.Buffers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrEvidenceJson
{
    private static readonly DefaultJsonNameTable EvidenceFieldNames = CreateFieldNames();

    private static DefaultJsonNameTable CreateFieldNames()
    {
        var names = new DefaultJsonNameTable();
        // Fixed wire-schema names only; never intern arbitrary response names or values.
        foreach (var name in new[] { "id", "name", "status", "body", "files", "downloadId", "downloadClientId", "downloadClient",
            "clientUserAgent", "result", "queued", "started", "ended", "duration", "message", "exception", "trigger", "stateChangeTime",
            "eventType", "date", "data", "movieId", "seriesId", "episodeId", "artistId", "albumId", "trackId", "authorId", "bookId",
            "path", "droppedPath", "importedPath", "quality", "qualityProfileId", "customFormats", "customFormatScore", "title", "size",
            "page", "pageSize", "totalRecords", "records", "trackedDownloadState", "trackedDownloadStatus", "outputPath", "statusMessages" })
            names.Add(name);
        return names;
    }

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
        using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = dateParseHandling, PropertyNameTable = EvidenceFieldNames };
        var evidence = JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read()) throw new JsonSerializationException("Unexpected trailing Arr evidence.");
        return evidence;
    }

    internal static IEnumerable<JObject> ReadArrayRows(string? content)
    {
        var json = content ?? "";
        RequireStandardJson(json);
        foreach (var row in ReadArrayRowsCore(new StringReader(json), CancellationToken.None)) yield return row;
    }

    internal static JToken Read(Func<TextReader> open, CancellationToken ct)
    {
        using (var validation = open()) RequireStandardJson(validation, ct);
        using var reader = new JsonTextReader(open()) { DateParseHandling = DateParseHandling.None, PropertyNameTable = EvidenceFieldNames };
        ct.ThrowIfCancellationRequested();
        var evidence = JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        ct.ThrowIfCancellationRequested();
        if (reader.Read()) throw new JsonSerializationException("Unexpected trailing Arr evidence.");
        return evidence;
    }

    internal static IEnumerable<JObject> ReadArrayRows(Func<TextReader> open, CancellationToken ct)
    {
        using (var validation = open()) RequireStandardJson(validation, ct);
        foreach (var row in ReadArrayRowsCore(open(), ct)) yield return row;
    }

    private static IEnumerable<JObject> ReadArrayRowsCore(TextReader text, CancellationToken ct)
    {
        using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, PropertyNameTable = EvidenceFieldNames };
        ct.ThrowIfCancellationRequested();
        if (!reader.Read() || reader.TokenType != JsonToken.StartArray)
            throw new JsonSerializationException("Invalid Arr array evidence.");
        var settings = new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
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
        => ReadHistory(() => new StringReader(content ?? ""), null, CancellationToken.None);

    internal static JArray ReadHistory(ArrCatalogBody body, Func<JObject, bool>? retain, CancellationToken ct)
        => ReadHistory(body.OpenReader, retain, ct);

    // Validate every event, including those outside the requested positive-evidence scope.
    // A malformed or repeated off-scope event must not turn a partial body into trusted evidence.
    private static JArray ReadHistory(Func<TextReader> open, Func<JObject, bool>? retain, CancellationToken ct)
    {
        var result = new JArray();
        var ids = new HashSet<long>();
        foreach (var item in ReadArrayRows(open, ct))
        {
            if (item["id"] is not JValue { Type: JTokenType.Integer, Value: long id } || id is <= 0 or > int.MaxValue
                || !ids.Add(id) || ArrQueuePaging.HasAmbiguousFields(item))
                throw new JsonSerializationException("Invalid or repeated Arr history identity.");
            if (retain == null || retain(item)) result.Add(item);
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    internal static Func<JObject, bool> HistoryForDownload(string hash) => item => item["downloadId"] is JValue { Value: string id }
        && string.Equals(hash, id, StringComparison.OrdinalIgnoreCase);

    private static void RequireStandardJson(TextReader content, CancellationToken ct)
    {
        // Decode in small chunks, carrying an unfinished UTF-8 token and JSON reader state
        // across boundaries. The byte buffer grows only for one individually large token.
        const int CharChunk = 16 * 1024;
        var chars = ArrayPool<char>.Shared.Rent(CharChunk);
        byte[]? initialBuffer = null;
        try
        {
            var encoder = Encoding.UTF8.GetEncoder();
            var buffer = initialBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            var state = new System.Text.Json.JsonReaderState();
            var buffered = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var count = content.ReadBlock(chars, 0, CharChunk);
                var final = count == 0;
                var offset = 0;
                do
                {
                    encoder.Convert(chars.AsSpan(offset, count - offset), buffer.AsSpan(buffered), flush: final,
                        out var charsUsed, out var bytesUsed, out var complete);
                    offset += charsUsed;
                    buffered += bytesUsed;
                    var reader = new System.Text.Json.Utf8JsonReader(buffer.AsSpan(0, buffered), final && complete, state);
                    while (reader.Read()) { }
                    if (final && complete) return;
                    state = reader.CurrentState;
                    var consumed = checked((int)reader.BytesConsumed);
                    buffered -= consumed;
                    buffer.AsSpan(consumed, buffered).CopyTo(buffer);
                    if (buffer.Length - buffered < 4) Array.Resize(ref buffer, checked(buffer.Length * 2));
                } while (offset < count || final);
            }
        }
        catch (System.Text.Json.JsonException)
        {
            throw new JsonSerializationException("Invalid Arr JSON evidence.");
        }
        finally
        {
            // Scratch capacity may be pooled; response contents never are. If a single
            // huge token grew buffer, Array.Resize used an ordinary non-pooled array.
            if (initialBuffer != null) ArrayPool<byte>.Shared.Return(initialBuffer, clearArray: true);
            ArrayPool<char>.Shared.Return(chars, clearArray: true);
        }
    }

    private static void RequireStandardJson(string content)
    {
        // Small payloads retain the fast path. Large strings and spooled responses share the same bounded validator.
        if (content.Length > 16 * 1024)
        {
            using var reader = new StringReader(content);
            RequireStandardJson(reader, CancellationToken.None);
            return;
        }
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

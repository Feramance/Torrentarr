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

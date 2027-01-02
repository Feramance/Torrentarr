using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrCommandReceipt
{
    private static JObject? Read(string? content)
    {
        try
        {
            return ArrEvidenceJson.Read(content, DateParseHandling.None) is JObject command
                && command.Properties().Count(property => property.Name.Equals("id", StringComparison.OrdinalIgnoreCase)) == 1
                && command["id"] is JValue { Type: JTokenType.Integer, Value: long id } && id is > 0 and <= int.MaxValue
                ? command : null;
        }
        catch (JsonException) { return null; }
    }

    internal static int? ReadId(string? content) => Read(content)?["id"]?.Value<int>();

    internal static long? ReadQueuedAt(string? content)
    {
        var command = Read(content);
        if (command == null || command.Properties().Count(property => property.Name.Equals("queued", StringComparison.OrdinalIgnoreCase)) != 1)
            return null;
        var queued = ArrEvidenceJson.ExplicitTime(command["queued"])?.ToUnixTimeSeconds();
        return queued is > 0 ? queued : null;
    }

    internal static CommandResponse ReadResponse(string? content)
    {
        try { return Read(content)?.ToObject<CommandResponse>() ?? throw InvalidReceipt(); }
        catch (JsonException) { throw InvalidReceipt(); }
    }

    internal static bool Confirm(RestResponse response) => !response.IsSuccessful ? false
        : ReadId(response.Content).HasValue ? true : throw InvalidReceipt();

    private static IOException InvalidReceipt() => new("Arr returned an invalid command receipt; acceptance is unknown.");
}

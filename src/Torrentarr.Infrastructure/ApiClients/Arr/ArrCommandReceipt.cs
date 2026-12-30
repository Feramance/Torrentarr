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
        var queued = command["queued"];
        if (queued?.Type != JTokenType.String || !DateTimeOffset.TryParse(queued.Value<string>(),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var value)) return null;
        return value.ToUnixTimeSeconds() > 0 ? value.ToUnixTimeSeconds() : null;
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

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrCommandInventory
{
    internal static JArray Read(string? content)
    {
        try { return Validate(ArrEvidenceJson.Read(content, DateParseHandling.None)); }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException) { throw InvalidInventory(); }
    }

    internal static JObject ReadSingle(string? content, int expectedId)
    {
        try
        {
            if (ArrEvidenceJson.Read(content, DateParseHandling.None) is not JObject command
                || !ValidCommand(command) || command["id"]!.Value<int>() != expectedId)
                throw InvalidInventory();
            return command;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException) { throw InvalidInventory(); }
    }

    internal static List<CommandStatus> ReadTyped(string? content)
    {
        try { return Read(content).ToObject<List<CommandStatus>>() ?? throw InvalidInventory(); }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException) { throw InvalidInventory(); }
    }

    internal static JArray Validate(JToken evidence)
    {
        if (evidence is not JArray rows) throw InvalidInventory();
        var ids = new HashSet<int>();
        foreach (var row in rows)
            if (row is not JObject command || !ValidCommand(command) || !ids.Add(command["id"]!.Value<int>()))
                throw InvalidInventory();
        return rows;
    }

    internal static bool IsActive(string? status) => status?.ToLowerInvariant() switch
    {
        "queued" or "started" or "running" => true,
        "completed" or "failed" or "aborted" or "cancelled" or "canceled" or "orphaned" => false,
        _ => throw InvalidInventory()
    };

    private static bool ValidCommand(JObject command)
    {
        if (HasAmbiguousFields(command)
            || command["id"] is not JValue { Type: JTokenType.Integer, Value: long id } || id is < 1 or > int.MaxValue
            || !CommandName(command["name"]) || !NonblankString(command["status"])
            || !Optional(command, "clientUserAgent", JTokenType.String, JTokenType.Null)
            || !Optional(command, "result", JTokenType.String, JTokenType.Integer, JTokenType.Null)
            || !Optional(command, "queued", JTokenType.String, JTokenType.Date, JTokenType.Null)
            || !Optional(command, "body", JTokenType.Object, JTokenType.Null))
            return false;
        // An unknown status is not evidence that a command is inactive.
        _ = IsActive(command["status"]!.Value<string>());
        if (command["body"] is JObject body)
        {
            if (HasAmbiguousFields(body)) return false;
            if (body.Property("name", StringComparison.OrdinalIgnoreCase) is { } name
                && (name.Name != "name" || !CommandName(name.Value)
                    || !string.Equals(name.Value.Value<string>(), command["name"]!.Value<string>(), StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    // Stock command names are GetType().Name without the Command suffix, not display labels.
    private static bool CommandName(JToken? value)
        => value?.Type == JTokenType.String && value.Value<string>() is { Length: > 0 } name
            && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_');

    private static bool NonblankString(JToken? value)
        => value?.Type == JTokenType.String && !string.IsNullOrWhiteSpace(value.Value<string>());

    private static bool Optional(JObject item, string name, params JTokenType[] types)
        => item.Property(name, StringComparison.OrdinalIgnoreCase) is not { } property
            || property.Name == name && types.Contains(property.Value.Type);

    private static bool HasAmbiguousFields(JObject value)
        => value.Properties().Select(property => property.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.Count;

    private static IOException InvalidInventory() => new("Arr returned incomplete or invalid command evidence.");
}

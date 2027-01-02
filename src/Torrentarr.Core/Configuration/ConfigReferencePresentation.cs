using Newtonsoft.Json.Linq;

namespace Torrentarr.Core.Configuration;

public static class ConfigReferencePresentation
{
    public static string? CanonicalId(IEnumerable<string> configured, string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        var matches = configured.Where(name => name.Equals(id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    // Only the serialized view is changed. Keep unresolved references and the saved configuration intact.
    public static JObject Canonicalize(TorrentarrConfig config, JObject document, bool flat = true)
    {
        var clients = config.TorrentClients.Keys;
        var arrs = config.ArrInstances.Keys;
        if (document["Trackers"] is JArray trackers)
            foreach (var tracker in trackers.OfType<JObject>())
            {
                CanonicalizeScope(tracker["ClientIds"], clients);
                CanonicalizeScope(tracker["ArrInstances"], arrs);
            }
        var integrations = flat ? document : document["ArrInstances"] as JObject;
        foreach (var arr in arrs)
            CanonicalizeDestinations(integrations?[arr], clients);
        if (!flat && document["Arrs"] is JArray legacyArrs)
            foreach (var arr in legacyArrs)
                CanonicalizeDestinations(arr, clients);
        return document;
    }

    private static void CanonicalizeDestinations(JToken? arr, IEnumerable<string> clients)
    {
        if (arr?["Torrent"]?["FailedTorrentDestinations"] is not JArray routes) return;
        foreach (var route in routes.OfType<JObject>())
            if (route["Client"]?.Type == JTokenType.String && route["Client"]!.Value<string>() is { } id
                && CanonicalId(clients, id) is { } name)
                route["Client"] = name;
    }

    private static void CanonicalizeScope(JToken? value, IEnumerable<string> configured)
    {
        if (value is not JArray ids) return;
        for (var i = 0; i < ids.Count; i++)
            if (ids[i].Type == JTokenType.String && ids[i].Value<string>() is { } id
                && CanonicalId(configured, id) is { } name)
                ids[i] = name;
    }
}

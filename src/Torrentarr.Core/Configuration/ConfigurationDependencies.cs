using Newtonsoft.Json.Linq;

namespace Torrentarr.Core.Configuration;

// Scope only fields whose consumers are known to be independent. All other fields
// (including ownership, tracker rules, storage, endpoints, and protection policies)
// remain dependencies. This deliberately fails conservative for new schema fields.
internal static class ConfigurationDependencies
{
    internal static JObject ForArr(TorrentarrConfig config, string instance)
    {
        var result = JObject.FromObject(config);
        result.Remove("WebUI");
        result.Remove("Arrs"); // Derived duplicate of ArrInstances, not an independent dependency.
        if (result["Settings"] is JObject settings) settings.Remove("ConsoleLevel");
        if (result["ArrInstances"] is JObject instances)
            foreach (var other in instances.Properties())
                if (!string.Equals(other.Name, instance, StringComparison.OrdinalIgnoreCase)
                    && other.Value["EntrySearch"] is JObject search)
                {
                    search.Remove("SearchLimit");
                    search.Remove("SearchRequestsEvery");
                }
        return result;
    }
}

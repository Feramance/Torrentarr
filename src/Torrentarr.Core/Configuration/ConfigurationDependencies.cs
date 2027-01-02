using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Torrentarr.Core.Configuration;

public sealed record ConfigurationComponentRevision(long Revision, string Fingerprint);

// All unknown/shared settings remain dependencies. Only explicitly independent
// presentation and per-Arr pacing fields are removed from the common fingerprint.
public static class ConfigurationDependencies
{
    public static Dictionary<string, ConfigurationComponentRevision> Calculate(string json, long revision,
        IReadOnlyDictionary<string, ConfigurationComponentRevision>? previous = null)
    {
        var config = JObject.Parse(json);
        config.Remove("WebUI");
        config.Remove("Arrs");
        if (config["Settings"] is JObject settings)
        {
            settings.Remove("ConsoleLevel");
            settings.Remove("Logging");
        }

        var pacing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (config["ArrInstances"] is JObject instances)
            foreach (var instance in instances.Properties())
            {
                var search = instance.Value["EntrySearch"] as JObject;
                pacing[instance.Name] = Hash(new JArray(search?["SearchLimit"] ?? JValue.CreateNull(), search?["SearchRequestsEvery"] ?? JValue.CreateNull()).ToString(Formatting.None));
                search?.Remove("SearchLimit");
                search?.Remove("SearchRequestsEvery");
            }

        var shared = Hash(config.ToString(Formatting.None));
        var result = new Dictionary<string, ConfigurationComponentRevision>(StringComparer.OrdinalIgnoreCase);
        Add(string.Empty, shared);
        foreach (var (name, value) in pacing) Add(name, Hash(shared + value));
        return result;

        void Add(string name, string fingerprint)
        {
            result[name] = previous != null && previous.TryGetValue(name, out var old) && old.Fingerprint == fingerprint
                ? old : new(revision, fingerprint);
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

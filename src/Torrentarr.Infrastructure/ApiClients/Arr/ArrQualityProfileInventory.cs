using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal sealed record ArrQualityProfileInventory(List<QualityProfile> Profiles, bool Verified)
{
    internal static ArrQualityProfileInventory Read(RestResponse response)
    {
        if (!response.IsSuccessful || string.IsNullOrWhiteSpace(response.Content))
            return new([], false);

        var json = JsonConvert.DeserializeObject<JToken>(response.Content, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
        if (json is null || json.Type == JTokenType.Null) return new([], false);
        var profiles = json.ToObject<List<QualityProfile>>() ?? [];
        // A successful HTTP response alone is not proof of a complete inventory.
        var verified = response.StatusCode == HttpStatusCode.OK && json is JArray rows
            && rows.All(row => row is JObject profile
                && profile.GetValue("id", StringComparison.OrdinalIgnoreCase)?.Type == JTokenType.Integer
                && profile.GetValue("name", StringComparison.OrdinalIgnoreCase)?.Type == JTokenType.String)
            && profiles.All(profile => profile is { Id: > 0 } && !string.IsNullOrWhiteSpace(profile.Name))
            && profiles.Select(profile => profile.Id).Distinct().Count() == profiles.Count;
        return new(profiles, verified);
    }
}

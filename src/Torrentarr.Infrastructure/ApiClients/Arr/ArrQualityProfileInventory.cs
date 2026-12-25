using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal sealed record ArrQualityProfileInventory(List<QualityProfile> Profiles, bool Verified)
{
    internal List<QualityProfile> RequireVerified() => Verified ? Profiles
        : throw new IOException("Arr quality profile inventory is incomplete or invalid.");

    internal static ArrQualityProfileInventory Read(RestResponse response)
    {
        if (!response.IsSuccessful || response.StatusCode != HttpStatusCode.OK) return new([], false);
        try
        {
            if (ArrEvidenceJson.Read(response.Content, DateParseHandling.None) is not JArray rows) return new([], false);
            var ids = new HashSet<int>();
            foreach (var row in rows)
            {
                if (row is not JObject profile || HasAmbiguousFields(profile)
                    || !PositiveInteger(profile["id"]) || !ids.Add(profile["id"]!.Value<int>())
                    || profile["name"]?.Type != JTokenType.String || profile["name"]!.Value<string>() is not { } name
                    || string.IsNullOrWhiteSpace(name)
                    || !Optional(profile, "minFormatScore", value => value.Type == JTokenType.Null || Integer(value))
                    || !Optional(profile, "cutoff", value => value.Type == JTokenType.Null || Integer(value) && value.Value<int>() >= 0)
                    || !Optional(profile, "upgradeAllowed", value => value.Type == JTokenType.Boolean))
                    return new([], false);
            }
            var profiles = rows.ToObject<List<QualityProfile>>();
            return profiles == null ? new([], false) : new(profiles, true);
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            return new([], false);
        }
    }

    internal static bool PositiveInteger(JToken? value) => Integer(value) && value!.Value<int>() > 0;

    private static bool Integer(JToken? value) => value is JValue { Type: JTokenType.Integer, Value: long number }
        && number is >= int.MinValue and <= int.MaxValue;

    internal static bool HasAmbiguousFields(JObject value) => value.Properties().Select(property => property.Name)
        .Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.Count;

    private static bool Optional(JObject item, string name, Func<JToken, bool> valid)
        => item.Property(name, StringComparison.OrdinalIgnoreCase) is not { } property
            || property.Name == name && valid(property.Value);
}

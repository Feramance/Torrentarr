using System.Globalization;
using System.Net;
using Torrentarr.Infrastructure.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

/// <summary>
/// GET raw Arr JSON, set <c>qualityProfileId</c>, PUT the full payload so tags,
/// metadata profile, and other unmapped fields are not wiped by a sparse DTO.
/// </summary>
internal static class ArrQualityProfilePut
{
    internal static void ApplyQualityProfileId(JObject resource, int qualityProfileId) =>
        resource["qualityProfileId"] = qualityProfileId;

    internal static T? ReadMedia<T>(RestResponse response, int id, string mediaField) where T : class
    {
        try { return ReadResource(response, id, mediaField)?.ToObject<T>(); }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException) { return null; }
    }

    private static JObject? ReadResource(RestResponse response, int id, string mediaField)
    {
        if (!response.IsSuccessful || response.StatusCode != HttpStatusCode.OK || id <= 0) return null;
        try
        {
            return ArrEvidenceJson.Read(response.Content, DateParseHandling.None) is JObject resource
                && !ArrQualityProfileInventory.HasAmbiguousFields(resource)
                && ArrQualityProfileInventory.PositiveInteger(resource["id"]) && resource["id"]!.Value<int>() == id
                && ArrQualityProfileInventory.PositiveInteger(resource["qualityProfileId"])
                && MediaIdentity(resource, mediaField) != null ? resource : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? MediaIdentity(JObject resource, string mediaField)
    {
        var identity = resource[mediaField];
        if (mediaField is "tmdbId" or "tvdbId")
            return ArrQualityProfileInventory.PositiveInteger(identity) ? identity!.Value<int>().ToString(CultureInfo.InvariantCulture) : null;
        return identity?.Type == JTokenType.String && identity.Value<string>() is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
    }

    internal static async Task<bool> UpdateAsync(
        RestClient client,
        string apiKey,
        string resourcePath,
        int mediaId,
        string mediaField,
        int qualityProfileId,
        CancellationToken ct, int? expectedProfileId = null, bool singleSubmission = false, string? expectedMedia = null)
    {
        if (mediaId <= 0 || qualityProfileId <= 0) return false;
        var get = new RestRequest(resourcePath, Method.Get);
        get.AddHeader("X-Api-Key", apiKey);
        var getResponse = await ArrClientResponse.ExecuteAsync(client, get, ct);
        var resource = ReadResource(getResponse, mediaId, mediaField);
        if (resource == null) return false;

        // Recheck the same raw payload we will PUT, so a newly observed manual change is preserved.
        if (expectedProfileId.HasValue && resource.Value<int>("qualityProfileId") != expectedProfileId) return false;
        if (expectedMedia != null && MediaIdentity(resource, mediaField) != expectedMedia) return false;
        ApplyQualityProfileId(resource, qualityProfileId);

        var put = new RestRequest(resourcePath, Method.Put);
        put.AddHeader("X-Api-Key", apiKey);
        put.AddStringBody(resource.ToString(Formatting.None), DataFormat.Json);
        using var profile = WorkerHistory.ProfileChange(expectedProfileId, qualityProfileId);
        var putResponse = singleSubmission
            ? await ArrClientResponse.ExecuteOnceAsync(client, put, ct)
            : await ArrClientResponse.ExecuteAsync(client, put, ct);
        return putResponse.IsSuccessful;
    }
}

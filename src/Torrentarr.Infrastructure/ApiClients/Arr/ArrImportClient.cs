using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal interface IArrImportClient : IDisposable
{
    // Active-only command reads still validate the complete native response before returning.
    Task<JToken> ReadImportAsync(string resource, CancellationToken ct, Func<JObject, bool>? retainHistory = null, bool activeCommandsOnly = false);
    Task<bool> AnyMediaCatalogRowAsync(Func<JObject, bool> matches, CancellationToken ct)
        => throw new NotSupportedException("Historical movie/series catalog evidence is unsupported by this Arr.");
    Task<int> SubmitImportAsync(JArray files, string mode, CancellationToken ct);
}

internal sealed class ImportSubmissionRejectedException(HttpStatusCode status)
    : IOException($"Arr rejected ManualImport (HTTP {(int)status}).");

internal static class ArrImportClient
{
    internal static IArrImportClient Create(ArrInstanceConfig config) => config.Type.ToLowerInvariant() switch
    {
        "radarr" => new RadarrClient(config.URI, config.APIKey, config.SkipTLSVerify),
        "sonarr" => new SonarrClient(config.URI, config.APIKey, config.SkipTLSVerify),
        "lidarr" => new LidarrClient(config.URI, config.APIKey, config.SkipTLSVerify),
        "readarr" => new ReadarrClient(config.URI, config.APIKey, config.SkipTLSVerify),
        _ => throw new InvalidOperationException("Unknown Arr type: " + config.Type)
    };

    internal static async Task<JToken> ReadAsync(RestClient client, RestRequest request, CancellationToken ct, bool returnInternalServerError = false, Func<JObject, bool>? retainHistory = null, bool activeCommandsOnly = false)
    {
        var query = request.Resource.IndexOfAny(['?', '#']);
        var route = query < 0 ? request.Resource : request.Resource[..query];
        if (activeCommandsOnly && route.EndsWith("/command", StringComparison.OrdinalIgnoreCase))
        {
            using var body = await ArrCatalogBody.FetchAsync(client, request, "GET " + route, ct, returnInternalServerError);
            return ArrCommandInventory.ReadActive(body, ct);
        }
        if (route.EndsWith("/history/since", StringComparison.OrdinalIgnoreCase))
        {
            using var body = await ArrCatalogBody.FetchAsync(client, request, "GET " + route, ct, returnInternalServerError);
            return ArrEvidenceJson.ReadHistory(body, retainHistory, ct);
        }
        var response = await ArrClientResponse.ExecuteAsync(client, request, ct, returnInternalServerError);
        ArrClientResponse.EnsureSuccess(response, $"GET {route}");
        if (route.EndsWith("/command", StringComparison.OrdinalIgnoreCase))
            return ArrCommandInventory.Read(response.Content);
        var command = route.LastIndexOf("/command/", StringComparison.OrdinalIgnoreCase);
        if (command >= 0)
        {
            if (!int.TryParse(route[(command + "/command/".Length)..], out var id) || id <= 0)
                throw new IOException("Invalid command evidence request.");
            return ArrCommandInventory.ReadSingle(response.Content, id);
        }
        return ArrEvidenceJson.Read(response.Content ?? throw new IOException("Missing import evidence."),
            route.EndsWith("/queue", StringComparison.OrdinalIgnoreCase) ? DateParseHandling.None : DateParseHandling.DateTime);
    }

    internal static async Task<bool> AnyMediaCatalogRowAsync(RestClient client, RestRequest request, string entity,
        string externalId, Func<JObject, bool> valid, Func<JObject, bool> matches, CancellationToken ct)
    {
        using var body = await ArrCatalogBody.FetchAsync(client, request, "GET " + request.Resource, ct);
        var found = false;
        // Validate every row even after a match. Keep only the boolean across the streaming stage.
        ArrCatalogInventory.Visit<JObject>(body, entity, externalId, numericExternalId: true, valid,
            row => found |= matches(row), () => found = false, ct);
        return found;
    }

    internal static async Task<int> SubmitAsync(RestClient client, RestRequest request, JArray files, string mode, CancellationToken ct)
    {
        // Lidarr's replaceExistingFiles deletes the whole album; normal upgrades already replace selected track files.
        request.AddStringBody(new JObject { ["name"] = "ManualImport", ["importMode"] = mode, ["replaceExistingFiles"] = false, ["files"] = files }
            .ToString(Newtonsoft.Json.Formatting.None), DataFormat.Json);
        // A durable claim exists before this call. Never retry an uncertain import POST.
        var response = await ArrClientResponse.ExecuteOnceAsync(client, request, ct);
        if (response.ResponseStatus is ResponseStatus.Completed or ResponseStatus.Error && response.StatusCode is
            HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new ImportSubmissionRejectedException(response.StatusCode);
        ArrClientResponse.EnsureSuccess(response, "POST ManualImport");
        var id = ArrCommandReceipt.ReadId(response.Content) ?? throw new IOException("Arr returned an invalid command receipt; acceptance is unknown.");
        await ArrActivityTracking.RecordAcceptedAsync(request, response, ConfigMutationGuard.DispatchedActionToken(ct));
        return id;
    }
}

public partial class RadarrClient : IArrImportClient
{
    async Task<JToken> IArrImportClient.ReadImportAsync(string resource, CancellationToken ct, Func<JObject, bool>? retainHistory, bool activeCommandsOnly)
    {
        var request = new RestRequest("/api/v3/" + resource, Method.Get);
        AddApiKeyHeader(request);
        return await ArrImportClient.ReadAsync(_client, request, ct, retainHistory: retainHistory, activeCommandsOnly: activeCommandsOnly);
    }

    async Task<bool> IArrImportClient.AnyMediaCatalogRowAsync(Func<JObject, bool> matches, CancellationToken ct)
    {
        var request = new RestRequest("/api/v3/movie", Method.Get);
        AddApiKeyHeader(request);
        return await ArrImportClient.AnyMediaCatalogRowAsync(_client, request, "movie", "tmdbId", ArrCatalogInventory.ValidMovieState, matches, ct);
    }

    async Task<int> IArrImportClient.SubmitImportAsync(JArray files, string mode, CancellationToken ct)
    {
        var request = new RestRequest("/api/v3/command", Method.Post);
        AddApiKeyHeader(request);
        return await ArrImportClient.SubmitAsync(_client, request, files, mode, ct);
    }
}

public partial class SonarrClient : IArrImportClient
{
    async Task<JToken> IArrImportClient.ReadImportAsync(string resource, CancellationToken ct, Func<JObject, bool>? retainHistory, bool activeCommandsOnly)
    {
        var request = await CreateRequestAsync(resource, Method.Get, ct);
        AddApiKeyHeader(request);
        var episodeInventory = resource.StartsWith("episode?seriesId=", StringComparison.Ordinal);
        if (episodeInventory && request.Resource.Contains("/v3/")) request.AddQueryParameter("includeEpisodeFile", "false");
        var episodeEvidence = episodeInventory || resource.StartsWith("episode/", StringComparison.Ordinal) || resource.StartsWith("episodefile/", StringComparison.Ordinal);
        return await ArrImportClient.ReadAsync(_client, request, ct, returnInternalServerError: episodeEvidence, retainHistory: retainHistory, activeCommandsOnly: activeCommandsOnly);
    }

    async Task<bool> IArrImportClient.AnyMediaCatalogRowAsync(Func<JObject, bool> matches, CancellationToken ct)
    {
        var request = await CreateRequestAsync("series", Method.Get, ct);
        AddApiKeyHeader(request);
        return await ArrImportClient.AnyMediaCatalogRowAsync(_client, request, "series", "tvdbId", ArrCatalogInventory.ValidSeriesState, matches, ct);
    }

    async Task<int> IArrImportClient.SubmitImportAsync(JArray files, string mode, CancellationToken ct)
    {
        var request = await CreateRequestAsync("command", Method.Post, ct);
        AddApiKeyHeader(request);
        return await ArrImportClient.SubmitAsync(_client, request, files, mode, ct);
    }
}

public partial class LidarrClient : IArrImportClient
{
    async Task<JToken> IArrImportClient.ReadImportAsync(string resource, CancellationToken ct, Func<JObject, bool>? retainHistory, bool activeCommandsOnly)
    {
        var request = new RestRequest("/api/v1/" + resource, Method.Get);
        AddApiKeyHeader(request);
        return await ArrImportClient.ReadAsync(_client, request, ct, retainHistory: retainHistory, activeCommandsOnly: activeCommandsOnly);
    }

    async Task<int> IArrImportClient.SubmitImportAsync(JArray files, string mode, CancellationToken ct)
    {
        var request = new RestRequest("/api/v1/command", Method.Post);
        AddApiKeyHeader(request);
        return await ArrImportClient.SubmitAsync(_client, request, files, mode, ct);
    }
}

public partial class ReadarrClient : IArrImportClient
{
    async Task<JToken> IArrImportClient.ReadImportAsync(string resource, CancellationToken ct, Func<JObject, bool>? retainHistory, bool activeCommandsOnly)
    {
        var request = new RestRequest("/api/v1/" + resource, Method.Get);
        AddApiKeyHeader(request);
        return await ArrImportClient.ReadAsync(_client, request, ct, retainHistory: retainHistory, activeCommandsOnly: activeCommandsOnly);
    }

    async Task<int> IArrImportClient.SubmitImportAsync(JArray files, string mode, CancellationToken ct)
    {
        var request = new RestRequest("/api/v1/command", Method.Post);
        AddApiKeyHeader(request);
        return await ArrImportClient.SubmitAsync(_client, request, files, mode, ct);
    }
}

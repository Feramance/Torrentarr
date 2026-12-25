using Newtonsoft.Json.Linq;
using RestSharp;
namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal interface IArrActivityClient : IDisposable
{
    Task<JArray> ReadActivityAsync(string resource, CancellationToken ct);
}

internal static class ArrActivityResponse
{
    internal static async Task<JArray> ReadAsync(RestClient client, RestRequest request, CancellationToken ct)
    {
        var response = await ArrClientResponse.ExecuteAsync(client, request, ct);
        var route = request.Resource.Split('?', '#')[0];
        ArrClientResponse.EnsureSuccess(response, "GET activity evidence " + route);
        if (route.EndsWith("/command", StringComparison.OrdinalIgnoreCase))
            return ArrCommandInventory.Read(response.Content);
        if (route.EndsWith("/history/since", StringComparison.OrdinalIgnoreCase))
            return ArrEvidenceJson.ReadHistory(response.Content);
        return ArrEvidenceJson.Read(response.Content ?? throw new IOException("Missing activity evidence")) as JArray
            ?? throw new IOException("Invalid activity evidence.");
    }
}

public partial class RadarrClient
{
    void IDisposable.Dispose() => _client.Dispose();
    async Task<JArray> IArrActivityClient.ReadActivityAsync(string resource, CancellationToken ct)
    {
        var request = new RestRequest("/api/v3/" + resource, Method.Get);
        AddApiKeyHeader(request);
        return await ArrActivityResponse.ReadAsync(_client, request, ct);
    }
}

public partial class SonarrClient
{
    void IDisposable.Dispose() => _client.Dispose();
    async Task<JArray> IArrActivityClient.ReadActivityAsync(string resource, CancellationToken ct)
    {
        var request = await CreateRequestAsync(resource, Method.Get, ct);
        AddApiKeyHeader(request);
        return await ArrActivityResponse.ReadAsync(_client, request, ct);
    }
}

public partial class LidarrClient
{
    void IDisposable.Dispose() => _client.Dispose();
    async Task<JArray> IArrActivityClient.ReadActivityAsync(string resource, CancellationToken ct)
    {
        var request = new RestRequest("/api/v1/" + resource, Method.Get);
        AddApiKeyHeader(request);
        return await ArrActivityResponse.ReadAsync(_client, request, ct);
    }
}

public partial class ReadarrClient
{
    void IDisposable.Dispose() => _client.Dispose();
    async Task<JArray> IArrActivityClient.ReadActivityAsync(string resource, CancellationToken ct)
    {
        var request = new RestRequest("/api/v1/" + resource, Method.Get);
        AddApiKeyHeader(request);
        return await ArrActivityResponse.ReadAsync(_client, request, ct);
    }
}

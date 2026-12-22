using Newtonsoft.Json;
using RestSharp;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal sealed class ArrBlocklistClient : IDisposable
{
    internal const int BatchSize = 100;
    private readonly RestClient _client;
    private readonly string _resource;
    private readonly string _apiKey;

    public ArrBlocklistClient(ArrInstanceConfig config)
    {
        _resource = config.Type.ToLowerInvariant() switch
        {
            "radarr" or "sonarr" => "/api/v3/blocklist",
            "lidarr" or "readarr" => "/api/v1/blocklist",
            _ => throw new ArgumentException("Unsupported Arr blocklist type.", nameof(config))
        };
        _apiKey = config.APIKey;
        _client = new RestClient(TlsSkipHelper.CreateRestOptions(config.URI, config.SkipTLSVerify, followRedirects: false));
    }

    public Task<List<int>> GetIdsAsync(CancellationToken ct) =>
        ArrQueuePaging.ReadAllAsync<int>((page, size) => ReadPageAsync(page, size, ct), id => id, ct, "blocklist");

    private async Task<(int Page, int PageSize, int Total, List<int> Records)> ReadPageAsync(int page, int size, CancellationToken ct)
    {
        var request = new RestRequest(_resource, Method.Get)
            .AddHeader("X-Api-Key", _apiKey)
            .AddQueryParameter("page", page)
            .AddQueryParameter("pageSize", size);
        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);
        ArrClientResponse.EnsureSuccess(response, "GET blocklist");

        var result = JsonConvert.DeserializeObject<BlocklistPage>(response.Content ?? "")
            ?? throw new InvalidDataException("Arr returned no blocklist page.");
        if (result.Records.Any(record => record == null || record.Id <= 0))
            throw new InvalidDataException("Arr returned an invalid blocklist entry ID.");
        return (result.Page, result.PageSize, result.TotalRecords, result.Records.Select(record => record.Id).ToList());
    }

    public async Task DeleteBatchAsync(int[] ids, CancellationToken ct)
    {
        var request = new RestRequest(_resource + "/bulk", Method.Delete)
            .AddHeader("X-Api-Key", _apiKey)
            .AddJsonBody(new { ids });
        // The schedule will read a fresh inventory on the next run. Do not retry an uncertain mutation.
        var response = await ArrClientResponse.ExecuteOnceAsync(_client, request, ct);
        ArrClientResponse.EnsureSuccess(response, "DELETE blocklist/bulk");
    }

    public void Dispose() => _client.Dispose();

    private sealed class BlocklistPage
    {
        [JsonProperty(Required = Required.Always)] public int Page { get; set; }
        [JsonProperty(Required = Required.Always)] public int PageSize { get; set; }
        [JsonProperty(Required = Required.Always)] public int TotalRecords { get; set; }
        [JsonProperty(Required = Required.Always)] public List<BlocklistEntry> Records { get; set; } = [];
    }

    private sealed class BlocklistEntry
    {
        [JsonProperty(Required = Required.Always)] public int Id { get; set; }
    }
}

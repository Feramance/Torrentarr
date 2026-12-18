using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Services;
using RestSharp;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

/// <summary>
/// Radarr API client using RestSharp
/// </summary>
public partial class RadarrClient : IArrActivityClient
{
    private readonly RestClient _client;
    private readonly string _apiKey;

    public RadarrClient(string baseUrl, string apiKey, bool skipTlsVerify = false, bool followRedirects = true)
    {
        _apiKey = apiKey;
        _client = new RestClient(Torrentarr.Infrastructure.Http.TlsSkipHelper.CreateRestOptions(baseUrl, skipTlsVerify, followRedirects: followRedirects));
    }

    /// <summary>
    /// Get all movies
    /// </summary>
    public async Task<List<RadarrMovie>> GetMoviesAsync(CancellationToken ct = default)
        => await ReadMoviesAsync(ct) ?? [];

    internal async Task<List<RadarrMovie>> GetMovieCatalogAsync(CancellationToken ct)
        => await ReadMoviesAsync(ct) ?? throw new InvalidDataException("Radarr did not return a movie catalog.");

    private async Task<List<RadarrMovie>?> ReadMoviesAsync(CancellationToken ct)
    {
        var request = new RestRequest("/api/v3/movie", Method.Get);
        AddApiKeyHeader(request);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);
        ArrClientResponse.EnsureSuccess(response, "GET /api/v3/movie");

        return string.IsNullOrWhiteSpace(response.Content)
            ? null
            : JsonConvert.DeserializeObject<List<RadarrMovie>>(response.Content);
    }

    /// <summary>
    /// Get system status/info
    /// </summary>
    public async Task<SystemInfo> GetSystemInfoAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/system/status", Method.Get);
        AddApiKeyHeader(request);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);
        ArrClientResponse.EnsureSuccess(response, "GET /api/v3/system/status");
        return ArrClientResponse.DeserializeOrDefault<SystemInfo>(response.Content);
    }

    /// <summary>
    /// Get movie by ID
    /// </summary>
    public async Task<RadarrMovie?> GetMovieAsync(int movieId, CancellationToken ct = default)
    {
        var request = new RestRequest($"/api/v3/movie/{movieId}", Method.Get);
        AddApiKeyHeader(request);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<RadarrMovie>(response.Content);
        }

        return null;
    }

    /// <summary>
    /// Trigger movie search
    /// </summary>
    public Task<bool> SearchMovieAsync(int movieId, CancellationToken ct = default) =>
        SearchMovieAsync(movieId, NewSearchReceipt(), reconcileOnly: false, accepted: null, ct);

    internal static string NewSearchReceipt() => $"Torrentarr/{Guid.NewGuid():N}";

    internal async Task<bool> SearchMovieAsync(int movieId, string receipt, bool reconcileOnly,
        Func<int, long?, Task>? accepted, CancellationToken ct)
    {
        async Task<bool> ConfirmAsync(int commandId, long? queuedAt = null)
        {
            if (accepted != null) await accepted(commandId, queuedAt);
            return true;
        }

        if (!reconcileOnly)
        {
            var request = new RestRequest("/api/v3/command", Method.Post);
            AddApiKeyHeader(request);
            request.AddJsonBody(new { name = "MoviesSearch", movieIds = new[] { movieId } });
            // Radarr retains this header as clientUserAgent on its command resource.
            request.AddHeader("UserAgent", receipt);

            var response = await ArrClientResponse.ExecuteOnceAsync(_client, request, ct);
            if (response.IsSuccessful)
            {
                var commandId = 0;
                try
                {
                    if (JObject.Parse(response.Content ?? "{}")["id"] is JValue { Type: JTokenType.Integer or JTokenType.String } id)
                        int.TryParse(id.Value?.ToString(), out commandId);
                }
                catch (JsonException) { }
                return await ConfirmAsync(commandId);
            }

            if ((int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.RequestTimeout)
                return false;
            ct.ThrowIfCancellationRequested();
        }

        CommandStatus? found = null;
        using var reconciliation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reconciliation.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var matches = (await GetCommandsAsync(reconciliation.Token))
                .Where(candidate => candidate.ClientUserAgent == receipt).Take(2).ToArray();
            if (matches is [var match] && match.Id > 0
                && string.Equals(match.Name, "MoviesSearch", StringComparison.OrdinalIgnoreCase)
                && match.Body is JObject body && body["movieIds"] is JArray { Count: 1 } ids
                && ids[0]?.Type == JTokenType.Integer && ids[0]!.Value<int>() == movieId)
                found = match;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Unreadable inventory cannot prove whether Radarr accepted the search.
        }
        ct.ThrowIfCancellationRequested();
        if (found != null) return await ConfirmAsync(found.Id, found.Queued?.ToUnixTimeSeconds());
        throw new RadarrSearchSubmissionUnknownException(reconcileOnly);
    }

    /// <summary>
    /// Update movie
    /// </summary>
    public async Task<RadarrMovie?> UpdateMovieAsync(RadarrMovie movie, CancellationToken ct = default)
    {
        var request = new RestRequest($"/api/v3/movie/{movie.Id}", Method.Put);
        AddApiKeyHeader(request);

        request.AddJsonBody(movie);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<RadarrMovie>(response.Content);
        }

        return null;
    }

    /// <summary>
    /// Get quality profiles
    /// </summary>
    public async Task<List<QualityProfile>> GetQualityProfilesAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/qualityprofile", Method.Get);
        AddApiKeyHeader(request);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<List<QualityProfile>>(response.Content) ?? new List<QualityProfile>();
        }

        return new List<QualityProfile>();
    }

    /// <summary>
    /// Get wanted/missing movies
    /// </summary>
    public async Task<WantedResponse> GetWantedAsync(int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/wanted/missing", Method.Get);
        AddApiKeyHeader(request);

        request.AddQueryParameter("page", page.ToString());
        request.AddQueryParameter("pageSize", pageSize.ToString());
        request.AddQueryParameter("sortKey", "title");
        request.AddQueryParameter("sortDirection", "ascending");

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<WantedResponse>(response.Content) ?? new WantedResponse();
        }

        return new WantedResponse();
    }

    /// <summary>
    /// Get download queue
    /// </summary>
    public async Task<QueueResponse> GetQueueAsync(int page = 1, int pageSize = 1000, CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/queue", Method.Get);
        AddApiKeyHeader(request);

        request.AddQueryParameter("page", page.ToString());
        request.AddQueryParameter("pageSize", pageSize.ToString());

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);
        ArrClientResponse.EnsureSuccess(response, "GET /api/v3/queue");

        if (string.IsNullOrEmpty(response.Content))
            return new QueueResponse();

        return JsonConvert.DeserializeObject<QueueResponse>(response.Content) ?? new QueueResponse();
    }

    /// <summary>
    /// Trigger manual import scan for downloaded movie
    /// </summary>
    public Task<List<QueueItem>> GetAllQueueAsync(CancellationToken ct = default)
        => ArrQueuePaging.ReadAllAsync(async (page, size) =>
        {
            var response = await GetQueueAsync(page, size, ct);
            return (response.Page, response.PageSize, response.TotalRecords, response.Records);
        }, item => item.Id, ct);

    public async Task<CommandResponse?> TriggerDownloadedMoviesScanAsync(
        string path,
        string downloadClientId,
        string importMode = "Auto",
        CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/command", Method.Post);
        AddApiKeyHeader(request);

        var command = new
        {
            name = "DownloadedMoviesScan",
            path = path,
            downloadClientId = downloadClientId.ToUpper(),
            importMode = importMode
        };

        request.AddJsonBody(command);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<CommandResponse>(response.Content);
        }

        return null;
    }

    /// <summary>
    /// Get command status
    /// </summary>
    public async Task<List<CommandStatus>> GetCommandsAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/command", Method.Get);
        AddApiKeyHeader(request);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        ArrClientResponse.EnsureSuccess(response, "GET commands");
        if (string.IsNullOrWhiteSpace(response.Content)) throw new IOException("Arr returned no command inventory.");
        return JsonConvert.DeserializeObject<List<CommandStatus>>(response.Content)
            ?? throw new IOException("Arr returned an invalid command inventory.");
    }

    /// <summary>
    /// Get movie file by ID
    /// </summary>
    public async Task<MovieFile?> GetMovieFileAsync(int movieFileId, CancellationToken ct = default)
    {
        var request = new RestRequest($"/api/v3/moviefile/{movieFileId}", Method.Get);
        AddApiKeyHeader(request);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<MovieFile>(response.Content);
        }

        return null;
    }

    /// <summary>
    /// Delete item from queue
    /// </summary>
    public async Task<bool> DeleteFromQueueAsync(int id, bool removeFromClient = true, bool blocklist = false, CancellationToken ct = default, bool skipRedownload = false, bool throwOnFailure = false, bool singleAttempt = false)
    {
        var request = new RestRequest($"/api/v3/queue/{id}", Method.Delete);
        AddApiKeyHeader(request);

        request.AddQueryParameter("removeFromClient", removeFromClient.ToString().ToLower());
        request.AddQueryParameter("blocklist", blocklist.ToString().ToLower());
        request.AddQueryParameter("skipRedownload", skipRedownload.ToString().ToLowerInvariant());

        var response = singleAttempt ? await ArrClientResponse.ExecuteOnceAsync(_client, request, ct)
            : await ArrClientResponse.ExecuteAsync(_client, request, ct);
        if (throwOnFailure) ArrClientResponse.EnsureSuccess(response, $"DELETE queue/{id} (blocklist={blocklist})");
        return response.IsSuccessful;
    }

    /// <summary>
    /// Trigger RSS sync
    /// </summary>
    public async Task<CommandResponse?> RssSyncAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/command", Method.Post);
        AddApiKeyHeader(request);

        var command = new { name = "RssSync" };
        request.AddJsonBody(command);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<CommandResponse>(response.Content);
        }

        return null;
    }

    /// <summary>
    /// Refresh monitored downloads
    /// </summary>
    public async Task<CommandResponse?> RefreshMonitoredDownloadsAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/command", Method.Post);
        AddApiKeyHeader(request);

        var command = new { name = "RefreshMonitoredDownloads" };
        request.AddJsonBody(command);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<CommandResponse>(response.Content);
        }

        return null;
    }

    /// <summary>
    /// Update movie quality profile, preserving unmapped fields via a raw JSON round-trip.
    /// </summary>
    public Task<bool> UpdateMovieQualityProfileAsync(int movieId, int qualityProfileId, CancellationToken ct = default, int? expectedProfileId = null, string? expectedMedia = null) =>
        ArrQualityProfilePut.UpdateAsync(_client, _apiKey, $"/api/v3/movie/{movieId}", qualityProfileId, ct, expectedProfileId, singleSubmission: expectedMedia != null, matchesMedia: expectedMedia == null ? null : resource => resource.Value<int?>("id") == movieId
            && resource.Value<int?>("tmdbId")?.ToString(System.Globalization.CultureInfo.InvariantCulture) == expectedMedia);

    /// <summary>
    /// Get custom formats
    /// </summary>
    public async Task<List<CustomFormat>> GetCustomFormatsAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/customformat", Method.Get);
        AddApiKeyHeader(request);

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<List<CustomFormat>>(response.Content) ?? new List<CustomFormat>();
        }

        return new List<CustomFormat>();
    }

    public async Task<List<MovieFile>> GetMovieFilesAsync(int movieId, CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/moviefile", Method.Get);
        AddApiKeyHeader(request);
        request.AddQueryParameter("movieId", movieId.ToString());

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<List<MovieFile>>(response.Content) ?? new List<MovieFile>();
        }

        return new List<MovieFile>();
    }

    internal async Task<Dictionary<int, MovieFile>> GetInstalledMovieFilesAsync(IEnumerable<int> fileIds, CancellationToken ct)
    {
        var files = new Dictionary<int, MovieFile>();
        var supportsBatch = true;
        foreach (var batch in fileIds.Where(id => id > 0).Distinct().Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            if (supportsBatch)
            {
                var request = new RestRequest("/api/v3/moviefile", Method.Get);
                AddApiKeyHeader(request);
                foreach (var id in batch)
                    request.AddQueryParameter("movieFileIds", id.ToString());
                var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);
                supportsBatch = response.StatusCode is not (System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.NotFound);
                if (supportsBatch)
                {
                    ArrClientResponse.EnsureSuccess(response, "GET /api/v3/moviefile");
                    var rows = JsonConvert.DeserializeObject<List<MovieFile>>(response.Content ?? "")
                        ?? throw new IOException("Radarr did not return a movie file inventory.");
                    foreach (var row in rows.Where(row => batch.Contains(row.Id)))
                        if (!files.TryAdd(row.Id, row))
                            throw new IOException("Radarr returned duplicate movie file IDs.");
                    continue;
                }
            }

            foreach (var id in batch)
                if (await GetMovieFileAsync(id, ct) is { } file && file.Id == id)
                    files.Add(id, file);
        }
        return files;
    }

    public async Task<List<RadarrMovie>> GetMoviesWithFilesAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/movie", Method.Get);
        AddApiKeyHeader(request);
        request.AddQueryParameter("includeMovieImages", "false");

        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<List<RadarrMovie>>(response.Content) ?? new List<RadarrMovie>();
        }

        return new List<RadarrMovie>();
    }

    /// <summary>§6.7: Trigger a full library rescan (RescanMovie command)</summary>
    public async Task<bool> RescanAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v3/command", Method.Post);
        AddApiKeyHeader(request);
        request.AddJsonBody(new { name = "RescanMovie" });
        var response = await ArrClientResponse.ExecuteAsync(_client, request, ct);
        return response.IsSuccessful;
    }

    private void AddApiKeyHeader(RestRequest request)
    {
        request.AddHeader("X-Api-Key", _apiKey);
    }
}

/// <summary>
/// Radarr movie model
/// </summary>
public class RadarrMovie
{
    [JsonProperty("id")]
    public int Id { get; set; }

    [JsonProperty("title")]
    public string Title { get; set; } = "";

    [JsonProperty("year")]
    public int Year { get; set; }

    [JsonProperty("tmdbId")]
    public int TmdbId { get; set; }

    [JsonProperty("monitored")]
    public bool Monitored { get; set; }

    [JsonProperty("hasFile")]
    public bool HasFile { get; set; }

    [JsonProperty("qualityProfileId")]
    public int QualityProfileId { get; set; }

    [JsonProperty("movieFile")]
    public MovieFile? MovieFile { get; set; }

    [JsonProperty("path")]
    public string Path { get; set; } = "";

    [JsonProperty("movieFileId")]
    public int MovieFileId { get; set; }

    [JsonProperty("inCinemas")]
    public DateTime? InCinemas { get; set; }

    [JsonProperty("digitalRelease")]
    public DateTime? DigitalRelease { get; set; }

    [JsonProperty("physicalRelease")]
    public DateTime? PhysicalRelease { get; set; }

    [JsonProperty("minimumAvailability")]
    public string? MinimumAvailability { get; set; }
}

public class MovieFile
{
    [JsonProperty("id")]
    public int Id { get; set; }

    [JsonProperty("relativePath")]
    public string RelativePath { get; set; } = "";

    [JsonProperty("path")]
    public string Path { get; set; } = "";

    [JsonProperty("size")]
    public long Size { get; set; }

    [JsonProperty("quality")]
    public Quality Quality { get; set; } = new();

    [JsonProperty("customFormats")]
    public List<CustomFormat>? CustomFormats { get; set; }

    [JsonProperty("customFormatScore")]
    public int? CustomFormatScore { get; set; }

    [JsonProperty("qualityCutoffNotMet")]
    public bool QualityCutoffNotMet { get; set; }

    [JsonProperty("movieId")]
    public int? MovieId { get; set; }

    [JsonProperty("dateAdded")]
    public DateTime? DateAdded { get; set; }

    [JsonProperty("releaseGroup")]
    public string? ReleaseGroup { get; set; }
}

public class Quality
{
    [JsonProperty("quality")]
    public QualityDefinition QualityDefinition { get; set; } = new();
}

public class QualityDefinition
{
    [JsonProperty("id")]
    public int Id { get; set; }

    [JsonProperty("name")]
    public string Name { get; set; } = "";
}

public class CustomFormat
{
    [JsonProperty("id")]
    public int Id { get; set; }

    [JsonProperty("name")]
    public string Name { get; set; } = "";
}

public class QualityProfile
{
    [JsonProperty("id")]
    public int Id { get; set; }

    [JsonProperty("name")]
    public string Name { get; set; } = "";

    // Arr APIs expose this as minFormatScore; DB column is MinCustomFormatScore.
    [JsonProperty("minFormatScore")]
    public int? MinCustomFormatScore { get; set; }

    [JsonProperty("cutoff")]
    public int? Cutoff { get; set; }

    [JsonProperty("upgradeAllowed")]
    public bool UpgradeAllowed { get; set; }

    [JsonProperty("items")]
    public List<QualityProfileItem>? Items { get; set; }
}

public class QualityProfileItem
{
    [JsonProperty("quality")]
    public QualityDefinition? Quality { get; set; }

    [JsonProperty("allowed")]
    public bool Allowed { get; set; }
}

public class WantedResponse
{
    [JsonProperty("page")]
    public int Page { get; set; }

    [JsonProperty("pageSize")]
    public int PageSize { get; set; }

    [JsonProperty("totalRecords")]
    public int TotalRecords { get; set; }

    [JsonProperty("records")]
    public List<RadarrMovie> Records { get; set; } = new();
}

public class QueueResponse
{
    [JsonProperty("page")]
    public int Page { get; set; }

    [JsonProperty("pageSize")]
    public int PageSize { get; set; }

    [JsonProperty("totalRecords")]
    public int TotalRecords { get; set; }

    [JsonProperty("records")]
    public List<QueueItem> Records { get; set; } = new();
}

public class QueueItem
{
    [JsonProperty("id")]
    public int Id { get; set; }

    [JsonProperty("movieId")]
    public int? MovieId { get; set; }

    [JsonProperty("downloadId")]
    public string? DownloadId { get; set; }

    [JsonProperty("title")]
    public string Title { get; set; } = "";

    [JsonProperty("status")]
    public string Status { get; set; } = "";

    [JsonProperty("customFormatScore")]
    public int? CustomFormatScore { get; set; }

    [JsonProperty("quality")]
    public Quality? Quality { get; set; }

    [JsonProperty("trackedDownloadStatus")]
    public string? TrackedDownloadStatus { get; set; }

    [JsonProperty("trackedDownloadState")]
    public string? TrackedDownloadState { get; set; }

    [JsonProperty("size")]
    public long? Size { get; set; }

    [JsonProperty("sizeleft")]
    public long? SizeLeft { get; set; }

    [JsonProperty("timeleft")]
    public string? TimeLeft { get; set; }

    [JsonProperty("estimatedCompletionTime")]
    public DateTime? EstimatedCompletionTime { get; set; }

    [JsonProperty("added")]
    public DateTime? Added { get; set; }

    [JsonProperty("statusMessages")]
    public List<StatusMessage>? StatusMessages { get; set; }

    [JsonProperty("downloadClient")]
    public string? DownloadClient { get; set; }

    [JsonProperty("downloadClientHasPostImportCategory")]
    public bool? DownloadClientHasPostImportCategory { get; set; }

    [JsonProperty("outputPath")]
    public string? OutputPath { get; set; }
}

public class StatusMessage
{
    [JsonProperty("title")]
    public string? Title { get; set; }

    [JsonProperty("messages")]
    public List<string>? Messages { get; set; }
}

public class CommandResponse
{
    [JsonProperty("id")]
    public int Id { get; set; }

    [JsonProperty("name")]
    public string Name { get; set; } = "";

    [JsonProperty("commandName")]
    public string CommandName { get; set; } = "";

    [JsonProperty("status")]
    public string Status { get; set; } = "";

    [JsonProperty("queued")]
    public DateTime Queued { get; set; }

    [JsonProperty("started")]
    public DateTime? Started { get; set; }

    [JsonProperty("ended")]
    public DateTime? Ended { get; set; }
}

internal sealed class RadarrSearchSubmissionUnknownException(bool previouslyHeld = false) : IOException(
    "Radarr search may have been accepted. Verify Radarr command history before starting a manual search; automatic retries are held while acceptance is unknown.")
{
    internal bool PreviouslyHeld { get; } = previouslyHeld;
}

public class CommandStatus
{
    [JsonProperty("id")]
    public int Id { get; set; }

    [JsonProperty("name")]
    public string Name { get; set; } = "";

    [JsonProperty("status")]
    public string Status { get; set; } = "";

    [JsonProperty("queued")]
    public DateTimeOffset? Queued { get; set; }

    [JsonProperty("clientUserAgent")]
    public string? ClientUserAgent { get; set; }

    [JsonProperty("body")]
    public JToken? Body { get; set; }
}

public class SystemInfo
{
    [JsonProperty("version")]
    public string? Version { get; set; }

    [JsonProperty("branch")]
    public string? Branch { get; set; }

    [JsonProperty("appName")]
    public string? AppName { get; set; }

    [JsonProperty("instanceName")]
    public string? InstanceName { get; set; }
}

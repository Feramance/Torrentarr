using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// qBitrr <c>request_providers._get_oversee_requests_all</c> parity: page Seerr or legacy Overseerr
/// requests, skip unreleased titles via <c>GET /api/v1/movie/{tmdbId}</c> and
/// <c>GET /api/v1/tv/{tmdbId}</c>, then return Arr match IDs.
/// </summary>
public sealed class OverseerrRequestFetcher
{
    private const int PendingRequest = 1;
    private const int ApprovedRequest = 2;
    private const int AvailableMedia = 5;

    private static readonly HttpClient VerifyingClient = TlsSkipHelper.CreateHttpClient(false);
    private static readonly HttpClient SkippingClient = TlsSkipHelper.CreateHttpClient(true);
    private const int CacheLifetimeDays = 90;
    private const int CacheProviderLimit = 8192;
    private readonly TorrentarrDbContext? _db;

    private readonly ILogger _logger;
    private readonly HttpClient? _httpOverride;

    public OverseerrRequestFetcher(ILogger logger, HttpClient? httpClient = null, TorrentarrDbContext? db = null)
    {
        _logger = logger;
        _httpOverride = httpClient;
        _db = db;
    }

    public sealed class Result
    {
        public HashSet<int> TmdbIds { get; } = new();
        public HashSet<(int TvdbId, int Season)> TvSeasons { get; } = new();
    }

    public async Task<Result> FetchAsync(OverseerrConfig overseerr, string mediaType, CancellationToken ct)
    {
        var result = new Result();
        var http = _httpOverride
            ?? (overseerr.SkipTLSVerify ? SkippingClient : VerifyingClient);
        var filter = overseerr.ApprovedOnly ? "processing" : "unavailable";
        var skip = 0;
        var expectPage = false;
        const int take = 100;
        var now = DateTime.UtcNow;
        var binding = ProviderBinding(overseerr);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var url = $"{overseerr.OverseerrURI.TrimEnd('/')}/api/v1/request?take={take}&skip={skip}&sort=added&filter={filter}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Add("X-Api-Key", overseerr.OverseerrAPIKey);
                using var resp = await http.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();

                var json = await resp.Content.ReadAsStringAsync(ct);
                var token = JToken.Parse(json);
                var pageInfo = (token as JObject)?["pageInfo"] as JObject;
                var results = token as JArray
                    ?? ((token as JObject)?["results"] ?? (token as JObject)?["data"]) as JArray
                    ?? throw new JsonException("Request response is missing the results array.");
                var total = pageInfo?["results"]?.ToObject<int?>();
                var pages = pageInfo?["pages"]?.ToObject<int?>();
                var pageSize = pageInfo?["pageSize"]?.ToObject<int?>() ?? take;
                if (pageSize <= 0)
                    throw new JsonException("Request response contains an invalid page size.");
                var hasMore = total.HasValue ? skip + results.Count < total.Value
                    : pages.HasValue ? skip / pageSize + 1 < pages.Value
                    : results.Count >= take;
                if ((expectPage && results.Count == 0) ||
                    (hasMore && results.Count < (total.HasValue ? Math.Min(pageSize, total.Value - skip) : pageSize)))
                    throw new JsonException("Request response contains an incomplete page.");

                foreach (var entry in results)
                {
                    if (entry is not JObject)
                        throw new JsonException("Request response contains an invalid entry.");
                    if (entry["type"]?.ToObject<string>() != mediaType)
                        continue;
                    var is4k = entry["is4k"]?.ToObject<bool?>() ?? false;
                    if (is4k != overseerr.Is4K)
                        continue;
                    var media = entry["media"] as JObject;
                    if (media == null)
                        continue;
                    // The request status and availability are independent on older servers.
                    var status = entry["status"]?.ToObject<int?>();
                    if (status.HasValue && status != ApprovedRequest && (overseerr.ApprovedOnly || status != PendingRequest))
                        continue;
                    if (media[is4k ? "status4k" : "status"]?.ToObject<int?>() is >= AvailableMedia)
                        continue;

                    var tmdbId = media["tmdbId"]?.ToObject<int?>();
                    if (!tmdbId.HasValue || tmdbId.Value <= 0)
                        continue;

                    var tvdbId = mediaType == "tv" ? media["tvdbId"]?.ToObject<int?>() : null;
                    var details = await GetDetailsAsync(http, overseerr, binding, mediaType, tmdbId.Value, now,
                        mediaType == "tv" && tvdbId.GetValueOrDefault() <= 0, ct);
                    if (details.ReleaseDate > now)
                        continue;

                    if (mediaType == "movie")
                        result.TmdbIds.Add(tmdbId.Value);
                    else if ((tvdbId is > 0 ? tvdbId : details.TvdbId) is int seriesId && seriesId > 0)
                    {
                        if (entry["seasons"] is not JArray seasons)
                            throw new JsonException("TV request lacks an authoritative season list.");
                        foreach (var season in seasons)
                        {
                            if (season is not JObject || season["seasonNumber"] is not { Type: JTokenType.Integer } number
                                || number.Value<int>() < 0)
                                throw new JsonException("TV request contains an invalid season number.");
                            var seasonStatus = season["status"]?.ToObject<int?>();
                            if (seasonStatus.HasValue && seasonStatus != ApprovedRequest
                                && (overseerr.ApprovedOnly || seasonStatus != PendingRequest))
                                continue;
                            result.TvSeasons.Add((seriesId, number.Value<int>()));
                        }
                    }
                }

                if (!hasMore)
                    break;
                expectPage = total.HasValue || pages.HasValue;
                skip += results.Count;
            }

        }
        finally
        {
            if (!ct.IsCancellationRequested) await PruneCacheAsync(binding, now, ct);
        }

        return result;
    }

    private async Task<(DateTime ReleaseDate, int? TvdbId)> GetDetailsAsync(
        HttpClient http,
        OverseerrConfig overseerr,
        string binding,
        string mediaType,
        int tmdbId,
        DateTime now,
        bool needsTvdbId,
        CancellationToken ct)
    {
        var cached = await ReadCacheAsync(binding, mediaType, tmdbId, now, ct);
        if (cached is { } value && (!needsTvdbId || value.TvdbId is > 0)) return value;

        try
        {
            var path = mediaType == "movie" ? $"/api/v1/movie/{tmdbId}" : $"/api/v1/tv/{tmdbId}";
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"{overseerr.OverseerrURI.TrimEnd('/')}{path}");
            req.Headers.Add("X-Api-Key", overseerr.OverseerrAPIKey);
            using var resp = await http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var json = JObject.Parse(await resp.Content.ReadAsStringAsync(ct));
            var dateString = mediaType == "movie"
                ? json["releaseDate"]?.ToObject<string>()
                : json["firstAirDate"]?.ToObject<string>();
            // Missing or incomplete dates permit this fetch but are not evidence of release.
            var date = now;
            var hasReleaseDate = dateString is { Length: >= 10 } && DateTime.TryParseExact(dateString[..10], "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out date);
            if (!hasReleaseDate) date = now;
            var externalIds = json["externalIds"] as JObject;
            var tvdbId = externalIds?["tvdbId"]?.ToObject<int?>()
                ?? json["tvdbId"]?.ToObject<int?>();
            var details = (date, tvdbId);
            if (hasReleaseDate && date <= now)
                await WriteCacheAsync(binding, mediaType, tmdbId, date, tvdbId, now, ct);
            return details;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !needsTvdbId)
        {
            _logger.LogWarning(ex, "Seerr: failed to query release date for {MediaType} {TmdbId}", mediaType, tmdbId);
            return (now, null);
        }
    }

    private static string ProviderBinding(OverseerrConfig config)
    {
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        { URI = config.OverseerrURI.TrimEnd('/'), config.OverseerrAPIKey, config.SkipTLSVerify });
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<(DateTime ReleaseDate, int? TvdbId)?> ReadCacheAsync(string binding, string type, int id,
        DateTime now, CancellationToken ct)
    {
        if (_db == null || !_db.Database.IsSqlite()) return null;
        var timeout = _db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("optional release metadata cache");
            _db.Database.SetCommandTimeout(1);
            var record = await _db.Set<ReleaseMetadataCacheRecord>().AsNoTracking().SingleOrDefaultAsync(row =>
                row.ProviderBinding == binding && row.MediaType == type && row.TmdbId == id, ct);
            return record is { ReleaseDateUtcTicks: > 0 } && record.ReleaseDateUtcTicks <= now.Ticks
                && record.CachedAtUtcTicks >= now.AddDays(-CacheLifetimeDays).Ticks && record.CachedAtUtcTicks <= now.Ticks
                ? (new DateTime(record.ReleaseDateUtcTicks, DateTimeKind.Utc), record.TvdbId) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Release metadata cache unavailable; using provider response.");
            return null;
        }
        finally { _db.Database.SetCommandTimeout(timeout); }
    }

    private async Task WriteCacheAsync(string binding, string type, int id, DateTime date, int? tvdbId, DateTime now, CancellationToken ct)
    {
        if (_db == null || !_db.Database.IsSqlite()) return;
        var timeout = _db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("optional release metadata cache");
            _db.Database.SetCommandTimeout(1);
            await _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO torrentarr_release_metadata (ProviderBinding, MediaType, TmdbId, ReleaseDateUtcTicks, TvdbId, CachedAtUtcTicks)
                VALUES ({binding}, {type}, {id}, {date.Ticks}, {tvdbId}, {now.Ticks})
                ON CONFLICT(ProviderBinding, MediaType, TmdbId) DO UPDATE SET ReleaseDateUtcTicks=excluded.ReleaseDateUtcTicks,
                    TvdbId=excluded.TvdbId, CachedAtUtcTicks=excluded.CachedAtUtcTicks
                WHERE excluded.CachedAtUtcTicks >= torrentarr_release_metadata.CachedAtUtcTicks
                """, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Could not cache release metadata; provider response remains valid.");
        }
        finally { _db.Database.SetCommandTimeout(timeout); }
    }

    private async Task PruneCacheAsync(string binding, DateTime now, CancellationToken ct)
    {
        if (_db == null || !_db.Database.IsSqlite()) return;
        var timeout = _db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("optional release metadata cache");
            _db.Database.SetCommandTimeout(1);
            var expired = _db.Set<ReleaseMetadataCacheRecord>().Where(row => row.CachedAtUtcTicks < now.AddDays(-CacheLifetimeDays).Ticks);
            if (await expired.AnyAsync(ct)) await expired.ExecuteDeleteAsync(ct);
            var provider = _db.Set<ReleaseMetadataCacheRecord>().Where(row => row.ProviderBinding == binding);
            if (await provider.CountAsync(ct) > CacheProviderLimit)
                await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE FROM torrentarr_release_metadata WHERE rowid IN (
                        SELECT rowid FROM torrentarr_release_metadata WHERE ProviderBinding={binding}
                        ORDER BY CachedAtUtcTicks DESC, MediaType DESC, TmdbId DESC LIMIT -1 OFFSET {CacheProviderLimit})
                    """, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Could not prune release metadata cache; will retry next request cycle.");
        }
        finally { _db.Database.SetCommandTimeout(timeout); }
    }
}

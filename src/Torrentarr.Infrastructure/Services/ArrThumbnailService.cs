using System.Net.Http.Headers;
using Torrentarr.Core.Services;
using System.Security.Cryptography;
using System.Text;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Proxies Arr poster images with disk cache (qBitrr webui_thumbnails.py parity, simplified).
/// </summary>
public class ArrThumbnailService
{
    private const int MaxBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(1);
    private static readonly TimeSpan UnusedArtworkLifetime = TimeSpan.FromDays(30);
    private static readonly object CachePruneGate = new();
    private static string? _lastPruneDirectory;
    private static DateTime _nextPruneAt;
    private readonly TorrentarrDbContext _db;
    private readonly TorrentarrConfig _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _cacheDir;
    private readonly ILogger<ArrThumbnailService>? _logger;

    public ArrThumbnailService(
        TorrentarrDbContext db,
        TorrentarrConfig config,
        IHttpClientFactory httpClientFactory, ILogger<ArrThumbnailService>? logger = null)
    {
        _db = db;
        _logger = logger;
        _config = config;
        _httpClientFactory = httpClientFactory;
        _cacheDir = Path.Combine(ConfigurationLoader.GetDataDirectoryPath(), "cache", "thumbnails");
    }

    public async Task<(byte[] Bytes, string ContentType, string ETag)?> GetThumbnailAsync(
        string arrType,
        string category,
        int entryId,
        CancellationToken ct = default)
    {
        var instance = ArrCatalogIdentity.ResolveInstance(_config.ArrInstances, category);
        if (string.IsNullOrEmpty(instance.Key) || string.IsNullOrWhiteSpace(instance.Value.URI))
            return null;

        var keys = ArrCatalogIdentity.QueryKeys(_config, instance.Key);
        var media = await ResolveMediaAsync(arrType, keys, entryId, ct);
        if (media is null) return null;
        var arrId = media.ArrId;
        var cacheKey = CacheKey(arrType, instance.Value.URI, media.ArrId, media.CatalogId, media.Title);
        var cachePath = Path.Combine(_cacheDir, Sha256Hex(cacheKey)[..40] + ".bin");
        PruneCacheIfDue(cachePath);
        (byte[] Bytes, string ContentType, string ETag)? cached = null;
        try
        {
            if (new FileInfo(cachePath) is { Exists: true, Length: <= MaxBytes } info)
            {
                var bytes = await File.ReadAllBytesAsync(cachePath, ct);
                var mime = GuessMime(bytes);
                if (bytes.Length <= MaxBytes && mime != "application/octet-stream")
                {
                    cached = (bytes, mime, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
                    var now = DateTime.UtcNow;
                    var age = now - info.LastWriteTimeUtc;
                    // Keep the last successful image available during an ordinary outage,
                    // without changing its refresh age.
                    try
                    {
                        if (now - info.LastAccessTimeUtc >= CacheLifetime)
                            File.SetLastAccessTimeUtc(cachePath, now);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { _logger?.LogDebug("Artwork access time unavailable ({ErrorType})", ex.GetType().Name); }
                    if (age >= TimeSpan.Zero && age < CacheLifetime) return cached;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug("Artwork cache read unavailable ({ErrorType})", ex.GetType().Name);
        }

        var baseUri = instance.Value.URI.TrimEnd('/');
        var isSonarr = arrType.Equals("sonarr", StringComparison.OrdinalIgnoreCase);
        var candidates = BuildCandidateUrls(baseUri, arrType, arrId).ToList();
        string? failureEvidence = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            (byte[] Bytes, string ContentType)? fetched;
            try { fetched = await TryFetchSameHostAsync(candidates[i], instance.Value.URI, instance.Value.APIKey, instance.Value.SkipTLSVerify, ct, reason => failureEvidence = reason); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException) { fetched = null; failureEvidence = DiagnosticText.Error(ex); }
            if (fetched is null)
            {
                if (isSonarr && i == 0)
                {
                    try
                    {
                        using var discoveryClient = _httpClientFactory.CreateClient(instance.Value.SkipTLSVerify ? "ArrOpenSkipTls" : "ArrOpen");
                        var info = await SonarrApiDiscovery.ResolveAsync(instance.Value.URI, instance.Value.APIKey,
                            instance.Value.SkipTLSVerify, ct, discoveryClient);
                        candidates.Add($"{baseUri}/api/{info.ApiVersion}/MediaCover/{arrId}/poster.jpg");
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested &&
                        ex is HttpRequestException or ArrApiException or Newtonsoft.Json.JsonException or OperationCanceledException or TimeoutException)
                    {
                        _logger?.LogDebug("Artwork discovery for {Instance} failed: {Evidence}", instance.Key, DiagnosticText.Error(ex));
                        return cached;
                    }
                }
                continue;
            }

            await CacheImageAsync(cachePath, fetched.Value.Bytes, ct);
            var etag = Convert.ToHexString(SHA256.HashData(fetched.Value.Bytes)).ToLowerInvariant();
            return (fetched.Value.Bytes, fetched.Value.ContentType, etag);
        }

        _logger?.LogDebug("Artwork unavailable for {Instance}, entry {EntryId}: {Evidence}", instance.Key, entryId, failureEvidence);
        return cached;
    }

    private void PruneCacheIfDue(string currentPath)
    {
        var now = DateTime.UtcNow;
        lock (CachePruneGate)
        {
            if (_lastPruneDirectory == _cacheDir && now < _nextPruneAt) return;
            _lastPruneDirectory = _cacheDir;
            _nextPruneAt = now + CacheLifetime;
        }
        try
        {
            if (!Directory.Exists(_cacheDir)) return;
            foreach (var path in Directory.EnumerateFiles(_cacheDir))
            {
                if (path == currentPath) continue;
                var name = Path.GetFileName(path);
                var parts = name.Split('.');
                if (parts.Length < 2 || parts[0].Length != 40 || !parts[0].All(Uri.IsHexDigit) || parts[1] != "bin")
                    continue;
                var isTemporary = parts.Length == 4 && parts[2].Length == 32 && parts[2].All(Uri.IsHexDigit) && parts[3] == "tmp";
                if (parts.Length != 2 && !isTemporary) continue;
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    var lifetime = isTemporary ? CacheLifetime : UnusedArtworkLifetime;
                    if (now - info.LastWriteTimeUtc >= lifetime && now - info.LastAccessTimeUtc >= lifetime)
                        info.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { _logger?.LogDebug("Artwork cache entry cleanup unavailable ({ErrorType})", ex.GetType().Name); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _logger?.LogDebug("Artwork cache cleanup unavailable ({ErrorType})", ex.GetType().Name); }
    }

    private async Task CacheImageAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_cacheDir);
            await File.WriteAllBytesAsync(temporary, bytes, ct);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug("Artwork cache write unavailable ({ErrorType})", ex.GetType().Name);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { _logger?.LogDebug("Artwork cache cleanup unavailable ({ErrorType})", ex.GetType().Name); }
        }
    }

    internal static string CacheKey(string arrType, string endpoint, int arrId, int catalogId, string? title)
        => $"v2:{arrType.ToLowerInvariant()}:{RadarrSearchReceipt.CanonicalEndpoint(endpoint)}:{arrId}:{catalogId}:{(catalogId > 0 ? "" : title)}";

    private sealed record MediaIdentity(int ArrId, int CatalogId, string? Title);

    private async Task<MediaIdentity?> ResolveMediaAsync(string arrType, List<string> keys, int entryId, CancellationToken ct)
    {
        return arrType.ToLowerInvariant() switch
        {
            "radarr" => await _db.Movies
                .Where(m => keys.Contains(m.ArrInstance) && m.EntryId == entryId)
                .Select(m => new MediaIdentity(m.ArrId, m.TmdbId, m.Title))
                .FirstOrDefaultAsync(ct),
            "sonarr" => await _db.Series
                .Where(s => keys.Contains(s.ArrInstance) && s.EntryId == entryId)
                .Select(s => new MediaIdentity(s.ArrId, s.TvdbId, s.Title))
                .FirstOrDefaultAsync(ct),
            "lidarr_artist" or "lidarr" => await _db.Artists
                .Where(a => keys.Contains(a.ArrInstance) && a.ArrId == entryId)
                .Select(a => new MediaIdentity(a.ArrId, 0, a.Title))
                .FirstOrDefaultAsync(ct),
            "readarr_author" or "readarr" => await _db.Authors
                .Where(a => keys.Contains(a.ArrInstance) && a.EntryId == entryId)
                .Select(a => new MediaIdentity(a.ArrId, 0, a.Title))
                .FirstOrDefaultAsync(ct),
            _ => null
        };
    }

    private static IEnumerable<string> BuildCandidateUrls(string baseUri, string arrType, int arrId)
    {
        return arrType.ToLowerInvariant() switch
        {
            "radarr" => new[]
            {
                $"{baseUri}/MediaCover/{arrId}/poster.jpg",
                $"{baseUri}/api/v3/MediaCover/{arrId}/poster.jpg"
            },
            "sonarr" => new[]
            {
                $"{baseUri}/MediaCover/{arrId}/poster.jpg"
            },
            "lidarr_artist" or "lidarr" => new[]
            {
                $"{baseUri}/api/v1/MediaCover/Artist/{arrId}/poster.jpg",
                $"{baseUri}/api/v1/MediaCover/Artist/{arrId}/poster-250.jpg",
                $"{baseUri}/api/v1/MediaCover/{arrId}/poster.jpg"
            },
            "readarr_author" or "readarr" => new[]
            {
                $"{baseUri}/api/v1/MediaCover/Author/{arrId}/poster.jpg",
                $"{baseUri}/api/v1/MediaCover/Author/{arrId}/poster-250.jpg",
                $"{baseUri}/api/v1/MediaCover/{arrId}/poster.jpg"
            },
            _ => Array.Empty<string>()
        };
    }

    private async Task<(byte[] Bytes, string ContentType)?> TryFetchSameHostAsync(
        string url,
        string arrBaseUri,
        string apiKey, bool skipTlsVerify,
        CancellationToken ct, Action<string> failure)
    {
        if (!IsSameHost(url, arrBaseUri))
            return null;

        using var client = _httpClientFactory.CreateClient(skipTlsVerify ? "ArrOpenSkipTls" : "ArrOpen");
        client.Timeout = TimeSpan.FromSeconds(20);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!url.Contains("apikey=", StringComparison.OrdinalIgnoreCase))
            request.Headers.Add("X-Api-Key", apiKey);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode)
        { failure($"GET poster response: HTTP {(int)response.StatusCode}; endpoint={DiagnosticText.Safe(url)}"); return null; }

        if (response.Content.Headers.ContentLength > MaxBytes)
        { failure($"Poster exceeds {MaxBytes} bytes."); return null; }
        await response.Content.LoadIntoBufferAsync(MaxBytes, deadline.Token);
        var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
        if (bytes.Length == 0 || bytes.Length > MaxBytes)
        { failure($"Poster size={bytes.Length} bytes; accepted range=1..{MaxBytes} bytes."); return null; }

        var contentType = GuessMime(bytes);
        if (contentType == "application/octet-stream")
        { failure($"Poster HTTP 200 response is not a recognized image ({bytes.Length} bytes); possible login/proxy response. Body omitted."); return null; }
        return (bytes, contentType);
    }

    private static bool IsSameHost(string url, string arrBaseUri)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)
            || !Uri.TryCreate(arrBaseUri, UriKind.Absolute, out var b))
            return false;
        return string.Equals(u.Host, b.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static string GuessMime(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8)
            return "image/jpeg";
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50)
            return "image/png";
        if (bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I')
            return "image/gif";
        if (bytes.Length >= 12 && Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF"
            && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP")
            return "image/webp";
        return "application/octet-stream";
    }

    private static string Sha256Hex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
}

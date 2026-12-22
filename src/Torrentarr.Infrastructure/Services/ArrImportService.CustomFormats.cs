using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;

namespace Torrentarr.Infrastructure.Services;

public partial class ArrImportService
{
    internal enum FormatAssessment { Accepted, Unavailable, BelowCurrent, BelowMinimum }

    internal static FormatAssessment AssessCustomFormat(int? incoming, IReadOnlyList<int?> installed, bool enforceMinimum, int? minimum)
    {
        if (installed.Count == 0 && !enforceMinimum) return FormatAssessment.Accepted;
        if (incoming is null || installed.Any(score => score is null) || (enforceMinimum && minimum is null))
            return FormatAssessment.Unavailable;
        if (enforceMinimum && incoming < minimum) return FormatAssessment.BelowMinimum;
        return installed.Any(score => incoming < score) ? FormatAssessment.BelowCurrent : FormatAssessment.Accepted;
    }

    private sealed record QueueFormat(string? Hash, int? Incoming, int? ParentId, int[] Targets);
    private sealed record FormatTargets(IReadOnlyList<int?> Installed, int? Minimum);
    private sealed class FormatQueueScan(string category, Func<Task<ILookup<string, QueueFormat>>> read) : IDisposable
    {
        internal string Category { get; } = category;
        internal Lazy<Task<ILookup<string, QueueFormat>>> Queue { get; } = new(read);
        internal bool Ended { get; private set; }

        public void Dispose() => Ended = true;
    }

    private readonly AsyncLocal<FormatQueueScan?> _formatQueueScan = new();

    internal IDisposable BeginCustomFormatScan(string category, CancellationToken ct)
    {
        var scan = new FormatQueueScan(category, async () =>
        {
            var key = CategoryOwnershipHelper.FindArrSectionForCategory(_config, category);
            if (key != null)
            {
                try
                {
                    using var client = ArrImportClient.Create(_config.ArrInstances[key]);
                    return await ReadFormatQueueAsync(client, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Unable to verify the custom-format queue in {Category}", category);
                }
            }
            return Array.Empty<QueueFormat>().ToLookup(row => row.Hash!, StringComparer.OrdinalIgnoreCase);
        });
        _formatQueueScan.Value = scan;
        return scan;
    }

    public async Task<bool> IsCustomFormatUnmetAsync(string hash, string category, CancellationToken cancellationToken = default)
        => IsRejection(await AssessTorrentCustomFormatAsync(hash, category, refresh: false, cancellationToken));

    internal async Task<bool> ConfirmCustomFormatUnmetAsync(string hash, string category, CancellationToken ct)
        => IsRejection(await AssessTorrentCustomFormatAsync(hash, category, refresh: true, ct));

    internal static bool IsRejection(FormatAssessment assessment)
        => assessment is FormatAssessment.BelowCurrent or FormatAssessment.BelowMinimum;

    internal async Task<FormatAssessment> AssessTorrentCustomFormatAsync(string hash, string category, bool refresh, CancellationToken ct)
    {
        using var failureObservation = FailureObservation.Begin();
        var key = CategoryOwnershipHelper.FindArrSectionForCategory(_config, category);
        if (key == null) return FormatAssessment.Unavailable;
        var arr = _config.ArrInstances[key];
        var enforce = arr.Search.ForceMinimumCustomFormat;
        try
        {
            ct.ThrowIfCancellationRequested();
            var scan = _formatQueueScan.Value;
            var useScan = !refresh && scan is { Ended: false } && string.Equals(scan.Category, category, StringComparison.OrdinalIgnoreCase);
            using var client = useScan ? null : ArrImportClient.Create(arr);
            var queue = useScan ? await scan!.Queue.Value : await ReadFormatQueueAsync(client!, ct);
            FormatAssessment? outcome = null;
            var resources = new Dictionary<string, JToken>(StringComparer.Ordinal);
            async Task<JToken> Read(string resource)
            {
                if (!resources.TryGetValue(resource, out var value)) resources[resource] = value = await client!.ReadImportAsync(resource, ct);
                return value;
            }

            foreach (var row in queue[hash])
            {
                if (row.Targets.Any(id => id <= 0)) return FormatAssessment.Unavailable;
                var type = arr.Type.ToLowerInvariant();
                var targets = refresh ? await ReadLiveFormatTargetsAsync(type, row, Read)
                    : await ReadCatalogFormatTargetsAsync(type, key, row, enforce, ct);
                if (targets == null) return FormatAssessment.Unavailable;
                var assessment = AssessCustomFormat(row.Incoming, targets.Installed, enforce, targets.Minimum);
                if (assessment == FormatAssessment.Unavailable) return assessment;
                if (outcome == null || IsRejection(assessment)) outcome = assessment;
            }
            return outcome ?? FormatAssessment.Unavailable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Unable to verify custom-format evidence for torrent {Hash} in {Category}", hash, category);
            return FormatAssessment.Unavailable;
        }
    }

    private static async Task<ILookup<string, QueueFormat>> ReadFormatQueueAsync(IArrImportClient client, CancellationToken ct)
    {
        IEnumerable<QueueFormat> rows = client switch
        {
            RadarrClient radarr => (await radarr.GetAllQueueAsync(ct)).Select(row => new QueueFormat(row.DownloadId, row.CustomFormatScore, row.MovieId, [])),
            SonarrClient sonarr => (await sonarr.GetAllQueueAsync(ct)).Select(row => new QueueFormat(row.DownloadId, row.CustomFormatScore, row.SeriesId, row.EpisodeIds.Distinct().ToArray())),
            LidarrClient lidarr => (await lidarr.GetAllQueueAsync(ct)).Select(row => new QueueFormat(row.DownloadId, row.CustomFormatScore, row.AlbumId, [])),
            ReadarrClient readarr => (await readarr.GetAllQueueAsync(ct)).Select(row => new QueueFormat(row.DownloadId, row.CustomFormatScore, row.BookId, [])),
            _ => []
        };
        return rows.Where(row => !string.IsNullOrWhiteSpace(row.Hash))
            .ToLookup(row => row.Hash!, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<FormatTargets?> ReadCatalogFormatTargetsAsync(string type, string key, QueueFormat row, bool enforce, CancellationToken ct)
    {
        switch (type)
        {
            case "radarr":
                var movie = await _dbContext.Movies.AsNoTracking().SingleOrDefaultAsync(item => item.ArrInstance == key && item.ArrId == row.ParentId, ct);
                return movie == null ? null : new(movie.HasFile || movie.MovieFileId > 0 ? [movie.CustomFormatScore] : [], movie.MinCustomFormatScore);
            case "lidarr":
                var album = await _dbContext.Albums.AsNoTracking().SingleOrDefaultAsync(item => item.ArrInstance == key && item.ArrId == row.ParentId, ct);
                return album == null ? null : new(album.HasFile ? [album.CustomFormatScore] : [], album.MinCustomFormatScore);
            case "readarr":
                var book = await _dbContext.Books.AsNoTracking().SingleOrDefaultAsync(item => item.ArrInstance == key && item.ArrId == row.ParentId, ct);
                return book == null ? null : new(book.HasFile || book.BookFileId > 0 ? [book.CustomFormatScore] : [], book.MinCustomFormatScore);
            case "sonarr":
                var episodes = await _dbContext.Episodes.AsNoTracking().Where(item => item.ArrInstance == key && row.Targets.Contains(item.ArrId)
                    && (row.ParentId == null || item.ArrSeriesId == row.ParentId)).ToListAsync(ct);
                if (episodes.Count == 0 || episodes.Count != row.Targets.Length) return null;
                var seriesId = row.ParentId ?? episodes.Select(item => item.ArrSeriesId).Distinct().SingleOrDefault();
                var series = enforce ? await _dbContext.Series.AsNoTracking().SingleOrDefaultAsync(item => item.ArrInstance == key && item.ArrId == seriesId, ct) : null;
                var minimum = series?.MinCustomFormatScore ?? episodes.Select(item => item.MinCustomFormatScore).Distinct().SingleOrDefault();
                return new(episodes.Where(item => item.HasFile || item.EpisodeFileId > 0).Select(item => item.CustomFormatScore).ToList(), minimum);
            default:
                return null;
        }
    }

    private static async Task<FormatTargets?> ReadLiveFormatTargetsAsync(string type, QueueFormat row, Func<string, Task<JToken>> read)
    {
        if (row.ParentId is not > 0) return null;
        var id = row.ParentId.Value;
        var installed = new List<int?>();
        JObject? profile;
        switch (type)
        {
            case "radarr":
                var movie = await ReadFormatResourceAsync(read, "movie", id);
                profile = await ReadFormatProfileAsync(read, movie);
                await AddLiveFileScoreAsync(read, "movie", movie, profile, installed);
                break;
            case "sonarr":
                if (row.Targets.Length == 0) return null;
                var series = await ReadFormatResourceAsync(read, "series", id);
                profile = await ReadFormatProfileAsync(read, series);
                foreach (var episodeId in row.Targets)
                {
                    var episode = await ReadSonarrEpisodeEvidenceAsync(read, id, episodeId);
                    if (episode["seriesId"]?.Value<int?>() != id) return null;
                    await AddLiveFileScoreAsync(read, "episode", episode, profile, installed);
                }
                break;
            case "lidarr":
                var album = await ReadFormatResourceAsync(read, "album", id);
                if (album["artistId"]?.Value<int?>() is not (> 0 and var artistId)) return null;
                var artist = await ReadFormatResourceAsync(read, "artist", artistId);
                profile = await ReadFormatProfileAsync(read, artist);
                var tracks = await ReadFormatFileListAsync(read, "trackfile", "albumId", id, profile);
                if (tracks.Count == 0 && album["statistics"]?["trackFileCount"]?.Value<int?>() is > 0) return null;
                if (tracks.Count > 0)
                    installed.Add(tracks.All(score => score.HasValue) ? (int)(tracks.Sum(score => (long)score!.Value) / tracks.Count) : null);
                break;
            case "readarr":
                var book = await ReadFormatResourceAsync(read, "book", id);
                if (book["authorId"]?.Value<int?>() is not > 0) return null;
                profile = await ReadFormatProfileAsync(read, await ReadFormatResourceAsync(read, "author", book["authorId"]!.Value<int>()));
                installed = await ReadFormatFileListAsync(read, "bookfile", "bookId", id, profile);
                if (ReadarrBookInventoryIncomplete(book, installed.Count)) return null;
                break;
            default:
                return null;
        }
        return new(installed, ReadMinimumFormatScore(profile));
    }

    private static async Task<JObject> ReadFormatResourceAsync(Func<string, Task<JToken>> read, string kind, int id)
    {
        if (id > 0 && await read($"{kind}/{id}") is JObject item && item["id"]?.Value<int?>() == id) return item;
        throw new IOException("Arr did not confirm the requested media or file identity.");
    }

    private static async Task<JObject?> ReadFormatProfileAsync(Func<string, Task<JToken>> read, JObject item)
    {
        var id = item["qualityProfileId"]?.Value<int?>();
        if (id is not > 0) return null;
        var profiles = await read("qualityprofile") as JArray ?? throw new IOException("Invalid quality profiles.");
        return profiles.OfType<JObject>().SingleOrDefault(profile => profile["id"]?.Value<int?>() == id);
    }

    private static int? ReadMinimumFormatScore(JObject? profile)
        => profile?["minFormatScore"]?.Type == JTokenType.Integer ? profile["minFormatScore"]!.Value<int>() : null;

    private static async Task AddLiveFileScoreAsync(Func<string, Task<JToken>> read, string kind, JObject item, JObject? profile, List<int?> scores)
    {
        var fileId = item[kind + "FileId"]?.Value<int?>();
        if (fileId > 0)
        {
            if (item["hasFile"]?.Value<bool?>() == false)
                throw new IOException("Arr reported conflicting installed file evidence.");
            var file = await ReadFormatResourceAsync(read, kind + "file", fileId.Value);
            var ownerField = kind == "movie" ? "movieId" : "seriesId";
            var owner = item[kind == "movie" ? "id" : ownerField]?.Value<int?>();
            if (file[ownerField]?.Value<int?>() is int reportedOwner && reportedOwner != owner)
                throw new IOException("Arr returned a file belonging to a different media item.");
            scores.Add(CustomFormatScore(file, profile));
        }
        else if (fileId != 0 || item["hasFile"]?.Value<bool?>() == true)
            throw new IOException("Arr did not confirm whether the item has an installed file.");
    }

    private static async Task<List<int?>> ReadFormatFileListAsync(Func<string, Task<JToken>> read, string kind, string target, int id, JObject? profile)
    {
        var files = await read($"{kind}?{target}={id}") as JArray ?? throw new IOException("Invalid installed file inventory.");
        ValidateInstalledFileInventory(files, target, id);
        return files.Select(file => CustomFormatScore(file, profile)).ToList();
    }

    private static void ValidateInstalledFileInventory(JArray files, string target, int id)
    {
        var ids = new HashSet<int>();
        if (files.Any(file => file is not JObject || file["id"]?.Value<int?>() is not (> 0 and var fileId)
            || !ids.Add(fileId) || file[target]?.Value<int?>() is int owner && owner != id))
            throw new IOException("Arr did not confirm the installed file inventory.");
    }
}

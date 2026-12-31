using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Core.Models;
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

    private sealed record QueueFormat(ParkingQueueRow Ownership, int? Incoming, int? ParentId, int[] Targets, bool ValidTargets);
    private sealed record FormatTargets(IReadOnlyList<int?> Installed, int? Minimum);
    private sealed class FormatQueueScan(string category, Func<Task<ILookup<string, QueueFormat>>> read,
        Func<Task<Dictionary<string, (string Instance, int Id)>>> routes, Func<Task<JArray>> mappings) : IDisposable
    {
        internal string Category { get; } = category;
        internal Lazy<Task<ILookup<string, QueueFormat>>> Queue { get; } = new(read);
        internal Lazy<Task<Dictionary<string, (string Instance, int Id)>>> Routes { get; } = new(routes);
        internal Lazy<Task<JArray>> Mappings { get; } = new(mappings);
        internal bool Ended { get; private set; }

        public void Dispose() => Ended = true;
    }

    private readonly AsyncLocal<FormatQueueScan?> _formatQueueScan = new();

    private FormatQueueScan CreateFormatQueueScan(string category, CancellationToken ct)
    {
        async Task<T> Read<T>(Func<IArrImportClient, ArrInstanceConfig, Task<T>> action)
        {
            var key = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category)
                ?? throw new IOException("The Arr category is no longer uniquely owned.");
            var arr = _config.ArrInstances[key];
            using var client = ArrImportClient.Create(arr);
            return await action(client, arr);
        }
        return new(category, () => Read((client, arr) => ReadFormatQueueAsync(client, arr.Type, ct)),
            () => Read((client, _) => ReadQueueClientRoutesAsync((IArrActivityClient)client, ct)),
            () => Read((client, _) => ((IArrActivityClient)client).ReadActivityAsync("remotepathmapping", ct)));
    }

    internal IDisposable BeginCustomFormatScan(string category, CancellationToken ct)
    {
        var scan = CreateFormatQueueScan(category, ct);
        _formatQueueScan.Value = scan;
        return scan;
    }

    public async Task<bool> IsCustomFormatUnmetAsync(TorrentInfo expected, string category, CancellationToken cancellationToken = default)
        => IsRejection(await AssessTorrentCustomFormatAsync(expected, category, refresh: false, cancellationToken));

    public async Task<bool> ConfirmCustomFormatUnmetAsync(TorrentInfo expected, string category, CancellationToken ct)
        => IsRejection(await AssessTorrentCustomFormatAsync(expected, category, refresh: true, ct));

    internal static bool IsRejection(FormatAssessment assessment)
        => assessment is FormatAssessment.BelowCurrent or FormatAssessment.BelowMinimum;

    internal async Task<FormatAssessment> AssessTorrentCustomFormatAsync(TorrentInfo expected, string category, bool refresh, CancellationToken ct)
    {
        using var failureObservation = FailureObservation.Begin();
        var key = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (key == null || expected.AddedOn <= 0 || expected.IsAutomationExcluded()
            || QueuePayloadPath(expected.SavePath) == null || QueuePayloadPath(expected.ContentPath) == null
            || _config.GetTorrentClient(expected.ClientInstanceId) is not { Disabled: false }
            || _qbitManager.GetClient(expected.ClientInstanceId) is not { } targetClient) return FormatAssessment.Unavailable;
        var arr = _config.ArrInstances[key];
        if (!CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, expected)) return FormatAssessment.Unavailable;
        var enforce = arr.Search.ForceMinimumCustomFormat;
        try
        {
            ct.ThrowIfCancellationRequested();
            var scan = _formatQueueScan.Value;
            var useScan = !refresh && scan is { Ended: false } && string.Equals(scan.Category, category, StringComparison.OrdinalIgnoreCase);
            using var independent = useScan ? null : CreateFormatQueueScan(category, ct);
            scan = useScan ? scan! : independent!;
            var candidates = (await scan.Queue.Value)[expected.Hash].ToArray();
            if (candidates.Length == 0) return FormatAssessment.Unavailable;
            var snapshot = candidates.Select(row => row.Ownership).ToArray();
            Task<(ParkingQueueRow[] Rows, TorrentInfo? Current, bool OtherRows)> AttributeAsync(FormatQueueScan evidence, ParkingQueueRow[] ownership)
                => ReadOwnedQueueRowsAsync(ownership, expected, removed: false, ct, requireClientRoute: false,
                    sonarr: arr.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase), () => evidence.Routes.Value, () => evidence.Mappings.Value,
                    scoreInspection: true);
            var (rows, _, otherRows) = await AttributeAsync(scan, snapshot);
            if (otherRows || rows.Length == 0 || !ReferenceEquals(_qbitManager.GetClient(expected.ClientInstanceId), targetClient))
                return FormatAssessment.Unavailable;

            FormatAssessment? outcome = null;
            var resources = new Dictionary<string, JToken>(StringComparer.Ordinal);
            using var client = refresh ? ArrImportClient.Create(arr) : null;
            async Task<JToken> Read(string resource)
            {
                if (!resources.TryGetValue(resource, out var value)) resources[resource] = value = await client!.ReadImportAsync(resource, ct);
                return value;
            }

            var ownedIds = rows.Select(row => row.Id).ToHashSet();
            foreach (var row in candidates.Where(row => ownedIds.Contains(row.Ownership.Id)))
            {
                if (!row.ValidTargets || row.ParentId is not > 0 || !row.Incoming.HasValue) return FormatAssessment.Unavailable;
                var type = arr.Type.ToLowerInvariant();
                var targets = refresh ? await ReadLiveFormatTargetsAsync(type, row, Read)
                    : await ReadCatalogFormatTargetsAsync(type, key, row, enforce, ct);
                if (targets == null) return FormatAssessment.Unavailable;
                var assessment = AssessCustomFormat(row.Incoming, targets.Installed, enforce, targets.Minimum);
                if (assessment == FormatAssessment.Unavailable) return assessment;
                if (outcome == null || IsRejection(assessment)) outcome = assessment;
            }
            if (outcome is { } result && IsRejection(result))
            {
                // Recheck identity after scoring. Final removal confirmation also re-reads queue and routes:
                // the Arr download may have changed while installed media evidence was being read.
                using var freshScan = refresh ? CreateFormatQueueScan(category, ct) : null;
                var freshCandidates = refresh ? (await freshScan!.Queue.Value)[expected.Hash].ToArray() : candidates;
                var (freshRows, _, ambiguous) = await AttributeAsync(freshScan ?? scan, freshCandidates.Select(row => row.Ownership).ToArray());
                if (ambiguous || !ownedIds.SetEquals(freshRows.Select(row => row.Id))
                    || !ReferenceEquals(_qbitManager.GetClient(expected.ClientInstanceId), targetClient)
                    || !_config.IsOperationCurrent()) return FormatAssessment.Unavailable;
                if (refresh)
                {
                    var before = candidates.Where(row => ownedIds.Contains(row.Ownership.Id)).ToDictionary(row => row.Ownership.Id);
                    foreach (var latest in freshCandidates.Where(row => ownedIds.Contains(row.Ownership.Id)))
                    {
                        var first = before[latest.Ownership.Id];
                        if (!latest.ValidTargets || latest.Incoming != first.Incoming || latest.ParentId != first.ParentId
                            || !latest.Targets.ToHashSet().SetEquals(first.Targets)
                            || latest.Ownership.OutputPath != first.Ownership.OutputPath
                            || latest.Ownership.DownloadClient != first.Ownership.DownloadClient) return FormatAssessment.Unavailable;
                    }
                    var routesBefore = rows.ToDictionary(row => row.Id, row => row.VerifiedClientId);
                    if (freshRows.Any(row => routesBefore[row.Id] != row.VerifiedClientId)) return FormatAssessment.Unavailable;
                }
            }
            return outcome ?? FormatAssessment.Unavailable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Unable to verify custom-format evidence for torrent {Hash} in {Category}", expected.Hash, category);
            return FormatAssessment.Unavailable;
        }
    }

    private static int? FormatInteger(JToken? value)
        => value?.Type == JTokenType.Integer && ArrCatalogInventory.OptionalInteger(value) ? value.Value<int>() : null;

    private static async Task<ILookup<string, QueueFormat>> ReadFormatQueueAsync(IArrImportClient client, string type, CancellationToken ct)
    {
        var rows = await ReadImportQueueRecordsAsync(client, ct);
        var parentField = type.ToLowerInvariant() switch { "radarr" => "movieId", "sonarr" => "seriesId", "lidarr" => "albumId", _ => "bookId" };
        return rows.Where(row => !string.IsNullOrWhiteSpace(row.Value<string>("downloadId"))).Select(row =>
        {
            var ownership = new ParkingQueueRow(row.Value<int>("id"), row.Value<string>("downloadId"), row.Value<string>("outputPath"), [], row.Value<string>("downloadClient"));
            int[] targets = [];
            var validTargets = true;
            if (parentField == "seriesId")
            {
                var many = row["episodeIds"];
                var single = row["episodeId"];
                validTargets = (many == null || many.Type == JTokenType.Null || many is JArray array
                    && array.All(id => FormatInteger(id) is > 0) && array.Values<int>().Distinct().Count() == array.Count)
                    && ArrCatalogInventory.OptionalInteger(single, 0);
                if (validTargets)
                {
                    if (many is JArray ids) targets = ids.Values<int>().ToArray();
                    if (FormatInteger(single) is > 0 and var episode)
                    {
                        if (targets.Length == 0) targets = [episode];
                        else if (!targets.Contains(episode)) validTargets = false;
                    }
                    validTargets &= targets.Length > 0;
                }
            }
            return new QueueFormat(ownership, FormatInteger(row["customFormatScore"]), FormatInteger(row[parentField]), targets, validTargets);
        }).ToLookup(row => row.Ownership.Hash!, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<FormatTargets?> ReadCatalogFormatTargetsAsync(string type, string key, QueueFormat row, bool enforce, CancellationToken ct)
    {
        switch (type)
        {
            case "radarr":
                var movie = await _dbContext.Movies.AsNoTracking().SingleOrDefaultAsync(item => item.ArrInstance == key && item.ArrId == row.ParentId, ct);
                return movie == null || movie.Reason == ArrSyncService.MovieFileMetadataUnavailable ? null : new(movie.HasFile || movie.MovieFileId > 0 ? [movie.CustomFormatScore] : [], movie.MinCustomFormatScore);
            case "lidarr":
                var album = await _dbContext.Albums.AsNoTracking().SingleOrDefaultAsync(item => item.ArrInstance == key && item.ArrId == row.ParentId, ct);
                return album == null || album.Reason == SonarrSearchScope.FileMetadataUnavailable ? null : new(album.HasFile ? [album.CustomFormatScore] : [], album.MinCustomFormatScore);
            case "readarr":
                var book = await _dbContext.Books.AsNoTracking().SingleOrDefaultAsync(item => item.ArrInstance == key && item.ArrId == row.ParentId, ct);
                return book == null || book.Reason == SonarrSearchScope.FileMetadataUnavailable ? null : new(book.HasFile || book.BookFileId > 0 ? [book.CustomFormatScore] : [], book.MinCustomFormatScore);
            case "sonarr":
                var episodes = await _dbContext.Episodes.AsNoTracking().Where(item => item.ArrInstance == key && row.Targets.Contains(item.ArrId)
                    && (row.ParentId == null || item.ArrSeriesId == row.ParentId)).ToListAsync(ct);
                if (episodes.Count == 0 || episodes.Count != row.Targets.Length || episodes.Any(item => item.Reason == SonarrSearchScope.FileMetadataUnavailable)) return null;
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
                    if (FormatInteger(episode["id"]) != episodeId || FormatInteger(episode["seriesId"]) != id) return null;
                    await AddLiveFileScoreAsync(read, "episode", episode, profile, installed);
                }
                break;
            case "lidarr":
                var album = await ReadFormatResourceAsync(read, "album", id);
                if (FormatInteger(album["artistId"]) is not (> 0 and var artistId)) return null;
                var artist = await ReadFormatResourceAsync(read, "artist", artistId);
                profile = await ReadEffectiveFormatProfileAsync(read, album, artist);
                var trackFiles = await ReadFormatFileListAsync(read, "trackfile", "albumId", id);
                if (trackFiles.Any(file => FormatInteger(file["albumId"]) != id || FormatInteger(file["artistId"]) != artistId)
                    || !ArrCatalogInventory.ValidFileCount(album, "trackFileCount", percent: true)) return null;
                var statistics = album["statistics"] as JObject;
                if (trackFiles.Count == 0 && statistics?["percentOfTracks"]?.Value<double?>() is > 0) return null;
                var tracksInventory = await ReadFormatFileListAsync(read, "track", "albumId", id);
                var links = new Dictionary<int, int>();
                foreach (var track in tracksInventory)
                    if (!TryReadSiblingLink(track, "artistId", artistId, id, "trackFileId", out var trackId, out var linkedFile)
                        || !links.TryAdd(trackId, linkedFile)) return null;
                // Equal counts do not prove that the linked tracks refer to the current installed files.
                if (!SiblingCountsMatch(album, type, artistId, id, null, links)
                    || !ArrCatalogInventory.LidarrFileLinksMatch(FormatInteger(statistics?["trackFileCount"]),
                        links.Values.Select(link => (int?)link), trackFiles.Select(file => FormatInteger(file["id"])!.Value))) return null;
                var tracks = trackFiles.Select(file => CustomFormatScore(file, profile)).ToArray();
                if (tracks.Length > 0)
                    installed.Add(tracks.All(score => score.HasValue) ? (int)(tracks.Sum(score => (long)score!.Value) / tracks.Length) : null);
                break;
            case "readarr":
                var book = await ReadFormatResourceAsync(read, "book", id);
                if (FormatInteger(book["authorId"]) is not (> 0 and var authorId)) return null;
                profile = await ReadEffectiveFormatProfileAsync(read, book, await ReadFormatResourceAsync(read, "author", authorId));
                installed = (await ReadVerifiedReadarrFilesAsync(read, book, id, authorId)).Select(file => CustomFormatScore(file, profile)).ToList();
                break;
            default:
                return null;
        }
        return new(installed, ReadMinimumFormatScore(profile));
    }

    private static async Task<JObject> ReadFormatResourceAsync(Func<string, Task<JToken>> read, string kind, int id)
    {
        if (id > 0 && await read($"{kind}/{id}") is JObject item && ExactMedia(item, id)) return item;
        throw new IOException("Arr did not confirm the requested media or file identity.");
    }

    private static async Task<JObject?> ReadFormatProfileAsync(Func<string, Task<JToken>> read, JObject item)
    {
        if (!ExactOptionalField(item, "qualityProfileId") || !ArrCatalogInventory.OptionalInteger(item["qualityProfileId"], 0))
            throw new IOException("Invalid quality profile identity.");
        var id = FormatInteger(item["qualityProfileId"]);
        if (id is not > 0) return null;
        return SelectFormatProfile(await read("qualityprofile"), id)
            ?? throw new IOException("Arr did not confirm the requested quality profile.");
    }

    private static Task<JObject?> ReadEffectiveFormatProfileAsync(Func<string, Task<JToken>> read, JObject item, JObject parent)
    {
        if (!ExactOptionalField(item, "qualityProfileId") || !ArrCatalogInventory.OptionalInteger(item["qualityProfileId"], 1))
            throw new IOException("Invalid media quality profile identity.");
        return ReadFormatProfileAsync(read, FormatInteger(item["qualityProfileId"]) is > 0 ? item : parent);
    }

    private static int? ReadMinimumFormatScore(JObject? profile)
        => profile?["minFormatScore"]?.Type == JTokenType.Integer ? profile["minFormatScore"]!.Value<int>() : null;

    private static async Task AddLiveFileScoreAsync(Func<string, Task<JToken>> read, string kind, JObject item, JObject? profile, List<int?> scores)
    {
        var ownerField = kind == "movie" ? "movieId" : "seriesId";
        if (FormatInteger(item[kind == "movie" ? "id" : ownerField]) is not (> 0 and var owner))
            throw new IOException("Arr did not confirm the media owner.");
        var fileId = kind == "movie" ? await ReadMovieFileIdAsync(read, item, owner) : NativeFileId(item, kind, ownerField, owner);
        if (fileId > 0)
        {
            var file = await ReadFormatResourceAsync(read, kind + "file", fileId.Value);
            if (!ExactFileOwner(file, fileId.Value, ownerField, owner))
                throw new IOException("Arr returned a file belonging to a different media item.");
            scores.Add(CustomFormatScore(file, profile));
        }
        else if (fileId != 0) throw new IOException("Arr did not confirm whether the item has an installed file.");
    }

    private static async Task<JArray> ReadFormatFileListAsync(Func<string, Task<JToken>> read, string kind, string target, int id)
    {
        var files = await read($"{kind}?{target}={id}") as JArray ?? throw new IOException("Invalid installed file inventory.");
        ValidateInstalledFileInventory(files, target, id);
        return files;
    }

    private static void ValidateInstalledFileInventory(JArray files, string target, int id)
    {
        var ids = new HashSet<int>();
        if (files.Any(file => file is not JObject item || ArrQueuePaging.HasAmbiguousFields(item)
            || FormatInteger(file["id"]) is not (> 0 and var fileId) || !ids.Add(fileId)
            || !ArrCatalogInventory.OptionalInteger(file[target], 1)
            || FormatInteger(file[target]) is int owner && owner != id))
            throw new IOException("Arr did not confirm the installed file inventory.");
    }
}

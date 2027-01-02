using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class SonarrApiDiscoveryTests : IDisposable
{
    private readonly HttpListener _listener;
    private readonly Task _loop;
    private readonly ConcurrentQueue<(string Path, string Method, string Body)> _requests = new();
    private readonly string _url;
    private string _version = "v5";
    private int _discoveryStatus = 200;
    private int _statusCode = 200;
    private string? _discoveryJson;
    private string? _statusJson;
    private bool _failWrites;
    private bool _episodeMetadataFixture;
    private bool _episodeMetadataUnavailable;
    private bool _incompleteSupplementalFile;
    private string? _invalidBasicFileEvidence;
    private bool _failSearchWrites;
    private int _searchWriteError = 400;
    private bool _keepQueueAfterDelete;
    private string? _profilesJson;
    private bool _specialsSeasonMonitored;
    private bool _omitSpecialsSeasonMonitoring;
    private bool _enumDeleteContract;
    private int _automaticSearches;
    private (bool Remove, bool Blocklist)? _deletion;
    private string? _queueJson;
    private bool _scoreFixture;
    private bool _consumeVerifiedRows;
    private Func<int, string>? _queuePage;
    private int _seriesProfile = 1;
    private string _commandsJson = "[]";
    private Func<int, int, string>? _commandInventory;
    private string _historyJson = "[]";
    private string? _commandResponseJson;
    private bool _limitAfterFirstSearch;
    private bool _invalidInventoryAfterTwoSearches;
    private readonly string _key = Guid.NewGuid().ToString();

    public SonarrApiDiscoveryTests()
    {
        _listener = LoopbackHttpListener.Start(out var port);
        _url = $"http://127.0.0.1:{port}/sonarr";
        _loop = Task.Run(ListenAsync);
    }


    [Theory]
    [InlineData("radarr", "v3", "downloadFolderImported")]
    [InlineData("sonarr", "v5", "downloadFolderImported")]
    [InlineData("lidarr", "v1", "trackFileImported")]
    [InlineData("readarr", "v1", "bookFileImported")]
    public async Task ImportConfirmationRequiresCurrentHistoryAndCompleteQueue(string type, string version, string eventType)
    {
        _version = version;
        var config = new TorrentarrConfig();
        config.ArrInstances[type] = new() { Category = "media", Type = type, URI = _url, APIKey = _key };
        var extension = type switch { "readarr" => ".epub", "lidarr" => ".flac", _ => ".mkv" };
        config.ArrInstances[type].Torrent.FileExtensionAllowlist = [extension];
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var added = DateTimeOffset.Parse("2026-11-04T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        config.TorrentClients["qBit"] = new() { Host = "fixture" };
        var nativeRoot = "/unmounted-import-fixture-" + Guid.NewGuid().ToString("N");
        var torrent = new TorrentInfo
        {
            Hash = "hash",
            ClientInstanceId = "qBit",
            EndpointBinding = new string('A', 64),
            AddedOn = added.ToUnixTimeSeconds(),
            Category = "media",
            ContentPath = nativeRoot + "/current" + extension,
            SavePath = nativeRoot
        };
        var client = new Moq.Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, Moq.It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentFileRecord { Index = 0, Name = "current" + extension, Size = 4, Progress = 1, Priority = 1 }]);
        var registry = new Moq.Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, db);
        var history = new JObject
        {
            ["id"] = 99,
            ["downloadId"] = "HASH",
            ["eventType"] = eventType,
            ["date"] = added.AddSeconds(1).ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = torrent.ContentPath }
        };
        foreach (var field in type switch
        {
            "radarr" => new[] { "movieId" },
            "sonarr" => ["seriesId", "episodeId"],
            "lidarr" => ["artistId", "albumId", "trackId"],
            _ => ["authorId", "bookId"]
        }) history[field] = 12;
        _historyJson = new JArray(history).ToString(Formatting.None);

        _queuePage = page => page == 1
            ? """{"page":1,"pageSize":1,"totalRecords":2,"records":[{"id":1,"downloadId":"OTHER"}]}"""
            : """{"page":2,"pageSize":1,"totalRecords":2,"records":[{"id":2,"downloadId":"HASH"}]}""";
        (await service.IsImportedAsync(torrent, "media", added)).Should().BeFalse();
        _requests.Should().Contain(request => request.Path.Contains("page=2"));
        _requests.Should().Contain(request => request.Path.Contains("/history/since?") && request.Path.Contains("eventType=3"));

        _queuePage = page => page == 1
            ? """{"page":1,"pageSize":1,"totalRecords":2,"records":[{"id":1,"downloadId":"OTHER"}]}"""
            : """{"page":2,"pageSize":1,"totalRecords":2,"records":[]}""";
        (await service.IsImportedAsync(torrent, "media", added)).Should().BeFalse();

        _queuePage = _ => """{"page":1,"pageSize":1,"totalRecords":0,"records":[]}""";
        (await service.IsImportedAsync(torrent, "media", added)).Should().BeTrue();
        var saved = await ImportReceiptScope.Rows(db, torrent, "import-plan").SingleAsync();
        var receipt = ImportPlanReceipt.Parse(saved.Data);
        receipt.State.Should().Be("confirmed");
        receipt.Type.Should().Be(type);
        receipt.Files.Single().MediaIds.Should().Equal(12);
        receipt.Files.Single().ExternalNativeOnly.Should().BeTrue();
        service = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, db);
        (await service.IsImportedAsync(torrent, "media", added)).Should().BeTrue("the exact saved receipt survives service recreation");
        (await service.IsImportedAsync(torrent, "media", added.AddSeconds(2))).Should().BeTrue(
            "the history floor controls fresh evidence, not an already verified exact-incarnation import");
    }

    [Theory]
    [InlineData("radarr", "v3")]
    [InlineData("sonarr", "v3")]
    [InlineData("sonarr", "v5")]
    [InlineData("lidarr", "v1")]
    [InlineData("readarr", "v1")]
    public async Task ActivityEvidence_UsesClientApiAndPreservesBasePath(string type, string version)
    {
        _version = version;
        _commandsJson = "[{\"id\":42,\"name\":\"EpisodeSearch\",\"status\":\"completed\"}]";
        _historyJson = "[{\"id\":99,\"downloadId\":\"HASH\",\"eventType\":\"downloadFolderImported\"}]";
        IArrActivityClient client = type switch
        {
            "radarr" => new RadarrClient(_url, _key),
            "sonarr" => new SonarrClient(_url, _key),
            "lidarr" => new LidarrClient(_url, _key),
            _ => new ReadarrClient(_url, _key)
        };
        (await client.ReadActivityAsync("command", default)).Single()["id"]!.Value<int>().Should().Be(42);
        (await client.ReadActivityAsync("history/since?date=2026-11-04T12%3A00%3A00Z&eventType=3", default)).Single()["id"]!.Value<int>().Should().Be(99);
        _requests.Should().Contain(r => r.Path.StartsWith($"/sonarr/api/{version}/history/since?") && r.Path.Contains("eventType=3"));
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("v5")]
    public async Task SearchTracking_CapturesRealAcceptedCommandWithoutChangingBooleanApi(string version)
    {
        _version = version; _commandResponseJson = "{\"id\":42}";
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key };
        using (ArrActivityTracking.Begin(db, NullLogger.Instance, "Sonarr-test", config, "search"))
            (await new SonarrClient(_url, _key).SearchEpisodeAsync([1, 2])).Should().BeTrue();
        var operation = await db.ArrActivityOperations.SingleAsync();
        operation.CommandId.Should().Be(42); operation.Instance.Should().Be("Sonarr-test"); operation.ConfirmedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("v5")]
    public async Task EpisodeFileMetadataFailureFallsBackOnceAndRecoversOnLaterRead(string version)
    {
        _version = version;
        _episodeMetadataFixture = true;
        _episodeMetadataUnavailable = true;
        var client = new SonarrClient(_url, _key);
        var first = await client.GetEpisodesAsync(1);
        first.Should().HaveCount(2);
        first.Single(ep => ep.HasFile).FileMetadataUnavailable.Should().BeTrue();
        first.Single(ep => !ep.HasFile).FileMetadataUnavailable.Should().BeFalse();
        _requests.Count(r => r.Path.Contains("/episode?")).Should().Be(2);
        _episodeMetadataUnavailable = false;
        var recovered = await client.GetEpisodesAsync(1);
        recovered.Single(ep => ep.HasFile).EpisodeFile!.Id.Should().Be(110);
        recovered.Should().OnlyContain(ep => !ep.FileMetadataUnavailable);
        _requests.Count(r => r.Path.Contains("/episode?")).Should().Be(3);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("contradictory")]
    [InlineData("negative")]
    public async Task BasicEpisodeFallbackRejectsMissingFilePresenceEvidence(string evidence)
    {
        _version = "v3";
        _episodeMetadataFixture = true;
        _episodeMetadataUnavailable = true;
        _invalidBasicFileEvidence = evidence;
        var client = new SonarrClient(_url, _key);
        var act = () => client.GetEpisodesAsync(1);
        await act.Should().ThrowAsync<IOException>();
        _requests.Count(r => r.Path.Contains("/episode?")).Should().Be(2);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task CatalogFallbackKeepsMissingEpisodesSearchableAndWithholdsUnverifiedUpgrades(bool incompleteSupplementalFile, bool upgradesEnabled)
    {
        _version = "v3";
        _episodeMetadataFixture = true;
        _episodeMetadataUnavailable = true;
        _incompleteSupplementalFile = incompleteSupplementalFile;
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.Search.SearchMissing = true;
        arr.Search.QualityUnmetSearch = upgradesEnabled;
        arr.Search.CustomFormatUnmetSearch = upgradesEnabled;
        cfg.ArrInstances["Sonarr-test"] = arr;
        _profilesJson = """[{"id":1,"name":"Standard","minCustomFormatScore":10,"upgradeAllowed":true}]""";
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var issues = new Mock<IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, cfg, db, null, null, issues.Object);
        await sync.SyncAsync("Sonarr-test");
        var episodes = await db.Episodes.AsNoTracking().ToListAsync();
        episodes.Should().HaveCount(4);
        episodes.Where(ep => ep.HasFile).Should().OnlyContain(ep => ep.Reason == SonarrSearchScope.FileMetadataUnavailable && ep.CustomFormatScore == null);
        SonarrSearchScope.Candidates(SonarrSearchScope.Project(episodes.AsQueryable()).ToList(), arr.Search, DateTime.UtcNow).Should().OnlyContain(c => c.Reason == "Missing").And.HaveCount(2);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.sync.episode-file-metadata"), It.IsAny<CancellationToken>()), Times.Once());
        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.sync.episode-file-metadata"),
            It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        _episodeMetadataUnavailable = false;
        await sync.SyncAsync("Sonarr-test");
        var recovered = await db.Episodes.AsNoTracking().Where(ep => ep.HasFile).ToListAsync();
        recovered.Should().HaveCount(2).And.OnlyContain(ep => ep.Reason != SonarrSearchScope.FileMetadataUnavailable && ep.CustomFormatScore == 20);
        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.sync.episode-file-metadata"),
            It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("v5")]
    public async Task Client_RoutesAllOperations_AndPreservesProfileFields(string version)
    {
        _version = version;
        var client = new SonarrClient(_url, _key);
        (await client.GetSystemInfoAsync()).Version.Should().StartWith(version == "v3" ? "4." : "5.");
        await client.GetSeriesAsync();
        await client.GetSeriesAsync(1);
        await client.UpdateSeriesAsync(new SonarrSeries { Id = 1, QualityProfileId = 1 });
        (await client.GetEpisodesAsync(1)).Single().EpisodeFile!.Id.Should().Be(8);
        await client.GetWantedAsync();
        var queue = await client.GetQueueAsync();
        queue.Records.Single().EpisodeIds.Should().Equal(1, 2);
        queue.Records.Single().EpisodeId.Should().BeNull();
        queue.Records.Single().SizeLeft.Should().Be(100);
        await client.SearchSeriesAsync(1);
        (await client.SearchSeasonAsync(1, 2)).Should().BeTrue();
        await client.SearchEpisodeAsync(new List<int> { 1, 2 });
        await client.TriggerDownloadedEpisodesScanAsync("/downloads", "abc");
        await client.GetCommandsAsync();
        await client.GetEpisodeFileAsync(8);
        await client.GetEpisodeFilesAsync(1);
        await client.GetQualityProfilesAsync();
        await client.RssSyncAsync();
        await client.RefreshMonitoredDownloadsAsync();
        await client.RescanAsync();
        (await client.UpdateSeriesQualityProfileAsync(1, 9)).Should().BeTrue();
        var requests = _requests.ToArray();
        var seasonSearch = requests.Single(r => r.Method == "POST" && r.Body.Contains("SeasonSearch"));
        var seasonCommand = JObject.Parse(seasonSearch.Body);
        seasonCommand.Value<int>("seriesId").Should().Be(1);
        seasonCommand.Value<int>("seasonNumber").Should().Be(2);
        requests.Count(r => r.Path == "/sonarr/api").Should().Be(1);
        requests.Where(r => r.Path != "/sonarr/api").Should().OnlyContain(r => r.Path.StartsWith($"/sonarr/api/{version}/"));
        requests.Single(r => r.Path.Contains("/episode?")).Path.Should().Contain(version == "v5"
            ? "includeSubresources=episodeFile" : "includeEpisodeFile=true");
        requests.Single(r => r.Path.Contains("/queue?")).Path.Should().Contain("includeUnknownSeriesItems=true");
        var put = requests.Single(r => r.Method == "PUT" && r.Body.Contains("\"qualityProfileId\":9"));
        put.Body.Should().Contain("\"tags\":[7]").And.Contain("\"qualityProfileId\":9");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingRetries_ResolutionFailureDoesNotBlockOthers_ButSubmissionFailureStops(bool failSubmission)
    {
        _failSearchWrites = failSubmission;
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.Search.SearchBySeries = "episode";
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.SonarrSearchRetries.Add(new()
        {
            ArrInstance = "Sonarr-test",
            DownloadId = "A-invalid",
            Server = ArrActivityTracking.ServerKey(arr),
            OwnerCategory = arr.Category,
            CandidatesJson = failSubmission
                ? """[{"ArrId":99,"SeriesId":7,"Reason":"Retry"},{"ArrId":1,"SeriesId":7,"Type":"Episode","Reason":"Retry"}]"""
                : """[{"ArrId":99,"SeriesId":7,"Reason":"Retry"}]"""
        });
        db.SonarrSearchRetries.Add(new()
        {
            ArrInstance = "Sonarr-test",
            DownloadId = "B-valid",
            Server = ArrActivityTracking.ServerKey(arr),
            OwnerCategory = arr.Category,
            CandidatesJson = """[{"ArrId":2,"SeriesId":7,"Type":"Episode","Reason":"Retry"}]"""
        });
        await db.SaveChangesAsync();

        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, cfg, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));

        await SonarrRetryQueue.ExecuteAsync(db, executor, "Sonarr-test", NullLogger.Instance, default, arr);

        var search = JObject.Parse(_requests.Single(r => r.Method == "POST").Body);
        search["episodeIds"]!.ToObject<List<int>>()!.Should().Equal(failSubmission ? 1 : 2);
        (await db.SonarrSearchRetries.CountAsync()).Should().Be(failSubmission ? 2 : 1);
        (await db.SonarrSearchRetries.FindAsync("Sonarr-test", "A-invalid", "")).Should().NotBeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Worker_RestoresExpiredOrDisabledProfilesWithoutScheduledSearch(bool processingOnly, bool disabled)
    {
        _seriesProfile = 2;
        _queueJson = """{"records":[]}""";
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig
        {
            Type = "sonarr",
            URI = _url,
            APIKey = _key,
            Category = "tv",
            ProcessingOnly = processingOnly,
            ReSearch = true
        };
        arr.Search.SearchMissing = false;
        arr.Search.UseTempForMissing = !disabled;
        arr.Search.TempProfileResetTimeoutMinutes = disabled ? 0 : 1;
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Series.Add(new()
        {
            ArrInstance = "Sonarr-test",
            ArrId = 7,
            OriginalProfileId = 9,
            ProfileRecoveryBinding = QualityProfileSwitcherService.BindingPrefix(arr) + "7",
            CurrentProfileId = 2,
            LastProfileSwitchTime = DateTime.UtcNow.AddMinutes(-2)
        });
        await db.SaveChangesAsync();
        var services = new ServiceCollection();
        services.AddLogging().AddSingleton(cfg).AddSingleton(db);
        services.AddScoped<QualityProfileSwitcherService>().AddScoped<ArrSyncService>();
        services.AddSingleton(Moq.Mock.Of<IArrMediaService>()).AddSingleton(Moq.Mock.Of<ISearchExecutor>());
        using var provider = services.BuildServiceProvider();
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, cfg, arr,
            new WorkerContext { InstanceName = "Sonarr-test" }, provider,
            new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
            Moq.Mock.Of<IConnectivityService>(), new SearchYearCursor(), new WorkerRuntimeMetrics());

        await worker.ProcessSearchAsync(default);

        JObject.Parse(_requests.Single(r => r.Method == "PUT").Body).Value<int>("qualityProfileId").Should().Be(9);
        (await db.Series.SingleAsync(s => s.ArrId == 7)).OriginalProfileId.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Blocklist_PartialSeriesRetryAdvancesToRemainingSeason(bool seriesOnly)
    {
        _queueJson = seriesOnly
            ? """{"records":[{"id":1,"downloadId":"ABC","seriesId":7}]}"""
            : """{"records":[{"id":1,"downloadId":"ABC","seriesId":7,"episodeIds":[1,2]}]}""";
        _limitAfterFirstSearch = true;
        _specialsSeasonMonitored = true;
        var cfg = new TorrentarrConfig();
        cfg.Settings.SearchLoopDelay = 1;
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = true };
        arr.Search.SearchBySeries = "series";
        arr.Search.SearchMissing = false;
        arr.Search.SearchLimit = 1;
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Episodes.AddRange(Enumerable.Range(1, 2).Select(id => new EpisodeFilesModel
        {
            ArrId = id,
            ArrInstance = "Sonarr-test",
            ArrSeriesId = 7,
            SeasonNumber = id,
            Monitored = true,
            Searched = true,
            HasFile = true,
            AirDateUtc = DateTime.UtcNow.AddYears(-1)
        }));
        await db.SaveChangesAsync();
        (await BlocklistVerifiedAsync(cfg, db)).Should().BeFalse();
        var pending = System.Text.Json.JsonSerializer.Deserialize<List<Torrentarr.Core.Services.SearchCandidate>>(
            (await db.SonarrSearchRetries.SingleAsync()).CandidatesJson)!;
        pending.Should().ContainSingle(c => c.ArrId == 2);

        _limitAfterFirstSearch = false;

        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, cfg, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        await SonarrRetryQueue.ExecuteAsync(db, executor, "Sonarr-test", NullLogger.Instance, default, arr);
        (await db.SonarrSearchRetries.ToListAsync()).Should().BeEmpty();
        _requests.Where(r => r.Method == "POST").Select(r => JObject.Parse(r.Body).Value<int>("seasonNumber"))
            .Should().Equal(1, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocklist_UnsubmittedRetriesAreSavedAndSubmittedOnNextCycle(bool failSubmission)
    {
        _queueJson = """{"records":[{"id":1,"downloadId":"ABC","seriesId":7,"episodeIds":[1,2]}]}""";
        _commandsJson = failSubmission ? "[]" : """[{"id":91,"name":"EpisodeSearch","status":"started"}]""";
        _failSearchWrites = failSubmission;
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = true };
        arr.Search.SearchBySeries = "episode";
        arr.Search.SearchMissing = false;
        arr.Search.SearchLimit = 1;
        cfg.ArrInstances["Sonarr-test"] = arr;
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using (var db = new TorrentarrDbContext(options))
        {
            (await BlocklistVerifiedAsync(cfg, db)).Should().BeFalse();
            (await db.SonarrSearchRetries.SingleAsync()).CandidatesJson.Should().Contain("\"ArrId\":1").And.Contain("\"ArrId\":2");
            _automaticSearches.Should().Be(0);
            if (!failSubmission) _requests.Should().NotContain(r => r.Method == "POST");
        }

        _commandsJson = "[]";
        _failSearchWrites = false;
        await using var restarted = new TorrentarrDbContext(options);

        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, cfg, restarted,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, restarted));
        await SonarrRetryQueue.ExecuteAsync(restarted, executor, "Sonarr-test", NullLogger.Instance, default, arr);
        (await restarted.SonarrSearchRetries.ToListAsync()).Should().BeEmpty();
        var body = JObject.Parse(_requests.Last(r => r.Method == "POST").Body);
        body.Value<string>("name").Should().Be("EpisodeSearch");
        body["episodeIds"]!.ToObject<List<int>>()!.Should().Equal(1, 2);
        _requests.Count(r => r.Method == "DELETE").Should().Be(1);
    }

    private (ArrImportService Service, TorrentInfo Torrent) ScoreService(TorrentarrConfig config, TorrentarrDbContext db)
    {
        const string payload = "/downloads/fixture";
        _scoreFixture = true;
        config.TorrentClients["fixture"] = new() { Host = "fixture" };
        var torrent = new TorrentInfo { Hash = "abc", ClientInstanceId = "fixture", Category = "tv", ContentPath = payload, SavePath = "/downloads", AddedOn = 1 };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("fixture")).Returns(client.Object);
        var rows = (JArray)JObject.Parse(_queueJson!)["records"]!;
        foreach (var row in rows.OfType<JObject>()) row["outputPath"] = payload;
        _queueJson = new JObject { ["records"] = rows }.ToString(Formatting.None);
        return (new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, db), torrent);
    }

    private async Task<bool> BlocklistVerifiedAsync(TorrentarrConfig config, TorrentarrDbContext db, Func<Task>? afterFirstPass = null)
    {
        const string payload = "/downloads/fixture";
        config.Settings.SearchLoopDelay = Math.Max(1, config.Settings.SearchLoopDelay);
        var arr = config.ArrInstances["Sonarr-test"];
        config.TorrentClients["fixture"] = new() { Host = "fixture" };
        var torrent = new TorrentInfo { Hash = "abc", ClientInstanceId = "fixture", Category = "tv", ContentPath = payload, AddedOn = 1 };
        TorrentInfo? current = torrent;
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("fixture")).Returns(client.Object);
        var originalQueue = _queueJson;
        var rows = (JArray)JObject.Parse(originalQueue!)["records"]!;
        foreach (var row in rows.OfType<JObject>())
            row["outputPath"] = payload;
        _queueJson = new JObject { ["records"] = rows }.ToString(Formatting.None);
        _consumeVerifiedRows = true;
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var fixtureDb = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await fixtureDb.Database.EnsureCreatedAsync();
        var actionDb = db.Database.IsSqlite() ? db : fixtureDb;
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, actionDb);
        try
        {
            await imports.PreparePostImportBlocklistAsync(torrent, "tv");
            current = null;
            await imports.ProcessStalledBlocklistAsync(torrent, "tv", removed: true);
            if (afterFirstPass != null)
            {
                await afterFirstPass();
                await imports.ProcessStalledBlocklistAsync(torrent, "tv", removed: true);
            }
        }
        finally
        {
            _consumeVerifiedRows = false;
            _queueJson = originalQueue;
        }
        if (!await actionDb.MaintenanceState.AnyAsync(row => row.Key.EndsWith("|stalled-queue") && row.Data.Contains("\"Stage\":\"done\"")))
            return false;
        if (!arr.ReSearch) return true;
        if (actionDb != db)
        {
            var retry = await actionDb.SonarrSearchRetries.AsNoTracking().SingleAsync();
            db.SonarrSearchRetries.Add(retry);
            await db.SaveChangesAsync();
        }

        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        await SonarrRetryQueue.ExecuteAsync(db, executor, "Sonarr-test", NullLogger.Instance, default, arr);
        return !await db.SonarrSearchRetries.AnyAsync();
    }

    [Theory]
    [InlineData("v3", false, false)]
    [InlineData("v3", false, true)]
    [InlineData("v3", true, false)]
    [InlineData("v3", true, true)]
    [InlineData("v5", false, false)]
    [InlineData("v5", false, true)]
    [InlineData("v5", true, false)]
    [InlineData("v5", true, true)]
    public async Task Delete_MapsFlags_WithoutReplayingFailedMutation(string version, bool remove, bool blocklist)
    {
        _version = version;
        _failWrites = true;
        (await new SonarrClient(_url, _key).DeleteFromQueueAsync(1, remove, blocklist)).Should().BeFalse();
        var deletion = _requests.Single(r => r.Method == "DELETE");
        deletion.Path.Should().Contain(version == "v5"
            ? $"removalMethod={(remove ? "removeFromClient" : "ignore")}&blocklistMethod={(blocklist ? "blocklistAndSearch" : "doNotBlocklist")}"
            : $"removeFromClient={remove.ToString().ToLowerInvariant()}&blocklist={blocklist.ToString().ToLowerInvariant()}");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Delete_PreservesIntentForBothReleasedV5Contracts(bool enums, bool remove, bool blocklist)
    {
        _enumDeleteContract = enums;
        _statusJson = enums ? "{\"version\":\"5.0.0.2608\"}" : "{\"version\":\"5.0.0.2569\"}";
        (await new SonarrClient(_url, _key).DeleteFromQueueAsync(1, remove, blocklist)).Should().BeTrue();
        _deletion.Should().Be((remove, blocklist));
        _automaticSearches.Should().Be(blocklist ? 1 : 0);
        _requests.Count(r => r.Method == "DELETE").Should().Be(1);
    }

    [Fact]
    public async Task SystemStatus_RemainsLiveWhenDiscoveryIsCached()
    {
        var client = new SonarrClient(_url, _key);
        await client.GetSystemInfoAsync();
        _statusCode = 401;
        var act = () => client.GetSystemInfoAsync();
        await act.Should().ThrowAsync<ArrApiException>();
        _requests.Count(r => r.Path == "/sonarr/api").Should().Be(1);
    }

    [Fact]
    public async Task Discovery_Coalesces_Refreshes_AndIsolatesCredentialsAndTls()
    {
        var clock = new TestClock();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SonarrApiDiscovery.ResolveAsync(_url, _key, false, clock)));
        _requests.Count(r => r.Path.EndsWith("/api")).Should().Be(1);
        _version = "v3";
        clock.Now = clock.Now.AddMinutes(5);
        (await SonarrApiDiscovery.ResolveAsync(_url, _key, false, clock)).ApiVersion.Should().Be("v3");
        await SonarrApiDiscovery.ResolveAsync(_url, _key + "other", false, clock);
        await SonarrApiDiscovery.ResolveAsync(_url, _key, true, clock);
        await SonarrApiDiscovery.ResolveAsync(_url + "/other", _key, false, clock);
        _requests.Count(r => r.Path.EndsWith("/api")).Should().Be(5);
    }

    [Fact]
    public async Task DiscoveryPrunesExpiredAndFailedIdleConnectionEntries()
    {
        var clock = new TestClock();
        await SonarrApiDiscovery.ResolveAsync(_url, _key, false, clock);
        string CacheKey(string apiKey) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{new Uri(_url).AbsoluteUri.TrimEnd('/')}\n{apiKey}\nFalse")));
        bool IsRetained(string apiKey)
        {
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var gate = typeof(SonarrApiDiscovery).GetField("CacheGate", flags)!.GetValue(null)!;
            lock (gate)
            {
                var cache = (System.Collections.IDictionary)typeof(SonarrApiDiscovery).GetField("Cache", flags)!.GetValue(null)!;
                return cache.Contains(CacheKey(apiKey));
            }
        }
        IsRetained(_key).Should().BeTrue();
        clock.Now = clock.Now.AddMinutes(5);
        await SonarrApiDiscovery.ResolveAsync(_url, _key + "rotated", false, clock);
        IsRetained(_key).Should().BeFalse();
        _discoveryStatus = 401;
        await FluentActions.Awaiting(() => SonarrApiDiscovery.ResolveAsync(_url, _key + "bad", false, clock))
            .Should().ThrowAsync<ArrApiException>();
        IsRetained(_key + "bad").Should().BeFalse();
        IsRetained(_key + "rotated").Should().BeTrue();
    }

    [Fact]
    public async Task DiscoveryCapacityPressureCannotEvictActiveGateOrReleaseCancelledWaiter()
    {
        var clock = new TestClock();
        var heldKey = _key + ":held";
        using var handler = new HeldDiscoveryHandler(heldKey);
        using var http = new HttpClient(handler);
        var held = SonarrApiDiscovery.ResolveAsync(_url, heldKey, false, clock, client: http);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            using var cancelled = new CancellationTokenSource();
            var waiting = SonarrApiDiscovery.ResolveAsync(_url, heldKey, false, clock, cancelled.Token, http);
            cancelled.Cancel();
            await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
            for (var index = 0; index < 130; index++)
                await SonarrApiDiscovery.ResolveAsync(_url, _key + ":pressure:" + index, false, clock, client: http);
            var third = SonarrApiDiscovery.ResolveAsync(_url, heldKey, false, clock, client: http);
            third.IsCompleted.Should().BeFalse();
            handler.Release.TrySetResult();
            await Task.WhenAll(held, third).WaitAsync(TimeSpan.FromSeconds(5));
            handler.HeldDiscoveryReads.Should().Be(1);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var gate = typeof(SonarrApiDiscovery).GetField("CacheGate", flags)!.GetValue(null)!;
            lock (gate)
            {
                var cache = (System.Collections.IDictionary)typeof(SonarrApiDiscovery).GetField("Cache", flags)!.GetValue(null)!;
                var idle = cache.Values.Cast<object>().Count(entry => (int)entry.GetType()
                    .GetField("Users", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(entry)! == 0);
                idle.Should().BeLessThanOrEqualTo(128);
            }
        }
        finally { handler.Release.TrySetResult(); }
    }

    private sealed class HeldDiscoveryHandler(string heldKey) : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _heldDiscoveryReads;
        public int HeldDiscoveryReads => Volatile.Read(ref _heldDiscoveryReads);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var discovery = request.RequestUri!.AbsolutePath.EndsWith("/api", StringComparison.Ordinal);
            if (discovery && request.Headers.GetValues("X-Api-Key").Single() == heldKey
                && Interlocked.Increment(ref _heldDiscoveryReads) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(discovery ? "{\"current\":\"v3\"}" : "{\"version\":\"4.0.0\"}")
            };
        }
    }

    [Fact]
    public async Task Discovery_FailedRefreshDoesNotUseStaleSelection()
    {
        var clock = new TestClock();
        await SonarrApiDiscovery.ResolveAsync(_url, _key, false, clock);
        clock.Now = clock.Now.AddMinutes(5);
        _discoveryStatus = 401;
        var act = () => SonarrApiDiscovery.ResolveAsync(_url, _key, false, clock);
        await act.Should().ThrowAsync<ArrApiException>();
        _discoveryStatus = 200;
        _version = "v3";
        (await act()).ApiVersion.Should().Be("v3");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_RetriesTransientDnsOnRefresh(bool cancelDuringRetry)
    {
        var clock = new TestClock();
        await SonarrApiDiscovery.ResolveAsync(_url, _key, false, clock);
        clock.Now = clock.Now.AddMinutes(5);
        _version = "v3";
        using var stop = new CancellationTokenSource();
        using var http = new HttpClient(new FailDiscoveryRead());
        var refresh = SonarrApiDiscovery.ResolveAsync(_url, _key, false, clock, stop.Token, http);
        if (cancelDuringRetry)
        {
            stop.Cancel();
            await FluentActions.Awaiting(() => refresh).Should().ThrowAsync<OperationCanceledException>();
            _requests.Count(r => r.Path == "/sonarr/api").Should().Be(1);
        }
        else
        {
            (await refresh).ApiVersion.Should().Be("v3");
            _requests.Count(r => r.Path == "/sonarr/api").Should().Be(2);
        }
    }

    [Fact]
    public async Task FailedCapacityRead_PreservesTwoAcceptedSearchesAndResolvesOnlyCapacityOnRecovery()
    {
        _invalidInventoryAfterTwoSearches = true;
        var config = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.Search.SearchBySeries = "episode";
        config.Settings.SearchLoopDelay = 1;
        config.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Episodes.AddRange(Enumerable.Range(1, 3).Select(id => new EpisodeFilesModel
        { ArrId = id, ArrInstance = "Sonarr-test", ArrSeriesId = 7, Monitored = true }));
        await db.SaveChangesAsync();
        var reporter = new Mock<IOperationalIssueReporter>();

        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db), reporter.Object);
        var candidates = Enumerable.Range(1, 3).Select(id => new SearchCandidate { ArrId = id, SeriesId = 7, Type = "Episode" }).ToArray();
        var result = await executor.ExecuteSearchesAsync("Sonarr-test", candidates);

        result.CapacityUnavailable.Should().BeTrue();
        result.LoopCompleted.Should().BeFalse();
        result.Errors.Should().BeEmpty();
        result.SearchedIds.Should().Equal(1, 2);
        _requests.Count(r => r.Method == "POST").Should().Be(2);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "search.capacity"), It.IsAny<CancellationToken>()), Times.Once);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "search.submission"), It.IsAny<CancellationToken>()), Times.Never);

        reporter.Invocations.Clear();
        _invalidInventoryAfterTwoSearches = false;
        (await executor.ExecuteSearchesAsync("Sonarr-test", [candidates[2]])).SearchedIds.Should().Equal(3);
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "search.capacity"), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("v5")]
    public async Task ProactiveSearch_RechecksArrCapacityAtAdmissionAndResumesPriority(string version)
    {
        _version = version;
        const string belowLimit = """
            [{"id":90,"name":"SeriesSearch","status":"queued"},
             {"id":91,"name":"EpisodeSearch","status":"completed"},
             {"id":93,"name":"RefreshSeries","status":"started"}]
            """;
        const string atLimit = """
            [{"id":90,"name":"SeriesSearch","status":"queued"},
             {"id":91,"name":"EpisodeSearch","status":"completed"},
             {"id":92,"name":"SeasonSearch","status":"started"},
             {"id":93,"name":"RefreshSeries","status":"started"}]
            """;
        // Demand changes after the first observation, then drains for the next cycle.
        _commandInventory = (reads, posts) => reads == 2 || posts > 0 ? atLimit : belowLimit;
        _commandResponseJson = "{\"id\":42}";
        var config = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.Search.SearchBySeries = "episode";
        arr.Search.SearchLimit = 2;
        config.Settings.SearchLoopDelay = 1;
        config.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.Episodes.AddRange(Enumerable.Range(1, 2).Select(id => new EpisodeFilesModel
        { ArrId = id, ArrInstance = "Sonarr-test", ArrSeriesId = 7, Monitored = true }));
        await db.SaveChangesAsync();

        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        var candidates = new[]
        {
            new SearchCandidate { ArrId = 1, SeriesId = 7, Type = "Episode", Priority = 5 },
            new SearchCandidate { ArrId = 2, SeriesId = 7, Type = "Episode", Priority = 1 }
        };

        var held = await executor.ExecuteSearchesAsync("Sonarr-test", candidates);
        held.CapacityUnavailable.Should().BeFalse();
        held.LoopCompleted.Should().BeFalse();
        held.SearchesTriggered.Should().Be(0);
        _requests.Should().OnlyContain(r => r.Method == "GET");
        _requests.Count(r => r.Path.EndsWith("/command", StringComparison.Ordinal)).Should().Be(2);
        (await db.Episodes.AsNoTracking().ToListAsync()).Should().OnlyContain(e => !e.Searched);
        (await db.ArrActivityOperations.CountAsync()).Should().Be(0);

        var resumed = await executor.ExecuteSearchesAsync("Sonarr-test", candidates);
        resumed.SearchesTriggered.Should().Be(1);
        resumed.SearchedIds.Should().Equal(2);
        var post = _requests.Should().ContainSingle(r => r.Method != "GET").Subject;
        post.Method.Should().Be("POST");
        _requests.Where(r => r.Path.EndsWith("/command", StringComparison.Ordinal))
            .Should().OnlyContain(r => r.Path == $"/sonarr/api/{version}/command");
        var command = JObject.Parse(post.Body);
        command.Value<string>("name").Should().Be("EpisodeSearch");
        command["episodeIds"]!.Values<int>().Should().Equal(2);
        (await db.Episodes.AsNoTracking().SingleAsync(e => e.ArrId == 1)).Searched.Should().BeFalse();
        (await db.ArrActivityOperations.SingleAsync()).CommandId.Should().Be(42);
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("v5")]
    public async Task Discovery_FallsBackFor404(string version)
    {
        _version = version;
        _discoveryStatus = 404;
        (await SonarrApiDiscovery.ResolveAsync(_url, _key, false)).ApiVersion.Should().Be(version);
        _requests.Should().Contain(r => r.Path.EndsWith("/v3/system/status"));
    }

    [Theory]
    [InlineData("v3", "")]
    [InlineData("v3", " \t\r\n")]
    [InlineData("v5", "")]
    [InlineData("v5", " \t\r\n")]
    public async Task Discovery_EmptySuccessUsesValidatedLegacyFallback(string version, string body)
    {
        _version = version;
        _discoveryJson = body;
        await new SonarrClient(_url, _key).GetSeriesAsync();
        (await SonarrApiDiscovery.ResolveAsync(_url, _key, false)).ApiVersion.Should().Be(version);
        _requests.Should().Contain(r => r.Path == "/sonarr/api/v3/system/status");
        _requests.Should().Contain(r => r.Path == $"/sonarr/api/{version}/series");
        _requests.Count(r => r.Path == "/sonarr/api").Should().Be(1);
    }

    [Theory]
    [InlineData(401, null)]
    [InlineData(403, null)]
    [InlineData(200, "<html>login</html>")]
    [InlineData(200, "{\"current\":\"v6\"}")]
    [InlineData(200, "{}")]
    [InlineData(200, "{\"current\":[]}")]
    [InlineData(200, "{\"current\":{}}")]
    public async Task Discovery_DoesNotFallbackOrCacheFailures(int status, string? json)
    {
        _discoveryStatus = status;
        _discoveryJson = json;
        var act = () => SonarrApiDiscovery.ResolveAsync(_url, _key, false);
        if (status == 200) await act.Should().ThrowAsync<JsonException>();
        else await act.Should().ThrowAsync<ArrApiException>();
        _requests.Should().HaveCount(1);
        _discoveryStatus = 200;
        _discoveryJson = null;
        (await act()).ApiVersion.Should().Be("v5");
    }

    [Theory]
    [InlineData(200, "{}")]
    [InlineData(200, "{\"version\":\"\"}")]
    [InlineData(404, "{\"version\":\"2.0.0\"}")]
    public async Task Discovery_RejectsMissingOrUnsupportedLegacyVersion(int discoveryStatus, string statusJson)
    {
        _discoveryStatus = discoveryStatus;
        _statusJson = statusJson;
        var act = () => SonarrApiDiscovery.ResolveAsync(_url, _key, false);
        await act.Should().ThrowAsync<JsonException>();
    }

    [Fact]
    public async Task Discovery_PropagatesCancellation()
    {
        using var ct = new CancellationTokenSource();
        ct.Cancel();
        var act = () => SonarrApiDiscovery.ResolveAsync(_url, _key, false, ct.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        _requests.Should().BeEmpty();
    }

    [Fact]
    public void Queue_NormalizesLegacyScalars_WithoutChoosingAnArbitraryEpisode()
    {
        var item = JsonConvert.DeserializeObject<SonarrQueueItem>("{\"episodeId\":3,\"seasonNumber\":1}")!;
        item.NormalizeEpisodeIds();
        item.EpisodeIds.Should().Equal(3);
        item.SeasonNumbers.Should().Equal(1);
        item.EpisodeId.Should().Be(3);
        item = new SonarrQueueItem();
        item.NormalizeEpisodeIds();
        item.EpisodeId.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueServices_HandleEveryEpisodeWithoutDuplicatingQueueRows(bool forceMinimum)
    {
        _queueJson = "{\"records\":[{\"id\":1,\"seriesId\":7,\"downloadId\":\"ABC\",\"episodeIds\":[1,2],\"customFormatScore\":10}]}";
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.ReSearch = true;
        arr.Search.CustomFormatUnmetSearch = false;
        arr.Search.SearchBySeries = "false";
        arr.Search.ForceMinimumCustomFormat = forceMinimum;
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Episodes.AddRange(
            new EpisodeFilesModel { ArrId = 1, ArrInstance = "Sonarr-test", ArrSeriesId = 7, SeasonNumber = 1, Monitored = true, EpisodeFileId = 8, CustomFormatScore = 5, MinCustomFormatScore = 5 },
            new EpisodeFilesModel { ArrId = 2, ArrInstance = "Sonarr-test", ArrSeriesId = 7, SeasonNumber = 1, Monitored = true, EpisodeFileId = 9, CustomFormatScore = 20, MinCustomFormatScore = 5 });
        await db.SaveChangesAsync();
        var (service, torrent) = ScoreService(cfg, db);
        (await service.IsCustomFormatUnmetAsync(torrent, "tv")).Should().BeTrue();
        (await BlocklistVerifiedAsync(cfg, db)).Should().BeTrue();
        _requests.Single(r => r.Method == "POST").Body.Should().Contain("\"episodeIds\":[1,2]");
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, cfg, db);
        await sync.SyncQueueAsync("Sonarr-test");
        await sync.SyncQueueAsync("Sonarr-test");
        var stored = await db.EpisodeQueue.SingleAsync();
        stored.QueueId.Should().Be(1);
        stored.EpisodeId.Should().BeNull();
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("v5")]
    public async Task UnknownQueueItems_RemainAvailableAndCannotRemoveAnUnverifiedTorrent(string version)
    {
        _version = version;
        _queueJson = """{"records":[{"id":1,"downloadId":"ABC","status":"completed","trackedDownloadStatus":"warning","trackedDownloadState":"importPending","statusMessages":[{"title":"Import","messages":["unmatched download"]}]}]}""";
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.ArrErrorCodesToBlocklist.Add("unmatched download");
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        (await BlocklistVerifiedAsync(cfg, db)).Should().BeFalse();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, cfg, db);
        await sync.SyncQueueAsync("Sonarr-test");
        var stored = await db.EpisodeQueue.SingleAsync();
        stored.DownloadId.Should().Be("ABC");
        stored.SeriesId.Should().BeNull();
        _requests.Should().NotContain(r => r.Method == "DELETE");
        _deletion.Should().BeNull();
    }

    [Theory]
    [InlineData("false", 2, 7, "EpisodeSearch")]
    [InlineData("true", 2, 7, "SeriesSearch")]
    [InlineData("smart", 2, 7, "EpisodeSearch")]
    [InlineData("smart", 1, 7, "EpisodeSearch")]
    [InlineData("false", 0, 7, null)]
    [InlineData("true", 0, 7, "SeriesSearch")]
    [InlineData("true", 2, null, null)]
    [InlineData("smart", 2, null, null)]
    [InlineData("smart", 0, null, null)]
    [InlineData("TRUE", 2, 7, "SeriesSearch")]
    public async Task BlocklistReSearch_RespectsSearchMode(string mode, int episodeCount, int? seriesId, string? command)
    {
        var episodeIds = Enumerable.Range(1, episodeCount).ToList();
        _queueJson = JsonConvert.SerializeObject(new { records = new[] { new { id = 1, downloadId = "ABC", seriesId, episodeIds } } });
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = true };
        arr.Search.SearchBySeries = mode;
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        (await BlocklistVerifiedAsync(cfg, db)).Should().Be(command != null);
        _automaticSearches.Should().Be(0);
        var searches = _requests.Where(r => r.Method == "POST").ToList();
        if (command == null)
        {
            searches.Should().BeEmpty();
            return;
        }
        var body = JObject.Parse(searches.Single().Body);
        body.Value<string>("name").Should().Be(command);
        if (command == "EpisodeSearch") body["episodeIds"]!.ToObject<List<int>>()!.Should().Equal(episodeIds);
        else body.Value<int?>("seriesId").Should().Be(seriesId);
    }


    [Fact]
    public async Task Blocklist_FailedRetryPersistenceNeverDeletesSonarrQueueRows()
    {
        _queueJson = """
            {"records":[{"id":11,"downloadId":"ABC","seriesId":7,"episodeIds":[1]},
            {"id":12,"downloadId":"ABC","seriesId":7,"episodeIds":[2]}]}
            """;
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        // Reads still work, but saving the durable retry row must fail.
        await db.Database.ExecuteSqlRawAsync("PRAGMA query_only=ON;");

        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Sonarr-test"] = new ArrInstanceConfig
        { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = true };
        (await BlocklistVerifiedAsync(cfg, db)).Should().BeFalse();
        _requests.Should().NotContain(r => r.Method == "DELETE" || r.Method == "POST");
        (await db.SonarrSearchRetries.AsNoTracking().ToListAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocklist_AllMatchingSonarrRowsAreStagedBeforeAnyRemoval(bool failDelete)
    {
        _queueJson = """
            {"records":[{"id":11,"downloadId":"ABC","seriesId":7,"episodeIds":[1,2]},
            {"id":12,"downloadId":"abc","seriesId":7,"episodeIds":[2,3]},
            {"id":13,"downloadId":"ABC","seriesId":7,"episodeIds":[4]},
            {"id":14,"downloadId":"OTHER","seriesId":7,"episodeIds":[99]}]}
            """;
        _commandsJson = """[{"id":91,"name":"EpisodeSearch","status":"started"}]""";
        _failWrites = failDelete;

        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = true };
        arr.Search.SearchBySeries = "episode";
        arr.Search.SearchLimit = 1;
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        (await BlocklistVerifiedAsync(cfg, db)).Should().BeFalse();
        if (failDelete)
            (await db.SonarrSearchRetries.CountAsync()).Should().Be(0);
        else
        {
            var retry = await db.SonarrSearchRetries.SingleAsync();
            retry.BlocklistPending.Should().BeFalse();
            var candidates = System.Text.Json.JsonSerializer.Deserialize<List<SearchCandidate>>(retry.CandidatesJson)!;
            candidates.Select(c => c.ArrId).Should().BeEquivalentTo(new[] { 1, 2, 3, 4 });
        }
        _requests.Where(r => r.Method == "DELETE").Select(r => r.Path.Split('?')[0])
            .Should().Equal("/sonarr/api/v5/queue/11");
        _requests.Should().NotContain(r => r.Method == "POST");
    }

    [Fact]
    public async Task Blocklist_AcknowledgedDownloadWaitsForFreshEmptyQueueWithoutSecondDelete()
    {
        _queueJson = """
            {"records":[{"id":11,"downloadId":"ABC","seriesId":7,"episodeIds":[1]},
            {"id":12,"downloadId":"abc","seriesId":7,"episodeIds":[2]},
            {"id":13,"downloadId":"OTHER","seriesId":7,"episodeIds":[99]}]}
            """;
        _keepQueueAfterDelete = true;
        _commandResponseJson = """{"id":42}""";
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Sonarr-test"] = new ArrInstanceConfig
        { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = true };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();

        (await BlocklistVerifiedAsync(cfg, db, async () =>
        {
            _requests.Where(r => r.Method is "DELETE" or "POST").Select(r => r.Path.Split('?')[0])
                .Should().Equal("/sonarr/api/v5/queue/11");
            (await db.SonarrSearchRetries.AnyAsync()).Should().BeFalse();
            var receipt = JObject.Parse((await db.MaintenanceState.AsNoTracking()
                .SingleAsync(row => row.Key.EndsWith("|stalled-queue"))).Data);
            receipt["ConfirmedRows"]!.Values<int>().Should().Equal(11, 12);
            receipt.Value<int?>("InFlightRow").Should().BeNull();
            _queueJson = """{"records":[{"id":13,"downloadId":"OTHER","seriesId":7,"episodeIds":[99],"outputPath":"/downloads/fixture"}]}""";
        })).Should().BeTrue();

        var mutations = _requests.Where(r => r.Method is "DELETE" or "POST").ToArray();
        mutations.Select(r => r.Path.Split('?')[0]).Should().Equal(
            "/sonarr/api/v5/queue/11", "/sonarr/api/v5/command");
        mutations.Take(1).Should().OnlyContain(r => r.Method == "DELETE"
            && r.Path.Contains("removeFromClient=false") && r.Path.Contains("blocklist=true")
            && r.Path.Contains("skipRedownload=true"));
        JObject.Parse(mutations[^1].Body)["episodeIds"]!.Values<int>().Should().Equal(1, 2);
        (await db.SonarrSearchRetries.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocklist_NoReSearchAttemptsOneDownloadWithoutStartingSearch(bool failDelete)
    {
        _queueJson = """
            {"records":[{"id":11,"downloadId":"ABC","seriesId":7,"episodeIds":[1]},
            {"id":12,"downloadId":"abc","seriesId":7,"episodeIds":[2]},
            {"id":13,"downloadId":"OTHER","seriesId":7,"episodeIds":[3]}]}
            """;
        _failWrites = failDelete;
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Sonarr-test"] = new ArrInstanceConfig
        { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = false };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        (await BlocklistVerifiedAsync(cfg, db)).Should().Be(!failDelete);
        _requests.Where(r => r.Method == "DELETE").Select(r => r.Path.Split('?')[0])
            .Should().Equal("/sonarr/api/v5/queue/11");
        _requests.Should().NotContain(r => r.Method == "POST");
        (await db.SonarrSearchRetries.ToListAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("episode")]
    [InlineData("series")]
    public async Task Blocklist_UnidentifiableMultipleSeriesNeverDeletesOrStagesPartialRecovery(string mode)
    {
        _queueJson = """
            {"records":[{"id":11,"downloadId":"ABC","seriesId":7,"episodeIds":[1]},
            {"id":12,"downloadId":"ABC","seriesId":8},
            {"id":13,"downloadId":"ABC","seriesId":9}]}
            """;
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = true };
        arr.Search.SearchBySeries = mode;
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        (await BlocklistVerifiedAsync(cfg, db)).Should().BeFalse();
        (await db.SonarrSearchRetries.ToListAsync()).Should().BeEmpty();
        _requests.Should().NotContain(r => r.Method == "DELETE" || r.Method == "POST");
    }

    [Theory]
    [InlineData("episode")]
    [InlineData("series")]
    public async Task CustomFormatUnmet_ConsidersEveryQueueRowForSameDownload(string mode)
    {
        _queueJson = """
            {"records":[{"id":11,"downloadId":"ABC","seriesId":7,"episodeIds":[1],"customFormatScore":50},
            {"id":12,"downloadId":"ABC","seriesId":7,"episodeIds":[2],"customFormatScore":0},
            {"id":13,"downloadId":"OTHER","seriesId":7,"episodeIds":[3],"customFormatScore":0}]}
            """;
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.Search.SearchBySeries = mode;
        arr.Search.CustomFormatUnmetSearch = true;
        arr.Search.ForceMinimumCustomFormat = mode == "series";
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Series.Add(new SeriesFilesModel { ArrId = 7, ArrInstance = "Sonarr-test", MinCustomFormatScore = 10 });
        db.Episodes.AddRange(Enumerable.Range(1, 2).Select(id => new EpisodeFilesModel
        {
            ArrId = id,
            ArrInstance = "Sonarr-test",
            ArrSeriesId = 7,
            EpisodeFileId = id,
            CustomFormatScore = 20
        }));
        await db.SaveChangesAsync();
        var (service, torrent) = ScoreService(cfg, db);
        (await service.IsCustomFormatUnmetAsync(torrent, "tv")).Should().BeTrue();
    }

    [Fact]
    public async Task LegacySonarrQueueWithoutCustomFormatScoreIsUnavailable()
    {
        _version = "v3";
        _statusJson = """{"version":"3.0.10.1567"}""";
        _queueJson = """{"records":[{"id":11,"downloadId":"ABC","seriesId":7,"episodeId":1}]}""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Sonarr-test"] = new() { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Episodes.Add(new() { ArrId = 1, ArrInstance = "Sonarr-test", ArrSeriesId = 7, HasFile = false });
        await db.SaveChangesAsync();
        var (service, torrent) = ScoreService(config, db);
        (await service.AssessTorrentCustomFormatAsync(torrent, "tv", false, default)).Should().Be(ArrImportService.FormatAssessment.Unavailable);
    }

    [Fact]
    public async Task CustomFormatUnmet_UnresolvedEpisodeTargetsCannotAuthorizeRemoval()
    {
        _queueJson = """{"records":[{"id":11,"downloadId":"ABC","seriesId":7,"customFormatScore":0}]}""";
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.Search.ForceMinimumCustomFormat = true;
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Series.Add(new SeriesFilesModel { ArrId = 7, ArrInstance = "Sonarr-test", MinCustomFormatScore = 10 });
        await db.SaveChangesAsync();
        var (service, torrent) = ScoreService(cfg, db);

        (await service.IsCustomFormatUnmetAsync(torrent, "tv")).Should().BeFalse();
        (await service.ConfirmCustomFormatUnmetAsync(torrent, "tv", CancellationToken.None)).Should().BeFalse();
    }

    [Theory]
    [InlineData("v3", false, false)]
    [InlineData("v3", false, true)]
    [InlineData("v5", false, false)]
    [InlineData("v5", false, true)]
    [InlineData("v5", true, false)]
    [InlineData("v5", true, true)]
    public async Task Blocklist_ReSearchIsTheOnlyTriggerForReplacementSearch(string version, bool enums, bool reSearch)
    {
        _version = version;
        _enumDeleteContract = enums;
        _queueJson = """{"records":[{"id":1,"downloadId":"ABC","seriesId":7,"episodeIds":[1,2]}]}""";
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = reSearch };
        arr.Search.SearchBySeries = "false";
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        (await BlocklistVerifiedAsync(cfg, db)).Should().BeTrue();
        _deletion.Should().Be((false, true));
        _automaticSearches.Should().Be(0);
        var commands = _requests.Where(r => r.Method == "POST").ToList();
        commands.Count.Should().Be(reSearch ? 1 : 0);
        if (reSearch)
        {
            var body = JObject.Parse(commands.Single().Body);
            body.Value<string>("name").Should().Be("EpisodeSearch");
            body["episodeIds"]!.ToObject<List<int>>()!.Should().Equal(1, 2);
        }
    }

    [Theory]
    [InlineData("v3", false)]
    [InlineData("v3", true)]
    [InlineData("v5", false)]
    [InlineData("v5", true)]
    public async Task BlocklistSmart_UsesInventoryMajorityAndMarksCoveredNeeds(string version, bool seasonOnly)
    {
        _version = version;
        _queueJson = """{"records":[{"id":1,"downloadId":"ABC","seriesId":7,"episodeIds":[1,2,2]}]}""";
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = true };
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Series.Add(new SeriesFilesModel { ArrId = 7, ArrInstance = "Sonarr-test", Monitored = true });
        for (var id = 1; id <= (seasonOnly ? 8 : 3); id++)
            db.Episodes.Add(new EpisodeFilesModel
            {
                ArrId = id,
                ArrInstance = "Sonarr-test",
                ArrSeriesId = 7,
                SeasonNumber = id <= 3 ? 1 : 2,
                Monitored = true,
                HasFile = true,
                QualityMet = true,
                CustomFormatMet = true,
                AirDateUtc = DateTime.UtcNow.AddYears(-id)
            });
        await db.SaveChangesAsync();
        (await BlocklistVerifiedAsync(cfg, db)).Should().BeTrue();
        var command = _requests.Single(r => r.Method == "POST");
        command.Path.Should().Be($"/sonarr/api/{version}/command");
        var body = JObject.Parse(command.Body);
        body.Value<string>("name").Should().Be(seasonOnly ? "SeasonSearch" : "SeriesSearch");
        body.Value<int>("seriesId").Should().Be(7);
        if (seasonOnly) body.Value<int>("seasonNumber").Should().Be(1);
        (await db.Episodes.Where(e => e.Searched).Select(e => e.ArrId).ToListAsync()).Should().BeEquivalentTo(new[] { 1, 2 });
        _automaticSearches.Should().Be(0);
    }

    [Theory]
    [InlineData(502, true, null)]
    [InlineData(400, false, null)]
    [InlineData(200, true, "{}")]
    [InlineData(200, true, "{\"id\":\"23\"}")]
    [InlineData(200, true, "{\"id\":23,\"id\":24}")]
    public async Task Search_HoldSurvivesFreshExecutorWithoutBlockingDisjointCandidate(int status, bool held, string? malformed)
    {
        const string instance = "Sonarr-test";
        _version = "v3";
        _failSearchWrites = malformed == null;
        _searchWriteError = status;
        _commandResponseJson = malformed ?? """{"id":42}""";
        using var scratch = new SearchHoldFixture();
        var config = new TorrentarrConfig();
        config.Settings.SearchLoopDelay = 1;
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.Search.SearchBySeries = "episode";
        config.ArrInstances[instance] = arr;
        SearchCandidate Candidate(int id) => new() { ArrId = id, Type = "Episode", Title = $"Fixture {id}", SeriesId = 7, SeasonNumber = 1, Reason = "Missing" };
        SearchExecutor Executor(TorrentarrDbContext db)
        {

            return new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
                new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        }
        await using (var original = scratch.Open())
        {
            await original.Database.EnsureCreatedAsync();
            original.Episodes.AddRange(new EpisodeFilesModel { ArrInstance = instance, ArrId = 1, ArrSeriesId = 7, SeriesTitle = "Fixture" },
                new EpisodeFilesModel { ArrInstance = instance, ArrId = 2, ArrSeriesId = 7, SeriesTitle = "Fixture" });
            await original.SaveChangesAsync();
            var failed = await Executor(original).ExecuteSearchesAsync(instance, [Candidate(1)]);
            failed.SearchesTriggered.Should().Be(0);
            failed.SearchedIds.Should().BeEmpty();
            (await SonarrSearchHolds.ListAsync(original)).Should().HaveCount(held ? 1 : 0);
        }

        _failSearchWrites = false;
        _commandResponseJson = """{"id":42}""";
        await using var reopened = scratch.Open();
        var result = await Executor(reopened).ExecuteSearchesAsync(instance, [Candidate(1), Candidate(2)]);
        result.SearchedIds.Should().Equal(held ? new[] { 2 } : new[] { 1, 2 });
        result.Errors.Should().BeEmpty();
        result.LoopCompleted.Should().BeTrue("the proactive year cursor must not be pinned by an already held scope");
        var posted = _requests.Where(r => r.Method == "POST").Select(r => (int)JObject.Parse(r.Body)["episodeIds"]![0]!).ToArray();
        posted.Should().Equal(held ? new[] { 1, 2 } : new[] { 1, 1, 2 });
        if (held)
        {
            var hold = (await SonarrSearchHolds.ListAsync(reopened)).Should().ContainSingle().Subject;
            (await SonarrSearchHolds.ReleaseOfflineAsync(reopened, Guid.NewGuid())).Should().BeFalse();
            (await SonarrSearchHolds.ReleaseOfflineAsync(reopened, hold.Id)).Should().BeTrue();
            _requests.Count(r => r.Method == "POST").Should().Be(2);
            (await Executor(reopened).ExecuteSearchesAsync(instance, [Candidate(1)])).SearchedIds.Should().Equal(1);
        }
        (await SonarrSearchHolds.ListAsync(reopened)).Should().BeEmpty();
    }

    [Fact]
    public async Task Search_DiscoveryFailureBeforeDispatchDoesNotLeaveDurableHold()
    {
        _discoveryStatus = 503;
        using var scratch = new SearchHoldFixture();
        await using var db = scratch.Open();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        const string instance = "Sonarr-test";
        config.ArrInstances[instance] = new() { Type = "sonarr", URI = _url, APIKey = _key };
        config.ArrInstances[instance].Search.SearchBySeries = "episode";

        var executor = new NoCapacityProbe(config, db);

        var result = await executor.ExecuteSearchesAsync(instance, [new SearchCandidate { ArrId = 1, Type = "Episode" }]);
        result.SearchesTriggered.Should().Be(0);
        result.Errors.Should().ContainSingle();
        _requests.Should().NotContain(r => r.Method == "POST");
        (await SonarrSearchHolds.ListAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task Search_AcceptedReplacementCannotReplayUntilDurableQueueProgress()
    {
        const string instance = "Sonarr-test";
        _version = "v3";
        _commandResponseJson = """{"id":42}""";
        using var scratch = new SearchHoldFixture();
        var config = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv" };
        arr.Search.SearchBySeries = "episode";
        config.ArrInstances[instance] = arr;
        SearchExecutor Executor(TorrentarrDbContext db)
        {

            return new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
                new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        }
        var saveFailure = new FailedRetryProgressSave();
        await using (var original = scratch.Open(saveFailure))
        {
            await original.Database.EnsureCreatedAsync();
            original.SonarrSearchRetries.Add(new()
            {
                ArrInstance = instance,
                DownloadId = "ABC",
                Server = ArrActivityTracking.ServerKey(arr),
                OwnerCategory = arr.Category,
                CandidatesJson = """[{"ArrId":1,"SeriesId":7,"Reason":"Retry","Type":"Episode"}]"""
            });
            await original.SaveChangesAsync();

            // The replacement references authoritative Sonarr metadata but no local episode row.
            (await original.Episodes.CountAsync()).Should().Be(0);
            await SonarrRetryQueue.ExecuteAsync(original, Executor(original), instance, NullLogger.Instance, default, arr);
            saveFailure.Failed.Should().BeTrue();
            _requests.Should().ContainSingle(r => r.Method == "POST");
            (await SonarrSearchHolds.ListAsync(original)).Should().ContainSingle();
        }

        await using var reopened = scratch.Open();
        await SonarrRetryQueue.ExecuteAsync(reopened, Executor(reopened), instance, NullLogger.Instance, default, arr);
        _requests.Should().ContainSingle(r => r.Method == "POST");
        (await reopened.SonarrSearchRetries.CountAsync()).Should().Be(1);
        var hold = (await SonarrSearchHolds.ListAsync(reopened)).Should().ContainSingle().Subject;
        (await SonarrSearchHolds.ReleaseOfflineAsync(reopened, hold.Id)).Should().BeTrue();
        await SonarrRetryQueue.ExecuteAsync(reopened, Executor(reopened), instance, NullLogger.Instance, default, arr);
        _requests.Count(r => r.Method == "POST").Should().Be(2);
        (await SonarrSearchHolds.ListAsync(reopened)).Should().BeEmpty();
        (await reopened.SonarrSearchRetries.CountAsync()).Should().Be(0);
    }

    private sealed class FailedRetryProgressSave : SaveChangesInterceptor
    {
        public bool Failed { get; private set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Failed && eventData.Context!.ChangeTracker.Entries<SonarrSearchRetry>().Any(e => e.State == EntityState.Deleted))
            {
                Failed = true;
                throw new IOException("Fixture failure before replacement queue progress was saved.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class NoCapacityProbe(TorrentarrConfig config, TorrentarrDbContext db)
        : SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db))
    {
        public override Task<int> GetActiveCommandCountAsync(string instanceName, CancellationToken cancellationToken = default)
            => Task.FromResult(0);
    }

    private sealed class SearchHoldFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sonarr-search-hold-");
        public TorrentarrDbContext Open(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root.FullName, "state.db")};Pooling=False").AddInterceptors(interceptors).Options);
        public void Dispose() => _root.Delete(true);
    }

    [Fact]
    public async Task Search_RedirectDoesNotReplayPostOrExposeDestination()
    {
        _failSearchWrites = true;
        _searchWriteError = 307;

        var outcome = await FluentActions.Awaiting(() => new SonarrClient(_url, _key).SearchEpisodeAsync([1]))
            .Should().ThrowAsync<SonarrSearchSubmissionUnknownException>();

        outcome.Which.Diagnosis.HttpStatus.Should().Be(307);
        outcome.Which.Remediation.Should().Contain("final Sonarr URL").And.NotContain("redirect-target");
        _requests.Should().ContainSingle(r => r.Method == "POST").And.NotContain(r => r.Path.EndsWith("redirect-target"));
    }

    [Theory]
    [InlineData("v3", "episode", 502)]
    [InlineData("v3", "series", 408)]
    [InlineData("v5", "season", 429)]
    [InlineData("v5", "episode", 503)]
    public async Task Search_AmbiguousResponseIsNotReplayedOrTreatedAsRejection(string version, string scope, int status)
    {
        _version = version;
        _failSearchWrites = true;
        _searchWriteError = status;
        var client = new SonarrClient(_url, _key);
        Func<Task<bool>> search = scope switch
        {
            "episode" => () => client.SearchEpisodeAsync([1, 2]),
            "series" => () => client.SearchSeriesAsync(7),
            _ => () => client.SearchSeasonAsync(7, 2)
        };

        var outcome = await FluentActions.Awaiting(() => search()).Should()
            .ThrowAsync<SonarrSearchSubmissionUnknownException>();

        outcome.Which.Diagnosis.HttpStatus.Should().Be(status);
        _requests.Should().ContainSingle(r => r.Method == "POST");
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("v5")]
    public async Task SeasonSearch_FailedSubmissionIsNotReplayed(string version)
    {
        _version = version;
        _failSearchWrites = true;
        (await new SonarrClient(_url, _key).SearchSeasonAsync(7, 2)).Should().BeFalse();
        _requests.Count(r => r.Method == "POST").Should().Be(1);
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("v5")]
    public async Task BroadSearch_SwitchesMissingProfileAcrossYearsBeforeSubmitting(string version)
    {
        _version = version;
        _profilesJson = """[{"id":1,"name":"Main"},{"id":2,"name":"Temp"}]""";
        var cfg = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key };
        arr.Search.UseTempForMissing = true;
        arr.Search.QualityProfileMappings["Main"] = "Temp";
        arr.Search.QualityUnmetSearch = true;
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var series = new SeriesFilesModel { ArrId = 1, TvdbId = 1, ArrInstance = "Sonarr-test", Monitored = true, QualityProfileId = 1 };
        db.Series.Add(series);
        for (var id = 1; id <= 3; id++)
            db.Episodes.Add(new EpisodeFilesModel
            {
                ArrId = id,
                ArrInstance = "Sonarr-test",
                ArrSeriesId = 1,
                SeasonNumber = 1,
                Monitored = true,
                HasFile = id != 1,
                QualityMet = id != 2,
                CustomFormatMet = true,
                AirDateUtc = DateTime.UtcNow.AddYears(-id)
            });
        await db.SaveChangesAsync();

        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, cfg, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        var result = await executor.ExecuteSearchesAsync("Sonarr-test",
            [new Torrentarr.Core.Services.SearchCandidate { ArrId = 2, SeriesId = 1, SeasonNumber = 1, Type = "Episode", Reason = "Quality" }]);
        result.SearchesTriggered.Should().Be(1);
        result.SearchedIds.Should().BeEquivalentTo(new[] { 1, 2 });
        series.OriginalProfileId.Should().Be(1);
        series.CurrentProfileId.Should().Be(2);
        var writes = _requests.Where(r => r.Method is "PUT" or "POST").ToList();
        writes.Should().HaveCount(2);
        writes[0].Method.Should().Be("PUT");
        JObject.Parse(writes[0].Body).Value<int>("qualityProfileId").Should().Be(2);
        JObject.Parse(writes[1].Body).Value<string>("name").Should().Be("SeriesSearch");
    }

    [Theory]
    [InlineData("v3", "smart", false)]
    [InlineData("v3", "series", false)]
    [InlineData("v5", "smart", false)]
    [InlineData("v5", "series", false)]
    [InlineData("v3", "series", true)]
    [InlineData("v5", "series", true)]
    public async Task BlocklistSeriesSearch_CannotImplicitlySearchSpecials(string version, string mode, bool unknownSpecialsMonitoring)
    {
        _version = version;
        _specialsSeasonMonitored = true;
        _omitSpecialsSeasonMonitoring = unknownSpecialsMonitoring;
        _queueJson = """{"records":[{"id":1,"downloadId":"ABC","seriesId":7,"episodeIds":[1,2]}]}""";
        var cfg = new TorrentarrConfig();
        cfg.Settings.SearchLoopDelay = 1;
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = _url, APIKey = _key, Category = "tv", ReSearch = true };
        arr.Search.SearchBySeries = mode;
        cfg.ArrInstances["Sonarr-test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Series.Add(new SeriesFilesModel { ArrId = 7, ArrInstance = "Sonarr-test", Monitored = true });
        for (var id = 1; id <= 4; id++)
            db.Episodes.Add(new EpisodeFilesModel
            {
                ArrId = id,
                ArrInstance = "Sonarr-test",
                ArrSeriesId = 7,
                SeasonNumber = id == 4 ? 0 : 1,
                Monitored = id != 4,
                AirDateUtc = DateTime.UtcNow.AddYears(-1)
            });
        await db.SaveChangesAsync();
        (await BlocklistVerifiedAsync(cfg, db)).Should().BeTrue();
        var commands = _requests.Where(r => r.Method == "POST").Select(r => JObject.Parse(r.Body)).ToList();
        if (unknownSpecialsMonitoring)
        {
            commands.Should().NotBeEmpty().And.OnlyContain(c => c.Value<string>("name") == "EpisodeSearch");
            commands.SelectMany(c => c["episodeIds"]!.Values<int>()).Should().NotContain(4);
        }
        else
        {
            commands.Should().ContainSingle();
            commands.Should().OnlyContain(c => c.Value<string>("name") == "SeasonSearch" && c.Value<int>("seasonNumber") != 0);
        }
        (await db.Episodes.SingleAsync(e => e.ArrId == 4)).Searched.Should().BeFalse();
        _requests.Count(r => r.Path.EndsWith("/series")).Should().Be(1);
    }

    private async Task ListenAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) { break; }
            using var reader = new StreamReader(ctx.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            var path = ctx.Request.Url!.PathAndQuery;
            _requests.Enqueue((path, ctx.Request.HttpMethod, body));
            var relative = path[(path.LastIndexOf("/api", StringComparison.Ordinal) + 4)..];
            var json = relative == "" ? _discoveryJson ?? $"{{\"current\":\"{_version}\"}}"
                : relative.EndsWith("/system/status") ? _statusJson ?? $"{{\"version\":\"{(_version == "v3" ? 4 : 5)}.0.0\"}}"
                : relative.Contains("/queue?") ? _queueJson ?? "{\"records\":[{\"id\":1,\"episodeIds\":[1,2],\"seasonNumbers\":[1],\"sizeLeft\":100}]}"
                : relative.Contains("/history/since?") ? _historyJson
                : relative.EndsWith("/command") && ctx.Request.HttpMethod == "POST" ? _commandResponseJson ?? """{"id":42}"""
                : relative.Contains("/wanted/") ? "{\"records\":[]}"
                : relative.Contains("/episode?") && ctx.Request.QueryString["seriesId"] == "7" ? "[{\"id\":1,\"seriesId\":7,\"seasonNumber\":1,\"monitored\":true,\"hasFile\":false,\"airDateUtc\":\"2020-01-01T00:00:00Z\"},{\"id\":2,\"seriesId\":7,\"seasonNumber\":1,\"monitored\":true,\"hasFile\":false,\"airDateUtc\":\"2020-01-01T00:00:00Z\"}]"
                : relative.Contains("/episode?") ? "[{\"id\":1,\"seriesId\":1,\"monitored\":true,\"seasonNumber\":1,\"hasFile\":true,\"episodeFileId\":8,\"episodeFile\":{\"id\":8}}]"
                : relative.EndsWith("/series/1") || relative.EndsWith("/series/7") ? JsonConvert.SerializeObject(new
                {
                    id = relative.EndsWith("/series/1") ? 1 : 7,
                    tvdbId = relative.EndsWith("/series/1") ? 1 : 7,
                    qualityProfileId = _seriesProfile,
                    tags = new[] { 7 },
                    seasons = new[] { new { seasonNumber = 0, monitored = _specialsSeasonMonitored }, new { seasonNumber = 1, monitored = true }, new { seasonNumber = 2, monitored = true } }
                })
                : relative.EndsWith("/qualityprofile") && _profilesJson != null ? _profilesJson
                : relative.EndsWith("/series") ? JsonConvert.SerializeObject(new[] { 1, 7 }.Select(id => new
                {
                    id,
                    monitored = true,
                    tvdbId = id,
                    qualityProfileId = 1,
                    seasons = new[] { new { seasonNumber = 0, monitored = _specialsSeasonMonitored }, new { seasonNumber = 1, monitored = true }, new { seasonNumber = 2, monitored = true } }
                }))
                : relative.EndsWith("/command") && ctx.Request.HttpMethod == "GET"
                    ? _commandInventory != null ? _commandInventory(
                        _requests.Count(r => r.Method == "GET" && r.Path.EndsWith("/command", StringComparison.Ordinal)),
                        _requests.Count(r => r.Method == "POST"))
                    : _invalidInventoryAfterTwoSearches && _requests.Count(r => r.Method == "POST") >= 2 ? "{}"
                    : _limitAfterFirstSearch && _requests.Any(r => r.Method == "POST")
                        ? """[{"id":92,"name":"SeasonSearch","status":"started"}]""" : _commandsJson
                : relative.Contains("/episodefile?") || relative.EndsWith("/qualityprofile") || _scoreFixture && relative.EndsWith("/remotepathmapping") ? "[]" : "{}";
            if (_omitSpecialsSeasonMonitoring && relative.EndsWith("/series", StringComparison.Ordinal))
            {
                var series = JArray.Parse(json);
                foreach (var item in series) ((JObject)item["seasons"]![0]!).Remove("monitored");
                json = series.ToString(Formatting.None);
            }
            if (relative.Contains("/queue?") && ctx.Request.QueryString["includeUnknownSeriesItems"] == "false")
            {
                var queue = JObject.Parse(json);
                queue["records"] = new JArray(((JArray)queue["records"]!).Where(r => r["seriesId"]?.Type == JTokenType.Integer));
                json = queue.ToString(Formatting.None);
            }
            if (relative.Contains("/queue?") && _queuePage != null)
                json = _queuePage(int.Parse(ctx.Request.QueryString["page"] ?? "1"));
            else if (relative.Contains("/queue?"))
            {
                var queue = JObject.Parse(json);
                queue["page"] = int.Parse(ctx.Request.QueryString["page"] ?? "1");
                queue["pageSize"] = int.Parse(ctx.Request.QueryString["pageSize"] ?? "1000");
                queue["totalRecords"] = ((JArray)queue["records"]!).Count;
                json = queue.ToString(Formatting.None);
            }
            var expanded = ctx.Request.QueryString["includeEpisodeFile"] == "true" || ctx.Request.QueryString["includeSubresources"] == "episodeFile";
            if (_episodeMetadataFixture && _episodeMetadataUnavailable && _incompleteSupplementalFile
                && relative.Contains("/episodefile?") && int.TryParse(ctx.Request.QueryString["seriesId"], out var fileSeries))
            {
                json = new JArray(new JObject
                {
                    ["id"] = fileSeries * 100 + 10,
                    ["seriesId"] = fileSeries,
                    ["quality"] = new JObject { ["quality"] = new JObject { ["id"] = 1 } },
                    ["customFormats"] = new JArray()
                    // No cutoff or score: file identity alone is not upgrade evidence.
                }).ToString(Formatting.None);
            }
            if (_episodeMetadataFixture && relative.Contains("/episode?") && int.TryParse(ctx.Request.QueryString["seriesId"], out var sid))
            {
                var file = new JObject
                {
                    ["id"] = sid * 100 + 10,
                    ["seriesId"] = sid,
                    ["quality"] = new JObject { ["quality"] = new JObject { ["id"] = 1 } },
                    ["customFormatScore"] = 20,
                    ["customFormats"] = new JArray(),
                    ["qualityCutoffNotMet"] = false
                };
                var installed = new JObject { ["id"] = sid * 100 + 1, ["seriesId"] = sid, ["seasonNumber"] = 1, ["episodeNumber"] = 1, ["monitored"] = true, ["hasFile"] = true, ["episodeFileId"] = sid * 100 + 10, ["airDateUtc"] = "2020-01-01T00:00:00Z" };
                if (expanded && !_episodeMetadataUnavailable) installed["episodeFile"] = file;
                var missing = new JObject { ["id"] = sid * 100 + 2, ["seriesId"] = sid, ["seasonNumber"] = 1, ["episodeNumber"] = 2, ["monitored"] = true, ["hasFile"] = false, ["airDateUtc"] = "2020-01-01T00:00:00Z" };
                if (!expanded)
                {
                    if (_invalidBasicFileEvidence == "missing") missing.Remove("hasFile");
                    if (_invalidBasicFileEvidence == "contradictory") missing["episodeFileId"] = sid * 100 + 10;
                    if (_invalidBasicFileEvidence == "negative") missing["episodeFileId"] = -1;
                }
                json = new JArray(installed, missing).ToString(Formatting.None);
            }
            ctx.Response.StatusCode = relative switch
            {
                _ when _episodeMetadataFixture && _episodeMetadataUnavailable && (relative.Contains("/episode?") && expanded || relative.Contains("/episodefile?") && !_incompleteSupplementalFile) => 500,
                "" => _discoveryStatus,
                _ when relative.EndsWith("/system/status") => _statusCode,
                _ when _failWrites && ctx.Request.HttpMethod == "DELETE" => 400,
                _ when _failSearchWrites && ctx.Request.HttpMethod == "POST" => _searchWriteError,
                _ => 200
            };
            if (ctx.Response.StatusCode == 307)
                ctx.Response.RedirectLocation = _url + "/redirect-target";
            if (ctx.Request.HttpMethod == "DELETE" && ctx.Response.StatusCode == 200)
            {
                var query = ctx.Request.QueryString;
                if (_enumDeleteContract)
                {
                    if (query["removalMethod"] == null || query["blocklistMethod"] == null)
                        ctx.Response.StatusCode = 400;
                    else
                    {
                        _deletion = (query["removalMethod"] == "removeFromClient", query["blocklistMethod"] != "doNotBlocklist");
                        if (query["blocklistMethod"] == "blocklistAndSearch") _automaticSearches++;
                    }
                }
                else
                {
                    _deletion = (query["removeFromClient"] != "false", query["blocklist"] == "true");
                    if (query["blocklist"] == "true" && query["skipRedownload"] != "true") _automaticSearches++;
                }
            }
            if (_consumeVerifiedRows && !_keepQueueAfterDelete && ctx.Request.HttpMethod == "DELETE" && ctx.Response.StatusCode == 200
                && int.TryParse(ctx.Request.Url!.AbsolutePath.Split('/')[^1], out var removedRow))
            {
                var queue = JObject.Parse(_queueJson!);
                var rows = (JArray)queue["records"]!;
                var downloadId = rows.Single(row => row.Value<int>("id") == removedRow).Value<string>("downloadId");
                queue["records"] = new JArray(rows.Where(row =>
                    !string.Equals(row.Value<string>("downloadId"), downloadId, StringComparison.OrdinalIgnoreCase)));
                _queueJson = queue.ToString(Formatting.None);
            }
            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    }

    public void Dispose()
    {
        _listener.Close();
        _loop.Wait(TimeSpan.FromSeconds(2));
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FailDiscoveryRead() : DelegatingHandler(new HttpClientHandler())
    {
        private bool _failed;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_failed) return base.SendAsync(request, cancellationToken);
            _failed = true;
            throw new HttpRequestException(HttpRequestError.NameResolutionError, "Transient DNS failure",
                new SocketException((int)SocketError.TryAgain));
        }
    }
}

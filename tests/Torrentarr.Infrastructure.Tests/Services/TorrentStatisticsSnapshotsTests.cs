using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using System.Text.Json;
using FluentAssertions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class TorrentStatisticsSnapshotsTests : IDisposable
{
    private readonly StatisticsSnapshotFixture _fixture = new();
    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task OnlySimultaneousNativeReadsAreSharedAndLaterRequestsAlwaysRefresh()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture" };
        var client = new Mock<ITorrentClient>();
        var pending = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .Returns(pending.Task).ReturnsAsync([new TorrentInfo { Hash = "fresh", SeedingTime = 5000 }]);
        var snapshots = _fixture.Snapshots;
        var first = snapshots.GetAsync("one", config, client.Object, default);
        var second = snapshots.GetAsync("one", config, client.Object, default);
        pending.SetResult([new TorrentInfo { Hash = "previous", SeedingTime = 100 }]);
        (await first).Torrents.Single().SeedingTime.Should().Be(100);
        (await second).Torrents.Single().SeedingTime.Should().Be(100);
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Once);
        var fresh = await snapshots.GetAsync("one", config, client.Object, default);
        fresh.Torrents.Single().Hash.Should().Be("fresh");
        fresh.Torrents.Single().SeedingTime.Should().Be(5000);
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
        snapshots.Unavailable("one", config).Torrents.Should().BeEmpty();
    }

    [Fact]
    public async Task FailureAndDisconnectedClientNeverReturnStoredNativeStatistics()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        var client = new Mock<ITorrentClient>();
        client.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "original", Category = "movies" }]).ThrowsAsync(new IOException("offline"));
        var snapshots = _fixture.Snapshots;
        (await snapshots.GetAsync("one", config, client.Object, default)).Torrents.Should().ContainSingle();
        var failed = await snapshots.GetAsync("one", config, client.Object, default);
        failed.ObservedAt.Should().BeNull();
        failed.Error.Should().NotBeNull();
        failed.Torrents.Should().BeEmpty();
        var registry = new Mock<ITorrentClientRegistry>();
        var observations = new Dictionary<string, TorrentStatisticsSnapshots.Observation>();
        (await TorrentClientApiBuilder.CategoriesAsync(config, registry.Object, snapshots: snapshots, observations: observations)).Should().BeEmpty();
        observations["one"].ObservedAt.Should().BeNull();
        observations["one"].Error.Should().NotBeNull();
    }

    [Fact]
    public async Task RemovedClientDuringNativeReadCannotPublishFallback()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture" };
        var client = new Mock<ITorrentClient>();
        var completion = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).Returns(completion.Task);
        var snapshots = _fixture.Snapshots;
        var read = snapshots.GetAsync("one", config, client.Object, default);
        config.Apply(new TorrentarrConfig(), 1);
        completion.SetResult([new TorrentInfo { Hash = "fixture" }]);
        (await read).ObservedAt.Should().BeNull();
        snapshots.Unavailable("one", config).Torrents.Should().BeEmpty();
    }

    [Fact]
    public async Task NativePresentationReadsDoNotCreateDatabaseCacheTables()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture" };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "fixture", Name = "synthetic-private", SeedingTime = 42, Ratio = 1.2 }]);
        (await _fixture.Snapshots.GetAsync("one", config, client.Object, default)).Torrents.Single().SeedingTime.Should().Be(42);
        using var scope = _fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sqlite_master WHERE name IN ('torrentarr_statistics_cache','torrentarr_statistics_cache_rows')")
            .Single().Should().Be(0);
    }

    [Fact]
    public async Task ParentAndChildCategories_DoNotDoubleCount_OrUseTruncatedListTotals()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies", "movies/4k"], MatchSubcategories = true };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 600).Select(i => new TorrentInfo { Hash = i.ToString(), Category = "movies/4k" }).ToList());
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var data = await QbitOverviewBuilder.BuildAsync(config, registry.Object, "one", snapshots: _fixture.Snapshots);
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(data));
        var categories = json.RootElement.GetProperty("categories").EnumerateArray().ToList();
        categories.Single(c => c.GetProperty("category").GetString() == "movies").GetProperty("torrentCount").GetInt32().Should().Be(0);
        var child = categories.Single(c => c.GetProperty("category").GetString() == "movies/4k");
        child.GetProperty("torrentCount").GetInt32().Should().Be(600);
        child.GetProperty("torrents").GetArrayLength().Should().Be(QbitOverviewBuilder.MaxTorrentsPerCategory);
    }

    [Fact]
    public async Task TorrentOverview_SearchesAndPagesTheFullCategory_AndDoesNotRetainStaleRows()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies", "movies/4k"], MatchSubcategories = true };
        config.TorrentClients["two"] = new() { Host = "fixture", ManagedCategories = ["other"] };
        var client = new Mock<ITorrentClient>();
        var torrents = Enumerable.Range(0, 601)
            .Reverse()
            .Select(i => new TorrentInfo
            {
                Hash = $"{i:D4}",
                Name = "Movie",
                Category = "movies/4k",
                Tags = i == 0 ? "fixture-tag" : "",
                Ratio = i == 0 ? 2 : 1,
                SeedingTime = i == 0 ? 120 : 60
            })
            .ToList();
        client.SetupSequence(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(torrents).ReturnsAsync(torrents).ReturnsAsync(torrents).ReturnsAsync(torrents).ThrowsAsync(new IOException("Offline"));
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var snapshots = _fixture.Snapshots;

        var summary = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildAsync(config, registry.Object,
            "one", snapshots: snapshots, summaryOnly: true, search: "fixture-tag"));
        var category = summary.GetProperty("categories").EnumerateArray().Should().ContainSingle().Which;
        category.GetProperty("category").GetString().Should().Be("movies/4k");
        category.GetProperty("torrentCount").GetInt32().Should().Be(1);
        category.GetProperty("avgRatio").GetDouble().Should().Be(2);
        category.GetProperty("avgSeedingTime").GetDouble().Should().Be(120);
        category.GetProperty("torrents").GetArrayLength().Should().Be(0);
        var fullSummary = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildAsync(config, registry.Object,
            "one", snapshots: snapshots, summaryOnly: true));
        var fullCategory = fullSummary.GetProperty("categories").EnumerateArray()
            .Should().ContainSingle(c => c.GetProperty("category").GetString() == "movies/4k").Which;
        fullCategory.GetProperty("torrentCount").GetInt32().Should().Be(601);
        fullCategory.GetProperty("avgRatio").GetDouble().Should().BeApproximately(602d / 601, 0.00001);
        fullCategory.GetProperty("avgSeedingTime").GetDouble().Should().BeApproximately(36120d / 601, 0.00001);
        summary.GetProperty("summaries")[0].GetProperty("torrentCount").GetInt32().Should().Be(601);
        summary.GetProperty("matchingSummaries")[0].GetProperty("torrentCount").GetInt32().Should().Be(1);

        var page = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots,
            "one", "movies/4k", 11, 50, null, default));
        page.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("0550");
        page.GetProperty("total").GetInt32().Should().Be(601);
        var search = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots,
            "one", "movies/4k", 20, 50, "fixture-tag", default));
        search.GetProperty("page").GetInt32().Should().Be(0);
        search.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("0000");
        var wrongClient = await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots,
            "two", "movies/4k", 0, 50, null, default);
        wrongClient.Should().BeNull();

        config.TorrentClients["one"].TorrentScanIntervalSeconds = 5;
        var stale = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots,
            "one", "movies/4k", 11, 50, null, default));
        stale.GetProperty("torrents").GetArrayLength().Should().Be(0);
        stale.GetProperty("observation").GetProperty("Error").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task RegisteredSessionRetirementDuringNativeReadCannotBePresentedAsCurrent()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture" };
        var raw = new Mock<ITorrentClient>(); raw.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "old" }]);
        var current = true;
        using var registered = new RegisteredTorrentClient(raw.Object, isCurrent: () => current);
        var snapshots = _fixture.Snapshots;
        await snapshots.GetAsync("one", config, registered, default);
        var result = await snapshots.VisitAsync("one", config, registered, _ => current = false, default);
        result.Complete.Should().BeFalse(); result.Observation.Error.Should().NotBeNull();
    }

    [Fact]
    public async Task CredentialChangeFencesLateNativeSnapshotAndDisconnectedFallback()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", UserName = "original", Password = "synthetic1" };
        var client = new Mock<ITorrentClient>();
        var completion = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "original" }]).Returns(completion.Task);
        var snapshots = _fixture.Snapshots;
        await snapshots.GetAsync("one", config, client.Object, default);
        config.TorrentClients["one"].TorrentScanIntervalSeconds = 5;
        var oldRequest = snapshots.GetAsync("one", config, client.Object, default);
        config.TorrentClients["one"].Password = "synthetic2";
        snapshots.Unavailable("one", config).ObservedAt.Should().BeNull();
        completion.SetResult([new TorrentInfo { Hash = "late" }]);
        (await oldRequest).ObservedAt.Should().BeNull();
        var replacement = new Mock<ITorrentClient>();
        replacement.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([new TorrentInfo { Hash = "current" }]);
        (await snapshots.GetAsync("one", config, replacement.Object, default)).Torrents.Single().Hash.Should().Be("current");
        snapshots.Unavailable("one", config).Torrents.Should().BeEmpty();
    }

    [Fact]
    public async Task FreshNativePagePreservesAllDisplayFieldsAndSentinelValues()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            Name = "é😀",
            Category = "movies",
            State = "uploading",
            Tags = "α, beta",
            Size = 42,
            Progress = 0.75,
            Ratio = -1,
            SeedingTime = -1,
            AddedOn = 20,
            CompletionOn = 30,
            Eta = -1,
            AmountLeft = 0,
            Priority = 3,
            TotalSize = 0,
            Downloaded = 32,
            Uploaded = 55,
            DownloadSpeed = 123,
            UploadSpeed = 456,
            NumSeeds = -1,
            NumLeechs = 2,
            CompletePeers = 3,
            IncompletePeers = 4,
            Availability = -1,
            TimeActive = 25,
            LastActivity = 35,
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            DownloadLimit = -1,
            UploadLimit = 1024
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetClient("one")).Returns(client.Object);
        var first = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object,
            _fixture.Snapshots, "one", "movies", 0, 25, null, default));
        var second = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object,
            _fixture.Snapshots, "one", "movies", 0, 25, null, default));
        second.GetProperty("torrents").GetRawText().Should().Be(first.GetProperty("torrents").GetRawText());
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }
    [Fact]
    public async Task RetiredRegisteredSessionCannotPublishLateObservationAsDisconnectedFallback()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var raw = new Mock<ITorrentClient>();
        raw.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([new TorrentInfo { Hash = "late" }]);
        var checks = 0;
        using var registered = new RegisteredTorrentClient(raw.Object, isCurrent: () => Interlocked.Increment(ref checks) < 3);
        var snapshots = _fixture.Snapshots;
        var result = await snapshots.GetAsync("one", config, registered, default);
        checks.Should().BeGreaterThanOrEqualTo(3);
        result.ObservedAt.Should().BeNull();
        result.Torrents.Should().BeEmpty();
        snapshots.Unavailable("one", config).ObservedAt.Should().BeNull();
        snapshots.Unavailable("one", config).Torrents.Should().BeEmpty();
    }
}

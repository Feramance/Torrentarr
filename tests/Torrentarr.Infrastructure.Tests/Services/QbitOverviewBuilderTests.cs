using FluentAssertions;
using Moq;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class QbitOverviewBuilderTests : IDisposable
{
    private readonly StatisticsSnapshotFixture _fixture = new();
    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task CaseDistinctNativeCategoriesHaveSeparateCountsOwnersAndPages()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = [" movies ", "movies"] };
        config.ArrInstances["Radarr"] = new() { Category = "Movies" };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Hash = "upper", Name = "upper", Category = "Movies", Size = 10 },
                new() { Hash = "lower", Name = "lower", Category = "movies", Size = 20 },
                new() { Hash = "unmanaged", Name = "unmanaged", Category = " movies ", Size = 100 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var snapshots = _fixture.Snapshots;
        var overview = JObject.FromObject(await QbitOverviewBuilder.BuildAsync(config, registry.Object, "ONE", snapshots: snapshots));
        var categories = (JArray)overview["categories"]!;
        categories.Count.Should().Be(2);
        overview["summaries"]!.Single()["torrentCount"]!.Value<int>().Should().Be(2);
        foreach (var (category, owner, hash, size) in new[]
        {
            ("Movies", "arr", "upper", 10L), ("movies", "qbit", "lower", 20L)
        })
        {
            var row = categories.Single(c => c["category"]!.Value<string>() == category);
            row["torrentCount"]!.Value<int>().Should().Be(1);
            row["managedBy"]!.Value<string>().Should().Be(owner);
            ((string?)row["arrName"]).Should().Be(owner == "arr" ? "Radarr" : null);
            row["totalSize"]!.Value<long>().Should().Be(size);
            row["torrents"]!.Single()["hash"]!.Value<string>().Should().Be(hash);
            var page = JObject.FromObject((await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object,
                snapshots, "ONE", category, 0, 25, null, CancellationToken.None))!);
            page["total"]!.Value<int>().Should().Be(1);
            page["torrents"]!.Single()["hash"]!.Value<string>().Should().Be(hash);
        }
        var apiCategories = JArray.FromObject(await TorrentClientApiBuilder.CategoriesAsync(config, registry.Object));
        apiCategories.Count.Should().Be(2);
        apiCategories.Single(c => c["category"]!.Value<string>() == "Movies")["managedBy"]!.Value<string>().Should().Be("arr");
        apiCategories.Single(c => c["category"]!.Value<string>() == "movies")["managedBy"]!.Value<string>().Should().Be("qbit");
        apiCategories.Select(c => c["torrentCount"]!.Value<int>()).Should().OnlyContain(count => count == 1);
    }

    [Theory]
    [InlineData(60, 60)]
    [InlineData(-1, -1)]
    public async Task OverviewAndCategorySummariesExcludeUnknownNativeSeedTime(long otherTime, double expected)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Hash = "unknown", Category = "movies", SeedingTime = -1, State = "uploading" },
                new() { Hash = "known", Category = "movies", SeedingTime = otherTime, State = "uploading" }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var overview = JObject.FromObject(await QbitOverviewBuilder.BuildAsync(config, registry.Object, null));
        overview["categories"]!.Single()["avgSeedingTime"]!.Value<double>().Should().Be(expected);
        var rows = JArray.FromObject(await TorrentClientApiBuilder.CategoriesAsync(config, registry.Object));
        rows.Single()["avgSeedingTime"]!.Value<double>().Should().Be(expected);
    }

    [Theory]
    [InlineData(true, false, 2)]
    [InlineData(false, true, 1)]
    [InlineData(null, true, 2)]
    public async Task Overview_UsesEffectiveOwnerSubcategorySetting(bool? arrOverride, bool clientDefault, int expected)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", MatchSubcategories = clientDefault };
        config.ArrInstances["Radarr"] = new() { Category = "movies", MatchSubcategories = arrOverride };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Category = "movies", Size = 10 }, new() { Category = "movies/4k", Size = 20 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var result = JObject.FromObject(await QbitOverviewBuilder.BuildAsync(config, registry.Object, null));
        var category = result["categories"]!.Single();
        category["torrentCount"]!.Value<int>().Should().Be(expected);
        category["totalSize"]!.Value<long>().Should().Be(expected == 2 ? 30 : 10);
    }

    [Fact]
    public async Task Overview_SummarizesBeforeCapAndDeduplicatesOverlappingCategories()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", MatchSubcategories = true, ManagedCategories = ["movies", "movies/4k"] };
        var torrents = Enumerable.Range(0, 650).Select(i => new TorrentInfo
        { Hash = $"hash{i}", Category = "movies/4k", Size = 10, State = i < 600 ? "stalledDL" : "pausedUP" }).ToList();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(torrents);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var result = JObject.FromObject(await QbitOverviewBuilder.BuildAsync(config, registry.Object, null));
        result["categories"]!.Single(c => c["category"]!.Value<string>() == "movies/4k")["torrents"]!.Count().Should().Be(500);
        result["categories"]!.Single(c => c["category"]!.Value<string>() == "movies/4k")["torrentsTruncated"]!.Value<bool>().Should().BeTrue();
        var summary = result["summaries"]!.Single();
        summary["torrentCount"]!.Value<int>().Should().Be(650);
        summary["totalSize"]!.Value<long>().Should().Be(6500);
        summary["downloading"]!.Value<int>().Should().Be(600);
        summary["stopped"]!.Value<int>().Should().Be(50);
    }
    [Fact]
    public async Task Overview_DisconnectedClientReportsUnknownInsteadOfRetainingNativeInventory()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Hash = "hash", Category = "movies", Size = 10, State = "seeding" }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var snapshots = _fixture.Snapshots;
        await QbitOverviewBuilder.BuildAsync(config, registry.Object, null, snapshots: snapshots);
        registry.Setup(r => r.GetClient("one")).Returns((ITorrentClient?)null);
        var result = JObject.FromObject(await QbitOverviewBuilder.BuildAsync(config, registry.Object, null, snapshots: snapshots));
        result["summaries"]!.Should().BeEmpty();
        result["observations"]!["one"]!["ObservedAt"]!.Type.Should().Be(JTokenType.Null);
        result["observations"]!["one"]!["Error"]!.Value<string>().Should().Be("Client is disconnected.");
    }

}

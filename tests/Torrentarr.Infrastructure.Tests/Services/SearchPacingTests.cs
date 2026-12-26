using Moq;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SearchPacingTests
{
    [Fact]
    public void CooldownUsesPositiveMediaEvidenceAndExpiresAtTheBoundary()
    {
        var at = DateTimeOffset.Parse("2026-11-17T12:00:00Z").ToUnixTimeSeconds();
        var events = JArray.Parse("""
            [
                {"eventType":"grabbed","movieId":1,"date":"2026-11-17T12:00:00Z"},
                {"eventType":"grabbed","movieId":1,"date":"2026-11-17T11:59:00Z"},
                {"eventType":"downloadFolderImported","movieId":2,"date":"2026-11-17T12:00:00Z"}
            ]
            """);
        var grabs = SearchPacing.ReadGrabDates("radarr", events, at);
        var snapshot = new SearchPacingObservation(1, grabs);
        Assert.Contains("Recent grab", snapshot.GrabHold(1, 2, at + 119));
        Assert.Null(snapshot.GrabHold(1, 2, at + 120));
        Assert.Null(snapshot.GrabHold(2, 2, at));
        Assert.Equal("Arr grab history unavailable", new SearchPacingObservation(null, null).GrabHold(1, 2, at));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(null, true)]
    public void CeilingIncludesItsBoundaryAndHoldsWhenEvidenceIsUnavailable(int? count, bool hold)
    {
        var snapshot = new SearchPacingObservation(count, null);
        Assert.Equal(hold, snapshot.DownloadHold(2) != null);
        Assert.Null(snapshot.DownloadHold(0));
    }

    [Theory]
    [InlineData("FAILED /Child", "FAILED/Child", "downloading", false)]
    [InlineData("FAILED /Child", "FAILED/Child", "unknown", false)]
    [InlineData("RECHECK /Child", "RECHECK/Child", "downloading", true)]
    [InlineData("failed /Child", "FAILED/Child", "downloading", false)]
    public async Task RawSpecialCategoryCannotConsumeAnUnrelatedArrDownloadCeiling(
        string special, string arrCategory, string specialState, bool recheck)
    {
        var config = new TorrentarrConfig();
        if (recheck) config.Settings.RecheckCategory = special;
        else config.Settings.FailedCategory = special;
        const string queriedClient = "fixture-client";
        config.TorrentClients[queriedClient] = new() { Host = "fixture", MatchSubcategories = true };
        var arr = new ArrInstanceConfig { Category = arrCategory };
        arr.Search.ActiveDownloadCeiling = 3;
        config.ArrInstances["Arr"] = arr;
        var torrents = new List<TorrentInfo>
        {
            new() { Category = arrCategory, Hash = "exact", State = "downloading" },
            // DTOs deliberately lack an instance stamp; the queried client supplies ownership.
            new() { Category = arrCategory + "/child", Hash = "prefix", State = "stalledDL" },
            new() { Category = special, Hash = "special", State = specialState },
            new() { Category = arrCategory.ToLowerInvariant(), Hash = "case-only", State = "downloading" }
        };
        Assert.Equal(special, CategoryOwnershipHelper.ResolveOwningCategory(config, special, queriedClient));
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(torrents);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(queriedClient)).Returns(client.Object);
        var observation = await SearchPacing.ObserveAsync(config, arr, registry.Object, TimeProvider.System, CancellationToken.None);
        Assert.Equal(2, observation.ActiveDownloads);
        Assert.Null(observation.DownloadHold(arr.Search.ActiveDownloadCeiling));
        Assert.NotNull(observation.DownloadHold(2));
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" / ")]
    public async Task EmptyCanonicalArrCategoryCannotEstablishDownloadCapacity(string category)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["fixture"] = new() { Host = "fixture" };
        var arr = new ArrInstanceConfig { Category = category };
        arr.Search.ActiveDownloadCeiling = 2;
        config.ArrInstances["Arr"] = arr;
        var torrents = new[] { new TorrentInfo { Category = "unmanaged", Hash = "foreign", State = "downloading" } };
        Assert.Null(SearchPacing.CountActive(config, arr, "fixture", torrents));
        var registry = new Mock<ITorrentClientRegistry>();
        var observation = await SearchPacing.ObserveAsync(config, arr, registry.Object, TimeProvider.System, CancellationToken.None);
        Assert.Null(observation.ActiveDownloads);
        Assert.Equal("Active-download evidence unavailable", observation.DownloadHold(arr.Search.ActiveDownloadCeiling));
        registry.Verify(r => r.GetClient(It.IsAny<string>()), Times.Never());
    }

    [Fact]
    public void DownloadsAreCountedOnceInTheExistingCategoryScope()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig { MatchSubcategories = true };
        var arr = new ArrInstanceConfig { Category = "movies" };
        config.ArrInstances["Radarr"] = arr;
        config.ArrInstances["Radarr-4K"] = new ArrInstanceConfig { Category = "movies/4k" };
        var torrents = new List<TorrentInfo>
        {
            new() { Category = "movies", Hash = "ABC", State = "downloading" },
            new() { Category = "movies", Hash = "abc", State = "stalledDL" },
            new() { Category = "movies/other", Hash = "def", State = "forcedMetaDL" },
            new() { Category = "movies/4k", Hash = "ghi", State = "downloading" },
            new() { Category = "movies", Hash = "jkl", State = "queuedDL" }
        };
        Assert.Equal(2, SearchPacing.CountActive(config, arr, "qBit", torrents));
        torrents.Add(new TorrentInfo { Category = "movies", Hash = "mno", State = "unknown" });
        Assert.Null(SearchPacing.CountActive(config, arr, "qBit", torrents));
    }
}

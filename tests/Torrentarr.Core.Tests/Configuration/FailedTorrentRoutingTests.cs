using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public sealed class FailedTorrentRoutingTests
{
    [Fact]
    public void SpecialParkingSubtreeRemainsExcludedWithoutInventingCaseOrWhitespaceAliases()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { MatchSubcategories = true };
        config.Settings.FailedCategory = "FAILED";
        var arr = new ArrInstanceConfig { Category = "movies" };
        config.ArrInstances["Radarr"] = arr;

        Assert.NotNull(FailedTorrentRouting.DestinationError(config, arr, "one", "FAILED/archive"));
        Assert.Null(FailedTorrentRouting.DestinationError(config, arr, "one", "failed/archive"));
        config.Settings.FailedCategory = "FAILED /Child";
        Assert.Null(FailedTorrentRouting.DestinationError(config, arr, "one", "FAILED/Child/archive"));
        config.Settings.FailedCategory = "FAILED";
        config.TorrentClients["one"].MatchSubcategories = false;
        Assert.Null(FailedTorrentRouting.DestinationError(config, arr, "one", "FAILED/archive"));
    }

    [Fact]
    public void MoveRequiresIndependentDestinationsForEveryInScopeClient()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit-first"] = new() { Host = "first", MatchSubcategories = true };
        config.TorrentClients["qBit-second"] = new() { Host = "second" };
        config.TorrentClients["qBit-offline"] = new() { Host = "offline", Disabled = true };
        var arr = new ArrInstanceConfig { Category = "movies" };
        config.ArrInstances["Radarr-Movies"] = arr;
        config.ArrInstances["Sonarr-TV"] = new() { Category = "tv" };
        Assert.Null(FailedTorrentRouting.Validate(config, arr));

        arr.Torrent.FailedTorrentAction = FailedTorrentRouting.Move;
        arr.Torrent.FailedTorrentDestinations.Add(new() { Client = "qBit-first", Category = "parked-a" });
        Assert.Contains("qBit-second", FailedTorrentRouting.Validate(config, arr));
        arr.Torrent.FailedTorrentDestinations.Add(new() { Client = "qBit-second", Category = "parked-b" });
        Assert.Null(FailedTorrentRouting.Validate(config, arr));

        foreach (var category in new[] { "movies", "movies/archive", "tv", config.Settings.FailedCategory,
            config.Settings.RecheckCategory, config.Settings.FailedCategory + "/archive" })
            Assert.NotNull(FailedTorrentRouting.DestinationError(config, arr, "qBit-first", category));
    }
}

using FluentAssertions;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class ConfigReferencePresentationTests
{
    [Fact]
    public void EffectiveReferencePresentationUsesOrdinalIdentityWithoutChangingRawConfig()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit-É"] = new();
        config.TorrentClients["qBit-İ"] = new();
        config.TorrentClients["qBit-i\u0307"] = new();
        config.ArrInstances["Sonarr-É"] = new();
        config.Trackers = [new() { ClientIds = ["qBit-é", "qBit-İ", "qBit-i\u0307", "missing"] }, new() { ArrInstances = ["Sonarr-é"] }];
        config.ArrInstances["Sonarr-É"].Torrent.FailedTorrentDestinations = [new() { Client = "qBit-é", Category = "fixture" }];

        var doc = ConfigReferencePresentation.Canonicalize(config, JObject.FromObject(config), flat: false);
        doc["Trackers"]![0]!["ClientIds"]!.Values<string>().Should().Equal("qBit-É", "qBit-İ", "qBit-i\u0307", "missing");
        doc["Trackers"]![1]!["ArrInstances"]!.Values<string>().Should().Equal("Sonarr-É");
        doc["ArrInstances"]!["Sonarr-É"]!["Torrent"]!["FailedTorrentDestinations"]![0]!["Client"]!.Value<string>().Should().Be("qBit-É");
        config.Trackers[0].ClientIds![0].Should().Be("qBit-é");
        config.ArrInstances["Sonarr-É"].Torrent.FailedTorrentDestinations[0].Client.Should().Be("qBit-é");
    }
}

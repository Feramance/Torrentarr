using FluentAssertions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class DuplicateTorrentPolicyTests
{
    private static TorrentInventoryItem Item(string id, char hash, bool? isPrivate, string announce) => new()
    {
        Torrent = new() { ClientInstanceId = id, Hash = new string(hash, 40), IsPrivate = isPrivate },
        Client = new(new(id, "qbittorrent"), TorrentClientCapabilities.QBittorrent),
        TrackersComplete = true,
        Trackers = announce.Length > 0 ? [new() { Url = announce, Tier = 0 }] : []
    };

    [Theory]
    [InlineData("udp://tracker.example:6969/announce", true, true, true, false, false, true)]
    [InlineData("https://tracker.example/announce.php", true, true, true, false, false, true)]
    [InlineData("udp://tracker.example:6969/announce", false, true, true, false, false, false)]
    [InlineData("udp://tracker.example:6969/announce", true, false, true, false, false, false)]
    [InlineData("udp://tracker.example:6969/announce", true, true, false, false, false, false)]
    [InlineData("udp://tracker.example:6969/announce", true, true, true, true, false, false)]
    [InlineData("udp://tracker.example:6969/announce", true, true, true, false, true, false)]
    [InlineData("https://tracker.example/announce?passkey=fixture", true, true, true, false, false, false)]
    [InlineData("https://fixture:secret@tracker.example/announce", true, true, true, false, false, false)]
    [InlineData("https://tracker.example/fixture/announce", true, true, true, false, false, false)]
    [InlineData("https://tracker.example/announce#fixture", true, true, true, false, false, false)]
    public void SameHashPublicMergeRequiresExplicitExactCredentialFreePolicy(string url, bool merge, bool add, bool exact,
        bool candidatePrivate, bool survivorPrivate, bool expected)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["survivor"] = new()
        {
            Host = "fixture",
            Maintenance = new() { Operations = new() { [MaintenanceOperation.DuplicateTorrentCleanup.ToString()] = new() { AllowPublicDedupMerge = merge } } },
            Trackers = [new() { Uri = exact ? url : "https://different.example/announce", AddTrackerIfMissing = add }]
        };
        var candidate = Item("candidate", 'a', candidatePrivate, url);
        var survivor = Item("survivor", 'a', survivorPrivate, "");
        var result = DuplicateTorrentPolicy.PublicTrackerMerge(config, candidate, survivor);
        (result != null).Should().Be(expected);
        if (expected) result.Should().Equal(url);
    }

    [Fact]
    public void DifferentInfoHashesNeverTransferAnnouncesEvenIfTheBytesAreEqual()
    {
        var candidate = Item("candidate", 'a', true, "https://tracker.example/fixture/announce");
        var survivor = Item("survivor", 'b', false, "");
        DuplicateTorrentPolicy.PublicTrackerMerge(new TorrentarrConfig(), candidate, survivor).Should().BeEmpty();
        survivor.TrackersComplete = false;
        DuplicateTorrentPolicy.PublicTrackerMerge(new TorrentarrConfig(), candidate, survivor).Should().BeNull();
    }

    [Theory]
    [InlineData(-1, "RemoveWithContent", true)]
    [InlineData(1, "RemoveWithContent", false)]
    [InlineData(1, "Remove", false)]
    [InlineData(1, "Stop", true)]
    [InlineData(1, "Unknown", false)]
    public async Task SurvivorMustNotHaveFiniteNativeAutoRemovalLimits(double ratio, string action, bool expected)
    {
        var torrent = new TorrentInfo
        {
            RatioLimit = ratio,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1,
            ShareLimitsMode = "MatchAny",
            ShareLimitAction = action
        };
        (await DuplicateTorrentPolicy.NativeRetentionKnownAsync(Mock.Of<ITorrentClient>(), torrent, default)).Should().Be(expected);
        torrent.EffectiveRatioLimit = ratio == -1 ? 1 : -1;
        (await DuplicateTorrentPolicy.NativeRetentionKnownAsync(Mock.Of<ITorrentClient>(), torrent, default)).Should().BeFalse();
    }
}

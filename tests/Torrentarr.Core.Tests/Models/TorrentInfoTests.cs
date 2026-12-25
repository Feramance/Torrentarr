using FluentAssertions;
using Torrentarr.Core.Models;
using Xunit;

namespace Torrentarr.Core.Tests.Models;

public class TorrentInfoTests
{
    [Theory]
    [InlineData("{}", false, false)]
    [InlineData("{\"super_seeding\":false}", true, false)]
    [InlineData("{\"super_seeding\":true}", true, true)]
    public void SuperSeedingRoundTripPreservesObservation(string json, bool observed, bool superSeeding)
    {
        var original = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentInfo>(json)!;
        var roundTrip = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentInfo>(Newtonsoft.Json.JsonConvert.SerializeObject(original))!;
        roundTrip.HasObservedSuperSeeding.Should().Be(observed);
        roundTrip.SuperSeeding.Should().Be(superSeeding);
    }

    [Theory]
    [InlineData("uploading", true)]
    [InlineData("stalledupload", true)]
    [InlineData("queuedupload", true)]
    [InlineData("pausedupload", true)]
    [InlineData("UPLOADING", true)]
    [InlineData("StalledUpload", true)]
    [InlineData("downloading", false)]
    [InlineData("stalleddownload", false)]
    [InlineData("paused", false)]
    [InlineData("", false)]
    public void IsUploading_DetectsUploadingStates(string state, bool expected)
    {
        var torrent = new TorrentInfo { State = state };

        torrent.IsUploading.Should().Be(expected);
    }

    [Theory]
    [InlineData("downloading", true)]
    [InlineData("stalleddownload", true)]
    [InlineData("queueddownload", true)]
    [InlineData("pauseddownload", true)]
    [InlineData("forceddownload", true)]
    [InlineData("metadata", true)]
    [InlineData("DOWNLOADING", true)]
    [InlineData("StalledDownload", true)]
    [InlineData("uploading", false)]
    [InlineData("stalledupload", false)]
    [InlineData("", false)]
    public void IsDownloading_DetectsDownloadingStates(string state, bool expected)
    {
        var torrent = new TorrentInfo { State = state };

        torrent.IsDownloading.Should().Be(expected);
    }

    [Theory]
    [InlineData("stoppeddownload", true)]
    [InlineData("stoppedupload", true)]
    [InlineData("stopped", true)]
    [InlineData("STOPPEDDOWNLOAD", true)]
    [InlineData("StoppedUpload", true)]
    [InlineData("uploading", false)]
    [InlineData("downloading", false)]
    [InlineData("paused", false)]
    [InlineData("pauseddownload", false)]
    [InlineData("", false)]
    public void IsStopped_DetectsStoppedStates(string state, bool expected)
    {
        var torrent = new TorrentInfo { State = state };

        torrent.IsStopped.Should().Be(expected);
    }

    [Fact]
    public void QBitInstanceName_DefaultValue_IsQBit()
    {
        var torrent = new TorrentInfo();

        torrent.QBitInstanceName.Should().Be("qBit");
    }
    [Theory]
    [InlineData("uploading", true)]
    [InlineData("stalledUP", true)]
    [InlineData("forcedUP", true)]
    [InlineData("queuedUP", true)]
    [InlineData("seeding", true)]
    [InlineData("pausedUP", false)]
    [InlineData("stoppedUP", false)]
    [InlineData("downloading", false)]
    public void IsSeeding_UsesOverviewDisplayStates(string state, bool expected)
        => new TorrentInfo { State = state }.IsSeeding.Should().Be(expected);

    [Theory]
    [InlineData("{}", null, null)]
    [InlineData("{\"upspeed\":null,\"amount_left\":null}", null, null)]
    [InlineData("{\"upspeed\":0,\"amount_left\":0}", 0L, 0L)]
    [InlineData("{\"upspeed\":12,\"amount_left\":34}", 12L, 34L)]
    public void UploadAndRemainingMetricsPreserveObservedPresence(string json, long? upload, long? remaining)
    {
        var torrent = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentInfo>(json)!;
        Assert.Equal(upload, torrent.ReportedUploadSpeed);
        Assert.Equal(remaining, torrent.ObservedAmountLeft);
        var roundTrip = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentInfo>(Newtonsoft.Json.JsonConvert.SerializeObject(torrent))!;
        Assert.Equal(upload, roundTrip.ReportedUploadSpeed);
        Assert.Equal(remaining, roundTrip.ObservedAmountLeft);
    }

}

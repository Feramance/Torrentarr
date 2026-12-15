using System.Net;
using FluentAssertions;
using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Xunit;

namespace Torrentarr.Host.Tests.Services;

public sealed class TrackerPrioritySortTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Tracker404SkipsOnlyWhenTorrentLookupConfirmsAbsence(bool stillPresent, bool lookupFails)
    {
        const string hash = "fixture";
        using var caller = new CancellationTokenSource();
        var missing = new HttpRequestException("Tracker request failed", null, HttpStatusCode.NotFound);
        var inventoryFailure = new HttpRequestException("Inventory request failed", null, HttpStatusCode.ServiceUnavailable);
        var client = new Mock<ITorrentClient>(MockBehavior.Strict);
        client.Setup(c => c.GetTorrentTrackersAsync(hash, caller.Token)).ThrowsAsync(missing);
        var lookup = client.Setup(c => c.GetTorrentAsync(hash, caller.Token));
        if (lookupFails) lookup.ThrowsAsync(inventoryFailure);
        else lookup.ReturnsAsync(stillPresent ? new TorrentInfo { Hash = hash } : null);

        var read = () => ProcessOrchestratorService.ReadTrackersForSortAsync(client.Object, hash, caller.Token);
        if (lookupFails || stillPresent)
            (await read.Should().ThrowAsync<HttpRequestException>()).Which.Should().BeSameAs(lookupFails ? inventoryFailure : missing);
        else
            (await read()).Should().BeNull();
        client.Verify(c => c.GetTorrentAsync(hash, caller.Token), Times.Once);
    }
}

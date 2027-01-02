using System.Net;
using FluentAssertions;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Services;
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
        var hash = new string('A', 40);
        using var caller = new CancellationTokenSource();
        var missing = new HttpRequestException("Tracker request failed", null, HttpStatusCode.NotFound);
        var inventoryFailure = new HttpRequestException("Inventory request failed", null, HttpStatusCode.ServiceUnavailable);
        var raw = new TrackerRaceClient(missing, inventoryFailure, stillPresent, lookupFails);
        using var client = new RegisteredTorrentClient(raw);
        var torrent = new TorrentInfo { Hash = hash, AddedOn = 1, ClientInstanceId = "fixture", EndpointBinding = client.EndpointBinding };
        var read = () => ProcessOrchestratorService.ReadTrackersForSortAsync(client, torrent, caller.Token);
        if (lookupFails || stillPresent)
            (await read.Should().ThrowAsync<HttpRequestException>()).Which.Should().BeSameAs(lookupFails ? inventoryFailure : missing);
        else
            (await read()).Should().BeNull();
        raw.LookupCalls.Should().Be(1);
    }

    private sealed class TrackerRaceClient(HttpRequestException missing, HttpRequestException inventoryFailure, bool stillPresent, bool lookupFails)
        : QBittorrentClient("127.0.0.1", 10001, "fixture", "fixture", instanceId: "fixture"), ITorrentClient
    {
        public int LookupCalls { get; private set; }
        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
        {
            LookupCalls++;
            return lookupFails ? Task.FromException<TorrentInfo?>(inventoryFailure) : Task.FromResult<TorrentInfo?>(stillPresent ? new TorrentInfo { Hash = hash } : null);
        }
        Task<List<TorrentTracker>> ITorrentClient.GetTorrentTrackersAsync(string hash, CancellationToken ct) => Task.FromException<List<TorrentTracker>>(missing);
    }
}

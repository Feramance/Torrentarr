using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class TorrentClientRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundRecovery_DoesNotWaitForTorrentInterval_OrRetryRejectedCredentials(bool rejected)
    {
        var config = new TorrentarrConfig { Settings = { LoopSleepTimer = 3600 } };
        config.TorrentClients["one"] = new TorrentClientInstanceConfig { Type = "fake", Host = "fixture" };
        var client = new Mock<ITorrentClient>();
        var attempts = 0;
        client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            if (Interlocked.Increment(ref attempts) <= 1) return false;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            return true;
        });
        client.SetupGet(c => c.LastConnectionFailureKind).Returns(rejected
            ? TorrentClientConnectionFailureKind.AuthenticationRejected
            : TorrentClientConnectionFailureKind.Unknown);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.3");
        // The second client witnesses completion of the preceding client's reconciliation.
        config.TorrentClients["witness"] = new TorrentClientInstanceConfig { Type = "fake", Host = "witness" };
        var witness = new Mock<ITorrentClient>();
        witness.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var periodicProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = 0;
        witness.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            if (Interlocked.Increment(ref probes) == 2) periodicProbe.TrySetResult();
            return Task.FromResult("5.3");
        });
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create("one", It.IsAny<TorrentClientInstanceConfig>())).Returns(client.Object);
        factory.Setup(f => f.Create("witness", It.IsAny<TorrentClientInstanceConfig>())).Returns(witness.Object);
        using var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object], config);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await manager.StartAsync(timeout.Token);
        try
        {
            // Wait for an actual independent recovery tick, without invoking a torrent cycle.
            // Its probe of the last configured client follows the target login or suppression decision.
            await periodicProbe.Task.WaitAsync(timeout.Token);
            manager.IsConnected("witness").Should().BeTrue();
            if (rejected)
            {
                manager.IsConnected("one").Should().BeFalse();
                attempts.Should().Be(1);
                manager.ConnectionRevision.Should().Be(1, "only the healthy witness connected");
            }
            else
            {
                manager.IsConnected("one").Should().BeTrue();
                attempts.Should().Be(2);
                manager.ConnectionRevision.Should().Be(2);
                var revision = manager.ConnectionRevision;
                await manager.EnsureAllConnectedAsync(config.GetAllTorrentClients(), timeout.Token);
                manager.ConnectionRevision.Should().Be(revision, "healthy probes must not wake torrent processing");
                attempts.Should().Be(2);
            }
        }
        finally { await manager.StopAsync(timeout.Token); }
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class EndpointReconciliationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("torrentarr-endpoint-").FullName;

    [Fact]
    public void ReconnectedEndpointCannotConfirmOrReplayAnOldCommand()
    {
        var old = Torrent("old-endpoint");
        using (var db = Open())
        {
            var command = TorrentStateCommands.TryDispatch(db, old, TorrentStateCommands.Resume)!;
            TorrentStateCommands.RecordOutcome(db, command, "uncertain");
            MaintenancePersistence.Write(db, FreeSpacePauseGuard.Key(old), new PauseAttribution
            { AddedOn = old.AddedOn, Owned = true, EndpointBinding = old.EndpointBinding });
        }
        using var reopened = Open();
        var replacement = Torrent("new-endpoint");
        replacement.State = "downloading";
        var absence = new FreeSpaceInventory();
        absence.ObservedClients["one"] = DateTime.UtcNow.AddSeconds(5).Ticks;
        absence.ObservedEndpoints["one"] = replacement.EndpointBinding;
        TorrentStateCommands.ReconcileAbsent(reopened, absence);
        TorrentStateCommands.Reconcile(reopened, replacement, DateTime.UtcNow.AddSeconds(5).Ticks);
        Assert.Equal("uncertain", TorrentStateCommands.PendingCommand(reopened, old)?.Stage);
        Assert.Null(TorrentStateCommands.PendingCommand(reopened, replacement));
        Assert.False(FreeSpacePauseGuard.Read(reopened, replacement).Owned);
        Assert.True(FreeSpacePauseGuard.Read(reopened, old).Owned);
        Assert.False(SeedingService.SameRemovalCandidate(old, replacement));
        Assert.NotNull(TorrentStateCommands.TryDispatch(reopened, replacement, TorrentStateCommands.Pause));
    }

    [Fact]
    public void UnboundDestructiveClaimRemainsHeldAndCannotBeConfirmedByReplacement()
    {
        var old = Torrent(null);
        using (var db = Open())
        {
            var command = TorrentStateCommands.TryDispatch(db, old, TorrentStateCommands.Delete)!;
            TorrentStateCommands.RecordOutcome(db, command, "uncertain");
        }

        using var reopened = Open();
        var replacement = Torrent("known");
        var absence = new FreeSpaceInventory();
        absence.ObservedClients["one"] = DateTime.UtcNow.AddSeconds(5).Ticks;
        absence.ObservedEndpoints["one"] = replacement.EndpointBinding;
        TorrentStateCommands.ReconcileAbsent(reopened, absence);
        Assert.Equal("uncertain", TorrentStateCommands.PendingCommand(reopened, old)?.Stage);
        var hold = TorrentStateCommands.PendingCommand(reopened, replacement);
        Assert.Equal("binding-unverified", hold?.Stage);
        Assert.False(TorrentStateCommands.CanObserveOutcome(hold!, absence.ObservedClients["one"]));
        Assert.Null(TorrentStateCommands.TryDispatch(reopened, replacement, TorrentStateCommands.Delete));
    }

    [Fact]
    public void LegacyTaglessMarkerWithholdsAutomaticActionsWithoutAuthorizingResume()
    {
        var torrent = Torrent("known");
        using var db = Open();
        db.TorrentLibrary.Add(new()
        {
            Hash = torrent.Hash,
            QbitInstance = torrent.ClientInstanceId,
            TorrentAddedOn = torrent.AddedOn,
            FreeSpacePaused = true
        });
        db.SaveChanges();

        Assert.False(FreeSpacePauseGuard.Read(db, torrent).Owned);
        Assert.True(FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent));
        Assert.Null(TorrentStateCommands.TryDispatch(db, torrent, TorrentStateCommands.RoutineResume));

        MaintenancePersistence.Write(db, FreeSpacePauseGuard.Key(torrent), new PauseAttribution
        { AddedOn = torrent.AddedOn, Owned = true, EndpointBinding = "known-replacement" });
        Assert.False(FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent));
    }

    [Fact]
    public async Task SameEndpointRenameKeepsUncertainReceiptAndDoesNotReplayItAfterRestart()
    {
        var path = Path.Combine(_root, "config.toml");
        var loader = new ConfigurationLoader(path);
        var before = new TorrentarrConfig();
        before.TorrentClients["qBit-one"] = new() { Host = "fixture.test" };
        var after = new TorrentarrConfig();
        after.TorrentClients["qBit-two"] = new() { Host = "fixture.test" };
        loader.SaveConfig(before);
        using var first = new RegisteredTorrentClient(new QBittorrentClient("fixture.test", 8080, "test", ""));
        using var second = new RegisteredTorrentClient(new QBittorrentClient("http://fixture.test", 8080, "rotated", "", instanceId: "two"));
        Assert.NotNull(first.EndpointBinding);
        Assert.Equal(first.EndpointBinding, second.EndpointBinding);
        var torrent = Torrent(first.EndpointBinding);
        torrent.ClientInstanceId = "qBit-one";
        using (var db = Open())
        {
            var command = TorrentStateCommands.TryDispatch(db, torrent, TorrentStateCommands.Delete)!;
            TorrentStateCommands.RecordOutcome(db, command, "uncertain");
            await InstanceRenamePersistence.SaveAsync(before, after, new JObject { ["qBit-one"] = "qBit-two" }, loader, db);
        }
        using var reopened = Open();
        torrent.ClientInstanceId = "qBit-two";
        torrent.EndpointBinding = second.EndpointBinding;
        Assert.Equal("uncertain", TorrentStateCommands.PendingCommand(reopened, torrent)?.Stage);
        Assert.Null(TorrentStateCommands.TryDispatch(reopened, torrent, TorrentStateCommands.Delete));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeSeedTimePersistsAcrossEndpointOrAccountChangesButAccountingGraceDoesNot(bool changeEndpoint)
    {
        var torrent = Torrent("old-endpoint");
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new()
        {
            Trackers = [new()
        { Uri = "tracker.example", Protection = new() { Enabled = true, CompletionMode = "time", MinimumSeedHours = .1, AdditionalSeedHours = 0, AccountingGraceMinutes = 1 } }]
        };
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/old-synthetic-account/announce", Status = 2 } };
        var clock = new TestClock { Now = DateTimeOffset.UtcNow };
        torrent.Progress = 1;
        torrent.IsPrivate = true;
        torrent.State = "uploading";
        torrent.SeedingTime = 500;
        torrent.CompletionOn = 1;
        torrent.LastActivity = clock.Now.ToUnixTimeSeconds();
        SeedingService Service(TorrentarrDbContext db) => new(NullLogger<SeedingService>.Instance, db, config,
            Mock.Of<ITorrentClientRegistry>(), clock: clock);
        using (var first = Open())
        {
            Assert.Equal("protected", Assert.Single(Service(first).GetProtectionDecisions(torrent, trackers, observe: true)).State);
            clock.Now = clock.Now.AddMinutes(1);
            torrent.LastActivity = clock.Now.ToUnixTimeSeconds();
            torrent.SeedingTime += 60;
            var eligible = Assert.Single(Service(first).GetProtectionDecisions(torrent, trackers, observe: true));
            Assert.Equal(560, eligible.ObservedSeedSeconds);
            Assert.Equal("eligible", eligible.State);
        }
        using var reopened = Open();
        var restarted = Assert.Single(Service(reopened).GetProtectionDecisions(torrent, trackers));
        Assert.Equal(560, restarted.ObservedSeedSeconds);
        Assert.Equal("eligible", restarted.State);
        if (changeEndpoint) torrent.EndpointBinding = "new-endpoint";
        else trackers[0].Url = "https://tracker.example/new-synthetic-account/announce";
        var changed = Assert.Single(Service(reopened).GetProtectionDecisions(torrent, trackers));
        Assert.Equal(560, changed.ObservedSeedSeconds);
        Assert.Equal("protected", changed.State);
        Assert.DoesNotContain(reopened.MaintenanceState, row => row.Key.Contains("synthetic-account", StringComparison.Ordinal)
            || row.Data.Contains("synthetic-account", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnlyOriginalEndpointCanRestoreItsSavedNativeLimits()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new();
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var torrent = Torrent("original");
        torrent.IsPrivate = true;
        torrent.RatioLimit = 3;
        torrent.SeedingTimeLimit = 60;
        torrent.HasVerifiedNoInactiveSeedingTimeLimit = true;
        torrent.Tags = ""; torrent.Category = "media";
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        using (var first = Open())
            await new SeedingService(NullLogger<SeedingService>.Instance, first, config, registry.Object)
                .ReconcileProtectionLimitsFromDecisionsAsync(torrent, [new() { State = "protected" }], default);
        torrent.RatioLimit = -1;
        torrent.SeedingTimeLimit = -1;
        torrent.IsPrivate = false;
        torrent.EndpointBinding = "replacement";
        using var reopened = Open();
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, reopened, config, registry.Object);
        await seeding.ReconcileProtectionLimitsFromDecisionsAsync(torrent, [new() { State = "eligible" }], default);
        client.Verify(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), 3, 60, null, It.IsAny<CancellationToken>()), Times.Never());
        torrent.EndpointBinding = "original";
        await seeding.ReconcileProtectionLimitsFromDecisionsAsync(torrent, [new() { State = "eligible" }], default);
        client.Verify(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), 3, 60, null, It.IsAny<CancellationToken>()), Times.Once());
    }

    private static TorrentInfo Torrent(string? endpoint) => new()
    { ClientInstanceId = "one", Hash = "fixture", AddedOn = 1, State = "pausedDL", EndpointBinding = endpoint };

    private TorrentarrDbContext Open()
    {
        var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "test.db")};Pooling=False").Options);
        db.Database.EnsureCreated();
        return db;
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

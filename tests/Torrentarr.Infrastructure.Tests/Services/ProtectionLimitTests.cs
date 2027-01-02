using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class ProtectionLimitTests
{
    [Fact]
    public async Task ProtectionInspectionRetainsFailureUntilFreshNativeLimitsAreObserved()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients.Clear();
        config.TorrentClients["client"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        var clock = new TestClock();
        var (service, client, db) = Create(config, clock);
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "fixture",
            AddedOn = 1,
            Category = "movies",
            IsPrivate = true,
            State = "uploading",
            Progress = 1,
            AmountLeft = 0,
            Tags = "",
            RatioLimit = 1,
            SeedingTimeLimit = 60,
            InactiveSeedingTimeLimit = 30
        };
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), -1, -1, -1, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        using var services = new ServiceCollection().AddSingleton(db).AddSingleton<ISeedingService>(service).BuildServiceProvider();
        using var automation = new TorrentAutomationService(config, registry.Object, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance) { Clock = clock };
        await automation.InspectProtectionAsync(default);
        var failed = automation.GetStatus().Inspections.Single();
        failed.ConsecutiveFailures.Should().Be(1);
        failed.LastSucceededAt.Should().BeNull();
        MaintenancePersistence.Read<ProtectionObservation>(db, MaintenancePersistence.Key("client", torrent.Hash, "native-limits")).PreviousRatioLimit.Should().Be(1);
        // The first reply was unconfirmed; only the next actual client observation proves its result.
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        clock.Advance(TimeSpan.FromMinutes(2));
        await automation.InspectProtectionAsync(default);
        var recovered = automation.GetStatus().Inspections.Single();
        recovered.ConsecutiveFailures.Should().Be(0);
        recovered.LastSucceededAt.Should().NotBeNull();
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), -1, -1, -1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PartialLimitClear_PreservesOriginalLimitsUntilVerified()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new();
        var (service, client, db) = Create(config);
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = true,
            RatioLimit = 2,
            SeedingTimeLimit = 120,
            InactiveSeedingTimeLimit = 30
        };
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        torrent.RatioLimit.Should().Be(2);
        torrent.SeedingTimeLimit.Should().Be(120, "an accepted request does not prove application");
        service.GetProtectionDecisions(torrent, []).Should().ContainSingle().Which.NativeStopLimitRisk.Should().BeTrue();
        // The next inventory confirms only one of the requested changes.
        torrent.RatioLimit = -1;
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        var saved = MaintenancePersistence.Read<ProtectionObservation>(db, MaintenancePersistence.Key("client", "hash", "native-limits"));
        saved.PreviousRatioLimit.Should().Be(2);
        saved.PreviousTimeLimit.Should().Be(120);
        saved.PreviousInactiveTimeLimit.Should().Be(30);
        client.Verify(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == "hash"), -1, -1, -1, It.IsAny<CancellationToken>()), Times.Exactly(2));
        // Risk clears only when a later inventory observes every native limit cleared.
        torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        service.GetProtectionDecisions(torrent, []).Should().ContainSingle().Which.NativeStopLimitRisk.Should().BeFalse();
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MissingNativeLimitsNeverBecomeRestorableZero(bool missingRatio, bool missingTime)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new();
        var (service, client, db) = Create(config);
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = true,
            Progress = 1,
            State = "uploading",
            InactiveSeedingTimeLimit = 30
        };
        if (!missingRatio) torrent.RatioLimit = 2;
        if (!missingTime) torrent.SeedingTimeLimit = 120;
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        var state = MaintenancePersistence.Read<ProtectionObservation>(db, MaintenancePersistence.Key("client", "hash", "native-limits"));
        state.PreviousRatioLimit.Should().BeNull();
        state.PreviousTimeLimit.Should().BeNull();
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("readded")]
    [InlineData("repointed")]
    [InlineData("ignored")]
    public async Task StaleProtectionSnapshotNeverClearsNativeLimitsOfReplacement(string change)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new();
        var (service, client, db) = Create(config);
        using var database = db;
        TorrentInfo Target() => new()
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            EndpointBinding = "endpoint",
            IsPrivate = true,
            Progress = 1,
            State = "uploading",
            Category = "media",
            SavePath = "/downloads",
            ContentPath = "/downloads/fixture",
            RatioLimit = 2,
            SeedingTimeLimit = 120,
            InactiveSeedingTimeLimit = 30,
            Tags = ""
        };
        var snapshot = Target();
        var current = Target();
        if (change == "readded") current.AddedOn++;
        if (change == "repointed") current.EndpointBinding = "other";
        if (change == "ignored") current.Tags = TorrentTags.Ignored;
        client.Setup(c => c.GetTorrentAsync(snapshot.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(current);
        client.Setup(c => c.GetTorrentTrackersAsync(snapshot.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await service.ReconcileProtectionLimitsAsync(snapshot, [], default);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownInactiveFieldIsNotAssumedUnsupported(bool verifiedLegacy)
    {
        var (service, client, db) = Create();
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = true,
            RatioLimit = 2,
            SeedingTimeLimit = 120,
            HasVerifiedNoInactiveSeedingTimeLimit = verifiedLegacy
        };
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), -1, -1, null, It.IsAny<CancellationToken>()),
            verifiedLegacy ? Times.Once() : Times.Never());
        var state = MaintenancePersistence.Read<ProtectionObservation>(db, MaintenancePersistence.Key("client", "hash", "native-limits"));
        state.NativeLimitsObserved.Should().Be(verifiedLegacy);
        state.PreviousInactiveTimeLimit.Should().BeNull();
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1;
        service.GetProtectionDecisions(torrent, []).Should().ContainSingle().Which.NativeStopLimitRisk.Should().Be(!verifiedLegacy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestorationWaitsForObservedOriginalsEvenWhenTheReplyIsAcceptedOrLost(bool lostReply)
    {
        var (service, client, db) = Create();
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = true,
            RatioLimit = 0,
            SeedingTimeLimit = 120,
            InactiveSeedingTimeLimit = 30
        };
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        var key = MaintenancePersistence.Key("client", "hash", "native-limits");
        MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousRatioLimit.Should().Be(0, "observed zero is a legitimate original");
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        torrent.IsPrivate = false;
        var restore = client.Setup(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), 0, 120, 30, It.IsAny<CancellationToken>()));
        if (lostReply) restore.ThrowsAsync(new HttpRequestException("Fixture lost the restore reply."));
        else restore.ReturnsAsync(true);
        if (lostReply) await FluentActions.Awaiting(() => service.ReconcileProtectionLimitsAsync(torrent, [], default)).Should().ThrowAsync<HttpRequestException>();
        else await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousRatioLimit.Should().Be(0);
        torrent.RatioLimit = 0; torrent.SeedingTimeLimit = 120; // partial positive restore observation
        torrent.InactiveSeedingTimeLimit = 30;
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousRatioLimit.Should().BeNull();
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), 0, 120, 30, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task UnverifiedLegacyZeroReceiptIsNeverRestored()
    {
        var (service, client, db) = Create();
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = false,
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1
        };
        var key = MaintenancePersistence.Key("client", "hash", "native-limits");
        MaintenancePersistence.Write(db, key, new ProtectionObservation
        {
            AddedOn = 1,
            PreviousRatioLimit = 0,
            PreviousTimeLimit = 120,
            PreviousInactiveTimeLimit = 30
        });
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never());
        MaintenancePersistence.Read<ProtectionObservation>(db, key).NativeLimitsObserved.Should().BeFalse();
    }

    [Fact]
    public async Task NativeLimitReconciliationDoesNotOverwriteANewerReceipt()
    {
        var (service, client, db) = Create();
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = true,
            RatioLimit = 2,
            SeedingTimeLimit = 120,
            InactiveSeedingTimeLimit = 30
        };
        var key = MaintenancePersistence.Key("client", "hash", "native-limits");
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            MaintenancePersistence.Write(db, key, new ProtectionObservation
            {
                AddedOn = 1,
                PreviousRatioLimit = 7,
                PreviousTimeLimit = 90,
                PreviousInactiveTimeLimit = 30,
                NativeLimitsObserved = true
            });
            return torrent;
        });
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never());
        MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousRatioLimit.Should().Be(7);
    }

    [Fact]
    public async Task FreshTrackerRegistrationLossPreventsStaleNativeLimitClearing()
    {
        var (service, client, db) = Create();
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = true,
            RatioLimit = 2,
            SeedingTimeLimit = 120,
            InactiveSeedingTimeLimit = 30
        };
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(
            [new() { Url = "https://fixture.example/announce", Status = 4, Msg = "torrent has been deleted" }]);
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task ConfigChangeDuringTrackerReadDoesNotAdmitOldNativeLimitAction()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new();
        var (service, client, db) = Create(config);
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = true,
            RatioLimit = 2,
            SeedingTimeLimit = 120,
            InactiveSeedingTimeLimit = 30
        };
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var revised = new TorrentarrConfig(); revised.TorrentClients["client"] = new() { Disabled = true };
            config.Apply(revised, 1);
            return new List<TorrentTracker>();
        });
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task VerifiedLegacyDowngradeRestoresOnlySupportedFieldsAndKeepsUnavailableOriginal()
    {
        var (service, client, db) = Create();
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = false,
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            HasVerifiedNoInactiveSeedingTimeLimit = true
        };
        var key = MaintenancePersistence.Key("client", "hash", "native-limits");
        MaintenancePersistence.Write(db, key, new ProtectionObservation
        {
            AddedOn = 1,
            PreviousRatioLimit = 2,
            PreviousTimeLimit = 120,
            PreviousInactiveTimeLimit = 30,
            NativeLimitsObserved = true
        });
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), 2, 120, null, It.IsAny<CancellationToken>()), Times.Once());
        torrent.RatioLimit = 2; torrent.SeedingTimeLimit = 120;
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), 2, 120, null, It.IsAny<CancellationToken>()), Times.Once());
        MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousInactiveTimeLimit.Should().Be(30);
        torrent.HasVerifiedNoInactiveSeedingTimeLimit = false;
        torrent.InactiveSeedingTimeLimit = -1;
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), 2, 120, 30, It.IsAny<CancellationToken>()), Times.Once());
        torrent.InactiveSeedingTimeLimit = 30;
        await service.ReconcileProtectionLimitsAsync(torrent, [], default);
        MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousInactiveTimeLimit.Should().BeNull();
    }

    [Theory]
    [InlineData("added", false)]
    [InlineData("healthy", false)]
    [InlineData("unchanged", true)]
    [InlineData("clear-became-eligible", false)]
    [InlineData("ignored", false)]
    [InlineData("superseded", false)]
    public async Task NativeLimitActionRechecksTrackerProtectionAfterDurableClaim(string change, bool allowed)
    {
        var clear = change == "clear-became-eligible";
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Uri = "first.example", Protection = new() { MinimumSeedHours = 48 } },
                new() { Uri = "second.example", Protection = new() { MinimumSeedHours = 48 } }]
        };
        var observer = new NativeLimitClaimObserver();
        var (service, client, db) = Create(config, interceptor: observer);
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = true,
            Progress = 1,
            State = "uploading",
            Category = "media",
            Tags = "",
            Tracker = "https://first.example/announce",
            RatioLimit = clear ? 1 : -1,
            SeedingTimeLimit = clear ? 120 : -1,
            InactiveSeedingTimeLimit = clear ? 30 : -1
        };
        List<TorrentTracker> Deleted() => [new() { Url = torrent.Tracker, Status = 4, Msg = "torrent has been deleted" }];
        List<TorrentTracker> Healthy() => [new() { Url = torrent.Tracker, Status = 2 }];
        var trackers = clear ? Healthy() : Deleted();
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var key = MaintenancePersistence.Key("client", "hash", "native-limits");
        var claimed = false;
        var superseded = false;
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (claimed && change == "superseded" && !superseded)
            {
                superseded = true;
                MaintenancePersistence.Write(db, key, new ProtectionObservation
                {
                    AddedOn = 1,
                    PreviousRatioLimit = 7,
                    PreviousTimeLimit = 90,
                    PreviousInactiveTimeLimit = 30,
                    NativeLimitsObserved = true
                });
            }
            return trackers;
        });
        if (!clear)
            MaintenancePersistence.Write(db, key, new ProtectionObservation
            {
                AddedOn = 1,
                PreviousRatioLimit = 1,
                PreviousTimeLimit = 120,
                PreviousInactiveTimeLimit = 30,
                NativeLimitsObserved = true
            });
        observer.OnClaim = () =>
        {
            claimed = true;
            if (change == "added")
                trackers = [.. Deleted(), new() { Url = "https://second.example/announce", Status = 2 }];
            else if (change == "healthy") trackers = Healthy();
            else if (change == "ignored") torrent.Tags = TorrentTags.Ignored;
            else if (clear) trackers = Deleted();
        };

        await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
        claimed.Should().BeTrue();
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
        var saved = MaintenancePersistence.Read<ProtectionObservation>(db, key);
        superseded.Should().Be(change == "superseded");
        saved.PreviousRatioLimit.Should().Be(superseded ? 7 : 1);
        saved.PreviousTimeLimit.Should().Be(superseded ? 90 : 120);
        saved.PreviousInactiveTimeLimit.Should().Be(30);
    }

    private sealed class NativeLimitClaimObserver : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public Action? OnClaim { get; set; }
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (OnClaim is { } notify && command.Parameters.Cast<System.Data.Common.DbParameter>()
                .Any(parameter => parameter.Value is string value && value.Contains("\"NativeLimitAttempt\":\"", StringComparison.Ordinal)))
            {
                OnClaim = null;
                notify();
            }
            return ValueTask.FromResult(result);
        }
    }

    private static (SeedingService Service, Mock<ITorrentClient> Client, TorrentarrDbContext Db) Create(
        TorrentarrConfig? config = null, TimeProvider? clock = null,
        Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:");
        if (interceptor != null) options.AddInterceptors(interceptor);
        var db = new TorrentarrDbContext(options.Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        if (config == null)
        {
            config = new TorrentarrConfig();
            config.TorrentClients["client"] = new();
        }
        return (new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object, clock: clock), client, db);
    }

    [Theory]
    [InlineData(1, 120, true)]
    [InlineData(2, 120, false)]
    [InlineData(1, -1, false)]
    public async Task LegacyNativeTimeIsRecoveredBeforeTimeLimitsAndHnr(long addition, long nativeTime, bool allowed)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { CategorySeeding = { RemoveTorrent = 2, MaxSeedingTime = 60 } };
        var (service, client, db) = Create(config);
        using var database = db;
        var torrent = new TorrentInfo
        {
            Hash = "hash",
            ClientInstanceId = "client",
            AddedOn = 1,
            State = "uploading",
            Progress = 1,
            Ratio = 1,
            AmountLeft = 0,
            UploadSpeed = 1,
            SeedingTime = -1,
            IsPrivate = false
        };
        client.Setup(c => c.GetTorrentPropertiesAsync("hash", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentPropertiesRecord { AdditionDate = addition, SeedingTime = nativeTime, IsPrivate = false });
        client.Setup(c => c.GetTorrentTrackersAsync("hash", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        (await service.SeedingLimitsMetAsync(torrent)).Should().Be(allowed);
        (await service.HnrAllowsDeleteAsync(torrent, "fixture")).Should().Be(allowed);
        if (allowed) client.Verify(c => c.GetTorrentPropertiesAsync("hash", It.IsAny<CancellationToken>()), Times.Once);
        else torrent.SeedingTime.Should().Be(-1);
    }

    [Fact]
    public void RemovalAuthorizationDigestTracksExactPolicyInputsWithoutPersistingThem()
    {
        var first = new TorrentTracker { Url = "https://first.invalid/announce", Tier = 0, Status = 2 };
        var second = new TorrentTracker { Url = "https://second.invalid/announce", Tier = 1, Status = 2 };
        var digest = TrackerObservation.RemovalAuthorizationDigest([first, second]);
        first.NumPeers = 20;
        TrackerObservation.RemovalAuthorizationDigest([second, new TorrentTracker { Tier = -1, Status = 4 }, first]).Should().Be(digest);
        TrackerObservation.RemovalAuthorizationDigest([first]).Should().NotBe(digest);
        second.Status = 4;
        TrackerObservation.RemovalAuthorizationDigest([first, second]).Should().NotBe(digest);
        second.Status = 2; second.Msg = "registration no longer exists";
        TrackerObservation.RemovalAuthorizationDigest([first, second]).Should().NotBe(digest);
        var decision = new RemovalDecision([]) { TrackerAuthorizationDigest = digest };
        Newtonsoft.Json.JsonConvert.SerializeObject(decision).Should().NotContain(digest);
        System.Text.Json.JsonSerializer.Serialize(decision).Should().NotContain(digest);
    }

    [Fact]
    public void UnknownNativeSeedingTimeInterruptsContinuityAndNeverSubstitutesStoredCredit()
    {
        var now = DateTimeOffset.UtcNow;
        var torrent = new TorrentInfo { AddedOn = 1, CompletionOn = 2, Progress = 1, State = "uploading", SeedingTime = 5000 };
        var prior = new ProtectionObservation
        {
            AddedOn = 1,
            CompletionOn = 2,
            EverSeeded = true,
            EverSeededOrTransferred = true,
            LastObserved = now.AddSeconds(-10),
            EligibleSince = now.AddMinutes(-60),
            MaximumDownloadPercent = 100
        };
        var policy = new TrackerProtectionConfig { Enabled = true, CompletionMode = "time", MinimumSeedHours = 1 };
        torrent.SeedingTime = -1;
        TrackerProtectionEvaluator.Observe(prior, torrent, true, now, TimeSpan.FromMinutes(2));
        prior.EligibleSince.Should().BeNull();
        var unknown = TrackerProtectionEvaluator.Evaluate(torrent, policy, prior, now, true);
        unknown.ObservedSeedSeconds.Should().Be(-1);
        unknown.State.Should().NotBe("eligible");
        torrent.SeedingTime = 5030;
        TrackerProtectionEvaluator.Observe(prior, torrent, true, now.AddSeconds(30), TimeSpan.FromMinutes(2));
        TrackerProtectionEvaluator.Evaluate(torrent, policy, prior, now.AddSeconds(30), true).ObservedSeedSeconds.Should().Be(5030);
        torrent.SeedingTime = 10;
        TrackerProtectionEvaluator.Observe(prior, torrent, true, now.AddSeconds(60), TimeSpan.FromMinutes(2));
        var lower = TrackerProtectionEvaluator.Evaluate(torrent, policy, prior, now.AddSeconds(60), true);
        lower.ObservedSeedSeconds.Should().Be(10);
        lower.State.Should().Be("protected");
        prior.EverSeeded.Should().BeTrue();
    }

    [Fact]
    public void PolicyChangeAndRestartNeverResetNativeSeedTimeOrPersistItsValue()
    {
        var config = new TorrentarrConfig();
        var rule = new TrackerConfig
        {
            Uri = "https://example.invalid",
            Protection = new()
            {
                Enabled = true,
                CompletionMode = "time",
                MinimumSeedHours = 192,
                AdditionalSeedHours = 7,
                AccountingGraceMinutes = 1
            }
        };
        config.TorrentClients["client"] = new() { Trackers = [rule] };
        var clock = new TestClock();
        var (service, client, db) = Create(config, clock);
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "native-counter",
            AddedOn = 1,
            CompletionOn = 2,
            State = "uploading",
            Progress = 1,
            Ratio = .1,
            SeedingTime = 40 * 86400,
            IsPrivate = true
        };
        List<TorrentTracker> trackers = [new() { Url = "https://example.invalid/announce", Status = 2 }];
        var first = service.GetProtectionDecisions(torrent, trackers, observe: true).Single();
        first.ObservedSeedSeconds.Should().Be(torrent.SeedingTime);
        first.RemainingSeedSeconds.Should().Be(0);
        first.State.Should().Be("protected", "fresh accounting grace is still required");
        clock.Advance(TimeSpan.FromMinutes(1));
        service.GetProtectionDecisions(torrent, trackers, observe: true).Single().State.Should().Be("eligible");
        rule.Protection!.AdditionalSeedHours = 6;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var restarted = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object, clock: clock);
        clock.Advance(TimeSpan.FromSeconds(1));
        var reconfigured = restarted.GetProtectionDecisions(torrent, trackers, observe: true).Single();
        reconfigured.ObservedSeedSeconds.Should().Be(40 * 86400);
        reconfigured.State.Should().Be("protected", "the current policy starts a separate accounting grace, not a local seed counter");
        clock.Advance(TimeSpan.FromMinutes(1));
        restarted.GetProtectionDecisions(torrent, trackers, observe: true).Single().State.Should().Be("eligible");
        torrent.SeedingTime = -1;
        var unknown = restarted.GetProtectionDecisions(torrent, trackers, observe: true).Single();
        unknown.ObservedSeedSeconds.Should().Be(-1);
        unknown.State.Should().Be("unknown");
        foreach (var row in db.MaintenanceState.AsNoTracking().Where(row => row.Key.Contains("|protection:")))
            row.Data.Should().NotContain("SeedSeconds").And.NotContain("\"ClientRatio\":").And.NotContain("3456000");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FirstCheckingObservationWithCompletionNeverWaivesHnrAndPersistsPeak(double progress)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Uri = "tracker.example", Protection = new()
            { Enabled = true, CompletionMode = "time", MinimumSeedHours = 1, DownloadThresholdPercent = 10 } }]
        };
        var (service, client, db) = Create(config);
        using var database = db;
        var torrent = new TorrentInfo
        {
            Hash = "hash",
            ClientInstanceId = "client",
            AddedOn = 1,
            CompletionOn = 2,
            State = "checkingUP",
            Progress = progress,
            Ratio = 0,
            SeedingTime = 5000,
            IsPrivate = true
        };
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        var initial = service.GetProtectionDecisions(torrent, trackers).Should().ContainSingle().Which;
        initial.State.Should().Be("protected");
        initial.ObservedSeedSeconds.Should().Be(5000);
        service.GetProtectionDecisions(torrent, trackers, observe: true).Should().ContainSingle().Which.State.Should().Be("protected");
        var saved = MaintenancePersistence.Read<ProtectionObservation>(db, MaintenancePersistence.Key("client", torrent.Hash, "protection-progress"));
        saved.MaximumDownloadPercent.Should().Be(100);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var restarted = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        torrent.CompletionOn = 0;
        torrent.Progress = 0;
        restarted.GetProtectionDecisions(torrent, trackers).Should().ContainSingle().Which.State.Should().Be("protected");
        restarted.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
    }

    [Theory]
    [InlineData(.05, 40, false)]
    [InlineData(.05, 40, true)]
    [InlineData(1, 100, true)]
    public void HistoricalThresholdEvidenceSurvivesWithoutLocalSeedingCounters(double progress, double historicalPercent, bool observe)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { Trackers = [new() { Uri = "tracker.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 } }] };
        var (service, _, db) = Create(config);
        using var database = db;
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", "hash", "protection:tracker.example:old-policy"),
            new ProtectionObservation
            {
                AddedOn = 1,
                CompletionOn = progress == 1 ? 2 : 0,
                MaximumDownloadPercent = historicalPercent,
                EverSeeded = true,
                EverSeededOrTransferred = true,
                EligibleSince = DateTimeOffset.UnixEpoch.AddHours(1)
            });
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            CompletionOn = progress == 1 ? 2 : 0,
            Progress = progress,
            SeedingTime = 300000,
            Ratio = 100,
            State = "stalledUP",
            IsPrivate = true
        };
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        var decision = service.GetProtectionDecisions(torrent, trackers, observe: observe).Should().ContainSingle().Subject;
        decision.State.Should().Be("protected");
        decision.ObservedSeedSeconds.Should().Be(300000);
        service.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        var peak = MaintenancePersistence.Read<ProtectionObservation>(db, MaintenancePersistence.Key("client", "hash", "protection-progress"));
        if (observe) peak.MaximumDownloadPercent.Should().Be(historicalPercent);
    }

    [Fact]
    public void ReaddedTorrentDoesNotInheritAnOlderIncarnationsThreshold()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { Trackers = [new() { Uri = "tracker.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 } }] };
        var (service, _, db) = Create(config);
        using var database = db;
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", "hash", "protection-progress"),
            new ProtectionObservation { AddedOn = 1, MaximumDownloadPercent = 100 });
        var torrent = new TorrentInfo { ClientInstanceId = "client", Hash = "hash", AddedOn = 2, Progress = .05, IsPrivate = true };
        service.HnrAllowsDelete(torrent, [new() { Url = "https://tracker.example/announce", Status = 2 }]).Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ModernGraceRequiresFreshDistinctObservations(int minutes)
    {
        var config = new TorrentarrConfig
        {
            TorrentClients = new() { ["client"] = new() },
            Trackers = [new()
            {
                ClientIds = ["client"], Uri = "tracker.example",
                Protection = new() { AllowClientRatioClearance = true, AccountingGraceMinutes = minutes }
            }]
        };
        var clock = new TestClock();
        var (service, _, db) = Create(config, clock);
        using var database = db;
        var torrent = new TorrentInfo { ClientInstanceId = "client", Hash = "hash", AddedOn = 1, Progress = 1, Ratio = 2 };
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];

        service.GetProtectionDecisions(torrent, trackers, observe: true);
        clock.Advance(TimeSpan.FromHours(2));
        service.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        service.GetProtectionDecisions(torrent, trackers, observe: true);
        service.GetProtectionDecisions(torrent, trackers, observe: true);
        service.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        clock.Advance(TimeSpan.FromMinutes(1));
        service.GetProtectionDecisions(torrent, trackers, observe: true);
        service.HnrAllowsDelete(torrent, trackers).Should().BeTrue();
    }

    [Fact]
    public async Task UnhealthyTrackerAtDeadlineRestartsGraceBeforeRemovalIsEligible()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new()
            {
                Uri = "https://tracker.example/announce",
                Protection = new()
                {
                    CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 2,
                    MinimumSeedHours = 10 / 3600d, AdditionalSeedHours = 0,
                    AccountingGraceMinutes = 1, FulfillmentHours = 12 / 3600d, DeadlineStart = "completed"
                }
            }]
        };
        var clock = new TestClock();
        var (service, client, db) = Create(config, clock);
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            Progress = 1,
            CompletionOn = clock.GetUtcNow().ToUnixTimeSeconds(),
            State = "uploading",
            IsPrivate = true,
            Ratio = 2
        };
        var tracker = new TorrentTracker { Url = "https://tracker.example/announce", Status = 2 };
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([tracker]);

        async Task<ProtectionDecision> Observe(int elapsedSeconds, int status, bool allowed)
        {
            clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));
            torrent.SeedingTime += elapsedSeconds;
            tracker.Status = status;
            var decision = service.GetProtectionDecisions(torrent, [tracker], observe: true).Should().ContainSingle().Subject;
            (await service.HnrAllowsDeleteAsync(torrent, "maintenance preview")).Should().Be(allowed);
            return decision;
        }

        await Observe(0, 2, false);
        (await Observe(10, 2, false)).ObservedSeedSeconds.Should().Be(10);
        var expired = await Observe(2, 4, false);
        expired.State.Should().Be("unknown");
        expired.DeadlineMissed.Should().BeTrue();
        (await Observe(2, 2, false)).ObservedSeedSeconds.Should().Be(14);
        await Observe(59, 2, false);
        await Observe(1, 2, true);
        await Observe(1, 4, false);
        client.Verify(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Exactly(7));
        client.VerifyGet(c => c.Identity, Times.AtLeastOnce());
        client.VerifyNoOtherCalls();
    }

    [Fact]
    public void ShortScanIntervalKeepsNativeCounterAcrossBudgetedSweepsAndLongGaps()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { TorrentScanIntervalSeconds = 15 };
        config.Trackers = [new() { ClientIds = ["client"], Uri = "tracker.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 } }];
        var clock = new TestClock();
        var (service, _, db) = Create(config, clock);
        using var database = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            CompletionOn = 2,
            Progress = 1,
            SeedingTime = 1000,
            State = "stalledUP",
            IsPrivate = true
        };
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        service.GetProtectionDecisions(torrent, trackers, observe: true);
        clock.Advance(TimeSpan.FromSeconds(70)); torrent.SeedingTime += 70;
        service.GetProtectionDecisions(torrent, trackers, observe: true).Single().ObservedSeedSeconds.Should().Be(torrent.SeedingTime);
        clock.Advance(TimeSpan.FromMinutes(4)); torrent.SeedingTime += 240;
        service.GetProtectionDecisions(torrent, trackers, observe: true).Single().ObservedSeedSeconds.Should().Be(torrent.SeedingTime);
        service.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    [Theory]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false)]
    [InlineData(false, false, true, false, false, false)]
    [InlineData(false, false, false, true, false, false)]
    [InlineData(false, false, false, false, true, false)]
    [InlineData(true, false, false, false, true, false)]
    [InlineData(false, false, false, true, true, false)]
    [InlineData(false, false, false, false, true, true)]
    public async Task ProtectedLimits_ClearAndRestoreOnlyOwnedLimits(bool userChanged, bool revisedWhileProtected,
        bool clearRejected, bool restoreRejected, bool removeRule, bool replaced)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Uri = "tracker.example", Protection = new() {
            MinimumSeedHours = 48, AllowClientRatioClearance = true, AccountingGraceMinutes = 0, AdditionalSeedHours = 0
        } }]
        };
        var (service, client, db) = Create(config);
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            Progress = 1,
            IsPrivate = !removeRule,
            Ratio = 0,
            RatioLimit = 1,
            SeedingTimeLimit = 60,
            InactiveSeedingTimeLimit = 30
        };
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        var clearCalls = 0;
        client.Setup(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == "hash"), -1, -1, -1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => !clearRejected || ++clearCalls > 1);
        if (clearRejected)
            await FluentActions.Awaiting(() => service.ReconcileProtectionLimitsAsync(torrent, trackers, default)).Should().ThrowAsync<IOException>();
        else await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
        client.Verify(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == "hash"), -1, -1, -1, It.IsAny<CancellationToken>()), Times.Once);
        if (clearRejected)
        {
            torrent.RatioLimit.Should().Be(1);
            await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
            clearCalls.Should().Be(2);
        }
        if (revisedWhileProtected)
        {
            torrent.RatioLimit = 2; torrent.SeedingTimeLimit = 120; torrent.InactiveSeedingTimeLimit = 45;
            await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
        }
        var ratio = revisedWhileProtected ? 2 : 1;
        var seedTime = revisedWhileProtected ? 120 : 60;
        var inactiveTime = revisedWhileProtected ? 45 : 30;
        var restoreCalls = 0;
        client.Setup(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == "hash"), ratio, seedTime, inactiveTime, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (restoreRejected && ++restoreCalls <= 1) return false;
                // This fixture simulates a later client inventory observing the restored values.
                torrent.RatioLimit = ratio; torrent.SeedingTimeLimit = seedTime; torrent.InactiveSeedingTimeLimit = inactiveTime;
                return true;
            });
        torrent.Ratio = 1;
        torrent.RatioLimit = userChanged ? 2 : -1;
        torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        if (removeRule)
        {
            var updated = new TorrentarrConfig();
            updated.TorrentClients["client"] = new();
            config.Apply(updated, 1);
            if (replaced) torrent.AddedOn++;
        }
        if (restoreRejected)
        {
            if (!removeRule) await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
            await FluentActions.Awaiting(() => service.ReconcileProtectionLimitsAsync(torrent, trackers, default)).Should().ThrowAsync<IOException>();
        }
        else
        {
            await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
            if (!removeRule) await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
        }
        var restore = !userChanged && !replaced;
        client.Verify(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == "hash"), ratio, seedTime, inactiveTime, It.IsAny<CancellationToken>()), restore ? Times.Once() : Times.Never());
        if (restoreRejected)
        {
            var key = MaintenancePersistence.Key("client", "hash", "native-limits");
            MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousRatioLimit.Should().Be(ratio);
            await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
            restoreCalls.Should().Be(2);
            MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousRatioLimit.Should().Be(ratio, "accepted is not yet a verified observation");
            await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
            MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousRatioLimit.Should().BeNull();
        }
        // A completed restore (or a user edit) releases ownership and cannot be replayed.
        await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);
        client.Verify(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == "hash"), ratio, seedTime, inactiveTime, It.IsAny<CancellationToken>()), restore ? Times.Exactly(restoreRejected ? 2 : 1) : Times.Never());
    }

    [Fact]
    public async Task UnmatchedPrivateTorrent_ClearsNativeLimitsWithoutConfiguredProtection()
    {
        var (service, client, db) = Create();
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            Progress = 1,
            IsPrivate = true,
            RatioLimit = 1,
            SeedingTimeLimit = 60,
            InactiveSeedingTimeLimit = 30
        };
        List<TorrentTracker> trackers = [new() { Url = "https://unknown.example/announce", Status = 2 }];
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);

        await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);

        client.Verify(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == "hash"), -1, -1, -1, It.IsAny<CancellationToken>()), Times.Once);
        var state = MaintenancePersistence.Read<ProtectionObservation>(
            db, MaintenancePersistence.Key("client", "hash", "native-limits"));
        state.PreviousRatioLimit.Should().Be(1);
        state.PreviousTimeLimit.Should().Be(60);
        state.PreviousInactiveTimeLimit.Should().Be(30);
    }

    [Fact]
    public async Task PublicTorrentWithoutProtection_DoesNotTouchNativeLimits()
    {
        var (service, client, _) = Create();
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            Progress = 1,
            IsPrivate = false,
            RatioLimit = 1,
            SeedingTimeLimit = 60,
            InactiveSeedingTimeLimit = 30
        };

        await service.ReconcileProtectionLimitsAsync(torrent, [], default);

        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.SetShareLimitsAsync(It.IsAny<string>(), It.IsAny<double>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReAddedTorrent_ReplacesSavedStateAndClearsFreshNativeLimits()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Uri = "tracker.example", Protection = new() { MinimumSeedHours = 48 } }]
        };
        var (service, client, db) = Create(config);
        var key = MaintenancePersistence.Key("client", "hash", "native-limits");
        MaintenancePersistence.Write(db, key, new ProtectionObservation
        {
            AddedOn = 1,
            PreviousRatioLimit = 9,
            PreviousTimeLimit = 900,
            PreviousInactiveTimeLimit = 90
        });
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 2,
            Progress = 1,
            IsPrivate = true,
            Ratio = 0,
            RatioLimit = 1,
            SeedingTimeLimit = 60,
            InactiveSeedingTimeLimit = 30
        };
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);

        await service.ReconcileProtectionLimitsAsync(torrent, trackers, default);

        client.Verify(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == "hash"), -1, -1, -1, It.IsAny<CancellationToken>()), Times.Once);
        var state = MaintenancePersistence.Read<ProtectionObservation>(db, key);
        state.AddedOn.Should().Be(2);
        state.PreviousRatioLimit.Should().Be(1);
        state.PreviousTimeLimit.Should().Be(60);
        state.PreviousInactiveTimeLimit.Should().Be(30);
    }

    [Fact]
    public async Task ApplySeedingLimits_LeavesNativeLimitsToTheInspector()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            Trackers = [new() { Uri = "tracker.example", Protection = new() { MinimumSeedHours = 48 } }]
        };
        var (service, client, _) = Create(config);
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            Category = "movies",
            AddedOn = 1,
            Progress = 1,
            IsPrivate = true,
            Ratio = 0,
            RatioLimit = 1,
            SeedingTimeLimit = 60,
            InactiveSeedingTimeLimit = 30
        };
        client.Setup(c => c.GetTorrentTrackersAsync("hash", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);

        await service.ApplySeedingLimitsAsync(torrent);

        client.Verify(c => c.GetTorrentTrackersAsync("hash", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == "hash"), -1, -1, -1, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplySeedingLimits_DoesNotChangeNativeLimitsForPublicTorrents(bool categoryProtection)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            CategorySeeding = { Protection = new() { Enabled = categoryProtection, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 1 }, }
        };
        var (service, client, db) = Create(config);
        await using var context = db;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            Category = "movies",
            AddedOn = 1,
            Progress = 1,
            Ratio = 2,
            RatioLimit = 1,
            SeedingTimeLimit = 60
        };
        client.Setup(c => c.GetTorrentPropertiesAsync("hash", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentPropertiesRecord { IsPrivate = false, AdditionDate = torrent.AddedOn });
        client.Setup(c => c.GetTorrentTrackersAsync("hash", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);

        await service.ApplySeedingLimitsAsync(torrent);

        torrent.IsPrivate.Should().BeFalse();
        client.Verify(c => c.GetTorrentTrackersAsync("hash", It.IsAny<CancellationToken>()), categoryProtection ? Times.Once() : Times.Never());
        client.Verify(c => c.SetShareLimitsAsync("hash", -1, -1, It.IsAny<CancellationToken>()), Times.Never());
        torrent.RatioLimit.Should().Be(1);
    }
}

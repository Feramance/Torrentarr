using System.Collections.Generic;
using FluentAssertions;
using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

/// <summary>
/// Pure-logic tests for SeedingService (no live qBit needed).
/// Covers tracker matching, unified protection decisions, and ordinary seeding limits.
/// </summary>
public class SeedingServiceTests
{
    private static SeedingService CreateService(TorrentarrConfig? config = null, StalledUploadTracker? stalled = null,
        TorrentInfo? observed = null, List<TorrentTracker>? trackerResponses = null)
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var dbContext = new TorrentarrDbContext(options);
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(observed == null ? [] : [observed]);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(trackerResponses ?? [new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns(client.Object);
        return new SeedingService(NullLogger<SeedingService>.Instance, dbContext, config ?? new TorrentarrConfig(), registry.Object, stalled);

    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(80, false)]
    public void FullSelectionRemainingBytesPreserveTriggeredProtectionWithoutCountingExcludedFiles(long size, bool expected)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Host = "fixture",
            ManagedCategories = ["movies"],
            CategorySeeding = new() { Protection = new() { Enabled = true, DownloadThresholdPercent = 10 } },
            Trackers = [new() { Uri = "https://tracker.example/announce", Protection = new() { DownloadThresholdPercent = 10 } }]
        };
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "fixture",
            Category = "movies",
            AddedOn = 1,
            EndpointBinding = new string('A', 64),
            IsPrivate = true,
            Progress = .05,
            TotalSize = 100,
            Size = size,
            AmountLeft = 80,
            State = "stalledDL",
            Ratio = 0,
            SeedingTime = 0,
            CompletionOn = -1
        };
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 2 } };
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, Mock.Of<ITorrentClientRegistry>());
        service.GetProtectionDecisions(torrent, trackers, observe: true).Should().ContainSingle().Which.HnrObligationTriggered.Should().Be(expected);
        torrent.AmountLeft = size == 100 ? 95 : 76;
        service.GetProtectionDecisions(torrent, trackers).Should().ContainSingle().Which.HnrObligationTriggered.Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedTrackerAdditionCannotRepeatDuringMaintenanceOrResolveItemBeforeFreshRecovery(bool refused)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients.Clear();
        config.TorrentClients["client"] = new()
        {
            Host = "fixture",
            ManagedCategories = ["movies"],
            Trackers = [new() { Uri = "https://tracker.example/announce", AddTrackerIfMissing = true }]
        };
        config.ArrInstances["Radarr"] = new() { Type = "radarr", Category = "movies" };
        TorrentInfo Item(string hash) => new()
        {
            ClientInstanceId = "client",
            Hash = hash,
            Category = "movies",
            AddedOn = 1,
            State = "checkingDL",
            IsPrivate = false,
            Progress = .5,
            Tags = "",
            EndpointBinding = new string('A', 64)
        };
        var bad = Item("bad"); var good = Item("good");
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([bad, good]);
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) => hash == bad.Hash ? bad : good);
        var present = new HashSet<string>();
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) => present.Contains(hash)
            ? [new TorrentTracker { Url = "https://tracker.example/announce", Status = 2 }] : []);
        var first = true;
        client.Setup(c => c.AddTrackersAsync(It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, List<string> _, CancellationToken _) =>
        {
            if (hash == bad.Hash && first)
            {
                if (refused) FailureObservation.Record(FailureDiagnostics.Create("qBittorrent", "addTrackers", "http-rejected", 400));
                return false;
            }
            present.Add(hash); return true;
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var issues = new Mock<IOperationalIssueReporter>();
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding, issues: issues.Object);
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("movies")).Should().ThrowAsync<AggregateException>();
        client.Verify(c => c.AddTrackersAsync(bad.Hash, It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.AddTrackersAsync(good.Hash, It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == bad.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == bad.Hash), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == good.Hash), It.IsAny<CancellationToken>()), Times.Once);
        first = false;
        if (!refused) present.Add(bad.Hash); // A later native observation proves the unknown prior request took effect.
        await processor.ProcessTorrentsAsync("movies");
        client.Verify(c => c.AddTrackersAsync(bad.Hash, It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), refused ? Times.Exactly(2) : Times.Once());
        client.Verify(c => c.AddTrackersAsync(good.Hash, It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == bad.Hash), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RatePolicyRequiresTrackerEvidenceOnlyWhenAnOverrideCanChangeTheLimit(bool overrideRate)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            CategorySeeding = new() { UploadRateLimitPerTorrent = 100 },
            Trackers = [new() { Uri = "tracker.example", UploadRateLimit = overrideRate ? 500 : null }]
        };
        var torrent = new TorrentInfo { ClientInstanceId = "client", Category = "movies", Hash = "fixture", AddedOn = 1, IsPrivate = false };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync("fixture", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var unavailable = true;
        var problem = new IOException("Tracker inventory unavailable");
        client.Setup(c => c.GetTorrentTrackersAsync("fixture", It.IsAny<CancellationToken>())).Returns(() => unavailable
            ? Task.FromException<List<TorrentTracker>>(problem) : Task.FromResult(new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 2 } }));
        client.Setup(c => c.SetUploadLimitAsync("fixture", It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        if (overrideRate)
        {
            (await FluentActions.Awaiting(() => service.ApplySeedingLimitsAsync(torrent)).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(problem);
            client.Verify(c => c.SetUploadLimitAsync("fixture", It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        else await service.ApplySeedingLimitsAsync(torrent);
        unavailable = false;
        await service.ApplySeedingLimitsAsync(torrent);
        client.Verify(c => c.SetUploadLimitAsync("fixture", (overrideRate ? 500 : 100) * 1024L, It.IsAny<CancellationToken>()), Times.Exactly(overrideRate ? 1 : 2));
    }

    [Theory]
    [InlineData("before-download", false)]
    [InlineData("between-rates", false)]
    [InlineData("between-rates", true)]
    [InlineData("no-match", false)]
    [InlineData("no-overrides", false)]
    [InlineData("newly-applicable", false)]
    public async Task RatePolicyUsesFreshTrackerEvidenceForEveryApplicableMutation(string change, bool firstFailed)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var config = new TorrentarrConfig();
        var overrides = change != "no-overrides";
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            CategorySeeding = new() { DownloadRateLimitPerTorrent = change == "newly-applicable" ? -1 : 100, UploadRateLimitPerTorrent = 200 },
            Trackers = [new() { Uri = "first.example", DownloadRateLimit = overrides ? 500 : null, UploadRateLimit = overrides ? 600 : null },
                new() { Uri = "second.example", DownloadRateLimit = overrides ? 700 : null, UploadRateLimit = overrides ? 800 : null }]
        };
        var torrent = new TorrentInfo { ClientInstanceId = "client", Category = "movies", Hash = "fixture", AddedOn = 1, IsPrivate = false };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var host = change == "newly-applicable" ? "unmatched.example" : "first.example";
        var targets = 0;
        client.Setup(c => c.GetTorrentAsync("fixture", It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (++targets == 1 && change is "before-download" or "newly-applicable") host = "second.example";
            if (targets == 1 && change == "no-match") host = "unmatched.example";
            return torrent;
        });
        client.Setup(c => c.GetTorrentTrackersAsync("fixture", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new() { Url = $"https://{host}/announce", Status = 2 }]);
        var failure = new IOException("Synthetic configured download limit refused");
        var download = new List<long>();
        var upload = new List<long>();
        client.Setup(c => c.SetDownloadLimitAsync("fixture", It.IsAny<long>(), It.IsAny<CancellationToken>())).Returns((string _, long rate, CancellationToken _) =>
        {
            download.Add(rate);
            if (change == "between-rates") host = "second.example";
            return firstFailed ? Task.FromException<bool>(failure) : Task.FromResult(true);
        });
        client.Setup(c => c.SetUploadLimitAsync("fixture", It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync((string _, long rate, CancellationToken _) =>
        { upload.Add(rate); return true; });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        if (firstFailed)
            (await FluentActions.Awaiting(() => service.ApplySeedingLimitsAsync(torrent)).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        else await service.ApplySeedingLimitsAsync(torrent);
        download.Should().Equal((change is "before-download" or "newly-applicable" ? 700 : change is "no-match" or "no-overrides" ? 100 : 500) * 1024L);
        upload.Should().Equal((change is "before-download" or "between-rates" or "newly-applicable" ? 800 : change is "no-match" or "no-overrides" ? 200 : 600) * 1024L);
        client.Verify(c => c.GetTorrentTrackersAsync("fixture", It.IsAny<CancellationToken>()), Times.Exactly(overrides ? 3 : 1));
    }

    [Theory]
    [InlineData("unknown", false)]
    [InlineData("unknown", true)]
    [InlineData("changed", false)]
    [InlineData("changed", true)]
    public async Task RatePolicyDoesNotDispatchWhenLateTrackerProofFails(string outcome, bool firstFailed)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            CategorySeeding = new() { DownloadRateLimitPerTorrent = 100, UploadRateLimitPerTorrent = 200 },
            Trackers = [new() { Uri = "first.example", DownloadRateLimit = 500, UploadRateLimit = 600 }]
        };
        TorrentInfo Item(string host) => new() { ClientInstanceId = "client", Category = "movies", Hash = "fixture", AddedOn = 1, IsPrivate = false, Tracker = host };
        var torrent = Item("first.example");
        var host = torrent.Tracker;
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync("fixture", It.IsAny<CancellationToken>())).ReturnsAsync(() => Item(host));
        var readFailure = new IOException("Synthetic tracker read unavailable");
        var reads = 0;
        client.Setup(c => c.GetTorrentTrackersAsync("fixture", It.IsAny<CancellationToken>())).Returns(() =>
        {
            if (++reads == 3)
            {
                if (outcome == "unknown") return Task.FromException<List<TorrentTracker>>(readFailure);
                host = "second.example";
            }
            return Task.FromResult(new List<TorrentTracker> { new() { Url = "https://first.example/announce", Status = 2 } });
        });
        var firstFailure = new IOException("Synthetic configured download limit refused");
        client.Setup(c => c.SetDownloadLimitAsync("fixture", 500 * 1024L, It.IsAny<CancellationToken>()))
            .Returns(() => firstFailed ? Task.FromException<bool>(firstFailure) : Task.FromResult(true));
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        if (firstFailed)
        {
            var failure = (await FluentActions.Awaiting(() => service.ApplySeedingLimitsAsync(torrent)).Should().ThrowAsync<AggregateException>()).Which;
            failure.Flatten().InnerExceptions.Should().Contain(firstFailure);
            if (outcome == "unknown") failure.Flatten().InnerExceptions.Should().Contain(readFailure);
            else TorrentProcessingDeferredException.ClientIdsFrom(failure).Should().Equal("client");
        }
        else if (outcome == "unknown")
            (await FluentActions.Awaiting(() => service.ApplySeedingLimitsAsync(torrent)).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(readFailure);
        else await FluentActions.Awaiting(() => service.ApplySeedingLimitsAsync(torrent)).Should().ThrowAsync<ConfigurationBusyException>();
        client.Verify(c => c.SetDownloadLimitAsync("fixture", 500 * 1024L, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.SetUploadLimitAsync("fixture", It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("download", false)]
    [InlineData("download", true)]
    [InlineData("upload", false)]
    [InlineData("upload", true)]
    public async Task ConfiguredRateLimitFailureBlocksItemAndCategoryRecoveryUntilAccepted(string direction, bool throws)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients.Clear();
        config.TorrentClients["client"] = new()
        {
            Host = "fixture",
            ManagedCategories = ["movies"],
            CategorySeeding = new() { DownloadRateLimitPerTorrent = 1, UploadRateLimitPerTorrent = 2 }
        };
        config.ArrInstances["Radarr"] = new() { Type = "radarr", Category = "movies" };
        var torrent = new TorrentInfo { ClientInstanceId = "client", Hash = "fixture", Category = "movies", AddedOn = 1, State = "checkingDL", IsPrivate = false, Progress = .5 };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync("fixture", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync("fixture", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var problem = new IOException("Synthetic rate limit failure");
        var failed = true;
        Task<bool> Result(string rate) => failed && direction == rate
            ? throws ? Task.FromException<bool>(problem) : Task.FromResult(false)
            : Task.FromResult(true);
        client.Setup(c => c.SetDownloadLimitAsync("fixture", 1024, It.IsAny<CancellationToken>())).Returns(() => Result("download"));
        client.Setup(c => c.SetUploadLimitAsync("fixture", 2048, It.IsAny<CancellationToken>())).Returns(() => Result("upload"));
        var issues = new Mock<IOperationalIssueReporter>();
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: service, issues: issues.Object);
        var error = (await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("movies")).Should().ThrowAsync<AggregateException>()).Which;
        if (throws) error.Flatten().InnerExceptions.Should().Contain(problem);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == "fixture"), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == "movies"), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.SetDownloadLimitAsync("fixture", 1024, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.SetUploadLimitAsync("fixture", 2048, It.IsAny<CancellationToken>()), Times.Once);
        failed = false;
        await processor.ProcessTorrentsAsync("movies");
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == "fixture"), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == "movies"), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.SetDownloadLimitAsync("fixture", 1024, It.IsAny<CancellationToken>()), Times.Exactly(2));
        client.Verify(c => c.SetUploadLimitAsync("fixture", 2048, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData("retired", false)]
    [InlineData("retired", true)]
    [InlineData("config", false)]
    [InlineData("config", true)]
    [InlineData("both-errors", true)]
    [InlineData("cancel", false)]
    [InlineData("unsent", false)]
    public async Task RateLimitRetirementAndConfigurationDeferralPreserveActualPriorFailure(string outcome, bool firstFailed)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            CategorySeeding = new() { DownloadRateLimitPerTorrent = 1, UploadRateLimitPerTorrent = 2 }
        };
        var torrent = new TorrentInfo { ClientInstanceId = "client", Category = "movies", Hash = "fixture", AddedOn = 1, IsPrivate = false };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync("fixture", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        var original = new IOException("Synthetic first rate failure");
        Exception next = outcome switch
        {
            "retired" => new RetiredTorrentClientException(),
            "config" => new ConfigurationBusyException("configuration deferred"),
            "cancel" => new OperationCanceledException(),
            "unsent" => new MutationNotDispatchedException("configuration changed before dispatch"),
            _ => new IOException("Synthetic second rate failure")
        };
        client.Setup(c => c.SetDownloadLimitAsync("fixture", 1024, It.IsAny<CancellationToken>())).ThrowsAsync(firstFailed ? original : next);
        client.Setup(c => c.SetUploadLimitAsync("fixture", 2048, It.IsAny<CancellationToken>())).ThrowsAsync(next);
        if (firstFailed)
        {
            var failure = (await FluentActions.Awaiting(() => service.ApplySeedingLimitsAsync(torrent)).Should().ThrowAsync<AggregateException>()).Which;
            failure.Flatten().InnerExceptions.Should().Contain(original);
            if (outcome == "both-errors") failure.Flatten().InnerExceptions.Should().Contain(next);
            else
            {
                TorrentProcessingDeferredException.ClientIdsFrom(failure).Should().Equal("client");
                TorrentProcessingDeferredException.ClientIdsFrom(failure, retiredOnly: true).Should().Equal(outcome == "retired" ? ["client"] : Array.Empty<string>());
            }
        }
        else
            (await FluentActions.Awaiting(() => service.ApplySeedingLimitsAsync(torrent)).Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(next);
        client.Verify(c => c.SetDownloadLimitAsync("fixture", 1024, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.SetUploadLimitAsync("fixture", 2048, It.IsAny<CancellationToken>()), firstFailed ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SeedingMaintenanceDefersRetiredLeaseButContinuesHealthyClients(bool removal, bool realFailure)
    {
        const string category = "movies";
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        foreach (var id in new[] { "retired", "healthy", "failed" })
            config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = [category] };
        var transport = new Mock<ITorrentClient>();
        using var old = new RegisteredTorrentClient(transport.Object);
        // Retirement during the inventory read: the successful raw response belongs to a now-retired lease.
        transport.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                old.Dispose();
                return new List<TorrentInfo> { new() { Hash = "stale", Category = category, State = "uploading", Progress = 1, AddedOn = 1 } };
            });
        var healthy = new Mock<ITorrentClient>();
        healthy.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var failed = new Mock<ITorrentClient>();
        var problem = new IOException("Synthetic genuine inventory failure.");
        failed.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(problem);
        var clients = new Dictionary<string, ITorrentClient> { ["retired"] = old, ["healthy"] = healthy.Object };
        if (realFailure) clients["failed"] = failed.Object;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(clients);
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns((string id) => clients.GetValueOrDefault(id));
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        if (removal)
        {
            var result = await service.RemoveCompletedTorrentsAsync(category);
            result.DeferredClients.Should().Equal("retired");
            result.TorrentsRemoved.Should().Be(0);
            result.Errors.Should().HaveCount(realFailure ? 1 : 0);
            if (realFailure) result.Errors[0].Should().StartWith("failed:");
        }
        else if (realFailure)
        {
            var aggregate = (await FluentActions.Awaiting(() => service.UpdateSeedingTagsAsync(category)).Should().ThrowAsync<AggregateException>()).Which;
            aggregate.Flatten().InnerExceptions.Should().Contain(problem);
            aggregate.Flatten().InnerExceptions.OfType<TorrentProcessingDeferredException>().Should().ContainSingle()
                .Which.ClientIds.Should().Equal("retired");
        }
        else
            (await FluentActions.Awaiting(() => service.UpdateSeedingTagsAsync(category)).Should().ThrowAsync<TorrentProcessingDeferredException>())
                .Which.ClientIds.Should().Equal("retired");
        healthy.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        transport.Verify(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        transport.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        transport.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrackerActionsNeverMutateOnTimeoutAndWorkerReportsTheFailure(bool workerPass)
    {
        var (service, client, database) = SetupTrackerInventoryRace();
        using var db = database;
        var timeout = new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "read torrent trackers", "timeout"));
        client.Setup(c => c.GetTorrentTrackersAsync("first", It.IsAny<CancellationToken>())).ThrowsAsync(timeout);
        using var pass = workerPass ? new QBittorrentClient.TrackerReadPass() : null;
        var torrent = new TorrentInfo { QBitInstanceName = "client", Hash = "first", Category = "movies", Progress = 0.5 };
        if (workerPass)
            (await FluentActions.Awaiting(() => service.ApplyTrackerActionsForTorrentAsync(torrent)).Should().ThrowAsync<HttpRequestException>())
                .Which.Should().BeSameAs(timeout);
        else
            await service.ApplyTrackerActionsForTorrentAsync(torrent);

        client.Verify(c => c.GetTorrentTrackersAsync("first", It.IsAny<CancellationToken>()), Times.Exactly(workerPass ? 1 : 2));
        client.Verify(c => c.SetSuperSeedingAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task TrackerDeadlineDoesNotFallBackToGenericSeedingLimits()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { ManagedCategories = ["movies"], CategorySeeding = new() { DownloadRateLimitPerTorrent = 123 } };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var timeout = new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "read torrent trackers", "timeout"));
        client.Setup(c => c.GetTorrentTrackersAsync("fixture", It.IsAny<CancellationToken>())).ThrowsAsync(timeout);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);

        var torrent = new TorrentInfo { ClientInstanceId = "client", Hash = "fixture", Category = "movies", IsPrivate = true };
        (await FluentActions.Awaiting(() => service.ApplySeedingLimitsAsync(torrent)).Should().ThrowAsync<HttpRequestException>())
            .Which.Should().BeSameAs(timeout);
        client.Verify(c => c.SetDownloadLimitAsync("fixture", It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task SeedingMaintenance_SkipsOnlyTheTorrentConfirmedMissing()
    {
        var (service, client, database) = SetupTrackerInventoryRace();
        using var db = database;
        await service.UpdateSeedingTagsAsync("movies");
        client.Verify(c => c.GetTorrentTrackersAsync("first", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.GetTorrentTrackersAsync("second", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConfirmedMissingTorrentDoesNotAbortIndependentSeedingMaintenance(bool complete, bool removal)
    {
        var (service, client, database) = SetupTrackerInventoryRace(confirmed: true, complete: complete);
        using var db = database;
        if (removal)
        {
            var result = await service.RemoveCompletedTorrentsAsync("movies");
            result.Errors.Should().BeEmpty();
            result.DeferredClients.Should().BeEmpty();
        }
        else await service.UpdateSeedingTagsAsync("movies");
        client.Verify(c => c.GetTorrentTrackersAsync("first", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.GetTorrentTrackersAsync("second", It.IsAny<CancellationToken>()), Times.AtLeastOnce());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeedingMaintenance_Reports404IfDisappearanceCannotBeConfirmed(bool refreshFails)
    {
        var (service, client, database) = SetupTrackerInventoryRace();
        using var db = database;
        var refresh = client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()));
        if (refreshFails) refresh.ThrowsAsync(new IOException("Fresh inventory unavailable."));
        else refresh.ReturnsAsync([new TorrentInfo { Hash = "FIRST", Category = "changed" }]);

        var failure = await FluentActions.Awaiting(() => service.UpdateSeedingTagsAsync("movies"))
            .Should().ThrowAsync<AggregateException>();
        var causes = failure.Which.Flatten().InnerExceptions;
        causes.OfType<HttpRequestException>().Should().ContainSingle(e => e.StatusCode == System.Net.HttpStatusCode.NotFound);
        if (refreshFails) causes.Should().Contain(e => e.Message == "Fresh inventory unavailable.");
        client.Verify(c => c.GetTorrentTrackersAsync("second", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task SeedingMaintenance_PropagatesCancellationDuringInventoryRefresh()
    {
        var (service, client, database) = SetupTrackerInventoryRace();
        using var db = database;
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        await FluentActions.Awaiting(() => service.UpdateSeedingTagsAsync("movies"))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private static (SeedingService Service, Mock<ITorrentClient> Client, TorrentarrDbContext Database) SetupTrackerInventoryRace(bool confirmed = false, bool complete = false)
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            Trackers = [new() { Uri = "tracker.example", SuperSeedMode = false }]
        };
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>();
        if (complete)
        {
            options.UseSqlite("Data Source=:memory:");
            config.Settings.TrackerRules = [new() { TrackerUrl = "tracker.example", MinimumRatio = 1 }];
        }
        else options.UseInMemoryDatabase(Guid.NewGuid().ToString());
        var db = new TorrentarrDbContext(options.Options);
        if (complete) { db.Database.OpenConnection(); db.Database.EnsureCreated(); }
        TorrentInfo Item(string hash) => new()
        {
            Hash = hash,
            Category = "movies",
            AddedOn = 1,
            Progress = complete ? 1 : .5,
            State = complete ? "stalledUP" : "stalledDL",
            AmountLeft = complete ? 0 : 1,
            Size = 2,
            TotalSize = 2,
            IsPrivate = false,
            Ratio = 0,
            SeedingTime = 0
        };
        var first = Item("first"); var second = Item("second");
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync("movies", null, It.IsAny<CancellationToken>())).ReturnsAsync([first, second]);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([second]);
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) => hash == "first" ? first : second);
        client.Setup(c => c.GetTorrentTrackersAsync("first", It.IsAny<CancellationToken>()))
            .ThrowsAsync(confirmed ? new NativeTorrentAbsentException() : new HttpRequestException("Trackers not found.", null, System.Net.HttpStatusCode.NotFound));
        client.Setup(c => c.GetTorrentTrackersAsync("second", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        return (new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object), client, db);
    }

    [Fact]
    public async Task TrackerPolicy_RequiresFreshConnectionAfterObservedClientDisappears()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { Trackers = [new() { Uri = "tracker.example" }] };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var raw = new Mock<ITorrentClient>();
        raw.Setup(c => c.GetTorrentTrackersAsync("fixture", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var torrent = new TorrentInfo { Hash = "fixture", ClientInstanceId = "client", EndpointBinding = new string('A', 64) };
        ITorrentClient? current = null;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(() => current);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        await Assert.ThrowsAsync<RetiredTorrentClientException>(() => service.GetTrackerConfigAsync(torrent));
        raw.Verify(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        current = raw.Object;
        (await service.GetTrackerConfigAsync(torrent)).Should().NotBeNull();
        current = null;
        torrent.EndpointBinding = null;
        await Assert.ThrowsAsync<IOException>(() => service.GetTrackerConfigAsync(torrent));
    }

    [Fact]
    public async Task ScopedRulesKeepProtectionIndependentAndPreferArrOverrides()
    {
        var config = new TorrentarrConfig
        {
            TorrentClients = new() { ["one"] = new(), ["two"] = new(), ["other"] = new() },
            ArrInstances = new() { ["Radarr-Movies"] = new() { Category = "movies" }, ["Sonarr-TV"] = new() { Category = "tv" } },
            Trackers =
            [
                new() { Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 5 }, Uri = "tracker.example", Name = "shared", ClientIds = ["one", "two"], Priority = 10,
                     },
                new() { Protection = new() { Enabled = false }, Uri = "tracker.example", Name = "override", ArrInstances = ["Radarr-Movies", "Sonarr-TV"], Priority = 1,
                    }
            ]
        };
        var service = CreateService(config);
        var announce = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 2 } };
        var torrent = new TorrentInfo { ClientInstanceId = "one", Category = "movies", Progress = 1, AmountLeft = 0, UploadSpeed = 0, IsPrivate = false };
        (await service.GetTrackerConfigAsync(torrent))!.Name.Should().Be("override");
        service.GetProtectionDecisions(torrent, announce).Should().Contain(d => d.State == "protected");

        torrent.ClientInstanceId = "two";
        torrent.Category = "other";
        (await service.GetTrackerConfigAsync(torrent))!.Name.Should().Be("shared");

        torrent.ClientInstanceId = "other";
        (await service.GetTrackerConfigAsync(torrent)).Should().BeNull();
        service.GetProtectionDecisions(torrent, announce).Should().ContainSingle().Which.State.Should().Be("eligible");

        torrent.Category = "tv";
        (await service.GetTrackerConfigAsync(torrent))!.Name.Should().Be("override");
        service.GetProtectionDecisions(torrent, announce).Should().NotContain(d => d.State == "protected");
    }

    [Theory]
    [InlineData("alternate.example", false, "client")]
    [InlineData("alternate.example", true, "arr")]
    [InlineData("tracker.example", false, "arr")]
    [InlineData("sub.alternate.example", false, null)]
    public async Task ClientAliasRemainsEffectiveUnlessArrRuleMatchesActualHost(string host, bool arrAlias, string? expected)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new();
        config.ArrInstances["Radarr-Movies"] = new() { Category = "movies" };
        config.Trackers = [
            new() { Uri = "tracker.example", Name = "client", ClientIds = ["client"], Aliases = ["alternate.example"], Priority = 10 },
            new() { Uri = "tracker.example", Name = "arr", ArrInstances = ["Radarr-Movies"], Aliases = arrAlias ? ["alternate.example"] : [], Priority = 1 }
        ];
        var torrent = new TorrentInfo { ClientInstanceId = "client", Category = "movies", Progress = 1, IsPrivate = true };
        var service = CreateService(config, trackerResponses: [new() { Url = $"https://{host}/announce", Status = 2 }]);
        var selected = (await service.GetTrackerConfigAsync(torrent))?.Name;
        selected.Should().Be(expected);
    }

    [Theory]
    [InlineData(false, "client-tag")]
    [InlineData(true, "arr-tag")]
    public async Task TrackerActionsRespectAliasFallbackAndArrPrecedence(bool arrAlias, string expectedTag)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { ManagedCategories = ["movies"] };
        config.ArrInstances["Radarr-Movies"] = new() { Category = "movies" };
        config.Trackers = [
            new() { Uri = "tracker.example", ClientIds = ["client"], Aliases = ["alternate.example"], AddTags = ["client-tag"], Priority = 10 },
            new() { Uri = "tracker.example", ArrInstances = ["Radarr-Movies"], Aliases = arrAlias ? ["alternate.example"] : [], AddTags = ["arr-tag"], Priority = 1 }
        ];
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var client = new Mock<ITorrentClient>();
        var torrent = new TorrentInfo { Hash = "fixture", ClientInstanceId = "client", Category = "movies", AddedOn = 1 };
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://alternate.example/announce", Status = 2 }]);
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        await service.ApplyTrackerActionsForTorrentAsync(torrent);
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(tags => tags.Count == 1 && tags[0] == expectedTag), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TrackerRulesOnlyCreateAndAssignNonReservedTags()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            Trackers = [new() { Uri = "https://tracker.example/announce", AddTags = ["QBITRR-IGNORED, tracker-tag", "torrentarr-recovery-hold"] }]
        };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.GetTorrentTrackersAsync("hash", It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        (await service.EnsureAllTrackerTagsExistAsync()).Should().BeTrue();
        var torrent = new TorrentInfo { Category = "movies", ClientInstanceId = "client", Hash = "hash", AddedOn = 1 };
        client.Setup(c => c.GetTorrentAsync("hash", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        await service.ApplyTrackerActionsForTorrentAsync(torrent);
        client.Verify(c => c.CreateTagsAsync(It.Is<List<string>>(tags => tags.Count == 1 && tags[0] == "tracker-tag"), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(tags => tags.Count == 1 && tags[0] == "tracker-tag"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProtectedTorrent_DoesNotApplyConfiguredTrackerRemoval()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            Trackers = [new() { Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 99 }, Uri = "tracker.example", RemoveIfExists = true,
             }]
        };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var torrent = new TorrentInfo { Category = "movies", ClientInstanceId = "client", Hash = "hash", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, IsPrivate = true };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync("hash", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync("hash", It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        client.Setup(c => c.RemoveTrackersAsync("hash", It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        await service.ApplyTrackerActionsForTorrentAsync(torrent);
        client.Verify(c => c.RemoveTrackersAsync("hash", It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SuperSeeding_UsesHighestPriorityRuleAndSkipsUnchangedState(bool observed, bool desired)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            Trackers = [new() { Uri = "tracker.example", SuperSeedMode = !desired },
            new() { Uri = "tracker.example", Priority = 1, SuperSeedMode = desired }]
        };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentTrackersAsync("hash", It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        client.Setup(c => c.SetSuperSeedingAsync("hash", desired, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        var torrent = new TorrentInfo { Category = "movies", Hash = "hash", ClientInstanceId = "client", SuperSeeding = observed, AddedOn = 1 };
        client.Setup(c => c.GetTorrentAsync("hash", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        await service.ApplyTrackerActionsForTorrentAsync(torrent);
        await service.ApplyTrackerActionsForTorrentAsync(torrent);
        client.Verify(c => c.SetSuperSeedingAsync("hash", desired, It.IsAny<CancellationToken>()), observed == desired ? Times.Never() : Times.Once());
        client.Verify(c => c.SetSuperSeedingAsync("hash", !desired, It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task OrdinarySeedingLimits_AreIndependentOfHnrDeletionClearance()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            CategorySeeding = new()
            {
                Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 2, MinimumSeedHours = (8) * 24.0 },
                RemoveTorrent = 1,
                MaxUploadRatio = 0.1,

            }
        };
        var service = CreateService(config);
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            State = "uploading",
            AddedOn = 1,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            Ratio = 0.5,
            SeedingTime = 100,
            IsPrivate = true
        };
        (await service.SeedingLimitsMetAsync(torrent)).Should().BeTrue();
        (await service.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
    }

    [Fact]
    public async Task CustomFormatRejection_RequiresOrdinarySeedingLimits()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 100000 } };
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            State = "uploading",
            AddedOn = 1,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            IsPrivate = false,
            RatioLimit = -1,
            SeedingTimeLimit = -1
        };
        var service = CreateService(config, observed: torrent);
        (await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.RejectedByCustomFormat)).Blockers.Should().Contain(b => b.Code == "seeding.limit");
        (await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit)).Blockers.Should().Contain(b => b.Code == "seeding.limit");
        config.TorrentClients["client"].CategorySeeding.Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        config.TorrentClients["client"].CategorySeeding.Protection!.MinimumRatio = 2;
        (await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.RejectedByCustomFormat)).Allowed.Should().BeFalse();
    }

    [Theory]
    [InlineData("and", 1.0)]
    [InlineData("or", 1.0)]
    [InlineData("time", 1.0)]
    [InlineData("ratio", .5)]
    [InlineData("and", .1)]
    [InlineData("and", .05)]
    public void HnrDiagnostics_UseNativeSeedingCounters(string mode, double progress)
    {
        foreach (var trackerOverride in new[] { false, true })
        {
            var config = new TorrentarrConfig();
            config.TorrentClients["client"] = new()
            {
                CategorySeeding = new() { Protection = new() { CompletionMode = mode, MinimumSeedHours = 24, AdditionalSeedHours = 1 } },
                Trackers = trackerOverride ? [new() { Uri = "tracker.example" }] : []
            };
            var service = CreateService(config);
            var torrent = new TorrentInfo
            {
                ClientInstanceId = "client",
                Hash = "hash",
                IsPrivate = trackerOverride,
                Ratio = 100,
                SeedingTime = 0,
                Progress = progress,
                RatioLimit = -1,
                SeedingTimeLimit = -1
            };
            var decision = service.GetProtectionDecisions(torrent,
                [new() { Url = "https://tracker.example/announce", Status = 2 }]).Should().ContainSingle().Subject;
            decision.State.Should().Be(progress < .1 ? "eligible" : "protected");
            decision.ObservedSeedSeconds.Should().Be(0);
            decision.RemainingSeedSeconds.Should().Be(progress < .1 || mode == "ratio" ? 0 : 25 * 3600);
            decision.LocalEstimate.Should().BeFalse();
            decision.SeedAccountingDescription().Should().Contain("Client-reported seed=0s");
        }
    }

    [Theory]
    [InlineData(true, false, "hnr.protected")]
    [InlineData(false, false, "hnr.unknown")]
    [InlineData(true, true, "hnr.protected.native-stop-risk")]
    public async Task RemovalDiagnostic_OnlyHealthyProtectionWaitsAreExpected(bool healthy, bool nativeRisk, string code)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { CategorySeeding = new() { Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 1, MinimumSeedHours = (8) * 24.0 }, RemoveTorrent = 1, MaxUploadRatio = 0.01 } };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = healthy ? 2 : 4 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        var decision = await service.EvaluateRemovalAsync(new()
        {
            ClientInstanceId = "client",
            Hash = "hash",
            AddedOn = 1,
            IsPrivate = false,
            Progress = 1,
            AmountLeft = 0,
            SeedingTime = 480000,
            Ratio = 0.048,
            RatioLimit = nativeRisk ? 1 : -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1
        }, TorrentRemovalIntent.RejectedByAllowlist);
        decision.Blockers.Should().ContainSingle().Which.Code.Should().Be(code);
        decision.IsExpectedPolicyDeferral().Should().Be(code is "hnr.protected" or "hnr.protected.native-stop-risk" or "hnr.unknown");
        decision.Reason.Should().Contain("required native seed time=712800s").And.NotContain("Locally observed seed");
    }

    [Fact]
    public async Task ModernDeadlineRisk_RemainsActionableAndUsesNativeObservations()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Uri = "tracker.example",
            Protection = new() { MinimumSeedHours = 48, FulfillmentHours = 1 } }]
        };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var client = new Mock<ITorrentClient>();
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        client.Setup(c => c.GetTorrentTrackersAsync("hash", It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        var torrent = new TorrentInfo
        {
            Hash = "hash",
            ClientInstanceId = "client",
            AddedOn = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds(),
            IsPrivate = true,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            SeedingTime = 90000,
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1
        };
        var protection = service.GetProtectionDecisions(torrent, trackers).Should().ContainSingle().Subject;
        protection.LocalEstimate.Should().BeFalse();
        protection.ObservedSeedSeconds.Should().Be(90000);
        protection.RemainingSeedSeconds.Should().Be(54 * 3600 - 90000);
        protection.DeadlineRisk.Should().Be("unachievable");
        var decision = await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist);
        decision.IsExpectedPolicyDeferral().Should().BeTrue("refusing removal is expected; the tracker incident reports the deadline risk");
        decision.Allowed.Should().BeFalse();
        OperationalIssueMonitor.ProtectionIssues([protection]).Should().ContainSingle().Which.Severity.Should().Be("warning");
        decision.Blockers.Should().Contain(b => b.Code == "hnr.protected.deadline-unachievable");
        decision.Reason.Should().Contain("required native seed time=194400s").And.Contain("deadline risk=unachievable");
    }

    [Theory]
    [InlineData("qBitrr-free_space_paused", "torrent.free-space-paused", true)]
    [InlineData("qBitrr-ignored", "torrent.protected-tag", false)]
    public async Task ProtectedTags_BlockRemovalAndDistinguishFreeSpaceDeferral(string tag, string code, bool expected)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new();
        var torrent = new TorrentInfo
        {
            Hash = "hash",
            ClientInstanceId = "client",
            Tags = tag,
            State = "stoppedDL",
            IsPrivate = false,
            Progress = 0.5,
            AmountLeft = 100,
            AddedOn = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds()
        };
        var decision = await CreateService(config).EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit);

        decision.Allowed.Should().BeFalse();
        decision.Blockers.Should().Contain(b => b.Code == code);
        decision.IsExpectedPolicyDeferral().Should().Be(expected, "the blockers were {0}", decision.Reason);
    }

    [Theory]
    [InlineData("hnr.protected", true)]
    [InlineData("hnr.unknown", true)]
    [InlineData("torrent.minimum-age", true)]
    [InlineData("torrent.minimum-age,stalled.grace", true)]
    [InlineData("torrent.minimum-age,client.disconnected", false)]
    [InlineData("stalled.grace", false)]
    [InlineData("allowlist.files-unavailable", false)]
    [InlineData(null, false)]
    public void AllowlistHnrContextIsExpectedOnlyWithActualProtectionOrAgeEvidence(string? protection, bool expected)
    {
        List<RemovalBlocker> blockers = [new("allowlist.hnr", "No allowed files remain", "Wait for protection clearance")];
        if (protection != null) blockers.AddRange(protection.Split(',').Select(code => new RemovalBlocker(code, "Protection evidence", "Recheck")));
        var decision = new RemovalDecision(blockers);
        decision.IsExpectedPolicyDeferral().Should().Be(expected);
        decision.Allowed.Should().BeFalse();
        decision.IsExpectedAllowlistDeferral().Should().Be(expected);
        (decision with { InspectionError = new IOException("inspection unavailable") }).IsExpectedPolicyDeferral().Should().BeFalse();
    }

    [Fact]
    public void CategoryOverride_ReplacesOnlyExplicitValues()
    {
        var baseConfig = new CategorySeedingConfig
        {
            Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 2.0 },
            MaxUploadRatio = 1.5,
            MaxSeedingTime = 3600,

            Categories =
            [
                new CategorySeedingCategoryOverride
                { Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true },
                    Name = "movies",
                    MaxUploadRatio = 4.0,
                    }
            ]
        };

        var effective = SeedingService.ApplyCategoryOverride(baseConfig, "movies", matchSubcategories: false);

        effective.MaxUploadRatio.Should().Be(4.0);
        effective.Protection!.CompletionMode.Should().Be("or");
        effective.MaxSeedingTime.Should().Be(3600);
        effective.Protection!.MinimumRatio.Should().Be(2.0);
    }

    [Fact]
    public void CategoryOverride_MatchesDescendantOnlyWhenEnabled()
    {
        var baseConfig = new CategorySeedingConfig
        {
            MaxUploadRatio = 1.0,
            Categories = [new CategorySeedingCategoryOverride { Name = "tv", MaxUploadRatio = 3.0 }]
        };

        SeedingService.ApplyCategoryOverride(baseConfig, "tv/4k", matchSubcategories: false)
            .Should().BeSameAs(baseConfig);
        SeedingService.ApplyCategoryOverride(baseConfig, "tv/4k", matchSubcategories: true)
            .MaxUploadRatio.Should().Be(3.0);
    }

    [Fact]
    public void CategoryOverride_NormalizesConfiguredCategoryName()
    {
        var baseConfig = new CategorySeedingConfig
        {
            MaxUploadRatio = 1.0,
            Categories = [new CategorySeedingCategoryOverride { Name = " tv // 4k ", MaxUploadRatio = 3.0 }]
        };

        SeedingService.ApplyCategoryOverride(baseConfig, "tv/4k", matchSubcategories: false)
            .MaxUploadRatio.Should().Be(3.0);
    }

    [Theory]
    [InlineData("tv /4k", true, 48)]
    [InlineData("tv/ 4k", true, 24)]
    [InlineData("tv/ 4k", false, 48)]
    [InlineData("tv/4k", true, 1)]
    [InlineData("tv/4k", false, 1)]
    public void CategoryProtectionOverrideUsesNativeRawCategoryRatherThanWeakeningOtherCategories(string nativeCategory, bool matchSubcategories, double expectedHours)
    {
        var defaults = new CategorySeedingConfig
        {
            Protection = new() { Enabled = true, CompletionMode = "time", MinimumSeedHours = 48 },
            Categories =
            [
                new() { Name = "tv", Protection = new() { MinimumSeedHours = 24 } },
                new() { Name = " tv // 4k ", Protection = new() { MinimumSeedHours = 1 } }
            ]
        };
        var effective = SeedingService.ApplyCategoryOverride(defaults, nativeCategory, matchSubcategories);
        effective.Protection!.MinimumSeedHours.Should().Be(expectedHours);
    }

    [Fact]
    public void ConfigValidationStillChecksCanonicalizedConfiguredCategoryOverrides()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            CategorySeeding = new() { Categories = [new() { Name = " tv // 4k ", RemoveTorrent = 0 }] }
        };
        ConfigValidationHelper.ValidateProtection(config).Should().Contain("invalid removal mode");
    }

    [Theory]
    [InlineData("FAILED /Child", false, 48)]
    [InlineData("FAILED /Child", true, 48)]
    [InlineData("FAILED /Child/leaf", true, 48)]
    [InlineData("FAILED /Child/leaf", false, 1)]
    [InlineData("FAILED/Child", false, 1)]
    [InlineData("FAILED/Child/leaf", true, 1)]
    public void ExplicitRawCategoryOverridesDoNotInheritThroughNormalizedAliases(string category, bool descendants, int hours)
    {
        var policy = new CategorySeedingConfig
        {
            Protection = new() { Enabled = false, MinimumSeedHours = 1 },
            Categories = [new() { Name = "FAILED /Child", Protection = new() { Enabled = true, MinimumSeedHours = 48 } }]
        };
        var effective = SeedingService.ApplyCategoryOverride(policy, category, descendants);
        effective.Protection!.MinimumSeedHours.Should().Be(hours);
        effective.Protection.Enabled.Should().Be(hours == 48);
    }

    [Theory]
    [InlineData("FAILED /Child", false, false, false, false)]
    [InlineData("FAILED/Child", false, false, false, true)]
    [InlineData("FAILED/Child/leaf", true, false, false, true)]
    [InlineData("FAILED/Child", false, true, false, true)]
    [InlineData("FAILED/Child", false, false, true, false)]
    [InlineData("unrelated", true, false, false, false)]
    public void AmbiguousRawCategoryProtectionNeverPermitsUnverifiedRemoval(string category, bool descendants,
        bool lostRegistration, bool explicitCanonical, bool ambiguous)
    {
        var config = new TorrentarrConfig();
        config.Settings.FailedCategory = "FAILED /Child";
        config.TorrentClients["client"] = new()
        {
            MatchSubcategories = descendants,
            CategorySeeding = new()
            {
                RemoveTorrent = 1,
                Protection = new() { Enabled = false },
                Categories = [new() { Name = "FAILED /Child", Protection = new() { Enabled = true, CompletionMode = "time", MinimumSeedHours = 48 } }]
            }
        };
        if (explicitCanonical)
            config.TorrentClients["client"].CategorySeeding.Categories.Add(new() { Name = "FAILED/Child", Protection = new() { Enabled = false } });
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Category = category,
            Hash = "fixture",
            AddedOn = 1,
            Progress = 1,
            AmountLeft = 0,
            IsPrivate = false,
            Ratio = 0,
            SeedingTime = 0,
            RatioLimit = 1,
            SeedingTimeLimit = 60
        };
        var service = CreateService(config);
        var trackers = new List<TorrentTracker>
        {
            new() { Url = "https://tracker.example/announce", Status = lostRegistration ? 4 : 2,
                Msg = lostRegistration ? "torrent not registered" : "" }
        };
        var decisions = service.GetProtectionDecisions(torrent, trackers);
        if (ambiguous)
        {
            decisions.Should().Contain(d => d.State == "unknown" && d.UnknownReason == "invalid-protection-evidence"
                && d.Reason.Contains("category", StringComparison.OrdinalIgnoreCase) && d.NativeStopLimitRisk);
            service.HasConfiguredProtection(torrent).Should().BeTrue();
            service.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
            if (lostRegistration) decisions.Should().Contain(d => d.TrackerRegistrationRejected);
        }
        else if (category == "FAILED /Child")
            service.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        else
            service.HnrAllowsDelete(torrent, trackers).Should().BeTrue();
    }

    [Theory]
    [InlineData("protective-canonical")]
    [InlineData("veto-only")]
    [InlineData("conflicting-runtime")]
    public void AmbiguousCategoryAliasesHoldEvenWithoutAnInheritedProtectionPolicy(string scenario)
    {
        var config = new TorrentarrConfig();
        var policy = new CategorySeedingConfig { RemoveTorrent = 1, MaxUploadRatio = 1 };
        config.TorrentClients["client"] = new() { CategorySeeding = policy, MatchSubcategories = true };
        var native = "movies/ child";
        if (scenario == "protective-canonical")
            policy.Categories = [new() { Name = "movies/child", Protection = new() { Enabled = true, MinimumSeedHours = 48 } },
                new() { Name = "movies", Protection = new() { Enabled = false } }];
        else if (scenario == "veto-only")
            policy.Categories = [new() { Name = "movies/child", RemoveTorrent = -1 }];
        else
            policy.Categories = [new() { Name = native, Protection = new() { Enabled = false } },
                new() { Name = native, Protection = new() { Enabled = true, MinimumSeedHours = 48 } }];
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Category = native,
            Hash = "fixture",
            AddedOn = 1,
            Progress = 1,
            AmountLeft = 0,
            IsPrivate = false,
            Ratio = 2,
            SeedingTime = 0,
            RatioLimit = 1,
            SeedingTimeLimit = 60
        };
        var service = CreateService(config);
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 2 } };
        service.GetProtectionDecisions(torrent, trackers).Should().Contain(d => d.State == "unknown"
            && d.UnknownReason == "invalid-protection-evidence");
        service.HasConfiguredProtection(torrent).Should().BeTrue();
        service.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
    }

    [Theory]
    [InlineData("duplicate-raw")]
    [InlineData("duplicate-legacy")]
    [InlineData("invalid-raw")]
    public void CategoryProtectionValidationUsesRawAndLegacyOverrideIdentity(string scenario)
    {
        var config = new TorrentarrConfig();
        var policy = new CategorySeedingConfig
        {
            Categories = [new() { Name = "FAILED /Child", Protection = new() { Enabled = true } }]
        };
        config.TorrentClients["client"] = new() { CategorySeeding = policy };
        if (scenario == "duplicate-raw") policy.Categories.Add(new() { Name = "FAILED /Child", Protection = new() { Enabled = false } });
        else if (scenario == "duplicate-legacy")
            policy.Categories.AddRange([new() { Name = "FAILED // Child" }, new() { Name = "FAILED/Child" }]);
        else policy.Categories[0].RemoveTorrent = 0;
        var error = ConfigValidationHelper.ValidateProtection(config);
        error.Should().Contain(scenario == "invalid-raw" ? "invalid removal mode" : "duplicate");
    }

    [Fact]
    public void CategoryOverride_PreservesCaseSensitiveCategoryIdentity()
    {
        var baseConfig = new CategorySeedingConfig
        {
            MaxUploadRatio = 1.0,
            Categories =
            [
                new CategorySeedingCategoryOverride { Name = "movies", MaxUploadRatio = 2.0 },
                new CategorySeedingCategoryOverride { Name = "Movies", MaxUploadRatio = 3.0 }
            ]
        };

        SeedingService.ApplyCategoryOverride(baseConfig, "Movies", matchSubcategories: false)
            .MaxUploadRatio.Should().Be(3.0);
    }

    [Fact]
    public async Task StalledRemoval_RechecksStateAndAgeWithRemovalEnabled()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            CategorySeeding = new CategorySeedingConfig
            {
                RemoveTorrent = 1,
                StalledDelay = 5,
                IgnoreTorrentsYoungerThan = 60
            }
        };
        var service = CreateService(config);
        var torrent = new TorrentInfo
        {
            Hash = "stalled",
            ClientInstanceId = "qBit",
            QBitInstanceName = "qBit",
            Category = "tv",
            State = "stalledDL",
            Progress = 0.2,
            AmountLeft = 80,
            IsPrivate = false,
            AddedOn = now - 7200,
            LastActivity = now - 3600
        };
        (await service.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.StalledDownload, "stalled")).Should().BeTrue();
        torrent.LastActivity = now - 10;
        (await service.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.StalledDownload, "stalled")).Should().BeFalse();
        torrent.LastActivity = now - 3600;
        torrent.State = "downloading";
        torrent.Availability = 1;
        (await service.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.StalledDownload, "stalled")).Should().BeFalse();
    }

    [Fact]
    public async Task RejectedAllowlist_RemovalRequiresAgeAndTagClearance()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig { CategorySeeding = new CategorySeedingConfig { RemoveTorrent = 1, StalledDelay = 0 } };
        var service = CreateService(config);
        var torrent = new TorrentInfo
        {
            Hash = "excluded",
            ClientInstanceId = "qBit",
            QBitInstanceName = "qBit",
            Category = "tv",
            State = "downloading",
            Progress = 0.1,
            AmountLeft = 90,
            IsPrivate = false,
            AddedOn = now - 7200,
            LastActivity = now - 3600
        };
        (await service.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist, "allowlist")).Should().BeTrue();
        torrent.Tags = "qBitrr-ignored";
        (await service.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist, "allowlist")).Should().BeFalse();
        torrent.Tags = "";
        torrent.AddedOn = now - 2;
        (await service.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist, "allowlist")).Should().BeFalse();
    }

    // ── ExtractTrackerHost ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://tracker.example.com/announce", "tracker.example.com")]
    [InlineData("http://tracker.example.com/announce", "tracker.example.com")]
    [InlineData("udp://tracker.openbitclient.com:1337/announce", "tracker.openbitclient.com")]
    [InlineData("https://tracker.example.com:443/announce", "tracker.example.com")]
    public void ExtractTrackerHost_ReturnsHostOnly(string url, string expected)
    {
        SeedingService.ExtractTrackerHost(url).Should().Be(expected);
    }

    [Fact]
    public void ExtractTrackerHost_EmptyString_ReturnsEmpty()
    {
        SeedingService.ExtractTrackerHost("").Should().BeEmpty();
    }

    [Fact]
    public void ExtractTrackerHost_WhitespaceOnly_ReturnsEmpty()
    {
        SeedingService.ExtractTrackerHost("   ").Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://sub.tracker.example.com/announce", "sub.tracker.example.com")]
    [InlineData("https://a.b.c.example.org/announce", "a.b.c.example.org")]
    [InlineData("tracker.torrentleech.org", "tracker.torrentleech.org")]
    [InlineData("torrentleech.org", "torrentleech.org")]
    public void ExtractTrackerHost_SubdomainUrls_ReturnsFullHost(string url, string expected)
    {
        // These tests document that ExtractTrackerHost extracts the full hostname
        // Subdomain matching (sub.example.com matches example.com config) is done
        // in GetTrackerConfigAsync, not in ExtractTrackerHost
        SeedingService.ExtractTrackerHost(url).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://tracker.example.com/a/long/path/announce", "tracker.example.com")]
    [InlineData("udp://tracker.example.com:6969/announce.php", "tracker.example.com")]
    public void ExtractTrackerHost_LongPaths_ReturnsHostOnly(string url, string expected)
    {
        SeedingService.ExtractTrackerHost(url).Should().Be(expected);
    }

    // ── TrackerMessageIndicatesDead (qBitrr #412 parity) ─────────────────────

    [Theory]
    [InlineData("Torrent not found", true)]
    [InlineData("unregistered torrent", true)]
    [InlineData("Host not found (authoritative)", false)]
    [InlineData("DNS lookup failed: not found", false)]
    public void TrackerMessageIndicatesDead_MatchesTorrentSpecificKeywordsOnly(string message, bool expected)
    {
        SeedingService.TrackerMessageIndicatesDead(message).Should().Be(expected);
    }

    private static TorrentInfo MakeTorrent(double progress, double ratio, long seedingTimeSec)
        => new TorrentInfo
        {
            Hash = "aabbcc",
            AddedOn = 1,
            IsPrivate = false,
            Name = "Test Torrent",
            Progress = progress,
            AmountLeft = 0,
            UploadSpeed = 0,
            Ratio = ratio,
            SeedingTime = seedingTimeSec,
            State = "uploading",
            Tags = ""
        };

    [Theory]
    [InlineData("time")]
    [InlineData("ratio")]
    [InlineData("and")]
    [InlineData("or")]
    public void PartialAtThreshold_NeverClearsByRatioOrTime(string mode)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { CategorySeeding = new() { Protection = new() { CompletionMode = mode, AllowClientRatioClearance = true } } };
        var service = CreateService(config: config);
        var torrent = new TorrentInfo { ClientInstanceId = "client", Progress = .1, Ratio = 100, SeedingTime = 9999999, IsPrivate = false };
        service.HnrAllowsDelete(torrent, [new() { Url = "https://tracker.example/announce", Status = 2 }]).Should().BeFalse();
    }

    // ── IsUploadingState / IsDownloadingState / IsStoppedState ──────────────────

    [Theory]
    [InlineData("uploading", true)]
    [InlineData("stalledupload", true)]
    [InlineData("queuedupload", true)]
    [InlineData("pausedupload", true)]
    [InlineData("forcedupload", true)]
    [InlineData("downloading", false)]
    [InlineData("stalleddownload", false)]
    [InlineData("paused", false)]
    [InlineData("", false)]
    [InlineData("pausedUP", true)]
    [InlineData("stoppedUP", true)]
    [InlineData("queuedUP", true)]
    [InlineData("forcedUP", true)]
    public void IsUploadingState_DetectsUploadingStates(string state, bool expected)
    {
        SeedingService.IsUploadingState(state).Should().Be(expected);
    }

    [Theory]
    [InlineData("downloading", true)]
    [InlineData("stalleddownload", true)]
    [InlineData("queueddownload", true)]
    [InlineData("pauseddownload", true)]
    [InlineData("forceddownload", true)]
    [InlineData("metadata", true)]
    [InlineData("uploading", false)]
    [InlineData("stalledupload", false)]
    [InlineData("", false)]
    public void IsDownloadingState_DetectsDownloadingStates(string state, bool expected)
    {
        SeedingService.IsDownloadingState(state).Should().Be(expected);
    }

    [Theory]
    [InlineData("stoppeddownload", true)]
    [InlineData("stoppedupload", true)]
    [InlineData("stopped", true)]
    [InlineData("STOPPEDDOWNLOAD", true)]
    [InlineData("uploading", false)]
    [InlineData("downloading", false)]
    [InlineData("paused", false)]
    [InlineData("", false)]
    public void IsStoppedState_DetectsStoppedStates(string state, bool expected)
    {
        SeedingService.IsStoppedState(state).Should().Be(expected);
    }

    // ── HnrAllowsDeleteAsync ────────────────────────────────────────────────────

    [Fact]
    public async Task HnrAllowsDeleteAsync_NoHnrTrackers_ReturnsTrue()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            Trackers = new List<TrackerConfig>() // No HnR trackers
        };
        var svc = CreateService(config);
        var torrent = MakeTorrent(1.0, 0, 0);
        torrent.QBitInstanceName = "qBit";

        var result = await svc.HnrAllowsDeleteAsync(torrent, "test deletion");

        result.Should().BeTrue();
    }

    [Fact]
    public async Task HnrAllowsDeleteAsync_CategorySeedingHnr_BlocksWhenObligationsUnmet()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            Trackers = new List<TrackerConfig>(),
            CategorySeeding = new CategorySeedingConfig
            {
                Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 1.0, MinimumSeedHours = (7) * 24.0 },

            }
        };
        var svc = CreateService(config);
        var torrent = MakeTorrent(1.0, 0.3, 1000);
        torrent.QBitInstanceName = "qBit";

        var result = await svc.HnrAllowsDeleteAsync(torrent, "removal criteria");

        result.Should().BeFalse();
    }

    [Fact]
    public async Task HnrAllowsDeleteAsync_CategorySeedingHnr_WaitsForConfirmation()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            Trackers = new List<TrackerConfig>(),
            CategorySeeding = new CategorySeedingConfig
            {
                Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 1.0, MinimumSeedHours = (1) * 24.0 },

            }
        };
        var svc = CreateService(config);
        var torrent = MakeTorrent(1.0, 1.5, 1000);
        torrent.QBitInstanceName = "qBit";

        var result = await svc.HnrAllowsDeleteAsync(torrent, "removal criteria");

        result.Should().BeFalse();
    }

    // ── ShouldRemoveTorrentAsync state-based logic ───────────────────────────────

    [Fact]
    public async Task ShouldRemoveTorrentAsync_DownloadingTorrent_NeverRemoved()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            CategorySeeding = new CategorySeedingConfig
            {
                RemoveTorrent = 1, // Remove on ratio
                MaxUploadRatio = 0.5
            }
        };
        var svc = CreateService(config);
        var torrent = MakeTorrent(1.0, 1.0, 1000); // Ratio met
        torrent.State = "downloading"; // But downloading, not uploading
        torrent.QBitInstanceName = "qBit";

        var result = await svc.ShouldRemoveTorrentAsync(torrent);

        result.Should().BeFalse(); // Downloading torrents are never removed by seeding limits
    }

    [Fact]
    public async Task ShouldRemoveTorrentAsync_UploadingTorrent_CanBeRemoved()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            CategorySeeding = new CategorySeedingConfig
            {
                RemoveTorrent = 1, // Remove on ratio
                MaxUploadRatio = 0.5
            }
        };
        var svc = CreateService(config);
        var torrent = MakeTorrent(1.0, 1.0, 1000); // Ratio met
        torrent.State = "uploading";
        torrent.QBitInstanceName = "qBit";

        var result = await svc.ShouldRemoveTorrentAsync(torrent);

        result.Should().BeTrue();
    }

    [Fact]
    public void IsUploadingState_StalledUp_IsTrue()
    {
        SeedingService.IsUploadingState("stalledUP").Should().BeTrue();
        SeedingService.IsStalledUploadState("stalledUP").Should().BeTrue();
        SeedingService.IsStalledUploadState("uploading").Should().BeFalse();
    }

    [Fact]
    public async Task ShouldRemoveTorrentAsync_FirstStalledUploadLoop_DoesNotMeetTimeLimit()
    {
        var config = TimeOnlySeedingConfig(limitSeconds: 60);
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var svc = CreateService(config, new StalledUploadTracker(time));
        var torrent = StalledTorrent(seedingTime: 0);

        var result = await svc.ShouldRemoveTorrentAsync(torrent);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task ShouldRemoveTorrentAsync_StalledUploadIdle_MeetsTimeLimit()
    {
        var config = TimeOnlySeedingConfig(limitSeconds: 60);
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var tracker = new StalledUploadTracker(time);
        var svc = CreateService(config, tracker);
        var torrent = StalledTorrent(seedingTime: 0);

        (await svc.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(60));
        (await svc.ShouldRemoveTorrentAsync(torrent)).Should().BeTrue();
    }

    [Fact]
    public async Task ShouldRemoveTorrentAsync_LeavingStalledUpload_ResetsClock()
    {
        var config = TimeOnlySeedingConfig(limitSeconds: 60);
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var svc = CreateService(config, new StalledUploadTracker(time));
        var torrent = StalledTorrent(seedingTime: 0);

        (await svc.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(30));
        torrent.State = "pausedUP";
        (await svc.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
        torrent.State = "stalledUP";
        time.Advance(TimeSpan.FromSeconds(30));
        (await svc.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(60));
        (await svc.ShouldRemoveTorrentAsync(torrent)).Should().BeTrue();
    }

    [Fact]
    public async Task ShouldRemoveTorrentAsync_SeedingTimeStillMeetsWithoutStall()
    {
        var config = TimeOnlySeedingConfig(limitSeconds: 60);
        var svc = CreateService(config);
        var torrent = MakeTorrent(1.0, 0, 120);
        torrent.State = "uploading";
        torrent.QBitInstanceName = "qBit";

        (await svc.ShouldRemoveTorrentAsync(torrent)).Should().BeTrue();
    }

    [Fact]
    public async Task ShouldRemoveTorrentAsync_StalledIdle_HnRUnmet_BlocksRemoval()
    {
        var config = TimeOnlySeedingConfig(limitSeconds: 60);
        config.TorrentClients["qBit"].CategorySeeding.Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        config.TorrentClients["qBit"].CategorySeeding.Protection!.MinimumRatio = 2.0;
        config.TorrentClients["qBit"].CategorySeeding.Protection!.MinimumSeedHours = 168;
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var svc = CreateService(config, new StalledUploadTracker(time));
        var torrent = StalledTorrent(seedingTime: 0);
        torrent.Ratio = 0.1;
        torrent.Progress = 1.0;

        (await svc.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(60));
        (await svc.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
    }

    [Theory]
    [InlineData(1, 0.1, false)]
    [InlineData(1, 2, true)]
    [InlineData(2, 0.1, true)]
    [InlineData(3, 0.1, true)]
    [InlineData(4, 0.1, false)]
    [InlineData(4, 2, true)]
    public async Task DisconnectedUploadUsesContinuousIdleTimeInTheConfiguredRemovalMode(int mode, double ratio, bool allowed)
    {
        var config = TimeOnlySeedingConfig(60);
        config.TorrentClients["qBit"].CategorySeeding.RemoveTorrent = mode;
        config.TorrentClients["qBit"].CategorySeeding.MaxUploadRatio = 1;
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var torrent = StalledTorrent(seedingTime: 0);
        torrent.State = "uploading";
        torrent.Ratio = ratio;
        torrent.NumSeeds = torrent.NumLeechs = 0;
        torrent.Uploaded = 100;
        var service = CreateService(config, new StalledUploadTracker(time),
            trackerResponses: [new() { Status = 4, Msg = "Timed out", Url = "https://tracker.example/announce" }]);

        (await service.ShouldRemoveTorrentAsync(torrent)).Should().Be(mode == 1 && ratio >= 1);
        time.Advance(TimeSpan.FromSeconds(60));
        (await service.ShouldRemoveTorrentAsync(torrent)).Should().Be(allowed);
    }

    [Theory]
    [InlineData(2, 0, true, true)]
    [InlineData(3, 0, true, true)]
    [InlineData(4, 0, true, true)]
    [InlineData(4, 0, false, true)]
    [InlineData(4, 2, true, true)]
    [InlineData(1, 0, true, true)]
    [InlineData(2, 0, false, true)]
    [InlineData(-1, 0, false, false)]
    public async Task DefinitiveRegistrationLossWaivesOnlyRatioAndTimeWhenRemovalIsEnabled(int mode, double ratio, bool exceedsTime, bool allowed)
    {
        const int timeLimit = 1209600;
        var config = TimeOnlySeedingConfig(timeLimit);
        config.Settings.CategorySeedingRules = [new() { Category = "movies", MinimumRatio = 50, MinimumSeedingTime = 50000 }];
        var policy = config.TorrentClients["qBit"].CategorySeeding;
        policy.RemoveTorrent = mode;
        policy.MaxUploadRatio = 1;
        policy.Protection = new() { Enabled = true, MinimumSeedHours = 20000 };
        var now = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var torrent = StalledTorrent(seedingTime: exceedsTime ? 1612257 : 100);
        torrent.Category = "movies";
        torrent.IsPrivate = true;
        torrent.Ratio = ratio;
        torrent.NumSeeds = torrent.NumLeechs = 0;
        torrent.Uploaded = 0;
        var trackers = new List<TorrentTracker>
        {
            new() { Tier = -1, Status = 0, Url = "** [DHT] **" },
            new() { Tier = -1, Status = 0, Url = "** [PeX] **" },
            new() { Tier = -1, Status = 0, Url = "** [LSD] **" },
            new() { Tier = 0, Status = 5, Url = "https://tracker.example/announce", Msg = "This torrent does not exist." }
        };
        var service = CreateService(config, new StalledUploadTracker(now), observed: torrent, trackerResponses: trackers);
        (await service.SeedingLimitsMetAsync(torrent)).Should().Be(allowed);
        (await service.ShouldRemoveTorrentAsync(torrent)).Should().Be(allowed);
        var result = await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit);
        result.Allowed.Should().Be(allowed, result.Reason);
        service.IdleSeedingLimitAt(torrent, trackers, now.GetUtcNow()).Should().BeNull();
    }

    [Theory]
    [InlineData("active-peer")]
    [InlineData("uploading")]
    [InlineData("missing-peer-count")]
    [InlineData("other-tracker")]
    [InlineData("temporary-failure")]
    public async Task RegistrationLossDoesNotWaiveRatioWhenSeedingMayStillBePossible(string reason)
    {
        var config = TimeOnlySeedingConfig(1209600);
        var policy = config.TorrentClients["qBit"].CategorySeeding;
        policy.RemoveTorrent = 1;
        policy.MaxUploadRatio = 1;
        var torrent = StalledTorrent(seedingTime: 0);
        torrent.IsPrivate = true;
        torrent.NumSeeds = 0;
        if (reason != "missing-peer-count") torrent.NumLeechs = reason == "active-peer" ? 1 : 0;
        torrent.UploadSpeed = reason == "uploading" ? 1 : 0;
        torrent.Uploaded = 0;
        var trackers = new List<TorrentTracker>
        {
            new() { Tier = 0, Status = 5, Url = "https://tracker.example/announce",
                Msg = reason == "temporary-failure" ? "Timed out" : "Torrent has been deleted." }
        };
        if (reason == "other-tracker") trackers.Add(new() { Tier = 1, Status = 2, Url = "https://other.example/announce" });
        var service = CreateService(config, observed: torrent, trackerResponses: trackers);
        (await service.SeedingLimitsMetAsync(torrent)).Should().BeFalse();
        (await service.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
        (await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit)).Allowed.Should().BeFalse();
    }

    [Theory]
    [InlineData("pausedUP", 2, null, true)]
    [InlineData("queuedUP", 4, null, true)]
    [InlineData("stoppedUP", 1, null, true)]
    [InlineData("stalledUP", null, null, false)]
    [InlineData("forcedUP", 2, "torrent.protected-state", false)]
    [InlineData("stalledUP", 2, "torrent.protected-tag", false)]
    [InlineData("stalledUP", 2, "torrent.free-space-paused", false)]
    public async Task DefinitiveLossStillRequiresEnabledRemovalAndRespectsCompletedStateSafeguards(
        string state, int? mode, string? blocker, bool allowed)
    {
        var config = TimeOnlySeedingConfig(1209600);
        var policy = config.TorrentClients["qBit"].CategorySeeding;
        policy.RemoveTorrent = mode;
        policy.MaxUploadRatio = 2;
        var torrent = StalledTorrent(seedingTime: 0);
        torrent.IsPrivate = true;
        torrent.State = state;
        torrent.Ratio = 0;
        torrent.NumSeeds = torrent.NumLeechs = 0;
        torrent.Uploaded = 0;
        if (blocker == "torrent.protected-tag") torrent.Tags = TorrentInfo.ManualIgnoreTag;
        if (blocker == "torrent.free-space-paused") torrent.Tags = TorrentTags.FreeSpacePaused;
        var trackers = new List<TorrentTracker> { new() { Tier = 0, Status = 5, Url = "https://tracker.example/announce", Msg = "Torrent not found." } };
        var service = CreateService(config, observed: torrent, trackerResponses: trackers);
        var decision = await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit);
        decision.Allowed.Should().Be(allowed, decision.Reason);
        if (blocker != null) decision.Blockers.Should().Contain(b => b.Code == blocker);
        else if (mode == null) decision.Blockers.Should().Contain(b => b.Code == "seeding.removal-disabled");
    }

    [Fact]
    public async Task DefinitiveLossDoesNotWaiveExplicitMinimumReportedSeeders()
    {
        var config = TimeOnlySeedingConfig(1209600);
        config.TorrentClients["qBit"].CategorySeeding.MinimumReportedSeeders = 1;
        var torrent = StalledTorrent(seedingTime: 0);
        torrent.IsPrivate = true;
        torrent.NumSeeds = torrent.NumLeechs = 0;
        torrent.CompletePeers = -1;
        torrent.Uploaded = 0;
        var service = CreateService(config, observed: torrent,
            trackerResponses: [new() { Tier = 0, Status = 5, Url = "https://tracker.example/announce", Msg = "Torrent not found." }]);
        var decision = await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.OrdinaryRetirement);
        decision.Allowed.Should().BeFalse();
        decision.Blockers.Should().Contain(b => b.Code == "retirement.seeders");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ConfirmedRegistrationLossOnlyWaivesThatTrackerAndReinstatesOnRecovery(bool secondLost, bool allEligible)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Uri = "first.example", Priority = 10, Protection = new() { MinimumSeedHours = 48 } },
                new() { Uri = "second.example", Priority = 1, Protection = new() { MinimumSeedHours = 48 } }]
        };
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            ClientInstanceId = "client",
            Category = "movies",
            IsPrivate = true,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            AddedOn = 1,
            Ratio = 0,
            SeedingTime = 0
        };
        var first = new TorrentTracker { Url = "https://first.example/announce", Status = 4, Msg = "Torrent has been deleted." };
        var second = new TorrentTracker
        {
            Url = "https://second.example/announce",
            Status = secondLost ? 4 : 2,
            Msg = secondLost ? "Torrent has been deleted." : ""
        };
        var trackers = new List<TorrentTracker> { first, second };
        var service = CreateService(config, trackerResponses: trackers);
        var decisions = service.GetProtectionDecisions(torrent, trackers);
        decisions.Single(d => d.Tracker == "first.example").State.Should().Be("eligible");
        service.HnrAllowsDelete(torrent, trackers).Should().Be(allEligible);
        var selected = await service.GetTrackerConfigAsync(torrent);
        if (secondLost) selected.Should().BeNull();
        else selected!.Uri.Should().Be("second.example");
        first.Status = 2; first.Msg = "";
        service.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        (await service.GetTrackerConfigAsync(torrent))!.Uri.Should().Be("first.example");
    }

    [Theory]
    [InlineData("torrent has been deleted", true)]
    [InlineData("your account has been banned", false)]
    [InlineData("Timed out", false)]
    public async Task DisconnectedUploadRequiresRemainingHnrAtFinalRemoval(string message, bool registrationLost)
    {
        var config = TimeOnlySeedingConfig(60);
        config.TorrentClients["qBit"].CategorySeeding.Protection = new() { Enabled = true };
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var torrent = StalledTorrent(seedingTime: 0);
        torrent.NumSeeds = torrent.NumLeechs = 0;
        torrent.Uploaded = 100;
        var service = CreateService(config, new StalledUploadTracker(time),
            trackerResponses: [new() { Status = 4, Msg = message, Url = "https://tracker.example/announce" }]);

        (await service.ShouldRemoveTorrentAsync(torrent)).Should().Be(registrationLost);
        time.Advance(TimeSpan.FromSeconds(60));
        (await service.SeedingLimitsMetAsync(torrent)).Should().BeTrue();
        (await service.ShouldRemoveTorrentAsync(torrent)).Should().Be(registrationLost);
        (await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit)).Blockers
            .Any(b => b.Code.StartsWith("hnr.", StringComparison.Ordinal)).Should().Be(!registrationLost);
    }

    [Fact]
    public async Task ShouldRemoveTorrentAsync_SameHashDifferentInstances_IndependentClocks()
    {
        var config = TimeOnlySeedingConfig(limitSeconds: 60);
        config.TorrentClients["qBit-seedbox"] = new TorrentClientInstanceConfig
        {
            CategorySeeding = config.TorrentClients["qBit"].CategorySeeding
        };
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var tracker = new StalledUploadTracker(time);
        var svc = CreateService(config, tracker);

        var local = StalledTorrent(seedingTime: 0);
        local.QBitInstanceName = "qBit";
        var seedbox = StalledTorrent(seedingTime: 0);
        seedbox.QBitInstanceName = "qBit-seedbox";

        (await svc.ShouldRemoveTorrentAsync(local)).Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(60));
        (await svc.ShouldRemoveTorrentAsync(seedbox)).Should().BeFalse();
        (await svc.ShouldRemoveTorrentAsync(local)).Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(60));
        (await svc.ShouldRemoveTorrentAsync(seedbox)).Should().BeTrue();
    }

    private static TorrentarrConfig TimeOnlySeedingConfig(int limitSeconds)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            CategorySeeding = new CategorySeedingConfig
            {
                Protection = new() { Enabled = false },
                RemoveTorrent = 2,
                MaxSeedingTime = limitSeconds,
            }
        };
        return config;
    }

    private static TorrentInfo StalledTorrent(long seedingTime)
    {
        var torrent = MakeTorrent(1.0, 0, seedingTime);
        torrent.State = "stalledUP";
        torrent.Uploaded = 0;
        torrent.QBitInstanceName = "qBit";
        torrent.Hash = "stalled-hash";
        return torrent;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public ManualTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    [Fact]
    public async Task GetTorrentQueueSortPriorityAsync_UsesTagTierWhenNoAnnounceMatch()
    {
        var svc = CreateService();
        var torrent = new TorrentInfo
        {
            Hash = "abc",
            Name = "t",
            Category = "movies",
            Tags = "vip",
            QBitInstanceName = "qBit"
        };
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["vip"] = 12 };

        var p = await svc.GetTorrentQueueSortPriorityAsync(torrent, map);

        p.Should().Be(12);
    }

    [Fact]
    public async Task GetTorrentQueueSortPriorityAsync_TagPriAtOrBelowNegative100_FallsBackToAnnounce()
    {
        var svc = CreateService();
        var torrent = new TorrentInfo
        {
            Hash = "abc",
            Tags = "low",
            QBitInstanceName = "qBit"
        };
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["low"] = -100 };

        var p = await svc.GetTorrentQueueSortPriorityAsync(torrent, map);

        p.Should().Be(-100);
    }

    [Fact]
    public void ConfiguredTrackerWithDisabledHnr_HasNoProtectionObligation()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Protection = new() { Enabled = false }, Uri = "tracker.example", }]
        };
        var svc = CreateService(config);
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            IsPrivate = true,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            Ratio = 0,
            SeedingTime = 0
        };

        var decision = svc.GetProtectionDecisions(torrent,
            [new() { Url = "https://tracker.example/announce", Status = 2 }]).Should().ContainSingle().Subject;

        decision.State.Should().Be("eligible");
        decision.Reason.Should().Contain("explicitly disabled");
    }

    [Fact]
    public void UnmatchedPrivateTracker_RemainsUnknown()
    {
        var svc = CreateService();
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "hash",
            IsPrivate = true,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            Ratio = 0,
            SeedingTime = 0
        };

        var decision = svc.GetProtectionDecisions(torrent,
            [new() { Url = "https://unknown.example/announce", Status = 2 }]).Should().ContainSingle().Subject;

        decision.State.Should().Be("unknown");
        decision.UnknownReason.Should().Be("no-matching-tracker-rule");
        decision.Tracker.Should().Be("unknown.example");
    }

    [Fact]
    public void PrivateTorrentWithOnlySyntheticTrackers_HasNoTrackerReported()
    {
        var svc = CreateService();
        var torrent = new TorrentInfo { IsPrivate = true, Progress = 1, AmountLeft = 0, UploadSpeed = 0 };
        List<TorrentTracker> trackers = [new() { Url = "** [DHT] **", Tier = -1 }];
        svc.GetProtectionDecisions(torrent, trackers).Should().ContainSingle()
            .Which.UnknownReason.Should().Be("no-tracker-reported");
        svc.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
    }

    [Fact]
    public void AlternateAnnounceContinuityRetainsCreditButChangedEndpointDoesNot()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Uri = "tracker.example", Aliases = ["alternate.example"], Protection = new() { MinimumSeedHours = 48 } }]
        };
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, Mock.Of<ITorrentClientRegistry>(), clock: clock);
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "fixture",
            AddedOn = 1,
            CompletionOn = 2,
            State = "uploading",
            IsPrivate = true,
            Progress = 1,
            AmountLeft = 0,
            SeedingTime = 100,
            Ratio = 0,
            EndpointBinding = "client-endpoint"
        };
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }, new() { Url = "https://alternate.example/announce", Status = 1 }];
        service.GetProtectionDecisions(torrent, trackers, observe: true).Should().ContainSingle().Which.ObservedSeedSeconds.Should().Be(torrent.SeedingTime);
        clock.Advance(TimeSpan.FromSeconds(30));
        torrent.SeedingTime += 30;
        trackers[0].Status = 4;
        trackers[0].Msg = "Timed out";
        trackers[1].Status = 2;
        service.GetProtectionDecisions(torrent, trackers, observe: true).Should().ContainSingle().Which.ObservedSeedSeconds.Should().Be(torrent.SeedingTime);
        clock.Advance(TimeSpan.FromSeconds(30));
        torrent.SeedingTime += 30;
        trackers[1].Url = "https://alternate.example/changed-account";
        service.GetProtectionDecisions(torrent, trackers, observe: true).Should().ContainSingle().Which.ObservedSeedSeconds.Should().Be(torrent.SeedingTime);
    }

    [Theory]
    [InlineData(true, "protected")]
    [InlineData(false, "unknown")]
    public void ExplicitAlternateTrackerProvidesHealthWithoutWaivingProtection(bool configured, string expectedState)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Uri = "tracker.example", Aliases = configured ? ["alternate.example"] : [],
                Protection = new() { Enabled = true, CompletionMode = "time", MinimumSeedHours = 48 } }]
        };
        var service = CreateService(config);
        var torrent = new TorrentInfo { ClientInstanceId = "client", IsPrivate = true, Progress = 1, AmountLeft = 0, Ratio = 0, SeedingTime = 0 };
        List<TorrentTracker> trackers =
        [
            new() { Url = "https://tracker.example/announce", Status = 4, Msg = "Connection timed out" },
            new() { Url = "https://alternate.example/announce", Status = 2 }
        ];
        var decisions = service.GetProtectionDecisions(torrent, trackers);
        var decision = decisions.Single(d => d.Tracker == "tracker.example");
        decision.State.Should().Be(expectedState);
        decision.TrackerStatus.Should().Be(configured ? 2 : 4);
        service.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
    }

    [Fact]
    public void MatchedUnhealthyAndUnmatchedTrackers_BothKeepPrivateTorrentProtected()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            Trackers = [new() { Protection = new() { Enabled = true, CompletionMode = "ratio", AllowClientRatioClearance = true, MinimumRatio = 1 }, Uri = "tracker.example", }]
        };
        var svc = CreateService(config);
        var torrent = new TorrentInfo { ClientInstanceId = "client", IsPrivate = true, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Ratio = 2 };
        List<TorrentTracker> trackers =
        [
            new() { Url = "https://announce.tracker.example/path", Status = 1 },
            new() { Url = "https://unmatched.example/path?passkey=secret", Status = 2 }
        ];
        var decisions = svc.GetProtectionDecisions(torrent, trackers);
        decisions.Should().Contain(d => d.Tracker == "tracker.example" && d.State == "unknown"
            && d.UnknownReason == "tracker-accounting-unconfirmed" && d.Reason.Contains("Waiting for a healthy tracker response"));
        decisions.Should().Contain(d => d.Tracker == "unmatched.example" && d.UnknownReason == "no-matching-tracker-rule");
        svc.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
    }
}

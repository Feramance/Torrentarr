using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Host.Tests;

public class ProcessOrchestratorServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedCategoryRemovalReceivesExactObservedTorrent(bool superseded)
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture" };
        var target = new TorrentInfo
        {
            Hash = "failed",
            ClientInstanceId = "one",
            Category = config.Settings.FailedCategory,
            AddedOn = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds(),
            SavePath = "/downloads",
            ContentPath = "/downloads/failed",
            EndpointBinding = "fixture"
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (superseded)
            {
                var next = new TorrentarrConfig();
                next.Settings.RecheckCategory = next.Settings.FailedCategory;
                next.TorrentClients["one"] = new() { Host = "fixture" };
                // The native read returns despite a newly accepted conflicting revision.
                config.Apply(next, 1);
            }
            return [target];
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(true, false, 0));
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), deletion.Object);
        var method = typeof(ProcessOrchestratorService).GetMethod("ProcessSpecialCategoriesAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        using var configuration = config.BeginAutomationOperation();
        await (Task)method.Invoke(service, [CancellationToken.None, new HashSet<string> { "one" }])!;
        deletion.Verify(d => d.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == target.Hash && t.AddedOn == target.AddedOn
            && t.EndpointBinding == target.EndpointBinding && t.Category == target.Category), TorrentRemovalIntent.SeedingLimit,
            It.IsAny<CancellationToken>()), superseded ? Times.Never() : Times.Once());
        deletion.Verify(d => d.RemoveTorrentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("FAILED", "RECHECK", "failed", false, false, "")]
    [InlineData("FAILED", "RECHECK", "recheck", false, false, "")]
    [InlineData("", "RECHECK", "", false, false, "")]
    [InlineData("FAILED", "", "", false, false, "")]
    [InlineData("   ", "RECHECK", "", false, false, "")]
    [InlineData("FAILED", "RECHECK", "FAILED", true, false, "")]
    [InlineData("FAILED", "RECHECK", "RECHECK", false, true, "")]
    [InlineData("FAILED /Child", "RECHECK", "FAILED/Child", false, false, "")]
    [InlineData("FAILED /Child", "RECHECK", "FAILED /Child", true, false, "")]
    [InlineData("FAILED", "RECHECK /Child", "RECHECK/Child", false, false, "")]
    [InlineData("FAILED", "RECHECK /Child", "RECHECK /Child", false, true, "")]
    [InlineData("FAILED/Child", "RECHECK", "FAILED/ Child", false, false, "")]
    [InlineData("FAILED", "FAILED", "FAILED", false, false, "same")]
    [InlineData("FAILED", "RECHECK", "FAILED", false, false, "arr")]
    [InlineData("FAILED", "RECHECK", "RECHECK", false, false, "client")]
    [InlineData("FAILED", "RECHECK", "RECHECK", false, true, "arr")]
    [InlineData("FAILED", "RECHECK", "FAILED", true, false, "client")]
    [InlineData("FAILED /Child", "RECHECK", "FAILED /Child", true, false, "raw-distinct")]
    public async Task SpecialCategoryActionsAndCountsRequireExactNonemptyNativeCategory(
        string failed, string recheck, string observed, bool remove, bool check, string conflict)
    {
        var config = new TorrentarrConfig();
        config.Settings.FailedCategory = failed;
        config.Settings.RecheckCategory = recheck;
        config.Settings.IgnoreTorrentsYoungerThan = 0;
        config.TorrentClients["one"] = new() { Host = "fixture" };
        if (conflict == "arr") config.ArrInstances["radarr"] = new() { Category = "FAILED", Type = "radarr" };
        if (conflict == "client") config.TorrentClients["two"] = new() { ManagedCategories = ["RECHECK"] };
        if (conflict == "raw-distinct") config.ArrInstances["radarr"] = new() { Category = "FAILED/Child", Type = "radarr" };
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            Name = "fixture",
            ClientInstanceId = "one",
            Category = observed,
            AddedOn = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds(),
            State = "uploading",
            Tags = "",
            Progress = 1,
            AmountLeft = 0,
            Ratio = 1,
            SeedingTime = 3600,
            SavePath = "/downloads",
            ContentPath = "/downloads/fixture"
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(null, It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(true, false, 0));
        var states = new ProcessStateManager();
        states.Initialize("Failed", new() { Name = "Failed", Category = "old" });
        states.Initialize("Recheck", new() { Name = "Recheck", Category = "old" });
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states, deletion.Object);
        var method = typeof(ProcessOrchestratorService).GetMethod("ProcessSpecialCategoriesAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service, [CancellationToken.None, new HashSet<string> { "one" }])!;

        deletion.Verify(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()),
            remove ? Times.Once() : Times.Never());
        client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), check ? Times.Once() : Times.Never());
        var failedConflict = conflict is "same" or "arr";
        var recheckConflict = conflict is "same" or "client";
        states.GetState("Failed")!.CategoryCount.Should().Be(failedConflict ? null : remove ? 1 : 0);
        states.GetState("Recheck")!.CategoryCount.Should().Be(recheckConflict ? null : check ? 1 : 0);
        if (failedConflict) states.GetState("Failed")!.ObservationError.Should().Contain("conflicting processing roles");
        if (recheckConflict) states.GetState("Recheck")!.ObservationError.Should().Contain("conflicting processing roles");
        states.GetState("Failed")!.Category.Should().Be(string.IsNullOrWhiteSpace(failed) ? "" : failed);
        states.GetState("Recheck")!.Category.Should().Be(string.IsNullOrWhiteSpace(recheck) ? "" : recheck);
        states.GetState("Failed")!.MonitoredCategoryCount.Should().Be(string.IsNullOrWhiteSpace(failed) ? 0 : 1);
        states.GetState("Recheck")!.MonitoredCategoryCount.Should().Be(string.IsNullOrWhiteSpace(recheck) ? 0 : 1);
    }

    [Fact]
    public async Task FailedTargetChangesDoNotKeepCountsFromPreviousCategoryOnUnavailableClient()
    {
        var config = new TorrentarrConfig();
        config.Settings.FailedCategory = "FAILED";
        config.Settings.RecheckCategory = "RECHECK";
        config.Settings.IgnoreTorrentsYoungerThan = 3600;
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var client = new Mock<ITorrentClient>();
        var fresh = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        client.Setup(c => c.GetTorrentsAsync(null, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Hash = "one", Category = "FAILED", AddedOn = fresh },
                new() { Hash = "two", Category = "RECHECK", AddedOn = fresh }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var states = new ProcessStateManager();
        states.Initialize("Failed", new() { Name = "Failed", Category = "FAILED" });
        states.Initialize("Recheck", new() { Name = "Recheck", Category = "RECHECK" });
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states, Mock.Of<ISafeDeletionService>());
        var method = typeof(ProcessOrchestratorService).GetMethod("ProcessSpecialCategoriesAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Task Scan() => (Task)method.Invoke(service, [CancellationToken.None, new HashSet<string> { "one" }])!;
        await Scan();
        states.GetState("Failed")!.CategoryCount.Should().Be(1);
        states.GetState("Recheck")!.CategoryCount.Should().Be(1);

        var refresh = typeof(ProcessOrchestratorService).GetMethod("RefreshConfiguration",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        config.ArrInstances["radarr"] = new() { Type = "radarr", Category = "FAILED" };
        refresh.Invoke(service, null);
        states.GetState("Failed")!.CategoryCount.Should().BeNull();
        states.GetState("Failed")!.Category.Should().Be("FAILED");
        states.GetState("Failed")!.ObservationError.Should().Contain("conflicting processing roles");
        states.GetState("Failed")!.HandledLastPass.Should().BeNull();
        states.GetState("Failed")!.ObservedAt.Should().BeNull();
        states.GetState("Recheck")!.CategoryCount.Should().Be(1);

        config.Settings.FailedCategory = "NEW";
        client.Setup(c => c.GetTorrentsAsync(null, It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("fixture outage"));
        refresh.Invoke(service, null);
        // No new inventory read is needed to invalidate old-scope counts.
        client.Verify(c => c.GetTorrentsAsync(null, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once());
        states.GetState("Failed")!.CategoryCount.Should().BeNull();
        states.GetState("Failed")!.Category.Should().Be("NEW");
        states.GetState("Failed")!.HandledLastPass.Should().BeNull();
        states.GetState("Failed")!.ObservedAt.Should().BeNull();
        states.GetState("Failed")!.ObservationError.Should().NotBeNull();
        states.GetState("Recheck")!.CategoryCount.Should().Be(1);
        await Scan();
        states.GetState("Failed")!.CategoryCount.Should().BeNull();
        config.Settings.RecheckCategory = "";
        refresh.Invoke(service, null);
        states.GetState("Recheck")!.CategoryCount.Should().Be(0);
        states.GetState("Recheck")!.MonitoredCategoryCount.Should().Be(0);
        await Scan();
        states.GetState("Recheck")!.CategoryCount.Should().Be(0);
    }

    [Theory]
    [InlineData("native")]
    [InlineData("execution")]
    [InlineData("incomplete")]
    [InlineData("inspection")]
    [InlineData("timer")]
    [InlineData("offline")]
    [InlineData("disabled")]
    [InlineData("policy")]
    public async Task SpecialCategoryRecoveryRequiresFreshEvidenceFromTheAffectedClient(string scenario)
    {
        var config = new TorrentarrConfig();
        config.Settings.IgnoreTorrentsYoungerThan = 0;
        config.TorrentClients["fast"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 30 };
        config.TorrentClients["slow"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 600 };
        var fast = new Mock<ITorrentClient>();
        var slow = new Mock<ITorrentClient>();
        var target = new TorrentInfo
        {
            Hash = "slow-failed",
            Category = config.Settings.FailedCategory,
            ClientInstanceId = "slow",
            AddedOn = 1
        };
        fast.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        slow.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([target]);
        var clients = new Dictionary<string, ITorrentClient>(StringComparer.OrdinalIgnoreCase) { ["fast"] = fast.Object, ["slow"] = slow.Object };
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(() => clients);
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns((string id) => clients.GetValueOrDefault(id));
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var deletion = new Mock<ISafeDeletionService>();
        var result = new SafeDeletionResult(true, true, 0);
        deletion.Setup(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => result);
        var states = new ProcessStateManager();
        states.Initialize("Failed", new() { Name = "Failed" });
        states.Initialize("Recheck", new() { Name = "Recheck" });
        var clock = new ManualClock();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states, deletion.Object)
        { Clock = clock };
        var method = typeof(ProcessOrchestratorService).GetMethod("ProcessSpecialCategoriesAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var scans = new TorrentScanSchedule(clock);
        async Task Scan(params string[] expected)
        {
            var due = scans.TakeDue(TorrentScanSchedule.Intervals(config), config.Revision);
            due.Should().BeEquivalentTo(expected);
            await (Task)method.Invoke(service, [CancellationToken.None, due])!;
        }
        await Scan("fast", "slow");
        var failed = states.GetState("Failed")!;
        var recheck = states.GetState("Recheck")!;
        failed.ObservationError.Should().BeNull();
        failed.HandledLastPass.Should().Be(1);
        var completedAt = failed.ObservedAt;
        completedAt.Should().NotBeNull();

        clock.Advance(TimeSpan.FromSeconds(600));
        result = scenario switch
        {
            "execution" => new(false, true, 0, "native pre-delete execution incomplete", Deferred: true) { ExecutionFailed = true },
            "incomplete" => new(false, true, 0, "fresh recycle recovery evidence required", Deferred: true) { VerificationIncomplete = true },
            "inspection" => new(false, true, 0, Deferred: true) { RemovalDecision = new([new("removal.inspection-failed", "fixture", "retry")]) { InspectionError = new IOException("fixture") } },
            "timer" => new(false, true, 0, Deferred: true) { RemovalDecision = new([new("database.timer-contention", "fixture", "retry")]) },
            "policy" => new(false, true, 0, Deferred: true) { RemovalDecision = new([new("hnr.protected", "fixture", "keep")]) },
            _ => new(false, true, 0)
        };
        if (scenario is "native" or "disabled") result = new(false, true, 0, "native refusal") { NativeDeletionFailed = true };
        if (scenario == "offline") clients.Remove("slow");
        await Scan("fast", "slow");
        if (scenario == "policy")
        {
            failed.ObservationError.Should().BeNull();
            failed.HandledLastPass.Should().Be(0);
            return;
        }
        failed.ObservationError.Should().NotBeNull();
        failed.ObservedAt.Should().Be(completedAt);
        failed.HandledLastPass.Should().Be(1);
        failed.CategoryCount.Should().Be(1);
        if (scenario == "offline") recheck.ObservationError.Should().NotBeNull();

        clock.Advance(TimeSpan.FromSeconds(30));
        if (scenario == "disabled")
        {
            config.TorrentClients["slow"].Disabled = true;
            var refresh = typeof(ProcessOrchestratorService).GetMethod("RefreshConfiguration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            refresh.Invoke(service, null);
            failed.ObservationError.Should().BeNull("the affected client was explicitly retired");
            failed.ObservedAt.Should().Be(completedAt, "retirement is not a new successful inspection");
        }
        await Scan("fast");
        if (scenario == "disabled")
        {
            failed.ObservationError.Should().BeNull();
            failed.CategoryCount.Should().Be(0);
            return;
        }
        failed.ObservationError.Should().NotBeNull("a healthy fast-client scan has not verified the slow client");
        failed.ObservedAt.Should().Be(completedAt);
        failed.HandledLastPass.Should().Be(1);
        if (scenario != "offline") recheck.ObservationError.Should().BeNull("a failed removal is not a failed recheck inspection");
        else recheck.ObservationError.Should().NotBeNull("the slow client's inventory remains unavailable");
        deletion.Verify(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()),
            Times.Exactly(scenario == "offline" ? 1 : 2));

        clock.Advance(TimeSpan.FromSeconds(570));
        clients["slow"] = slow.Object;
        result = new(true, true, 0);
        await Scan("fast", "slow");
        failed.ObservationError.Should().BeNull();
        recheck.ObservationError.Should().BeNull();
        failed.ObservedAt.Should().BeAfter(completedAt!.Value);
        failed.HandledLastPass.Should().Be(1);
        deletion.Verify(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()),
            Times.Exactly(scenario == "offline" ? 2 : 3));
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("lost-reply")]
    [InlineData("accepted")]
    public async Task SpecialRecheckRecoveryRequiresExactDispatchEvidence(string outcome)
    {
        var config = new TorrentarrConfig(); config.Settings.IgnoreTorrentsYoungerThan = 0;
        config.TorrentClients["fast"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 30 };
        config.TorrentClients["slow"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 600 };
        var fast = new Mock<ITorrentClient>();
        var slow = new Mock<ITorrentClient>();
        slow.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var target = new TorrentInfo
        {
            Hash = "slow-check",
            Category = config.Settings.RecheckCategory,
            ClientInstanceId = "slow",
            AddedOn = 1,
            State = "uploading",
            Tags = "",
            Progress = 1,
            AmountLeft = 0,
            EndpointBinding = new string('A', 64),
            SavePath = "/fixture",
            ContentPath = "/fixture/item"
        };
        var torrents = new List<TorrentInfo>();
        fast.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        slow.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => torrents);
        slow.Setup(c => c.GetTorrentAsync(target.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(target);
        var nativeRequest = slow.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()));
        if (outcome == "lost-reply") nativeRequest.ThrowsAsync(new HttpRequestException("native reply lost"));
        else nativeRequest.ReturnsAsync(outcome == "accepted");
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fast"] = fast.Object, ["slow"] = slow.Object });
        registry.Setup(r => r.GetClient("fast")).Returns(fast.Object);
        registry.Setup(r => r.GetClient("slow")).Returns(slow.Object);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var states = new ProcessStateManager();
        states.Initialize("Failed", new() { Name = "Failed" }); states.Initialize("Recheck", new() { Name = "Recheck" });
        var clock = new ManualClock();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states, Mock.Of<ISafeDeletionService>())
        { Clock = clock };
        var method = typeof(ProcessOrchestratorService).GetMethod("ProcessSpecialCategoriesAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var scans = new TorrentScanSchedule(clock);
        Task Scan() => (Task)method.Invoke(service, [CancellationToken.None, scans.TakeDue(TorrentScanSchedule.Intervals(config), config.Revision)])!;
        await Scan();
        var recheck = states.GetState("Recheck")!;
        var observedAt = recheck.ObservedAt;
        observedAt.Should().NotBeNull();
        torrents.Add(target);
        clock.Advance(TimeSpan.FromSeconds(600));
        await Scan();
        slow.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
        if (outcome == "accepted")
        {
            recheck.ObservationError.Should().BeNull(); observedAt = recheck.ObservedAt;
        }
        else
        {
            recheck.ObservationError.Should().NotBeNull(); recheck.ObservedAt.Should().Be(observedAt);
        }
        states.GetState("Failed")!.ObservationError.Should().BeNull();
        clock.Advance(TimeSpan.FromSeconds(30));
        await Scan();
        if (outcome != "accepted") { recheck.ObservationError.Should().NotBeNull(); recheck.ObservedAt.Should().Be(observedAt); }
        else recheck.ObservationError.Should().BeNull();
        clock.Advance(TimeSpan.FromSeconds(570));
        await Scan(); // A due scan of the same target cannot prove an unknown dispatch succeeded.
        slow.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
        if (outcome != "accepted") { recheck.ObservationError.Should().NotBeNull(); recheck.ObservedAt.Should().Be(observedAt); }
        else recheck.ObservationError.Should().BeNull();
        if (outcome == "lost-reply")
        {
            target.State = "checkingUP";
            clock.Advance(TimeSpan.FromSeconds(600));
            await Scan(); // Positive exact native checking evidence verifies dispatch without repeating it.
            recheck.ObservationError.Should().BeNull();
            target.State = "uploading";
            clock.Advance(TimeSpan.FromSeconds(600));
            await Scan();
            recheck.ObservationError.Should().BeNull();
            MaintenanceRecovery.Read(db, target, "ExplicitRecheck").Stage.Should().Be("checked");
        }
        torrents.Clear();
        clock.Advance(TimeSpan.FromSeconds(600));
        await Scan(); // This unregistered mock cannot identify the endpoint from an empty inventory.
        recheck.ObservationError.Should().NotBeNull();
        var receiptKey = $"SLOW|SLOW-CHECK|endpoint:{target.EndpointBinding}|recovery:ExplicitRecheck";
        db.MaintenanceState.AsNoTracking().Any(row => row.Key == receiptKey).Should().BeTrue();
        // A fresh inventory positively bound to this endpoint proves that its affected torrent is absent.
        torrents.Add(new TorrentInfo
        {
            Hash = "unrelated",
            ClientInstanceId = "slow",
            Category = "movies",
            State = "uploading",
            EndpointBinding = target.EndpointBinding,
            AddedOn = 2,
            Tags = "",
            Progress = 1,
            AmountLeft = 0
        });
        clock.Advance(TimeSpan.FromSeconds(600));
        await Scan();
        recheck.ObservationError.Should().BeNull();
        db.MaintenanceState.AsNoTracking().Any(row => row.Key == receiptKey).Should().BeFalse();
        recheck.CategoryCount.Should().Be(0);
        recheck.ObservedAt.Should().BeAfter(observedAt!.Value);
        slow.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Theory]
    [InlineData("checking")]
    [InlineData("category-exit")]
    [InlineData("absence")]
    [InlineData("missing-category")]
    [InlineData("duplicate")]
    public async Task SpecialRecheckInventoryStartedBeforeClaimCannotConfirmOrRetireIt(string evidence)
    {
        var config = new TorrentarrConfig(); config.Settings.IgnoreTorrentsYoungerThan = 0;
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            Name = "fixture",
            Category = evidence == "category-exit" ? "movies" : config.Settings.RecheckCategory,
            State = "checkingUP",
            ClientInstanceId = "one",
            AddedOn = 1,
            Tags = "",
            Progress = 1,
            AmountLeft = 0,
            SavePath = "/fixture",
            ContentPath = "/fixture/item"
        };
        var malformed = evidence is "missing-category" or "duplicate";
        if (evidence == "missing-category") torrent.Category = null!;
        var failedSibling = new TorrentInfo { Hash = "failed-sibling", Category = config.Settings.FailedCategory, AddedOn = 1, ClientInstanceId = "one" };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        const string key = "ONE|FIXTURE|recovery:ExplicitRecheck";
        string? raw = null;
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (raw == null)
            {
                var now = DateTimeOffset.UtcNow;
                raw = Newtonsoft.Json.JsonConvert.SerializeObject(new RecoveryIncident
                {
                    AddedOn = torrent.AddedOn,
                    Stage = "requested",
                    RequestedAt = now,
                    DispatchStartedAt = now,
                    DispatchConfirmed = false,
                    Attempts = 1,
                    RequestExpiresAt = now.AddHours(1)
                });
                db.MaintenanceState.Add(new() { Key = key, Data = raw }); db.SaveChanges();
            }
            if (malformed) return evidence == "duplicate" ? [torrent, torrent, failedSibling] : [torrent, failedSibling];
            return evidence == "absence" ? [] : [torrent];
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var states = new ProcessStateManager();
        states.Initialize("Failed", new() { Name = "Failed" }); states.Initialize("Recheck", new() { Name = "Recheck" });
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(true, true, 0));
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states, deletion.Object);
        var method = typeof(ProcessOrchestratorService).GetMethod("ProcessSpecialCategoriesAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Task Scan() => (Task)method.Invoke(service, [CancellationToken.None, new HashSet<string> { "one" }])!;
        await Scan();
        db.MaintenanceState.AsNoTracking().Single(r => r.Key == key).Data.Should().Be(raw);
        var recheck = states.GetState("Recheck")!;
        recheck.ObservationError.Should().NotBeNull(); recheck.ObservedAt.Should().BeNull();
        states.GetState("Failed")!.ObservationError.Should().BeNull();
        await Scan();
        if (malformed)
        {
            recheck.ObservationError.Should().NotBeNull(); recheck.ObservedAt.Should().BeNull();
            db.MaintenanceState.AsNoTracking().Single(r => r.Key == key).Data.Should().Be(raw);
            states.GetState("Failed")!.ObservationError.Should().BeNull();
            deletion.Verify(d => d.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == failedSibling.Hash), TorrentRemovalIntent.SeedingLimit,
                It.IsAny<CancellationToken>()), Times.Exactly(2));
            malformed = false; torrent.Category = config.Settings.RecheckCategory;
            await Scan();
        }
        recheck.ObservationError.Should().BeNull(); recheck.ObservedAt.Should().NotBeNull();
        if (evidence is "checking" or "missing-category" or "duplicate")
        {
            var state = MaintenanceRecovery.Read(db, torrent, "ExplicitRecheck");
            state.Stage.Should().Be("checking"); state.DispatchConfirmed.Should().BeTrue();
        }
        else db.MaintenanceState.AsNoTracking().Any(r => r.Key == key).Should().BeFalse();
        client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("recheck")]
    [InlineData("recheck-post-claim")]
    [InlineData("recheck-observation")]
    [InlineData("cancel")]
    [InlineData("retired")]
    [InlineData("config")]
    public async Task SpecialCategoryItemExceptionsDoNotStopHealthySiblingsOrDispatchStaleActions(string scenario)
    {
        var config = new TorrentarrConfig(); config.Settings.IgnoreTorrentsYoungerThan = 0;
        config.TorrentClients["one"] = new() { Host = "fixture" };
        TorrentInfo Target(string hash, string category) => new()
        {
            Hash = hash,
            Name = hash,
            ClientInstanceId = "one",
            Category = category,
            AddedOn = 1,
            State = "uploading",
            Tags = "",
            Progress = 1,
            AmountLeft = 0,
            EndpointBinding = new string('A', 64),
            SavePath = "/fixture",
            ContentPath = "/fixture/" + hash
        };
        var failedFirst = Target("failed-first", config.Settings.FailedCategory);
        var failedSibling = Target("failed-sibling", config.Settings.FailedCategory);
        var recheckFirst = Target("recheck-first", config.Settings.RecheckCategory);
        var recheckSibling = Target("recheck-sibling", config.Settings.RecheckCategory);
        var torrents = new List<TorrentInfo> { failedFirst, failedSibling, recheckFirst };
        if (scenario is "recheck" or "recheck-post-claim") torrents.Add(recheckSibling);
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var inventoryReads = 0;
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            inventoryReads++;
            if (scenario == "recheck" && inventoryReads == 2 || scenario == "recheck-post-claim" && inventoryReads == 3)
                throw new HttpRequestException("recheck inventory failed before dispatch");
            return torrents;
        });
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => torrents.Single(t => t.Hash == hash));
        client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        ITorrentClient? current = client.Object;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(() => current == null ? new Dictionary<string, ITorrentClient>()
            : new Dictionary<string, ITorrentClient> { ["one"] = current });
        registry.Setup(r => r.GetClient("one")).Returns(() => current);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        string priorKey = $"ONE|{recheckFirst.Hash.ToUpperInvariant()}|endpoint:{recheckFirst.EndpointBinding}|recovery:ExplicitRecheck";
        const string priorData = "{\"AddedOn\":1,\"EndpointBinding\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\",\"Stage\":\"new\"}";
        if (scenario is "recheck-observation" or "recheck-post-claim")
        {
            db.MaintenanceState.Add(new()
            {
                Key = priorKey,
                Data = scenario == "recheck-observation" ? "malformed receipt" : priorData
            });
            db.SaveChanges();
        }
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        using var cts = new CancellationTokenSource();
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TorrentInfo torrent, TorrentRemovalIntent _, CancellationToken token) =>
            {
                if (torrent.Hash == failedFirst.Hash)
                {
                    if (scenario == "failed") throw new IOException("failed item receipt could not be read");
                    if (scenario == "cancel") cts.Cancel();
                    if (scenario == "retired") current = null;
                    if (scenario == "config")
                    {
                        var next = new TorrentarrConfig(); next.TorrentClients["one"] = new() { Host = "fixture" };
                        next.Settings.FailedCategory = "new"; config.Apply(next, 1);
                    }
                }
                return new SafeDeletionResult(true, true, 0);
            });
        var states = new ProcessStateManager();
        states.Initialize("Failed", new() { Name = "Failed" }); states.Initialize("Recheck", new() { Name = "Recheck" });
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states, deletion.Object);
        var method = typeof(ProcessOrchestratorService).GetMethod("ProcessSpecialCategoriesAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        using var configuration = config.BeginAutomationOperation();
        Task Scan() => (Task)method.Invoke(service, [cts.Token, new HashSet<string> { "one" }])!;
        if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Scan);
        else await Scan();
        deletion.Verify(d => d.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == failedFirst.Hash), TorrentRemovalIntent.SeedingLimit,
            It.IsAny<CancellationToken>()), Times.Once());
        if (scenario is "cancel" or "retired" or "config")
        {
            deletion.Verify(d => d.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == failedSibling.Hash), TorrentRemovalIntent.SeedingLimit,
                It.IsAny<CancellationToken>()), Times.Never());
            client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
            states.GetState("Failed")!.ObservedAt.Should().BeNull();
            states.GetState("Recheck")!.ObservedAt.Should().BeNull();
            return;
        }
        deletion.Verify(d => d.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == failedSibling.Hash), TorrentRemovalIntent.SeedingLimit,
            It.IsAny<CancellationToken>()), Times.Once());
        client.Verify(c => c.RecheckTorrentsAsync(It.Is<List<string>>(hashes => hashes.SequenceEqual(new[] { scenario == "failed" ? recheckFirst.Hash : recheckSibling.Hash })),
            It.IsAny<CancellationToken>()), scenario == "recheck-observation" ? Times.Never() : Times.Once());
        client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()),
            scenario == "recheck-observation" ? Times.Never() : Times.Once());
        var failed = states.GetState("Failed")!;
        var recheck = states.GetState("Recheck")!;
        if (scenario == "failed")
        {
            failed.ObservationError.Should().NotBeNull(); failed.ObservedAt.Should().BeNull();
            recheck.ObservationError.Should().BeNull(); recheck.HandledLastPass.Should().Be(1);
        }
        else
        {
            failed.ObservationError.Should().BeNull(); failed.HandledLastPass.Should().Be(2);
            recheck.ObservationError.Should().NotBeNull(); recheck.ObservedAt.Should().BeNull();
        }
        if (scenario == "recheck-post-claim")
        {
            db.MaintenanceState.AsNoTracking().Single(r => r.Key == priorKey).Data.Should().Be(priorData);
            torrents.Remove(recheckSibling); // The accepted sibling has positively exited; the original target can retry.
            await Scan();
            recheck.ObservationError.Should().BeNull(); recheck.ObservedAt.Should().NotBeNull();
            client.Verify(c => c.RecheckTorrentsAsync(It.Is<List<string>>(hashes => hashes.SequenceEqual(new[] { recheckFirst.Hash })),
                It.IsAny<CancellationToken>()), Times.Once());
        }
    }

    [Theory]
    [InlineData("special", "success")]
    [InlineData("special", "failure")]
    [InlineData("category", "success")]
    [InlineData("category", "failure")]
    [InlineData("priority", "success")]
    [InlineData("priority", "fallback")]
    [InlineData("priority", "failure")]
    [InlineData("category", "shutdown")]
    public async Task InventoryObservation_OnlyConfirmedAbsenceOrPresentInterruptionFencesTimers(string operation, string outcome)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        var seen = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10;
        foreach (var (client, hash, category) in new[] { ("ONE", "MISSING", "movies"), ("ONE", "OTHER", "tv"), ("ONE", "PRESENT-UP", "tv"), ("ONE", "PRESENT-DL", "tv"), ("ONE", "PRESENT-MOVIE", "movies"), ("SIBLING", "MISSING", "movies") })
        {
            foreach (var kind in new[] { "download-observation", "upload", "download" })
                db.TorrentTimers.Add(new()
                {
                    Client = client,
                    Hash = hash,
                    AddedOn = 1,
                    Category = category,
                    Kind = kind,
                    Evidence = "fixture",
                    ObservedAtUtc = seen,
                    StartedAtUtc = seen,
                    ExpiresAtUtc = seen + 60
                });
        }
        await db.SaveChangesAsync();
        using var ct = new CancellationTokenSource();
        var clientMock = new Mock<ITorrentClient>();
        // The complete response contains an unmanaged category; local filtering must not retire it.
        List<TorrentInfo> full =
        [
            new() { Hash = "present-up", AddedOn = 1, Category = "tv", State = "stalledUP", Progress = 1, NumSeeds = 0, NumLeechs = 0, Uploaded = 0 },
            new() { Hash = "present-dl", AddedOn = 1, Category = "tv", State = "stalledDL", Progress = 0.3 },
            new() { Hash = "present-movie", AddedOn = 1, Category = "movies", State = "stalledUP", Progress = 1, NumSeeds = 0, NumLeechs = 0, Uploaded = 0 }
        ];
        clientMock.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? category, string? _, CancellationToken _) => category == null ? full : full.Where(t => t.Category == category).ToList());
        if (outcome == "failure")
            clientMock.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("fixture read failure"));
        if (outcome == "fallback")
            clientMock.Setup(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>())).ThrowsAsync(new NotSupportedException());
        if (outcome == "shutdown") ct.Cancel();
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = clientMock.Object });
        registry.Setup(r => r.GetClient("one")).Returns(clientMock.Object);
        var seeding = Mock.Of<ISeedingService>();
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(seeding).BuildServiceProvider();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var categories = new HashSet<string> { "movies" };
        var clients = new HashSet<string> { "one" };
        var method = typeof(ProcessOrchestratorService).GetMethod(operation switch
        {
            "special" => "ProcessSpecialCategoriesAsync",
            "category" => "PreSortTrackerTagSyncAsync",
            _ => "SortManagedTorrentsByTrackerPriorityAsync"
        },
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        object[] args = operation switch
        {
            "special" => [ct.Token, clients],
            "category" => [seeding, categories, clients, ct.Token],
            _ => [categories, clients, ct.Token]
        };
        if (outcome == "shutdown")
            await FluentActions.Awaiting(() => (Task)method.Invoke(service, args)!).Should().ThrowAsync<OperationCanceledException>();
        else await (Task)method.Invoke(service, args)!;
        var timers = db.TorrentTimers.AsNoTracking().ToList();
        timers.Where(t => t.Client == "SIBLING").Should().OnlyContain(t => t.StartedAtUtc == seen);
        foreach (var timer in timers.Where(t => t.Client == "ONE"))
        {
            bool reset = outcome is "success" or "fallback"
                    && (timer.Hash switch
                    {
                        "PRESENT-MOVIE" => timer.Kind == "download-observation",
                        "PRESENT-UP" => operation != "category" && timer.Kind == "download-observation",
                        "PRESENT-DL" => operation != "category" && timer.Kind == "upload",
                        _ => operation != "category"
                    });
            // Only a successful complete inventory establishes absence; a failed read or category-filtered omission does not.
            // An incompatible observed state only interrupts the relevant observation clock.
            timer.StartedAtUtc.Should().Be(reset ? 0 : seen, $"{operation}/{outcome}/{timer.Hash}/{timer.Kind}");
        }
        if (outcome == "fallback")
            clientMock.Verify(c => c.GetTorrentsAsync(null, "added_on", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TrackerSort_OnlyMovesTorrentsMatchingAnEnabledRule()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new()
        {
            ManagedCategories = ["movies"],
            Trackers =
            [
                new() { Uri = "low.example", SortTorrents = true, Priority = 1 },
                new() { Uri = "high.example", SortTorrents = true, Priority = 2, AddTags = ["high"] },
                new() { Uri = "disabled.example", Priority = 100 }
            ]
        };
        var client = new Mock<ITorrentClient>();
        List<TorrentInfo> inventory =
        [
            new() { Hash = "low", Category = "movies", Priority = 1, AddedOn = 1, State = "downloading" },
            new() { Hash = "unmatched", Category = "movies", Priority = 2, AddedOn = 1, State = "downloading" },
            new() { Hash = "high", Category = "movies", Priority = 3, Tags = "high", AddedOn = 1, State = "downloading" }
        ];
        client.Setup(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>())).ReturnsAsync(inventory);
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) => inventory.Single(t => t.Hash == hash));
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) =>
                [new() { Url = $"https://{(hash == "low" ? "low" : "disabled")}.example/announce" }]);
        var moved = new List<string>();
        client.Setup(c => c.SetTopPriorityAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((hash, _) => moved.Add(hash)).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance, config, registry.Object,
            provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var method = typeof(ProcessOrchestratorService).GetMethod("SortManagedTorrentsByTrackerPriorityAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service, [new HashSet<string> { "movies" }, new HashSet<string> { "one" }, CancellationToken.None])!;

        moved.Should().Equal("low", "high");
    }

    [Theory]
    [InlineData("sync", false)]
    [InlineData("sort", false)]
    [InlineData("sync", true)]
    [InlineData("sort", true)]
    public async Task TrackerPolicyUsesOnlyExactOwnedClientCategories(string operation, bool matchSubcategories)
    {
        var config = new TorrentarrConfig();
        var rules = new List<TrackerConfig>
        {
            new() { Uri = "low.example", SortTorrents = true, Priority = 1 },
            new() { Uri = "high.example", SortTorrents = true, Priority = 2 }
        };
        config.TorrentClients["one"] = new() { ManagedCategories = ["Movies"], MatchSubcategories = matchSubcategories, Trackers = rules };
        config.TorrentClients["two"] = new() { ManagedCategories = ["other"], Trackers = rules };
        static TorrentInfo Target(string client, string hash, string category, int position) => new()
        {
            ClientInstanceId = client,
            Hash = hash,
            Category = category,
            Priority = position,
            AddedOn = 1,
            EndpointBinding = client,
            Tags = "",
            State = "downloading"
        };
        var one = new[] { Target("one", "low", "Movies", 1), Target("one", "high", "Movies", 2),
            Target("one", "lower", "movies", 3), Target("one", "descendant", "Movies/child", 4) };
        var two = new[] { Target("two", "low", "Movies", 1), Target("two", "high", "Movies", 2) };
        Mock<ITorrentClient> Client(TorrentInfo[] inventory)
        {
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            // qBit category queries may return descendants even when Torrentarr matching is disabled.
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string? category, string? _, CancellationToken _) => inventory.Where(t => category == null
                    || t.Category == category || t.Category.StartsWith(category + "/", StringComparison.Ordinal)).ToList());
            client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string hash, CancellationToken _) => inventory.SingleOrDefault(t => t.Hash == hash));
            client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string hash, CancellationToken _) => [new() { Url = $"https://{(hash == "low" ? "low" : "high")}.example/announce" }]);
            client.Setup(c => c.SetTopPriorityAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            return client;
        }
        var a = Client(one); var b = Client(two);
        var registry = new Mock<ITorrentClientRegistry>();
        var clients = new Dictionary<string, ITorrentClient> { ["one"] = a.Object, ["two"] = b.Object };
        registry.Setup(r => r.GetAllClients()).Returns(clients);
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns((string id) => clients.GetValueOrDefault(id));
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Movies" };
        var ids = clients.Keys.ToHashSet();
        if (operation == "sync")
        {
            var seeding = new Mock<ISeedingService>();
            var method = typeof(ProcessOrchestratorService).GetMethod("PreSortTrackerTagSyncAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            await (Task)method.Invoke(service, [seeding.Object, categories, ids, CancellationToken.None])!;
            seeding.Verify(s => s.ApplyTrackerActionsForTorrentAsync(It.Is<TorrentInfo>(t => t.ClientInstanceId == "one" && (t.Hash == "low" || t.Hash == "high")), It.IsAny<CancellationToken>()), Times.Exactly(2));
            seeding.Verify(s => s.ApplyTrackerActionsForTorrentAsync(It.Is<TorrentInfo>(t => t.ClientInstanceId != "one" || t.Hash == "lower"), It.IsAny<CancellationToken>()), Times.Never());
            seeding.Verify(s => s.ApplyTrackerActionsForTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == "descendant"), It.IsAny<CancellationToken>()), matchSubcategories ? Times.Once() : Times.Never());
        }
        else
        {
            var method = typeof(ProcessOrchestratorService).GetMethod("SortManagedTorrentsByTrackerPriorityAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            await (Task)method.Invoke(service, [categories, ids, CancellationToken.None])!;
            a.Verify(c => c.SetTopPriorityAsync("low", It.IsAny<CancellationToken>()), Times.Once());
            a.Verify(c => c.SetTopPriorityAsync("high", It.IsAny<CancellationToken>()), Times.Once());
            a.Verify(c => c.SetTopPriorityAsync("lower", It.IsAny<CancellationToken>()), Times.Never());
            a.Verify(c => c.SetTopPriorityAsync("descendant", It.IsAny<CancellationToken>()), matchSubcategories ? Times.Once() : Times.Never());
            b.Verify(c => c.SetTopPriorityAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        }
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("absent")]
    [InlineData("config")]
    public async Task PreSortTrackerFailureKeepsHealthySiblingWorkAndDefersOnlyAffectedClientOrdering(string scenario)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients.Clear();
        foreach (var id in new[] { "bad-client", "healthy-client" }) config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        TorrentInfo Item(string client, string hash) => new() { ClientInstanceId = client, Hash = hash, AddedOn = 1, Category = "movies", Tags = "", State = "downloading" };
        var bad = Item("bad-client", "bad"); var sibling = Item("bad-client", "sibling"); var healthy = Item("healthy-client", "healthy");
        Mock<ITorrentClient> Client(params TorrentInfo[] torrents)
        {
            var mock = new Mock<ITorrentClient>();
            mock.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            mock.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(torrents.ToList());
            mock.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) => torrents.SingleOrDefault(t => t.Hash == hash));
            return mock;
        }
        var badClient = Client(bad, sibling); var healthyClient = Client(healthy);
        var clients = new Dictionary<string, ITorrentClient> { ["bad-client"] = badClient.Object, ["healthy-client"] = healthyClient.Object };
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(clients);
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns((string id) => clients.GetValueOrDefault(id));
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var seeding = new Mock<ISeedingService>();
        Exception failure = scenario switch
        {
            "absent" => new NativeTorrentAbsentException(),
            "config" => new ConfigurationBusyException("Fixture configuration deferral"),
            _ => new IOException("Synthetic tracker request failure")
        };
        seeding.Setup(s => s.ApplyTrackerActionsForTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == bad.Hash), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(seeding.Object).BuildServiceProvider();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var method = typeof(ProcessOrchestratorService).GetMethod("PreSortTrackerTagSyncAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var result = await (Task<(HashSet<string> DeferredClients, List<Exception> Failures)>)method.Invoke(service,
            [seeding.Object, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "movies" }, clients.Keys.ToHashSet(), CancellationToken.None])!;
        if (scenario == "absent") result.DeferredClients.Should().BeEmpty();
        else result.DeferredClients.Should().Equal("bad-client");
        if (scenario == "failure") result.Failures.Should().Equal(failure);
        else result.Failures.Should().BeEmpty();
        foreach (var torrent in new[] { bad, sibling, healthy })
            seeding.Verify(s => s.ApplyTrackerActionsForTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), It.IsAny<CancellationToken>()), Times.Once);
        // A genuine tracker failure cannot escape the policy step and prevent later free-space work.
        var policy = typeof(ProcessOrchestratorService).GetMethod("ProcessTorrentPolicyAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)policy.Invoke(service, [new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "movies" }, clients.Keys.ToHashSet(), CancellationToken.None])!;
        badClient.Verify(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>()), scenario == "absent" ? Times.Once() : Times.Never());
        healthyClient.Verify(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("ignored")]
    [InlineData("readded")]
    [InlineData("moved")]
    [InlineData("seeding")]
    [InlineData("rule")]
    [InlineData("unchanged")]
    public async Task TrackerPriorityRechecksReviewedTargetAfterEarlierTrackerReads(string scenario)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new()
        {
            ManagedCategories = ["movies"],
            Trackers =
        [new() { Uri = "low.example", SortTorrents = true, Priority = 1 }, new() { Uri = "high.example", SortTorrents = true, Priority = 2 }]
        };
        TorrentInfo Target(string hash, int priority) => new()
        {
            Hash = hash,
            Category = "movies",
            State = "downloading",
            Priority = priority,
            AddedOn = 1,
            EndpointBinding = "one",
            Tags = "",
            ClientInstanceId = "one"
        };
        var stale = Target("low", 1); var high = Target("high", 2);
        var live = Target("low", 1);
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>())).ReturnsAsync([stale, high]);
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) => hash == "low" ? live : high);
        var changed = false;
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) =>
        {
            if (hash == "high")
            {
                changed = true;
                switch (scenario)
                {
                    case "ignored": live.Tags = TorrentInfo.ManualIgnoreTag; break;
                    case "readded": live.AddedOn++; break;
                    case "moved": live.Category = "other"; break;
                    case "seeding": live.State = "uploading"; break;
                }
            }
            return [new TorrentTracker { Url = $"https://{(hash == "low" && changed && scenario == "rule" ? "other" : hash)}.example/announce" }];
        });
        client.Setup(c => c.SetTopPriorityAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var method = typeof(ProcessOrchestratorService).GetMethod("SortManagedTorrentsByTrackerPriorityAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service, [new HashSet<string> { "movies" }, new HashSet<string> { "one" }, CancellationToken.None])!;
        client.Verify(c => c.SetTopPriorityAsync("low", It.IsAny<CancellationToken>()), scenario == "unchanged" ? Times.Once() : Times.Never());
        client.Verify(c => c.SetTopPriorityAsync("high", It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task TrackerSort_ShutdownCancellationPropagatesWithoutErrorOrFallback()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cancellation.Token));
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        var entries = new Mock<Microsoft.Extensions.Logging.ILogger>();
        var factory = new Mock<Microsoft.Extensions.Logging.ILoggerFactory>();
        factory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(entries.Object);
        var logger = new Microsoft.Extensions.Logging.Logger<ProcessOrchestratorService>(factory.Object);
        using var provider = new ServiceCollection().BuildServiceProvider();
        using var service = new ProcessOrchestratorService(logger, new(), registry.Object,
            provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var method = typeof(ProcessOrchestratorService).GetMethod("SortManagedTorrentsByTrackerPriorityAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await FluentActions.Awaiting(() => (Task)method.Invoke(service,
            [new HashSet<string> { "movies" }, new HashSet<string> { "one" }, cancellation.Token])!)
            .Should().ThrowAsync<OperationCanceledException>();
        client.Verify(c => c.GetTorrentsAsync(null, "added_on", It.IsAny<CancellationToken>()), Times.Never());
        entries.Invocations.Where(i => i.Method.Name == "Log").Should().NotContain(i =>
            (Microsoft.Extensions.Logging.LogLevel)i.Arguments[0]! == Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrackerSort_ConfigurationDeferralDoesNotRetryOrReportAProcessingError(bool configurationBusy)
    {
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>()))
            .ThrowsAsync(configurationBusy ? new ConfigurationBusyException("fixture configuration changed") : new IOException("fixture read failure"));
        client.Setup(c => c.GetTorrentsAsync(null, "added_on", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("fixture fallback failed"));
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        var entries = new Mock<Microsoft.Extensions.Logging.ILogger>();
        var factory = new Mock<Microsoft.Extensions.Logging.ILoggerFactory>();
        factory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(entries.Object);
        var logger = new Microsoft.Extensions.Logging.Logger<ProcessOrchestratorService>(factory.Object);
        using var provider = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()))
            .BuildServiceProvider();
        using var service = new ProcessOrchestratorService(logger, new(), registry.Object,
            provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var method = typeof(ProcessOrchestratorService).GetMethod("SortManagedTorrentsByTrackerPriorityAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service, [new HashSet<string> { "movies" }, new HashSet<string> { "one" }, CancellationToken.None])!;
        client.Verify(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>()), Times.Once());
        client.Verify(c => c.GetTorrentsAsync(null, "added_on", It.IsAny<CancellationToken>()), configurationBusy ? Times.Never() : Times.Once());
        entries.Invocations.Where(i => i.Method.Name == "Log" && (Microsoft.Extensions.Logging.LogLevel)i.Arguments[0]! == Microsoft.Extensions.Logging.LogLevel.Error)
            .Should().HaveCount(configurationBusy ? 0 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreeSpace_ConfigSaveWakesSingleManagerAndRefreshesClientMonitors(bool removeCategories)
    {
        var config = new TorrentarrConfig();
        config.Settings.LoopSleepTimer = 3600;
        config.TorrentClients["one"] = new() { Host = "localhost", UserName = "test", Password = "test", ManagedCategories = ["movies"] };
        config.TorrentClients["two"] = new() { Host = "localhost", UserName = "test", Password = "test", ManagedCategories = ["tv"] };
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>());
        registry.Setup(r => r.IsConnected()).Returns(true);
        var passes = 0;
        var manager = new Mock<IFreeSpaceService>();
        manager.Setup(m => m.ProcessScheduledAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlySet<string> categories, TorrentScanSchedule _, CancellationToken _) =>
            {
                Interlocked.Increment(ref passes);
                return Task.FromResult(new FreeSpacePassResult(0, 0, 0, categories.Count > 0 && TorrentPolicyHelper.EnableFreeSpace(config)));
            });
        using var provider = new ServiceCollection().AddSingleton(manager.Object).BuildServiceProvider();
        var states = new ProcessStateManager();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states, Mock.Of<ISafeDeletionService>());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 1);
            manager.Verify(m => m.ProcessScheduledAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()), Times.Once);
            config.TorrentClients["one"].FreeSpace = [new() { Path = Path.GetTempPath(), Limit = "1G", Enabled = true }];
            config.TorrentClients["two"].FreeSpace = [new() { Path = Path.GetTempPath(), Limit = "2G", Enabled = true }];
            service.NotifyConfigurationChanged();
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 2 && states.GetState("FreeSpaceManager")!.Alive);
            manager.Verify(m => m.ProcessScheduledAsync(It.Is<IReadOnlySet<string>>(c => c.Contains("movies") && c.Contains("tv")), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            if (removeCategories)
            {
                foreach (var client in config.TorrentClients.Values) client.ManagedCategories = [];
                TorrentPolicyHelper.InvalidateMonitoredPolicyCategoriesCache(config);
            }
            else foreach (var client in config.TorrentClients.Values) client.FreeSpace[0].Enabled = false;
            service.NotifyConfigurationChanged();
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 3 && !states.GetState("FreeSpaceManager")!.Alive);
            manager.Verify(m => m.ProcessScheduledAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientScans_UseIndependentIntervalsRegardlessOfDatabaseRefresh(bool failFirstPass)
    {
        var config = new TorrentarrConfig();
        config.Settings.LoopSleepTimer = 3600;
        config.TorrentClients["fast"] = new() { Host = "fixture", UserName = "test", Password = "test", TorrentScanIntervalSeconds = 5 };
        config.TorrentClients["slow"] = new() { Host = "fixture", UserName = "test", Password = "test", TorrentScanIntervalSeconds = 120 };
        config.TorrentClients["fast"].ManagedCategories = ["movies"];
        config.TorrentClients["fast"].Trackers = [new() { SortTorrents = true }];
        var fast = new Mock<ITorrentClient>();
        var slow = new Mock<ITorrentClient>();
        foreach (var client in new[] { fast, slow })
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        slow.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Category = config.Settings.FailedCategory, AddedOn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() },
                new() { Category = config.Settings.RecheckCategory, AddedOn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }]);
        var clock = new ManualClock();
        var attempts = 0;
        var readsAtLastFastFetch = 0;
        fast.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Volatile.Write(ref readsAtLastFastFetch, clock.Reads);
                var attempt = Interlocked.Increment(ref attempts);
                return attempt == 1 && failFirstPass
                    ? Task.FromException<List<TorrentInfo>>(new IOException("temporary failure"))
                    : Task.FromResult(new List<TorrentInfo>());
            });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fast"] = fast.Object, ["slow"] = slow.Object });
        registry.Setup(r => r.GetClient("fast")).Returns(fast.Object);
        registry.Setup(r => r.GetClient("slow")).Returns(slow.Object);
        registry.Setup(r => r.IsConnected()).Returns(true);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var states = new ProcessStateManager();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states,
            Mock.Of<ISafeDeletionService>())
        { Clock = clock };
        await service.StartAsync(CancellationToken.None);
        try
        {
            // Wait until the loop has finished the pass and computed its sleep deadline.
            await WaitUntilAsync(() => Volatile.Read(ref attempts) == 3 &&
                clock.Reads >= Volatile.Read(ref readsAtLastFastFetch) + 4);
            // Only fast owns movies. Slow still observes special categories and its full inventory.
            fast.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
            slow.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            slow.Verify(c => c.GetTorrentsAsync("movies", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never());
            clock.Advance(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => Volatile.Read(ref attempts) == 6 &&
                clock.Reads >= Volatile.Read(ref readsAtLastFastFetch) + 4);
            slow.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            states.GetState("Failed")!.CategoryCount.Should().Be(1);
            states.GetState("Recheck")!.CategoryCount.Should().Be(1);
            clock.Advance(TimeSpan.FromSeconds(115));
            await WaitUntilAsync(() => slow.Invocations.Count(i => i.Method.Name == nameof(ITorrentClient.GetTorrentsAsync)) == 4);
            config.TorrentClients.Remove("slow");
            service.NotifyConfigurationChanged();
            await WaitUntilAsync(() => states.GetState("Failed")!.CategoryCount == 0 && states.GetState("Recheck")!.CategoryCount == 0);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task FreeSpace_ReconnectionWakesManagerBeforeNextDeadline()
    {
        var config = new TorrentarrConfig();
        config.Settings.LoopSleepTimer = 3600;
        config.TorrentClients["one"] = new()
        {
            Type = "fake",
            Host = "fixture",
            UserName = "test",
            Password = "test",
            ManagedCategories = ["movies"],
            FreeSpace = [new() { Path = Path.GetTempPath(), Enabled = true, Limit = "1G" }]
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.2");
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(client.Object);
        using var registry = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var passes = 0;
        var manager = new Mock<IFreeSpaceService>();
        manager.Setup(m => m.ProcessScheduledAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref passes);
                return Task.FromResult(new FreeSpacePassResult(0, 0, 0, true));
            });
        using var provider = new ServiceCollection().AddSingleton(manager.Object).AddSingleton(db).BuildServiceProvider();
        var clock = new ManualClock();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry, provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(),
            Mock.Of<ISafeDeletionService>())
        { Clock = clock };
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 1);
            var reads = clock.Reads;
            await WaitUntilAsync(() => clock.Reads > reads);
            (await registry.ForceReconnectAsync("one", config.TorrentClients["one"])).Should().BeTrue();
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 2);
            clock.GetUtcNow().Should().Be(DateTimeOffset.UnixEpoch);
        }
        finally { await service.StopAsync(CancellationToken.None); }
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.Ticks;
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public override DateTimeOffset GetUtcNow()
        {
            var now = new DateTimeOffset(Interlocked.Read(ref _ticks), TimeSpan.Zero);
            Interlocked.Increment(ref _reads);
            return now;
        }
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
}

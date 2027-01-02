using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Services;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Database.Models;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class OperationalIssueMonitorTests
{
    [Theory]
    [InlineData("visible", true)]
    [InlineData("case-alias", true)]
    [InlineData("acknowledged-warning", false)]
    [InlineData("acknowledged-error", true)]
    [InlineData("acknowledged-after-report", false)]
    [InlineData("reopened", false)]
    [InlineData("different-hash", false)]
    [InlineData("different-arr", false)]
    [InlineData("incomplete", false)]
    [InlineData("pending-newer-resolution", false)]
    [InlineData("pending-stale-resolution", true)]
    [InlineData("pending-newer-observation", true)]
    public void ReplacementsRequireAlreadyVisibleExactAffectedCoverage(string scenario, bool expected)
    {
        var now = DateTime.UtcNow;
        var report = new OperationalIssueReport("automation.client-network", "automation", "", "", "",
            ClientInstance: "client-é", SubjectType: "client", SubjectId: "client-é", Severity: "warning",
            Evidence: new(AffectedTorrents: 2, TorrentHashes: ["first", "new"]));
        IssueEvidence PriorEvidence() => scenario == "incomplete" ? new(AffectedTorrents: 2, TorrentHashes: ["first"])
            : new(AffectedTorrents: 1, TorrentHashes: [scenario == "different-hash" ? "unrelated" : "FIRST"]);
        var prior = new OperationalIssue
        {
            Id = 1,
            Code = report.Code,
            ClientInstance = scenario == "case-alias" ? "CLIENT-É" : report.ClientInstance,
            SubjectType = report.SubjectType,
            SubjectId = scenario == "case-alias" ? "CLIENT-É" : report.SubjectId,
            ArrInstance = scenario == "different-arr" ? "other" : "",
            FirstObserved = now.AddMinutes(-2),
            LastObserved = now.AddMinutes(-1),
            Severity = scenario == "acknowledged-error" ? "error" : "warning",
            DismissedAt = scenario is "acknowledged-warning" or "acknowledged-error" ? now.AddMinutes(-1) : null,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(PriorEvidence())
        };
        var persisted = new OperationalIssue
        {
            Id = prior.Id,
            Code = prior.Code,
            ClientInstance = prior.ClientInstance,
            SubjectType = prior.SubjectType,
            SubjectId = prior.SubjectId,
            ArrInstance = prior.ArrInstance,
            FirstObserved = scenario == "reopened" ? now : prior.FirstObserved,
            LastObserved = now,
            Severity = prior.Severity,
            DismissedAt = scenario == "acknowledged-after-report" ? now : prior.DismissedAt,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(report.Evidence)
        };
        var pending = scenario switch
        {
            "pending-newer-resolution" => new[] { new PendingOperationalIssue(report, true, now.AddSeconds(1), VerificationStartedAt: now.AddSeconds(1)) },
            "pending-stale-resolution" => [new PendingOperationalIssue(report, true, now.AddSeconds(1), VerificationStartedAt: now)],
            "pending-newer-observation" => [new PendingOperationalIssue(report, false, now.AddSeconds(1))],
            _ => []
        };
        var visible = OperationalIssueMonitor.VisibleReplacementReports([report], [prior], [persisted], pending, now.AddSeconds(-30)).ToArray();
        if (expected)
            visible.Should().ContainSingle().Which.Evidence!.TorrentHashes.Should().Equal("first");
        else
            visible.Should().BeEmpty();
    }

    [Fact]
    public async Task HistoricalUnicodeConfigurationIssueStaysActiveWhileTheSameClientStillFails()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["qBit-É"] = new() { Host = "CHANGE_ME" };
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        db.OperationalIssues.Add(new() { Code = "config.client", Category = "system", ClientInstance = "qBit-é", SubjectType = "service", FirstObserved = DateTime.UtcNow.AddMinutes(-2), LastObserved = DateTime.UtcNow.AddMinutes(-1) });
        await db.SaveChangesAsync();
        await monitor.InspectAsync(default);
        var rows = await db.OperationalIssues.AsNoTracking().Where(i => i.Code == "config.client").ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(i => i.ResolvedAt == null);
        config.TorrentClients["qBit-É"].Host = "fixture";
        await monitor.InspectAsync(default);
        (await db.OperationalIssues.AsNoTracking().Where(i => i.Code == "config.client").ToListAsync()).Should().OnlyContain(i => i.ResolvedAt != null);
    }

    [Fact]
    public async Task ConfigPublicationWakesOperationalReconciliationWithoutWaitingForPoll()
    {
        var config = new TorrentarrConfig();
        using var stopping = new CancellationTokenSource();
        var wait = OperationalIssueMonitor.WaitForConfigurationOrIntervalAsync(config.GetConfigurationChangedToken(), stopping.Token);
        wait.IsCompleted.Should().BeFalse();
        config.Apply(new TorrentarrConfig(), config.Revision + 1);
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("unchanged", false)]
    [InlineData("endpoint", true)]
    [InlineData("removed-arr", true)]
    [InlineData("disabled-arr", true)]
    [InlineData("removed-client", true)]
    public async Task StartupReportsPendingImportsWithObsoleteConfigurationWithoutAnActiveTorrent(string change, bool expected)
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var arr = new ArrInstanceConfig { Managed = true, Type = "sonarr", URI = "http://original.invalid" };
        var config = new TorrentarrConfig();
        config.ArrInstances["Fixture"] = arr;
        config.TorrentClients["client"] = new() { Host = "http://client.invalid" };
        var torrent = new Torrentarr.Core.Models.TorrentInfo { Hash = "AABB", ClientInstanceId = "client" };
        var key = ImportPlanReceipt.Key(torrent);
        var receipt = new ImportPlanReceipt
        {
            Hash = torrent.Hash,
            Client = torrent.ClientInstanceId,
            ClientEndpointBinding = new string('A', 64),
            Instance = "Fixture",
            Server = ArrActivityTracking.ServerKey(arr),
            Type = "sonarr",
            AddedOn = 42,
            ContentPath = "/fixture/pack",
            SavePath = "/fixture",
            State = "pending",
            Files = [new() { State = "pending", SubmittedAt = 50, MediaIds = [1], Source = "fingerprint" }]
        };
        MaintenancePersistence.Write(db, key, receipt);
        var before = (await db.MaintenanceState.AsNoTracking().SingleAsync()).Data;
        const string cursorKey = "monitor:pending-import-cursor:v1";
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({cursorKey}, {"invalid-json"})");
        if (change == "endpoint") arr.URI = "http://replacement.invalid";
        if (change == "removed-arr") config.ArrInstances.Remove("Fixture");
        if (change == "disabled-arr") arr.Managed = false;
        if (change == "removed-client") config.TorrentClients.Remove("client");

        var reporter = new Mock<IOperationalIssueReporter>();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(),
            reporter.Object, config, NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectPendingImportScopesAsync(db, clients: null, default);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "import.pending-scope"
            && i.ClientInstance == "client" && i.SubjectId == "AABB"
            && !i.Evidence!.Detail!.Contains(".invalid")), It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
        (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data.Should().Be(before);
        MaintenancePersistence.Read<ScanCursor>(db, cursorKey).Position.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecheckProgressDistinguishesActiveBlockedWaitingAndVerified(bool inventoryThrows)
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var probe = new TaskCompletionSource<Torrentarr.Core.Models.TorrentInventory>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inventory = new Mock<ITorrentInventoryService>();
        var report = new OperationalIssueReport("maintenance.preview.file-list-failed", "automation", "File list", "", "",
            ClientInstance: "fixture", SubjectType: "preview");
        inventory.Setup(m => m.CollectAsync(It.IsAny<IReadOnlyDictionary<string, Torrentarr.Core.Models.InventoryRequirements>>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Returns(() => { started.TrySetResult(); return probe.Task; });
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(inventory.Object).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var config = new TorrentarrConfig();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        await reporter.ReportAsync(report);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync();
        monitor.RepairProgress(issue).Should().BeNull("no attempt has been observed");
        var now = DateTime.UtcNow.AddSeconds(1);
        var check = monitor.RecheckPreviewIssuesAsync(now, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        monitor.RepairProgress(issue).Should().BeEquivalentTo(new { State = "checking", NextAttemptAt = (DateTimeOffset?)null });
        if (inventoryThrows)
        {
            probe.SetException(new IOException("Disposable inventory could not be read"));
            await Assert.ThrowsAsync<IOException>(() => check);
        }
        else
        {
            probe.SetResult(new());
            await check;
        }
        monitor.RepairProgress(issue)!.State.Should().Be("blocked");
        monitor.RepairProgress(issue)!.NextAttemptAt.Should().BeOnOrAfter(new DateTimeOffset(now.AddMinutes(1)));
        using var restarted = new OperationalIssueMonitor(scopes, reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        restarted.RepairProgress(issue)!.State.Should().Be("blocked");
        await restarted.RecheckPreviewIssuesAsync(now.AddSeconds(5), default);
        inventory.Verify(m => m.CollectAsync(It.IsAny<IReadOnlyDictionary<string, Torrentarr.Core.Models.InventoryRequirements>>(),
            It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Once);

        inventory.Setup(m => m.CollectAsync(It.IsAny<IReadOnlyDictionary<string, Torrentarr.Core.Models.InventoryRequirements>>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>())).ReturnsAsync(new Torrentarr.Core.Models.TorrentInventory
                {
                    InspectedClients = { "fixture" },
                    Diagnostics = { new() { Code = "file-list-failed", ClientInstanceId = "fixture" } }
                });
        await restarted.RecheckPreviewIssuesAsync(now.AddMinutes(2), default);
        restarted.RepairProgress(issue)!.State.Should().Be("waiting");
        inventory.Setup(m => m.CollectAsync(It.IsAny<IReadOnlyDictionary<string, Torrentarr.Core.Models.InventoryRequirements>>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>())).ReturnsAsync(new Torrentarr.Core.Models.TorrentInventory { InspectedClients = { "fixture" } });
        await restarted.RecheckPreviewIssuesAsync(now.AddMinutes(5), default);
        var resolved = await db.OperationalIssues.AsNoTracking().SingleAsync();
        resolved.ResolvedAt.Should().NotBeNull();
        monitor.RepairProgress(resolved)!.State.Should().Be("verified");
        monitor.RepairProgress(issue).Should().BeNull("in-memory checking state must not survive completion");
        var history = await db.OperationalRepairAttempts.AsNoTracking().Where(a => a.IssueId == issue.Id)
            .OrderBy(a => a.StartedAt).Select(a => a.Outcome).ToListAsync();
        history.Should().Equal("blocked", "not-verified", "verified");
    }

    [Fact]
    public async Task NativeLayoutIssueRechecksAutomaticallyAndOnlyClearsOnVerifiedInventory()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var inventory = new Mock<ITorrentInventoryService>();
        var result = new Torrentarr.Core.Models.TorrentInventory { InspectedClients = { "fixture" }, Diagnostics = { new() { ClientInstanceId = "fixture", Code = "native-file-layout-unknown" } } };
        inventory.Setup(m => m.CollectAsync(It.IsAny<IReadOnlyDictionary<string, Torrentarr.Core.Models.InventoryRequirements>>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>())).ReturnsAsync(() => result);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(inventory.Object).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var config = new TorrentarrConfig();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        await reporter.ReportAsync(new("maintenance.preview.native-file-layout-unknown", "automation", "Native layout", "", "", ClientInstance: "fixture", SubjectType: "preview"));
        var now = DateTime.UtcNow.AddSeconds(1);
        await monitor.RecheckPreviewIssuesAsync(now, default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        result = new();
        await monitor.RecheckPreviewIssuesAsync(now.AddMinutes(2), default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        result = new() { InspectedClients = { "fixture" } };
        await monitor.RecheckPreviewIssuesAsync(now.AddMinutes(5), default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
        inventory.Verify(m => m.CollectAsync(It.Is<IReadOnlyDictionary<string, Torrentarr.Core.Models.InventoryRequirements>>(requirements =>
            requirements["fixture"].HasFlag(Torrentarr.Core.Models.InventoryRequirements.LocalFiles)), It.IsAny<CancellationToken>(), null), Times.Exactly(3));
    }

    [Fact]
    public void NativeLayoutRecoveryRequiresReadableEvidenceForEveryHistoricalAlias()
    {
        var result = new Torrentarr.Core.Models.TorrentInventory { InspectedClients = { "fixture" } };
        var first = new OperationalIssue { ClientInstance = "fixture" };
        var alias = new OperationalIssue { ClientInstance = "FIXTURE", EvidenceJson = "{" };
        Assert.True(OperationalIssueMonitor.CanVerifyNativeLayout(first, result));
        Assert.False(OperationalIssueMonitor.CanVerifyNativeLayout(alias, result));
        alias.EvidenceJson = null;
        Assert.True(OperationalIssueMonitor.CanVerifyNativeLayout(alias, result));
    }

    [Fact]
    public async Task ConfigChangeRechecksPreviewIssueBeforeOldBackoffExpires()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients["fixture"] = new();
        var fixedConfig = new TorrentarrConfig();
        fixedConfig.TorrentClients["fixture"] = new() { Maintenance = new() { PathMappings = [new() { ClientPath = "/client", LocalPath = "/local" }] } };
        var inventory = new Mock<ITorrentInventoryService>();
        inventory.Setup(m => m.CollectAsync(It.IsAny<IReadOnlyDictionary<string, Torrentarr.Core.Models.InventoryRequirements>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync(() => config.TorrentClients["fixture"].Maintenance.PathMappings.Count == 0
                ? new Torrentarr.Core.Models.TorrentInventory { InspectedClients = { "fixture" }, Diagnostics = { new() { ClientInstanceId = "fixture", Code = "missing-mapping" } } }
                : new Torrentarr.Core.Models.TorrentInventory { InspectedClients = { "fixture" } });
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(inventory.Object).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        await reporter.ReportAsync(new("maintenance.preview.missing-mapping", "automation", "Missing mapping", "", "", ClientInstance: "fixture", SubjectType: "preview"));
        var now = DateTime.UtcNow.AddSeconds(1);
        await monitor.RecheckPreviewIssuesAsync(now, default);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync();
        issue.ResolvedAt.Should().BeNull();
        monitor.RepairProgress(issue)!.NextAttemptAt.Should().BeOnOrAfter(new DateTimeOffset(now.AddMinutes(1)));
        await monitor.RecheckPreviewIssuesAsync(now.AddSeconds(1), default);
        inventory.Invocations.Should().ContainSingle();
        config.Apply(fixedConfig, config.Revision + 1);
        await monitor.RecheckPreviewIssuesAsync(now.AddSeconds(2), default);
        inventory.Invocations.Should().HaveCount(2);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
    }

    [Fact]
    public void NetworkIncidentsIncludeDisabledPoliciesButKeepIndependentTrackerRejections()
    {
        var failures = new[] { "first.example", "second.example" }.Select(host => new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = host,
            Tracker = host,
            TrackerStatus = 4,
            TrackerMessage = "Host not found",
            State = "eligible"
        }).ToList();
        OperationalIssueMonitor.TrackerAccountingIssues(failures).Should().ContainSingle().Which.Code.Should().Be("automation.client-network");
        failures.Add(new()
        {
            ClientInstanceId = "client",
            TorrentHash = "peer-conflict",
            Tracker = "first.example",
            TrackerStatus = 4,
            TrackerMessage = "You already have 3 peers on this torrent",
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed"
        });
        OperationalIssueMonitor.TrackerAccountingIssues(failures).Select(r => r.Code)
            .Should().BeEquivalentTo(["automation.client-network", "automation.tracker-peer-limit"]);
    }

    [Fact]
    public void HealthyTrackerDeadlineRisks_AreOneTrackerIssueWithAllAffectedTorrents()
    {
        var decisions = Enumerable.Range(0, 16).Select(i => new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = "hash-" + i,
            Tracker = "tracker.example",
            TrackerStatus = 2,
            State = "protected",
            DeadlineRisk = "unachievable"
        }).ToArray();
        var issue = OperationalIssueMonitor.ProtectionIssues(decisions).Should().ContainSingle().Subject;
        issue.Code.Should().Be("automation.protection");
        issue.Severity.Should().Be("warning");
        issue.SubjectType.Should().Be("tracker");
        issue.SubjectId.Should().Be("tracker.example");
        issue.Evidence!.AffectedTorrents.Should().Be(16);
        decisions[0].State = "unknown";
        decisions[0].UnknownReason = "tracker-accounting-unconfirmed";
        decisions[0].NativeStopLimitRisk = true;
        OperationalIssueMonitor.ProtectionIssues(decisions).Should().ContainSingle().Which.Evidence!.AffectedTorrents.Should().Be(16,
            "independent native stop risks must not be hidden by tracker accounting failures");
    }

    [Fact]
    public void RecoveredNativeStopRiskClearsItsIssueEvenWhenTrackerAccountingRemainsUnknown()
    {
        var decision = new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = "hash",
            Tracker = "tracker.example",
            State = "unknown",
            UnknownReason = "no-matching-tracker-rule",
            NativeStopLimitRisk = true,
            DeadlineRisk = "none"
        };
        OperationalIssueMonitor.ProtectionRiskAbsent(decision).Should().BeFalse();
        OperationalIssueMonitor.ProtectionIssues([decision]).Should().ContainSingle();
        decision.NativeStopLimitRisk = false;
        OperationalIssueMonitor.ProtectionRiskAbsent(decision).Should().BeTrue();
        OperationalIssueMonitor.ProtectionIssues([decision]).Should().BeEmpty();
        decision.State.Should().Be("unknown", "resolving native stop-risk does not establish tracker clearance");
    }

    [Theory]
    [InlineData("none", false, false)]
    [InlineData("warning", false, false)]
    [InlineData("critical", false, false)]
    [InlineData("unachievable", false, false)]
    [InlineData("none", true, true)]
    [InlineData("unachievable", true, true)]
    public void StoragePauseOnlyNeedsAnIssueWhenThereIsAnActionableProtectionRisk(string deadline, bool nativeLimit, bool reported)
    {
        var decision = new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = "paused",
            Tracker = "tracker.example",
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed",
            TrackerStatus = 1,
            StoragePauseRisk = true,
            DeadlineRisk = deadline,
            NativeStopLimitRisk = nativeLimit
        };
        OperationalIssueMonitor.ProtectionIssues([decision]).Should().HaveCount(reported ? 1 : 0);
        decision.StoragePauseRisk = false;
        OperationalIssueMonitor.ProtectionIssues([decision]).Should().HaveCount(nativeLimit || deadline != "none" ? 1 : 0);
        decision.StoragePauseRisk = true;
        decision.TrackerStatus = 4;
        decision.TrackerMessage = "Host not found";
        OperationalIssueMonitor.TrackerAccountingIssues([decision]).Should().ContainSingle();
    }

    [Fact]
    public void RoutineTrackerRecoveryStaysInAutomationWhileIndependentRisksRemainActionable()
    {
        var seeding = new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = "seeding",
            Tracker = "tracker.example",
            State = "protected",
            TrackerStatus = 2,
            DeadlineMissed = true,
            DeadlineRisk = "unachievable",
            SeedingInProgress = true
        };
        OperationalIssueMonitor.ProtectionIssues([seeding]).Should().BeEmpty();
        seeding.NativeStopLimitRisk = true;
        OperationalIssueMonitor.ProtectionIssues([seeding]).Should().ContainSingle();

        var throttled = new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = "limited",
            Tracker = "tracker.example",
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed",
            TrackerStatus = 5,
            TrackerMessage = "Please respect the min interval.",
            DeadlineRisk = "unachievable",
            AnnounceCooldownUntil = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        OperationalIssueMonitor.TrackerAccountingIssues([throttled]).Should().BeEmpty();
        OperationalIssueMonitor.ProtectionIssues([throttled]).Should().BeEmpty();
        throttled.LatestRecoveryStart = DateTimeOffset.UtcNow.AddMinutes(1);
        OperationalIssueMonitor.ProtectionIssues([throttled]).Should().ContainSingle("waiting through the cooldown would miss the last recovery start");
        throttled.LatestRecoveryStart = DateTimeOffset.UtcNow.AddMinutes(10);
        OperationalIssueMonitor.ProtectionIssues([throttled]).Should().BeEmpty();
        throttled.AnnounceCooldownUntil = DateTimeOffset.UtcNow.AddMinutes(-1);
        OperationalIssueMonitor.TrackerAccountingIssues([throttled]).Should().ContainSingle().Which.Severity.Should().Be("warning");
        throttled.TrackerMessage = "unregistered torrent";
        throttled.AnnounceCooldownUntil = DateTimeOffset.UtcNow.AddMinutes(5);
        OperationalIssueMonitor.TrackerAccountingIssues([throttled]).Should().ContainSingle().Which.Code.Should().Be("automation.tracker-registration");
    }

    [Fact]
    public void RejectedProtectedTorrentRequiresTrackerReview()
    {
        var issue = OperationalIssueMonitor.TrackerAccountingIssues([new()
        {
            ClientInstanceId = "client", TorrentHash = "protected", Tracker = "tracker.example",
            TrackerStatus = 4, TrackerMessage = "Torrent has been deleted.", State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed", TrackerReviewRequired = true
        }]).Should().ContainSingle().Subject;

        issue.Title.Should().Contain("Tracker review required");
        issue.Impact.Should().Contain("Tracker review is required for 1 torrent");
    }

    [Fact]
    public void SharedDnsFailure_IsOneClientIssueIncludingAllDeadlineConsequences()
    {
        var decisions = Enumerable.Range(0, 16).Select(i => new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = "hash-" + i,
            TorrentName = "Torrent " + i,
            Tracker = i % 2 == 0 ? "first.example" : "second.example",
            TrackerStatus = 4,
            TrackerMessage = "Host not found",
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed",
            DeadlineRisk = "unachievable",
            RemainingSeedSeconds = 194400
        }).ToArray();
        var report = OperationalIssueMonitor.TrackerAccountingIssues(decisions).Should().ContainSingle().Subject;
        report.Code.Should().Be("automation.client-network");
        report.Evidence!.Failure!.Confidence.Should().Be("suspected");
        report.ClientInstance.Should().Be("client");
        report.SubjectType.Should().Be("client");
        report.Severity.Should().Be("error");
        report.Evidence!.AffectedTorrents.Should().Be(16);
        report.Evidence.Files.Should().HaveCount(5);
        report.Impact.Should().Contain("first.example").And.Contain("second.example").And.Contain("16 torrent(s) have HnR deadline risks");
        IssueAlertDispatcher.TypeFor(report.Code).Should().Be("tracker");
        decisions.Should().OnlyContain(p => p.State == "unknown", "report consolidation never authorizes deletion");
    }

    [Theory]
    [InlineData("You already have 3 peers on this torrent. Ignoring.", "automation.tracker-peer-limit")]
    [InlineData("Torrent has been deleted.", "automation.tracker-registration")]
    [InlineData("This torrent does not exist.", "automation.tracker-registration")]
    [InlineData("Host not found", "automation.tracker-accounting")]
    public void TrackerSpecificFailures_AreNotLabeledClientInternetOutages(string message, string code)
    {
        var decisions = new[] { "one", "two" }.Select(hash => new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = hash,
            Tracker = "tracker.example",
            TrackerStatus = 4,
            TrackerMessage = message,
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed",
            DeadlineRisk = "unachievable"
        });
        var report = OperationalIssueMonitor.TrackerAccountingIssues(decisions).Should().ContainSingle().Subject;
        report.Code.Should().Be(code);
        report.Evidence!.AffectedTorrents.Should().Be(2);
        report.Severity.Should().Be("error");
    }

    [Theory]
    [InlineData("Too many requests", "rate-limit")]
    [InlineData("Invalid passkey", "authentication")]
    public void TrackerAccountingRetainsIdentityAndReportsSpecificCause(string message, string cause)
    {
        var decision = new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = "hash",
            Tracker = "tracker.example",
            TrackerStatus = 4,
            TrackerMessage = message,
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed"
        };
        var issue = OperationalIssueMonitor.TrackerAccountingIssues([decision]).Should().ContainSingle().Subject;
        issue.Code.Should().Be("automation.tracker-accounting");
        issue.Evidence!.Failure!.Cause.Should().Be(cause);
        issue.Evidence.Failure.Confidence.Should().Be("reported");
        decision.State.Should().Be("unknown", "classification never changes protection decisions");
    }

    [Fact]
    public void UncontactedPausedTrackers_DoNotCreateAnOutage_AndClientFailuresStaySeparate()
    {
        var uncontacted = new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "paused",
            TorrentHash = "hash",
            Tracker = "tracker.example",
            TrackerStatus = 0,
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed"
        };
        OperationalIssueMonitor.TrackerAccountingIssues([uncontacted]).Should().BeEmpty();
        var failures = new[] { "client-a", "client-b" }.SelectMany(client => new[] { "first.example", "second.example" }
            .Select(host => new Torrentarr.Core.Models.ProtectionDecision
            {
                ClientInstanceId = client,
                TorrentHash = host,
                Tracker = host,
                TrackerStatus = 4,
                TrackerMessage = "Host not found",
                State = "unknown",
                UnknownReason = "tracker-accounting-unconfirmed"
            }));
        OperationalIssueMonitor.TrackerAccountingIssues(failures).Should().HaveCount(2)
            .And.OnlyContain(r => r.Code == "automation.client-network");
    }

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("failed", false)]
    [InlineData("stale", false)]
    [InlineData("missing-torrent", false)]
    [InlineData("other-client", false)]
    [InlineData("unexpected-blocker", false)]
    [InlineData("malformed", false)]
    [InlineData("null-code", false)]
    [InlineData("allowlist-age", true)]
    [InlineData("allowlist-stall-only", false)]
    [InlineData("allowlist-age-error", false)]
    [InlineData("allowlist-age-other-intent", false)]
    [InlineData("allowlist-age-mismatched-intent", false)]
    public void OldHnrDeferralsRequireFreshMatchingInspectionAndNoUnexpectedBlockers(string scenario, bool expected)
    {
        var when = DateTimeOffset.UtcNow;
        List<RemovalBlocker> blockers = [new("hnr.unknown.deadline-unachievable", "Tracker credit unverified", "Keep protected"),
            new("seeding.limit", "Seeding limits unmet", "Keep seeding")];
        if (scenario.StartsWith("allowlist-", StringComparison.Ordinal))
        {
            blockers = [new("allowlist.hnr", "No allowed media", "Wait"), new("stalled.grace", "Grace not elapsed", "Wait")];
            if (scenario != "allowlist-stall-only") blockers.Add(new("torrent.minimum-age", "Too young", "Wait"));
            if (scenario == "allowlist-age-error") blockers.Add(new("client.disconnected", "Client unavailable", "Retry"));
        }
        if (scenario == "unexpected-blocker") blockers.Add(new("storage.mapping", "Mapping unavailable", "Fix mapping"));
        if (scenario == "null-code") blockers.Add(new(null!, "Invalid evidence", "Refresh evidence"));
        var issue = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = scenario.StartsWith("allowlist-", StringComparison.Ordinal) && scenario != "allowlist-age-other-intent"
                ? "torrent.removal.RejectedByAllowlist" : "torrent.removal.SeedingLimit",
            ClientInstance = "client",
            SubjectType = "torrent",
            SubjectId = "hash",
            LastObserved = when.AddMinutes(-1).UtcDateTime,
            EvidenceJson = scenario == "malformed" ? "{" : System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(
                Removal: new("torrent", "category", scenario.StartsWith("allowlist-", StringComparison.Ordinal)
                    && scenario != "allowlist-age-mismatched-intent" ? "RejectedByAllowlist" : "SeedingLimit", null, blockers)))
        };
        var state = new Torrentarr.Core.Models.TorrentAutomationStatus
        {
            Inspections = [new() { ClientInstanceId = "client", LastSucceededAt = scenario == "stale" ? when.AddMinutes(-2) : when,
                ConsecutiveFailures = scenario == "failed" ? 1 : 0 }],
            Protection = scenario == "missing-torrent" ? [] : [new() { ClientInstanceId = scenario == "other-client" ? "other" : "client",
                TorrentHash = "hash", State = "unknown", DeadlineRisk = "unachievable" }]
        };
        OperationalIssueMonitor.CanResolveHnrDeferral(issue, state).Should().Be(expected);
    }

    [Fact]
    public void TrackerAccountingFailuresAreGroupedAndSanitized_AndHealthyEvidenceClearsTheGroup()
    {
        var failures = new[] { "a", "b" }.Select(hash => new Torrentarr.Core.Models.ProtectionDecision
        {
            ClientInstanceId = "client",
            TorrentHash = hash,
            Tracker = "tracker.example",
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed",
            TrackerStatus = 4,
            TrackerMessage = "Host not found https://tracker.example/announce/passkey?token=secret"
        }).ToArray();
        var issue = OperationalIssueMonitor.TrackerAccountingIssues(failures).Should().ContainSingle().Subject;
        issue.SubjectId.Should().Be("tracker.example");
        issue.Impact.Should().Contain("affected torrents=2").And.Contain("dns").And.NotContain("token=secret");
        issue.Evidence!.Failure!.Cause.Should().Be("dns");
        IssueAlertDispatcher.TypeFor(issue.Code).Should().Be("tracker");
        foreach (var decision in failures) decision.State = "protected";
        OperationalIssueMonitor.TrackerAccountingIssues(failures).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MigrationAndMissingMappings_CreateIssuesBeforeProcessing_AndResolveAfterRestart(bool removeClient)
    {
        using var root = new TemporaryDirectory();
        using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients["recycling"] = new()
        {
            Host = "localhost",
            Migration = new()
            {
                Notices = ["legacy monitor ownership is ambiguous; the inherited path is disabled for review", StorageConfigMigration.DownloadPathNotice]
            },
            Maintenance = new()
            {
                RecycleBin = new() { Enabled = true },
                PathMappings = [new() { ClientPath = "/downloads", LocalPath = root.Path }]
            }
        };
        config.TorrentClients["qBit-other"] = new() { Host = "localhost" };
        var disks = new List<FreeSpaceStats>();
        var storage = new Mock<IFreeSpaceService>();
        storage.Setup(s => s.GetFreeSpaceStatsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(disks);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(config)
            .AddSingleton(storage.Object)
            .AddSingleton<IPathMappingService, PathMappingService>().BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        await monitor.InspectAsync(default);
        var active = await db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null).ToListAsync();
        active.Should().HaveCount(2).And.OnlyContain(i => i.Target == "config" && i.Occurrences == 2);
        active.Single(i => i.Code == "config.storage").ClientInstance.Should().Be("qBit-other");
        active.Single(i => i.Code == "config.storage").Remediation.Should().Contain("Maintenance.PathMappings");
        var migration = active.Single(i => i.Code == "config.migration-action-required");
        migration.Remediation.Should().Contain("Keep free-space protection off").And.Contain("DownloadPath");
        var client = config.TorrentClients["recycling"];
        client.FreeSpace.Add(new() { Enabled = true, Path = root.Path });
        disks.Add(new() { ClientInstanceId = "recycling", Path = root.Path, Error = "Unreadable" });
        await monitor.InspectAsync(default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "config.migration-action-required"))
            .Remediation.Should().Contain("Keep free-space protection off");
        disks[0].Error = null;
        await monitor.InspectAsync(default);
        migration = await db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "config.migration-action-required");
        migration.ResolvedAt.Should().BeNull();
        migration.Remediation.Should().Contain("DownloadPath").And.NotContain("Keep free-space protection off");
        client.DownloadPath = "/downloads";
        if (removeClient) config.TorrentClients.Clear();
        else config.TorrentClients["qBit-other"].Maintenance.PathMappings.Add(new() { ClientPath = root.Path, LocalPath = root.Path });
        using var restarted = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        await restarted.InspectAsync(default);
        var history = await db.OperationalIssues.AsNoTracking().ToListAsync();
        history.Should().HaveCount(3).And.OnlyContain(i => i.ResolvedAt != null);
        client.Migration.Notices.Should().HaveCount(2);
    }

    [Fact]
    public async Task InformationalMigrationWarning_ResolvesAfterRestartAndKeepsHistory()
    {
        using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        var notices = new List<string>
        {
            "Maintenance was replaced by Storage cleanup. Previous schedules are manual until daily cleanup is explicitly enabled; custom storage and recovery limits were retained.",
            "Category rules, automatic-management enforcement, labels, paused repair, hardlink audit, and recovery-driven removal were retired. Existing client categories, tags and files were left untouched. Recovery is restricted to configured managed categories.",
            "Manual/session recovery remains disabled. Review Torrent automation before enabling regular recovery."
        };
        config.TorrentClients["qBit-General"] = new() { Host = "localhost", Migration = new() { Notices = notices } };
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(config).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, config);
        await reporter.ReportAsync(new("config.migration", "system", "Migrated configuration needs review", string.Join(". ", notices),
            "Review migrated settings", ClientInstance: "qBit-General", Severity: "warning", Target: "config"), default);
        using var restarted = new OperationalIssueMonitor(scopes, reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        await restarted.InspectAsync(default);
        var resolved = await db.OperationalIssues.AsNoTracking().SingleAsync();
        resolved.ResolvedAt.Should().NotBeNull();
        await restarted.InspectAsync(default);
        var history = await db.OperationalIssues.AsNoTracking().SingleAsync();
        history.Should().BeEquivalentTo(resolved);
        config.TorrentClients["qBit-General"].Migration.Notices.Should().HaveCount(3);
    }

    [Fact]
    public async Task InvalidOrMissingConfiguration_DirectsUserToConfigAndResolvesAfterCorrection()
    {
        using var root = new TemporaryDirectory();
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            TorrentScanIntervalSeconds = 7,
            Maintenance = new()
            {
                RecycleBin = new() { Enabled = true },
                PathMappings = [new() { ClientPath = "/downloads", LocalPath = System.IO.Path.Combine(root.Path, "missing-mount") }]
            }
        };
        var reports = new List<OperationalIssueReport>();
        var resolved = new List<OperationalIssueReport>();
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.Setup(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, CancellationToken>((r, _) => reports.Add(r)).Returns(Task.CompletedTask);
        reporter.Setup(r => r.ResolveAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, CancellationToken>((r, _) => resolved.Add(r)).Returns(Task.CompletedTask);
        reporter.SetupGet(r => r.Pending).Returns(() => reports.Where(r => !resolved.Contains(r))
            .Select(r => new PendingOperationalIssue(r, false, DateTime.UtcNow)).ToArray());
        await using var services = new ServiceCollection().AddSingleton<IPathMappingService, PathMappingService>().BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, config, NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reports.Select(r => r.Code).Should().BeEquivalentTo(["config.validation", "config.client", "config.storage"]);
        reports.Should().OnlyContain(r => r.Target == "config" && r.Remediation.Contains("Open Config"));
        reports.Single(r => r.Code == "config.validation").Impact.Should().Contain("TorrentScanIntervalSeconds");
        config.TorrentClients["client"].Host = "localhost";
        config.TorrentClients["client"].TorrentScanIntervalSeconds = 30;
        config.TorrentClients["client"].Maintenance.PathMappings[0].LocalPath = root.Path;
        await monitor.InspectAsync(default);
        resolved.Select(r => r.Code).Should().BeEquivalentTo(reports.Select(r => r.Code));
    }

    [Fact]
    public async Task ConfigurationCorrectionFindsPriorFailureFlushedDuringPendingSnapshot()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { Host = "fixture" };
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var actual = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var reporter = new Mock<IOperationalIssueReporter>();
        var flushed = false;
        reporter.SetupGet(r => r.Pending).Returns(() =>
        {
            if (!flushed)
            {
                flushed = true;
                actual.ReportAsync(new("config.client", "system", "Incomplete configuration", "fixture", "fixture", ClientInstance: "client"), default)
                    .GetAwaiter().GetResult();
            }
            return [];
        });
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, config, NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "config.client" && i.ClientInstance == "client"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaintenanceExecutionRecoveryRequiresCoveredOperationScope(bool restart)
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var started = DateTimeOffset.UtcNow.AddMinutes(-20);
        var history = new List<MaintenanceRunSummary>
        {
            new() { RunId = "failure", ClientInstanceIds = ["one"], Failed = 1, Result = "partial", StartedAt = started,
                CompletedAt = started.AddMinutes(1), Errors = ["Synthetic orphan execution failed"],
                OperationResults = [new() { ClientInstanceId = "one", Operation = MaintenanceOperation.OrphanScan }] }
        };
        var maintenance = new Mock<IMaintenanceCoordinator>();
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns(() => history);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        history.Add(new()
        {
            RunId = "unrelated",
            ClientInstanceIds = ["one"],
            Result = "success",
            StartedAt = started.AddMinutes(2),
            CompletedAt = started.AddMinutes(3),
            OperationResults = [new() { ClientInstanceId = "one", Operation = MaintenanceOperation.PrivateTagging }]
        });
        using var restarted = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        var activeMonitor = restart ? restarted : monitor;
        await activeMonitor.InspectAsync(default);
        db.ChangeTracker.Clear();
        (await db.OperationalIssues.SingleAsync()).ResolvedAt.Should().BeNull();
        history.Add(new()
        {
            RunId = "cover",
            ClientInstanceIds = ["one"],
            Result = "success",
            StartedAt = started.AddMinutes(4),
            CompletedAt = started.AddMinutes(5),
            OperationResults = [new() { ClientInstanceId = "one", Operation = MaintenanceOperation.OrphanScan },
                new() { ClientInstanceId = "one", Operation = MaintenanceOperation.PrivateTagging }]
        });
        await activeMonitor.InspectAsync(default);
        db.ChangeTracker.Clear();
        (await db.OperationalIssues.SingleAsync()).ResolvedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task MaintenanceExecutionRecoveryDoesNotLoseSiblingFailureOrReplayLateReports()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var t = DateTimeOffset.UtcNow.AddMinutes(-20);
        MaintenanceRunSummary Run(string id, int minute, MaintenanceOperation? operation, bool failed)
            => new()
            {
                RunId = id,
                ClientInstanceIds = ["one"],
                Result = failed ? "failed" : "success",
                Failed = failed ? 1 : 0,
                StartedAt = t.AddMinutes(minute),
                CompletedAt = t.AddMinutes(minute).AddSeconds(30),
                OperationResults = operation.HasValue ? [new() { ClientInstanceId = "one", Operation = operation.Value }] : []
            };
        var history = new List<MaintenanceRunSummary> { Run("old", 0, MaintenanceOperation.OrphanScan, true) };
        var maintenance = new Mock<IMaintenanceCoordinator>(); maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns(() => history);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        history.Add(Run("recover-old", 1, MaintenanceOperation.OrphanScan, false));
        history.Add(Run("newer", 2, MaintenanceOperation.OrphanScan, true)); // completed before the older failure's wall-clock report
        history.Add(Run("sibling", 3, MaintenanceOperation.PrivateTagging, true));
        history.Add(Run("unknown", 4, null, true));
        history.Add(Run("recover-sibling", 5, MaintenanceOperation.PrivateTagging, false));
        using var restarted = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await restarted.InspectAsync(default);
        await restarted.InspectAsync(default);
        db.ChangeTracker.Clear();
        var rows = await db.OperationalIssues.ToListAsync();
        rows.Should().HaveCount(3);
        var orphan = rows.Single(row => row.Evidence?.Detail == "Maintenance execution run: newer");
        orphan.ResolvedAt.Should().BeNull(); orphan.Occurrences.Should().Be(2);
        rows.Single(row => row.Evidence?.Detail == "Maintenance execution run: sibling").ResolvedAt.Should().NotBeNull();
        rows.Single(row => row.Evidence?.Detail == "Maintenance execution run: unknown").ResolvedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PersistedMaintenanceHistory_ResolvesLaterVerifiedSuccessWithoutReplayingFailures(bool ambiguous, bool previouslyReported)
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var completed = DateTimeOffset.UtcNow.AddMinutes(-2);
        if (previouslyReported)
        {
            db.OperationalIssues.Add(new()
            {
                Code = "maintenance.run",
                SubjectType = "maintenance",
                SubjectId = "[\"ONE\"]",
                Impact = ambiguous ? "Unknown historical failure" : "1 action(s) failed for one. Synthetic execution failure",
                LastObserved = DateTime.UtcNow,
                Occurrences = 1
            });
            await db.SaveChangesAsync();
        }
        var history = new List<MaintenanceRunSummary>
        {
            new() { RunId = "failure", ClientInstanceIds = ["one"], Failed = 1, Result = "failed", StartedAt = completed.AddMinutes(-2), CompletedAt = completed,
                Errors = ["Synthetic execution failure"], OperationResults = [new() { ClientInstanceId = "one", Operation = MaintenanceOperation.OrphanScan }] },
            new() { RunId = "success", ClientInstanceIds = ["one"], Result = "success", StartedAt = ambiguous ? completed.AddMinutes(-1) : completed.AddSeconds(1),
                CompletedAt = completed.AddSeconds(2), OperationResults = [new() { ClientInstanceId = "one", Operation = MaintenanceOperation.OrphanScan }] }
        };
        var maintenance = new Mock<IMaintenanceCoordinator>();
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns(() => history);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        await monitor.InspectAsync(default);
        using var restarted = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await restarted.InspectAsync(default);
        db.ChangeTracker.Clear();
        var issue = await db.OperationalIssues.SingleAsync();
        (issue.ResolvedAt != null).Should().Be(!ambiguous);
        issue.Occurrences.Should().Be(1);
        history.Add(new()
        {
            RunId = "new-failure",
            ClientInstanceIds = ["one"],
            Failed = 1,
            Result = "failed",
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow.AddSeconds(1),
            OperationResults = [new() { ClientInstanceId = "one", Operation = MaintenanceOperation.OrphanScan }]
        });
        await restarted.InspectAsync(default);
        db.ChangeTracker.Clear();
        var current = await db.OperationalIssues.OrderByDescending(row => row.LastObserved).FirstAsync();
        current.ResolvedAt.Should().BeNull();
        current.Occurrences.Should().Be(previouslyReported ? 1 : 2);
    }

    [Theory]
    [InlineData("clean", true)]
    [InlineData("full-success", true)]
    [InlineData("other-operation", false)]
    [InlineData("missing-one-operation", false)]
    [InlineData("missing-history", false)]
    [InlineData("legacy-bound-without-operations", false)]
    [InlineData("legacy-ambiguous", false)]
    [InlineData("separate-verified-claims", true)]
    [InlineData("fresh-report", true)]
    [InlineData("reported-late-restart", true)]
    [InlineData("reported-late-wrong-id", false)]
    [InlineData("reported-late-no-id", false)]
    [InlineData("unrelated", false)]
    [InlineData("different-client", false)]
    [InlineData("newer-report", false)]
    [InlineData("newer-historical-claim", false)]
    [InlineData("manual", false)]
    [InlineData("cancelled", false)]
    [InlineData("skipped", false)]
    [InlineData("blocked", false)]
    [InlineData("pending", false)]
    [InlineData("preview-partial", false)]
    [InlineData("no-preview", false)]
    [InlineData("error", false)]
    [InlineData("failed", false)]
    public async Task ScheduledClaimFailure_OnlyRecoversAfterLaterCleanAdmittedPartial(string scenario, bool recovered)
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var failureFinished = DateTimeOffset.UtcNow.AddHours(-2);
        var started = failureFinished.AddHours(1);
        const string claimFailure = "The schedule claim could not be saved.";
        if (scenario != "fresh-report")
        {
            db.OperationalIssues.Add(new()
            {
                Code = "maintenance.run",
                SubjectType = "maintenance",
                SubjectId = "[\"ONE\"]",
                LastObserved = (scenario == "newer-report" ? started.AddSeconds(1)
                    : scenario.StartsWith("reported-late-", StringComparison.Ordinal) ? started.AddMinutes(3)
                    : scenario == "newer-historical-claim" ? started.AddMinutes(4) : failureFinished.AddSeconds(1)).UtcDateTime,
                Impact = scenario == "unrelated" ? "5 action(s) failed for one. Remote removal failed." : "5 action(s) failed for one. " + claimFailure,
                EvidenceJson = scenario is "reported-late-restart" or "reported-late-wrong-id"
                    ? System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(Detail: "Maintenance schedule claim run: " +
                        (scenario == "reported-late-restart" ? "claim-failed" : "newer-failure"))) : null,
                Occurrences = 1
            });
            await db.SaveChangesAsync();
        }
        var client = scenario == "different-client" ? "two" : "one";
        var selected = Enum.GetValues<MaintenanceOperation>().Take(5).ToArray();
        var failure = new Torrentarr.Core.Models.MaintenanceRunSummary
        {
            RunId = "claim-failed",
            ClientInstanceIds = ["one"],
            Trigger = "scheduled",
            Failed = 5,
            Result = "failed",
            Errors = [claimFailure],
            StartedAt = failureFinished.AddMinutes(-1),
            CompletedAt = failureFinished,
            OperationResults = scenario == "legacy-bound-without-operations" ? [] : selected.Select(op => new MaintenanceOperationResult
            { ClientInstanceId = "one", Operation = op, State = "failed", Reason = claimFailure }).ToList()
        };
        var partial = new Torrentarr.Core.Models.MaintenanceRunSummary
        {
            RunId = "later-run",
            ClientInstanceIds = [client],
            Trigger = scenario == "manual" ? "manual" : "scheduled",
            Result = scenario == "full-success" ? "success" : scenario is "cancelled" or "skipped" ? scenario : "partial",
            StartedAt = started,
            CompletedAt = started.AddMinutes(2),
            Planned = scenario == "full-success" ? 1 : scenario == "pending" ? 4 : 3,
            Applied = 1,
            Skipped = scenario == "full-success" ? 0 : 2,
            Blocked = scenario == "blocked" ? 1 : 0,
            Failed = scenario == "failed" ? 1 : 0,
            Errors = scenario == "error" ? ["Other maintenance error"] : [],
            OperationResults = scenario == "no-preview" ? [] :
                (scenario == "other-operation" ? [MaintenanceOperation.RecycleRetention] :
                    scenario is "missing-one-operation" or "separate-verified-claims" ? selected.SkipLast(1) : selected)
                .Select(op => new MaintenanceOperationResult
                { ClientInstanceId = client, Operation = op, State = scenario == "preview-partial" ? "partial" : "ready" }).ToList()
        };
        var maintenance = new Mock<IMaintenanceCoordinator>();
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns(scenario switch
        {
            "missing-history" => [partial],
            "legacy-ambiguous" => [failure, partial, new()
            {
                RunId = "other-failure", ClientInstanceIds = ["one"], Trigger = "scheduled", Failed = 5, Result = "failed",
                Errors = [claimFailure], StartedAt = failureFinished.AddMinutes(-3), CompletedAt = failureFinished.AddMinutes(-2),
                OperationResults = failure.OperationResults
            }],
            "separate-verified-claims" => [failure, partial, new()
            {
                RunId = "last-operation", ClientInstanceIds = ["one"], Trigger = "scheduled", Result = "success",
                StartedAt = started.AddMinutes(3), CompletedAt = started.AddMinutes(4),
                OperationResults = [new() { ClientInstanceId = client, Operation = selected[^1], State = "ready" }]
            }],
            "newer-historical-claim" => [failure, partial, new()
            {
                RunId = "newer-failure", ClientInstanceIds = ["one"], Trigger = "scheduled", Failed = 5, Result = "failed",
                Errors = [claimFailure], StartedAt = started.AddMinutes(2), CompletedAt = started.AddMinutes(3)
            }],
            _ => [failure, partial]
        });
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        await monitor.InspectAsync(default);
        using var restarted = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await restarted.InspectAsync(default);
        db.ChangeTracker.Clear();
        var issue = await db.OperationalIssues.SingleAsync(i => scenario == "fresh-report"
            ? i.SubjectId.StartsWith("claim:") : i.SubjectId == "[\"ONE\"]");
        (issue.ResolvedAt != null).Should().Be(recovered);
        if (recovered)
        {
            issue.Occurrences.Should().Be(1);
            issue.Impact.Should().Be("5 action(s) failed for one. " + claimFailure);
            issue.Resolution.Should().Contain("schedule claim recovered");
            if (scenario is "fresh-report" or "reported-late-restart")
                issue.Evidence?.Detail.Should().Be("Maintenance schedule claim run: claim-failed");
        }
    }

    [Theory]
    [InlineData("pending-only", true)]
    [InlineData("matching-old", true)]
    [InlineData("matching-newer", false)]
    [InlineData("unrelated", false)]
    [InlineData("flushed-unrelated", false)]
    public async Task ScheduleClaimRecovery_RespectsUnflushedIssueEvidence(string scenario, bool recovered)
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var started = DateTimeOffset.UtcNow.AddMinutes(-5);
        const string impact = "1 action(s) failed for one. The schedule claim could not be saved.";
        if (scenario != "pending-only")
        {
            db.OperationalIssues.Add(new()
            {
                Code = "maintenance.run",
                SubjectType = "maintenance",
                SubjectId = "[\"ONE\"]",
                LastObserved = started.UtcDateTime.AddMinutes(-1),
                Impact = impact
            });
            await db.SaveChangesAsync();
        }
        var report = new OperationalIssueReport("maintenance.run", "system", "Maintenance execution failed",
            scenario == "unrelated" ? "Other execution failure" : impact, "fixture", SubjectType: "maintenance", SubjectId: "[\"ONE\"]");
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns(() =>
        {
            if (scenario == "flushed-unrelated")
            {
                // The pending observation becomes durable immediately before reading the backlog.
                var item = db.OperationalIssues.Single();
                item.Impact = "Other execution failure";
                item.LastObserved = started.UtcDateTime.AddSeconds(-1);
                db.SaveChanges();
                return [];
            }
            return [new(report, false, started.UtcDateTime.AddSeconds(scenario == "matching-newer" ? 1 : -1))];
        });
        var maintenance = new Mock<IMaintenanceCoordinator>();
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns([new()
        {
            Trigger = "scheduled", Result = "failed", ClientInstanceIds = ["one"], StartedAt = started.AddMinutes(-3),
            CompletedAt = started.AddMinutes(-2), Failed = 1, Errors = [MaintenanceCoordinator.ScheduleClaimSaveError],
            OperationResults = [new() { ClientInstanceId = "one", State = "failed", Reason = MaintenanceCoordinator.ScheduleClaimSaveError }]
        }, new()
        {
            Trigger = "scheduled", Result = "partial", ClientInstanceIds = ["one"], StartedAt = started,
            CompletedAt = started.AddMinutes(1), Planned = 1, Skipped = 1,
            OperationResults = [new() { ClientInstanceId = "one", State = "ready" }]
        }]);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.Code == "maintenance.run"),
            started.UtcDateTime, It.Is<string>(reason => reason.Contains("schedule claim recovered")), It.IsAny<CancellationToken>()),
            recovered ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task Restart_DoesNotReplayPersistedMaintenanceFailuresAsNewObservations()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var completed = DateTimeOffset.UtcNow.AddHours(-2);
        db.OperationalIssues.Add(new() { Code = "maintenance.run", SubjectType = "maintenance", SubjectId = "[\"ONE\"]", LastObserved = completed.UtcDateTime.AddMinutes(1) });
        await db.SaveChangesAsync();
        var reporter = new Mock<IOperationalIssueReporter>();
        var maintenance = new Mock<IMaintenanceCoordinator>();
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns([new() { RunId = "old-failure", ClientInstanceIds = ["one"], Failed = 3, Result = "partial", CompletedAt = completed }]);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("Running", 10, true)]
    [InlineData("Running", 31, false)]
    [InlineData("Error", 1, false)]
    [InlineData("Timed out", 1, false)]
    [InlineData("Initializing", 1, false)]
    [InlineData("Backoff", 1, false)]
    [InlineData("Waiting for connectivity", 1, false)]
    public void WorkerRecovery_UsesCurrentProgressWithoutWaitingForFirstSearchBatch(string phase, int ageMinutes, bool healthy)
    {
        var now = DateTimeOffset.UtcNow;
        var state = new Torrentarr.Core.Interfaces.ProcessStatus
        {
            IsAlive = true,
            LastHeartbeat = now.UtcDateTime,
            Torrent = new("Sleeping", now, now.AddHours(1), now),
            Search = new(phase, now.AddMinutes(-ageMinutes))
        };
        OperationalIssueMonitor.HasHealthyProgress(state, now).Should().Be(healthy);
        state.LastHeartbeat = now.AddSeconds(-16).UtcDateTime;
        OperationalIssueMonitor.HasHealthyProgress(state, now).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyImportRescuePreDispatchHoldIsNotReportedAsExecutionFailure(bool mixed)
    {
        var reporter = new Mock<IOperationalIssueReporter>();
        var maintenance = new Mock<IMaintenanceCoordinator>();
        var run = new Torrentarr.Core.Models.MaintenanceRunSummary { ClientInstanceIds = ["one"], Failed = mixed ? 2 : 1, Result = "partial", CompletedAt = DateTimeOffset.UtcNow };
        run.Errors.Add("one: RemoveUnregisteredEntry (fixture): import.rescue: Import rescue is pending or this failed outcome has already been rescued Next: Wait for reconciliation and preserve confirmed imports from failed outcomes.");
        if (mixed) run.Errors.Add("one: RemoveUnregisteredEntry (other): operation failed");
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns([run]);
        await using var services = new ServiceCollection().AddSingleton(maintenance.Object).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "maintenance.run"), It.IsAny<CancellationToken>()), mixed ? Times.Once() : Times.Never());
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "maintenance.run"), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ReclassifiesOnlyTheMatchingHistoricalImportRescueHold(bool matching)
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var completed = DateTimeOffset.UtcNow.AddMinutes(-5);
        var reporter = new Mock<IOperationalIssueReporter>();
        var dropResolution = true;
        reporter.Setup(r => r.ResolveVerifiedAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (OperationalIssueReport report, DateTime _, string _, CancellationToken ct) =>
            {
                if (dropResolution) return;
                var saved = await db.OperationalIssues.SingleAsync(row => row.SubjectId == report.SubjectId, ct);
                saved.ResolvedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            });
        var maintenance = new Mock<IMaintenanceCoordinator>();
        var legacy = new Torrentarr.Core.Models.MaintenanceRunSummary { ClientInstanceIds = ["one"], Failed = 1, Result = "partial", CompletedAt = completed };
        legacy.Errors.Add("one: RemoveUnregisteredEntry (fixture): import.rescue: Import rescue is pending or this failed outcome has already been rescued Next: Wait for reconciliation and preserve confirmed imports from failed outcomes.");
        db.OperationalIssues.Add(new()
        {
            Code = "maintenance.run",
            SubjectType = "maintenance",
            SubjectId = "[\"ONE\"]",
            LastObserved = completed.UtcDateTime.AddSeconds(1),
            Impact = matching ? "1 action(s) failed for one. " + legacy.Errors.Single() : "Genuine failure in the same scope."
        });
        await db.SaveChangesAsync();
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns([legacy]);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.Code == "maintenance.run"), It.IsAny<DateTime>(),
            It.Is<string>(reason => reason.Contains("Reclassified historical pre-dispatch")), It.IsAny<CancellationToken>()), matching ? Times.Once() : Times.Never());
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "import.preflight"), It.IsAny<CancellationToken>()), Times.Never());
        if (matching)
        {
            (await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key.StartsWith("maintenance-monitor:v1:"))).Should().BeFalse();
            dropResolution = false;
            using var restarted = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, new(), NullLogger<OperationalIssueMonitor>.Instance);
            await restarted.InspectAsync(default);
            (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
            (await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key.StartsWith("maintenance-monitor:v1:"))).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData("failed", 1, false)]
    [InlineData("failed", 0, true)]
    [InlineData("partial", 0, true)]
    public async Task CompletedMaintenanceRuns_AreNotReplayedAcrossInspections(string result, int failedActions, bool runError)
    {
        var reports = new List<OperationalIssueReport>();
        var resolutions = new List<OperationalIssueReport>();
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        OperationalIssueReporter? actual = null;
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.Setup(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, CancellationToken>((r, _) => reports.Add(r)).Returns((OperationalIssueReport r, CancellationToken ct) => actual!.ReportAsync(r, ct));
        reporter.Setup(r => r.ResolveVerifiedAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, DateTime, string, CancellationToken>((r, _, _, _) => resolutions.Add(r))
            .Returns((OperationalIssueReport r, DateTime at, string note, CancellationToken ct) => actual!.ResolveVerifiedAsync(r, at, note, ct));
        var finished = DateTimeOffset.UtcNow.AddMinutes(-1);
        var history = new List<Torrentarr.Core.Models.MaintenanceRunSummary>
        {
            new() { RunId = "failed-first", ClientInstanceIds = ["one"], Failed = failedActions, Result = result, StartedAt = finished.AddMinutes(-1), CompletedAt = finished, OperationResults = [new() { ClientInstanceId = "one" }],
                Errors = runError ? ["Maintenance run did not finish."] : [] },
            new() { RunId = "success-second", ClientInstanceIds = ["one"], Result = "success", StartedAt = finished.AddSeconds(1), CompletedAt = finished.AddSeconds(2), OperationResults = [new() { ClientInstanceId = "one" }] }
        };
        var maintenance = new Mock<IMaintenanceCoordinator>();
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns(() => history);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var persistedReporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        actual = persistedReporter;
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object,
            new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reports.Should().ContainSingle(r => r.Code == "maintenance.run");
        if (runError) reports.Single().Impact.Should().Contain("Maintenance run did not finish.").And.NotContain("0 action(s) failed");
        resolutions.Should().Contain(r => r.Code == "maintenance.run" && r.SubjectType == "maintenance");
        var previousResolutions = resolutions.Count;
        await monitor.InspectAsync(default);
        reports.Should().HaveCount(1);
        resolutions.Should().HaveCount(previousResolutions);
    }

    [Fact]
    public async Task EqualCompletionTime_OverlappingRunCannotProveRecovery()
    {
        var reported = new List<OperationalIssueReport>();
        var resolved = new List<OperationalIssueReport>();
        var events = new List<(string Action, OperationalIssueReport Issue)>();
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        OperationalIssueReporter? actual = null;
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.Setup(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, CancellationToken>((r, _) =>
            {
                reported.Add(r);
                events.Add(("report", r));
            })
            .Returns((OperationalIssueReport r, CancellationToken ct) => actual!.ReportAsync(r, ct));
        reporter.Setup(r => r.ResolveVerifiedAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, DateTime, string, CancellationToken>((r, _, _, _) =>
            {
                resolved.Add(r);
                events.Add(("resolve", r));
            })
            .Returns((OperationalIssueReport r, DateTime at, string note, CancellationToken ct) => actual!.ResolveVerifiedAsync(r, at, note, ct));
        var started = DateTimeOffset.UtcNow.AddMinutes(-10);
        var completed = started.AddMinutes(5);
        // GetHistory returns newest first. The monitor must process the failure first.
        var history = new List<Torrentarr.Core.Models.MaintenanceRunSummary>
        {
            new() { RunId = "success-second", ClientInstanceIds = ["same"], Result = "success",
                StartedAt = started.AddMinutes(1), CompletedAt = completed, OperationResults = [new() { ClientInstanceId = "same" }]  },
            new() { RunId = "failure-first", ClientInstanceIds = ["same"], Result = "failed",
                Failed = 1, StartedAt = started, CompletedAt = completed, OperationResults = [new() { ClientInstanceId = "same" }]  }
        };
        var maintenance = new Mock<IMaintenanceCoordinator>();
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns(() => history);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var persistedReporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        actual = persistedReporter;
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(),
            reporter.Object, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reported.Should().ContainSingle(r => r.Code == "maintenance.run");
        resolved.Should().BeEmpty();
        events.Where(e => e.Issue.Code == "maintenance.run" && e.Issue.SubjectType == "maintenance")
            .Select(e => e.Action).Should().Equal("report");
        var resolutionCount = resolved.Count;
        await monitor.InspectAsync(default);
        reported.Should().HaveCount(1);
        resolved.Should().HaveCount(resolutionCount);
    }

    [Fact]
    public async Task RunsSharingCompletionTimestamp_AreProcessedOnceEach()
    {
        var reported = new List<OperationalIssueReport>();
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        OperationalIssueReporter? actual = null;
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.Setup(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, CancellationToken>((r, _) => reported.Add(r)).Returns((OperationalIssueReport r, CancellationToken ct) => actual!.ReportAsync(r, ct));
        var when = DateTimeOffset.UtcNow.AddMinutes(-1);
        var history = new List<Torrentarr.Core.Models.MaintenanceRunSummary>
        {
            new() { RunId = "one", ClientInstanceIds = ["same"], Failed = 1, Result = "failed", CompletedAt = when },
            new() { RunId = "two", ClientInstanceIds = ["same"], Failed = 1, Result = "failed", CompletedAt = when }
        };
        var maintenance = new Mock<IMaintenanceCoordinator>();
        maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns(() => history);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var persistedReporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        actual = persistedReporter;
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object,
            new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        await monitor.InspectAsync(default);
        reported.Should().HaveCount(2);
    }

    [Fact]
    public async Task MaintenanceCursorRequiresPersistedAcknowledgementAndDoesNotRecountAfterCommitGap()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var started = DateTimeOffset.UtcNow.AddMinutes(-20);
        var run = new MaintenanceRunSummary
        {
            RunId = "dropped-then-retried",
            ClientInstanceIds = ["fixture"],
            Failed = 1,
            Result = "failed",
            StartedAt = started,
            CompletedAt = started.AddMinutes(1),
            OperationResults = [new() { ClientInstanceId = "fixture", Operation = MaintenanceOperation.OrphanScan }]
        };
        var maintenance = new Mock<IMaintenanceCoordinator>(); maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns([run]);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var actual = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, new());
        var reporter = new Mock<IOperationalIssueReporter>();
        var dropped = true; var reports = 0;
        reporter.Setup(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Returns((OperationalIssueReport report, CancellationToken ct) => { reports++; return dropped ? Task.CompletedTask : actual.ReportAsync(report, ct); });
        using var monitor = new OperationalIssueMonitor(scopes, reporter.Object, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        (await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key.StartsWith("maintenance-monitor:v1:"))).Should().BeFalse();
        dropped = false;
        await monitor.InspectAsync(default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).Occurrences.Should().Be(1);
        var cursor = await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.StartsWith("maintenance-monitor:v1:"));
        // Simulate process exit after the issue commits but before the matching cursor commit.
        var older = Newtonsoft.Json.Linq.JObject.Parse(cursor.Data);
        older["CompletedAt"] = started.AddMinutes(-1).ToString("O");
        older["RunIds"] = new Newtonsoft.Json.Linq.JArray("older");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={older.ToString(Newtonsoft.Json.Formatting.None)} WHERE Key={cursor.Key}");
        using var restarted = new OperationalIssueMonitor(scopes, reporter.Object, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await restarted.InspectAsync(default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).Occurrences.Should().Be(1);
        reports.Should().Be(2);
    }

    [Fact]
    public async Task MultiClientMaintenanceFailureIsReportedOnce_AndOnlyCoveredScopeSuccessClearsIt()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var t = DateTimeOffset.UtcNow.AddMinutes(-20);
        MaintenanceRunSummary Run(int minute, string result, string[] clients, MaintenanceOperation operation, int failed = 0, int skipped = 0, bool held = false)
            => new()
            {
                ClientInstanceIds = clients.ToList(),
                Result = result,
                Failed = failed,
                Skipped = skipped,
                StartedAt = t.AddMinutes(minute),
                CompletedAt = t.AddMinutes(minute).AddSeconds(30),
                OperationResults = clients.Select(c => new MaintenanceOperationResult
                { ClientInstanceId = c, Operation = operation, State = held ? "blocked" : "ready" }).ToList()
            };
        var history = new List<MaintenanceRunSummary> { Run(0, "partial", ["healthy", "failed"], MaintenanceOperation.OrphanScan, failed: 1) };
        var maintenance = new Mock<IMaintenanceCoordinator>(); maintenance.Setup(m => m.GetHistory(It.IsAny<int>())).Returns(() => history);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(maintenance.Object).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        foreach (var run in new[]
        {
            Run(1, "success", ["healthy"], MaintenanceOperation.OrphanScan),
            Run(2, "success", ["failed", "healthy"], MaintenanceOperation.PrivateTagging),
            Run(3, "partial", ["failed", "healthy"], MaintenanceOperation.OrphanScan, skipped: 1),
            Run(4, "success", ["failed", "healthy"], MaintenanceOperation.OrphanScan, held: true),
            new MaintenanceRunSummary { Result = "success", ClientInstanceIds = ["failed", "healthy"], StartedAt = t.AddMinutes(5), CompletedAt = t.AddMinutes(5).AddSeconds(30) },
            new MaintenanceRunSummary { Result = "success", ClientInstanceIds = ["failed", "healthy"], StartedAt = t.AddMinutes(6), CompletedAt = t.AddMinutes(6).AddSeconds(30),
                OperationResults = [new() { ClientInstanceId = "failed", Excluded = 2 }, new() { ClientInstanceId = "healthy" }] },
            new MaintenanceRunSummary { Result = "success", ClientInstanceIds = ["failed", "healthy"], StartedAt = t.AddMinutes(7), CompletedAt = t.AddMinutes(7).AddSeconds(30),
                OperationResults = [new() { ClientInstanceId = "failed", Reason = "Orphan action budget is zero." }, new() { ClientInstanceId = "healthy" }] }
        })
        {
            history.Add(run); await monitor.InspectAsync(default); db.ChangeTracker.Clear();
            (await db.OperationalIssues.SingleAsync()).ResolvedAt.Should().BeNull();
        }
        history.Add(Run(8, "success", ["failed", "healthy", "sibling"], MaintenanceOperation.OrphanScan));
        await monitor.InspectAsync(default); db.ChangeTracker.Clear();
        var issue = await db.OperationalIssues.SingleAsync(); issue.ResolvedAt.Should().NotBeNull(); issue.Occurrences.Should().Be(1);
    }

    [Fact]
    public async Task PendingConfigurationNeverClearsAnError_AndRecoveryRequiresSuccessfulObservation()
    {
        var reports = new List<OperationalIssueReport>(); var resolved = new List<OperationalIssueReport>();
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.Setup(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>())).Callback<OperationalIssueReport, CancellationToken>((r, _) => reports.Add(r)).Returns(Task.CompletedTask);
        reporter.Setup(r => r.ResolveAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>())).Callback<OperationalIssueReport, CancellationToken>((r, _) => resolved.Add(r)).Returns(Task.CompletedTask);
        var state = new ConfigurationApplicationStatus(1, "error", new(), "Invalid saved configuration");
        var config = new Mock<IConfigReloader>(); config.Setup(c => c.GetStatus()).Returns(() => state);
        var online = false;
        var network = new Mock<IConnectivityService>(); network.SetupGet(n => n.LastChecked).Returns(DateTime.UtcNow); network.SetupGet(n => n.IsConnected).Returns(() => online);
        string? storageError = "Storage path is unreadable";
        var storage = new Mock<IFreeSpaceService>(); storage.Setup(s => s.GetFreeSpaceStatsAsync(It.IsAny<CancellationToken>())).Returns(() => Task.FromResult<IReadOnlyList<FreeSpaceStats>>([new() { ClientInstanceId = "client", Path = "/downloads", BelowThreshold = true, Error = storageError }]));
        await using var services = new ServiceCollection().AddSingleton(config.Object).AddSingleton(network.Object).AddSingleton(storage.Object).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, new TorrentarrConfig(), NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reports.Select(r => r.Code).Should().Contain(["config.apply", "network.internet", "storage.reserve"]);
        reports.Single(r => r.Code == "config.apply").Impact.Should().Contain("revision=");
        reports.Single(r => r.Code == "network.internet").Impact.Should().Contain("connectivity check=");
        reports.Single(r => r.Code == "storage.reserve").Impact.Should().Contain("/downloads").And.Contain("free=").And.Contain("reserve=");
        resolved.Should().BeEmpty();
        state = state with { State = "pending" }; await monitor.InspectAsync(default);
        resolved.Should().NotContain(r => r.Code == "config.apply");
        state = state with { State = "applied", Error = null }; online = true; storageError = null; await monitor.InspectAsync(default);
        resolved.Select(r => r.Code).Should().Contain(["config.apply", "network.internet", "storage.reserve"]);
    }

    [Fact]
    public async Task LowStorage_OnlyReportsAnIssueWhileEnforcementIsFailing()
    {
        var reporter = new Mock<IOperationalIssueReporter>();
        var observations = new FreeSpaceObservations();
        var storage = new Mock<IFreeSpaceService>();
        storage.Setup(s => s.GetFreeSpaceStatsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { ClientInstanceId = "client", Path = "/downloads", BelowThreshold = true }]);
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        storage.Setup(s => s.GetFreeSpaceStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var allocation = observations.Get(db, "client", "/downloads", 0);
            return [new FreeSpaceStats { ClientInstanceId = "client", Path = "/downloads", BelowThreshold = true,
                BlockedReason = allocation?.BlockedReason, EnforcementFailed = allocation?.EnforcementFailed,
                AllocationVerificationStartedAt = allocation?.StartedAt }];
        });
        await using var services = new ServiceCollection().AddSingleton(storage.Object).AddSingleton(observations).AddSingleton(db).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(),
            reporter.Object, new(), NullLogger<OperationalIssueMonitor>.Instance);

        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.Code == "storage.reserve"), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        await observations.SetAsync(db, "client", "/downloads", 0, new(0, 0, DateTimeOffset.UtcNow, "Client rejected pause.", EnforcementFailed: true), default);
        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "storage.reserve"
            && i.Impact.Contains("Client rejected pause.")), It.IsAny<CancellationToken>()), Times.Once);

        var started = DateTimeOffset.UtcNow;
        await observations.SetAsync(db, "client", "/downloads", 0, new(0, 0, DateTimeOffset.UtcNow, "Insufficient space above the reserve.", StartedAt: started), default);
        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.Code == "storage.reserve"),
            started.UtcDateTime, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }
    [Fact]
    public async Task StandaloneDiskMeasurementRecoveryDoesNotClearUnverifiedEnforcementFailure()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { FreeSpace = [new() { Path = "/downloads", Enabled = true, Limit = "1" }] };
        var diskError = "inaccessible";
        DateTimeOffset? verified = null;
        var storage = new Mock<IFreeSpaceService>();
        storage.Setup(s => s.GetFreeSpaceStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            [new FreeSpaceStats { ClientInstanceId = "client", Path = "/downloads", Error = string.IsNullOrEmpty(diskError) ? null : diskError, AllocationVerificationStartedAt = verified }]);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(storage.Object).AddSingleton(new FreeSpaceObservations()).BuildServiceProvider();
        var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        db.OperationalIssues.AsNoTracking().Single(i => i.Code == "storage.reserve").ResolvedAt.Should().BeNull();
        diskError = "";
        await monitor.InspectAsync(default);
        db.OperationalIssues.AsNoTracking().Single(i => i.Code == "storage.reserve").ResolvedAt.Should().NotBeNull();
        await reporter.ReportAsync(new("storage.reserve", "system", "Storage enforcement failed", "fixture", "fixture",
            ClientInstance: "client", SubjectType: "storage", SubjectId: "/downloads", Severity: "warning", Target: "config",
            Evidence: new IssueEvidence(Failure: FailureDiagnostics.Create("storage", "enforce reserve", "unknown"))), default);
        await monitor.InspectAsync(default);
        db.OperationalIssues.AsNoTracking().Single(i => i.Code == "storage.reserve").ResolvedAt.Should().BeNull();
        diskError = "inaccessible";
        await monitor.InspectAsync(default);
        var outstanding = db.OperationalIssues.AsNoTracking().Single(i => i.Code == "storage.reserve");
        outstanding.TryReadVerificationEvidence(out var evidence).Should().BeTrue();
        evidence!.Failure!.Operation.Should().Be("enforce reserve");
        diskError = "";
        await monitor.InspectAsync(default);
        db.OperationalIssues.AsNoTracking().Single(i => i.Code == "storage.reserve").ResolvedAt.Should().BeNull();
        verified = DateTimeOffset.UtcNow;
        await monitor.InspectAsync(default);
        db.OperationalIssues.AsNoTracking().Single(i => i.Code == "storage.reserve").ResolvedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task StorageMeasurementPreservesEnforcementFlushedDuringPendingSnapshot()
    {
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { FreeSpace = [new() { Path = "/downloads", Enabled = true, Limit = "1" }] };
        var storage = new Mock<IFreeSpaceService>();
        storage.Setup(s => s.GetFreeSpaceStatsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [new FreeSpaceStats { ClientInstanceId = "client", Path = "/downloads", Error = "inaccessible" }]);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(storage.Object).AddSingleton(new FreeSpaceObservations()).BuildServiceProvider();
        var actual = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var reporter = new Mock<IOperationalIssueReporter>();
        var flushed = false;
        reporter.SetupGet(r => r.Pending).Returns(() =>
        {
            if (!flushed)
            {
                // The buffered failure became durable just as Pending was read.
                flushed = true;
                actual.ReportAsync(new("storage.reserve", "system", "Storage enforcement failed", "fixture", "fixture",
                    ClientInstance: "client", SubjectType: "storage", SubjectId: "/downloads", Severity: "warning", Target: "config",
                    Evidence: new IssueEvidence(Failure: FailureDiagnostics.Create("storage", "enforce reserve", "unknown"))), default)
                    .GetAwaiter().GetResult();
            }
            return [];
        });
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, config, NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "storage.reserve"
            && i.Evidence!.Failure!.Operation == "enforce reserve"), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(TestPaths.TempPath, "migration-issues-" + Guid.NewGuid().ToString("N"))).FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

}

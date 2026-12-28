using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Xunit;
using Xunit.Abstractions;

namespace Torrentarr.Infrastructure.Tests.Services;

[Collection(nameof(ConfigReloaderTests))]
public sealed class MaintenanceSafetyTests : IDisposable
{
    private const string RegistrationEndpointA = "4D285CAE0314918F3507F6F3A6ED5293910CDDB5104B29CD7939BC582D3F1D14";
    private const string RegistrationEndpointALower = "4d285cae0314918f3507f6f3a6ed5293910cddb5104b29cd7939bc582d3f1d14";
    private const string RegistrationEndpointB = "E54042934B2E3B78D6C99B33507A4B565A12B25A0DAA2A8E7EB6ED7BB2114DD7";

    [Fact]
    public void AccountingGroupsExcludeUncontactedTorrentsAndSeparateDifferentCausesOnTheSameTracker()
    {
        ProtectionDecision Row(string hash, int status, string? message = null) => new()
        {
            ClientInstanceId = "one",
            TorrentHash = hash,
            Tracker = "tracker.example",
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed",
            TrackerStatus = status,
            TrackerMessage = message
        };
        var uncontacted = Row("paused", 1);
        var rows = new[] { Row("deleted", 5, "Torrent has been deleted."), Row("limited", 2, "Rate limit exceeded."), uncontacted };
        var issues = OperationalIssueMonitor.TrackerAccountingIssues(rows).ToList();
        issues.Should().HaveCount(2);
        issues.Should().OnlyContain(i => i.Evidence!.AffectedTorrents == 1);
        issues.Select(i => i.Code).Should().BeEquivalentTo(["automation.tracker-registration", "automation.tracker-accounting"]);
        uncontacted.DeadlineRisk = "unachievable";
        OperationalIssueMonitor.TrackerAccountingIssues([uncontacted]).Should().BeEmpty();
        OperationalIssueMonitor.ProtectionIssues([uncontacted]).Should().ContainSingle();
    }

    [Fact]
    public void NewUnreachableStatusGroupsActualFailuresWithoutUncontactedCopies()
    {
        var rows = new[] { "first.example", "second.example" }.Select(host => new ProtectionDecision
        {
            ClientInstanceId = "one",
            TorrentHash = host,
            Tracker = host,
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed",
            TrackerStatus = 6
        }).ToList();
        rows.Add(new()
        {
            ClientInstanceId = "one",
            TorrentHash = "paused",
            Tracker = "first.example",
            State = "unknown",
            UnknownReason = "tracker-accounting-unconfirmed",
            TrackerStatus = 1
        });
        var issue = OperationalIssueMonitor.TrackerAccountingIssues(rows).Should().ContainSingle().Subject;
        issue.Code.Should().Be("automation.client-network");
        issue.Evidence!.AffectedTorrents.Should().Be(2);
    }

    [Fact]
    public async Task TrackerRecoveryBudgetIsPerClientInspection()
    {
        for (var i = 0; i < 4; i++) { var torrent = AddTorrent("retry" + i, "retry" + i + ".mkv"); torrent.State = "stalledUP"; }
        _client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => new List<TorrentTracker>
            { new() { Url = $"https://{hash}.example/announce", Status = 4, Msg = "Connection timed out" } });
        _client.Setup(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupScopeOverrideReachesPreviewAndApplyWithoutBroadeningOtherOperations(bool recycle)
    {
        var torrent = AddTorrent(); torrent.Category = "outside-arr";
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        ClientConfig.Maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = true, ExecutionMode = "automatic", Scope = "all" };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 4, Msg = "torrent has been deleted" }]);
        await ObserveSustainedRegistrationRejection(torrent);
        MaintenanceCoordinator.IsCategoryAndTagInScope(torrent, ClientConfig, _config).Should().BeFalse();
        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        plan.Actions.Should().ContainSingle().Which.Kind.Should().Be(MaintenanceActionKind.RemoveUnregisteredEntry);
        plan.Actions[0].BlockedReason.Should().BeNull();
        var run = await _maintenance.RunAsync(["one"], "scheduled", operations: [MaintenanceOperation.UnregisteredCleanup]);
        run.Result.Should().Be("success");
        _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(h => h.Contains(torrent.Hash)), false, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrackerCauseReplacesOldAccountingAndDeadlineAlertsWithoutClearingProtection(bool network)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.Ratio = 0;
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        var hosts = network ? new[] { "first.example", "second.example" } : new[] { "first.example" };
        ClientConfig.Trackers = hosts.Select(host => new TrackerConfig
        {
            Uri = host,
            Protection = new() { Enabled = true, CompletionMode = "time", FulfillmentHours = 168 }
        }).ToList();
        var trackers = hosts.Select(host => new TorrentTracker
        {
            Url = "https://" + host + "/announce",
            Status = 4,
            Msg = network ? "Host not found" : "You already have 3 peers on this torrent. Ignoring."
        }).ToList();
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        var since = DateTime.UtcNow.AddHours(-1);
        _db.OperationalIssues.Add(new()
        {
            Code = "automation.protection",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "torrent",
            SubjectId = torrent.Hash,
            FirstObserved = since,
            LastObserved = since
        });
        foreach (var host in hosts)
            _db.OperationalIssues.Add(new()
            {
                Code = "automation.tracker-accounting",
                Category = "automation",
                ClientInstance = "one",
                SubjectType = "tracker",
                SubjectId = host,
                FirstObserved = since,
                LastObserved = since,
                EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(
                    AffectedTorrents: 1, TorrentHashes: [torrent.Hash]))
            });
        await _db.SaveChangesAsync();
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        automation.GetStatus().ProtectionIssues.Should().ContainSingle();
        await monitor.InspectAsync(default);
        var rootCode = network ? "automation.client-network" : "automation.tracker-peer-limit";
        (await _db.OperationalIssues.AsNoTracking().CountAsync(i => i.Category == "automation" && i.ResolvedAt == null))
            .Should().Be(hosts.Length + 2, "old alerts remain visible during the replacement's display grace period");
        await _db.OperationalIssues.Where(i => i.Code == rootCode).ExecuteUpdateAsync(s => s.SetProperty(i => i.FirstObserved, since));
        await monitor.InspectAsync(default);
        var active = await _db.OperationalIssues.AsNoTracking().Where(i => i.Category == "automation" && i.ResolvedAt == null).ToListAsync();
        active.Should().ContainSingle().Which.Code.Should().Be(rootCode);
        active[0].Severity.Should().Be("error");
        active[0].Evidence!.AffectedTorrents.Should().Be(1);
        var history = await _db.OperationalIssues.AsNoTracking().Where(i => i.Category == "automation" && i.ResolvedAt != null).ToListAsync();
        history.Should().HaveCount(hosts.Length + 1).And.OnlyContain(i => i.Resolution!.Contains("Consolidated"));
        _seeding.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        foreach (var tracker in trackers) { tracker.Status = 2; tracker.Msg = ""; }
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        active = await _db.OperationalIssues.AsNoTracking().Where(i => i.Category == "automation" && i.ResolvedAt == null).ToListAsync();
        active.Should().HaveCount(hosts.Length).And.OnlyContain(i => i.Code == "automation.protection",
            "after announces recover, independent unmet tracker obligations must remain visible");
        var recovered = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == rootCode);
        recovered.Resolution.Should().Be("Verified a working tracker in the client");
        _seeding.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    public async Task TrackerGroupWithoutCompleteRecoveryEvidenceRemainsActive(int trackerStatus, bool knownScope)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.Ratio = 0;
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { Enabled = true, MinimumSeedHours = 192 } }];
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = trackerStatus }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        _db.OperationalIssues.Add(new()
        {
            Code = "automation.tracker-accounting",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "tracker.example",
            LastObserved = DateTime.UtcNow.AddMinutes(-1),
            EvidenceJson = knownScope ? System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(
                AffectedTorrents: 1, TorrentHashes: [torrent.Hash])) : null
        });
        await _db.SaveChangesAsync();
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        var old = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-accounting");
        old.ResolvedAt.Should().BeNull();
        old.Resolution.Should().BeNull();
        _seeding.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
    }

    [Theory]
    [InlineData("all-absent", true)]
    [InlineData("one-present", false)]
    [InlineData("incomplete-identity", false)]
    public async Task RegistrationIssueClosesOnlyWhenItsCompleteKnownAffectedSetIsAbsent(string scenario, bool resolved)
    {
        var unrelated = AddTorrent("remaining");
        unrelated.IsPrivate = true;
        unrelated.RatioLimit = -1; unrelated.SeedingTimeLimit = -1; unrelated.InactiveSeedingTimeLimit = -1;
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { Enabled = true, MinimumSeedHours = 192 } }];
        _client.Setup(c => c.GetTorrentTrackersAsync(unrelated.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 0 }]);
        var known = scenario == "one-present" ? new[] { "gone-a", unrelated.Hash } : new[] { "gone-a", "gone-b" };
        _db.OperationalIssues.Add(new()
        {
            Code = "automation.tracker-registration",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "tracker.example",
            LastObserved = DateTime.UtcNow.AddMinutes(-1),
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(
                AffectedTorrents: scenario == "incomplete-identity" ? 3 : 2, TorrentHashes: known))
        });
        await _db.SaveChangesAsync();
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        var old = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration");
        (old.ResolvedAt != null).Should().Be(resolved);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("deferred", true)]
    [InlineData("new-rejection", false)]
    [InlineData("recent-rejection", false)]
    [InlineData("newer-parked-rejection", false)]
    [InlineData("connection-failure", false)]
    [InlineData("accounting-failure", false)]
    [InlineData("unowned", false)]
    [InlineData("unconfirmed-pause", false)]
    [InlineData("wrong-endpoint", false)]
    [InlineData("wrong-incarnation", false)]
    [InlineData("auto-resume-disabled", false)]
    [InlineData("incomplete-identity", false)]
    [InlineData("missing-observation", false)]
    [InlineData("deadline-risk", false)]
    [InlineData("unverified-alternative", false)]
    public async Task RegistrationGroupDefersOnlyWhenEveryAffectedEntryHasVerifiedRoutineHandling(string scenario, bool resolved)
    {
        var now = DateTimeOffset.UtcNow;
        var old = now.AddHours(-2);
        ClientConfig.AutoResume = scenario != "auto-resume-disabled";
        ClientConfig.Maintenance.Unregistered.ParkIncomplete = true;
        ClientConfig.Maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = true, ExecutionMode = "automatic" };
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new()
        {
            Enabled = true, MinimumSeedHours = 192, FulfillmentHours = scenario == "deadline-risk" ? 1 : null
        } }];
        var torrents = Enumerable.Range(0, 5).Select(i => AddTorrent("affected-" + i, $"fixture-{i}.mkv")).ToArray();
        foreach (var (torrent, index) in torrents.Select((t, i) => (t, i)))
        {
            torrent.AddedOn = now.AddDays(-2).ToUnixTimeSeconds() + index;
            torrent.EndpointBinding = RegistrationEndpointA;
            torrent.IsPrivate = true;
            torrent.Ratio = 0.1;
            torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
            if (index == 0) torrent.State = "stalledUP";
            else
            {
                torrent.State = "stoppedDL";
                torrent.Progress = scenario == "deadline-risk" && index == 4 ? 0.5 : 0;
                torrent.AmountLeft = 100;
                torrent.SeedingTime = 0;
                MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(torrent), new PauseOwnership
                {
                    Owned = scenario != "unowned" || index != 4,
                    PauseObserved = scenario != "unconfirmed-pause" || index != 4,
                    AddedOn = scenario == "wrong-incarnation" && index == 4 ? torrent.AddedOn - 1 : torrent.AddedOn,
                    EndpointBinding = scenario == "wrong-endpoint" && index == 4 ? "previous-endpoint" : torrent.EndpointBinding
                });
            }
            // These are previously observed registration incidents. The normal inspection must
            // independently clear the working entry and defer the actually parked entries.
            await MaintenancePersistence.UpdateTrackerIssueAsync(_db,
                MaintenancePersistence.Key("one", torrent.Hash, "tracker-issue"),
                new("one", torrent.Hash, torrent.Name, "Earlier registration rejection", torrent.AddedOn), old, default);
        }
        var trackers = torrents.ToDictionary(t => t.Hash, t => new List<TorrentTracker>
        {
            new() { Url = "https://tracker.example/announce", Status = 1 },
            new() { Url = "https://alternate.example/announce", Status = t == torrents[0] && scenario != "unverified-alternative" ? 2 : 1 }
        });
        if (scenario == "new-rejection") { trackers[torrents[4].Hash][0].Status = 4; trackers[torrents[4].Hash][0].Msg = "unregistered torrent"; }
        if (scenario == "recent-rejection")
            await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrents[4],
                [new() { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" }],
                ClientConfig.Maintenance.Unregistered, now.AddMinutes(-1), default);
        if (scenario == "connection-failure") { trackers[torrents[0].Hash][0].Status = 6; trackers[torrents[0].Hash][0].Msg = "Network is unreachable"; }
        if (scenario == "accounting-failure") trackers[torrents[0].Hash][1].Msg = "Rate limit exceeded";
        _client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => trackers[hash]);
        if (scenario == "missing-observation")
            _client.Setup(c => c.GetTorrentTrackersAsync(torrents[4].Hash, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Tracker observations unavailable"));
        const string code = "automation.tracker-registration";
        _db.OperationalIssues.Add(new()
        {
            Code = code,
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "tracker.example",
            FirstObserved = old.UtcDateTime,
            LastObserved = old.UtcDateTime,
            Severity = "warning",
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(
                AffectedTorrents: scenario == "incomplete-identity" ? 6 : 1, TorrentHashes: torrents.Select(t => t.Hash).ToArray()))
        });
        await _db.SaveChangesAsync();
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        if (scenario == "newer-parked-rejection")
        {
            var parked = automation.GetStatus().TrackerIssues.Single(t => t.TorrentHash == torrents[4].Hash);
            await MaintenancePersistence.UpdateTrackerIssueAsync(_db,
                MaintenancePersistence.Key("one", parked.TorrentHash, "tracker-issue"),
                parked with { Reason = "Parked incomplete torrent. The tracker rejection is still present." },
                parked.ObservedAt!.Value.AddTicks(1), default);
        }
        await monitor.InspectAsync(default);
        var group = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        (group.ResolvedAt != null).Should().Be(resolved);
        if (resolved)
        {
            group.Resolution.Should().Contain("Tracker-account clearance was not verified");
            automation.GetStatus().TrackerIssues.Should().HaveCount(4).And.OnlyContain(t => !t.RequiresAttention);
            _seeding.HnrAllowsDelete(torrents[0], trackers[torrents[0].Hash]).Should().BeFalse();
            trackers[torrents[4].Hash][0].Status = 4;
            trackers[torrents[4].Hash][0].Msg = "unregistered torrent";
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
            await Inspect(automation, default);
            await monitor.InspectAsync(default);
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().BeNull("fresh rejections reopen the warning");
        }
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{\"Owned\":\"invalid\"}")]
    public async Task MalformedPauseReceiptCannotVerifyRegistrationDeferralOrInterruptOtherGroupRecovery(string malformed)
    {
        var now = DateTimeOffset.UtcNow;
        var old = now.AddHours(-2);
        ClientConfig.AutoResume = true;
        ClientConfig.Maintenance.Unregistered.ParkIncomplete = true;
        ClientConfig.Maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = true, ExecutionMode = "automatic" };
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { Enabled = true, MinimumSeedHours = 192 } }];
        var alternate = AddTorrent("alternate"); alternate.State = "stalledUP";
        var parked = AddTorrent("parked", "parked.mkv"); parked.State = "stoppedDL"; parked.Progress = 0; parked.AmountLeft = 100; parked.SeedingTime = 0;
        foreach (var torrent in new[] { alternate, parked })
        {
            torrent.AddedOn = now.AddDays(-2).ToUnixTimeSeconds(); torrent.EndpointBinding = "fixture-endpoint";
            torrent.IsPrivate = true; torrent.Ratio = 0.1;
            torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
            await MaintenancePersistence.UpdateTrackerIssueAsync(_db,
                MaintenancePersistence.Key("one", torrent.Hash, "tracker-issue"),
                new("one", torrent.Hash, torrent.Name, "Earlier registration rejection", torrent.AddedOn), old, default);
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([
                new() { Url = "https://tracker.example/announce", Status = 1 },
                new() { Url = "https://alternate.example/announce", Status = torrent == alternate ? 2 : 1 }
            ]);
        }
        var pauseKey = FreeSpacePauseGuard.Key(parked);
        MaintenancePersistence.Write(_db, pauseKey, new PauseOwnership
        {
            Owned = true,
            PauseObserved = true,
            AddedOn = parked.AddedOn,
            EndpointBinding = parked.EndpointBinding
        });
        var healthy = AddTorrent("healthy", "healthy.mkv");
        _client.Setup(c => c.GetTorrentTrackersAsync(healthy.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://healthy.example/announce", Status = 2 }]);
        var affected = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = "automation.tracker-registration",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "tracker.example",
            FirstObserved = old.UtcDateTime,
            LastObserved = old.UtcDateTime,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 2, TorrentHashes: [alternate.Hash, parked.Hash]))
        };
        _db.OperationalIssues.AddRange(affected, new()
        {
            Code = "automation.tracker-registration",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "healthy.example",
            FirstObserved = old.UtcDateTime,
            LastObserved = old.UtcDateTime,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 1, TorrentHashes: [healthy.Hash]))
        });
        await _db.SaveChangesAsync();
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        automation.HasObservedFullInventory("one").Should().BeTrue();
        automation.VerifiedRegistrationDeferral(affected, _db, automation.GetStatus()).Should().NotBeNull("all evidence is valid before corruption");
        _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={malformed} WHERE Key={pauseKey}");

        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration" && i.SubjectId == "tracker.example")).ResolvedAt.Should().BeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration" && i.SubjectId == "healthy.example")).ResolvedAt.Should().NotBeNull();
        automation.VerifiedRegistrationDeferral(affected, _db, automation.GetStatus()).Should().BeNull();
        MaintenancePersistence.ReadRaw(_db, pauseKey).Should().Be(malformed);
        Action mutationRead = () => FreeSpacePauseGuard.Read(_db, parked);
        if (malformed == "null") mutationRead.Should().Throw<InvalidDataException>();
        else mutationRead.Should().Throw<Newtonsoft.Json.JsonException>();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("null sample")]
    public async Task RegistrationProofMethodsRejectUnreadableHistoricalEvidence(string malformed)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.EndpointBinding = "fixture-endpoint";
        torrent.Ratio = 0.1; torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { Enabled = true, MinimumSeedHours = 192 } }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([
            new() { Url = "https://tracker.example/announce", Status = 1 },
            new() { Url = "https://alternate.example/announce", Status = 2 }
        ]);
        var now = DateTime.UtcNow.AddMinutes(-2);
        var deferred = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = "automation.tracker-registration",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "tracker.example",
            FirstObserved = now,
            LastObserved = now,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 1, TorrentHashes: [torrent.Hash]))
        };
        var absent = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = "automation.tracker-registration",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "absent.example",
            FirstObserved = now,
            LastObserved = now,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 1, TorrentHashes: ["absent"]))
        };
        _db.OperationalIssues.AddRange(deferred, absent); await _db.SaveChangesAsync();
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var status = automation.GetStatus();
        automation.VerifiedRegistrationDeferral(deferred, _db, status).Should().NotBeNull();
        automation.VerifiedAffectedRegistrationEntriesAbsent(absent).Should().NotBeNull();
        string Invalid(string hash) => malformed == "null sample" ? System.Text.Json.JsonSerializer.Serialize(new
        { AffectedTorrents = 1, TorrentHashes = new[] { hash }, Files = new object?[] { null } }) : malformed;
        deferred.EvidenceJson = Invalid(torrent.Hash); absent.EvidenceJson = Invalid("absent");
        await _db.SaveChangesAsync();
        var rows = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == "automation.tracker-registration").ToListAsync();
        automation.VerifiedRegistrationDeferral(rows.Single(i => i.Id == deferred.Id), _db, status).Should().BeNull();
        automation.VerifiedAffectedRegistrationEntriesAbsent(rows.Single(i => i.Id == absent.Id)).Should().BeNull();
        TorrentAutomationService.KnownAffectedHashes(rows.Single(i => i.Id == absent.Id)).Should().BeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == absent.Id)).EvidenceJson.Should().Be(Invalid("absent"));
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("{", false)]
    [InlineData("{\"LastRejected\":\"not-a-date\"}", false)]
    [InlineData("null", true)]
    [InlineData("{", true)]
    [InlineData("{\"TrackerKey\":null}", true)]
    [InlineData("null", true, true)]
    [InlineData("{", true, true)]
    [InlineData("{\"LastRejected\":\"not-a-date\"}", true, true)]
    [InlineData("{\"TrackerKey\":null}", true, true)]
    [InlineData("null", false, true)]
    [InlineData("{", false, true)]
    [InlineData("{\"LastRejected\":\"not-a-date\"}", false, true)]
    [InlineData("{\"TrackerKey\":null}", false, true)]
    public async Task MalformedRegistrationEvidenceHoldsOnlyAffectedGroupAndDoesNotInterruptOtherRecovery(string malformed, bool alternate, bool cleanup = false)
    {
        var affected = AddTorrent("affected"); affected.IsPrivate = true; affected.EndpointBinding = cleanup ? RegistrationEndpointA : "fixture-endpoint";
        affected.Ratio = 0.1; affected.RatioLimit = -1; affected.SeedingTimeLimit = -1; affected.InactiveSeedingTimeLimit = -1;
        var healthy = AddTorrent("healthy", "healthy.mkv");
        ClientConfig.Maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = cleanup, ExecutionMode = "automatic" };
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { Enabled = true, MinimumSeedHours = 192 } }];
        List<TorrentTracker> affectedTrackers = [new() { Url = "https://tracker.example/announce", Status = alternate ? 1 : 0 }];
        if (alternate) affectedTrackers.Add(new() { Url = "https://alternate.example/announce", Status = 2 });
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(affectedTrackers);
        _client.Setup(c => c.GetTorrentTrackersAsync(healthy.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://good.example/announce", Status = 2 }]);
        var now = DateTime.UtcNow.AddMinutes(-2);
        var old = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = "automation.tracker-registration",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "tracker.example",
            FirstObserved = now,
            LastObserved = now,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 1, TorrentHashes: [affected.Hash]))
        };
        _db.OperationalIssues.AddRange(old, new()
        {
            Code = "automation.tracker",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "torrent",
            SubjectId = healthy.Hash,
            FirstObserved = now,
            LastObserved = now
        }, new()
        {
            Code = "automation.tracker-registration",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "good.example",
            FirstObserved = now,
            LastObserved = now,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 1, TorrentHashes: [healthy.Hash]))
        });
        await _db.SaveChangesAsync();
        var key = MaintenancePersistence.Key("one", affected.Hash, "tracker-registration");
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {malformed})");
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        automation.GetStatus().Inspections.Single().ConsecutiveFailures.Should().Be(0);
        automation.HasObservedFullInventory("one").Should().BeTrue();
        if (alternate) automation.VerifiedRegistrationDeferral(old, _db, automation.GetStatus()).Should().BeNull();
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration" && i.SubjectId == "tracker.example")).ResolvedAt.Should().BeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration" && i.SubjectId == "good.example")).ResolvedAt.Should().NotBeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration-evidence")).ResolvedAt.Should().BeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker")).ResolvedAt.Should().NotBeNull();
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(malformed);
        MaintenancePersistence.Write(_db, key, new RegistrationObservation());
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration-evidence")).ResolvedAt.Should().NotBeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration" && i.SubjectId == "tracker.example"))
            .ResolvedAt.HasValue.Should().Be(alternate, "readable evidence alone does not clear an uncontacted tracker without an alternate");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("{", false)]
    [InlineData("{\"LastRejected\":\"not-a-date\"}", false)]
    [InlineData("{\"TrackerKey\":null}", false)]
    [InlineData("null", true)]
    [InlineData("{\"TrackerKey\":null}", true)]
    public async Task UnreadableRegistrationReceiptBlocksOnlyItsOwnMaintenanceCandidate(string malformed, bool park)
    {
        var affected = AddTorrent("affected"); affected.EndpointBinding = RegistrationEndpointA;
        var sibling = AddTorrent("sibling", "sibling.mkv"); sibling.EndpointBinding = RegistrationEndpointA;
        var maintenance = ClientConfig.Maintenance; maintenance.Unregistered.Enabled = true;
        maintenance.Unregistered.ParkIncomplete = park;
        maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = true, ExecutionMode = park ? "manual" : "automatic" };
        var rejected = new TorrentTracker { Url = "https://bad.example/announce", Status = 4, Msg = "unregistered torrent" };
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([rejected]);
        if (park)
        {
            affected.State = "downloading"; affected.Progress = 0.25; affected.DownloadSpeed = 0;
        }
        await ObserveSustainedRegistrationRejection(sibling, "https://good.example/announce");
        var key = MaintenancePersistence.Key("one", affected.Hash, "tracker-registration");
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {malformed})");
        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        plan.Actions.Should().ContainSingle(a => a.TorrentHash == sibling.Hash && a.BlockedReason == null);
        var result = plan.OperationResults.Should().ContainSingle().Which;
        result.State.Should().Be("partial"); result.Uninspectable.Should().Be(1); result.Examined.Should().Be(1);
        result.Reason.Should().Contain("registration");
        if (!park)
        {
            var description = _seeding.DescribeTrackerRejection(affected, ClientConfig, [rejected], true);
            description.RequiresAttention.Should().BeTrue(); description.Reason.Should().Contain("unavailable");
        }
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, affected, [rejected], maintenance.Unregistered, DateTimeOffset.UtcNow, default);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, affected, [new() { Url = rejected.Url, Status = 2 }], maintenance.Unregistered, DateTimeOffset.UtcNow, default);
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = rejected.Url, Status = 2 }]);
        var healthyPlan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        healthyPlan.Actions.Should().ContainSingle(a => a.TorrentHash == sibling.Hash && a.BlockedReason == null);
        healthyPlan.OperationResults.Should().ContainSingle().Which.State.Should().Be("ready",
            "fresh healthy tracker evidence independently rules out registration cleanup; the unreadable receipt remains diagnostic evidence");
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(malformed);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(0, false, "malformed", "blocked", 1, 0)]
    [InlineData(0, true, "malformed", "partial", 1, 0)]
    [InlineData(1, true, "malformed", "partial", 1, 1)]
    [InlineData(0, false, "empty", "ready", 0, 0)]
    [InlineData(0, true, "empty", "ready", 0, 0)]
    [InlineData(0, false, "healthy", "ready", 0, 0)]
    [InlineData(1, true, "empty", "ready", 0, 1)]
    public async Task RegistrationPreviewClassifiesUnreadableEvidenceBeforeActionBudget(int budget, bool sibling, string receipt,
        string expectedState, int uninspectable, int actions)
    {
        var settings = ClientConfig.Maintenance;
        settings.Unregistered.Enabled = true;
        settings.Operations["UnregisteredCleanup"] = new() { Enabled = true, ExecutionMode = "automatic", MaxActionsPerRun = budget };
        if (sibling)
        {
            var valid = AddTorrent("valid", "valid.mkv");
            await ObserveSustainedRegistrationRejection(valid, "https://valid.example/announce");
        }
        string? key = null;
        if (receipt != "empty")
        {
            var affected = AddTorrent("affected"); affected.EndpointBinding = RegistrationEndpointA;
            key = MaintenancePersistence.Key("one", affected.Hash, "tracker-registration");
            _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {"null"})");
            _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(receipt == "healthy"
                ? [new() { Url = "https://fixture.example/announce", Status = 2 }]
                : [new() { Url = "https://fixture.example/announce", Status = 4, Msg = "unregistered torrent" }]);
        }
        const string code = "maintenance.preview.local-inspection-failed";
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new(code, "automation", "Older preview inspection failure", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "UnregisteredCleanup"));
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.UnregisteredCleanup] });
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.HasValue.Should().Be(uninspectable == 0);
        var result = plan.OperationResults.Should().ContainSingle().Which;
        result.State.Should().Be(expectedState); result.Uninspectable.Should().Be(uninspectable);
        result.Examined.Should().Be(_torrents.Count - uninspectable);
        plan.Actions.Should().HaveCount(actions);
        if (actions > 0) plan.Actions.Should().OnlyContain(a => a.TorrentHash == "valid" && a.BlockedReason == null);
        if (key != null) MaintenancePersistence.ReadRaw(_db, key).Should().Be("null");
        if (budget == 0) (await maintenance.ApplyOnceAsync(plan.PlanId)).Applied.Should().Be(0);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParkingRechecksRegistrationReadabilityAfterClaim(bool corrupt)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = RegistrationEndpointA;
        torrent.State = "downloading"; torrent.Progress = 0.25; torrent.DownloadSpeed = 0;
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        ClientConfig.Maintenance.Unregistered.ParkIncomplete = true;
        var tracker = new TorrentTracker { Url = "https://bad.example/announce", Status = 4, Msg = "unregistered torrent" };
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration");
        var changed = false;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (corrupt && !changed && TorrentStateCommands.PendingCommand(_db, torrent) is { Kind: TorrentStateCommands.RoutinePause, Stage: "dispatching" })
            {
                _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {"null"})");
                changed = true;
            }
            return [tracker];
        });
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        plan.Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.ParkTorrent && a.BlockedReason == null);
        var run = await Apply(plan);
        changed.Should().Be(corrupt);
        run.Applied.Should().Be(corrupt ? 0 : 1);
        if (corrupt) MaintenancePersistence.ReadRaw(_db, key).Should().Be("null");
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(corrupt ? 0 : 1));
    }

    [Theory]
    [InlineData(RegistrationEndpointA, RegistrationEndpointA, false, true)]
    [InlineData(RegistrationEndpointA, RegistrationEndpointALower, false, true)]
    [InlineData(null, RegistrationEndpointA, false, true)]
    [InlineData(RegistrationEndpointA, null, false, true)]
    [InlineData("", RegistrationEndpointA, false, true)]
    [InlineData(RegistrationEndpointA, " ", false, true)]
    [InlineData(RegistrationEndpointA, "malformed-endpoint", false, true)]
    [InlineData("malformed-endpoint", RegistrationEndpointA, false, true)]
    [InlineData("malformed-endpoint", "other-malformed-endpoint", false, true)]
    [InlineData(RegistrationEndpointA, RegistrationEndpointB, false, false)]
    [InlineData(RegistrationEndpointA, RegistrationEndpointA, true, false)]
    public async Task RegistrationVerificationPreservesRecentEvidenceUntilDifferentIdentityIsProved(string? currentEndpoint,
        string? recordedEndpoint, bool readded, bool blocked)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = currentEndpoint;
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var now = DateTimeOffset.UtcNow;
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration"), new RegistrationObservation
        {
            TrackerKey = "fixture",
            AddedOn = readded ? torrent.AddedOn + 1 : torrent.AddedOn,
            EndpointBinding = recordedEndpoint,
            FirstRejected = now.AddMinutes(-2),
            LastRejected = now.AddMinutes(-1)
        });
        automation.RegistrationEvidenceBlocksVerification(_db, "one", torrent.Hash, now).Should().Be(blocked);
    }

    [Theory]
    [InlineData("malformed-endpoint", false, true)]
    [InlineData(RegistrationEndpointALower, false, true)]
    [InlineData(RegistrationEndpointA, false, true)]
    [InlineData(RegistrationEndpointB, false, false)]
    [InlineData(RegistrationEndpointA, true, false)]
    public async Task RegistrationGroupDeferralRequiresVerifiedRetirementOfRecentEndpointEvidence(string recordedEndpoint, bool readded, bool blocked)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.EndpointBinding = RegistrationEndpointA;
        torrent.Ratio = .1; torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        ClientConfig.Maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = false };
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { Enabled = true, MinimumSeedHours = 192 } }];
        var trackers = new List<TorrentTracker>
        {
            new() { Url = "https://tracker.example/announce", Status = 1 },
            new() { Url = "https://alternate.example/announce", Status = 2 }
        };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => trackers);
        var now = DateTimeOffset.UtcNow;
        var old = new OperationalIssue
        {
            Code = "automation.tracker-registration",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "tracker.example",
            FirstObserved = now.UtcDateTime.AddMinutes(-3),
            LastObserved = now.UtcDateTime.AddMinutes(-3),
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 1, TorrentHashes: [torrent.Hash]))
        };
        _db.OperationalIssues.Add(old); await _db.SaveChangesAsync();
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration");
        MaintenancePersistence.Write(_db, key, new RegistrationObservation
        {
            EndpointBinding = recordedEndpoint,
            AddedOn = readded ? torrent.AddedOn + 1 : torrent.AddedOn,
            TrackerKey = MaintenanceRecovery.RegistrationTrackerKey(trackers[0]),
            FirstRejected = now.AddMinutes(-2),
            LastRejected = now.AddMinutes(-1)
        });
        var recorded = MaintenancePersistence.ReadRaw(_db, key);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        automation.HasObservedFullInventory("one").Should().BeTrue();
        await monitor.InspectAsync(default);
        var row = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration");
        row.ResolvedAt.HasValue.Should().Be(!blocked);
        automation.RegistrationEvidenceBlocksVerification(_db, "one", torrent.Hash, now).Should().Be(blocked);
        automation.VerifiedRegistrationDeferral(old, _db, automation.GetStatus()).HasValue.Should().Be(!blocked);
        if (!blocked) row.Resolution.Should().Contain("Tracker-account clearance was not verified");
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(recorded, "cleanup remains disabled");
        if (blocked)
        {
            // Fresh contact with the affected tracker itself is positive recovery evidence.
            trackers[0].Status = 2;
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
            await Inspect(automation, default); await monitor.InspectAsync(default);
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration")).ResolvedAt.Should().NotBeNull();
        }
        _seeding.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(RegistrationEndpointALower, true, false)]
    [InlineData("malformed-endpoint", false, false)]
    [InlineData(null, false, false)]
    [InlineData(RegistrationEndpointB, false, true)]
    public async Task UncontactedRegistrationObservationOnlyDiscardsProvedRetiredIdentity(string? recordedEndpoint, bool same, bool different)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = RegistrationEndpointA;
        var maintenance = ClientConfig.Maintenance; maintenance.ErrorRecovery.SustainedFailureMinutes = 2;
        var tracker = new TorrentTracker { Url = "https://tracker.example/announce", Status = 1 };
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration");
        MaintenancePersistence.Write(_db, key, new RegistrationObservation
        {
            EndpointBinding = recordedEndpoint,
            AddedOn = torrent.AddedOn,
            TrackerKey = MaintenanceRecovery.RegistrationTrackerKey(tracker),
            FirstRejected = now.AddMinutes(-4),
            LastRejected = now.AddMinutes(-1)
        });
        var recorded = MaintenancePersistence.ReadRaw(_db, key);
        MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, now).Should().Be(same);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, now, default);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(different ? null : recorded);
        tracker.Status = 4; tracker.Msg = "unregistered torrent";
        var fresh = now.AddSeconds(1);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, fresh, default);
        var state = MaintenanceRecovery.ReadRegistration(_db, torrent)!;
        state.FirstRejected.Should().Be(same ? now.AddMinutes(-4) : fresh);
        MaintenanceRecovery.RegistrationConfirmed(state, maintenance.ErrorRecovery, fresh).Should().Be(same);
        // A genuine healthy tracker is still proof this is no longer a sustained rejection.
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker, new() { Url = "https://alternate.example/announce", Status = 2 }],
            maintenance.Unregistered, fresh.AddSeconds(1), default);
        MaintenancePersistence.ReadRaw(_db, key).Should().BeNull();
    }

    [Theory]
    [InlineData("malformed-endpoint")]
    [InlineData(" ")]
    [InlineData(null)]
    public async Task RegistrationCleanupRequiresPositiveNativeEndpointEvenWhenStoredSpellingMatches(string? endpoint)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = endpoint;
        var maintenance = ClientConfig.Maintenance; maintenance.Unregistered.Enabled = true; maintenance.ErrorRecovery.SustainedFailureMinutes = 2;
        var tracker = new TorrentTracker { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([tracker]);
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration");
        MaintenancePersistence.Write(_db, key, new RegistrationObservation
        {
            EndpointBinding = endpoint,
            AddedOn = torrent.AddedOn,
            TrackerKey = MaintenanceRecovery.RegistrationTrackerKey(tracker),
            FirstRejected = now.AddMinutes(-4),
            LastRejected = now.AddMinutes(-1)
        });
        var recorded = MaintenancePersistence.ReadRaw(_db, key);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, now, default);
        MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, now).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(recorded);
        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().BeEmpty();
    }

    [Theory]
    [InlineData("missing-first")]
    [InlineData("default-first")]
    [InlineData("inverted")]
    [InlineData("future-first")]
    [InlineData("before-incarnation")]
    [InlineData("default-last")]
    public async Task InvalidRegistrationHistoryMustStartARealSustainedSequenceBeforeCleanup(string invalid)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = RegistrationEndpointA;
        var now = DateTimeOffset.UtcNow;
        torrent.AddedOn = now.AddDays(-1).ToUnixTimeSeconds();
        var maintenance = ClientConfig.Maintenance; maintenance.Unregistered.Enabled = true; maintenance.ErrorRecovery.SustainedFailureMinutes = 2;
        var tracker = new TorrentTracker { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([tracker]);
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration");
        var last = invalid == "default-last" ? default : now.AddMinutes(-4);
        var first = invalid switch
        {
            "missing-first" or "default-first" => default,
            "inverted" => now.AddMinutes(-2),
            "future-first" => now.AddMinutes(1),
            "before-incarnation" => now.AddDays(-2),
            _ => now.AddMinutes(-5)
        };
        var json = JObject.FromObject(new RegistrationObservation
        {
            EndpointBinding = torrent.EndpointBinding,
            AddedOn = torrent.AddedOn,
            TrackerKey = MaintenanceRecovery.RegistrationTrackerKey(tracker),
            FirstRejected = first,
            LastRejected = last
        });
        if (invalid == "missing-first") json.Remove(nameof(RegistrationObservation.FirstRejected));
        var raw = json.ToString(Formatting.None);
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {raw})");
        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().BeEmpty("malformed history cannot authorize retirement");
        MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, now).Should().BeFalse();
        MaintenanceRecovery.TryReadRegistrationForVerification(_db, torrent, out var diagnostic).Should().BeTrue();
        diagnostic.LastRejected.Should().Be(last, "recent actual rejection is still relevant to the diagnostic hold");
        var fresh = now.AddMinutes(-3);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, fresh, default);
        var observed = MaintenanceRecovery.ReadRegistration(_db, torrent)!;
        observed.FirstRejected.Should().Be(fresh); observed.LastRejected.Should().Be(fresh);
        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().BeEmpty("one genuine observation is not sustained");
        var later = now.AddMinutes(-1);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, later, default);
        MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, now).Should().BeTrue();
        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.RemoveUnregisteredEntry && a.BlockedReason == null);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [new() { Url = tracker.Url, Status = 2 }], maintenance.Unregistered, later.AddSeconds(1), default);
        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().BeEmpty("healthy contact interrupts sustained rejection");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FutureOrDuplicateRegistrationWatermarkCannotBeOverwrittenByAnOlderObservation(bool invalidFirst)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = RegistrationEndpointA;
        var now = DateTimeOffset.UtcNow;
        var maintenance = ClientConfig.Maintenance; maintenance.Unregistered.Enabled = true; maintenance.ErrorRecovery.SustainedFailureMinutes = 2;
        var tracker = new TorrentTracker { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([tracker]);
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration");
        var future = now.AddMinutes(1);
        MaintenancePersistence.Write(_db, key, new RegistrationObservation
        {
            AddedOn = torrent.AddedOn,
            EndpointBinding = torrent.EndpointBinding,
            TrackerKey = MaintenanceRecovery.RegistrationTrackerKey(tracker),
            FirstRejected = invalidFirst ? default : now.AddMinutes(-3),
            LastRejected = future
        });
        var raw = MaintenancePersistence.ReadRaw(_db, key);
        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().BeEmpty();
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, now, default);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, future, default);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(raw);
        if (invalidFirst)
        {
            var fresh = future.AddSeconds(1);
            await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, fresh, default);
            MaintenanceRecovery.ReadRegistration(_db, torrent)!.FirstRejected.Should().Be(fresh);
            MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, fresh).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("record-check", "cleared")]
    [InlineData("send-check", "restarted")]
    [InlineData("last-target", "different-tracker")]
    [InlineData("last-target", "invalid-first")]
    [InlineData("unchanged", "unchanged")]
    public async Task RegistrationRemovalRechecksDurableSustainedReceiptAfterEveryFreshNativeProof(string stage, string change)
    {
        var torrent = AddTorrent(); ClientConfig.Maintenance.Unregistered.Enabled = true;
        await ObserveSustainedRegistrationRejection(torrent);
        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        var action = plan.Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.RemoveUnregisteredEntry && a.BlockedReason == null).Subject;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration");
        var changed = false;
        var trackerReads = 0;
        bool Admitted() => TorrentStateCommands.PendingCommand(_db, torrent) is { Kind: TorrentStateCommands.Delete, Stage: "dispatching" };
        void ChangeReceipt()
        {
            if (changed) return;
            changed = true;
            var now = DateTimeOffset.UtcNow;
            if (change == "cleared") _db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key = {key}");
            else MaintenancePersistence.Write(_db, key, new RegistrationObservation
            {
                AddedOn = torrent.AddedOn,
                EndpointBinding = torrent.EndpointBinding,
                TrackerKey = change == "different-tracker" ? MaintenanceRecovery.RegistrationTrackerKey(new() { Url = "https://other.example/announce" }) : action.Arguments["registration"],
                FirstRejected = change == "restarted" ? now : change == "invalid-first" ? default : now.AddMinutes(-3),
                LastRejected = now
            });
        }
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (Admitted())
            {
                trackerReads++;
                if (stage == "record-check" && trackerReads == 1 || stage == "send-check" && trackerReads == 4) ChangeReceipt();
            }
            return [new TorrentTracker { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" }];
        });
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (stage == "last-target" && Admitted() && trackerReads >= 4) ChangeReceipt();
            return torrent;
        });
        var result = await Apply(plan);
        var allowed = stage == "unchanged";
        changed.Should().Be(!allowed, $"the injected receipt change must occur after command admission at {stage}, tracker reads={trackerReads}");
        result.Applied.Should().Be(allowed ? 1 : 0, string.Join("; ", result.SkippedReasons.Concat(result.Errors)));
        if (!allowed) result.SkippedReasons.Should().ContainSingle(reason => reason.Contains("registration", StringComparison.OrdinalIgnoreCase));
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Exactly(allowed ? 1 : 0));
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData("missing-last", false, true)]
    [InlineData("default-last", false, true)]
    [InlineData("inverted-recent-first", false, true)]
    [InlineData("missing-last", true, false)]
    [InlineData("old-history", false, false)]
    [InlineData("empty", false, false)]
    public async Task UnknownOrRecentRegistrationTimingCannotFalselyClearTheDiagnosticGroup(string timing, bool differentEndpoint, bool blocked)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.EndpointBinding = RegistrationEndpointA;
        torrent.Ratio = .1; torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        ClientConfig.Maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = false };
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { Enabled = true, MinimumSeedHours = 192 } }];
        var trackers = new List<TorrentTracker>
        {
            new() { Url = "https://tracker.example/announce", Status = 1 },
            new() { Url = "https://alternate.example/announce", Status = 2 }
        };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => trackers);
        var now = DateTimeOffset.UtcNow;
        var old = new OperationalIssue
        {
            Code = "automation.tracker-registration",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "tracker.example",
            FirstObserved = now.UtcDateTime.AddMinutes(-3),
            LastObserved = now.UtcDateTime.AddMinutes(-3),
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 1, TorrentHashes: [torrent.Hash]))
        };
        _db.OperationalIssues.Add(old); await _db.SaveChangesAsync();
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration");
        var state = timing == "empty" ? new RegistrationObservation() : new()
        {
            EndpointBinding = differentEndpoint ? RegistrationEndpointB : RegistrationEndpointA,
            AddedOn = torrent.AddedOn,
            TrackerKey = MaintenanceRecovery.RegistrationTrackerKey(trackers[0]),
            FirstRejected = now.AddMinutes(timing == "old-history" ? -10 : -1),
            LastRejected = timing is "missing-last" or "default-last" ? default : now.AddMinutes(-8)
        };
        var json = JObject.FromObject(state);
        if (timing == "missing-last") json.Remove(nameof(RegistrationObservation.LastRejected));
        var raw = json.ToString(Formatting.None);
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {raw})");
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default); await monitor.InspectAsync(default);
        var row = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration");
        row.ResolvedAt.HasValue.Should().Be(!blocked);
        automation.RegistrationEvidenceBlocksVerification(_db, "one", torrent.Hash, now).Should().Be(blocked);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(raw);
        if (blocked)
        {
            // Positive contact with the affected tracker takes precedence over past diagnostic uncertainty.
            trackers[0].Status = 2;
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
            await Inspect(automation, default); await monitor.InspectAsync(default);
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration")).ResolvedAt.Should().NotBeNull();
        }
        _seeding.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncontactedTrackerDoesNotEraseRecentOrUnknownRegistrationTiming(bool missingLast)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = RegistrationEndpointA;
        var maintenance = ClientConfig.Maintenance; maintenance.Unregistered.Enabled = true;
        var tracker = new TorrentTracker { Url = "https://tracker.example/announce", Status = 1 };
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration");
        MaintenancePersistence.Write(_db, key, new RegistrationObservation
        {
            AddedOn = torrent.AddedOn,
            EndpointBinding = torrent.EndpointBinding,
            TrackerKey = MaintenanceRecovery.RegistrationTrackerKey(tracker),
            FirstRejected = now.AddMinutes(-1),
            LastRejected = missingLast ? default : now.AddMinutes(-8)
        });
        var raw = MaintenancePersistence.ReadRaw(_db, key);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, now, default);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(raw);
        tracker.Status = 2;
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [tracker], maintenance.Unregistered, now.AddTicks(1), default);
        MaintenancePersistence.ReadRaw(_db, key).Should().BeNull("actual healthy contact remains evidence for recovery");
    }

    private static IOperationalIssueReporter RaceResolutionReporter(OperationalIssueReporter actual, string code, bool newerFailure)
    {
        var wrapper = new Mock<IOperationalIssueReporter>();
        var injected = 0;
        async Task BeforeResolution(OperationalIssueReport report, CancellationToken ct)
        {
            if (newerFailure && report.Code == code && Interlocked.Exchange(ref injected, 1) == 0)
                await actual.ReportAsync(report with { Title = "Newer failure during verification" }, ct);
        }
        wrapper.SetupGet(r => r.Pending).Returns(() => actual.Pending);
        wrapper.Setup(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Returns((OperationalIssueReport report, CancellationToken ct) => actual.ReportAsync(report, ct));
        wrapper.Setup(r => r.ResolveAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Returns(async (OperationalIssueReport report, CancellationToken ct) =>
            {
                await BeforeResolution(report, ct);
                await actual.ResolveAsync(report, ct);
            });
        wrapper.Setup(r => r.ResolveVerifiedAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (OperationalIssueReport report, DateTime started, string resolution, CancellationToken ct) =>
            {
                await BeforeResolution(report, ct);
                await actual.ResolveVerifiedAsync(report, started, resolution, ct);
            });
        return wrapper.Object;
    }

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("newer", false)]
    [InlineData("stale-tracker", false)]
    [InlineData("lost-client", false)]
    public async Task HnrDeferralRecoveryUsesCurrentDispositionWithoutClosingNewerFailure(string observation, bool resolves)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.Ratio = 0;
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = new() { Enabled = true, MinimumSeedHours = 48 } }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        const string code = "torrent.removal.SeedingLimit";
        var old = new OperationalIssueReport(code, "automation", "Older HnR hold", "", "",
            ArrInstance: "Arr", ClientInstance: "one", SubjectType: "torrent", SubjectId: torrent.Hash,
            Evidence: new(Removal: new(torrent.Name, torrent.Category, "SeedingLimit", null,
                [new("hnr.unknown.deadline-unachievable", "Tracker credit unverified", "Keep protected")])));
        using var actual = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await actual.ReportAsync(old);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), RaceResolutionReporter(actual, code, observation == "newer"),
            _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        automation.GetStatus().Protection.Should().Contain(p => p.ClientInstanceId == "one" && p.TorrentHash == torrent.Hash);
        if (observation == "stale-tracker")
        {
            var cache = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, List<TorrentTracker> Trackers, bool? IsPrivate, long AddedOn)>>(automation, "_trackerInspections");
            var key = "one|" + torrent.Hash;
            var current = cache[key];
            cache[key] = (DateTimeOffset.UtcNow.AddMinutes(-2), current.Trackers, current.IsPrivate, current.AddedOn);
        }
        if (observation == "lost-client") _registry.Setup(r => r.GetClient("one")).Returns((ITorrentClient?)null);
        await monitor.InspectAsync(default);
        var row = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        row.ResolvedAt.HasValue.Should().Be(resolves);
        if (observation == "newer") row.Occurrences.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldClientUnavailablePreviewRequiresSuccessfulFreshInventory(bool fails)
    {
        _db.OperationalIssues.Add(new()
        {
            Code = "maintenance.preview.client-unavailable",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = "preview",
            SubjectId = "OrphanScan",
            LastObserved = DateTime.UtcNow.AddMinutes(-1)
        });
        await _db.SaveChangesAsync();
        if (fails) _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Client unavailable"));
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        var reporter = new Mock<IOperationalIssueReporter>();
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.Code == "maintenance.preview.client-unavailable"),
            It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), fails ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(MaintenanceOperation.CategoryReconcile)]
    [InlineData(MaintenanceOperation.AutomaticManagement)]
    public async Task OrganizationCannotBypassOutstandingTrackerObligations(MaintenanceOperation operation)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.Ratio = 0; torrent.AutoManaged = false;
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = new() { MinimumSeedHours = 48 } }];
        ClientConfig.Maintenance.Operations[operation.ToString()] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.CategoryMappings = [new() { ClientPath = "/downloads", Category = "seed" }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var plan = await Preview(operation);
        plan.Actions.Should().NotBeEmpty();
        (await Apply(plan)).Applied.Should().Be(0);
        _client.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("tag", true, true)]
    [InlineData("tagless", true, true)]
    [InlineData("ownership", true, true)]
    [InlineData("old-incarnation", false, true)]
    [InlineData("old-incarnation", false, false)]
    public async Task ManagedStoragePause_KeepsHnrDeadlineRiskInManageUntilActivityResumes(string marker, bool managed, bool autoResume)
    {
        ClientConfig.AutoResume = autoResume;
        _config.Settings.Tagless = marker == "tagless" || marker == "old-incarnation";
        var torrent = AddTorrent();
        torrent.IsPrivate = true;
        torrent.Ratio = 0;
        torrent.RatioLimit = torrent.SeedingTimeLimit = -1;
        torrent.InactiveSeedingTimeLimit = -1;
        torrent.State = "stoppedDL";
        torrent.Progress = 0.5;
        torrent.AmountLeft = 2;
        torrent.Tags = marker == "tag" ? TorrentTags.FreeSpacePaused : "";
        if (_config.Settings.Tagless)
        {
            _db.TorrentLibrary.Add(new()
            {
                Hash = torrent.Hash,
                QbitInstance = "one",
                FreeSpacePaused = true,
                TorrentAddedOn = marker == "old-incarnation" ? 2 : torrent.AddedOn
            });
            await _db.SaveChangesAsync();
        }
        if (marker == "ownership") MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(torrent),
            new PauseOwnership { Owned = true, AddedOn = torrent.AddedOn, PauseObserved = true });
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = new() { MinimumSeedHours = 48, FulfillmentHours = 1 } }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var status = automation.GetStatus();
        var storagePause = status.Protection.Should().ContainSingle().Which;
        storagePause.StoragePauseRisk.Should().Be(managed);
        if (!managed) storagePause.Reason.Should().Contain(autoResume
            ? "Automatic resumption requires fresh safety checks" : "Automatic resumption is disabled");
        storagePause.DeadlineMissed.Should().BeTrue();
        status.ProtectionIssues.Should().HaveCount(managed ? 0 : 1);
        torrent.State = "downloading";
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        await Inspect(automation, default);
        automation.GetStatus().Protection.Should().ContainSingle().Which.StoragePauseRisk.Should().BeFalse();
        automation.GetStatus().ProtectionIssues.Should().ContainSingle();
    }

    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(TestPaths.TempPath, "maintenance-test-" + Guid.NewGuid().ToString("N"));
    private readonly TorrentarrConfig _config = new();
    private readonly string? _previousDataDirectory;
    private readonly Mock<ITorrentClientRegistry> _registry = new();
    private readonly Mock<ITorrentClient> _client = new();
    private readonly List<TorrentInfo> _torrents = [];
    private readonly Dictionary<string, List<TorrentFileRecord>> _files = new();
    private readonly TorrentInventoryService _inventory;
    private readonly SafeDeletionService _deletion;
    private readonly SeedingService _seeding;
    private readonly ServiceProvider _services;
    private readonly TorrentarrDbContext _db;
    private readonly MaintenanceCoordinator _maintenance;
    private TorrentClientInstanceConfig ClientConfig => _config.TorrentClients["one"];

    [Fact]
    public async Task ConflictingSpecialCategory_HoldsRemovalAndMaintenanceEvenWithPermissivePolicy()
    {
        var torrent = AddTorrent();
        _config.Settings.FailedCategory = torrent.Category;
        _config.Settings.RecheckCategory = torrent.Category;
        ClientConfig.Maintenance.Scope = "all";
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        MaintenanceCoordinator.IsCategoryAndTagInScope(torrent, ClientConfig, _config).Should().BeFalse();
        (await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, torrent, default)).Should().BeFalse();
        (await _seeding.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit)).Blockers.Should()
            .Contain(b => b.Code == "config.special-category-conflict");
        var result = await _deletion.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.SeedingLimit);
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("config.special-category-conflict");
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PendingImportRescue_BlocksNativeRemovalEvenAfterThePolicyIsDisabled()
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        MaintenancePersistence.Write(_db, ImportRescueReceipt.Key(torrent), new ImportRescueReceipt
        {
            Stage = "pending",
            AddedOn = torrent.AddedOn,
            SubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Server = new string('A', 64),
            OwnerCategory = "MOVIES",
            MovieId = 10,
            Path = "/downloads/movie.mkv",
            ContentPath = torrent.ContentPath,
            SavePath = torrent.SavePath
        });
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("import.rescue");
        result.Deferred.Should().BeTrue("the pre-dispatch import guard is not an execution failure");
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("rejected", true)]
    [InlineData("partial", true)]
    [InlineData("unsubmitted", true)]
    [InlineData("checked", false)]
    [InlineData("pending", false)]
    [InlineData("unknown", false)]
    [InlineData("importing", false)]
    [InlineData("command-queued", false)]
    [InlineData("command-running", false)]
    [InlineData("command-completed", true)]
    [InlineData("command-unrelated", true)]
    [InlineData("command-unavailable", false)]
    [InlineData("shared", true)]
    [InlineData("ownership-unknown", false)]
    [InlineData("unavailable", false)]
    [InlineData("limit", false)]
    [InlineData("hnr", false)]
    [InlineData("readded", false)]
    [InlineData("changed-at-removal", false)]
    [InlineData("late-import", false)]
    [InlineData("secondary-same-route", false)]
    [InlineData("secondary-clear", true)]
    [InlineData("secondary-same-endpoint", true)]
    [InlineData("secondary-late-import", false)]
    public async Task CompletionCleanup_RespectsIntegrationPolicyAndFreshImportEvidence(string scenario, bool removed)
    {
        var torrent = AddTorrent();
        if (scenario != "checked") torrent.Category = "movies/4k";
        torrent.CompletionOn = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        var lateImport = scenario is "late-import" or "secondary-late-import";
        var payloadPath = Path.Combine(_root, "movie.mkv");
        ClientConfig.Maintenance.RecycleBin.Enabled = lateImport;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false };
        if (scenario == "shared")
        {
            _config.TorrentClients["two"] = new()
            {
                Host = "second-fixture",
                Maintenance = new() { PathMappings = [new() { ClientPath = "/mirror", LocalPath = _root }] }
            };
            var otherClient = new Mock<ITorrentClient>();
            otherClient.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("two", "fake"));
            otherClient.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            otherClient.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Hash = "shared", AddedOn = 1, Category = "outside", SavePath = "/mirror", ContentPath = "/mirror/movie.mkv", ReportedDownloadPath = "", Size = 4, Progress = 1 }]);
            otherClient.Setup(c => c.GetTorrentFilesAsync("shared", It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Name = "movie.mkv", Size = 4 }]);
            _registry.Setup(r => r.GetClient("two")).Returns(otherClient.Object);
        }
        if (scenario == "ownership-unknown") ClientConfig.Maintenance.PathMappings.Clear();
        if (scenario == "limit") torrent.Ratio = .5;
        if (scenario == "hnr")
        {
            torrent.IsPrivate = true;
            ClientConfig.CategorySeeding.Protection.Enabled = true;
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = "https://unmapped.example/announce", Status = 2 }]);
        }

        using var listener = LoopbackHttpListener.Start(out _);
        _config.ArrInstances["Radarr-Movies"] = new()
        {
            URI = listener.Prefixes.Single(),
            Type = "radarr",
            Category = "movies",
            MatchSubcategories = true
        };
        if (scenario == "checked")
            _config.ArrInstances["Radarr-Movies"].Torrent.RequireImportConfirmationBeforeRemoval = true;
        var other = AddTorrent("tv", "episode.mkv");
        other.Category = "tv";
        other.CompletionOn = torrent.CompletionOn;
        _config.ArrInstances["Sonarr-TV"] = new()
        {
            Category = "tv",
            Type = "sonarr",
            Torrent = new() { RequireImportConfirmationBeforeRemoval = true }
        };
        using var secondaryListener = scenario.StartsWith("secondary-", StringComparison.Ordinal) && scenario != "secondary-same-endpoint"
            ? LoopbackHttpListener.Start(out _) : null;
        if (secondaryListener != null || scenario == "secondary-same-endpoint")
            _config.ArrInstances["Radarr-Secondary"] = new()
            {
                URI = (secondaryListener ?? listener).Prefixes.Single(),
                APIKey = "fixture-secondary",
                Type = "radarr",
                Category = "secondary",
                Managed = false,
                SearchOnly = true
            };
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? category, string? _, CancellationToken _) =>
                JsonConvert.DeserializeObject<List<TorrentInfo>>(JsonConvert.SerializeObject(
                    _torrents.Where(item => category == null || item.Category == category)))!);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var current = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
            if (scenario == "changed-at-removal") current.AddedOn++;
            return current;
        });

        if (scenario is "rejected" or "partial" or "pending")
        {
            var file = new ImportPlanFile { State = "blocked" };
            var receipt = new ImportPlanReceipt
            {
                Hash = torrent.Hash,
                Client = "one",
                Instance = "Radarr-Movies",
                Server = new string('A', 64),
                Type = "radarr",
                AddedOn = torrent.AddedOn,
                ContentPath = torrent.ContentPath,
                SavePath = torrent.SavePath,
                Files = [file]
            };
            if (scenario is "partial" or "pending")
            {
                receipt.State = scenario;
                receipt.Files.Add(new()
                {
                    State = scenario == "partial" ? "confirmed" : "pending",
                    Source = torrent.ContentPath,
                    MediaIds = [1],
                    SubmittedAt = torrent.CompletionOn
                });
            }
            MaintenancePersistence.Write(_db, ImportPlanReceipt.Key(torrent), receipt);
        }
        if (scenario == "unknown")
            _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({ImportPlanReceipt.Key(torrent)}, {"bad evidence"})");

        using var stop = new CancellationTokenSource();
        var lateImportObserved = false;
        var server = ServeQueueAsync(listener);
        var secondaryServer = secondaryListener == null ? Task.CompletedTask : ServeQueueAsync(secondaryListener, secondary: true);
        try
        {
            var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object, safeDeletion: _deletion);
            (await seeding.RemoveCompletedTorrentsAsync("movies")).TorrentsRemoved.Should().Be(removed ? 1 : 0);
            (await seeding.RemoveCompletedTorrentsAsync("tv")).TorrentsRemoved.Should().Be(0);
            _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { torrent.Hash })),
                scenario != "shared", It.IsAny<CancellationToken>()), removed ? Times.Once() : Times.Never());
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
                removed ? Times.Once() : Times.Never());
            if (lateImport)
            {
                lateImportObserved.Should().BeTrue();
                File.ReadAllText(payloadPath).Should().Be("data");
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(server, secondaryServer);
        }

        async Task ServeQueueAsync(System.Net.HttpListener source, bool secondary = false)
        {
            while (!stop.IsCancellationRequested)
            {
                System.Net.HttpListenerContext context;
                try { context = await source.GetContextAsync().WaitAsync(stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                if (scenario == "readded") torrent.AddedOn++;
                var commandRequest = context.Request.Url!.AbsolutePath.EndsWith("/command", StringComparison.Ordinal);
                var emptyQueue = scenario == "unsubmitted" || scenario.StartsWith("command-", StringComparison.Ordinal) || lateImport;
                var lateCommand = lateImport && secondary == (scenario == "secondary-late-import") && !File.Exists(payloadPath);
                if (lateCommand && commandRequest) lateImportObserved = true;
                string body;
                if (secondary)
                {
                    var active = scenario == "secondary-same-route";
                    body = commandRequest ? lateCommand ? Command("started", torrent.Hash) : "[]"
                        : context.Request.Url.AbsolutePath.EndsWith("/downloadclient", StringComparison.Ordinal)
                            ? JsonConvert.SerializeObject(new[] { new { id = 19, name = "Fixture client", implementation = "QBittorrent", fields = new[]
                            {
                                new { name = "host", value = (object)ClientConfig.Host },
                                new { name = "port", value = (object)ClientConfig.Port },
                                new { name = "useSsl", value = (object)false }
                            } } })
                            : JsonConvert.SerializeObject(new
                            {
                                page = 1,
                                pageSize = 100,
                                totalRecords = active ? 1 : 0,
                                records = active ? new[] { new { id = 2, downloadId = torrent.Hash, trackedDownloadState = "importing", downloadClient = "Fixture client" } } : []
                            });
                }
                else body = commandRequest ? scenario switch
                {
                    "command-unavailable" => "{}",
                    "command-queued" or "command-running" or "command-completed" or "command-unrelated" => Command(
                        scenario == "command-unrelated" ? "queued" : scenario["command-".Length..],
                        scenario == "command-unrelated" ? "another-download" : torrent.Hash.ToUpperInvariant()),
                    _ => lateCommand ? Command("started", torrent.Hash) : "[]"
                } : scenario == "unavailable" ? "{}" : JsonConvert.SerializeObject(new
                {
                    page = 1,
                    pageSize = 100,
                    totalRecords = emptyQueue ? 0 : 1,
                    records = emptyQueue ? [] : new[] { new { id = 1, downloadId = torrent.Hash, trackedDownloadState = scenario == "importing" ? "importing" : "importBlocked" } }
                });
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(body));
                context.Response.Close();
            }
        }

        static string Command(string status, string hash) => JsonConvert.SerializeObject(new[]
        {
            new { id = 1, name = "ManualImport", status, body = new { files = new[] { new { downloadId = hash } } } }
        });
    }

    [Fact]
    public async Task ParkedTorrentRemainsProtectedAfterItsCategoryAndPolicyChange()
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        torrent.Category = "parked";
        var receipt = new FailedTorrentReceipt(torrent.AddedOn, "server", "client", "SOURCE", "source", "parked",
            torrent.SavePath, torrent.ContentPath, "done", [7], false, false, []);
        MaintenancePersistence.Write(_db, FailedTorrentReceipt.Key(torrent), receipt);
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("torrent.failed-category");
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(1L, false)]
    [InlineData(0L, true)]
    public async Task ObservedCompletedRemovalRequiresCurrentZeroRemainingBytes(long? freshRemaining, bool removed)
    {
        var expected = AddTorrent();
        expected.State = "uploading";
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        ClientConfig.Maintenance.RecycleBin.Enabled = false;

        var json = Newtonsoft.Json.Linq.JObject.FromObject(expected);
        if (freshRemaining.HasValue) json["amount_left"] = freshRemaining.Value;
        else json.Remove("amount_left");
        var current = json.ToObject<TorrentInfo>()!;
        _torrents[0] = current;

        var result = await _deletion.RemoveObservedTorrentAsync(expected, TorrentRemovalIntent.SeedingLimit);

        result.Success.Should().Be(removed);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            removed ? Times.Once() : Times.Never());
        if (!removed) File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData("current", true)]
    [InlineData("readded", false)]
    [InlineData("unknown-remaining", false)]
    public async Task PostImportAutoDeleteRetainsObservedEndpointAndCompletionAtActualRemovalBoundary(string observation, bool removed)
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        torrent.EndpointBinding = "observed-endpoint";
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var source = Path.Combine(_root, "movie.mkv");
        var observed = torrent;
        if (observation == "unknown-remaining")
        {
            var json = Newtonsoft.Json.Linq.JObject.FromObject(torrent);
            json.Remove("amount_left");
            observed = json.ToObject<TorrentInfo>()!;
            observed.EndpointBinding = torrent.EndpointBinding;
        }
        var media = new Mock<IMediaValidationService>();
        media.Setup(m => m.ValidateFileAsync(source, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (observation == "readded") torrent.AddedOn++;
            return new MediaValidationResult { IsValid = false };
        });
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, _db, _config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new DatabaseRestartCoordinator(),
            mediaValidation: media.Object, safeDeletion: _deletion);

        await processor.RunPostImportAutoDeleteCleanupAsync(observed,
            new ArrInstanceConfig { Category = "movies", Torrent = { AutoDelete = true } }, source, default);

        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            removed ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(1L, false, true)]
    [InlineData(2L, true, true)]
    [InlineData(2L, false, false)]
    public async Task CompletionCleanupRequiresImportEvidenceForThisAddition(long? recordedAddedOn, bool remove, bool freshAmountKnown)
    {
        var torrent = AddTorrent();
        torrent.AddedOn = 2;
        torrent.State = "uploading";
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        torrent.EndpointBinding = new string('A', 64);
        var library = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = torrent.Hash, QbitInstance = "one", Imported = true };
        TorrentLibraryIdentity.Bind(library, torrent, _config);
        library.TorrentAddedOn = recordedAddedOn;
        _db.TorrentLibrary.Add(library);
        await _db.SaveChangesAsync();
        if (!freshAmountKnown)
        {
            var json = Newtonsoft.Json.Linq.JObject.FromObject(torrent);
            json.Remove("amount_left");
            var current = json.ToObject<TorrentInfo>()!;
            current.EndpointBinding = torrent.EndpointBinding;
            current.ClientInstanceId = torrent.ClientInstanceId;
            _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string? category, string? _, CancellationToken _) => category == null
                    ? new List<TorrentInfo> { current } : new List<TorrentInfo> { torrent });
        }

        var result = await _seeding.RemoveCompletedTorrentsAsync("movies");

        result.Errors.Should().BeEmpty();
        result.TorrentsRemoved.Should().Be(remove ? 1 : 0);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
            remove ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(0, false, null, false)]
    [InlineData(60, false, null, false)]
    [InlineData(120, false, null, true)]
    [InlineData(120, true, true, false)]
    [InlineData(120, true, null, false)]
    [InlineData(120, true, false, true)]
    public async Task NativeSlowCleanupChecksLatestEtaAndAlternateSpeed(
        int renewedEta, bool respectAlternate, bool? alternate, bool remove)
    {
        _config.ArrInstances["Radarr"] = new() { Category = "movies", Torrent = new() { MaximumETA = 60, DoNotRemoveSlow = false } };
        ClientConfig.Trackers = [new() { Uri = "tracker.example", MaxETA = 3600 }]; // Verified no matching tracker retains the Arr policy.
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.LastActivity = 2;
        torrent.Eta = 120;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        int reads = 0;
        var snapshot = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        snapshot.ClientInstanceId = torrent.ClientInstanceId;
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++reads >= 2) torrent.Eta = renewedEta;
                return _torrents;
            });

        _client.Setup(c => c.GetAlternateSpeedLimitsStateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(alternate);
        var result = await _deletion.RemoveSlowTorrentAsync(snapshot, 60, respectAlternateSpeedLimits: respectAlternate);

        _client.Verify(c => c.GetAlternateSpeedLimitsStateAsync(It.IsAny<CancellationToken>()),
            respectAlternate ? Times.Exactly(remove ? 2 : 1) : Times.Never());

        result.Success.Should().Be(remove, result.Error);
        if (!remove) result.Error.Should().Contain("no longer confirms slow-download removal");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()),
            remove ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowRemovalRechecksEvidenceImmediatelyBeforeDeleteOrPause(bool recycle)
    {
        _config.ArrInstances["Radarr"] = new() { Category = "movies", Torrent = new() { MaximumETA = 60, DoNotRemoveSlow = false } };
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.LastActivity = 2;
        torrent.Eta = 120;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var snapshot = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        snapshot.ClientInstanceId = torrent.ClientInstanceId;
        var reads = 0;
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++reads >= 5 && recycle) torrent.Eta = 60;
                return _torrents;
            });
        _client.Setup(c => c.GetAlternateSpeedLimitsStateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => !recycle && reads >= 3);

        var result = await _deletion.RemoveSlowTorrentAsync(snapshot, 60, respectAlternateSpeedLimits: !recycle);

        result.Deferred.Should().BeTrue(result.Error);
        result.Error.Should().Contain("no longer confirms slow-download removal");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        File.Exists(Path.Combine(_root, torrent.Name)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    public async Task SlowRemovalUsesFreshTrackerPolicyAtDispatch(bool recycle, bool overrideInitially, bool changeAfterFinal)
    {
        _config.ArrInstances["Radarr"] = new() { Category = "movies", Torrent = new() { MaximumETA = 60, DoNotRemoveSlow = false } };
        ClientConfig.Trackers = [new() { Uri = "tracker.example", MaxETA = 3600 }];
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.LastActivity = 2;
        torrent.Eta = 600;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var trackerChanged = overrideInitially;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => trackerChanged ? [new() { Url = "https://tracker.example/announce", Status = 2 }] : []);
        var speedReads = 0;
        _client.Setup(c => c.GetAlternateSpeedLimitsStateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (!recycle && ++speedReads >= (changeAfterFinal ? 2 : 1)) trackerChanged = true;
            return false;
        });
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            trackerChanged = true;
            torrent.State = "stoppedDL";
            return true;
        });
        _client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            torrent.State = "downloading";
            return true;
        });
        var snapshot = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        snapshot.ClientInstanceId = torrent.ClientInstanceId;
        var result = await _deletion.RemoveSlowTorrentAsync(snapshot, 60, respectAlternateSpeedLimits: !recycle);

        result.Success.Should().BeFalse(result.Error);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        File.Exists(Path.Combine(_root, torrent.Name)).Should().BeTrue();
        if (recycle) _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowRemovalRequiresTrackerEvidenceBeforeDispatch(bool recycle)
    {
        _config.ArrInstances["Radarr"] = new() { Category = "movies", Torrent = new() { MaximumETA = 60, DoNotRemoveSlow = false } };
        ClientConfig.Trackers = [new() { Uri = "tracker.example", MaxETA = 3600 }];
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.LastActivity = 2;
        torrent.Eta = 600;
        var reads = 0;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++reads >= 2 ? throw new HttpRequestException("synthetic tracker failure") : []);
        var result = await _deletion.RemoveSlowTorrentAsync(torrent, 60);

        result.Success.Should().BeFalse(result.Error);
        result.RemovalDecision!.Blockers.Should().Contain(b => b.Code == "removal.inspection-failed");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        File.Exists(Path.Combine(_root, torrent.Name)).Should().BeTrue();
    }

    [Fact]
    public async Task TrackerLookupInterruptionDoesNotAuthorizeSlowRemovalUsingArrFallback()
    {
        _config.Settings.Tagless = true;
        _config.ArrInstances["Radarr"] = new() { Category = "movies", Torrent = new() { MaximumETA = 60, DoNotRemoveSlow = false, StalledDelay = -1 } };
        ClientConfig.Trackers = [new() { Uri = "tracker.example", MaxETA = 3600 }];
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.Eta = 600;
        torrent.Availability = 1;
        var reads = 0;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++reads == 1 ? throw new HttpRequestException("synthetic tracker failure")
                : [new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.GetTrackerConfigAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>()))
            .Returns((TorrentInfo target, CancellationToken ct) => _seeding.GetTrackerConfigAsync(target, ct));
        seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, _db, _config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new DatabaseRestartCoordinator(),
            seedingService: seeding.Object, safeDeletion: _deletion);

        await Assert.ThrowsAsync<HttpRequestException>(() => processor.ProcessTorrentAsync(torrent.Hash));
        await processor.ProcessTorrentAsync(torrent.Hash);

        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        File.Exists(Path.Combine(_root, torrent.Name)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task FinalRemovalChecksCurrentPayloadAgainstSavedImport(bool recordOnly, bool payloadChanged, bool arrUnavailable)
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        torrent.EndpointBinding = new string('A', 64);
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        var local = Path.Combine(_root, torrent.Name);
        var fingerprint = JsonConvert.SerializeObject(new object[] { torrent.ContentPath, 4L, File.GetLastWriteTimeUtc(local).Ticks });
        var stamp = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fingerprint)));
        _files[torrent.Hash][0].Progress = 1;
        _files[torrent.Hash][0].Priority = 1;
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        await using var server = new IdleArrFixture(arrUnavailable);
        var arr = new ArrInstanceConfig { Category = "movies", Type = "radarr", URI = server.Url };
        _config.ArrInstances["radarr-fixture"] = arr;
        var receipt = new ImportPlanReceipt
        {
            Hash = torrent.Hash,
            Client = torrent.ClientInstanceId,
            ClientEndpointBinding = torrent.EndpointBinding,
            Instance = "radarr-fixture",
            Type = "radarr",
            Server = ArrActivityTracking.ServerKey(arr),
            AddedOn = torrent.AddedOn,
            ContentPath = torrent.ContentPath,
            SavePath = torrent.SavePath,
            State = "confirmed",
            NativePathKeys = true,
            Files = [new()
            {
                State = "confirmed", OwnedPath = torrent.ContentPath, NativeOwnedPath = torrent.ContentPath, Path = torrent.ContentPath,
                Source = "owned", PayloadStamp = stamp, MediaIds = [1], SubmittedAt = 1
            }]
        };
        MaintenancePersistence.Write(_db, ImportPlanReceipt.Key(torrent), receipt);
        var library = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = torrent.Hash, QbitInstance = "one", Imported = true };
        TorrentLibraryIdentity.Bind(library, torrent, _config);
        _db.TorrentLibrary.Add(library);
        await _db.SaveChangesAsync();
        if (payloadChanged)
        {
            await File.WriteAllTextAsync(local, "edit");
            File.SetLastWriteTimeUtc(local, File.GetLastWriteTimeUtc(local).AddMinutes(1));
        }

        if (recordOnly)
        {
            var result = await _seeding.RemoveCompletedTorrentsAsync("movies");
            result.Errors.Should().BeEmpty();
            result.TorrentsRemoved.Should().Be(payloadChanged || arrUnavailable ? 0 : 1);
            result.TorrentsProtected.Should().Be(payloadChanged || arrUnavailable ? 1 : 0);
        }
        else
        {
            var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, removeContent: true);
            result.Success.Should().Be(!payloadChanged && !arrUnavailable, result.Error);
            if (payloadChanged || arrUnavailable) result.Error.Should().Contain("Fresh payload evidence");
        }
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), !recordOnly, It.IsAny<CancellationToken>()),
            payloadChanged || arrUnavailable ? Times.Never() : Times.Once());
        File.Exists(local).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("parking")]
    [InlineData("rescue")]
    public async Task CompletionCleanupHonorsDurableRetention(string? claim)
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        torrent.EndpointBinding = new string('A', 64);
        var library = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = torrent.Hash, QbitInstance = "one", Imported = true };
        TorrentLibraryIdentity.Bind(library, torrent, _config);
        _db.TorrentLibrary.Add(library);
        await _db.SaveChangesAsync();

        if (claim == "parking")
        {
            MaintenancePersistence.Write(_db, FailedTorrentReceipt.Key(torrent),
                new FailedTorrentReceipt(torrent.AddedOn, "server", "client", "MOVIES", "movies", "parked",
                    torrent.SavePath, torrent.ContentPath, "moving", [7], false, false, []));
        }
        if (claim == "rescue")
        {
            MaintenancePersistence.Write(_db, ImportRescueReceipt.Key(torrent), new ImportRescueReceipt
            {
                Stage = "pending",
                AddedOn = torrent.AddedOn,
                SubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Server = new string('A', 64),
                OwnerCategory = "MOVIES",
                MovieId = 10,
                Path = torrent.ContentPath,
                ContentPath = torrent.ContentPath,
                SavePath = torrent.SavePath
            });
        }

        var result = await _seeding.RemoveCompletedTorrentsAsync("movies");

        result.Errors.Should().BeEmpty();
        result.TorrentsRemoved.Should().Be(claim == null ? 1 : 0);
        result.TorrentsProtected.Should().Be(claim == null ? 0 : 1);
    }

    [Fact]
    public async Task BoundedHardlinkPreviewDoesNotClearAnotherTorrentsFailure()
    {
        var a = AddTorrent("aaa", "aaa.mkv"); a.EndpointBinding = RegistrationEndpointA;
        var b = AddTorrent("bbb", "bbb.mkv"); b.EndpointBinding = RegistrationEndpointA;
        ClientConfig.Maintenance.Hardlinks = new() { Enabled = true, MaxInspectedTorrentsPerRun = 1 };
        var failed = new HashSet<string> { "aaa.mkv" };
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => failed.Contains(Path.GetFileName(path)) ? (int?)null : 2);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var request = new MaintenancePreviewRequest { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] };
        async Task<MaintenancePlan> Next()
        {
            var plan = await maintenance.PreviewAsync(request);
            await maintenance.ApplyOnceAsync(plan.PlanId);
            return plan;
        }
        async Task<string[]> Active() => (await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == "maintenance.preview.hardlink-inspection-failed"
            && i.ResolvedAt == null).ToListAsync()).SelectMany(i => i.Evidence?.TorrentHashes ?? i.Evidence?.Files?.Select(f => f.TorrentHash!).ToArray() ?? []).ToArray();
        var first = await Next();
        (await Active()).Should().BeEquivalentTo(["aaa"]);
        await Next();
        (await Active()).Should().BeEquivalentTo(["aaa"], "the cursor inspected only the healthy sibling");
        first.OperationResults.Single().Examined.Should().Be(0);
        failed.Add("bbb.mkv"); await Next(); await Next();
        (await Active()).Should().BeEquivalentTo(["aaa", "bbb"]);
        failed.Remove("aaa.mkv"); await Next();
        (await Active()).Should().BeEquivalentTo(["bbb"]);
        failed.Remove("bbb.mkv"); await Next();
        (await Active()).Should().BeEmpty();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("sampled")]
    [InlineData("malformed")]
    public async Task BoundedHardlinkPreviewRecoversOnlyKnownLegacyTargets(string format)
    {
        var a = AddTorrent("aaa", "aaa.mkv"); a.EndpointBinding = RegistrationEndpointA;
        var b = AddTorrent("bbb", "bbb.mkv"); b.EndpointBinding = RegistrationEndpointA;
        ClientConfig.Maintenance.Hardlinks = new() { Enabled = true, MaxInspectedTorrentsPerRun = 1 };
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(2);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        const string code = "maintenance.preview.hardlink-inspection-failed";
        await reporter.ReportAsync(new(code, "automation", "Older preview", "", "", ClientInstance: "one", SubjectType: "preview",
            SubjectId: "HardlinkAudit", Evidence: new(AffectedTorrents: format == "sampled" ? 6 : 2,
                Files: [new("aaa", null, null, null), new("bbb", null, null, null)])));
        if (format == "malformed") await _db.Database.ExecuteSqlRawAsync("UPDATE torrentarr_operational_issues SET EvidenceJson='null'");
        var initial = (await _db.OperationalIssues.AsNoTracking().SingleAsync()).EvidenceJson;
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var request = new MaintenancePreviewRequest { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] };
        var first = await maintenance.PreviewAsync(request); await maintenance.ApplyOnceAsync(first.PlanId);
        var interim = await _db.OperationalIssues.AsNoTracking().SingleAsync();
        interim.ResolvedAt.Should().BeNull();
        if (format == "complete")
        {
            interim.Evidence!.TorrentHashes.Should().BeEquivalentTo(["bbb"]);
            interim.Evidence.Files!.Select(f => f.TorrentHash).Should().BeEquivalentTo(["bbb"]);
        }
        else interim.EvidenceJson.Should().Be(initial);
        var second = await maintenance.PreviewAsync(request); await maintenance.ApplyOnceAsync(second.PlanId);
        var final = await _db.OperationalIssues.AsNoTracking().SingleAsync();
        final.ResolvedAt.HasValue.Should().Be(format == "complete");
        if (format != "complete") final.EvidenceJson.Should().Be(initial);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedHardlinkLegacyCasPreservesCurrentFailureAndIndependentPreviewEvidence(bool narrowing)
    {
        var a = AddTorrent("aaa", "aaa.mkv"); a.EndpointBinding = RegistrationEndpointA;
        var b = AddTorrent("bbb", "bbb.mkv"); b.EndpointBinding = RegistrationEndpointA;
        var c = AddTorrent("ccc", "ccc.mkv"); c.EndpointBinding = RegistrationEndpointA;
        ClientConfig.Maintenance.Hardlinks = new() { Enabled = true, MaxInspectedTorrentsPerRun = 3 };
        var failed = new HashSet<string> { "bbb.mkv" };
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => failed.Contains(Path.GetFileName(path)) ? (int?)null : 2);
        var recycle = ClientConfig.Maintenance.RecycleBin;
        recycle.RetentionEnabled = true; recycle.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var missing = Path.Combine(root, "missing");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", missing), "one", "source", missing, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = root };
        ledger.Write(entry);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        const string code = HardlinkPreviewIssues.IssueCode;
        var legacyHashes = narrowing ? new[] { "aaa", "zzz" } : new[] { "aaa" };
        await reporter.ReportAsync(new(code, "automation", "Older preview", "", "", ClientInstance: "one", SubjectType: "preview",
            SubjectId: "HardlinkAudit", Evidence: new(AffectedTorrents: legacyHashes.Length, TorrentHashes: legacyHashes)));
        var legacy = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        string Target(TorrentInfo torrent) => $"{torrent.Hash.ToUpperInvariant()}|{torrent.EndpointBinding!.ToUpperInvariant()}|{torrent.AddedOn}";
        var targetA = Target(a); var targetB = Target(b); var targetC = Target(c);
        await reporter.ReportAsync(new(code, "automation", "Older exact sibling failure", "", "", ClientInstance: "one", SubjectType: "preview-hardlink",
            SubjectId: targetC, Evidence: new(AffectedTorrents: 1, TorrentHashes: [c.Hash])));
        var olderStarted = DateTime.UtcNow;
        var olderInventory = await _inventory.BuildAsync();
        var olderItem = olderInventory.Torrents.Single(item => item.Torrent.Hash == a.Hash);
        var olderFile = olderItem.Files.Single();
        (await inspector.Object.GetLinkCountAsync(olderFile.LocalPath!, default)).Should().Be(2);
        var olderProof = new MaintenancePlan
        {
            Operations = [MaintenanceOperation.HardlinkAudit],
            OperationResults = [new() { ClientInstanceId = "one", Operation = MaintenanceOperation.HardlinkAudit }]
        };
        olderProof.HardlinkObservations.Add(new(olderItem, olderFile, HardlinkPreviewIssues.ReadFileIdentity(olderFile.LocalPath), null));
        if (!narrowing) failed.Add("aaa.mkv");
        _db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_hardlink_legacy_cas BEFORE UPDATE ON torrentarr_operational_issues "
            + "WHEN OLD.Code='maintenance.preview.hardlink-inspection-failed' AND OLD.SubjectType='preview' AND NEW.ResolvedAt IS NULL "
            + "BEGIN SELECT RAISE(FAIL, 'fixture legacy hardlink CAS refused'); END");
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var request = new MaintenancePreviewRequest { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit, MaintenanceOperation.RecycleRetention] };
        await maintenance.PreviewAsync(request);
        var rows = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code).ToListAsync();
        var unchanged = rows.Single(i => i.Id == legacy.Id);
        unchanged.EvidenceJson.Should().Be(legacy.EvidenceJson); unchanged.LastObserved.Should().Be(legacy.LastObserved);
        unchanged.Occurrences.Should().Be(legacy.Occurrences); unchanged.ResolvedAt.Should().BeNull();
        rows.Should().ContainSingle(i => i.SubjectId == targetB && i.ResolvedAt == null);
        rows.Single(i => i.SubjectId == targetC).ResolvedAt.Should().NotBeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code && i.SubjectId == entry.Key)).ResolvedAt.Should().BeNull();
        _db.Database.ExecuteSqlRaw("DROP TRIGGER reject_hardlink_legacy_cas");
        if (!narrowing)
        {
            var fallback = rows.Should().ContainSingle(i => i.SubjectId == targetA && i.ResolvedAt == null).Which;
            fallback.LastObserved.Should().BeAfter(olderStarted);
            // An overlapping older positive scan may settle the old aggregate but must not clear the newer exact failure.
            await HardlinkPreviewIssues.ObserveAsync(olderProof, _db, reporter, olderStarted, olderInventory, _registry.Object, default);
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == legacy.Id)).ResolvedAt.Should().NotBeNull();
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == fallback.Id)).ResolvedAt.Should().BeNull();
            failed.Remove("aaa.mkv");
            await maintenance.PreviewAsync(request);
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == fallback.Id)).ResolvedAt.Should().NotBeNull();
        }
        else
        {
            rows.Should().NotContain(i => i.SubjectId == targetA);
            await maintenance.PreviewAsync(request);
            var narrowed = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == legacy.Id);
            narrowed.Evidence!.TorrentHashes.Should().Equal("zzz"); narrowed.ResolvedAt.Should().BeNull();
        }
        File.Exists(missing).Should().BeFalse();
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("different", true)]
    [InlineData("different-readded", true)]
    [InlineData("same", false)]
    [InlineData("unspecified", false)]
    public async Task HardlinkLegacyFailureRefreshRequiresCompatibleRecordedPath(string path, bool exactTarget)
    {
        var torrent = AddTorrent("aaa", "current.mkv"); torrent.EndpointBinding = RegistrationEndpointA;
        if (path == "different-readded") torrent.AddedOn++;
        ClientConfig.Maintenance.Hardlinks = new() { Enabled = true };
        var failed = true;
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => failed ? (int?)null : 2);
        var recordedPath = path switch { "different" or "different-readded" => "/downloads/previous.mkv", "same" => "/downloads/current.mkv", _ => null };
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        const string code = HardlinkPreviewIssues.IssueCode;
        await reporter.ReportAsync(new(code, "automation", "Older preview", "", "", ClientInstance: "one", SubjectType: "preview",
            SubjectId: "HardlinkAudit", Evidence: new(AffectedTorrents: 1, TorrentHashes: [torrent.Hash], Files: [new(torrent.Hash, null, recordedPath, null)])));
        var legacy = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var request = new MaintenancePreviewRequest { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] };
        await maintenance.PreviewAsync(request);
        var rows = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code && i.ResolvedAt == null).ToListAsync();
        rows.Should().HaveCount(exactTarget ? 2 : 1);
        var retained = rows.Single(i => i.Id == legacy.Id);
        retained.EvidenceJson.Should().Be(legacy.EvidenceJson);
        if (exactTarget)
        {
            retained.LastObserved.Should().Be(legacy.LastObserved); retained.Occurrences.Should().Be(legacy.Occurrences);
            rows.Single(i => i.SubjectType == "preview-hardlink").Evidence!.Files.Should().ContainSingle().Which.ClientPath.Should().Be("/downloads/current.mkv");
        }
        else retained.LastObserved.Should().BeAfter(legacy.LastObserved);
        failed = false;
        await maintenance.PreviewAsync(request);
        rows = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code).ToListAsync();
        rows.Single(i => i.Id == legacy.Id).ResolvedAt.HasValue.Should().Be(!exactTarget);
        if (exactTarget) rows.Single(i => i.SubjectType == "preview-hardlink").ResolvedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task HardlinkPreviewRetainsAllFailuresBeyondFiveDiagnosticExamples()
    {
        for (var i = 0; i < 7; i++) AddTorrent($"hash{i}", $"file{i}.mkv").EndpointBinding = RegistrationEndpointA;
        ClientConfig.Maintenance.Hardlinks = new() { Enabled = true, MaxInspectedTorrentsPerRun = 7 };
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((int?)null);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] });
        plan.Diagnostics.Single(d => d.Code == "hardlink-inspection-failed").Examples.Should().HaveCount(5);
        (await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == "maintenance.preview.hardlink-inspection-failed" && i.ResolvedAt == null).ToListAsync())
            .SelectMany(i => i.Evidence!.TorrentHashes!).Should().BeEquivalentTo(Enumerable.Range(0, 7).Select(i => $"hash{i}"));
    }

    [Fact]
    public async Task HardlinkPreviewCannotVerifyOmittedNativeCategoryAsObservedEmpty()
    {
        var torrent = AddTorrent("aaa", "aaa.mkv"); torrent.EndpointBinding = RegistrationEndpointA; torrent.Category = "";
        ClientConfig.Maintenance.Scope = "all";
        ClientConfig.Maintenance.Hardlinks = new() { Enabled = true };
        var failed = true;
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => failed ? (int?)null : 2);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var request = new MaintenancePreviewRequest { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] };
        await maintenance.PreviewAsync(request);
        const string code = "maintenance.preview.hardlink-inspection-failed";
        var json = JObject.FromObject(torrent); json.Remove("category");
        var omitted = json.ToObject<TorrentInfo>()!; omitted.EndpointBinding = RegistrationEndpointA;
        omitted.Category.Should().Be(""); omitted.HasObservedCategory.Should().BeFalse();
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(omitted);
        failed = false;
        await maintenance.PreviewAsync(request);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().BeNull();
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        await maintenance.PreviewAsync(request);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HardlinkPreviewDoesNotPublishSupersededConfigEvidence(bool duringNativeProof)
    {
        var a = AddTorrent("aaa", "aaa.mkv"); a.EndpointBinding = RegistrationEndpointA;
        var b = AddTorrent("bbb", "bbb.mkv"); b.EndpointBinding = RegistrationEndpointA;
        ClientConfig.Maintenance.Hardlinks = new() { Enabled = true, MaxInspectedTorrentsPerRun = 1 };
        var changed = false;
        void Supersede()
        {
            if (changed) return;
            changed = true;
            _config.Apply(_config, _config.LatestRevision + 1);
        }
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (!duringNativeProof) Supersede();
                return duringNativeProof ? 2 : (int?)null;
            });
        if (duringNativeProof)
            _client.Setup(c => c.GetTorrentAsync(a.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => { Supersede(); return a; });
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        const string code = "maintenance.preview.hardlink-inspection-failed";
        await reporter.ReportAsync(new(code, "automation", "Older preview", "", "", ClientInstance: "one", SubjectType: "preview",
            SubjectId: "HardlinkAudit", Evidence: new(AffectedTorrents: 2, TorrentHashes: ["aaa", "bbb"])));
        var initial = await _db.OperationalIssues.AsNoTracking().SingleAsync();
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var request = new MaintenancePreviewRequest { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] };
        await maintenance.PreviewAsync(request);
        changed.Should().BeTrue("the fixture published a new configuration during the old scan");
        var stale = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        stale.EvidenceJson.Should().Be(initial.EvidenceJson); stale.ResolvedAt.Should().BeNull();
        stale.LastObserved.Should().Be(initial.LastObserved); stale.Occurrences.Should().Be(initial.Occurrences);
        inspector.Setup(service => service.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(2);
        _client.Setup(c => c.GetTorrentAsync(a.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(a);
        await maintenance.PreviewAsync(request);
        var fresh = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        fresh.Evidence!.TorrentHashes.Should().BeEquivalentTo(["bbb"]);
        fresh.ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task HardlinkPreviewClockRollbackCannotRegressLegacyObservationWatermark()
    {
        var torrent = AddTorrent("aaa", "aaa.mkv"); torrent.EndpointBinding = RegistrationEndpointA;
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        const string code = "maintenance.preview.hardlink-inspection-failed";
        await reporter.ReportAsync(new(code, "automation", "Older preview", "", "", ClientInstance: "one", SubjectType: "preview",
            SubjectId: "HardlinkAudit", Evidence: new(AffectedTorrents: 1, TorrentHashes: ["aaa"])));
        var before = DateTime.UtcNow.AddMinutes(2);
        await _db.OperationalIssues.ExecuteUpdateAsync(set => set.SetProperty(i => i.LastObserved, before));
        var initial = await _db.OperationalIssues.AsNoTracking().SingleAsync();
        var preview = new MaintenancePlan
        {
            Operations = [MaintenanceOperation.HardlinkAudit],
            OperationResults = [new() { ClientInstanceId = "one", Operation = MaintenanceOperation.HardlinkAudit }]
        };
        preview.HardlinkObservations.Add(new(new() { Torrent = torrent, Client = new(_client.Object.Identity, _client.Object.Capabilities) }, null, null, "fixture"));
        // The scan was started before the wall clock moved backwards; don't fabricate a newer observation time.
        await HardlinkPreviewIssues.ObserveAsync(preview, _db, reporter, before.AddMinutes(1), null, null, default);
        var retained = await _db.OperationalIssues.AsNoTracking().SingleAsync();
        retained.LastObserved.Should().Be(initial.LastObserved);
        retained.Occurrences.Should().Be(initial.Occurrences);
        retained.EvidenceJson.Should().Be(initial.EvidenceJson);
        retained.ResolvedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("absent", true)]
    [InlineData("unavailable", false)]
    [InlineData("present", false)]
    [InlineData("different-incarnation", true)]
    [InlineData("unknown-endpoint", false)]
    [InlineData("unknown-incarnation", false)]
    [InlineData("different-endpoint", false)]
    [InlineData("no-list", false)]
    public async Task HardlinkPreviewAbsenceNeedsFreshExactEndpointAndNativeRead(string condition, bool resolved)
    {
        var hash = new string('a', 40);
        var actual = new HardlinkAbsenceFixture(1, condition, hash);
        using var registered = new RegisteredTorrentClient(actual);
        using var other = new RegisteredTorrentClient(new HardlinkAbsenceFixture(2, "absent", hash));
        _registry.Setup(r => r.GetClient("one")).Returns(condition == "different-endpoint" ? other : registered);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new("maintenance.preview.hardlink-inspection-failed", "automation", "Older preview", "", "",
            ClientInstance: "one", SubjectType: "preview-hardlink", SubjectId: $"{hash.ToUpperInvariant()}|{(condition == "unknown-endpoint" ? "" : registered.EndpointBinding)}|{(condition == "unknown-incarnation" ? 0 : 1)}",
            Evidence: new(AffectedTorrents: 1, TorrentHashes: [hash])));
        var inventory = new TorrentInventory();
        if (condition != "no-list") inventory.InspectedClients.Add("one");
        var preview = new MaintenancePlan
        {
            Operations = [MaintenanceOperation.HardlinkAudit],
            OperationResults = [new() { ClientInstanceId = "one", Operation = MaintenanceOperation.HardlinkAudit }]
        };
        await HardlinkPreviewIssues.ObserveAsync(preview, _db, reporter, DateTime.UtcNow, inventory, _registry.Object, default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.HasValue.Should().Be(resolved);
    }

    private sealed class HardlinkAbsenceFixture(int port, string condition, string hash)
        : Torrentarr.Infrastructure.ApiClients.QBittorrent.QBittorrentClient("127.0.0.1", port, "fixture", "fixture")
    {
        public override Task<TorrentInfo?> GetTorrentAsync(string value, CancellationToken ct = default)
            => condition == "unavailable" ? Task.FromException<TorrentInfo?>(new IOException("fixture unavailable"))
                : Task.FromResult<TorrentInfo?>(condition is "present" or "different-incarnation" ? new() { Hash = hash, AddedOn = condition == "present" ? 1 : 2 } : null);
    }

    [Fact]
    public async Task RootHardlinkAudit_ApplySharesOneScanBudgetAcrossActions()
    {
        foreach (var hash in new[] { "first", "second" })
        {
            var torrent = AddTorrent(hash, hash + ".mkv"); torrent.Tags = "noHL";
            _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", hash, "tag:NOHL"),
                new TagOwnership { Owned = true, AddedOn = torrent.AddedOn });
        }
        ClientConfig.Maintenance.Hardlinks = new()
        {
            Enabled = true,
            CountLinksInsideRoot = true,
            RemoveClearedTag = true,
            LibraryRoots = [_root],
            MaxInspectedEntriesPerRun = 1
        };
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.InspectLibraryRootsAsync(It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> paths, IReadOnlyList<string> roots, IReadOnlyList<string> ignored,
                int budget, CancellationToken ct) => new HardlinkRootInspection(paths.ToDictionary(path => path, _ => budget > 0 ? (bool?)true : null),
                    budget > 0 ? "fixture coverage" : "scan budget exhausted", Math.Min(budget, 1)));
        _client.Setup(client => client.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> hashes, List<string> _, CancellationToken _) => _torrents.Single(t => t.Hash == hashes.Single()).Tags = "").ReturnsAsync(true);
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] });
        plan.Actions.Should().HaveCount(2);
        var run = await maintenance.ApplyOnceAsync(plan.PlanId);
        run.Applied.Should().Be(1);
        run.Skipped.Should().Be(1);
        inspector.Verify(service => service.InspectLibraryRootsAsync(It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true, true, 1, "noHL")]
    [InlineData(false, true, 0, "noHL")]
    [InlineData(true, null, 0, "noHL")]
    [InlineData(true, true, 1, " noHL ")]
    public async Task RootHardlinkAudit_OnlyClearsOwnedTagsWithCompleteCoverage(bool owned, bool? linked, int expected, string configuredTag)
    {
        var torrent = AddTorrent(); torrent.Tags = "noHL";
        ClientConfig.Maintenance.Hardlinks = new()
        {
            Enabled = true,
            CountLinksInsideRoot = true,
            RemoveClearedTag = true,
            LibraryRoots = [_root],
            Tag = configuredTag
        };
        if (owned)
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:NOHL"),
                new TagOwnership { Owned = true, AddedOn = torrent.AddedOn });
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.InspectLibraryRootsAsync(It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> paths, IReadOnlyList<string> roots, IReadOnlyList<string> ignored,
                int budget, CancellationToken ct) => new HardlinkRootInspection(paths.ToDictionary(path => path, _ => linked), "fixture coverage", 1));
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] });
        plan.Actions.Count(action => action.Kind == MaintenanceActionKind.RemoveTag && action.BlockedReason == null).Should().Be(expected);
        plan.Actions.Should().OnlyContain(action => !action.Destructive);
        if (expected == 1) plan.Actions.Single().Reason.Should().Contain("fixture coverage");
        if (linked == null) plan.Diagnostics.Should().Contain(diagnostic => diagnostic.Message.Contains("fixture coverage"));
    }

    [Theory]
    [InlineData("Movies", false)]
    [InlineData("movies", true)]
    public async Task RootHardlinkAudit_UsesLiteralNativeCategorySelection(string category, bool expected)
    {
        var torrent = AddTorrent(); torrent.Tags = "noHL"; torrent.Category = category;
        ClientConfig.Maintenance.Scope = "all";
        ClientConfig.Maintenance.Hardlinks = new()
        {
            Enabled = true,
            CountLinksInsideRoot = true,
            RemoveClearedTag = true,
            LibraryRoots = [_root],
            Categories = ["movies"]
        };
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:NOHL"),
            new TagOwnership { Owned = true, AddedOn = torrent.AddedOn });
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.InspectLibraryRootsAsync(It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> paths, IReadOnlyList<string> roots, IReadOnlyList<string> ignored,
                int budget, CancellationToken ct) => new HardlinkRootInspection(paths.ToDictionary(path => path, _ => (bool?)true), "fixture coverage", 1));
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        _client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => torrent.Tags = "").ReturnsAsync(true);

        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] });
        plan.Actions.Should().HaveCount(expected ? 1 : 0);
        if (expected) (await maintenance.ApplyOnceAsync(plan.PlanId)).Applied.Should().Be(1);
        _client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task RootHardlinkAudit_RechecksCoverageBeforeClearingATag()
    {
        var torrent = AddTorrent(); torrent.Tags = "noHL";
        ClientConfig.Maintenance.Hardlinks = new()
        {
            Enabled = true,
            CountLinksInsideRoot = true,
            RemoveClearedTag = true,
            LibraryRoots = [_root]
        };
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:NOHL"),
            new TagOwnership { Owned = true, AddedOn = torrent.AddedOn });
        bool? linked = true;
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.InspectLibraryRootsAsync(It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> paths, IReadOnlyList<string> roots, IReadOnlyList<string> ignored,
                int budget, CancellationToken ct) => new HardlinkRootInspection(paths.ToDictionary(path => path, _ => linked), "fixture coverage", 1));
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.HardlinkAudit] });
        plan.Actions.Should().ContainSingle(action => action.Kind == MaintenanceActionKind.RemoveTag);
        linked = null;
        var run = await maintenance.ApplyOnceAsync(plan.PlanId);
        run.Applied.Should().Be(0);
        _client.Verify(client => client.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PreviewLogs_SanitizeUnknownClientNamesAndErrors()
    {
        var logger = new ActivityLogger<MaintenanceCoordinator>(Microsoft.Extensions.Logging.LogLevel.Debug);
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, logger, _services.GetRequiredService<IServiceScopeFactory>());

        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["unknown\r\nforged\u001b[31m\u2028 token=secret"] });

        plan.CriticalErrors.Should().ContainSingle();
        logger.Messages.Should().Contain(m => m.Contains("Maintenance preview started"));
        logger.Messages.Should().Contain(m => m.Contains("Maintenance preview stopped"));
        foreach (var message in logger.Messages)
        {
            message.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029').Should().BeFalse();
            message.Should().NotContain("token=secret");
        }
    }

    [Theory]
    [InlineData("ready", false, true)]
    [InlineData("partial", false, true)]
    [InlineData("blocked", false, false)]
    [InlineData("ready", true, false)]
    [InlineData("disabled", false, false)]
    public void OrphanPrerequisiteIssue_ResolvesIndependentlyOnlyAfterSuccessfulCheck(string orphanState, bool stillObserved, bool resolved)
    {
        var preview = new MaintenancePlan
        {
            OperationResults = [
                new() { ClientInstanceId = "one", Operation = MaintenanceOperation.OrphanScan, State = orphanState },
                new() { ClientInstanceId = "one", Operation = MaintenanceOperation.HardlinkAudit, State = "blocked" }
            ]
        };
        if (stillObserved) preview.Diagnostics.Add(new() { ClientInstanceId = "one", Code = "orphan-prerequisite" });
        MaintenanceCoordinator.CanResolvePreviewIssue("maintenance.preview.orphan-prerequisite", "one", preview).Should().Be(resolved);
        preview.CriticalErrors.Add("Inspection unavailable");
        MaintenanceCoordinator.CanResolvePreviewIssue("maintenance.preview.orphan-prerequisite", "one", preview).Should().BeFalse();
    }

    [Theory]
    [InlineData("blocked", 1, 0, false, true)]
    [InlineData("partial", 1, 0, false, true)]
    [InlineData("blocked", 0, 0, false, false)]
    [InlineData("partial", 1, 1, false, false)]
    [InlineData("blocked", 1, 0, true, false)]
    public void MissingFileIssue_RecoversWhenInspectionSucceededDespiteBlockedActions(
        string state, int blockedActions, int uninspectable, bool stillObserved, bool resolved)
    {
        var preview = new MaintenancePlan
        {
            OperationResults = [
                new() { ClientInstanceId = "one", Operation = MaintenanceOperation.OrphanScan, State = "ready" },
                new() { ClientInstanceId = "one", Operation = MaintenanceOperation.UnregisteredCleanup,
                    State = state, BlockedActions = blockedActions, Uninspectable = uninspectable }
            ]
        };
        if (stillObserved) preview.Diagnostics.Add(new() { ClientInstanceId = "one", Code = "missing-file" });

        MaintenanceCoordinator.CanResolvePreviewIssue("maintenance.preview.missing-file", "one", preview).Should().Be(resolved);
    }

    public MaintenanceSafetyTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
        _previousDataDirectory = Environment.GetEnvironmentVariable("TORRENTARR_OVERRIDES_DATA_PATH");
        Environment.SetEnvironmentVariable("TORRENTARR_OVERRIDES_DATA_PATH", _root);
        _config.TorrentClients["one"] = new()
        {
            Host = "fixture",
            CategorySeeding = new() { RemoveTorrent = 1, MaxUploadRatio = 1, StalledDelay = 0 },
            ManagedCategories = ["movies"],
            Maintenance = new()
            {
                Enabled = true,
                Orphans = new() { ScanRoots = [_root] },
                PathMappings = [new() { ClientPath = "/downloads", LocalPath = _root }],
                RecycleBin = new() { Enabled = true, Path = Path.Combine(_root, ".recycle") }
            }
        };
        _client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("one", "fake"));
        _client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, false));
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var originals = _torrents.ToArray();
                var snapshot = JsonConvert.DeserializeObject<List<TorrentInfo>>(JsonConvert.SerializeObject(originals))!;
                for (var index = 0; index < snapshot.Count; index++)
                {
                    snapshot[index].EndpointBinding = originals[index].EndpointBinding;
                    snapshot[index].HasVerifiedNoContentPath = originals[index].HasVerifiedNoContentPath;
                }
                return snapshot;
            });
        _client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => _torrents.FirstOrDefault(t => t.Hash == hash));
        _client.Setup(c => c.GetTorrentFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => _files.GetValueOrDefault(hash) ?? []);
        _client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _registry.Setup(r => r.GetClient("one")).Returns(_client.Object);
        _registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = _client.Object });
        var paths = new PathMappingService();
        _inventory = new(_registry.Object, _config, paths, NullLogger<TorrentInventoryService>.Instance);
        _db = new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        _db.Database.OpenConnection(); _db.Database.EnsureCreated();
        _seeding = new(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object, clock: _hnrClock);
        _services = new ServiceCollection().AddLogging().AddSingleton(_db).AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        _deletion = new(_registry.Object, _inventory, paths, _config, NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        _maintenance = new(_config, _registry.Object, _inventory, paths, Mock.Of<IHardlinkInspector>(), _deletion,
            NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
    }

    [Theory]
    [InlineData("checked")]
    [InlineData("checking")]
    [InlineData("requested")]
    public void CompletedRecovery_LaterCheckingCannotReopenAttempt(string stage)
    {
        var torrent = AddTorrent(); torrent.State = "checkingUP";
        var now = DateTimeOffset.UtcNow;
        var completed = now.AddHours(-2);
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Stage = stage,
            Attempts = 1,
            RequestedAt = completed.AddMinutes(-2),
            FullCheckObserved = true,
            DispatchConfirmed = true,
            CheckingAt = completed.AddMinutes(-1),
            CompletedAt = completed,
            LastObserved = now.AddMinutes(-1)
        });
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, now);
        var state = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        state.Stage.Should().Be("checked");
        state.CompletedAt.Should().Be(completed);
        state.Attempts.Should().Be(1);
        state.HealthySince.Should().BeNull();
        torrent.State = "uploading";
        for (var minute = 1; minute <= cfg.HealthyResetMinutes + 1; minute++)
            MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, now.AddMinutes(minute));
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Stage.Should().Be("new");
    }

    [Theory]
    [InlineData("success", true)]
    [InlineData("draft", false)]
    [InlineData("failed", false)]
    [InlineData("skipped", false)]
    [InlineData("other-client", false)]
    [InlineData("cancelled", false)]
    [InlineData("no-verification-start", false)]
    public async Task PreviewConnectionIssues_ResolveOnlyFromSuccessfulClientListing(string observation, bool resolves)
    {
        foreach (var code in new[] { "client-unavailable", "torrent-list-failed" })
            _db.OperationalIssues.Add(new()
            {
                Code = "maintenance.preview." + code,
                ClientInstance = "one",
                SubjectType = "preview",
                SubjectId = "OrphanScan,ErrorRecovery"
            });
        _db.SaveChanges();
        var reporter = new Mock<IOperationalIssueReporter>();
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(reporter.Object).BuildServiceProvider();
        var preview = new MaintenancePlan
        {
            IsDraft = observation == "draft",
            Operations = [MaintenanceOperation.RepairPaused],
            OperationResults = [
                new() { ClientInstanceId = "one", Operation = MaintenanceOperation.RepairPaused, State = "blocked" },
                new() { ClientInstanceId = "one", Operation = MaintenanceOperation.ErrorRecovery, State = "disabled" }
            ]
        };
        preview.Diagnostics.Add(new() { ClientInstanceId = "one", Code = "missing-mapping" });
        var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (observation is not ("failed" or "skipped")) inspected.Add(observation == "other-client" ? "two" : "one");
        if (observation == "failed") preview.Diagnostics.Add(new() { ClientInstanceId = "one", Code = "torrent-list-failed" });
        using var cancellation = new CancellationTokenSource();
        if (observation == "cancelled") cancellation.Cancel();
        DateTime? verificationStarted = observation == "no-verification-start" ? null : DateTime.UtcNow;
        var observe = () => MaintenanceCoordinator.ObservePreviewIssuesAsync(preview, services, cancellation.Token, inspected, verificationStarted);
        if (observation == "cancelled") await observe.Should().ThrowAsync<OperationCanceledException>();
        else await observe();
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.ClientInstance == "one"
            && i.SubjectId == "OrphanScan,ErrorRecovery"), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            resolves ? Times.Exactly(2) : Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedNativeProtectionMutationPublishesFreshRiskButNotCompletedCoverageWhileSiblingSucceeds(bool hadPreviousSuccess)
    {
        var affected = AddTorrent("affected", "affected.mkv");
        var sibling = AddTorrent("sibling", "sibling.mkv");
        foreach (var torrent in new[] { affected, sibling })
        {
            torrent.IsPrivate = true; torrent.State = "uploading"; torrent.Ratio = 0;
            torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        }
        ClientConfig.Trackers = [new()
        {
            Uri = "https://tracker.example",
            Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 2 }
        }];
        _client.Setup(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == affected.Hash),
            -1, -1, -1, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        DateTimeOffset? previous = null;
        var cache = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, List<TorrentTracker> Trackers, bool? IsPrivate, long AddedOn)>>(automation, "_trackerInspections");
        DateTimeOffset? previousAffectedObservation = null;
        if (hadPreviousSuccess)
        {
            await Inspect(automation, default);
            previous = automation.GetStatus().Inspections.Single().LastSucceededAt;
            previous.Should().NotBeNull();
            previousAffectedObservation = cache["one|affected"].At;
        }
        affected.RatioLimit = 1;
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
        await Inspect(automation, default);
        var status = automation.GetStatus();
        status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash && d.NativeStopLimitRisk);
        status.Protection.Should().ContainSingle(d => d.TorrentHash == sibling.Hash && !d.NativeStopLimitRisk);
        status.ProtectionIssues.Should().ContainSingle(i => i.Code == "automation.protection" && i.AffectedTorrents == 1);
        var inspection = status.Inspections.Should().ContainSingle().Subject;
        inspection.LastSucceededAt.Should().Be(previous);
        inspection.ConsecutiveFailures.Should().Be(1);
        automation.HasObservedFullInventory("one").Should().BeFalse();
        cache.Keys.Should().Contain("one|sibling");
        if (hadPreviousSuccess) cache["one|affected"].At.Should().Be(previousAffectedObservation!.Value);
        else cache.Keys.Should().NotContain("one|affected");
        // A budgeted pass can complete fresh sibling observations while the failed torrent has no new tracker evidence.
        var siblingAt = cache["one|sibling"].At;
        automation.InspectionBudget = TimeSpan.FromSeconds(1);
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new List<TorrentTracker>();
            });
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
        await Inspect(automation, default);
        cache["one|sibling"].At.Should().BeAfter(siblingAt);
        status = automation.GetStatus();
        status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash && d.NativeStopLimitRisk);
        inspection = status.Inspections.Single();
        inspection.LastSucceededAt.Should().Be(previous);
        inspection.ConsecutiveFailures.Should().Be(1);
        inspection.NextAttempt.Should().BeAfter(DateTimeOffset.UtcNow);
        automation.HasObservedFullInventory("one").Should().BeFalse();
        automation.InspectionBudget = TimeSpan.FromSeconds(55);
        affected.RatioLimit = -1;
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
        await Inspect(automation, default);
        status = automation.GetStatus();
        status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash && d.State == "protected" && !d.NativeStopLimitRisk);
        status.Inspections.Single().ConsecutiveFailures.Should().Be(0);
        status.Inspections.Single().LastSucceededAt.Should().NotBeNull();
        automation.HasObservedFullInventory("one").Should().BeTrue();
    }

    [Theory]
    [InlineData("cooldown-write")]
    [InlineData("retry-budget")]
    public async Task LateTrackerRecoveryFailureRetainsFreshDeadlineRiskWithoutCompletedCoverage(string failure)
    {
        var sibling = AddTorrent("sibling", "sibling.mkv");
        var affected = AddTorrent("affected", "affected.mkv");
        foreach (var torrent in new[] { sibling, affected })
        {
            torrent.IsPrivate = true; torrent.State = "uploading"; torrent.Ratio = 0;
            torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
            torrent.AddedOn = DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeSeconds();
        }
        ClientConfig.Trackers = [new()
        {
            Uri = "https://tracker.example",
            Protection = new() { Enabled = true, CompletionMode = "time", MinimumSeedHours = 2, FulfillmentHours = 1 }
        }];
        _client.Setup(c => c.GetTorrentTrackersAsync(sibling.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 4,
                Msg = failure == "cooldown-write" ? "Rate limit exceeded" : "Connection timed out" }]);
        if (failure == "cooldown-write")
            _db.Database.ExecuteSqlRaw("""
                CREATE TRIGGER reject_tracker_cooldown BEFORE INSERT ON torrentarr_maintenance_state
                WHEN NEW.Key LIKE '%|tracker-cooldown-window:%'
                BEGIN SELECT RAISE(FAIL, 'fixture cooldown persistence failure'); END;
                """);
        else
            _client.Setup(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .Returns(async (List<string> _, CancellationToken token) =>
                {
                    await Task.Delay(Timeout.Infinite, token);
                    return true;
                });
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { InspectionBudget = failure == "retry-budget" ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(55) };
        await Inspect(automation, default);
        var status = automation.GetStatus();
        var risk = status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash).Subject;
        risk.DeadlineRisk.Should().Be("unachievable");
        risk.TrackerStatus.Should().Be(4);
        risk.State.Should().NotBe("eligible");
        status.ProtectionIssues.Should().Contain(i => i.AffectedTorrents == 1 && i.Code.StartsWith("automation.tracker"));
        status.Protection.Should().ContainSingle(d => d.TorrentHash == sibling.Hash && d.TrackerStatus == 2);
        var inspection = status.Inspections.Single();
        inspection.LastSucceededAt.Should().BeNull();
        inspection.ConsecutiveFailures.Should().Be(1);
        inspection.LastError.Should().Contain(failure == "cooldown-write" ? "fixture cooldown persistence failure" : "budget");
        automation.HasObservedFullInventory("one").Should().BeFalse();
        var cache = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, List<TorrentTracker> Trackers, bool? IsPrivate, long AddedOn)>>(automation, "_trackerInspections");
        cache.Keys.Should().Equal("one|sibling");
        if (failure == "cooldown-write")
        {
            _db.Database.ExecuteSqlRaw("DROP TRIGGER reject_tracker_cooldown");
            _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        else
            _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        automation.InspectionBudget = TimeSpan.FromSeconds(55);
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
        await Inspect(automation, default);
        status = automation.GetStatus();
        status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash && d.TrackerStatus == 2 && d.State != "eligible");
        status.Inspections.Single().ConsecutiveFailures.Should().Be(0);
        status.Inspections.Single().LastSucceededAt.Should().NotBeNull();
        automation.HasObservedFullInventory("one").Should().BeTrue();
        _client.Verify(c => c.ReannounceTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()),
            failure == "cooldown-write" ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task FailedNativeProtectionMutationRetainsDefiniteLostRegistrationAlongsideProtectedTracker()
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.State = "uploading"; torrent.Ratio = 0;
        torrent.RatioLimit = 1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        ClientConfig.Trackers = new[] { "lost.example", "protected.example" }.Select(host => new TrackerConfig
        {
            Uri = "https://" + host,
            Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 2 }
        }).ToList();
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://lost.example/announce", Status = 4, Msg = "Torrent has been deleted." },
                new() { Url = "https://protected.example/announce", Status = 2 }]);
        _client.Setup(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), -1, -1, -1, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var status = automation.GetStatus();
        status.Protection.Should().ContainSingle(d => d.Tracker == "lost.example" && d.TrackerRegistrationRejected && d.TrackerReviewRequired && d.State == "eligible");
        status.Protection.Should().ContainSingle(d => d.Tracker == "protected.example" && d.NativeStopLimitRisk && d.State != "eligible");
        status.ProtectionIssues.Should().Contain(i => i.Code == "automation.tracker-registration" && i.AffectedTorrents == 1);
        status.ProtectionIssues.Should().Contain(i => i.Code == "automation.protection" && i.AffectedTorrents == 1);
        status.Inspections.Single().LastSucceededAt.Should().BeNull();
        status.Inspections.Single().ConsecutiveFailures.Should().Be(1);
        automation.HasObservedFullInventory("one").Should().BeFalse();
    }

    [Theory]
    [InlineData("registration-json")]
    [InlineData("registration-write")]
    [InlineData("protection-ledger")]
    public async Task NativeLostRegistrationSurvivesFailureBeforeFullProtectionDecision(string failure)
    {
        var sibling = AddTorrent("sibling", "sibling.mkv");
        var affected = AddTorrent("affected", "affected.mkv");
        foreach (var torrent in new[] { sibling, affected })
        {
            torrent.EndpointBinding = RegistrationEndpointA;
            torrent.IsPrivate = true; torrent.State = "uploading"; torrent.Ratio = 0;
            torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        }
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        if (failure == "registration-json")
            ClientConfig.Maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = true, ExecutionMode = "automatic" };
        ClientConfig.Trackers = [new() { Uri = "https://lost.example" }];
        if (failure == "protection-ledger") ClientConfig.Trackers.Add(new()
        {
            Uri = "https://protected.example",
            Protection = new()
            { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 2 }
        });
        _client.Setup(c => c.GetTorrentTrackersAsync(sibling.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://lost.example/announce", Status = 2 }]);
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var trackers = new List<TorrentTracker> { new() { Url = "https://lost.example/announce", Status = 4, Msg = "Torrent has been deleted." } };
            if (failure == "protection-ledger") trackers.Add(new() { Url = "https://protected.example/announce", Status = 2 });
            return trackers;
        });
        var key = MaintenancePersistence.Key("one", affected.Hash, failure == "protection-ledger" ? "protection-progress" : "tracker-registration");
        if (failure == "registration-write")
            _db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_registration_fixture BEFORE INSERT ON torrentarr_maintenance_state WHEN NEW.Key = 'ONE|AFFECTED|tracker-registration' BEGIN SELECT RAISE(FAIL, 'fixture registration persistence failure'); END");
        else _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {"{malformed"})");
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        var status = automation.GetStatus();
        var risk = status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash).Subject;
        risk.Tracker.Should().Be("lost.example"); risk.TrackerRegistrationRejected.Should().BeTrue();
        if (failure == "registration-json")
            risk.RecoveryStatus.Should().Contain("unavailable");
        else
        {
            risk.TrackerReviewRequired.Should().BeTrue(); risk.State.Should().Be("unknown");
        }
        risk.TrackerMessage.Should().Contain("deleted");
        status.Protection.Should().ContainSingle(d => d.TorrentHash == sibling.Hash && d.TrackerStatus == 2);
        status.ProtectionIssues.Should().Contain(i => i.Code == "automation.tracker-registration" && i.AffectedTorrents == 1);
        var isolated = failure == "registration-json";
        status.Inspections.Single().ConsecutiveFailures.Should().Be(isolated ? 0 : 1);
        var lastSuccessful = status.Inspections.Single().LastSucceededAt;
        lastSuccessful.HasValue.Should().Be(isolated);
        automation.HasObservedFullInventory("one").Should().Be(isolated);
        var cache = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, List<TorrentTracker> Trackers, bool? IsPrivate, long AddedOn)>>(automation, "_trackerInspections");
        cache.Keys.Should().BeEquivalentTo(isolated ? new[] { "one|sibling", "one|affected" } : new[] { "one|sibling" });
        if (isolated)
        {
            status.UnreadableEvidence.Should().ContainSingle(e => e.Code == "automation.tracker-registration");
            MaintenancePersistence.ReadRaw(_db, key).Should().Be("{malformed");
        }
        await monitor.InspectAsync(default);
        var issue = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.tracker-registration" && i.SubjectId == "lost.example");
        issue.ResolvedAt.Should().BeNull();
        if (failure == "registration-write") _db.Database.ExecuteSqlRaw("DROP TRIGGER reject_registration_fixture");
        else if (!isolated) await MaintenancePersistence.DeleteAsync(_db, key, default);
        void Retry()
        {
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
        }
        // A healthy sibling completing this retry does not prove that the failed torrent was inspected.
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>())).Returns(async (string _, CancellationToken token) =>
        { await Task.Delay(Timeout.Infinite, token); return new List<TorrentTracker>(); });
        automation.InspectionBudget = TimeSpan.FromSeconds(1); Retry();
        await Inspect(automation, default);
        status = automation.GetStatus();
        status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash && d.TrackerRegistrationRejected);
        if (!isolated)
        {
            status.Inspections.Single().LastSucceededAt.Should().Be(lastSuccessful);
            status.Inspections.Single().ConsecutiveFailures.Should().BeGreaterThan(0);
            automation.HasObservedFullInventory("one").Should().BeFalse();
        }
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == issue.Id)).ResolvedAt.Should().BeNull();
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://lost.example/announce", Status = 2 }]);
        automation.InspectionBudget = TimeSpan.FromSeconds(55); Retry();
        await Inspect(automation, default);
        status = automation.GetStatus();
        status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash && d.TrackerStatus == 2 && !d.TrackerRegistrationRejected);
        status.Inspections.Single().ConsecutiveFailures.Should().Be(0);
        status.Inspections.Single().LastSucceededAt.Should().NotBeNull();
        automation.HasObservedFullInventory("one").Should().BeTrue();
        await monitor.InspectAsync(default);
        if (isolated)
        {
            MaintenancePersistence.ReadRaw(_db, key).Should().Be("{malformed");
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == issue.Id)).ResolvedAt.Should().BeNull();
            await MaintenancePersistence.DeleteAsync(_db, key, default);
            Retry(); await Inspect(automation, default); await monitor.InspectAsync(default);
        }
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == issue.Id)).ResolvedAt.Should().NotBeNull();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("healthy-alias")]
    [InlineData("contradictory-response")]
    [InlineData("temporary-failure")]
    public async Task PreDecisionFailureDoesNotInventTerminalRegistrationEvidence(string scenario)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = "fixture-endpoint";
        torrent.IsPrivate = true; torrent.State = "uploading"; torrent.Ratio = 0;
        ClientConfig.Trackers = [new() { Uri = "https://lost.example", Aliases = scenario == "healthy-alias" ? ["other.example"] : [],
            Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 2 } }];
        var trackers = new List<TorrentTracker>();
        if (scenario != "temporary-failure") trackers.Add(new() { Url = "https://lost.example/announce", Status = 4, Msg = "Torrent has been deleted." });
        trackers.Add(scenario == "healthy-alias" ? new() { Url = "https://other.example/announce", Status = 2 }
            : new() { Url = "https://lost.example/alternate", Status = 4, Msg = "Connection timed out" });
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        var key = MaintenancePersistence.Key("one", torrent.Hash, "protection-progress");
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {"{malformed"})");
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var status = automation.GetStatus();
        status.Protection.Should().BeEmpty("no concrete lost registration was established for the scoped logical tracker");
        status.ProtectionIssues.Should().NotContain(i => i.Code == "automation.tracker-registration");
        status.Inspections.Single().ConsecutiveFailures.Should().Be(1);
        status.Inspections.Single().LastSucceededAt.Should().BeNull();
        automation.HasObservedFullInventory("one").Should().BeFalse();
    }

    [Fact]
    public async Task LostRegistrationFetchedBeforeObservationGateBudgetRemainsVisible()
    {
        var sibling = AddTorrent("sibling", "sibling.mkv");
        var blocker = AddTorrent("blocker", "blocker.mkv");
        var affected = AddTorrent("affected", "affected.mkv");
        foreach (var torrent in new[] { sibling, blocker, affected })
        {
            torrent.EndpointBinding = "fixture-endpoint";
            torrent.IsPrivate = true; torrent.State = "uploading"; torrent.Ratio = 0;
            torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = "https://protected.example/announce", Status = 2 }]);
        }
        blocker.RatioLimit = 1;
        ClientConfig.Trackers = [new() { Uri = "https://protected.example", Protection = new()
            { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 2 } }];
        var mutationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == blocker.Hash), -1, -1, -1, It.IsAny<CancellationToken>()))
            .Returns(async (TorrentInfo _, double _, long _, long? _, CancellationToken token) =>
            { mutationStarted.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return true; });
        _client.Setup(c => c.GetTorrentTrackersAsync(affected.Hash, It.IsAny<CancellationToken>())).Returns(async (string _, CancellationToken token) =>
        {
            await mutationStarted.Task.WaitAsync(token);
            return new List<TorrentTracker> { new() { Url = "https://lost.example/announce", Status = 4, Msg = "Torrent has been deleted." } };
        });
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { InspectionBudget = TimeSpan.FromSeconds(1) };
        await Inspect(automation, default);
        var status = automation.GetStatus();
        status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash && d.TrackerRegistrationRejected && d.State == "unknown");
        status.Protection.Should().ContainSingle(d => d.TorrentHash == blocker.Hash && d.NativeStopLimitRisk);
        status.Protection.Should().ContainSingle(d => d.TorrentHash == sibling.Hash && d.TrackerStatus == 2);
        status.Inspections.Single().LastSucceededAt.Should().BeNull();
        automation.HasObservedFullInventory("one").Should().BeFalse();
        var cache = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, List<TorrentTracker> Trackers, bool? IsPrivate, long AddedOn)>>(automation, "_trackerInspections");
        cache.Keys.Should().Equal("one|sibling");
    }

    [Fact]
    public async Task InitialBudgetDuringNativeProtectionReconciliationKeepsKnownRiskAndNoFalseSuccess()
    {
        var sibling = AddTorrent("sibling", "sibling.mkv");
        var affected = AddTorrent("affected", "affected.mkv");
        foreach (var torrent in new[] { sibling, affected })
        {
            torrent.IsPrivate = true; torrent.State = "uploading"; torrent.Ratio = 0;
            torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        }
        affected.RatioLimit = 1;
        ClientConfig.Trackers = [new()
        {
            Uri = "https://tracker.example",
            Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 2 }
        }];
        _client.Setup(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == affected.Hash),
            -1, -1, -1, It.IsAny<CancellationToken>()))
            .Returns(async (TorrentInfo _, double _, long _, long? _, CancellationToken token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return true;
            });
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { InspectionBudget = TimeSpan.FromSeconds(1) };
        await Inspect(automation, default);
        var status = automation.GetStatus();
        status.Protection.Should().ContainSingle(d => d.TorrentHash == affected.Hash && d.NativeStopLimitRisk);
        status.Protection.Should().ContainSingle(d => d.TorrentHash == sibling.Hash && !d.NativeStopLimitRisk);
        var inspection = status.Inspections.Single();
        inspection.ConsecutiveFailures.Should().Be(1);
        inspection.LastError.Should().Contain("budget");
        inspection.LastSucceededAt.Should().BeNull();
        inspection.NextAttempt.Should().BeAfter(DateTimeOffset.UtcNow);
        automation.HasObservedFullInventory("one").Should().BeFalse();
        var cache = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, List<TorrentTracker> Trackers, bool? IsPrivate, long AddedOn)>>(automation, "_trackerInspections");
        cache.Keys.Should().Equal("one|sibling");
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("absence")]
    [InlineData("excluded")]
    public async Task IncompleteProtectionRiskRetiresOnlyFromAuthoritativeExactInventory(string change)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.State = "uploading"; torrent.Ratio = 0;
        torrent.RatioLimit = 1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        ClientConfig.Trackers = [new()
        {
            Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 2 },
            Uri = "https://tracker.example"
        }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        _client.Setup(c => c.SetShareLimitsAsync(It.IsAny<TorrentInfo>(), -1, -1, -1, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        automation.GetStatus().Protection.Should().ContainSingle(d => d.NativeStopLimitRisk);
        var next = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection");
        _client.SetupSequence(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Synthetic unavailable inventory"))
            .ReturnsAsync(() =>
            {
                if (change == "absence") return [];
                if (change == "replacement") torrent.AddedOn++;
                else torrent.Tags = TorrentTags.Ignored;
                return [torrent];
            });
        next.Clear();
        await Inspect(automation, default);
        automation.GetStatus().Protection.Should().ContainSingle(d => d.NativeStopLimitRisk);
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Synthetic unavailable tracker evidence on new inventory"));
        next.Clear();
        await Inspect(automation, default);
        automation.GetStatus().Protection.Should().BeEmpty("authoritative replacement, absence, or explicit exclusion retires the old risk, not a failed inventory");
        if (change == "replacement")
            automation.GetStatus().Inspections.Single().ConsecutiveFailures.Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProtectionWarning_PersistsUntilSafeLimitsAreObserved(bool accepted)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.State = "uploading"; torrent.Ratio = 0;
        torrent.RatioLimit = 1; torrent.SeedingTimeLimit = 60; torrent.InactiveSeedingTimeLimit = 30;
        ClientConfig.Trackers = [new() { Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 2 }, Uri = "https://tracker.example", }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        _client.Setup(c => c.SetShareLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), -1, -1, -1, It.IsAny<CancellationToken>())).ReturnsAsync(accepted);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter,
            _config, NullLogger<OperationalIssueMonitor>.Instance);
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        var issue = await _db.OperationalIssues.SingleOrDefaultAsync(i => i.Code == "automation.protection");
        if (accepted)
        {
            issue.Should().NotBeNull("an accepted request is not verified client state");
            automation.GetStatus().Protection.Should().ContainSingle().Which.NativeStopLimitRisk.Should().BeTrue();
        }
        issue.Should().NotBeNull();
        issue!.ResolvedAt.Should().BeNull();
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        await _db.Entry(issue).ReloadAsync();
        issue.ResolvedAt.Should().NotBeNull();
        automation.GetStatus().Protection.Should().ContainSingle().Which.State.Should().Be("protected",
            "verified safe native limits clear the warning, not the unmet HnR obligation");
    }

    [Theory]
    [InlineData("torrent-list-failed", false)]
    [InlineData("torrent-list-failed", true)]
    [InlineData("client-unavailable", false)]
    [InlineData("client-unavailable", true)]
    public async Task EmptyTorrentListing_ResolvesOldPreviewConnectionWarnings(string kind, bool newerFailure)
    {
        var code = "maintenance.preview." + kind;
        using var actual = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await actual.ReportAsync(new(code, "automation", "Older preview connection warning", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "OrphanScan,ErrorRecovery"));
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(RaceResolutionReporter(actual, code, newerFailure))
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance,
            services.GetRequiredService<IServiceScopeFactory>());
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.ErrorRecovery] });
        var row = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        row.ResolvedAt.HasValue.Should().Be(!newerFailure);
        if (newerFailure) row.Occurrences.Should().Be(2);
    }

    [Fact]
    public async Task DeadTrackerMessages_NeverDeleteDirectlyEvenWhenLegacyRemovalIsEnabled()
    {
        var torrent = AddTorrent();
        _config.ArrInstances["Radarr-Movies"] = new() { Category = "movies", Torrent = new() { SeedingMode = new() { RemoveDeadTrackers = true, RemoveTrackerWithMessage = ["unregistered torrent"] } } };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Msg = "unregistered torrent" }]);
        await _seeding.ApplyTrackerActionsForTorrentAsync(torrent);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Recovery_RequiresConfirmedCompletionAndContinuousFailure()
    {
        var torrent = AddTorrent(); var now = DateTimeOffset.UtcNow;
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, key, new RecoveryIncident { Stage = "requested", RequestedAt = now.AddMinutes(-61), Attempts = 1 });
        torrent.State = "error";
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, now);
        var state = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        state.Stage.Should().Be("unconfirmed");
        MaintenanceRecovery.CanRecycle(state, cfg, now.AddDays(3)).Should().BeFalse();
        MaintenancePersistence.Write(_db, key, new RecoveryIncident { Stage = "checking", RequestedAt = now.AddMinutes(-2), FullCheckObserved = true, DispatchConfirmed = true, CheckingAt = now.AddMinutes(-1), LastObserved = now.AddMinutes(-1), Attempts = 1 });
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, now);
        state = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        state.CompletedAt.Should().Be(now); state.Stage.Should().Be("recurring");
        for (var minute = 5; minute <= 1440; minute += 5)
            MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, now.AddMinutes(minute));
        MaintenanceRecovery.CanRecycle(MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery"), cfg, now.AddMinutes(1440)).Should().BeTrue();
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, now.AddMinutes(1500));
        MaintenanceRecovery.CanRecycle(MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery"), cfg, now.AddMinutes(1500)).Should().BeFalse();
    }

    [Theory]
    [InlineData(6, false, false)]
    [InlineData(20, false, false)]
    [InlineData(20, true, false)]
    [InlineData(20, false, true)]
    public async Task RecoveryCheckCompletionRequiresContiguousNativeObservations(int gapMinutes, bool freshCheck, bool completedBeforeGap)
    {
        var torrent = AddTorrent(); var cfg = ClientConfig.Maintenance.ErrorRecovery;
        cfg.Enabled = true; cfg.Outcome = "recycle"; cfg.SustainedFailureMinutes = 1; cfg.MaxRepairAttempts = 2;
        var start = DateTimeOffset.UtcNow.AddMinutes(-30);
        const string kind = "ErrorRecovery";
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:" + kind), new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Stage = "requested",
            RequestedAt = start,
            DispatchStartedAt = start,
            DispatchConfirmed = false,
            Attempts = 1
        });
        var firstCheck = start.AddMinutes(1);
        torrent.State = "checkingDL";
        MaintenanceRecovery.Observe(_db, torrent, kind, false, cfg, firstCheck);
        DateTimeOffset? completed = null;
        if (completedBeforeGap)
        {
            completed = firstCheck.AddMinutes(1);
            torrent.State = "error";
            MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, completed.Value);
        }
        var afterGap = (completed ?? firstCheck).AddMinutes(gapMinutes);
        if (freshCheck)
        {
            torrent.State = "checkingUP";
            MaintenanceRecovery.Observe(_db, torrent, kind, false, cfg, afterGap);
            MaintenanceRecovery.Read(_db, torrent, kind).CheckingAt.Should().Be(afterGap);
            afterGap = afterGap.AddMinutes(1);
        }
        torrent.State = "error";
        MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, afterGap);
        var state = MaintenanceRecovery.Read(_db, torrent, kind);
        var confirmed = completedBeforeGap || freshCheck || gapMinutes <= 6;
        state.CompletedAt.Should().Be(confirmed ? completed ?? afterGap : null);
        state.FullCheckObserved.Should().Be(confirmed);
        state.DispatchConfirmed.Should().BeTrue("the real check previously proved dispatch, even if completion is unknown");
        state.Attempts.Should().Be(1);
        MaintenanceRecovery.CanRecycle(state, cfg, afterGap).Should().BeFalse("the renewed failure still needs sustained evidence");
        MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, afterGap.AddMinutes(1));
        state = MaintenanceRecovery.Read(_db, torrent, kind);
        MaintenanceRecovery.CanRecycle(state, cfg, afterGap.AddMinutes(1)).Should().Be(confirmed);
        if (!confirmed)
        {
            state.Stage.Should().Be("requested"); state.CheckingAt.Should().BeNull();
            (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, kind, cfg, default)).Deferred.Should().BeTrue();
            _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Theory]
    [InlineData("malformed", false)]
    [InlineData("malformed", true)]
    [InlineData("", false)]
    [InlineData("valid-distinct", false)]
    public async Task LegacyRecoveryOnlyRetiresPositivelyDistinctEndpoint(string savedEndpoint, bool changedAddition)
    {
        var torrent = AddTorrent(); torrent.State = "error"; torrent.EndpointBinding = new string('A', 64);
        var sibling = AddTorrent("sibling", "sibling.mkv"); sibling.State = "error"; sibling.EndpointBinding = torrent.EndpointBinding;
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true;
        const string kind = "ErrorRecovery";
        var now = DateTimeOffset.UtcNow;
        var distinct = savedEndpoint == "valid-distinct";
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:" + kind);
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            AddedOn = changedAddition ? torrent.AddedOn - 1 : torrent.AddedOn,
            EndpointBinding = distinct ? new string('B', 64) : savedEndpoint,
            Stage = "requested",
            RequestedAt = now.AddMinutes(-1),
            Attempts = 1
        });
        var original = MaintenancePersistence.ReadRaw(_db, key);
        MaintenanceRecovery.Read(_db, torrent, kind).Stage.Should().Be(distinct ? "new" : "unconfirmed");
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var siblingResult = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, sibling, kind, cfg, default);
        siblingResult.Success.Should().Be(distinct);
        if (!distinct)
        {
            siblingResult.Deferred.Should().BeTrue(); siblingResult.VerificationIncomplete.Should().BeTrue();
            (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, kind, cfg, default)).Deferred.Should().BeTrue();
            MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, now);
            if (string.IsNullOrWhiteSpace(savedEndpoint)) MaintenanceRecovery.Read(_db, torrent, kind).Stage.Should().Be("unconfirmed");
            else
            {
                Action read = () => MaintenanceRecovery.Read(_db, torrent, kind);
                read.Should().Throw<InvalidDataException>("the normalized hold cannot supersede a malformed historical binding");
            }
        }
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), distinct ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "new")]
    [InlineData(true, "new")]
    [InlineData(false, "checked")]
    [InlineData(true, "checked")]
    public async Task RecoveryCannotIgnoreUnverifiedAlternateScopedKey(bool distinct, string? canonicalStage)
    {
        var torrent = AddTorrent(); torrent.State = "error"; torrent.EndpointBinding = new string('A', 64);
        var sibling = AddTorrent("sibling", "sibling.mkv"); sibling.State = "error"; sibling.EndpointBinding = torrent.EndpointBinding;
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true; cfg.MaxRepairAttempts = 2;
        const string kind = "ErrorRecovery";
        var savedEndpoint = distinct ? new string('B', 64) : "malformed-scope";
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + savedEndpoint + "|recovery:" + kind);
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            EndpointBinding = savedEndpoint,
            Stage = "requested",
            RequestedAt = now.AddMinutes(-1),
            Attempts = 1
        });
        var original = MaintenancePersistence.ReadRaw(_db, key);
        var canonicalKey = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + torrent.EndpointBinding + "|recovery:" + kind);
        if (canonicalStage != null)
        {
            var canonical = new RecoveryIncident { AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, Stage = canonicalStage, LastObserved = now.AddMinutes(-20) };
            if (canonicalStage == "checked")
            {
                canonical.Attempts = 1; canonical.RequestedAt = now.AddMinutes(-30); canonical.CheckingAt = now.AddMinutes(-29);
                canonical.CompletedAt = now.AddMinutes(-28); canonical.FullCheckObserved = true; canonical.DispatchConfirmed = true;
            }
            MaintenancePersistence.Write(_db, canonicalKey, canonical);
        }
        var canonicalOriginal = MaintenancePersistence.ReadRaw(_db, canonicalKey);
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        if (distinct) MaintenanceRecovery.Read(_db, torrent, kind).Stage.Should().Be(canonicalStage ?? "new");
        else
        {
            Action read = () => MaintenanceRecovery.Read(_db, torrent, kind);
            read.Should().Throw<InvalidDataException>();
            Action observe = () => MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, now);
            observe.Should().Throw<InvalidDataException>();
            await Assert.ThrowsAsync<InvalidDataException>(() => MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, kind, cfg, default));
        }
        var result = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, sibling, kind, cfg, default);
        result.Success.Should().Be(distinct);
        if (!distinct) { result.Deferred.Should().BeTrue(); result.VerificationIncomplete.Should().BeTrue(); }
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
        MaintenancePersistence.ReadRaw(_db, canonicalKey).Should().Be(canonicalOriginal);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), distinct ? Times.Once() : Times.Never());
        var explicitKey = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + savedEndpoint + "|recovery:ExplicitRecheck");
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({explicitKey}, {original})");
        var currentExplicitKey = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + torrent.EndpointBinding + "|recovery:ExplicitRecheck");
        if (canonicalOriginal != null) _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({currentExplicitKey}, {canonicalOriginal})");
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", [sibling], "recheck", now).Should().Be(distinct);
        MaintenancePersistence.ReadRaw(_db, explicitKey).Should().Be(original);
        MaintenancePersistence.ReadRaw(_db, currentExplicitKey).Should().Be(distinct ? null : canonicalOriginal);
    }

    [Theory]
    [InlineData("malformed", false)]
    [InlineData("malformed", true)]
    [InlineData("invalid-json", false)]
    [InlineData("null-json", true)]
    [InlineData("same", false)]
    [InlineData("distinct", false)]
    [InlineData("unbound", false)]
    [InlineData("blank", false)]
    public async Task RecoveryCanonicalDoesNotHideMalformedLegacyBinding(string binding, bool canonicalChecked)
    {
        var torrent = AddTorrent(); torrent.State = "error"; torrent.EndpointBinding = new string('A', 64);
        var sibling = AddTorrent("sibling", "sibling.mkv"); sibling.State = "error"; sibling.EndpointBinding = torrent.EndpointBinding;
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true; cfg.MaxRepairAttempts = 2;
        const string kind = "ErrorRecovery";
        var now = DateTimeOffset.UtcNow;
        var canonicalKey = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + torrent.EndpointBinding + "|recovery:" + kind);
        var legacyKey = MaintenancePersistence.Key("one", torrent.Hash, "recovery:" + kind);
        var stage = canonicalChecked ? "checked" : "new";
        var canonical = new RecoveryIncident { Stage = stage, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, LastObserved = now.AddMinutes(-20) };
        if (canonicalChecked)
        {
            canonical.Attempts = 1; canonical.RequestedAt = now.AddMinutes(-30); canonical.CheckingAt = now.AddMinutes(-29);
            canonical.CompletedAt = now.AddMinutes(-28); canonical.FullCheckObserved = true; canonical.DispatchConfirmed = true;
        }
        var savedEndpoint = binding switch
        {
            "malformed" => "not-a-native-endpoint",
            "same" => torrent.EndpointBinding,
            "distinct" => new string('B', 64),
            "blank" => " ",
            _ => null
        };
        MaintenancePersistence.Write(_db, canonicalKey, canonical);
        if (binding is "invalid-json" or "null-json")
        {
            var raw = binding == "invalid-json" ? "{" : "null";
            _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({legacyKey}, {raw})");
        }
        else MaintenancePersistence.Write(_db, legacyKey, new RecoveryIncident
        {
            Stage = "requested",
            AddedOn = torrent.AddedOn,
            EndpointBinding = savedEndpoint,
            RequestedAt = now.AddMinutes(-1),
            Attempts = 1
        });
        var original = MaintenancePersistence.ReadRaw(_db, canonicalKey);
        var historic = MaintenancePersistence.ReadRaw(_db, legacyKey);
        var malformed = binding is "malformed" or "invalid-json" or "null-json";
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        if (malformed)
        {
            Action read = () => MaintenanceRecovery.Read(_db, torrent, kind);
            read.Should().Throw<InvalidDataException>();
            Action observe = () => MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, now);
            observe.Should().Throw<InvalidDataException>();
            await Assert.ThrowsAsync<InvalidDataException>(() => MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, kind, cfg, default));
        }
        else MaintenanceRecovery.Read(_db, torrent, kind).Stage.Should().Be(stage);
        var siblingResult = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, sibling, kind, cfg, default);
        siblingResult.Success.Should().Be(!malformed);
        if (malformed) { siblingResult.Deferred.Should().BeTrue(); siblingResult.VerificationIncomplete.Should().BeTrue(); }
        MaintenancePersistence.ReadRaw(_db, canonicalKey).Should().Be(original);
        MaintenancePersistence.ReadRaw(_db, legacyKey).Should().Be(historic);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), malformed ? Times.Never() : Times.Once());
        var explicitCanonical = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + torrent.EndpointBinding + "|recovery:ExplicitRecheck");
        var explicitLegacy = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ExplicitRecheck");
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({explicitCanonical}, {original}), ({explicitLegacy}, {historic})");
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", [sibling], "recheck", now).Should().Be(!malformed);
        if (malformed) MaintenancePersistence.ReadRaw(_db, explicitCanonical).Should().Be(original);
        else if (binding == "distinct") MaintenancePersistence.ReadRaw(_db, explicitCanonical).Should().BeNull();
        else MaintenanceRecovery.Read(_db, torrent, "ExplicitRecheck").Stage.Should().Be("new");
        MaintenancePersistence.ReadRaw(_db, explicitLegacy).Should().Be(historic);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "{")]
    [InlineData(true, "null")]
    public async Task RecoveryDefersIfMalformedScopedEvidenceAppearsDuringFreshVerification(bool legacy, string? unreadable)
    {
        var torrent = AddTorrent(); torrent.State = "error"; torrent.EndpointBinding = new string('A', 64);
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true;
        const string kind = "ErrorRecovery";
        var canonicalKey = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + torrent.EndpointBinding + "|recovery:" + kind);
        var malformedKey = MaintenancePersistence.Key("one", torrent.Hash, legacy ? "recovery:" + kind : "endpoint:malformed-scope|recovery:" + kind);
        MaintenancePersistence.Write(_db, canonicalKey, new RecoveryIncident { Stage = "new", EndpointBinding = torrent.EndpointBinding, AddedOn = torrent.AddedOn });
        var original = MaintenancePersistence.ReadRaw(_db, canonicalKey);
        string? malformed = null;
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (unreadable != null) _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({malformedKey}, {unreadable})");
            else MaintenancePersistence.Write(_db, malformedKey, new RecoveryIncident
            {
                Stage = "requested",
                EndpointBinding = "malformed-scope",
                AddedOn = torrent.AddedOn,
                RequestedAt = DateTimeOffset.UtcNow,
                Attempts = 1
            });
            malformed = MaintenancePersistence.ReadRaw(_db, malformedKey);
            return torrent;
        });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await Assert.ThrowsAsync<InvalidDataException>(() => MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, kind, cfg, default));
        malformed.Should().NotBeNull();
        MaintenancePersistence.ReadRaw(_db, malformedKey).Should().Be(malformed);
        MaintenancePersistence.ReadRaw(_db, canonicalKey).Should().Be(original);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, true, null)]
    [InlineData(false, true, "{")]
    [InlineData(false, true, "null")]
    public async Task RecoveryStatusCannotPresentVerifiedCanonicalCheckWithMalformedAlternateScope(bool distinct, bool legacy, string? unreadable)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = new string('A', 64);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var now = DateTimeOffset.UtcNow;
        var currentKey = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + torrent.EndpointBinding + "|recovery:ErrorRecovery");
        var alternateEndpoint = distinct ? new string('B', 64) : "malformed-scope";
        var alternateKey = MaintenancePersistence.Key("one", torrent.Hash, legacy ? "recovery:ErrorRecovery" : "endpoint:" + alternateEndpoint + "|recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, currentKey, new RecoveryIncident
        {
            Stage = "checked",
            TorrentName = "current",
            EndpointBinding = torrent.EndpointBinding,
            AddedOn = torrent.AddedOn,
            RequestedAt = now.AddMinutes(-3),
            CheckingAt = now.AddMinutes(-2),
            CompletedAt = now.AddMinutes(-1),
            LastObserved = now,
            Attempts = 1,
            FullCheckObserved = true,
            DispatchConfirmed = true
        });
        if (unreadable != null) _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({alternateKey}, {unreadable})");
        else MaintenancePersistence.Write(_db, alternateKey, new RecoveryIncident
        {
            Stage = "requested",
            TorrentName = "alternate",
            EndpointBinding = alternateEndpoint,
            AddedOn = torrent.AddedOn,
            RequestedAt = now.AddMinutes(-1),
            Attempts = 1
        });
        var current = MaintenancePersistence.ReadRaw(_db, currentKey); var alternate = MaintenancePersistence.ReadRaw(_db, alternateKey);
        var status = automation.GetStatus();
        status.UnreadableEvidence.Count(e => e.Code == "automation.recovery" && e.Operation == MaintenanceOperation.ErrorRecovery).Should().Be(distinct ? 0 : 1);
        status.Recovery.Should().ContainSingle(r => r.TorrentName == "current" && r.RequiresAttention == distinct);
        status.Recovery.Count(r => r.Stage == "evidence-unavailable").Should().Be(distinct ? 0 : 1);
        status.Recovery.Should().NotContain(r => r.TorrentName == "alternate");
        MaintenancePersistence.ReadRaw(_db, currentKey).Should().Be(current);
        MaintenancePersistence.ReadRaw(_db, alternateKey).Should().Be(alternate);
    }

    [Fact]
    public void UnknownCurrentEndpointCannotRewriteMalformedLegacyRecovery()
    {
        var torrent = AddTorrent(); torrent.State = "error";
        var now = DateTimeOffset.UtcNow;
        const string kind = "ErrorRecovery";
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:" + kind);
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            EndpointBinding = "malformed",
            Stage = "requested",
            RequestedAt = now.AddMinutes(-1),
            Attempts = 1
        });
        var original = MaintenancePersistence.ReadRaw(_db, key);
        MaintenanceRecovery.Observe(_db, torrent, kind, true, ClientConfig.Maintenance.ErrorRecovery, now).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
        var explicitKey = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ExplicitRecheck");
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({explicitKey}, {original})");
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", [], "recheck", now).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, explicitKey).Should().Be(original);
    }

    [Theory]
    [InlineData("checkingResumeData", false, false)]
    [InlineData("checkingResumeData", true, false)]
    [InlineData("checkingResumeData", true, true)]
    [InlineData("unknown", true, true)]
    [InlineData("", true, true)]
    [InlineData("checkingUnexpected", true, false)]
    [InlineData("checkingUP", false, false)]
    [InlineData("CHECKINGdl", true, false)]
    public void RecoveryRequiresFullNativeDiskCheckAndKnownExit(string observed, bool accepted, bool previousCheck)
    {
        var torrent = AddTorrent(); var cfg = ClientConfig.Maintenance.ErrorRecovery;
        cfg.SustainedFailureMinutes = 1;
        var start = DateTimeOffset.UtcNow;
        const string kind = "ErrorRecovery";
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:" + kind), new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Stage = "requested",
            RequestedAt = start,
            DispatchStartedAt = start,
            DispatchConfirmed = accepted,
            Attempts = 1
        });
        if (previousCheck)
        {
            torrent.State = "checkingUP";
            MaintenanceRecovery.Observe(_db, torrent, kind, false, cfg, start.AddSeconds(1));
            MaintenanceRecovery.Read(_db, torrent, kind).CheckingAt.Should().NotBeNull();
        }
        torrent.State = observed;
        MaintenanceRecovery.Observe(_db, torrent, kind, false, cfg, start.AddSeconds(2));
        var nativeFullCheck = observed.Equals("checkingUP", StringComparison.OrdinalIgnoreCase) || observed.Equals("checkingDL", StringComparison.OrdinalIgnoreCase);
        var checking = MaintenanceRecovery.Read(_db, torrent, kind);
        checking.CompletedAt.Should().BeNull();
        checking.CheckingAt.HasValue.Should().Be(nativeFullCheck);
        checking.DispatchConfirmed.Should().Be(accepted || previousCheck || nativeFullCheck);
        torrent.State = "error";
        MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, start.AddMinutes(1));
        MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, start.AddMinutes(2));
        var failed = MaintenanceRecovery.Read(_db, torrent, kind);
        failed.CompletedAt.HasValue.Should().Be(nativeFullCheck);
        MaintenanceRecovery.CanRecycle(failed, cfg, start.AddMinutes(2)).Should().Be(nativeFullCheck);
        if (!nativeFullCheck)
        {
            torrent.State = "checkingDL";
            MaintenanceRecovery.Observe(_db, torrent, kind, false, cfg, start.AddMinutes(3));
            torrent.State = "uploading";
            MaintenanceRecovery.Observe(_db, torrent, kind, false, cfg, start.AddMinutes(4));
            MaintenanceRecovery.Read(_db, torrent, kind).CompletedAt.Should().Be(start.AddMinutes(4));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyUnprovenCheckingCannotAuthorizeRecycleOrRetry(bool timestamps)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true; cfg.Outcome = "recycle";
        var now = DateTimeOffset.UtcNow;
        const string kind = "ErrorRecovery";
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:" + kind);
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Stage = "recurring",
            RequestedAt = now.AddDays(-3),
            Attempts = 1,
            CheckingAt = timestamps ? now.AddDays(-3) : null,
            CompletedAt = timestamps ? now.AddDays(-2) : null,
            FailureSince = now.AddDays(-2),
            LastObserved = now.AddMinutes(-1)
        });
        var original = MaintenancePersistence.ReadRaw(_db, key);
        MaintenanceRecovery.CanRecycle(MaintenanceRecovery.Read(_db, torrent, kind), cfg, now).Should().BeFalse();
        (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, kind, cfg, default)).Deferred.Should().BeTrue();
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
        MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, now);
        var held = MaintenanceRecovery.Read(_db, torrent, kind);
        held.Attempts.Should().Be(1); held.Stage.Should().Be("unconfirmed");
        MaintenanceRecovery.CanRecycle(held, cfg, now).Should().BeFalse();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("RepairPaused", "pausedDL", false)]
    [InlineData("RepairPaused", "stoppedDL", true)]
    [InlineData("RepairPaused", "checkingResumeData", false)]
    [InlineData("RepairPaused", "unknown", false)]
    [InlineData("ErrorRecovery", "missingFiles", false)]
    [InlineData("ErrorRecovery", "error", false)]
    public async Task AutomationDoesNotResetUnresolvedRecoveryAsHealthy(string kind, string nativeState, bool recoverComplete)
    {
        var torrent = AddTorrent(); torrent.State = nativeState; torrent.Progress = 0.5; torrent.AmountLeft = 100;
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        cfg.States = ["custom-error"];
        cfg.HealthyResetMinutes = 2; cfg.RecheckTimeoutMinutes = 1;
        var clock = new AdjustableTimeProvider();
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:" + kind);
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Stage = "requested",
            RequestedAt = clock.Now.AddMinutes(-2),
            DispatchConfirmed = false,
            Attempts = 1
        });
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance) { Clock = clock };
        async Task Sweep()
        {
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
            await Inspect(automation, default);
            clock.Now = clock.Now.AddMinutes(1);
        }
        for (var n = 0; n < 5; n++) await Sweep();
        var held = MaintenanceRecovery.Read(_db, torrent, kind);
        held.Stage.Should().Be("unconfirmed"); held.HealthySince.Should().BeNull(); held.Attempts.Should().Be(1);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        torrent.State = recoverComplete ? "stoppedUP" : "downloading";
        if (recoverComplete) { torrent.Progress = 1; torrent.AmountLeft = 0; }
        for (var n = 0; n < 5; n++) await Sweep();
        MaintenanceRecovery.Read(_db, torrent, kind).Stage.Should().Be("new");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExactRecoveryEndpointContradictionCannotDispatchOrOverwrite(bool legacy)
    {
        var torrent = AddTorrent(); torrent.State = "error"; torrent.EndpointBinding = new string('A', 64);
        var sibling = AddTorrent("sibling", "sibling.mkv"); sibling.State = "error"; sibling.EndpointBinding = torrent.EndpointBinding;
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true;
        const string kind = "ErrorRecovery";
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, legacy ? "recovery:" + kind : "endpoint:" + torrent.EndpointBinding + "|recovery:" + kind);
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            EndpointBinding = new string('B', 64),
            Stage = "requested",
            RequestedAt = now.AddMinutes(-1),
            Attempts = 1
        });
        var original = MaintenancePersistence.ReadRaw(_db, key);
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        if (legacy)
        {
            MaintenanceRecovery.Read(_db, torrent, kind).Stage.Should().Be("new");
            (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, sibling, kind, cfg, default)).Success.Should().BeTrue();
        }
        else
        {
            Action read = () => MaintenanceRecovery.Read(_db, torrent, kind);
            read.Should().Throw<InvalidDataException>();
            Action observe = () => MaintenanceRecovery.Observe(_db, torrent, kind, true, cfg, now);
            observe.Should().Throw<InvalidDataException>();
            await Assert.ThrowsAsync<InvalidDataException>(() => MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, kind, cfg, default));
            var held = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, sibling, kind, cfg, default);
            held.Deferred.Should().BeTrue(); held.VerificationIncomplete.Should().BeTrue();
        }
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), legacy ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitExitRetainsContradictoryOrUnrelatedReceiptAndInspectsSibling(bool legacy)
    {
        var torrent = AddTorrent(); torrent.State = "uploading"; torrent.EndpointBinding = new string('A', 64);
        var sibling = AddTorrent("sibling", "sibling.mkv"); sibling.Category = "recheck"; sibling.State = "checkingUP"; sibling.EndpointBinding = torrent.EndpointBinding;
        const string kind = "ExplicitRecheck";
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, legacy ? "recovery:" + kind : "endpoint:" + torrent.EndpointBinding + "|recovery:" + kind);
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            EndpointBinding = new string('B', 64),
            Stage = "requested",
            RequestedAt = now.AddMinutes(-1),
            Attempts = 1
        });
        var siblingKey = MaintenancePersistence.Key("one", sibling.Hash, "endpoint:" + sibling.EndpointBinding + "|recovery:" + kind);
        MaintenancePersistence.Write(_db, siblingKey, new RecoveryIncident
        {
            AddedOn = sibling.AddedOn,
            EndpointBinding = sibling.EndpointBinding,
            Stage = "requested",
            RequestedAt = now.AddMinutes(-1),
            Attempts = 1
        });
        var original = MaintenancePersistence.ReadRaw(_db, key);
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", [torrent, sibling], "recheck", now).Should().Be(legacy);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
        MaintenanceRecovery.Read(_db, sibling, kind).Stage.Should().Be("checking");
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", [sibling], "recheck", now.AddSeconds(1)).Should().Be(legacy);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
        torrent.Category = "recheck";
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", [torrent, sibling], "recheck", now.AddSeconds(2)).Should().Be(legacy);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
    }

    [Fact]
    public void Recovery_UnconfirmedCompletionHasActionableReasonAndNoCleanupAuthorization()
    {
        var cfg = new ErrorRecoveryConfig { MaxRepairAttempts = 2, HealthyResetMinutes = 10 };
        var now = DateTimeOffset.UtcNow;
        var state = new RecoveryIncident { Stage = "unconfirmed", RequestedAt = now.AddHours(-2), Attempts = 1 };
        MaintenanceRecovery.DescribeRecovery(state, cfg, now).Should().Contain("No recheck completion was observed");
        MaintenanceRecovery.CanRecycle(state, cfg, now).Should().BeFalse();
        state.HealthySince = now;
        MaintenanceRecovery.DescribeRecovery(state, cfg, now).Should().Contain(now.AddMinutes(10).ToString("O"));
    }

    [Theory]
    [InlineData(-7, false)]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task RecoveryPreview_RequiresRecentNonFutureFailureObservation(int observationOffsetMinutes, bool eligible)
    {
        var torrent = AddTorrent();
        torrent.State = "error";
        var config = ClientConfig.Maintenance.ErrorRecovery;
        config.Enabled = true;
        config.Outcome = "recycle";
        var now = DateTimeOffset.UtcNow;
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery"),
            new RecoveryIncident
            {
                AddedOn = torrent.AddedOn,
                Stage = "recurring",
                Attempts = config.MaxRepairAttempts,
                FullCheckObserved = true,
                DispatchConfirmed = true,
                RequestedAt = now.AddDays(-2).AddMinutes(-2),
                CheckingAt = now.AddDays(-2).AddMinutes(-1),
                CompletedAt = now.AddDays(-2),
                FailureSince = now.AddDays(-2),
                LastObserved = now.AddMinutes(observationOffsetMinutes)
            });

        var plan = await Preview(MaintenanceOperation.ErrorRecovery);
        plan.Actions.Should().HaveCount(eligible ? 1 : 0);
        if (eligible) plan.Actions.Single().Kind.Should().Be(MaintenanceActionKind.RecycleContent);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    private readonly AdjustableTimeProvider _hnrClock = new();

    private void ObserveHnrThroughGrace(TorrentInfo torrent, List<TorrentTracker> trackers)
    {
        _seeding.GetProtectionDecisions(torrent, trackers, observe: true);
        for (var scan = 0; scan < 120; scan++)
        {
            _hnrClock.Now = _hnrClock.Now.AddSeconds(30);
            _seeding.GetProtectionDecisions(torrent, trackers, observe: true);
        }
    }

    [Fact]
    public void EveryApplicableTrackerCanBlockClearance()
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true;
        ClientConfig.Trackers = [new() { Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 1 }, Uri = "https://first.example",   Priority = 100 },
            new() { Uri = "https://second.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 }, Priority = 1 }];
        List<TorrentTracker> trackers = [new() { Url = "https://first.example/announce", Status = 2 }, new() { Url = "https://second.example/announce", Status = 2 }];
        ObserveHnrThroughGrace(torrent, trackers);
        _seeding.GetProtectionDecisions(torrent, trackers)
            .Should().Contain(d => d.State == "eligible").And.Contain(d => d.State == "protected");
    }

    [Fact]
    public void History_PreservesRetiredAndRemainingOperationIds()
    {
        File.WriteAllText(Path.Combine(_root, "maintenance-history.jsonl"), """
            {"runId":"historical","result":"success","operationResults":[{"clientInstanceId":"one","operation":8,"state":"ready"},{"clientInstanceId":"one","operation":9,"state":"ready"}]}
            """);
        using var coordinator = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var history = coordinator.GetHistory().Single();
        history.RunId.Should().Be("historical");
        ((int)history.OperationResults[0].Operation).Should().Be(8);
        Enum.IsDefined(history.OperationResults[0].Operation).Should().BeFalse();
        history.OperationResults[1].Operation.Should().Be(MaintenanceOperation.RecycleRetention);
        ((int)MaintenanceActionKind.RecycleContent).Should().Be(9);
        ((int)MaintenanceActionKind.DeleteExpiredRecycleItem).Should().Be(13);
    }

    [Fact]
    public async Task RemovedOperation_CannotBeRun()
    {
        await FluentActions.Awaiting(() => _maintenance.RunAsync(operations: [(MaintenanceOperation)8]))
            .Should().ThrowAsync<InvalidOperationException>();
        _registry.Verify(r => r.GetClient(It.IsAny<string>()), Times.Never);
    }

    private TorrentInfo AddTorrent(string hash = "abc", string filename = "movie.mkv")
    {
        var torrent = new TorrentInfo
        {
            Hash = hash,
            Name = filename,
            Category = "movies",
            Tags = "",
            SavePath = "/downloads",
            ContentPath = "/downloads/" + filename,
            ReportedDownloadPath = "",
            Size = 4,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            IsPrivate = false,
            AddedOn = 1,
            SeedingTime = 3600,
            LastActivity = 1,
            Ratio = 2,
            CompletePeers = 5,
            NumSeeds = 0,
            NumLeechs = 0,
            State = "pausedUP",
            ClientInstanceId = "one"
        };
        _torrents.Add(torrent);
        _files[hash] = [new() { Name = filename, Size = 4, Priority = 1, Progress = 1 }];
        File.WriteAllText(Path.Combine(_root, filename), "data");
        return torrent;
    }

    private async Task ObserveSustainedRegistrationRejection(TorrentInfo torrent, string url = "https://tracker.example/announce",
        string message = "unregistered torrent")
    {
        var maintenance = ClientConfig.Maintenance;
        torrent.EndpointBinding ??= RegistrationEndpointA;
        maintenance.ErrorRecovery.SustainedFailureMinutes = 2;
        var trackers = new List<TorrentTracker> { new() { Url = url, Status = 4, Msg = message } };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        var now = DateTimeOffset.UtcNow;
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, maintenance.Unregistered, now.AddMinutes(-3), default);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, maintenance.Unregistered, now, default);
    }

    private async Task<MaintenancePlan> Preview(MaintenanceOperation operation)
        => await _maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [operation] });

    private async Task<MaintenanceRunSummary> Apply(MaintenancePlan plan)
    {
        return await _maintenance.ApplyOnceAsync(plan.PlanId);
    }

    [Theory]
    [InlineData("https://example.org/announce", true)]
    [InlineData("https://TRACKER.example.org/announce", true)]
    [InlineData("https://notexample.org/announce", false)]
    [InlineData("https://example.org.evil.test/announce", false)]
    public async Task DeadTracker_HealthFailureNeverBypassesProtection(string url, bool allowed)
    {
        var torrent = AddTorrent();
        ClientConfig.CategorySeeding = new() { Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 10, MinimumSeedHours = (10) * 24.0 }, };
        var tracker = new TrackerConfig { Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 10, MinimumSeedHours = (10) * 24.0 }, Uri = "https://example.org", };
        ClientConfig.Trackers = [tracker];
        var trackers = new List<TorrentTracker> { new() { Url = url, Msg = "unregistered torrent" } };
        _client.Setup(c => c.GetTorrentTrackersAsync("abc", It.IsAny<CancellationToken>())).ReturnsAsync(trackers);

        _seeding.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        (await _seeding.HnrAllowsDeleteAsync(torrent, "cleanup")).Should().BeFalse();
        (await _seeding.IsTrackerDeadAsync(torrent, tracker)).Should().Be(allowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZeroBudgetOrphanPreviewVerifiesCursorAndFilesWithoutAdvancingOrMutating(bool corrupt)
    {
        var settings = ClientConfig.Maintenance;
        settings.Orphans.Enabled = true;
        settings.Orphans.MinimumAgeMinutes = 0;
        settings.Operations["OrphanScan"] = new() { Enabled = true, MaxActionsPerRun = 0 };
        var file = Path.Combine(_root, "z-independent.bin"); File.WriteAllText(file, "keep");
        var cursorKey = MaintenancePersistence.Key("one", "", "cursor:OrphanScan");
        if (corrupt)
            _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({cursorKey}, {"null"})");
        else MaintenancePersistence.Write(_db, cursorKey, new ScanCursor { Position = Path.Combine(_root, "a-previous.bin") });
        var original = MaintenancePersistence.ReadRaw(_db, cursorKey);
        const string code = "maintenance.preview.local-inspection-failed";
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new(code, "automation", "Older preview inspection failure", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "OrphanScan"));
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.OrphanScan] });
        plan.Actions.Should().BeEmpty(); plan.InspectionCursors.Should().BeEmpty();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.HasValue.Should().Be(!corrupt);
        var result = plan.OperationResults.Should().ContainSingle().Which;
        result.State.Should().Be(corrupt ? "blocked" : "ready");
        if (!corrupt) result.Examined.Should().BeGreaterThan(0, "zero mutations must still verify the physical files");
        (await maintenance.ApplyOnceAsync(plan.PlanId)).Applied.Should().Be(0);
        MaintenancePersistence.ReadRaw(_db, cursorKey).Should().Be(original);
        File.ReadAllText(file).Should().Be("keep");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalOrphanAliasPreview_HoldsSharedIdentityButDeletesIndependentFile(bool recycle)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        AddTorrent();
        var owned = Path.Combine(_root, "movie.mkv");
        var alias = Path.Combine(_root, "other-name.mkv");
        var independent = Path.Combine(_root, "independent.mkv");
        await CreateFixtureHardlinkAsync(owned, alias);
        File.WriteAllText(independent, "independent");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().ContainSingle().Which.Path.Should().Be(independent);
        (await Apply(plan)).Applied.Should().Be(1);
        File.Exists(independent).Should().BeFalse();
        File.ReadAllText(owned).Should().Be("data");
        File.ReadAllText(alias).Should().Be("data");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalOrphanAliasApply_RechecksNewOwnerAndDirectRemoval(bool recycle)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var alias = Path.Combine(_root, "alias.mkv");
        File.WriteAllText(alias, "data");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().ContainSingle().Which.Path.Should().Be(alias);
        var staleInventory = await _inventory.BuildAsync();
        AddTorrent();
        var owned = Path.Combine(_root, "movie.mkv");
        File.Delete(owned);
        await CreateFixtureHardlinkAsync(alias, owned);
        var reviewed = RecycleFileIdentity.ReadOrphan(alias, directory: false);
        var direct = recycle
            ? await _deletion.QuarantineFileAsync("one", alias, reviewedIdentity: reviewed)
            : await _deletion.DeleteOrphanFileAsync("one", alias, staleInventory, reviewedIdentity: reviewed);
        direct.Success.Should().BeFalse();
        File.Exists(alias).Should().BeTrue();
        // Recreate the preview identity before the second owner arrives, without changing its inode.
        _torrents.Clear();
        var freshPlan = await Preview(MaintenanceOperation.OrphanScan);
        freshPlan.Actions.Should().Contain(a => a.Path == alias);
        var late = AddTorrent("late", "unrelated.bin");
        late.ContentPath = "/downloads/movie.mkv";
        _files[late.Hash][0].Name = "movie.mkv";
        File.Delete(Path.Combine(_root, "unrelated.bin"));
        (await Apply(freshPlan)).Applied.Should().Be(0);
        File.ReadAllText(alias).Should().Be("data");
        File.ReadAllText(owned).Should().Be("data");
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task PhysicalOrphanAlias_UnknownFilesystemDoesNotProveIndependence(int? budget)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Requires a Linux filesystem without stable local ownership identity.");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Operations["OrphanScan"] = new() { Enabled = true, MaxActionsPerRun = budget };
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var path = Path.Combine(_root, "independent.mkv");
        File.WriteAllText(path, "keep");
        var inventory = new TorrentInventory();
        inventory.InspectedClients.Add("one");
        inventory.LocalPathReferences["/proc/version"] = [];
        var source = new Mock<ITorrentInventoryService>();
        source.Setup(s => s.CollectAsync(It.IsAny<IReadOnlyDictionary<string, InventoryRequirements>>(),
            It.IsAny<CancellationToken>(), It.IsAny<string?>())).ReturnsAsync(inventory);
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, source.Object, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance,
            _services.GetRequiredService<IServiceScopeFactory>());
        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.OrphanScan] });
        plan.Actions.Should().BeEmpty();
        plan.OperationResults.Single().State.Should().Be("blocked");
        var result = await _deletion.DeleteOrphanFileAsync("one", path, inventory,
            reviewedIdentity: RecycleFileIdentity.ReadOrphan(path, directory: false));
        result.Success.Should().BeFalse();
        File.ReadAllText(path).Should().Be("keep");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalOrphanBindAlias_PreservesRealAliasedPayloadAndExpectedDirectory(bool recycle)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace to test actual bind aliases.");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var source = Directory.CreateDirectory(Path.Combine(_root, "native")).FullName;
        var alias = Directory.CreateDirectory(Path.Combine(_root, "alias")).FullName;
        var empty = Directory.CreateDirectory(Path.Combine(source, "expected")).FullName;
        var torrent = AddTorrent(filename: "native/movie.mkv");
        torrent.ContentPath = "/downloads/native";
        _files[torrent.Hash].Add(new() { Index = 1, Name = "native/expected/missing.mkv", Size = 0, Priority = 0 });
        await FixtureMountAsync("mount", "--bind", source, alias);
        try
        {
            var aliasFile = Path.Combine(alias, "movie.mkv");
            var aliasDirectory = Path.Combine(alias, "expected");
            var inventory = await _inventory.BuildAsync();
            inventory.IsComplete.Should().BeTrue();
            var plan = await Preview(MaintenanceOperation.OrphanScan);
            plan.Actions.Should().NotContain(a => a.Path == aliasFile || a.Path == aliasDirectory);
            var fileIdentity = RecycleFileIdentity.ReadOrphan(aliasFile, directory: false);
            var result = recycle
                ? await _deletion.QuarantineFileAsync("one", aliasFile, reviewedIdentity: fileIdentity)
                : await _deletion.DeleteOrphanFileAsync("one", aliasFile, inventory, reviewedIdentity: fileIdentity);
            result.Success.Should().BeFalse();
            (await _deletion.DeleteEmptyOrphanDirectoryAsync("one", aliasDirectory, inventory,
                reviewedIdentity: RecycleFileIdentity.ReadOrphan(aliasDirectory, directory: true))).Success.Should().BeFalse();
            File.ReadAllText(Path.Combine(source, "movie.mkv")).Should().Be("data");
            Directory.Exists(empty).Should().BeTrue();
        }
        finally { await FixtureMountAsync("umount", alias); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalOrphanStatePaths_ProtectDurableApplicationEvidenceAndItsAliases(bool recycle)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        _config.Settings.SharedFileFilters = [new() { Name = "fixture", Source = "lists/deny.txt" }];
        var configPath = ConfigurationLoader.TestConfigPathOverride;
        ConfigurationLoader.TestConfigPathOverride = Path.Combine(_root, "fixture-config.toml");
        try
        {
            var protectedPaths = new[]
            {
                "torrentarr.db.stall-interruptions/client/receipt.pending", ".torrentarr-command-owners/owner",
                "workers/heartbeat.json", "data-protection-keys/key.xml", "cache/thumbnails/cache.jpg",
                "backups/torrentarr.db.20261225", "logs/host.log", "update-result.json", "torrentarr.db-journal",
                "fixture-config.toml", "fixture-config.toml.bak", "fixture-config.toml.rename-intent-lock",
                "fixture-config.toml.write-lock", "fixture-config.toml.publish-lock",
                $"update-result.json.new-{Guid.NewGuid():N}", $"update-result.json.{Guid.NewGuid():N}.tmp", "lists/deny.txt"
            }.Select(name => Path.Combine(_root, name)).ToList();
            foreach (var path in protectedPaths)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "fixture");
            }
            var alias = Path.Combine(_root, "aliased-filter-source");
            await CreateFixtureHardlinkAsync(protectedPaths[^1], alias);
            protectedPaths.Add(alias);
            var independent = Path.Combine(_root, "independent.bin");
            File.WriteAllText(independent, "independent");
            var plan = await Preview(MaintenanceOperation.OrphanScan);
            plan.Actions.Should().ContainSingle().Which.Path.Should().Be(independent);
            (await Apply(plan)).Applied.Should().Be(1);
            File.Exists(independent).Should().BeFalse();
            var reviewed = RecycleFileIdentity.ReadOrphan(alias, directory: false);
            var direct = recycle
                ? await _deletion.QuarantineFileAsync("one", alias, reviewedIdentity: reviewed)
                : await _deletion.DeleteOrphanFileAsync("one", alias, await _inventory.BuildAsync(), reviewedIdentity: reviewed);
            direct.Success.Should().BeFalse();
            foreach (var path in protectedPaths) File.ReadAllText(path).Should().Be("fixture");
        }
        finally { ConfigurationLoader.TestConfigPathOverride = configPath; }
    }

    [Fact]
    public void PhysicalOrphanInstallationArtifacts_ReserveExactGeneratedAndJournaledPaths()
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "installation")).FullName;
        var probe = Directory.CreateDirectory(Path.Combine(_root, "probe")).FullName;
        var previous = Directory.CreateDirectory(Path.Combine(_root, "previous")).FullName;
        var host = Path.Combine(install, "host-fixture");
        var worker = Path.Combine(install, "configured-worker-fixture");
        var oldWorker = Path.Combine(previous, "journaled-worker");
        var suffix = Guid.NewGuid().ToString("N");
        var executable = Path.Combine(probe, MediaValidationService.ProbeExecutableName);
        var version = Path.Combine(probe, MediaValidationService.ProbeVersionName);
        var protectedPaths = new[]
        {
            host, worker, host + ".update-lock", host + ".update-pending",
            host + ".new-" + suffix, host + ".bak-" + suffix, worker + ".new-" + suffix, worker + ".bak-" + suffix,
            host + ".update-pending.new-" + suffix, oldWorker, oldWorker + ".new-" + suffix, oldWorker + ".bak-" + suffix,
            Path.Combine(_root, "update-result.json.new-" + suffix), Path.Combine(_root, $"update-result.json.{suffix}.tmp"),
            executable, version, Path.Combine(probe, ".ffprobe-" + suffix + Path.GetExtension(executable)), version + "." + suffix + ".tmp"
        };
        var independent = new[]
        {
            Path.Combine(install, "unrelated.bin"), host + ".new-not-a-guid",
            oldWorker + ".bak-" + Guid.NewGuid().ToString("N"), Path.Combine(probe, ".ffprobe-unrelated")
        };
        foreach (var path in protectedPaths.Concat(independent)) File.WriteAllText(path, "fixture");
        File.WriteAllText(host + ".update-pending", JsonConvert.SerializeObject(new { WorkerPath = oldWorker, Suffix = suffix }));
        var reserved = ApplicationArtifactPaths.Update(host, worker, _root).Concat(ApplicationArtifactPaths.Probe(probe)).ToArray();
        reserved.Should().Contain(protectedPaths);
        var ownership = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, reserved);
        ownership.IsComplete.Should().BeTrue();
        foreach (var path in protectedPaths) ownership.CanRemove(path, directory: false).Should().BeFalse();
        foreach (var path in independent) ownership.CanRemove(path, directory: false).Should().BeTrue();
    }

    [Theory]
    [InlineData("configured")]
    [InlineData("release")]
    [InlineData("apphost")]
    [InlineData("dll")]
    public void PhysicalOrphanInstallationArtifacts_ReserveActiveInstallationWithoutUpdateState(string layout)
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "active-installation")).FullName;
        var host = Path.Combine(install, "host-fixture");
        var apphost = Path.Combine(install, OperatingSystem.IsWindows() ? "Torrentarr.Workers.exe" : "Torrentarr.Workers");
        var dll = Path.Combine(install, "Torrentarr.Workers.dll");
        var release = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 when OperatingSystem.IsLinux() => "linux-arm64",
            System.Runtime.InteropServices.Architecture.Arm64 => "osx-arm64",
            _ when OperatingSystem.IsWindows() => "windows-x64.exe",
            _ when OperatingSystem.IsMacOS() => "osx-x64",
            _ => "linux-x64"
        };
        var worker = layout switch
        {
            "configured" => Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "configured")).FullName, "custom-worker"),
            "release" => Path.Combine(install, $"torrentarr-workers-{release}"),
            "apphost" => apphost,
            _ => dll
        };
        var independent = Path.Combine(install, "not-an-install-artifact.bin");
        foreach (var path in new[] { host, worker, independent }) File.WriteAllText(path, "fixture");
        if (layout == "apphost") File.WriteAllText(dll, "fixture");
        var reserved = ApplicationArtifactPaths.Update(host, layout == "configured" ? worker : null, _root).ToArray();
        reserved.Should().Contain(new[] { host, worker });
        if (layout == "apphost") reserved.Should().Contain(dll);
        var ownership = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, reserved);
        ownership.IsComplete.Should().BeTrue();
        ownership.CanRemove(host, directory: false).Should().BeFalse();
        ownership.CanRemove(worker, directory: false).Should().BeFalse();
        ownership.CanRemove(independent, directory: false).Should().BeTrue();
    }

    [Fact]
    public void PhysicalOrphanInstallationArtifacts_ReserveSourceWorkerWithoutBlanketDirectories()
    {
        var hostDirectory = Directory.CreateDirectory(Path.Combine(_root, "src", "Torrentarr.Host", "bin", "Release", "net10.0")).FullName;
        var workerDirectory = Directory.CreateDirectory(Path.Combine(_root, "src", "Torrentarr.Workers", "bin", "Release", "net10.0")).FullName;
        var host = Path.Combine(hostDirectory, "host-fixture");
        var worker = Path.Combine(workerDirectory, "Torrentarr.Workers.dll");
        var unrelated = Path.Combine(workerDirectory, "unrelated.bin");
        var apphost = Path.Combine(hostDirectory, OperatingSystem.IsWindows() ? "Torrentarr.Workers.exe" : "Torrentarr.Workers");
        foreach (var path in new[] { host, worker, unrelated, apphost, Path.Combine(hostDirectory, "Torrentarr.Workers.runtimeconfig.json") })
            File.WriteAllText(path, "fixture");

        var reserved = ApplicationArtifactPaths.Update(host, null, _root).ToArray();
        reserved.Should().Contain(new[] { host, worker });
        var ownership = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, reserved);
        ownership.IsComplete.Should().BeTrue();
        ownership.CanRemove(worker, directory: false).Should().BeFalse();
        ownership.CanRemove(unrelated, directory: false).Should().BeTrue();

        var invalidWorker = ApplicationArtifactPaths.Update(host, workerDirectory, _root).ToArray();
        invalidWorker.Should().NotContain(workerDirectory);
    }

    [Fact]
    public void PhysicalOrphanInstallationArtifacts_ReserveManagedApplicationWithoutSystemRuntime()
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "managed-installation")).FullName;
        var runtime = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "runtime")).FullName,
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var entry = Path.Combine(install, "Torrentarr.Host.dll");
        var worker = Path.Combine(install, "Torrentarr.Workers.dll");
        var protectedPaths = new[] { entry, worker, Path.ChangeExtension(entry, ".deps.json"),
            Path.ChangeExtension(entry, ".runtimeconfig.json"), Path.ChangeExtension(worker, ".deps.json"),
            Path.ChangeExtension(worker, ".runtimeconfig.json") };
        var unrelated = Path.Combine(install, "unrelated.bin");
        foreach (var path in protectedPaths.Concat(new[] { runtime, unrelated })) File.WriteAllText(path, "fixture");
        foreach (var assembly in new[] { entry, worker })
            File.WriteAllText(Path.ChangeExtension(assembly, ".deps.json"),
                """{"runtimeTarget":{"name":"target"},"targets":{"target":{}}}""");

        var reserved = ApplicationArtifactPaths.Update(runtime, null, _root, entry, install).ToArray();
        reserved.Should().Contain(protectedPaths);
        reserved.Should().NotContain(runtime);
        var ownership = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, reserved);
        ownership.IsComplete.Should().BeTrue();
        foreach (var path in protectedPaths) ownership.CanRemove(path, directory: false).Should().BeFalse();
        ownership.CanRemove(runtime, directory: false).Should().BeTrue();
        ownership.CanRemove(unrelated, directory: false).Should().BeTrue();
    }

    [Fact]
    public void PhysicalOrphanInstallationArtifacts_ReserveDependencyManifestAssetsWithoutSiblingFiles()
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "managed-dependencies")).FullName;
        var entry = Path.Combine(install, "Torrentarr.Host.dll");
        var worker = Path.Combine(install, "Torrentarr.Workers.dll");
        var hostManifest = Path.ChangeExtension(entry, ".deps.json");
        var workerManifest = Path.ChangeExtension(worker, ".deps.json");
        var dependency = Path.Combine(install, "Torrentarr.Infrastructure.dll");
        var workerDependency = Path.Combine(install, "WorkerDependency.dll");
        var native = Path.Combine(install, "runtimes", "linux-x64", "native", "fixture.so");
        var flattenedNative = Path.Combine(install, "flattened.so");
        var resource = Path.Combine(install, "fr", "Fixture.resources.dll");
        var unrelated = Path.Combine(install, "unrelated.dll");
        foreach (var path in new[] { entry, worker, dependency, workerDependency, native, flattenedNative, resource, unrelated })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "fixture");
        }
        File.WriteAllText(hostManifest, """
            {"runtimeTarget":{"name":".NETCoreApp,Version=v10.0"},"targets":{".NETCoreApp,Version=v10.0":{
              "Host/1":{"runtime":{"Torrentarr.Host.dll":{},"lib/net10.0/Torrentarr.Infrastructure.dll":{}},
                "runtimeTargets":{"runtimes/linux-x64/native/fixture.so":{"rid":"linux-x64","assetType":"native"},
                    "runtimes/linux-x64/native/flattened.so":{"rid":"linux-x64","assetType":"native"}},
                "resources":{"lib/net10.0/fr/Fixture.resources.dll":{"locale":"fr"}}}
            }}}
            """);
        File.WriteAllText(workerManifest, """
            {"runtimeTarget":{"name":".NETCoreApp,Version=v10.0"},"targets":{".NETCoreApp,Version=v10.0":{
              "Worker/1":{"runtime":{"Torrentarr.Workers.dll":{},"lib/net10.0/WorkerDependency.dll":{}}}
            }}}
            """);

        var reserved = ApplicationArtifactPaths.Update(entry, null, _root, entry, install).ToArray();
        var protectedPaths = new[] { entry, worker, hostManifest, workerManifest, dependency, workerDependency, native, flattenedNative, resource };
        reserved.Should().Contain(protectedPaths);
        var ownership = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, reserved);
        ownership.IsComplete.Should().BeTrue();
        foreach (var path in protectedPaths) ownership.CanRemove(path, directory: false).Should().BeFalse();
        ownership.CanRemove(unrelated, directory: false).Should().BeTrue();
    }

    [Theory]
    [InlineData("{\"runtimeTarget\":{\"name\":\"target\"},\"targets\":{}}")]
    [InlineData("{\"runtimeTarget\":{\"name\":\"target\"},\"targets\":{\"target\":{\"App/1\":{\"runtime\":{\"../outside.dll\":{}}}}}}")]
    [InlineData("{\"runtimeTarget\":{\"name\":\"target\"},\"targets\":{\"target\":{},\"target\":{}}}")]
    public void PhysicalOrphanInstallationArtifacts_InvalidDependencyManifestCannotAuthorizeCleanup(string manifest)
    {
        var entry = Path.Combine(_root, "Torrentarr.Host.dll");
        File.WriteAllText(entry, "fixture");
        File.WriteAllText(Path.ChangeExtension(entry, ".deps.json"), manifest);
        var read = () => ApplicationArtifactPaths.Update(entry, null, _root, entry, _root).ToArray();
        read.Should().Throw<IOException>();
    }

    [SkippableFact]
    public void PhysicalOrphanInstallationArtifacts_ReserveLinkedWorkerExecutableTarget()
    {
        Skip.If(OperatingSystem.IsWindows(), "Requires POSIX symbolic link creation.");
        var host = Path.Combine(_root, "host-fixture");
        var worker = Path.Combine(_root, "linked-worker");
        var actualDirectory = Directory.CreateDirectory(Path.Combine(_root, "actual-worker-directory")).FullName;
        var target = Path.Combine(actualDirectory, "actual-worker");
        var assembly = Path.Combine(actualDirectory, "Torrentarr.Workers.dll");
        var dependency = Path.Combine(actualDirectory, "WorkerDependency.dll");
        var manifest = Path.ChangeExtension(assembly, ".deps.json");
        foreach (var path in new[] { host, target, assembly, dependency }) File.WriteAllText(path, "fixture");
        File.WriteAllText(manifest,
            """{"runtimeTarget":{"name":"target"},"targets":{"target":{"Worker/1":{"runtime":{"WorkerDependency.dll":{}}}}}}""");
        File.CreateSymbolicLink(worker, target);

        var reserved = ApplicationArtifactPaths.Update(host, worker, _root).ToArray();
        reserved.Should().Contain(new[] { host, target, assembly, manifest, dependency });
        var ownership = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, reserved);
        ownership.IsComplete.Should().BeTrue();
        ownership.CanRemove(target, directory: false).Should().BeFalse();
        ownership.CanRemove(dependency, directory: false).Should().BeFalse();
        var runtime = Path.Combine(_root, "dotnet");
        var runtimeLink = Path.Combine(_root, "runtime-link");
        File.WriteAllText(runtime, "fixture");
        File.CreateSymbolicLink(runtimeLink, runtime);
        ApplicationArtifactPaths.Update(host, runtimeLink, _root).Should().NotContain(runtime);
    }

    [SkippableFact]
    public void PhysicalOrphanInstallationArtifacts_LinkedProbeReservesItsActualExecutable()
    {
        Skip.If(OperatingSystem.IsWindows(), "Requires POSIX symbolic link creation.");
        var probe = Directory.CreateDirectory(Path.Combine(_root, "probe")).FullName;
        var target = Path.Combine(_root, "system-probe-fixture");
        File.WriteAllText(target, "fixture");
        File.CreateSymbolicLink(Path.Combine(probe, MediaValidationService.ProbeExecutableName), target);
        var reserved = ApplicationArtifactPaths.Probe(probe).ToArray();
        reserved.Should().Contain(target);
        var ownership = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, reserved);
        ownership.IsComplete.Should().BeTrue();
        ownership.CanRemove(target, directory: false).Should().BeFalse();
    }

    [Fact]
    public void PhysicalOrphanInstallationArtifacts_InvalidUpdateJournalCannotAuthorizeCleanup()
    {
        var host = Path.Combine(_root, "host-fixture");
        File.WriteAllText(host + ".update-pending", "{}");
        var read = () => ApplicationArtifactPaths.Update(host, null, _root).ToArray();
        read.Should().Throw<IOException>();
        File.Exists(host + ".update-pending").Should().BeTrue();
    }

    [SkippableTheory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "tmpfs")]
    [InlineData(true, "ramfs")]
    public async Task PhysicalOrphanBindAlias_ProtectsEntireReservedDirectory(bool nested, string? filesystem)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace to test actual bind aliases.");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var reserved = Directory.CreateDirectory(Path.Combine(_root, "workers")).FullName;
        var source = nested ? Directory.CreateDirectory(Path.Combine(reserved, "client")).FullName : reserved;
        var alias = Directory.CreateDirectory(Path.Combine(_root, "alias")).FullName;
        if (filesystem == "tmpfs") await FixtureMountAsync("mount", "-t", filesystem, "-o", "size=1m", "none", source);
        else if (filesystem != null) await FixtureMountAsync("mount", "-t", filesystem, "none", source);
        try
        {
            File.WriteAllText(Path.Combine(source, "heartbeat.json"), "fixture");
            await FixtureMountAsync("mount", "--bind", source, alias);
            try
            {
                FreeSpaceService.StorageIdentity(alias).Should().Be(FreeSpaceService.StorageIdentity(source));
                FreeSpaceService.StorageIdentity(alias, distinguishMounts: true).Should()
                    .NotBe(FreeSpaceService.StorageIdentity(source, distinguishMounts: true));
                var aliasedPath = Path.Combine(alias, "heartbeat.json");
                RecycleFileIdentity.ReadIndependentFile(aliasedPath).Should()
                    .Be(RecycleFileIdentity.ReadIndependentFile(Path.Combine(source, "heartbeat.json")));
                (await Preview(MaintenanceOperation.OrphanScan)).Actions.Should().BeEmpty();
                (await _deletion.QuarantineFileAsync("one", aliasedPath)).Success.Should().BeFalse();
                File.ReadAllText(Path.Combine(source, "heartbeat.json")).Should().Be("fixture");
            }
            finally { await FixtureMountAsync("umount", alias); }
        }
        finally { if (filesystem != null) await FixtureMountAsync("umount", source); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalOrphanBindAlias_ProtectsMissingReservedPath(bool nested)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace to test actual bind aliases.");
        var source = Directory.CreateDirectory(Path.Combine(_root, "pending-recycle")).FullName;
        var alias = Directory.CreateDirectory(Path.Combine(_root, "alias")).FullName;
        await FixtureMountAsync("mount", "--bind", source, alias);
        try
        {
            var relative = nested ? Path.Combine("missing", "reserved.bin") : "reserved.bin";
            var reserved = Path.Combine(source, relative);
            var candidate = Path.Combine(alias, relative);
            var snapshot = new OrphanOwnershipIndex.ReservationSnapshot();
            // Exercise the initial physical ownership inspection and a reused missing-path observation.
            for (var pass = 0; pass < 2; pass++)
            {
                var index = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, [reserved], snapshot: snapshot);
                index.IsComplete.Should().BeTrue();
                index.CanRemove(candidate, directory: false, allowMissing: true).Should().BeFalse();
                index.CanRemove(Path.Combine(candidate, "child.bin"), directory: false, allowMissing: true).Should().BeFalse();
                index.CanRemove(Path.GetDirectoryName(candidate)!, directory: true, allowMissing: true).Should().BeFalse();
                index.CanRemove(Path.Combine(Path.GetDirectoryName(candidate)!, "unrelated.bin"), directory: false, allowMissing: true).Should().BeTrue();
            }
            // Omitting the exact reservation (as the staging caller does for its own receipt) allows the verified missing destination.
            var own = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, [], snapshot: snapshot);
            own.CanRemove(candidate, directory: false, allowMissing: true).Should().BeTrue();
        }
        finally { await FixtureMountAsync("umount", alias); }
    }

    [Fact]
    public async Task PhysicalOrphanQuarantine_DirectCallRequiresEnabledScanAndRecycle()
    {
        var path = Path.Combine(_root, "keep.bin");
        File.WriteAllText(path, "keep");
        (await _deletion.QuarantineFileAsync("one", path)).Success.Should().BeFalse();
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        (await _deletion.QuarantineFileAsync("one", path)).Success.Should().BeFalse();
        File.ReadAllText(path).Should().Be("keep");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhysicalOrphanRecycleCopy_RechecksNewOwnerBeforeUnlink(bool lateOwner)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace with disposable mounts.");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var source = Path.Combine(_root, "orphan.bin");
        File.WriteAllText(source, "data");
        var destination = Directory.CreateDirectory(Path.Combine(_root, "recycle-fallback")).FullName;
        ClientConfig.Maintenance.RecycleBin.Path = destination;
        await FixtureMountAsync("mount", "-t", "tmpfs", "-o", "size=1m", "none", destination);
        try
        {
            var reads = 0;
            _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    if (++reads == 3 && lateOwner)
                    {
                        var late = AddTorrent("late", "unrelated.bin");
                        late.ContentPath = "/downloads/orphan.bin";
                        _files[late.Hash][0].Name = "orphan.bin";
                        File.Delete(Path.Combine(_root, "unrelated.bin"));
                    }
                    return JsonConvert.DeserializeObject<List<TorrentInfo>>(JsonConvert.SerializeObject(_torrents))!;
                });
            var result = await _deletion.QuarantineFileAsync("one", source,
                reviewedIdentity: RecycleFileIdentity.ReadOrphan(source, directory: false));
            result.Success.Should().Be(!lateOwner);
            result.Deferred.Should().Be(lateOwner);
            reads.Should().BeGreaterThanOrEqualTo(4);
            if (lateOwner)
            {
                File.ReadAllText(source).Should().Be("data");
                Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).Should().BeEmpty();
            }
            else
            {
                File.Exists(source).Should().BeFalse();
                var moved = Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).Should().ContainSingle().Subject;
                File.ReadAllText(moved).Should().Be("data");
                _deletion.InspectRecycleEntries("one").Should().ContainSingle().Which.State.Should().Be("committed");
            }
        }
        finally { await FixtureMountAsync("umount", destination); }
    }

    [SkippableFact]
    public async Task RecycleCrossMountDoesNotOpenPartialAfterLateDestinationReservation()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace with disposable mounts.");
        var torrent = AddTorrent();
        var source = Path.Combine(_root, "movie.mkv");
        var root = Directory.CreateDirectory(Path.Combine(_root, "recycle-fallback")).FullName;
        ClientConfig.Maintenance.RecycleBin.Path = root;
        await FixtureMountAsync("mount", "-t", "tmpfs", "-o", "size=1m", "none", root);
        try
        {
            var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
            var reservation = new RecycleEntry(RecycleLedger.Key("other", root), "other", "original", root,
                DateTimeOffset.UtcNow.AddDays(-40), "committed")
            { StorageRoot = _root };
            var actual = new PathMappingService();
            var paths = new Mock<IPathMappingService>();
            var injected = false;
            var partialObserved = false;
            paths.Setup(p => p.Resolve(It.IsAny<string>(), It.IsAny<IReadOnlyList<PathMappingConfig>>()))
                .Returns((string path, IReadOnlyList<PathMappingConfig> mappings) => actual.Resolve(path, mappings));
            paths.Setup(p => p.IsSafeDescendant(It.IsAny<string>(), It.IsAny<string>()))
                .Returns((string path, string parent) => actual.IsSafeDescendant(path, parent));
            paths.Setup(p => p.ValidateLocalPath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
                .Returns((string path, string parent, bool requireFile) =>
                {
                    if (injected && Directory.EnumerateFiles(root, "*.partial", SearchOption.AllDirectories).Any())
                        partialObserved = true;
                    if (!injected && ledger.Read().Any(entry => entry.State == "preparing" && entry.Destination == path))
                    {
                        // This callback is the final path validation after the normal destination reservation check.
                        ledger.Write(reservation);
                        injected = true;
                    }
                    return actual.ValidateLocalPath(path, parent, requireFile);
                });
            var deletion = new SafeDeletionService(_registry.Object, _inventory, paths.Object, _config,
                NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
            var result = await deletion.RemoveTorrentAsync("one", torrent.Hash, true);
            injected.Should().BeTrue();
            result.Success.Should().BeFalse();
            partialObserved.Should().BeFalse("the actual partial open needs a fresh reservation check");
            File.ReadAllText(source).Should().Be("data");
            Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Should().BeEmpty();
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            ledger.Read().Should().ContainSingle(entry => entry.Key == reservation.Key && entry.State == "committed");
        }
        finally { await FixtureMountAsync("umount", root); }
    }

    [SkippableTheory]
    [InlineData("replace-and-reject")]
    [InlineData("replace-before-publish")]
    [InlineData("new-owner")]
    [InlineData("normal")]
    public async Task PhysicalOrphanRecycleCopyNeverPublishesOrDeletesAReplacedOrReservedPartial(string scenario)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace with disposable mounts.");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var source = Path.Combine(_root, "orphan.bin");
        File.WriteAllText(source, "data");
        var root = Directory.CreateDirectory(Path.Combine(_root, "recycle-fallback")).FullName;
        ClientConfig.Maintenance.RecycleBin.Path = root;
        await FixtureMountAsync("mount", "-t", "tmpfs", "-o", "size=1m", "none", root);
        try
        {
            var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
            string? partial = null, movedAside = null;
            _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    if (partial == null && Directory.EnumerateFiles(root, "*.partial", SearchOption.AllDirectories).SingleOrDefault() is { } path)
                    {
                        partial = path;
                        if (scenario.StartsWith("replace", StringComparison.Ordinal))
                        {
                            movedAside = path + ".original";
                            File.Move(path, movedAside);
                            File.WriteAllText(path, "swap");
                            if (scenario == "replace-and-reject")
                            {
                                var late = AddTorrent("late", "unrelated.bin");
                                late.ContentPath = "/downloads/orphan.bin";
                                _files[late.Hash][0].Name = "orphan.bin";
                                File.Delete(Path.Combine(_root, "unrelated.bin"));
                            }
                        }
                        if (scenario == "new-owner")
                            ledger.Write(new(RecycleLedger.Key("other", path), "other", "original", path,
                                DateTimeOffset.UtcNow.AddDays(-40), "committed")
                            { StorageRoot = root });
                    }
                    return JsonConvert.DeserializeObject<List<TorrentInfo>>(JsonConvert.SerializeObject(_torrents))!;
                });
            SafeDeletionResult? result = null;
            try { result = await _deletion.QuarantineFileAsync("one", source); }
            catch (IOException) when (scenario != "normal") { }
            partial.Should().NotBeNull();
            var entry = ledger.Read().Single(row => row.ClientInstanceId == "one");
            if (scenario == "normal")
            {
                result!.Success.Should().BeTrue();
                File.Exists(source).Should().BeFalse();
                File.Exists(partial).Should().BeFalse();
                File.ReadAllText(entry.Destination).Should().Be("data");
                entry.State.Should().Be("committed");
            }
            else
            {
                result?.Success.Should().BeFalse();
                File.ReadAllText(source).Should().Be("data");
                File.Exists(entry.Destination).Should().BeFalse();
                File.ReadAllText(partial!).Should().Be(scenario == "new-owner" ? "data" : "swap");
                if (movedAside != null) File.ReadAllText(movedAside).Should().Be("data");
            }
        }
        finally { await FixtureMountAsync("umount", root); }
    }

    [SkippableFact]
    public void RecycleOpenedFileIdentityMatchesPathAndSurvivesRenameAndReplacement()
    {
        Skip.IfNot(RecycleFileIdentity.IsSupported, "Requires native object identity.");
        var path = Path.Combine(_root, "opened.partial");
        var moved = Path.Combine(_root, "renamed.partial");
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        output.WriteByte(42);
        output.Flush();
        var identity = RecycleFileIdentity.ReadBackupIdentity(output.SafeFileHandle);
        identity.Should().NotBeNullOrEmpty();
        RecycleFileIdentity.ReadBackupIdentity(path, directory: false).Should().Be(identity);
        File.Move(path, moved);
        File.WriteAllText(path, "replacement");
        RecycleFileIdentity.ReadBackupIdentity(output.SafeFileHandle).Should().Be(identity);
        RecycleFileIdentity.ReadBackupIdentity(moved, directory: false).Should().Be(identity);
        RecycleFileIdentity.ReadBackupIdentity(path, directory: false).Should().NotBe(identity);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecycleCrossMountPrivateCopyStillCommitsOrRestoresAfterNativeRemoval(bool reject)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace with disposable mounts.");
        var torrent = AddTorrent();
        var source = Path.Combine(_root, "movie.mkv");
        var root = Directory.CreateDirectory(Path.Combine(_root, "recycle-fallback")).FullName;
        ClientConfig.Maintenance.RecycleBin.Path = root;
        await FixtureMountAsync("mount", "-t", "tmpfs", "-o", "size=1m", "none", root);
        try
        {
            _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(!reject);
            var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
            result.Success.Should().Be(!reject, result.Error);
            var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
            var entry = ledger.Read().Should().ContainSingle().Subject;
            if (reject)
            {
                entry.State.Should().Be("restored");
                File.ReadAllText(source).Should().Be("data");
                File.Exists(entry.Destination).Should().BeFalse();
            }
            else
            {
                entry.State.Should().Be("committed");
                File.Exists(source).Should().BeFalse();
                File.ReadAllText(entry.Destination).Should().Be("data");
            }
            Directory.EnumerateFiles(_root, "*.partial", SearchOption.AllDirectories).Should().BeEmpty();
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        }
        finally { await FixtureMountAsync("umount", root); }
    }

    [SkippableFact]
    public async Task RecycleCrossMountRechecksSourceAfterActualPartialReservationScan()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace with disposable mounts.");
        var torrent = AddTorrent();
        var source = Path.Combine(_root, "movie.mkv");
        var original = Path.Combine(_root, "original.mkv");
        var root = Directory.CreateDirectory(Path.Combine(_root, "recycle-fallback")).FullName;
        ClientConfig.Maintenance.RecycleBin.Path = root;
        await FixtureMountAsync("mount", "-t", "tmpfs", "-o", "size=1m", "none", root);
        try
        {
            var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
            var absent = Path.Combine(root, "retired.mkv");
            var retired = new RecycleEntry(RecycleLedger.Key("other", absent), "other", "old-original", absent,
                DateTimeOffset.UtcNow.AddDays(-40), "purged")
            { StorageRoot = root };
            ledger.Write(retired);
            var originalEvidence = MaintenancePersistence.ReadRaw(_db, retired.Key);
            var modified = File.GetLastWriteTimeUtc(source);
            var actual = new PathMappingService();
            var paths = new Mock<IPathMappingService>();
            var postCopyInspections = 0;
            paths.Setup(p => p.Resolve(It.IsAny<string>(), It.IsAny<IReadOnlyList<PathMappingConfig>>()))
                .Returns((string path, IReadOnlyList<PathMappingConfig> mappings) => actual.Resolve(path, mappings));
            paths.Setup(p => p.IsSafeDescendant(It.IsAny<string>(), It.IsAny<string>()))
                .Returns((string path, string parent) => actual.IsSafeDescendant(path, parent));
            paths.Setup(p => p.ValidateLocalPath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
                .Returns((string path, string parent, bool requireFile) =>
                {
                    if (path == absent && Directory.EnumerateFiles(root, "*.partial", SearchOption.AllDirectories)
                        .Any(file => new FileInfo(file).Length == 4) && ++postCopyInspections == 2)
                    {
                        // First retired-path proof is VerifyMove's destination guard; the second is
                        // the actual partial reservation scan, after the previous source proof.
                        File.Move(source, original);
                        File.WriteAllText(source, "swap");
                        File.SetLastWriteTimeUtc(source, modified);
                    }
                    return actual.ValidateLocalPath(path, parent, requireFile);
                });
            var deletion = new SafeDeletionService(_registry.Object, _inventory, paths.Object, _config,
                NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
            var result = await deletion.RemoveTorrentAsync("one", torrent.Hash, true);
            postCopyInspections.Should().BeGreaterThanOrEqualTo(2);
            result.Success.Should().BeFalse();
            File.ReadAllText(source).Should().Be("swap");
            File.ReadAllText(original).Should().Be("data");
            Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Should().BeEmpty();
            ledger.Read().Should().ContainSingle(entry => entry.ClientInstanceId == "one" && entry.State == "restored");
            MaintenancePersistence.ReadRaw(_db, retired.Key).Should().Be(originalEvidence);
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally { await FixtureMountAsync("umount", root); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameMountOrphanRecycleRechecksReviewedIdentityAfterDestinationReservationScan(bool replace)
    {
        Skip.IfNot(RecycleFileIdentity.IsSupported, "Requires native orphan identity.");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var source = Path.Combine(_root, "orphan.bin");
        var original = Path.Combine(_root, "original.bin");
        File.WriteAllText(source, "data");
        var modified = File.GetLastWriteTimeUtc(source);
        var root = Directory.CreateDirectory(Path.Combine(_root, "recycle")).FullName;
        ClientConfig.Maintenance.RecycleBin.Path = root;
        var absent = Path.Combine(root, "retired.mkv");
        var retired = new RecycleEntry(RecycleLedger.Key("other", absent), "other", "old-original", absent,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        ledger.Write(retired);
        var raw = MaintenancePersistence.ReadRaw(_db, retired.Key);
        var reviewed = RecycleFileIdentity.ReadReviewedOrphan(source, directory: false);
        var actual = new PathMappingService();
        var paths = new Mock<IPathMappingService>();
        var inspected = false;
        paths.Setup(p => p.Resolve(It.IsAny<string>(), It.IsAny<IReadOnlyList<PathMappingConfig>>()))
            .Returns((string path, IReadOnlyList<PathMappingConfig> mappings) => actual.Resolve(path, mappings));
        paths.Setup(p => p.IsSafeDescendant(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string path, string parent) => actual.IsSafeDescendant(path, parent));
        paths.Setup(p => p.ValidateLocalPath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string path, string parent, bool requireFile) =>
            {
                if (!inspected && path == absent && ledger.Read().Any(entry => entry.State == "preparing"))
                {
                    inspected = true;
                    if (replace)
                    {
                        // Replace the inode from the reservation scan, after the previous reviewed proof.
                        File.Move(source, original);
                        File.WriteAllText(source, "swap");
                        File.SetLastWriteTimeUtc(source, modified);
                    }
                }
                return actual.ValidateLocalPath(path, parent, requireFile);
            });
        var deletion = new SafeDeletionService(_registry.Object, _inventory, paths.Object, _config,
            NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var result = await deletion.QuarantineFileAsync("one", source, reviewedIdentity: reviewed);
        inspected.Should().BeTrue();
        result.Success.Should().Be(!replace, result.Error);
        result.Deferred.Should().Be(replace);
        var entry = ledger.Read().Single(row => row.ClientInstanceId == "one");
        if (replace)
        {
            File.ReadAllText(source).Should().Be("swap");
            File.ReadAllText(original).Should().Be("data");
            File.Exists(entry.Destination).Should().BeFalse();
            entry.State.Should().Be("restored");
        }
        else
        {
            File.Exists(source).Should().BeFalse();
            File.ReadAllText(entry.Destination).Should().Be("data");
            entry.State.Should().Be("committed");
        }
        MaintenancePersistence.ReadRaw(_db, retired.Key).Should().Be(raw);
        Directory.EnumerateFiles(root, "*.partial", SearchOption.AllDirectories).Should().BeEmpty();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameMountOrdinaryRecycleRechecksSourceAfterFinalDestinationValidation(bool replace)
    {
        Skip.IfNot(RecycleFileIdentity.IsSupported, "Requires native source identity.");
        var torrent = AddTorrent();
        var source = Path.Combine(_root, "movie.mkv");
        var original = Path.Combine(_root, "original.mkv");
        var modified = File.GetLastWriteTimeUtc(source);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var actual = new PathMappingService();
        var paths = new Mock<IPathMappingService>();
        var inspected = false;
        paths.Setup(p => p.Resolve(It.IsAny<string>(), It.IsAny<IReadOnlyList<PathMappingConfig>>()))
            .Returns((string path, IReadOnlyList<PathMappingConfig> mappings) => actual.Resolve(path, mappings));
        paths.Setup(p => p.IsSafeDescendant(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string path, string parent) => actual.IsSafeDescendant(path, parent));
        paths.Setup(p => p.ValidateLocalPath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string path, string parent, bool requireFile) =>
            {
                if (!inspected && ledger.Read().Any(entry => entry.State == "preparing" && entry.Destination == path))
                {
                    inspected = true;
                    if (replace)
                    {
                        File.Move(source, original);
                        File.WriteAllText(source, "swap");
                        File.SetLastWriteTimeUtc(source, modified);
                    }
                }
                return actual.ValidateLocalPath(path, parent, requireFile);
            });
        var deletion = new SafeDeletionService(_registry.Object, _inventory, paths.Object, _config,
            NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var result = await deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        inspected.Should().BeTrue();
        result.Success.Should().Be(!replace, result.Error);
        var entry = ledger.Read().Should().ContainSingle().Subject;
        if (replace)
        {
            File.ReadAllText(source).Should().Be("swap");
            File.ReadAllText(original).Should().Be("data");
            File.Exists(entry.Destination).Should().BeFalse();
            entry.State.Should().Be("restored");
        }
        else
        {
            File.Exists(source).Should().BeFalse();
            File.ReadAllText(entry.Destination).Should().Be("data");
            entry.State.Should().Be("committed");
        }
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), replace ? Times.Never() : Times.Once());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameMountProtectedRecycleDoesNotMoveReplacementDuringFinalDestinationValidation(bool replace)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Native Linux change time proves the replacement never moved out and back.");
        var torrent = AddTorrent();
        torrent.State = "uploading";
        torrent.IsPrivate = true;
        torrent.CompletionOn = 1;
        ClientConfig.Trackers = [new()
        {
            Uri = "https://tracker.example",
            Protection = new() { CompletionMode = "time", MinimumSeedHours = 5.0 / 3600, AdditionalSeedHours = 0, AccountingGraceMinutes = 1 }
        }];
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        for (var scan = 0; scan < 5; scan++)
        {
            _hnrClock.Now = _hnrClock.Now.AddSeconds(25);
            torrent.SeedingTime += 25;
            _seeding.GetProtectionDecisions(torrent, trackers, observe: true);
        }
        var removed = false;
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            _torrents.Remove(torrent);
            removed = true;
            return true;
        });
        var source = Path.Combine(_root, "movie.mkv");
        var original = Path.Combine(_root, "original.mkv");
        var modified = File.GetLastWriteTimeUtc(source);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var actual = new PathMappingService();
        var paths = new Mock<IPathMappingService>();
        var inspected = false;
        string? replacementIdentity = null;
        paths.Setup(p => p.Resolve(It.IsAny<string>(), It.IsAny<IReadOnlyList<PathMappingConfig>>()))
            .Returns((string path, IReadOnlyList<PathMappingConfig> mappings) => actual.Resolve(path, mappings));
        paths.Setup(p => p.IsSafeDescendant(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string path, string parent) => actual.IsSafeDescendant(path, parent));
        paths.Setup(p => p.ValidateLocalPath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string path, string parent, bool requireFile) =>
            {
                if (removed && !inspected && ledger.Read().Any(entry => entry.State == "preparing" && Path.GetDirectoryName(entry.Destination) == path))
                {
                    inspected = true;
                    if (replace)
                    {
                        File.Move(source, original);
                        File.WriteAllText(source, "swap");
                        File.SetLastWriteTimeUtc(source, modified);
                        replacementIdentity = RecycleFileIdentity.ReadReviewedOrphan(source, directory: false);
                        // Rename changes ctime; ensure a transient move cannot share the same kernel timestamp.
                        Thread.Sleep(30);
                    }
                }
                return actual.ValidateLocalPath(path, parent, requireFile);
            });
        var deletion = new SafeDeletionService(_registry.Object, _inventory, paths.Object, _config,
            NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var result = await deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        inspected.Should().BeTrue();
        result.Success.Should().Be(!replace, result.Error);
        var entry = ledger.Read().Should().ContainSingle().Subject;
        if (replace)
        {
            File.ReadAllText(source).Should().Be("swap");
            File.ReadAllText(original).Should().Be("data");
            File.Exists(entry.Destination).Should().BeFalse();
            entry.State.Should().Be("needs-recovery");
            RecycleFileIdentity.ReadReviewedOrphan(source, directory: false).Should().Be(replacementIdentity,
                "a replacement must not be moved temporarily even if a later rollback would restore it");
        }
        else
        {
            File.Exists(source).Should().BeFalse();
            File.ReadAllText(entry.Destination).Should().Be("data");
            entry.State.Should().Be("committed");
        }
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task FixtureMountAsync(string command, params string[] arguments)
    {
        var start = new ProcessStartInfo(command) { UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recycle_LocalRamfsStillRequiresOriginalSource(bool replace)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace with disposable mounts.");
        var torrent = AddTorrent();
        torrent.Progress = 0.5; torrent.AmountLeft = 2; torrent.State = "downloading";
        var mount = Directory.CreateDirectory(Path.Combine(_root, "ramfs-source")).FullName;
        await FixtureMountAsync("mount", "-t", "ramfs", "none", mount);
        try
        {
            ClientConfig.Maintenance.PathMappings[0].LocalPath = mount;
            ClientConfig.Maintenance.RecycleBin.Path = Path.Combine(mount, ".recycle");
            File.Delete(Path.Combine(_root, "movie.mkv"));
            var source = Path.Combine(mount, "movie.mkv");
            var previous = Path.Combine(mount, "previous.mkv");
            File.WriteAllText(source, "data");
            var lastWrite = File.GetLastWriteTimeUtc(source);
            var identity = RecycleFileIdentity.ReadBackupIdentity(source, directory: false);
            identity.Should().NotBeNullOrEmpty();
            var independentIdentity = RecycleFileIdentity.ReadIndependentFile(source);
            independentIdentity.Should().NotBeNullOrEmpty();

            _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    if (replace)
                    {
                        File.Move(source, previous);
                        File.WriteAllText(source, "swap");
                        File.SetLastWriteTimeUtc(source, lastWrite);
                        RecycleFileIdentity.ReadBackupIdentity(source, directory: false).Should().NotBe(identity);
                        RecycleFileIdentity.ReadIndependentFile(source).Should().NotBe(independentIdentity);
                    }
                    torrent.State = "stoppedDL";
                    return true;
                });

            var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());
            result.Success.Should().Be(!replace, result.Error);
            _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
                replace ? Times.Never() : Times.Once());
            _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
            if (replace)
            {
                result.ContentPreserved.Should().BeTrue();
                File.ReadAllText(source).Should().Be("swap");
                File.ReadAllText(previous).Should().Be("data");
            }
            else
            {
                File.Exists(source).Should().BeFalse();
                var entry = _deletion.InspectRecycleEntries("one").Should().ContainSingle().Subject;
                entry.State.Should().Be("committed");
                File.ReadAllText(entry.Destination).Should().Be("data");
            }
        }
        finally { await FixtureMountAsync("umount", mount); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Orphans_FollowRecyclingMode_WithoutRemovingTorrentRecords(bool recycling)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycling;
        var owned = AddTorrent();
        var orphan = Path.Combine(_root, "orphan.mkv");
        File.WriteAllText(orphan, "orphan");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.OperationResults.Single().State.Should().Be("ready");
        plan.Actions.Should().ContainSingle().Which.Kind.Should().Be(recycling ? MaintenanceActionKind.QuarantineFile : MaintenanceActionKind.DeleteOrphanFile);
        var run = await Apply(plan);
        run.Applied.Should().Be(1);
        run.BytesMoved.Should().Be(recycling ? 6 : 0);
        File.Exists(orphan).Should().BeFalse();
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
        _torrents.Should().Contain(owned);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
        _deletion.InspectRecycleEntries("one").Count.Should().Be(recycling ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Orphans_RemoveEveryExtensionAndEmptyFolderTree(bool recycling)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 60;
        ClientConfig.Maintenance.Orphans.MaxFilesPerRun = 50;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycling;
        var folder = Path.Combine(_root, "orphan");
        Directory.CreateDirectory(Path.Combine(folder, "media", "extras"));
        Directory.CreateDirectory(Path.Combine(folder, "already-empty", "nested"));
        foreach (var name in new[] { "movie.mkv", "movie.nfo", "cover.jpg", "no-extension", ".hidden", "unknown.xyz", "abandoned.parts" })
        {
            var path = Path.Combine(folder, "media", "extras", name);
            File.WriteAllText(path, "data");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));
        }
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Count(a => a.Kind == MaintenanceActionKind.DeleteEmptyOrphanDirectory).Should().Be(5);
        plan.Actions.Count(a => a.Kind == (recycling ? MaintenanceActionKind.QuarantineFile : MaintenanceActionKind.DeleteOrphanFile)).Should().Be(7);
        (await Apply(plan)).Applied.Should().Be(12);
        Directory.Exists(folder).Should().BeFalse();
        Directory.Exists(_root).Should().BeTrue();
        _deletion.InspectRecycleEntries("one").Count.Should().Be(recycling ? 7 : 0);
    }

    [Fact]
    public async Task OrphanFolderCleanup_RespectsBudgetAcrossBatches()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.Orphans.MaxFilesPerRun = 2;
        var folder = Path.Combine(_root, "orphan");
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        File.WriteAllText(Path.Combine(folder, "nested", "file.xyz"), "data");
        var first = await Preview(MaintenanceOperation.OrphanScan);
        first.Actions.Should().HaveCount(2);
        (await Apply(first)).Applied.Should().Be(2);
        Directory.Exists(folder).Should().BeTrue();
        var second = await Preview(MaintenanceOperation.OrphanScan);
        second.Actions.Should().ContainSingle().Which.Kind.Should().Be(MaintenanceActionKind.DeleteEmptyOrphanDirectory);
        (await Apply(second)).Applied.Should().Be(1);
        Directory.Exists(folder).Should().BeFalse();
    }

    [Fact]
    public async Task EmptyFolderCleanup_PreservesNestedMappingRootsWithTrailingSeparator()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var folder = Directory.CreateDirectory(Path.Combine(_root, "mapped-root")).FullName;
        ClientConfig.Maintenance.PathMappings.Add(new() { ClientPath = "/other", LocalPath = folder + Path.DirectorySeparatorChar });
        (await Preview(MaintenanceOperation.OrphanScan)).Actions.Should().BeEmpty();
        (await _deletion.DeleteEmptyOrphanDirectoryAsync("one", folder, await _inventory.BuildAsync())).Success.Should().BeFalse();
        Directory.Exists(folder).Should().BeTrue();
    }

    [Fact]
    public async Task EmptyOrphanFolderApply_PreservesNewContentAndMissingOwnedPaths()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var folder = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().ContainSingle().Which.Kind.Should().Be(MaintenanceActionKind.DeleteEmptyOrphanDirectory);
        File.WriteAllText(Path.Combine(folder, "arrived.txt"), "keep");
        (await Apply(plan)).Applied.Should().Be(0);
        File.ReadAllText(Path.Combine(folder, "arrived.txt")).Should().Be("keep");
        File.Delete(Path.Combine(folder, "arrived.txt"));
        AddTorrent("owner", "placeholder.mkv").ContentPath = "/downloads/empty/not-downloaded.mkv";
        _files["owner"] = [new() { Name = "empty/not-downloaded.mkv", Size = 4 }];
        (await Preview(MaintenanceOperation.OrphanScan)).Actions.Should().NotContain(a => a.Path == folder);
    }

    [Fact]
    public async Task OrphanParts_AreEligibleWhileActiveHashPartFilesRemainOwned()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        AddTorrent();
        var active = Path.Combine(_root, ".abc.parts");
        var orphan = Path.Combine(_root, ".def.parts");
        File.WriteAllText(active, "active"); File.WriteAllText(orphan, "orphan");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().ContainSingle().Which.Path.Should().Be(orphan);
        (await Apply(plan)).Applied.Should().Be(1);
        File.ReadAllText(active).Should().Be("active");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Orphans_ModeChangesInvalidatePreview(bool initialRecycling)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = initialRecycling;
        var path = Path.Combine(_root, "orphan.mkv");
        File.WriteAllText(path, "keep");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        ClientConfig.Maintenance.RecycleBin.Enabled = !initialRecycling;
        await FluentActions.Awaiting(() => Apply(plan)).Should().ThrowAsync<InvalidOperationException>();
        File.ReadAllText(path).Should().Be("keep");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Orphans_ProtectIncompleteVariants_AndPartsArtifacts(bool recycling)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycling;
        AddTorrent();
        var expected = Path.Combine(_root, "movie.mkv");
        var incomplete = expected + ".!qB";
        File.Move(expected, incomplete);
        _files["abc"][0].Progress = .5;
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, true));
        File.WriteAllText(Path.Combine(_root, ".abc.parts"), "keep");
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        inventory.Torrents.Single().LocalFilesComplete.Should().BeTrue();
        inventory.Torrents.Single().Files.Single().LocalPath.Should().Be(incomplete);
        inventory.LocalPathReferences.Should().ContainKey(expected).And.ContainKey(incomplete);
        inventory.Diagnostics.Should().NotContain(d => d.Code == "missing-file");
        (await Preview(MaintenanceOperation.OrphanScan)).Actions.Should().BeEmpty();
        File.Move(incomplete, expected);
        (await Preview(MaintenanceOperation.OrphanScan)).Actions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrphanApply_PreservesReplacementAtTheReviewedPath(bool recycling)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycling;
        var path = Path.Combine(_root, "orphan.mkv");
        var replacement = Path.Combine(_root, "replacement");
        var lastWrite = DateTime.UtcNow.Date.AddDays(-1);
        File.WriteAllText(path, "old");
        File.SetLastWriteTimeUtc(path, lastWrite);
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        var action = plan.Actions.Should().ContainSingle().Subject;
        action.ReviewedOrphanIdentity.Should().NotBeNull();

        File.WriteAllText(replacement, "new");
        File.SetLastWriteTimeUtc(replacement, lastWrite);
        File.Move(replacement, path, overwrite: true);
        File.GetLastWriteTimeUtc(path).Should().Be(lastWrite);
        new FileInfo(path).Length.Should().Be(action.Bytes);
        var stale = await Apply(plan);
        stale.Applied.Should().Be(0);
        stale.SkippedReasons.Should().ContainSingle(x => x.Contains("reviewed orphan path changed"));
        File.ReadAllText(path).Should().Be("new");

        (await Apply(await Preview(MaintenanceOperation.OrphanScan))).Applied.Should().Be(1);
        File.Exists(path).Should().BeFalse();
        var entries = _deletion.InspectRecycleEntries("one");
        if (recycling)
            File.ReadAllText(entries.Should().ContainSingle().Subject.Destination).Should().Be("new");
        else
            entries.Should().BeEmpty();
    }

    [Fact]
    public async Task OrphanApply_PreservesReplacementDirectoryAtTheReviewedPath()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.ExcludePatterns = ["previous"];
        var path = Path.Combine(_root, "empty");
        var previous = Path.Combine(_root, "previous");
        Directory.CreateDirectory(path);
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        var action = plan.Actions.Should().ContainSingle().Subject;
        action.Kind.Should().Be(MaintenanceActionKind.DeleteEmptyOrphanDirectory);
        action.ReviewedOrphanIdentity.Should().NotBeNull();

        Directory.Move(path, previous);
        Directory.CreateDirectory(path);
        var stale = await Apply(plan);
        stale.Applied.Should().Be(0);
        stale.SkippedReasons.Should().ContainSingle(x => x.Contains("reviewed orphan path changed"));
        Directory.Exists(path).Should().BeTrue();
        Directory.Exists(previous).Should().BeTrue();

        (await Apply(await Preview(MaintenanceOperation.OrphanScan))).Applied.Should().Be(1);
        Directory.Exists(path).Should().BeFalse();
        Directory.Exists(previous).Should().BeTrue();
    }

    [SkippableTheory]
    [InlineData("movie.mkv", "MOVIE.mkv", false)]
    [InlineData("movie.mkv", "MOVIE.mkv", true)]
    [InlineData("caf\u00e9.mkv", "cafe\u0301.mkv", false)]
    [InlineData("caf\u00e9.mkv", "cafe\u0301.mkv", true)]
    public async Task MacOrphanPreviewAndApply_ProtectCaseAndCanonicalUnicodeAliases(string native, string alias, bool recycling)
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "Requires a native macOS filesystem.");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycling;
        var path = Path.Combine(_root, native);
        File.WriteAllText(path, "data");
        Skip.IfNot(File.Exists(Path.Combine(_root, alias)), "Requires a fixture volume that aliases these names.");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().ContainSingle();

        var torrent = AddTorrent(filename: native);
        torrent.ContentPath = "/downloads/" + alias;
        _files[torrent.Hash][0].Name = alias;
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        inventory.LocalPathReferences.Keys.Should().Contain(p => string.Equals(p, Path.Combine(_root, alias), StringComparison.Ordinal));
        var apply = await Apply(plan);
        apply.Applied.Should().Be(0);
        apply.SkippedReasons.Should().ContainSingle(reason => reason.Contains("no longer orphaned"));
        if (!recycling)
            (await _deletion.DeleteOrphanFileAsync("one", path, inventory)).Success.Should().BeFalse();
        File.ReadAllText(path).Should().Be("data");
        var unrelated = Path.Combine(_root, "unrelated.mkv");
        File.WriteAllText(unrelated, "none");
        var fresh = await Preview(MaintenanceOperation.OrphanScan);
        fresh.Actions.Should().ContainSingle().Which.Path.Should().Be(unrelated);
        (await Apply(fresh)).Applied.Should().Be(1);
        File.Exists(unrelated).Should().BeFalse();
        File.ReadAllText(path).Should().Be("data");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrphanApply_PreservesFileThatIsParentOfExpectedOwnedPath(bool recycling)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycling;
        var path = Path.Combine(_root, "reviewed");
        File.WriteAllText(path, "keep");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().ContainSingle().Which.Path.Should().Be(path);

        var torrent = AddTorrent();
        torrent.ContentPath = "/downloads/reviewed/child.mkv";
        _files[torrent.Hash][0].Name = "reviewed/child.mkv";
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        inventory.LocalPathReferences.Keys.Should().Contain(Path.Combine(path, "child.mkv"));
        var result = await Apply(plan);
        result.Applied.Should().Be(0);
        result.SkippedReasons.Should().ContainSingle(reason => reason.Contains("no longer orphaned"));
        File.ReadAllText(path).Should().Be("keep");
    }

    [SkippableFact]
    public async Task LinuxOrphanApply_LeavesOwnedCaseVariantAndRemovesDistinctOrphan()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Requires Linux filesystem identity.");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        AddTorrent(filename: "MOVIE.mkv");
        var path = Path.Combine(_root, "movie.mkv");
        Skip.If(File.Exists(path), "Requires a case-sensitive fixture volume.");
        File.WriteAllText(path, "different");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().ContainSingle().Which.Path.Should().Be(path);
        (await Apply(plan)).Applied.Should().Be(1);
        File.Exists(path).Should().BeFalse();
        File.ReadAllText(Path.Combine(_root, "MOVIE.mkv")).Should().Be("data");
    }

    [Fact]
    public async Task OrphanPreview_KeepsFileWithReferencedDescendantButNotSamePrefixSibling()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var path = Path.Combine(_root, "reviewed");
        var sibling = Path.Combine(_root, "reviewed-extra");
        File.WriteAllText(path, "keep");
        File.WriteAllText(sibling, "unowned");
        var inventory = new TorrentInventory();
        inventory.InspectedClients.Add("one");
        inventory.LocalPathReferences[Path.Combine(path, "child.mkv")] = [];
        var source = new Mock<ITorrentInventoryService>();
        source.Setup(s => s.CollectAsync(It.IsAny<IReadOnlyDictionary<string, InventoryRequirements>>(),
            It.IsAny<CancellationToken>(), It.IsAny<string?>())).ReturnsAsync(inventory);
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, source.Object, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance,
            _services.GetRequiredService<IServiceScopeFactory>());

        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.OrphanScan] });
        plan.Actions.Should().ContainSingle().Which.Path.Should().Be(sibling);
        File.ReadAllText(path).Should().Be("keep");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermanentOrphanDeletion_RequiresTheReviewedObject(bool directory)
    {
        Skip.IfNot(RecycleFileIdentity.IsSupported, "Requires native orphan identity.");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var path = Path.Combine(_root, "reviewed");
        var other = Path.Combine(_root, "independent");
        if (directory)
        {
            Directory.CreateDirectory(path);
            Directory.CreateDirectory(other);
        }
        else
        {
            File.WriteAllText(path, "keep");
            File.WriteAllText(other, "also keep");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        }
        var inventory = await _inventory.BuildAsync();
        Task<SafeDeletionResult> Delete(string? identity) => directory
            ? _deletion.DeleteEmptyOrphanDirectoryAsync("one", path, inventory, reviewedIdentity: identity)
            : _deletion.DeleteOrphanFileAsync("one", path, inventory, reviewedIdentity: identity);
        (await Delete(RecycleFileIdentity.ReadOrphan(other, directory))).Deferred.Should().BeTrue();
        (directory ? Directory.Exists(path) : File.Exists(path)).Should().BeTrue();
        (await Delete(RecycleFileIdentity.ReadOrphan(path, directory))).Success.Should().BeTrue();
        (directory ? Directory.Exists(path) : File.Exists(path)).Should().BeFalse();
        (directory ? Directory.Exists(other) : File.Exists(other)).Should().BeTrue();
    }

    [Fact]
    public async Task PermanentOrphanApply_RechecksNewIncompleteOwner()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var path = Path.Combine(_root, "movie.mkv.!qB");
        File.WriteAllText(path, "keep");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.CandidateCount.Should().Be(1);
        AddTorrent();
        (await Apply(plan)).Applied.Should().Be(0);
        File.ReadAllText(path).Should().Be("keep");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermanentOrphanDeletion_RejectsIncompleteInventoryAndOwnedFiles(bool owned)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var path = Path.Combine(_root, "movie.mkv");
        File.WriteAllText(path, "keep");
        if (owned) AddTorrent();
        var inventory = owned ? await _inventory.BuildAsync() : new TorrentInventory { OwnershipComplete = false };
        (await _deletion.DeleteOrphanFileAsync("one", path, inventory)).Success.Should().BeFalse();
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public async Task MissingSidecars_AreDistinctFromIncompleteMedia()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        AddTorrent().ContentPath = "/downloads";
        File.Move(Path.Combine(_root, "movie.mkv"), Path.Combine(_root, "movie.mkv.!qB"));
        _files["abc"][0].Progress = .5;
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, true));
        _files["abc"].Add(new() { Index = 1, Name = "movie.nfo", Size = 1, Progress = 1, Priority = 1 });
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        inventory.Diagnostics.Should().ContainSingle(d => d.Code == "missing-file");
        inventory.Diagnostics.Single(d => d.Code == "missing-file").Remediation.Should().Contain("download progress");
        inventory.Diagnostics.Single(d => d.Code == "missing-file").Examples.Should().ContainSingle()
            .Which.ClientPath.Should().Be("/downloads/movie.nfo");
        var result = (await Preview(MaintenanceOperation.OrphanScan)).OperationResults.Single();
        result.State.Should().Be("ready");
        result.Uninspectable.Should().Be(0);
    }

    [Fact]
    public async Task InventoryFailure_BlocksOrphanPreview()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("unavailable"));
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.CriticalErrors.Should().BeEmpty();
        plan.OperationResults.Should().Contain(r => r.Operation == MaintenanceOperation.OrphanScan && r.State == "blocked");
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0.5)]
    public async Task ExpectedMissingFiles_KeepOwnershipWithoutWarnings(int priority, double progress)
    {
        AddTorrent().ContentPath = "/downloads";
        _files["abc"].Add(new() { Index = 1, Name = "missing.mkv", Size = 1, Priority = priority, Progress = progress });
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        inventory.Diagnostics.Should().NotContain(d => d.Code == "missing-file");
        inventory.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "missing.mkv"));
        inventory.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "missing.mkv.!qB"));
        inventory.Torrents.Single().LocalFilesComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task ClientMissingFilesStateDistinguishesSelectedPayloadFromExcludedFiles(int priority, bool report)
    {
        var torrent = AddTorrent();
        torrent.State = "missingFiles";
        torrent.ContentPath = torrent.SavePath;
        _files[torrent.Hash].Add(new() { Index = 1, Name = "missing.mkv", Size = 1, Priority = priority, Progress = 0 });
        var inventory = await _inventory.BuildAsync();
        inventory.Diagnostics.Any(d => d.Code == "missing-file").Should().Be(report);
        inventory.Torrents.Single().RecycleFilesComplete.Should().Be(!report);
        inventory.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "missing.mkv"));
    }

    [Theory]
    [InlineData("future-completion")]
    [InlineData("invalid-observation")]
    [InlineData("zero-attempts")]
    [InlineData("missing-request")]
    [InlineData("missing-check")]
    [InlineData("missing-observation")]
    [InlineData("reversed-dispatch")]
    [InlineData("check-before-dispatch")]
    [InlineData("completion-before-check")]
    [InlineData("failure-before-completion")]
    [InlineData("check-after-observation")]
    [InlineData("refused-dispatch")]
    [InlineData("unknown-dispatch")]
    public void RecoveryEscalationReceiptRequiresConsistentPositiveIncidentEvidence(string scenario)
    {
        var torrent = AddTorrent(); var now = DateTimeOffset.UtcNow;
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Outcome = "recycle";
        var state = new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Stage = "recurring",
            Attempts = 1,
            FullCheckObserved = true,
            DispatchConfirmed = true,
            RequestedAt = now.AddDays(-2).AddMinutes(-2),
            DispatchStartedAt = now.AddDays(-2).AddMinutes(-1),
            CheckingAt = now.AddDays(-2),
            CompletedAt = now.AddDays(-2),
            FailureSince = now.AddDays(-2),
            LastObserved = now
        };
        MaintenanceRecovery.EscalationReceipt(state, torrent, cfg, now).Should().NotBeNull();
        if (scenario == "future-completion") state.CompletedAt = now.AddHours(1);
        if (scenario == "invalid-observation") state.FailureSince = now.AddMinutes(1);
        if (scenario == "zero-attempts") state.Attempts = 0;
        if (scenario == "missing-request") state.RequestedAt = null;
        if (scenario == "missing-check") state.CheckingAt = null;
        if (scenario == "missing-observation") state.LastObserved = null;
        if (scenario == "reversed-dispatch") state.DispatchStartedAt = state.RequestedAt!.Value.AddTicks(-1);
        if (scenario == "check-before-dispatch") state.CheckingAt = state.DispatchStartedAt!.Value.AddTicks(-1);
        if (scenario == "completion-before-check") state.CompletedAt = state.CheckingAt!.Value.AddTicks(-1);
        if (scenario == "failure-before-completion") state.FailureSince = state.CompletedAt!.Value.AddTicks(-1);
        if (scenario == "check-after-observation") state.CheckingAt = now.AddTicks(1);
        if (scenario == "refused-dispatch") state.DispatchConfirmed = false;
        if (scenario == "unknown-dispatch") state.DispatchConfirmed = null;
        MaintenanceRecovery.EscalationReceipt(state, torrent, cfg, now).Should().BeNull();
        if (scenario != "zero-attempts")
        {
            var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
            MaintenancePersistence.Write(_db, key, state);
            var original = MaintenancePersistence.ReadRaw(_db, key);
            var held = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
            held.Stage.Should().Be("unconfirmed");
            MaintenanceRecovery.CanRecycle(held, cfg, now).Should().BeFalse();
            MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
        }
    }

    [Theory]
    [InlineData("native")]
    [InlineData("execution")]
    [InlineData("incomplete")]
    [InlineData("policy")]
    [InlineData("policy-nondeferred")]
    public async Task MaintenanceCountsExecutionFailuresBeforeDeferredAndContinuesSibling(string outcome)
    {
        var failed = AddTorrent("affected", "affected.mkv");
        var sibling = AddTorrent("sibling", "sibling.mkv");
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        ClientConfig.Maintenance.ErrorRecovery.Outcome = "recycle";
        var now = DateTimeOffset.UtcNow;
        foreach (var torrent in new[] { failed, sibling })
        {
            torrent.State = "error";
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery"),
                new RecoveryIncident
                {
                    AddedOn = torrent.AddedOn,
                    Stage = "recurring",
                    Attempts = 1,
                    FullCheckObserved = true,
                    DispatchConfirmed = true,
                    RequestedAt = now.AddDays(-2).AddMinutes(-2),
                    CheckingAt = now.AddDays(-2).AddMinutes(-1),
                    CompletedAt = now.AddDays(-2),
                    FailureSince = now.AddDays(-2),
                    LastObserved = now
                });
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 4, Msg = "connection timed out" }]);
        }
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(d => d.GetRecoveryPaths()).Returns([]);
        deletion.Setup(d => d.RemoveMaintenanceTorrentAsync("one", failed.Hash, true, It.IsAny<TorrentInventory>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync(new SafeDeletionResult(false, true, 0, "Synthetic exact action outcome", Deferred: outcome != "policy-nondeferred")
            {
                NativeDeletionFailed = outcome == "native",
                ExecutionFailed = outcome == "execution",
                VerificationIncomplete = outcome == "incomplete",
                RemovalDecision = outcome == "policy-nondeferred"
                    ? new RemovalDecision([new("hnr.protected", "Fixture obligations await clearance.", "Wait.")]) : null
            });
        deletion.Setup(d => d.RemoveMaintenanceTorrentAsync("one", sibling.Hash, true, It.IsAny<TorrentInventory>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>())).ReturnsAsync(new SafeDeletionResult(true, false, 4));
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), deletion.Object, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.ErrorRecovery] });
        plan.CandidateCount.Should().Be(2);
        var run = await maintenance.ApplyOnceAsync(plan.PlanId);
        run.Applied.Should().Be(1);
        run.Failed.Should().Be(outcome is "native" or "execution" ? 1 : 0);
        run.Skipped.Should().Be(outcome is "native" or "execution" ? 0 : 1);
        run.Result.Should().Be("partial");
        run.OperationResults.Single().State.Should().Be(outcome == "incomplete" ? "partial" : "ready");
        deletion.Verify(d => d.RemoveMaintenanceTorrentAsync("one", sibling.Hash, true, It.IsAny<TorrentInventory>(),
            It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Once);
    }

    [Theory]
    [InlineData(true, "unchanged")]
    [InlineData(false, "unchanged")]
    [InlineData(true, "refresh")]
    [InlineData(false, "refresh")]
    [InlineData(true, "new-incident")]
    [InlineData(false, "new-incident")]
    [InlineData(true, "healthy")]
    [InlineData(false, "healthy")]
    [InlineData(true, "expired")]
    [InlineData(false, "expired")]
    [InlineData(true, "checking")]
    [InlineData(false, "checking")]
    [InlineData(true, "no-review")]
    [InlineData(false, "no-review")]
    [InlineData(true, "before-apply")]
    [InlineData(false, "before-apply")]
    public async Task ReviewedRecoveryEscalationCannotBypassChangedIncidentOrTracker(bool recycle, string scenario)
    {
        var torrent = AddTorrent(); torrent.State = "error"; torrent.Tags = "";
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        ClientConfig.Maintenance.ErrorRecovery.Outcome = "recycle";
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => torrent.State = "pausedUP").ReturnsAsync(true);
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        var incident = new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Stage = "recurring",
            Attempts = 1,
            FullCheckObserved = true,
            DispatchConfirmed = true,
            RequestedAt = now.AddDays(-2).AddMinutes(-2),
            CheckingAt = now.AddDays(-2).AddMinutes(-1),
            CompletedAt = now.AddDays(-2),
            FailureSince = now.AddDays(-2),
            LastObserved = now
        };
        MaintenancePersistence.Write(_db, key, incident);
        var changed = false;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            // A durable removal claim alone is not permission to ignore new recovery evidence.
            if (!changed && TorrentStateCommands.PendingCommand(_db, torrent) != null)
            {
                changed = true;
                switch (scenario)
                {
                    case "new-incident": incident.CompletedAt = incident.CompletedAt!.Value.AddHours(1); incident.FailureSince = incident.FailureSince!.Value.AddHours(1); break;
                    case "expired": incident.LastObserved = now.AddMinutes(-7); break;
                    case "checking": incident.Stage = "checking"; incident.Attempts++; break;
                    case "refresh": incident.LastObserved = DateTimeOffset.UtcNow; break;
                }
                MaintenancePersistence.Write(_db, key, incident);
            }
            return [new TorrentTracker { Url = "https://tracker.example/announce", Status = changed && scenario == "healthy" ? 2 : 4,
                Msg = changed && scenario == "healthy" ? "" : "connection timed out" }];
        });
        var plan = await Preview(MaintenanceOperation.ErrorRecovery);
        plan.Actions.Should().ContainSingle(action => action.Kind == (recycle ? MaintenanceActionKind.RecycleContent : MaintenanceActionKind.DeleteContent) && action.BlockedReason == null);
        if (scenario == "before-apply")
        {
            incident.CompletedAt = incident.CompletedAt!.Value.AddHours(1);
            incident.FailureSince = incident.FailureSince!.Value.AddHours(1);
            MaintenancePersistence.Write(_db, key, incident);
        }
        var allowed = scenario is "unchanged" or "refresh";
        if (scenario == "no-review")
            (await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync())).Success.Should().BeFalse();
        else
        {
            var run = await Apply(plan);
            run.Applied.Should().Be(allowed ? 1 : 0, string.Join("; ", run.SkippedReasons.Concat(run.Errors)));
        }
        if (scenario != "before-apply") changed.Should().BeTrue("the regression must reach the postclaim recovery boundary");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), !recycle, It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
        if (!allowed) File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task Recycling_SkipsExpectedMissingFilesAndRejectsUnexpectedOnes(int priority, bool throughMaintenance)
    {
        var torrent = AddTorrent();
        torrent.ContentPath = torrent.SavePath;
        _files[torrent.Hash].Add(new() { Index = 1, Name = "extra.mkv", Size = 1, Priority = priority, Progress = 1 });
        if (throughMaintenance)
        {
            ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
            ClientConfig.Maintenance.ErrorRecovery.Outcome = "recycle";
            torrent.State = "error";
            _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .Callback(() => torrent.State = "pausedUP").ReturnsAsync(true);
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery"), new RecoveryIncident
            {
                AddedOn = torrent.AddedOn,
                Stage = "recurring",
                Attempts = 1,
                FullCheckObserved = true,
                DispatchConfirmed = true,
                RequestedAt = DateTimeOffset.UtcNow.AddDays(-2).AddMinutes(-2),
                CheckingAt = DateTimeOffset.UtcNow.AddDays(-2).AddMinutes(-1),
                CompletedAt = DateTimeOffset.UtcNow.AddDays(-2),
                FailureSince = DateTimeOffset.UtcNow.AddDays(-2),
                LastObserved = DateTimeOffset.UtcNow
            });
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = "https://tracker.example/announce", Msg = "unregistered torrent" }]);

            var plan = await Preview(MaintenanceOperation.ErrorRecovery);
            var action = plan.Actions.Should().ContainSingle().Subject;
            action.Kind.Should().Be(MaintenanceActionKind.RecycleContent);
            (action.BlockedReason == null).Should().Be(priority == 0);
            (await Apply(plan)).Applied.Should().Be(priority == 0 ? 1 : 0);
        }
        else
        {
            var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
            result.Success.Should().Be(priority == 0);
        }

        File.Exists(Path.Combine(_root, "movie.mkv")).Should().Be(priority != 0);
        _deletion.InspectRecycleEntries("one").Should().HaveCount(priority == 0 ? 1 : 0);
    }

    [Fact]
    public async Task Recycling_IncludesExpectedMissingFileThatAppearsBeforeTheMove()
    {
        var torrent = AddTorrent();
        torrent.ContentPath = torrent.SavePath;
        _files[torrent.Hash].Add(new() { Index = 1, Name = "extra.mkv", Size = 1, Priority = 0, Progress = 0 });
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, true));
        var inventory = await _inventory.BuildAsync();
        var extra = Path.Combine(_root, "extra.mkv.!qB");
        File.WriteAllText(extra, "x");

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, inventory);

        result.Success.Should().BeTrue();
        result.BytesMoved.Should().Be(5);
        File.Exists(extra).Should().BeFalse();
    }

    [Fact]
    public async Task Recycling_BlocksDirectoryThatReplacesInspectedFileDuringPause()
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        var path = Path.Combine(_root, "movie.mkv");
        var child = Path.Combine(path, "unrelated.mkv");
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                torrent.State = "pausedUP";
                File.Delete(path);
                Directory.CreateDirectory(path);
                File.WriteAllText(child, "keep");
                return true;
            });

        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("Expected a file");
        File.ReadAllText(child).Should().Be("keep");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task Recycling_RestoresMovedFilesWhenSkippedFileAppearsDuringPause()
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        torrent.ContentPath = torrent.SavePath;
        _files[torrent.Hash].Add(new() { Index = 1, Name = "extra.mkv", Size = 1, Priority = 0, Progress = 1 });
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, false));
        var extra = Path.Combine(_root, "extra.mkv");
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                torrent.State = "pausedUP";
                File.WriteAllText(extra, "x");
                return true;
            });

        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("previously missing file appeared");
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        File.ReadAllText(extra).Should().Be("x");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recycling_RecordsOwnedPauseWhenNewConfigurationDefersRollbackResume(bool admissionChanged)
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                torrent.State = "pausedUP";
                if (!admissionChanged) _config.Apply(_config, 2);
                return true;
            });

        if (admissionChanged)
            _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    _config.Apply(_config, 2);
                    throw new MutationNotDispatchedException("Configuration changed before delete admission.");
                });

        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);

        result.Success.Should().BeFalse();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        var key = MaintenancePersistence.Key("one", torrent.Hash, "routine-pause");
        var ownership = MaintenancePersistence.Read<PauseOwnership>(_db, key);
        ownership.Owned.Should().BeTrue();
        ownership.AddedOn.Should().Be(torrent.AddedOn);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), admissionChanged ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("re-add")]
    [InlineData("category")]
    [InlineData("ignored")]
    [InlineData("config")]
    [InlineData("registry")]
    [InlineData("state")]
    [InlineData("unavailable")]
    [InlineData("same")]
    public async Task RecheckNeverDispatchesAgainstChangedTargetAfterAdmission(string change)
    {
        var torrent = AddTorrent();
        torrent.State = "error";
        var expected = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        expected.ClientInstanceId = torrent.ClientInstanceId;
        expected.EndpointBinding = torrent.EndpointBinding;
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        cfg.Enabled = true;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        var prior = new RecoveryIncident { AddedOn = torrent.AddedOn, Stage = "checked", FullCheckObserved = true, DispatchConfirmed = true, TorrentName = "prior", RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-30), CheckingAt = DateTimeOffset.UtcNow.AddMinutes(-29), CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-28), LastObserved = DateTimeOffset.UtcNow.AddMinutes(-1) };
        MaintenancePersistence.Write(_db, key, prior);
        var original = _db.MaintenanceState.AsNoTracking().Single(r => r.Key == key).Data;
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (change == "re-add") torrent.AddedOn++;
            if (change == "category") torrent.Category = "other";
            if (change == "ignored") torrent.Tags = TorrentTags.Ignored;
            if (change == "config") _config.Apply(_config, 2);
            if (change == "registry") _registry.Setup(r => r.GetClient("one")).Returns(Mock.Of<ITorrentClient>());
            if (change == "state") torrent.State = "uploading";
            return change == "unavailable" ? null : torrent;
        });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, expected, "ErrorRecovery", cfg, default);
        result.Deferred.Should().Be(change != "same", result.Error ?? "");
        result.Success.Should().Be(change == "same");
        _client.Verify(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), change == "same" ? Times.Once() : Times.Never());
        if (change == "same")
            MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Stage.Should().Be("requested");
        else
            _db.MaintenanceState.AsNoTracking().Single(r => r.Key == key).Data.Should().Be(original);
    }

    [Fact]
    public async Task RecheckDuringLocalWriterWaitDoesNotActOnReplacement()
    {
        var torrent = AddTorrent();
        torrent.State = "error";
        var expected = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        expected.ClientInstanceId = torrent.ClientInstanceId;
        expected.EndpointBinding = torrent.EndpointBinding;
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        cfg.Enabled = true;
        var connectionString = $"Data Source={Path.Combine(_root, "stale-recovery-claim.db")};Pooling=False";
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
        await db.Database.EnsureCreatedAsync();
        await using var other = new SqliteConnection(connectionString);
        await other.OpenAsync();
        await using var writer = other.BeginTransaction();
        var firstRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                firstRead.TrySetResult(true);
                return [torrent];
            });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var task = Task.Run(() => MaintenanceRecovery.RequestWithResultAsync(db, _config, _registry.Object, _client.Object, expected, "ErrorRecovery", cfg, default));
        await firstRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        task.IsCompleted.Should().BeFalse("the SQLite writer still owns local admission");
        torrent.AddedOn++;
        await writer.RollbackAsync();

        (await task).Deferred.Should().BeTrue();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        (await db.MaintenanceState.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RecheckDefersIfAnotherCheckStartedAfterLocalAdmission()
    {
        var torrent = AddTorrent();
        torrent.State = "error";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        var other = AddTorrent("checking", "checking.mkv");
        _client.SetupSequence(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([torrent, other])
            .ReturnsAsync(() => { other.State = "checkingUP"; return [torrent, other]; });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", new(), default);
        result.Deferred.Should().BeTrue();
        result.Error.Should().Contain("active");
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        _db.MaintenanceState.AsNoTracking().Should().BeEmpty();
    }

    [Theory]
    [InlineData("category")]
    [InlineData("excluded-tag")]
    public async Task ExplicitRecheckDoesNotDispatchAfterManualIntentChanges(string change)
    {
        var torrent = AddTorrent();
        torrent.Category = "recheck";
        ClientConfig.Maintenance.ExcludedTags = ["skip-recheck"];
        var expected = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        expected.ClientInstanceId = torrent.ClientInstanceId;
        expected.EndpointBinding = torrent.EndpointBinding;
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (change == "category") torrent.Category = "movies";
            else torrent.Tags = "skip-recheck";
            return torrent;
        });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, expected, default)).Should().BeFalse();
        _client.Verify(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        _db.MaintenanceState.AsNoTracking().Should().BeEmpty();
    }

    [Theory]
    [InlineData(" skip-recheck ", false)]
    [InlineData("other, skip-recheck", false)]
    [InlineData("unrelated, another ", true)]
    public async Task ExplicitRecheckHonorsNormalizedConfiguredExclusionAtFinalDispatch(string configured, bool allowed)
    {
        var torrent = AddTorrent(); torrent.Category = "recheck";
        ClientConfig.Maintenance.ExcludedTags = [configured];
        var expected = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        expected.ClientInstanceId = torrent.ClientInstanceId;
        expected.EndpointBinding = torrent.EndpointBinding;
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            torrent.Tags = "skip-recheck";
            return torrent;
        });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, expected, default)).Should().Be(allowed);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
        if (!allowed) _db.MaintenanceState.AsNoTracking().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecheckResult_DistinguishesDeferralFromUnconfirmedResponse(bool busy)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        if (busy) AddTorrent("checking", "checking.mkv").State = "checkingUP";
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var result = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", new(), default);
        result.Success.Should().BeFalse();
        result.ContentPreserved.Should().BeTrue();
        result.Deferred.Should().Be(busy);
        result.Error.Should().Contain(busy ? "active" : "did not confirm");
        result.VerificationIncomplete.Should().BeFalse();
        if (!busy) MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Stage.Should().Be("rejected", "the workflow state is unchanged");
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Attempts.Should().Be(0);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), busy ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task RecoveryRecheck_RetriesLocalWriterWithoutRepeatingRemoteRequest()
    {
        var torrent = AddTorrent(); torrent.State = "error";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        var connectionString = $"Data Source={Path.Combine(_root, "recovery-claim.db")};Pooling=False";
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
        await db.Database.EnsureCreatedAsync();
        await using var other = new SqliteConnection(connectionString);
        await other.OpenAsync();
        await using var writer = other.BeginTransaction();
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var request = Task.Run(() => MaintenanceRecovery.RequestWithResultAsync(db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", new(), default));
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        await writer.RollbackAsync();
        (await request).Success.Should().BeTrue();
        MaintenanceRecovery.Read(db, torrent, "ErrorRecovery").Attempts.Should().Be(1);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RecoveryRecheck_ExhaustedLocalWriterDefersWithoutRemoteRequest()
    {
        var torrent = AddTorrent(); torrent.State = "error";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        var connectionString = $"Data Source={Path.Combine(_root, "recovery-busy.db")};Pooling=False";
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
        await db.Database.EnsureCreatedAsync();
        await using var other = new SqliteConnection(connectionString);
        await other.OpenAsync();
        await using var writer = other.BeginTransaction();
        var result = await MaintenanceRecovery.RequestWithResultAsync(db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", new(), default);
        result.Success.Should().BeFalse();
        result.Deferred.Should().BeTrue();
        result.Error.Should().Contain("SQLite remained busy before dispatch");
        result.VerificationIncomplete.Should().BeTrue();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        await writer.RollbackAsync();
        MaintenanceRecovery.Read(db, torrent, "ErrorRecovery").Attempts.Should().Be(0);
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("target")]
    [InlineData("malformed")]
    [InlineData("sqlite")]
    [InlineData("retired")]
    [InlineData("config")]
    public async Task RecheckPostClaimVerificationFailureRestoresPriorReceiptWithoutDispatch(string failure)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, key, new RecoveryIncident { AddedOn = torrent.AddedOn, Stage = "checked", FullCheckObserved = true, DispatchConfirmed = true, TorrentName = "previous evidence", RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-30), CheckingAt = DateTimeOffset.UtcNow.AddMinutes(-29), CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-28), LastObserved = DateTimeOffset.UtcNow.AddMinutes(-1) });
        var original = MaintenancePersistence.ReadRaw(_db, key);
        Exception error = failure switch
        {
            "malformed" => new InvalidDataException("malformed fresh inventory"),
            "sqlite" => new SqliteWriteBusyException("fixture verification", new SqliteException("busy", 5)),
            "retired" => new RetiredTorrentClientException(),
            "config" => new ConfigurationBusyException("configuration superseded"),
            _ => new HttpRequestException("fresh dependency unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable)
        };
        if (failure == "inventory")
            _client.SetupSequence(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([torrent]).ThrowsAsync(error);
        else _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ThrowsAsync(error);
        var request = () => MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", new(), default);
        if (failure == "sqlite")
        {
            var deferred = await request();
            deferred.Success.Should().BeFalse(); deferred.Deferred.Should().BeTrue();
            deferred.VerificationIncomplete.Should().BeTrue(); deferred.ExecutionFailed.Should().BeFalse();
        }
        else
        {
            var thrown = await Assert.ThrowsAnyAsync<Exception>(async () => await request());
            thrown.Should().BeSameAs(error);
        }
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await request()).Success.Should().BeTrue();
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").DispatchConfirmed.Should().BeTrue();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Theory]
    [InlineData("http")]
    [InlineData("sqlite")]
    [InlineData("policy")]
    public async Task ProcessorExplicitRecheckPropagatesFailuresAndScopedUnverifiedDeferrals(string outcome)
    {
        var torrent = AddTorrent(); torrent.Category = "recheck";
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        Func<TorrentInfo, CancellationToken, Task<bool>> protect = (_, _) => outcome switch
        {
            "http" => Task.FromException<bool>(new HttpRequestException("dependency failed", null, System.Net.HttpStatusCode.ServiceUnavailable)),
            "sqlite" => Task.FromException<bool>(new SqliteWriteBusyException("fixture verification", new SqliteException("busy", 5))),
            _ => Task.FromResult(false)
        };
        var request = () => MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, torrent, default, protect);
        if (outcome == "http") await Assert.ThrowsAsync<HttpRequestException>(async () => await request());
        else if (outcome == "sqlite")
        {
            var error = await Assert.ThrowsAsync<TorrentProcessingDeferredException>(async () => await request());
            error.ClientIds.Should().BeEquivalentTo(["one"]); error.RetiredClientIds.Should().BeEmpty();
        }
        else (await request()).Should().BeFalse();
        _db.MaintenanceState.AsNoTracking().Should().BeEmpty();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaintenanceRecheckVerificationFailureDoesNotHideHealthySibling(bool sqlite)
    {
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        ClientConfig.Maintenance.ErrorRecovery.MaxPerRun = 5;
        var first = AddTorrent(); first.State = "error";
        var sibling = AddTorrent("sibling", "sibling.mkv"); sibling.State = "error";
        var plan = await Preview(MaintenanceOperation.ErrorRecovery);
        plan.CandidateCount.Should().Be(2);
        first = _torrents.Single(t => t.Hash == plan.Actions[0].TorrentHash);
        sibling = _torrents.Single(t => t.Hash != first.Hash);
        _client.Setup(c => c.GetTorrentAsync(first.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (MaintenanceRecovery.Read(_db, first, "ErrorRecovery").Stage == "requested")
                throw sqlite ? new SqliteWriteBusyException("fixture verification", new SqliteException("busy", 5))
                    : new HttpRequestException("fresh dependency unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
            return first;
        });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var run = await Apply(plan);
        run.Applied.Should().Be(1); run.Failed.Should().Be(sqlite ? 0 : 1); run.Skipped.Should().Be(sqlite ? 1 : 0);
        if (sqlite) run.OperationResults.Single().Uninspectable.Should().Be(1);
        _client.Verify(c => c.RecheckTorrentsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { sibling.Hash })), It.IsAny<CancellationToken>()), Times.Once());
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
        MaintenanceRecovery.Read(_db, first, "ErrorRecovery").Stage.Should().Be("new");
    }

    [Theory]
    [InlineData("ErrorRecovery", "unknown")]
    [InlineData("ErrorRecovery", "legacy")]
    [InlineData("ErrorRecovery", "accepted")]
    [InlineData("RepairPaused", "unknown")]
    [InlineData("RepairPaused", "accepted")]
    public async Task MaintenancePreviewDistinguishesUnverifiedDispatchFromAcceptedPending(string kind, string evidence)
    {
        var operation = Enum.Parse<MaintenanceOperation>(kind);
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        ClientConfig.Maintenance.Repair.Enabled = true;
        ClientConfig.Maintenance.Repair.RecheckIncomplete = true;
        var torrent = AddTorrent();
        torrent.State = kind == "ErrorRecovery" ? "error" : "pausedDL";
        torrent.Progress = .5; torrent.AmountLeft = 2;
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        if (evidence == "legacy")
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:" + kind),
                new RecoveryIncident { Stage = "requested", RequestedAt = DateTimeOffset.UtcNow, AddedOn = torrent.AddedOn, Attempts = 1 });
        else
        {
            var native = _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()));
            if (evidence == "accepted") native.ReturnsAsync(true);
            else native.ThrowsAsync(new HttpRequestException("reply lost"));
            var request = () => MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, kind, cfg, default);
            if (evidence == "accepted") (await request()).Success.Should().BeTrue();
            else await Assert.ThrowsAsync<HttpRequestException>(async () => await request());
        }
        var plan = await Preview(operation);
        var result = plan.OperationResults.Single();
        result.Uninspectable.Should().Be(evidence == "accepted" ? 0 : 1);
        if (evidence != "accepted") result.State.Should().NotBe("ready");
        else result.State.Should().Be("ready");
        if (evidence != "accepted") plan.CandidateCount.Should().Be(0);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), evidence == "legacy" ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData("ErrorRecovery")]
    [InlineData("RepairPaused")]
    public async Task MaintenanceRejectedRecheckBackoffIsNotARecoveredRun(string kind)
    {
        var operation = Enum.Parse<MaintenanceOperation>(kind);
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        cfg.Enabled = true; cfg.MaxPerRun = 5;
        ClientConfig.Maintenance.Repair.Enabled = true;
        ClientConfig.Maintenance.Repair.RecheckIncomplete = true;
        var first = AddTorrent(); first.State = kind == "ErrorRecovery" ? "error" : "pausedDL";
        first.Progress = .5; first.AmountLeft = 2;
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var failed = await Apply(await Preview(operation));
        failed.Failed.Should().Be(1);
        var receipt = MaintenanceRecovery.Read(_db, first, kind);
        receipt.Stage.Should().Be("rejected");
        var deferred = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, first, kind, cfg, default);
        deferred.VerificationIncomplete.Should().BeTrue(); deferred.Deferred.Should().BeTrue();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());

        var backoff = await Preview(operation);
        backoff.OperationResults.Single().Uninspectable.Should().Be(1);
        backoff.CandidateCount.Should().Be(0);
        (await Apply(backoff)).Result.Should().Be("partial", "a no-action retry hold cannot verify the prior failed execution");
        var sibling = AddTorrent("sibling", "sibling.mkv"); sibling.State = first.State;
        sibling.Progress = .5; sibling.AmountLeft = 2;
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var next = await Preview(operation);
        next.OperationResults.Single().Uninspectable.Should().Be(1);
        next.Actions.Should().ContainSingle().Which.TorrentHash.Should().Be(sibling.Hash);
        var run = await Apply(next);
        run.Result.Should().Be("partial"); run.Applied.Should().Be(1); run.Failed.Should().Be(0);
        _client.Verify(c => c.RecheckTorrentsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { sibling.Hash })), It.IsAny<CancellationToken>()), Times.Once());

        var now = DateTimeOffset.UtcNow;
        sibling.State = "checkingUP"; MaintenanceRecovery.Observe(_db, sibling, kind, false, cfg, now);
        sibling.State = "uploading"; MaintenanceRecovery.Observe(_db, sibling, kind, false, cfg, now.AddSeconds(1));
        receipt.RequestedAt = now.AddMinutes(-cfg.RetryMinutes - 1);
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", first.Hash, "recovery:" + kind), receipt);
        var retry = await Preview(operation);
        retry.OperationResults.Single().Uninspectable.Should().Be(0);
        retry.Actions.Should().ContainSingle().Which.TorrentHash.Should().Be(first.Hash);
        (await Apply(retry)).Result.Should().Be("success");
        MaintenanceRecovery.Read(_db, first, kind).DispatchConfirmed.Should().BeTrue();
        _client.Verify(c => c.RecheckTorrentsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { first.Hash })), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task RejectedRecoveryOmittedByActionBudgetRemainsIncomplete()
    {
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        cfg.Enabled = true; cfg.MaxPerRun = 1;
        var sibling = AddTorrent("first", "first.mkv"); sibling.State = "error";
        var rejected = AddTorrent("rejected", "rejected.mkv"); rejected.State = "error";
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, rejected, "ErrorRecovery", cfg, default)).Success.Should().BeFalse();
        var receipt = MaintenanceRecovery.Read(_db, rejected, "ErrorRecovery");
        receipt.RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-cfg.RetryMinutes - 1);
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", rejected.Hash, "recovery:ErrorRecovery"), receipt);
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var plan = await Preview(MaintenanceOperation.ErrorRecovery);
        plan.Actions.Should().ContainSingle().Which.TorrentHash.Should().Be(sibling.Hash);
        plan.OperationResults.Single().Uninspectable.Should().Be(1);
        var run = await Apply(plan);
        run.Result.Should().Be("partial"); run.Applied.Should().Be(1);
        MaintenanceRecovery.Read(_db, rejected, "ErrorRecovery").Stage.Should().Be("rejected");
    }

    [Theory]
    [InlineData("ErrorRecovery", "error")]
    [InlineData("ErrorRecovery", "uploading")]
    [InlineData("RepairPaused", "pausedDL")]
    public async Task MalformedExactRecoveryReceiptDoesNotAbortIndependentMaintenance(string kind, string malformedState)
    {
        var operation = Enum.Parse<MaintenanceOperation>(kind);
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        ClientConfig.Maintenance.Repair.Enabled = true;
        ClientConfig.Maintenance.Repair.RecheckIncomplete = true;
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.PrivateTagging)] = new() { Enabled = true };
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "private";
        var malformed = AddTorrent(); malformed.State = malformedState; malformed.Progress = .5; malformed.AmountLeft = 2;
        var key = MaintenancePersistence.Key("one", malformed.Hash, "recovery:" + kind);
        const string broken = "{invalid receipt";
        _db.MaintenanceState.Add(new() { Key = key, Data = broken }); _db.SaveChanges();
        var sibling = AddTorrent("sibling", "sibling.mkv"); sibling.State = kind == "ErrorRecovery" ? "error" : "pausedDL";
        sibling.Progress = .5; sibling.AmountLeft = 2;
        var tagOnly = AddTorrent("tag", "tag.mkv"); tagOnly.IsPrivate = true; tagOnly.State = "uploading";
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> _, List<string> tags, CancellationToken _) => tagOnly.Tags = string.Join(",", tags)).ReturnsAsync(true);
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var plan = await _maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [operation, MaintenanceOperation.PrivateTagging] });
        plan.OperationResults.Single(r => r.Operation == operation).Uninspectable.Should().Be(1);
        plan.Actions.Should().Contain(a => a.Kind == MaintenanceActionKind.Recheck && a.TorrentHash == sibling.Hash);
        plan.Actions.Should().Contain(a => a.Kind == MaintenanceActionKind.AddTag && a.TorrentHash == tagOnly.Hash);
        plan.Actions.Should().NotContain(a => a.TorrentHash == malformed.Hash);
        var run = await Apply(plan);
        run.Result.Should().Be("partial"); run.Applied.Should().Be(1); run.Failed.Should().Be(0);
        run.OperationResults.Single(r => r.Operation == operation).Uninspectable.Should().BeGreaterThan(0);
        _client.Verify(c => c.AddTagsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { tagOnly.Hash })), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never(), "an unreadable same-client receipt could represent an active recheck");
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(broken);
        MaintenanceRecovery.Read(_db, sibling, kind).Stage.Should().Be("new");
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("rejected-healthy")]
    [InlineData("unknown")]
    [InlineData("accepted")]
    public async Task RecoveryTimeoutCannotTurnDefinitiveRejectionIntoUnconfirmedDispatch(string outcome)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        cfg.Enabled = true; cfg.RetryMinutes = 120; cfg.RecheckTimeoutMinutes = 60; cfg.HealthyResetMinutes = 5;
        var native = _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()));
        if (outcome == "unknown") native.ThrowsAsync(new HttpRequestException("reply lost"));
        else native.ReturnsAsync(outcome == "accepted");
        Task<SafeDeletionResult> Request() => MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default);
        if (outcome == "unknown") await Assert.ThrowsAsync<HttpRequestException>(async () => await Request());
        else (await Request()).Success.Should().Be(outcome == "accepted");
        var first = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        var now = DateTimeOffset.UtcNow;
        first.RequestedAt = now.AddMinutes(-cfg.RetryMinutes - 1);
        first.DispatchStartedAt = first.RequestedAt;
        first.RequestExpiresAt = first.RequestedAt.Value.AddMinutes(cfg.RecheckTimeoutMinutes);
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, key, first);
        var healthy = outcome == "rejected-healthy";
        if (healthy) torrent.State = "uploading";
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", !healthy, cfg, now);
        var observed = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        observed.Stage.Should().Be(outcome.StartsWith("rejected", StringComparison.Ordinal) ? "rejected" : "unconfirmed");
        if (healthy)
        {
            for (var minute = 1; minute <= cfg.HealthyResetMinutes; minute++)
                MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, now.AddMinutes(minute));
            MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Stage.Should().Be("new");
            _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
            return;
        }
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var retry = await Request();
        if (outcome == "rejected")
        {
            observed.Attempts.Should().Be(0, "definitive rejection refunded the attempt");
            retry.Success.Should().BeTrue();
            MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").DispatchConfirmed.Should().BeTrue();
            _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
        else
        {
            retry.Deferred.Should().BeTrue(); retry.VerificationIncomplete.Should().BeTrue();
            _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveryRejectsStaleCheckingCompletionAndReaddedSnapshot(bool oldIncarnation)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = "fixture-endpoint";
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:fixture-endpoint|recovery:ErrorRecovery");
        var receipt = new RecoveryIncident
        {
            AddedOn = oldIncarnation ? torrent.AddedOn + 1 : torrent.AddedOn,
            EndpointBinding = torrent.EndpointBinding,
            Stage = "requested",
            RequestedAt = now,
            DispatchStartedAt = now.AddTicks(10),
            DispatchConfirmed = false,
            RequestExpiresAt = now.AddHours(1),
            Attempts = 1
        };
        MaintenancePersistence.Write(_db, key, receipt);
        var prior = MaintenancePersistence.ReadRaw(_db, key);
        torrent.State = "checkingUP";
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, now.AddTicks(9)).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(prior);
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, now.AddTicks(10)).Should().BeFalse("an equal timestamp does not prove a later observation");
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(prior);
        torrent.AddedOn = receipt.AddedOn;
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, now.AddTicks(30)).Should().BeTrue();
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").CheckingAt.Should().Be(now.AddTicks(30));
        prior = MaintenancePersistence.ReadRaw(_db, key);
        torrent.State = "error";
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, now.AddTicks(20)).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(prior);
        MaintenanceRecovery.CanRecycle(MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery"), cfg, now.AddDays(10)).Should().BeFalse();
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, now.AddTicks(40)).Should().BeTrue();
        var completed = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        completed.CompletedAt.Should().Be(now.AddTicks(40)); completed.Stage.Should().Be("recurring"); completed.DispatchConfirmed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupersededPreparedRecheckCannotDispatchWithOrWithoutProtectionCallback(bool withProtection)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            entered.TrySetResult(); await release.Task; return torrent;
        });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        Func<TorrentInfo, CancellationToken, Task<bool>>? protect = withProtection ? (_, _) => Task.FromResult(true) : null;
        var request = MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default, protect);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
            var newer = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
            newer.DispatchPending.Should().BeTrue(); newer.DispatchStartedAt.Should().BeNull();
            newer.Attempts++; newer.RequestedAt = DateTimeOffset.UtcNow.AddTicks(1);
            MaintenancePersistence.Write(_db, key, newer);
            var raw = MaintenancePersistence.ReadRaw(_db, key);
            release.TrySetResult();
            var result = await request;
            result.Deferred.Should().BeTrue(); result.VerificationIncomplete.Should().BeTrue();
            MaintenancePersistence.ReadRaw(_db, key).Should().Be(raw);
            _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedOnlyRecheckCannotBeConfirmedAndExpiredPreparationCannotDispatch(bool expire)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            entered.TrySetResult(); await release.Task; return torrent;
        });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var request = MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
            var prepared = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
            var raw = MaintenancePersistence.ReadRaw(_db, key);
            var oldState = torrent.State;
            torrent.State = "checkingUP";
            MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, prepared.RequestedAt!.Value.AddTicks(1)).Should().BeFalse();
            MaintenancePersistence.ReadRaw(_db, key).Should().Be(raw);
            torrent.State = oldState;
            if (expire)
            {
                MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, prepared.RequestExpiresAt!.Value.AddTicks(1)).Should().BeTrue();
                var expired = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
                expired.Stage.Should().Be("rejected"); expired.Attempts.Should().Be(0); expired.DispatchPending.Should().BeFalse();
            }
            release.TrySetResult();
            var result = await request;
            result.Success.Should().Be(!expire);
            _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), expire ? Times.Never() : Times.Once());
            if (expire)
            {
                var rejected = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
                rejected.RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-cfg.RetryMinutes - 1);
                rejected.LastObserved = DateTimeOffset.UtcNow.AddMinutes(-1);
                MaintenancePersistence.Write(_db, key, rejected);
                (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default)).Success.Should().BeTrue();
            }
            MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").DispatchConfirmed.Should().BeTrue();
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false, "unchanged")]
    [InlineData(true, "unchanged")]
    [InlineData(false, "completed")]
    [InlineData(true, "completed")]
    [InlineData(false, "superseded")]
    [InlineData(true, "superseded")]
    [InlineData(false, "token-replaced")]
    [InlineData(true, "token-replaced")]
    public async Task NativeRecheckDispositionMergesOnlyExactInFlightClaim(bool accepted, string observation)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).Returns(async () =>
        {
            entered.TrySetResult(); await release.Task; return accepted;
        });
        var request = MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
            var admitted = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
            admitted.DispatchPending.Should().BeFalse(); admitted.DispatchStartedAt.Should().NotBeNull(); admitted.DispatchToken.Should().NotBeNullOrEmpty();
            var stamp = admitted.DispatchStartedAt!.Value.AddTicks(10);
            if (observation == "completed")
            {
                torrent.State = "checkingUP"; MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, stamp).Should().BeTrue();
                torrent.State = "error"; stamp = stamp.AddTicks(10);
            }
            MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, stamp).Should().BeTrue();
            if (observation is "superseded" or "token-replaced")
            {
                var newer = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
                if (observation == "superseded")
                {
                    newer.RequestedAt = stamp.AddTicks(10); newer.DispatchStartedAt = null; newer.DispatchPending = true;
                    newer.DispatchConfirmed = false; newer.Attempts++;
                }
                newer.DispatchToken = Guid.NewGuid().ToString("N");
                MaintenancePersistence.Write(_db, key, newer);
            }
            var observedRaw = MaintenancePersistence.ReadRaw(_db, key);
            release.TrySetResult();
            var result = await request;
            result.Success.Should().Be(accepted && observation is not ("superseded" or "token-replaced"));
            if (observation is "superseded" or "token-replaced") MaintenancePersistence.ReadRaw(_db, key).Should().Be(observedRaw);
            else
            {
                var merged = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
                merged.LastObserved.Should().Be(stamp);
                merged.Attempts.Should().Be(accepted || observation == "completed" ? 1 : 0);
                merged.Stage.Should().Be(observation == "completed" ? "recurring" : accepted ? "requested" : "rejected");
                merged.DispatchConfirmed.Should().Be(accepted || observation == "completed");
                if (observation == "completed") merged.CompletedAt.Should().Be(stamp);
            }
            _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once());
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmittedOrLegacyUnknownRecheckCannotReplayBeforePositiveObservation(bool legacy)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true;
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        if (legacy)
        {
            _db.MaintenanceState.Add(new()
            {
                Key = key,
                Data = JsonConvert.SerializeObject(new { Stage = "requested", RequestedAt = now.AddTicks(-10), torrent.AddedOn, Attempts = 1 })
            });
            _db.SaveChanges();
        }
        else MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            Stage = "requested",
            AddedOn = torrent.AddedOn,
            RequestedAt = now.AddTicks(-10),
            DispatchStartedAt = now,
            DispatchPending = false,
            DispatchConfirmed = false,
            Attempts = 1
        });
        var result = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default);
        result.Deferred.Should().BeTrue(); result.VerificationIncomplete.Should().BeTrue();
        torrent.State = "checkingUP";
        if (!legacy) MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, now.AddTicks(-1)).Should().BeFalse();
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, cfg, now.AddTicks(1)).Should().BeTrue();
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").DispatchConfirmed.Should().BeTrue();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContradictoryPreparedReceiptCannotRefundOrReplay(bool confirmed)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        var cfg = ClientConfig.Maintenance.ErrorRecovery; cfg.Enabled = true;
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            Stage = "requested",
            AddedOn = torrent.AddedOn,
            RequestedAt = now.AddHours(-2),
            RequestExpiresAt = now.AddHours(-1),
            DispatchPending = true,
            DispatchStartedAt = confirmed ? null : now.AddHours(-2),
            DispatchConfirmed = confirmed,
            Attempts = 1
        });
        var raw = MaintenancePersistence.ReadRaw(_db, key);
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, now).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(raw);
        var result = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default);
        result.Deferred.Should().BeTrue(); result.VerificationIncomplete.Should().BeTrue();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task FreshExplicitExitRetiresPreparedClaimBeforeNativeDispatch()
    {
        var torrent = AddTorrent(); torrent.Category = "recheck";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            entered.TrySetResult(); await release.Task; return torrent;
        });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var request = MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ExplicitRecheck", new(), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var prepared = MaintenanceRecovery.Read(_db, torrent, "ExplicitRecheck");
            var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ExplicitRecheck");
            MaintenanceRecovery.ObserveExplicitExits(_db, "one", [], "recheck", prepared.RequestedAt!.Value.AddTicks(1)).Should().BeTrue();
            MaintenancePersistence.ReadRaw(_db, key).Should().BeNull();
            release.TrySetResult();
            var result = await request;
            result.Deferred.Should().BeTrue(); result.VerificationIncomplete.Should().BeTrue();
            MaintenancePersistence.ReadRaw(_db, key).Should().BeNull();
            _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public void KnownDifferentLegacyEndpointDoesNotBlockOrEraseCurrentRecoveryScope()
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = new string('A', 64); torrent.Category = null!;
        var legacyKey = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ExplicitRecheck");
        var currentKey = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + torrent.EndpointBinding + "|recovery:ExplicitRecheck");
        var now = DateTimeOffset.UtcNow;
        MaintenancePersistence.Write(_db, legacyKey, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            EndpointBinding = new string('B', 64),
            Stage = "requested",
            RequestedAt = now.AddMinutes(1),
            Attempts = 1
        });
        var legacy = MaintenancePersistence.ReadRaw(_db, legacyKey);
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", [torrent], "recheck", now).Should().BeTrue();
        MaintenancePersistence.ReadRaw(_db, currentKey).Should().BeNull();
        MaintenancePersistence.ReadRaw(_db, legacyKey).Should().Be(legacy);
        torrent.Category = "recheck"; torrent.State = "checkingUP";
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", [torrent], "recheck", now).Should().BeTrue();
        MaintenancePersistence.ReadRaw(_db, currentKey).Should().BeNull();
        MaintenancePersistence.Write(_db, currentKey, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            EndpointBinding = torrent.EndpointBinding,
            Stage = "requested",
            RequestedAt = now.AddSeconds(-1),
            Attempts = 1
        });
        var other = AddTorrent("other", "other.mkv"); other.EndpointBinding = torrent.EndpointBinding;
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", [other], "recheck", now).Should().BeTrue();
        MaintenancePersistence.ReadRaw(_db, currentKey).Should().BeNull();
        MaintenancePersistence.ReadRaw(_db, legacyKey).Should().Be(legacy);
    }

    [Fact]
    public async Task ProtectionInspectionCannotConfirmARecheckClaimedAfterNativeInventoryStarted()
    {
        var torrent = AddTorrent(); torrent.State = "checkingUP";
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        string? raw = null;
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (raw == null)
            {
                var now = DateTimeOffset.UtcNow;
                MaintenancePersistence.Write(_db, key, new RecoveryIncident
                {
                    Stage = "requested",
                    AddedOn = torrent.AddedOn,
                    RequestedAt = now,
                    DispatchStartedAt = now,
                    DispatchConfirmed = false,
                    Attempts = 1
                });
                raw = MaintenancePersistence.ReadRaw(_db, key);
            }
            return [torrent];
        });
        using (var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance))
            await Inspect(automation, default);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(raw);
        using (var fresh = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance))
            await Inspect(fresh, default);
        var state = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        state.Stage.Should().Be("checking"); state.DispatchConfirmed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TorrentProcessorCannotCompleteRecheckFromInventoryStartedBeforeChecking(bool categoryScan)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        _config.Settings.Tagless = true;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        string? raw = null;
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (raw == null)
            {
                var now = DateTimeOffset.UtcNow;
                MaintenancePersistence.Write(_db, key, new RecoveryIncident
                {
                    Stage = "checking",
                    AddedOn = torrent.AddedOn,
                    RequestedAt = now.AddMinutes(-1),
                    DispatchStartedAt = now.AddMinutes(-1),
                    DispatchConfirmed = true,
                    FullCheckObserved = true,
                    CheckingAt = now,
                    LastObserved = now,
                    Attempts = 1
                });
                raw = MaintenancePersistence.ReadRaw(_db, key);
            }
            return [torrent];
        });
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, _db, _config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new DatabaseRestartCoordinator());
        Task Process() => categoryScan ? processor.ProcessTorrentsAsync("movies") : processor.ProcessTorrentAsync(torrent.Hash);
        await Assert.ThrowsAsync<TorrentProcessingDeferredException>(Process);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(raw);
        await Process();
        var state = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        state.Stage.Should().Be("recurring"); state.CompletedAt.Should().BeAfter(state.CheckingAt!.Value);
    }

    [Fact]
    public async Task Recheck_PreDispatchRejectionRefundsClaimButUnknownOutcomeDoesNot()
    {
        var torrent = AddTorrent(); torrent.State = "error";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        _client.SetupSequence(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MutationNotDispatchedException("Settings changed before dispatch."))
            .ThrowsAsync(new HttpRequestException("Response was lost."));

        var cfg = new ErrorRecoveryConfig();
        var result = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default);
        result.Deferred.Should().BeTrue();
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Attempts.Should().Be(0);
        await FluentActions.Awaiting(() => MaintenanceRecovery.RequestWithResultAsync(
            _db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default)).Should().ThrowAsync<HttpRequestException>();
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Stage.Should().Be("requested");
    }

    [Fact]
    public async Task MaintenanceRechecks_DeferAfterTheFirstClaimWithoutReportingFailure()
    {
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        ClientConfig.Maintenance.ErrorRecovery.MaxPerRun = 5;
        AddTorrent().State = "error";
        AddTorrent("second", "second.mkv").State = "error";
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var plan = await Preview(MaintenanceOperation.ErrorRecovery);
        plan.CandidateCount.Should().Be(2);
        var run = await Apply(plan);
        run.Applied.Should().Be(1);
        run.Skipped.Should().Be(1);
        run.Failed.Should().Be(0);
        run.SkippedReasons.Should().ContainSingle().Which.Should().Contain("deferred");
    }

    [Fact]
    public async Task FileEnumerationFailure_IsIncomplete()
    {
        AddTorrent();
        _client.Setup(c => c.GetTorrentFilesAsync("abc", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException());
        (await _inventory.BuildAsync()).IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task EmptySuccessfulClient_IsComplete()
        => (await _inventory.BuildAsync()).IsComplete.Should().BeTrue();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredClientUnavailable_BlocksOwnership(bool disabled)
    {
        _config.TorrentClients["two"] = new() { Host = "other", Disabled = disabled };
        (await _inventory.BuildAsync()).IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task DisabledOwner_BlocksOrphanMovesWithoutConnectingIt()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        File.WriteAllText(Path.Combine(_root, "orphan.mkv"), "other client's data");
        _config.TorrentClients["disabled"] = new() { Host = "fixture", Disabled = true };
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeFalse();
        inventory.Warnings.Should().Contain(w => w.Contains("Disabled client ownership"));
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.CriticalErrors.Should().BeEmpty();
        plan.OperationResults.Should().Contain(r => r.Operation == MaintenanceOperation.OrphanScan && r.State == "blocked"
            && r.Reason != null && r.Reason.Contains("client-disabled") && r.Reason.Contains("Disabled client ownership is unknown"));
        (await Apply(plan)).Applied.Should().Be(0);
        File.ReadAllText(Path.Combine(_root, "orphan.mkv")).Should().Be("other client's data");
        _registry.Verify(r => r.GetClient("disabled"), Times.Never);
    }

    [Fact]
    public async Task MissingFileCapability_BlocksOwnership()
    {
        _client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.None);
        (await _inventory.BuildAsync()).IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OrphanApply_RechecksFailuresAndNewOwners(bool newOwner, bool recycling)
    {
        ClientConfig.Maintenance.RecycleBin.Enabled = recycling;
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var path = Path.Combine(_root, "movie.mkv");
        File.WriteAllText(path, "data");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.CandidateCount.Should().Be(1);
        if (newOwner) AddTorrent();
        else _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException());
        var run = await Apply(plan);
        (run.Failed + run.Skipped).Should().Be(1);
        File.Exists(path).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrphanApply_RechecksFileRenameWithUnchangedTorrentMetadata(bool recycling)
    {
        ClientConfig.Maintenance.RecycleBin.Enabled = recycling;
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        AddTorrent("owner", "original.mkv");
        var path = Path.Combine(_root, "orphan.mkv");
        File.WriteAllText(path, "data");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.CandidateCount.Should().Be(1);
        _files["owner"] = [new() { Name = "orphan.mkv", Size = 4 }];
        (await Apply(plan)).Should().Match<MaintenanceRunSummary>(run => run.Failed + run.Skipped == 1);
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public void CategoryHnr_WithUnrelatedTracker_IsStillProtected()
    {
        var torrent = AddTorrent(); torrent.Ratio = 0.2;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        ClientConfig.CategorySeeding.Protection!.MinimumRatio = 1;
        ClientConfig.Trackers = [new() { Uri = "https://unrelated.example/announce" }];
        _seeding.HnrAllowsDelete(torrent, []).Should().BeFalse();
    }

    [Theory]
    [InlineData("and", 1, 86400, 1, 10, false)]
    [InlineData("or", 1, 86400, 1, 10, true)]
    [InlineData("disabled", 0, 0, 1, 10, true)]
    [InlineData("and", 0, 0, 0.01, 10, true)]
    [InlineData("and", 0.5, 0, 0.5, 10, false)]
    [InlineData("and", 1, 86400, 1, 86401, false)]
    public void SharedHnrDecision_RespectsModesAndPartialThresholds(string mode, double ratio, long time, double progress, int seedTime, bool allowed)
    {
        var torrent = AddTorrent(); torrent.Ratio = ratio; torrent.SeedingTime = seedTime; torrent.Progress = progress;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = mode != "disabled", CompletionMode = mode == "disabled" ? "or" : mode, AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        ClientConfig.CategorySeeding.Protection!.MinimumRatio = 1;
        ClientConfig.CategorySeeding.Protection!.MinimumSeedHours = time / 3600.0;
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        if (allowed) ObserveHnrThroughGrace(torrent, trackers);
        _seeding.HnrAllowsDelete(torrent, trackers).Should().Be(allowed);
    }

    [Fact]
    public void TrackerUnsetValues_InheritCategoryAndBuffer()
    {
        var torrent = AddTorrent(); torrent.SeedingTime = 86400;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        ClientConfig.CategorySeeding.Protection!.MinimumSeedHours = 24;
        ClientConfig.CategorySeeding.Protection!.AdditionalSeedHours = 60 / 3600.0;
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example/announce", Priority = 1 }];
        _seeding.HnrAllowsDelete(torrent, [new() { Url = "https://tracker.example/announce" }]).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EmptyTrackerHost_DoesNotBypassCategoryHnr(string? url)
    {
        var torrent = AddTorrent();
        torrent.Ratio = 0.2;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        ClientConfig.CategorySeeding.Protection!.MinimumRatio = 1;
        _seeding.HnrAllowsDelete(torrent, [new() { Url = url!, Msg = "unregistered torrent" }]).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recycling_RollsBackRejectedOrCancelledRemoval(bool cancelled)
    {
        AddTorrent();
        if (cancelled) _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());
        else _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync());
        result.Success.Should().BeFalse();
        result.ContentPreserved.Should().BeTrue();
        result.NativeDeletionFailed.Should().BeTrue();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        if (cancelled) result.Error.Should().Contain("uncertain");
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [SkippableFact]
    public async Task Recycling_PublishedCopyWithFailedSourceDeletion_StaysPausedAndReportsRecoveryPath()
    {
        if (!OperatingSystem.IsLinux()) { Skip.If(true, "Requires Linux filesystem permissions."); return; }
        Skip.If(Environment.UserName == "root", "Requires a user subject to filesystem permissions.");
        Skip.If(!Directory.Exists("/dev/shm"), "Requires a separate writable filesystem.");
        var recycle = Path.Combine("/dev/shm", "torrentarr-recycle-test-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(_root, "bundle");
        Directory.CreateDirectory(source);
        var torrent = AddTorrent(filename: "bundle/movie.mkv");
        torrent.State = "downloading";
        ClientConfig.Maintenance.RecycleBin.Path = recycle;
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { torrent.State = "stoppedDL"; return true; });
        // A read-only parent permits copying its file but prevents unlinking it.
        var inventory = await _inventory.BuildAsync();
        var originalMode = File.GetUnixFileMode(source);
        try
        {
            File.SetUnixFileMode(source, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var result = await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, inventory);
            result.Success.Should().BeFalse();
            result.ExecutionFailed.Should().BeTrue();
            result.ContentPreserved.Should().BeFalse(result.Error);
            result.Error.Should().Contain("Unable to restore").And.Contain(recycle);
            Directory.EnumerateFiles(recycle, "*", SearchOption.AllDirectories).Select(File.ReadAllText).Should().Contain("data");
            _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            File.SetUnixFileMode(source, originalMode);
            if (Directory.Exists(recycle)) Directory.Delete(recycle, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecycleMove_CollisionPreservesBothPaths(bool directory)
    {
        var source = Path.Combine(_root, "original");
        var destination = Path.Combine(_root, "recreated");
        if (directory)
        {
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);
        }
        var sourceFile = directory ? Path.Combine(source, "file") : source;
        var destinationFile = directory ? Path.Combine(destination, "file") : destination;
        File.WriteAllText(sourceFile, "original data");
        File.WriteAllText(destinationFile, "new data");
        var move = typeof(SafeDeletionService).GetMethod("MoveToRecycleAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var entry = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Prepare("one", source, destination, _root);
        await FluentActions.Awaiting(() => (Task<long>)move.Invoke(_deletion, [source, destination, CancellationToken.None, entry.Key, (Action)(() => { })])!)
            .Should().ThrowAsync<IOException>();
        File.ReadAllText(sourceFile).Should().Be("original data");
        File.ReadAllText(destinationFile).Should().Be("new data");
        Directory.EnumerateFileSystemEntries(_root, "*.partial").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recycling_StopsActiveTorrentBeforeMoving_AndResumesAfterRejectedRemoval(bool accepted)
    {
        var torrent = AddTorrent();
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        torrent.Progress = 0.5;
        torrent.AmountLeft = 2;
        torrent.State = "downloading";
        string? contentAtPause = null, contentAtResume = null;
        bool? stoppedAtDelete = null, fileExistedAtDelete = null;
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                contentAtPause = File.ReadAllText(Path.Combine(_root, "movie.mkv"));
                if (accepted) torrent.State = "stoppedDL";
                return accepted;
            });
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                stoppedAtDelete = torrent.IsStopped;
                fileExistedAtDelete = File.Exists(Path.Combine(_root, "movie.mkv"));
                return false;
            });
        _client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                contentAtResume = File.Exists(Path.Combine(_root, "movie.mkv"))
                    ? File.ReadAllText(Path.Combine(_root, "movie.mkv")) : null;
                return true;
            });
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync());
        contentAtPause.Should().Be("data");
        if (accepted)
        {
            stoppedAtDelete.Should().BeTrue();
            fileExistedAtDelete.Should().BeFalse();
            contentAtResume.Should().Be("data");
        }
        result.Success.Should().BeFalse();
        result.ContentPreserved.Should().BeTrue();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), accepted ? Times.Once() : Times.Never());
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), accepted ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("native-after-rejection", false)]
    [InlineData("protection-after-rejection", false)]
    [InlineData("native-during-proof", false)]
    [InlineData("cooldown-after-rejection", false)]
    [InlineData("storage-after-rejection", false)]
    [InlineData("unchanged", true)]
    public async Task RecycleRollbackResumesOnlyWithCurrentNativeProtection(string scenario, bool allowed)
    {
        var torrent = AddTorrent(); torrent.Progress = .5; torrent.AmountLeft = 2; torrent.State = "downloading";
        torrent.RatioLimit = scenario == "protection-after-rejection" ? 10 : -1;
        torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        torrent.ShareLimitsMode = "MatchAny"; torrent.ShareLimitAction = "RemoveWithContent";
        ClientConfig.Trackers = [new() { Uri = "https://protected.example", Protection = new() { Enabled = true, CompletionMode = "time", MinimumSeedHours = 48 } }];
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var copy = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
            copy.ClientInstanceId = torrent.ClientInstanceId; copy.EndpointBinding = torrent.EndpointBinding;
            return copy;
        });
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => torrent.State = "stoppedDL").ReturnsAsync(true);
        var rejected = false; var checkedAfterRestore = false;
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            rejected = true;
            if (scenario == "native-after-rejection") torrent.RatioLimit = 0;
            if (scenario == "storage-after-rejection") MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(torrent),
                new PauseOwnership { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding });
            return false;
        });
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (rejected && File.Exists(Path.Combine(_root, "movie.mkv")))
            {
                checkedAfterRestore = true;
                if (scenario == "native-during-proof") torrent.RatioLimit = 0;
            }
            var protection = rejected && scenario == "protection-after-rejection";
            return [new TorrentTracker { Url = protection ? "https://protected.example/announce" : "https://public.example/announce", Status = 2,
                MinAnnounce = rejected && scenario == "cooldown-after-rejection" ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() : null }];
        });
        _client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());
        rejected.Should().BeTrue();
        result.Success.Should().BeFalse(); result.ContentPreserved.Should().BeTrue();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
        checkedAfterRestore.Should().BeTrue();
        var ownership = MaintenancePersistence.Read<PauseOwnership>(_db, MaintenancePersistence.Key("one", torrent.Hash, "routine-pause"));
        ownership.Owned.Should().BeTrue("the native resume was not yet observed, even when acknowledged");
    }

    [Theory]
    [InlineData("lost-reply", false)]
    [InlineData("unknown", false)]
    [InlineData("acknowledged", false)]
    [InlineData("refused", false)]
    [InlineData("known-unsent", false)]
    [InlineData("lost-reply", true)]
    public async Task RecycleRollbackResumeUsesDurableExactReceiptBeforeDispatch(string outcome, bool removalUnsent)
    {
        var torrent = AddTorrent(); torrent.Progress = .5; torrent.AmountLeft = 2; torrent.State = "downloading";
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        if (removalUnsent) torrent.EndpointBinding = "fixture-endpoint";
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => torrent.State = "stoppedDL").ReturnsAsync(true);
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (removalUnsent) throw new MutationNotDispatchedException("Synthetic removal not admitted.");
            return false;
        });
        var key = MaintenancePersistence.Key("one", torrent.Hash, torrent.EndpointBinding == null ? "state-command" : $"endpoint:{torrent.EndpointBinding}|state-command");
        var marker = MaintenancePersistence.Key("one", torrent.Hash, "routine-pause");
        TorrentStateCommands.Receipt ReadReceipt() => JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(
            _db.MaintenanceState.AsNoTracking().Single(row => row.Key == key).Data)!;
        TorrentStateCommands.Receipt? atDispatch = null;
        bool markedAtDispatch = false;
        _client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            atDispatch = ReadReceipt();
            markedAtDispatch = MaintenancePersistence.Read<PauseOwnership>(_db, marker).Owned;
            if (outcome == "lost-reply") throw new HttpRequestException("Synthetic lost rollback resume response.");
            if (outcome == "known-unsent") throw new MutationNotDispatchedException("Synthetic admission retired before resume.");
            if (outcome == "refused") FailureObservation.Record(FailureDiagnostics.Create("torrent client", "resume", "http-rejected", 403));
            return outcome == "acknowledged";
        });
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());
        result.Success.Should().BeFalse(result.Error);
        result.ContentPreserved.Should().BeTrue();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        atDispatch.Should().NotBeNull();
        atDispatch!.Kind.Should().Be(TorrentStateCommands.RoutineResume);
        atDispatch.Stage.Should().Be("dispatching");
        atDispatch.AddedOn.Should().Be(torrent.AddedOn);
        atDispatch.EndpointBinding.Should().Be(torrent.EndpointBinding);
        markedAtDispatch.Should().BeTrue();
        var receipt = ReadReceipt();
        receipt.ActionId.Should().Be(atDispatch.ActionId);
        receipt.Kind.Should().Be(TorrentStateCommands.RoutineResume);
        receipt.Stage.Should().Be(outcome switch { "acknowledged" => "awaiting-observation", "refused" => "rejected", "known-unsent" => "not-dispatched", _ => "uncertain" });
        var owner = MaintenancePersistence.Read<PauseOwnership>(_db, marker);
        owner.Owned.Should().BeTrue(); owner.Matches(torrent).Should().BeTrue();
        var pending = outcome is "lost-reply" or "unknown" or "acknowledged";
        if (pending)
        {
            result.VerificationIncomplete.Should().BeTrue();
            var restarted = new SafeDeletionService(_registry.Object, _inventory, new PathMappingService(), _config,
                NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
            var deferred = await restarted.RemoveTorrentAsync("one", torrent.Hash, true);
            deferred.Success.Should().BeFalse(); deferred.VerificationIncomplete.Should().BeTrue();
            var retry = await TorrentStateCommands.SetRunningAsync(_db, _config, _registry.Object, _client.Object,
                torrent, true, DateTime.UtcNow.Ticks, default);
            retry.Should().BeFalse();
            _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
            torrent.State = "downloading"; // Only a new positive native observation settles the rollback resume.
            _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var recovered = await restarted.RemoveTorrentAsync("one", torrent.Hash, false);
            recovered.Success.Should().BeTrue(recovered.Error);
            ReadReceipt().Kind.Should().Be(TorrentStateCommands.Delete);
            ReadReceipt().Stage.Should().Be("confirmed");
            MaintenancePersistence.Read<PauseOwnership>(_db, marker).Owned.Should().BeFalse();
            _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        else TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recycling_UncertainRemovalRestoresContentButNeverResumes(bool cancelled)
    {
        var torrent = AddTorrent();
        torrent.Progress = 0.5; torrent.AmountLeft = 2; torrent.State = "downloading";
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { torrent.State = "stoppedDL"; return true; });
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(cancelled ? new OperationCanceledException() : new HttpRequestException("response lost"));
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync());
        result.Success.Should().BeFalse(); result.ContentPreserved.Should().BeTrue();
        result.Error.Should().Contain("Remote removal outcome is uncertain");
        result.Error.Should().NotContain("rejected removal");
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [SkippableFact]
    public async Task Recycling_LostRemovalResponseRestoresTheOriginalHardlink()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(),
            "Requires platform hardlink creation support.");
        var torrent = AddTorrent();
        var original = Path.Combine(_root, "movie.mkv");
        var library = Directory.CreateDirectory(Path.Combine(_root, "fixture-library"));
        var alias = Path.Combine(library.FullName, "copy.mkv");
        await CreateFixtureHardlinkAsync(original, alias);
        var links = new HardlinkInspector();
        Assert.Equal(2, await links.GetLinkCountAsync(original));
        bool? originalAtDispatch = null;
        string? linkedContentAtDispatch = null;
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                originalAtDispatch = File.Exists(original);
                linkedContentAtDispatch = File.ReadAllText(alias);
                throw new HttpRequestException("Fixture lost the admitted response.");
            });

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());

        Assert.False(originalAtDispatch);
        Assert.Equal("data", linkedContentAtDispatch);
        Assert.False(result.Success);
        Assert.True(result.ContentPreserved);
        Assert.Contains("Remote removal outcome is uncertain", result.Error);
        Assert.Equal(2, await links.GetLinkCountAsync(original));
        Assert.Equal("data", File.ReadAllText(original));
        File.WriteAllText(alias, "same inode");
        Assert.Equal("same inode", File.ReadAllText(original));
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task CreateFixtureHardlinkAsync(string original, string alias)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!CreateHardLink(alias, original, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        else
        {
            using var ln = Process.Start(new ProcessStartInfo("ln") { ArgumentList = { original, alias }, UseShellExecute = false })!;
            await ln.WaitForExitAsync();
            Assert.Equal(0, ln.ExitCode);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecyclingWithNewMappedOwnerRestoresContentWithoutDispatchingRemoval(bool inspectable)
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { torrent.State = "pausedUP"; return true; });
        var original = Path.Combine(_root, "movie.mkv");
        var lateOwner = false;
        _config.TorrentClients["two"] = new()
        {
            Host = "second-fixture",
            Maintenance = new() { PathMappings = [new() { ClientPath = "/mirror", LocalPath = _root }] }
        };
        var other = new Mock<ITorrentClient>();
        other.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("two", "fake"));
        other.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        other.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (!lateOwner) return [];
                if (!inspectable) throw new HttpRequestException("Fixture lost the sibling inventory.");
                return [new() { Hash = "other", AddedOn = 1, SavePath = "/mirror", ContentPath = "/mirror/movie.mkv", ReportedDownloadPath = "", Size = 4 }];
            });
        other.Setup(c => c.GetTorrentFilesAsync("other", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Name = "movie.mkv", Size = 4 }]);
        _registry.Setup(r => r.GetClient("two")).Returns(other.Object);
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (!File.Exists(original)) lateOwner = true;
                return [];
            });
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());

        Assert.True(lateOwner);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.False(result.Success);
        Assert.True(result.ContentPreserved);
        Assert.Contains(inspectable ? "another torrent now owns" : "Unable to verify file ownership", result.Error);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(MaintenancePersistence.Read<PauseOwnership>(_db, MaintenancePersistence.Key("one", torrent.Hash, "routine-pause")).Owned);
        Assert.Equal("data", File.ReadAllText(original));
        Assert.Equal("restored", Assert.Single(new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Read()).State);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RecyclingPreservesPhysicalMappedOwners(bool lateOwner, bool multiFile)
    {
        var torrent = AddTorrent();
        var original = Path.Combine(_root, "movie.mkv");
        var alias = Path.Combine(_root, "alias.mkv");
        await CreateFixtureHardlinkAsync(original, alias);
        var other = new TorrentInfo
        {
            Hash = "alias-owner",
            Name = "alias.mkv",
            AddedOn = 7,
            Category = "outside",
            SavePath = "/downloads",
            ContentPath = "/downloads/alias.mkv",
            ReportedDownloadPath = "",
            Size = 4,
            Progress = 1,
            ClientInstanceId = "one"
        };
        _files[other.Hash] = [new() { Name = "alias.mkv", Size = 4, Priority = 1, Progress = 1 }];
        if (multiFile)
        {
            File.WriteAllText(Path.Combine(_root, "second.mkv"), "data");
            torrent.ContentPath = torrent.SavePath;
            torrent.Size = 8;
            _files[torrent.Hash].Add(new() { Name = "second.mkv", Size = 4, Index = 1, Priority = 1, Progress = 1 });
        }
        if (!lateOwner) _torrents.Add(other);
        else _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (!File.Exists(original) && !_torrents.Contains(other)) _torrents.Add(other);
                return [];
            });

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());

        Assert.Equal(!lateOwner, result.Success);
        Assert.True(result.ContentPreserved);
        Assert.Equal("data", File.ReadAllText(original));
        Assert.Equal("data", File.ReadAllText(alias));
        if (multiFile) Assert.Equal("data", File.ReadAllText(Path.Combine(_root, "second.mkv")));
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
            lateOwner ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecyclingRestoresLateAliasedOwnerAfterAcknowledgedRecordRemoval(bool replacedParent)
    {
        var relative = "original/movie.mkv";
        Directory.CreateDirectory(Path.Combine(_root, "original"));
        var torrent = AddTorrent(filename: relative);
        var original = Path.Combine(_root, relative);
        var alias = Path.Combine(_root, "alias.mkv");
        await CreateFixtureHardlinkAsync(original, alias);
        var other = new TorrentInfo
        {
            Hash = "late-owner",
            AddedOn = 7,
            Name = "alias.mkv",
            Category = "outside",
            SavePath = "/downloads",
            ContentPath = "/downloads/alias.mkv",
            ReportedDownloadPath = "",
            Size = 4,
            Progress = 1,
            ClientInstanceId = "one"
        };
        _files[other.Hash] = [new() { Name = "alias.mkv", Size = 4 }];
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                _torrents.Remove(torrent);
                _torrents.Add(other);
                if (replacedParent)
                {
                    Directory.Move(Path.Combine(_root, "original"), Path.Combine(_root, "old"));
                    Directory.CreateDirectory(Path.Combine(_root, "original"));
                }
                return true;
            });

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true,
            await _inventory.BuildAsync());

        Assert.False(result.Success);
        Assert.Equal(!replacedParent, result.ContentPreserved);
        Assert.Equal(!replacedParent, File.Exists(original));
        Assert.Equal("data", File.ReadAllText(alias));
        Assert.Equal("needs-recovery", Assert.Single(new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Read()).State);
        Assert.Contains("acknowledged", result.Error);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task RecyclingNeverPausesReplacementAfterAsyncInspection()
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        var replacement = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        replacement.ClientInstanceId = torrent.ClientInstanceId;
        replacement.AddedOn = torrent.AddedOn + 1;
        replacement.State = "uploading";
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                _torrents.Remove(torrent);
                if (!_torrents.Contains(replacement)) _torrents.Add(replacement);
                return replacement;
            });

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true,
            await _inventory.BuildAsync());

        Assert.False(result.Success);
        Assert.True(result.ContentPreserved);
        Assert.Equal("data", File.ReadAllText(Path.Combine(_root, "movie.mkv")));
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task RecyclingNeverPausesWhenFreshNativeTagsAreUnobserved()
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        torrent.EndpointBinding = new string('A', 64);
        torrent.Tags = "";
        var incomplete = new TorrentInfo
        {
            Hash = torrent.Hash,
            AddedOn = torrent.AddedOn,
            Category = torrent.Category,
            EndpointBinding = torrent.EndpointBinding,
            State = torrent.State,
            SavePath = torrent.SavePath,
            ContentPath = torrent.ContentPath,
            ClientInstanceId = torrent.ClientInstanceId
        };
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(incomplete);

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true,
            await _inventory.BuildAsync());

        Assert.False(result.Success);
        Assert.True(result.ContentPreserved);
        Assert.Equal("data", File.ReadAllText(Path.Combine(_root, "movie.mkv")));
        _client.Verify(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.AtLeastOnce());
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task RecyclingRejectedRemovalDoesNotResumeReplacementTorrent()
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { torrent.State = "pausedUP"; return true; });
        var replacement = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        replacement.ClientInstanceId = torrent.ClientInstanceId;
        replacement.AddedOn = torrent.AddedOn + 1;
        replacement.State = "pausedUP";
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                _torrents.Remove(torrent);
                _torrents.Add(replacement);
                return false;
            });

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());

        Assert.False(result.Success);
        Assert.True(result.ContentPreserved);
        Assert.Equal("data", File.ReadAllText(Path.Combine(_root, "movie.mkv")));
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task CancellationAfterStagingRestoresContentWithoutUnverifiedResume()
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        var original = Path.Combine(_root, "movie.mkv");
        using var cancel = new CancellationTokenSource();
        var staged = false;
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { torrent.State = "pausedUP"; return true; });
        _client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (File.Exists(original)) return [];
                staged = true;
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            });
        var inventory = await _inventory.BuildAsync();

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, inventory, cancel.Token);

        Assert.True(staged);
        Assert.False(result.Success);
        Assert.True(result.ContentPreserved);
        Assert.Equal("data", File.ReadAllText(original));
        Assert.Equal("restored", Assert.Single(new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Read()).State);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(MaintenancePersistence.Read<PauseOwnership>(_db, MaintenancePersistence.Key("one", torrent.Hash, "routine-pause")).Owned);
    }

    [Fact]
    public async Task Recycling_PreservesSourceDirectoriesForReviewedOrphanCleanup()
    {
        var relative = Path.Combine("library", "season", "movie.mkv");
        var source = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        var torrent = AddTorrent(filename: relative.Replace(Path.DirectorySeparatorChar, '/'));

        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());

        result.Success.Should().BeTrue();
        File.Exists(source).Should().BeFalse();
        Directory.Exists(Path.GetDirectoryName(source)).Should().BeTrue();
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("unknown")]
    [InlineData("lost-reply")]
    public async Task RecyclingPauseFailurePreservesReceiptAndNeverMovesBeforeFreshStoppedState(string failure)
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        var first = true;
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (!first) { torrent.State = "pausedUP"; return true; }
            first = false;
            if (failure == "lost-reply") throw new HttpRequestException("Fixture lost native pause response.");
            if (failure == "refused") FailureObservation.Record(FailureDiagnostics.Create("torrent client", "pause", "http-rejected", 403));
            return false;
        });
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().BeFalse(result.Error);
        result.ExecutionFailed.Should().BeTrue();
        result.NativeDeletionFailed.Should().BeFalse();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        var key = MaintenancePersistence.Key("one", torrent.Hash, "state-command");
        var receipt = JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(
            _db.MaintenanceState.AsNoTracking().Single(row => row.Key == key).Data)!;
        receipt.Kind.Should().Be(TorrentStateCommands.RecyclePause);
        receipt.Stage.Should().Be(failure == "refused" ? "rejected" : "uncertain");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        if (failure != "refused")
        {
            // New service instance, same durable database and same still-active torrent.
            var restarted = new SafeDeletionService(_registry.Object, _inventory, new PathMappingService(), _config,
                NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
            var deferred = await restarted.RemoveTorrentAsync("one", torrent.Hash, true);
            deferred.Success.Should().BeFalse();
            deferred.VerificationIncomplete.Should().BeTrue();
            FluentActions.Invoking(() => TorrentStateCommands.RequireKnownRoutineOutcome(_db, torrent)).Should().Throw<TorrentProcessingDeferredException>();
            _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            MaintenancePersistence.Write(_db, key, receipt with { RecordedAt = DateTime.UtcNow.AddSeconds(-31).Ticks });
            var unconfirmed = await restarted.RemoveTorrentAsync("one", torrent.Hash, true);
            unconfirmed.ExecutionFailed.Should().BeTrue();
            unconfirmed.Error.Should().Contain("outcome remains unconfirmed");
            FluentActions.Invoking(() => TorrentStateCommands.RequireKnownRoutineOutcome(_db, torrent,
                observationStartedAt: DateTime.UtcNow.Ticks)).Should().Throw<IOException>().WithMessage("*remains unconfirmed*");
            _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            torrent.State = "pausedUP";
            var recovery = await restarted.RemoveTorrentAsync("one", torrent.Hash, true);
            recovery.Success.Should().BeTrue(recovery.Error);
        }
        else
        {
            var recovery = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
            recovery.Success.Should().BeTrue(recovery.Error);
        }
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(failure == "refused" ? 2 : 1));
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Recycling_DoesNotMoveFilesUntilPauseIsConfirmed()
    {
        var torrent = AddTorrent();
        torrent.State = "downloading";
        using var cancellation = new CancellationTokenSource();
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { cancellation.Cancel(); return true; });
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync(), ct: cancellation.Token);
        result.Success.Should().BeFalse();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recycling_DoesNotResumeAfterSuccessfulOrUncertainRemoval(bool uncertain)
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { torrent.State = "pausedUP"; return true; });
        if (uncertain)
            _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException());
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync());
        result.Success.Should().Be(!uncertain);
        result.ContentPreserved.Should().Be(uncertain);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().Be(uncertain);
        if (uncertain) result.Error.Should().Contain("uncertain");
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("preparing")]
    [InlineData("committed")]
    [InlineData("needs-recovery")]
    [InlineData("restored")]
    [InlineData("purged")]
    public void RecyclePrepareNeverOverwritesAnExistingManifest(string state)
    {
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var destination = Path.Combine(_root, ".recycle", "same-name.mkv");
        var first = ledger.Prepare("one", Path.Combine(_root, "first.mkv"), destination, _root, "first");
        ledger.Write(first with { State = state });
        var original = MaintenancePersistence.ReadRaw(_db, first.Key);
        ledger.Contains("one", destination).Should().BeTrue("even retired destinations cannot be reused");
        ledger.Contains("one", destination + ".different").Should().BeFalse();
        FluentActions.Invoking(() => ledger.Prepare("one", Path.Combine(_root, "second.mkv"), destination, _root, "second"))
            .Should().Throw<IOException>();
        MaintenancePersistence.ReadRaw(_db, first.Key).Should().Be(original);
        ledger.Prepare("one", Path.Combine(_root, "second.mkv"), destination + ".different", _root, "second");
        ledger.Read().Should().HaveCount(2);
    }

    [Fact]
    public void RecyclePrepareDoesNotReplaceUnreadableEvidence()
    {
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var destination = Path.Combine(_root, ".recycle", "unknown.mkv");
        var key = RecycleLedger.Key("one", destination);
        const string original = "{invalid";
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {original})");
        ledger.Contains("one", destination).Should().BeTrue();
        FluentActions.Invoking(() => ledger.Prepare("one", Path.Combine(_root, "source.mkv"), destination, _root))
            .Should().Throw<IOException>();
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
    }

    [Fact]
    public async Task ConcurrentRecyclePrepareHasExactlyOneOwner()
    {
        var database = Path.Combine(_root, "recycle-race.db");
        using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite($"Data Source={database};Pooling=False"))
            .BuildServiceProvider();
        using (var scope = services.CreateScope()) scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
        var ledger = new RecycleLedger(services.GetRequiredService<IServiceScopeFactory>());
        using var barrier = new Barrier(2);
        var destination = Path.Combine(_root, ".recycle", "same-name.mkv");
        Task<RecycleEntry?> Attempt(string name) => Task.Run(() =>
        {
            barrier.SignalAndWait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            try { return ledger.Prepare("one", Path.Combine(_root, name), destination, _root, name); }
            catch (IOException) { return null; }
        });
        var results = await Task.WhenAll(Attempt("first"), Attempt("second"));
        var winner = results.OfType<RecycleEntry>().Should().ContainSingle().Subject;
        ledger.Read().Should().ContainSingle().Which.Should().Be(winner);
    }

    [Fact]
    public async Task RecyclePrepareCollisionPreservesFirstManifestAndDoesNotRemoveTorrent()
    {
        var torrent = AddTorrent();
        // Install a competing manifest at the exact candidate key at the insert boundary,
        // after the normal destination existence check has passed.
        ((SqliteConnection)_db.Database.GetDbConnection()).CreateFunction<string, int>("publish_competing_recycle", destination =>
        {
            File.WriteAllText(destination, "first-payload");
            return 1;
        });
        _db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER competing_recycle_prepare BEFORE INSERT ON torrentarr_maintenance_state
            WHEN NEW.Key LIKE '%|recycle:%' AND json_extract(NEW.Data, '$.TorrentHash') = 'abc'
            BEGIN
                INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES (NEW.Key, json_set(NEW.Data,
                    '$.State', 'committed', '$.Source', 'first-source', '$.TorrentHash', 'first'));
                SELECT publish_competing_recycle(json_extract(NEW.Data, '$.Destination'));
            END;
            """);
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().BeFalse();
        result.ExecutionFailed.Should().BeTrue();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        var existing = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Read().Should().ContainSingle().Subject;
        existing.State.Should().Be("committed");
        existing.Source.Should().Be("first-source");
        existing.TorrentHash.Should().Be("first");
        File.ReadAllText(existing.Destination).Should().Be("first-payload");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecycleKeepsDistinctPayloadsWithTheSameBasename()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var first = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "first")).FullName, "same.mkv");
        var second = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "second")).FullName, "same.mkv");
        File.WriteAllText(first, "first-payload");
        File.WriteAllText(second, "second-payload");
        (await _deletion.QuarantineFileAsync("one", first)).Success.Should().BeTrue();
        (await _deletion.QuarantineFileAsync("one", second)).Success.Should().BeTrue();
        var entries = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Read();
        entries.Should().HaveCount(2).And.OnlyContain(entry => entry.State == "committed");
        entries.Select(entry => entry.Destination).Should().OnlyHaveUniqueItems();
        File.ReadAllText(entries.Single(entry => entry.Source == first).Destination).Should().Be("first-payload");
        File.ReadAllText(entries.Single(entry => entry.Source == second).Destination).Should().Be("second-payload");
    }

    [Fact]
    public void LegacyRecycleRegistrationCannotOverwriteAConcurrentReceipt()
    {
        var root = Path.Combine(_root, ".recycle", "one");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "20260101010101000-file.mkv");
        File.WriteAllText(path, "keep");
        _db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER competing_legacy_registration BEFORE INSERT ON torrentarr_maintenance_state
            WHEN NEW.Key LIKE '%|recycle:%' AND json_extract(NEW.Data, '$.State') = 'committed'
            BEGIN
                INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES (NEW.Key, json_set(NEW.Data,
                    '$.State', 'preparing', '$.Source', 'first-source', '$.TorrentHash', 'first'));
            END;
            """);
        FluentActions.Invoking(() => _deletion.RegisterLegacyRecycleEntry("one", path)).Should().Throw<IOException>();
        var existing = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Read().Should().ContainSingle().Subject;
        existing.State.Should().Be("preparing");
        existing.Source.Should().Be("first-source");
        File.ReadAllText(path).Should().Be("keep");
    }

    [Fact]
    public async Task RecyclePreparationWriteFailureIsExecutionFailureWithoutNativeRemoval()
    {
        var torrent = AddTorrent();
        _db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_recycle_prepare BEFORE INSERT ON torrentarr_maintenance_state
            WHEN NEW.Key LIKE '%|recycle:%'
            BEGIN SELECT RAISE(FAIL, 'fixture preparation failure'); END;
            """);
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().BeFalse();
        result.ExecutionFailed.Should().BeTrue();
        result.NativeDeletionFailed.Should().BeFalse();
        result.Error.Should().Contain("fixture preparation failure");
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _db.Database.ExecuteSqlRaw("DROP TRIGGER reject_recycle_prepare");
        var recovered = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        recovered.Success.Should().BeTrue(recovered.Error);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecycleLedgerWriteFailure_PreservesTheRemovalOutcome(bool accepted)
    {
        var torrent = AddTorrent();
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(accepted);
        _db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_recycle_updates BEFORE UPDATE ON torrentarr_maintenance_state
            WHEN NEW.Key LIKE '%|recycle:%'
            BEGIN SELECT RAISE(FAIL, 'fixture ledger failure'); END;
            """);
        var logger = new ActivityLogger<SafeDeletionService>();
        var deletion = new SafeDeletionService(_registry.Object, _inventory, new PathMappingService(), _config, logger,
            _services.GetRequiredService<IServiceScopeFactory>());

        var result = await deletion.RemoveTorrentAsync("one", torrent.Hash, true);

        result.Success.Should().BeFalse("native acknowledgment alone cannot confirm the recycle manifest");
        result.NativeDeletionFailed.Should().BeTrue();
        result.BytesMoved.Should().Be(accepted ? 4 : 0);
        if (!accepted) result.Error.Should().Contain("Torrent client rejected removal");
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().Be(!accepted);
        logger.Messages.Should().Contain(message => message.Contains("Could not record recycle state"));
        var entry = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Read().Should().ContainSingle().Subject;
        entry.State.Should().Be("preparing");
        deletion.GetRecoveryPaths().Should().Contain(entry.Destination);
        if (accepted)
        {
            File.ReadAllText(entry.Destination).Should().Be("data");
            ClientConfig.Maintenance.RecycleBin.RetentionEnabled = true;
            _db.Database.ExecuteSqlRaw("DROP TRIGGER reject_recycle_updates");
            MaintenancePersistence.Write(_db, entry.Key, entry with { RecycledAt = DateTimeOffset.UtcNow.AddYears(-1) });
            (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Rollback_DoesNotOverwriteRecreatedSource()
    {
        AddTorrent();
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { File.WriteAllText(Path.Combine(_root, "movie.mkv"), "new"); return false; });
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync());
        result.Error.Should().Contain("refusing to overwrite");
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("new");
        Directory.EnumerateFiles(Path.Combine(_root, ".recycle"), "*", SearchOption.AllDirectories).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task AllowlistRejectionChangingAtFinalBoundaryNeverRemovesContent(bool recycle, int failOnRead)
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var reads = 0;
        var result = await _deletion.RemoveRejectedAllowlistTorrentAsync(torrent, _ => Task.FromResult<bool?>(++reads < failOnRead));

        result.Success.Should().BeFalse(result.Error ?? "");
        result.RemovalDecision!.Blockers.Should().ContainSingle(b => b.Code == "allowlist.evidence-changed");
        reads.Should().Be(failOnRead);
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecyclingWithoutMappings_ExplainsClientPathAndDoesNotDeleteContent()
    {
        AddTorrent();
        ClientConfig.Maintenance.PathMappings.Clear();
        var result = await _deletion.RemoveTorrentAsync("one", "abc", true);
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("Recycling blocked").And.Contain("Client 'one'")
            .And.Contain("/downloads/movie.mkv").And.Contain("Maintenance.PathMappings")
            .And.Contain("mounted and accessible").And.Contain("Identical client/local paths");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
        ClientConfig.Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = _root });
        (await _deletion.RemoveTorrentAsync("one", "abc", true)).Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeDeletionDistinguishesClientRefusalFromPolicyHold(bool reject)
    {
        AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        if (reject)
            _client.SetupSequence(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()))
                .ReturnsAsync(false).ReturnsAsync(true);
        else ClientConfig.CategorySeeding.RemoveTorrent = -1;
        var result = await _deletion.RemoveTorrentForIntentAsync("one", "abc", true, TorrentRemovalIntent.SeedingLimit);
        result.Success.Should().BeFalse(result.Error);
        result.NativeDeletionFailed.Should().Be(reject);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
        if (reject)
        {
            var next = await _deletion.RemoveTorrentForIntentAsync("one", "abc", true, TorrentRemovalIntent.SeedingLimit);
            next.Success.Should().BeTrue(next.Error);
        }
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()),
            reject ? Times.Exactly(2) : Times.Never());
    }

    [Fact]
    public async Task DisabledRecycle_MaintenanceUsesNativeDeletion()
    {
        AddTorrent();
        ClientConfig.Maintenance.PathMappings.Clear();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        (await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync())).Success.Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Once);
        (await _deletion.RemoveTorrentAsync("one", "abc", true)).Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, "zero", false)]
    [InlineData(false, "unknown", false)]
    [InlineData(false, "positive", true)]
    [InlineData(false, "late-zero", false)]
    [InlineData(false, "late-unknown", false)]
    [InlineData(true, "zero", false)]
    [InlineData(true, "unknown", false)]
    [InlineData(true, "positive", true)]
    [InlineData(true, "late-zero", false)]
    [InlineData(true, "late-unknown", false)]
    public async Task StalledPayloadRemovalRequiresObservedPositiveRemainingBytes(bool recycle, string scenario, bool removed)
    {
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // Keep the fixture's adjustable policy clock aligned with the real timestamp of each native read.
                _hnrClock.Now = DateTimeOffset.UtcNow.AddSeconds(1);
                return JsonConvert.DeserializeObject<List<TorrentInfo>>(JsonConvert.SerializeObject(_torrents))!;
            });
        var torrent = AddTorrent();
        torrent.State = "stalledDL";
        torrent.Progress = 0.5;
        torrent.AmountLeft = scenario == "zero" ? 0 : 2;
        torrent.ObservedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        TorrentInfo WithoutRemaining(TorrentInfo value)
        {
            var json = Newtonsoft.Json.Linq.JObject.FromObject(value);
            json.Remove("amount_left");
            var snapshot = json.ToObject<TorrentInfo>()!;
            snapshot.ClientInstanceId = value.ClientInstanceId;
            snapshot.ObservedAtUnixSeconds = value.ObservedAtUnixSeconds;
            return snapshot;
        }

        if (scenario == "unknown")
        {
            torrent = WithoutRemaining(torrent);
            _torrents[0] = torrent;
        }
        var expected = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        expected.ClientInstanceId = torrent.ClientInstanceId;
        expected.ObservedAtUnixSeconds = torrent.ObservedAtUnixSeconds;
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            torrent.State = "pausedDL";
            return true;
        });
        if (scenario.StartsWith("late-", StringComparison.Ordinal))
            _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                var late = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
                if (scenario == "late-unknown") return WithoutRemaining(late);
                late.AmountLeft = 0;
                return late;
            });

        var result = await _deletion.RemoveObservedTorrentAsync(expected, TorrentRemovalIntent.StalledDownload);

        result.Success.Should().Be(removed, result.Error);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            removed ? Times.Once() : Times.Never());
        if (!removed) File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, "empty", true)]
    [InlineData(true, "empty", true)]
    [InlineData(false, "has-files", false)]
    [InlineData(true, "has-files", false)]
    [InlineData(false, "unavailable", false)]
    [InlineData(true, "unavailable", false)]
    [InlineData(false, "late-payload", false)]
    [InlineData(true, "late-payload", false)]
    [InlineData(false, "metadata-true", false)]
    [InlineData(true, "metadata-false", true)]
    public async Task StaleMetadataWithExplicitZeroCanRemoveOnlyRecordAfterVerifiedEmptyFileList(bool recycle, string scenario, bool removed)
    {
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // Keep the fixture's adjustable policy clock aligned with the real timestamp of each native read.
                _hnrClock.Now = DateTimeOffset.UtcNow.AddSeconds(1);
                return JsonConvert.DeserializeObject<List<TorrentInfo>>(JsonConvert.SerializeObject(_torrents))!;
            });
        var torrent = AddTorrent();
        torrent.State = "metaDL";
        torrent.Progress = 0;
        torrent.AmountLeft = 0;
        torrent.Size = 0;
        torrent.TotalSize = -1;
        torrent.ReportedHasMetadata = scenario == "metadata-true" ? true : scenario == "metadata-false" ? false : null;
        torrent.Ratio = 0;
        torrent.SeedingTime = 0;
        torrent.Downloaded = 0;
        torrent.Uploaded = 0;
        torrent.ObservedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expected = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        expected.ClientInstanceId = torrent.ClientInstanceId;
        expected.ObservedAtUnixSeconds = torrent.ObservedAtUnixSeconds;
        if (scenario == "unavailable")
            _client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Unavailable"));
        else if (scenario != "has-files") _files[torrent.Hash] = [];
        if (scenario == "late-payload")
            _client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                torrent.State = "downloading";
                torrent.AmountLeft = 2;
                return new List<TorrentFileRecord>();
            });

        var result = await _deletion.RemoveObservedTorrentAsync(expected, TorrentRemovalIntent.StalledDownload);

        result.Success.Should().Be(removed, result.Error);
        if (removed) result.ContentPreserved.Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
            removed ? Times.Once() : Times.Never());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never());
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledRecycle_UnknownOtherClientNeverDeletesNativeContent(bool maintenance)
    {
        AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        ClientConfig.Maintenance.PathMappings.Clear();
        _config.TorrentClients["offline-second"] = new() { Host = "offline" };
        var result = maintenance
            ? await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync())
            : await _deletion.RemoveTorrentForIntentAsync("one", "abc", true, TorrentRemovalIntent.RejectedByAllowlist);
        result.Success.Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData("native", "config")]
    [InlineData("native", "database")]
    [InlineData("native", "alias")]
    [InlineData("native", "worker")]
    [InlineData("native", "independent")]
    [InlineData("recycle", "config")]
    [InlineData("recycle", "log")]
    [InlineData("recycle", "alias")]
    [InlineData("recycle", "independent")]
    [InlineData("filtered", "database")]
    [InlineData("filtered", "worker")]
    [InlineData("filtered", "alias")]
    [InlineData("filtered", "independent")]
    [InlineData("native-local", "config")]
    [InlineData("native-local", "alias")]
    [InlineData("native-local", "independent")]
    [InlineData("native-remote", "config")]
    public async Task TorrentPayloadMutationsNeverTouchReservedApplicationStorage(string mode, string kind)
    {
        var previousConfig = ConfigurationLoader.TestConfigPathOverride;
        var previousWorker = Environment.GetEnvironmentVariable("TORRENTARR_WORKER_PATH");
        var configPath = Path.Combine(_root, "fixture-config.toml");
        ConfigurationLoader.TestConfigPathOverride = configPath;
        try
        {
            var relative = kind switch
            {
                "config" => "fixture-config.toml",
                "database" => "torrentarr.db",
                "worker" => "fixture-worker",
                "log" => "logs/host.log",
                _ => "movie.mkv"
            };
            var path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var torrent = AddTorrent(filename: relative);
            if (kind == "alias")
            {
                File.WriteAllText(configPath, "data");
                File.Delete(path);
                await CreateFixtureHardlinkAsync(configPath, path);
            }
            if (kind == "worker") Environment.SetEnvironmentVariable("TORRENTARR_WORKER_PATH", path);
            var protectedPayload = kind != "independent" && mode != "native-remote";
            if (mode == "filtered")
            {
                ConfigureOwnedFileExclusion();
                _config.ArrInstances["Radarr-Movies"].Torrent.FileNameExclusionRegex = [".*"];
                (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], path)).Should().Be(!protectedPayload);
                _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
            }
            else
            {
                ClientConfig.Maintenance.RecycleBin.Enabled = mode == "recycle";
                if (mode.StartsWith("native-", StringComparison.Ordinal))
                {
                    ClientConfig.Maintenance.PathMappings.Clear();
                    ClientConfig.Host = mode == "native-local" ? "http://localhost" : "http://remote-fixture.example";
                    torrent.SavePath = _root.Replace('\\', '/');
                    torrent.ContentPath = path.Replace('\\', '/');
                }
                var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
                if (protectedPayload)
                {
                    _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never());
                    result.ContentPreserved.Should().BeTrue();
                }
                else
                {
                    result.Success.Should().BeTrue(result.Error);
                    _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), mode != "recycle", It.IsAny<CancellationToken>()), Times.Once());
                }
            }
            if (protectedPayload) File.ReadAllText(path).Should().Be("data");
            if (kind == "alias") File.ReadAllText(configPath).Should().Be("data");
            if (mode is "filtered" or "recycle") File.Exists(path).Should().Be(protectedPayload);
        }
        finally
        {
            ConfigurationLoader.TestConfigPathOverride = previousConfig;
            Environment.SetEnvironmentVariable("TORRENTARR_WORKER_PATH", previousWorker);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeDeletionRechecksApplicationAliasAfterFinalTorrentObservation(bool unmappedLocal)
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var path = Path.Combine(_root, "movie.mkv");
        var database = Path.Combine(_root, "torrentarr.db");
        File.WriteAllText(database, "app");
        if (unmappedLocal)
        {
            ClientConfig.Maintenance.PathMappings.Clear();
            ClientConfig.Host = "http://localhost";
            torrent.SavePath = _root.Replace('\\', '/');
            torrent.ContentPath = path.Replace('\\', '/');
        }
        var filesInspected = false;
        var changed = false;
        _client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            filesInspected = true;
            return _files[torrent.Hash];
        });
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            if (filesInspected && !changed)
            {
                changed = true;
                File.Delete(path);
                await CreateFixtureHardlinkAsync(database, path);
            }
            return torrent;
        });
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        changed.Should().BeTrue();
        result.ContentPreserved.Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never());
        File.ReadAllText(database).Should().Be("app");
        File.ReadAllText(path).Should().Be("app");
    }

    [Theory]
    [InlineData("register", "database")]
    [InlineData("register", "alias")]
    [InlineData("register", "independent")]
    [InlineData("purge", "database")]
    [InlineData("purge", "alias")]
    [InlineData("purge", "independent")]
    public async Task LegacyAndExistingRecycleEntriesCannotClaimReservedApplicationStorage(string operation, string kind)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin;
        // A broad root must never turn application state into recyclable data.
        cfg.Path = _root;
        cfg.SplitByClient = false;
        cfg.SplitByCategory = false;
        cfg.RetentionEnabled = true;
        cfg.RetentionDays = 1;
        var database = Path.Combine(_root, "torrentarr.db");
        var path = kind == "database" ? database : Path.Combine(_root, "payload.dat");
        File.WriteAllText(database, "app");
        if (kind == "alias") await CreateFixtureHardlinkAsync(database, path);
        else if (kind == "independent") File.WriteAllText(path, "data");
        if (operation == "register")
        {
            if (kind == "independent") _deletion.RegisterLegacyRecycleEntry("one", path);
            else FluentActions.Invoking(() => _deletion.RegisterLegacyRecycleEntry("one", path)).Should().Throw<IOException>();
        }
        else
        {
            var key = RecycleLedger.Key("one", path);
            MaintenancePersistence.Write(_db, key, new RecycleEntry(key, "one", "original", path,
                DateTimeOffset.UtcNow.AddDays(-40), "committed")
            { StorageRoot = _root });
            var info = new FileInfo(path);
            var reviewed = new RecycleFileSnapshot(path, info.Length, info.LastWriteTimeUtc.Ticks)
            { ReviewedIdentity = RecycleFileIdentity.Read(path) };
            if (kind == "independent") (await _deletion.PurgeRecycleEntryAsync("one", key, [reviewed])).Should().Be(4);
            else await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", key, [reviewed])).Should().ThrowAsync<IOException>();
        }
        File.ReadAllText(database).Should().Be("app");
        if (kind != "independent" || operation == "register") File.Exists(path).Should().BeTrue();
        else File.Exists(path).Should().BeFalse();
    }

    private TorrentInfo AddTorrentWithExcludedFile()
    {
        var torrent = AddTorrent();
        // Stock qBit reports progress 0 when there are no wanted files. A completed
        // torrent with a priority-zero file must retain at least one wanted file.
        torrent.ContentPath = "/downloads";
        torrent.TotalSize = 8;
        _files[torrent.Hash][0].Priority = 0;
        _files[torrent.Hash][0].Progress = 1;
        _files[torrent.Hash].Add(new() { Index = 1, Name = "selected.mkv", Size = 4, Progress = 1, Priority = 1 });
        File.WriteAllText(Path.Combine(_root, "selected.mkv"), "data");
        return torrent;
    }

    [Theory]
    [InlineData("individual")]
    [InlineData("whole-recycle")]
    [InlineData("whole-native")]
    [InlineData("orphan-permanent")]
    [InlineData("orphan-recycle")]
    public async Task HiddenUnwantedAliasAndUnrelatedNormalSiblingAreNeverMutatedByGuessing(string operation)
    {
        var torrent = AddTorrentWithExcludedFile();
        var file = _files[torrent.Hash].First(); file.Priority = 0; file.Progress = 1;
        var normal = Path.Combine(_root, "movie.mkv");
        var hidden = Path.Combine(_root, ".unwanted", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(hidden)!);
        File.Move(normal, hidden);
        File.WriteAllText(normal, "unrelated");
        ClientConfig.Maintenance.RecycleBin.Enabled = operation.EndsWith("recycle", StringComparison.Ordinal);

        switch (operation)
        {
            case "individual":
                ConfigureOwnedFileExclusion();
                (await _deletion.DeleteOwnedFileAsync(torrent, file, normal)).Should().BeFalse();
                break;
            case "whole-recycle":
            case "whole-native":
                (await _deletion.RemoveTorrentAsync("one", torrent.Hash, true)).Success.Should().BeFalse();
                break;
            case "orphan-permanent":
            case "orphan-recycle":
                ClientConfig.Maintenance.Orphans.Enabled = true;
                ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
                var independentlyOrphaned = Path.Combine(_root, "orphan.txt");
                File.WriteAllText(independentlyOrphaned, "orphan");
                var plan = await Preview(MaintenanceOperation.OrphanScan);
                plan.Actions.Should().ContainSingle().Which.Path.Should().Be(independentlyOrphaned);
                (await Apply(plan)).Applied.Should().Be(1);
                break;
        }
        File.ReadAllText(normal).Should().Be("unrelated");
        File.ReadAllText(hidden).Should().Be("data");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedCompleteFileCannotMutateUnrelatedIncompleteSuffix(bool recycle)
    {
        var torrent = AddTorrent();
        var file = _files[torrent.Hash].Single();
        file.Progress = 1;
        var normal = Path.Combine(_root, "movie.mkv");
        var suffix = normal + ".!qB";
        File.Delete(normal);
        File.WriteAllText(suffix, "unrelated");
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, false));
        if (recycle)
            (await _deletion.RemoveTorrentAsync("one", torrent.Hash, true)).Success.Should().BeFalse();
        else
        {
            ConfigureOwnedFileExclusion();
            (await _deletion.DeleteOwnedFileAsync(torrent, file, suffix)).Should().BeFalse();
        }
        File.ReadAllText(suffix).Should().Be("unrelated");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(NativeUnwantedFolderMode.Direct, true, .5, true, true)]
    [InlineData(NativeUnwantedFolderMode.Hidden, true, .5, true, true)]
    [InlineData(NativeUnwantedFolderMode.LegacyExposed, true, .5, true, true)]
    [InlineData(NativeUnwantedFolderMode.Direct, false, .5, false, true)]
    [InlineData(NativeUnwantedFolderMode.Direct, false, .5, true, false)]
    [InlineData(NativeUnwantedFolderMode.Direct, null, .5, true, false)]
    [InlineData(NativeUnwantedFolderMode.Direct, null, .5, false, false)]
    [InlineData(NativeUnwantedFolderMode.Direct, true, 1, true, false)]
    [InlineData(NativeUnwantedFolderMode.Unknown, null, 1, false, true)]
    public async Task SelectedNativeFilePathRequiresExactIncompleteEvidence(NativeUnwantedFolderMode mode,
        bool? append, double progress, bool suffixed, bool verified)
    {
        var torrent = AddTorrent();
        var file = _files[torrent.Hash].Single();
        file.Progress = progress;
        if (progress < 1)
        {
            torrent.Progress = progress;
            torrent.AmountLeft = 2;
            torrent.State = "downloading";
        }
        var normal = Path.Combine(_root, "movie.mkv");
        var suffix = normal + ".!qB";
        if (suffixed) File.Move(normal, suffix);
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(mode, append));
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        inventory.LocalPathReferences.Should().ContainKey(normal).And.ContainKey(suffix);
        var item = inventory.Torrents.Single();
        item.CanRecycleFiles.Should().Be(verified);
        item.Files.Single().LocalPath.Should().Be(verified ? suffixed ? suffix : normal : null);
        _client.Verify(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()), progress == 1 ? Times.Never() : Times.Exactly(2));
    }

    [Fact]
    public async Task SelectedCompleteFileWithAnotherSuffixIsNotAProvableLocalSource()
    {
        var torrent = AddTorrent();
        var normal = Path.Combine(_root, "movie.mkv");
        var suffix = normal + ".!qB";
        File.WriteAllText(suffix, "unrelated");
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        inventory.Torrents.Single().CanRecycleFiles.Should().BeFalse();
        inventory.LocalPathReferences.Should().ContainKey(normal).And.ContainKey(suffix);
        (await _deletion.RemoveTorrentAsync("one", torrent.Hash, true)).Success.Should().BeFalse();
        File.ReadAllText(normal).Should().Be("data");
        File.ReadAllText(suffix).Should().Be("unrelated");
        _client.Verify(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task SelectedCompleteNativeRemovalRechecksNewSuffixAtDispatch()
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var normal = Path.Combine(_root, "movie.mkv");
        var suffix = normal + ".!qB";
        var reads = 0;
        _client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++reads == 2) File.WriteAllText(suffix, "unrelated");
                return _files[torrent.Hash];
            });
        (await _deletion.RemoveTorrentAsync("one", torrent.Hash, true)).Success.Should().BeFalse();
        reads.Should().BeGreaterThanOrEqualTo(2);
        File.ReadAllText(normal).Should().Be("data");
        File.ReadAllText(suffix).Should().Be("unrelated");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
        _client.Verify(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("individual", false)]
    [InlineData("individual", true)]
    [InlineData("whole-recycle", false)]
    [InlineData("whole-recycle", true)]
    public async Task VerifiedNativeUnwantedLayoutUsesOnlyExactPhysicalFile(string operation, bool hiddenLayout)
    {
        var torrent = AddTorrentWithExcludedFile();
        var file = _files[torrent.Hash].First(); file.Priority = 0; file.Progress = 1;
        var normal = Path.Combine(_root, "movie.mkv");
        var hidden = Path.Combine(_root, ".unwanted", "movie.mkv");
        if (hiddenLayout)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(hidden)!);
            File.Move(normal, hidden);
        }
        var actual = hiddenLayout ? hidden : normal;
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(hiddenLayout ? NativeUnwantedFolderMode.Hidden : NativeUnwantedFolderMode.Direct, false));
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        inventory.Torrents.Single().Files.Single(item => item.File.Index == 0).LocalPath.Should().Be(actual);
        inventory.LocalPathReferences.Should().ContainKey(normal).And.ContainKey(hidden);
        if (operation == "individual")
        {
            ConfigureOwnedFileExclusion();
            (await _deletion.DeleteOwnedFileAsync(torrent, file, normal)).Should().BeTrue();
        }
        else
        {
            ClientConfig.Maintenance.RecycleBin.Enabled = true;
            (await _deletion.RemoveTorrentAsync("one", torrent.Hash, true)).Success.Should().BeTrue();
        }
        File.Exists(actual).Should().BeFalse();
    }

    [Theory]
    [InlineData("individual", 5)]
    [InlineData("whole-native", 3)]
    [InlineData("whole-recycle", 5)]
    public async Task LateNativeFileLayoutChangePreventsPhysicalMutation(string operation, int changedAt)
    {
        var torrent = AddTorrentWithExcludedFile();
        var file = _files[torrent.Hash].First(); file.Priority = 0; file.Progress = 1;
        var normal = Path.Combine(_root, "movie.mkv");
        var hidden = Path.Combine(_root, ".unwanted", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(hidden)!);
        File.Move(normal, hidden);
        var reads = 0;
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new NativeFileStorageLayout(++reads < changedAt
                ? NativeUnwantedFolderMode.Hidden : NativeUnwantedFolderMode.Direct, false));
        if (operation == "individual")
        {
            ConfigureOwnedFileExclusion();
            (await _deletion.DeleteOwnedFileAsync(torrent, file, normal)).Should().BeFalse();
        }
        else
        {
            ClientConfig.Maintenance.RecycleBin.Enabled = operation == "whole-recycle";
            var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
            result.Success.Should().BeFalse();
            if (operation == "whole-native")
            {
                result.Deferred.Should().BeTrue();
                result.Error.Should().Contain("Native file layout changed");
            }
        }
        reads.Should().BeGreaterThanOrEqualTo(changedAt);
        File.ReadAllText(hidden).Should().Be("data");
        File.Exists(normal).Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task VerifiedHiddenIncompleteSuffixUsesExactPhysicalFile()
    {
        var torrent = AddTorrentWithExcludedFile();
        var file = _files[torrent.Hash].First(); file.Priority = 0; file.Progress = .5;
        var normal = Path.Combine(_root, "movie.mkv");
        var hidden = Path.Combine(_root, ".unwanted", "movie.mkv.!qB");
        Directory.CreateDirectory(Path.GetDirectoryName(hidden)!);
        File.Move(normal, hidden);
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Hidden, true));
        ConfigureOwnedFileExclusion();
        (await _deletion.DeleteOwnedFileAsync(torrent, file, normal)).Should().BeTrue();
        File.Exists(hidden).Should().BeFalse();
    }

    [Theory]
    [InlineData(NativeUnwantedFolderMode.Direct, true)]
    [InlineData(NativeUnwantedFolderMode.Hidden, true)]
    [InlineData(NativeUnwantedFolderMode.Unknown, false)]
    public async Task SoleUnmappedNativeDeletionRequiresVerifiedUnwantedLayout(NativeUnwantedFolderMode mode, bool allowed)
    {
        var torrent = AddTorrentWithExcludedFile();
        ClientConfig.Host = "fixture.remote.invalid";
        ClientConfig.Maintenance.PathMappings.Clear();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(mode, false));
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().Be(allowed);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task LegacyExposedUnwantedFilePathPermitsVerifiedWholeRecycle()
    {
        var torrent = AddTorrentWithExcludedFile();
        torrent.ContentPath = "";
        torrent.ReportedDownloadPath = null;
        torrent.HasVerifiedNoContentPath = true;
        var file = _files[torrent.Hash].First();
        file.Name = ".unwanted/movie.mkv";
        var normal = Path.Combine(_root, "movie.mkv");
        var hidden = Path.Combine(_root, ".unwanted", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(hidden)!);
        File.Move(normal, hidden);
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.LegacyExposed, false));
        ClientConfig.Maintenance.RecycleBin.Enabled = true;
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().BeTrue();
        result.BytesMoved.Should().Be(8);
        File.Exists(hidden).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedFileChangingToHiddenStorageDuringFinalInventoryRemainsOwned(bool incomplete)
    {
        var torrent = AddTorrentWithExcludedFile();
        var file = _files[torrent.Hash].First();
        file.Priority = 1;
        if (incomplete)
        {
            torrent.Progress = .5;
            torrent.AmountLeft = 2;
            torrent.State = "downloading";
            file.Progress = .5;
        }
        else torrent.Size = 8;
        var normal = Path.Combine(_root, "movie.mkv");
        if (incomplete) { File.Move(normal, normal + ".!qB"); normal += ".!qB"; }
        var hidden = Path.Combine(_root, ".unwanted", Path.GetFileName(normal));
        Directory.CreateDirectory(Path.GetDirectoryName(hidden)!);
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Hidden, incomplete));
        var reads = 0;
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++reads == 2)
                {
                    _files[torrent.Hash][0] = new() { Name = file.Name, Index = file.Index, Size = file.Size, Progress = file.Progress, Priority = 0 };
                    File.Move(normal, hidden);
                }
                return [torrent];
            });

        var inventory = await _inventory.BuildAsync();
        reads.Should().Be(2);
        File.ReadAllText(hidden).Should().Be("data");
        inventory.IsComplete.Should().BeTrue();
        inventory.Torrents.Single().Files.First().File.Priority.Should().Be(1);
        inventory.LocalPathReferences.Should().ContainKey(hidden);
        var index = new OrphanOwnershipIndex(inventory, default);
        index.CanRemove(hidden, directory: false).Should().BeFalse();
        var unrelated = Path.Combine(_root, "unrelated.bin");
        File.WriteAllText(unrelated, "keep");
        index.CanRemove(unrelated, directory: false).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrphanMutationPreservesLateOwnerOfPreviouslyHiddenFile(bool recycle)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var hidden = Path.Combine(_root, ".unwanted", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(hidden)!);
        File.WriteAllText(hidden, "data");
        var reviewedIdentity = RecycleFileIdentity.ReadOrphan(hidden, directory: false);
        var staleInventory = await _inventory.BuildAsync();

        // qBit may report a selected file before asynchronously moving its
        // previously excluded bytes back from the hidden directory.
        var torrent = AddTorrentWithExcludedFile();
        var file = _files[torrent.Hash].First();
        file.Priority = 1;
        file.Progress = .5;
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.Size = 8;
        File.Delete(Path.Combine(_root, "movie.mkv"));
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Hidden, false));
        var reads = 0;
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++reads == 2)
                    _files[torrent.Hash][0] = new() { Name = file.Name, Index = file.Index, Size = file.Size, Progress = file.Progress, Priority = 0 };
                return [torrent];
            });

        var result = recycle
            ? await _deletion.QuarantineFileAsync("one", hidden, reviewedIdentity: reviewedIdentity)
            : await _deletion.DeleteOrphanFileAsync("one", hidden, staleInventory, reviewedIdentity: reviewedIdentity);
        reads.Should().BeGreaterThanOrEqualTo(2);
        result.Success.Should().BeFalse(result.Error);
        File.ReadAllText(hidden).Should().Be("data");
    }

    [Fact]
    public async Task SelectedNativeNamesReserveHiddenAliasesInBothStorageRootsWithoutChangingSource()
    {
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.SavePath = "/downloads/final";
        torrent.ReportedDownloadPath = "/downloads/incomplete";
        torrent.ContentPath = "/downloads/incomplete/.unwanted/movie.mkv";
        var file = _files[torrent.Hash].Single();
        file.Name = ".unwanted/movie.mkv";
        file.Progress = .5;
        var source = Path.Combine(_root, "incomplete", ".unwanted", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.Combine(_root, "final"));
        File.Move(Path.Combine(_root, "movie.mkv"), source);

        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        var item = inventory.Torrents.Should().ContainSingle().Subject;
        item.Files.Single().LocalPath.Should().Be(source);
        item.Files.Single().ExpectedLocalPath.Should().Be(source, "possible ownership must not replace physical source selection");
        foreach (var root in new[] { "incomplete", "final" })
        {
            inventory.LocalPathReferences.Should()
                .ContainKey(Path.Combine(_root, root, ".unwanted", "movie.mkv"))
                .And.ContainKey(Path.Combine(_root, root, ".unwanted", ".unwanted", "movie.mkv.!qB"))
                .And.ContainKey(Path.Combine(_root, root, "movie.mkv"));
            item.NativeOwnershipReservations.Should().Contain($"/downloads/{root}/.unwanted/.unwanted/movie.mkv.!qB")
                .And.Contain($"/downloads/{root}/movie.mkv");
        }
    }

    [Fact]
    public async Task NativeUnwantedLayoutChangingDuringInventoryHoldsOrphanOwnership()
    {
        var torrent = AddTorrentWithExcludedFile();
        _files[torrent.Hash].First().Priority = 0;
        var reads = 0;
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new NativeFileStorageLayout(++reads == 1
                ? NativeUnwantedFolderMode.Direct : NativeUnwantedFolderMode.Hidden, false));
        (await _inventory.BuildAsync()).IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, "single-sibling", false)]
    [InlineData(false, "single-sibling", false)]
    [InlineData(true, "multi-sibling", false)]
    [InlineData(false, "multi-sibling", false)]
    [InlineData(true, "empty-content", false)]
    [InlineData(false, "empty-content", false)]
    [InlineData(true, "single", true)]
    [InlineData(false, "single", true)]
    [InlineData(true, "multi-root", true)]
    [InlineData(false, "multi-root", true)]
    [InlineData(true, "multi-no-root", true)]
    [InlineData(false, "multi-no-root", true)]
    public async Task WholePayloadRemovalRequiresContentPathConsistentWithNativeFileLayout(bool recycle, string layout, bool expected)
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var path = Path.Combine(_root, "movie.mkv");
        var unrelated = Path.Combine(_root, "actual.mkv");
        File.WriteAllText(unrelated, "keep");
        if (layout == "single-sibling") torrent.ContentPath = "/downloads/actual.mkv";
        if (layout == "empty-content") torrent.ContentPath = "";
        if (layout is "multi-root" or "multi-sibling")
        {
            Directory.CreateDirectory(Path.Combine(_root, "bundle"));
            Directory.CreateDirectory(Path.Combine(_root, "other"));
            File.Move(path, Path.Combine(_root, "bundle", "movie.mkv"));
            path = Path.Combine(_root, "bundle", "movie.mkv");
            File.WriteAllText(Path.Combine(_root, "bundle", "second.mkv"), "data");
            torrent.ContentPath = layout == "multi-root" ? "/downloads/bundle" : "/downloads/other";
            _files[torrent.Hash] = [new() { Name = "bundle/movie.mkv", Size = 4, Priority = 1 },
                new() { Name = "bundle/second.mkv", Size = 4, Priority = 1, Index = 1 }];
            torrent.Size = 8;
        }
        else if (layout == "multi-no-root")
        {
            torrent.ContentPath = torrent.SavePath;
            File.WriteAllText(Path.Combine(_root, "second.mkv"), "data");
            _files[torrent.Hash].Add(new() { Name = "second.mkv", Size = 4, Priority = 1, Index = 1 });
            torrent.Size = 8;
        }
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().Be(expected, result.Error);
        if (!expected)
        {
            result.ContentPreserved.Should().BeTrue();
            File.ReadAllText(path).Should().Be("data");
        }
        if (expected && recycle) File.Exists(path).Should().BeFalse();
        File.ReadAllText(unrelated).Should().Be("keep");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            expected ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(true, "verified", true)]
    [InlineData(false, "verified", true)]
    [InlineData(true, "wrong-suffix", false)]
    [InlineData(false, "wrong-suffix", false)]
    [InlineData(true, "unknown-alternate", false)]
    [InlineData(false, "unknown-alternate", false)]
    [InlineData(true, "legacy-unknown", false)]
    [InlineData(false, "legacy-unknown", false)]
    public async Task WholePayloadRemovalUsesVerifiedIncompleteStorageAndReservesFinalPath(bool recycle, string scenario, bool expected)
    {
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var torrent = AddTorrent();
        torrent.State = "stalledDL";
        torrent.Progress = 0.5;
        torrent.AmountLeft = 2;
        torrent.ObservedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        torrent.SavePath = "/downloads/final";
        torrent.ReportedDownloadPath = scenario == "legacy-unknown" ? null
            : scenario == "unknown-alternate" ? "/downloads/other" : "/downloads/incomplete";
        torrent.ContentPath = scenario == "legacy-unknown" ? "/downloads/final/movie.mkv"
            : scenario == "wrong-suffix" ? "/downloads/incomplete/other.mkv" : "/downloads/incomplete/movie.mkv";
        var actual = Path.Combine(_root, "incomplete", "movie.mkv");
        var final = Path.Combine(_root, "final", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(actual)!);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        File.Move(Path.Combine(_root, "movie.mkv"), actual);
        File.WriteAllText(final, "keep");
        File.WriteAllText(Path.Combine(_root, "incomplete", "other.mkv"), "other");

        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().Be(expected);
        if (expected)
        {
            inventory.Torrents.Single().Files.Single().LocalPath.Should().Be(actual);
            inventory.LocalPathReferences.Should().ContainKey(actual).And.ContainKey(final);
            inventory.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "incomplete", ".abc.parts"));
            inventory.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "final", ".abc.parts"));
        }
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                _hnrClock.Now = DateTimeOffset.UtcNow.AddSeconds(1);
                return JsonConvert.DeserializeObject<List<TorrentInfo>>(JsonConvert.SerializeObject(_torrents))!;
            });
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => torrent.State = "pausedDL").ReturnsAsync(true);
        var observed = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        observed.ClientInstanceId = torrent.ClientInstanceId;
        observed.ObservedAtUnixSeconds = torrent.ObservedAtUnixSeconds;
        var result = await _deletion.RemoveObservedTorrentAsync(observed, TorrentRemovalIntent.StalledDownload);
        result.Success.Should().Be(expected, result.Error);
        if (expected && recycle) File.Exists(actual).Should().BeFalse();
        else File.ReadAllText(actual).Should().Be("data");
        File.ReadAllText(final).Should().Be("keep");
        File.ReadAllText(Path.Combine(_root, "incomplete", "other.mkv")).Should().Be("other");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            expected ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("moving")]
    [InlineData("metadata-false")]
    [InlineData("contradiction")]
    public async Task ContradictoryOrUnstableContentLocationBlocksOrphanCleanup(string scenario)
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var other = Path.Combine(_root, "other.mkv");
        File.WriteAllText(other, "keep");
        if (scenario == "moving") torrent.State = "moving";
        else if (scenario == "metadata-false") torrent.ReportedHasMetadata = false;
        else torrent.ContentPath = "/downloads/other.mkv";
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeFalse();
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().BeEmpty();
        File.ReadAllText(other).Should().Be("keep");
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
    }

    [Theory]
    [InlineData("content", true)]
    [InlineData("old-verified", true)]
    [InlineData("missing-unverified", false)]
    public async Task CompletedLegacyContentLocationStillAllowsVerifiedRecycle(string scenario, bool expected)
    {
        var torrent = AddTorrent();
        torrent.ReportedDownloadPath = null;
        if (scenario != "content") torrent.ContentPath = "";
        torrent.HasVerifiedNoContentPath = scenario == "old-verified";
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().Be(expected, result.Error);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().Be(!expected);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            expected ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("legacy-progress", true)]
    [InlineData("legacy-progress", false)]
    [InlineData("metadata-false", true)]
    [InlineData("metadata-false", false)]
    [InlineData("alternate-completion", true)]
    [InlineData("alternate-completion", false)]
    public async Task OwnershipRevalidationHoldsChangedStorageEvidenceWithSameNativePaths(string scenario, bool global)
    {
        var torrent = AddTorrent();
        if (scenario == "legacy-progress") torrent.ReportedDownloadPath = null;
        if (scenario == "alternate-completion")
        {
            torrent.Progress = 0.5;
            torrent.AmountLeft = 2;
            torrent.ReportedDownloadPath = "/downloads/temp";
            torrent.ContentPath = "/downloads/temp/movie.mkv";
            Directory.CreateDirectory(Path.Combine(_root, "temp"));
            File.Move(Path.Combine(_root, "movie.mkv"), Path.Combine(_root, "temp", "movie.mkv"));
        }
        _client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (scenario == "legacy-progress") { torrent.Progress = 0.5; torrent.AmountLeft = 2; }
            else if (scenario == "metadata-false") torrent.ReportedHasMetadata = false;
            else { torrent.Progress = 1; torrent.AmountLeft = 0; }
            return _files[torrent.Hash];
        });

        var requirements = new Dictionary<string, InventoryRequirements>
        {
            ["one"] = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles
                | (global ? InventoryRequirements.GlobalOwnership : InventoryRequirements.None)
        };
        var snapshot = await _inventory.CollectAsync(requirements, candidateHash: global ? null : torrent.Hash);
        snapshot.Torrents.Single().FilesComplete.Should().BeFalse();
        snapshot.OwnershipComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData("same-path", true)]
    [InlineData("hardlink", true)]
    [InlineData("independent", false)]
    public async Task NativeDeletionPreservesKnownSharedPayload(string sharing, bool preserve)
    {
        AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var sibling = AddTorrent("sibling", sharing == "same-path" ? "movie.mkv" : "other.mkv");
        if (sharing == "hardlink")
        {
            var alias = Path.Combine(_root, "other.mkv");
            File.Delete(alias);
            await CreateFixtureHardlinkAsync(Path.Combine(_root, "movie.mkv"), alias);
        }
        var result = await _deletion.RemoveTorrentAsync("one", "abc", true);
        result.Success.Should().BeTrue();
        result.ContentPreserved.Should().Be(preserve);
        _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(hashes => hashes.SequenceEqual(new[] { "abc" })), !preserve,
            It.IsAny<CancellationToken>()), Times.Once());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), preserve, It.IsAny<CancellationToken>()), Times.Never());
        File.Exists(Path.Combine(_root, sibling.Name)).Should().BeTrue("the mocked client never unlinks fixture data");
    }

    [Fact]
    public async Task NativeDeletionRetainsSharedPayloadMappedFromAnotherClient()
    {
        AddTorrent();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        _config.TorrentClients["two"] = new()
        {
            Host = "second-fixture",
            Maintenance = new() { PathMappings = [new() { ClientPath = "/mirror", LocalPath = _root }] }
        };
        var other = new Mock<ITorrentClient>();
        other.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("two", "fake"));
        other.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        other.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Hash = "shared", AddedOn = 1, Category = "outside", SavePath = "/mirror", ContentPath = "/mirror/movie.mkv", ReportedDownloadPath = "", Size = 4, Progress = 1 }]);
        other.Setup(c => c.GetTorrentFilesAsync("shared", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Name = "movie.mkv", Size = 4 }]);
        _registry.Setup(r => r.GetClient("two")).Returns(other.Object);

        var result = await _deletion.RemoveTorrentAsync("one", "abc", true);
        result.Success.Should().BeTrue();
        result.ContentPreserved.Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task NativeDeletionWithSeveralUnmappedTorrentsCannotInferDistinctPathsAreIndependent()
    {
        AddTorrent();
        AddTorrent("sibling", "other.mkv");
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        ClientConfig.Maintenance.PathMappings.Clear();
        var result = await _deletion.RemoveTorrentAsync("one", "abc", true);
        result.Success.Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task RemovalDecisionNamesEveryKnownBlocker()
    {
        var torrent = AddTorrent();
        torrent.Tags = "qBitrr-ignored";
        torrent.AddedOn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1;
        ClientConfig.CategorySeeding.IgnoreTorrentsYoungerThan = 3600;
        var decision = await _seeding.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist);
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Contain("minimum-age").And.Contain("3600").And.Contain("Age=").And.Contain("Next:");
    }

    private void RecordNativeRemovalHistory()
    {
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(async (List<string> hashes, bool deleteFiles, CancellationToken token) =>
                (await WorkerHistory.ExecuteAsync(new RestRequest("/api/v2/torrents/delete", Method.Post)
                        .AddParameter("hashes", string.Join("|", hashes)).AddParameter("deleteFiles", deleteFiles.ToString().ToLowerInvariant()),
                    () => Task.FromResult(new RestResponse { IsSuccessStatusCode = true, StatusCode = System.Net.HttpStatusCode.OK, ResponseStatus = ResponseStatus.Completed }), "one", token)).IsSuccessful);
    }

    [Theory]
    [InlineData(false, false, "unregistered torrent")]
    [InlineData(false, true, "unregistered torrent")]
    [InlineData(true, false, "unregistered torrent")]
    [InlineData(false, false, "your account has been banned")]
    [InlineData(false, true, "your account has been banned")]
    public async Task RegistrationCleanupKeepsFilesAndRevalidatesTrackerAndProtection(bool trackerRecovers, bool protectedTorrent, string message)
    {
        var torrent = AddTorrent();
        torrent.IsPrivate = protectedTorrent;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        ClientConfig.Maintenance.RecycleBin.MaxTorrentMovesPerRun = 0;
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        _config.TorrentClients["offline"] = new() { Host = "offline" };
        await ObserveSustainedRegistrationRejection(torrent, message: message);

        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        var action = plan.Actions.Should().ContainSingle().Subject;
        action.Kind.Should().Be(MaintenanceActionKind.RemoveUnregisteredEntry);
        action.Reason.Should().Contain("Keep its files");
        var held = protectedTorrent && !TrackerRecovery.TorrentRegistrationLost(4, message);
        (action.BlockedReason != null).Should().Be(held);
        if (trackerRecovers)
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);

        var allowed = !trackerRecovers && !held;
        RecordNativeRemovalHistory();
        (await Apply(plan)).Applied.Should().Be(allowed ? 1 : 0);
        var rows = await _db.WorkerHistory.AsNoTracking().Where(e => e.Type == "torrent-removal").ToListAsync();
        rows.Should().HaveCount(allowed ? 1 : 0);
        if (allowed)
        {
            var row = rows.Single();
            row.Instance.Should().Be("Maintenance");
            row.Loop.Should().Be("maintenance");
            row.Source.Should().Be("host");
            row.LogStream.Should().Be("all");
            row.SubjectId.Should().Be(torrent.Hash);
            row.ClientInstance.Should().Be("one");
            row.Outcome.Should().Be("completed");
            row.ArrType.Should().BeNull();
            var details = JObject.Parse(row.Details);
            ((string?)details["intent"]).Should().Be(nameof(TorrentRemovalIntent.SeedingLimit));
            ((string?)details["deleteFiles"]).Should().Be("false");
            ((string?)details["trigger"]).Should().Be("RegistrationCleanup");
        }
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Exactly(allowed ? 1 : 0));
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData("downloading", 0, true, false, false, true)]
    [InlineData("pausedDL", 1024, true, false, false, true)]
    [InlineData("queuedDL", 1024, true, false, false, true)]
    [InlineData("downloading", 1025, true, false, false, false)]
    [InlineData("downloading", null, true, false, false, false)]
    [InlineData("downloading", 0, false, false, false, false)]
    [InlineData("downloading", 0, true, true, false, false)]
    [InlineData("downloading", 0, true, false, true, false)]
    public async Task DefinitiveInactiveRegistrationLossRespectsOrdinaryGuards(string state, int? speed,
        bool registrationLost, bool neverRemove, bool excluded, bool allowed)
    {
        var torrent = AddTorrent();
        torrent.State = state;
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.IsPrivate = true;
        if (speed.HasValue) torrent.DownloadSpeed = speed.Value;
        if (excluded) torrent.Tags = TorrentTags.FreeSpacePaused;
        ClientConfig.CategorySeeding.RemoveTorrent = neverRemove ? -1 : 1;
        ClientConfig.CategorySeeding.StalledDelay = -1;
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { MinimumSeedHours = 48 } }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 4,
                Msg = registrationLost ? "Torrent has been deleted." : "Timed out" }]);
        var decision = await _seeding.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.UnregisteredDownload);
        decision.Allowed.Should().Be(allowed, decision.Reason);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifiedTrackerRegistrationLossCannotAuthorizeContradictoryOrUnknownIncompletePayload(bool unknown)
    {
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 0;
        torrent.DownloadSpeed = 0;
        torrent.IsPrivate = true;
        torrent.ObservedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        ClientConfig.CategorySeeding.RemoveTorrent = 1;
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { MinimumSeedHours = 48 } }];
        if (unknown)
        {
            var json = Newtonsoft.Json.Linq.JObject.FromObject(torrent);
            json.Remove("amount_left");
            var snapshot = json.ToObject<TorrentInfo>()!;
            snapshot.ClientInstanceId = torrent.ClientInstanceId;
            snapshot.ObservedAtUnixSeconds = torrent.ObservedAtUnixSeconds;
            _torrents[0] = torrent = snapshot;
        }
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 4, Msg = "Torrent has been deleted." }]);

        (await _deletion.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.UnregisteredDownload)).Success.Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
        File.Exists(Path.Combine(_root, torrent.Name)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task RegistrationLossRemovalRechecksTrackerAndDownloadBeforeDispatch(bool recovered, bool resumed, bool stale)
    {
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.DownloadSpeed = 0;
        torrent.ObservedAtUnixSeconds = DateTimeOffset.UtcNow.AddMinutes(stale ? -10 : 0).ToUnixTimeSeconds();
        torrent.IsPrivate = true;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        ClientConfig.CategorySeeding.RemoveTorrent = 1;
        ClientConfig.CategorySeeding.StalledDelay = -1;
        ClientConfig.Trackers = [new() { Uri = "tracker.example", Protection = new() { MinimumSeedHours = 48 } }];
        var reads = 0;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var repeated = ++reads > 1;
                if (repeated && resumed) torrent.DownloadSpeed = 1025;
                return [new TorrentTracker { Url = "https://tracker.example/announce", Status = repeated && recovered ? 2 : 4,
                    Msg = repeated && recovered ? "" : "Torrent has been deleted." }];
            });
        var result = await _deletion.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.UnregisteredDownload);
        result.Success.Should().Be(!recovered && !resumed, result.Error ?? "");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            !recovered && !resumed ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task RegistrationLossWithSharedPayloadRemovesOnlyTheRecord()
    {
        var torrent = AddTorrent();
        var sibling = AddTorrent("sibling");
        sibling.Tags = TorrentInfo.ManualIgnoreTag;
        torrent.State = "downloading";
        torrent.Progress = .5;
        torrent.AmountLeft = 2;
        torrent.DownloadSpeed = 0;
        torrent.ObservedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 4, Msg = "Torrent has been deleted." }]);
        var result = await _deletion.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.UnregisteredDownload);
        result.Success.Should().BeTrue(result.Error ?? "");
        result.ContentPreserved.Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { torrent.Hash })), false, It.IsAny<CancellationToken>()), Times.Once());
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Fact]
    public async Task RegistrationCleanupPreviewHonorsNeverRemoveEvenAfterRegistrationLoss()
    {
        var torrent = AddTorrent();
        ClientConfig.CategorySeeding.RemoveTorrent = -1;
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        await ObserveSustainedRegistrationRejection(torrent);
        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        plan.Actions.Should().ContainSingle().Which.BlockedReason.Should().Contain("seeding.removal-disabled");
        (await Apply(plan)).Applied.Should().Be(0);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task CompletedDefinitiveRegistrationLossRevalidatesPeerActivityBeforeNativeRemoval(bool newPeer, bool trackerRecovers, bool workerContext)
    {
        var torrent = AddTorrent();
        torrent.State = "stalledUP";
        torrent.NumSeeds = torrent.NumLeechs = 0;
        torrent.UploadSpeed = 0;
        torrent.Uploaded = 0;
        torrent.IsPrivate = true;
        torrent.Ratio = 0;
        torrent.SeedingTime = 0;
        ClientConfig.CategorySeeding.RemoveTorrent = 4;
        ClientConfig.CategorySeeding.MaxUploadRatio = 2;
        ClientConfig.CategorySeeding.MaxSeedingTime = 1209600;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var checks = 0;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var repeated = ++checks > 1;
                if (repeated && newPeer) torrent.NumLeechs = 1;
                return [new TorrentTracker { Url = "https://tracker.example/announce", Status = repeated && trackerRecovers ? 2 : 5,
                    Msg = repeated && trackerRecovers ? "" : "Torrent has been deleted." }];
            });
        using var history = workerContext ? WorkerHistory.Begin(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, "fixture", "torrent", new()) : null;
        RecordNativeRemovalHistory();
        var result = await _deletion.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.SeedingLimit);
        result.Success.Should().Be(!newPeer && !trackerRecovers, result.Error ?? "");
        var rows = await _db.WorkerHistory.AsNoTracking().Where(e => e.Type == "torrent-removal").ToListAsync();
        rows.Should().HaveCount(result.Success ? 1 : 0);
        if (result.Success)
        {
            var row = rows.Single();
            row.Instance.Should().Be(workerContext ? "fixture" : "Torrentarr");
            row.Source.Should().Be(workerContext ? "worker" : "host");
            row.LogStream.Should().Be(workerContext ? "worker-fixture" : "all");
            row.Outcome.Should().Be("completed");
            row.SubjectId.Should().Be(torrent.Hash);
            row.ClientInstance.Should().Be("one");
            var details = JObject.Parse(row.Details);
            ((string?)details["registrationLossRetirement"]).Should().Be("true");
            ((string?)details["intent"]).Should().Be(nameof(TorrentRemovalIntent.SeedingLimit));
        }
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            !newPeer && !trackerRecovers ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task CompletedDefinitiveRegistrationLossPreservesSharedPayloadWithoutRecycling()
    {
        var torrent = AddTorrent();
        var sibling = AddTorrent("sibling");
        sibling.Tags = TorrentInfo.ManualIgnoreTag;
        torrent.State = "stalledUP";
        torrent.NumSeeds = torrent.NumLeechs = 0;
        torrent.UploadSpeed = 0;
        torrent.Uploaded = 0;
        torrent.IsPrivate = true;
        torrent.Ratio = 0;
        ClientConfig.CategorySeeding.RemoveTorrent = 1;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 5, Msg = "Torrent not found." }]);
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().BeTrue(result.Error ?? "");
        result.ContentPreserved.Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { torrent.Hash })), false, It.IsAny<CancellationToken>()), Times.Once());
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Fact]
    public async Task RegistrationCleanupRetainsUnmappedRecordUntilFilesCanBeReserved()
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        var mapping = ClientConfig.Maintenance.PathMappings.Single();
        ClientConfig.Maintenance.PathMappings.Clear();
        await ObserveSustainedRegistrationRejection(torrent);

        var preview = await Preview(MaintenanceOperation.UnregisteredCleanup);
        preview.Actions.Should().ContainSingle().Which.BlockedReason.Should().Contain("reserve retained files");
        var result = await Apply(preview);
        result.Applied.Should().Be(0);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        ClientConfig.Maintenance.PathMappings.Add(mapping);
        result = await Apply(await Preview(MaintenanceOperation.UnregisteredCleanup));
        result.Applied.Should().Be(1);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
        _deletion.GetRecoveryPaths().Should().Contain(Path.Combine(_root, "movie.mkv"));
    }

    [Fact]
    public void RetainedReservationsProtectOrphanAliasesAndContainingDirectories()
    {
        var retained = Path.Combine(_root, "archive", "movie.mkv");
        SafeDeletionService.OrphanPathIsReserved([retained], Path.Combine(_root, "archive"), directory: true).Should().BeTrue();
        SafeDeletionService.OrphanPathIsReserved([retained], Path.Combine(_root, "archive-other"), directory: true).Should().BeFalse();
        SafeDeletionService.OrphanPathIsReserved([retained], Path.Combine(_root, "archive", "MOVIE.mkv"))
            .Should().Be(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
        SafeDeletionService.OrphanPathIsReserved([Path.Combine(_root, "café")], Path.Combine(_root, "café", "movie.mkv"))
            .Should().Be(OperatingSystem.IsMacOS());
    }

    [Fact]
    public async Task RegistrationCleanupProtectsTheKeptFilesFromOrphanScans()
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var file = Path.Combine(_root, "movie.mkv");
        await ObserveSustainedRegistrationRejection(torrent);
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _torrents.Remove(torrent));
        (await Apply(await Preview(MaintenanceOperation.UnregisteredCleanup))).Applied.Should().Be(1);
        _deletion.GetRecoveryPaths().Should().Contain(file);
        (await Preview(MaintenanceOperation.OrphanScan)).Actions.Should().NotContain(a => a.Path == file);
        (await _deletion.QuarantineFileAsync("one", file)).Success.Should().BeFalse();
        File.Exists(file).Should().BeTrue();

        var connectionString = $"Data Source={Path.Combine(_root, "reopened-reservations.db")};Pooling=False";
        await using (var snapshot = new SqliteConnection(connectionString))
        {
            await snapshot.OpenAsync();
            ((SqliteConnection)_db.Database.GetDbConnection()).BackupDatabase(snapshot);
        }
        using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connectionString)).BuildServiceProvider();
        var reopened = new SafeDeletionService(_registry.Object, _inventory, new PathMappingService(), _config,
            NullLogger<SafeDeletionService>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        reopened.GetRecoveryPaths().Should().Contain(file);
        (await reopened.QuarantineFileAsync("one", file)).Success.Should().BeFalse();
        File.Exists(file).Should().BeTrue();
    }

    [Theory]
    [InlineData(2, "unregistered torrent")]
    [InlineData(4, "unregistered torrent passkey is invalid")]
    [InlineData(4, "Rate limit: unregistered torrent")]
    [InlineData(4, "Timed out")]
    public async Task RegistrationCleanupDoesNotConfirmOtherTrackerFailures(int status, string message)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = RegistrationEndpointA;
        var config = ClientConfig.Maintenance.Unregistered;
        config.Messages = [message];
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = status, Msg = message } };
        var now = DateTimeOffset.UtcNow;
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, config, now.AddMinutes(-3), default);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, config, now, default);
        MaintenanceRecovery.ReadRegistration(_db, torrent)!.TrackerKey.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RegistrationConfirmationRestartsAfterAGapTrackerOrTorrentChange(bool changeTracker, bool readded)
    {
        var torrent = AddTorrent();
        await ObserveSustainedRegistrationRejection(torrent);
        var maintenance = ClientConfig.Maintenance;
        var now = DateTimeOffset.UtcNow;
        var host = changeTracker ? "other.example" : "tracker.example";
        var trackers = new List<TorrentTracker> { new() { Url = $"https://{host}/announce", Status = 4, Msg = "unregistered torrent" } };
        if (readded) torrent.AddedOn++;
        if (!changeTracker && !readded) now = now.AddMinutes(7);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, maintenance.Unregistered, now, default);
        var state = MaintenanceRecovery.ReadRegistration(_db, torrent)!;
        state.FirstRejected.Should().Be(now);
        MaintenanceRecovery.RegistrationConfirmed(state, maintenance.ErrorRecovery, now).Should().BeFalse();
    }

    [Theory]
    [InlineData(RegistrationEndpointA, RegistrationEndpointB)]
    [InlineData(null, RegistrationEndpointB)]
    public async Task RegistrationEvidenceRestartsWhenEndpointChanges(string? originalEndpoint, string currentEndpoint)
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = originalEndpoint;
        var maintenance = ClientConfig.Maintenance;
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" } };
        var first = DateTimeOffset.UtcNow.AddMinutes(-3);
        var second = first.AddMinutes(2);
        maintenance.ErrorRecovery.SustainedFailureMinutes = 2;
        if (originalEndpoint == null)
        {
            // Existing pre-migration records did not bind evidence to an endpoint.
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration"),
                new RegistrationObservation
                {
                    AddedOn = torrent.AddedOn,
                    TrackerKey = MaintenanceRecovery.RegistrationTrackerKey(trackers[0]),
                    FirstRejected = first,
                    LastRejected = second
                });
            MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, second).Should().BeFalse();
        }
        else
        {
            await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, maintenance.Unregistered, first, default);
            await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, maintenance.Unregistered, second, default);
            MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, second).Should().BeTrue();
        }

        torrent.EndpointBinding = currentEndpoint;
        var fresh = second.AddSeconds(1);
        MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, fresh).Should().BeFalse();
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, maintenance.Unregistered, fresh, default);
        var state = MaintenanceRecovery.ReadRegistration(_db, torrent)!;
        state.FirstRejected.Should().Be(fresh);
        MaintenanceRecovery.RegistrationConfirmed(state, maintenance.ErrorRecovery, fresh).Should().BeFalse();

        // Only fresh matching-endpoint observations can accumulate evidence.
        var later = fresh.AddMinutes(2);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, maintenance.Unregistered, later, default);
        MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, later).Should().BeTrue();
    }

    [Fact]
    public async Task RegistrationEvidenceDoesNotSurviveObservationOnDifferentEndpoint()
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = RegistrationEndpointA;
        var maintenance = ClientConfig.Maintenance;
        maintenance.ErrorRecovery.SustainedFailureMinutes = 2;
        var rejected = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" } };
        var first = DateTimeOffset.UtcNow.AddMinutes(-3);
        var second = first.AddMinutes(2);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, rejected, maintenance.Unregistered, first, default);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, rejected, maintenance.Unregistered, second, default);
        torrent.EndpointBinding = RegistrationEndpointB;
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, [new() { Url = "https://tracker.example/announce", Status = 2 }],
            maintenance.Unregistered, second.AddSeconds(1), default);
        torrent.EndpointBinding = RegistrationEndpointA;
        MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, second.AddSeconds(2))
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegistrationEvidenceRequiresKnownIdentity(bool missingEpoch)
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = missingEpoch ? RegistrationEndpointA : null;
        if (missingEpoch) torrent.AddedOn = 0;
        var maintenance = ClientConfig.Maintenance;
        maintenance.ErrorRecovery.SustainedFailureMinutes = 2;
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" } };
        var first = DateTimeOffset.UtcNow.AddMinutes(-3);
        var later = first.AddMinutes(2);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, maintenance.Unregistered, first, default);
        await MaintenanceRecovery.ObserveRegistrationAsync(_db, torrent, trackers, maintenance.Unregistered, later, default);
        MaintenanceRecovery.ReadRegistration(_db, torrent)!.TrackerKey.Should().BeEmpty();
        MaintenanceRecovery.RegistrationConfirmed(MaintenanceRecovery.ReadRegistration(_db, torrent)!, maintenance.ErrorRecovery, later).Should().BeFalse();
    }

    [Fact]
    public async Task SharedContent_RemovesOnlyTorrentRecord()
    {
        AddTorrent(); AddTorrent("other");
        (await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync())).ContentPreserved.Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Fact]
    public async Task GlobalInventory_EmptyFileListWithNoWantedBytesCannotProveOwnership()
    {
        var torrent = AddTorrent();
        torrent.Size = 0;
        torrent.TotalSize = 4;
        _files[torrent.Hash] = [];
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeFalse();
        inventory.Torrents.Single().FilesComplete.Should().BeFalse();
        inventory.Diagnostics.Should().Contain(d => d.Code == "empty-file-list");
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var path = Path.Combine(_root, "movie.mkv");
        (await _deletion.DeleteOrphanFileAsync("one", path, inventory)).Success.Should().BeFalse();
        File.Exists(path).Should().BeTrue();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(2, false)]
    [InlineData(4, true)]
    [InlineData(8, true)]
    public async Task GlobalInventory_UsesKnownTotalSizeWithoutRejectingPadding(int total, bool complete)
    {
        var torrent = AddTorrent();
        torrent.Size = 0; // All files deselected; payload still belongs to this torrent.
        torrent.TotalSize = total;
        _files[torrent.Hash][0].Priority = 0;
        var inventory = await _inventory.BuildAsync();
        inventory.Torrents.Single().FilesComplete.Should().Be(complete);
        inventory.IsComplete.Should().Be(complete);
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("readded")]
    [InlineData("rebound")]
    [InlineData("new")]
    [InlineData("removed")]
    [InlineData("unreachable")]
    [InlineData("registry-rebound")]
    [InlineData("same")]
    public async Task GlobalInventory_RechecksClientOwnershipAfterSuccessfulFileEnumeration(string scenario)
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = "endpoint";
        if (scenario == "unreachable")
            _client.SetupSequence(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([torrent]).ThrowsAsync(new IOException("Lost final ownership inventory."));
        _client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            switch (scenario)
            {
                case "moved":
                    Directory.CreateDirectory(Path.Combine(_root, "new"));
                    File.Move(Path.Combine(_root, "movie.mkv"), Path.Combine(_root, "new", "movie.mkv"));
                    torrent.SavePath = "/downloads/new";
                    torrent.ContentPath = "/downloads/new/movie.mkv";
                    break;
                case "readded": torrent.AddedOn++; break;
                case "rebound": torrent.EndpointBinding = "replacement"; break;
                case "new": AddTorrent("new-owner", "new.mkv"); break;
                case "removed": _torrents.Remove(torrent); break;
                case "registry-rebound": _registry.Setup(r => r.GetClient("one")).Returns(new Mock<ITorrentClient>().Object); break;
            }
            return _files[torrent.Hash];
        });

        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().Be(scenario == "same");
        if (scenario is not ("new" or "same"))
            inventory.Torrents.Single().FilesComplete.Should().BeFalse();
        _client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _client.Verify(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GlobalOwnership_RechecksEarlierClientsAfterLaterClientFileBatches()
    {
        var first = AddTorrent();
        first.EndpointBinding = "first";
        _config.TorrentClients["two"] = new()
        {
            Host = "second-fixture",
            Maintenance = new() { PathMappings = [new() { ClientPath = "/mirror", LocalPath = _root }] }
        };
        var other = new Mock<ITorrentClient>();
        other.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("two", "fake"));
        other.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var second = new TorrentInfo
        {
            Hash = "second",
            AddedOn = 1,
            EndpointBinding = "second",
            SavePath = "/mirror",
            ContentPath = "/mirror/second.mkv",
            ReportedDownloadPath = "",
            Size = 4
        };
        File.WriteAllText(Path.Combine(_root, "second.mkv"), "data");
        other.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([second]);
        other.Setup(c => c.GetTorrentFilesAsync(second.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            Directory.CreateDirectory(Path.Combine(_root, "moved"));
            File.Move(Path.Combine(_root, "movie.mkv"), Path.Combine(_root, "moved", "movie.mkv"));
            first.SavePath = "/downloads/moved";
            first.ContentPath = "/downloads/moved/movie.mkv";
            return new List<TorrentFileRecord> { new() { Name = "second.mkv", Size = 4 } };
        });
        _registry.Setup(r => r.GetClient("two")).Returns(other.Object);

        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeFalse();
        inventory.Torrents.Single(item => item.Torrent.ClientInstanceId == "one").FilesComplete.Should().BeFalse();
        inventory.Torrents.Single(item => item.Torrent.ClientInstanceId == "two").FilesComplete.Should().BeTrue();
        _client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        other.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("readded")]
    [InlineData("rebound")]
    [InlineData("wrong-hash")]
    [InlineData("same")]
    public async Task CandidateFileOwnership_RechecksExactTorrentAfterSuccessfulFileEnumeration(string scenario)
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = "endpoint";
        _client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            switch (scenario)
            {
                case "moved":
                    torrent.SavePath = "/downloads/new";
                    torrent.ContentPath = "/downloads/new/movie.mkv";
                    break;
                case "readded": torrent.AddedOn++; break;
                case "rebound": torrent.EndpointBinding = "replacement"; break;
            }
            return _files[torrent.Hash];
        });
        if (scenario == "wrong-hash")
        {
            var other = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
            other.Hash = "different";
            other.EndpointBinding = torrent.EndpointBinding;
            _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(other);
        }
        var inventory = await _inventory.CollectAsync(new Dictionary<string, InventoryRequirements>
        {
            ["one"] = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles
        }, candidateHash: torrent.Hash);

        inventory.Torrents.Single().FilesComplete.Should().Be(scenario == "same");
        _client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GlobalInventory_BatchesFileRequestsAndPreservesSequentialResults()
    {
        for (var index = 0; index < 12; index++)
            AddTorrent($"item-{index}", $"movie-{index}.mkv");

        var gate = new object();
        var active = 0;
        var peak = 0;
        _client.Setup(c => c.GetTorrentFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string hash, CancellationToken ct) =>
            {
                lock (gate) peak = Math.Max(peak, ++active);
                try
                {
                    await Task.Delay(35, ct);
                    return _files[hash];
                }
                finally
                {
                    lock (gate) active--;
                }
            });

        var timer = Stopwatch.StartNew();
        var sequential = await _inventory.CollectAsync(new Dictionary<string, InventoryRequirements>
        {
            ["one"] = InventoryRequirements.All & ~InventoryRequirements.GlobalOwnership
        });
        var sequentialMs = timer.ElapsedMilliseconds;
        peak.Should().Be(1);

        timer.Restart();
        var batched = await _inventory.BuildAsync();
        _output.WriteLine($"12 delayed file requests: sequential {sequentialMs} ms, batched {timer.ElapsedMilliseconds} ms");
        peak.Should().Be(4);
        batched.IsComplete.Should().BeTrue();
        batched.Torrents.Should().BeEquivalentTo(sequential.Torrents, options => options.WithStrictOrdering());
        batched.LocalPathReferences.Should().BeEquivalentTo(sequential.LocalPathReferences);
        batched.Diagnostics.Should().BeEquivalentTo(sequential.Diagnostics, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task GlobalInventory_CancelsPendingFileRequests()
    {
        AddTorrent();
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.GetTorrentFilesAsync("abc", It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return [];
            });

        var scan = _inventory.BuildAsync(ct: cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await FluentActions.Awaiting(() => scan.WaitAsync(TimeSpan.FromSeconds(5)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Recycling_BlocksWhenAnotherTorrentsFileListFails()
    {
        AddTorrent();
        AddTorrent("other", "other.mkv");
        _client.Setup(c => c.GetTorrentFilesAsync("other", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("File list unavailable"));

        var result = await _deletion.RemoveTorrentAsync("one", "abc", true);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("ownership inventory is incomplete");
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task InventoryRefresh_ReenumeratesUnchangedMetadataAndNewOwners()
    {
        AddTorrent();
        var inventory = await _inventory.BuildAsync();
        _files["abc"] = [new() { Name = "renamed.mkv", Size = 4 }];
        inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeFalse("the file list and native content path contradict each other");
        _torrents.Single(t => t.Hash == "abc").ContentPath = "/downloads/renamed.mkv";
        inventory = await _inventory.BuildAsync();
        inventory.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "renamed.mkv"));
        inventory.LocalPathReferences.Should().NotContainKey(Path.Combine(_root, "movie.mkv"));
        _client.Verify(c => c.GetTorrentFilesAsync("abc", It.IsAny<CancellationToken>()), Times.Exactly(3));
        inventory = await _inventory.BuildAsync();
        _client.Verify(c => c.GetTorrentFilesAsync("abc", It.IsAny<CancellationToken>()), Times.Exactly(4));
        AddTorrent("new", "new.mkv");
        inventory = await _inventory.BuildAsync();
        inventory.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "new.mkv"));
        _client.Verify(c => c.GetTorrentFilesAsync("new", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ChangedLocation_RefreshesFiles()
    {
        var torrent = AddTorrent();
        var inventory = await _inventory.BuildAsync();
        torrent.SavePath = "/downloads/sub";
        inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeFalse("the move is not yet reflected in both native paths");
        torrent.ContentPath = "/downloads/sub/movie.mkv";
        inventory = await _inventory.BuildAsync();
        inventory.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "sub", "movie.mkv"));
        _client.Verify(c => c.GetTorrentFilesAsync("abc", It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task OrphanPreviewAndApplyPreserveActiveConfiguration()
    {
        var previous = ConfigurationLoader.TestConfigPathOverride;
        var configPath = Path.Combine(_root, "custom-config.toml");
        var orphanPath = Path.Combine(_root, "orphan.txt");
        File.WriteAllText(configPath, "[Settings]");
        File.WriteAllText(orphanPath, "orphan");
        File.SetLastWriteTimeUtc(configPath, DateTime.UtcNow.AddDays(-1));
        File.SetLastWriteTimeUtc(orphanPath, DateTime.UtcNow.AddDays(-1));
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        try
        {
            ConfigurationLoader.TestConfigPathOverride = configPath;
            var plan = await Preview(MaintenanceOperation.OrphanScan);
            plan.Actions.Should().ContainSingle().Which.Path.Should().Be(orphanPath);
            (await Apply(plan)).Applied.Should().Be(1);
            File.Exists(orphanPath).Should().BeFalse();
            File.ReadAllText(configPath).Should().Be("[Settings]");
        }
        finally { ConfigurationLoader.TestConfigPathOverride = previous; }
    }

    [Fact]
    public async Task RecoveryEndpointChangeDoesNotInheritMatchingHashAndAdditionTime()
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = new string('A', 64); torrent.State = "error"; torrent.Tags = "";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        var config = ClientConfig.Maintenance.ErrorRecovery;
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={Path.Combine(_root, "recovery.db")};Pooling=False").Options;
        using (var original = new TorrentarrDbContext(options))
        {
            original.Database.EnsureCreated();
            (await MaintenanceRecovery.RequestAsync(original, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", config, default)).Should().BeTrue();
        }
        // Reopening the ledger preserves the active claim on the same endpoint.
        using var db = new TorrentarrDbContext(options);
        MaintenanceRecovery.Read(db, torrent, "ErrorRecovery").Stage.Should().Be("requested");
        MaintenanceRecovery.HasPendingRecheck(db, torrent).Should().BeTrue();

        torrent.EndpointBinding = new string('B', 64);
        MaintenanceRecovery.Read(db, torrent, "ErrorRecovery").Stage.Should().Be("new");
        MaintenanceRecovery.HasPendingRecheck(db, torrent).Should().BeFalse();
        (await MaintenanceRecovery.RequestAsync(db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", config, default)).Should().BeTrue();
        MaintenanceRecovery.Read(db, torrent, "ErrorRecovery").Attempts.Should().Be(1);
        torrent.EndpointBinding = new string('A', 64);
        MaintenanceRecovery.Read(db, torrent, "ErrorRecovery").Stage.Should().Be("requested");
        (await MaintenanceRecovery.RequestAsync(db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", config, default)).Should().BeFalse();
    }

    [Theory]
    [InlineData("requested")]
    [InlineData("recurring")]
    public async Task LegacyRecoveryEvidenceCannotAuthorizeReplayOrRecycle(string stage)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = new string('A', 64); torrent.State = "error"; torrent.Tags = "";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        var config = ClientConfig.Maintenance.ErrorRecovery;
        var now = DateTimeOffset.UtcNow;
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery"), new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Attempts = 1,
            Stage = stage,
            RequestedAt = now.AddDays(-3),
            CompletedAt = stage == "recurring" ? now.AddDays(-2) : null,
            FailureSince = now.AddDays(-2),
            LastObserved = now
        });
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, config, now);
        var state = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        state.Stage.Should().Be("unconfirmed");
        MaintenanceRecovery.CanRecycle(state, config, now).Should().BeFalse();
        (await MaintenanceRecovery.RequestAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", config, default)).Should().BeFalse();
        torrent.Category = "recheck";
        (await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, torrent, default)).Should().BeFalse();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        torrent.Category = "movies"; torrent.State = "pausedUP";
        for (var minute = 1; minute <= config.HealthyResetMinutes + 1; minute++)
            MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, config, now.AddMinutes(minute));
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Stage.Should().Be("new");
        torrent.EndpointBinding = new string('B', 64);
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Stage.Should().Be("unconfirmed");
    }

    [Fact]
    public async Task ExpiredRecoveryClaimReleasesOtherHashesButNotUnknownReplayOnSameHash()
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = "endpoint-a"; torrent.Tags = ""; torrent.Category = "recheck";
        var config = ClientConfig.Maintenance.ErrorRecovery;
        var now = DateTimeOffset.UtcNow;
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "endpoint:endpoint-a|recovery:ErrorRecovery"),
            new RecoveryIncident
            {
                EndpointBinding = torrent.EndpointBinding,
                AddedOn = torrent.AddedOn,
                Attempts = 1,
                Stage = "requested",
                RequestedAt = now.AddHours(-2),
                RequestExpiresAt = now.AddHours(-1)
            });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var other = AddTorrent("different", "other.mkv"); other.EndpointBinding = torrent.EndpointBinding; other.Tags = ""; other.Category = "recheck";
        (await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, torrent, default)).Should().BeFalse();
        (await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, other, default)).Should().BeTrue();
    }

    [Fact]
    public async Task UnknownRecoveryAdditionTimeCannotAuthorizeCompletionOrDispatch()
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = "endpoint-a"; torrent.State = "error"; torrent.Tags = "";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        torrent.AddedOn = 0;
        var config = ClientConfig.Maintenance.ErrorRecovery;
        var now = DateTimeOffset.UtcNow;
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "endpoint:endpoint-a|recovery:ErrorRecovery"),
            new RecoveryIncident
            {
                EndpointBinding = torrent.EndpointBinding,
                AddedOn = 0,
                Attempts = 1,
                Stage = "recurring",
                RequestedAt = now.AddDays(-3),
                FullCheckObserved = true,
                DispatchConfirmed = true,
                CheckingAt = now.AddDays(-2).AddMinutes(-1),
                CompletedAt = now.AddDays(-2),
                FailureSince = now.AddDays(-2),
                LastObserved = now
            });
        MaintenanceRecovery.CanRecycle(MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery"), config, now).Should().BeFalse();
        (await MaintenanceRecovery.RequestAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", config, default)).Should().BeFalse();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task RecoveryClaimBlocksOnlyTheSameClient()
    {
        var torrent = AddTorrent(); torrent.State = "error";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default)).Success.Should().BeTrue();
        var other = AddTorrent("second", "second.mkv"); other.State = "error";
        (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, _client.Object, other, "ErrorRecovery", cfg, default)).Deferred.Should().BeTrue();
        other.ClientInstanceId = "two";
        _config.TorrentClients["two"] = ClientConfig;
        var secondClient = new Mock<ITorrentClient>();
        secondClient.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        secondClient.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([other]);
        secondClient.Setup(c => c.GetTorrentAsync(other.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(other);
        secondClient.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _registry.Setup(r => r.GetClient("two")).Returns(secondClient.Object);
        (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, secondClient.Object, other, "ErrorRecovery", cfg, default)).Success.Should().BeTrue();
    }

    [Fact]
    public async Task OrphanApply_BoundsFreshOwnershipScansAndAllowsANewPreviewToContinue()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.Orphans.MaxFilesPerRun = 20;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        for (var i = 0; i < 17; i++)
            File.WriteAllText(Path.Combine(_root, $"orphan-{i:D2}"), "fixture");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().HaveCount(17);

        var first = await Apply(plan);

        first.Applied.Should().Be(16);
        first.Skipped.Should().Be(1);
        first.SkippedReasons.Should().ContainSingle(reason => reason.Contains("Ownership inspection budget reached"));
        Directory.EnumerateFiles(_root, "orphan-*").Should().ContainSingle();
        (await Apply(await Preview(MaintenanceOperation.OrphanScan))).Applied.Should().Be(1);
        Directory.EnumerateFiles(_root, "orphan-*").Should().BeEmpty();
    }

    [Fact]
    public async Task OrphanApplyRefreshesOwnershipBetweenActions()
    {
        var owned = AddTorrent();
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        ClientConfig.Maintenance.RecycleBin.Enabled = false;
        var first = Path.Combine(_root, "orphan-a.mkv");
        var second = Path.Combine(_root, "orphan-b.mkv");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().HaveCount(2);
        var fileReads = 0;
        _client.Setup(c => c.GetTorrentFilesAsync(owned.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++fileReads == 1 ? _files[owned.Hash] : [new() { Name = "orphan-b.mkv", Size = 6 }]);

        (await Apply(plan)).Applied.Should().Be(1);
        fileReads.Should().Be(2);
        File.Exists(first).Should().BeFalse();
        File.ReadAllText(second).Should().Be("second");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelOrphanApplyAfterFirstQuarantinePreservesTheNextFileAndCommittedJournal(bool replaceConfiguration)
    {
        var owned = AddTorrent();
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var first = Path.Combine(_root, "orphan-a.mkv");
        var second = Path.Combine(_root, "orphan-b.mkv");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Select(action => action.Path).Should().Equal(first, second);

        var fileReads = 0;
        _client.Setup(c => c.GetTorrentFilesAsync(owned.Hash, It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken ct) =>
            {
                if (++fileReads == 1) return Task.FromResult(_files[owned.Hash]);
                var running = _maintenance.GetStatus().CurrentRuns.Should().ContainSingle().Subject;
                if (replaceConfiguration)
                {
                    var replacement = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentarrConfig>(
                        Newtonsoft.Json.JsonConvert.SerializeObject(_config))!;
                    replacement.GetTorrentClient("one")!.Maintenance.Orphans.Enabled = false;
                    _config.Apply(replacement, _config.LatestRevision + 1);
                    // The client may finish its inventory read even after publication.
                    return Task.FromResult(_files[owned.Hash]);
                }
                _maintenance.Cancel(running.RunId).Should().BeTrue();
                return Task.FromCanceled<List<TorrentFileRecord>>(ct);
            });

        var run = await Apply(plan);
        run.Result.Should().Be("cancelled");
        run.Applied.Should().Be(1);
        fileReads.Should().Be(2);
        _config.GetLatestTorrentClient("one")!.Maintenance.Orphans.Enabled.Should().Be(!replaceConfiguration);
        _maintenance.GetStatus().CurrentRuns.Should().BeEmpty();
        _maintenance.GetHistory().Should().ContainSingle()
            .Which.Should().BeEquivalentTo(run);
        File.Exists(first).Should().BeFalse();
        File.ReadAllText(second).Should().Be("second");
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        var entry = _deletion.InspectRecycleEntries("one").Should().ContainSingle().Subject;
        entry.Source.Should().Be(first);
        entry.State.Should().Be("committed");
        File.ReadAllText(entry.Destination).Should().Be("first");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task LargeInventory_RefreshReenumeratesEveryOwner()
    {
        for (var i = 0; i < 1000; i++)
        {
            var hash = "hash-" + i;
            _torrents.Add(new() { Hash = hash, Name = hash, AddedOn = 1, Size = 4, SavePath = "/downloads", ContentPath = "/downloads/" + hash, ReportedDownloadPath = "" });
            _files[hash] = [new() { Name = hash, Size = 4 }];
        }
        var inventory = await _inventory.BuildAsync();
        inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        _client.Verify(c => c.GetTorrentFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2000));
        _client.Verify(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2000));
        _client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    [Fact]
    public async Task MultipleMovedFiles_AreRestoredOnCancellation()
    {
        AddTorrent().ContentPath = "/downloads";
        _files["abc"].Add(new() { Index = 1, Name = "extra.mkv", Size = 4 });
        File.WriteAllText(Path.Combine(_root, "extra.mkv"), "more");
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, await _inventory.BuildAsync());
        result.ContentPreserved.Should().BeTrue();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        File.ReadAllText(Path.Combine(_root, "extra.mkv")).Should().Be("more");
    }

    [Fact]
    public async Task ImportedTags_OnlyReachOwningClient()
    {
        var other = new Mock<ITorrentClient>();
        other.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        other.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        other.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        other.Setup(c => c.GetTorrentAsync("abc", It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentInfo
        { Hash = "abc", ClientInstanceId = "two", AddedOn = 1, EndpointBinding = new string('A', 64) });
        _registry.Setup(r => r.GetClient("two")).Returns(other.Object);
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db);
        await imports.MarkAsImportedAsync("two", "abc", []);
        other.Verify(c => c.AddTagsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { "abc" })), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnmappedFiles_AreGroupedWithExactCountsAndBoundedExamples()
    {
        ClientConfig.Maintenance.PathMappings.Clear();
        for (var i = 0; i < 300; i++) AddTorrent("hash-" + i, "file-" + i);
        var inventory = await _inventory.BuildAsync();
        var issue = inventory.Diagnostics.Single(d => d.Code == "missing-mapping");
        issue.AffectedFiles.Should().Be(300);
        issue.AffectedTorrents.Should().Be(300);
        issue.Examples.Should().HaveCount(5);
        issue.Examples[0].ClientPath.Should().Be("/downloads/file-0");
        inventory.Warnings.Should().HaveCount(1);
        inventory.IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, "absent")]
    [InlineData(false, "absent")]
    [InlineData(true, "present")]
    [InlineData(false, "present")]
    [InlineData(true, "unreachable")]
    [InlineData(false, "unreachable")]
    [InlineData(false, "replaced")]
    [InlineData(false, "wrong-hash")]
    [InlineData(false, "wrong-endpoint")]
    public async Task Inventory404_DiscardsOnlyAnIndependentlyVerifiedMissingTorrent(bool files, string outcome)
    {
        var torrent = AddTorrent();
        AddTorrent("other", "other.mkv");
        var missing = new HttpRequestException("File no longer exists in the torrent client", null, System.Net.HttpStatusCode.NotFound);
        if (files)
            _client.Setup(c => c.GetTorrentFilesAsync("abc", It.IsAny<CancellationToken>())).ThrowsAsync(missing);
        else
            _client.Setup(c => c.GetTorrentTrackersAsync("abc", It.IsAny<CancellationToken>())).ThrowsAsync(missing);
        var confirmation = _client.Setup(c => c.GetTorrentAsync("abc", It.IsAny<CancellationToken>()));
        if (outcome == "unreachable") confirmation.ThrowsAsync(new IOException());
        else confirmation.ReturnsAsync(() =>
        {
            if (outcome == "absent")
            {
                _torrents.Remove(torrent);
                return null;
            }
            if (outcome == "replaced") return new TorrentInfo { Hash = torrent.Hash, AddedOn = torrent.AddedOn + 1 };
            if (outcome is "wrong-hash" or "wrong-endpoint")
            {
                var other = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
                if (outcome == "wrong-hash") other.Hash = "other-identity";
                if (outcome == "wrong-endpoint") other.EndpointBinding = "different-endpoint";
                return other;
            }
            return torrent;
        });

        var snapshot = await _inventory.BuildAsync();

        _client.Verify(c => c.GetTorrentAsync("abc", It.IsAny<CancellationToken>()), Times.Once);
        snapshot.Torrents.Select(t => t.Torrent.Hash).Should().Contain("other");
        snapshot.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "other.mkv"));
        if (outcome == "absent")
        {
            snapshot.Torrents.Select(t => t.Torrent.Hash).Should().NotContain("abc");
            snapshot.Diagnostics.Should().BeEmpty();
            snapshot.IsComplete.Should().BeTrue();
        }
        else
        {
            snapshot.Torrents.Select(t => t.Torrent.Hash).Should().Contain("abc");
            snapshot.Diagnostics.Should().Contain(d => d.Code == (files ? "file-list-failed" : "tracker-list-failed"));
            snapshot.IsComplete.Should().Be(!files && outcome == "present",
                "missing files or uncertain torrent identity cannot clear ownership safeguards");
        }
    }

    [Fact]
    public async Task TrackerFailure_PreservesFileOwnershipAndOtherTorrents()
    {
        AddTorrent(); AddTorrent("other", "other.mkv");
        _client.Setup(c => c.GetTorrentTrackersAsync("abc", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("https://secret.invalid/passkey"));
        var inventory = await _inventory.BuildAsync();
        inventory.IsComplete.Should().BeTrue();
        inventory.Torrents.Should().HaveCount(2);
        inventory.Torrents.Single(i => i.Torrent.Hash == "abc").TrackersComplete.Should().BeFalse();
        inventory.LocalPathReferences.Should().ContainKey(Path.Combine(_root, "movie.mkv"));
        inventory.Warnings.Should().NotContain(w => w.Contains("passkey"));
    }

    [Fact]
    public async Task FileFailure_DoesNotDiscardTrackerDataOrOtherTorrents()
    {
        AddTorrent(); AddTorrent("other", "other.mkv");
        _client.Setup(c => c.GetTorrentFilesAsync("abc", It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        var inventory = await _inventory.BuildAsync();
        inventory.Torrents.Should().HaveCount(2);
        inventory.Torrents.Single(i => i.Torrent.Hash == "abc").TrackersComplete.Should().BeTrue();
        inventory.Torrents.Single(i => i.Torrent.Hash == "other").LocalFilesComplete.Should().BeTrue();
        inventory.IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrphanScan_DoesNotFollowSymlinkDirectories(bool recycling)
    {
        ClientConfig.Maintenance.RecycleBin.Enabled = recycling;
        if (OperatingSystem.IsWindows()) return;
        var outside = Path.Combine(TestPaths.TempPath, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "outside"), "keep");
            Directory.CreateSymbolicLink(Path.Combine(_root, "link"), outside);
            ClientConfig.Maintenance.Orphans.Enabled = true;
            ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
            (await Preview(MaintenanceOperation.OrphanScan)).Actions.Should().BeEmpty();
            File.ReadAllText(Path.Combine(outside, "outside")).Should().Be("keep");
        }
        finally { Directory.Delete(outside, true); }
    }

    [Theory]
    [InlineData("budget-zero")]
    [InlineData("earlier-entry")]
    [InlineData("retention-age")]
    public async Task SkippedRecycleEntryCannotVerifyPriorFailure(string skip)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.MaxFilesDeletedPerRun = 10;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        foreach (var name in new[] { "first", "second" })
        {
            var destination = Path.Combine(root, name); File.WriteAllText(destination, "keep");
            ledger.Write(new(RecycleLedger.Key("one", destination), "one", "source-" + name, destination, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = root });
        }
        var entries = _deletion.InspectRecycleEntries("one");
        var healthy = entries[0]; var missing = entries[1]; File.Delete(missing.Destination);
        const string code = "maintenance.preview.recycle-recovery-required";
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        // Historical aggregate contains exact, unsampled affected destination evidence.
        await reporter.ReportAsync(new(code, "automation", "Older recorded recycle failure", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "RecycleRetention",
            Evidence: new IssueEvidence(Operations: ["RecycleRetention"], AffectedFiles: 0, AffectedTorrents: 0,
                Files: [new(null, null, missing.Source, missing.Destination)])));
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        if (skip == "retention-age") cfg.RetentionDays = 100;
        else cfg.MaxFilesDeletedPerRun = skip == "budget-zero" ? 0 : 1;
        var withheld = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().BeNull();
        withheld.OperationResults.Should().ContainSingle().Which.State.Should().Be("ready");
        withheld.Actions.Should().HaveCount(skip == "earlier-entry" ? 1 : 0);
        File.Exists(missing.Destination).Should().BeFalse(); File.ReadAllText(healthy.Destination).Should().Be("keep");
        File.WriteAllText(missing.Destination, "recovered");
        // The recovered affected entry can verify its own issue even while an unrelated young sibling is not inspected.
        ledger.Write(healthy with { RecycledAt = DateTimeOffset.UtcNow }); cfg.RetentionDays = 1; cfg.MaxFilesDeletedPerRun = 1;
        var recovered = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        recovered.Actions.Should().ContainSingle(a => a.Path == missing.Destination && a.BlockedReason == null);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().NotBeNull();
        File.ReadAllText(missing.Destination).Should().Be("recovered"); File.ReadAllText(healthy.Destination).Should().Be("keep");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecycleInspectionRetainsExactFailuresAcrossBoundedPasses(bool legacyAggregate)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.MaxFilesDeletedPerRun = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        foreach (var name in new[] { "first", "second" })
        {
            var destination = Path.Combine(root, name);
            ledger.Write(new(RecycleLedger.Key("one", destination), "one", "source-" + name, destination, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = root });
        }
        var entries = _deletion.InspectRecycleEntries("one"); var first = entries[0]; var second = entries[1];
        const string code = "maintenance.preview.recycle-recovery-required";
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        if (legacyAggregate)
            await reporter.ReportAsync(new(code, "automation", "Older recorded recycle failures", "", "",
                ClientInstance: "one", SubjectType: "preview", SubjectId: "RecycleRetention",
                Evidence: new IssueEvidence(Operations: ["RecycleRetention"], AffectedFiles: 0, AffectedTorrents: 0,
                    Files: entries.Select(entry => new MaintenanceDiagnosticExample(null, null, entry.Source, entry.Destination)).ToArray())));
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        Task<MaintenancePlan> Inspect() => maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        await Inspect();
        var active = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code && i.ResolvedAt == null).ToListAsync();
        active.Should().HaveCount(legacyAggregate ? 1 : 2);
        File.WriteAllText(first.Destination, "first");
        var next = await Inspect(); next.Actions.Should().ContainSingle(a => a.Path == first.Destination);
        active = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code && i.ResolvedAt == null).ToListAsync();
        var held = active.Should().ContainSingle().Which;
        held.TryReadVerificationEvidence(out var evidence).Should().BeTrue();
        evidence!.Files.Should().ContainSingle().Which.LocalPath.Should().Be(second.Destination);
        // First is now young; second must get its own actual physical verification before the group clears.
        ledger.Write(first with { RecycledAt = DateTimeOffset.UtcNow }); File.WriteAllText(second.Destination, "second");
        (await Inspect()).Actions.Should().ContainSingle(a => a.Path == second.Destination);
        (await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code && i.ResolvedAt == null).ToListAsync()).Should().BeEmpty();
        File.ReadAllText(first.Destination).Should().Be("first"); File.ReadAllText(second.Destination).Should().Be("second");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownHistoricalRecycleScopeRequiresCompletePhysicalInspection(bool malformed)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.MaxFilesDeletedPerRun = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        for (var i = 0; i < 6; i++)
        {
            var destination = Path.Combine(root, "file" + i); File.WriteAllText(destination, "keep");
            ledger.Write(new(RecycleLedger.Key("one", destination), "one", "source" + i, destination, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = root });
        }
        var entries = _deletion.InspectRecycleEntries("one"); const string code = "maintenance.preview.recycle-recovery-required";
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new(code, "automation", "Older recorded recycle failures", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "RecycleRetention",
            Evidence: new IssueEvidence(Operations: ["RecycleRetention"], AffectedFiles: 0, AffectedTorrents: 0,
                Files: entries.Take(5).Select(entry => new MaintenanceDiagnosticExample(null, null, entry.Source, entry.Destination)).ToArray())));
        var old = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        if (malformed) _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_operational_issues SET EvidenceJson={"null"} WHERE Id={old.Id}");
        var original = (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == old.Id)).EvidenceJson;
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        Task<MaintenancePlan> Inspect() => maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        (await Inspect()).Actions.Should().ContainSingle();
        var held = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == old.Id);
        held.ResolvedAt.Should().BeNull(); held.EvidenceJson.Should().Be(original);
        cfg.MaxFilesDeletedPerRun = 10;
        (await Inspect()).Actions.Should().HaveCount(6);
        var recovered = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == old.Id);
        recovered.ResolvedAt.Should().NotBeNull(); recovered.EvidenceJson.Should().Be(original);
        entries.Should().OnlyContain(entry => File.Exists(entry.Destination));
    }

    [Fact]
    public async Task RecycleFailureOnDifferentEntryDoesNotReplacePreviousUnverifiedTarget()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.MaxFilesDeletedPerRun = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        foreach (var name in new[] { "first", "second" })
        {
            var destination = Path.Combine(root, name);
            ledger.Write(new(RecycleLedger.Key("one", destination), "one", "source-" + name, destination, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = root });
        }
        var entries = _deletion.InspectRecycleEntries("one"); var first = entries[0]; var second = entries[1];
        File.WriteAllText(second.Destination, "second");
        const string code = "maintenance.preview.recycle-recovery-required";
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        Task<MaintenancePlan> Inspect() => maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        Task<List<string>> Active() => _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code && i.ResolvedAt == null).Select(i => i.SubjectId).ToListAsync();
        await Inspect(); (await Active()).Should().Equal(first.Key);
        ledger.Write(first with { RecycledAt = DateTimeOffset.UtcNow }); File.Delete(second.Destination);
        await Inspect(); (await Active()).Should().BeEquivalentTo([first.Key, second.Key]);
        ledger.Write(first); ledger.Write(second with { RecycledAt = DateTimeOffset.UtcNow }); File.WriteAllText(first.Destination, "first");
        await Inspect(); (await Active()).Should().Equal(second.Key);
        ledger.Write(second); ledger.Write(first with { RecycledAt = DateTimeOffset.UtcNow }); File.WriteAllText(second.Destination, "second");
        await Inspect(); (await Active()).Should().BeEmpty();
        File.ReadAllText(first.Destination).Should().Be("first"); File.ReadAllText(second.Destination).Should().Be("second");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupersededRecycleObservationCannotNarrowOrReportLegacyEvidence(bool clockRollback)
    {
        var first = Path.Combine(_root, "first"); var second = Path.Combine(_root, "second");
        var a = RecycleLedger.Key("one", first); var b = RecycleLedger.Key("one", second);
        var oldEvidence = new IssueEvidence(Operations: ["RecycleRetention"], AffectedFiles: 0, AffectedTorrents: 0,
            Files: [new(null, null, null, first), new(null, null, null, second)]);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new(RecyclePreviewEvidence.Code, "automation", "Older recorded recycle failures", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "RecycleRetention", Evidence: oldEvidence));
        var old = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code);
        if (clockRollback)
        {
            var future = DateTime.UtcNow.AddSeconds(30);
            _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_operational_issues SET LastObserved={future} WHERE Id={old.Id}");
            old = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == old.Id);
        }
        var plan = new MaintenancePlan { Operations = [MaintenanceOperation.RecycleRetention] };
        var proof = new RecyclePreviewEvidence { RootVerified = true, Complete = false };
        proof.Verified.Add(a); proof.Failures.Add(new(b, "new actual failure", "preserve", new(null, null, null, second)));
        var checks = 0;
        await RecyclePreviewEvidence.ObserveAsync(_db, reporter, plan,
            new Dictionary<string, RecyclePreviewEvidence> { ["one"] = proof }, clockRollback ? DateTime.UtcNow.AddMinutes(1) : DateTime.UtcNow, default,
            () => clockRollback || ++checks < 3);
        if (!clockRollback) checks.Should().BeGreaterThanOrEqualTo(3);
        var retained = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code);
        retained.EvidenceJson.Should().Be(old.EvidenceJson); retained.LastObserved.Should().Be(old.LastObserved);
        retained.Occurrences.Should().Be(old.Occurrences); retained.ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task RecycleTargetFailureSurvivesLegacyEvidenceUpdateRefusalAndRequiresExplicitRetirement()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var destination = Path.Combine(root, "missing");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", destination), "one", "source", destination, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = root };
        ledger.Write(entry);
        const string code = "maintenance.preview.recycle-recovery-required";
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new(code, "automation", "Older recorded recycle failure", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "RecycleRetention",
            Evidence: new IssueEvidence(Operations: ["RecycleRetention"], AffectedFiles: 0, AffectedTorrents: 0,
                Files: [new(null, null, entry.Source, entry.Destination)])));
        var old = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        _db.Database.ExecuteSqlRaw("CREATE TRIGGER fail_legacy_recycle_update BEFORE UPDATE ON torrentarr_operational_issues WHEN OLD.SubjectType = 'preview' BEGIN SELECT RAISE(FAIL, 'fixture legacy update refused'); END");
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        Task<MaintenancePlan> Inspect() => maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        await Inspect();
        var active = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code && i.ResolvedAt == null).ToListAsync();
        active.Should().HaveCount(2); active.Single(i => i.Id == old.Id).EvidenceJson.Should().Be(old.EvidenceJson);
        active.Single(i => i.SubjectType == "preview-recycle").SubjectId.Should().Be(entry.Key);
        _db.Database.ExecuteSqlRaw("DROP TRIGGER fail_legacy_recycle_update");
        await MaintenancePersistence.DeleteAsync(_db, entry.Key, default);
        await Inspect(); // An absent receipt is not a recorded retirement.
        (await _db.OperationalIssues.AsNoTracking().CountAsync(i => i.Code == code && i.ResolvedAt == null)).Should().Be(2);
        ledger.Write(entry with { State = "purged" });
        // Force unavailable root with another current recorded entry: terminal receipt alone cannot establish storage scope.
        var other = Path.Combine(root, "other");
        var otherEntry = new RecycleEntry(RecycleLedger.Key("one", other), "one", "other-source", other, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = root };
        ledger.Write(otherEntry); Directory.Delete(root);
        await Inspect();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code && i.SubjectId == entry.Key)).ResolvedAt.Should().BeNull();
        Directory.CreateDirectory(root); File.WriteAllText(other, "keep");
        await Inspect();
        (await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code && i.ResolvedAt == null).ToListAsync()).Should().BeEmpty();
        File.ReadAllText(other).Should().Be("keep");
    }

    [Theory]
    [InlineData("purged", false)]
    [InlineData("restored", true)]
    public async Task RetiredRecycleReceiptWithSurvivingPayloadRemainsAnActiveFailure(string state, bool splitCategory)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin;
        cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.SplitByCategory = splitCategory;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = splitCategory ? Path.Combine(root, "movies") : root;
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, "20260101010101000-file.mkv");
        var source = Path.Combine(_root, "source.mkv");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", destination), "one", source, destination, DateTimeOffset.UtcNow.AddDays(-40), state) { StorageRoot = root };
        ledger.Write(entry);
        var original = MaintenancePersistence.ReadRaw(_db, entry.Key);
        File.WriteAllText(destination, "surviving-payload");
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new(RecyclePreviewEvidence.Code, "automation", "Older recorded recycle failure", "", "",
            ClientInstance: "one", SubjectType: RecyclePreviewEvidence.Subject, SubjectId: entry.Key,
            Evidence: new IssueEvidence(Operations: ["RecycleRetention"], Files: [new(null, null, source, destination)])));
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        Task<MaintenancePlan> Inspect() => maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        var preview = await Inspect();
        preview.Actions.Should().BeEmpty();
        preview.OperationResults.Should().ContainSingle().Which.State.Should().Be("partial");
        preview.Diagnostics.Should().ContainSingle(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
        var held = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code);
        held.ResolvedAt.Should().BeNull();
        held.SubjectId.Should().Be(entry.Key);
        File.ReadAllText(destination).Should().Be("surviving-payload");
        MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(original);
        // Actual manual recovery/absence, not the terminal state alone, resolves the warning.
        File.Move(destination, Path.Combine(_root, "recovered-payload"));
        (await Inspect()).OperationResults.Should().ContainSingle().Which.State.Should().Be("ready");
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == held.Id)).ResolvedAt.Should().NotBeNull();
        File.ReadAllText(Path.Combine(_root, "recovered-payload")).Should().Be("surviving-payload");
        MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(original);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiredRecycleReceiptRequiresCurrentVerifiedStorage(bool changedRoot)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true;
        var root = Path.Combine(_root, ".recycle", "one");
        var path = Path.Combine(root, "20260101010101000-file.mkv");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", path), "one", "source", path,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        ledger.Write(entry);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new(RecyclePreviewEvidence.Code, "automation", "Older recorded recycle failure", "", "",
            ClientInstance: "one", SubjectType: RecyclePreviewEvidence.Subject, SubjectId: entry.Key));
        const string generic = "maintenance.preview.local-inspection-failed";
        await reporter.ReportAsync(new(generic, "automation", "Older local inspection failure", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "RecycleRetention",
            Evidence: new IssueEvidence(Operations: ["RecycleRetention"])));
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        Task<MaintenancePlan> Inspect() => maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        if (changedRoot)
        {
            cfg.Path = Path.Combine(_root, "replacement");
            Directory.CreateDirectory(Path.Combine(cfg.Path, "one"));
        }
        (await Inspect()).Actions.Should().BeEmpty();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code)).ResolvedAt.Should().BeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == generic)).ResolvedAt.Should().BeNull();
        cfg.Path = Path.Combine(_root, ".recycle"); Directory.CreateDirectory(root);
        (await Inspect()).Actions.Should().BeEmpty();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code)).ResolvedAt.Should().NotBeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == generic)).ResolvedAt.Should().NotBeNull();
    }

    [SkippableFact]
    public async Task RetiredRecycleReceiptWithDanglingLinkRemainsAmbiguous()
    {
        Skip.If(OperatingSystem.IsWindows(), "Requires creating an unprivileged symbolic link on a disposable fixture.");
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var path = Path.Combine(root, "20260101010101000-link.mkv");
        File.CreateSymbolicLink(path, Path.Combine(_root, "missing-target"));
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var retired = new RecycleEntry(RecycleLedger.Key("one", path), "one", "source", path,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        ledger.Write(retired);
        var proof = new RecyclePreviewEvidence();
        _deletion.InspectRecycleEntries("one", proof).Should().ContainSingle().Which.State.Should().Be("ambiguous");
        proof.Retired.Should().BeEmpty();
        var preview = await Preview(MaintenanceOperation.RecycleRetention);
        preview.Actions.Should().BeEmpty();
        preview.Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
        File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint).Should().BeTrue();
    }

    [Fact]
    public async Task RetiredRecycleResidueFromPreviousRootIsProtectedFromOrphanCleanup()
    {
        var cfg = ClientConfig.Maintenance;
        cfg.Orphans.Enabled = true; cfg.Orphans.MinimumAgeMinutes = 0;
        var root = Path.Combine(_root, ".old-recycle", "one"); Directory.CreateDirectory(root);
        var destination = Path.Combine(root, "20260101010101000-residue.mkv");
        var absent = Path.Combine(root, "20260101010101000-absent.mkv");
        var ordinary = Path.Combine(_root, "ordinary.mkv");
        File.WriteAllText(destination, "retired-payload"); File.WriteAllText(ordinary, "ordinary-payload");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        foreach (var path in new[] { destination, absent })
            ledger.Write(new(RecycleLedger.Key("one", path), "one", "source", path,
                DateTimeOffset.UtcNow.AddDays(-40), "purged")
            { StorageRoot = root });
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().NotContain(a => a.Path == destination);
        plan.Actions.Should().Contain(a => a.Path == ordinary);
        var reserved = _deletion.GetRecoveryPaths();
        reserved.Should().Contain(destination).And.NotContain(absent);
        (await _deletion.DeleteOrphanFileAsync("one", destination, await _inventory.BuildAsync())).Success.Should().BeFalse();
        File.ReadAllText(destination).Should().Be("retired-payload");
        File.ReadAllText(ordinary).Should().Be("ordinary-payload");
    }

    [Fact]
    public async Task RetiredRecycleWithOverlappingActiveReservationDoesNotAuthorizeCleanup()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var parent = Path.Combine(root, "20260101010101000-directory"); Directory.CreateDirectory(parent);
        var path = Path.Combine(parent, "residue.mkv"); File.WriteAllText(path, "keep");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var retired = new RecycleEntry(RecycleLedger.Key("one", path), "one", "old-source", path,
            DateTimeOffset.UtcNow.AddDays(-40), "restored")
        { StorageRoot = root };
        var active = new RecycleEntry(RecycleLedger.Key("one", parent), "one", "active-source", parent,
            DateTimeOffset.UtcNow.AddDays(-40), "preparing")
        { StorageRoot = root };
        ledger.Write(retired); ledger.Write(active);
        var proof = new RecyclePreviewEvidence();
        _deletion.InspectRecycleEntries("one", proof).Should().ContainSingle().Which.Key.Should().Be(active.Key);
        proof.Retired.Should().NotContain(retired.Key);
        var preview = await Preview(MaintenanceOperation.RecycleRetention);
        preview.Actions.Should().BeEmpty();
        preview.Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
        File.ReadAllText(path).Should().Be("keep");
    }

    [Fact]
    public async Task RetiredRecycleDirectoryIsNotOwnedByAnActiveChildReservation()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var parent = Path.Combine(root, "20260101010101000-directory"); Directory.CreateDirectory(parent);
        var activeChild = Path.Combine(parent, "active.mkv"); File.WriteAllText(activeChild, "active");
        var unknownChild = Path.Combine(parent, "residue.mkv"); File.WriteAllText(unknownChild, "residue");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var retired = new RecycleEntry(RecycleLedger.Key("one", parent), "one", "old-source", parent,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        var active = new RecycleEntry(RecycleLedger.Key("one", activeChild), "one", "active-source", activeChild,
            DateTimeOffset.UtcNow.AddDays(-40), "preparing")
        { StorageRoot = root };
        ledger.Write(retired); ledger.Write(active);
        var proof = new RecyclePreviewEvidence();
        var inspected = _deletion.InspectRecycleEntries("one", proof);
        inspected.Should().Contain(entry => entry.Key == retired.Key && entry.State == "ambiguous");
        inspected.Should().Contain(entry => entry.Key == active.Key && entry.State == "preparing");
        proof.Retired.Should().NotContain(retired.Key);
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().BeEmpty();
        File.ReadAllText(unknownChild).Should().Be("residue");
        File.ReadAllText(activeChild).Should().Be("active");
    }

    [Theory]
    [InlineData("one")]
    [InlineData("retired-client")]
    public async Task RetiredRecycleDirectoryCannotBeReadoptedAfterCategorySplit(string recordedClient)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin;
        cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.SplitByCategory = false;
        var root = Path.Combine(_root, ".recycle", "one");
        var parent = Path.Combine(root, "movies"); Directory.CreateDirectory(parent);
        var child = Path.Combine(parent, "20260101010101000-residue.mkv"); File.WriteAllText(child, "residue");
        var sibling = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "books")).FullName, "20260101010101000-healthy.mkv");
        File.WriteAllText(sibling, "healthy");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var retired = new RecycleEntry(RecycleLedger.Key(recordedClient, parent), recordedClient, "old-source", parent,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        ledger.Write(retired);
        var original = MaintenancePersistence.ReadRaw(_db, retired.Key);
        cfg.SplitByCategory = true;
        var preview = await Preview(MaintenanceOperation.RecycleRetention);
        preview.Actions.Should().ContainSingle().Which.Path.Should().Be(sibling);
        preview.Actions.Single().Kind.Should().Be(MaintenanceActionKind.RegisterRecycleEntry);
        preview.Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
        FluentActions.Invoking(() => _deletion.RegisterLegacyRecycleEntry("one", child)).Should().Throw<InvalidOperationException>();
        _deletion.RegisterLegacyRecycleEntry("one", sibling);
        ledger.Read().Should().HaveCount(2).And.Contain(e => e.Destination == sibling && e.State == "committed");
        MaintenancePersistence.ReadRaw(_db, retired.Key).Should().Be(original);
        File.ReadAllText(child).Should().Be("residue"); File.ReadAllText(sibling).Should().Be("healthy");
    }

    [Theory]
    [InlineData(false, "one")]
    [InlineData(true, "one")]
    [InlineData(false, "retired-client")]
    [InlineData(true, "retired-client")]
    public async Task PreviouslyAdoptedRecycleChildCannotBePurgedUnderResidualRetiredParent(bool direct, string recordedClient)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin;
        cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.SplitByCategory = true;
        var root = Path.Combine(_root, ".recycle", "one");
        var parent = Path.Combine(root, "movies"); Directory.CreateDirectory(parent);
        var child = Path.Combine(parent, "20260101010101000-residue.mkv"); File.WriteAllText(child, "residue");
        var sibling = Path.Combine(root, "20260101010101000-healthy.mkv"); File.WriteAllText(sibling, "healthy");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var retired = new RecycleEntry(RecycleLedger.Key(recordedClient, parent), recordedClient, "old-source", parent,
            DateTimeOffset.UtcNow.AddDays(-40), "restored")
        { StorageRoot = root };
        var adopted = new RecycleEntry(RecycleLedger.Key("one", child), "one", child, child,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        var healthy = new RecycleEntry(RecycleLedger.Key("one", sibling), "one", "healthy-source", sibling,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(retired); ledger.Write(adopted); ledger.Write(healthy);
        var raw = MaintenancePersistence.ReadRaw(_db, retired.Key);
        if (direct)
        {
            var reviewed = _deletion.InspectRecycleFiles(adopted).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
            await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", adopted.Key, reviewed)).Should().ThrowAsync<IOException>();
        }
        else
        {
            var preview = await Preview(MaintenanceOperation.RecycleRetention);
            preview.Actions.Should().ContainSingle().Which.Path.Should().Be(sibling);
            preview.Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
            _deletion.InspectRecycleEntries("one").Should().Contain(entry => entry.Key == adopted.Key && entry.State == "ambiguous");
        }
        File.ReadAllText(child).Should().Be("residue"); File.ReadAllText(sibling).Should().Be("healthy");
        MaintenancePersistence.ReadRaw(_db, retired.Key).Should().Be(raw);
        ledger.Read().Should().Contain(entry => entry.Key == adopted.Key && entry.State == "committed");
    }

    [Fact]
    public async Task ExactActiveRecycleReceiptRemainsIndependentOfRetiredAlias()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin;
        cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.SplitByCategory = true;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var path = Path.Combine(root, "20260101010101000-current.mkv"); File.WriteAllText(path, "keep");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var retired = new RecycleEntry(RecycleLedger.Key("other", path), "other", "old-source", path,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        var active = new RecycleEntry(RecycleLedger.Key("one", path), "one", "actual-source", path,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(retired); ledger.Write(active);
        _deletion.InspectRecycleEntries("one").Should().ContainSingle().Which.State.Should().Be("committed");
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Which.Path.Should().Be(path);
        File.ReadAllText(path).Should().Be("keep");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryRemovalPreservesResidualRetiredPayloadFromOldRecycleRoot(bool recycle)
    {
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var root = Path.Combine(_root, ".old-recycle", "one"); Directory.CreateDirectory(root);
        var protectedTorrent = AddTorrent("abc", ".old-recycle/one/residue.mkv");
        var healthy = AddTorrent("def", "ordinary.mkv");
        var destination = Path.Combine(root, "residue.mkv");
        var retired = new RecycleEntry(RecycleLedger.Key("one", destination), "one", "old-source", destination,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Write(retired);
        var result = await _deletion.RemoveTorrentAsync("one", protectedTorrent.Hash, true);
        result.ContentPreserved.Should().BeTrue();
        if (recycle) result.Success.Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(hashes => hashes.Contains(protectedTorrent.Hash)), true,
            It.IsAny<CancellationToken>()), Times.Never);
        File.ReadAllText(destination).Should().Be("data");
        var ordinary = await _deletion.RemoveTorrentAsync("one", healthy.Hash, true);
        ordinary.Success.Should().BeTrue(ordinary.Error);
        _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(hashes => hashes.Contains(healthy.Hash)), !recycle,
            It.IsAny<CancellationToken>()), Times.Once);
        File.ReadAllText(destination).Should().Be("data");
    }

    [Theory]
    [InlineData(false, "preparing", true)]
    [InlineData(false, "preparing", false)]
    [InlineData(false, "needs-recovery", true)]
    [InlineData(false, "needs-recovery", false)]
    [InlineData(false, "committed", false)]
    [InlineData(true, "preparing", true)]
    [InlineData(true, "preparing", false)]
    [InlineData(true, "needs-recovery", true)]
    [InlineData(true, "needs-recovery", false)]
    [InlineData(true, "committed", false)]
    public async Task OrdinaryRemovalPreservesActiveRecycleReceiptAtOldRoot(bool recycle, string state, bool source)
    {
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        var root = Path.Combine(_root, ".old-recycle", "one"); Directory.CreateDirectory(root);
        var target = AddTorrent("abc", ".old-recycle/one/active.mkv");
        var healthy = AddTorrent("def", "ordinary.mkv");
        var path = Path.Combine(root, "active.mkv");
        var alternate = Path.Combine(root, "alternate.mkv");
        var destination = source ? alternate : path;
        var entry = new RecycleEntry(RecycleLedger.Key("one", destination), "one", source ? path : alternate, destination,
            DateTimeOffset.UtcNow.AddDays(-40), state)
        { StorageRoot = root };
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        ledger.Write(entry);

        var result = await _deletion.RemoveTorrentAsync("one", target.Hash, true);
        result.ContentPreserved.Should().BeTrue();
        if (recycle) result.Success.Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(hashes => hashes.Contains(target.Hash)), true,
            It.IsAny<CancellationToken>()), Times.Never);
        File.ReadAllText(path).Should().Be("data");
        ledger.Read().Single(row => row.Key == entry.Key).Should().BeEquivalentTo(entry);

        // A genuine independent torrent can still create and finish its own staging receipt.
        var ordinary = await _deletion.RemoveTorrentAsync("one", healthy.Hash, true);
        ordinary.Success.Should().BeTrue(ordinary.Error);
        _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(hashes => hashes.Contains(healthy.Hash)), !recycle,
            It.IsAny<CancellationToken>()), Times.Once);
        if (recycle) ledger.Read().Should().Contain(row => row.TorrentHash == healthy.Hash && row.State == "committed");
        File.ReadAllText(path).Should().Be("data");
        ledger.Read().Single(row => row.Key == entry.Key).Should().BeEquivalentTo(entry);
    }

    [Theory]
    [InlineData(false, "committed", false)]
    [InlineData(false, "preparing", true)]
    [InlineData(false, "needs-recovery", false)]
    [InlineData(false, "restored", false)]
    [InlineData(false, "purged", false)]
    [InlineData(true, "committed", false)]
    [InlineData(true, "preparing", true)]
    [InlineData(true, "needs-recovery", false)]
    [InlineData(true, "restored", false)]
    [InlineData(true, "purged", false)]
    public async Task RecycleStagingCannotCreateDestinationInsideAnotherDurableReservation(bool orphan, string state, bool reserveSource)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var oldRoot = Path.Combine(_root, "old-recycle");
        var reserved = Path.Combine(oldRoot, "reserved");
        Directory.CreateDirectory(reserved);
        var existing = Path.Combine(reserved, "keep.mkv");
        File.WriteAllText(existing, "reserved payload");
        var destination = reserveSource ? Path.Combine(oldRoot, "other-destination") : reserved;
        var entry = new RecycleEntry(RecycleLedger.Key("other", destination), "other", reserveSource ? reserved : "original", destination,
            DateTimeOffset.UtcNow.AddDays(-40), state)
        { StorageRoot = oldRoot };
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        ledger.Write(entry);
        var raw = MaintenancePersistence.ReadRaw(_db, entry.Key);
        var forbiddenRoot = Path.Combine(reserved, "new-recycle");
        ClientConfig.Maintenance.RecycleBin.Path = forbiddenRoot;
        var torrent = orphan ? null : AddTorrent();
        var source = Path.Combine(_root, "movie.mkv");
        if (orphan) File.WriteAllText(source, "data");

        if (orphan)
            await FluentActions.Awaiting(() => _deletion.QuarantineFileAsync("one", source)).Should().ThrowAsync<IOException>();
        else
            (await _deletion.RemoveTorrentAsync("one", torrent!.Hash, true)).Success.Should().BeFalse();
        File.ReadAllText(source).Should().Be("data");
        File.ReadAllText(existing).Should().Be("reserved payload");
        Directory.Exists(forbiddenRoot).Should().BeFalse();
        ledger.Read().Should().ContainSingle();
        MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(raw);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        // Switching to disjoint storage can stage a new payload using its own exact preparation receipt.
        ClientConfig.Maintenance.RecycleBin.Path = Path.Combine(_root, "healthy-recycle");
        var healthy = Path.Combine(_root, "healthy.mkv");
        if (orphan)
        {
            File.WriteAllText(healthy, "healthy");
            (await _deletion.QuarantineFileAsync("one", healthy)).Success.Should().BeTrue();
        }
        else
        {
            var other = AddTorrent("def", "healthy.mkv");
            var result = await _deletion.RemoveTorrentAsync("one", other.Hash, true);
            result.Success.Should().BeTrue(result.Error);
        }
        File.Exists(healthy).Should().BeFalse();
        ledger.Read().Should().Contain(row => row.Source == healthy && row.State == "committed");
        MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(raw);
    }

    [SkippableTheory]
    [InlineData("committed")]
    [InlineData("purged")]
    public async Task RecycleStagingCannotCreateDestinationUnderPhysicalBindAlias(string state)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace to test actual recycle bind aliases.");
        var oldRoot = Path.Combine(_root, "old-recycle");
        var reserved = Directory.CreateDirectory(Path.Combine(oldRoot, "reserved")).FullName;
        var alias = Directory.CreateDirectory(Path.Combine(_root, "alias")).FullName;
        var entry = new RecycleEntry(RecycleLedger.Key("other", reserved), "other", "original", reserved,
            DateTimeOffset.UtcNow.AddDays(-40), state)
        { StorageRoot = oldRoot };
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        ledger.Write(entry);
        var torrent = AddTorrent();
        await FixtureMountAsync("mount", "--bind", reserved, alias);
        try
        {
            ClientConfig.Maintenance.RecycleBin.Path = Path.Combine(alias, "new-recycle");
            (await _deletion.RemoveTorrentAsync("one", torrent.Hash, true)).Success.Should().BeFalse();
            Directory.EnumerateFileSystemEntries(reserved).Should().BeEmpty();
            File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
            ledger.Read().Should().ContainSingle();
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally { await FixtureMountAsync("umount", alias); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecycleStagingRechecksLateDestinationReservationBeforeActualMove(bool orphan)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var root = Path.Combine(_root, "new-recycle");
        ClientConfig.Maintenance.RecycleBin.Path = root;
        var torrent = orphan ? null : AddTorrent();
        var source = Path.Combine(_root, "movie.mkv");
        if (orphan) File.WriteAllText(source, "data");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var late = new RecycleEntry(RecycleLedger.Key("other", root), "other", "original", root,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = _root };
        var actual = new PathMappingService();
        var paths = new Mock<IPathMappingService>();
        var injected = false;
        paths.Setup(p => p.Resolve(It.IsAny<string>(), It.IsAny<IReadOnlyList<PathMappingConfig>>()))
            .Returns((string path, IReadOnlyList<PathMappingConfig> mappings) => actual.Resolve(path, mappings));
        paths.Setup(p => p.IsSafeDescendant(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string path, string parent) => actual.IsSafeDescendant(path, parent));
        paths.Setup(p => p.ValidateLocalPath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string path, string parent, bool requireFile) =>
            {
                if (!injected && path == source && ledger.Read().Any(row => row.State == "preparing"))
                {
                    ledger.Write(late);
                    injected = true;
                }
                return actual.ValidateLocalPath(path, parent, requireFile);
            });
        var deletion = new SafeDeletionService(_registry.Object, _inventory, paths.Object, _config,
            NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var result = orphan ? await deletion.QuarantineFileAsync("one", source) : await deletion.RemoveTorrentAsync("one", torrent!.Hash, true);
        injected.Should().BeTrue();
        result.Success.Should().BeFalse();
        File.ReadAllText(source).Should().Be("data");
        ledger.Read().Should().ContainSingle(row => row.Key == late.Key && row.State == "committed");
        ledger.Read().Should().ContainSingle(row => row.ClientInstanceId == "one" && row.State == "restored");
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Should().BeEmpty();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProtectedRecycleStagingHonorsDestinationReservationBeforeAndAfterRecordOnlyDispatch(bool late)
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        torrent.IsPrivate = true;
        torrent.CompletionOn = 1;
        ClientConfig.Trackers = [new()
        {
            Uri = "https://tracker.example",
            Protection = new() { CompletionMode = "time", MinimumSeedHours = 5.0 / 3600, AdditionalSeedHours = 0, AccountingGraceMinutes = 1 }
        }];
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        for (var scan = 0; scan < 5; scan++)
        {
            _hnrClock.Now = _hnrClock.Now.AddSeconds(25);
            torrent.SeedingTime += 25;
            _seeding.GetProtectionDecisions(torrent, trackers, observe: true);
        }
        var parent = Directory.CreateDirectory(Path.Combine(_root, "old-reserved")).FullName;
        var root = Path.Combine(parent, "new-recycle");
        ClientConfig.Maintenance.RecycleBin.Path = root;
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var reservation = new RecycleEntry(RecycleLedger.Key("other", parent), "other", "original", parent,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = _root };
        if (!late) ledger.Write(reservation);
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            _torrents.Remove(torrent);
            if (late) ledger.Write(reservation);
            return true;
        });
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().BeFalse();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        ledger.Read().Should().ContainSingle(row => row.Key == reservation.Key && row.State == "purged");
        if (late)
            ledger.Read().Should().ContainSingle(row => row.ClientInstanceId == "one" && row.State == "needs-recovery");
        else
        {
            ledger.Read().Should().ContainSingle();
            Directory.Exists(root).Should().BeFalse();
        }
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), late ? Times.Once() : Times.Never());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AbsentRecycleRootCannotResolveARecordedRootInspectionFailure()
    {
        ClientConfig.Maintenance.RecycleBin.RetentionEnabled = true;
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new(RecyclePreviewEvidence.Code, "automation", "Older root failure", "", "",
            ClientInstance: "one", SubjectType: RecyclePreviewEvidence.Subject, SubjectId: RecyclePreviewEvidence.Root));
        const string generic = "maintenance.preview.local-inspection-failed";
        await reporter.ReportAsync(new(generic, "automation", "Older local inspection failure", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "RecycleRetention",
            Evidence: new IssueEvidence(Operations: ["RecycleRetention"])));
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        Task<MaintenancePlan> Inspect() => maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        var missing = await Inspect(); missing.Actions.Should().BeEmpty();
        missing.OperationResults.Should().ContainSingle().Which.State.Should().Be("ready");
        missing.OperationResults.Single().Reason.Should().NotBeNullOrEmpty();
        missing.Diagnostics.Should().BeEmpty();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code)).ResolvedAt.Should().BeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == generic)).ResolvedAt.Should().BeNull();
        Directory.CreateDirectory(Path.Combine(_root, ".recycle", "one"));
        (await Inspect()).Actions.Should().BeEmpty();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code)).ResolvedAt.Should().NotBeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == generic)).ResolvedAt.Should().NotBeNull();
    }

    [Fact]
    public void RecycleRootUnavailableAfterPathValidationDoesNotPublishVerifiedProof()
    {
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var actual = new PathMappingService();
        var paths = new Mock<IPathMappingService>();
        paths.Setup(p => p.ValidateLocalPath(root, root, false)).Returns(() =>
        {
            var issue = actual.ValidateLocalPath(root, root);
            Directory.Delete(root);
            return issue;
        });
        var deletion = new SafeDeletionService(_registry.Object, _inventory, paths.Object, _config,
            NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var proof = new RecyclePreviewEvidence();
        FluentActions.Invoking(() => deletion.InspectRecycleEntries("one", proof)).Should().Throw<IOException>();
        proof.RootVerified.Should().BeFalse();
    }

    [SkippableTheory]
    [InlineData("20260101010101000-movie.mkv", "20260101010101000-MOVIE.mkv")]
    [InlineData("20260101010101000-café.mkv", "20260101010101000-café.mkv")]
    public async Task RecordedRetiredRecyclePhysicalAliasCannotBeReadoptedOnMac(string actual, string recorded)
    {
        Skip.If(!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS(), "Verifies conservative Mac and exact Linux filesystem comparison.");
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var path = Path.Combine(root, actual); File.WriteAllText(path, "keep");
        var old = Path.Combine(root, recorded);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        ledger.Write(new(RecycleLedger.Key("one", old), "one", "old-source", old,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root });
        var preview = await Preview(MaintenanceOperation.RecycleRetention);
        if (OperatingSystem.IsMacOS())
        {
            preview.Actions.Should().BeEmpty();
            FluentActions.Invoking(() => _deletion.RegisterLegacyRecycleEntry("one", path)).Should().Throw<InvalidOperationException>();
            if (File.Exists(old))
            {
                var adopted = new RecycleEntry(RecycleLedger.Key("one", path), "one", path, path,
                    DateTimeOffset.UtcNow.AddDays(-40), "committed")
                { StorageRoot = root };
                ledger.Write(adopted);
                var reviewed = _deletion.InspectRecycleFiles(adopted).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
                await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", adopted.Key, reviewed)).Should().ThrowAsync<IOException>();
            }
        }
        else
        {
            preview.Actions.Should().ContainSingle().Which.Path.Should().Be(path);
            _deletion.RegisterLegacyRecycleEntry("one", path);
            ledger.Read().Should().HaveCount(2);
        }
        File.ReadAllText(path).Should().Be("keep");
    }

    [Fact]
    public async Task ForeignRetiredRecycleResidueReportsCurrentScopeAndResolvesAfterPhysicalAbsence()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.SplitByCategory = true;
        var root = Path.Combine(_root, ".recycle", "one");
        var parent = Path.Combine(root, "movies"); Directory.CreateDirectory(parent);
        var path = Path.Combine(parent, "residue.mkv"); File.WriteAllText(path, "keep");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var retired = new RecycleEntry(RecycleLedger.Key("removed-client", parent), "removed-client", "old-source", parent,
            DateTimeOffset.UtcNow.AddDays(-40), "purged", "old-hash")
        { StorageRoot = root };
        ledger.Write(retired);
        var original = MaintenancePersistence.ReadRaw(_db, retired.Key);
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        Task<MaintenancePlan> Inspect() => maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        var preview = await Inspect(); preview.Actions.Should().BeEmpty();
        var warning = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code);
        warning.ClientInstance.Should().Be("one"); warning.SubjectId.Should().Be(retired.Key); warning.ResolvedAt.Should().BeNull();
        warning.TryReadVerificationEvidence(out var evidence).Should().BeTrue();
        evidence!.Files.Should().ContainSingle().Which.TorrentHash.Should().BeNull();
        Directory.Move(parent, Path.Combine(_root, "recovered"));
        (await Inspect()).Actions.Should().BeEmpty();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == warning.Id)).ResolvedAt.Should().NotBeNull();
        File.ReadAllText(Path.Combine(_root, "recovered", "residue.mkv")).Should().Be("keep");
        MaintenancePersistence.ReadRaw(_db, retired.Key).Should().Be(original);
    }

    [Fact]
    public async Task RetiredRecycleAncestorAppearingDuringPurgeHoldsTheRemainingFiles()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.SplitByCategory = true;
        var root = Path.Combine(_root, ".recycle", "one");
        var parent = Path.Combine(root, "movies");
        var directory = Path.Combine(parent, "20260101010101000-directory"); Directory.CreateDirectory(directory);
        var first = Path.Combine(directory, "first.mkv"); var second = Path.Combine(directory, "second.mkv");
        File.WriteAllText(first, "first"); File.WriteAllText(second, "second");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var active = new RecycleEntry(RecycleLedger.Key("one", directory), "one", directory, directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        var retired = new RecycleEntry(RecycleLedger.Key("one", parent), "one", "old-source", parent,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        ledger.Write(active);
        var reviewed = _deletion.InspectRecycleFiles(active).OrderBy(file => file.Path)
            .Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
        var count = 0;
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", active.Key, reviewed,
            fileDeleted: _ => { count++; ledger.Write(retired); })).Should().ThrowAsync<IOException>();
        count.Should().Be(1);
        File.Exists(first).Should().BeFalse(); File.ReadAllText(second).Should().Be("second");
        ledger.Read().Should().Contain(entry => entry.Key == active.Key && entry.State == "committed");
        ledger.Read().Should().Contain(entry => entry.Key == retired.Key && entry.State == "purged");
    }

    [Theory]
    [InlineData(false, "one")]
    [InlineData(true, "one")]
    [InlineData(false, "removed-client")]
    [InlineData(true, "removed-client")]
    public async Task ActiveRecycleDirectoryCannotPurgeResidualRetiredDescendant(bool direct, string retiredClient)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin;
        cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.SplitByCategory = true;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Path.Combine(root, "20260101010101000-directory"); Directory.CreateDirectory(directory);
        var child = Path.Combine(directory, "retired.mkv"); File.WriteAllText(child, "retired");
        var other = Path.Combine(directory, "other.mkv"); File.WriteAllText(other, "other");
        var independent = Path.Combine(root, "20260101010101000-independent.mkv"); File.WriteAllText(independent, "independent");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var active = new RecycleEntry(RecycleLedger.Key("one", directory), "one", directory, directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        var retired = new RecycleEntry(RecycleLedger.Key(retiredClient, child), retiredClient, "old-source", child,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        var sibling = new RecycleEntry(RecycleLedger.Key("one", independent), "one", "other-source", independent,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(active); ledger.Write(retired); ledger.Write(sibling);
        var raw = MaintenancePersistence.ReadRaw(_db, retired.Key);
        if (direct)
        {
            var reviewed = _deletion.InspectRecycleFiles(active).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
            await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", active.Key, reviewed)).Should().ThrowAsync<IOException>();
            File.ReadAllText(child).Should().Be("retired"); File.ReadAllText(other).Should().Be("other");
            ledger.Read().Should().Contain(entry => entry.Key == active.Key && entry.State == "committed");
        }
        else
        {
            using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
            await reporter.ReportAsync(new(RecyclePreviewEvidence.Code, "automation", "Older retired child failure", "", "",
                ClientInstance: "one", SubjectType: RecyclePreviewEvidence.Subject, SubjectId: retired.Key));
            await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
                .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
            using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
                Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
            Task<MaintenancePlan> Inspect() => maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
            var preview = await Inspect();
            preview.Actions.Should().ContainSingle().Which.Path.Should().Be(independent);
            _deletion.InspectRecycleEntries("one").Should().Contain(entry => entry.Key == active.Key && entry.State == "ambiguous");
            var issues = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == RecyclePreviewEvidence.Code && i.ResolvedAt == null).ToListAsync();
            issues.Select(i => i.SubjectId).Should().BeEquivalentTo([active.Key, retired.Key]);
            File.ReadAllText(child).Should().Be("retired"); File.ReadAllText(other).Should().Be("other");
            File.ReadAllText(independent).Should().Be("independent");
            // Manually recover the residual child; a truly absent terminal descendant no longer blocks its parent.
            File.Move(child, Path.Combine(_root, "recovered-retired.mkv"));
            var recovered = await Inspect();
            recovered.Actions.Select(a => a.Path).Should().BeEquivalentTo([directory, independent]);
            (await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == RecyclePreviewEvidence.Code && i.ResolvedAt == null).ToListAsync()).Should().BeEmpty();
            var reviewed = _deletion.InspectRecycleFiles(active).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
            (await _deletion.PurgeRecycleEntryAsync("one", active.Key, reviewed)).Should().Be(5);
            File.ReadAllText(Path.Combine(_root, "recovered-retired.mkv")).Should().Be("retired");
        }
        File.ReadAllText(independent).Should().Be("independent");
        MaintenancePersistence.ReadRaw(_db, retired.Key).Should().Be(raw);
    }

    [Fact]
    public async Task RetiredRecycleDescendantAppearingDuringPurgeHoldsTheRemainingFiles()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Path.Combine(root, "20260101010101000-directory"); Directory.CreateDirectory(directory);
        var first = Path.Combine(directory, "first.mkv"); var second = Path.Combine(directory, "second.mkv");
        File.WriteAllText(first, "first"); File.WriteAllText(second, "second");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var active = new RecycleEntry(RecycleLedger.Key("one", directory), "one", directory, directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        var retired = new RecycleEntry(RecycleLedger.Key("one", second), "one", "old-source", second,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = root };
        ledger.Write(active);
        var reviewed = _deletion.InspectRecycleFiles(active).OrderBy(file => file.Path)
            .Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
        var count = 0;
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", active.Key, reviewed,
            fileDeleted: _ => { count++; ledger.Write(retired); })).Should().ThrowAsync<IOException>();
        count.Should().Be(1); File.Exists(first).Should().BeFalse(); File.ReadAllText(second).Should().Be("second");
        ledger.Read().Should().Contain(entry => entry.Key == active.Key && entry.State == "committed");
        ledger.Read().Should().Contain(entry => entry.Key == retired.Key && entry.State == "purged");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiredRecyclePhysicalHardlinkAliasCannotBeRegisteredOrPurged(bool directory)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var oldRoot = Path.Combine(_root, ".old-recycle", "one"); Directory.CreateDirectory(oldRoot);
        var source = Path.Combine(oldRoot, "old-payload.mkv"); File.WriteAllText(source, "residue");
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var candidate = Path.Combine(root, directory ? "20260101010101000-directory" : "20260101010101000-alias.mkv");
        var alias = directory ? Path.Combine(Directory.CreateDirectory(candidate).FullName, "alias.mkv") : candidate;
        await CreateFixtureHardlinkAsync(source, alias);
        var healthy = Path.Combine(root, "20260101010101000-healthy.mkv"); File.WriteAllText(healthy, "healthy");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var retired = new RecycleEntry(RecycleLedger.Key("one", source), "one", "old-source", source,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = oldRoot };
        ledger.Write(retired);
        var raw = MaintenancePersistence.ReadRaw(_db, retired.Key);
        var preview = await Preview(MaintenanceOperation.RecycleRetention);
        preview.Actions.Should().ContainSingle().Which.Path.Should().Be(healthy);
        preview.Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
        var registration = FluentActions.Invoking(() => _deletion.RegisterLegacyRecycleEntry("one", candidate)).Should().Throw<Exception>().Which;
        Assert.True(registration is IOException or InvalidOperationException);
        // A receipt adopted by older code is also insufficient to authorize the same physical alias.
        var adopted = new RecycleEntry(RecycleLedger.Key("one", candidate), "one", candidate, candidate,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(adopted);
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Which.Path.Should().Be(healthy);
        var reviewed = _deletion.InspectRecycleFiles(adopted).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", adopted.Key, reviewed)).Should().ThrowAsync<IOException>();
        File.ReadAllText(source).Should().Be("residue"); File.ReadAllText(alias).Should().Be("residue"); File.ReadAllText(healthy).Should().Be("healthy");
        MaintenancePersistence.ReadRaw(_db, retired.Key).Should().Be(raw);
    }

    [Fact]
    public async Task RetiredRecyclePhysicalAliasAppearingDuringPurgeHoldsTheRemainingFile()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var oldRoot = Path.Combine(_root, ".old-recycle", "one"); Directory.CreateDirectory(oldRoot);
        var old = Path.Combine(oldRoot, "old.mkv"); File.WriteAllText(old, "independent");
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Path.Combine(root, "20260101010101000-directory"); Directory.CreateDirectory(directory);
        var first = Path.Combine(directory, "first.mkv"); var second = Path.Combine(directory, "second.mkv");
        File.WriteAllText(first, "first"); File.WriteAllText(second, "second");
        var lateAlias = Path.Combine(_root, "late-alias.mkv"); await CreateFixtureHardlinkAsync(second, lateAlias);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var active = new RecycleEntry(RecycleLedger.Key("one", directory), "one", directory, directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        var retired = new RecycleEntry(RecycleLedger.Key("one", old), "one", "old-source", old,
            DateTimeOffset.UtcNow.AddDays(-40), "purged")
        { StorageRoot = oldRoot };
        ledger.Write(active); ledger.Write(retired);
        var original = MaintenancePersistence.ReadRaw(_db, retired.Key);
        var reviewed = _deletion.InspectRecycleFiles(active).OrderBy(file => file.Path)
            .Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
        var count = 0;
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", active.Key, reviewed,
            fileDeleted: _ => { count++; File.Move(lateAlias, old, overwrite: true); })).Should().ThrowAsync<IOException>();
        count.Should().Be(1); File.Exists(first).Should().BeFalse(); File.ReadAllText(second).Should().Be("second");
        File.ReadAllText(old).Should().Be("second"); MaintenancePersistence.ReadRaw(_db, retired.Key).Should().Be(original);
    }

    [SkippableFact]
    public async Task RetiredRecyclePhysicalBindAliasCannotBeRegisteredOrPurged()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace to test actual recycle bind aliases.");
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var oldRoot = Path.Combine(_root, ".old-recycle", "one");
        var source = Path.Combine(oldRoot, "old-directory"); Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "payload.mkv"), "residue");
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var alias = Path.Combine(root, "20260101010101000-alias"); Directory.CreateDirectory(alias);
        var healthy = Path.Combine(root, "20260101010101000-healthy.mkv"); File.WriteAllText(healthy, "healthy");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var retired = new RecycleEntry(RecycleLedger.Key("one", source), "one", "old-source", source,
            DateTimeOffset.UtcNow.AddDays(-40), "restored")
        { StorageRoot = oldRoot };
        ledger.Write(retired);
        await FixtureMountAsync("mount", "--bind", source, alias);
        try
        {
            (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Which.Path.Should().Be(healthy);
            FluentActions.Invoking(() => _deletion.RegisterLegacyRecycleEntry("one", alias)).Should().Throw<InvalidOperationException>();
            var adopted = new RecycleEntry(RecycleLedger.Key("one", alias), "one", alias, alias,
                DateTimeOffset.UtcNow.AddDays(-40), "committed")
            { StorageRoot = root };
            ledger.Write(adopted);
            (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Which.Path.Should().Be(healthy);
            var reviewed = _deletion.InspectRecycleFiles(adopted).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
            await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", adopted.Key, reviewed)).Should().ThrowAsync<IOException>();
            File.ReadAllText(Path.Combine(source, "payload.mkv")).Should().Be("residue");
            File.ReadAllText(Path.Combine(alias, "payload.mkv")).Should().Be("residue");
        }
        finally { await FixtureMountAsync("umount", alias); }
    }

    [Theory]
    [InlineData("committed", false, false)]
    [InlineData("committed", true, false)]
    [InlineData("preparing", false, true)]
    [InlineData("needs-recovery", true, true)]
    public async Task ActiveRecyclePhysicalAliasCannotBeReadoptedOrPurged(string state, bool directory, bool sourceReservation)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var oldRoot = Path.Combine(_root, ".old-recycle", "one"); Directory.CreateDirectory(oldRoot);
        var source = Path.Combine(oldRoot, "old-payload.mkv"); File.WriteAllText(source, "protected");
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var candidate = Path.Combine(root, directory ? "20260101010101000-directory" : "20260101010101000-alias.mkv");
        var alias = directory ? Path.Combine(Directory.CreateDirectory(candidate).FullName, "alias.mkv") : candidate;
        await CreateFixtureHardlinkAsync(source, alias);
        var healthy = Path.Combine(root, "20260101010101000-healthy.mkv"); File.WriteAllText(healthy, "healthy");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var destination = sourceReservation ? Path.Combine(oldRoot, "pending-destination.mkv") : source;
        var old = new RecycleEntry(RecycleLedger.Key("one", destination), "one", sourceReservation ? source : "old-source", destination,
            DateTimeOffset.UtcNow.AddDays(-40), state)
        { StorageRoot = oldRoot };
        ledger.Write(old);
        var raw = MaintenancePersistence.ReadRaw(_db, old.Key);
        var preview = await Preview(MaintenanceOperation.RecycleRetention);
        preview.Actions.Should().ContainSingle().Which.Path.Should().Be(healthy);
        var registration = FluentActions.Invoking(() => _deletion.RegisterLegacyRecycleEntry("one", candidate)).Should().Throw<Exception>().Which;
        Assert.True(registration is IOException or InvalidOperationException);
        var adopted = new RecycleEntry(RecycleLedger.Key("one", candidate), "one", candidate, candidate,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(adopted);
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Which.Path.Should().Be(healthy);
        var reviewed = _deletion.InspectRecycleFiles(adopted).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", adopted.Key, reviewed)).Should().ThrowAsync<IOException>();
        File.ReadAllText(source).Should().Be("protected"); File.ReadAllText(alias).Should().Be("protected");
        MaintenancePersistence.ReadRaw(_db, old.Key).Should().Be(raw);
        // Its own exact key and an unrelated physical file remain eligible.
        _deletion.RegisterLegacyRecycleEntry("one", healthy);
        var independent = ledger.Read().Single(entry => entry.Destination == healthy) with { RecycledAt = DateTimeOffset.UtcNow.AddDays(-40) };
        ledger.Write(independent);
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Which.Path.Should().Be(healthy);
        var independentFiles = _deletion.InspectRecycleFiles(independent).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
        (await _deletion.PurgeRecycleEntryAsync("one", independent.Key, independentFiles)).Should().Be(7);
        File.ReadAllText(source).Should().Be("protected"); File.ReadAllText(alias).Should().Be("protected");
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActiveRecyclePhysicalBindAliasCannotBeReadoptedOrPurged(bool bothCurrent, bool directFirst)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("TORRENTARR_TEST_PRIVATE_MOUNTS") == "1",
            "Run in an isolated Linux user/mount namespace to test actual recycle bind aliases.");
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var oldRoot = bothCurrent ? root : Path.Combine(_root, ".old-recycle", "one");
        var source = Path.Combine(oldRoot, "20260101010101000-source"); Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "payload.mkv"), "protected");
        var alias = Path.Combine(root, "20260101010101000-alias"); Directory.CreateDirectory(alias);
        var healthy = Path.Combine(root, "20260101010101000-healthy.mkv"); File.WriteAllText(healthy, "healthy");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var original = new RecycleEntry(RecycleLedger.Key("one", source), "one", "old-source", source,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = oldRoot };
        ledger.Write(original);
        var raw = MaintenancePersistence.ReadRaw(_db, original.Key);
        await FixtureMountAsync("mount", "--bind", source, alias);
        try
        {
            if (!bothCurrent)
            {
                (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Which.Path.Should().Be(healthy);
                FluentActions.Invoking(() => _deletion.RegisterLegacyRecycleEntry("one", alias)).Should().Throw<InvalidOperationException>();
            }
            var adopted = new RecycleEntry(RecycleLedger.Key("one", alias), "one", alias, alias,
                DateTimeOffset.UtcNow.AddDays(-40), "committed")
            { StorageRoot = root };
            ledger.Write(adopted);
            async Task RejectPurge(RecycleEntry entry)
            {
                var reviewed = _deletion.InspectRecycleFiles(entry).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
                await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", entry.Key, reviewed)).Should().ThrowAsync<IOException>();
            }
            if (directFirst) await RejectPurge(adopted);
            (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Which.Path.Should().Be(healthy);
            if (!directFirst) await RejectPurge(adopted);
            if (bothCurrent) await RejectPurge(original);
            File.ReadAllText(Path.Combine(source, "payload.mkv")).Should().Be("protected");
            File.ReadAllText(Path.Combine(alias, "payload.mkv")).Should().Be("protected");
            MaintenancePersistence.ReadRaw(_db, original.Key).Should().Be(raw);
        }
        finally { await FixtureMountAsync("umount", alias); }
    }

    [Fact]
    public async Task ActiveRecycleReceiptCannotExcludeAnotherActiveKeyAtExactSameDestination()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var path = Path.Combine(root, "20260101010101000-shared.mkv"); File.WriteAllText(path, "keep");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var own = new RecycleEntry(RecycleLedger.Key("one", path), "one", "source-one", path,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        var other = new RecycleEntry(RecycleLedger.Key("other", path), "other", "source-other", path,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(own); ledger.Write(other);
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().BeEmpty();
        var reviewed = _deletion.InspectRecycleFiles(own).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", own.Key, reviewed)).Should().ThrowAsync<IOException>();
        File.ReadAllText(path).Should().Be("keep");
        ledger.Read().Should().HaveCount(2).And.OnlyContain(entry => entry.State == "committed");
    }

    [Fact]
    public async Task OtherActiveRecyclePhysicalAliasAppearingDuringPurgeHoldsTheRemainingFile()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var oldRoot = Path.Combine(_root, ".old-recycle", "one"); Directory.CreateDirectory(oldRoot);
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Path.Combine(root, "20260101010101000-directory"); Directory.CreateDirectory(directory);
        var first = Path.Combine(directory, "first.mkv"); var second = Path.Combine(directory, "second.mkv");
        File.WriteAllText(first, "first"); File.WriteAllText(second, "second");
        var otherPath = Path.Combine(oldRoot, "other.mkv"); await CreateFixtureHardlinkAsync(second, otherPath);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var active = new RecycleEntry(RecycleLedger.Key("one", directory), "one", directory, directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        var other = new RecycleEntry(RecycleLedger.Key("one", otherPath), "one", "old-source", otherPath,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = oldRoot };
        ledger.Write(active);
        var reviewed = _deletion.InspectRecycleFiles(active).OrderBy(file => file.Path)
            .Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToArray();
        var count = 0;
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", active.Key, reviewed,
            fileDeleted: _ => { count++; ledger.Write(other); })).Should().ThrowAsync<IOException>();
        count.Should().Be(1); File.Exists(first).Should().BeFalse(); File.ReadAllText(second).Should().Be("second");
        File.ReadAllText(otherPath).Should().Be("second");
        ledger.Read().Should().Contain(entry => entry.Key == active.Key && entry.State == "committed");
        ledger.Read().Should().Contain(entry => entry.Key == other.Key && entry.State == "committed");
    }

    [Fact]
    public void RecycleReservationSnapshotReusesOneBoundedObservationOfIndependentPaths()
    {
        // The default retention cap is 100 files. Every independent own receipt must
        // remain eligible without restating the other 99 physical paths on each exclusion.
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var paths = Enumerable.Range(0, 100).Select(i => Path.Combine(root, $"payload-{i}.mkv")).ToArray();
        foreach (var path in paths) File.WriteAllText(path, "keep");
        var snapshot = new OrphanOwnershipIndex.ReservationSnapshot();
        var elapsed = Stopwatch.StartNew();
        foreach (var own in paths)
        {
            var others = paths.Where(path => path != own).ToArray();
            var ownership = new OrphanOwnershipIndex(new TorrentInventory(), CancellationToken.None, others, allowSmb: true, snapshot: snapshot);
            ownership.CanRemove(own, directory: false).Should().BeTrue();
        }
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
            for (var current = path; Path.GetDirectoryName(current) != null; current = Path.GetDirectoryName(current)!) unique.Add(current);
        snapshot.Paths.Keys.Should().BeEquivalentTo(unique);
        _output.WriteLine($"100 independent receipt exclusions; {snapshot.Paths.Count} distinct physical reservation observations; {elapsed.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task RetentionWithoutExpiredFiles_DoesNotProposeMutation()
    {
        var directory = Path.Combine(_root, ".recycle", "one");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "fresh"), "keep");
        var plan = await Preview(MaintenanceOperation.RecycleRetention);
        plan.Actions.Should().OnlyContain(a => a.Kind == MaintenanceActionKind.RegisterRecycleEntry);
        (await Apply(plan)).Applied.Should().Be(1);
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task CandidateInventory_CannotAuthorizeGlobalOwnership()
    {
        AddTorrent();
        var candidate = await _inventory.CollectAsync(new Dictionary<string, InventoryRequirements> { ["one"] = InventoryRequirements.All }, candidateHash: "abc");
        candidate.IsComplete.Should().BeFalse();
        var metadata = await _inventory.CollectAsync(new Dictionary<string, InventoryRequirements> { ["one"] = InventoryRequirements.Metadata | InventoryRequirements.GlobalOwnership });
        metadata.IsComplete.Should().BeFalse();
        metadata.Diagnostics.Should().Contain(d => d.Code == "ownership-not-inspected");
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task RecycleSplitDotClientCannotAdoptOrPurgeParentStorage(string id)
    {
        _config.TorrentClients[id] = ClientConfig;
        var recycle = ClientConfig.Maintenance.RecycleBin.Path;
        Directory.CreateDirectory(Path.Combine(recycle, "one"));
        var valid = Path.Combine(recycle, "one", "legacy");
        File.WriteAllText(valid, "retained");
        var escapedRoot = Path.GetFullPath(Path.Combine(recycle, id));
        var sentinel = Path.Combine(escapedRoot, "parent-payload");
        File.WriteAllText(sentinel, "keep");
        ClientConfig.Maintenance.RecycleBin.RetentionEnabled = true;
        ClientConfig.Maintenance.RecycleBin.RetentionDays = 1;
        FluentActions.Invoking(() => _deletion.InspectRecycleEntries(id)).Should().Throw<IOException>();
        var plan = await _maintenance.PreviewAsync(new() { ClientInstanceIds = [id, "one"], Operations = [MaintenanceOperation.RecycleRetention] });
        plan.Diagnostics.Should().Contain(d => d.ClientInstanceId == id && d.Code == "recycle-recovery-required");
        plan.Actions.Should().ContainSingle().Which.Path.Should().Be(valid);
        var key = RecycleLedger.Key(id, sentinel);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        ledger.Write(new(key, id, "source", sentinel, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = escapedRoot });
        var info = new FileInfo(sentinel);
        var reviewed = new RecycleFileSnapshot(sentinel, info.Length, info.LastWriteTimeUtc.Ticks) { ReviewedIdentity = RecycleFileIdentity.Read(sentinel) };
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync(id, key, [reviewed])).Should().ThrowAsync<IOException>();
        File.ReadAllText(sentinel).Should().Be("keep");
        ledger.Read().Single(e => e.Key == key).State.Should().Be("committed");
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task RecycleSplitDotCategoryCannotMoveOutsideClientStorage(string category)
    {
        var torrent = AddTorrent();
        torrent.Category = category;
        ClientConfig.ManagedCategories = [category];
        ClientConfig.Maintenance.RecycleBin.SplitByCategory = true;
        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
        result.Success.Should().BeFalse();
        result.ContentPreserved.Should().BeTrue();
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
        new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Read().Should().BeEmpty();
    }

    [Fact]
    public async Task SplitRecycleRetentionRecognizesUncategorizedPayloadsAndHoldsAmbiguousFolders()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin;
        cfg.SplitByCategory = true;
        cfg.RetentionEnabled = true;
        cfg.RetentionDays = 1;
        var root = Path.Combine(cfg.Path, "one");
        Directory.CreateDirectory(root);
        var directFile = Path.Combine(root, "20261224120000123-movie.mkv");
        File.WriteAllText(directFile, "data");
        var directDirectory = Path.Combine(root, "20261224120000123-1-payload");
        Directory.CreateDirectory(directDirectory);
        var nestedFile = Path.Combine(directDirectory, "movie.mkv");
        File.WriteAllText(nestedFile, "data");
        var category = Path.Combine(root, "movies");
        Directory.CreateDirectory(category);
        var categorized = Path.Combine(category, "20261224120000123-other.mkv");
        File.WriteAllText(categorized, "data");
        var ambiguousCategory = Path.Combine(root, "20261224120000123-category");
        Directory.CreateDirectory(ambiguousCategory);
        var ambiguousChild = Path.Combine(ambiguousCategory, "20261225120000123-maybe.mkv");
        File.WriteAllText(ambiguousChild, "keep");
        var configuredCategory = Path.Combine(root, "20261224120000123-configured");
        Directory.CreateDirectory(configuredCategory);
        var configuredChild = Path.Combine(configuredCategory, "unattributed");
        File.WriteAllText(configuredChild, "keep");
        ClientConfig.ManagedCategories.Add(Path.GetFileName(configuredCategory));
        var journaledCategory = Path.Combine(root, "20261224120000123-journaled");
        Directory.CreateDirectory(journaledCategory);
        var journaledChild = Path.Combine(journaledCategory, "recorded");
        File.WriteAllText(journaledChild, "keep");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        ledger.Write(new(RecycleLedger.Key("one", journaledChild), "one", "source", journaledChild, DateTimeOffset.UtcNow, "committed") { StorageRoot = root });
        var unknown = Path.Combine(root, "unattributed");
        File.WriteAllText(unknown, "keep");
        var entries = _deletion.InspectRecycleEntries("one");
        entries.Where(e => e.State == "legacy").Select(e => e.Destination).Should().BeEquivalentTo([directFile, directDirectory, categorized]);
        entries.Where(e => e.State == "ambiguous").Select(e => e.Destination).Should().BeEquivalentTo([ambiguousCategory, configuredCategory, journaledCategory, unknown]);
        var plan = await Preview(MaintenanceOperation.RecycleRetention);
        plan.Actions.Should().OnlyContain(a => a.Kind == MaintenanceActionKind.RegisterRecycleEntry);
        plan.Actions.Select(a => a.Path).Should().BeEquivalentTo([directFile, directDirectory, categorized]);
        plan.Diagnostics.Should().Contain(d => d.Code == "recycle-recovery-required");
        (await Apply(plan)).Applied.Should().Be(3);
        _deletion.InspectRecycleEntries("one").Where(e => e.State == "committed").Should().HaveCount(4);
        File.ReadAllText(ambiguousChild).Should().Be("keep");
        File.ReadAllText(configuredChild).Should().Be("keep");
        File.ReadAllText(unknown).Should().Be("keep");
        File.ReadAllText(journaledChild).Should().Be("keep");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreProvenanceDirectRecycleLedgerRemainsPurgeableWithSplitByCategory(bool directory)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin;
        cfg.SplitByCategory = true;
        cfg.RetentionEnabled = true;
        cfg.RetentionDays = 1;
        var root = Path.Combine(cfg.Path, "one");
        Directory.CreateDirectory(root);
        var destination = Path.Combine(root, "20261224120000123-payload");
        if (directory) Directory.CreateDirectory(destination);
        var file = directory ? Path.Combine(destination, "movie.mkv") : destination;
        File.WriteAllText(file, "data");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var key = RecycleLedger.Key("one", destination);
        ledger.Write(new(key, "one", "source", destination, DateTimeOffset.UtcNow.AddDays(-40), "committed"));
        _deletion.InspectRecycleEntries("one").Should().ContainSingle().Which.State.Should().Be("committed");
        var plan = await Preview(MaintenanceOperation.RecycleRetention);
        plan.Actions.Should().ContainSingle().Which.Path.Should().Be(destination);
        (await Apply(plan)).Applied.Should().Be(1);
        File.Exists(file).Should().BeFalse();
        ledger.Read().Single(e => e.Key == key).State.Should().Be("purged");
    }

    [Fact]
    public async Task RecycleRecordedRootItselfCannotBePurged()
    {
        var root = Path.Combine(ClientConfig.Maintenance.RecycleBin.Path, "one");
        Directory.CreateDirectory(root);
        var sentinel = Path.Combine(root, "unattributed");
        File.WriteAllText(sentinel, "keep");
        ClientConfig.Maintenance.RecycleBin.RetentionEnabled = true;
        ClientConfig.Maintenance.RecycleBin.RetentionDays = 1;
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var key = RecycleLedger.Key("one", root);
        ledger.Write(new(key, "one", "source", root, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = root });
        _deletion.InspectRecycleEntries("one").Single(e => e.Key == key).State.Should().Be("storage-changed");
        var reviewed = new RecycleFileSnapshot(sentinel, new FileInfo(sentinel).Length, File.GetLastWriteTimeUtc(sentinel).Ticks)
        { ReviewedIdentity = RecycleFileIdentity.Read(sentinel) };
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", key, [reviewed])).Should().ThrowAsync<IOException>();
        File.ReadAllText(sentinel).Should().Be("keep");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecycleOverlappingClientRootsHoldLegacyButPreserveExactRecordedOwnership(bool ancestor)
    {
        var recycle = ClientConfig.Maintenance.RecycleBin.Path;
        _config.TorrentClients["a/b"] = ClientConfig;
        _config.TorrentClients["other"] = ancestor
            ? new() { Maintenance = new() { RecycleBin = new() { Path = Path.Combine(recycle, "a_b", "nested"), SplitByClient = false } } }
            : ClientConfig;
        if (!ancestor)
        {
            _config.TorrentClients["a_b"] = ClientConfig;
            _config.TorrentClients.Remove("other");
        }
        var root = Path.Combine(recycle, "a_b");
        Directory.CreateDirectory(root);
        var sentinel = Path.Combine(root, "unattributed");
        File.WriteAllText(sentinel, "keep");
        ClientConfig.Maintenance.RecycleBin.RetentionEnabled = true;
        ClientConfig.Maintenance.RecycleBin.RetentionDays = 1;
        var exact = Path.Combine(root, "recorded");
        File.WriteAllText(exact, "data");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var key = RecycleLedger.Key("a/b", exact);
        ledger.Write(new(key, "a/b", "source", exact, DateTimeOffset.UtcNow.AddDays(-40), "committed") { StorageRoot = root });
        var entries = _deletion.InspectRecycleEntries("a/b");
        entries.Single(e => e.Destination == sentinel).State.Should().Be("ambiguous");
        entries.Single(e => e.Destination == exact).State.Should().Be("committed");
        FluentActions.Invoking(() => _deletion.RegisterLegacyRecycleEntry("a/b", sentinel)).Should().Throw<InvalidOperationException>();
        var plan = await _maintenance.PreviewAsync(new() { ClientInstanceIds = ["a/b"], Operations = [MaintenanceOperation.RecycleRetention] });
        plan.Diagnostics.Should().Contain(d => d.Code == "recycle-recovery-required");
        plan.Actions.Should().ContainSingle().Which.Path.Should().Be(exact);
        var reviewed = new RecycleFileSnapshot(exact, new FileInfo(exact).Length, File.GetLastWriteTimeUtc(exact).Ticks)
        { ReviewedIdentity = RecycleFileIdentity.Read(exact) };
        (await _deletion.PurgeRecycleEntryAsync("a/b", key, [reviewed])).Should().Be(4);
        File.Exists(exact).Should().BeFalse();
        File.ReadAllText(sentinel).Should().Be("keep");
    }

    [Fact]
    public async Task RecycledOldMediaGetsFullRetention_AndPreviewDoesNotRegisterLegacyFiles()
    {
        var directory = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(directory);
        var old = Path.Combine(directory, "old-file"); File.WriteAllText(old, "keep"); File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddYears(-5));
        var rows = _db.MaintenanceState.Count();
        var plan = await Preview(MaintenanceOperation.RecycleRetention);
        _db.MaintenanceState.Count().Should().Be(rows);
        plan.Actions.Single().Kind.Should().Be(MaintenanceActionKind.RegisterRecycleEntry);
        (await Apply(plan)).Applied.Should().Be(1);
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().BeEmpty();
        File.ReadAllText(old).Should().Be("keep");
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task RetentionPrerequisitesDisableStatusAndPreview(bool recycle, bool retention, bool operation)
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var source = Path.Combine(_root, "old.mkv");
        File.WriteAllText(source, "data");
        (await _deletion.QuarantineFileAsync("one", source)).Success.Should().BeTrue();
        var entry = _deletion.InspectRecycleEntries("one").Single();
        MaintenancePersistence.Write(_db, entry.Key, entry with { RecycledAt = DateTimeOffset.UtcNow.AddDays(-31) });
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        ClientConfig.Maintenance.RecycleBin.RetentionEnabled = retention;
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.RecycleRetention)] = new() { Enabled = operation };

        _maintenance.GetStatus().Operations.Should().ContainSingle(status =>
            status.ClientInstanceId == "one" && status.Operation == MaintenanceOperation.RecycleRetention)
            .Which.Enabled.Should().BeFalse();
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().BeEmpty();
        File.Exists(entry.Destination).Should().BeTrue();
    }

    [SkippableTheory]
    [InlineData("explicit")]
    [InlineData("mapping-order")]
    [InlineData("nested")]
    [InlineData("legacy")]
    [InlineData("nested-legacy")]
    public async Task CommittedRecycleFromPreviousRootRemainsReservedAfterReopen(string change)
    {
        Skip.IfNot(RecycleFileIdentity.IsSupported, "Requires native recycle file identity.");
        var maintenance = ClientConfig.Maintenance;
        var cfg = maintenance.RecycleBin;
        cfg.SplitByCategory = false;
        maintenance.Orphans.Enabled = true;
        maintenance.Orphans.MinimumAgeMinutes = 0;
        var replacementRoot = Path.Combine(_root, "new-recycle");
        var nested = change.StartsWith("nested", StringComparison.Ordinal);
        if (change == "mapping-order")
        {
            cfg.Path = "";
            Directory.CreateDirectory(replacementRoot);
            maintenance.PathMappings.Add(new() { ClientPath = "/secondary", LocalPath = replacementRoot });
        }
        else cfg.Path = nested ? Path.Combine(replacementRoot, "old-recycle") : Path.Combine(_root, "old-recycle");

        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var oldSource = Path.Combine(_root, "old-source.mkv");
        File.WriteAllText(oldSource, "preserve");
        (await _deletion.QuarantineFileAsync("one", oldSource)).Success.Should().BeTrue();
        var old = ledger.Read().Single();
        ledger.Write(old with { RecycledAt = DateTimeOffset.UtcNow.AddYears(-1), StorageRoot = change.EndsWith("legacy", StringComparison.Ordinal) ? null : old.StorageRoot });

        if (change == "mapping-order") maintenance.PathMappings.Reverse();
        else cfg.Path = replacementRoot;
        if (nested)
        {
            // Disabling client splitting also makes the old root visible as a discoverable legacy folder.
            cfg.SplitByClient = false;
        }
        var freshSource = Path.Combine(_root, "new-source.mkv");
        File.WriteAllText(freshSource, "retire");
        (await _deletion.QuarantineFileAsync("one", freshSource)).Success.Should().BeTrue();
        var fresh = ledger.Read().Single(e => e.Source == freshSource);
        ledger.Write(fresh with { RecycledAt = DateTimeOffset.UtcNow.AddYears(-1) });

        if (change == "nested")
        {
            // An independently journaled current-root directory cannot purge the prior-root child either.
            var parent = Path.Combine(replacementRoot, "old-recycle");
            ledger.Write(new(RecycleLedger.Key("one", parent), "one", oldSource, parent,
                DateTimeOffset.UtcNow.AddYears(-1), "committed")
            { StorageRoot = replacementRoot });
        }

        using var snapshot = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        snapshot.Database.OpenConnection();
        ((SqliteConnection)_db.Database.GetDbConnection()).BackupDatabase((SqliteConnection)snapshot.Database.GetDbConnection());
        using var services = new ServiceCollection().AddSingleton(snapshot).AddScoped<ISeedingService>(_ =>
            new SeedingService(NullLogger<SeedingService>.Instance, snapshot, _config, _registry.Object)).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var paths = new PathMappingService();
        var deletion = new SafeDeletionService(_registry.Object, _inventory, paths, _config, NullLogger<SafeDeletionService>.Instance, scopes);
        using var restarted = new MaintenanceCoordinator(_config, _registry.Object, _inventory, paths, Mock.Of<IHardlinkInspector>(),
            deletion, NullLogger<MaintenanceCoordinator>.Instance, scopes);

        cfg.Enabled = false;
        File.WriteAllText(oldSource, "new unrelated bytes");
        var orphan = await restarted.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.OrphanScan] });
        orphan.Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.DeleteOrphanFile)
            .Which.Path.Should().Be(oldSource);
        (await deletion.DeleteOrphanFileAsync("one", old.Destination, await _inventory.BuildAsync())).Success.Should().BeFalse();
        (await restarted.ApplyOnceAsync(orphan.PlanId)).Applied.Should().Be(1);
        File.ReadAllText(old.Destination).Should().Be("preserve");

        cfg.Enabled = true;
        var retention = await restarted.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        retention.Diagnostics.Should().Contain(d => d.Code == "recycle-recovery-required");
        retention.Actions.Should().ContainSingle().Which.Path.Should().Be(fresh.Destination);
        await FluentActions.Awaiting(() => deletion.PurgeRecycleEntryAsync("one", old.Key, []))
            .Should().ThrowAsync<IOException>();
        (await restarted.ApplyOnceAsync(retention.PlanId)).Applied.Should().Be(1);
        File.Exists(fresh.Destination).Should().BeFalse();
        File.ReadAllText(old.Destination).Should().Be("preserve");
        new RecycleLedger(scopes).Read().Should().ContainSingle(e => e.Key == old.Key && e.State == "committed");
    }

    [Fact]
    public async Task RetentionUsesCommittedEntryTime_AndRejectsChangedFiles()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var source = Path.Combine(_root, "old.mkv"); File.WriteAllText(source, "data");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddYears(-5));
        (await _deletion.QuarantineFileAsync("one", source)).Success.Should().BeTrue();
        var entry = _deletion.InspectRecycleEntries("one").Single();
        File.GetLastWriteTimeUtc(entry.Destination).Should().BeBefore(DateTime.UtcNow.AddYears(-4));
        (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().BeEmpty();
        MaintenancePersistence.Write(_db, entry.Key, entry with { RecycledAt = DateTimeOffset.UtcNow.AddDays(-31) });
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.RecycleRetention)] = new()
        {
            Scope = "explicit",
            IncludedCategories = ["unrelated"],
            ExcludedTags = ["keep"]
        };
        var plan = await Preview(MaintenanceOperation.RecycleRetention);
        plan.Actions.Single().Kind.Should().Be(MaintenanceActionKind.DeleteExpiredRecycleItem);
        File.AppendAllText(entry.Destination, "new data");
        (await Apply(plan)).Should().Match<MaintenanceRunSummary>(run => run.Failed + run.Skipped == 1);
        File.Exists(entry.Destination).Should().BeTrue();
        var fresh = await Preview(MaintenanceOperation.RecycleRetention);
        (await Apply(fresh)).BytesReclaimed.Should().Be(12);
        File.Exists(entry.Destination).Should().BeFalse();
    }

    [SkippableFact]
    public async Task QuarantineRequiresTheReviewedFileIdentityAtTheMove()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        Skip.IfNot(RecycleFileIdentity.IsSupported, "Requires native orphan file identity.");
        var file = Path.Combine(_root, "orphan.mkv");
        var independent = Path.Combine(_root, "different.mkv");
        File.WriteAllText(file, "first");
        File.WriteAllText(independent, "other");

        var mismatchedIdentity = RecycleFileIdentity.ReadOrphan(independent, directory: false);
        var rejected = await _deletion.QuarantineFileAsync("one", file, reviewedIdentity: mismatchedIdentity);
        rejected.Deferred.Should().BeTrue();
        File.ReadAllText(file).Should().Be("first");
        File.ReadAllText(independent).Should().Be("other");
        _deletion.InspectRecycleEntries("one").Should().BeEmpty();

        var reviewedIdentity = RecycleFileIdentity.ReadOrphan(file, directory: false);
        var result = await _deletion.QuarantineFileAsync("one", file, reviewedIdentity: reviewedIdentity);
        result.Success.Should().BeTrue();
        File.Exists(file).Should().BeFalse();
        File.ReadAllText(_deletion.InspectRecycleEntries("one").Should().ContainSingle().Subject.Destination)
            .Should().Be("first");
        File.ReadAllText(independent).Should().Be("other");
    }

    [SkippableFact]
    public async Task RetentionApply_PreservesAReplacementWithTheSameSizeAndTimestamp()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(),
            "Requires native recycle file identity.");
        var source = Path.Combine(_root, "expired.mkv");
        File.WriteAllText(source, "old");
        (await _deletion.QuarantineFileAsync("one", source)).Success.Should().BeTrue();
        var entry = _deletion.InspectRecycleEntries("one").Should().ContainSingle().Subject;
        MaintenancePersistence.Write(_db, entry.Key, entry with { RecycledAt = DateTimeOffset.UtcNow.AddDays(-31) });
        var plan = await Preview(MaintenanceOperation.RecycleRetention);
        plan.Actions.Should().ContainSingle().Which.Kind.Should().Be(MaintenanceActionKind.DeleteExpiredRecycleItem);

        var replacement = Path.Combine(_root, "replacement");
        File.WriteAllText(replacement, "new");
        var lastWrite = File.GetLastWriteTimeUtc(entry.Destination);
        File.SetLastWriteTimeUtc(replacement, lastWrite);
        File.Move(replacement, entry.Destination, overwrite: true);
        File.GetLastWriteTimeUtc(entry.Destination).Should().Be(lastWrite);
        new FileInfo(entry.Destination).Length.Should().Be(3);
        var stale = await Apply(plan);
        stale.Applied.Should().Be(0);
        stale.BytesReclaimed.Should().Be(0);
        File.ReadAllText(entry.Destination).Should().Be("new");
        _deletion.InspectRecycleEntries("one").Should().ContainSingle().Which.State.Should().Be("committed");

        (await Apply(await Preview(MaintenanceOperation.RecycleRetention))).BytesReclaimed.Should().Be(3);
        File.Exists(entry.Destination).Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task RetentionRecoversEmptyNestedDirectoryAfterInterruptedLastFileCleanup()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Path.Combine(root, "20260101010101000-directory");
        var nested = Directory.CreateDirectory(Path.Combine(directory, "nested", "deeper")).FullName;
        var file = Path.Combine(nested, "last.mkv"); File.WriteAllText(file, "last");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", directory), "one", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        var reviewed = (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Subject.ReviewedRecycleFiles;
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", entry.Key, reviewed,
            fileDeleted: _ => throw new IOException("fixture interruption after final file removal"))).Should().ThrowAsync<IOException>();
        File.Exists(file).Should().BeFalse(); Directory.Exists(nested).Should().BeTrue();
        ledger.Read().Single().State.Should().Be("committed");
        var recovery = await Preview(MaintenanceOperation.RecycleRetention);
        var action = recovery.Actions.Should().ContainSingle().Subject;
        action.Kind.Should().Be(MaintenanceActionKind.DeleteExpiredRecycleItem);
        action.Destructive.Should().BeTrue(); action.Bytes.Should().Be(0); action.ReviewedRecycleFiles.Should().BeEmpty();
        action.Arguments.Should().Contain("emptyDirectory", "true");
        var applied = await Apply(recovery);
        applied.Applied.Should().Be(1); applied.BytesReclaimed.Should().Be(0); applied.Result.Should().Be("success");
        Directory.Exists(directory).Should().BeFalse(); Directory.Exists(root).Should().BeTrue();
        ledger.Read().Single().State.Should().Be("purged");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("replacement")]
    [InlineData("nested-replacement")]
    public async Task EmptyRecycleRetentionDoesNotPurgeChangedDirectory(string change)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Path.Combine(root, "20260101010101000-directory");
        var nested = Directory.CreateDirectory(Path.Combine(directory, "nested")).FullName;
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", directory), "one", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        var original = MaintenancePersistence.ReadRaw(_db, entry.Key);
        var plan = await Preview(MaintenanceOperation.RecycleRetention);
        plan.Actions.Should().ContainSingle().Which.Destructive.Should().BeTrue();
        var late = Path.Combine(nested, "late.mkv");
        if (change == "file") File.WriteAllText(late, "late");
        else if (change == "directory") Directory.CreateDirectory(Path.Combine(nested, "late"));
        else if (change == "nested-replacement")
        {
            Directory.Move(nested, Path.Combine(_root, "moved-nested")); Directory.CreateDirectory(nested);
        }
        else
        {
            Directory.Move(directory, Path.Combine(_root, "moved")); Directory.CreateDirectory(nested);
        }
        var result = await Apply(plan);
        result.Applied.Should().Be(0); result.Failed.Should().Be(1);
        result.BytesReclaimed.Should().Be(0); Directory.Exists(directory).Should().BeTrue(); Directory.Exists(nested).Should().BeTrue();
        if (change == "file") File.ReadAllText(late).Should().Be("late");
        if (change == "directory") Directory.Exists(Path.Combine(nested, "late")).Should().BeTrue();
        MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(original);
    }

    [Fact]
    public async Task EmptyRecycleDirectoryCleanupConsumesOneRetentionBudgetSlot()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1; cfg.MaxFilesDeletedPerRun = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        foreach (var name in new[] { "20260101010101000-first", "20260101010101000-second" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            ledger.Write(new(RecycleLedger.Key("one", directory), "one", "source", directory,
                DateTimeOffset.UtcNow.AddDays(-40), "committed")
            { StorageRoot = root });
        }
        var preview = await Preview(MaintenanceOperation.RecycleRetention);
        var chosen = preview.Actions.Should().ContainSingle().Subject;
        chosen.Bytes.Should().Be(0); chosen.ReviewedRecycleFiles.Should().BeEmpty();
        var result = await Apply(preview);
        result.Applied.Should().Be(1); result.BytesReclaimed.Should().Be(0);
        Directory.Exists(chosen.Path!).Should().BeFalse();
        ledger.Read().Should().ContainSingle(entry => entry.State == "purged");
        ledger.Read().Should().ContainSingle(entry => entry.State == "committed");
        var next = await Preview(MaintenanceOperation.RecycleRetention);
        next.Actions.Should().ContainSingle().Which.Path.Should().NotBe(chosen.Path);
        (await Apply(next)).Applied.Should().Be(1);
        ledger.Read().Should().OnlyContain(entry => entry.State == "purged");
    }

    [Fact]
    public async Task EmptyRecycleDirectoryCannotBePurgedByStaleNonemptyReviewWhenBudgetIsZero()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Directory.CreateDirectory(Path.Combine(root, "20260101010101000-directory")).FullName;
        var file = Path.Combine(directory, "last.mkv"); File.WriteAllText(file, "data");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", directory), "one", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        var reviewed = (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Subject.ReviewedRecycleFiles;
        reviewed.Should().ContainSingle(); File.Delete(file); cfg.MaxFilesDeletedPerRun = 0;
        var original = MaintenancePersistence.ReadRaw(_db, entry.Key);
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", entry.Key, reviewed)).Should().ThrowAsync<IOException>();
        Directory.Exists(directory).Should().BeTrue(); MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(original);
    }

    [Theory]
    [InlineData("file", false)]
    [InlineData("file", true)]
    [InlineData("directory", false)]
    [InlineData("directory", true)]
    public async Task NonemptyRetentionPreservesContentAppearingDuringFinalDirectoryAdmission(string kind, bool atAdmission)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Directory.CreateDirectory(Path.Combine(root, "20260101010101000-directory")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(directory, "nested")).FullName;
        var originalFile = Path.Combine(nested, "last.mkv"); File.WriteAllText(originalFile, "last");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", directory), "one", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        var action = (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Subject;
        var original = MaintenancePersistence.ReadRaw(_db, entry.Key);
        var added = Path.Combine(directory, "late"); var checks = 0;
        var actual = new PathMappingService(); var mapper = new Mock<IPathMappingService>();
        mapper.Setup(p => p.ValidateLocalPath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string path, string localRoot, bool requireFile) =>
            {
                var issue = actual.ValidateLocalPath(path, localRoot, requireFile);
                if (path == (atAdmission ? nested : directory) && !File.Exists(originalFile) && ++checks == 2)
                {
                    if (kind == "file") File.WriteAllText(added, "late");
                    else Directory.CreateDirectory(added);
                }
                return issue;
            });
        var deletion = new SafeDeletionService(_registry.Object, _inventory, mapper.Object, _config,
            NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var completed = new List<long>();
        await FluentActions.Awaiting(() => deletion.PurgeRecycleEntryAsync("one", entry.Key, action.ReviewedRecycleFiles,
            fileDeleted: completed.Add)).Should().ThrowAsync<IOException>();
        completed.Should().Equal(4); File.Exists(originalFile).Should().BeFalse();
        if (kind == "file") File.ReadAllText(added).Should().Be("late");
        else Directory.Exists(added).Should().BeTrue();
        MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(original);
    }

    [Theory]
    [InlineData("new-directory")]
    [InlineData("replacement")]
    public async Task NonemptyRetentionApplyRejectsUnreviewedDirectoryBeforeFileMutation(string change)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Directory.CreateDirectory(Path.Combine(root, "20260101010101000-directory")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(directory, "nested")).FullName;
        var file = Path.Combine(directory, "last.mkv"); File.WriteAllText(file, "last");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", directory), "one", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        var plan = await Preview(MaintenanceOperation.RecycleRetention);
        var original = MaintenancePersistence.ReadRaw(_db, entry.Key);
        if (change == "replacement")
        {
            Directory.Move(nested, Path.Combine(_root, "moved-nested")); Directory.CreateDirectory(nested);
        }
        else Directory.CreateDirectory(Path.Combine(nested, "late"));
        var result = await Apply(plan);
        result.Applied.Should().Be(0); result.Failed.Should().Be(1); result.BytesReclaimed.Should().Be(0);
        File.ReadAllText(file).Should().Be("last"); Directory.Exists(nested).Should().BeTrue();
        MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(original);
    }

    [Fact]
    public async Task NonemptyRetentionCannotRetireReplacedSingleFileAfterDeletion()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var file = Path.Combine(root, "20260101010101000-file"); File.WriteAllText(file, "last");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", file), "one", "source", file,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        var action = (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Subject;
        var original = MaintenancePersistence.ReadRaw(_db, entry.Key);
        var completed = new List<long>();
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", entry.Key, action.ReviewedRecycleFiles,
            fileDeleted: bytes => { completed.Add(bytes); File.WriteAllText(file, "late"); }))
            .Should().ThrowAsync<IOException>();
        completed.Should().Equal(4); File.ReadAllText(file).Should().Be("late");
        MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(original);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("empty-directory")]
    [InlineData("nonempty-directory")]
    public async Task RetentionRejectsReplacementDuringFinalApplicationStorageScan(string kind)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Directory.CreateDirectory(Path.Combine(root, "20260101010101000-directory")).FullName;
        var file = Path.Combine(directory, "last.mkv");
        if (kind != "empty-directory") File.WriteAllText(file, "last");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", directory), "one", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        var action = (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Subject;
        var original = MaintenancePersistence.ReadRaw(_db, entry.Key);
        var moved = Path.Combine(_root, "moved-reviewed"); var replaced = false;
        var completed = new List<long>();
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryCoreAsync("one", entry.Key,
            action.ReviewedRecycleFiles, CancellationToken.None, completed.Add, action.ReviewedRecycleDirectories,
            (path, isDirectory) =>
            {
                if (kind == "file" && path == file && !isDirectory)
                {
                    var modified = File.GetLastWriteTimeUtc(file);
                    File.Move(file, moved); File.WriteAllText(file, "keep"); File.SetLastWriteTimeUtc(file, modified);
                    File.GetLastWriteTimeUtc(file).Should().Be(modified); replaced = true;
                }
                else if (kind != "file" && path == directory && isDirectory)
                {
                    Directory.Move(directory, moved); Directory.CreateDirectory(directory); replaced = true;
                }
            })).Should().ThrowAsync<IOException>();
        replaced.Should().BeTrue(); Directory.Exists(directory).Should().BeTrue();
        if (kind == "file")
        {
            completed.Should().BeEmpty(); File.ReadAllText(file).Should().Be("keep"); File.ReadAllText(moved).Should().Be("last");
        }
        else
        {
            Directory.Exists(moved).Should().BeTrue(); Directory.EnumerateFileSystemEntries(directory).Should().BeEmpty();
            if (kind == "empty-directory") completed.Should().BeEmpty(); else completed.Should().Equal(4);
        }
        MaintenancePersistence.ReadRaw(_db, entry.Key).Should().Be(original);
    }

    [Fact]
    public async Task EmptyRecyclePurgeWithoutReviewedDirectoryEvidenceCannotReportSuccess()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Directory.CreateDirectory(Path.Combine(root, "20260101010101000-directory")).FullName;
        var file = Path.Combine(directory, "keep.mkv"); File.WriteAllText(file, "keep");
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", directory), "one", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", entry.Key, [])).Should().ThrowAsync<IOException>();
        File.ReadAllText(file).Should().Be("keep"); ledger.Read().Single().State.Should().Be("committed");
        File.Delete(file);
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", entry.Key, [])).Should().ThrowAsync<IOException>();
        Directory.Exists(directory).Should().BeTrue(); ledger.Read().Single().State.Should().Be("committed");
    }

    [Fact]
    public async Task EmptyRecyclePurgeRechecksForFileAppearingAtDirectoryAdmission()
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Directory.CreateDirectory(Path.Combine(root, "20260101010101000-directory")).FullName;
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", directory), "one", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        var action = (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Subject;
        var reviewed = action.ReviewedRecycleDirectories;
        reviewed.Should().NotBeNull();
        var late = Path.Combine(directory, "late.mkv");
        var actual = new PathMappingService(); var mapper = new Mock<IPathMappingService>(); var checks = 0;
        mapper.Setup(p => p.ValidateLocalPath(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string path, string localRoot, bool requireFile) =>
            {
                var issue = actual.ValidateLocalPath(path, localRoot, requireFile);
                if (path == directory && ++checks == 3) File.WriteAllText(late, "late");
                return issue;
            });
        var deletion = new SafeDeletionService(_registry.Object, _inventory, mapper.Object, _config,
            NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        await FluentActions.Awaiting(() => deletion.PurgeRecycleEntryAsync("one", entry.Key, [], reviewedDirectories: reviewed))
            .Should().ThrowAsync<IOException>();
        checks.Should().BeGreaterThanOrEqualTo(3); File.ReadAllText(late).Should().Be("late");
        ledger.Read().Single().State.Should().Be("committed");
    }

    [SkippableFact]
    public async Task EmptyRecycleDirectoryWithUnverifiedLinkIsNotAZeroFileAction()
    {
        Skip.If(OperatingSystem.IsWindows(), "Requires an unprivileged symbolic link in a disposable fixture.");
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one");
        var directory = Directory.CreateDirectory(Path.Combine(root, "20260101010101000-directory")).FullName;
        var link = Path.Combine(directory, "unknown"); File.CreateSymbolicLink(link, Path.Combine(_root, "absent"));
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        ledger.Write(new(RecycleLedger.Key("one", directory), "one", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root });
        var preview = await Preview(MaintenanceOperation.RecycleRetention);
        preview.Actions.Should().BeEmpty(); preview.Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
        File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint).Should().BeTrue();
        ledger.Read().Single().State.Should().Be("committed");
    }

    [Theory]
    [InlineData("budget")]
    [InlineData("action-budget")]
    [InlineData("young")]
    [InlineData("missing")]
    [InlineData("protected")]
    public async Task EmptyRecycleRetentionRequiresFullEligibleInspection(string scenario)
    {
        var cfg = ClientConfig.Maintenance.RecycleBin; cfg.RetentionEnabled = true; cfg.RetentionDays = 1;
        var root = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(root);
        var directory = Path.Combine(root, "20260101010101000-directory");
        if (scenario != "missing") Directory.CreateDirectory(directory);
        if (scenario == "budget") cfg.MaxFilesDeletedPerRun = 0;
        if (scenario == "action-budget") ClientConfig.Maintenance.Operations["RecycleRetention"] = new() { Enabled = true, MaxActionsPerRun = 0 };
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        var entry = new RecycleEntry(RecycleLedger.Key("one", directory), "one", "source", directory,
            scenario == "young" ? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow.AddDays(-40), "committed")
        { StorageRoot = root };
        ledger.Write(entry);
        if (scenario == "protected") ledger.Write(new(RecycleLedger.Key("other", directory), "other", "source", directory,
            DateTimeOffset.UtcNow.AddDays(-40), "preparing")
        { StorageRoot = root });
        var preview = await Preview(MaintenanceOperation.RecycleRetention);
        preview.Actions.Should().BeEmpty();
        if (scenario is "missing" or "protected") preview.Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
        Directory.Exists(directory).Should().Be(scenario != "missing");
        ledger.Read().Single(row => row.Key == entry.Key).State.Should().Be("committed");
    }

    [SkippableFact]
    public async Task RetentionApply_PurgesBothReviewedHardlinkNamesWithinTheFileBudget()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(),
            "Requires native recycle file identity.");
        var path = Path.Combine(_root, ".recycle", "one", "folder");
        Directory.CreateDirectory(path);
        var first = Path.Combine(path, "first");
        var second = Path.Combine(path, "second");
        File.WriteAllText(first, "one");
        await CreateFixtureHardlinkAsync(first, second);
        var key = RecycleLedger.Key("one", path);
        MaintenancePersistence.Write(_db, key, new RecycleEntry(key, "one", "original", path, DateTimeOffset.UtcNow.AddDays(-40), "committed"));
        ClientConfig.Maintenance.RecycleBin.MaxFilesDeletedPerRun = 2;

        var plan = await Preview(MaintenanceOperation.RecycleRetention);
        plan.Actions.Should().ContainSingle().Which.ReviewedRecycleFiles.Should().HaveCount(2);
        var result = await Apply(plan);
        result.Result.Should().Be("success");
        result.Applied.Should().Be(1);
        File.Exists(first).Should().BeFalse();
        File.Exists(second).Should().BeFalse();
        Directory.Exists(path).Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [SkippableFact]
    public async Task RetentionPurge_AccountsForCompletedFileBeforeLaterValidationFailure()
    {
        Skip.IfNot(RecycleFileIdentity.IsSupported, "Requires native recycle file identity.");
        var path = Path.Combine(_root, ".recycle", "one", "folder");
        Directory.CreateDirectory(path);
        var first = Path.Combine(path, "first");
        var second = Path.Combine(path, "second");
        File.WriteAllText(first, "one");
        File.WriteAllText(second, "two");
        var key = RecycleLedger.Key("one", path);
        MaintenancePersistence.Write(_db, key, new RecycleEntry(key, "one", "original", path, DateTimeOffset.UtcNow.AddDays(-40), "committed"));
        ClientConfig.Maintenance.RecycleBin.MaxFilesDeletedPerRun = 2;
        var reviewed = (await Preview(MaintenanceOperation.RecycleRetention)).Actions.Should().ContainSingle().Subject
            .ReviewedRecycleFiles.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
        reviewed[1] = reviewed[1] with { Bytes = 2 };
        var completed = new List<long>();
        await FluentActions.Awaiting(() => _deletion.PurgeRecycleEntryAsync("one", key, reviewed, fileDeleted: completed.Add))
            .Should().ThrowAsync<IOException>();
        completed.Should().Equal(3);
        File.Exists(first).Should().BeFalse();
        File.ReadAllText(second).Should().Be("two");
        _deletion.InspectRecycleEntries("one").Should().ContainSingle().Which.State.Should().Be("committed");
    }

    [Theory]
    [InlineData("preparing")]
    [InlineData("needs-recovery")]
    public async Task IncompleteRecyclingNeverExpires_AfterRestart(string state)
    {
        var directory = Path.Combine(_root, ".recycle", "one"); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "pending"); File.WriteAllText(path, "keep");
        var key = RecycleLedger.Key("one", path);
        MaintenancePersistence.Write(_db, key, new RecycleEntry(key, "one", "original", path, DateTimeOffset.UtcNow.AddYears(-1), state));
        using var restarted = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(), Mock.Of<IHardlinkInspector>(),
            _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var plan = await restarted.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        plan.Actions.Should().BeEmpty(); plan.OperationResults.Single().State.Should().Be("partial");
        (await restarted.ApplyAsync(plan.PlanId)).Result.Should().Be("partial"); File.Exists(path).Should().BeTrue();

        var current = AddTorrent();
        AddTorrent("new-owner");
        var restartedDeletion = new SafeDeletionService(_registry.Object, _inventory, new PathMappingService(), _config,
            NullLogger<SafeDeletionService>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var removal = await restartedDeletion.RemoveMaintenanceTorrentAsync("one", current.Hash, true, await _inventory.BuildAsync());
        removal.Success.Should().BeTrue();
        removal.ContentPreserved.Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        File.ReadAllText(Path.Combine(_root, "movie.mkv")).Should().Be("data");
        File.ReadAllText(path).Should().Be("keep");
        new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>()).Read()
            .Should().ContainSingle(entry => entry.Key == key && entry.State == state);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopenedRecycleJournalPreservesHardlinksAfterRemovalFailureAndLossOfTrackerClearance(bool replyLost)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Requires a Linux hardlink fixture.");
        var torrent = AddTorrent();
        torrent.IsPrivate = true;
        ClientConfig.Trackers = [new()
        {
            Uri = "https://owned-fixture.invalid",
            Protection = new() { Enabled = true, CompletionMode = "ratio", MinimumRatio = 1, AllowClientRatioClearance = true }
        }];
        ClientConfig.Maintenance.RecycleBin.RetentionEnabled = true;
        List<TorrentTracker> healthy = [new() { Url = "https://owned-fixture.invalid/announce", Status = 2 }];
        List<TorrentTracker> observed = healthy;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => observed);
        var original = Path.Combine(_root, "movie.mkv");
        var alias = Path.Combine(_root, "library-link.mkv");
        using var ln = Process.Start(new ProcessStartInfo("ln") { ArgumentList = { original, alias }, UseShellExecute = false })!;
        await ln.WaitForExitAsync();
        Assert.Equal(0, ln.ExitCode);
        var hardlinks = new HardlinkInspector();
        Assert.Equal(2, await hardlinks.GetLinkCountAsync(alias));

        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "restart.db")};Pooling=False").Options;
        using (var db = new TorrentarrDbContext(options)) db.Database.EnsureCreated();
        var paths = new PathMappingService();
        ServiceProvider OpenServices() => new ServiceCollection()
            .AddScoped(_ => new TorrentarrDbContext(options))
            .AddScoped<ISeedingService>(sp => new SeedingService(NullLogger<SeedingService>.Instance,
                sp.GetRequiredService<TorrentarrDbContext>(), _config, _registry.Object, clock: _hnrClock))
            .BuildServiceProvider();
        SafeDeletionService OpenDeletion(IServiceScopeFactory scopes) =>
            new(_registry.Object, _inventory, paths, _config, NullLogger<SafeDeletionService>.Instance, scopes);

        bool originalExistedAtAdmission = true;
        string? recordedAtAdmission = null;
        _client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                originalExistedAtAdmission = File.Exists(original);
                using var inspect = OpenServices();
                recordedAtAdmission = new RecycleLedger(inspect.GetRequiredService<IServiceScopeFactory>()).Read().Single().State;
                File.WriteAllText(original, "replacement");
                if (replyLost) throw new HttpRequestException("Fixture lost the record-only removal reply.");
                return false;
            });

        string entryKey;
        using (var services = OpenServices())
        {
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            using var seed = scopes.CreateScope();
            var seeding = (SeedingService)seed.ServiceProvider.GetRequiredService<ISeedingService>();
            for (var scan = 0; scan <= 120; scan++)
            {
                seeding.GetProtectionDecisions(torrent, healthy, observe: true);
                _hnrClock.Now = _hnrClock.Now.AddSeconds(30);
            }
            Assert.True(seeding.HnrAllowsDelete(torrent, healthy));
            var deletion = OpenDeletion(scopes);
            var failure = await deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());
            Assert.False(failure.Success);
            Assert.False(originalExistedAtAdmission);
            Assert.Equal("preparing", recordedAtAdmission);
            Assert.Contains(replyLost ? "Remote removal outcome is uncertain" : "Torrent client rejected removal", failure.Error);
            Assert.Contains("refusing to overwrite", failure.Error);
            var ledger = new RecycleLedger(scopes);
            var entry = Assert.Single(ledger.Read());
            entryKey = entry.Key;
            ledger.Write(entry with { RecycledAt = DateTimeOffset.UtcNow.AddYears(-1) });
        }

        observed = [new() { Url = healthy[0].Url, Status = 4, Msg = "Fixture tracker offline" }];
        using var restarted = OpenServices();
        var reopenedScopes = restarted.GetRequiredService<IServiceScopeFactory>();
        var reopenedDeletion = OpenDeletion(reopenedScopes);
        var retained = Assert.Single(new RecycleLedger(reopenedScopes).Read());
        Assert.Equal(entryKey, retained.Key);
        Assert.Equal("needs-recovery", retained.State);
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, paths, hardlinks,
            reopenedDeletion, NullLogger<MaintenanceCoordinator>.Instance, reopenedScopes);
        var retention = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.RecycleRetention] });
        Assert.Empty(retention.Actions);
        Assert.Equal("partial", Assert.Single(retention.OperationResults).State);
        Assert.Equal("partial", (await maintenance.ApplyAsync(retention.PlanId)).Result);

        var blocked = await reopenedDeletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());
        Assert.False(blocked.Success);
        Assert.True(blocked.ContentPreserved);
        Assert.Contains(blocked.RemovalDecision!.Blockers, blocker => blocker.Code.StartsWith("hnr.", StringComparison.Ordinal));
        Assert.Equal("replacement", File.ReadAllText(original));
        Assert.Equal(2, await hardlinks.GetLinkCountAsync(retained.Destination));
        File.WriteAllText(alias, "still-shared");
        Assert.Equal("still-shared", File.ReadAllText(retained.Destination));
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DirectoryRetentionCountsActualFilesAcrossPartialPurges()
    {
        var path = Path.Combine(_root, ".recycle", "one", "folder"); Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "one"), "one"); File.WriteAllText(Path.Combine(path, "two"), "two");
        var key = RecycleLedger.Key("one", path);
        MaintenancePersistence.Write(_db, key, new RecycleEntry(key, "one", "original", path, DateTimeOffset.UtcNow.AddDays(-40), "committed"));
        ClientConfig.Maintenance.RecycleBin.MaxFilesDeletedPerRun = 1;
        (await Apply(await Preview(MaintenanceOperation.RecycleRetention))).BytesReclaimed.Should().Be(3);
        Directory.GetFiles(path).Should().HaveCount(1);
        (await Apply(await Preview(MaintenanceOperation.RecycleRetention))).BytesReclaimed.Should().Be(3);
        Directory.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task PreviewIsSingleUse_AndConfigurationChangesInvalidateIt()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true; ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        File.WriteAllText(Path.Combine(_root, "orphan.mkv"), "data");
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 99;
        await FluentActions.Awaiting(() => Apply(plan)).Should().ThrowAsync<InvalidOperationException>();
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        plan = await Preview(MaintenanceOperation.OrphanScan);
        (await Apply(plan)).Applied.Should().Be(1);
        await FluentActions.Awaiting(() => Apply(plan)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledOrExhaustedRecoveryKeepsErrors_WithoutUnboundedRechecks(bool enabled)
    {
        var torrent = AddTorrent(); torrent.State = "missingFiles";
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.ErrorRecovery)] = new() { Enabled = enabled };
        ClientConfig.Maintenance.MinimumTorrentAgeMinutes = 0;
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var plan = await Preview(MaintenanceOperation.ErrorRecovery);
        plan.Actions.Should().HaveCount(enabled ? 1 : 0).And.NotContain(a => a.Kind != MaintenanceActionKind.Recheck);
        (await Apply(plan)).Applied.Should().Be(enabled ? 1 : 0);
        plan = await Preview(MaintenanceOperation.ErrorRecovery);
        plan.Actions.Should().BeEmpty();
        (await Apply(plan)).Applied.Should().Be(0);
        MaintenanceRecovery.BlocksAutomaticRemoval(_db, torrent, ClientConfig.Maintenance.ErrorRecovery).Should().BeTrue();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), enabled ? Times.Once() : Times.Never());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task ExplicitRecheckDoesNotRepeatUntilObservedExit()
    {
        var torrent = AddTorrent(); torrent.Category = "recheck";
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, torrent, default);
        await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, torrent, default);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        torrent.Category = "movies"; MaintenanceRecovery.ObserveExplicitExits(_db, "one", [torrent], "recheck", DateTimeOffset.UtcNow);
        torrent.Category = "recheck"; await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, torrent, default);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task CompletedExplicitRecheck_ReleasesOtherRepairsButCannotRepeatUntilCategoryExit()
    {
        var explicitTorrent = AddTorrent("explicit"); explicitTorrent.Category = "recheck";
        var repair = AddTorrent("repair", "repair.mkv"); repair.State = "error";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, explicitTorrent, default)).Should().BeTrue();
        (await MaintenanceRecovery.RequestAsync(_db, _config, _registry.Object, _client.Object, repair, "ErrorRecovery", new(), default)).Should().BeFalse();
        explicitTorrent.State = "checkingUP";
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", _torrents, "recheck", DateTimeOffset.UtcNow);
        MaintenanceRecovery.Read(_db, explicitTorrent, "ExplicitRecheck").Stage.Should().Be("checking");
        explicitTorrent.State = "pausedUP";
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", _torrents, "recheck", DateTimeOffset.UtcNow);
        var state = MaintenanceRecovery.Read(_db, explicitTorrent, "ExplicitRecheck");
        state.Stage.Should().Be("checked"); state.CompletedAt.Should().NotBeNull();
        (await MaintenanceRecovery.RequestAsync(_db, _config, _registry.Object, _client.Object, repair, "ErrorRecovery", new(), default)).Should().BeTrue();
        state.HealthySince = DateTimeOffset.UtcNow.AddDays(-10);
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", explicitTorrent.Hash, "recovery:ExplicitRecheck"), state);
        MaintenanceRecovery.ObserveExplicitExits(_db, "one", _torrents, "recheck", DateTimeOffset.UtcNow);
        MaintenanceRecovery.Read(_db, explicitTorrent, "ExplicitRecheck").Stage.Should().Be("checked");
        (await MaintenanceRecovery.RequestExplicitAsync(_db, _config, _registry.Object, _client.Object, explicitTorrent, default)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SyntheticPeerDiscoveryEntries_DoNotBlockTrackerClearanceOrSupplyTrackerHealth(bool realTrackerHealthy)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true;
        ClientConfig.Trackers = [new() { Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 1, AdditionalSeedHours = (0) / 3600.0 }, Uri = "https://tracker.example", }];
        var trackers = new List<TorrentTracker>
        {
            new() { Url = "https://tracker.example/announce", Tier = 0, Status = realTrackerHealthy ? 2 : 0 },
            new() { Url = "** [DHT] **", Tier = -1, Status = 2 },
            new() { Url = "** [PeX] **", Tier = -1, Status = 2 },
            new() { Url = "** [LSD] **", Tier = -1, Status = 2 }
        };
        _seeding.GetProtectionDecisions(torrent, trackers).Should().ContainSingle();
        MaintenanceRecovery.HealthyTracker(trackers).Should().Be(realTrackerHealthy);
        if (realTrackerHealthy) ObserveHnrThroughGrace(torrent, trackers);
        _seeding.HnrAllowsDelete(torrent, trackers).Should().Be(realTrackerHealthy);
        trackers.Add(new() { Url = "https://unmatched.example/announce", Tier = 1, Status = 2 });
        _seeding.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
    }

    [Theory]
    [InlineData("checked")]
    [InlineData("recurring")]
    public async Task RecoveryRetry_ClearsPreviousCompletionAndRequiresANewCheck(string stage)
    {
        var torrent = AddTorrent(); torrent.State = "error";
        var cfg = ClientConfig.Maintenance.ErrorRecovery;
        cfg.Enabled = true; cfg.MaxRepairAttempts = 2;
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Stage = stage,
            Attempts = 1,
            RequestedAt = now.AddMinutes(-cfg.RetryMinutes - 5),
            FullCheckObserved = true,
            DispatchConfirmed = true,
            CheckingAt = now.AddMinutes(-4),
            CompletedAt = now.AddMinutes(-3),
            FailureSince = now.AddMinutes(-2),
            LastObserved = now.AddMinutes(-1)
        });
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await Preview(MaintenanceOperation.ErrorRecovery)).Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.Recheck);
        (await MaintenanceRecovery.RequestAsync(_db, _config, _registry.Object, _client.Object, torrent, "ErrorRecovery", cfg, default)).Should().BeTrue();
        var state = MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery");
        state.Attempts.Should().Be(2); state.Stage.Should().Be("requested");
        state.CheckingAt.Should().BeNull(); state.CompletedAt.Should().BeNull(); state.FailureSince.Should().BeNull();
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, cfg, now.AddSeconds(1));
        MaintenanceRecovery.Read(_db, torrent, "ErrorRecovery").Stage.Should().Be("requested");
        (await Preview(MaintenanceOperation.ErrorRecovery)).Actions.Should().BeEmpty();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{broken")]
    [InlineData("{\"Position\":null}")]
    public async Task UnreadableHardlinkCursorBlocksOnlyItsOwnPreviewScope(string malformed)
    {
        var first = AddTorrent(); first.IsPrivate = true;
        var sibling = AddTorrent("other", "other.mkv"); _torrents.Remove(sibling);
        sibling.ClientInstanceId = "two";
        ClientConfig.Maintenance.Hardlinks.Enabled = true;
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "private-fixture";
        ClientConfig.Maintenance.Operations["PrivateTagging"] = new() { Enabled = true };
        _config.TorrentClients["two"] = ClientConfig;
        var other = new Mock<ITorrentClient>();
        other.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("two", "fake"));
        other.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        other.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, false));
        other.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([sibling]);
        other.Setup(c => c.GetTorrentFilesAsync(sibling.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(_files[sibling.Hash]);
        _registry.Setup(r => r.GetClient("two")).Returns(other.Object);
        _registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = _client.Object, ["two"] = other.Object });
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(i => i.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
        var key = MaintenancePersistence.Key("one", "", "cursor:HardlinkAudit");
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {malformed})");
        using var coordinator = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());

        var plan = await coordinator.PreviewAsync(new() { ClientInstanceIds = ["one", "two"], Operations = [MaintenanceOperation.HardlinkAudit, MaintenanceOperation.PrivateTagging] });
        var blocked = plan.OperationResults.Single(r => r.ClientInstanceId == "one" && r.Operation == MaintenanceOperation.HardlinkAudit);
        blocked.State.Should().Be("blocked"); blocked.Reason.Should().Be("Hardlink inspection cursor could not be read.");
        plan.Diagnostics.Should().Contain(d => d.ClientInstanceId == "one" && d.Code == "operation-prerequisite" && d.Operations.Contains(MaintenanceOperation.HardlinkAudit));
        plan.Actions.Should().NotContain(a => a.ClientInstanceId == "one" && a.Operation == MaintenanceOperation.HardlinkAudit);
        plan.Actions.Should().Contain(a => a.ClientInstanceId == "one" && a.Operation == MaintenanceOperation.PrivateTagging && a.BlockedReason == null);
        plan.Actions.Should().Contain(a => a.ClientInstanceId == "two" && a.Operation == MaintenanceOperation.HardlinkAudit && a.BlockedReason == null);
        plan.InspectionCursors.Should().NotContainKey(key);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(malformed);
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("null", true, true)]
    [InlineData("{broken", true, true)]
    [InlineData("{\"Position\":null}", true, true)]
    [InlineData("null", false, true)]
    [InlineData("{broken", false, false)]
    [InlineData("null", true, false)]
    public async Task ScheduledHardlinkCursorCorruptedAfterReviewIsNotOverwrittenOrDispatched(string malformed, bool alreadyExists, bool actionExpected)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true;
        var cfg = ClientConfig.Maintenance;
        cfg.Hardlinks.Enabled = true;
        cfg.AutomaticManagement.PrivateTag = "private-fixture";
        cfg.Operations["HardlinkAudit"] = new() { Enabled = true, ExecutionMode = "automatic" };
        cfg.Operations["PrivateTagging"] = new() { Enabled = true, ExecutionMode = "automatic" };
        var key = MaintenancePersistence.Key("one", "", "cursor:HardlinkAudit");
        if (alreadyExists) MaintenancePersistence.Write(_db, key, new ScanCursor());
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(i => i.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            // The preview has read its cursor; corrupt the durable value before apply revalidates the action.
            _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {malformed}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data");
            return actionExpected ? 1 : 2;
        });
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> _, List<string> tags, CancellationToken _) => torrent.Tags = string.Join(",", tags)).ReturnsAsync(true);
        using var coordinator = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());

        var run = await coordinator.RunAsync(["one"], "scheduled", operations: [MaintenanceOperation.HardlinkAudit, MaintenanceOperation.PrivateTagging]);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(malformed, "the previously reviewed cursor cannot overwrite unreadable durable evidence");
        run.Result.Should().Be("partial"); run.Applied.Should().Be(1); run.Skipped.Should().Be(actionExpected ? 1 : 0); run.Failed.Should().Be(0);
        run.OperationResults.Single(r => r.Operation == MaintenanceOperation.HardlinkAudit).State.Should().Be("partial");
        run.OperationResults.Single(r => r.Operation == MaintenanceOperation.PrivateTagging).State.Should().Be("ready");
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(tags => tags.Contains("private-fixture")), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(tags => !tags.Contains("private-fixture")), It.IsAny<CancellationToken>()), Times.Never);
        inspector.Verify(i => i.GetLinkCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OrphanScan_SharedCursorVisitsAllRootsInGlobalPathOrder()
    {
        var first = Path.Combine(_root, "a");
        var second = Path.Combine(_root, "a-before");
        var third = Path.Combine(_root, "z");
        foreach (var root in new[] { first, second, third }) Directory.CreateDirectory(root);
        ClientConfig.Maintenance.PathMappings = [new() { ClientPath = "/z", LocalPath = third },
            new() { ClientPath = "/a", LocalPath = first }, new() { ClientPath = "/b", LocalPath = second }];
        var cfg = ClientConfig.Maintenance.Orphans;
        cfg.Enabled = true; cfg.ScanRoots = [third, first, second]; cfg.MinimumAgeMinutes = 0; cfg.MaxInspectedFilesPerRun = 1;
        var expected = new[] { Path.Combine(first, "orphan"), Path.Combine(second, "orphan"), Path.Combine(third, "orphan") }.Order(StringComparer.Ordinal).ToList();
        foreach (var path in expected) File.WriteAllText(path, "data");
        var visited = new List<string>();
        for (var pass = 0; pass < 3; pass++)
        {
            var plan = await Preview(MaintenanceOperation.OrphanScan);
            visited.Add(plan.Actions.Single().Path!);
            foreach (var cursor in plan.InspectionCursors)
                MaintenancePersistence.TryCommitInspectionCursor(_db, cursor.Key, cursor.Value.Original, cursor.Value.Position).Should().BeTrue();
        }
        visited.Should().Equal(expected);
    }

    [Fact]
    public async Task RecoveryInspection_TracksRegistrationWithoutStartingAFileRecheck()
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = RegistrationEndpointA;
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" } };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => trackers);
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        MaintenanceRecovery.ReadRegistration(_db, torrent)!.TrackerKey.Should().NotBeEmpty();
        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().BeEmpty();

        trackers = [new() { Url = "https://tracker.example/announce", Status = 3 }];
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        await Inspect(automation, default);
        MaintenanceRecovery.ReadRegistration(_db, torrent)!.TrackerKey.Should().NotBeEmpty();
        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().BeEmpty();

        trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        await Inspect(automation, default);
        MaintenanceRecovery.ReadRegistration(_db, torrent)!.TrackerKey.Should().BeEmpty();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task BudgetedInspectionChecksPendingRegistrationBeforeRoutineTorrents()
    {
        var routine = AddTorrent("routine", "routine.mkv");
        var rejected = AddTorrent("rejected", "rejected.mkv");
        routine.State = "error";
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        var fetches = new List<string>();
        _client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) =>
            {
                fetches.Add(hash);
                return hash == rejected.Hash
                    ? [new() { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" }] : [];
            });
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        fetches.Clear();
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, (long Sweep, long AddedOn)>>(automation, "_trackerFetchAttempts")
            .TryRemove("one|routine", out _);
        await Inspect(automation, default);
        fetches.Should().Equal("rejected", "routine");
    }

    private static Task Inspect(TorrentAutomationService automation, CancellationToken ct)
        => (Task)typeof(TorrentAutomationService).GetMethod("InspectProtectionAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(automation, [ct])!;

    private static T AutomationField<T>(TorrentAutomationService automation, string name)
        => (T)typeof(TorrentAutomationService).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(automation)!;

    [Fact]
    public async Task TrackerCachePrunesOnlyAfterSuccessfulInventory()
    {
        var torrent = AddTorrent();
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var cache = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, List<TorrentTracker> Trackers, bool? IsPrivate, long AddedOn)>>(automation, "_trackerInspections");
        var key = "one|" + torrent.Hash;
        cache.Should().ContainKey(key);

        var next = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection");
        next.Clear();
        _client.SetupSequence(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Inventory unavailable"))
            .ReturnsAsync([]);
        await Inspect(automation, default);
        cache.Should().ContainKey(key);
        next.Clear();
        await Inspect(automation, default);
        cache.Should().NotContainKey(key);
    }

    [Fact]
    public async Task TrackerInspectionBudgetWithProgressResumesWithoutBackoff()
    {
        var fast = AddTorrent("fast"); fast.IsPrivate = true;
        var slow = AddTorrent("slow", "slow.mkv"); slow.IsPrivate = true;
        var slowTwo = AddTorrent("slow-two", "slow-two.mkv"); slowTwo.IsPrivate = true;
        var slowThree = AddTorrent("slow-three", "slow-three.mkv"); slowThree.IsPrivate = true;
        var queued = AddTorrent("queued", "queued.mkv"); queued.IsPrivate = true;
        _client.Setup(c => c.GetTorrentTrackersAsync(
            It.Is<string>(hash => hash == slow.Hash || hash == slowTwo.Hash || hash == slowThree.Hash), It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new List<TorrentTracker>();
            });
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TorrentAutomationService>.Instance)
        { InspectionBudget = TimeSpan.FromSeconds(1) };
        await Inspect(automation, default);
        var inspection = automation.GetStatus().Inspections.Single();
        inspection.ConsecutiveFailures.Should().Be(0);
        inspection.LastSucceededAt.Should().NotBeNull();
        inspection.NextAttempt.Should().Be(inspection.LastSucceededAt);
        _client.Verify(c => c.GetTorrentTrackersAsync(queued.Hash, It.IsAny<CancellationToken>()), Times.Never);
        await Inspect(automation, default);
        _client.Verify(c => c.GetTorrentTrackersAsync(slow.Hash, It.IsAny<CancellationToken>()), Times.Exactly(2));
        _client.Verify(c => c.GetTorrentTrackersAsync(queued.Hash, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TrackerInspectionStartsHealthyTorrentWhileTwoRequestsAreBlocked()
    {
        var first = AddTorrent("slow-one", "slow-one.mkv"); first.IsPrivate = true;
        var second = AddTorrent("slow-two", "slow-two.mkv"); second.IsPrivate = true;
        var healthy = AddTorrent("healthy", "healthy.mkv"); healthy.IsPrivate = true;
        foreach (var slow in new[] { first, second })
            _client.Setup(c => c.GetTorrentTrackersAsync(slow.Hash, It.IsAny<CancellationToken>()))
                .Returns(async (string _, CancellationToken ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return new List<TorrentTracker>();
                });

        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { InspectionBudget = TimeSpan.FromSeconds(1) };

        await Inspect(automation, default);
        _client.Verify(c => c.GetTorrentTrackersAsync(healthy.Hash, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("readded")]
    [InlineData("missing")]
    [InlineData("disabled")]
    [InlineData("removed")]
    public async Task AutomationStatusExcludesObsoleteIncidentRowsWithoutDeletingEvidence(string scenario)
    {
        var torrent = AddTorrent();
        if (scenario == "missing") _torrents.Clear();
        if (scenario == "readded") torrent.AddedOn++;
        if (scenario == "disabled") ClientConfig.Disabled = true;
        if (scenario == "removed") _config.TorrentClients.Remove("one");
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        var trackerKey = MaintenancePersistence.Key("one", torrent.Hash, "tracker-issue");
        MaintenancePersistence.Write(_db, key, new RecoveryIncident { Stage = "requested", AddedOn = 1 });
        MaintenancePersistence.Write(_db, trackerKey, new TorrentAutomationIssue("one", torrent.Hash, torrent.Name, "rejection", 1));

        var status = automation.GetStatus();
        status.Recovery.Should().BeEmpty();
        status.TrackerIssues.Should().BeEmpty();
        _db.MaintenanceState.AsNoTracking().Count(s => s.Key == key || s.Key == trackerKey).Should().Be(2);
    }

    [Fact]
    public async Task AutomationStatusColdTrackerEvidenceIsNotACurrentIssueUntilVerified()
    {
        var torrent = AddTorrent();
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" } };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        await _seeding.ObserveTrackerIssueAsync(torrent, trackers, default);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        automation.GetStatus().TrackerIssues.Should().ContainSingle().Which.RequiresAttention.Should().BeFalse();
        await Inspect(automation, default);
        automation.GetStatus().TrackerIssues.Should().ContainSingle().Which.RequiresAttention.Should().BeTrue();
    }

    [Fact]
    public void AutomationStatusUsesCanonicalClientIdForColdTrackerEvidenceAfterTomlRecase()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit-é"] = new() { Host = "first-fixture" };
        config.TorrentClients["qBit-e"] = new() { Host = "second-fixture" };
        config.TorrentClients["retired"] = new() { Host = "retired-fixture" };
        var loader = new ConfigurationLoader(Path.Combine(_root, "case-tracker.toml"));
        loader.SaveConfig(config);
        using var reloader = new ConfigReloader(NullLogger<ConfigReloader>.Instance, config, loader);
        foreach (var id in config.TorrentClients.Keys)
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key(id, "same-hash", "tracker-issue"),
                new TorrentAutomationIssue(id, "same-hash", "fixture", "rejection", 1));
        var original = _db.MaintenanceState.AsNoTracking().ToDictionary(row => row.Key, row => row.Data);
        var candidate = new TorrentarrConfig();
        candidate.TorrentClients["qBit-É"] = new() { Host = "first-fixture" };
        candidate.TorrentClients["qBit-e"] = new() { Host = "second-fixture" };
        loader.SaveConfig(candidate);
        reloader.ReloadConfig().Should().BeTrue();
        config.TorrentClients.Keys.Should().BeEquivalentTo(["qBit-É", "qBit-e"]);
        using var restarted = new TorrentAutomationService(config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);

        var issues = restarted.GetStatus().TrackerIssues;
        issues.Should().HaveCount(2).And.OnlyContain(i => !i.RequiresAttention && i.Reason.Contains("Awaiting verification"));
        issues.Where(i => i.ClientInstanceId == "qBit-É").Should().ContainSingle();
        issues.Where(i => i.ClientInstanceId == "qBit-e").Should().ContainSingle();
        _db.MaintenanceState.AsNoTracking().ToDictionary(row => row.Key, row => row.Data).Should().BeEquivalentTo(original);
        _registry.Verify(r => r.GetAllClients(), Times.Never);
    }

    [Theory]
    [InlineData("tracker-issue", "null")]
    [InlineData("tracker-issue", "{")]
    [InlineData("tracker-issue", "{\"ObservedAt\":\"not-a-date\"}")]
    [InlineData("tracker-issue", "{\"ClientInstanceId\":\"other\",\"TorrentHash\":\"affected\",\"TorrentName\":\"fixture\",\"Reason\":\"rejection\",\"AddedOn\":1}")]
    [InlineData("recovery:ErrorRecovery", "null")]
    [InlineData("recovery:ErrorRecovery", "{")]
    [InlineData("recovery:ErrorRecovery", "{\"RequestedAt\":\"not-a-date\"}")]
    [InlineData("recovery:ErrorRecovery", "{\"Reason\":null,\"Stage\":\"new\"}")]
    [InlineData("recovery:ErrorRecovery", "{\"Stage\":\"requested\",\"RequestedAt\":\"9999-12-31T23:59:59Z\"}")]
    [InlineData("recovery:RepairPaused", "null")]
    [InlineData("recovery:RepairPaused", "{\"RequestedAt\":\"not-a-date\"}")]
    [InlineData("recovery:RepairPaused", "{\"Stage\":\"requested\",\"RequestedAt\":\"9999-12-31T23:59:59Z\"}")]
    public async Task AutomationStatusIsolatesMalformedLedgerEvidenceWithoutClearingPriorIssue(string kind, string malformed)
    {
        var affected = AddTorrent("affected");
        var healthy = AddTorrent("healthy", "healthy.mkv");
        foreach (var torrent in new[] { affected, healthy })
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        _config.TorrentClients["other"] = new() { Host = "other-fixture" };
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        var code = kind == "tracker-issue" ? "automation.tracker" : "automation.recovery";
        foreach (var torrent in new[] { affected, healthy })
            await reporter.ReportAsync(new(code, "automation", "Prior incident", "", "", ClientInstance: "one",
                SubjectType: "torrent", SubjectId: torrent.Hash));
        await Inspect(automation, default);
        var invalidKey = MaintenancePersistence.Key("one", affected.Hash, kind);
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({invalidKey}, {malformed}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data");
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("other", affected.Hash, "tracker-issue"),
            new TorrentAutomationIssue("other", affected.Hash, "fixture", "rejection", 1));
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("other", affected.Hash, "recovery:ErrorRecovery"),
            new RecoveryIncident { AddedOn = 1, Stage = "requested" });

        var status = automation.GetStatus();
        status.TrackerIssues.Should().ContainSingle(i => i.ClientInstanceId == "other");
        status.Recovery.Should().ContainSingle(i => i.ClientInstanceId == "other");
        if (kind == "tracker-issue") status.TrackerIssues.Should().ContainSingle(i => i.ClientInstanceId == "one" && !i.RequiresAttention && i.Reason.Contains("unreadable"));
        else status.Recovery.Should().ContainSingle(i => i.ClientInstanceId == "one" && !i.RequiresAttention && i.Reason.Contains("unreadable"))
            .Which.Operation.Should().Be(kind == "recovery:RepairPaused" ? MaintenanceOperation.RepairPaused : MaintenanceOperation.ErrorRecovery);
        await monitor.InspectAsync(default);
        var reported = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == code).ToListAsync();
        reported.Single(i => i.SubjectId == affected.Hash).ResolvedAt.Should().BeNull();
        reported.Single(i => i.SubjectId == healthy.Hash).ResolvedAt.Should().NotBeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code + "-evidence")).ResolvedAt.Should().BeNull();
        MaintenancePersistence.ReadRaw(_db, invalidKey).Should().Be(malformed);

        if (kind == "tracker-issue") MaintenancePersistence.Write(_db, invalidKey,
            new TorrentAutomationIssue("one", affected.Hash, affected.Name, "", affected.AddedOn) { Cleared = true });
        else MaintenancePersistence.Write(_db, invalidKey, new RecoveryIncident());
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code + "-evidence")).ResolvedAt.Should().NotBeNull();

    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", false)]
    [InlineData("malformed-current", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    public async Task AutomationStatusRetainsUnreadableRecoveryEvidenceFromDifferentEndpointWithoutCurrentHold(string? currentEndpoint, bool unknown)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = currentEndpoint;
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var key = MaintenancePersistence.Key("one", torrent.Hash, "endpoint:" + new string('B', 64) + "|recovery:ErrorRecovery");
        const string malformed = "null";
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {malformed})");
        automation.GetStatus().UnreadableEvidence.Should().HaveCount(unknown ? 1 : 0);
        automation.GetStatus().Recovery.Count(r => r.Stage == "evidence-unavailable").Should().Be(unknown ? 1 : 0);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(malformed);
    }

    [Theory]
    [InlineData("retired")]
    [InlineData("current")]
    [InlineData("malformed")]
    [InlineData("malformed-endpoint")]
    public async Task AutomationStatusDoesNotTrustRecoveryPayloadWithDifferentEndpointKey(string keyKind)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = new string('A', 64);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var binding = keyKind == "malformed" ? "unrecognized-binding" : "endpoint:" + (keyKind == "retired" ? new string('B', 64) : keyKind == "malformed-endpoint" ? "malformed-unknown" : torrent.EndpointBinding);
        var key = MaintenancePersistence.Key("one", torrent.Hash, binding + "|recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, key, new RecoveryIncident
        {
            Stage = "requested",
            AddedOn = torrent.AddedOn,
            TorrentName = "mismatched",
            EndpointBinding = keyKind == "current" ? new string('B', 64) : torrent.EndpointBinding
        });
        var legacy = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, legacy, new RecoveryIncident { Stage = "requested", AddedOn = torrent.AddedOn, TorrentName = "legacy" });
        var original = MaintenancePersistence.ReadRaw(_db, key);
        var status = automation.GetStatus();
        status.Recovery.Should().ContainSingle(r => r.TorrentName == "legacy" && !r.RequiresAttention);
        status.Recovery.Should().NotContain(r => r.TorrentName == "mismatched" || r.RequiresAttention);
        status.UnreadableEvidence.Should().HaveCount(keyKind is "current" or "malformed-endpoint" ? 1 : 0);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(original);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task AutomationStatusCannotVerifyLegacyRecoveryWithBlankEndpointBinding(string endpoint)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = endpoint;
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery"),
            new RecoveryIncident { Stage = "requested", AddedOn = torrent.AddedOn, EndpointBinding = endpoint });
        automation.GetStatus().Recovery.Should().ContainSingle().Which.RequiresAttention.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(1, null, false)]
    [InlineData(1, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", true)]
    [InlineData(1, "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", false)]
    [InlineData(1, "malformed-old-binding", false)]
    [InlineData(2, "malformed-old-binding", false)]
    public async Task AutomationStatusDistinguishesUnverifiedAndCurrentRecoveryIncidents(long addedOn, string? endpoint, bool isCurrent)
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_torrents);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await reporter.ReportAsync(new("automation.recovery", "automation", "Prior recovery issue", "", "",
            ClientInstance: "one", SubjectType: "torrent", SubjectId: torrent.Hash.ToUpperInvariant()));
        var key = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        MaintenancePersistence.Write(_db, key, new RecoveryIncident { Stage = "requested", AddedOn = addedOn, EndpointBinding = endpoint });
        automation.GetStatus().Recovery.Should().ContainSingle().Which.RequiresAttention.Should().BeFalse();
        // Keep the synthetic incident independent from the inspection's own incident writes.
        await MaintenancePersistence.DeleteAsync(_db, key, default);
        await Inspect(automation, default);
        MaintenancePersistence.Write(_db, key, new RecoveryIncident { Stage = "requested", AddedOn = addedOn, EndpointBinding = endpoint });
        if (endpoint == "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB")
            automation.GetStatus().Recovery.Should().BeEmpty();
        else
            automation.GetStatus().Recovery.Should().ContainSingle().Which.RequiresAttention.Should().Be(isCurrent);
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.recovery")).ResolvedAt.HasValue.Should().Be(endpoint == "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB");
    }

    [Fact]
    public async Task RecoveryStatusGroupsPausedRepairAndErrorRecoveryByExactTorrentAndOnlyResolvesAfterFreshProof()
    {
        var affected = AddTorrent("affected", "affected.mkv");
        var repairOnly = AddTorrent("repair", "repair.mkv");
        foreach (var torrent in new[] { affected, repairOnly })
        {
            torrent.EndpointBinding = new string('A', 64);
            torrent.State = "uploading";
        }
        _config.TorrentClients["other"] = new() { Host = "other-fixture" };
        var otherTorrent = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(affected))!;
        otherTorrent.ClientInstanceId = "other"; otherTorrent.EndpointBinding = new string('B', 64);
        var other = new Mock<ITorrentClient>();
        other.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("other", "fake"));
        other.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        other.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([otherTorrent]);
        other.Setup(c => c.GetTorrentTrackersAsync(otherTorrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        ClientConfig.Maintenance.ErrorRecovery.HealthyResetMinutes = 2;
        var clock = new AdjustableTimeProvider { Now = DateTimeOffset.UtcNow };
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { Clock = clock };
        await Inspect(automation, default);
        automation.HasObservedFullInventory("one").Should().BeTrue();
        _registry.Setup(r => r.GetClient("other")).Returns(other.Object);
        // Observe independent clients serially because this fixture has a singleton in-memory context.
        await Inspect(automation, default);
        automation.HasObservedFullInventory("other").Should().BeTrue();
        var now = clock.Now;
        string Key(TorrentInfo torrent, string kind, string? endpoint) => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash,
            endpoint == null ? "recovery:" + kind : $"endpoint:{endpoint}|recovery:{kind}");
        void Write(TorrentInfo torrent, string kind, string stage, string? endpoint, bool scoped = true, long? addedOn = null)
        {
            MaintenancePersistence.Write(_db, Key(torrent, kind, scoped ? endpoint : null), new RecoveryIncident
            {
                AddedOn = addedOn ?? torrent.AddedOn,
                TorrentName = torrent.Name,
                EndpointBinding = endpoint,
                Stage = stage,
                Attempts = 1,
                RequestedAt = now.AddSeconds(-30),
                CheckingAt = stage == "checking" ? now.AddSeconds(-10) : null,
                DispatchConfirmed = stage == "checking" ? true : null,
                FullCheckObserved = stage == "checking",
                LastObserved = now.AddSeconds(-5)
            });
        }
        Write(affected, "ErrorRecovery", "checking", affected.EndpointBinding);
        Write(affected, "RepairPaused", "requested", affected.EndpointBinding, scoped: false);
        // A verified ErrorRecovery row must not replace a separate RepairPaused legacy receipt.
        automation.GetStatus().Recovery.Should().ContainSingle(r => r.Operation == MaintenanceOperation.RepairPaused && r.RequiresAttention);
        var repairLegacy = Key(affected, "RepairPaused", null);
        var old = MaintenancePersistence.ReadRaw(_db, repairLegacy);
        Write(affected, "RepairPaused", "unconfirmed", affected.EndpointBinding);
        Write(repairOnly, "RepairPaused", "unconfirmed", repairOnly.EndpointBinding);
        Write(repairOnly, "RepairPaused", "requested", new string('C', 64));
        Write(repairOnly, "ErrorRecovery", "requested", repairOnly.EndpointBinding, addedOn: repairOnly.AddedOn + 1);
        // Explicit rechecks have their own operational status and must not enter this projection.
        Write(repairOnly, "ExplicitRecheck", "requested", repairOnly.EndpointBinding);
        Write(otherTorrent, "RepairPaused", "unconfirmed", otherTorrent.EndpointBinding);
        var status = automation.GetStatus();
        status.Recovery.Should().HaveCount(4).And.OnlyContain(r => r.RequiresAttention);
        status.Recovery.Where(r => r.ClientInstanceId == "one" && r.TorrentHash == affected.Hash.ToUpperInvariant())
            .Select(r => (r.Operation, r.Stage)).Should().BeEquivalentTo(new[] { (MaintenanceOperation.ErrorRecovery, "checking"), (MaintenanceOperation.RepairPaused, "unconfirmed") });
        status.Recovery.Should().ContainSingle(r => r.ClientInstanceId == "one" && r.TorrentHash == repairOnly.Hash.ToUpperInvariant()
            && r.Operation == MaintenanceOperation.RepairPaused && r.Stage == "unconfirmed");
        status.Recovery.Should().ContainSingle(r => r.ClientInstanceId == "other" && r.TorrentHash == affected.Hash.ToUpperInvariant()
            && r.Operation == MaintenanceOperation.RepairPaused);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        async Task<List<OperationalIssue>> Active() => await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == "automation.recovery" && i.ResolvedAt == null).ToListAsync();
        await monitor.InspectAsync(default);
        var issues = await Active();
        issues.Should().HaveCount(3);
        var group = issues.Single(i => i.ClientInstance == "one" && i.SubjectId.Equals(affected.Hash, StringComparison.OrdinalIgnoreCase));
        group.Impact.Should().Contain("operation=ErrorRecovery").And.Contain("operation=RepairPaused");
        group.TryReadVerificationEvidence(out var evidence).Should().BeTrue();
        evidence!.Operations.Should().BeEquivalentTo(["ErrorRecovery", "RepairPaused"]);
        evidence.AffectedTorrents.Should().Be(1);
        var next = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection");
        var full = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection");
        next["other"] = now.AddHours(4);
        async Task FreshAt(DateTimeOffset at)
        {
            clock.Now = at;
            next.TryRemove("one", out _); full.TryRemove("one", out _);
            await Inspect(automation, default);
            await monitor.InspectAsync(default);
        }
        await FreshAt(now.AddMinutes(1));
        issues = await Active();
        issues.Should().HaveCount(3);
        group = issues.Single(i => i.ClientInstance == "one" && i.SubjectId.Equals(affected.Hash, StringComparison.OrdinalIgnoreCase));
        group.Impact.Should().Contain("operation=RepairPaused").And.NotContain("operation=ErrorRecovery");
        // Only a subsequent positive healthy inventory after the configured grace retires paused-repair recovery.
        await FreshAt(now.AddMinutes(4));
        issues = await Active();
        issues.Should().ContainSingle(i => i.ClientInstance == "other" && i.SubjectId.Equals(affected.Hash, StringComparison.OrdinalIgnoreCase));
        automation.GetStatus().Recovery.Where(r => r.ClientInstanceId == "one" && r.RequiresAttention).Should().BeEmpty();
        MaintenancePersistence.ReadRaw(_db, repairLegacy).Should().Be(old);
        var retiredKey = Key(repairOnly, "RepairPaused", new string('C', 64));
        _db.MaintenanceState.AsNoTracking().Any(row => row.Key == retiredKey).Should().BeTrue();
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        other.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnreadablePausedRepairAndErrorRecoveryShareOneWarningWithBothOperations()
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = "current-endpoint";
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var keys = new[] { "ErrorRecovery", "RepairPaused" }.Select(kind => MaintenancePersistence.Key("one", torrent.Hash, "endpoint:current-endpoint|recovery:" + kind)).ToArray();
        const string malformed = "null";
        foreach (var key in keys) _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {malformed})");
        var status = automation.GetStatus();
        status.UnreadableEvidence.Select(e => e.Operation).Should().BeEquivalentTo([MaintenanceOperation.ErrorRecovery, MaintenanceOperation.RepairPaused]);
        status.Recovery.Should().HaveCount(2).And.OnlyContain(r => !r.RequiresAttention && r.Stage == "evidence-unavailable");
        status.Recovery.Select(r => r.Operation).Should().BeEquivalentTo([MaintenanceOperation.ErrorRecovery, MaintenanceOperation.RepairPaused]);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default);
        var issue = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "automation.recovery-evidence");
        issue.Impact.Should().Contain("ErrorRecovery").And.Contain("RepairPaused");
        issue.TryReadVerificationEvidence(out var evidence).Should().BeTrue();
        evidence!.Operations.Should().BeEquivalentTo(["ErrorRecovery", "RepairPaused"]);
        evidence.AffectedTorrents.Should().Be(1);
        foreach (var key in keys) MaintenancePersistence.ReadRaw(_db, key).Should().Be(malformed);
    }

    [Fact]
    public async Task RecoveryStatusHidesSupersededLegacyRecordWhilePreservingHistoricalEvidence()
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = new string('A', 64);
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_torrents);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var legacy = MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery");
        var now = DateTimeOffset.UtcNow;
        MaintenancePersistence.Write(_db, legacy, new RecoveryIncident
        {
            AddedOn = torrent.AddedOn,
            Stage = "requested",
            Attempts = 1,
            RequestedAt = now.AddHours(-2)
        });
        torrent.State = "error";
        var config = ClientConfig.Maintenance.ErrorRecovery;
        MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", true, config, now);
        automation.GetStatus().Recovery.Should().ContainSingle().Which.RequiresAttention.Should().BeTrue();
        torrent.State = "pausedUP";
        for (var minute = 1; minute <= config.HealthyResetMinutes + 1; minute++)
            MaintenanceRecovery.Observe(_db, torrent, "ErrorRecovery", false, config, now.AddMinutes(minute));
        automation.GetStatus().Recovery.Should().BeEmpty();
        _db.MaintenanceState.AsNoTracking().Should().Contain(row => row.Key == legacy);
    }

    [Fact]
    public async Task TrackerIssues_ForRemovedTorrentsClearAfterACompleteClientInventory()
    {
        var torrent = AddTorrent();
        await _seeding.ObserveTrackerIssueAsync(torrent, [new() { Msg = "unregistered torrent" }], default);
        _torrents.Clear();
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        automation.GetStatus().TrackerIssues.Should().ContainSingle();
        await Inspect(automation, default);
        automation.GetStatus().TrackerIssues.Should().BeEmpty();
    }

    [Fact]
    public async Task TrackerIssue_IsNotReportedWhileAnotherTrackerIsHealthy()
    {
        var torrent = AddTorrent();
        TorrentTracker healthy = new() { Url = "https://tracker.example/announce", Status = 2 };
        TorrentTracker dead = new() { Url = "https://backup.example/announce", Status = 4, Msg = "unregistered torrent" };
        await _seeding.ObserveTrackerIssueAsync(torrent, [dead], default);
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        automation.GetStatus().TrackerIssues.Should().ContainSingle();
        await _seeding.ObserveTrackerIssueAsync(torrent, [healthy, dead], default);
        automation.GetStatus().TrackerIssues.Should().BeEmpty();
    }

    [Fact]
    public async Task Parking_KeepsAnExistingStopWhenTrackerMessagesDisappear()
    {
        var torrent = AddTorrent();
        torrent.State = "stoppedDL";
        torrent.Progress = 0.25;
        var maintenance = ClientConfig.Maintenance;
        maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = true, ExecutionMode = "automatic" };
        maintenance.Unregistered.CompletedOnly = true;
        await _seeding.ObserveTrackerIssueAsync(torrent, [new() { Msg = "unregistered torrent" }], default);
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        var issueKey = MaintenancePersistence.Key("one", torrent.Hash, "tracker-issue");
        JsonConvert.DeserializeObject<TorrentAutomationIssue>(_db.MaintenanceState.AsNoTracking().Single(r => r.Key == issueKey).Data)!
            .RequiresAttention.Should().BeTrue();

        maintenance.Unregistered.ParkIncomplete = true;
        await _seeding.ObserveTrackerIssueAsync(torrent, [new() { Status = 1 }], default);
        var parked = automation.GetStatus().TrackerIssues.Should().ContainSingle().Which;
        parked.RequiresAttention.Should().BeFalse();
        parked.Reason.Should().Contain("Last confirmed tracker rejection");

        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().BeEmpty();
        await _seeding.ObserveTrackerIssueAsync(torrent, [new() { Status = 2 }], default);
        automation.GetStatus().TrackerIssues.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundInventory_ResolvesAnOlderPreviewListingFailure(bool newerFailure)
    {
        const string code = "maintenance.preview.torrent-list-failed";
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, RaceResolutionReporter(reporter, code, newerFailure), _config, NullLogger<OperationalIssueMonitor>.Instance);
        await reporter.ReportAsync(new(code, "automation", "Preview listing failed", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "UnregisteredCleanup"));
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().BeNull();

        AddTorrent();
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        var row = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        row.ResolvedAt.HasValue.Should().Be(!newerFailure);
        if (newerFailure) row.Occurrences.Should().Be(2);
    }

    [Fact]
    public async Task BackgroundRecheckVerifiesASingleReportedTorrentDespiteUnrelatedListingFailures()
    {
        var torrent = AddTorrent();
        AddTorrent("other", "other.mkv");
        _client.Setup(c => c.GetTorrentFilesAsync("other", It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        var path = Path.Combine(_root, torrent.Name);
        File.Delete(path);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<ITorrentInventoryService>(_inventory).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new("maintenance.preview.missing-file", "automation", "Missing file", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "OrphanScan", Severity: "warning",
            Evidence: new(AffectedFiles: 1, AffectedTorrents: 1, Files: [new(torrent.Hash, torrent.Name, torrent.ContentPath, path)])));
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        var now = DateTime.UtcNow;
        await monitor.RecheckPreviewIssuesAsync(now, default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        File.WriteAllText(path, "data");
        await monitor.RecheckPreviewIssuesAsync(now.AddMinutes(2), default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
        _client.Verify(c => c.GetTorrentFilesAsync("other", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task BackgroundMappingRecheckWaitsForVerifiedAccessiblePaths()
    {
        AddTorrent();
        var mapping = ClientConfig.Maintenance.PathMappings.Single();
        ClientConfig.Maintenance.PathMappings.Clear();
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<ITorrentInventoryService>(_inventory).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await reporter.ReportAsync(new("maintenance.preview.missing-mapping", "automation", "No explicit mapping", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "storage-ownership"));

        var now = DateTime.UtcNow;
        await monitor.RecheckPreviewIssuesAsync(now, default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();

        ClientConfig.Maintenance.PathMappings.Add(new() { ClientPath = mapping.ClientPath, LocalPath = Path.Combine(_root, "unmounted") });
        await monitor.RecheckPreviewIssuesAsync(now.AddMinutes(2), default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();

        ClientConfig.Maintenance.PathMappings[0] = mapping;
        await monitor.RecheckPreviewIssuesAsync(now.AddMinutes(5), default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).Resolution.Should().Be("Verified by background maintenance inspection");
    }

    [Fact]
    public async Task BackgroundPreviewRecheckReadsTheWholeClientAndKeepsNewerFailuresOpen()
    {
        var example = AddTorrent();
        var unsampled = AddTorrent("other", "other.mkv");
        unsampled.ContentPath = unsampled.SavePath;
        unsampled.Size = unsampled.TotalSize = 8;
        _files[unsampled.Hash].Add(new() { Index = 1, Name = "other-selected.mkv", Size = 4, Progress = 1, Priority = 1 });
        File.WriteAllText(Path.Combine(_root, "other-selected.mkv"), "data");
        _files[unsampled.Hash][0].Priority = 1;
        _files[unsampled.Hash][0].Progress = 1;
        _client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, false));
        var missing = Path.Combine(_root, "other.mkv");
        File.Delete(missing);
        const string prefix = "maintenance.preview.";
        OperationalIssueReport Issue(string code) => new(prefix + code, "automation", code, "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "HardlinkAudit", Severity: "warning",
            Evidence: new(AffectedFiles: 2, AffectedTorrents: 2, Files: [new(example.Hash, example.Name, null, null)]));
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<ITorrentInventoryService>(_inventory).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await reporter.ReportAsync(Issue("missing-file"));
        await reporter.ReportAsync(Issue("tracker-list-failed"));
        await reporter.ReportAsync(Issue("file-list-failed"));
        _client.Setup(c => c.GetTorrentFilesAsync(unsampled.Hash, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("File list unavailable"));
        _client.Setup(c => c.GetTorrentTrackersAsync(example.Hash, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await reporter.ReportAsync(Issue("tracker-list-failed"));
                return [];
            });

        var now = DateTime.UtcNow;
        await monitor.RecheckPreviewIssuesAsync(now, default);
        (await _db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i => i.ResolvedAt == null);

        _client.Setup(c => c.GetTorrentFilesAsync(unsampled.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(_files[unsampled.Hash]);
        _client.Setup(c => c.GetTorrentTrackersAsync(example.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await monitor.RecheckPreviewIssuesAsync(now.AddMinutes(2), default);
        var active = await _db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null).ToListAsync();
        active.Should().ContainSingle().Which.Code.Should().Be(prefix + "missing-file");

        _files[unsampled.Hash][0].Priority = 0;
        unsampled.Size = 4;
        await monitor.RecheckPreviewIssuesAsync(now.AddMinutes(5), default);
        (await _db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null).ToListAsync())
            .Should().ContainSingle().Which.Code.Should().Be(prefix + "missing-file");

        File.WriteAllText(missing, "data");
        await monitor.RecheckPreviewIssuesAsync(now.AddMinutes(10), default);
        (await _db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i =>
            i.ResolvedAt != null && i.Resolution == "Verified by background maintenance inspection");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FreshInspectionMovesRoutineStorageAndHnrHoldsToManage()
    {
        var torrent = AddTorrent();
        torrent.IsPrivate = true;
        torrent.RatioLimit = torrent.SeedingTimeLimit = -1;
        torrent.InactiveSeedingTimeLimit = -1;
        torrent.Tags = TorrentTags.FreeSpacePaused;
        torrent.EndpointBinding = new string('A', 64);
        MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(torrent),
            new PauseOwnership { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, PauseObserved = true });
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = new() { MinimumSeedHours = 48, FulfillmentHours = 1 } }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 4, Msg = "your account has been banned" }]);
        var clock = new AdjustableTimeProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { Clock = clock };
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config, clock);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        await reporter.ReportAsync(new("automation.protection", "automation", "Storage pause", "", "",
            ClientInstance: "one", SubjectType: "tracker", SubjectId: "tracker.example",
            Evidence: new IssueEvidence(AffectedTorrents: 1, TorrentHashes: [torrent.Hash])));
        await reporter.ReportAsync(new("automation.tracker", "automation", "Tracker warning", "", "",
            ClientInstance: "one", SubjectType: "torrent", SubjectId: torrent.Hash));
        var pauseDeferrals = new OperationalIssueReport[]
        {
            new("torrent.removal.StalledDownload", "automation", "Stalled removal", "", "",
                ClientInstance: "one", SubjectType: "torrent", SubjectId: torrent.Hash,
                Evidence: new IssueEvidence(Removal: new(torrent.Name, torrent.Category, "StalledDownload", FreeSpacePauseGuard.StallWaitReason, []))),
            new OperationalIssueReport("import.stalled-blocklist", "automation", "Queue hold", "", "", ArrInstance: "Radarr-Movies",
                ClientInstance: "one", SubjectType: "torrent", SubjectId: torrent.Hash)
                .WithEvidence("IOException: The torrent recovered or was paused for free space."),
            new OperationalIssueReport("torrent.failed-category", "automation", "Parking hold", "", "", ArrInstance: "Radarr-Movies",
                ClientInstance: "one", SubjectType: "torrent", SubjectId: torrent.Hash.ToUpperInvariant())
                .WithEvidence("IOException: Free-space protection is holding the failed-category move.")
        };
        foreach (var deferral in pauseDeferrals) await reporter.ReportAsync(deferral);
        var independent = pauseDeferrals[1] with { ArrInstance = "Other-Arr", Evidence = new IssueEvidence(Detail: "IOException: An earlier blocklist response is uncertain.") };
        await reporter.ReportAsync(independent);
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tracker-issue"),
            new TorrentAutomationIssue("one", torrent.Hash, torrent.Name, "Previously actionable", torrent.AddedOn)
            { ObservedAt = clock.Now.AddMinutes(-1) });
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().Where(i => i.Code.StartsWith("automation.")).ToListAsync())
            .Should().OnlyContain(i => i.ResolvedAt == null && i.Occurrences == 1);
        (await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == "import.stalled-blocklist" || i.Code == "torrent.failed-category"
            || i.Code == "torrent.removal.StalledDownload").ToListAsync()).Should().HaveCount(4).And.OnlyContain(i => i.ResolvedAt == null);

        clock.Now = clock.Now.AddMinutes(1);
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        var issues = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == "automation.protection" || i.Code == "automation.tracker").ToListAsync();
        issues.Should().HaveCount(2).And.OnlyContain(i => i.ResolvedAt != null);
        issues.Single(i => i.Code == "automation.protection").Resolution.Should().Contain("allocator is still managing");
        issues.Single(i => i.Code == "automation.tracker").Resolution.Should().Contain("HnR protection still holds");
        var deferrals = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == "torrent.removal.StalledDownload"
            || i.Code == "import.stalled-blocklist" || i.Code == "torrent.failed-category").ToListAsync();
        deferrals.Where(i => i.ArrInstance != independent.ArrInstance).Should().HaveCount(3).And.OnlyContain(i => i.ResolvedAt != null
            && i.Resolution!.Contains("allocator is still managing"));
        deferrals.Single(i => i.ArrInstance == independent.ArrInstance).ResolvedAt.Should().BeNull();
        automation.GetStatus().TrackerIssues.Should().ContainSingle().Which.HeldByHnr.Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TrackerIssueBookkeepingSkipsEmptyDeletesAndKeepsNewerFailures()
    {
        var connectionString = $"Data Source={Path.Combine(_root, "tracker-bookkeeping.db")};Pooling=False";
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTimeOffset.UtcNow;
        var failure = new TorrentAutomationIssue("one", "bad", "Torrent", "rejected", 1) { ObservedAt = now };
        var key = MaintenancePersistence.Key("one", "bad", "tracker-issue");
        await MaintenancePersistence.UpdateTrackerIssueAsync(db, key, failure, now, default);
        await MaintenancePersistence.UpdateTrackerIssueAsync(db, key, null, now.AddSeconds(-1), default);
        (await db.MaintenanceState.AnyAsync(row => row.Key == key)).Should().BeTrue();

        await using var other = new SqliteConnection(connectionString);
        await other.OpenAsync();
        await using var writer = other.BeginTransaction();
        await MaintenancePersistence.UpdateTrackerIssueAsync(db, "absent", null, now.AddSeconds(1), default);
        var failed = await FluentActions.Awaiting(() => MaintenancePersistence.UpdateTrackerIssueAsync(db, key, null, now.AddSeconds(1), default))
            .Should().ThrowAsync<IOException>();
        FailureDiagnostics.FromException(failed.Which, "torrent processing", "process torrent").Cause.Should().Be("database-busy");
        (await db.MaintenanceState.AnyAsync(row => row.Key == key)).Should().BeTrue();
        await writer.RollbackAsync();
        await MaintenancePersistence.UpdateTrackerIssueAsync(db, key, null, now.AddSeconds(2), default);
        (await ReadIssueAsync()).Cleared.Should().BeTrue();
        await MaintenancePersistence.UpdateTrackerIssueAsync(db, key, failure, now.AddSeconds(1), default);
        (await ReadIssueAsync()).Cleared.Should().BeTrue();

        async Task<TorrentAutomationIssue> ReadIssueAsync()
            => Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentAutomationIssue>(
                await db.MaintenanceState.Where(row => row.Key == key).Select(row => row.Data).SingleAsync())!;
    }

    [Fact]
    public async Task TrackerIssueBatch_RetriesAfterAnotherWriterAndKeepsItsNewerObservation()
    {
        var connectionString = $"Data Source={Path.Combine(_root, "tracker-batch.db")};Pooling=False";
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
        var now = DateTimeOffset.UtcNow;
        var first = new TorrentAutomationIssue("one", "first", "First", "old rejection", 1) { ObservedAt = now };
        var second = new TorrentAutomationIssue("one", "second", "Second", "second rejection", 1) { ObservedAt = now };
        var firstKey = MaintenancePersistence.Key("one", "first", "tracker-issue");
        var secondKey = MaintenancePersistence.Key("one", "second", "tracker-issue");
        await MaintenancePersistence.UpdateTrackerIssueAsync(db, firstKey, first, now, default);

        await using var other = new SqliteConnection(connectionString);
        await other.OpenAsync();
        await using var writer = other.BeginTransaction();
        await using var update = other.CreateCommand();
        update.Transaction = writer;
        update.CommandText = "UPDATE torrentarr_maintenance_state SET Data = $data WHERE Key = $key";
        update.Parameters.AddWithValue("$data", Newtonsoft.Json.JsonConvert.SerializeObject(first with
        { Reason = "newer rejection", ObservedAt = now.AddSeconds(2) }));
        update.Parameters.AddWithValue("$key", firstKey);
        await update.ExecuteNonQueryAsync();

        var batch = Task.Run(() => MaintenancePersistence.UpdateTrackerIssuesAsync(db,
            [new(firstKey, null, now.AddSeconds(1)), new(secondKey, second, now)], default));
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        await writer.CommitAsync();
        await batch;
        var persisted = await db.MaintenanceState.AsNoTracking().ToDictionaryAsync(row => row.Key,
            row => Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentAutomationIssue>(row.Data)!);
        persisted[firstKey].Reason.Should().Be("newer rejection");
        persisted[firstKey].Cleared.Should().BeFalse();
        persisted[secondKey].Reason.Should().Be("second rejection");
    }

    [Fact]
    public async Task TrackerIssueBatchKeepsClearWatermarkWhenRejectionAndRecoveryAreCoalesced()
    {
        var now = DateTimeOffset.UtcNow;
        var key = MaintenancePersistence.Key("one", "bad", "tracker-issue");
        var failure = new TorrentAutomationIssue("one", "bad", "Torrent", "rejected", 1);
        await MaintenancePersistence.UpdateTrackerIssuesAsync(_db,
            [new(key, null, now.AddSeconds(3)), new(key, failure, now)], default);
        await MaintenancePersistence.UpdateTrackerIssueAsync(_db, key, failure, now.AddSeconds(2), default);
        var stored = JsonConvert.DeserializeObject<TorrentAutomationIssue>(
            await _db.MaintenanceState.Where(row => row.Key == key).Select(row => row.Data).SingleAsync())!;
        stored.Cleared.Should().BeTrue();
        stored.ObservedAt.Should().Be(now.AddSeconds(3));
    }

    [Fact]
    public async Task TrackerIncidentWaitsForHealthyTrackerOrConfirmedEntryRemoval()
    {
        var first = AddTorrent();
        var second = AddTorrent("second", "second.mkv");
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = new() { Enabled = true } }];
        ClientConfig.TrackerRecoveryEnabled = false;
        var firstTracker = new TorrentTracker { Url = "https://tracker.example/announce", Status = 4, Msg = "Timed out" };
        var secondTracker = new TorrentTracker { Url = firstTracker.Url, Status = 4, Msg = "Timed out" };
        _client.Setup(c => c.GetTorrentTrackersAsync(first.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([firstTracker]);
        _client.Setup(c => c.GetTorrentTrackersAsync(second.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([secondTracker]);
        var clock = new AdjustableTimeProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { Clock = clock };
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config, clock);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        const string code = "automation.tracker-accounting";
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().BeNull();

        firstTracker.Status = 2;
        firstTracker.Msg = "";
        secondTracker.Status = 1;
        secondTracker.Msg = "";
        clock.Now = clock.Now.AddMinutes(2);
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().BeNull();

        _torrents.Remove(second);
        clock.Now = clock.Now.AddMinutes(16);
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        var resolved = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        resolved.ResolvedAt.Should().NotBeNull();
        resolved.Resolution.Should().Contain("tracker recovery").And.Contain("entry removal");
    }

    [Theory]
    [InlineData(false, true, false, 1, 0)]
    [InlineData(false, false, false, 0, 1)]
    [InlineData(true, true, false, 0, 0)]
    [InlineData(false, true, true, 0, 0)]
    public async Task Parking_AppliesOnlyWithCurrentTrackerEvidenceAndProtectionClearance(
        bool protect, bool accepted, bool trackerRecovers, int applied, int failed)
    {
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = 0.25;
        torrent.DownloadSpeed = 0;
        torrent.IsPrivate = protect;
        var maintenance = ClientConfig.Maintenance;
        maintenance.Unregistered.Enabled = true;
        maintenance.Unregistered.CompletedOnly = true;
        maintenance.Unregistered.ParkIncomplete = true;
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 4, Msg = protect ? "your account has been banned" : "unregistered torrent" } };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => trackers);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(accepted);

        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        var action = plan.Actions.Should().ContainSingle().Which;
        action.Kind.Should().Be(MaintenanceActionKind.ParkTorrent);
        (action.BlockedReason != null).Should().Be(protect);
        if (trackerRecovers) trackers = [new() { Status = 2 }];
        var run = await Apply(plan);
        run.Applied.Should().Be(applied);
        run.Failed.Should().Be(failed);
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(applied + failed));
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ParkingRequiresVerifiedIdleSpeedAtPreviewAndFinalRead(bool missingAtPreview, bool activeAtFinalRead)
    {
        var torrent = AddTorrent();
        torrent.State = "downloading";
        torrent.Progress = 0.25;
        if (!missingAtPreview) torrent.DownloadSpeed = 0;
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        ClientConfig.Maintenance.Unregistered.ParkIncomplete = true;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(
            [new() { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" }]);
        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        if (missingAtPreview) plan.Actions.Should().BeEmpty();
        else
        {
            plan.Actions.Should().ContainSingle().Which.Kind.Should().Be(MaintenanceActionKind.ParkTorrent);
            var raw = Newtonsoft.Json.Linq.JObject.FromObject(torrent);
            if (activeAtFinalRead) raw["dlspeed"] = 1;
            else raw.Remove("dlspeed");
            var current = raw.ToObject<TorrentInfo>()!;
            current.ClientInstanceId = torrent.ClientInstanceId;
            _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(current);
            var result = await Apply(plan);
            result.Applied.Should().Be(0);
        }
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("automatic", true, "movies", false)]
    [InlineData("manual", true, "movies", true)]
    [InlineData("automatic", false, "movies", true)]
    [InlineData("automatic", true, "excluded", true)]
    public async Task TrackerRejection_OnlyNeedsAttentionWithoutAViableAutomaticStep(
        string mode, bool matches, string category, bool requiresAttention)
    {
        var torrent = AddTorrent();
        torrent.Category = category;
        var maintenance = ClientConfig.Maintenance;
        maintenance.Operations["UnregisteredCleanup"] = new() { Enabled = true, ExecutionMode = mode };
        maintenance.Unregistered.Messages = matches ? ["unregistered torrent"] : ["another failure"];
        await _seeding.ObserveTrackerIssueAsync(torrent, [new() { Status = 4, Msg = "unregistered torrent" }], default);
        var issueKey = MaintenancePersistence.Key("one", torrent.Hash, "tracker-issue");
        JsonConvert.DeserializeObject<TorrentAutomationIssue>(_db.MaintenanceState.AsNoTracking().Single(r => r.Key == issueKey).Data)!
            .RequiresAttention.Should().Be(requiresAttention);
    }

    [Fact]
    public async Task TrackerCache_ExpiresAndRefreshesAfterReaddition()
    {
        var torrent = AddTorrent(); torrent.IsPrivate = null; torrent.Ratio = 0;
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1;
        ClientConfig.Trackers = [new() { Protection = new() { Enabled = false }, Uri = "tracker.example", }];
        _client.Setup(c => c.GetTorrentPropertiesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentPropertiesRecord { IsPrivate = true, AdditionDate = torrent.AddedOn });
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var cache = AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, List<TorrentTracker> Trackers, bool? IsPrivate, long AddedOn)>>(automation, "_trackerInspections");
        var key = "one|" + torrent.Hash;
        var original = cache[key] with { At = DateTimeOffset.UtcNow.AddMinutes(-10) };
        cache[key] = original;
        void AllowInspection()
        {
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextFullInspection").Clear();
        }
        AllowInspection(); await Inspect(automation, default);
        cache[key].At.Should().Be(original.At);
        cache[key].IsPrivate.Should().BeTrue();
        _client.Verify(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
        torrent.AddedOn++;
        torrent.IsPrivate = null;
        _client.Setup(c => c.GetTorrentPropertiesAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentPropertiesRecord { IsPrivate = false, AdditionDate = torrent.AddedOn });
        AllowInspection(); await Inspect(automation, default);
        cache[key].AddedOn.Should().Be(torrent.AddedOn);
        cache[key].IsPrivate.Should().BeFalse();
        _client.Verify(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Exactly(2));
        cache[key] = cache[key] with { At = DateTimeOffset.UtcNow.AddMinutes(-16) };
        AllowInspection(); await Inspect(automation, default);
        _client.Verify(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task UnknownTrackerEvidence_IsRetriedOnTheNextInspectionAndClearsRecoveredTrackerIssue()
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.Ratio = 0;
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1;
        ClientConfig.Trackers = [new() { Protection = new() { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 1 }, Uri = "tracker.example", }];
        var status = 1;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new() { Url = "https://tracker.example/announce", Status = status }]);
        await _seeding.ObserveTrackerIssueAsync(torrent, [new() { Url = "https://tracker.example/announce", Status = 4, Msg = "unregistered torrent" }], default);
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        automation.GetStatus().Protection.Should().ContainSingle().Which.State.Should().Be("unknown");
        automation.GetStatus().TrackerIssues.Should().ContainSingle();
        status = 2;
        AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection").Clear();
        await Inspect(automation, default);
        automation.GetStatus().Protection.Should().ContainSingle().Which.State.Should().Be("protected");
        automation.GetStatus().TrackerIssues.Should().BeEmpty();
        _client.Verify(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData("tracker.tleechreload.org", false, true)]
    [InlineData("tracker.tleechreload.org", false, null)]
    [InlineData("tracker.tleechreload.org.attacker.example", false, true)]
    [InlineData("mirror.example", true, true)]
    public void AlternateTrackerHostsNeedTheirOwnExplicitProtectionRules(string alternate, bool configured, bool? isPrivate)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = isPrivate; torrent.Ratio = 0;
        var rules = ClientConfig.Trackers;
        var protection = new ProtectionOverrideConfig { Enabled = true, CompletionMode = "or", AllowClientRatioClearance = true, MinimumRatio = 1 };
        rules.Add(new() { Uri = "torrentleech.org", Protection = protection });
        if (configured) rules.Add(new() { Uri = alternate, Protection = protection });
        var trackers = new List<TorrentTracker>
        {
            new() { Url = "https://tracker.torrentleech.org/announce", Status = 2 },
            new() { Url = "https://" + alternate + "/announce", Status = 2 }
        };
        var decisions = _seeding.GetProtectionDecisions(torrent, trackers);
        decisions.Should().HaveCount(2).And.Contain(d => d.State == "protected");
        if (!configured) decisions.Should().Contain(d =>
            d.State == "unknown" && d.UnknownReason == "no-matching-tracker-rule");
        _seeding.HnrAllowsDelete(torrent, trackers).Should().BeFalse();
        torrent.Ratio = 2;
        ObserveHnrThroughGrace(torrent, trackers);
        _seeding.HnrAllowsDelete(torrent, trackers).Should().Be(configured);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledPreview_ResolvesCoveredOldSelectionsButDraftsDoNot(bool draft)
    {
        var old = new Torrentarr.Infrastructure.Database.Models.OperationalIssue { Code = "maintenance.preview.orphan-prerequisite", ClientInstance = "one", SubjectType = "preview", SubjectId = "OrphanScan" };
        _db.OperationalIssues.Add(old); _db.SaveChanges();
        var reporter = new Mock<IOperationalIssueReporter>();
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(reporter.Object).BuildServiceProvider();
        var preview = new MaintenancePlan
        {
            IsDraft = draft,
            Operations = [MaintenanceOperation.OrphanScan, MaintenanceOperation.ErrorRecovery],
            OperationResults = [
            new() { ClientInstanceId = "one", Operation = MaintenanceOperation.OrphanScan },
            new() { ClientInstanceId = "one", Operation = MaintenanceOperation.ErrorRecovery, State = "blocked" }
        ]
        };
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(preview, services, default, verificationStarted: DateTime.UtcNow);
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.Code == old.Code && i.SubjectId == "OrphanScan"),
            It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), draft ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData("disconnected", false)]
    [InlineData("failed", false)]
    [InlineData("missing-inventory", false)]
    [InlineData("empty", true)]
    [InlineData("disabled", false)]
    [InlineData("deferred", false)]
    [InlineData("shutdown", false)]
    public async Task ProtectionInspection_UnverifiedInventoryPreservesDueClientTimers(string reason, bool reset)
    {
        var torrent = AddTorrent();
        var sibling = AddTorrent("sibling", "sibling.mkv");
        sibling.ClientInstanceId = "other";
        var seen = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10;
        foreach (var item in new[] { torrent, sibling })
        {
            foreach (var kind in new[] { PersistedTorrentTimers.DownloadObservation, PersistedTorrentTimers.MetadataObservation,
                PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload, PersistedTorrentTimers.Download })
                PersistedTorrentTimers.Observe(_db, item, kind, "fixture", seen, seen, 60).Should().NotBeNull();
        }
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var cancellation = new CancellationTokenSource();
        if (reason == "disconnected") _registry.Setup(r => r.GetClient("one")).Returns((ITorrentClient?)null);
        else if (reason == "disabled") ClientConfig.Disabled = true;
        else if (reason == "deferred")
        {
            // Initialize the revision without reading the inventory.
            ClientConfig.Disabled = true;
            await Inspect(automation, default);
            ClientConfig.Disabled = false;
            AutomationField<System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>>(automation, "_nextInspection")["one"] = DateTimeOffset.UtcNow.AddMinutes(1);
        }
        else if (reason == "shutdown") cancellation.Cancel();
        else if (reason == "empty")
            _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        else if (reason == "missing-inventory")
            _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((List<TorrentInfo>)null!);
        else _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("fixture read failure"));
        if (reason == "shutdown")
            await FluentActions.Awaiting(() => Inspect(automation, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();
        else await Inspect(automation, cancellation.Token);
        var rows = _db.TorrentTimers.AsNoTracking().ToList();
        rows.Where(r => r.Client == "OTHER").Should().OnlyContain(r => r.StartedAtUtc == seen);
        rows.Where(r => r.Client == "ONE" && r.Kind != PersistedTorrentTimers.Download).Should().HaveCount(4)
            .And.OnlyContain(r => r.StartedAtUtc == (reset ? 0 : seen));
        rows.Single(r => r.Client == "ONE" && r.Kind == PersistedTorrentTimers.Download).StartedAtUtc.Should().Be(reset ? 0 : seen);
        if (reset)
        {
            PersistedTorrentTimers.Observe(_db, torrent, PersistedTorrentTimers.Upload, "fixture", seen, seen, 60).Should().BeNull();
            var fresh = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1;
            PersistedTorrentTimers.Observe(_db, torrent, PersistedTorrentTimers.Upload, "fixture", fresh, seen, 60)!
                .StartedAtUtc.Should().Be(fresh);
        }
    }

    [Theory]
    [InlineData("tracker", false, false)]
    [InlineData("missing-trackers", false, false)]
    [InlineData("properties", true, false)]
    [InlineData("budget", false, false)]
    [InlineData("shutdown", true, false)]
    public async Task ProtectionInspection_TrackerFailurePreservesAttemptedTorrentTimer(string failure, bool legacy, bool reset)
    {
        var torrent = AddTorrent("affected");
        var sibling = AddTorrent("sibling", "sibling.mkv");
        foreach (var item in new[] { torrent, sibling })
        {
            item.State = "stalledUP";
            item.Uploaded = 0;
            if (!legacy) { item.NumSeeds = 0; item.NumLeechs = 0; }
        }
        var kind = legacy ? PersistedTorrentTimers.LegacyUpload : PersistedTorrentTimers.Upload;
        var seen = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10;
        foreach (var item in new[] { torrent, sibling })
        {
            PersistedTorrentTimers.Observe(_db, item, kind, "fixture", seen, seen, 60).Should().NotBeNull();
            PersistedTorrentTimers.Observe(_db, item, PersistedTorrentTimers.Download, "fixture", seen, seen, 60).Should().NotBeNull();
        }
        using var cancellation = new CancellationTokenSource();
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { InspectionBudget = failure == "budget" ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(55) };
        if (failure == "properties")
        {
            torrent.IsPrivate = null;
            _client.Setup(c => c.GetTorrentPropertiesAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("fixture property read failure"));
        }
        else if (failure == "missing-trackers")
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync((List<TorrentTracker>)null!);
        else if (failure == "budget")
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .Returns(async (string _, CancellationToken ct) => { await Task.Delay(Timeout.Infinite, ct); return []; });
        else if (failure == "shutdown")
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .Returns((string _, CancellationToken ct) => { cancellation.Cancel(); return Task.FromCanceled<List<TorrentTracker>>(ct); });
        else
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("fixture tracker read failure"));
        if (failure == "shutdown")
            await FluentActions.Awaiting(() => Inspect(automation, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();
        else await Inspect(automation, cancellation.Token);
        var rows = _db.TorrentTimers.AsNoTracking().ToList();
        rows.Single(r => r.Hash == "SIBLING" && r.Kind == kind).StartedAtUtc.Should().Be(seen);
        rows.Single(r => r.Hash == "AFFECTED" && r.Kind == kind).StartedAtUtc.Should().Be(reset ? 0 : seen);
        rows.Where(r => r.Kind == PersistedTorrentTimers.Download).Should().HaveCount(2).And.OnlyContain(r => r.StartedAtUtc == seen);
        if (reset)
        {
            PersistedTorrentTimers.Observe(_db, torrent, kind, "fixture", seen, seen, 60).Should().BeNull();
            var fresh = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1;
            PersistedTorrentTimers.Observe(_db, torrent, kind, "fixture", fresh, seen, 60)!
                .StartedAtUtc.Should().Be(fresh);
        }
    }

    [Fact]
    public async Task ProtectionInspection_PersistsCompletedSnapshotsBeforeSlowFetchEnds()
    {
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 } }];
        var fast = AddTorrent("fast"); fast.IsPrivate = true; fast.State = "uploading";
        var slow = AddTorrent("slow", "other.mkv"); slow.IsPrivate = true; slow.State = "uploading";
        _client.Setup(c => c.GetTorrentTrackersAsync(fast.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        _client.Setup(c => c.GetTorrentTrackersAsync(slow.Hash, It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) => { await Task.Delay(Timeout.Infinite, ct); return new List<TorrentTracker>(); });
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var inspection = Inspect(automation, cancellation.Token);
        var decisions = (System.Collections.Concurrent.ConcurrentDictionary<string, List<ProtectionDecision>>)typeof(TorrentAutomationService)
            .GetField("_protection", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(automation)!;
        try
        {
            while (!decisions.Values.SelectMany(d => d).Any(d => d.TorrentHash == fast.Hash)) await Task.Delay(10, cancellation.Token);
            inspection.IsCompleted.Should().BeFalse();
            decisions.Values.SelectMany(d => d).Should().Contain(d => d.TorrentHash == fast.Hash && d.State == "protected");
        }
        finally
        {
            await cancellation.CancelAsync();
            await FluentActions.Awaiting(() => inspection).Should().ThrowAsync<OperationCanceledException>();
        }
    }

    [Fact]
    public async Task PartialStartupInspectionDoesNotResolveAnUnobservedTrackerIssue()
    {
        var first = AddTorrent("first");
        var pending = AddTorrent("pending", "pending.mkv");
        pending.IsPrivate = true;
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 } }];
        _client.Setup(c => c.GetTorrentTrackersAsync(first.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _client.Setup(c => c.GetTorrentTrackersAsync(pending.Hash, It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) => { await Task.Delay(Timeout.Infinite, ct); return new List<TorrentTracker>(); });
        using var automation = new TorrentAutomationService(_config, _registry.Object,
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { InspectionBudget = TimeSpan.FromMilliseconds(500) };
        await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter,
            _config, NullLogger<OperationalIssueMonitor>.Instance);
        const string code = "automation.tracker-registration";
        await reporter.ReportAsync(new(code, "automation", "Registration rejected", "", "",
            ClientInstance: "one", SubjectType: "tracker", SubjectId: "tracker.example",
            Evidence: new IssueEvidence(AffectedTorrents: 1, TorrentHashes: [pending.Hash])));

        await Inspect(automation, default);
        automation.GetStatus().Protection.Should().ContainSingle();
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().BeNull();

        _client.Setup(c => c.GetTorrentTrackersAsync(pending.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        automation.InspectionBudget = TimeSpan.FromSeconds(5);
        await Inspect(automation, default);
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(MaintenanceOperation.ErrorRecovery, "readded")]
    [InlineData(MaintenanceOperation.ErrorRecovery, "category")]
    [InlineData(MaintenanceOperation.ErrorRecovery, "endpoint")]
    [InlineData(MaintenanceOperation.ErrorRecovery, "unchanged")]
    [InlineData(MaintenanceOperation.RepairPaused, "readded")]
    [InlineData(MaintenanceOperation.RepairPaused, "category")]
    [InlineData(MaintenanceOperation.RepairPaused, "ignored")]
    [InlineData(MaintenanceOperation.RepairPaused, "unchanged")]
    public async Task RecheckPreviewCannotAuthorizeChangedTorrent(MaintenanceOperation operation, string change)
    {
        var torrent = AddTorrent();
        torrent.State = operation == MaintenanceOperation.ErrorRecovery ? "error" : "pausedDL";
        torrent.Progress = 0.5;
        ClientConfig.ManagedCategories = ["movies", "other-category"];
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        ClientConfig.Maintenance.Repair.Enabled = true;
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var plan = await Preview(operation);
        plan.Actions.Should().ContainSingle().Which.Kind.Should().Be(MaintenanceActionKind.Recheck);
        switch (change)
        {
            case "readded": torrent.AddedOn++; break;
            case "category": torrent.Category = "other-category"; break;
            case "endpoint": torrent.EndpointBinding = "new-endpoint"; break;
            case "ignored": torrent.Tags = TorrentTags.Ignored; break;
        }
        var run = await Apply(plan);
        run.Applied.Should().Be(change == "unchanged" ? 1 : 0);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()),
            change == "unchanged" ? Times.Once() : Times.Never());
        if (change != "unchanged") MaintenanceRecovery.Read(_db, torrent, operation.ToString()).Stage.Should().Be("new");
    }

    [Fact]
    public async Task PausedRepair_OverBudgetSkipsInventory()
    {
        var torrent = AddTorrent(); torrent.State = "pausedDL"; torrent.Progress = 0.5;
        ClientConfig.Maintenance.Repair.Enabled = true;
        ClientConfig.Maintenance.ErrorRecovery.MaxPerRun = 0;
        var plan = await Preview(MaintenanceOperation.RepairPaused);
        plan.Actions.Should().ContainSingle().Which.Kind.Should().Be(MaintenanceActionKind.Recheck);
        _client.Invocations.Clear();

        var run = await Apply(plan);

        run.SkippedReasons.Should().ContainSingle().Which.Should().Contain("Per-run new recheck limit reached");
        _client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task PausedRepair_CompletionReleasesClaimAndHealthyResetAllowsLaterRepair()
    {
        var torrent = AddTorrent(); torrent.State = "pausedDL"; torrent.Progress = 0.5;
        ClientConfig.Maintenance.Repair.Enabled = true;
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await Apply(await Preview(MaintenanceOperation.RepairPaused))).Applied.Should().Be(1);
        async Task ObserveAfterRestart()
        {
            using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
            await Inspect(automation, default);
        }
        torrent.State = "checkingDL";
        await ObserveAfterRestart();
        MaintenanceRecovery.Read(_db, torrent, "RepairPaused").Stage.Should().Be("checking");
        torrent.State = "pausedDL";
        await ObserveAfterRestart();
        var state = MaintenanceRecovery.Read(_db, torrent, "RepairPaused");
        state.Stage.Should().Be("checked"); state.CompletedAt.Should().NotBeNull();
        var other = AddTorrent("other", "other.mkv"); other.State = "error";
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        (await MaintenanceRecovery.RequestAsync(_db, _config, _registry.Object, _client.Object, other, "ErrorRecovery", new(), default)).Should().BeTrue();
        state.HealthySince = DateTimeOffset.UtcNow.AddMinutes(-ClientConfig.Maintenance.ErrorRecovery.HealthyResetMinutes - 1);
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:RepairPaused"), state);
        await ObserveAfterRestart();
        MaintenanceRecovery.Read(_db, torrent, "RepairPaused").Stage.Should().Be("new");
    }

    [Fact]
    public async Task ProtectionInspection_RetainsAllPoliciesForTheSameTracker()
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.State = "uploading";
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 } }];
        _config.ArrInstances["Radarr-Movies"] = new()
        {
            Category = "movies",
            Torrent = new()
            {
                Trackers = [new()
        {
            Uri = "https://tracker.example", Protection = new() { Policy = "custom", MinimumSeedHours = 0, AdditionalSeedHours = 0, AccountingGraceMinutes = 0, AllowClientRatioClearance = true }
        }]
            }
        };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await Inspect(automation, default);
        var status = automation.GetStatus();
        status.Protection.Should().HaveCount(2).And.OnlyContain(d => d.State == "protected").And.Contain(d => d.DeadlineRisk != "none");
        status.Inspections.Single().NextAttempt.Should().BeBefore(DateTimeOffset.UtcNow.AddMinutes(2));
        var next = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>)typeof(TorrentAutomationService)
            .GetField("_nextInspection", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(automation)!;
        next.Clear();
        await Inspect(automation, default);
        automation.GetStatus().Protection.Should().HaveCount(2);
        _client.Verify(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.AtLeast(2));
    }

    private sealed class AdjustableTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("none")]
    [InlineData("category")]
    [InlineData("hnr")]
    [InlineData("ignored")]
    public async Task Recycling_OwnedPausePreservesIdleLimitButRevalidatesOtherChanges(string change)
    {
        var torrent = AddTorrent(); torrent.State = "stalledUP"; torrent.SeedingTime = 0; torrent.Uploaded = 0;
        ClientConfig.CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60, StalledDelay = 0 };
        var time = new AdjustableTimeProvider { Now = DateTimeOffset.UtcNow.AddSeconds(-61) };
        torrent.ObservedAtUnixSeconds = time.Now.ToUnixTimeSeconds();
        var idle = new StalledUploadTracker(time);
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object, idle);
        using var services = new ServiceCollection().AddSingleton(_db).AddScoped<ISeedingService>(_ => seeding).BuildServiceProvider();
        var deletion = new SafeDeletionService(_registry.Object, _inventory, new PathMappingService(), _config, NullLogger<SafeDeletionService>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        (await seeding.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
        time.Now = DateTimeOffset.UtcNow.AddSeconds(5);
        torrent.ObservedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        (await seeding.ShouldRemoveTorrentAsync(torrent)).Should().BeTrue();
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            torrent.State = "pausedUP";
            if (change == "category") torrent.Category = "changed";
            if (change == "hnr") torrent.IsPrivate = true;
            if (change == "ignored") torrent.Tags = "qBitrr-ignored";
            return true;
        });
        var result = await deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());
        result.Success.Should().Be(change == "none", result.Error);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().Be(change != "none");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), change == "none" ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("added")]
    [InlineData("completion")]
    [InlineData("counter")]
    [InlineData("clock-backward")]
    [InlineData("clock-forward")]
    public async Task FinalRemovalBoundary_RejectsPersistedClearanceFromBeforeAReset(string change)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.SeedingTime = 200000; torrent.CompletionOn = 1;
        var protection = new ProtectionOverrideConfig { CompletionMode = "time", FulfillmentHours = 168 };
        var policy = protection.Resolve();
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = protection }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var fingerprint = "protection-v2:" + JsonConvert.SerializeObject(policy);
        var policyId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fingerprint)));
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "protection:tracker.example:" + policyId), new ProtectionObservation
        {
            AddedOn = torrent.AddedOn,
            CompletionOn = torrent.CompletionOn,
            ClientSeedSeconds = torrent.SeedingTime,
            SeedSeconds = torrent.SeedingTime,
            EligibleSince = _hnrClock.Now.AddHours(-2),
            LastObserved = _hnrClock.Now,
            PolicyFingerprint = fingerprint
        });
        (await _seeding.CanDeleteTorrentAsync(torrent, "test")).Should().BeTrue();
        if (change == "added") torrent.AddedOn++;
        if (change == "completion") torrent.CompletionOn++;
        if (change == "counter") torrent.SeedingTime--;
        if (change == "clock-backward") _hnrClock.Now = _hnrClock.Now.AddSeconds(-1);
        if (change == "clock-forward") _hnrClock.Now = _hnrClock.Now.AddMinutes(4);
        var result = await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());
        result.Success.Should().BeFalse(); File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovalWaitsForFreshTrackerGraceAfterAnOutage(bool recycle)
    {
        var torrent = AddTorrent();
        torrent.IsPrivate = true;
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        ClientConfig.Trackers = [new()
        {
            Uri = "https://owned-fixture.invalid",
            Protection = new()
            {
                Enabled = true,
                CompletionMode = "ratio",
                MinimumRatio = 1,
                AllowClientRatioClearance = true,
                AccountingGraceMinutes = 2
            }
        }];
        List<TorrentTracker> healthy = [new() { Url = "https://owned-fixture.invalid/announce", Status = 2 }];
        List<TorrentTracker> offline = [new() { Url = healthy[0].Url, Status = 4, Msg = "Fixture tracker offline" }];
        var observed = healthy;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => observed);
        var original = Path.Combine(_root, "movie.mkv");
        void Observe(int seconds, List<TorrentTracker> trackers)
        {
            _hnrClock.Now = _hnrClock.Now.AddSeconds(seconds);
            observed = trackers;
            _seeding.GetProtectionDecisions(torrent, observed, observe: true);
        }
        async Task<SafeDeletionResult> Remove() =>
            await _deletion.RemoveMaintenanceTorrentAsync("one", torrent.Hash, true, await _inventory.BuildAsync());
        async Task AssertHeld()
        {
            var result = await Remove();
            result.Success.Should().BeFalse(result.Error);
            result.RemovalDecision!.Blockers.Should().Contain(b => b.Code.StartsWith("hnr.", StringComparison.Ordinal));
            File.ReadAllText(original).Should().Be("data");
            _deletion.InspectRecycleEntries("one").Should().BeEmpty();
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        Observe(0, healthy);
        Observe(120, healthy);
        (await _seeding.CanDeleteTorrentAsync(torrent, "fixture before outage")).Should().BeTrue();
        Observe(1, offline);
        await AssertHeld();
        Observe(1, healthy);
        await AssertHeld();
        Observe(119, healthy);
        await AssertHeld();
        Observe(1, healthy);

        var accepted = await Remove();
        accepted.Success.Should().BeTrue(accepted.Error);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(hashes => hashes.SequenceEqual(new[] { torrent.Hash })),
            !recycle, It.IsAny<CancellationToken>()), Times.Once);
        if (!recycle)
        {
            File.ReadAllText(original).Should().Be("data", "the native client's content removal is mocked");
            _deletion.InspectRecycleEntries("one").Should().BeEmpty();
            return;
        }
        File.Exists(original).Should().BeFalse();
        var entry = _deletion.InspectRecycleEntries("one").Should().ContainSingle().Subject;
        entry.State.Should().Be("committed");
        File.ReadAllText(entry.Destination).Should().Be("data");
    }

    [Theory]
    [InlineData(MaintenanceOperation.ErrorRecovery, 1)]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, 0)]
    public async Task UnregisteredGraceDoesNotDelayOrdinaryErrorRecovery(MaintenanceOperation operation, int expected)
    {
        var torrent = AddTorrent(); torrent.State = "error"; torrent.AddedOn = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeSeconds();
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        ClientConfig.Maintenance.Unregistered.Enabled = operation == MaintenanceOperation.UnregisteredCleanup;
        ClientConfig.Maintenance.Unregistered.GraceMinutes = 1440;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Msg = "unregistered torrent" }]);
        (await Preview(operation)).Actions.Should().HaveCount(expected);
    }

    [Fact]
    public async Task RegistrationCleanupSharesTheBudgetAcrossAnnounceUrlsOnTheSameHost()
    {
        var maintenance = ClientConfig.Maintenance;
        maintenance.Unregistered.Enabled = true;
        maintenance.Unregistered.MaxPerTrackerPerRun = 1;
        maintenance.ErrorRecovery.MaxPerRun = 0;
        maintenance.RecycleBin.MaxTorrentMovesPerRun = 0;
        foreach (var hash in new[] { "first", "second" })
            await ObserveSustainedRegistrationRejection(AddTorrent(hash, hash + ".mkv"), "https://tracker.example/announce/" + hash);
        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        plan.Actions.Should().ContainSingle().Which.Kind.Should().Be(MaintenanceActionKind.RemoveUnregisteredEntry);
    }

    [Fact]
    public async Task ProtectionInspectionRunsWithCleanupAndRecoveryDisabled()
    {
        ClientConfig.Maintenance.Enabled = false; ClientConfig.Maintenance.ErrorRecovery.Enabled = false;
        ClientConfig.Trackers = [new() { Uri = "https://tracker.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 } }];
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.State = "uploading";
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2, Msg = "" }]);
        var inspected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.Acknowledge("torrent-protection", It.IsAny<long>(), It.IsAny<string?>()))
            .Callback(() => inspected.TrySetResult(true));
        using var automation = new TorrentAutomationService(_config, _registry.Object, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance, reloader.Object);
        await automation.StartAsync(default);
        try
        {
            // The fixture shares a DbContext; read status only after the background inspection completes.
            await inspected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            automation.GetStatus().Inspections.Single().LastSucceededAt.Should().NotBeNull();
            automation.GetStatus().Protection.Should().Contain(p => p.TorrentHash == torrent.Hash && p.State == "protected");
        }
        finally { await automation.StopAsync(default); }
    }

    [Theory]
    [InlineData("maintenance.preview.orphan-prerequisite")]
    [InlineData("maintenance.preview.local-inspection-failed")]
    public async Task ZeroOrphanFileLimitCannotVerifyPriorInspectionFailure(string code)
    {
        var settings = ClientConfig.Maintenance; settings.Orphans.Enabled = true; settings.Orphans.MaxFilesPerRun = 0;
        var file = Path.Combine(_root, "retained.bin"); File.WriteAllText(file, "keep");
        var cursorKey = MaintenancePersistence.Key("one", "", "cursor:OrphanScan");
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({cursorKey}, {"null"})");
        using var reporter = new OperationalIssueReporter(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new(code, "automation", "Older orphan inspection failure", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "OrphanScan"));
        await using var coordinatorServices = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
            .AddScoped<ISeedingService>(_ => _seeding).BuildServiceProvider();
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, coordinatorServices.GetRequiredService<IServiceScopeFactory>());
        await using var monitorServices = new ServiceCollection().AddSingleton(_db).AddSingleton<IMaintenanceCoordinator>(maintenance)
            .AddSingleton<ITorrentInventoryService>(_inventory).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(monitorServices.GetRequiredService<IServiceScopeFactory>(), reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        var plan = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.OrphanScan] });
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().BeNull();
        plan.Actions.Should().BeEmpty(); plan.InspectionCursors.Should().BeEmpty();
        var result = plan.OperationResults.Should().ContainSingle().Which;
        result.State.Should().Be("ready"); result.Reason.Should().Be("Orphan action budget is zero.");
        MaintenancePersistence.ReadRaw(_db, cursorKey).Should().Be("null");
        (await maintenance.ApplyOnceAsync(plan.PlanId)).Applied.Should().Be(0);
        await monitor.RecheckPreviewIssuesAsync(DateTime.UtcNow.AddSeconds(1), default);
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code)).ResolvedAt.Should().BeNull();
        _client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        await reporter.ReportAsync(new("maintenance.preview.local-inspection-failed", "automation", "Healthy sibling warning", "", "",
            ClientInstance: "one", SubjectType: "preview", SubjectId: "PrivateTagging"));
        settings.Operations["PrivateTagging"] = new() { Enabled = true };
        await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.OrphanScan, MaintenanceOperation.PrivateTagging] });
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "maintenance.preview.local-inspection-failed" && i.SubjectId == "PrivateTagging"))
            .ResolvedAt.Should().NotBeNull();
        settings.Orphans.MaxFilesPerRun = 10;
        settings.Orphans.MinimumAgeMinutes = 0;
        settings.Operations["OrphanScan"] = new() { Enabled = true, MaxActionsPerRun = 0 };
        MaintenancePersistence.Write(_db, cursorKey, new ScanCursor());
        var recovered = await maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.OrphanScan] });
        recovered.Actions.Should().BeEmpty(); recovered.OperationResults.Should().ContainSingle().Which.Examined.Should().BeGreaterThan(0);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code && i.SubjectId == "OrphanScan")).ResolvedAt.Should().NotBeNull();
        File.ReadAllText(file).Should().Be("keep");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ZeroOrphanBudgetDoesNotScanOrQueryOwners()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true; ClientConfig.Maintenance.Orphans.MaxFilesPerRun = 0;
        var plan = await Preview(MaintenanceOperation.OrphanScan);
        plan.Actions.Should().BeEmpty(); plan.OperationResults.Single().State.Should().Be("ready");
        _client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PendingRecycleSourcesAreNotOrphanCandidates()
    {
        ClientConfig.Maintenance.Orphans.Enabled = true; ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var source = Path.Combine(_root, "restore-needed"); File.WriteAllText(source, "keep");
        var destination = Path.Combine(_root, ".recycle", "one", "pending");
        var key = RecycleLedger.Key("one", destination);
        MaintenancePersistence.Write(_db, key, new RecycleEntry(key, "one", source, destination, DateTimeOffset.UtcNow, "needs-recovery"));
        (await Preview(MaintenanceOperation.OrphanScan)).Actions.Should().BeEmpty();
        File.Exists(source).Should().BeTrue();
    }

    [Fact]
    public void ArrProtectionFollowsSubcategoryOwnership()
    {
        ClientConfig.MatchSubcategories = true;
        _config.ArrInstances["Radarr-Movies"] = new() { Category = "movies", Torrent = new() { Trackers = [new() { Uri = "https://tracker.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 } }] } };
        var torrent = AddTorrent(); torrent.Category = "movies/4k"; torrent.IsPrivate = true;
        _seeding.GetProtectionDecisions(torrent, [new() { Url = "https://tracker.example/announce", Status = 2, Msg = "" }])
            .Should().Contain(d => d.State == "protected");
    }

    [Theory]
    [InlineData(true, "automatic", "10 * * * *", "20 * * * *")]
    [InlineData(true, "automatic", "", "")]
    [InlineData(true, "manual", "10 * * * *", "20 * * * *")]
    [InlineData(false, "automatic", "10 * * * *", "20 * * * *")]
    public void NextScheduledRunReflectsTheEarliestAuthorizedTool(
        bool maintenanceEnabled, string mode, string privateSchedule, string trackerSchedule)
    {
        ClientConfig.Maintenance.Enabled = maintenanceEnabled;
        ClientConfig.Maintenance.Schedule = "59 * * * *";
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "schedule-fixture";
        ClientConfig.Maintenance.Operations["PrivateTagging"] = new() { Enabled = true, ExecutionMode = mode, Schedule = privateSchedule };
        ClientConfig.Maintenance.Operations["TrackerErrorTagging"] = new() { Enabled = true, ExecutionMode = mode, Schedule = trackerSchedule };

        var status = _maintenance.GetStatus();
        status.NextScheduledRun.Should().ContainKey("one");
        var upcoming = status.Operations.Where(o => o.ClientInstanceId == "one" && o.NextRun != null)
            .Select(o => DateTimeOffset.Parse(o.NextRun!, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (maintenanceEnabled && mode == "automatic")
        {
            upcoming.Should().HaveCount(2);
            var expected = upcoming.Min();
            DateTimeOffset.Parse(status.NextScheduledRun["one"]!, System.Globalization.CultureInfo.InvariantCulture)
                .Should().Be(expected);
            if (string.IsNullOrEmpty(privateSchedule)) expected.Minute.Should().Be(59);
            else expected.Minute.Should().BeOneOf(10, 20);
        }
        else
        {
            upcoming.Should().BeEmpty();
            status.NextScheduledRun["one"].Should().BeNull();
        }
        _maintenance.GetHistory().Should().BeEmpty();
        _client.VerifyNoOtherCalls();
    }

    [Fact]
    public void NextScheduledRunDoesNotOfferMinutesBeforeSavedClaim()
    {
        ClientConfig.Maintenance.Enabled = true;
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "schedule-fixture";
        ClientConfig.Maintenance.Operations["PrivateTagging"] = new()
        {
            Enabled = true,
            ExecutionMode = "automatic",
            Schedule = "* * * * *"
        };
        var claim = DateTimeOffset.UtcNow.AddMinutes(10);
        claim = new DateTimeOffset(claim.Year, claim.Month, claim.Day, claim.Hour, claim.Minute, 0, TimeSpan.Zero);
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", "PrivateTagging", "scheduled-minute"),
            new ScanCursor { Position = claim.ToString("O") });

        var status = _maintenance.GetStatus();
        status.Operations.Should().ContainSingle(o => o.ClientInstanceId == "one" && o.Operation == MaintenanceOperation.PrivateTagging)
            .Which.NextRun.Should().Be(claim.AddMinutes(1).ToString("O"));
        status.NextScheduledRun["one"].Should().Be(claim.AddMinutes(1).ToString("O"));
    }

    [Fact]
    public async Task ScheduledAdmissionIsFairAcrossOccurrencesAndReportsCapacitySkips()
    {
        foreach (var id in new[] { "slow", "peer", "overflow" })
            _config.TorrentClients[id] = new()
            {
                Host = id,
                Maintenance = new()
                {
                    Enabled = true,
                    Operations = new()
                    {
                        ["PrivateTagging"] = new() { Enabled = true, ExecutionMode = "automatic", Schedule = "* * * * *" }
                    },
                    AutomaticManagement = new() { PrivateTag = "schedule-fixture" }
                }
            };
        ClientConfig.Maintenance.Enabled = false;
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "scheduled.db")};Pooling=False").Options;
        using (var seed = new TorrentarrDbContext(options)) seed.Database.EnsureCreated();
        using var services = new ServiceCollection()
            .AddScoped(_ => new TorrentarrDbContext(options)).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var enteredSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredPeer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failPeer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Mock<ITorrentInventoryService>();
        var attempts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        source.Setup(s => s.CollectAsync(It.IsAny<IReadOnlyDictionary<string, InventoryRequirements>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Returns(async (IReadOnlyDictionary<string, InventoryRequirements> jobs, CancellationToken ct, string? _) =>
            {
                var id = jobs.Keys.Single();
                var attempt = attempts.AddOrUpdate(id, 1, (_, old) => old + 1);
                if (id == "slow")
                {
                    enteredSlow.TrySetResult();
                    await releaseSlow.Task.WaitAsync(ct);
                }
                if (id == "peer" && attempt == 1)
                {
                    enteredPeer.TrySetResult();
                    await failPeer.Task.WaitAsync(ct);
                    throw new IOException("fixture peer failed");
                }
                var inventory = new TorrentInventory();
                inventory.InspectedClients.Add(id);
                return inventory;
            });
        using var scheduled = new MaintenanceCoordinator(_config, _registry.Object, source.Object, new PathMappingService(),
            Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var minute = new DateTimeOffset(2026, 12, 16, 3, 15, 0, TimeSpan.Zero);
        var firstOccurrence = scheduled.RunDueAsync(minute, deadline.Token);
        try
        {
            await Task.WhenAll(enteredSlow.Task, enteredPeer.Task).WaitAsync(deadline.Token);
            scheduled.GetHistory().Should().ContainSingle(run => run.ClientInstanceIds.Contains("overflow") && run.Result == "skipped"
                && run.SkippedReasons.Any(reason => reason.Contains("capacity")));
            failPeer.SetResult();
            while (!scheduled.GetHistory().Any(run => run.ClientInstanceIds.Contains("peer") && run.Result == "failed"))
                await Task.Delay(20, deadline.Token);
            attempts["slow"].Should().Be(1);
            attempts["peer"].Should().Be(1);

            // Replaying the admitted/skipped minute in another coordinator must never run the claim again.
            using var restarted = new MaintenanceCoordinator(_config, _registry.Object, source.Object, new PathMappingService(),
                Mock.Of<IHardlinkInspector>(), _deletion, NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
            await restarted.RunDueAsync(minute, deadline.Token);
            attempts["slow"].Should().Be(1);
            attempts["peer"].Should().Be(1);
            attempts.Should().NotContainKey("overflow");

            releaseSlow.TrySetResult();
            await firstOccurrence.WaitAsync(deadline.Token);
            await scheduled.RunDueAsync(minute.AddMinutes(1), deadline.Token);
            attempts["overflow"].Should().Be(1);
            attempts["slow"].Should().Be(2);
            attempts["peer"].Should().Be(1);

            await scheduled.RunDueAsync(minute.AddMinutes(2), deadline.Token);
            attempts["overflow"].Should().Be(2);
            attempts["peer"].Should().Be(2);
            attempts["slow"].Should().Be(2);
        }
        finally
        {
            failPeer.TrySetResult();
            releaseSlow.TrySetResult();
            await firstOccurrence.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduledCursorWriteFailureRecordsOneTerminalRun(bool hasOrphan)
    {
        ClientConfig.Maintenance.Operations["OrphanScan"] = new() { Enabled = true, ExecutionMode = "automatic", Schedule = "15 3 * * *" };
        ClientConfig.Maintenance.Operations["RecycleRetention"] = new() { Enabled = false };
        ClientConfig.Maintenance.Orphans.Enabled = true;
        ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var source = Path.Combine(_root, "cursor-failure-orphan");
        if (hasOrphan) File.WriteAllText(source, "data");
        _db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_orphan_cursor BEFORE INSERT ON torrentarr_maintenance_state
            WHEN NEW.Key = 'ONE||cursor:OrphanScan'
            BEGIN SELECT RAISE(ABORT, 'fixture private details'); END;
            """);
        var day = new DateTimeOffset(2026, 12, 16, 3, 15, 0, TimeSpan.Zero);
        await _maintenance.RunDueAsync(day);
        var run = _maintenance.GetHistory().Should().ContainSingle().Subject;
        run.Result.Should().Be(hasOrphan ? "partial" : "failed");
        run.Trigger.Should().Be("scheduled");
        run.CompletedAt.Should().NotBeNull();
        run.Applied.Should().Be(hasOrphan ? 1 : 0);
        run.BytesMoved.Should().Be(hasOrphan ? 4 : 0);
        run.Failed.Should().Be(0);
        run.Errors.Should().ContainSingle().Which.Should().Contain("Maintenance run did not finish").And.NotContain("fixture private details");
        File.Exists(source).Should().BeFalse();
        if (hasOrphan)
            File.ReadAllText(_deletion.InspectRecycleEntries("one").Should().ContainSingle().Subject.Destination).Should().Be("data");
        _maintenance.GetStatus().Running.Should().BeFalse();
        using var restarted = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(), Mock.Of<IHardlinkInspector>(),
            _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        await restarted.RunDueAsync(day);
        restarted.GetHistory().Should().ContainSingle().Which.RunId.Should().Be(run.RunId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledClaimRecoveryRequiresEverySelectedOperation(bool sharedFailure)
    {
        foreach (var op in Enum.GetValues<MaintenanceOperation>())
            ClientConfig.Maintenance.Operations[op.ToString()] = new() { Enabled = false };
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "schedule-fixture";
        ClientConfig.Maintenance.Operations["PrivateTagging"] = new() { Enabled = true, ExecutionMode = "automatic", Schedule = "15,17 3 * * *" };
        ClientConfig.Maintenance.Operations["AutomaticManagement"] = new()
        {
            Enabled = true,
            ExecutionMode = "automatic",
            Schedule = sharedFailure ? "15,16 3 * * *" : "16 3 * * *"
        };
        var cursor = MaintenancePersistence.Key("one", MaintenanceOperation.PrivateTagging.ToString(), "scheduled-minute");
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({cursor}, {"invalid JSON"})");
        await using var monitorServices = new ServiceCollection().AddSingleton(_db)
            .AddSingleton<IMaintenanceCoordinator>(_maintenance).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(monitorServices.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, new());
        using var monitor = new OperationalIssueMonitor(monitorServices.GetRequiredService<IServiceScopeFactory>(),
            reporter, new(), NullLogger<OperationalIssueMonitor>.Instance);
        var day = new DateTimeOffset(2026, 12, 16, 3, 15, 0, TimeSpan.Zero);

        await _maintenance.RunDueAsync(day);
        var failure = _maintenance.GetHistory().Should().ContainSingle().Subject;
        failure.Errors.Should().ContainSingle().Which.Should().Be(MaintenanceCoordinator.ScheduleClaimSaveError);
        failure.OperationResults.Should().HaveCount(sharedFailure ? 2 : 1);
        await monitor.InspectAsync(default);
        var subject = _db.OperationalIssues.AsNoTracking().Single(i => i.Code == "maintenance.run").SubjectId;
        MaintenancePersistence.ReadRaw(_db, MaintenancePersistence.Key("one", MaintenanceOperation.AutomaticManagement.ToString(), "scheduled-minute")).Should().BeNull();
        await _maintenance.RunDueAsync(day.AddMinutes(1));
        _maintenance.GetHistory().Should().Contain(run => run.Result == "success"
            && run.OperationResults.Any(r => r.Operation == MaintenanceOperation.AutomaticManagement));
        await monitor.InspectAsync(default);
        _db.OperationalIssues.AsNoTracking().Single(i => i.SubjectId == subject).ResolvedAt.Should().BeNull();
        MaintenancePersistence.ReadRaw(_db, cursor).Should().Be("invalid JSON");
        subject.Should().StartWith("claim:");

        await MaintenancePersistence.DeleteAsync(_db, cursor, default);
        await _maintenance.RunDueAsync(day.AddMinutes(2));
        _maintenance.GetHistory().Should().Contain(run => run.Result == "success"
            && run.OperationResults.Any(r => r.Operation == MaintenanceOperation.PrivateTagging));
        await monitor.InspectAsync(default);
        _db.OperationalIssues.AsNoTracking().Single(i => i.SubjectId == subject).ResolvedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task DailyCleanupClaimsOnceAcrossRestart_AndDoesNotCatchUpMissedRuns()
    {
        ClientConfig.Maintenance.Enabled = true; ClientConfig.Maintenance.Operations["OrphanScan"] = new() { Enabled = true, ExecutionMode = "automatic", Schedule = "15 3 * * *" }; ClientConfig.Maintenance.Operations["RecycleRetention"] = new() { Enabled = false }; ClientConfig.Maintenance.Orphans.Enabled = true; ClientConfig.Maintenance.Orphans.MinimumAgeMinutes = 0;
        var source = Path.Combine(_root, "daily-orphan"); File.WriteAllText(source, "data");
        var day = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(3).AddMinutes(15), TimeSpan.Zero);
        await _maintenance.RunDueAsync(day, expectedRevision: _config.Revision + 1);
        File.Exists(source).Should().BeTrue(); _maintenance.GetHistory().Should().BeEmpty();
        await _maintenance.RunDueAsync(day.AddMinutes(1));
        File.Exists(source).Should().BeTrue(); _maintenance.GetHistory().Should().BeEmpty();
        await _maintenance.RunDueAsync(day);
        File.Exists(source).Should().BeFalse(); _maintenance.GetHistory().Single().Trigger.Should().Be("scheduled");
        using var restarted = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(), Mock.Of<IHardlinkInspector>(),
            _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        await restarted.RunDueAsync(day);
        restarted.GetHistory().Should().ContainSingle();
    }

    [Fact]
    public async Task ScheduledMaintenanceDoesNotReplayEarlierMinutesAfterClockRollback()
    {
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "schedule-fixture";
        ClientConfig.Maintenance.Operations["PrivateTagging"] = new() { Enabled = true, ExecutionMode = "automatic", Schedule = "* * * * *" };
        var firstMinute = new DateTimeOffset(2026, 12, 16, 3, 15, 0, TimeSpan.Zero);
        await _maintenance.RunDueAsync(firstMinute);
        await _maintenance.RunDueAsync(firstMinute.AddMinutes(1));

        var torrent = AddTorrent("new", "new.mkv");
        torrent.IsPrivate = true;
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var restarted = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(), Mock.Of<IHardlinkInspector>(),
            _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());

        await restarted.RunDueAsync(firstMinute);
        await restarted.RunDueAsync(firstMinute.AddMinutes(1));
        restarted.GetHistory().Should().HaveCount(2);
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());

        await restarted.RunDueAsync(firstMinute.AddMinutes(2));
        await restarted.RunDueAsync(firstMinute.AddMinutes(2));
        restarted.GetHistory().Should().HaveCount(3);
        _client.Verify(c => c.AddTagsAsync(It.Is<List<string>>(hashes => hashes.SequenceEqual(new[] { "new" })),
            It.Is<List<string>>(tags => tags.SequenceEqual(new[] { "schedule-fixture" })), It.IsAny<CancellationToken>()), Times.Once());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task RecoveryBlocksRemoval_WithoutInventingTrackerObligations()
    {
        ClientConfig.CategorySeeding.RemoveTorrent = 1; ClientConfig.CategorySeeding.MaxUploadRatio = 1;
        var torrent = AddTorrent();
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "recovery:ErrorRecovery"), new RecoveryIncident { AddedOn = torrent.AddedOn, Attempts = 1, Stage = "unconfirmed" });
        (await _seeding.ShouldRemoveTorrentAsync(torrent)).Should().BeFalse();
        (await _seeding.HnrAllowsDeleteAsync(torrent, "routine pause")).Should().BeTrue();
    }

    [Theory]
    [InlineData(MaintenanceOperation.OrphanScan)]
    [InlineData(MaintenanceOperation.HardlinkAudit)]
    [InlineData(MaintenanceOperation.UnregisteredCleanup)]
    [InlineData(MaintenanceOperation.CategoryReconcile)]
    [InlineData(MaintenanceOperation.AutomaticManagement)]
    [InlineData(MaintenanceOperation.PrivateTagging)]
    [InlineData(MaintenanceOperation.TrackerErrorTagging)]
    [InlineData(MaintenanceOperation.RepairPaused)]
    [InlineData(MaintenanceOperation.ErrorRecovery)]
    [InlineData(MaintenanceOperation.RecycleRetention)]
    public async Task EveryRestoredToolReachesItsPlanner(MaintenanceOperation operation)
    {
        ClientConfig.Maintenance.Operations[operation.ToString()] = new() { Enabled = true, ExecutionMode = "manual" };
        var plan = await Preview(operation);
        plan.CriticalErrors.Should().BeEmpty();
        plan.OperationResults.Should().ContainSingle(result => result.Operation == operation && result.State != "disabled");
    }

    [Theory]
    [InlineData(MaintenanceOperation.CategoryReconcile, "tracker-after-claim")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "ratio-after-claim")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "seed-after-claim")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "ratio-after-proof")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "seed-after-proof")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "readded-after-proof")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "registry-after-proof")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "legacy-counter")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "legacy-counter-reset")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "unchanged")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "tracker-after-claim")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "ratio-after-claim")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "seed-after-claim")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "ratio-after-proof")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "seed-after-proof")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "readded-after-proof")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "registry-after-proof")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "unchanged")]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, "tracker-after-claim")]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, "ratio-after-proof")]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, "seed-after-proof")]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, "recovered-after-claim")]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, "active-after-proof")]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, "readded-after-proof")]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, "registry-after-proof")]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, "storage-after-proof")]
    [InlineData(MaintenanceOperation.UnregisteredCleanup, "unchanged")]
    public async Task MaintenanceInterruptionRequiresFreshHnrAfterDurableClaim(MaintenanceOperation operation, string scenario)
    {
        var torrent = AddTorrent(); torrent.AutoManaged = false;
        var park = operation == MaintenanceOperation.UnregisteredCleanup;
        var category = operation == MaintenanceOperation.CategoryReconcile;
        ClientConfig.Maintenance.Operations[operation.ToString()] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.CategoryMappings = [new() { ClientPath = "/downloads", Category = "seed" }];
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        ClientConfig.Maintenance.Unregistered.CompletedOnly = true;
        ClientConfig.Maintenance.Unregistered.ParkIncomplete = true;
        if (park)
        {
            torrent.Progress = .25;
            torrent.AmountLeft = 3;
            torrent.DownloadSpeed = 0;
            torrent.State = "downloading";
        }
        var trackers = new List<TorrentTracker>
        {
            new() { Url = "https://public.example/announce", Status = park ? 4 : 2, Msg = park ? "unregistered torrent" : "" }
        };
        ClientConfig.Trackers = [new() { Uri = "https://protected.example", Protection = new() { Enabled = true, CompletionMode = "time", MinimumSeedHours = 48 } }];
        if (!park && scenario is ("ratio-after-proof" or "seed-after-proof" or "ratio-after-claim" or "seed-after-claim"))
        {
            torrent.IsPrivate = true;
            torrent.State = "uploading";
            torrent.CompletionOn = _hnrClock.Now.AddHours(-2).ToUnixTimeSeconds();
            ClientConfig.Trackers.Add(new()
            {
                Uri = "https://public.example",
                Protection = new()
                {
                    Enabled = true,
                    CompletionMode = scenario.StartsWith("ratio-", StringComparison.Ordinal) ? "ratio" : "time",
                    AllowClientRatioClearance = true,
                    MinimumRatio = 1,
                    MinimumSeedHours = 1.0 / 3600,
                    AdditionalSeedHours = 0,
                    AccountingGraceMinutes = 0
                }
            });
            for (var scan = 0; scan < 3; scan++)
            {
                _seeding.GetProtectionDecisions(torrent, trackers, observe: true);
                _hnrClock.Now = _hnrClock.Now.AddSeconds(1);
                torrent.SeedingTime++;
            }
        }
        var changed = false;
        var postClaimProtectionChecked = false;
        var legacy = scenario.StartsWith("legacy-", StringComparison.Ordinal);
        var nativeSeedTime = torrent.SeedingTime;
        if (legacy)
        {
            torrent.SeedingTime = -1;
            _client.Setup(c => c.GetTorrentPropertiesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
                new TorrentPropertiesRecord { AdditionDate = torrent.AddedOn, IsPrivate = false, SeedingTime = nativeSeedTime });
        }
        TorrentInfo Snapshot()
        {
            if (!changed && scenario is ("ratio-after-claim" or "seed-after-claim") && TorrentStateCommands.PendingCommand(_db, torrent) != null)
            {
                changed = true;
                if (scenario == "ratio-after-claim") torrent.Ratio = .1;
                else torrent.SeedingTime = 0;
            }
            var copy = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
            copy.ClientInstanceId = torrent.ClientInstanceId;
            copy.EndpointBinding = torrent.EndpointBinding;
            return copy;
        }
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot);
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var claimed = TorrentStateCommands.PendingCommand(_db, torrent) != null;
            if (claimed) postClaimProtectionChecked = true;
            if (!changed && claimed)
            {
                changed = true;
                switch (scenario)
                {
                    case "tracker-after-claim":
                        trackers = [.. trackers, new() { Url = "https://protected.example/announce", Status = 4, Msg = "connection timed out" }];
                        break;
                    case "ratio-after-proof": torrent.Ratio = .1; break;
                    case "seed-after-proof": torrent.SeedingTime = 0; break;
                    case "readded-after-proof": torrent.AddedOn++; break;
                    case "registry-after-proof": _registry.Setup(r => r.GetClient("one")).Returns(Mock.Of<ITorrentClient>()); break;
                    case "active-after-proof": torrent.DownloadSpeed = 1; break;
                    case "recovered-after-claim": trackers = [new() { Url = "https://public.example/announce", Status = 2 }]; break;
                    case "storage-after-proof":
                        MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(torrent), new PauseOwnership { Owned = true, AddedOn = torrent.AddedOn, PauseObserved = true });
                        break;
                    case "legacy-counter-reset": nativeSeedTime = 0; break;
                }
            }
            return trackers;
        });
        _client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "seed", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _client.Setup(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var plan = await Preview(operation);
        var kind = park ? MaintenanceActionKind.ParkTorrent : category ? MaintenanceActionKind.SetCategory : MaintenanceActionKind.SetAutomaticManagement;
        plan.Actions.Should().ContainSingle(action => action.Kind == kind && action.BlockedReason == null);
        var result = await Apply(plan);
        var allowed = scenario is "unchanged" or "legacy-counter";
        result.Applied.Should().Be(allowed ? 1 : 0, string.Join("; ", result.SkippedReasons.Concat(result.Errors)));
        changed.Should().BeTrue("the fixture must observe the durable state claim");
        postClaimProtectionChecked.Should().BeTrue("HnR must be rechecked after the durable state claim");
        if (!allowed)
        {
            result.Skipped.Should().Be(1);
            result.Failed.Should().Be(0);
            var command = _db.MaintenanceState.AsNoTracking().Single(row => row.Key == MaintenancePersistence.Key("one", torrent.Hash, "state-command"));
            JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(command.Data)!.Stage.Should().Be("not-dispatched");
        }
        _client.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), allowed && category ? Times.Once() : Times.Never());
        _client.Verify(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), allowed && !park && !category ? Times.Once() : Times.Never());
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), allowed && park ? Times.Once() : Times.Never());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("protected-native-removal", false)]
    [InlineData("new-tracker-protection", false)]
    [InlineData("native-global-after-claim", false)]
    [InlineData("cooldown-after-claim", false)]
    [InlineData("protected-unlimited", true)]
    [InlineData("public-unlimited", true)]
    [InlineData("public-finite-not-reached", true)]
    [InlineData("native-global-unlimited", true)]
    [InlineData("native-changed-after-proof", false)]
    public async Task MaintenanceResumeRechecksNativeAndTrackerEvidenceAfterClaim(string scenario, bool allowed)
    {
        var torrent = AddTorrent();
        torrent.IsPrivate = false;
        torrent.RatioLimit = scenario is "native-global-after-claim" or "native-global-unlimited" ? -2
            : scenario == "protected-native-removal" ? 1 : scenario is "new-tracker-protection" or "public-finite-not-reached" ? 10 : -1;
        torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        torrent.ShareLimitsMode = "MatchAny"; torrent.ShareLimitAction = "RemoveWithContent";
        ClientConfig.Maintenance.Operations["RepairPaused"] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.Repair.Enabled = true; ClientConfig.Maintenance.Repair.ResumeCompleted = true;
        ClientConfig.Trackers = [new() { Uri = "https://protected.example", Protection = new() { Enabled = true, CompletionMode = "time", MinimumSeedHours = 48 } }];
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var copy = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
            copy.ClientInstanceId = torrent.ClientInstanceId; copy.EndpointBinding = torrent.EndpointBinding;
            return copy;
        });
        var observed = false;
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var pending = TorrentStateCommands.PendingCommand(_db, torrent) != null;
            if (pending)
            {
                observed = true;
                if (scenario == "native-changed-after-proof") torrent.RatioLimit = 0;
            }
            var protectedTracker = scenario is "protected-unlimited" or "protected-native-removal" || pending && scenario == "new-tracker-protection";
            return [new TorrentTracker { Url = protectedTracker ? "https://protected.example/announce" : "https://public.example/announce", Status = 2,
                MinAnnounce = pending && scenario == "cooldown-after-claim" ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() : null }];
        });
        _client.Setup(c => c.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, TorrentClientCategory>
        {
            [torrent.Category] = new() { Name = torrent.Category, ShareLimits = new(-2, -1, -1, "MatchAny", "RemoveWithContent") }
        });
        _client.Setup(c => c.GetGlobalShareLimitsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new NativeShareLimits(
            TorrentStateCommands.PendingCommand(_db, torrent) != null && scenario == "native-global-after-claim" ? 0 : -1, -1, -1, "MatchAny", "RemoveWithContent"));
        var plan = await Preview(MaintenanceOperation.RepairPaused);
        plan.Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.Resume && a.BlockedReason == null);
        var result = await Apply(plan);
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
        observed.Should().BeTrue();
        result.Applied.Should().Be(allowed ? 1 : 0);
        if (!allowed) result.Skipped.Should().Be(1);
    }

    [Theory]
    [InlineData(MaintenanceOperation.CategoryReconcile, "readded")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "endpoint")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "category")]
    [InlineData(MaintenanceOperation.CategoryReconcile, "unchanged")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "readded")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "endpoint")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "category")]
    [InlineData(MaintenanceOperation.AutomaticManagement, "unchanged")]
    [InlineData(MaintenanceOperation.RepairPaused, "readded")]
    [InlineData(MaintenanceOperation.RepairPaused, "endpoint")]
    [InlineData(MaintenanceOperation.RepairPaused, "category")]
    [InlineData(MaintenanceOperation.RepairPaused, "unchanged")]
    public async Task MaintenancePreviewCannotAuthorizeChangedOrganizationOrResumeTarget(MaintenanceOperation operation, string change)
    {
        var torrent = AddTorrent();
        torrent.Tags = "";
        torrent.AutoManaged = false;
        torrent.RatioLimit = -1; torrent.SeedingTimeLimit = -1; torrent.InactiveSeedingTimeLimit = -1;
        ClientConfig.ManagedCategories = ["movies", "other"];
        ClientConfig.Maintenance.Operations[operation.ToString()] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.Repair.Enabled = true;
        ClientConfig.Maintenance.Repair.ResumeCompleted = true;
        ClientConfig.Maintenance.CategoryMappings = [new() { ClientPath = "/downloads", Category = "seed" }];
        _client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "seed", It.IsAny<CancellationToken>()))
            .Callback(() => torrent.Category = "seed").ReturnsAsync(true);
        _client.Setup(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()))
            .Callback(() => torrent.AutoManaged = true).ReturnsAsync(true);
        _client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => torrent.State = "uploading").ReturnsAsync(true);
        var expectedKind = operation switch
        {
            MaintenanceOperation.CategoryReconcile => MaintenanceActionKind.SetCategory,
            MaintenanceOperation.AutomaticManagement => MaintenanceActionKind.SetAutomaticManagement,
            _ => MaintenanceActionKind.Resume
        };
        var plan = await Preview(operation);
        plan.Actions.Should().ContainSingle(action => action.Kind == expectedKind && action.BlockedReason == null);
        switch (change)
        {
            case "readded": torrent.AddedOn++; break;
            case "endpoint": torrent.EndpointBinding = "new-endpoint"; break;
            case "category": torrent.Category = "other"; break;
        }
        var run = await Apply(plan);
        var allowed = change == "unchanged";
        run.Applied.Should().Be(allowed ? 1 : 0, string.Join("; ", run.SkippedReasons.Concat(run.Errors)));
        if (!allowed) run.SkippedReasons.Should().ContainSingle().Which.Should().Contain("changed after preview");
        _client.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "seed", It.IsAny<CancellationToken>()),
            allowed && expectedKind == MaintenanceActionKind.SetCategory ? Times.Once() : Times.Never());
        _client.Verify(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()),
            allowed && expectedKind == MaintenanceActionKind.SetAutomaticManagement ? Times.Once() : Times.Never());
        _client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()),
            allowed && expectedKind == MaintenanceActionKind.Resume ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(true, "readded")]
    [InlineData(true, "endpoint")]
    [InlineData(true, "category")]
    [InlineData(true, "unchanged")]
    [InlineData(false, "readded")]
    [InlineData(false, "endpoint")]
    [InlineData(false, "category")]
    [InlineData(false, "unchanged")]
    public async Task DestructiveMaintenancePreviewCannotAuthorizeAnotherEligibleIncarnation(bool recycle, string change)
    {
        var torrent = AddTorrent();
        torrent.State = "error";
        torrent.Tags = "";
        ClientConfig.ManagedCategories = ["movies", "other"];
        ClientConfig.Maintenance.RecycleBin.Enabled = recycle;
        ClientConfig.Maintenance.ErrorRecovery.Enabled = true;
        ClientConfig.Maintenance.ErrorRecovery.Outcome = "recycle";
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => torrent.State = "pausedUP").ReturnsAsync(true);
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 4, Msg = "connection timed out" }]);
        void RecordEligibleRecovery()
        {
            var kind = torrent.EndpointBinding == null ? "recovery:ErrorRecovery" : "endpoint:" + torrent.EndpointBinding + "|recovery:ErrorRecovery";
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, kind), new RecoveryIncident
            {
                AddedOn = torrent.AddedOn,
                EndpointBinding = torrent.EndpointBinding,
                Stage = "recurring",
                Attempts = 1,
                FullCheckObserved = true,
                DispatchConfirmed = true,
                RequestedAt = DateTimeOffset.UtcNow.AddDays(-2).AddMinutes(-2),
                CheckingAt = DateTimeOffset.UtcNow.AddDays(-2).AddMinutes(-1),
                CompletedAt = DateTimeOffset.UtcNow.AddDays(-2),
                FailureSince = DateTimeOffset.UtcNow.AddDays(-2),
                LastObserved = DateTimeOffset.UtcNow
            });
        }
        RecordEligibleRecovery();
        var plan = await Preview(MaintenanceOperation.ErrorRecovery);
        var expectedKind = recycle ? MaintenanceActionKind.RecycleContent : MaintenanceActionKind.DeleteContent;
        plan.Actions.Should().ContainSingle(action => action.Kind == expectedKind && action.BlockedReason == null);
        switch (change)
        {
            case "readded": torrent.AddedOn++; break;
            case "endpoint": torrent.EndpointBinding = "new-endpoint"; break;
            case "category": torrent.Category = "other"; break;
        }
        // The new incarnation independently qualifies for the same action, but not under the old review.
        if (change != "unchanged") RecordEligibleRecovery();
        var current = await Preview(MaintenanceOperation.ErrorRecovery);
        current.Actions.Should().ContainSingle(action => action.Kind == expectedKind && action.BlockedReason == null);
        var run = await Apply(plan);
        var allowed = change == "unchanged";
        run.Applied.Should().Be(allowed ? 1 : 0, string.Join("; ", run.SkippedReasons.Concat(run.Errors)));
        if (!allowed)
        {
            run.SkippedReasons.Should().ContainSingle().Which.Should().Contain("changed after preview");
            File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
            _deletion.InspectRecycleEntries("one").Should().BeEmpty();
        }
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), !recycle, It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("readded")]
    [InlineData("endpoint")]
    [InlineData("category")]
    [InlineData("unchanged")]
    public async Task RejectedRegistrationPreviewCannotRemoveAnotherEligibleRecord(string change)
    {
        var torrent = AddTorrent(); torrent.Tags = "";
        ClientConfig.ManagedCategories = ["movies", "other"];
        ClientConfig.Maintenance.Unregistered.Enabled = true;
        await ObserveSustainedRegistrationRejection(torrent);
        var plan = await Preview(MaintenanceOperation.UnregisteredCleanup);
        plan.Actions.Should().ContainSingle(action => action.Kind == MaintenanceActionKind.RemoveUnregisteredEntry && action.BlockedReason == null);
        switch (change)
        {
            case "readded": torrent.AddedOn++; break;
            case "endpoint": torrent.EndpointBinding = RegistrationEndpointB; break;
            case "category": torrent.Category = "other"; break;
        }
        if (change is "readded" or "endpoint")
        {
            var now = DateTimeOffset.UtcNow;
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tracker-registration"), new RegistrationObservation
            {
                AddedOn = torrent.AddedOn,
                EndpointBinding = torrent.EndpointBinding,
                TrackerKey = MaintenanceRecovery.RegistrationTrackerKey(new() { Url = "https://tracker.example/announce" }),
                FirstRejected = now.AddMinutes(-3),
                LastRejected = now
            });
        }
        (await Preview(MaintenanceOperation.UnregisteredCleanup)).Actions.Should().ContainSingle(action =>
            action.Kind == MaintenanceActionKind.RemoveUnregisteredEntry && action.BlockedReason == null);
        var run = await Apply(plan);
        var allowed = change == "unchanged";
        run.Applied.Should().Be(allowed ? 1 : 0, string.Join("; ", run.SkippedReasons.Concat(run.Errors)));
        if (!allowed) run.SkippedReasons.Should().ContainSingle().Which.Should().Contain("changed after preview");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData(MaintenanceOperation.CategoryReconcile, MaintenanceActionKind.SetCategory)]
    [InlineData(MaintenanceOperation.AutomaticManagement, MaintenanceActionKind.SetAutomaticManagement)]
    [InlineData(MaintenanceOperation.PrivateTagging, MaintenanceActionKind.AddTag)]
    [InlineData(MaintenanceOperation.TrackerErrorTagging, MaintenanceActionKind.AddTag)]
    public async Task RestoredOrganizationToolsApplyOnlyAfterReview(MaintenanceOperation operation, MaintenanceActionKind kind)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = operation == MaintenanceOperation.PrivateTagging; torrent.AutoManaged = false;
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        ClientConfig.Maintenance.Operations[operation.ToString()] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.CategoryMappings = [new() { ClientPath = "/downloads", Category = "seed" }];
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "private";
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example", Status = 4, Msg = "offline" }]);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "seed", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _client.Setup(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> _, List<string> tags, CancellationToken _) => torrent.Tags = string.Join(",", tags)).ReturnsAsync(true);
        var plan = await Preview(operation);
        plan.Actions.Should().ContainSingle(action => action.Kind == kind && action.BlockedReason == null);
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        (await Apply(plan)).Applied.Should().Be(1);
        _maintenance.GetStatus().Armed["one"].Should().BeFalse();
    }

    [Theory]
    [InlineData(MaintenanceOperation.PrivateTagging, " private label ", "private label")]
    [InlineData(MaintenanceOperation.TrackerErrorTagging, " issue ", "issue")]
    [InlineData(MaintenanceOperation.HardlinkAudit, " noHL ", "noHL")]
    [InlineData(MaintenanceOperation.PrivateTagging, "alpha,beta", null)]
    [InlineData(MaintenanceOperation.TrackerErrorTagging, "alpha,beta", null)]
    [InlineData(MaintenanceOperation.HardlinkAudit, "alpha,beta", null)]
    [InlineData(MaintenanceOperation.HardlinkAudit, " ", null)]
    public async Task MaintenanceSingularTagDispatchUsesOneNormalizedNameOrHoldsAmbiguousLegacyValue(
        MaintenanceOperation operation, string configured, string? expected)
    {
        var torrent = AddTorrent(); torrent.IsPrivate = true; torrent.EndpointBinding = "fixture-endpoint";
        var config = ClientConfig.Maintenance;
        config.Operations[operation.ToString()] = new() { Enabled = true };
        if (operation == MaintenanceOperation.PrivateTagging) config.AutomaticManagement.PrivateTag = configured;
        else if (operation == MaintenanceOperation.TrackerErrorTagging) config.AutomaticManagement.TrackerErrorTag = configured;
        else config.Hardlinks = new() { Enabled = true, CountLinksInsideRoot = true, LibraryRoots = [_root], Tag = configured };
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 4, Msg = "offline" }]);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> _, List<string> tags, CancellationToken _) => torrent.Tags = string.Join(",", tags.SelectMany(TorrentTags.Split))).ReturnsAsync(true);
        var inspector = new Mock<IHardlinkInspector>();
        inspector.Setup(service => service.InspectLibraryRootsAsync(It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> paths, IReadOnlyList<string> roots, IReadOnlyList<string> ignored,
                int budget, CancellationToken ct) => new HardlinkRootInspection(paths.ToDictionary(path => path, _ => (bool?)false), "fixture no hardlink", 1));
        using var maintenance = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(),
            inspector.Object, _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        var request = new MaintenancePreviewRequest { ClientInstanceIds = ["one"], Operations = [operation] };
        var plan = await maintenance.PreviewAsync(request);
        var run = plan.Actions.Any(a => a.BlockedReason == null) ? await maintenance.ApplyOnceAsync(plan.PlanId) : null;
        if (expected == null)
        {
            _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
            plan.OperationResults.Should().ContainSingle(r => r.Operation == operation && r.State == "blocked");
            plan.Diagnostics.Should().Contain(d => d.Code == "invalid-maintenance-tag" && d.Operations.Contains(operation));
            torrent.Tags.Should().BeEmpty();
        }
        else
        {
            run!.Applied.Should().Be(1);
            _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(tags => tags.SequenceEqual(new[] { expected })), It.IsAny<CancellationToken>()), Times.Once);
            MaintenancePersistence.Read<TagOwnership>(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:" + expected.ToUpperInvariant()))
                .Matches(torrent.AddedOn, torrent.EndpointBinding, expected).Should().BeTrue();
            (await maintenance.PreviewAsync(request)).Actions.Should().BeEmpty("verified individual tag is already present");
        }
    }

    [Fact]
    public async Task MaintenanceDraftRejectsAmbiguousSingleTagBeforeInventory()
    {
        var draft = new MaintenanceConfig { Enabled = true };
        draft.AutomaticManagement.PrivateTag = "alpha,beta";
        var request = new MaintenancePreviewRequest
        {
            ClientInstanceIds = ["one"],
            Operations = [MaintenanceOperation.PrivateTagging],
            MaintenanceOverrides = new() { ["one"] = draft }
        };
        await FluentActions.Awaiting(() => _maintenance.PreviewAsync(request)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*PrivateTag*");
        _client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PrivateTaggingChangesOnlyKnownPrivateUntaggedTorrents()
    {
        var eligible = AddTorrent("eligible", "eligible.mkv");
        eligible.IsPrivate = true;
        AddTorrent("unknown", "unknown.mkv").IsPrivate = null;
        AddTorrent("public", "public.mkv");
        var alreadyTagged = AddTorrent("tagged", "tagged.mkv");
        alreadyTagged.IsPrivate = true;
        alreadyTagged.Tags = "private";
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "private";
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.PrivateTagging)] = new() { Enabled = true };
        _client.Setup(c => c.GetTorrentAsync(eligible.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(eligible);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> _, List<string> tags, CancellationToken _) => eligible.Tags = string.Join(",", tags)).ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.PrivateTagging);
        plan.Diagnostics.Should().Contain(d => d.Code == "privacy-unknown");
        plan.Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.AddTag && a.TorrentHash == eligible.Hash);
        (await Apply(plan)).Applied.Should().Be(1);
        _client.Verify(c => c.AddTagsAsync(It.Is<List<string>>(hashes => hashes.SequenceEqual(new[] { "eligible" })),
            It.Is<List<string>>(tags => tags.SequenceEqual(new[] { "private" })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(-1, false, false)]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(3, false, false)]
    [InlineData(3, true, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, true)]
    [InlineData(4, false, true)]
    [InlineData(5, false, true)]
    [InlineData(6, false, true)]
    public async Task TrackerErrorTaggingRequiresActualFailedTracker(int status, bool warning, bool expected)
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.AutomaticManagement.TrackerErrorTag = "issue";
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.TrackerErrorTagging)] = new() { Enabled = true };
        var trackers = new List<TorrentTracker> { new() { Tier = -1, Status = 0, Url = "** [DHT] **" } };
        if (status == 4) trackers.Add(new() { Tier = -1, Status = 2, Url = "** [PeX] **" });
        if (status >= 0)
            trackers.Add(new() { Tier = 0, Status = status, Msg = warning ? "Tracker warning" : "" });
        if (status is 1 or 2 && !warning)
            trackers.Add(new() { Tier = 1, Status = 4, Msg = "unreachable" });
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);

        var plan = await Preview(MaintenanceOperation.TrackerErrorTagging);
        if (expected)
            plan.Actions.Should().ContainSingle(x => x.Kind == MaintenanceActionKind.AddTag && x.TorrentHash == torrent.Hash);
        else
            plan.Actions.Should().BeEmpty();
    }

    [Theory]
    [InlineData("issue")]
    [InlineData(" issue ")]
    public async Task TrackerErrorTaggingClearsOnlyTagsItAppliedAfterConfirmedRecovery(string configuredTag)
    {
        var affected = AddTorrent("affected", "affected.mkv");
        affected.EndpointBinding = "current-endpoint";
        affected.Tags = "";
        var manual = AddTorrent("manual", "manual.mkv");
        manual.EndpointBinding = affected.EndpointBinding;
        manual.Tags = "issue";
        var healthy = false;
        ClientConfig.Maintenance.AutomaticManagement.TrackerErrorTag = configuredTag;
        ClientConfig.Maintenance.AutomaticManagement.RemoveClearedTrackerErrorTag = true;
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.TrackerErrorTagging)] = new() { Enabled = true };
        _client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new() { Url = "https://tracker.example/announce", Status = healthy ? 2 : 4, Msg = healthy ? "" : "offline" }]);
        _client.Setup(c => c.GetTorrentAsync(affected.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(affected);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> _, List<string> tags, CancellationToken _) => affected.Tags = string.Join(",", tags)).ReturnsAsync(true);
        _client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => affected.Tags = "").ReturnsAsync(true);

        var failure = await Preview(MaintenanceOperation.TrackerErrorTagging);
        failure.Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.AddTag && a.TorrentHash == affected.Hash);
        (await Apply(failure)).Applied.Should().Be(1);
        MaintenancePersistence.Read<TagOwnership>(_db, MaintenancePersistence.Key("one", affected.Hash, "tag:ISSUE"))
            .Matches(affected.AddedOn, affected.EndpointBinding, "issue").Should().BeTrue();
        affected.Tags = "issue";
        healthy = true;
        var recovery = await Preview(MaintenanceOperation.TrackerErrorTagging);
        recovery.Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.RemoveTag && a.TorrentHash == affected.Hash);
        (await Apply(recovery)).Applied.Should().Be(1);
        _client.Verify(c => c.RemoveTagsAsync(It.Is<List<string>>(hashes => hashes.SequenceEqual(new[] { "affected" })),
            It.Is<List<string>>(tags => tags.SequenceEqual(new[] { "issue" })), It.IsAny<CancellationToken>()), Times.Once);
        manual.Tags.Should().Be("issue");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("previous-endpoint", false)]
    [InlineData("current-endpoint", true)]
    public async Task TrackerErrorTagOwnershipRequiresCurrentEndpoint(string? ownerEndpoint, bool expected)
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = "current-endpoint";
        torrent.Tags = "issue";
        ClientConfig.Maintenance.AutomaticManagement.TrackerErrorTag = "issue";
        ClientConfig.Maintenance.AutomaticManagement.RemoveClearedTrackerErrorTag = true;
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.TrackerErrorTagging)] = new() { Enabled = true };
        var evidence = new TagOwnership { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = ownerEndpoint, Tag = "issue" };
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:ISSUE"), evidence);
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2, Msg = "" }]);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => torrent.Tags = "").ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.TrackerErrorTagging);
        plan.Actions.Count(a => a.Kind == MaintenanceActionKind.RemoveTag).Should().Be(expected ? 1 : 0);
        if (expected) (await Apply(plan)).Applied.Should().Be(1);
        _client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("different-hash")]
    [InlineData("endpoint")]
    [InlineData("ignored")]
    [InlineData("category")]
    [InlineData("manual-tag")]
    [InlineData("registry")]
    public async Task PrivateTaggingRevalidatesTargetImmediatelyBeforeMutation(string change)
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = "current-endpoint";
        torrent.Tags = "";
        torrent.IsPrivate = true;
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "private";
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.PrivateTagging)] = new() { Enabled = true };
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var fresh = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
            fresh.EndpointBinding = torrent.EndpointBinding;
            switch (change)
            {
                case "replacement": fresh.AddedOn++; break;
                case "different-hash": fresh.Hash += "-other"; break;
                case "endpoint": fresh.EndpointBinding = "new-endpoint"; break;
                case "ignored": fresh.Tags = TorrentTags.Ignored; break;
                case "category": fresh.Category = "excluded"; break;
                case "manual-tag": fresh.Tags = "private"; break;
                case "registry": _registry.Setup(r => r.GetClient("one")).Returns(Mock.Of<ITorrentClient>()); break;
            }
            return fresh;
        });
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.PrivateTagging);
        plan.Actions.Should().ContainSingle(a => a.Kind == MaintenanceActionKind.AddTag);
        var run = await Apply(plan);
        run.Applied.Should().Be(0);
        run.Skipped.Should().Be(1);
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        MaintenancePersistence.Read<TagOwnership>(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:PRIVATE")).Owned.Should().BeFalse();
    }

    [Theory]
    [InlineData("no-op")]
    [InlineData("readded")]
    [InlineData("unavailable")]
    public async Task AcceptedTagRequestMustNotCreateUnobservedOwnership(string outcome)
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = "current-endpoint";
        torrent.Tags = "";
        torrent.IsPrivate = true;
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "private";
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.PrivateTagging)] = new() { Enabled = true };
        // A previous assignment has disappeared: do not inherit that evidence on an unverified add.
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:PRIVATE"),
            new TagOwnership { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, Tag = "private" });
        var accepted = false;
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (!accepted || outcome == "no-op") return torrent;
            if (outcome == "unavailable") throw new IOException("Client observation unavailable");
            var replacement = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
            replacement.EndpointBinding = torrent.EndpointBinding;
            replacement.AddedOn++;
            replacement.Tags = "private";
            return replacement;
        });
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => accepted = true).ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.PrivateTagging);
        var run = await Apply(plan);
        run.Applied.Should().Be(0);
        run.Skipped.Should().Be(1);
        run.SkippedReasons.Should().Contain(reason => reason.Contains("accepted"));
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        MaintenancePersistence.Read<TagOwnership>(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:PRIVATE")).Owned.Should().BeFalse();
    }

    [Fact]
    public async Task AcceptedButUnverifiedRemovalCannotAuthorizeASecondRemoval()
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = "current-endpoint";
        torrent.Tags = "issue";
        ClientConfig.Maintenance.AutomaticManagement.TrackerErrorTag = "issue";
        ClientConfig.Maintenance.AutomaticManagement.RemoveClearedTrackerErrorTag = true;
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.TrackerErrorTagging)] = new() { Enabled = true };
        var key = MaintenancePersistence.Key("one", torrent.Hash, "tag:ISSUE");
        MaintenancePersistence.Write(_db, key,
            new TagOwnership { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, Tag = "issue" });
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2, Msg = "" }]);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.TrackerErrorTagging);
        var run = await Apply(plan);
        run.Applied.Should().Be(0);
        run.Skipped.Should().Be(1);
        MaintenancePersistence.Read<TagOwnership>(_db, key).Owned.Should().BeFalse();
        (await Preview(MaintenanceOperation.TrackerErrorTagging)).Actions.Should().BeEmpty();
        _client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateTaggingRefusesReplacementEvenBeforeApplyInventory(bool repoint)
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = "current-endpoint";
        torrent.Tags = "";
        torrent.IsPrivate = true;
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "private";
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.PrivateTagging)] = new() { Enabled = true };
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var plan = await Preview(MaintenanceOperation.PrivateTagging);
        if (repoint) torrent.EndpointBinding = "replacement-endpoint"; else torrent.AddedOn++;
        var run = await Apply(plan);
        run.Applied.Should().Be(0);
        run.Skipped.Should().Be(1);
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecoveredTrackerDoesNotRemoveManualAliasOfOwnedTag()
    {
        var torrent = AddTorrent();
        torrent.EndpointBinding = "current-endpoint";
        torrent.Tags = "qBitrr-issue,torrentarr-issue";
        ClientConfig.Maintenance.AutomaticManagement.TrackerErrorTag = "torrentarr-issue";
        ClientConfig.Maintenance.AutomaticManagement.RemoveClearedTrackerErrorTag = true;
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.TrackerErrorTagging)] = new() { Enabled = true };
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:QBITRR-ISSUE"),
            new TagOwnership { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, Tag = "qBitrr-issue" });
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2, Msg = "" }]);

        (await Preview(MaintenanceOperation.TrackerErrorTagging)).Actions.Should().BeEmpty();
        _client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutomaticManagementRespectsCapabilityAndDoesNotRepeatAnAppliedAction(bool supported)
    {
        var torrent = AddTorrent();
        torrent.AutoManaged = false;
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.AutomaticManagement)] = new() { Enabled = true };
        _client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent with { AutomaticManagement = supported });
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()))
            .Callback(() => torrent.AutoManaged = true).ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.AutomaticManagement);
        var action = plan.Actions.Should().ContainSingle().Which;
        action.Kind.Should().Be(MaintenanceActionKind.SetAutomaticManagement);
        (action.BlockedReason == null).Should().Be(supported);
        (await Apply(plan)).Applied.Should().Be(supported ? 1 : 0);
        if (supported)
            (await Preview(MaintenanceOperation.AutomaticManagement)).Actions.Should().BeEmpty();
        _client.Verify(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()),
            supported ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("transition", "movies", "/downloads", false)]
    [InlineData("transition", "Movies", "/downloads", true)]
    [InlineData("mapping", "Movies", "/data/movies", false)]
    [InlineData("mapping", "Movies", "/data/Movies/sub", true)]
    [InlineData("mapping", "Movies", "c:/data/movies/sub", true)]
    [InlineData("tracker", "Movies", "/downloads", true)]
    public async Task CategoryReconcilePreservesNativeCaseAndPathIdentity(string rule, string category, string path, bool expected)
    {
        var torrent = AddTorrent(); torrent.Category = category; torrent.SavePath = path; torrent.CompletionOn = 1;
        ClientConfig.Maintenance.Scope = "all";
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.CategoryReconcile)] = new() { Enabled = true, ExecutionMode = "manual" };
        if (rule == "transition")
            ClientConfig.Maintenance.CategoryTransitions = [new() { From = "Movies", To = "movies" }];
        else if (rule == "mapping")
            ClientConfig.Maintenance.CategoryMappings = [new() { ClientPath = path.StartsWith("c:") ? "C:/Data/Movies" : "/data/Movies", Category = "movies" }];
        else
        {
            ClientConfig.Maintenance.TrackerAssignments = [new() { TrackerContains = "TRACKER.example", Category = "movies" }];
            _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce" }]);
        }
        _client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "movies", It.IsAny<CancellationToken>()))
            .Callback(() => torrent.Category = "movies").ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.CategoryReconcile);
        plan.Actions.Should().HaveCount(expected ? 1 : 0);
        if (expected) (await Apply(plan)).Applied.Should().Be(1);
        _client.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("/data/Movies", "/data/movies/sub", false)]
    [InlineData("/data/Movies", "/data/Movies/sub", true)]
    [InlineData("/data/Movies", @"/data/Movies\sub", false)]
    [InlineData(@"/data/Movies\sub", @"/data/Movies\sub/season", true)]
    [InlineData(@"C:\Data\Movies", "c:/data/movies/sub", true)]
    [InlineData(@"\\Server\Share\Movies", "//server/share/movies/sub", true)]
    public async Task CategoryMappingUsesNativePathBoundaryBeforeChoosingTarget(string prefix, string path, bool expected)
    {
        var torrent = AddTorrent(); torrent.SavePath = path;
        ClientConfig.Maintenance.Scope = "all";
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.CategoryReconcile)] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.CategoryMappings = [new() { ClientPath = prefix, Category = "seed" }];
        _client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "seed", It.IsAny<CancellationToken>()))
            .Callback(() => torrent.Category = "seed").ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.CategoryReconcile);
        plan.Actions.Should().HaveCount(expected ? 1 : 0);
        if (expected) (await Apply(plan)).Applied.Should().Be(1);
        _client.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(true, false, "Movies/Manual", false)]
    [InlineData(false, true, "Movies/Manual", true)]
    [InlineData(false, false, "Movies/Manual", true)]
    public async Task ManagedMaintenanceUsesActualArrOwnerPrefixPolicy(bool clientPrefix, bool arrPrefix, string category, bool expected)
    {
        var torrent = AddTorrent(); torrent.Category = category;
        ClientConfig.ManagedCategories = [];
        ClientConfig.MatchSubcategories = clientPrefix;
        _config.ArrInstances["radarr-parent"] = new() { Category = "Movies", MatchSubcategories = arrPrefix };
        if (!clientPrefix && !arrPrefix)
            _config.ArrInstances["radarr-child"] = new() { Category = "Movies/Manual", MatchSubcategories = false };
        ClientConfig.Maintenance.Scope = "managed";
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.CategoryReconcile)] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.CategoryMappings = [new() { ClientPath = "/downloads", Category = "seed" }];
        _client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "seed", It.IsAny<CancellationToken>()))
            .Callback(() => torrent.Category = "seed").ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.CategoryReconcile);
        plan.Actions.Should().HaveCount(expected ? 1 : 0);
        if (expected) (await Apply(plan)).Applied.Should().Be(1);
        _client.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("Movies", false, false)]
    [InlineData("movies", false, true)]
    [InlineData("MOVIES", false, false)]
    [InlineData("Movies", true, false)]
    [InlineData("movies", true, true)]
    public async Task RecoveryHonorsLiteralCaseDistinctCategoryInclusionAndExclusion(string category, bool globalExclusion, bool expected)
    {
        var torrent = AddTorrent(); torrent.Category = category; torrent.State = "missingFiles";
        ClientConfig.Maintenance.Scope = "all";
        ClientConfig.Maintenance.MinimumTorrentAgeMinutes = 0;
        ClientConfig.Maintenance.ExcludedCategories = globalExclusion ? ["Movies"] : [];
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.ErrorRecovery)] = new()
        {
            Enabled = true,
            IncludedCategories = ["movies", "Movies"],
            ExcludedCategories = globalExclusion ? [] : ["Movies"]
        };
        _client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.ErrorRecovery);
        plan.Actions.Should().HaveCount(expected ? 1 : 0).And.NotContain(a => a.Kind != MaintenanceActionKind.Recheck);
        (await Apply(plan)).Applied.Should().Be(expected ? 1 : 0);
        _client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task TrackerAssignmentNormalizesListEntriesWithoutClaimingManualOrReservedTags()
    {
        var torrent = AddTorrent(); torrent.EndpointBinding = "fixture-endpoint"; torrent.Tags = "manual";
        ClientConfig.Maintenance.Operations["CategoryReconcile"] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.TrackerAssignments = [new() { TrackerContains = "tracker.example", Tags = [" manual , first ", "first", " second ", "torrentarr-ignored"] }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce" }]);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> _, List<string> tags, CancellationToken _) => torrent.Tags = string.Join(",", TorrentTags.Split(torrent.Tags).Concat(tags.SelectMany(TorrentTags.Split)).Distinct())).ReturnsAsync(true);
        var plan = await Preview(MaintenanceOperation.CategoryReconcile);
        var run = await Apply(plan);
        run.Applied.Should().Be(2);
        TorrentTags.Split(torrent.Tags).Should().BeEquivalentTo(["manual", "first", "second"]);
        foreach (var tag in new[] { "first", "second" })
            MaintenancePersistence.Read<TagOwnership>(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:" + tag.ToUpperInvariant()))
                .Matches(torrent.AddedOn, torrent.EndpointBinding, tag).Should().BeTrue();
        MaintenancePersistence.Read<TagOwnership>(_db, MaintenancePersistence.Key("one", torrent.Hash, "tag:MANUAL")).Owned.Should().BeFalse();
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(tags => tags.Any(TorrentInfo.IsReservedAutomationTag)), It.IsAny<CancellationToken>()), Times.Never);
        (await Preview(MaintenanceOperation.CategoryReconcile)).Actions.Should().NotContain(a => a.BlockedReason == null);
    }

    [Fact]
    public async Task CategoryReconcileUsesTrackerAssignmentsForPreviewAndApply()
    {
        var torrent = AddTorrent();
        ClientConfig.Maintenance.Operations["CategoryReconcile"] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.TrackerAssignments = [new() { TrackerContains = "tracker.example", Category = "seed", Tags = ["matched"] }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce" }]);
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var steps = new List<string>();
        _client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "seed", It.IsAny<CancellationToken>()))
            .Callback(() => { torrent.Category = "seed"; steps.Add("category"); }).ReturnsAsync(true);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> _, List<string> tags, CancellationToken _) => { torrent.Tags = string.Join(",", tags); steps.Add("tag"); }).ReturnsAsync(true);

        var plan = await Preview(MaintenanceOperation.CategoryReconcile);
        plan.Actions.Select(a => a.Kind).Should().BeEquivalentTo([MaintenanceActionKind.SetCategory, MaintenanceActionKind.AddTag]);
        (await Apply(plan)).Applied.Should().Be(2);
        steps.Should().Equal("tag", "category");
        JsonConvert.SerializeObject(plan).Should().NotContain("ReviewedTorrentTarget");
        System.Text.Json.JsonSerializer.Serialize(plan).Should().NotContain("ReviewedTorrentTarget");
    }

    [Fact]
    public async Task VerifiedCategoryChangeRequiresNewPreviewForOtherCategoryBoundActions()
    {
        var torrent = AddTorrent(); torrent.AutoManaged = false;
        ClientConfig.ManagedCategories = ["movies", "seed"];
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.CategoryReconcile)] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.Operations[nameof(MaintenanceOperation.AutomaticManagement)] = new() { Enabled = true, ExecutionMode = "manual" };
        ClientConfig.Maintenance.CategoryMappings = [new() { ClientPath = "/downloads", Category = "seed" }];
        _client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "seed", It.IsAny<CancellationToken>()))
            .Callback(() => torrent.Category = "seed").ReturnsAsync(true);
        _client.Setup(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()))
            .Callback(() => torrent.AutoManaged = true).ReturnsAsync(true);
        var plan = await _maintenance.PreviewAsync(new() { ClientInstanceIds = ["one"], Operations = [MaintenanceOperation.CategoryReconcile, MaintenanceOperation.AutomaticManagement] });
        plan.Actions.Select(action => action.Kind).Should().Equal(MaintenanceActionKind.SetCategory, MaintenanceActionKind.SetAutomaticManagement);
        var run = await Apply(plan);
        run.Applied.Should().Be(1);
        run.SkippedReasons.Should().ContainSingle().Which.Should().Contain("changed after preview");
        _client.Verify(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        (await Apply(await Preview(MaintenanceOperation.AutomaticManagement))).Applied.Should().Be(1);
        _client.Verify(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SwitchingToManualStopsFurtherAutomaticActionsAndInvalidatesPreview()
    {
        foreach (var hash in new[] { "first", "second" })
        {
            var torrent = AddTorrent(hash, hash + ".mkv");
            torrent.IsPrivate = true;
            _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        }
        ClientConfig.CategorySeeding.Protection = new() { Enabled = false, CompletionMode = "or", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        ClientConfig.Maintenance.AutomaticManagement.PrivateTag = "private";
        var policy = new MaintenanceOperationPolicy { Enabled = true, ExecutionMode = "automatic" };
        ClientConfig.Maintenance.Operations["PrivateTagging"] = policy;
        var preview = await Preview(MaintenanceOperation.PrivateTagging);
        preview.Actions.Should().HaveCount(2);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .Callback((List<string> hashes, List<string> tags, CancellationToken _) =>
            {
                _torrents.Single(t => t.Hash == hashes.Single()).Tags = string.Join(",", tags);
                policy.ExecutionMode = "manual";
            }).ReturnsAsync(true);
        var run = await _maintenance.RunAsync(["one"], operations: [MaintenanceOperation.PrivateTagging]);
        run.Applied.Should().Be(1);
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        await FluentActions.Awaiting(() => Apply(preview)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("manual", false)]
    [InlineData("automatic", true)]
    public async Task SchedulingModePersistsAcrossRestartAndManualCannotRun(string mode, bool automatic)
    {
        ClientConfig.Maintenance.Operations["PrivateTagging"] = new() { Enabled = true, ExecutionMode = mode };
        var operation = _maintenance.GetStatus().Operations.Single(o => o.ClientInstanceId == "one" && o.Operation == MaintenanceOperation.PrivateTagging);
        operation.Authorized.Should().Be(automatic);
        (operation.NextRun != null).Should().Be(automatic);
        using var restarted = new MaintenanceCoordinator(_config, _registry.Object, _inventory, new PathMappingService(), Mock.Of<IHardlinkInspector>(),
            _deletion, NullLogger<MaintenanceCoordinator>.Instance, _services.GetRequiredService<IServiceScopeFactory>());
        restarted.GetStatus().Operations.Single(o => o.ClientInstanceId == "one" && o.Operation == MaintenanceOperation.PrivateTagging).Authorized.Should().Be(automatic);
        restarted.GetStatus().Armed.Values.Should().OnlyContain(value => !value);
        restarted.GetStatus().ArmedOperations.Values.Should().OnlyContain(value => value.Count == 0);
        if (!automatic)
            await FluentActions.Awaiting(() => restarted.RunAsync(["one"], operations: [MaintenanceOperation.PrivateTagging])).Should().ThrowAsync<InvalidOperationException>();
        ClientConfig.Maintenance.Operations["PrivateTagging"].ExecutionMode = "manual";
        restarted.GetStatus().Operations.Single(o => o.ClientInstanceId == "one" && o.Operation == MaintenanceOperation.PrivateTagging).Authorized.Should().BeFalse();
        await restarted.RunDueAsync(DateTimeOffset.UtcNow);
        _client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SafeRemovalWithoutProtectionServiceNeverDeletes(bool content)
    {
        AddTorrent();
        var deletion = new SafeDeletionService(_registry.Object, _inventory, new PathMappingService(), _config, NullLogger<SafeDeletionService>.Instance);
        (await deletion.RemoveTorrentAsync("one", "abc", content)).Success.Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("refused")]
    [InlineData("lost-ack")]
    [InlineData("late-owner")]
    [InlineData("late-alias")]
    [InlineData("late-suffix")]
    [InlineData("pre-dispatch-suffix")]
    [InlineData("pre-dispatch-duplicate")]
    [InlineData("replacement")]
    [InlineData("partial-inventory")]
    [InlineData("outage")]
    [InlineData("receipt-failure")]
    [InlineData("visible-after-ack")]
    [InlineData("ledger-commit-failure")]
    [InlineData("large-inventory")]
    [InlineData("large-inventory-alias")]
    public async Task PrivateHnrRecycleKeepsOriginalUntilConfirmedRecordRemoval(string outcome)
    {
        var torrent = AddTorrent();
        torrent.State = "uploading";
        torrent.IsPrivate = true;
        torrent.CompletionOn = 1;
        ClientConfig.Trackers = [new()
        {
            Uri = "https://tracker.example",
            Protection = new() { CompletionMode = "time", MinimumSeedHours = 5.0 / 3600, AdditionalSeedHours = 0, AccountingGraceMinutes = 1 }
        }];
        var ledger = new RecycleLedger(_services.GetRequiredService<IServiceScopeFactory>());
        List<TorrentTracker> trackers = [new() { Url = "https://tracker.example/announce", Status = 2 }];
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (outcome == "pre-dispatch-suffix" && ledger.Read().Count > 0)
                File.WriteAllText(Path.Combine(_root, "movie.mkv.!qB"), "unrelated");
            if (outcome == "pre-dispatch-duplicate" && ledger.Read().Count > 0 && _torrents.Count == 1)
                _torrents.Add(torrent);
            return outcome == "outage" && ledger.Read().Count > 0
                ? [new() { Url = trackers[0].Url, Status = 4, Msg = "Fixture tracker stopped responding" }]
                : trackers;
        });
        _client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            torrent.State = "pausedUP";
            trackers[0].Status = 1;
            return true;
        });
        for (var scan = 0; scan < 5; scan++)
        {
            _hnrClock.Now = _hnrClock.Now.AddSeconds(25);
            torrent.SeedingTime += 25;
            _seeding.GetProtectionDecisions(torrent, trackers, observe: true);
        }
        var source = Path.Combine(_root, "movie.mkv");
        if (outcome is "large-inventory" or "large-inventory-alias")
        {
            var other = AddTorrent("sibling-inventory", "sibling.bin");
            other.ContentPath = other.SavePath;
            var files = _files[other.Hash];
            for (var index = 0; index <= 8192; index++)
            {
                var name = $"sibling-{index}.bin";
                File.WriteAllText(Path.Combine(_root, name), "");
                files.Add(new() { Index = index + 1, Name = name, Size = 0 });
            }
            if (outcome == "large-inventory-alias")
            {
                await CreateFixtureHardlinkAsync(source, Path.Combine(_root, "sibling-alias.bin"));
                files.Add(new() { Index = files.Count, Name = "sibling-alias.bin", Size = 4 });
            }
        }
        var originalModified = File.GetLastWriteTimeUtc(source);
        RecycleEntry? before = null;
        string? atDispatch = null;
        _client.Setup(c => c.DeleteTorrentsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { torrent.Hash })),
            false, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            before = ledger.Read().SingleOrDefault();
            atDispatch = File.ReadAllText(source);
            if (outcome == "lost-ack") throw new HttpRequestException("Fixture lost acknowledgment.");
            if (outcome == "refused") return false;
            if (outcome != "visible-after-ack") _torrents.Remove(torrent);
            if (outcome == "late-owner") AddTorrent("late", "movie.mkv");
            if (outcome == "late-alias")
            {
                AddTorrent("late", "alias.mkv");
                var alias = Path.Combine(_root, "alias.mkv");
                File.Delete(alias);
                await CreateFixtureHardlinkAsync(source, alias);
            }
            if (outcome == "late-suffix") File.WriteAllText(source + ".!qB", "unrelated");
            if (outcome == "replacement")
            {
                File.Move(source, source + ".old");
                File.WriteAllText(source, "new!");
                File.SetLastWriteTimeUtc(source, originalModified);
            }
            if (outcome == "receipt-failure")
                _db.Database.ExecuteSqlRaw("""
                    CREATE TRIGGER reject_confirmed_receipt BEFORE UPDATE ON torrentarr_maintenance_state
                    WHEN NEW.Key LIKE '%|state-command' AND json_extract(NEW.Data, '$.Stage') = 'awaiting-observation'
                    BEGIN SELECT RAISE(FAIL, 'fixture receipt failure'); END;
                    """);
            if (outcome == "ledger-commit-failure")
                _db.Database.ExecuteSqlRaw("""
                    CREATE TRIGGER reject_committed_recycle BEFORE UPDATE ON torrentarr_maintenance_state
                    WHEN NEW.Key LIKE '%|recycle:%' AND json_extract(NEW.Data, '$.State') = 'committed'
                    BEGIN SELECT RAISE(FAIL, 'fixture commit failure'); END;
                    """);
            if (outcome == "partial-inventory") _config.TorrentClients["unavailable"] = new() { Host = "fixture" };
            return true;
        });

        var result = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);

        if (outcome is "outage" or "pre-dispatch-suffix" or "pre-dispatch-duplicate")
        {
            result.Success.Should().BeFalse();
            if (outcome == "outage") result.RemovalDecision!.Blockers.Should().Contain(b => b.Code.StartsWith("hnr."));
            else if (outcome == "pre-dispatch-suffix") File.ReadAllText(source + ".!qB").Should().Be("unrelated");
            File.ReadAllText(source).Should().Be("data");
            ledger.Read().Should().ContainSingle().Which.State.Should().Be("restored");
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            return;
        }
        if (outcome == "large-inventory-alias")
        {
            result.Success.Should().BeTrue();
            result.ContentPreserved.Should().BeTrue();
            result.BytesMoved.Should().Be(0);
            File.ReadAllText(source).Should().Be("data");
            File.ReadAllText(Path.Combine(_root, "sibling-alias.bin")).Should().Be("data");
            ledger.Read().Should().BeEmpty();
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
            return;
        }

        if (outcome == "refused")
        {
            result.Success.Should().BeFalse();
            result.NativeDeletionFailed.Should().BeTrue();
            result.Deferred.Should().BeTrue();
            ledger.Read().Should().ContainSingle().Which.State.Should().Be("restored");
            File.ReadAllText(source).Should().Be("data");
            TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
            _client.Setup(c => c.DeleteTorrentsAsync(It.Is<List<string>>(h => h.SequenceEqual(new[] { torrent.Hash })),
                false, It.IsAny<CancellationToken>())).ReturnsAsync(() => { _torrents.Remove(torrent); return true; });
            var recovered = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
            recovered.Success.Should().BeTrue(recovered.Error);
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Exactly(2));
            _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
            return;
        }
        var expectedSuccess = outcome is "accepted" or "large-inventory";
        before.Should().NotBeNull().And.BeEquivalentTo(new { State = "preparing" });
        atDispatch.Should().Be("data");
        result.Success.Should().Be(expectedSuccess, result.Error);
        result.BytesMoved.Should().Be(expectedSuccess || outcome == "ledger-commit-failure" ? 4 : 0);
        var entry = ledger.Read().Should().ContainSingle().Subject;
        entry.State.Should().Be(expectedSuccess ? "committed" : "needs-recovery");
        var commandKey = MaintenancePersistence.Key("one", torrent.Hash, "state-command");
        var command = JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(_db.MaintenanceState.AsNoTracking().Single(row => row.Key == commandKey).Data)!;
        command.Stage.Should().Be(outcome switch
        {
            "lost-ack" => "uncertain",
            "receipt-failure" => "dispatching",
            "partial-inventory" or "visible-after-ack" => "awaiting-observation",
            _ => "confirmed"
        });
        command.Kind.Should().Be(TorrentStateCommands.ProtectedRecycle);
        if (expectedSuccess || outcome == "ledger-commit-failure")
        {
            File.Exists(source).Should().BeFalse();
            File.ReadAllText(entry.Destination).Should().Be("data");
            if (outcome == "large-inventory")
                new FileInfo(Path.Combine(_root, "sibling-8192.bin")).Length.Should().Be(0);
            if (outcome == "ledger-commit-failure") _deletion.GetRecoveryPaths().Should().Contain(entry.Destination);
        }
        else
        {
            File.ReadAllText(source).Should().Be(outcome == "replacement" ? "new!" : "data");
            File.Exists(entry.Destination).Should().BeFalse();
            _deletion.GetRecoveryPaths().Should().Contain(source);
        }
        if (outcome == "late-suffix") File.ReadAllText(source + ".!qB").Should().Be("unrelated");
        _client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
        if (outcome == "visible-after-ack")
        {
            // Neither an unrelated native inventory nor a local observation that slips out of the selected path may replay removal.
            var unrelated = new FreeSpaceInventory();
            unrelated.ObservedClients["one"] = DateTime.UtcNow.AddSeconds(1).Ticks;
            TorrentStateCommands.ReconcileAbsent(_db, unrelated);
            TorrentStateCommands.PendingCommand(_db, torrent)!.Stage.Should().Be("awaiting-observation");
            torrent.State = "pausedUP";
        }
        if (outcome is "lost-ack" or "visible-after-ack" or "receipt-failure")
        {
            FluentActions.Invoking(() => TorrentStateCommands.RequireKnownRoutineOutcome(_db, torrent))
                .Should().Throw<TorrentProcessingDeferredException>();
            var held = await _deletion.RemoveTorrentAsync("one", torrent.Hash, true);
            held.Success.Should().BeFalse();
            // The ledger may reject an unresolved source even before reaching native command admission.
            File.Exists(source).Should().BeTrue();
        }
        else (await _deletion.RemoveTorrentAsync("one", torrent.Hash, true)).Success.Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ClearanceLostAfterRecyclingRestoresFilesAndPreservesTorrent()
    {
        AddTorrent();
        var seeding = new Mock<ISeedingService>();
        seeding.SetupSequence(s => s.CanDeleteTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true).ReturnsAsync(true).ReturnsAsync(true).ReturnsAsync(false);
        using var services = new ServiceCollection().AddSingleton(_db).AddScoped<ISeedingService>(_ => seeding.Object).BuildServiceProvider();
        var deletion = new SafeDeletionService(_registry.Object, _inventory, new PathMappingService(), _config,
            NullLogger<SafeDeletionService>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var result = await deletion.RemoveTorrentAsync("one", "abc", true);
        result.Success.Should().BeFalse();
        result.ContentPreserved.Should().BeTrue();
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    public async Task OwnedFileCleanup_UsesAllowlistIntentAndRetainsProtection(bool recovery, bool protectedOwner, bool unsafePath, bool allowed)
    {
        var torrent = AddTorrent();
        ConfigureOwnedFileExclusion();
        torrent.Ratio = 0;
        torrent.SeedingTime = 1209600;
        ClientConfig.CategorySeeding.MaxSeedingTime = 1209600;
        ClientConfig.CategorySeeding.RemoveTorrent = 2;
        var path = Path.Combine(_root, "movie.mkv");
        if (protectedOwner)
        {
            var shared = AddTorrent("shared");
            shared.State = "forcedUP";
        }
        if (recovery)
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", "abc", "recovery:ErrorRecovery"),
                new RecoveryIncident { AddedOn = torrent.AddedOn, Stage = "requested", Attempts = 1 });
        if (unsafePath) path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mkv");
        (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], path)).Should().Be(allowed);
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().Be(!allowed);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OwnedFileCleanup_NeverUnlinksUnrelatedSlashAliasOfPosixBackslashPath()
    {
        if (OperatingSystem.IsWindows()) return;
        var torrent = AddTorrent();
        ConfigureOwnedFileExclusion();
        var literal = Path.Combine(_root, @"A\B", "movie.mkv");
        var unrelated = Path.Combine(_root, "A", "B", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(literal)!);
        Directory.CreateDirectory(Path.GetDirectoryName(unrelated)!);
        File.Move(Path.Combine(_root, "movie.mkv"), literal);
        File.WriteAllText(unrelated, "fake");
        torrent.SavePath = @"/downloads/A\B";
        torrent.ContentPath = @"/downloads/A\B/movie.mkv";

        (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], unrelated)).Should().BeFalse();
        File.ReadAllText(unrelated).Should().Be("fake");
        File.ReadAllText(literal).Should().Be("data");
        var inventory = await _inventory.BuildAsync();
        inventory.Torrents.Single().Files.Single().LocalPath.Should().Be(literal);
        (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], literal)).Should().BeTrue();
        File.Exists(literal).Should().BeFalse();
        File.ReadAllText(unrelated).Should().Be("fake");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OwnedFileCleanup_HoldsFileOutsideReportedSingleFileContent()
    {
        var torrent = AddTorrent();
        ConfigureOwnedFileExclusion();
        torrent.ContentPath = "/downloads/actual.mkv";
        File.WriteAllText(Path.Combine(_root, "actual.mkv"), "actual");
        var path = Path.Combine(_root, "movie.mkv");
        (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], path)).Should().BeFalse();
        File.ReadAllText(path).Should().Be("data");
        File.ReadAllText(Path.Combine(_root, "actual.mkv")).Should().Be("actual");
    }

    [Fact]
    public async Task OwnedFileCleanupDeniesMalformedLegacyFilterEvenAfterAnotherRuleMatches()
    {
        var torrent = AddTorrent();
        ConfigureOwnedFileExclusion();
        torrent.Ratio = 0;
        torrent.SeedingTime = 1209600;
        ClientConfig.CategorySeeding.MaxSeedingTime = 1209600;
        ClientConfig.CategorySeeding.RemoveTorrent = 2;
        _config.ArrInstances["Radarr-Movies"].Torrent.FileExtensionAllowlist = ["[invalid"];
        var path = Path.Combine(_root, "movie.mkv");
        (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], path)).Should().BeFalse();
        File.ReadAllText(path).Should().Be("data");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GlobalInventory_HashAuxiliaryPathsPreserveTrailingPosixBackslash()
    {
        if (OperatingSystem.IsWindows()) return;
        var torrent = AddTorrent();
        var literal = Path.Combine(_root, @"A\");
        var alias = Path.Combine(_root, "A");
        Directory.CreateDirectory(literal);
        Directory.CreateDirectory(alias);
        File.Move(Path.Combine(_root, "movie.mkv"), Path.Combine(literal, "movie.mkv"));
        File.WriteAllText(Path.Combine(alias, "movie.mkv"), "fake");
        File.WriteAllText(Path.Combine(literal, ".abc.parts"), "owned");
        File.WriteAllText(Path.Combine(alias, ".abc.parts"), "other");
        torrent.SavePath = @"/downloads/A\";
        torrent.ContentPath = @"/downloads/A\/movie.mkv";

        var inventory = await _inventory.BuildAsync();
        inventory.LocalPathReferences.Should().ContainKey(Path.Combine(literal, ".abc.parts"));
        inventory.LocalPathReferences.Should().NotContainKey(Path.Combine(alias, ".abc.parts"));
    }

    [Fact]
    public async Task OwnedFileCleanup_PreservesSharedFileEvenWhenBothTorrentsClearProtection()
    {
        var torrent = AddTorrent();
        ConfigureOwnedFileExclusion();
        AddTorrent("shared");
        var path = Path.Combine(_root, "movie.mkv");

        (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], path)).Should().BeFalse();
        File.ReadAllText(path).Should().Be("data");
        _client.Verify(c => c.GetTorrentFilesAsync("shared", It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.GetTorrentTrackersAsync("shared", It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.GetTorrentPropertiesAsync("shared", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedFileCleanupRequiresCompletionAndHnrClearance(bool allowed)
    {
        var torrent = AddTorrent();
        ConfigureOwnedFileExclusion(); torrent.IsPrivate = true; torrent.Ratio = 1; torrent.Progress = allowed ? 1 : .5416; torrent.LastActivity = 1;
        ClientConfig.Trackers = [new() { Protection = new() { Enabled = true, CompletionMode = "ratio", AllowClientRatioClearance = true, MinimumRatio = 1 }, Uri = "https://tracker.example", }];
        _client.Setup(c => c.GetTorrentTrackersAsync("abc", It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        if (allowed) ObserveHnrThroughGrace(torrent, [new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var path = Path.Combine(_root, "movie.mkv");
        (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], path)).Should().Be(allowed);
        File.Exists(path).Should().Be(!allowed);
    }

    [Theory]
    [InlineData("client")]
    [InlineData("category")]
    [InlineData("integration")]
    [InlineData("tracker")]
    public async Task ExplicitNeverRemoveBlocksRejectionAndOwnedFileCleanup(string scope)
    {
        var torrent = AddTorrent();
        ConfigureOwnedFileExclusion();
        switch (scope)
        {
            case "client":
                ClientConfig.CategorySeeding.RemoveTorrent = -1;
                ClientConfig.CategorySeeding.Categories = [new() { Name = "movies", RemoveTorrent = 1 }];
                break;
            case "category":
                ClientConfig.CategorySeeding.Categories = [new() { Name = "movies", RemoveTorrent = -1 }];
                break;
            case "integration":
                _config.ArrInstances["Radarr-Movies"].Torrent.SeedingMode = new() { RemoveTorrent = -1 };
                break;
            case "tracker":
                ClientConfig.Trackers = [new() { Uri = "tracker.example", Priority = 1, RemoveTorrent = 1 },
                    new() { Uri = "tracker.example", RemoveTorrent = -1 }];
                _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
                break;
        }
        foreach (var intent in new[] { TorrentRemovalIntent.RejectedByAllowlist, TorrentRemovalIntent.RejectedByCustomFormat })
            (await _deletion.RemoveTorrentForIntentAsync("one", torrent.Hash, true, intent)).Success.Should().BeFalse();
        var path = Path.Combine(_root, "movie.mkv");
        (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], path)).Should().BeFalse();
        File.Exists(path).Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("readded-before", false)]
    [InlineData("readded-during", false)]
    [InlineData("ignored", false)]
    [InlineData("category", false)]
    [InlineData("shared", false)]
    [InlineData("existing-hardlink", false)]
    [InlineData("different-file", false)]
    [InlineData("filter-changed", false)]
    [InlineData("replaced-local-file", false)]
    [InlineData("ratio-reset", false)]
    public async Task OwnedFileCleanup_RevalidatesOriginalFileAndCurrentOwnershipAtDispatch(string change, bool allowed)
    {
        var torrent = AddTorrent();
        ConfigureOwnedFileExclusion();
        var expectedFile = _files[torrent.Hash][0];
        var path = Path.Combine(_root, expectedFile.Name);
        void ReplaceTorrent(Action<TorrentInfo> mutate)
        {
            var replacement = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
            replacement.ClientInstanceId = torrent.ClientInstanceId;
            replacement.EndpointBinding = torrent.EndpointBinding;
            mutate(replacement);
            _torrents.Remove(torrent);
            _torrents.Add(replacement);
        }

        if (change == "readded-before") ReplaceTorrent(t => t.AddedOn++);
        if (change == "existing-hardlink")
        {
            AddTorrent("linked", "other.mkv");
            var alias = Path.Combine(_root, "other.mkv");
            File.Delete(alias);
            await CreateFixtureHardlinkAsync(path, alias);
        }
        var seeding = new Mock<ISeedingService>();
        var inspected = false;
        seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.RejectedByAllowlist, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                inspected = true;
                switch (change)
                {
                    case "readded-during": ReplaceTorrent(t => t.AddedOn++); break;
                    case "ignored": ReplaceTorrent(t => t.Tags = TorrentInfo.ManualIgnoreTag); break;
                    case "category": ReplaceTorrent(t => t.Category = "other"); break;
                    case "shared": AddTorrent("other"); break;
                    case "different-file": _files[torrent.Hash] = [new() { Index = 1, Name = expectedFile.Name, Size = expectedFile.Size }]; break;
                    case "filter-changed": _config.ArrInstances["Radarr-Movies"].Torrent.AutoDelete = false; break;
                    case "replaced-local-file":
                        var replacement = path + ".replacement";
                        File.WriteAllText(replacement, "new!");
                        File.Move(replacement, path, overwrite: true);
                        break;
                    case "ratio-reset": ReplaceTorrent(t => t.Ratio = 0); break;
                }
            })
            .ReturnsAsync(new RemovalDecision([]));
        using var services = new ServiceCollection().AddSingleton(_db).AddScoped<ISeedingService>(_ => seeding.Object).BuildServiceProvider();
        var deletion = new SafeDeletionService(_registry.Object, _inventory, new PathMappingService(), _config,
            NullLogger<SafeDeletionService>.Instance, services.GetRequiredService<IServiceScopeFactory>());

        (await deletion.DeleteOwnedFileAsync(torrent, expectedFile, path)).Should().Be(allowed);
        if (change != "readded-before") inspected.Should().BeTrue("the race must occur during the protection check");
        File.Exists(path).Should().Be(!allowed);
        if (change == "replaced-local-file") File.ReadAllText(path).Should().Be("new!");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("selected-unavailable", false)]
    [InlineData("other-unavailable", false)]
    [InlineData("selected-unsupported", false)]
    [InlineData("other-unsupported", false)]
    [InlineData("other-io-failure", false)]
    [InlineData("independent", true)]
    [InlineData("sole-owner", true)]
    public async Task OwnedFileCleanup_RequiresIndependentFilesystemIdentityForOtherMappedOwners(string outcome, bool allowed)
    {
        var torrent = AddTorrent();
        ConfigureOwnedFileExclusion();
        var path = Path.Combine(_root, "movie.mkv");
        var otherPath = Path.Combine(_root, "other.mkv");
        if (outcome != "sole-owner") AddTorrent("other", "other.mkv");
        var reads = new List<string>();
        string? ReadIndependent(string candidate)
        {
            reads.Add(candidate);
            return outcome switch
            {
                "selected-unavailable" when candidate == path => null,
                "other-unavailable" when candidate == otherPath => null,
                "selected-unsupported" when candidate == path => throw new NotSupportedException(),
                "other-unsupported" when candidate == otherPath => throw new NotSupportedException(),
                "other-io-failure" when candidate == otherPath => throw new IOException(),
                _ => RecycleFileIdentity.ReadIndependentFile(candidate)
            };
        }

        (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], path, ReadIndependent)).Should().Be(allowed);
        File.Exists(path).Should().Be(!allowed);
        if (outcome == "sole-owner") reads.Should().BeEmpty();
        else reads.Should().Contain(path);
        if (outcome is "other-unavailable" or "other-unsupported" or "other-io-failure" or "independent") reads.Should().Contain(otherPath);
        if (outcome != "sole-owner") File.ReadAllText(otherPath).Should().Be("data");
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, "super-seeding", false)]
    [InlineData(true, "super-seeding-missing", false)]
    [InlineData(false, "super-seeding-missing", false)]
    [InlineData(true, "uploaded-missing", false)]
    [InlineData(true, "downloaded-missing", false)]
    [InlineData(true, "downloaded-changed", false)]
    [InlineData(true, "uploaded-reset", false)]
    [InlineData(true, "uploaded-increased", true)]
    [InlineData(true, "seed-time-unverified", false)]
    [InlineData(true, "seed-time-verified", true)]
    [InlineData(true, "legacy-unobserved", true)]
    [InlineData(false, "legacy-unobserved", true)]
    [InlineData(true, "unchanged", true)]
    [InlineData(false, "unchanged", true)]
    public async Task RemovalDispatch_RequiresLatestPreviouslyObservedProtectionEvidence(bool ownedFile, string change, bool allowed)
    {
        var torrent = AddTorrent();
        if (ownedFile) ConfigureOwnedFileExclusion();
        torrent.Tags = "";
        torrent.EndpointBinding = "fixture-endpoint";
        if (change != "legacy-unobserved") torrent.SuperSeeding = false;
        torrent.Uploaded = 8;
        torrent.Downloaded = 4;
        var path = Path.Combine(_root, "movie.mkv");
        var inspected = false;
        _client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            inspected = true;
            var json = Newtonsoft.Json.Linq.JObject.FromObject(torrent);
            switch (change)
            {
                case "super-seeding": json["super_seeding"] = true; break;
                case "legacy-unobserved":
                case "super-seeding-missing": json.Remove("super_seeding"); break;
                case "uploaded-missing": json.Remove("uploaded"); break;
                case "downloaded-missing": json.Remove("downloaded"); break;
                case "downloaded-changed": json["downloaded"] = 5; break;
                case "uploaded-reset": json["uploaded"] = 7; break;
                case "uploaded-increased": json["uploaded"] = 9; break;
                case "seed-time-unverified":
                case "seed-time-verified": json["seeding_time"] = -1; break;
            }
            var current = json.ToObject<TorrentInfo>()!;
            current.ClientInstanceId = torrent.ClientInstanceId;
            current.EndpointBinding = torrent.EndpointBinding;
            return current;
        });
        if (change == "seed-time-verified")
            _client.Setup(c => c.GetTorrentPropertiesAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TorrentPropertiesRecord { AdditionDate = torrent.AddedOn, SeedingTime = torrent.SeedingTime });

        if (ownedFile)
            (await _deletion.DeleteOwnedFileAsync(torrent, _files[torrent.Hash][0], path)).Should().Be(allowed);
        else
        {
            var result = await _deletion.RemoveTorrentForIntentAsync("one", torrent.Hash, false, TorrentRemovalIntent.RejectedByAllowlist);
            result.Success.Should().Be(allowed, result.Error);
        }
        inspected.Should().BeTrue("the final direct observation must occur");
        File.Exists(path).Should().Be(!ownedFile || !allowed);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
            !ownedFile && allowed ? Times.Once() : Times.Never());
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never());
    }

    private void ConfigureOwnedFileExclusion() => _config.ArrInstances["Radarr-Movies"] = new()
    {
        Category = "movies",
        Type = "radarr",
        Torrent = { AutoDelete = true, FileNameExclusionRegex = ["movie"] }
    };

    [Theory]
    [InlineData(-1, 2, false)]
    [InlineData(1, .5, false)]
    [InlineData(1, 2, true)]
    public async Task EveryRemovalRequiresSeedingPolicy(int mode, double ratio, bool allowed)
    {
        var torrent = AddTorrent(); torrent.Ratio = ratio;
        ClientConfig.CategorySeeding.RemoveTorrent = mode;
        (await _seeding.CanDeleteTorrentAsync(torrent, "CF unmet")).Should().Be(allowed);
        (await _deletion.RemoveTorrentAsync("one", "abc", false)).Success.Should().Be(allowed);
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(-1, 7200, false)]
    [InlineData(60, 1800, false)]
    [InlineData(60, 7200, true)]
    public async Task EveryIncompleteRemovalRequiresStalledGrace(int delay, int idleSeconds, bool allowed)
    {
        var torrent = AddTorrent(); torrent.Progress = .5; torrent.AmountLeft = 2; torrent.State = "stalledDL";
        torrent.LastActivity = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - idleSeconds;
        ClientConfig.CategorySeeding.StalledDelay = delay;
        (await _deletion.RemoveTorrentAsync("one", "abc", false)).Success.Should().Be(allowed);
    }

    [Theory]
    [InlineData(1, .5, 0, false)]
    [InlineData(1, 2, 0, true)]
    [InlineData(2, 2, 0, false)]
    [InlineData(2, .5, 7200, true)]
    [InlineData(3, 2, 0, true)]
    [InlineData(4, 2, 0, false)]
    [InlineData(4, 2, 7200, true)]
    public async Task FinalRemovalPreservesConfiguredRatioTimeCombination(int mode, double ratio, long seedSeconds, bool allowed)
    {
        var torrent = AddTorrent(); torrent.Ratio = ratio; torrent.SeedingTime = seedSeconds;
        ClientConfig.CategorySeeding.RemoveTorrent = mode;
        ClientConfig.CategorySeeding.MaxSeedingTime = 3600;
        (await _seeding.CanDeleteTorrentAsync(torrent, "cleanup")).Should().Be(allowed);
    }

    [Fact]
    public async Task LegacyTrackerMinimumsRemainMandatoryForCleanup()
    {
        var torrent = AddTorrent(); torrent.Tracker = "https://tracker.example/announce";
        _client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = torrent.Tracker, Status = 2 }]);
        _config.Settings.TrackerRules = [new() { TrackerUrl = "tracker.example", MinimumRatio = 3, MinimumSeedingTime = 120 }];
        (await _seeding.CanDeleteTorrentAsync(torrent, "cleanup")).Should().BeFalse();
        torrent.Ratio = 3; torrent.SeedingTime = 7200;
        (await _seeding.CanDeleteTorrentAsync(torrent, "cleanup")).Should().BeTrue();
    }

    [Fact]
    public async Task EffectiveCategoryAgeBlocksOtherwiseClearedCleanup()
    {
        var torrent = AddTorrent(); torrent.AddedOn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 300;
        ClientConfig.CategorySeeding.Categories = [new() { Name = "movies", IgnoreTorrentsYoungerThan = 3600 }];
        (await _deletion.RemoveTorrentAsync("one", "abc", false)).Success.Should().BeFalse();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ArrAgeCannotBypassLongerCategoryProtection()
    {
        var torrent = AddTorrent(); torrent.AddedOn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 300;
        ClientConfig.CategorySeeding.IgnoreTorrentsYoungerThan = 3600;
        _config.ArrInstances["Radarr-Movies"] = new() { Category = "movies", Torrent = new() { IgnoreTorrentsYoungerThan = 180 } };
        (await _seeding.CanDeleteTorrentAsync(torrent, "CF unmet")).Should().BeFalse();
    }

    [Fact]
    public async Task CandidateActivityChangesDuringInventoryBlockRemoval()
    {
        var torrent = AddTorrent();
        var inventory = await _inventory.BuildAsync();
        torrent.LastActivity = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        (await _deletion.RemoveMaintenanceTorrentAsync("one", "abc", true, inventory)).Success.Should().BeFalse();
        File.Exists(Path.Combine(_root, "movie.mkv")).Should().BeTrue();
        _client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void PublishedConfigurationAndInvalidAccountingCannotClearHnr()
    {
        var torrent = AddTorrent();
        _seeding.HnrAllowsDelete(torrent, []).Should().BeTrue();
        using (_config.BeginOperation())
        {
            _config.Apply(_config, _config.LatestRevision + 1);
            _seeding.HnrAllowsDelete(torrent, []).Should().BeFalse();
        }
        torrent.Ratio = double.NaN;
        _seeding.HnrAllowsDelete(torrent, []).Should().BeFalse();
    }

    public void Dispose()
    {
        _maintenance.Dispose(); _services.Dispose(); _db.Dispose();
        Environment.SetEnvironmentVariable("TORRENTARR_OVERRIDES_DATA_PATH", _previousDataDirectory);
        Directory.Delete(_root, true);
    }
}

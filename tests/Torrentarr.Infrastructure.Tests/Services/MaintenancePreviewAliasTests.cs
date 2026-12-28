using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class MaintenancePreviewAliasTests
{
    private const string OrphanCode = "maintenance.preview.orphan-prerequisite";
    private const string PrerequisiteCode = "maintenance.preview.operation-prerequisite";
    private const string MissingCode = "maintenance.preview.missing-file";
    private static readonly DateTime Now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("qBit-a", "QBIT-A", "qBit-ä", false, false)]
    [InlineData("qBit-a", "QBIT-A", "qBit-ä", true, false)]
    [InlineData("qBit-é", "QBIT-É", "qBit-e\u0301", false, false)]
    [InlineData("qBit-é", "QBIT-É", "qBit-e\u0301", false, true)]
    [InlineData("qBit-é", "QBIT-É", "qBit-e\u0301", true, true)]
    public async Task VerifiedOrphanPreviewAfterCaseOnlyReloadResolvesOnlyItsCoveredAliasScope(
        string oldClient, string currentClient, string distinctClient, bool stillObserved, bool duplicateAlias)
    {
        await using var fixture = await Fixture.Create(oldClient, currentClient, distinctClient);
        var old = Issue(oldClient, OrphanCode, "OrphanScan");
        var other = Issue(distinctClient, OrphanCode, "OrphanScan");
        var uncovered = Issue(oldClient, OrphanCode, "ErrorRecovery");
        fixture.Db.OperationalIssues.AddRange(old, other, uncovered);
        // SQLite's ASCII-only NOCASE permits a second Unicode case variant of the same logical issue.
        if (duplicateAlias) fixture.Db.OperationalIssues.Add(Issue(currentClient, OrphanCode, "OrphanScan"));
        await fixture.Db.SaveChangesAsync();
        fixture.Recase();
        var preview = Preview(currentClient, MaintenanceOperation.OrphanScan);
        preview.Operations.Add(MaintenanceOperation.HardlinkAudit);
        preview.OperationResults.Add(new() { ClientInstanceId = currentClient, Operation = MaintenanceOperation.HardlinkAudit, State = "blocked" });
        if (stillObserved)
            preview.Diagnostics.Add(new() { ClientInstanceId = oldClient, Code = "orphan-prerequisite" });
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(preview, fixture.Services, default,
            new HashSet<string> { currentClient }, Now);

        var rows = await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Where(i => i.Code == OrphanCode && i.SubjectId == "OrphanScan"
                && i.ClientInstance.Equals(currentClient, StringComparison.OrdinalIgnoreCase))
            .Should().OnlyContain(i => stillObserved ? i.ResolvedAt == null : i.ResolvedAt != null);
        rows.Single(i => i.Id == other.Id).ResolvedAt.Should().BeNull();
        rows.Single(i => i.Id == uncovered.Id).ResolvedAt.Should().BeNull();
        var repaired = await fixture.Db.OperationalRepairAttempts.AsNoTracking().Select(a => a.IssueId).ToListAsync();
        repaired.Should().NotContain(other.Id).And.NotContain(uncovered.Id);
        repaired.Contains(old.Id).Should().Be(!stillObserved);
    }

    [Fact]
    public async Task VerificationWatermarkRetainsNewerAliasObservation()
    {
        const string oldClient = "qBit-é", currentClient = "QBIT-É";
        await using var fixture = await Fixture.Create(oldClient, currentClient);
        var old = Issue(oldClient, OrphanCode, "OrphanScan");
        var newer = Issue(currentClient, OrphanCode, "OrphanScan");
        newer.LastObserved = Now.AddSeconds(1);
        fixture.Db.OperationalIssues.AddRange(old, newer);
        await fixture.Db.SaveChangesAsync();
        fixture.Recase();
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(Preview(currentClient, MaintenanceOperation.OrphanScan),
            fixture.Services, default, new HashSet<string> { currentClient }, Now);
        var rows = await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Single(i => i.Id == old.Id).ResolvedAt.Should().NotBeNull();
        rows.Single(i => i.Id == newer.Id).ResolvedAt.Should().BeNull();
        (await fixture.Db.OperationalRepairAttempts.AsNoTracking().Select(a => a.IssueId).ToListAsync()).Should().Equal(old.Id);
    }

    [Theory]
    [InlineData(OrphanCode)]
    [InlineData(PrerequisiteCode)]
    public async Task ScopedPrerequisitePreviewResolvesOnlyAffectedOperations(string code)
    {
        const string oldClient = "qBit-é", currentClient = "QBIT-É";
        const string selection = "OrphanScan,UnregisteredCleanup,AutomaticManagement,RepairPaused,ErrorRecovery";
        await using var fixture = await Fixture.Create(oldClient, currentClient);
        var old = Issue(oldClient, code, selection);
        old.EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(Operations: ["OrphanScan"]));
        var alias = Issue(currentClient, code, selection);
        alias.EvidenceJson = old.EvidenceJson;
        var unrelated = Issue(oldClient, PrerequisiteCode, "OrphanScan,ErrorRecovery");
        unrelated.EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(Operations: ["ErrorRecovery"]));
        fixture.Db.OperationalIssues.AddRange(old, alias, unrelated);
        await fixture.Db.SaveChangesAsync();
        fixture.Recase();

        var preview = Preview(currentClient, MaintenanceOperation.OrphanScan);
        preview.OperationResults[0].State = "partial";
        preview.OperationResults[0].Reason = MaintenanceCoordinator.OrphanScanDeferredReason;
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(preview, fixture.Services, default, verificationStarted: Now);

        var rows = await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Where(i => i.Id == old.Id || i.Id == alias.Id).Should().OnlyContain(i => i.ResolvedAt != null);
        rows.Single(i => i.Id == unrelated.Id).ResolvedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(OrphanCode)]
    [InlineData(PrerequisiteCode)]
    public async Task ScopedPrerequisitePreviewDoesNotResolveMalformedHistoricalSelection(string code)
    {
        const string client = "qBit-a";
        await using var fixture = await Fixture.Create(client, client);
        var old = Issue(client, code, "OrphanScan,999");
        old.EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(Operations: ["OrphanScan"]));
        fixture.Db.OperationalIssues.Add(old);
        await fixture.Db.SaveChangesAsync();
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(Preview(client, MaintenanceOperation.OrphanScan),
            fixture.Services, default, verificationStarted: Now);
        (await fixture.Db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{broken")]
    [InlineData("{\"Operations\":[]}")]
    [InlineData("{\"Operations\":[null]}")]
    [InlineData("{\"Operations\":[\"HardlinkAudit\"]}")]
    [InlineData("{\"Operations\":[\"OrphanScan\",\"ErrorRecovery\"]}")]
    [InlineData("{\"Operations\":[\"0\"]}")]
    public async Task EveryPrerequisiteAliasNeedsReadableAffectedScopeCoveredByPreview(string? otherEvidence)
    {
        const string oldClient = "qBit-é", currentClient = "QBIT-É";
        const string selection = "OrphanScan,ErrorRecovery";
        await using var fixture = await Fixture.Create(oldClient, currentClient);
        foreach (var code in new[] { OrphanCode, PrerequisiteCode })
        {
            var old = Issue(oldClient, code, selection);
            old.EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(Operations: ["OrphanScan"]));
            var alias = Issue(currentClient, code, selection);
            alias.EvidenceJson = otherEvidence;
            fixture.Db.OperationalIssues.AddRange(old, alias);
        }
        await fixture.Db.SaveChangesAsync();
        fixture.Recase();
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(Preview(currentClient, MaintenanceOperation.OrphanScan),
            fixture.Services, default, verificationStarted: Now);
        (await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i => i.ResolvedAt == null);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("{}", true)]
    [InlineData("{broken", false)]
    [InlineData("{\"Operations\":[]}", false)]
    public async Task MissingPrerequisiteScopeFallsBackToCompleteHistoricalSelectionButMalformedDoesNot(string? evidence, bool resolved)
    {
        const string client = "qBit-a";
        await using var fixture = await Fixture.Create(client, client);
        foreach (var code in new[] { OrphanCode, PrerequisiteCode })
        {
            var old = Issue(client, code, "OrphanScan,ErrorRecovery");
            old.EvidenceJson = evidence;
            fixture.Db.OperationalIssues.Add(old);
        }
        await fixture.Db.SaveChangesAsync();
        var preview = Preview(client, MaintenanceOperation.OrphanScan);
        preview.Operations.Add(MaintenanceOperation.ErrorRecovery);
        preview.OperationResults.Add(new() { ClientInstanceId = client, Operation = MaintenanceOperation.ErrorRecovery, State = "ready" });
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(preview, fixture.Services, default, verificationStarted: Now);
        (await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i => resolved ? i.ResolvedAt != null : i.ResolvedAt == null);
    }

    [Fact]
    public async Task PrerequisiteAliasScopeNeedsEveryAffectedOperationResultNotJustSelection()
    {
        const string oldClient = "qBit-é", currentClient = "QBIT-É";
        const string selection = "OrphanScan,ErrorRecovery";
        await using var fixture = await Fixture.Create(oldClient, currentClient);
        var old = Issue(oldClient, PrerequisiteCode, selection);
        old.EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(Operations: ["OrphanScan"]));
        var alias = Issue(currentClient, PrerequisiteCode, selection);
        alias.EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(Operations: ["ErrorRecovery"]));
        fixture.Db.OperationalIssues.AddRange(old, alias);
        await fixture.Db.SaveChangesAsync();
        fixture.Recase();
        var preview = Preview(currentClient, MaintenanceOperation.OrphanScan);
        preview.Operations.Add(MaintenanceOperation.ErrorRecovery);
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(preview, fixture.Services, default, verificationStarted: Now);
        (await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i => i.ResolvedAt == null);

        preview.OperationResults.Add(new() { ClientInstanceId = currentClient, Operation = MaintenanceOperation.ErrorRecovery, State = "ready" });
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(preview, fixture.Services, default, verificationStarted: Now.AddSeconds(1));
        (await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i => i.ResolvedAt != null);
    }

    [Theory]
    [InlineData("blocked", null, 0, 0)]
    [InlineData("partial", MaintenanceCoordinator.OrphanScanIncompleteSweepReason, 0, 0)]
    [InlineData("ready", "Orphan action budget is zero.", 0, 0)]
    [InlineData("partial", MaintenanceCoordinator.OrphanScanDeferredReason, 1, 0)]
    [InlineData("partial", MaintenanceCoordinator.OrphanScanDeferredReason, 0, 1)]
    public async Task ScopedPrerequisitePreviewCannotResolveIncompleteOrBlockedOrphanSweep(string state, string? reason, int blocked, int uninspectable)
    {
        const string client = "qBit-a";
        await using var fixture = await Fixture.Create(client, client);
        foreach (var code in new[] { OrphanCode, PrerequisiteCode })
        {
            var old = Issue(client, code, "OrphanScan,ErrorRecovery");
            old.EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(Operations: ["OrphanScan"]));
            fixture.Db.OperationalIssues.Add(old);
        }
        await fixture.Db.SaveChangesAsync();
        var preview = Preview(client, MaintenanceOperation.OrphanScan);
        var result = preview.OperationResults[0];
        result.State = state;
        result.Reason = reason;
        result.BlockedActions = blocked;
        result.Uninspectable = uninspectable;
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(preview, fixture.Services, default, verificationStarted: Now);
        (await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i => i.ResolvedAt == null);
    }

    [Fact]
    public void SuccessfulScanCannotClearDiagnosticOrFailedScanUnderAnotherAlias()
    {
        var preview = Preview("QBIT-É", MaintenanceOperation.OrphanScan);
        preview.Diagnostics.Add(new() { ClientInstanceId = "qBit-é", Code = "orphan-prerequisite" });
        MaintenanceCoordinator.CanResolvePreviewIssue(OrphanCode, "QBIT-É", preview).Should().BeFalse();
        preview.Diagnostics.Clear();
        preview.OperationResults.Add(new() { ClientInstanceId = "qBit-é", Operation = MaintenanceOperation.OrphanScan, State = "blocked" });
        MaintenanceCoordinator.CanResolvePreviewIssue(OrphanCode, "QBIT-É", preview).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryHistoricalMissingFileAliasNeedsVerifiedEvidenceBeforeRecovery(bool periodic)
    {
        const string oldClient = "qBit-é", currentClient = "QBIT-É", otherClient = "qBit-ë";
        await using var fixture = await Fixture.Create(oldClient, currentClient, otherClient);
        var verified = Missing(currentClient, "/downloads/verified.mkv");
        var stillMissing = Missing(oldClient, "/downloads/still-missing.mkv");
        var unrelated = Missing(otherClient, "/downloads/verified.mkv");
        fixture.Db.OperationalIssues.AddRange(verified, stillMissing, unrelated);
        await fixture.Db.SaveChangesAsync();
        fixture.Recase();
        fixture.Inventory = Inventory(currentClient, missing: true);
        OperationalIssueMonitor.CanVerifyMissingFiles(verified, fixture.Inventory).Should().BeTrue();
        OperationalIssueMonitor.CanVerifyMissingFiles(stillMissing, fixture.Inventory).Should().BeFalse();
        using var monitor = new OperationalIssueMonitor(fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Reporter, fixture.Config, NullLogger<OperationalIssueMonitor>.Instance);
        async Task Check(DateTime started)
        {
            fixture.Clock = started.AddMinutes(1);
            if (periodic) await monitor.RecheckPreviewIssuesAsync(started, default);
            else await MaintenanceCoordinator.ObservePreviewIssuesAsync(Preview(currentClient, MaintenanceOperation.HardlinkAudit),
                fixture.Services, default, fixture.Inventory.InspectedClients, started, fixture.Inventory);
        }
        await Check(Now);
        (await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i => i.ResolvedAt == null);
        if (periodic)
            (await fixture.Db.OperationalRepairAttempts.AsNoTracking().Where(a => a.Outcome == "not-verified")
                .Select(a => a.IssueId).ToListAsync()).Should().BeEquivalentTo([verified.Id, stillMissing.Id]);
        else
        {
            // A successful summary without the affected paths is not missing-file verification.
            await MaintenanceCoordinator.ObservePreviewIssuesAsync(Preview(currentClient, MaintenanceOperation.HardlinkAudit),
                fixture.Services, default, fixture.Inventory.InspectedClients, Now.AddSeconds(1));
            (await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i => i.ResolvedAt == null);
        }
        fixture.Inventory = Inventory(currentClient, missing: false);
        await Check(Now.AddMinutes(2));
        if (periodic) await Check(Now.AddMinutes(4)); // the unrelated client has its own prioritized retry
        var rows = await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Where(i => i.Id != unrelated.Id).Should().OnlyContain(i => i.ResolvedAt != null);
        rows.Single(i => i.Id == unrelated.Id).ResolvedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(false, "{broken")]
    [InlineData(false, "{\"AffectedFiles\":1,\"AffectedTorrents\":1,\"Files\":[null]}")]
    [InlineData(false, "null")]
    [InlineData(false, "{\"AffectedFiles\":1,\"AffectedTorrents\":1,\"Files\":[{\"TorrentHash\":\"fixture-hash\"}]}")]
    [InlineData(true, "{broken")]
    [InlineData(true, "{\"AffectedFiles\":1,\"AffectedTorrents\":1,\"Files\":[null]}")]
    [InlineData(true, "null")]
    [InlineData(true, "{\"AffectedFiles\":1,\"AffectedTorrents\":1,\"Files\":[{\"TorrentHash\":\"fixture-hash\"}]}")]
    public async Task MalformedMissingFileEvidenceHoldsOnlyItsOwnAliasGroup(bool periodic, string malformed)
    {
        const string oldClient = "qBit-é", currentClient = "QBIT-É", otherClient = "qBit-ë";
        await using var fixture = await Fixture.Create(oldClient, currentClient, otherClient);
        var corrupt = Missing(oldClient, "/downloads/verified.mkv");
        corrupt.EvidenceJson = malformed;
        var sameAlias = Missing(currentClient, "/downloads/verified.mkv");
        var independent = Missing(currentClient, "/downloads/verified.mkv");
        independent.SubjectId = "OrphanScan";
        var other = Missing(otherClient, "/downloads/verified.mkv");
        fixture.Db.OperationalIssues.AddRange(corrupt, sameAlias, independent, other);
        await fixture.Db.SaveChangesAsync();
        fixture.Recase();

        // The independently verified path is healthy, but another expected-missing file remains.
        fixture.Inventory = Inventory(currentClient, missing: true);
        var otherInventory = Inventory(otherClient, missing: false);
        fixture.Inventory.InspectedClients.Add(otherClient);
        fixture.Inventory.Torrents.AddRange(otherInventory.Torrents);
        using var monitor = new OperationalIssueMonitor(fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Reporter, fixture.Config, NullLogger<OperationalIssueMonitor>.Instance);
        if (periodic)
        {
            await monitor.RecheckPreviewIssuesAsync(Now, default);
            await monitor.RecheckPreviewIssuesAsync(Now.AddSeconds(1), default);
        }
        else
        {
            var preview = Preview(currentClient, MaintenanceOperation.HardlinkAudit);
            preview.Operations.Add(MaintenanceOperation.OrphanScan);
            preview.OperationResults.Add(new() { ClientInstanceId = currentClient, Operation = MaintenanceOperation.OrphanScan, State = "ready" });
            preview.OperationResults.Add(new() { ClientInstanceId = otherClient, Operation = MaintenanceOperation.HardlinkAudit, State = "ready" });
            await MaintenanceCoordinator.ObservePreviewIssuesAsync(preview, fixture.Services, default,
                fixture.Inventory.InspectedClients, Now, fixture.Inventory);
        }
        var rows = await fixture.Db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Where(i => i.Id == corrupt.Id || i.Id == sameAlias.Id).Should().OnlyContain(i => i.ResolvedAt == null);
        rows.Single(i => i.Id == corrupt.Id).EvidenceJson.Should().Be(malformed);
        rows.Where(i => i.Id == independent.Id || i.Id == other.Id).Should().OnlyContain(i => i.ResolvedAt != null);
        if (periodic)
            (await fixture.Db.OperationalRepairAttempts.AsNoTracking().Where(a => a.Outcome == "not-verified")
                .Select(a => a.IssueId).ToListAsync()).Should().BeEquivalentTo([corrupt.Id, sameAlias.Id]);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"AffectedFiles\":1,\"AffectedTorrents\":1,\"Files\":[null]}")]
    [InlineData("{\"AffectedFiles\":1,\"AffectedTorrents\":1,\"Files\":[{\"TorrentHash\":\"fixture-hash\"}]}")]
    public async Task SingleUnreadableMissingFileIssueRequiresFullInventoryAndStaysOpen(string malformed)
    {
        const string client = "qBit-a";
        await using var fixture = await Fixture.Create(client, client);
        var issue = Missing(client, "/downloads/verified.mkv");
        issue.EvidenceJson = malformed;
        fixture.Db.OperationalIssues.Add(issue);
        await fixture.Db.SaveChangesAsync();
        fixture.Inventory = Inventory(client, missing: false);
        using var monitor = new OperationalIssueMonitor(fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Reporter, fixture.Config, NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.RecheckPreviewIssuesAsync(Now, default);
        Mock.Get(fixture.Services.GetRequiredService<ITorrentInventoryService>()).Verify(m => m.CollectAsync(
            It.IsAny<IReadOnlyDictionary<string, InventoryRequirements>>(), It.IsAny<CancellationToken>(), null), Times.Once);
        var row = await fixture.Db.OperationalIssues.AsNoTracking().SingleAsync();
        row.ResolvedAt.Should().BeNull();
        row.EvidenceJson.Should().Be(malformed);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("{}", true)]
    [InlineData("null", false)]
    [InlineData("{broken", false)]
    [InlineData("{\"Files\":[null]}", false)]
    [InlineData("{\"Operations\":[null]}", false)]
    [InlineData("{\"TorrentHashes\":[null]}", false)]
    [InlineData("{\"AffectedArrInstances\":[null]}", false)]
    [InlineData("{\"Removal\":{\"Blockers\":null}}", false)]
    [InlineData("{\"Removal\":{\"Blockers\":[null]}}", false)]
    public void VerificationReadDistinguishesAbsentEvidenceFromCorruptProof(string? json, bool valid)
    {
        var issue = new OperationalIssue { EvidenceJson = json };
        issue.TryReadVerificationEvidence(out var evidence).Should().Be(valid);
        if (!valid || json == null) evidence.Should().BeNull();
        else evidence.Should().NotBeNull();
        issue.EvidenceJson.Should().Be(json);
    }

    private static MaintenancePlan Preview(string client, MaintenanceOperation operation) => new()
    {
        Operations = [operation],
        OperationResults = [new() { ClientInstanceId = client, Operation = operation, State = "ready" }]
    };

    private static OperationalIssue Issue(string client, string code, string subject) => new()
    {
        Code = code,
        ClientInstance = client,
        SubjectType = "preview",
        SubjectId = subject,
        FirstObserved = Now.AddMinutes(-2),
        LastObserved = Now.AddMinutes(-1)
    };

    private const string Hash = "fixture-hash";
    private static OperationalIssue Missing(string client, string path)
    {
        var issue = Issue(client, MissingCode, "HardlinkAudit");
        issue.EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(AffectedFiles: 1, AffectedTorrents: 1,
            Files: [new MaintenanceDiagnosticExample(Hash, "fixture", path, null)]));
        return issue;
    }

    private static TorrentInventory Inventory(string client, bool missing) => new()
    {
        InspectedClients = { client },
        Torrents = [new()
        {
            Torrent = new() { Hash = Hash, ClientInstanceId = client },
            Client = new(new TorrentClientIdentity(client, "qbittorrent"), TorrentClientCapabilities.QBittorrent),
            RecycleFilesComplete = true,
            Files = [new() { File = new() { Name = "still-missing.mkv" }, ClientPath = "/downloads/still-missing.mkv", ExpectedMissing = missing }]
        }]
    };

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly IServiceScope _scope;
        private readonly string _old, _current;
        internal DateTime Clock { get; set; } = Now.AddMinutes(1);
        internal TorrentInventory Inventory { get; set; } = new();
        internal TorrentarrConfig Config { get; } = new();
        internal ServiceProvider Services { get; }
        internal TorrentarrDbContext Db { get; }
        internal IOperationalIssueReporter Reporter => Services.GetRequiredService<IOperationalIssueReporter>();

        private Fixture(string oldClient, string currentClient, string? other)
        {
            _old = oldClient;
            _current = currentClient;
            _connection.Open();
            Config.TorrentClients[oldClient] = new() { Host = "fixture" };
            if (other != null) Config.TorrentClients[other] = new() { Host = "other" };
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => new DateTimeOffset(Clock));
            var inventory = new Mock<ITorrentInventoryService>();
            inventory.Setup(m => m.CollectAsync(It.IsAny<IReadOnlyDictionary<string, InventoryRequirements>>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>())).ReturnsAsync(() => Inventory);
            Services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(_connection))
                .AddSingleton(inventory.Object)
                .AddSingleton<IOperationalIssueReporter>(sp => new OperationalIssueReporter(sp.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<OperationalIssueReporter>.Instance, Config, clock.Object)).BuildServiceProvider();
            _scope = Services.CreateScope();
            Db = _scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        }

        internal static async Task<Fixture> Create(string oldClient, string currentClient, string? other = null)
        {
            var fixture = new Fixture(oldClient, currentClient, other);
            await fixture.Db.Database.EnsureCreatedAsync();
            return fixture;
        }

        internal void Recase()
        {
            var replacement = new TorrentarrConfig();
            foreach (var (id, value) in Config.TorrentClients)
                replacement.TorrentClients[id == _old ? _current : id] = value;
            Config.Apply(replacement, 1);
        }

        public async ValueTask DisposeAsync()
        {
            _scope.Dispose();
            await Services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}

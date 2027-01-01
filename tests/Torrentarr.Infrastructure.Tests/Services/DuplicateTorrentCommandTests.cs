using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class DuplicateTorrentCommandTests
{
    private static readonly string Proof = new string('D', 64) + ":" + new string('E', 64);
    private static readonly string TrackerTarget = Newtonsoft.Json.JsonConvert.SerializeObject(new TorrentStateCommands.NativePolicyTarget([new string('A', 64)]));
    private static readonly string ShareTarget = Newtonsoft.Json.JsonConvert.SerializeObject(new TorrentStateCommands.NativePolicyTarget(Ratio: 1, SeedingMinutes: 10));

    private static TorrentInfo Item(string client, char hash, char endpoint = 'A') => new()
    {
        ClientInstanceId = client,
        Hash = new string(hash, 40),
        EndpointBinding = new string(endpoint, 64),
        AddedOn = 1,
        Category = "fixture",
        SavePath = "/downloads",
        ContentPath = "/downloads/file",
        Tags = "",
        Progress = 1,
        AmountLeft = 0,
        CompletionOn = 2,
        State = "stalledUP"
    };

    private static TorrentarrDbContext Database()
    {
        var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        return db;
    }

    [Fact]
    public void ConflictingSurvivorCommandCannotPartiallyAdmitRemoval()
    {
        using var db = Database();
        var candidate = Item("client", 'a');
        var survivor = Item("client", 'b');
        TorrentStateCommands.TryDispatch(db, survivor, TorrentStateCommands.Delete).Should().NotBeNull();
        TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof).Should().BeNull();
        TorrentStateCommands.PendingCommand(db, candidate).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativePolicyMutationAndDuplicatePairAdmissionAreMutuallyExclusive(bool policyFirst)
    {
        using var db = Database();
        var candidate = Item("left", 'a');
        var survivor = Item("right", 'b', 'B');
        var alias = Item("right-alias", 'b', 'B');
        if (policyFirst)
        {
            var command = TorrentStateCommands.TryDispatchNativePolicy(db, alias, TorrentStateCommands.NativeTrackerAdd, TrackerTarget);
            command.Should().NotBeNull();
            TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof).Should().BeNull();
            TorrentStateCommands.RecordOutcome(db, command!, "uncertain");
            var pending = TorrentStateCommands.PendingNativePolicyCommand(db, survivor)!;
            TorrentStateCommands.ObserveNativePolicy(db, survivor, pending, pending.RecordedAt).Should().BeFalse();
            TorrentStateCommands.ObserveNativePolicy(db, survivor, pending, DateTime.UtcNow.AddSeconds(1).Ticks).Should().BeTrue();
            TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof).Should().NotBeNull();
        }
        else
        {
            var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof);
            pair.Should().NotBeNull();
            TorrentStateCommands.TryDispatchNativePolicy(db, alias, TorrentStateCommands.NativeShareLimit, ShareTarget).Should().BeNull();
            TorrentStateCommands.TryDispatchNativePolicy(db, candidate, TorrentStateCommands.NativeTrackerRemove, TrackerTarget).Should().BeNull();
            TorrentStateCommands.TryDispatchNativePolicy(db, Item("independent", 'b', 'C'), TorrentStateCommands.NativeTrackerAdd, TrackerTarget).Should().NotBeNull();
            TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "not-dispatched");
            TorrentStateCommands.TryDispatchNativePolicy(db, alias, TorrentStateCommands.NativeShareLimit, ShareTarget).Should().NotBeNull();
        }
    }

    [Fact]
    public void UnreadableNativePolicyReceiptRetainsExactEndpointScopeAndDiagnostic()
    {
        using var db = Database();
        var target = Item("client", 'a');
        var key = MaintenancePersistence.Key("", target.Hash, "endpoint:" + target.EndpointBinding + "|native-policy-command");
        db.MaintenanceState.Add(new() { Key = key, Data = "{invalid" }); db.SaveChanges();
        var hold = TorrentStateCommands.PendingNativePolicyCommand(db, target);
        TorrentStateCommands.IsUnreadableNativePolicy(hold).Should().BeTrue();
        TorrentStateCommands.TryDispatchNativePolicy(db, target, TorrentStateCommands.NativeTrackerAdd, TrackerTarget).Should().BeNull();
        TorrentStateCommands.PendingNativePolicyCommand(db, Item("different", 'a', 'B')).Should().BeNull();
        var diagnostic = TorrentStateCommands.NativePolicyUnreadableIssue(target);
        diagnostic.Code.Should().Be(TorrentStateCommands.NativePolicyUnreadableCode);
        diagnostic.SubjectId.Should().Be(target.EndpointBinding + ":" + target.Hash.ToUpperInvariant());
        diagnostic.Evidence!.AffectedTorrents.Should().Be(1);
        MaintenancePersistence.ReadRaw(db, key).Should().Be("{invalid");
    }

    [Theory]
    [InlineData("Stage", "unknown")]
    [InlineData("ActionId", "")]
    [InlineData("EndpointBinding", "wrong-endpoint")]
    [InlineData("TargetCategory", "")]
    [InlineData("TargetCategory", "not JSON")]
    [InlineData("TargetCategory", "{}")]
    [InlineData("TargetCategory", "{\"SuperSeeding\":true}")]
    [InlineData("PairKey", "unexpected-pair")]
    public void ParseableNativePolicyEvidenceWithInvalidScopeOrStageRemainsHeld(string field, string value)
    {
        using var db = Database();
        var target = Item("client", 'a');
        var command = TorrentStateCommands.TryDispatchNativePolicy(db, target, TorrentStateCommands.NativeTrackerAdd, TrackerTarget);
        command.Should().NotBeNull();
        var corrupt = Newtonsoft.Json.Linq.JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(command!.Receipt));
        corrupt[field] = value; MaintenancePersistence.Write(db, command.Key, corrupt);
        var raw = MaintenancePersistence.ReadRaw(db, command.Key);
        TorrentStateCommands.IsUnreadableNativePolicy(TorrentStateCommands.PendingNativePolicyCommand(db, target)).Should().BeTrue();
        TorrentStateCommands.HasUnreadableNativePolicyEvidence(db, target.EndpointBinding!, target.Hash).Should().BeTrue();
        TorrentStateCommands.TryDispatchNativePolicy(db, target, TorrentStateCommands.NativeTrackerAdd, TrackerTarget).Should().BeNull();
        MaintenancePersistence.ReadRaw(db, command.Key).Should().Be(raw);
    }

    [Fact]
    public async Task UnreadableNativePolicyIssueClearsOnlyAfterRestoredEvidenceIsIndependentlyVerified()
    {
        using var db = Database(); var target = Item("client", 'a');
        var command = TorrentStateCommands.TryDispatchNativePolicy(db, target, TorrentStateCommands.NativeTrackerAdd, TrackerTarget)!;
        TorrentStateCommands.RecordOutcome(db, command, "uncertain");
        var restored = TorrentStateCommands.PendingNativePolicyCommand(db, target)!;
        var issueReport = TorrentStateCommands.NativePolicyUnreadableIssue(target);
        db.OperationalIssues.Add(new()
        {
            Code = issueReport.Code,
            Category = issueReport.Category,
            ClientInstance = issueReport.ClientInstance,
            SubjectType = issueReport.SubjectType,
            SubjectId = issueReport.SubjectId,
            FirstObserved = DateTime.UtcNow.AddMinutes(-1),
            LastObserved = DateTime.UtcNow.AddMinutes(-1)
        });
        db.SaveChanges();
        db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={"{invalid"} WHERE Key={command.Key}");
        var issues = new Mock<IOperationalIssueReporter>();
        issues.Setup(i => i.ResolveVerifiedAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        await MaintenanceCoordinator.ResolveSettledNativeMutationIssuesAsync(db, issues.Object, default);
        issues.Verify(i => i.ResolveVerifiedAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        MaintenancePersistence.Write(db, command.Key, restored);
        await MaintenanceCoordinator.ResolveSettledNativeMutationIssuesAsync(db, issues.Object, default);
        issues.Verify(i => i.ResolveVerifiedAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        TorrentStateCommands.ObserveNativePolicy(db, target, restored, DateTime.UtcNow.AddSeconds(1).Ticks).Should().BeTrue();
        await MaintenanceCoordinator.ResolveSettledNativeMutationIssuesAsync(db, issues.Object, default);
        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == issueReport.Code && r.SubjectId == issueReport.SubjectId),
            It.IsAny<DateTime>(), "Repaired native policy evidence independently verified.", It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task NativePolicyPruningKeepsCorruptTerminalLookingEvidence()
    {
        using var db = Database(); var now = DateTimeOffset.UtcNow;
        var valid = TorrentStateCommands.TryDispatchNativePolicy(db, Item("client", 'a'), TorrentStateCommands.NativeTrackerAdd, TrackerTarget)!;
        var corrupt = TorrentStateCommands.TryDispatchNativePolicy(db, Item("client", 'b'), TorrentStateCommands.NativeTrackerAdd, TrackerTarget)!;
        MaintenancePersistence.Write(db, valid.Key, valid.Receipt with { Stage = "confirmed", RecordedAt = now.AddDays(-8).UtcTicks });
        MaintenancePersistence.Write(db, corrupt.Key, corrupt.Receipt with { Stage = "confirmed", RecordedAt = now.AddDays(-8).UtcTicks, ActionId = "" });
        (await ArrActivityCollector.PruneCommandReceiptsAsync(db, now)).Should().Be(1);
        MaintenancePersistence.ReadRaw(db, valid.Key).Should().BeNull();
        MaintenancePersistence.ReadRaw(db, corrupt.Key).Should().NotBeNull();
        TorrentStateCommands.IsUnreadableNativePolicy(TorrentStateCommands.PendingNativePolicyCommand(db, Item("client", 'b'))).Should().BeTrue();
    }

    [Fact]
    public void NativePolicyNamespaceCannotCollideWithValidClientId()
    {
        using var db = Database();
        var torrent = Item("$native-policy", 'a');
        var state = TorrentStateCommands.TryDispatch(db, torrent, TorrentStateCommands.RoutinePause);
        var policy = TorrentStateCommands.TryDispatchNativePolicy(db, torrent, TorrentStateCommands.NativeTrackerAdd, TrackerTarget);
        state.Should().NotBeNull(); policy.Should().NotBeNull();
        policy!.Key.Should().NotBe(state!.Key);
        TorrentStateCommands.PendingCommand(db, torrent)!.Kind.Should().Be(TorrentStateCommands.RoutinePause);
        TorrentStateCommands.PendingNativePolicyCommand(db, torrent)!.Kind.Should().Be(TorrentStateCommands.NativeTrackerAdd);
    }

    [Theory]
    [InlineData("dispatching", false)]
    [InlineData("uncertain", true)]
    public async Task OverduePolicyHoldIsVisibleEvenWithoutVerifiableCurrentIncarnationOrOutcome(string stage, bool older)
    {
        using var db = Database(); var expected = Item("client", 'a'); expected.AddedOn = 2;
        var command = TorrentStateCommands.TryDispatchNativePolicy(db, expected, TorrentStateCommands.NativeTrackerAdd, TrackerTarget)!;
        MaintenancePersistence.Write(db, command.Key, command.Receipt with { Stage = stage, RecordedAt = DateTime.UtcNow.AddMinutes(-11).Ticks });
        var observed = Item("client", 'a'); observed.AddedOn = older ? 1 : 2;
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture" };
        var registry = new Mock<ITorrentClientRegistry>(); var client = new Mock<ITorrentClient>();
        registry.Setup(x => x.GetClient("client")).Returns(client.Object);
        var issues = new Mock<IOperationalIssueReporter>();
        issues.Setup(i => i.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var service = new SeedingService(Microsoft.Extensions.Logging.Abstractions.NullLogger<SeedingService>.Instance,
            db, config, registry.Object, issues: issues.Object);
        await service.ReconcileNativePolicyAsync(client.Object, observed, default);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == TorrentStateCommands.NativePolicyIssueCode
            && r.SubjectId == command.Receipt.ActionId), It.IsAny<CancellationToken>()), Times.Once());
        TorrentStateCommands.PendingNativePolicyCommand(db, observed)!.Stage.Should().Be(stage);
        client.Verify(x => x.AddTrackersAsync(It.IsAny<string>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task ExitedNativePolicyMutationRequiresFreshNativeObservation()
    {
        using var db = Database();
        var target = Item("client", 'a');
        var command = TorrentStateCommands.TryDispatchNativePolicy(db, target, TorrentStateCommands.NativeTrackerAdd, TrackerTarget);
        command.Should().NotBeNull();
        var owner = Guid.NewGuid().ToString("N");
        MaintenancePersistence.Write(db, command!.Key, command.Receipt with { Owner = owner });
        var exited = DateTime.UtcNow.Ticks;
        (await TorrentStateCommands.MarkExitedWorkerCommandsUncertainAsync(db, owner, exited, default)).Should().Be(1);
        var pending = TorrentStateCommands.PendingNativePolicyCommand(db, target)!;
        pending.Stage.Should().Be("uncertain");
        TorrentStateCommands.ObserveNativePolicy(db, target, pending, exited).Should().BeFalse();
        TorrentStateCommands.ObserveNativePolicy(db, target, pending, exited + 1).Should().BeTrue();
        TorrentStateCommands.PendingNativePolicyCommand(db, target).Should().BeNull();
    }

    [Theory]
    [InlineData("newer", true)]
    [InlineData("absent", true)]
    [InlineData("same", false)]
    [InlineData("unknown-added", false)]
    [InlineData("different-endpoint", false)]
    [InlineData("active-dispatch", false)]
    public void NativePolicyReceiptRetiresOnlyAfterAuthoritativeSupersession(string mode, bool clears)
    {
        using var db = Database();
        var prior = Item("client", 'a');
        var command = TorrentStateCommands.TryDispatchNativePolicy(db, prior, TorrentStateCommands.NativeTrackerAdd, TrackerTarget);
        command.Should().NotBeNull();
        if (mode != "active-dispatch") TorrentStateCommands.RecordOutcome(db, command!, "uncertain");
        var pending = TorrentStateCommands.PendingNativePolicyCommand(db, prior)!;
        var inventory = new FreeSpaceInventory();
        var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
        var endpoint = mode == "different-endpoint" ? 'B' : 'A';
        var current = Item("alias", 'a', endpoint);
        current.AddedOn = mode == "newer" ? 2 : mode == "unknown-added" ? 0 : 1;
        inventory.ObservedClients["alias"] = observed;
        inventory.ObservedEndpoints["alias"] = current.EndpointBinding;
        if (mode is "same" or "unknown-added" or "newer") inventory.Torrents.Add(new("alias", Mock.Of<ITorrentClient>(), current, observed));
        TorrentStateCommands.ReconcileAbsent(db, inventory);
        (TorrentStateCommands.PendingNativePolicyCommand(db, prior) == null).Should().Be(clears);
        if (!clears) TorrentStateCommands.SupersedeNativePolicy(db, current, pending, observed).Should().BeFalse();
    }

    [Fact]
    public void PairedAdmissionFencesBothIncarnationsAndKnownUnsentReleasesBoth()
    {
        using var db = Database();
        var candidate = Item("client", 'a');
        var survivor = Item("client", 'b');
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.TryDispatch(db, survivor, TorrentStateCommands.Delete).Should().BeNull();
        TorrentStateCommands.TryDispatch(db, candidate, TorrentStateCommands.Park).Should().BeNull();
        TorrentStateCommands.ClientHasPendingDuplicatePair(db, "client").Should().BeTrue();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Survivor, "confirmed");
        TorrentStateCommands.PendingCommand(db, survivor).Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, pair.Value.Removal, "not-dispatched");
        TorrentStateCommands.PendingCommand(db, candidate).Should().BeNull();
        TorrentStateCommands.PendingCommand(db, survivor).Should().BeNull();
        TorrentStateCommands.ClientHasPendingDuplicatePair(db, "client").Should().BeFalse();
    }

    [Theory]
    [InlineData("candidate-present", false)]
    [InlineData("survivor-missing", false)]
    [InlineData("survivor-readded", false)]
    [InlineData("survivor-replaced", false)]
    [InlineData("verified", true)]
    public async Task UnknownRemovalRequiresFreshCandidateAbsenceAndExactSurvivor(string scenario, bool settled)
    {
        using var db = Database();
        var candidate = Item("left", 'a');
        var survivor = Item("right", 'b', 'B');
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "uncertain");
        var inventory = new FreeSpaceInventory();
        var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
        inventory.ObservedClients["left"] = observed;
        inventory.ObservedClients["right"] = observed;
        inventory.ObservedEndpoints["left"] = candidate.EndpointBinding;
        inventory.ObservedEndpoints["right"] = survivor.EndpointBinding;
        if (scenario == "candidate-present") inventory.Torrents.Add(new("left", Mock.Of<ITorrentClient>(), candidate, observed));
        var current = Item("right", 'b', scenario == "survivor-replaced" ? 'C' : 'B');
        if (scenario == "survivor-readded") current.AddedOn++;
        if (scenario != "survivor-missing") inventory.Torrents.Add(new("right", Mock.Of<ITorrentClient>(), current, observed));
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(true), default);
        (TorrentStateCommands.PendingCommand(db, candidate) == null).Should().Be(settled);
        (TorrentStateCommands.PendingCommand(db, survivor) == null).Should().Be(settled);
        if (!settled) TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof).Should().BeNull();
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    public async Task CandidateReportedWithUnknownOrOlderTimestampCannotProveAbsence(long observedAdded)
    {
        using var db = Database();
        var candidate = Item("client", 'a');
        candidate.AddedOn = 2;
        var survivor = Item("client", 'b');
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "uncertain");
        var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
        var inventory = new FreeSpaceInventory();
        inventory.ObservedClients["client"] = observed;
        inventory.ObservedEndpoints["client"] = candidate.EndpointBinding;
        var current = Item("client", 'a');
        current.AddedOn = observedAdded;
        inventory.Torrents.Add(new("client", Mock.Of<ITorrentClient>(), current, observed));
        inventory.Torrents.Add(new("client", Mock.Of<ITorrentClient>(), survivor, observed));
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(true), default);
        TorrentStateCommands.PendingCommand(db, candidate).Should().NotBeNull();
        TorrentStateCommands.PendingCommand(db, survivor).Should().NotBeNull();
        inventory.Torrents.RemoveAt(0);
        inventory.ObservedClients["client"] = observed + 1;
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(true), default);
        TorrentStateCommands.PendingCommand(db, candidate).Should().BeNull();
        TorrentStateCommands.PendingCommand(db, survivor).Should().BeNull();
    }

    [Fact]
    public async Task ContradictoryLaterNativeAliasObservationPreventsPairRelease()
    {
        using var db = Database();
        var candidate = Item("left", 'a');
        var survivor = Item("right", 'b'); // Same endpoint, different hashes.
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "uncertain");
        var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
        var inventory = new FreeSpaceInventory();
        inventory.ObservedClients["left"] = observed;
        inventory.ObservedClients["right"] = observed + 1;
        inventory.ObservedEndpoints["left"] = candidate.EndpointBinding;
        inventory.ObservedEndpoints["right"] = survivor.EndpointBinding;
        var alias = Item("right", 'a');
        inventory.Torrents.Add(new("right", Mock.Of<ITorrentClient>(), alias, observed + 1));
        inventory.Torrents.Add(new("right", Mock.Of<ITorrentClient>(), survivor, observed + 1));
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(true), default);
        TorrentStateCommands.PendingCommand(db, candidate).Should().NotBeNull();
        inventory.Torrents.RemoveAt(0);
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(true), default);
        TorrentStateCommands.PendingCommand(db, candidate).Should().BeNull();
    }

    [Fact]
    public void NativeRecoveryBudgetAllowsLargePayloadProofWithoutRestartingAtTwoMinutes()
    {
        MaintenanceCoordinator.DuplicateRecoveryBudget(null).Should().Be(TimeSpan.FromMinutes(2));
        MaintenanceCoordinator.DuplicateRecoveryBudget(20L * 1024 * 1024 * 1024)
            .Should().BeGreaterThan(TimeSpan.FromMinutes(4));
    }

    [Fact]
    public void OrdinaryCategoryNamedPairKeyCannotStarveDuplicateRecovery()
    {
        using var db = Database();
        for (var index = 0; index < 8; index++)
        {
            var ordinary = Item("ordinary-" + index, 'c', 'C');
            ordinary.Category = "PairKey";
            var command = TorrentStateCommands.TryDispatch(db, ordinary, TorrentStateCommands.Delete);
            command.Should().NotBeNull();
            TorrentStateCommands.RecordOutcome(db, command!, "awaiting-observation");
        }
        TorrentStateCommands.HasPendingDuplicatePairs(db).Should().BeFalse();
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, Item("left", 'a'), Item("right", 'b', 'B'), Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "awaiting-observation");
        TorrentStateCommands.NextDuplicatePair(db, DateTime.UtcNow.Ticks)!.Value.Key.Should().Be(pair.Value.Removal.Key);
    }

    [Fact]
    public void MalformedEarlyPairReceiptsCannotStarveValidRecovery()
    {
        using var db = Database();
        const string broken = "{\"PairKey\":\"corrupt-peer\",\"Kind\":\"torrent-removal\",\"Stage\":\"uncertain\",\"AddedOn\":\"broken\",\"RecordedAt\":1}";
        var corruptKeys = Enumerable.Range(0, 9).Select(index => MaintenancePersistence.Key("broken-" + index, new string('c', 40),
            "endpoint:" + new string('C', 64) + "|state-command")).ToArray();
        foreach (var key in corruptKeys)
            db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {broken})");
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, Item("left", 'a'), Item("right", 'b', 'B'), Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "awaiting-observation");
        TorrentStateCommands.NextDuplicatePair(db, DateTime.UtcNow.Ticks)!.Value.Key.Should().Be(pair.Value.Removal.Key);
        foreach (var key in corruptKeys) MaintenancePersistence.ReadRaw(db, key).Should().Be(broken);

        var healthy = Item("healthy", 'e', 'E');
        var ordinary = TorrentStateCommands.TryDispatch(db, healthy, TorrentStateCommands.Delete);
        ordinary.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, ordinary!, "awaiting-observation");
        var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
        var inventory = new FreeSpaceInventory();
        foreach (var key in corruptKeys)
        {
            inventory.ObservedClients[key.Split('|')[0]] = observed;
            inventory.ObservedEndpoints[key.Split('|')[0]] = new string('C', 64);
        }
        inventory.ObservedClients["healthy"] = observed;
        inventory.ObservedEndpoints["healthy"] = healthy.EndpointBinding;
        TorrentStateCommands.ReconcileAbsent(db, inventory);
        TorrentStateCommands.PendingCommand(db, healthy).Should().BeNull();
        foreach (var key in corruptKeys) MaintenancePersistence.ReadRaw(db, key).Should().Be(broken);
    }

    [Fact]
    public void MalformedPairFencesSameNativeHashButNotIndependentEndpoint()
    {
        using var db = Database();
        var bad = Item("bad", 'a');
        var key = MaintenancePersistence.Key(bad.ClientInstanceId, bad.Hash, "endpoint:" + bad.EndpointBinding + "|state-command");
        var malformed = Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            PairKey = "other",
            Kind = TorrentStateCommands.Delete,
            Stage = "uncertain",
            EndpointBinding = bad.EndpointBinding,
            AddedOn = "broken"
        });
        db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {malformed})");
        TorrentStateCommands.PendingCommand(db, bad).Should().NotBeNull();
        TorrentStateCommands.TryDispatch(db, bad, TorrentStateCommands.Park).Should().BeNull();
        TorrentStateCommands.TryDispatch(db, Item("alias", 'a'), TorrentStateCommands.Park).Should().BeNull();
        TorrentStateCommands.TryDispatch(db, Item("independent", 'a', 'B'), TorrentStateCommands.Park).Should().NotBeNull();
        MaintenancePersistence.ReadRaw(db, key).Should().Be(malformed);
    }

    [Fact]
    public void MalformedPairBlocksOnlyItsRelatedClientRenames()
    {
        using var db = Database();
        var key = MaintenancePersistence.Key("left", new string('a', 40), "endpoint:" + new string('A', 64) + "|state-command");
        var peer = MaintenancePersistence.Key("right", new string('b', 40), "endpoint:" + new string('B', 64) + "|state-command");
        var malformed = Newtonsoft.Json.JsonConvert.SerializeObject(new { PairKey = peer, Kind = TorrentStateCommands.Delete, Stage = "uncertain", AddedOn = "broken" });
        db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {malformed})");
        TorrentStateCommands.ClientHasPendingDuplicatePair(db, "left").Should().BeTrue();
        TorrentStateCommands.ClientHasPendingDuplicatePair(db, "right").Should().BeTrue();
        TorrentStateCommands.ClientHasPendingDuplicatePair(db, "unrelated").Should().BeFalse();
    }

    [Fact]
    public void UnobservedMalformedReceiptDoesNotBlockHealthyAbsenceReconciliation()
    {
        using var db = Database();
        var corruptKey = MaintenancePersistence.Key("disconnected", new string('d', 40), "state-command");
        var corruptData = "{";
        db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({corruptKey}, {corruptData})");
        var healthy = Item("healthy", 'a');
        var command = TorrentStateCommands.TryDispatch(db, healthy, TorrentStateCommands.Delete);
        command.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, command!, "awaiting-observation");
        var inventory = new FreeSpaceInventory();
        inventory.ObservedClients["healthy"] = DateTime.UtcNow.AddSeconds(1).Ticks;
        inventory.ObservedEndpoints["healthy"] = healthy.EndpointBinding;
        TorrentStateCommands.ReconcileAbsent(db, inventory);
        TorrentStateCommands.PendingCommand(db, healthy).Should().BeNull();
        MaintenancePersistence.ReadRaw(db, corruptKey).Should().Be(corruptData);
    }

    [Fact]
    public void RecoveryAdmissionRotatesPastAnUnresolvedPair()
    {
        using var db = Database();
        var first = TorrentStateCommands.TryDispatchDuplicatePair(db, Item("left", 'a'), Item("right", 'b', 'B'), Proof);
        var second = TorrentStateCommands.TryDispatchDuplicatePair(db, Item("third", 'c', 'C'), Item("fourth", 'd', 'D'), Proof);
        first.Should().NotBeNull();
        second.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, first!.Value.Removal, "uncertain");
        TorrentStateCommands.RecordOutcome(db, second!.Value.Removal, "awaiting-observation");
        var now = DateTime.UtcNow.AddSeconds(1).Ticks;
        TorrentStateCommands.NextDuplicatePair(db, now)!.Value.Key.Should().Be(first.Value.Removal.Key);
        TorrentStateCommands.NextDuplicatePair(db, now)!.Value.Key.Should().Be(second.Value.Removal.Key);
        TorrentStateCommands.NextDuplicatePair(db, now).Should().BeNull();
        TorrentStateCommands.NextDuplicatePair(db, now + TimeSpan.FromMinutes(1).Ticks).Should().NotBeNull();
    }

    [Fact]
    public async Task SurvivorSummaryAloneCannotReleasePairAndFreshProofCan()
    {
        using var db = Database();
        var candidate = Item("client", 'a');
        var survivor = Item("client", 'b');
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "confirmed");
        TorrentStateCommands.PendingCommand(db, candidate)!.Stage.Should().Be("dispatching");
        TorrentStateCommands.RecordOutcome(db, pair.Value.Removal, "awaiting-observation");
        var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
        var inventory = new FreeSpaceInventory();
        inventory.ObservedClients["client"] = observed;
        inventory.ObservedEndpoints["client"] = candidate.EndpointBinding;
        inventory.Torrents.Add(new("client", Mock.Of<ITorrentClient>(), survivor, observed));
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, _, _) => Task.FromResult(false), (_, _, _) => Task.FromResult(true), default);
        TorrentStateCommands.PendingCommand(db, candidate)!.PairRemovalObservedAt.Should().Be(observed);
        TorrentStateCommands.PendingCommand(db, survivor).Should().NotBeNull();
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(false), default);
        TorrentStateCommands.PendingCommand(db, candidate).Should().NotBeNull();
        TorrentStateCommands.PendingCommand(db, survivor).Should().NotBeNull();
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(true), default);
        TorrentStateCommands.PendingCommand(db, candidate).Should().BeNull();
        TorrentStateCommands.PendingCommand(db, survivor).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MisboundPairedReceiptCannotBeSettledAgainstReplacementEndpoint(bool candidateChanged)
    {
        using var db = Database();
        var candidate = Item("left", 'a');
        var survivor = Item("right", 'b', 'C');
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "awaiting-observation");
        var key = candidateChanged ? pair.Value.Removal.Key : pair.Value.Survivor.Key;
        var raw = MaintenancePersistence.ReadRaw(db, key)!;
        var corrupted = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(raw)! with
        { EndpointBinding = new string('B', 64) };
        MaintenancePersistence.Write(db, key, corrupted);
        var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
        var inventory = new FreeSpaceInventory();
        inventory.ObservedClients["left"] = observed;
        inventory.ObservedClients["right"] = observed;
        inventory.ObservedEndpoints["left"] = candidateChanged ? corrupted.EndpointBinding : candidate.EndpointBinding;
        inventory.ObservedEndpoints["right"] = candidateChanged ? survivor.EndpointBinding : corrupted.EndpointBinding;
        var observedSurvivor = Item("right", 'b', candidateChanged ? 'C' : 'B');
        inventory.Torrents.Add(new("right", Mock.Of<ITorrentClient>(), observedSurvivor, observed));
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof),
            (_, _, _) => Task.FromResult(true), default);
        Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(MaintenancePersistence.ReadRaw(db, pair.Value.Removal.Key)!)!.Stage.Should().Be("awaiting-observation");
        Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(MaintenancePersistence.ReadRaw(db, pair.Value.Survivor.Key)!)!.Stage.Should().Be("dispatching");
        if (candidateChanged) TorrentStateCommands.NextDuplicatePair(db, observed).Should().BeNull();
    }

    [Fact]
    public async Task ActiveRequestCannotBeSettledByInventoryEvenWhenCandidateIsAbsent()
    {
        using var db = Database();
        var candidate = Item("client", 'a');
        var survivor = Item("client", 'b');
        TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof).Should().NotBeNull();
        var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
        var inventory = new FreeSpaceInventory();
        inventory.ObservedClients["client"] = observed;
        inventory.ObservedEndpoints["client"] = candidate.EndpointBinding;
        inventory.Torrents.Add(new("client", Mock.Of<ITorrentClient>(), survivor, observed));
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(true), default);
        TorrentStateCommands.PendingCommand(db, candidate).Should().NotBeNull();
        TorrentStateCommands.PendingCommand(db, survivor).Should().NotBeNull();
    }

    [Fact]
    public async Task CrossClientRecoveryRequiresSurvivorObservedAfterCandidateAbsence()
    {
        using var db = Database();
        var candidate = Item("left", 'a');
        var survivor = Item("right", 'b', 'B');
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "uncertain");
        var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
        var inventory = new FreeSpaceInventory();
        inventory.ObservedClients["left"] = observed + 1;
        inventory.ObservedClients["right"] = observed;
        inventory.ObservedEndpoints["left"] = candidate.EndpointBinding;
        inventory.ObservedEndpoints["right"] = survivor.EndpointBinding;
        inventory.Torrents.Add(new("right", Mock.Of<ITorrentClient>(), survivor, observed));
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(true), default);
        TorrentStateCommands.PendingCommand(db, candidate)!.PairRemovalObservedAt.Should().Be(observed + 1);
        TorrentStateCommands.PendingCommand(db, survivor).Should().NotBeNull();
        inventory.ObservedClients["right"] = observed + 2;
        inventory.ObservedClients["left"] = observed + 3;
        inventory.Torrents.Clear();
        inventory.Torrents.Add(new("right", Mock.Of<ITorrentClient>(), survivor, observed + 2));
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == Proof), (_, _, _) => Task.FromResult(true), default);
        TorrentStateCommands.PendingCommand(db, candidate).Should().BeNull();
        TorrentStateCommands.PendingCommand(db, survivor).Should().BeNull();
    }

    [Fact]
    public void OtherConfiguredAliasCannotMutateEitherReservedNativeRecord()
    {
        using var db = Database();
        var candidate = Item("left", 'a');
        var survivor = Item("right", 'b', 'B');
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof);
        pair.Should().NotBeNull();
        TorrentStateCommands.TryDispatch(db, Item("left-alias", 'a'), TorrentStateCommands.Delete).Should().BeNull();
        TorrentStateCommands.TryDispatch(db, Item("right-alias", 'b', 'B'), TorrentStateCommands.Park).Should().BeNull();
        TorrentStateCommands.TryDispatchDuplicatePair(db, Item("right-alias", 'b', 'B'), Item("other", 'c', 'C'), Proof).Should().BeNull();
        TorrentStateCommands.ClientHasPendingDuplicatePair(db, "left").Should().BeTrue();
        TorrentStateCommands.ClientHasPendingDuplicatePair(db, "right").Should().BeTrue();
        TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "rejected");
        TorrentStateCommands.TryDispatch(db, Item("right-alias", 'b', 'B'), TorrentStateCommands.Park).Should().NotBeNull();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void PriorOrdinaryAliasCommandPreventsPairedAdmission(bool candidateAlias, bool bound)
    {
        using var db = Database();
        var candidate = Item("left", 'a');
        var survivor = Item("right", 'b', 'B');
        var alias = candidateAlias ? Item("left-alias", 'a') : Item("right-alias", 'b', 'B');
        if (!bound) alias.EndpointBinding = null;
        TorrentStateCommands.TryDispatch(db, alias, TorrentStateCommands.Delete).Should().NotBeNull();
        TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof).Should().BeNull();
        TorrentStateCommands.PendingCommand(db, candidate).Should().BeNull();
        TorrentStateCommands.PendingCommand(db, survivor).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PendingCommandFromPriorIncarnationPreventsAdmission(bool candidateChanged)
    {
        using var db = Database();
        var candidate = Item("left", 'a');
        var survivor = Item("right", 'b', 'B');
        var prior = candidateChanged ? candidate : survivor;
        TorrentStateCommands.TryDispatch(db, prior, TorrentStateCommands.Delete).Should().NotBeNull();
        prior.AddedOn++;
        TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof).Should().BeNull();
        var raw = MaintenancePersistence.ReadRaw(db, MaintenancePersistence.Key(prior.ClientInstanceId, prior.Hash,
            "endpoint:" + prior.EndpointBinding + "|state-command"));
        Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(raw!)!.AddedOn.Should().Be(1);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public void PendingNativeRecheckPreventsPairedAdmission(bool candidateAlias, bool distinctAlias, bool expired)
    {
        using var db = Database();
        var candidate = Item("left", 'a');
        var survivor = Item("right", 'b', 'B');
        var alias = candidateAlias ? Item(distinctAlias ? "left-alias" : "left", 'a')
            : Item(distinctAlias ? "right-alias" : "right", 'b', 'B');
        if (candidateAlias) candidate.AddedOn++;
        else survivor.AddedOn++;
        MaintenancePersistence.Write(db, MaintenancePersistence.Key(alias.ClientInstanceId, alias.Hash,
            "endpoint:" + alias.EndpointBinding + "|recovery:ExplicitRecheck"), new RecoveryIncident
            {
                AddedOn = alias.AddedOn,
                EndpointBinding = alias.EndpointBinding,
                Stage = "requested",
                RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                RequestExpiresAt = DateTimeOffset.UtcNow.AddMinutes(expired ? -5 : 5),
                DispatchPending = true
            });
        TorrentStateCommands.TryDispatchDuplicatePair(db, candidate, survivor, Proof).Should().BeNull();
        TorrentStateCommands.PendingCommand(db, candidate).Should().BeNull();
        TorrentStateCommands.PendingCommand(db, survivor).Should().BeNull();
    }

    [Fact]
    public void ConfiguredAliasesOfTheSameNativeRecordAreNotAValidPair()
    {
        using var db = Database();
        TorrentStateCommands.TryDispatchDuplicatePair(db, Item("left", 'a'), Item("right", 'a'), Proof).Should().BeNull();
    }
}

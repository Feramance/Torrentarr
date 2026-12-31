using FluentAssertions;
using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class SharedStorageGuardTests
{
    private static readonly string Endpoint = new('A', 64);
    private static TorrentInventoryItem Item(string client, string hash, string path, bool complete, long added = 10, string? endpoint = null, string? local = null)
    {
        var torrent = new TorrentInfo
        {
            ClientInstanceId = client,
            Hash = hash,
            EndpointBinding = endpoint ?? Endpoint,
            AddedOn = added,
            Progress = complete ? 1 : .73,
            AmountLeft = complete ? 0 : 17,
            State = complete ? "stalledUP" : "stoppedDL"
        };
        var item = new TorrentInventoryItem
        {
            Torrent = torrent,
            FilesComplete = true,
            Client = new(new(client, "qbittorrent"), TorrentClientCapabilities.QBittorrent)
        };
        item.Files.Add(new TorrentFileInventoryItem
        {
            File = new() { Priority = 1, Name = "file", Size = 100, Progress = complete ? 1 : .73 },
            ClientPath = path,
            PossibleClientPaths = [path],
            LocalPath = local,
            ExpectedLocalPath = local,
            PossibleLocalPaths = local == null ? null : new[] { local }
        });
        item.NativeOwnershipReservations.Add(path);
        return item;
    }

    [Fact]
    public async Task SharedReservationBlocksOnlyWritableResumeAndCannotClearFromIncompleteObservation()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        var paths = new PathMappingService();
        var complete = Item("client", "one", "/data/file", true);
        var partial = Item("client", "two", "/data//file", false);
        var at = DateTime.UtcNow;
        var shared = new TorrentInventory { Torrents = [complete, partial] };
        (await SharedStorageGuard.ReconcileAsync(db, shared, config, paths, at, default)).Should().HaveCount(2);
        SharedStorageGuard.BlocksResume(db, complete.Torrent).Should().BeFalse();
        SharedStorageGuard.BlocksResume(db, partial.Torrent).Should().BeTrue();
        SharedStorageGuard.BlocksRecheck(db, complete.Torrent).Should().BeTrue();
        SharedStorageGuard.IsShared(db, complete.Torrent).Should().BeTrue();
        TorrentStateCommands.TryDispatch(db, partial.Torrent, TorrentStateCommands.RoutineResume).Should().BeNull();
        TorrentStateCommands.TryDispatch(db, complete.Torrent, TorrentStateCommands.RoutineResume).Should().NotBeNull();
        var partialScan = new TorrentInventory { OwnershipComplete = false, Torrents = [complete] };
        await SharedStorageGuard.ReconcileAsync(db, partialScan, config, paths, at.AddSeconds(1), default);
        SharedStorageGuard.BlocksResume(db, partial.Torrent).Should().BeTrue();
        var readded = Item("client", "two", "/data/file", false, added: 11);
        SharedStorageGuard.BlocksResume(db, readded.Torrent).Should().BeFalse();
        var otherEndpoint = Item("client", "two", "/data/file", false, endpoint: new('B', 64));
        SharedStorageGuard.BlocksResume(db, otherEndpoint.Torrent).Should().BeFalse();
        var empty = new TorrentInventory { InspectedEndpointBindings = { ["client"] = Endpoint } };
        await SharedStorageGuard.ReconcileAsync(db, empty, config, paths, at.AddSeconds(2), default);
        SharedStorageGuard.BlocksResume(db, partial.Torrent).Should().BeFalse();
        await SharedStorageGuard.ReconcileAsync(db, shared, config, paths, at, default);
        SharedStorageGuard.BlocksResume(db, partial.Torrent).Should().BeFalse();
    }

    private sealed class StorageEndpointFixture(Func<List<TorrentInfo>> inventory,
        Func<string, List<TorrentFile>> files, int port = 10001, TimeSpan? fileDelay = null)
        : QBittorrentClient("127.0.0.1", port, "fixture", "fixture", instanceId: "client"), ITorrentClient
    {
        private int _fileRequests;
        public int FileRequests => _fileRequests;
        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null,
            CancellationToken cancellationToken = default) => Task.FromResult(inventory());
        public override async Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _fileRequests);
            if (fileDelay.HasValue) await Task.Delay(fileDelay.Value, ct);
            return files(hash);
        }
        Task<NativeFileStorageLayout?> ITorrentClient.GetNativeFileStorageLayoutAsync(CancellationToken ct)
            => Task.FromResult<NativeFileStorageLayout?>(null);
    }

    [Fact]
    public async Task ChangedSelectedVectorCannotClearAnExistingReservation()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        var paths = new PathMappingService();
        var complete = Item("client", "one", "/data/file", true);
        var partial = Item("client", "two", "/data/file", false);
        var changed = false;
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(
            () => [complete.Torrent, partial.Torrent],
            hash => [new TorrentFile { Index = 0, Name = "file", Size = 100, Progress = hash == "one" ? 1 : .73,
                Priority = hash == "two" && !changed ? 0 : 1 }]));
        complete.Torrent.EndpointBinding = partial.Torrent.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetClient("client")).Returns(client);
        var at = DateTime.UtcNow;
        var inventory = new TorrentInventory
        {
            Torrents = [complete, partial],
            InspectedEndpointBindings = { ["client"] = client.EndpointBinding! }
        };
        await SharedStorageGuard.ReconcileAsync(db, inventory, config, paths, at, default);
        SharedStorageGuard.BlocksResume(db, partial.Torrent).Should().BeTrue();
        // This torrent now appears unselected. A second, differently selected vector
        // from the same incarnation must prevent release even though metadata matches.
        partial.Files[0].File.Priority = 0;
        partial.NativeOwnershipReservations.Clear();
        changed = true;
        await SharedStorageGuard.ReconcileAsync(db, inventory, config, paths, at.AddSeconds(1), default, registry.Object);
        SharedStorageGuard.BlocksResume(db, partial.Torrent).Should().BeTrue();
        changed = false;
        // An initially empty, independently registered endpoint is also part of
        // the complete observation. It can gain a torrent during the second read.
        var peerAdded = true;
        var peerTorrent = Item("peer", "three", "/data/file", false).Torrent;
        using var peer = new RegisteredTorrentClient(new StorageEndpointFixture(
            () => peerAdded ? [peerTorrent] : [], _ => [], port: 10002));
        registry.Setup(x => x.GetClient("peer")).Returns(peer);
        inventory.InspectedEndpointBindings["peer"] = peer.EndpointBinding!;
        await SharedStorageGuard.ReconcileAsync(db, inventory, config, paths, at.AddSeconds(2), default, registry.Object);
        SharedStorageGuard.BlocksResume(db, partial.Torrent).Should().BeTrue();
        peerAdded = false;
        await SharedStorageGuard.ReconcileAsync(db, inventory, config, paths, at.AddSeconds(3), default, registry.Object);
        SharedStorageGuard.BlocksResume(db, partial.Torrent).Should().BeFalse("the exact current selected vector is empty");
    }

    [Fact]
    public async Task IncompleteAliasCoverageCannotDowngradeWritableConflict()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        var complete = Item("client", "one", "/data/file", true);
        var partial = Item("client", "two", "/data/file", false);
        var at = DateTime.UtcNow;
        await SharedStorageGuard.ReconcileAsync(db, new() { Torrents = [complete, partial] }, config, new PathMappingService(), at, default);
        var newer = Item("client", "two", "/data/file", true);
        var visible = new TorrentInventory { Torrents = [complete, newer] };
        await SharedStorageGuard.ReconcileAsync(db, visible, config, new PathMappingService(), at.AddSeconds(1), default);
        var key = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith("CLIENT|TWO|endpoint:")).SingleAsync();
        ((bool)Newtonsoft.Json.Linq.JObject.Parse(key.Data)["WritableConflict"]!).Should().BeTrue();
    }

    [Fact]
    public async Task NewPositiveReservationPreventsStaleIssueResolution()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        var paths = new PathMappingService();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        var old = DateTime.UtcNow.AddMinutes(-1);
        var complete = Item("client", "one", "/data/file", true);
        var partial = Item("client", "two", "/data/file", false);
        var shared = new TorrentInventory { Torrents = [complete, partial] };
        var absent = new TorrentInventory { InspectedEndpointBindings = { ["client"] = Endpoint } };
        await SharedStorageGuard.ObserveAsync(db, shared, config, paths, reporter, old, default);
        var issue = await db.OperationalIssues.AsNoTracking().Where(row => row.Code == SharedStorageGuard.IssueCode
            && row.SubjectId.Contains("TWO")).SingleAsync();
        var clear = DateTime.UtcNow.AddSeconds(1);
        await SharedStorageGuard.ReconcileAsync(db, absent, config, paths, clear, default);
        await SharedStorageGuard.ReconcileAsync(db, shared, config, paths, clear.AddSeconds(1), default);
        (await SharedStorageGuard.TryResolveSharedIssueAsync(db, config, issue, clear, default)).Should().BeFalse();
        (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id)).ResolvedAt.Should().BeNull();
        await SharedStorageGuard.ReconcileAsync(db, absent, config, paths, clear.AddSeconds(2), default);
        // Model an outage after durable negative proof but before the warning can close.
        // Expiration must not strand an active warning without its negative watermark.
        var expiredTicks = DateTime.UtcNow.AddHours(-2).Ticks;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.ObservedAt',{expiredTicks}) WHERE Key LIKE '%|shared-storage'");
        await SharedStorageGuard.ReconcileAsync(db, absent, config, paths, clear.AddSeconds(3), default);
        (await SharedStorageGuard.TryResolveSharedIssueAsync(db, config, issue, clear.AddSeconds(3), default)).Should().BeTrue();
        await reporter.ReportSharedStorageAsync(new(SharedStorageGuard.IssueCode, "automation", "Delayed positive", "Old evidence", "Inspect",
            ClientInstance: issue.ClientInstance, SubjectType: issue.SubjectType, SubjectId: issue.SubjectId), clear.AddSeconds(1), default);
        var resolved = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id);
        resolved.ResolvedAt.Should().NotBeNull();
        SharedStorageGuard.IsVerifiedResolution(resolved.Code, resolved.Resolution).Should().BeTrue();
        var malformedKey = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith("CLIENT|TWO|endpoint:")).Select(row => row.Key).SingleAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.ObservedAt',{expiredTicks},'$.PhysicalPending',json('true')) WHERE Key={malformedKey}");
        await SharedStorageGuard.ReconcileAsync(db, absent, config, paths, clear.AddSeconds(4), default);
        (await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key == malformedKey)).Should().BeTrue("malformed physical pending evidence is not an expired valid negative tombstone");
        Action failClosed = () => SharedStorageGuard.IsShared(db, partial.Torrent);
        failClosed.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task DurableReservationWithoutPublishedWarningIsInspectedAfterRestart()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { Host = "fixture.test" };
        config.TorrentClients["peer"] = new() { Host = "other.test" };
        config.TorrentClients["not-configured"] = new();
        var paths = new PathMappingService();
        var inventory = new TorrentInventory
        {
            Torrents = [Item("client", "one", "/data/file", true), Item("client", "two", "/data/file", false),
            Item("peer", "three", "/data/file", false)],
            InspectedClients = { "client", "peer" }
        };
        var scan = new Mock<ITorrentInventoryService>();
        scan.Setup(x => x.CollectAsync(It.IsAny<IReadOnlyDictionary<string, InventoryRequirements>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync(inventory);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton<IPathMappingService>(paths)
            .AddSingleton(scan.Object).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter, config,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueMonitor>.Instance);
        var now = DateTime.UtcNow;
        await SharedStorageGuard.ReconcileAsync(db, inventory, config, paths, now.AddSeconds(-1), default);
        (await db.OperationalIssues.CountAsync()).Should().Be(0);
        await monitor.RecheckPreviewIssuesAsync(now, default);
        scan.Verify(x => x.CollectAsync(It.Is<IReadOnlyDictionary<string, InventoryRequirements>>(r =>
            r.Count == 2 && r.ContainsKey("client") && r.ContainsKey("peer") && r["client"].HasFlag(InventoryRequirements.GlobalOwnership)),
            It.IsAny<CancellationToken>(), null), Times.Once);
        (await db.OperationalIssues.AsNoTracking().CountAsync(row => row.Code == SharedStorageGuard.IssueCode && row.ResolvedAt == null)).Should().Be(3);

        var published = await db.OperationalIssues.AsNoTracking().FirstAsync(row => row.Code == SharedStorageGuard.IssueCode);
        monitor.RepairProgress(published)!.State.Should().Be("waiting");
        await monitor.RecheckPreviewIssuesAsync(now.AddSeconds(5), default);
        scan.Verify(x => x.CollectAsync(It.IsAny<IReadOnlyDictionary<string, InventoryRequirements>>(),
            It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Once, "all shared clients use one global backoff");
        var issue = await db.OperationalIssues.AsNoTracking().FirstAsync(row => row.Code == SharedStorageGuard.IssueCode && row.SubjectId.Contains("TWO"));
        await db.Database.ExecuteSqlRawAsync("UPDATE torrentarr_maintenance_state SET Data='malformed' WHERE Key LIKE '%|shared-storage'");
        await reporter.ReportSharedStorageAsync(new(SharedStorageGuard.IssueCode, "automation", "Delayed positive", "Old evidence", "Inspect",
            ClientInstance: issue.ClientInstance, SubjectType: issue.SubjectType, SubjectId: issue.SubjectId), now.AddSeconds(1), default);
        scan.Setup(x => x.CollectAsync(It.IsAny<IReadOnlyDictionary<string, InventoryRequirements>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync(new TorrentInventory { OwnershipComplete = false });
        await monitor.RecheckPreviewIssuesAsync(now.AddMinutes(2), default);
        (await db.OperationalIssues.AsNoTracking().AnyAsync(row => row.Code == SharedStorageGuard.UnreadableCode && row.ResolvedAt == null)).Should().BeTrue();
        await reporter.ReportAsync(new("fixture.other", "system", "Other issue", "Other evidence", "Inspect"));
        (await db.OperationalIssues.AsNoTracking().AnyAsync(row => row.Code == "fixture.other")).Should().BeTrue();
    }

    [Fact]
    public async Task ReplacedEndpointRetainsHistoryWithoutRepeatedGlobalInspection()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { Host = "fixture.test" };
        var paths = new PathMappingService();
        var inventory = new TorrentInventory { Torrents = [Item("client", "one", "/data/file", true), Item("client", "two", "/data/file", false)] };
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        await SharedStorageGuard.ObserveAsync(db, inventory, config, paths, reporter, DateTime.UtcNow, default);
        var issue = await db.OperationalIssues.AsNoTracking().FirstAsync();
        using var replacement = new RegisteredTorrentClient(new StorageEndpointFixture(() => [], _ => []));
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetClient("client")).Returns(replacement);
        (await SharedStorageGuard.PendingClientsAsync(db, config, default, registry.Object)).Should().BeEmpty();
        (await SharedStorageGuard.TryRetireHistoricalIssueAsync(db, config, registry.Object, issue, default)).Should().BeTrue();
        (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id)).Resolution.Should().Contain("protection evidence remains retained");
        (await db.OperationalRepairAttempts.CountAsync()).Should().Be(0);
        SharedStorageGuard.IsShared(db, inventory.Torrents[0].Torrent).Should().BeTrue();
    }

    [Fact]
    public void NativeSuspectsUseCurrentAndFutureRootsWithoutPrefixConfusion()
    {
        TorrentInfo Owner(string hash, string content, string save, string? incomplete = null) =>
            new()
            {
                Hash = hash,
                AddedOn = 10,
                EndpointBinding = Endpoint,
                ClientInstanceId = "client",
                ContentPath = content,
                SavePath = save,
                ReportedDownloadPath = incomplete
            };
        var target = Owner("target", "/incomplete/show/file", "/final", "/incomplete");
        var sibling = Owner("peer", "/final/show/file", "/final");
        var prefix = Owner("prefix", "/final/show/file-extra", "/final");
        var ancestor = Owner("ancestor", "/final/show", "/final");
        var other = Owner("unrelated", "/other/file", "/other");
        SharedStorageGuard.PotentialNativePeers([target, sibling, prefix, ancestor, other], target)
            .Select(torrent => torrent.Hash).Should().BeEquivalentTo(["peer", "ancestor"]);
    }

    [Theory]
    [InlineData("actual")]
    [InlineData("restore")]
    [InlineData("placement")]
    public async Task NativeWriteAdmissionRequiresSelectedOwnershipAndDoesNotPersistSpeculation(string scenario)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
        var target = Item("client", "one", "/data/file", false).Torrent;
        var peer = Item("client", "two", "/data/file", true).Torrent;
        target.SavePath = scenario == "placement" ? "/temporary" : "/data";
        target.ContentPath = target.SavePath + "/file"; target.ReportedDownloadPath = "";
        peer.SavePath = "/data"; peer.ContentPath = "/data/file";
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target, peer],
            hash => [new TorrentFile { Index = 0, Name = "file", Size = 100, Progress = hash == "one" ? .73 : 1,
                Priority = hash == "one" && scenario == "restore" ? 0 : 1 }]));
        target.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetClient("client")).Returns(client);
        var allowed = await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default,
            projectedSave: scenario == "placement" ? "/data" : null,
            proposedPriorities: scenario == "restore" ? new Dictionary<int, int> { [0] = 1 } : null);
        allowed.Should().BeFalse();
        SharedStorageGuard.IsShared(db, target).Should().Be(scenario == "actual", "prospective overlap is not actual reservation evidence");
        if (scenario == "actual")
        {
            var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith("CLIENT|ONE|endpoint:")).Select(row => row.Data).SingleAsync();
            var proof = Newtonsoft.Json.Linq.JObject.Parse(raw);
            ((bool)proof["Shared"]!).Should().BeTrue();
            ((bool)proof["Pending"]!).Should().BeFalse();
        }
    }

    [Fact]
    public async Task ProspectiveConflictIsThrottledReportedAndClearsOnlyWithExactProof()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
        var target = Item("client", "one", "/data/file", false).Torrent;
        var peer = Item("client", "two", "/data/file", true).Torrent;
        target.SavePath = peer.SavePath = "/data";
        target.ContentPath = peer.ContentPath = "/data/file";
        target.ReportedDownloadPath = "";
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target, peer],
            hash => [new TorrentFile { Index = 0, Name = "file", Size = 100, Progress = hash == "one" ? .73 : 1,
                Priority = hash == "one" ? 0 : 1 }]));
        target.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetClient("client")).Returns(client);
        var proposed = new Dictionary<int, int> { [0] = 1 };
        Task<bool> Verify() => SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default,
            proposedPriorities: proposed);
        (await Verify()).Should().BeFalse();
        (await Verify()).Should().BeFalse("the exact blocked request has bounded retry pacing");
        async Task DueAsync()
        {
            var now = DateTime.UtcNow;
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.First',{now.AddMinutes(-3).Ticks},'$.Observed',{now.AddMinutes(-1).Ticks},'$.Next',{now.AddSeconds(-30).Ticks}) WHERE Key LIKE '%|shared-storage-prospective:%'");
        }
        await DueAsync();
        (await Verify()).Should().BeFalse();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        await SharedStorageGuard.UpdateProspectiveDiagnosticsAsync(db, config, reporter, DateTime.UtcNow, default);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == SharedStorageGuard.ProspectiveCode);
        issue.ResolvedAt.Should().BeNull();
        SharedStorageGuard.IsShared(db, target).Should().BeFalse("a future selection is not a current write reservation");
        peer.ContentPath = "/other/file"; peer.SavePath = "/other";
        await DueAsync();
        (await Verify()).Should().BeTrue("the exact request is independent now, not merely unobserved");
        await SharedStorageGuard.UpdateProspectiveDiagnosticsAsync(db, config, reporter, DateTime.UtcNow, default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id)).Resolution.Should().Be(SharedStorageGuard.VerifiedProspective);
    }

    [Fact]
    public async Task RenamedProspectiveScopeRetiresAsHistoryInsteadOfAuthorizingANewRequest()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
        var first = Item("client", "one", "/data/file", false).Torrent;
        var second = Item("client", "two", "/data/file", true).Torrent;
        first.SavePath = second.SavePath = "/data"; first.ContentPath = second.ContentPath = "/data/file"; first.ReportedDownloadPath = "";
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [first, second],
            hash => [new TorrentFile { Index = 0, Name = "file", Size = 100, Progress = hash == "one" ? .73 : 1, Priority = hash == "one" ? 0 : 1 }]));
        first.EndpointBinding = second.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
        var priorities = new Dictionary<int, int> { [0] = 1 };
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, first, default, proposedPriorities: priorities)).Should().BeFalse();
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.First',{now.AddMinutes(-3).Ticks},'$.Observed',{now.AddMinutes(-1).Ticks},'$.Next',{now.AddMinutes(1).Ticks},'$.Repeated',json('true')) WHERE Key LIKE '%|shared-storage-prospective:%'");
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        await SharedStorageGuard.UpdateProspectiveDiagnosticsAsync(db, config, reporter, now, default);
        await SharedStorageGuard.UpdateProspectiveDiagnosticsAsync(db, config, reporter, now.AddSeconds(1), default);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == SharedStorageGuard.ProspectiveCode);
        issue.Occurrences.Should().Be(1, "an unchanged prospective observation is not a new failure");
        var old = config.TorrentClients["client"]; config.TorrentClients.Remove("client"); config.TorrentClients["renamed"] = old;
        // Match InstanceRenamePersistence's outer rekey. Preserve original operation proof.
        await db.Database.ExecuteSqlRawAsync("UPDATE torrentarr_maintenance_state SET Key='RENAMED' || substr(Key,7) WHERE Key LIKE 'CLIENT|%|shared-storage-prospective:%'");
        await db.Database.ExecuteSqlRawAsync("UPDATE torrentarr_operational_issues SET ClientInstance='renamed' WHERE Code='maintenance.preview.shared-storage-prospective'");
        await SharedStorageGuard.UpdateProspectiveDiagnosticsAsync(db, config, reporter, now.AddSeconds(2), default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id)).Resolution.Should().Contain("no longer a recent request");
        (await db.OperationalRepairAttempts.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task NativeDtoDefaultClientIdDoesNotMisScopeDurableProof()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["custom"] = new() { Host = "fixture.test" };
        var target = Item("custom", "one", "/data/file", false).Torrent;
        var peer = Item("qBit", "two", "/data/file", true).Torrent;
        target.SavePath = peer.SavePath = "/data"; target.ContentPath = peer.ContentPath = "/data/file"; target.ReportedDownloadPath = "";
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target, peer],
            hash => [new TorrentFile { Index = 0, Name = "file", Size = 100, Progress = hash == "one" ? .73 : 1, Priority = 1 }]));
        target.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("custom")).Returns(client);
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
        var keys = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith("|shared-storage")).Select(row => row.Key).ToListAsync();
        keys.Should().HaveCount(2).And.OnlyContain(key => key.StartsWith("CUSTOM|"));
    }

    [Fact]
    public void MissingDescendantUnderAliasedPhysicalParentsStillReservesSameFutureName()
    {
        var dir = TestPaths.CreateTempSubdirectory("torrentarr-future-reservation-");
        try
        {
            var a = Directory.CreateDirectory(Path.Combine(dir.FullName, "a")).FullName;
            var b = Directory.CreateDirectory(Path.Combine(dir.FullName, "b")).FullName;
            string? Identity(string path, bool directory) => directory && (path == a || path == b) ? "same-device:same-parent" : null;
            var first = Path.Combine(a, "new", "file");
            var second = Path.Combine(b, "new", "file");
            MappedPayloadOwnership.ReservationsOverlap([first], [second], default, Identity).Should().BeTrue();
            MappedPayloadOwnership.ReservationsOverlap([first], [Path.Combine(b, "new", "different")], default, Identity).Should().BeFalse();
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task DirectWriteAcrossConfiguredEndpointsDetectsPhysicalAlias()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-shared-direct-");
        try
        {
            var a = Path.Combine(directory.FullName, "a.bin"); var b = Path.Combine(directory.FullName, "b.bin");
            File.WriteAllText(a, "fixture");
            if (OperatingSystem.IsWindows()) CreateHardLink(b, a, IntPtr.Zero).Should().BeTrue();
            else
            {
                using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
                { ArgumentList = { a, b }, UseShellExecute = false })!;
                await link.WaitForExitAsync(); link.ExitCode.Should().Be(0);
            }
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "one.test" };
            config.TorrentClients["peer"] = new() { Host = "two.test" };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/one", LocalPath = directory.FullName });
            config.TorrentClients["peer"].Maintenance.PathMappings.Add(new() { ClientPath = "/two", LocalPath = directory.FullName });
            var target = Item("client", "one", "/one/a.bin", false).Torrent;
            var peer = Item("qBit", "two", "/two/b.bin", true).Torrent;
            target.SavePath = "/one"; target.ContentPath = "/one/a.bin"; target.ReportedDownloadPath = "";
            peer.SavePath = "/two"; peer.ContentPath = "/two/b.bin";
            using var first = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "a.bin", Size = 7, Priority = 1, Progress = .73 }]));
            using var second = new RegisteredTorrentClient(new StorageEndpointFixture(() => [peer],
                _ => [new TorrentFile { Index = 0, Name = "b.bin", Size = 7, Priority = 1, Progress = 1 }], 10002));
            target.EndpointBinding = first.EndpointBinding; peer.EndpointBinding = second.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(x => x.GetClient("client")).Returns(first);
            registry.Setup(x => x.GetClient("peer")).Returns(second);
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, first, target, default)).Should().BeFalse();
            var keys = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith("|shared-storage")).Select(row => row.Data).ToListAsync();
            keys.Should().HaveCount(2).And.OnlyContain(raw => (bool)Newtonsoft.Json.Linq.JObject.Parse(raw)["Shared"]!);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SingleMappedEndpointDetectsDisjointHardlinksAndSlowIndependentProofCanComplete(bool hardlink, bool slow)
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-shared-one-client-");
        try
        {
            var firstRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "first")).FullName;
            var secondRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "second")).FullName;
            var a = Path.Combine(firstRoot, "a.bin"); var b = Path.Combine(secondRoot, "b.bin");
            File.WriteAllText(a, "fixture");
            if (!hardlink) File.WriteAllText(b, "another");
            else if (OperatingSystem.IsWindows()) CreateHardLink(b, a, IntPtr.Zero).Should().BeTrue();
            else
            {
                using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
                { ArgumentList = { a, b }, UseShellExecute = false })!;
                await link.WaitForExitAsync(); link.ExitCode.Should().Be(0);
            }
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = directory.FullName });
            var target = Item("client", "one", "/downloads/first/a.bin", false).Torrent;
            var peer = Item("client", "two", "/downloads/second/b.bin", true).Torrent;
            target.SavePath = "/downloads/first"; target.ContentPath = "/downloads/first/a.bin"; target.ReportedDownloadPath = "";
            peer.SavePath = "/downloads/second"; peer.ContentPath = "/downloads/second/b.bin";
            var native = new StorageEndpointFixture(() => [target, peer],
                hash => [new TorrentFile { Index = 0, Name = hash == "one" ? "a.bin" : "b.bin", Size = 7, Priority = 1, Progress = hash == "one" ? .73 : 1 }],
                fileDelay: slow ? TimeSpan.FromSeconds(8) : null);
            using var client = new RegisteredTorrentClient(native);
            target.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().Be(!hardlink);
            SharedStorageGuard.IsShared(db, target).Should().Be(hardlink);
            if (hardlink) SharedStorageGuard.IsShared(db, peer).Should().BeTrue();
            else
            {
                var requests = native.FileRequests;
                requests.Should().Be(4, "the first proof reads both vectors twice");
                (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeTrue();
                (native.FileRequests - requests).Should().Be(2, "current peer vectors must still be verified, but a durable scope avoids the redundant first enumeration");
                File.Delete(b); // disposable fixture only
                if (OperatingSystem.IsWindows()) CreateHardLink(b, a, IntPtr.Zero).Should().BeTrue();
                else
                {
                    using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
                    { ArgumentList = { a, b }, UseShellExecute = false })!;
                    await link.WaitForExitAsync(); link.ExitCode.Should().Be(0);
                }
                (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse("an unchanged native vector cannot reuse stale physical independence");
                SharedStorageGuard.IsShared(db, peer).Should().BeTrue();
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task LegacyIncompleteUnknownTemporaryRootCannotPassNoPeerShortcutAndAgedHoldIsVisible()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
        var target = Item("client", "one", "/data/a", false).Torrent;
        target.SavePath = "/data"; target.ContentPath = "/data/a"; target.ReportedDownloadPath = null;
        var peer = Item("client", "two", "/other/b", true).Torrent;
        peer.SavePath = "/other"; peer.ContentPath = "/other/b";
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target, peer],
            hash => [new TorrentFile { Index = 0, Name = hash == "one" ? "a" : "b", Size = 100, Progress = hash == "one" ? .73 : 1, Priority = 1 }]));
        target.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
        SharedStorageGuard.BlocksResume(db, target).Should().BeTrue();
        var old = DateTime.UtcNow.AddMinutes(-3).Ticks;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.ObservedAt',{old},'$.PendingSince',{old}) WHERE Key LIKE '%|shared-storage'");
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        await SharedStorageGuard.PendingClientsAsync(db, config, default, registry.Object, reporter, DateTime.UtcNow);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(); issue.Code.Should().Be(SharedStorageGuard.PendingCode);
        SharedStorageGuard.HasConfirmedWritableConflict(db, target).Should().BeFalse();
        target.ReportedDownloadPath = "";
        var inventory = await new TorrentInventoryService(registry.Object, config, new PathMappingService(), Microsoft.Extensions.Logging.Abstractions.NullLogger<TorrentInventoryService>.Instance)
            .CollectAsync(new Dictionary<string, InventoryRequirements> { ["client"] = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.NativeOwnership });
        var observed = DateTime.UtcNow;
        await SharedStorageGuard.ReconcileAsync(db, inventory, config, new PathMappingService(), observed, default, registry.Object);
        SharedStorageGuard.BlocksResume(db, target).Should().BeFalse();
        (await SharedStorageGuard.TryResolveSharedIssueAsync(db, config, issue, observed, default)).Should().BeTrue();
    }

    [Fact]
    public async Task UnverifiedOverlappingNativeVectorSchedulesDurableRecovery()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
        var one = Item("client", "one", "/data/file", false).Torrent;
        var two = Item("client", "two", "/data/file", true).Torrent;
        one.SavePath = two.SavePath = "/data";
        one.ContentPath = two.ContentPath = "/data/file";
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [one, two], _ => []));
        one.EndpointBinding = two.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetClient("client")).Returns(client);
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, one, default)).Should().BeFalse();
        SharedStorageGuard.BlocksResume(db, one).Should().BeTrue();
        (await SharedStorageGuard.PendingClientsAsync(db, config, default, registry.Object)).Should().ContainSingle().Which.Should().Be("client");
        (await db.OperationalIssues.CountAsync()).Should().Be(0, "a pending native check is not yet a confirmed conflict");
    }

    [Fact]
    public void SameNativeIncarnationViaTwoConfiguredAliasesDoesNotCreateConflict()
    {
        var inventory = new TorrentInventory
        {
            Torrents = [Item("client", "same", "/data/file", false),
            Item("alias", "same", "/data/file", false), Item("client", "different", "/data/other", false),
            Item("client", "other-endpoint", "/data/file", false, endpoint: new('B', 64))]
        };
        SharedStorageGuard.Find(inventory, new TorrentarrConfig(), new PathMappingService(), default).Should().BeEmpty();
    }
    [Fact]
    public void FutureNativeDestinationCanCollideWithAnExistingSelectedFile()
    {
        var complete = Item("client", "one", "/final/file", true);
        var partial = Item("client", "two", "/temporary/file", false);
        partial.NativeOwnershipReservations.Add("/final/file");
        var inventory = new TorrentInventory { Torrents = [complete, partial] };
        SharedStorageGuard.Find(inventory, new TorrentarrConfig(), new PathMappingService(), default)
            .Should().HaveCount(2).And.OnlyContain(collision => collision.WritableConflict);
    }

    [Fact]
    public async Task CorruptExactScopeFailsClosedAndExpiredObservationCannotResurrectProtection()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        var paths = new PathMappingService();
        var partial = Item("client", "two", "/data/file", false);
        var complete = Item("client", "one", "/data/file", true);
        var inventory = new TorrentInventory { Torrents = [partial, complete] };
        var at = DateTime.UtcNow;
        await SharedStorageGuard.ReconcileAsync(db, inventory, config, paths, at, default);
        var partialKey = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith("CLIENT|TWO|endpoint:")).Select(row => row.Key).SingleAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.AddedOn',11) WHERE Key={partialKey}");
        var action = () => SharedStorageGuard.BlocksResume(db, partial.Torrent);
        action.Should().Throw<InvalidDataException>();

        Func<Task> expired = () => SharedStorageGuard.ReconcileAsync(db, inventory, config, paths, at.AddHours(-2), default);
        await expired.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task DifferentEndpointsAndFileNamesCanShareOnePhysicalFile()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-shared-identity-");
        try
        {
            var original = Path.Combine(directory.FullName, "a.bin");
            var alias = Path.Combine(directory.FullName, "b.bin");
            File.WriteAllText(original, "fixture");
            if (OperatingSystem.IsWindows())
                CreateHardLink(alias, original, IntPtr.Zero).Should().BeTrue();
            else
            {
                using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
                { ArgumentList = { original, alias }, UseShellExecute = false })!;
                await link.WaitForExitAsync();
                link.ExitCode.Should().Be(0);
            }
            var inventory = new TorrentInventory
            {
                Torrents = [Item("one", "first", "/native/a.bin", true, local: original),
                Item("two", "second", "/else/b.bin", false, endpoint: new('B', 64), local: alias)]
            };
            SharedStorageGuard.Find(inventory, new TorrentarrConfig(), new PathMappingService(), default)
                .Should().HaveCount(2).And.OnlyContain(collision => collision.WritableConflict);
        }
        finally { directory.Delete(recursive: true); }
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    [Fact]
    public async Task OnlyExactlyRepresentedNativeLayoutWarningIsConsolidated()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        var now = DateTime.UtcNow;
        OperationalIssue Layout(string subject, string path) => new()
        {
            Code = "maintenance.preview.native-file-layout-unknown",
            ClientInstance = "client",
            SubjectType = "preview",
            SubjectId = subject,
            FirstObserved = now.AddMinutes(-2),
            LastObserved = now.AddMinutes(-1),
            Occurrences = 1,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedFiles: 1, AffectedTorrents: 1,
                Files: [new("two", null, path, null)]))
        };
        var affected = Layout("RepairPaused", "/data/file");
        var unrelated = Layout("ErrorRecovery", "/data/unrelated");
        db.OperationalIssues.AddRange(affected, unrelated);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(config)
            .AddSingleton<IPathMappingService, PathMappingService>()
            .AddSingleton<IOperationalIssueReporter>(provider => new OperationalIssueReporter(provider.GetRequiredService<IServiceScopeFactory>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config)).BuildServiceProvider();
        var reporter = services.GetRequiredService<IOperationalIssueReporter>();
        var inventory = new TorrentInventory { Torrents = [Item("client", "one", "/data/file", true), Item("client", "two", "/data/file", false)] };
        var collisions = await SharedStorageGuard.ObserveAsync(db, inventory, config, new PathMappingService(), reporter, now, default);
        (await SharedStorageGuard.ConsolidateNativeLayoutAsync(db, config, affected, collisions, now, default)).Should().BeFalse("the root diagnostic is not visible yet");
        IssueEvidence Exact(string path, int count = 1) => new(AffectedFiles: count, AffectedTorrents: 1, Files: [new("two", null, path, null)]);
        (await SharedStorageGuard.IsNativeLayoutRepresentedAsync(db, config, "client", Exact("/data/file"), collisions, now, default)).Should().BeFalse("not-yet-visible replacement must not hide a new warning");
        var visibleAt = now.AddMinutes(-1);
        await db.OperationalIssues.Where(row => row.Code == SharedStorageGuard.IssueCode).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FirstObserved, visibleAt));
        (await SharedStorageGuard.ConsolidateNativeLayoutAsync(db, config, unrelated, collisions, now, default)).Should().BeFalse();
        (await SharedStorageGuard.ConsolidateNativeLayoutAsync(db, config, affected, collisions, now, default)).Should().BeTrue();
        var closed = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == affected.Id);
        closed.Resolution.Should().Contain("conflicting writes remain held");
        (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == unrelated.Id)).ResolvedAt.Should().BeNull();
        (await db.OperationalIssues.AsNoTracking().CountAsync(row => row.Code == SharedStorageGuard.IssueCode && row.ResolvedAt == null)).Should().Be(2);
        (await db.OperationalRepairAttempts.AsNoTracking().ToListAsync()).Should().BeEmpty("presentation consolidation is not successful recovery");
        (await SharedStorageGuard.IsNativeLayoutRepresentedAsync(db, config, "client", Exact("/data/file"), collisions, now, default)).Should().BeTrue();
        await db.OperationalIssues.Where(row => row.Code == SharedStorageGuard.IssueCode).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.LastObserved, now.AddSeconds(-1)));
        (await SharedStorageGuard.IsNativeLayoutRepresentedAsync(db, config, "client", Exact("/data/file"), collisions, now, default)).Should().BeFalse("an older visible report cannot suppress unreported current evidence");
        await db.OperationalIssues.Where(row => row.Code == SharedStorageGuard.IssueCode).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.LastObserved, now));
        (await SharedStorageGuard.IsNativeLayoutRepresentedAsync(db, config, "client", Exact("/data/file", 2), collisions, now, default)).Should().BeFalse("truncated examples cannot represent every affected file");
        (await SharedStorageGuard.IsNativeLayoutRepresentedAsync(db, config, "client", Exact("/data/unrelated"), collisions, now, default)).Should().BeFalse("a hash is not exact file evidence");
        MaintenancePlan Preview(string path) => new()
        {
            Operations = [MaintenanceOperation.RepairPaused],
            Diagnostics = [new()
            { Code = "native-file-layout-unknown", Severity = "warning", ClientInstanceId = "client", Message = "Native alias unknown", Remediation = "Inspect the mapped file",
                AffectedFiles = 1, AffectedTorrents = 1, Examples = [new("two", null, path, null)] }]
        };
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(Preview("/data/file"), services, default,
            verificationStarted: DateTime.UtcNow, inventory: inventory);
        await ((OperationalIssueReporter)reporter).FlushAsync(default);
        (await db.OperationalIssues.AsNoTracking().CountAsync(row => row.Code == "maintenance.preview.native-file-layout-unknown"
            && row.SubjectId == "RepairPaused" && row.ResolvedAt == null)).Should().Be(0, "a current preview must not resurrect the exact represented warning");
        await MaintenanceCoordinator.ObservePreviewIssuesAsync(Preview("/data/unrelated"), services, default,
            verificationStarted: DateTime.UtcNow, inventory: inventory);
        await ((OperationalIssueReporter)reporter).FlushAsync(default);
        (await db.OperationalIssues.AsNoTracking().CountAsync(row => row.Code == "maintenance.preview.native-file-layout-unknown"
            && row.SubjectId == "RepairPaused" && row.ResolvedAt == null)).Should().Be(1, "an unrelated alias still appears as a separate warning");
        var latest = DateTime.UtcNow;
        collisions = await SharedStorageGuard.ObserveAsync(db, inventory, config, new PathMappingService(), reporter, latest, default);
        await db.OperationalIssues.Where(row => row.Code == SharedStorageGuard.IssueCode && row.ResolvedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DismissedAt, DateTime.UtcNow));
        (await SharedStorageGuard.IsNativeLayoutRepresentedAsync(db, config, "client", Exact("/data/file"), collisions, latest, default)).Should().BeFalse("dismissed replacement cannot hide evidence");
    }

    [Fact]
    public async Task CurrentAmbiguityReappearsWhenSharedReplacementBecomesReadOnly()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); var paths = new PathMappingService();
        var at = DateTime.UtcNow;
        var old = new OperationalIssue
        {
            Code = "maintenance.preview.native-file-layout-unknown",
            ClientInstance = "client",
            SubjectType = "preview",
            SubjectId = "RepairPaused",
            FirstObserved = at.AddMinutes(-2),
            LastObserved = at.AddMinutes(-1),
            Occurrences = 1,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedFiles: 1, AffectedTorrents: 1, Files: [new("two", null, "/data/file", null)]))
        };
        db.OperationalIssues.Add(old); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        var first = Item("client", "one", "/data/file", true); var second = Item("client", "two", "/data/file", false);
        second.Files[0] = new() { File = second.Files[0].File, ClientPath = "/data/file", PossibleClientPaths = ["/data/file", "/data/file.!qB"], NativePathAmbiguous = true };
        var inventory = new TorrentInventory { Torrents = [first, second], InspectedClients = ["client"] };
        var collisions = await SharedStorageGuard.ObserveAsync(db, inventory, config, paths, reporter, at, default);
        await db.OperationalIssues.Where(row => row.Code == SharedStorageGuard.IssueCode).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FirstObserved, at.AddMinutes(-1)));
        (await SharedStorageGuard.ConsolidateNativeLayoutAsync(db, config, old, collisions, at, default)).Should().BeTrue();
        (await SharedStorageGuard.RestoreConsolidatedNativeLayoutAsync(db, config, inventory, collisions, reporter, at, default)).Should().BeFalse();
        second.Torrent.Progress = 1; second.Torrent.AmountLeft = 0; second.Torrent.State = "stalledUP";
        collisions = SharedStorageGuard.Find(inventory, config, paths, default);
        collisions.Should().OnlyContain(collision => !collision.WritableConflict);
        (await SharedStorageGuard.RestoreConsolidatedNativeLayoutAsync(db, config, inventory, collisions, reporter, DateTime.UtcNow, default)).Should().BeTrue();
        await reporter.FlushAsync(default);
        (await db.OperationalIssues.AsNoTracking().CountAsync(row => row.Code == "maintenance.preview.native-file-layout-unknown" && row.ResolvedAt == null)).Should().Be(1);
    }

}

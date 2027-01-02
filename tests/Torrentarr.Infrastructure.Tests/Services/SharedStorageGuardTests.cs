using Newtonsoft.Json.Linq;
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
using Torrentarr.Infrastructure.Http;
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
        item.NativePathReservations.Add(path);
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
        Func<string, List<TorrentFile>> files, int port = 10001, TimeSpan? fileDelay = null, NativeFileStorageLayout? layout = null, Func<string, List<TorrentTracker>>? trackers = null,
        Func<string, TorrentPieceEvidence?>? pieces = null, Func<List<string>, bool, bool>? delete = null)
        : QBittorrentClient("127.0.0.1", port, "fixture", "fixture", instanceId: "client"), ITorrentClient
    {
        private int _fileRequests;
        public int FileRequests => _fileRequests;
        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null,
            CancellationToken cancellationToken = default) => Task.FromResult(inventory());
        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
            => Task.FromResult(inventory().SingleOrDefault(torrent => torrent.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)));
        public override async Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _fileRequests);
            if (fileDelay.HasValue) await Task.Delay(fileDelay.Value, ct);
            return files(hash);
        }
        Task<NativeFileStorageLayout?> ITorrentClient.GetNativeFileStorageLayoutAsync(CancellationToken ct)
            => Task.FromResult(layout);
        Task<List<TorrentTracker>> ITorrentClient.GetTorrentTrackersAsync(string hash, CancellationToken ct)
            => trackers == null ? base.GetTorrentTrackersAsync(hash, ct) : Task.FromResult(trackers(hash));
        Task<TorrentPieceEvidence?> ITorrentClient.GetTorrentPieceEvidenceAsync(string hash, CancellationToken ct)
            => pieces == null ? base.GetTorrentPieceEvidenceAsync(hash, ct) : Task.FromResult(pieces(hash));
        Task<bool> ITorrentClient.DeleteTorrentsAsync(List<string> hashes, bool deleteFiles, CancellationToken ct)
            => delete == null ? base.DeleteTorrentsAsync(hashes, deleteFiles, ct) : Task.FromResult(delete(hashes, deleteFiles));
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
        partial.NativePathReservations.Clear();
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
            MappedPayloadReferences.ReservationsOverlap([first], [second], default, Identity).Should().BeTrue();
            MappedPayloadReferences.ReservationsOverlap([first], [Path.Combine(b, "new", "different")], default, Identity).Should().BeFalse();
            MappedPayloadReferences.ReservationsOverlap([first], [Path.Combine(b, "new")], default, Identity).Should().BeTrue();
            MappedPayloadReferences.ReservationsOverlap([Path.Combine(a, "new")], [second], default, Identity).Should().BeTrue();
            MappedPayloadReferences.ReservationsOverlap([Path.Combine(a, "new")], [Path.Combine(b, "newish", "file")], default, Identity).Should().BeFalse();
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
    [InlineData("unchanged", true)]
    [InlineData("late-arrival", false)]
    [InlineData("priority-change", false)]
    [InlineData("readded", false)]
    [InlineData("after-physical", false)]
    [InlineData("after-physical-priority", false)]
    [InlineData("after-physical-name", false)]
    [InlineData("late-hardlink", false)]
    public async Task MappedResumePlanChecksWholeCohortOnceAndFencesChanges(string change, bool current)
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-shared-resume-batch-");
        try
        {
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = directory.FullName });
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            TorrentInfo Make(string hash, string name, long added = 10)
            {
                var torrent = Item("client", hash, "/downloads/" + name, false, added: added).Torrent;
                torrent.SavePath = "/downloads"; torrent.ContentPath = "/downloads/" + name; torrent.ReportedDownloadPath = "";
                return torrent;
            }
            var first = Make("one", "a.bin"); var second = Make("two", "b.bin");
            File.WriteAllText(Path.Combine(directory.FullName, "a.bin"), "fixture");
            File.WriteAllText(Path.Combine(directory.FullName, "b.bin"), "fixture");
            List<TorrentInfo> members = [first, second];
            var priority = 1;
            var secondName = "b.bin";
            var native = new StorageEndpointFixture(() => members, hash => [new TorrentFile
            {
                Index = 0, Name = hash == "one" ? "a.bin" : secondName, Size = 7, Priority = hash == "two" ? priority : 1, Progress = .73
            }], layout: new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, false));
            using var client = new RegisteredTorrentClient(native);
            first.EndpointBinding = second.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var plan = new SharedStorageGuard.MappedResumePlan([first, second]);
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, first, default, resumePlan: plan)).Should().BeTrue();
            plan.Allows(first).Should().BeTrue(); plan.Allows(second).Should().BeTrue();
            plan.IsCurrent().Should().BeTrue();
            MaintenancePersistence.ReadRaw(db, "monitor:shared-storage-checked:v1:CLIENT").Should().BeNull();
            (await plan.VerifyMembershipAsync(default)).Should().BeFalse("the preliminary plan is not a checked physical scope");
            if (change == "late-arrival") { var peer = Make("three", "c.bin"); peer.EndpointBinding = client.EndpointBinding; members.Add(peer); }
            if (change == "priority-change") priority = 0;
            if (change == "readded") { var peer = Make("two", "b.bin", 11); peer.EndpointBinding = client.EndpointBinding; members[1] = peer; }
            if (change == "late-hardlink")
            {
                var a = Path.Combine(directory.FullName, "a.bin");
                var b = Path.Combine(directory.FullName, "b.bin");
                File.Delete(b);
                if (OperatingSystem.IsWindows()) CreateHardLink(b, a, IntPtr.Zero).Should().BeTrue();
                else
                {
                    using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
                    { ArgumentList = { a, b }, UseShellExecute = false })!;
                    await link.WaitForExitAsync(); link.ExitCode.Should().Be(0);
                }
            }
            var physical = await plan.VerifyPhysicalAsync(default);
            physical.Should().Be(current || change is "after-physical" or "after-physical-priority" or "after-physical-name" or "late-hardlink");
            if (physical)
            {
                native.FileRequests.Should().BeLessThanOrEqualTo(6, "one full inventory and verification for the cohort, not one per torrent");
                var checkedLayout = MaintenancePersistence.ReadRaw(db, "monitor:shared-storage-checked:v1:CLIENT");
                checkedLayout.Should().NotBeNull();
                var checkedRows = (JArray)JObject.Parse(checkedLayout!)["Torrents"]!;
                checkedRows.Should().HaveCount(2);
                checkedRows.Select(row => (string?)row["Hash"]).Should().BeEquivalentTo(["one", "two"]);
                checkedRows.Should().OnlyContain(row => (long)row["AddedOn"]! == 10 && (bool)row["Conflict"]! == (change == "late-hardlink"));
                if (change == "late-hardlink")
                {
                    plan.Allows(first).Should().BeFalse(); plan.Allows(second).Should().BeFalse();
                    SharedStorageGuard.BlocksResume(db, first).Should().BeTrue();
                    SharedStorageGuard.BlocksResume(db, second).Should().BeTrue();
                }
                if (change == "after-physical") { var peer = Make("three", "c.bin"); peer.EndpointBinding = client.EndpointBinding; members.Add(peer); }
                if (change == "after-physical-priority") priority = 0;
                if (change == "after-physical-name") secondName = "a.bin";
                (await plan.VerifyMembershipAsync(default)).Should().Be(current || change == "late-hardlink");
            }
            else MaintenancePersistence.ReadRaw(db, "monitor:shared-storage-checked:v1:CLIENT").Should().BeNull();
            var next = new SharedStorageGuard.MappedResumePlan([first, second]);
            next.IsCurrent().Should().BeFalse("a durable checked row is not a standalone native write authorization");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(200, 2, false, false, false, null)]
    [InlineData(400, 0, false, false, false, null)]
    [InlineData(200, 1, true, false, false, null)]
    [InlineData(200, 1, true, true, false, null)]
    [InlineData(200, 0, true, true, true, null)]
    [InlineData(200, 0, false, false, false, "added")]
    [InlineData(200, 0, false, false, false, "renamed")]
    public async Task MappedFreeSpaceResumesUseOneNativeRequestAndIndependentReceipts(int status, int resumed, bool lateTracker, bool duringMembership, bool lateAbsent, string? latePeer)
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-free-space-resume-batch-");
        using var listener = LoopbackHttpListener.Start(out var port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var config = new TorrentarrConfig(); config.Settings.Tagless = true;
            config.TorrentClients["client"] = new()
            {
                Host = "127.0.0.1",
                Port = port,
                AutoResume = true,
                ManagedCategories = ["movies"],
                DownloadPath = "/downloads",
                FreeSpace = [new() { Path = directory.FullName, Enabled = true, Limit = "1" }]
            };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = directory.FullName });
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            TorrentInfo Make(string hash, string name)
            {
                var torrent = Item("client", hash, "/downloads/" + name, false).Torrent;
                torrent.Category = "movies"; torrent.Tags = ""; torrent.IsPrivate = false; torrent.SeedingTime = 0; torrent.SavePath = "/downloads"; torrent.ContentPath = "/downloads/" + name; torrent.ReportedDownloadPath = "";
                return torrent;
            }
            var first = Make("one", "a.bin"); var second = Make("two", "b.bin");
            var peer = Make("three", latePeer == "added" ? "a.bin" : "c.bin");
            peer.Category = "manual";
            peer.State = "downloading";
            File.WriteAllText(Path.Combine(directory.FullName, "a.bin"), "fixture");
            File.WriteAllText(Path.Combine(directory.FullName, "b.bin"), "fixture");
            File.WriteAllText(Path.Combine(directory.FullName, "c.bin"), "fixture");
            bool membershipRead = false, secondPresent = true, peerPresent = latePeer == "renamed", peerChanged = false;
            var native = new StorageEndpointFixture(() =>
            {
                List<TorrentInfo> members = [first];
                if (secondPresent) members.Add(second);
                if (peerPresent) members.Add(peer);
                return members;
            }, hash =>
            {
                if (MaintenancePersistence.ReadRaw(db, "monitor:shared-storage-checked:v1:CLIENT") != null) membershipRead = true;
                return [new TorrentFile { Index = 0, Name = hash == "one" ? "a.bin" : hash == "two" ? "b.bin" : peerChanged ? "a.bin" : "c.bin", Size = 7, Priority = 1, Progress = .73 }];
            }, port: port, layout: new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, false), trackers: hash =>
            {
                if (latePeer != null && hash == "one" && membershipRead)
                {
                    peerPresent = true;
                    peerChanged = true;
                }
                if (lateTracker && hash == "two" && (duringMembership ? membershipRead : MaintenancePersistence.ReadRaw(db, "monitor:shared-storage-checked:v1:CLIENT") != null))
                {
                    if (lateAbsent)
                    {
                        secondPresent = false;
                        throw new HttpRequestException("Not found", null, System.Net.HttpStatusCode.NotFound);
                    }
                    return [new() { Url = "https://primary.invalid/announce", Tier = 0 }, new() { Url = "https://secondary.invalid/announce", Tier = 1 }];
                }
                return [new() { Url = "https://primary.invalid/announce", Tier = 0 }];
            });
            using var client = new RegisteredTorrentClient(native);
            first.EndpointBinding = second.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            registry.Setup(x => x.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client });
            foreach (var torrent in new[] { first, second })
                MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", torrent.Hash, "free-space-pause"),
                    new PauseAttribution { AddedOn = torrent.AddedOn, EndpointBinding = client.EndpointBinding, Owned = true, PauseObserved = true });
            var requests = new List<string>();
            var server = Task.Run(async () =>
            {
                while (!timeout.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
                    var route = context.Request.Url!.AbsolutePath;
                    if (route == "/api/v2/app/version")
                        await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes("v5.1.0"), timeout.Token);
                    else if (route == "/api/v2/torrents/start")
                    {
                        using var reader = new StreamReader(context.Request.InputStream);
                        requests.Add(await reader.ReadToEndAsync(timeout.Token));
                        context.Response.StatusCode = status;
                    }
                    else context.Response.StatusCode = 404;
                    context.Response.Close();
                    if (route == "/api/v2/torrents/start") return;
                }
            });
            try
            {
                var seeding = new Mock<ISeedingService>();
                seeding.Setup(s => s.GetProtectionDecisions(It.IsAny<TorrentInfo>(), It.IsAny<IReadOnlyList<TorrentTracker>>(), It.IsAny<bool>()))
                    .Returns((TorrentInfo _, IReadOnlyList<TorrentTracker> trackers, bool _) => new List<ProtectionDecision> { new() { NativeStopLimitRisk = trackers.Count > 1 } });
                var service = new FreeSpaceService(Microsoft.Extensions.Logging.Abstractions.NullLogger<FreeSpaceService>.Instance, config, registry.Object, db, seeding: lateTracker || latePeer != null ? seeding.Object : null);
                (await service.ProcessAsync(new HashSet<string> { "movies" }, timeout.Token)).Resumed.Should().Be(resumed);
                if (lateAbsent || latePeer != null)
                {
                    if (lateAbsent) secondPresent.Should().BeFalse();
                    if (latePeer != null) peerChanged.Should().BeTrue("the peer changed only during target verification after membership read");
                    requests.Should().BeEmpty("membership changed and the mapped group needs fresh verification");
                }
                else
                {
                    await server;
                    requests.Should().ContainSingle();
                    System.Net.WebUtility.UrlDecode(requests[0]).Should().Be(lateTracker ? "hashes=one" : "hashes=one|two");
                }
                foreach (var torrent in new[] { first, second })
                    (TorrentStateCommands.PendingCommand(db, torrent)?.Stage == "awaiting-observation").Should().Be(!lateAbsent && latePeer == null && status == 200 && (!lateTracker || torrent.Hash == "one"));
            }
            finally { timeout.Cancel(); try { await server; } catch (OperationCanceledException) { } }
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
                (native.FileRequests - requests).Should().Be(4, "every new operation reads current vectors and revalidates them; no persisted native inventory is reused");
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task VerifiedRegularPeerFilterKeepsFolderOwnersAndReducesFreshFileVectorRequests(bool multiEndpoint, bool projected)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-filtered-scope-");
        try
        {
            var mount = SmbStorageProof.FindMount(directory.FullName, FreeSpaceService.ReadLinuxStorageMounts());
            if (mount == null || mount.Filesystem is not ("ext4" or "xfs" or "tmpfs" or "ramfs")) return;
            File.WriteAllText(Path.Combine(directory.FullName, "target.bin"), "fixture");
            var target = Item("client", "target", "/downloads/target.bin", false).Torrent;
            target.SavePath = "/downloads"; target.ContentPath = "/downloads/target.bin"; target.ReportedDownloadPath = ""; target.TotalSize = 7;
            var inventory = new List<TorrentInfo> { target };
            for (var index = 0; index < 12; index++)
            {
                var name = "peer" + index + ".bin";
                File.WriteAllText(Path.Combine(directory.FullName, name), "fixture");
                var peer = Item("client", "peer" + index, "/downloads/" + name, true).Torrent;
                peer.SavePath = "/downloads"; peer.ContentPath = "/downloads/" + name; peer.ReportedDownloadPath = ""; peer.TotalSize = 7;
                inventory.Add(peer);
            }
            var folderRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "folder")).FullName;
            File.WriteAllText(Path.Combine(folderRoot, "one.bin"), "fixture"); File.WriteAllText(Path.Combine(folderRoot, "two.bin"), "fixture");
            var folder = Item("client", "folder", "/downloads/folder", true).Torrent;
            folder.SavePath = "/downloads"; folder.ContentPath = "/downloads/folder"; folder.ReportedDownloadPath = ""; folder.TotalSize = 14;
            inventory.Add(folder);
            List<TorrentFile> ReadFiles(string hash) => hash == "folder"
                ? [new TorrentFile { Index = 0, Name = "folder/one.bin", Size = 7, Priority = 1, Progress = 1 },
                    new TorrentFile { Index = 1, Name = "folder/two.bin", Size = 7, Priority = 1, Progress = 1 }]
                : [new TorrentFile { Index = 0, Name = hash + ".bin", Size = 7, Priority = 1, Progress = hash == "target" ? .73 : 1 }];
            var secondInventory = new List<TorrentInfo>();
            if (multiEndpoint)
            {
                foreach (var torrent in inventory.Where(torrent => torrent.Hash != "target" && (torrent.Hash == "folder" || int.TryParse(torrent.Hash.AsSpan(4), out var index) && index % 2 == 0)).ToArray())
                {
                    inventory.Remove(torrent); torrent.ClientInstanceId = "other";
                    torrent.ContentPath = torrent.ContentPath.Replace("/downloads/", "/mirror/", StringComparison.Ordinal); torrent.SavePath = "/mirror";
                    secondInventory.Add(torrent);
                }
            }
            var native = new StorageEndpointFixture(() => inventory, ReadFiles);
            var secondNative = new StorageEndpointFixture(() => secondInventory, ReadFiles, port: 10002);
            using var other = new RegisteredTorrentClient(secondNative);
            foreach (var torrent in secondInventory) torrent.EndpointBinding = other.EndpointBinding;
            using var client = new RegisteredTorrentClient(native);
            foreach (var torrent in inventory) torrent.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = directory.FullName });
            if (multiEndpoint)
            {
                config.TorrentClients["other"] = new() { Host = "127.0.0.1", Port = 10002 };
                config.TorrentClients["other"].Maintenance.PathMappings.Add(new() { ClientPath = "/mirror", LocalPath = directory.FullName });
                registry.Setup(x => x.GetClient("other")).Returns(other);
            }
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var ticket = projected ? new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "placement", "new") : null;
            if (projected) Directory.CreateDirectory(Path.Combine(directory.FullName, "new"));
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default,
                projectedSave: projected ? "/downloads/new" : null, projection: ticket)).Should().BeTrue();
            (native.FileRequests + secondNative.FileRequests).Should().BeLessThanOrEqualTo(6,
                "only the target and the unexcluded folder owner need current vectors, not all fourteen owners, including projected writes across endpoints");
            if (ticket != null) await SharedStorageGuard.FinishProjectionAsync(db, ticket, "not-dispatched", default);
            // A new hardlink defeats single-link proof and must be found in the complete fallback inventory.
            File.Delete(Path.Combine(directory.FullName, "peer0.bin"));
            using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
            { ArgumentList = { Path.Combine(directory.FullName, "target.bin"), Path.Combine(directory.FullName, "peer0.bin") }, UseShellExecute = false })!;
            await link.WaitForExitAsync(); link.ExitCode.Should().Be(0);
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
            SharedStorageGuard.HasConfirmedWritableConflict(db, target).Should().BeTrue();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedRegularPeerFilterMustKeepHiddenIncompleteAliasReservation(bool mapped)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-filtered-hidden-");
        try
        {
            var mount = SmbStorageProof.FindMount(directory.FullName, FreeSpaceService.ReadLinuxStorageMounts());
            if (mapped && (mount == null || mount.Filesystem is not ("ext4" or "xfs" or "tmpfs" or "ramfs"))) return;
            File.WriteAllText(Path.Combine(directory.FullName, "peer.bin"), "fixture");
            Directory.CreateDirectory(Path.Combine(directory.FullName, ".unwanted"));
            File.WriteAllText(Path.Combine(directory.FullName, ".unwanted", "peer.bin.!qB"), "fixture");
            var target = Item("client", "target", "/downloads/.unwanted/peer.bin.!qB", false).Torrent;
            target.SavePath = "/downloads"; target.ContentPath = "/downloads/.unwanted/peer.bin.!qB"; target.ReportedDownloadPath = ""; target.TotalSize = 7;
            var peer = Item("client", "peer", "/downloads/peer.bin", true).Torrent;
            peer.SavePath = "/downloads"; peer.ContentPath = "/downloads/peer.bin"; peer.ReportedDownloadPath = ""; peer.TotalSize = 7;
            var native = new StorageEndpointFixture(() => [target, peer], hash => [new TorrentFile { Index = 0,
                Name = hash == "target" ? ".unwanted/peer.bin.!qB" : "peer.bin", Size = 7, Priority = 1, Progress = hash == "target" ? .73 : 1 }]);
            using var client = new RegisteredTorrentClient(native);
            target.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            if (mapped) config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = directory.FullName });
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
            SharedStorageGuard.HasConfirmedWritableConflict(db, target).Should().BeTrue();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OrdinaryMappedWriteRequiresOnlyRelevantPeerWhileStrictIndependenceRequiresGlobalProof(bool related, bool disabled)
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-scoped-client-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "a.bin"), "fixture");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["other"] = new() { Host = "127.0.0.1", Port = 10002, Disabled = disabled };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = directory.FullName });
            if (related) config.TorrentClients["other"].Maintenance.PathMappings.Add(new() { ClientPath = "/different", LocalPath = directory.FullName });
            var target = Item("client", "one", "/downloads/a.bin", false).Torrent;
            target.SavePath = "/downloads"; target.ContentPath = "/downloads/a.bin"; target.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "a.bin", Size = 7, Priority = 1, Progress = .73 }]));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().Be(!related);
            SharedStorageGuard.BlocksResume(db, target).Should().Be(related);
            (await SharedStorageGuard.VerifyIndependentStorageAsync(db, config, registry.Object, target, default)).Should().BeFalse();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task NativeOnlyEndpointAliasReceivesCurrentMappedPhysicalProtection()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-scoped-alias-");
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
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["alias"] = new() { Host = "127.0.0.1", Port = 10001, Disabled = true };
            config.TorrentClients["alias"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = directory.FullName });
            var target = Item("client", "one", "/downloads/a.bin", false).Torrent;
            target.SavePath = "/downloads"; target.ContentPath = "/downloads/a.bin"; target.ReportedDownloadPath = "";
            var peer = Item("client", "two", "/downloads/b.bin", true).Torrent;
            peer.SavePath = "/downloads"; peer.ContentPath = "/downloads/b.bin"; peer.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target, peer],
                hash => [new TorrentFile { Index = 0, Name = hash == "one" ? "a.bin" : "b.bin", Size = 7, Priority = 1, Progress = hash == "one" ? .73 : 1 }]));
            target.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
            SharedStorageGuard.HasConfirmedWritableConflict(db, target).Should().BeTrue();
            SharedStorageGuard.HasConfirmedWritableConflict(db, peer).Should().BeTrue();
            target.ClientInstanceId = "alias";
            SharedStorageGuard.HasConfirmedWritableConflict(db, target).Should().BeTrue("the same native incarnation must retain its hold through another configured alias");
            target.EndpointBinding = new string('B', 64);
            SharedStorageGuard.IsShared(db, target).Should().BeFalse("an equal hash on another actual endpoint is independent");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task OverlappingAliasMappingsWithDifferentRootsCannotAuthorizeScopedWrite()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-conflicting-alias-");
        try
        {
            var original = Directory.CreateDirectory(Path.Combine(directory.FullName, "original", "pack")).FullName;
            var alternate = Directory.CreateDirectory(Path.Combine(directory.FullName, "alternate")).FullName;
            File.WriteAllText(Path.Combine(original, "a.bin"), "fixture");
            File.WriteAllText(Path.Combine(alternate, "a.bin"), "fixture");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["alias"] = new() { Host = "127.0.0.1", Port = 10001, Disabled = true };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = Path.GetDirectoryName(original)! });
            config.TorrentClients["alias"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads/pack", LocalPath = alternate });
            var target = Item("client", "one", "/downloads/pack/a.bin", false).Torrent;
            target.SavePath = "/downloads/pack"; target.ContentPath = "/downloads/pack/a.bin"; target.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "a.bin", Size = 7, Priority = 1, Progress = .73 }]));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
            SharedStorageGuard.BlocksResume(db, target).Should().BeTrue();
            SharedStorageGuard.HasConfirmedWritableConflict(db, target).Should().BeFalse();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task TrackerNotFoundIsRoutineOnlyAfterExactNativeAbsence(bool absent, bool retireDuringCheck)
    {
        var torrent = Item("client", new string('A', 40), "/downloads/file.bin", false).Torrent;
        RegisteredTorrentClient? source = null;
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() =>
        {
            if (retireDuringCheck) source!.Dispose();
            return absent ? [] : [torrent];
        }, _ => [], trackers: _ => throw new HttpRequestException("Not found", null, System.Net.HttpStatusCode.NotFound)));
        source = client;
        torrent.EndpointBinding = client.EndpointBinding;
        Func<Task> read = async () => { await TrackerObservation.ReadAsync(client, torrent, default); };
        if (retireDuringCheck) await read.Should().ThrowAsync<RetiredTorrentClientException>();
        else if (absent) await read.Should().ThrowAsync<NativeTorrentAbsentException>();
        else await read.Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("unmatched-zero", true)]
    [InlineData("configured-partial", true)]
    [InlineData("unmatched-partial", false)]
    [InlineData("threshold", false)]
    [InlineData("old-peak", false)]
    [InlineData("rebound-endpoint", false)]
    [InlineData("late-tracker", false)]
    [InlineData("late-progress", false)]
    [InlineData("late-size", false)]
    [InlineData("late-selection", false)]
    [InlineData("failed-parking", false)]
    [InlineData("contradictory-piece-progress", false)]
    [InlineData("contradictory-remaining-progress", false)]
    [InlineData("contradictory-file-progress", false)]
    [InlineData("late-candidate-vector", false)]
    [InlineData("alternate-peer", true)]
    [InlineData("alternate-retained-peer", true)]
    [InlineData("mismatched-pieces", false)]
    [InlineData("both-complete-public", true)]
    [InlineData("both-complete-protected", false)]
    public async Task VerifiedUnprotectedDuplicateRetiresRecordOnlyAndKeepsSurvivorClaim(string scenario, bool expected)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.Settings.Tagless = true;
        config.TorrentClients["client"] = new()
        {
            Host = "127.0.0.1",
            Port = 10001,
            ManagedCategories = ["movies"],
            CategorySeeding = new()
            { RemoveTorrent = 3, Protection = new() { Enabled = scenario != "both-complete-public", DownloadThresholdPercent = 10 } }
        };
        if (scenario is "configured-partial" or "threshold" or "both-complete-protected" or "late-progress" or "contradictory-piece-progress" or "contradictory-remaining-progress" or "contradictory-file-progress") config.TorrentClients["client"].Trackers.Add(new() { Uri = "https://tracker.invalid/announce", Protection = new() { DownloadThresholdPercent = 10 } });
        if (scenario == "late-tracker") config.TorrentClients["client"].Trackers.Add(new() { Uri = "https://secondary.invalid/announce", Protection = new() { DownloadThresholdPercent = 0 } });
        var progress = scenario switch { "configured-partial" or "unmatched-partial" or "contradictory-piece-progress" or "contradictory-remaining-progress" or "contradictory-file-progress" => .05, "threshold" => .1, "both-complete-public" or "both-complete-protected" => 1d, _ => 0d };
        TorrentInfo Make(string hash, long added, double value) => new()
        {
            Hash = hash,
            AddedOn = added,
            ClientInstanceId = "qBit", // Native DTO default; stage must bind the actual configured client.
            Category = "movies",
            Tags = "",
            SavePath = "/downloads",
            ContentPath = "/downloads/file.bin",
            ReportedDownloadPath = "",
            ReportedHasMetadata = true,
            State = value == 1 ? "stalledUP" : "stalledDL",
            CompletionOn = value == 1 ? 3 : -1,
            Progress = value,
            TotalSize = 100,
            Size = 100,
            AmountLeft = (long)(100 - value * 100),
            Downloaded = (long)(value * 100),
            Uploaded = 0,
            DownloadSpeed = 0,
            UploadSpeed = 0,
            NumSeeds = 0,
            NumLeechs = 0,
            SuperSeeding = false,
            IsPrivate = scenario != "both-complete-public",
            Ratio = 0,
            SeedingTime = 0,
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1
        };
        var survivor = Make(new string('A', 40), 1, 1); var candidate = Make(new string('B', 40), 3, progress);
        if (scenario == "contradictory-remaining-progress") candidate.AmountLeft = 80;
        var inventory = new List<TorrentInfo> { survivor, candidate }; var calls = new List<(List<string> Hashes, bool Files)>();
        var originalSurvivorHash = survivor.Hash;
        if (scenario == "alternate-retained-peer")
        {
            survivor.RatioLimit = 1;
            survivor.ShareLimitsMode = "MatchAny";
            survivor.ShareLimitAction = "Remove";
        }
        var alternate = scenario is "alternate-peer" or "alternate-retained-peer" ? Make(new string('C', 40), 2, 1) : null;
        if (alternate != null) inventory.Add(alternate);
        var lateCandidateReads = 0; var pieceReads = 0; bool lateSelection = false;
        var hashes = Enumerable.Range(0, 100).Select(index => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData([(byte)index]))).ToArray();
        var native = new StorageEndpointFixture(() => inventory, hash => [new TorrentFile { Index = 0, Name = "file.bin", Size = 100,
            Priority = hash == candidate.Hash && (lateSelection || scenario == "late-candidate-vector" && TorrentStateCommands.PendingCommand(db, candidate) != null && ++lateCandidateReads >= 3) ? 0 : 1,
            Progress = scenario == "contradictory-file-progress" && hash == candidate.Hash ? .2 : inventory.Single(item => item.Hash == hash).Progress, PieceRange = [0, 99] }], trackers: hash =>
            {
                if (hash == candidate.Hash && TorrentStateCommands.PendingCommand(db, candidate) != null)
                {
                    if (scenario == "late-selection") lateSelection = true;
                    if (scenario == "late-tracker") return [new() { Tier = 0, Url = "https://tracker.invalid/announce", Status = 2 }, new() { Tier = 1, Url = "https://secondary.invalid/announce", Status = 2 }];
                    if (scenario is "late-progress" or "late-size")
                    {
                        var changed = Make(candidate.Hash, candidate.AddedOn, scenario == "late-progress" ? .1 : 0);
                        if (scenario == "late-size") changed.Size = 50;
                        changed.ClientInstanceId = "client"; changed.EndpointBinding = candidate.EndpointBinding;
                        inventory[inventory.FindIndex(item => item.Hash == candidate.Hash)] = changed;
                    }
                }
                return [new() { Tier = 0, Url = "https://tracker.invalid/announce", Status = 2 }];
            },
            pieces: hash =>
            {
                pieceReads++;
                var item = inventory.Single(t => t.Hash == hash);
                return new TorrentPieceEvidence(hash, null, item.AddedOn, 1, 100,
                    (scenario == "mismatched-pieces" && hash == candidate.Hash || scenario == "alternate-peer" && hash == originalSurvivorHash) ? hashes.Reverse().ToArray() : hashes,
                    Enumerable.Range(0, 100).Select(index => index < ((scenario is "contradictory-piece-progress" or "contradictory-remaining-progress") && hash == candidate.Hash ? 20 : item.Progress * 100) ? 2 : 0).ToArray());
            }, delete: (hashes, files) => { calls.Add((hashes, files)); inventory.RemoveAll(item => hashes.Contains(item.Hash)); return true; });
        using var client = new RegisteredTorrentClient(native);
        candidate.EndpointBinding = survivor.EndpointBinding = client.EndpointBinding; if (alternate != null) alternate.EndpointBinding = client.EndpointBinding;
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", candidate.Hash, "protection-progress"), new ProtectionObservation
        { AddedOn = candidate.AddedOn, EndpointBinding = scenario == "rebound-endpoint" ? new string('F', 64) : candidate.EndpointBinding, LastObserved = DateTimeOffset.UtcNow, MaximumDownloadPercent = scenario == "old-peak" ? 20 : progress * 100 });
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
        registry.Setup(x => x.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client });
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<SeedingService>.Instance;
        var seeding = new SeedingService(logger, db, config, registry.Object);
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        await NativeDuplicateRetirement.StageAsync(db, config, registry.Object, client, "client", inventory, default);
        if (scenario == "failed-parking")
            MaintenancePersistence.Write(db, FailedTorrentReceipt.Key(candidate), new FailedTorrentReceipt(candidate.AddedOn, "server", "client", "MOVIES", "movies", "parked",
                candidate.SavePath, candidate.ContentPath, "queue", [7], false, false, [], NativeEndpointBinding: candidate.EndpointBinding));
        await NativeDuplicateRetirement.RecoverAsync(db, config, registry.Object, seeding, null, services.GetRequiredService<IServiceScopeFactory>(), logger, DateTime.UtcNow, default);
        if (scenario is "threshold" or "old-peak" or "both-complete-protected") pieceReads.Should().Be(0);
        if (alternate != null)
        {
            calls.Should().BeEmpty("first completed peer has mismatched pieces or unsafe native retention limits");
            // Focus the disposable test on the candidate's next ordered peer instead of other due candidates.
            await db.MaintenanceState.Where(row => row.Key.Contains("|native-duplicate-check:") && !row.Key.Contains(candidate.Hash)).ExecuteDeleteAsync();
            await NativeDuplicateRetirement.RecoverAsync(db, config, registry.Object, seeding, null, services.GetRequiredService<IServiceScopeFactory>(), logger, DateTime.UtcNow.AddMinutes(2), default);
            survivor = alternate;
        }
        if (expected)
        {
            calls.Should().ContainSingle(); calls[0].Hashes.Should().Equal(candidate.Hash); calls[0].Files.Should().BeFalse();
            inventory.Should().Contain(survivor).And.NotContain(candidate);
            inventory.Should().HaveCount(alternate == null ? 1 : 2);
            TorrentStateCommands.PendingCommand(db, candidate)?.Stage.Should().Be("awaiting-observation");
            TorrentStateCommands.PendingCommand(db, survivor)?.Kind.Should().Be(TorrentStateCommands.DuplicateRetain);
            var observedAt = DateTime.UtcNow.AddSeconds(1).Ticks;
            var observed = new FreeSpaceInventory { ObservedClients = { ["client"] = observedAt }, ObservedEndpoints = { ["client"] = client.EndpointBinding } };
            observed.Torrents.Add(new("client", client, survivor, observedAt));
            await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, observed, (torrent, proof, token) => DuplicateTorrentPayload.VerifySurvivorAsync(config, registry.Object, torrent, proof, token),
                (_, _, _) => Task.FromResult(true), default);
            TorrentStateCommands.PendingCommand(db, survivor).Should().BeNull();
        }
        else { calls.Should().BeEmpty(); inventory.Should().HaveCount(2); }
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("vector-changed")]
    [InlineData("other-path")]
    [InlineData("read-only")]
    public async Task NativePositivePendingCheckCannotClearUnrelatedEvidenceOrWaitForGlobalRetry(string scenario)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
        TorrentInfo Make(string hash, string name, bool complete)
        {
            var torrent = Item("client", hash, "/downloads/" + name, complete).Torrent;
            torrent.SavePath = "/downloads"; torrent.ContentPath = "/downloads/" + name; torrent.ReportedDownloadPath = ""; torrent.Category = "movies"; return torrent;
        }
        var first = Make("one", "shared.bin", true); var second = Make("two", scenario == "other-path" ? "different.bin" : "shared.bin", scenario == "read-only");
        var other = Make("three", "unrelated.bin", false); var reads = 0;
        var native = new StorageEndpointFixture(() => [first, second, other], hash =>
        {
            reads++; return [new TorrentFile { Index = 0, Name = hash == "two" && scenario == "other-path" ? "different.bin" : "shared.bin", Size = 100,
                Priority = scenario == "vector-changed" && reads > 2 ? 0 : 1, Progress = hash == "one" || scenario == "read-only" ? 1 : .73 }];
        });
        using var client = new RegisteredTorrentClient(native);
        foreach (var torrent in new[] { first, second, other }) torrent.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
        var at = DateTime.UtcNow.AddMinutes(-3).Ticks;
        string Key(TorrentInfo t) => MaintenancePersistence.Key("client", t.Hash, "endpoint:" + t.EndpointBinding + ":" + t.AddedOn + "|shared-storage");
        foreach (var torrent in new[] { first, second, other })
            MaintenancePersistence.Write(db, Key(torrent), new { torrent.AddedOn, torrent.EndpointBinding, ObservedAt = at, Shared = false, WritableConflict = false, Pending = true, PhysicalPending = false, PendingSince = at });
        const string globalRetry = "monitor:shared-storage-preview-retry:v1";
        MaintenancePersistence.Write(db, globalRetry, new { Next = DateTime.UtcNow.AddMinutes(30).Ticks });
        var unrelated = MaintenancePersistence.ReadRaw(db, Key(other)); var retry = MaintenancePersistence.ReadRaw(db, globalRetry);
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        await SharedStorageGuard.PendingClientsAsync(db, config, default, registry.Object, reporter, DateTime.UtcNow);
        var active = await db.OperationalIssues.AsNoTracking().Where(issue => issue.Code == SharedStorageGuard.PendingCode).OrderBy(issue => issue.Id).ToArrayAsync();
        var selected = active.Where(issue => !issue.SubjectId.Contains(":THREE:", StringComparison.Ordinal)).ToArray();
        await SharedStorageGuard.RecoverNativePendingAsync(db, config, registry.Object, reporter, selected, DateTime.UtcNow, default);
        SharedStorageGuard.HasConfirmedWritableConflict(db, first).Should().Be(scenario == "exact");
        SharedStorageGuard.HasConfirmedWritableConflict(db, second).Should().Be(scenario == "exact");
        MaintenancePersistence.ReadRaw(db, Key(other)).Should().Be(unrelated);
        MaintenancePersistence.ReadRaw(db, globalRetry).Should().Be(retry);
        reads.Should().BeLessThanOrEqualTo(4);
        if (scenario == "exact")
        {
            (await db.OperationalIssues.AsNoTracking().CountAsync(issue => issue.Code == SharedStorageGuard.IssueCode)).Should().Be(2);
            foreach (var issue in active) (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id)).ResolvedAt.Should().BeNull();
            await db.OperationalIssues.Where(issue => issue.Code == SharedStorageGuard.IssueCode).ExecuteUpdateAsync(set => set.SetProperty(row => row.FirstObserved, DateTime.UtcNow.AddMinutes(-1)));
            await SharedStorageGuard.RecoverNativePendingAsync(db, config, registry.Object, reporter, selected, DateTime.UtcNow, default);
            (await db.OperationalIssues.AsNoTracking().CountAsync(issue => issue.Code == SharedStorageGuard.PendingCode && issue.ResolvedAt != null)).Should().Be(2);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedMappedPendingRecoversWhenRelevantEndpointReturnsDespiteUnrelatedDisabledClient(bool legacy)
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-scoped-recovery-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "a.bin"), "fixture");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["peer"] = new() { Host = "127.0.0.1", Port = 10002 };
            config.TorrentClients["unrelated"] = new() { Host = "127.0.0.1", Port = 10003, Disabled = true };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = directory.FullName });
            config.TorrentClients["peer"].Maintenance.PathMappings.Add(new() { ClientPath = "/peer", LocalPath = directory.FullName });
            var target = Item("client", "one", "/downloads/a.bin", false).Torrent;
            target.SavePath = "/downloads"; target.ContentPath = "/downloads/a.bin"; target.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "a.bin", Size = 7, Priority = 1, Progress = .73 }]));
            using var peer = new RegisteredTorrentClient(new StorageEndpointFixture(() => [], _ => [], port: 10002));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
            SharedStorageGuard.BlocksResume(db, target).Should().BeTrue();
            var old = DateTime.UtcNow.AddMinutes(-3).Ticks;
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.ObservedAt',{old},'$.PendingSince',{old}) WHERE Key LIKE '%|shared-storage'");
            await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
            using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
            if (legacy)
                await db.Database.ExecuteSqlRawAsync("UPDATE torrentarr_maintenance_state SET Data=json_remove(Data,'$.PhysicalEndpoints') WHERE Key LIKE '%|shared-storage'");
            await SharedStorageGuard.PendingClientsAsync(db, config, default, registry.Object, reporter, DateTime.UtcNow);
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(); issue.Code.Should().Be(SharedStorageGuard.PendingCode);
            if (!legacy)
            {
                var saved = config.TorrentClients["peer"];
                config.TorrentClients.Remove("peer");
                await SharedStorageGuard.RecoverScopedPendingAsync(db, config, registry.Object, reporter, DateTime.UtcNow, default);
                SharedStorageGuard.BlocksResume(db, target).Should().BeTrue("the previously relevant endpoint was not verified or proven separate");
                config.TorrentClients["peer"] = saved;
            }
            registry.Setup(x => x.GetClient("peer")).Returns(peer);
            await SharedStorageGuard.RecoverScopedPendingAsync(db, config, registry.Object, reporter, DateTime.UtcNow, default);
            SharedStorageGuard.BlocksResume(db, target).Should().BeFalse();
            (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id)).ResolvedAt.Should().NotBeNull();
            (await SharedStorageGuard.VerifyIndependentStorageAsync(db, config, registry.Object, target, default)).Should().BeFalse();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ConcurrentDistinctNativeTorrentsCannotReserveTheSameFuturePathAndUnknownOutcomeSurvivesRestart()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-projected-reservation-");
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={Path.Combine(directory.FullName, "state.db")};Pooling=False").Options;
            await using var firstDb = new TorrentarrDbContext(options);
            await firstDb.Database.EnsureCreatedAsync();
            await using var secondDb = new TorrentarrDbContext(options);
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            var first = Item("client", "one", "/first/same.bin", false).Torrent;
            var second = Item("client", "two", "/second/same.bin", false).Torrent;
            first.SavePath = "/first"; first.ContentPath = "/first/same.bin"; first.ReportedDownloadPath = "";
            second.SavePath = "/second"; second.ContentPath = "/second/same.bin"; second.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [first, second],
                _ => [new TorrentFile { Index = 0, Name = "same.bin", Size = 100, Progress = .73, Priority = 1 }], fileDelay: TimeSpan.FromMilliseconds(20)));
            first.EndpointBinding = second.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var a = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "placement", "new");
            var b = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "placement", "new");
            var results = await Task.WhenAll(
                SharedStorageGuard.VerifyNativeWriteAsync(firstDb, config, registry.Object, client, first, default, projectedSave: "/new", projection: a),
                SharedStorageGuard.VerifyNativeWriteAsync(secondDb, config, registry.Object, client, second, default, projectedSave: "/new", projection: b));
            results.Count(allowed => allowed).Should().Be(1);
            var winner = results[0] ? first : second;
            var ticket = results[0] ? a : b;
            await SharedStorageGuard.FinishProjectionAsync(firstDb, ticket, "uncertain", default);
            await using var reopened = new TorrentarrDbContext(options);
            (await SharedStorageGuard.VerifyNativeWriteAsync(reopened, config, registry.Object, client, winner, default)).Should().BeFalse("an unknown earlier placement remains reserved even across DB contexts");
            winner.SavePath = "/new"; winner.ContentPath = "/new/same.bin"; winner.Category = "new";
            await SharedStorageGuard.RecoverProjectionClaimsAsync(reopened, config, registry.Object, Mock.Of<IOperationalIssueReporter>(), default);
            var claimRaw = SharedStorageGuard.ReadProjectionReceipt(reopened, ticket.ActionId)!;
            ((string?)Newtonsoft.Json.Linq.JObject.Parse(claimRaw)["Stage"]).Should().Be("resolved");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task StandaloneBackupNormalizesPreparedProjectionWithoutChangingLiveEvidence()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-projection-backup-");
        try
        {
            var database = Path.Combine(directory.FullName, "state.db");
            var backup = Path.Combine(directory.FullName, "backup.db");
            TorrentarrDbContext Open(string file) => new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);
            await using var db = Open(database); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            var target = Item("client", "target", "/old/a.bin", false).Torrent;
            target.SavePath = "/old"; target.ContentPath = "/old/a.bin"; target.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "a.bin", Size = 100, Progress = .73, Priority = 1 }]));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var ticket = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "placement", "new");
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default, projectedSave: "/new", projection: ticket)).Should().BeTrue();
            var key = "monitor:shared-storage-projection:" + ticket.ActionId;
            const string generation = "monitor:shared-storage-projection-generation:v1";
            var source = MaintenancePersistence.ReadRaw(db, key)!;
            var sourceGeneration = MaintenancePersistence.ReadRaw(db, generation);
            var malformedKey = "monitor:shared-storage-projection:" + Guid.NewGuid().ToString("N");
            const string malformed = "{\"Stage\":\"prepared\"}";
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({malformedKey}, {malformed})");
            var malformedResolvedKey = "monitor:shared-storage-projection:" + Guid.NewGuid().ToString("N");
            const string malformedResolved = "{\"Stage\":\"resolved\"}";
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({malformedResolvedKey}, {malformedResolved})");
            (await DatabaseHealthService.BackupFileAsync(database, backup, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)).Should().BeTrue();
            await using var restored = Open(backup);
            var restoredClaim = Newtonsoft.Json.Linq.JObject.Parse(MaintenancePersistence.ReadRaw(restored, key)!);
            ((string?)restoredClaim["Stage"]).Should().Be("uncertain");
            ((long)restoredClaim["RecordedAt"]!).Should().BeGreaterThanOrEqualTo((long)Newtonsoft.Json.Linq.JObject.Parse(source)["RecordedAt"]!);
            MaintenancePersistence.ReadRaw(restored, generation).Should().NotBe(sourceGeneration);
            MaintenancePersistence.ReadRaw(restored, malformedKey).Should().Be(malformed);
            MaintenancePersistence.ReadRaw(db, key).Should().Be(source);
            MaintenancePersistence.ReadRaw(db, generation).Should().Be(sourceGeneration);
            target.SavePath = "/new"; target.ContentPath = "/new/a.bin"; target.Category = "new";
            var reporter = new Mock<IOperationalIssueReporter>();
            await SharedStorageGuard.RecoverProjectionClaimsAsync(restored, config, registry.Object, reporter.Object, default);
            ((string?)Newtonsoft.Json.Linq.JObject.Parse(SharedStorageGuard.ReadProjectionReceipt(restored, ticket.ActionId)!)["Stage"]).Should().Be("resolved", "unreadable evidence must not wedge independently verifiable claims");
            reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == SharedStorageGuard.UnreadableProjectionCode), It.IsAny<CancellationToken>()), Times.Exactly(2));
            MaintenancePersistence.ReadRaw(restored, malformedResolvedKey).Should().Be(malformedResolved);
            MaintenancePersistence.ReadRaw(restored, malformedKey).Should().Be(malformed);
            (await SharedStorageGuard.VerifyNativeWriteAsync(restored, config, registry.Object, client, target, default)).Should().BeFalse("an unreadable reservation cannot establish independence");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ProjectedAndDestructiveReservationsShareTheSameAdmissionFence()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-mutation-reservation-");
        try
        {
            var path = Path.Combine(root.FullName, "a.bin"); File.WriteAllText(path, "fixture");
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={Path.Combine(root.FullName, "state.db")};Pooling=False").Options;
            await using var db = new TorrentarrDbContext(options); await db.Database.EnsureCreatedAsync();
            await using var otherDb = new TorrentarrDbContext(options);
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = root.FullName });
            var item = Item("client", "target", "/downloads/a.bin", true, local: path);
            var target = item.Torrent; target.SavePath = "/downloads"; target.ContentPath = "/downloads/a.bin"; target.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "a.bin", Size = 7, Priority = 1, Progress = 1 }], layout: new(NativeUnwantedFolderMode.Direct, false)));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var originalGeneration = SharedStorageGuard.StorageGeneration(db);
            var removal = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "removal");
            (await SharedStorageGuard.ReserveNativeRemovalAsync(db, config, registry.Object, client, item, [path], removal, originalGeneration, default)).Should().BeTrue();
            SharedStorageGuard.LocalProjectionProtection(otherDb, config, registry.Object).Should().Contain(path);
            var projected = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "priority");
            (await SharedStorageGuard.VerifyNativeWriteAsync(otherDb, config, registry.Object, client, target, default,
                proposedPriorities: new Dictionary<int, int> { [0] = 0 }, projection: projected)).Should().BeFalse();
            var invoked = false;
            SharedStorageGuard.ExecuteLocalRemoval(otherDb, config, registry.Object, "client", path, SharedStorageGuard.StorageGeneration(otherDb), () => invoked = true, default).Should().BeFalse();
            invoked.Should().BeFalse();
            await SharedStorageGuard.FinishProjectionAsync(db, removal, "not-dispatched", default);
            // Advance the disposable diagnostic clock past its normal scoped retry delay.
            var prior = DateTime.UtcNow.AddMinutes(-3).Ticks;
            await otherDb.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.First',{prior},'$.Observed',{prior},'$.Next',{prior}) WHERE Key LIKE '%|shared-storage-prospective:%'");
            (await SharedStorageGuard.VerifyNativeWriteAsync(otherDb, config, registry.Object, client, target, default,
                proposedPriorities: new Dictionary<int, int> { [0] = 0 }, projection: projected)).Should().BeTrue();
            var laterRemoval = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "removal");
            (await SharedStorageGuard.ReserveNativeRemovalAsync(db, config, registry.Object, client, item, [path], laterRemoval,
                SharedStorageGuard.StorageGeneration(db), default)).Should().BeNull("an earlier mutation of the exact incarnation is unresolved");
            await SharedStorageGuard.FinishProjectionAsync(otherDb, projected, "not-dispatched", default);
            File.Exists(path).Should().BeTrue();
            SharedStorageGuard.ExecuteLocalRemoval(db, config, registry.Object, "client", path, originalGeneration,
                () => invoked = true, default).Should().BeFalse("an older ownership observation cannot admit a fresh mutation");
            SharedStorageGuard.ExecuteLocalRemoval(db, config, registry.Object, "client", path, SharedStorageGuard.StorageGeneration(db),
                () => { SharedStorageGuard.LocalProjectionProtection(otherDb, config, registry.Object).Should().Contain(path); File.Delete(path); }, default).Should().BeTrue();
            SharedStorageGuard.LocalProjectionProtection(otherDb, config, registry.Object).Should().BeEmpty();
            File.Exists(path).Should().BeFalse();
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicatePairAndNativeProjectionCannotAdmitConflictingActions(bool projectionFirst)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-duplicate-projection-");
        try
        {
            var path = Path.Combine(root.FullName, "a.bin"); File.WriteAllText(path, "fixture");
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={Path.Combine(root.FullName, "state.db")};Pooling=False").Options;
            await using var db = new TorrentarrDbContext(options); await db.Database.EnsureCreatedAsync();
            await using var otherDb = new TorrentarrDbContext(options);
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = root.FullName });
            var item = Item("client", new string('a', 40), "/downloads/a.bin", true, local: path);
            var target = item.Torrent; target.SavePath = "/downloads"; target.ContentPath = "/downloads/a.bin"; target.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "a.bin", Size = 7, Priority = 1, Progress = 1 }], layout: new(NativeUnwantedFolderMode.Direct, false)));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var survivor = Item("other", new string('b', 40), "/downloads/b.bin", true, endpoint: new string('B', 64)).Torrent;
            var ticket = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "removal");
            Task<bool?> ReserveAsync() => SharedStorageGuard.ReserveNativeRemovalAsync(otherDb, config, registry.Object, client, item,
                [path], ticket, SharedStorageGuard.StorageGeneration(otherDb), default);
            if (projectionFirst)
            {
                (await ReserveAsync()).Should().BeTrue();
                TorrentStateCommands.TryDispatchDuplicatePair(db, target, survivor, new string('D', 64) + ":" + new string('E', 64)).Should().BeNull();
                await SharedStorageGuard.FinishProjectionAsync(otherDb, ticket, "not-dispatched", default);
                TorrentStateCommands.TryDispatchDuplicatePair(db, target, survivor, new string('D', 64) + ":" + new string('E', 64)).Should().NotBeNull();
            }
            else
            {
                var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, target, survivor, new string('D', 64) + ":" + new string('E', 64));
                pair.Should().NotBeNull();
                (await ReserveAsync()).Should().BeNull();
                TorrentStateCommands.RecordOutcome(db, pair!.Value.Removal, "not-dispatched");
                (await ReserveAsync()).Should().BeTrue();
            }
            File.Exists(path).Should().BeTrue();
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task NativePolicyAbsenceRecoveryRunsWithoutAnyConfiguredFreeSpaceMonitor()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-native-policy-absence-");
        try
        {
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [], _ => []));
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            registry.Setup(x => x.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client });
            var service = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options =>
                options.UseSqlite($"Data Source={Path.Combine(root.FullName, "state.db")};Pooling=False"));
            using var provider = service.BuildServiceProvider(); var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var target = Item("client", new string('a', 40), "/downloads/file.bin", true, endpoint: client.EndpointBinding).Torrent;
            using (var setup = scopes.CreateScope())
            {
                var db = setup.ServiceProvider.GetRequiredService<TorrentarrDbContext>(); await db.Database.EnsureCreatedAsync();
                var command = TorrentStateCommands.TryDispatchNativePolicy(db, target, TorrentStateCommands.NativeTrackerAdd,
                    Newtonsoft.Json.JsonConvert.SerializeObject(new TorrentStateCommands.NativePolicyTarget([new string('A', 64)])));
                command.Should().NotBeNull(); TorrentStateCommands.RecordOutcome(db, command!, "uncertain");
                db.MaintenanceState.Add(new() { Key = "monitor:native-policy-absence-cursor", Data = "{invalid" }); await db.SaveChangesAsync();
            }
            using var coordinator = new MaintenanceCoordinator(config, registry.Object, Mock.Of<ITorrentInventoryService>(), new PathMappingService(),
                Mock.Of<IHardlinkInspector>(), Mock.Of<ISafeDeletionService>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<MaintenanceCoordinator>.Instance, scopes);
            await coordinator.ReconcileOneNativePolicyAbsenceAsync(default);
            using var verification = scopes.CreateScope(); var state = verification.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            TorrentStateCommands.PendingNativePolicyCommand(state, target).Should().BeNull();
            (await state.WorkerHistory.SingleAsync()).Outcome.Should().Be("superseded");
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    public async Task DuplicateProjectionReservationIsExactAndRetiresOnlyWithItsPair(bool confirm, bool remap, bool corrupt)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-duplicate-reservation-");
        try
        {
            var leftPath = Path.Combine(root.FullName, "left.bin");
            var rightPath = Path.Combine(root.FullName, "right.bin");
            File.WriteAllText(leftPath, "fixture"); File.WriteAllText(rightPath, "fixture");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = root.FullName });
            var left = Item("client", new string('a', 40), "/downloads/left.bin", true, local: leftPath);
            var right = Item("peer", new string('b', 40), "/downloads/right.bin", true, local: rightPath);
            config.TorrentClients["peer"] = new() { Host = "127.0.0.1", Port = 10002 };
            config.TorrentClients["peer"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = root.FullName });
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [left.Torrent], _ => []));
            using var peer = new RegisteredTorrentClient(new StorageEndpointFixture(() => [right.Torrent], _ => [], port: 10002));
            foreach (var item in new[] { left, right })
            {
                item.Torrent.EndpointBinding = item == left ? client.EndpointBinding : peer.EndpointBinding;
                item.Torrent.SavePath = "/downloads";
                item.Torrent.ContentPath = item.Files[0].ClientPath;
                item.Torrent.ReportedDownloadPath = "";
            }
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            registry.Setup(x => x.GetClient("peer")).Returns(peer);
            var plan = await SharedStorageGuard.PrepareDuplicateProjectionAsync(db, config, registry.Object, left, right, default);
            plan.Should().NotBeNull();
            SharedStorageGuard.AdvanceProjectionGeneration(db);
            var proof = new string('D', 64) + ":" + new string('E', 64);
            TorrentStateCommands.TryDispatchDuplicatePair(db, left.Torrent, right.Torrent, proof, config, plan).Should().BeNull();
            plan = await SharedStorageGuard.PrepareDuplicateProjectionAsync(db, config, registry.Object, left, right, default);
            plan.Should().NotBeNull();
            var pair = TorrentStateCommands.TryDispatchDuplicatePair(db, left.Torrent, right.Torrent, proof, config, plan);
            pair.Should().NotBeNull();
            var actionId = pair!.Value.Removal.Receipt.ActionId;
            SharedStorageGuard.DuplicateProjectionStillReserved(db, actionId, plan!).Should().BeTrue();
            SharedStorageGuard.DuplicateProjectionStillReserved(db, actionId, plan! with { Preserve = [rightPath] }).Should().BeFalse();
            SharedStorageGuard.LocalProjectionProtection(db, config, registry.Object).Should().Contain([leftPath, rightPath]);
            if (corrupt)
            {
                var old = pair.Value.Removal.Receipt with { Stage = "confirmed", RecordedAt = DateTime.UtcNow.AddDays(-8).Ticks };
                MaintenancePersistence.Write(db, pair.Value.Removal.Key, old);
                MaintenancePersistence.Write(db, pair.Value.Survivor.Key, pair.Value.Survivor.Receipt with { Stage = "nonsense" });
                TorrentStateCommands.HasPendingDuplicatePair(db, left.Torrent).Should().BeTrue();
                TorrentStateCommands.HasPendingDuplicatePair(db, right.Torrent).Should().BeTrue();
                TorrentStateCommands.ClientHasPendingDuplicatePair(db, "client").Should().BeTrue();
                TorrentStateCommands.ClientHasPendingDuplicatePair(db, "peer").Should().BeTrue();
                TorrentStateCommands.TryDispatch(db, left.Torrent, TorrentStateCommands.RoutinePause).Should().BeNull();
                TorrentStateCommands.TryDispatchNativePolicy(db, right.Torrent, TorrentStateCommands.NativeTrackerAdd,
                    Newtonsoft.Json.JsonConvert.SerializeObject(new TorrentStateCommands.NativePolicyTarget([new string('A', 64)]))).Should().BeNull();
                (await ArrActivityCollector.PruneCommandReceiptsAsync(db, DateTimeOffset.UtcNow)).Should().Be(0);
                MaintenancePersistence.ReadRaw(db, pair.Value.Removal.Key).Should().NotBeNull();
                // A peer carrying an ordinary storage-pause stage is not a valid
                // paired record, even when its reciprocal identity is intact.
                MaintenancePersistence.Write(db, pair.Value.Removal.Key, pair.Value.Removal.Receipt);
                MaintenancePersistence.Write(db, pair.Value.Survivor.Key, pair.Value.Survivor.Receipt with { Stage = "preparing-pause" });
                TorrentStateCommands.RecordOutcome(db, pair.Value.Removal, "not-dispatched");
                TorrentStateCommands.PendingCommand(db, left.Torrent).Should().NotBeNull();
                TorrentStateCommands.PendingCommand(db, right.Torrent).Should().NotBeNull();
                // A well-formed but mismapped reservation sharing the action ID
                // must not be retired by the otherwise verified original pair.
                MaintenancePersistence.Write(db, pair.Value.Removal.Key, pair.Value.Removal.Receipt);
                MaintenancePersistence.Write(db, pair.Value.Survivor.Key, pair.Value.Survivor.Receipt);
                var projectionKey = "monitor:shared-storage-projection:" + actionId;
                var originalProjection = MaintenancePersistence.ReadRaw(db, projectionKey)!;
                var mismapped = Newtonsoft.Json.Linq.JObject.Parse(originalProjection);
                ((Newtonsoft.Json.Linq.JObject)mismapped["DuplicatePeerScope"]!)["Hash"] = new string('C', 40);
                MaintenancePersistence.Write(db, projectionKey, mismapped);
                TorrentStateCommands.RecordOutcome(db, pair.Value.Removal, "awaiting-observation");
                var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
                var evidence = new FreeSpaceInventory(); evidence.ObservedClients["client"] = observed; evidence.ObservedClients["peer"] = observed;
                evidence.ObservedEndpoints["client"] = left.Torrent.EndpointBinding; evidence.ObservedEndpoints["peer"] = right.Torrent.EndpointBinding;
                evidence.Torrents.Add(new("peer", peer, right.Torrent, observed));
                Task Reconcile() => TorrentStateCommands.ReconcileDuplicatePairsAsync(db, evidence, (_, supplied, _) => Task.FromResult(supplied == proof),
                    (_, _, _) => Task.FromResult(true), default, verifyProjection: id => SharedStorageGuard.ReadDuplicateProjectionRetirement(db, id, config, registry.Object));
                await Reconcile();
                TorrentStateCommands.PendingCommand(db, left.Torrent).Should().NotBeNull();
                TorrentStateCommands.PendingCommand(db, right.Torrent).Should().NotBeNull();
                MaintenancePersistence.ReadRaw(db, projectionKey).Should().NotBeNull();
                db.WorkerHistory.Should().BeEmpty();
                db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={originalProjection} WHERE Key={projectionKey}");
                var peerPending = TorrentStateCommands.PendingCommand(db, right.Torrent)!;
                MaintenancePersistence.Write(db, pair.Value.Survivor.Key, peerPending with { Stage = "preparing-pause" });
                await Reconcile();
                TorrentStateCommands.PendingCommand(db, left.Torrent).Should().NotBeNull();
                MaintenancePersistence.ReadRaw(db, projectionKey).Should().NotBeNull();
                db.WorkerHistory.Should().BeEmpty();
                MaintenancePersistence.Write(db, pair.Value.Survivor.Key, peerPending);
                // Lost flags in both receipts cannot bypass an active projection.
                var aPending = TorrentStateCommands.PendingCommand(db, left.Torrent)!;
                var bPending = TorrentStateCommands.PendingCommand(db, right.Torrent)!;
                MaintenancePersistence.Write(db, pair.Value.Removal.Key, aPending with { PairProjectionReserved = null });
                MaintenancePersistence.Write(db, pair.Value.Survivor.Key, bPending with { PairProjectionReserved = null });
                await Reconcile();
                TorrentStateCommands.PendingCommand(db, left.Torrent).Should().NotBeNull();
                TorrentStateCommands.PendingCommand(db, right.Torrent).Should().NotBeNull();
                MaintenancePersistence.ReadRaw(db, projectionKey).Should().NotBeNull();
                db.WorkerHistory.Should().BeEmpty();
                File.Exists(leftPath).Should().BeTrue(); File.Exists(rightPath).Should().BeTrue();
                return;
            }
            var remapped = Path.Combine(root.FullName, "remapped");
            if (remap)
            {
                Directory.CreateDirectory(remapped);
                File.WriteAllText(Path.Combine(remapped, "left.bin"), "fixture");
                config.TorrentClients["client"].Maintenance.PathMappings[0].LocalPath = remapped;
                SharedStorageGuard.LocalProjectionProtection(db, config, registry.Object).Should().Contain(Path.Combine(remapped, "left.bin"));
            }
            if (confirm)
            {
                TorrentStateCommands.RecordOutcome(db, pair.Value.Removal, "awaiting-observation");
                var inventory = new FreeSpaceInventory();
                var observed = DateTime.UtcNow.AddSeconds(1).Ticks;
                inventory.ObservedClients["client"] = observed;
                inventory.ObservedEndpoints["client"] = left.Torrent.EndpointBinding;
                inventory.ObservedClients["peer"] = observed;
                inventory.ObservedEndpoints["peer"] = right.Torrent.EndpointBinding;
                inventory.Torrents.Add(new("peer", peer, right.Torrent, observed));
                await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory, (_, supplied, _) => Task.FromResult(supplied == proof), (_, _, _) => Task.FromResult(true), default,
                    verifyProjection: id => SharedStorageGuard.ReadDuplicateProjectionRetirement(db, id, config, registry.Object));
            }
            else TorrentStateCommands.RecordOutcome(db, pair.Value.Removal, "not-dispatched");
            SharedStorageGuard.DuplicateProjectionStillReserved(db, actionId, plan!).Should().BeFalse();
            SharedStorageGuard.LocalProjectionProtection(db, config, registry.Object).Should().BeEmpty();
            var terminalHistory = await db.WorkerHistory.AsNoTracking().Where(row => row.RunId == actionId).SingleAsync();
            terminalHistory.Outcome.Should().Be(confirm ? "confirmed" : "not-dispatched");
            terminalHistory.Details.Should().Contain("\"deleteFiles\":false");
            var preserved = MaintenancePersistence.Key(left.Torrent.ClientInstanceId, left.Torrent.Hash,
                "endpoint:" + left.Torrent.EndpointBinding + ":" + left.Torrent.AddedOn + "|" + SafeDeletionService.PreservedDuplicateFiles);
            if (confirm)
            {
                var paths = MaintenancePersistence.Read<List<string>>(db, preserved);
                paths.Should().Contain(leftPath).And.NotContain(rightPath);
                if (remap) paths.Should().Contain(Path.Combine(remapped, "left.bin"));
                else paths.Should().ContainSingle();
            }
            else MaintenancePersistence.ReadRaw(db, preserved).Should().BeNull();
            File.Exists(leftPath).Should().BeTrue(); File.Exists(rightPath).Should().BeTrue();
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportSourceReservationNeedsExactSettledSubmissionEvenWhenPlanIsPartialAndRekeyed(bool published)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-import-reservation-");
        try
        {
            var path = Path.Combine(root.FullName, "a.bin"); File.WriteAllText(path, "fixture");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = root.FullName });
            var target = Item("client", "target", "/downloads/a.bin", true).Torrent;
            target.SavePath = "/downloads"; target.ContentPath = "/downloads/a.bin"; target.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "a.bin", Size = 7, Priority = 1, Progress = 1 }]));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var ticket = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "import-source", ReceiptKey: ImportPlanReceipt.Key(target), ExpectedFiles: 1);
            (await SharedStorageGuard.VerifyIndependentStorageAsync(db, config, registry.Object, target, default, ticket)).Should().BeTrue();
            if (published) await SharedStorageGuard.FinishProjectionAsync(db, ticket, "accepted", default);
            var receipt = new ImportPlanReceipt
            {
                Hash = target.Hash,
                Client = "renamed",
                ClientEndpointBinding = target.EndpointBinding,
                Instance = "arr",
                Server = Endpoint,
                Type = "sonarr",
                AddedOn = target.AddedOn,
                ContentPath = target.ContentPath,
                SavePath = target.SavePath,
                State = "partial",
                CheckedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Files = [new() { State = "failed", SubmissionId = ticket.ActionId, DispatchMode = "move", CommandId = 42,
                        SubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Path = "/downloads/a.bin", OwnedPath = "/downloads/a.bin" },
                    new() { State = "confirmed", Source = "/downloads/other.bin", SubmittedAt = 1, MediaIds = [1] }]
            };
            var relocatedKey = MaintenancePersistence.Key("renamed", target.Hash, "import-plan");
            MaintenancePersistence.Write(db, relocatedKey, receipt);
            await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry.Object, Mock.Of<IOperationalIssueReporter>(), default);
            SharedStorageGuard.LocalProjectionProtection(db, config, registry.Object).Should().Contain(path);
            receipt.Files[0].StorageDispatchSettled = true;
            MaintenancePersistence.Write(db, relocatedKey, receipt);
            await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry.Object, Mock.Of<IOperationalIssueReporter>(), default);
            SharedStorageGuard.LocalProjectionProtection(db, config, registry.Object).Should().Contain(path, "the former boolean alone was not exact settlement evidence");
            // A late outcome publication must not make an otherwise exact settled submission stale.
            var projectionKey = "monitor:shared-storage-projection:" + ticket.ActionId;
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.RecordedAt',{DateTime.UtcNow.AddMinutes(1).Ticks}) WHERE Key={projectionKey}");
            receipt.Files[0].StorageSettlementVersion = 2;
            MaintenancePersistence.Write(db, relocatedKey, receipt);
            await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry.Object, Mock.Of<IOperationalIssueReporter>(), default);
            SharedStorageGuard.LocalProjectionProtection(db, config, registry.Object).Should().BeEmpty();
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void DirectoryReservationsDistinguishIndependentPathsAndDescendantsInBothDirections()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-directory-reservation-");
        try
        {
            var a = Directory.CreateDirectory(Path.Combine(root.FullName, "a")).FullName;
            var b = Directory.CreateDirectory(Path.Combine(root.FullName, "b")).FullName;
            var file = Path.Combine(b, "file"); File.WriteAllText(file, "fixture");
            MappedPayloadReferences.ReservationsOverlap([a], [file], default).Should().BeFalse();
            MappedPayloadReferences.ReservationsOverlap([file], [a], default).Should().BeFalse();
            MappedPayloadReferences.ReservationsOverlap([a], [b], default).Should().BeFalse();
            MappedPayloadReferences.ReservationsOverlap([b], [file], default).Should().BeTrue();
            MappedPayloadReferences.ReservationsOverlap([file], [b], default).Should().BeTrue();
            MappedPayloadReferences.ReservationsOverlap([b], [Path.Combine(b, "missing", "child")], default).Should().BeTrue();
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DirectoryReservationProtectsExternalHardlinkToItsPayload(bool retired, bool moveRoot)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-directory-hardlink-");
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(root.FullName, "legacy-recycle")).FullName;
            var original = Path.Combine(directory, "stored.bin"); File.WriteAllText(original, "fixture");
            var alias = Path.Combine(root.FullName, "outside.bin");
            if (OperatingSystem.IsWindows()) CreateHardLink(alias, original, IntPtr.Zero).Should().BeTrue();
            else
            {
                using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln") { ArgumentList = { original, alias } })!;
                link.WaitForExit(); link.ExitCode.Should().Be(0);
            }
            MappedPayloadReferences.ReservationsOverlap([directory], [alias], default).Should().BeTrue();
            MappedPayloadReferences.ReservationsOverlap([alias], [directory], default).Should().BeTrue();
            var independent = Path.Combine(root.FullName, "independent.bin"); File.WriteAllText(independent, "separate");
            MappedPayloadReferences.ReservationsOverlap([directory], [independent], default).Should().BeFalse();
            // Legacy committed directory receipts participate in the actual native write gate.
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = root.FullName });
            var target = Item("client", "one", "/downloads/outside.bin", false).Torrent;
            target.SavePath = "/downloads"; target.ContentPath = "/downloads/outside.bin"; target.ReportedDownloadPath = "";
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "outside.bin", Size = 7, Priority = 1, Progress = .73 }]));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeTrue();
            if (retired)
            {
                Directory.Delete(directory, recursive: true);
                await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
                var ledger = new RecycleLedger(services.GetRequiredService<IServiceScopeFactory>(), config, registry.Object);
                var entry = ledger.Prepare("client", independent, directory, root.FullName);
                ledger.Write(entry with { State = "purged" });
                if (RootHardlinkInspector.ReadDirectoryChangeVersion(root.FullName) != null)
                    ledger.ReadProtectiveEntries().Should().BeEmpty();
                config.TorrentClients["client"].Maintenance.RecycleBin.Path = moveRoot ? Path.Combine(root.FullName, "other-recycle") : directory;
                var modified = Directory.GetLastWriteTimeUtc(root.FullName);
                Directory.CreateDirectory(directory);
                if (OperatingSystem.IsWindows()) CreateHardLink(original, alias, IntPtr.Zero).Should().BeTrue();
                else
                {
                    using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln") { ArgumentList = { alias, original } })!;
                    link.WaitForExit(); link.ExitCode.Should().Be(0);
                }
                Directory.SetLastWriteTimeUtc(root.FullName, modified);
                ledger.ReadProtectiveEntries().Should().ContainSingle().Which.Key.Should().Be(entry.Key);
            }
            else
            {
                var legacy = new RecycleEntry(RecycleLedger.Key("client", directory), "client", directory, directory, DateTimeOffset.UtcNow, "committed") { StorageRoot = root.FullName };
                MaintenancePersistence.Write(db, legacy.Key, legacy);
            }
            var reserved = RecycleLedger.ReadReservationPaths(db, default).ToArray();
            reserved.Should().Contain(directory);
            var ownership = new OrphanReferenceIndex(new TorrentInventory(), default, reserved, payloadReservations: reserved);
            ownership.CanRemove(alias, directory: false).Should().BeFalse();
            ownership.CanRemove(independent, directory: false).Should().BeTrue();
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
            // The recycle purge/preview excludes its own active receipt, not another
            // receipt's physically aliased descendant.
            var active = new RecycleEntry(RecycleLedger.Key("client", alias), "client", alias, alias, DateTimeOffset.UtcNow, "committed")
            { StorageRoot = root.FullName };
            var activeProof = new RecycleReservationReferences([active], reserved, default).ForActive(active);
            activeProof.Should().NotBeNull();
            activeProof!.CanRemove(alias, directory: false).Should().BeFalse();
        }
        finally { root.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task ProtectiveInspectionOmitsSettledHistoryButRetainsExactIssueTargetsAndAbsenceFence()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Grouped retirement provenance requires Linux native directory identity.");
        var root = TestPaths.CreateTempSubdirectory("torrentarr-grouped-inspection-");
        try
        {
            Skip.If(RootHardlinkInspector.ReadDirectoryChangeVersion(root.FullName) == null, "Directory change version unavailable.");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
            var ledger = new RecycleLedger(services.GetRequiredService<IServiceScopeFactory>());
            var source = Path.Combine(root.FullName, "source"); File.WriteAllText(source, "keep");
            var receipts = new List<RecycleEntry>();
            for (var index = 0; index < 64; index++)
            {
                var entry = ledger.Prepare("client", source, Path.Combine(root.FullName, $"retired-{index}"), root.FullName);
                ledger.Write(entry with { State = "purged" });
                receipts.Add(entry);
            }
            ledger.ReadForInspection("client", default).Should().BeEmpty();
            ledger.RecordedDestinationKeys(default).Should().HaveCount(receipts.Count);
            var target = receipts[0];
            db.OperationalIssues.Add(new()
            {
                Code = RecyclePreviewEvidence.Code,
                ClientInstance = "client",
                SubjectId = target.Key,
                SubjectType = RecyclePreviewEvidence.Subject
            });
            await db.SaveChangesAsync();
            ledger.ReadForInspection("client", default).Should().ContainSingle().Which.Key.Should().Be(target.Key);
            var fences = new List<Func<CancellationToken, bool>>();
            ledger.ReadProtectiveEntries(ct: default, captureAbsence: fences.Add).Should().BeEmpty();
            fences.Should().NotBeEmpty(); fences.All(fence => fence(default)).Should().BeTrue();
            using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
            { ArgumentList = { source, target.Destination } })!;
            await link.WaitForExitAsync(); link.ExitCode.Should().Be(0);
            fences.All(fence => fence(default)).Should().BeFalse("a previously omitted destination reappeared without a database change");
            ledger.ReadProtectiveEntries().Should().ContainSingle().Which.Key.Should().Be(target.Key);
            File.ReadAllText(source).Should().Be("keep");
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepairedAgedProjectionClearsCanonicalAndLegacyUnreadableWarningsBeforeRetirement(bool malformedJson)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-repaired-projection-");
        try
        {
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
            var config = new TorrentarrConfig(); var registry = Mock.Of<ITorrentClientRegistry>();
            using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
            var path = Path.Combine(root.FullName, "test.bin"); File.WriteAllText(path, "fixture");
            SharedStorageGuard.ExecuteLocalRemoval(db, config, registry, "client", path, SharedStorageGuard.StorageGeneration(db),
                () => File.Delete(path), default).Should().BeTrue();
            var row = await db.MaintenanceState.AsNoTracking().SingleAsync(value => value.Key.StartsWith("monitor:shared-storage-projection-retired:"));
            var action = row.Key[(row.Key.LastIndexOf(':') + 1)..];
            var correct = JObject.Parse(row.Data); correct["RecordedAt"] = DateTime.UtcNow.AddDays(-2).Ticks;
            var broken = (JObject)correct.DeepClone(); broken.Remove("Resolution");
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={(malformedJson ? "not-json" : broken.ToString(Newtonsoft.Json.Formatting.None))} WHERE Key={row.Key}");
            await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry, reporter, default);
            var canonical = "storage-projection-evidence:" + action;
            (await db.OperationalIssues.AsNoTracking().AnyAsync(value => value.Code == SharedStorageGuard.UnreadableProjectionCode && value.SubjectId == canonical && value.ResolvedAt == null)).Should().BeTrue();
            var legacy = "storage-projection-evidence:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(row.Key)));
            await reporter.ReportAsync(new OperationalIssueReport(SharedStorageGuard.UnreadableProjectionCode, "automation", "Unreadable", "Evidence retained", "Restore evidence", SubjectType: "service", SubjectId: legacy, Severity: "error", Target: "maintenance"), default);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={correct.ToString(Newtonsoft.Json.Formatting.None)} WHERE Key={row.Key}");
            await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry, reporter, default);
            (await db.OperationalIssues.AsNoTracking().CountAsync(value => value.Code == SharedStorageGuard.UnreadableProjectionCode && value.ResolvedAt != null)).Should().Be(2);
            (await db.MaintenanceState.AsNoTracking().AnyAsync(value => value.Key == row.Key)).Should().BeFalse();
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task RecycleAdmissionRejectsForeignSourceReservationAndRetiresOnlyVerifiedDestination()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-recycle-reservation-");
        try
        {
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
            var config = new TorrentarrConfig();
            var ledger = new RecycleLedger(services.GetRequiredService<IServiceScopeFactory>(), config, Mock.Of<ITorrentClientRegistry>());
            var source = Path.Combine(root.FullName, "source.bin"); File.WriteAllText(source, "fixture");
            var destination = Path.Combine(root.FullName, "recycled.bin");
            var first = ledger.Prepare("one", source, destination, root.FullName);
            var other = Path.Combine(root.FullName, "other.bin");
            FluentActions.Invoking(() => ledger.Prepare("two", source, other, root.FullName)).Should().Throw<IOException>();
            ledger.Read().Should().ContainSingle();
            ledger.Write(first with { State = "restored" });
            var reusable = RootHardlinkInspector.ReadDirectoryChangeVersion(root.FullName) != null;
            (ledger.Read().Single().DestinationRetiredAt != null).Should().Be(reusable);
            ledger.ReadProtectiveEntries().Should().HaveCount(reusable ? 0 : 1);
            // A malformed replacement cannot publish a new exact retirement witness.
            FluentActions.Invoking(() => ledger.Write(first with { ClientInstanceId = "wrong", State = "restored" })).Should().Throw<InvalidDataException>();
            ledger.Read().Single().ClientInstanceId.Should().Be("one");
            ledger.ReadProtectiveEntries().Should().HaveCount(reusable ? 0 : 1);
            // Recreating a retired name must restore its reservation, even when the previous mtime is restored.
            var oldModified = Directory.GetLastWriteTimeUtc(root.FullName);
            File.WriteAllText(destination, "recreated");
            Directory.SetLastWriteTimeUtc(root.FullName, oldModified);
            ledger.ReadProtectiveEntries().Should().ContainSingle().Which.Key.Should().Be(first.Key);
            ledger.Read().Single().DestinationRetiredAt.Should().BeNull();
            RecycleLedger.ReadReservationPaths(db, default).Should().Contain(destination);
            File.Delete(destination);
            // Old receipts without original parent and mount identity cannot be retired from absence alone.
            var legacy = new RecycleEntry(RecycleLedger.Key("old", other), "old", source, other, DateTimeOffset.UtcNow, "purged") { StorageRoot = root.FullName };
            MaintenancePersistence.Write(db, legacy.Key, legacy);
            await RecycleLedger.RecoverRetiredDestinationsAsync(db, default);
            ledger.ReadProtectiveEntries().Should().Contain(entry => entry.Key == legacy.Key);
            ledger.Read().Should().HaveCount(2);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task RecycleBatchRejectsStaleGenerationAndRetainsUnverifiedPrivateCopy()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-recycle-reservation-");
        try
        {
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
            var config = new TorrentarrConfig(); var registry = Mock.Of<ITorrentClientRegistry>();
            var ledger = new RecycleLedger(services.GetRequiredService<IServiceScopeFactory>(), config, registry);
            var stale = SharedStorageGuard.StorageGeneration(db);
            SharedStorageGuard.AdvanceProjectionGeneration(db); // An intervening independently completed operation.
            var source = Path.Combine(root.FullName, "source.bin"); File.WriteAllText(source, "fixture");
            var destination = Path.Combine(root.FullName, "recycled.bin");
            var entry = new RecycleEntry(RecycleLedger.Key("client", destination), "client", source, destination, DateTimeOffset.UtcNow, "preparing") { StorageRoot = root.FullName };
            FluentActions.Invoking(() => ledger.PrepareBatch([entry], stale)).Should().Throw<IOException>();
            ledger.Read().Should().BeEmpty(); File.Exists(source).Should().BeTrue();
            ledger.PrepareBatch([entry], SharedStorageGuard.StorageGeneration(db));
            var unstarted = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
            ledger.ReservePrivateCopy(entry.Key, unstarted, default).Should().BeTrue();
            var opened = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
            ledger.ReservePrivateCopy(entry.Key, opened, default).Should().BeTrue();
            File.WriteAllText(opened, "fixture copy");
            var parent = RecycleFileIdentity.ReadBackupIdentity(root.FullName, directory: true)!;
            ledger.BindPrivateCopyParent(entry.Key, opened, parent).Should().BeTrue();
            File.Delete(opened); // Simulate a known retired copy whose durable retirement was interrupted.
            ledger.Write(entry with { State = "committed" });
            await RecycleLedger.RecoverRetiredPrivateCopiesAsync(db, default);
            ledger.Read().Single().PrivateCopies.Should().Equal(new[] { unstarted }, "absence before an opened identity was recorded cannot prove a private copy retired");
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task ProjectionRetryCursorRotatesPastAnUnresolvedClaimOnTheSameEndpoint()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
        var first = Item("client", "first", "/old1/a.bin", false).Torrent;
        var second = Item("client", "second", "/old2/b.bin", false).Torrent;
        first.SavePath = "/old1"; first.ContentPath = "/old1/a.bin"; first.ReportedDownloadPath = "";
        second.SavePath = "/old2"; second.ContentPath = "/old2/b.bin"; second.ReportedDownloadPath = "";
        var reads = new List<string>();
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [first, second], hash =>
        {
            reads.Add(hash); return [new TorrentFile { Index = 0, Name = hash == "first" ? "a.bin" : "b.bin", Size = 100, Progress = .73, Priority = 1 }];
        }));
        first.EndpointBinding = second.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
        var a = new SharedStorageGuard.ProjectionTicket("00000000000000000000000000000001", "placement", "new");
        var b = new SharedStorageGuard.ProjectionTicket("00000000000000000000000000000002", "placement", "new");
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, first, default, projectedSave: "/future1", projection: a)).Should().BeTrue();
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, second, default, projectedSave: "/future2", projection: b)).Should().BeTrue();
        await SharedStorageGuard.FinishProjectionAsync(db, a, "uncertain", default);
        await SharedStorageGuard.FinishProjectionAsync(db, b, "accepted", default);
        second.SavePath = "/future2"; second.ContentPath = "/future2/b.bin"; second.Category = "new";
        // A prior pass was interrupted while observing the first claim. The durable cursor must
        // cause the next pass to inspect the independently settled second claim first.
        MaintenancePersistence.Write(db, "monitor:shared-storage-projection-retry:" + client.EndpointBinding + ":cursor",
            new { Position = "monitor:shared-storage-projection:" + a.ActionId });
        reads.Clear();
        await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry.Object, Mock.Of<IOperationalIssueReporter>(), default);
        reads.Should().NotBeEmpty(); reads[0].Should().Be("second");
        ((string?)Newtonsoft.Json.Linq.JObject.Parse(SharedStorageGuard.ReadProjectionReceipt(db, b.ActionId)!)["Stage"]).Should().Be("resolved");
        ((string?)Newtonsoft.Json.Linq.JObject.Parse(SharedStorageGuard.ReadProjectionReceipt(db, a.ActionId)!)["Stage"]).Should().Be("uncertain");
    }

    [Fact]
    public async Task MaterializedLegacyAliasReservationWaitsForObservedNativeRename()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
        var target = Item("client", "target", "/downloads/Movie", false).Torrent;
        target.SavePath = "/downloads"; target.ContentPath = "/downloads/Movie"; target.ReportedDownloadPath = "";
        var file = new TorrentFile { Index = 0, Name = "Movie/a.bin", Size = 100, Progress = .73, Priority = 1 };
        var other = new TorrentFile { Index = 1, Name = "Movie/b.bin", Size = 100, Progress = .73, Priority = 1 };
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target], _ => [file, other],
            layout: new(NativeUnwantedFolderMode.LegacyExposed, false)));
        target.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
        var ticket = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "priority");
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default,
            proposedPriorities: new Dictionary<int, int> { [0] = 0 }, projection: ticket)).Should().BeTrue();
        await SharedStorageGuard.FinishProjectionAsync(db, ticket, "accepted", default);
        file.Priority = 0;
        await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry.Object, Mock.Of<IOperationalIssueReporter>(), default);
        ((string?)Newtonsoft.Json.Linq.JObject.Parse(SharedStorageGuard.ReadProjectionReceipt(db, ticket.ActionId)!)["Stage"]).Should().Be("accepted");
        file.Name = "Movie/.unwanted/a.bin";
        MaintenancePersistence.Write(db, "monitor:shared-storage-projection-retry:" + target.EndpointBinding, 0L);
        await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry.Object, Mock.Of<IOperationalIssueReporter>(), default);
        ((string?)Newtonsoft.Json.Linq.JObject.Parse(SharedStorageGuard.ReadProjectionReceipt(db, ticket.ActionId)!)["Stage"]).Should().Be("resolved");
    }

    [Fact]
    public async Task MaterializedPriorityProjectionWaitsUntilTheExpectedPhysicalDispositionIsObserved()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-priority-projection-");
        try
        {
            var local = Path.Combine(directory.FullName, "a.bin"); File.WriteAllText(local, "fixture");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "127.0.0.1", Port = 10001 };
            config.TorrentClients["client"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = directory.FullName });
            var target = Item("client", "target", "/downloads/a.bin", true).Torrent;
            target.SavePath = "/downloads"; target.ContentPath = "/downloads/a.bin"; target.ReportedDownloadPath = "";
            var priority = 1;
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target],
                _ => [new TorrentFile { Index = 0, Name = "a.bin", Size = 7, Priority = priority, Progress = 1 }],
                layout: new(NativeUnwantedFolderMode.Direct, false)));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var ticket = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "priority");
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default,
                proposedPriorities: new Dictionary<int, int> { [0] = 0 }, projection: ticket)).Should().BeTrue();
            await SharedStorageGuard.FinishProjectionAsync(db, ticket, "accepted", default);
            priority = 0; File.Delete(local);
            var key = "monitor:shared-storage-projection:" + ticket.ActionId;
            var reporter = Mock.Of<IOperationalIssueReporter>();
            await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry.Object, reporter, default);
            ((string?)Newtonsoft.Json.Linq.JObject.Parse(MaintenancePersistence.ReadRaw(db, key)!)["Stage"]).Should().Be("accepted");
            File.WriteAllText(local, "fixture");
            MaintenancePersistence.Write(db, "monitor:shared-storage-projection-retry:" + target.EndpointBinding, 0L);
            await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry.Object, reporter, default);
            ((string?)Newtonsoft.Json.Linq.JObject.Parse(SharedStorageGuard.ReadProjectionReceipt(db, ticket.ActionId)!)["Stage"]).Should().Be("resolved");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task MalformedProjectionOutcomeReceiptDoesNotStopTheRecoveryQueue()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-projection-malformed-");
        try
        {
            var database = Path.Combine(directory.FullName, "state.db");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={database};Pooling=False").Options);
            await db.Database.EnsureCreatedAsync();
            var receipts = Directory.CreateDirectory(database + ".storage-projections").FullName;
            File.WriteAllText(Path.Combine(receipts, "malformed.pending"), "{\"Ticket\":null,\"Stage\":\"accepted\"}");
            await SharedStorageGuard.RecoverProjectionClaimsAsync(db, new TorrentarrConfig(), Mock.Of<ITorrentClientRegistry>(), Mock.Of<IOperationalIssueReporter>(), default);
            Directory.GetFiles(receipts, "*.pending").Should().BeEmpty();
            Directory.GetFiles(receipts, "*.invalid-*").Should().ContainSingle();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task NativeOnlyAdmissionIncludesReverseNamesOfAnUnwantedMultifileContentRoot()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
        var target = Item("client", "target", "/downloads/a.bin", false).Torrent;
        target.SavePath = "/downloads"; target.ContentPath = "/downloads/a.bin"; target.ReportedDownloadPath = "";
        var peer = Item("client", "peer", "/downloads/.unwanted", true).Torrent;
        peer.SavePath = "/downloads"; peer.ContentPath = "/downloads/.unwanted"; peer.ReportedDownloadPath = "";
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target, peer], hash => hash == "target"
            ? [new TorrentFile { Index = 0, Name = "a.bin", Size = 100, Progress = .73, Priority = 1 }]
            : [new TorrentFile { Index = 0, Name = ".unwanted/a.bin", Size = 100, Progress = 1, Priority = 1 },
                new TorrentFile { Index = 1, Name = ".unwanted/b.bin", Size = 100, Progress = 1, Priority = 1 }]));
        target.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
        SharedStorageGuard.HasConfirmedWritableConflict(db, target).Should().BeTrue();
    }

    [Fact]
    public async Task NativeOnlyAdmissionIncludesAnotherTorrentsPartFileReservation()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
        var peerHash = new string('a', 40);
        var partName = "." + peerHash + ".parts";
        var target = Item("client", "target", "/downloads/" + partName, false).Torrent;
        target.SavePath = "/downloads"; target.ContentPath = "/downloads/" + partName; target.ReportedDownloadPath = "";
        var peer = Item("client", peerHash, "/downloads/peer.bin", false).Torrent;
        peer.SavePath = "/downloads"; peer.ContentPath = "/downloads/peer.bin"; peer.ReportedDownloadPath = "";
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target, peer], hash => [new TorrentFile { Index = 0,
            Name = hash == "target" ? partName : "peer.bin", Size = 100, Progress = .73, Priority = 1 }]));
        target.EndpointBinding = peer.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().BeFalse();
        SharedStorageGuard.HasConfirmedWritableConflict(db, target).Should().BeTrue();
    }

    [Fact]
    public async Task GenerationChangedWhileReadingNativeFilesCannotAdmitAStaleProjection()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-projection-generation-");
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={Path.Combine(directory.FullName, "state.db")};Pooling=False").Options;
            await using var db = new TorrentarrDbContext(options); await db.Database.EnsureCreatedAsync();
            await using var otherDb = new TorrentarrDbContext(options);
            var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
            var target = Item("client", "target", "/old/a.bin", false).Torrent;
            target.SavePath = "/old"; target.ContentPath = "/old/a.bin"; target.ReportedDownloadPath = "";
            var changed = false;
            using var client = new RegisteredTorrentClient(new StorageEndpointFixture(() => [target], _ =>
            {
                if (!changed)
                {
                    changed = true;
                    // A concurrently admitted and resolved projection leaves a new durable generation,
                    // even if no live projection row remains when this older proof reaches admission.
                    MaintenancePersistence.Write(otherDb, "monitor:shared-storage-projection-generation:v1", Guid.NewGuid().ToString("N"));
                }
                return [new TorrentFile { Index = 0, Name = "a.bin", Size = 100, Progress = .73, Priority = 1 }];
            }));
            target.EndpointBinding = client.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var ticket = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "placement", "new");
            (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default, projectedSave: "/new", projection: ticket)).Should().BeFalse();
            (await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key == "monitor:shared-storage-projection:" + ticket.ActionId)).Should().BeFalse();
            var ledger = await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.Contains("|shared-storage-prospective:"));
            Newtonsoft.Json.Linq.JObject.Parse(ledger.Data)["Allowed"]!.Type.Should().Be(Newtonsoft.Json.Linq.JTokenType.Null,
                "a changed proof generation is not an established collision");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateUnverifiedTemporaryRootCannotAuthorizeNativeWrite(bool lateLegacyOwner)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture.test" };
        var target = Item("client", "one", "/data/pack", false).Torrent;
        target.SavePath = "/data"; target.ContentPath = "/data/pack"; target.ReportedDownloadPath = "";
        var peer = Item("client", "two", "/data/pack/c", true).Torrent;
        peer.SavePath = "/data"; peer.ContentPath = "/data/pack/c"; peer.ReportedDownloadPath = "";
        var legacy = Item("client", "three", "/other/d", false).Torrent;
        legacy.SavePath = "/other"; legacy.ContentPath = "/other/d"; legacy.ReportedDownloadPath = null;
        var reads = 0;
        using var client = new RegisteredTorrentClient(new StorageEndpointFixture(
            () => ++reads > 1 && lateLegacyOwner ? [target, peer, legacy] : [target, peer], hash => hash == "one"
                ? [new TorrentFile { Index = 0, Name = "pack/a", Size = 100, Progress = .73, Priority = 1 },
                    new TorrentFile { Index = 1, Name = "pack/b", Size = 100, Progress = .73, Priority = 1 }]
                : [new TorrentFile { Index = 0, Name = "pack/c", Size = 100, Progress = 1, Priority = 1 }]));
        target.EndpointBinding = peer.EndpointBinding = legacy.EndpointBinding = client.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
        (await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry.Object, client, target, default)).Should().Be(!lateLegacyOwner);
        reads.Should().BeGreaterThanOrEqualTo(2);
        SharedStorageGuard.BlocksResume(db, target).Should().Be(lateLegacyOwner);
        SharedStorageGuard.HasConfirmedWritableConflict(db, target).Should().BeFalse();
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
        partial.NativePathReservations.Add("/final/file");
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

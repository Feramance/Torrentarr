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
        Func<string, List<TorrentFile>> files, int port = 10001)
        : QBittorrentClient("127.0.0.1", port, "fixture", "fixture", instanceId: "client"), ITorrentClient
    {
        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null,
            CancellationToken cancellationToken = default) => Task.FromResult(inventory());
        public override Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
            => Task.FromResult(files(hash));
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
        var directory = Directory.CreateTempSubdirectory("torrentarr-shared-identity-");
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
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        var inventory = new TorrentInventory { Torrents = [Item("client", "one", "/data/file", true), Item("client", "two", "/data/file", false)] };
        var collisions = await SharedStorageGuard.ObserveAsync(db, inventory, config, new PathMappingService(), reporter, now, default);
        (await SharedStorageGuard.ConsolidateNativeLayoutAsync(db, config, affected, collisions, now, default)).Should().BeFalse("the root diagnostic is not visible yet");
        var visibleAt = now.AddMinutes(-1);
        await db.OperationalIssues.Where(row => row.Code == SharedStorageGuard.IssueCode).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FirstObserved, visibleAt));
        (await SharedStorageGuard.ConsolidateNativeLayoutAsync(db, config, unrelated, collisions, now, default)).Should().BeFalse();
        (await SharedStorageGuard.ConsolidateNativeLayoutAsync(db, config, affected, collisions, now, default)).Should().BeTrue();
        var closed = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == affected.Id);
        closed.Resolution.Should().Contain("conflicting writes remain held");
        (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == unrelated.Id)).ResolvedAt.Should().BeNull();
        (await db.OperationalIssues.AsNoTracking().CountAsync(row => row.Code == SharedStorageGuard.IssueCode && row.ResolvedAt == null)).Should().Be(2);
        (await db.OperationalRepairAttempts.AsNoTracking().ToListAsync()).Should().BeEmpty("presentation consolidation is not successful recovery");
    }
}

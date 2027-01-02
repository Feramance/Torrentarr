using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class NativeAliasRecoveryTests
{
    [Fact]
    public void FileVectorMatchesByUniqueIndexAndExactMutationFields()
    {
        var previous = Enumerable.Range(0, 10000).Select(index => new TorrentFileRecord
        { Index = index, Name = $"file{index}", Size = index + 1, Priority = 1, Progress = 0.5 }).ToArray();
        TorrentFileRecord[] Fresh() => previous.Reverse().Select(file => new TorrentFileRecord
        { Index = file.Index, Name = file.Name, Size = file.Size, Priority = file.Priority, Progress = 0.9 }).ToArray();
        NativeAliasRecovery.SameFileVector(previous, Fresh()).Should().BeTrue();
        NativeAliasRecovery.SameFileVector(previous, Fresh()[1..]).Should().BeFalse();
        var duplicate = Fresh(); duplicate[0] = duplicate[1];
        NativeAliasRecovery.SameFileVector(previous, duplicate).Should().BeFalse();
        var duplicateOld = previous.ToArray(); duplicateOld[0] = duplicateOld[1];
        NativeAliasRecovery.SameFileVector(duplicateOld, Fresh()).Should().BeFalse();
        foreach (Action<TorrentFileRecord> change in new Action<TorrentFileRecord>[]
        { file => file.Name += "x", file => file.Size++, file => file.Priority = 0, file => file.Progress = 1 })
        {
            var changed = Fresh(); change(changed[0]);
            NativeAliasRecovery.SameFileVector(previous, changed).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("C:/downloads", "C:/downloads/Album", true)]
    [InlineData("//server/share/downloads", "//server/share/downloads/Album", true)]
    [InlineData("/downloads", "/downloads/Album", false)]
    public void StorageRootUsesTheNativePathCaseRules(string root, string content, bool expected)
    {
        var torrent = new TorrentInfo
        { SavePath = root, ContentPath = content, ReportedDownloadPath = root, State = "stoppedUP", Progress = 1, AmountLeft = 0 };
        TorrentFileRecord[] files = [new() { Index = 0, Name = "Album/A.flac" }, new() { Index = 1, Name = "album/B.flac" }];
        TorrentInventoryService.TryResolveStorageRoot(torrent, files, out _).Should().Be(expected);
    }

    [Fact]
    public async Task AtomicAliasRenameNeverReplacesAnotherFileOrMovesAHardlinkedPayload()
    {
        if (!OperatingSystem.IsLinux()) return; // No automatic move is offered without the verified native primitive.
        var directory = Directory.CreateTempSubdirectory("torrentarr-alias-atomic-");
        try
        {
            var source = Path.Combine(directory.FullName, "file.!qB");
            var destination = Path.Combine(directory.FullName, "file");
            await File.WriteAllTextAsync(source, "original");
            await File.WriteAllTextAsync(destination, "other");
            var version = RecycleFileIdentity.ReadVersionedIndependentFile(source);
            version.Should().NotBeNull();
            RootHardlinkInspector.RenameExclusiveAlias(source, destination, version!).Should().BeFalse();
            (await File.ReadAllTextAsync(source)).Should().Be("original");
            (await File.ReadAllTextAsync(destination)).Should().Be("other");
            File.Delete(destination); // disposable fixture only
            var shared = Path.Combine(directory.FullName, "linked");
            using (var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
            { ArgumentList = { source, shared }, UseShellExecute = false })!)
            {
                await link.WaitForExitAsync(); link.ExitCode.Should().Be(0);
            }
            version = RecycleFileIdentity.ReadVersionedIndependentFile(source);
            RootHardlinkInspector.RenameExclusiveAlias(source, destination, version!).Should().BeFalse();
            File.Exists(source).Should().BeTrue(); File.Exists(shared).Should().BeTrue(); File.Exists(destination).Should().BeFalse();
            File.Delete(shared); // disposable fixture only
            RootHardlinkInspector.RenameExclusiveAlias(source, destination, RecycleFileIdentity.ReadVersionedIndependentFile(source)!).Should().BeTrue();
            File.Exists(source).Should().BeFalse();
            (await File.ReadAllTextAsync(destination)).Should().Be("original");
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class AliasEndpoint(TorrentInfo torrent, List<TorrentFile> files)
        : QBittorrentClient("127.0.0.1", 10006, "fixture", "fixture", instanceId: "client"), ITorrentClient
    {
        public int Rechecks { get; private set; }
        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new List<TorrentInfo> { torrent });
        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default) => Task.FromResult<TorrentInfo?>(torrent);
        public override Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default) => Task.FromResult(files);
        Task<NativeFileStorageLayout?> ITorrentClient.GetNativeFileStorageLayoutAsync(CancellationToken ct)
            => Task.FromResult<NativeFileStorageLayout?>(new(NativeUnwantedFolderMode.Direct, false, "/downloads"));
        Task<bool> ITorrentClient.RecheckTorrentsAsync(List<string> hashes, CancellationToken ct)
        { Rechecks++; torrent.State = "checkingDL"; return Task.FromResult(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExclusiveAliasRepairPreservesDurableScopeAndRequiresOrderedNativeCheck(bool crashAfterRename, bool unsentRetirement)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("torrentarr-alias-recovery-");
        try
        {
            var source = Path.Combine(directory.FullName, "file.bin.!qB");
            var destination = Path.Combine(directory.FullName, "file.bin");
            await File.WriteAllTextAsync(source, "data");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.Settings.IgnoreTorrentsYoungerThan = 0;
            config.TorrentClients["client"] = new()
            {
                Host = "fixture.test",
                AutoResume = true,
                Maintenance = new()
                {
                    Enabled = true,
                    Scope = "all",
                    Repair = new() { Enabled = true, RecheckIncomplete = true },
                    PathMappings = [new() { ClientPath = "/downloads", LocalPath = directory.FullName }]
                }
            };
            var torrent = new TorrentInfo
            {
                ClientInstanceId = "client",
                Hash = "alias",
                AddedOn = 1,
                Category = "media",
                Tags = "",
                State = "stoppedDL",
                Ratio = 0,
                SeedingTime = 0,
                Progress = .75,
                AmountLeft = 1,
                SavePath = "/downloads",
                ContentPath = "/downloads/file.bin",
                ReportedDownloadPath = ""
            };
            var endpoint = new AliasEndpoint(torrent, [new TorrentFile { Index = 0, Name = "file.bin", Size = 4, Progress = .75, Priority = 1 }]);
            using var client = new RegisteredTorrentClient(endpoint); torrent.EndpointBinding = client.EndpointBinding;
            NativeAliasRecovery.Eligible(config, torrent).Should().BeFalse("manual maintenance never authorizes automatic repair");
            config.TorrentClients["client"].Maintenance.Operations[MaintenanceOperation.RepairPaused.ToString()] = new() { ExecutionMode = "automatic", MaxActionsPerRun = 0 };
            NativeAliasRecovery.Eligible(config, torrent).Should().BeFalse("zero configured action budget never authorizes automatic repair");
            config.TorrentClients["client"].Maintenance.Operations[MaintenanceOperation.RepairPaused.ToString()].MaxActionsPerRun = 1;
            NativeAliasRecovery.Eligible(config, torrent).Should().BeTrue();
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(x => x.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var mapper = new PathMappingService();
            var inventoryService = new TorrentInventoryService(registry.Object, config, mapper, NullLogger<TorrentInventoryService>.Instance);
            var requirements = new Dictionary<string, InventoryRequirements>
            {
                ["client"] = InventoryRequirements.Metadata | InventoryRequirements.Files
                | InventoryRequirements.LocalFiles | InventoryRequirements.GlobalOwnership
            };
            var inventory = await inventoryService.CollectAsync(requirements);
            var item = inventory.Torrents.Single(); var file = item.Files.Single();
            file.NativePathAmbiguous.Should().BeTrue();
            if (crashAfterRename || unsentRetirement)
            {
                var version = RecycleFileIdentity.ReadVersionedIndependentFile(source)!;
                var identity = RecycleFileIdentity.ReadIndependentFile(source)!;
                var objectId = identity[(identity.LastIndexOf('/') + 1)..];
                var claim = new NativeAliasRecovery.Claim(torrent.AddedOn, torrent.EndpointBinding!, 0, file.File.Name, source, destination,
                    objectId, version, 4, File.GetLastWriteTimeUtc(source).Ticks, Guid.NewGuid().ToString("N"), DateTime.UtcNow.Ticks, "prepared");
                MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", torrent.Hash, "endpoint:" + torrent.EndpointBinding + ":1|native-alias-repair:0"), claim);
                if (crashAfterRename)
                    RootHardlinkInspector.RenameExclusiveAlias(source, destination, version).Should().BeTrue();
                config.TorrentClients["client"].AutoResume = false;
                inventory = await inventoryService.CollectAsync(requirements);
                await NativeAliasRecovery.TryRepairPendingAsync(db, config, registry.Object, seeding.Object, mapper,
                    Mock.Of<IOperationalIssueReporter>(), inventory, NullLogger.Instance, default);
                NativeAliasRecovery.HasUnverified(db, torrent).Should().Be(crashAfterRename,
                    "only an exact provably unsent rename retires when scope changes; a moved payload needs its ordered check");
                File.Exists(source).Should().Be(unsentRetirement);
                File.Exists(destination).Should().Be(crashAfterRename);
                config.TorrentClients["client"].AutoResume = true;
                item = inventory.Torrents.Single(); file = item.Files.Single();
            }
            (await NativeAliasRecovery.TryRepairAsync(db, config, registry.Object, seeding.Object, mapper, item, file,
                NullLogger.Instance, default)).Should().BeTrue();
            File.Exists(source).Should().BeFalse();
            (await File.ReadAllTextAsync(destination)).Should().Be("data");
            NativeAliasRecovery.HasUnverified(db, torrent).Should().BeTrue();
            endpoint.Rechecks.Should().Be(1);
            await NativeAliasRecovery.ObserveChecksAsync(db, config, registry.Object, "client", [torrent], DateTimeOffset.UtcNow, NullLogger.Instance, default);
            torrent.State = "stoppedDL";
            await NativeAliasRecovery.ObserveChecksAsync(db, config, registry.Object, "client", [torrent], DateTimeOffset.UtcNow, NullLogger.Instance, default);
            NativeAliasRecovery.HasUnverified(db, torrent).Should().BeFalse();
            // The same native incarnation can later encounter a new physical alias.
            // A prior successful check must not authorize or suppress the next repair.
            var prior = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.Contains("|native-alias-repair:")).Select(row => row.Data).SingleAsync();
            File.Move(destination, source); // disposable fixture simulates a later client-side layout change.
            inventory = await inventoryService.CollectAsync(requirements); item = inventory.Torrents.Single(); file = item.Files.Single();
            (await NativeAliasRecovery.TryRepairAsync(db, config, registry.Object, seeding.Object, mapper, item, file,
                NullLogger.Instance, default)).Should().BeTrue();
            NativeAliasRecovery.HasUnverified(db, torrent).Should().BeTrue();
            File.Exists(source).Should().BeFalse(); File.Exists(destination).Should().BeTrue();
            var fresh = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.Contains("|native-alias-repair:")).Select(row => row.Data).SingleAsync();
            fresh.Should().NotBe(prior);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task MultipleExclusiveAliasesNeedOneCheckAfterAllSelectedNamesAreCurrent()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("torrentarr-alias-multiple-");
        try
        {
            var pack = Directory.CreateDirectory(Path.Combine(directory.FullName, "Pack")).FullName;
            var first = Path.Combine(pack, "first.bin"); var second = Path.Combine(pack, "second.bin");
            await File.WriteAllTextAsync(first + ".!qB", "data");
            await File.WriteAllTextAsync(second + ".!qB", "more");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var config = new TorrentarrConfig(); config.Settings.IgnoreTorrentsYoungerThan = 0;
            config.TorrentClients["client"] = new()
            {
                Host = "fixture.test",
                AutoResume = true,
                Maintenance = new()
                {
                    Enabled = true,
                    Scope = "all",
                    Repair = new() { Enabled = true, RecheckIncomplete = true },
                    PathMappings = [new() { ClientPath = "/downloads", LocalPath = directory.FullName }]
                }
            };
            var torrent = new TorrentInfo
            {
                ClientInstanceId = "client",
                Hash = "multi-alias",
                AddedOn = 1,
                Category = "media",
                Tags = "",
                State = "stoppedDL",
                Ratio = 0,
                SeedingTime = 0,
                Progress = .75,
                AmountLeft = 2,
                SavePath = "/downloads",
                ContentPath = "/downloads/Pack",
                ReportedDownloadPath = ""
            };
            var endpoint = new AliasEndpoint(torrent, [new TorrentFile { Index = 0, Name = "Pack/first.bin", Size = 4, Progress = .75, Priority = 1 },
                new TorrentFile { Index = 1, Name = "Pack/second.bin", Size = 4, Progress = .75, Priority = 1 }]);
            using var client = new RegisteredTorrentClient(endpoint); torrent.EndpointBinding = client.EndpointBinding;
            NativeAliasRecovery.Eligible(config, torrent).Should().BeFalse("manual maintenance never authorizes automatic repair");
            config.TorrentClients["client"].Maintenance.Operations[MaintenanceOperation.RepairPaused.ToString()] = new() { ExecutionMode = "automatic", MaxActionsPerRun = 0 };
            NativeAliasRecovery.Eligible(config, torrent).Should().BeFalse("zero configured action budget never authorizes automatic repair");
            config.TorrentClients["client"].Maintenance.Operations[MaintenanceOperation.RepairPaused.ToString()].MaxActionsPerRun = 1;
            NativeAliasRecovery.Eligible(config, torrent).Should().BeTrue();
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("client")).Returns(client);
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(x => x.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var mapper = new PathMappingService();
            var inventoryService = new TorrentInventoryService(registry.Object, config, mapper, NullLogger<TorrentInventoryService>.Instance);
            var requirements = new Dictionary<string, InventoryRequirements>
            {
                ["client"] = InventoryRequirements.Metadata | InventoryRequirements.Files
                | InventoryRequirements.LocalFiles | InventoryRequirements.GlobalOwnership
            };
            var inventory = await inventoryService.CollectAsync(requirements);
            var item = inventory.Torrents.Single();
            (await NativeAliasRecovery.TryRepairAsync(db, config, registry.Object, seeding.Object, mapper, item, item.Files[0],
                NullLogger.Instance, default)).Should().BeFalse("the second alias prevents the native check, not the first safe rename");
            File.Exists(first).Should().BeTrue(); File.Exists(second + ".!qB").Should().BeTrue(); endpoint.Rechecks.Should().Be(0);
            NativeAliasRecovery.HasUnverified(db, torrent).Should().BeTrue();
            await File.WriteAllTextAsync(first + ".!qB", "new!");
            NativeAliasRecovery.CanRecheck(db, torrent).Should().BeFalse("a source reappearing after the moved claim must prevent final dispatch");
            File.Delete(first + ".!qB"); // disposable competing alias only
            inventory = await inventoryService.CollectAsync(requirements); item = inventory.Torrents.Single();
            (await NativeAliasRecovery.TryRepairAsync(db, config, registry.Object, seeding.Object, mapper, item, item.Files[1],
                NullLogger.Instance, default)).Should().BeTrue();
            File.Exists(second).Should().BeTrue(); endpoint.Rechecks.Should().Be(1);
            await NativeAliasRecovery.ObserveChecksAsync(db, config, registry.Object, "client", [torrent], DateTimeOffset.UtcNow, NullLogger.Instance, default);
            torrent.State = "stoppedDL";
            await NativeAliasRecovery.ObserveChecksAsync(db, config, registry.Object, "client", [torrent], DateTimeOffset.UtcNow, NullLogger.Instance, default);
            NativeAliasRecovery.HasUnverified(db, torrent).Should().BeFalse();
            (await File.ReadAllTextAsync(first)).Should().Be("data"); (await File.ReadAllTextAsync(second)).Should().Be("more");
        }
        finally { directory.Delete(recursive: true); }
    }

}

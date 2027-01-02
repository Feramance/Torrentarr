using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Moq;
using Torrentarr.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class InstanceRenamePersistenceTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "rename-" + Guid.NewGuid().ToString("N"));
    private readonly TorrentarrDbContext _db;
    private readonly ConfigurationLoader _loader;
    private readonly TorrentarrConfig _before = new();
    private readonly TorrentarrConfig _after = new();
    private readonly JObject _renames = new() { ["qBit-before"] = "qBit-after" };
    private string ConfigPath => Path.Combine(_root, "config.toml");
    private string DbPath => Path.Combine(_root, "torrentarr.db");

    public InstanceRenamePersistenceTests()
    {
        Directory.CreateDirectory(_root);
        _db = new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={DbPath};Pooling=False").Options);
        _db.Database.EnsureCreated();
        _before.TorrentClients["qBit-before"] = new() { Host = "fixture" };
        _after.TorrentClients["qBit-after"] = new() { Host = "fixture" };
        _loader = new(ConfigPath);
        _loader.SaveConfig(_before);
        _db.TorrentLibrary.Add(new()
        {
            Id = 1,
            Hash = "abc",
            QbitInstance = "qBit-before",
            Imported = true,
            AllowedSeeding = true,
            AllowedStalled = true,
            FreeSpacePaused = true,
            Category = "movies",
            ArrInstance = "Radarr"
        });
        _db.TorrentLibrary.Add(new() { Id = 2, Hash = "abc", QbitInstance = "other", Category = "movies" });
        _db.SaveChanges();
    }

    [Fact]
    public async Task RecoveryPreservesJournalForAmbiguousPersistedIdentity()
    {
        WriteJournal(new(Digest(), "new", [new("torrentlibrary", "qbitinstance", "qBit-ſ", "qBit-S", [1])], []));
        var journal = File.ReadAllText(ConfigPath + ".rename.json");
        await FluentActions.Awaiting(() => InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath))
            .Should().ThrowAsync<InvalidDataException>().WithMessage("*ambiguous persisted identity*");
        File.ReadAllText(ConfigPath + ".rename.json").Should().Be(journal);
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Id == 1)).QbitInstance.Should().Be("qBit-before");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RenameMapsOnlyVerifiedSelfClientSubjectsAndRecoversJournal(bool endpointChanged, bool retryRecovery)
    {
        if (endpointChanged) _after.TorrentClients["qBit-after"].Host = "different";
        _db.OperationalIssues.AddRange(new() { Code = "automation.client-network", ClientInstance = "qBit-before", SubjectType = "client", SubjectId = "QBIT-BEFORE" },
            new() { Code = "unrelated-subject", ClientInstance = "qBit-before", SubjectType = "client", SubjectId = "other" },
            new() { Code = "unrelated-type", ClientInstance = "qBit-before", SubjectType = "torrent", SubjectId = "qBit-before" },
            new() { Code = "another-client", ClientInstance = "other", SubjectType = "client", SubjectId = "qBit-before" });
        await _db.SaveChangesAsync();
        Func<Task> rename = () => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db,
            publish: retryRecovery ? () => throw new IOException("fixture publication interruption") : null);
        if (retryRecovery)
        {
            await rename.Should().ThrowAsync<IOException>();
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        }
        else await rename();
        var rows = await _db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Single(i => i.Code == "automation.client-network").SubjectId.Should().Be(endpointChanged ? "QBIT-BEFORE" : "qBit-after");
        rows.Single(i => i.Code == "automation.client-network").ClientInstance.Should().Be("qBit-after");
        rows.Single(i => i.Code == "unrelated-subject").SubjectId.Should().Be("other");
        rows.Single(i => i.Code == "unrelated-type").SubjectId.Should().Be("qBit-before");
        rows.Single(i => i.Code == "another-client").ClientInstance.Should().Be("other");
        rows.Single(i => i.Code == "another-client").SubjectId.Should().Be("qBit-before");
    }

    [Fact]
    public async Task SelfClientSubjectRenameCollisionPreservesOriginalRowsAndConfiguration()
    {
        _db.OperationalIssues.AddRange(new() { Code = "automation.client-network", ClientInstance = "qBit-before", SubjectType = "client", SubjectId = "qBit-before" },
            new() { Code = "automation.client-network", ClientInstance = "qBit-before", SubjectType = "client", SubjectId = "QBIT-BEFORE" });
        await _db.SaveChangesAsync();
        var before = File.ReadAllText(ConfigPath);
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db)).Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
        File.ReadAllText(ConfigPath).Should().Be(before);
        var rows = await _db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(i => i.ClientInstance == "qBit-before");
        rows.Select(i => i.SubjectId).Should().BeEquivalentTo(["qBit-before", "QBIT-BEFORE"]);
    }

    [Fact]
    public async Task CancelledPublication_DoesNotAcquireOrWrite()
    {
        var before = File.ReadAllText(ConfigPath);
        using var publisher = new FileStream(ConfigPath + ".publish-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Func<Task> save = () => InstanceRenamePersistence.SaveAsync(_before, _after, null, _loader, _db, ct: cancellation.Token);
        await save.Should().ThrowAsync<OperationCanceledException>();
        File.ReadAllText(ConfigPath).Should().Be(before);
        ConfigMutationGuard.OwnsPublication(ConfigPath).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rename_KeepsProcessingExcludedUntilSnapshotPublication(bool failPublication)
    {
        var publishing = false;
        Func<Task> save = () => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db,
            publish: () =>
            {
                publishing = true;
                File.Exists(ConfigPath + ".rename.json").Should().BeTrue();
                ConfigMutationGuard.OwnsMutation(ConfigPath).Should().BeTrue();
                FluentActions.Invoking(() => new FileStream(ConfigPath + ".write-lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    .Should().Throw<IOException>();
                if (failPublication) throw new IOException("snapshot unavailable");
            });
        if (failPublication)
        {
            await save.Should().ThrowAsync<IOException>();
            FluentActions.Invoking(() => ConfigMutationGuard.EnterProcessing(ConfigPath)).Should().Throw<ConfigurationBusyException>();
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        }
        else await save();
        publishing.Should().BeTrue();
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Id == 1)).QbitInstance.Should().Be("qBit-after");
    }

    [Fact]
    public async Task Rename_PreservesEveryFieldAndOtherClients()
    {
        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);
        var row = await _db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Id == 1);
        row.QbitInstance.Should().Be("qBit-after");
        row.Imported.Should().BeTrue(); row.AllowedSeeding.Should().BeTrue();
        row.AllowedStalled.Should().BeTrue(); row.FreeSpacePaused.Should().BeTrue();
        row.ArrInstance.Should().Be("Radarr"); row.Category.Should().Be("movies");
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Id == 2)).QbitInstance.Should().Be("other");
        _loader.Load().TorrentClients.Should().ContainKey("qBit-after").And.NotContainKey("qBit-before");
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ClientRenameMovesTransferHistoryOnlyForSameEndpoint(bool changeEndpoint, bool interruptPublication)
    {
        if (changeEndpoint) _after.TorrentClients["qBit-after"].Host = "replacement";
        _db.TransferSamples.AddRange(
            new TransferSample { ClientInstance = "qBit-before", EndpointBinding = TransferHistoryApi.EndpointBinding(_before.GetTorrentClient("qBit-before")!), Minute = 60, DownloadRate = 10, UploadRate = 20 },
            new TransferSample { ClientInstance = "other", Minute = 60, DownloadRate = 30, UploadRate = 40 });
        await _db.SaveChangesAsync();
        if (interruptPublication)
        {
            Func<Task> save = () => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db,
                publish: () => throw new IOException("publication interrupted"));
            await save.Should().ThrowAsync<IOException>();
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        }
        else await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);
        var rows = await _db.TransferSamples.AsNoTracking().ToListAsync();
        var moved = rows.Single(row => row.ClientInstance != "other");
        moved.ClientInstance.Should().Be(changeEndpoint ? "qBit-before" : "qBit-after");
        moved.Minute.Should().Be(60);
        moved.EndpointBinding.Should().Be(TransferHistoryApi.EndpointBinding(_before.GetTorrentClient("qBit-before")!));
        moved.DownloadRate.Should().Be(10);
        moved.UploadRate.Should().Be(20);
        rows.Single(row => row.ClientInstance == "other").DownloadRate.Should().Be(30);
    }

    [Theory]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("qBit-before", true)]
    public async Task RecycleRenameRejectsEscapingOrSharedDirectoryBeforeMutation(string source, bool destinationCollision)
    {
        var recycle = Path.Combine(_root, "recycle");
        var initial = _before.TorrentClients["qBit-before"];
        _before.TorrentClients.Remove("qBit-before");
        _before.TorrentClients[source] = initial;
        initial.Maintenance.RecycleBin.Path = recycle;
        _after.TorrentClients["qBit-after"].Maintenance.RecycleBin.Path = recycle;
        _renames.RemoveAll();
        _renames[source] = "qBit-after";
        var sourceDirectory = Path.GetFullPath(Path.Combine(recycle, source.Replace('/', '_')));
        Directory.CreateDirectory(sourceDirectory);
        var sentinel = Path.Combine(sourceDirectory, "keep");
        File.WriteAllText(sentinel, "data");
        if (source == "a/b")
        {
            _before.TorrentClients["a_b"] = new() { Maintenance = new() { RecycleBin = new() { Path = recycle } } };
            _after.TorrentClients["a_b"] = _before.TorrentClients["a_b"];
        }
        if (destinationCollision)
        {
            _before.TorrentClients["other-client"] = new() { Maintenance = new() { RecycleBin = new() { Path = Path.Combine(recycle, "qBit-after"), SplitByClient = false } } };
            _after.TorrentClients["other-client"] = _before.TorrentClients["other-client"];
        }
        _loader.SaveConfig(_before);
        var before = File.ReadAllText(ConfigPath);
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db))
            .Should().ThrowAsync<IOException>();
        File.ReadAllText(ConfigPath).Should().Be(before);
        File.ReadAllText(sentinel).Should().Be("data");
        Directory.Exists(Path.Combine(recycle, "qBit-after")).Should().BeFalse();
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    public async Task RecyclePreviewIssueFollowsExactLedgerKeyThroughRenameAndFreshInspection(bool split, bool retryRecovery, bool legacy, bool endpointChanged)
    {
        var recycle = Path.Combine(_root, "recycle");
        var oldRoot = split ? Path.Combine(recycle, "qBit-before") : recycle;
        var newRoot = split ? Path.Combine(recycle, "qBit-after") : recycle;
        var oldPath = Path.Combine(oldRoot, "missing-payload"); var newPath = Path.Combine(newRoot, "missing-payload");
        var source = Path.Combine(_root, "original", "payload");
        foreach (var client in new[] { _before.GetTorrentClient("qBit-before")!, _after.GetTorrentClient("qBit-after")! })
        {
            client.Maintenance.Enabled = true;
            client.Maintenance.RecycleBin.Path = recycle;
            client.Maintenance.RecycleBin.SplitByClient = split;
            client.Maintenance.RecycleBin.Enabled = true;
            client.Maintenance.RecycleBin.RetentionEnabled = true;
            client.Maintenance.RecycleBin.RetentionDays = 1;
        }
        if (endpointChanged) _after.GetTorrentClient("qBit-after")!.Host = "different";
        _loader.SaveConfig(_before);
        Directory.CreateDirectory(oldRoot);
        var oldKey = RecycleLedger.Key("qBit-before", oldPath); var newKey = RecycleLedger.Key("qBit-after", newPath);
        MaintenancePersistence.Write(_db, oldKey, new RecycleEntry(oldKey, "qBit-before", source, oldPath, DateTimeOffset.UtcNow.AddDays(-40), "committed", "abc") { StorageRoot = oldRoot });
        var code = RecyclePreviewEvidence.Code;
        async Task<MaintenancePlan> Inspect(TorrentarrConfig config, string id)
        {
            var registry = new Mock<ITorrentClientRegistry>();
            // The recovered local payload still needs current native ownership proof on each configured client.
            foreach (var clientId in config.GetAllTorrentClients().Keys)
            {
                var client = new Mock<ITorrentClient>();
                client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity(clientId, "fake"));
                client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
                client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
                registry.Setup(r => r.GetClient(clientId)).Returns(client.Object);
            }
            var paths = new PathMappingService();
            var inventory = new TorrentInventoryService(registry.Object, config, paths, NullLogger<TorrentInventoryService>.Instance);
            using var provider = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
            using var reporter = new OperationalIssueReporter(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
            await using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<IOperationalIssueReporter>(reporter)
                .AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
            var deletion = new SafeDeletionService(registry.Object, inventory, paths, config, NullLogger<SafeDeletionService>.Instance, services.GetRequiredService<IServiceScopeFactory>());
            using var maintenance = new MaintenanceCoordinator(config, registry.Object, inventory, paths, Mock.Of<IHardlinkInspector>(), deletion,
                NullLogger<MaintenanceCoordinator>.Instance, services.GetRequiredService<IServiceScopeFactory>());
            return await maintenance.PreviewAsync(new() { ClientInstanceIds = [id], Operations = [MaintenanceOperation.RecycleRetention] });
        }
        (await Inspect(_before, "qBit-before")).Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
        var initial = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        initial.SubjectId.Should().Be(oldKey);
        if (legacy)
        {
            await _db.OperationalIssues.Where(i => i.Id == initial.Id).ExecuteUpdateAsync(set => set
                .SetProperty(i => i.SubjectType, "preview").SetProperty(i => i.SubjectId, "RecycleRetention"));
        }
        Func<Task> rename = () => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db,
            publish: retryRecovery ? () => throw new IOException("fixture publication interruption") : null);
        if (retryRecovery)
        {
            await rename.Should().ThrowAsync<IOException>();
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        }
        else await rename();
        var moved = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        moved.Id.Should().Be(initial.Id);
        moved.ClientInstance.Should().Be("qBit-after");
        moved.SubjectId.Should().Be(legacy ? "RecycleRetention" : newKey);
        moved.Evidence!.Files!.Single().LocalPath.Should().Be(newPath);
        moved.Evidence.Files!.Single().ClientPath.Should().Be(source);
        moved.LastObserved.Should().Be(initial.LastObserved); moved.ResolvedAt.Should().BeNull();
        (await Inspect(_after, "qBit-after")).Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
        var repeated = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        repeated.Id.Should().Be(initial.Id); repeated.ResolvedAt.Should().BeNull(); repeated.Occurrences.Should().BeGreaterThan(initial.Occurrences);
        File.WriteAllText(newPath, "keep");
        (await Inspect(_after, "qBit-after")).Actions.Should().ContainSingle();
        var recovered = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code);
        recovered.Id.Should().Be(initial.Id); recovered.ResolvedAt.Should().NotBeNull();
        File.ReadAllText(newPath).Should().Be("keep");
        if (split) Directory.Exists(oldRoot).Should().BeFalse();
        if (endpointChanged)
        {
            // An unbound buffered pre-rename report is historical, unlike the migrated local ledger issue.
            var historical = new OperationalIssue
            {
                Code = code,
                ClientInstance = "qBit-before",
                SubjectType = "preview-recycle-historical",
                SubjectId = oldKey,
                EvidenceJson = initial.EvidenceJson,
                FirstObserved = initial.FirstObserved,
                LastObserved = initial.LastObserved
            };
            _db.OperationalIssues.Add(historical); await _db.SaveChangesAsync();
            // Reusing the original client name and path must not let fresh proof recover the historical report.
            _after.TorrentClients["qBit-before"] = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentClientInstanceConfig>(
                Newtonsoft.Json.JsonConvert.SerializeObject(_after.GetTorrentClient("qBit-after")))!;
            _after.TorrentClients["qBit-before"].Host = "replacement";
            Directory.CreateDirectory(oldRoot); File.WriteAllText(oldPath, "replacement");
            MaintenancePersistence.Write(_db, oldKey, new RecycleEntry(oldKey, "qBit-before", source, oldPath, DateTimeOffset.UtcNow.AddDays(-40), "committed", "replacement") { StorageRoot = oldRoot });
            (await Inspect(_after, "qBit-before")).Actions.Should().ContainSingle();
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == historical.Id)).ResolvedAt.Should().BeNull();
            File.Delete(oldPath);
            (await Inspect(_after, "qBit-before")).Diagnostics.Should().Contain(d => d.Code == RecyclePreviewEvidence.CodeSuffix);
            var reused = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == code && i.ClientInstance == "qBit-before" && i.SubjectType == "preview-recycle");
            reused.SubjectId.Should().Be(oldKey); reused.Id.Should().NotBe(historical.Id);
            File.WriteAllText(oldPath, "replacement"); await Inspect(_after, "qBit-before");
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == reused.Id)).ResolvedAt.Should().NotBeNull();
            var retained = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == historical.Id);
            retained.ResolvedAt.Should().BeNull(); retained.EvidenceJson.Should().Be(initial.EvidenceJson);
            // Even another supported rename of the reused client must leave the historical scope where it was observed.
            _loader.SaveConfig(_after);
            var third = new TorrentarrConfig();
            third.TorrentClients["qBit-after"] = _after.GetTorrentClient("qBit-after")!;
            third.TorrentClients["qBit-third"] = _after.GetTorrentClient("qBit-before")!;
            await InstanceRenamePersistence.SaveAsync(_after, third, new JObject { ["qBit-before"] = "qBit-third" }, _loader, _db);
            retained = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == historical.Id);
            retained.ClientInstance.Should().Be("qBit-before"); retained.SubjectId.Should().Be(oldKey); retained.ResolvedAt.Should().BeNull();
        }
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("chain")]
    [InlineData("chain-endpoint-change")]
    [InlineData("endpoint-change")]
    [InlineData("reused-path")]
    [InlineData("ambiguous")]
    [InlineData("malformed-alias")]
    [InlineData("resolution")]
    public async Task BufferedRecycleIssueUsesOnlyExactRenamedLedgerAlias(string scenario)
    {
        var recycle = Path.Combine(_root, "recycle");
        var oldRoot = Path.Combine(recycle, "qBit-before"); var oldPath = Path.Combine(oldRoot, "payload");
        var source = Path.Combine(_root, "original", "payload");
        _before.GetTorrentClient("qBit-before")!.Maintenance.RecycleBin.Path = recycle;
        _after.GetTorrentClient("qBit-after")!.Maintenance.RecycleBin.Path = recycle;
        if (scenario == "endpoint-change") _after.GetTorrentClient("qBit-after")!.Host = "different";
        _loader.SaveConfig(_before);
        Directory.CreateDirectory(oldRoot); File.WriteAllText(oldPath, "keep");
        var oldKey = RecycleLedger.Key("qBit-before", oldPath);
        MaintenancePersistence.Write(_db, oldKey, new RecycleEntry(oldKey, "qBit-before", source, oldPath, DateTimeOffset.UtcNow, "committed", "abc") { StorageRoot = oldRoot });
        var fail = scenario != "resolution";
        var currentName = "qBit-before";
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name == "qBit-before" ? currentName : name);
        await using var services = new ServiceCollection().AddScoped<TorrentarrDbContext>(_ => fail ? throw new IOException("fixture unavailable")
            : new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={DbPath};Pooling=False").Options))
            .AddSingleton(reloader.Object).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _before);
        var report = new OperationalIssueReport(RecyclePreviewEvidence.Code, "automation", "fixture failure", "", "",
            ClientInstance: "qBit-before", SubjectType: "preview-recycle", SubjectId: oldKey,
            Evidence: new(AffectedTorrents: 1, Files: [new("abc", null, source, oldPath)]));
        await reporter.ReportAsync(report);
        if (scenario == "resolution")
        {
            fail = true;
            await reporter.ResolveVerifiedAsync(report, DateTime.UtcNow, "old proof", default);
        }
        reporter.Pending.Should().ContainSingle();
        fail = false;
        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);
        var finalConfig = _after; currentName = "qBit-after";
        if (scenario is "chain" or "chain-endpoint-change")
        {
            var third = new TorrentarrConfig();
            third.TorrentClients["qBit-third"] = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentClientInstanceConfig>(
                Newtonsoft.Json.JsonConvert.SerializeObject(_after.GetTorrentClient("qBit-after")))!;
            if (scenario == "chain-endpoint-change") third.TorrentClients["qBit-third"].Host = "replacement";
            await InstanceRenamePersistence.SaveAsync(_after, third, new JObject { ["qBit-after"] = "qBit-third" }, _loader, _db);
            finalConfig = third; currentName = "qBit-third";
        }
        var newRoot = Path.Combine(recycle, currentName); var newPath = Path.Combine(newRoot, "payload");
        var newKey = RecycleLedger.Key(currentName, newPath);
        var entry = RecycleLedger.ReadEntry(newKey, (await _db.MaintenanceState.AsNoTracking().SingleAsync(s => s.Key == newKey)).Data);
        if (scenario == "reused-path")
            MaintenancePersistence.Write(_db, newKey, new RecycleEntry(newKey, currentName, source, newPath, DateTimeOffset.UtcNow, "committed", "replacement") { StorageRoot = newRoot });
        if (scenario == "ambiguous")
        {
            var secondPath = Path.Combine(newRoot, "other-payload"); var secondKey = RecycleLedger.Key(currentName, secondPath);
            MaintenancePersistence.Write(_db, secondKey, entry with { Key = secondKey, Destination = secondPath });
        }
        if (scenario == "malformed-alias")
        {
            var alias = entry.RenameAliases!.Single();
            MaintenancePersistence.Write(_db, newKey, entry with { RenameAliases = [alias, alias with { EndpointBinding = "unknown" }] });
        }
        _before.Apply(finalConfig, 1);
        await reporter.FlushAsync(default);
        reporter.Pending.Should().BeEmpty();
        var row = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == RecyclePreviewEvidence.Code);
        var mapped = scenario is "exact" or "chain" or "resolution";
        row.ClientInstance.Should().Be(mapped ? currentName : "qBit-before");
        row.SubjectId.Should().Be(mapped ? newKey : oldKey);
        row.SubjectType.Should().Be(mapped ? "preview-recycle" : "preview-recycle-historical");
        row.Evidence!.Files!.Single().LocalPath.Should().Be(mapped ? newPath : oldPath);
        row.ResolvedAt.Should().BeNull("old buffered proof cannot clear the current entry");
        File.ReadAllText(newPath).Should().Be("keep");
        // Rename aliases are persisted only in the private ledger format, never the API projection.
        JsonSerializer.Serialize(entry).Should().NotContain("RenameAliases");
    }

    [Fact]
    public async Task BufferedRecycleResolutionCannotClearSameNameAcrossUnknownConfigurationRevision()
    {
        var fail = false;
        await using var services = new ServiceCollection().AddScoped<TorrentarrDbContext>(_ => fail ? throw new IOException("fixture unavailable")
            : new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={DbPath};Pooling=False").Options)).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _before);
        var report = new OperationalIssueReport(RecyclePreviewEvidence.Code, "automation", "fixture failure", "", "",
            ClientInstance: "qBit-before", SubjectType: "preview-recycle", SubjectId: RecycleLedger.Key("qBit-before", Path.Combine(_root, "payload")));
        await reporter.ReportAsync(report);
        fail = true;
        await reporter.ResolveVerifiedAsync(report, DateTime.UtcNow, "old proof", default);
        reporter.Pending.Should().ContainSingle();
        _before.Apply(_before, 1);
        fail = false;
        await reporter.FlushAsync(default);
        reporter.Pending.Should().BeEmpty();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task SupersededOperationCannotDiscardNewerRecycleRecovery()
    {
        var fail = false;
        await using var services = new ServiceCollection().AddScoped<TorrentarrDbContext>(_ => fail ? throw new IOException("fixture unavailable")
            : new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={DbPath};Pooling=False").Options)).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _before);
        var report = new OperationalIssueReport(RecyclePreviewEvidence.Code, "automation", "fixture failure", "", "",
            ClientInstance: "qBit-before", SubjectType: "preview-recycle", SubjectId: RecycleLedger.Key("qBit-before", Path.Combine(_root, "payload")));
        await reporter.ReportAsync(report);
        using (_before.BeginOperation())
        {
            _before.Apply(_before, 1);
            fail = true;
            Task pending;
            using (ExecutionContext.SuppressFlow())
                pending = Task.Run(() => reporter.ResolveVerifiedAsync(report, DateTime.UtcNow, "fresh proof", default));
            await pending;
            reporter.Pending.Should().ContainSingle().Which.ConfigurationRevision.Should().Be(1);
            fail = false;
            await reporter.FlushAsync(default);
            reporter.Pending.Should().ContainSingle().Which.Resolved.Should().BeTrue();
            (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        }
        await reporter.FlushAsync(default);
        reporter.Pending.Should().BeEmpty();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleCombinedRecycleRecoveryKeepsOriginalBufferedFailure(bool newerFault)
    {
        var clock = new RenameIssueClock(DateTimeOffset.UtcNow.AddHours(-1));
        await using var services = new ServiceCollection().AddScoped<TorrentarrDbContext>(_ => new TorrentarrDbContext(
            new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={DbPath};Pooling=False;Default Timeout=1", options => options.CommandTimeout(1)).Options)).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _before, clock);
        var report = new OperationalIssueReport(RecyclePreviewEvidence.Code, "automation", "first failure", "", "",
            ClientInstance: "qBit-before", SubjectType: "preview-recycle", SubjectId: RecycleLedger.Key("qBit-before", Path.Combine(_root, "payload")));
        await using var blocker = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Pooling=False");
        await blocker.OpenAsync();
        using var locked = blocker.BeginTransaction(deferred: false);
        var first = clock.Now.UtcDateTime;
        await reporter.ReportAsync(report);
        clock.Now = clock.Now.AddMinutes(1);
        var observed = clock.Now.UtcDateTime;
        var failure = report with { Title = "latest original failure", Evidence = new IssueEvidence(Detail: "raw original failure") };
        await reporter.ReportAsync(failure);
        clock.Now = clock.Now.AddMinutes(1);
        await reporter.ResolveVerifiedAsync(failure, clock.Now.UtcDateTime, "stale proof", default);
        reporter.Pending.Should().ContainSingle().Which.Resolved.Should().BeTrue();
        locked.Rollback();
        _before.Apply(_before, 1);
        var pendingFailure = reporter.Pending.Should().ContainSingle().Which;
        pendingFailure.Resolved.Should().BeFalse(); pendingFailure.ObservedAt.Should().Be(observed);
        if (newerFault)
        {
            clock.Now = clock.Now.AddMinutes(1);
            using var current = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _before, clock);
            await current.ReportAsync(report with { Title = "newer current fault", Evidence = new IssueEvidence(Detail: "newer evidence") });
        }
        await reporter.FlushAsync(default);
        reporter.Pending.Should().BeEmpty();
        var retained = await _db.OperationalIssues.AsNoTracking().SingleAsync();
        retained.ResolvedAt.Should().BeNull();
        retained.Title.Should().Be(newerFault ? "newer current fault" : "latest original failure");
        retained.Evidence!.Detail.Should().Be(newerFault ? "newer evidence" : "raw original failure");
        retained.LastObserved.Should().Be(newerFault ? clock.Now.UtcDateTime : observed);
        if (!newerFault) retained.FirstObserved.Should().Be(first);
    }

    private sealed class RenameIssueClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactRecycleRenamePreservesUnboundIssueWithoutLedgerAndDuringReplay(bool retryRecovery)
    {
        var oldKey = RecycleLedger.Key("qBit-before", Path.Combine(_root, "unbound"));
        var first = DateTime.UtcNow.AddDays(-1);
        var historical = new OperationalIssue
        {
            Code = RecyclePreviewEvidence.Code,
            ClientInstance = "qBit-before",
            SubjectType = RecyclePreviewEvidence.Subject,
            SubjectId = oldKey,
            EvidenceJson = "{",
            FirstObserved = first,
            LastObserved = first,
            Occurrences = 3
        };
        var root = new OperationalIssue
        {
            Code = RecyclePreviewEvidence.Code,
            ClientInstance = "qBit-before",
            SubjectType = RecyclePreviewEvidence.Subject,
            SubjectId = RecyclePreviewEvidence.Root
        };
        _db.OperationalIssues.AddRange(historical, root);
        await _db.SaveChangesAsync();
        Func<Task> rename = () => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db,
            publish: retryRecovery ? () => throw new IOException("fixture publication interruption") : null);
        if (retryRecovery)
        {
            await rename.Should().ThrowAsync<IOException>();
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        }
        else await rename();
        var rows = await _db.OperationalIssues.AsNoTracking().ToListAsync();
        var retained = rows.Single(row => row.Id == historical.Id);
        retained.ClientInstance.Should().Be("qBit-before");
        retained.SubjectType.Should().Be(RecyclePreviewEvidence.HistoricalSubject);
        retained.SubjectId.Should().Be(oldKey);
        retained.EvidenceJson.Should().Be("{");
        retained.FirstObserved.Should().Be(first);
        retained.LastObserved.Should().Be(first);
        retained.Occurrences.Should().Be(3);
        retained.ResolvedAt.Should().BeNull();
        var movedRoot = rows.Single(row => row.Id == root.Id);
        movedRoot.ClientInstance.Should().Be("qBit-after");
        movedRoot.SubjectId.Should().Be(RecyclePreviewEvidence.Root);
        movedRoot.SubjectType.Should().Be(RecyclePreviewEvidence.Subject);
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Fact]
    public async Task ExactRecycleRenamePreservesMalformedAndUnboundIssueEvidence()
    {
        var recycle = Path.Combine(_root, "recycle"); var oldRoot = Path.Combine(recycle, "qBit-before");
        var oldPath = Path.Combine(oldRoot, "payload"); var newPath = Path.Combine(recycle, "qBit-after", "payload");
        _before.GetTorrentClient("qBit-before")!.Maintenance.RecycleBin.Path = recycle;
        _after.GetTorrentClient("qBit-after")!.Maintenance.RecycleBin.Path = recycle;
        _loader.SaveConfig(_before); Directory.CreateDirectory(oldRoot);
        var oldKey = RecycleLedger.Key("qBit-before", oldPath); var newKey = RecycleLedger.Key("qBit-after", newPath);
        var absentKey = RecycleLedger.Key("qBit-before", Path.Combine(oldRoot, "unbound"));
        MaintenancePersistence.Write(_db, oldKey, new RecycleEntry(oldKey, "qBit-before", "source", oldPath, DateTimeOffset.UtcNow, "committed") { StorageRoot = oldRoot });
        _db.OperationalIssues.AddRange(new() { Code = RecyclePreviewEvidence.Code, ClientInstance = "qBit-before", SubjectType = "preview-recycle", SubjectId = oldKey, EvidenceJson = "null" },
            new() { Code = RecyclePreviewEvidence.Code, ClientInstance = "qBit-before", SubjectType = "preview-recycle", SubjectId = absentKey, EvidenceJson = "{" },
            new() { Code = "unrelated", ClientInstance = "qBit-before", SubjectType = "preview-recycle", SubjectId = oldKey, EvidenceJson = "null" });
        await _db.SaveChangesAsync();
        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);
        var rows = await _db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Single(row => row.SubjectId == newKey).EvidenceJson.Should().Be("null");
        var unbound = rows.Single(row => row.SubjectId == absentKey);
        unbound.EvidenceJson.Should().Be("{");
        unbound.ClientInstance.Should().Be("qBit-before");
        unbound.SubjectType.Should().Be(RecyclePreviewEvidence.HistoricalSubject);
        rows.Single(row => row.Code == "unrelated").SubjectId.Should().Be(oldKey);
        rows.Should().OnlyContain(row => row.ResolvedAt == null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecycleIssueRenameJournalReplaysOrRollsBackExactUncommittedMapping(bool published)
    {
        var recycle = Path.Combine(_root, "recycle");
        var oldRoot = Path.Combine(recycle, "qBit-before"); var newRoot = Path.Combine(recycle, "qBit-after");
        var oldPath = Path.Combine(oldRoot, "payload"); var newPath = Path.Combine(newRoot, "payload");
        _before.GetTorrentClient("qBit-before")!.Maintenance.RecycleBin.Path = recycle;
        _after.GetTorrentClient("qBit-after")!.Maintenance.RecycleBin.Path = recycle;
        _loader.SaveConfig(_before); var oldDigest = Digest(); _loader.SaveConfig(_after); var newDigest = Digest();
        if (!published) _loader.SaveConfig(_before);
        var oldKey = RecycleLedger.Key("qBit-before", oldPath); var newKey = RecycleLedger.Key("qBit-after", newPath);
        MaintenancePersistence.Write(_db, oldKey, new RecycleEntry(oldKey, "qBit-before", "source", oldPath, DateTimeOffset.UtcNow, "committed") { StorageRoot = oldRoot });
        var issue = new OperationalIssue
        {
            Code = RecyclePreviewEvidence.Code,
            ClientInstance = "qBit-before",
            SubjectType = "preview-recycle",
            SubjectId = oldKey,
            EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 0, Files: [new(null, null, "source", oldPath)]))
        };
        _db.OperationalIssues.Add(issue); await _db.SaveChangesAsync();
        await _db.Database.OpenConnectionAsync();
        using var command = _db.Database.GetDbConnection().CreateCommand(); command.CommandText = "SELECT rowid FROM torrentarr_maintenance_state";
        var ledgerRow = Convert.ToInt64(await command.ExecuteScalarAsync());
        await _db.Database.CloseConnectionAsync();
        Directory.CreateDirectory(newRoot); File.WriteAllText(newPath, "keep");
        WriteJournal(new(oldDigest, newDigest,
        [new("torrentlibrary", "qbitinstance", "qBit-before", "qBit-after", [1]),
         new("torrentarr_operational_issues", "ClientInstance", "qBit-before", "qBit-after", [issue.Id]),
         new("torrentarr_operational_issues", "ClientSubject", "qBit-before", "qBit-after", [], TransferHistoryApi.EndpointBinding(_before.GetTorrentClient("qBit-before")!)),
         new("torrentarr_maintenance_state", "Key", "qBit-before", "qBit-after", [ledgerRow])],
         [new(oldRoot, newRoot)]));
        await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        var current = await _db.OperationalIssues.AsNoTracking().SingleAsync();
        current.SubjectId.Should().Be(published ? newKey : oldKey); current.ClientInstance.Should().Be(published ? "qBit-after" : "qBit-before");
        current.Evidence!.Files!.Single().LocalPath.Should().Be(published ? newPath : oldPath);
        current.ResolvedAt.Should().BeNull();
        (await _db.MaintenanceState.AsNoTracking().SingleAsync()).Key.Should().Be(published ? newKey : oldKey);
        File.ReadAllText(published ? newPath : oldPath).Should().Be("keep");
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Fact]
    public async Task RecycleRenameCannotInventAnAliasFromInvalidLedgerIdentity()
    {
        var recycle = Path.Combine(_root, "recycle"); var oldRoot = Path.Combine(recycle, "qBit-before");
        var oldPath = Path.Combine(oldRoot, "payload");
        _before.GetTorrentClient("qBit-before")!.Maintenance.RecycleBin.Path = recycle;
        _after.GetTorrentClient("qBit-after")!.Maintenance.RecycleBin.Path = recycle;
        _loader.SaveConfig(_before); Directory.CreateDirectory(oldRoot); File.WriteAllText(oldPath, "keep");
        var oldKey = RecycleLedger.Key("qBit-before", oldPath);
        MaintenancePersistence.Write(_db, oldKey, new RecycleEntry("wrong-key", "qBit-before", "source", oldPath, DateTimeOffset.UtcNow, "committed") { StorageRoot = oldRoot });
        var original = (await _db.MaintenanceState.AsNoTracking().SingleAsync()).Data;
        var before = File.ReadAllText(ConfigPath);
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db)).Should().ThrowAsync<InvalidDataException>();
        File.ReadAllText(ConfigPath).Should().Be(before);
        File.ReadAllText(oldPath).Should().Be("keep");
        (await _db.MaintenanceState.AsNoTracking().SingleAsync()).Data.Should().Be(original);
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("torrent")]
    [InlineData("preview-recycle-historical")]
    public async Task ReturningToHistoricalRecycleClientNameDoesNotBlockRenameUnlessOtherStateExists(string? conflictingSubjectType)
    {
        const string oldName = "qBit-before", newName = "qBit-after";
        const string rawEvidence = """{"detail":"historical evidence"}""";
        var current = new OperationalIssue { Code = "current-failure", ClientInstance = oldName, SubjectType = "torrent", SubjectId = "abc" };
        _db.OperationalIssues.Add(current);
        await _db.SaveChangesAsync();
        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);

        // A buffered report whose old ledger could not be rebound remains at its original scope.
        var historical = new OperationalIssue
        {
            Code = RecyclePreviewEvidence.Code,
            ClientInstance = oldName,
            SubjectType = RecyclePreviewEvidence.HistoricalSubject,
            SubjectId = oldName + "|old-ledger",
            EvidenceJson = rawEvidence
        };
        _db.OperationalIssues.Add(historical);
        if (conflictingSubjectType != null)
            _db.OperationalIssues.Add(new() { Code = "other-failure", ClientInstance = oldName, SubjectType = conflictingSubjectType, SubjectId = "abc" });
        await _db.SaveChangesAsync();
        var originalConfig = File.ReadAllText(ConfigPath);
        var returning = new JObject { [newName] = oldName };
        if (conflictingSubjectType != null)
        {
            await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_after, _before, returning, _loader, _db))
                .Should().ThrowAsync<ArgumentException>().WithMessage("*Stored state already exists*");
            File.ReadAllText(ConfigPath).Should().Be(originalConfig);
        }
        else
            await InstanceRenamePersistence.SaveAsync(_after, _before, returning, _loader, _db);

        var rows = await _db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Single(row => row.Id == current.Id).ClientInstance.Should().Be(conflictingSubjectType == null ? oldName : newName);
        var retained = rows.Single(row => row.Id == historical.Id);
        retained.ClientInstance.Should().Be(oldName);
        retained.SubjectId.Should().Be(historical.SubjectId);
        retained.SubjectType.Should().Be(RecyclePreviewEvidence.HistoricalSubject);
        retained.EvidenceJson.Should().Be(rawEvidence);
        retained.ResolvedAt.Should().BeNull();
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Fact]
    public async Task RecycleIssueSubjectRenamePreservesUnboundDestinationKeyAtOriginalScope()
    {
        var recycle = Path.Combine(_root, "recycle"); var oldRoot = Path.Combine(recycle, "qBit-before");
        var oldPath = Path.Combine(oldRoot, "payload"); var newPath = Path.Combine(recycle, "qBit-after", "payload");
        _before.GetTorrentClient("qBit-before")!.Maintenance.RecycleBin.Path = recycle;
        _after.GetTorrentClient("qBit-after")!.Maintenance.RecycleBin.Path = recycle;
        _loader.SaveConfig(_before); Directory.CreateDirectory(oldRoot); File.WriteAllText(oldPath, "keep");
        var oldKey = RecycleLedger.Key("qBit-before", oldPath); var newKey = RecycleLedger.Key("qBit-after", newPath);
        MaintenancePersistence.Write(_db, oldKey, new RecycleEntry(oldKey, "qBit-before", "source", oldPath, DateTimeOffset.UtcNow, "committed") { StorageRoot = oldRoot });
        foreach (var key in new[] { oldKey, newKey }) _db.OperationalIssues.Add(new() { Code = RecyclePreviewEvidence.Code, ClientInstance = "qBit-before", SubjectType = "preview-recycle", SubjectId = key });
        await _db.SaveChangesAsync();
        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);
        File.ReadAllText(newPath).Should().Be("keep"); File.Exists(oldPath).Should().BeFalse();
        (await _db.MaintenanceState.AsNoTracking().SingleAsync()).Key.Should().Be(newKey);
        var rows = await _db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(row => row.SubjectId == newKey && row.ResolvedAt == null);
        rows.Single(row => row.SubjectType == RecyclePreviewEvidence.Subject).ClientInstance.Should().Be("qBit-after");
        rows.Single(row => row.SubjectType == RecyclePreviewEvidence.HistoricalSubject).ClientInstance.Should().Be("qBit-before");
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Fact]
    public async Task RecycleIssueSubjectRenameCollisionRollsBackLedgerAndDirectory()
    {
        var recycle = Path.Combine(_root, "recycle"); var oldRoot = Path.Combine(recycle, "qBit-before");
        var oldPath = Path.Combine(oldRoot, "payload"); var newPath = Path.Combine(recycle, "qBit-after", "payload");
        _before.GetTorrentClient("qBit-before")!.Maintenance.RecycleBin.Path = recycle;
        _after.GetTorrentClient("qBit-after")!.Maintenance.RecycleBin.Path = recycle;
        _loader.SaveConfig(_before); Directory.CreateDirectory(oldRoot); File.WriteAllText(oldPath, "keep");
        var oldKey = RecycleLedger.Key("qBit-before", oldPath); var newKey = RecycleLedger.Key("qBit-after", newPath);
        MaintenancePersistence.Write(_db, oldKey, new RecycleEntry(oldKey, "qBit-before", "source", oldPath, DateTimeOffset.UtcNow, "committed") { StorageRoot = oldRoot });
        var unbound = RecycleLedger.Key("qBit-before", Path.Combine(oldRoot, "unbound"));
        foreach (var type in new[] { RecyclePreviewEvidence.Subject, RecyclePreviewEvidence.HistoricalSubject })
            _db.OperationalIssues.Add(new() { Code = RecyclePreviewEvidence.Code, ClientInstance = "qBit-before", SubjectType = type, SubjectId = unbound, EvidenceJson = type });
        await _db.SaveChangesAsync();
        var before = File.ReadAllText(ConfigPath);
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db)).Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
        File.ReadAllText(ConfigPath).Should().Be(before);
        File.ReadAllText(oldPath).Should().Be("keep"); File.Exists(newPath).Should().BeFalse();
        (await _db.MaintenanceState.AsNoTracking().SingleAsync()).Key.Should().Be(oldKey);
        (await _db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(row => row.ClientInstance == "qBit-before" && row.ResolvedAt == null);
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Fact]
    public async Task RenamePreservesRecoveryProtectionAndRecycleEvidence()
    {
        var recycle = Path.Combine(_root, "recycle");
        _before.TorrentClients["qBit-before"].Maintenance.RecycleBin.Path = recycle;
        _after.TorrentClients["qBit-after"].Maintenance.RecycleBin.Path = recycle;
        var oldPath = Path.Combine(recycle, "qBit-before", "media");
        var newPath = Path.Combine(recycle, "qBit-after", "media");
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!); File.WriteAllText(oldPath, "keep");
        var key = RecycleLedger.Key("qBit-before", oldPath);
        var source = OperatingSystem.IsWindows() ? "/downloads/media" : Path.Combine(recycle, @"qBit-before\literal", "media");
        MaintenancePersistence.Write(_db, key, new RecycleEntry(key, "qBit-before", source, oldPath, DateTimeOffset.UtcNow, "needs-recovery", "abc") { StorageRoot = Path.GetDirectoryName(oldPath) });
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("qBit-before", "abc", "recovery:ErrorRecovery"), new RecoveryIncident { AddedOn = 1, Attempts = 1, Stage = "unconfirmed" });
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("qBit-before", "abc", "protection:tracker:policy"), new ProtectionObservation { AddedOn = 1, EverSeeded = true, EverSeededOrTransferred = true });
        var preserved = new[] { "/downloads/media" };
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("qBit-before", "abc", "registration-preserved-files"), preserved);
        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);
        var preservedKey = MaintenancePersistence.Key("qBit-after", "abc", "registration-preserved-files");
        JArray.Parse(_db.MaintenanceState.AsNoTracking().Single(row => row.Key == preservedKey).Data)
            .Values<string>().Should().Equal(preserved);
        var entry = Newtonsoft.Json.JsonConvert.DeserializeObject<RecycleEntry>(_db.MaintenanceState.AsNoTracking().Single(row => row.Key == RecycleLedger.Key("qBit-after", newPath)).Data)!;
        entry.ClientInstanceId.Should().Be("qBit-after"); entry.Destination.Should().Be(newPath); entry.State.Should().Be("needs-recovery");
        entry.StorageRoot.Should().Be(Path.GetDirectoryName(newPath));
        entry.Source.Should().Be(source);
        File.ReadAllText(newPath).Should().Be("keep"); File.Exists(oldPath).Should().BeFalse();
        var recovery = MaintenancePersistence.Read<RecoveryIncident>(_db, MaintenancePersistence.Key("qBit-after", "abc", "recovery:ErrorRecovery"));
        recovery.Attempts.Should().Be(1); recovery.Stage.Should().Be("unconfirmed");
        MaintenancePersistence.Read<ProtectionObservation>(_db, MaintenancePersistence.Key("qBit-after", "abc", "protection:tracker:policy")).EverSeeded.Should().BeTrue();
        _db.MaintenanceState.AsNoTracking().Should().NotContain(row => row.Key.StartsWith("QBIT-BEFORE|"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenameUpdatesBothOwnersOfAnInFlightQueueAction(bool scoped)
    {
        _before.ArrInstances["Radarr-before"] = new();
        _after.ArrInstances["Radarr-after"] = new();
        _loader.SaveConfig(_before);
        _renames["Radarr-before"] = "Radarr-after";
        var binding = scoped ? new string('B', 64) : null;
        var kind = binding == null ? "stalled-queue" : "endpoint:" + binding + "|stalled-queue";
        var oldKey = MaintenancePersistence.Key("qBit-before", "abc", kind);
        MaintenancePersistence.Write(_db, oldKey, new
        {
            Client = "qBit-before",
            Arr = "Radarr-before",
            Stage = "removing",
            Server = "same-server",
            NativeEndpointBinding = binding
        });

        _db.SonarrSearchRetries.AddRange(
            new SonarrSearchRetry { ArrInstance = "Radarr-before", DownloadId = "abc", BlocklistPending = true },
            new SonarrSearchRetry { ArrInstance = "Radarr-before", DownloadId = "abc", ActionId = "first" },
            new SonarrSearchRetry { ArrInstance = "Radarr-before", DownloadId = "abc", ActionId = "second" });
        await _db.SaveChangesAsync();

        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);

        var key = MaintenancePersistence.Key("qBit-after", "abc", kind);
        var row = await _db.MaintenanceState.AsNoTracking().SingleAsync();
        row.Key.Should().Be(key);
        var receipt = JObject.Parse(row.Data);
        receipt.Value<string>("Client").Should().Be("qBit-after");
        receipt.Value<string>("Arr").Should().Be("Radarr-after");
        receipt.Value<string>("Stage").Should().Be("removing");
        receipt.Value<string>("Server").Should().Be("same-server");
        receipt.Value<string>("NativeEndpointBinding").Should().Be(binding);
        var renamedRetries = await _db.SonarrSearchRetries.AsNoTracking().ToListAsync();
        renamedRetries.Should().OnlyContain(retry => retry.ArrInstance == "Radarr-after");
        renamedRetries.Select(retry => retry.ActionId).Should().BeEquivalentTo(new[] { "", "first", "second" });
    }

    [Theory]
    [InlineData(false, "legacy")]
    [InlineData(true, "legacy")]
    [InlineData(false, "modern")]
    [InlineData(true, "modern")]
    [InlineData(false, "unbound")]
    public async Task ArrRenameRetainsActivityAndReconcilesPendingHistoryWithoutRelabelingOriginalLog(bool replacement, string evidence)
    {
        var now = DateTimeOffset.UtcNow;
        var minute = now.ToUnixTimeSeconds() / 60;
        var old = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture", Managed = true };
        var target = new ArrInstanceConfig { Type = "radarr", URI = replacement ? "http://replacement" : old.URI, Managed = true };
        _before.ArrInstances["Radarr-before"] = old;
        _after.ArrInstances["Radarr-after"] = target;
        var renames = new JObject { ["Radarr-before"] = "Radarr-after" };
        var server = ArrActivityTracking.ServerKey(old);
        _db.ArrActivitySamples.Add(new() { Instance = "Radarr-before", Server = server, Type = "radarr", Minute = minute - 1, QueueDepth = 3 });
        var submitted = now.AddMinutes(-5).ToUnixTimeSeconds();
        var submission = evidence == "modern" ? "synthetic-submission" : null;
        _db.WorkerHistory.Add(new()
        {
            Instance = "Radarr-before",
            Timestamp = now.AddMinutes(-5),
            Outcome = "submitted",
            Type = "search",
            Server = server,
            ArrType = old.Type,
            CommandId = 42,
            SubmittedAt = evidence == "unbound" ? null : submitted,
            SubmissionId = submission
        });
        _db.ArrActivityOperations.Add(new()
        {
            Instance = "Radarr-before",
            Type = "radarr",
            Kind = "search",
            Server = server,
            CommandId = 42,
            SubmittedAt = submitted,
            SubmissionId = submission ?? "legacy:42",
            CommandName = evidence == "modern" ? "MoviesSearch" : null
        });
        await _db.SaveChangesAsync();
        await InstanceRenamePersistence.SaveAsync(_before, _after, renames, _loader, _db);
        var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite($"Data Source={DbPath};Pooling=False"));
        using var provider = services.BuildServiceProvider();
        var collector = new ArrActivityCollector(provider.GetRequiredService<IServiceScopeFactory>(), provider, _after, NullLogger<ArrActivityCollector>.Instance);
        await collector.CollectAsync(now, new Dictionary<string, ProcessStatus>(), (_, _, _) => Task.FromResult(JArray.Parse("""[{"id":42,"name":"MoviesSearch","status":"completed","result":"successful"}]""")));
        var previous = await _db.ArrActivitySamples.AsNoTracking().SingleAsync(s => s.Minute == minute - 1);
        previous.Instance.Should().Be(replacement ? "Radarr-before" : "Radarr-after");
        previous.Server.Should().Be(server);
        var history = await _db.WorkerHistory.AsNoTracking().SingleAsync();
        history.Instance.Should().Be("Radarr-before");
        // An endpoint replacement or an old event without submission evidence cannot establish the same invocation.
        history.Outcome.Should().Be(replacement || evidence == "unbound" ? "submitted" : "completed");
        history.LogStream.Should().Contain("Radarr-before");
    }

    [Fact]
    public async Task ArrRename_MigratesPendingCommandReceipts()
    {
        _before.ArrInstances["Radarr-before"] = new();
        _after.ArrInstances["Radarr-after"] = new();
        var renames = new JObject { ["Radarr-before"] = "Radarr-after" };
        _db.ArrActivityOperations.AddRange(
            new() { Instance = "Radarr-before", CommandId = 7, Type = "radarr", Kind = "search", Server = "server", ClientInstance = "qBit-before", DownloadId = "abc", SubmittedAt = 1 },
            new() { Instance = "other", CommandId = 8, Type = "radarr", Kind = "search", Server = "server", ClientInstance = "qBit-before", DownloadId = "def", SubmittedAt = 2 });
        await _db.SaveChangesAsync();

        await InstanceRenamePersistence.SaveAsync(_before, _after, renames, _loader, _db);

        (await _db.ArrActivityOperations.AsNoTracking().OrderBy(operation => operation.CommandId).Select(operation => operation.Instance).ToListAsync())
            .Should().Equal("Radarr-after", "other");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArrRename_PreservesDurableSearchPassAndCadence(bool completed)
    {
        var before = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture.test", Category = "movies", Search = new() { SearchByYear = true } };
        var after = new ArrInstanceConfig { Type = "radarr", URI = before.URI, Category = before.Category, Search = new() { SearchByYear = true } };
        _before.ArrInstances["Radarr-before"] = before;
        _after.ArrInstances["Radarr-after"] = after;
        var cursor = new SearchYearCursor();
        int[] years = [2010, 2015];
        cursor.CurrentYear(_db, "Radarr-before", before, years).Should().Be(2010);
        var started = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        cursor.MarkStarted(_db, "Radarr-before", started);
        cursor.CompletePass(_db, "Radarr-before", true).Should().BeTrue();
        if (completed) cursor.CompletePass(_db, "Radarr-before", true).Should().BeFalse();
        await InstanceRenamePersistence.SaveAsync(_before, _after,
            new JObject { ["Radarr-before"] = "Radarr-after" }, _loader, _db);
        var restarted = new SearchYearCursor();
        restarted.ObserveScope(_db, "Radarr-after", after).Should().Be(completed);
        restarted.CurrentYear(_db, "Radarr-after", after, years).Should().Be(completed ? 2010 : 2015);
        restarted.LastStarted(_db, "Radarr-after").Should().Be(started);
        (await _db.MaintenanceState.AnyAsync(row => row.Key == SearchYearCursor.CacheKey("Radarr-before"))).Should().BeFalse();
    }

    [Theory]
    [InlineData("lidarr", false)]
    [InlineData("lidarr", true)]
    [InlineData("readarr", false)]
    [InlineData("readarr", true)]
    public async Task ArrRename_RecoversAcceptedSearchWithoutReplay(string type, bool interruptPublication)
    {
        var prefix = type == "lidarr" ? "Lidarr" : "Readarr";
        var command = type == "lidarr" ? "AlbumSearch" : "BookSearch";
        var oldName = prefix + "-before";
        var newName = prefix + "-after";
        var config = new ArrInstanceConfig { Type = type, URI = "http://arr.example.test/subpath" };
        _before.ArrInstances[oldName] = config;
        _after.ArrInstances[newName] = config;
        var endpoint = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(RadarrSearchReceipt.CanonicalEndpoint(config.URI))));
        var key = $"OTHER-ARR-SEARCH|{endpoint}|{command}|42";
        var accepted = new OtherArrSearchReceipt.Hold(Guid.NewGuid(), oldName, command, 42, AcceptedId: 7, SubmittedAt: 1234);
        var acceptedJson = JObject.Parse(JsonSerializer.Serialize(accepted));
        acceptedJson["AdditionalEvidence"] = "untouched";
        MaintenancePersistence.Write(_db, key, acceptedJson);

        var uncertain = new OtherArrSearchReceipt.Hold(Guid.NewGuid(), oldName, command, 43, SubmittedAt: 1234);
        var uncertainKey = $"OTHER-ARR-SEARCH|{endpoint}|{command}|43";
        MaintenancePersistence.Write(_db, uncertainKey, uncertain);
        var unrelatedKey = $"OTHER-ARR-SEARCH|{endpoint}|{command}|44";
        var unrelated = accepted with { MediaId = 44, Instance = prefix + "-other" };
        MaintenancePersistence.Write(_db, unrelatedKey, unrelated);
        var abandoned = new OtherArrSearchReceipt.Hold(Guid.NewGuid(), oldName, command, 45, Owner: "exited");
        var abandonedKey = $"OTHER-ARR-SEARCH|{endpoint}|{command}|45";
        MaintenancePersistence.Write(_db, abandonedKey, abandoned);
        var timed = abandoned with { Id = Guid.NewGuid(), MediaId = 46, SubmittedAt = 1234 };
        var timedKey = $"OTHER-ARR-SEARCH|{endpoint}|{command}|46";
        MaintenancePersistence.Write(_db, timedKey, timed);
        var foreign = abandoned with { Id = Guid.NewGuid(), MediaId = 47 };
        var foreignKey = $"OTHER-ARR-SEARCH|{new string('F', 64)}|{command}|47";
        MaintenancePersistence.Write(_db, foreignKey, foreign);
        var alias = abandoned with { Id = Guid.NewGuid(), Instance = prefix + "-other", MediaId = 48 };
        var aliasKey = $"OTHER-ARR-SEARCH|{endpoint}|{command}|48";
        MaintenancePersistence.Write(_db, aliasKey, alias);
        var malformedKey = $"OTHER-ARR-SEARCH|{endpoint}|{command}|49";
        MaintenancePersistence.Write(_db, malformedKey, new { Id = Guid.NewGuid(), Instance = oldName, Command = command, MediaId = 49, Owner = "exited", SubmittedAt = (long?)null, ReplacementAction = (string?)null });
        var malformed = (await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == malformedKey)).Data;
        var worker = Guid.NewGuid().ToString("N");
        using var workerLease = TorrentCommandProcessLease.OpenLease(_root, worker);
        var workerKey = $"OTHER-ARR-SEARCH|{endpoint}|{command}|50";
        var pendingWorker = new OtherArrSearchReceipt.Hold(Guid.NewGuid(), oldName, command, 50, Owner: worker);
        MaintenancePersistence.Write(_db, workerKey, pendingWorker);
        using var active = new SearchPredispatchLease.ActiveClaim();
        var activeKey = $"OTHER-ARR-SEARCH|{endpoint}|{command}|51";
        var pendingActive = new OtherArrSearchReceipt.Hold(active.Id, oldName, command, 51, Owner: SearchPredispatchLease.CurrentOwner);
        MaintenancePersistence.Write(_db, activeKey, pendingActive);
        var ownerlessKey = $"OTHER-ARR-SEARCH|{endpoint}|{command}|52";
        var ownerless = new OtherArrSearchReceipt.Hold(Guid.NewGuid(), oldName, command, 52);
        MaintenancePersistence.Write(_db, ownerlessKey, ownerless);

        var renames = new JObject { [oldName] = newName };
        if (interruptPublication)
        {
            Func<Task> save = () => InstanceRenamePersistence.SaveAsync(_before, _after, renames, _loader, _db,
                publish: () => throw new IOException("snapshot unavailable"));
            await save.Should().ThrowAsync<IOException>();
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        }
        else await InstanceRenamePersistence.SaveAsync(_before, _after, renames, _loader, _db);

        var storedJson = MaintenancePersistence.Read<JObject>(_db, key);
        acceptedJson["Instance"] = newName;
        JToken.DeepEquals(storedJson, acceptedJson).Should().BeTrue();
        async Task<OtherArrSearchReceipt.Hold?> ReadHold(string receiptKey) =>
            JsonSerializer.Deserialize<OtherArrSearchReceipt.Hold>(await _db.MaintenanceState.AsNoTracking()
                .Where(row => row.Key == receiptKey).Select(row => row.Data).SingleAsync());
        (await ReadHold(uncertainKey)).Should().Be(uncertain);
        (await ReadHold(unrelatedKey)).Should().Be(unrelated);
        (await ReadHold(abandonedKey)).Should().Be(abandoned with { Instance = newName });
        (await ReadHold(timedKey)).Should().Be(timed);
        (await ReadHold(foreignKey)).Should().Be(foreign);
        (await ReadHold(aliasKey)).Should().Be(alias);
        (await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == malformedKey)).Data.Should().Be(malformed);

        (await ReadHold(workerKey)).Should().Be(pendingWorker with { Instance = newName });
        (await ReadHold(activeKey)).Should().Be(pendingActive with { Instance = newName });
        (await ReadHold(ownerlessKey)).Should().Be(ownerless with { Instance = newName });
        foreach (var id in new[] { 50, 51, 52 })
        {
            Func<Task> held = () => OtherArrSearchReceipt.SubmitAsync(_db, newName, config, command, id,
                () => throw new InvalidOperationException("Unproven owner cannot post."), default);
            await held.Should().ThrowAsync<OtherArrSearchHeldException>();
        }
        workerLease.Dispose();
        (await TorrentCommandProcessLease.RecoverExitedFromDataDirectoryAsync(_db, _root, default)).Should().Be(1);
        (await SearchPredispatchLease.RecoverStartupPredispatchAsync(_db, ConfigPath, _root)).Should().Be(1);
        var recoveredPosts = 0;
        foreach (var id in new[] { 50, 52 })
        {
            (await OtherArrSearchReceipt.SubmitAsync(_db, newName, config, command, id, () =>
            {
                recoveredPosts++;
                return Task.FromResult(new RestSharp.RestResponse { IsSuccessStatusCode = true, StatusCode = System.Net.HttpStatusCode.OK, ResponseStatus = RestSharp.ResponseStatus.Completed, Content = """{"id":124}""" });
            }, default)).Should().BeTrue();
            (await OtherArrSearchReceipt.SubmitAsync(_db, newName, config, command, id,
                () => throw new InvalidOperationException("Accepted work must not be sent again."), default)).Should().BeTrue();
        }
        recoveredPosts.Should().Be(2);
        (await ReadHold(activeKey)).Should().Be(pendingActive with { Instance = newName });

        var resumed = await OtherArrSearchReceipt.SubmitAsync(_db, newName, config, command, 42,
            () => throw new InvalidOperationException("Accepted work must not be sent again."), default);
        resumed.Should().BeTrue();
        var posts = 0;
        (await OtherArrSearchReceipt.SubmitAsync(_db, newName, config, command, 45, () =>
        {
            posts++;
            return Task.FromResult(new RestSharp.RestResponse { IsSuccessStatusCode = true, StatusCode = System.Net.HttpStatusCode.OK, ResponseStatus = RestSharp.ResponseStatus.Completed, Content = """{"id":123}""" });
        }, default)).Should().BeTrue();
        posts.Should().Be(1);
        (await ReadHold(abandonedKey))!.Id.Should().NotBe(abandoned.Id);
    }

    [Fact]
    public async Task OtherArrRenameDoesNotMovePredispatchProofAcrossDifferentEndpoints()
    {
        const string oldName = "Lidarr-before", newName = "Lidarr-after";
        var original = new ArrInstanceConfig { Type = "lidarr", URI = "http://first.example.test" };
        _before.ArrInstances[oldName] = original;
        _after.ArrInstances[newName] = new() { Type = "lidarr", URI = "http://second.example.test" };
        var key = $"{OtherArrSearchReceipt.Prefix}{OtherArrSearchReceipt.EndpointHash(original)}|AlbumSearch|8";
        var receipt = new OtherArrSearchReceipt.Hold(Guid.NewGuid(), oldName, "AlbumSearch", 8, Owner: "exited");
        MaintenancePersistence.Write(_db, key, receipt);
        await InstanceRenamePersistence.SaveAsync(_before, _after, new JObject { [oldName] = newName }, _loader, _db);
        var after = JsonSerializer.Deserialize<OtherArrSearchReceipt.Hold>((await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data);
        after.Should().Be(receipt);
    }

    [Theory]
    [InlineData("same endpoint")]
    [InlineData("restart")]
    [InlineData("different endpoint")]
    [InlineData("collision")]
    public async Task RadarrRenamePreservesEndpointAndCommandEvidence(string scenario)
    {
        const string oldName = "Radarr-before", newName = "Radarr-after", foreignName = "Radarr-other";
        using var listener = LoopbackHttpListener.Start(out var port);
        var config = new ArrInstanceConfig { Type = "radarr", URI = $"http://127.0.0.1:{port}/path" };
        _before.ArrInstances[oldName] = config;
        _after.ArrInstances[newName] = new()
        {
            Type = "radarr",
            URI = scenario == "different endpoint" ? $"http://127.0.0.1:{port}/different" : config.URI + "/"
        };
        var endpoint = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(RadarrSearchReceipt.CanonicalEndpoint(config.URI))));
        string Key(string instance, int id, string hash) => MaintenancePersistence.Key(instance, $"V2-{hash}:{id}", "radarr-search");
        var oldKey = Key(oldName, 42, endpoint);
        var newKey = Key(newName, 42, endpoint);
        var unknownOld = Key(oldName, 43, endpoint);
        var unknownNew = Key(newName, 43, endpoint);
        var otherEndpoint = Key(oldName, 42, new string('A', 64));
        var unrelated = Key(foreignName, 42, endpoint);
        var unverifiedLegacy = MaintenancePersistence.Key(oldName, "old-unverified-hash:45", "radarr-search");
        const string replacement = "replacement-observation";
        var accepted = new { Marker = $"Torrentarr/{Guid.NewGuid():N}", AcceptedId = 7, SubmittedAt = 1234, ReplacementAction = replacement };
        MaintenancePersistence.Write(_db, oldKey, accepted);
        MaintenancePersistence.Write(_db, unknownOld, new { Marker = $"Torrentarr/{Guid.NewGuid():N}" });
        MaintenancePersistence.Write(_db, otherEndpoint, accepted);
        MaintenancePersistence.Write(_db, unrelated, accepted);
        MaintenancePersistence.Write(_db, unverifiedLegacy, accepted);
        if (scenario == "collision") MaintenancePersistence.Write(_db, newKey, new { Marker = $"Torrentarr/{Guid.NewGuid():N}", AcceptedId = 999 });
        var before = await _db.MaintenanceState.AsNoTracking().ToDictionaryAsync(row => row.Key, row => row.Data);

        var renames = new JObject { [oldName] = newName };
        if (scenario == "collision")
        {
            var originalToml = File.ReadAllText(ConfigPath);
            Func<Task> save = () => InstanceRenamePersistence.SaveAsync(_before, _after, renames, _loader, _db);
            await save.Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
            File.ReadAllText(ConfigPath).Should().Be(originalToml);
            File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
        }
        else if (scenario == "restart")
        {
            Func<Task> save = () => InstanceRenamePersistence.SaveAsync(_before, _after, renames, _loader, _db,
                publish: () => throw new IOException("snapshot unavailable"));
            await save.Should().ThrowAsync<IOException>();
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
            await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        }
        else await InstanceRenamePersistence.SaveAsync(_before, _after, renames, _loader, _db);

        var after = await _db.MaintenanceState.AsNoTracking().ToDictionaryAsync(row => row.Key, row => row.Data);
        if (scenario is "collision" or "different endpoint")
        {
            after.Should().BeEquivalentTo(before);
            return;
        }

        after.Should().NotContainKey(oldKey).And.NotContainKey(unknownOld);
        after[newKey].Should().Be(before[oldKey]);
        after[unknownNew].Should().Be(before[unknownOld]);
        after[otherEndpoint].Should().Be(before[otherEndpoint]);
        after[unrelated].Should().Be(before[unrelated]);
        after[unverifiedLegacy].Should().Be(before[unverifiedLegacy]);
        (await RadarrSearchReceipt.ListOfflineAsync(_db)).Should().ContainSingle()
            .Which.Should().Match<RadarrSearchReceipt.Hold>(hold => hold.Instance == newName.ToUpperInvariant() && hold.MovieId == 43);

        using var recovery = new SonarrSearchHolds.RetryCompletion(replacement);
        var client = new Torrentarr.Infrastructure.ApiClients.Arr.RadarrClient(config.URI, "fixture");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var request = listener.GetContextAsync();
        (await RadarrSearchReceipt.SubmitAsync(_db, newName, config, client, 42, timeout.Token)).Should().BeTrue();
        request.IsCompleted.Should().BeFalse("locally recorded acceptance needs no network request or POST");
    }

    [Fact]
    public async Task ArrRename_ReachesEveryMappedTable()
    {
        _before.ArrInstances["Radarr-before"] = new();
        _after.ArrInstances["Radarr-after"] = new();
        foreach (var type in _db.Model.GetEntityTypes().Where(t => t.FindProperty("ArrInstance") != null))
        {
            var entity = Activator.CreateInstance(type.ClrType)!;
            type.ClrType.GetProperty("ArrInstance")!.SetValue(entity, "Radarr-before");
            _db.Add(entity);
        }
        _db.SearchActivity.Add(new() { Category = "Radarr-before", Summary = "Last search", Timestamp = "2026-10-15T10:00:00Z" });
        _db.SearchActivity.Add(new() { Category = "other", Summary = "Other search" });
        await _db.SaveChangesAsync();
        var key = MaintenancePersistence.Key("qBit-before", "abc", "import-plan");
        MaintenancePersistence.Write(_db, key, new ImportPlanReceipt { Instance = "Radarr-before", Server = "original-server" });
        var requestEvidence = new RequestProviderEvidence("policy", false,
            new RequestProviderEvidence.Source("ombi", [new(123)]), null);
        MaintenancePersistence.Write(_db, RequestProviderEvidence.Key("Radarr-before"), requestEvidence);
        var renames = new JObject { ["Radarr-before"] = "Radarr-after" };
        await InstanceRenamePersistence.SaveAsync(_before, _after, renames, _loader, _db);
        var oldRequestKey = RequestProviderEvidence.Key("Radarr-before");
        var newRequestKey = RequestProviderEvidence.Key("Radarr-after");
        (await _db.MaintenanceState.AnyAsync(row => row.Key == oldRequestKey)).Should().BeFalse();
        var migrated = await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == newRequestKey);
        JsonSerializer.Deserialize<RequestProviderEvidence>(migrated.Data)!.Ombi!.Items.Should().ContainSingle()
            .Which.Id.Should().Be(123);
        var plan = MaintenancePersistence.Read<ImportPlanReceipt>(_db, key);
        plan.Instance.Should().Be("Radarr-after");
        plan.Server.Should().Be("original-server");
        await _db.Database.OpenConnectionAsync();
        foreach (var type in _db.Model.GetEntityTypes().Where(t => t.FindProperty("ArrInstance") != null))
        {
            using var command = _db.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {type.GetTableName()} WHERE arrinstance='Radarr-after'";
            Convert.ToInt64(await command.ExecuteScalarAsync()).Should().Be(1, type.GetTableName());
        }
        var activity = await _db.SearchActivity.AsNoTracking().SingleAsync(a => a.Category == "Radarr-after");
        activity.Summary.Should().Be("Last search");
        activity.Timestamp.Should().Be("2026-10-15T10:00:00Z");
        (await _db.SearchActivity.AsNoTracking().SingleAsync(a => a.Category == "other")).Summary.Should().Be("Other search");
        (await _db.SearchActivity.AnyAsync(a => a.Category == "Radarr-before")).Should().BeFalse();
    }


    [Theory]
    [InlineData("qBit-after")]
    [InlineData("QBIT-AFTER")]
    public async Task DestinationState_RejectsWithoutChangingConfigOrRows(string destination)
    {
        _db.TorrentLibrary.Add(new() { Hash = "different", QbitInstance = destination });
        await _db.SaveChangesAsync();
        var original = File.ReadAllText(ConfigPath);
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db))
            .Should().ThrowAsync<ArgumentException>();
        File.ReadAllText(ConfigPath).Should().Be(original);
        (await _db.TorrentLibrary.SingleAsync(t => t.Id == 1)).QbitInstance.Should().Be("qBit-before");
    }

    [Theory]
    [InlineData(false, "QBIT-AFTER")]
    [InlineData(true, "QBIT-BEFORE")]
    public async Task TimerStateMovesOnlyOnSameEndpointRenames(bool changedEndpoint, string expectedOwner)
    {
        if (changedEndpoint) _after.TorrentClients["qBit-after"].Host = "different";
        _db.TorrentTimers.Add(new()
        {
            Client = "QBIT-BEFORE",
            Hash = "ABC",
            AddedOn = 1,
            Kind = "upload",
            ObservedAtUtc = 100,
            StartedAtUtc = 100,
            ExpiresAtUtc = 200,
            Evidence = "fixture"
        });
        _db.TorrentTimers.Add(new()
        {
            Client = "OTHER",
            Hash = "ABC",
            AddedOn = 1,
            Kind = "upload",
            ObservedAtUtc = 120,
            StartedAtUtc = 120,
            ExpiresAtUtc = 300,
            Evidence = "other"
        });
        await _db.SaveChangesAsync();

        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);

        var timer = await _db.TorrentTimers.AsNoTracking().SingleAsync(t => t.Evidence == "fixture");
        (timer.Client, timer.StartedAtUtc, timer.ExpiresAtUtc).Should().Be((expectedOwner, 100L, 200L));
        (await _db.TorrentTimers.AsNoTracking().SingleAsync(t => t.Client == "OTHER")).ExpiresAtUtc.Should().Be(300);
    }

    [Fact]
    public async Task Rename_ReconcilesPendingInterruptionBeforeMovingAdditionalTimer()
    {
        var torrent = new TorrentInfo { ClientInstanceId = "qBit-before", Hash = "abc", Category = "movies", AddedOn = 1 };
        Assert.NotNull(PersistedTorrentTimers.Observe(_db, torrent, PersistedTorrentTimers.MetadataObservation, "fixture", 100, 100, 60));
        PendingAdditionalStallReset.Record(_db, torrent.ClientInstanceId, 120, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.Single(Directory.GetFiles(_root, "*.pending", SearchOption.AllDirectories));
        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);
        var timer = await _db.TorrentTimers.AsNoTracking().SingleAsync();
        (timer.Client, timer.StartedAtUtc, timer.ExpiresAtUtc, timer.ObservedAtUtc)
            .Should().Be(("QBIT-AFTER", 0L, 0L, 120L));
        Assert.Empty(Directory.GetFiles(_root, "*.pending", SearchOption.AllDirectories));
        torrent.ClientInstanceId = "qBit-after";
        Assert.Null(PersistedTorrentTimers.Observe(_db, torrent, PersistedTorrentTimers.MetadataObservation, "fixture", 119, 100, 60));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimerRenameCollisionOrWriteFailureLeavesTheOriginalConfigAndTimers(bool collision)
    {
        var original = File.ReadAllText(ConfigPath);
        _db.TorrentTimers.Add(new()
        {
            Client = "QBIT-BEFORE",
            Hash = "ABC",
            AddedOn = 1,
            Kind = "upload",
            ObservedAtUtc = 100,
            StartedAtUtc = 100,
            ExpiresAtUtc = 200,
            Evidence = "fixture"
        });
        if (collision)
            _db.TorrentTimers.Add(new() { Client = "QBIT-AFTER", Hash = "ABC", AddedOn = 1, Kind = "upload" });
        else
            await _db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER reject_timer_move BEFORE UPDATE ON torrentarr_timers
                BEGIN SELECT RAISE(ABORT, 'fixture timer move failure'); END;
                """);
        await _db.SaveChangesAsync();

        Func<Task> rename = () => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);
        if (collision) await rename.Should().ThrowAsync<ArgumentException>();
        else await rename.Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();

        File.ReadAllText(ConfigPath).Should().Be(original);
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Id == 1)).QbitInstance.Should().Be("qBit-before");
        (await _db.TorrentTimers.AsNoTracking().SingleAsync(t => t.Evidence == "fixture")).Client.Should().Be("QBIT-BEFORE");
    }

    [Fact]
    public void CanonicalDestinationCollision_IsRejected()
    {
        _before.TorrentClients["QBIT-AFTER"] = new();
        FluentActions.Invoking(() => InstanceRenamePersistence.Validate(_before, _after, _renames)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("case")]
    [InlineData("cycle")]
    [InlineData("duplicate")]
    [InlineData("retained")]
    public void InvalidRenameMap_IsRejected(string scenario)
    {
        var map = scenario switch
        {
            "case" => new JObject { ["qBit-before"] = "QBIT-BEFORE" },
            "cycle" => new JObject { ["qBit-before"] = "qBit-after", ["qBit-after"] = "qBit-before" },
            "duplicate" => new JObject { ["qBit-before"] = "qBit-after", ["qBit-other"] = "QBIT-AFTER" },
            _ => _renames
        };
        if (scenario == "retained") _after.TorrentClients["qBit-before"] = new();
        FluentActions.Invoking(() => InstanceRenamePersistence.Validate(_before, _after, map)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ArrIdentityRenameRejectsExistingDestinationAliasOrSourceRemnant(bool destinationExists)
    {
        var before = new TorrentarrConfig();
        before.ArrInstances["Radarr-source"] = new() { Type = "radarr" };
        if (destinationExists) before.ArrInstances["radarr-destination"] = new() { Type = "radarr" };
        var after = new TorrentarrConfig();
        after.ArrInstances["Radarr-destination"] = new() { Type = "radarr" };
        if (!destinationExists) after.ArrInstances["radarr-source"] = new() { Type = "radarr" };
        var map = new JObject { ["Radarr-source"] = "Radarr-destination" };
        FluentActions.Invoking(() => InstanceRenamePersistence.Validate(before, after, map)).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PersistedRenameRejectsAmbiguousClientAndArrIdentity(bool sameSource)
    {
        var before = new TorrentarrConfig();
        before.TorrentClients["Radarr-source"] = new();
        var arrName = sameSource ? "radarr-source" : "radarr-destination";
        before.ArrInstances[arrName] = new() { Type = "radarr" };
        var after = new TorrentarrConfig();
        after.TorrentClients["Radarr-destination"] = new();
        after.ArrInstances[arrName] = new() { Type = "radarr" };
        FluentActions.Invoking(() => InstanceRenamePersistence.Validate(before, after,
            new JObject { ["Radarr-source"] = "Radarr-destination" }))
            .Should().Throw<ArgumentException>().WithMessage("*ambiguous*Arr and torrent client IDs*");
    }

    [Fact]
    public async Task MultipleIndependentRenames_MigrateTogether()
    {
        _before.TorrentClients["qBit-second"] = new() { Host = "second" };
        _after.TorrentClients["qBit-new"] = new() { Host = "second" };
        _renames["qBit-second"] = "qBit-new";
        _db.TorrentLibrary.Add(new() { Hash = "second", QbitInstance = "qBit-second" });
        await _db.SaveChangesAsync();
        await InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db);
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Hash == "second")).QbitInstance.Should().Be("qBit-new");
    }

    [Fact]
    public async Task DatabaseFailure_RollsBackDirectoriesAndConfig()
    {
        var recycle = Path.Combine(_root, "recycle");
        _before.TorrentClients["qBit-before"].Maintenance.RecycleBin.Path = recycle;
        _after.TorrentClients["qBit-after"].Maintenance.RecycleBin.Path = recycle;
        Directory.CreateDirectory(Path.Combine(recycle, "qBit-before"));
        File.WriteAllText(Path.Combine(recycle, "qBit-before", "retained"), "data");
        await _db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_rename BEFORE UPDATE ON torrentlibrary BEGIN SELECT RAISE(ABORT, 'rejected'); END;");
        var original = File.ReadAllText(ConfigPath);
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db))
            .Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
        File.ReadAllText(ConfigPath).Should().Be(original);
        File.ReadAllText(Path.Combine(recycle, "qBit-before", "retained")).Should().Be("data");
        Directory.Exists(Path.Combine(recycle, "qBit-after")).Should().BeFalse();
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [SkippableFact]
    public async Task RecycleSymlinkAncestor_IsStillRejected()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating symlinks requires Windows privileges.");
        var target = Path.Combine(_root, "real-recycle");
        Directory.CreateDirectory(Path.Combine(target, "qBit-before"));
        var link = Path.Combine(_root, "linked-recycle");
        Directory.CreateSymbolicLink(link, target);
        _before.TorrentClients["qBit-before"].Maintenance.RecycleBin.Path = link;
        _after.TorrentClients["qBit-after"].Maintenance.RecycleBin.Path = link;
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db))
            .Should().ThrowAsync<IOException>().WithMessage("*symlink*");
        Directory.Exists(Path.Combine(target, "qBit-before")).Should().BeTrue();
        Directory.Exists(Path.Combine(target, "qBit-after")).Should().BeFalse();
    }

    [SkippableFact]
    public void AtomicConfigWrite_CreatesPrivateFilesAndPreservesExistingMode()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.If(true, "Unix file permissions only.");
            return;
        }
        File.GetUnixFileMode(ConfigPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(ConfigPath, mode);
        _loader.SaveConfig(_after);
        File.GetUnixFileMode(ConfigPath).Should().Be(mode);
    }

    [Fact]
    public async Task SuspensionFailure_PrecedesAllPersistenceChanges()
    {
        var original = File.ReadAllText(ConfigPath);
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db,
            suspend: () => throw new TimeoutException("worker did not stop"))).Should().ThrowAsync<TimeoutException>();
        File.ReadAllText(ConfigPath).Should().Be(original);
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
        _db.TorrentLibrary.Single(t => t.Id == 1).QbitInstance.Should().Be("qBit-before");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedRenameCannotReplayUnverifiedRecycleDirectory(bool published)
    {
        var recycle = Path.Combine(_root, "recycle");
        _before.TorrentClients["qBit-before"].Maintenance.RecycleBin.Path = recycle;
        _after.TorrentClients["qBit-after"].Maintenance.RecycleBin.Path = recycle;
        _loader.SaveConfig(_before);
        var oldDigest = Digest();
        _loader.SaveConfig(_after);
        var newDigest = Digest();
        if (!published) _loader.SaveConfig(_before);
        var unrelated = Path.Combine(_root, "unrelated");
        var destination = Path.Combine(recycle, "qBit-after");
        var existing = published ? unrelated : destination;
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "sentinel"), "keep");
        WriteJournal(new(oldDigest, newDigest, [new("torrentlibrary", "qbitinstance", "qBit-before", "qBit-after", [1])],
            [new(unrelated, destination)]));
        await FluentActions.Awaiting(() => InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath)).Should().ThrowAsync<IOException>();
        File.ReadAllText(Path.Combine(existing, "sentinel")).Should().Be("keep");
        Directory.Exists(published ? destination : unrelated).Should().BeFalse();
        File.Exists(ConfigPath + ".rename.json").Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InterruptedRename_RecoversIdempotently(bool published, bool committed)
    {
        var recycle = Path.Combine(_root, "recycle");
        _before.TorrentClients["qBit-before"].Maintenance.RecycleBin.Path = recycle;
        _after.TorrentClients["qBit-after"].Maintenance.RecycleBin.Path = recycle;
        _loader.SaveConfig(_before);
        var oldDigest = Digest();
        _loader.SaveConfig(_after);
        var newDigest = Digest();
        if (!published) _loader.SaveConfig(_before);
        if (committed) await _db.Database.ExecuteSqlRawAsync("UPDATE torrentlibrary SET qbitinstance='qBit-after' WHERE id=1");
        var oldDirectory = Path.Combine(recycle, "qBit-before"); var newDirectory = Path.Combine(recycle, "qBit-after");
        Directory.CreateDirectory(newDirectory); File.WriteAllText(Path.Combine(newDirectory, "file"), "data");
        WriteJournal(new(oldDigest, newDigest, [new("torrentlibrary", "qbitinstance", "qBit-before", "qBit-after", [1])],
            [new(oldDirectory, newDirectory)]));
        await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Id == 1)).QbitInstance.Should().Be(published ? "qBit-after" : "qBit-before");
        File.ReadAllText(Path.Combine(published ? newDirectory : oldDirectory, "file")).Should().Be("data");
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
        using var exclusive = new FileStream(DbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SearchActivity_RecoversInterruptedRename(bool published, bool committed)
    {
        _db.SearchActivity.Add(new() { Category = committed ? "Radarr-after" : "Radarr-before", Summary = "summary", Timestamp = "timestamp" });
        await _db.SaveChangesAsync();
        using var command = _db.Database.GetDbConnection().CreateCommand();
        await _db.Database.OpenConnectionAsync();
        command.CommandText = "SELECT rowid FROM searchactivity";
        var rowid = Convert.ToInt64(await command.ExecuteScalarAsync());
        var oldDigest = Digest();
        _loader.SaveConfig(_after);
        var newDigest = Digest();
        if (!published) _loader.SaveConfig(_before);
        WriteJournal(new(oldDigest, newDigest, [new("searchactivity", "category", "Radarr-before", "Radarr-after", [rowid])], []));
        await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        await InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath);
        var activity = await _db.SearchActivity.AsNoTracking().SingleAsync();
        activity.Category.Should().Be(published ? "Radarr-after" : "Radarr-before");
        activity.Summary.Should().Be("summary"); activity.Timestamp.Should().Be("timestamp");
    }

    [Fact]
    public async Task SearchActivityUpdateFailure_RollsBackAllArrState()
    {
        _before.ArrInstances["Radarr-before"] = new(); _after.ArrInstances["Radarr-after"] = new();
        _db.SearchActivity.Add(new() { Category = "Radarr-before", Summary = "retained" });
        await _db.SaveChangesAsync();
        await _db.Database.ExecuteSqlRawAsync("UPDATE torrentlibrary SET arrinstance='Radarr-before' WHERE id=1");
        await _db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_activity BEFORE UPDATE ON searchactivity BEGIN SELECT RAISE(ABORT, 'rejected'); END;");
        var original = File.ReadAllText(ConfigPath);
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after,
            new JObject { ["Radarr-before"] = "Radarr-after" }, _loader, _db)).Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
        (await _db.SearchActivity.AsNoTracking().SingleAsync()).Category.Should().Be("Radarr-before");
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Id == 1)).ArrInstance.Should().Be("Radarr-before");
        File.ReadAllText(ConfigPath).Should().Be(original);
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Fact]
    public async Task SearchActivityDestinationCollision_RejectsWithoutChangingConfig()
    {
        _before.ArrInstances["Radarr-before"] = new(); _after.ArrInstances["Radarr-after"] = new();
        _db.SearchActivity.Add(new() { Category = "RADARR-AFTER", Summary = "retained" });
        await _db.SaveChangesAsync();
        var original = File.ReadAllText(ConfigPath);
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after,
            new JObject { ["Radarr-before"] = "Radarr-after" }, _loader, _db)).Should().ThrowAsync<ArgumentException>();
        File.ReadAllText(ConfigPath).Should().Be(original);
        (await _db.SearchActivity.AsNoTracking().SingleAsync()).Summary.Should().Be("retained");
    }

    [Fact]
    public async Task UnexpectedConfig_BlocksRecoveryAndFurtherWrites()
    {
        var digest = Digest();
        WriteJournal(new(digest, "new", [], []));
        File.AppendAllText(ConfigPath, "\n# external change\n");
        await FluentActions.Awaiting(() => InstanceRenamePersistence.RecoverAsync(ConfigPath, DbPath))
            .Should().ThrowAsync<InvalidOperationException>();
        FluentActions.Invoking(() => _loader.SaveConfig(_after)).Should().Throw<ConfigurationBusyException>();
        File.Exists(ConfigPath + ".rename.json").Should().BeTrue();
    }

    [Fact]
    public void ConcurrentRead_PreventsMutation_AndNestedMutationIsSafe()
    {
        using (ConfigMutationGuard.EnterProcessing(ConfigPath))
            FluentActions.Invoking(() => ConfigMutationGuard.EnterMutation(ConfigPath)).Should().Throw<ConfigurationBusyException>();
        using (ConfigMutationGuard.EnterMutation(ConfigPath))
        {
            _loader.SaveConfig(_before);
            using var read = ConfigMutationGuard.EnterProcessing(ConfigPath);
        }
        _loader.SaveConfig(_after);
    }

    [Fact]
    public void ExternalProcessingLease_AllowsPublicationButPreventsRename()
    {
        using var external = new FileStream(ConfigPath + ".write-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        _loader.SaveConfig(_after);
        FluentActions.Invoking(() => ConfigMutationGuard.EnterMutation(ConfigPath)).Should().Throw<ConfigurationBusyException>();
    }

    [Fact]
    public void ActiveWriter_PreventsProcessingInAnotherExecutionContext()
    {
        ConfigMutationGuard.EnableProcessCoordination(ConfigPath);
        using var external = new FileStream(ConfigPath + ".write-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        FluentActions.Invoking(() => ConfigMutationGuard.EnterProcessing(ConfigPath)).Should().Throw<ConfigurationBusyException>();
    }

    [Theory]
    [InlineData("qBit-bad/path")]
    [InlineData("qBit-bad\n[Settings]")]
    public void UnsafeRenameDestination_IsRejected(string destination)
    {
        var map = new JObject { ["qBit-before"] = destination };
        FluentActions.Invoking(() => InstanceRenamePersistence.Validate(_before, _after, map)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task RunningHost_BlocksStandaloneRenameAndDuplicateHost()
    {
        using var ownership = HostConfigLease.Acquire(ConfigPath);
        FluentActions.Invoking(() => HostConfigLease.Acquire(ConfigPath)).Should().Throw<ConfigurationBusyException>();
        FluentActions.Invoking(() => HostConfigLease.Acquire(Path.Combine(_root, "other.toml"))).Should().Throw<ConfigurationBusyException>();
        await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db))
            .Should().ThrowAsync<ConfigurationBusyException>();
        _db.TorrentLibrary.Single(t => t.Id == 1).QbitInstance.Should().Be("qBit-before");
    }

    [Fact]
    public async Task Recovery_RejectsADifferentDatabasePath()
    {
        WriteJournal(new(Digest(), "new", [], []));
        await FluentActions.Awaiting(() => InstanceRenamePersistence.RecoverAsync(ConfigPath, Path.Combine(_root, "different.db")))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*database path*");
        File.Exists(ConfigPath + ".rename.json").Should().BeTrue();
    }

    [SkippableFact]
    public async Task ConfigWriteFailure_LeavesOldConfigAndDatabaseIntact()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip.If(true, "Requires Linux filesystem permissions.");
            return;
        }
        Skip.If(Environment.UserName == "root", "Requires Linux filesystem permissions.");
        var original = File.ReadAllText(ConfigPath);
        var mode = File.GetUnixFileMode(_root);
        try
        {
            await FluentActions.Awaiting(() => InstanceRenamePersistence.SaveAsync(_before, _after, _renames, _loader, _db,
                suspend: () =>
                {
                    if (OperatingSystem.IsLinux())
                        File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    return Task.CompletedTask;
                }))
                .Should().ThrowAsync<UnauthorizedAccessException>();
        }
        finally { File.SetUnixFileMode(_root, mode); }
        File.ReadAllText(ConfigPath).Should().Be(original);
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Id == 1)).QbitInstance.Should().Be("qBit-before");
        File.Exists(ConfigPath + ".rename.json").Should().BeFalse();
    }

    private string Digest() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(ConfigPath)));
    private void WriteJournal(InstanceRenamePersistence.Journal journal)
        => File.WriteAllText(ConfigPath + ".rename.json", JsonSerializer.Serialize(journal with { DatabasePath = DbPath }));
    public void Dispose() { _db.Dispose(); Directory.Delete(_root, true); }
}

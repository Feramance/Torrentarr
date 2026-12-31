using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TorrentLibraryIdentityTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly TorrentarrDbContext _db;
    private readonly TorrentarrConfig _config = new();
    private readonly Mock<ITorrentClientRegistry> _registry = new();
    private readonly Mock<ITorrentClient> _client = new();
    private readonly Mock<IArrImportService> _imports = new();
    private readonly Mock<IOperationalIssueReporter> _issues = new();
    private readonly TorrentCacheService _cache = new(NullLogger<TorrentCacheService>.Instance);
    private readonly TorrentInfo _torrent = new()
    {
        Hash = "fixture-hash",
        ClientInstanceId = "qBit",
        Category = "movies",
        EndpointBinding = new string('A', 64),
        AddedOn = 1,
        CompletionOn = 2,
        State = "uploading",
        Progress = 1,
        AmountLeft = 0,
        ContentPath = "/downloads/movie.mkv",
        SavePath = "/downloads"
    };

    public TorrentLibraryIdentityTests()
    {
        _connection.Open(); _db = Open(); _db.Database.EnsureCreated();
        _config.TorrentClients["qBit"] = new() { Host = "fixture" };
        _config.Settings.Tagless = true;
        _config.ArrInstances["Radarr"] = new() { Type = "radarr", Category = "movies", URI = "http://arr.test", APIKey = "fixture", Torrent = new() { AutoDelete = false } };
        _registry.Setup(r => r.GetClient("qBit")).Returns(_client.Object);
        _registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["qBit"] = _client.Object });
        _client.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(_torrent);
        _client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([_torrent]);
    }

    private TorrentarrDbContext Open() => new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(_connection)
        .ConfigureWarnings(w => w.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning)).Options);
    private TorrentProcessor Processor() => new(NullLogger<TorrentProcessor>.Instance, _registry.Object, _db, _config, _cache, _imports.Object, issues: _issues.Object);
    private TorrentLibrary AddRow(bool bound = true)
    {
        var row = new TorrentLibrary
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            Category = "movies",
            ArrInstance = "Radarr",
            TorrentAddedOn = _torrent.AddedOn,
            Imported = true,
            AllowedSeeding = true,
            AllowedStalled = true,
            ImportSubmittedAt = 3,
            AutoDeletePendingAddedOn = 1
        };
        if (bound) TorrentLibraryIdentity.Bind(row, _torrent, _config);
        _db.TorrentLibrary.Add(row); _db.SaveChanges(); return row;
    }

    [Fact]
    public void BoundedLibraryIdentityLookupRejectsEveryAmbiguousMatch()
    {
        TorrentLibraryIdentity.UniqueRows(_db, _torrent.Hash, _torrent.ClientInstanceId).Should().BeEmpty();
        var original = AddRow();
        TorrentLibraryIdentity.UniqueRows(_db, _torrent.Hash, _torrent.ClientInstanceId).Single().Id.Should().Be(original.Id);
        _db.TorrentLibrary.AddRange(
            new TorrentLibrary { Hash = _torrent.Hash.ToUpperInvariant(), QbitInstance = _torrent.ClientInstanceId },
            new TorrentLibrary { Hash = _torrent.Hash, QbitInstance = _torrent.ClientInstanceId.ToUpperInvariant() });
        _db.SaveChanges();
        Action inspect = () => _ = TorrentLibraryIdentity.UniqueRows(_db, _torrent.Hash, _torrent.ClientInstanceId);
        inspect.Should().Throw<IOException>().WithMessage("*Ambiguous*");
        _db.TorrentLibrary.Count().Should().Be(3);
    }

    [Fact]
    public void NativeIncarnationRemainsAddressableWhenProcessingRouteChanges()
    {
        var row = AddRow();
        _torrent.Category = "movies-2";
        _config.ArrInstances["Radarr"].Category = "movies-2";
        _config.ArrInstances["Radarr"].URI = "http://replacement.test";
        TorrentLibraryIdentity.BoundRows(_db, _torrent, _config).Should().BeEmpty();
        TorrentLibraryIdentity.IncarnationRows(_db, _torrent).Single().Id.Should().Be(row.Id);

        _torrent.AddedOn++;
        TorrentLibraryIdentity.IncarnationRows(_db, _torrent).Should().BeEmpty();
        _torrent.AddedOn--;
        _torrent.EndpointBinding = new string('B', 64);
        TorrentLibraryIdentity.IncarnationRows(_db, _torrent).Should().BeEmpty();
    }

    [Fact]
    public void IndependentArrReceiptCannotClearAnotherIntegrationsPendingImport()
    {
        var firstServer = new string('C', 64);
        var secondServer = new string('D', 64);
        ImportPlanReceipt Receipt(string server, string state) => new()
        {
            Hash = _torrent.Hash,
            Client = _torrent.ClientInstanceId,
            ClientEndpointBinding = _torrent.EndpointBinding,
            Instance = server == firstServer ? "Radarr" : "Radarr-Second",
            Server = server,
            Type = "radarr",
            AddedOn = _torrent.AddedOn,
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath,
            NativePathKeys = true,
            State = state,
            Files = [new()
            {
                State = state, SubmittedAt = 3, Source = _torrent.ContentPath, Path = _torrent.ContentPath,
                NativeOwnedPath = _torrent.ContentPath, OwnedPath = _torrent.ContentPath, MediaIds = [1]
            }]
        };
        var firstKey = ImportReceiptScope.Key(_torrent, firstServer, "radarr", "import-plan");
        var secondKey = ImportReceiptScope.Key(_torrent, secondServer, "radarr", "import-plan");
        firstKey.Should().NotBe(secondKey);
        MaintenancePersistence.Write(_db, firstKey, Receipt(firstServer, "confirmed"));
        ImportPlanReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeFalse();
        MaintenancePersistence.Write(_db, secondKey, Receipt(secondServer, "pending"));
        ImportReceiptScope.Rows(_db, _torrent, "import-plan").Count().Should().Be(2);
        ImportPlanReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();

        // Another record on a different native client must not inherit these holds.
        _torrent.ClientInstanceId = "qBit-2";
        ImportPlanReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScopedImportMigrationPreservesExactEvidenceAndDoesNotOverwriteConflictingRows(bool conflict)
    {
        var server = new string('C', 64);
        var plan = new ImportPlanReceipt
        {
            Hash = _torrent.Hash,
            Client = _torrent.ClientInstanceId,
            ClientEndpointBinding = _torrent.EndpointBinding,
            Instance = "Radarr",
            Server = server,
            Type = "radarr",
            AddedOn = _torrent.AddedOn,
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath,
            State = "blocked",
            NativePathKeys = true
        };
        var legacy = ImportPlanReceipt.Key(_torrent);
        var scoped = ImportReceiptScope.Key(_torrent, server, "radarr", "import-plan");
        MaintenancePersistence.Write(_db, legacy, plan);
        var original = MaintenancePersistence.ReadRaw(_db, legacy);
        if (conflict) MaintenancePersistence.Write(_db, scoped, new { ConflictingEvidence = true });
        var beforeScoped = MaintenancePersistence.ReadRaw(_db, scoped);
        ImportReceiptScope.MigrateHistoricalKeys(_db);
        ImportReceiptScope.MigrateHistoricalKeys(_db);
        MaintenancePersistence.ReadRaw(_db, scoped).Should().Be(conflict ? beforeScoped : original);
        MaintenancePersistence.ReadRaw(_db, legacy).Should().Be(conflict ? original : null);
    }

    [Fact]
    public void ScopedImportMigrationRetiresOnlyByteIdenticalDuplicateEvidence()
    {
        var arr = _config.ArrInstances["Radarr"];
        var plan = new ImportPlanReceipt
        {
            Hash = _torrent.Hash,
            Client = _torrent.ClientInstanceId,
            ClientEndpointBinding = _torrent.EndpointBinding,
            Instance = "Radarr",
            Server = ArrActivityTracking.ServerKey(arr),
            Type = "radarr",
            AddedOn = _torrent.AddedOn,
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath,
            State = "blocked",
            NativePathKeys = true
        };
        var historical = ImportPlanReceipt.Key(_torrent);
        var scoped = ImportReceiptScope.Key(_torrent, plan.Server, "radarr", "import-plan");
        MaintenancePersistence.Write(_db, historical, plan);
        MaintenancePersistence.Write(_db, scoped, plan);
        var exact = MaintenancePersistence.ReadRaw(_db, scoped);
        ImportReceiptScope.MigrateHistoricalKeys(_db);
        MaintenancePersistence.ReadRaw(_db, historical).Should().BeNull();
        MaintenancePersistence.ReadRaw(_db, scoped).Should().Be(exact);
        plan.CheckedAt++;
        MaintenancePersistence.Write(_db, historical, plan);
        ImportReceiptScope.HasConflictingLegacyScope(_db, _torrent, arr, "import-plan").Should().BeTrue();
        ImportReceiptScope.MigrateHistoricalKeys(_db);
        MaintenancePersistence.ReadRaw(_db, historical).Should().NotBeNull();
        MaintenancePersistence.ReadRaw(_db, scoped).Should().Be(exact);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContradictoryConfirmedLegacyAndScopedReceiptsCannotAuthorizeOrdinaryRemoval(bool rescue)
    {
        var server = ArrActivityTracking.ServerKey(_config.ArrInstances["Radarr"]);
        var kind = rescue ? "import-rescue" : "import-plan";
        var legacy = MaintenancePersistence.Key(_torrent.ClientInstanceId, _torrent.Hash, kind);
        var scoped = ImportReceiptScope.Key(_torrent, server, "radarr", kind);
        void Write(string key, int media)
        {
            if (rescue)
                MaintenancePersistence.Write(_db, key, new ImportRescueReceipt
                {
                    AddedOn = _torrent.AddedOn,
                    ClientEndpointBinding = _torrent.EndpointBinding,
                    Server = server,
                    OwnerCategory = "MOVIES",
                    MovieId = media,
                    Path = _torrent.ContentPath,
                    ContentPath = _torrent.ContentPath,
                    SavePath = _torrent.SavePath,
                    SubmittedAt = 3,
                    Stage = "confirmed",
                    NativePathKeys = true
                });
            else MaintenancePersistence.Write(_db, key, new ImportPlanReceipt
            {
                Hash = _torrent.Hash,
                Client = _torrent.ClientInstanceId,
                ClientEndpointBinding = _torrent.EndpointBinding,
                Instance = "Radarr",
                Server = server,
                Type = "radarr",
                AddedOn = _torrent.AddedOn,
                ContentPath = _torrent.ContentPath,
                SavePath = _torrent.SavePath,
                NativePathKeys = true,
                State = "confirmed",
                Files = [new() { State = "confirmed", SubmittedAt = 3, Source = _torrent.ContentPath, Path = _torrent.ContentPath,
                    NativeOwnedPath = _torrent.ContentPath, OwnedPath = _torrent.ContentPath, MediaIds = [media] }]
            });
        }
        Write(scoped, 1);
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeFalse();
        Write(legacy, 2);
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();
        _torrent.AddedOn++;
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeFalse("an older settled incarnation is not a current conflict");
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("addition")]
    [InlineData("arr-server")]
    [InlineData("arr-type")]
    [InlineData("category")]
    public async Task CurrentLibraryIdentityChangeClearsOldImportAllowedFlagsAndCaches(string change)
    {
        var row = AddRow();
        _cache.MarkFileFiltered(_torrent.ClientInstanceId, _torrent.Hash);
        switch (change)
        {
            case "endpoint": _torrent.EndpointBinding = new string('B', 64); break;
            case "addition": _torrent.AddedOn = 2; break;
            case "arr-server": _config.ArrInstances["Radarr"].URI = "http://replacement.test"; break;
            case "arr-type": _config.ArrInstances["Radarr"].Type = "sonarr"; break;
            case "category":
                _torrent.Category = "movies-2";
                _config.ArrInstances["Radarr"].Category = "movies-2";
                break;
        }
        (await Processor().IsReadyForImportAsync(_torrent.Hash, "qBit")).Should().BeTrue();
        row.Imported.Should().BeFalse(); row.AllowedSeeding.Should().BeFalse(); row.AllowedStalled.Should().BeFalse();
        row.ImportSubmittedAt.Should().BeNull(); row.AutoDeletePendingAddedOn.Should().BeNull();
        TorrentLibraryIdentity.Matches(row, _torrent, _config).Should().BeTrue();
        _cache.IsFileFiltered(_torrent.ClientInstanceId, _torrent.Hash).Should().BeFalse();
    }

    [Fact]
    public async Task LegacyImportIsHeldWithoutReplayAndOnlyFreshProofBinds()
    {
        var row = AddRow(bound: false);
        _imports.Setup(i => i.IsImportedAsync(_torrent, "movies", It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        (await Processor().IsReadyForImportAsync(_torrent.Hash, "qBit")).Should().BeFalse();
        await Processor().ImportTorrentAsync(_torrent.Hash, "qBit");
        row.ClientEndpointBinding.Should().BeNull();
        _issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.library-binding"), It.IsAny<CancellationToken>()), Times.Once);
        _imports.Verify(i => i.TriggerImportAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _imports.Setup(i => i.IsImportedAsync(_torrent, "movies", It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await Processor().ImportTorrentAsync(_torrent.Hash, "qBit");
        TorrentLibraryIdentity.Matches(row, _torrent, _config).Should().BeTrue();
        row.Imported.Should().BeTrue(); row.ImportSubmittedAt.Should().BeNull(); row.AutoDeletePendingAddedOn.Should().BeNull();
        row.AllowedSeeding.Should().BeFalse(); row.AllowedStalled.Should().BeFalse();
        _issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.library-binding"), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _imports.Verify(i => i.TriggerImportAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void LegacyFreeSpaceMarkerIsSafetyHoldButDifferentBoundEndpointIsNot()
    {
        var row = AddRow(bound: false); row.FreeSpacePaused = true; _db.SaveChanges();
        FreeSpacePauseGuard.IsTaglessMarked(_db, _torrent).Should().BeTrue();
        row.ClientEndpointBinding = new string('B', 64); _db.SaveChanges();
        FreeSpacePauseGuard.IsTaglessMarked(_db, _torrent).Should().BeFalse();
        TaglessTorrentLibraryHelper.ClearRollbackMarker(_db, _torrent.ClientInstanceId, _torrent.Hash, _torrent.AddedOn, false, _torrent.EndpointBinding);
        row.FreeSpacePaused.Should().BeTrue();
    }

    [Fact]
    public void UnboundStorageMarkerCannotVerifyManagedPauseEvenWhenStopped()
    {
        var row = AddRow(bound: false); row.FreeSpacePaused = true; _db.SaveChanges();
        _torrent.State = "stoppedDL";
        FreeSpacePauseGuard.IsOwnedOrMarked(_db, _torrent).Should().BeTrue();
        FreeSpacePauseGuard.IsManagedPause(_db, _torrent).Should().BeFalse();
        row.ClientEndpointBinding = _torrent.EndpointBinding; _db.SaveChanges();
        FreeSpacePauseGuard.IsManagedPause(_db, _torrent).Should().BeTrue();
        row.ClientEndpointBinding = new string('B', 64); _db.SaveChanges();
        FreeSpacePauseGuard.IsManagedPause(_db, _torrent).Should().BeFalse();
        MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(_torrent), new PauseAttribution
        { Owned = true, AddedOn = _torrent.AddedOn, EndpointBinding = _torrent.EndpointBinding });
        FreeSpacePauseGuard.IsManagedPause(_db, _torrent).Should().BeTrue();
    }

    [Fact]
    public async Task ChangedEndpointCannotAcceptStaleTrackedImportWrite()
    {
        var row = AddRow();
        await using var other = Open();
        var replacement = await other.TorrentLibrary.SingleAsync();
        replacement.ClientEndpointBinding = new string('B', 64);
        replacement.Imported = false;
        await other.SaveChangesAsync();
        row.ImportSubmittedAt = 4;
        Func<Task> stale = () => _db.SaveChangesAsync();
        await stale.Should().ThrowAsync<DbUpdateConcurrencyException>();
        replacement.Imported.Should().BeFalse();
    }

    [Fact]
    public void PureClientRenameKeepsEndpointBindingAndExistingFlags()
    {
        var row = AddRow();
        var client = _config.TorrentClients["qBit"];
        _config.TorrentClients.Remove("qBit"); _config.TorrentClients["renamed"] = client;
        _db.Database.ExecuteSqlRaw("UPDATE torrentlibrary SET qbitinstance='renamed'");
        _db.Entry(row).Reload(); _torrent.ClientInstanceId = "renamed";
        TorrentLibraryIdentity.Matches(row, _torrent, _config).Should().BeTrue();
        row.Imported.Should().BeTrue(); row.AllowedSeeding.Should().BeTrue();
    }

    [Theory]
    [InlineData("café")]
    [InlineData("CAFÉ")]
    public async Task UnicodeClientRowsMatchOrdinalCaseWithoutCrossClientAttribution(string requested)
    {
        _config.TorrentClients["café"] = new() { Host = "fixture" };
        _torrent.ClientInstanceId = "café";
        var row = AddRow();
        var other = new TorrentLibrary { Hash = _torrent.Hash, QbitInstance = "cafe", Category = "movies", FreeSpacePaused = true };
        _db.TorrentLibrary.Add(other);
        _db.SaveChanges();
        _torrent.ClientInstanceId = requested;
        TorrentLibraryIdentity.BoundRows(_db, _torrent, _config).Single().Id.Should().Be(row.Id);
        row.FreeSpacePaused.Should().BeFalse();
        _torrent.State = "stoppedDL";
        FreeSpacePauseGuard.IsManagedPause(_db, _torrent).Should().BeFalse();
        await TaglessTorrentLibraryHelper.SetFreeSpacePausedAsync(_db, _torrent.Hash, "movies", requested, paused: true,
            addedOn: _torrent.AddedOn, endpointBinding: _torrent.EndpointBinding);
        _db.TorrentLibrary.Count().Should().Be(2);
        row.FreeSpacePaused.Should().BeTrue();
        FreeSpacePauseGuard.IsManagedPause(_db, _torrent).Should().BeTrue();
        FreeSpacePauseGuard.IsTaglessMarked(_db, _torrent).Should().BeTrue();
        TaglessTorrentLibraryHelper.ClearRollbackMarker(_db, requested, _torrent.Hash, _torrent.AddedOn, false, _torrent.EndpointBinding);
        row.FreeSpacePaused.Should().BeFalse();
        other.FreeSpacePaused.Should().BeTrue();
        row.ClientEndpointBinding = null;
        _db.SaveChanges();
        TorrentLibraryIdentity.UnverifiedImportRows(_db, _torrent).Single().Id.Should().Be(row.Id);
    }

    [Fact]
    public async Task AmbiguousCaseVariantRowsBlockAuthorityAndMarkerWrites()
    {
        _config.TorrentClients["café"] = new() { Host = "fixture" };
        _torrent.ClientInstanceId = "café";
        var row = AddRow();
        row.FreeSpacePaused = true;
        _db.TorrentLibrary.Add(new() { Hash = _torrent.Hash, QbitInstance = "CAFÉ", Category = "movies", FreeSpacePaused = true });
        _db.SaveChanges();
        Action bound = () => _ = TorrentLibraryIdentity.BoundRows(_db, _torrent, _config);
        bound.Should().Throw<IOException>().WithMessage("*Ambiguous*");
        Action unverified = () => _ = TorrentLibraryIdentity.UnverifiedImportRows(_db, _torrent);
        unverified.Should().Throw<IOException>().WithMessage("*Ambiguous*");
        Action rollback = () => TaglessTorrentLibraryHelper.ClearRollbackMarker(_db, _torrent.ClientInstanceId, _torrent.Hash, _torrent.AddedOn, true, _torrent.EndpointBinding);
        rollback.Should().Throw<IOException>();
        Func<Task> update = () => TaglessTorrentLibraryHelper.SetFreeSpacePausedAsync(_db, _torrent.Hash, "movies", "CAFÉ", false);
        await update.Should().ThrowAsync<InvalidOperationException>();
        _db.TorrentLibrary.All(r => r.FreeSpacePaused).Should().BeTrue();
    }

    [Fact]
    public async Task RenamingUnicodeClientMigratesOnlyItsOrdinalAliases()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-unicode-rename-");
        try
        {
            var before = new TorrentarrConfig();
            before.TorrentClients["café"] = new() { Host = "fixture" };
            before.TorrentClients["cafe"] = new() { Host = "other" };
            var after = new TorrentarrConfig();
            after.TorrentClients["renamed"] = before.TorrentClients["café"];
            after.TorrentClients["cafe"] = before.TorrentClients["cafe"];
            var loader = new ConfigurationLoader(Path.Combine(directory.FullName, "config.toml"));
            loader.SaveConfig(before);
            _db.TorrentLibrary.AddRange(new TorrentLibrary { Hash = "abc", QbitInstance = "CAFÉ", Category = "movies", Imported = true },
                new TorrentLibrary { Hash = "abc", QbitInstance = "cafe", Category = "movies" });
            await _db.SaveChangesAsync();
            await InstanceRenamePersistence.SaveAsync(before, after, new Newtonsoft.Json.Linq.JObject { ["café"] = "renamed" }, loader, _db);
            (await _db.TorrentLibrary.AsNoTracking().SingleAsync(r => r.QbitInstance == "renamed")).Imported.Should().BeTrue();
            (await _db.TorrentLibrary.AsNoTracking().SingleAsync(r => r.QbitInstance == "cafe")).Imported.Should().BeFalse();
        }
        finally { directory.Delete(recursive: true); }
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }
}

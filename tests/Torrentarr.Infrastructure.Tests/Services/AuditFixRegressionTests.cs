using Moq;
using Torrentarr.Core.Models;
using Torrentarr.Core.Interfaces;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class AuditFixRegressionTests
{
    [Fact]
    public async Task QueueReadsSecondPage_AndRejectsTruncationOrDuplicates()
    {
        var calls = new List<int>();
        var result = await ArrQueuePaging.ReadAllAsync<int>((page, size) =>
        {
            calls.Add(page);
            return Task.FromResult((page, 2, 3, page == 1 ? new List<int> { 1, 2 } : [3]));
        }, id => id, CancellationToken.None);
        result.Should().Equal(1, 2, 3); calls.Should().Equal(1, 2);
        await FluentActions.Awaiting(() => ArrQueuePaging.ReadAllAsync<int>((page, _) =>
            Task.FromResult((page, 2, 3, page == 1 ? new List<int> { 1, 2 } : [])), id => id, CancellationToken.None)).Should().ThrowAsync<IOException>();
        await FluentActions.Awaiting(() => ArrQueuePaging.ReadAllAsync<int>((page, _) =>
            Task.FromResult((page, 2, 4, new List<int> { 1, 2 })), id => id, CancellationToken.None)).Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task QueueRejectsWrongPage_ChangedTotal_AndCancellation()
    {
        await FluentActions.Awaiting(() => ArrQueuePaging.ReadAllAsync<int>((page, _) => Task.FromResult((0, 2, 0, new List<int>())), x => x, default)).Should().ThrowAsync<IOException>();
        await FluentActions.Awaiting(() => ArrQueuePaging.ReadAllAsync<int>((page, _) => Task.FromResult((page, 1, page == 1 ? 2 : 3, new List<int> { page })), x => x, default)).Should().ThrowAsync<IOException>();
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await FluentActions.Awaiting(() => ArrQueuePaging.ReadAllAsync<int>((page, _) => throw new InvalidOperationException(), x => x, cancel.Token)).Should().ThrowAsync<OperationCanceledException>();
        (await ArrQueuePaging.ReadAllAsync<int>((page, size) => Task.FromResult((page, size, 0, new List<int>())), x => x, default)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("radarr", false)]
    [InlineData("sonarr", false)]
    [InlineData("lidarr", false)]
    [InlineData("readarr", false)]
    [InlineData("radarr", true)]
    [InlineData("sonarr", true)]
    [InlineData("lidarr", true)]
    [InlineData("readarr", true)]
    public async Task ProfileIntentSurvivesRestart_AndConflictingManualProfileIsPreserved(string type, bool legacy)
    {
        using var stub = new ArrStub(type);
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new FailingDb(options);
        object row = type switch
        {
            "radarr" => new MoviesFilesModel { EntryId = 1, ArrId = 42, TmdbId = 42, ArrInstance = "Arr", QualityProfileId = 5 },
            "sonarr" => new SeriesFilesModel { EntryId = 1, ArrId = 42, TvdbId = 42, ArrInstance = "Arr", QualityProfileId = 5 },
            "lidarr" => new ArtistFilesModel { EntryId = 1, ArrId = 42, ArrInstance = "Arr", QualityProfileId = 5 },
            _ => new AuthorFilesModel { EntryId = 1, ArrId = 42, ArrInstance = "Arr", QualityProfileId = 5 }
        };
        db.Add(row); await db.SaveChangesAsync();
        var cfg = Config(type, stub.Url);
        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        var candidates = new[] { new SearchCandidate { ArrId = 42, SeriesId = 42, ArtistId = 42, AuthorId = 42, Reason = "Missing" } };
        (await switcher.SwitchToTempProfilesAsync("Arr", cfg, candidates)).Should().BeTrue();
        db.Entry(row).Property("OriginalProfileId").CurrentValue.Should().Be(7, "the remote profile wins over stale catalog data");
        stub.Profile.Should().Be(99); stub.Puts.Should().Be(1);
        // A new switcher/context owner must use durable intent rather than replacing the original.
        if (legacy)
        {
            db.Entry(row).Property("ProfileRecoveryBinding").CurrentValue = null;
            await db.SaveChangesAsync();
        }
        await using var restartedDb = new TorrentarrDbContext(options);
        var prepared = await new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, restartedDb).SwitchToTempProfilesAsync("Arr", cfg, candidates);
        if (legacy && type is "lidarr" or "readarr")
        {
            prepared.Should().BeFalse("an unbound artist or author receipt has no historical external identity");
            stub.Puts.Should().Be(1);
            await db.Entry(row).ReloadAsync();
            db.Entry(row).Property("OriginalProfileId").CurrentValue.Should().Be(7);
            db.Entry(row).Property("ProfileRecoveryBinding").CurrentValue.Should().BeNull();
            return;
        }
        prepared.Should().BeTrue();
        stub.Puts.Should().Be(1);
        // Observe the newly bound recovery record before the original context attempts restoration.
        await db.Entry(row).ReloadAsync();
        stub.Profile = 11;
        (await switcher.SwitchToTempProfilesAsync("Arr", cfg, candidates)).Should().BeFalse();
        await switcher.ForceResetAllTempProfilesAsync("Arr", cfg);
        stub.Profile.Should().Be(11); db.Entry(row).Property("OriginalProfileId").CurrentValue.Should().Be(7);
        stub.Profile = 99;
        await switcher.ForceResetAllTempProfilesAsync("Arr", cfg);
        stub.Profile.Should().Be(7);
        db.ChangeTracker.Clear();
        db.Entry((await db.FindAsync(row.GetType(), 1))!).Property("OriginalProfileId").CurrentValue.Should().BeNull();
    }

    [Theory]
    [InlineData("radarr", 777)]
    [InlineData("sonarr", 777)]
    [InlineData("radarr", 0)]
    [InlineData("sonarr", 0)]
    public async Task InitialProfileSwitchRequiresMatchingCatalogMedia(string type, int cachedMedia)
    {
        using var stub = new ArrStub(type);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        object row = type == "radarr"
            ? new MoviesFilesModel { ArrId = 42, TmdbId = cachedMedia, ArrInstance = "Arr" }
            : new SeriesFilesModel { ArrId = 42, TvdbId = cachedMedia, ArrInstance = "Arr" };
        db.Add(row);
        await db.SaveChangesAsync();

        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        (await service.SwitchToTempProfilesAsync("Arr", Config(type, stub.Url),
            [new SearchCandidate { ArrId = 42, SeriesId = 42, Reason = "Missing" }])).Should().BeFalse();
        stub.Puts.Should().Be(0);
        stub.Profile.Should().Be(7);
        db.ChangeTracker.Clear();
        var saved = type == "radarr"
            ? db.Entry((object)await db.Movies.SingleAsync())
            : db.Entry((object)await db.Series.SingleAsync());
        saved.Property("OriginalProfileId").CurrentValue.Should().BeNull();
        saved.Property("ProfileRecoveryBinding").CurrentValue.Should().BeNull();
    }

    [Theory]
    [InlineData("radarr", false)]
    [InlineData("sonarr", false)]
    [InlineData("lidarr", false)]
    [InlineData("readarr", false)]
    [InlineData("radarr", true)]
    public async Task VerifiedCatalogRemovalArchivesProfileEvidenceWithoutRetainingStaleCatalogEntry(string type, bool failArchive)
    {
        using var stub = new ArrStub(type);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = Config(type, stub.Url);
        var binding = QualityProfileSwitcherService.BindingPrefix(Config(type, "http://old-arr.invalid")) + "777";
        object row = type switch
        {
            "radarr" => new MoviesFilesModel { ArrId = 42, TmdbId = 777, ArrInstance = "Arr" },
            "sonarr" => new SeriesFilesModel { ArrId = 77, TvdbId = 777, ArrInstance = "Arr" },
            "lidarr" => new ArtistFilesModel { ArrId = 77, ArrInstance = "Arr" },
            _ => new AuthorFilesModel { ArrId = 77, ArrInstance = "Arr" }
        };
        var entry = db.Add(row);
        entry.Property("OriginalProfileId").CurrentValue = 7;
        entry.Property("CurrentProfileId").CurrentValue = 99;
        entry.Property("ProfileRecoveryBinding").CurrentValue = binding;
        await db.SaveChangesAsync();
        var rowId = entry.Property("EntryId").CurrentValue!;
        db.ChangeTracker.Clear();

        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        if (failArchive)
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER reject_profile_archive BEFORE INSERT ON torrentarr_maintenance_state
                WHEN NEW.Key GLOB '*|profile-orphan' BEGIN SELECT RAISE(ABORT, 'fixture archive failure'); END;
                """);
            await FluentActions.Awaiting(() => sync.SyncAsync("Arr")).Should().ThrowAsync<DbUpdateException>();
            db.ChangeTracker.Clear();
            (await db.Movies.SingleAsync()).OriginalProfileId.Should().Be(7);
            (await db.MaintenanceState.AnyAsync(s => s.Key.EndsWith("|profile-orphan"))).Should().BeFalse();
            return;
        }

        await sync.SyncAsync("Arr");
        (await db.FindAsync(row.GetType(), rowId)).Should().BeNull();
        var archived = await db.MaintenanceState.AsNoTracking().SingleAsync(s => s.Key.EndsWith("|profile-orphan"));
        var data = Newtonsoft.Json.Linq.JObject.Parse(archived.Data);
        data.Value<string>("Type").Should().Be(type);
        data.Value<string>("Binding").Should().Be(binding);
        data.Value<int>("OriginalProfileId").Should().Be(7);
        data.Value<int>("CurrentProfileId").Should().Be(99);
        await sync.SyncAsync("Arr");
        (await db.MaintenanceState.CountAsync(s => s.Key.EndsWith("|profile-orphan"))).Should().Be(1);
        stub.Puts.Should().Be(0);
    }

    [Theory]
    [InlineData("radarr", true)]
    [InlineData("radarr", false)]
    [InlineData("sonarr", true)]
    [InlineData("sonarr", false)]
    public async Task CatalogSyncKeepsTemporaryProfileIntentOnlyOnTheOriginalRecord(string type, bool replaced)
    {
        using var stub = new ArrSyncStub();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = Config(type, stub.Url);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Arr");
        async Task<object> CatalogEntry() => type == "radarr" ? await db.Movies.SingleAsync() : await db.Series.SingleAsync();
        var entry = db.Entry(await CatalogEntry());
        var binding = QualityProfileSwitcherService.BindingPrefix(config.ArrInstances["Arr"]) + "1";
        entry.Property("OriginalProfileId").CurrentValue = 7;
        entry.Property("CurrentProfileId").CurrentValue = 99;
        entry.Property("LastProfileSwitchTime").CurrentValue = DateTime.UtcNow;
        entry.Property("ProfileRecoveryBinding").CurrentValue = binding;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        if (replaced)
        {
            if (type == "radarr")
                stub.Responses["movie"] = """[{"id":2,"tmdbId":1,"title":"Re-added movie","qualityProfileId":99,"monitored":true,"hasFile":false}]""";
            else
                stub.Responses["series"] = """[{"id":1,"tvdbId":2,"title":"Replacement series","qualityProfileId":99,"monitored":true}]""";
        }
        await sync.SyncAsync("Arr");
        db.ChangeTracker.Clear();
        var current = db.Entry(await CatalogEntry());
        current.Property("ArrId").CurrentValue.Should().Be(type == "radarr" && replaced ? 2 : 1);
        current.Property(type == "radarr" ? "TmdbId" : "TvdbId").CurrentValue.Should().Be(type == "sonarr" && replaced ? 2 : 1);
        current.Property("OriginalProfileId").CurrentValue.Should().Be(replaced ? (int?)null : 7);
        current.Property("CurrentProfileId").CurrentValue.Should().Be(replaced ? (int?)null : 99);
        current.Property("ProfileRecoveryBinding").CurrentValue.Should().Be(replaced ? null : binding);
        (current.Property("LastProfileSwitchTime").CurrentValue == null).Should().Be(replaced);

        var archives = await db.MaintenanceState.Where(row => row.Key.EndsWith("|profile-orphan")).ToListAsync();
        archives.Should().HaveCount(replaced ? 1 : 0);
        if (!replaced) return;
        var evidence = Newtonsoft.Json.Linq.JObject.Parse(archives.Single().Data);
        evidence.Value<int>("ArrId").Should().Be(1);
        evidence.Value<int>("CatalogMediaId").Should().Be(1);
        evidence.Value<string>("Binding").Should().Be(binding);
        await sync.SyncAsync("Arr");
        (await db.MaintenanceState.CountAsync(row => row.Key.EndsWith("|profile-orphan"))).Should().Be(1);
    }

    [Fact]
    public void LidarrReceiptIsOneShotAndScopedToExactRevision()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var transitions = new LidarrProfileTransitions();
        var receipt = new LidarrProfileTransitions.Receipt(42, 7, 99, [(101, "album")], System.Diagnostics.Stopwatch.GetTimestamp());
        transitions.Remember(db, "Arr", 17, receipt);
        transitions.TakeForCatalog(db, "Other", 42).Should().BeEmpty();
        transitions.TakeForCatalog(db, "Arr", 42).Should().ContainKey(17).WhoseValue.Should().BeEquivalentTo(receipt);
        transitions.TakeForCatalog(db, "Arr", 42).Should().BeEmpty();
        transitions.Remember(db, "Arr", 17, receipt);
        transitions.TakeForCatalog(db, "Arr", 43).Should().BeEmpty();
        transitions.TakeForCatalog(db, "Arr", 42).Should().BeEmpty();
        transitions.Remember(db, "Arr", 17, receipt with { RecordedAt = receipt.RecordedAt - 601 * System.Diagnostics.Stopwatch.Frequency });
        transitions.TakeForCatalog(db, "Arr", 42).Should().BeEmpty();
        transitions.Remember(db, "Arr", 17, receipt);
        transitions.Discard(db, "Arr", 18);
        transitions.TakeForCatalog(db, "Arr", 42).Should().ContainKey(17);
        transitions.Remember(db, "Arr", 17, receipt);
        transitions.Discard(db, "Arr", 17);
        transitions.TakeForCatalog(db, "Arr", 42).Should().BeEmpty();
    }

    [Fact]
    public async Task LidarrTransitionCachePrunesOldSessionAndRetiredInstanceOnly()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var transitions = new LidarrProfileTransitions();
        var receipt = new LidarrProfileTransitions.Receipt(42, 7, 99, [(101, "album")], System.Diagnostics.Stopwatch.GetTimestamp());
        transitions.Remember(db, "Arr", 17, receipt);
        transitions.Remember(db, "Retired", 17, receipt);
        Torrentarr.Infrastructure.Services.MaintenancePersistence.Write(db, "Retired||profile-intent", new { Fixture = true });
        MaintenancePersistence.Write(db, ArrSyncService.LidarrMetadataRetryKey("Arr"), new { Cursor = 1 });
        MaintenancePersistence.Write(db, ArrSyncService.LidarrMetadataRetryKey("Retired"), new { Cursor = 2 });
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = new() { Type = "lidarr" };
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_cache_prune BEFORE DELETE ON torrentarr_maintenance_state
            WHEN OLD.Key = 'Retired||lidarr-profile-transition-cache' BEGIN SELECT RAISE(ABORT, 'fixture'); END
            """);
        (await WorkerRuntimeCachePruning.PruneRetiredAsync(db, WorkerRuntimeCachePruning.RetainedKeys(config.ArrInstances), NullLogger<ArrSyncService>.Instance, default)).Should().BeFalse();
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_cache_prune");
        (await WorkerRuntimeCachePruning.PruneRetiredAsync(db, WorkerRuntimeCachePruning.RetainedKeys(config.ArrInstances), NullLogger<ArrSyncService>.Instance, default)).Should().BeTrue();
        (await db.MaintenanceState.AsNoTracking().Select(row => row.Key).ToListAsync()).Should()
            .BeEquivalentTo("Arr||lidarr-profile-transition-cache", "Retired||profile-intent", ArrSyncService.LidarrMetadataRetryKey("Arr"));
        var restarted = new LidarrProfileTransitions();
        restarted.TakeForCatalog(db, "Arr", 42).Should().BeEmpty();
        (await db.MaintenanceState.AsNoTracking().Select(row => row.Key).ToListAsync()).Should().BeEquivalentTo("Retired||profile-intent", ArrSyncService.LidarrMetadataRetryKey("Arr"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedTransitionCacheWriteInvalidatesPriorEvidence(bool discard)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var transitions = new LidarrProfileTransitions();
        var receipt = new LidarrProfileTransitions.Receipt(42, 7, 99, [(101, "album")], System.Diagnostics.Stopwatch.GetTimestamp());
        transitions.Remember(db, "Arr", 17, receipt);
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_cache_write BEFORE INSERT ON torrentarr_maintenance_state
            WHEN NEW.Key = 'Arr||lidarr-profile-transition-cache' BEGIN SELECT RAISE(ABORT, 'fixture'); END
            """);
        if (discard) transitions.Discard(db, "Arr", 17);
        else transitions.TakeForCatalog(db, "Arr", 42).Should().BeEmpty();
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_cache_write");
        transitions.TakeForCatalog(db, "Arr", 42).Should().BeEmpty();
        transitions.Remember(db, "Arr", 17, receipt);
        transitions.TakeForCatalog(db, "Arr", 42).Should().ContainKey(17);
    }

    [Theory]
    [InlineData("accepted", true)]
    [InlineData("rejected", false)]
    [InlineData("no receipt after restart", false)]
    [InlineData("uncertain", false)]
    [InlineData("duplicate snapshot", false)]
    [InlineData("no-op alignment", false)]
    public async Task LidarrParentAckRetainsOnlyUnchangedInheritedAlbumProgress(string scenario, bool preserve)
    {
        using var stub = new ArrStub("lidarr");
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = Config("lidarr", stub.Url);
        cfg.Category = "media";
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = cfg;
        var transitions = new LidarrProfileTransitions();
        ArrSyncService Sync(TorrentarrDbContext db, LidarrProfileTransitions? evidence) =>
            new(NullLogger<ArrSyncService>.Instance, config, db, null, null, lidarrTransitions: evidence);
        QualityProfileSwitcherService Switcher(TorrentarrDbContext db) =>
            new(NullLogger<QualityProfileSwitcherService>.Instance, db, lidarrTransitions: transitions, runtimeConfig: config);
        var candidates = new[] { new SearchCandidate { ArrId = 101, ArtistId = 42, Type = "Album", Reason = "Missing" } };
        await using (var db = new TorrentarrDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            await Sync(db, transitions).SyncAsync("Arr");
            var albums = await db.Albums.ToListAsync();
            albums.Should().HaveCount(5);
            albums.ForEach(a => { a.Searched = true; a.Upgrade = true; });
            db.Albums.Add(new AlbumFilesModel
            {
                ArrInstance = "Unrelated",
                ArrId = 101,
                ArtistId = 42,
                ForeignAlbumId = "album-101",
                QualityProfileId = 7,
                Searched = true
            });
            if (scenario == "no-op alignment")
            {
                var artist = await db.Artists.SingleAsync(a => a.ArrId == 42);
                artist.OriginalProfileId = 7;
                artist.ProfileRecoveryBinding = QualityProfileSwitcherService.BindingPrefix(cfg) + "artist-42";
                artist.CurrentProfileId = 99;
                stub.Profile = 99;
            }
            await db.SaveChangesAsync();

            stub.RejectPut = scenario == "rejected";
            stub.ApplyWithFailedReceipt = scenario == "uncertain";
            if (stub.ApplyWithFailedReceipt) cfg.Search.ProfileSwitchRetryAttempts = 2;
            stub.DuplicateAlbumProbe = scenario == "duplicate snapshot";
            (await Switcher(db).SwitchToTempProfilesAsync("Arr", cfg, candidates))
                .Should().Be(scenario is not ("rejected" or "uncertain"));
            stub.Puts.Should().Be(scenario == "no-op alignment" ? 0 : 1);
            // After a rejected PUT, another actor selects the same target. It is not our change.
            if (scenario == "rejected") stub.Profile = 99;
            stub.ExplicitExternalAlbum = true;
        }

        await using var later = new TorrentarrDbContext(options);
        await Sync(later, scenario == "no receipt after restart" ? new() : transitions).SyncAsync("Arr");
        var rows = await later.Albums.AsNoTracking().Where(a => a.ArrInstance == "Arr").ToDictionaryAsync(a => a.ArrId);
        rows[101].QualityProfileId.Should().Be(99);
        rows[101].QualityProfileName.Should().Be("Any");
        rows[101].Searched.Should().Be(preserve);
        rows[101].Upgrade.Should().Be(preserve);
        rows[102].QualityProfileId.Should().Be(7);
        rows[102].Searched.Should().BeTrue("an unchanged explicit child override is independent of the artist");
        rows[103].QualityProfileId.Should().Be(99);
        rows[103].Searched.Should().BeFalse("the fresh child gained an explicit override after the artist snapshot");
        rows[105].QualityProfileId.Should().Be(99);
        rows[105].Searched.Should().BeFalse("real non-profile eligibility changed after the receipt");
        rows[104].QualityProfileId.Should().Be(7);
        rows[104].Searched.Should().BeTrue("unrelated artist");
        (await later.Albums.SingleAsync(a => a.ArrInstance == "Unrelated")).Searched.Should().BeTrue();

        if (preserve)
        {
            await Switcher(later).ForceResetAllTempProfilesAsync("Arr", cfg);
            later.ChangeTracker.Clear();
            await Sync(later, transitions).SyncAsync("Arr");
            var album = await later.Albums.SingleAsync(a => a.ArrInstance == "Arr" && a.ArrId == 101);
            album.QualityProfileId.Should().Be(7);
            album.QualityProfileName.Should().Be("HD");
            album.Searched.Should().BeTrue();
            stub.Profile = 99;
            later.ChangeTracker.Clear();
            await Sync(later, transitions).SyncAsync("Arr");
            (await later.Albums.SingleAsync(a => a.ArrInstance == "Arr" && a.ArrId == 101)).Searched.Should().BeFalse("receipt is consumed");
        }
    }

    [Fact]
    public async Task OwnedRadarrProfileChangesKeepSearchProgressButExternalChangesInvalidateIt()
    {
        using var stub = new ArrStub("radarr");
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = Config("radarr", stub.Url);
        cfg.Category = "media";
        cfg.Search.SearchMissing = true;
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = cfg;
        ArrSyncService Sync(TorrentarrDbContext db) => new(NullLogger<ArrSyncService>.Instance, config, db);
        QualityProfileSwitcherService Switcher(TorrentarrDbContext db) => new(NullLogger<QualityProfileSwitcherService>.Instance, db);
        await using (var db = new TorrentarrDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            await Sync(db).SyncAsync("Arr");
            (await Switcher(db).SwitchToTempProfilesAsync("Arr", cfg,
                [new SearchCandidate { ArrId = 42, Type = "Movie", Reason = "Missing" }])).Should().BeTrue();
            stub.Profile.Should().Be(99);
            var movie = await db.Movies.SingleAsync();
            movie.QualityProfileName.Should().Be("Any");
            movie.Searched = true;
            movie.Upgrade = true;
            await db.SaveChangesAsync();
        }

        await using var restarted = new TorrentarrDbContext(options);
        await Sync(restarted).SyncAsync("Arr");
        var current = await restarted.Movies.SingleAsync();
        current.QualityProfileId.Should().Be(99);
        current.Searched.Should().BeTrue();
        current.Upgrade.Should().BeTrue();
        await Switcher(restarted).ForceResetAllTempProfilesAsync("Arr", cfg);
        stub.Profile.Should().Be(7);
        // The metadata update bypasses the change tracker; assert the stored values before sync runs.
        var restoredMovie = await restarted.Movies.AsNoTracking().SingleAsync();
        restoredMovie.QualityProfileId.Should().Be(7);
        restoredMovie.QualityProfileName.Should().Be("HD");
        restoredMovie.OriginalProfileId.Should().BeNull();
        restoredMovie.Searched.Should().BeTrue();
        restoredMovie.Upgrade.Should().BeTrue();
        restarted.ChangeTracker.Clear();
        await Sync(restarted).SyncAsync("Arr");
        current = await restarted.Movies.SingleAsync();
        current.QualityProfileId.Should().Be(7);
        current.QualityProfileName.Should().Be("HD");
        current.OriginalProfileId.Should().BeNull();
        current.Searched.Should().BeTrue();
        current.Upgrade.Should().BeTrue();

        stub.Profile = 11;
        restarted.ChangeTracker.Clear();
        await Sync(restarted).SyncAsync("Arr");
        current = await restarted.Movies.SingleAsync();
        current.QualityProfileId.Should().Be(11);
        current.Searched.Should().BeFalse();
        current.Upgrade.Should().BeFalse();
        stub.Puts.Should().Be(2);
    }

    [Fact]
    public async Task OwnedSonarrSeriesProfileChangesKeepEpisodeProgressButExternalChangesInvalidateIt()
    {
        using var stub = new ArrStub("sonarr");
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = Config("sonarr", stub.Url);
        cfg.Category = "media";
        cfg.Search.SearchMissing = true;
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = cfg;
        ArrSyncService Sync(TorrentarrDbContext db) => new(NullLogger<ArrSyncService>.Instance, config, db);
        QualityProfileSwitcherService Switcher(TorrentarrDbContext db) => new(NullLogger<QualityProfileSwitcherService>.Instance, db);
        await using (var db = new TorrentarrDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            await Sync(db).SyncAsync("Arr");
            (await Switcher(db).SwitchToTempProfilesAsync("Arr", cfg,
                [new SearchCandidate { ArrId = 43, SeriesId = 42, Type = "Episode", Reason = "Missing" }])).Should().BeTrue();
            stub.Profile.Should().Be(99);
            var episodes = await db.Episodes.OrderBy(e => e.ArrId).ToArrayAsync();
            episodes.Select(e => e.QualityProfileId).Should().Equal(99, 7);
            episodes.Select(e => e.QualityProfileName).Should().Equal("Any", "HD");
            episodes[0].Searched = episodes[0].Upgrade = true;
            await db.SaveChangesAsync();
        }

        await using var restarted = new TorrentarrDbContext(options);
        async Task AssertProgress(int profile, bool expected)
        {
            restarted.ChangeTracker.Clear();
            await Sync(restarted).SyncAsync("Arr");
            var episodes = await restarted.Episodes.OrderBy(e => e.ArrId).ToArrayAsync();
            episodes.Select(e => e.QualityProfileId).Should().Equal(profile, 7);
            episodes[0].Searched.Should().Be(expected);
            episodes[0].Upgrade.Should().Be(expected);
        }
        await AssertProgress(99, true);
        await Switcher(restarted).ForceResetAllTempProfilesAsync("Arr", cfg);
        stub.Profile.Should().Be(7);
        var restoredEpisodes = await restarted.Episodes.AsNoTracking().OrderBy(e => e.ArrId).ToArrayAsync();
        restoredEpisodes.Select(e => e.QualityProfileId).Should().Equal(7, 7);
        restoredEpisodes.Select(e => e.QualityProfileName).Should().Equal("HD", "HD");
        restoredEpisodes[0].Searched.Should().BeTrue();
        restoredEpisodes[0].Upgrade.Should().BeTrue();
        await AssertProgress(7, true);
        (await restarted.Episodes.OrderBy(e => e.ArrId).Select(e => e.QualityProfileName).ToArrayAsync())
            .Should().Equal("HD", "HD");
        stub.Profile = 11;
        await AssertProgress(11, false);
        stub.Puts.Should().Be(2);
    }

    [Theory]
    [InlineData("HD", false)]
    [InlineData("ANY", false)]
    [InlineData("Unrelated", true)]
    public async Task NewProfilePreparationRequiresUniqueSelectedNamesOnly(string duplicate, bool expected)
    {
        using var stub = new ArrStub("radarr")
        {
            ProfilesResponse = Newtonsoft.Json.JsonConvert.SerializeObject(new[]
        {
            new { id = 7, name = "HD" }, new { id = 99, name = "Any" },
            new { id = 66, name = duplicate }, new { id = 67, name = "Unrelated" }
        })
        };
        var cfg = Config("radarr", stub.Url);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Movies.Add(new() { ArrId = 42, TmdbId = 42, ArrInstance = "Arr", QualityProfileId = 7, Reason = "Missing" });
        await db.SaveChangesAsync();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        (await service.SwitchToTempProfilesAsync("Arr", cfg, [new SearchCandidate { ArrId = 42, Reason = "Missing" }])).Should().Be(expected);
        stub.Puts.Should().Be(expected ? 1 : 0);
        (await db.Movies.AsNoTracking().SingleAsync()).OriginalProfileId.Should().Be(expected ? 7 : null);
    }

    [Fact]
    public async Task InvalidProfileInventoryCannotOverwriteExistingCatalog()
    {
        using var stub = new ArrStub("radarr") { ProfilesResponse = """[{"id":"7","name":"Unverified","minFormatScore":999}]""" };
        var config = new TorrentarrConfig(); config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Movies.Add(new() { ArrId = 42, TmdbId = 42, ArrInstance = "Arr", QualityProfileId = 7, QualityProfileName = "HD", MinCustomFormatScore = 10, Reason = "Missing" });
        await db.SaveChangesAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await FluentActions.Awaiting(() => sync.SyncAsync("Arr")).Should().ThrowAsync<IOException>();
        var movie = await db.Movies.AsNoTracking().SingleAsync();
        movie.QualityProfileName.Should().Be("HD");
        movie.MinCustomFormatScore.Should().Be(10);
        (await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey("Arr"), default))!.Ready.Should().BeFalse();
    }

    [Fact]
    public async Task RestoreCannotClearBoundReceiptFromCoercedCurrentProfile()
    {
        using var stub = new ArrStub("radarr") { MediaResponse = """{"id":42,"tmdbId":42,"qualityProfileId":"7"}""" };
        var cfg = Config("radarr", stub.Url);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var binding = QualityProfileSwitcherService.BindingPrefix(cfg) + "42";
        db.Movies.Add(new() { ArrId = 42, TmdbId = 42, ArrInstance = "Arr", OriginalProfileId = 7, CurrentProfileId = 99, ProfileRecoveryBinding = binding });
        await db.SaveChangesAsync();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        await service.ForceResetAllTempProfilesAsync("Arr", cfg);
        var held = await db.Movies.AsNoTracking().SingleAsync();
        held.OriginalProfileId.Should().Be(7);
        held.ProfileRecoveryBinding.Should().Be(binding);
        stub.MediaResponse = """{"id":42,"tmdbId":42,"qualityProfileId":7}""";
        await service.ForceResetAllTempProfilesAsync("Arr", cfg);
        (await db.Movies.AsNoTracking().SingleAsync()).OriginalProfileId.Should().BeNull();
        stub.Puts.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumedProfilePreparationFillsNamesWhenAvailableWithoutRequiringMetadata(bool namesAvailable)
    {
        using var stub = new ArrStub("radarr");
        if (!namesAvailable) stub.ProfilesResponse = "invalid JSON";
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using (var beforeRestart = new TorrentarrDbContext(options))
        {
            await beforeRestart.Database.EnsureCreatedAsync();
            beforeRestart.Movies.Add(new()
            {
                EntryId = 1,
                ArrId = 42,
                ArrInstance = "Arr",
                OriginalProfileId = 7,
                ProfileRecoveryBinding = QualityProfileSwitcherService.BindingPrefix(Config("radarr", stub.Url)) + "42",
                CurrentProfileId = 99,
                QualityProfileId = 7,
                QualityProfileName = "HD",
                LastProfileSwitchTime = DateTime.UtcNow,
                Searched = true,
                Upgrade = true
            });
            await beforeRestart.SaveChangesAsync();
        }

        await using var restarted = new TorrentarrDbContext(options);
        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, restarted);
        (await switcher.SwitchToTempProfilesAsync("Arr", Config("radarr", stub.Url),
            [new SearchCandidate { ArrId = 42, Reason = "Missing" }])).Should().BeTrue();
        stub.Puts.Should().Be(1);
        stub.Profile.Should().Be(99);
        var movie = await restarted.Movies.AsNoTracking().SingleAsync();
        movie.OriginalProfileId.Should().Be(7);
        movie.CurrentProfileId.Should().Be(99);
        movie.QualityProfileId.Should().Be(99);
        movie.QualityProfileName.Should().Be(namesAvailable ? "Any" : null);
        movie.Searched.Should().BeTrue();
        movie.Upgrade.Should().BeTrue();
    }

    [Theory]
    [InlineData("already temp", 99, 99, true, 0)]
    [InlineData("main", 7, 99, true, 1)]
    [InlineData("changed mapping", 7, 66, true, 1)]
    [InlineData("old temp", 99, 66, false, 0)]
    [InlineData("manual edit", 11, 99, false, 0)]
    [InlineData("ambiguous reverse", 99, 99, false, 0)]
    [InlineData("different media", 99, 99, false, 0)]
    [InlineData("different endpoint", 99, 99, false, 0)]
    public async Task LegacyProfilePreparationUsesOnlyCurrentConfiguredPolicy(string scenario, int observed, int target, bool prepared, int puts)
    {
        using var stub = new ArrStub("radarr")
        {
            Profile = observed,
            ProfilesResponse = """[{"id":7,"name":"HD"},{"id":99,"name":"Any"},{"id":66,"name":"SD"},{"id":11,"name":"Other"}]"""
        };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = Config("radarr", stub.Url);
        cfg.Search.QualityProfileMappings["HD"] = target == 66 ? "SD" : "Any";
        if (scenario == "ambiguous reverse") cfg.Search.QualityProfileMappings["Other"] = "Any";
        if (scenario == "different media") stub.MediaOverride = 777;
        var oldBinding = scenario == "different endpoint" ? "radarr:other-endpoint:42" : null;
        await using (var before = new TorrentarrDbContext(options))
        {
            await before.Database.EnsureCreatedAsync();
            before.Movies.Add(new()
            {
                ArrId = 42,
                TmdbId = 42,
                ArrInstance = "Arr",
                OriginalProfileId = 7,
                CurrentProfileId = 99,
                QualityProfileId = observed,
                LastProfileSwitchTime = DateTime.UtcNow.AddDays(-1),
                ProfileRecoveryBinding = oldBinding
            });
            await before.SaveChangesAsync();
        }
        await using var db = new TorrentarrDbContext(options);
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        (await service.SwitchToTempProfilesAsync("Arr", cfg, [new SearchCandidate { ArrId = 42, Reason = "Missing" }])).Should().Be(prepared);
        stub.Puts.Should().Be(puts);
        stub.Profile.Should().Be(prepared ? target : observed);
        var row = await db.Movies.AsNoTracking().SingleAsync();
        row.OriginalProfileId.Should().Be(7);
        row.CurrentProfileId.Should().Be(prepared ? target : 99);
        row.ProfileRecoveryBinding.Should().Be(prepared ? QualityProfileSwitcherService.BindingPrefix(cfg) + "42" : oldBinding);
        if (prepared)
        {
            await service.ForceResetAllTempProfilesAsync("Arr", cfg);
            stub.Profile.Should().Be(7);
            stub.Puts.Should().Be(puts + 1);
            (await db.Movies.AsNoTracking().SingleAsync()).OriginalProfileId.Should().BeNull();
        }
    }

    [Theory]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    [InlineData("sonarr")]
    public async Task UnboundProfileIntentWithoutHistoricalExternalIdentityNeverWrites(string type)
    {
        using var stub = new ArrStub(type) { Profile = 7 };
        var cfg = Config(type, stub.Url);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        object owner = type switch
        {
            "sonarr" => new SeriesFilesModel { ArrId = 42, ArrInstance = "Arr" },
            "lidarr" => new ArtistFilesModel { ArrId = 42, ArrInstance = "Arr" },
            _ => new AuthorFilesModel { ArrId = 42, ArrInstance = "Arr" }
        };
        var entry = db.Add(owner);
        entry.Property("OriginalProfileId").CurrentValue = 7;
        entry.Property("CurrentProfileId").CurrentValue = 99;
        await db.SaveChangesAsync();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        (await service.SwitchToTempProfilesAsync("Arr", cfg, [new SearchCandidate { ArrId = 51, ArtistId = 42, AuthorId = 42, SeriesId = 42, Reason = "Missing" }])).Should().BeFalse();
        stub.Puts.Should().Be(0);
        entry.Property("OriginalProfileId").CurrentValue.Should().Be(7);
        entry.Property("ProfileRecoveryBinding").CurrentValue.Should().BeNull();
    }

    [Theory]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task CorrectedMappingRetriesThroughMissingChildOwner(string type)
    {
        using var stub = new ArrStub(type) { Profile = 7 };
        stub.ProfilesResponse = """[{"id":7,"name":"HD"},{"id":66,"name":"SD"}]""";
        var cfg = Config(type, stub.Url); cfg.Search.QualityProfileMappings["HD"] = "SD";
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        object owner = type switch
        {
            "sonarr" => new SeriesFilesModel { ArrId = 42, TvdbId = 42, ArrInstance = "Arr" },
            "lidarr" => new ArtistFilesModel { ArrId = 42, ArrInstance = "Arr" },
            _ => new AuthorFilesModel { ArrId = 42, ArrInstance = "Arr" }
        };
        var entry = db.Add(owner);
        entry.Property("OriginalProfileId").CurrentValue = 7;
        entry.Property("CurrentProfileId").CurrentValue = 99;
        entry.Property("ProfileRecoveryBinding").CurrentValue = QualityProfileSwitcherService.BindingPrefix(cfg)
            + (type == "sonarr" ? "42" : type == "lidarr" ? "artist-42" : "author-42");
        if (type == "sonarr") db.Episodes.Add(new()
        {
            ArrId = 51,
            ArrSeriesId = 42,
            ArrInstance = "Arr",
            Monitored = true,
            SeasonNumber = 1,
            AirDateUtc = DateTime.UtcNow.AddDays(-1),
            Reason = "Missing"
        });
        else if (type == "lidarr") db.Albums.Add(new() { ArrId = 51, ArrArtistId = 42, ArrInstance = "Arr", Monitored = true, Reason = "Missing" });
        else db.Books.Add(new() { ArrId = 51, ArrAuthorId = 42, ArrInstance = "Arr", Monitored = true, Reason = "Missing" });
        await db.SaveChangesAsync();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        await service.RetryStuckProfilesAsync("Arr", cfg, Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!, default);
        stub.Profile.Should().Be(66);
        stub.Puts.Should().Be(1);
        entry.Property("CurrentProfileId").CurrentValue.Should().Be(66);
    }

    [Fact]
    public async Task CatalogRefreshRetriesHeldProfileOnlyAfterConfigurationIsCorrected()
    {
        using var stub = new ArrStub("radarr") { Profile = 99 };
        stub.ProfilesResponse = """[{"id":7,"name":"HD"},{"id":99,"name":"Any"},{"id":66,"name":"SD"}]""";
        var cfg = Config("radarr", stub.Url);
        cfg.Search.QualityProfileMappings["HD"] = "Missing Target";
        var config = new TorrentarrConfig(); config.ArrInstances["Arr"] = cfg;
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Movies.Add(new()
        {
            ArrId = 42,
            TmdbId = 42,
            ArrInstance = "Arr",
            Monitored = true,
            Reason = "Missing",
            QualityProfileId = 99,
            OriginalProfileId = 7,
            CurrentProfileId = 99,
            ProfileRecoveryBinding = QualityProfileSwitcherService.BindingPrefix(cfg) + "42"
        });
        db.OperationalIssues.Add(new() { ArrInstance = "Arr", SubjectType = "profile", SubjectId = "42", Code = "profile.prepare" });
        await db.SaveChangesAsync();
        var reporter = new Mock<IOperationalIssueReporter>();
        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter.Object);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, reporter.Object, profileSwitcher: switcher);
        await sync.SyncAsync("Arr");
        stub.Puts.Should().Be(0);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "arr.profile.configuration" && i.ArrInstance == "Arr"), It.IsAny<CancellationToken>()), Times.Once);
        cfg.Search.QualityProfileMappings["HD"] = "SD";
        await sync.SyncAsync("Arr");
        stub.Profile.Should().Be(66);
        stub.Puts.Should().Be(2);
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "profile.prepare" && i.SubjectId == "42"), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        (await db.Movies.AsNoTracking().SingleAsync()).CurrentProfileId.Should().Be(66);
    }

    [Theory]
    [InlineData("recreated target", 7, 7, 66, 1, true)]
    [InlineData("stale receipt without issue", 7, 7, 66, 1, true)]
    [InlineData("changed target", 99, 7, 66, 2, true)]
    [InlineData("deleted main", 99, 11, 99, 0, true)]
    [InlineData("new configured main", 11, 11, 66, 1, true)]
    [InlineData("legacy deleted main", 99, 11, 99, 0, true)]
    [InlineData("manual edit", 11, 7, 66, 0, false)]
    [InlineData("different endpoint", 99, 7, 66, 0, false)]
    [InlineData("verified endpoint change", 99, 7, 99, 0, true)]
    [InlineData("verified endpoint change without issue", 99, 7, 99, 0, true)]
    [InlineData("verified endpoint change already searched", 99, 7, 99, 0, true)]
    [InlineData("verified endpoint change already imported", 99, 7, 99, 0, true)]
    [InlineData("legacy unbound already searched", 99, 7, 99, 0, true)]
    [InlineData("legacy unbound already imported", 99, 7, 99, 0, true)]
    [InlineData("endpoint wrong media", 99, 7, 99, 0, false)]
    [InlineData("endpoint changed mapping", 99, 7, 66, 0, false)]
    [InlineData("endpoint external edit", 11, 7, 99, 0, false)]
    [InlineData("endpoint ambiguous mapping", 99, 7, 99, 0, false)]
    [InlineData("ambiguous main", 99, 11, 99, 0, false)]
    [InlineData("restore deleted main", 99, 11, 99, 1, true)]
    public async Task VerifiedCorrectedMappingRepairsOnlyStuckItems(string scenario, int observed, int main, int temp, int puts, bool resolves)
    {
        using var stub = new ArrStub("radarr") { Profile = observed };
        var cfg = Config("radarr", stub.Url);
        var mainDeleted = main == 11;
        stub.ProfilesResponse = mainDeleted
            ? """[{"id":99,"name":"Any"},{"id":66,"name":"SD"},{"id":11,"name":"New Main"},{"id":12,"name":"Other"}]"""
            : (scenario == "recreated target"
                ? """[{"id":7,"name":"HD"},{"id":66,"name":"SD"},{"id":11,"name":"Other"}]"""
                : """[{"id":7,"name":"HD"},{"id":99,"name":"Any"},{"id":66,"name":"SD"},{"id":11,"name":"Other"}]""");
        cfg.Search.QualityProfileMappings.Clear();
        cfg.Search.QualityProfileMappings[mainDeleted ? "New Main" : "HD"] = temp == 99 ? "Any" : "SD";
        if (scenario is "ambiguous main" or "endpoint ambiguous mapping") cfg.Search.QualityProfileMappings["Other"] = "Any";
        var restore = scenario == "restore deleted main";
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var binding = QualityProfileSwitcherService.BindingPrefix(cfg) + "42";
        var oldBinding = QualityProfileSwitcherService.BindingPrefix(Config("radarr", "http://old-arr.invalid"))
            + (scenario == "endpoint wrong media" ? "777" : "42");
        db.Movies.Add(new()
        {
            ArrId = 42,
            TmdbId = 42,
            ArrInstance = "Arr",
            Monitored = true,
            Searched = scenario.EndsWith("already searched", StringComparison.Ordinal),
            HasFile = scenario.EndsWith("already imported", StringComparison.Ordinal),
            Reason = scenario.EndsWith("already imported", StringComparison.Ordinal) ? "None" : "Missing",
            QualityProfileId = observed,
            OriginalProfileId = 7,
            CurrentProfileId = 99,
            ProfileRecoveryBinding = scenario == "legacy deleted main" || scenario.StartsWith("legacy unbound", StringComparison.Ordinal) ? null : scenario == "different endpoint" ? "radarr:other:42"
                : scenario.Contains("endpoint") ? oldBinding : binding
        });
        db.Movies.Add(new() { ArrId = 51, TmdbId = 51, ArrInstance = "Arr", Monitored = true, Reason = "Missing", QualityProfileId = 7 });
        if (!scenario.EndsWith("without issue", StringComparison.Ordinal))
            db.OperationalIssues.Add(new()
            {
                ArrInstance = "Arr",
                SubjectType = "profile",
                SubjectId = "42",
                Code = restore ? "profile.restore" : "profile.prepare",
                FirstObserved = DateTime.UtcNow.AddSeconds(-1),
                LastObserved = DateTime.UtcNow.AddSeconds(-1)
            });
        await db.SaveChangesAsync();
        var reporter = new Mock<IOperationalIssueReporter>();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter.Object);
        await service.RetryStuckProfilesAsync("Arr", cfg, Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!, default);
        stub.Puts.Should().Be(puts);
        stub.Profile.Should().Be(resolves ? (restore ? main : temp) : observed);
        var row = await db.Movies.AsNoTracking().SingleAsync(m => m.ArrId == 42);
        row.OriginalProfileId.Should().Be(resolves ? (restore ? null : main) : 7);
        row.CurrentProfileId.Should().Be(resolves ? (restore ? main : temp) : 99);
        if (resolves && !restore) row.ProfileRecoveryBinding.Should().Be(binding);
        if (!resolves && scenario.StartsWith("endpoint", StringComparison.Ordinal)) row.ProfileRecoveryBinding.Should().Be(oldBinding);
        (await db.Movies.AsNoTracking().SingleAsync(m => m.ArrId == 51)).OriginalProfileId.Should().BeNull();
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == (restore ? "profile.restore" : "profile.prepare") && i.SubjectId == "42"), It.IsAny<CancellationToken>()), resolves ? Times.AtLeastOnce() : Times.Never());
    }

    [Theory]
    [InlineData("startup", 0, true, true, false, true, 1, true)]
    [InlineData("startup", 120, true, true, false, true, 1, true)]
    [InlineData("", 0, true, true, false, true, 0, false)]
    [InlineData("startup:overflow", 0, true, true, false, true, 0, false)]
    [InlineData("", 120, true, true, false, true, 0, false)]
    [InlineData("startup", 0, false, true, false, true, 0, false)]
    [InlineData("startup", 0, true, false, false, true, 0, false)]
    [InlineData("startup", 0, true, true, true, true, 1, false)]
    [InlineData("startup", 0, true, true, false, false, 0, false)]
    public async Task CatalogSyncRetriesOnlyApplicableAggregateStartupProfileRestoration(string subject, int timeout,
        bool forceReset, bool removeAlias, bool rejectPut, bool activeIssue, int puts, bool restored)
    {
        using var stub = new ArrStub("radarr") { Profile = 99 };
        var cfg = Config("radarr", stub.Url);
        cfg.Search.TempProfileResetTimeoutMinutes = timeout;
        var aliasConfig = Config("radarr", stub.Url);
        aliasConfig.Managed = false;
        var runtime = new TorrentarrConfig { ArrInstances = new() { ["Arr"] = cfg, ["Other"] = aliasConfig } };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var binding = QualityProfileSwitcherService.BindingPrefix(cfg) + "42";
        db.Movies.Add(new()
        {
            ArrId = 42,
            TmdbId = 42,
            ArrInstance = "Arr",
            QualityProfileId = 99,
            OriginalProfileId = 7,
            CurrentProfileId = 99,
            ProfileRecoveryBinding = binding
        });
        var alias = new MoviesFilesModel
        {
            ArrId = 42,
            TmdbId = 42,
            ArrInstance = "Other",
            QualityProfileId = 99,
            OriginalProfileId = 7,
            CurrentProfileId = 99,
            ProfileRecoveryBinding = binding
        };
        db.Movies.Add(alias);
        await db.SaveChangesAsync();
        var reporter = new Mock<IOperationalIssueReporter>();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter.Object, runtimeConfig: runtime);
        await service.ForceResetAllTempProfilesAsync("Arr", cfg);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "profile.restore"
            && i.SubjectId.StartsWith("startup:", StringComparison.Ordinal) && i.ArrInstance == "Arr"), It.IsAny<CancellationToken>()), Times.Once());
        var startup = Assert.IsType<OperationalIssueReport>(reporter.Invocations.Single(i => i.Method.Name == nameof(IOperationalIssueReporter.ReportAsync)).Arguments[0]);
        if (subject == "startup") subject = startup.SubjectId;
        stub.Puts.Should().Be(0);
        if (removeAlias) db.Movies.Remove(alias);
        // A healthy search can create a genuinely newer receipt after the startup restore is held.
        stub.Profile = 7;
        db.Movies.Add(new() { ArrId = 51, TmdbId = 51, ArrInstance = "Arr", Monitored = true, QualityProfileId = 7, Reason = "Missing" });
        await db.SaveChangesAsync();
        (await service.SwitchToTempProfilesAsync("Arr", cfg, [new SearchCandidate { ArrId = 51, Reason = "Missing" }])).Should().BeTrue();
        var newer = await db.Movies.AsNoTracking().SingleAsync(m => m.ArrInstance == "Arr" && m.ArrId == 51);
        newer.OriginalProfileId.Should().Be(7);
        (newer.LastProfileSwitchTime > new DateTime(long.Parse(startup.SubjectId.AsSpan("startup:".Length)), DateTimeKind.Utc)).Should().BeTrue();
        stub.Puts.Should().Be(1);
        // A conflict on the newer owner must not block restoration of the older cohort.
        db.Movies.Add(new()
        {
            ArrId = 51,
            TmdbId = 51,
            ArrInstance = "Other",
            OriginalProfileId = 7,
            CurrentProfileId = 99,
            ProfileRecoveryBinding = newer.ProfileRecoveryBinding,
            LastProfileSwitchTime = newer.LastProfileSwitchTime
        });
        cfg.Search.ForceResetTempProfiles = forceReset;
        stub.RejectPut = rejectPut;
        db.OperationalIssues.Add(new()
        {
            ArrInstance = "Arr",
            SubjectType = "profile",
            SubjectId = subject,
            Code = "profile.restore",
            ResolvedAt = activeIssue ? null : DateTime.UtcNow
        });
        // If a targeted failure is also pending, the full restore must not dispatch the same mutation twice.
        if (rejectPut) db.OperationalIssues.Add(new()
        {
            ArrInstance = "Arr",
            SubjectType = "profile",
            SubjectId = "42",
            Code = "profile.restore",
            FirstObserved = DateTime.UtcNow.AddSeconds(-1),
            LastObserved = DateTime.UtcNow.AddSeconds(-1)
        });
        await db.SaveChangesAsync();
        await service.RetryStuckProfilesAsync("Arr", cfg, Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!, default);
        stub.Puts.Should().Be(1 + puts);
        stub.Profile.Should().Be(restored ? 7 : 99);
        var row = await db.Movies.AsNoTracking().SingleAsync(m => m.ArrInstance == "Arr" && m.ArrId == 42);
        var preserved = await db.Movies.AsNoTracking().SingleAsync(m => m.ArrInstance == "Arr" && m.ArrId == 51);
        preserved.OriginalProfileId.Should().Be(newer.OriginalProfileId);
        preserved.CurrentProfileId.Should().Be(newer.CurrentProfileId);
        preserved.ProfileRecoveryBinding.Should().Be(newer.ProfileRecoveryBinding);
        preserved.LastProfileSwitchTime.Should().Be(newer.LastProfileSwitchTime);
        row.OriginalProfileId.Should().Be(restored ? null : 7);
        row.CurrentProfileId.Should().Be(restored ? 7 : 99);
        row.ProfileRecoveryBinding.Should().Be(restored ? null : binding);
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "profile.restore"
            && i.SubjectId == subject && i.ArrInstance == "Arr"), It.IsAny<CancellationToken>()), restored ? Times.Once() : Times.Never());
        if (!removeAlias)
            reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "profile.restore"
                && i.SubjectId == startup.SubjectId), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public async Task BlockedProfileOwnerDoesNotPreventIndependentRecovery(bool startupActive, bool newer, bool prepare)
    {
        using var stub = new ArrStub("radarr") { Profile = prepare ? 7 : 99 };
        var cfg = Config("radarr", stub.Url);
        cfg.Search.SearchMissing = true;
        cfg.Search.TempProfileResetTimeoutMinutes = 0;
        var aliasConfig = Config("radarr", stub.Url);
        aliasConfig.Managed = false;
        var runtime = new TorrentarrConfig { ArrInstances = new() { ["Arr"] = cfg, ["Other"] = aliasConfig } };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var cutoff = DateTime.UtcNow.AddMinutes(-2);
        var startup = "startup:" + cutoff.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var binding = QualityProfileSwitcherService.BindingPrefix(cfg);
        foreach (var instance in new[] { "Arr", "Other" })
            db.Movies.Add(new()
            {
                ArrId = 42,
                TmdbId = 42,
                ArrInstance = instance,
                QualityProfileId = 99,
                OriginalProfileId = 7,
                CurrentProfileId = 99,
                ProfileRecoveryBinding = binding + "42"
            });
        db.Movies.Add(new()
        {
            ArrId = 51,
            TmdbId = 51,
            ArrInstance = "Arr",
            Monitored = true,
            Reason = "Missing",
            QualityProfileId = prepare ? 7 : 99,
            OriginalProfileId = prepare ? null : 7,
            CurrentProfileId = prepare ? null : 99,
            ProfileRecoveryBinding = prepare ? null : binding + "51",
            LastProfileSwitchTime = prepare ? null : newer ? cutoff.AddMinutes(1) : cutoff.AddMinutes(-1)
        });
        if (startupActive)
            db.OperationalIssues.Add(new() { ArrInstance = "Arr", SubjectType = "profile", SubjectId = startup, Code = "profile.restore" });
        db.OperationalIssues.AddRange(
            new OperationalIssue
            {
                ArrInstance = "Arr",
                SubjectType = "profile",
                SubjectId = "42",
                Code = "profile.restore",
                FirstObserved = DateTime.UtcNow.AddSeconds(-1),
                LastObserved = DateTime.UtcNow.AddSeconds(-1)
            },
            new OperationalIssue
            {
                ArrInstance = "Arr",
                SubjectType = "profile",
                SubjectId = "51",
                Code = prepare ? "profile.prepare" : "profile.restore",
                FirstObserved = DateTime.UtcNow.AddSeconds(-1),
                LastObserved = DateTime.UtcNow.AddSeconds(-1)
            });
        await db.SaveChangesAsync();
        var reporter = new Mock<IOperationalIssueReporter>();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter.Object, runtimeConfig: runtime);
        await service.RetryStuckProfilesAsync("Arr", cfg, Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!, default);
        stub.ProfileAndSearchRequests.Should().Equal("profile:51");
        stub.Profile.Should().Be(prepare ? 99 : 7);
        var rows = await db.Movies.AsNoTracking().ToListAsync();
        rows.Where(m => m.ArrId == 42).Should().OnlyContain(m => m.OriginalProfileId == 7 && m.CurrentProfileId == 99);
        rows.Single(m => m.ArrId == 51).OriginalProfileId.Should().Be(prepare ? 7 : null);
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "profile.restore" && i.SubjectId == startup), It.IsAny<CancellationToken>()), Times.Never());
        if (prepare)
            reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "profile.prepare" && i.SubjectId == "51"), It.IsAny<CancellationToken>()), Times.AtLeastOnce());
        else
            reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.Code == "profile.restore" && i.SubjectId == "51"),
                It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce());
    }

    [Fact]
    public async Task HistoricalGroupedProfileRestoreRetainsVerifiedProgressWithoutRestoringANewerReceipt()
    {
        using var stub = new ArrStub("radarr") { Profile = 99 };
        var cfg = Config("radarr", stub.Url);
        var aliasConfig = Config("radarr", stub.Url);
        aliasConfig.Managed = false;
        var runtime = new TorrentarrConfig { ArrInstances = new() { ["Arr"] = cfg, ["Other"] = aliasConfig } };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, runtime);
        var observed = DateTime.UtcNow.AddMinutes(-2);
        var binding = QualityProfileSwitcherService.BindingPrefix(cfg);
        MoviesFilesModel Owner(string instance, int id, DateTime? switched) => new()
        {
            ArrId = id,
            TmdbId = id,
            ArrInstance = instance,
            QualityProfileId = 99,
            OriginalProfileId = 7,
            CurrentProfileId = 99,
            ProfileRecoveryBinding = binding + id,
            LastProfileSwitchTime = switched
        };
        db.Movies.AddRange(Owner("Arr", 42, observed.AddMinutes(-1)), Owner("Other", 42, null),
            Owner("Arr", 51, observed.AddMinutes(-1)), Owner("Arr", 53, observed.AddMinutes(1)));
        foreach (var subject in new[] { "42,51", "51,73", "53,54", "42,unknown", "53" })
            db.OperationalIssues.Add(new()
            {
                ArrInstance = "Arr",
                SubjectType = "profile",
                SubjectId = subject,
                Code = "profile.restore",
                FirstObserved = observed,
                LastObserved = observed
            });
        await db.SaveChangesAsync();
        var profiles = Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!;
        async Task Retry()
        {
            db.ChangeTracker.Clear();
            var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter, runtimeConfig: runtime);
            await service.RetryStuckProfilesAsync("Arr", cfg, profiles, default);
        }
        await Retry();
        stub.ProfileAndSearchRequests.Should().Equal("profile:51");
        (await db.OperationalIssues.AsNoTracking().Where(i => i.SubjectId.Contains(",")).ToListAsync()).Should().OnlyContain(i => i.ResolvedAt == null);
        // Both overlapping scopes preserve the successful owner's exact proof, even across a new context cycle.
        (await db.MaintenanceState.AsNoTracking().CountAsync(s => s.Data == ProfileGroupRecovery.Verified)).Should().Be(2);
        db.ChangeTracker.Clear();
        var recovered = await db.Movies.SingleAsync(m => m.ArrInstance == "Arr" && m.ArrId == 51);
        recovered.OriginalProfileId = 7;
        recovered.CurrentProfileId = 99;
        recovered.ProfileRecoveryBinding = binding + "51";
        recovered.LastProfileSwitchTime = DateTime.UtcNow;
        db.Movies.Remove(await db.Movies.SingleAsync(m => m.ArrInstance == "Other" && m.ArrId == 42));
        await db.SaveChangesAsync();
        stub.Profile = 99;
        await Retry();
        stub.ProfileAndSearchRequests.Should().Equal("profile:51", "profile:42");
        var rows = await db.Movies.AsNoTracking().ToListAsync();
        rows.Single(m => m.ArrId == 42).OriginalProfileId.Should().BeNull();
        rows.Where(m => m.ArrId is 51 or 53).Should().OnlyContain(m => m.OriginalProfileId == 7 && m.CurrentProfileId == 99);
        var groups = await db.OperationalIssues.AsNoTracking().Where(i => i.SubjectId.Contains(",")).ToListAsync();
        groups.Single(i => i.SubjectId == "42,51").ResolvedAt.Should().NotBeNull();
        groups.Where(i => i.SubjectId != "42,51").Should().OnlyContain(i => i.ResolvedAt == null);
        (await db.OperationalIssues.AsNoTracking().SingleAsync(i => i.SubjectId == "53")).ResolvedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(false, 99, true)]
    [InlineData(false, 7, false)]
    [InlineData(true, 7, true)]
    public async Task HistoricalGroupedProfilePreparationVerifiesOnlyCurrentBoundOldReceipts(bool missing, int current, bool recovered)
    {
        using var stub = new ArrStub("radarr") { Profile = current };
        var cfg = Config("radarr", stub.Url);
        var runtime = new TorrentarrConfig { ArrInstances = new() { ["Arr"] = cfg } };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, runtime);
        var observed = DateTime.UtcNow.AddMinutes(-2);
        var binding = QualityProfileSwitcherService.BindingPrefix(cfg);
        foreach (var id in new[] { 42, 51, 53 })
            db.Movies.Add(new()
            {
                ArrId = id,
                TmdbId = id,
                ArrInstance = "Arr",
                Monitored = true,
                HasFile = !missing,
                Reason = missing ? "Missing" : "None",
                QualityProfileId = current,
                OriginalProfileId = 7,
                CurrentProfileId = 99,
                ProfileRecoveryBinding = binding + id,
                LastProfileSwitchTime = id == 53 ? observed.AddMinutes(1) : observed.AddMinutes(-1)
            });
        foreach (var subject in new[] { "42,51", "51,53", "51,73", "42,unknown" })
            db.OperationalIssues.Add(new()
            {
                ArrInstance = "Arr",
                SubjectType = "profile",
                SubjectId = subject,
                Code = "profile.prepare",
                FirstObserved = observed,
                LastObserved = observed
            });
        await db.SaveChangesAsync();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter, runtimeConfig: runtime);
        await service.RetryStuckProfilesAsync("Arr", cfg, Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!, default);
        stub.Puts.Should().Be(missing ? 1 : 0);
        stub.ProfileAndSearchRequests.Should().NotContain("profile:53");
        var groups = await db.OperationalIssues.AsNoTracking().ToListAsync();
        (groups.Single(i => i.SubjectId == "42,51").ResolvedAt != null).Should().Be(recovered);
        groups.Where(i => i.SubjectId != "42,51").Should().OnlyContain(i => i.ResolvedAt == null);
        (await db.MaintenanceState.AsNoTracking().CountAsync(s => s.Data == ProfileGroupRecovery.Prepared)).Should().Be(recovered ? 4 : 0);
    }

    [Theory]
    [InlineData("startup", 99)]
    [InlineData("timeout", 7)]
    [InlineData("mapping", 99)]
    public async Task SafelyRestoredHistoricalPreparationReceiptsCloseOnlyCoveredGroups(string mode, int current)
    {
        using var stub = new ArrStub("radarr") { Profile = current };
        var cfg = Config("radarr", stub.Url);
        cfg.Search.TempProfileResetTimeoutMinutes = 1;
        if (mode == "mapping") cfg.Search.QualityProfileMappings.Clear();
        var runtime = new TorrentarrConfig { ArrInstances = new() { ["Arr"] = cfg } };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, runtime);
        var observed = DateTime.UtcNow.AddMinutes(-2);
        var binding = QualityProfileSwitcherService.BindingPrefix(cfg);
        foreach (var id in new[] { 42, 51, 53 })
            db.Movies.Add(new()
            {
                ArrId = id,
                TmdbId = id,
                ArrInstance = "Arr",
                Monitored = true,
                Reason = "Missing",
                QualityProfileId = current,
                OriginalProfileId = 7,
                CurrentProfileId = 99,
                ProfileRecoveryBinding = binding + id,
                LastProfileSwitchTime = id == 53 ? DateTime.UtcNow.AddSeconds(-5) : observed.AddMinutes(-1)
            });
        foreach (var subject in new[] { "42,51", "51,53", "51,73" })
            db.OperationalIssues.Add(new()
            {
                ArrInstance = "Arr",
                SubjectType = "profile",
                SubjectId = subject,
                Code = "profile.prepare",
                FirstObserved = observed,
                LastObserved = observed
            });
        await db.SaveChangesAsync();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter, runtimeConfig: runtime);
        if (mode == "startup") await service.ForceResetAllTempProfilesAsync("Arr", cfg);
        else if (mode == "timeout") await service.RestoreTimedOutProfilesAsync("Arr", cfg);
        else await service.RetryStuckProfilesAsync("Arr", cfg, Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!, default);
        var rows = await db.Movies.AsNoTracking().ToListAsync();
        rows.Where(m => m.ArrId is 42 or 51).Should().OnlyContain(m => m.OriginalProfileId == null && m.CurrentProfileId == 7);
        var groups = await db.OperationalIssues.AsNoTracking().Where(i => i.SubjectId.Contains(",")).ToListAsync();
        var restored = groups.Single(i => i.SubjectId == "42,51");
        restored.ResolvedAt.Should().NotBeNull();
        restored.Resolution.Should().Contain("safely restored");
        groups.Where(i => i.SubjectId != "42,51").Should().OnlyContain(i => i.ResolvedAt == null);
        (await db.MaintenanceState.AsNoTracking().CountAsync(s => s.Data == ProfileGroupRecovery.PreparationRestored)).Should().Be(4);
        (await db.MaintenanceState.AsNoTracking().CountAsync(s => s.Data == ProfileGroupRecovery.Prepared)).Should().Be(0);
    }

    [Fact]
    public async Task OrdinarySearchDoesNotCertifyHistoricalPreparationWithoutVerifiedCurrentMapping()
    {
        using var stub = new ArrStub("radarr") { Profile = 99 };
        var cfg = Config("radarr", stub.Url);
        cfg.Search.QualityProfileMappings["HD"] = "SD";
        stub.ProfilesResponse = """[{"id":7,"name":"HD"},{"id":99,"name":"Any"},{"id":66,"name":"SD"}]""";
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var observed = DateTime.UtcNow.AddMinutes(-2);
        var binding = QualityProfileSwitcherService.BindingPrefix(cfg);
        foreach (var id in new[] { 42, 51 })
            db.Movies.Add(new()
            {
                ArrId = id,
                TmdbId = id,
                ArrInstance = "Arr",
                QualityProfileId = 99,
                OriginalProfileId = 7,
                CurrentProfileId = 99,
                ProfileRecoveryBinding = binding + id,
                LastProfileSwitchTime = observed.AddMinutes(-1)
            });
        db.OperationalIssues.Add(new()
        {
            ArrInstance = "Arr",
            SubjectType = "profile",
            SubjectId = "42,51",
            Code = "profile.prepare",
            FirstObserved = observed,
            LastObserved = observed
        });
        await db.SaveChangesAsync();
        var reporter = new Mock<IOperationalIssueReporter>();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter.Object);
        (await service.SwitchToTempProfilesAsync("Arr", cfg, [new() { ArrId = 42, Reason = "Missing" }, new() { ArrId = 51, Reason = "Missing" }])).Should().BeTrue();
        stub.Puts.Should().Be(0);
        (await db.MaintenanceState.AsNoTracking().CountAsync(s => s.Data == ProfileGroupRecovery.Prepared)).Should().Be(0);
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.SubjectId == "42,51"), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task GroupedRestoreProofIsNotRetainedWhenReceiptClearFails()
    {
        using var stub = new ArrStub("radarr") { Profile = 99 };
        var cfg = Config("radarr", stub.Url);
        await using var db = new FailingDb(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var observed = DateTime.UtcNow.AddMinutes(-2);
        var binding = QualityProfileSwitcherService.BindingPrefix(cfg);
        foreach (var id in new[] { 42, 51 })
            db.Movies.Add(new()
            {
                ArrId = id,
                TmdbId = id,
                ArrInstance = "Arr",
                QualityProfileId = 99,
                OriginalProfileId = 7,
                CurrentProfileId = 99,
                ProfileRecoveryBinding = binding + id,
                LastProfileSwitchTime = observed.AddMinutes(-1)
            });
        db.OperationalIssues.Add(new()
        {
            ArrInstance = "Arr",
            SubjectType = "profile",
            SubjectId = "42,51",
            Code = "profile.restore",
            FirstObserved = observed,
            LastObserved = observed
        });
        await db.SaveChangesAsync();
        var reporter = new Mock<IOperationalIssueReporter>();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter.Object);
        var profiles = Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!;
        db.FailSaves = true;
        await service.RetryStuckProfilesAsync("Arr", cfg, profiles, default);
        (await db.MaintenanceState.AsNoTracking().CountAsync()).Should().Be(0);
        (await db.Movies.AsNoTracking().ToListAsync()).Should().OnlyContain(m => m.OriginalProfileId == 7);
        reporter.Verify(r => r.ResolveVerifiedAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        db.FailSaves = false; db.ChangeTracker.Clear();
        await service.RetryStuckProfilesAsync("Arr", cfg, profiles, default);
        (await db.MaintenanceState.AsNoTracking().CountAsync(s => s.Data == ProfileGroupRecovery.Verified)).Should().Be(2);
        (await db.Movies.AsNoTracking().ToListAsync()).Should().OnlyContain(m => m.OriginalProfileId == null);
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.SubjectId == "42,51"), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewStartupOrCatalogRecoveryClearsOnlyCoveredStartupScopes(bool restart)
    {
        using var stub = new ArrStub("radarr") { Profile = 99 };
        var cfg = Config("radarr", stub.Url);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTime.UtcNow;
        string Scope(DateTime cutoff) => "startup:" + cutoff.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var older = Scope(now.AddMinutes(-2));
        var latest = Scope(now.AddMinutes(-1));
        var future = Scope(now.AddMinutes(2));
        db.Movies.Add(new()
        {
            ArrId = 42,
            TmdbId = 42,
            ArrInstance = "Arr",
            QualityProfileId = 99,
            OriginalProfileId = 7,
            CurrentProfileId = 99,
            ProfileRecoveryBinding = QualityProfileSwitcherService.BindingPrefix(cfg) + "42",
            LastProfileSwitchTime = now.AddMinutes(-3)
        });
        foreach (var subject in new[] { older, latest, future, "", "startup:9223372036854775808" })
            db.OperationalIssues.Add(new() { ArrInstance = "Arr", SubjectType = "profile", SubjectId = subject, Code = "profile.restore" });
        await db.SaveChangesAsync();
        var reporter = new Mock<IOperationalIssueReporter>();
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter.Object);
        if (restart) await service.ForceResetAllTempProfilesAsync("Arr", cfg);
        else await service.RetryStuckProfilesAsync("Arr", cfg, Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!, default);
        stub.Puts.Should().Be(1);
        foreach (var subject in new[] { older, latest })
            reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "profile.restore" && i.SubjectId == subject), It.IsAny<CancellationToken>()), Times.Once());
        foreach (var subject in new[] { future, "", "startup:9223372036854775808" })
            reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.Code == "profile.restore" && i.SubjectId == subject), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("sonarr", true)]
    [InlineData("sonarr", false)]
    [InlineData("lidarr", true)]
    [InlineData("lidarr", false)]
    [InlineData("readarr", true)]
    [InlineData("readarr", false)]
    public async Task ReconcileDormantBoundProfilesWithoutRemoteWrites(string type, bool identityMatches)
    {
        using var stub = new ArrStub(type) { Profile = 99 };
        var cfg = Config(type, stub.Url);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        object owner = type switch
        {
            "sonarr" => new SeriesFilesModel { ArrId = 42, TvdbId = 42, ArrInstance = "Arr" },
            "lidarr" => new ArtistFilesModel { ArrId = 42, ArrInstance = "Arr" },
            _ => new AuthorFilesModel { ArrId = 42, ArrInstance = "Arr" }
        };
        var media = type == "sonarr" ? "42" : type == "lidarr" ? "artist-42" : "author-42";
        var oldBinding = QualityProfileSwitcherService.BindingPrefix(Config(type, "http://old-arr.invalid"))
            + (identityMatches ? media : "unrelated");
        var entry = db.Add(owner);
        entry.Property("OriginalProfileId").CurrentValue = 7;
        entry.Property("CurrentProfileId").CurrentValue = 99;
        entry.Property("ProfileRecoveryBinding").CurrentValue = oldBinding;
        await db.SaveChangesAsync();

        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        await service.RetryStuckProfilesAsync("Arr", cfg, Newtonsoft.Json.JsonConvert.DeserializeObject<List<QualityProfile>>(stub.ProfilesResponse)!, default);
        stub.Puts.Should().Be(0);
        stub.Profile.Should().Be(99);
        var expected = identityMatches ? QualityProfileSwitcherService.BindingPrefix(cfg) + media : oldBinding;
        var binding = type switch
        {
            "sonarr" => (await db.Series.AsNoTracking().SingleAsync()).ProfileRecoveryBinding,
            "lidarr" => (await db.Artists.AsNoTracking().SingleAsync()).ProfileRecoveryBinding,
            _ => (await db.Authors.AsNoTracking().SingleAsync()).ProfileRecoveryBinding
        };
        binding.Should().Be(expected);
    }

    [Theory]
    [InlineData("original", 1)]
    [InlineData("disabled startup", 1)]
    [InlineData("endpoint changed", 0)]
    [InlineData("media replaced", 0)]
    [InlineData("media changed before put", 0)]
    [InlineData("legacy", 0)]
    [InlineData("manual profile edit", 0)]
    public async Task DisabledProfileSwitchingOnlyRestoresVerifiedIntent(string scenario, int restorePuts)
    {
        using var stub = new ArrStub("radarr");
        using var replacement = new ArrStub("radarr");
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = Config("radarr", stub.Url);
        var candidates = new[] { new SearchCandidate { ArrId = 42, Reason = "Missing" } };
        await using (var before = new TorrentarrDbContext(options))
        {
            await before.Database.EnsureCreatedAsync();
            before.Movies.Add(new() { ArrId = 42, TmdbId = 42, ArrInstance = "Arr" });
            await before.SaveChangesAsync();
            var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, before);
            (await service.SwitchToTempProfilesAsync("Arr", cfg, candidates)).Should().BeTrue();
            stub.Puts.Should().Be(1);
            var row = await before.Movies.SingleAsync();
            row.ProfileRecoveryBinding.Should().Be(QualityProfileSwitcherService.BindingPrefix(cfg) + "42");
            if (scenario == "legacy")
            {
                row.ProfileRecoveryBinding = null;
                await before.SaveChangesAsync();
            }
        }

        cfg.Search.UseTempForMissing = false;
        cfg.Search.ForceResetTempProfiles = false;
        cfg.Search.TempProfileResetTimeoutMinutes = 0;
        if (scenario == "endpoint changed")
        {
            cfg.URI = replacement.Url;
            replacement.Profile = 99;
        }
        if (scenario == "media replaced") stub.MediaOverride = 777;
        if (scenario == "media changed before put") stub.ChangeMediaOnNextSecondRead();
        if (scenario == "manual profile edit") stub.Profile = 11;

        await using var after = new TorrentarrDbContext(options);
        var restarted = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, after);
        (await restarted.SwitchToTempProfilesAsync("Arr", cfg, candidates)).Should().BeTrue();
        stub.Puts.Should().Be(1);
        if (scenario == "disabled startup") await restarted.ForceResetAllTempProfilesAsync("Arr", cfg);
        else await restarted.RestoreTimedOutProfilesAsync("Arr", cfg);
        stub.Puts.Should().Be(1 + restorePuts);
        replacement.Puts.Should().Be(0);
        var final = await after.Movies.AsNoTracking().SingleAsync();
        if (restorePuts == 1)
        {
            final.OriginalProfileId.Should().BeNull();
            final.ProfileRecoveryBinding.Should().BeNull();
            stub.Profile.Should().Be(7);
        }
        else final.OriginalProfileId.Should().Be(7);
    }

    [Fact]
    public async Task FailedIntentSavePreventsRemotePut_AndFailedPutRetainsIntent()
    {
        using var stub = new ArrStub("radarr");
        await using var db = new FailingDb(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Movies.Add(new() { EntryId = 1, ArrId = 42, TmdbId = 42, ArrInstance = "Arr", QualityProfileId = 7, QualityProfileName = "HD" }); await db.SaveChangesAsync();
        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        var candidates = new[] { new SearchCandidate { ArrId = 42, Reason = "Missing" } };
        db.FailSaves = true;
        (await switcher.SwitchToTempProfilesAsync("Arr", Config("radarr", stub.Url), candidates)).Should().BeFalse();
        stub.Puts.Should().Be(0);
        db.FailSaves = false; stub.RejectPut = true;
        (await switcher.SwitchToTempProfilesAsync("Arr", Config("radarr", stub.Url), candidates)).Should().BeFalse();
        db.ChangeTracker.Clear();
        (await db.Movies.SingleAsync()).OriginalProfileId.Should().Be(7);
        var movie = await db.Movies.SingleAsync();
        movie.QualityProfileId.Should().Be(7, "an unconfirmed PUT must not update cached evidence");
        movie.QualityProfileName.Should().Be("HD");
    }

    [Theory]
    [InlineData("radarr", false)]
    [InlineData("sonarr", false)]
    [InlineData("lidarr", false)]
    [InlineData("readarr", false)]
    [InlineData("radarr", true)]
    [InlineData("sonarr", true)]
    [InlineData("lidarr", true)]
    [InlineData("readarr", true)]
    public async Task VerifiedRestorationClosesPreparationIssue_OnlyAfterRecoverySave(string type, bool timedOut)
    {
        using var stub = new ArrStub(type) { RejectPut = true };
        await using var db = new FailingDb(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        object row = type switch
        {
            "radarr" => new MoviesFilesModel { EntryId = 1, ArrId = 42, TmdbId = 42, ArrInstance = "Arr" },
            "sonarr" => new SeriesFilesModel { EntryId = 1, ArrId = 42, TvdbId = 42, ArrInstance = "Arr" },
            "lidarr" => new ArtistFilesModel { EntryId = 1, ArrId = 42, ArrInstance = "Arr" },
            _ => new AuthorFilesModel { EntryId = 1, ArrId = 42, ArrInstance = "Arr" }
        };
        db.Add(row); await db.SaveChangesAsync();
        var resolved = new List<OperationalIssueReport>();
        var reporter = new Moq.Mock<IOperationalIssueReporter>();
        reporter.Setup(r => r.ResolveAsync(Moq.It.IsAny<OperationalIssueReport>(), Moq.It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, CancellationToken>((issue, _) => resolved.Add(issue)).Returns(Task.CompletedTask);
        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter.Object);
        var config = Config(type, stub.Url); config.Search.TempProfileResetTimeoutMinutes = 1;
        (await switcher.SwitchToTempProfilesAsync("Arr", config,
            [new SearchCandidate { ArrId = 42, SeriesId = 42, ArtistId = 42, AuthorId = 42, Reason = "Missing" }])).Should().BeFalse();
        reporter.Verify(r => r.ReportAsync(Moq.It.Is<OperationalIssueReport>(i => i.Code == "profile.prepare" && i.SubjectId == "42"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once);
        var saved = (await db.FindAsync(row.GetType(), 1))!;
        db.Entry(saved).Property("LastProfileSwitchTime").CurrentValue = DateTime.UtcNow.AddHours(-1);
        await db.SaveChangesAsync();
        Task Restore() => timedOut ? switcher.RestoreTimedOutProfilesAsync("Arr", config) : switcher.ForceResetAllTempProfilesAsync("Arr", config);

        stub.Profile = 99;
        await Restore(); // A rejected restoration must not close either report.
        resolved.Should().BeEmpty();
        stub.RejectPut = false; db.FailSaves = true;
        await Restore(); // Arr recovered, but saving that recovery failed.
        stub.Profile.Should().Be(7); resolved.Should().BeEmpty();
        db.FailSaves = false;
        await Restore(); // Verify the original profile and save the recovered state.
        resolved.Should().Contain(i => i.Code == "profile.prepare" && i.ArrInstance == "Arr" && i.SubjectId == "42");
        resolved.Should().Contain(i => i.Code == "profile.restore" && i.SubjectId.StartsWith("owner:42:", StringComparison.Ordinal));
        db.ChangeTracker.Clear();
        db.Entry((await db.FindAsync(row.GetType(), 1))!).Property("OriginalProfileId").CurrentValue.Should().BeNull();
    }

    [Fact]
    public void TargetedInvalidationPreservesOtherClientsAndTorrents()
    {
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        foreach (var (client, hash) in new[] { ("one", "a"), ("two", "a"), ("one", "b") })
        {
            cache.MarkFileFiltered(client, hash); cache.MarkFilePrioritiesApplied(client, hash);
            cache.AddToIgnoreCache(client, hash, TimeSpan.FromHours(1));
        }
        cache.InvalidateTorrent("one", "a");
        cache.IsFileFiltered("one", "a").Should().BeFalse();
        cache.IsInIgnoreCache("one", "a").Should().BeFalse();
        cache.IsFileFiltered("two", "a").Should().BeTrue(); cache.IsFileFiltered("one", "b").Should().BeTrue();
        cache.IsInIgnoreCache("two", "a").Should().BeTrue(); cache.IsInIgnoreCache("one", "b").Should().BeTrue();
    }

    [Theory]
    [InlineData("90.5", 90.5)]
    [InlineData("0", 0)]
    public void ProbeDurationUsesSeconds(string value, double expected) => MediaValidationService.ParseDuration(value).Should().Be(TimeSpan.FromSeconds(expected));
    [Fact]
    public void ProbeDurationRejectsInvalidValues()
    {
        MediaValidationService.ParseDuration("N/A").Should().BeNull(); MediaValidationService.ParseDuration(null).Should().BeNull();
        foreach (var value in new[] { "NaN", "-1", "oops", "Infinity" }) FluentActions.Invoking(() => MediaValidationService.ParseDuration(value)).Should().Throw<InvalidDataException>();
        var type = typeof(MediaValidationService).GetNestedType("FFprobeLatestVersion", System.Reflection.BindingFlags.NonPublic)!;
        var result = JsonSerializer.Deserialize("""{"version":"6.1","bin":{"linux-64":{"ffprobe":"https://example.test/probe.zip"}}}""", type)!;
        type.GetProperty("Version")!.GetValue(result).Should().Be("6.1"); type.GetProperty("Bin")!.GetValue(result).Should().NotBeNull();
    }

    [Fact]
    public async Task ImportConfirmationRequiresMatchingHistoryForCurrentTorrentAndClearQueue()
    {
        using var stub = new ArrStub("radarr");
        var config = new TorrentarrConfig();
        config.ArrInstances.Clear(); config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        config.ArrInstances["Arr"].Category = "movies";
        var submitted = DateTimeOffset.UtcNow.AddSeconds(-5);
        var added = submitted.AddHours(-1);
        config.TorrentClients["qBit"] = new() { Host = "fixture" };
        var torrent = new TorrentInfo
        {
            Hash = "TARGET",
            ClientInstanceId = "qBit",
            EndpointBinding = new string('A', 64),
            AddedOn = added.ToUnixTimeSeconds(),
            Category = "movies",
            SavePath = "/downloads",
            ContentPath = "/downloads/current"
        };
        var client = new Moq.Mock<ITorrentClient>();
        var sibling = new Moq.Mock<ITorrentClient>();
        var registry = new Moq.Mock<ITorrentClientRegistry>();
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, Moq.It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, Moq.It.IsAny<CancellationToken>())).ReturnsAsync([new TorrentFileRecord { Index = 0, Name = "current/movie.mkv", Size = 4, Priority = 1, Progress = 1 }]);
        registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        Task<bool> IsImported(TorrentInfo candidate, DateTimeOffset since) =>
            ProbeUnscopedImportAsync(config, registry.Object, candidate, since);
        (await IsImported(torrent, submitted)).Should().BeFalse();
        stub.ImportHistoryDate = submitted.AddMinutes(-1);
        (await IsImported(torrent, submitted)).Should().BeFalse();
        (await IsImported(torrent, added)).Should().BeTrue();
        stub.ImportHistoryDate = submitted.AddSeconds(1);
        (await IsImported(new() { Hash = "OTHER" }, submitted)).Should().BeFalse();
        stub.QueuedDownloadId = "target";
        (await IsImported(torrent, submitted)).Should().BeFalse();
        stub.QueuedDownloadId = "OTHER";
        (await IsImported(torrent, submitted)).Should().BeTrue();
        stub.CommandInventory = """[{"id":7,"name":"ManualImport","status":"started","body":{"downloadId":"TARGET"}}]""";
        (await IsImported(torrent, submitted)).Should().BeFalse("an active import command cannot prove completion");
        stub.CommandInventory = "[]";
        (await IsImported(torrent, submitted)).Should().BeTrue();

        config.TorrentClients["other"] = new() { Host = "fixture" };
        (await IsImported(torrent, submitted)).Should().BeFalse("unavailable clients cannot establish ownership");
        registry.Setup(r => r.GetClient("other")).Returns(sibling.Object);
        sibling.Setup(c => c.GetTorrentAsync(torrent.Hash, Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentInfo
            {
                Hash = torrent.Hash,
                ClientInstanceId = "other",
                EndpointBinding = new string('B', 64),
                AddedOn = torrent.AddedOn,
                Category = torrent.Category,
                ContentPath = "/different/client/payload"
            });
        (await IsImported(torrent, submitted)).Should().BeFalse("same-hash sibling history cannot confirm this payload");
        sibling.Setup(c => c.GetTorrentAsync(torrent.Hash, Moq.It.IsAny<CancellationToken>())).ReturnsAsync((TorrentInfo?)null);
        (await IsImported(torrent, submitted)).Should().BeTrue();
        stub.ImportDroppedPath = "/different/client/payload";
        (await IsImported(torrent, submitted)).Should().BeFalse("departed sibling evidence still names another payload");
        stub.ImportDroppedPath = "";
        (await IsImported(torrent, submitted)).Should().BeFalse("hash-only history is not attributable");
    }

    [Fact]
    public async Task ExternalDirectoryImportMatchesExactSelectedClientAndMappedPaths()
    {
        using var stub = new ArrStub("radarr");
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        config.ArrInstances["Arr"].Category = "movies";
        var mapped = TestPaths.CreateTempSubdirectory("torrentarr-import-fixture-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(mapped, "Fixture"));
            File.WriteAllText(Path.Combine(mapped, "Fixture", "selected.mkv"), "data");
            File.WriteAllText(Path.Combine(mapped, "Fixture", "other.mkv"), "data");
            config.TorrentClients["qBit"] = new() { Host = "fixture" };
            config.TorrentClients["qBit"].Maintenance.PathMappings = [new() { ClientPath = "/downloads", LocalPath = mapped }];
            var added = DateTimeOffset.UtcNow.AddMinutes(-2);
            var torrent = new TorrentInfo
            {
                Hash = "TARGET",
                ClientInstanceId = "qBit",
                EndpointBinding = new string('A', 64),
                AddedOn = added.ToUnixTimeSeconds(),
                Category = "movies",
                SavePath = "/downloads",
                ContentPath = "/downloads/Fixture"
            };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
            var first = new TorrentFileRecord { Index = 0, Name = "Fixture/selected.mkv", Size = 4, Priority = 1, Progress = 1 };
            var unselected = new TorrentFileRecord { Index = 1, Name = "Fixture/other.mkv", Size = 4, Priority = 0, Progress = 1 };
            var files = new List<TorrentFileRecord> { first, unselected, new() { Index = 2, Name = "Fixture/notes.txt", Size = 4, Priority = 1, Progress = 1 } };
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => files);
            stub.ImportHistoryDate = added.AddSeconds(1);
            Task<bool> IsImported() => ProbeUnscopedImportAsync(config, registry.Object, torrent, added);

            stub.ImportDroppedPath = "/downloads/Fixture/selected.mkv";
            (await IsImported()).Should().BeTrue();
            stub.ImportDroppedPath = Path.Combine(mapped, "Fixture", "selected.mkv");
            (await IsImported()).Should().BeTrue();

            stub.ImportDroppedPath = torrent.ContentPath;
            (await IsImported()).Should().BeFalse("an aggregate folder path cannot prove selected media");
            stub.ImportDroppedPath = "/downloads/Fixture/other.mkv";
            (await IsImported()).Should().BeFalse("unselected file history cannot confirm the selected payload");
            stub.ImportDroppedPath = "/downloads/Fixture/unknown.mkv";
            (await IsImported()).Should().BeFalse("an unrelated file below the content root is not attributable");
            stub.ImportDroppedPath = "/downloads/Fixture/selected.mkv";
            unselected.Priority = 1;
            (await IsImported()).Should().BeFalse("one event cannot claim the entire selected pack");
            unselected.Priority = 0;
            var sibling = new Mock<ITorrentClient>();
            sibling.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TorrentInfo
                {
                    Hash = torrent.Hash,
                    ClientInstanceId = "other",
                    EndpointBinding = new string('B', 64),
                    AddedOn = torrent.AddedOn,
                    Category = torrent.Category,
                    ContentPath = "/different/Fixture"
                });
            config.TorrentClients["other"] = new() { Host = "fixture" };
            registry.Setup(r => r.GetClient("other")).Returns(sibling.Object);
            (await IsImported()).Should().BeFalse("an independent same-hash client still makes unscoped evidence ambiguous");
            config.TorrentClients.Remove("other");
            files.Clear();
            (await IsImported()).Should().BeFalse("missing file inventory does not imply completion");
        }
        finally { Directory.Delete(mapped, recursive: true); }
    }

    // Every independent unscoped scenario starts without evidence from the preceding probe.
    private static async Task<bool> ProbeUnscopedImportAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        TorrentInfo torrent, DateTimeOffset since)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry, db);
        var imported = await service.IsImportedAsync(torrent, "movies", since);
        if (imported)
        {
            var receipt = await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == ImportPlanReceipt.Key(torrent));
            ImportPlanReceipt.Parse(receipt.Data).State.Should().Be("confirmed");
            service = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry, db);
            (await service.IsImportedAsync(torrent, "movies", since)).Should().BeTrue("the exact saved receipt remains valid after service restart");
        }
        return imported;
    }

    [Fact]
    public async Task OwnerReconciliationRepairsFreeSpaceRowsAndClearsOnlyOldOwnerState()
    {
        var config = new TorrentarrConfig(); config.ArrInstances.Clear();
        config.ArrInstances["Radarr-Movies"] = new() { Category = "movies", Type = "radarr", MatchSubcategories = true };
        config.ArrInstances["Radarr-Other"] = new() { Category = "other", Type = "radarr" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.TorrentLibrary.Add(new()
        {
            Hash = "a",
            QbitInstance = "qBit",
            Category = "movies/4k",
            ClientCategory = "movies/4k",
            ClientEndpointBinding = new string('A', 64),
            TorrentAddedOn = 1,
            FreeSpacePaused = true,
            Imported = true,
            AllowedSeeding = true,
            ImportScanPath = ImportScanIdentity.PathKey("/movie"),
            ImportScanAtTicks = DateTimeOffset.UtcNow.UtcTicks
        });
        db.TorrentLibrary.Add(new()
        {
            Hash = "a",
            QbitInstance = "other-client",
            Category = "other",
            ClientEndpointBinding = new string('B', 64),
            TorrentAddedOn = 1,
            ImportScanPath = ImportScanIdentity.PathKey("/movie"),
            ImportScanAtTicks = DateTimeOffset.UtcNow.UtcTicks
        });
        await db.SaveChangesAsync();
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        cache.MarkFileFiltered("qBit", "a");
        var torrent = new Torrentarr.Core.Models.TorrentInfo { Hash = "a", Category = "movies/4k", ClientInstanceId = "qBit", AddedOn = 1, EndpointBinding = new string('A', 64) };
        var client = new Moq.Mock<Torrentarr.Core.Interfaces.ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, Moq.It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Moq.Mock<Torrentarr.Core.Interfaces.ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config, cache);
        var ensure = typeof(TorrentProcessor).GetMethod("EnsureTorrentInDatabaseAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)ensure.Invoke(processor, [torrent, "movies", CancellationToken.None, null])!;
        var row = await db.TorrentLibrary.SingleAsync(item => item.QbitInstance == "qBit");
        row.Category.Should().Be("movies"); row.ArrInstance.Should().Be("Radarr-Movies"); row.Imported.Should().BeFalse();
        row.FreeSpacePaused.Should().BeTrue(); row.AllowedSeeding.Should().BeFalse();
        row.ImportScanAtTicks.Should().BeNull(); (await db.TorrentLibrary.SingleAsync(item => item.QbitInstance == "other-client")).ImportScanAtTicks.Should().NotBeNull();
        row.Imported = true; await db.SaveChangesAsync(); torrent.Category = "other";
        await (Task)ensure.Invoke(processor, [torrent, "other", CancellationToken.None, null])!;
        row.ArrInstance.Should().Be("Radarr-Other"); row.Imported.Should().BeFalse();
    }

    [Fact]
    public async Task FullCommandQueueDoesNotPrepareProfiles_AndOnlySubmittedPlansArePrepared()
    {
        using var stub = new ArrStub("radarr");
        var config = new TorrentarrConfig(); config.Settings.SearchLoopDelay = 1; config.ArrInstances.Clear(); config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        config.ArrInstances["Arr"].Search.SearchLimit = 1;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.Movies.AddRange(new MoviesFilesModel { EntryId = 1, ArrId = 42, TmdbId = 42, ArrInstance = "Arr", QualityProfileId = 7 }, new MoviesFilesModel { EntryId = 2, ArrId = 43, TmdbId = 43, ArrInstance = "Arr", QualityProfileId = 7 });
        await db.SaveChangesAsync();
        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        var candidates = new[] { new SearchCandidate { ArrId = 42, Type = "Movie", Reason = "Missing" }, new SearchCandidate { ArrId = 43, Type = "Movie", Reason = "Missing" } };
        var full = new CapacityExecutor(config, db, switcher, () => 1);
        (await full.ExecuteSearchesAsync("Arr", candidates)).SearchesTriggered.Should().Be(0); stub.Puts.Should().Be(0);
        stub.ProfileAndSearchRequests.Should().BeEmpty();
        var checks = 0;
        var one = new CapacityExecutor(config, db, switcher, () => ++checks <= 2 ? 0 : 1);
        (await one.ExecuteSearchesAsync("Arr", candidates)).SearchesTriggered.Should().Be(1); stub.Puts.Should().Be(1);
        stub.ProfileAndSearchRequests.Should().Equal("profile:42", "search:42");
        (await db.Movies.SingleAsync(m => m.ArrId == 43)).OriginalProfileId.Should().BeNull();
        (await db.Movies.SingleAsync(m => m.ArrId == 43)).Searched.Should().BeFalse();
    }

    [Fact]
    public async Task FailedProfilePreparationSkipsOnlyItsSearchPlan()
    {
        using var stub = new ArrStub("radarr") { RejectId = 42 };
        var config = new TorrentarrConfig(); config.Settings.SearchLoopDelay = 1; config.ArrInstances.Clear(); config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.Movies.AddRange(new MoviesFilesModel { EntryId = 1, ArrId = 42, TmdbId = 42, ArrInstance = "Arr", QualityProfileId = 7 }, new MoviesFilesModel { EntryId = 2, ArrId = 43, TmdbId = 43, ArrInstance = "Arr", QualityProfileId = 7 }); await db.SaveChangesAsync();
        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        var executor = new CapacityExecutor(config, db, switcher, () => 0);
        var result = await executor.ExecuteSearchesAsync("Arr", [new SearchCandidate { ArrId = 42, Type = "Movie", Reason = "Missing" }, new SearchCandidate { ArrId = 43, Type = "Movie", Reason = "Missing" }]);
        result.SearchesTriggered.Should().Be(1); result.Errors.Should().ContainSingle(); result.LoopCompleted.Should().BeFalse();
        stub.ProfileAndSearchRequests.Should().Equal("profile:42", "profile:43", "search:43");
        db.ChangeTracker.Clear();
        (await db.Movies.SingleAsync(m => m.ArrId == 42)).Searched.Should().BeFalse();
        (await db.Movies.SingleAsync(m => m.ArrId == 42)).OriginalProfileId.Should().Be(7);
        (await db.Movies.SingleAsync(m => m.ArrId == 43)).Searched.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingCurrentOrTemporaryProfilePreventsSearchWithoutCreatingIntent(bool missingCurrent)
    {
        using var stub = new ArrStub("radarr")
        {
            ProfilesResponse = missingCurrent ? """[{"id":99,"name":"Any"}]""" : """[{"id":7,"name":"HD"}]"""
        };
        var config = new TorrentarrConfig();
        config.ArrInstances.Clear();
        config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.Movies.Add(new() { EntryId = 1, ArrId = 42, TmdbId = 42, ArrInstance = "Arr", QualityProfileId = 7 });
        await db.SaveChangesAsync();

        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        var executor = new CapacityExecutor(config, db, switcher, () => 0);
        var result = await executor.ExecuteSearchesAsync("Arr", [new SearchCandidate { ArrId = 42, Type = "Movie", Reason = "Missing" }]);
        result.SearchesTriggered.Should().Be(0);
        result.Errors.Should().ContainSingle().Which.Should().Contain("temporary profile preparation failed");
        stub.ProfileAndSearchRequests.Should().BeEmpty();

        db.ChangeTracker.Clear();
        var movie = await db.Movies.SingleAsync();
        movie.QualityProfileId.Should().Be(7);
        movie.OriginalProfileId.Should().BeNull();
        movie.LastProfileSwitchTime.Should().BeNull();
        movie.Searched.Should().BeFalse();
    }

    [Fact]
    public async Task ManualChangeBetweenInspectionAndPutIsPreserved()
    {
        using var stub = new ArrStub("radarr") { ChangeOnSecondRead = true };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Movies.Add(new() { EntryId = 1, ArrId = 42, TmdbId = 42, ArrInstance = "Arr", QualityProfileId = 7 }); await db.SaveChangesAsync();
        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db);
        (await switcher.SwitchToTempProfilesAsync("Arr", Config("radarr", stub.Url), [new SearchCandidate { ArrId = 42, Reason = "Missing" }])).Should().BeFalse();
        stub.Profile.Should().Be(11); stub.Puts.Should().Be(0);
        db.ChangeTracker.Clear(); (await db.Movies.SingleAsync()).OriginalProfileId.Should().Be(7);
    }

    private sealed class CapacityExecutor(TorrentarrConfig config, TorrentarrDbContext db, QualityProfileSwitcherService switcher, Func<int> active)
        : SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db, switcher)
    {
        public override Task<int> GetActiveCommandCountAsync(string instanceName, CancellationToken ct = default) => Task.FromResult(active());
    }

    private static ArrInstanceConfig Config(string type, string url) => new() { Type = type, URI = url, APIKey = "test", Search = new() { UseTempForMissing = true, ForceResetTempProfiles = true, ProfileSwitchRetryAttempts = 1, QualityProfileMappings = new() { ["HD"] = "Any" } } };
    private sealed class FailingDb(DbContextOptions<TorrentarrDbContext> options) : TorrentarrDbContext(options)
    {
        public bool FailSaves { get; set; }
        public override Task<int> SaveChangesAsync(CancellationToken ct = default) => FailSaves ? throw new IOException("simulated save failure") : base.SaveChangesAsync(ct);
    }

    private sealed class ArrStub : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _loop;
        public string Url { get; }
        public int Profile = 7;
        public int Puts;
        public string ProfilesResponse = """[{"id":7,"name":"HD"},{"id":99,"name":"Any"}]""";
        public List<string> ProfileAndSearchRequests { get; } = [];
        public bool RejectPut;
        public bool ApplyWithFailedReceipt;
        public bool ExplicitExternalAlbum;
        public bool DuplicateAlbumProbe;
        public int RejectId;
        public bool ChangeOnSecondRead;
        private int _profileReads;
        public DateTimeOffset? ImportHistoryDate;
        public int? MediaOverride;
        private int? _changeMediaAt;
        public void ChangeMediaOnNextSecondRead() => _changeMediaAt = _profileReads + 2;
        public string ImportDroppedPath = "/downloads/current/movie.mkv";
        public string? QueuedDownloadId;
        public string CommandInventory = "[]";
        public string? MediaResponse;
        public ArrStub(string type)
        {
            _listener = LoopbackHttpListener.Start(out var port);
            Url = $"http://127.0.0.1:{port}";
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { break; }
                    var path = context.Request.Url!.AbsolutePath;
                    var itemId = int.TryParse(path.AsSpan(path.LastIndexOf('/') + 1), out var id) ? id : 42;
                    if (context.Request.HttpMethod == "GET" && path.EndsWith("/movie/42") && ++_profileReads == 2 && ChangeOnSecondRead) Profile = 11;
                    if (_profileReads == _changeMediaAt) MediaOverride = 777;
                    var body = path == "/api" ? """{"current":"v3"}""" : path.EndsWith("qualityprofile") ? ProfilesResponse
                        : path.EndsWith("system/status") ? """{"version":"4.0.0"}"""
                        : $"{{\"id\":{itemId},\"tmdbId\":{MediaOverride ?? itemId},\"tvdbId\":{itemId},\"foreignArtistId\":\"artist-{itemId}\",\"foreignAuthorId\":\"author-{itemId}\",\"qualityProfileId\":{Profile},\"title\":\"Item\",\"tags\":[3],\"metadataProfileId\":1}}";
                    if (type == "lidarr" && path.EndsWith("/artist"))
                        body = JsonSerializer.Serialize(new[] {
                            new { id = 42, artistName = "Fixture", monitored = true, qualityProfileId = Profile },
                            new { id = 52, artistName = "Other", monitored = true, qualityProfileId = 7 }
                        });
                    if (type == "lidarr" && path.EndsWith("/album"))
                    {
                        (int Id, int Artist, int? Explicit)[] templates = [(101, 42, null), (102, 42, 7),
                            (103, 42, ExplicitExternalAlbum ? 99 : null), (104, 52, null), (105, 42, null)];
                        var artistFilter = context.Request.QueryString["artistId"];
                        var selected = templates.Where(a => artistFilter == null || a.Artist.ToString() == artistFilter).ToArray();
                        if (artistFilter != null && DuplicateAlbumProbe) selected = [.. selected, selected[0]];
                        body = JsonSerializer.Serialize(selected.Select(a => new
                        {
                            id = a.Id,
                            artistId = a.Artist,
                            qualityProfileId = a.Explicit,
                            artist = new { id = a.Artist, qualityProfileId = a.Artist == 42 ? Profile : 7 },
                            foreignAlbumId = $"album-{a.Id}",
                            statistics = new { trackFileCount = 0, percentOfTracks = 0 },
                            title = $"Fixture {a.Id}",
                            monitored = a.Id != 105 || !ExplicitExternalAlbum
                        }));
                    }
                    if (type == "lidarr" && path.EndsWith("/track")) body = "[]";
                    if (type == "readarr" && path.EndsWith("/author"))
                        body = JsonSerializer.Serialize(new[] { new { id = 42, authorName = "Fixture author",
                            monitored = true, qualityProfileId = Profile } });
                    if (type == "readarr" && path.EndsWith("/book")) body = "[]";
                    if (path.EndsWith("/movie"))
                        body = JsonSerializer.Serialize(new[] { new { id = 42, tmdbId = 42, title = "Fixture movie",
                            year = 2000, monitored = true, qualityProfileId = Profile, hasFile = false, minimumAvailability = "announced" } });
                    if (path.EndsWith("/series"))
                        body = JsonSerializer.Serialize(new[] {
                            new { id = 42, tvdbId = 42, title = "Fixture series", monitored = true, qualityProfileId = Profile },
                            new { id = 52, tvdbId = 52, title = "Other series", monitored = true, qualityProfileId = 7 }
                        });
                    if (path.EndsWith("/episode"))
                    {
                        var seriesId = int.Parse(context.Request.QueryString["seriesId"]!);
                        body = JsonSerializer.Serialize(new[] { new { id = seriesId + 1, seriesId, title = "Fixture episode",
                            monitored = true, seasonNumber = 1, episodeNumber = 1, hasFile = false, airDateUtc = "2000-01-01T00:00:00Z" } });
                    }
                    if (path.EndsWith("/remotepathmapping")) body = "[]";
                    if (path.EndsWith("/history/since"))
                        body = ImportHistoryDate is { } date
                            ? JsonSerializer.Serialize(new[] { new { id = 1, movieId = 1, downloadId = "TARGET", eventType = "downloadFolderImported", date, data = new { droppedPath = ImportDroppedPath } } })
                            : "[]";
                    if (path.EndsWith("/queue"))
                    {
                        var records = QueuedDownloadId is { } downloadId
                            ? new[] { new { id = 1, downloadId, trackedDownloadState = "importPending" } }
                            : [];
                        body = JsonSerializer.Serialize(new { page = 1, pageSize = 1000, totalRecords = records.Length, records });
                    }
                    if (context.Request.HttpMethod == "GET" && path.EndsWith("/movie/42") && MediaResponse != null) body = MediaResponse;
                    if (context.Request.HttpMethod == "GET" && path.EndsWith("/command")) body = CommandInventory;
                    if (context.Request.HttpMethod == "POST" && path == "/api/v3/command")
                    {
                        using var command = await JsonDocument.ParseAsync(context.Request.InputStream);
                        var movieId = command.RootElement.GetProperty("movieIds")[0].GetInt32();
                        ProfileAndSearchRequests.Add($"search:{movieId}");
                        body = JsonSerializer.Serialize(new { id = movieId, status = "queued" });
                    }
                    if (context.Request.HttpMethod == "PUT")
                    {
                        Puts++;
                        ProfileAndSearchRequests.Add($"profile:{itemId}");
                        using var reader = new StreamReader(context.Request.InputStream);
                        var raw = await reader.ReadToEndAsync();
                        if (RejectPut || RejectId != 0 && path.EndsWith("/" + RejectId)) context.Response.StatusCode = 400;
                        else
                        {
                            Profile = JsonDocument.Parse(raw).RootElement.GetProperty("qualityProfileId").GetInt32();
                            if (ApplyWithFailedReceipt) context.Response.StatusCode = 503;
                            body = raw;
                        }
                    }
                    var bytes = Encoding.UTF8.GetBytes(body); context.Response.ContentType = "application/json"; context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes); context.Response.Close();
                }
            });
        }
        public void Dispose() { _listener.Close(); _loop.GetAwaiter().GetResult(); }
    }
}

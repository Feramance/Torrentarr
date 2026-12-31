using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class ArrSyncSearchProgressTests
{
    [Fact]
    public async Task SonarrSuspectEmptyEpisodeInventoryCannotCertifyFreshRecoveryCoverage()
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig(); config.ArrInstances["Test"] = new() { Type = "sonarr", URI = api.Url, Category = "series" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        (await sync.SyncWithEvidenceAsync("Test")).CompleteSonarrInventory.Should().BeTrue();
        (await db.Episodes.AsNoTracking().ToListAsync()).Should().ContainSingle();
        api.Responses["episode"] = "[]";
        db.ChangeTracker.Clear();
        var result = await sync.SyncWithEvidenceAsync("Test");
        result.CompleteSonarrInventory.Should().BeFalse();
        (await db.Episodes.AsNoTracking().ToListAsync()).Should().ContainSingle("suspect empty results preserve the prior row without proving current coverage");
    }

    [Theory]
    [InlineData("sonarr", "episodefilesmodel")]
    [InlineData("lidarr", "trackfilesmodel")]
    public async Task IdenticalSync_RefreshesObservationWithoutRewritingCatalog(string type, string table)
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = type, URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var idSql = "SELECT entryid AS Value FROM " + table;
        var id = await db.Database.SqlQueryRaw<int>(idSql).SingleAsync();
        var changes = await db.Database.SqlQueryRaw<int>("SELECT total_changes() AS Value").SingleAsync();
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Database.SqlQueryRaw<int>(idSql).SingleAsync()).Should().Be(id);
        // Only the start and completion of the catalog observation should be written.
        (await db.Database.SqlQueryRaw<int>("SELECT total_changes() AS Value").SingleAsync()).Should().Be(changes + 2);
        (await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey("Test"), default))
            .Should().Match<SearchCatalogState>(observation => observation.Ready);
        if (type == "lidarr") (await db.Tracks.SingleAsync()).ArrId.Should().Be(1);
        else
        {
            api.EpisodeAirDate = null;
            db.ChangeTracker.Clear();
            await sync.SyncAsync("Test");
            (await db.Episodes.SingleAsync()).Reason.Should().Be("NotAvailable");
            api.EpisodeAirDate = "2000-01-01T00:00:00Z";
            db.ChangeTracker.Clear();
            await sync.SyncAsync("Test");
            (await db.Episodes.SingleAsync()).Reason.Should().Be("Missing");
            (await db.Episodes.SingleAsync()).Searched.Should().BeFalse();
        }
    }

    [Fact]
    public async Task SonarrRefreshesSeriesTitlesAndReleasesCompletedSeriesEpisodeTracking()
    {
        using var api = new ArrSyncStub();
        api.Responses["series"] = """[{"id":1,"tvdbId":1,"title":"Renamed","monitored":true,"qualityProfileId":1},{"id":2,"tvdbId":2,"title":"Second","monitored":true,"qualityProfileId":1}]""";
        api.Responses["episode:1"] = """[{"id":11,"seriesId":1,"title":"Episode A","monitored":true,"seasonNumber":1,"episodeNumber":1,"airDateUtc":"2000-01-01T00:00:00Z","hasFile":false}]""";
        api.Responses["episode:2"] = """[{"id":21,"seriesId":2,"title":"Episode B","monitored":true,"seasonNumber":1,"episodeNumber":1,"airDateUtc":"2000-01-01T00:00:00Z","hasFile":false}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "sonarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        db.Series.Add(new SeriesFilesModel { EntryId = 1, ArrId = 1, TvdbId = 1, ArrInstance = "Test", Title = "Old title" });
        db.Episodes.Add(new EpisodeFilesModel { EntryId = 1, ArrId = 11, SeriesId = 1, ArrSeriesId = 1, ArrInstance = "Test", SeriesTitle = "Old title" });
        db.Episodes.Add(new EpisodeFilesModel { EntryId = 2, ArrId = 99, SeriesId = 1, ArrSeriesId = 1, ArrInstance = "Test" });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var reads = 0;
        var earlierTracked = -1;
        api.OnRead = route =>
        {
            if (route == "episode" && Interlocked.Increment(ref reads) == 2)
                earlierTracked = db.ChangeTracker.Entries<EpisodeFilesModel>().Count(e => e.Entity.ArrSeriesId == 1);
        };
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        reads.Should().Be(2);
        earlierTracked.Should().Be(0);
        db.ChangeTracker.Entries<EpisodeFilesModel>().Should().BeEmpty();
        (await db.Series.AsNoTracking().SingleAsync(s => s.ArrId == 1)).Title.Should().Be("Renamed");
        var stored = await db.Episodes.AsNoTracking().OrderBy(e => e.ArrId).ToArrayAsync();
        stored.Select(e => e.ArrId).Should().Equal(11, 21);
        stored[0].EntryId.Should().Be(1);
        stored[0].SeriesTitle.Should().Be("Renamed");
        stored[1].SeriesTitle.Should().Be("Second");
        api.Responses["series"] = """[{"id":1,"tvdbId":1,"monitored":true,"qualityProfileId":1},{"id":2,"tvdbId":2,"title":"Second","monitored":true,"qualityProfileId":1}]""";
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        (await db.Series.AsNoTracking().SingleAsync(s => s.ArrId == 1)).Title.Should().Be("Renamed");
        (await db.Episodes.AsNoTracking().SingleAsync(e => e.ArrId == 11)).SeriesTitle.Should().Be("Renamed");
    }

    [Fact]
    public async Task RadarrStagedRefreshRetainsOnlyChangedCatalogRowsAndRejectsLateDuplicate()
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig(); config.ArrInstances["Test"] = new() { Type = "radarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        config.ArrInstances["Test"].Search.SearchMissing = true;
        config.ArrInstances["Test"].Search.Ombi = new OmbiConfig { SearchOmbiRequests = true, OmbiURI = "http://fixture", OmbiAPIKey = "fixture" };
        var service = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        string Catalog(IEnumerable<int> ids, bool rename = false) => JsonSerializer.Serialize(ids.Select(id => new
        {
            id,
            tmdbId = id,
            title = rename && id == 10 ? "Renamed" : $"Movie {id}",
            monitored = true,
            year = 2000,
            qualityProfileId = 1,
            hasFile = false
        }));
        api.Responses["movie"] = Catalog(Enumerable.Range(1, 1500));
        await service.SyncAsync("Test"); db.ChangeTracker.Clear();
        var original = await db.Movies.SingleAsync(item => item.TmdbId == 11);
        original.IsRequest = true; await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var id = original.EntryId;
        api.Responses["movie"] = Catalog(Enumerable.Range(1, 1499).Append(1501), rename: true);
        await service.SyncAsync("Test");
        db.ChangeTracker.Entries<MoviesFilesModel>().Select(entry => entry.Entity.TmdbId).Should().BeEquivalentTo(new[] { 10, 1501 });
        (await db.Movies.AsNoTracking().CountAsync()).Should().Be(1500);
        var retained = await db.Movies.AsNoTracking().SingleAsync(item => item.TmdbId == 11);
        retained.EntryId.Should().Be(id); retained.IsRequest.Should().BeTrue();
        (await db.Movies.AsNoTracking().SingleAsync(item => item.TmdbId == 10)).Title.Should().Be("Renamed");
        db.ChangeTracker.Clear();
        api.Responses["movie"] = Catalog(Enumerable.Range(1, 1500).Append(1));
        Func<Task> sync = () => service.SyncAsync("Test");
        await sync.Should().ThrowAsync<IOException>();
        (await db.Movies.AsNoTracking().CountAsync()).Should().Be(1500);
        (await db.Movies.AsNoTracking().SingleAsync(item => item.TmdbId == 10)).Title.Should().Be("Renamed");
        (await db.Movies.AsNoTracking().AnyAsync(item => item.TmdbId == 1501)).Should().BeTrue();
    }

    [Fact]
    public async Task RadarrStagedCatalogueResetsPartialStreamBeforeMetadataFallback()
    {
        using var api = new ArrSyncStub();
        var filler = new string('x', 80_000);
        api.Responses["movie"] = """[{"id":1,"tmdbId":1,"title":"First","monitored":true,"year":2000,"qualityProfileId":1,"hasFile":false,"ignored":"__FILLER__"},{"id":2,"tmdbId":2,"title":"Second","monitored":true,"year":2000,"qualityProfileId":1,"hasFile":true,"movieFileId":22,"movieFile":{"id":22,"movieId":2,"customFormatScore":2,"qualityCutoffNotMet":false,"quality":{"$id":"quality","quality":{"id":1}}}},{"id":3,"tmdbId":3,"title":"Third","monitored":true,"year":2000,"qualityProfileId":1,"hasFile":true,"movieFileId":33,"movieFile":{"id":33,"movieId":3,"customFormatScore":3,"qualityCutoffNotMet":false,"quality":{"$ref":"quality"}}}]""".Replace("__FILLER__", filler, StringComparison.Ordinal);
        api.Responses["moviefile"] = "[]";
        var config = new TorrentarrConfig(); config.ArrInstances["Test"] = new() { Type = "radarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        (await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test")).Should().BeTrue();
        var stored = await db.Movies.AsNoTracking().OrderBy(item => item.TmdbId).ToArrayAsync();
        stored.Select(item => item.TmdbId).Should().Equal(1, 2, 3);
        stored.Select(item => item.CustomFormatScore).Should().Equal(null, 2, 3);
        stored[1].QualityMet.Should().BeTrue(); stored[2].QualityMet.Should().BeTrue();
    }

    [Fact]
    public async Task RadarrStagedInstalledFilesDiscardAllPartialEvidenceAfterDuplicate()
    {
        using var api = new ArrSyncStub();
        api.Responses["movie"] = """[{"id":1,"tmdbId":1,"title":"Movie","monitored":true,"year":2000,"qualityProfileId":1,"hasFile":true,"movieFileId":11,"movieFile":{"id":11,"movieId":1,"customFormatScore":2,"qualityCutoffNotMet":false}}]""";
        api.Responses["moviefile"] = """[{"id":11,"movieId":1,"customFormatScore":99,"qualityCutoffNotMet":true},{"id":11,"movieId":1,"customFormatScore":98,"qualityCutoffNotMet":true}]""";
        var config = new TorrentarrConfig(); config.ArrInstances["Test"] = new() { Type = "radarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var stored = await db.Movies.AsNoTracking().SingleAsync();
        stored.MovieFileId.Should().Be(11); stored.CustomFormatScore.Should().Be(2); stored.QualityMet.Should().BeTrue();
    }

    [Fact]
    public async Task ReadarrStagedRefreshTracksOnlyChangedBooksAndPreservesCurrentIdentity()
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig(); config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var service = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        string Catalog(IEnumerable<int> ids, bool rename = false) => JsonSerializer.Serialize(ids.Select(id => new
        {
            id,
            foreignBookId = $"book-{id}",
            title = rename && id == 10 ? "Renamed" : $"Book {id}",
            monitored = true,
            authorId = 1,
            releaseDate = "2000-01-01T00:00:00Z",
            statistics = new { bookFileCount = 0 }
        }));
        api.Responses["book"] = Catalog(Enumerable.Range(1, 1500));
        api.Responses["bookfile:1"] = "[]";
        await service.SyncAsync("Test"); db.ChangeTracker.Clear();
        var original = await db.Books.SingleAsync(item => item.ArrId == 11);
        original.IsRequest = true; await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var id = original.EntryId;
        api.Responses["book"] = Catalog(Enumerable.Range(1, 1499).Append(1501), rename: true);
        await service.SyncAsync("Test");
        db.ChangeTracker.Entries<BookFilesModel>().Select(entry => entry.Entity.ArrId).Should().BeEquivalentTo(new[] { 10, 1501 });
        (await db.Books.AsNoTracking().CountAsync()).Should().Be(1500);
        var retained = await db.Books.AsNoTracking().SingleAsync(item => item.ArrId == 11);
        retained.EntryId.Should().Be(id); retained.IsRequest.Should().BeTrue();
        (await db.Books.AsNoTracking().SingleAsync(item => item.ArrId == 10)).Title.Should().Be("Renamed");
    }

    [Fact]
    public async Task ReadarrStagedFileEvidencePreservesFirstFileOrderAndAnyCutoff()
    {
        using var api = new ArrSyncStub();
        api.Responses["book"] = """[{"id":1,"foreignBookId":"book","title":"Book","monitored":true,"authorId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"bookFileCount":2},"hasFile":true}]""";
        api.Responses["bookfile:1"] = """[{"id":22,"bookId":1,"authorId":1,"customFormatScore":7,"customFormats":[{"name":"First"}],"qualityCutoffNotMet":false},{"id":11,"bookId":1,"authorId":1,"customFormatScore":99,"customFormats":[{"name":"Second"}],"qualityCutoffNotMet":true}]""";
        var config = new TorrentarrConfig(); config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var stored = await db.Books.AsNoTracking().SingleAsync();
        stored.HasFile.Should().BeTrue(); stored.BookFileId.Should().Be(22); stored.CustomFormatScore.Should().Be(7);
        stored.CustomFormatNames.Should().Equal("First"); stored.QualityMet.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadarrAuthorStageRollsBackLateInvalidEvidenceOrRestartsMetadataPass(bool invalid)
    {
        using var api = new ArrSyncStub();
        api.Responses["author"] = """[{"id":1,"foreignAuthorId":"one","authorName":"One","monitored":true,"qualityProfileId":1},{"id":2,"foreignAuthorId":"two","authorName":"Two","monitored":true,"qualityProfileId":1}]""";
        api.Responses["book"] = """[{"id":1,"foreignBookId":"one","authorId":1,"monitored":true,"statistics":{"bookFileCount":1}},{"id":2,"foreignBookId":"two","authorId":2,"monitored":true,"statistics":{"bookFileCount":2}}]""";
        api.Responses["bookfile:1"] = """[{"id":71,"bookId":1,"authorId":1,"qualityCutoffNotMet":false,"customFormatScore":7}]""";
        api.Responses["bookfile:2"] = invalid
            ? """[{"id":71,"bookId":2,"authorId":2,"qualityCutoffNotMet":false},{"id":72,"bookId":1,"authorId":2,"qualityCutoffNotMet":false}]"""
            : """[{"id":72,"bookId":2,"authorId":2,"qualityCutoffNotMet":false,"customFormatScore":8},{"id":73,"bookId":2,"authorId":2,"qualityCutoffNotMet":false,"ignored":{"$id":"metadata","value":1}}]""";
        var config = new TorrentarrConfig(); config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var stored = await db.Books.AsNoTracking().OrderBy(book => book.ArrId).ToArrayAsync();
        stored[0].HasFile.Should().BeTrue(); stored[0].BookFileId.Should().Be(71); stored[0].CustomFormatScore.Should().Be(7);
        stored[1].HasFile.Should().Be(!invalid);
        if (invalid) stored[1].Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        else { stored[1].BookFileId.Should().Be(72); stored[1].CustomFormatScore.Should().Be(8); }
    }

    [Fact]
    public async Task LidarrTracksOnlyTheBoundedImmediateRecoveryCohortOfUnchangedHeldAlbums()
    {
        using var api = new ArrSyncStub();
        const int albumCount = 130;
        string Albums(int count) => JsonSerializer.Serialize(Enumerable.Range(1, albumCount).Select(id => new
        {
            id,
            foreignAlbumId = $"album-{id}",
            artistId = 1,
            title = $"Album {id}",
            monitored = true,
            statistics = new { trackFileCount = count, percentOfTracks = count == 0 ? 0 : 100 }
        }));
        api.Responses["album"] = Albums(0);
        api.Responses["track"] = JsonSerializer.Serialize(Enumerable.Range(1, albumCount).Select(id => new
        {
            id,
            artistId = 1,
            albumId = id,
            title = $"Track {id}",
            trackNumber = "1",
            duration = 180000,
            hasFile = false,
            trackFileId = 0
        }));
        api.Responses["trackfile"] = "[]";
        var config = new TorrentarrConfig(); config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test"); db.ChangeTracker.Clear();
        api.Responses["album"] = Albums(1);
        await sync.SyncAsync("Test");
        (await db.Albums.AsNoTracking().CountAsync(album => album.Reason == SonarrSearchScope.FileMetadataUnavailable)).Should().Be(albumCount);
        var trackedIds = db.ChangeTracker.Entries<TrackFilesModel>().Select(entry => entry.Entity.ArrId).Order().ToArray();
        trackedIds.Should().Equal(Enumerable.Range(1, 128));
        (await db.Tracks.AsNoTracking().CountAsync()).Should().Be(albumCount);
    }

    private static string? MissingProfileEvidence(int id, string kind = "valid")
    {
        var failure = new FailureDiagnosis("Arr", $"GET /api/v3/movie/{id}", "http-rejected", "confirmed", "Unavailable", "Retry", kind == "wrong-response" ? 500 : 404);
        return kind switch
        {
            "syntax" => "{",
            "literal-null" => "null",
            "absent" => null,
            "null-element" => JsonSerializer.Serialize(new IssueEvidence(Failure: failure, TorrentHashes: [null!])),
            _ => JsonSerializer.Serialize(new IssueEvidence(Failure: failure))
        };
    }

    private static OperationalIssue PreviousProfileIssue(int id, string kind, string instance = "Radarr", string client = "", string code = "profile.prepare")
        => new()
        {
            Code = code,
            Category = "automation",
            SubjectType = "profile",
            SubjectId = id.ToString(),
            ArrInstance = instance,
            ClientInstance = client,
            EvidenceJson = MissingProfileEvidence(id, kind),
            FirstObserved = DateTime.UtcNow.AddMinutes(-2),
            LastObserved = DateTime.UtcNow.AddMinutes(-2)
        };

    [Theory]
    [InlineData("syntax")]
    [InlineData("null-element")]
    [InlineData("literal-null")]
    [InlineData("absent")]
    public async Task MissingRadarrProfileIssueWithUnreadableEvidenceDoesNotBlockCatalogOrIndependentRecovery(string malformed)
    {
        using var api = new ArrSyncStub();
        // Independent, already restored profile intent can be reconciled by a verified current GET.
        api.Responses["1"] = """{"id":1,"tmdbId":1,"title":"Movie","qualityProfileId":1}""";
        var config = new TorrentarrConfig();
        var arr = config.ArrInstances["Radarr"] = new()
        {
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            APIKey = "fixture",
            Search = new() { SearchMissing = true, SearchByYear = false }
        };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.Movies.Add(new()
        {
            ArrInstance = "Radarr",
            ArrId = 1,
            TmdbId = 1,
            OriginalProfileId = 1,
            CurrentProfileId = 2,
            ProfileRecoveryBinding = QualityProfileSwitcherService.BindingPrefix(arr) + "1"
        });
        var held = PreviousProfileIssue(41, malformed);
        var valid = PreviousProfileIssue(42, "valid");
        var restored = PreviousProfileIssue(1, "absent", code: "profile.restore");
        db.OperationalIssues.AddRange(held, valid, restored);
        await db.SaveChangesAsync();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);

        var switcher = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, reporter);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, reporter, profileSwitcher: switcher);
        await sync.SyncAsync("Radarr");

        var rows = await db.OperationalIssues.AsNoTracking().Where(i => i.SubjectType == "profile").ToDictionaryAsync(i => i.Id);
        rows[held.Id].ResolvedAt.Should().BeNull();
        rows[held.Id].EvidenceJson.Should().Be(held.EvidenceJson);
        rows[valid.Id].ResolvedAt.Should().NotBeNull();
        rows[valid.Id].Resolution.Should().Be("Movie absent from the verified Radarr catalog");
        rows[restored.Id].ResolvedAt.Should().NotBeNull();
        var current = await db.Movies.AsNoTracking().SingleAsync();
        current.ArrId.Should().Be(1);
        current.OriginalProfileId.Should().BeNull();
        current.ProfileRecoveryBinding.Should().BeNull();
        (await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey("Radarr"), default))!.Ready.Should().BeTrue();
        var executor = new Moq.Mock<ISearchExecutor>();
        var media = new ArrMediaService(NullLogger<ArrMediaService>.Instance, db, config, executor.Object, sync);
        (await media.GetWantedMediaAsync("movies")).Should().ContainSingle().Which.ArrId.Should().Be(1);
    }

    [Theory]
    [InlineData("syntax")]
    [InlineData("null-element")]
    [InlineData("wrong-response")]
    [InlineData("literal-null")]
    [InlineData("absent")]
    [InlineData("valid")]
    [InlineData("newer-syntax")]
    [InlineData("distinct-client-syntax")]
    public async Task MissingRadarrProfileIssueDoesNotResolveUnreadableOrUnverifiedClientAlias(string malformed)
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr"] = new() { Type = "radarr", URI = api.Url, Category = "movies", APIKey = "fixture" };
        config.TorrentClients["qBit-É"] = new() { Host = "fixture" };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var differentClient = malformed == "distinct-client-syntax";
        if (differentClient) config.TorrentClients["qBit-È"] = new() { Host = "other-fixture" };
        var held = PreviousProfileIssue(41, malformed is "newer-syntax" or "distinct-client-syntax" ? "syntax" : malformed,
            "RADARR", differentClient ? "qBit-È" : "qBit-é");
        if (malformed == "newer-syntax") held.LastObserved = DateTime.UtcNow.AddMinutes(2);
        var sameIssue = PreviousProfileIssue(41, "valid", "Radarr", "qBit-É");
        var independent = PreviousProfileIssue(42, "valid");
        db.OperationalIssues.AddRange(held, sameIssue, independent);
        await db.SaveChangesAsync(); // SQLite NOCASE allows the Unicode client spelling variants, despite Arr spelling aliases.
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, reporter);
        await sync.SyncAsync("Radarr");
        var rows = await db.OperationalIssues.AsNoTracking().Where(i => i.SubjectType == "profile").ToDictionaryAsync(i => i.Id);
        rows[held.Id].ResolvedAt.HasValue.Should().Be(malformed == "valid");
        rows[held.Id].EvidenceJson.Should().Be(held.EvidenceJson);
        rows[sameIssue.Id].ResolvedAt.HasValue.Should().Be(malformed is "valid" or "newer-syntax" or "distinct-client-syntax");
        rows[sameIssue.Id].EvidenceJson.Should().Be(sameIssue.EvidenceJson);
        rows[independent.Id].ResolvedAt.Should().NotBeNull();
        (await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey("Radarr"), default))!.Ready.Should().BeTrue();
    }

    [Theory]
    [InlineData("sonarr", "episode", "")]
    [InlineData("sonarr", "episode", "null")]
    [InlineData("sonarr", "episode", "[{\"id\":0}]")]
    [InlineData("sonarr", "episode", "[{\"id\":1},{\"id\":1}]")]
    [InlineData("lidarr", "track", "")]
    [InlineData("lidarr", "track", "null")]
    [InlineData("lidarr", "track", "[{\"id\":0}]")]
    [InlineData("lidarr", "track", "[{\"id\":1},{\"id\":1}]")]
    public async Task InvalidInventory_PreservesStoredRows(string type, string resource, string response)
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = type, URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        api.Responses[resource] = response;
        db.ChangeTracker.Clear();
        await FluentActions.Awaiting(() => sync.SyncAsync("Test")).Should().ThrowAsync<Exception>();
        db.ChangeTracker.Clear();
        if (type == "sonarr") (await db.Episodes.SingleAsync()).Title.Should().Be("Episode");
        else (await db.Tracks.SingleAsync()).Title.Should().Be("Track");
    }

    [Theory]
    [InlineData("radarr", """[{"id":1,"tmdbId":1,"monitored":true,"qualityProfileId":1}]""")]
    [InlineData("radarr", """[{"id":1,"tmdbId":1,"monitored":true,"qualityProfileId":1,"hasFile":"false"}]""")]
    [InlineData("radarr", """[{"id":1,"tmdbId":1,"monitored":true,"qualityProfileId":1,"hasFile":false,"movieFileId":71}]""")]
    [InlineData("sonarr", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1}]""")]
    [InlineData("sonarr", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":"false"}]""")]
    [InlineData("sonarr", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":false,"episodeFileId":71}]""")]
    public async Task UnverifiedFilePresenceNeverOverwritesPreviousInstalledMedia(string app, string malformed)
    {
        using var api = new ArrSyncStub();
        var radarr = app == "radarr";
        var resource = radarr ? "movie" : "episode";
        api.Responses[resource] = radarr
            ? """[{"id":1,"tmdbId":1,"monitored":true,"qualityProfileId":1,"hasFile":true,"movieFileId":71,"year":2000}]"""
            : """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":true,"episodeFileId":71,"episodeNumber":1,"airDateUtc":"2000-01-01T00:00:00Z"}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = app, URI = api.Url, Category = "test", APIKey = "test", Search = new() { SearchMissing = true } };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        async Task<(bool HasFile, int FileId)> Stored()
        {
            if (radarr)
            {
                var movie = await db.Movies.AsNoTracking().SingleAsync();
                return (movie.HasFile, movie.MovieFileId);
            }
            var episode = await db.Episodes.AsNoTracking().SingleAsync();
            return (episode.HasFile, episode.EpisodeFileId ?? 0);
        }
        (await Stored()).Should().Be((true, 71));

        api.Responses[resource] = malformed;
        db.ChangeTracker.Clear();
        await FluentActions.Awaiting(() => sync.SyncAsync("Test")).Should().ThrowAsync<IOException>();
        db.ChangeTracker.Clear();
        (await Stored()).Should().Be((true, 71));
        (await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey("Test"), default))!.Ready.Should().BeFalse();

        api.Responses[resource] = radarr ? """[{"id":1,"tmdbId":1,"monitored":true,"qualityProfileId":1,"hasFile":false,"movieFileId":0}]"""
            : """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":false,"episodeFileId":0}]""";
        await sync.SyncAsync("Test");
        db.ChangeTracker.Clear();
        (await Stored()).Should().Be((false, 0));
    }

    [Theory]
    [InlineData("radarr", "movie", """[{"id":1,"tmdbId":1,"qualityProfileId":1,"hasFile":false}]""")]
    [InlineData("radarr", "movie", """[{"id":1,"tmdbId":1,"monitored":true,"qualityProfileId":"2","hasFile":false}]""")]
    [InlineData("sonarr", "series", """[{"id":1,"tvdbId":1,"monitored":"false","qualityProfileId":1}]""")]
    [InlineData("sonarr", "series", """[{"id":1,"tvdbId":1,"monitored":true}]""")]
    [InlineData("sonarr", "episode", """[{"id":1,"seriesId":1,"hasFile":false,"seasonNumber":1}]""")]
    [InlineData("lidarr", "artist", """[{"id":1,"monitored":true,"qualityProfileId":"2"}]""")]
    [InlineData("lidarr", "album", """[{"id":1,"artistId":1,"foreignAlbumId":"album","monitored":"false"}]""")]
    [InlineData("readarr", "author", """[{"id":1,"monitored":true}]""")]
    [InlineData("readarr", "book", """[{"id":1,"authorId":1,"foreignBookId":"book"}]""")]
    public async Task UnverifiedMonitoringOrProfileCannotRewriteStoredSearchEligibility(string app, string resource, string malformed)
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = app, URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");

        async Task<(bool? Monitored, int? Profile)> ReadStored()
        {
            var row = resource switch
            {
                "movie" => await db.Movies.AsNoTracking().Select(m => new { Monitored = (bool?)m.Monitored, m.QualityProfileId }).SingleAsync(),
                "series" => await db.Series.AsNoTracking().Select(m => new { Monitored = (bool?)m.Monitored, m.QualityProfileId }).SingleAsync(),
                "episode" => await db.Episodes.AsNoTracking().Select(m => new { Monitored = (bool?)m.Monitored, m.QualityProfileId }).SingleAsync(),
                "artist" => await db.Artists.AsNoTracking().Select(m => new { Monitored = (bool?)m.Monitored, m.QualityProfileId }).SingleAsync(),
                "album" => await db.Albums.AsNoTracking().Select(m => new { Monitored = (bool?)m.Monitored, m.QualityProfileId }).SingleAsync(),
                "author" => await db.Authors.AsNoTracking().Select(m => new { Monitored = (bool?)m.Monitored, m.QualityProfileId }).SingleAsync(),
                _ => await db.Books.AsNoTracking().Select(m => new { Monitored = (bool?)m.Monitored, m.QualityProfileId }).SingleAsync()
            };
            return (row.Monitored, row.QualityProfileId);
        }
        (await ReadStored()).Should().Be(((bool?)true, (int?)1));
        api.Responses[resource] = malformed;
        db.ChangeTracker.Clear();
        await FluentActions.Awaiting(() => sync.SyncAsync("Test")).Should().ThrowAsync<IOException>();
        db.ChangeTracker.Clear();
        (await ReadStored()).Should().Be(((bool?)true, (int?)1));
        (await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey("Test"), default))!.Ready.Should().BeFalse();

        api.Responses.Remove(resource);
        api.Monitored = false;
        api.Responses["qualityprofile"] = """[{"id":1,"name":"Default"},{"id":2,"name":"New"}]""";
        var parent = app switch { "radarr" => "movie", "sonarr" => "series", "lidarr" => "artist", _ => "author" };
        api.Responses[parent] = app switch
        {
            "radarr" => """[{"id":1,"tmdbId":1,"hasFile":false,"monitored":false,"qualityProfileId":2}]""",
            "sonarr" => """[{"id":1,"tvdbId":1,"monitored":false,"qualityProfileId":2}]""",
            "lidarr" => """[{"id":1,"foreignArtistId":"artist","artistName":"Artist","monitored":false,"qualityProfileId":2}]""",
            _ => """[{"id":1,"foreignAuthorId":"author","authorName":"Author","monitored":false,"qualityProfileId":2}]"""
        };
        await sync.SyncAsync("Test");
        (await ReadStored()).Should().Be(((bool?)false, (int?)2));
    }

    [Fact]
    public async Task LidarrCatalogRefreshSuppliesStockArtistIdToMissingAlbumSearch()
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new()
        {
            Type = "lidarr",
            URI = api.Url,
            Category = "test",
            APIKey = "test",
            Search = new() { SearchMissing = true, SearchByYear = false }
        };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.Artists.Add(new() { EntryId = 101, ArrInstance = "Other", ArrId = 1 });
        await db.SaveChangesAsync();

        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        var executor = new Moq.Mock<Torrentarr.Core.Services.ISearchExecutor>();
        List<Torrentarr.Core.Services.SearchCandidate> candidates = [];
        executor.Setup(x => x.ExecuteSearchesAsync("Test",
                Moq.It.IsAny<IEnumerable<Torrentarr.Core.Services.SearchCandidate>>(), Moq.It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Torrentarr.Core.Services.SearchCandidate>, CancellationToken>((_, items, _) => candidates = items.ToList())
            .Returns(Task.FromResult(new Torrentarr.Core.Services.SearchResult()));
        var media = new ArrMediaService(NullLogger<ArrMediaService>.Instance, db, config, executor.Object, sync);
        await sync.SyncAsync("Test");
        await media.SearchMissingMediaAsync("test");
        candidates.Should().ContainSingle().Which.ArtistId.Should().Be(1);
        var album = await db.Albums.SingleAsync(a => a.ArrInstance == "Test");
        (await db.Artists.SingleAsync(a => a.ArrInstance == "Test")).EntryId.Should().NotBe(1);
        album.ArtistId.Should().Be(1);

        // A pre-upgrade catalog can still have a zero external owner until its next normal sync.
        album.ArrArtistId = 0;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        candidates.Clear();
        await media.SearchMissingMediaAsync("test");
        candidates.Should().ContainSingle().Which.ArtistId.Should().Be(1);
        (await db.Albums.SingleAsync(a => a.ArrInstance == "Test")).ArrArtistId.Should().Be(1);
    }

    [Theory]
    [InlineData("lidarr", false, false)]
    [InlineData("lidarr", true, false)]
    [InlineData("lidarr", false, true)]
    [InlineData("readarr", false, false)]
    [InlineData("readarr", true, false)]
    [InlineData("readarr", false, true)]
    public async Task ConflictingInstalledFileEvidenceHoldsSearchUntilCatalogRecovery(string type, bool wrongOwner, bool incompleteInventory)
    {
        using var api = new ArrSyncStub();
        var lidarr = type == "lidarr";
        var kind = lidarr ? "album" : "book";
        var owner = lidarr ? "artist" : "author";
        var fileResource = lidarr ? "trackfile" : "bookfile";
        string Media(int? count) => JsonSerializer.Serialize(new[] { new Dictionary<string, object>
        {
            ["id"] = 1, [lidarr ? "foreignAlbumId" : "foreignBookId"] = "media", ["title"] = "Media",
            [owner + "Id"] = 1, ["monitored"] = true, ["qualityProfileId"] = 1, ["releaseDate"] = "2000-01-01T00:00:00Z",
            ["statistics"] = count == null ? null! : new Dictionary<string, object>
            {
                [lidarr ? "trackFileCount" : "bookFileCount"] = count.Value, ["percentOfTracks"] = 100
            }
        } });
        string Files(int ownerId, int copies = 1) => JsonSerializer.Serialize(Enumerable.Repeat(new Dictionary<string, object>
        {
            ["id"] = 71,
            [kind + "Id"] = 1,
            [owner + "Id"] = ownerId,
            ["customFormatScore"] = 13,
            ["qualityCutoffNotMet"] = false
        }, copies));

        // Lidarr counts tracks with files, not unique physical files. Duplicate file IDs, not this count, prove a malformed response.
        api.Responses[kind] = Media(incompleteInventory && !lidarr ? 2 : 1);
        api.Responses[fileResource] = wrongOwner ? Files(2) : incompleteInventory ? Files(1, lidarr ? 2 : 1) : "[]";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new()
        {
            Type = type,
            URI = api.Url,
            Category = "test",
            APIKey = "test",
            Search = new() { SearchMissing = true, DoUpgradeSearch = true, SearchByYear = false }
        };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db,
            null, null, issues.Object);
        var executor = new Moq.Mock<Torrentarr.Core.Services.ISearchExecutor>();
        List<Torrentarr.Core.Services.SearchCandidate> candidates = [];
        executor.Setup(x => x.ExecuteSearchesAsync("Test",
                Moq.It.IsAny<IEnumerable<Torrentarr.Core.Services.SearchCandidate>>(), Moq.It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<Torrentarr.Core.Services.SearchCandidate>, CancellationToken>((_, items, _) => candidates.AddRange(items))
            .Returns(Task.FromResult(new Torrentarr.Core.Services.SearchResult()));
        var media = new ArrMediaService(NullLogger<ArrMediaService>.Instance, db, config, executor.Object, sync);

        await sync.SyncAsync("Test");
        var held = lidarr
            ? await db.Albums.Select(a => new { a.HasFile, a.Reason, a.Searched, a.CustomFormatScore }).SingleAsync()
            : await db.Books.Select(b => new { b.HasFile, b.Reason, b.Searched, b.CustomFormatScore }).SingleAsync();
        held.HasFile.Should().BeFalse();
        held.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        held.Searched.Should().BeTrue();
        held.CustomFormatScore.Should().BeNull();
        if (lidarr)
        {
            var album = await db.Albums.SingleAsync();
            album.Searched = false;
            album.CustomFormatMet = false;
        }
        else
        {
            var book = await db.Books.SingleAsync();
            book.Searched = false;
            book.CustomFormatMet = false;
        }
        await db.SaveChangesAsync();
        (await media.GetCustomFormatUnmetMediaAsync("test")).UnmetMedia.Should().BeEmpty();
        await media.SearchMissingMediaAsync("test");
        await media.SearchQualityUpgradesAsync("test");
        candidates.Should().BeEmpty();
        issues.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(
            r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once());

        api.Responses[kind] = Media(lidarr ? 2 : 1);
        if (lidarr)
        {
            api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71},{"id":2,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
            api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"media","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        }
        api.Responses[fileResource] = Files(1);
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        await media.SearchQualityUpgradesAsync("test");
        candidates.Should().ContainSingle().Which.Reason.Should().Be("Upgrade");
        issues.Verify(r => r.ResolveVerifiedAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(
            r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<DateTime>(), Moq.It.IsAny<string>(),
            Moq.It.IsAny<CancellationToken>()), Moq.Times.Once());

        api.Responses[kind] = Media(null);
        if (lidarr) api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"media","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses[fileResource] = "null";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var retained = lidarr
            ? await db.Albums.Select(a => new { a.HasFile, a.Reason }).SingleAsync()
            : await db.Books.Select(b => new { b.HasFile, b.Reason }).SingleAsync();
        retained.HasFile.Should().BeTrue();
        retained.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);

        api.Responses[fileResource] = Files(1);
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var known = lidarr
            ? await db.Albums.Select(a => new { a.HasFile, a.CustomFormatScore, a.Reason }).SingleAsync()
            : await db.Books.Select(b => new { b.HasFile, b.CustomFormatScore, b.Reason }).SingleAsync();
        known.HasFile.Should().BeTrue();
        known.CustomFormatScore.Should().Be(lidarr ? (int?)null : 13);
        // File presence does not tell Lidarr whether all tracks are present.
        known.Reason.Should().Be(lidarr ? SonarrSearchScope.FileMetadataUnavailable : "Upgrade");

        api.Responses[fileResource] = "[]";
        if (lidarr)
        {
            api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0},{"id":2,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0}]""";
            api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"media","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":0,"percentOfTracks":0},"artist":{"id":1,"qualityProfileId":1}}""";
        }
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        candidates.Clear();
        await media.SearchMissingMediaAsync("test");
        candidates.Should().ContainSingle().Which.Reason.Should().Be("Missing");
    }

    [Theory]
    [InlineData("true", false, "Quality")]
    [InlineData("false", true, "None")]
    [InlineData("null", false, SonarrSearchScope.FileMetadataUnavailable)]
    [InlineData("\"false\"", false, SonarrSearchScope.FileMetadataUnavailable)]
    public async Task LidarrUsesReportedCutoffInsteadOfNumericQualityRank(string cutoff, bool expectedMet, string reason)
    {
        using var api = new ArrSyncStub();
        api.Responses["qualityprofile"] = """[{"id":1,"name":"fixture","cutoff":6,"upgradeAllowed":true}]""";
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"qualityProfileId":1,"monitored":true,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"quality":{"quality":{"id":22}},"qualityCutoffNotMet":REPLACE}]""".Replace("REPLACE", cutoff);
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test", Search = new() { QualityUnmetSearch = true } };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var album = await db.Albums.SingleAsync();
        album.Reason.Should().Be(reason);
        if (reason != SonarrSearchScope.FileMetadataUnavailable) album.QualityMet.Should().Be(expectedMet);
    }

    [Theory]
    [InlineData(1, 70, true, true, -1)]
    [InlineData(1, 71, false, true, -1)]
    [InlineData(1, 71, null, true, -1)]
    [InlineData(0, 71, true, true, -1)]
    [InlineData(0, 0, null, true, -1)]
    [InlineData(1, 71, true, false, -1)]
    [InlineData(0, 0, false, false, -1)]
    [InlineData(0, -1, null, false, -1)]
    [InlineData(0, 0, false, true, 50)]
    [InlineData(0, -1, null, true, 100)]
    public async Task LidarrFirstSyncRequiresCoherentFinalTrackFileLinks(int advertised, int trackFileId, bool? hasFile, bool held, int percentOverride)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = JsonSerializer.Serialize(new[] { new { id = 1, foreignAlbumId = "one", artistId = 1, qualityProfileId = 1,
            monitored = true, releaseDate = "2000-01-01T00:00:00Z", statistics = new { trackFileCount = advertised, percentOfTracks = percentOverride >= 0 ? percentOverride : advertised == 0 ? 0 : 100 } } });
        api.Responses["trackfile"] = advertised == 0 ? "[]" : """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        var track = new Dictionary<string, object> { ["id"] = 1, ["albumId"] = 1, ["artistId"] = 1, ["trackFileId"] = trackFileId };
        if (hasFile.HasValue) track["hasFile"] = hasFile.Value;
        api.Responses["track"] = trackFileId < 0 ? "[]" : JsonSerializer.Serialize(new[] { track });
        var targetedReads = 0;
        api.OnRead = route => { if (route == "album/1") Interlocked.Increment(ref targetedReads); };
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test", Search = new() { SearchMissing = true } };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, issues.Object).SyncAsync("Test");
        var album = await db.Albums.SingleAsync();
        (album.Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Be(held);
        if (held)
        {
            album.Searched.Should().BeTrue();
            album.HasFile.Should().BeFalse();
            album.QualityMet.Should().BeFalse();
            album.CustomFormatMet.Should().BeFalse();
            album.CustomFormatScore.Should().BeNull();
        }
        else targetedReads.Should().Be(0);
        issues.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(
            r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<CancellationToken>()), held ? Moq.Times.Once() : Moq.Times.Never());
    }

    [Theory]
    [InlineData(null, "verified")]
    [InlineData(false, "verified")]
    [InlineData(null, "contradictory")]
    [InlineData(null, "legacy")]
    public async Task LidarrFullSyncPreservesVerifiedTrackFilesWhenNativeFileStateIsUnknown(bool? hasFile, string storedState)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"title":"Before","hasFile":true,"trackFileId":71}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        var trackRow = await db.Tracks.SingleAsync();
        trackRow.HasFile.Should().BeTrue();
        trackRow.TrackFileId.Should().Be(71);
        if (storedState == "contradictory") trackRow.HasFile = false;
        else if (storedState == "legacy") trackRow.TrackFileId = null;
        await db.SaveChangesAsync();

        var tracks = new[] { new Dictionary<string, object> { ["id"] = 1, ["albumId"] = 1, ["artistId"] = 1, ["title"] = "Updated", ["trackFileId"] = 71 },
            new Dictionary<string, object> { ["id"] = 2, ["albumId"] = 1, ["artistId"] = 1, ["title"] = "New", ["trackFileId"] = 71 } };
        if (hasFile.HasValue)
            foreach (var track in tracks) track["hasFile"] = hasFile.Value;
        api.Responses["track"] = JsonSerializer.Serialize(tracks);
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        var retained = await db.Tracks.OrderBy(track => track.ArrId).ToListAsync();
        retained[0].HasFile.Should().Be(storedState != "contradictory");
        retained[0].TrackFileId.Should().Be(storedState == "verified" ? 71 : (int?)null);
        retained[0].Title.Should().Be("Updated");
        retained[1].Title.Should().Be("New");
        retained[1].HasFile.Should().BeFalse();
        retained[1].TrackFileId.Should().BeNull();

        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":2,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses["trackfile"] = """[{"id":72,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":14}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":72},{"id":2,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":72}]""";
        db.ChangeTracker.Clear();
        (await sync.RecoverLidarrFileMetadataAsync("Test", CancellationToken.None)).Should().Be(1);
        (await db.Albums.SingleAsync()).Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        (await db.Tracks.ToListAsync()).Should().OnlyContain(track => track.HasFile && track.TrackFileId == 72);
    }

    [Fact]
    public async Task LidarrMovedUnverifiedTrackDoesNotInheritOldAlbumFileClaim()
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"statistics":{"trackFileCount":1,"percentOfTracks":100}},{"id":2,"foreignAlbumId":"two","artistId":1,"monitored":true,"statistics":{"trackFileCount":0,"percentOfTracks":0}}]""";
        api.Responses["trackfile:album:1"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var before = await db.Tracks.SingleAsync();
        before.HasFile.Should().BeTrue();
        before.TrackFileId.Should().Be(71);

        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"statistics":{"trackFileCount":0,"percentOfTracks":0}},{"id":2,"foreignAlbumId":"two","artistId":1,"monitored":true,"statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["trackfile:album:2"] = """[{"id":72,"albumId":2,"artistId":1,"qualityCutoffNotMet":false}]""";
        api.Responses["track"] = """[{"id":1,"albumId":2,"artistId":1,"title":"Moved","trackFileId":72}]""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var moved = await db.Tracks.SingleAsync();
        var newAlbum = await db.Albums.SingleAsync(album => album.ArrId == 2);
        newAlbum.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        moved.EntryId.Should().Be(before.EntryId);
        moved.AlbumId.Should().Be(newAlbum.EntryId);
        moved.Title.Should().Be("Moved");
        moved.HasFile.Should().BeFalse();
        moved.TrackFileId.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LidarrHeldAlbumRetainsLastVerifiedAvailabilityAcrossRepeatedConflictingInventory(bool previouslyInstalled)
    {
        using var api = new ArrSyncStub();
        string Albums(int count) => JsonSerializer.Serialize(new[] { new { id = 1, foreignAlbumId = "one", artistId = 1, monitored = true,
            qualityProfileId = 1, statistics = new { trackFileCount = count, percentOfTracks = count == 0 ? 0 : 100 } } });
        string Tracks(bool hasFile) => JsonSerializer.Serialize(new[] { new { id = 1, albumId = 1, artistId = 1, hasFile, trackFileId = hasFile ? 71 : 0 } });
        const string files = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["album"] = Albums(previouslyInstalled ? 1 : 0);
        api.Responses["trackfile"] = previouslyInstalled ? files : "[]";
        api.Responses["track"] = Tracks(previouslyInstalled);
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var verified = await db.Albums.SingleAsync();
        verified.HasFile.Should().Be(previouslyInstalled);
        var previousQualityMet = verified.QualityMet;
        var previousCustomFormatMet = verified.CustomFormatMet;

        api.Responses["album"] = Albums(previouslyInstalled ? 0 : 1);
        api.Responses["trackfile"] = previouslyInstalled ? files : "[]";
        // The native track state remains unchanged; the bulk album count claims the opposite.
        for (var round = 0; round < 2; round++)
        {
            db.ChangeTracker.Clear();
            await sync.SyncAsync("Test");
            var held = await db.Albums.SingleAsync();
            held.HasFile.Should().Be(previouslyInstalled);
            held.QualityMet.Should().Be(previousQualityMet);
            held.CustomFormatMet.Should().Be(previousCustomFormatMet);
            held.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
            held.CustomFormatScore.Should().BeNull();
        }
        api.Responses["track"] = Tracks(!previouslyInstalled);
        api.Responses["trackfile"] = previouslyInstalled ? "[]" : files;
        api.Responses["album/1"] = JsonSerializer.Serialize(new
        {
            id = 1,
            foreignAlbumId = "one",
            artistId = 1,
            monitored = true,
            qualityProfileId = 1,
            statistics = new { trackFileCount = previouslyInstalled ? 0 : 1, percentOfTracks = previouslyInstalled ? 0 : 100 },
            artist = new { id = 1, qualityProfileId = 1 }
        });
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var recovered = await db.Albums.SingleAsync();
        recovered.HasFile.Should().Be(!previouslyInstalled);
        recovered.Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
    }

    [Fact]
    public async Task LidarrSuspectEmptyAlbumCatalogPreservesTracksAndHoldsRetainedAlbums()
    {
        using var api = new ArrSyncStub();
        const string album = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["album"] = album;
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        var priorReads = api.TrackRequests;
        api.Responses["album"] = "[]";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":72}]""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var held = await db.Albums.SingleAsync();
        held.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        held.HasFile.Should().BeTrue();
        (await db.Tracks.SingleAsync()).TrackFileId.Should().Be(71);
        api.TrackRequests.Should().Be(priorReads);
        api.Responses["album"] = album;
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":1,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses["trackfile"] = """[{"id":72,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":14}]""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        (await db.Tracks.SingleAsync()).TrackFileId.Should().Be(72);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LidarrPreviouslyHeldEmptyAlbumRecoversFromStableVerifiedEmptyInventories(bool immediate, bool optionalStatistics)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["trackfile"] = "[]";
        api.Responses["track"] = "[]";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var held = await db.Albums.SingleAsync();
        held.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        held.HasFile.Should().BeFalse();
        (await db.Tracks.CountAsync()).Should().Be(0);
        // A successful HTTP response with empty lists still cannot override positive coverage.
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":0,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        db.ChangeTracker.Clear();
        await sync.RecoverLidarrFileMetadataAsync("Test", CancellationToken.None);
        (await db.Albums.SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        api.Responses["album/1"] = optionalStatistics
            ? """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"artist":{"id":1,"qualityProfileId":1}}"""
            : """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":0,"percentOfTracks":0},"artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses["album"] = "[" + api.Responses["album/1"] + "]";
        db.ChangeTracker.Clear();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var worker = WorkerHistory.Begin(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance,
            "Test", "search", config.ArrInstances["Test"]);
        if (immediate) await sync.SyncAsync("Test");
        else (await sync.RecoverLidarrFileMetadataAsync("Test", CancellationToken.None)).Should().Be(1);
        (await db.Albums.SingleAsync()).Reason.Should().Be("Missing");
        (await db.Albums.SingleAsync()).HasFile.Should().BeFalse();
        (await db.Tracks.CountAsync()).Should().Be(0);
        var repair = await db.WorkerHistory.AsNoTracking().SingleAsync(row => row.SubjectType == "album");
        using var details = JsonDocument.Parse(repair.Details);
        details.RootElement.GetProperty("Reason").GetProperty("before").GetString().Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        details.RootElement.GetProperty("Reason").GetProperty("after").GetString().Should().Be("Missing");
        details.RootElement.TryGetProperty("HasFile", out _).Should().BeFalse("no physical file changed");

    }

    [Theory]
    [InlineData("unmapped")]
    [InlineData("failed")]
    [InlineData("wrong-parent")]
    public async Task LidarrUnverifiedFinalTrackInventoryHoldsNewAlbumUntilRecovery(string scenario)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = """[{"id":1,"albumId":999,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        api.FailTracks = scenario == "failed";
        if (scenario == "wrong-parent")
        {
            api.Responses["artist"] = """[{"id":1,"foreignArtistId":"one","artistName":"One","monitored":true,"qualityProfileId":1},{"id":2,"foreignArtistId":"two","artistName":"Two","monitored":true,"qualityProfileId":1}]""";
            api.Responses["track:1"] = "[]";
            api.Responses["track:2"] = """[{"id":1,"albumId":1,"artistId":2,"hasFile":true,"trackFileId":71}]""";
        }
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        if (scenario == "failed")
            await FluentActions.Awaiting(() => sync.SyncAsync("Test")).Should().ThrowAsync<Torrentarr.Infrastructure.ApiClients.Arr.ArrApiException>();
        else await sync.SyncAsync("Test");
        var held = await db.Albums.AsNoTracking().SingleAsync();
        held.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        held.Searched.Should().BeTrue();
        held.CustomFormatScore.Should().BeNull();
        (await db.Tracks.CountAsync()).Should().Be(0);
        api.FailTracks = false;
        if (scenario == "wrong-parent")
        {
            api.Responses.Remove("artist");
            api.Responses.Remove("track:1");
            api.Responses.Remove("track:2");
        }
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":1,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Albums.AsNoTracking().SingleAsync()).Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        (await db.Tracks.SingleAsync()).TrackFileId.Should().Be(71);
    }

    [Fact]
    public async Task LidarrArtistCacheRefreshRechecksUnheldSiblingLinksWithoutHoldingHealthyAlbums()
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"statistics":{"trackFileCount":2,"percentOfTracks":50}},{"id":2,"foreignAlbumId":"two","artistId":1,"monitored":true,"statistics":{"trackFileCount":2,"percentOfTracks":100}},{"id":3,"foreignAlbumId":"three","artistId":1,"monitored":true,"statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["trackfile:album:1"] = "[]";
        api.Responses["trackfile:album:2"] = """[{"id":71,"albumId":2,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["trackfile:album:3"] = """[{"id":73,"albumId":3,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":17}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0},{"id":2,"albumId":2,"artistId":1,"hasFile":true,"trackFileId":71},{"id":4,"albumId":2,"artistId":1,"hasFile":true,"trackFileId":71},{"id":3,"albumId":3,"artistId":1,"hasFile":true,"trackFileId":73}]""";
        var reads = 0;
        var targetedHealthyReads = 0;
        api.OnRead = route =>
        {
            if (route == "track" && ++reads == 2)
                api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0},{"id":2,"albumId":2,"artistId":1,"hasFile":false,"trackFileId":0},{"id":4,"albumId":2,"artistId":1,"hasFile":false,"trackFileId":0},{"id":3,"albumId":3,"artistId":1,"hasFile":true,"trackFileId":73}]""";
            if (route == "album/3") Interlocked.Increment(ref targetedHealthyReads);
        };
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var albums = await db.Albums.OrderBy(album => album.ArrId).ToListAsync();
        albums.Take(2).Should().OnlyContain(album => album.Reason == SonarrSearchScope.FileMetadataUnavailable);
        albums[2].Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        albums[2].CustomFormatScore.Should().Be(17);
        targetedHealthyReads.Should().Be(0);
        api.TrackRequests.Should().Be(2);
    }

    [Theory]
    [InlineData(71, false)]
    [InlineData(72, true)]
    public async Task LidarrPartialFileResponseRequiresNativeTrackLinkProof(int secondFileId, bool held)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"qualityProfileId":1,"monitored":true,"statistics":{"trackFileCount":2,"percentOfTracks":100}}]""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false}]""";
        api.Responses["track"] = JsonSerializer.Serialize(new[] { new { id = 1, albumId = 1, artistId = 1, hasFile = true, trackFileId = 71 },
            new { id = 2, albumId = 1, artistId = 1, hasFile = true, trackFileId = secondFileId } });
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var album = await db.Albums.SingleAsync();
        (album.Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Be(held);
    }

    [Theory]
    [InlineData(71, false)]
    [InlineData(72, true)]
    public async Task LidarrMissingCountRequiresCompleteLinkedFileSetForScores(int secondFileId, bool incomplete)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"qualityProfileId":1,"monitored":true,"statistics":{"percentOfTracks":100}}]""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":9000}]""";
        api.Responses["track"] = JsonSerializer.Serialize(new[] { new { id = 1, albumId = 1, artistId = 1, hasFile = true, trackFileId = 71 },
            new { id = 2, albumId = 1, artistId = 1, hasFile = true, trackFileId = secondFileId } });
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var album = await db.Albums.SingleAsync();
        album.CustomFormatScore.Should().Be(incomplete ? (int?)null : 9000);
        (album.Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Be(incomplete);
        api.TrackRequests.Should().Be(incomplete ? 2 : 1, "refresh only when metadata was held");
    }

    [Fact]
    public async Task LidarrArtistTrackLinksStayScopedToEachAlbum()
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"qualityProfileId":1,"monitored":true,"statistics":{"percentOfTracks":100}},{"id":2,"foreignAlbumId":"two","artistId":1,"qualityProfileId":1,"monitored":true,"statistics":{"percentOfTracks":100}},{"id":3,"foreignAlbumId":"three","artistId":1,"qualityProfileId":1,"monitored":true,"statistics":{"percentOfTracks":100}}]""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":9000},{"id":72,"albumId":2,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":8000},{"id":73,"albumId":3,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":7000}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71},{"id":2,"albumId":2,"artistId":1,"hasFile":true,"trackFileId":72},{"id":3,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        (await db.Albums.OrderBy(album => album.ArrId).Select(album => album.CustomFormatScore).ToListAsync()).Should().Equal(9000, 8000, null);
        (await db.Tracks.OrderBy(track => track.ArrId).Select(track => track.TrackFileId).ToListAsync()).Should().Equal(71, 72, 71);
        api.TrackRequests.Should().Be(2, "one fresh artist-wide read is allowed before final track reconciliation when its metadata was held");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LidarrInterleavedArtistsRetainVerifiedOrFailedMetadataUntilLastAlbum(bool failedFirstArtist)
    {
        using var api = new ArrSyncStub();
        api.Responses["artist"] = """[{"id":1,"foreignArtistId":"a","monitored":true,"qualityProfileId":1},{"id":2,"foreignArtistId":"b","monitored":true,"qualityProfileId":1}]""";
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"qualityProfileId":1,"monitored":true,"statistics":{"percentOfTracks":100}},{"id":2,"foreignAlbumId":"two","artistId":2,"qualityProfileId":1,"monitored":true,"statistics":{"percentOfTracks":100}},{"id":3,"foreignAlbumId":"three","artistId":1,"qualityProfileId":1,"monitored":true,"statistics":{"percentOfTracks":100}}]""";
        const string firstArtistFiles = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":9000},{"id":73,"albumId":3,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":7000}]""";
        api.Responses["trackfile:1"] = failedFirstArtist ? "[{}]" : firstArtistFiles;
        api.Responses["trackfile:2"] = """[{"id":72,"albumId":2,"artistId":2,"qualityCutoffNotMet":false,"customFormatScore":8000}]""";
        api.Responses["track:1"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71},{"id":3,"albumId":3,"artistId":1,"hasFile":true,"trackFileId":73}]""";
        api.Responses["track:2"] = """[{"id":2,"albumId":2,"artistId":2,"hasFile":true,"trackFileId":72}]""";
        // A held album must not reacquire its cache during the album pass; immediate recovery has separate evidence.
        api.Responses["album/1"] = "{}";
        api.Responses["album/3"] = "{}";
        var fileReads = 0;
        api.OnRead = route =>
        {
            if (route == "trackfile" && Interlocked.Increment(ref fileReads) == 2 && failedFirstArtist)
                api.Responses["trackfile:1"] = firstArtistFiles;
        };
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");

        var albums = await db.Albums.AsNoTracking().OrderBy(album => album.ArrId).ToListAsync();
        albums.Select(album => album.CustomFormatScore).Should().Equal(failedFirstArtist ? (int?)null : 9000, 8000, failedFirstArtist ? (int?)null : 7000);
        albums.Select(album => album.Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Equal(failedFirstArtist, false, failedFirstArtist);
        (await db.Tracks.AsNoTracking().OrderBy(track => track.ArrId).Select(track => track.TrackFileId).ToListAsync()).Should().Equal(71, 72, 73);
        fileReads.Should().Be(2, "exactly one file inventory attempt per artist, including the failed cache");
        api.TrackRequests.Should().Be(2, "one verified native track inventory per artist covers the final catalog");
    }

    [Fact]
    public async Task LidarrEmptyFileInventoryCannotOverrideCurrentNativeTrackLink()
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"qualityProfileId":1,"monitored":true,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).HasFile.Should().BeTrue();

        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"qualityProfileId":1,"monitored":true,"releaseDate":"2000-01-01T00:00:00Z"}]""";
        api.Responses["trackfile"] = "[]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var held = await db.Albums.SingleAsync();
        held.HasFile.Should().BeTrue();
        held.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);

        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0}]""";
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":0,"percentOfTracks":0},"artist":{"id":1,"qualityProfileId":1}}""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var recovered = await db.Albums.SingleAsync();
        recovered.HasFile.Should().BeFalse();
        recovered.Reason.Should().Be("Missing");
    }

    [Fact]
    public async Task LidarrUnavailableTrackEvidenceRetriesOnlyOnceBeforeFinalReconciliation()
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true},{"id":2,"foreignAlbumId":"two","artistId":1,"monitored":true}]""";
        api.Responses["trackfile"] = "[]";
        api.Responses["track"] = "[{}]";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await FluentActions.Awaiting(() => sync.SyncAsync("Test")).Should().ThrowAsync<IOException>();
        api.TrackRequests.Should().Be(2, "one fresh artist-wide read is allowed before final track reconciliation when its metadata was held");
        (await db.Albums.Select(a => a.Reason).ToListAsync()).Should().OnlyContain(reason => reason == SonarrSearchScope.FileMetadataUnavailable);
    }

    [Theory]
    [InlineData(71, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task ReadarrHeldBookPreservesOnlyPreviouslyVerifiedAvailabilityAndNativeFileId(int previousId, bool previousHasFile)
    {
        using var api = new ArrSyncStub();
        string Books(int count) => JsonSerializer.Serialize(new[] { new { id = 1, foreignBookId = "one", authorId = 1, monitored = true,
            qualityProfileId = 1, releaseDate = "2000-01-01T00:00:00Z", statistics = new { bookFileCount = count } } });
        string Files(int fileId) => JsonSerializer.Serialize(new[] { new { id = fileId, bookId = 1, authorId = 1, qualityCutoffNotMet = false, customFormatScore = 13 } });
        api.Responses["book"] = Books(previousHasFile ? 1 : 0);
        api.Responses["bookfile"] = previousHasFile ? Files(previousId) : "[]";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var verified = await db.Books.SingleAsync();
        verified.Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        verified.BookFileId.Should().Be(previousId);
        verified.HasFile.Should().Be(previousHasFile);
        var previousQualityMet = verified.QualityMet;
        var previousCustomFormatMet = verified.CustomFormatMet;

        api.Responses["book"] = Books(2);
        api.Responses["bookfile"] = "[]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var held = await db.Books.SingleAsync();
        held.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        held.HasFile.Should().Be(previousHasFile);
        held.BookFileId.Should().Be(previousId);
        held.QualityMet.Should().Be(previousQualityMet);
        held.CustomFormatMet.Should().Be(previousCustomFormatMet);
        held.CustomFormatScore.Should().BeNull();

        api.Responses["book"] = Books(previousHasFile ? 0 : 1);
        api.Responses["bookfile"] = previousHasFile ? "[]" : Files(72);
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var recovered = await db.Books.SingleAsync();
        recovered.Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        recovered.HasFile.Should().Be(!previousHasFile);
        recovered.BookFileId.Should().Be(previousHasFile ? 0 : 72);
    }

    [Fact]
    public async Task ReadarrNewHeldBookDoesNotFabricateBookFileIdAndOldHeldSentinelIsUnknown()
    {
        using var api = new ArrSyncStub();
        api.Responses["book"] = """[{"id":1,"foreignBookId":"one","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":1}}]""";
        api.Responses["bookfile"] = "[]";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var book = await db.Books.SingleAsync();
        book.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        book.HasFile.Should().BeFalse();
        book.BookFileId.Should().Be(0);
        book.QualityMet.Should().BeFalse();
        book.CustomFormatMet.Should().BeFalse();

        book.HasFile = true;
        book.BookFileId = 1;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        book = await db.Books.SingleAsync();
        book.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        book.HasFile.Should().BeFalse();
        book.BookFileId.Should().Be(0);
        api.Responses["bookfile"] = """[{"id":1,"bookId":1,"authorId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        book = await db.Books.SingleAsync();
        book.Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        book.HasFile.Should().BeTrue();
        book.BookFileId.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadarrZeroCountTransitionRequiresFreshAuthorEvidence(bool previouslyHeld)
    {
        using var api = new ArrSyncStub();
        const string positive = """[{"id":1,"foreignBookId":"one","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":1}}]""";
        const string files = """[{"id":71,"bookId":1,"authorId":1,"qualityCutoffNotMet":false}]""";
        api.Responses["book"] = positive;
        api.Responses["bookfile"] = previouslyHeld ? "[]" : files;
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var first = await db.Books.SingleAsync();
        first.HasFile.Should().Be(!previouslyHeld);

        api.Responses["book"] = positive.Replace("bookFileCount\":1", "bookFileCount\":0");
        api.Responses["bookfile"] = files;
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var held = await db.Books.SingleAsync();
        held.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        held.HasFile.Should().Be(!previouslyHeld);
        held.BookFileId.Should().Be(previouslyHeld ? 0 : 71);
        api.Responses["bookfile"] = "[]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var recovered = await db.Books.SingleAsync();
        recovered.Reason.Should().Be("Missing");
        recovered.HasFile.Should().BeFalse();
        recovered.BookFileId.Should().Be(0);
    }

    [Theory]
    [InlineData("contradictory-zero")]
    [InlineData("failed-author-inventory")]
    public async Task ReadarrObservedAuthorInventoryMustAlsoCorroborateExplicitZeroBooks(string scenario)
    {
        using var api = new ArrSyncStub();
        api.Responses["book"] = """[{"id":1,"foreignBookId":"one","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":0}},{"id":2,"foreignBookId":"two","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":1}}]""";
        api.Responses["bookfile"] = scenario == "failed-author-inventory" ? "null"
            : """[{"id":71,"bookId":1,"authorId":1,"qualityCutoffNotMet":false},{"id":72,"bookId":2,"authorId":1,"qualityCutoffNotMet":false}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var books = await db.Books.OrderBy(book => book.ArrId).ToListAsync();
        books[0].Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        books[0].HasFile.Should().BeFalse();
        books[0].BookFileId.Should().Be(0);
        (books[1].Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Be(scenario == "failed-author-inventory");
        if (scenario == "contradictory-zero") books[1].BookFileId.Should().Be(72);

        api.Responses["bookfile"] = """[{"id":72,"bookId":2,"authorId":1,"qualityCutoffNotMet":false}]""";
        db.ChangeTracker.Clear();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var worker = WorkerHistory.Begin(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance,
            "Test", "search", config.ArrInstances["Test"]);
        await sync.SyncAsync("Test");
        books = await db.Books.OrderBy(book => book.ArrId).ToListAsync();
        books[0].Reason.Should().Be("Missing");
        books[0].BookFileId.Should().Be(0);
        books[1].Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        books[1].BookFileId.Should().Be(72);
        var repair = await db.WorkerHistory.AsNoTracking().SingleAsync(row => row.SubjectType == "book" && row.SubjectId == "1");
        using var details = JsonDocument.Parse(repair.Details);
        details.RootElement.GetProperty("Reason").GetProperty("before").GetString().Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        details.RootElement.GetProperty("Reason").GetProperty("after").GetString().Should().Be("Missing");
        details.RootElement.TryGetProperty("BookFileId", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("hidden-other-edition")]
    [InlineData("unavailable")]
    [InlineData("empty")]
    public async Task ReadarrFreshZeroOnlyAuthorRequiresCompleteFileInventory(string scenario)
    {
        using var api = new ArrSyncStub();
        api.Responses["book"] = """[{"id":1,"foreignBookId":"one","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":0}},{"id":2,"foreignBookId":"two","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":0}}]""";
        api.Responses["bookfile"] = scenario switch
        {
            "hidden-other-edition" => """[{"id":71,"bookId":1,"authorId":1,"qualityCutoffNotMet":false}]""",
            "unavailable" => "null",
            _ => "[]"
        };
        var fileReads = 0;
        api.OnRead = route => { if (route == "bookfile") Interlocked.Increment(ref fileReads); };
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test", Search = new() { SearchMissing = true } };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var books = await db.Books.OrderBy(book => book.ArrId).ToListAsync();
        books[0].Reason.Should().Be(scenario == "empty" ? "Missing" : SonarrSearchScope.FileMetadataUnavailable);
        books[1].Reason.Should().Be(scenario == "unavailable" ? SonarrSearchScope.FileMetadataUnavailable : "Missing");
        books.Should().OnlyContain(book => !book.HasFile && book.BookFileId == 0);
        books[0].Searched.Should().Be(scenario != "empty");
        fileReads.Should().Be(1, "one complete inventory for the author, not one request per book");
        api.Responses["bookfile"] = "[]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Books.ToListAsync()).Should().OnlyContain(book => book.Reason == "Missing");
        fileReads.Should().Be(2, "fresh authoritative inventory is required on each cycle");
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(0, false, false)]
    [InlineData(0, true, true)]
    [InlineData(1, false, true)]
    [InlineData(1, true, false)]
    [InlineData(1, null, false)]
    public async Task ReadarrOptionalNativeHasFileOnlyCorroboratesAuthorFileEvidence(int count, bool? hasFile, bool held)
    {
        using var api = new ArrSyncStub();
        var book = new Dictionary<string, object>
        {
            ["id"] = 1,
            ["foreignBookId"] = "one",
            ["authorId"] = 1,
            ["qualityProfileId"] = 1,
            ["monitored"] = true,
            ["statistics"] = new { bookFileCount = count }
        };
        if (hasFile.HasValue) book["hasFile"] = hasFile.Value;
        api.Responses["book"] = JsonSerializer.Serialize(new[] { book });
        api.Responses["bookfile"] = count == 0 ? "[]" : """[{"id":71,"bookId":1,"authorId":1,"qualityCutoffNotMet":false}]""";
        var fileReads = 0;
        api.OnRead = route => { if (route == "bookfile") Interlocked.Increment(ref fileReads); };
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var stored = await db.Books.SingleAsync();
        (stored.Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Be(held);
        stored.HasFile.Should().Be(!held && count > 0);
        stored.BookFileId.Should().Be(!held && count > 0 ? 71 : 0);
        fileReads.Should().Be(1);
    }

    [Fact]
    public async Task ReadarrDuplicateNativeFileIdAcrossAuthorsCannotAuthorizeEitherBook()
    {
        using var api = new ArrSyncStub();
        api.Responses["author"] = """[{"id":1,"foreignAuthorId":"one","authorName":"One","monitored":true,"qualityProfileId":1},{"id":2,"foreignAuthorId":"two","authorName":"Two","monitored":true,"qualityProfileId":1}]""";
        api.Responses["book"] = """[{"id":1,"foreignBookId":"one","authorId":1,"monitored":true,"statistics":{"bookFileCount":1}},{"id":2,"foreignBookId":"two","authorId":2,"monitored":true,"statistics":{"bookFileCount":1}}]""";
        api.Responses["bookfile:1"] = """[{"id":71,"bookId":1,"authorId":1,"qualityCutoffNotMet":false}]""";
        api.Responses["bookfile:2"] = """[{"id":71,"bookId":2,"authorId":2,"qualityCutoffNotMet":false}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        (await db.Books.ToListAsync()).Should().OnlyContain(book => book.Reason == SonarrSearchScope.FileMetadataUnavailable && !book.HasFile && book.BookFileId == 0);
        api.Responses["bookfile:2"] = """[{"id":72,"bookId":2,"authorId":2,"qualityCutoffNotMet":false}]""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Books.OrderBy(book => book.ArrId).Select(book => book.BookFileId).ToListAsync()).Should().Equal(71, 72);
    }

    [Theory]
    [InlineData(false, 2, 80, false)]
    [InlineData(true, 2, 80, false)]
    [InlineData(false, null, 10, true)]
    [InlineData(true, null, 10, true)]
    public async Task LidarrUsesEffectiveAlbumProfileForFullAndTargetedFormatMetadata(bool targeted, int? explicitProfile, int minimum, bool met)
    {
        using var api = new ArrSyncStub();
        api.Responses["qualityprofile"] = """[{"id":1,"name":"Artist","minFormatScore":10},{"id":2,"name":"Album","minFormatScore":80}]""";
        Dictionary<string, object> Album(int count) => new()
        {
            ["id"] = 1,
            ["foreignAlbumId"] = "one",
            ["artistId"] = 1,
            ["monitored"] = true,
            ["qualityProfileId"] = explicitProfile!,
            ["statistics"] = new { trackFileCount = count, percentOfTracks = 100 },
            ["artist"] = new { id = 1, qualityProfileId = 1 }
        };
        api.Responses["album"] = JsonSerializer.Serialize(new[] { Album(targeted ? 2 : 1) });
        api.Responses["trackfile"] = targeted ? "[]" : """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":30}]""";
        api.Responses["track"] = targeted ? """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0}]"""
            : """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test", Search = new() { CustomFormatUnmetSearch = true } };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        if (targeted)
        {
            (await db.Albums.SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
            api.Responses["album/1"] = JsonSerializer.Serialize(Album(1));
            api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":30}]""";
            api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
            db.ChangeTracker.Clear();
            (await sync.RecoverLidarrFileMetadataAsync("Test", CancellationToken.None)).Should().Be(1);
        }
        var album = await db.Albums.SingleAsync();
        album.QualityProfileId.Should().Be(explicitProfile ?? 1);
        album.MinCustomFormatScore.Should().Be(minimum);
        album.CustomFormatMet.Should().Be(met);
        album.Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
    }

    [Theory]
    [InlineData(2, 80, false, false)]
    [InlineData(null, 10, true, false)]
    [InlineData(3, null, false, true)]
    public async Task ReadarrUsesEffectiveBookProfileForVerifiedFormatMinimum(int? explicitProfile, int? minimum, bool met, bool held)
    {
        using var api = new ArrSyncStub();
        api.Responses["qualityprofile"] = """[{"id":1,"name":"Author","minFormatScore":10},{"id":2,"name":"Book","minFormatScore":80}]""";
        var book = new Dictionary<string, object>
        {
            ["id"] = 1,
            ["foreignBookId"] = "one",
            ["authorId"] = 1,
            ["monitored"] = true,
            ["statistics"] = new { bookFileCount = 1 }
        };
        if (explicitProfile.HasValue) book["qualityProfileId"] = explicitProfile.Value;
        api.Responses["book"] = JsonSerializer.Serialize(new[] { book });
        api.Responses["bookfile"] = """[{"id":71,"bookId":1,"authorId":1,"qualityCutoffNotMet":false,"customFormatScore":30}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test", Search = new() { CustomFormatUnmetSearch = true } };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var stored = await db.Books.SingleAsync();
        stored.QualityProfileId.Should().Be(explicitProfile ?? 1);
        stored.MinCustomFormatScore.Should().Be(minimum);
        stored.CustomFormatMet.Should().Be(met);
        (stored.Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Be(held);
    }

    [Fact]
    public async Task ReadarrChangedNativeIdentityDoesNotInheritOldBookFileClaim()
    {
        using var api = new ArrSyncStub();
        api.Responses["book"] = """[{"id":1,"foreignBookId":"one","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":1}}]""";
        api.Responses["bookfile"] = """[{"id":71,"bookId":1,"authorId":1,"qualityCutoffNotMet":false}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var original = await db.Books.SingleAsync();
        original.BookFileId.Should().Be(71);
        api.Responses["book"] = """[{"id":2,"foreignBookId":"one","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":1}}]""";
        api.Responses["bookfile"] = "[]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var moved = await db.Books.SingleAsync();
        moved.EntryId.Should().Be(original.EntryId);
        moved.ArrId.Should().Be(2);
        moved.HasFile.Should().BeFalse();
        moved.BookFileId.Should().Be(0);
        moved.QualityMet.Should().BeFalse();
        moved.CustomFormatMet.Should().BeFalse();
        moved.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
    }

    [Fact]
    public async Task ReadarrSuspectEmptyBookCatalogHoldsRetainedBooksWithoutErasingNativeFileIdentity()
    {
        using var api = new ArrSyncStub();
        const string original = """[{"id":1,"foreignBookId":"one","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":1}}]""";
        api.Responses["book"] = original;
        api.Responses["bookfile"] = """[{"id":71,"bookId":1,"authorId":1,"qualityCutoffNotMet":false}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        api.Responses["book"] = "[]";
        api.Responses["bookfile"] = """[{"id":72,"bookId":1,"authorId":1,"qualityCutoffNotMet":false}]""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var held = await db.Books.SingleAsync();
        held.Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        held.HasFile.Should().BeTrue();
        held.BookFileId.Should().Be(71);
        api.Responses["book"] = original;
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var recovered = await db.Books.SingleAsync();
        recovered.Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        recovered.BookFileId.Should().Be(72);
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public async Task ReadarrNativeCutoffEvidenceAndMissingCustomFormatScore(bool? cutoff, bool customFormatSearch, bool held)
    {
        using var api = new ArrSyncStub();
        api.Responses["book"] = """[{"id":1,"foreignBookId":"one","authorId":1,"qualityProfileId":1,"monitored":true,"statistics":{"bookFileCount":1}}]""";
        api.Responses["bookfile"] = cutoff.HasValue
            ? JsonSerializer.Serialize(new[] { new { id = 71, bookId = 1, authorId = 1, qualityCutoffNotMet = cutoff } })
            : """[{"id":71,"bookId":1,"authorId":1}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "readarr", URI = api.Url, Category = "test", APIKey = "test", Search = new() { CustomFormatUnmetSearch = customFormatSearch, QualityUnmetSearch = true } };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db).SyncAsync("Test");
        var book = await db.Books.SingleAsync();
        (book.Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Be(held);
        if (!held && cutoff.HasValue) book.QualityMet.Should().Be(!cutoff.Value);
        if (held) book.QualityMet.Should().BeFalse();
        book.CustomFormatScore.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LidarrImmediateRecoveryDoesNotReuseStaleOrFailedArtistTrackInventory(bool failedCache)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":50}}]""";
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = failedCache ? "[{}]" : """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0}]""";
        var reads = 0;
        api.OnRead = route =>
        {
            if (route == "track" && ++reads == 2)
                api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        };
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, issues.Object);
        await sync.SyncAsync("Test");
        var album = await db.Albums.SingleAsync();
        album.Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        album.CustomFormatScore.Should().Be(13);
        var track = await db.Tracks.SingleAsync();
        track.HasFile.Should().BeTrue();
        track.TrackFileId.Should().Be(71);
        var catalog = await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey("Test"), CancellationToken.None);
        catalog!.Ready.Should().BeTrue();
        var receipt = await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.EndsWith("|lidarr-file-metadata-recovery"));
        using var evidence = JsonDocument.Parse(receipt.Data);
        evidence.RootElement.GetProperty("CatalogVersion").GetString().Should().Be(catalog.Version);
        issues.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never());
    }

    [Fact]
    public async Task LidarrTrackScanFailurePreservesHeldIssueAndCannotCreateRecoveryReceipt()
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":50}}]""";
        api.Responses["trackfile"] = "[]";
        api.Responses["album/1"] = "{}"; // A genuinely failed item check, not a routine initial backlog.
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, reporter);
        await sync.SyncAsync("Test");
        if (!await db.OperationalIssues.AnyAsync(row => row.Code == "arr.sync.installed-file-metadata"))
            await sync.RecoverLidarrFileMetadataAsync("Test", CancellationToken.None);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == "arr.sync.installed-file-metadata");

        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.FailTracks = true;
        await FluentActions.Awaiting(() => sync.SyncAsync("Test")).Should().ThrowAsync<Torrentarr.Infrastructure.ApiClients.Arr.ArrApiException>();
        (await db.Albums.AsNoTracking().SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        (await db.Tracks.AsNoTracking().SingleAsync()).HasFile.Should().BeFalse();
        (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id)).ResolvedAt.Should().BeNull();
        (await db.MaintenanceState.AnyAsync(row => row.Key.EndsWith("|lidarr-file-metadata-recovery"))).Should().BeFalse();
        var failedCatalog = await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey("Test"), CancellationToken.None);
        failedCatalog!.Ready.Should().BeFalse();

        api.FailTracks = false;
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Albums.AsNoTracking().SingleAsync()).Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        (await db.Tracks.AsNoTracking().SingleAsync()).TrackFileId.Should().Be(71);
        (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id)).ResolvedAt.Should().NotBeNull();
        var readyCatalog = await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey("Test"), CancellationToken.None);
        readyCatalog!.Ready.Should().BeTrue();
        readyCatalog.Version.Should().NotBe(failedCatalog.Version);
        var receipt = await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.EndsWith("|lidarr-file-metadata-recovery"));
        using var evidence = JsonDocument.Parse(receipt.Data);
        evidence.RootElement.GetProperty("CatalogVersion").GetString().Should().Be(readyCatalog.Version);
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("missing", true)]
    [InlineData("wrong-album", false)]
    [InlineData("wrong-parent", false)]
    [InlineData("wrong-profile", false)]
    [InlineData("positive-link-with-zero-stats", false)]
    public async Task LidarrHeldMetadataRechecksCurrentAlbumBeforeReportingIssue(string scenario, bool recovered)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":50}}]""";
        // Earlier bulk catalog says two files, but the file API reports only one: first pass must hold.
        api.Responses["trackfile"] = scenario is "missing" or "positive-link-with-zero-stats" ? "[]"
            : """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = scenario is "missing"
            ? """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0}]"""
            : """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        var albumId = scenario == "wrong-album" ? 9 : 1;
        var artistId = scenario == "wrong-parent" ? 9 : 1;
        var profileId = scenario == "wrong-profile" ? 9 : 1;
        var count = scenario is "missing" or "positive-link-with-zero-stats" ? 0 : 1;
        api.Responses["album/1"] = JsonSerializer.Serialize(new
        {
            id = albumId,
            foreignAlbumId = "one",
            artistId,
            monitored = true,
            qualityProfileId = profileId,
            releaseDate = "2000-01-01T00:00:00Z",
            statistics = new { trackFileCount = count, percentOfTracks = count == 0 ? 0 : 50 },
            artist = new { id = artistId, qualityProfileId = profileId }
        });
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, issues.Object);
        await sync.SyncAsync("Test");
        var album = await db.Albums.SingleAsync();
        (album.Reason != SonarrSearchScope.FileMetadataUnavailable).Should().Be(recovered);
        if (recovered)
        {
            album.HasFile.Should().Be(scenario != "missing");
            album.CustomFormatScore.Should().Be(scenario == "missing" ? (int?)null : 13);
            issues.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never());
        }
        else
            issues.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once());
    }

    [Fact]
    public async Task LidarrChangedNativeMonitoringDefersWithoutCreatingMetadataIssue()
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":50}}]""";
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":false,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":0,"percentOfTracks":0},"artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses["trackfile"] = "[]";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, issues.Object);
        await sync.SyncAsync("Test");
        (await db.Albums.AsNoTracking().SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        var deferred = await sync.RecoverLidarrFileMetadataWithEvidenceAsync("Test", CancellationToken.None);
        deferred.Recovered.Should().Be(0); deferred.Pending.Should().Be(1); deferred.Verified.Should().BeFalse();
        issues.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"),
            Moq.It.IsAny<CancellationToken>()), Moq.Times.Never());
    }

    [Fact]
    public async Task LidarrIssueWriterCannotReopenRecoveredAlbumOrResolveAcrossNewCatalog()
    {
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = "http://localhost:12345", Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var album = new AlbumFilesModel
        {
            ArrInstance = "Test",
            ArrId = 1,
            ArtistId = 1,
            ForeignAlbumId = "one",
            Monitored = true,
            QualityProfileId = 1,
            Reason = SonarrSearchScope.FileMetadataUnavailable
        };
        db.Albums.Add(album); await db.SaveChangesAsync();
        var catalog = new SearchCatalogState(ArrActivityTracking.ServerKey(config.ArrInstances["Test"]), "test", 123, true, "one");
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Test"), catalog);
        var scope = new LidarrMetadataIssueScope(catalog.Server, catalog.Category, catalog.At, catalog.Ready, catalog.Version,
            [ArrSyncService.MetadataFailureRow(album)]);
        var report = new OperationalIssueReport("arr.sync.installed-file-metadata", "system", "Metadata unavailable", "", "", ArrInstance: "Test", Severity: "warning");
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var first = DateTime.UtcNow.AddSeconds(-3);
        await reporter.ReportLidarrMetadataAsync(report, first, scope, CancellationToken.None);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync();
        issue.ResolvedAt.Should().BeNull();
        album.Reason = "None"; await db.SaveChangesAsync();
        await reporter.ResolveLidarrMetadataVerifiedAsync(report, first.AddSeconds(1), scope with { Rows = [] }, CancellationToken.None);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
        // An observation that reaches the writer after recovery must not reopen.
        await reporter.ReportLidarrMetadataAsync(report, DateTime.UtcNow, scope, CancellationToken.None);
        await reporter.ReportLidarrMetadataAsync(report, DateTime.UtcNow, scope with { Rows = [] }, CancellationToken.None);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
        album.Reason = SonarrSearchScope.FileMetadataUnavailable; await db.SaveChangesAsync();
        await reporter.ReportLidarrMetadataAsync(report, DateTime.UtcNow, scope, CancellationToken.None);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Test"), catalog with { Version = "two" });
        album.Reason = "None"; await db.SaveChangesAsync();
        await reporter.ResolveLidarrMetadataVerifiedAsync(report, DateTime.UtcNow.AddSeconds(1), scope with { Rows = [] }, CancellationToken.None);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task LidarrAutomaticMetadataBacklogIsNotAnIssueButIndependentFailureIsReportedWithoutProgress()
    {
        using var api = new ArrSyncStub();
        var last = ArrSyncService.LidarrMetadataRetryBatch + 1;
        object Album(int id, bool current = false) => new
        {
            id,
            foreignAlbumId = "album-" + id,
            artistId = 1,
            monitored = true,
            qualityProfileId = 1,
            releaseDate = "2000-01-01T00:00:00Z",
            statistics = new { trackFileCount = current ? 0 : 1, percentOfTracks = current ? 0 : 100 },
            artist = new { id = 1, qualityProfileId = 1 }
        };
        object Track(int id) => new { id, albumId = id, artistId = 1, hasFile = false, trackFileId = 0 };
        api.Responses["album"] = JsonSerializer.Serialize(Enumerable.Range(1, last).Select(id => Album(id)).ToArray());
        api.Responses["track"] = JsonSerializer.Serialize(Enumerable.Range(1, last).Select(Track).ToArray());
        api.Responses["trackfile"] = "[]";
        for (var id = 1; id <= last; id++)
        {
            api.Responses["album/" + id] = JsonSerializer.Serialize(Album(id, current: true));
            api.Responses["track:album:" + id] = JsonSerializer.Serialize(new[] { Track(id) });
        }
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, issues.Object);
        await sync.SyncAsync("Test");
        (await db.Albums.AsNoTracking().CountAsync(album => album.Reason == SonarrSearchScope.FileMetadataUnavailable)).Should().Be(1);
        issues.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"),
            Moq.It.IsAny<CancellationToken>()), Moq.Times.Never());
        issues.Invocations.Clear(); db.ChangeTracker.Clear();
        api.Responses["album/" + last] = "{}";
        var failed = await sync.RecoverLidarrFileMetadataWithEvidenceAsync("Test", CancellationToken.None);
        failed.Recovered.Should().Be(0); failed.Pending.Should().Be(1); failed.Verified.Should().BeFalse();
        issues.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"),
            Moq.It.IsAny<CancellationToken>()), Moq.Times.Once());
        issues.Verify(r => r.ResolveVerifiedAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"),
            Moq.It.IsAny<DateTime>(), Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never());
        issues.Invocations.Clear(); db.ChangeTracker.Clear();
        api.Responses["album/" + last] = JsonSerializer.Serialize(Album(last, current: true));
        var verified = await sync.RecoverLidarrFileMetadataWithEvidenceAsync("Test", CancellationToken.None);
        verified.Recovered.Should().Be(1); verified.Pending.Should().Be(0); verified.Verified.Should().BeTrue();
        issues.Verify(r => r.ResolveVerifiedAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"),
            Moq.It.IsAny<DateTime>(), Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task LidarrMetadataRetryRotatesAcrossCatalogPassesAndContexts(bool fullCatalogNext, bool changeCategory)
    {
        using var api = new ArrSyncStub();
        var high = ArrSyncService.LidarrMetadataRetryBatch + 1;
        object Album(int id, bool current = false) => new
        {
            id,
            foreignAlbumId = "album-" + id,
            artistId = 1,
            monitored = true,
            qualityProfileId = 1,
            releaseDate = "2000-01-01T00:00:00Z",
            statistics = new { trackFileCount = current ? 0 : 1, percentOfTracks = current ? 0 : 100 },
            artist = new { id = 1, qualityProfileId = 1 }
        };
        object Track(int id) => new { id, albumId = id, artistId = 1, hasFile = false, trackFileId = 0 };
        api.Responses["album"] = JsonSerializer.Serialize(Enumerable.Range(1, high).Select(id => Album(id)).ToArray());
        api.Responses["track"] = JsonSerializer.Serialize(Enumerable.Range(1, high).Select(Track).ToArray());
        api.Responses["trackfile"] = "[]";
        for (var id = 1; id < high; id++) api.Responses["album/" + id] = "{}";
        api.Responses["album/" + high] = JsonSerializer.Serialize(Album(high, current: true));
        api.Responses["track:album:" + high] = JsonSerializer.Serialize(new[] { Track(high) });
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using (var first = new TorrentarrDbContext(options))
        {
            await first.Database.EnsureCreatedAsync();
            var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, first, null, null, null);
            await sync.SyncAsync("Test");
            (await first.Albums.AsNoTracking().CountAsync(album => album.Reason == SonarrSearchScope.FileMetadataUnavailable)).Should().Be(high);
            var cursor = await first.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == ArrSyncService.LidarrMetadataRetryKey("Test"));
            using var position = JsonDocument.Parse(cursor.Data);
            position.RootElement.GetProperty("Cursor").GetInt32().Should().Be(high - 1);
        }
        // A new scoped service/context must start after the durable previous position,
        // even if the next full catalog refresh publishes a different generation.
        await using var restarted = new TorrentarrDbContext(options);
        if (changeCategory) config.ArrInstances["Test"].Category = "replacement";
        var next = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, restarted, null, null, null);
        if (fullCatalogNext) await next.SyncAsync("Test");
        else await next.RecoverLidarrFileMetadataWithEvidenceAsync("Test", CancellationToken.None);
        var final = await restarted.Albums.AsNoTracking().SingleAsync(album => album.ArrId == high);
        (final.Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Be(changeCategory);
        (await restarted.Albums.AsNoTracking().CountAsync(album => album.Reason == SonarrSearchScope.FileMetadataUnavailable))
            .Should().Be(changeCategory ? high : high - 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LidarrTargetedRetryRepairsHeldItemWithoutFullCatalogRead(bool removedFile)
    {
        using var api = new ArrSyncStub();
        const string incompleteAlbum = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":50}}]""";
        // Start from a verified file state so recovery history reflects a real change.
        api.Responses["album"] = incompleteAlbum.Replace("trackFileCount\":2", removedFile ? "trackFileCount\":1" : "trackFileCount\":0")
            .Replace("percentOfTracks\":50", removedFile ? "percentOfTracks\":100" : "percentOfTracks\":0");
        api.Responses["trackfile"] = removedFile ? """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""" : "[]";
        api.Responses["track"] = JsonSerializer.Serialize(new[] { new { id = 1, albumId = 1, artistId = 1,
            hasFile = removedFile, trackFileId = removedFile ? 71 : 0 } });
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, issues.Object);
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).HasFile.Should().Be(removedFile);
        (await db.Albums.SingleAsync()).Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        issues.Invocations.Clear();
        api.Responses["album"] = incompleteAlbum;
        api.Responses["trackfile"] = "[]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        var unrelated = new AlbumFilesModel { ArrInstance = "Test", ArrId = 2, ForeignAlbumId = "other", ArtistId = 1 };
        db.Albums.Add(unrelated);
        await db.SaveChangesAsync();
        db.Tracks.Add(new TrackFilesModel { ArrInstance = "Test", ArrId = 2, AlbumId = unrelated.EntryId, HasFile = true, TrackFileId = 99 });
        await db.SaveChangesAsync();
        api.Responses["album"] = "not-json";
        api.Responses["album/1"] = JsonSerializer.Serialize(new
        {
            id = 1,
            foreignAlbumId = "one",
            artistId = 1,
            monitored = true,
            qualityProfileId = 1,
            releaseDate = "2000-01-01T00:00:00Z",
            statistics = new { trackFileCount = removedFile ? 0 : 1, percentOfTracks = removedFile ? 0 : 100 },
            artist = new { id = 1, qualityProfileId = 1 }
        });
        api.Responses["trackfile"] = removedFile ? "[]" : """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = JsonSerializer.Serialize(new[] { new { id = 1, albumId = 1, artistId = 1,
            hasFile = !removedFile, trackFileId = removedFile ? 0 : 71 } });
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var worker = WorkerHistory.Begin(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance,
            "Test", "search", config.ArrInstances["Test"]);
        var recovery = await sync.RecoverLidarrFileMetadataWithEvidenceAsync("Test", CancellationToken.None);
        recovery.Cursor.Should().Be(1);
        recovery.Verified.Should().BeTrue();
        (await sync.HasVerifiedLidarrFileMetadataAsync("Test", CancellationToken.None)).Should().BeTrue();
        var recovered = await db.Albums.SingleAsync(album => album.ArrId == 1);
        recovered.Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        recovered.HasFile.Should().Be(!removedFile);
        recovered.CustomFormatScore.Should().Be(removedFile ? (int?)null : 13);
        var track = await db.Tracks.AsNoTracking().SingleAsync(track => track.ArrId == 1);
        track.HasFile.Should().Be(!removedFile);
        track.TrackFileId.Should().Be(removedFile ? 0 : 71);
        var otherTrack = await db.Tracks.AsNoTracking().SingleAsync(track => track.ArrId == 2);
        otherTrack.HasFile.Should().BeTrue();
        otherTrack.TrackFileId.Should().Be(99);
        var history = await db.WorkerHistory.AsNoTracking().SingleAsync(e => e.SubjectType == "album");
        history.Instance.Should().Be("Test");
        history.Loop.Should().Be("search");
        history.SubjectId.Should().Be("1");
        history.Type.Should().Be("update");
        history.Outcome.Should().Be("completed");
        history.Details.Should().Contain(removedFile ? "HasFile" : "CustomFormatScore");
        var trackHistory = await db.WorkerHistory.AsNoTracking().SingleAsync(e => e.SubjectType == "track");
        trackHistory.SubjectId.Should().Be("1");
        trackHistory.Type.Should().Be("update");
        trackHistory.Details.Should().Contain("HasFile").And.Contain("TrackFileId");
        (await sync.RecoverLidarrFileMetadataAsync("Test", CancellationToken.None)).Should().Be(0);
        (await db.WorkerHistory.CountAsync()).Should().Be(2, "an already-recovered item must not create another history event");
        recovered.Title = "not saved";
        WorkerHistory.CatalogChanges(db).Should().BeEmpty("targeted recovery must dispose its observation scope");
        issues.Verify(r => r.ResolveVerifiedAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<DateTime>(), Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once());
    }

    [Theory]
    [InlineData("""[{"id":1,"albumId":1,"artistId":1,"trackFileId":71}]""")]
    [InlineData("""[{"id":1,"albumId":1,"artistId":1,"hasFile":true}]""")]
    [InlineData("""[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":71}]""")]
    [InlineData("""[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":72}]""")]
    [InlineData("""[{"id":1,"albumId":2,"artistId":1,"hasFile":true,"trackFileId":71}]""")]
    [InlineData("""[{"id":1,"albumId":1,"artistId":2,"hasFile":true,"trackFileId":71}]""")]
    [InlineData("""[{"id":2,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""")]
    public async Task LidarrTargetedRetryRequiresExactNativeTrackFileEvidence(string tracks)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":50}}]""";
        api.Responses["trackfile"] = "[]";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = tracks;
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var worker = WorkerHistory.Begin(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance,
            "Test", "search", config.ArrInstances["Test"]);
        (await sync.RecoverLidarrFileMetadataWithEvidenceAsync("Test", CancellationToken.None)).Verified.Should().BeFalse();
        (await sync.HasVerifiedLidarrFileMetadataAsync("Test", CancellationToken.None)).Should().BeFalse();
        (await db.Albums.SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        var track = await db.Tracks.SingleAsync();
        track.ArrId.Should().Be(1);
        track.HasFile.Should().BeFalse();
        track.TrackFileId.Should().Be(0);
        (await db.WorkerHistory.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("catalog-changed")]
    [InlineData("cursor-changed")]
    [InlineData("row-moved")]
    [InlineData("row-disappeared")]
    [InlineData("album-stats-changed")]
    [InlineData("track-moved")]
    [InlineData("track-disappeared")]
    [InlineData("track-added")]
    [InlineData("track-file-changed")]
    [InlineData("native-track-links-changed")]
    public async Task LidarrTargetedRetryDoesNotResolveAcrossConcurrentChanges(string scenario)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":50}}]""";
        api.Responses["trackfile"] = "[]";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        var path = Path.Combine(Path.GetTempPath(), "lidarr-recovery-" + Guid.NewGuid().ToString("N") + ".db");
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=" + path + ";Pooling=False").Options;
        try
        {
            await using var db = new TorrentarrDbContext(options);
            await db.Database.EnsureCreatedAsync();
            var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
            var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, issues.Object);
            await sync.SyncAsync("Test");
            (await db.Albums.SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
            var cursorKey = ArrSyncService.LidarrMetadataRetryKey("Test");
            object Position(int cursor) => new { Server = ArrActivityTracking.ServerKey(config.ArrInstances["Test"]), Category = "test", Cursor = cursor };
            if (scenario is "catalog-changed" or "cursor-changed") MaintenancePersistence.Write(db, cursorKey, Position(42));
            api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
            api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
            api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
            var reads = 0;
            api.OnRead = route =>
            {
                if (route != "album/1" || ++reads != 2) return;
                using var another = new TorrentarrDbContext(options);
                if (scenario == "catalog-changed")
                {
                    var current = SearchCatalogState.ReadAsync(another, SearchCatalogState.ObservationKey("Test"), CancellationToken.None).GetAwaiter().GetResult()!;
                    MaintenancePersistence.Write(another, SearchCatalogState.ObservationKey("Test"), current with { Version = "changed" });
                }
                else if (scenario == "cursor-changed")
                {
                    MaintenancePersistence.Write(another, cursorKey, Position(99));
                    // A concurrent native change leaves the attempted repair unverified.
                    api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0}]""";
                }
                else if (scenario == "row-moved") another.Database.ExecuteSqlRaw("UPDATE albumfilesmodel SET arrinstance='Other'");
                else if (scenario == "row-disappeared") another.Database.ExecuteSqlRaw("DELETE FROM albumfilesmodel");
                else if (scenario == "track-moved") another.Database.ExecuteSqlRaw("UPDATE trackfilesmodel SET arrinstance='Other'");
                else if (scenario == "track-disappeared") another.Database.ExecuteSqlRaw("DELETE FROM trackfilesmodel");
                else if (scenario == "track-added") another.Database.ExecuteSqlRaw("INSERT INTO trackfilesmodel (albumid, arrinstance, arrid, hasfile, monitored) SELECT entryid, 'Test', 2, 0, 1 FROM albumfilesmodel");
                else if (scenario == "track-file-changed") another.Database.ExecuteSqlRaw("UPDATE trackfilesmodel SET hasfile=1, trackfileid=99");
                else if (scenario == "native-track-links-changed") api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0}]""";
                else api.Responses["album/1"] = api.Responses["album/1"].Replace("\"trackFileCount\":1", "\"trackFileCount\":2");
            };
            await using var services = new ServiceCollection().AddScoped(_ => new TorrentarrDbContext(options)).BuildServiceProvider();
            using var worker = WorkerHistory.Begin(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance,
                "Test", "search", config.ArrInstances["Test"]);
            await sync.RecoverLidarrFileMetadataAsync("Test", CancellationToken.None);
            reads.Should().Be(2);
            if (scenario is "catalog-changed" or "cursor-changed")
            {
                var saved = await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == cursorKey);
                using var position = JsonDocument.Parse(saved.Data);
                position.RootElement.GetProperty("Cursor").GetInt32().Should().Be(scenario == "catalog-changed" ? 42 : 99);
            }
            (await db.WorkerHistory.CountAsync()).Should().Be(0, "an unverified repair must not generate history");
            issues.Verify(r => r.ResolveVerifiedAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<DateTime>(), Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never());
            if (scenario is not ("row-moved" or "row-disappeared"))
                (await db.Albums.AsNoTracking().SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
            if (scenario == "row-moved")
                (await db.Albums.AsNoTracking().SingleAsync()).ArrInstance.Should().Be("Other");
            if (scenario == "row-disappeared")
                (await db.Albums.AsNoTracking().CountAsync()).Should().Be(0);
            if (scenario == "track-moved")
                (await db.Tracks.AsNoTracking().SingleAsync()).ArrInstance.Should().Be("Other");
            if (scenario == "track-disappeared")
                (await db.Tracks.AsNoTracking().CountAsync()).Should().Be(0);
            if (scenario == "track-added")
                (await db.Tracks.AsNoTracking().CountAsync()).Should().Be(2);
            if (scenario == "track-file-changed")
                (await db.Tracks.AsNoTracking().SingleAsync()).TrackFileId.Should().Be(99);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LidarrMetadataRecoveryReceiptRetriesOldIssueWithoutClosingNewerFailure(bool newer)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":50}}]""";
        api.Responses["trackfile"] = "[]";
        // Force an independently failed exact item check, rather than treating
        // routine backlog from the initial catalog as an actionable warning.
        api.Responses["album/1"] = "{}";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, reporter);
        await sync.SyncAsync("Test");
        if (!await db.OperationalIssues.AnyAsync(row => row.Code == "arr.sync.installed-file-metadata"))
            await sync.RecoverLidarrFileMetadataAsync("Test", CancellationToken.None);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == "arr.sync.installed-file-metadata");
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        // Save recovery but simulate interruption before the issue reporter is reached.
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db)
            .RecoverLidarrFileMetadataAsync("Test", CancellationToken.None);
        if (newer)
            await reporter.ReportAsync(new OperationalIssueReport(issue.Code, "system", "New observation", "", "", ArrInstance: "Test", Severity: "warning"));
        await sync.RecoverLidarrFileMetadataAsync("Test", CancellationToken.None);
        (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == issue.Id)).ResolvedAt.HasValue.Should().Be(!newer);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"id\":1,\"albumId\":999,\"artistId\":1}]")]
    public async Task LidarrAlbumMetadataIssuesReconcileWhenTrackInventoryIsWithheld(string trackResponse)
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var issues = new Moq.Mock<Torrentarr.Core.Services.IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, null, null, issues.Object);
        await sync.SyncAsync("Test");
        issues.Invocations.Clear();
        db.ChangeTracker.Clear();

        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"album","title":"Album","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["track"] = trackResponse;
        api.Responses["trackfile"] = "[]";
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        (await db.Tracks.SingleAsync()).ArrId.Should().Be(1);
        issues.Verify(r => r.ReportAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once());

        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"customFormatScore":13,"qualityCutoffNotMet":false}]""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        (await db.Tracks.SingleAsync()).ArrId.Should().Be(1);
        issues.Verify(r => r.ResolveVerifiedAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<DateTime>(), Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never());

        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"album","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":1,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Albums.SingleAsync()).Reason.Should().NotBe(SonarrSearchScope.FileMetadataUnavailable);
        var track = await db.Tracks.SingleAsync();
        track.HasFile.Should().BeTrue();
        track.TrackFileId.Should().Be(71);
        issues.Verify(r => r.ResolveVerifiedAsync(Moq.It.Is<Torrentarr.Core.Services.OperationalIssueReport>(r => r.Code == "arr.sync.installed-file-metadata"), Moq.It.IsAny<DateTime>(), Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Once());
    }

    [Fact]
    public async Task Tracks_LegacyTransitionUpdatesAndRemovalsStayWithinInstance()
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var legacy = await db.Tracks.SingleAsync();
        legacy.ArrId = 0;
        db.Tracks.Add(new() { ArrInstance = "Other", ArrId = 1, AlbumId = legacy.AlbumId, Title = "Other" });
        await db.SaveChangesAsync();
        api.Responses["track"] = "[]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Tracks.SingleAsync(t => t.ArrInstance == "Test")).ArrId.Should().Be(0);
        api.Responses.Remove("track");
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var current = await db.Tracks.SingleAsync(t => t.ArrInstance == "Test");
        current.ArrId.Should().Be(1);
        current.EntryId.Should().NotBe(legacy.EntryId);
        var stableId = current.EntryId;
        api.Responses["track"] = "[{\"id\":1,\"albumId\":1,\"artistId\":1,\"title\":\"Changed\",\"trackNumber\":\"A\"},{\"id\":2,\"albumId\":1,\"artistId\":1,\"title\":\"New\"}]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        current = await db.Tracks.SingleAsync(t => t.ArrInstance == "Test" && t.ArrId == 1);
        current.EntryId.Should().Be(stableId);
        current.Title.Should().Be("Changed");
        (await db.Tracks.CountAsync(t => t.ArrInstance == "Test")).Should().Be(2);
        api.Responses.Remove("track");
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Tracks.CountAsync(t => t.ArrInstance == "Test")).Should().Be(1);
        (await db.Tracks.SingleAsync(t => t.ArrInstance == "Other")).Title.Should().Be("Other");
        api.Responses["track"] = "[{\"id\":1,\"albumId\":999,\"artistId\":1,\"title\":\"Unmapped\"}]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Tracks.SingleAsync(t => t.ArrInstance == "Test")).Title.Should().Be("Track");
    }

    [Theory]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task LegacyCatalogOwnersMigrateOnlyVerifiedIdentityAndRebuildUnboundRows(string type)
    {
        using var api = new ArrSyncStub();
        var lidarr = type == "lidarr";
        var nameField = lidarr ? "artistName" : "authorName";
        var externalField = lidarr ? "foreignArtistId" : "foreignAuthorId";
        var resource = lidarr ? "artist" : "author";
        var catalog = JsonSerializer.Serialize(new[]
        {
            (11, "Same", "current"), (12, "Same", "bound"), (13, "Renamed", "renamed"),
            (14, "Same", "ambiguous"), (15, "Same", "AMBIGUOUS"), (16, "New", "new")
        }.Select(row => new Dictionary<string, object> { ["id"] = row.Item1, [nameField] = row.Item2, [externalField] = row.Item3, ["monitored"] = true, ["qualityProfileId"] = 1 }));
        api.Responses[resource] = catalog;
        api.Responses[lidarr ? "album" : "book"] = "[]";
        api.Responses["track"] = "[]";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = type, URI = api.Url, Category = "test", APIKey = "test" };
        var binding = QualityProfileSwitcherService.BindingPrefix(config.ArrInstances["Test"]);
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var stored = new (int Entry, int ArrId, string Name, int? Original, string? Binding)[]
        {
            (101, 0, "Same", 2, null), (102, 0, "Same", 3, binding + "bound"),
            (103, 0, "Old name", 4, binding + "renamed"), (104, 11, "Same", null, null),
            (105, 0, "Old name", 5, binding + "current"), (106, 0, "Same", 6, binding + "ambiguous"),
            (107, 0, "Same", 7, "wrong:" + binding + "new"), (108, 0, "Same", null, null)
        };
        if (lidarr)
            db.Artists.AddRange(stored.Select(row => new Torrentarr.Infrastructure.Database.Models.ArtistFilesModel { EntryId = row.Entry, ArrId = row.ArrId, Title = row.Name, ArrInstance = "Test", OriginalProfileId = row.Original, CurrentProfileId = row.Original.HasValue ? 1 : null, ProfileRecoveryBinding = row.Binding }));
        else
            db.Authors.AddRange(stored.Select(row => new Torrentarr.Infrastructure.Database.Models.AuthorFilesModel { EntryId = row.Entry, ArrId = row.ArrId, Title = row.Name, ArrInstance = "Test", OriginalProfileId = row.Original, CurrentProfileId = row.Original.HasValue ? 1 : null, ProfileRecoveryBinding = row.Binding }));
        await db.SaveChangesAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        api.Responses[resource] = "[]";
        await sync.SyncAsync("Test");
        (lidarr ? await db.Artists.CountAsync() : await db.Authors.CountAsync()).Should().Be(8);
        api.Responses[resource] = catalog;
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        db.ChangeTracker.Clear();
        var actual = lidarr
            ? await db.Artists.ToDictionaryAsync(row => row.ArrId, row => new { row.EntryId, row.OriginalProfileId, row.ProfileRecoveryBinding })
            : await db.Authors.ToDictionaryAsync(row => row.ArrId, row => new { row.EntryId, row.OriginalProfileId, row.ProfileRecoveryBinding });
        actual.Keys.Should().BeEquivalentTo(new[] { 11, 12, 13, 14, 15, 16 });
        actual[11].EntryId.Should().Be(104);
        actual[11].OriginalProfileId.Should().Be(5);
        actual[11].ProfileRecoveryBinding.Should().Be(binding + "current");
        actual[12].EntryId.Should().Be(102);
        actual[12].OriginalProfileId.Should().Be(3);
        actual[13].EntryId.Should().Be(103);
        actual[13].OriginalProfileId.Should().Be(4);
        foreach (var id in new[] { 14, 15, 16 }) actual[id].OriginalProfileId.Should().BeNull();
        var archives = await db.MaintenanceState.Where(row => row.Key.EndsWith("|profile-orphan")).ToListAsync();
        archives.Should().HaveCount(3);
        foreach (var id in new[] { 2, 6, 7 }) archives.Should().Contain(row => row.Data.Contains("\"OriginalProfileId\":" + id));
        await sync.SyncAsync("Test");
        (await db.MaintenanceState.CountAsync(row => row.Key.EndsWith("|profile-orphan"))).Should().Be(3);
        (lidarr ? await db.Artists.CountAsync() : await db.Authors.CountAsync()).Should().Be(6);
    }

    [Fact]
    public async Task PartialArtistEmptyInventory_DoesNotRemoveOtherStoredTracks()
    {
        using var api = new ArrSyncStub();
        api.Responses["artist"] = "[{\"id\":1,\"foreignArtistId\":\"one\",\"artistName\":\"One\",\"monitored\":true,\"qualityProfileId\":1},{\"id\":2,\"foreignArtistId\":\"two\",\"artistName\":\"Two\",\"monitored\":true,\"qualityProfileId\":1}]";
        api.Responses["album"] = "[{\"id\":1,\"foreignAlbumId\":\"one\",\"artistId\":1,\"monitored\":true},{\"id\":2,\"foreignAlbumId\":\"two\",\"artistId\":2,\"monitored\":true}]";
        api.Responses["track:1"] = "[{\"id\":1,\"albumId\":1,\"artistId\":1,\"title\":\"One\"}]";
        api.Responses["track:2"] = "[{\"id\":2,\"albumId\":2,\"artistId\":2,\"title\":\"Two\"}]";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        api.Responses["track:2"] = "[]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Tracks.OrderBy(t => t.ArrId).Select(t => t.Title).ToListAsync()).Should().Equal("One", "Two");
    }

    [Fact]
    public async Task EpisodeEditsAdditionsAndRemovals_PreserveOtherRowsAndSearchFlags()
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "sonarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var episode = await db.Episodes.SingleAsync();
        var id = episode.EntryId;
        episode.Searched = true;
        db.Episodes.Add(new() { ArrInstance = "Other", ArrId = 1, Title = "Other" });
        await db.SaveChangesAsync();
        api.Responses["episode"] = "[{\"id\":1,\"seriesId\":1,\"title\":\"Changed\",\"monitored\":true,\"hasFile\":false,\"seasonNumber\":1,\"episodeNumber\":1,\"airDateUtc\":\"2000-01-01T00:00:00Z\"},{\"id\":2,\"seriesId\":1,\"title\":\"New\",\"monitored\":true,\"hasFile\":false,\"seasonNumber\":1,\"episodeNumber\":2,\"airDateUtc\":\"2000-01-02T00:00:00Z\"}]";
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        episode = await db.Episodes.SingleAsync(e => e.ArrInstance == "Test" && e.ArrId == 1);
        episode.EntryId.Should().Be(id);
        episode.Title.Should().Be("Changed");
        episode.Searched.Should().BeTrue();
        (await db.Episodes.CountAsync(e => e.ArrInstance == "Test")).Should().Be(2);
        api.Responses.Remove("episode");
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Episodes.CountAsync(e => e.ArrInstance == "Test")).Should().Be(1);
        (await db.Episodes.SingleAsync(e => e.ArrInstance == "Other")).Title.Should().Be("Other");
    }

    [Theory]
    [InlineData("radarr", "moviesfilesmodel")]
    [InlineData("sonarr", "episodefilesmodel")]
    [InlineData("lidarr", "albumfilesmodel")]
    [InlineData("readarr", "bookfilesmodel")]
    public async Task SuccessfulSync_PreservesProgress_AndResetsChangedEligibility(string type, string table)
    {
        using var api = new ArrSyncStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new ArrInstanceConfig { Type = type, URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        if (type == "lidarr")
        {
            var track = await db.Tracks.SingleAsync();
            track.Title.Should().Be("Track");
            track.Monitored.Should().BeTrue();
            track.Duration.Should().Be(180);
        }
        var profileSql = "SELECT QualityProfileName AS Value FROM " + table;
        (await db.Database.SqlQueryRaw<string>(profileSql).SingleAsync()).Should().Be("Default");
        var updateSql = "UPDATE " + table + " SET searched = 1, upgrade = 1";
        var flagsSql = "SELECT searched + upgrade AS Value FROM " + table;
        (await db.Database.ExecuteSqlRawAsync(updateSql)).Should().Be(1);
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        var flags = await db.Database.SqlQueryRaw<int>(flagsSql).SingleAsync();
        flags.Should().Be(2);
        api.Monitored = false;
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Database.SqlQueryRaw<int>(flagsSql).SingleAsync()).Should().Be(0);
        if (type == "lidarr")
            (await db.Tracks.SingleAsync()).Monitored.Should().BeFalse();
        api.Monitored = true;
        db.ChangeTracker.Clear();
        await sync.SyncAsync("Test");
        (await db.Database.SqlQueryRaw<int>(flagsSql).SingleAsync()).Should().Be(0);
    }

    [Fact]
    public async Task LidarrLateCrossArtistDuplicatePreservesPreviouslyCommittedTrackRows()
    {
        using var api = new ArrSyncStub();
        api.Responses["artist"] = """[{"id":1,"artistName":"One","monitored":true,"qualityProfileId":1},{"id":2,"artistName":"Two","monitored":true,"qualityProfileId":1}]""";
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":0,"percentOfTracks":0}},{"id":2,"foreignAlbumId":"two","artistId":2,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":0,"percentOfTracks":0}}]""";
        api.Responses["track:1"] = """[{"id":1,"artistId":1,"albumId":1,"title":"First","trackNumber":"A","hasFile":false,"trackFileId":0,"duration":120000}]""";
        api.Responses["track:2"] = """[{"id":2,"artistId":2,"albumId":2,"title":"Second","trackNumber":"B","hasFile":false,"trackFileId":0,"duration":180000}]""";
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        db.ChangeTracker.Clear();
        var before = await db.Tracks.AsNoTracking().OrderBy(row => row.EntryId).ToListAsync();
        before.Should().HaveCount(2);
        api.Responses["track:1"] = """[{"id":1,"artistId":1,"albumId":1,"title":"Uncommitted change","trackNumber":"9","hasFile":true,"trackFileId":8}]""";
        api.Responses["track:2"] = """[{"id":1,"artistId":2,"albumId":2,"title":"Late duplicate","trackNumber":"10","hasFile":true,"trackFileId":9}]""";
        var previousRequests = api.TrackRequests;
        await FluentActions.Awaiting(() => sync.SyncAsync("Test")).Should().ThrowAsync<IOException>();
        api.TrackRequests.Should().Be(previousRequests + 2);
        db.ChangeTracker.Clear();
        var after = await db.Tracks.AsNoTracking().OrderBy(row => row.EntryId).ToListAsync();
        after.Should().BeEquivalentTo(before, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task LidarrTracksOnlyChangedRowsAndPreservesHeldSnapshotsAndHistory()
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":0,"percentOfTracks":0}}]""";
        api.Responses["track"] = NativeTracks((1, "One"), (2, "Two"), (3, "Three"), (4, "Four"));
        var config = new TorrentarrConfig();
        var arr = config.ArrInstances["Test"] = new() { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        var albumId = (await db.Albums.AsNoTracking().SingleAsync()).EntryId;
        db.Tracks.Add(new() { ArrInstance = "Sibling", ArrId = 2, Title = "Other instance", AlbumId = albumId });
        await db.SaveChangesAsync();
        // Simulate older databases containing an explicitly inserted zero primary key.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO trackfilesmodel (entryid, albumid, arrinstance, arrid, title, tracknumber, duration, hasfile, trackfileid, monitored)
            VALUES (0, {albumId}, 'Test', 6, 'Old six', '6', 180, 0, 0, 1)
            """);
        db.ChangeTracker.Clear();
        var pretracked = await db.Tracks.SingleAsync(track => track.ArrInstance == "Test" && track.ArrId == 1);
        var oldId = (await db.Tracks.AsNoTracking().SingleAsync(track => track.ArrInstance == "Test" && track.ArrId == 2)).EntryId;
        api.Responses["track"] = NativeTracks((1, "One"), (2, "Updated"), (4, "Four"), (5, "Five"), (6, "Updated six"));
        using (WorkerHistory.Begin(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, "Test", "search", arr))
            await sync.SyncAsync("Test");

        var rows = await db.Tracks.AsNoTracking().Where(track => track.ArrInstance == "Test").OrderBy(track => track.ArrId).ToArrayAsync();
        rows.Select(track => track.ArrId).Should().Equal(1, 2, 4, 5, 6);
        rows.Select(track => track.Title).Should().Equal("One", "Updated", "Four", "Five", "Updated six");
        rows[1].EntryId.Should().Be(oldId);
        rows[4].EntryId.Should().Be(0);
        (await db.Tracks.AsNoTracking().SingleAsync(track => track.ArrInstance == "Sibling")).Title.Should().Be("Other instance");
        db.ChangeTracker.Entries<TrackFilesModel>().Select(entry => entry.Entity.ArrId).Should().BeEquivalentTo(new[] { 1, 2, 5, 6 });
        db.Tracks.Local.Single(track => track.ArrId == 1).Should().BeSameAs(pretracked);
        var history = await db.WorkerHistory.AsNoTracking().Where(row => row.SubjectType == "track").ToListAsync();
        history.Select(row => (row.SubjectId, row.Type)).Should().BeEquivalentTo(new[] { ("2", "update"), ("3", "delete"), ("5", "add"), ("6", "update") });
        history.Single(row => row.SubjectId == "2").Details.Should().Contain("Two").And.Contain("Updated");

        db.ChangeTracker.Clear();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["album/1"] = "{}";
        await sync.SyncAsync("Test");
        (await db.Albums.AsNoTracking().SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        db.ChangeTracker.Entries<TrackFilesModel>().Select(entry => entry.Entity.ArrId).Should().BeEquivalentTo(new[] { 1, 2, 4, 5, 6 });
        (await db.Tracks.AsNoTracking().Where(track => track.ArrInstance == "Test").OrderBy(track => track.ArrId).ToListAsync()).Should().BeEquivalentTo(rows);

        static string NativeTracks(params (int Id, string Title)[] entries) => JsonSerializer.Serialize(entries.Select(track => new
        {
            id = track.Id,
            albumId = 1,
            artistId = 1,
            title = track.Title,
            trackNumber = track.Id.ToString(),
            hasFile = false,
            trackFileId = 0,
            duration = 180000
        }));
    }

    [Theory]
    [InlineData("1", "integer")]
    [InlineData("A", "text")]
    public async Task LidarrTrackRequestFailure_PreservesExistingTracks(string trackNumber, string storedType)
    {
        using var api = new ArrSyncStub { TrackNumber = trackNumber };
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new ArrInstanceConfig { Type = "lidarr", URI = api.Url, Category = "test", APIKey = "test" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        await sync.SyncAsync("Test");
        db.ChangeTracker.Clear();
        (await db.Tracks.SingleAsync()).TrackNumber.Should().Be(trackNumber);
        (await db.Database.SqlQueryRaw<string>("SELECT typeof(tracknumber) AS Value FROM trackfilesmodel").SingleAsync()).Should().Be(storedType);
        (await db.Database.SqlQueryRaw<string>("SELECT type AS Value FROM pragma_table_info('trackfilesmodel') WHERE name='tracknumber'").SingleAsync()).Should().Be("INTEGER");
        api.FailTracks = true;
        db.ChangeTracker.Clear();
        await FluentActions.Awaiting(() => sync.SyncAsync("Test")).Should().ThrowAsync<Exception>();
        (await db.Tracks.SingleAsync()).Title.Should().Be("Track");
    }
}

internal sealed class ArrSyncStub : IDisposable
{
    private readonly WebApplication _app;
    public string Url { get; }
    public bool Monitored { get; set; } = true;
    public bool FailTracks { get; set; }
    public string? EpisodeAirDate { get; set; } = "2000-01-01T00:00:00Z";
    public Dictionary<string, string> Responses { get; } = new();
    public Action<string>? OnRead { get; set; }
    private int _trackRequests;
    public int TrackRequests => Volatile.Read(ref _trackRequests);
    public string TrackNumber { get; set; } = "1";
    public ArrSyncStub()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        // Bind port zero directly so another fixture cannot claim a probed-and-released port.
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.Run(ServeAsync);
        _app.StartAsync().GetAwaiter().GetResult();
        Url = _app.Urls.Single();
    }
    private async Task ServeAsync(HttpContext request)
    {
        var resource = request.Request.Path.Value!.Split('/').Last();
        var relative = request.Request.Path.Value!.Split('/', 4).Last();
        OnRead?.Invoke(relative);
        if (resource == "track") Interlocked.Increment(ref _trackRequests);
        if (resource == "track" && (FailTracks || string.IsNullOrEmpty(request.Request.Query["artistId"])))
        {
            request.Response.StatusCode = FailTracks ? 500 : 400;
            return;
        }
        if (Responses.TryGetValue(resource + ":album:" + request.Request.Query["albumId"], out var response)
            || request.Request.Query.ContainsKey("seriesId") && Responses.TryGetValue(resource + ":" + request.Request.Query["seriesId"], out response)
            || Responses.TryGetValue(resource + ":" + request.Request.Query["artistId"], out response)
            || Responses.TryGetValue(resource + ":" + request.Request.Query["authorId"], out response)
            || relative != resource && Responses.TryGetValue(relative, out response)
            || Responses.TryGetValue(resource, out response))
        {
            request.Response.ContentType = "application/json";
            await request.Response.WriteAsync(response);
            return;
        }
        object data = resource switch
        {
            "api" => new { current = "v3" },
            "status" => new { version = "4.0.0" },
            "qualityprofile" => new[] { new { id = 1, name = "Default" } },
            "movie" => new[] { new { id = 1, tmdbId = 1, title = "Movie", monitored = Monitored, year = 2000, qualityProfileId = 1, hasFile = false } },
            "series" => new[] { new { id = 1, tvdbId = 1, title = "Series", monitored = Monitored, qualityProfileId = 1 } },
            "episode" => new[] { new { id = 1, seriesId = 1, title = "Episode", monitored = Monitored, seasonNumber = 1, episodeNumber = 1, airDateUtc = EpisodeAirDate, hasFile = false } },
            "artist" => new[] { new { id = 1, foreignArtistId = "artist", artistName = "Artist", monitored = Monitored, qualityProfileId = 1 } },
            "album" => new[] { new { id = 1, foreignAlbumId = "album", title = "Album", artistId = 1, monitored = Monitored, releaseDate = "2000-01-01T00:00:00Z" } },
            "track" => new[] { new { id = 1, albumId = 1, artistId = 1, title = "Track", trackNumber = TrackNumber, hasFile = false, trackFileId = 0, duration = 180000 } },
            "author" => new[] { new { id = 1, foreignAuthorId = "author", authorName = "Author", monitored = Monitored, qualityProfileId = 1 } },
            "book" => new[] { new { id = 1, foreignBookId = "book", title = "Book", authorId = 1, monitored = Monitored, releaseDate = "2000-01-01T00:00:00Z" } },
            _ => Array.Empty<object>()
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data));
        request.Response.ContentType = "application/json";
        request.Response.ContentLength = bytes.Length;
        await request.Response.Body.WriteAsync(bytes);
    }
    public void Dispose()
    {
        _app.StopAsync().GetAwaiter().GetResult();
        _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

/// <summary>
/// Tests for ArrSyncService using a test database and stubbed provider responses.
/// </summary>
public sealed class ArrSyncServiceTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OmbiDefaultPollDoesNotForwardCredentialOrAcceptRedirectedEvidence(bool skipTls)
    {
        await using var target = new Torrentarr.Infrastructure.Tests.ApiClients.ArrRedirectTests.RedirectFixture(
            """[{"theMovieDbId":1,"approved":true}]""");
        await using var origin = new Torrentarr.Infrastructure.Tests.ApiClients.ArrRedirectTests.RedirectFixture(
            _ => (307, target.BaseUrl));
        var arr = MakeInstance("radarr");
        arr.Search.SearchMissing = true;
        arr.Search.Ombi = new OmbiConfig
        {
            SearchOmbiRequests = true,
            OmbiURI = origin.BaseUrl,
            OmbiAPIKey = "fixture",
            ApprovedOnly = true,
            SkipTLSVerify = skipTls
        };
        var config = new TorrentarrConfig { ArrInstances = new() { ["Radarr"] = arr } };
        _db.Movies.Add(new MoviesFilesModel { ArrInstance = "Radarr", ArrId = 1, TmdbId = 1, Monitored = true });
        await _db.SaveChangesAsync();

        await CreateService(config).MarkRequestsAsync("Radarr");

        target.ReceivedKeys.Should().BeEmpty();
        origin.ReceivedKeys.Should().ContainSingle().Which.Should().Be("fixture");
        (await _db.Movies.AsNoTracking().SingleAsync()).IsRequest.Should().BeFalse();
    }

    [Fact]
    public void GetCustomFormatNames_CombinesReportedTrackFormatsAndDistinguishesUnknownFromEmpty()
    {
        ArrSyncService.GetCustomFormatNames([null, []]).Should().BeNull();
        ArrSyncService.GetCustomFormatNames([[], []]).Should().BeEmpty();
        ArrSyncService.GetCustomFormatNames([
            [new CustomFormat { Name = " Lossless " }, new CustomFormat { Name = "FLAC" }],
            [new CustomFormat { Name = "flac" }, new CustomFormat { Name = "Vinyl" }],
            null
        ]).Should().Equal("FLAC", "Lossless", "Vinyl");
    }

    private readonly string _dbName;
    private readonly SqliteConnection _keepAlive;
    private readonly TorrentarrDbContext _db;

    public ArrSyncServiceTests()
    {
        _dbName = $"arrsync-{Guid.NewGuid():N}";
        var cs = $"Data Source={_dbName};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(cs);
        _keepAlive.Open();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(cs).Options;
        _db = new TorrentarrDbContext(options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _keepAlive.Dispose();
    }

    private ArrSyncService CreateService(TorrentarrConfig? config = null)
    {
        config ??= new TorrentarrConfig();
        return new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, _db);
    }

    private static ArrInstanceConfig MakeInstance(string type, string uri = "http://localhost:7878")
        => new() { Category = "test-cat", Type = type, URI = uri, APIKey = "key" };

    // ── SyncAsync – fast exits ─────────────────────────────────────────────────

    [Fact]
    public async Task SyncAsync_InstanceNotFound_DoesNotThrow()
    {
        var svc = CreateService();

        var act = async () => await svc.SyncAsync("nonexistent");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SyncAsync_UnconfiguredUri_ChangeMeValue_DoesNotThrow()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["test"] = MakeInstance("radarr", "CHANGE_ME")
            }
        };
        var svc = CreateService(config);

        var act = async () => await svc.SyncAsync("test");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SyncAsync_EmptyUri_DoesNotThrow()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["test"] = MakeInstance("sonarr", "")
            }
        };
        var svc = CreateService(config);

        var act = async () => await svc.SyncAsync("test");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SyncAsync_ReadarrChangeMeUri_DoesNotThrow()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["Readarr-Books"] = MakeInstance("readarr", "CHANGE_ME")
            }
        };
        var svc = CreateService(config);

        var act = async () => await svc.SyncAsync("Readarr-Books");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SyncAsync_UnknownArrType_DoesNotThrow()
    {
        // Switch default branch: logs a warning and returns, no network call.
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["test"] = MakeInstance("plex")
            }
        };
        var svc = CreateService(config);

        var act = async () => await svc.SyncAsync("test");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SyncAsync_PreCancelledToken_InstanceNotFound_DoesNotThrow()
    {
        var svc = CreateService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // No async work is started when the instance is not found, so the
        // pre-cancelled token is irrelevant and must not cause an exception.
        var act = async () => await svc.SyncAsync("nonexistent", cts.Token);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task MarkRequestsAsync_SearchMissingFalse_DoesNotMarkIsRequest()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["Radarr"] = new ArrInstanceConfig
                {
                    Type = "radarr",
                    Category = "movies",
                    URI = "http://localhost:7878",
                    APIKey = "key",
                    Search = new SearchConfig
                    {
                        SearchMissing = false,
                        Overseerr = new OverseerrConfig
                        {
                            SearchOverseerrRequests = true,
                            OverseerrURI = "http://localhost:5055",
                            OverseerrAPIKey = "key"
                        }
                    }
                }
            }
        };
        var svc = CreateService(config);
        _db.Movies.Add(new MoviesFilesModel
        {
            Title = "Requested",
            ArrInstance = "Radarr",
            TmdbId = 99,
            IsRequest = false
        });
        await _db.SaveChangesAsync();

        await svc.MarkRequestsAsync("Radarr");

        (await _db.Movies.SingleAsync()).IsRequest.Should().BeFalse();
    }

    [Fact]
    public async Task SeerrRequestMarksOnlySelectedSeasonsAndClearsWhenProviderIsDisabled()
    {
        var arr = MakeInstance("sonarr");
        arr.Search.SearchMissing = true;
        arr.Search.Overseerr = new OverseerrConfig
        {
            SearchOverseerrRequests = true,
            OverseerrURI = "http://seerr.test",
            OverseerrAPIKey = "fixture",
            ApprovedOnly = true
        };
        var svc = CreateService(new TorrentarrConfig { ArrInstances = new() { ["Sonarr"] = arr } });
        _db.Series.Add(new SeriesFilesModel { EntryId = 1, ArrId = 1, ArrInstance = "Sonarr", TvdbId = 123 });
        foreach (var (name, id, season) in new[] { ("Sonarr", 1, 1), ("Sonarr", 2, 2), ("Sonarr", 3, 3), ("Sibling", 1, 2) })
            _db.Episodes.Add(new EpisodeFilesModel
            {
                ArrInstance = name,
                ArrId = id,
                SeriesId = 1,
                ArrSeriesId = 1,
                SeasonNumber = season,
                EpisodeNumber = 1,
                IsRequest = true
            });
        await _db.SaveChangesAsync();

        var missingScope = false;
        using var http = new HttpClient(new OverseerrRequestFetcherTests.StubHandler
        {
            OnSend = req => OverseerrRequestFetcherTests.Json(req.RequestUri!.AbsolutePath.EndsWith("/request")
                ? missingScope
                    ? """{"results":[{"type":"tv","status":2,"media":{"tmdbId":12345,"tvdbId":123}}]}"""
                    : """{"results":[{"type":"tv","status":2,"seasons":[{"seasonNumber":2,"status":2},{"seasonNumber":3,"status":3}],"media":{"tmdbId":12345,"tvdbId":123}}]}"""
                : """{"firstAirDate":"2020-01-01"}""")
        });
        async Task<int[]> Marked() => await _db.Episodes.AsNoTracking().Where(e => e.ArrInstance == "Sonarr" && e.IsRequest)
            .Select(e => e.SeasonNumber).ToArrayAsync();

        await svc.MarkRequestsAsync("Sonarr", http, CancellationToken.None);
        (await Marked()).Should().Equal(2);
        missingScope = true;
        await svc.MarkRequestsAsync("Sonarr", http, CancellationToken.None);
        (await Marked()).Should().Equal(2);
        arr.Search.Overseerr.SearchOverseerrRequests = false;
        await svc.MarkRequestsAsync("Sonarr", http, CancellationToken.None);
        (await Marked()).Should().BeEmpty();
        (await _db.Episodes.AsNoTracking().SingleAsync(e => e.ArrInstance == "Sibling")).IsRequest.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisabledProviderEvidenceRetiresWhileOtherProviderIsOfflineAcrossRestart(bool disableOmbi)
    {
        var arr = MakeInstance("radarr");
        arr.Search.SearchMissing = true;
        arr.Search.Ombi = new OmbiConfig
        {
            SearchOmbiRequests = true,
            OmbiURI = "http://ombi.test",
            OmbiAPIKey = "fixture"
        };
        arr.Search.Overseerr = new OverseerrConfig
        {
            SearchOverseerrRequests = true,
            OverseerrURI = "http://seerr.test",
            OverseerrAPIKey = "fixture",
            Is4K = true
        };
        var config = new TorrentarrConfig { ArrInstances = new() { ["Radarr"] = arr } };
        _db.Movies.AddRange(new[] { 1, 2, 3 }.Select(id =>
            new MoviesFilesModel { ArrInstance = "Radarr", ArrId = id, TmdbId = id }));
        _db.Movies.Add(new MoviesFilesModel { ArrInstance = "Sibling", ArrId = 1, TmdbId = 1, IsRequest = true });
        await _db.SaveChangesAsync();

        var offline = false;
        var attemptedWhileOffline = new List<string>();
        using var http = new HttpClient(new OverseerrRequestFetcherTests.StubHandler
        {
            OnSend = req =>
            {
                if (offline)
                {
                    attemptedWhileOffline.Add(req.RequestUri!.Host);
                    return new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway);
                }
                if (req.RequestUri!.Host == "ombi.test")
                    return OverseerrRequestFetcherTests.Json("""[{"theMovieDbId":1,"approved":true},{"theMovieDbId":3,"approved":true}]""");
                if (req.RequestUri.AbsolutePath.EndsWith("/request"))
                    return OverseerrRequestFetcherTests.Json("""
                        {"results":[{"type":"movie","status":2,"is4k":true,"media":{"tmdbId":2}},
                        {"type":"movie","status":2,"is4k":true,"media":{"tmdbId":3}}]}
                        """);
                return OverseerrRequestFetcherTests.Json("""{"releaseDate":"2020-01-01"}""");
            }
        });
        async Task<int[]> Marked(TorrentarrDbContext db) => await db.Movies.AsNoTracking()
            .Where(item => item.ArrInstance == "Radarr" && item.IsRequest).OrderBy(item => item.TmdbId)
            .Select(item => item.TmdbId).ToArrayAsync();

        await CreateService(config).MarkRequestsAsync("Radarr", http, CancellationToken.None);
        (await Marked(_db)).Should().Equal(1, 2, 3);

        if (disableOmbi) arr.Search.Ombi.SearchOmbiRequests = false;
        else arr.Search.Overseerr.SearchOverseerrRequests = false;
        offline = true;
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite($"Data Source={_dbName};Mode=Memory;Cache=Shared").Options;
        await using var reopened = new TorrentarrDbContext(options);
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, reopened)
            .MarkRequestsAsync("Radarr", http, CancellationToken.None);
        (await Marked(reopened)).Should().Equal(disableOmbi ? 2 : 1, 3);
        (await reopened.Movies.AsNoTracking().SingleAsync(item => item.ArrInstance == "Sibling")).IsRequest.Should().BeTrue();

        await using var restartedAgain = new TorrentarrDbContext(options);
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, restartedAgain)
            .MarkRequestsAsync("Radarr", http, CancellationToken.None);
        (await Marked(restartedAgain)).Should().Equal(disableOmbi ? 2 : 1, 3);
        var remaining = disableOmbi ? "seerr.test" : "ombi.test";
        attemptedWhileOffline.Should().Equal(remaining, remaining);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("credential")]
    [InlineData("processing-only")]
    public async Task CatalogStartupInvalidatesChangedRequestEvidenceBeforeTheNextProviderPoll(string change)
    {
        var arr = MakeInstance("radarr");
        arr.Search.SearchMissing = true;
        arr.Search.SearchRequestsEvery = 86400;
        arr.Search.Ombi = new OmbiConfig { SearchOmbiRequests = true, OmbiURI = "http://ombi.test", OmbiAPIKey = "fixture" };
        arr.Search.Overseerr = new OverseerrConfig { SearchOverseerrRequests = true, OverseerrURI = "http://seerr.test", OverseerrAPIKey = "fixture" };
        var config = new TorrentarrConfig { ArrInstances = new() { ["Radarr"] = arr } };
        _db.Movies.AddRange(new[] { 1, 2 }.Select(id =>
            new MoviesFilesModel { ArrInstance = "Radarr", ArrId = id, TmdbId = id, IsRequest = true }));
        var ombi = RequestProviderEvidence.Identity(arr, "ombi", arr.Search.Ombi.OmbiURI, arr.Search.Ombi.OmbiAPIKey,
            arr.Search.Ombi.ApprovedOnly, arr.Search.Ombi.SkipTLSVerify);
        var seerr = RequestProviderEvidence.Identity(arr, "seerr", arr.Search.Overseerr.OverseerrURI, arr.Search.Overseerr.OverseerrAPIKey,
            arr.Search.Overseerr.ApprovedOnly, arr.Search.Overseerr.SkipTLSVerify, arr.Search.Overseerr.Is4K);
        _db.MaintenanceState.Add(new()
        {
            Key = RequestProviderEvidence.Key("Radarr"),
            Data = Newtonsoft.Json.JsonConvert.SerializeObject(
            new RequestProviderEvidence(RequestProviderEvidence.PolicyKey(ombi, seerr), false, new(ombi, [new(1)]), new(seerr, [new(2)])))
        });
        await _db.SaveChangesAsync();

        if (change == "disable") arr.Search.Ombi.SearchOmbiRequests = false;
        else arr.Search.Ombi.OmbiAPIKey = "rotated-fixture";
        arr.ProcessingOnly = change == "processing-only";
        // Stop at the next SyncAsync step after local request-policy reconciliation;
        // the catalog/Arr are deliberately not contacted in this startup test.
        var imports = new Mock<IArrImportService>();
        var sentinel = new IOException("fixture stop before Arr catalog fetch");
        imports.Setup(service => service.ReconcileImportRescuesAsync("test-cat", It.IsAny<CancellationToken>())).ThrowsAsync(sentinel);
        await using var reopened = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite($"Data Source={_dbName};Mode=Memory;Cache=Shared").Options);
        var service = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, reopened, torrents: null, deletion: null, imports: imports.Object);
        Func<Task> sync = () => service.SyncAsync("Radarr");
        (await sync.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(sentinel);
        (await reopened.Movies.AsNoTracking().Where(item => item.IsRequest).Select(item => item.TmdbId).ToArrayAsync())
            .Should().Equal(2);
    }

    [Fact]
    public async Task LegacyAggregateIsNeverAttributedToTheProviderStillEnabledAfterPolicyChanges()
    {
        var arr = MakeInstance("radarr");
        arr.Search.SearchMissing = true;
        arr.Search.Ombi = new OmbiConfig { SearchOmbiRequests = true, OmbiURI = "http://ombi.test", OmbiAPIKey = "fixture" };
        arr.Search.Overseerr = new OverseerrConfig
        {
            SearchOverseerrRequests = true,
            OverseerrURI = "http://seerr.test",
            OverseerrAPIKey = "fixture",
            Is4K = true
        };
        var service = CreateService(new TorrentarrConfig { ArrInstances = new() { ["Radarr"] = arr } });
        _db.Movies.Add(new MoviesFilesModel { ArrInstance = "Radarr", ArrId = 1, TmdbId = 1, IsRequest = true });
        await _db.SaveChangesAsync();
        using var http = new HttpClient(new OverseerrRequestFetcherTests.StubHandler
        {
            OnSend = _ => new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway)
        });

        await service.MarkRequestsAsync("Radarr", http, CancellationToken.None);
        (await _db.Movies.AsNoTracking().SingleAsync()).IsRequest.Should().BeTrue("first failed bootstrap cannot attribute older flags");
        arr.Search.Overseerr.Is4K = false;
        await service.MarkRequestsAsync("Radarr", http, CancellationToken.None);
        (await _db.Movies.AsNoTracking().SingleAsync()).IsRequest.Should().BeFalse("the unknown aggregate must not cross a recorded policy change");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedProviderEvidenceDoesNotBlockAnAuthoritativeRefresh(bool providerInitiallyOffline)
    {
        var arr = MakeInstance("radarr");
        arr.Search.SearchMissing = true;
        arr.Search.Ombi = new OmbiConfig { SearchOmbiRequests = true, OmbiURI = "http://ombi.test", OmbiAPIKey = "fixture" };
        var service = CreateService(new TorrentarrConfig { ArrInstances = new() { ["Radarr"] = arr } });
        _db.Movies.Add(new MoviesFilesModel { ArrInstance = "Radarr", ArrId = 1, TmdbId = 1, IsRequest = true });
        _db.MaintenanceState.Add(new() { Key = RequestProviderEvidence.Key("Radarr"), Data = "{" });
        await _db.SaveChangesAsync();
        var offline = providerInitiallyOffline;
        using var http = new HttpClient(new OverseerrRequestFetcherTests.StubHandler
        {
            OnSend = _ => offline ? new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway)
                : OverseerrRequestFetcherTests.Json("[]")
        });

        await service.MarkRequestsAsync("Radarr", http, CancellationToken.None);
        (await _db.Movies.AsNoTracking().SingleAsync()).IsRequest.Should().Be(providerInitiallyOffline);
        offline = false;
        await service.MarkRequestsAsync("Radarr", http, CancellationToken.None);
        (await _db.Movies.AsNoTracking().SingleAsync()).IsRequest.Should().BeFalse();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    public async Task RequestProjectionTracksOnlyChangedCatalogRows(string type)
    {
        var arr = MakeInstance(type);
        arr.Search.SearchMissing = true;
        arr.Search.Ombi = new OmbiConfig { SearchOmbiRequests = true, OmbiURI = "http://ombi.test", OmbiAPIKey = "fixture", ApprovedOnly = true };
        var config = new TorrentarrConfig { ArrInstances = new() { ["Test"] = arr } };
        const int count = 3000;
        if (type == "radarr")
            _db.Movies.AddRange(Enumerable.Range(1, count).Select(id => new MoviesFilesModel { ArrInstance = "Test", ArrId = id, TmdbId = id, IsRequest = id == 2 }));
        else
        {
            _db.Series.Add(new SeriesFilesModel { EntryId = 1, ArrId = 1, ArrInstance = "Test", TvdbId = 123 });
            _db.Episodes.AddRange(Enumerable.Range(1, count).Select(id => new EpisodeFilesModel { ArrInstance = "Test", ArrId = id, SeriesId = 1, SeasonNumber = 1, EpisodeNumber = id, IsRequest = id == 2 }));
        }
        await _db.SaveChangesAsync(); _db.ChangeTracker.Clear();
        using var http = new HttpClient(new OverseerrRequestFetcherTests.StubHandler
        {
            OnSend = _ => OverseerrRequestFetcherTests.Json(type == "radarr" ? """[{"theMovieDbId":1,"approved":true}]"""
                : """[{"tvDbId":123,"childRequests":[{"approved":true,"seasonRequests":[{"seasonNumber":1,"episodes":[{"episodeNumber":1,"available":false}]}]}]}]""")
        });
        (await CreateService(config).MarkRequestsAsync("Test", http, CancellationToken.None)).Should().BeTrue();
        if (type == "radarr")
        {
            _db.ChangeTracker.Entries<MoviesFilesModel>().Select(entry => entry.Entity.ArrId).Should().BeEquivalentTo(new[] { 1, 2 });
            (await _db.Movies.AsNoTracking().Where(item => item.IsRequest).Select(item => item.ArrId).ToArrayAsync()).Should().Equal(1);
        }
        else
        {
            _db.ChangeTracker.Entries<EpisodeFilesModel>().Select(entry => entry.Entity.ArrId).Should().BeEquivalentTo(new[] { 1, 2 });
            _db.ChangeTracker.Entries<SeriesFilesModel>().Should().BeEmpty();
            (await _db.Episodes.AsNoTracking().Where(item => item.IsRequest).Select(item => item.ArrId).ToArrayAsync()).Should().Equal(1);
        }
    }

    [Theory]
    [InlineData(true, "1")]
    [InlineData(false, "1,2")]
    public async Task MarkRequestsAsync_FiltersOmbiMoviesAndPreservesFlagsOnFailedPoll(bool approvedOnly, string expectedIds)
    {
        var arr = MakeInstance("radarr");
        arr.Search.SearchMissing = true;
        arr.Search.Ombi = new OmbiConfig
        {
            SearchOmbiRequests = true,
            OmbiURI = "http://ombi.test/proxy/",
            OmbiAPIKey = "key",
            ApprovedOnly = approvedOnly
        };
        var config = new TorrentarrConfig { ArrInstances = new() { ["Radarr"] = arr } };
        var svc = CreateService(config);
        _db.Movies.AddRange(Enumerable.Range(1, 4).Select(id => new MoviesFilesModel
        {
            ArrInstance = "Radarr",
            ArrId = id,
            TmdbId = id,
            IsRequest = true,
            Monitored = true,
            Reason = "Missing"
        }));
        _db.Movies.Add(new MoviesFilesModel { ArrInstance = "Radarr-other", ArrId = 1, TmdbId = 1 });
        await _db.SaveChangesAsync();
        var handler = new OverseerrRequestFetcherTests.StubHandler
        {
            OnSend = req =>
            {
                req.RequestUri!.AbsolutePath.Should().Be("/proxy/api/v1/Request/movie");
                req.Headers.GetValues("ApiKey").Should().Equal("key");
                return OverseerrRequestFetcherTests.Json("""
                    [{"theMovieDbId":1,"approved":true},
                     {"theMovieDbId":2,"approved":false},
                     {"theMovieDbId":3,"approved":true,"denied":true},
                     {"theMovieDbId":4,"approved":true,"available":true}]
                    """);
            }
        };
        using var http = new HttpClient(handler);

        (await svc.MarkRequestsAsync("Radarr", http, CancellationToken.None)).Should().BeTrue();
        (await svc.MarkRequestsAsync("Radarr", http, CancellationToken.None, poll: false)).Should().BeFalse("catalog-only invalidation does not prove a live provider poll");
        var expected = expectedIds.Split(',').Select(int.Parse).ToArray();
        async Task<int[]> MarkedIds() => await _db.Movies.AsNoTracking().Where(m => m.IsRequest)
            .OrderBy(m => m.TmdbId).Select(m => m.TmdbId).ToArrayAsync();
        (await MarkedIds()).Should().Equal(expected);

        var executor = new Mock<ISearchExecutor>();
        executor.Setup(x => x.ExecuteSearchesAsync("Radarr", It.IsAny<IEnumerable<SearchCandidate>>(), CancellationToken.None))
            .Callback<string, IEnumerable<SearchCandidate>, CancellationToken>((_, candidates, _) =>
            {
                candidates.Where(c => c.Priority == 0).Select(c => c.ArrId).Should().BeEquivalentTo(expected);
            })
            .ReturnsAsync(new SearchResult());
        var media = new ArrMediaService(NullLogger<ArrMediaService>.Instance, _db, config, executor.Object, svc);
        await media.SearchMissingMediaAsync(arr.Category);
        executor.Verify(x => x.ExecuteSearchesAsync("Radarr", It.IsAny<IEnumerable<SearchCandidate>>(), CancellationToken.None), Times.Once);

        handler.OnSend = _ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        (await svc.MarkRequestsAsync("Radarr", http, CancellationToken.None)).Should().BeFalse();
        (await MarkedIds()).Should().Equal(expected);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Func<Task> poll = () => svc.MarkRequestsAsync("Radarr", http, canceled.Token);
        await poll.Should().ThrowAsync<OperationCanceledException>();
        (await MarkedIds()).Should().Equal(expected);

        handler.OnSend = _ => OverseerrRequestFetcherTests.Json("[]");
        (await svc.MarkRequestsAsync("Radarr", http, CancellationToken.None)).Should().BeTrue();
        (await MarkedIds()).Should().BeEmpty();
    }

    [Fact]
    public async Task MalformedProviderBatchCannotPromotePartialRequestsOrBlockAFreshSibling()
    {
        ArrInstanceConfig Arr(string scope)
        {
            var arr = MakeInstance("radarr");
            arr.Category = scope;
            arr.Search.SearchMissing = true;
            arr.Search.Ombi = new()
            {
                SearchOmbiRequests = true,
                ApprovedOnly = true,
                OmbiURI = $"http://{scope}.test",
                OmbiAPIKey = "fixture"
            };
            return arr;
        }
        var config = new TorrentarrConfig { ArrInstances = new() { ["Failed"] = Arr("failed"), ["Healthy"] = Arr("healthy") } };
        var sync = CreateService(config);
        foreach (var instance in config.ArrInstances.Keys)
            _db.Movies.AddRange(
                new MoviesFilesModel { ArrInstance = instance, ArrId = 1, TmdbId = 1, Monitored = true, IsRequest = true, Reason = "Missing" },
                new MoviesFilesModel { ArrInstance = instance, ArrId = 2, TmdbId = 2, Monitored = true, Reason = "Missing" });
        await _db.SaveChangesAsync();

        using var http = new HttpClient(new OverseerrRequestFetcherTests.StubHandler
        {
            OnSend = req => OverseerrRequestFetcherTests.Json(req.RequestUri!.Host == "failed.test"
                ? """[{"theMovieDbId":2,"approved":true},null]"""
                : """[{"theMovieDbId":2,"approved":true}]""")
        });
        await sync.MarkRequestsAsync("Failed", http, CancellationToken.None);
        await sync.MarkRequestsAsync("Healthy", http, CancellationToken.None);
        var flagged = await _db.Movies.AsNoTracking().Where(m => m.IsRequest)
            .Select(m => new { m.ArrInstance, m.ArrId }).ToArrayAsync();
        flagged.Should().BeEquivalentTo(new[] { new { ArrInstance = "Failed", ArrId = 1 }, new { ArrInstance = "Healthy", ArrId = 2 } });

        var executor = new Mock<ISearchExecutor>();
        var requests = new Dictionary<string, int[]>();
        executor.Setup(e => e.ExecuteSearchesAsync(It.IsAny<string>(), It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .Callback((string instance, IEnumerable<SearchCandidate> candidates, CancellationToken _) =>
                requests[instance] = candidates.Where(candidate => candidate.Priority == 0).Select(candidate => candidate.ArrId).ToArray())
            .ReturnsAsync(new SearchResult());
        var media = new ArrMediaService(NullLogger<ArrMediaService>.Instance, _db, config, executor.Object, sync);
        await media.SearchMissingMediaAsync("failed");
        await media.SearchMissingMediaAsync("healthy");
        requests["Failed"].Should().Equal(new[] { 1 }, because: "the truncated new response must not promote a partial request");
        requests["Healthy"].Should().Equal(new[] { 2 }, because: "a complete sibling poll independently replaces its confirmed request");
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task MarkRequestsAsync_UsesOmbiChildStatesAndPrioritizesEligibleEpisodes(bool approvedOnly, int preferredCount)
    {
        var arr = MakeInstance("sonarr");
        arr.Search.SearchMissing = true;
        arr.Search.Ombi = new OmbiConfig
        {
            SearchOmbiRequests = true,
            OmbiURI = "http://ombi.test",
            OmbiAPIKey = "key",
            ApprovedOnly = approvedOnly
        };
        var svc = CreateService(new TorrentarrConfig { ArrInstances = new() { ["Sonarr"] = arr } });
        foreach (var id in Enumerable.Range(1, 3))
        {
            _db.Series.Add(new SeriesFilesModel { EntryId = id, ArrId = id, ArrInstance = "Sonarr", TvdbId = id });
            _db.Episodes.Add(new EpisodeFilesModel
            {
                ArrInstance = "Sonarr",
                ArrId = id,
                SeriesId = id,
                ArrSeriesId = id,
                Monitored = true,
                SeasonNumber = 1,
                EpisodeNumber = 1,
                AirDateUtc = DateTime.UtcNow.AddDays(-2)
            });
        }
        foreach (var (id, season, episode) in new[] { (4, 1, 2), (5, 1, 3), (6, 2, 1) })
        {
            _db.Episodes.Add(new EpisodeFilesModel
            {
                ArrInstance = "Sonarr",
                ArrId = id,
                SeriesId = 1,
                ArrSeriesId = 1,
                Monitored = true,
                SeasonNumber = season,
                EpisodeNumber = episode,
                AirDateUtc = DateTime.UtcNow.AddDays(-2)
            });
        }
        await _db.SaveChangesAsync();
        string? endpoint = null;
        string? incomplete = null;
        using var http = new HttpClient(new OverseerrRequestFetcherTests.StubHandler
        {
            OnSend = req =>
            {
                endpoint = req.RequestUri!.AbsolutePath;
                if (incomplete != null)
                    return OverseerrRequestFetcherTests.Json(incomplete);
                return OverseerrRequestFetcherTests.Json("""
                    [{"tvDbId":1,"childRequests":[{"denied":true},{"approved":true,"seasonRequests":[
                       {"seasonNumber":1,"episodes":[{"episodeNumber":1,"requested":true},{"episodeNumber":3,"available":true}]}]}]},
                     {"tvDbId":2,"childRequests":[{"approved":false,"seasonRequests":[
                       {"seasonNumber":1,"episodes":[{"episodeNumber":1,"requested":false}]}]},{"approved":true,"available":true}]},
                     {"tvDbId":3,"childRequests":[{"approved":true,"denied":true}]}]
                    """);
            }
        });

        await svc.MarkRequestsAsync("Sonarr", http, CancellationToken.None);
        var episodes = await _db.Episodes.AsNoTracking().ToListAsync();
        var candidates = SonarrSearchScope.Candidates(SonarrSearchScope.Project(episodes.AsQueryable()).ToList(), arr.Search, DateTime.UtcNow);
        candidates.Should().HaveCount(6);
        candidates.Where(c => c.Priority == 0).Select(c => c.ArrId).Should().BeEquivalentTo(Enumerable.Range(1, preferredCount));
        endpoint.Should().Be("/api/v1/Request/tv");

        foreach (var malformed in new[]
        {
            """[{"tvDbId":1,"childRequests":[{"approved":true}]}]""",
            """[{"tvDbId":0,"childRequests":[]},{"childRequests":[]}]""",
            """[{"tvDbId":0,"childRequests":[]},{"tvDbId":null,"childRequests":[]}]""",
            """[{"tvDbId":0,"childRequests":[]},{"tvDbId":"1","childRequests":[]}]"""
        })
        {
            incomplete = malformed;
            await svc.MarkRequestsAsync("Sonarr", http, CancellationToken.None);
            (await _db.Episodes.AsNoTracking().Where(e => e.IsRequest).Select(e => e.ArrId).ToListAsync())
                .Should().BeEquivalentTo(Enumerable.Range(1, preferredCount));
        }

        incomplete = """[{"tvDbId":0,"childRequests":[]}]""";
        await svc.MarkRequestsAsync("Sonarr", http, CancellationToken.None);
        (await _db.Episodes.AsNoTracking().AnyAsync(e => e.IsRequest)).Should().BeFalse();
    }

    [Fact]
    public async Task SyncQueueAsync_InstanceNotFound_DoesNotThrow()
    {
        var svc = CreateService();

        var act = async () => await svc.SyncQueueAsync("nonexistent");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SyncQueueAsync_UnconfiguredUri_ChangeMeValue_DoesNotThrow()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["test"] = MakeInstance("radarr", "CHANGE_ME")
            }
        };
        var svc = CreateService(config);

        var act = async () => await svc.SyncQueueAsync("test");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SyncQueueAsync_EmptyUri_DoesNotThrow()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["test"] = MakeInstance("sonarr", "")
            }
        };
        var svc = CreateService(config);

        var act = async () => await svc.SyncQueueAsync("test");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void ShouldSkipDestructiveDelete_EmptyApiWithExistingRows_ReturnsTrue()
    {
        var svc = CreateService();
        var method = typeof(ArrSyncService).GetMethod(
            "ShouldSkipDestructiveDelete",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var result = (bool)method.Invoke(svc, new object[] { 0, 5, "Lidarr-test", "tracks" })!;

        result.Should().BeTrue();
    }

    [Fact]
    public void ShouldSkipDestructiveDelete_EmptyApiAndEmptyDb_ReturnsFalse()
    {
        var svc = CreateService();
        var method = typeof(ArrSyncService).GetMethod(
            "ShouldSkipDestructiveDelete",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var result = (bool)method.Invoke(svc, new object[] { 0, 0, "Lidarr-test", "tracks" })!;

        result.Should().BeFalse();
    }

    [Fact]
    public void ShouldSkipDestructiveDelete_NonEmptyApi_ReturnsFalse()
    {
        var svc = CreateService();
        var method = typeof(ArrSyncService).GetMethod(
            "ShouldSkipDestructiveDelete",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var result = (bool)method.Invoke(svc, new object[] { 10, 5, "Radarr-test", "movies" })!;

        result.Should().BeFalse();
    }

    [Fact]
    public void ShouldSkipDestructiveDelete_Episodes_EmptyApiWithExistingRows_ReturnsTrue()
    {
        var svc = CreateService();
        var method = typeof(ArrSyncService).GetMethod(
            "ShouldSkipDestructiveDelete",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var result = (bool)method.Invoke(svc, new object[] { 0, 24, "Sonarr-test", "episodes" })!;

        result.Should().BeTrue();
    }

    [Theory]
    [InlineData("artists")]
    [InlineData("albums")]
    public void ShouldSkipDestructiveDelete_LidarrEntities_EmptyApiWithExistingRows_ReturnsTrue(string entityName)
    {
        var svc = CreateService();
        var method = typeof(ArrSyncService).GetMethod(
            "ShouldSkipDestructiveDelete",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var result = (bool)method.Invoke(svc, new object[] { 0, 12, "Lidarr-test", entityName })!;

        result.Should().BeTrue();
    }

    [Fact]
    public void ShouldSkipDestructiveTrackSync_EmptyApiWithExistingRows_ReturnsTrue()
    {
        var svc = CreateService();
        var method = typeof(ArrSyncService).GetMethod(
            "ShouldSkipDestructiveTrackSync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var result = (bool)method.Invoke(svc, new object[] { 0, 8, 0, "Lidarr-test" })!;

        result.Should().BeTrue();
    }

    [Fact]
    public void ShouldSkipDestructiveTrackSync_NonEmptyApiWithNoMappableTracks_ReturnsTrue()
    {
        var svc = CreateService();
        var method = typeof(ArrSyncService).GetMethod(
            "ShouldSkipDestructiveTrackSync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var result = (bool)method.Invoke(svc, new object[] { 15, 8, 0, "Lidarr-test" })!;

        result.Should().BeTrue("albums API empty + tracks API non-empty must not wipe SQLite tracks");
    }

    [Fact]
    public void ShouldSkipDestructiveTrackSync_MappableTracks_ReturnsFalse()
    {
        var svc = CreateService();
        var method = typeof(ArrSyncService).GetMethod(
            "ShouldSkipDestructiveTrackSync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var result = (bool)method.Invoke(svc, new object[] { 15, 8, 12, "Lidarr-test" })!;

        result.Should().BeFalse();
    }

    [Fact]
    public async Task SyncQueueAsync_UnknownArrType_DoesNotThrow()
    {
        // The switch has no default case for unknown types — falls through silently.
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["test"] = MakeInstance("plex")
            }
        };
        var svc = CreateService(config);

        var act = async () => await svc.SyncQueueAsync("test");

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, null, null)]
    [InlineData(false, false, false)]
    public void CalculateLidarrQualityMet_UsesNativeCutoffNotNumericQualityId(bool complete, bool? cutoffNotMet, bool? expected)
    {
        var files = new[] { new TrackFile
        {
            QualityCutoffNotMet = cutoffNotMet,
            Quality = new() { QualityDefinition = new() { Id = 22 } }
        } };
        ArrSyncService.CalculateLidarrQualityMet(complete, files).Should().Be(expected);
    }

    [Fact]
    public void CalculateLidarrQualityMet_ApiErrorIsUnknown()
        => ArrSyncService.CalculateLidarrQualityMet(true, trackFiles: null).Should().BeNull();
}

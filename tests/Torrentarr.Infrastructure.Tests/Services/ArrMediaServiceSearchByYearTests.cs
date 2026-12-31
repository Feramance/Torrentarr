using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class ArrMediaServiceSearchByYearTests
{
    private static (ArrMediaService Service, TorrentarrDbContext Db) Create(SearchYearCursor cursor)
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new TorrentarrDbContext(options);
        var cfg = new TorrentarrConfig();
        var mockSearchExecutor = new Mock<ISearchExecutor>();
        mockSearchExecutor.Setup(x => x.ExecuteSearchesAsync(It.IsAny<string>(), It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult());
        mockSearchExecutor.Setup(x => x.GetActiveCommandCountAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);
        mockSearchExecutor.Setup(x => x.CanSearch(It.IsAny<int>(), It.IsAny<int>()))
            .Returns(true);
        var mockSync = new Mock<ArrSyncService>(
            NullLogger<ArrSyncService>.Instance, cfg, db);
        var svc = new ArrMediaService(
            NullLogger<ArrMediaService>.Instance, db, cfg, mockSearchExecutor.Object, mockSync.Object, cursor);
        return (svc, db);
    }

    [Fact]
    public async Task ApplySearchByYear_KeepsCurrentYearAndTodaysRelease()
    {
        var cursor = new SearchYearCursor();
        var (svc, db) = Create(cursor);
        db.Movies.AddRange(
            new MoviesFilesModel { Title = "Old", ArrInstance = "Radarr", Year = 2010, ArrId = 1, Monitored = true },
            new MoviesFilesModel { Title = "New", ArrInstance = "Radarr", Year = 2020, ArrId = 2, Monitored = true });
        await db.SaveChangesAsync();

        var arr = new ArrInstanceConfig { Type = "radarr", Search = new SearchConfig { SearchByYear = true } };
        var candidates = new List<SearchCandidate>
        {
            new() { Title = "Old", Year = 2010 },
            new() { Title = "New", Year = 2020 },
            new() { Title = "Today", Year = 1999, IsTodaysRelease = true }
        };

        var filtered = await svc.ApplySearchByYearAsync("Radarr", arr, candidates, CancellationToken.None);
        filtered.Select(c => c.Title).Should().BeEquivalentTo("Old", "Today");
    }

    [Fact]
    public async Task ApplySearchByYear_SkipsLidarr()
    {
        var (svc, _) = Create(new SearchYearCursor());
        var arr = new ArrInstanceConfig { Type = "lidarr", Search = new SearchConfig { SearchByYear = true } };
        var candidates = new List<SearchCandidate>
        {
            new() { Title = "Album A", Year = 2010 },
            new() { Title = "Album B", Year = 2020 }
        };

        var filtered = await svc.ApplySearchByYearAsync("Lidarr", arr, candidates, CancellationToken.None);
        filtered.Should().HaveCount(2);
    }

    [Fact]
    public async Task UpgradeSearch_DefersWhenCompletedMissingYearDisappearsBeforeDispatch()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var config = new TorrentarrConfig();
        var arr = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            Search = new()
            { SearchByYear = true, SearchMissing = true, QualityUnmetSearch = true }
        };
        config.ArrInstances["Radarr"] = arr;
        var cursor = new SearchYearCursor();
        cursor.CurrentYear(db, "Radarr", arr, [2010, 2015]).Should().Be(2010);
        cursor.RecordMissingPhase(db, "Radarr", true);
        db.Movies.Add(new MoviesFilesModel { ArrInstance = "Radarr", ArrId = 1, Year = 2015, Monitored = true, HasFile = true, QualityMet = false });
        await db.SaveChangesAsync();
        var executor = new Mock<ISearchExecutor>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db);
        var service = new ArrMediaService(NullLogger<ArrMediaService>.Instance, db, config, executor.Object, sync, cursor);
        (await service.SearchQualityUpgradesAsync("movies")).BudgetExhausted.Should().BeTrue();
        executor.VerifyNoOtherCalls();
        cursor.Peek(db, "Radarr").Should().Be(2015);
        cursor.MissingPhaseCompleted(db, "Radarr").Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectYears_UsesTheCandidateMonitoringOption(bool unmonitored)
    {
        var search = new SearchConfig { Unmonitored = unmonitored };
        var (svc, db) = Create(new SearchYearCursor());
        db.Movies.AddRange(
            new MoviesFilesModel { Title = "Unmon", ArrInstance = "Radarr", Year = 1999, ArrId = 1, Monitored = false },
            new MoviesFilesModel { Title = "Mon", ArrInstance = "Radarr", Year = 2020, ArrId = 2, Monitored = true });
        db.Books.AddRange(
            new BookFilesModel
            {
                Title = "OldUnmon",
                ArrInstance = "Readarr",
                ArrId = 1,
                Monitored = false,
                ReleaseDate = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            },
            new BookFilesModel
            {
                Title = "NewMon",
                ArrInstance = "Readarr",
                ArrId = 2,
                Monitored = true,
                ReleaseDate = new DateTime(2018, 6, 1, 0, 0, 0, DateTimeKind.Utc)
            });
        await db.SaveChangesAsync();

        var movieYears = await svc.CollectYearsAsync(
            "Radarr", new ArrInstanceConfig { Type = "radarr", Search = search }, CancellationToken.None);
        movieYears.Should().Equal(unmonitored ? [1999, 2020] : [2020]);

        var bookYears = await svc.CollectYearsAsync(
            "Readarr", new ArrInstanceConfig { Type = "readarr", Search = search }, CancellationToken.None);
        bookYears.Should().Equal(unmonitored ? [2001, 2018] : [2018]);

        var futureYear = DateTime.UtcNow.Year + 1;
        db.Episodes.AddRange(
            new EpisodeFilesModel
            {
                Title = "Unmon",
                ArrInstance = "Sonarr",
                ArrId = 1,
                SeriesId = 1,
                SeasonNumber = 1,
                EpisodeNumber = 1,
                Monitored = false,
                AirDateUtc = new DateTime(1999, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            },
            new EpisodeFilesModel
            {
                Title = "Mon",
                ArrInstance = "Sonarr",
                ArrId = 2,
                SeriesId = 1,
                SeasonNumber = 1,
                EpisodeNumber = 2,
                Monitored = true,
                AirDateUtc = new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc)
            },
            new EpisodeFilesModel
            {
                Title = "Future",
                ArrInstance = "Sonarr",
                ArrId = 3,
                SeriesId = 1,
                SeasonNumber = 2,
                EpisodeNumber = 1,
                Monitored = true,
                AirDateUtc = new DateTime(futureYear, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            },
            new EpisodeFilesModel
            {
                Title = "NullMon",
                ArrInstance = "Sonarr",
                ArrId = 4,
                SeriesId = 1,
                SeasonNumber = 1,
                EpisodeNumber = 3,
                Monitored = null,
                AirDateUtc = new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });
        await db.SaveChangesAsync();

        var episodeYears = await svc.CollectYearsAsync(
            "Sonarr",
            new ArrInstanceConfig { Type = "sonarr", Search = new SearchConfig { SearchInReverse = true, Unmonitored = unmonitored } },
            CancellationToken.None);
        episodeYears.Should().Equal(unmonitored ? [2020, 2010, 1999] : [2020]);

        search.SearchByYear = true;
        var selected = await svc.ApplySearchByYearAsync("Radarr", new() { Type = "radarr", Search = search },
            [new() { Year = 1999 }, new() { Year = 2020 }], CancellationToken.None);
        selected.Should().ContainSingle().Which.Year.Should().Be(unmonitored ? 1999 : 2020);
    }
}

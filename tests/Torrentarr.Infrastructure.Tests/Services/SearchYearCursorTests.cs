using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class SearchYearCursorTests
{
    [Fact]
    public void ShouldFilter_FalseForLidarr()
    {
        var cfg = new ArrInstanceConfig { Type = "lidarr", Search = new SearchConfig { SearchByYear = true } };
        SearchYearCursor.ShouldFilter(cfg).Should().BeFalse();
    }

    [Fact]
    public void ShouldFilter_TrueForRadarrWhenEnabled()
    {
        var cfg = new ArrInstanceConfig { Type = "radarr", Search = new SearchConfig { SearchByYear = true } };
        SearchYearCursor.ShouldFilter(cfg).Should().BeTrue();
    }

    [Fact]
    public void CurrentYear_WalksYearsInOrder_ThenAdvanceWraps()
    {
        using var db = CreateDb();
        var cursor = new SearchYearCursor();
        var cfg = new ArrInstanceConfig { Type = "radarr", Search = new SearchConfig { SearchByYear = true } };
        var years = new[] { 2020, 2010, 2015 };

        cursor.CurrentYear(db, "Radarr", cfg, years).Should().Be(2010);
        cursor.CompletePass(db, "Radarr", true).Should().BeTrue();
        cursor.CurrentYear(db, "Radarr", cfg, years).Should().Be(2015);
        cursor.CompletePass(db, "Radarr", true).Should().BeTrue();
        cursor.CurrentYear(db, "Radarr", cfg, years).Should().Be(2020);
        cursor.CompletePass(db, "Radarr", true).Should().BeFalse("wrapping the last year completes the loop");
        cursor.CurrentYear(db, "Radarr", cfg, years).Should().Be(2010);
    }

    [Theory]
    [InlineData("reverse", 2020)]
    [InlineData("endpoint", 2010)]
    [InlineData("toggle", 2010)]
    [InlineData("credentials", 2015)]
    [InlineData("unrelated-delay", 2015)]
    public void CursorRestartsOnlyWhenSearchScopeChanges(string change, int expected)
    {
        using var db = CreateDb();
        var cursor = new SearchYearCursor();
        var cfg = new ArrInstanceConfig { Type = "radarr", URI = "http://first.test", Search = new SearchConfig { SearchByYear = true } };
        int[] years = [2010, 2015, 2020];
        cursor.CurrentYear(db, "Arr", cfg, years).Should().Be(2010);
        cursor.CompletePass(db, "Arr", true).Should().BeTrue();
        switch (change)
        {
            case "reverse": cfg.Search.SearchInReverse = true; break;
            case "endpoint": cfg.URI = "http://second.test"; break;
            case "toggle":
                cfg.Search.SearchByYear = false;
                cursor.ObserveScope(db, "Arr", cfg);
                cfg.Search.SearchByYear = true;
                break;
            case "credentials": cfg.APIKey = "rotated"; break;
            case "unrelated-delay": cfg.Search.SearchRequestsEvery = 86400; break;
        }
        cursor.CurrentYear(db, "Arr", cfg, years).Should().Be(expected);
    }

    [Fact]
    public void OrderYears_SearchInReverse_IsDescending()
    {
        SearchYearCursor.OrderYears([2010, 2020], searchInReverse: true)
            .Should().Equal(2020, 2010);
    }

    [Fact]
    public void EligibilityChangeInvalidatesMissingPhaseWithoutResettingYearOrCadence()
    {
        using var db = CreateDb();
        var cursor = new SearchYearCursor();
        var cfg = new ArrInstanceConfig { Type = "radarr", Search = new() { SearchByYear = true, ExcludeTags = ["fixture"] } };
        int[] years = [2010, 2015];
        cursor.CurrentYear(db, "Arr", cfg, years).Should().Be(2010);
        cursor.CompletePass(db, "Arr", true).Should().BeTrue();
        var started = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        cursor.MarkStarted(db, "Arr", started);
        cursor.RecordMissingPhase(db, "Arr", true);
        cfg.Search.ExcludeTags.Clear();
        var restarted = new SearchYearCursor();
        restarted.ObserveScope(db, "Arr", cfg).Should().BeFalse();
        restarted.MissingPhaseCompleted(db, "Arr").Should().BeFalse();
        restarted.CurrentYear(db, "Arr", cfg, years).Should().Be(2015);
        restarted.LastStarted(db, "Arr").Should().Be(started);
    }
    [Fact]
    public void CursorAndCompletionPersistAcrossContextsAndWorkerRestart()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cursor = new SearchYearCursor();
        var cfg = new ArrInstanceConfig { Type = "radarr", Search = new SearchConfig { SearchByYear = true } };
        int[] years = [2010, 2015, 2020];
        using (var first = new TorrentarrDbContext(options))
        {
            first.Database.EnsureCreated();
            cursor.CurrentYear(first, "Arr", cfg, years).Should().Be(2010);
            cursor.CompletePass(first, "Arr", true).Should().BeTrue();
        }
        using var second = new TorrentarrDbContext(options);
        cursor.CurrentYear(second, "Arr", cfg, years).Should().Be(2015);
        cursor = new SearchYearCursor();
        cursor.CurrentYear(second, "Arr", cfg, years).Should().Be(2015, "a worker restart must not restart a partly completed pass");
        cursor.ObserveScope(second, "Arr", cfg).Should().BeFalse();
        cursor.CompletePass(second, "Arr", true).Should().BeTrue();
        cursor.CompletePass(second, "Arr", true).Should().BeFalse();
        cursor.ObserveScope(second, "Arr", cfg).Should().BeTrue();
        cfg.Search.Unmonitored = true;
        cursor.ObserveScope(second, "Arr", cfg).Should().BeTrue();
        cursor.CurrentYear(second, "Arr", cfg, years).Should().Be(2010);
        var restarted = new SearchYearCursor();
        restarted.CurrentYear(second, "Arr", cfg, years).Should().Be(2010);
        restarted.ObserveScope(second, "Arr", cfg).Should().BeTrue("the completed pass awaits its configured repeat reset");
    }

    private static TorrentarrDbContext CreateDb()
    {
        var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        return db;
    }
}

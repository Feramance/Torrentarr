using FluentAssertions;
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
        var cursor = new SearchYearCursor();
        var cfg = new ArrInstanceConfig { Type = "radarr", Search = new SearchConfig { SearchByYear = true } };
        var years = new[] { 2020, 2010, 2015 };

        cursor.CurrentYear("Radarr", cfg, years).Should().Be(2010);
        cursor.Advance("Radarr").Should().BeTrue();
        cursor.CurrentYear("Radarr", cfg, years).Should().Be(2015);
        cursor.Advance("Radarr").Should().BeTrue();
        cursor.CurrentYear("Radarr", cfg, years).Should().Be(2020);
        cursor.Advance("Radarr").Should().BeFalse("wrapping the last year completes the loop");
        cursor.CurrentYear("Radarr", cfg, years).Should().Be(2010);
    }

    [Theory]
    [InlineData("reverse", 2020)]
    [InlineData("endpoint", 2010)]
    [InlineData("toggle", 2010)]
    [InlineData("credentials", 2015)]
    [InlineData("unrelated-delay", 2015)]
    public void CursorRestartsOnlyWhenSearchScopeChanges(string change, int expected)
    {
        var cursor = new SearchYearCursor();
        var cfg = new ArrInstanceConfig { Type = "radarr", URI = "http://first.test", Search = new SearchConfig { SearchByYear = true } };
        int[] years = [2010, 2015, 2020];
        cursor.CurrentYear("Arr", cfg, years).Should().Be(2010);
        cursor.Advance("Arr").Should().BeTrue();
        switch (change)
        {
            case "reverse": cfg.Search.SearchInReverse = true; break;
            case "endpoint": cfg.URI = "http://second.test"; break;
            case "toggle":
                cfg.Search.SearchByYear = false;
                cursor.ObserveScope("Arr", cfg);
                cfg.Search.SearchByYear = true;
                break;
            case "credentials": cfg.APIKey = "rotated"; break;
            case "unrelated-delay": cfg.Search.SearchRequestsEvery = 86400; break;
        }
        cursor.CurrentYear("Arr", cfg, years).Should().Be(expected);
    }

    [Fact]
    public void OrderYears_SearchInReverse_IsDescending()
    {
        SearchYearCursor.OrderYears([2010, 2020], searchInReverse: true)
            .Should().Equal(2020, 2010);
    }
}

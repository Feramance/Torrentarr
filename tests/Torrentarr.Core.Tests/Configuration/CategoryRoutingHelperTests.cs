using FluentAssertions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class CategoryRoutingHelperTests
{
    [Theory]
    [InlineData(false, "Movies/Child", false)]
    [InlineData(true, "Movies/Child", true)]
    [InlineData(false, "Movies/Separate", false)]
    [InlineData(true, "Movies/Separate", false)]
    public async Task GatherOnlyProcessesTheConfiguredRouteEvenWhenNativeFilterIncludesChildren(bool prefix, string child, bool includesChild)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { MatchSubcategories = prefix };
        config.ArrInstances["Radarr"] = new() { Category = "Movies" };
        config.ArrInstances["Second"] = new() { Category = "Movies/Separate" };
        List<TorrentInfo> rows = [new() { Category = "Movies" }, new() { Category = child }];
        var all = new Dictionary<string, Func<CancellationToken, Task<List<TorrentInfo>>>> { ["qBit"] = _ => Task.FromResult(rows) };
        var filtered = new Dictionary<string, Func<string, CancellationToken, Task<List<TorrentInfo>>>> { ["qBit"] = (_, _) => Task.FromResult(rows) };
        var gathered = await CategoryRoutingHelper.GatherTorrentsForRouteAsync(config, "Movies", all, filtered);
        gathered.Select(t => t.Category).Should().Equal(includesChild ? ["Movies", child] : ["Movies"]);
    }

    [Fact]
    public async Task NonPrefixGatherRejectsTheWholeUnrelatedCategoryResponse()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new();
        config.ArrInstances["Radarr"] = new() { Category = "Movies" };
        List<TorrentInfo> rows = [new() { Category = "Movies" }, new() { Category = "Other" }];
        var all = new Dictionary<string, Func<CancellationToken, Task<List<TorrentInfo>>>> { ["qBit"] = _ => Task.FromResult(rows) };
        var filtered = new Dictionary<string, Func<string, CancellationToken, Task<List<TorrentInfo>>>> { ["qBit"] = (_, _) => Task.FromResult(rows) };
        await FluentActions.Awaiting(() => CategoryRoutingHelper.GatherTorrentsForRouteAsync(config, "Movies", all, filtered))
            .Should().ThrowAsync<IOException>();
    }

    [Theory]
    [InlineData("Movies /Child", null)]
    [InlineData("Movies ", null)]
    [InlineData("Movies/ Child", "Movies")]
    [InlineData("Movies/Child", "Movies/Child")]
    [InlineData("Movies/ Child/Sub", "Movies")]
    public void ObservedNativeCategoryWhitespaceCannotAliasAConfiguredRoute(string nativeCategory, string? expected)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { MatchSubcategories = true };
        config.ArrInstances["Radarr"] = new() { Category = "Movies" };
        config.ArrInstances["Second"] = new() { Category = "Movies/Child" };
        CategoryRoutingHelper.ResolveProcessingCategory(config, nativeCategory, "qBit").Should().Be(expected);
    }

    [Fact]
    public void NativeCategoryCaseIsNotAnAliasForAnUnmanagedCategory()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { MatchSubcategories = true };
        config.ArrInstances["Radarr"] = new() { Category = "Movies" };
        CategoryRoutingHelper.ResolveProcessingCategory(config, "movies", "qBit").Should().BeNull();
        CategoryRoutingHelper.ResolveProcessingCategory(config, "movies/sub", "qBit").Should().BeNull();
        CategoryRoutingHelper.ResolveProcessingCategory(config, "Movies/sub", "qBit").Should().Be("Movies");
        config.TorrentClients["qBit"].ManagedCategories = ["movies"];
        CategoryRoutingHelper.GetQBitOnlyManagedCategories(config).Should().Equal("movies");
        CategoryRoutingHelper.ResolveProcessingCategory(config, "movies", "qBit").Should().Be("movies");
        CategoryRoutingHelper.ResolveProcessingCategory(config, "Movies", "qBit").Should().Be("Movies");
    }

    [Fact]
    public void NativeSpecialCategoryIsExactRawNotCanonicalOrInheritedByDescendants()
    {
        var config = new TorrentarrConfig();
        config.Settings.FailedCategory = "FAILED /Child";
        config.Settings.RecheckCategory = "RECHECK";
        config.TorrentClients["one"] = new() { MatchSubcategories = true };
        config.TorrentClients["two"] = new() { MatchSubcategories = true, ManagedCategories = ["FAILED/Child"] };

        CategoryRoutingHelper.ResolveProcessingCategory(config, "FAILED /Child", "one").Should().Be("FAILED /Child");
        CategoryRoutingHelper.ResolveProcessingCategory(config, "FAILED/Child", "one").Should().BeNull();
        CategoryRoutingHelper.ResolveProcessingCategory(config, "FAILED/Child", "two").Should().Be("FAILED/Child");
        CategoryRoutingHelper.ResolveProcessingCategory(config, "FAILED /Child/Sub", "one").Should().BeNull();
        CategoryRoutingHelper.ResolveProcessingCategory(config, "RECHECK/Sub", "one").Should().BeNull();

        config.ArrInstances["Radarr"] = new() { Category = "FAILED/Child" };
        var special = new TorrentInfo { Category = "FAILED /Child", ClientInstanceId = "one" };
        CategoryRoutingHelper.MatchesArrProcessingRoute(config, config.ArrInstances["Radarr"], special).Should().BeFalse();
        CategoryRoutingHelper.FindArrForProcessingCategory(config, "FAILED /Child").Should().BeNull();
        CategoryRoutingHelper.FindArrForProcessingCategory(config, "FAILED/Child").Should().Be("Radarr");
        CategoryRoutingHelper.ResolveProcessingCategory(config, "FAILED/Child", "one").Should().Be("FAILED/Child");
    }

    [Fact]
    public void GetQBitOnlyManagedCategories_ExcludesArrCategories()
    {
        var cfg = new TorrentarrConfig();
        cfg.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            ManagedCategories = ["seed", "manual", "radarr"]
        };
        cfg.ArrInstances["Radarr"] = new ArrInstanceConfig { Category = "radarr" };

        var only = CategoryRoutingHelper.GetQBitOnlyManagedCategories(cfg);
        only.Should().BeEquivalentTo(["seed", "manual"]);
    }

    [Fact]
    public void ResolveOwningCategory_ExactMatch_Wins()
    {
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Sonarr"] = new ArrInstanceConfig { Category = "sonarr" };

        CategoryRoutingHelper.ResolveProcessingCategory(cfg, "sonarr")
            .Should().Be("sonarr");
    }

    [Fact]
    public void ResolveOwningCategory_PrefixMatch_WhenMatchSubcategoriesEnabled()
    {
        var cfg = new TorrentarrConfig();
        cfg.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            MatchSubcategories = true,
            ManagedCategories = ["seed"]
        };

        CategoryRoutingHelper.ResolveProcessingCategory(cfg, "seed/tleech", "qBit")
            .Should().Be("seed");
    }

    [Fact]
    public void ResolveOwningCategory_PrefixMatch_Disabled_ReturnsNull()
    {
        var cfg = new TorrentarrConfig();
        cfg.TorrentClients["qBit"] = new TorrentClientInstanceConfig
        {
            MatchSubcategories = false,
            ManagedCategories = ["seed"]
        };

        CategoryRoutingHelper.ResolveProcessingCategory(cfg, "seed/tleech", "qBit")
            .Should().BeNull();
    }

    [Fact]
    public void ArrMatchSubcategoriesEffective_UsesPerArrOverride()
    {
        var cfg = new TorrentarrConfig();
        cfg.TorrentClients["qBit"] = new TorrentClientInstanceConfig { MatchSubcategories = false };
        cfg.ArrInstances["Sonarr"] = new ArrInstanceConfig
        {
            Category = "sonarr",
            MatchSubcategories = true
        };

        CategoryRoutingHelper.ArrMatchSubcategoriesEffective(cfg, "Sonarr", "qBit")
            .Should().BeTrue();
    }
}

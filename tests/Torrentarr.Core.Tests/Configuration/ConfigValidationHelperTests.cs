using FluentAssertions;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class ConfigValidationHelperTests
{
    [Theory]
    [InlineData("FAILED", "FAILED", "normal", "seed", true)]
    [InlineData("FAILED/Child", "RECHECK", " FAILED / Child ", "seed", true)]
    [InlineData("FAILED", "RECHECK", "normal", " RECHECK ", true)]
    [InlineData("FAILED /Child", "RECHECK", "FAILED/Child", "seed", false)]
    [InlineData("FAILED", "RECHECK", "failed", "recheck", false)]
    [InlineData("", "   ", "normal", "seed", false)]
    public void SpecialCategoryRoles_RequireDistinctNativeNames(string failed, string recheck, string arrCategory, string managed, bool collision)
    {
        var config = new TorrentarrConfig();
        config.Settings.FailedCategory = failed;
        config.Settings.RecheckCategory = recheck;
        config.ArrInstances["radarr"] = new() { Type = "radarr", Category = arrCategory };
        config.TorrentClients["one"] = new() { ManagedCategories = [managed] };
        config.TorrentClients["two"] = new() { ManagedCategories = ["independent"] };

        ConfigValidationHelper.ValidateAll(config).Ok.Should().Be(!collision);
        foreach (var target in new[] { failed, recheck }.Where(t => !string.IsNullOrWhiteSpace(t)))
        {
            var conflict = ConfigValidationHelper.IsConflictingSpecialCategory(config, target);
            if (conflict)
            {
                CategoryOwnershipHelper.ResolveOwningCategory(config, target, "one").Should().BeNull();
                CategoryOwnershipHelper.ResolveOwningCategory(config, target, "two").Should().BeNull();
                CategoryOwnershipHelper.FindArrSectionForCategory(config, target).Should().BeNull();
                CategoryOwnershipHelper.BuildManagedObjectKeys(config).Should().NotContain(target);
                CategoryOwnershipHelper.GetQBitOnlyManagedCategories(config).Should().NotContain(target);
            }
            else
                CategoryOwnershipHelper.ResolveOwningCategory(config, target, "one").Should().Be(target);
        }
        CategoryOwnershipHelper.ResolveOwningCategory(config, "independent", "two").Should().Be("independent");
    }

    [Fact]
    public void ValidateArrCategoryPaths_RejectsOverlappingCategories()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["Radarr"] = new() { Category = "radarr", Type = "radarr" },
                ["Radarr-4K"] = new() { Category = "radarr/4k", Type = "radarr" }
            }
        };

        var (ok, error) = ConfigValidationHelper.ValidateArrCategoryPaths(config);
        ok.Should().BeFalse();
        error.Should().Contain("Overlapping");
    }

    [Fact]
    public void ValidateAll_AcceptsDistinctCategories()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["Radarr"] = new() { Category = "radarr", Type = "radarr" },
                ["Sonarr"] = new() { Category = "sonarr", Type = "sonarr" }
            },
            TorrentClients = new Dictionary<string, TorrentClientInstanceConfig>
            {
                ["qBit"] = new() { ManagedCategories = new List<string> { "seed" } }
            }
        };

        ConfigValidationHelper.ValidateAll(config).Ok.Should().BeTrue();
    }

    [Fact]
    public void ValidateManagedCategoryPaths_RejectsOverlap()
    {
        var config = new TorrentarrConfig
        {
            TorrentClients = new Dictionary<string, TorrentClientInstanceConfig>
            {
                ["qBit"] = new() { ManagedCategories = new List<string> { "seed", "seed/tleech" } }
            }
        };

        var (ok, error) = ConfigValidationHelper.ValidateManagedCategoryPaths(config);
        ok.Should().BeFalse();
        error.Should().Contain("Overlapping qBit ManagedCategories");
    }

    [Fact]
    public void ValidateArrManagedCategoryOverlap_RejectsQBitVsArr()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["Radarr"] = new() { Category = "radarr", Type = "radarr" }
            },
            TorrentClients = new Dictionary<string, TorrentClientInstanceConfig>
            {
                ["qBit"] = new() { ManagedCategories = new List<string> { "radarr/imports" } }
            }
        };

        var (ok, error) = ConfigValidationHelper.ValidateArrManagedCategoryOverlap(config);
        ok.Should().BeFalse();
        error.Should().Contain("overlaps Arr category");
    }

    [Fact]
    public void ValidateArrManagedCategoryOverlap_RejectsArrVsQBit()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["Radarr"] = new() { Category = "radarr/4k", Type = "radarr" }
            },
            TorrentClients = new Dictionary<string, TorrentClientInstanceConfig>
            {
                ["qBit"] = new() { ManagedCategories = new List<string> { "radarr" } }
            }
        };

        var (ok, error) = ConfigValidationHelper.ValidateArrManagedCategoryOverlap(config);
        ok.Should().BeFalse();
        error.Should().Contain("overlaps qBit ManagedCategory");
    }

    [Fact]
    public void ValidateAll_RejectsOnFirstFailure()
    {
        var config = new TorrentarrConfig
        {
            ArrInstances = new Dictionary<string, ArrInstanceConfig>
            {
                ["Radarr"] = new() { Category = "radarr", Type = "radarr" },
                ["Radarr-4K"] = new() { Category = "radarr/4k", Type = "radarr" }
            },
            TorrentClients = new Dictionary<string, TorrentClientInstanceConfig>
            {
                ["qBit"] = new() { ManagedCategories = new List<string> { "seed", "seed/tleech" } }
            }
        };

        var (ok, error) = ConfigValidationHelper.ValidateAll(config);
        ok.Should().BeFalse();
        error.Should().Contain("Overlapping Arr categories");
    }
}

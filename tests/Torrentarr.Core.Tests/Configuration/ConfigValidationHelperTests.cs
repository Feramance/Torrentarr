using FluentAssertions;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class ConfigValidationHelperTests
{
    [Theory]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("[::]", false)]
    [InlineData("192.0.2.10", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("::ffff:192.0.2.10", false)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.1.0.2", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    public void WebUIListenerValidation_MatchesLoopbackExposurePolicy(string host, bool loopback)
    {
        var config = new TorrentarrConfig { WebUI = new() { Host = host, AuthDisabled = true, AllowInsecureExposure = false } };
        ConfigValidationHelper.IsNonLoopbackBindHost(host).Should().Be(!loopback);
        var error = ConfigValidationHelper.WebUIListenerError(config.WebUI);
        ConfigValidationHelper.ValidateAll(config).Error.Should().Be(error);
        if (loopback) error.Should().BeNull();
        else error.Should().Contain("WebUI.AllowInsecureExposure is false");
        config.WebUI.AllowInsecureExposure = true;
        ConfigValidationHelper.WebUIListenerError(config.WebUI).Should().BeNull();
        config.WebUI.AllowInsecureExposure = null;
        ConfigValidationHelper.WebUIListenerError(config.WebUI).Should().BeNull();
        config.WebUI.AuthDisabled = false;
        config.WebUI.AllowInsecureExposure = false;
        ConfigValidationHelper.WebUIListenerError(config.WebUI).Should().BeNull();
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("example.invalid")]
    public void WebUIListenerValidation_RequiresIpLiteral(string host)
    {
        var web = new WebUIConfig { Host = host, AuthDisabled = true, AllowInsecureExposure = true };
        ConfigValidationHelper.WebUIListenerError(web).Should().Contain("IP bind address");
    }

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
                CategoryRoutingHelper.ResolveProcessingCategory(config, target, "one").Should().BeNull();
                CategoryRoutingHelper.ResolveProcessingCategory(config, target, "two").Should().BeNull();
                CategoryRoutingHelper.FindArrForProcessingCategory(config, target).Should().BeNull();
                CategoryRoutingHelper.BuildManagedObjectKeys(config).Should().NotContain(target);
                CategoryRoutingHelper.GetQBitOnlyManagedCategories(config).Should().NotContain(target);
            }
            else
                CategoryRoutingHelper.ResolveProcessingCategory(config, target, "one").Should().Be(target);
        }
        CategoryRoutingHelper.ResolveProcessingCategory(config, "independent", "two").Should().Be("independent");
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

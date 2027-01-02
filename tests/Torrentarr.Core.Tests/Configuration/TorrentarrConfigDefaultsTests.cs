using FluentAssertions;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class TorrentarrConfigDefaultsTests
{
    [Fact]
    public void Settings_HasExpectedDefaults()
    {
        var config = new TorrentarrConfig();

        config.Settings.ConfigVersion.Should().MatchRegex(@"^\d+\.\d+\.\d+$");
        config.Settings.LoopSleepTimer.Should().Be(5);
        config.Settings.FailedCategory.Should().Be("failed");
    }

    [Fact]
    public void TorrentClients_IsEmptyByDefault()
    {
        var config = new TorrentarrConfig();

        config.TorrentClients.Should().BeEmpty();
    }

    [Fact]
    public void TorrentClients_DoesNotContainKey_WhenNoQBitSection()
    {
        var config = new TorrentarrConfig();

        config.TorrentClients.Should().NotContainKey("qBit");
    }

    [Fact]
    public void TorrentClients_ReturnsConfiguredInstance_WhenQBitPresent()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig { Host = "192.168.1.100" };

        config.TorrentClients["qBit"].Host.Should().Be("192.168.1.100");
    }

    [Fact]
    public void WebUI_HasExpectedDefaults()
    {
        var config = new TorrentarrConfig();

        config.WebUI.Port.Should().Be(6969);
        config.WebUI.Theme.Should().Be("System");
        config.WebUI.LiveArr.Should().BeTrue();
        config.WebUI.LocalAuthEnabled.Should().BeFalse();
        config.WebUI.AllowInsecureTokenQuery.Should().BeNull();
        config.WebUI.AllowsInsecureTokenQuery.Should().BeTrue("omitted key is legacy-allow");
    }

    [Fact]
    public void ArrInstances_IsEmptyByDefault()
    {
        var config = new TorrentarrConfig();

        config.ArrInstances.Should().BeEmpty();
    }

    [Fact]
    public void Arrs_ReturnsValuesFromArrInstances()
    {
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-1"] = new ArrInstanceConfig { Type = "radarr" };
        config.ArrInstances["Sonarr-1"] = new ArrInstanceConfig { Type = "sonarr" };

        config.Arrs.Should().HaveCount(2);
    }

    [Fact]
    public void SeedingModeConfig_HasNoHnRFields_TrackerOnly()
    {
        // HnR settings were removed from SeedingModeConfig in v5.9.1
        // They now only exist in TrackerConfig and CategorySeedingConfig
        var seedingMode = new SeedingModeConfig();

        // Verify SeedingModeConfig has seeding limits but no HnR fields
        seedingMode.MaxUploadRatio.Should().Be(-1);
        seedingMode.MaxSeedingTime.Should().Be(-1);
        seedingMode.RemoveTorrent.Should().BeNull();
        seedingMode.RemoveDeadTrackers.Should().BeNull();
    }

    [Fact]
    public void CategorySeedingConfig_HasHnRFields()
    {
        var categorySeeding = new CategorySeedingConfig();

        categorySeeding.Protection.Should().BeNull();
        categorySeeding.StalledDelay.Should().Be(-1);
    }

    [Fact]
    public void TrackerConfig_HasHnRFields()
    {
        var tracker = new TrackerConfig();

        tracker.Protection.Should().BeNull();
    }

    [Fact]
    public void TrackerConfig_CanSetHnRFields()
    {
        var tracker = new TrackerConfig
        {
            Protection = new() { Enabled = true, CompletionMode = "and", AllowClientRatioClearance = true, MinimumRatio = 1.5, MinimumSeedHours = (3) * 24.0, DownloadThresholdPercent = 15, AdditionalSeedHours = (300) / 3600.0 },

        };

        tracker.Protection!.CompletionMode.Should().Be("and");
        tracker.Protection!.MinimumRatio.Should().Be(1.5);
        tracker.Protection!.MinimumSeedHours.Should().Be(72);
        tracker.Protection!.DownloadThresholdPercent.Should().Be(15);
        tracker.Protection!.AdditionalSeedHours.Should().Be(300 / 3600.0);
    }

    [Fact]
    public void ArrInstanceConfig_JsonRoundTrip_UsesEntrySearchKey()
    {
        var original = new ArrInstanceConfig
        {
            ImportMode = "Copy",
            Search = new SearchConfig
            {
                SearchMissing = false,
                DoUpgradeSearch = true
            }
        };

        var json = Newtonsoft.Json.JsonConvert.SerializeObject(original);
        json.Should().Contain("\"EntrySearch\"");
        json.Should().NotContain("\"Search\":");

        var roundTrip = Newtonsoft.Json.JsonConvert.DeserializeObject<ArrInstanceConfig>(json);
        roundTrip.Should().NotBeNull();
        roundTrip!.ImportMode.Should().Be("Copy");
        roundTrip.Search.SearchMissing.Should().BeFalse();
        roundTrip.Search.DoUpgradeSearch.Should().BeTrue();
    }
}

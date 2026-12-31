using FluentAssertions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public sealed class TrackerScopeTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;
    private string ConfigPath => Path.Combine(_directory, "config.toml");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void AlternateTrackerHostsRoundTripAndMatchOnlyConfiguredScope()
    {
        var loader = new ConfigurationLoader(ConfigPath);
        var config = new TorrentarrConfig();
        config.TorrentClients["seedbox"] = new();
        config.Trackers = [new() { ClientIds = ["seedbox"], Uri = "tracker.example", Aliases = ["alternate.example"] }];
        loader.SaveConfig(config);
        var rule = loader.Load().Trackers.Single();
        rule.Aliases.Should().Equal("alternate.example");
        TrackerRules.Matches(rule, "alternate.example").Should().BeTrue();
        TrackerRules.Matches(rule, "sub.tracker.example").Should().BeTrue();
        TrackerRules.Matches(rule, "sub.alternate.example").Should().BeFalse();
        TrackerRules.Matches(rule, "notalternate.example").Should().BeFalse();
        config.Trackers[0].Aliases = ["tracker.example"];
        TrackerRules.Validate(config).Should().Contain("Aliases");
    }

    [Fact]
    public void AlternateHostsArePersistedAsCanonicalAsciiWithoutChangingPrimaryUri()
    {
        var loader = new ConfigurationLoader(ConfigPath);
        var config = new TorrentarrConfig();
        config.TorrentClients["seedbox"] = new();
        config.Trackers = [new() { ClientIds = ["seedbox"], Uri = "https://tracker.example/announce", Aliases = ["faß.example", "[2001:0db8::1]"] }];
        loader.SaveConfig(config);
        var loaded = loader.Load().Trackers.Single();
        loaded.Uri.Should().Be(config.Trackers[0].Uri);
        loaded.Aliases.Should().Equal("xn--fa-hia.example", "[2001:db8::1]");
        File.ReadAllText(ConfigPath).Should().NotContain("faß.example");
        File.WriteAllText(ConfigPath, File.ReadAllText(ConfigPath).Replace("xn--fa-hia.example", "faß.example"));
        loader.Load().Trackers.Single().Aliases.Should().Contain("xn--fa-hia.example");
        File.ReadAllText(ConfigPath).Should().NotContain("faß.example");
    }

    [Theory]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [InlineData("faß.example", "xn--fa-hia.example")]
    [InlineData("ＦＯＯ.example", "foo.example")]
    [InlineData("例え。テスト", "xn--r8jz45g.xn--zckzah")]
    [InlineData("[2001:0db8::1]", "2001:db8::1")]
    [InlineData("[::ffff:192.0.2.1]", "::ffff:192.0.2.1")]
    [InlineData("127.1", "127.0.0.1")]
    [InlineData("ΟΣ.example", "xn--0xai.example")]
    [InlineData("Ος.example", "xn--0xag.example")]
    [InlineData("foo｡example", "foo.example")]
    [InlineData("[fe80::1%25ETH0]", "fe80::1%25eth0")]
    public void AlternateHostNormalizationMatchesRecoveryScript(string raw, string canonical)
    {
        TrackerRules.Host(raw).Should().Be(canonical);
        TrackerRules.Matches(new() { Uri = "tracker.example", Aliases = [raw] }, canonical).Should().BeTrue();
        TrackerRules.Matches(new() { Uri = "tracker.example", Aliases = [raw] }, "sub." + canonical).Should().BeFalse();
    }

    [Theory]
    [InlineData("media")]
    [InlineData("MEDIA")]
    public void CompetingArrOwnersRejectConfigBeforePersistingMigration(string otherCategory)
    {
        var original = $"""
            [Settings]
            ConfigVersion = '5.14.5'
            [Radarr-One]
            Category = 'media'
            [Sonarr-Two]
            Category = '{otherCategory}'
            """;
        File.WriteAllText(ConfigPath, original);
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-One"] = new() { Category = "media" };
        config.ArrInstances["Sonarr-Two"] = new() { Category = otherCategory };
        ConfigValidationHelper.ValidateArrCategoryPaths(config).Ok.Should().BeFalse();
        CategoryRoutingHelper.FindArrForProcessingCategory(config, " / media / ").Should().BeNull();
        CategoryRoutingHelper.MatchesArrProcessingRoute(config, config.ArrInstances["Radarr-One"],
            new TorrentInfo { Category = "media" }).Should().BeFalse();
        var loader = new ConfigurationLoader(ConfigPath);
        var load = () => loader.Load();
        load.Should().Throw<InvalidDataException>().WithMessage("*same Arr category*");
        File.ReadAllText(ConfigPath).Should().Be(original);
        File.Exists(ConfigPath + ".bak").Should().BeFalse();
    }

    [Theory]
    [InlineData("qBit.Trackers")]
    [InlineData("TorrentClient.seedbox.Trackers")]
    [InlineData("Sonarr-TV.Torrent.Trackers")]
    public void MigrationPreservesInterleavedLegacyTrackerRules(string trackerTable)
    {
        var original = $$"""
            [Settings]
            ConfigVersion = '5.14.5'
            [qBit]
            Host = 'fixture'
            [TorrentClient.seedbox]
            Host = 'fixture'
            [Sonarr-TV]
            Category = 'tv'
            [[{{trackerTable}}]]
            Name = 'First'
            URI = 'https://first.example'
            [{{trackerTable}}.Protection]
            CompletionMode = 'time'
            MinimumSeedHours = 36
            [WebUI]
            AuthDisabled = false
            [[{{trackerTable}}]]
            Name = 'Second'
            URI = 'https://second.example'
            """;
        File.WriteAllText(ConfigPath, original);
        var config = new ConfigurationLoader(ConfigPath).Load();
        config.Trackers.Select(rule => rule.Name).Should().Equal("First", "Second");
        config.Trackers[0].Protection!.MinimumSeedHours.Should().Be(36);
        File.ReadAllText(ConfigPath + ".bak").Should().Be(original);
    }

    [Fact]
    public void SavePreservesOmittedAndExplicitRemovalAndMessageSettings()
    {
        var loader = new ConfigurationLoader(ConfigPath);
        var config = new TorrentarrConfig();
        config.TorrentClients["seedbox"] = new();
        config.ArrInstances["Radarr-Movies"] = new()
        {
            Category = "movies",
            Torrent = new()
            {
                RemoveTrackerWithMessage = ["legacy"],
                SeedingMode = new() { RemoveTrackerWithMessage = [] }
            }
        };
        config.Trackers = [new() { ClientIds = ["seedbox"], Uri = "tracker.example", RemoveTorrent = -1 }];
        config.Settings.TrackerRules = [new() { TrackerUrl = "tracker.example", MinimumRatio = 2 }];
        loader.SaveConfig(config);

        var loaded = loader.Load();
        loaded.TorrentClients["seedbox"].CategorySeeding.RemoveTorrent.Should().BeNull();
        loaded.Trackers.Single().RemoveTorrent.Should().Be(-1);
        loaded.ArrInstances["Radarr-Movies"].Torrent.SeedingMode!.RemoveTrackerWithMessage.Should().BeEmpty();
        loaded.Settings.TrackerRules.Should().BeEquivalentTo(config.Settings.TrackerRules);
    }

    [Theory]
    [InlineData("onlyencodes", true, "time", 48, true)]
    [InlineData("onlyencodes", false, "time", 48, true)]
    [InlineData("torrentleech-power", true, "or", 192, false)]
    [InlineData("torrentleech-power", false, "or", 192, false)]
    public void LegacyPresetsBecomeExplicitAndBackUpTheOriginal(string preset, bool scoped,
        string mode, double hours, bool activeGrace)
    {
        var version = ConfigurationLoader.ExpectedConfigVersion;
        var section = scoped ? "[[Trackers]]\nClientIds = ['qBit']" : "[[qBit.Trackers]]";
        var original = $"[Settings]\nConfigVersion = '{version}'\n[qBit]\nHost = 'localhost'\n{section}\nURI = 'tracker.example'\nProtection = {{ Policy = '{preset}', MinimumSeedHours = 36.0, AllowClientRatioClearance = true, AccountingGraceMinutes = 75, FulfillmentHours = 200.0 }}\n";
        File.WriteAllText(ConfigPath, original);
        var loader = new ConfigurationLoader(ConfigPath);

        var readOnly = TrackerRules.All(loader.Load(persistMigrations: false)).Single().Protection!.Resolve();
        readOnly.CompletionMode.Should().Be(mode);
        File.ReadAllText(ConfigPath).Should().Be(original);
        File.Exists(ConfigPath + ".bak").Should().BeFalse();

        var migrated = loader.Load().Trackers.Single();
        migrated.ClientIds.Should().Equal("qBit");
        var policy = migrated.Protection!.Resolve();
        policy.Policy.Should().Be("custom");
        policy.CompletionMode.Should().Be(mode);
        policy.MinimumSeedHours.Should().Be(hours);
        policy.DownloadThresholdPercent.Should().Be(10);
        policy.FulfillmentHours.Should().Be(200);
        policy.AccountingGraceMinutes.Should().Be(75);
        policy.RequireActiveSeedingDuringGrace.Should().Be(activeGrace);
        policy.AllowClientRatioClearance.Should().Be(!activeGrace);
        File.ReadAllText(ConfigPath + ".bak").Should().Be(original);

        var persisted = File.ReadAllText(ConfigPath);
        persisted.Should().NotContain(preset);
        TrackerRules.All(loader.Load()).Single().Protection!.Resolve().Should().Be(policy);
        File.ReadAllText(ConfigPath).Should().Be(persisted);
        File.ReadAllText(ConfigPath + ".bak").Should().Be(original);
    }

    [Fact]
    public void UnknownProtectionPolicyStillFailsWithoutRewritingConfig()
    {
        var original = $"[Settings]\nConfigVersion = '{ConfigurationLoader.ExpectedConfigVersion}'\n[qBit]\nHost = 'localhost'\n[[Trackers]]\nClientIds = ['qBit']\nURI = 'tracker.example'\nProtection = {{ Policy = 'unrecognized' }}\n";
        File.WriteAllText(ConfigPath, original);
        var activate = () => new ConfigurationLoader(ConfigPath).Load();
        activate.Should().Throw<Exception>().WithMessage("*presets are no longer supported*");
        File.ReadAllText(ConfigPath).Should().Be(original);
        File.Exists(ConfigPath + ".bak").Should().BeFalse();
    }

    [Fact]
    public void MixedConfigPreservesRulesAndScopesThroughMigrationAndSave()
    {
        const string original = """
            [Settings]
            ConfigVersion = '5.14.5'
            [qBit]
            Host = 'localhost'
            [TorrentClient.seedbox]
            Host = 'seedbox'
            [Sonarr-TV]
            Category = 'tv'
            [Radarr-Movies]
            Category = 'movies'
            [[Trackers]]
            ClientIds = ['qBit', 'seedbox']
            URI = 'https://tracker.example'
            Priority = 1
            [[qBit.Trackers]]
            URI = 'https://tracker.example'
            Priority = 2
            [[qBit.Trackers]]
            URI = 'https://tracker.example'
            Priority = 3
            [[TorrentClient.seedbox.Trackers]]
            URI = 'https://tracker.example'
            Priority = 4
            [["Tr\u0061ckers"]]
            ArrInstances = ['Sonarr-TV', 'Radarr-Movies']
            URI = 'https://other.example'
            Priority = 6
            [[Sonarr-TV.Torrent.Trackers]]
            URI = 'https://tracker.example'
            Priority = 5
            [Sonarr-TV.Torrent.Trackers.Protection]
            CompletionMode = 'time'
            AdditionalSeedHours = 8
            """;
        File.WriteAllText(ConfigPath, original);
        var loader = new ConfigurationLoader(ConfigPath);
        var config = loader.Load();
        var migrated = File.ReadAllText(ConfigPath);

        File.ReadAllText(ConfigPath + ".bak").Should().Be(original);
        loader.Load().Trackers.Should().BeEquivalentTo(config.Trackers, o => o.WithStrictOrdering());
        File.ReadAllText(ConfigPath).Should().Be(migrated);
        migrated.Should().NotContain("[[qBit.Trackers]]").And.NotContain(".Torrent.Trackers");
        TrackerRules.ForClient(config, "qBit").Select(t => t.Priority).Should().Equal(1, 2, 3);
        TrackerRules.ForClient(config, "seedbox").Select(t => t.Priority).Should().Equal(1, 4);
        TrackerRules.ForTorrent(config, new TorrentInfo { Category = "tv", ClientInstanceId = "seedbox" })
            .Select(t => t.Priority).Should().Equal(1, 4, 6, 5);
        TrackerRules.ForTorrent(config, new TorrentInfo { Category = "movies", ClientInstanceId = "seedbox" })
            .Select(t => t.Priority).Should().Equal(1, 4, 6);
        config.Trackers.Single(t => t.Priority == 5).Protection!.AdditionalSeedHours.Should().Be(8);

        loader.SaveConfig(config);
        File.ReadAllText(ConfigPath).Should().Contain("[[Trackers]]");
        loader.Load().Trackers.Should().BeEquivalentTo(config.Trackers, o => o.WithStrictOrdering());
    }

    [Theory]
    [InlineData("ratio", 2, 0, true)]
    [InlineData("ratio", 0, 2, false)]
    [InlineData("time", 0, 2, true)]
    [InlineData("time", 2, 0, false)]
    public void SingleConditionModesValidateAndRoundTrip(string mode, int ratio, int days, bool valid)
    {
        File.WriteAllText(ConfigPath, $"""
            [Settings]
            ConfigVersion = '6.20.5'
            [qBit]
            [[Trackers]]
            ClientIds = ['qBit']
            URI = 'example.test'
            HitAndRunMode = '{mode}'
            MinSeedRatio = {ratio}
            MinSeedingTimeDays = {days}
            """);
        var loader = new ConfigurationLoader(ConfigPath);
        if (!valid)
        {
            var load = () => loader.Load();
            load.Should().Throw<InvalidDataException>().WithMessage("*positive*");
            return;
        }
        var config = loader.Load();
        loader.SaveConfig(config);
        loader.Load().Trackers.Single().Protection!.CompletionMode.Should().Be(mode);
    }

    [Theory]
    [InlineData(true, "time")]
    [InlineData(false, "ratio")]
    public void ScopedRulesValidateEffectiveCategoryMinimums(bool arrScope, string mode)
    {
        var config = new TorrentarrConfig();
        var client = config.TorrentClients["seedbox"] = new() { MatchSubcategories = true };
        config.ArrInstances["Sonarr-TV"] = new() { Category = "tv" };
        var rule = new ScopedTrackerConfig { Name = "Private tracker", Uri = "example.test" };
        if (arrScope)
        {
            rule.ArrInstances = ["Sonarr-TV"];
            rule.Protection = new() { Enabled = true, CompletionMode = mode, AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        }
        else rule.ClientIds = ["seedbox"];
        config.Trackers = [rule];
        var category = new CategorySeedingCategoryOverride { Protection = new() { Enabled = true, CompletionMode = mode, AllowClientRatioClearance = true, MinimumRatio = 2, MinimumSeedHours = (2) * 24.0 }, Name = "tv", };
        client.CategorySeeding.Categories = [category];

        ConfigValidationHelper.ValidateProtection(config).Should().BeNull();

        if (arrScope)
        {
            category.Protection = new() { Enabled = true, CompletionMode = null, AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
            rule.Protection!.MinimumSeedHours = 0;
        }
        else
        {
            rule.Protection = new() { CompletionMode = mode, AllowClientRatioClearance = true, MinimumRatio = 0 };
        }
        ConfigValidationHelper.ValidateProtection(config).Should().Contain("Private tracker").And.Contain("seedbox");

        rule.Protection!.MinimumSeedHours = 3;
        rule.Protection!.MinimumRatio = 3;
        ConfigValidationHelper.ValidateProtection(config).Should().BeNull();
    }

    [Fact]
    public void LegacyModesNormalizeAcrossCanonicalClientsAndScopedTrackers()
    {
        File.WriteAllText(ConfigPath, $"""
            [Settings]
            ConfigVersion = '{ConfigurationLoader.ExpectedConfigVersion}'
            [TorrentClient.seedbox.CategorySeeding]
            HitAndRunMode = true
            [[TorrentClient.seedbox.CategorySeeding.Categories]]
            Name = 'movies'
            HitAndRunClearMode = 'or'
            [[Trackers]]
            ClientIds = ['seedbox']
            URI = 'tracker.example'
            HitAndRunMode = false
            HitAndRunClearMode = 'and'
            """);

        var loader = new ConfigurationLoader(ConfigPath);
        var config = loader.Load();
        var seeding = config.TorrentClients["seedbox"].CategorySeeding;
        seeding.Protection!.CompletionMode.Should().Be("and");
        seeding.Categories.Single().Protection!.CompletionMode.Should().Be("or");
        config.Trackers.Single().Protection!.CompletionMode.Should().Be("and");
        var migrated = File.ReadAllText(ConfigPath);
        migrated.Should().NotContain("HitAndRunClearMode");
        loader.Load();
        File.ReadAllText(ConfigPath).Should().Be(migrated);
    }

    [Fact]
    public void ReleaseSuffixDoesNotReplayLegacyMigrations()
    {
        var original = $"""
            [Settings]
            ConfigVersion = '{ConfigurationLoader.ExpectedConfigVersion}-2'
            LoopSleepTimer = 5
            [qBit]
            [qBit.CategorySeeding]
            StalledDelay = 0
            [[Trackers]]
            ClientIds = ['qBit']
            URI = 'tracker.example'
            HitAndRunMode = 'or'
            """;
        File.WriteAllText(ConfigPath, original);

        var loader = new ConfigurationLoader(ConfigPath);
        var config = loader.LoadOrCreate().Config;
        config.TorrentClients["qBit"].CategorySeeding.StalledDelay.Should().Be(0);
        config.TorrentClients["qBit"].TorrentScanIntervalSeconds.Should().Be(30);
        config.Trackers.Single().Protection!.CompletionMode.Should().Be("or");
        ConfigurationLoader.ValidateConfigVersion(config).Message.Should().BeNull();

        config.Settings.ConfigVersion = "99.0.0-1";
        ConfigurationLoader.ValidateConfigVersion(config).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("and")]
    [InlineData("or")]
    [InlineData("disabled")]
    [InlineData(null)]
    public void ScopedLegacyProtectionMigratesOnce(string? mode)
    {
        var original = $"""
            [Settings]
            ConfigVersion = '6.20.4'
            [qBit]
            [[Trackers]]
            ClientIds = ['qBit']
            URI = 'example.test'
            MinSeedingTime = 2
            MinSeedRatio = 1.5
            HitAndRunMinimumDownloadPercent = 20
            {(mode == null ? "" : $"HitAndRunMode = '{mode}'")}
            [[Trackers]]
            ClientIds = ['qBit']
            URI = 'explicit.example.test'
            HitAndRunMode = 'or'
            [Trackers.Protection]
            CompletionMode = 'time'
            """;
        File.WriteAllText(ConfigPath, original);
        var loader = new ConfigurationLoader(ConfigPath);
        var config = loader.Load();
        var rule = config.Trackers[0];
        rule.Protection!.CompletionMode.Should().Be(mode == "disabled" ? null : mode);
        rule.Protection.MinimumRatio.Should().Be(1.5);
        rule.Protection.MinimumSeedHours.Should().Be(48);
        rule.Protection.DownloadThresholdPercent.Should().Be(20);
        if (mode == "disabled") rule.Protection.Enabled.Should().BeFalse();
        config.Trackers[1].Protection!.Resolve().Should().BeEquivalentTo(new TrackerProtectionConfig { CompletionMode = "time" });

        var migrated = File.ReadAllText(ConfigPath);
        loader.Load().Trackers.Should().BeEquivalentTo(config.Trackers);
        File.ReadAllText(ConfigPath).Should().Be(migrated);
        File.ReadAllText(ConfigPath + ".bak").Should().Be(original);
        loader.SaveConfig(config);
        loader.Load().Trackers.Should().BeEquivalentTo(config.Trackers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ClientIds = ['qBit']\nArrInstances = []")]
    [InlineData("ClientIds = []")]
    [InlineData("ArrInstances = []")]
    [InlineData("ClientIds = ['qBit', 'QBIT']")]
    [InlineData("ArrInstances = ['Sonarr-TV', 'SONARR-TV']")]
    [InlineData("ClientIds = ['missing']")]
    [InlineData("ArrInstances = ['missing']")]
    [InlineData("ClientIds = [5]")]
    [InlineData("ClientIds = 'qBit'")]
    [InlineData("ClientIds = ['qBit']\nProtection = { Policy = 'missing' }")]
    public void InvalidScopeOrProtectionLeavesConfigUntouched(string assignment)
    {
        var original = $"""
            [Settings]
            ConfigVersion = '6.20.3'
            [qBit]
            [Sonarr-TV]
            [[Trackers]]
            URI = 'https://tracker.example'
            {assignment}
            """;
        File.WriteAllText(ConfigPath, original);
        var load = () => new ConfigurationLoader(ConfigPath).Load();
        load.Should().Throw<Exception>().WithMessage("*Tracker*");
        File.ReadAllText(ConfigPath).Should().Be(original);
        File.Exists(ConfigPath + ".bak").Should().BeFalse();
    }
}

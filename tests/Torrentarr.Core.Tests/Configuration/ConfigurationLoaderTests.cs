using FluentAssertions;
using System.Globalization;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

[CollectionDefinition("Configuration environment", DisableParallelization = true)]
public sealed class ConfigurationEnvironmentCollection { }

[Collection("Configuration environment")]
public class ConfigurationLoaderTests : IDisposable
{
    private readonly string _tempFilePath;

    public ConfigurationLoaderTests()
    {
        _tempFilePath = Path.GetTempFileName();
    }

    public void Dispose()
    {
        if (File.Exists(_tempFilePath))
            File.Delete(_tempFilePath);
        File.Delete(_tempFilePath + ".bak");
    }

    private void WriteToml(string content) => File.WriteAllText(_tempFilePath, content);

    [Theory]
    [InlineData("Radarr-x/../../active-config")]
    [InlineData(@"Sonarr-x\..\active-config")]
    [InlineData(" Radarr-A")]
    [InlineData("Readarr-A|B")]
    [InlineData("Lidarr-ü")]
    public void ArrIdentityStartupRejectsUnsafeLiteralTomlSections(string name)
    {
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"
            ['{{name}}']
            URI = "CHANGE_ME"
            Category = "fixture"
            Managed = false
            """);
        var before = File.ReadAllText(_tempFilePath);
        var loader = new ConfigurationLoader(_tempFilePath);
        FluentActions.Invoking(() => loader.Load(persistMigrations: false)).Should().Throw<InvalidDataException>()
            .WithMessage("*Arr instance name*");
        File.ReadAllText(_tempFilePath).Should().Be(before);
    }

    [Fact]
    public void ArrIdentityStartupRejectsCaseAliases()
    {
        var loader = new ConfigurationLoader(_tempFilePath);
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"
            [Radarr-A]
            Category = "one"
            [radarr-a]
            Category = "two"
            """);
        FluentActions.Invoking(() => loader.Load(persistMigrations: false)).Should().Throw<InvalidDataException>()
            .WithMessage("*case-insensitive*");
    }

    [Fact]
    public void ArrIdentityStartupRejectsExplicitMismatchedTypes()
    {
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"
            [Radarr-A]
            Category = "one"
            Type = "sonarr"
            """);
        FluentActions.Invoking(() => new ConfigurationLoader(_tempFilePath).Load(persistMigrations: false))
            .Should().Throw<InvalidDataException>().WithMessage("*Type*section*");
    }

    [Fact]
    public void ArrIdentityStartupAndSerializationPreserveBareAndPrefixedNamesWithCanonicalTypes()
    {
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"
            [Radarr]
            Category = "one"
            [sONARR-4K_A]
            Category = "two"
            Type = "SONARR"
            [Lidarr-music_1]
            Category = "three"
            [Readarr-Books]
            Category = "four"
            """);
        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load(persistMigrations: false);
        config.ArrInstances["Radarr"].Type.Should().Be("radarr");
        config.ArrInstances["sONARR-4K_A"].Type.Should().Be("sonarr");
        config.ArrInstances["Lidarr-music_1"].Type.Should().Be("lidarr");
        config.ArrInstances["Readarr-Books"].Type.Should().Be("readarr");
        loader.SaveConfig(config);
        loader.Load(persistMigrations: false).ArrInstances.Keys.Should().BeEquivalentTo(config.ArrInstances.Keys);

        config.ArrInstances["Radarr"].Type = "sonarr";
        var before = File.ReadAllText(_tempFilePath);
        FluentActions.Invoking(() => loader.SaveConfig(config)).Should().Throw<InvalidDataException>()
            .WithMessage("*Type*section*");
        File.ReadAllText(_tempFilePath).Should().Be(before);
    }

    [Fact]
    public void SpecialCategoryConflict_RejectsSaveAndStartupAfterEnvironmentOverrides()
    {
        const string variable = "TORRENTARR_SETTINGS_RECHECK_CATEGORY";
        var prior = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, null);
            WriteToml($$"""
                [Settings]
                ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"
                FailedCategory = "failed"
                RecheckCategory = "recheck"
                """);
            var loader = new ConfigurationLoader(_tempFilePath);
            var config = loader.Load();
            var original = File.ReadAllText(_tempFilePath);
            config.Settings.RecheckCategory = "failed";
            FluentActions.Invoking(() => loader.SaveConfig(config)).Should().Throw<InvalidDataException>()
                .WithMessage("*different native torrent categories*");
            File.ReadAllText(_tempFilePath).Should().Be(original);
            Environment.SetEnvironmentVariable(variable, "failed");
            FluentActions.Invoking(() => loader.Load()).Should().Throw<InvalidDataException>()
                .WithMessage("*different native torrent categories*");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, prior);
        }
    }

    [Fact]
    public void RootQBitSectionsMigrateToCanonicalWithOriginalIdentitiesAndBackup()
    {
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"
            [qBit]
            Host = "old.example"
            Password = "fixture-password"
            ManagedCategories = ["movies"]
            [qBit.CategorySeeding]
            MaxSeedingTime = "2h"
            RemoveMode = 3
            [[qBit.Trackers]]
            URI = "https://tracker.example/announce"
            [qBit-seedbox]
            Disabled = true
            Host = "seed.example"
            [TorrentClient.other]
            Host = "other.example"
            """);
        var original = File.ReadAllText(_tempFilePath);
        var loader = new ConfigurationLoader(_tempFilePath);
        try
        {
            var config = loader.Load();
            config.TorrentClients.Keys.Should().BeEquivalentTo("qBit", "qBit-seedbox", "other");
            var qbit = config.TorrentClients["qBit"];
            qbit.Password.Should().Be("fixture-password");
            qbit.ManagedCategories.Should().Equal("movies");
            qbit.CategorySeeding.MaxSeedingTime.Should().Be(7200);
            qbit.CategorySeeding.RemoveTorrent.Should().Be(3);
            config.TorrentClients["qBit-seedbox"].Disabled.Should().BeTrue();
            config.Trackers.Should().ContainSingle().Which.ClientIds.Should().Equal("qBit");
            var migrated = File.ReadAllText(_tempFilePath);
            migrated.Should().Contain("[TorrentClient.qBit]").And.Contain("[TorrentClient.qBit-seedbox]")
                .And.NotContain("[qBit]").And.NotContain("[[qBit.Trackers]]");
            File.ReadAllText(_tempFilePath + ".bak").Should().Be(original);
            loader.Load().TorrentClients["qBit"].Should().BeEquivalentTo(qbit);
            File.ReadAllText(_tempFilePath).Should().Be(migrated);
            loader.SaveConfig(config);
            File.ReadAllText(_tempFilePath).Should().NotContain("[qBit]");
        }
        finally { File.Delete(_tempFilePath + ".bak"); }
    }

    [Theory]
    [InlineData(false, "TORRENTARR_QBIT_PASSWORD")]
    [InlineData(true, "QBITRR_QBIT_PASSWORD")]
    public void ObsoleteClientEnvironmentRequiresExplicitCanonicalOverride(bool canonical, string oldVariable)
    {
        const string replacement = "TORRENTARR_CLIENT_QBIT_PASSWORD";
        var old = Environment.GetEnvironmentVariable(oldVariable);
        var prior = Environment.GetEnvironmentVariable(replacement);
        try
        {
            WriteToml("""
                [Settings]
                [qBit]
                Host = "file.example"
                Password = "file-password"
                """);
            var original = File.ReadAllText(_tempFilePath);
            Environment.SetEnvironmentVariable(oldVariable, "old-environment-secret");
            Environment.SetEnvironmentVariable(replacement, canonical ? "new-environment-secret" : null);
            var loader = new ConfigurationLoader(_tempFilePath);
            if (!canonical)
            {
                FluentActions.Invoking(() => loader.Load()).Should().Throw<InvalidDataException>()
                    .WithMessage($"*{oldVariable}*{replacement}*").Which.Message.Should().NotContain("old-environment-secret");
                File.ReadAllText(_tempFilePath).Should().Be(original);
                File.Exists(_tempFilePath + ".bak").Should().BeFalse();
            }
            else
            {
                var config = loader.Load();
                config.TorrentClients["qBit"].Password.Should().Be("new-environment-secret");
                File.ReadAllText(_tempFilePath).Should().Contain("file-password").And.NotContain("environment-secret");
                loader.SaveConfig(config);
                File.ReadAllText(_tempFilePath).Should().Contain("file-password").And.NotContain("environment-secret");
                loader.Load().TorrentClients["qBit"].Password.Should().Be("new-environment-secret");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(oldVariable, old);
            Environment.SetEnvironmentVariable(replacement, prior);
            File.Delete(_tempFilePath + ".bak");
        }
    }

    [Theory]
    [InlineData("DISABLED", "true", true)]
    [InlineData("DISABLED", "true", false)]
    [InlineData("DISABLED", "false", true)]
    [InlineData("DISABLED", "false", false)]
    [InlineData("TYPE", "qbittorrent", true)]
    [InlineData("AUTO_RESUME", "false", true)]
    [InlineData("HOST", "fixture.example", true)]
    [InlineData("PORT", "8081", true)]
    [InlineData("USERNAME", "fixture-user", true)]
    [InlineData("PASSWORD", "fixture-password", true)]
    public void NewClientWithEffectiveEnvironmentOverrideCannotLoseRequestedFileSettings(string field, string environmentValue, bool disabled)
    {
        const string id = "audit-new-client";
        var variable = "TORRENTARR_CLIENT_AUDIT_NEW_CLIENT_" + field;
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            WriteToml("""
                [Settings]
                [TorrentClient.existing]
                Host = "existing.example"
                """);
            Environment.SetEnvironmentVariable(variable, environmentValue);
            var loader = new ConfigurationLoader(_tempFilePath);
            var config = loader.Load();
            config.TorrentClients.Should().NotContainKey(id);
            config.Settings.LoopSleepTimer = 18;
            loader.SaveConfig(config); // A future ID's override cannot block unrelated settings saves.
            var before = File.ReadAllText(_tempFilePath);
            var requested = new TorrentClientInstanceConfig
            {
                Type = "qbittorrent",
                Host = "fixture.example",
                Port = 8081,
                UserName = "fixture-user",
                Password = "fixture-password",
                Disabled = disabled,
                AutoResume = false
            };
            config.TorrentClients[id] = requested;
            FluentActions.Invoking(() => loader.SaveConfig(config)).Should().Throw<InvalidDataException>()
                .WithMessage("*environment overrides*audit-new-client*before creating*");
            File.ReadAllText(_tempFilePath).Should().Be(before);
            loader.Load().TorrentClients.Should().NotContainKey(id);
            Environment.SetEnvironmentVariable(variable, null);
            loader.SaveConfig(config);
            loader.Load().TorrentClients[id].Should().BeEquivalentTo(requested, options => options.Excluding(client => client.Maintenance));
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    [Fact]
    public void ClientEnvironmentOverridesDoNotReplaceFileSettingsDuringOrdinarySave()
    {
        var variables = new Dictionary<string, string>
        {
            ["TORRENTARR_CLIENT_QBIT_TYPE"] = "other",
            ["TORRENTARR_CLIENT_QBIT_HOST"] = "env.example",
            ["TORRENTARR_CLIENT_QBIT_PORT"] = "9999",
            ["TORRENTARR_CLIENT_QBIT_USERNAME"] = "env-user",
            ["TORRENTARR_CLIENT_QBIT_PASSWORD"] = "env-secret",
            ["TORRENTARR_CLIENT_QBIT_DISABLED"] = "TRUE",
            ["TORRENTARR_CLIENT_QBIT_AUTO_RESUME"] = "FALSE"
        };
        var previous = variables.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            WriteToml("""
                [Settings]
                [qBit]
                Host = "file.example"
                Port = 8081
                UserName = "file-user"
                Password = "file-password"
                Disabled = false
                AutoResume = true
                """);
            foreach (var (key, value) in variables) Environment.SetEnvironmentVariable(key, value);
            var loader = new ConfigurationLoader(_tempFilePath);
            var cfg = loader.Load();
            var effective = cfg.TorrentClients["qBit"];
            effective.Type.Should().Be("other");
            effective.Host.Should().Be("env.example");
            effective.Port.Should().Be(9999);
            effective.UserName.Should().Be("env-user");
            effective.Password.Should().Be("env-secret");
            effective.Disabled.Should().BeTrue();
            effective.AutoResume.Should().BeFalse();
            cfg.Settings.Logging = false;
            loader.SaveConfig(cfg);
            var saved = File.ReadAllText(_tempFilePath);
            saved.Should().Contain("[TorrentClient.qBit]").And.NotContain("env.example").And.NotContain("env-secret");
            loader.Load().TorrentClients["qBit"].Should().BeEquivalentTo(effective);

            // While the environment remains authoritative, edits and deletion must fail closed.
            effective.Host = "explicit-edit.example";
            FluentActions.Invoking(() => loader.SaveConfig(cfg)).Should().Throw<InvalidDataException>().WithMessage("*Host*environment*");
            File.ReadAllText(_tempFilePath).Should().Be(saved);
            cfg.TorrentClients.Clear();
            FluentActions.Invoking(() => loader.SaveConfig(cfg)).Should().Throw<InvalidDataException>().WithMessage("*environment overrides*before removing*");
            File.ReadAllText(_tempFilePath).Should().Be(saved);

            foreach (var key in variables.Keys) Environment.SetEnvironmentVariable(key, null);
            var restartedConfig = loader.Load();
            var restarted = restartedConfig.TorrentClients["qBit"];
            restarted.Type.Should().Be("qbittorrent");
            restarted.Host.Should().Be("file.example");
            restarted.Port.Should().Be(8081);
            restarted.UserName.Should().Be("file-user");
            restarted.Password.Should().Be("file-password");
            restarted.Disabled.Should().BeFalse();
            restarted.AutoResume.Should().BeTrue();
            restartedConfig.TorrentClients.Remove("qBit");
            restartedConfig.TorrentClients["renamed"] = restarted;
            loader.SaveConfig(restartedConfig);
            var renamed = loader.Load();
            renamed.TorrentClients.Should().NotContainKey("qBit");
            renamed.TorrentClients["renamed"].Should().BeEquivalentTo(restarted);
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
            File.Delete(_tempFilePath + ".bak");
        }
    }

    [Fact]
    public void ObsoleteClientEnvironmentCannotSurviveDeletingTheReplacementClient()
    {
        const string oldName = "TORRENTARR_QBIT_HOST", newName = "TORRENTARR_CLIENT_QBIT_HOST";
        var priorOld = Environment.GetEnvironmentVariable(oldName);
        var priorNew = Environment.GetEnvironmentVariable(newName);
        try
        {
            WriteToml("""
                [Settings]
                [qBit]
                Host = "file.example"
                """);
            Environment.SetEnvironmentVariable(oldName, "obsolete.example");
            Environment.SetEnvironmentVariable(newName, "effective.example");
            var loader = new ConfigurationLoader(_tempFilePath);
            var cfg = loader.Load();
            var before = File.ReadAllText(_tempFilePath);
            cfg.TorrentClients.Clear();
            ConfigValidationHelper.ValidateTorrentClients(cfg).Error.Should().Contain(oldName).And.NotContain("obsolete.example");
            FluentActions.Invoking(() => loader.SaveConfig(cfg)).Should().Throw<InvalidDataException>().WithMessage($"*{oldName}*");
            File.ReadAllText(_tempFilePath).Should().Be(before);
            loader.Load().TorrentClients["qBit"].Host.Should().Be("effective.example");
        }
        finally
        {
            Environment.SetEnvironmentVariable(oldName, priorOld);
            Environment.SetEnvironmentVariable(newName, priorNew);
            File.Delete(_tempFilePath + ".bak");
        }
    }

    [Fact]
    public void NamedClientEnvironmentOverridesRejectCollidingPrefixesWithoutRejectingUnusedAliases()
    {
        const string variable = "TORRENTARR_CLIENT_AUDIT_SEED_A_HOST";
        var prior = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, null);
            WriteToml($$"""
                [Settings]
                ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"

                [TorrentClient.audit-seed-a]
                Host = "first.example"

                [TorrentClient.audit_seed_a]
                Host = "second.example"
                """);
            var loader = new ConfigurationLoader(_tempFilePath);
            var original = loader.Load();
            original.TorrentClients["audit-seed-a"].Host.Should().Be("first.example");
            original.TorrentClients["audit_seed_a"].Host.Should().Be("second.example");

            Environment.SetEnvironmentVariable(variable, "override.example");
            FluentActions.Invoking(() => loader.Load()).Should().Throw<InvalidDataException>()
                .WithMessage("*ambiguous*");
            var validation = ConfigValidationHelper.ValidateTorrentClients(original);
            validation.Ok.Should().BeFalse();
            validation.Error.Should().Contain("TORRENTARR_CLIENT_AUDIT_SEED_A_").And.NotContain("override.example");
            FluentActions.Invoking(() => loader.SerializeConfig(original)).Should().Throw<InvalidDataException>();
            original.TorrentClients["audit-seed-a"].Host.Should().Be("first.example");
            original.TorrentClients["audit_seed_a"].Host.Should().Be("second.example");
        }
        finally { Environment.SetEnvironmentVariable(variable, prior); }
    }

    [Fact]
    public void CanonicalQuotedUnicodeClientIdRemainsValidAndCaseInsensitive()
    {
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"

            [TorrentClient."qBit-ä"]
            Host = "fixture"
            """);
        var config = new ConfigurationLoader(_tempFilePath).Load();
        config.GetAllTorrentClients().Keys.Should().Contain("qBit-ä");
        config.GetTorrentClient("QBIT-Ä").Should().BeSameAs(config.GetTorrentClient("qBit-ä"));
        ConfigValidationHelper.ValidateTorrentClients(config).Ok.Should().BeTrue();
    }

    [Theory]
    [InlineData("qBit-ſ")]
    public void UnsafePersistedClientIdentityCannotBeLoadedOrSaved(string id)
    {
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"

            [TorrentClient."{{id}}"]
            Host = "fixture"
            """);
        var before = File.ReadAllText(_tempFilePath);
        var loader = new ConfigurationLoader(_tempFilePath);
        FluentActions.Invoking(() => loader.Load()).Should().Throw<InvalidDataException>().WithMessage("*persisted automation identity*");
        File.ReadAllText(_tempFilePath).Should().Be(before);
        var config = new TorrentarrConfig(); config.TorrentClients[id] = new() { Host = "fixture" };
        ConfigValidationHelper.ValidateTorrentClients(config).Error.Should().Contain("persisted automation identity");
        FluentActions.Invoking(() => loader.SerializeConfig(config)).Should().Throw<InvalidDataException>();
        config.TorrentClients["qBit-S"] = new() { Host = "fixture" };
        ConfigValidationHelper.ValidateTorrentClients(config).Error.Should().Contain("share a persisted");
    }

    [Fact]
    public void MalformedUtf16ClientIdCannotSilentlyBecomeAnotherIdentity()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit-" + (char)0xd800] = new() { Host = "fixture" };
        ConfigValidationHelper.ValidateTorrentClients(config).Error.Should().Contain("well-formed Unicode");
        ConfigValidationHelper.IsPersistedClientIdSafe("qBit-🧪").Should().BeTrue();
    }

    [Fact]
    public void ClientLookupMatchesCaseInsensitivelyInProgrammaticConfigurations()
    {
        var config = new TorrentarrConfig();
        var client = new TorrentClientInstanceConfig { Host = "fixture" };
        config.TorrentClients["qBit-ä"] = client;
        config.GetTorrentClient("QBIT-Ä").Should().BeSameAs(client);
        config.GetTorrentClient("unknown").Should().BeNull();
        config.GetAllTorrentClients().Should().ContainKey("QBIT-Ä");
    }

    [Fact]
    public void ClientIdentityCannotContainThePersistedStateDelimiter()
    {
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"

            [TorrentClient."audit|seed"]
            Host = "first.example"
            """);
        var loader = new ConfigurationLoader(_tempFilePath);
        FluentActions.Invoking(() => loader.Load()).Should().Throw<InvalidDataException>()
            .WithMessage("*cannot contain*|*");
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit|fixture"] = new() { Host = "fixture" };
        ConfigValidationHelper.ValidateTorrentClients(config).Error.Should().Contain("cannot contain");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Load_MigratesKnownArrBlocklistRulesWithoutEnablingDisabledLists(bool legacy)
    {
        var version = legacy ? "5.14.8" : ConfigurationLoader.ExpectedConfigVersion;
        const string movie = "Not a Custom Format upgrade for existing movie file(s).";
        const string ruleId = "arr-rule:custom-format-upgrade";
        const string track = "Not a preferred word upgrade for existing track file(s)";
        const string originalEpisode = "Not a preferred word upgrade for existing episode file(s)";
        const string detail = "Not a Custom Format upgrade for existing episode file(s). New: [My format] (1) do not improve on Existing: [Other format] (5)";
        var original = $$"""
            [Settings]
            ConfigVersion = "{{version}}"

            [Radarr]
            Category = "movies"
            ArrErrorCodesToBlocklist = ["Unavailable media", "Not a preferred word upgrade for existing movie file(s)", "{{movie}}", "Unavailable media"]

            [Sonarr-TV]
            Category = "tv"
            ArrErrorCodesToBlocklist = ["{{detail}}", "Not a custom format upgrade", "{{originalEpisode}}"]

            [Sonarr-Disabled]
            Category = "tv-disabled"
            ArrErrorCodesToBlocklist = []

            [Radarr-Omitted]
            Category = "movies-omitted"

            [Lidarr-Music]
            Category = "music"
            ArrErrorCodesToBlocklist = ["{{track}}"]

            [Readarr-Books]
            Category = "books"
            ArrErrorCodesToBlocklist = ["Not an upgrade for existing book file(s)"]
            """;
        WriteToml(original);
        var backup = _tempFilePath + ".bak";
        try
        {
            var loader = new ConfigurationLoader(_tempFilePath);
            var config = loader.Load();
            config.ArrInstances["Radarr"].ArrErrorCodesToBlocklist.Should().Equal("Unavailable media", ruleId, "Unavailable media");
            config.ArrInstances["Sonarr-TV"].ArrErrorCodesToBlocklist.Should().Equal(detail, ruleId);
            config.ArrInstances["Sonarr-Disabled"].ArrErrorCodesToBlocklist.Should().BeEmpty();
            config.ArrInstances["Radarr-Omitted"].ArrErrorCodesToBlocklist.Should().BeEmpty();
            config.ArrInstances["Lidarr-Music"].ArrErrorCodesToBlocklist.Should().Equal("arr-rule:track-preferred-word-legacy");
            config.ArrInstances["Readarr-Books"].ArrErrorCodesToBlocklist.Should().Equal("arr-rule:book-upgrade");

            var migrated = File.ReadAllText(_tempFilePath);
            migrated.Should().NotContain(originalEpisode);
            var table = Tomlyn.TomlSerializer.Deserialize<Tomlyn.Model.TomlTable>(migrated)!;
            ((Tomlyn.Model.TomlTable)table["Radarr-Omitted"]).Should().NotContainKey("ArrErrorCodesToBlocklist");
            File.ReadAllText(backup).Should().Be(original);
            loader.Load().ArrInstances["Sonarr-TV"].ArrErrorCodesToBlocklist.Should().Equal(detail, ruleId);
            File.ReadAllText(_tempFilePath).Should().Be(migrated);
            File.ReadAllText(backup).Should().Be(original, "a second load must not rewrite the migration backup");

            loader.SerializeConfig(config).Should().Contain($"# Optional ArrErrorCodesToBlocklist entry: \"{ruleId}\"");
        }
        finally { File.Delete(backup); }
    }


    [Fact]
    public void Load_MigratesExistingVersionedSelectionsAndCopiedDefaults()
    {
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"

            [Sonarr-TV]
            Category = "tv"
            ArrBlocklistSelectionsVersion = 1
            ArrErrorCodesToBlocklist = ["arr-rule:episode-quality-legacy", "arr-rule:episode-quality", "arr-exact:Not an upgrade for existing episode file(s)"]

            [Radarr]
            Category = "movies"
            ArrBlocklistSelectionsVersion = 1
            ArrErrorCodesToBlocklist = ["Not an upgrade for existing episode file(s)", "Not a preferred word upgrade for existing episode file(s)", "Sample", "Custom rejection", "arr-rule:episode-full-season-legacy"]

            [Lidarr-Music]
            Category = "music"
            ArrBlocklistSelectionsVersion = 1
            ArrErrorCodesToBlocklist = ["Not a preferred word upgrade for existing album file(s)", "Unable to determine if file is a sample"]

            [Sonarr-Disabled]
            Category = "nothing"
            ArrBlocklistSelectionsVersion = 1
            ArrErrorCodesToBlocklist = []
            """);
        var original = File.ReadAllText(_tempFilePath);
        var backup = _tempFilePath + ".bak";
        try
        {
            var loader = new ConfigurationLoader(_tempFilePath);
            var config = loader.Load();
            config.ArrInstances["Sonarr-TV"].ArrErrorCodesToBlocklist.Should().Equal("arr-rule:episode-quality", "arr-exact:Not an upgrade for existing episode file(s)");
            config.ArrInstances["Radarr"].ArrErrorCodesToBlocklist.Should().Equal("arr-rule:movie-quality", "arr-rule:custom-format-upgrade", "arr-rule:sample", "Custom rejection", "arr-rule:episode-full-season-legacy");
            config.ArrInstances["Lidarr-Music"].ArrErrorCodesToBlocklist.Should().Equal("Not a preferred word upgrade for existing album file(s)", "Unable to determine if file is a sample");
            config.ArrInstances["Sonarr-Disabled"].ArrErrorCodesToBlocklist.Should().BeEmpty();
            var migrated = File.ReadAllText(_tempFilePath);
            File.ReadAllText(backup).Should().Be(original);
            loader.Load().ArrInstances["Radarr"].ArrErrorCodesToBlocklist.Should().Equal(config.ArrInstances["Radarr"].ArrErrorCodesToBlocklist);
            File.ReadAllText(_tempFilePath).Should().Be(migrated);
            File.ReadAllText(backup).Should().Be(original);
        }
        finally { File.Delete(backup); }
    }

    [Fact]
    public void Load_DistinguishesLegacyExactStringsFromNewSelections()
    {
        WriteToml($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"

            [Sonarr-TV]
            Category = "tv"
            ArrErrorCodesToBlocklist = ["arr-rule:sample", "arr-exact:custom", "arr-rule:future", 42, "Sample"]

            [Radarr]
            Category = "movies"
            ArrBlocklistSelectionsVersion = 1
            ArrErrorCodesToBlocklist = ["arr-rule:sample", "arr-exact:arr-rule:sample"]
            """);
        var backup = _tempFilePath + ".bak";
        try
        {
            var loader = new ConfigurationLoader(_tempFilePath);
            var config = loader.Load();
            var legacy = config.ArrInstances["Sonarr-TV"].ArrErrorCodesToBlocklist;
            legacy.Should().Equal("arr-exact:arr-rule:sample", "arr-exact:arr-exact:custom", "arr-exact:arr-rule:future", "42", "arr-rule:sample");
            var rules = config.ArrInstances["Radarr"].ArrErrorCodesToBlocklist;
            rules.Should().Equal("arr-rule:sample", "arr-exact:arr-rule:sample");

            ArrBlocklistRules.Matches("sonarr", [legacy[0]], "arr-rule:sample").Should().BeTrue();
            ArrBlocklistRules.Matches("sonarr", [legacy[0]], "Sample").Should().BeFalse();
            ArrBlocklistRules.Matches("sonarr", [legacy[1]], "arr-exact:custom").Should().BeTrue();
            ArrBlocklistRules.Matches("sonarr", [legacy[1]], "custom").Should().BeFalse();
            ArrBlocklistRules.Matches("radarr", [rules[0]], "Sample").Should().BeTrue();
            ArrBlocklistRules.Matches("radarr", [rules[1]], "arr-rule:sample").Should().BeTrue();

            var migrated = File.ReadAllText(_tempFilePath);
            loader.Load().ArrInstances["Sonarr-TV"].ArrErrorCodesToBlocklist.Should().Equal(legacy);
            File.ReadAllText(_tempFilePath).Should().Be(migrated);
            loader.SaveConfig(config);
            loader.Load().ArrInstances["Radarr"].ArrErrorCodesToBlocklist.Should().Equal(rules);
            loader.Load().ArrInstances["Sonarr-TV"].ArrErrorCodesToBlocklist.Should().Equal(legacy);
        }
        finally { File.Delete(backup); }
    }

    [Fact]
    public void ArrStallAvailabilitySettingsRoundTripAndDefaultPerInstance()
    {
        WriteToml("""
            [Settings]
            [Sonarr-TV.Torrent]
            StallCheckAvailability = false
            StallMinimumDownloadSpeed = 12.5
            [Radarr-Movies.Torrent]
            """);
        var loader = new ConfigurationLoader(_tempFilePath);
        loader.SaveConfig(loader.Load());
        var arr = loader.Load().ArrInstances;
        arr["Sonarr-TV"].Torrent.StallCheckAvailability.Should().BeFalse();
        arr["Sonarr-TV"].Torrent.StallMinimumDownloadSpeed.Should().Be(12.5);
        arr["Radarr-Movies"].Torrent.StallCheckAvailability.Should().BeTrue();
        arr["Radarr-Movies"].Torrent.StallMinimumDownloadSpeed.Should().Be(0);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("inf")]
    [InlineData("nan")]
    [InlineData("false")]
    public void ArrStallAvailabilityRejectsInvalidSpeed(string value)
    {
        WriteToml($"[Settings]\n[Sonarr-TV.Torrent]\nStallMinimumDownloadSpeed = {value}\n");
        var loader = new ConfigurationLoader(_tempFilePath);
        FluentActions.Invoking(() => loader.Load()).Should().Throw<FormatException>().WithMessage("*StallMinimumDownloadSpeed*");
    }

    [Fact]
    public void FailedTorrentDestinationsRoundTripWithExistingPolicyDefault()
    {
        new TorrentConfig().FailedTorrentAction.Should().Be(FailedTorrentRouting.Existing);
        WriteToml("""
            [Radarr-Movies.Torrent]
            FailedTorrentAction = 'move'
            FailedTorrentDestinations = [{Client = 'qBit', Category = 'parked/a'}, {Client = 'qBit-seedbox', Category = 'parked/b'}]
            """);
        var loader = new ConfigurationLoader(_tempFilePath);
        loader.SaveConfig(loader.Load());
        var torrent = loader.Load().ArrInstances["Radarr-Movies"].Torrent;
        torrent.FailedTorrentAction.Should().Be(FailedTorrentRouting.Move);
        torrent.FailedTorrentDestinations.Select(row => (row.Client, row.Category))
            .Should().Equal(("qBit", "parked/a"), ("qBit-seedbox", "parked/b"));
    }

    [Fact]
    public void ProactiveSearchGatesRoundTripWithDisabledDefaults()
    {
        var defaults = new SearchConfig();
        defaults.IncludeTags.Should().BeEmpty();
        defaults.RequireRadarrAvailability.Should().BeFalse();
        defaults.QuietHoursEnabled.Should().BeFalse();
        WriteToml("[Radarr-Movies.EntrySearch]\nUnsuccessfulSearchRestMinutes = 60\nIncludeTags = ['wanted']\nExcludeTags = ['skip']\nRequireRadarrAvailability = true\nQuietHoursEnabled = true\nQuietHoursStart = '23:30'\nQuietHoursEnd = '06:15'\nQuietHoursTimeZone = 'Europe/Malta'\n");
        var loader = new ConfigurationLoader(_tempFilePath);
        loader.SaveConfig(loader.Load());
        var search = loader.Load().ArrInstances["Radarr-Movies"].Search;
        search.UnsuccessfulSearchRestMinutes.Should().Be(60);
        search.IncludeTags.Should().Equal("wanted");
        search.ExcludeTags.Should().Equal("skip");
        search.RequireRadarrAvailability.Should().BeTrue();
        search.QuietHoursEnabled.Should().BeTrue();
        search.QuietHoursStart.Should().Be("23:30");
        search.QuietHoursEnd.Should().Be("06:15");
        search.QuietHoursTimeZone.Should().Be("Europe/Malta");
    }

    [Theory]
    [InlineData("Radarr-Movies")]
    [InlineData("Sonarr-TV")]
    [InlineData("Lidarr-Music")]
    [InlineData("Readarr-Books")]
    public void ImportRescue_OptInRoundTripsAndDefaultsOff(string instance)
    {
        new TorrentConfig().RescueBlockedImports.Should().BeFalse();
        WriteToml($"[{instance}.Torrent]\nRescueBlockedImports = true\n");
        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        config.ArrInstances[instance].Torrent.RescueBlockedImports.Should().BeTrue();
        loader.SaveConfig(config);
        loader.Load().ArrInstances[instance].Torrent.RescueBlockedImports.Should().BeTrue();
    }

    [Fact]
    public void ImportConfirmationDefaultsOffAndCanBeEnabledPerIntegration()
    {
        WriteToml("[Radarr-Movies.Torrent]\nRequireImportConfirmationBeforeRemoval = true\n[Sonarr-TV.Torrent]\n");
        var loader = new ConfigurationLoader(_tempFilePath);
        loader.SaveConfig(loader.Load());
        var config = loader.Load();
        config.ArrInstances["Radarr-Movies"].Torrent.RequireImportConfirmationBeforeRemoval.Should().BeTrue();
        config.ArrInstances["Sonarr-TV"].Torrent.RequireImportConfirmationBeforeRemoval.Should().BeFalse();
    }

    [Fact]
    public void RootHardlinkSettings_RoundTripThroughLegacyClientSections()
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        WriteToml($$"""
            [qBit.Maintenance]
            PathMappings = [{ ClientPath = '/library', LocalPath = '{{root}}' }]
            [qBit.Maintenance.Hardlinks]
            CountLinksInsideRoot = true
            LibraryRoots = ['{{root}}']
            IgnoredRoots = []
            MaxInspectedEntriesPerRun = 123
            """);
        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        config.TorrentClients["qBit"].Maintenance.Hardlinks.LibraryRoots.Should().Equal(root);
        loader.SaveConfig(config);
        var result = loader.Load().TorrentClients["qBit"].Maintenance.Hardlinks;
        result.CountLinksInsideRoot.Should().BeTrue();
        result.LibraryRoots.Should().Equal(root);
        result.IgnoredRoots.Should().BeEmpty();
        result.MaxInspectedEntriesPerRun.Should().Be(123);
    }

    [Fact]
    public void SharedFileFilters_LoadAndRoundTripDefinitionsAndReferences()
    {
        WriteToml("""
            [Settings]
            SharedFileFilters = [{ Name = "reviewed", Source = "filters/reviewed.txt" }]
            [Sonarr-TV.Torrent]
            SharedFileFilters = ["reviewed"]
            """);
        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        config.Settings.SharedFileFilters.Should().ContainSingle();
        config.Settings.SharedFileFilters[0].Source.Should().Be("filters/reviewed.txt");
        config.ArrInstances["Sonarr-TV"].Torrent.SharedFileFilters.Should().Equal("reviewed");
        loader.SaveConfig(config);
        var reloaded = loader.Load();
        reloaded.Settings.SharedFileFilters.Should().ContainSingle();
        reloaded.Settings.SharedFileFilters[0].Name.Should().Be("reviewed");
        reloaded.ArrInstances["Sonarr-TV"].Torrent.SharedFileFilters.Should().Equal("reviewed");
    }

    [Theory]
    [InlineData("true", "series")]
    [InlineData("false", "episode")]
    [InlineData("\"true\"", "series")]
    [InlineData("\"FALSE\"", "episode")]
    [InlineData("\"series\"", "series")]
    [InlineData("\"season\"", "season")]
    [InlineData("\"episode\"", "episode")]
    [InlineData("\"smart\"", "smart")]
    public void SonarrSearchMode_LoadsAliasesAndRoundTripsNamedModes(string toml, string expected)
    {
        WriteToml($"[Sonarr-TV.EntrySearch]\nSearchBySeries = {toml}\n");
        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        config.ArrInstances["Sonarr-TV"].Search.SearchBySeries.Should().Be(expected);
        File.ReadAllText(_tempFilePath).Should().Contain($"SearchBySeries = \"{expected}\"");
        loader.SaveConfig(config);
        new ConfigurationLoader(_tempFilePath).Load().ArrInstances["Sonarr-TV"].Search.SearchBySeries.Should().Be(expected);
        File.ReadAllText(_tempFilePath).Should().Contain($"SearchBySeries = \"{expected}\"");
    }

    [Fact]
    public void SearchPacing_RoundTripsPerInstanceAndDefaultsToDisabled()
    {
        WriteToml("""
            [Radarr-Movies.EntrySearch]
            RecentGrabCooldownMinutes = 30
            ActiveDownloadCeiling = 4
            [Sonarr-TV.EntrySearch]
            SearchMissing = true
            """);
        var loader = new ConfigurationLoader(_tempFilePath);
        loader.SaveConfig(loader.Load());
        var config = loader.Load();
        config.ArrInstances["Radarr-Movies"].Search.RecentGrabCooldownMinutes.Should().Be(30);
        config.ArrInstances["Radarr-Movies"].Search.ActiveDownloadCeiling.Should().Be(4);
        config.ArrInstances["Sonarr-TV"].Search.RecentGrabCooldownMinutes.Should().Be(0);
        config.ArrInstances["Sonarr-TV"].Search.ActiveDownloadCeiling.Should().Be(0);
    }

    [Fact]
    public void Load_ParsesSettings_CorrectValues()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 10
            FailedCategory = "my-failed"
            PingURLS = ["8.8.8.8", "1.1.1.1"]
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.Settings.LoopSleepTimer.Should().Be(10);
        config.Settings.FailedCategory.Should().Be("my-failed");
        config.Settings.PingURLS.Should().BeEquivalentTo(new[] { "8.8.8.8", "1.1.1.1" });
    }

    [Fact]
    public void Load_ParsesQBit_WithCategorySeeding()
    {
        WriteToml("""
            [qBit]
            Host = "192.168.1.100"
            Port = 8090

            [qBit.CategorySeeding]
            MaxUploadRatio = 2.5
            HitAndRunMode = true
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients.Should().ContainKey("qBit");
        config.TorrentClients["qBit"].Host.Should().Be("192.168.1.100");
        config.TorrentClients["qBit"].Port.Should().Be(8090);
        config.TorrentClients["qBit"].CategorySeeding.MaxUploadRatio.Should().BeApproximately(2.5, 0.001);
        config.TorrentClients["qBit"].CategorySeeding.Protection!.CompletionMode.Should().Be("and"); // legacy true → "and"
    }

    [Fact]
    public void Load_MigratesLegacyStalledDelaySentinels_AndPreservesBackup()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "5.14.5"

            [qBit.CategorySeeding]
            StalledDelay = "-1"

            [[qBit.CategorySeeding.Categories]]
            Name = "movies"
            StalledDelay = "0m"

            [Radarr-Movies.Torrent]
            StalledDelay = 0
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients["qBit"].CategorySeeding.StalledDelay.Should().Be(0);
        config.TorrentClients["qBit"].CategorySeeding.Categories.Should().ContainSingle()
            .Which.StalledDelay.Should().Be(-1);
        config.ArrInstances["Radarr-Movies"].Torrent.StalledDelay.Should().Be(-1);
        File.Exists(_tempFilePath + ".bak").Should().BeTrue();
        File.ReadAllText(_tempFilePath).Should().Contain($"ConfigVersion = \"{ConfigurationLoader.ExpectedConfigVersion}\"");
    }

    [Fact]
    public void Load_DoesNotRemigrateQbitrr5146Config()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "5.14.6"

            [Radarr-Movies.Torrent]
            StalledDelay = -1
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances["Radarr-Movies"].Torrent.StalledDelay.Should().Be(-1);
    }

    [Fact]
    public void Load_MigratesTorrentarrLegacyDisabledStalledDelay()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "6.14.6"

            [Radarr-Movies.Torrent]
            StalledDelay = 0
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances["Radarr-Movies"].Torrent.StalledDelay.Should().Be(-1);
    }

    [Fact]
    public void Load_MigratesVersionlessDisabledStalledDelay()
    {
        WriteToml("""
            [qBit.CategorySeeding]
            StalledDelay = 0
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients["qBit"].CategorySeeding.StalledDelay.Should().Be(-1);
    }

    [Fact]
    public void Load_MigratesBothSentinelsExactlyOnce()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "5.14.5"

            [Radarr-Movies.Torrent]
            StalledDelay = -1
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        loader.Load().ArrInstances["Radarr-Movies"].Torrent.StalledDelay.Should().Be(0);
        loader.Load().ArrInstances["Radarr-Movies"].Torrent.StalledDelay.Should().Be(0);
    }

    [Fact]
    public void LoadAndSave_PreservesPerCategorySeedingOverrides()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "6.14.6"

            [qBit]
            MatchSubcategories = true

            [qBit.CategorySeeding]
            MaxUploadRatio = 1.0

            [[qBit.CategorySeeding.Categories]]
            Name = "movies"
            MaxUploadRatio = 3.5
            MaxSeedingTime = "2h"
            HitAndRunMode = "or"
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        var category = config.TorrentClients["qBit"].CategorySeeding.Categories.Should().ContainSingle().Subject;
        category.Name.Should().Be("movies");
        category.MaxUploadRatio.Should().Be(3.5);
        category.MaxSeedingTime.Should().Be(7200);
        category.Protection!.CompletionMode.Should().Be("or");

        loader.SaveConfig(config);
        var reloaded = loader.Load().TorrentClients["qBit"].CategorySeeding.Categories.Should().ContainSingle().Subject;
        reloaded.Should().BeEquivalentTo(category);
    }

    [Fact]
    public void SaveConfig_RoundTripsRatiosAndStringsWithCommaDecimalCulture()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "6.14.6"

            [qBit]
            Password = 'a"b\c'

            [qBit.CategorySeeding]
            MinSeedRatio = 1.5

            [[qBit.CategorySeeding.Categories]]
            Name = "movies"
            MaxUploadRatio = 3.5
            MinSeedRatio = 1.25
            HitAndRunPartialSeedRatio = 0.75

            [Radarr-Movies.Torrent]
            MaximumDeletablePercentage = 0.85
            FileNameExclusionRegex = ['\.mkv', "director's cut"]

            [Radarr-Movies.Torrent.SeedingMode]
            MaxUploadRatio = 2.75
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            loader.SaveConfig(config);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        var saved = File.ReadAllText(_tempFilePath);
        saved.Should().Contain("MaxUploadRatio = 3.5");
        saved.Should().Contain("MinimumRatio = 1.25");
        saved.Should().NotContain("HitAndRunPartialSeedRatio");
        var loaded = loader.Load();
        loaded.TorrentClients["qBit"].Password.Should().Be("a\"b\\c");
        loaded.TorrentClients["qBit"].CategorySeeding.Protection!.MinimumRatio.Should().Be(1.5);
        loaded.TorrentClients["qBit"].CategorySeeding.Categories.Should().ContainSingle();
        var torrent = loaded.ArrInstances["Radarr-Movies"].Torrent;
        torrent.MaximumDeletablePercentage.Should().Be(0.85);
        torrent.SeedingMode!.MaxUploadRatio.Should().Be(2.75);
        torrent.FileNameExclusionRegex.Should().Equal(@"\.mkv", "director's cut");
        saved.Should().Contain(@"'\.mkv'");
    }

    [Fact]
    public void Load_ParsesMultipleArrInstances()
    {
        WriteToml("""
            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "radarr-key"
            Category = "radarr"

            [Sonarr-TV]
            URI = "http://sonarr:8989"
            APIKey = "sonarr-key"
            Category = "sonarr"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances.Should().ContainKey("Radarr-Movies");
        config.ArrInstances.Should().ContainKey("Sonarr-TV");

        config.ArrInstances["Radarr-Movies"].URI.Should().Be("http://radarr:7878");
        config.ArrInstances["Radarr-Movies"].APIKey.Should().Be("radarr-key");
        config.ArrInstances["Radarr-Movies"].Type.Should().Be("radarr");

        config.ArrInstances["Sonarr-TV"].URI.Should().Be("http://sonarr:8989");
        config.ArrInstances["Sonarr-TV"].Type.Should().Be("sonarr");
    }

    [Fact]
    public void Load_ParsesAdditionalQbitInstance_qBitDash()
    {
        WriteToml("""
            [qBit-backup]
            Host = "192.168.1.200"
            Port = 8091
            UserName = "admin"
            Password = "secret"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients.Should().ContainKey("qBit-backup");
        config.TorrentClients["qBit-backup"].Host.Should().Be("192.168.1.200");
        config.TorrentClients["qBit-backup"].Port.Should().Be(8091);
    }

    [Fact]
    public void Load_ReturnsSectionDefaults_WhenSectionMissing()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        // WebUI defaults when [WebUI] omitted
        config.WebUI.Port.Should().Be(6969);
        config.WebUI.Theme.Should().Be("System");
        config.WebUI.LiveArr.Should().BeTrue();
    }

    [Fact]
    public void Load_Throws_WhenFileDoesNotExist()
    {
        var nonExistent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString() + ".toml");

        var act = () => new ConfigurationLoader(nonExistent).Load();

        act.Should().Throw<FileNotFoundException>();
    }

    [Fact]
    public void GetDefaultConfigPath_ReturnsNonNullString()
    {
        var path = ConfigurationLoader.GetDefaultConfigPath();
        path.Should().NotBeNull();
        path.Should().NotBeEmpty();
    }

    // --- Migration 3: Process Restart Settings ---

    [Fact]
    public void Load_Migration3_AddsProcessRestartDefaults_WhenMissing()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "0.0.2"
            LoopSleepTimer = 5
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.Settings.AutoRestartProcesses.Should().BeTrue();
        config.Settings.MaxProcessRestarts.Should().Be(5);
        config.Settings.ProcessRestartWindow.Should().Be(300);
        config.Settings.ProcessRestartDelay.Should().Be(5);
    }

    [Fact]
    public void Load_Migration3_PreservesExistingRestartSettings()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "0.0.2"
            AutoRestartProcesses = false
            MaxProcessRestarts = 10
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.Settings.AutoRestartProcesses.Should().BeFalse();
        config.Settings.MaxProcessRestarts.Should().Be(10);
    }

    // --- Migration 4: qBit Category Settings ---

    [Fact]
    public void Load_Migration4_AddsCategorySeedingDefaults_WhenMissing()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "0.0.3"

            [qBit]
            Host = "localhost"
            Port = 8080
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients["qBit"].ManagedCategories.Should().NotBeNull();
        config.TorrentClients["qBit"].CategorySeeding.Should().NotBeNull();
        config.TorrentClients["qBit"].CategorySeeding.Protection!.Enabled.Should().BeFalse();
        config.TorrentClients["qBit"].CategorySeeding.Protection!.MinimumRatio.Should().Be(1.0);
    }

    [Fact]
    public void Load_Migration4_AddsCategorySeedingToAllInstances()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "0.0.3"

            [qBit]
            Host = "localhost"

            [qBit-seedbox]
            Host = "seedbox.example.com"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients["qBit"].CategorySeeding.Should().NotBeNull();
        config.TorrentClients["qBit-seedbox"].CategorySeeding.Should().NotBeNull();
    }

    // --- Migration 5: HnR Settings Promotion ---

    [Fact]
    public void Load_Migration5_RemovesHnrFromSeedingMode()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "0.0.4"

            [qBit]
            Host = "localhost"

            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"

            [Radarr-Movies.Torrent.SeedingMode]
            MaxUploadRatio = 2.0
            HitAndRunMode = "and"
            MinSeedRatio = 1.5
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        // SeedingMode should exist but HnR fields should be gone (they were removed from raw TOML)
        // The C# parser will use defaults since the fields were removed
        var seedingMode = config.ArrInstances["Radarr-Movies"].Torrent.SeedingMode;
        seedingMode.Should().NotBeNull();
        seedingMode!.MaxUploadRatio.Should().Be(2.0); // Non-HnR field preserved
    }

    [Fact]
    public void Load_Migration5_PromotesArrTrackersToQBit()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "0.0.4"

            [qBit]
            Host = "localhost"

            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"

            [[Radarr-Movies.Torrent.Trackers]]
            URI = "https://tracker1.example.com/announce"
            MaxUploadRatio = 3.0
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        // Historical promotion supplies a shared rule scoped to qBit.
        config.Trackers.Should().NotBeEmpty();
        config.Trackers.Should().Contain(t => t.Uri == "https://tracker1.example.com/announce" && t.ClientIds!.Contains("qBit"));
    }

    // --- Migration 6: HitAndRunClearMode Consolidation ---

    [Fact]
    public void Load_Migration6_ConsolidatesHitAndRunClearMode()
    {
        WriteToml("""
            [qBit]
            Host = "localhost"

            [qBit.CategorySeeding]
            HitAndRunMode = true
            HitAndRunClearMode = "or"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        // HitAndRunClearMode should take priority and be consolidated into HitAndRunMode
        config.TorrentClients["qBit"].CategorySeeding.Protection!.CompletionMode.Should().Be("or");
    }

    [Fact]
    public void Load_Migration6_BoolHitAndRunMode_WithoutClearMode_BecomesAnd()
    {
        WriteToml("""
            [qBit]
            Host = "localhost"

            [qBit.CategorySeeding]
            HitAndRunMode = true
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients["qBit"].CategorySeeding.Protection!.CompletionMode.Should().Be("and");
    }

    [Fact]
    public void Load_Migration6_BoolFalseHitAndRunMode_BecomesDisabled()
    {
        WriteToml("""
            [qBit]
            Host = "localhost"

            [qBit.CategorySeeding]
            HitAndRunMode = false
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients["qBit"].CategorySeeding.Protection!.Enabled.Should().BeFalse();
    }

    [Fact]
    public void Load_Migration6_ClearModeOnTrackers()
    {
        WriteToml("""
            [qBit]
            Host = "localhost"

            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"

            [[Radarr-Movies.Torrent.Trackers]]
            URI = "https://tracker.example.com/announce"
            HitAndRunMode = true
            HitAndRunClearMode = "and"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.Trackers.Single(t => t.ArrInstances != null).Protection!.CompletionMode.Should().Be("and");
    }

    // --- ValidateAndFillConfig ---

    [Fact]
    public void Load_ValidateAndFill_FillsMissingSettingsDefaults()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 10
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        // Missing fields should be filled with defaults
        config.Settings.ConsoleLevel.Should().Be("INFO");
        config.Settings.FailedCategory.Should().Be("failed");
        config.Settings.RecheckCategory.Should().Be("recheck");
        config.Settings.Tagless.Should().BeFalse();
        config.GetAllTorrentClients().Values.Should().OnlyContain(c => c.FreeSpace.Count == 0);
        config.Settings.FFprobeAutoUpdate.Should().BeTrue();
    }

    [Fact]
    public void Load_ValidateAndFill_FillsMissingWebUIDefaults()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.WebUI.Host.Should().Be("0.0.0.0");
        config.WebUI.Port.Should().Be(6969);
        config.WebUI.Theme.Should().Be("System");
        config.WebUI.ViewDensity.Should().Be("Comfortable");
        config.WebUI.LiveArr.Should().BeTrue();
        // Filled WebUI auth defaults must match GenerateDefaultConfig / qBitrr: auth on, local login opt-in.
        config.WebUI.AuthDisabled.Should().BeFalse();
        config.WebUI.LocalAuthEnabled.Should().BeFalse();
        config.WebUI.OIDCEnabled.Should().BeFalse();
    }

    [Fact]
    public void Load_ValidateAndFill_NormalizesThemeCasing()
    {
        WriteToml("""
            [WebUI]
            Theme = "dark"
            ViewDensity = "compact"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.WebUI.Theme.Should().Be("Dark");
        config.WebUI.ViewDensity.Should().Be("Compact");
    }

    [Fact]
    public void Load_ValidateAndFill_NormalizesLightTheme()
    {
        WriteToml("""
            [WebUI]
            Theme = "LIGHT"
            ViewDensity = "COMFORTABLE"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.WebUI.Theme.Should().Be("Light");
        config.WebUI.ViewDensity.Should().Be("Comfortable");
    }

    [Fact]
    public void Load_ValidateAndFill_NormalizesSystemAndMidnightThemes()
    {
        WriteToml("""
            [WebUI]
            Theme = "system"
            """);

        new ConfigurationLoader(_tempFilePath).Load().WebUI.Theme.Should().Be("System");

        WriteToml("""
            [WebUI]
            Theme = "MIDNIGHT"
            """);

        new ConfigurationLoader(_tempFilePath).Load().WebUI.Theme.Should().Be("Midnight");
    }

    [Fact]
    public void Load_ValidateAndFill_FillsQBitDefaults()
    {
        WriteToml("""
            [qBit]
            Host = "myhost"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients["qBit"].Host.Should().Be("myhost");
        config.TorrentClients["qBit"].Port.Should().Be(8080); // Default filled
        config.TorrentClients["qBit"].Disabled.Should().BeFalse();
    }

    [Fact]
    public void Load_ValidateAndFill_FillsEntrySearchDefaults()
    {
        WriteToml("""
            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"

            [Radarr-Movies.EntrySearch]
            SearchMissing = true
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances["Radarr-Movies"].Search.ForceResetTempProfiles.Should().BeFalse();
        config.ArrInstances["Radarr-Movies"].Search.ProfileSwitchRetryAttempts.Should().Be(3);
        config.ArrInstances["Radarr-Movies"].Search.TempProfileResetTimeoutMinutes.Should().Be(0);
    }

    [Fact]
    public void Load_AcceptsPascalCaseImportMode()
    {
        WriteToml("""
            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"
            ImportMode = "Copy"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances["Radarr-Movies"].ImportMode.Should().Be("Copy");
    }

    [Fact]
    public void Load_AcceptsCamelCaseImportMode()
    {
        WriteToml("""
            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"
            importMode = "Move"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances["Radarr-Movies"].ImportMode.Should().Be("Move");
    }

    [Fact]
    public void Load_AbsentImportMode_LeavesNull()
    {
        WriteToml("""
            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances["Radarr-Movies"].ImportMode.Should().BeNull();
    }

    [Fact]
    public void SaveConfig_OmitsImportMode_WhenNull()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        config.ArrInstances["Radarr-Movies"].ImportMode.Should().BeNull();
        loader.SaveConfig(config);

        var content = File.ReadAllText(_tempFilePath);
        content.Should().NotContain("importMode", "absent per-Arr importMode must stay omitted so Settings.ImportMode still applies");
        content.Should().NotContain("ImportMode");
    }

    [Fact]
    public void SaveConfig_WritesImportMode_WhenSet()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"
            importMode = "Copy"
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        loader.SaveConfig(config);

        var content = File.ReadAllText(_tempFilePath);
        content.Should().Contain("importMode = \"Copy\"");
    }

    [Fact]
    public void Load_SkipsMigrations_WhenVersionIsCurrent()
    {
        WriteToml($"""
            [Settings]
            ConfigVersion = "{ConfigurationLoader.ExpectedConfigVersion}"
            LoopSleepTimer = 5
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        // Should load fine without errors even when version is current
        config.Settings.LoopSleepTimer.Should().Be(5);
    }

    [Fact]
    public void Load_BumpsConfigVersionOnDisk_WhenOlderVersionAndNoOtherMigrationChanges()
    {
        // Schema-complete config at 6.0.0: no ValidateAndFill/migration mutations except ConfigVersion bump.
        WriteToml("""
            [Settings]
            ConfigVersion = "6.0.0"
            ConsoleLevel = "INFO"
            Logging = true
            CompletedDownloadFolder = ""
            FreeSpace = "-1"
            FreeSpaceFolder = ""
            AutoPauseResume = true
            NoInternetSleepTimer = 15
            LoopSleepTimer = 5
            SearchLoopDelay = -1
            FailedCategory = "failed"
            RecheckCategory = "recheck"
            Tagless = false
            IgnoreTorrentsYoungerThan = 180
            FFprobeAutoUpdate = true
            AutoUpdateEnabled = false
            AutoUpdateCron = "0 3 * * 0"
            AutoRestartProcesses = true
            MaxProcessRestarts = 5
            ProcessRestartWindow = 300
            ProcessRestartDelay = 5
            PingURLS = ["one.one.one.one", "dns.google.com"]

            [WebUI]
            Host = "0.0.0.0"
            Port = 6969
            Token = ""
            AuthDisabled = false
            LocalAuthEnabled = true
            OIDCEnabled = false
            BehindHttpsProxy = false
            Username = ""
            PasswordHash = ""
            LiveArr = true
            Theme = "Dark"
            ViewDensity = "Comfortable"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.Settings.ConfigVersion.Should().Be(ConfigurationLoader.ExpectedConfigVersion);
        var onDisk = File.ReadAllText(_tempFilePath);
        onDisk.Should().Contain($"ConfigVersion = \"{ConfigurationLoader.ExpectedConfigVersion}\"");
    }

    // --- WebUI Migration (Migration 1) ---

    [Fact]
    public void Load_Migration1_MovesHostPortTokenFromSettingsToWebUI()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "0.0.1"
            Host = "127.0.0.1"
            Port = 7070
            Token = "my-secret"
            LoopSleepTimer = 5
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.WebUI.Host.Should().Be("127.0.0.1");
        config.WebUI.Port.Should().Be(7070);
        config.WebUI.Token.Should().Be("my-secret");
    }

    // --- Quality Profile Mappings Migration (Migration 2) ---

    [Fact]
    public void Load_Migration2_ConvertsListsToMappings()
    {
        WriteToml("""
            [Settings]
            ConfigVersion = "0.0.1"

            [Radarr-Movies]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "radarr"

            [Radarr-Movies.EntrySearch]
            MainQualityProfile = ["HD-1080p", "Ultra-HD"]
            TempQualityProfile = ["Any", "HD-720p"]
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances["Radarr-Movies"].Search.QualityProfileMappings
            .Should().ContainKey("HD-1080p")
            .WhoseValue.Should().Be("Any");
        config.ArrInstances["Radarr-Movies"].Search.QualityProfileMappings
            .Should().ContainKey("Ultra-HD")
            .WhoseValue.Should().Be("HD-720p");
    }

    [Fact]
    public void Load_Migration2_PreservesCanonicalMappingsAndAddsOnlyLegacyNames()
    {
        WriteToml("""
            [Radarr-Movies.EntrySearch]
            MainQualityProfile = ["Main", "SECOND", "unmapped", "unmapped"]
            TempQualityProfile = ["old", "old-second", "new", "new"]
            QualityProfileMappings = { Main = "current", Second = "second-current" }
            """);
        var loader = new ConfigurationLoader(_tempFilePath);
        var expected = new Dictionary<string, string> { ["Main"] = "current", ["Second"] = "second-current", ["unmapped"] = "new" };
        loader.Load().ArrInstances["Radarr-Movies"].Search.QualityProfileMappings.Should().BeEquivalentTo(expected);
        var persisted = File.ReadAllText(_tempFilePath);
        persisted.Should().NotContain("MainQualityProfile").And.NotContain("TempQualityProfile");
        loader.Load().ArrInstances["Radarr-Movies"].Search.QualityProfileMappings.Should().BeEquivalentTo(expected);
        File.ReadAllText(_tempFilePath).Should().Be(persisted);
    }

    [Theory]
    [InlineData("[\"Main\", \"Other\"]", "[\"only-one\"]", false)]
    [InlineData("[\"Main\", \"Main\", \"Other\"]", "[\"first\", \"second\", \"valid\"]", true)]
    [InlineData("[\"Main\", \"main\", \"Other\"]", "[\"first\", \"first\", \"valid\"]", true)]
    [InlineData("[\"Main\", \"Other\"]", "[\"\", \"valid\"]", true)]
    public void Load_Migration2_RetainsUnresolvedPairsAndNeverGuesses(string mains, string temps, bool validOther)
    {
        WriteToml($$"""
            [Radarr-Movies.EntrySearch]
            MainQualityProfile = {{mains}}
            TempQualityProfile = {{temps}}
            QualityProfileMappings = { Explicit = "current" }
            """);
        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        var search = config.ArrInstances["Radarr-Movies"].Search;
        search.QualityProfileMappings.Should().NotContainKey("Main").And.NotContainKey("main").And.ContainKey("Explicit");
        search.QualityProfileMappings.ContainsKey("Other").Should().Be(validOther);
        var first = File.ReadAllText(_tempFilePath);
        first.Should().Contain("MainQualityProfile").And.Contain("TempQualityProfile");
        loader.Load();
        File.ReadAllText(_tempFilePath).Should().Be(first);
        loader.SaveConfig(config);
        var reloaded = loader.Load().ArrInstances["Radarr-Movies"].Search;
        reloaded.MainQualityProfile.Should().Equal(search.MainQualityProfile);
        reloaded.TempQualityProfile.Should().Equal(search.TempQualityProfile);
        reloaded.QualityProfileMappings.Should().BeEquivalentTo(search.QualityProfileMappings);
    }

    [Fact]
    public void Load_Migration2_RejectsMalformedListWithoutRewriting()
    {
        var original = "[Radarr-Movies.EntrySearch]\nMainQualityProfile = [1]\nTempQualityProfile = [\"temp\"]\n";
        WriteToml(original);
        var load = () => new ConfigurationLoader(_tempFilePath).Load();
        load.Should().Throw<InvalidDataException>().WithMessage("*Invalid legacy quality profile list*");
        File.ReadAllText(_tempFilePath).Should().Be(original);
    }

    [Fact]
    public void Load_WebUI_ParsesAuthBooleans()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [WebUI]
            AuthDisabled = false
            LocalAuthEnabled = true
            OIDCEnabled = true
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.WebUI.AuthDisabled.Should().BeFalse();
        config.WebUI.LocalAuthEnabled.Should().BeTrue();
        config.WebUI.OIDCEnabled.Should().BeTrue();
    }

    [Fact]
    public void Load_ParsesTrackerSortTorrentsFlag()
    {
        WriteToml("""
            [qBit]
            Host = "localhost"

            [[qBit.Trackers]]
            URI = "https://tracker.example.com/announce"
            Priority = 10
            SortTorrents = true
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.Trackers.Should().ContainSingle();
        config.Trackers[0].SortTorrents.Should().BeTrue();
        config.Trackers[0].Priority.Should().Be(10);
    }

    [Theory]
    [InlineData("Disabled", true, false, false)]
    [InlineData("TokenOnly", false, false, false)]
    [InlineData("Local", false, true, false)]
    [InlineData("OIDC", false, false, true)]
    public void Load_WebUI_MigratesAuthMode_ToBooleans(string authMode, bool expectAuthDisabled, bool expectLocalEnabled, bool expectOidcEnabled)
    {
        WriteToml($"""
            [Settings]
            LoopSleepTimer = 5

            [WebUI]
            AuthMode = "{authMode}"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.WebUI.AuthDisabled.Should().Be(expectAuthDisabled);
        config.WebUI.LocalAuthEnabled.Should().Be(expectLocalEnabled);
        config.WebUI.OIDCEnabled.Should().Be(expectOidcEnabled);
        var migrated = File.ReadAllText(_tempFilePath);
        migrated.Should().NotContain("AuthMode");
        new ConfigurationLoader(_tempFilePath).Load();
        File.ReadAllText(_tempFilePath).Should().Be(migrated);
    }

    [Fact]
    public void Load_WebUI_MigratesObsoleteKeysWithoutOverwritingCanonicalAuth()
    {
        WriteToml("""
            [Settings]
            Host = "old-host"
            Port = 1234
            Token = "old-token"

            [WebUI]
            Host = "127.0.0.1"
            Port = 6969
            Token = "current-token"
            AuthMode = "Disabled"
            OIDCEnabled = true
            PasswordHash = "old-hash"
            SecureCookies = true
            BehindHttpsProxy = false
            """);
        var web = new ConfigurationLoader(_tempFilePath).Load().WebUI;
        web.AuthDisabled.Should().BeFalse();
        web.LocalAuthEnabled.Should().BeFalse();
        web.OIDCEnabled.Should().BeTrue();
        web.BehindHttpsProxy.Should().BeFalse();
        web.Host.Should().Be("127.0.0.1");
        web.Port.Should().Be(6969);
        web.Token.Should().Be("current-token");
        File.ReadAllText(_tempFilePath).Should().NotContain("AuthMode").And.NotContain("SecureCookies")
            .And.NotContain("old-host").And.NotContain("old-token");
    }

    [Fact]
    public void Load_WebUI_RejectsUnknownLegacyAuthModeWithoutRewriting()
    {
        WriteToml("""
            [Settings]
            [WebUI]
            AuthMode = "typo"
            """);
        var original = File.ReadAllText(_tempFilePath);
        var act = () => new ConfigurationLoader(_tempFilePath).Load();
        act.Should().Throw<FormatException>();
        File.ReadAllText(_tempFilePath).Should().Be(original);
    }

    [Fact]
    public void SaveConfig_PreservesQBitTrackers()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [qBit]
            Host = "localhost"

            [[qBit.Trackers]]
            URI = "https://tracker.example.com/announce"
            Priority = 10
            SortTorrents = true
            HitAndRunMode = "and"
            MinSeedRatio = 2.0
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        config.Settings.LoopSleepTimer = 10;
        loader.SaveConfig(config);

        var reloaded = new ConfigurationLoader(_tempFilePath).Load();
        reloaded.Trackers.Should().ContainSingle();
        reloaded.Trackers[0].Uri.Should().Be("https://tracker.example.com/announce");
        reloaded.Trackers[0].SortTorrents.Should().BeTrue();
        reloaded.Trackers[0].Priority.Should().Be(10);
        reloaded.Trackers[0].Protection!.CompletionMode.Should().Be("and");
        reloaded.Trackers[0].Protection!.MinimumRatio.Should().Be(2.0);
        reloaded.Settings.LoopSleepTimer.Should().Be(10);
    }

    [Fact]
    public void SaveConfig_WritesTrackerMinSeedingTimeDays()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [qBit]
            Host = "localhost"

            [[qBit.Trackers]]
            URI = "https://tracker.example.com/announce"
            MinSeedingTime = 2
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        loader.SaveConfig(config);

        var content = File.ReadAllText(_tempFilePath);
        content.Should().Contain("MinimumSeedHours = 48");
        new ConfigurationLoader(_tempFilePath).Load()
            .Trackers[0].Protection!.MinimumSeedHours.Should().Be(48);
    }

    [Fact]
    public void SaveConfig_PreservesChangeMeQBitPlaceholderSection()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [qBit]
            Host = "localhost"
            Port = 8080

            [qBit-seedbox]
            Host = "CHANGE_ME"
            Port = 8080
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        config.Settings.LoopSleepTimer = 10;
        loader.SaveConfig(config);

        var reloaded = new ConfigurationLoader(_tempFilePath).Load();
        reloaded.TorrentClients.Should().ContainKey("qBit-seedbox");
        reloaded.TorrentClients["qBit-seedbox"].Host.Should().Be("CHANGE_ME");
        reloaded.Settings.LoopSleepTimer.Should().Be(10);
    }

    [Fact]
    public void Save_WebUI_WritesAuthBooleans()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [WebUI]
            AuthDisabled = false
            LocalAuthEnabled = true
            OIDCEnabled = false
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        config.WebUI.OIDCEnabled = true;
        loader.SaveConfig(config);

        var content = File.ReadAllText(_tempFilePath);
        content.Should().Contain("AuthDisabled = false");
        content.Should().Contain("LocalAuthEnabled = true");
        content.Should().Contain("OIDCEnabled = true");
    }

    [Fact]
    public void RawDefaultGenerationAndTokenBootstrapNeverPersistEnvironmentValues()
    {
        var variables = new Dictionary<string, string>
        {
            ["TORRENTARR_SETTINGS_LOGGING"] = "false",
            ["TORRENTARR_SETTINGS_FREE_SPACE_FOLDER"] = Path.Combine(Path.GetTempPath(), "private-runtime-folder"),
            ["TORRENTARR_CLIENT_QBIT_HOST"] = "env-only.example",
            ["TORRENTARR_CLIENT_QBIT_PASSWORD"] = "env-only-secret",
            ["TORRENTARR_CLIENT_QBIT_DISABLED"] = "true",
            ["TORRENTARR_CLIENT_QBIT_AUTO_RESUME"] = "false"
        };
        var prior = variables.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (key, value) in variables) Environment.SetEnvironmentVariable(key, value);
            File.Delete(_tempFilePath);
            var loader = new ConfigurationLoader(_tempFilePath);
            var (loaded, created) = loader.LoadOrCreate();
            created.Should().BeTrue();
            loaded.Settings.Logging.Should().BeFalse();
            loaded.TorrentClients.Should().BeEmpty(); // Named overrides never create an implicit client.
            File.ReadAllText(_tempFilePath).Should().Contain("Logging = true").And.NotContain("env-only").And.NotContain("private-runtime-folder");
            loader.PersistGeneratedApiToken("fixture-api-token").Should().Be("fixture-api-token");
            File.ReadAllText(_tempFilePath).Should().Contain("fixture-api-token").And.Contain("Logging = true").And.NotContain("env-only");
            loader.SaveDefaultConfig(); // Same raw generation path as --gen-config.
            File.ReadAllText(_tempFilePath).Should().Contain("Logging = true").And.NotContain("fixture-api-token").And.NotContain("env-only");
            loader.Load().Settings.Logging.Should().BeFalse();
        }
        finally
        {
            foreach (var (key, value) in prior) Environment.SetEnvironmentVariable(key, value);
            File.Delete(_tempFilePath + ".bak");
        }
    }

    [Fact]
    public void GenerateDefaultConfig_ReturnsAuthEnabledForNewInstalls()
    {
        var config = ConfigurationLoader.GenerateDefaultConfig();

        config.WebUI.AuthDisabled.Should().BeFalse("new installs get auth enabled by default");
        config.WebUI.LocalAuthEnabled.Should().BeFalse("qBitrr LocalAuthEnabled defaults to false");
    }

    [Fact]
    public void Load_OmittedLocalAuthEnabled_KeepsLocalLoginWhenPasswordHashSet()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [WebUI]
            AuthDisabled = false
            Username = "admin"
            PasswordHash = "$2a$11$abcdefghijklmnopqrstuuABCDEFGHIJKLMNOPQRSTUV"
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();

        config.WebUI.LocalAuthEnabled.Should().BeTrue();
        File.ReadAllText(_tempFilePath).Should().Contain("LocalAuthEnabled = true");
    }

    [Fact]
    public void Load_OmittedLocalAuthEnabled_StaysFalseWithoutPasswordHash()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [WebUI]
            AuthDisabled = false
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();
        config.WebUI.LocalAuthEnabled.Should().BeFalse();
    }

    [Fact]
    public void Load_AuthModeTokenOnly_KeepsLocalAuthDisabledWhenPasswordHashSet()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [WebUI]
            AuthMode = "TokenOnly"
            PasswordHash = "$2a$11$abcdefghijklmnopqrstuuABCDEFGHIJKLMNOPQRSTUV"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();
        config.WebUI.AuthDisabled.Should().BeFalse();
        config.WebUI.LocalAuthEnabled.Should().BeFalse();
    }

    [Fact]
    public void SaveConfig_DoesNotWriteObsoleteGroupSonarrOrGroupLidarr()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [WebUI]
            LiveArr = true
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        loader.SaveConfig(config);

        var content = File.ReadAllText(_tempFilePath);
        content.Should().NotContain("GroupSonarr");
        content.Should().NotContain("GroupLidarr");
    }

    [Fact]
    public void Load_Migration1_RenamesSecureCookies_ToBehindHttpsProxy()
    {
        WriteToml($"""
            [Settings]
            ConfigVersion = "{ConfigurationLoader.ExpectedConfigVersion}"

            [WebUI]
            SecureCookies = true
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.WebUI.BehindHttpsProxy.Should().BeTrue();
    }

    [Fact]
    public void Load_Migration_RemovesObsoleteGroupSonarrAndGroupLidarr()
    {
        WriteToml($"""
            [Settings]
            ConfigVersion = "{ConfigurationLoader.ExpectedConfigVersion}"

            [WebUI]
            Host = "0.0.0.0"
            GroupSonarr = true
            GroupLidarr = false
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        var onDisk = File.ReadAllText(_tempFilePath);
        onDisk.Should().NotContain("GroupSonarr");
        onDisk.Should().NotContain("GroupLidarr");
        config.WebUI.LiveArr.Should().BeTrue();
    }

    [Fact]
    public void LoadAndSave_PreserveConfigFromNewerBuild()
    {
        const string original = """
            [Settings]
            ConfigVersion = "99.0.0-1"

            [WebUI]
            Port = 6969

            [FutureSection]
            FutureValue = "keep this"
            """;
        WriteToml(original);

        var loader = new ConfigurationLoader(_tempFilePath);
        var loaded = loader.LoadOrCreate().Config;
        loaded.Settings.ConfigVersion.Should().Be("99.0.0-1");
        ConfigurationLoader.ValidateConfigVersion(loaded).IsValid.Should().BeFalse();
        File.ReadAllText(_tempFilePath).Should().Be(original);
        File.Exists(_tempFilePath + ".bak").Should().BeFalse();

        var save = () => loader.SaveConfig(new TorrentarrConfig());
        save.Should().Throw<InvalidOperationException>().WithMessage("*newer Torrentarr build*");
        File.ReadAllText(_tempFilePath).Should().Be(original);
    }

    [Fact]
    public void Load_AcceptsQbitrrEnvironmentVariableAliases()
    {
        var previous = Environment.GetEnvironmentVariable("QBITRR_SETTINGS_FREE_SPACE");
        try
        {
            Environment.SetEnvironmentVariable("QBITRR_SETTINGS_FREE_SPACE", "42G");

            WriteToml($"""
                [Settings]
                FreeSpace = "10G"
                FreeSpaceFolder = '{Path.GetTempPath().Replace('\\', '/')}'
                [qBit]
                Host = "localhost"
                """);

            var config = new ConfigurationLoader(_tempFilePath).Load();
            config.TorrentClients["qBit"].FreeSpace.Single().Limit.Should().Be("42G");
        }
        finally
        {
            Environment.SetEnvironmentVariable("QBITRR_SETTINGS_FREE_SPACE", previous);
        }
    }

    [Fact]
    public void Load_EmptyTorrentarrEnvBlocksQbitrrAlias()
    {
        var prevPrimary = Environment.GetEnvironmentVariable("TORRENTARR_SETTINGS_FREE_SPACE");
        var prevAlias = Environment.GetEnvironmentVariable("QBITRR_SETTINGS_FREE_SPACE");
        try
        {
            Environment.SetEnvironmentVariable("TORRENTARR_SETTINGS_FREE_SPACE", "");
            Environment.SetEnvironmentVariable("QBITRR_SETTINGS_FREE_SPACE", "42G");

            WriteToml($"""
                [Settings]
                FreeSpace = "10G"
                FreeSpaceFolder = '{Path.GetTempPath().Replace('\\', '/')}'
                [qBit]
                Host = "localhost"
                """);

            var config = new ConfigurationLoader(_tempFilePath).Load();
            config.TorrentClients["qBit"].FreeSpace.Single().Limit.Should().Be("10G");
        }
        finally
        {
            if (prevPrimary is null)
                Environment.SetEnvironmentVariable("TORRENTARR_SETTINGS_FREE_SPACE", null);
            else
                Environment.SetEnvironmentVariable("TORRENTARR_SETTINGS_FREE_SPACE", prevPrimary);
            if (prevAlias is null)
                Environment.SetEnvironmentVariable("QBITRR_SETTINGS_FREE_SPACE", null);
            else
                Environment.SetEnvironmentVariable("QBITRR_SETTINGS_FREE_SPACE", prevAlias);
        }
    }

    [Fact]
    public void Load_ParsesReadarrSection_SearchByYearAndAllowlist()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [Readarr-Books]
            URI = "http://localhost:8787"
            APIKey = "readarr-key"
            Category = "readarr-books"

            [Readarr-Books.EntrySearch]
            SearchByYear = true
            SearchMissing = false
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances.Should().ContainKey("Readarr-Books");
        var instance = config.ArrInstances["Readarr-Books"];
        instance.Type.Should().Be("readarr");
        instance.Search.SearchByYear.Should().BeTrue();
        instance.Search.SearchMissing.Should().BeFalse();
        instance.Torrent.FileExtensionAllowlist.Should().Contain(".m4b");
        instance.Torrent.FileExtensionAllowlist.Should().Contain(".epub");
        instance.Search.Ombi.Should().BeNull();
        instance.Search.Overseerr.Should().BeNull();
    }

    [Fact]
    public void SaveConfig_ReadarrOmitsOmbiAndKeepsSearchByYearAndAudiobookExtensions()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [Readarr-Books]
            URI = "http://localhost:8787"
            APIKey = "readarr-key"
            Category = "readarr-books"

            [Readarr-Books.Torrent]
            FileExtensionAllowlist = ['.epub', '.m4b', '.flac', '.!qB', '.parts']

            [Readarr-Books.EntrySearch]
            SearchByYear = true
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        loader.SaveConfig(config);

        var content = File.ReadAllText(_tempFilePath);
        content.Should().Contain("SearchByYear = true");
        content.Should().Contain("'.m4b'");
        content.Should().NotContain("Ombi");
        content.Should().NotContain("Overseerr");

        var reloaded = new ConfigurationLoader(_tempFilePath).Load();
        reloaded.ArrInstances["Readarr-Books"].Torrent.FileExtensionAllowlist.Should().Contain(".m4b");
        reloaded.ArrInstances["Readarr-Books"].Search.SearchByYear.Should().BeTrue();
    }

    [Fact]
    public void Load_MigratesUnmodifiedReadarrEbookAllowlist_LeavesCustomUntouched()
    {
        var ebookOnly = string.Join(", ", ArrSectionHelper.ReadarrEbookOnlyAllowlist.Select(e => $"'{e}'"));
        WriteToml($"""
            [Settings]
            ConfigVersion = "6.12.4"
            LoopSleepTimer = 5

            [Readarr-Books]
            URI = "http://localhost:8787"
            APIKey = "key"
            Category = "readarr-books"

            [Readarr-Books.Torrent]
            FileExtensionAllowlist = [{ebookOnly}]

            [Readarr-Custom]
            URI = "http://localhost:8788"
            APIKey = "key2"
            Category = "readarr-custom"

            [Readarr-Custom.Torrent]
            FileExtensionAllowlist = ['.epub', '.custom']
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances["Readarr-Books"].Torrent.FileExtensionAllowlist.Should()
            .BeEquivalentTo(ArrSectionHelper.ReadarrAllowlist);
        config.ArrInstances["Readarr-Custom"].Torrent.FileExtensionAllowlist.Should()
            .Equal(".epub", ".custom");
    }

    [Theory]
    [InlineData("latest", "latest")]
    [InlineData("stable", "stable")]
    [InlineData("nightly", "nightly")]
    [InlineData("beta", "latest")]
    public void Load_NormalizesAutoUpdateChannel(string raw, string expected)
    {
        WriteToml($"""
            [Settings]
            AutoUpdateChannel = "{raw}"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();
        config.Settings.AutoUpdateChannel.Should().Be(expected);
    }

    [Fact]
    public void NormalizeAutoUpdateChannel_DefaultsMissingToLatest()
    {
        ConfigurationLoader.NormalizeAutoUpdateChannel(null).Should().Be("latest");
        ConfigurationLoader.NormalizeAutoUpdateChannel("").Should().Be("latest");
    }

    [Fact]
    public void Load_ParsesSkipTLSVerify_OnQBitArrOmbiAndOverseerr()
    {
        WriteToml("""
            [qBit]
            Host = "qbittorrent.local"
            SkipTLSVerify = true

            [Radarr-Movies]
            URI = "https://radarr.local"
            APIKey = "k"
            Category = "radarr"
            SkipTLSVerify = true

            [Radarr-Movies.EntrySearch.Ombi]
            SearchOmbiRequests = true
            OmbiURI = "https://ombi.local"
            OmbiAPIKey = "ok"
            SkipTLSVerify = true

            [Radarr-Movies.EntrySearch.Overseerr]
            SearchOverseerrRequests = true
            OverseerrURI = "https://overseerr.local"
            OverseerrAPIKey = "os"
            SkipTLSVerify = true
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.TorrentClients["qBit"].SkipTLSVerify.Should().BeTrue();
        config.ArrInstances["Radarr-Movies"].SkipTLSVerify.Should().BeTrue();
        config.ArrInstances["Radarr-Movies"].Search.Ombi!.SkipTLSVerify.Should().BeTrue();
        config.ArrInstances["Radarr-Movies"].Search.Overseerr!.SkipTLSVerify.Should().BeTrue();
    }

    [Fact]
    public void SaveConfig_RoundTripsSkipTLSVerify()
    {
        WriteToml("""
            [qBit]
            Host = "qbittorrent.local"
            Port = 8080
            UserName = "admin"
            Password = "secret"
            SkipTLSVerify = true

            [Sonarr-TV]
            URI = "https://sonarr.local"
            APIKey = "k"
            Category = "sonarr"
            SkipTLSVerify = true
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();
        loader.SaveConfig(config);
        var roundTrip = loader.Load();

        roundTrip.TorrentClients["qBit"].SkipTLSVerify.Should().BeTrue();
        roundTrip.ArrInstances["Sonarr-TV"].SkipTLSVerify.Should().BeTrue();
        File.ReadAllText(_tempFilePath).Should().Contain("SkipTLSVerify = true");
    }

    [Fact]
    public void Load_ParsesImportMode_CamelCaseAndPascalCase()
    {
        WriteToml("""
            [Radarr]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "movies"
            importMode = "Copy"

            [Sonarr]
            URI = "http://sonarr:8989"
            APIKey = "key"
            Category = "tv"
            ImportMode = "Move"
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();

        config.ArrInstances["Radarr"].ImportMode.Should().Be("Copy");
        config.ArrInstances["Sonarr"].ImportMode.Should().Be("Move");
    }

    [Fact]
    public void Load_ParsesTrackerMinSeedingTimeDays()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [qBit]
            Host = "localhost"

            [[qBit.Trackers]]
            URI = "https://tracker.example.com/announce"
            MinSeedingTimeDays = 4
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();
        config.Trackers[0].Protection!.MinimumSeedHours.Should().Be(96);
    }

    [Fact]
    public void Load_ParsesTrackerMinSeedingTime_LegacyKey()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [qBit]
            Host = "localhost"

            [[qBit.Trackers]]
            URI = "https://tracker.example.com/announce"
            MinSeedingTime = 2
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();
        config.Trackers[0].Protection!.MinimumSeedHours.Should().Be(48);
    }

    [Fact]
    public void Load_CategorySeedingMinSeedTimeSeconds_ConvertsToDays()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [qBit]
            Host = "localhost"

            [qBit.CategorySeeding]
            MinSeedTime = 86400
            """);

        var loader = new ConfigurationLoader(_tempFilePath);
        var config = loader.Load();

        config.TorrentClients["qBit"].CategorySeeding.Protection!.MinimumSeedHours.Should().Be(24);
        File.ReadAllText(_tempFilePath).Should().NotContain("MinSeedingTimeDays = 0");
    }

    [Fact]
    public void Load_ExplicitZeroMinSeedingTimeDays_WinsOverMinSeedTimeAlias()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [qBit]
            Host = "localhost"

            [qBit.CategorySeeding]
            MinSeedingTimeDays = 0
            MinSeedTime = 86400
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();
        config.TorrentClients["qBit"].CategorySeeding.Protection!.MinimumSeedHours.Should().Be(0);
    }

    [Fact]
    public void Load_CategorySeedingMinSeedingTime_IsDays()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [qBit]
            Host = "localhost"

            [qBit.CategorySeeding]
            MinSeedingTime = 3
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();
        config.TorrentClients["qBit"].CategorySeeding.Protection!.MinimumSeedHours.Should().Be(72);
    }

    [Fact]
    public void Load_OverridesSearchOnly_DisablesQbitAndSetsSearchOnly()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [qBit]
            Host = "localhost"
            Disabled = false

            [TorrentClient.canonical]
            Host = "localhost"
            Disabled = false

            [Radarr]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "movies"
            SearchOnly = false
            """);

        var prev = Environment.GetEnvironmentVariable("TORRENTARR_OVERRIDES_SEARCH_ONLY");
        Environment.SetEnvironmentVariable("TORRENTARR_OVERRIDES_SEARCH_ONLY", "true");
        try
        {
            var config = new ConfigurationLoader(_tempFilePath).Load();
            config.ArrInstances["Radarr"].SearchOnly.Should().BeTrue();
            config.TorrentClients["qBit"].Disabled.Should().BeTrue();
            config.TorrentClients["canonical"].Disabled.Should().BeTrue();
            TorrentPolicyHelper.IsEffectiveQBitDisabled(config).Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("TORRENTARR_OVERRIDES_SEARCH_ONLY", prev);
        }
    }

    [Theory]
    [InlineData("TORRENTARR_OVERRIDES_SEARCH_ONLY")]
    [InlineData("QBITRR_OVERRIDES_SEARCH_ONLY")]
    public void SearchOnlyOverrideAlwaysDisablesExplicitlyEnabledClients(string mode)
    {
        WriteToml("""
            [Settings]
            [qBit]
            Host = "localhost"
            Disabled = false
            [TorrentClient.other]
            Host = "localhost"
            Disabled = false
            [Radarr]
            Category = "movies"
            """);
        var names = new[] { "TORRENTARR_OVERRIDES_SEARCH_ONLY", "QBITRR_OVERRIDES_SEARCH_ONLY", "TORRENTARR_CLIENT_QBIT_DISABLED", "TORRENTARR_CLIENT_OTHER_DISABLED" };
        var previous = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
            Environment.SetEnvironmentVariable(mode, "true");
            Environment.SetEnvironmentVariable(names[2], "false");
            Environment.SetEnvironmentVariable(names[3], "false");
            var loader = new ConfigurationLoader(_tempFilePath);
            var config = loader.Load();
            config.TorrentClients.Values.Should().OnlyContain(client => client.Disabled);
            config.ArrInstances["Radarr"].SearchOnly.Should().BeTrue();
            config.WebUI.Theme = "dark";
            loader.SaveConfig(config);
            Environment.SetEnvironmentVariable(mode, null);
            var restored = loader.Load();
            restored.TorrentClients.Values.Should().OnlyContain(client => !client.Disabled);
            restored.ArrInstances["Radarr"].SearchOnly.Should().BeFalse();
        }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }
    }

    [Fact]
    public void BlankPrimarySuppressesGlobalEnvironmentAliasesDuringLoadAndSave()
    {
        WriteToml("""
            [Settings]
            Tagless = false
            [TorrentClient.client]
            Host = "localhost"
            Disabled = false
            [Radarr]
            Category = "movies"
            SearchOnly = false
            """);
        var env = new Dictionary<string, string?>
        {
            ["TORRENTARR_SETTINGS_TAGLESS"] = "",
            ["QBITRR_SETTINGS_TAGLESS"] = "true",
            ["TORRENTARR_OVERRIDES_SEARCH_ONLY"] = "",
            ["QBITRR_OVERRIDES_SEARCH_ONLY"] = "true"
        };
        var previous = env.Keys.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (name, value) in env) Environment.SetEnvironmentVariable(name, value);
            var loader = new ConfigurationLoader(_tempFilePath);
            var config = loader.Load();
            config.Settings.Tagless.Should().BeFalse();
            config.TorrentClients["client"].Disabled.Should().BeFalse();
            config.ArrInstances["Radarr"].SearchOnly.Should().BeFalse();
            config.Settings.Tagless = true;
            config.ArrInstances["Radarr"].SearchOnly = true;
            loader.SaveConfig(config);
            loader.Load().Settings.Tagless.Should().BeTrue();
            loader.Load().ArrInstances["Radarr"].SearchOnly.Should().BeTrue();
        }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }
    }

    [Fact]
    public void GlobalEnvironmentOverridesAreNotPersistedAndArrModesSurviveSaves()
    {
        WriteToml("""
            [Settings]
            ConsoleLevel = "WARNING"
            Logging = false
            Tagless = false
            FailedCategory = "old-failed"
            LoopSleepTimer = 4
            PingURLS = ["old.example"]
            [WebUI]
            UrlBase = "/old"
            [Radarr]
            Category = "movies"
            SearchOnly = true
            ProcessingOnly = false
            [Sonarr]
            Category = "tv"
            SearchOnly = false
            ProcessingOnly = true
            """);
        var env = new Dictionary<string, string?>
        {
            ["TORRENTARR_SETTINGS_CONSOLE_LEVEL"] = "DEBUG",
            ["TORRENTARR_SETTINGS_LOGGING"] = "true",
            ["TORRENTARR_SETTINGS_TAGLESS"] = "true",
            ["TORRENTARR_SETTINGS_FAILED_CATEGORY"] = "temporary-failed",
            ["TORRENTARR_SETTINGS_LOOP_SLEEP_TIMER"] = "12",
            ["TORRENTARR_SETTINGS_PING_URLS"] = "new.example, second.example",
            ["TORRENTARR_WEBUI_URL_BASE"] = "/temporary/",
            ["TORRENTARR_OVERRIDES_SEARCH_ONLY"] = "true",
            ["QBITRR_OVERRIDES_PROCESSING_ONLY"] = "true",
            ["TORRENTARR_OVERRIDES_PROCESSING_ONLY"] = null
        };
        var previous = env.Keys.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (name, value) in env) Environment.SetEnvironmentVariable(name, value);
            var loader = new ConfigurationLoader(_tempFilePath);
            var effective = loader.Load();
            effective.Settings.Tagless.Should().BeTrue();
            effective.Settings.PingURLS.Should().Equal("new.example", "second.example");
            effective.ArrInstances.Values.Should().OnlyContain(arr => arr.SearchOnly && arr.ProcessingOnly);
            ConfigRenameHelper.RenameScopeError(effective, "Radarr", "Radarr-new").Should().Contain("runtime mode environment overrides");
            effective.Settings.Tagless = false;
            var before = File.ReadAllText(_tempFilePath);
            FluentActions.Invoking(() => loader.SaveConfig(effective)).Should().Throw<InvalidDataException>().WithMessage("*Settings.Tagless*environment override*");
            File.ReadAllText(_tempFilePath).Should().Be(before);
            effective.Settings.Tagless = true;
            effective.WebUI.Theme = "dark";
            loader.SaveConfig(effective);
            var savedWithOverride = File.ReadAllText(_tempFilePath);
            foreach (var requested in new[] { false, true })
            {
                effective.ArrInstances["Lidarr"] = new ArrInstanceConfig { Type = "lidarr", Category = "music", SearchOnly = requested, ProcessingOnly = requested };
                FluentActions.Invoking(() => loader.SaveConfig(effective)).Should().Throw<InvalidDataException>().WithMessage("*runtime mode environment overrides*creating*Lidarr*");
                effective.ArrInstances.Remove("Lidarr");
                effective.TorrentClients["new-client"] = new TorrentClientInstanceConfig { Host = "localhost", Disabled = requested };
                FluentActions.Invoking(() => loader.SaveConfig(effective)).Should().Throw<InvalidDataException>().WithMessage("*search-only environment override*creating*new-client*");
                effective.TorrentClients.Remove("new-client");
                File.ReadAllText(_tempFilePath).Should().Be(savedWithOverride);
            }
            foreach (var name in env.Keys) Environment.SetEnvironmentVariable(name, null);
            var restored = loader.Load();
            restored.Settings.ConsoleLevel.Should().Be("WARNING");
            restored.Settings.Logging.Should().BeFalse();
            restored.Settings.Tagless.Should().BeFalse();
            restored.Settings.FailedCategory.Should().Be("old-failed");
            restored.Settings.LoopSleepTimer.Should().Be(4);
            restored.Settings.PingURLS.Should().Equal("old.example");
            restored.WebUI.UrlBase.Should().Be("/old");
            restored.WebUI.Theme.Should().Be("Dark");
            restored.ArrInstances["Radarr"].SearchOnly.Should().BeTrue();
            restored.ArrInstances["Radarr"].ProcessingOnly.Should().BeFalse();
            restored.ArrInstances["Sonarr"].SearchOnly.Should().BeFalse();
            restored.ArrInstances["Sonarr"].ProcessingOnly.Should().BeTrue();
            restored.ArrInstances.Should().NotContainKey("Lidarr");
            restored.TorrentClients.Should().NotContainKey("new-client");
            restored.ArrInstances["Lidarr-enabled"] = new ArrInstanceConfig { Type = "lidarr", Category = "music-enabled", SearchOnly = true, ProcessingOnly = true };
            restored.ArrInstances["Lidarr-disabled"] = new ArrInstanceConfig { Type = "lidarr", Category = "music-disabled", SearchOnly = false, ProcessingOnly = false };
            restored.TorrentClients["client-disabled"] = new TorrentClientInstanceConfig { Host = "localhost", Disabled = true };
            restored.TorrentClients["client-enabled"] = new TorrentClientInstanceConfig { Host = "localhost", Disabled = false };
            loader.SaveConfig(restored);
            var final = loader.Load();
            final.ArrInstances["Radarr"].SearchOnly.Should().BeTrue();
            final.ArrInstances["Sonarr"].ProcessingOnly.Should().BeTrue();
            final.ArrInstances["Lidarr-enabled"].SearchOnly.Should().BeTrue();
            final.ArrInstances["Lidarr-enabled"].ProcessingOnly.Should().BeTrue();
            final.ArrInstances["Lidarr-disabled"].SearchOnly.Should().BeFalse();
            final.ArrInstances["Lidarr-disabled"].ProcessingOnly.Should().BeFalse();
            final.TorrentClients["client-disabled"].Disabled.Should().BeTrue();
            final.TorrentClients["client-enabled"].Disabled.Should().BeFalse();
        }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }
    }

    [Fact]
    public void Load_OverridesProcessingOnly_SetsProcessingOnly()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [Radarr]
            URI = "http://radarr:7878"
            APIKey = "key"
            Category = "movies"
            """);

        var prev = Environment.GetEnvironmentVariable("QBITRR_OVERRIDES_PROCESSING_ONLY");
        Environment.SetEnvironmentVariable("QBITRR_OVERRIDES_PROCESSING_ONLY", "1");
        try
        {
            var config = new ConfigurationLoader(_tempFilePath).Load();
            config.ArrInstances["Radarr"].ProcessingOnly.Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("QBITRR_OVERRIDES_PROCESSING_ONLY", prev);
        }
    }

    [Fact]
    public void Load_ParsesAllowInsecureFlags()
    {
        WriteToml("""
            [Settings]
            LoopSleepTimer = 5

            [WebUI]
            AllowInsecureExposure = true
            AllowInsecureTokenQuery = false
            """);

        var config = new ConfigurationLoader(_tempFilePath).Load();
        config.WebUI.AllowInsecureExposure.Should().BeTrue();
        config.WebUI.AllowInsecureTokenQuery.Should().BeFalse();
        config.WebUI.AllowsInsecureTokenQuery.Should().BeFalse();
    }
    [Fact]
    public void Load_LegacyStorageEnvironmentRemainsRuntimeOnlyAfterMigration()
    {
        var previousLimit = Environment.GetEnvironmentVariable("TORRENTARR_SETTINGS_FREE_SPACE");
        var previousRoot = Environment.GetEnvironmentVariable("TORRENTARR_SETTINGS_COMPLETED_DOWNLOAD_FOLDER");
        var root = Path.GetTempPath().Replace('\\', '/').TrimEnd('/');
        try
        {
            Environment.SetEnvironmentVariable("TORRENTARR_SETTINGS_FREE_SPACE", "42G");
            Environment.SetEnvironmentVariable("TORRENTARR_SETTINGS_COMPLETED_DOWNLOAD_FOLDER", root + "/runtime");
            WriteToml($"""
                [Settings]
                FreeSpace = "10G"
                CompletedDownloadFolder = '{root}/file'
                [qBit]
                Host = "localhost"
                """);
            var loader = new ConfigurationLoader(_tempFilePath);
            foreach (var pass in Enumerable.Range(0, 2))
            {
                var client = loader.Load().TorrentClients["qBit"];
                client.DownloadPath.Should().Be(root + "/runtime");
                client.FreeSpace.Single().Path.Should().Be(root + "/runtime");
                client.FreeSpace.Single().Limit.Should().Be("42G");
                File.ReadAllText(_tempFilePath).Should().NotContain("42G").And.NotContain(root + "/runtime");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TORRENTARR_SETTINGS_FREE_SPACE", previousLimit);
            Environment.SetEnvironmentVariable("TORRENTARR_SETTINGS_COMPLETED_DOWNLOAD_FOLDER", previousRoot);
        }
    }

}

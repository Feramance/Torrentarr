using FluentAssertions;
using Tomlyn;
using Tomlyn.Model;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public sealed class TrackerRecoveryMigrationTests
{
    [Theory]
    [InlineData("qBit-box")]
    [InlineData("TorrentClient.box")]
    public void MigrationPreservesExplicitCleanupPolicyAndLimits(string section)
    {
        var root = TomlSerializer.Deserialize<TomlTable>($$"""
            [{{section}}]
            TrackerRecoveryEnabled = false
            [{{section}}.Maintenance]
            Enabled = false
            Scope = 'managed'
            ExcludedTags = ['keep']
            [{{section}}.Maintenance.Unregistered]
            GraceMinutes = 37
            MaxPerTrackerPerRun = 0
            [{{section}}.Maintenance.Operations.UnregisteredCleanup]
            Enabled = false
            ExecutionMode = 'manual'
            Scope = 'explicit'
            Schedule = '*/9 * * * *'
            ExcludedCategories = ['archive']
            """)!;
        TrackerRecoveryMigration.Migrate(root).Should().BeFalse();
        var table = section.StartsWith("TorrentClient.") ? ((TomlTable)root["TorrentClient"])["box"] : root[section];
        var cfg = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(table))!;
        cfg.TrackerRecoveryEnabled.Should().BeFalse();
        cfg.Maintenance.Scope.Should().Be("managed");
        cfg.Maintenance.Unregistered.GraceMinutes.Should().Be(37);
        cfg.Maintenance.Unregistered.MaxPerTrackerPerRun.Should().Be(0);
        cfg.Maintenance.ExcludedTags.Should().Equal("keep");
        foreach (var operation in Enum.GetValues<MaintenanceOperation>())
            MaintenanceRequirements.Enabled(operation, cfg.Maintenance).Should().BeFalse();
        var policy = cfg.Maintenance.Operations["UnregisteredCleanup"];
        policy.Enabled.Should().BeFalse();
        policy.Scope.Should().Be("explicit");
        policy.ExecutionMode.Should().Be("manual");
        policy.Schedule.Should().Be("*/9 * * * *"); policy.ExcludedCategories.Should().Equal("archive");
        MaintenanceConfigValidation.Validate(cfg.Maintenance).Should().BeNull();
    }

    [Theory]
    [InlineData("qBit-box", "qBit-box")]
    [InlineData("TorrentClient.box", "box")]
    public void LoaderMigratesOnceAndPreservesLaterOptOutOnSave(string section, string id)
    {
        var directory = Path.Combine(Path.GetTempPath(), "torrentarr-tracker-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "config.toml");
            File.WriteAllText(path, $"[Settings]\nConfigVersion = '6.20.0'\n[{section}]\nHost = 'localhost'\n");
            var loader = new ConfigurationLoader(path);
            var config = loader.Load();
            var client = config.GetTorrentClient(id)!;
            client.TrackerRecoveryEnabled.Should().BeTrue();
            client.Maintenance.Operations["UnregisteredCleanup"].Enabled.Should().BeFalse();
            MaintenanceRequirements.Enabled(MaintenanceOperation.UnregisteredCleanup, client.Maintenance).Should().BeFalse();
            client.TrackerRecoveryEnabled = false;
            client.Maintenance.Operations["UnregisteredCleanup"].ExecutionMode = "manual";
            client.Maintenance.Operations["UnregisteredCleanup"].Scope = "managed";
            loader.SaveConfig(config);
            client = loader.Load().GetTorrentClient(id)!;
            client.TrackerRecoveryEnabled.Should().BeFalse();
            client.Maintenance.Operations["UnregisteredCleanup"].ExecutionMode.Should().Be("manual");
            client.Maintenance.Operations["UnregisteredCleanup"].Scope.Should().Be("managed");
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MigrationExtendsOnlyTheHistoricalDefaultRegistrationMessages(bool historicalDefaults)
    {
        var root = TomlSerializer.Deserialize<TomlTable>("[qBit.Maintenance.Unregistered]\nMessages = " +
            (historicalDefaults ? "['unregistered torrent', 'torrent not registered', 'torrent not found', 'torrent not authorized']" : "['custom rejection']"))!;
        TrackerRecoveryMigration.Migrate(root);
        var client = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(root["qBit"]))!;
        if (historicalDefaults) client.Maintenance.Unregistered.Messages.Should().Equal(new UnregisteredMaintenanceConfig().Messages);
        else client.Maintenance.Unregistered.Messages.Should().Equal("custom rejection");
    }

    [Fact]
    public void InvalidScopeIsRejected()
    {
        var cfg = new MaintenanceConfig();
        cfg.Operations["UnregisteredCleanup"] = new() { Scope = "typo" };
        MaintenanceConfigValidation.Validate(cfg).Should().Be("Invalid operation scope.");
    }
}

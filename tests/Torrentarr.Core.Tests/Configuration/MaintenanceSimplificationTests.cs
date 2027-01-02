using FluentAssertions;
using Tomlyn;
using Tomlyn.Model;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class MaintenanceSimplificationTests
{
    [Theory]
    [InlineData("qBit-test", "qBit-test")]
    [InlineData("TorrentClient.seedbox", "seedbox")]
    public void InterimFieldsFillOnlyMissingCanonicalValues_AndMigrationIsIdempotent(string section, string id)
    {
        var root = TomlSerializer.Deserialize<TomlTable>($$"""
            [{{section}}.Maintenance]
            Enabled = false
            MinimumTorrentAgeMinutes = 22
            [{{section}}.Maintenance.Orphans]
            Enabled = false
            MaxFilesPerRun = 0
            [{{section}}.Maintenance.ErrorRecovery]
            Outcome = 'recycle'
            Enabled = false
            MaxPerRun = 0
            [{{section}}.Maintenance.Operations.ErrorRecovery]
            ExecutionMode = 'session'
            Schedule = '1 2 * * *'
            IncludedCategories = ['movies']
            [{{section}}.Storage]
            AutomaticCleanup = true
            [{{section}}.Storage.Orphans]
            Enabled = true
            MaxFilesPerRun = 9
            MinimumAgeMinutes = 777
            [{{section}}.Recovery]
            Enabled = true
            MaxPerRun = 8
            MinimumTorrentAgeMinutes = 3
            IncludedCategories = ['tv']
            ExcludedTags = ['keep']
            """)!;
        MaintenanceSimplificationMigration.Migrate(root).Should().BeTrue();
        MaintenanceSimplificationMigration.Migrate(root).Should().BeFalse();
        var table = section.StartsWith("TorrentClient.") ? (TomlTable)((TomlTable)root["TorrentClient"])[id] : (TomlTable)root[id];
        var client = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(table))!;
        var cfg = client.Maintenance;
        cfg.Enabled.Should().BeFalse(); cfg.MinimumTorrentAgeMinutes.Should().Be(22);
        cfg.Orphans.Enabled.Should().BeFalse(); cfg.Orphans.MaxFilesPerRun.Should().Be(0); cfg.Orphans.MinimumAgeMinutes.Should().Be(777);
        cfg.ErrorRecovery.Enabled.Should().BeFalse();
        cfg.Operations["ErrorRecovery"].Enabled.Should().BeFalse();
        cfg.ErrorRecovery.Outcome.Should().Be("recycle"); cfg.ErrorRecovery.MaxPerRun.Should().Be(0);
        var policy = cfg.Operations["ErrorRecovery"];
        policy.ExecutionMode.Should().Be("manual"); policy.Schedule.Should().Be("1 2 * * *");
        policy.IncludedCategories.Should().Equal("movies"); policy.ExcludedTags.Should().Equal("keep");
        table.Should().NotContainKey("Storage").And.NotContainKey("Recovery");
        cfg.Armed.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, "manual")]
    [InlineData(true, "automatic")]
    public void DailyCleanupMapsOnlyItsOwnPolicies(bool enabled, string mode)
    {
        var root = TomlSerializer.Deserialize<TomlTable>($"[qBit.Storage]\nAutomaticCleanup = {enabled.ToString().ToLowerInvariant()}")!;
        MaintenanceSimplificationMigration.Migrate(root).Should().BeTrue();
        var cfg = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(root["qBit"]))!.Maintenance;
        cfg.Enabled.Should().Be(enabled);
        cfg.Operations["OrphanScan"].ExecutionMode.Should().Be(mode);
        cfg.Operations["RecycleRetention"].ExecutionMode.Should().Be(mode);
        cfg.Operations["RecycleRetention"].Enabled.Should().Be(enabled);
        cfg.Hardlinks.Enabled.Should().BeFalse(); cfg.ErrorRecovery.Enabled.Should().BeFalse(); cfg.Repair.Enabled.Should().BeFalse();
    }

    [Fact]
    public void ExplicitMaintenancePolicyIsUntouchedIncludingFiltersOutcomesAndSchedules()
    {
        var root = TomlSerializer.Deserialize<TomlTable>("""
            [qBit.Maintenance]
            Enabled = true
            Scope = 'explicit'
            ExplicitCategories = ['movies']
            [qBit.Maintenance.ErrorRecovery]
            Outcome = 'recycle'
            [qBit.Maintenance.Operations.ErrorRecovery]
            Enabled = true
            ExecutionMode = 'automatic'
            Schedule = '*/7 * * * *'
            MaxActionsPerRun = 0
            IncludedCategories = ['tv']
            """)!;
        var original = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(root["qBit"]))!.Maintenance;
        MaintenanceSimplificationMigration.Migrate(root).Should().BeTrue();
        var migrated = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(root["qBit"]))!.Maintenance;
        AssertEffectivePolicyUnchanged(original, migrated);
        migrated.Operations["ErrorRecovery"].Should().BeEquivalentTo(original.Operations["ErrorRecovery"]);
        migrated.ErrorRecovery.Should().BeEquivalentTo(original.ErrorRecovery);
        migrated.Scope.Should().Be(original.Scope);
        migrated.ExplicitCategories.Should().Equal(original.ExplicitCategories);
    }

    [Theory]
    [InlineData("qBit-test", "session", "manual")]
    [InlineData("TorrentClient.seedbox", "session", "manual")]
    [InlineData("qBit-test", "manual", "manual")]
    [InlineData("TorrentClient.seedbox", "automatic", "automatic")]
    public void ModesMigrateLosslesslyAndRoundTrip(string section, string mode, string expected)
    {
        var root = TomlSerializer.Deserialize<TomlTable>($$"""
            [{{section}}.Maintenance]
            Enabled = false
            [{{section}}.Maintenance.Operations.PrivateTagging]
            Enabled = false
            ExecutionMode = '{{mode}}'
            Schedule = '*/7 * * * *'
            MaxActionsPerRun = 0
            IncludedCategories = ['movies']
            ExcludedTags = ['keep']
            """)!;
        var client = section.StartsWith("TorrentClient.") ? ((TomlTable)root["TorrentClient"])["seedbox"] : root[section];
        var original = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(client))!.Maintenance;
        MaintenanceSimplificationMigration.Migrate(root).Should().BeTrue();
        original.Operations["PrivateTagging"].ExecutionMode = expected;
        var migrated = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(client))!.Maintenance;
        AssertEffectivePolicyUnchanged(original, migrated);
        migrated.Operations["PrivateTagging"].Should().BeEquivalentTo(original.Operations["PrivateTagging"]);
        var saved = TomlSerializer.Serialize(root);
        root = TomlSerializer.Deserialize<TomlTable>(saved)!;
        MaintenanceSimplificationMigration.Migrate(root).Should().BeFalse();
        TomlSerializer.Serialize(root).Should().Be(saved);
        saved.Should().Contain(expected);
    }

    [Theory]
    [InlineData("qBit-test", true, true)]
    [InlineData("TorrentClient.seedbox", false, false)]
    public void MissingPolicyFlagsAreCanonicalizedWithoutChangingAnyEffectiveOperation(string section, bool enabled, bool retain)
    {
        var root = TomlSerializer.Deserialize<TomlTable>($$"""
            [{{section}}.Maintenance]
            Enabled = {{enabled.ToString().ToLowerInvariant()}}
            Schedule = '0 4 * * *'
            [{{section}}.Maintenance.Orphans]
            Enabled = true
            [{{section}}.Maintenance.Unregistered]
            Enabled = true
            [{{section}}.Maintenance.AutomaticManagement]
            Enabled = true
            PrivateTag = ' '
            [{{section}}.Maintenance.RecycleBin]
            Enabled = true
            RetentionEnabled = {{retain.ToString().ToLowerInvariant()}}
            [{{section}}.Maintenance.ErrorRecovery]
            Enabled = true
            [{{section}}.Maintenance.Operations.OrphanScan]
            Enabled = false
            [{{section}}.Maintenance.Operations.HardlinkAudit]
            Enabled = true
            ExecutionMode = 'automatic'
            [{{section}}.Maintenance.Operations.UnregisteredCleanup]
            ExecutionMode = 'automatic'
            Schedule = '*/3 * * * *'
            """)!;
        var table = section.StartsWith("TorrentClient.") ? ((TomlTable)root["TorrentClient"])["seedbox"] : root[section];
        var original = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(table))!.Maintenance;
        MaintenanceSimplificationMigration.Migrate(root).Should().BeTrue();
        var migrated = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(table))!.Maintenance;
        AssertEffectivePolicyUnchanged(original, migrated);
        // Turning on the master switch later must not lose the saved operation intent.
        original.Enabled = migrated.Enabled = true;
        AssertEffectivePolicyUnchanged(original, migrated);
        migrated.RecycleBin.RetentionEnabled.Should().Be(retain);
        migrated.Operations["ErrorRecovery"].Schedule.Should().Be("*/5 * * * *");
        migrated.Orphans.Enabled.Should().BeFalse();
        migrated.Unregistered.Enabled.Should().BeFalse();
        migrated.AutomaticManagement.Enabled.Should().BeFalse();
        migrated.ErrorRecovery.Enabled.Should().BeFalse();
        var rawMaintenance = (TomlTable)((TomlTable)table)["Maintenance"];
        foreach (var sectionName in new[] { "Orphans", "Unregistered", "AutomaticManagement", "ErrorRecovery" })
            ((TomlTable)rawMaintenance[sectionName]).Should().NotContainKey("Enabled");
        ((TomlTable)rawMaintenance["RecycleBin"]).Should().ContainKey("Enabled").And.ContainKey("RetentionEnabled");
        var persisted = TomlSerializer.Serialize(root);
        MaintenanceSimplificationMigration.Migrate(root).Should().BeFalse();
        TomlSerializer.Serialize(root).Should().Be(persisted);
    }

    [Fact]
    public void SerializationAndPublicationMaterializePoliciesWithoutMutatingSharedClientSnapshots()
    {
        var old = new TorrentarrConfig();
        var settings = new TorrentClientInstanceConfig
        {
            Host = "fixture",
            Maintenance = new()
            {
                Enabled = true,
                ErrorRecovery = new() { Enabled = true },
                Operations = new() { ["OrphanScan"] = new() { ExecutionMode = "automatic", Schedule = "0 6 * * *" } }
            }
        };
        old.TorrentClients["qBit"] = settings;
        var loader = new ConfigurationLoader("unused.toml");
        var serialized = loader.SerializeConfig(old);
        var saved = TomlSerializer.Deserialize<TomlTable>(serialized)!;
        var savedClient = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(((TomlTable)saved["TorrentClient"])["qBit"]))!;
        AssertEffectivePolicyUnchanged(settings.Maintenance, savedClient.Maintenance);
        var maintenanceTable = (TomlTable)((TomlTable)((TomlTable)saved["TorrentClient"])["qBit"])["Maintenance"];
        foreach (var feature in new[] { "Orphans", "Hardlinks", "Unregistered", "Repair", "AutomaticManagement", "ErrorRecovery" })
            ((TomlTable)maintenanceTable[feature]).Should().NotContainKey("Enabled");
        savedClient.Maintenance.ErrorRecovery.Enabled.Should().BeFalse();
        settings.Maintenance.ErrorRecovery.Enabled.Should().BeTrue();
        settings.Maintenance.Operations.Should().ContainSingle();
        settings.Maintenance.Operations["OrphanScan"].Enabled.Should().BeNull();

        var active = MaintenanceSimplificationMigration.Normalize(old);
        var published = active.TorrentClients["qBit"];
        AssertEffectivePolicyUnchanged(settings.Maintenance, published.Maintenance);
        published.Should().NotBeSameAs(settings);
        published.Maintenance.Operations["OrphanScan"].Should().NotBeSameAs(settings.Maintenance.Operations["OrphanScan"]);
        published.Maintenance.ErrorRecovery.Should().NotBeSameAs(settings.Maintenance.ErrorRecovery);
        published.Maintenance.ErrorRecovery.Enabled.Should().BeFalse();
        settings.Maintenance.ErrorRecovery.Enabled.Should().BeTrue();
        settings.Maintenance.Operations.Should().ContainSingle();
        MaintenanceSimplificationMigration.Normalize(active).Should().BeSameAs(active);
    }

    [Fact]
    public void FreshOperationCheckboxDefaultsMatchModelFallbacks()
    {
        var fields = ConfigSchemaBuilder.Sections["TorrentClient"];
        var defaults = new MaintenanceConfig { Enabled = true, RecycleBin = new() { Enabled = true, RetentionEnabled = true } };
        foreach (var operation in Enum.GetValues<MaintenanceOperation>())
        {
            var field = fields.Single(f => f.key == $"Maintenance.Operations.{operation}.Enabled");
            field.@default.Should().Be(MaintenanceRequirements.Enabled(operation, defaults));
            field.description.Should().NotContain("Inherit preserves");
        }
        fields.Single(f => f.key == "Maintenance.Operations.OrphanScan.Scope").@default.Should().Be("inherit");
        foreach (var feature in new[] { "Orphans", "Hardlinks", "Unregistered", "Repair", "AutomaticManagement", "ErrorRecovery" })
            fields.Should().NotContain(field => field.key == $"Maintenance.{feature}.Enabled");
        fields.Should().Contain(field => field.key == "Maintenance.Enabled").And.Contain(field => field.key == "Maintenance.RecycleBin.Enabled").And.Contain(field => field.key == "Maintenance.RecycleBin.RetentionEnabled");
    }

    private static void AssertEffectivePolicyUnchanged(MaintenanceConfig original, MaintenanceConfig migrated)
    {
        foreach (var operation in Enum.GetValues<MaintenanceOperation>())
        {
            migrated.Operations[operation.ToString()].Enabled.Should().NotBeNull();
            MaintenanceRequirements.Enabled(operation, migrated).Should().Be(MaintenanceRequirements.Enabled(operation, original), operation.ToString());
            MaintenancePolicies.Mode(migrated, operation).Should().Be(MaintenancePolicies.Mode(original, operation), operation.ToString());
            MaintenancePolicies.Schedule(migrated, operation).Should().Be(MaintenancePolicies.Schedule(original, operation), operation.ToString());
        }
    }

    [Fact]
    public void MissingPoliciesAreManualAndNewSessionSettingsAreRejected()
    {
        var cfg = new MaintenanceConfig();
        foreach (var operation in Enum.GetValues<Torrentarr.Core.Models.MaintenanceOperation>())
            MaintenancePolicies.Mode(cfg, operation).Should().Be("manual");
        cfg.Operations["PrivateTagging"] = new() { ExecutionMode = "session" };
        MaintenanceConfigValidation.Validate(cfg).Should().Contain("execution mode");
    }

    [Theory]
    [InlineData("[qBit.Storage]\nAutomaticCleanup = 1")]
    [InlineData("[qBit.Recovery]\nEnabled = 'true'")]
    [InlineData("[qBit]\nStorage = 'bad'")]
    public void InvalidInterimConfigurationIsRejected(string text)
    {
        var root = TomlSerializer.Deserialize<TomlTable>(text)!;
        var act = () => MaintenanceSimplificationMigration.Migrate(root);
        act.Should().Throw<InvalidDataException>();
    }
}

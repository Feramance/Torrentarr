using FluentAssertions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public sealed class TorrentClientMaintenanceTests
{
    [Theory]
    [InlineData(Torrentarr.Core.Models.MaintenanceOperation.CategoryReconcile)]
    [InlineData(Torrentarr.Core.Models.MaintenanceOperation.AutomaticManagement)]
    [InlineData(Torrentarr.Core.Models.MaintenanceOperation.RepairPaused)]
    public void NonDeletionMaintenance_DoesNotRequireHnrEvidence(Torrentarr.Core.Models.MaintenanceOperation operation)
        => MaintenanceRequirements.For(operation, new()).Should().Be(Torrentarr.Core.Models.InventoryRequirements.Metadata);

    [Fact]
    public void CanonicalClients_RoundTripUsingOnlyCanonicalSections()
    {
        var path = Path.Combine(Path.GetTempPath(), $"torrentarr-{Guid.NewGuid():N}.toml");
        try
        {
            var config = ConfigurationLoader.GenerateDefaultConfig();
            config.TorrentClients["qBit"] = new TorrentClientInstanceConfig { Host = "legacy", UserName = "u", Password = "p" };
            config.TorrentClients["seedbox"] = new TorrentClientInstanceConfig
            {
                Type = "qbittorrent",
                Host = "canonical",
                UserName = "u",
                Password = "p",
                Maintenance = new MaintenanceConfig
                {
                    PathMappings = [new() { ClientPath = "/downloads", LocalPath = Path.GetTempPath() }],
                }
            };
            config.TorrentClients["qBit"].Maintenance = config.TorrentClients["seedbox"].Maintenance;
            var loader = new ConfigurationLoader(path);
            loader.SaveConfig(config);
            var text = File.ReadAllText(path);
            text.Should().Contain("[TorrentClient.qBit]").And.NotContain("[qBit]");
            text.Should().Contain("[TorrentClient.seedbox]");

            var loaded = loader.Load();
            loaded.TorrentClients.Should().ContainKey("qBit");
            foreach (var maintenance in new[] { loaded.TorrentClients["seedbox"].Maintenance, loaded.TorrentClients["qBit"].Maintenance })
            {
                maintenance.PathMappings.Single().ClientPath.Should().Be("/downloads");
            }
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Theory]
    [InlineData("qBit")]
    [InlineData("qBit-other")]
    [InlineData("TorrentClient.seedbox")]
    public void RemovedSections_AreAutomaticallyRemovedOnLoadAndOmittedOnSave(string section)
    {
        var path = Path.Combine(Path.GetTempPath(), $"removed-maintenance-{Guid.NewGuid():N}.toml");
        try
        {
            var config = ConfigurationLoader.GenerateDefaultConfig();
            var maintenance = new MaintenanceConfig { PathMappings = [new() { ClientPath = "/downloads", LocalPath = Path.GetTempPath() }] };
            if (section.StartsWith("TorrentClient.")) config.TorrentClients["seedbox"] = new() { Host = "fixture", Maintenance = maintenance };
            else config.TorrentClients[section] = new() { Host = "fixture", Maintenance = maintenance };
            var loader = new ConfigurationLoader(path);
            loader.SaveConfig(config);
            if (!section.StartsWith("TorrentClient."))
                File.WriteAllText(path, File.ReadAllText(path).Replace("TorrentClient." + section, section));
            File.AppendAllText(path, $"\n[[{section}.Maintenance.SharePolicies]]\nName = 'old'\nAction = 'delete'\nMaximumRatio = 2\n[[{section}.Maintenance.Notifications]]\nEnabled = true\nUrl = 'https://notify.example'\nToken = 'old-secret'\n");
            var original = File.ReadAllText(path);
            loader.Load(persistMigrations: false);
            File.ReadAllText(path).Should().Be(original);
            var loaded = loader.Load();
            var migrated = File.ReadAllText(path);
            migrated.Should().NotContain("SharePolicies").And.NotContain("Notifications").And.NotContain("old-secret");
            File.ReadAllText(path + ".bak").Should().Be(original);
            loader.Load();
            File.ReadAllText(path).Should().Be(migrated);
            var client = loaded.GetTorrentClient(section.StartsWith("TorrentClient.") ? "seedbox" : section)!;
            client.Maintenance.PathMappings.Single().ClientPath.Should().Be("/downloads");
            loader.SaveConfig(loaded);
            File.ReadAllText(path).Should().NotContain("SharePolicies").And.NotContain("Notifications").And.NotContain("old-secret");
        }
        finally { File.Delete(path); File.Delete(path + ".bak"); }
    }

    [Fact]
    public void DuplicateLegacyAndCanonicalIds_AreRejected()
    {
        var path = Path.Combine(Path.GetTempPath(), $"torrentarr-{Guid.NewGuid():N}.toml");
        try
        {
            File.WriteAllText(path, """
                [Settings]
                ConfigVersion = "6.14.6"
                [qBit]
                Host = "one"
                [TorrentClient.qBit]
                Type = "qbittorrent"
                Host = "two"
                """);
            var action = () => new ConfigurationLoader(path).Load();
            action.Should().Throw<InvalidDataException>().WithMessage("*both legacy and canonical*");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Theory]
    [InlineData("[qBit-Seed]\nDisabled = true\n[qBit-seed]\nDisabled = true\n")]
    [InlineData("[TorrentClient.Seed]\nDisabled = true\n[TorrentClient.seed]\nDisabled = true\n")]
    public void CaseOnlyDuplicateClientIds_AreRejectedWithoutPersistingMigration(string sections)
    {
        var path = Path.Combine(Path.GetTempPath(), $"torrentarr-{Guid.NewGuid():N}.toml");
        try
        {
            var original = "[Settings]\nConfigVersion = '6.14.6'\n" + sections;
            File.WriteAllText(path, original);
            var action = () => new ConfigurationLoader(path).Load();
            action.Should().Throw<InvalidDataException>().WithMessage("*declared more than once*");
            File.ReadAllText(path).Should().Be(original);
            File.Exists(path + ".bak").Should().BeFalse();
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CaseOnlyDuplicateClientIds_AreRejectedBeforeSerializingOrPublishing(bool legacy)
    {
        var config = new TorrentarrConfig();
        if (legacy)
        {
            config.TorrentClients["qBit-Seed"] = new();
            config.TorrentClients["qBit-seed"] = new();
        }
        else
        {
            config.TorrentClients["Seed"] = new();
            config.TorrentClients["seed"] = new();
        }

        ConfigValidationHelper.ValidateTorrentClients(config).Error.Should().Contain("declared more than once");
        var action = () => new ConfigurationLoader("unused.toml").SerializeConfig(config);
        action.Should().Throw<InvalidDataException>().WithMessage("*declared more than once*");
    }

    [Theory]
    [InlineData("*/15 * * * *", "2026-09-29T12:30:00Z", true)]
    [InlineData("*/15 * * * *", "2026-09-29T12:31:00Z", false)]
    public void CronSchedule_SupportsSteps(string expression, string instant, bool expected)
        => CronSchedule.Matches(expression, DateTime.Parse(instant).ToUniversalTime()).Should().Be(expected);
}

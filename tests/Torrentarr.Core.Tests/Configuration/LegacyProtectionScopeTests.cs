using FluentAssertions;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

[Collection("Configuration environment")]
public class LegacyProtectionScopeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "protection-scope-" + Guid.NewGuid());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MigrationPreservesLiteralClientIdsAndProfileNamesWhileConvertingActualPolicies(bool legacy)
    {
        var loader = Write($$"""
            [Settings]
            ConfigVersion = "{{(legacy ? "5.14.8" : ConfigurationLoader.ExpectedConfigVersion)}}"
            [TorrentClient.MinSeedRatio]
            Disabled = true
            Host = "ratio.example"
            [TorrentClient.HitAndRunMode]
            Disabled = true
            Host = "mode.example"
            [TorrentClient.Protection]
            Disabled = true
            Host = "protection.example"
            [TorrentClient."seed.MinSeedRatio"]
            Disabled = true
            Host = "dotted.example"
            [TorrentClient."seed.MinSeedRatio".CategorySeeding]
            HitAndRunMode = "ratio"
            MinSeedRatio = 2.0

            {{(legacy ? "[qBit-legacy]\nDisabled = true\nHost = 'legacy.example'\n[qBit-legacy.CategorySeeding]\nHitAndRunMode = 'time'\nMinSeedingTimeDays = 2\n" : "")}}
            [Radarr-fixture]
            Category = "fixture"
            Managed = false
            [Radarr-fixture.EntrySearch]
            QualityProfileMappings = { MinSeedRatio = "HD", HitAndRunMode = "SD", Protection = "UHD", "custom.MinSeedRatio" = "HD2" }
            {{(legacy ? "MainQualityProfile = ['TrackerUpdateBuffer']\nTempQualityProfile = ['Temp']" : "")}}
            """);
        var config = loader.Load();
        AssertConfig(config);
        var saved = File.ReadAllText(loader.ConfigPath);
        saved.Should().Contain("[TorrentClient.MinSeedRatio]").And.Contain("[TorrentClient.HitAndRunMode]");
        AssertConfig(loader.Load());
        File.ReadAllText(loader.ConfigPath).Should().Be(saved);
        loader.SaveConfig(config);
        AssertConfig(loader.Load());

        void AssertConfig(TorrentarrConfig value)
        {
            value.TorrentClients["MinSeedRatio"].Host.Should().Be("ratio.example");
            value.TorrentClients["HitAndRunMode"].Host.Should().Be("mode.example");
            value.TorrentClients["Protection"].Host.Should().Be("protection.example");
            value.TorrentClients["seed.MinSeedRatio"].Host.Should().Be("dotted.example");
            var rule = value.TorrentClients["seed.MinSeedRatio"].CategorySeeding.Protection!;
            rule.Enabled.Should().BeTrue();
            rule.CompletionMode.Should().Be("ratio");
            rule.MinimumRatio.Should().Be(2.0);
            var mappings = value.ArrInstances["Radarr-fixture"].Search.QualityProfileMappings;
            mappings["MinSeedRatio"].Should().Be("HD");
            mappings["HitAndRunMode"].Should().Be("SD");
            mappings["Protection"].Should().Be("UHD");
            mappings["custom.MinSeedRatio"].Should().Be("HD2");
            if (legacy)
            {
                mappings["TrackerUpdateBuffer"].Should().Be("Temp");
                value.TorrentClients["qBit-legacy"].CategorySeeding.Protection!.MinimumSeedHours.Should().Be(48);
            }
        }
    }

    [Theory]
    [InlineData("{ 'TorrentClient': { 'MinSeedRatio': {}, 'HitAndRunMode': {}, 'Protection': {}, 'seed.MinSeedRatio': {} } }")]
    [InlineData("{ 'TorrentClients': { 'MinSeedRatio': {}, 'HitAndRunMode': {} }, 'ArrInstances': { 'Radarr-fixture': { 'EntrySearch': { 'QualityProfileMappings': { 'MinSeedRatio': 'HD', 'HitAndRunMode': 'SD' } } } } }")]
    [InlineData("{ 'TorrentClient.MinSeedRatio': { 'Host': 'fixture' }, 'TorrentClient.HitAndRunMode.Host': 'fixture' }")]
    [InlineData("{ 'Radarr-fixture.EntrySearch.QualityProfileMappings.MinSeedRatio': 'HD', 'Radarr-fixture.EntrySearch': { 'QualityProfileMappings': { 'HitAndRunMode': 'SD' } } }")]
    [InlineData("{ 'Radarr-fixture': { 'Search': { 'QualityProfileMappings': { 'seed.MinSeedRatio': 'HD' } } } }")]
    public void ApiAllowsLiteralMapNames(string json) => UnifiedProtectionMigration.RemovedInputError(JObject.Parse(json)).Should().BeNull();

    [Theory]
    [InlineData("{ 'TorrentClient': { 'MinSeedRatio': { 'CategorySeeding': { 'MinSeedRatio': 1 } } } }")]
    [InlineData("{ 'TorrentClient.MinSeedRatio.CategorySeeding.HitAndRunMode': 'ratio' }")]
    [InlineData("{ 'TorrentClients': { 'HitAndRunMode': { 'CategorySeeding': { 'Protection': { 'PartialPolicy': 'ratio' } } } } }")]
    [InlineData("{ 'Trackers': [ { 'MinSeedRatio': 1 } ] }")]
    [InlineData("{ 'Radarr-fixture': { 'SeedingMode': { 'HitAndRunMode': 'and' } } }")]
    [InlineData("{ 'ArrInstances.Radarr-fixture.SeedingMode.Protection.PartialPolicy': 'ratio' }")]
    public void ApiStillRejectsActualRetiredPolicyFields(string json) => UnifiedProtectionMigration.RemovedInputError(JObject.Parse(json)).Should().Contain("was removed");

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("   ")]
    public void BlankClientIdIsRejectedBeforeLoadOrSaveCanWrite(string id)
    {
        var loader = Write($$"""
            [Settings]
            ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"
            [TorrentClient."{{id}}"]
            Disabled = true
            Host = "fixture"
            """);
        var before = File.ReadAllText(loader.ConfigPath);
        FluentActions.Invoking(() => loader.Load()).Should().Throw<InvalidDataException>().WithMessage("*non-blank instance ID*");
        File.ReadAllText(loader.ConfigPath).Should().Be(before);
        File.Exists(loader.ConfigPath + ".bak").Should().BeFalse();
        var config = new TorrentarrConfig();
        config.TorrentClients[id] = new() { Disabled = true };
        ConfigValidationHelper.ValidateTorrentClients(config).Error.Should().Contain("non-blank instance ID");
        FluentActions.Invoking(() => loader.SaveConfig(config)).Should().Throw<InvalidDataException>().WithMessage("*non-blank instance ID*");
        File.ReadAllText(loader.ConfigPath).Should().Be(before);
    }

    private ConfigurationLoader Write(string text)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "config.toml");
        File.WriteAllText(path, text);
        return new ConfigurationLoader(path);
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}

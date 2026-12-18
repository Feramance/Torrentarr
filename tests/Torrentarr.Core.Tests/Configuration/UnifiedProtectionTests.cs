using FluentAssertions;
using Newtonsoft.Json.Linq;
using Tomlyn;
using Tomlyn.Model;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class UnifiedProtectionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(10);

    [Theory]
    [InlineData("time")]
    [InlineData("ratio")]
    [InlineData("and")]
    [InlineData("or")]
    public void EveryCompletionModePreservesIncompleteDownloadsAtThreshold(string mode)
    {
        foreach (var progress in new[] { .1, .10001, .5, .99999 })
        {
            var torrent = new TorrentInfo { AddedOn = 1, Progress = progress, Ratio = 100, SeedingTime = 9999999 };
            var observation = new ProtectionObservation { AddedOn = 1, ClientSeedSeconds = 9999999, SeedSeconds = 9999999 };
            var policy = new TrackerProtectionConfig { CompletionMode = mode, AllowClientRatioClearance = true };
            TrackerProtectionEvaluator.Evaluate(torrent, policy, observation, Now, true).State.Should().Be("protected");
        }
    }

    [Theory]
    [InlineData(29)]
    [InlineData(57)]
    [InlineData(58)]
    [InlineData(10.1)]
    public void ExactFractionalThresholdSurvivesFloatingPointConversionAndRecheck(double threshold)
    {
        var torrent = new TorrentInfo { AddedOn = 1, Progress = threshold / 100, Ratio = 100 };
        var policy = new TrackerProtectionConfig { DownloadThresholdPercent = threshold, AllowClientRatioClearance = true };
        var observation = new ProtectionObservation { AddedOn = 1 };
        TrackerProtectionEvaluator.Evaluate(torrent, policy, observation, Now, true).State.Should().Be("protected");
        observation.MaximumDownloadPercent = torrent.Progress * 100;
        torrent.Progress = .01;
        TrackerProtectionEvaluator.Evaluate(torrent, policy, observation, Now, true).State.Should().Be("protected");
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1)]
    [InlineData(101)]
    public void InvalidSavedThresholdEvidenceCannotGrantClearance(double maximum)
    {
        var torrent = new TorrentInfo { AddedOn = 1, Progress = .5, Ratio = 100 };
        var policy = new TrackerProtectionConfig { AllowClientRatioClearance = true };
        var decision = TrackerProtectionEvaluator.Evaluate(torrent, policy, new() { AddedOn = 1 }, Now, true, maximumDownloadPercent: maximum);
        decision.State.Should().Be("unknown");
        decision.UnknownReason.Should().Be("invalid-protection-evidence");
    }

    [Fact]
    public void NamedProtectionMigrationKeepsStricterExplicitRequirementsAndExistingCustomRules()
    {
        var table = TomlSerializer.Deserialize<TomlTable>("""
            [qBit.CategorySeeding.Protection]
            Policy = "onlyencodes"
            MinimumSeedHours = 72.0
            DownloadThresholdPercent = 5.0
            [[Trackers]]
            URI = "example.invalid"
            Protection = { Policy = "custom", MinimumSeedHours = 44.0 }
            """)!;
        UnifiedProtectionMigration.Migrate(table, oldSchema: false).Should().BeTrue();
        var migrated = (TomlTable)((TomlTable)((TomlTable)table["qBit"])["CategorySeeding"])["Protection"];
        migrated["MinimumSeedHours"].Should().Be(72.0);
        migrated["DownloadThresholdPercent"].Should().Be(5.0);
        migrated["FulfillmentHours"].Should().Be(168.0);
        migrated["RequireActiveSeedingDuringGrace"].Should().Be(true);
        var custom = (TomlTable)((TomlTableArray)table["Trackers"])[0]["Protection"];
        custom["MinimumSeedHours"].Should().Be(44.0);
        custom.ContainsKey("RequireActiveSeedingDuringGrace").Should().BeFalse();
        UnifiedProtectionMigration.Migrate(table, oldSchema: false).Should().BeFalse();
    }

    [Fact]
    public void RecheckCannotEraseThresholdObligation()
    {
        var torrent = new TorrentInfo { AddedOn = 1, Progress = .01, Ratio = 100 };
        var observation = new ProtectionObservation { AddedOn = 1, MaximumDownloadPercent = 10 };
        TrackerProtectionEvaluator.Evaluate(torrent, new(), observation, Now, true).State.Should().Be("protected");
        torrent.AddedOn = 2;
        TrackerProtectionEvaluator.Evaluate(torrent, new(), observation, Now, true).State.Should().Be("eligible");
    }

    [Theory]
    [InlineData("time", 0, 48, true)]
    [InlineData("time", 100, 47, false)]
    [InlineData("ratio", 1, 0, true)]
    [InlineData("ratio", .9, 100, false)]
    [InlineData("and", 1, 48, true)]
    [InlineData("and", 1, 47, false)]
    [InlineData("and", .9, 48, false)]
    [InlineData("or", 1, 0, true)]
    [InlineData("or", 0, 48, true)]
    [InlineData("or", .9, 47, false)]
    public void CompletedRequirementsUseOneEvaluator(string mode, double ratio, double hours, bool eligible)
    {
        var torrent = new TorrentInfo { AddedOn = 1, CompletionOn = 2, Progress = 1, Ratio = ratio, SeedingTime = 9999999 };
        var observation = new ProtectionObservation { AddedOn = 1, CompletionOn = 2, SeedSeconds = hours * 3600, EligibleSince = Now.AddHours(-2) };
        var policy = new TrackerProtectionConfig { CompletionMode = mode, AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        (TrackerProtectionEvaluator.Evaluate(torrent, policy, observation, Now, true).State == "eligible").Should().Be(eligible);
    }

    [Fact]
    public void MigrationRemovesLegacyFieldsAndIsIdempotent()
    {
        var table = TomlSerializer.Deserialize<TomlTable>("""
            [TorrentClient.seedbox.CategorySeeding]
            HitAndRunMode = 'disabled'
            [[TorrentClient.seedbox.CategorySeeding.Categories]]
            Name = 'movies'
            HitAndRunMode = 'and'
            MinSeedRatio = 2.0
            MinSeedingTimeDays = 3
            [[Trackers]]
            ClientIds = ['seedbox']
            URI = 'tracker.example'
            HitAndRunMode = 'or'
            MinSeedRatio = 1.0
            MinSeedingTimeDays = 2
            HitAndRunPartialSeedRatio = 0.5
            TrackerUpdateBuffer = 3600
            Protection = { RequireLegacyClearance = true, PartialPolicy = 'ratio', ThresholdInclusive = false, AccountingGraceMinutes = 90 }
            """)!;
        UnifiedProtectionMigration.Migrate(table).Should().BeTrue();
        UnifiedProtectionMigration.Migrate(table).Should().BeFalse();
        var saved = TomlSerializer.Serialize(table);
        foreach (var key in UnifiedProtectionMigration.RemovedKeys) saved.Should().NotContain(key + " =");
        var tracker = ((TomlTableArray)table["Trackers"])[0];
        var policy = (TomlTable)tracker["Protection"];
        policy["CompletionMode"].Should().Be("or");
        Convert.ToDouble(policy["MinimumSeedHours"]).Should().Be(48);
        Convert.ToDouble(policy["AdditionalSeedHours"]).Should().Be(7);
        Convert.ToInt32(policy["AccountingGraceMinutes"]).Should().Be(90);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("'true'", true)]
    [InlineData("false", false)]
    [InlineData("'false'", false)]
    public void HistoricalBooleanModesAreImportedOnce(string value, bool enabled)
    {
        var table = TomlSerializer.Deserialize<TomlTable>($"[qBit.CategorySeeding]\nHitAndRunMode = {value}\n")!;
        UnifiedProtectionMigration.Migrate(table);
        var policy = (TomlTable)((TomlTable)((TomlTable)table["qBit"])["CategorySeeding"])["Protection"];
        policy["Enabled"].Should().Be(enabled);
        UnifiedProtectionMigration.Migrate(table).Should().BeFalse();
    }

    [Fact]
    public void ModernPolicyIsNotOverwrittenByIgnoredHistoricalFields()
    {
        var table = TomlSerializer.Deserialize<TomlTable>("""
            [[Trackers]]
            HitAndRunMode = 'disabled'
            MinSeedingTimeDays = 1
            Protection = { CompletionMode = 'time', MinimumSeedHours = 48.0, AdditionalSeedHours = 6.0 }
            """)!;
        UnifiedProtectionMigration.Migrate(table);
        var policy = (TomlTable)((TomlTableArray)table["Trackers"])[0]["Protection"];
        policy["Enabled"].Should().Be(true);
        Convert.ToDouble(policy["MinimumSeedHours"]).Should().Be(48);
    }

    [Fact]
    public void SparseOverridesRetainCategoryRequirements()
    {
        var inherited = new ProtectionOverrideConfig { Enabled = true, CompletionMode = "and", MinimumSeedHours = 192, MinimumRatio = 2 };
        var result = ProtectionOverrideConfig.Merge(inherited, new() { DownloadThresholdPercent = 5 })!.Resolve();
        result.MinimumSeedHours.Should().Be(192);
        result.MinimumRatio.Should().Be(2);
        result.CompletionMode.Should().Be("and");
        result.DownloadThresholdPercent.Should().Be(5);
        UnifiedProtectionMigration.RemovedInputError(JObject.Parse("{ 'Protection': { 'PartialPolicy': 'ratio' } }")).Should().Contain("removed");
    }
}

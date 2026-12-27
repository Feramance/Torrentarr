using FluentAssertions;
using Tomlyn;
using Tomlyn.Model;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

[Collection("Configuration environment")]
public sealed class TorrentScanIntervalTests
{
    [Theory]
    [InlineData(-1, 5)]
    [InlineData(0, 5)]
    [InlineData(5, 5)]
    [InlineData(10, 15)]
    [InlineData(22, 15)]
    [InlineData(23, 30)]
    [InlineData(45, 60)]
    [InlineData(75, 90)]
    [InlineData(105, 120)]
    [InlineData(121, 120)]
    [InlineData(3600, 120)]
    [InlineData(int.MaxValue, 120)]
    public void LegacyInterval_MapsToNearestAllowedValue(int before, int expected)
        => TorrentScanInterval.FromLegacy(before).Should().Be(expected);

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    public void AllowedIntervals_PassValidationAndRoundTrip(int seconds)
    {
        var client = new TorrentClientInstanceConfig { TorrentScanIntervalSeconds = seconds };
        StorageConfigurationValidation.Validate(client).Should().BeNull();
        TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(client))!
            .TorrentScanIntervalSeconds.Should().Be(seconds);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("10")]
    [InlineData("121")]
    [InlineData("30.5")]
    [InlineData("'30'")]
    public void UnsupportedExplicitInterval_IsRejectedBeforeMigration(string value)
    {
        var root = TomlSerializer.Deserialize<TomlTable>($"[TorrentClient.one]\nTorrentScanIntervalSeconds = {value}")!;
        FluentActions.Invoking(() => TorrentScanInterval.Migrate(root)).Should().Throw<FormatException>();
    }

    [Theory]
    [InlineData("30.5")]
    [InlineData("10")]
    [InlineData("null")]
    [InlineData("\"30\"")]
    public void JsonUpdates_RejectCoercionAndUnsupportedValues(string value)
    {
        var json = "{\"TorrentScanIntervalSeconds\":" + value + "}";
        FluentActions.Invoking(() => Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentClientInstanceConfig>(json))
            .Should().Throw<Newtonsoft.Json.JsonException>();
    }

    [Fact]
    public void Migration_PreservesExplicitValuesAndPersistsOnceWithBackup()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".toml");
        var original = """
            [Settings]
            ConfigVersion = "6.20.2"
            LoopSleepTimer = 3600
            [qBit]
            Host = "localhost"
            [TorrentClient.one]
            Host = "localhost"
            [TorrentClient.explicit]
            Host = "localhost"
            TorrentScanIntervalSeconds = 15
            """;
        try
        {
            File.WriteAllText(path, original);
            var loader = new ConfigurationLoader(path);
            var config = loader.Load();
            config.TorrentClients["qBit"].TorrentScanIntervalSeconds.Should().Be(120);
            config.TorrentClients["one"].TorrentScanIntervalSeconds.Should().Be(120);
            config.TorrentClients["explicit"].TorrentScanIntervalSeconds.Should().Be(15);
            config.Settings.ConfigVersion.Should().Be(ConfigurationLoader.ExpectedConfigVersion);
            File.ReadAllText(path + ".bak").Should().Be(original);
            var migrated = File.ReadAllText(path);
            loader.Load();
            File.ReadAllText(path).Should().Be(migrated);
            File.ReadAllText(path + ".bak").Should().Be(original);
            loader.SaveConfig(config);
            loader.Load().TorrentClients["qBit"].TorrentScanIntervalSeconds.Should().Be(120);
        }
        finally { File.Delete(path); File.Delete(path + ".bak"); }
    }

    [Fact]
    public void NewClientInMigratedFile_DefaultsToThirtyRatherThanLegacyTimer()
    {
        var root = TomlSerializer.Deserialize<TomlTable>("""
            [Settings]
            ConfigVersion = "6.20.3"
            LoopSleepTimer = 3600
            [TorrentClient.new]
            Host = "fixture"
            [qBit-new]
            Host = "fixture"
            """)!;
        TorrentScanInterval.Migrate(root).Should().BeTrue();
        ((TomlTable)((TomlTable)root["TorrentClient"])["new"])["TorrentScanIntervalSeconds"].Should().Be(30L);
        ((TomlTable)root["qBit-new"])["TorrentScanIntervalSeconds"].Should().Be(30L);
    }

    [Fact]
    public void NewClientsAndSchema_DefaultToThirtySeconds()
    {
        new TorrentClientInstanceConfig().TorrentScanIntervalSeconds.Should().Be(30);
        ConfigSchemaBuilder.Sections.Should().NotContainKey("qBit");
        var field = ConfigSchemaBuilder.Sections["TorrentClient"].Single(f => f.key == "TorrentScanIntervalSeconds");
        field.kind.Should().Be("select"); field.@default.Should().Be(30);
        field.options.Should().Equal("5", "15", "30", "60", "90", "120");
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { TorrentScanIntervalSeconds = 10 };
        ConfigValidationHelper.ValidateTorrentClients(config).Ok.Should().BeFalse();
    }

    [Fact]
    public void Schedule_SeparatesClientsSkipsMissedTicksAndResetsOnConfigChange()
    {
        var clock = new ManualClock();
        var schedule = new TorrentScanSchedule(clock);
        var intervals = new Dictionary<string, int> { ["fast"] = 5, ["slow"] = 120 };
        schedule.TakeDue(intervals, 0).Should().BeEquivalentTo(new[] { "fast", "slow" });
        schedule.Delay.Should().Be(TimeSpan.FromSeconds(5));
        clock.Now += TimeSpan.FromSeconds(5);
        schedule.TakeDue(intervals, 0).Should().Equal("fast");
        clock.Now += TimeSpan.FromSeconds(17);
        schedule.Complete(["fast"], intervals);
        schedule.Delay.Should().Be(TimeSpan.FromSeconds(3));
        schedule.TakeDue(intervals, 0).Should().BeEmpty();
        clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(120);
        schedule.TakeDue(intervals, 0).Should().BeEquivalentTo(new[] { "fast", "slow" });
        schedule.TakeDue(intervals, 1).Should().BeEquivalentTo(new[] { "fast", "slow" });
        schedule.Reset();
        schedule.TakeDue(intervals, 1).Should().BeEquivalentTo(new[] { "fast", "slow" });
        intervals.Remove("fast");
        schedule.TakeDue(intervals, 1).Should().BeEmpty();
        schedule.Delay.Should().Be(TimeSpan.FromSeconds(120));
    }

    [Theory]
    [InlineData("pure")]
    [InlineData("mixed")]
    [InlineData("unavailable")]
    public void Schedule_RetriesOnlyRetiredClientsWithinFiveSeconds(string scenario)
    {
        var clock = new ManualClock();
        var schedule = new TorrentScanSchedule(clock);
        var intervals = new Dictionary<string, int> { ["retired"] = 120, ["healthy"] = 120 };
        var due = schedule.TakeDue(intervals, 0);
        clock.Now += TimeSpan.FromSeconds(7);
        var retired = new TorrentProcessingDeferredException(new HashSet<string> { "retired", "unknown" });
        Exception error = scenario switch
        {
            "mixed" => new AggregateException(new IOException("Real failure"), retired),
            "unavailable" => new TorrentProcessingUnavailableException("A configured client is missing", retired.ClientIds),
            _ => retired
        };
        schedule.RetryDeferred(error, due);
        due.Should().Equal("healthy");
        schedule.Complete(due, intervals);
        schedule.Delay.Should().Be(TimeSpan.FromSeconds(5));
        clock.Now += TimeSpan.FromSeconds(5);
        schedule.TakeDue(intervals, 0).Should().Equal("retired");
        schedule.Delay.Should().Be(TimeSpan.FromSeconds(108));
    }

    [Fact]
    public void ExpeditedScheduleIsBoundToDueClientsAndClearsRemovedOrRevisedScopes()
    {
        var clock = new ManualClock();
        var schedule = new TorrentScanSchedule(clock);
        var intervals = new Dictionary<string, int> { ["retired"] = 5, ["healthy"] = 120 };
        schedule.TakeDue(intervals, 0).Should().BeEquivalentTo(["retired", "healthy"]);
        clock.Now += TimeSpan.FromSeconds(5);
        var due = schedule.TakeDue(intervals, 0);
        due.Should().Equal("retired");
        schedule.RetryDeferred(new TorrentProcessingDeferredException(new HashSet<string> { "retired", "healthy", "unknown" }), due);
        schedule.DeferredDelay.Should().Be(TimeSpan.FromSeconds(5));
        schedule.TakeDeferredDue(intervals, 0).Should().BeEmpty();
        clock.Now += TimeSpan.FromSeconds(5);
        schedule.TakeDeferredDue(intervals, 0).Should().Equal("retired");
        schedule.DeferredDelay.Should().BeNull();
        clock.Now += TimeSpan.FromSeconds(5);
        due = schedule.TakeDue(intervals, 0);
        schedule.RetryDeferred(new TorrentProcessingDeferredException(new HashSet<string> { "retired" }), due);
        intervals.Remove("retired");
        schedule.TakeDeferredDue(intervals, 0).Should().BeEmpty();
        schedule.DeferredDelay.Should().BeNull();
        intervals["retired"] = 5;
        due = schedule.TakeDue(intervals, 0);
        schedule.RetryDeferred(new TorrentProcessingDeferredException(new HashSet<string> { "retired" }), due);
        schedule.TakeDeferredDue(intervals, 1).Should().BeEmpty();
        schedule.DeferredDelay.Should().BeNull();
    }

    [Fact]
    public void GenuineRecoveryRequiresWholeScopeAndKeepsOrdinaryCadenceUntilBoundedFullCheck()
    {
        var clock = new ManualClock();
        var schedule = new TorrentScanSchedule(clock);
        var intervals = new Dictionary<string, int> { ["fast"] = 30, ["slow"] = 600 };
        schedule.TakeDue(intervals, 0).Should().BeEquivalentTo(["fast", "slow"]);
        schedule.RequireFullRecovery(TimeSpan.FromSeconds(600));
        clock.Now += TimeSpan.FromSeconds(30);
        schedule.TakeDue(intervals, 0, out var fullRecovery).Should().Equal("fast");
        fullRecovery.Should().BeFalse();
        schedule.CompleteRecovery(full: false);
        schedule.RecoveryPending.Should().BeTrue();
        schedule.FullRecoveryRequired.Should().BeFalse();
        clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(600);
        var full = schedule.TakeDue(intervals, 0, out fullRecovery);
        fullRecovery.Should().BeTrue();
        full.Should().BeEquivalentTo(["fast", "slow"]);
        schedule.RetryDeferred(["slow"], full);
        schedule.AwaitRecoveryTargets();
        clock.Now += TimeSpan.FromSeconds(5);
        schedule.TakeDue(intervals, 0).Should().Equal("slow");
        schedule.CompleteRecovery(full: false);
        schedule.FullRecoveryRequired.Should().BeTrue();
        schedule.TakeDue(intervals, 0).Should().BeEquivalentTo(["fast", "slow"]);
        schedule.CompleteRecovery(full: true);
        schedule.RecoveryPending.Should().BeFalse();
        schedule.TakeDue(intervals, 0).Should().BeEmpty();
    }

    [Fact]
    public void FullRecoveryDeadlineCanWakeBetweenOrdinaryTicksButEmptyScopeDoesNotSpin()
    {
        var clock = new ManualClock();
        var schedule = new TorrentScanSchedule(clock);
        var intervals = new Dictionary<string, int> { ["fast"] = 30, ["slow"] = 600 };
        schedule.TakeDue(intervals, 0).Should().BeEquivalentTo(["fast", "slow"]);
        clock.Now += TimeSpan.FromSeconds(10);
        schedule.RequireFullRecovery(TimeSpan.FromSeconds(600));
        clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(600);
        schedule.TakeDue(intervals, 0, out var full).Should().BeEquivalentTo(["fast", "slow"]);
        full.Should().BeFalse();
        schedule.CompleteRecovery(full);
        schedule.Delay.Should().Be(TimeSpan.FromSeconds(10));
        clock.Now += schedule.Delay;
        schedule.TakeDue(intervals, 0, out full).Should().BeEquivalentTo(["fast", "slow"]);
        full.Should().BeTrue();
        intervals.Clear();
        schedule.TakeDue(intervals, 1, out full).Should().BeEmpty();
        schedule.RecoveryPending.Should().BeTrue();
        schedule.Delay.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void OrdinaryIncompleteScopeRetainsPreciseRetryAndRequiresFullRecovery()
    {
        var clock = new ManualClock();
        var schedule = new TorrentScanSchedule(clock);
        var intervals = new Dictionary<string, int> { ["healthy"] = 30, ["busy"] = 600 };
        var due = schedule.TakeDue(intervals, 0);
        var pending = new TorrentProcessingDeferredException(new HashSet<string> { "busy" }, new HashSet<string>());
        TorrentProcessingDeferredException.ClientIdsFrom(pending).Should().Equal("busy");
        TorrentProcessingDeferredException.ClientIdsFrom(pending, retiredOnly: true).Should().BeEmpty();
        schedule.RetryDeferred(pending, due);
        due.Should().Equal("healthy");
        schedule.AwaitRecoveryTargets();
        schedule.RecoveryPending.Should().BeTrue();
        clock.Now += schedule.Delay;
        schedule.TakeDue(intervals, 0, out var full).Should().Equal("busy");
        full.Should().BeFalse();
        schedule.CompleteRecovery(full);
        schedule.TakeDue(intervals, 0, out full).Should().BeEquivalentTo(["busy", "healthy"]);
        full.Should().BeTrue();
        schedule.CompleteRecovery(full);
        schedule.RecoveryPending.Should().BeFalse();
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

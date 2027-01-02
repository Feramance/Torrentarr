using FluentAssertions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class TrackerProtectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 0, 0, 0, TimeSpan.Zero);
    private static TorrentInfo Torrent(double progress = 1, double? seedHours = null) => new()
    {
        Hash = "fixture",
        ClientInstanceId = "client",
        Progress = progress,
        AddedOn = Now.AddHours(-96).ToUnixTimeSeconds(),
        CompletionOn = progress >= 1 ? Now.AddDays(-3).ToUnixTimeSeconds() : 0,
        State = "stalledUP",
        SeedingTime = seedHours.HasValue ? (long)Math.Round(seedHours.Value * 3600) : progress >= 1 ? 200000 : 0,
        Ratio = 10
    };
    private static ProtectionObservation Observation(TorrentInfo torrent) => new()
    {
        AddedOn = torrent.AddedOn,
        CompletionOn = torrent.CompletionOn,
        EndpointBinding = torrent.EndpointBinding,
        EligibleSince = Now.AddHours(-2)
    };

    [Theory]
    [InlineData(47, "protected")]
    [InlineData(48, "protected")]
    [InlineData(53.999, "protected")]
    [InlineData(54, "eligible")]
    public void ExplicitTimeRule_RequiresMandatoryTimeAndMargin(double hours, string expected)
    {
        var torrent = Torrent(seedHours: hours);
        TrackerProtectionEvaluator.Evaluate(torrent, new() { CompletionMode = "time", FulfillmentHours = 168, AllowClientRatioClearance = true }, Observation(torrent), Now, true).State.Should().Be(expected);
    }

    [Theory]
    [InlineData(0.1, "protected")]
    [InlineData(0.1001, "protected")]
    [InlineData(0.55, "protected")]
    public void ExplicitTimeRule_PartialsCannotClearOnRatioOrTime(double progress, string expected)
    {
        var torrent = Torrent(progress);
        TrackerProtectionEvaluator.Evaluate(torrent, new() { CompletionMode = "time", FulfillmentHours = 168, AllowClientRatioClearance = true }, Observation(torrent), Now, true).State.Should().Be(expected);
    }

    [Theory]
    [InlineData(168, "protected")]
    [InlineData(192, "protected")]
    [InlineData(198, "eligible")]
    public void ExplicitLongerMinimumUsesTheConfiguredTimeAndMargin(double hours, string expected)
    {
        var torrent = Torrent(seedHours: hours);
        var result = TrackerProtectionEvaluator.Evaluate(torrent, new() { MinimumSeedHours = 192 }, Observation(torrent), Now, true);
        result.State.Should().Be(expected); result.Deadline.Should().BeNull();
    }

    [Fact]
    public void PartialNeverClearsOnSeedTime()
    {
        var torrent = Torrent(.5, 1000);
        TrackerProtectionEvaluator.Evaluate(torrent, new() { MinimumSeedHours = 192 }, Observation(torrent), Now, true).State.Should().Be("protected");
    }

    [Theory]
    [InlineData("onlyencodes")]
    [InlineData("torrentleech-power")]
    public void AnUnmigratedPresetNeverClearsProtection(string legacy)
    {
        var policy = new TrackerProtectionConfig { Policy = legacy, Enabled = false };
        var torrent = Torrent(seedHours: 1000);
        var decision = TrackerProtectionEvaluator.Evaluate(torrent, policy, Observation(torrent), Now, true);
        decision.State.Should().Be("unknown");
        decision.UnknownReason.Should().Be("explicit-tracker-rules-required");
    }

    [Fact]
    public void ActiveSeedingGraceCannotClearWhilePaused()
    {
        var overridePolicy = new ProtectionOverrideConfig
        {
            CompletionMode = "time",
            RequireActiveSeedingDuringGrace = true
        };
        var policy = ProtectionOverrideConfig.Merge(overridePolicy, new() { AccountingGraceMinutes = 60 })!.Resolve();
        var torrent = Torrent(seedHours: 60);
        var observation = Observation(torrent);
        TrackerProtectionEvaluator.Evaluate(torrent, policy, observation, Now, true).State.Should().Be("eligible");

        torrent.State = "pausedUP";
        TrackerProtectionEvaluator.Evaluate(torrent, policy, observation, Now, true).State.Should().Be("protected");
        TrackerProtectionEvaluator.Evaluate(torrent, policy, observation, Now, true, checkingRequirements: true)
            .State.Should().Be("protected");
        TrackerProtectionEvaluator.Evaluate(torrent, policy with { RequireActiveSeedingDuringGrace = false },
            observation, Now, true).State.Should().Be("eligible");
    }

    [Fact]
    public void GraceBoundaryAndTrackerHealthAreRequired()
    {
        var policy = new TrackerProtectionConfig { CompletionMode = "time", FulfillmentHours = 168 };
        var torrent = Torrent(seedHours: 60);
        var state = Observation(torrent); state.EligibleSince = Now.AddMinutes(-59);
        TrackerProtectionEvaluator.Evaluate(torrent, policy, state, Now, true).State.Should().Be("protected");
        state.EligibleSince = Now.AddMinutes(-60);
        TrackerProtectionEvaluator.Evaluate(torrent, policy, state, Now, true).State.Should().Be("eligible");
        var unconfirmed = TrackerProtectionEvaluator.Evaluate(torrent, policy, state, Now, false);
        unconfirmed.State.Should().Be("unknown");
        unconfirmed.UnknownReason.Should().Be("tracker-accounting-unconfirmed");
        unconfirmed.Reason.Should().Contain("Local requirements are met");
    }

    [Fact]
    public void UnknownPastDeadlineNeverClearsProtection()
    {
        var torrent = Torrent(.55); torrent.AddedOn = Now.AddDays(-10).ToUnixTimeSeconds();
        var decision = TrackerProtectionEvaluator.Evaluate(torrent, new() { CompletionMode = "time", FulfillmentHours = 168 }, Observation(torrent), Now, true);
        decision.State.Should().Be("protected"); decision.DeadlineRisk.Should().Be("unachievable");
        decision.DeadlineMissed.Should().BeTrue();
    }

    [Fact]
    public void RecoveryBoundarySubtractsOutstandingSeedTimeAccountingAndReserve()
    {
        var torrent = Torrent(seedHours: 12); torrent.AddedOn = Now.AddHours(-100).ToUnixTimeSeconds();
        var decision = TrackerProtectionEvaluator.Evaluate(torrent, new() { CompletionMode = "time", FulfillmentHours = 168 }, Observation(torrent), Now, true);
        decision.LatestRecoveryStart.Should().Be(Now.AddHours(19));
        decision.EstimatedLocalClearance.Should().Be(Now.AddHours(43));
        TrackerProtectionEvaluator.Evaluate(torrent, new() { CompletionMode = "time", FulfillmentHours = 168 }, Observation(torrent), Now.AddHours(1), true).DeadlineRisk.Should().Be("warning");
        TrackerProtectionEvaluator.Evaluate(torrent, new() { CompletionMode = "time", FulfillmentHours = 168 }, Observation(torrent), Now.AddHours(19), true).DeadlineRisk.Should().Be("critical");
        torrent.State = "pausedUP";
        TrackerProtectionEvaluator.Evaluate(torrent, new() { CompletionMode = "time", FulfillmentHours = 168 }, Observation(torrent), Now, true)
            .EstimatedLocalClearance.Should().BeNull();
    }

    [Fact]
    public void NativeCountersRemainAuthoritativeAcrossRestartGapsAndLowerClientObservations()
    {
        var torrent = Torrent(); var state = new ProtectionObservation();
        var policy = new TrackerProtectionConfig { CompletionMode = "time" };
        var first = torrent.SeedingTime;
        TrackerProtectionEvaluator.Observe(state, torrent, true, Now, TimeSpan.FromMinutes(5));
        TrackerProtectionEvaluator.Evaluate(torrent, policy, state, Now, true).ObservedSeedSeconds.Should().Be(first);
        state.EligibleSince = Now;
        torrent.SeedingTime += 3600;
        TrackerProtectionEvaluator.Observe(state, torrent, true, Now.AddMinutes(65), TimeSpan.FromMinutes(5));
        state.EligibleSince.Should().BeNull("only accounting continuity expires");
        TrackerProtectionEvaluator.Evaluate(torrent, policy, state, Now.AddMinutes(65), true).ObservedSeedSeconds.Should().Be(first + 3600);
        torrent.SeedingTime = 1;
        TrackerProtectionEvaluator.Observe(state, torrent, true, Now.AddMinutes(66), TimeSpan.FromMinutes(5));
        var result = TrackerProtectionEvaluator.Evaluate(torrent, policy, state, Now.AddMinutes(66), true);
        result.ObservedSeedSeconds.Should().Be(1);
        result.State.Should().Be("protected");
        state.EverSeeded.Should().BeTrue();
        Newtonsoft.Json.JsonConvert.SerializeObject(state).Should().NotContain("SeedSeconds").And.NotContain("ClientRatio");
    }

    [Fact]
    public void AccountingContinuityUsesTheConfiguredObservationGap()
    {
        var torrent = Torrent();
        var state = new ProtectionObservation();
        var gap = TimeSpan.FromSeconds(60);
        TrackerProtectionEvaluator.Observe(state, torrent, true, Now, gap);
        state.EligibleSince = Now;
        torrent.SeedingTime += 61;
        TrackerProtectionEvaluator.Observe(state, torrent, true, Now.AddSeconds(61), gap);
        state.EligibleSince.Should().BeNull();
        state.EligibleSince = Now.AddSeconds(61);
        torrent.SeedingTime += 60;
        TrackerProtectionEvaluator.Observe(state, torrent, true, Now.AddSeconds(121), gap);
        state.EligibleSince.Should().Be(Now.AddSeconds(61));
        TrackerProtectionEvaluator.Evaluate(torrent, new(), state, Now.AddSeconds(121), true).ObservedSeedSeconds.Should().Be(torrent.SeedingTime);
    }

    [Fact]
    public void CounterRecheckDoesNotEraseAnExistingPartialObligation()
    {
        var state = new ProtectionObservation { AddedOn = Torrent().AddedOn, MaximumDownloadPercent = 55 };
        TrackerProtectionEvaluator.Evaluate(Torrent(.05), new() { CompletionMode = "time", FulfillmentHours = 168 }, state, Now, true).State.Should().Be("protected");
    }

    [Fact]
    public void IncompleteEtaIsComparedWithLatestCompletionBoundary()
    {
        var torrent = Torrent(.5); torrent.Eta = 80 * 3600;
        var decision = TrackerProtectionEvaluator.Evaluate(torrent, new() { CompletionMode = "time", FulfillmentHours = 168 }, Observation(torrent), Now, true);
        decision.CompletionRisk.Should().Be("late"); decision.DeadlineRisk.Should().Be("unachievable");
        torrent.Eta = 3600;
        TrackerProtectionEvaluator.Evaluate(torrent, new() { CompletionMode = "time", FulfillmentHours = 168 }, Observation(torrent), Now, true).CompletionRisk.Should().Be("feasible");
    }

    [Theory]
    [InlineData("queuedUP")]
    [InlineData("pausedUP")]
    [InlineData("checkingUP")]
    public void NonSeedingObservationsKeepNativeTimeButCannotProvideActiveSeedingGrace(string stateName)
    {
        var torrent = Torrent(); torrent.State = stateName;
        var state = new ProtectionObservation
        {
            LastObserved = Now.AddMinutes(-5),
            HealthySeeding = true,
            AddedOn = torrent.AddedOn,
            CompletionOn = torrent.CompletionOn
        };
        TrackerProtectionEvaluator.Observe(state, torrent, true, Now, TimeSpan.FromMinutes(5));
        state.HealthySeeding.Should().BeFalse();
        var result = TrackerProtectionEvaluator.Evaluate(torrent, new() { RequireActiveSeedingDuringGrace = true }, state, Now, true);
        result.ObservedSeedSeconds.Should().Be(torrent.SeedingTime);
        result.State.Should().Be("protected");
    }

    [Fact]
    public void NonFiniteRatiosNeverClearAnObligation()
    {
        var torrent = Torrent(.5); torrent.Ratio = double.PositiveInfinity;
        TrackerProtectionEvaluator.Evaluate(torrent, new() { MinimumSeedHours = 192, AllowClientRatioClearance = true }, Observation(torrent), Now, true).State.Should().Be("unknown");
    }
    [Fact]
    public void ReaddedTorrentCannotInheritAccountingGrace()
    {
        var torrent = Torrent(seedHours: 0);
        var state = Observation(torrent);
        state.AddedOn = torrent.AddedOn - 1;
        TrackerProtectionEvaluator.Observe(state, torrent, true, Now, TimeSpan.FromMinutes(5));
        state.EligibleSince.Should().BeNull();
        state.AddedOn.Should().Be(torrent.AddedOn);
        TrackerProtectionEvaluator.Evaluate(torrent, new(), state, Now, true).ObservedSeedSeconds.Should().Be(0);
    }
    [Theory]
    [InlineData("added")]
    [InlineData("completion")]
    [InlineData("counter")]
    public void EvaluationCannotClearUsingEvidenceFromBeforeAReset(string change)
    {
        var torrent = Torrent(seedHours: 60);
        var state = Observation(torrent);
        var policy = new TrackerProtectionConfig { CompletionMode = "time", FulfillmentHours = 168 };
        TrackerProtectionEvaluator.Evaluate(torrent, policy, state, Now, true).State.Should().Be("eligible");
        if (change == "added") torrent.AddedOn++;
        if (change == "completion") torrent.CompletionOn++;
        if (change == "counter") torrent.SeedingTime = 1;
        var decision = TrackerProtectionEvaluator.Evaluate(torrent, policy, state, Now, true);
        decision.State.Should().Be("protected");
        decision.ObservedSeedSeconds.Should().Be(torrent.SeedingTime);
        state.EligibleSince.Should().Be(Now.AddHours(-2), "evaluation must not record observations");
    }

}

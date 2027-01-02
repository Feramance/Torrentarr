using Torrentarr.Core.Configuration;

namespace Torrentarr.Core.Models;

public sealed class ProtectionDecision
{
    public string ClientInstanceId { get; set; } = "";
    public string TorrentHash { get; set; } = "";
    public string TorrentName { get; set; } = "";
    public string Tracker { get; set; } = "";
    public int? TrackerStatus { get; set; }
    public string? TrackerMessage { get; set; }
    public bool TrackerMessageReported { get; set; }
    public string? TrackerCause { get; set; }
    public bool TrackerNetworkFailure { get; set; }
    public bool TrackerRegistrationLost { get; set; }
    public string State { get; set; } = "unknown";
    public string? UnknownReason { get; set; }
    public string? RecoveryStatus { get; set; }
    public bool RecoveryExcluded { get; set; }
    public DateTimeOffset? NextTrackerRetry { get; set; }
    public DateTimeOffset? IdleSeedingLimitAt { get; set; }
    public DateTimeOffset? AnnounceCooldownUntil { get; set; }
    public DateTimeOffset? ExpectedTrackerAnnounce { get; set; }
    public bool SeedingInProgress { get; set; }
    public bool TrackerReviewRequired { get; set; }
    public bool TrackerRegistrationRejected { get; set; }
    public string Reason { get; set; } = "Protection evidence is unavailable.";
    public double ObservedSeedSeconds { get; set; } = -1;
    public double RemainingSeedSeconds { get; set; } = -1;
    public double RequiredSeedSeconds { get; set; } = -1;
    public double? RatioClearsTimeAt { get; set; }
    // Derived policy/accounting allowance needed to present a current clearance estimate.
    public double? ClearanceGraceSeconds { get; set; }
    public DateTimeOffset? Deadline { get; set; }
    public DateTimeOffset? LatestRecoveryStart { get; set; }
    public DateTimeOffset? LatestCompletion { get; set; }
    public bool DeadlineMissed { get; set; }
    public DateTimeOffset? EstimatedCompletion { get; set; }
    public DateTimeOffset? EstimatedLocalClearance { get; set; }
    public string CompletionRisk { get; set; } = "none";
    public string DeadlineRisk { get; set; } = "none";
    public bool LocalEstimate { get; set; }
    public bool NativeStopLimitRisk { get; set; }
    public bool StoragePauseRisk { get; set; }
    // Distinguish never-triggered/disabled protection from a later cleared obligation.
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public bool? HnrObligationTriggered { get; set; }
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public double? HnrTriggerThresholdPercent { get; set; }

    // Transient source of a presentation decision, never serialized or used for authorization.
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public long? VerifiedAddedOn { get; set; }
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public string? VerifiedEndpointBinding { get; set; }

    public ProtectionDecision Copy() => (ProtectionDecision)MemberwiseClone();

    public string SeedAccountingDescription() => ObservedSeedSeconds < 0
        ? "Native seeding counter unavailable."
        : $"Client-reported seed={ObservedSeedSeconds:F0}s; remaining time requirement={RemainingSeedSeconds:F0}s (ratio/accounting requirements may still apply)";
}

public sealed class ProtectionObservation
{
    public long AddedOn { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? EndpointBinding { get; set; }
    public DateTimeOffset? LastObserved { get; set; }
    // Historical activity is a protective fact, not a local seeding counter.
    public bool EverSeeded { get; set; }
    public bool EverSeededOrTransferred { get; set; }
    public bool InvalidHistoricalEvidence { get; set; }
    public bool HealthySeeding { get; set; }
    public long CompletionOn { get; set; }
    public double MaximumDownloadPercent { get; set; }
    public string PolicyFingerprint { get; set; } = "";
    public DateTimeOffset? EligibleSince { get; set; }
    public double? PreviousRatioLimit { get; set; }
    public long? PreviousTimeLimit { get; set; }
    public long? PreviousInactiveTimeLimit { get; set; }
    public bool NativeLimitsObserved { get; set; }
    public string? NativeLimitAttempt { get; set; }
}

public static class TrackerProtectionEvaluator
{
    public static ProtectionDecision Evaluate(TorrentInfo torrent, TrackerProtectionConfig policy,
        ProtectionObservation observation, DateTimeOffset now, bool healthy, TimeSpan? maximumGap = null, bool checkingRequirements = false, double maximumDownloadPercent = 0)
    {
        if (!EvidenceMatches(observation, torrent))
            observation = new()
            {
                MaximumDownloadPercent = observation.AddedOn == torrent.AddedOn
                    ? Math.Max(observation.MaximumDownloadPercent, observation.CompletionOn > 0 && observation.CompletionOn <= now.ToUnixTimeSeconds() ? 100 : 0) : 0,
                EverSeeded = observation.AddedOn == torrent.AddedOn && observation.EverSeeded,
                EverSeededOrTransferred = observation.AddedOn == torrent.AddedOn && observation.EverSeededOrTransferred,
                InvalidHistoricalEvidence = observation.AddedOn == torrent.AddedOn && observation.InvalidHistoricalEvidence
            };
        var threshold = policy.DownloadThresholdPercent;
        var completionMode = policy.CompletionMode;
        var minimumRatio = policy.MinimumRatio;
        var requiredHours = completionMode == "ratio" ? 0 : policy.MinimumSeedHours;
        var required = requiredHours > 0 ? (requiredHours + policy.AdditionalSeedHours) * 3600 : 0;
        var result = new ProtectionDecision
        {
            ClientInstanceId = torrent.ClientInstanceId,
            TorrentHash = torrent.Hash,
            TorrentName = torrent.Name,
            ObservedSeedSeconds = torrent.SeedingTime >= 0 ? torrent.SeedingTime : -1,
            RemainingSeedSeconds = torrent.SeedingTime >= 0 ? Math.Max(0, required - torrent.SeedingTime) : -1,
            RequiredSeedSeconds = required,
            RatioClearsTimeAt = (completionMode is "or" or "ratio") && policy.AllowClientRatioClearance && minimumRatio > 0 ? minimumRatio : null
        };
        if (policy.Policy != "custom")
        {
            result.UnknownReason = "explicit-tracker-rules-required";
            result.Reason = "Named tracker presets are no longer supported; define the tracker requirements explicitly.";
            return result;
        }
        if (!policy.Enabled) { result.HnrObligationTriggered = false; result.State = "eligible"; result.RequiredSeedSeconds = 0; result.RemainingSeedSeconds = 0; result.Reason = "Protection is explicitly disabled."; return result; }
        if (!double.IsFinite(observation.MaximumDownloadPercent) || observation.MaximumDownloadPercent is < 0 or > 100
            || !double.IsFinite(maximumDownloadPercent) || maximumDownloadPercent is < 0 or > 100)
        {
            result.UnknownReason = "invalid-protection-evidence";
            result.Reason = "Saved protection evidence is invalid; preserving the torrent until it can be verified.";
            return result;
        }
        if (!double.IsFinite(torrent.Ratio) || torrent.Ratio < 0 || torrent.SeedingTime < 0
            || !double.IsFinite(torrent.Progress) || torrent.Progress < 0 || torrent.Progress > 1)
            return result;
        // Compare fractions to avoid rounding an exact threshold (for example 29%) below itself.
        var hasObligation = Math.Max(torrent.Progress, Math.Max(observation.MaximumDownloadPercent, maximumDownloadPercent) / 100) >= threshold / 100;
        var partial = torrent.Progress < 1 || torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase);
        // Crossing the threshold once creates an obligation even if a later recheck lowers progress.
        hasObligation |= observation.InvalidHistoricalEvidence || observation.EverSeeded || torrent.SeedingTime > 0
            || observation.CompletionOn > 0 || torrent.CompletionOn > 0;
        result.HnrObligationTriggered = hasObligation; result.HnrTriggerThresholdPercent = threshold;
        var ratioMet = minimumRatio > 0 && policy.AllowClientRatioClearance && double.IsFinite(torrent.Ratio) && torrent.Ratio >= minimumRatio;
        var seedMet = !partial && required > 0 && torrent.SeedingTime >= required;
        var meets = !hasObligation || !partial && (completionMode switch
        {
            "time" => seedMet,
            "ratio" => ratioMet,
            "and" => (required > 0 || minimumRatio > 0) && (required <= 0 || seedMet) && (minimumRatio <= 0 || ratioMet),
            "or" => seedMet || ratioMet,
            _ => false
        });
        if (meets && (ratioMet || !hasObligation))
            result.RemainingSeedSeconds = 0;
        var confirmedAt = maximumGap.HasValue ? observation.LastObserved : now;
        var continuous = !maximumGap.HasValue || confirmedAt is { } last && now >= last
            && now - last <= maximumGap.Value && observation.EligibleSince < last;
        result.State = "protected";
        result.Reason = partial ? "Partial download cannot clear through elapsed seeding time." : "Mandatory native seeding or accounting requirements remain unmet.";
        if (!hasObligation) { result.State = "eligible"; result.RequiredSeedSeconds = 0; result.Reason = "Download threshold has not been reached."; }
        else if (meets && healthy && (!policy.RequireActiveSeedingDuringGrace || IsActivelySeeding(torrent, now))
            && (checkingRequirements || continuous && observation.EligibleSince is { } since && confirmedAt >= since.AddMinutes(policy.AccountingGraceMinutes)))
        { result.State = "eligible"; result.Reason = "Configured native-client requirements and current tracker accounting grace met."; }
        else if (!healthy)
        {
            result.State = "unknown";
            result.UnknownReason = "tracker-accounting-unconfirmed";
            result.Reason = meets
                ? "Local requirements are met. Waiting for a healthy tracker response to confirm accounting."
                : "Local requirements remain unmet, and the tracker is not reporting healthy accounting.";
        }
        var remainingGrace = TimeSpan.FromMinutes(policy.AccountingGraceMinutes);
        if (meets && continuous && observation.EligibleSince is { } eligibleSince && confirmedAt is { } confirmed)
            remainingGrace = TimeSpan.FromTicks(Math.Max(0, (remainingGrace - (confirmed - eligibleSince)).Ticks));
        result.SeedingInProgress = result.State == "protected" && healthy && IsActivelySeeding(torrent, now);
        if (result.SeedingInProgress && required > 0 && completionMode == "time")
        {
            result.ClearanceGraceSeconds = remainingGrace.TotalSeconds;
            result.EstimatedLocalClearance = now.AddSeconds(result.RemainingSeedSeconds).Add(remainingGrace);
        }

        var hours = policy.FulfillmentHours;
        var start = policy.DeadlineStart == "completed" ? torrent.CompletionOn : torrent.AddedOn;
        if (hours.HasValue && start > 0 && start <= now.ToUnixTimeSeconds())
        {
            result.Deadline = DateTimeOffset.FromUnixTimeSeconds(start).AddHours(hours.Value);
            result.DeadlineMissed = hasObligation && result.State != "eligible" && now >= result.Deadline;
            result.LatestCompletion = result.Deadline.Value.AddSeconds(-required).AddMinutes(-policy.AccountingGraceMinutes).AddHours(-policy.RecoveryReserveHours);
            result.LatestRecoveryStart = result.Deadline.Value.AddSeconds(-result.RemainingSeedSeconds)
                .Subtract(remainingGrace).AddHours(-policy.RecoveryReserveHours);
            if (hasObligation && result.State != "eligible")
                result.DeadlineRisk = now.AddSeconds(result.RemainingSeedSeconds).Add(remainingGrace) > result.Deadline
                    ? "unachievable" : now >= result.LatestRecoveryStart ? "critical"
                    : now.AddHours(24) >= result.LatestRecoveryStart ? "warning" : "none";
            if (partial && hasObligation && result.State != "eligible" && !meets)
            {
                result.CompletionRisk = "unknown-eta";
                if (torrent.Eta > 0 && torrent.Eta < TimeSpan.FromDays(36500).TotalSeconds)
                {
                    result.EstimatedCompletion = now.AddSeconds(torrent.Eta);
                    result.CompletionRisk = result.EstimatedCompletion <= result.LatestCompletion ? "feasible" : "late";
                    if (result.EstimatedCompletion.Value.AddSeconds(required).AddMinutes(policy.AccountingGraceMinutes) > result.Deadline)
                        result.DeadlineRisk = "unachievable";
                    else if (result.CompletionRisk == "late" && result.DeadlineRisk == "none") result.DeadlineRisk = "warning";
                }
                if (result.CompletionRisk == "unknown-eta" && result.DeadlineRisk == "none") result.DeadlineRisk = "unknown-eta";
            }
        }
        result.Reason += $" Policy={policy.Policy}; threshold=>={threshold}%; partial={partial}; incomplete downloads are preserved; completion mode={completionMode}; ratio clearance enabled={policy.AllowClientRatioClearance}, required ratio={minimumRatio}; required native seed time={required:F0}s; healthy tracker={healthy}; accounting grace={policy.AccountingGraceMinutes}min, eligible since={observation.EligibleSince:O}.";
        return result;
    }

    public static void Observe(ProtectionObservation observation, TorrentInfo torrent, bool healthy, DateTimeOffset now,
        TimeSpan maximumGap)
    {
        var sameIncarnation = EvidenceMatches(observation, torrent);
        var validNative = torrent.SeedingTime >= 0 && double.IsFinite(torrent.Ratio) && torrent.Ratio >= 0
            && double.IsFinite(torrent.Progress) && torrent.Progress is >= 0 and <= 1;
        if (!sameIncarnation || !validNative || !healthy
            || observation.LastObserved is not { } last || now < last || now - last > maximumGap)
            observation.EligibleSince = null;

        if (observation.AddedOn != torrent.AddedOn)
        {
            observation.MaximumDownloadPercent = 0;
            observation.EverSeeded = false;
            observation.EverSeededOrTransferred = false;
            observation.InvalidHistoricalEvidence = false;
        }
        else if (observation.CompletionOn > 0 && observation.CompletionOn <= now.ToUnixTimeSeconds())
            observation.MaximumDownloadPercent = 100;
        observation.AddedOn = torrent.AddedOn;
        observation.EndpointBinding = torrent.EndpointBinding;
        if (HasObservedCompletion(torrent, now)) observation.MaximumDownloadPercent = 100;
        else if (double.IsFinite(torrent.Progress)) observation.MaximumDownloadPercent = Math.Max(observation.MaximumDownloadPercent, torrent.Progress * 100);
        observation.CompletionOn = torrent.CompletionOn;
        observation.EverSeeded |= torrent.SeedingTime > 0 || HasObservedCompletion(torrent, now);
        observation.EverSeededOrTransferred |= observation.EverSeeded || torrent.Ratio > 0;
        observation.HealthySeeding = healthy && validNative && IsActivelySeeding(torrent, now);
        observation.LastObserved = now;
    }

    public static bool HasObservedCompletion(TorrentInfo torrent, DateTimeOffset now)
        => torrent.AddedOn > 0 && torrent.AddedOn <= now.ToUnixTimeSeconds()
            && torrent.CompletionOn > 0 && torrent.CompletionOn <= now.ToUnixTimeSeconds();

    public static bool IsActivelySeeding(TorrentInfo torrent, DateTimeOffset now)
        => torrent.SeedingTime >= 0 && torrent.Progress >= 1
            && torrent.CompletionOn > 0 && torrent.CompletionOn <= now.ToUnixTimeSeconds()
            && torrent.State.ToLowerInvariant() is "uploading" or "stalledup" or "forcedup" or "seeding";

    private static bool EvidenceMatches(ProtectionObservation observation, TorrentInfo torrent)
        => observation.AddedOn == torrent.AddedOn && observation.CompletionOn == torrent.CompletionOn
            && observation.EndpointBinding == torrent.EndpointBinding;

}

using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal sealed class TrackerRetryState
{
    public long AddedOn { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttempt { get; set; }
    public string Status { get; set; } = "";
}

internal static class TrackerRecovery
{
    internal static bool RegistrationFailure(string? message) => SeedingService.TrackerMessageIndicatesDead(message);

    internal static bool TorrentRegistrationLost(int? status, string? message) =>
        TorrentTracker.IsFailureStatus(status) && message?.Trim().TrimEnd('.', '!').ToLowerInvariant() is
            ("unregistered torrent" or "torrent not registered" or "torrent is not registered"
            or "torrent not found" or "torrent has been deleted" or "torrent does not exist"
            or "this torrent does not exist" or "torrent not registered with this tracker"
            or "infohash not found" or "info hash not found");

    internal static HashSet<string> LostRegistrationHosts(IReadOnlyList<TorrentTracker> trackers) => trackers
        .Where(t => t.Tier >= 0).GroupBy(t => SeedingService.ExtractTrackerHost(t.Url))
        .Where(g => g.Key.Length > 0 && g.All(t => TorrentRegistrationLost(t.Status, t.Msg)))
        .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyList<TorrentTracker> WithoutLostRegistrations(IReadOnlyList<TorrentTracker> trackers)
    {
        var lost = LostRegistrationHosts(trackers);
        return lost.Count == 0 ? trackers : trackers.Where(t => t.Tier < 0 || !lost.Contains(SeedingService.ExtractTrackerHost(t.Url))).ToList();
    }

    internal static bool AllRegistrationsLost(IReadOnlyList<TorrentTracker>? trackers) =>
        trackers != null && trackers.Any(t => t.Tier >= 0) && trackers.Where(t => t.Tier >= 0)
            .All(t => SeedingService.ExtractTrackerHost(t.Url).Length > 0 && TorrentRegistrationLost(t.Status, t.Msg));

    private static bool Contains(string? message, string[] terms) => terms.Any(term =>
        message?.Contains(term, StringComparison.OrdinalIgnoreCase) == true);

    internal static bool RateLimited(string? message) => Contains(message, ["rate limit", "too many requests", "too many announces", "respect the min interval"]);

    internal static bool TerminalAccountRejection(string? message) => Contains(message,
        ["account banned", "account is banned", "account has been banned", "account disabled", "account is disabled", "account has been disabled", "disabled account"]);

    internal static bool IsRegistrationRejection(TorrentTracker tracker)
        => tracker.Tier >= 0 && IsRegistrationRejection(tracker.Status, tracker.Msg);

    internal static bool IsRegistrationRejection(int? status, string? message)
        => TorrentTracker.IsFailureStatus(status) && Diagnose(message).Cause switch
        {
            "registration" => true,
            "authentication" => TerminalAccountRejection(message),
            _ => false
        };

    internal static FailureDiagnosis Diagnose(string? message)
    {
        // An announce URL may contain a passkey but is not evidence that the tracker rejected credentials.
        message = DiagnosticText.Safe(message);
        // Credential wording can contain "unregistered" without rejecting the torrent itself.
        var cause = RateLimited(message) ? "rate-limit"
            : TerminalAccountRejection(message) || Contains(message, ["passkey", "invalid auth", "invalid key", "invalid token", "authentication", "banned"])
                || !RegistrationFailure(message) && Contains(message, ["unauthorized", "not authorized"]) ? "authentication"
            : Contains(message, ["peer limit", "peers on this torrent"]) ? "peer-limit"
            : RegistrationFailure(message) ? "registration"
            : Contains(message, ["host not found", "could not resolve", "name or service not known", "name resolution", "no such host"]) ? "dns"
            : Contains(message, ["timed out", "timeout"]) ? "timeout"
            : Contains(message, ["certificate", "ssl", "tls"]) ? "tls"
            : Contains(message, ["network is unreachable", "no route to host", "connection refused", "connection reset"]) ? "connection" : "unknown";
        return FailureDiagnostics.Create("tracker", "announce", cause, confidence: cause == "unknown" ? "unknown" : "reported");
    }

    private static DateTimeOffset? AnnounceTime(long? seconds) => seconds is > 0 and <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value) : null;

    private static DateTimeOffset ShiftCooldown(DateTimeOffset time, long seconds)
    {
        var utc = time.ToUniversalTime();
        if (seconds > 0 && utc > DateTimeOffset.MaxValue.AddSeconds(-seconds)) return DateTimeOffset.MaxValue;
        if (seconds < 0 && utc < DateTimeOffset.MinValue.AddSeconds(-seconds)) return DateTimeOffset.MinValue;
        return utc.AddSeconds(seconds);
    }

    private static string HostCooldownKey(string client, string host) =>
        MaintenancePersistence.Key(client, host, "tracker-announce-cooldown");

    private static IEnumerable<TrackerConfig> EquivalentRules(IEnumerable<TrackerConfig> rules, string host)
        => rules.Where(rule => rule.Aliases.Count > 0 && TrackerRules.Matches(rule, host));

    private static IEnumerable<string> CooldownHosts(TorrentarrDbContext db, string client,
        IEnumerable<TrackerConfig> equivalentRules, string host, DateTimeOffset now)
    {
        var rules = equivalentRules.ToArray();
        foreach (var configured in rules.SelectMany(TrackerRules.Hosts).Append(host).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return configured;
        // Before aliases were configured, a primary rule matching a subdomain recorded that actual host.
        // Look up only this client's persisted primary descendants; alternate hostnames remain exact.
        var prefix = client.ToUpperInvariant() + "|";
        const string suffix = "|tracker-announce-cooldown";
        foreach (var primary in rules.Select(rule => TrackerRules.Host(rule.Uri)).Where(value => value.Length > 0 && !value.Contains(':')).Distinct(StringComparer.Ordinal))
        {
            var end = "." + primary.ToUpperInvariant() + suffix;
            var keys = db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix) && row.Key.EndsWith(end)).Select(row => row.Key).ToArray();
            foreach (var key in keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal) && key.EndsWith(end, StringComparison.Ordinal)))
            {
                var observedHost = key[prefix.Length..^suffix.Length].ToLowerInvariant();
                if (!observedHost.Contains('|') && TrackerRules.HostMatches(observedHost, primary)
                    && MaintenancePersistence.Read<TrackerRetryState>(db, key).NextAttempt > now)
                    yield return observedHost;
            }
        }
    }

    internal static bool ResumeCooldownActive(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo torrent,
        IReadOnlyList<TorrentTracker> trackers, DateTimeOffset now)
    {
        var rules = TrackerRules.ForTorrent(config, torrent).ToArray();
        return trackers.Where(tracker => tracker.Tier >= 0)
            .Select(tracker => SeedingService.ExtractTrackerHost(tracker.Url)).Where(host => host.Length > 0)
            .SelectMany(host => CooldownHosts(db, torrent.ClientInstanceId, EquivalentRules(rules, host), host, now)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Any(host => MaintenancePersistence.Read<TrackerRetryState>(db, HostCooldownKey(torrent.ClientInstanceId, host)).NextAttempt > now)
            || trackers.Any(tracker => tracker.Tier >= 0 && AdvertisedCooldown(tracker) > now);
    }

    private static DateTimeOffset? AdvertisedCooldown(TorrentTracker tracker) =>
        new[] { AnnounceTime(tracker.MinAnnounce),
            TorrentTracker.IsFailureStatus(tracker.Status) || RateLimited(tracker.Msg) ? AnnounceTime(tracker.NextAnnounce) : null }.Max();

    internal static bool PermanentRejection(string? message) => RegistrationFailure(message) || TerminalAccountRejection(message)
        || Contains(message, ["unauthorized", "not authorized", "invalid passkey", "invalid auth", "invalid torrent pass",
            "unregistered passkey", "invalid key", "invalid token", "passkey is invalid", "authentication", "banned", "disabled account", "peer limit", "peers on this torrent"]);

    internal static string? ExclusionReason(TorrentarrConfig config, TorrentClientInstanceConfig settings, TorrentInfo torrent,
        bool requireTrackerRecovery = true)
    {
        if (settings.Disabled) return "The torrent client is disabled.";
        if (requireTrackerRecovery && !settings.TrackerRecoveryEnabled) return "Automatic tracker recovery is disabled for this client.";
        if (!config.IsOperationCurrent()) return "Waiting for the latest configuration to take effect.";
        if (torrent.IsAutomationExcluded()) return "A manual ignore or recovery hold tag excludes this torrent from automation.";
        if (settings.Maintenance.ExcludedCategories.Contains(torrent.Category, StringComparer.Ordinal))
            return $"Category '{DiagnosticText.Safe(torrent.Category)}' is excluded from automatic recovery.";
        var excludedTag = TorrentTags.MatchAny(torrent.Tags, settings.Maintenance.ExcludedTags);
        return excludedTag == null ? null : $"Tag '{DiagnosticText.Safe(excludedTag)}' excludes this torrent from automatic recovery.";
    }

    internal static async Task<bool> RecoverAsync(TorrentarrDbContext db, TorrentarrConfig config,
        TorrentClientInstanceConfig settings, ITorrentClient client, TorrentInfo torrent,
        IReadOnlyList<TorrentTracker> trackers, IReadOnlyList<ProtectionDecision> decisions,
        DateTimeOffset now, bool withinBudget, CancellationToken ct, ITorrentClientRegistry registry)
    {
        using var failureObservation = FailureObservation.Begin();
        var key = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "tracker-retry");
        var state = MaintenancePersistence.Read<TrackerRetryState>(db, key);
        if (state.AddedOn != torrent.AddedOn) state = new() { AddedOn = torrent.AddedOn };
        void Describe(string text, DateTimeOffset? next = null)
        {
            foreach (var decision in decisions) { decision.RecoveryStatus = text; decision.NextTrackerRetry = next ?? state.NextAttempt; }
        }
        if (ExclusionReason(config, settings, torrent) is { } exclusion)
        {
            foreach (var decision in decisions) decision.RecoveryExcluded = true;
            Describe(exclusion);
            return false;
        }

        var real = trackers.Where(t => t.Tier >= 0).ToArray();
        static IEnumerable<(int Tier, string Url, int Status, string Message, long? MinAnnounce, long? NextAnnounce)> Evidence(IEnumerable<TorrentTracker> rows)
            => rows.Where(t => t.Tier >= 0).Select(t => (t.Tier, t.Url, t.Status, t.Msg, t.MinAnnounce, t.NextAnnounce))
                .OrderBy(t => t.Url, StringComparer.Ordinal).ThenBy(t => t.Tier);
        var observedEvidence = Evidence(real).ToArray();
        var stopped = torrent.IsStopped || torrent.State.Contains("paused", StringComparison.OrdinalIgnoreCase);
        var hostClaims = new Dictionary<string, TrackerRetryState>();
        var applicableRules = TrackerRules.ForTorrent(config, torrent).ToArray();

        bool EquivalentAnnounceHealthy(TorrentTracker tracker)
        {
            var rules = applicableRules.Where(rule => TrackerRules.Matches(rule, SeedingService.ExtractTrackerHost(tracker.Url))).ToArray();
            return rules.Length > 0 && rules.All(rule => rule.Aliases.Count > 0
                && real.Any(other => other.Status == 2 && string.IsNullOrWhiteSpace(other.Msg)
                    && TrackerRules.Matches(rule, SeedingService.ExtractTrackerHost(other.Url))));
        }
        DateTimeOffset? notBefore = null;
        foreach (var group in real.GroupBy(t => SeedingService.ExtractTrackerHost(t.Url)).Where(g => g.Key.Length > 0))
        {
            var equivalentRules = EquivalentRules(applicableRules, group.Key).ToArray();
            var hosts = CooldownHosts(db, torrent.ClientInstanceId, equivalentRules, group.Key, now).Distinct(StringComparer.OrdinalIgnoreCase);
            var limited = group.Any(t => RateLimited(t.Msg));
            var advertised = group.Max(AdvertisedCooldown);
            var windowKey = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "tracker-cooldown-window:" + group.Key);
            var window = MaintenancePersistence.Read<TrackerRetryState>(db, windowKey);
            if (limited)
            {
                if (window.AddedOn != torrent.AddedOn || window.NextAttempt == null
                    || advertised > now && ShiftCooldown(advertised.Value, settings.TorrentScanIntervalSeconds) > window.NextAttempt)
                {
                    var expected = advertised > now ? advertised.Value : now.AddMinutes(10);
                    window = new() { AddedOn = torrent.AddedOn, NextAttempt = ShiftCooldown(expected, settings.TorrentScanIntervalSeconds) };
                    MaintenancePersistence.Write(db, windowKey, window);
                }
            }
            else if (window.NextAttempt.HasValue && group.All(t => t.Status == 2 && string.IsNullOrWhiteSpace(t.Msg)))
                await MaintenancePersistence.DeleteAsync(db, windowKey, ct);

            DateTimeOffset? groupCooldown = null;
            foreach (var host in hosts)
            {
                var hostKey = HostCooldownKey(torrent.ClientInstanceId, host);
                if (!hostClaims.TryGetValue(hostKey, out var cooldown))
                    hostClaims[hostKey] = cooldown = MaintenancePersistence.Read<TrackerRetryState>(db, hostKey);
                if (limited && (cooldown.NextAttempt == null || advertised > cooldown.NextAttempt))
                {
                    cooldown.NextAttempt = advertised > now.AddMinutes(10) ? advertised : now.AddMinutes(10);
                    MaintenancePersistence.Write(db, hostKey, cooldown);
                }
                var next = advertised > cooldown.NextAttempt || cooldown.NextAttempt == null ? advertised : cooldown.NextAttempt;
                if (next > groupCooldown || groupCooldown == null) groupCooldown = next;
            }
            if (groupCooldown > notBefore || notBefore == null) notBefore = groupCooldown;
            // Every equivalent announce contributes to the same decision. Never let a shorter alias
            // window conceal the actual shared cooldown or an endangered HnR deadline.
            var expectedAnnounce = new[] { limited && window.NextAttempt is { } until ? ShiftCooldown(until, -(long)settings.TorrentScanIntervalSeconds) : (DateTimeOffset?)null, groupCooldown }.Max();
            var effectiveWindow = expectedAnnounce is { } effectiveExpected ? ShiftCooldown(effectiveExpected, settings.TorrentScanIntervalSeconds) : (DateTimeOffset?)null;
            if (!stopped && effectiveWindow > now)
                foreach (var decision in decisions.Where(d => RateLimited(d.TrackerMessage)))
                {
                    var decisionHost = TrackerRules.Host(decision.Tracker);
                    if (decisionHost != group.Key && !applicableRules.Any(rule => TrackerRules.Host(rule.Uri) == decisionHost
                        && TrackerRules.Matches(rule, group.Key))) continue;
                    if (decision.AnnounceCooldownUntil == null || effectiveWindow > decision.AnnounceCooldownUntil)
                    {
                        decision.AnnounceCooldownUntil = effectiveWindow;
                        decision.ExpectedTrackerAnnounce = expectedAnnounce;
                    }
                }
        }
        if (real.Length > 0 && real.All(t => t.Status == 2 && string.IsNullOrWhiteSpace(t.Msg)))
        {
            await MaintenancePersistence.DeleteAsync(db, key, ct);
            state = new() { AddedOn = torrent.AddedOn };
        }
        var ownerKey = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "routine-pause");
        var owner = MaintenancePersistence.Read<PauseAttribution>(db, ownerKey);
        if (!stopped && owner.Owned && owner.Matches(torrent) && TorrentStateCommands.PendingCommand(db, torrent)?.Kind != TorrentStateCommands.RoutinePause)
            await MaintenancePersistence.DeleteAsync(db, ownerKey, ct);
        // Reannounce affects every tracker on the torrent, so never repeat a definitive rejection.
        if (real.Any(t => PermanentRejection(t.Msg)))
        {
            var cleanup = MaintenanceCoordinator.IsAutomatic(config, settings, MaintenanceOperation.UnregisteredCleanup)
                ? "Automatic cleanup is enabled; repair history and all removal protections must still clear."
                : "Unregistered cleanup is disabled or manual; enable its automatic policy to allow eligible cleanup.";
            Describe("Tracker rejected registration, credentials or peer limits; announce retries are withheld. " + cleanup);
            return false;
        }

        if (stopped && decisions.Any(d => d.State != "eligible"))
        {
            if (TorrentProcessor.IsFinishedPausedUpload(torrent)
                && CategoryRoutingHelper.ResolveProcessingCategory(config, torrent.Category, torrent.ClientInstanceId) != null)
            {
                Describe("Waiting for the torrent scan to verify finished-upload resume eligibility.");
                return false;
            }
            if (decisions.Any(d => d.StoragePauseRisk)
                || TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused)
                || FreeSpaceService.OwnsStoragePause(torrent, torrent.ClientInstanceId, db)
                || FreeSpacePauseGuard.IsTaglessMarked(db, torrent))
            { Describe("Torrentarr paused this torrent for storage. It will resume when the allocator can fit it above the configured reserve."); return false; }
            if (!settings.AutoResume)
            { Describe("Automatic resume is disabled for this torrent client."); return false; }
            if (!owner.Owned || !owner.Matches(torrent))
            { Describe("Paused torrent has no Torrentarr pause attribution; automatic resume withheld."); return false; }
            if (torrent.Progress < 1 && settings.FreeSpace.Any(m => m.Enabled))
            { Describe("Waiting for the free-space allocator before resuming."); return false; }
            if (decisions.Any(d => d.NativeStopLimitRisk))
            { Describe("Waiting for fresh inventory to confirm native stop limits are cleared."); return false; }
            if (notBefore > now)
            { Describe("Waiting for the tracker announce cooldown before resuming.", notBefore); return false; }
            var observedAt = DateTime.UtcNow.Ticks;
            var current = (await client.GetTorrentsAsync(cancellationToken: ct)).FirstOrDefault(t =>
                t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));
            if (current == null || !SeedingService.SameRemovalCandidate(torrent, current)
                || !(current.IsStopped || current.State.Contains("paused", StringComparison.OrdinalIgnoreCase))
                || current.ReportedRatioLimit != -1 || current.ReportedSeedingTimeLimit != -1
                || current.InactiveSeedingTimeLimit != -1 && !current.HasVerifiedNoInactiveSeedingTimeLimit
                || current.IsAutomationExcluded() || TorrentTags.Has(current.Tags, TorrentTags.FreeSpacePaused)
                || TorrentTags.MatchAny(current.Tags, settings.Maintenance.ExcludedTags) != null
                || !config.IsOperationCurrent())
            { Describe("Fresh torrent state does not permit automatic resume."); return false; }
            current.ClientInstanceId = torrent.ClientInstanceId;
            TrackerObservation.ResumeProof? resumeProof = null;
            async Task<bool> PrepareResumeAsync(CancellationToken token)
            {
                var latest = await SeedingService.ReadMutationTargetAsync(config, registry, client, current, token, exactRemovalCandidate: true);
                if (latest == null) return false;
                resumeProof = await TrackerObservation.ReadResumeProofAsync(client, latest, token);
                return true;
            }
            bool AuthorizeResume(TorrentInfo fresh)
            {
                var latestOwner = MaintenancePersistence.Read<PauseAttribution>(db, ownerKey);
                return latestOwner.Owned && latestOwner.Matches(fresh)
                    && fresh.ReportedRatioLimit == -1 && fresh.ReportedSeedingTimeLimit == -1
                    && (fresh.InactiveSeedingTimeLimit == -1 || fresh.HasVerifiedNoInactiveSeedingTimeLimit)
                    && settings.AutoResume && ExclusionReason(config, settings, fresh) == null
                    && resumeProof?.Allows(db, config, fresh, null, now) == true
                    && !resumeProof.Trackers.Any(t => t.Tier >= 0 && PermanentRejection(t.Msg));
            }
            Describe(await TorrentStateCommands.SetRunningAsync(db, config, registry, client, current, true, observedAt, ct,
                authorizeCurrent: AuthorizeResume, prepareEligibility: PrepareResumeAsync)
                ? "Resume requested; waiting for a fresh observation." : "Automatic resume was deferred or not confirmed.");
            return false;
        }
        if (stopped || torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase)
            || MaintenanceRecovery.IsErrorState(torrent, settings.Maintenance.ErrorRecovery))
        { Describe("Tracker retry is waiting for an active torrent."); return false; }
        var recoverable = real.Any(t => (TorrentTracker.IsFailureStatus(t.Status) || RateLimited(t.Msg)) && !EquivalentAnnounceHealthy(t));
        if (!recoverable)
        {
            foreach (var decision in decisions)
            {
                decision.RecoveryStatus = "No recoverable tracker failure observed.";
                if (decision.State != "protected" || decision.TrackerStatus != 2) continue;
                decision.RecoveryStatus = torrent.Progress < 1 ? "Waiting for download completion before seeding credit can accrue."
                    : TrackerProtectionEvaluator.IsActivelySeeding(torrent, now)
                        ? "Seeding toward the configured requirements; tracker-account clearance is unverified."
                        : $"Waiting for the client to start seeding. Current state: {DiagnosticText.Safe(torrent.State)}.";
            }
            return false;
        }
        if (!client.Capabilities.Reannounce) { Describe("Client does not support tracker reannounce."); return false; }
        var routineCooldown = decisions.Max(d => d.AnnounceCooldownUntil);
        if (notBefore > now || routineCooldown > now)
        {
            Describe("Tracker announce cooldown is active; waiting for the scheduled announce.",
                new[] { routineCooldown, notBefore, state.NextAttempt }.Max());
            return false;
        }
        if (state.NextAttempt > now) { Describe(state.Status); return false; }
        if (!withinBudget) { Describe("Waiting for the next automatic tracker retry budget."); return false; }
        ct.ThrowIfCancellationRequested();
        var retryTarget = await SeedingService.ReadMutationTargetAsync(config, registry, client, torrent, ct);
        if (retryTarget == null || TorrentStateCommands.IsPaused(retryTarget)
            || retryTarget.State.Contains("checking", StringComparison.OrdinalIgnoreCase)
            || MaintenanceRecovery.IsErrorState(retryTarget, settings.Maintenance.ErrorRecovery)
            || settings.Maintenance.ExcludedCategories.Contains(retryTarget.Category, StringComparer.Ordinal)
            || TorrentTags.MatchAny(retryTarget.Tags, settings.Maintenance.ExcludedTags) != null)
        { Describe("Tracker retry deferred because current torrent identity or state could not be verified."); return false; }
        List<TorrentTracker> freshTrackers;
        try { freshTrackers = await TrackerObservation.ReadAsync(client, retryTarget, ct); }
        catch (NativeTorrentAbsentException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { Describe("Tracker retry deferred because current tracker evidence could not be verified."); return false; }
        if (freshTrackers.Any(t => t.Tier >= 0 && SeedingService.ExtractTrackerHost(t.Url).Length == 0)
            || !observedEvidence.SequenceEqual(Evidence(freshTrackers)))
        { Describe("Tracker retry deferred because current tracker evidence changed; waiting for a fresh inspection."); return false; }
        var finalTarget = await SeedingService.ReadMutationTargetAsync(config, registry, client, retryTarget, ct);
        if (finalTarget == null || TorrentStateCommands.IsPaused(finalTarget)
            || finalTarget.State.Contains("checking", StringComparison.OrdinalIgnoreCase)
            || MaintenanceRecovery.IsErrorState(finalTarget, settings.Maintenance.ErrorRecovery)
            || ExclusionReason(config, settings, finalTarget) != null)
        { Describe("Tracker retry deferred because current torrent identity or state could not be verified."); return false; }
        // The host serializes observations per client, but claim all tracker-wide rows atomically before dispatch.
        // This retains the cooldown on cancellation or an uncertain native reply and never holds a DB transaction over network I/O.
        using (var transaction = db.Database.IsRelational() ? db.Database.BeginTransaction() : null)
        {
            state = MaintenancePersistence.Read<TrackerRetryState>(db, key);
            if (state.AddedOn != torrent.AddedOn) state = new() { AddedOn = torrent.AddedOn };
            var currentClaims = hostClaims.Keys.ToDictionary(hostKey => hostKey, hostKey => MaintenancePersistence.Read<TrackerRetryState>(db, hostKey));
            var latestCooldown = currentClaims.Values.Select(c => c.NextAttempt).Append(state.NextAttempt).Max();
            if (latestCooldown > now) { Describe("Another tracker retry is already scheduled.", latestCooldown); return false; }
            state.Attempts = Math.Min(state.Attempts + 1, 4);
            state.NextAttempt = now.AddMinutes(Math.Min(60, 10 * Math.Pow(2, state.Attempts - 1)));
            state.Status = "Announce requested; waiting for a fresh successful tracker response.";
            MaintenancePersistence.Write(db, key, state);
            foreach (var claim in currentClaims)
            {
                claim.Value.NextAttempt = now.AddMinutes(10);
                MaintenancePersistence.Write(db, claim.Key, claim.Value);
            }
            transaction?.Commit();
        }
        try
        {
            if (!await client.ReannounceTorrentsAsync([torrent.Hash], ct))
                state.Status = "Client did not confirm tracker retry; waiting for the next attempt. " + failureObservation.Failure?.Summary;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { state.Status = $"Tracker retry failed: {DiagnosticText.Error(ex)}; waiting for the next attempt."; }
        MaintenancePersistence.Write(db, key, state);
        Describe(state.Status);
        return true;
    }
}

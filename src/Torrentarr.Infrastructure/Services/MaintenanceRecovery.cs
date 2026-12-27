using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Newtonsoft.Json;

namespace Torrentarr.Infrastructure.Services;

public sealed class RecoveryIncident
{
    public string TorrentName { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTimeOffset? RequestExpiresAt { get; set; }
    public string Stage { get; set; } = "new";
    public DateTimeOffset? RequestedAt { get; set; }
    public bool? DispatchConfirmed { get; set; }
    public DateTimeOffset? CheckingAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? FailureSince { get; set; }
    public DateTimeOffset? LastObserved { get; set; }
    public DateTimeOffset? HealthySince { get; set; }
    public int Attempts { get; set; }
    public long AddedOn { get; set; }
    public string? EndpointBinding { get; set; }
}

internal sealed class RegistrationObservation
{
    public long AddedOn { get; set; }
    public string? EndpointBinding { get; set; }
    public string TrackerKey { get; set; } = "";
    public DateTimeOffset FirstRejected { get; set; }
    public DateTimeOffset LastRejected { get; set; }
}

public static class MaintenanceRecovery
{
    public static bool IsError(TorrentInfo torrent, MaintenanceConfig cfg) => cfg.ErrorRecovery.States.Any(s => torrent.State.Equals(s, StringComparison.OrdinalIgnoreCase));
    internal static bool MatchesUnregistered(TorrentTracker tracker, UnregisteredMaintenanceConfig config)
        => TrackerRecovery.IsRegistrationRejection(tracker)
            && (TrackerRecovery.TerminalAccountRejection(tracker.Msg)
                || config.Messages.Any(message => !string.IsNullOrWhiteSpace(message)
                    && SeedingService.MatchesTrackerMessage(tracker.Msg!, message)));

    internal static string RegistrationTrackerKey(TorrentTracker tracker)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tracker.Url)));

    internal static bool RegistrationStillRejected(IEnumerable<TorrentTracker> trackers, UnregisteredMaintenanceConfig config, string trackerKey)
        => !HealthyTracker(trackers) && trackers.Any(t => MatchesUnregistered(t, config) && RegistrationTrackerKey(t) == trackerKey);

    private static string RegistrationKey(TorrentInfo torrent)
        => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "tracker-registration");

    internal static RegistrationObservation ReadRegistration(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var state = MaintenancePersistence.Read<RegistrationObservation>(db, RegistrationKey(torrent));
        return RegistrationIdentityMatches(state, torrent) ? state : new();
    }

    internal static bool TryReadRegistrationForVerification(TorrentarrDbContext db, TorrentInfo torrent, out RegistrationObservation state)
    {
        state = new();
        try
        {
            var raw = MaintenancePersistence.Read<RegistrationObservation>(db, RegistrationKey(torrent));
            if (raw.TrackerKey == null) return false;
            // Unknown identity cannot disprove a recent rejection; only a known different endpoint or incarnation can.
            if (!(!string.IsNullOrWhiteSpace(raw.EndpointBinding) && !string.IsNullOrWhiteSpace(torrent.EndpointBinding) && raw.EndpointBinding != torrent.EndpointBinding
                || raw.AddedOn > 0 && torrent.AddedOn > 0 && raw.AddedOn != torrent.AddedOn)) state = raw;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
    }

    private static bool RegistrationIdentityMatches(RegistrationObservation state, TorrentInfo torrent)
        => torrent.AddedOn > 0 && !string.IsNullOrEmpty(torrent.EndpointBinding)
            && state.AddedOn == torrent.AddedOn && state.EndpointBinding == torrent.EndpointBinding;

    internal static async Task ObserveRegistrationAsync(TorrentarrDbContext db, TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers,
        UnregisteredMaintenanceConfig config, DateTimeOffset now, CancellationToken ct)
    {
        if (torrent.AddedOn <= 0 || string.IsNullOrEmpty(torrent.EndpointBinding)) return;
        var key = RegistrationKey(torrent);
        var prior = MaintenancePersistence.Read<RegistrationObservation>(db, key);
        if (now < prior.LastRejected) return;
        var sameIdentity = RegistrationIdentityMatches(prior, torrent);
        var state = sameIdentity ? prior : new();
        var healthy = HealthyTracker(trackers);
        var rejected = healthy ? [] : trackers.Where(t => MatchesUnregistered(t, config))
            .Select(RegistrationTrackerKey).Order(StringComparer.Ordinal).ToArray();
        if (rejected.Length == 0)
        {
            if (prior.TrackerKey.Length > 0 && (!sameIdentity || healthy || now - prior.LastRejected > TimeSpan.FromMinutes(6) || trackers.Any(t => t.Tier >= 0
                && RegistrationTrackerKey(t) == prior.TrackerKey && !string.IsNullOrWhiteSpace(t.Msg))))
                await MaintenancePersistence.DeleteAsync(db, key, ct);
            return;
        }
        if (now <= state.LastRejected) return;
        if (!rejected.Contains(state.TrackerKey) || now - state.LastRejected > TimeSpan.FromMinutes(6))
            state = new() { AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, TrackerKey = rejected[0], FirstRejected = now };
        state.LastRejected = now;
        MaintenancePersistence.Write(db, key, state);
    }

    internal static bool RegistrationConfirmed(RegistrationObservation state, ErrorRecoveryConfig config, DateTimeOffset now)
        => state.TrackerKey.Length > 0 && state.LastRejected > state.FirstRejected
            && state.LastRejected - state.FirstRejected >= TimeSpan.FromMinutes(config.SustainedFailureMinutes)
            && now >= state.LastRejected && now - state.LastRejected <= TimeSpan.FromMinutes(6);

    internal static bool ShouldParkIncomplete(TorrentInfo torrent, UnregisteredMaintenanceConfig config)
        => config.ParkIncomplete && double.IsFinite(torrent.Progress) && torrent.Progress is >= 0 and < 1;

    internal static bool CanParkDownload(TorrentInfo torrent) => torrent.State is "downloading" or "stalledDL" or "metaDL"
        && torrent.ReportedDownloadSpeed == 0 && !torrent.SuperSeeding
        && !torrent.IsAutomationExcluded();

    internal static bool CanRetireRejectedEntry(TorrentInfo torrent) => StalledUploadTracker.HasVerifiedIdlePayload(torrent)
        && torrent.ObservedConnectedLeechers == 0 && torrent.ObservedConnectedSeeds == 0 && !torrent.SuperSeeding
        && !torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase);
    public static bool HealthyTracker(IEnumerable<TorrentTracker> trackers) => trackers.Any(t => t.Tier >= 0 && t.Status == 2 && string.IsNullOrWhiteSpace(t.Msg));
    private static string Key(TorrentInfo torrent, string kind)
        => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, torrent.EndpointBinding == null
            ? "recovery:" + kind : "endpoint:" + torrent.EndpointBinding + "|recovery:" + kind);

    public static RecoveryIncident Read(TorrentarrDbContext db, TorrentInfo torrent, string kind)
    {
        var key = Key(torrent, kind);
        var legacy = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "recovery:" + kind);
        var data = db.MaintenanceState.AsNoTracking().Where(s => s.Key == key || s.Key == legacy)
            .OrderByDescending(s => s.Key == key).Select(s => s.Data).FirstOrDefault();
        return data == null ? new() : ReadIncident(JsonConvert.DeserializeObject<RecoveryIncident>(data)
            ?? throw new InvalidDataException("Invalid maintenance state; refusing to discard protection evidence."), torrent);
    }

    private static bool DifferentEndpoint(RecoveryIncident state, TorrentInfo torrent)
        => state.EndpointBinding != null && torrent.EndpointBinding != null && state.EndpointBinding != torrent.EndpointBinding;

    private static RecoveryIncident ReadIncident(RecoveryIncident state, TorrentInfo torrent)
    {
        if (DifferentEndpoint(state, torrent) || state.AddedOn > 0 && torrent.AddedOn > 0 && state.AddedOn != torrent.AddedOn)
            return new();
        if ((state.EndpointBinding != torrent.EndpointBinding || torrent.EndpointBinding != null && (state.AddedOn <= 0 || torrent.AddedOn <= 0))
            && (state.Stage != "new" || state.Attempts > 0 || state.RequestedAt.HasValue || state.CompletedAt.HasValue))
        {
            // Old, unbound evidence may represent an undiscovered accepted recheck, but cannot prove completion.
            return new()
            {
                Stage = "unconfirmed",
                Attempts = Math.Max(1, state.Attempts),
                RequestedAt = state.RequestedAt,
                RequestExpiresAt = state.RequestExpiresAt,
                AddedOn = state.AddedOn,
                EndpointBinding = state.EndpointBinding
            };
        }
        return state;
    }

    internal static Task<bool> ObserveAsync(TorrentarrDbContext db, TorrentInfo torrent, string kind, bool error,
        ErrorRecoveryConfig cfg, DateTimeOffset now, CancellationToken ct, ILogger? logger = null, IOperationalIssueReporter? issues = null,
        string instance = "")
        => SqliteWriteRetry.RunAsync(db, "save recovery observation", token =>
        {
            token.ThrowIfCancellationRequested();
            Observe(db, torrent, kind, error, cfg, now);
            return Task.FromResult(true);
        }, ct, logger, issues, instance, torrent.ClientInstanceId);

    public static void Observe(TorrentarrDbContext db, TorrentInfo torrent, string kind, bool error, ErrorRecoveryConfig cfg, DateTimeOffset now)
    {
        using var transaction = db.Database.BeginTransaction();
        var state = Read(db, torrent, kind);
        if (state.LastObserved > now) return;
        state.AddedOn = torrent.AddedOn;
        state.EndpointBinding = torrent.EndpointBinding;
        state.TorrentName = torrent.Name;
        var contiguous = state.LastObserved is { } last && now >= last && now - last <= TimeSpan.FromMinutes(6);
        if (state.CompletedAt.HasValue && state.Stage is "checking" or "requested")
        { state.Stage = "checked"; state.DispatchConfirmed = true; }
        if (state.Stage is "requested" or "checking" && state.RequestedAt.HasValue && state.CompletedAt == null
            && now - state.RequestedAt > TimeSpan.FromMinutes(cfg.RecheckTimeoutMinutes))
            state.Stage = "unconfirmed";
        if (state.Stage != "unconfirmed" && state.CompletedAt == null && torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase) && state.RequestedAt.HasValue)
        { state.CheckingAt ??= now; state.Stage = "checking"; state.DispatchConfirmed = true; }
        else if (state.Stage != "unconfirmed" && state.CheckingAt.HasValue && state.CompletedAt == null)
        { state.CompletedAt = now; state.Stage = "checked"; state.DispatchConfirmed = true; }
        if (state.Stage is "requested" or "checking" && state.RequestedAt.HasValue && state.CompletedAt == null
            && now - state.RequestedAt > TimeSpan.FromMinutes(cfg.RecheckTimeoutMinutes))
            state.Stage = "unconfirmed";
        if (error)
        {
            state.HealthySince = null;
            if (state.CompletedAt.HasValue)
            { if (!contiguous) state.FailureSince = now; state.FailureSince ??= now; state.Stage = "recurring"; }
        }
        else if (state.Stage is not ("checking" or "requested") && !torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase))
        {
            state.FailureSince = null;
            if (!contiguous) state.HealthySince = now;
            state.HealthySince ??= now;
            if (now - state.HealthySince >= TimeSpan.FromMinutes(cfg.HealthyResetMinutes)) state = new();
        }
        state.LastObserved = now;
        state.AddedOn = torrent.AddedOn;
        state.EndpointBinding = torrent.EndpointBinding;
        MaintenancePersistence.Write(db, Key(torrent, kind), state);
        transaction.Commit();
    }

    internal static bool RequiresDispatchVerification(RecoveryIncident state)
        => state.Stage == "unconfirmed" || state.Stage == "requested" && state.DispatchConfirmed != true;

    private static bool RequiresRecoveryVerification(RecoveryIncident state)
        => state.Stage == "rejected" || RequiresDispatchVerification(state);

    internal static string DescribeRecovery(RecoveryIncident state, ErrorRecoveryConfig cfg, DateTimeOffset now)
    {
        if (state.HealthySince is { } healthy)
            return $"Fresh healthy observations are clearing the incident. Earliest reset: {healthy.AddMinutes(cfg.HealthyResetMinutes):O}; gaps or a renewed error restart the grace period.";
        if (state.Stage is "requested" or "checking")
        {
            var deadline = state.RequestExpiresAt ?? state.RequestedAt?.AddMinutes(cfg.RecheckTimeoutMinutes);
            var pending = RequiresDispatchVerification(state) ? "Recheck dispatch and completion are not yet verified" : "Recheck completion is not yet verified";
            return $"{pending} (stage={state.Stage}, deadline={deadline:O}). Wait for observed completion; do not dispatch another recheck.";
        }
        if (state.Stage == "unconfirmed")
            return "No recheck completion was observed before its timeout. A rapid check may have finished between scans; retain the torrent until fresh healthy evidence or verified recovery, and inspect the client if the error persists.";
        if (state.Stage == "recurring" && state.FailureSince is { } failed && cfg.Outcome == "recycle")
            return $"Error recurred after observed completion. Earliest cleanup reevaluation: {failed.AddMinutes(cfg.SustainedFailureMinutes):O}; fresh protection and file evidence remain required.";
        if (state.Attempts >= cfg.MaxRepairAttempts)
            return "Configured repair attempt limit reached; keep the torrent for inspection until verified recovery or a configuration change.";
        if (state.RequestedAt is { } requested && requested.AddMinutes(cfg.RetryMinutes) > now)
            return $"Waiting for the configured recheck retry interval until {requested.AddMinutes(cfg.RetryMinutes):O}.";
        return state.Reason.Length > 0 ? state.Reason : "Wait for the next eligible recovery scan; unresolved recovery never authorizes removal.";
    }

    public static bool CanRecycle(RecoveryIncident state, ErrorRecoveryConfig cfg, DateTimeOffset now)
        => state.Stage == "recurring" && state.CompletedAt.HasValue && state.FailureSince.HasValue
            && now - state.FailureSince >= TimeSpan.FromMinutes(cfg.SustainedFailureMinutes)
            && state.LastObserved is { } observed && now >= observed && now - observed <= TimeSpan.FromMinutes(6);

    internal static string? EscalationReceipt(RecoveryIncident state, TorrentInfo torrent, ErrorRecoveryConfig cfg, DateTimeOffset now)
    {
        if (cfg.Outcome != "recycle" || torrent.AddedOn <= 0 || state.AddedOn != torrent.AddedOn
            || state.EndpointBinding != torrent.EndpointBinding || state.Attempts <= 0 || !CanRecycle(state, cfg, now)
            || state.CompletedAt > state.FailureSince || state.FailureSince > state.LastObserved) return null;
        // Refreshing a continuous observation does not create another incident; a new attempt,
        // completed check or renewed failure must obtain its own review.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
        {
            Client = torrent.ClientInstanceId.ToUpperInvariant(),
            Hash = torrent.Hash.ToUpperInvariant(),
            torrent.Category,
            state.AddedOn,
            state.EndpointBinding,
            state.Attempts,
            state.RequestedAt,
            state.CheckingAt,
            state.CompletedAt,
            state.FailureSince
        }))));
    }

    public static async Task<bool> RequestAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInfo torrent, string kind, ErrorRecoveryConfig cfg, CancellationToken ct)
        => (await RequestWithResultAsync(db, config, registry, client, torrent, kind, cfg, ct)).Success;

    private static bool RecheckStillEligible(TorrentarrConfig config, ITorrentClientRegistry registry, ITorrentClient client,
        TorrentInfo torrent, string kind)
    {
        if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || !ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), client)
            || config.GetTorrentClient(torrent.ClientInstanceId) is not { Disabled: false } settings
            || ConfigValidationHelper.IsConflictingSpecialCategory(config, torrent.Category)
            || torrent.IsAutomationExcluded() || torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase)
            || !client.Capabilities.Recheck || torrent.AddedOn <= 0
            || settings.Maintenance.ExcludedCategories.Contains(torrent.Category, StringComparer.Ordinal)
            || TorrentTags.MatchAny(torrent.Tags, settings.Maintenance.ExcludedTags) != null)
            return false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (torrent.AddedOn > now || now - torrent.AddedOn < config.Settings.IgnoreTorrentsYoungerThan) return false;
        if (kind == "ExplicitRecheck")
            return CategoryPathHelper.MatchesSpecialCategory(torrent.Category, config.Settings.RecheckCategory);
        if (!Enum.TryParse<MaintenanceOperation>(kind, out var operation)
            || !MaintenanceRequirements.Enabled(operation, settings.Maintenance)
            || !MaintenanceCoordinator.IsCategoryAndTagInScope(torrent, settings, config, operation)
            || !MaintenanceCoordinator.IsOperationScope(torrent, settings.Maintenance, operation)
            || now - torrent.AddedOn < settings.Maintenance.MinimumTorrentAgeMinutes * 60L)
            return false;
        return operation switch
        {
            MaintenanceOperation.ErrorRecovery => IsError(torrent, settings.Maintenance) && settings.Maintenance.ErrorRecovery.MaxPerRun > 0,
            MaintenanceOperation.RepairPaused => (torrent.IsStopped || torrent.State.Contains("paused", StringComparison.OrdinalIgnoreCase))
                && double.IsFinite(torrent.Progress) && torrent.Progress is >= 0 and < 1
                && settings.Maintenance.Repair.RecheckIncomplete && settings.Maintenance.Repair.MaxPerRun > 0,
            _ => false
        };
    }

    internal static bool HasPendingRecheck(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var prefix = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "");
        return db.MaintenanceState.AsNoTracking().Where(s => s.Key.StartsWith(prefix) && s.Key.Contains("|recovery:")).Select(s => s.Key)
            .ToList().Select(key => key.Split("|recovery:")[1]).Distinct()
            .Select(kind => Read(db, torrent, kind))
            .Any(s => s is { Stage: "requested" or "checking" or "unconfirmed", RequestedAt: not null, CompletedAt: null }
                && DateTimeOffset.UtcNow < (s.RequestExpiresAt ?? s.RequestedAt.Value.AddHours(1)));
    }

    public static async Task<SafeDeletionResult> RequestWithResultAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInfo torrent, string kind, ErrorRecoveryConfig cfg, CancellationToken ct,
        Func<TorrentInfo, CancellationToken, Task<bool>>? authorizeProtection = null)
    {
        using var operation = config.BeginOperation();
        var key = Key(torrent, kind);
        SafeDeletionResult HoldResult(string reason, bool incomplete = false)
            => new(false, true, 0, reason, Deferred: true) { VerificationIncomplete = incomplete };
        if (!RecheckStillEligible(config, registry, client, torrent, kind))
            return new(false, true, 0, "Recheck deferred: torrent identity, configuration or repair eligibility is unverified.", Deferred: true);
        if ((await client.GetTorrentsAsync(cancellationToken: ct)).Any(t => t.State.Contains("checking", StringComparison.OrdinalIgnoreCase)))
            return HoldResult("Another recheck is active on this client; retry after it completes.", RequiresRecoveryVerification(Read(db, torrent, kind)));
        // Retry only the local admission transaction, never the remote recheck.
        (string? Previous, string? Claim, SafeDeletionResult? Deferred) claim;
        try
        {
            claim = await SqliteWriteRetry.RunAsync(db, "claim recovery recheck", async token =>
            {
                using var transaction = db.Database.BeginTransaction();
                var previousClaim = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
                    .Select(row => row.Data).SingleOrDefaultAsync(token);
                var state = Read(db, torrent, kind);
                var unreadableSibling = false;
                (string? Previous, string? Claim, SafeDeletionResult? Deferred) Hold(string reason)
                    => (previousClaim, null, HoldResult(reason, unreadableSibling || RequiresRecoveryVerification(state)));
                var prefix = torrent.ClientInstanceId.ToUpperInvariant() + "|";
                var records = db.MaintenanceState.AsNoTracking().Where(s => s.Key.StartsWith(prefix) && s.Key.Contains("|recovery:")).ToList();
                var currentHash = torrent.Hash.ToUpperInvariant();
                var active = records.GroupBy(s => (Hash: s.Key.Split('|')[1], Kind: s.Key.Split("|recovery:")[1]))
                    .Where(g => g.Key.Hash != currentHash || g.Key.Kind != kind).Any(g =>
                    {
                        try
                        {
                            if (g.Key.Hash == currentHash)
                                return Read(db, torrent, g.Key.Kind).Stage is "requested" or "checking" or "unconfirmed";
                            var currentKey = prefix + g.Key.Hash + (torrent.EndpointBinding == null ? "" : "|endpoint:" + torrent.EndpointBinding) + "|recovery:" + g.Key.Kind;
                            var record = g.FirstOrDefault(s => s.Key == currentKey) ?? g.FirstOrDefault(s => s.Key.Split('|').Length == 3);
                            if (record == null) return false;
                            var incident = JsonConvert.DeserializeObject<RecoveryIncident>(record.Data)
                                ?? throw new InvalidDataException("Invalid recovery receipt.");
                            return incident is { Stage: "requested" or "checking", CompletedAt: null, RequestedAt: not null }
                                && !DifferentEndpoint(incident, torrent)
                                && DateTimeOffset.UtcNow < (incident.RequestExpiresAt ?? incident.RequestedAt.Value.AddHours(1));
                        }
                        catch (Exception ex) when (ex is JsonException or InvalidDataException)
                        {
                            // Another unreadable exact claim may represent an undiscovered native recheck.
                            unreadableSibling = true;
                            return true;
                        }
                    });
                if (active || TorrentStateCommands.PendingCommand(db, torrent) != null
                    || state.Stage is "requested" or "checking" or "unconfirmed"
                    || kind == "ExplicitRecheck" && state.Stage is not ("new" or "rejected"))
                    return Hold(unreadableSibling ? "Recheck deferred: another recovery receipt is unreadable. Verify its outcome before dispatch."
                        : "Recheck deferred: a recovery claim is active or its outcome is unconfirmed.");
                if (!client.Capabilities.Recheck)
                    return Hold("Recheck deferred: this client does not support rechecks.");
                if (state.Attempts >= cfg.MaxRepairAttempts)
                    return Hold("Recheck deferred: the repair attempt limit has been reached; keep the torrent for inspection.");
                if (state.RequestedAt is { } previous && DateTimeOffset.UtcNow - previous < TimeSpan.FromMinutes(cfg.RetryMinutes))
                    return Hold("Recheck deferred: waiting for the configured retry interval.");
                // A durable claim prevents workers and maintenance from submitting the same check.
                state.AddedOn = torrent.AddedOn;
                state.EndpointBinding = torrent.EndpointBinding;
                state.CheckingAt = null; state.CompletedAt = null; state.FailureSince = null; state.HealthySince = null;
                state.Attempts++; state.RequestedAt = DateTimeOffset.UtcNow; state.RequestExpiresAt = DateTimeOffset.UtcNow.AddMinutes(cfg.RecheckTimeoutMinutes); state.TorrentName = torrent.Name; state.Stage = "requested";
                state.DispatchConfirmed = false;
                var claimed = JsonConvert.SerializeObject(state);
                MaintenancePersistence.Write(db, key, state); transaction.Commit();
                return (Previous: previousClaim, Claim: (string?)claimed, Deferred: (SafeDeletionResult?)null);
            }, ct);
        }
        catch (SqliteWriteBusyException)
        {
            return HoldResult("Recheck deferred: SQLite remained busy before dispatch. Retry on the next recovery scan.", incomplete: true);
        }
        if (claim.Deferred != null) return claim.Deferred;
        var previousClaim = claim.Previous;
        var claimed = claim.Claim!;
        async Task<SafeDeletionResult> NotSentAsync(string reason, bool incomplete = false)
        {
            var restored = await MaintenancePersistence.FinishClaimAsync(db, key, claimed, previousClaim);
            return HoldResult(reason, incomplete || !restored || RequiresRecoveryVerification(Read(db, torrent, kind)));
        }

        bool checking;
        TorrentInfo? current;
        try
        {
            // The local claim can wait behind a writer. Nothing from before that wait
            // authorizes rechecking a replacement or a torrent that now opts out.
            checking = (await client.GetTorrentsAsync(cancellationToken: ct)).Any(t => t.State.Contains("checking", StringComparison.OrdinalIgnoreCase));
            current = checking ? null : await SeedingService.ReadMutationTargetAsync(config, registry, client, torrent, ct, exactRemovalCandidate: true);
            if (current != null && authorizeProtection != null)
            {
                if (!RecheckStillEligible(config, registry, client, current, kind) || current.Tags != torrent.Tags)
                    return await NotSentAsync("Recheck deferred: the torrent identity or eligibility changed after admission.");
                // Only callers that already require HnR permission supply this callback, including the processor's explicit category.
                async Task<bool> ProtectionAndAvailabilityAsync(TorrentInfo candidate, CancellationToken token)
                {
                    if (!await authorizeProtection(candidate, token)) return false;
                    checking = (await client.GetTorrentsAsync(cancellationToken: token)).Any(t => t.State.Contains("checking", StringComparison.OrdinalIgnoreCase));
                    return !checking;
                }
                current = await SeedingService.ReadHnrAuthorizedTargetAsync(config, registry, client, current, ProtectionAndAvailabilityAsync, ct);
                if (current != null && MaintenancePersistence.ReadRaw(db, key) != claimed)
                    return await NotSentAsync("Recheck deferred: this prepared recovery claim is no longer current.");
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is SqliteWriteBusyException || SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 })
        {
            return await NotSentAsync("Recheck deferred: SQLite remained busy during fresh verification.", incomplete: true);
        }
        catch
        {
            // No native action was dispatched. Restore this exact claim, but preserve the original failure for the caller.
            await MaintenancePersistence.FinishClaimAsync(db, key, claimed, previousClaim);
            throw;
        }
        if (checking)
            return await NotSentAsync("Another recheck is active on this client; retry after it completes.");
        if (current == null || !RecheckStillEligible(config, registry, client, current, kind)
            || authorizeProtection != null && current.Tags != torrent.Tags)
            return await NotSentAsync("Recheck deferred: the torrent identity, configuration, protection or repair eligibility changed after admission.");

        using var failureObservation = FailureObservation.Begin();
        bool accepted;
        try { accepted = await client.RecheckTorrentsAsync([current.Hash], ct); }
        catch (RetiredTorrentClientException)
        {
            await MaintenancePersistence.FinishClaimAsync(db, key, claimed, previousClaim);
            throw;
        }
        catch (MutationNotDispatchedException ex)
        {
            var deferred = await NotSentAsync(ex.Message, incomplete: true);
            ct.ThrowIfCancellationRequested();
            return deferred;
        }
        var dispatched = JsonConvert.DeserializeObject<RecoveryIncident>(claimed)!;
        dispatched.DispatchConfirmed = accepted;
        if (!accepted)
        {
            dispatched.Attempts--; dispatched.Stage = "rejected";
            await MaintenancePersistence.FinishClaimAsync(db, key, claimed, JsonConvert.SerializeObject(dispatched));
            return new(false, true, 0, "Torrent client did not confirm the recheck. " + failureObservation.Failure?.Summary);
        }
        // A lost reply leaves the original claim unconfirmed. Never promote it from an unchanged inventory or overwrite newer evidence.
        if (!await MaintenancePersistence.FinishClaimAsync(db, key, claimed, JsonConvert.SerializeObject(dispatched)))
            return HoldResult("Recheck was accepted, but its exact dispatch confirmation could not be saved.", incomplete: true);
        return new(true, true, 0);
    }

    public static bool IsErrorState(TorrentInfo torrent, ErrorRecoveryConfig config) => torrent.State.Equals("error", StringComparison.OrdinalIgnoreCase)
        || torrent.State.Equals("missingFiles", StringComparison.OrdinalIgnoreCase) || config.States.Contains(torrent.State, StringComparer.OrdinalIgnoreCase);

    public static bool BlocksAutomaticRemoval(TorrentarrDbContext db, TorrentInfo torrent, ErrorRecoveryConfig config)
    {
        if (IsErrorState(torrent, config)) return true;
        var incident = Read(db, torrent, "ErrorRecovery");
        return incident.Attempts > 0 && incident.Stage != "new";
    }

    public static async Task<bool> RequestExplicitAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInfo torrent, CancellationToken ct, Func<TorrentInfo, CancellationToken, Task<bool>>? authorizeProtection = null)
    {
        var result = await RequestWithResultAsync(db, config, registry, client, torrent, "ExplicitRecheck", new ErrorRecoveryConfig(), ct, authorizeProtection);
        if (!result.Success && (result.ExecutionFailed || !result.Deferred))
            throw new IOException(result.Error ?? "Torrent client did not confirm the recheck request.");
        if (result.VerificationIncomplete)
            throw new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>());
        return result.Success;
    }

    public static void ObserveExplicitExits(TorrentarrDbContext db, string client, IReadOnlyList<TorrentInfo> torrents, string recheckCategory, ITorrentClient? connection = null)
    {
        // Disabling the category is not evidence that an outstanding recheck has exited.
        var target = CategoryPathHelper.SpecialCategoryTarget(recheckCategory);
        if (target.Length == 0) return;
        var prefix = client.ToUpperInvariant() + "|";
        var observed = torrents.ToLookup(t => t.Hash, StringComparer.OrdinalIgnoreCase);
        var endpoint = (connection as RegisteredTorrentClient)?.EndpointBinding ?? torrents.FirstOrDefault()?.EndpointBinding;
        var suffix = endpoint == null ? "|recovery:ExplicitRecheck" : "|endpoint:" + endpoint + "|recovery:ExplicitRecheck";
        var records = db.MaintenanceState.Where(s => s.Key.StartsWith(prefix) && s.Key.EndsWith("|recovery:ExplicitRecheck")).ToList();
        foreach (var group in records.GroupBy(s => s.Key.Split('|')[1]))
        {
            var legacy = group.FirstOrDefault(s => s.Key == prefix + group.Key + "|recovery:ExplicitRecheck");
            var current = group.FirstOrDefault(s => s.Key == prefix + group.Key + suffix);
            if (legacy == null && current == null) continue;
            var candidates = observed[group.Key].ToArray();
            if (candidates.Length > 1 || candidates is [{ HasObservedCategory: false }]) continue;
            var torrent = candidates.SingleOrDefault();
            if (torrent == null || !CategoryPathHelper.MatchesSpecialCategory(torrent.Category, target))
            {
                if (endpoint == null || legacy == null)
                {
                    if (current != null) db.MaintenanceState.Remove(current);
                }
                else
                {
                    // A category exit clears only this endpoint's claim, not unbound historical evidence.
                    MaintenancePersistence.Write(db, prefix + group.Key + suffix, new RecoveryIncident { EndpointBinding = endpoint });
                }
                continue;
            }
            if (torrent.IsAutomationExcluded()) continue;
            torrent.ClientInstanceId = client;
            // Keep completed evidence until category exit, without holding an active recheck claim.
            if (Read(db, torrent, "ExplicitRecheck").Stage is "requested" or "checking")
                Observe(db, torrent, "ExplicitRecheck", false, new ErrorRecoveryConfig(), DateTimeOffset.UtcNow);
        }
        db.SaveChanges();
    }
}

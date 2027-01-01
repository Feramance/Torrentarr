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
    public bool DispatchPending { get; set; }
    public DateTimeOffset? DispatchStartedAt { get; set; }
    public string? DispatchToken { get; set; }
    public DateTimeOffset? CheckingAt { get; set; }
    public bool FullCheckObserved { get; set; }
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
    public static bool IsError(TorrentInfo torrent, MaintenanceConfig cfg) => cfg.ErrorRecovery.States.Contains(torrent.State, StringComparer.OrdinalIgnoreCase);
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

    private static RegistrationObservation? ReadRegistrationRaw(TorrentarrDbContext db, TorrentInfo torrent)
    {
        try
        {
            var state = MaintenancePersistence.Read<RegistrationObservation>(db, RegistrationKey(torrent));
            return state.TrackerKey == null ? null : state;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; }
    }

    internal static RegistrationObservation? ReadRegistration(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (ReadRegistrationRaw(db, torrent) is not { } state) return null;
        return RegistrationIdentityMatches(state, torrent) ? state : new();
    }

    internal static bool TryReadRegistrationForVerification(TorrentarrDbContext db, TorrentInfo torrent, out RegistrationObservation state)
    {
        state = new();
        if (ReadRegistrationRaw(db, torrent) is not { } raw) return false;
        // Unknown identity cannot disprove a recent rejection; only a known different endpoint or incarnation can.
        if (!RegistrationIdentityDifferent(raw, torrent)) state = raw;
        return true;
    }

    private static DateTimeOffset RegistrationEvidenceWatermark(RegistrationObservation state)
        => state.FirstRejected > state.LastRejected ? state.FirstRejected : state.LastRejected;

    internal static bool RegistrationEvidenceMayBeRecent(RegistrationObservation state, DateTimeOffset now)
        => state.TrackerKey is { Length: > 0 } && state.LastRejected == default
            || RegistrationEvidenceWatermark(state) > now.AddMinutes(-6);

    private static bool RegistrationIdentityDifferent(RegistrationObservation state, TorrentInfo torrent)
        => KnownDifferentEndpoints(state.EndpointBinding, torrent.EndpointBinding)
            || state.AddedOn > 0 && torrent.AddedOn > 0 && state.AddedOn != torrent.AddedOn;

    private static bool RegistrationIdentityMatches(RegistrationObservation state, TorrentInfo torrent)
        => torrent.AddedOn > 0 && state.AddedOn == torrent.AddedOn
            && QueueReceiptEndpointScope.Known(torrent.EndpointBinding) && QueueReceiptEndpointScope.Known(state.EndpointBinding)
            && string.Equals(state.EndpointBinding, torrent.EndpointBinding, StringComparison.OrdinalIgnoreCase);

    internal static async Task ObserveRegistrationAsync(TorrentarrDbContext db, TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers,
        UnregisteredMaintenanceConfig config, DateTimeOffset now, CancellationToken ct)
    {
        if (torrent.AddedOn <= 0 || !QueueReceiptEndpointScope.Known(torrent.EndpointBinding)) return;
        var key = RegistrationKey(torrent);
        if (ReadRegistrationRaw(db, torrent) is not { } prior || now < prior.LastRejected) return;
        var sameIdentity = RegistrationIdentityMatches(prior, torrent);
        var state = sameIdentity ? prior : new();
        var healthy = HealthyTracker(trackers);
        var rejected = healthy ? [] : trackers.Where(t => MatchesUnregistered(t, config))
            .Select(RegistrationTrackerKey).Order(StringComparer.Ordinal).ToArray();
        if (rejected.Length == 0)
        {
            if (prior.TrackerKey.Length > 0 && (RegistrationIdentityDifferent(prior, torrent) || healthy
                || prior.LastRejected != default && now - RegistrationEvidenceWatermark(prior) > TimeSpan.FromMinutes(6) || trackers.Any(t => t.Tier >= 0
                && RegistrationTrackerKey(t) == prior.TrackerKey && !string.IsNullOrWhiteSpace(t.Msg))))
                await MaintenancePersistence.DeleteAsync(db, key, ct);
            return;
        }
        if (now <= state.LastRejected) return;
        if (!rejected.Contains(state.TrackerKey) || !ValidRegistrationHistory(state, now) || now - state.LastRejected > TimeSpan.FromMinutes(6))
            state = new() { AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, TrackerKey = rejected[0], FirstRejected = now };
        state.LastRejected = now;
        MaintenancePersistence.Write(db, key, state);
    }

    private static bool ValidRegistrationHistory(RegistrationObservation state, DateTimeOffset now)
        => state.AddedOn > 0 && state.FirstRejected != default && state.LastRejected != default
            && state.FirstRejected <= state.LastRejected && state.LastRejected <= now
            && state.FirstRejected.ToUnixTimeSeconds() >= state.AddedOn;

    internal static bool RegistrationConfirmed(RegistrationObservation state, ErrorRecoveryConfig config, DateTimeOffset now)
        => state.TrackerKey is { Length: > 0 } && ValidRegistrationHistory(state, now) && state.LastRejected > state.FirstRejected
            && state.LastRejected - state.FirstRejected >= TimeSpan.FromMinutes(config.SustainedFailureMinutes)
            && now - state.LastRejected <= TimeSpan.FromMinutes(6);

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
        => ReadPersisted(db, torrent, kind) is { } state ? ReadIncident(state, torrent) : new();

    private static RecoveryIncident? ReadPersisted(TorrentarrDbContext db, TorrentInfo torrent, string kind)
    {
        var key = Key(torrent, kind);
        var legacy = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "recovery:" + kind);
        var prefix = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "");
        var suffix = "|recovery:" + kind;
        var candidates = db.MaintenanceState.AsNoTracking().Where(s => s.Key.StartsWith(prefix) && s.Key.EndsWith(suffix));
        // The suffix already implies this predicate (including malformed case variants); it enables the partial index.
        if (db.Database.IsSqlite()) candidates = candidates.Where(s => s.Key.ToLower().Contains("|recovery:"));
        var rows = candidates.Select(s => new { s.Key, s.Data }).ToList();
        var exact = key == legacy ? null : rows.FirstOrDefault(row => row.Key == key);
        var historical = rows.FirstOrDefault(row => row.Key == legacy);
        if (rows.Any(row => row.Key != key && UnverifiedScopedKey(row.Key, torrent.EndpointBinding))
            || exact != null && HasUnverifiedLegacyBinding(historical?.Data))
            throw new InvalidDataException("Recovery receipt has an unverified endpoint scope; refusing to discard protection evidence.");
        if (exact != null) return DeserializeIncident(exact.Data, torrent.EndpointBinding);
        if (historical == null) return null;
        var state = DeserializeIncident(historical.Data);
        return KnownDifferentEndpoints(state.EndpointBinding, torrent.EndpointBinding) ? null : state;
    }

    private static RecoveryIncident DeserializeIncident(string data, string? scopedEndpoint = null)
    {
        var state = JsonConvert.DeserializeObject<RecoveryIncident>(data)
            ?? throw new InvalidDataException("Invalid maintenance state; refusing to discard protection evidence.");
        if (scopedEndpoint != null && state.EndpointBinding != scopedEndpoint)
            throw new InvalidDataException("Recovery receipt endpoint does not match its stored key; refusing to discard protection evidence.");
        return state;
    }

    internal static DateTimeOffset? EvidenceWatermark(RecoveryIncident state)
        => new[] { state.RequestedAt, state.DispatchStartedAt, state.LastObserved, state.CheckingAt, state.CompletedAt }.Max();

    private static bool IsNewerObservation(RecoveryIncident state, DateTimeOffset observedAt)
        => !(EvidenceWatermark(state) >= observedAt);

    internal static bool KnownDifferentEndpoints(string? saved, string? current)
        => QueueReceiptEndpointScope.Known(saved) && QueueReceiptEndpointScope.Known(current)
            && !string.Equals(saved, current, StringComparison.OrdinalIgnoreCase);

    private static bool UnverifiedScopedKey(string key, string? current)
        => key.Split('|') is [_, _, var scope, _] && scope.StartsWith("endpoint:", StringComparison.Ordinal)
            && !KnownDifferentEndpoints(scope["endpoint:".Length..], current);

    internal static bool MalformedEndpointBinding(string? binding)
        => !string.IsNullOrWhiteSpace(binding) && !QueueReceiptEndpointScope.Known(binding);

    private static bool HasUnverifiedLegacyBinding(string? data)
    {
        if (data == null) return false;
        try { return MalformedEndpointBinding(DeserializeIncident(data).EndpointBinding); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            // Unreadable historical evidence cannot establish it is superseded.
            return true;
        }
    }

    private static bool LegacyMayApply(string? data, string? endpoint)
    {
        if (data == null) return false;
        try { return !KnownDifferentEndpoints(DeserializeIncident(data).EndpointBinding, endpoint); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
    }

    private static RecoveryIncident ReadIncident(RecoveryIncident state, TorrentInfo torrent)
    {
        if (KnownDifferentEndpoints(state.EndpointBinding, torrent.EndpointBinding)
            || state.EndpointBinding == torrent.EndpointBinding && state.AddedOn > 0 && torrent.AddedOn > 0 && state.AddedOn != torrent.AddedOn)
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
                DispatchStartedAt = state.DispatchStartedAt,
                AddedOn = state.AddedOn,
                EndpointBinding = state.EndpointBinding
            };
        }
        return HoldUnprovenCheck(state);
    }

    internal static RecoveryIncident HoldUnprovenCheck(RecoveryIncident state)
    {
        // Old timestamps may stem from startup resume-data validation; only a confirmed, ordered full check is evidence.
        if ((state.Stage is "checking" or "checked" or "recurring" || state.CheckingAt.HasValue || state.CompletedAt.HasValue)
            && !HasOrderedCheckEvidence(state))
        {
            state.FullCheckObserved = false;
            state.Stage = "unconfirmed";
        }
        return state;
    }

    internal static bool HasOrderedCheckEvidence(RecoveryIncident state)
        => state.FullCheckObserved && state.DispatchConfirmed == true && !state.DispatchPending && state.RequestedAt is { } requested
            && (state.DispatchStartedAt ?? requested) >= requested
            && state.CheckingAt is { } checking && checking >= (state.DispatchStartedAt ?? requested)
            && state.LastObserved is { } observed && checking <= observed
            && (state.Stage is not ("checked" or "recurring") || state.CompletedAt.HasValue)
            && (state.CompletedAt is not { } completed || completed >= checking && completed <= observed)
            && (state.FailureSince is not { } failed || state.CompletedAt is { } completion && failed >= completion && failed <= observed);

    internal static Task<bool> ObserveAsync(TorrentarrDbContext db, TorrentInfo torrent, string kind, bool error,
        ErrorRecoveryConfig cfg, DateTimeOffset? observedAt, CancellationToken ct, ILogger? logger = null, IOperationalIssueReporter? issues = null,
        string instance = "")
        => observedAt is not { } nativeStart ? Task.FromResult(false) : SqliteWriteRetry.RunAsync(db, "save recovery observation", token =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Observe(db, torrent, kind, error, cfg, nativeStart));
        }, ct, logger, issues, instance, torrent.ClientInstanceId, completedWrite: changed => changed);

    public static bool Observe(TorrentarrDbContext db, TorrentInfo torrent, string kind, bool error, ErrorRecoveryConfig cfg, DateTimeOffset now)
    {
        using var transaction = db.Database.BeginTransaction();
        var persisted = ReadPersisted(db, torrent, kind);
        // Compare before normalizing incarnation: an old same-hash observation cannot replace a newer claim.
        if (persisted != null && (!IsNewerObservation(persisted, now)
                || torrent.EndpointBinding == null && persisted.EndpointBinding != null)) return false;
        var state = persisted != null ? ReadIncident(persisted, torrent) : new();
        var expiredPreparation = state.DispatchPending;
        if (expiredPreparation)
        {
            if (state.DispatchStartedAt.HasValue || state.DispatchConfirmed == true || !(state.RequestExpiresAt < now)) return false;
            // Only an expired prepared-only claim with no admission evidence can refund without replaying it.
            state.DispatchPending = false; state.DispatchConfirmed = false; state.Stage = "rejected";
            state.Attempts = Math.Max(0, state.Attempts - 1);
        }
        state.AddedOn = torrent.AddedOn;
        state.EndpointBinding = torrent.EndpointBinding;
        state.TorrentName = torrent.Name;
        var nativeState = torrent.State?.ToLowerInvariant();
        var fullCheck = nativeState is "checkingup" or "checkingdl";
        var stopped = nativeState is "pausedup" or "pauseddl" or "stoppedup" or "stoppeddl";
        var knownExit = stopped || nativeState is "uploading" or "stalledup" or "queuedup" or "forcedup"
            or "downloading" or "stalleddl" or "queueddl" or "forceddl" or "error" or "missingfiles";
        var knownBusy = fullCheck || nativeState is "checkingresumedata" or "moving" or "allocating" or "metadl" or "forcedmetadl";
        if (kind == "ErrorRecovery") error |= IsErrorState(torrent, cfg);
        var contiguous = state.LastObserved is { } last && now >= last && now - last <= TimeSpan.FromMinutes(6);
        if (state.FullCheckObserved && state.CompletedAt.HasValue && state.Stage is "checking" or "requested")
        { state.Stage = "checked"; state.DispatchConfirmed = true; }
        if (state.Stage == "checking" && state.CompletedAt == null && (!contiguous || !fullCheck && !knownExit))
        {
            // An outage or resume-data validation can conceal a restart that interrupted the full recheck.
            state.CheckingAt = null; state.FullCheckObserved = false; state.Stage = "requested";
        }
        var dispatchAt = state.DispatchStartedAt ?? state.RequestedAt;
        var withinTimeout = dispatchAt.HasValue && ConfirmationDeadline(state, cfg) >= now;
        if (state.Stage is "requested" or "checking" && dispatchAt.HasValue && !withinTimeout && state.CompletedAt == null)
            state.Stage = "unconfirmed";
        var unprovenOldCheck = !state.FullCheckObserved && (state.CheckingAt.HasValue || state.CompletedAt.HasValue);
        if (!expiredPreparation && fullCheck && state.RequestedAt.HasValue && dispatchAt >= state.RequestedAt && withinTimeout
            && (state.Stage is "requested" or "checking" && state.CompletedAt == null || unprovenOldCheck))
        {
            if (!state.FullCheckObserved) { state.CheckingAt = now; state.CompletedAt = null; state.FailureSince = null; }
            state.FullCheckObserved = true; state.Stage = "checking"; state.DispatchConfirmed = true;
        }
        else if (!expiredPreparation && knownExit && contiguous && state.Stage == "checking" && state.FullCheckObserved && state.CheckingAt.HasValue && state.CompletedAt == null)
        { state.CompletedAt = now; state.Stage = "checked"; state.DispatchConfirmed = true; }
        if (kind == ArrImportService.ImportPayloadRecoveryKind && knownExit)
            error |= !ArrImportService.IsCompleteImportedPayload(torrent);
        if (kind == NativeAliasRecovery.Kind && knownExit)
            error |= IsErrorState(torrent, cfg);
        if (kind == "RepairPaused")
            error |= nativeState is "error" or "missingfiles" || !(torrent.Progress is >= 0 and <= 1)
                || torrent.ReportedHasMetadata == false || stopped && (torrent.Progress != 1 || torrent.ObservedAmountLeft > 0)
                    && !(state.FullCheckObserved && state.CompletedAt.HasValue);
        if (!knownExit)
        {
            state.HealthySince = null; state.FailureSince = null;
        }
        else if (error)
        {
            state.HealthySince = null;
            if (state.FullCheckObserved && state.CompletedAt.HasValue)
            { if (!contiguous) state.FailureSince = now; state.FailureSince ??= now; state.Stage = "recurring"; }
        }
        else if (state.Stage is not ("checking" or "requested"))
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
        return knownExit || knownBusy;
    }

    internal static bool RequiresDispatchVerification(RecoveryIncident state)
        => state.DispatchPending || state.Stage == "unconfirmed" || state.Stage == "requested" && state.DispatchConfirmed != true;

    private static bool RequiresRecoveryVerification(RecoveryIncident state)
        => state.Stage == "rejected" || RequiresDispatchVerification(state);

    // Dispatch admission persists the actual confirmation window; a later configuration edit must not move it.
    private static DateTimeOffset? ConfirmationDeadline(RecoveryIncident state, ErrorRecoveryConfig cfg)
        => state.RequestExpiresAt ?? (state.DispatchStartedAt ?? state.RequestedAt)?.AddMinutes(cfg.RecheckTimeoutMinutes);

    internal static string DescribeRecovery(RecoveryIncident state, ErrorRecoveryConfig cfg, DateTimeOffset now)
    {
        if (state.HealthySince is { } healthy)
            return $"Fresh healthy observations are clearing the incident. Earliest reset: {healthy.AddMinutes(cfg.HealthyResetMinutes):O}; gaps or a renewed error restart the grace period.";
        if (state.Stage is "requested" or "checking")
        {
            var deadline = ConfirmationDeadline(state, cfg);
            var pending = RequiresDispatchVerification(state) ? "Recheck dispatch and completion are not yet verified" : "Recheck completion is not yet verified";
            return $"{pending} (stage={state.Stage}, deadline={deadline:O}). Wait for observed completion; do not dispatch another recheck.";
        }
        if (state.Stage == "unconfirmed")
        {
            var deadline = ConfirmationDeadline(state, cfg);
            var elapsed = deadline < now;
            var reason = (state.CheckingAt.HasValue || state.CompletedAt.HasValue) && !HasOrderedCheckEvidence(state)
                ? "Historical recheck timestamps do not verify a full check completed."
                : elapsed ? "No recheck completion was observed before its timeout. A rapid check may have finished between scans."
                : "Recheck completion has not been verified.";
            var timing = deadline == null ? "No reliable confirmation deadline is recorded."
                : elapsed ? $"The confirmation deadline elapsed at {deadline:O}." : $"The confirmation window remains open until {deadline:O}.";
            return $"{reason} {timing} Retain the torrent until fresh healthy evidence or verified recovery; do not dispatch another recheck. Inspect the client if the error persists.";
        }
        if (state.Stage == "recurring" && state.FailureSince is { } failed && cfg.Outcome == "recycle")
            return $"Error recurred after observed completion. Earliest cleanup reevaluation: {failed.AddMinutes(cfg.SustainedFailureMinutes):O}; fresh protection and file evidence remain required.";
        if (state.Attempts >= cfg.MaxRepairAttempts)
            return "Configured repair attempt limit reached; keep the torrent for inspection until verified recovery or a configuration change.";
        if (state.RequestedAt is { } requested && requested.AddMinutes(cfg.RetryMinutes) > now)
            return $"Waiting for the configured recheck retry interval until {requested.AddMinutes(cfg.RetryMinutes):O}.";
        return state.Reason.Length > 0 ? state.Reason : "Wait for the next eligible recovery scan; unresolved recovery never authorizes removal.";
    }

    public static bool CanRecycle(RecoveryIncident state, ErrorRecoveryConfig cfg, DateTimeOffset now)
        => state.Stage == "recurring" && HasOrderedCheckEvidence(state) && state.CompletedAt.HasValue && state.FailureSince.HasValue
            && now - state.FailureSince >= TimeSpan.FromMinutes(cfg.SustainedFailureMinutes)
            && state.LastObserved is { } observed && now >= observed && now - observed <= TimeSpan.FromMinutes(6);

    internal static string? EscalationReceipt(RecoveryIncident state, TorrentInfo torrent, ErrorRecoveryConfig cfg, DateTimeOffset now)
    {
        if (cfg.Outcome != "recycle" || torrent.AddedOn <= 0 || state.AddedOn != torrent.AddedOn
            || state.EndpointBinding != torrent.EndpointBinding || state.Attempts <= 0 || !CanRecycle(state, cfg, now)) return null;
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
            state.DispatchStartedAt,
            state.DispatchToken,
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
        if (kind == NativeAliasRecovery.Kind) return NativeAliasRecovery.Eligible(config, torrent);
        if (kind == ArrImportService.ImportPayloadRecoveryKind) return false; // Retired library comparison recovery.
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
            .Any(s => s is { Stage: "requested" or "checking" or "unconfirmed", RequestedAt: not null }
                && (s.CompletedAt == null || !s.FullCheckObserved) && DateTimeOffset.UtcNow < (s.RequestExpiresAt ?? s.RequestedAt.Value.AddHours(1)));
    }

    // Duplicate admission must also fence claims created through another configured
    // name for the same native record (the native call does not use that name).
    internal static bool HasPendingNativeRecheck(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(torrent)) return false;
        var lower = torrent.Hash.ToUpperInvariant() + "|";
        var upper = torrent.Hash.ToUpperInvariant() + "}";
        var rows = db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE instr(Key, '|recovery:') > 0
                AND substr(Key, instr(Key, '|') + 1) >= {lower}
                AND substr(Key, instr(Key, '|') + 1) < {upper}
            """).AsNoTracking().ToArray();
        foreach (var row in rows)
        {
            var fields = row.Key.Split('|');
            var endpoint = fields is [_, _, var scope, _] && scope.StartsWith("endpoint:", StringComparison.Ordinal)
                ? scope["endpoint:".Length..] : null;
            if (KnownDifferentEndpoints(endpoint, torrent.EndpointBinding)) continue;
            try
            {
                var state = HoldUnprovenCheck(DeserializeIncident(row.Data, endpoint));
                if (!KnownDifferentEndpoints(state.EndpointBinding, torrent.EndpointBinding)
                    && state.Stage is "requested" or "checking" or "unconfirmed"
                    && (state.CompletedAt == null || !HasOrderedCheckEvidence(state))) return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
        }
        return false;
    }

    internal static bool? VerifiedStoragePauseForRepair(TorrentarrDbContext db, TorrentInfo torrent)
    {
        try { return FreeSpacePauseGuard.IsManagedPause(db, torrent); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { return null; }
    }

    public static async Task<SafeDeletionResult> RequestWithResultAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInfo torrent, string kind, ErrorRecoveryConfig cfg, CancellationToken ct,
        Func<TorrentInfo, CancellationToken, Task<bool>>? authorizeProtection = null, bool automaticRepair = false, ILogger? logger = null)
    {
        using var operation = config.BeginOperation();
        var key = Key(torrent, kind);
        SafeDeletionResult HoldResult(string reason, bool incomplete = false)
            => new(false, true, 0, reason, Deferred: true) { VerificationIncomplete = incomplete };
        var pauseUnverified = false;
        bool Eligible(TorrentInfo target)
        {
            if (!RecheckStillEligible(config, registry, client, target, kind)
                || TorrentStateCommands.HasPendingDuplicatePair(db, target)
                || SharedStorageGuard.BlocksRecheck(db, target)
                || kind == NativeAliasRecovery.Kind && (authorizeProtection == null || !NativeAliasRecovery.CanRecheck(db, target))
                || kind != NativeAliasRecovery.Kind && NativeAliasRecovery.HasUnverified(db, target)) return false;
            if (!automaticRepair) return true;
            var owned = VerifiedStoragePauseForRepair(db, target);
            pauseUnverified |= owned == null;
            return owned == false;
        }
        if (!Eligible(torrent))
            return HoldResult("Recheck deferred: torrent identity, configuration or repair eligibility is unverified.", pauseUnverified);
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
                            var canonical = g.FirstOrDefault(s => s.Key == currentKey && s.Key.Split('|').Length == 4);
                            var legacyRecord = g.FirstOrDefault(s => s.Key.Split('|').Length == 3);
                            if (g.Any(s => s.Key != currentKey && UnverifiedScopedKey(s.Key, torrent.EndpointBinding))
                                || canonical != null && HasUnverifiedLegacyBinding(legacyRecord?.Data))
                            { unreadableSibling = true; return true; }
                            var record = canonical ?? legacyRecord;
                            if (record == null) return false;
                            var incident = HoldUnprovenCheck(DeserializeIncident(record.Data, record.Key == currentKey ? torrent.EndpointBinding : null));
                            if (KnownDifferentEndpoints(incident.EndpointBinding, torrent.EndpointBinding)) return false;
                            var activeClaim = incident is { Stage: "requested" or "checking" or "unconfirmed", RequestedAt: not null }
                                && (incident.CompletedAt == null || !incident.FullCheckObserved)
                                && DateTimeOffset.UtcNow < (incident.RequestExpiresAt ?? incident.RequestedAt.Value.AddHours(1));
                            if (activeClaim && record.Key != currentKey && incident.EndpointBinding != torrent.EndpointBinding)
                                unreadableSibling = true;
                            return activeClaim;
                        }
                        catch (Exception ex) when (ex is JsonException or InvalidDataException)
                        {
                            // Another unreadable exact claim may represent an undiscovered native recheck.
                            unreadableSibling = true;
                            return true;
                        }
                    });
                if (active || TorrentStateCommands.PendingCommand(db, torrent) != null
                    || TorrentStateCommands.HasPendingDuplicatePair(db, torrent)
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
                state.CheckingAt = null; state.FullCheckObserved = false; state.CompletedAt = null; state.FailureSince = null; state.HealthySince = null;
                state.Attempts++; state.RequestedAt = DateTimeOffset.UtcNow; state.RequestExpiresAt = DateTimeOffset.UtcNow.AddMinutes(cfg.RecheckTimeoutMinutes); state.TorrentName = torrent.Name; state.Stage = "requested";
                state.DispatchConfirmed = false; state.DispatchPending = true; state.DispatchStartedAt = null;
                state.DispatchToken = Guid.NewGuid().ToString("N");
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
        RecoveryIncident? admitted = null;
        async Task<bool> RecordDispositionAsync(bool accepted)
            => await SqliteWriteRetry.RunAsync(db, "record recovery recheck disposition", token =>
            {
                using var transaction = db.Database.BeginTransaction();
                token.ThrowIfCancellationRequested();
                var raw = MaintenancePersistence.ReadRaw(db, key);
                var latest = raw == null ? null : DeserializeIncident(raw, torrent.EndpointBinding);
                if (admitted == null || latest == null || latest.DispatchPending || latest.AddedOn != admitted.AddedOn
                    || latest.EndpointBinding != admitted.EndpointBinding || latest.RequestedAt != admitted.RequestedAt
                    || latest.DispatchStartedAt != admitted.DispatchStartedAt || latest.Attempts != admitted.Attempts
                    || admitted.DispatchToken == null || latest.DispatchToken != admitted.DispatchToken)
                    return Task.FromResult(false);
                // Unchanged native observations may advance LastObserved during the POST. Keep their evidence and merge only this request's disposition.
                if (accepted) latest.DispatchConfirmed = true;
                else if (latest.DispatchConfirmed != true && !latest.CheckingAt.HasValue && !latest.CompletedAt.HasValue)
                {
                    latest.DispatchConfirmed = false; latest.Attempts = Math.Max(0, latest.Attempts - 1); latest.Stage = "rejected";
                }
                MaintenancePersistence.Write(db, key, latest);
                transaction.Commit();
                return Task.FromResult(!accepted || !RequiresDispatchVerification(latest));
            }, CancellationToken.None, completedWrite: recorded => recorded);

        async Task<SafeDeletionResult> NotSentAsync(string reason, bool incomplete = false)
        {
            var restored = await MaintenancePersistence.FinishClaimAsync(db, key, claimed, previousClaim);
            if (!restored && admitted != null) await RecordDispositionAsync(false);
            return HoldResult(reason, incomplete || pauseUnverified || !restored || RequiresRecoveryVerification(Read(db, torrent, kind)));
        }

        bool checking;
        TorrentInfo? current;
        try
        {
            // The local claim can wait behind a writer. Nothing from before that wait
            // authorizes rechecking a replacement or a torrent that now opts out.
            checking = (await client.GetTorrentsAsync(cancellationToken: ct)).Any(t => t.State.Contains("checking", StringComparison.OrdinalIgnoreCase));
            current = checking ? null : await SeedingService.ReadMutationTargetAsync(config, registry, client, torrent, ct, exactRemovalCandidate: true);
            if (current != null && !Eligible(current))
                return await NotSentAsync("Recheck deferred: the torrent identity or eligibility changed after admission.");
            if (current != null && !(kind == NativeAliasRecovery.Kind
                ? await SharedStorageGuard.VerifyIndependentStorageAsync(db, config, registry, current, ct)
                : await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry, client, current, ct)))
                return await NotSentAsync("Recheck deferred: shared native file reservations require inspection.");
            if (current != null && authorizeProtection != null)
            {
                if (!Eligible(current) || current.Tags != torrent.Tags)
                    return await NotSentAsync("Recheck deferred: the torrent identity or eligibility changed after admission.");
                // Only callers that already require HnR permission supply this callback, including the processor's explicit category.
                async Task<bool> ProtectionAndAvailabilityAsync(TorrentInfo candidate, CancellationToken token)
                {
                    if (!await authorizeProtection(candidate, token)) return false;
                    checking = (await client.GetTorrentsAsync(cancellationToken: token)).Any(t => t.State.Contains("checking", StringComparison.OrdinalIgnoreCase));
                    return !checking;
                }
                current = await SeedingService.ReadHnrAuthorizedTargetAsync(config, registry, client, current, ProtectionAndAvailabilityAsync, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (checking)
                return await NotSentAsync("Another recheck is active on this client; retry after it completes.");
            if (current == null || !Eligible(current)
                || authorizeProtection != null && current.Tags != torrent.Tags)
                return await NotSentAsync("Recheck deferred: the torrent identity, configuration, protection or repair eligibility changed after admission.");

            var dispatch = await SqliteWriteRetry.RunAsync<(string Raw, RecoveryIncident State)?>(db, "admit recovery recheck dispatch", token =>
            {
                using var transaction = db.Database.BeginTransaction();
                token.ThrowIfCancellationRequested();
                if (MaintenancePersistence.ReadRaw(db, key) != claimed)
                    return Task.FromResult<(string, RecoveryIncident)?>(null);
                var state = ReadPersisted(db, torrent, kind);
                var now = DateTimeOffset.UtcNow;
                if (state == null || !state.DispatchPending || state.RequestExpiresAt <= now || !Eligible(current))
                    return Task.FromResult<(string, RecoveryIncident)?>(null);
                state.DispatchPending = false; state.DispatchStartedAt = now;
                state.RequestExpiresAt = now.AddMinutes(cfg.RecheckTimeoutMinutes);
                var raw = JsonConvert.SerializeObject(state);
                MaintenancePersistence.Write(db, key, state);
                transaction.Commit();
                return Task.FromResult<(string, RecoveryIncident)?>((raw, state));
            }, ct);
            if (dispatch == null)
                return await NotSentAsync("Recheck deferred: this prepared recovery claim is no longer current.", incomplete: true);
            claimed = dispatch.Value.Raw; admitted = dispatch.Value.State;
            ct.ThrowIfCancellationRequested();
            ReadPersisted(db, torrent, kind); // Revalidate alternate endpoint scope before the final exact claim check.
            if (!Eligible(current) || MaintenancePersistence.ReadRaw(db, key) != claimed)
                return await NotSentAsync("Recheck deferred: eligibility or claim changed before native dispatch.", incomplete: true);
        }
        catch (Exception ex) when (ex is SqliteWriteBusyException || SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 })
        {
            return await NotSentAsync("Recheck deferred: SQLite remained busy during fresh verification.", incomplete: true);
        }
        catch
        {
            // No native action was dispatched. Restore this exact claim, but preserve the original failure for the caller.
            await NotSentAsync("Recheck deferred before dispatch.", incomplete: true);
            throw;
        }

        using var failureObservation = FailureObservation.Begin();
        bool accepted;
        try { accepted = await client.RecheckTorrentsAsync([current.Hash], ct); }
        catch (RetiredTorrentClientException)
        {
            await NotSentAsync("Recheck deferred: torrent client connection was retired.", incomplete: true);
            throw;
        }
        catch (MutationNotDispatchedException ex)
        {
            var deferred = await NotSentAsync(ex.Message, incomplete: true);
            ct.ThrowIfCancellationRequested();
            return deferred;
        }
        var recorded = await RecordDispositionAsync(accepted);
        if (!accepted) return new(false, true, 0, "Torrent client did not confirm the recheck. " + failureObservation.Failure?.Summary);
        if (!recorded)
            return HoldResult("Recheck was accepted, but its exact dispatch or completion evidence is still unverified.", incomplete: true);
        // Observe the actual native full-check phase immediately if it is still visible.
        // A successful POST alone (or checkingResumeData) never proves a full check.
        if ((kind is "RepairPaused" or "ErrorRecovery") && !ct.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var optionalFailure = FailureObservation.Begin();
            try
            {
                var started = DateTimeOffset.UtcNow;
                var observed = await SeedingService.ReadMutationTargetAsync(config, registry, client, current, timeout.Token);
                if (observed != null && (observed.State?.ToLowerInvariant() is "checkingup" or "checkingdl")
                    && config.IsOperationCurrent() && ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), client))
                    await ObserveAsync(db, observed, kind, error: false, cfg, started, timeout.Token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // The accepted receipt is already durable. Report success to the caller, which
                // accounts for the accepted action before honoring cancellation; observation retries later.
                logger?.LogDebug("Immediate native recheck observation deferred ({ErrorType}); the accepted claim remains recorded.", ex.GetType().Name);
            }
        }
        return new(true, true, 0);
    }

    public static bool IsErrorState(TorrentInfo torrent, ErrorRecoveryConfig config) => string.Equals(torrent.State, "error", StringComparison.OrdinalIgnoreCase)
        || string.Equals(torrent.State, "missingFiles", StringComparison.OrdinalIgnoreCase) || config.States.Contains(torrent.State, StringComparer.OrdinalIgnoreCase);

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

    public static bool ObserveExplicitExits(TorrentarrDbContext db, string client, IReadOnlyList<TorrentInfo> torrents, string recheckCategory,
        DateTimeOffset observedAt, ITorrentClient? connection = null)
    {
        // Disabling the category is not evidence that an outstanding recheck has exited.
        var target = CategoryPathHelper.SpecialCategoryTarget(recheckCategory);
        if (target.Length == 0) return true;
        var prefix = client.ToUpperInvariant() + "|";
        var observed = torrents.ToLookup(t => t.Hash, StringComparer.OrdinalIgnoreCase);
        var endpoint = (connection as RegisteredTorrentClient)?.EndpointBinding ?? torrents.FirstOrDefault()?.EndpointBinding;
        var suffix = endpoint == null ? "|recovery:ExplicitRecheck" : "|endpoint:" + endpoint + "|recovery:ExplicitRecheck";
        var hashes = db.MaintenanceState.AsNoTracking().Where(s => s.Key.StartsWith(prefix) && s.Key.EndsWith("|recovery:ExplicitRecheck"))
            .Select(s => s.Key).ToList().Select(key => key.Split('|')[1]).Distinct().ToList();
        var complete = true;
        foreach (var hash in hashes)
        {
            var legacyKey = prefix + hash + "|recovery:ExplicitRecheck";
            var currentKey = prefix + hash + suffix;
            var candidates = observed[hash].ToArray();
            RecoveryIncident? ReadScopedReceipt() => ReadPersisted(db, new TorrentInfo { ClientInstanceId = client, Hash = hash, EndpointBinding = endpoint }, "ExplicitRecheck");
            if (candidates.Length > 1 || candidates is [{ HasObservedCategory: false }])
            {
                // A full inventory may contain duplicate hashes or omitted categories; neither proves an exact receipt recovered.
                try { if (ReadScopedReceipt() != null) complete = false; }
                catch (Exception ex) when (ex is JsonException or InvalidDataException) { complete = false; }
                continue;
            }
            var torrent = candidates.SingleOrDefault();
            if (torrent == null || !CategoryPathHelper.MatchesSpecialCategory(torrent.Category, target))
            {
                // Re-read under the writer transaction. The old inventory and a stale row cannot erase a newly admitted claim.
                using var transaction = db.Database.BeginTransaction();
                var current = MaintenancePersistence.ReadRaw(db, currentKey);
                try { ReadScopedReceipt(); }
                catch (Exception ex) when (ex is JsonException or InvalidDataException) { complete = false; continue; }
                var legacy = currentKey == legacyKey ? current : MaintenancePersistence.ReadRaw(db, legacyKey);
                if (currentKey != legacyKey && !LegacyMayApply(legacy, endpoint)) legacy = null;
                var data = current ?? legacy;
                if (data == null) continue;
                RecoveryIncident incident;
                try { incident = DeserializeIncident(data, current != null ? endpoint : null); }
                catch (Exception ex) when (ex is JsonException or InvalidDataException) { complete = false; continue; }
                if (!IsNewerObservation(incident, observedAt) || endpoint == null && incident.EndpointBinding != null) { complete = false; continue; }
                if (endpoint == null || legacy == null)
                {
                    if (current != null) db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={currentKey} AND Data={current}");
                }
                else
                {
                    // A category exit clears only this endpoint's claim, not unbound historical evidence.
                    MaintenancePersistence.Write(db, currentKey, new RecoveryIncident { EndpointBinding = endpoint, LastObserved = observedAt });
                }
                transaction.Commit();
                continue;
            }
            torrent.ClientInstanceId = client;
            if (endpoint != null && torrent.EndpointBinding != endpoint) { complete = false; continue; }
            RecoveryIncident? persisted;
            try { persisted = ReadPersisted(db, torrent, "ExplicitRecheck"); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { complete = false; continue; }
            if (persisted == null) continue;
            if (!IsNewerObservation(persisted, observedAt)) { complete = false; continue; }
            if (torrent.IsAutomationExcluded()) continue;
            // Keep completed evidence until category exit, without holding an active recheck claim.
            var state = ReadIncident(persisted, torrent);
            if ((state.Stage is "requested" or "checking" || !state.FullCheckObserved && (state.CheckingAt.HasValue || state.CompletedAt.HasValue)
                    && torrent.State?.ToLowerInvariant() is "checkingup" or "checkingdl")
                && !Observe(db, torrent, "ExplicitRecheck", false, new ErrorRecoveryConfig(), observedAt)) complete = false;
        }
        return complete;
    }
}

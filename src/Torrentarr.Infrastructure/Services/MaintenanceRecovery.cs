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
            state.Stage = "checked";
        if (state.RequestedAt.HasValue && state.CompletedAt == null && now - state.RequestedAt > TimeSpan.FromMinutes(cfg.RecheckTimeoutMinutes))
            state.Stage = "unconfirmed";
        if (state.Stage != "unconfirmed" && state.CompletedAt == null && torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase) && state.RequestedAt.HasValue)
        { state.CheckingAt ??= now; state.Stage = "checking"; }
        else if (state.Stage != "unconfirmed" && state.CheckingAt.HasValue && state.CompletedAt == null)
        { state.CompletedAt = now; state.Stage = "checked"; }
        if (state.RequestedAt.HasValue && state.CompletedAt == null && now - state.RequestedAt > TimeSpan.FromMinutes(cfg.RecheckTimeoutMinutes))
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

    internal static string DescribeRecovery(RecoveryIncident state, ErrorRecoveryConfig cfg, DateTimeOffset now)
    {
        if (state.HealthySince is { } healthy)
            return $"Fresh healthy observations are clearing the incident. Earliest reset: {healthy.AddMinutes(cfg.HealthyResetMinutes):O}; gaps or a renewed error restart the grace period.";
        if (state.Stage is "requested" or "checking")
        {
            var deadline = state.RequestExpiresAt ?? state.RequestedAt?.AddMinutes(cfg.RecheckTimeoutMinutes);
            return $"Recheck completion is not yet verified (stage={state.Stage}, deadline={deadline:O}). Wait for observed completion; do not dispatch another recheck.";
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

    public static async Task<bool> RequestAsync(TorrentarrDbContext db, ITorrentClient client, TorrentInfo torrent, string kind, ErrorRecoveryConfig cfg, CancellationToken ct)
        => (await RequestWithResultAsync(db, client, torrent, kind, cfg, ct)).Success;

    internal static bool HasPendingRecheck(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var prefix = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "");
        return db.MaintenanceState.AsNoTracking().Where(s => s.Key.StartsWith(prefix) && s.Key.Contains("|recovery:")).Select(s => s.Key)
            .ToList().Select(key => key.Split("|recovery:")[1]).Distinct()
            .Select(kind => Read(db, torrent, kind))
            .Any(s => s is { Stage: "requested" or "checking" or "unconfirmed", RequestedAt: not null, CompletedAt: null }
                && DateTimeOffset.UtcNow < (s.RequestExpiresAt ?? s.RequestedAt.Value.AddHours(1)));
    }

    public static async Task<SafeDeletionResult> RequestWithResultAsync(TorrentarrDbContext db, ITorrentClient client, TorrentInfo torrent, string kind, ErrorRecoveryConfig cfg, CancellationToken ct)
    {
        var key = Key(torrent, kind);
        if (torrent.EndpointBinding != null && torrent.AddedOn <= 0)
            return new(false, true, 0, "Recheck deferred: the torrent addition time is unverified.", Deferred: true);
        if ((await client.GetTorrentsAsync(cancellationToken: ct)).Any(t => t.State.Contains("checking", StringComparison.OrdinalIgnoreCase)))
            return new(false, true, 0, "Another recheck is active on this client; retry after it completes.", Deferred: true);
        // Retry only the local admission transaction, never the remote recheck.
        (string? Previous, string? Claim, SafeDeletionResult? Deferred) claim;
        try
        {
            claim = await SqliteWriteRetry.RunAsync(db, "claim recovery recheck", async token =>
            {
                using var transaction = db.Database.BeginTransaction();
                var previousClaim = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
                    .Select(row => row.Data).SingleOrDefaultAsync(token);
                (string? Previous, string? Claim, SafeDeletionResult? Deferred) Hold(string reason)
                    => (previousClaim, null, new(false, true, 0, reason, Deferred: true));
                var state = Read(db, torrent, kind);
                var prefix = torrent.ClientInstanceId.ToUpperInvariant() + "|";
                var records = db.MaintenanceState.AsNoTracking().Where(s => s.Key.StartsWith(prefix) && s.Key.Contains("|recovery:")).ToList();
                var currentHash = torrent.Hash.ToUpperInvariant();
                var active = records.GroupBy(s => (Hash: s.Key.Split('|')[1], Kind: s.Key.Split("|recovery:")[1]))
                    .Where(g => g.Key.Hash != currentHash || g.Key.Kind != kind).Any(g =>
                    {
                        if (g.Key.Hash == currentHash)
                            return Read(db, torrent, g.Key.Kind).Stage is "requested" or "checking" or "unconfirmed";
                        var currentKey = prefix + g.Key.Hash + (torrent.EndpointBinding == null ? "" : "|endpoint:" + torrent.EndpointBinding) + "|recovery:" + g.Key.Kind;
                        var record = g.FirstOrDefault(s => s.Key == currentKey) ?? g.FirstOrDefault(s => s.Key.Split('|').Length == 3);
                        return record != null
                            && JsonConvert.DeserializeObject<RecoveryIncident>(record.Data) is { Stage: "requested" or "checking", CompletedAt: null, RequestedAt: not null } incident
                            && !DifferentEndpoint(incident, torrent)
                            && DateTimeOffset.UtcNow < (incident.RequestExpiresAt ?? incident.RequestedAt.Value.AddHours(1));
                    });
                if (active || TorrentStateCommands.PendingCommand(db, torrent) != null
                    || state.Stage is "requested" or "checking" or "unconfirmed")
                    return Hold("Recheck deferred: a recovery claim is active or its outcome is unconfirmed.");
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
                var claimed = JsonConvert.SerializeObject(state);
                MaintenancePersistence.Write(db, key, state); transaction.Commit();
                return (Previous: previousClaim, Claim: (string?)claimed, Deferred: (SafeDeletionResult?)null);
            }, ct);
        }
        catch (SqliteWriteBusyException)
        {
            return new(false, true, 0, "Recheck deferred: SQLite remained busy before dispatch. Retry on the next recovery scan.", Deferred: true);
        }
        if (claim.Deferred != null) return claim.Deferred;
        var previousClaim = claim.Previous;
        var claimed = claim.Claim!;
        using var failureObservation = FailureObservation.Begin();
        bool accepted;
        try { accepted = await client.RecheckTorrentsAsync([torrent.Hash], ct); }
        catch (MutationNotDispatchedException ex)
        {
            await MaintenancePersistence.FinishClaimAsync(db, key, claimed, previousClaim);
            return new(false, true, 0, ex.Message, Deferred: true);
        }
        if (!accepted)
        {
            var state = JsonConvert.DeserializeObject<RecoveryIncident>(claimed)!;
            state.Attempts--; state.Stage = "rejected";
            await MaintenancePersistence.FinishClaimAsync(db, key, claimed, JsonConvert.SerializeObject(state));
        }
        return new(accepted, true, 0, accepted ? null : "Torrent client did not confirm the recheck. " + failureObservation.Failure?.Summary);
    }

    public static bool IsErrorState(TorrentInfo torrent, ErrorRecoveryConfig config) => torrent.State.Equals("error", StringComparison.OrdinalIgnoreCase)
        || torrent.State.Equals("missingFiles", StringComparison.OrdinalIgnoreCase) || config.States.Contains(torrent.State, StringComparer.OrdinalIgnoreCase);

    public static bool BlocksAutomaticRemoval(TorrentarrDbContext db, TorrentInfo torrent, ErrorRecoveryConfig config)
    {
        if (IsErrorState(torrent, config)) return true;
        var incident = Read(db, torrent, "ErrorRecovery");
        return incident.Attempts > 0 && incident.Stage != "new";
    }

    public static async Task<bool> ProcessAsync(TorrentarrDbContext db, ITorrentClient client, TorrentInfo torrent,
        RecoveryConfig config, int minimumAgeSeconds, bool withinBudget, CancellationToken ct)
    {
        var error = IsErrorState(torrent, config);
        if (!error && Read(db, torrent, "ErrorRecovery").Stage == "new") return false;
        await ObserveAsync(db, torrent, "ErrorRecovery", error, config, DateTimeOffset.UtcNow, ct);
        var state = Read(db, torrent, "ErrorRecovery");
        if (!error) return false;
        var eligible = config.Enabled && config.States.Contains(torrent.State, StringComparer.OrdinalIgnoreCase)
            && (config.IncludedCategories.Count == 0 || config.IncludedCategories.Contains(torrent.Category, StringComparer.OrdinalIgnoreCase))
            && !config.ExcludedCategories.Contains(torrent.Category, StringComparer.OrdinalIgnoreCase)
            && TorrentTags.MatchAny(torrent.Tags, config.ExcludedTags) == null
            && torrent.AddedOn > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - torrent.AddedOn >= Math.Max(minimumAgeSeconds, config.MinimumTorrentAgeMinutes * 60L);
        state.Reason = eligible ? "Repair is pending or exhausted; torrent is kept." : "Automatic repair is disabled, excluded, or waiting for its age grace; torrent is kept.";
        MaintenancePersistence.Write(db, Key(torrent, "ErrorRecovery"), state);
        if (!eligible || !withinBudget || config.MaxPerRun == 0) return false;
        if (state.Stage is not ("new" or "rejected" or "checked" or "recurring") || state.Attempts >= config.MaxRepairAttempts) return false;
        var previousRequest = state.RequestedAt;
        await RequestAsync(db, client, torrent, "ErrorRecovery", config, ct);
        return Read(db, torrent, "ErrorRecovery").RequestedAt != previousRequest;
    }

    public static async Task<bool> RequestExplicitAsync(TorrentarrDbContext db, ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
    {
        if (Read(db, torrent, "ExplicitRecheck").Stage is not ("new" or "rejected")) return false;
        var config = new ErrorRecoveryConfig();
        return await RequestAsync(db, client, torrent, "ExplicitRecheck", config, ct);
    }

    public static void ObserveExplicitExits(TorrentarrDbContext db, string client, IReadOnlyList<TorrentInfo> torrents, string recheckCategory, ITorrentClient? connection = null)
    {
        var prefix = client.ToUpperInvariant() + "|";
        var active = torrents.Where(t => t.Category.Equals(recheckCategory, StringComparison.OrdinalIgnoreCase)).Select(t => t.Hash.ToUpperInvariant()).ToHashSet();
        var endpoint = (connection as RegisteredTorrentClient)?.EndpointBinding ?? torrents.FirstOrDefault()?.EndpointBinding;
        var suffix = endpoint == null ? "|recovery:ExplicitRecheck" : "|endpoint:" + endpoint + "|recovery:ExplicitRecheck";
        var records = db.MaintenanceState.Where(s => s.Key.StartsWith(prefix) && s.Key.EndsWith("|recovery:ExplicitRecheck")).ToList();
        foreach (var group in records.GroupBy(s => s.Key.Split('|')[1]))
        {
            var legacy = group.FirstOrDefault(s => s.Key == prefix + group.Key + "|recovery:ExplicitRecheck");
            var current = group.FirstOrDefault(s => s.Key == prefix + group.Key + suffix);
            if (legacy == null && current == null) continue;
            if (!active.Contains(group.Key))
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
            var torrent = torrents.First(t => t.Hash.Equals(group.Key, StringComparison.OrdinalIgnoreCase));
            if (torrent.IsAutomationExcluded()) continue;
            torrent.ClientInstanceId = client;
            // Keep completed evidence until category exit, without holding an active recheck claim.
            if (Read(db, torrent, "ExplicitRecheck").Stage is "requested" or "checking")
                Observe(db, torrent, "ExplicitRecheck", false, new ErrorRecoveryConfig(), DateTimeOffset.UtcNow);
        }
        db.SaveChanges();
    }
}

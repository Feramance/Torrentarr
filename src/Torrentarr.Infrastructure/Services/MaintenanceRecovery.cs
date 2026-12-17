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
}

internal sealed class RegistrationObservation
{
    public long AddedOn { get; set; }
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
                    && tracker.Msg!.Contains(message, StringComparison.OrdinalIgnoreCase)));

    internal static string RegistrationTrackerKey(TorrentTracker tracker)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tracker.Url)));

    internal static bool RegistrationStillRejected(IEnumerable<TorrentTracker> trackers, UnregisteredMaintenanceConfig config, string trackerKey)
        => !HealthyTracker(trackers) && trackers.Any(t => MatchesUnregistered(t, config) && RegistrationTrackerKey(t) == trackerKey);

    private static string RegistrationKey(TorrentInfo torrent)
        => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "tracker-registration");

    internal static RegistrationObservation ReadRegistration(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var state = MaintenancePersistence.Read<RegistrationObservation>(db, RegistrationKey(torrent));
        return state.AddedOn == torrent.AddedOn ? state : new();
    }

    internal static async Task ObserveRegistrationAsync(TorrentarrDbContext db, TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers,
        UnregisteredMaintenanceConfig config, DateTimeOffset now, CancellationToken ct)
    {
        var key = RegistrationKey(torrent);
        var state = ReadRegistration(db, torrent);
        var healthy = HealthyTracker(trackers);
        var rejected = healthy ? [] : trackers.Where(t => MatchesUnregistered(t, config))
            .Select(RegistrationTrackerKey).Order(StringComparer.Ordinal).ToArray();
        if (rejected.Length == 0)
        {
            if (state.TrackerKey.Length > 0 && (healthy || now - state.LastRejected > TimeSpan.FromMinutes(6) || trackers.Any(t => t.Tier >= 0
                && RegistrationTrackerKey(t) == state.TrackerKey && !string.IsNullOrWhiteSpace(t.Msg))))
                await MaintenancePersistence.DeleteAsync(db, key, ct);
            return;
        }
        if (now <= state.LastRejected) return;
        if (!rejected.Contains(state.TrackerKey) || now - state.LastRejected > TimeSpan.FromMinutes(6))
            state = new() { AddedOn = torrent.AddedOn, TrackerKey = rejected[0], FirstRejected = now };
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
        && torrent.DownloadSpeed == 0 && !torrent.SuperSeeding
        && !torrent.IsAutomationExcluded();

    internal static bool CanRetireRejectedEntry(TorrentInfo torrent) => torrent.Progress == 1 && torrent.AmountLeft == 0
        && torrent.UploadSpeed == 0 && torrent.NumLeechs == 0 && torrent.NumSeeds == 0 && !torrent.SuperSeeding
        && !torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase);
    public static bool HealthyTracker(IEnumerable<TorrentTracker> trackers) => trackers.Any(t => t.Tier >= 0 && t.Status == 2 && string.IsNullOrWhiteSpace(t.Msg));
    public static RecoveryIncident Read(TorrentarrDbContext db, TorrentInfo torrent, string kind)
        => ReadIncident(MaintenancePersistence.Read<RecoveryIncident>(db,
            MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "recovery:" + kind)), torrent);

    private static RecoveryIncident ReadIncident(RecoveryIncident state, TorrentInfo torrent)
        => state.AddedOn != 0 && state.AddedOn != torrent.AddedOn ? new() : state;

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
        if (state.AddedOn != 0 && state.AddedOn != torrent.AddedOn) state = new();
        state.AddedOn = torrent.AddedOn;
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
        MaintenancePersistence.Write(db, MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "recovery:" + kind), state);
        transaction.Commit();
    }

    public static bool CanRecycle(RecoveryIncident state, ErrorRecoveryConfig cfg, DateTimeOffset now)
        => state.Stage == "recurring" && state.CompletedAt.HasValue && state.FailureSince.HasValue
            && now - state.FailureSince >= TimeSpan.FromMinutes(cfg.SustainedFailureMinutes)
            && state.LastObserved is { } observed && now >= observed && now - observed <= TimeSpan.FromMinutes(6);

    public static async Task<bool> RequestAsync(TorrentarrDbContext db, ITorrentClient client, TorrentInfo torrent, string kind, ErrorRecoveryConfig cfg, CancellationToken ct)
        => (await RequestWithResultAsync(db, client, torrent, kind, cfg, ct)).Success;

    internal static bool HasPendingRecheck(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var prefix = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "recovery:");
        return db.MaintenanceState.AsNoTracking().Where(s => s.Key.StartsWith(prefix)).Select(s => s.Data).AsEnumerable()
            .Select(data => Newtonsoft.Json.JsonConvert.DeserializeObject<RecoveryIncident>(data))
            .Any(s => s is { Stage: "requested" or "checking", RequestedAt: not null, CompletedAt: null }
                && s.AddedOn == torrent.AddedOn
                && DateTimeOffset.UtcNow < (s.RequestExpiresAt ?? s.RequestedAt.Value.AddHours(1)));
    }

    public static async Task<SafeDeletionResult> RequestWithResultAsync(TorrentarrDbContext db, ITorrentClient client, TorrentInfo torrent, string kind, ErrorRecoveryConfig cfg, CancellationToken ct)
    {
        var key = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "recovery:" + kind);
        if ((await client.GetTorrentsAsync(cancellationToken: ct)).Any(t => t.State.Contains("checking", StringComparison.OrdinalIgnoreCase)))
            return new(false, true, 0, "Another recheck is active on this client; retry after it completes.", Deferred: true);
        string? previousClaim;
        string claimed;
        using (var transaction = db.Database.BeginTransaction())
        {
            previousClaim = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
                .Select(row => row.Data).SingleOrDefaultAsync(ct);
            var state = previousClaim == null ? new RecoveryIncident() : ReadIncident(JsonConvert.DeserializeObject<RecoveryIncident>(previousClaim)
                ?? throw new InvalidDataException("Invalid maintenance state; refusing to discard protection evidence."), torrent);
            var prefix = torrent.ClientInstanceId.ToUpperInvariant() + "|";
            var active = db.MaintenanceState.AsNoTracking().Where(s => s.Key.StartsWith(prefix) && s.Key.Contains("|recovery:") && s.Key != key).ToList()
                .Select(s => Newtonsoft.Json.JsonConvert.DeserializeObject<RecoveryIncident>(s.Data))
                .Any(s => s is { Stage: "requested" or "checking", CompletedAt: null, RequestedAt: not null }
                    && DateTimeOffset.UtcNow < (s.RequestExpiresAt ?? s.RequestedAt.Value.AddHours(1)));
            if (active || TorrentStateCommands.PendingCommand(db, torrent) != null
                || state.Stage is "requested" or "checking" or "unconfirmed")
                return new(false, true, 0, "Recheck deferred: a recovery claim is active or its outcome is unconfirmed.", Deferred: true);
            if (!client.Capabilities.Recheck)
                return new(false, true, 0, "Recheck deferred: this client does not support rechecks.", Deferred: true);
            if (state.Attempts >= cfg.MaxRepairAttempts)
                return new(false, true, 0, "Recheck deferred: the repair attempt limit has been reached; keep the torrent for inspection.", Deferred: true);
            if (state.RequestedAt is { } previous && DateTimeOffset.UtcNow - previous < TimeSpan.FromMinutes(cfg.RetryMinutes))
                return new(false, true, 0, "Recheck deferred: waiting for the configured retry interval.", Deferred: true);
            // A durable claim prevents workers and maintenance from submitting the same check.
            state.AddedOn = torrent.AddedOn;
            state.CheckingAt = null; state.CompletedAt = null; state.FailureSince = null; state.HealthySince = null;
            state.Attempts++; state.RequestedAt = DateTimeOffset.UtcNow; state.RequestExpiresAt = DateTimeOffset.UtcNow.AddMinutes(cfg.RecheckTimeoutMinutes); state.TorrentName = torrent.Name; state.Stage = "requested";
            claimed = JsonConvert.SerializeObject(state);
            MaintenancePersistence.Write(db, key, state); transaction.Commit();
        }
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
        MaintenancePersistence.Write(db, MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "recovery:ErrorRecovery"), state);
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

    public static void ObserveExplicitExits(TorrentarrDbContext db, string client, IReadOnlyList<TorrentInfo> torrents, string recheckCategory)
    {
        var prefix = client.ToUpperInvariant() + "|";
        var active = torrents.Where(t => t.Category.Equals(recheckCategory, StringComparison.OrdinalIgnoreCase)).Select(t => t.Hash.ToUpperInvariant()).ToHashSet();
        var records = db.MaintenanceState.Where(s => s.Key.StartsWith(prefix) && s.Key.EndsWith("|recovery:ExplicitRecheck")).ToList();
        foreach (var record in records)
        {
            var hash = record.Key.Split('|')[1];
            if (!active.Contains(hash)) { db.MaintenanceState.Remove(record); continue; }
            var torrent = torrents.First(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
            if (torrent.IsAutomationExcluded()) continue;
            torrent.ClientInstanceId = client;
            // Keep completed evidence until category exit, without holding an active recheck claim.
            if (Read(db, torrent, "ExplicitRecheck").Stage is "requested" or "checking")
                Observe(db, torrent, "ExplicitRecheck", false, new ErrorRecoveryConfig(), DateTimeOffset.UtcNow);
        }
        db.SaveChanges();
    }
}

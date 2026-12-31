using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Durable dispatch evidence for incompatible torrent state changes. Reads and unrelated
/// mutations do not participate. No database transaction spans a remote request.
/// </summary>
internal static class TorrentStateCommands
{
    internal const string Pause = "storage-pause";
    internal const string Resume = "storage-resume";
    internal const string RoutinePause = "routine-pause";
    internal const string RoutineResume = "routine-resume";
    internal const string Remove = "stall-removal";
    internal const string Delete = "torrent-removal";
    internal const string ProtectedRecycle = "protected-recycle";
    internal const string RecyclePause = "recycle-pause";
    internal const string Park = "failed-category-move";
    internal const string AutomaticManagement = "automatic-management";
    internal const string WorkerOwnerVariable = WorkerHeartbeat.LaunchOwnerVariable;

    internal sealed record Receipt(string ActionId, string Kind, long AddedOn, string Stage, string? TargetCategory,
        long RecordedAt, string Category, string SavePath, string ContentPath,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Owner = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? EndpointBinding = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? RollbackMarker = null);
    internal sealed record Dispatch(string Key, Receipt Receipt, bool Persisted);

    private static string Key(TorrentInfo torrent) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, torrent.EndpointBinding == null
            ? "state-command" : "endpoint:" + torrent.EndpointBinding + "|state-command");

    private static Receipt? PendingUnboundCommand(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (torrent.EndpointBinding == null) return null;
        var legacy = MaintenancePersistence.ReadRaw(db, MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "state-command"));
        if (legacy == null) return null;
        var receipt = Parse(legacy);
        // Existing uncertain commands remain a hold, never proof that this endpoint
        // accepted the action or permission to replay it.
        return (receipt.AddedOn >= torrent.AddedOn && Pending(receipt) || receipt.AddedOn == torrent.AddedOn && receipt.Kind == ProtectedRecycle && receipt.Stage == "confirmed")
            ? receipt with { Stage = "binding-unverified" } : null;
    }

    private static Receipt Parse(string raw) =>
        JsonConvert.DeserializeObject<Receipt>(raw) ?? throw new InvalidDataException("Invalid torrent command evidence.");

    internal static string? StorageRollbackOutcome(Receipt receipt) => receipt.Kind == Pause ? receipt.Stage switch
    {
        "rejected-marker-rollback" => "rejected",
        "superseded-marker-rollback" => "superseded",
        "not-dispatched-marker-rollback" => "not-dispatched",
        _ => null
    } : null;

    private static bool Pending(Receipt receipt) => receipt.Stage is "dispatching" or "uncertain" or "awaiting-observation" or "preparing-pause"
        || StorageRollbackOutcome(receipt) != null;

    internal static Dispatch? PendingStorageRollback(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var receipt = PendingCommand(db, torrent);
        return receipt != null && StorageRollbackOutcome(receipt) != null
            ? new(Key(torrent), receipt, true) : null;
    }

    internal static Receipt? PendingCommand(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite()) return null;
        var raw = MaintenancePersistence.ReadRaw(db, Key(torrent));
        if (raw != null)
        {
            var receipt = Parse(raw);
            if (receipt.AddedOn == torrent.AddedOn && receipt.EndpointBinding == torrent.EndpointBinding && Pending(receipt))
                return receipt;
        }
        return PendingUnboundCommand(db, torrent);
    }

    // A legacy/unverified pause marker must not permit a fresh resume while a different endpoint
    // still has an unresolved command for the same incarnation. This is a hold only, never replay evidence.
    internal static bool HasUnresolvedCommandInOtherBindings(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite() || torrent.EndpointBinding == null) return false;
        var prefix = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "endpoint:");
        var current = Key(torrent);
        return db.MaintenanceState.AsNoTracking().Where(row => row.Key != current && row.Key.StartsWith(prefix)
                && row.Key.EndsWith("|state-command"))
            .Select(row => row.Data).AsEnumerable()
            .Select(Parse).Any(receipt => receipt.AddedOn >= torrent.AddedOn && Pending(receipt));
    }

    internal static void RequireRemovalInspection(TorrentInfo torrent, RemovalDecision? decision)
        => RequireRemovalInspection(torrent.ClientInstanceId, decision);

    internal static void RequireRemovalInspection(string clientId, RemovalDecision? decision)
    {
        if (decision?.Blockers.Any(b => b.Code == "database.timer-contention") == true)
            throw new TorrentProcessingDeferredException(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { clientId }, new HashSet<string>());
        if (decision?.InspectionError is { } error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        if (decision?.Blockers.FirstOrDefault(b => b.Code == "removal.inspection-failed") is { } failed)
            throw new IOException(failed.Reason);
    }

    internal static string? StaleRecycleOutcome(TorrentarrDbContext db, TorrentInfo torrent, long observationStartedAt)
    {
        if (observationStartedAt <= 0 && torrent.ObservedAtUnixSeconds is > 0 and <= 253402300799)
            observationStartedAt = DateTimeOffset.FromUnixTimeSeconds(torrent.ObservedAtUnixSeconds).UtcDateTime.Ticks;
        if (PendingCommand(db, torrent) is { Kind: ProtectedRecycle or RecyclePause } pending
            && CanObserveOutcome(pending, observationStartedAt)
            && DateTime.UtcNow.Ticks - pending.RecordedAt >= TimeSpan.FromSeconds(30).Ticks)
            return pending.Kind == RecyclePause
                ? "The previous recycling pause outcome remains unconfirmed after a fresh torrent observation. Verify the client state before recovery; no mutation was repeated."
                : "The previous protected recycle record removal remains unconfirmed after a fresh torrent observation. Verify the client and recovery manifest; no mutation was repeated.";
        return null;
    }

    internal static void RequireKnownRoutineOutcome(TorrentarrDbContext db, TorrentInfo torrent, string? priorKind = null,
        bool includeAwaiting = false, long observationStartedAt = 0)
    {
        if (StaleRecycleOutcome(db, torrent, observationStartedAt) is { } unresolved)
            throw new IOException(unresolved);
        if (PendingCommand(db, torrent) is { } pending
            && (pending.Kind is ProtectedRecycle or RecyclePause && pending.Stage is "uncertain" or "awaiting-observation" or "dispatching"
                || pending.Kind is RoutinePause or RoutineResume or Delete or Remove
                    && (pending.Stage == "uncertain" || pending.Stage == "awaiting-observation" && (includeAwaiting || pending.Kind == priorKind))))
            throw new TorrentProcessingDeferredException(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>());
    }

    internal static bool HasPendingStorageCommands(TorrentarrDbContext db) => db.Database.IsSqlite()
        && db.MaintenanceState.FromSqlRaw("""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key LIKE '%|state-command'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Kind') END IN ('storage-pause', 'storage-resume')
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('dispatching', 'uncertain', 'awaiting-observation', 'preparing-pause', 'rejected-marker-rollback', 'superseded-marker-rollback', 'not-dispatched-marker-rollback')
            """).Any();

    internal static bool StorageDownloadCompleted(TorrentInfo torrent) => torrent.Progress >= 1 && torrent.ObservedAmountLeft == 0
        && TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State)
        && !torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase);

    internal static bool StorageResumeObserved(TorrentInfo torrent) =>
        TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(torrent.State)
        || StorageDownloadCompleted(torrent) && !IsPaused(torrent);

    internal static bool CanObserveOutcome(Receipt receipt, long observationStartedAt) =>
        receipt.Stage is "uncertain" or "awaiting-observation" && observationStartedAt > receipt.RecordedAt;

    internal static bool CanRetry(Receipt receipt, string kind, long observationStartedAt, int intervalSeconds) =>
        CanObserveOutcome(receipt, observationStartedAt)
        && receipt.Kind == kind && (kind is Pause or Resume or RoutinePause or RoutineResume)
        && DateTime.UtcNow.Ticks - receipt.RecordedAt >= TimeSpan.FromSeconds(Math.Max(30, intervalSeconds)).Ticks;

    /// <summary>
    /// Atomically record a command only if an incompatible command has not already been
    /// dispatched and, for destructive stall actions, storage protection still permits it.
    /// </summary>
    internal static Dispatch? TryDispatch(TorrentarrDbContext db, TorrentInfo torrent, string kind, string? targetCategory = null,
        long observationStartedAt = 0, int retryIntervalSeconds = 30, bool prepareStoragePause = false)
    {
        var key = Key(torrent);
        var receipt = new Receipt(Guid.NewGuid().ToString("N"), kind, torrent.AddedOn,
            prepareStoragePause && kind == Pause ? "preparing-pause" : "dispatching", targetCategory,
            DateTime.UtcNow.Ticks, torrent.Category, torrent.SavePath, torrent.ContentPath, TorrentCommandProcessLease.Id, torrent.EndpointBinding);
        if (!db.Database.IsSqlite()) return new(key, receipt, false);

        using var transaction = db.Database.BeginTransaction();
        if (PendingUnboundCommand(db, torrent) != null) return null;
        var raw = MaintenancePersistence.ReadRaw(db, key);
        if (raw != null)
        {
            var previous = Parse(raw);
            if (previous.EndpointBinding != torrent.EndpointBinding || previous.AddedOn > torrent.AddedOn
                || previous.AddedOn == torrent.AddedOn
                    && (previous.Kind == ProtectedRecycle && previous.Stage == "confirmed"
                        || Pending(previous) && !CanRetry(previous, kind, observationStartedAt, retryIntervalSeconds))) return null;
        }
        if (MaintenanceRecovery.HasPendingRecheck(db, torrent)
            || SharedStorageGuard.BlocksCommand(db, torrent, kind)
            || NativeAliasRecovery.BlocksCommand(db, torrent, kind)
            || (kind is Remove or Park or RoutineResume or AutomaticManagement) && FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent)) return null;
        var data = JsonConvert.SerializeObject(receipt);
        var changed = raw == null
            ? db.Database.ExecuteSqlInterpolated($"""
                INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data})
                ON CONFLICT(Key) DO NOTHING
                """)
            : db.Database.ExecuteSqlInterpolated($"""
                UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={raw}
                """);
        if (changed != 1) return null;
        transaction.Commit();
        return new(key, receipt, true);
    }

    internal static bool IsDefinitiveRejection(FailureDiagnosis? failure)
        => failure is null or { HttpStatus: 400 or 401 or 403 or 404 };

    internal static bool IsPaused(TorrentInfo torrent) =>
        torrent.IsStopped || torrent.State.StartsWith("paused", StringComparison.OrdinalIgnoreCase);

    private sealed record RoutinePauseClaim(string Key, string? Previous, string Staged);

    private static bool TryStageRoutinePause(TorrentarrDbContext db, TorrentInfo torrent, Dispatch command,
        out RoutinePauseClaim? claim)
    {
        claim = null;
        using var transaction = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        if (command.Persisted && PendingCommand(db, torrent) != command.Receipt) return false;
        var key = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "routine-pause");
        var previous = MaintenancePersistence.ReadRaw(db, key);
        var existing = previous == null ? new PauseAttribution()
            : JsonConvert.DeserializeObject<PauseAttribution>(previous) ?? throw new InvalidDataException("Invalid routine pause evidence.");
        if (!existing.Owned || !existing.Matches(torrent))
        {
            var marker = new PauseAttribution { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding };
            claim = new(key, previous, JsonConvert.SerializeObject(marker));
            MaintenancePersistence.Write(db, key, marker);
        }
        transaction?.Commit();
        return true;
    }

    private static void FinishKnownRoutineOutcome(TorrentarrDbContext db, Dispatch command, RoutinePauseClaim? claim, string stage)
    {
        if (claim == null) { RecordOutcome(db, command, stage); return; }
        using var transaction = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        // A known-unsent or rejected attempt cannot erase a previous possible pause or a replacement's claim.
        if (db.Database.IsSqlite())
        {
            // The marker can have the same JSON for a newer command of this incarnation.
            if (TryRecordOutcome(db, command, stage) != null)
            {
                if (claim.Previous == null)
                    db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={claim.Key} AND Data={claim.Staged}");
                else
                    db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={claim.Previous} WHERE Key={claim.Key} AND Data={claim.Staged}");
            }
        }
        else if (MaintenancePersistence.ReadRaw(db, claim.Key) == claim.Staged)
            MaintenancePersistence.Write(db, claim.Key, claim.Previous == null ? new PauseAttribution()
                : JsonConvert.DeserializeObject<PauseAttribution>(claim.Previous) ?? throw new InvalidDataException("Invalid prior routine pause evidence."));
        transaction?.Commit();
    }

    internal static async Task<bool> SetRunningAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry, ITorrentClient client,
        TorrentInfo torrent, bool run, long observedAt, CancellationToken ct, bool ownRoutinePause = false,
        Func<TorrentInfo, bool>? authorizeCurrent = null,
        Func<TorrentInfo, CancellationToken, Task<bool>>? authorizeProtection = null, Action? onDeferred = null,
        Func<CancellationToken, Task<bool>>? prepareEligibility = null, bool throwOnFailure = false)
    {
        ct.ThrowIfCancellationRequested();
        var kind = run ? RoutineResume : RoutinePause;
        Reconcile(db, torrent, observedAt, nonStorageOnly: true);
        var command = TryDispatch(db, torrent, kind, observationStartedAt: observedAt);
        if (command == null) { onDeferred?.Invoke(); return false; }

        RoutinePauseClaim? claim = null;
        bool ready;
        Func<Task<bool>> dispatch;
        try
        {
            dispatch = await RegisteredTorrentClient.PrepareRunningCommandAsync(client, torrent.Hash, run, ct);
            ready = (prepareEligibility == null || await prepareEligibility(ct))
                && (!ownRoutinePause || run || TryStageRoutinePause(db, torrent, command, out claim))
                && await VerifyBeforeStateDispatchAsync(db, config, registry, client, torrent, command, ct, current =>
                    IsPaused(current) == run && !current.SuperSeeding
                    && current.ObservedAmountLeft == torrent.ObservedAmountLeft
                    && (torrent.Ratio < 0 || current.Ratio >= torrent.Ratio)
                    && (torrent.SeedingTime < 0 || current.SeedingTime < 0 || current.SeedingTime >= torrent.SeedingTime)
                    && (!current.IsPrivate.HasValue || current.IsPrivate == torrent.IsPrivate)
                    && current.ReportedRatioLimit == torrent.ReportedRatioLimit && current.ReportedSeedingTimeLimit == torrent.ReportedSeedingTimeLimit
                    && current.InactiveSeedingTimeLimit == torrent.InactiveSeedingTimeLimit
                    && current.ShareLimitAction == torrent.ShareLimitAction && current.ShareLimitsMode == torrent.ShareLimitsMode
                    && current.EffectiveRatioLimit == torrent.EffectiveRatioLimit && current.EffectiveSeedingTimeLimit == torrent.EffectiveSeedingTimeLimit
                    && current.EffectiveInactiveSeedingTimeLimit == torrent.EffectiveInactiveSeedingTimeLimit
                    && (!run || !FreeSpacePauseGuard.IsOwnedOrMarked(db, current))
                    && (authorizeCurrent == null || authorizeCurrent(current)), authorizeProtection);
        }
        catch
        {
            FinishKnownRoutineOutcome(db, command, claim, "not-dispatched");
            throw;
        }
        if (!ready)
        {
            FinishKnownRoutineOutcome(db, command, claim, "not-dispatched");
            onDeferred?.Invoke();
            return false;
        }

        using var failure = FailureObservation.Begin();
        bool accepted;
        try
        {
            accepted = await dispatch();
        }
        catch (Exception ex)
        {
            if (ex is MutationNotDispatchedException) FinishKnownRoutineOutcome(db, command, claim, "not-dispatched");
            else RecordOutcome(db, command, "uncertain");
            throw;
        }

        var rejected = !accepted && failure.Failure is { } diagnosis && IsDefinitiveRejection(diagnosis);
        if (rejected) FinishKnownRoutineOutcome(db, command, claim, "rejected");
        else RecordOutcome(db, command, accepted ? "awaiting-observation" : "uncertain");
        if (!accepted && throwOnFailure) throw UnconfirmedMutation(failure.Failure, run ? "resume" : "pause");
        return accepted;
    }

    private static Exception UnconfirmedMutation(FailureDiagnosis? diagnosis, string operation)
        => diagnosis is not null ? new DependencyHttpException(diagnosis)
            : new IOException($"Torrent client did not confirm the {operation} request.");

    internal static async Task<SafeDeletionResult> ChangePlacementAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, ITorrentClient client, TorrentInfo torrent, string? category, long observedAt, CancellationToken ct,
        Func<TorrentInfo, CancellationToken, Task<bool>>? authorizeProtection = null)
    {
        ct.ThrowIfCancellationRequested();
        Reconcile(db, torrent, observedAt, nonStorageOnly: true);
        var command = TryDispatch(db, torrent, category == null ? AutomaticManagement : Park, category);
        if (command == null)
            return new(false, true, 0, "A competing state command or protection requires reconciliation.", Deferred: true);
        var projection = new SharedStorageGuard.ProjectionTicket(command.Receipt.ActionId, "placement", category);
        var projectionOutcome = "not-dispatched";
        try
        {
            bool ready;
            try
            {
                ready = await VerifyBeforeStateDispatchAsync(db, config, registry, client, torrent, command, ct, current =>
                    current.AutoManaged == torrent.AutoManaged && !FreeSpacePauseGuard.IsOwnedOrMarked(db, current), authorizeProtection, projection);
            }
            catch
            {
                RecordOutcome(db, command, "not-dispatched");
                throw;
            }
            if (!ready)
            {
                RecordOutcome(db, command, "not-dispatched");
                return new(false, true, 0, "Torrent state changed or could not be verified before the placement request was sent.", Deferred: true);
            }

            using var failure = FailureObservation.Begin();
            bool accepted;
            try
            {
                projectionOutcome = "uncertain";
                accepted = category == null
                    ? await client.SetAutomaticManagementAsync([torrent.Hash], true, ct)
                    : await client.SetCategoryAsync([torrent.Hash], category, ct);
            }
            catch (Exception ex)
            {
                projectionOutcome = ex is MutationNotDispatchedException ? "not-dispatched" : "uncertain";
                RecordOutcome(db, command, projectionOutcome);
                throw;
            }
            var rejected = !accepted && IsDefinitiveRejection(failure.Failure);
            projectionOutcome = accepted ? "accepted" : rejected ? "rejected" : "uncertain";
            RecordOutcome(db, command, accepted ? "awaiting-observation" : rejected ? "rejected" : "uncertain");
            return accepted ? new(true, true, 0)
                : new(false, true, 0, rejected ? "Torrent client rejected the placement request." : "Placement outcome is unconfirmed.");
        }
        finally { await SharedStorageGuard.FinishProjectionSafelyAsync(db, projection, projectionOutcome); }
    }

    private static async Task<bool> VerifyBeforeStateDispatchAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, ITorrentClient client, TorrentInfo expected, Dispatch command,
        CancellationToken ct, Func<TorrentInfo, bool> authorize,
        Func<TorrentInfo, CancellationToken, Task<bool>>? authorizeProtection = null, SharedStorageGuard.ProjectionTicket? projection = null)
    {
        bool Ready(TorrentInfo current) => !MaintenanceRecovery.HasPendingRecheck(db, current)
            && !SharedStorageGuard.BlocksCommand(db, current, command.Receipt.Kind)
            && !NativeAliasRecovery.BlocksCommand(db, current, command.Receipt.Kind) && authorize(current)
            && (!command.Persisted || PendingCommand(db, current) == command.Receipt)
            && config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
            && ReferenceEquals(registry.GetClient(expected.ClientInstanceId), client);
        var current = await SeedingService.ReadMutationTargetAsync(config, registry, client, expected, ct, exactRemovalCandidate: true);
        ct.ThrowIfCancellationRequested();
        if (current == null || !Ready(current)) return false;
        var needsStorage = (command.Receipt.Kind is RoutineResume or Resume) && !StorageDownloadCompleted(current);
        var needsPlacement = command.Receipt.Kind is Park or AutomaticManagement;
        if (needsStorage && !await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry, client, current, ct)) return false;
        if (needsPlacement && !await SharedStorageGuard.VerifyPlacementAsync(db, config, registry, client, current, command.Receipt.TargetCategory, ct, projection)) return false;
        if (needsStorage || needsPlacement)
        {
            current = await SeedingService.ReadMutationTargetAsync(config, registry, client, current, ct, exactRemovalCandidate: true);
            if (current == null || !Ready(current)) return false;
        }
        if (authorizeProtection != null)
        {
            // The durable claim may have waited behind a writer. Recheck HnR on this incarnation, then re-read before dispatch.
            if (current.Tags != expected.Tags || current.AutoManaged != expected.AutoManaged || !Ready(current)) return false;
            current = await SeedingService.ReadHnrAuthorizedTargetAsync(config, registry, client, current, authorizeProtection, ct);
            if (current == null || current.Tags != expected.Tags) return false;
        }
        ct.ThrowIfCancellationRequested();
        return Ready(current);
    }

    internal static async Task<bool> DeleteRecordAsync(TorrentarrDbContext db, ITorrentClient client,
        TorrentarrConfig config, TorrentInfo torrent, string kind, TorrentRemovalIntent intent, ISeedingService seeding,
        CancellationToken ct, ITorrentClientRegistry registry, SharedFileFilterService? sharedFilters = null)
    {
        using var configuration = config.BeginOperation();
        using var cycle = config.BeginCycle(ct);
        ct = cycle.Token;
        ct.ThrowIfCancellationRequested();
        var current = await SeedingService.ReadMutationTargetAsync(config, registry, client, torrent, ct, exactRemovalCandidate: true);
        if (current == null) return false;
        var command = TryDispatch(db, current, kind);
        if (command == null) return false;
        bool Hold()
        {
            RecordOutcome(db, command, "not-dispatched");
            return false;
        }
        var dispatched = false;
        using var failure = FailureObservation.Begin();
        try
        {
            if (!await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(db, client, config, torrent, ct, sharedFilters, registry,
                    requireFreshImportClearance: kind == Delete, allowNativeHistoryOnly: true)) return Hold();
            var observationStarted = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            current = await SeedingService.ReadRemovalTargetAsync(config, registry, client, torrent, intent, false, ct);
            if (current == null) return Hold();
            current.ObservedAtUnixSeconds = observationStarted;
            var decision = await seeding.EvaluateRemovalAsync(current, intent, ct);
            RequireRemovalInspection(current, decision);
            if (!(decision?.Allowed ?? (intent == TorrentRemovalIntent.SeedingLimit
                    ? await seeding.CanDeleteTorrentAsync(current, "final record-only removal", ct)
                    : await seeding.CanDeleteTorrentForIntentAsync(current, intent, "final record-only removal", ct)))) return Hold();
            if (kind == Delete && !await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(db, client, config, current, ct,
                    sharedFilters, registry, requireFreshImportClearance: true, allowNativeHistoryOnly: true)) return Hold();
            var final = await SeedingService.ReadRemovalTargetAsync(config, registry, client, current, intent,
                decision?.RegistrationLossRetirement == true, ct);
            if (final == null || !config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                || !ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), client)
                || FreeSpacePauseGuard.IsOwnedOrMarked(db, final) || FailedTorrentReceipt.BlocksRemoval(db, final)
                || ImportRescueReceipt.BlocksRemoval(db, final, intent) || ArrImportService.HasPendingSecondaryQueueAttribution(db, final)
                || MaintenanceRecovery.BlocksAutomaticRemoval(db, final, config.GetTorrentClient(torrent.ClientInstanceId)!.Maintenance.ErrorRecovery))
                return Hold();
            ct.ThrowIfCancellationRequested();
            dispatched = true;
            using var history = WorkerHistory.ForRemoval(final, intent, decision);
            var accepted = await client.DeleteTorrentsAsync([final.Hash], deleteFiles: false, ct);
            RecordOutcome(db, command, accepted ? "confirmed" : "rejected");
            if (accepted) return true;
        }
        catch (Exception ex)
        {
            RecordOutcome(db, command, !dispatched || ex is MutationNotDispatchedException ? "not-dispatched" : "uncertain");
            throw;
        }
        // The interface guarantees false is a definite rejection, not an unknown outcome.
        throw UnconfirmedMutation(failure.Failure, "record removal");
    }

    internal static Dispatch? TryAdmitRecycleResume(TorrentarrDbContext db, TorrentInfo torrent, Dispatch removal)
    {
        if (!removal.Persisted || removal.Key != Key(torrent) || removal.Receipt.AddedOn != torrent.AddedOn
            || removal.Receipt.EndpointBinding != torrent.EndpointBinding || removal.Receipt.Stage != "dispatching"
            || removal.Receipt.Category != torrent.Category || removal.Receipt.SavePath != torrent.SavePath
            || removal.Receipt.ContentPath != torrent.ContentPath || removal.Receipt.Kind is not (Delete or Remove) || !IsPaused(torrent)) return null;
        using var transaction = db.Database.BeginTransaction();
        if (PendingCommand(db, torrent) != removal.Receipt || FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent)
            || MaintenanceRecovery.HasPendingRecheck(db, torrent) || SharedStorageGuard.BlocksResume(db, torrent)
            || NativeAliasRecovery.HasUnverified(db, torrent)) return null;
        var key = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "routine-pause");
        var owner = MaintenancePersistence.Read<PauseAttribution>(db, key);
        if (owner.Owned && !owner.Matches(torrent) && owner.AddedOn >= torrent.AddedOn) return null;
        var resume = TryRecordOutcome(db, removal, "dispatching", RoutineResume);
        if (resume == null) return null;
        // The recycle pause was observed before rollback. Keep its ownership until native activity is observed.
        MaintenancePersistence.Write(db, key, new PauseAttribution { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding });
        transaction.Commit();
        return resume;
    }

    internal static void RecordOutcome(TorrentarrDbContext db, Dispatch command, string stage)
        => TryRecordOutcome(db, command, stage);

    internal static Dispatch? TryRecordOutcome(TorrentarrDbContext db, Dispatch command, string stage, string? kind = null, string? rollbackMarker = null)
    {
        if (!command.Persisted) return null;
        var old = JsonConvert.SerializeObject(command.Receipt);
        // An observation collected while the original request was underway cannot settle its outcome.
        var receipt = command.Receipt with
        {
            Stage = stage,
            Kind = kind ?? command.Receipt.Kind,
            RecordedAt = DateTime.UtcNow.Ticks,
            RollbackMarker = rollbackMarker ?? command.Receipt.RollbackMarker
        };
        var data = JsonConvert.SerializeObject(receipt);
        return db.Database.ExecuteSqlInterpolated($"""
            UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={command.Key} AND Data={old}
            """) == 1 ? command with { Receipt = receipt } : null;
    }

    // A verified child exit proves only that it can no longer send, not whether the remote accepted.
    // Timestamp the transition so only observations started after the exit can settle it. State and tag receipts share the same owner fields.
    internal static Task<int> MarkExitedWorkerCommandsUncertainAsync(TorrentarrDbContext db, string owner,
        long exitObservedAt, CancellationToken ct)
        => db.Database.IsSqlite()
            ? db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE torrentarr_maintenance_state
                SET Data=json_set(Data, '$.Stage', CASE
                    WHEN json_extract(Data, '$.Stage') = 'preparing-pause' THEN
                        CASE WHEN json_extract(Data, '$.RollbackMarker') IN ('library', 'tag')
                            THEN 'not-dispatched-marker-rollback' ELSE 'not-dispatched' END
                    ELSE 'uncertain' END, '$.RecordedAt', {exitObservedAt})
                WHERE (Key LIKE '%|state-command' OR Key LIKE '%|tag-command:%')
                    AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('dispatching', 'preparing-pause')
                    AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Owner') END = {owner}
                """, ct)
            : Task.FromResult(0);

    // Only observed target states settle an ambiguous pause/resume/move. An uncertain
    // deletion against an unchanged live torrent must not be blindly repeated.
    internal static void Reconcile(TorrentarrDbContext db, TorrentInfo torrent, long observationStartedAt, string? onlyKind = null,
        bool nonStorageOnly = false)
    {
        if (!db.Database.IsSqlite()) return;
        var key = Key(torrent);
        var raw = MaintenancePersistence.ReadRaw(db, key);
        if (raw == null) return;
        var receipt = Parse(raw);
        if (receipt.EndpointBinding != torrent.EndpointBinding || !Pending(receipt) || receipt.AddedOn > torrent.AddedOn || observationStartedAt <= receipt.RecordedAt
            || onlyKind != null && receipt.Kind != onlyKind
            || nonStorageOnly && receipt.Kind is Pause or Resume) return;
        if ((StorageRollbackOutcome(receipt) ?? (receipt.Stage == "preparing-pause" ? "not-dispatched" : null)) is { } rollbackOutcome)
        {
            if (receipt.AddedOn != torrent.AddedOn)
                SetObservedOutcome(db, key, raw, receipt, rollbackOutcome, torrent.ClientInstanceId, torrent.Hash);
            return;
        }
        // A live request can still retry after its target first becomes visible.
        if (receipt.AddedOn == torrent.AddedOn && !CanObserveOutcome(receipt, observationStartedAt)) return;
        var stage = receipt.AddedOn != torrent.AddedOn
            || StorageDownloadCompleted(torrent) && (receipt.Kind == Pause || receipt.Kind == Resume && IsPaused(torrent)) ? "superseded"
            : receipt.Kind == Pause && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(torrent.State)
                || receipt.Kind == Resume && StorageResumeObserved(torrent)
                || receipt.Kind is RoutinePause or RecyclePause && IsPaused(torrent)
                || receipt.Kind == RoutineResume && (TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(torrent.State)
                    || TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State) && !IsPaused(torrent)
                        && !torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase))
                || !torrent.State.Equals("moving", StringComparison.OrdinalIgnoreCase)
                    && (receipt.Kind == Park && torrent.Category == receipt.TargetCategory
                        || receipt.Kind == AutomaticManagement && torrent.AutoManaged == true)
            ? "confirmed" : null;
        if (stage == null) return;
        SetObservedOutcome(db, key, raw, receipt, stage);
    }

    internal static void ReconcileAbsent(TorrentarrDbContext db, FreeSpaceInventory inventory)
    {
        if (!db.Database.IsSqlite()) return;
        var present = inventory.Torrents.Select(item => Key(item.Torrent)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var commands = db.MaintenanceState.AsNoTracking()
            .Where(row => row.Key.EndsWith("|state-command")).Select(row => new { row.Key, row.Data }).ToList();
        foreach (var row in commands)
        {
            if (present.Contains(row.Key)) continue;
            var separator = row.Key.IndexOf('|');
            if (separator <= 0 || !inventory.ObservedClients.TryGetValue(row.Key[..separator], out var observedAt)) continue;
            var receipt = Parse(row.Data);
            if (receipt.EndpointBinding != inventory.ObservedEndpoints.GetValueOrDefault(row.Key[..separator])
                || !Pending(receipt) || receipt.Kind == ProtectedRecycle || observedAt <= receipt.RecordedAt) continue;
            if ((StorageRollbackOutcome(receipt) ?? (receipt.Stage == "preparing-pause" ? "not-dispatched" : null)) is { } rollbackOutcome)
            {
                var hashEnd = row.Key.IndexOf('|', separator + 1);
                var actualClient = inventory.ObservedClients.Keys.First(id => id.Equals(row.Key[..separator], StringComparison.OrdinalIgnoreCase));
                SetObservedOutcome(db, row.Key, row.Data, receipt, rollbackOutcome, actualClient, row.Key[(separator + 1)..hashEnd]);
            }
            else SetObservedOutcome(db, row.Key, row.Data, receipt, receipt.Kind is Remove or Delete ? "confirmed" : "superseded");
        }
    }

    private static void SetObservedOutcome(TorrentarrDbContext db, string key, string raw, Receipt receipt, string stage,
        string? rollbackClient = null, string? rollbackHash = null)
    {
        var data = JsonConvert.SerializeObject(receipt with { Stage = stage });
        var retireLibraryMarker = rollbackClient != null && rollbackHash != null && receipt.RollbackMarker == "library";
        using var transaction = retireLibraryMarker || stage == "confirmed" && receipt.Kind == RoutineResume
            ? db.Database.BeginTransaction() : null;
        var updated = db.Database.ExecuteSqlInterpolated($"""
            UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={raw}
            """);
        if (transaction == null) return;
        if (retireLibraryMarker)
        {
            if (updated == 1)
                TaglessTorrentLibraryHelper.ClearRollbackMarker(db, rollbackClient!, rollbackHash!, receipt.AddedOn, allowUnbound: false, receipt.EndpointBinding);
            transaction.Commit();
            return;
        }
        var clientEnd = key.IndexOf('|');
        var hashEnd = key.IndexOf('|', clientEnd + 1);
        var pauseKey = key[..(hashEnd + 1)] + "routine-pause";
        var claim = MaintenancePersistence.Read<PauseAttribution>(db, pauseKey);
        if (updated == 1 && claim.AddedOn == receipt.AddedOn && claim.EndpointBinding == receipt.EndpointBinding)
            MaintenancePersistence.Write(db, pauseKey, new PauseAttribution());
        transaction.Commit();
    }
}

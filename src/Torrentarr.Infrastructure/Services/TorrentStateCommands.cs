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
    internal const string DuplicateRetain = "duplicate-survivor";
    internal const string NativeTrackerAdd = "native-tracker-add";
    internal const string NativeTrackerRemove = "native-tracker-remove";
    internal const string NativeShareLimit = "native-share-limit";
    internal const string NativeSuperSeed = "native-super-seed";
    private const string UnreadableState = "unreadable-state-command";
    internal const string ProtectedRecycle = "protected-recycle";
    internal const string RecyclePause = "recycle-pause";
    internal const string Park = "failed-category-move";
    internal const string AutomaticManagement = "automatic-management";
    internal const string WorkerOwnerVariable = WorkerHeartbeat.LaunchOwnerVariable;

    internal sealed record Receipt(string ActionId, string Kind, long AddedOn, string Stage, string? TargetCategory,
        long RecordedAt, string Category, string SavePath, string ContentPath,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Owner = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? EndpointBinding = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? RollbackMarker = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? PairKey = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] long? PairRemovalObservedAt = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? PairPayloadProof = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] long? PairLastAttemptAt = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] bool? PairProjectionReserved = null);
    internal sealed record Dispatch(string Key, Receipt Receipt, bool Persisted);

    private static string Key(TorrentInfo torrent) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, torrent.EndpointBinding == null
            ? "state-command" : "endpoint:" + torrent.EndpointBinding + "|state-command");

    private static bool BoundCommandKey(string key, Receipt receipt)
        => key.Split('|') is [var client, var hash, var scope, "state-command"]
            && client.Length > 0 && hash.Length > 0
            && QueueReceiptEndpointScope.Known(receipt.EndpointBinding)
            && scope == "endpoint:" + receipt.EndpointBinding;

    private static Receipt? PendingUnboundCommand(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (torrent.EndpointBinding == null) return null;
        var legacy = MaintenancePersistence.ReadRaw(db, MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "state-command"));
        if (legacy == null) return null;
        var receipt = TryParse(legacy);
        if (receipt == null) return UnreadableHold(torrent);
        // Existing uncertain commands remain a hold, never proof that this endpoint
        // accepted the action or permission to replay it.
        return (receipt.AddedOn >= torrent.AddedOn && Pending(receipt) || receipt.AddedOn == torrent.AddedOn && receipt.Kind == ProtectedRecycle && receipt.Stage == "confirmed")
            ? receipt with { Stage = "binding-unverified" } : null;
    }

    private static Receipt Parse(string raw) =>
        JsonConvert.DeserializeObject<Receipt>(raw) ?? throw new InvalidDataException("Invalid torrent command evidence.");

    private static Receipt? TryParse(string raw)
    {
        try { return Parse(raw); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; }
    }

    // In-memory hold only: no synthetic evidence is written, observed or replayed.
    private static Receipt UnreadableHold(TorrentInfo torrent) => new("", UnreadableState, torrent.AddedOn,
        "uncertain", null, long.MaxValue, torrent.Category, torrent.SavePath, torrent.ContentPath, EndpointBinding: torrent.EndpointBinding);

    internal static string? StorageRollbackOutcome(Receipt receipt) => receipt.Kind == Pause ? receipt.Stage switch
    {
        "rejected-marker-rollback" => "rejected",
        "superseded-marker-rollback" => "superseded",
        "not-dispatched-marker-rollback" => "not-dispatched",
        _ => null
    } : null;

    private static bool Pending(Receipt receipt) => receipt.Stage is "dispatching" or "uncertain" or "awaiting-observation" or "preparing-pause"
        || StorageRollbackOutcome(receipt) != null;

    private static bool ValidPairReceiptShape(Receipt receipt)
        => receipt.PairKey?.Split('|') is [{ Length: > 0 }, { Length: > 0 }, var peerScope, "state-command"]
            && peerScope.StartsWith("endpoint:", StringComparison.Ordinal) && QueueReceiptEndpointScope.Known(peerScope[9..])
            && Guid.TryParseExact(receipt.ActionId, "N", out _) && receipt.AddedOn > 0 && QueueReceiptEndpointScope.Known(receipt.EndpointBinding)
            && receipt.RecordedAt > 0 && receipt.RecordedAt <= DateTime.MaxValue.Ticks
            && receipt.Category != null && receipt.SavePath != null && receipt.ContentPath != null && receipt.TargetCategory == null && receipt.RollbackMarker == null
            && receipt.Stage is "dispatching" or "uncertain" or "awaiting-observation" or "confirmed" or "rejected" or "not-dispatched"
            && (receipt.Kind == Delete && receipt.PairPayloadProof == null
                && (receipt.PairRemovalObservedAt == null || receipt.PairRemovalObservedAt is > 0 && receipt.PairRemovalObservedAt <= DateTime.MaxValue.Ticks)
                && (receipt.PairLastAttemptAt == null || receipt.PairLastAttemptAt is > 0 && receipt.PairLastAttemptAt <= DateTime.MaxValue.Ticks)
                || receipt.Kind == DuplicateRetain && DuplicateTorrentPayload.IsValidProof(receipt.PairPayloadProof)
                && receipt.PairRemovalObservedAt == null && receipt.PairLastAttemptAt == null);

    private static bool ValidPendingPairReceipts(string key, Receipt candidate, string peerKey, Receipt? survivor)
        => survivor != null && key != peerKey && candidate.Kind == Delete && survivor.Kind == DuplicateRetain
            && ValidPairReceiptShape(candidate) && ValidPairReceiptShape(survivor)
            && BoundCommandKey(key, candidate) && BoundCommandKey(peerKey, survivor)
            && candidate.PairKey == peerKey && survivor.PairKey == key && candidate.ActionId == survivor.ActionId
            && candidate.PairProjectionReserved == survivor.PairProjectionReserved
            && candidate.Stage is "dispatching" or "uncertain" or "awaiting-observation"
            && survivor.Stage is "dispatching" or "uncertain" or "awaiting-observation";

    private static bool PairReceiptRequiresHold(TorrentarrDbContext db, Receipt receipt)
        => receipt.PairKey != null && (!ValidPairReceiptShape(receipt) || Pending(receipt) || SharedStorageGuard.HasActiveProjectionReceipt(db, receipt.ActionId));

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
            var receipt = TryParse(raw);
            if (receipt == null) return UnreadableHold(torrent);
            if (receipt.AddedOn == torrent.AddedOn && receipt.EndpointBinding == torrent.EndpointBinding && Pending(receipt))
                return receipt;
            if (PairReceiptRequiresHold(db, receipt)) return UnreadableHold(torrent);
        }
        return PendingUnboundCommand(db, torrent) ?? (SharedStorageGuard.HasActiveDuplicateProjection(db, torrent) ? UnreadableHold(torrent) : null);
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
            .Select(TryParse).Any(receipt => receipt == null || receipt.AddedOn >= torrent.AddedOn && Pending(receipt));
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
            && (pending.Kind == UnreadableState || pending.Kind is ProtectedRecycle or RecyclePause && pending.Stage is "uncertain" or "awaiting-observation" or "dispatching"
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

    internal static bool HasPendingDuplicatePairs(TorrentarrDbContext db) => db.Database.IsSqlite()
        && db.MaintenanceState.FromSqlRaw("""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE substr(Key, -14) = '|state-command' AND instr(Data, '"PairKey"') > 0
                AND CASE WHEN json_valid(Data) THEN json_type(Data, '$.PairKey') END = 'text'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('dispatching', 'uncertain', 'awaiting-observation')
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
        if (!TryWriteDispatch(db, torrent, key, receipt, observationStartedAt, retryIntervalSeconds)) return null;
        transaction.Commit();
        return new(key, receipt, true);
    }

    // Native policy changes have their own endpoint/hash scoped receipt. This
    // shares crash/backup/pruning behavior with state commands without making
    // ordinary pause/resume wait for unrelated normal tracker or limit updates.
    private static string NativePolicyKey(TorrentInfo torrent) => MaintenancePersistence.Key("", torrent.Hash,
        "endpoint:" + torrent.EndpointBinding + "|native-policy-command");

    internal const string NativePolicyUnreadableCode = "maintenance.native-policy-evidence-unreadable";
    internal static bool HasUnreadableNativePolicyEvidence(TorrentarrDbContext db, string endpoint, string hash)
    {
        if (MaintenancePersistence.ReadRaw(db, MaintenancePersistence.Key("", hash, "endpoint:" + endpoint + "|native-policy-command")) is not { } raw) return false;
        return !ValidNativePolicyReceipt(TryParse(raw), endpoint);
    }

    internal static bool IsUnreadableNativePolicy(Receipt? receipt) => receipt?.Kind == UnreadableState;
    internal static OperationalIssueReport NativePolicyUnreadableIssue(TorrentInfo torrent)
        => new(NativePolicyUnreadableCode, "automation", "Native torrent policy evidence is unreadable",
            "An existing exact native policy receipt cannot be interpreted. Conflicting changes are withheld to preserve the torrent.",
            "Inspect the application's database backup or restore valid policy evidence. No unverified request will be replayed or discarded.",
            ClientInstance: torrent.ClientInstanceId, SubjectType: "native-policy-evidence",
            SubjectId: torrent.EndpointBinding + ":" + torrent.Hash.ToUpperInvariant(), Severity: "warning", Target: "maintenance",
            Evidence: new(AffectedTorrents: 1, TorrentHashes: [torrent.Hash]));

    internal const string NativePolicyIssueCode = "maintenance.native-policy-unverified";
    internal static OperationalIssueReport NativePolicyIssue(TorrentInfo torrent, Receipt pending)
        => new(NativePolicyIssueCode, "automation", "Native torrent policy change could not be verified",
            "The previous policy request is still unconfirmed; incompatible changes and duplicate removal are withheld for this torrent.",
            "Check the torrent's tracker list or native share settings against the configuration. Torrentarr will verify the current state without replaying the old request.",
            ClientInstance: torrent.ClientInstanceId, SubjectType: "native-policy", SubjectId: pending.ActionId,
            Severity: "warning", Target: "maintenance", Evidence: new(AffectedTorrents: 1, TorrentHashes: [torrent.Hash], Detail: pending.Kind));

    internal static bool IsNativePolicyKind(string kind) => kind is NativeTrackerAdd or NativeTrackerRemove or NativeShareLimit or NativeSuperSeed;

    internal sealed record NativePolicyTarget(string[]? TrackerDigests = null, double? Ratio = null,
        long? SeedingMinutes = null, long? InactiveMinutes = null, bool? SuperSeeding = null);

    internal static NativePolicyTarget? ReadNativePolicyTarget(string kind, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var value = Newtonsoft.Json.Linq.JObject.Parse(json);
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { nameof(NativePolicyTarget.TrackerDigests), nameof(NativePolicyTarget.Ratio),
                nameof(NativePolicyTarget.SeedingMinutes), nameof(NativePolicyTarget.InactiveMinutes), nameof(NativePolicyTarget.SuperSeeding) };
            if (value.Properties().Any(property => !allowed.Remove(property.Name))) return null;
            var target = value.ToObject<NativePolicyTarget>();
            if (target == null) return null;
            var tracker = value.GetValue(nameof(NativePolicyTarget.TrackerDigests), StringComparison.OrdinalIgnoreCase);
            var ratio = value.GetValue(nameof(NativePolicyTarget.Ratio), StringComparison.OrdinalIgnoreCase);
            var seed = value.GetValue(nameof(NativePolicyTarget.SeedingMinutes), StringComparison.OrdinalIgnoreCase);
            var inactive = value.GetValue(nameof(NativePolicyTarget.InactiveMinutes), StringComparison.OrdinalIgnoreCase);
            var super = value.GetValue(nameof(NativePolicyTarget.SuperSeeding), StringComparison.OrdinalIgnoreCase);
            bool Empty(Newtonsoft.Json.Linq.JToken? field) => field == null || field.Type == Newtonsoft.Json.Linq.JTokenType.Null;
            bool Limit(double? number) => number.HasValue && double.IsFinite(number.Value) && (number.Value is -2 or -1 || number.Value >= 0);
            return kind switch
            {
                NativeTrackerAdd or NativeTrackerRemove when tracker is Newtonsoft.Json.Linq.JArray vector && vector.Count > 0
                    && vector.All(entry => entry.Type == Newtonsoft.Json.Linq.JTokenType.String && QueueReceiptEndpointScope.Known((string?)entry))
                    && Empty(ratio) && Empty(seed) && Empty(inactive) && Empty(super) => target,
                NativeShareLimit when ratio?.Type is Newtonsoft.Json.Linq.JTokenType.Integer or Newtonsoft.Json.Linq.JTokenType.Float
                    && seed?.Type == Newtonsoft.Json.Linq.JTokenType.Integer && Limit(target.Ratio) && target.SeedingMinutes is >= -2
                    && (Empty(inactive) || inactive?.Type == Newtonsoft.Json.Linq.JTokenType.Integer && target.InactiveMinutes is >= -2)
                    && Empty(tracker) && Empty(super) => target,
                NativeSuperSeed when super?.Type == Newtonsoft.Json.Linq.JTokenType.Boolean && target.SuperSeeding.HasValue
                    && Empty(tracker) && Empty(ratio) && Empty(seed) && Empty(inactive) => target,
                _ => null
            };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or OverflowException or InvalidCastException) { return null; }
    }

    private static bool ValidNativePolicyReceipt(Receipt? receipt, string? endpoint) => receipt != null
        && IsNativePolicyKind(receipt.Kind) && QueueReceiptEndpointScope.Known(endpoint) && receipt.EndpointBinding == endpoint
        && Guid.TryParseExact(receipt.ActionId, "N", out _) && receipt.AddedOn > 0 && receipt.RecordedAt > 0 && receipt.RecordedAt <= DateTime.MaxValue.Ticks
        && ReadNativePolicyTarget(receipt.Kind, receipt.TargetCategory) != null && receipt.Category != null && receipt.SavePath != null && receipt.ContentPath != null
        && receipt.Stage is "dispatching" or "uncertain" or "awaiting-observation" or "confirmed" or "superseded" or "rejected" or "not-dispatched"
        && receipt.PairKey == null && receipt.PairPayloadProof == null && receipt.PairProjectionReserved == null
        && receipt.PairLastAttemptAt == null && receipt.PairRemovalObservedAt == null && receipt.RollbackMarker == null;

    internal static bool CanPruneNativePolicyReceipt(string key, string raw, long cutoff)
    {
        var fields = key.Split('|');
        var receipt = TryParse(raw);
        return fields is ["", { Length: > 0 }, var scope, "native-policy-command"] && scope.StartsWith("endpoint:", StringComparison.Ordinal)
            && ValidNativePolicyReceipt(receipt, scope[9..]) && receipt!.RecordedAt < cutoff && !Pending(receipt);
    }

    internal static Receipt? PendingNativePolicyCommand(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(torrent)) return null;
        if (MaintenancePersistence.ReadRaw(db, NativePolicyKey(torrent)) is not { } raw) return null;
        var receipt = TryParse(raw);
        if (!ValidNativePolicyReceipt(receipt, torrent.EndpointBinding)) return UnreadableHold(torrent);
        return Pending(receipt!) ? receipt : null;
    }

    internal static Dispatch? TryDispatchNativePolicy(TorrentarrDbContext db, TorrentInfo torrent, string kind, string target)
    {
        if (!IsNativePolicyKind(kind) || ReadNativePolicyTarget(kind, target) == null)
            throw new ArgumentException("Unsupported native policy command or target evidence.", nameof(kind));
        var key = NativePolicyKey(torrent);
        var receipt = new Receipt(Guid.NewGuid().ToString("N"), kind, torrent.AddedOn, "dispatching", target,
            DateTime.UtcNow.Ticks, torrent.Category, torrent.SavePath, torrent.ContentPath, TorrentCommandProcessLease.Id, torrent.EndpointBinding);
        if (!db.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(torrent)) return new(key, receipt, false);
        using var tx = db.Database.BeginTransaction();
        if (HasPendingDuplicatePair(db, torrent) || PendingNativePolicyCommand(db, torrent) != null) return null;
        var raw = MaintenancePersistence.ReadRaw(db, key);
        var previous = raw == null ? null : TryParse(raw);
        if (raw != null && (!ValidNativePolicyReceipt(previous, torrent.EndpointBinding) || previous!.AddedOn > torrent.AddedOn)) return null;
        var data = JsonConvert.SerializeObject(receipt);
        var applied = raw == null
            ? db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO NOTHING")
            : db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={raw}");
        if (applied != 1) return null;
        tx.Commit();
        return new(key, receipt, true);
    }

    internal static bool ObserveNativePolicy(TorrentarrDbContext db, TorrentInfo torrent, Receipt expected, long observedAt)
    {
        if (!db.Database.IsSqlite() || !ValidNativePolicyReceipt(expected, expected.EndpointBinding) || !CanObserveOutcome(expected, observedAt)
            || torrent.AddedOn != expected.AddedOn || torrent.EndpointBinding != expected.EndpointBinding) return false;
        var key = NativePolicyKey(torrent);
        var raw = MaintenancePersistence.ReadRaw(db, key);
        if (raw == null || TryParse(raw) != expected) return false;
        return FinishNativePolicy(db, key, raw, expected, "confirmed", torrent.ClientInstanceId, torrent.Hash);
    }

    internal static bool SupersedeNativePolicy(TorrentarrDbContext db, TorrentInfo observed, Receipt expected, long observedAt)
    {
        if (!db.Database.IsSqlite() || !ValidNativePolicyReceipt(expected, expected.EndpointBinding) || !CanObserveOutcome(expected, observedAt)
            || observed.EndpointBinding != expected.EndpointBinding || observed.AddedOn <= expected.AddedOn) return false;
        var key = NativePolicyKey(observed);
        var raw = MaintenancePersistence.ReadRaw(db, key);
        if (raw == null || TryParse(raw) != expected) return false;
        return FinishNativePolicy(db, key, raw, expected, "superseded", observed.ClientInstanceId, observed.Hash);
    }

    private static bool FinishNativePolicy(TorrentarrDbContext db, string key, string raw, Receipt expected, string stage, string client, string hash)
    {
        using var transaction = db.Database.BeginTransaction();
        var next = JsonConvert.SerializeObject(expected with { Stage = stage });
        if (db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={key} AND Data={raw}") != 1) return false;
        AppendReconciliationHistory(db, expected, client, hash, stage, "native-policy-reconciliation",
            stage == "confirmed" ? "Native policy change verified on the exact torrent." : "Old native policy change retired after authoritative incarnation replacement or absence.", "{}");
        transaction.Commit();
        return true;
    }

    // Both incarnations are admitted in one durable transaction. No transaction spans native IO.
    internal static (Dispatch Removal, Dispatch Survivor)? TryDispatchDuplicatePair(TorrentarrDbContext db, TorrentInfo candidate, TorrentInfo survivor, string survivorProof,
        TorrentarrConfig? config = null, SharedStorageGuard.DuplicateProjectionPlan? projection = null)
    {
        if ((config == null) != (projection == null) || DuplicateTorrentPayload.IsNativeRecordProof(survivorProof) && (projection != null || candidate.EndpointBinding != survivor.EndpointBinding)
            || !db.Database.IsSqlite() || !DuplicateTorrentPayload.IsValidProof(survivorProof) || !TorrentLibraryIdentity.IsBound(candidate) || !TorrentLibraryIdentity.IsBound(survivor)
            || candidate.IsAutomationExcluded() || survivor.IsAutomationExcluded()
            || candidate.EndpointBinding == survivor.EndpointBinding && candidate.Hash.Equals(survivor.Hash, StringComparison.OrdinalIgnoreCase)) return null;
        var candidateKey = Key(candidate);
        var survivorKey = Key(survivor);
        if (candidateKey == survivorKey) return null;
        using var transaction = db.Database.BeginTransaction();
        var actionId = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow.Ticks;
        Receipt Create(TorrentInfo torrent, string kind, string peer) => new(actionId, kind, torrent.AddedOn, "dispatching", null,
            now, torrent.Category, torrent.SavePath, torrent.ContentPath, TorrentCommandProcessLease.Id, torrent.EndpointBinding, PairKey: peer);
        var removal = Create(candidate, Delete, survivorKey) with { PairProjectionReserved = projection == null ? null : true };
        var retained = Create(survivor, DuplicateRetain, candidateKey) with { PairPayloadProof = survivorProof, PairProjectionReserved = projection == null ? null : true };
        if (FreeSpacePauseGuard.IsOwnedOrMarked(db, candidate) || FreeSpacePauseGuard.IsOwnedOrMarked(db, survivor)
            || HasUnresolvedCommandInOtherBindings(db, candidate) || HasUnresolvedCommandInOtherBindings(db, survivor)
            || HasAliasedPendingStateCommand(db, candidate, candidateKey, pairedOnly: false)
            || HasAliasedPendingStateCommand(db, survivor, survivorKey, pairedOnly: false)
            || MaintenanceRecovery.HasPendingNativeRecheck(db, candidate) || MaintenanceRecovery.HasPendingNativeRecheck(db, survivor)
            || PendingNativePolicyCommand(db, candidate) != null || PendingNativePolicyCommand(db, survivor) != null
            || SharedStorageGuard.HasActiveProjectionForPair(db, candidate, survivor)
            || NativeAliasRecovery.HasUnverified(db, survivor)
            || !TryWriteDispatch(db, candidate, candidateKey, removal, 0, 30)
            || !TryWriteDispatch(db, survivor, survivorKey, retained, 0, 30)
            || projection != null && !SharedStorageGuard.StoreDuplicateProjection(db, config!, candidate, survivor, actionId, projection)) return null;
        transaction.Commit();
        return (new(candidateKey, removal, true), new(survivorKey, retained, true));
    }

    private static bool TryWriteDispatch(TorrentarrDbContext db, TorrentInfo torrent, string key, Receipt receipt,
        long observationStartedAt, int retryIntervalSeconds)
    {
        var kind = receipt.Kind;
        if (PendingUnboundCommand(db, torrent) != null || SharedStorageGuard.HasActiveDuplicateProjection(db, torrent)
            || HasAliasedPendingStateCommand(db, torrent, key, pairedOnly: true)) return false;
        var raw = MaintenancePersistence.ReadRaw(db, key);
        if (raw != null)
        {
            var previous = TryParse(raw);
            if (previous == null || previous.EndpointBinding != torrent.EndpointBinding || previous.AddedOn > torrent.AddedOn
                || previous.AddedOn == torrent.AddedOn
                    && (previous.Kind == ProtectedRecycle && previous.Stage == "confirmed"
                        || Pending(previous) && !CanRetry(previous, kind, observationStartedAt, retryIntervalSeconds))
                || PairReceiptRequiresHold(db, previous)) return false;
        }
        if (MaintenanceRecovery.HasPendingRecheck(db, torrent)
            || SharedStorageGuard.BlocksCommand(db, torrent, kind)
            || NativeAliasRecovery.BlocksCommand(db, torrent, kind)
            || (kind is Remove or Park or RoutineResume or AutomaticManagement) && FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent)) return false;
        var data = JsonConvert.SerializeObject(receipt);
        var changed = raw == null
            ? db.Database.ExecuteSqlInterpolated($"""
                INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data})
                ON CONFLICT(Key) DO NOTHING
                """)
            : db.Database.ExecuteSqlInterpolated($"""
                UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={raw}
                """);
        return changed == 1;
    }

    private static bool HasAliasedPendingStateCommand(TorrentarrDbContext db, TorrentInfo torrent, string key, bool pairedOnly)
    {
        if (!db.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(torrent)) return false;
        var hash = torrent.Hash.ToUpperInvariant();
        var lower = hash + "|";
        var upper = hash + "}";
        // Ordinary actions seek the small pair index. Pair creation also checks any already-pending alias action.
        var query = pairedOnly ? db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE substr(Key, -14) = '|state-command' AND instr(Data, '"PairKey"') > 0
                AND substr(Key, instr(Key, '|') + 1) >= {lower}
                AND substr(Key, instr(Key, '|') + 1) < {upper}
            """) : db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state WHERE substr(Key, -14) = '|state-command'
                AND substr(Key, instr(Key, '|') + 1) >= {lower}
                AND substr(Key, instr(Key, '|') + 1) < {upper}
            """);
        foreach (var row in query.AsNoTracking().Where(row => !pairedOnly || row.Key != key).AsEnumerable())
        {
            var fields = row.Key.Split('|');
            var keyEndpoint = fields is [_, _, var scope, "state-command"] && scope.StartsWith("endpoint:", StringComparison.Ordinal)
                ? scope["endpoint:".Length..] : null;
            var receipt = TryParse(row.Data);
            if (receipt == null)
            {
                // A corrupt typed receipt may still have readable endpoint scope.
                // Never block a different known native endpoint just because its
                // torrent hash happens to match.
                string? rawEndpoint = null;
                try
                {
                    var json = Newtonsoft.Json.Linq.JObject.Parse(row.Data);
                    if (pairedOnly && json["PairKey"] == null) continue;
                    rawEndpoint = json["EndpointBinding"]?.Type == Newtonsoft.Json.Linq.JTokenType.String
                        ? (string?)json["EndpointBinding"] : null;
                }
                catch (JsonException) { }
                if (MaintenanceRecovery.KnownDifferentEndpoints(keyEndpoint, torrent.EndpointBinding)
                    && (!QueueReceiptEndpointScope.Known(rawEndpoint) || MaintenanceRecovery.KnownDifferentEndpoints(rawEndpoint, torrent.EndpointBinding))) continue;
                return true;
            }
            if (pairedOnly ? !PairReceiptRequiresHold(db, receipt) : !Pending(receipt) && !PairReceiptRequiresHold(db, receipt)) continue;
            if (pairedOnly
                ? string.Equals(receipt.EndpointBinding, torrent.EndpointBinding, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(keyEndpoint, torrent.EndpointBinding, StringComparison.OrdinalIgnoreCase)
                : !MaintenanceRecovery.KnownDifferentEndpoints(receipt.EndpointBinding, torrent.EndpointBinding)
                    || string.Equals(keyEndpoint, torrent.EndpointBinding, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static bool ValidActiveDuplicatePair(TorrentarrDbContext db, string actionId, TorrentInfo candidate, TorrentInfo survivor)
    {
        var key = Key(candidate); var peerKey = Key(survivor);
        var a = MaintenancePersistence.ReadRaw(db, key) is { } raw ? TryParse(raw) : null;
        var b = MaintenancePersistence.ReadRaw(db, peerKey) is { } peerRaw ? TryParse(peerRaw) : null;
        return a is { PairProjectionReserved: true } && b is { PairProjectionReserved: true }
            && ValidPendingPairReceipts(key, a, peerKey, b) && a.ActionId == actionId
            && a.AddedOn == candidate.AddedOn && b.AddedOn == survivor.AddedOn
            && a.Category == candidate.Category && a.SavePath == candidate.SavePath && a.ContentPath == candidate.ContentPath
            && b.Category == survivor.Category && b.SavePath == survivor.SavePath && b.ContentPath == survivor.ContentPath;
    }

    internal static bool HasPendingDuplicatePair(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite()) return false;
        var key = Key(torrent);
        var raw = MaintenancePersistence.ReadRaw(db, key);
        return (raw != null && (TryParse(raw) is not { } receipt || PairReceiptRequiresHold(db, receipt)))
            || HasAliasedPendingStateCommand(db, torrent, key, pairedOnly: true) || SharedStorageGuard.HasActiveDuplicateProjection(db, torrent);
    }

    internal static bool ClientHasPendingDuplicatePair(TorrentarrDbContext db, string client)
    {
        if (!db.Database.IsSqlite()) return false;
        if (SharedStorageGuard.ClientHasActiveDuplicateProjection(db, client)) return true;
        var prefix = client.ToUpperInvariant() + "|";
        var related = db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE substr(Key, -14) = '|state-command' AND instr(Data, '"PairKey"') > 0
                AND (substr(Key, 1, {prefix.Length}) = {prefix}
                    OR CASE WHEN json_valid(Data) THEN substr(json_extract(Data, '$.PairKey'), 1, {prefix.Length}) END = {prefix})
            """).AsNoTracking().ToArray();
        foreach (var row in related)
        {
            try
            {
                var receipt = Parse(row.Data);
                if (PairReceiptRequiresHold(db, receipt)) return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                // A related unreadable claim cannot authorize rekeying either side.
                return true;
            }
        }
        return false;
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
        if (intent is TorrentRemovalIntent.RedundantUnprotectedDownload or TorrentRemovalIntent.OrphanedCompletedQueue) return false; // Requires dedicated proof and admission.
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
        if (command.Receipt.PairKey != null && (command.Receipt.Kind != Delete || kind != null && kind != Delete
            || rollbackMarker != null || stage is not ("rejected" or "not-dispatched" or "uncertain" or "awaiting-observation"))) return null;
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
        if (command.Receipt.PairKey != null && command.Receipt.Kind == Delete
            && stage is "rejected" or "not-dispatched")
            return FinishDuplicatePair(db, command.Key, old, command.Receipt, receipt) ? command with { Receipt = receipt } : null;
        return db.Database.ExecuteSqlInterpolated($"""
            UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={command.Key} AND Data={old}
            """) == 1 ? command with { Receipt = receipt } : null;
    }

    private static bool FinishDuplicatePair(TorrentarrDbContext db, string key, string raw, Receipt original, Receipt outcome, string? expectedPeer = null,
        SharedStorageGuard.DuplicateProjectionRetirement? retirement = null)
    {
        if (original.PairKey is not { } peerKey || original.Kind != Delete || !BoundCommandKey(key, original)) return false;
        using var transaction = db.Database.BeginTransaction();
        if (MaintenancePersistence.ReadRaw(db, peerKey) is not { } peerRaw || expectedPeer != null && peerRaw != expectedPeer) return false;
        var peer = TryParse(peerRaw);
        if (peer == null || !ValidPendingPairReceipts(key, original, peerKey, peer)) return false;
        static TorrentInfo NativeIdentity(string commandKey, Receipt receipt)
        {
            var fields = commandKey.Split('|');
            return new()
            {
                ClientInstanceId = fields[0],
                Hash = fields[1],
                EndpointBinding = receipt.EndpointBinding,
                AddedOn = receipt.AddedOn,
                Category = receipt.Category,
                SavePath = receipt.SavePath,
                ContentPath = receipt.ContentPath
            };
        }
        if (original.PairProjectionReserved == true
            ? !SharedStorageGuard.DuplicateProjectionMatchesPair(db, original.ActionId, NativeIdentity(key, original), NativeIdentity(peerKey, peer))
            : SharedStorageGuard.HasActiveProjectionReceipt(db, original.ActionId)) return false;
        var data = JsonConvert.SerializeObject(outcome);
        var released = JsonConvert.SerializeObject(peer with { Stage = outcome.Stage, RecordedAt = outcome.RecordedAt });
        if (db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={raw}") != 1
            || db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={released} WHERE Key={peerKey} AND Data={peerRaw}") != 1
            || original.PairProjectionReserved == true && !SharedStorageGuard.RetireDuplicateProjection(db, original.ActionId, outcome.Stage, retirement)) return false;
        if (original.PairProjectionReserved == true || DuplicateTorrentPayload.IsNativeRecordProof(peer.PairPayloadProof))
        {
            var fields = key.Split('|');
            // Same transaction as terminal pair CAS: a restart cannot lose the
            // positive outcome or turn an accepted request into a second deletion.
            AppendReconciliationHistory(db, original, fields[0], fields[1], outcome.Stage, "torrent-removal",
                outcome.Stage == "confirmed" ? DuplicateTorrentPayload.IsNativeRecordProof(peer.PairPayloadProof)
                        ? "Redundant torrent record removed; retained native record and expected pieces verified. All files preserved."
                        : "Duplicate torrent record removed; retained native payload verified. All files preserved."
                    : "Duplicate record removal did not occur or was definitively refused.", "{\"duplicate\":true,\"deleteFiles\":false}");
        }
        transaction.Commit();
        return true;
    }

    private static void AppendReconciliationHistory(TorrentarrDbContext db, Receipt receipt, string client, string hash, string stage,
        string type, string summary, string details)
    {
        // This runs inside the existing receipt transaction. Use a single insert
        // rather than SaveChanges, which could flush unrelated tracked entities.
        var timestamp = (long)new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter()
            .ConvertToProvider(DateTimeOffset.UtcNow)!;
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO torrentarr_worker_history (Timestamp, RunId, Instance, Loop, Type, Source, SubjectType, SubjectId,
                Summary, Outcome, Details, ClientInstance, Server, TorrentAddedOn, ClientEndpointBinding)
            VALUES ({timestamp}, {receipt.ActionId}, 'Maintenance', 'maintenance', {type}, 'host', 'torrent', {hash},
                {summary}, {stage}, {details}, {client}, '', {receipt.AddedOn}, {receipt.EndpointBinding})
            """);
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
                WHERE (Key LIKE '%|state-command' OR Key LIKE '%|native-policy-command' OR Key LIKE '%|tag-command:%')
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
        var receipt = TryParse(raw);
        if (receipt == null) return;
        // Both sides of a duplicate removal require one authoritative shared observation.
        if (receipt.PairKey != null) return;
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

    // Rotate only across endpoints with settled, unconfirmed native policy
    // requests. This recovery runs even when free-space allocation is disabled.
    internal static string? NextNativePolicyAbsenceEndpoint(TorrentarrDbContext db)
    {
        if (!db.Database.IsSqlite()) return null;
        var pending = db.MaintenanceState.FromSqlRaw("""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key LIKE '|%|native-policy-command' AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('uncertain','awaiting-observation')
            """).AsNoTracking();
        var endpoints = pending.AsEnumerable().Select(row => (Fields: row.Key.Split('|'), Receipt: TryParse(row.Data)))
            .Where(row => row.Fields is ["", { Length: > 0 }, var scope, "native-policy-command"] && scope.StartsWith("endpoint:", StringComparison.Ordinal)
                && ValidNativePolicyReceipt(row.Receipt, scope[9..]))
            .Select(row => row.Receipt!.EndpointBinding!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (endpoints.Length == 0) return null;
        const string cursor = "monitor:native-policy-absence-cursor";
        string last;
        try { last = MaintenancePersistence.Read<ScanCursor>(db, cursor).Position; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { last = ""; }
        var next = endpoints.FirstOrDefault(endpoint => StringComparer.Ordinal.Compare(endpoint, last) > 0) ?? endpoints[0];
        MaintenancePersistence.Write(db, cursor, new ScanCursor { Position = next });
        return next;
    }

    internal static void ReconcileAbsent(TorrentarrDbContext db, FreeSpaceInventory inventory, bool nativePolicyOnly = false)
    {
        if (!db.Database.IsSqlite()) return;
        var present = nativePolicyOnly ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : inventory.Torrents.Select(item => Key(item.Torrent)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var commands = db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE ({!nativePolicyOnly} AND Key LIKE '%|state-command') OR (Key LIKE '|%|native-policy-command'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('uncertain','awaiting-observation'))
            """).AsNoTracking().ToList();
        var hasNativePolicy = commands.Any(row => row.Key.EndsWith("|native-policy-command", StringComparison.Ordinal));
        var nativePresent = !hasNativePolicy ? null : inventory.Torrents.Where(item => QueueReceiptEndpointScope.Known(item.Torrent.EndpointBinding))
            .GroupBy(item => (Endpoint: item.Torrent.EndpointBinding!, Hash: item.Torrent.Hash.ToUpperInvariant()))
            .ToDictionary(group => group.Key, group => group.Min(item => item.Torrent.AddedOn));
        var endpointObservations = !hasNativePolicy ? null : inventory.ObservedClients.Where(pair => QueueReceiptEndpointScope.Known(inventory.ObservedEndpoints.GetValueOrDefault(pair.Key)))
            .GroupBy(pair => inventory.ObservedEndpoints[pair.Key]!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.MaxBy(pair => pair.Value), StringComparer.Ordinal);
        foreach (var row in commands)
        {
            if (present.Contains(row.Key)) continue;
            var separator = row.Key.IndexOf('|');
            if (separator < 0) continue;
            var clientKey = row.Key[..separator];
            var policy = separator == 0 && row.Key.EndsWith("|native-policy-command", StringComparison.Ordinal);
            if (!policy && (separator == 0 || !inventory.ObservedClients.TryGetValue(clientKey, out _))) continue;
            Receipt receipt;
            try { receipt = Parse(row.Data); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                // Unknown evidence stays held; one corrupt receipt must not
                // prevent authoritative absence reconciliation for healthy records.
                continue;
            }
            if (receipt.PairKey != null) continue;
            if (policy)
            {
                var fields = row.Key.Split('|');
                if (fields is not ["", { Length: > 0 }, var keyScope, "native-policy-command"] || !keyScope.StartsWith("endpoint:", StringComparison.Ordinal)
                    || !ValidNativePolicyReceipt(receipt, keyScope[9..])) continue;
                if (!endpointObservations!.TryGetValue(receipt.EndpointBinding!, out var observation) || !CanObserveOutcome(receipt, observation.Value)
                    || nativePresent!.TryGetValue((receipt.EndpointBinding!, fields[1].ToUpperInvariant()), out var earliest) && earliest <= receipt.AddedOn) continue;
                FinishNativePolicy(db, row.Key, row.Data, receipt, "superseded", observation.Key, fields[1]);
                continue;
            }
            var observedAt = inventory.ObservedClients[clientKey];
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

    internal static Receipt? ReadDuplicateRemoval(TorrentarrDbContext db, string key)
        => MaintenancePersistence.ReadRaw(db, key) is { } raw && TryParse(raw) is { Kind: Delete, PairKey: not null } receipt
            && BoundCommandKey(key, receipt) ? receipt : null;

    internal static (string Key, string SurvivorKey, HashSet<string> Clients)? NextDuplicatePair(TorrentarrDbContext db, long now)
    {
        if (!HasPendingDuplicatePairs(db)) return null;
        var cutoff = now - TimeSpan.FromMinutes(1).Ticks;
        var due = db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE substr(Key, -14) = '|state-command' AND instr(Data, '"PairKey"') > 0
                AND CASE WHEN json_valid(Data) THEN json_type(Data, '$.PairKey') END = 'text'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Kind') END = 'torrent-removal'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('uncertain','awaiting-observation')
                AND COALESCE(CASE WHEN json_valid(Data) THEN json_extract(Data, '$.PairLastAttemptAt') END, 0) <= {cutoff}
            ORDER BY COALESCE(CASE WHEN json_valid(Data) THEN json_extract(Data, '$.PairLastAttemptAt') END, 0),
                CASE WHEN json_valid(Data) THEN json_extract(Data, '$.RecordedAt') END, Key
            """).AsNoTracking();

        bool Valid(string key, Receipt receipt) => receipt.Kind == Delete && receipt.PairKey is { Length: > 0 } peer && peer != key
            && receipt.Stage is "uncertain" or "awaiting-observation" && receipt.AddedOn > 0 && receipt.RecordedAt > 0
            && BoundCommandKey(key, receipt) && Guid.TryParseExact(receipt.ActionId, "N", out _)
            && peer.Split('|').Length == 4 && (receipt.PairLastAttemptAt ?? 0) <= cutoff;
        Receipt? Read(string key, string data)
        {
            try { var receipt = Parse(data); return Valid(key, receipt) ? receipt : null; }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException) { return null; }
        }
        // Stream until a well-formed due claim is found. A malformed receipt is
        // preserved indefinitely, but cannot fill a fixed cap and starve other pairs.
        // FirstOrDefault closes the reader before the conditional update.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = due.AsEnumerable().Select(value => (value.Key, value.Data, Receipt: Read(value.Key, value.Data)))
                .FirstOrDefault(value => value.Receipt != null);
            if (row.Receipt == null) return null;
            string Client(string key) => key.Split('|')[0];
            var next = JsonConvert.SerializeObject(row.Receipt with { PairLastAttemptAt = now });
            if (db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={row.Key} AND Data={row.Data}") == 1)
                return (row.Key, row.Receipt.PairKey!, new(StringComparer.OrdinalIgnoreCase) { Client(row.Key), Client(row.Receipt.PairKey!) });
        }
        return null;
    }

    internal static async Task ReconcileDuplicatePairsAsync(TorrentarrDbContext db, FreeSpaceInventory inventory,
        Func<TorrentInfo, string, CancellationToken, Task<bool>> verifySurvivor,
        Func<string, Receipt, CancellationToken, Task<bool>> verifyCandidateAbsence, CancellationToken ct, string? candidateKey = null,
        Func<string, SharedStorageGuard.DuplicateProjectionRetirement?>? verifyProjection = null)
    {
        if (!HasPendingDuplicatePairs(db)) return;
        var present = inventory.Torrents.ToLookup(item => Key(item.Torrent), StringComparer.OrdinalIgnoreCase);
        var rows = candidateKey == null ? db.MaintenanceState.FromSqlRaw("""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE substr(Key, -14) = '|state-command' AND instr(Data, '"PairKey"') > 0
                AND CASE WHEN json_valid(Data) THEN json_type(Data, '$.PairKey') END = 'text'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Kind') END = 'torrent-removal'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('dispatching','uncertain','awaiting-observation')
            """).AsNoTracking().ToArray() : db.MaintenanceState.AsNoTracking().Where(row => row.Key == candidateKey).ToArray();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var receipt = TryParse(row.Data);
            if (receipt is { Kind: Delete } && ValidPairReceiptShape(receipt) && Pending(receipt) && (candidateKey == null || row.Key == candidateKey))
            {
                try { await ReconcileDuplicatePairAsync(db, inventory, present, row.Key, row.Data, receipt, verifySurvivor, verifyCandidateAbsence, ct, verifyProjection); }
                catch (Exception ex) when (ex is ConfigurationBusyException or IOException or HttpRequestException or UnauthorizedAccessException)
                {
                    // A retired or unavailable endpoint cannot settle this pair; unrelated pairs remain eligible.
                }
            }
        }
    }

    private static async Task ReconcileDuplicatePairAsync(TorrentarrDbContext db, FreeSpaceInventory inventory,
        ILookup<string, FreeSpaceTorrent> present, string key, string raw, Receipt receipt,
        Func<TorrentInfo, string, CancellationToken, Task<bool>> verifySurvivor,
        Func<string, Receipt, CancellationToken, Task<bool>> verifyCandidateAbsence, CancellationToken ct,
        Func<string, SharedStorageGuard.DuplicateProjectionRetirement?>? verifyProjection)
    {
        if (receipt.PairKey is not { } peerKey || !BoundCommandKey(key, receipt)) return;
        long Observed(string commandKey, Receipt evidence)
        {
            var separator = commandKey.IndexOf('|');
            return separator > 0 && inventory.ObservedClients.TryGetValue(commandKey[..separator], out var observed)
                && observed > evidence.RecordedAt && inventory.ObservedEndpoints.GetValueOrDefault(commandKey[..separator]) == evidence.EndpointBinding
                ? observed : 0;
        }
        var absenceObserved = Observed(key, receipt);
        // A live request can still dispatch or retry. Only a settled dispatch attempt, or
        // confirmed worker exit marking it uncertain, can admit outcome reconciliation.
        if (!CanObserveOutcome(receipt, absenceObserved)) return;
        // A missing/default/older timestamp is not authoritative evidence that
        // the prior record disappeared. Only an observed newer incarnation is.
        var hash = key.Split('|')[1];
        if (present[key].Any(item => item.Torrent.AddedOn <= receipt.AddedOn)
            || inventory.Torrents.Any(item => item.ObservationStartedAt >= absenceObserved
                && item.Torrent.EndpointBinding == receipt.EndpointBinding && item.Torrent.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)
                && item.Torrent.AddedOn <= receipt.AddedOn))
        {
            if (receipt.PairRemovalObservedAt.HasValue)
            {
                var cleared = JsonConvert.SerializeObject(receipt with { PairRemovalObservedAt = null });
                db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={cleared} WHERE Key={key} AND Data={raw}");
            }
            return;
        }
        if (MaintenancePersistence.ReadRaw(db, peerKey) is not { } peerRaw) return;
        var peer = TryParse(peerRaw);
        if (peer == null || !ValidPendingPairReceipts(key, receipt, peerKey, peer)) return;
        // Different clients are scanned sequentially. Persist the authoritative absence
        // so the survivor may be verified in a later, positively ordered observation.
        var absentAt = receipt.PairRemovalObservedAt ?? absenceObserved;
        var survivorObservation = Observed(peerKey, peer);
        var survivors = present[peerKey].Take(2).ToArray();
        if (survivorObservation >= absentAt && survivors.Length == 1)
        {
            var survivor = survivors[0].Torrent;
            if (survivor.AddedOn == peer.AddedOn && survivor.Category == peer.Category
                && survivor.SavePath == peer.SavePath && survivor.ContentPath == peer.ContentPath && StorageDownloadCompleted(survivor)
                && DuplicateTorrentPayload.IsValidProof(peer.PairPayloadProof)
                && await verifySurvivor(survivor, peer.PairPayloadProof!, ct)
                && await verifyCandidateAbsence(key, receipt, ct))
            {
                // Both raw receipts must still match after the independent native proof.
                var retirement = receipt.PairProjectionReserved == true ? verifyProjection?.Invoke(receipt.ActionId) : null;
                if (receipt.PairProjectionReserved != true || retirement != null)
                    FinishDuplicatePair(db, key, raw, receipt, receipt with { Stage = "confirmed" }, peerRaw, retirement);
                return;
            }
        }
        if (receipt.PairRemovalObservedAt == null)
        {
            var recorded = JsonConvert.SerializeObject(receipt with { PairRemovalObservedAt = absenceObserved });
            db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={recorded} WHERE Key={key} AND Data={raw}");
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

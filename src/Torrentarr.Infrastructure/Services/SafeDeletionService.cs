using System.Globalization;
using System.IO.Enumeration;
using Torrentarr.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

public sealed class SafeDeletionService : ISafeDeletionService
{
    private const string PreservedRegistrationFiles = "registration-preserved-files";
    internal const string PreservedDuplicateFiles = "duplicate-preserved-files";
    internal const string RecycleOwnershipUnavailable = "Recycle content may still be referenced by a configured torrent client or complete file-reference evidence is unavailable; files are preserved.";
    internal const InventoryRequirements FileOwnership = InventoryRequirements.Metadata | InventoryRequirements.Files
        | InventoryRequirements.LocalFiles | InventoryRequirements.GlobalOwnership;
    private readonly ITorrentClientRegistry _registry;
    private readonly ITorrentInventoryService _inventory;
    private readonly IPathMappingService _paths;
    private readonly TorrentarrConfig _config;
    private readonly ILogger<SafeDeletionService> _logger;
    private readonly IServiceScopeFactory? _scopes;
    internal Func<IEnumerable<string>, FreeSpaceService.LinuxStorageMount?>? NativeSmbMountResolver { private get; init; }
    private RecycleLedger Ledger => new(_scopes, _config, _registry);

    public SafeDeletionService(
        ITorrentClientRegistry registry,
        ITorrentInventoryService inventory,
        IPathMappingService paths,
        TorrentarrConfig config,
        ILogger<SafeDeletionService> logger, IServiceScopeFactory? scopes = null)
    {
        _registry = registry;
        _inventory = inventory;
        _paths = paths;
        _config = config;
        _logger = logger;
        _scopes = scopes;
    }

    public Task<SafeDeletionResult> RemoveTorrentAsync(string clientInstanceId, string hash, bool removeContent, CancellationToken ct = default)
        => RemoveAsync(clientInstanceId, hash, removeContent, null, ct);

    public Task<SafeDeletionResult> RemovePostImportTorrentAsync(TorrentInfo inspected, Func<CancellationToken, Task<bool>> verifyContent,
        Func<string, bool> verifySourceVersion, Func<bool> verifyAllVersions, CancellationToken ct = default)
        => RemoveScannedTorrentAsync(inspected, verifyContent, verifySourceVersion, verifyAllVersions, null, TorrentRemovalIntent.SeedingLimit, ct);

    public Task<SafeDeletionResult> RemoveRejectedContentTorrentAsync(TorrentInfo inspected, Func<CancellationToken, Task<bool>> verifyContent,
        Func<string, bool> verifySourceVersion, Func<bool> verifyAllVersions, Func<CancellationToken, Task<bool>> verifyImportInactive, CancellationToken ct = default)
        => RemoveScannedTorrentAsync(inspected, verifyContent, verifySourceVersion, verifyAllVersions, verifyImportInactive, TorrentRemovalIntent.RejectedByAllowlist, ct);

    private async Task<SafeDeletionResult> RemoveScannedTorrentAsync(TorrentInfo inspected, Func<CancellationToken, Task<bool>> verifyContent,
        Func<string, bool> verifySourceVersion, Func<bool> verifyAllVersions, Func<CancellationToken, Task<bool>>? verifyImportInactive, TorrentRemovalIntent intent, CancellationToken ct)
    {
        if (inspected.AddedOn <= 0 || string.IsNullOrWhiteSpace(inspected.ContentPath) || string.IsNullOrWhiteSpace(inspected.SavePath))
            return new(false, true, 0, "The inspected torrent has no verifiable add time or payload paths.");
        try
        {
            return await RemoveAsync(inspected.ClientInstanceId, inspected.Hash, true, null, ct, intent: intent, observedTorrent: inspected,
                trackPostImportQueue: true, verifyContentScan: verifyContent, verifyContentSource: verifySourceVersion,
                verifyAllContentVersions: verifyAllVersions, verifyMediaImportInactive: verifyImportInactive);
        }
        catch (RemovalBlockedException blocked)
        { return new(false, true, 0, blocked.Decision.Reason, Deferred: true) { RemovalDecision = blocked.Decision }; }
    }

    public Task<SafeDeletionResult> RemoveTorrentForIntentAsync(string clientInstanceId, string hash, bool removeContent,
        TorrentRemovalIntent intent, CancellationToken ct = default)
        => RemoveAsync(clientInstanceId, hash, removeContent, null, ct, intent);

    public Task<SafeDeletionResult> RemoveObservedTorrentAsync(TorrentInfo expected, TorrentRemovalIntent intent, CancellationToken ct = default)
        => RemoveAsync(expected.ClientInstanceId, expected.Hash, true, null, ct, intent, expected);

    public async Task<SafeDeletionResult> RemoveRejectedAllowlistTorrentAsync(TorrentInfo expected, Func<CancellationToken, Task<bool?>> verify,
        CancellationToken ct = default)
    {
        try
        {
            return await RemoveAsync(expected.ClientInstanceId, expected.Hash, true, null, ct,
                TorrentRemovalIntent.RejectedByAllowlist, expected, verifyAllowlist: verify);
        }
        catch (RemovalBlockedException blocked)
        {
            return new(false, true, 0, blocked.Decision.Reason, Deferred: true) { RemovalDecision = blocked.Decision };
        }
    }

    public async Task<SafeDeletionResult> RemoveConfiguredQueueRejectionAsync(TorrentInfo expected,
        Func<CancellationToken, Task<bool>> verify, CancellationToken ct = default)
    {
        if (_scopes == null) return new(false, true, 0, "A durable Arr queue removal journal is required.", Deferred: true);
        try
        {
            return await RemoveAsync(expected.ClientInstanceId, expected.Hash, true, null, ct,
                observedTorrent: expected, trackPostImportQueue: true, verifyQueueRejection: verify);
        }
        catch (RemovalBlockedException blocked)
        {
            return new(false, true, 0, blocked.Decision.Reason, Deferred: true) { RemovalDecision = blocked.Decision };
        }
    }

    public async Task<SafeDeletionResult> RemoveOrphanedCompletedTorrentAsync(TorrentInfo expected,
        Func<CancellationToken, Task<bool>> verify, CancellationToken ct = default)
    {
        if (_scopes == null || !await verify(ct)) return new(false, true, 0, "Fresh orphaned queue evidence is unavailable.", Deferred: true);
        try
        {
            return await RemoveAsync(expected.ClientInstanceId, expected.Hash, true, null, ct,
                intent: TorrentRemovalIntent.OrphanedCompletedQueue, observedTorrent: expected, verifyOrphanedQueue: verify);
        }
        catch (RemovalBlockedException blocked)
        { return new(false, true, 0, blocked.Decision.Reason, Deferred: true) { RemovalDecision = blocked.Decision }; }
        catch (MutationNotDispatchedException changed)
        { return new(false, true, 0, changed.Message, Deferred: true); }
    }

    public Task<SafeDeletionResult> RemoveSlowTorrentAsync(TorrentInfo expected, int maxEta, CancellationToken ct = default,
        bool respectAlternateSpeedLimits = false)
        => RemoveAsync(expected.ClientInstanceId, expected.Hash, true, null, ct, observedTorrent: expected,
            maxSlowEta: maxEta, respectAlternateSpeedLimits: respectAlternateSpeedLimits);

    public Task<SafeDeletionResult> RemoveUnimportedTorrentAsync(TorrentInfo expected, TorrentRemovalIntent intent, CancellationToken ct = default)
        => RemoveAsync(expected.ClientInstanceId, expected.Hash, true, null, ct, intent, expected, allowUnconfirmedImport: true);

    public Task<SafeDeletionResult> RemoveMaintenanceTorrentAsync(string clientInstanceId, string hash, bool removeContent, TorrentInventory inventory, CancellationToken ct = default,
        string? reviewedRecoveryEscalation = null)
        => RemoveAsync(clientInstanceId, hash, removeContent, inventory, ct, reviewedRecoveryEscalation: reviewedRecoveryEscalation);

    public Task<SafeDeletionResult> RemoveUnregisteredTorrentAsync(string clientInstanceId, string hash, TorrentInventory inventory,
        string trackerKey, CancellationToken ct = default)
        => RemoveAsync(clientInstanceId, hash, false, inventory, ct, registrationTrackerKey: trackerKey);

    internal static async Task<bool> DuplicateImportStatusAllowsRemovalAsync(TorrentarrDbContext db, TorrentarrConfig config,
        TorrentInfo torrent, CancellationToken ct)
    {
        var route = TorrentLibraryIdentity.ResolveProcessingScope(config, torrent);
        if (!config.ArrInstances.TryGetValue(route.Arr, out var arr) || !arr.Torrent.RequireImportConfirmationBeforeRemoval) return true;
        // Import state is binary and scoped to the current native incarnation.
        // A missing/unimported row cannot authorize removing a managed record.
        return await TorrentLibraryIdentity.BoundRows(db, torrent, config).AsNoTracking()
            .AnyAsync(row => row.Imported && row.AutoDeletePendingAddedOn == null, ct);
    }

    public async Task<SafeDeletionResult> RemoveDuplicateTorrentAsync(TorrentInventoryItem candidate, TorrentInventoryItem survivor,
        TorrentInventory inventory, CancellationToken ct = default)
    {
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        const MaintenanceOperation operation = MaintenanceOperation.DuplicateTorrentCleanup;
        SafeDeletionResult Hold(string reason, RemovalDecision? decision = null)
            => new(false, true, 0, reason, Deferred: true) { RemovalDecision = decision };
        var left = candidate.Torrent;
        var right = survivor.Torrent;
        bool InScope(TorrentInfo torrent, bool removing)
        {
            if (_config.GetTorrentClient(torrent.ClientInstanceId) is not { Disabled: false } settings
                || removing && !MaintenanceRequirements.Enabled(operation, settings.Maintenance)) return false;
            var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - torrent.AddedOn;
            return torrent.AddedOn > 0 && age >= Math.Max(_config.Settings.IgnoreTorrentsYoungerThan, settings.Maintenance.MinimumTorrentAgeMinutes * 60L)
                && MaintenanceCoordinator.IsCategoryAndTagInScope(torrent, settings, _config, operation)
                && MaintenanceCoordinator.IsOperationScope(torrent, settings.Maintenance, operation);
        }
        if (_scopes == null || !inventory.IsComplete || !DuplicateTorrentPolicy.IsRemovalCandidate(candidate)
            || !DuplicateTorrentPolicy.IsSurvivorCandidate(survivor) || !InScope(left, true) || !InScope(right, false)
            || _registry.GetClient(left.ClientInstanceId) is not { } leftClient || _registry.GetClient(right.ClientInstanceId) is not { } rightClient)
            return Hold("The current duplicate pair, native references or maintenance scope cannot be verified.");
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var seeding = scope.ServiceProvider.GetRequiredService<ISeedingService>();
        var filters = scope.ServiceProvider.GetService<SharedFileFilterService>();
        var intent = RetirementGuard.Intent(_config, left);
        async Task<bool> ImportClearAsync(TorrentInfo current) =>
            await DuplicateImportStatusAllowsRemovalAsync(db, _config, current, ct)
            && await ArrImportService.FreshImportClearanceAsync(_config, _registry, leftClient, current, ct)
            && await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(db, leftClient, _config, current, ct, filters,
                registry: _registry, requireFreshImportClearance: true, allowNativeHistoryOnly: true);
        async Task<(TorrentInventoryItem Left, TorrentInventoryItem Right)?> FreshTrackerScopeAsync()
        {
            var a = await SeedingService.ReadMutationTargetAsync(_config, _registry, leftClient, left, ct);
            var b = await SeedingService.ReadMutationTargetAsync(_config, _registry, rightClient, right, ct);
            if (a == null || b == null || !InScope(a, true) || !InScope(b, false)) return null;
            var aTrackers = await TrackerObservation.ReadAsync(leftClient, a, ct, readPrivacy: true);
            var bTrackers = await TrackerObservation.ReadAsync(rightClient, b, ct, readPrivacy: true);
            var freshA = await SeedingService.ReadMutationTargetAsync(_config, _registry, leftClient, a, ct, exactRemovalCandidate: true);
            var freshB = await SeedingService.ReadMutationTargetAsync(_config, _registry, rightClient, b, ct, exactRemovalCandidate: true);
            bool Compatible(TorrentInfo prior, TorrentInfo? fresh) => fresh != null && fresh.Tracker == prior.Tracker
                && fresh.AutoManaged == prior.AutoManaged && fresh.Tags == prior.Tags && fresh.SuperSeeding == prior.SuperSeeding
                && fresh.CompletionOn == prior.CompletionOn && (!fresh.IsPrivate.HasValue || fresh.IsPrivate == prior.IsPrivate)
                && (!prior.HasObservedSuperSeeding || fresh.HasObservedSuperSeeding);
            if (!Compatible(a, freshA) || !Compatible(b, freshB)) return null;
            freshA!.IsPrivate ??= a.IsPrivate; freshB!.IsPrivate ??= b.IsPrivate;
            if (freshA.SeedingTime < 0) freshA.SeedingTime = a.SeedingTime;
            if (freshB.SeedingTime < 0) freshB.SeedingTime = b.SeedingTime;
            return (new() { Torrent = freshA, Client = candidate.Client, Trackers = aTrackers, TrackersComplete = true },
                new() { Torrent = freshB, Client = survivor.Client, Trackers = bTrackers, TrackersComplete = true });
        }
        var initial = await ProtectionDecisionAsync(left.ClientInstanceId, left.Hash, ct, left, intent: intent);
        if (!initial.Allowed || initial.RegistrationLossRetirement)
            return Hold("The candidate's independent removal protection has not cleared.", initial);
        if (!await ImportClearAsync(left)) return Hold("Fresh Arr import and queue evidence does not authorize duplicate record removal.");
        var proof = await DuplicateTorrentPayload.VerifyPairAsync(_config, _registry, candidate, survivor, ct);
        if (proof == null) return Hold("The exact native duplicate payload could not be verified.");
        var trackerScope = await FreshTrackerScopeAsync();
        if (trackerScope == null) return Hold("Current tracker membership is unavailable.");
        var merge = DuplicateTorrentPolicy.PublicTrackerMerge(_config, trackerScope.Value.Left, trackerScope.Value.Right);
        if (merge == null) return Hold("The same-hash announce membership cannot be retained under the configured public tracker policy.");
        if (merge.Count > 0)
        {
            // Complete and observe this separately authorized policy operation
            // before reserving either record for removal. Never replay an unknown add.
            if (seeding is not SeedingService concrete
                || !await concrete.MergeApprovedDuplicateTrackersAsync(rightClient, trackerScope.Value.Right.Torrent, merge, ct))
                return Hold("Configured public tracker membership has not yet been confirmed.");
            trackerScope = await FreshTrackerScopeAsync();
            if (trackerScope == null || DuplicateTorrentPolicy.PublicTrackerMerge(_config, trackerScope.Value.Left, trackerScope.Value.Right) is not { Count: 0 })
                return Hold("Wait for the retained torrent's exact tracker membership to be observed.");
        }
        if (!await DuplicateTorrentPolicy.NativeRetentionKnownAsync(rightClient, trackerScope.Value.Right.Torrent, ct))
            return Hold("The retained torrent's native removal limits cannot be verified safe.");
        var projection = await SharedStorageGuard.PrepareDuplicateProjectionAsync(db, _config, _registry, candidate, survivor, ct);
        if (projection == null) return Hold("Independent current shared-storage reservations could not be verified.");
        var command = TorrentStateCommands.TryDispatchDuplicatePair(db, left, right, proof.SurvivorDigest, _config, projection);
        if (command == null) return Hold("A conflicting or unconfirmed native action requires reconciliation.");
        var stage = "not-dispatched";
        try
        {
            // The one byte comparison above is valid only while both exact native
            // selections and local versions remain unchanged. Never re-read the
            // entire payload merely because the paired reservation was committed.
            if (!DuplicateTorrentPayload.IsCurrent(proof.Candidate) || !DuplicateTorrentPayload.IsCurrent(proof.Survivor))
                return Hold("The duplicate payload changed during paired admission.");
            var final = await ProtectionDecisionAsync(left.ClientInstanceId, left.Hash, ct, left, intent: intent);
            if (!final.Allowed || final.RegistrationLossRetirement || MaintenanceRecovery.BlocksAutomaticRemoval(db, left,
                    _config.GetTorrentClient(left.ClientInstanceId)!.Maintenance.ErrorRecovery)
                || !await ImportClearAsync(left)) return Hold("Fresh removal protection or import evidence changed during admission.", final);
            var latest = await FreshTrackerScopeAsync();
            if (latest == null || DuplicateTorrentPolicy.PublicTrackerMerge(_config, latest.Value.Left, latest.Value.Right) is not { Count: 0 }
                || !seeding.HnrAllowsDelete(latest.Value.Left.Torrent, latest.Value.Left.Trackers)
                || !SeedingService.HasVerifiedNoPeerTransfers(latest.Value.Left.Torrent)
                || !await DuplicateTorrentPolicy.NativeRetentionKnownAsync(rightClient, latest.Value.Right.Torrent, ct))
                return Hold("Fresh tracker protection, transfer activity or survivor retention could not be verified.");
            if (!await DuplicateTorrentPayload.NativeSnapshotStillMatchesAsync(_config, _registry, leftClient, candidate, ct)
                || !await DuplicateTorrentPayload.NativeSnapshotStillMatchesAsync(_config, _registry, rightClient, survivor, ct))
                return Hold("The original native file selection or complete torrent state changed before dispatch.");
            static bool SameAnnounces(IReadOnlyList<TorrentTracker> a, IReadOnlyList<TorrentTracker> b)
                => a.Where(t => t.Tier >= 0).Select(t => (t.Url, t.Tier)).ToHashSet()
                    .SetEquals(b.Where(t => t.Tier >= 0).Select(t => (t.Url, t.Tier)));
            var survivorAnnounces = await TrackerObservation.ReadAsync(rightClient, latest.Value.Right.Torrent, ct, readPrivacy: true);
            if (!SameAnnounces(latest.Value.Right.Trackers, survivorAnnounces))
                return Hold("The retained torrent's announce membership changed during final verification.");
            var beforeLimits = await SeedingService.ReadMutationTargetAsync(_config, _registry, rightClient, right, ct);
            if (beforeLimits == null || !await DuplicateTorrentPolicy.NativeRetentionKnownAsync(rightClient, beforeLimits, ct))
                return Hold("The retained torrent's current effective native removal policy is unverified.");
            var finalSurvivor = await SeedingService.ReadMutationTargetAsync(_config, _registry, rightClient, beforeLimits, ct, exactRemovalCandidate: true);
            if (finalSurvivor == null || !TorrentProcessor.SameNativeLimits(beforeLimits, finalSurvivor))
                return Hold("The retained torrent changed while verifying inherited native removal policy.");
            var finalCandidate = await SeedingService.ReadHnrAuthorizedTargetAsync(_config, _registry, leftClient, latest.Value.Left.Torrent,
                async (current, token) =>
                {
                    var announces = await TrackerObservation.ReadAsync(leftClient, current, token, readPrivacy: true);
                    return SameAnnounces(latest.Value.Left.Trackers, announces) && seeding.HnrAllowsDelete(current, announces)
                        && SeedingService.HasVerifiedNoPeerTransfers(current);
                }, ct);
            if (finalCandidate == null || finalSurvivor == null
                || !SeedingService.HasVerifiedNoPeerTransfers(finalCandidate)
                || !SeedingService.SameRemovalCandidate(latest.Value.Right.Torrent, finalSurvivor)
                || finalSurvivor.Tracker != latest.Value.Right.Torrent.Tracker || finalSurvivor.AutoManaged != latest.Value.Right.Torrent.AutoManaged
                || finalSurvivor.Tags != latest.Value.Right.Torrent.Tags || finalSurvivor.IsPrivate.HasValue && finalSurvivor.IsPrivate != latest.Value.Right.Torrent.IsPrivate
                || finalSurvivor.CompletionOn != right.CompletionOn || finalSurvivor.ObservedTotalSize != right.ObservedTotalSize
                || finalSurvivor.ReportedHasMetadata == false
                || !TorrentProcessor.SameNativeLimits(latest.Value.Right.Torrent, finalSurvivor) || !InScope(finalCandidate, true) || !InScope(finalSurvivor, false)
                || !DuplicateTorrentPayload.IsCurrent(proof.Candidate) || !DuplicateTorrentPayload.IsCurrent(proof.Survivor)
                || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                || !SharedStorageGuard.DuplicateProjectionStillReserved(db, command.Value.Removal.Receipt.ActionId, projection)
                || TorrentStateCommands.PendingCommand(db, left) != command.Value.Removal.Receipt
                || TorrentStateCommands.PendingCommand(db, right) != command.Value.Survivor.Receipt)
                return Hold("The exact duplicate pair or its protection changed before dispatch.");
            ct.ThrowIfCancellationRequested();
            using var historyScope = WorkerHistory.BeginHostRemoval(_scopes, _logger, maintenance: true);
            using var history = WorkerHistory.ForRemoval(finalCandidate, intent, final);
            using var observation = FailureObservation.Begin();
            stage = "uncertain";
            var accepted = await leftClient.DeleteTorrentsAsync([left.Hash], deleteFiles: false, ct);
            if (!accepted)
            {
                if (observation.Failure is { } failure && TorrentStateCommands.IsDefinitiveRejection(failure)) stage = "rejected";
                return Hold("Native record removal was not confirmed; the pair remains protected until observed.");
            }
            stage = "awaiting-observation";
            return new(false, true, 0, "Record-only removal accepted; independent survivor and absence verification is pending.", Deferred: true);
        }
        catch (MutationNotDispatchedException)
        {
            stage = "not-dispatched";
            return Hold("Duplicate record removal was not dispatched because its current configuration changed.");
        }
        finally
        {
            // Known unsent/refused actions release both records and the storage reservation.
            // Accepted/uncertain actions retain them until the ordered native proof settles.
            TorrentStateCommands.RecordOutcome(db, command.Value.Removal, stage);
        }
    }

    private async Task<List<TorrentInfo>> ReadObservedInventoryAsync(string instanceId, ITorrentClient client, CancellationToken ct)
    {
        using var scope = _scopes?.CreateScope();
        var db = scope?.ServiceProvider.GetService<TorrentarrDbContext>();
        return db == null
            ? await client.GetTorrentsAsync(cancellationToken: ct)
            : await AutomationInventoryObservation.ReadAsync(db, _config, instanceId, client, null, TimeProvider.System, ct, _logger,
                scope!.ServiceProvider.GetService<IOperationalIssueReporter>(), authoritative: false);
    }

    private async Task<SafeDeletionResult> RemoveAsync(string clientInstanceId, string hash, bool removeContent,
        TorrentInventory? validatedInventory, CancellationToken ct, TorrentRemovalIntent intent = TorrentRemovalIntent.SeedingLimit,
        TorrentInfo? observedTorrent = null, string? registrationTrackerKey = null, bool allowUnconfirmedImport = false,
        bool trackPostImportQueue = false, int? maxSlowEta = null, bool respectAlternateSpeedLimits = false,
        Func<CancellationToken, Task<bool?>>? verifyAllowlist = null, Func<CancellationToken, Task<bool>>? verifyQueueRejection = null,
        string? reviewedRecoveryEscalation = null, Func<CancellationToken, Task<bool>>? verifyContentScan = null,
        Func<string, bool>? verifyContentSource = null, Func<bool>? verifyAllContentVersions = null,
        Func<CancellationToken, Task<bool>>? verifyMediaImportInactive = null, Func<CancellationToken, Task<bool>>? verifyOrphanedQueue = null)
    {
        if (intent == TorrentRemovalIntent.OrphanedCompletedQueue && (verifyOrphanedQueue == null || observedTorrent == null))
            return new(false, true, 0, "Orphan retirement requires fresh exact Arr and native evidence.", Deferred: true);
        if (intent == TorrentRemovalIntent.RedundantUnprotectedDownload)
            return new(false, true, 0, "Redundant download removal requires exact paired native evidence.", Deferred: true);
        var mediaRejection = verifyContentScan != null && verifyMediaImportInactive != null && intent == TorrentRemovalIntent.RejectedByAllowlist;
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        var client = _registry.GetClient(clientInstanceId);
        var cfg = _config.GetTorrentClient(clientInstanceId);
        if (client == null || cfg == null)
            return new(false, true, 0, "Torrent client is disconnected or unconfigured.");

        var registrationCleanup = intent == TorrentRemovalIntent.UnregisteredDownload;
        if (registrationCleanup && (observedTorrent == null || observedTorrent.ObservedAtUnixSeconds <= 0))
            return new(false, true, 0, "Registration-loss cleanup requires a fresh download observation.", Deferred: true);

        var expected = observedTorrent ?? (validatedInventory != null
            ? validatedInventory.Torrents.FirstOrDefault(t =>
                t.Torrent.ClientInstanceId.Equals(clientInstanceId, StringComparison.OrdinalIgnoreCase)
                && t.Torrent.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))?.Torrent
            : (await ReadObservedInventoryAsync(clientInstanceId, client, ct))
                .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)));
        if (expected == null) return new(false, true, 0, "Torrent no longer exists in the client.");
        expected.ClientInstanceId = clientInstanceId;
        var metadataRecordOnly = intent == TorrentRemovalIntent.StalledDownload && SeedingService.IsMetadataWithoutPayload(expected);
        bool SameInspectedPayload(TorrentInfo? current) =>
            current != null && expected.AddedOn > 0 && current.AddedOn == expected.AddedOn
            && current.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)
            && current.EndpointBinding == expected.EndpointBinding
            && (current.EndpointBinding == null || current.HasObservedCategory && (!client.Capabilities.Tags || current.HasObservedTags))
            && current.Category == expected.Category && current.SavePath == expected.SavePath
            && current.ContentPath == expected.ContentPath && current.ReportedDownloadPath == expected.ReportedDownloadPath
            && current.HasVerifiedNoContentPath == expected.HasVerifiedNoContentPath
            && !current.IsAutomationExcluded();

        bool CurrentClient() => _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
            && ReferenceEquals(client, _registry.GetClient(clientInstanceId));

        async Task<TorrentInfo?> ReadInspectedPayloadAsync(CancellationToken token, bool requireCurrentConfiguration = true)
        {
            if (requireCurrentConfiguration)
            {
                var currentTarget = await SeedingService.ReadMutationTargetAsync(_config, _registry, client, expected, token);
                return SameInspectedPayload(currentTarget) ? currentTarget : null;
            }
            bool CanInspect() => ReferenceEquals(client, _registry.GetClient(clientInstanceId));
            if (!CanInspect()) return null;
            var current = await client.GetTorrentAsync(hash, token);
            return CanInspect() && SameInspectedPayload(current) ? current : null;
        }

        async Task<bool> InspectedPayloadStillPresentAsync(CancellationToken token) =>
            !(trackPostImportQueue || allowUnconfirmedImport) || await ReadInspectedPayloadAsync(token) != null;

        static bool Stopped(TorrentInfo torrent) => torrent.IsStopped || torrent.State.Contains("paused", StringComparison.OrdinalIgnoreCase);

        long lastActiveSlowEta = 0;
        bool SlowEtaExceeds(long eta, int? currentMaxEta) => maxSlowEta is > 0 && currentMaxEta is > 0
            && eta > Math.Max(maxSlowEta.Value, currentMaxEta.Value);

        async Task<bool> SlowTriggerStillPresentAsync()
        {
            if (maxSlowEta == null) return true;
            var current = (await ReadObservedInventoryAsync(clientInstanceId, client, ct))
                .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
            if (!SameInspectedPayload(current) || !SeedingService.SameRemovalCandidate(expected, current!) || !CurrentClient()) return false;
            current!.ClientInstanceId = clientInstanceId;
            var arr = _config.ArrInstances.Values.FirstOrDefault(a => CategoryRoutingHelper.MatchesArrProcessingRoute(_config, a, current));
            if (arr is not { Managed: true, SearchOnly: false, Torrent.DoNotRemoveSlow: false }) return false;
            using var scope = _scopes?.CreateScope();
            var seeding = scope?.ServiceProvider.GetService<ISeedingService>();
            if (seeding == null) return false;
            TrackerConfig? tracker;
            try { tracker = await seeding.GetTrackerConfigAsync(current, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new RemovalBlockedException(new RemovalDecision([new("removal.inspection-failed", DiagnosticText.Error(ex),
                    "Restore tracker policy inspection before retrying slow-download cleanup.")])
                { InspectionError = ex });
            }
            var effectiveMaxEta = SeedingLimitMerge.MergeMaxEta(arr.Torrent.MaximumETA, tracker?.MaxETA);
            if (!SlowEtaExceeds(current.Eta, effectiveMaxEta) || !CurrentClient() || respectAlternateSpeedLimits
                && !await TorrentProcessor.AllowsSlowCleanupAsync(client, expected, _logger, ct)) return false;
            lastActiveSlowEta = current.Eta;
            return true;
        }

        const string payloadChanged = "The inspected torrent changed before deletion.";
        const string slowTriggerChanged = "Fresh torrent evidence no longer confirms slow-download removal.";
        var stalledRemoval = intent is TorrentRemovalIntent.StalledDownload or TorrentRemovalIntent.UnregisteredDownload;
        async Task RecordQueueDeletionAsync(bool rejected, CancellationToken token)
        {
            if (_scopes == null || !removeContent || (!stalledRemoval && !trackPostImportQueue)) return;
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            var updated = await ArrImportService.RecordStalledDeletionAsync(db, expected, cfg, stalledRemoval, rejected, token,
                unregisteredDownload: intent == TorrentRemovalIntent.UnregisteredDownload, configuredQueueRejection: verifyQueueRejection != null);
            if (!rejected && verifyQueueRejection != null && updated == 0)
                throw new MutationNotDispatchedException("The prepared Arr queue removal journal changed.");
        }

        async Task RequireContentScanAsync()
        {
            if (verifyContentScan != null && !await verifyContentScan(ct))
                throw new RemovalBlockedException(new RemovalDecision([new("media.inspection-changed",
                    "Current native content no longer verifies the completed invalid-media scan.", "Wait for a new content scan.")]));
        }

        async Task RequireFinalRejectionAsync()
        {
            if (verifyOrphanedQueue != null)
            {
                if (await verifyOrphanedQueue(ct) && SameInspectedPayload(await client.GetTorrentAsync(hash, ct))) return;
                throw new MutationNotDispatchedException("The orphaned Arr queue evidence changed before removal.");
            }
            if (verifyQueueRejection != null)
            {
                if (await verifyQueueRejection(ct) && SameInspectedPayload(await client.GetTorrentAsync(hash, ct))) return;
                throw new MutationNotDispatchedException("Current Arr queue no longer verifies the configured rejection.");
            }
            if (verifyAllowlist == null) return;
            bool? verified = null;
            try
            {
                verified = await verifyAllowlist(ct);
                if (verified == true)
                {
                    verified = null;
                    var current = (await ReadObservedInventoryAsync(clientInstanceId, client, ct))
                        .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
                    if (SameInspectedPayload(current) && SeedingService.SameRemovalCandidate(expected, current!)) return;
                    verified = false;
                }
            }
            catch (FileFilterMatcher.PatternException ex)
            {
                throw new RemovalBlockedException(new RemovalDecision([new("allowlist.pattern-unavailable", ex.Message,
                    "Correct the indicated file filter and wait for a fresh evaluation.")]));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("Final allowlist inspection was unavailable: {ErrorType}.", ex.GetType().Name);
            }
            throw new RemovalBlockedException(new RemovalDecision([new(verified.HasValue ? "allowlist.evidence-changed" : "allowlist.evidence-unavailable",
                verified.HasValue ? "Fresh file evidence no longer verifies that all media files are excluded."
                    : "Fresh file or filter evidence is unavailable.",
                "Wait for a complete file list and a fresh filter evaluation.")]));
        }

        var removalOutcome = "not-dispatched";
        var rejectionPayloadStaged = false;
        Func<Task>? verifyStagedOwnership = null;
        var needsRegistrationReferenceProof = false;
        TorrentarrDbContext? commandDb = null;
        bool RegistrationReceiptStillValid(TorrentarrDbContext? db, TorrentInfo current)
        {
            if (db == null || registrationTrackerKey == null || !CurrentClient()
                || !MaintenanceRequirements.Enabled(MaintenanceOperation.UnregisteredCleanup, cfg.Maintenance)) return false;
            return MaintenanceRecovery.ReadRegistration(db, current) is { } state && state.TrackerKey == registrationTrackerKey
                && MaintenanceRecovery.RegistrationConfirmed(state, cfg.Maintenance.ErrorRecovery, DateTimeOffset.UtcNow);
        }
        bool RecoveryEscalationStillValid(TorrentInfo current, string? stateBeforeOwnedPause = null)
        {
            if (reviewedRecoveryEscalation == null || commandDb == null || !removeContent || validatedInventory == null
                || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                || !ReferenceEquals(client, _registry.GetClient(clientInstanceId))
                || !MaintenanceRequirements.Enabled(MaintenanceOperation.ErrorRecovery, cfg.Maintenance)
                || !MaintenanceCoordinator.IsCategoryAndTagInScope(current, cfg, _config, MaintenanceOperation.ErrorRecovery)
                || !MaintenanceCoordinator.IsOperationScope(current, cfg.Maintenance, MaintenanceOperation.ErrorRecovery)
                || !cfg.Maintenance.ErrorRecovery.States.Contains(stateBeforeOwnedPause ?? current.State, StringComparer.OrdinalIgnoreCase)
                || stateBeforeOwnedPause != null && !current.IsStopped && !current.State.Contains("paused", StringComparison.OrdinalIgnoreCase)) return false;
            current.ClientInstanceId = clientInstanceId;
            return MaintenanceRecovery.EscalationReceipt(MaintenanceRecovery.Read(commandDb, current, "ErrorRecovery"),
                current, cfg.Maintenance.ErrorRecovery, DateTimeOffset.UtcNow) == reviewedRecoveryEscalation;
        }
        async Task<bool> RecoveryTrackersStillFailedAsync(TorrentInfo current, CancellationToken token)
        {
            try { return !MaintenanceRecovery.HealthyTracker(await TrackerObservation.ReadAsync(client, current, token)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("Recovery tracker verification failed: {ErrorType}.", ex.GetType().Name);
                return false;
            }
        }
        var requireFreshImportClearance = !allowUnconfirmedImport && verifyQueueRejection == null
            && intent is TorrentRemovalIntent.SeedingLimit or TorrentRemovalIntent.OrdinaryRetirement;
        async Task<bool> CurrentImportClearanceAsync(TorrentInfo torrent) => verifyOrphanedQueue != null
            ? await verifyOrphanedQueue(ct)
            : !requireFreshImportClearance || await ArrImportService.FreshImportClearanceAsync(_config, _registry, client, torrent, ct);
        async Task<(bool Removed, bool ContentPreserved)> SendQueueTrackedDeletionAsync(bool deleteFiles, string? stateBeforeOwnedPause = null)
        {
            bool removed;
            SharedStorageGuard.ProjectionTicket? storageRemoval = null;
            var storageOutcome = "not-dispatched";
            var generation = commandDb == null ? null : SharedStorageGuard.StorageGeneration(commandDb);
            try
            {
                await RequireFinalRejectionAsync();
                if (!await CurrentImportClearanceAsync(expected))
                    throw new RemovalBlockedException(new RemovalDecision([new("import.current",
                        "Fresh Arr evidence no longer confirms that import is complete.",
                        "Wait for a complete queue and import-command inspection.")]));
                if (verifyQueueRejection != null && !rejectionPayloadStaged && !await ImportPayloadStillMatchesAsync(expected))
                    throw new MutationNotDispatchedException("The reconciled rejection payload changed before removal.");
                TorrentInfo? authorized = null;
                var final = await ProtectionDecisionAsync(clientInstanceId, hash, ct, expected, stateBeforeOwnedPause,
                    intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection,
                    captureAuthorizedTarget: target => authorized = target);
                if (!final.Allowed) throw new RemovalBlockedException(final);
                if (authorized == null) throw new MutationNotDispatchedException("Final torrent authorization supplied no target.");
                if (deleteFiles && final.RegistrationLossRetirement && !needsRegistrationReferenceProof && !allowUnconfirmedImport)
                    throw new RemovalBlockedException(new RemovalDecision([new("registration.references-recheck",
                        "Fresh registration loss requires a new mapped file-reference inspection.", "Wait for a new removal evaluation.")]));
                IReadOnlyList<string>? localPayloadPaths = null;
                TorrentInventoryItem? nativeAliasTarget = null;
                MappedPayloadReferences.ReservationScope? nativeSmbScope = null;
                NativeReferenceProof? nativeSmbReferences = null;
                if (deleteFiles)
                {
                    string? proofFailure = null;
                    var independent = await CanDeleteNativeContentAsync(expected, needsRegistrationReferenceProof || allowUnconfirmedImport, ct,
                        paths => localPayloadPaths = paths, target => nativeAliasTarget = target, reason => proofFailure = reason,
                        scope => nativeSmbScope = scope, references => nativeSmbReferences = references);
                    if (!independent.HasValue)
                        throw new RemovalBlockedException(new RemovalDecision([new("file.references-unverified",
                            "Native content deletion requires verified independent file references. " + (proofFailure ?? "The current proof is unavailable."),
                            "Retry automatically after a reachable, current file-reference inspection; check path mappings if evidence remains unavailable.")]));
                    // A positively identified shared reference keeps its payload, just as in recycling.
                    deleteFiles = independent.Value;
                }
                if (registrationTrackerKey != null)
                {
                    var trackers = await TrackerObservation.ReadAsync(client, authorized, ct);
                    if (!MaintenanceRecovery.RegistrationStillRejected(trackers, cfg.Maintenance.Unregistered, registrationTrackerKey)
                        || !RegistrationReceiptStillValid(commandDb, authorized))
                        throw new RemovalBlockedException(new RemovalDecision([new("registration.trigger-cleared",
                            "Tracker rejection or its sustained observation history changed before removal.", "Wait for a new tracker evaluation.")]));
                }
                if (maxSlowEta.HasValue && respectAlternateSpeedLimits
                    && !await TorrentProcessor.AllowsSlowCleanupAsync(client, expected, _logger, ct))
                    throw new RemovalBlockedException(new RemovalDecision([new("slow.trigger-cleared",
                        "Alternate speed limits changed before removal.", "Wait for a new slow-download evaluation.")]));
                if (reviewedRecoveryEscalation != null && !await RecoveryTrackersStillFailedAsync(authorized, ct))
                    throw new RemovalBlockedException(new RemovalDecision([new("torrent.recovery",
                        "The reviewed recovery tracker failure is no longer verified.", "Wait for a new recovery evaluation.")]));
                if (verifyStagedOwnership != null)
                {
                    try { await verifyStagedOwnership(); }
                    catch (ReviewedRecycleChangedException ex) { throw new MutationNotDispatchedException(ex.Message); }
                }
                if (!rejectionPayloadStaged && requireFreshImportClearance
                    && !await ImportPayloadStillMatchesAsync(authorized,
                        allowNativeHistoryOnly: !deleteFiles || cfg.Maintenance.PathMappings.Count == 0))
                    throw new RemovalBlockedException(new RemovalDecision([new("import.payload-changed",
                        "Fresh import selection or physical proof no longer authorizes removal.",
                        "Wait for import reconciliation and verify the current source mapping.")]));
                if (deleteFiles && nativeAliasTarget != null && !await VerifyNativeAliasesAsync(client, nativeAliasTarget, ct))
                    throw new RemovalBlockedException(new RemovalDecision([new("file.native-layout-changed",
                        "Native file layout changed before removal.", "Wait for a fresh file-reference inspection.")]));
                if (maxSlowEta.HasValue)
                {
                    // Ownership/alternate-speed reads occurred after authorization; use one fresh tracker policy and HnR proof at the dispatch boundary.
                    TorrentInfo? latest = null;
                    final = await ProtectionDecisionAsync(clientInstanceId, hash, ct, expected, stateBeforeOwnedPause,
                        intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection,
                        captureAuthorizedTarget: target => latest = target);
                    if (!final.Allowed) throw new RemovalBlockedException(final);
                    authorized = latest ?? throw new MutationNotDispatchedException("Final slow-download authorization supplied no target.");
                }
                var current = await SeedingService.ReadRemovalTargetAsync(_config, _registry, client, authorized, intent,
                    final.RegistrationLossRetirement, ct);
                if (current == null && metadataRecordOnly)
                    throw new RemovalBlockedException(new RemovalDecision([new("file.metadata-unverified",
                        "Fresh metadata-only identity and a successful empty file inventory are required.",
                        "Wait for a fresh metadata and file inspection.")]));
                if (current == null || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                    || !ReferenceEquals(client, _registry.GetClient(clientInstanceId))
                    || registrationTrackerKey != null && (!SeedingService.HasVerifiedNoPeerTransfers(current)
                        || current.ObservedUploaded != authorized.ObservedUploaded)
                    || maxSlowEta.HasValue && !SlowEtaExceeds(stateBeforeOwnedPause == null ? current.Eta : lastActiveSlowEta, final.SlowDownloadMaxEta))
                    throw new RemovalBlockedException(new RemovalDecision([new("torrent.changed",
                        "Torrent identity or protection evidence changed before removal.", "Wait for a new removal evaluation.")]));
                // Local aliases can change during the final remote protection/identity observations.
                // Recheck the same proven native paths before choosing a content-deletion request.
                if (deleteFiles && nativeAliasTarget != null && !NativeAliasesStillUnambiguous(nativeAliasTarget, IsLocalTorrentEndpoint(cfg.Host)))
                    throw new RemovalBlockedException(new RemovalDecision([new("file.native-layout-changed",
                        "The native file aliases changed before removal.", "Wait for a fresh file-reference inspection.")]));
                if (deleteFiles && localPayloadPaths != null)
                {
                    if (nativeSmbScope is { } mappedScope && !mappedScope.IsCurrent())
                        throw new MutationNotDispatchedException("The verified SMB storage scope changed before native deletion.");
                    var storage = CanMutatePayload(localPayloadPaths, ct, allowMissing: true, allowSmb: nativeSmbScope != null);
                    if (!storage.HasValue)
                        throw new RemovalBlockedException(new RemovalDecision([new("file.storage-unknown",
                            "Native payload independence from automation storage could not be verified.",
                            "Verify local path mappings and application storage before retrying.")]));
                    deleteFiles = storage.Value;
                }
                // Receipt/protection state must still apply after Arr, ownership and client reads.
                if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                    || !ReferenceEquals(client, _registry.GetClient(clientInstanceId)))
                    throw new MutationNotDispatchedException("Client or configuration changed before native removal.");
                if (reviewedRecoveryEscalation != null && !RecoveryEscalationStillValid(current, stateBeforeOwnedPause)
                    || commandDb != null && (FreeSpacePauseGuard.IsOwnedOrMarked(commandDb, current)
                        || reviewedRecoveryEscalation == null && MaintenanceRecovery.BlocksAutomaticRemoval(commandDb, current, cfg.Maintenance.ErrorRecovery)))
                    throw new RemovalBlockedException(new RemovalDecision([new("torrent.recovery",
                        "Storage pause or recovery evidence changed before removal.", "Wait for recovery to complete.")]));
                if (registrationTrackerKey != null && !RegistrationReceiptStillValid(commandDb, current))
                    throw new RemovalBlockedException(new RemovalDecision([new("registration.trigger-cleared",
                        "Sustained registration evidence changed before removal.", "Wait for a new tracker evaluation.")]));
                if (deleteFiles && commandDb?.Database.IsSqlite() == true)
                {
                    if (nativeAliasTarget == null) throw new MutationNotDispatchedException("Native file-reference evidence is unavailable.");
                    var ticket = new SharedStorageGuard.ProjectionTicket(Guid.NewGuid().ToString("N"), "removal");
                    var reservation = await SharedStorageGuard.ReserveNativeRemovalAsync(commandDb, _config, _registry, client,
                        nativeAliasTarget, localPayloadPaths ?? [], ticket, generation, ct);
                    if (reservation == null)
                        throw new RemovalBlockedException(new RemovalDecision([new("file.storage-reservation-unknown",
                            "Current storage reservations could not be verified independent of the removal.", "Wait for current storage activity to reconcile.")]));
                    if (reservation == false) deleteFiles = false;
                    else
                    {
                        storageRemoval = ticket;
                        // The admission can perform physical inspection. Keep the final native
                        // identity, tracker counters and selected-file proof after that await.
                        if (!await VerifyNativeAliasesAsync(client, nativeAliasTarget, ct)
                            || !await CurrentImportClearanceAsync(current))
                            throw new MutationNotDispatchedException("Payload or import clearance changed during storage reservation admission.");
                        var finalTarget = await SeedingService.ReadRemovalTargetAsync(_config, _registry, client, current, intent, final.RegistrationLossRetirement, ct);
                        if (finalTarget == null || !NativeAliasesStillUnambiguous(nativeAliasTarget, IsLocalTorrentEndpoint(cfg.Host))
                            || registrationTrackerKey != null && !RegistrationReceiptStillValid(commandDb, finalTarget)
                            || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || !ReferenceEquals(client, _registry.GetClient(clientInstanceId)))
                            throw new MutationNotDispatchedException("Torrent protection or identity changed during storage reservation admission.");
                        current = finalTarget;
                    }
                }
                if (verifyContentScan != null)
                {
                    if (!rejectionPayloadStaged) await RequireContentScanAsync();
                    else if (mediaRejection && !await verifyMediaImportInactive!(ct))
                        throw new MutationNotDispatchedException("Arr import inactivity or history changed while staging rejected content.");
                    // Arr/history and probe verification can outlive a tracker observation.
                    // Refresh the complete protection decision after those asynchronous checks.
                    TorrentInfo? contentAuthorized = null;
                    final = await ProtectionDecisionAsync(clientInstanceId, hash, ct, current, stateBeforeOwnedPause,
                        intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null,
                        mediaRejection: mediaRejection, captureAuthorizedTarget: target => contentAuthorized = target);
                    if (!final.Allowed) throw new RemovalBlockedException(final);
                    if (contentAuthorized == null) throw new MutationNotDispatchedException("Final content authorization supplied no target.");
                    var finalTarget = await SeedingService.ReadRemovalTargetAsync(_config, _registry, client, contentAuthorized, intent, final.RegistrationLossRetirement, ct);
                    if (finalTarget == null || finalTarget.Tracker != contentAuthorized.Tracker || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                        || !ReferenceEquals(client, _registry.GetClient(clientInstanceId)))
                        throw new MutationNotDispatchedException("Torrent protection changed during final content validation.");
                    current = finalTarget;
                }
                if (!rejectionPayloadStaged && verifyAllContentVersions?.Invoke() == false)
                    throw new MutationNotDispatchedException("The rejected content changed before native removal.");
                if (deleteFiles && nativeSmbScope is { } finalSmbScope)
                {
                    if (nativeSmbReferences == null || !await VerifyNativeReferencesAsync(nativeSmbReferences, ct))
                        throw new MutationNotDispatchedException("Native file references changed during SMB inspection; deletion was not sent.");
                    if (nativeAliasTarget == null || localPayloadPaths == null || !NativeAliasesStillUnambiguous(nativeAliasTarget, IsLocalTorrentEndpoint(cfg.Host))
                        || !await VerifyNativeAliasesAsync(client, nativeAliasTarget, ct)
                        || !SmbTargetsStillIndependent(finalSmbScope, localPayloadPaths, ct))
                        throw new MutationNotDispatchedException("The target file aliases or reservations changed during SMB inspection.");
                    // The physical SMB inspection may take minutes. Do not carry
                    // authorization from before it across the dispatch boundary.
                    await RequireFinalRejectionAsync();
                    if (!await CurrentImportClearanceAsync(current)
                        || !await ImportPayloadStillMatchesAsync(current, allowNativeHistoryOnly: !deleteFiles || cfg.Maintenance.PathMappings.Count == 0)
                        || mediaRejection && !await verifyMediaImportInactive!(ct))
                        throw new MutationNotDispatchedException("Arr import or rejection evidence changed during SMB inspection.");
                    if (verifyContentScan != null && !rejectionPayloadStaged) await RequireContentScanAsync();
                    if (!rejectionPayloadStaged && verifyAllContentVersions?.Invoke() == false)
                        throw new MutationNotDispatchedException("The rejected content changed during SMB inspection.");
                    if (reviewedRecoveryEscalation != null && (!RecoveryEscalationStillValid(current, stateBeforeOwnedPause)
                        || !await RecoveryTrackersStillFailedAsync(current, ct))
                        || registrationTrackerKey != null && (!RegistrationReceiptStillValid(commandDb, current)
                            || !MaintenanceRecovery.RegistrationStillRejected(await TrackerObservation.ReadAsync(client, current, ct), cfg.Maintenance.Unregistered, registrationTrackerKey)))
                        throw new MutationNotDispatchedException("Recovery or tracker registration evidence changed during SMB inspection.");
                    if (maxSlowEta.HasValue && respectAlternateSpeedLimits
                        && !await TorrentProcessor.AllowsSlowCleanupAsync(client, expected, _logger, ct))
                        throw new MutationNotDispatchedException("Alternate speed limits changed during SMB inspection.");
                    TorrentInfo? smbAuthorized = null;
                    var previousRegistrationLoss = final.RegistrationLossRetirement;
                    final = await ProtectionDecisionAsync(clientInstanceId, hash, ct, current, stateBeforeOwnedPause, intent,
                        allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null,
                        mediaRejection: mediaRejection, captureAuthorizedTarget: target => smbAuthorized = target);
                    if (!final.Allowed) throw new RemovalBlockedException(final);
                    if (smbAuthorized == null || final.RegistrationLossRetirement != previousRegistrationLoss)
                        throw new MutationNotDispatchedException("Torrent protection changed during SMB inspection.");
                    var latest = await SeedingService.ReadRemovalTargetAsync(_config, _registry, client, smbAuthorized, intent, final.RegistrationLossRetirement, ct);
                    if (latest == null || latest.Tracker != smbAuthorized.Tracker || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                        || !ReferenceEquals(client, _registry.GetClient(clientInstanceId)) || !finalSmbScope.IsCurrent()
                        || commandDb != null && (FreeSpacePauseGuard.IsOwnedOrMarked(commandDb, latest)
                            || reviewedRecoveryEscalation == null && MaintenanceRecovery.BlocksAutomaticRemoval(commandDb, latest, cfg.Maintenance.ErrorRecovery))
                        || registrationTrackerKey != null && !RegistrationReceiptStillValid(commandDb, latest)
                        || reviewedRecoveryEscalation != null && !RecoveryEscalationStillValid(latest, stateBeforeOwnedPause))
                        throw new MutationNotDispatchedException("The torrent, receipt or verified SMB storage scope changed before native deletion.");
                    // The slow global file proof precedes all Arr/HnR authorization.
                    // Only namespaces that could overlap a target path need a second
                    // native vector read in this bounded dispatch fence.
                    using var fenceTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    fenceTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(cfg.TorrentScanIntervalSeconds, 10, 30)));
                    TorrentInfo? fenced = null;
                    try
                    {
                        var token = fenceTimeout.Token;
                        var before = await FenceNativeMembershipAsync(nativeSmbReferences, latest, intent, final.RegistrationLossRetirement, token);
                        if (before == null || !await VerifyTargetedNativeReferencesAsync(nativeSmbReferences, token)
                            || !await VerifyNativeAliasesAsync(client, nativeAliasTarget, token))
                            throw new MutationNotDispatchedException("Native file references changed during final removal authorization.");
                        // A new secondary tracker or changed tracker response can invalidate even
                        // ordinary HnR clearance without changing the native torrent summary.
                        TorrentInfo? dispatchAuthorized = null;
                        var dispatchDecision = await ProtectionDecisionAsync(clientInstanceId, hash, token, before, stateBeforeOwnedPause, intent,
                            allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null,
                            mediaRejection: mediaRejection, captureAuthorizedTarget: target => dispatchAuthorized = target);
                        if (!dispatchDecision.Allowed) throw new RemovalBlockedException(dispatchDecision);
                        if (dispatchAuthorized == null || dispatchAuthorized.Tracker != before.Tracker
                            || dispatchDecision.RegistrationLossRetirement != final.RegistrationLossRetirement)
                            throw new MutationNotDispatchedException("Torrent protection changed during the final native proof.");
                        final = dispatchDecision;
                        // Recheck the specific recovery trigger as well, then fence identity again.
                        if (reviewedRecoveryEscalation != null && !await RecoveryTrackersStillFailedAsync(before, token)
                            || registrationTrackerKey != null && !MaintenanceRecovery.RegistrationStillRejected(
                                await TrackerObservation.ReadAsync(client, before, token), cfg.Maintenance.Unregistered, registrationTrackerKey)
                            || (final.RegistrationLossRetirement || intent == TorrentRemovalIntent.UnregisteredDownload)
                                && !TrackerRecovery.AllRegistrationsLost(await TrackerObservation.ReadAsync(client, before, token)))
                            throw new MutationNotDispatchedException("The triggering tracker failure changed during the final native proof.");
                        fenced = await FenceNativeMembershipAsync(nativeSmbReferences, dispatchAuthorized, intent, final.RegistrationLossRetirement, token);
                        var reservations = ReadSmbTargetReservations(finalSmbScope, localPayloadPaths, token);
                        if (fenced == null || reservations == null || !nativeSmbReferences.MatchesTargets(reservations)
                            || !finalSmbScope.IsCurrent())
                            throw new MutationNotDispatchedException("Native file references changed during final removal authorization.");
                        token.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new MutationNotDispatchedException("The final native file-reference proof exceeded its fresh authorization budget.");
                    }
                    if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                        || !ReferenceEquals(client, _registry.GetClient(clientInstanceId))
                        || commandDb != null && (FreeSpacePauseGuard.IsOwnedOrMarked(commandDb, fenced)
                            || reviewedRecoveryEscalation == null && MaintenanceRecovery.BlocksAutomaticRemoval(commandDb, fenced, cfg.Maintenance.ErrorRecovery))
                        || registrationTrackerKey != null && !RegistrationReceiptStillValid(commandDb, fenced)
                        || reviewedRecoveryEscalation != null && !RecoveryEscalationStillValid(fenced, stateBeforeOwnedPause)
                        || intent == TorrentRemovalIntent.OrphanedCompletedQueue
                            && (commandDb == null || !ArrImportService.OrphanImportClaimsInactive(commandDb, fenced)))
                        throw new MutationNotDispatchedException("Removal receipts or configuration changed during the final native proof.");
                    if (!rejectionPayloadStaged && verifyAllContentVersions?.Invoke() == false)
                        throw new MutationNotDispatchedException("The rejected content changed during the final native proof.");
                    if (maxSlowEta.HasValue && !SlowEtaExceeds(stateBeforeOwnedPause == null ? fenced.Eta : lastActiveSlowEta, final.SlowDownloadMaxEta))
                        throw new MutationNotDispatchedException("Slow-download eligibility changed during SMB inspection.");
                    current = fenced;
                }
                ct.ThrowIfCancellationRequested();
                removalOutcome = "uncertain";
                storageOutcome = "uncertain";
                using var hostHistory = WorkerHistory.BeginHostRemoval(_scopes, _logger, maintenance: validatedInventory != null);
                using var history = WorkerHistory.ForRemoval(current, intent, final, registrationCleanup: registrationTrackerKey != null);
                removed = await client.DeleteTorrentsAsync([hash], deleteFiles, ct);
                storageOutcome = removed ? "accepted" : "rejected";
            }
            catch (Exception ex) when (ex is MutationNotDispatchedException
                || removalOutcome == "not-dispatched" && (ex is RemovalBlockedException || verifyQueueRejection != null))
            {
                removalOutcome = "not-dispatched";
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                storageOutcome = "not-dispatched";
                await RecordQueueDeletionAsync(rejected: true, deadline.Token);
                throw;
            }
            finally
            {
                if (storageRemoval != null && commandDb != null)
                    await SharedStorageGuard.FinishProjectionSafelyAsync(commandDb, storageRemoval, storageOutcome);
            }
            if (!removed)
            {
                removalOutcome = "rejected";
                await RecordQueueDeletionAsync(rejected: true, CancellationToken.None);
            }
            return (removed, !deleteFiles || !removed);
        }

        var clearance = await ProtectionDecisionAsync(clientInstanceId, hash, ct, expected, intent: intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
        if (!clearance.Allowed)
        {
            await WorkerHistory.RecordAsync(new()
            {
                Type = "torrent-removal",
                SubjectType = "torrent",
                SubjectId = hash,
                ClientInstance = clientInstanceId,
                Summary = $"Removal blocked: {expected.Name}",
                Outcome = "blocked",
                Details = System.Text.Json.JsonSerializer.Serialize(new { reason = DiagnosticText.Safe(clearance.Reason), intent = intent.ToString() })
            });
            // The import rescue guard refused before any mutation: wait for reconciliation, not a failed execution.
            return new(false, true, 0, clearance.Reason,
                Deferred: clearance.Blockers.Count > 0 && clearance.Blockers.All(b => b.Code == "import.rescue"))
            { RemovalDecision = clearance };
        }

        needsRegistrationReferenceProof = registrationCleanup || clearance.RegistrationLossRetirement;
        using var commandScope = _scopes?.CreateScope();
        commandDb = commandScope?.ServiceProvider.GetService<TorrentarrDbContext>();
        if (reviewedRecoveryEscalation != null && (!RecoveryEscalationStillValid(expected)
            || !await RecoveryTrackersStillFailedAsync(expected, ct) || !RecoveryEscalationStillValid(expected)))
            return new(false, true, 0, "The reviewed recovery incident or tracker failure changed before removal.", Deferred: true);
        var sharedFilters = commandScope?.ServiceProvider.GetService<SharedFileFilterService>();
        Task<bool> ImportPayloadStillMatchesAsync(TorrentInfo torrent, bool allowNativeHistoryOnly = false)
            => verifyOrphanedQueue != null
                ? Task.FromResult(commandDb != null && ArrImportService.OrphanImportClaimsInactive(commandDb, torrent))
                : commandDb == null ? Task.FromResult(true)
                : ArrImportService.ConfirmedImportStillAllowsRemovalAsync(commandDb, client, _config, torrent, ct, sharedFilters, registry: _registry, configuredQueueRejection: verifyQueueRejection != null,
                requireFreshImportClearance: requireFreshImportClearance, allowNativeHistoryOnly: allowNativeHistoryOnly);
        const string importPayloadChanged = "Fresh payload evidence no longer confirms the saved import.";
        if (commandDb != null && TorrentStateCommands.PendingCommand(commandDb, expected)?.Kind is
            (TorrentStateCommands.RecyclePause or TorrentStateCommands.ProtectedRecycle or TorrentStateCommands.RoutineResume) and var pendingKind)
        {
            var observationStarted = DateTime.UtcNow.Ticks;
            if (await ReadInspectedPayloadAsync(ct) is { } fresh)
            {
                if (pendingKind is TorrentStateCommands.RecyclePause or TorrentStateCommands.RoutineResume)
                    TorrentStateCommands.Reconcile(commandDb, fresh, observationStarted, pendingKind);
                if (TorrentStateCommands.StaleRecycleOutcome(commandDb, fresh, observationStarted) is { } unresolved)
                    return new(false, true, 0, unresolved, Deferred: true) { ExecutionFailed = true, VerificationIncomplete = true };
            }
        }
        var command = commandDb == null ? null : TorrentStateCommands.TryDispatch(commandDb, expected,
            stalledRemoval ? TorrentStateCommands.Remove : TorrentStateCommands.Delete);
        if (commandDb != null && command == null)
            return new(false, true, 0, "A conflicting or unconfirmed torrent state command requires reconciliation.", Deferred: true)
            {
                VerificationIncomplete = TorrentStateCommands.PendingCommand(commandDb, expected) is
                {
                    Kind: TorrentStateCommands.ProtectedRecycle or TorrentStateCommands.RecyclePause or TorrentStateCommands.RoutineResume,
                    Stage: "uncertain" or "awaiting-observation" or "dispatching"
                }
            };
        var commandOutcomeHandled = false;
        try
        {
            var result = await ExecuteRemovalAsync();
            if (command != null && !commandOutcomeHandled) TorrentStateCommands.RecordOutcome(commandDb!, command,
                result.Success ? "confirmed" : removalOutcome);
            return result;
        }
        catch (RemovalBlockedException blocked) when (removalOutcome == "not-dispatched")
        {
            if (command != null && !commandOutcomeHandled) TorrentStateCommands.RecordOutcome(commandDb!, command, removalOutcome);
            return new(false, true, 0, blocked.Decision.Reason, Deferred: true) { RemovalDecision = blocked.Decision };
        }
        catch
        {
            if (command != null && !commandOutcomeHandled) TorrentStateCommands.RecordOutcome(commandDb!, command, removalOutcome);
            throw;
        }

        async Task<SafeDeletionResult> ExecuteRemovalAsync()
        {
            if (!removeContent || metadataRecordOnly)
            {
                if (registrationTrackerKey != null)
                {
                    if (!MaintenanceRecovery.CanRetireRejectedEntry(expected))
                        return new(false, true, 0, "Registration cleanup requires a completed torrent with no active peer transfers.", Deferred: true);
                    var preservedPaths = await InspectRegistrationFilesAsync(expected, cfg, ct);
                    if (preservedPaths == null)
                        return new(false, true, 0, "File paths could not be verified and preserved from orphan cleanup.", Deferred: true);
                    var current = (await ReadObservedInventoryAsync(clientInstanceId, client, ct))
                        .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
                    if (current == null || !SeedingService.SameRemovalCandidate(expected, current)
                        || !MaintenanceRecovery.CanRetireRejectedEntry(current) || current.IsAutomationExcluded())
                        return new(false, true, 0, "Torrent state changed during registration cleanup.", Deferred: true);
                    current.ClientInstanceId = clientInstanceId;
                    using var scope = _scopes?.CreateScope();
                    var seeding = scope?.ServiceProvider.GetService<ISeedingService>();
                    var db = scope?.ServiceProvider.GetService<TorrentarrDbContext>();
                    var trackers = await TrackerObservation.ReadAsync(client, current, ct, readPrivacy: true);
                    if (!MaintenanceRecovery.RegistrationStillRejected(trackers, cfg.Maintenance.Unregistered, registrationTrackerKey)
                        || !RegistrationReceiptStillValid(db, current))
                        return new(false, true, 0, "Fresh tracker evidence no longer confirms a sustained registration rejection.", Deferred: true);
                    if (db == null || seeding?.HnrAllowsDelete(current, trackers) != true || !_config.IsOperationCurrent()
                        || !MaintenanceCoordinator.IsCategoryAndTagInScope(current, cfg, _config, MaintenanceOperation.UnregisteredCleanup)
                        || !MaintenanceCoordinator.IsOperationScope(current, cfg.Maintenance, MaintenanceOperation.UnregisteredCleanup)
                        || MaintenanceRecovery.BlocksAutomaticRemoval(db, current, cfg.Maintenance.ErrorRecovery)
                        || !await seeding.CanDeleteTorrentAsync(current, "registration cleanup", ct))
                        return new(false, true, 0, "Protection or configuration changed during registration cleanup.", Deferred: true);
                    if (preservedPaths.Length > 0)
                    {
                        var key = MaintenancePersistence.Key(clientInstanceId, hash, PreservedRegistrationFiles);
                        // Store the reservation before the remote command, even when its response could be lost.
                        await SqliteWriteRetry.RunAsync(db, "reserve retained registration files", async token =>
                        {
                            await using var tx = await db.Database.BeginTransactionAsync(token);
                            var previouslyPreserved = MaintenancePersistence.Read<List<string>>(db, key);
                            var next = previouslyPreserved.Concat(preservedPaths).Distinct().ToList();
                            if (!previouslyPreserved.SequenceEqual(next))
                            {
                                MaintenancePersistence.Write(db, key, next);
                                if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
                            }
                            await tx.CommitAsync(token);
                            return true;
                        }, ct, _logger, scope?.ServiceProvider.GetService<IOperationalIssueReporter>(), client: clientInstanceId);
                    }
                }
                if (expected.AddedOn > 0 && !SameInspectedPayload((await ReadObservedInventoryAsync(clientInstanceId, client, ct))
                    .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))))
                    return new(false, true, 0, payloadChanged, Deferred: true);
                if (!await ImportPayloadStillMatchesAsync(expected, allowNativeHistoryOnly: true))
                    return new(false, true, 0, importPayloadChanged, Deferred: true);
                if (metadataRecordOnly) await RecordQueueDeletionAsync(rejected: false, ct);
                return (await SendQueueTrackedDeletionAsync(false)).Removed
                    ? new(true, true, 0)
                    : new(false, true, 0, "Torrent client did not confirm removal.") { NativeDeletionFailed = true };
            }

            if (!cfg.Maintenance.RecycleBin.Enabled && !allowUnconfirmedImport && !needsRegistrationReferenceProof)
                return await RemoveNativeAsync(deleteFiles: true);

            async Task<SafeDeletionResult> RemoveNativeAsync(bool deleteFiles)
            {
                if (deleteFiles && !client.Capabilities.ContentDeletion)
                    return new(false, true, 0, $"Client '{clientInstanceId}' does not support native content deletion. Recycling is disabled; no local files were touched.");
                if (!await InspectedPayloadStillPresentAsync(ct)) return new(false, true, 0, payloadChanged);
                if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                    return new(false, true, 0, "Configuration changed before removal.", Deferred: true);
                if (!trackPostImportQueue && !allowUnconfirmedImport && expected.AddedOn > 0
                    && !SameInspectedPayload((await ReadObservedInventoryAsync(clientInstanceId, client, ct))
                        .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))))
                    return new(false, true, 0, payloadChanged, Deferred: true);
                if (!await ImportPayloadStillMatchesAsync(expected, allowNativeHistoryOnly: true))
                    return new(false, true, 0, importPayloadChanged, Deferred: true);
                if (registrationCleanup || SeedingService.HasVerifiedNoPeerTransfers(expected))
                {
                    var final = await ProtectionDecisionAsync(clientInstanceId, hash, ct, expected, intent: intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
                    if (!final.Allowed) return new(false, true, 0, final.Reason, Deferred: true) { RemovalDecision = final };
                    if (deleteFiles && final.RegistrationLossRetirement && !needsRegistrationReferenceProof && !allowUnconfirmedImport)
                        return new(false, true, 0, "Fresh registration loss requires a new file-reference inspection.", Deferred: true);
                }
                await RecordQueueDeletionAsync(rejected: false, ct);
                if (!await SlowTriggerStillPresentAsync()) return new(false, true, 0, slowTriggerChanged, Deferred: true);
                var result = await SendQueueTrackedDeletionAsync(deleteFiles);
                return result.Removed
                    ? new(true, result.ContentPreserved, 0)
                    : new(false, true, 0, $"Client '{clientInstanceId}' rejected native deletion of torrent '{hash}'. Check the client's permissions and API logs.") { NativeDeletionFailed = true };
            }

            Task<TorrentInventory> CollectOwnershipAsync() => _inventory.CollectAsync(_config.GetAllTorrentClients()
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Host) && pair.Value.Host != "CHANGE_ME")
                .ToDictionary(pair => pair.Key, _ => FileOwnership, StringComparer.OrdinalIgnoreCase), ct);
            var inventory = validatedInventory ?? (allowUnconfirmedImport || needsRegistrationReferenceProof
                ? await CollectOwnershipAsync()
                : await _inventory.BuildAsync(ct: ct));
            if (!inventory.IsComplete)
            {
                var mappingBlockers = inventory.Diagnostics.Where(d => TorrentInventoryService.IsMappingBlocker(d.Code)).ToArray();
                if (mappingBlockers.Length > 0 && commandScope?.ServiceProvider.GetService<IOperationalIssueReporter>() is { } issues)
                {
                    foreach (var diagnostic in mappingBlockers)
                        await issues.ReportAsync(new("maintenance.preview." + diagnostic.Code, "automation", diagnostic.Message,
                            "Content cleanup is held until the affected client's file references can be verified.",
                            DiagnosticText.Safe(diagnostic.Remediation), ClientInstance: diagnostic.ClientInstanceId,
                            SubjectType: "preview", SubjectId: "storage-ownership", Severity: diagnostic.Severity, Target: "maintenance",
                            Evidence: new(AffectedFiles: diagnostic.AffectedFiles, AffectedTorrents: diagnostic.AffectedTorrents,
                                Files: diagnostic.Examples.ToArray())), ct);
                }
                var mappings = mappingBlockers.Select(d => $"Client '{d.ClientInstanceId}', client path '{d.Examples.FirstOrDefault()?.ClientPath ?? "unavailable"}': configure this client's Maintenance.PathMappings (ClientPath -> LocalPath) and ensure the local root is mounted and accessible inside Torrentarr. Identical client/local paths also require an explicit mapping.");
                var operation = needsRegistrationReferenceProof ? "Registration-loss removal" : allowUnconfirmedImport ? "Pre-confirmation removal" : "Recycling";
                return new(false, true, 0, DiagnosticText.Safe($"{operation} blocked because global file-reference inventory is incomplete: {string.Join("; ", inventory.Warnings)} {string.Join(" ", mappings)}"));
            }
            var item = inventory.Torrents.FirstOrDefault(t =>
                t.Torrent.ClientInstanceId.Equals(clientInstanceId, StringComparison.OrdinalIgnoreCase)
                && t.Torrent.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
            if (item == null) return new(false, true, 0, "Torrent no longer exists.");

            if (allowUnconfirmedImport || needsRegistrationReferenceProof)
            {
                if (!SameInspectedPayload(item.Torrent) || !SeedingService.SameRemovalCandidate(expected, item.Torrent))
                    return new(false, true, 0, payloadChanged, Deferred: true);
                if (!item.FilesComplete || !needsRegistrationReferenceProof && !item.Files.Any(file => !file.ExpectedMissing)
                    || item.Files.Any(file => file.LocalPath == null || file.ExpectedLocalPath == null))
                    return new(false, true, 0, "Removal requires verified mapped paths for every torrent file.", Deferred: true);

                var sharedPayload = inventory.LocalPathReferences.Values.Any(owners =>
                    owners.Contains(item) && owners.Any(IsOtherOwner));
                if (sharedPayload || !cfg.Maintenance.RecycleBin.Enabled || needsRegistrationReferenceProof && item.Files.Count == 0)
                {
                    var finalClearance = await ProtectionDecisionAsync(clientInstanceId, hash, ct, expected, intent: intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
                    if (!finalClearance.Allowed)
                        return new(false, true, 0, finalClearance.Reason) { RemovalDecision = finalClearance };
                    return await RemoveNativeAsync(deleteFiles: !sharedPayload && (!needsRegistrationReferenceProof || item.Files.Count > 0));
                }
            }

            bool IsOtherOwner(TorrentInventoryItem owner) =>
                !owner.Torrent.ClientInstanceId.Equals(clientInstanceId, StringComparison.OrdinalIgnoreCase)
                || !SameInspectedPayload(owner.Torrent);

            IEnumerable<string> OtherPaths(TorrentInventory inventory) => inventory.LocalPathReferences
                .Where(reference => reference.Value.Any(IsOtherOwner)).Select(reference => reference.Key);

            if (!item.CanRecycleFiles)
                return new(false, true, 0, "No complete set of validated local file paths is available.");
            var localFiles = new List<string>();
            var skippedFiles = new List<TorrentFileInventoryItem>();
            try
            {
                foreach (var file in item.Files)
                {
                    var source = GetRecycleSource(file, cfg);
                    if (source == null) skippedFiles.Add(file);
                    else localFiles.Add(source);
                }
            }
            catch (IOException ex) { return new(false, true, 0, ex.Message); }
            if (localFiles.Count == 0)
                return new(false, true, 0, "No validated local files are available to move.");
            foreach (var source in localFiles)
            {
                var validation = ValidateFileSource(source, cfg);
                if (validation != null) return new(false, true, 0, validation);
            }

            if (CanMutatePayload(localFiles, ct) != true)
                return new(false, true, 0, "Mapped payload may include reserved automation storage; content was not moved.", Deferred: true);
            var stagedOwnership = new MappedPayloadReferences(localFiles, ct);
            var shared = stagedOwnership.HasOtherFileReference(OtherPaths(inventory));
            if (!shared.HasValue)
                return new(false, true, 0, "Mapped physical file-reference evidence is unavailable; content was not moved.", Deferred: true);
            if (shared.Value)
            {
                var sharedClearance = await ProtectionDecisionAsync(clientInstanceId, hash, ct, expected, intent: intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
                if (!sharedClearance.Allowed) return new(false, true, 0, sharedClearance.Reason) { RemovalDecision = sharedClearance };
                if (!await InspectedPayloadStillPresentAsync(ct)) return new(false, true, 0, payloadChanged);
                if (!await ImportPayloadStillMatchesAsync(expected, allowNativeHistoryOnly: true))
                    return new(false, true, 0, importPayloadChanged, Deferred: true);
                if (registrationCleanup || SeedingService.HasVerifiedNoPeerTransfers(expected))
                {
                    var final = await ProtectionDecisionAsync(clientInstanceId, hash, ct, expected, intent: intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
                    if (!final.Allowed) return new(false, true, 0, final.Reason, Deferred: true) { RemovalDecision = final };
                }
                await RecordQueueDeletionAsync(rejected: false, ct);
                if (!await SlowTriggerStillPresentAsync()) return new(false, true, 0, slowTriggerChanged, Deferred: true);
                var result = await SendQueueTrackedDeletionAsync(deleteFiles: false);
                return result.Removed
                    ? new(true, true, 0)
                    : new(false, true, 0, "Torrent client rejected cross-seed-safe removal.") { NativeDeletionFailed = true };
            }

            if (!stagedOwnership.AllSourcesCaptured)
                return new(false, true, 0, "Original mapped file identity is unavailable; content was not moved.", Deferred: true);

            if (command?.Persisted == true && intent is TorrentRemovalIntent.SeedingLimit or TorrentRemovalIntent.OrdinaryRetirement
                && !allowUnconfirmedImport && !trackPostImportQueue && expected.IsPrivate == true && expected.ObservedAmountLeft == 0
                && TrackerProtectionEvaluator.IsActivelySeeding(expected, DateTimeOffset.UtcNow)
                && item.Files.Count == 1 && localFiles.Count == 1 && skippedFiles.Count == 0)
            {
                using var scope = _scopes!.CreateScope();
                var seeding = scope.ServiceProvider.GetRequiredService<ISeedingService>();
                var trackers = await TrackerObservation.ReadAsync(client, expected, ct);
                if (seeding.GetProtectionDecisions(expected, trackers).Any(d => d.ObservedSeedSeconds > 0))
                {
                    if (!stagedOwnership.SourceIsUnchanged(localFiles[0]))
                        return new(false, true, 0, "Mapped source identity changed before protected recycling.", Deferred: true);
                    return await RetireProtectedRecordBeforeMovingAsync(localFiles[0], inventory, CollectOwnershipAsync);
                }
            }

            long moved = 0;
            var movedPaths = new List<(string Source, string Destination)>();
            var reviewedMoves = new Dictionary<string, (string Parent, string? Staged, long Length, long Modified)>(StringComparer.Ordinal);
            var entries = new List<RecycleEntry>();
            var pausedForRecycle = false;
            var observedOwnedPause = false;
            var ownershipVerifiedAfterStaging = false;
            string? stateBeforeOwnedPause = null;
            try
            {
                var dispatchPause = Stopped(expected) ? null
                    : await RegisteredTorrentClient.PrepareRunningCommandAsync(client, hash, false, ct);
                await RequireProtectionAsync(clientInstanceId, hash, ct, expected, intent: intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
                var current = (await ReadObservedInventoryAsync(clientInstanceId, client, ct))
                    .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ReviewedRecycleChangedException("Torrent no longer exists.");
                if (current.IsAutomationExcluded()) throw new ReviewedRecycleChangedException("Torrent is excluded from automation.");
                if ((trackPostImportQueue || allowUnconfirmedImport || expected.AddedOn > 0) && !SameInspectedPayload(current)) throw new ReviewedRecycleChangedException(payloadChanged);
                if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                    throw new ReviewedRecycleChangedException("Configuration changed before recycling.");
                current.ClientInstanceId = clientInstanceId;
                // Check before staging. Afterwards, source files can be absent because we moved them.
                if (!await ImportPayloadStillMatchesAsync(current))
                    return new(false, true, 0, importPayloadChanged, Deferred: true);
                // Check while active; our own recycle pause makes the client's later ETA unusable.
                if (!await SlowTriggerStillPresentAsync())
                    return new(false, true, 0, slowTriggerChanged, Deferred: true);
                current = await ReadInspectedPayloadAsync(ct) ?? throw new ReviewedRecycleChangedException(payloadChanged);
                if (!SeedingService.SameRemovalCandidate(expected, current)) throw new ReviewedRecycleChangedException(payloadChanged);
                if (!Stopped(current))
                {
                    var beforePause = current.State;
                    if (dispatchPause == null)
                        throw new ReviewedRecycleChangedException("Torrent state changed before the recycling pause.");
                    var removalKind = command?.Receipt.Kind;
                    if (command?.Persisted == true)
                    {
                        command = TorrentStateCommands.TryRecordOutcome(commandDb!, command, "dispatching", TorrentStateCommands.RecyclePause)
                            ?? throw new IOException("Unable to journal the recycling pause before dispatch.");
                        commandOutcomeHandled = true;
                    }
                    var pauseAttempted = false;
                    using (var failure = FailureObservation.Begin())
                    {
                        bool accepted;
                        try
                        {
                            accepted = await ConfigMutationGuard.AdmitAction(() =>
                            {
                                if (!CurrentClient()) return Task.FromResult(false);
                                pauseAttempted = true;
                                return dispatchPause();
                            }, ct);
                        }
                        catch (Exception ex)
                        {
                            if (command?.Persisted == true)
                                TorrentStateCommands.RecordOutcome(commandDb!, command,
                                    pauseAttempted && ex is not MutationNotDispatchedException ? "uncertain" : "not-dispatched");
                            throw;
                        }
                        if (!accepted)
                        {
                            var rejected = failure.Failure is { } diagnosis && TorrentStateCommands.IsDefinitiveRejection(diagnosis);
                            if (command?.Persisted == true)
                                TorrentStateCommands.RecordOutcome(commandDb!, command,
                                    !pauseAttempted ? "not-dispatched" : rejected ? "rejected" : "uncertain");
                            if (!pauseAttempted) throw new ReviewedRecycleChangedException("Torrent client changed before the recycling pause.");
                            if (failure.Failure is { } remoteFailure) throw new DependencyHttpException(remoteFailure);
                            throw new IOException("Torrent client did not confirm the recycling pause.");
                        }
                    }
                    pausedForRecycle = true;
                    if (command?.Persisted == true)
                        command = TorrentStateCommands.TryRecordOutcome(commandDb!, command, "awaiting-observation")
                            ?? throw new IOException("Unable to persist the acknowledged recycling pause.");
                    for (var attempt = 0; ; attempt++)
                    {
                        current = (await ReadObservedInventoryAsync(clientInstanceId, client, ct))
                            .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ReviewedRecycleChangedException("Torrent disappeared while pausing.");
                        if (!ReferenceEquals(client, _registry.GetClient(clientInstanceId)) || !SameInspectedPayload(current))
                            throw new ReviewedRecycleChangedException(payloadChanged);
                        if (Stopped(current)) observedOwnedPause = true;
                        if (!CurrentClient()) throw new ReviewedRecycleChangedException("Configuration changed while pausing.");
                        if (observedOwnedPause)
                        {
                            if (command?.Persisted == true)
                            {
                                command = TorrentStateCommands.TryRecordOutcome(commandDb!, command, "dispatching", removalKind)
                                    ?? throw new IOException("Unable to persist the verified recycling pause.");
                                commandOutcomeHandled = false;
                            }
                            break;
                        }
                        if (attempt >= 49) throw new IOException("Torrent did not stop; refusing to recycle active files.");
                        await Task.Delay(100, ct);
                    }
                    stateBeforeOwnedPause = beforePause;
                    expected.State = current.State;
                }
                await RequireProtectionAsync(clientInstanceId, hash, ct, expected, stateBeforeOwnedPause, intent, allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
                await RequireFinalRejectionAsync();
                if (!await CurrentImportClearanceAsync(current)) throw new ReviewedRecycleChangedException(importPayloadChanged);
                if (verifyQueueRejection != null && !await ImportPayloadStillMatchesAsync(current)) throw new ReviewedRecycleChangedException(importPayloadChanged);
                var stagingGeneration = CurrentStorageGeneration();
                var beforeStaging = await CollectOwnershipAsync();
                var inspected = beforeStaging.Torrents.SingleOrDefault(owner => !IsOtherOwner(owner));
                foreach (var source in localFiles)
                {
                    var validation = ValidateFileSource(source, cfg);
                    if (validation != null) throw new ReviewedRecycleChangedException(validation);
                }
                if (!beforeStaging.IsComplete || inspected == null || !SameInspectedPayload(inspected.Torrent))
                    throw new ReviewedRecycleChangedException("Unable to verify current file references before recycling preparation.");
                if (skippedFiles.Any(file => GetRecycleSource(file, cfg) != null))
                    throw new ReviewedRecycleChangedException("A previously missing file appeared during recycling. Refresh inventory before retrying.");
                var currentFiles = inspected.Files.Select(file => GetRecycleSource(file, cfg)).OfType<string>()
                    .ToHashSet(StringComparer.Ordinal);
                if (!currentFiles.SetEquals(localFiles))
                    throw new ReviewedRecycleChangedException("The mapped payload changed before recycling preparation.");
                if (stagedOwnership.HasOtherFileReference(OtherPaths(beforeStaging)) != false)
                    throw new ReviewedRecycleChangedException("Mapped physical file references changed or is unavailable before staging.");
                if (requireFreshImportClearance && !await ImportPayloadStillMatchesAsync(current))
                    throw new ReviewedRecycleChangedException(importPayloadChanged);
                if (!await VerifyNativeAliasesAsync(client, inspected, ct))
                    throw new ReviewedRecycleChangedException("Native file layout changed before recycling.");
                current = await ReadInspectedPayloadAsync(ct) ?? throw new ReviewedRecycleChangedException(payloadChanged);
                if (!Stopped(current)) throw new ReviewedRecycleChangedException("Torrent is no longer stopped before recycling.");
                if (reviewedRecoveryEscalation != null && !RecoveryEscalationStillValid(current, stateBeforeOwnedPause))
                    throw new RemovalBlockedException(new RemovalDecision([new("torrent.recovery",
                        "The reviewed recovery incident changed before recycling.", "Wait for a new recovery evaluation.")]));
                var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                var plannedPaths = new HashSet<string>(comparer);
                var planned = new List<(RecycleEntry Entry, string Parent, string Identity, long Length, long Modified)>();
                foreach (var source in localFiles.Distinct(comparer))
                {
                    var validation = ValidateFileSource(source, cfg);
                    if (validation != null) throw new ReviewedRecycleChangedException(validation);
                    if (!CurrentClient() || !stagedOwnership.SourceIsUnchanged(source))
                        throw new ReviewedRecycleChangedException("The mapped source or client changed before staging.");
                    var parent = RecycleFileIdentity.ReadBackupIdentity(Path.GetDirectoryName(source)!, directory: true)
                        ?? throw new ReviewedRecycleChangedException("The source directory identity is unavailable.");
                    var sourceIdentity = RecycleFileIdentity.ReadBackupIdentity(source, directory: false)
                        ?? throw new ReviewedRecycleChangedException("The source file identity is unavailable.");
                    var reviewedFile = new FileInfo(source);
                    var length = reviewedFile.Length;
                    var modified = reviewedFile.LastWriteTimeUtc.Ticks;
                    var destination = BuildRecycleDestination(source, clientInstanceId, item.Torrent.Category, cfg, ct, plannedPaths: plannedPaths);
                    plannedPaths.Add(destination);
                    reviewedMoves[source] = (parent, null, 0, 0);
                    var entry = new RecycleEntry(RecycleLedger.Key(clientInstanceId, destination), clientInstanceId, source, destination, DateTimeOffset.UtcNow, "preparing", hash)
                    { StorageRoot = EffectiveRecycleRoot(cfg, clientInstanceId) };
                    planned.Add((entry, parent, sourceIdentity, length, modified));
                }
                await RequireContentScanAsync();
                // The exact ownership observation authorizes all source/destination paths at once.
                // No later file borrows evidence from before a competing storage generation.
                Ledger.PrepareBatch(planned.Select(move => move.Entry).ToArray(), stagingGeneration, ct);
                entries.AddRange(planned.Select(move => move.Entry));
                foreach (var (entry, parent, sourceIdentity, length, modified) in planned)
                {
                    var source = entry.Source; var destination = entry.Destination;
                    void VerifyMove(CancellationToken finalToken)
                    {
                        var file = new FileInfo(source);
                        if (!CurrentClient() || ValidateFileSource(source, cfg) != null
                            || !NativeAliasesStillUnambiguous(inspected, ct: finalToken)
                            || _paths.ValidateLocalPath(destination, EffectiveRecycleRoot(cfg, clientInstanceId)) != null
                            || !CurrentClient() || !stagedOwnership.SourceIsUnchanged(source)
                            || RecycleFileIdentity.ReadBackupIdentity(Path.GetDirectoryName(source)!, directory: true) != parent
                            || RecycleFileIdentity.ReadBackupIdentity(source, directory: false) != sourceIdentity
                            || file.Length != length || file.LastWriteTimeUtc.Ticks != modified
                            || verifyContentSource?.Invoke(source) == false)
                            throw new ReviewedRecycleChangedException("The reviewed source, destination, or client changed during staging.");
                    }
                    void VerifyNativeLayout()
                    {
                        if (!NativeAliasesStillUnambiguous(inspected))
                            throw new ReviewedRecycleChangedException("Native file layout changed before staging.");
                    }
                    try { moved += await MoveToRecycleAsync(source, destination, ct, entry.Key, VerifyMove, VerifyNativeLayout); }
                    catch (RecyclePublishedException)
                    {
                        movedPaths.Add((source, destination));
                        throw;
                    }
                    movedPaths.Add((source, destination));
                    var staged = new FileInfo(destination);
                    reviewedMoves[source] = (parent, RecycleFileIdentity.ReadBackupIdentity(destination, directory: false),
                        staged.Length, staged.LastWriteTimeUtc.Ticks);
                    rejectionPayloadStaged = true;
                }
                ct.ThrowIfCancellationRequested();
                await RequireProtectionAsync(clientInstanceId, hash, ct, expected, stateBeforeOwnedPause, intent, allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
                // Recheck at the dispatch boundary after the final protection/import waits.
                verifyStagedOwnership = async () =>
                {
                    var freshOwnership = await CollectOwnershipAsync();
                    if (!freshOwnership.IsComplete)
                        throw new ReviewedRecycleChangedException("Unable to verify file references after recycling preparation.");
                    var freshTarget = freshOwnership.Torrents.SingleOrDefault(owner => !IsOtherOwner(owner));
                    if (removalOutcome == "not-dispatched" && (freshTarget == null
                        || !Equals(inspected.NativeFileStorageLayout, freshTarget.NativeFileStorageLayout)
                        || !NativeAliasesStillUnambiguous(freshTarget)
                        || !await VerifyNativeAliasesAsync(client, inspected, ct)))
                        throw new ReviewedRecycleChangedException("Native file layout changed after recycling preparation.");
                    var stagedSharing = stagedOwnership.HasOtherFileReference(OtherPaths(freshOwnership));
                    if (!stagedSharing.HasValue)
                        throw new ReviewedRecycleChangedException("Unable to verify file references after recycling preparation.");
                    if (stagedSharing.Value)
                        throw new ReviewedRecycleChangedException("Cannot complete recycling because another torrent now owns a staged source path or physical alias.");
                    ownershipVerifiedAfterStaging = true;
                };
                await RequireProtectionAsync(clientInstanceId, hash, ct, expected, stateBeforeOwnedPause, intent, allowUnconfirmedImport, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
                if (skippedFiles.Any(file => GetRecycleSource(file, cfg) != null))
                    throw new ReviewedRecycleChangedException("A previously missing file appeared during recycling. Refresh inventory before retrying.");
                if (await ReadInspectedPayloadAsync(ct) == null) throw new ReviewedRecycleChangedException(payloadChanged);
                if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                    throw new ReviewedRecycleChangedException("Configuration changed before removal.");
                await RecordQueueDeletionAsync(rejected: false, ct);
                if (!(await SendQueueTrackedDeletionAsync(deleteFiles: false, stateBeforeOwnedPause)).Removed)
                    throw new IOException("Torrent client rejected removal.");
                removalOutcome = "awaiting-observation";
                // Ownership can change during the remote acknowledgment too. A successful
                // record-only removal never authorizes retaining another owner's payload here.
                if (movedPaths.Count > 0) await verifyStagedOwnership();
            }
            catch (Exception ex)
            {
                var removalAttempted = removalOutcome != "not-dispatched";
                var removalRejected = removalOutcome == "rejected";
                var errors = new List<string>();
                foreach (var (source, destination) in movedPaths.AsEnumerable().Reverse())
                {
                    try
                    {
                        if (File.Exists(source) || Directory.Exists(source)) throw new IOException("Source path was recreated; refusing to overwrite it.");
                        var root = cfg.Maintenance.PathMappings.Select(mapping => mapping.LocalPath)
                            .FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate) && _paths.IsSafeDescendant(source, candidate));
                        var reviewed = reviewedMoves[source];
                        void VerifyRestore()
                        {
                            var staged = new FileInfo(destination);
                            if (File.Exists(source) || Directory.Exists(source) || root == null
                                || _paths.ValidateLocalPath(source, root) != null
                                || _paths.ValidateLocalPath(destination, EffectiveRecycleRoot(cfg, clientInstanceId), requireFile: true) != null
                                || RecycleFileIdentity.ReadBackupIdentity(Path.GetDirectoryName(source)!, directory: true) != reviewed.Parent
                                || reviewed.Staged == null || RecycleFileIdentity.ReadBackupIdentity(destination, directory: false) != reviewed.Staged
                                || staged.Length != reviewed.Length || staged.LastWriteTimeUtc.Ticks != reviewed.Modified)
                                throw new ReviewedRecycleChangedException("Original source directory or staged payload changed; refusing an unverified restore.");
                        }
                        VerifyRestore();
                        await RestoreRecycleMoveAsync(destination, source, RecycleLedger.Key(clientInstanceId, destination), VerifyRestore);
                    }
                    catch (Exception rollbackEx)
                    {
                        errors.Add($"Unable to restore {destination} to {source}: {rollbackEx.Message}");
                        _logger.LogError(rollbackEx, "Unable to restore recycled content {Destination} to {Source}", destination, source);
                    }
                }
                var restored = errors.Count == 0;
                var rollbackFailed = !restored;
                foreach (var entry in entries)
                    if (!TryWriteRecycleState(entry with { State = restored && (!removalAttempted || removalRejected) ? "restored" : "needs-recovery" }))
                    {
                        rollbackFailed = true;
                        errors.Add("The recycle recovery manifest could not be updated.");
                    }
                if (pausedForRecycle && restored && (!removalAttempted || removalRejected))
                {
                    var resumed = false;
                    TorrentStateCommands.Dispatch? resumeCommand = null;
                    string? resumeOutcome = null;
                    try
                    {
                        var dispatchResume = observedOwnedPause && !rollbackFailed && (movedPaths.Count == 0 || ownershipVerifiedAfterStaging)
                            ? await RegisteredTorrentClient.PrepareRunningCommandAsync(client, hash, true, CancellationToken.None) : null;
                        var stopped = dispatchResume != null ? await ReadInspectedPayloadAsync(CancellationToken.None) : null;
                        var movedSources = movedPaths.Select(moved => moved.Source).ToHashSet(OrphanReferenceComparer);
                        if (stopped != null && Stopped(stopped) && _scopes != null)
                        {
                            using var scope = _scopes.CreateScope();
                            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                            var seeding = scope.ServiceProvider.GetRequiredService<ISeedingService>();
                            // Verify the exact restored write reservation before the final native and HnR proof.
                            var storageVerified = TorrentStateCommands.StorageDownloadCompleted(stopped) || await SharedStorageGuard.VerifyNativeWriteAsync(db, _config, _registry, client, stopped, CancellationToken.None);
                            // Restoring files does not authorize a native removal action on resume.
                            var proof = await TrackerObservation.ReadResumeProofAsync(client, stopped, CancellationToken.None);
                            var limits = await TorrentProcessor.ResolveNativeLimitsAsync(client, stopped, CancellationToken.None);
                            var latest = await ReadInspectedPayloadAsync(CancellationToken.None);
                            using var resumeFailure = FailureObservation.Begin();
                            resumed = storageVerified && latest != null && Stopped(latest) && await ConfigMutationGuard.AdmitAction(() =>
                            {
                                if (!CurrentClient() || !proof.Allows(db, _config, latest, seeding, DateTimeOffset.UtcNow)
                                    || TorrentProcessor.NativeLimitsBlockResume(latest, limits, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                                    || !localFiles.Where(source => !movedSources.Contains(source)).All(stagedOwnership.SourceIsUnchanged))
                                    return Task.FromResult(false);
                                if (commandDb == null || command == null) return Task.FromResult(false);
                                resumeCommand = TorrentStateCommands.TryAdmitRecycleResume(commandDb, latest, command);
                                if (resumeCommand == null) return Task.FromResult(false);
                                commandOutcomeHandled = true;
                                if (!CurrentClient()) throw new MutationNotDispatchedException("Client or configuration changed before rollback resume.");
                                return dispatchResume!();
                            });
                            if (resumeCommand != null)
                                resumeOutcome = resumed ? "awaiting-observation" : resumeFailure.Failure is { } diagnosis
                                    && TorrentStateCommands.IsDefinitiveRejection(diagnosis) ? "rejected" : "uncertain";
                        }
                        if (!resumed)
                        {
                            if (resumeCommand != null) rollbackFailed = true;
                            errors.Add(resumeOutcome == "uncertain" ? "Content restored; resume outcome is unconfirmed."
                                : "Content restored; resume was deferred or rejected.");
                        }
                    }
                    catch (Exception resumeEx)
                    {
                        if (resumeCommand != null)
                            resumeOutcome = resumeEx is MutationNotDispatchedException ? "not-dispatched" : "uncertain";
                        if (resumeEx is not MutationNotDispatchedException and not ConfigurationBusyException)
                            rollbackFailed = true;
                        errors.Add($"Content restored, but resume failed: {resumeEx.Message}");
                    }
                    if (resumeCommand != null)
                    {
                        try
                        {
                            if (TorrentStateCommands.TryRecordOutcome(commandDb!, resumeCommand, resumeOutcome ?? "uncertain") == null)
                                throw new IOException("Rollback resume receipt changed before recording the native outcome.");
                        }
                        catch (Exception resumeReceiptError)
                        {
                            rollbackFailed = true;
                            errors.Add($"Unable to save the rollback resume outcome: {resumeReceiptError.Message}");
                        }
                    }
                    else if (!resumed) await RetainRecyclePauseAsync();

                    async Task RetainRecyclePauseAsync()
                    {
                        if (_scopes == null || !ReferenceEquals(client, _registry.GetClient(clientInstanceId))) return;
                        try
                        {
                            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                            // A config revision may block resuming, but the acknowledged pause
                            // can still be recorded against its original verified incarnation.
                            var stopped = await ReadInspectedPayloadAsync(deadline.Token, requireCurrentConfiguration: false);
                            if (stopped == null || !Stopped(stopped)) return;
                            using var scope = _scopes.CreateScope();
                            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                            using var transaction = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
                            var key = MaintenancePersistence.Key(clientInstanceId, hash, "routine-pause");
                            var existing = MaintenancePersistence.Read<PauseAttribution>(db, key);
                            if (existing.Owned && !existing.Matches(stopped) && existing.AddedOn >= stopped.AddedOn)
                                throw new IOException("Routine pause attribution belongs to a different or newer torrent incarnation.");
                            MaintenancePersistence.Write(db, key, new PauseAttribution { Owned = true, AddedOn = stopped.AddedOn, EndpointBinding = stopped.EndpointBinding });
                            transaction?.Commit();
                        }
                        catch (Exception ownershipEx)
                        {
                            rollbackFailed = true;
                            errors.Add($"Unable to save the restored torrent's pause: {ownershipEx.Message}");
                        }
                    }
                }
                var uncertain = removalOutcome == "awaiting-observation" ? " Remote removal was acknowledged; file-reference evidence requires recovery."
                    : removalAttempted && !removalRejected ? " Remote removal outcome is uncertain." : "";
                var executionFailed = !removalAttempted && (rollbackFailed || ex is not (ReviewedRecycleChangedException
                    or RemovalBlockedException or MutationNotDispatchedException or ConfigurationBusyException
                    or SqliteWriteBusyException or FileReferenceInspectionDeferredException or OperationCanceledException));
                return new(false, restored, restored ? 0 : moved,
                    $"Recycle failed: {ex.Message}.{uncertain}" + (errors.Count == 0 ? " Moved content restored." : " " + string.Join("; ", errors)),
                    Deferred: !removalAttempted && !executionFailed)
                {
                    NativeDeletionFailed = removalAttempted,
                    ExecutionFailed = executionFailed,
                    VerificationIncomplete = ex is SqliteWriteBusyException or RetiredTorrentClientException
                        || commandDb != null && TorrentStateCommands.PendingCommand(commandDb, expected) is
                        { Kind: TorrentStateCommands.RecyclePause or TorrentStateCommands.RoutineResume, Stage: "uncertain" or "awaiting-observation" or "dispatching" },
                    RemovalDecision = !removalAttempted && ex is RemovalBlockedException blocked ? blocked.Decision : null
                };
            }

            var manifestCommitted = true;
            foreach (var entry in entries)
                manifestCommitted &= TryWriteRecycleState(entry with { State = "committed", RecycledAt = DateTimeOffset.UtcNow });
            return manifestCommitted ? new(true, false, moved)
                : new(false, false, moved, "Removal was acknowledged but recycle recovery manifest could not be committed.")
                { NativeDeletionFailed = true };
        }
        async Task<SafeDeletionResult> RetireProtectedRecordBeforeMovingAsync(string source, TorrentInventory initial,
            Func<Task<TorrentInventory>> inspectOwnership)
        {
            RecycleEntry? entry = null;
            TorrentStateCommands.Dispatch? recycleCommand = null;
            var acknowledged = false;
            long moved = 0;
            try
            {
                // An owned pause can suppress a stock client's tracker evidence. Keep the source in place until
                // the live protection check admits record-only removal and the client acknowledges it.
                var storageGeneration = CurrentStorageGeneration();
                var identity = RecycleFileIdentity.Read(source) ?? throw new IOException("File identity is unavailable.");
                static string ObjectIdentity(string identity) => identity[(identity.LastIndexOf('/') + 1)..];
                var file = new FileInfo(source);
                var length = file.Length;
                var modified = file.LastWriteTimeUtc.Ticks;
                bool IsOriginal(string path, bool sameParent)
                {
                    if (RecycleFileIdentity.Read(path) is not { } current
                        || (sameParent ? current != identity : ObjectIdentity(current) != ObjectIdentity(identity))) return false;
                    var info = new FileInfo(path);
                    return info.Length == length && info.LastWriteTimeUtc.Ticks == modified;
                }
                var ownership = new MappedPayloadReferences([source], ct);
                bool HasOtherFileReference(TorrentInventory inventory) => ownership.HasOtherFileReference(inventory.LocalPathReferences
                    .Where(reference => reference.Value.Any(owner =>
                        !owner.Torrent.ClientInstanceId.Equals(clientInstanceId, StringComparison.OrdinalIgnoreCase)
                        || !SameInspectedPayload(owner.Torrent)))
                    .Select(reference => reference.Key)) != false;

                if (OrphanPathIsReserved(GetRecoveryPaths(null, ct), source))
                    throw new ReviewedRecycleChangedException("The source is already protected by recovery.");
                var destination = BuildRecycleDestination(source, clientInstanceId, expected.Category, cfg, ct);
                if (FreeSpaceService.StorageIdentity(Path.GetDirectoryName(source)!, distinguishMounts: true)
                    != FreeSpaceService.StorageIdentity(Path.GetDirectoryName(destination)!, distinguishMounts: true))
                    return new(false, true, 0,
                        "Protected recycling deferred: source and recycle destination must be on the same mount. The torrent record and payload were not changed.",
                        Deferred: true);
                entry = Ledger.Prepare(clientInstanceId, source, destination, EffectiveRecycleRoot(cfg, clientInstanceId), hash,
                    storageGeneration, verifyGeneration: true, ct: ct);

                var before = await inspectOwnership();
                if (!before.IsComplete || HasOtherFileReference(before)
                    || !before.LocalPathReferences.TryGetValue(source, out var owners) || owners.Count != 1
                    || !IsOriginal(source, sameParent: true))
                    throw new ReviewedRecycleChangedException("The payload or its references changed before record-only removal.");
                recycleCommand = TorrentStateCommands.TryRecordOutcome(commandDb!, command!, "dispatching", TorrentStateCommands.ProtectedRecycle)
                    ?? throw new IOException("Unable to reserve the record-only removal.");
                commandOutcomeHandled = true;
                TorrentInventoryItem? provenSource = null;
                verifyStagedOwnership = async () =>
                {
                    var fresh = await inspectOwnership();
                    var target = fresh.IsComplete && !HasOtherFileReference(fresh)
                        ? fresh.Torrents.SingleOrDefault(item => item.Torrent.ClientInstanceId.Equals(clientInstanceId, StringComparison.OrdinalIgnoreCase)
                            && SameInspectedPayload(item.Torrent)) : null;
                    if (target == null || target.Files.Count != 1
                        || !OrphanReferenceComparer.Equals(source, GetRecycleSource(target.Files[0], cfg))
                        || !IsOriginal(source, sameParent: true) || !await VerifyNativeAliasesAsync(client, target, ct)
                        || !NativeAliasesStillUnambiguous(target))
                        throw new ReviewedRecycleChangedException("The native source or its references changed before protected record removal.");
                    provenSource = target;
                };
                await RequireProtectionAsync(clientInstanceId, hash, ct, expected, intent: intent, configuredQueueRejection: verifyQueueRejection != null, mediaRejection: mediaRejection);
                if (!await ImportPayloadStillMatchesAsync(expected)) throw new ReviewedRecycleChangedException(importPayloadChanged);
                if (!(await SendQueueTrackedDeletionAsync(deleteFiles: false)).Removed)
                    throw new IOException("Torrent client rejected record-only removal.");
                acknowledged = true;
                recycleCommand = TorrentStateCommands.TryRecordOutcome(commandDb!, recycleCommand, "awaiting-observation")
                    ?? throw new IOException("Unable to persist the acknowledged record removal.");

                var finalGeneration = CurrentStorageGeneration();
                var originalVersion = RecycleFileIdentity.ReadVersionedIndependentFile(source);
                var after = await inspectOwnership();
                if (!after.IsComplete || after.Torrents.Any(item =>
                        item.Torrent.ClientInstanceId.Equals(clientInstanceId, StringComparison.OrdinalIgnoreCase)
                        && item.Torrent.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("The target's absence could not be verified after record removal.");
                if (TorrentStateCommands.TryRecordOutcome(commandDb!, recycleCommand, "confirmed") == null)
                    throw new IOException("Unable to persist the verified record removal.");
                if (HasOtherFileReference(after) || after.LocalPathReferences.ContainsKey(source))
                    throw new IOException("The payload acquired another owner after record removal.");
                using var sourceProof = PreparedStorageCheck.Create(ct,
                    (token, snapshot) => StorageReservations(token, excludeRecycleKey: entry.Key, snapshot: snapshot),
                    index => index.CanRemove(source, directory: false) == true);
                using var destinationProof = PreparedStorageCheck.Create(ct,
                    (token, snapshot) => RecycleDestinationOwnership(token, false, entry.Key, snapshot),
                    index => index.CanRemove(destination, directory: false, allowMissing: true) == true);
                using var finalDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                finalDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                ConfigMutationGuard.AdmitAction(() =>
                {
                    if (!_config.IsOperationCurrent() || CurrentStorageGeneration(bounded: true) != finalGeneration
                        || !ReferenceEquals(client, _registry.GetClient(clientInstanceId))
                        || ValidateFileSource(source, cfg) != null || sourceProof?.StillCurrent(finalDeadline.Token) != true
                        || destinationProof?.StillCurrent(finalDeadline.Token) != true
                        || provenSource == null || !NativeAliasesStillUnambiguous(provenSource, ct: finalDeadline.Token)
                        || _paths.ValidateLocalPath(Path.GetDirectoryName(destination)!, ResolveRecycleRoot(cfg)) != null
                        || FreeSpaceService.StorageIdentity(Path.GetDirectoryName(source)!, distinguishMounts: true)
                            != FreeSpaceService.StorageIdentity(Path.GetDirectoryName(destination)!, distinguishMounts: true)
                        || !CurrentClient() || !IsOriginal(source, sameParent: true)
                        || originalVersion != null && RecycleFileIdentity.ReadVersionedIndependentFile(source) != originalVersion
                        || CurrentStorageGeneration(bounded: true) != finalGeneration || finalDeadline.IsCancellationRequested)
                        throw new IOException("The protected payload or destination changed after record removal.");
                    File.Move(source, destination);
                    if (!IsOriginal(destination, sameParent: false))
                    {
                        if (!File.Exists(source) && !Directory.Exists(source)) File.Move(destination, source);
                        throw new IOException("The moved file did not match the reviewed original.");
                    }
                }, finalDeadline.Token);
                moved = length;
                Ledger.Write(entry with { State = "committed", RecycledAt = DateTimeOffset.UtcNow });
                return new(true, false, length);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or DbUpdateException
                or OperationCanceledException or UnauthorizedAccessException or ConfigurationBusyException or Microsoft.Data.Sqlite.SqliteException)
            {
                var manifestFailed = false;
                if (!acknowledged && recycleCommand != null)
                {
                    try { TorrentStateCommands.RecordOutcome(commandDb!, recycleCommand, removalOutcome); }
                    catch (Exception writeError)
                    {
                        manifestFailed = true;
                        _logger.LogWarning(writeError, "Could not record protected recycle outcome for {Hash}", hash);
                    }
                }
                if (entry != null)
                    manifestFailed |= !TryWriteRecycleState(entry with { State = removalOutcome is "not-dispatched" or "rejected" ? "restored" : "needs-recovery" });
                var message = acknowledged ? "Record removal was acknowledged; review both paths before manual recovery."
                    : removalOutcome == "uncertain" ? "Record removal outcome is uncertain; the source was not moved."
                    : "Record removal was not accepted; the source was not moved.";
                return new(false, true, moved, $"{message} {DiagnosticText.Error(ex)}", Deferred: true)
                {
                    RemovalDecision = (ex as RemovalBlockedException)?.Decision,
                    NativeDeletionFailed = removalOutcome != "not-dispatched",
                    ExecutionFailed = removalOutcome == "not-dispatched" && (manifestFailed
                        || ex is not (RemovalBlockedException or ReviewedRecycleChangedException
                        or MutationNotDispatchedException or ConfigurationBusyException or SqliteWriteBusyException or FileReferenceInspectionDeferredException or OperationCanceledException)),
                    VerificationIncomplete = ex is SqliteWriteBusyException or RetiredTorrentClientException
                };
            }
        }
    }

    private string? GetRecycleSource(TorrentFileInventoryItem file, TorrentClientInstanceConfig cfg)
    {
        if (file.PossibleClientPaths != null)
            return NativeFileStoragePaths.VerifiedLocalSource(file);
        var source = file.LocalPath ?? throw new IOException("No validated local path is available for a torrent file.");
        if (!file.ExpectedMissing) return source;

        var mapping = _paths.Resolve(file.ClientPath, cfg.Maintenance.PathMappings);
        if (mapping.LocalRoot is not { } root)
            throw new IOException("An expected torrent path no longer has a usable mapping.");
        var issue = _paths.ValidateLocalPath(source, root, requireFile: true);
        if (issue == "missing-file" && !Directory.Exists(source)) return null;
        if (issue != null) throw new IOException($"An expected torrent path is no longer safe: {source}");
        return source;
    }

    private bool TryWriteRecycleState(RecycleEntry entry)
    {
        try { Ledger.Write(entry); return true; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not record recycle state {State} for {Client}/{Hash}: {Source} -> {Destination}",
                entry.State, entry.ClientInstanceId, entry.TorrentHash, entry.Source, entry.Destination);
        }
        return false;
    }

    // Native delete unlinks this torrent's file names, not an ownership graph. Never infer
    // storage independence across clients or aliases. A single sole torrent has no other
    // configured torrent owner and needs no local mapping for a native unlink.
    private async Task<bool?> CanDeleteNativeContentAsync(TorrentInfo expected, bool requireMapped, CancellationToken ct,
        Action<IReadOnlyList<string>> capturePaths, Action<TorrentInventoryItem> captureAliasTarget, Action<string> captureFailure,
        Action<MappedPayloadReferences.ReservationScope> captureSmbScope, Action<NativeReferenceProof> captureSmbReferences)
    {
        bool? Unknown(string reason) { captureFailure(reason); return null; }
        var configured = _config.GetAllTorrentClients().Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Host)
            && pair.Value.Host != "CHANGE_ME").ToArray();
        var nativeOnly = !requireMapped && configured.Length == 1 && configured[0].Value.Maintenance.PathMappings.Count == 0;
        var flags = nativeOnly
            ? InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.NativeOwnership
            : FileOwnership;
        var inventory = await _inventory.CollectAsync(configured.ToDictionary(pair => pair.Key, _ => flags,
            StringComparer.OrdinalIgnoreCase), ct);
        bool Target(TorrentInventoryItem item) => item.Torrent.ClientInstanceId.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
            && item.Torrent.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)
            && item.Torrent.AddedOn == expected.AddedOn && item.Torrent.EndpointBinding == expected.EndpointBinding;
        var target = inventory.Torrents.SingleOrDefault(Target);
        var nativeEndpointLocal = nativeOnly && IsLocalTorrentEndpoint(configured[0].Value.Host);
        string ReferenceDiagnostics() => string.Join(", ", inventory.Diagnostics.GroupBy(d => d.Code, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal).Take(8).Select(group => group.Key + ": " + group.Count()));
        if (target == null) return Unknown("The exact torrent incarnation was not present in the reference inspection.");
        if (!target.FilesComplete) return Unknown("The target's native file vector is incomplete (" + ReferenceDiagnostics() + ").");
        if (target.Files.Any(file => file.NativePathAmbiguous && (!nativeOnly || nativeEndpointLocal || file.File.Priority == 0)))
            return Unknown("The target has ambiguous native file aliases.");
        if (!SeedingService.SameRemovalCandidate(expected, target.Torrent))
            return Unknown("The target's native state, activity, or payload identity changed during file-reference inspection.");

        captureAliasTarget(target);
        static IEnumerable<string> NativePaths(TorrentInventoryItem item)
            => item.Files.SelectMany(file => file.PossibleClientPaths ?? new[] { file.ClientPath, file.ClientPath + ".!qB" })
                .Concat(item.NativePathReservations).Distinct(StringComparer.Ordinal);
        static string? NativeKey(string raw) => NativeClientPath.TryNormalize(raw, out var path)
            ? string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries)).Normalize() : null;
        var nativeKeys = NativePaths(target).Select(NativeKey).ToArray();
        if (nativeKeys.Length == 0 || nativeKeys.Any(key => key == null)) return Unknown("The target's native paths could not be normalized.");
        var targetNativePaths = nativeKeys.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (inventory.Torrents.Where(other => !Target(other) && other.FilesComplete
                && other.Torrent.ClientInstanceId.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase))
            .SelectMany(NativePaths).Select(NativeKey).OfType<string>()
            .Any(targetNativePaths.Contains))
            return false;

        if (nativeOnly)
        {
            // Unmapped remote paths have no proven local spelling. A same-host client does:
            // inspect native files and qBittorrent's derived names before the sole-owner shortcut.
            if (nativeEndpointLocal)
            {
                var nativePaths = NativePaths(target).ToList();
                if (!NativeAliasesStillUnambiguous(target, nativeEndpointLocal: true)) return Unknown("Native aliases could not be independently verified.");
                if (expected.Hash.Length > 0 && expected.Hash.All(char.IsAsciiHexDigit))
                {
                    if (!TorrentInventoryService.TryResolveStorageRoot(target.Torrent, target.Files.Select(file => file.File).ToArray(), out var actualRoot)) return Unknown("The exact native storage root could not be identified.");
                    var hash = expected.Hash.ToLowerInvariant();
                    nativePaths.AddRange((hash.Length > 40 ? new[] { hash, hash[..40] } : new[] { hash })
                        .Select(value => Path.Combine(actualRoot, "." + value + ".parts")));
                }
                if (nativePaths.Any(path => !Path.IsPathFullyQualified(path))) return Unknown("A native path is not a complete local path.");
                var storage = CanMutatePayload(nativePaths, ct, allowMissing: true);
                if (storage == null) return Unknown("Native storage safety could not be verified.");
                if (storage == false) return false;
                capturePaths(nativePaths);
            }
            return inventory.IsComplete && inventory.Torrents.Count == 1 ? true : Unknown("Unmapped native storage does not establish a sole independent payload (" + ReferenceDiagnostics() + ").");
        }

        var targetPaths = inventory.LocalPathReferences.Where(reference => reference.Value.Any(Target))
            .Select(reference => reference.Key).ToArray();
        var otherPaths = inventory.LocalPathReferences.Where(reference => reference.Value.Any(owner => !Target(owner) && owner.FilesComplete))
            .Select(reference => reference.Key).ToArray();
        var targetAliases = targetPaths.Select(OrphanReferenceKey).ToHashSet(OrphanReferenceComparer);
        if (otherPaths.Any(path => targetAliases.Contains(OrphanReferenceKey(path)))) return false;
        if (!inventory.IsComplete) return Unknown("Global file-reference inventory is incomplete (" + ReferenceDiagnostics() + ").");
        if (target.Files.Any(file => file.ExpectedLocalPath == null)) return Unknown("A target file does not have a verified local mapping.");
        // Native deletion may use the same verified single-share SMB identities as
        // maintenance/orphan safety, but only when every possible native reference
        // belongs to that current share. Mixed or unsupported mounts stay blocked.
        // The entire reference set must be checked, not retried from its first
        // entry indefinitely on a large share. Scale the bounded budget with the
        // number of aliases and cap parallel SMB reads in ReservationsOverlap.
        var smbBudget = TimeSpan.FromSeconds(Math.Clamp(60 + Math.Ceiling((targetPaths.Length + (double)otherPaths.Length) / 200), 180, 600));
        var smbScope = new MappedPayloadReferences.ReservationScope(targetPaths.Concat(otherPaths), ct, smbBudget,
            allowSmb: true, smbResolver: NativeSmbMountResolver);
        var smb = smbScope.HasVerifiedSmbShare;
        var reserved = CanMutatePayload(targetPaths, ct, allowMissing: true, allowSmb: smb);
        if (reserved == null) return Unknown("The target's local storage reservation could not be verified.");
        if (reserved == false) return false;
        capturePaths(targetPaths);
        if (smb)
        {
            var targetReservations = ReadSmbTargetReservations(smbScope, targetPaths, ct, requireIndependent: false);
            var overlaps = inventory.Torrents.Where(other => !Target(other)
                && CouldOverlapSmbNamespace(other, targetPaths)).Select(other => NativeReferenceProof.Key(other.Torrent)).ToHashSet();
            var proof = targetReservations == null ? null : NativeReferenceProof.Capture(inventory, overlaps, targetReservations);
            if (proof == null) return Unknown("The verified native reference inventory could not be captured.");
            captureSmbScope(smbScope);
            captureSmbReferences(proof);
        }
        if (inventory.Torrents.Count == 1) return !smb || smbScope.IsCurrent() ? true : Unknown("The verified SMB storage scope changed.");

        string? referenceFailure = null;
        var shared = smb
            ? MappedPayloadReferences.ReservationsOverlap(targetPaths, otherPaths, ct, timeBudget: smbBudget, allowSmb: true,
                reportUnknown: reason => referenceFailure = reason, parallelSmb: true)
            : new MappedPayloadReferences(targetPaths, ct).HasOtherFileReference(otherPaths);
        if (smb && !smbScope.IsCurrent()) return Unknown("The verified SMB storage scope changed.");
        return shared.HasValue ? !shared.Value : Unknown(referenceFailure ?? "Physical file-reference identity could not be verified.");
    }

    private bool CouldOverlapSmbNamespace(TorrentInventoryItem other, IReadOnlyList<string> targets)
    {
        if (_config.GetTorrentClient(other.Torrent.ClientInstanceId) is not { } settings
            || !TorrentInventoryService.TryResolveStorageRoot(other.Torrent, other.Files.Select(file => file.File).ToArray(), out var actual))
            return true;
        var mappings = settings.Maintenance.PathMappings;
        var windows = NativeClientPath.IsWindows(actual);
        static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Normalize();
        static bool Within(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        bool Overlaps(string nativePath, bool directory)
        {
            if (_paths.Resolve(nativePath, mappings).LocalPath is not { } local) return true;
            var mapped = Normal(local);
            if (targets.Select(Normal).Any(target => directory ? Within(target, mapped) || Within(mapped, target)
                : target.Equals(mapped, StringComparison.OrdinalIgnoreCase))) return true;
            if (!directory) return false;
            // A more-specific mapping inside another torrent's possible namespace
            // may land anywhere on the same SMB share.
            if (!NativeClientPath.TryNormalize(nativePath, out var prefix)) return true;
            foreach (var mapping in mappings)
                if (NativeClientPath.IsWindows(mapping.ClientPath) == windows
                    && NativeClientPath.TryNormalize(mapping.ClientPath, out var nested)
                    && NativeClientPath.MatchesNormalizedPrefix(nested, prefix, windows)
                    && (_paths.Resolve(mapping.ClientPath, mappings).LocalPath is not { } destination
                        || targets.Select(Normal).Any(target => Within(target, Normal(destination)) || Within(Normal(destination), target))))
                    return true;
            return false;
        }
        try
        {
            var roots = new[] { actual, other.Torrent.SavePath, other.Torrent.ReportedDownloadPath }
                .Where(root => !string.IsNullOrWhiteSpace(root)).Cast<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (other.Files.Count == 1 && !other.Torrent.HasVerifiedNoContentPath)
            {
                var file = other.Files[0].File;
                var all = new TorrentFileRecord { Name = file.Name, Index = file.Index, Size = file.Size, Priority = 1, Progress = file.Progress };
                return roots.Any(root => NativeFileStoragePaths.Resolve(root, all, null) is not { } paths
                    || paths.Possible.Any(path => Overlaps(path, directory: false)));
            }
            if (!NativeClientPath.TryNormalize(actual, out var storage)) return true;
            var suffix = "";
            if (!other.Torrent.HasVerifiedNoContentPath)
            {
                if (!NativeClientPath.TryNormalize(other.Torrent.ContentPath, out var content)
                    || !NativeClientPath.MatchesNormalizedPrefix(content, storage, windows)) return true;
                suffix = content[storage.Length..].TrimStart('/');
            }
            return roots.Any(root => suffix.Length == 0 ? Overlaps(root, directory: true)
                : !NativeClientPath.TryJoin(root, suffix, out var possible) || Overlaps(possible, directory: true));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return true; }
    }

    // Keep only a compact digest and native identity per torrent during the
    // expensive physical inspection, then re-read native membership and file
    // destinations without repeating local SMB filesystem enumeration.
    private sealed record NativeReferenceProof(HashSet<string> Clients, Dictionary<string, string> Bindings,
        Dictionary<(string Client, string Hash), (TorrentInfo Torrent, string Digest, string FileDigest, NativeFileStorageLayout? Layout)> References,
        HashSet<(string Client, string Hash)> Targeted,
        Dictionary<string, (string? Object, string? Entry, uint? Links, ulong? Size)> TargetReservations)
    {
        internal static (string Client, string Hash) Key(TorrentInfo torrent) => (torrent.ClientInstanceId.ToUpperInvariant(), torrent.Hash.ToUpperInvariant());

        private static string Digest(TorrentInventoryItem item) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                item.NativeFileStorageLayout,
                Reservations = item.NativePathReservations.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
                Files = item.Files.OrderBy(file => file.File.Index).Select(file => new
                {
                    file.File.Index,
                    file.File.Name,
                    file.File.Size,
                    file.File.Priority,
                    file.ClientPath,
                    Possible = file.PossibleClientPaths?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                })
            })));

        internal static string FileDigest(IEnumerable<TorrentFileRecord> files) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(files.OrderBy(file => file.Index).Select(file => new
            { file.Index, file.Name, file.Size, file.Priority }))));

        internal static NativeReferenceProof? Capture(TorrentInventory inventory, HashSet<(string, string)> targeted,
            Dictionary<string, (string? Object, string? Entry, uint? Links, ulong? Size)> targetReservations)
        {
            if (!inventory.IsComplete || inventory.ScopedExcludedReferences.Count != 0) return null;
            var references = new Dictionary<(string, string), (TorrentInfo, string, string, NativeFileStorageLayout?)>();
            foreach (var item in inventory.Torrents)
                if (!item.FilesComplete || !references.TryAdd(Key(item.Torrent), (item.Torrent, Digest(item),
                    FileDigest(item.Files.Select(file => file.File)), item.NativeFileStorageLayout))) return null;
            return new(new(inventory.InspectedClients, StringComparer.OrdinalIgnoreCase),
                new(inventory.InspectedEndpointBindings, StringComparer.OrdinalIgnoreCase), references, targeted, targetReservations);
        }

        internal bool MatchesTargets(Dictionary<string, (string? Object, string? Entry, uint? Links, ulong? Size)> current)
            => current.Count == TargetReservations.Count && TargetReservations.All(pair => current.TryGetValue(pair.Key, out var value)
                && value == pair.Value);

        internal bool Matches(TorrentInventory inventory)
            => inventory.IsComplete && inventory.ScopedExcludedReferences.Count == 0
                && Clients.SetEquals(inventory.InspectedClients) && inventory.InspectedEndpointBindings.Count == Bindings.Count
                && Bindings.All(pair => inventory.InspectedEndpointBindings.TryGetValue(pair.Key, out var value) && value == pair.Value)
                && inventory.Torrents.Count == References.Count
                && inventory.Torrents.Select(item => Key(item.Torrent)).Distinct().Count() == References.Count
                && inventory.Torrents.All(item => item.FilesComplete && References.TryGetValue(Key(item.Torrent), out var prior)
                    && TorrentInventoryService.MatchesPayloadObservation(prior.Torrent, item.Torrent) && prior.Digest == Digest(item));
    }

    private static bool SmbTargetsStillIndependent(MappedPayloadReferences.ReservationScope scope, IReadOnlyList<string> paths, CancellationToken ct)
        => ReadSmbTargetReservations(scope, paths, ct) != null;

    private static Dictionary<string, (string? Object, string? Entry, uint? Links, ulong? Size)>? ReadSmbTargetReservations(
        MappedPayloadReferences.ReservationScope scope, IReadOnlyList<string> paths, CancellationToken ct, bool requireIndependent = true)
    {
        if (scope.SmbMount is not { } mount) return null;
        var result = new Dictionary<string, (string?, string?, uint?, ulong?)>(StringComparer.Ordinal);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var budget = OrphanReferenceIndex.SmbInspectionBudget(paths.Count);
        try
        {
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                if (clock.Elapsed > budget) return null;
                var reservation = RootHardlinkInspector.ReadVerifiedReservation(path, mount.MountPoint, smb: true);
                if (requireIndependent && reservation.Object != null && reservation.Links != 1) return null;
                result[path] = reservation;
            }
            ct.ThrowIfCancellationRequested();
            return clock.Elapsed <= budget && scope.IsCurrent() ? result : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private async Task<bool> VerifyTargetedNativeReferencesAsync(NativeReferenceProof proof, CancellationToken ct)
    {
        foreach (var group in proof.Targeted.GroupBy(key => key.Client))
        {
            var clientId = proof.References[group.First()].Torrent.ClientInstanceId;
            if (_registry.GetClient(clientId) is not { } client) return false;
            foreach (var batch in group.Chunk(4))
            {
                var checks = await Task.WhenAll(batch.Select(async key =>
                {
                    var prior = proof.References[key];
                    var files = await client.GetTorrentFilesAsync(prior.Torrent.Hash, ct);
                    return NativeReferenceProof.FileDigest(files) == prior.FileDigest;
                }));
                if (checks.Any(check => !check)) return false;
            }
            var layouts = group.Select(key => proof.References[key].Layout).OfType<NativeFileStorageLayout>().Distinct().ToArray();
            if (layouts.Length > 1 || layouts.Length == 1 && !Equals(layouts[0], await client.GetNativeFileStorageLayoutAsync(ct))) return false;
            if (!ReferenceEquals(client, _registry.GetClient(clientId))) return false;
        }
        return true;
    }

    private async Task<bool> VerifyNativeReferencesAsync(NativeReferenceProof proof, CancellationToken ct)
    {
        var configured = _config.GetAllTorrentClients().Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Host)
            && pair.Value.Host != "CHANGE_ME").ToDictionary(pair => pair.Key,
            _ => InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.NativeOwnership, StringComparer.OrdinalIgnoreCase);
        return proof.Clients.SetEquals(configured.Keys) && proof.Matches(await _inventory.CollectAsync(configured, ct));
    }

    private async Task<TorrentInfo?> FenceNativeMembershipAsync(NativeReferenceProof proof, TorrentInfo target,
        TorrentRemovalIntent intent, bool registrationLossRetirement, CancellationToken ct)
    {
        var configured = _config.GetAllTorrentClients().Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Host)
            && pair.Value.Host != "CHANGE_ME").Select(pair => pair.Key).ToArray();
        if (!proof.Clients.SetEquals(configured)) return null;
        TorrentInfo? currentTarget = null;
        var seen = new HashSet<(string, string)>();
        var sources = new Dictionary<string, ITorrentClient>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in configured)
        {
            ct.ThrowIfCancellationRequested();
            if (_registry.GetClient(id) is not { } client || _config.GetTorrentClient(id) is not { Disabled: false }) return null;
            if (proof.Bindings.TryGetValue(id, out var binding)
                && (client is not RegisteredTorrentClient registered || registered.EndpointBinding != binding)) return null;
            sources.Add(id, client);
            foreach (var current in await client.GetTorrentsAsync(cancellationToken: ct))
            {
                var key = (id.ToUpperInvariant(), current.Hash.ToUpperInvariant());
                if (!seen.Add(key) || !proof.References.TryGetValue(key, out var prior)
                    || !TorrentInventoryService.MatchesPayloadObservation(prior.Torrent, current)
                    || prior.Torrent.Category != current.Category) return null;
                if (id.Equals(target.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                    && current.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    current.ClientInstanceId = id;
                    var verified = await SeedingService.ValidateRemovalTargetAsync(_config, _registry, client, target, current,
                        intent, registrationLossRetirement, ct);
                    if (verified == null || verified.Tracker != target.Tracker) return null;
                    currentTarget = verified;
                }
            }
        }
        return seen.Count == proof.References.Count && _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
            && sources.All(pair => ReferenceEquals(_registry.GetClient(pair.Key), pair.Value)) ? currentTarget : null;
    }

    private static async Task<bool> VerifyNativeAliasesAsync(ITorrentClient client, TorrentInventoryItem expected, CancellationToken ct)
    {
        try
        {
            if (expected.Files.Any(file => file.PossibleClientPaths != null && NativeFileStoragePaths.RequiresLayout(file.File))
                && !Equals(expected.NativeFileStorageLayout, await client.GetNativeFileStorageLayoutAsync(ct))) return false;
            var files = await client.GetTorrentFilesAsync(expected.Torrent.Hash, ct);
            if (files.Count != expected.Files.Count) return false;
            var byIndex = files.ToLookup(file => file.Index);
            return expected.Files.All(file => byIndex[file.File.Index].SingleOrDefault() is { } current
                && current.Name == file.File.Name && current.Size == file.File.Size && current.Priority == file.File.Priority
                && (file.PossibleClientPaths == null || current.Progress == file.File.Progress && current.IsSeed == file.File.IsSeed));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    private static bool NativeAliasesStillUnambiguous(TorrentInventoryItem item, bool nativeEndpointLocal = false, CancellationToken ct = default)
    {
        try
        {
            foreach (var file in item.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (file.PossibleLocalPaths != null)
                {
                    if (NativeFileStoragePaths.VerifiedLocalSource(file) != null && file.ExpectedMissing) return false;
                }
                else if (nativeEndpointLocal && file.PossibleClientPaths != null)
                {
                    if (file.PossibleClientPaths.Any(path => !Path.IsPathFullyQualified(path))) return false;
                    var existing = NativeFileStoragePaths.InspectExisting(file.PossibleClientPaths, file.ClientPath, StringComparer.Ordinal);
                    if (existing.Length > 1 || existing.Length == 1 && existing[0] != file.ClientPath) return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    internal static bool IsLocalTorrentEndpoint(string configured)
    {
        if (!Uri.TryCreate(configured.Contains("://", StringComparison.Ordinal) ? configured : "http://" + configured,
                UriKind.Absolute, out var address)) return false;
        if (address.IsLoopback || address.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return true;
        return System.Net.IPAddress.TryParse(address.Host, out var ip)
            && System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
                adapter.GetIPProperties().UnicastAddresses.Any(local => local.Address.Equals(ip)));
    }

    private string? CurrentStorageGeneration(bool bounded = false)
    {
        using var scope = _scopes?.CreateScope();
        var db = scope?.ServiceProvider.GetService<TorrentarrDbContext>();
        if (db == null || !bounded || !db.Database.IsSqlite()) return db == null ? null : SharedStorageGuard.StorageGeneration(db);
        var before = db.Database.GetCommandTimeout();
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection();
        var previousDefault = connection.DefaultTimeout;
        db.Database.SetCommandTimeout(1); connection.DefaultTimeout = 1;
        try { return SharedStorageGuard.StorageGeneration(db); }
        finally { db.Database.SetCommandTimeout(before); connection.DefaultTimeout = previousDefault; }
    }

    private bool ExecuteLocalRemoval(string client, string path, string? generation, Action mutation, CancellationToken ct, Func<CancellationToken, bool>? stillCurrent = null)
    {
        using var scope = _scopes?.CreateScope();
        var db = scope?.ServiceProvider.GetService<TorrentarrDbContext>();
        if (db == null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            return ConfigMutationGuard.AdmitAction(() =>
            {
                if (!_config.IsOperationCurrent() || stillCurrent?.Invoke(deadline.Token) == false || deadline.IsCancellationRequested) return false;
                mutation(); return true;
            }, deadline.Token);
        }
        return SharedStorageGuard.ExecuteLocalRemoval(db, _config, _registry, client, path, generation, mutation, ct, stillCurrent);
    }

    private IReadOnlyList<string> ProjectionProtectedPaths()
    {
        using var scope = _scopes?.CreateScope();
        var db = scope?.ServiceProvider.GetService<TorrentarrDbContext>();
        return db == null ? [] : SharedStorageGuard.LocalProjectionProtection(db, _config, _registry);
    }

    private OrphanReferenceIndex StorageReservations(CancellationToken ct, bool includeRecycleStorage = true, bool allowSmb = false,
        string? excludeRecycleKey = null, OrphanReferenceIndex.ReservationSnapshot? snapshot = null)
    {
        var recovery = includeRecycleStorage ? RecycleReservationPaths(ct, excludeRecycleKey, snapshot).ToArray() : [];
        var reserved = (includeRecycleStorage ? AutomationStoragePaths(_config) : ApplicationStoragePaths(_config))
            .Concat(recovery).Concat(ProjectionProtectedPaths());
        return new OrphanReferenceIndex(new TorrentInventory(), ct, reserved, allowSmb, snapshot: snapshot, payloadReservations: recovery);
    }

    private bool? CanMutatePayload(IEnumerable<string> paths, CancellationToken ct, bool allowMissing = false,
        bool includeRecycleStorage = true, bool directory = false, bool allowSmb = false, string? excludeRecycleKey = null)
    {
        var reserved = StorageReservations(ct, includeRecycleStorage, allowSmb, excludeRecycleKey);
        var verified = true;
        foreach (var path in paths)
        {
            var allowed = reserved.CanRemove(path, directory, allowMissing);
            if (allowed == false) return false;
            if (allowed != true) verified = false;
        }
        return verified ? true : null;
    }

    private bool CanStageRecycleDestination(string destination, CancellationToken ct, bool allowSmb = false, string? excludeRecycleKey = null)
        => RecycleDestinationOwnership(ct, allowSmb, excludeRecycleKey).CanRemove(destination, directory: false, allowMissing: true) == true;

    private OrphanReferenceIndex RecycleDestinationOwnership(CancellationToken ct, bool allowSmb, string? excludeRecycleKey,
        OrphanReferenceIndex.ReservationSnapshot? snapshot = null)
    {
        var entries = Ledger.ReadProtectiveEntries(excludeRecycleKey, ct, snapshot == null ? null : snapshot.RetirementFences.Add);
        var recovery = entries.SelectMany(RecycleReservationReferences.ActivePaths).Concat(ResidualRetiredPaths(entries, ct, snapshot)).ToArray();
        var reserved = ApplicationStoragePaths(_config).Concat(recovery).Concat(ProjectionProtectedPaths());
        return new OrphanReferenceIndex(new TorrentInventory(), ct, reserved, allowSmb, snapshot: snapshot, payloadReservations: recovery);
    }

    private async Task RequireProtectionAsync(string instanceId, string hash, CancellationToken ct, TorrentInfo expected,
        string? stateBeforeOwnedPause = null, TorrentRemovalIntent intent = TorrentRemovalIntent.SeedingLimit, bool allowUnconfirmedImport = false, bool configuredQueueRejection = false, bool mediaRejection = false)
    {
        var decision = await ProtectionDecisionAsync(instanceId, hash, ct, expected, stateBeforeOwnedPause, intent, allowUnconfirmedImport: allowUnconfirmedImport, configuredQueueRejection: configuredQueueRejection, mediaRejection: mediaRejection);
        if (!decision.Allowed) throw new RemovalBlockedException(decision);
    }

    private sealed class RemovalBlockedException(RemovalDecision decision) : IOException(decision.Reason)
    {
        public RemovalDecision Decision { get; } = decision;
    }

    private async Task<RemovalDecision> ProtectionDecisionAsync(string instanceId, string hash, CancellationToken ct, TorrentInfo? expected = null,
        string? stateBeforeOwnedPause = null, TorrentRemovalIntent intent = TorrentRemovalIntent.SeedingLimit, bool ownedFileCleanup = false,
        bool allowUnconfirmedImport = false, bool configuredQueueRejection = false, bool mediaRejection = false, Action<TorrentInfo>? captureAuthorizedTarget = null)
    {
        RemovalDecision Block(string code, string reason, string next) => new([new(code, DiagnosticText.Safe(reason), next)]);
        if (_scopes == null) return Block("removal.services-unavailable", "No service scope factory is registered for final protection checks", "Restore seeding/protection service registration.");
        if (!_config.IsOperationCurrent()) return Block("config.pending", $"Applied revision={_config.Revision}; accepted={_config.LatestRevision}", "Wait for configuration activation.");
        if (_config.GetTorrentClient(instanceId)?.Disabled != false) return Block("client.disabled", $"Client '{instanceId}' is disabled or unconfigured", "Enable/configure this client.");
        try
        {
            var client = _registry.GetClient(instanceId);
            if (client == null) return Block("client.disconnected", $"Client '{instanceId}' has no active connection", "Reconnect the client.");
            using var scope = _scopes.CreateScope();
            var seeding = scope.ServiceProvider.GetRequiredService<ISeedingService>();
            var expectedObservedAt = expected?.ObservedAtUnixSeconds ?? 0;
            long readStartedAt = 0, readCompletedAt = 0;
            async Task<TorrentInfo?> ReadCurrentAsync()
            {
                readStartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var observed = (await ReadObservedInventoryAsync(instanceId, client, ct))
                    .FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
                readCompletedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                return observed;
            }

            var current = await ReadCurrentAsync();
            if (current?.IsAutomationExcluded() == true) return Block("torrent.protected-tag", "Torrent is excluded from automation", "Review the torrent’s tags in qBittorrent.");
            if (current == null) return Block("torrent.missing", $"Torrent '{hash}' no longer exists on '{instanceId}'", "Refresh the torrent list; no deletion was sent.");
            current.ClientInstanceId = instanceId;
            if (ConfigValidationHelper.IsConflictingSpecialCategory(_config, current.Category))
                return Block("config.special-category-conflict", "The torrent category has conflicting processing roles.", "Assign distinct native category names in Config and wait for a fresh scan.");
            if (!SeedingService.HasConsistentRemovalProgress(current, intent)
                || expected != null && !SeedingService.HasConsistentRemovalProgress(expected, intent))
                return Block("torrent.invalid-evidence", "Progress and remaining bytes do not establish a consistent complete or incomplete payload.", "Wait for a complete fresh client sample.");
            var rescueDb = scope.ServiceProvider.GetService<TorrentarrDbContext>();
            if (rescueDb != null && ArrImportService.HasPendingSecondaryQueueAttribution(rescueDb, current))
                return Block("import.queue-attribution", "A related Arr queue action or its attribution is unresolved.",
                    "Restore the affected Arr and verify its download-client route and queue outcome.");
            if (rescueDb == null && _config.ArrInstances.Values.Any(arr => arr.Torrent.RescueBlockedImports
                && CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, current)))
                return Block("import.rescue-unavailable", "Import rescue evidence is unavailable", "Restore the database service before automatic removal.");
            if (!allowUnconfirmedImport && rescueDb != null && FailedTorrentReceipt.BlocksRemoval(rescueDb, current))
                return Block("torrent.failed-category", "A failed category move protects this torrent", "Review the saved move and Arr queue outcome.");
            if (intent == TorrentRemovalIntent.OrphanedCompletedQueue)
            {
                if (rescueDb == null || !ArrImportService.OrphanImportClaimsInactive(rescueDb, current))
                    return Block("import.orphan-active", "An import or its durable outcome is still unresolved.", "Wait for import reconciliation before orphan retirement.");
            }
            else if (!allowUnconfirmedImport && rescueDb != null && ImportRescueReceipt.BlocksRemoval(rescueDb, current, intent, configuredQueueRejection: configuredQueueRejection, mediaRejection: mediaRejection))
                return Block("import.rescue", "Import rescue is pending or this failed outcome has already been rescued", "Wait for reconciliation and preserve confirmed imports from failed outcomes.");
            if (allowUnconfirmedImport)
            {
                var arr = _config.ArrInstances.Values.SingleOrDefault(a => CategoryRoutingHelper.MatchesArrProcessingRoute(_config, a, current));
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (arr is not { Managed: true, SearchOnly: false, Torrent.RequireImportConfirmationBeforeRemoval: false }
                    || intent != RetirementGuard.Intent(_config, current))
                    return Block("import.confirmation-required", "The owning integration does not allow this removal before import confirmation.", "Review the integration's import and removal settings.");
                if (expected == null || !SeedingService.SameRemovalCandidate(expected, current)
                    || current.Progress != 1 || current.ObservedAmountLeft != 0 || current.CompletionOn <= 0
                    || now - current.CompletionOn < 60 || !SeedingService.IsUploadingState(current.State))
                    return Block("import.torrent-not-ready", "The completed torrent is in its import grace period or has changed.", "Wait for a fresh scan.");
                if (rescueDb == null || await HasUnconfirmedRemovalHoldAsync(rescueDb, current, intent, now, ct)
                    || !await ArrImportService.IsImportInactiveAsync(_config, arr, current, ct, includeSecondary: true, registry: _registry))
                    return Block("import.active", "An import may still be using this torrent's files.", "Wait for import reconciliation and a fresh Arr queue read.");
                current = await ReadCurrentAsync();
                if (current == null || !SeedingService.SameRemovalCandidate(expected, current)
                    || current.ObservedAmountLeft != 0 || current.CompletionOn != expected.CompletionOn)
                    return Block("torrent.changed", "The torrent changed while checking Arr's queue.", "Wait for a fresh scan.");
                current.ClientInstanceId = instanceId;
                if (MaintenanceRecovery.BlocksAutomaticRemoval(rescueDb, current, _config.GetTorrentClient(instanceId)!.Maintenance.ErrorRecovery))
                    return Block("torrent.recovery", "The torrent is protected by recovery.", "Wait for recovery to complete.");
            }
            if (ownedFileCleanup)
            {
                var db = scope.ServiceProvider.GetService<TorrentarrDbContext>();
                if (db == null || MaintenanceRecovery.BlocksAutomaticRemoval(db, current, _config.GetTorrentClient(instanceId)!.Maintenance.ErrorRecovery))
                    return Block("torrent.recovery", "Owned files are protected by recovery or recovery evidence is unavailable", "Complete recovery before excluded-file cleanup.");
            }
            if (expected != null && !SeedingService.SameRemovalCandidate(expected, current))
                return Block("torrent.changed", SeedingService.DescribeRemovalChanges(expected, current), "Wait for a fresh evaluation of the changed torrent.");
            if (expected != null && expectedObservedAt > 0)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var maxAge = 2 * (_config.GetTorrentClient(instanceId)?.TorrentScanIntervalSeconds ?? 30);
                if (expectedObservedAt > now || readCompletedAt < readStartedAt
                    || readCompletedAt > now || now - readStartedAt > maxAge)
                    return Block("torrent.download-stale", "The final torrent refresh did not provide timely stall evidence.",
                        "Wait for a fresh stall evaluation.");
                // The old timestamp identifies the worker's observation, not the current snapshot.
                // Keep its identity/counters fence and reevaluate the trigger with fresh live evidence.
                if (expected.ObservedDownloaded != current.ObservedDownloaded || expected.ObservedAmountLeft != current.ObservedAmountLeft)
                    return Block("torrent.download-changed", "The torrent's downloaded or remaining bytes changed during authorization.", "Wait for a fresh stall evaluation.");
            }
            current.ObservedAtUnixSeconds = readStartedAt;
            if (stateBeforeOwnedPause != null && (SeedingService.IsStalledUploadState(stateBeforeOwnedPause)
                || StalledUploadTracker.CanObserveDisconnected(current, stateBeforeOwnedPause) || intent == TorrentRemovalIntent.StalledDownload))
            {
                current.ObservedRetirementState = current.State;
                current.State = stateBeforeOwnedPause;
            }
            var decision = await seeding.EvaluateRemovalAsync(current, intent, ct);
            if (allowUnconfirmedImport && decision?.Allowed == true
                && (!_config.IsOperationCurrent()
                    || await HasUnconfirmedRemovalHoldAsync(rescueDb!, current, intent, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct)))
                return Block("import.changed", "Import or retention evidence changed during removal authorization.", "Wait for a fresh scan.");
            if (allowUnconfirmedImport && decision == null)
                return Block("removal.evidence-unavailable", "The protection service supplied no final removal decision.", "Restore protection service access and retry inspection.");
            if (decision != null)
            {
                if (decision.Allowed) captureAuthorizedTarget?.Invoke(current);
                return decision;
            }
            var allowed = intent == TorrentRemovalIntent.SeedingLimit
                ? await seeding.CanDeleteTorrentAsync(current, "final safe-removal boundary", ct)
                : await seeding.CanDeleteTorrentForIntentAsync(current, intent, "final safe-removal boundary", ct);
            if (allowed) captureAuthorizedTarget?.Invoke(current);
            return allowed ? new([]) : Block("removal.evidence-unavailable", $"Protection service rejected {intent} but supplied no diagnostic decision", "Inspect the protection service implementation; deletion remains blocked.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ConfigurationBusyException ex) when (AutomationInventoryObservation.IsConfigurationDeferral(ex))
        { return Block("config.pending", "Configuration changed during removal authorization.", "Wait for a fresh scan.") with { InspectionError = ex }; }
        catch (Exception ex) { return Block("removal.inspection-failed", DiagnosticText.Error(ex), "Restore protection/client access and retry inspection.") with { InspectionError = ex }; }
    }

    private static async Task<bool> HasUnconfirmedRemovalHoldAsync(TorrentarrDbContext db, TorrentInfo torrent,
        TorrentRemovalIntent intent, long now, CancellationToken ct)
        => FailedTorrentReceipt.BlocksRemoval(db, torrent)
            || ImportRescueReceipt.BlocksRemoval(db, torrent, intent, allowUnconfirmedImport: true)
            || await TorrentLibraryIdentity.IncarnationRows(db, torrent).AnyAsync(t =>
                t.Imported || t.AutoDeletePendingAddedOn != null || t.ImportSubmittedAt > now - 900, ct)
            || await TorrentLibraryIdentity.UnverifiedImportRows(db, torrent).AnyAsync(ct);

    public Task<bool> DeleteVerifiedUnsharedFileAsync(TorrentInfo expected, TorrentFileRecord expectedFile, string path, CancellationToken ct = default)
        => DeleteVerifiedUnsharedFileAsync(expected, expectedFile, path, RecycleFileIdentity.ReadIndependentFile, ct);

    internal async Task<bool> DeleteVerifiedUnsharedFileAsync(TorrentInfo expected, TorrentFileRecord expectedFile, string path,
        Func<string, string?> readIndependentFile, CancellationToken ct = default)
    {
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        var instanceId = expected.ClientInstanceId;
        var hash = expected.Hash;
        bool Denied(string reason)
        {
            _logger.LogWarning("Excluded-file cleanup denied for {Instance}/{Hash}: {Path}; reason={Reason}", instanceId, hash, path, reason);
            return false;
        }
        var cfg = _config.GetTorrentClient(instanceId);
        var client = _registry.GetClient(instanceId);
        if (cfg is not { Disabled: false } || client == null || expected.AddedOn <= 0 || expected.IsAutomationExcluded())
            return Denied("The original torrent or client is unverified.");
        bool TargetCurrent(TorrentInfo target) => _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
            && ReferenceEquals(_registry.GetClient(instanceId), client)
            && target.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)
            && !target.IsAutomationExcluded()
            && (target.EndpointBinding == null || target.HasObservedCategory && (!client.Capabilities.Tags || target.HasObservedTags))
            && SeedingService.SameRemovalCandidate(expected, target);

        string? patternFailure = null;
        string? LocalExclusion(TorrentInfo torrent, TorrentFileRecord file)
        {
            // Existing filter syntax treats backslashes as separators; a literal POSIX filename cannot prove exclusion.
            if (!NativeClientPath.TryJoin(torrent.SavePath, file.Name, out var clientPath)
                || !NativeClientPath.MatchesPrefix(clientPath, torrent.ContentPath)
                || !NativeClientPath.IsWindows(torrent.SavePath) && file.Name.Contains('\\')) return null;
            var owner = CategoryRoutingHelper.ResolveProcessingCategory(_config, torrent.Category, instanceId);
            var integration = owner == null ? null : CategoryRoutingHelper.FindArrForProcessingCategory(_config, owner);
            if (integration == null || _config.ArrInstances.GetValueOrDefault(integration)
                is not { Managed: true, SearchOnly: false, Torrent: { AutoDelete: true } filter }) return null;
            try { return new FileFilterMatcher(filter).LocalReason(file.Name); }
            catch (FileFilterMatcher.PatternException ex) { patternFailure = ex.Message; return null; }
        }
        var reason = LocalExclusion(expected, expectedFile);
        if (reason == null) return Denied(patternFailure ?? "The original Arr filter no longer authorizes file cleanup.");
        if (!TargetCurrent(expected)) return Denied("Torrent or client configuration changed.");
        static string ObjectIdentity(string identity) => identity[(identity.LastIndexOf('/') + 1)..];
        var fullPath = Path.GetFullPath(path);
        if (!NativeClientPath.TryJoin(expected.SavePath, expectedFile.Name, out var originalClientPath))
            return Denied("The original native file path is unverified.");
        var mappedPath = _paths.Resolve(originalClientPath, cfg.Maintenance.PathMappings).LocalPath;
        var localComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (mappedPath == null || !fullPath.Equals(mappedPath, localComparison)
            && !(cfg.Type.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase)
                && fullPath.Equals(mappedPath + ".!qB", localComparison) && !File.Exists(mappedPath)))
            return Denied("The selected file is not the original torrent's mapped native path.");

        var requirements = _config.GetAllTorrentClients().Keys
            .ToDictionary(id => id, _ => FileOwnership, StringComparer.OrdinalIgnoreCase);
        bool SameTarget(TorrentInventoryItem item) => item.Torrent.ClientInstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase)
            && TargetCurrent(item.Torrent);
        (TorrentInventoryItem Owner, TorrentFileInventoryItem File, string? Source)? FindOwner(TorrentInventory inventory)
        {
            if (!inventory.IsComplete) return null;
            var owner = inventory.Torrents.SingleOrDefault(SameTarget);
            if (owner == null || !owner.FilesComplete) return null;
            var matched = owner.Files.Where(file => file.File.Index == expectedFile.Index
                && file.File.Name == expectedFile.Name && file.File.Size == expectedFile.Size
                && LocalExclusion(owner.Torrent, file.File) == reason).ToArray();
            if (matched.Length != 1) return null;
            var file = matched[0];
            string? source;
            try
            {
                source = file.PossibleClientPaths != null ? NativeFileStoragePaths.VerifiedLocalSource(file) : file.LocalPath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
            if (source == null) return file.PossibleClientPaths != null && file.ExpectedMissing ? (owner, file, null) : null;
            if (file.PossibleClientPaths == null && !OrphanReferenceComparer.Equals(Path.GetFullPath(source), fullPath)) return null;
            if (!inventory.LocalPathReferences.TryGetValue(source, out var owners) || owners.Count != 1 || !SameTarget(owners[0])) return null;
            return (owner, file, source);
        }
        // Preserve the reviewed local object's identity across the first remote inventory read too.
        var initialIdentities = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        try
        {
            var possible = cfg.Type.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase)
                ? NativeFileStoragePaths.Resolve(expected.SavePath, expectedFile, null)?.Possible
                : new[] { originalClientPath };
            foreach (var name in possible ?? [])
            {
                var mapped = _paths.Resolve(name, cfg.Maintenance.PathMappings);
                if (mapped.LocalPath is { } localPath && mapped.LocalRoot is { } root
                    && _paths.ValidateLocalPath(localPath, root) == null && NativeFileStoragePaths.ExistsFile(localPath))
                    initialIdentities[localPath] = RecycleFileIdentity.ReadOrphan(localPath, directory: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { return Denied("The original native file identity is unverified."); }
        // A non-missing source must match one of the identities above. The original
        // raw path of a completed torrent is possible under every native file layout.
        // Require that path to be present: unknown-layout aliases (e.g. the reverse
        // of a reported .unwanted path) alone cannot prove the true file is present.
        // Defer only if none of the observed paths can currently pass the storage
        // guard. A future attempt re-observes storage; missing-file verification
        // and all later authorization checks remain unchanged.
        if (expected.Progress == 1 && expected.ObservedAmountLeft == 0
            && initialIdentities.TryGetValue(mappedPath, out var rawIdentity) && rawIdentity != null
            && initialIdentities.Values.All(identity => identity != null))
        {
            var unknownStorage = false;
            var allHeld = initialIdentities.Keys.All(alias =>
            {
                var allowed = CanMutatePayload([alias], ct);
                unknownStorage |= allowed == null && !IsKnownSmbShare(alias);
                return allowed != true;
            });
            if (allHeld)
            {
                bool stillPresent;
                try
                {
                    stillPresent = initialIdentities.All(pair => NativeFileStoragePaths.ExistsFile(pair.Key)
                        && RecycleFileIdentity.ReadOrphan(pair.Key, directory: false) == pair.Value);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                { stillPresent = false; }
                ct.ThrowIfCancellationRequested();
                if (stillPresent && TargetCurrent(expected))
                {
                    if (unknownStorage)
                        return Denied("Independent storage evidence is unavailable for an observed possible file path.");
                    _logger.LogDebug("Excluded-file cleanup deferred for {Instance}/{Hash}: {Path}; all observed possible file paths are reserved or on remote shares", instanceId, hash, path);
                    return false;
                }
            }
        }
        using var timings = new ExcludedCleanupTimings(_logger, ct);
        var inventory = await _inventory.CollectAsync(requirements, ct);
        var match = FindOwner(inventory);
        if (match == null) return Denied(patternFailure ?? "The original excluded file and its sole torrent reference could not be established.");
        if (match.Value.Source == null) return true;
        var owner = match.Value.Owner;
        path = match.Value.Source;
        var validation = ValidateFileSource(path, cfg);
        if (validation != null) return Denied(validation);
        var storage = CanMutatePayload([path], ct);
        if (storage == false || storage == null && IsKnownSmbShare(path))
        {
            // Excluded-file deletion deliberately requires local independent storage proof.
            _logger.LogDebug("Excluded-file cleanup deferred for {Instance}/{Hash}: {Path}; storage is reserved or a remote share", instanceId, hash, path);
            return false;
        }
        if (storage != true) return Denied("Independent storage evidence is unavailable for the excluded file.");
        string? reviewedIdentity;
        try { reviewedIdentity = RecycleFileIdentity.ReadOrphan(path, directory: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { return Denied("The local file identity is unavailable."); }
        if (reviewedIdentity == null || !initialIdentities.TryGetValue(path, out var initialIdentity) || reviewedIdentity != initialIdentity)
            return Denied("The local file identity changed during file-reference inspection.");
        timings.Advance("protection");
        TorrentInfo? authorizedTarget = null;
        var decision = await ProtectionDecisionAsync(instanceId, hash, ct, owner.Torrent,
            intent: TorrentRemovalIntent.RejectedByAllowlist, ownedFileCleanup: true,
            captureAuthorizedTarget: target => authorizedTarget = target);
        if (!decision.Allowed || authorizedTarget == null) return Denied(decision.Reason);

        var storageGeneration = CurrentStorageGeneration();
        timings.Advance("second file-reference inventory");
        inventory = await _inventory.CollectAsync(requirements, ct);
        var latest = FindOwner(inventory);
        if (latest == null || latest.Value.Source == null || !OrphanReferenceComparer.Equals(path, latest.Value.Source))
            return Denied(patternFailure ?? "File references or exclusion changed during protection inspection.");
        if (!await VerifyNativeAliasesAsync(client, latest.Value.Owner, ct))
            return Denied("Native file layout changed after authorization.");
        var current = await SeedingService.ReadRemovalTargetAsync(_config, _registry, client, authorizedTarget,
            TorrentRemovalIntent.RejectedByAllowlist, decision.RegistrationLossRetirement, ct);
        if (current == null || !TargetCurrent(current) || current.ObservedAmountLeft != 0)
            return Denied("Torrent identity or protection evidence changed after authorization.");
        timings.Advance("physical independence");
        // Distinct local IDs on remote mounts cannot establish that mapped owners are independent.
        var budget = System.Diagnostics.Stopwatch.StartNew();
        string? selectedIdentity = null;
        try
        {
            foreach (var (otherPath, owners) in inventory.LocalPathReferences)
            {
                ct.ThrowIfCancellationRequested();
                if (budget.Elapsed > TimeSpan.FromSeconds(30)) return Denied("Mapped file alias inspection exceeded its time budget.");
                if (owners.All(SameTarget)) continue;
                selectedIdentity ??= readIndependentFile(path);
                if (selectedIdentity == null) return Denied("The selected file's filesystem independence is unverified.");
                try
                {
                    _ = File.GetAttributes(otherPath);
                    if (readIndependentFile(otherPath) is not { } other
                        || ObjectIdentity(other) == ObjectIdentity(selectedIdentity))
                        return Denied("Another torrent references this physical file or alias references are unverified.");
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { return Denied("Mapped file filesystem independence is unverified."); }

        if (budget.Elapsed > TimeSpan.FromSeconds(30)) return Denied("Mapped file alias inspection exceeded its time budget.");
        ct.ThrowIfCancellationRequested();
        timings.Advance("final mutation");
        using var aliasScope = _scopes?.CreateScope();
        var aliasDb = aliasScope?.ServiceProvider.GetService<TorrentarrDbContext>();
        using var prepared = PreparedStorageCheck.Create(ct, (token, snapshot) => StorageReservations(token, snapshot: snapshot),
            index => index.CanRemove(path, directory: false) == true);
        if (prepared == null) return Denied("Application storage or recovery reservation could not be verified.");
        var deleted = ExecuteLocalRemoval(instanceId, path, storageGeneration, () => File.Delete(path), ct, finalToken =>
        {
            if (aliasDb != null)
            {
                var oldTimeout = aliasDb.Database.GetCommandTimeout();
                var connection = aliasDb.Database.IsSqlite() ? (Microsoft.Data.Sqlite.SqliteConnection)aliasDb.Database.GetDbConnection() : null;
                var oldDefault = connection?.DefaultTimeout;
                if (connection != null) { aliasDb.Database.SetCommandTimeout(1); connection.DefaultTimeout = 1; }
                try { if (NativeAliasRecovery.HasUnverified(aliasDb, current)) return false; }
                finally
                {
                    if (connection != null) { aliasDb.Database.SetCommandTimeout(oldTimeout); connection.DefaultTimeout = oldDefault!.Value; }
                }
            }
            if (!TargetCurrent(current) || LocalExclusion(current, expectedFile) != reason || ValidateFileSource(path, cfg) != null
                || !prepared.StillCurrent(finalToken)) return false;
            return (latest.Value.File.PossibleClientPaths == null || OrphanReferenceComparer.Equals(path, NativeFileStoragePaths.VerifiedLocalSource(latest.Value.File)))
                && RecycleFileIdentity.ReadOrphan(path, directory: false) == reviewedIdentity;
        });
        if (!deleted) return Denied(patternFailure ?? "The authorized torrent, file, or filter changed.");
        await WorkerHistory.RecordAsync(new()
        {
            Type = "delete",
            SubjectType = "file",
            SubjectId = hash,
            ClientInstance = instanceId,
            Summary = $"Deleted excluded file: {Path.GetFileName(path)}",
            Outcome = "completed",
            Details = System.Text.Json.JsonSerializer.Serialize(new { file = DiagnosticText.Safe(Path.GetFileName(path)), reason = "Rejected by file allowlist" })
        });
        return true;
    }

    // Aggregate diagnostics only: never enumerate paths or repeat ownership reads for timing.
    private sealed class ExcludedCleanupTimings(ILogger logger, CancellationToken cancellationToken) : IDisposable
    {
        private string _phase = "first file-reference inventory";
        private long _started = System.Diagnostics.Stopwatch.GetTimestamp();
        private readonly List<(string Phase, long Milliseconds, bool Cancelled)> _slowPhases = [];

        public void Advance(string phase)
        {
            RecordElapsed();
            _phase = phase;
            _started = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            RecordElapsed();
            // Do not write to log sinks between fresh authorization evidence and the mutation boundary.
            try
            {
                foreach (var phase in _slowPhases)
                    logger.LogInformation("Excluded-file cleanup phase ended: {Phase}; elapsedMs={ElapsedMs}; cancellationRequested={CancellationRequested}",
                        phase.Phase, phase.Milliseconds, phase.Cancelled);
            }
            catch (Exception) { /* Optional timing diagnostics must not replace the operation's result or exception. */ }
        }

        private void RecordElapsed()
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_started);
            var cancelled = cancellationToken.IsCancellationRequested;
            if (elapsed >= TimeSpan.FromSeconds(10) || cancelled)
                _slowPhases.Add((_phase, (long)elapsed.TotalMilliseconds, cancelled));
        }
    }

    internal static IEnumerable<string> AutomationStoragePaths(TorrentarrConfig config)
        => RecycleStoragePaths(config).Concat(ApplicationStoragePaths(config));

    private static IEnumerable<string> RecycleStoragePaths(TorrentarrConfig config)
    {
        foreach (var cfg in config.GetAllTorrentClients().Values)
        {
            var storage = cfg.Maintenance;
            var root = storage.RecycleBin.Path.Length > 0 ? storage.RecycleBin.Path
                : storage.PathMappings.Count > 0 ? Path.Combine(storage.PathMappings[0].LocalPath, ".torrentarr-recycle") : null;
            if (root != null) yield return root;
        }
    }

    private static IEnumerable<string> ApplicationStoragePaths(TorrentarrConfig config)
    {
        foreach (var storage in config.GetAllTorrentClients().Values.Select(cfg => cfg.Maintenance.RecycleBin))
            if (storage.ResumeDataPath.Length > 0) yield return storage.ResumeDataPath;
        var configPath = ConfigurationLoader.GetDefaultConfigPath();
        yield return configPath;
        foreach (var suffix in new[] { ".bak", ".write-lock", ".publish-lock", ".rename-intent-lock", ".rename.json" })
            yield return configPath + suffix;
        var data = ConfigurationLoader.GetDataDirectoryPath();
        foreach (var name in new[] { "torrentarr.db", "torrentarr.db-wal", "torrentarr.db-shm", "torrentarr.db-journal",
            "torrentarr.db.stall-interruptions", "torrentarr.db.storage-projections", "maintenance-history.jsonl", "maintenance-history.pending.jsonl", MaintenanceHistoryStore.PendingDirectoryName, "active-config.json", ".torrentarr-host.lock",
            ".torrentarr-command-owners", "workers", "data-protection-keys", "cache", "backups", "logs", "update-result.json" })
            yield return Path.Combine(data, name);
        foreach (var path in ApplicationArtifactPaths.Probe(MediaValidationService.ProbeDirectory))
            yield return path;
        var entry = System.Reflection.Assembly.GetEntryAssembly();
        var application = entry?.GetName().Name is "Torrentarr.Host" or "Torrentarr.WebUI" or "Torrentarr.Workers";
        var configuredWorker = Environment.GetEnvironmentVariable("TORRENTARR_WORKER_PATH");
        foreach (var path in ApplicationArtifactPaths.Update(application ? Environment.ProcessPath : null,
            configuredWorker, data, application ? entry!.Location : null,
            application || !string.IsNullOrWhiteSpace(configuredWorker) ? AppContext.BaseDirectory : null))
            yield return path;
        foreach (var definition in config.Settings.SharedFileFilters)
        {
            var source = definition.Source;
            if (ConfigValidationHelper.SharedFileFilterSourceError(source) != null
                || Uri.TryCreate(source, UriKind.Absolute, out var uri) && !uri.IsFile) continue;
            yield return Path.Combine(data, source.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
        }
    }

    internal static bool IsAutomationStorage(string path, TorrentarrConfig config)
        => OrphanPathIsReserved(AutomationStoragePaths(config), path);

    // On macOS, err on the side of keeping aliases even when the volume is case-sensitive.
    internal static string OrphanReferenceKey(string path)
    {
        if (!OperatingSystem.IsMacOS()) return path;
        try { return path.Normalize(); }
        catch (ArgumentException ex) { throw new IOException("A referenced path could not be normalized.", ex); }
    }

    private static StringComparison OrphanReferenceComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static StringComparer OrphanReferenceComparer { get; } = StringComparer.FromComparison(OrphanReferenceComparison);

    internal static bool OrphanPathIsReserved(IEnumerable<string> reservations, string path, bool directory = false)
    {
        static string Prefix(string full) => Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
        var key = OrphanReferenceKey(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        foreach (var reservation in reservations)
        {
            var reserved = OrphanReferenceKey(Path.TrimEndingDirectorySeparator(Path.GetFullPath(reservation)));
            if (key.Equals(reserved, OrphanReferenceComparison) || key.StartsWith(Prefix(reserved), OrphanReferenceComparison)
                || directory && reserved.StartsWith(Prefix(key), OrphanReferenceComparison)) return true;
        }
        return false;
    }

    private static bool ReviewedOrphanStillMatches(string path, string? reviewed, bool directory)
    {
        if (!RecycleFileIdentity.IsSupported) return true;
        try { return reviewed != null && reviewed == RecycleFileIdentity.ReadReviewedOrphan(path, directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private OrphanReferenceIndex CreateOrphanOwnershipIndex(TorrentInventory inventory, CancellationToken ct, string? ownRecycleKey = null,
        OrphanReferenceIndex.ReservationSnapshot? snapshot = null)
    {
        var recovery = GetRecoveryPaths(ownRecycleKey, ct, snapshot);
        return new(inventory, ct, recovery.Concat(AutomationStoragePaths(_config)), allowSmb: true, snapshot: snapshot, payloadReservations: recovery);
    }

    // Build the expensive index outside configuration admission. Revalidate
    // exact observed identities, mount topology and candidate in a short final
    // window; an unavailable/changed proof always defers the syscall.
    private sealed class PreparedStorageCheck : IDisposable
    {
        private readonly CancellationTokenSource _deadline;
        private readonly CancellationToken _lifetime;
        private readonly OrphanReferenceIndex _index;
        private readonly Func<OrphanReferenceIndex, bool> _check;
        private readonly FreeSpaceService.LinuxStorageMount[]? _mounts;

        private PreparedStorageCheck(CancellationTokenSource deadline, CancellationToken lifetime,
            OrphanReferenceIndex index, Func<OrphanReferenceIndex, bool> check, FreeSpaceService.LinuxStorageMount[]? mounts)
            => (_deadline, _lifetime, _index, _check, _mounts) = (deadline, lifetime, index, check, mounts);

        internal static PreparedStorageCheck? Create(CancellationToken ct,
            Func<CancellationToken, OrphanReferenceIndex.ReservationSnapshot, OrphanReferenceIndex> build,
            Func<OrphanReferenceIndex, bool> check)
        {
            var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                var mounts = OperatingSystem.IsLinux() ? FreeSpaceService.ReadLinuxStorageMounts().ToArray() : null;
                var index = build(deadline.Token, new());
                if (check(index) && (mounts == null || mounts.SequenceEqual(FreeSpaceService.ReadLinuxStorageMounts())))
                    return new(deadline, ct, index, check, mounts);
            }
            catch { deadline.Dispose(); throw; }
            deadline.Dispose();
            return null;
        }

        internal bool StillCurrent(CancellationToken finalToken)
        {
            using var cancellation = finalToken.Register(_deadline.Cancel);
            try
            {
                return (_mounts == null || _mounts.SequenceEqual(FreeSpaceService.ReadLinuxStorageMounts()))
                    && _index.RevalidateReservations() && _check(_index) && _index.RevalidateRetirementFences()
                    && (_mounts == null || _mounts.SequenceEqual(FreeSpaceService.ReadLinuxStorageMounts()))
                    && !_deadline.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested) { return false; }
        }

        public void Dispose() => _deadline.Dispose();
    }

    private async Task<string?> FreshOrphanBlockerAsync(string path, bool directory, CancellationToken ct, string root, string? ownRecycleKey = null)
    {
        var requirements = _config.GetAllTorrentClients()
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Host) && pair.Value.Host != "CHANGE_ME")
            .ToDictionary(pair => pair.Key, _ => FileOwnership, StringComparer.OrdinalIgnoreCase);
        var inventory = await _inventory.CollectAsync(requirements, ct);
        if (!_config.IsOperationCurrent()) return "Configuration changed during orphan reference inspection.";
        var ownership = CreateOrphanOwnershipIndex(inventory, ct, ownRecycleKey);
        return ownership.CanRemove(path, directory, scanRoot: root) == true ? null
            : ownership.Blocker ?? "The path is no longer orphaned or complete physical file references could not be established.";
    }

    public async Task<SafeDeletionResult> DeleteOrphanFileAsync(string clientInstanceId, string localPath, TorrentInventory? inventory, CancellationToken ct = default, string? reviewedIdentity = null)
    {
        using var configuration = _config.BeginOperation();
        var cfg = _config.GetTorrentClient(clientInstanceId);
        if (cfg == null || cfg.Disabled || !MaintenanceRequirements.Enabled(MaintenanceOperation.OrphanScan, cfg.Maintenance)
            || cfg.Maintenance.RecycleBin.Enabled)
            return new SafeDeletionResult(false, true, 0, "Permanent orphan deletion is not enabled.");
        var full = Path.GetFullPath(localPath);
        var validation = ValidateSource(full, cfg);
        if (validation != null || !File.Exists(full))
            return new SafeDeletionResult(false, true, 0, validation ?? "Orphan file no longer exists.");
        var mapping = cfg.Maintenance.PathMappings.FirstOrDefault(m => cfg.Maintenance.Orphans.ScanRoots.Contains(m.LocalPath)
            && _paths.IsSafeDescendant(full, m.LocalPath));
        if (mapping == null || File.GetLastWriteTimeUtc(full) > DateTime.UtcNow.AddMinutes(-cfg.Maintenance.Orphans.MinimumAgeMinutes)
            || cfg.Maintenance.Orphans.ExcludePatterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, Path.GetRelativePath(mapping.LocalPath, full), OperatingSystem.IsWindows()))
            || IsAutomationStorage(full, _config)
            || OrphanPathIsReserved(GetRecoveryPaths(null, ct), full))
            return new SafeDeletionResult(false, true, 0, "File-reference evidence is incomplete or the file is protected.");
        if (inventory != null && new OrphanReferenceIndex(inventory, ct, allowSmb: true).CanRemove(full, directory: false, scanRoot: mapping.LocalPath) != true)
            return new(false, true, 0, "File is no longer orphaned or complete physical file references could not be established.", Deferred: true);
        var storageGeneration = CurrentStorageGeneration();
        if (await FreshOrphanBlockerAsync(full, directory: false, ct, mapping.LocalPath) is { } blocker)
            return new(false, true, 0, blocker, Deferred: true);
        ct.ThrowIfCancellationRequested();
        using var prepared = PreparedStorageCheck.Create(ct,
            (token, snapshot) => CreateOrphanOwnershipIndex(new TorrentInventory(), token, snapshot: snapshot),
            index => index.CanRemove(full, directory: false, scanRoot: mapping.LocalPath) == true);
        var deleted = prepared != null && ExecuteLocalRemoval(clientInstanceId, full, storageGeneration, () => File.Delete(full), ct,
            finalToken => ValidateFileSource(full, cfg) == null && prepared.StillCurrent(finalToken)
                && File.GetLastWriteTimeUtc(full) <= DateTime.UtcNow.AddMinutes(-cfg.Maintenance.Orphans.MinimumAgeMinutes)
                && ReviewedOrphanStillMatches(full, reviewedIdentity, directory: false));
        if (!deleted)
            return new SafeDeletionResult(false, true, 0, "The reviewed orphan path changed; preview again.", Deferred: true);
        return new SafeDeletionResult(true, false, 0);
    }

    public async Task<SafeDeletionResult> DeleteEmptyOrphanDirectoryAsync(string clientInstanceId, string localPath, TorrentInventory? inventory, CancellationToken ct = default, string? reviewedIdentity = null)
    {
        using var configuration = _config.BeginOperation();
        var cfg = _config.GetTorrentClient(clientInstanceId);
        var full = Path.GetFullPath(localPath);
        if (cfg == null || cfg.Disabled || !MaintenanceRequirements.Enabled(MaintenanceOperation.OrphanScan, cfg.Maintenance))
            return new SafeDeletionResult(false, true, 0, "Orphan cleanup is not enabled.");
        var mapping = cfg.Maintenance.PathMappings.FirstOrDefault(m => cfg.Maintenance.Orphans.ScanRoots.Contains(m.LocalPath)
            && _paths.IsSafeDescendant(full, m.LocalPath));
        if (mapping == null || ValidateSource(full, cfg) != null || !Directory.Exists(full)
            || cfg.Maintenance.PathMappings.Any(m => Path.TrimEndingDirectorySeparator(Path.GetFullPath(m.LocalPath)).Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(full)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            || IsAutomationStorage(full, _config) || OrphanPathIsReserved(GetRecoveryPaths(null, ct), full, directory: true)
            || cfg.Maintenance.Orphans.ExcludePatterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, Path.GetRelativePath(mapping.LocalPath, full), OperatingSystem.IsWindows()))
            || Directory.EnumerateFileSystemEntries(full).Any())
            return new SafeDeletionResult(false, true, 0, "Folder is protected, no longer orphaned, or not empty.");
        if (inventory != null && new OrphanReferenceIndex(inventory, ct, allowSmb: true).CanRemove(full, directory: true, scanRoot: mapping.LocalPath) != true)
            return new(false, true, 0, "Folder is no longer orphaned or complete physical file references could not be established.", Deferred: true);
        var storageGeneration = CurrentStorageGeneration();
        if (await FreshOrphanBlockerAsync(full, directory: true, ct, mapping.LocalPath) is { } blocker)
            return new(false, true, 0, blocker, Deferred: true);
        ct.ThrowIfCancellationRequested();
        using var prepared = PreparedStorageCheck.Create(ct,
            (token, snapshot) => CreateOrphanOwnershipIndex(new TorrentInventory(), token, snapshot: snapshot),
            index => index.CanRemove(full, directory: true, scanRoot: mapping.LocalPath) == true);
        var deleted = prepared != null && ExecuteLocalRemoval(clientInstanceId, full, storageGeneration, () => Directory.Delete(full, recursive: false), ct,
            finalToken => ValidateSource(full, cfg) == null && prepared.StillCurrent(finalToken) && !Directory.EnumerateFileSystemEntries(full).Any()
                && ReviewedOrphanStillMatches(full, reviewedIdentity, directory: true));
        if (!deleted)
            return new SafeDeletionResult(false, true, 0, "The reviewed orphan path changed; preview again.", Deferred: true);
        return new SafeDeletionResult(true, true, 0);
    }

    public async Task<SafeDeletionResult> QuarantineFileAsync(string clientInstanceId, string localPath, CancellationToken ct = default, string? reviewedIdentity = null)
    {
        using var configuration = _config.BeginOperation();
        var cfg = _config.GetTorrentClient(clientInstanceId);
        if (cfg == null || cfg.Disabled || !MaintenanceRequirements.Enabled(MaintenanceOperation.OrphanScan, cfg.Maintenance)
            || !cfg.Maintenance.RecycleBin.Enabled)
            return new(false, true, 0, "Orphan recycling is not enabled.");
        localPath = Path.GetFullPath(localPath);
        var validation = ValidateFileSource(localPath, cfg);
        if (validation != null) return new(false, true, 0, validation);
        var mapping = cfg.Maintenance.PathMappings.FirstOrDefault(m => cfg.Maintenance.Orphans.ScanRoots.Contains(m.LocalPath)
            && _paths.IsSafeDescendant(localPath, m.LocalPath));
        if (mapping == null || File.GetLastWriteTimeUtc(localPath) > DateTime.UtcNow.AddMinutes(-cfg.Maintenance.Orphans.MinimumAgeMinutes)
            || cfg.Maintenance.Orphans.ExcludePatterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern,
                Path.GetRelativePath(mapping.LocalPath, localPath), OperatingSystem.IsWindows()))
            || OrphanPathIsReserved(GetRecoveryPaths(null, ct), localPath) || IsAutomationStorage(localPath, _config))
            return new(false, true, 0, "The orphan path is too recent, excluded, outside the configured scan roots, or protected.");
        try { reviewedIdentity ??= RecycleFileIdentity.ReadReviewedOrphan(localPath, directory: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(false, true, 0, "The orphan path could not be verified.", Deferred: true); }
        var storageGeneration = CurrentStorageGeneration();
        if (await FreshOrphanBlockerAsync(localPath, directory: false, ct, mapping.LocalPath) is { } blocker)
            return new(false, true, 0, blocker, Deferred: true);
        string destination; RecycleEntry entry;
        try
        {
            destination = BuildRecycleDestination(localPath, clientInstanceId, "orphans", cfg, ct, allowSmb: true);
            entry = Ledger.Prepare(clientInstanceId, localPath, destination, EffectiveRecycleRoot(cfg, clientInstanceId), proofGeneration: storageGeneration, verifyGeneration: true, ct: ct);
        }
        catch (FileReferenceInspectionDeferredException ex) { return new(false, true, 0, ex.Message, Deferred: true); }
        try
        {
            var bytes = await MoveRecycleFileAsync(localPath, destination, ct, entry.Key, restoring: false, reviewedIdentity,
                verify: _ =>
                {
                    if (!_config.IsOperationCurrent() || ValidateFileSource(localPath, cfg) != null
                        || !_config.IsOperationCurrent() || File.GetLastWriteTimeUtc(localPath) > DateTime.UtcNow.AddMinutes(-cfg.Maintenance.Orphans.MinimumAgeMinutes))
                        throw new ReviewedOrphanChangedException();
                },
                verifyOrphanAfterCopy: async () => await FreshOrphanBlockerAsync(localPath, directory: false, ct, mapping.LocalPath, entry.Key) == null,
                allowSmb: true, orphanScanRoot: mapping.LocalPath);
            Ledger.Write(entry with { State = "committed", RecycledAt = DateTimeOffset.UtcNow });
            return new(true, false, bytes);
        }
        catch (ReviewedOrphanChangedException)
        {
            Ledger.Write(entry with { State = "restored" });
            return new(false, true, 0, "The reviewed orphan path changed or could not be verified; preview again.", Deferred: true);
        }
        catch { Ledger.Write(entry with { State = "needs-recovery" }); throw; }
    }

    public IReadOnlyList<string> GetRecoveryPaths() => GetRecoveryPaths(excludeRecycleKey: null);

    private IReadOnlyList<string> GetRecoveryPaths(string? excludeRecycleKey, CancellationToken ct = default, OrphanReferenceIndex.ReservationSnapshot? snapshot = null)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = _scopes?.CreateScope();
        var db = scope?.ServiceProvider.GetRequiredService<TorrentarrDbContext>()
            ?? throw new InvalidOperationException("Durable file protection is unavailable.");
        var preserved = db.MaintenanceState.AsNoTracking().Where(s => s.Key.EndsWith("|" + PreservedRegistrationFiles) || s.Key.EndsWith("|" + PreservedDuplicateFiles))
            .Select(s => s.Data).ToList().SelectMany(data => Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(data)
                ?? throw new InvalidDataException("Invalid retained file protection evidence."));
        var paths = RecycleReservationPaths(ct, excludeRecycleKey, snapshot).Concat(preserved).Concat(ProjectionProtectedPaths())
            .Where(Path.IsPathFullyQualified).Distinct().ToList();
        ct.ThrowIfCancellationRequested();
        return paths;
    }

    // Ordinary mapped/native deletion needs the same durable recycle protection as orphan cleanup,
    // including entries retained outside the currently configured recycle roots.
    private IEnumerable<string> RecycleReservationPaths(CancellationToken ct, string? excludeRecycleKey, OrphanReferenceIndex.ReservationSnapshot? snapshot = null)
    {
        var entries = Ledger.ReadProtectiveEntries(excludeRecycleKey, ct, snapshot == null ? null : snapshot.RetirementFences.Add);
        return entries.SelectMany(RecycleReservationReferences.ActivePaths).Concat(ResidualRecyclePaths(entries, _paths, ct, snapshot));
    }

    internal static IEnumerable<string> ResidualRecyclePaths(IEnumerable<RecycleEntry> entries, IPathMappingService mapper, CancellationToken ct,
        OrphanReferenceIndex.ReservationSnapshot? snapshot = null)
    {
        var absence = new Lazy<OrphanReferenceIndex>(() => new(new TorrentInventory(), ct, allowSmb: true));
        // Reserve reappeared destinations even inside the current recycle root; external hardlinks can alias their content.
        foreach (var entry in entries.Where(entry => IsRetiredRecycleEntry(entry) && entry.DestinationRetiredAt == null))
        {
            ct.ThrowIfCancellationRequested();
            if (RecycleDestinationPresent(entry, absence, mapper) != false)
                yield return entry.Destination;
            else if (snapshot != null)
                snapshot.RetirementFences.Add(AbsentRecycleFence(entry, mapper));
        }
    }

    private static Func<CancellationToken, bool> AbsentRecycleFence(RecycleEntry entry, IPathMappingService mapper)
        => ct => RecycleDestinationPresent(entry, new Lazy<OrphanReferenceIndex>(() => new(new TorrentInventory(), ct, allowSmb: true)), mapper) == false;

    private async Task<string[]?> InspectRegistrationFilesAsync(TorrentInfo expected, TorrentClientInstanceConfig config, CancellationToken ct)
    {
        // A later config change could make today's unmapped payload reachable to orphan cleanup.
        if (config.Maintenance.PathMappings.Count == 0) return null;

        var inventory = await _inventory.CollectAsync(new Dictionary<string, InventoryRequirements>
        {
            [expected.ClientInstanceId] = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles
        }, ct, expected.Hash);
        var item = inventory.Torrents.SingleOrDefault();
        if (item == null || !item.FilesComplete || !SeedingService.SameRemovalCandidate(expected, item.Torrent)
            || item.Files.Any(f => f.ExpectedLocalPath == null)) return null;

        return inventory.LocalPathReferences.Where(pair => pair.Value.Contains(item)).Select(pair => pair.Key).ToArray();
    }

    internal int RecycleDiscoveryPageSize { get; set; } = RecycleDiscoveryPaging.PageSize;
    internal Func<string, IEnumerable<string>>? RecycleDiscoveryNames { get; set; }
    internal Func<bool>? RecycleDiscoveryPhysicalBudgetExpired { get; set; }

    public IReadOnlyList<RecycleEntry> InspectRecycleEntries(string clientInstanceId) => InspectRecycleEntries(clientInstanceId, null);

    internal IReadOnlyList<RecycleEntry> InspectRecycleEntries(string clientInstanceId, RecyclePreviewEvidence? proof, CancellationToken ct = default,
        TimeSpan? discoveryBudget = null, bool previewBatch = false, string discoveryPosition = "", string? exactLegacyTarget = null)
    {
        ct.ThrowIfCancellationRequested();
        var cfg = _config.GetTorrentClient(clientInstanceId) ?? throw new InvalidOperationException("Unknown client.");
        var baseRoot = ResolveRecycleRoot(cfg);
        var root = EffectiveRecycleRoot(cfg, clientInstanceId);
        var reservationSnapshot = new OrphanReferenceIndex.ReservationSnapshot(previewBatch: previewBatch);
        var issueTargets = new HashSet<string>(StringComparer.Ordinal);
        var entries = Ledger.ReadForInspection(clientInstanceId, ct, reservationSnapshot.RetirementFences.Add, previewBatch ? issueTargets : null);
        var retained = entries.Where(IsRecycleReservation).ToArray();
        var retired = entries.Where(IsRetiredRecycleEntry).ToArray();
        bool OwnedByClient(RecycleEntry entry) => entry.ClientInstanceId.Equals(clientInstanceId, StringComparison.OrdinalIgnoreCase);
        var activePaths = retained.SelectMany(entry => RecycleReservationReferences.ActivePaths(entry).Select(path => (entry.Key, path))).ToArray();
        var activeIndex = new RecycleReservationPathIndex(activePaths, ct);
        var owned = new List<RecycleEntry>();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!OwnedByClient(entry) || IsRetiredRecycleEntry(entry)) continue;
            owned.Add(entry.State != "committed" ? entry
                : !IsCurrentRecycleEntry(entry, root, cfg.Maintenance.RecycleBin.SplitByCategory) ? entry with { State = "storage-changed" }
                : activeIndex.Conflicts(entry.Destination, Directory.Exists(entry.Destination), entry.Key) ? entry with { State = "ambiguous" } : entry);
        }
        if (!Directory.Exists(root))
        {
            if (owned.Any(e => IsCurrentRecycleEntry(e, root, cfg.Maintenance.RecycleBin.SplitByCategory)))
                throw new IOException("Recorded recycle storage is missing; verify the mount before cleanup.");
            var parent = Directory.Exists(baseRoot) ? baseRoot : Path.GetDirectoryName(baseRoot);
            if (parent == null || _paths.ValidateLocalPath(parent, parent) != null) throw new IOException("Recycle root is inaccessible.");
            if (proof != null) proof.Complete = false;
            ct.ThrowIfCancellationRequested();
            return owned;
        }
        if (_paths.ValidateLocalPath(root, root) != null) throw new IOException("Recycle root is inaccessible or unsafe.");
        if (proof != null) proof.RootAccessible = true;
        var absence = new Lazy<OrphanReferenceIndex>(() => new(new TorrentInventory(), ct, allowSmb: true));
        var retainedDestinations = new RecycleReservationPathIndex(retained.Select(e => (e.Key, e.Destination)), ct);
        var residualDestinations = new List<string>();
        foreach (var entry in retired)
        {
            ct.ThrowIfCancellationRequested();
            var ownedByClient = OwnedByClient(entry);
            var current = ownedByClient && IsCurrentRecycleEntry(entry, root, cfg.Maintenance.RecycleBin.SplitByCategory);
            var inside = IsRecycleDescendant(entry.Destination, root);
            if (!inside && !OrphanPathIsReserved([entry.Destination], root))
            {
                if (proof != null && ownedByClient) proof.Complete = false;
                // A different spelling or mount can still expose the same physical bytes.
                if (RecycleDestinationPresent(entry, absence) != false) residualDestinations.Add(entry.Destination);
                else reservationSnapshot.RetirementFences.Add(AbsentRecycleFence(entry, _paths));
                continue;
            }
            var present = RecycleDestinationPresent(entry, absence, inside ? root : null);
            if (present == false) reservationSnapshot.RetirementFences.Add(AbsentRecycleFence(entry, _paths));
            if (current && present == false)
            {
                proof?.Retired.Add(entry.Key);
                continue;
            }
            if (present == false)
            {
                if (!ownedByClient && inside) proof?.Retired.Add(entry.Key);
                else if (proof != null && ownedByClient) proof.Complete = false;
                continue;
            }
            if (proof != null) proof.Complete = false;
            residualDestinations.Add(entry.Destination);
            // An active child does not own the other contents of a retired parent directory.
            if (!retainedDestinations.Conflicts(entry.Destination))
                owned.Add(ownedByClient ? entry with { State = "ambiguous" }
                    : entry with { State = "ambiguous", Source = entry.Destination, TorrentHash = null });
        }
        var reservationOwnership = new RecycleReservationReferences(retained, residualDestinations, ct, reservationSnapshot);
        if (proof != null) proof.ReservationOwnership = reservationOwnership;
        // A registered directory or child may itself be the result of earlier unsafe legacy adoption.
        for (var index = 0; index < owned.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = owned[index];
            if (entry.State != "committed") continue;
            var directory = Directory.Exists(entry.Destination);
            if (residualDestinations.Any(residue => RetiredPathConflicts(entry.Destination, residue)))
                owned[index] = entry with { State = "ambiguous" };
            else if (proof == null && (directory || File.Exists(entry.Destination))
                && !RecycleReservationReferences.IsSafe(reservationOwnership.ForActive(entry), entry.Destination, directory))
                owned[index] = entry with { State = "ambiguous" };
        }
        var reservedDestinations = new RecycleReservationPathIndex(activePaths.Concat(residualDestinations.Select(path => ("retired", path))), ct);
        var sharedLegacy = RecycleRootIsShared(_config, clientInstanceId, root, ct);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var knownCategories = cfg.ManagedCategories.Concat(_config.ArrInstances.Values.Select(arr => arr.Category))
            .Concat([_config.Settings.FailedCategory, _config.Settings.RecheckCategory])
            .Concat(cfg.Maintenance.ExplicitCategories).Concat(cfg.Maintenance.ExcludedCategories)
            .Concat(cfg.Maintenance.CategoryMappings.Select(mapping => mapping.Category))
            .Concat(cfg.Maintenance.CategoryTransitions.SelectMany(transition => new[] { transition.From, transition.To }))
            .Concat(cfg.Maintenance.TrackerAssignments.Select(assignment => assignment.Category))
            .Concat(cfg.CategorySeeding.Categories.Select(category => category.Name))
            .Select(category => OrphanReferenceKey(RecycleSplitComponent(category))).ToHashSet(OrphanReferenceComparer);
        var recordedPaths = Ledger.RecordedDestinationKeys(ct);
        var inspectionClock = System.Diagnostics.Stopwatch.StartNew();
        var limit = discoveryBudget ?? TimeSpan.FromSeconds(previewBatch ? 20 : 30);
        void CheckDiscovery()
        {
            ct.ThrowIfCancellationRequested();
            if (RecycleDiscoveryPhysicalBudgetExpired?.Invoke() ?? inspectionClock.Elapsed > limit)
                throw new FileReferenceInspectionDeferredException("Recycle entry discovery reached its inspection budget; remaining files are preserved.", routine: true);
        }
        IEnumerable<string> Children(string directory)
        {
            foreach (var child in (previewBatch ? RecycleDiscoveryNames?.Invoke(directory) : null)
                ?? Directory.EnumerateFileSystemEntries(directory, "*", options))
            {
                CheckDiscovery();
                yield return child;
            }
        }
        bool Eligible(string path) => !AlreadyRecorded(path) && !reservedDestinations.Conflicts(path);
        bool IsCategory(string path) => cfg.Maintenance.RecycleBin.SplitByCategory && Directory.Exists(path) && !HasRecycleDestinationName(path);
        void ClassifyRoot(string path)
        {
            var directory = Directory.Exists(path);
            // A timestamp-shaped folder can be a payload or a category. Conflicting category
            // evidence must hold the whole folder rather than adopting it or its children.
            var ambiguous = cfg.Maintenance.RecycleBin.SplitByCategory && (!HasRecycleDestinationName(path)
                || directory && (reservedDestinations.Conflicts(path, directory: true)
                    || knownCategories.Contains(OrphanReferenceKey(Path.GetFileName(path)))
                    || Children(path).Any(HasRecycleDestinationName)));
            AddLegacy(path, ambiguous);
        }
        bool DirectChild(string path, string parent) => Path.GetDirectoryName(Path.GetFullPath(path)) is { } actual
            && OrphanReferenceComparer.Equals(OrphanReferenceKey(actual), OrphanReferenceKey(parent));
        bool AccessibleTarget(string path) => _paths.ValidateLocalPath(path, root) == null
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        void MarkDeferred()
        {
            if (proof == null) return;
            proof.Complete = false;
            proof.PlanningDeferred = true;
            proof.RootVerified = false;
        }
        if (exactLegacyTarget != null)
        {
            // A reviewed target must be classified again under the current split layout,
            // without rescanning unrelated directory names or borrowing cursor evidence.
            var path = Path.GetFullPath(exactLegacyTarget);
            if (!Eligible(path) || !AccessibleTarget(path)) return owned;
            if (DirectChild(path, root))
            {
                if (!IsCategory(path)) ClassifyRoot(path);
            }
            else if (Path.GetDirectoryName(path) is { } category && DirectChild(category, root)
                && Eligible(category) && AccessibleTarget(category) && IsCategory(category)) AddLegacy(path, false);
            return owned;
        }
        if (previewBatch && proof != null)
        {
            var scope = Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                Root = OrphanReferenceKey(root),
                cfg.Maintenance.RecycleBin.SplitByCategory,
                Identity = RecycleFileIdentity.ReadBackupIdentity(root, directory: true),
                Mount = FreeSpaceService.StorageIdentity(root, distinguishMounts: true)
            });
            var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scope)));
            var position = RecycleDiscoveryPosition.Read(discoveryPosition, fingerprint);
            if (position.RootAfter.Length != 0 && !DirectChild(position.RootAfter, root)
                || position.Category.Length != 0 && (!DirectChild(position.Category, root)
                    || position.ChildAfter.Length != 0 && !DirectChild(position.ChildAfter, position.Category)))
                throw new InvalidDataException("Recycle discovery cursor does not belong to the current storage layout.");
            var next = position;
            var continued = position.RootAfter.Length != 0 || position.Category.Length != 0;
            var rawClock = new System.Diagnostics.Stopwatch();
            string RawTarget(string directory) => RecyclePreviewEvidence.DiscoveryKey(directory);
            var knownRawPaths = Ledger.DiscoveryIssuePaths(clientInstanceId, ct);
            var observedRawTargets = new HashSet<string>(StringComparer.Ordinal);
            var directTargets = knownRawPaths.Where(path => DirectChild(path, root)).ToHashSet(StringComparer.Ordinal);
            IEnumerable<string> ObserveRawNames(string directory)
            {
                foreach (var path in RecycleDiscoveryNames?.Invoke(directory) ?? Directory.EnumerateFileSystemEntries(directory, "*", options))
                {
                    if (directory == root && directTargets.Contains(path)) observedRawTargets.Add(path);
                    yield return path;
                }
            }
            (string[] Paths, bool More)? ReadPage(string directory, string after, out bool accessFailed)
            {
                accessFailed = false;
                // Raw enumeration has a distinct stopwatch: a slow listing cannot
                // use up the budget for unrelated journaled or physical proofs.
                inspectionClock.Stop();
                rawClock.Start();
                try
                {
                    if (rawClock.Elapsed >= limit) return null;
                    var page = RecycleDiscoveryPaging.Page(ObserveRawNames(directory), after, Eligible, () =>
                    {
                        ct.ThrowIfCancellationRequested();
                        if (rawClock.Elapsed > limit)
                            throw new FileReferenceInspectionDeferredException("Recycle raw directory listing reached its budget.", routine: true);
                    }, RecycleDiscoveryPageSize);
                    proof.Verified.Add(RawTarget(directory));
                    return page;
                }
                catch (FileReferenceInspectionDeferredException) { return null; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { accessFailed = true; return null; }
                finally { rawClock.Stop(); inspectionClock.Start(); }
            }
            void RawFailure(string directory, bool accessFailed)
            {
                proof.Failures.Add(new(RawTarget(directory), accessFailed
                    ? "Recycle directory could not be enumerated; files are preserved."
                    : "Recycle directory listing could not complete within its inspection budget; files are preserved.",
                    "Check the mount, permissions and directory enumeration performance before retrying.", new(null, null, null, directory)));
            }
            bool ProcessCategory(string category, string after, bool retrying)
            {
                try
                {
                    if (!Eligible(category) || !cfg.Maintenance.RecycleBin.SplitByCategory || HasRecycleDestinationName(category)
                        || (File.GetAttributes(category) & FileAttributes.Directory) == 0)
                    {
                        next = new(fingerprint, RootAfter: category);
                        MarkDeferred();
                        return false;
                    }
                    if (!AccessibleTarget(category))
                    {
                        RawFailure(category, true);
                        next = new(fingerprint, RootAfter: category);
                        MarkDeferred();
                        return false;
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    next = new(fingerprint, RootAfter: category);
                    MarkDeferred();
                    return false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    RawFailure(category, true);
                    next = new(fingerprint, RootAfter: category);
                    MarkDeferred();
                    return false;
                }
                var page = ReadPage(category, after, out var accessFailed);
                if (page == null)
                {
                    // A category first reached after the root listing may have only
                    // a fraction of the raw budget left. Give it a fresh pass; if it
                    // also cannot finish then rotate to other categories and report it.
                    if (retrying || accessFailed)
                    {
                        RawFailure(category, accessFailed);
                        next = new(fingerprint, RootAfter: category);
                    }
                    else next = next with { Category = category, ChildAfter = after };
                    MarkDeferred();
                    return false;
                }
                foreach (var child in page.Value.Paths)
                {
                    CheckDiscovery();
                    next = next with { Category = category, ChildAfter = child };
                    AddLegacy(child, false);
                }
                if (page.Value.More)
                {
                    MarkDeferred();
                    return false;
                }
                next = new(fingerprint, RootAfter: category);
                return true;
            }
            try
            {
                if (position.Category.Length != 0)
                {
                    _ = ProcessCategory(position.Category, position.ChildAfter, retrying: true);
                    MarkDeferred(); // Previous pages were not verified in this preview.
                    proof.DiscoveryPosition = next.Save();
                    return owned;
                }
                var page = ReadPage(root, position.RootAfter, out var rootAccessFailed);
                if (page == null)
                {
                    next = position with { RootFailures = Math.Min(3, position.RootFailures + 1) };
                    if (rootAccessFailed || next.RootFailures == 3) RawFailure(root, rootAccessFailed);
                    MarkDeferred();
                    proof.DiscoveryPosition = next.Save();
                    return owned;
                }
                // Complete raw root listing above observed every exact old discovery
                // target, even those skipped by the page/eligibility cursor. Retire only
                // an obsolete listing scope, never a physical recycle reservation.
                foreach (var oldPath in knownRawPaths)
                {
                    if (string.Equals(oldPath, root, StringComparison.Ordinal)) continue;
                    if (!directTargets.Contains(oldPath) || !observedRawTargets.Contains(oldPath)
                        || !cfg.Maintenance.RecycleBin.SplitByCategory || !Eligible(oldPath) || HasRecycleDestinationName(oldPath))
                        proof.Retired.Add(RawTarget(oldPath));
                    else
                    {
                        try { if ((File.GetAttributes(oldPath) & FileAttributes.Directory) == 0) proof.Retired.Add(RawTarget(oldPath)); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Exact category may still exist. */ }
                    }
                }
                next = next with { RootFailures = 0 };
                foreach (var path in page.Value.Paths)
                {
                    CheckDiscovery();
                    if (IsCategory(path))
                    {
                        next = next with { Category = path, ChildAfter = "" };
                        if (!ProcessCategory(path, "", retrying: false))
                        {
                            proof.DiscoveryPosition = next.Save();
                            return owned;
                        }
                    }
                    else
                    {
                        next = new(fingerprint, RootAfter: path);
                        try { ClassifyRoot(path); }
                        catch (Exception ex) when (ex is not FileReferenceInspectionDeferredException && (ex is IOException or UnauthorizedAccessException))
                        {
                            // A timestamp-shaped directory can itself fail its child
                            // classification. Preserve that exact payload and continue.
                            proof.Failures.Add(new(RecycleLedger.Key(clientInstanceId, path), DiagnosticText.Error(ex),
                                "Verify the recycle mount, directory access and layout before retrying.", new(null, null, null, path)));
                            MarkDeferred();
                        }
                    }
                }
                if (page.Value.More)
                {
                    MarkDeferred();
                    proof.DiscoveryPosition = next.Save();
                    return owned;
                }
                proof.DiscoveryPosition = "";
                if (continued) MarkDeferred();
                else proof.RootVerified = !proof.PlanningDeferred;
                return owned;
            }
            catch (FileReferenceInspectionDeferredException)
            {
                MarkDeferred();
                proof.DiscoveryPosition = next.Save();
                return owned;
            }
        }
        try
        {
            foreach (var path in Children(root))
            {
                if (!Eligible(path)) continue;
                if (IsCategory(path))
                {
                    foreach (var child in Children(path)) AddLegacy(child, false);
                    continue;
                }
                ClassifyRoot(path);
            }
            CheckDiscovery();
        }
        catch (FileReferenceInspectionDeferredException) when (proof != null)
        {
            MarkDeferred();
            return owned;
        }

        bool AlreadyRecorded(string path) => recordedPaths.Contains(OrphanReferenceKey(Path.GetFullPath(path)));

        void AddLegacy(string path, bool ambiguous)
        {
            if (AlreadyRecorded(path) || reservedDestinations.Conflicts(path)) return;
            // A legacy directory must not roll up a separately journaled payload after a root or layout change.
            if (!ambiguous && reservedDestinations.Conflicts(path, directory: Directory.Exists(path))) return;
            var ownership = reservationOwnership.ForActive();
            var allowed = ownership == null ? true : ownership.CanRemove(path, Directory.Exists(path));
            if (allowed == null && ownership?.BudgetDeferred == true)
            {
                if (proof != null) { proof.Complete = false; proof.PlanningDeferred = true; }
                else throw new FileReferenceInspectionDeferredException("Legacy recycle reference inspection reached its budget.", routine: true);
                return;
            }
            ambiguous |= allowed != true;
            var entry = new RecycleEntry(RecycleLedger.Key(clientInstanceId, path), clientInstanceId, path, path,
                DateTimeOffset.UtcNow, path.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ? "needs-recovery" : sharedLegacy || ambiguous ? "ambiguous" : "legacy")
            { StorageRoot = root };
            if (previewBatch && proof != null && entry.State == "legacy" && (Directory.Exists(path) || issueTargets.Contains(entry.Key)))
            {
                // Complete the directory's preview proof during its own bounded discovery
                // turn. Journaled purge budget must not starve already discovered adoption.
                try
                {
                    var directory = Directory.Exists(path);
                    var identity = RecycleFileIdentity.ReadReviewedOrphan(path, directory);
                    var reviewedDirectories = new Dictionary<string, string>(StringComparer.Ordinal);
                    var files = InspectRecycleFiles(entry, ownership, reviewedDirectories, ct);
                    if (directory != Directory.Exists(path) || directory && !reviewedDirectories.ContainsKey(path)
                        || !directory && (files.Count != 1 || !RecycleReservationReferences.ExactPath(files[0].Path, path))
                        || identity == null || RecycleFileIdentity.ReadReviewedOrphan(path, directory) != identity)
                        throw new IOException("Legacy recycle payload changed during exact inspection.");
                    proof.Verified.Add(entry.Key);
                }
                catch (FileReferenceInspectionDeferredException ex) when (ex.Routine) { MarkDeferred(); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    proof.Failures.Add(new(entry.Key, DiagnosticText.Error(ex), "Verify the recycle mount and recorded paths before attempting recovery.", new(null, null, null, path)));
                    MarkDeferred(); return;
                }
            }
            owned.Add(entry);
        }
        ct.ThrowIfCancellationRequested();
        if (proof != null) proof.RootVerified = true;
        return owned;
    }

    private bool? RecycleDestinationPresent(RecycleEntry entry, Lazy<OrphanReferenceIndex> absence, string? root = null)
        => RecycleDestinationPresent(entry, absence, _paths, root);

    private static bool? RecycleDestinationPresent(RecycleEntry entry, Lazy<OrphanReferenceIndex> absence, IPathMappingService mapper, string? root = null)
    {
        bool? Present()
        {
            try { _ = File.GetAttributes(entry.Destination); return true; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        var observed = Present();
        if (observed != false) return observed;
        if (!RecycleLedger.MatchesDestinationOrigin(entry)) return null;
        root ??= entry.StorageRoot ?? Path.GetDirectoryName(entry.Destination);
        if (root == null || mapper.ValidateLocalPath(entry.Destination, root) != null
            || absence.Value.CanRemove(entry.Destination, directory: false, allowMissing: true) != true) return null;
        return Present();
    }

    // A current exact-path active receipt is independent; nested destinations and alternate physical spellings are not.
    private static bool RetiredPathConflicts(string active, string retired) =>
        !RecycleReservationReferences.ExactPath(active, retired)
        && (OrphanPathIsReserved([retired], active) || OrphanPathIsReserved([active], retired) && Directory.Exists(active));

    private static bool IsRetiredRecycleEntry(RecycleEntry entry) => entry.State is "restored" or "purged";

    private string[] ResidualRetiredPaths(IEnumerable<RecycleEntry> entries, CancellationToken ct, OrphanReferenceIndex.ReservationSnapshot? snapshot = null)
        => ResidualRecyclePaths(entries, _paths, ct, snapshot).ToArray();

    private static bool IsRecycleReservation(RecycleEntry entry) => entry.State is "preparing" or "needs-recovery" or "committed";

    private static bool OverlapsRecycleReservation(RecycleEntry entry, IEnumerable<RecycleEntry> retained) =>
        OrphanPathIsReserved(retained.Where(other => other.Key != entry.Key).SelectMany(RecycleReservationReferences.ActivePaths),
            entry.Destination, directory: Directory.Exists(entry.Destination));

    private bool IsCurrentRecycleEntry(RecycleEntry entry, string root, bool splitByCategory)
    {
        if (!IsRecycleDescendant(entry.Destination, root)) return false;
        // Pre-upgrade rows lack root provenance. Only accept the exact placement this layout would produce.
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(entry.Destination));
        var directPayload = parent != null && OrphanReferenceComparer.Equals(OrphanReferenceKey(parent), OrphanReferenceKey(root))
            && HasRecycleDestinationName(entry.Destination);
        var recordedRoot = entry.StorageRoot ?? (splitByCategory && !directPayload && parent != null ? Path.GetDirectoryName(parent) : parent);
        return recordedRoot != null
            && OrphanReferenceComparer.Equals(OrphanReferenceKey(Path.TrimEndingDirectorySeparator(Path.GetFullPath(recordedRoot))),
                OrphanReferenceKey(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))));
    }

    private static string EffectiveRecycleRoot(TorrentClientInstanceConfig cfg, string clientInstanceId) =>
        Path.TrimEndingDirectorySeparator(ClientRecycleDirectory(cfg, clientInstanceId) ?? ResolveRecycleRoot(cfg));

    private static bool IsRecycleDescendant(string path, string root)
        => OrphanPathIsReserved([root], path)
            && !OrphanPathIsReserved([path], root);

    internal static bool RecycleRootIsShared(TorrentarrConfig config, string instanceId, string root, CancellationToken ct = default)
    {
        var others = new List<string>();
        foreach (var (id, cfg) in config.GetAllTorrentClients())
        {
            if (id.Equals(instanceId, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(cfg.Maintenance.RecycleBin.Path) && cfg.Maintenance.PathMappings.Count == 0) continue;
            try { others.Add(EffectiveRecycleRoot(cfg, id)); }
            catch (IOException) { /* An unsafe split component cannot be used by that client. */ }
        }
        if (others.Count == 0) return false;
        if (OrphanPathIsReserved(others, root, directory: true)) return true;
        // A differently spelled root can still be the same directory through a local mount alias.
        return new OrphanReferenceIndex(new TorrentInventory(), ct, others)
            .CanRemove(root, directory: true, allowMissing: true) != true;
    }

    public IReadOnlyList<RecycleFileSnapshot> InspectRecycleFiles(RecycleEntry entry) => InspectRecycleFiles(entry, null);

    internal IReadOnlyDictionary<string, string> InspectEmptyRecycleDirectories(RecycleEntry entry, OrphanReferenceIndex? reservationOwnership, CancellationToken ct = default)
    {
        var directories = new Dictionary<string, string>(StringComparer.Ordinal);
        if (InspectRecycleFiles(entry, reservationOwnership, directories, ct).Count != 0 || !directories.ContainsKey(entry.Destination))
            throw new IOException("The reviewed recycle directory is no longer empty.");
        return directories;
    }

    internal IReadOnlyList<RecycleFileSnapshot> InspectRecycleFiles(RecycleEntry entry, OrphanReferenceIndex? reservationOwnership,
        Dictionary<string, string>? reviewedDirectories = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var cfg = _config.GetTorrentClient(entry.ClientInstanceId) ?? throw new InvalidOperationException("Unknown recycle owner.");
        var root = EffectiveRecycleRoot(cfg, entry.ClientInstanceId);
        if (!IsCurrentRecycleEntry(entry, root, cfg.Maintenance.RecycleBin.SplitByCategory) || _paths.ValidateLocalPath(entry.Destination, root) != null)
            throw new IOException("Recycle entry is inaccessible or outside its configured root.");
        if (!File.Exists(entry.Destination) && !Directory.Exists(entry.Destination)) throw new IOException("Recorded recycled content is missing; verify storage.");
        var files = new List<RecycleFileSnapshot>();
        var reserved = StorageReservations(ct, includeRecycleStorage: false);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void CheckBudget()
        {
            ct.ThrowIfCancellationRequested();
            if (clock.Elapsed > TimeSpan.FromSeconds(30)) throw new FileReferenceInspectionDeferredException("Recycle payload inspection reached its time budget; files are preserved.", routine: true);
        }
        // Keep only one enumerator per nesting level rather than retaining all
        // pending sibling paths in a wide directory. Never return partial proof.
        var pending = new Stack<IEnumerator<string>>();
        pending.Push(((IEnumerable<string>)[entry.Destination]).GetEnumerator());
        var rootDirectory = false;
        try
        {
            while (pending.TryPeek(out var children))
            {
                CheckBudget();
                if (!children.MoveNext())
                {
                    pending.Pop().Dispose();
                    continue;
                }
                var path = children.Current;
                if (_paths.ValidateLocalPath(path, root) != null) throw new IOException("Unsafe recycle path.");
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) when (reviewedDirectories == null) { continue; }
                catch (DirectoryNotFoundException) when (reviewedDirectories == null) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Recycle links require manual investigation.");
                var directory = attributes.HasFlag(FileAttributes.Directory);
                var isRoot = RecycleReservationReferences.ExactPath(path, entry.Destination);
                if (isRoot) rootDirectory = directory;
                // The root manifest already covers descendant payload aliases. Revalidate
                // it after inspection instead of repeating all manifests for every child.
                RequireReservationOwnership(path, directory, inspectPayload: isRoot);
                if (reserved.CanRemove(path, directory) != true)
                    throw new IOException("Recycle entry may contain reserved application storage; preserve it for review.");
                if (directory)
                {
                    if (reviewedDirectories != null)
                        reviewedDirectories.Add(path, RecycleFileIdentity.ReadReviewedOrphan(path, directory: true)
                            ?? throw new IOException("Recycle directory identity is unavailable."));
                    pending.Push(Directory.EnumerateFileSystemEntries(path).GetEnumerator());
                }
                else
                {
                    var info = new FileInfo(path); files.Add(new(path, info.Length, info.LastWriteTimeUtc.Ticks));
                }
            }
        }
        finally
        {
            while (pending.TryPop(out var children)) children.Dispose();
        }
        if (rootDirectory) RequireReservationOwnership(entry.Destination, directory: true, inspectPayload: true);
        CheckBudget();
        return files;

        void RequireReservationOwnership(string path, bool directory, bool inspectPayload)
        {
            if (reservationOwnership == null) return;
            var allowed = reservationOwnership.CanRemove(path, directory, inspectPayload: inspectPayload);
            if (allowed == true) return;
            if (allowed == null && reservationOwnership.BudgetDeferred)
                throw new FileReferenceInspectionDeferredException(reservationOwnership.Blocker ?? "Recycle reference inspection reached its budget.", routine: true);
            throw new IOException("Recycle entry may contain a physical alias of another durable recycle reservation.");
        }
    }

    public void RegisterLegacyRecycleEntry(string clientInstanceId, string path) => RegisterLegacyRecycleEntry(clientInstanceId, path, default);

    internal void RegisterLegacyRecycleEntry(string clientInstanceId, string path, CancellationToken ct)
    {
        var storageGeneration = CurrentStorageGeneration();
        var entry = InspectRecycleEntries(clientInstanceId, new RecyclePreviewEvidence(), ct, exactLegacyTarget: path).FirstOrDefault(e => e.Destination == path && e.State == "legacy")
            ?? throw new InvalidOperationException("Legacy recycle entry changed or file references are ambiguous.");
        var evidence = Ledger.ReadProtectiveEntries(ct: ct);
        var residual = ResidualRetiredPaths(evidence, ct);
        if (OrphanPathIsReserved(evidence.SelectMany(RecycleReservationReferences.ActivePaths).Concat(residual), path, Directory.Exists(path)))
            throw new InvalidOperationException("Legacy recycle entry overlaps a durable reservation; file references are ambiguous.");
        _ = InspectRecycleFiles(entry, new RecycleReservationReferences(evidence, residual, ct).ForActive(), ct: ct);
        ct.ThrowIfCancellationRequested();
        Ledger.Create(entry with { State = "committed", RecycledAt = DateTimeOffset.UtcNow }, storageGeneration, verifyGeneration: true);
    }

    public Task<long> PurgeRecycleEntryAsync(string clientInstanceId, string key, IReadOnlyList<RecycleFileSnapshot> files, CancellationToken ct = default,
        Action<long>? fileDeleted = null, IReadOnlyDictionary<string, string>? reviewedDirectories = null)
        => PurgeRecycleEntryCoreAsync(clientInstanceId, key, files, ct, fileDeleted, reviewedDirectories, null);

    internal async Task<long> PurgeRecycleEntryCoreAsync(string clientInstanceId, string key, IReadOnlyList<RecycleFileSnapshot> files,
        CancellationToken ct, Action<long>? fileDeleted, IReadOnlyDictionary<string, string>? reviewedDirectories,
        Action<string, bool>? afterStorageCheck, FileReferenceInspectionBudget? ownershipBudget = null)
    {
        using var configuration = _config.BeginOperation();
        var cfg = _config.GetTorrentClient(clientInstanceId) ?? throw new InvalidOperationException("Unknown client.");
        var entries = Ledger.ReadProtectiveEntries(ct: ct);
        var entry = entries.SingleOrDefault(e => e.Key == key && e.ClientInstanceId.Equals(clientInstanceId, StringComparison.OrdinalIgnoreCase));
        if (entry == null || entry.State != "committed" || !cfg.Maintenance.RecycleBin.Enabled || !cfg.Maintenance.RecycleBin.RetentionEnabled
            || (DateTimeOffset.UtcNow - entry.RecycledAt).TotalDays < cfg.Maintenance.RecycleBin.RetentionDays)
            throw new InvalidOperationException("Recycle entry is not eligible for retention.");
        if (cfg.Maintenance.RecycleBin.MaxFilesDeletedPerRun == 0) throw new IOException("Recycle purge budget is zero.");
        ownershipBudget ??= new FileReferenceInspectionBudget();
        OrphanReferenceIndex? RequireNoReservationConflict(IEnumerable<RecycleEntry> evidence, string? path = null, bool directory = false)
        {
            var residual = ResidualRetiredPaths(evidence, ct);
            if (residual.Any(retired => RetiredPathConflicts(entry.Destination, retired))
                || OverlapsRecycleReservation(entry, evidence.Where(IsRecycleReservation)))
                throw new IOException("Recycle entry overlaps another durable reservation; verify references before cleanup.");
            var ownership = new RecycleReservationReferences(evidence, residual, ct).ForActive(entry);
            if (!RecycleReservationReferences.IsSafe(ownership, entry.Destination, Directory.Exists(entry.Destination))
                || path != null && !RecycleReservationReferences.IsSafe(ownership, path, directory))
                throw new IOException("Recycle entry may contain a physical alias of another durable recycle reservation.");
            return ownership;
        }
        PreparedStorageCheck? PrepareReservationCheck(string path, bool directory)
        {
            return PreparedStorageCheck.Create(ct, (token, snapshot) =>
            {
                var evidence = Ledger.ReadProtectiveEntries(ct: token, captureAbsence: snapshot.RetirementFences.Add);
                var residual = ResidualRetiredPaths(evidence, token, snapshot);
                if (residual.Any(retired => RetiredPathConflicts(entry.Destination, retired))
                    || OverlapsRecycleReservation(entry, evidence.Where(IsRecycleReservation)))
                    throw new IOException("Recycle entry overlaps another durable reservation; verify references before cleanup.");
                return new RecycleReservationReferences(evidence, residual, token, snapshot).ForActive(entry)
                    ?? new OrphanReferenceIndex(new TorrentInventory(), token, allowSmb: true, snapshot: snapshot);
            }, index => index.CanRemove(entry.Destination, Directory.Exists(entry.Destination)) == true
                && (path == entry.Destination || index.CanRemove(path, directory) == true));
        }
        PreparedStorageCheck? PrepareApplicationCheck(string path, bool directory)
            => PreparedStorageCheck.Create(ct, (token, snapshot) => StorageReservations(token, includeRecycleStorage: false, snapshot: snapshot),
                index => index.CanRemove(path, directory) == true);
        var originalDirectories = new Dictionary<string, string>(StringComparer.Ordinal);
        var current = InspectRecycleFiles(entry, RequireNoReservationConflict(entries), originalDirectories, ct).ToDictionary(f => f.Path);
        if (files.Count == 0 && (reviewedDirectories == null || current.Count != 0 || !originalDirectories.ContainsKey(entry.Destination)))
            throw new IOException("Empty recycle cleanup requires reviewed empty directory identity evidence.");
        if (reviewedDirectories != null) RequireSameDirectories(originalDirectories, reviewedDirectories);

        long bytes = 0; var deleted = 0;
        foreach (var file in files.Take(cfg.Maintenance.RecycleBin.MaxFilesDeletedPerRun))
        {
            ct.ThrowIfCancellationRequested();
            if (!current.TryGetValue(file.Path, out var fresh) || fresh.Bytes != file.Bytes || fresh.LastWriteTicks != file.LastWriteTicks)
                throw new IOException("Recycle file changed after preview; check again.");
            var generation = CurrentStorageGeneration();
            await RequireLiveOwnershipAsync(file.Path, directory: false);
            using var reservation = PrepareReservationCheck(file.Path, directory: false);
            using var application = PrepareApplicationCheck(file.Path, directory: false);
            afterStorageCheck?.Invoke(file.Path, false);
            if (reservation == null || application == null || !ExecuteLocalRemoval(clientInstanceId, file.Path, generation, () => File.Delete(file.Path), ct, finalToken =>
            {
                if (!reservation.StillCurrent(finalToken) || !application.StillCurrent(finalToken)
                    || _paths.ValidateLocalPath(file.Path, EffectiveRecycleRoot(cfg, clientInstanceId), true) != null) return false;
                var info = new FileInfo(file.Path);
                return info.Length == file.Bytes && info.LastWriteTimeUtc.Ticks == file.LastWriteTicks
                    && file.ReviewedIdentity != null && file.ReviewedIdentity == RecycleFileIdentity.Read(file.Path);
            })) throw new IOException("Recycle file or storage references changed before deletion; check again.");
            bytes += file.Bytes;
            deleted++;
            fileDeleted?.Invoke(file.Bytes);
        }
        if (deleted == current.Count)
        {
            if (originalDirectories.Count != 0)
            {
                var currentDirectories = files.Count == 0 ? originalDirectories : InspectEmptyRecycleDirectories(entry, RequireNoReservationConflict(Ledger.ReadProtectiveEntries(ct: ct)), ct);
                RequireSameDirectories(currentDirectories, originalDirectories);
                foreach (var (directory, identity) in currentDirectories.OrderByDescending(pair => pair.Key.Length))
                {
                    ct.ThrowIfCancellationRequested();
                    var generation = CurrentStorageGeneration();
                    await RequireLiveOwnershipAsync(directory, directory: true);
                    using var reservation = PrepareReservationCheck(directory, directory: true);
                    using var application = PrepareApplicationCheck(directory, directory: true);
                    afterStorageCheck?.Invoke(directory, true);
                    if (reservation == null || application == null || !ExecuteLocalRemoval(clientInstanceId, directory, generation, () => Directory.Delete(directory), ct,
                        finalToken => reservation.StillCurrent(finalToken) && application.StillCurrent(finalToken)
                            && _paths.ValidateLocalPath(directory, EffectiveRecycleRoot(cfg, clientInstanceId)) == null
                            && !Directory.EnumerateFileSystemEntries(directory).Any()
                            && RecycleFileIdentity.ReadReviewedOrphan(directory, directory: true) == identity))
                        throw new IOException("Recycle directory changed or is no longer empty; check again.");
                }
            }
            try
            {
                _ = File.GetAttributes(entry.Destination);
                throw new IOException("Recycle destination was recreated during cleanup; verify storage.");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            Ledger.Write(entry with { State = "purged" });
        }
        return bytes;

        async Task RequireLiveOwnershipAsync(string path, bool directory)
        {
            if (!ownershipBudget.TryStart())
                throw new FileReferenceInspectionDeferredException("File-reference inspection budget reached; preview again to continue.");
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                var inventory = await _inventory.CollectAsync(_config.GetAllTorrentClients()
                    .Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Host) && pair.Value.Host != "CHANGE_ME")
                    .ToDictionary(pair => pair.Key, _ => FileOwnership, StringComparer.OrdinalIgnoreCase), ct);
                if (!_config.IsOperationCurrent()) throw new OperationCanceledException("Configuration changed during recycle reference inspection.");
                var native = new OrphanReferenceIndex(inventory, ct, allowSmb: true);
                if (native.CanRemove(entry.Destination, originalDirectories.ContainsKey(entry.Destination)) != true
                    || path != entry.Destination && native.CanRemove(path, directory) != true)
                    throw new FileReferenceInspectionDeferredException(native.Blocker ?? RecycleOwnershipUnavailable);
            }
            finally { ownershipBudget.Record(started); }
        }

        static void RequireSameDirectories(IReadOnlyDictionary<string, string> currentDirectories, IReadOnlyDictionary<string, string> expected)
        {
            if (currentDirectories.Count != expected.Count || currentDirectories.Any(pair =>
                !expected.TryGetValue(pair.Key, out var identity) || identity != pair.Value))
                throw new IOException("Recycle directory identity or contents changed after preview; check again.");
        }
    }

    private static bool IsKnownSmbShare(string path)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try { return SmbStorageProof.FindMount(path, FreeSpaceService.ReadLinuxStorageMounts()) is { IsSmb: true }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private string? ValidateFileSource(string source, TorrentClientInstanceConfig cfg)
        => ValidateSource(source, cfg) ?? (File.Exists(source) ? null : $"Expected a file at {source}.");

    private string? ValidateSource(string source, TorrentClientInstanceConfig cfg)
    {
        var full = Path.GetFullPath(source);
        if (!File.Exists(full) && !Directory.Exists(full)) return $"Path no longer exists: {full}";
        if (!IsConfiguredRoot(full, cfg)) return $"Path is outside configured roots: {full}";
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            return $"Refusing symlink or reparse point: {full}";
        var root = cfg.Maintenance.PathMappings.Select(m => m.LocalPath)
            .FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate) && _paths.IsSafeDescendant(full, candidate));
        if (root == null || _paths.ValidateLocalPath(full, root) != null || HasReparsePointInPath(full, Path.GetFullPath(root)))
            return $"Refusing path with a symlink or reparse-point ancestor: {full}";
        return null;
    }

    private bool IsConfiguredRoot(string path, TorrentClientInstanceConfig cfg)
        => cfg.Maintenance.PathMappings.Any(m =>
            !string.IsNullOrWhiteSpace(m.LocalPath) && _paths.IsSafeDescendant(path, m.LocalPath));

    private string BuildRecycleDestination(string source, string instanceId, string category, TorrentClientInstanceConfig cfg, CancellationToken ct, bool allowSmb = false,
        IReadOnlySet<string>? plannedPaths = null)
    {
        var root = EffectiveRecycleRoot(cfg, instanceId);
        // An uncategorized torrent has no category directory; preserve the existing layout.
        if (cfg.Maintenance.RecycleBin.SplitByCategory && !string.IsNullOrEmpty(category)) root = RecycleChildDirectory(root, category);
        var ancestor = root;
        while (!Directory.Exists(ancestor))
            ancestor = Path.GetDirectoryName(ancestor) ?? throw new IOException("Recycle root is inaccessible.");
        if (_paths.ValidateLocalPath(root, ancestor) != null) throw new IOException("Recycle root is inaccessible or unsafe.");
        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var baseName = $"{timestamp}-{Path.GetFileName(source)}";
        var destination = Path.Combine(root, baseName);
        var suffix = 0;
        var ledger = Ledger;
        while (File.Exists(destination) || Directory.Exists(destination) || ledger.Contains(instanceId, destination) || plannedPaths?.Contains(destination) == true)
            destination = Path.Combine(root, $"{timestamp}-{++suffix}-{Path.GetFileName(source)}");
        if (!CanStageRecycleDestination(destination, ct, allowSmb: allowSmb))
            throw new IOException("Recycle destination may overlap reserved application storage or another recycle receipt.");
        Directory.CreateDirectory(root);
        return destination;
    }

    public static string? ClientRecycleDirectory(TorrentClientInstanceConfig cfg, string instanceId)
        => !cfg.Maintenance.RecycleBin.SplitByClient
            || string.IsNullOrWhiteSpace(cfg.Maintenance.RecycleBin.Path) && cfg.Maintenance.PathMappings.Count == 0
            ? null : RecycleChildDirectory(ResolveRecycleRoot(cfg), instanceId);

    private static string ResolveRecycleRoot(TorrentClientInstanceConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.Maintenance.RecycleBin.Path))
            return Path.GetFullPath(cfg.Maintenance.RecycleBin.Path);
        var mapping = cfg.Maintenance.PathMappings.FirstOrDefault()
            ?? throw new InvalidOperationException("A path mapping is required for recycle-bin operations.");
        return Path.Combine(Path.GetFullPath(mapping.LocalPath), ".torrentarr-recycle");
    }

    private sealed class RecyclePublishedException(string destination)
        : IOException($"Source removal failed; copied content preserved at {destination}.");

    private sealed class ReviewedOrphanChangedException(Exception? cause = null)
        : IOException("The reviewed orphan path changed or could not be verified.", cause);

    private sealed class ReviewedRecycleChangedException(string message) : IOException(message);

    private Task<long> MoveToRecycleAsync(string source, string destination, CancellationToken ct, string recycleKey, Action<CancellationToken> verify, Action preflight) =>
        MoveRecycleFileAsync(source, destination, ct, recycleKey, restoring: false, verify: verify, preflight: preflight);

    private Task<long> RestoreRecycleMoveAsync(string source, string destination, string recycleKey, Action verify) =>
        MoveRecycleFileAsync(source, destination, CancellationToken.None, recycleKey, restoring: true, verify: _ => verify());

    private async Task<long> MoveRecycleFileAsync(string source, string destination, CancellationToken ct, string recycleKey, bool restoring,
        string? reviewedOrphanIdentity = null, Action<CancellationToken>? verify = null, Func<Task<bool>>? verifyOrphanAfterCopy = null, bool allowSmb = false,
        string? orphanScanRoot = null, Action? preflight = null)
    {
        ct.ThrowIfCancellationRequested();
        var initial = new FileInfo(source);
        var bytes = initial.Length;
        var reviewedModified = initial.LastWriteTimeUtc;
        // Only rollback of a previously journalled move can bypass revision admission.
        // The enclosing processing lease excludes renames; rollback never overwrites a recreated source.
        void VerifySource(CancellationToken token = default)
        {
            verify?.Invoke(token);
            // The orphan callback inspects durable reservations and may take time.
            // Check the reviewed file only after it, immediately before the move.
            if (!restoring && reviewedOrphanIdentity is not null)
            {
                try
                {
                    var file = new FileInfo(source);
                    if (!_config.IsOperationCurrent() || file.Length != bytes || file.LastWriteTimeUtc != reviewedModified
                        || RecycleFileIdentity.ReadReviewedOrphan(source, directory: false) != reviewedOrphanIdentity)
                        throw new ReviewedOrphanChangedException();
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && ex is not ReviewedOrphanChangedException)
                {
                    throw new ReviewedOrphanChangedException(ex);
                }
            }
        }
        PreparedStorageCheck? PrepareDestination(string path, CancellationToken token)
            => PreparedStorageCheck.Create(token, (deadline, snapshot) => RecycleDestinationOwnership(deadline, allowSmb, recycleKey, snapshot),
                index => index.CanRemove(path, directory: false, allowMissing: true) == true);

        void Changed()
        {
            if (verifyOrphanAfterCopy != null) throw new ReviewedOrphanChangedException();
            throw new ReviewedRecycleChangedException("The prepared recycle storage references changed.");
        }

        PreparedStorageCheck? admittedTemporary = null;
        string? admittedGeneration = null;
        CancellationToken admittedToken = default;
        void RequireCurrentGeneration()
        {
            if (!restoring && (admittedToken.IsCancellationRequested || CurrentStorageGeneration(bounded: true) != admittedGeneration || admittedToken.IsCancellationRequested)) Changed();
        }
        void Commit(Action action, string? temporaryPath = null)
        {
            if (restoring)
            {
                VerifySource();
                action();
                return;
            }
            var generation = CurrentStorageGeneration();
            using var sourceProof = PreparedStorageCheck.Create(ct, (token, snapshot) => orphanScanRoot != null
                    ? CreateOrphanOwnershipIndex(new TorrentInventory(), token, recycleKey, snapshot)
                    : StorageReservations(token, excludeRecycleKey: recycleKey, allowSmb: allowSmb, snapshot: snapshot),
                index => index.CanRemove(source, directory: false, scanRoot: orphanScanRoot) == true);
            using var destinationProof = PrepareDestination(destination, ct);
            using var temporaryProof = temporaryPath == null ? null : PrepareDestination(temporaryPath, ct);
            if (sourceProof == null || destinationProof == null || temporaryPath != null && temporaryProof == null) Changed();
            preflight?.Invoke();
            using var finalDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            finalDeadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                ConfigMutationGuard.AdmitAction(() =>
                {
                    var finalToken = finalDeadline.Token;
                    if (!_config.IsOperationCurrent() || CurrentStorageGeneration(bounded: true) != generation
                        || !sourceProof!.StillCurrent(finalToken) || !destinationProof!.StillCurrent(finalToken)) Changed();
                    VerifySource(finalToken);
                    if (CurrentStorageGeneration(bounded: true) != generation || finalToken.IsCancellationRequested) Changed();
                    admittedTemporary = temporaryProof;
                    admittedGeneration = generation;
                    admittedToken = finalToken;
                    try { action(); }
                    finally { admittedTemporary = null; admittedGeneration = null; admittedToken = default; }
                }, finalDeadline.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Changed(); }
        }
        // File.Move can copy across filesystems before failing to unlink the source.
        var sourceMount = FreeSpaceService.StorageIdentity(Path.GetDirectoryName(source)!, distinguishMounts: true);
        var destinationMount = FreeSpaceService.StorageIdentity(Path.GetDirectoryName(destination)!, distinguishMounts: true);
        var renamed = false;
        if (sourceMount == destinationMount)
        {
            try { Commit(() => File.Move(source, destination)); renamed = true; }
            catch (IOException ex) when (ex is not (ReviewedOrphanChangedException or ReviewedRecycleChangedException)) { }
        }
        if (!renamed)
        {
            // Keep the opened object's identity pinned until publication or cleanup.
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
            if (!Ledger.ReservePrivateCopy(recycleKey, temporary, ct))
                throw new ReviewedRecycleChangedException("The private recycle destination could not be reserved.");
            var parent = Path.GetDirectoryName(temporary)!;
            FileStream? input = null, output = null;
            string? parentIdentity = null, temporaryIdentity = null, sourceIdentity = null, sourceParentIdentity = null;
            var sourceModified = File.GetLastWriteTimeUtc(source);
            var published = false;
            var temporaryRetired = false;
            var temporaryStarted = false;
            bool IsOwnTemporary() => output != null && temporaryIdentity != null && parentIdentity != null
                && RecycleFileIdentity.ReadBackupIdentity(parent, directory: true) == parentIdentity
                && RecycleFileIdentity.ReadBackupIdentity(temporary, directory: false) == temporaryIdentity
                && RecycleFileIdentity.ReadBackupIdentity(output.SafeFileHandle) == temporaryIdentity;
            bool IsOwnSource() => input != null && sourceIdentity != null && sourceParentIdentity != null
                && RecycleFileIdentity.ReadBackupIdentity(Path.GetDirectoryName(source)!, directory: true) == sourceParentIdentity
                && RecycleFileIdentity.ReadBackupIdentity(source, directory: false) == sourceIdentity
                && RecycleFileIdentity.ReadBackupIdentity(input.SafeFileHandle) == sourceIdentity
                && input.Length == bytes && File.GetLastWriteTimeUtc(source) == sourceModified;
            bool CanUseTemporary(CancellationToken token) =>
                CanStageRecycleDestination(temporary, token, allowSmb, excludeRecycleKey: recycleKey);
            void Require(bool condition, string message)
            {
                if (condition) return;
                if (verifyOrphanAfterCopy != null) throw new ReviewedOrphanChangedException();
                throw new ReviewedRecycleChangedException(message);
            }
            void RequireTemporary(bool own) => Require((restoring ? CanUseTemporary(ct) : admittedTemporary?.StillCurrent(admittedToken) == true) && (!own || IsOwnTemporary()),
                "The private recycle copy or its references changed.");
            try
            {
                // Admit the actual unique file open, not only the parent directory creation.
                // Copying can be slow; do not hold admission during the transfer.
                Commit(() =>
                {
                    if (!Directory.Exists(parent))
                    {
                        if (!restoring) Changed();
                        RequireTemporary(own: false);
                        Directory.CreateDirectory(parent);
                    }
                    parentIdentity = RecycleFileIdentity.ReadBackupIdentity(parent, directory: true);
                    RequireTemporary(own: false);
                    RequireCurrentGeneration();
                    temporaryStarted = true;
                    output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
                    temporaryIdentity = RecycleFileIdentity.ReadBackupIdentity(output.SafeFileHandle);
                    Require(IsOwnTemporary(), "The created private recycle copy changed.");
                    RequireCurrentGeneration();
                }, temporary);
                // The durable reservation precedes CreateNew. Record pinned parent
                // evidence outside admission; failure preserves the private copy.
                if (parentIdentity == null || !Ledger.BindPrivateCopyParent(recycleKey, temporary, parentIdentity))
                    throw new ReviewedRecycleChangedException("The private recycle parent identity could not be reserved.");
                // Keep the copied source object pinned as well, so an inode cannot be reused
                // while final reservation/path verification is still running.
                sourceParentIdentity = RecycleFileIdentity.ReadBackupIdentity(Path.GetDirectoryName(source)!, directory: true);
                input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                sourceIdentity = RecycleFileIdentity.ReadBackupIdentity(input.SafeFileHandle);
                Require(IsOwnSource(), "The private recycle source changed.");
                await input.CopyToAsync(output!, ct);
                await output!.FlushAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (verifyOrphanAfterCopy != null && !await verifyOrphanAfterCopy())
                    throw new ReviewedOrphanChangedException();
                // Publish the verified copy and unlink its source as a single admitted commit.
                // A failed unlink keeps the published copy for recovery.
                Commit(() =>
                {
                    RequireTemporary(own: true);
                    // The reservation scan itself can be slow. Refresh source authorization,
                    // then check both opened objects again immediately before publication.
                    VerifySource(admittedToken);
                    Require(IsOwnTemporary() && IsOwnSource() && input!.Length == output!.Length,
                        "Recycle copy verification failed.");
                    RequireCurrentGeneration();
                    File.Move(temporary, destination);
                    published = true;
                    temporaryRetired = true;
                    try
                    {
                        if (RecycleFileIdentity.ReadBackupIdentity(parent, directory: true) != parentIdentity
                            || RecycleFileIdentity.ReadBackupIdentity(destination, directory: false) != temporaryIdentity
                            || !IsOwnSource())
                            throw new IOException("The published recycle copy or its source identity changed.");
                        // Rollback's verifier requires the original pathname to be
                        // absent before publication. Afterwards the pinned copy and
                        // source identities above prove the two actual objects.
                        if (!restoring) VerifySource(admittedToken);
                        RequireCurrentGeneration();
                        File.Delete(source);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException or OperationCanceledException)
                    { throw new RecyclePublishedException(destination); }
                }, temporary);
            }
            finally
            {
                try
                {
                    if (!published && output != null)
                    {
                        if (restoring)
                        {
                            if (CanUseTemporary(CancellationToken.None) && IsOwnTemporary())
                            {
                                File.Delete(temporary);
                                temporaryRetired = true;
                            }
                        }
                        else if (_config.IsOperationCurrent())
                        {
                            var generation = CurrentStorageGeneration();
                            using var temporaryProof = PrepareDestination(temporary, CancellationToken.None);
                            if (temporaryProof != null)
                            {
                                using var finalDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                                ConfigMutationGuard.AdmitAction(() =>
                                {
                                    if (_config.IsOperationCurrent() && CurrentStorageGeneration(bounded: true) == generation
                                        && temporaryProof.StillCurrent(finalDeadline.Token) && IsOwnTemporary()
                                        && CurrentStorageGeneration(bounded: true) == generation && !finalDeadline.IsCancellationRequested)
                                    {
                                        File.Delete(temporary);
                                        temporaryRetired = true;
                                    }
                                }, finalDeadline.Token);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException
                    or InvalidDataException or System.Text.Json.JsonException or Newtonsoft.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
                {
                    _logger.LogWarning(ex, "Unable to verify private recycle copy cleanup; content preserved.");
                }
                finally
                {
                    try { if (output != null) await output.DisposeAsync(); }
                    finally { if (input != null) await input.DisposeAsync(); }
                    if (temporaryRetired || !temporaryStarted)
                    {
                        try { Ledger.ReleasePrivateCopy(recycleKey, temporary); }
                        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or UnauthorizedAccessException)
                        { _logger.LogWarning("Private recycle reservation retirement deferred ({ErrorType}).", ex.GetType().Name); }
                    }
                }
            }
        }
        _logger.LogInformation("Moved {Source} to recycle bin {Destination}", source, destination);
        return bytes;
    }

    private static string RecycleSplitComponent(string value)
        => string.Concat(value.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    private static bool HasRecycleDestinationName(string path)
    {
        var name = Path.GetFileName(path);
        return name.Length > 18 && name[17] == '-'
            && DateTime.TryParseExact(name.AsSpan(0, 17), "yyyyMMddHHmmssfff", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static string RecycleChildDirectory(string root, string value)
    {
        var component = RecycleSplitComponent(value);
        if (string.IsNullOrWhiteSpace(component) || component is "." or ".."
            || OperatingSystem.IsWindows() && component.TrimEnd(' ', '.') != component)
            throw new IOException("A recycle split name does not identify a safe child directory. Change the split layout before retrying.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var child = Path.GetFullPath(Path.Combine(root, component));
        if (!IsRecycleDescendant(child, root) || !OrphanReferenceComparer.Equals(Path.GetDirectoryName(child), root))
            throw new IOException("A recycle split name does not identify a safe child directory. Change the split layout before retrying.");
        return child;
    }

    private static bool HasReparsePointInPath(string path, string root)
    {
        var current = new DirectoryInfo(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!);
        var rootFull = Path.TrimEndingDirectorySeparator(root);
        while (current != null && current.FullName.Length >= rootFull.Length)
        {
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            if (Path.TrimEndingDirectorySeparator(current.FullName).Equals(rootFull,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) break;
            current = current.Parent;
        }
        return false;
    }
}

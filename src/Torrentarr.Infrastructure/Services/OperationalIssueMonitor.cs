using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Publishes existing structured service observations; an unavailable observation never clears an issue.</summary>
public sealed class OperationalIssueMonitor(IServiceScopeFactory scopes, IOperationalIssueReporter issues,
    TorrentarrConfig config, ILogger<OperationalIssueMonitor> logger) : BackgroundService
{
    private sealed record MaintenanceCursor(string Scope, DateTimeOffset CompletedAt, string[] RunIds);
    private static string MaintenanceCursorKey(string scope) => "maintenance-monitor:v1:" + Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scope)));
    private const string PreviewRetryKind = "preview-retry:v1";
    private const string SharedPreviewRetryKey = "monitor:shared-storage-preview-retry:v1";
    private static bool IsSharedPreview(string code) => SharedStorageGuard.IsSharedIssue(code)
        || code is "maintenance.preview.native-file-layout-unknown" or NativeAliasRecovery.IssueCode;
    private const string VerifiedResolution = "Verified by background maintenance inspection";
    private readonly string _previewEpoch = Guid.NewGuid().ToString("N");
    private string? _activePreviewClient;
    private int _nextIncidentSubject;
    private sealed record PreviewRetry(string Client, string Fingerprint, DateTime Next, int DelayMinutes,
        DateTimeOffset Attempt, string Epoch, string State, long[] IssueIds, bool Shared = false);
    private static string PreviewKey(string client) => MaintenancePersistence.Key(client, "", PreviewRetryKind);
    private string PreviewFingerprint() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(new { config.Settings, config.TorrentClients, config.ArrInstances, config.Trackers, config.WebUI }))));
    private static PreviewRetry? ReadRetry(string key, string json, string fingerprint)
    {
        try
        {
            var state = Newtonsoft.Json.JsonConvert.DeserializeObject<PreviewRetry>(json);
            return state is { IssueIds: not null, DelayMinutes: >= 1 and <= 30 }
                && (state.Shared ? key == SharedPreviewRetryKey : state.Client is { Length: > 0 } && key == PreviewKey(state.Client))
                && state.Fingerprint == fingerprint && state.Next >= state.Attempt.UtcDateTime
                && state.State is "checking" or "waiting" or "blocked" ? state : null;
        }
        catch (Newtonsoft.Json.JsonException) { return null; }
    }

    internal Dictionary<long, OperationalRepairProgress> PreviewProgress(TorrentarrDbContext db, IEnumerable<OperationalIssue> issues)
    {
        var timeout = db.Database.IsRelational() ? db.Database.GetCommandTimeout() : null;
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("maintenance repair progress display");
            if (db.Database.IsRelational()) db.Database.SetCommandTimeout(1);
            var preview = issues.Where(issue => issue.ResolvedAt == null && issue.SubjectType == "preview").ToArray();
            if (preview.Length == 0) return [];
            var keys = preview.Select(issue => PreviewKey(issue.ClientInstance)).Append(SharedPreviewRetryKey).Distinct().ToArray();
            var fingerprint = PreviewFingerprint();
            var result = new Dictionary<long, OperationalRepairProgress>();
            foreach (var row in db.MaintenanceState.AsNoTracking().Where(row => keys.Contains(row.Key)).Select(row => new { row.Key, row.Data }).AsEnumerable())
            {
                if (ReadRetry(row.Key, row.Data, fingerprint) is not { } state) continue;
                var checking = state.State == "checking" && state.Epoch == _previewEpoch
                    && string.Equals(Volatile.Read(ref _activePreviewClient), state.Shared ? SharedPreviewRetryKey : state.Client, StringComparison.OrdinalIgnoreCase);
                var progress = checking ? new OperationalRepairProgress("checking", state.Attempt)
                    : new OperationalRepairProgress(state.State == "blocked" ? "blocked" : "waiting", state.Attempt, new DateTimeOffset(state.Next, TimeSpan.Zero));
                foreach (var issue in preview.Where(issue => (state.Shared ? IsSharedPreview(issue.Code) : string.Equals(issue.ClientInstance, state.Client, StringComparison.OrdinalIgnoreCase))
                    && state.IssueIds.Contains(issue.Id) && (state.Attempt.UtcDateTime > issue.LastObserved
                        || state.Shared && SharedStorageGuard.IsSharedIssue(issue.Code) && state.Attempt.UtcDateTime == issue.LastObserved))) result[issue.Id] = progress;
            }
            return result;
        }
        catch (Exception ex)
        {
            logger.LogDebug("Maintenance repair progress could not be read ({ErrorType}); issue remains visible", ex.GetType().Name);
            return [];
        }
        finally { if (db.Database.IsRelational()) db.Database.SetCommandTimeout(timeout); }
    }

    internal OperationalRepairProgress? RepairProgress(OperationalIssue issue, ProcessStatus? worker = null, DateTimeOffset? observedAt = null,
        IReadOnlyDictionary<long, OperationalRepairProgress>? previewProgress = null)
    {
        if (issue.ResolvedAt is { } resolved)
            return issue.Resolution is VerifiedResolution or ArrImportService.VerifiedQueueRoute or ArrImportService.VerifiedQueueAbsence
                || SharedStorageGuard.IsVerifiedResolution(issue.Code, issue.Resolution)
                || issue.Code == SharedStorageGuard.ProspectiveCode && issue.Resolution == SharedStorageGuard.VerifiedProspective
                || issue.Code == NativeAliasRecovery.IssueCode && issue.Resolution == NativeAliasRecovery.VerifiedResolution
                || issue.Code == MaintenanceCoordinator.DuplicateRecoveryIssueCode && issue.Resolution is ("Ordered native absence and retained payload verified." or "Native record removal was not dispatched or was refused.")
                || issue.Code == TorrentStateCommands.NativePolicyIssueCode && issue.Resolution is ("Exact current native policy state verified." or "Old request retired after authoritative native absence or incarnation replacement.")
                || issue.Code == TorrentStateCommands.NativePolicyUnreadableCode && issue.Resolution == "Repaired native policy evidence independently verified."
                || issue.Code == "worker.search" && issue.Resolution is ("Verified recovery"
                    or "Current search phases verified; historical submission outcome not inferred"
                    or "Failed search phases verified or disabled by current configuration")
                ? new("verified", VerifiedAt: new DateTimeOffset(resolved, TimeSpan.Zero)) : null;
        if (issue.SubjectType == "preview")
        {
            if (previewProgress == null)
            {
                using var scope = scopes.CreateScope();
                if (scope.ServiceProvider.GetService<TorrentarrDbContext>() is { } db) previewProgress = PreviewProgress(db, [issue]);
            }
            if (previewProgress?.TryGetValue(issue.Id, out var progress) == true) return progress;
        }

        var now = observedAt ?? DateTimeOffset.UtcNow;
        if (worker is { IsAlive: true, RestartRequested: false, LastHeartbeat: { } heartbeat }
            && worker.ConfigRevision == config.LatestRevision
            && string.Equals(worker.Name, issue.ArrInstance, StringComparison.OrdinalIgnoreCase))
        {
            var loop = issue.Code switch
            {
                "worker.search" => worker.Search,
                "worker.torrent" => worker.Torrent,
                _ => null
            };
            if (now.UtcDateTime >= heartbeat && now.UtcDateTime - heartbeat < TimeSpan.FromSeconds(15)
                && loop is { Phase: "Running", WakeAt: null }
                && loop.StartedAt.UtcDateTime > issue.LastObserved && loop.StartedAt.UtcDateTime <= heartbeat
                && now - loop.StartedAt <= WorkerLoopProgress.CycleTimeout
                && (loop.LastSuccess == null || loop.LastSuccess < loop.StartedAt))
                return new("checking", loop.StartedAt);
        }

        var evidence = issue.EvidenceForDisplay;
        if (issue.Code is MaintenanceCoordinator.DuplicateRecoveryIssueCode or TorrentStateCommands.NativePolicyIssueCode)
            return new("waiting", new DateTimeOffset(issue.LastObserved, TimeSpan.Zero),
                evidence?.AutomaticRecheckEligibleAt is { } retry && retry > now ? retry : null);
        if ((issue.Code is "import.preflight" or SharedStorageGuard.ProspectiveCode) && evidence?.AutomaticRecheckEligibleAt is { } eligibleAt
            && eligibleAt > now && eligibleAt.UtcDateTime > issue.LastObserved)
            return new("waiting", new DateTimeOffset(issue.LastObserved, TimeSpan.Zero), eligibleAt);

        // A dependency diagnosis is not evidence that a repair has been scheduled.
        var failure = evidence?.Failure;
        return failure is { Confidence: "observed" } &&
            (issue.ArrInstance.Length > 0 && failure.Cause is "rate-limit" or "service" or "dns" or "connection" or "timeout"
             || issue.Code is "automation.tracker-registration" or "automation.tracker-peer-limit"
                 && failure.Cause is "registration" or "peer-limit")
            ? new("upstream") : null;
    }

    private const string PendingImportCursorKey = "monitor:pending-import-cursor:v1";

    protected override Task ExecuteAsync(CancellationToken ct)
        => Task.WhenAll(MonitorAsync(ct), RecheckPreviewsAsync(ct), RecheckNativeDuplicatesAsync(ct));

    private async Task MonitorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var changed = config.GetConfigurationChangedToken();
            try
            {
                await InspectAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Operational observations unavailable ({ErrorType}); existing issues retained", ex.GetType().Name); }
            await WaitForConfigurationOrIntervalAsync(changed, ct);
        }
    }

    internal static async Task WaitForConfigurationOrIntervalAsync(CancellationToken changed, CancellationToken stopping)
    {
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(changed, stopping);
        try { await Task.Delay(TimeSpan.FromSeconds(15), wake.Token); }
        catch (OperationCanceledException) when (wake.IsCancellationRequested) { }
    }

    private async Task RecheckPreviewsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var changed = config.GetConfigurationChangedToken();
            try { await RecheckPreviewIssuesAsync(DateTime.UtcNow, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Maintenance issue recheck unavailable ({ErrorType}); existing issues retained", ex.GetType().Name); }
            await WaitForConfigurationOrIntervalAsync(changed, ct);
        }
    }

    // Native duplicate checks are small and time-sensitive. A long unrelated mapped
    // filesystem preview must not delay an otherwise eligible early retirement.
    private async Task RecheckNativeDuplicatesAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var changed = config.GetConfigurationChangedToken();
            try
            {
                using var scope = scopes.CreateScope();
                using var operation = config.BeginOperation();
                var services = scope.ServiceProvider;
                if (services.GetService<TorrentarrDbContext>() is { } db && services.GetService<ITorrentClientRegistry>() is { } registry)
                {
                    if (db.Database.IsRelational()) db.Database.SetCommandTimeout(1);
                    var now = DateTime.UtcNow;
                    var pending = await db.OperationalIssues.AsNoTracking().Where(issue => issue.ResolvedAt == null && issue.Code == SharedStorageGuard.PendingCode).ToArrayAsync(ct);
                    await SharedStorageGuard.RecoverNativePendingAsync(db, config, registry, issues, pending, now, ct);
                    if (services.GetService<ISeedingService>() is { } seeding)
                        await NativeDuplicateRetirement.RecoverAsync(db, config, registry, seeding, services.GetService<SharedFileFilterService>(), scopes, logger, now, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogDebug("Native duplicate inspection deferred ({ErrorType}); existing records retained.", ex.GetType().Name); }
            await WaitForConfigurationOrIntervalAsync(changed, ct);
        }
    }

    internal async Task RecheckPreviewIssuesAsync(DateTime now, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        using var operation = config.BeginOperation();
        var services = scope.ServiceProvider;
        if (services.GetService<ITorrentInventoryService>() is not { } inventory
            || services.GetService<TorrentarrDbContext>() is not { } db) return;

        if (db.Database.IsRelational()) db.Database.SetCommandTimeout(1);
        await SharedStorageGuard.UpdateProspectiveDiagnosticsAsync(db, config, issues, now, ct);
        var active = await db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null && i.SubjectType == "preview"
            && (i.Code == "maintenance.preview.tracker-list-failed" || i.Code == "maintenance.preview.file-list-failed"
                || i.Code == "maintenance.preview.native-file-layout-unknown" || i.Code == SharedStorageGuard.IssueCode || i.Code == SharedStorageGuard.UnreadableCode || i.Code == SharedStorageGuard.PendingCode || i.Code == NativeAliasRecovery.IssueCode
                || i.Code == "maintenance.preview.missing-file" || i.Code == "maintenance.preview.missing-mapping"
                || i.Code == "maintenance.preview.unmatched-prefix" || i.Code == "maintenance.preview.invalid-mapping"
                || i.Code == "maintenance.preview.inaccessible-local-root")).ToListAsync(ct);
        var fingerprint = PreviewFingerprint();
        var registry = services.GetService<ITorrentClientRegistry>();
        foreach (var issue in active.Where(issue => SharedStorageGuard.IsSharedIssue(issue.Code)).ToArray())
            if (await SharedStorageGuard.TryRetireHistoricalIssueAsync(db, config, registry, issue, ct)) active.Remove(issue);
        var sharedAvailable = services.GetService<IPathMappingService>() != null;
        if (sharedAvailable && registry != null)
        {
            await RecycleLedger.RecoverRetiredPrivateCopiesAsync(db, ct);
            await RecycleLedger.RecoverRetiredDestinationsAsync(db, ct);
            await SharedStorageGuard.RecoverProjectionClaimsAsync(db, config, registry, issues, ct);
            await SharedStorageGuard.RecoverScopedPendingAsync(db, config, registry, issues, now, ct);
            // Recheck the active set after independent scope recovery has closed exact warnings.
            var activeIds = active.Select(issue => issue.Id).ToArray();
            var stillActive = await db.OperationalIssues.AsNoTracking().Where(issue => activeIds.Contains(issue.Id) && issue.ResolvedAt == null)
                .Select(issue => issue.Id).ToArrayAsync(ct);
            active.RemoveAll(issue => !stillActive.Contains(issue.Id));
        }
        var pendingShared = sharedAvailable ? await SharedStorageGuard.PendingClientsAsync(db, config, ct, registry, issues, now)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sharedAvailable) pendingShared.UnionWith(await NativeAliasRecovery.PendingClientsAsync(db, config, registry, ct));
        var sharedIssues = sharedAvailable ? active.Where(issue => IsSharedPreview(issue.Code)
            && !SharedStorageGuard.IsScopedPendingIssue(db, config, registry, issue)).ToArray() : [];
        var ordinaryIssues = active.Where(issue => !sharedAvailable || !IsSharedPreview(issue.Code)).ToArray();
        var hasSharedWork = sharedIssues.Length > 0 || pendingShared.Count > 0;
        var activeKeys = ordinaryIssues.Select(issue => PreviewKey(issue.ClientInstance)).ToHashSet(StringComparer.Ordinal);
        if (hasSharedWork) activeKeys.Add(SharedPreviewRetryKey);
        var retries = new Dictionary<string, PreviewRetry>(StringComparer.Ordinal);
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("maintenance retry state inspection");
            var priorRows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith("||" + PreviewRetryKind)
                    || row.Key == SharedPreviewRetryKey).Select(row => new { row.Key, row.Data }).ToListAsync(ct);
            foreach (var row in priorRows)
            {
                if (activeKeys.Contains(row.Key) && ReadRetry(row.Key, row.Data, fingerprint) is { } state) retries[row.Key] = state;
                else await MaintenancePersistence.DeleteAsync(db, row.Key, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug("Maintenance retry state unavailable ({ErrorType}); inspection remains eligible", ex.GetType().Name);
        }
        DateTime Due(string key) => retries.GetValueOrDefault(key)?.Next ?? DateTime.MinValue;
        var clientId = ordinaryIssues.Where(i => i.LastObserved < now).Select(i => i.ClientInstance).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(id => Due(PreviewKey(id)) <= now).OrderBy(id => Due(PreviewKey(id))).ThenBy(id => id, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        var sharedInspection = (pendingShared.Count > 0 || sharedIssues.Any(issue => issue.LastObserved < now))
            && Due(SharedPreviewRetryKey) <= now && (clientId == null || Due(SharedPreviewRetryKey) <= Due(PreviewKey(clientId)));
        if (!sharedInspection && clientId == null) return;
        var group = (sharedInspection ? sharedIssues : ordinaryIssues.Where(i => i.ClientInstance.Equals(clientId, StringComparison.OrdinalIgnoreCase)))
            .Where(i => i.LastObserved < now).ToArray();
        var retryKey = sharedInspection ? SharedPreviewRetryKey : PreviewKey(clientId!);

        var required = InventoryRequirements.Metadata;
        foreach (var issue in group)
            required |= issue.Code switch
            {
                "maintenance.preview.tracker-list-failed" => InventoryRequirements.Trackers,
                "maintenance.preview.file-list-failed" => InventoryRequirements.Files,
                _ => InventoryRequirements.Files | InventoryRequirements.LocalFiles
            };
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var delay = Math.Clamp((retries.GetValueOrDefault(retryKey)?.DelayMinutes ?? 0) * 2, 1, 30);
        var attempt = new DateTimeOffset(now, TimeSpan.Zero);
        var retry = new PreviewRetry(clientId ?? "", fingerprint, now.AddMinutes(delay), delay, attempt, _previewEpoch, "checking", group.Select(issue => issue.Id).ToArray(), sharedInspection);
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("maintenance retry state update");
            MaintenancePersistence.Write(db, retryKey, retry);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        { logger.LogDebug("Maintenance retry state could not be saved ({ErrorType})", ex.GetType().Name); }
        Volatile.Write(ref _activePreviewClient, sharedInspection ? SharedPreviewRetryKey : clientId);
        var blocked = false;
        var needsRetry = true;
        var unresolvedIds = new List<long>();
        try
        {
            var candidateHash = !sharedInspection && group.Length == 1 ? SingleMissingTorrent(group[0]) : null;
            var requests = new Dictionary<string, InventoryRequirements>(StringComparer.OrdinalIgnoreCase);
            if (!sharedInspection) requests[clientId!] = required;
            else
                foreach (var id in config.GetAllTorrentClients().Where(pair => TorrentInventoryService.HasEndpoint(pair.Value)).Select(pair => pair.Key)
                    .Concat(group.Select(issue => issue.ClientInstance)).Distinct(StringComparer.OrdinalIgnoreCase))
                    requests[id] = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles | InventoryRequirements.GlobalOwnership;
            TorrentInventory result;
            try
            {
                result = await inventory.CollectAsync(requests, ct, candidateHash);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                blocked = true;
                unresolvedIds.AddRange(group.Select(issue => issue.Id));
                throw;
            }
            if (config.Revision != config.LatestRevision) return;
            var sharedCollisions = sharedInspection && services.GetService<IPathMappingService>() is { } pathMappings
                ? await SharedStorageGuard.ObserveAsync(db, result, config, pathMappings, issues, now, ct, services.GetService<ITorrentClientRegistry>()) : [];
            if (config.Revision != config.LatestRevision) return;
            blocked = sharedInspection ? !result.IsComplete : !result.InspectedClients.Contains(clientId!);
            var restoredLayout = sharedInspection && await SharedStorageGuard.RestoreConsolidatedNativeLayoutAsync(db, config, result, sharedCollisions, issues, now, ct);
            if (restoredLayout) retry = retry with { DelayMinutes = 1 };
            if (sharedInspection && registry != null && services.GetService<ISeedingService>() is { } pendingSeeding
                && services.GetService<IPathMappingService>() is { } pendingMappings)
            {
                await NativeAliasRecovery.RunRepairsAsync(db, config, registry, pendingSeeding, pendingMappings, issues, group, result, logger, ct);
            }
            foreach (var aliases in MaintenanceCoordinator.GroupPreviewIssues(group))
            {
                if (aliases[0].Code == "maintenance.preview.native-file-layout-unknown" && sharedInspection)
                {
                    if (aliases.Any(issue => NativeAliasRecovery.HasUnverifiedIssue(db, issue, result)))
                    { unresolvedIds.AddRange(aliases.Select(issue => issue.Id)); continue; }
                }
                if (aliases[0].Code == "maintenance.preview.native-file-layout-unknown" && sharedCollisions.Length > 0)
                {
                    var remaining = new List<OperationalIssue>();
                    foreach (var alias in aliases)
                        if (!await SharedStorageGuard.ConsolidateNativeLayoutAsync(db, config, alias, sharedCollisions, now, ct)) remaining.Add(alias);
                    if (remaining.Count == 0) continue;
                    if (remaining.Any(issue => !CanVerifyPreviewRecovery(issue, result)))
                    {
                        unresolvedIds.AddRange(remaining.Select(issue => issue.Id));
                        continue;
                    }
                    await issues.ResolveVerifiedAsync(ReportFor(remaining[0]), now, VerifiedResolution, ct);
                    continue;
                }
                if (aliases[0].Code == NativeAliasRecovery.IssueCode)
                {
                    foreach (var alias in aliases)
                        if (!await NativeAliasRecovery.TryResolveIssueAsync(db, config, registry, alias, ct)) unresolvedIds.Add(alias.Id);
                    continue;
                }
                if (SharedStorageGuard.IsSharedIssue(aliases[0].Code))
                {
                    foreach (var alias in aliases)
                        if (!await SharedStorageGuard.TryResolveSharedIssueAsync(db, config, alias, now, ct))
                            unresolvedIds.Add(alias.Id);
                    continue;
                }
                if (aliases.Any(issue => !CanVerifyPreviewRecovery(issue, result)))
                {
                    unresolvedIds.AddRange(aliases.Select(issue => issue.Id));
                    continue;
                }
                await issues.ResolveVerifiedAsync(ReportFor(aliases[0]), now, VerifiedResolution, ct);
            }
            var pendingAfter = sharedInspection ? await SharedStorageGuard.PendingClientsAsync(db, config, ct, registry, issues, now) : [];
            if (sharedInspection) pendingAfter.UnionWith(await NativeAliasRecovery.PendingClientsAsync(db, config, registry, ct));
            if (sharedInspection)
            {
                var newlyObserved = await db.OperationalIssues.AsNoTracking().Where(issue => issue.ResolvedAt == null
                    && (issue.Code == SharedStorageGuard.IssueCode || issue.Code == SharedStorageGuard.UnreadableCode || issue.Code == SharedStorageGuard.PendingCode)
                    && issue.SubjectType == "preview" && issue.LastObserved == now).Select(issue => issue.Id).ToArrayAsync(ct);
                retry = retry with { IssueIds = retry.IssueIds.Concat(newlyObserved).Distinct().ToArray() };
            }
            needsRetry = restoredLayout || unresolvedIds.Count > 0 || pendingAfter.Count > 0;
        }
        finally
        {
            Volatile.Write(ref _activePreviewClient, null);
            try
            {
                using var recovery = SqliteFailureLogging.EnterRecovery("maintenance retry outcome update");
                if (ct.IsCancellationRequested || config.Revision != config.LatestRevision || !needsRetry)
                    await MaintenancePersistence.DeleteAsync(db, retryKey, CancellationToken.None);
                else
                {
                    var next = now.Add(System.Diagnostics.Stopwatch.GetElapsedTime(started)).AddMinutes(retry.DelayMinutes);
                    MaintenancePersistence.Write(db, retryKey, retry with { Next = next, State = blocked ? "blocked" : "waiting" });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { logger.LogDebug("Maintenance retry outcome could not be saved ({ErrorType})", ex.GetType().Name); }
            if (!ct.IsCancellationRequested && config.Revision == config.LatestRevision && unresolvedIds.Count > 0)
            {
                var finished = now.Add(System.Diagnostics.Stopwatch.GetElapsedTime(started));
                try
                {
                    using var recovery = SqliteFailureLogging.EnterRecovery("maintenance repair attempt history");
                    db.OperationalRepairAttempts.AddRange(unresolvedIds.Select(id => new OperationalRepairAttempt
                    { IssueId = id, StartedAt = now, FinishedAt = finished, Outcome = blocked ? "blocked" : "not-verified" }));
                    await db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogDebug("Repair check history unavailable ({ErrorType}); issue remains open", ex.GetType().Name);
                }
            }
        }
    }

    private static string? SingleMissingTorrent(OperationalIssue issue)
    {
        // Sampled evidence still requires a full client inspection.
        if (issue.Code != "maintenance.preview.missing-file" || !TryReadMissingFileEvidence(issue, out var saved)
            || saved is not { AffectedTorrents: 1 } evidence
            || evidence.Files is not { Length: > 0 } files || evidence.AffectedFiles != files.Length) return null;
        var hash = files[0].TorrentHash;
        return !string.IsNullOrWhiteSpace(hash) && files.All(f => hash.Equals(f.TorrentHash, StringComparison.OrdinalIgnoreCase))
            ? hash : null;
    }

    private static OperationalIssueReport ReportFor(OperationalIssue issue) => new(issue.Code, issue.Category, issue.Title,
        issue.Impact, issue.Remediation, issue.ArrInstance, issue.ClientInstance, issue.SubjectType, issue.SubjectId, issue.Severity, issue.Target);

    private static bool SameAutomationIssue(OperationalIssue old, OperationalIssueReport current) => old.Code == current.Code
        && ClientIdentityQuery.Matches(old.ClientInstance, current.ClientInstance) && old.SubjectType == current.SubjectType
        && (old.SubjectType is "client" or "torrent" ? ClientIdentityQuery.Matches(old.SubjectId, current.SubjectId) : old.SubjectId == current.SubjectId);

    internal static async Task<int> EnrichIncidentSubjectsAsync(List<OperationalIssueReport> current,
        IReadOnlyList<OperationalIssue> active, NativeIssueSubjectLookup? lookup, int cursor, CancellationToken ct)
    {
        // Retain names only as exact-incarnation incident evidence, never as a native inventory.
        var missing = new List<int>();
        for (var index = 0; index < current.Count; index++)
        {
            var issue = current[index];
            if (issue.Evidence?.TorrentSubject is not { NativeAddedOn: > 0, NativeEndpointBinding: not null } subject) continue;
            var historical = active.Where(old => SameAutomationIssue(old, issue))
                .Select(old => old.EvidenceForDisplay?.TorrentSubject)
                .FirstOrDefault(old => old?.Name != null && NativeIssueSubjectLookup.MatchesIncarnation(old, subject));
            if (historical != null) current[index] = issue with { Evidence = issue.Evidence with { TorrentSubject = historical } };
            else missing.Add(index);
        }
        if (lookup == null || missing.Count == 0) return 0;
        var candidates = missing.OrderBy(index => current[index].ClientInstance, StringComparer.OrdinalIgnoreCase)
            .ThenBy(index => current[index].SubjectId, StringComparer.OrdinalIgnoreCase).ThenBy(index => current[index].Code, StringComparer.Ordinal).ToArray();
        var start = cursor % candidates.Length;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reads = 0;
        var visited = 0;
        while (visited < candidates.Length && reads < 32 && !budget.IsCancellationRequested)
        {
            var index = candidates[(start + visited++) % candidates.Length];
            var issue = current[index];
            var subject = issue.Evidence!.TorrentSubject!;
            if (unavailable.Contains(subject.ClientInstance)) continue;
            reads++;
            var (observed, clientUnavailable) = await lookup.GetAsync(subject.ClientInstance, subject.Hash, budget.Token);
            if (clientUnavailable)
            {
                unavailable.Add(subject.ClientInstance);
                while (visited < candidates.Length && string.Equals(current[candidates[(start + visited) % candidates.Length]].ClientInstance,
                    subject.ClientInstance, StringComparison.OrdinalIgnoreCase)) visited++;
            }
            else if (NativeIssueSubjectLookup.MatchesIncarnation(observed, subject))
                current[index] = issue with { Evidence = issue.Evidence with { TorrentSubject = observed } };
        }
        // Missing subjects and failed endpoints must not starve any later candidate.
        return (start + visited) % candidates.Length;
    }

    internal static IEnumerable<OperationalIssueReport> VisibleReplacementReports(IEnumerable<OperationalIssueReport> replacements,
        IEnumerable<OperationalIssue> previous, IEnumerable<OperationalIssue> persisted,
        IReadOnlyList<PendingOperationalIssue> pending, DateTime cutoff)
    {
        bool Visible(OperationalIssue row) => row.ResolvedAt == null && row.FirstObserved <= cutoff
            && (row.DismissedAt == null || row.Severity != "warning");
        bool SameScope(OperationalIssue row, OperationalIssueReport report) => SameAutomationIssue(row, report)
            && ClientIdentityQuery.Matches(row.ArrInstance, report.ArrInstance);
        var stillVisible = persisted.Where(row => Visible(row) && !pending.Any(update => update.Resolved
            && SameScope(row, update.Report) && row.LastObserved <= update.ObservedAt
            && (update.VerificationStartedAt == null || row.LastObserved < update.VerificationStartedAt))).ToDictionary(row => row.Id);
        foreach (var report in replacements)
        {
            if (TorrentAutomationService.KnownAffectedHashes(report.Evidence) is not { } current) continue;
            var covered = previous.Where(row => Visible(row) && SameScope(row, report)
                    && stillVisible.TryGetValue(row.Id, out var saved) && SameScope(saved, report))
                .SelectMany(row => (TorrentAutomationService.KnownAffectedHashes(row) ?? [])
                    .Intersect(TorrentAutomationService.KnownAffectedHashes(stillVisible[row.Id]) ?? [], StringComparer.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var hashes = current.Where(covered.Contains).ToArray();
            if (hashes.Length > 0)
                yield return report with { Evidence = report.Evidence! with { TorrentHashes = hashes, AffectedTorrents = hashes.Length } };
        }
    }

    private static bool CanVerifyPreviewRecovery(OperationalIssue issue, TorrentInventory result)
    {
        if (!result.InspectedClients.Contains(issue.ClientInstance)) return false;
        var items = result.Torrents.Where(i => i.Torrent.ClientInstanceId.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase));
        var diagnostics = result.Diagnostics.Where(d => d.ClientInstanceId.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase));
        return issue.Code switch
        {
            "maintenance.preview.tracker-list-failed" => items.All(t => t.TrackersComplete)
                && !diagnostics.Any(d => d.Code == "tracker-list-failed"),
            "maintenance.preview.file-list-failed" => items.All(t => t.FilesComplete)
                && !diagnostics.Any(d => d.Code is "file-list-failed" or "empty-file-list" or "file-enumeration-unsupported"),
            "maintenance.preview.missing-file" => CanVerifyMissingFiles(issue, result),
            "maintenance.preview.native-file-layout-unknown" => CanVerifyNativeLayout(issue, result),
            "maintenance.preview.missing-mapping" or "maintenance.preview.unmatched-prefix"
                or "maintenance.preview.invalid-mapping" or "maintenance.preview.inaccessible-local-root"
                => items.All(t => t.RecycleFilesComplete) && !diagnostics.Any(d => TorrentInventoryService.IsMappingBlocker(d.Code)
                    || d.Code is "unsafe-path" or "file-list-failed" or "empty-file-list" or "file-enumeration-unsupported"),
            _ => false
        };
    }

    internal static bool CanVerifyNativeLayout(OperationalIssue issue, TorrentInventory inventory)
        => issue.TryReadVerificationEvidence(out _) && inventory.InspectedClients.Contains(issue.ClientInstance)
            && inventory.Torrents.Where(item => item.Torrent.ClientInstanceId.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase))
                .All(item => item.FilesComplete && item.RecycleFilesComplete && !item.Files.Any(file => file.NativePathAmbiguous))
            && !inventory.Diagnostics.Any(d => d.ClientInstanceId.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase)
                && (TorrentInventoryService.IsMappingBlocker(d.Code) || d.Code is "native-file-layout-unknown" or "unsafe-path"
                    or "file-list-failed" or "empty-file-list" or "file-enumeration-unsupported" or "missing-file"
                    or "client-unavailable" or "client-disabled" or "torrent-list-failed"));

    internal static bool CanVerifyMissingFiles(OperationalIssue issue, TorrentInventory inventory)
    {
        if (!inventory.InspectedClients.Contains(issue.ClientInstance) || inventory.Diagnostics.Any(d =>
            d.ClientInstanceId.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase)
            && d.Code is "missing-file" or "missing-mapping" or "invalid-mapping" or "unmatched-prefix"
                or "unsafe-path" or "inaccessible-local-root" or "file-list-failed" or "empty-file-list" or "file-enumeration-unsupported"))
            return false;
        if (!TryReadMissingFileEvidence(issue, out var evidence)) return false;
        var examples = evidence?.Files ?? [];
        var sampled = evidence?.AffectedFiles > examples.Length;
        return inventory.Torrents.Where(item => item.Torrent.ClientInstanceId.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase))
            .All(item => item.RecycleFilesComplete && !item.Files.Any(file => file.ExpectedMissing && (sampled
                || examples.Any(example => (example.TorrentHash == null || example.TorrentHash.Equals(item.Torrent.Hash, StringComparison.OrdinalIgnoreCase))
                    && (example.ClientPath != null ? string.Equals(file.ClientPath, example.ClientPath, StringComparison.Ordinal)
                        : string.Equals(file.ExpectedLocalPath, example.LocalPath, StringComparison.Ordinal))))));
    }

    private static bool TryReadMissingFileEvidence(OperationalIssue issue, out IssueEvidence? evidence) =>
        issue.TryReadVerificationEvidence(out evidence)
        && (evidence?.Files is not { Length: > 0 } files || evidence.AffectedFiles > files.Length
            || files.All(file => !string.IsNullOrWhiteSpace(file.ClientPath ?? file.LocalPath)));

    private static bool AccountingBlocked(ProtectionDecision p) => p.State == "unknown"
        && p.UnknownReason == "tracker-accounting-unconfirmed" && !string.IsNullOrWhiteSpace(p.Tracker);

    private static bool DeadlineRisk(ProtectionDecision p) => p.DeadlineRisk is "warning" or "critical" or "unachievable";
    private static bool RoutineCooldown(ProtectionDecision p) =>
        p.AnnounceCooldownUntil > DateTimeOffset.UtcNow && (p.TrackerCause == "rate-limit" || TrackerRecovery.RateLimited(p.TrackerMessage));
    private static bool SeparateProtectionRisk(ProtectionDecision p) => p.NativeStopLimitRisk
        || !p.StoragePauseRisk && DeadlineRisk(p) && !p.SeedingInProgress
            && (RoutineCooldown(p)
                ? p.DeadlineMissed || p.LatestRecoveryStart is { } latest && p.AnnounceCooldownUntil > latest
                : !AccountingBlocked(p) || !NeedsAccountingAttention(p));
    internal static bool ProtectionRiskAbsent(ProtectionDecision p) => !SeparateProtectionRisk(p);
    private static bool NeedsAccountingAttention(ProtectionDecision p) => TorrentTracker.IsFailureStatus(p.TrackerStatus)
        || p.TrackerMessageReported || !string.IsNullOrWhiteSpace(p.TrackerMessage);
    private static bool RegistrationRejected(ProtectionDecision p) => !string.IsNullOrWhiteSpace(p.Tracker)
        && (p.TrackerRegistrationRejected || TrackerRecovery.IsRegistrationRejection(p.TrackerStatus, p.TrackerMessage));
    private static bool MatchesIssueSubject(OperationalIssue issue, ProtectionDecision decision)
        => issue.SubjectType == "torrent" ? decision.TorrentHash.Equals(issue.SubjectId, StringComparison.OrdinalIgnoreCase)
            : issue.SubjectType == "tracker" ? decision.Tracker == issue.SubjectId : decision.Tracker.Length == 0;

    internal static bool NetworkFailure(ProtectionDecision p) => !string.IsNullOrWhiteSpace(p.Tracker) && (p.TrackerNetworkFailure || p.TrackerStatus == 6 || TorrentTracker.IsFailureStatus(p.TrackerStatus) && new[]
    {
        "host not found", "could not resolve", "name or service not known", "name resolution",
        "no such host", "network is unreachable", "no route to host", "timed out"
    }.Any(message => p.TrackerMessage?.Contains(message, StringComparison.OrdinalIgnoreCase) == true));

    private static bool NetworkDependent(ProtectionDecision p) => NetworkFailure(p)
        || AccountingBlocked(p) && TorrentTracker.IsFailureStatus(p.TrackerStatus) && !p.TrackerMessageReported && string.IsNullOrWhiteSpace(p.TrackerMessage);

    internal static IEnumerable<OperationalIssueReport> TrackerAccountingIssues(IEnumerable<ProtectionDecision> decisions)
    {
        foreach (var client in decisions.GroupBy(p => p.ClientInstanceId, StringComparer.OrdinalIgnoreCase))
        {
            var networkHosts = client.Where(NetworkFailure).Select(p => p.Tracker).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // A tracker outage alone does not establish a client-wide connectivity problem.
            if (networkHosts.Count >= 2)
                yield return AccountingIssue(client.Where(p => networkHosts.Contains(p.Tracker)
                        && NetworkDependent(p)),
                    "automation.client-network", "Multiple tracker failures suggest a shared connectivity problem", "client", client.Key,
                    "Check DNS, VPN/proxy and interface binding on the torrent-client host. Verify successful tracker announces; keep affected torrents protected.").WithFailure(FailureDiagnostics.Create("tracker", "announce", "tracker-network", confidence: "suspected"));
            foreach (var tracker in client.Where(p => (RegistrationRejected(p) || AccountingBlocked(p) && NeedsAccountingAttention(p) && !RoutineCooldown(p))
                && (networkHosts.Count < 2 || !networkHosts.Contains(p.Tracker)
                || !NetworkDependent(p))).GroupBy(p => new
                {
                    p.Tracker,
                    Cause = RegistrationRejected(p) ? "registration"
                        : (p.TrackerCause ?? TrackerRecovery.Diagnose(p.TrackerMessage).Cause) == "peer-limit" ? "peer-limit" : "accounting"
                }))
            {
                // Uncontacted/refreshing trackers on paused torrents are not evidence of an outage.
                if (!tracker.Any(NeedsAccountingAttention)) continue;
                var peerLimit = tracker.Key.Cause == "peer-limit";
                var registration = tracker.Key.Cause == "registration";
                var trackerReview = registration && tracker.Any(d => d.TrackerReviewRequired);
                var diagnoses = tracker.Select(p => p.TrackerCause is { } cause
                    ? FailureDiagnostics.Create("tracker", "announce", cause, confidence: cause == "unknown" ? "unknown" : "reported")
                    : TrackerRecovery.Diagnose(p.TrackerMessage)).DistinctBy(d => d.Cause).ToArray();
                var diagnosis = diagnoses.Length == 1 ? diagnoses[0] : FailureDiagnostics.Create("tracker", "announce", "unknown", confidence: "unknown");
                var report = AccountingIssue(tracker,
                    peerLimit ? "automation.tracker-peer-limit" : registration ? "automation.tracker-registration" : "automation.tracker-accounting",
                    peerLimit ? "Tracker peer limit is blocking announces" : registration ? "Tracker registration needs attention" : "Tracker accounting is unavailable",
                    "tracker", tracker.Key.Tracker,
                    peerLimit ? "Review duplicate sessions in other torrent clients and tracker peer limits. Keep protected copies available; verify a successful announce before clearing HnR protection."
                        : registration ? "Review the recovery status for each torrent. Eligible cleanup removes the client entry and keeps its files."
                        : "Check the tracker response and client connectivity, then verify successful announces. Client seeding counters alone cannot establish tracker credit.").WithFailure(diagnosis);
                if (diagnosis.Cause == "rate-limit") report = report with { Severity = "warning" };
                yield return trackerReview ? report with
                {
                    Title = "Tracker review required for rejected registrations",
                    Remediation = "HnR protection blocks automatic cleanup. Torrentarr keeps the affected entries and files while it rechecks the client."
                } : report;
            }
        }
    }

    internal static IEnumerable<OperationalIssueReport> ProtectionIssues(IEnumerable<ProtectionDecision> decisions)
        => decisions.Where(SeparateProtectionRisk)
            .GroupBy(p => p.ClientInstanceId, StringComparer.OrdinalIgnoreCase)
            .SelectMany(client => client.GroupBy(p => p.Tracker).Select(group => AccountingIssue(group, "automation.protection", "Tracker obligation may be at risk",
                group.Key.Length > 0 ? "tracker" : "client", group.Key.Length > 0 ? group.Key : client.Key,
                "Review the affected torrents' tracker rules, deadlines, storage pauses and native seeding limits in Manage. Preserve them until their obligations are verified.")));

    private static OperationalIssueReport AccountingIssue(IEnumerable<ProtectionDecision> source, string code, string title,
        string subjectType, string subjectId, string remediation)
    {
        var rows = source.ToArray();
        var hashes = rows.Select(p => p.TorrentHash).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var torrents = hashes.Length;
        var trackers = string.Join(", ", rows.Select(p => p.Tracker).Distinct(StringComparer.OrdinalIgnoreCase));
        var messages = string.Join("; ", rows.Select(p => p.TrackerCause ?? TrackerRecovery.Diagnose(p.TrackerMessage).Cause).Where(cause => cause != "unknown").Distinct().Take(3));
        var risks = rows.Where(DeadlineRisk).Select(p => p.TorrentHash).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var missed = rows.Where(p => p.DeadlineMissed).Select(p => p.TorrentHash).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var trackerReview = rows.Where(p => p.TrackerReviewRequired).Select(p => p.TorrentHash).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var examples = rows.OrderByDescending(p => p.DeadlineMissed).ThenByDescending(p => p.DeadlineRisk is "critical" or "unachievable")
            .DistinctBy(p => p.TorrentHash, StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        return new(code, "automation", title,
            $"Trackers={trackers}; affected torrents={torrents}; {messages}. {risks} torrent(s) have HnR deadline risks.{(missed > 0 ? $" {missed} already missed the configured deadline." : "")}{(trackerReview > 0 ? $" Tracker review is required for {trackerReview} torrent(s) before cleanup." : "")} Torrents with unmet or unverified HnR obligations remain protected.",
            remediation, ClientInstance: rows[0].ClientInstanceId, SubjectType: subjectType, SubjectId: subjectId,
            Severity: code != "automation.protection" && rows.Any(p => p.DeadlineRisk is "critical" or "unachievable") ? "error" : "warning", Target: "maintenance",
            Evidence: new IssueEvidence(AffectedTorrents: torrents,
                Files: examples.Select(p => new MaintenanceDiagnosticExample(p.TorrentHash, p.TorrentHash, null, null)).ToArray(),
                TorrentHashes: hashes,
                Detail: string.Join("\n", examples.Select(p => $"{p.TorrentHash}: tracker={p.Tracker}; state={p.State}; deadline={p.Deadline:O}; {(p.DeadlineMissed ? "configured deadline missed; " : "")}risk={p.DeadlineRisk}; native stop risk={p.NativeStopLimitRisk}; storage pause={p.StoragePauseRisk}; cause={p.TrackerCause ?? TrackerRecovery.Diagnose(p.TrackerMessage).Cause}; recovery={p.RecoveryStatus}; next retry={p.NextTrackerRetry:O}; idle seeding time limit={p.IdleSeedingLimitAt:O}"))));
    }

    internal static bool CanResolveHnrDeferral(OperationalIssue issue, TorrentAutomationStatus status)
    {
        if (!issue.Code.StartsWith("torrent.removal.", StringComparison.Ordinal) || issue.SubjectType != "torrent"
            || !status.Inspections.Any(i => ClientIdentityQuery.Matches(i.ClientInstanceId, issue.ClientInstance) && i.ConsecutiveFailures == 0
                && i.LastSucceededAt > new DateTimeOffset(issue.LastObserved, TimeSpan.Zero))
            || !status.Protection.Any(p => ClientIdentityQuery.Matches(p.ClientInstanceId, issue.ClientInstance) && p.TorrentHash.Equals(issue.SubjectId, StringComparison.OrdinalIgnoreCase)))
            return false;
        try
        {
            var removal = issue.Evidence?.Removal;
            var blockers = removal?.Blockers;
            if (blockers is not { Count: > 0 } || !blockers.All(b => b != null && !string.IsNullOrEmpty(b.Code))) return false;
            var decision = new RemovalDecision(blockers);
            return decision.IsExpectedPolicyDeferral() && (blockers.Any(b => b.Code.StartsWith("hnr.", StringComparison.Ordinal))
                || issue.Code == "torrent.removal.RejectedByAllowlist" && removal?.Intent == "RejectedByAllowlist"
                    && blockers.Any(b => b.Code == "allowlist.hnr")
                    && decision.IsExpectedAllowlistDeferral());
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private static bool IsFreeSpaceDeferral(OperationalIssue issue)
    {
        var evidence = issue.Evidence;
        if (issue.Code == "import.stalled-blocklist")
            return evidence?.Detail == "IOException: The torrent recovered or was paused for free space.";
        if (issue.Code == "torrent.failed-category")
            return evidence?.Detail == "IOException: Free-space protection is holding the failed-category move.";
        if (evidence?.Removal is not { } removal) return false;
        if (removal.Blockers is { Count: > 0 } blockers)
            return blockers.All(b => b != null && !string.IsNullOrEmpty(b.Code))
                && blockers.Any(b => b.Code == "torrent.free-space-paused") && new RemovalDecision(blockers).IsExpectedPolicyDeferral();
        return issue.Code is "torrent.removal.StalledDownload" or "torrent.removal.UnregisteredDownload"
            && removal.Context?.EndsWith(FreeSpacePauseGuard.StallWaitReason, StringComparison.Ordinal) == true;
    }

    private static bool CanDeferFreeSpaceIssue(OperationalIssue issue, TorrentarrDbContext db, TorrentInfo torrent)
        => issue.Code switch
        {
            "import.stalled-blocklist" => ArrImportService.CanDeferStalledQueueIssue(db, torrent),
            "torrent.failed-category" => ArrImportService.CanDeferParkingIssue(db, torrent),
            _ => true
        };

    // Exact legacy message only: the removal guard previously reported its refusal as an execution failure.
    // Do not clear any mixed or actual remote failure, or pretend that the Arr dependency recovered.
    private static bool IsLegacyImportDeferral(MaintenanceRunSummary run) => run.Failed > 0
        && run.Errors.Count == run.Failed && run.Errors.All(error => error.EndsWith(
            ": import.rescue: Import rescue is pending or this failed outcome has already been rescued Next: Wait for reconciliation and preserve confirmed imports from failed outcomes.", StringComparison.Ordinal));

    private static bool IsCleanScheduledPartial(MaintenanceRunSummary run) => run is
    {
        Trigger: "scheduled", Result: "partial", Failed: 0, Errors.Count: 0, Blocked: 0, Pending: 0, Skipped: > 0,
        ClientInstanceIds.Count: 1, OperationResults.Count: > 0
    }
        && run.CompletedAt >= run.StartedAt && run.OperationResults.All(result => result.State == "ready"
            && result.Uninspectable == 0 && result.BlockedActions == 0
            && string.Equals(result.ClientInstanceId, run.ClientInstanceIds[0], StringComparison.OrdinalIgnoreCase));

    private static bool IsScheduleClaimFailure(MaintenanceRunSummary run) => run is
    { Trigger: "scheduled", Result: "failed", Failed: > 0, ClientInstanceIds.Count: 1 }
        && run.Errors is [MaintenanceCoordinator.ScheduleClaimSaveError];

    private static string ScheduleClaimImpact(string client, int count) =>
        DiagnosticText.Safe($"{count} action(s) failed for {client}. {MaintenanceCoordinator.ScheduleClaimSaveError}");

    private static string ScheduleClaimEvidence(MaintenanceRunSummary run) => DiagnosticText.Safe($"Maintenance schedule claim run: {run.RunId}");

    private sealed record MaintenancePair(string Client, MaintenanceOperation Operation);

    private static string MaintenanceClientScope(MaintenanceRunSummary run) => System.Text.Json.JsonSerializer.Serialize(
        run.ClientInstanceIds.Select(id => id.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal));

    private static MaintenancePair[]? MaintenanceOperationScope(MaintenanceRunSummary run)
    {
        var clients = run.ClientInstanceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (clients.Count == 0 || clients.Any(string.IsNullOrEmpty) || run.OperationResults.Count == 0
            || run.OperationResults.Any(r => !clients.Contains(r.ClientInstanceId) || !Enum.IsDefined(r.Operation))
            || clients.Any(client => !run.OperationResults.Any(r => ClientIdentityQuery.Matches(r.ClientInstanceId, client)))) return null;
        var pairs = run.OperationResults.Select(r => new MaintenancePair(r.ClientInstanceId.ToUpperInvariant(), r.Operation))
            .OrderBy(p => p.Client, StringComparer.Ordinal).ThenBy(p => p.Operation).ToArray();
        return pairs.Distinct().Count() == pairs.Length ? pairs : null;
    }

    private const string ScheduleClaimPrefix = "claim:";
    private static MaintenancePair[]? ScheduleClaimOperations(MaintenanceRunSummary run)
        => MaintenanceOperationScope(run) is { } pairs && pairs.Length == run.Failed
            && run.OperationResults.All(r => r.State == "failed" && r.Reason == MaintenanceCoordinator.ScheduleClaimSaveError)
            ? pairs : null;

    private static string ScheduleClaimScope(MaintenanceRunSummary run) => ScheduleClaimPrefix
        + (ScheduleClaimOperations(run) is { } pairs ? System.Text.Json.JsonSerializer.Serialize(pairs) : "unknown:" + MaintenanceClientScope(run));

    private const string MaintenanceExecutionPrefix = "execution:";
    private static string ExecutionScope(MaintenanceRunSummary run) => MaintenanceExecutionPrefix
        + (MaintenanceOperationScope(run) is { } pairs ? System.Text.Json.JsonSerializer.Serialize(pairs) : "unknown:" + MaintenanceClientScope(run));

    private static string ExecutionRunEvidence(MaintenanceRunSummary run) => DiagnosticText.Safe($"Maintenance execution run: {run.RunId}");
    private static bool ExecutionFailed(MaintenanceRunSummary run) => run.Failed > 0 || run.Errors.Count > 0 || run.Result == "failed";
    private static string ExecutionImpact(MaintenanceRunSummary run)
    {
        var summary = string.Join("; ", run.Errors.Distinct().Take(3));
        return run.Failed > 0 ? $"{run.Failed} action(s) failed for {string.Join(", ", run.ClientInstanceIds)}. {summary}"
            : summary.Length > 0 ? summary : "The selected maintenance run did not finish.";
    }

    private static bool CleanExecution(MaintenanceRunSummary run) => run is
    { Result: "success", Failed: 0, Errors.Count: 0, Blocked: 0, Pending: 0, Skipped: 0 }
        && run.CompletedAt >= run.StartedAt && run.Applied == run.Planned && MaintenanceOperationScope(run) != null;

    private static bool CoversOperations(MaintenanceRunSummary run, MaintenancePair[] required)
        => CleanExecution(run) && required.All(pair => run.OperationResults.Any(r =>
            pair.Client == r.ClientInstanceId.ToUpperInvariant() && pair.Operation == r.Operation
            && r.State == "ready" && r.Uninspectable == 0 && r.BlockedActions == 0 && string.IsNullOrEmpty(r.Reason)
            && (r.Examined > 0 || r.Excluded == 0 || r.Actionable > 0)));

    private async Task ResolveRecoveredExecutionsAsync(TorrentarrDbContext? db, IReadOnlyList<MaintenanceRunSummary> history,
        Dictionary<string, (MaintenanceRunSummary Run, DateTime ReportedAt)> newFailures, CancellationToken ct)
    {
        const string code = "maintenance.run";
        bool IsExecutionReport(OperationalIssueReport report) => report.Code == code && report.SubjectType == "maintenance"
            && report.ClientInstance == "" && report.ArrInstance == "";
        // Observe queued reports first: a concurrent flush can move one into the database.
        var pending = issues.Pending?.Where(p => IsExecutionReport(p.Report)).ToArray() ?? [];
        var active = new Dictionary<string, (OperationalIssueReport Report, DateTime ObservedAt)>(StringComparer.Ordinal);
        if (db != null)
            foreach (var row in await db.OperationalIssues.AsNoTracking().Where(i => i.Code == code && i.SubjectType == "maintenance"
                && i.ClientInstance == "" && i.ArrInstance == "" && i.ResolvedAt == null).ToListAsync(ct))
                if (row.TryReadVerificationEvidence(out var evidence)) active[row.SubjectId] = (ReportFor(row) with { Evidence = evidence }, row.LastObserved);
        foreach (var entry in pending)
            if (entry.Resolved) active.Remove(entry.Report.SubjectId);
            else if (!active.TryGetValue(entry.Report.SubjectId, out var saved) || entry.ObservedAt >= saved.ObservedAt)
                active[entry.Report.SubjectId] = (entry.Report, entry.ObservedAt);
        if (db == null)
            foreach (var (key, failure) in newFailures.Where(x => x.Key.StartsWith(MaintenanceExecutionPrefix, StringComparison.Ordinal)))
                active.TryAdd(key, (new(code, "system", "Maintenance execution failed", ExecutionImpact(failure.Run), "", SubjectType: "maintenance",
                    SubjectId: key, Target: "maintenance", Evidence: new(Detail: ExecutionRunEvidence(failure.Run))), failure.ReportedAt));

        foreach (var (report, observedAt) in active.Values)
        {
            var known = report.SubjectId.StartsWith(MaintenanceExecutionPrefix, StringComparison.Ordinal);
            MaintenancePair[]? required = null;
            if (known)
            {
                try { required = System.Text.Json.JsonSerializer.Deserialize<MaintenancePair[]>(report.SubjectId[MaintenanceExecutionPrefix.Length..]); }
                catch (System.Text.Json.JsonException) { continue; }
                if (required == null || required.Length == 0 || required.Any(p => p == null || string.IsNullOrEmpty(p.Client) || !Enum.IsDefined(p.Operation))
                    || report.SubjectId != MaintenanceExecutionPrefix + System.Text.Json.JsonSerializer.Serialize(required)) continue;
            }
            // Legacy client-only reports can be associated only with an exact, unambiguous retained failure.
            var matches = history.Where(run => run.CompletedAt!.Value.UtcDateTime <= observedAt && ExecutionFailed(run)
                && !IsScheduleClaimFailure(run) && !IsLegacyImportDeferral(run)
                && (known ? ExecutionScope(run) == report.SubjectId && report.Evidence?.Detail == ExecutionRunEvidence(run)
                    : MaintenanceClientScope(run) == report.SubjectId && DiagnosticText.Safe(ExecutionImpact(run)) == report.Impact)).Take(2).ToArray();
            var identified = matches.Length == 1 ? matches[0] : null;
            if (!known) required = identified == null ? null : MaintenanceOperationScope(identified);
            if (required == null || identified == null && !known) continue;
            var proof = history.LastOrDefault(run => CoversOperations(run, required)
                && (identified == null || run.StartedAt > identified.CompletedAt)
                && (run.StartedAt.UtcDateTime > observedAt || identified != null));
            if (proof == null) continue;
            var watermark = proof.StartedAt.UtcDateTime > observedAt ? proof.StartedAt.UtcDateTime : observedAt.AddTicks(1);
            await issues.ResolveVerifiedAsync(report, watermark, "A later maintenance run verified every affected client and operation without execution failures.", ct);
        }
    }

    private async Task ResolveRecoveredScheduleClaimsAsync(TorrentarrDbContext db, MaintenanceRunSummary[] history, CancellationToken ct)
    {
        bool IsClaimReport(OperationalIssueReport report) => report.Code == "maintenance.run" && report.SubjectType == "maintenance"
            && report.ClientInstance == "" && report.ArrInstance == "";
        var pending = issues.Pending?.Where(p => IsClaimReport(p.Report)).ToArray() ?? [];
        var active = new List<(OperationalIssueReport Report, DateTime ObservedAt)>();
        foreach (var row in await db.OperationalIssues.AsNoTracking().Where(i => i.Code == "maintenance.run" && i.SubjectType == "maintenance"
            && i.ClientInstance == "" && i.ArrInstance == "" && i.ResolvedAt == null).ToListAsync(ct))
            active.Add((ReportFor(row) with { Evidence = row.TryReadVerificationEvidence(out var evidence) ? evidence : new(Detail: "Unreadable") }, row.LastObserved));
        active.AddRange(pending.Where(p => !p.Resolved).Select(p => (p.Report, p.ObservedAt)));

        DateTime? RecoveryWatermark(OperationalIssueReport report, DateTime observedAt)
        {
            var known = report.SubjectId.StartsWith(ScheduleClaimPrefix, StringComparison.Ordinal);
            if ((!known && !report.SubjectId.StartsWith("[", StringComparison.Ordinal))
                || !report.Impact.EndsWith(MaintenanceCoordinator.ScheduleClaimSaveError, StringComparison.Ordinal)) return null;
            var failures = history.Where(run => IsScheduleClaimFailure(run)
                && run.CompletedAt!.Value.UtcDateTime <= observedAt
                && DiagnosticText.Safe(report.Impact) == ScheduleClaimImpact(run.ClientInstanceIds[0], run.Failed)
                && (known ? ScheduleClaimScope(run) == report.SubjectId : MaintenanceClientScope(run) == report.SubjectId)
                && (report.Evidence?.Detail == ScheduleClaimEvidence(run) || !known && report.Evidence == null)).Take(2).ToArray();
            var identified = failures.Length == 1 ? failures[0] : null;
            MaintenancePair[]? required = identified == null ? null : ScheduleClaimOperations(identified);
            if (known && identified == null && failures.Length == 0)
            {
                try { required = System.Text.Json.JsonSerializer.Deserialize<MaintenancePair[]>(report.SubjectId[ScheduleClaimPrefix.Length..]); }
                catch (System.Text.Json.JsonException) { return null; }
                if (report.Evidence?.Detail?.StartsWith("Maintenance schedule claim run: ", StringComparison.Ordinal) != true) return null;
            }
            if (required == null || required.Length == 0 || required.Any(p => p == null || string.IsNullOrEmpty(p.Client) || !Enum.IsDefined(p.Operation))
                || required.Distinct().Count() != required.Length || required.Select(p => p.Client).Distinct().Count() != 1
                || known && report.SubjectId != ScheduleClaimPrefix + System.Text.Json.JsonSerializer.Serialize(required)) return null;
            var exact = identified != null && report.Evidence?.Detail == ScheduleClaimEvidence(identified);
            // A transaction failed to claim the selected operations, not just the client.
            // Every selected cursor must be proven by a subsequent admitted run.
            var proof = required.Select(pair => history.LastOrDefault(run =>
                (IsCleanScheduledPartial(run) || run.Trigger == "scheduled" && CleanExecution(run))
                && MaintenanceOperationScope(run)?.Contains(pair) == true
                && run.OperationResults.Any(r => r.ClientInstanceId.ToUpperInvariant() == pair.Client
                    && r.Operation == pair.Operation && r.State == "ready" && r.Uninspectable == 0 && r.BlockedActions == 0)
                && (identified == null || run.StartedAt > identified.CompletedAt)
                && (run.StartedAt.UtcDateTime > observedAt || exact)
                && !history.Any(failure => IsScheduleClaimFailure(failure) && failure.CompletedAt >= run.StartedAt
                    && (ScheduleClaimOperations(failure)?.Contains(pair)
                        ?? failure.ClientInstanceIds.Any(client => client.ToUpperInvariant() == pair.Client))))).ToArray();
            if (proof.Any(run => run == null)) return null;
            var watermark = proof.Min(run => run!.StartedAt.UtcDateTime);
            return watermark > observedAt ? watermark : observedAt.AddTicks(1);
        }

        foreach (var group in active.GroupBy(item => item.Report.SubjectId))
        {
            if (pending.Any(p => p.Resolved && p.Report.SubjectId == group.Key)) continue;
            var proofs = group.Select(item => RecoveryWatermark(item.Report, item.ObservedAt)).ToArray();
            if (proofs.All(proof => proof.HasValue))
            {
                var latest = group.Select((item, index) => (item.Report, item.ObservedAt, Watermark: proofs[index]!.Value))
                    .MaxBy(item => item.ObservedAt);
                await issues.ResolveVerifiedAsync(latest.Report, latest.Watermark,
                    "Later scheduled maintenance runs verified every affected operation; the schedule claim recovered.", ct);
            }
        }
    }

    internal async Task InspectAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        using var operation = config.BeginOperation();
        services.GetService<ITorrentCacheService>()?.CleanExpired();
        if (services.GetService<IConfigReloader>() is { } reloader)
        {
            var state = reloader.GetStatus();
            if (state.State is "error" or "applied") await Observe(new("config.apply", "system", "Configuration could not be applied", $"File={DiagnosticText.Safe(reloader.ConfigPath)}; accepted revision={state.AcceptedRevision}; state={state.State}; error={DiagnosticText.Safe(state.Error)}; components: {string.Join("; ", state.Components.Select(c => $"{c.Key}: applied={c.Value.AppliedRevision}, error={DiagnosticText.Safe(c.Value.Error)}"))}.", "Open Config and correct the indicated settings in the saved configuration file. Save and verify that all components acknowledge the accepted revision.", Target: "config"), state.State == "error", ct);
            if (state.Components.TryGetValue("runtime", out var runtime)
                && (runtime.Error != null || runtime.AppliedRevision >= state.AcceptedRevision))
                await Observe(new("config.runtime", "system", "Runtime reconciliation needs attention",
                    DiagnosticText.Safe(runtime.Error ?? "Runtime reconciliation has recovered."),
                    "Review client connectivity and worker status. The saved configuration remains authoritative.", Target: "processes"), runtime.Error != null, ct);
        }
        if (services.GetService<TorrentarrDbContext>() is { } importDb)
        {
            var timeout = importDb.Database.IsRelational() ? importDb.Database.GetCommandTimeout() : null;
            try
            {
                using var recovery = SqliteFailureLogging.EnterRecovery("pending import inspection");
                if (importDb.Database.IsRelational()) importDb.Database.SetCommandTimeout(1);
                await InspectPendingImportScopesAsync(importDb, services.GetService<ITorrentClientRegistry>(), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            { logger.LogDebug("Pending import inspection could not complete ({ErrorType}); other checks continue", ex.GetType().Name); }
            finally { if (importDb.Database.IsRelational()) importDb.Database.SetCommandTimeout(timeout); }
        }
        var storageMeasuredAt = DateTime.UtcNow;
        var disks = services.GetService<IFreeSpaceService>() is { } storage
            ? await storage.GetFreeSpaceStatsAsync(ct)
            : [];
        await InspectConfigurationAsync(services, disks, ct);
        if (services.GetService<IConnectivityService>() is { LastChecked: not null } network)
            await Observe(new("network.internet", "system", "Configured connectivity checks failed", $"Last connectivity check={network.LastChecked:O}; connected={network.IsConnected}. {network.FailureReason ?? "Client reachability and configured HTTP/TCP probes did not establish connectivity; no further probe detail was supplied."}", "Check the host network, DNS and configured connectivity hosts."), !network.IsConnected, ct);
        if (services.GetService<ITorrentClientRegistry>() is { } clients)
            foreach (var (id, cfg) in config.GetAllTorrentClients().Where(p => !p.Value.Disabled && !string.IsNullOrWhiteSpace(p.Value.Host) && p.Value.Host != "CHANGE_ME"))
            {
                using var failureObservation = FailureObservation.Begin();
                FailureDiagnosis? connectionFailure = null;
                var reachable = false;
                var evidence = $"No registered session for '{id}'. " + ((clients as QBittorrentConnectionManager)?.GetConnectionErrors().GetValueOrDefault(id) ?? "No connection failure detail was recorded.");
                try
                {
                    if (clients.GetClient(id) is { } client)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        var version = await client.GetVersionAsync(timeout.Token);
                        reachable = !string.IsNullOrWhiteSpace(version);
                        evidence = reachable ? $"Version probe succeeded: {version}" : "Version probe returned an empty response.";
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { connectionFailure = FailureDiagnostics.FromException(ex, "torrent client", "version probe"); evidence = DiagnosticText.Error(ex); logger.LogWarning("Torrent client connectivity check failed for {Instance}: {Evidence}", id, evidence); }
                await Observe(new OperationalIssueReport("client.connection", "system", "Torrent client is disconnected", $"Client={id}; type={cfg.Type}; endpoint={DiagnosticText.Safe(cfg.Host)}:{cfg.Port}; operation=version probe; {evidence} Torrent management and ownership inspection are incomplete.", "Check the client address, credentials and network.", ClientInstance: id, Target: "config").WithFailure(connectionFailure ?? failureObservation.Failure), !reachable, ct);
            }
        if (services.GetService<WorkerProcessSupervisor>() is { } workers)
            foreach (var (id, state) in await workers.GetProcessStatusAsync())
            {
                var healthy = HasHealthyProgress(state, DateTimeOffset.UtcNow);
                var issue = new OperationalIssueReport("worker.lifecycle", "system", "Worker is not making healthy progress", $"Worker={id}; PID={state.ProcessId}; alive={state.IsAlive}; status={state.Status}; last exit={state.LastExitCode}; last failure={state.LastFailure ?? "none recorded"}; restarts={state.RestartCount}; started={state.StartTime:O}; heartbeat={state.LastHeartbeat:O}; config revision={state.ConfigRevision}. Torrent loop={state.Torrent?.Phase ?? "unavailable"}, last success={state.Torrent?.LastSuccess:O}; search loop={state.Search?.Phase ?? "unavailable"}, last success={state.Search?.LastSuccess:O}.", "Check worker logs and connection settings; restart after correcting the cause.", ArrInstance: id, Target: "processes");
                if (!state.IsAlive) await issues.ReportAsync(issue, ct); else if (healthy) await issues.ResolveAsync(issue, ct);
            }
        var storageObservations = services.GetService<FreeSpaceObservations>();
        var storageDb = services.GetService<TorrentarrDbContext>();
        // Snapshot pending failures first: a concurrent flush can move them into the database,
        // but must not disappear between the persisted and pending reads.
        var pendingReserves = (issues.Pending ?? []).SelectMany(p => p.BufferedFailure is { Resolved: false } b
                ? new[] { p, b } : new[] { p })
            .Where(p => !p.Resolved && p.Report.Code == "storage.reserve").ToArray();
        var activeReserves = storageDb == null ? [] : await storageDb.OperationalIssues.AsNoTracking()
            .Where(i => i.Code == "storage.reserve" && i.ResolvedAt == null).ToListAsync(ct);
        foreach (var disk in disks)
        {
            static bool IsMeasurementFailure(IssueEvidence? evidence) =>
                evidence?.Failure is { Operation: "measure reserve", Cause: "storage-access" };
            var prior = activeReserves.Where(old => ClientIdentityQuery.Matches(disk.ClientInstanceId, old.ClientInstance)
                && old.SubjectId == disk.Path).ToArray();
            var pending = pendingReserves.Where(p => ClientIdentityQuery.Matches(disk.ClientInstanceId, p.Report.ClientInstance)
                && p.Report.SubjectId == disk.Path).ToArray();
            var priorEnforcement = prior.Any(old => !old.TryReadVerificationEvidence(out var evidence) || !IsMeasurementFailure(evidence))
                || pending.Any(p => !IsMeasurementFailure(p.Report.Evidence));
            var priorMeasurement = prior.Any(old => old.TryReadVerificationEvidence(out var evidence) && IsMeasurementFailure(evidence))
                || pending.Any(p => IsMeasurementFailure(p.Report.Evidence));
            var enforcement = disk.EnforcementFailed == true || priorEnforcement;
            var failure = disk.Error ?? (disk.EnforcementFailed == true ? disk.BlockedReason : null);
            var report = new OperationalIssueReport("storage.reserve", "system", "Download storage needs attention",
                $"Client={disk.ClientInstanceId}; path={disk.Path}; free={disk.FreeBytes} bytes; reserve={disk.ThresholdBytes} bytes; failure={DiagnosticText.Safe(failure)}."
                    + (disk.Error != null && enforcement ? " Prior enforcement remains unverified." : ""),
                "Check the monitored path, torrent client connectivity, and free space manager logs. Emergency storage pauses can interrupt tracker obligations; restore capacity promptly.",
                ClientInstance: disk.ClientInstanceId, SubjectType: "storage", SubjectId: disk.Path, Severity: "warning", Target: "config", Evidence: new IssueEvidence(Failure: disk.Error != null && !enforcement
                    ? FailureDiagnostics.Create("storage", "measure reserve", "storage-access")
                    : FailureDiagnostics.Create("storage", "enforce reserve", "unknown", confidence: "unknown")));
            if (disk.Error != null || disk.EnforcementFailed == true) await issues.ReportAsync(report, ct);
            else if (disk.AllocationVerificationStartedAt is { } verified)
                await issues.ResolveVerifiedAsync(report, verified.UtcDateTime, "Verified a subsequent storage allocation pass and current disk access.", ct);
            else if (priorMeasurement && !priorEnforcement)
                // Current disk access cannot prove a preceding enforcement failure recovered.
                await issues.ResolveVerifiedAsync(report, storageMeasuredAt, "Verified current access to the monitored storage path.", ct);
            else if (storageObservations == null && storageDb == null) await issues.ResolveAsync(report, ct);
        }
        if (storageDb != null)
        {
            foreach (var old in activeReserves)
            {
                if (disks.Any(d => ClientIdentityQuery.Matches(d.ClientInstanceId, old.ClientInstance) && d.Path == old.SubjectId)) continue;
                var client = config.GetTorrentClient(old.ClientInstance);
                if (client is { Disabled: false } && client.FreeSpace.Any(m => m.Enabled && m.Path == old.SubjectId)) continue;
                await issues.ResolveAsync(new(old.Code, old.Category, old.Title, old.Impact, old.Remediation,
                    old.ArrInstance, old.ClientInstance, old.SubjectType, old.SubjectId, old.Severity, old.Target), ct);
            }
        }
        if (services.GetService<TorrentAutomationService>() is { } automation && config.IsOperationCurrent())
        {
            var state = automation.GetStatus(includeProtectionSummary: false);
            var db = services.GetRequiredService<TorrentarrDbContext>();
            var inventoryReadCache = new AutomationInventorySnapshot.ReadCache();
            if (!config.IsOperationCurrent()) return;
            var current = TrackerAccountingIssues(state.Protection).ToList();
            foreach (var tracker in state.TrackerIssues.Where(t => t.RequiresAttention
                && automation.HasCurrentTrackerIssueObservation(t, db, inventoryReadCache) && !state.Protection.Any(p =>
                ClientIdentityQuery.Matches(p.ClientInstanceId, t.ClientInstanceId) && p.TorrentHash.Equals(t.TorrentHash, StringComparison.OrdinalIgnoreCase) && RegistrationRejected(p))))
            {
                var identity = automation.ObservedIdentity(db, tracker.ClientInstanceId, tracker.TorrentHash, inventoryReadCache, ct);
                if (identity == null || identity.AddedOn != tracker.AddedOn) continue;
                current.Add(new("automation.tracker", "automation", "Tracker response needs attention", $"hash={tracker.TorrentHash}; client={tracker.ClientInstanceId}; added={tracker.AddedOn}; {tracker.Reason}", "Inspect tracker status and protection settings before taking action.", ClientInstance: tracker.ClientInstanceId, SubjectType: "torrent", SubjectId: tracker.TorrentHash, Severity: "warning", Target: "maintenance",
                    Evidence: new(TorrentSubject: new(tracker.ClientInstanceId, tracker.TorrentHash, null, null, tracker.AddedOn, identity.EndpointBinding))));
            }
            foreach (var group in state.Recovery.Where(r => r.RequiresAttention && r.Stage is not ("new" or "checked"))
                .GroupBy(r => (r.ClientInstanceId, Hash: r.TorrentHash.ToUpperInvariant())))
            {
                var recovery = group.First();
                var detail = string.Join("\n", group.Select(r => $"operation={r.Operation}; stage={r.Stage}; attempts={r.Attempts}; failure since={r.FailureSince:O}; {r.Reason}"));
                current.Add(new("automation.recovery", "automation", "Torrent recovery is pending", $"hash={recovery.TorrentHash}; {detail}",
                    "Inspect the recovery status and storage access; do not remove protection evidence.", ClientInstance: recovery.ClientInstanceId, SubjectType: "torrent", SubjectId: recovery.TorrentHash,
                    Severity: "warning", Target: "maintenance", Evidence: new IssueEvidence(Operations: group.Select(r => r.Operation.ToString()).Distinct().ToArray(), AffectedTorrents: 1,
                        TorrentSubject: new(recovery.ClientInstanceId, recovery.TorrentHash, null, null, recovery.VerifiedAddedOn, recovery.VerifiedEndpointBinding))));
            }
            foreach (var group in state.UnreadableEvidence.GroupBy(e => (e.Code, e.ClientInstanceId, Hash: e.TorrentHash.ToUpperInvariant())))
            {
                var evidence = group.First();
                var operations = group.Where(e => e.Operation.HasValue).Select(e => e.Operation!.Value.ToString()).Distinct().ToArray();
                current.Add(new(evidence.Code + "-evidence", "automation", "Saved automation evidence is unreadable", "The previous maintenance record could not be read; its raw evidence is retained."
                    + (operations.Length > 0 ? " Operations: " + string.Join(", ", operations) + "." : ""),
                    "Inspect the maintenance database and restore the affected record from verified evidence before retrying.", ClientInstance: evidence.ClientInstanceId,
                    SubjectType: "torrent", SubjectId: evidence.TorrentHash, Severity: "warning", Target: "maintenance",
                    Evidence: operations.Length > 0 ? new IssueEvidence(Operations: operations, AffectedTorrents: 1) : null));
            }
            current.AddRange(ProtectionIssues(state.Protection));
            foreach (var inspection in state.Inspections)
                if (inspection.ConsecutiveFailures > 0 || inspection.LastSucceededAt.HasValue)
                    await Observe(new("automation.inspection", "system", "Torrent protection inspection is unavailable", $"Client={inspection.ClientInstanceId}; consecutive inspection failures={inspection.ConsecutiveFailures}; last success={inspection.LastSucceededAt:O}; next attempt={inspection.NextAttempt:O}. Previous protection evidence is retained. Failure={inspection.LastError ?? "No failure detail supplied by this inspection implementation."}", "Check client connectivity and tracker access before retrying.", ClientInstance: inspection.ClientInstanceId, Target: "maintenance"), inspection.ConsecutiveFailures > 0, ct);
            // A cold cache can fill across multiple budgeted passes. Until then, absence is inconclusive.
            var inspected = state.Inspections.Where(i => i.ConsecutiveFailures == 0 && i.LastSucceededAt.HasValue
                && automation.CompletedInventoryStartedAt(i.ClientInstanceId, i.LastSucceededAt.Value, db, inventoryReadCache) != default)
                .ToDictionary(i => i.ClientInstanceId, i => i.LastSucceededAt!.Value, StringComparer.OrdinalIgnoreCase);
            var deferrals = await db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null && i.SubjectType == "torrent"
                && (i.Code.StartsWith("torrent.removal.") || i.Code == "import.stalled-blocklist" || i.Code == "torrent.failed-category")).ToListAsync(ct);
            bool AllOlderDeferrals(OperationalIssue issue, DateTime watermark, Func<OperationalIssue, bool> deferrable)
                => deferrals.Where(row => row.LastObserved < watermark && row.Code == issue.Code && row.SubjectId == issue.SubjectId
                    && ClientIdentityQuery.Matches(row.ArrInstance, issue.ArrInstance) && ClientIdentityQuery.Matches(row.ClientInstance, issue.ClientInstance))
                    .All(deferrable);
            foreach (var old in deferrals)
            {
                try
                {
                    if (IsFreeSpaceDeferral(old) && automation.VerifiedManagedPause(old, db) is { } paused
                        && CanDeferFreeSpaceIssue(old, db, paused.Torrent)
                        && AllOlderDeferrals(old, paused.Started, IsFreeSpaceDeferral))
                        await issues.ResolveVerifiedAsync(ReportFor(old), paused.Started,
                            "Tracked in Manage; the free-space allocator is still managing the pause", ct);
                    else if (inspected.TryGetValue(old.ClientInstance, out var completedAt)
                        && automation.CompletedInventoryStartedAt(old.ClientInstance, completedAt, db, inventoryReadCache) != default && CanResolveHnrDeferral(old, state)
                        && automation.VerifiedDispositionAt(old, [old.SubjectId]) is { } dispositionAt
                        && AllOlderDeferrals(old, dispositionAt, row => CanResolveHnrDeferral(row, state)))
                        await issues.ResolveVerifiedAsync(ReportFor(old), dispositionAt,
                            "Tracked in Manage; current HnR disposition verified, not a removal authorization", ct);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or Newtonsoft.Json.JsonException or InvalidDataException)
                {
                    logger.LogDebug("Unable to verify pause deferral for issue {Id}: {ErrorType}", old.Id, ex.GetType().Name);
                }
            }
            var activeAutomationIssues = await db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null && (i.Code == "automation.tracker" || i.Code == "automation.recovery" || i.Code == "automation.tracker-evidence" || i.Code == "automation.recovery-evidence" || i.Code == "automation.tracker-registration-evidence" || i.Code == "automation.protection" || i.Code == "automation.tracker-accounting" || i.Code == "automation.client-network" || i.Code == "automation.tracker-peer-limit" || i.Code == "automation.tracker-registration")).ToListAsync(ct);
            var previous = activeAutomationIssues.Where(i => inspected.ContainsKey(i.ClientInstance)).ToArray();
            _nextIncidentSubject = await EnrichIncidentSubjectsAsync(current, activeAutomationIssues,
                services.GetService<NativeIssueSubjectLookup>(), _nextIncidentSubject, ct);
            foreach (var issue in current)
            {
                var report = issue;
                if (issue.Evidence is { TorrentHashes: not null } evidence)
                    report = issue with
                    {
                        Evidence = TorrentAutomationService.MergeAffectedScope(evidence,
                        activeAutomationIssues.Where(old => SameAutomationIssue(old, issue)).Select(TorrentAutomationService.RecordedAffectedEvidence))
                    };
                await issues.ReportAsync(report, ct);
            }
            // Reporting a group can add hashes, reopen a row, or preserve its acknowledgement.
            // Only already-visible coverage from before reporting can replace an older issue.
            var previousIds = previous.Select(i => i.Id).ToArray();
            var persisted = await db.OperationalIssues.AsNoTracking().Where(i => previousIds.Contains(i.Id) && i.ResolvedAt == null).ToListAsync(ct);
            var visible = VisibleReplacementReports(current, previous, persisted, issues.Pending ?? [], DateTime.UtcNow - OperationalIssue.VisibilityGracePeriod).ToArray();
            foreach (var old in previous.Where(i => !current.Any(r => SameAutomationIssue(i, r))))
            {
                var inventoryStarted = automation.CompletedInventoryStartedAt(old.ClientInstance, inspected[old.ClientInstance], db, inventoryReadCache).UtcDateTime;
                if (inventoryStarted <= old.LastObserved) continue;
                var report = ReportFor(old);
                // The reporter resolves all older persisted aliases for this exact subject. Each must have
                // independent evidence (or identical scope), while newer observations keep their watermark.
                var pendingAliases = (issues.Pending ?? []).Where(p => !p.Resolved).Select(p => new OperationalIssue
                {
                    Code = p.Report.Code,
                    ArrInstance = p.Report.ArrInstance,
                    ClientInstance = p.Report.ClientInstance,
                    SubjectType = p.Report.SubjectType,
                    SubjectId = p.Report.SubjectId,
                    LastObserved = p.ObservedAt,
                    EvidenceJson = p.Report.Evidence == null ? null : System.Text.Json.JsonSerializer.Serialize(p.Report.Evidence)
                });
                var aliases = previous.Concat(pendingAliases).Where(i => SameAutomationIssue(i, report) && (OperationalIssueReporter.IsClientSubject(report) || i.SubjectId == old.SubjectId)
                    && ClientIdentityQuery.Matches(i.ArrInstance, old.ArrInstance) && i.LastObserved < inventoryStarted).ToArray();
                if (OperationalIssueReporter.IsAffectedGroup(report))
                {
                    var scopes = aliases.Select(TorrentAutomationService.KnownAffectedHashes).ToArray();
                    if (scopes.Any(hashes => hashes == null)) continue;
                    var verifiedHashes = scopes.SelectMany(hashes => hashes!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    report = report with { Evidence = new IssueEvidence(AffectedTorrents: verifiedHashes.Length, TorrentHashes: verifiedHashes) };
                }
                DateTime? VerifiedAliases(Func<OperationalIssue, DateTime?> verify)
                {
                    var proof = aliases.Select(verify).ToArray();
                    return proof.All(at => at.HasValue) ? proof.Min() : null;
                }
                if (state.UnreadableEvidence.Any(e => e.Code == old.Code && ClientIdentityQuery.Matches(e.ClientInstanceId, old.ClientInstance)
                    && ClientIdentityQuery.Matches(e.TorrentHash, old.SubjectId))) continue;
                if (old.Code is "automation.tracker-evidence" or "automation.recovery-evidence" or "automation.tracker-registration-evidence")
                {
                    await issues.ResolveVerifiedAsync(report, inventoryStarted, "Saved automation evidence is readable or retired; no torrent removal was authorized", ct);
                    continue;
                }
                if (old.Code == "automation.recovery")
                {
                    var recovery = state.Recovery.Where(r => r.ClientInstanceId.Equals(old.ClientInstance, StringComparison.OrdinalIgnoreCase)
                        && r.TorrentHash.Equals(old.SubjectId, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (recovery.Length > 0 && recovery.All(r => r.DeferredByFreeSpaceAt?.UtcDateTime == inventoryStarted)
                        && VerifiedAliases(row => row.TryReadVerificationEvidence(out var evidence)
                            && evidence?.Operations is { Length: > 0 } operations
                            && operations.All(op => op == nameof(MaintenanceOperation.RepairPaused))
                            && recovery.All(r => r.DeferredByFreeSpaceAt!.Value.UtcDateTime > row.LastObserved)
                            ? recovery.Min(r => r.DeferredByFreeSpaceAt!.Value.UtcDateTime) : null) is { } pausedAt)
                    {
                        await issues.ResolveVerifiedAsync(report, pausedAt,
                            "Tracked in Manage; free-space protection owns the pause. Recheck completion has not been verified", ct);
                        continue;
                    }
                    if (recovery.Any(r => !r.RequiresAttention)) continue;
                }
                // The exact affected entries no longer exist. Unrelated, uncontacted torrents using the same tracker
                // must not keep this historical incident open; a newly reported rejection still takes precedence.
                if (VerifiedAliases(automation.VerifiedAffectedRegistrationEntriesAbsent) is { } absenceVerifiedAt)
                {
                    await issues.ResolveVerifiedAsync(report, absenceVerifiedAt, "Confirmed all affected entries are absent from the client", ct);
                    continue;
                }
                if (VerifiedAliases(row => automation.VerifiedAffectedScope(row, (_, _) => false)?.Started) is { } excludedOrAbsentAt)
                {
                    await issues.ResolveVerifiedAsync(report, excludedOrAbsentAt,
                        "All recorded affected entries are absent or explicitly excluded; HnR protection was not cleared", ct);
                    continue;
                }
                if (old.Code == "automation.client-network")
                {
                    var visibleReplacements = visible.Where(r => r.Code is "automation.tracker-accounting" or "automation.tracker-peer-limit" or "automation.tracker-registration").ToArray();
                    var verified = aliases.Select(row => automation.VerifiedTrackerRecovery(row, visibleReplacements)).ToArray();
                    if (verified.All(proof => proof.HasValue))
                    {
                        var resolutions = verified.Select(proof => proof!.Value.Resolution).Distinct().ToArray();
                        await issues.ResolveVerifiedAsync(report, verified.Min(proof => proof!.Value.Started),
                            resolutions.Length == 1 ? resolutions[0] : "Verified affected tracker disposition for every historical client alias; HnR protection remains active", ct);
                    }
                    continue;
                }
                if (old.Code == "automation.protection")
                {
                    DateTime? VerifiedProtection(OperationalIssue row, Func<ProtectionDecision, bool> condition)
                        => automation.VerifiedAffectedScope(row, (hash, _) =>
                        {
                            var decisions = state.Protection.Where(p => ClientIdentityQuery.Matches(p.ClientInstanceId, row.ClientInstance)
                                && p.TorrentHash.Equals(hash, StringComparison.OrdinalIgnoreCase) && (row.SubjectType == "client" || MatchesIssueSubject(row, p))).ToArray();
                            return decisions.Length > 0 && decisions.All(p => ProtectionRiskAbsent(p) && condition(p));
                        })?.Started;
                    // This issue describes independent deadline/native-stop risks, not HnR clearance.
                    // A fresh unknown tracker-account state does not keep a *repaired* native-stop risk open.
                    if (VerifiedAliases(row => VerifiedProtection(row, p => p.StoragePauseRisk || !(AccountingBlocked(p) && NeedsAccountingAttention(p) && DeadlineRisk(p) && !RoutineCooldown(p)))) is { } protectionAt)
                    {
                        var resolution = VerifiedAliases(row => VerifiedProtection(row, p => p.StoragePauseRisk)).HasValue
                            ? "Tracked in Manage; the free-space allocator is still managing the pause"
                            : "Current affected-entry protection disposition verified in Manage; tracker-account clearance was not verified";
                        await issues.ResolveVerifiedAsync(report, protectionAt, resolution, ct);
                        continue;
                    }
                }
                if (old.Code == "automation.tracker" && state.TrackerIssues.FirstOrDefault(t => t.HeldByHnr
                    && ClientIdentityQuery.Matches(t.ClientInstanceId, old.ClientInstance) && t.TorrentHash.Equals(old.SubjectId, StringComparison.OrdinalIgnoreCase)) is { } held
                    && held.ObservedAt?.UtcDateTime > old.LastObserved
                    && VerifiedAliases(row => automation.VerifiedDispositionAt(row, [held.TorrentHash], held.AddedOn)) is { } dispositionAt)
                {
                    await issues.ResolveVerifiedAsync(report, dispositionAt, "Tracked in Manage; HnR protection still holds this torrent", ct);
                    continue;
                }
                var affectedHashes = TorrentAutomationService.KnownAffectedHashes(report.Evidence);
                bool InAffectedScope(ProtectionDecision p) => affectedHashes == null || affectedHashes.Contains(p.TorrentHash, StringComparer.OrdinalIgnoreCase);
                if (old.Code == "automation.tracker-accounting" && state.Protection.Any(p => InAffectedScope(p) &&
                    ClientIdentityQuery.Matches(p.ClientInstanceId, old.ClientInstance) && MatchesIssueSubject(old, p) && RoutineCooldown(p)))
                    continue;
                var blocked = state.Protection.Where(p => InAffectedScope(p) && ClientIdentityQuery.Matches(p.ClientInstanceId, old.ClientInstance)
                    && (old.Code == "automation.protection"
                        ? MatchesIssueSubject(old, p) && (DeadlineRisk(p) || p.NativeStopLimitRisk || p.StoragePauseRisk)
                        : old.Code is "automation.tracker-accounting" or "automation.tracker-peer-limit" or "automation.tracker-registration"
                            && p.Tracker == old.SubjectId && AccountingBlocked(p))).ToArray();
                if (old.Code == "automation.tracker-registration" && report.Evidence?.TorrentHashes is { } registrationHashes
                    && (state.UnreadableEvidence.Any(e => e.Code == old.Code && ClientIdentityQuery.Matches(e.ClientInstanceId, old.ClientInstance)
                            && registrationHashes.Contains(e.TorrentHash, StringComparer.OrdinalIgnoreCase))
                        || state.Protection.Any(p => ClientIdentityQuery.Matches(p.ClientInstanceId, old.ClientInstance) && p.Tracker == old.SubjectId
                            && registrationHashes.Contains(p.TorrentHash, StringComparer.OrdinalIgnoreCase)
                            && p.TrackerStatus is null or 0 or 1 or 3 && !p.TrackerMessageReported && string.IsNullOrWhiteSpace(p.TrackerMessage)
                            && automation.RegistrationEvidenceBlocksVerification(db, p.ClientInstanceId, p.TorrentHash, DateTimeOffset.UtcNow, inventoryReadCache)))) continue;
                if (VerifiedAliases(row => automation.VerifiedRegistrationDeferral(row, db, state)) is { } deferredAt)
                {
                    await issues.ResolveVerifiedAsync(report, deferredAt,
                        "Tracked in Manage; automatic free-space or alternate-tracker handling continues. Tracker-account clearance was not verified; HnR protection remains active.", ct);
                    continue;
                }
                if (blocked.Length > 0)
                {
                    var networkHosts = state.Protection.Where(p => ClientIdentityQuery.Matches(p.ClientInstanceId, old.ClientInstance) && NetworkFailure(p))
                        .Select(p => p.Tracker).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    bool Replaces(OperationalIssueReport r, ProtectionDecision p) => ClientIdentityQuery.Matches(r.ClientInstance, old.ClientInstance)
                        && (r.Code == "automation.protection" && SeparateProtectionRisk(p)
                                && (p.Tracker == r.SubjectId || p.Tracker.Length == 0 && r.SubjectType == "client")
                            || r.Code is "automation.tracker-accounting" or "automation.tracker-peer-limit" or "automation.tracker-registration"
                                && AccountingBlocked(p) && p.Tracker == r.SubjectId
                            || r.Code == "automation.client-network" && networkHosts.Length >= 2
                                && networkHosts.Contains(p.Tracker, StringComparer.OrdinalIgnoreCase) && NetworkDependent(p));
                    var replacements = visible.Where(r => blocked.Any(p => Replaces(r, p))).ToArray();
                    // Each retained affected entry must be covered by an already-visible replacement, not merely one member of a group.
                    if (VerifiedAliases(row => automation.VerifiedAffectedScope(row, (hash, _) => replacements.Any(r =>
                        r.Evidence?.TorrentHashes?.Contains(hash, StringComparer.OrdinalIgnoreCase) == true
                            && blocked.Any(p => p.TorrentHash.Equals(hash, StringComparison.OrdinalIgnoreCase) && Replaces(r, p))))?.Started) is { } consolidatedAt)
                        await issues.ResolveVerifiedAsync(report, consolidatedAt, "Consolidated into tracker/client accounting status; HnR protection remains active", ct);
                }
                else if (old.Code is "automation.tracker-accounting" or "automation.tracker-registration" or "automation.tracker" or "automation.tracker-peer-limit")
                {
                    var verified = aliases.Select(row => automation.VerifiedTrackerRecovery(row)).ToArray();
                    if (verified.All(proof => proof.HasValue))
                    {
                        var resolutions = verified.Select(proof => proof!.Value.Resolution).Distinct().ToArray();
                        await issues.ResolveVerifiedAsync(report, verified.Min(proof => proof!.Value.Started),
                            resolutions.Length == 1 ? resolutions[0] : "Verified tracker recovery or confirmed affected entry absence for every historical client alias", ct);
                    }
                }
                else if (old.SubjectType == "torrent" && old.Code != "automation.protection") await issues.ResolveVerifiedAsync(report, inventoryStarted, VerifiedResolution, ct);
            }
            var listingFailures = await db.OperationalIssues.AsNoTracking()
                .Where(i => i.ResolvedAt == null && (i.Code == "maintenance.preview.torrent-list-failed" || i.Code == "maintenance.preview.client-unavailable")).ToListAsync(ct);
            foreach (var old in listingFailures)
            {
                var started = automation.LastInventoryStartedAt(old.ClientInstance).UtcDateTime;
                if (started > old.LastObserved)
                    await issues.ResolveVerifiedAsync(ReportFor(old), started, VerifiedResolution, ct);
            }
        }
        if (services.GetService<IMaintenanceCoordinator>() is { } maintenance)
        {
            var history = maintenance.GetHistory().Where(r => r.CompletedAt.HasValue && r.Result is "success" or "partial" or "failed")
                .OrderBy(run => run.CompletedAt).ThenBy(run => run.StartedAt)
                .Select(run => (Scope: IsScheduleClaimFailure(run) ? ScheduleClaimScope(run) : IsLegacyImportDeferral(run)
                    || IsCleanScheduledPartial(run) || run.Trigger == "scheduled" && CleanExecution(run)
                        ? MaintenanceClientScope(run) : ExecutionScope(run), Run: run)).ToArray();
            var newFailures = new Dictionary<string, (MaintenanceRunSummary Run, DateTime ReportedAt)>(StringComparer.Ordinal);
            var historyDb = services.GetService<TorrentarrDbContext>();
            // Equal completion times retain all IDs, but only the current pass needs them in memory.
            var maintenanceRuns = new Dictionary<string, (DateTimeOffset CompletedAt, HashSet<string> RunIds)>();
            var savedCursors = new Dictionary<string, string>(StringComparer.Ordinal);
            if (historyDb != null)
            {
                var cursorKeys = history.Select(item => MaintenanceCursorKey(item.Scope)).Distinct().ToArray();
                savedCursors = await historyDb.MaintenanceState.AsNoTracking().Where(row => cursorKeys.Contains(row.Key))
                    .ToDictionaryAsync(row => row.Key, row => row.Data, ct);
                foreach (var (key, raw) in savedCursors)
                    try
                    {
                        if (Newtonsoft.Json.JsonConvert.DeserializeObject<MaintenanceCursor>(raw) is { RunIds: not null } cursor
                            && cursor.Scope != null && MaintenanceCursorKey(cursor.Scope) == key && cursor.CompletedAt <= DateTimeOffset.UtcNow
                            && cursor.RunIds.Length > 0 && cursor.RunIds.All(id => !string.IsNullOrWhiteSpace(id)))
                            maintenanceRuns[cursor.Scope] = (cursor.CompletedAt, cursor.RunIds.ToHashSet(StringComparer.Ordinal));
                    }
                    catch (Newtonsoft.Json.JsonException) { }
            }
            // Seed completion cursors before reporting: reporting writes a later wall-clock timestamp.
            if (historyDb != null)
                foreach (var group in history.GroupBy(item => item.Scope).Where(group => !maintenanceRuns.ContainsKey(group.Key)))
                {
                    var previous = await historyDb.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(i =>
                        i.Code == "maintenance.run" && i.SubjectType == "maintenance" && i.SubjectId == group.Key
                        && i.ClientInstance == "" && i.ArrInstance == "", ct);
                    var claimScope = group.Key.StartsWith(ScheduleClaimPrefix, StringComparison.Ordinal);
                    if (previous == null && (claimScope || group.Key.StartsWith(MaintenanceExecutionPrefix, StringComparison.Ordinal)))
                    {
                        var legacyScope = MaintenanceClientScope(group.First().Run);
                        previous = await historyDb.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(i =>
                            i.Code == "maintenance.run" && i.SubjectType == "maintenance" && i.SubjectId == legacyScope
                            && i.ClientInstance == "" && i.ArrInstance == "", ct);
                        if (previous != null && claimScope != previous.Impact.EndsWith(MaintenanceCoordinator.ScheduleClaimSaveError, StringComparison.Ordinal)) previous = null;
                        if (previous != null && claimScope)
                        {
                            var matches = history.Where(item => IsScheduleClaimFailure(item.Run)
                                && MaintenanceClientScope(item.Run) == legacyScope
                                && item.Run.CompletedAt!.Value.UtcDateTime <= previous.LastObserved
                                && previous.Impact == ScheduleClaimImpact(item.Run.ClientInstanceIds[0], item.Run.Failed)
                                && previous.TryReadVerificationEvidence(out var evidence)
                                && (evidence == null || evidence.Detail == ScheduleClaimEvidence(item.Run))).Take(2).ToArray();
                            if (matches.Length != 1 || matches[0].Scope != group.Key) previous = null;
                            else
                            {
                                var identified = matches[0].Run;
                                maintenanceRuns[group.Key] = (identified.CompletedAt!.Value, new HashSet<string> { identified.RunId });
                                continue;
                            }
                        }
                    }
                    if (previous == null) continue;
                    var observedRuns = group.Where(item => item.Run.CompletedAt!.Value.UtcDateTime <= previous.LastObserved).ToArray();
                    if ((claimScope || group.Key.StartsWith(MaintenanceExecutionPrefix, StringComparison.Ordinal))
                        && previous.TryReadVerificationEvidence(out var previousEvidence))
                    {
                        var reported = observedRuns.Where(item => ExecutionFailed(item.Run)
                            && (previous.SubjectId == group.Key
                                ? previousEvidence?.Detail == (claimScope ? ScheduleClaimEvidence(item.Run) : ExecutionRunEvidence(item.Run))
                                : previous.Impact == DiagnosticText.Safe(ExecutionImpact(item.Run)))).Take(2).ToArray();
                        // The wall-clock report can be newer than later completed runs. Only the exact recorded failure was observed.
                        if (reported.Length == 1)
                            observedRuns = observedRuns.TakeWhile(item => item.Run.RunId != reported[0].Run.RunId)
                                .Append(reported[0]).ToArray();
                    }
                    if (observedRuns.Length == 0) continue;
                    var last = observedRuns[^1].Run;
                    var ids = observedRuns.Where(item => item.Run.CompletedAt == last.CompletedAt).Select(item => item.Run.RunId).ToHashSet();
                    if (IsLegacyImportDeferral(last) && previous.ResolvedAt == null) ids.Remove(last.RunId);
                    maintenanceRuns[group.Key] = (last.CompletedAt!.Value, ids);
                }
            var blockedScopes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var latest in history)
            {
                if (blockedScopes.Contains(latest.Scope)) continue;
                var completedAt = latest.Run.CompletedAt!.Value;
                if (maintenanceRuns.TryGetValue(latest.Scope, out var observed)
                    && (completedAt < observed.CompletedAt
                        || completedAt == observed.CompletedAt && observed.RunIds.Contains(latest.Run.RunId))) continue;
                var failed = ExecutionFailed(latest.Run);
                var issue = new OperationalIssueReport("maintenance.run", "system", "Maintenance execution failed",
                    failed ? ExecutionImpact(latest.Run) : "The selected maintenance run completed without failed actions.",
                    "Open Manage → Recent runs and expand the failed run to inspect each action, client and error before retrying.",
                    SubjectType: "maintenance", SubjectId: latest.Scope, Target: "maintenance");
                if (IsLegacyImportDeferral(latest.Run))
                {
                    var historicalImpact = DiagnosticText.Safe(issue.Impact);
                    var verificationStartedAt = DateTime.UtcNow;
                    // Only correct the actual stored report for this legacy guard, never a genuine failure in the same scope.
                    async Task<bool> IsLegacyReportActiveAsync() => historyDb != null
                        && await historyDb.OperationalIssues.AsNoTracking().AnyAsync(row => row.Code == issue.Code && row.SubjectType == issue.SubjectType
                            && row.SubjectId == latest.Scope && row.ArrInstance == "" && row.ClientInstance == "" && row.ResolvedAt == null
                            && row.Impact == historicalImpact, ct);
                    if (!newFailures.ContainsKey(latest.Scope) && await IsLegacyReportActiveAsync())
                    {
                        if (issues.Pending?.Any(p => !p.Resolved && p.Report.Code == issue.Code && p.Report.SubjectId == latest.Scope
                            && DiagnosticText.Safe(p.Report.Impact) != historicalImpact) != true)
                            await issues.ResolveVerifiedAsync(issue, verificationStartedAt,
                                "Reclassified historical pre-dispatch import rescue hold; no removal was attempted. Import evidence is tracked separately.", ct);
                        if (await IsLegacyReportActiveAsync())
                        {
                            blockedScopes.Add(latest.Scope);
                            continue; // Resolution may have been dropped by the bounded reporter backlog.
                        }
                    }
                }
                else if (failed)
                {
                    issue = IsScheduleClaimFailure(latest.Run) ? issue with
                    {
                        Evidence = new(Detail: ScheduleClaimEvidence(latest.Run), Operations: latest.Run.OperationResults
                                .Select(r => $"{r.ClientInstanceId}: {r.Operation}").Distinct().ToArray())
                    }
                        : issue with
                        {
                            Evidence = new(Detail: ExecutionRunEvidence(latest.Run), Operations: latest.Run.OperationResults
                            .Select(r => $"{r.ClientInstanceId}: {r.Operation}").Distinct().ToArray())
                        };
                    async Task<bool> IsAcknowledgedAsync()
                    {
                        if (historyDb == null) return true;
                        var saved = await historyDb.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(row =>
                            row.Code == issue.Code && row.SubjectType == issue.SubjectType && row.SubjectId == latest.Scope
                            && row.ClientInstance == "" && row.ArrInstance == "", ct);
                        return saved != null && saved.TryReadVerificationEvidence(out var evidence)
                            && evidence?.Detail == issue.Evidence?.Detail;
                    }
                    // A previous attempt can commit the exact issue before its cursor. Do not
                    // report the same run again, including when that issue was later resolved.
                    if (historyDb == null || !await IsAcknowledgedAsync()) await issues.ReportAsync(issue, ct);
                    if (!await IsAcknowledgedAsync())
                    {
                        blockedScopes.Add(latest.Scope);
                        continue; // An absent pending entry is not proof: a full backlog can drop it.
                    }
                    newFailures[latest.Scope] = (latest.Run, DateTime.UtcNow);
                }
                if (maintenanceRuns.TryGetValue(latest.Scope, out observed) && completedAt == observed.CompletedAt)
                    observed.RunIds.Add(latest.Run.RunId);
                else
                    maintenanceRuns[latest.Scope] = (completedAt, new HashSet<string> { latest.Run.RunId });
                // Persist each positively acknowledged failure before reporting another failure
                // in the same scope. Otherwise a crash can leave only the newer issue evidence
                // and cause an earlier already-counted run to be reported again.
                if (failed && !IsLegacyImportDeferral(latest.Run) && historyDb != null)
                {
                    var cursor = maintenanceRuns[latest.Scope];
                    var key = MaintenanceCursorKey(latest.Scope);
                    var value = new MaintenanceCursor(latest.Scope, cursor.CompletedAt, cursor.RunIds.Order(StringComparer.Ordinal).ToArray());
                    MaintenancePersistence.Write(historyDb, key, value);
                    savedCursors[key] = Newtonsoft.Json.JsonConvert.SerializeObject(value);
                }
            }
            var runs = history.Select(item => item.Run).ToArray();
            if (historyDb != null) await ResolveRecoveredScheduleClaimsAsync(historyDb, runs, ct);
            await ResolveRecoveredExecutionsAsync(historyDb, runs, newFailures, ct);
            if (historyDb != null)
                foreach (var (runScope, cursor) in maintenanceRuns)
                {
                    // A queued issue mutation is not a committed observation. Leave its cursor
                    // alone until the reporter can publish the corresponding evidence.
                    if (blockedScopes.Contains(runScope) || issues.Pending?.Any(item => item.Report.Code == "maintenance.run" && item.Report.SubjectId == runScope) == true) continue;
                    var key = MaintenanceCursorKey(runScope);
                    var value = new MaintenanceCursor(runScope, cursor.CompletedAt, cursor.RunIds.Order(StringComparer.Ordinal).ToArray());
                    var raw = Newtonsoft.Json.JsonConvert.SerializeObject(value);
                    if (savedCursors.GetValueOrDefault(key) != raw) MaintenancePersistence.Write(historyDb, key, value);
                }
        }
    }

    internal async Task InspectPendingImportScopesAsync(TorrentarrDbContext db, ITorrentClientRegistry? clients, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || !config.IsOperationCurrent()) return;
        // Pending receipts can outlive both their worker and their torrent. Inspect local
        // evidence only; an absent client session is not proof of an endpoint change.
        var pendingCursor = "";
        var rawCursor = MaintenancePersistence.ReadRaw(db, PendingImportCursorKey);
        if (rawCursor != null)
        {
            try
            {
                var saved = Newtonsoft.Json.Linq.JObject.Parse(rawCursor);
                if (saved["Position"] is { Type: Newtonsoft.Json.Linq.JTokenType.String } position
                    && (string?)position is { } value && (value.Length == 0 || value.EndsWith("|import-plan", StringComparison.Ordinal)))
                    pendingCursor = value;
            }
            catch (Newtonsoft.Json.JsonException) { }
        }
        var rows = await db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key > {pendingCursor} AND substr(Key, -12) = '|import-plan'
              AND (CASE WHEN json_valid(Data) THEN json_extract(Data, '$.State') END = 'pending'
                OR EXISTS (SELECT 1 FROM json_each(CASE WHEN json_valid(torrentarr_maintenance_state.Data) THEN torrentarr_maintenance_state.Data ELSE '[]' END, '$.Files') file
                    JOIN torrentarr_maintenance_state projection ON projection.Key='monitor:shared-storage-projection:' || CASE WHEN file.type='object' THEN json_extract(file.value, '$.SubmissionId') END
                    WHERE CASE WHEN file.type='object' THEN json_extract(file.value, '$.DispatchMode') END IN ('move','auto')))
            ORDER BY Key LIMIT 50
            """).AsNoTracking().ToListAsync(ct);
        var nextCursor = rows.Count == 50 ? rows[^1].Key : "";
        foreach (var row in rows)
        {
            if (!config.IsOperationCurrent()) return;
            ImportPlanReceipt receipt;
            try { receipt = ImportPlanReceipt.Parse(row.Data); }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException)
            { continue; }
            var arrMismatch = !config.ArrInstances.TryGetValue(receipt.Instance, out var arr) || !arr.Managed
                || arr.SearchOnly || receipt.Type != arr.Type.ToLowerInvariant()
                || receipt.Server != ArrActivityTracking.ServerKey(arr);
            var clientUnavailable = config.GetTorrentClient(receipt.Client) is not { Disabled: false };
            var endpointChanged = clients?.GetClient(receipt.Client) is RegisteredTorrentClient { EndpointBinding: { } endpoint }
                && receipt.ClientEndpointBinding != endpoint;
            if (!arrMismatch && !clientUnavailable && !endpointChanged) continue;
            // Do not publish from a receipt settled concurrently by its worker.
            if (!await db.MaintenanceState.AsNoTracking().AnyAsync(saved => saved.Key == row.Key && saved.Data == row.Data, ct))
                continue;
            if (!config.IsOperationCurrent()) return;
            await issues.ReportAsync(ArrImportService.PendingImportScopeIssue(receipt.Instance, receipt.Client, receipt.Hash)
                .WithEvidence("The saved import is pending, but its original Arr or verified download-client binding is no longer active."), ct);
        }
        if (!config.IsOperationCurrent()) return;
        var next = new ScanCursor { Position = nextCursor };
        if ((rawCursor != null || nextCursor.Length > 0) && rawCursor != Newtonsoft.Json.JsonConvert.SerializeObject(next))
        {
            try { MaintenancePersistence.TryCommitInspectionCursor(db, PendingImportCursorKey, rawCursor, nextCursor); }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            { logger.LogDebug("Pending import cursor could not be saved ({ErrorType})", ex.GetType().Name); }
        }
    }

    private async Task InspectConfigurationAsync(IServiceProvider services, IReadOnlyList<FreeSpaceStats> disks, CancellationToken ct)
    {
        var current = new List<OperationalIssueReport>();
        var validation = ConfigValidationHelper.ValidateAll(config);
        if (!validation.Ok)
            current.Add(new("config.validation", "system", "Configuration needs correction",
                DiagnosticText.Safe(validation.Error), "Open Config and correct the indicated setting, then save and verify configuration activation.", Target: "config"));

        foreach (var group in RemovalPolicyValidation.Find(config).GroupBy(issue => issue.Client, StringComparer.OrdinalIgnoreCase))
        {
            var entries = group.Select(issue => issue.Description).ToArray();
            current.Add(new("config.removal-policy", "system", "Ordinary torrent removal limits cannot be met",
                DiagnosticText.Safe(string.Join("; ", entries.Take(5)) + (entries.Length > 5 ? $" (+{entries.Length - 5} more scopes)" : "")),
                "Set the required positive limits for the effective mode, or choose Never Remove. HnR rules are unchanged.",
                ClientInstance: group.Key, Target: "config"));
        }

        var clients = config.GetAllTorrentClients();
        var recycling = clients.Values.Any(c => !c.Disabled && c.Maintenance?.RecycleBin?.Enabled == true);
        var paths = services.GetService<IPathMappingService>();
        foreach (var (id, client) in clients)
        {
            if (!client.Disabled && (string.IsNullOrWhiteSpace(client.Type) || string.IsNullOrWhiteSpace(client.Host)
                || client.Host == "CHANGE_ME" || client.Port is < 1 or > 65535))
                current.Add(new("config.client", "system", "Torrent client configuration is incomplete",
                    "An enabled torrent client requires a Type, Host and port between 1 and 65535.",
                    "Open Config and complete this client's connection settings, or disable/remove an unused client.", ClientInstance: id, Target: "config"));
            if (MigrationIssue(id, client, paths, disks) is { } migrationIssue)
                current.Add(migrationIssue);
            if (client.Maintenance?.PathMappings is not { } mappings) continue;
            var errors = new List<string>();
            if (recycling && mappings.Count == 0 && !string.IsNullOrWhiteSpace(client.Host) && client.Host != "CHANGE_ME")
                errors.Add("Maintenance.PathMappings is missing. Recycling requires a complete file-reference inventory across all configured clients, even when client and local paths are identical.");
            if (paths != null) errors.AddRange(paths.Validate(mappings));
            if (errors.Count > 0)
                current.Add(new("config.storage", "system", "Client storage configuration needs correction",
                    DiagnosticText.Safe(string.Join("; ", errors)),
                    "Open Config and configure this client's Maintenance.PathMappings: ClientPath is visible to the torrent client; LocalPath is the same folder inside Torrentarr. Verify mounts and permissions, then save.",
                    ClientInstance: id, Severity: "warning", Target: "config"));
        }

        // The reporter owns pending writes; capture them before reading durable issues so
        // a background flush cannot move a failure between both reads unnoticed.
        static bool ConfigurationCode(string code) => code is "config.validation" or "config.migration" or "config.migration-action-required"
            or "config.storage" or "config.client" or "config.removal-policy";
        var previous = (issues.Pending ?? []).Where(p => !p.Resolved && ConfigurationCode(p.Report.Code))
            .Select(p => p.Report).ToList();
        if (services.GetService<TorrentarrDbContext>() is { } db)
        {
            var persisted = await db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null
                && (i.Code == "config.validation" || i.Code == "config.migration" || i.Code == "config.migration-action-required"
                    || i.Code == "config.storage" || i.Code == "config.client" || i.Code == "config.removal-policy")).ToListAsync(ct);
            previous.AddRange(persisted.Select(i => new OperationalIssueReport(i.Code, i.Category, i.Title,
                i.Impact, i.Remediation, i.ArrInstance, i.ClientInstance, i.SubjectType, i.SubjectId, i.Severity, i.Target)));
        }
        foreach (var old in previous.GroupBy(i => i.Code).SelectMany(group => group.DistinctBy(i => i.ClientInstance, StringComparer.OrdinalIgnoreCase)))
            if (!current.Any(i => i.Code == old.Code && ClientIdentityQuery.Matches(i.ClientInstance, old.ClientInstance)))
                await issues.ResolveAsync(old, ct);
        foreach (var issue in current) await issues.ReportAsync(issue, ct);
    }

    private static OperationalIssueReport? MigrationIssue(string id, TorrentClientInstanceConfig client,
        IPathMappingService? paths, IReadOnlyList<FreeSpaceStats> disks)
    {
        var notices = client.Migration?.Notices ?? [];
        var impact = new List<string>();
        var actions = new List<string>();
        var freeSpaceNotices = notices.Where(StorageConfigMigration.IsFreeSpaceNotice).ToArray();
        if (freeSpaceNotices.Length > 0 && (StorageConfigMigration.Validate(client) != null ||
            !disks.Any(d => d.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase) && d.Error == null
                && client.FreeSpace.Any(m => m.Enabled && m.Path == d.Path))))
        {
            impact.AddRange(freeSpaceNotices);
            actions.Add("In Config, enable a free-space monitor with a readable local path, or disable all monitors and choose Keep free-space protection off.");
        }
        if (notices.Contains(StorageConfigMigration.DownloadPathNotice))
        {
            var localPath = client.Maintenance.PathMappings.Count == 0
                ? StorageConfigMigration.LocalDownloadPath(client)
                : client.DownloadPath is { Length: > 0 } downloadPath
                    ? paths?.MapToLocal(downloadPath, client.Maintenance.PathMappings)
                    : null;
            if (localPath == null || paths == null || paths.ValidateLocalPath(localPath, localPath) != null)
            {
                impact.Add(StorageConfigMigration.DownloadPathNotice);
                actions.Add("In Config, set DownloadPath and verify its local mount and any required path mapping.");
            }
        }
        if (client.Migration?.EnvironmentDownloadPathFailed == true)
        {
            impact.Add(StorageConfigMigration.EnvironmentDownloadPathNotice);
            actions.Add("Correct or remove the legacy COMPLETED_DOWNLOAD_FOLDER environment override and restart Torrentarr.");
        }
        return impact.Count == 0 ? null : new("config.migration-action-required", "system", "Migrated configuration needs review",
            DiagnosticText.Safe(string.Join(". ", impact)), string.Join(" ", actions),
            ClientInstance: id, Severity: "warning", Target: "config");
    }

    private Task Observe(OperationalIssueReport issue, bool failed, CancellationToken ct)
        => failed ? issues.ReportAsync(issue, ct) : issues.ResolveAsync(issue, ct);

    internal static bool HasHealthyProgress(ProcessStatus state, DateTimeOffset now)
        => state.IsAlive && state.LastHeartbeat is { } heartbeat && now - heartbeat < TimeSpan.FromSeconds(15)
            && Healthy(state.Torrent, now) && Healthy(state.Search, now);

    private static bool Healthy(Torrentarr.Core.Models.WorkerLoopProgress? loop, DateTimeOffset now)
        => loop != null && !loop.IsStalled(now) && loop.Phase is "Running" or "Sleeping" or "Disabled";
}

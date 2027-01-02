using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

public sealed class MaintenanceCoordinator : BackgroundService, IMaintenanceCoordinator
{
    private readonly TorrentarrConfig _config;
    private readonly ITorrentClientRegistry _registry;
    private readonly ITorrentInventoryService _inventory;
    private readonly IPathMappingService _paths;
    private readonly IHardlinkInspector _hardlinks;
    private readonly ISafeDeletionService _deletion;
    private readonly ILogger<MaintenanceCoordinator> _logger;
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfigReloader? _reloader;
    private readonly MaintenancePreviewStore _plans;
    private readonly MaintenanceHistoryStore _history;
    private readonly object _stateLock = new();
    private readonly Dictionary<string, (MaintenanceRunSummary Run, CancellationTokenSource Cancellation)> _activeRuns = new();
    private readonly List<MaintenanceAction> _activeActions = new();
    private const int ScheduledClientLimit = 2;
    internal const string ScheduleClaimSaveError = "The schedule claim could not be saved.";
    private const string OrphanScanSkippedReason = "Orphan action budget is zero.";
    internal const string OrphanScanDeferredReason = "Orphan inspection reached its work budget; an accepted run continues from the last reviewed path.";
    internal const string OrphanScanIncompleteSweepReason = "Earlier paths in this orphan inspection sweep could not be verified; they will be retried after wrapping.";
    private const string RecycleInspectionDeferredReason = "Some recycle entries or file identities were not verified in this inspection.";
    private readonly Dictionary<string, Task> _scheduledClients = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scheduledAdmission = new(1, 1);
    private const string ScheduledAdmissionKind = "scheduled-admission:v1";
    private sealed class ScheduledAdmission { public long Sequence { get; set; } }
    private readonly TorrentAutomationService? _automation;

    public MaintenanceCoordinator(
        TorrentarrConfig config,
        ITorrentClientRegistry registry,
        ITorrentInventoryService inventory,
        IPathMappingService paths,
        IHardlinkInspector hardlinks,
        ISafeDeletionService deletion,
        ILogger<MaintenanceCoordinator> logger, IServiceScopeFactory scopes, IConfigReloader? reloader = null, TorrentAutomationService? automation = null)
    {
        _config = config;
        _registry = registry;
        _inventory = inventory;
        _paths = paths;
        _hardlinks = hardlinks;
        _deletion = deletion;
        _logger = logger;
        _scopes = scopes;
        _plans = new MaintenancePreviewStore(scopes, logger);
        _history = new MaintenanceHistoryStore(scopes, logger);
        _reloader = reloader;
        _automation = automation;
    }

    public static readonly MaintenanceOperation[] CleanupOperations = [MaintenanceOperation.OrphanScan, MaintenanceOperation.RecycleRetention];

    public MaintenanceStatus GetStatus() => BuildStatus(_automation?.GetStatus());

    public async Task<MaintenanceStatus> GetStatusAsync(CancellationToken ct = default)
        => BuildStatus(_automation == null ? null : await _automation.GetStatusAsync(ct));

    private MaintenanceStatus BuildStatus(TorrentAutomationStatus? automation)
    {
        var now = DateTimeOffset.UtcNow;
        var clients = _config.GetAllTorrentClients();
        var scheduled = clients.SelectMany(pair => Enum.GetValues<MaintenanceOperation>()
            .Where(op => IsAutomatic(_config, pair.Value, op))
            .Select(op => ScheduledMinuteKey(pair.Key, op))).ToArray();
        var claims = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("maintenance schedule display");
            if (scheduled.Length > 0)
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                claims = db.MaintenanceState.AsNoTracking().Where(row => scheduled.Contains(row.Key))
                    .ToDictionary(row => row.Key, row => row.Data, StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Unable to load maintenance schedule claims");
        }
        lock (_stateLock)
        {
            var runs = _activeRuns.Values.Select(r => r.Run).OrderBy(r => r.StartedAt).ToList();
            var operations = clients.SelectMany(pair => Enum.GetValues<MaintenanceOperation>().Select(op =>
            {
                var schedule = MaintenancePolicies.Schedule(pair.Value.Maintenance, op);
                var authorized = IsAutomatic(_config, pair.Value, op);
                return new MaintenanceOperationStatus
                {
                    ClientInstanceId = pair.Key,
                    Operation = op,
                    Enabled = MaintenanceRequirements.Enabled(op, pair.Value.Maintenance),
                    ExecutionMode = MaintenancePolicies.Mode(pair.Value.Maintenance, op),
                    Schedule = schedule,
                    Authorized = authorized,
                    NextRun = authorized ? NextUnclaimedRun(schedule, now, claims.GetValueOrDefault(ScheduledMinuteKey(pair.Key, op))) : null
                };
            })).ToList();
            var nextRuns = operations.ToLookup(op => op.ClientInstanceId, op => op.NextRun, StringComparer.OrdinalIgnoreCase);
            return new MaintenanceStatus
            {
                ConfigurationFingerprint = Fingerprint(),
                Operations = operations,
                Protection = automation?.Protection ?? [],
                Inspections = automation?.Inspections ?? [],
                Recovery = automation?.Recovery ?? [],
                Running = runs.Count > 0,
                CurrentRun = runs.FirstOrDefault(),
                CurrentRuns = runs,
                LastRun = LastHistoryRun(),
                Armed = _config.GetAllTorrentClients().ToDictionary(
                    pair => pair.Key, _ => false, StringComparer.OrdinalIgnoreCase),
                ArmedOperations = _config.GetAllTorrentClients().Keys.ToDictionary(id => id,
                    _ => new List<MaintenanceOperation>(), StringComparer.OrdinalIgnoreCase),
                NextScheduledRun = clients.Keys.ToDictionary(
                    id => id, id => nextRuns[id].Min(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase)
            };
        }
    }

    private static string ScheduledMinuteKey(string client, MaintenanceOperation op) =>
        MaintenancePersistence.Key(client, op.ToString(), "scheduled-minute");

    private static string? NextUnclaimedRun(string schedule, DateTimeOffset now, string? stored)
    {
        if (stored != null)
        {
            try
            {
                var claim = JsonConvert.DeserializeObject<ScanCursor>(stored)?.Position;
                if (DateTimeOffset.TryParseExact(claim, "O", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var minute) && minute > now)
                    now = minute;
            }
            catch (JsonException) { return null; }
        }
        return CronSchedule.Next(schedule, now)?.ToString("O");
    }

    public Task<MaintenancePlan> PreviewAsync(MaintenancePreviewRequest request, CancellationToken ct = default)
        => PreviewAsync(request, ct, automatic: false);

    private async Task<MaintenancePlan> PreviewAsync(MaintenancePreviewRequest request, CancellationToken ct, bool automatic)
    {
        using var previewScope = _logger.BeginScope(new Dictionary<string, object> { ["Operation"] = "MaintenancePreview", ["CycleId"] = Guid.NewGuid().ToString("N") });
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var verificationStarted = DateTime.UtcNow;
        var clientNames = string.Join(",", request.ClientInstanceIds).Replace("\r", "").Replace("\n", "");
        var operationNames = string.Join(",", request.Operations).Replace("\r", "").Replace("\n", "");
        _logger.LogInformation("Maintenance preview started: clients={Clients}; operations={Operations}; draft={Draft}", DiagnosticText.Safe(clientNames), DiagnosticText.Safe(operationNames), request.MaintenanceOverrides.Count > 0);
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("expired preview pruning");
            await _plans.PruneAsync(ct);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) { _logger.LogDebug(ex, "Unable to prune expired maintenance previews"); }
        using var scope = _scopes.CreateScope();
        var seeding = scope.ServiceProvider.GetRequiredService<ISeedingService>();
        var effective = _config;
        var inventoryService = _inventory;
        if (request.MaintenanceOverrides.Count > 0)
        {
            effective = JsonConvert.DeserializeObject<TorrentarrConfig>(JsonConvert.SerializeObject(_config))!;
            foreach (var (id, value) in request.MaintenanceOverrides)
            {
                if (!request.ClientInstanceIds.Contains(id, StringComparer.OrdinalIgnoreCase) || effective.GetTorrentClient(id) is not { } clientConfig)
                    throw new InvalidOperationException("Draft overrides must belong to selected configured clients.");
                var validation = MaintenanceConfigValidation.Validate(value) ?? MaintenanceConfigValidation.ValidateTagSettings(value);
                if (validation != null) throw new InvalidOperationException(validation);
                clientConfig.Maintenance = value;
            }
            inventoryService = new TorrentInventoryService(_registry, effective, _paths, scope.ServiceProvider.GetRequiredService<ILogger<TorrentInventoryService>>());
        }
        var allConfigs = effective.GetAllTorrentClients();
        var ids = request.ClientInstanceIds.Count > 0
            ? request.ClientInstanceIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : allConfigs.Where(p => p.Value.Maintenance.Enabled).Select(p => p.Key).ToList();
        var operations = request.Operations.Count > 0 ? request.Operations.Distinct().ToList() : Enum.GetValues<MaintenanceOperation>().ToList();
        var plan = new MaintenancePlan
        {
            IsDraft = request.MaintenanceOverrides.Count > 0,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, ids.Select(id => allConfigs.GetValueOrDefault(id)?.Maintenance.PlanTtlMinutes ?? 30).DefaultIfEmpty(30).Min())),
            ConfigurationFingerprint = Fingerprint(),
            ClientInstanceIds = ids,
            Operations = operations
        };
        foreach (var id in ids.Where(id => !allConfigs.ContainsKey(id)))
            MaintenanceDiagnostic.Add(plan.Diagnostics, "unknown-client", id, $"Unknown torrent client '{id}'.",
                "Select a configured torrent client and preview again.", severity: "error");
        if (operations.Any(op => !Enum.IsDefined(op)))
            MaintenanceDiagnostic.Add(plan.Diagnostics, "unknown-operation", "", "Unknown maintenance operation.",
                "Select supported maintenance operations and preview again.", severity: "error");
        plan.CriticalErrors.AddRange(plan.Diagnostics.Where(d => d.Severity == "error").Select(d => d.Message));
        if (plan.CriticalErrors.Count > 0)
        {
            var errors = string.Join("; ", plan.CriticalErrors).Replace("\r", "").Replace("\n", "");
            _logger.LogDebug("Maintenance preview stopped: criticalErrors={Errors}", DiagnosticText.Safe(errors));
            await ObservePreviewIssuesAsync(plan, scope.ServiceProvider, ct);
            return await SavePlanAsync(plan, ct);
        }

        var operationRequirements = ids.SelectMany(id => operations.Select(op => (Id: id, Operation: op)))
            .ToDictionary(key => key, key => MaintenanceRequirements.Enabled(key.Operation, allConfigs[key.Id].Maintenance)
                && MaintenanceConfigValidation.TagSettingError(allConfigs[key.Id].Maintenance, key.Operation) == null
                ? (key.Operation == MaintenanceOperation.OrphanScan && allConfigs[key.Id].Maintenance.Orphans.MaxFilesPerRun == 0 ? InventoryRequirements.None : MaintenanceRequirements.For(key.Operation, allConfigs[key.Id].Maintenance)) : InventoryRequirements.None);
        var requirements = ids.ToDictionary(id => id, id => operations.Aggregate(InventoryRequirements.None,
            (required, op) => required | operationRequirements[(id, op)]), StringComparer.OrdinalIgnoreCase);
        // Only error recovery can discover a new file-ownership requirement from metadata.
        // Otherwise an already-required file inventory replaces the initial read completely.
        var inventoryStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var recoveryIds = operations.Contains(MaintenanceOperation.ErrorRecovery)
            ? ids.Where(id => MaintenanceRequirements.Enabled(MaintenanceOperation.ErrorRecovery, allConfigs[id].Maintenance)).ToArray() : [];
        TorrentInventory? metadataInventory = null;
        if (recoveryIds.Length > 0 || !requirements.Values.Any(r => r.HasFlag(InventoryRequirements.Files)))
        {
            var metadata = requirements.ToDictionary(p => p.Key, p => p.Value & (InventoryRequirements.Metadata | InventoryRequirements.Trackers), StringComparer.OrdinalIgnoreCase);
            metadataInventory = await inventoryService.CollectAsync(metadata, ct);
            foreach (var id in recoveryIds)
            {
                var cfg = allConfigs[id];
                const MaintenanceOperation op = MaintenanceOperation.ErrorRecovery;
                var items = metadataInventory.Torrents.Where(i => i.Torrent.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)
                    && i.TrackersComplete).ToList();
                var needsContent = PlanRecovery(id, cfg, _registry.GetClient(id)!, items.Where(i => IsInScope(i.Torrent, cfg, effective, op)
                    && IsOperationScope(i.Torrent, cfg.Maintenance, op)), seeding, requirementsPreview: true).Any(a => a.Kind == MaintenanceActionKind.RecycleContent && a.BlockedReason == null);
                if (!needsContent) continue;
                var files = InventoryRequirements.Files | InventoryRequirements.LocalFiles | InventoryRequirements.GlobalOwnership;
                requirements[id] |= files;
                operationRequirements[(id, op)] |= files;
            }
        }
        var global = requirements.Values.Any(r => r.HasFlag(InventoryRequirements.GlobalOwnership));
        if (global)
        {
            var duplicateRequested = operationRequirements.Any(pair => pair.Key.Operation == MaintenanceOperation.DuplicateTorrentCleanup
                && pair.Value != InventoryRequirements.None);
            foreach (var (id, cfg) in allConfigs.Where(p => !string.IsNullOrWhiteSpace(p.Value.Host) && p.Value.Host != "CHANGE_ME"))
            {
                requirements[id] = requirements.GetValueOrDefault(id) | InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles | InventoryRequirements.GlobalOwnership;
                if (duplicateRequested) requirements[id] |= InventoryRequirements.Trackers | InventoryRequirements.Properties;
                if (operations.Count == 1 && operations[0] == MaintenanceOperation.OrphanScan)
                    requirements[id] |= InventoryRequirements.ReuseValidatedMappingRoots;
            }
        }
        var inventory = requirements.Values.Any(r => r.HasFlag(InventoryRequirements.Files))
            ? await inventoryService.CollectAsync(requirements, ct) : metadataInventory!;
        if (operationRequirements.Any(pair => pair.Key.Operation == MaintenanceOperation.OrphanScan && pair.Value.HasFlag(InventoryRequirements.GlobalOwnership)))
            _logger.LogInformation("Orphan native inventory inspected: complete={Complete}; torrents={Torrents}; references={References}; elapsedMs={ElapsedMs:F1}",
                inventory.IsComplete, inventory.Torrents.Count, inventory.LocalPathReferences.Count, System.Diagnostics.Stopwatch.GetElapsedTime(inventoryStarted).TotalMilliseconds);
        plan.Diagnostics.AddRange(inventory.Diagnostics);
        foreach (var diagnostic in plan.Diagnostics)
        {
            diagnostic.Operations = operations.Where(op => ids.Any(id =>
                MaintenanceRequirements.Enabled(op, allConfigs[id].Maintenance)
                && (diagnostic.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)
                    || global && operationRequirements[(id, op)].HasFlag(InventoryRequirements.GlobalOwnership))
                && DiagnosticAffects(diagnostic.Code, operationRequirements[(id, op)]))).ToList();
        }
        var rejectedAwaitingAction = new Dictionary<MaintenanceOperationResult, HashSet<string>>();
        var recycleProofs = new Dictionary<string, RecyclePreviewEvidence>(StringComparer.OrdinalIgnoreCase);
        // Only expired committed entries need destructive ownership proof; legacy adoption and young entries do not.
        var retentionOwnership = new Lazy<Task<OrphanReferenceIndex>>(async () =>
        {
            var owners = global ? inventory : await inventoryService.CollectAsync(allConfigs
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Host) && pair.Value.Host != "CHANGE_ME")
                .ToDictionary(pair => pair.Key, _ => SafeDeletionService.FileOwnership, StringComparer.OrdinalIgnoreCase), ct);
            return new OrphanReferenceIndex(owners, ct, allowSmb: true);
        });
        foreach (var id in ids)
        {
            var cfg = allConfigs[id];
            var client = _registry.GetClient(id);
            var allItems = inventory.Torrents.Where(t => t.Torrent.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
            var scoped = allItems.Where(t => IsInScope(t.Torrent, cfg, effective)).ToList();
            foreach (var operation in operations)
            {
                ct.ThrowIfCancellationRequested();
                var result = new MaintenanceOperationResult { ClientInstanceId = id, Operation = operation };
                plan.OperationResults.Add(result);
                if (!MaintenanceRequirements.Enabled(operation, cfg.Maintenance)) { result.State = "disabled"; result.Reason = "Operation is disabled or has no configured rules."; continue; }
                if (MaintenanceConfigValidation.TagSettingError(cfg.Maintenance, operation) is { } tagError)
                {
                    result.State = "blocked"; result.Reason = tagError;
                    AddIssue("invalid-maintenance-tag", tagError); continue;
                }
                if (operation == MaintenanceOperation.OrphanScan && cfg.Maintenance.Orphans.MaxFilesPerRun == 0)
                { result.Reason = OrphanScanSkippedReason; continue; }
                var required = MaintenanceRequirements.For(operation, cfg.Maintenance);
                if (cfg.Disabled || (required != InventoryRequirements.None && (client == null || !inventory.InspectedClients.Contains(id))))
                {
                    result.State = "blocked"; result.Reason = "Torrent client is unavailable or torrent listing failed."; continue;
                }
                if (operation == MaintenanceOperation.OrphanScan && (!inventory.IsComplete || cfg.Maintenance.PathMappings.Count == 0 || cfg.Maintenance.Orphans.ScanRoots.Count == 0))
                {
                    result.State = "blocked";
                    var missing = new List<string>();
                    if (!inventory.IsComplete)
                    {
                        var failures = inventory.Diagnostics.Where(d => d.Severity == "error" || d.Code is
                            "ownership-not-inspected" or "client-unavailable" or "client-disabled" or
                            "torrent-list-failed" or "file-enumeration-unsupported" or "file-list-failed" or
                            "empty-file-list" or "missing-mapping" or "invalid-mapping" or
                            "unmatched-prefix" or "unsafe-path" or "inaccessible-local-root")
                            .Select(d => $"{d.ClientInstanceId}: {d.Code}: {d.Message}").Distinct().Take(8).ToArray();
                        missing.Add(failures.Length > 0
                            ? $"global torrent reference inventory is incomplete ({string.Join("; ", failures)})"
                            : "global torrent reference inventory is incomplete; inspect client and file enumeration diagnostics");
                    }
                    if (cfg.Maintenance.PathMappings.Count == 0) missing.Add("Maintenance.PathMappings has no entries");
                    if (cfg.Maintenance.Orphans.ScanRoots.Count == 0) missing.Add("Maintenance.Orphans.ScanRoots has no entries");
                    result.Reason = $"Orphan scan blocked for {id}: {string.Join("; ", missing)}.";
                    AddIssue("orphan-prerequisite", result.Reason); continue;
                }
                if (required.HasFlag(InventoryRequirements.LocalFiles) && cfg.Maintenance.PathMappings.Count == 0)
                {
                    result.State = "blocked"; result.Uninspectable = scoped.Count;
                    result.Reason = "This operation requires explicit local path mappings.";
                    AddIssue("missing-mapping", result.Reason); continue;
                }
                if (operation == MaintenanceOperation.PrivateTagging && !client!.Capabilities.PrivateState)
                {
                    result.State = "blocked"; result.Reason = "Client cannot inspect torrent privacy.";
                    AddIssue("inspection-unsupported", result.Reason); continue;
                }
                var candidates = allItems.Where(i => IsInScope(i.Torrent, cfg, effective, operation) && IsOperationScope(i.Torrent, cfg.Maintenance, operation)).ToList();
                if (operation == MaintenanceOperation.HardlinkAudit)
                    candidates = candidates.Where(i => (cfg.Maintenance.Hardlinks.Categories.Count == 0 || cfg.Maintenance.Hardlinks.Categories.Contains(i.Torrent.Category, StringComparer.Ordinal))
                        && TorrentTags.MatchAny(i.Torrent.Tags, cfg.Maintenance.Hardlinks.ExcludedTags) == null).ToList();
                result.Excluded = allItems.Count - candidates.Count;
                var inspectable = candidates.Where(i => (!required.HasFlag(InventoryRequirements.Trackers) || i.TrackersComplete)
                    && (!required.HasFlag(InventoryRequirements.Files) || i.FilesComplete)
                    && (!required.HasFlag(InventoryRequirements.LocalFiles) || i.LocalFilesComplete)
                    && (operation != MaintenanceOperation.PrivateTagging || i.Torrent.IsPrivate.HasValue)).ToList();
                result.Uninspectable = candidates.Count - inspectable.Count;
                result.Examined = inspectable.Count;
                var uninspectableContent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (operation == MaintenanceOperation.PrivateTagging)
                    foreach (var item in candidates.Where(i => !i.Torrent.IsPrivate.HasValue))
                        MaintenanceDiagnostic.Add(plan.Diagnostics, "privacy-unknown", id, "Torrent privacy could not be determined.",
                            "Check that the client exposes private torrent state.", new(item.Torrent.Hash, item.Torrent.Name, null, null), operations: [operation]);
                try
                {
                    if (operation is MaintenanceOperation.ErrorRecovery or MaintenanceOperation.RepairPaused)
                    {
                        // A pending unknown dispatch is not a clean inspection or another recheck candidate.
                        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                        var prefix = id.ToUpperInvariant() + "|";
                        var suffix = "|recovery:" + operation;
                        var receiptHashes = db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix) && row.Key.EndsWith(suffix))
                            .Select(row => row.Key).ToList().Select(key => key.Split('|')[1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var recovery = cfg.Maintenance.ErrorRecovery;
                        var now = DateTimeOffset.UtcNow;
                        var receipts = inspectable.Where(item => receiptHashes.Contains(item.Torrent.Hash))
                            .Select(item => (Item: item, State: ReadRecoveryForPreview(db, item.Torrent, operation.ToString()))).ToArray();
                        var unknown = receipts.Where(row => row.State == null || MaintenanceRecovery.RequiresDispatchVerification(row.State)
                            || row.State.Stage == "rejected" && (row.State.Attempts >= recovery.MaxRepairAttempts
                                || row.State.RequestedAt is { } requested && now - requested < TimeSpan.FromMinutes(recovery.RetryMinutes)))
                            .Select(row => row.Item).ToHashSet();
                        var rejected = receipts.Where(row => row.State?.Stage == "rejected" && !unknown.Contains(row.Item))
                            .Select(row => row.Item.Torrent.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        if (rejected.Count > 0) rejectedAwaitingAction[result] = rejected;
                        if (unknown.Count > 0)
                        {
                            result.Uninspectable += unknown.Count;
                            result.Examined -= unknown.Count;
                            result.Reason = receipts.Any(row => row.State == null)
                                ? "Some recovery receipts could not be read; verify their outcomes before rechecking."
                                : "Some recheck dispatch or completion evidence is unverified; wait for fresh recovery evidence.";
                            inspectable.RemoveAll(unknown.Contains);
                        }
                        // A deliberate storage pause is not a failed download to repair.
                        // Keep any existing unverified receipt above visible; only skip new automatic work.
                        if (automatic && operation == MaintenanceOperation.RepairPaused)
                            inspectable.RemoveAll(item =>
                            {
                                if (!(item.Torrent.Progress < 1)) return false;
                                var owned = MaintenanceRecovery.VerifiedStoragePauseForRepair(db, item.Torrent);
                                if (owned == null)
                                {
                                    rejected.Remove(item.Torrent.Hash); // Already counted as uninspectable below.
                                    result.Uninspectable++;
                                    result.Examined--;
                                    result.Reason ??= "Some storage pause attribution is unverified; preserve those torrents until inspected.";
                                }
                                return owned != false;
                            });
                    }
                    var actionBudget = MaintenancePolicies.Get(cfg.Maintenance, operation)?.MaxActionsPerRun
                        ?? (operation == MaintenanceOperation.DuplicateTorrentCleanup ? 1 : int.MaxValue);
                    // A zero mutation budget still permits bounded physical inspection; do not save progress past discarded actions.
                    var inspectOrphansOnly = operation == MaintenanceOperation.OrphanScan && actionBudget == 0;
                    IEnumerable<MaintenanceAction> actions = operation switch
                    {
                        MaintenanceOperation.OrphanScan => PlanOrphans(id, cfg, inventory, result, inspectOrphansOnly ? null : plan.InspectionCursors, ct,
                            inspectOrphansOnly ? null : actionBudget, diagnostics: plan.Diagnostics),
                        MaintenanceOperation.HardlinkAudit => await PlanHardlinksAsync(id, cfg, client!, inspectable, ct, plan.Diagnostics, result, plan.InspectionCursors, observations: plan.HardlinkObservations),
                        MaintenanceOperation.UnregisteredCleanup => PlanUnregistered(id, cfg, inspectable, seeding, result),
                        MaintenanceOperation.DuplicateTorrentCleanup => await PlanDuplicatesAsync(effective, id, inspectable, inventory, seeding, actionBudget, ct,
                            result, plan.InspectionCursors),
                        MaintenanceOperation.CategoryReconcile => PlanCategories(id, cfg, client!, inspectable),
                        MaintenanceOperation.AutomaticManagement => PlanAutomaticManagement(id, cfg, client!, inspectable),
                        MaintenanceOperation.PrivateTagging => PlanPrivateTags(id, cfg, client!, inspectable),
                        MaintenanceOperation.TrackerErrorTagging => PlanTrackerErrorTags(id, cfg, client!, inspectable),
                        MaintenanceOperation.RepairPaused => PlanRepair(id, cfg, client!, inspectable),
                        MaintenanceOperation.ErrorRecovery => PlanRecovery(id, cfg, client!, inspectable, seeding),
                        MaintenanceOperation.RecycleRetention => await PlanRetentionAsync(id, cfg, retentionOwnership, result, plan.Diagnostics,
                            recycleProofs[id] = new RecyclePreviewEvidence(), ct, plan.InspectionCursors),
                        _ => []
                    };
                    var reviewedTorrents = inspectable.ToLookup(item => item.Torrent.Hash, StringComparer.OrdinalIgnoreCase);
                    foreach (var action in operation == MaintenanceOperation.OrphanScan ? actions : actions.Take(actionBudget))
                    {
                        if (inspectOrphansOnly) continue;
                        action.Operation = operation;
                        action.Arguments["operation"] = operation.ToString();
                        if (action.TorrentHash != null)
                        {
                            var targets = reviewedTorrents[action.TorrentHash];
                            var target = targets.Count() == 1 ? targets.First().Torrent : null;
                            if (target != null && target.ClientInstanceId.Equals(action.ClientInstanceId, StringComparison.OrdinalIgnoreCase))
                                action.ReviewedTorrentTarget = ReviewedTarget(target, client);
                            if (action.ReviewedTorrentTarget == null)
                                action.BlockedReason ??= "Torrent identity or category could not be verified during preview.";
                        }
                        // Duplicate proposals already pass their exact retirement-intent/HnR gate in PlanDuplicatesAsync.
                        if (action.BlockedReason == null && action.Kind is (MaintenanceActionKind.RecycleContent
                            or MaintenanceActionKind.DeleteContent or MaintenanceActionKind.RemoveUnregisteredEntry))
                        {
                            var candidate = inspectable.FirstOrDefault(i => i.Torrent.Hash == action.TorrentHash);
                            if (candidate == null) action.BlockedReason ??= $"Torrent '{action.TorrentHash}' is missing from the client's inspected metadata.";
                            else if (!await seeding.CanDeleteTorrentAsync(candidate.Torrent, "maintenance preview", ct))
                                action.BlockedReason ??= (await seeding.EvaluateRemovalAsync(candidate.Torrent, TorrentRemovalIntent.SeedingLimit, ct))?.Reason ?? "Protection service rejected removal without diagnostic evidence.";
                        }
                        if (MaintenanceRequirements.MovesContent(action.Kind))
                        {
                            var item = inventory.Torrents.FirstOrDefault(i => i.Torrent.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase) && i.Torrent.Hash == action.TorrentHash);
                            var blocked = !inventory.IsComplete ? "File-reference inventory is incomplete."
                                : cfg.Maintenance.PathMappings.Count == 0 ? "Maintenance requires explicit local path mappings."
                                : !cfg.Maintenance.RecycleBin.Enabled ? "Maintenance recycling is disabled."
                                : item != null && !item.CanRecycleFiles ? "Torrent files cannot be inspected locally." : null;
                            action.BlockedReason ??= blocked;
                            if (item != null && (!inventory.IsComplete || !item.CanRecycleFiles) && uninspectableContent.Add(item.Torrent.Hash))
                            { result.Uninspectable++; result.Examined = Math.Max(0, result.Examined - 1); }
                        }
                        plan.Actions.Add(action);
                    }
                    if (result.State == "blocked" && result.Reason != null) AddIssue("operation-prerequisite", result.Reason);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    result.State = "blocked"; result.Reason = "Local inspection failed; no actions from this operation will run.";
                    plan.Actions.RemoveAll(a => a.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase) && a.Operation == operation);
                    AddIssue("local-inspection-failed", result.Reason);
                }
                void AddIssue(string code, string message) => MaintenanceDiagnostic.Add(plan.Diagnostics, code, id, message,
                    "Check Maintenance settings, path mappings, and filesystem access in Config, then preview again.", operations: [operation]);
            }
        }
        NormalizeActions(plan);
        foreach (var result in plan.OperationResults)
        {
            var actions = plan.Actions.Where(a => a.ClientInstanceId.Equals(result.ClientInstanceId, StringComparison.OrdinalIgnoreCase) && a.Operation == result.Operation).ToList();
            result.Actionable = actions.Count(a => a.BlockedReason == null);
            result.BlockedActions = actions.Count - result.Actionable;
            if (result.State is "disabled" or "blocked") continue;
            if (rejectedAwaitingAction.TryGetValue(result, out var rejected))
            {
                // A retry omitted by action budget or conflict normalization cannot clear the earlier rejection.
                rejected.ExceptWith(actions.Where(a => a.Kind == MaintenanceActionKind.Recheck && a.BlockedReason == null && a.TorrentHash != null)
                    .Select(a => a.TorrentHash!));
                result.Uninspectable += rejected.Count;
                result.Examined -= rejected.Count;
                if (rejected.Count > 0) result.Reason ??= "Some rejected rechecks still require a verified retry.";
            }
            var deferred = result.Operation == MaintenanceOperation.OrphanScan && result.Reason is OrphanScanDeferredReason or OrphanScanIncompleteSweepReason
                || result.Operation == MaintenanceOperation.DuplicateTorrentCleanup && result.Reason == DuplicateInspectionDeferredReason
                || result.Operation == MaintenanceOperation.RecycleRetention && recycleProofs.TryGetValue(result.ClientInstanceId, out var retentionProof) && retentionProof.PlanningDeferred;
            var discoveryAdvances = result.Operation == MaintenanceOperation.RecycleRetention
                && plan.InspectionCursors.TryGetValue(MaintenancePersistence.Key(result.ClientInstanceId, "", "cursor:RecycleDiscovery"), out var discoveryCursor)
                && discoveryCursor.Position != (discoveryCursor.Original == null ? "" : JsonConvert.DeserializeObject<ScanCursor>(discoveryCursor.Original)!.Position);
            result.State = result.Uninspectable > 0 || result.BlockedActions > 0
                ? result.Actionable > 0 || result.Examined > 0 && result.BlockedActions == 0 || deferred && discoveryAdvances ? "partial" : "blocked"
                : deferred ? "partial" : "ready";
            if (result.Uninspectable > 0) result.Reason ??= "Some torrents could not be inspected; see diagnostics.";
            result.Reason ??= actions.FirstOrDefault(a => a.BlockedReason != null)?.BlockedReason;
        }
        foreach (var result in plan.OperationResults)
            _logger.LogDebug("Maintenance preview operation {MaintenanceOperation} on {ClientInstance}: state={State}; examined={Examined}; excluded={Excluded}; uninspectable={Uninspectable}; actionable={Actionable}; blocked={Blocked}; reason={Reason}",
                result.Operation, result.ClientInstanceId, result.State, result.Examined, result.Excluded, result.Uninspectable, result.Actionable, result.BlockedActions, result.Reason ?? "inspection completed");
        _logger.LogInformation("Maintenance preview completed: candidates={Candidates}; blocked={Blocked}; diagnostics={Diagnostics}; elapsed={ElapsedMs:F1}ms", plan.CandidateCount, plan.BlockedCount, plan.Diagnostics.Count, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        plan.Warnings.AddRange(plan.Diagnostics.Select(d => $"[{d.ClientInstanceId}] {d.Message} ({d.AffectedFiles} files, {d.AffectedTorrents} torrents)"));
        await ObservePreviewIssuesAsync(plan, scope.ServiceProvider, ct, inventory.InspectedClients, verificationStarted, inventory, _registry,
            recycleProofs, () => _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending());
        plan.HardlinkObservations.Clear();
        return await SavePlanAsync(plan, ct);
    }

    private static bool InspectionCursorChanged((string? Original, string Position) cursor)
    {
        if (cursor.Original == null) return cursor.Position.Length > 0;
        try { return cursor.Position != JsonConvert.DeserializeObject<ScanCursor>(cursor.Original)?.Position; }
        catch (JsonException) { return true; } // A malformed advisory cursor can be repaired via exact CAS.
    }

    private async Task<MaintenancePlan> SavePlanAsync(MaintenancePlan plan, CancellationToken ct)
    {
        if (!plan.IsDraft)
        {
            plan.CanContinueInspection = plan.CriticalErrors.Count == 0 && plan.Actions.Count == 0
                && plan.Operations.Count == 1 && (plan.Operations[0] is MaintenanceOperation.OrphanScan or MaintenanceOperation.RecycleRetention or MaintenanceOperation.DuplicateTorrentCleanup)
                && plan.OperationResults.Any(result => (result.State is "partial" or "ready")
                    && InspectionCursorKeys(result.ClientInstanceId, result.Operation).Any(key => plan.InspectionCursors.TryGetValue(key, out var cursor)
                        && InspectionCursorChanged(cursor)));
            await _plans.SaveAsync(plan, ct);
        }
        return plan;
    }

    private static bool DiagnosticAffects(string code, InventoryRequirements required) => code switch
    {
        "tracker-list-failed" => required.HasFlag(InventoryRequirements.Trackers),
        "file-list-failed" or "empty-file-list" or "file-enumeration-unsupported" => required.HasFlag(InventoryRequirements.Files),
        "missing-mapping" or "invalid-mapping" or "unmatched-prefix" or "missing-file" or "unsafe-path" or "inaccessible-local-root" => required.HasFlag(InventoryRequirements.LocalFiles),
        _ => required != InventoryRequirements.None
    };

    private static IEnumerable<string> InspectionCursorKeys(string client, MaintenanceOperation operation)
    {
        yield return MaintenancePersistence.Key(client, "", $"cursor:{operation}");
        if (operation == MaintenanceOperation.RecycleRetention)
            yield return MaintenancePersistence.Key(client, "", "cursor:RecycleDiscovery");
    }

    internal Func<bool>? RetentionBudgetExpired { get; set; }
    private async Task<IEnumerable<MaintenanceAction>> PlanRetentionAsync(string id, TorrentClientInstanceConfig cfg,
        Lazy<Task<OrphanReferenceIndex>> retentionOwnership, MaintenanceOperationResult? result = null,
        List<MaintenanceDiagnostic>? diagnostics = null, RecyclePreviewEvidence? proof = null, CancellationToken ct = default,
        Dictionary<string, (string? Original, string Position)>? cursors = null)
    {
        result ??= new() { ClientInstanceId = id, Operation = MaintenanceOperation.RecycleRetention };
        diagnostics ??= [];
        var firstDiagnostic = diagnostics.Count;
        result.Examined = result.Excluded = result.Uninspectable = 0;
        var actions = new List<MaintenanceAction>();
        var remaining = cfg.Maintenance.RecycleBin.MaxFilesDeletedPerRun;
        IReadOnlyList<RecycleEntry> entries;
        var deletion = _deletion as SafeDeletionService;
        var inspection = proof ?? new RecyclePreviewEvidence();
        using var cursorScope = _scopes.CreateScope();
        var cursorDb = cursorScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var cursorKey = MaintenancePersistence.Key(id, "", "cursor:RecycleRetention");
        var discoveryKey = MaintenancePersistence.Key(id, "", "cursor:RecycleDiscovery");
        string previous; string? original;
        try
        {
            previous = MaintenancePersistence.ReadInspectionCursor(cursorDb, cursorKey, out original);
            var discovery = MaintenancePersistence.ReadInspectionCursor(cursorDb, discoveryKey, out var discoveryOriginal);
            entries = deletion != null ? deletion.InspectRecycleEntries(id, inspection, ct, previewBatch: true, discoveryPosition: discovery) : _deletion.InspectRecycleEntries(id);
            if (cursors != null && inspection.DiscoveryPosition is { } nextDiscovery && nextDiscovery != discovery)
                cursors[discoveryKey] = (discoveryOriginal, nextDiscovery);
            foreach (var failure in inspection.Failures)
            {
                result.Uninspectable++;
                MaintenanceDiagnostic.Add(diagnostics, RecyclePreviewEvidence.CodeSuffix, id, failure.Message, failure.Remediation,
                    failure.Example, operations: [MaintenanceOperation.RecycleRetention]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            result.State = "blocked";
            result.Uninspectable++;
            result.Reason = "Recycle storage could not be verified; files are preserved.";
            RetentionError(null, DiagnosticText.Error(ex), "Verify the recycle mount and split layout before retrying.");
            return actions;
        }
        if (proof != null && _deletion is not SafeDeletionService) proof.RootAccessible = proof.RootVerified = true;
        var inspectionClock = System.Diagnostics.Stopwatch.StartNew();
        // The discovery page has already checked these non-destructive adoption
        // candidates. Do not spend or wait for the journaled purge-file budget.
        foreach (var entry in entries.Where(entry => entry.State == "legacy"))
        {
            ct.ThrowIfCancellationRequested();
            result.Examined++;
            actions.Add(new()
            {
                ClientInstanceId = id,
                Operation = MaintenanceOperation.RecycleRetention,
                Kind = MaintenanceActionKind.RegisterRecycleEntry,
                Path = entry.Destination,
                Reason = "Begin a full retention period for legacy recycled content; no files will be deleted."
            });
        }
        var ordered = entries.Where(entry => entry.State != "legacy").OrderBy(entry => StringComparer.Ordinal.Compare(entry.Key, previous) <= 0)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal);
        string? last = null;
        var stopped = false;
        string? budgetCursor = null;
        string? preceding = null;
        foreach (var entry in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var due = entry.State == "committed" && (DateTimeOffset.UtcNow - entry.RecycledAt).TotalDays >= cfg.Maintenance.RecycleBin.RetentionDays;
            if (last != null && ((RetentionBudgetExpired?.Invoke() ?? inspectionClock.Elapsed > TimeSpan.FromSeconds(20))
                    || due && remaining == 0 && cfg.Maintenance.RecycleBin.MaxFilesDeletedPerRun > 0))
            {
                stopped = true;
                DeferInspection();
                break;
            }
            preceding = last;
            last = entry.Key;
            result.Examined++;
            if (entry.State != "committed")
            {
                result.State = "partial"; result.Uninspectable++;
                var movedStorage = entry.State == "storage-changed";
                var reason = movedStorage ? "Recycled content is outside its original configured retention scope; files are preserved."
                    : "Incomplete recycling or ambiguous references require manual recovery; files are preserved.";
                result.Reason = reason;
                RetentionError(entry, reason, movedStorage
                    ? "Verify the original recycle mount and restore its configuration or recover the recorded payload manually."
                    : "Preserve both paths and verify the torrent client's state before manual recovery.");
                continue;
            }
            if (!due)
            {
                // A policy-owned wait is not unfinished maintenance work. It also
                // cannot prove that an older recovery warning is resolved.
                inspection.Complete = false;
                continue;
            }
            if (remaining == 0)
            {
                if (cfg.Maintenance.RecycleBin.MaxFilesDeletedPerRun == 0) inspection.Complete = false;
                else DeferInspection();
                continue;
            }
            List<RecycleFileSnapshot> files;
            Dictionary<string, string>? reviewedDirectories = deletion != null ? new(StringComparer.Ordinal) : null;
            try
            {
                var ownership = inspection.ReservationOwnership?.ForActive(entry);
                var inspected = deletion != null ? deletion.InspectRecycleFiles(entry, ownership, reviewedDirectories, ct) : _deletion.InspectRecycleFiles(entry);
                files = inspected.Take(remaining).Select(file => file with { ReviewedIdentity = RecycleFileIdentity.Read(file.Path) }).ToList();
                if (!File.Exists(entry.Destination) && !Directory.Exists(entry.Destination))
                    throw new IOException("Recorded recycled content changed during inspection; verify storage.");
                if (inspected.Count == 0 && (reviewedDirectories == null || !reviewedDirectories.ContainsKey(entry.Destination)))
                {
                    DeferInspection(); continue;
                }
                var native = await retentionOwnership.Value;
                void RequireNativeOwnership(string path, bool directory)
                {
                    var allowed = native.CanRemove(path, directory);
                    if (allowed != true)
                        throw new FileReferenceInspectionDeferredException(native.Blocker ?? SafeDeletionService.RecycleOwnershipUnavailable,
                            routine: allowed == null && native.BudgetDeferred);
                }
                RequireNativeOwnership(entry.Destination, Directory.Exists(entry.Destination));
                foreach (var file in inspected) RequireNativeOwnership(file.Path, false);
                if (reviewedDirectories != null)
                    foreach (var path in reviewedDirectories.Keys) RequireNativeOwnership(path, true);
                if (files.Count == inspected.Count && files.All(file => file.ReviewedIdentity != null)) proof?.Verified.Add(entry.Key);
                else DeferInspection();
            }
            catch (FileReferenceInspectionDeferredException ex) when (ex.Routine) { DeferBudget(); continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.State = "partial"; result.Uninspectable++;
                result.Reason = ex is FileReferenceInspectionDeferredException ? ex.Message
                    : "A recorded recycle entry could not be verified; its files are preserved.";
                RetentionError(entry, DiagnosticText.Error(ex), "Verify current torrent file references, the recycle mount and recorded paths before attempting recovery.");
                continue;
            }
            // An empty directory cleanup still consumes one retention work slot, not a reclaimed file or byte.
            remaining -= Math.Max(1, files.Count);
            var arguments = new Dictionary<string, string> { ["entry"] = entry.Key, ["files"] = JsonConvert.SerializeObject(files) };
            if (files.Count == 0) arguments["emptyDirectory"] = "true";
            actions.Add(new()
            {
                ClientInstanceId = id,
                Operation = MaintenanceOperation.RecycleRetention,
                Kind = MaintenanceActionKind.DeleteExpiredRecycleItem,
                Path = entry.Destination,
                Bytes = files.Sum(f => f.Bytes),
                Destructive = true,
                Arguments = arguments,
                ReviewedRecycleFiles = files,
                ReviewedRecycleDirectories = reviewedDirectories,
                Reason = files.Count == 0 ? "Remove the reviewed empty recycle directory after its retention period."
                    : $"Permanently delete {files.Count} reviewed files after their recycling retention period."
            });
        }
        if (inspection.ReservationOwnership?.CompletePreviewBatch() == false)
        {
            // No cached comparison can authorize an action or issue resolution
            // when the common evidence changed during this preview.
            actions.Clear();
            if (diagnostics.Count > firstDiagnostic) diagnostics.RemoveRange(firstDiagnostic, diagnostics.Count - firstDiagnostic);
            inspection.Verified.Clear(); inspection.Retired.Clear(); inspection.Failures.Clear();
            inspection.RootVerified = false; inspection.Complete = false; inspection.PlanningDeferred = true;
            result.State = "partial";
            result.Reason = RecycleInspectionDeferredReason;
            if (cursors != null && last != null && last != previous)
                cursors[cursorKey] = (original, last);
            return actions;
        }
        if (cursors != null && budgetCursor != null)
            cursors[cursorKey] = (original, budgetCursor != previous ? budgetCursor : last ?? previous);
        else if (cursors != null && (stopped && last != null || original != null && previous != ""))
            cursors[cursorKey] = (original, stopped ? last! : "");
        if (!inspection.Complete) result.Reason ??= RecycleInspectionDeferredReason;
        return actions;

        void DeferBudget()
        {
            // Begin the next bounded pass with the first deferred candidate where
            // possible; a failed first candidate still yields to later work.
            budgetCursor ??= preceding ?? previous;
            DeferInspection();
        }
        void DeferInspection()
        {
            inspection.Complete = false;
            inspection.PlanningDeferred = true;
            result.Reason ??= RecycleInspectionDeferredReason;
        }
        void RetentionError(RecycleEntry? entry, string message, string remediation)
        {
            var example = entry == null ? null : new MaintenanceDiagnosticExample(entry.TorrentHash, null, entry.Source, entry.Destination);
            MaintenanceDiagnostic.Add(diagnostics, RecyclePreviewEvidence.CodeSuffix, id, message, remediation, example,
                operations: [MaintenanceOperation.RecycleRetention]);
            if (proof != null)
            {
                proof.Complete = false;
                proof.Failures.Add(new(entry?.Key ?? RecyclePreviewEvidence.Root, message, remediation, example));
            }
        }
    }

    private static void NormalizeActions(MaintenancePlan plan)
    {
        string Property(MaintenanceAction a) => a.Kind switch
        {
            MaintenanceActionKind.AddTag or MaintenanceActionKind.RemoveTag => "tag:" + a.Arguments.GetValueOrDefault("tag"),
            MaintenanceActionKind.Resume or MaintenanceActionKind.Recheck or MaintenanceActionKind.ParkTorrent => "run-state",
            MaintenanceActionKind.RecycleContent or MaintenanceActionKind.DeleteContent or MaintenanceActionKind.RemoveUnregisteredEntry or MaintenanceActionKind.RemoveDuplicateEntry => "removal",
            _ => a.Kind.ToString()
        };
        string Target(MaintenanceAction a) => $"{a.ClientInstanceId.ToUpperInvariant()}|{a.TorrentHash?.ToUpperInvariant() ?? a.Path}|{Property(a)}";
        string Value(MaintenanceAction a) => a.Kind + "|" + string.Join("|", a.Arguments.Where(p => p.Key != "operation" && p.Key != "tracker").OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"));
        var seen = new HashSet<string>();
        plan.Actions.RemoveAll(a => a.BlockedReason == null && !seen.Add(Target(a) + "|" + Value(a)));
        foreach (var group in plan.Actions.Where(a => a.BlockedReason == null).GroupBy(Target))
        {
            if (group.Select(Value).Distinct().Count() < 2) continue;
            foreach (var action in group) action.BlockedReason = "Conflicting maintenance mutations target the same property.";
            var first = group.First();
            MaintenanceDiagnostic.Add(plan.Diagnostics, "conflicting-actions", first.ClientInstanceId,
                "Conflicting maintenance actions were blocked.", "Resolve overlapping category rules in Config.",
                new(first.TorrentHash, first.TorrentName, null, first.Path), operations: group.Select(a => a.Operation));
        }
    }

    public Task<MaintenanceRunSummary> ApplyAsync(string planId, CancellationToken ct = default) => ApplyReviewedAsync(planId, false, ct);
    public Task<MaintenanceRunSummary> ApplyOnceAsync(string planId, CancellationToken ct = default) => ApplyReviewedAsync(planId, true, ct);
    private async Task<MaintenanceRunSummary> ApplyReviewedAsync(string planId, bool once, CancellationToken ct)
    {
        MaintenancePlan plan;
        using (var configuration = _config.BeginOperation())
        using (var admission = ConfigMutationGuard.EnterActionAdmission(ct))
        {
            var reviewed = await _plans.ReadAsync(planId, ct) ?? throw new KeyNotFoundException("Maintenance plan was not found.");
            plan = reviewed.Plan;
            if (plan.IsDraft) throw new InvalidOperationException("Draft previews cannot execute.");
            if (plan.Consumed) throw new InvalidOperationException("Maintenance plan has already been consumed.");
            if (plan.ExpiresAt <= DateTimeOffset.UtcNow) throw new InvalidOperationException("Maintenance plan has expired.");
            if (plan.CriticalErrors.Count > 0) throw new InvalidOperationException("Maintenance plan contains critical validation errors.");
            if (!once && (plan.Actions.Any(a => a.BlockedReason == null && !CanRunAutomatically(a.ClientInstanceId, a.Operation))
                || plan.OperationResults.Any(r => InspectionCursorKeys(r.ClientInstanceId, r.Operation).Any(plan.InspectionCursors.ContainsKey)
                    && !CanRunAutomatically(r.ClientInstanceId, r.Operation))))
                throw new InvalidOperationException("Use a reviewed one-time apply for Manual tools, or save Automatic mode.");
            if (!_config.IsOperationCurrent() || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(plan.ConfigurationFingerprint),
                    Encoding.UTF8.GetBytes(Fingerprint())))
                throw new InvalidOperationException("Maintenance configuration changed after preview.");
            if (!await _plans.ConsumeAsync(reviewed, ct))
                throw new InvalidOperationException("Maintenance plan has already been consumed or is no longer available.");
            if (plan.ExpiresAt <= DateTimeOffset.UtcNow) throw new InvalidOperationException("Maintenance plan has expired.");
        }
        return await ApplyPlanAsync(plan, once ? "once" : "apply", ct, once);
    }

    private bool CanRunAutomatically(string id, MaintenanceOperation? operation = null)
    {
        var cfg = _config.GetTorrentClient(id);
        if (operation == null) return Enum.GetValues<MaintenanceOperation>().Any(op => CanRunAutomatically(id, op));
        return IsAutomatic(_config, cfg, operation.Value);
    }

    internal static bool IsAutomatic(TorrentarrConfig config, TorrentClientInstanceConfig? client, MaintenanceOperation operation)
        => config.IsOperationCurrent() && client is { Disabled: false }
            && MaintenanceRequirements.Enabled(operation, client.Maintenance)
            && MaintenancePolicies.Mode(client.Maintenance, operation) == "automatic";

    public async Task<MaintenanceRunSummary> RunAsync(IEnumerable<string>? instanceIds = null, string trigger = "manual", CancellationToken ct = default,
        IEnumerable<MaintenanceOperation>? operations = null)
    {
        var ids = instanceIds?.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            ?? _config.GetAllTorrentClients().Keys.Where(id => CanRunAutomatically(id)).ToList();
        var requested = operations?.Distinct().ToHashSet();
        if (requested?.Any(op => !Enum.IsDefined(op)) == true) throw new InvalidOperationException("Unknown maintenance operation.");
        foreach (var id in ids)
        {
            if (!CanRunAutomatically(id)) throw new InvalidOperationException($"Automatic maintenance is not enabled for '{id}'.");
        }
        var combined = new MaintenancePlan { ClientInstanceIds = ids, ConfigurationFingerprint = Fingerprint() };
        foreach (var id in ids)
        {
            if (!CanRunAutomatically(id)) throw new InvalidOperationException($"Automatic maintenance is no longer enabled for '{id}'.");
            var allowed = Enum.GetValues<MaintenanceOperation>().Where(op => CanRunAutomatically(id, op)).ToHashSet();
            var selected = (requested is { Count: > 0 } ? requested.Intersect(allowed) : allowed).ToList();
            foreach (var operation in (requested ?? []).Except(allowed))
                combined.OperationResults.Add(new()
                {
                    ClientInstanceId = id,
                    Operation = operation,
                    State = MaintenanceRequirements.Enabled(operation, _config.GetTorrentClient(id)!.Maintenance) ? "blocked" : "disabled",
                    Reason = "Operation is not enabled in Automatic mode."
                });
            if (selected.Count == 0) continue;
            var plan = await PreviewAsync(new MaintenancePreviewRequest { ClientInstanceIds = [id], Operations = selected }, ct, automatic: true);
            if (plan.CriticalErrors.Count > 0) throw new InvalidOperationException(string.Join("; ", plan.CriticalErrors));
            plan.Consumed = true;
            foreach (var cursor in plan.InspectionCursors) combined.InspectionCursors[cursor.Key] = cursor.Value;
            combined.Actions.AddRange(plan.Actions);
            combined.OperationResults.AddRange(plan.OperationResults);
            combined.Diagnostics.AddRange(plan.Diagnostics);
        }
        NormalizeActions(combined);
        return await ApplyPlanAsync(combined, trigger, ct, automaticRun: true);
    }

    public void Cancel()
    {
        CancellationTokenSource[] active;
        lock (_stateLock) active = _activeRuns.Values.Select(r => r.Cancellation).ToArray();
        foreach (var cancellation in active)
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }

    public bool Cancel(string runId)
    {
        CancellationTokenSource? cancellation;
        lock (_stateLock) cancellation = _activeRuns.TryGetValue(runId, out var active) ? active.Cancellation : null;
        if (cancellation == null) return false;
        try { cancellation.Cancel(); return true; }
        catch (ObjectDisposedException) { return false; }
    }

    public IReadOnlyList<MaintenanceRunSummary> GetHistory(int limit = 50)
    {
        lock (_stateLock) return _history.Read(limit);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {

        Task duplicateRecovery = Task.CompletedTask;
        Task nativePolicyRecovery = Task.CompletedTask;
        DateTime? lastMinute = null;
        long lastRevision = -1;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
                var revision = _config.Revision;
                // Saving settings must not launch a tool in the current schedule minute.
                if (lastRevision >= 0 && lastRevision != revision) lastMinute = minute;
                lastRevision = revision;
                if (lastMinute != minute)
                {
                    lastMinute = minute;
                    if (duplicateRecovery.IsCompleted)
                        duplicateRecovery = Task.Run(() => ReconcileOneDuplicatePairAsync(stoppingToken));
                    if (nativePolicyRecovery.IsCompleted)
                        nativePolicyRecovery = Task.Run(() => ReconcileOneNativePolicyAbsenceAsync(stoppingToken));
                    await RunDueAsync(new DateTimeOffset(minute, TimeSpan.Zero), stoppingToken, revision, waitForExecution: false);
                }
                _reloader?.Acknowledge("storage-cleanup", lastRevision);
                if (_reloader != null) await _reloader.WaitForChangeAsync(lastRevision, TimeSpan.FromSeconds(15), stoppingToken);
                else await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Scheduled maintenance run failed");
            }
        }
        Task[] running;
        lock (_scheduledClients) running = _scheduledClients.Values.ToArray();
        await Task.WhenAll(running.Append(duplicateRecovery).Append(nativePolicyRecovery));
    }

    // Duplicate proof performs native piece and filesystem reads. Keep it separate
    // from free-space allocation and scheduled admissions; rotate one pair per minute.
    internal static TimeSpan DuplicateRecoveryBudget(long? payloadBytes)
    {
        // Allow slow local disks to finish an exceptional full-piece proof instead
        // of restarting the same prefix at each minute. This runs as one isolated
        // cancellable task, not part of free-space or worker processing.
        const long conservativeBytesPerSecond = 1024 * 1024;
        var extra = Math.Max(0, payloadBytes.GetValueOrDefault()) / conservativeBytesPerSecond;
        return TimeSpan.FromSeconds(Math.Min(120L + extra, (long)TimeSpan.FromDays(30).TotalSeconds));
    }

    internal const string DuplicateRecoveryIssueCode = "maintenance.duplicate-removal-unverified";
    private static OperationalIssueReport DuplicateRecoveryIssue(string client, string actionId, string hash, long? attemptAt)
        => new(DuplicateRecoveryIssueCode, "automation", "Duplicate record removal could not be verified",
            "The candidate and retained record remain protected while fresh native evidence is unavailable.",
            "Check both torrent clients and their mapped native files. Torrentarr will retry verification without repeating removal.",
            ClientInstance: client, SubjectType: "duplicate-removal", SubjectId: actionId, Severity: "warning", Target: "maintenance",
            Evidence: new(AffectedTorrents: 1, TorrentHashes: [hash], AutomaticRecheckEligibleAt: attemptAt is > 0
                ? new DateTimeOffset(attemptAt.Value, TimeSpan.Zero).AddMinutes(1) : null));

    internal static async Task ResolveSettledNativeMutationIssuesAsync(TorrentarrDbContext db, IOperationalIssueReporter issues, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var active = await db.OperationalIssues.AsNoTracking().Where(issue => (issue.Code == DuplicateRecoveryIssueCode || issue.Code == TorrentStateCommands.NativePolicyIssueCode
            || issue.Code == TorrentStateCommands.NativePolicyUnreadableCode) && issue.ResolvedAt == null && issue.LastObserved < started).ToListAsync(ct);
        foreach (var issue in active)
        {
            var unreadable = issue.Code == TorrentStateCommands.NativePolicyUnreadableCode;
            var duplicate = issue.Code == DuplicateRecoveryIssueCode;
            string? verified;
            if (unreadable)
            {
                var fields = issue.SubjectId.Split(':');
                if (fields.Length != 2 || !QueueReceiptEndpointScope.Known(fields[0]) || string.IsNullOrEmpty(fields[1])
                    || TorrentStateCommands.HasUnreadableNativePolicyEvidence(db, fields[0], fields[1])) continue;
                var observedAt = new DateTimeOffset(issue.LastObserved, TimeSpan.Zero);
                verified = await db.WorkerHistory.AsNoTracking().Where(history => history.Type == "native-policy-reconciliation"
                    && history.ClientEndpointBinding == fields[0] && history.SubjectId.ToUpper() == fields[1].ToUpper()
                    && history.Timestamp > observedAt && (history.Outcome == "confirmed" || history.Outcome == "superseded"))
                    .Select(history => history.Outcome).FirstOrDefaultAsync(ct);
            }
            else
            {
                if (!Guid.TryParseExact(issue.SubjectId, "N", out _)) continue;
                verified = await db.WorkerHistory.AsNoTracking().Where(history => history.RunId == issue.SubjectId && history.Loop == "maintenance"
                    && (duplicate && history.Type == "torrent-removal" && history.Details == "{\"duplicate\":true,\"deleteFiles\":false}"
                        && (history.Outcome == "confirmed" || history.Outcome == "rejected" || history.Outcome == "not-dispatched")
                        || !duplicate && history.Type == "native-policy-reconciliation" && (history.Outcome == "confirmed" || history.Outcome == "superseded")))
                    .Select(history => history.Outcome).FirstOrDefaultAsync(ct);
            }
            if (verified != null)
            {
                var report = new OperationalIssueReport(issue.Code, issue.Category, issue.Title, issue.Impact, issue.Remediation,
                    ArrInstance: issue.ArrInstance, ClientInstance: issue.ClientInstance, SubjectType: issue.SubjectType, SubjectId: issue.SubjectId,
                    Severity: issue.Severity, Target: issue.Target);
                await issues.ResolveVerifiedAsync(report, started, unreadable ? "Repaired native policy evidence independently verified."
                    : duplicate ? verified == "confirmed" ? "Ordered native absence and retained payload verified." : "Native record removal was not dispatched or was refused."
                    : verified == "confirmed" ? "Exact current native policy state verified." : "Old request retired after authoritative native absence or incarnation replacement.", ct);
            }
        }
    }

    internal async Task ReconcileOneNativePolicyAbsenceAsync(CancellationToken ct)
    {
        using var configuration = _config.BeginOperation();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, _config.GetConfigurationChangedToken());
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            db.Database.SetCommandTimeout(1);
            var endpoint = TorrentStateCommands.NextNativePolicyAbsenceEndpoint(db);
            if (endpoint == null) return;
            var clients = _config.GetAllTorrentClients().Where(pair => !pair.Value.Disabled
                && (_registry.GetClient(pair.Key) as RegisteredTorrentClient)?.EndpointBinding == endpoint)
                .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (clients.Count == 0) return;
            var inventory = await FreeSpaceInventory.ReadAsync(_config, _registry, _logger, budget.Token, scope: clients);
            if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return;
            TorrentStateCommands.ReconcileAbsent(db, inventory, nativePolicyOnly: true);
            if (scope.ServiceProvider.GetService<IOperationalIssueReporter>() is { } issues)
                await ResolveSettledNativeMutationIssuesAsync(db, issues, budget.Token);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
        catch (Exception ex) { _logger.LogDebug(ex, "Native policy absence reconciliation deferred; durable evidence remains pending."); }
    }

    internal async Task ReconcileOneDuplicatePairAsync(CancellationToken ct)
    {
        CancellationTokenSource? budget = null;
        try
        {
            using var configuration = _config.BeginOperation();
            using var linked = budget = CancellationTokenSource.CreateLinkedTokenSource(ct, _config.GetConfigurationChangedToken());
            budget.CancelAfter(TimeSpan.FromMinutes(2));
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            db.Database.SetCommandTimeout(1);
            var issues = scope.ServiceProvider.GetService<IOperationalIssueReporter>();
            if (issues != null) await ResolveSettledNativeMutationIssuesAsync(db, issues, budget.Token);
            var next = TorrentStateCommands.NextDuplicatePair(db, DateTime.UtcNow.Ticks);
            if (next == null) return;
            var candidateKey = next.Value.Key.Split('|');
            var survivorKey = next.Value.SurvivorKey.Split('|');
            if (candidateKey.Length != 4 || survivorKey.Length != 4) return;
            if (issues != null && TorrentStateCommands.ReadDuplicateRemoval(db, next.Value.Key) is { PairProjectionReserved: true } pending
                && DateTime.UtcNow.Ticks - pending.RecordedAt >= TimeSpan.FromMinutes(10).Ticks)
                await issues.ReportAsync(DuplicateRecoveryIssue(candidateKey[0], pending.ActionId, candidateKey[1], pending.PairLastAttemptAt), budget.Token);
            var targetHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { candidateKey[1], survivorKey[1] };
            var inventory = await FreeSpaceInventory.ReadAsync(_config, _registry, _logger, budget.Token, scope: next.Value.Clients, targetHashes: targetHashes);
            var survivorSize = inventory.Torrents
                .Where(item => item.InstanceName.Equals(survivorKey[0], StringComparison.OrdinalIgnoreCase)
                    && item.Torrent.Hash.Equals(survivorKey[1], StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Torrent.ObservedTotalSize).Max();
            budget.CancelAfter(DuplicateRecoveryBudget(survivorSize));
            async Task<bool> CandidateStillAbsentAsync(string key, TorrentStateCommands.Receipt receipt, CancellationToken token)
            {
                var fields = key.Split('|');
                if (fields.Length != 4 || !_config.IsOperationCurrent()) return false;
                var clientId = fields[0];
                var hash = fields[1];
                var current = await FreeSpaceInventory.ReadAsync(_config, _registry, _logger, token,
                    scope: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { clientId },
                    targetHashes: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { hash });
                return _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                    && current.ObservedClients.TryGetValue(clientId, out var observed) && observed > receipt.RecordedAt
                    && current.ObservedEndpoints.GetValueOrDefault(clientId) == receipt.EndpointBinding
                    && !current.Torrents.Any(item => item.Torrent.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)
                        && item.Torrent.AddedOn <= receipt.AddedOn);
            }
            await TorrentStateCommands.ReconcileDuplicatePairsAsync(db, inventory,
                (survivor, proof, token) => DuplicateTorrentPayload.VerifySurvivorAsync(_config, _registry, survivor, proof, token),
                CandidateStillAbsentAsync, budget.Token, next.Value.Key,
                actionId => SharedStorageGuard.ReadDuplicateProjectionRetirement(db, actionId, _config, _registry));
            if (issues != null) await ResolveSettledNativeMutationIssuesAsync(db, issues, budget.Token);
        }
        catch (OperationCanceledException) when (budget?.IsCancellationRequested == true || ct.IsCancellationRequested) { }
        catch (OperationCanceledException ex)
        {
            _logger.LogDebug(ex, "Duplicate record verification was independently cancelled; its durable proof remains pending.");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Duplicate record reconciliation deferred; its durable proof remains pending.");
        }
    }

    internal async Task RunDueAsync(DateTimeOffset now, CancellationToken ct = default, long? expectedRevision = null,
        bool waitForExecution = true)
    {
        var dueJobs = new List<(string Client, List<MaintenanceOperation> Operations)>();
        var minute = new DateTimeOffset(now.UtcDateTime.AddTicks(-(now.UtcDateTime.Ticks % TimeSpan.TicksPerMinute)), TimeSpan.Zero);
        var claim = minute.ToString("O");
        long revision;
        HashSet<string> configured;
        try
        {
            using (_config.BeginOperation())
            using (ConfigMutationGuard.EnterProcessing())
            {
                revision = _config.Revision;
                if (expectedRevision.HasValue && expectedRevision != revision) return;
                var clients = _config.GetAllTorrentClients();
                configured = clients.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var (id, cfg) in clients)
                {
                    ct.ThrowIfCancellationRequested();
                    if (cfg.Disabled || !cfg.Maintenance.Enabled) continue;
                    var due = Enum.GetValues<MaintenanceOperation>().Where(op => CanRunAutomatically(id, op)
                        && CronSchedule.Matches(MaintenancePolicies.Schedule(cfg.Maintenance, op), minute.UtcDateTime)).ToList();
                    if (due.Count == 0) continue;
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                        var claimed = await SqliteWriteRetry.RunAsync(db, "claim scheduled maintenance", token =>
                        {
                            using var transaction = db.Database.BeginTransaction();
                            var selected = due.Where(op =>
                            {
                                token.ThrowIfCancellationRequested();
                                var key = ScheduledMinuteKey(id, op);
                                // UTC round-trip strings preserve minute order after clock rollback.
                                if (string.CompareOrdinal(MaintenancePersistence.Read<ScanCursor>(db, key).Position, claim) >= 0) return false;
                                MaintenancePersistence.Write(db, key, new ScanCursor { Position = claim });
                                return true;
                            }).ToList();
                            transaction.Commit();
                            return Task.FromResult(selected);
                        }, ct, _logger, client: id);
                        if (claimed.Count > 0) dueJobs.Add((id, claimed));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        RecordScheduleOutcome(id, due, minute, ScheduleClaimSaveError, ex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var (id, operations) in dueJobs)
                RecordScheduleOutcome(id, operations, minute, "Shutdown prevented scheduled work.");
            throw;
        }

        // Do not carry the admission leases into background execution.
        var admitted = new List<Task>();
        var skipped = new List<(string Client, List<MaintenanceOperation> Operations)>();
        if (dueJobs.Count == 0) return;
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var acquired = false;
        try
        {
            await _scheduledAdmission.WaitAsync(ct);
            acquired = true;
            using var stateScope = _scopes.CreateScope();
            var stateDb = stateScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            stateDb.Database.SetCommandTimeout(1);
            void RequireRevision()
            {
                if (_config.LatestRevision != revision || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                    throw new ConfigurationBusyException("Configuration changed before scheduled admission.");
                ct.ThrowIfCancellationRequested();
            }
            var lastAdmissions = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            using (ConfigMutationGuard.EnterProcessing())
            using (_config.BeginOperation())
            {
                RequireRevision();
                var keyByClient = configured.ToDictionary(id => MaintenancePersistence.Key(id, "", ScheduledAdmissionKind), id => id, StringComparer.Ordinal);
                var prior = await stateDb.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith("||" + ScheduledAdmissionKind))
                    .Select(row => new { row.Key, row.Data }).ToListAsync(ct);
                foreach (var row in prior)
                {
                    RequireRevision();
                    if (!keyByClient.TryGetValue(row.Key, out var owner))
                    { await MaintenancePersistence.DeleteAsync(stateDb, row.Key, ct); continue; }
                    try
                    {
                        if (JsonConvert.DeserializeObject<ScheduledAdmission>(row.Data) is { Sequence: > 0 } saved)
                            lastAdmissions[owner] = saved.Sequence;
                    }
                    catch (Newtonsoft.Json.JsonException) { }
                }
            }
            var sequence = lastAdmissions.Values.DefaultIfEmpty(0).Max();
            foreach (var (id, operations) in dueJobs.OrderBy(job => lastAdmissions.GetValueOrDefault(job.Client)))
            {
                lock (_scheduledClients)
                {
                    if (_scheduledClients.Count >= ScheduledClientLimit || _scheduledClients.ContainsKey(id))
                    { skipped.Add((id, operations)); handled.Add(id); continue; }
                }
                try
                {
                    using (ConfigMutationGuard.EnterProcessing())
                    using (_config.BeginOperation())
                    {
                        RequireRevision();
                        var next = checked(sequence + 1);
                        MaintenancePersistence.Write(stateDb, MaintenancePersistence.Key(id, "", ScheduledAdmissionKind), new ScheduledAdmission { Sequence = next });
                        sequence = next;
                    }
                }
                catch (ConfigurationBusyException)
                {
                    RecordScheduleOutcome(id, operations, minute, "Configuration changed before scheduled admission.");
                    handled.Add(id); continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RecordScheduleOutcome(id, operations, minute, "The scheduled admission order could not be saved.", ex);
                    handled.Add(id); continue;
                }
                lock (_scheduledClients)
                {
                    var job = Task.Run(() => RunScheduledAsync(id, operations, minute, revision, ct));
                    _scheduledClients.Add(id, job);
                    admitted.Add(job); handled.Add(id);
                }
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var (id, operations) in dueJobs.Where(job => !handled.Contains(job.Client)))
                RecordScheduleOutcome(id, operations, minute, "Shutdown prevented scheduled work.");
            throw;
        }
        catch (ConfigurationBusyException)
        {
            foreach (var (id, operations) in dueJobs.Where(job => !handled.Contains(job.Client)))
                RecordScheduleOutcome(id, operations, minute, "Configuration changed before scheduled admission.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No admission ordering evidence could be read; due claims remain durable and
            // each job that was not launched has an explicit historical outcome.
            foreach (var (id, operations) in dueJobs.Where(job => !handled.Contains(job.Client)))
                RecordScheduleOutcome(id, operations, minute, "The scheduled admission order was unavailable.", ex);
        }
        finally
        {
            if (acquired) _scheduledAdmission.Release();
            foreach (var (id, operations) in skipped)
                RecordScheduleOutcome(id, operations, minute, "Scheduled capacity was exhausted or this client already had scheduled work.");
        }
        if (waitForExecution) await Task.WhenAll(admitted);
    }

    private async Task RunScheduledAsync(string client, List<MaintenanceOperation> operations, DateTimeOffset minute, long revision,
        CancellationToken ct)
    {
        try
        {
            using var configuration = _config.BeginOperation();
            if (ct.IsCancellationRequested || _config.Revision != revision)
            {
                RecordScheduleOutcome(client, operations, minute, "Shutdown or a configuration change prevented scheduled work.");
                return;
            }
            await RunAsync([client], "scheduled", ct, operations);
        }
        catch (Exception ex)
        {
            RecordScheduleOutcome(client, operations, minute, "Scheduled work did not finish.", ex);
        }
        finally
        {
            lock (_scheduledClients) _scheduledClients.Remove(client);
        }
    }

    private void RecordScheduleOutcome(string client, List<MaintenanceOperation> operations, DateTimeOffset minute,
        string reason, Exception? error = null)
    {
        var failed = error is not null and not OperationCanceledException;
        var result = failed ? "failed" : "skipped";
        _logger.LogWarning(error, "Scheduled maintenance {Result}: client={Client}; minute={Minute}; reason={Reason}", result, client, minute, reason);
        var run = new MaintenanceRunSummary
        {
            Trigger = "scheduled",
            ClientInstanceIds = [client],
            StartedAt = minute,
            CompletedAt = DateTimeOffset.UtcNow,
            Result = result,
            Skipped = failed ? 0 : operations.Count,
            Failed = failed ? operations.Count : 0,
            SkippedReasons = failed ? [] : [reason],
            Errors = failed ? [reason] : [],
            OperationResults = operations.Select(op => new MaintenanceOperationResult
            { ClientInstanceId = client, Operation = op, State = result, Reason = reason }).ToList()
        };
        lock (_stateLock)
        {
            _history.Append(run);
        }
    }

    private async Task<MaintenanceRunSummary> ApplyPlanAsync(MaintenancePlan plan, string trigger, CancellationToken outerCt, bool once = false, bool automaticRun = false)
    {
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        using var linked = _config.BeginCycle(outerCt);
        var hardlinkScans = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var run = new MaintenanceRunSummary
        {
            Trigger = trigger,
            ClientInstanceIds = plan.ClientInstanceIds,
            Planned = plan.CandidateCount,
            Blocked = plan.BlockedCount,
            OperationResults = plan.OperationResults,
            Diagnostics = plan.Diagnostics
        };
        using var runScope = _logger.BeginScope(new Dictionary<string, object> { ["Operation"] = "MaintenanceRun", ["CycleId"] = run.RunId });
        var clientNames = string.Join(",", run.ClientInstanceIds).Replace("\r", "").Replace("\n", "");
        _logger.LogInformation("Maintenance run started: trigger={Trigger}; clients={Clients}; planned={Planned}; blocked={Blocked}", DiagnosticText.Safe(trigger), DiagnosticText.Safe(clientNames), run.Planned, run.Blocked);
        lock (_stateLock) _activeRuns.Add(run.RunId, (run, linked.Lifetime));

        try
        {
            // The operation pins one configuration snapshot; a new revision still stops each action below.
            if (!_config.IsOperationCurrent() || plan.ConfigurationFingerprint != Fingerprint())
                throw new OperationCanceledException("Maintenance configuration changed.");
            using var scope = _scopes.CreateScope();
            var seeding = scope.ServiceProvider.GetRequiredService<ISeedingService>();
            var inventory = new TorrentInventory { OwnershipRequested = false };
            var ownershipBudget = new FileReferenceInspectionBudget();
            var purgedByClient = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var movedByClient = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var rechecksByClient = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var unregisteredByTracker = new Dictionary<(string Client, string Tracker), int>();
            void MarkIncomplete(MaintenanceAction action, string reason)
            {
                foreach (var operation in run.OperationResults.Where(result => result.Operation == action.Operation
                    && result.ClientInstanceId.Equals(action.ClientInstanceId, StringComparison.OrdinalIgnoreCase)))
                {
                    if (operation.State == "ready") operation.State = "partial";
                    operation.Uninspectable++;
                    operation.Reason ??= reason;
                }
            }
            foreach (var action in plan.Actions)
            {
                using var actionScope = _logger.BeginScope(new Dictionary<string, object> { ["ClientInstance"] = action.ClientInstanceId, ["TorrentHash"] = action.TorrentHash ?? "" });
                _logger.LogTrace("Maintenance action evaluated: id={ActionId}; operation={MaintenanceOperation}; kind={Kind}; name={Name}; path={Path}; destructive={Destructive}; reason={Reason}; blockedReason={BlockedReason}", action.Id, action.Operation, action.Kind, action.TorrentName, action.Path, action.Destructive, action.Reason, action.BlockedReason);
                linked.Token.ThrowIfCancellationRequested();
                if (action.BlockedReason != null)
                {
                    continue;
                }
                if (!TryAdmitAction(action))
                {
                    run.Skipped++;
                    run.SkippedReasons.Add($"{action.TorrentName ?? action.Path}: A conflicting maintenance mutation is already in progress; review again after it completes.");
                    continue;
                }
                try
                {
                    var cfg = _config.GetTorrentClient(action.ClientInstanceId);
                    if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || cfg?.Maintenance.Enabled != true || !MaintenanceRequirements.Enabled(action.Operation, cfg.Maintenance) || (!once && !CanRunAutomatically(action.ClientInstanceId, action.Operation)))
                        throw new OperationCanceledException("Automatic maintenance is no longer enabled or configuration changed.");
                    string? budgetReason = null;
                    if (action.Kind is MaintenanceActionKind.RecycleContent
                        && movedByClient.GetValueOrDefault(action.ClientInstanceId) >= cfg.Maintenance.RecycleBin.MaxTorrentMovesPerRun)
                        budgetReason = "Per-run content move limit reached.";
                    if (action.Kind == MaintenanceActionKind.Recheck && rechecksByClient.GetValueOrDefault(action.ClientInstanceId) >= cfg.Maintenance.ErrorRecovery.MaxPerRun)
                        budgetReason = "Per-run new recheck limit reached.";
                    var trackerKey = (action.ClientInstanceId.ToUpperInvariant(), action.Arguments.GetValueOrDefault("tracker", ""));
                    if (trackerKey.Item2.Length > 0 && unregisteredByTracker.GetValueOrDefault(trackerKey) >= cfg.Maintenance.Unregistered.MaxPerTrackerPerRun)
                        budgetReason = "Per-tracker cleanup limit reached.";
                    if (budgetReason == null)
                    {
                        if (action.Kind is MaintenanceActionKind.QuarantineFile or MaintenanceActionKind.DeleteOrphanFile or MaintenanceActionKind.DeleteEmptyOrphanDirectory or MaintenanceActionKind.RecycleContent or MaintenanceActionKind.RemoveDuplicateEntry)
                        {
                            // Keep each mutation's inspection fresh, but do not start an unbounded
                            // series of full inventories. Let an in-flight read finish normally.
                            if (!ownershipBudget.TryStart())
                            {
                                run.Skipped++;
                                run.SkippedReasons.Add($"{action.TorrentName ?? action.Path}: File-reference inspection budget reached; preview again to continue.");
                                continue;
                            }
                            // Orphan actions collect at the deletion boundary. Recycle-torrent planning still needs the inventory here.
                            if (action.Kind is MaintenanceActionKind.RecycleContent or MaintenanceActionKind.RemoveDuplicateEntry)
                            {
                                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                                try { inventory = await CollectOwnershipAsync(action, linked.Token); }
                                finally { ownershipBudget.Record(started); }
                            }
                        }
                        else if (action.TorrentHash != null)
                            inventory = await _inventory.CollectAsync(new Dictionary<string, InventoryRequirements>
                            {
                                [action.ClientInstanceId] = MaintenanceRequirements.For(action.Operation, cfg.Maintenance)
                                    & ~InventoryRequirements.GlobalOwnership
                            }, linked.Token, action.TorrentHash);
                    }
                    var staleReason = budgetReason ?? await RevalidateActionAsync(action, inventory, seeding, linked.Token, hardlinkScans);
                    linked.Token.ThrowIfCancellationRequested();
                    if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                        throw new OperationCanceledException("Maintenance configuration changed during validation.");
                    if (staleReason != null)
                    {
                        _logger.LogDebug("Maintenance action deferred: {ActionId}; reason={Reason}", action.Id, staleReason);
                        run.Skipped++; run.SkippedReasons.Add($"{action.TorrentName ?? action.Path}: {staleReason}");
                        continue;
                    }
                    SafeDeletionResult result;
                    if (action.Kind == MaintenanceActionKind.DeleteExpiredRecycleItem)
                    {
                        var files = action.ReviewedRecycleFiles;
                        var alreadyPurged = purgedByClient.GetValueOrDefault(action.ClientInstanceId);
                        if (alreadyPurged + Math.Max(1, files.Count) > cfg.Maintenance.RecycleBin.MaxFilesDeletedPerRun)
                            throw new InvalidOperationException("Per-run purge limit reached.");
                        void FileDeleted(long bytes)
                        {
                            run.BytesReclaimed += bytes;
                            purgedByClient[action.ClientInstanceId] = purgedByClient.GetValueOrDefault(action.ClientInstanceId) + 1;
                        }
                        if (_deletion is SafeDeletionService deletion)
                            await deletion.PurgeRecycleEntryCoreAsync(action.ClientInstanceId, action.Arguments["entry"], files,
                                linked.Token, FileDeleted, action.ReviewedRecycleDirectories, null, ownershipBudget);
                        else
                            await _deletion.PurgeRecycleEntryAsync(action.ClientInstanceId, action.Arguments["entry"], files,
                                linked.Token, FileDeleted, action.ReviewedRecycleDirectories);
                        if (files.Count == 0) purgedByClient[action.ClientInstanceId] = alreadyPurged + 1;
                        result = new(true, false, 0);
                    }
                    else
                    {
                        _logger.LogInformation("Maintenance action requested: {ActionId}; kind={Kind}; name={Name}", action.Id, action.Kind, action.TorrentName);
                        var started = System.Diagnostics.Stopwatch.GetTimestamp();
                        try { result = await ApplyActionAsync(action, inventory, seeding, linked.Token, once, automaticRun); }
                        finally
                        {
                            if (action.Kind is MaintenanceActionKind.QuarantineFile or MaintenanceActionKind.DeleteOrphanFile or MaintenanceActionKind.DeleteEmptyOrphanDirectory)
                                ownershipBudget.Record(started);
                        }
                    }
                    // Even a deferred/unknown duplicate removal may already have changed the native inventory.
                    if (action.Kind == MaintenanceActionKind.RemoveDuplicateEntry)
                        inventory = new TorrentInventory { OwnershipRequested = false };
                    _logger.LogInformation("Maintenance action result: {ActionId}; accepted={Accepted}; deferred={Deferred}; contentPreserved={Preserved}; bytesMoved={BytesMoved}; error={Error}", action.Id, result.Success, result.Deferred, result.ContentPreserved, result.BytesMoved, result.Error ?? "none");
                    if (!result.NativeDeletionFailed && !result.ExecutionFailed)
                        TorrentStateCommands.RequireRemovalInspection(action.ClientInstanceId, result.RemovalDecision);
                    if (result.NativeDeletionFailed || result.ExecutionFailed)
                    {
                        run.Failed++;
                        run.Errors.Add($"{action.ClientInstanceId}: {action.Kind} ({action.TorrentName ?? action.TorrentHash ?? action.Path ?? action.Id}): {result.Error ?? "Torrent operation did not complete."}");
                        run.BytesMoved += result.BytesMoved;
                        if (action.Kind == MaintenanceActionKind.RecycleContent && result.BytesMoved > 0)
                            movedByClient[action.ClientInstanceId] = movedByClient.GetValueOrDefault(action.ClientInstanceId) + 1;
                        // A failed execution may already have changed remote state or payload ownership.
                        inventory = new TorrentInventory { OwnershipRequested = false };
                    }
                    else if (result.Deferred || result.VerificationIncomplete || result.RemovalDecision?.IsExpectedPolicyDeferral() == true)
                    {
                        if (result.VerificationIncomplete)
                            MarkIncomplete(action, result.Error ?? "Fresh recovery evidence is required.");
                        run.Skipped++;
                        run.SkippedReasons.Add($"{action.ClientInstanceId}: {action.Kind} ({action.TorrentName ?? action.TorrentHash}): {result.Error}");
                    }
                    else if (result.Success)
                    {
                        run.Applied++;
                        if (action.Kind == MaintenanceActionKind.Recheck) rechecksByClient[action.ClientInstanceId] = rechecksByClient.GetValueOrDefault(action.ClientInstanceId) + 1;
                        if (trackerKey.Item2.Length > 0) unregisteredByTracker[trackerKey] = unregisteredByTracker.GetValueOrDefault(trackerKey) + 1;
                        if (action.Kind is MaintenanceActionKind.RecycleContent)
                            movedByClient[action.ClientInstanceId] = movedByClient.GetValueOrDefault(action.ClientInstanceId) + 1;
                        run.BytesMoved += result.BytesMoved;
                        if (action.Kind is MaintenanceActionKind.SetCategory or MaintenanceActionKind.SetAutomaticManagement or MaintenanceActionKind.RecycleContent or MaintenanceActionKind.DeleteContent or MaintenanceActionKind.RemoveUnregisteredEntry or MaintenanceActionKind.RemoveDuplicateEntry)
                            inventory = new TorrentInventory { OwnershipRequested = false };
                    }
                    else
                    {
                        run.Failed++;
                        run.Errors.Add($"{action.ClientInstanceId}: {action.Kind} ({action.TorrentName ?? action.TorrentHash ?? action.Path ?? action.Id}): {result.Error ?? "Torrent client rejected the operation."}");
                    }
                    linked.Token.ThrowIfCancellationRequested();
                    if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                        throw new OperationCanceledException("Configuration changed during maintenance action.");
                }
                catch (FileReferenceInspectionDeferredException ex)
                {
                    MarkIncomplete(action, ex.Message);
                    run.Skipped++;
                    run.SkippedReasons.Add($"{action.ClientInstanceId}: {action.Kind}: {ex.Message}");
                }
                catch (Exception ex) when (ex is TorrentProcessingDeferredException or SqliteWriteBusyException or RetiredTorrentClientException)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    var reason = "Required maintenance evidence is incomplete; retry with a fresh observation.";
                    MarkIncomplete(action, reason);
                    run.Skipped++;
                    run.SkippedReasons.Add($"{action.ClientInstanceId}: {action.Kind}: {reason}");
                }
                catch (NativeTorrentAbsentException)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                        throw new OperationCanceledException("Configuration changed before maintenance action admission.");
                    inventory = new TorrentInventory { OwnershipRequested = false };
                    run.Skipped++;
                    run.SkippedReasons.Add($"{action.ClientInstanceId}: {action.Kind}: The torrent disappeared during exact native verification.");
                }
                catch (ConfigurationBusyException)
                {
                    // A publication can supersede an operation between inventory and admission.
                    throw new OperationCanceledException("Configuration changed before maintenance action admission.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    run.Failed++;
                    run.Errors.Add($"{action.ClientInstanceId}: {action.Kind} for {action.TorrentName ?? action.TorrentHash ?? action.Path ?? action.Id}: {ex.Message}");
                    _logger.LogError(ex, "Maintenance action {ActionId} failed", action.Id);
                }
                finally
                {
                    lock (_stateLock) _activeActions.Remove(action);
                }
            }
            linked.Token.ThrowIfCancellationRequested();
            if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                throw new OperationCanceledException("Configuration changed before saving maintenance inspection progress.");
            using (var cursorScope = _scopes.CreateScope())
            {
                var db = cursorScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                foreach (var cursor in plan.InspectionCursors)
                {
                    if (MaintenancePersistence.TryCommitInspectionCursor(db, cursor.Key, cursor.Value.Original, cursor.Value.Position)) continue;
                    foreach (var result in run.OperationResults.Where(result =>
                        InspectionCursorKeys(result.ClientInstanceId, result.Operation).Contains(cursor.Key, StringComparer.Ordinal)))
                    {
                        if (result.State == "ready") result.State = "partial";
                        result.Reason ??= "Maintenance inspection cursor changed; preview again before advancing.";
                    }
                }
            }
            run.Result = run.Failed > 0 || run.Skipped > 0 || run.Blocked > 0 || plan.OperationResults.Any(r => r.State is "blocked" or "partial") ? "partial" : "success";
        }
        catch (OperationCanceledException)
        {
            run.Result = "cancelled";
        }
        catch (Exception ex)
        {
            // An admitted run owns its terminal history, even if saving inspection progress fails.
            run.Result = run.Applied > 0 || run.BytesMoved > 0 || run.BytesReclaimed > 0 ? "partial" : "failed";
            run.Errors.Add("Maintenance run did not finish. Check the service logs before retrying.");
            _logger.LogError("Maintenance run failed before completion: {Error}", DiagnosticText.Error(ex));
        }
        finally
        {
            run.CompletedAt = DateTimeOffset.UtcNow;
            _logger.LogInformation("Maintenance run completed: result={Result}; applied={Applied}; skipped={Skipped}; failed={Failed}; blocked={Blocked}; elapsed={ElapsedMs:F1}ms", run.Result, run.Applied, run.Skipped, run.Failed, run.Blocked, (run.CompletedAt.Value - run.StartedAt).TotalMilliseconds);
            lock (_stateLock)
            {
                _activeRuns.Remove(run.RunId);
                _history.Append(run);
            }
        }
        return run;
    }

    private Task<TorrentInventory> CollectOwnershipAsync(MaintenanceAction action, CancellationToken ct)
    {
        var requirements = _config.GetAllTorrentClients().Where(p => !string.IsNullOrWhiteSpace(p.Value.Host) && p.Value.Host != "CHANGE_ME")
            .ToDictionary(p => p.Key, p => InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles | InventoryRequirements.GlobalOwnership
                | (action.Operation == MaintenanceOperation.DuplicateTorrentCleanup ? InventoryRequirements.Trackers | InventoryRequirements.Properties
                    : p.Key.Equals(action.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                        ? MaintenanceRequirements.For(action.Operation, p.Value.Maintenance) & InventoryRequirements.Trackers : InventoryRequirements.None), StringComparer.OrdinalIgnoreCase);
        return _inventory.CollectAsync(requirements, ct);
    }

    // Admission tracks only actual incompatible mutations, not ownership of a client or torrent.
    // No action waits for another run; an overlapping action is skipped and must be revalidated.
    private bool TryAdmitAction(MaintenanceAction action)
    {
        lock (_stateLock)
        {
            if (_activeActions.Any(other => ActionsConflict(action, other))) return false;
            _activeActions.Add(action);
            return true;
        }
    }

    internal static bool ActionsConflict(MaintenanceAction a, MaintenanceAction b)
    {
        static bool ChangesFiles(MaintenanceAction action) => action.Kind is
            MaintenanceActionKind.QuarantineFile or MaintenanceActionKind.DeleteOrphanFile
            or MaintenanceActionKind.DeleteEmptyOrphanDirectory or MaintenanceActionKind.RecycleContent
            or MaintenanceActionKind.DeleteContent or MaintenanceActionKind.DeleteExpiredRecycleItem
            or MaintenanceActionKind.RegisterRecycleEntry or MaintenanceActionKind.RemoveDuplicateEntry;
        static bool Retains(MaintenanceAction pair, MaintenanceAction other) => pair.Kind == MaintenanceActionKind.RemoveDuplicateEntry
            && string.Equals(pair.Arguments.GetValueOrDefault("survivorClient"), other.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pair.Arguments.GetValueOrDefault("survivorHash"), other.TorrentHash, StringComparison.OrdinalIgnoreCase);
        if (Retains(a, b) || Retains(b, a)) return true;
        // File ownership can overlap across clients and aliases. Do not execute two file
        // mutations against potentially shared storage at once until both are revalidated.
        if (ChangesFiles(a) && ChangesFiles(b)) return true;
        if (a.TorrentHash == null || b.TorrentHash == null
            || !a.ClientInstanceId.Equals(b.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
            || !a.TorrentHash.Equals(b.TorrentHash, StringComparison.OrdinalIgnoreCase)) return false;
        static bool IsTag(MaintenanceAction action) => action.Kind is MaintenanceActionKind.AddTag or MaintenanceActionKind.RemoveTag;
        if (IsTag(a) && IsTag(b))
            return TorrentTags.Split(a.Arguments.GetValueOrDefault("tag", ""))
                .Any(tag => TorrentTags.Split(b.Arguments.GetValueOrDefault("tag", "")).Any(other => TorrentTags.Equivalent(tag, other)));
        // Category and run-state changes can invalidate each other's protection evidence.
        return true;
    }

    private async Task<SafeDeletionResult> ApplyActionAsync(MaintenanceAction action, TorrentInventory inventory, ISeedingService seeding, CancellationToken ct, bool once, bool automaticRun)
    {
        if (action.Kind == MaintenanceActionKind.RegisterRecycleEntry)
        {
            if (_deletion is SafeDeletionService deletion) deletion.RegisterLegacyRecycleEntry(action.ClientInstanceId, action.Path!, ct);
            else _deletion.RegisterLegacyRecycleEntry(action.ClientInstanceId, action.Path!);
            return new(true, true, 0);
        }
        var client = _registry.GetClient(action.ClientInstanceId)
            ?? throw new InvalidOperationException("Torrent client disconnected before apply.");
        if (RecycleFileIdentity.IsSupported && action.Kind is (MaintenanceActionKind.QuarantineFile
            or MaintenanceActionKind.DeleteOrphanFile or MaintenanceActionKind.DeleteEmptyOrphanDirectory))
        {
            try
            {
                if (action.ReviewedOrphanIdentity is null || action.ReviewedOrphanIdentity != RecycleFileIdentity.ReadReviewedOrphan(
                    action.Path!, action.Kind == MaintenanceActionKind.DeleteEmptyOrphanDirectory))
                    return new(false, true, 0, "The reviewed orphan path changed; preview again.", Deferred: true);
            }
            catch (IOException)
            {
                return new(false, true, 0, "The reviewed orphan path could not be verified; preview again.", Deferred: true);
            }
        }
        switch (action.Kind)
        {
            case MaintenanceActionKind.QuarantineFile:
                return await _deletion.QuarantineFileAsync(action.ClientInstanceId, action.Path!, ct, action.ReviewedOrphanIdentity);
            case MaintenanceActionKind.DeleteOrphanFile:
                return await _deletion.DeleteOrphanFileAsync(action.ClientInstanceId, action.Path!, null, ct, action.ReviewedOrphanIdentity);
            case MaintenanceActionKind.DeleteEmptyOrphanDirectory:
                return await _deletion.DeleteEmptyOrphanDirectoryAsync(action.ClientInstanceId, action.Path!, null, ct, action.ReviewedOrphanIdentity);
            case MaintenanceActionKind.AddTag:
            case MaintenanceActionKind.RemoveTag:
                var tagTorrent = inventory.Torrents.Single(t => t.Torrent.ClientInstanceId == action.ClientInstanceId && t.Torrent.Hash == action.TorrentHash).Torrent;
                var requestedTag = MaintenanceConfigValidation.NormalizeSingleTag(action.Arguments["tag"]);
                if (requestedTag == null)
                    return new(false, true, 0, "A maintenance tag action requires one tag without commas.", Deferred: true);
                if (TorrentInfo.IsReservedAutomationTag(requestedTag))
                    return new(false, true, 0, "Reserved tag cannot be changed by maintenance.");
                var adding = action.Kind == MaintenanceActionKind.AddTag;
                var tag = adding ? TorrentTags.Canonical(requestedTag) : requestedTag;
                var deferred = false;
                bool SameTagTarget(TorrentInfo current) => string.Equals(current.Hash, tagTorrent.Hash, StringComparison.OrdinalIgnoreCase)
                    && current.AddedOn > 0 && current.AddedOn == tagTorrent.AddedOn
                    && current.EndpointBinding == tagTorrent.EndpointBinding
                    && (current.EndpointBinding == null || current.HasObservedTags);
                async Task<bool> CanDispatchTagAsync()
                {
                    var current = await client.GetTorrentAsync(action.TorrentHash!, ct);
                    var settings = _config.GetTorrentClient(action.ClientInstanceId);
                    if (current == null || !SameTagTarget(current)
                        || current.EndpointBinding != null && !current.HasObservedCategory
                        || current.Category != tagTorrent.Category || current.Tags != tagTorrent.Tags
                        || current.SavePath != tagTorrent.SavePath || current.ContentPath != tagTorrent.ContentPath
                        || current.IsPrivate.HasValue && tagTorrent.IsPrivate.HasValue && current.IsPrivate != tagTorrent.IsPrivate
                        || settings == null || settings.Disabled || !settings.Maintenance.Enabled
                        || !MaintenanceRequirements.Enabled(action.Operation, settings.Maintenance)
                        || MaintenanceConfigValidation.TagSettingError(settings.Maintenance, action.Operation) != null
                        || !once && !CanRunAutomatically(action.ClientInstanceId, action.Operation)
                        || !IsInScope(current, settings, operation: action.Operation)
                        || !IsOperationScope(current, settings.Maintenance, action.Operation)
                        || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                        || !ReferenceEquals(client, _registry.GetClient(action.ClientInstanceId))
                        || (adding ? TorrentTags.Has(current.Tags, tag) : OwnedTag(action.ClientInstanceId, current, tag) == null))
                    {
                        deferred = true;
                        return false;
                    }
                    // A positively absent assignment cannot retain its prior ownership if this request is later unverified.
                    if (adding && OwnsTag(action.ClientInstanceId, current, tag)) RecordTagOwnership(false);
                    return true;
                }
                var success = client is RegisteredTorrentClient registered
                    ? await registered.UpdateVerifiedTagAsync(action.TorrentHash!, tag, adding, CanDispatchTagAsync, ct)
                    : await CanDispatchTagAsync() && (adding ? await client.AddTagsAsync([action.TorrentHash!], [tag], ct)
                        : await client.RemoveTagsAsync([action.TorrentHash!], [tag], ct));
                if (deferred)
                    return new(false, true, 0, "Torrent identity or tag attribution changed after review.", Deferred: true);
                if (!success) return Result(false);

                void RecordTagOwnership(bool owned)
                {
                    using var tagScope = _scopes.CreateScope();
                    string[] tags = adding ? [tag] : TorrentTags.Split(tagTorrent.Tags).Where(value => TorrentTags.Equivalent(value, tag)).ToArray();
                    foreach (var assigned in tags)
                        MaintenancePersistence.Write(tagScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(),
                            MaintenancePersistence.Key(action.ClientInstanceId, action.TorrentHash!, "tag:" + assigned.ToUpperInvariant()),
                            new TagAssignmentReceipt { Owned = owned, AddedOn = tagTorrent.AddedOn, EndpointBinding = tagTorrent.EndpointBinding, Tag = assigned });
                }
                // Acknowledged removals retire ownership even when the response cannot be checked:
                // a later manual reassignment must not inherit the previous claim.
                if (!adding) RecordTagOwnership(false);
                TorrentInfo? confirmed = null;
                try { confirmed = await client.GetTorrentAsync(action.TorrentHash!, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Unable to verify accepted maintenance tag request ({ErrorType}).", ex.GetType().Name);
                }
                if (confirmed == null || !SameTagTarget(confirmed)
                    || !ReferenceEquals(client, _registry.GetClient(action.ClientInstanceId))
                    || (adding ? !TorrentTags.Split(confirmed.Tags).Contains(tag, StringComparer.Ordinal) : TorrentTags.Has(confirmed.Tags, tag)))
                    return new(false, true, 0, "Tag request was accepted but the assignment could not be verified.", Deferred: true);
                if (adding) RecordTagOwnership(true);
                return Result(true);
            case MaintenanceActionKind.Recheck:
                {
                    using var recoveryScope = _scopes.CreateScope();
                    var db = recoveryScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                    var torrent = inventory.Torrents.Single(t => t.Torrent.ClientInstanceId == action.ClientInstanceId && t.Torrent.Hash == action.TorrentHash).Torrent;
                    return await MaintenanceRecovery.RequestWithResultAsync(db, _config, _registry, client, torrent, action.Operation.ToString(), _config.GetTorrentClient(action.ClientInstanceId)!.Maintenance.ErrorRecovery, ct,
                        automaticRepair: automaticRun && action.Operation == MaintenanceOperation.RepairPaused, logger: _logger);
                }
            case MaintenanceActionKind.SetCategory:
            case MaintenanceActionKind.SetAutomaticManagement:
            case MaintenanceActionKind.Resume:
            case MaintenanceActionKind.ParkTorrent:
                {
                    using var commandScope = _scopes.CreateScope();
                    var db = commandScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                    var observedAt = DateTime.UtcNow.Ticks;
                    var torrent = await client.GetTorrentAsync(action.TorrentHash!, ct);
                    var planned = inventory.Torrents.Single(t => t.Torrent.ClientInstanceId == action.ClientInstanceId
                        && t.Torrent.Hash == action.TorrentHash).Torrent;
                    if (torrent == null || torrent.IsAutomationExcluded() || torrent.Tags != planned.Tags
                        || torrent.AutoManaged != planned.AutoManaged || !SeedingService.SameRemovalCandidate(planned, torrent)
                        || torrent.State.Equals("moving", StringComparison.OrdinalIgnoreCase)
                        || action.Kind == MaintenanceActionKind.ParkTorrent && !MaintenanceRecovery.CanParkDownload(torrent))
                        return new(false, true, 0, "Torrent state changed after review.", Deferred: true);
                    torrent.ClientInstanceId = action.ClientInstanceId;
                    async Task<bool> ProtectionStillClearedAsync(TorrentInfo current, CancellationToken token)
                    {
                        if (!await seeding.HnrAllowsDeleteAsync(current, "maintenance interruption or policy change", token)) return false;
                        if (action.Kind != MaintenanceActionKind.ParkTorrent) return true;
                        if (_config.GetTorrentClient(action.ClientInstanceId) is not { Disabled: false } settings
                            || !MaintenanceRecovery.CanParkDownload(current) || !MaintenanceRecovery.ShouldParkIncomplete(current, settings.Maintenance.Unregistered)
                            || !action.Arguments.TryGetValue("registration", out var registration)) return false;
                        // A now-healthy registration must not be parked. Use the same latest tracker response for both checks.
                        var trackers = await TrackerObservation.ReadAsync(client, current, token);
                        return MaintenanceRecovery.RegistrationStillRejected(trackers, settings.Maintenance.Unregistered, registration)
                            && seeding.HnrAllowsDelete(current, trackers);
                    }
                    if (action.Kind == MaintenanceActionKind.SetCategory)
                    {
                        if (!action.Arguments.TryGetValue("category", out var category) || category == null)
                            return new(false, true, 0, "A category change requires an explicit target category.", Deferred: true);
                        return await TorrentStateCommands.ChangePlacementAsync(db, _config, _registry, client, torrent, category, observedAt, ct, ProtectionStillClearedAsync);
                    }
                    if (action.Kind == MaintenanceActionKind.SetAutomaticManagement)
                        return await TorrentStateCommands.ChangePlacementAsync(db, _config, _registry, client, torrent, null, observedAt, ct, ProtectionStillClearedAsync);
                    if (action.Kind == MaintenanceActionKind.ParkTorrent)
                    {
                        var parkDeferred = false;
                        var parked = await TorrentStateCommands.SetRunningAsync(db, _config, _registry, client, torrent, false, observedAt, ct,
                            authorizeCurrent: current => MaintenanceRecovery.CanParkDownload(current) && !FreeSpacePauseGuard.IsOwnedOrMarked(db, current)
                                && MaintenanceRecovery.ReadRegistration(db, current) != null,
                            authorizeProtection: ProtectionStillClearedAsync, onDeferred: () => parkDeferred = true);
                        return parkDeferred ? new(false, true, 0, "Torrent state or protection clearance changed before the park request was sent.", Deferred: true) : Result(parked);
                    }
                    TrackerObservation.ResumeProof? resumeProof = null;
                    NativeShareLimits? resumeLimits = null;
                    async Task<bool> PrepareResumeAsync(CancellationToken token)
                    {
                        var current = await SeedingService.ReadMutationTargetAsync(_config, _registry, client, torrent, token, exactRemovalCandidate: true);
                        if (current == null || current.Progress != 1 || current.ObservedAmountLeft != 0) return false;
                        resumeProof = await TrackerObservation.ReadResumeProofAsync(client, current, token);
                        resumeLimits = await TorrentProcessor.ResolveNativeLimitsAsync(client, current, token);
                        return true;
                    }
                    var resumeDeferred = false;
                    var resumed = await TorrentStateCommands.SetRunningAsync(db, _config, _registry, client, torrent, true, observedAt, ct,
                        authorizeCurrent: latest => resumeProof?.Allows(db, _config, latest, seeding, DateTimeOffset.UtcNow) == true
                            && !TorrentProcessor.NativeLimitsBlockResume(latest, resumeLimits, DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                        onDeferred: () => resumeDeferred = true, prepareEligibility: PrepareResumeAsync);
                    return resumeDeferred ? new(false, true, 0, "Resume deferred: current tracker protection or native stop limits could not be verified.", Deferred: true) : Result(resumed);
                }
            case MaintenanceActionKind.RemoveDuplicateEntry:
                {
                    var candidate = inventory.Torrents.SingleOrDefault(item => item.Torrent.ClientInstanceId.Equals(action.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                        && item.Torrent.Hash.Equals(action.TorrentHash, StringComparison.OrdinalIgnoreCase));
                    var survivor = FindDuplicateSurvivor(inventory, action);
                    if (candidate == null || survivor == null)
                        return new(false, true, 0, "The reviewed duplicate pair is no longer available.", Deferred: true);
                    return await _deletion.RemoveDuplicateTorrentAsync(candidate, survivor, inventory, ct);
                }
            case MaintenanceActionKind.RemoveUnregisteredEntry:
                return await _deletion.RemoveUnregisteredTorrentAsync(action.ClientInstanceId, action.TorrentHash!, inventory,
                    action.Arguments["registration"], ct);
            case MaintenanceActionKind.DeleteContent:
            case MaintenanceActionKind.RecycleContent:
                return await _deletion.RemoveMaintenanceTorrentAsync(action.ClientInstanceId, action.TorrentHash!, true, inventory, ct: ct,
                    reviewedRecoveryEscalation: action.ReviewedRecoveryEscalation);
            default:
                return new SafeDeletionResult(false, true, 0, $"Unsupported maintenance action {action.Kind}.");
        }
    }

    private static (long AddedOn, string? EndpointBinding, string Category)? ReviewedTarget(TorrentInfo torrent, ITorrentClient? client) =>
        torrent.AddedOn > 0 && torrent.HasObservedCategory
            && (client is not RegisteredTorrentClient registered || torrent.EndpointBinding == registered.EndpointBinding)
            ? (torrent.AddedOn, torrent.EndpointBinding, torrent.Category) : null;

    private async Task<string?> RevalidateActionAsync(MaintenanceAction action, TorrentInventory inventory, ISeedingService seeding, CancellationToken ct, Dictionary<string, int>? hardlinkScans = null)
    {
        var client = _registry.GetClient(action.ClientInstanceId);
        var cfg = _config.GetTorrentClient(action.ClientInstanceId);
        if (cfg == null || cfg.Disabled || client == null && action.Kind is not (MaintenanceActionKind.DeleteExpiredRecycleItem or MaintenanceActionKind.RegisterRecycleEntry)) return "Torrent client is unavailable.";
        if (MaintenanceConfigValidation.TagSettingError(cfg.Maintenance, action.Operation) is { } tagError) return tagError;
        if (action.Kind is MaintenanceActionKind.DeleteExpiredRecycleItem or MaintenanceActionKind.RegisterRecycleEntry)
        {
            if (!cfg.Maintenance.RecycleBin.Enabled || !cfg.Maintenance.RecycleBin.RetentionEnabled) return "Recycle retention is disabled.";
            return action.Path == null || _paths.ValidateLocalPath(action.Path, Directory.Exists(action.Path) ? action.Path : Path.GetDirectoryName(action.Path)!, File.Exists(action.Path)) != null
                ? "Recycle root is inaccessible or unsafe." : null;
        }
        if (client == null) return "Torrent client is unavailable.";
        if (action.Kind is MaintenanceActionKind.DeleteContent or MaintenanceActionKind.DeleteOrphanFile && cfg.Maintenance.RecycleBin.Enabled
            || action.Kind is MaintenanceActionKind.RecycleContent or MaintenanceActionKind.QuarantineFile && !cfg.Maintenance.RecycleBin.Enabled)
            return "Recycling mode changed since preview. Create a new preview to confirm whether content will be recycled or permanently deleted.";
        if (action.Kind == MaintenanceActionKind.DeleteContent && !client.Capabilities.ContentDeletion)
            return "Client does not support native content deletion.";
        if (action.Kind is MaintenanceActionKind.QuarantineFile or MaintenanceActionKind.DeleteOrphanFile or MaintenanceActionKind.DeleteEmptyOrphanDirectory or MaintenanceActionKind.RecycleContent)
        {
            if (action.Kind == MaintenanceActionKind.RecycleContent && !inventory.IsComplete) return "File-reference inventory is incomplete.";
            if (cfg.Maintenance.PathMappings.Count == 0)
                return "Maintenance requires explicit local path mappings.";
        }
        if (action.Kind is MaintenanceActionKind.QuarantineFile or MaintenanceActionKind.DeleteOrphanFile or MaintenanceActionKind.DeleteEmptyOrphanDirectory && action.Path != null)
        {
            var normalized = Path.GetFullPath(action.Path);
            if (!MaintenanceRequirements.Enabled(MaintenanceOperation.OrphanScan, cfg.Maintenance) || !(action.Kind == MaintenanceActionKind.DeleteEmptyOrphanDirectory ? Directory.Exists(normalized) : File.Exists(normalized)) || SafeDeletionService.IsAutomationStorage(normalized, _config) || SafeDeletionService.OrphanPathIsReserved(_deletion.GetRecoveryPaths(), normalized, action.Kind == MaintenanceActionKind.DeleteEmptyOrphanDirectory)
                || action.Kind != MaintenanceActionKind.DeleteEmptyOrphanDirectory && File.GetLastWriteTimeUtc(normalized) > DateTime.UtcNow.AddMinutes(-cfg.Maintenance.Orphans.MinimumAgeMinutes))
                return "Orphan eligibility changed after preview.";
            var mapping = cfg.Maintenance.PathMappings.FirstOrDefault(m => cfg.Maintenance.Orphans.ScanRoots.Contains(m.LocalPath) && _paths.IsSafeDescendant(normalized, m.LocalPath));
            if (mapping == null || cfg.Maintenance.Orphans.ExcludePatterns.Any(pattern => FileSystemName.MatchesSimpleExpression(
                pattern, Path.GetRelativePath(mapping.LocalPath, normalized), OperatingSystem.IsWindows())))
                return "Orphan path is excluded or outside configured roots.";
        }
        if (action.TorrentHash != null)
        {
            var targets = inventory.Torrents.Where(i => i.Torrent.ClientInstanceId.Equals(action.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                && i.Torrent.Hash.Equals(action.TorrentHash, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (targets.Length != 1) return "The reviewed torrent no longer exists or its identity is ambiguous.";
            var item = targets[0];
            if (action.ReviewedTorrentTarget is not { } reviewed || ReviewedTarget(item.Torrent, client) != reviewed)
                return "Torrent identity or category changed after preview.";
            if (!IsInScope(item.Torrent, cfg, operation: action.Operation) || !IsOperationScope(item.Torrent, cfg.Maintenance, action.Operation)) return "Torrent no longer exists or is outside maintenance scope.";
            if (action.Kind is MaintenanceActionKind.SetCategory or MaintenanceActionKind.SetAutomaticManagement or MaintenanceActionKind.ParkTorrent
                && !await seeding.HnrAllowsDeleteAsync(item.Torrent, "maintenance interruption or policy change", ct))
                return "HnR obligations must clear before maintenance can interrupt activity or change category protection.";
            if (action.Kind is MaintenanceActionKind.RecycleContent or MaintenanceActionKind.DeleteContent or MaintenanceActionKind.RemoveUnregisteredEntry or MaintenanceActionKind.RemoveDuplicateEntry)
            {
                var intent = action.Kind == MaintenanceActionKind.RemoveDuplicateEntry ? RetirementGuard.Intent(_config, item.Torrent) : TorrentRemovalIntent.SeedingLimit;
                var decision = await seeding.EvaluateRemovalAsync(item.Torrent, intent, ct);
                TorrentStateCommands.RequireRemovalInspection(item.Torrent, decision);
                if (action.Kind == MaintenanceActionKind.RemoveDuplicateEntry && decision is not { Allowed: true, RegistrationLossRetirement: false })
                    return string.IsNullOrWhiteSpace(decision?.Reason) ? "Independent torrent retention protection is unverified." : decision.Reason;
                if (!(decision?.Allowed ?? await seeding.CanDeleteTorrentAsync(item.Torrent, "maintenance apply", ct)))
                    return string.IsNullOrWhiteSpace(decision?.Reason) ? "Protection service rejected removal without diagnostic evidence." : decision.Reason;
            }
            if (action.Kind is MaintenanceActionKind.RecycleContent or MaintenanceActionKind.DeleteContent or MaintenanceActionKind.RemoveUnregisteredEntry or MaintenanceActionKind.RemoveDuplicateEntry)
            {
                if (!item.TrackersComplete || !seeding.HnrAllowsDelete(item.Torrent, item.Trackers))
                    return ProtectionEvidence(seeding, item);
            }
            var required = MaintenanceRequirements.For(action.Operation, cfg.Maintenance);
            if (required.HasFlag(InventoryRequirements.Trackers) && !item.TrackersComplete) return "Tracker inspection is incomplete.";
            if (required.HasFlag(InventoryRequirements.Files) && !item.FilesComplete) return "Torrent file enumeration is incomplete.";
            if (action.Kind == MaintenanceActionKind.RecycleContent ? !item.CanRecycleFiles
                : (required.HasFlag(InventoryRequirements.LocalFiles) || MaintenanceRequirements.MovesContent(action.Kind)) && !item.LocalFilesComplete)
                return "Local file inspection is incomplete.";
            if (!Enum.TryParse<MaintenanceOperation>(action.Arguments.GetValueOrDefault("operation"), out var operation))
                return "Action has no valid preview operation.";
            if (operation == MaintenanceOperation.DuplicateTorrentCleanup)
            {
                var retained = FindDuplicateSurvivor(inventory, action);
                return action.Kind == MaintenanceActionKind.RemoveDuplicateEntry && inventory.IsComplete
                    && MaintenanceRequirements.Enabled(operation, cfg.Maintenance) && DuplicateTorrentPolicy.IsRemovalCandidate(item)
                    && retained != null && DuplicateTorrentPolicy.IsSurvivorCandidate(retained)
                    && _config.GetTorrentClient(retained.Torrent.ClientInstanceId) is { Disabled: false } retainedConfig
                    && IsInScope(retained.Torrent, retainedConfig, operation: operation) && IsOperationScope(retained.Torrent, retainedConfig.Maintenance, operation)
                    && DuplicateTorrentPolicy.PublicTrackerMerge(_config, item, retained) != null
                    ? null : "The reviewed duplicate pair or its configured scope changed after preview.";
            }
            IEnumerable<MaintenanceAction> candidates = operation switch
            {
                MaintenanceOperation.HardlinkAudit when MaintenanceRequirements.Enabled(MaintenanceOperation.HardlinkAudit, cfg.Maintenance) => await PlanHardlinksAsync(action.ClientInstanceId, cfg, client, [item], ct, scanCounts: hardlinkScans),
                MaintenanceOperation.UnregisteredCleanup when MaintenanceRequirements.Enabled(MaintenanceOperation.UnregisteredCleanup, cfg.Maintenance) => PlanUnregistered(action.ClientInstanceId, cfg, [item], seeding),
                MaintenanceOperation.CategoryReconcile => PlanCategories(action.ClientInstanceId, cfg, client, [item]),
                MaintenanceOperation.AutomaticManagement => PlanAutomaticManagement(action.ClientInstanceId, cfg, client, [item]),
                MaintenanceOperation.PrivateTagging => PlanPrivateTags(action.ClientInstanceId, cfg, client, [item]),
                MaintenanceOperation.TrackerErrorTagging => PlanTrackerErrorTags(action.ClientInstanceId, cfg, client, [item]),
                MaintenanceOperation.RepairPaused when MaintenanceRequirements.Enabled(MaintenanceOperation.RepairPaused, cfg.Maintenance) => PlanRepair(action.ClientInstanceId, cfg, client, [item]),
                MaintenanceOperation.ErrorRecovery => PlanRecovery(action.ClientInstanceId, cfg, client, [item], seeding),
                _ => []
            };
            var candidate = candidates.FirstOrDefault(c => c.Kind == action.Kind
                && c.Arguments.Count == action.Arguments.Count - 1
                && c.Arguments.All(p => action.Arguments.GetValueOrDefault(p.Key) == p.Value));
            if (candidate == null) return "Action eligibility changed after preview.";
            if (action.Operation == MaintenanceOperation.ErrorRecovery && action.Kind is (MaintenanceActionKind.RecycleContent or MaintenanceActionKind.DeleteContent)
                && (action.ReviewedRecoveryEscalation == null || candidate.ReviewedRecoveryEscalation != action.ReviewedRecoveryEscalation))
                return "The reviewed recovery incident changed after preview.";
            if (candidate.BlockedReason != null) return candidate.BlockedReason;
        }
        foreach (var capability in action.RequiredCapabilities)
        {
            var supported = capability.ToLowerInvariant() switch
            {
                "tags" => client.Capabilities.Tags,
                "categories" => client.Capabilities.Categories,
                "recheck" => client.Capabilities.Recheck,
                "automaticmanagement" => client.Capabilities.AutomaticManagement,
                "contentdeletion" => client.Capabilities.ContentDeletion,
                _ => false
            };
            if (!supported) return $"Required capability '{capability}' is no longer available.";
        }
        return null;
    }

    private static SafeDeletionResult Result(bool success)
        => success ? new(true, true, 0) : new(false, true, 0, "Torrent client rejected the operation.");

    internal IReadOnlyList<MaintenanceAction> PlanOrphans(string id, TorrentClientInstanceConfig cfg, TorrentInventory inventory,
        MaintenanceOperationResult? result = null, Dictionary<string, (string? Original, string Position)>? cursors = null,
        CancellationToken ct = default, int? actionLimit = null, Func<bool>? scanBudgetExpired = null, List<MaintenanceDiagnostic>? diagnostics = null)
    {
        var actions = new List<MaintenanceAction>();
        if (!inventory.IsComplete) return actions;
        if (result != null) { result.Examined = 0; result.Excluded = 0; result.Uninspectable = 0; }
        var recoveryPaths = _deletion.GetRecoveryPaths();
        var reservations = recoveryPaths.Concat(SafeDeletionService.AutomationStoragePaths(_config)).ToArray();
        var ownershipStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var ownership = new OrphanReferenceIndex(inventory, ct, reservations, allowSmb: true, payloadReservations: recoveryPaths);
        _logger.LogInformation("Orphan physical references inspected: complete={Complete}; references={References}; elapsedMs={ElapsedMs:F1}",
            ownership.IsComplete, inventory.LocalPathReferences.Count, System.Diagnostics.Stopwatch.GetElapsedTime(ownershipStarted).TotalMilliseconds);
        if (!ownership.IsComplete)
        {
            if (result != null)
            {
                result.State = "blocked";
                result.Reason = ownership.Blocker ?? "Physical file references could not be established on every mapped filesystem.";
            }
            return actions;
        }
        var mappings = cfg.Maintenance.PathMappings.Where(m => cfg.Maintenance.Orphans.ScanRoots.Contains(m.LocalPath)).ToArray();
        foreach (var mapping in mappings)
        {
            try
            {
                ownership.VerifyScanRoot(mapping.LocalPath);
                if (!Directory.Exists(mapping.LocalPath) || _paths.ValidateLocalPath(mapping.LocalPath, mapping.LocalPath) != null)
                    throw new IOException("Orphan root is missing, inaccessible or unsafe.");
            }
            catch (IOException ex)
            {
                if (result != null) { result.State = "blocked"; result.Reason = ex.Message; }
                return actions;
            }
        }
        using var cursorScope = _scopes.CreateScope();
        var cursorDb = cursorScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var cursorKey = MaintenancePersistence.Key(id, "", "cursor:OrphanScan");
        string previous;
        string? original;
        try { previous = MaintenancePersistence.ReadInspectionCursor(cursorDb, cursorKey, out original); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            if (result != null) { result.State = "blocked"; result.Reason = "Orphan inspection cursor could not be read."; }
            return actions;
        }
        // Preserve unreadable-subtree evidence across bounded batches. Legacy absolute file cursors have no prefix.
        const string incompletePrefix = "\0!";
        var incompleteSweep = previous.StartsWith(incompletePrefix, StringComparison.Ordinal);
        if (incompleteSweep) previous = previous[incompletePrefix.Length..];
        var scanStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        scanBudgetExpired ??= () => System.Diagnostics.Stopwatch.GetElapsedTime(scanStarted) >= TimeSpan.FromSeconds(30);
        var inspectedPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var plannedPaths = new HashSet<string>(inspectedPaths.Comparer);
        var knownOwned = inventory.LocalPathReferences.Keys.Select(SafeDeletionService.OrphanReferenceKey).ToHashSet(SafeDeletionService.OrphanReferenceComparer);
        var inspected = 0;
        var maxActions = Math.Min(cfg.Maintenance.Orphans.MaxFilesPerRun, actionLimit ?? int.MaxValue);
        bool IsReserved(string path) => SafeDeletionService.OrphanPathIsReserved(reservations, path);
        void CheckBudget()
        {
            ct.ThrowIfCancellationRequested();
            if (scanBudgetExpired() || ownership.InspectionBudgetReached) throw new OrphanInspectionBudgetException();
        }
        void Advance(string position) { if (cursors != null) cursors[cursorKey] = (original, incompleteSweep ? incompletePrefix + position : position); }
        void MarkUninspectable(string reason, bool localFailure = false)
        {
            incompleteSweep = true;
            if (localFailure && diagnostics != null) MaintenanceDiagnostic.Add(diagnostics, "local-inspection-failed", id, reason,
                "Check the orphan scan roots and filesystem access; remaining paths will be checked again.", operations: [MaintenanceOperation.OrphanScan]);
            if (result != null)
            {
                result.Uninspectable++;
                result.State = "partial";
                result.Reason = reason;
            }
        }
        bool CanRemove(string path, bool directory, string root)
        {
            var allowed = ownership.CanRemove(path, directory, scanRoot: root);
            if (!allowed.HasValue)
            {
                // Do not advance the cursor past an inspection which exhausted its physical proof budget.
                CheckBudget();
                MarkUninspectable(ownership.Blocker ?? "Some paths could not be verified using local filesystem identity.");
            }
            return allowed == true;
        }
        try
        {
            using var stream = OrphanScanTraversal.Read(mappings, previous, IsReserved, (directory, root) =>
            {
                if (_paths.ValidateLocalPath(directory, root) != null) throw new IOException("Orphan directory is inaccessible or unsafe.");
            }, CheckBudget).GetEnumerator();
            while (inspected < cfg.Maintenance.Orphans.MaxInspectedFilesPerRun && actions.Count < maxActions)
            {
                CheckBudget();
                if (!stream.MoveNext())
                {
                    // A completed tail cannot verify an unreadable earlier branch. Start a fresh sweep next time.
                    if (incompleteSweep && result != null)
                    {
                        result.State = "partial";
                        result.Reason ??= OrphanScanIncompleteSweepReason;
                    }
                    if (cursors != null) cursors[cursorKey] = (original, "");
                    return actions;
                }
                var entry = stream.Current;
                var path = Path.GetFullPath(entry.Path); var root = entry.Mapping.LocalPath;
                if (entry.InspectionFailed)
                {
                    inspected++;
                    if (result != null) result.Examined++;
                    MarkUninspectable("An orphan directory listing could not be verified; files are preserved.", localFailure: true);
                    Advance(entry.Position);
                    continue;
                }
                if (!inspectedPaths.Add(path)) continue;
                inspected++;
                if (result != null) result.Examined++;
                try
                {
                    var relative = Path.GetRelativePath(root, path);
                    if (cfg.Maintenance.Orphans.ExcludePatterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, relative, OperatingSystem.IsWindows())))
                    { Advance(entry.Position); continue; }
                    if (!entry.IsDirectory)
                    {
                        // Exact native references and reserved names cannot become orphan actions, even before a local stat.
                        if (knownOwned.Contains(SafeDeletionService.OrphanReferenceKey(path)) || IsReserved(path))
                        { Advance(entry.Position); continue; }
                        if (_paths.ValidateLocalPath(path, root, requireFile: true) != null) throw new IOException("Orphan file is inaccessible or unsafe.");
                        if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalMinutes >= cfg.Maintenance.Orphans.MinimumAgeMinutes
                            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && CanRemove(path, false, root))
                        {
                            actions.Add(new MaintenanceAction
                            {
                                Kind = cfg.Maintenance.RecycleBin.Enabled ? MaintenanceActionKind.QuarantineFile : MaintenanceActionKind.DeleteOrphanFile,
                                ClientInstanceId = id,
                                Path = path,
                                ReviewedOrphanIdentity = RecycleFileIdentity.ReadReviewedOrphan(path, directory: false),
                                Bytes = new FileInfo(path).Length,
                                Reason = cfg.Maintenance.RecycleBin.Enabled
                                    ? "File is not referenced by any connected torrent; it will be recycled."
                                    : "File is not referenced by any connected torrent; it will be permanently deleted because recycling is disabled.",
                                Destructive = true
                            });
                            plannedPaths.Add(path);
                        }
                    }
                    else if (!cfg.Maintenance.PathMappings.Any(m => Path.TrimEndingDirectorySeparator(Path.GetFullPath(m.LocalPath)).Equals(
                            Path.TrimEndingDirectorySeparator(path), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        && !SafeDeletionService.OrphanPathIsReserved(reservations, path, directory: true))
                    {
                        if (_paths.ValidateLocalPath(path, root) != null) throw new IOException("Orphan directory is inaccessible or unsafe.");
                        if (Directory.EnumerateFileSystemEntries(path).Any(p =>
                            { CheckBudget(); return !plannedPaths.Contains(Path.GetFullPath(p)); }) || !CanRemove(path, true, root))
                        { Advance(entry.Position); continue; }
                        actions.Add(new MaintenanceAction
                        {
                            Kind = MaintenanceActionKind.DeleteEmptyOrphanDirectory,
                            ClientInstanceId = id,
                            Path = path,
                            ReviewedOrphanIdentity = RecycleFileIdentity.ReadReviewedOrphan(path, directory: true),
                            Reason = "Remove orphan folder only after its contents have been cleaned up and it is empty.",
                            Destructive = true
                        });
                        plannedPaths.Add(path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    MarkUninspectable("An orphan path could not be verified; files are preserved.", localFailure: true);
                    Advance(entry.Position);
                    continue;
                }
                Advance(entry.Position);
            }
        }
        catch (OrphanInspectionBudgetException) { }
        if (result != null)
        {
            result.State = "partial";
            result.Reason ??= incompleteSweep ? OrphanScanIncompleteSweepReason : OrphanScanDeferredReason;
        }
        return actions;
    }

    private sealed class OrphanInspectionBudgetException : Exception;

    private async Task<IEnumerable<MaintenanceAction>> PlanHardlinksAsync(
        string id, TorrentClientInstanceConfig cfg, ITorrentClient client,
        IEnumerable<TorrentInventoryItem> items, CancellationToken ct, List<MaintenanceDiagnostic>? diagnostics = null, MaintenanceOperationResult? result = null, Dictionary<string, (string? Original, string Position)>? cursors = null, Dictionary<string, int>? scanCounts = null, List<HardlinkPreviewObservation>? observations = null)
    {
        var actions = new List<MaintenanceAction>();
        if (result != null) result.Examined = 0;
        var tag = MaintenanceConfigValidation.NormalizeSingleTag(cfg.Maintenance.Hardlinks.Tag);
        if (tag == null) return actions;
        using var cursorScope = _scopes.CreateScope();
        var cursorDb = cursorScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var cursorKey = MaintenancePersistence.Key(id, "", "cursor:HardlinkAudit");
        string previous;
        string? original;
        try { previous = MaintenancePersistence.ReadInspectionCursor(cursorDb, cursorKey, out original); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            if (result == null)
                throw new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id }, new HashSet<string>());
            result.State = "blocked";
            result.Reason = "Hardlink inspection cursor could not be read.";
            return actions;
        }
        var sorted = items.OrderBy(item => item.Torrent.Hash, StringComparer.Ordinal).ToList();
        var ordered = sorted.Where(item => string.CompareOrdinal(item.Torrent.Hash, previous) > 0).Concat(sorted.Where(item => string.CompareOrdinal(item.Torrent.Hash, previous) <= 0));
        var selected = ordered.Take(cfg.Maintenance.Hardlinks.MaxInspectedTorrentsPerRun).ToArray();
        var selectedFiles = selected.ToDictionary(item => item, item => item.Files.Where(file => file.LocalPath != null)
            .OrderByDescending(file => file.File.Size).FirstOrDefault());
        var identities = observations == null ? null : selectedFiles.ToDictionary(pair => pair.Key,
            pair => HardlinkPreviewIssues.ReadFileIdentity(pair.Value?.LocalPath));
        HardlinkRootInspection? rootInspection = null;
        if (cfg.Maintenance.Hardlinks.CountLinksInsideRoot)
        {
            var targetPaths = selectedFiles.Values.Select(file => file?.LocalPath).OfType<string>().Distinct().ToArray();
            var remaining = Math.Max(0, cfg.Maintenance.Hardlinks.MaxInspectedEntriesPerRun - (scanCounts?.GetValueOrDefault(id) ?? 0));
            rootInspection = await _hardlinks.InspectLibraryRootsAsync(targetPaths, cfg.Maintenance.Hardlinks.LibraryRoots,
                cfg.Maintenance.Hardlinks.IgnoredRoots, remaining, ct);
            if (scanCounts != null)
                scanCounts[id] = scanCounts.GetValueOrDefault(id) + (rootInspection?.InspectedEntries ?? 0);
        }
        foreach (var item in selected)
        {
            if (cursors != null) cursors[cursorKey] = (original, item.Torrent.Hash);
            if (cfg.Maintenance.Hardlinks.Categories.Count > 0
                && !cfg.Maintenance.Hardlinks.Categories.Contains(item.Torrent.Category, StringComparer.Ordinal)) continue;
            if (TorrentTags.MatchAny(item.Torrent.Tags, cfg.Maintenance.Hardlinks.ExcludedTags) != null) continue;
            var largest = selectedFiles[item];
            if (TorrentTags.Has(item.Torrent.Tags, tag) && !cfg.Maintenance.Hardlinks.RemoveClearedTag) continue;
            int? links = null;
            if (largest?.LocalPath != null)
            {
                try
                {
                    if (cfg.Maintenance.Hardlinks.CountLinksInsideRoot)
                        links = rootInspection?.LibraryLinks.GetValueOrDefault(largest.LocalPath) switch { true => 2, false => 1, null => null };
                    else links = await _hardlinks.GetLinkCountAsync(largest.LocalPath, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning("Hardlink inspection failed for client {InstanceId}", id); }
            }
            if (links == null)
            {
                if (result != null) result.Uninspectable++;
                if (diagnostics != null) MaintenanceDiagnostic.Add(diagnostics, "hardlink-inspection-failed", id,
                    rootInspection?.Evidence ?? "Hardlink count could not be determined.", "Check file access, library coverage, and platform hardlink inspection support.",
                    new(item.Torrent.Hash, item.Torrent.Name, largest?.ClientPath, largest?.LocalPath), operations: [MaintenanceOperation.HardlinkAudit]);
            }
            else if (result != null) result.Examined++;
            observations?.Add(new(item, largest, identities?.GetValueOrDefault(item), links == null ? rootInspection?.Evidence ?? "Hardlink count could not be determined." : null));
            if (links is > 1)
            {
                if (cfg.Maintenance.Hardlinks.RemoveClearedTag
                    && OwnedTag(id, item.Torrent, tag) is { } ownedTag)
                {
                    actions.Add(TagAction(id, item, ownedTag,
                        rootInspection == null ? "Additional hardlinks found; remove Torrentarr-owned tag."
                            : $"Library hardlink found; remove Torrentarr-owned tag. {rootInspection.Evidence}",
                        client.Capabilities.Tags ? null : "Client does not support tags.", removing: true));
                }
                continue;
            }
            if (TorrentTags.Has(item.Torrent.Tags, tag)) continue;
            actions.Add(TagAction(id, item, tag,
                rootInspection != null
                    ? $"{(links == null ? "Library coverage is unknown." : "Largest torrent file has no hardlink in the configured library roots.")} {rootInspection.Evidence}"
                    : links == null ? "Hardlink count could not be determined." : "Largest torrent file has no additional hardlinks.",
                !client.Capabilities.Tags ? "Client does not support tags."
                    : links == null ? "Hardlink inspection failed." : null, path: largest?.LocalPath));
        }
        return actions;
    }

    private static string ProtectionEvidence(ISeedingService seeding, TorrentInventoryItem item)
        => DiagnosticText.Safe($"HnR clearance denied for '{item.Torrent.Name}' ({item.Torrent.Hash}) on {item.Torrent.ClientInstanceId}; progress={item.Torrent.Progress:P1}, ratio={item.Torrent.Ratio:F3}, seeded={item.Torrent.SeedingTime}s, trackers inspected={item.TrackersComplete}. "
            + (seeding is SeedingService service
                ? string.Join("; ", service.GetProtectionDecisions(item.Torrent, item.Trackers).Where(d => d.State != "eligible").Select(d => $"{d.Tracker}: {d.State}; {d.Reason}"))
                : "Protection implementation did not provide tracker-specific diagnostic evidence."));

    private IEnumerable<MaintenanceAction> PlanUnregistered(string id, TorrentClientInstanceConfig cfg,
        IEnumerable<TorrentInventoryItem> items, ISeedingService seeding, MaintenanceOperationResult? result = null)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var config = cfg.Maintenance.Unregistered;
        var now = DateTimeOffset.UtcNow;
        var registrations = items.Where(item => item.Torrent.AddedOn > 0 && now.ToUnixTimeSeconds() - item.Torrent.AddedOn
                >= Math.Max(cfg.Maintenance.MinimumTorrentAgeMinutes, config.GraceMinutes) * 60L
                && !MaintenanceRecovery.HealthyTracker(item.Trackers))
            .Select(item => (Item: item, State: MaintenanceRecovery.ReadRegistration(db, item.Torrent))).ToList();
        var unreadable = registrations.Count(row => row.State == null);
        if (result != null && unreadable > 0)
        {
            result.Uninspectable += unreadable;
            result.Examined -= unreadable;
            result.Reason = "Some tracker registration receipts could not be read; their torrents and files are preserved.";
        }
        // Receipt coverage is independent of the action budget applied to the returned sequence.
        return PlanUnregisteredActions(id, cfg, registrations, seeding, now);
    }

    private IEnumerable<MaintenanceAction> PlanUnregisteredActions(string id, TorrentClientInstanceConfig cfg,
        IEnumerable<(TorrentInventoryItem Item, RegistrationObservation? State)> registrations, ISeedingService seeding, DateTimeOffset now)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var config = cfg.Maintenance.Unregistered;
        var trackerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, state) in registrations)
        {
            if (state == null) continue;
            var torrent = item.Torrent;
            var park = MaintenanceRecovery.ShouldParkIncomplete(torrent, config);
            if (park && IsAutomatic(_config, cfg, MaintenanceOperation.UnregisteredCleanup)) continue;
            var tracker = item.Trackers.FirstOrDefault(t => MaintenanceRecovery.MatchesUnregistered(t, config)
                && (park || MaintenanceRecovery.RegistrationTrackerKey(t) == state.TrackerKey));
            if (tracker == null) continue;
            var host = SeedingService.ExtractTrackerHost(tracker.Url);
            if (host.Length == 0 || trackerCounts.GetValueOrDefault(host) >= config.MaxPerTrackerPerRun) continue;
            if (park ? !MaintenanceRecovery.CanParkDownload(torrent)
                : !MaintenanceRecovery.CanRetireRejectedEntry(torrent)
                    || !MaintenanceRecovery.RegistrationConfirmed(state, cfg.Maintenance.ErrorRecovery, now)
                    || MaintenanceRecovery.BlocksAutomaticRemoval(db, torrent, cfg.Maintenance.ErrorRecovery)) continue;

            var blocker = park || cfg.Maintenance.PathMappings.Count > 0
                ? null : "Configure explicit Maintenance.PathMappings to reserve retained files before removing the torrent record.";
            if (blocker == null && !park && ImportRescueReceipt.BlocksRemoval(db, torrent, TorrentRemovalIntent.SeedingLimit))
                blocker = "Import rescue is awaiting reconciliation; keep the torrent and its files until fresh import evidence is available.";
            if (blocker == null && !seeding.HnrAllowsDelete(torrent, item.Trackers)) blocker = ProtectionEvidence(seeding, item);
            if (blocker == null) trackerCounts[host] = trackerCounts.GetValueOrDefault(host) + 1;
            yield return new()
            {
                Kind = park ? MaintenanceActionKind.ParkTorrent : MaintenanceActionKind.RemoveUnregisteredEntry,
                ClientInstanceId = id,
                TorrentHash = torrent.Hash,
                TorrentName = torrent.Name,
                Reason = park ? "Park the incomplete torrent after a confirmed tracker rejection. Keep its files."
                    : "Remove the torrent entry after a sustained tracker registration rejection. Keep its files.",
                Destructive = !park,
                BlockedReason = blocker,
                Arguments = new()
                {
                    ["tracker"] = host,
                    ["registration"] = MaintenanceRecovery.RegistrationTrackerKey(tracker),
                    ["addedOn"] = torrent.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }
            };
        }
    }

    private static RecoveryIncident? ReadRecoveryForPreview(TorrentarrDbContext db, TorrentInfo torrent, string kind)
    {
        try { return MaintenanceRecovery.Read(db, torrent, kind); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; }
    }

    private IEnumerable<MaintenanceAction> PlanRecovery(string id, TorrentClientInstanceConfig cfg, ITorrentClient client,
        IEnumerable<TorrentInventoryItem> items, ISeedingService seeding, bool requirementsPreview = false)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var config = cfg.Maintenance.ErrorRecovery;
        var count = 0;
        foreach (var item in items)
        {
            if (count >= config.MaxPerRun) yield break;
            if (!MaintenanceRecovery.IsError(item.Torrent, cfg.Maintenance)) continue;
            if (item.Torrent.AddedOn <= 0 || DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(item.Torrent.AddedOn)
                < TimeSpan.FromMinutes(Math.Max(cfg.Maintenance.MinimumTorrentAgeMinutes, 0))) continue;
            var healthy = MaintenanceRecovery.HealthyTracker(item.Trackers);
            var state = requirementsPreview ? ReadRecoveryForPreview(db, item.Torrent, nameof(MaintenanceOperation.ErrorRecovery))
                : MaintenanceRecovery.Read(db, item.Torrent, nameof(MaintenanceOperation.ErrorRecovery));
            if (state == null) continue; // The operation preview marks the unreadable receipt incomplete.
            var escalation = healthy ? null : MaintenanceRecovery.EscalationReceipt(state, item.Torrent, config, DateTimeOffset.UtcNow);
            var recycle = escalation != null;
            var retry = state.Attempts < config.MaxRepairAttempts && state.Stage is "new" or "rejected" or "checked" or "recurring"
                && (state.RequestedAt == null || DateTimeOffset.UtcNow - state.RequestedAt >= TimeSpan.FromMinutes(config.RetryMinutes));
            if (!retry && !recycle) continue;
            count++;
            yield return new MaintenanceAction
            {
                Kind = recycle ? cfg.Maintenance.RecycleBin.Enabled ? MaintenanceActionKind.RecycleContent : MaintenanceActionKind.DeleteContent : MaintenanceActionKind.Recheck,
                ReviewedRecoveryEscalation = escalation,
                ClientInstanceId = id,
                TorrentHash = item.Torrent.Hash,
                TorrentName = item.Torrent.Name,
                Reason = recycle ? $"Confirmed recurring failure after completed repair and sustained-error delay. Content will be {(cfg.Maintenance.RecycleBin.Enabled ? "moved to recycling" : "permanently deleted by the torrent client; recycling is disabled")}."
                    : "Repair first: check files before any escalation.",
                RequiredCapabilities = recycle ? cfg.Maintenance.RecycleBin.Enabled ? [] : ["contentDeletion"] : ["recheck"],
                Destructive = recycle,
                BlockedReason = recycle && !cfg.Maintenance.RecycleBin.Enabled && !client.Capabilities.ContentDeletion ? "Client does not support native content deletion; no content will be removed."
                    : recycle && !seeding.HnrAllowsDelete(item.Torrent, item.Trackers) ? ProtectionEvidence(seeding, item)
                    : !recycle && !client.Capabilities.Recheck ? "Client cannot recheck files." : null
            };
        }
    }

    private static IEnumerable<MaintenanceAction> PlanCategories(string id, TorrentClientInstanceConfig cfg, ITorrentClient client, IEnumerable<TorrentInventoryItem> items)
    {
        foreach (var item in items)
        {
            var assignment = cfg.Maintenance.TrackerAssignments.FirstOrDefault(rule =>
                !string.IsNullOrWhiteSpace(rule.TrackerContains)
                && item.Trackers.Any(t => t.Url.Contains(rule.TrackerContains, StringComparison.OrdinalIgnoreCase)));
            // Apply tags while the torrent still has its reviewed category. A later category change
            // invalidates other actions planned for the original category.
            if (assignment != null)
                foreach (var tag in assignment.Tags.SelectMany(TorrentTags.Split).Select(TorrentTags.Canonical)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Where(tag => !TorrentTags.Has(item.Torrent.Tags, tag)))
                    yield return TagAction(id, item, tag, "Tracker assignment selected this tag.",
                        client.Capabilities.Tags ? null : "Client does not support tags.");
            var mapping = cfg.Maintenance.CategoryMappings
                .Where(m => !string.IsNullOrWhiteSpace(m.ClientPath))
                .OrderByDescending(m => m.ClientPath.Length)
                .FirstOrDefault(m => NativeClientPath.MatchesPrefix(item.Torrent.SavePath, m.ClientPath));
            if (mapping != null && item.Torrent.Category != mapping.Category)
                yield return CategoryAction(id, item, mapping.Category, "Save path maps to a different category.",
                    client.Capabilities.Categories ? null : "Client does not support categories.");
            var transition = cfg.Maintenance.CategoryTransitions.FirstOrDefault(t => t.From == item.Torrent.Category);
            if (transition != null && transition.To != item.Torrent.Category && item.Torrent.Progress >= 1 && item.Torrent.CompletionOn > 0
                && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(item.Torrent.CompletionOn) >= TimeSpan.FromMinutes(transition.DelayMinutes))
                yield return CategoryAction(id, item, transition.To, "Completed torrent reached its category-transition delay.",
                    client.Capabilities.Categories ? null : "Client does not support categories.");
            if (assignment != null && !string.IsNullOrWhiteSpace(assignment.Category)
                && item.Torrent.Category != assignment.Category)
                yield return CategoryAction(id, item, assignment.Category, "Tracker assignment selected this category.", client.Capabilities.Categories ? null : "Client does not support categories.");
        }
    }

    private static MaintenanceAction CategoryAction(string id, TorrentInventoryItem item, string category, string reason, string? blockedReason = null) => new()
    {
        Kind = MaintenanceActionKind.SetCategory,
        ClientInstanceId = id,
        TorrentHash = item.Torrent.Hash,
        TorrentName = item.Torrent.Name,
        Reason = reason,
        Arguments = new() { ["category"] = category },
        RequiredCapabilities = ["categories"],
        BlockedReason = blockedReason
    };

    private static IEnumerable<MaintenanceAction> PlanAutomaticManagement(
        string id, TorrentClientInstanceConfig cfg, ITorrentClient client, IEnumerable<TorrentInventoryItem> items)
    {
        if (!MaintenanceRequirements.Enabled(MaintenanceOperation.AutomaticManagement, cfg.Maintenance)) yield break;
        foreach (var item in items)
        {
            if (item.Torrent.AutoManaged == true || TorrentTags.MatchAny(item.Torrent.Tags, cfg.Maintenance.AutomaticManagement.IgnoredTags) != null) continue;
            yield return new MaintenanceAction
            {
                Kind = MaintenanceActionKind.SetAutomaticManagement,
                ClientInstanceId = id,
                TorrentHash = item.Torrent.Hash,
                TorrentName = item.Torrent.Name,
                Reason = "Automatic torrent management is enforced by configuration.",
                RequiredCapabilities = ["automaticManagement"],
                BlockedReason = client.Capabilities.AutomaticManagement ? null : "Client does not support automatic management."
            };
        }
    }

    private static IEnumerable<MaintenanceAction> PlanPrivateTags(
        string id, TorrentClientInstanceConfig cfg, ITorrentClient client, IEnumerable<TorrentInventoryItem> items)
    {
        var tag = MaintenanceConfigValidation.NormalizeSingleTag(cfg.Maintenance.AutomaticManagement.PrivateTag);
        if (tag == null || TorrentInfo.IsReservedAutomationTag(tag)) yield break;
        foreach (var item in items.Where(i => i.Torrent.IsPrivate == true && !TorrentTags.Has(i.Torrent.Tags, tag)))
            yield return TagAction(id, item, tag, "Torrent is private.", client.Capabilities.PrivateState && client.Capabilities.Tags ? null : "Client cannot inspect private state or apply tags.");
    }

    private IEnumerable<MaintenanceAction> PlanTrackerErrorTags(
        string id, TorrentClientInstanceConfig cfg, ITorrentClient client, IEnumerable<TorrentInventoryItem> items)
    {
        var tag = MaintenanceConfigValidation.NormalizeSingleTag(cfg.Maintenance.AutomaticManagement.TrackerErrorTag);
        if (tag == null || TorrentInfo.IsReservedAutomationTag(tag)) yield break;
        foreach (var item in items.Where(i => !TorrentTags.Has(i.Torrent.Tags, tag) && OnlyTrackerIssues(i.Trackers)))
            yield return TagAction(id, item, tag, "No tracker currently reports a healthy state.", client.Capabilities.Tags ? null : "Client does not support tags.");
        if (cfg.Maintenance.AutomaticManagement.RemoveClearedTrackerErrorTag)
            foreach (var item in items.Where(i => MaintenanceRecovery.HealthyTracker(i.Trackers)))
            {
                if (OwnedTag(id, item.Torrent, tag) is not { } ownedTag) continue;
                yield return TagAction(id, item, ownedTag, "Tracker recovered; remove Torrentarr-owned issue tag.",
                    client.Capabilities.Tags ? null : "Client does not support tags.", removing: true);
            }
    }

    private static bool OnlyTrackerIssues(IEnumerable<TorrentTracker> trackers)
    {
        var hasError = false;
        foreach (var tracker in trackers)
        {
            if (tracker.Tier < 0 || tracker.Status == 0) continue;
            if (!TorrentTracker.IsFailureStatus(tracker.Status)
                && (tracker.Status != 2 || string.IsNullOrWhiteSpace(tracker.Msg)))
                return false;
            hasError = true;
        }
        return hasError;
    }

    private static MaintenanceAction TagAction(string id, TorrentInventoryItem item, string tag, string reason, string? blocked,
        bool removing = false, string? path = null) => new()
        {
            Kind = removing ? MaintenanceActionKind.RemoveTag : MaintenanceActionKind.AddTag,
            Path = path,
            ClientInstanceId = id,
            TorrentHash = item.Torrent.Hash,
            TorrentName = item.Torrent.Name,
            Reason = reason,
            Arguments = new() { ["tag"] = tag },
            RequiredCapabilities = ["tags"],
            BlockedReason = TorrentInfo.IsReservedAutomationTag(tag) ? "Reserved tag cannot be changed by maintenance." : blocked
        };

    private static Dictionary<string, string> DuplicateArguments(TorrentInfo survivor) => new()
    {
        ["survivorClient"] = survivor.ClientInstanceId,
        ["survivorHash"] = survivor.Hash,
        ["survivorAddedOn"] = survivor.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["survivorEndpoint"] = survivor.EndpointBinding!,
        ["survivorCategory"] = survivor.Category,
        ["survivorSavePath"] = survivor.SavePath,
        ["survivorContentPath"] = survivor.ContentPath
    };

    private static TorrentInventoryItem? FindDuplicateSurvivor(TorrentInventory inventory, MaintenanceAction action)
    {
        var matching = inventory.Torrents.Where(item => DuplicateArguments(item.Torrent)
            .All(field => action.Arguments.GetValueOrDefault(field.Key) == field.Value)).Take(2).ToArray();
        return matching.Length == 1 ? matching[0] : null;
    }

    private const string DuplicateInspectionDeferredReason = "Duplicate inspection is bounded; continue with the next batch.";

    private async Task<IEnumerable<MaintenanceAction>> PlanDuplicatesAsync(TorrentarrConfig effective, string id,
        IEnumerable<TorrentInventoryItem> inspectable, TorrentInventory inventory, ISeedingService seeding, int maxActions, CancellationToken ct,
        MaintenanceOperationResult? result = null, Dictionary<string, (string? Original, string Position)>? cursors = null)
    {
        var actions = new List<MaintenanceAction>();
        if (maxActions <= 0)
        {
            if (result != null) { result.Uninspectable += result.Examined; result.Examined = 0; result.Reason = "Duplicate inspection is disabled by the zero action budget."; }
            return actions;
        }
        if (!inventory.IsComplete)
        {
            if (result != null) { result.Uninspectable += Math.Max(1, result.Examined); result.Examined = 0; result.Reason = "Global native inventory is incomplete; duplicate records cannot be verified."; }
            return actions;
        }
        const MaintenanceOperation operation = MaintenanceOperation.DuplicateTorrentCleanup;
        static (long Size, int Files, int Shape) Shape(TorrentInventoryItem item)
        {
            var hash = new HashCode();
            foreach (var file in item.Files.OrderBy(file => file.File.Index)) hash.Add(file.File.Size);
            return (item.Torrent.ObservedTotalSize.GetValueOrDefault(), item.Files.Count, hash.ToHashCode());
        }
        // A strict total order prevents separate client runs from choosing opposite
        // survivors. Uncertain/private registrations are preferentially retained.
        static int Compare(TorrentInventoryItem a, TorrentInventoryItem b)
        {
            var left = a.Torrent; var right = b.Torrent;
            var order = (left.IsPrivate == false).CompareTo(right.IsPrivate == false);
            if (order != 0) return order;
            order = left.AddedOn.CompareTo(right.AddedOn);
            if (order != 0) return order;
            order = StringComparer.Ordinal.Compare(left.EndpointBinding, right.EndpointBinding);
            return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(left.Hash, right.Hash);
        }
        var groups = inventory.Torrents.Where(item => DuplicateTorrentPolicy.IsSurvivorCandidate(item)
            && effective.GetTorrentClient(item.Torrent.ClientInstanceId) is { Disabled: false } cfg
            && IsInScope(item.Torrent, cfg, effective, operation) && IsOperationScope(item.Torrent, cfg.Maintenance, operation))
            .GroupBy(Shape).ToDictionary(group => group.Key, group => group.Order(Comparer<TorrentInventoryItem>.Create(Compare)).ToArray());
        static string CursorIdentity(TorrentInventoryItem item) => item.Torrent.EndpointBinding + "|" + item.Torrent.Hash.ToUpperInvariant()
            + "|" + item.Torrent.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var cursorKey = MaintenancePersistence.Key(id, "", $"cursor:{operation}");
        var previous = "";
        string? original = null;
        var cursorWasUnreadable = false;
        if (cursors != null)
        {
            using var scope = _scopes.CreateScope();
            try { previous = MaintenancePersistence.ReadInspectionCursor(scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(), cursorKey, out original); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                // This cursor is only an advisory fairness hint; retain its raw value
                // for the normal preview acceptance CAS, but restart the sweep.
                previous = "";
                cursorWasUnreadable = true;
            }
        }
        using var importScope = _scopes.CreateScope();
        var importDb = importScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var inspected = 0;
        var candidateItems = inspectable.Where(DuplicateTorrentPolicy.IsRemovalCandidate).OrderBy(CursorIdentity, StringComparer.Ordinal);
        foreach (var candidate in candidateItems)
        {
            ct.ThrowIfCancellationRequested();
            if (!groups.TryGetValue(Shape(candidate), out var peers)) continue;
            var target = candidate.Torrent;
            var candidateKey = CursorIdentity(candidate);
            RemovalDecision? decision = null;
            bool? importConfirmed = null;
            bool uninspectable = false, planned = false;
            foreach (var survivor in peers.Where(peer => Compare(peer, candidate) < 0).OrderBy(CursorIdentity, StringComparer.Ordinal))
            {
                if (survivor.Torrent.EndpointBinding == target.EndpointBinding
                    && survivor.Torrent.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase)) continue;
                var position = candidateKey + "/" + CursorIdentity(survivor);
                if (StringComparer.Ordinal.Compare(position, previous) <= 0) continue;
                if (actions.Count >= maxActions || cursors != null && (inspected >= 16
                    || inspected > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(30)))
                {
                    if (result != null) { result.Reason = DuplicateInspectionDeferredReason; if (uninspectable && !planned) { result.Uninspectable++; result.Examined = Math.Max(0, result.Examined - 1); } }
                    return actions;
                }
                inspected++;
                if (cursors != null) cursors[cursorKey] = (original, position);
                if (!seeding.HnrAllowsDelete(target, candidate.Trackers)) break;
                decision ??= await seeding.EvaluateRemovalAsync(target, RetirementGuard.Intent(effective, target), ct);
                if (decision is not { Allowed: true, RegistrationLossRetirement: false }) break;
                importConfirmed ??= await SafeDeletionService.DuplicateImportStatusAllowsRemovalAsync(importDb, effective, target, ct);
                if (importConfirmed != true)
                {
                    uninspectable = true;
                    if (result != null) result.Reason ??= "Required Arr import status is not yet confirmed for a possible duplicate.";
                    break;
                }
                if (DuplicateTorrentPolicy.PublicTrackerMerge(effective, candidate, survivor) == null) continue;
                if (_registry.GetClient(survivor.Torrent.ClientInstanceId) is not { } retainedClient
                    || !await DuplicateTorrentPolicy.NativeRetentionKnownAsync(retainedClient, survivor.Torrent, ct)) { uninspectable = true; continue; }
                var inspection = await DuplicateTorrentPayload.InspectPairAsync(effective, _registry, candidate, survivor, ct);
                if (inspection.Witness == null) { uninspectable |= inspection.Unavailable; continue; }
                planned = true;
                actions.Add(new MaintenanceAction
                {
                    Kind = MaintenanceActionKind.RemoveDuplicateEntry,
                    ClientInstanceId = id,
                    TorrentHash = target.Hash,
                    TorrentName = target.Name,
                    Destructive = true,
                    Bytes = 0,
                    Reason = "Verified duplicate native payload; remove only the redundant torrent record and preserve all files.",
                    Arguments = DuplicateArguments(survivor.Torrent)
                });
                break;
            }
            if (result != null && uninspectable && !planned)
            {
                result.Uninspectable++;
                result.Examined = Math.Max(0, result.Examined - 1);
                result.Reason ??= "Some plausible duplicate pairs lack compatible native piece, local file or retention evidence.";
            }
        }
        // A complete tail starts a fresh sweep; skipped/changed candidates can be inspected again.
        if (cursors != null && (cursorWasUnreadable || previous.Length > 0 || inspected > 0)) cursors[cursorKey] = (original, "");
        return actions;
    }

    private static IEnumerable<MaintenanceAction> PlanRepair(
        string id, TorrentClientInstanceConfig cfg, ITorrentClient client, IEnumerable<TorrentInventoryItem> items)
    {
        foreach (var item in items.Where(i => (i.Torrent.IsStopped || i.Torrent.State.Contains("paused", StringComparison.OrdinalIgnoreCase))
                     && (i.Torrent.Progress >= 1 ? cfg.Maintenance.Repair.ResumeCompleted : cfg.Maintenance.Repair.RecheckIncomplete))
                     .OrderBy(i => i.Torrent.Size).Take(cfg.Maintenance.Repair.MaxPerRun))
            yield return new MaintenanceAction
            {
                Kind = item.Torrent.Progress >= 1 ? MaintenanceActionKind.Resume : MaintenanceActionKind.Recheck,
                ClientInstanceId = id,
                TorrentHash = item.Torrent.Hash,
                TorrentName = item.Torrent.Name,
                Reason = item.Torrent.Progress >= 1 ? "Paused torrent is complete." : "Paused torrent requires a data recheck.",
                RequiredCapabilities = item.Torrent.Progress >= 1 ? [] : ["recheck"],
                BlockedReason = item.Torrent.Progress < 1 && !client.Capabilities.Recheck ? "Client does not support recheck." : null
            };
    }

    private bool OwnsTag(string id, TorrentInfo torrent, string tag)
    {
        using var scope = _scopes.CreateScope();
        var ownership = MaintenancePersistence.Read<TagAssignmentReceipt>(scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(),
            MaintenancePersistence.Key(id, torrent.Hash, "tag:" + tag.ToUpperInvariant()));
        return ownership.Matches(torrent.AddedOn, torrent.EndpointBinding, tag);
    }

    internal static bool IsOperationScope(TorrentInfo torrent, MaintenanceConfig cfg, MaintenanceOperation operation)
    {
        var policy = MaintenancePolicies.Get(cfg, operation);
        return policy == null || ((policy.IncludedCategories.Count == 0 || policy.IncludedCategories.Contains(torrent.Category, StringComparer.Ordinal))
            && !policy.ExcludedCategories.Contains(torrent.Category, StringComparer.Ordinal)
            && TorrentTags.MatchAny(torrent.Tags, policy.ExcludedTags) == null);
    }

    private bool IsInScope(TorrentInfo torrent, TorrentClientInstanceConfig cfg, TorrentarrConfig? effective = null, MaintenanceOperation? operation = null)
    {
        if (torrent.AddedOn <= 0 || torrent.AddedOn > DateTimeOffset.UtcNow.ToUnixTimeSeconds() || DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn)
            < TimeSpan.FromSeconds(Math.Max(cfg.Maintenance.MinimumTorrentAgeMinutes * 60L, (effective ?? _config).Settings.IgnoreTorrentsYoungerThan))) return false;
        return IsCategoryAndTagInScope(torrent, cfg, effective ?? _config, operation);
    }

    internal static bool IsCategoryAndTagInScope(TorrentInfo torrent, TorrentClientInstanceConfig cfg, TorrentarrConfig config, MaintenanceOperation? operation = null)
    {
        if (ConfigValidationHelper.IsConflictingSpecialCategory(config, torrent.Category)) return false;
        if (cfg.Maintenance.ExcludedCategories.Contains(torrent.Category, StringComparer.Ordinal)) return false;
        if (torrent.IsAutomationExcluded() || TorrentTags.MatchAny(torrent.Tags, cfg.Maintenance.ExcludedTags) != null) return false;
        var scope = operation.HasValue ? MaintenancePolicies.Get(cfg.Maintenance, operation.Value)?.Scope : null;
        return (scope is null or "inherit" ? cfg.Maintenance.Scope : scope).ToLowerInvariant() switch
        {
            "all" => true,
            "explicit" => cfg.Maintenance.ExplicitCategories.Contains(torrent.Category, StringComparer.Ordinal),
            _ => IsManagedMaintenanceCategory(torrent, cfg, config)
        };
    }

    private static bool IsManagedMaintenanceCategory(TorrentInfo torrent, TorrentClientInstanceConfig cfg, TorrentarrConfig config)
    {
        if (cfg.Disabled || !ReferenceEquals(config.GetTorrentClient(torrent.ClientInstanceId), cfg)) return false;
        var owner = CategoryRoutingHelper.ResolveProcessingCategory(config, torrent.Category, torrent.ClientInstanceId);
        return owner != null
            && !CategoryPathHelper.MatchesSpecialCategory(owner, config.Settings.FailedCategory)
            && !CategoryPathHelper.MatchesSpecialCategory(owner, config.Settings.RecheckCategory);
    }

    private string? OwnedTag(string id, TorrentInfo torrent, string tag)
    {
        // Registered removals include the logical tag's aliases. Never remove a manual alias.
        var candidates = TorrentTags.Split(torrent.Tags).Where(candidate => TorrentTags.Equivalent(candidate, tag)).ToArray();
        return candidates.All(candidate => OwnsTag(id, torrent, candidate)) ? candidates.FirstOrDefault() : null;
    }

    private string Fingerprint()
    {
        var selected = _config.GetAllTorrentClients().Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(id => id, id =>
            {
                var token = Newtonsoft.Json.Linq.JObject.FromObject(
                    _config.GetTorrentClient(id) ?? new TorrentClientInstanceConfig());
                (token[nameof(TorrentClientInstanceConfig.Maintenance)] as Newtonsoft.Json.Linq.JObject)?.Remove(nameof(MaintenanceConfig.Armed));
                return token;
            });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { ProtectionVersion = 2, Clients = selected, Arr = _config.ArrInstances, Trackers = _config.Trackers }))));
    }

    private MaintenanceRunSummary? LastHistoryRun()
    {
        try { return _history.Last(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Unable to read the latest maintenance history run"); return null; }
    }

    internal static void WriteHistory(string path, MaintenanceRunSummary run, long rotationBytes = 5 * 1024 * 1024)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        long length;
        using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        {
            // An interrupted append may leave an unterminated record. Do not join the next run to it.
            var needsSeparator = stream.Length > 0 && stream.Seek(-1, SeekOrigin.End) >= 0 && stream.ReadByte() != '\n';
            using var writer = new StreamWriter(stream, leaveOpen: true);
            if (needsSeparator) writer.WriteLine();
            writer.WriteLine(JsonConvert.SerializeObject(run));
            writer.Flush();
            stream.Flush(flushToDisk: true);
            length = stream.Length;
        }
        if (length > rotationBytes)
            ConfigMutationGuard.WriteAtomic(path, string.Join(Environment.NewLine, File.ReadLines(path).TakeLast(500)) + Environment.NewLine);
    }

    internal static List<MaintenanceRunSummary> ReadHistory(string path, ILogger logger)
    {
        var history = new List<MaintenanceRunSummary>();
        IEnumerable<string> lines;
        try { lines = File.ReadLines(path); }
        catch (FileNotFoundException) { return history; }
        catch (DirectoryNotFoundException) { return history; }
        var malformed = 0;
        foreach (var line in lines.TakeLast(500))
        {
            try
            {
                if (JsonConvert.DeserializeObject<MaintenanceRunSummary>(line) is { } item) history.Add(item);
                else malformed++;
            }
            catch (JsonException) { malformed++; }
        }
        if (malformed > 0)
            logger.LogWarning("Skipped {Count} unreadable maintenance history records", malformed);
        return history;
    }

    internal static async Task ObservePreviewIssuesAsync(MaintenancePlan preview, IServiceProvider services, CancellationToken ct,
        IReadOnlySet<string>? inspectedClients = null, DateTime? verificationStarted = null, TorrentInventory? inventory = null,
        ITorrentClientRegistry? registry = null, IReadOnlyDictionary<string, RecyclePreviewEvidence>? recycleProofs = null, Func<bool>? operationCurrent = null)
    {
        ct.ThrowIfCancellationRequested();
        if (preview.IsDraft || operationCurrent?.Invoke() == false || services.GetService<IOperationalIssueReporter>() is not { } issues) return;
        try
        {
            var selection = string.Join(",", preview.Operations.Order());
            var db = verificationStarted.HasValue ? services.GetService<TorrentarrDbContext>() : null;
            var config = services.GetService<TorrentarrConfig>();
            SharedStorageGuard.Collision[] shared = [];
            if (verificationStarted is { } started && db != null && config != null && inventory is { OwnershipRequested: true }
                && services.GetService<IPathMappingService>() is { } mappings)
            {
                try { shared = await SharedStorageGuard.ObserveAsync(db, inventory, config, mappings, issues, started, ct, registry); }
                catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
                { /* Preserve independent diagnostics when the shared observation cannot be verified. */ }
            }
            foreach (var diagnostic in preview.Diagnostics.Where(d => d.Code != HardlinkPreviewIssues.DiagnosticCode))
            {
                if (operationCurrent?.Invoke() == false) return;
                if (diagnostic.Code == RecyclePreviewEvidence.CodeSuffix && recycleProofs?.ContainsKey(diagnostic.ClientInstanceId) == true) continue;
                var evidence = new IssueEvidence(Operations: diagnostic.Operations.Select(op => op.ToString()).ToArray(),
                    AffectedFiles: diagnostic.AffectedFiles, AffectedTorrents: diagnostic.AffectedTorrents, Files: diagnostic.Examples.ToArray());
                if (diagnostic.Code == "native-file-layout-unknown" && verificationStarted is { } observed && db != null && config != null && shared.Length > 0)
                {
                    try
                    {
                        if (await SharedStorageGuard.IsNativeLayoutRepresentedAsync(db, config, diagnostic.ClientInstanceId, evidence, shared, observed, ct))
                            continue;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
                    { /* Unknown or unavailable presentation proof must not suppress a diagnostic. */ }
                }
                await issues.ReportAsync(new("maintenance.preview." + diagnostic.Code, "automation", diagnostic.Message,
                    diagnostic.Message,
                    DiagnosticText.Safe(diagnostic.Remediation), ClientInstance: diagnostic.ClientInstanceId,
                    SubjectType: "preview", SubjectId: selection, Severity: diagnostic.Severity, Target: "maintenance", Evidence: evidence), ct);
            }
            // The critical-error path reports diagnostics but never inspected a client.
            if (verificationStarted is not { } timestamp || db == null) return;
            await HardlinkPreviewIssues.ObserveAsync(preview, db, issues, timestamp, inventory, registry, ct, operationCurrent);
            if (operationCurrent?.Invoke() == false) return;
            if (recycleProofs != null)
                await RecyclePreviewEvidence.ObserveAsync(db, issues, preview, recycleProofs, timestamp, ct, operationCurrent);
            if (operationCurrent?.Invoke() == false) return;
            var clients = preview.OperationResults.Select(r => r.ClientInstanceId).Concat(inspectedClients?.AsEnumerable() ?? [])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // SQLite NOCASE is ASCII-only; filter active, pre-verification evidence using real client identity semantics.
            var previous = await db.OperationalIssues.AsNoTracking().Where(i => i.SubjectType == "preview"
                && i.ResolvedAt == null && i.LastObserved < timestamp).ToListAsync(ct);
            foreach (var aliases in GroupPreviewIssues(previous.Where(i => clients.Contains(i.ClientInstance))))
            {
                if (operationCurrent?.Invoke() == false) return;
                var old = aliases[0];
                if (old.Code == HardlinkPreviewIssues.IssueCode || old.Code == RecyclePreviewEvidence.Code) continue; // Recovery requires exact inspected targets.
                if (old.Code is "maintenance.preview.client-unavailable" or "maintenance.preview.torrent-list-failed")
                {
                    if (inspectedClients?.Contains(old.ClientInstance, StringComparer.OrdinalIgnoreCase) == true
                        && !preview.Diagnostics.Any(d => d.ClientInstanceId.Equals(old.ClientInstance, StringComparison.OrdinalIgnoreCase)
                            && d.Code is "client-unavailable" or "torrent-list-failed"))
                        await issues.ResolveVerifiedAsync(new(old.Code, old.Category, old.Title, old.Impact, old.Remediation, old.ArrInstance, old.ClientInstance, old.SubjectType, old.SubjectId, old.Severity, old.Target),
                            timestamp, "Verified by maintenance preview", ct);
                    continue;
                }
                var names = old.SubjectId.Split(',');
                var prerequisite = old.Code is "maintenance.preview.orphan-prerequisite" or "maintenance.preview.operation-prerequisite";
                if (!names.All(name => Enum.TryParse<MaintenanceOperation>(name, out var op)
                    && (!prerequisite || Enum.IsDefined(op) && name == op.ToString()))) continue;
                var operations = names.Select(Enum.Parse<MaintenanceOperation>).ToArray();
                if (prerequisite
                    ? aliases.Any(alias => !CanResolvePrerequisitePreviewIssue(alias, preview, operations))
                    : !operations.All(preview.Operations.Contains)) continue;
                if (old.Code == "maintenance.preview.native-file-layout-unknown" && config != null && shared.Length > 0)
                {
                    var allRepresented = true;
                    foreach (var alias in aliases)
                        allRepresented &= await SharedStorageGuard.ConsolidateNativeLayoutAsync(db, config, alias, shared, timestamp, ct);
                    if (allRepresented) continue;
                }
                if (old.Code == "maintenance.preview.native-file-layout-unknown" && (inventory == null
                    || aliases.Any(alias => !OperationalIssueMonitor.CanVerifyNativeLayout(alias, inventory)))) continue;
                if (old.Code == "maintenance.preview.missing-file" && (inventory == null
                    || aliases.Any(alias => !OperationalIssueMonitor.CanVerifyMissingFiles(alias, inventory)))) continue;
                if (prerequisite || CanResolvePreviewIssue(old.Code, old.ClientInstance, preview, operations))
                {
                    var report = new OperationalIssueReport(old.Code, old.Category, old.Title, old.Impact, old.Remediation,
                        old.ArrInstance, old.ClientInstance, old.SubjectType, old.SubjectId, old.Severity, old.Target);
                    await issues.ResolveVerifiedAsync(report, timestamp, "Verified by maintenance preview", ct);
                }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* Diagnostics persistence must not change preview results. */ }
    }

    // ResolveVerifiedAsync resolves every historical client alias for the same issue identity.
    // Verify their evidence together before asking the reporter to clear that logical issue.
    internal static IEnumerable<OperationalIssue[]> GroupPreviewIssues(IEnumerable<OperationalIssue> previous) =>
        previous.GroupBy(i => i.ClientInstance, StringComparer.OrdinalIgnoreCase)
            .SelectMany(client => client.GroupBy(i => i.ArrInstance, StringComparer.OrdinalIgnoreCase))
            .SelectMany(arr => arr.GroupBy(i => (i.Code, i.SubjectType, i.SubjectId)))
            .Select(group => group.ToArray());

    private static bool CanResolvePrerequisitePreviewIssue(OperationalIssue issue, MaintenancePlan preview,
        MaintenanceOperation[] subjectOperations)
    {
        if (!issue.TryReadVerificationEvidence(out var evidence)) return false;
        var operations = subjectOperations;
        if (evidence?.Operations is { } names)
        {
            // SubjectId records the entire preview selection, not necessarily every affected operation.
            if (names.Length == 0 || !names.All(name => subjectOperations.Any(op => name == op.ToString()))) return false;
            operations = names.Select(Enum.Parse<MaintenanceOperation>).Distinct().ToArray();
            if (issue.Code == "maintenance.preview.orphan-prerequisite" && operations.Any(op => op != MaintenanceOperation.OrphanScan))
                return false;
        }
        if (issue.Code == "maintenance.preview.operation-prerequisite" && !operations.All(op => preview.OperationResults.Any(r => r.Operation == op
            && ClientIdentityQuery.Matches(r.ClientInstanceId, issue.ClientInstance)))) return false;
        return operations.All(preview.Operations.Contains) && CanResolvePreviewIssue(issue.Code, issue.ClientInstance, preview, operations);
    }

    internal static bool CanResolvePreviewIssue(string code, string client, MaintenancePlan preview, IReadOnlyCollection<MaintenanceOperation>? operations = null)
    {
        if (preview.CriticalErrors.Count > 0 || preview.Diagnostics.Any(d => "maintenance.preview." + d.Code == code
            && ClientIdentityQuery.Matches(d.ClientInstanceId, client)))
            return false;
        var results = preview.OperationResults.Where(r => ClientIdentityQuery.Matches(r.ClientInstanceId, client)
            && (operations == null || operations.Contains(r.Operation))).ToList();
        if (code == "maintenance.preview.orphan-prerequisite")
        {
            var scans = results.Where(r => r.Operation == MaintenanceOperation.OrphanScan).ToArray();
            return scans.Length > 0 && scans.All(r => (r.State is "ready" or "partial") && r.Uninspectable == 0 && r.BlockedActions == 0
                && r.Reason is not (OrphanScanSkippedReason or OrphanScanIncompleteSweepReason));
        }
        if (results.Any(r => r.Operation == MaintenanceOperation.OrphanScan && r.Reason == OrphanScanSkippedReason
            || r.Operation == MaintenanceOperation.RecycleRetention && r.Reason == RecycleInspectionDeferredReason)) return false;
        if (code == "maintenance.preview.operation-prerequisite")
            return results.Count != 0 && results.All(r => r.Uninspectable == 0 && r.BlockedActions == 0
                && (r.State == "ready" || r.Operation == MaintenanceOperation.OrphanScan && r.Reason == OrphanScanDeferredReason && r.State == "partial")
                && (r.Operation != MaintenanceOperation.OrphanScan || r.Reason != OrphanScanIncompleteSweepReason));
        if (code == "maintenance.preview.missing-file")
            return results.Count > 0 && results.All(r => r.State == "ready"
                || ((r.State is "partial" or "blocked") && r.Uninspectable == 0 && r.BlockedActions > 0));
        return results.Count > 0 && results.All(r => r.State == "ready");
    }
}

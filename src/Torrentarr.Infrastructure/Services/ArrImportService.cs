using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

public partial class ArrImportService : IArrImportService
{
    private readonly ILogger<ArrImportService> _logger;
    private readonly TorrentarrConfig _config;
    private readonly ITorrentClientRegistry _qbitManager;
    private readonly TorrentarrDbContext _dbContext;
    private readonly IOperationalIssueReporter? _issues;
    private readonly SharedFileFilterService? _sharedFilters;
    private readonly ISeedingService? _seedingService;
    private readonly TimeProvider _rescueClock;
    private readonly bool _mediaScanRequired;

    public ArrImportService(
        ILogger<ArrImportService> logger,
        TorrentarrConfig config,
        ITorrentClientRegistry qbitManager,
        TorrentarrDbContext dbContext,
        IOperationalIssueReporter? issues = null, SharedFileFilterService? sharedFilters = null, TimeProvider? clock = null,
        ISeedingService? seedingService = null, IMediaValidationService? mediaValidation = null)
    {
        _logger = logger;
        _issues = issues;
        _sharedFilters = sharedFilters;
        _seedingService = seedingService;
        _mediaScanRequired = mediaValidation != null;
        _rescueClock = clock ?? TimeProvider.System;
        _config = config;
        _qbitManager = qbitManager;
        _dbContext = dbContext;
    }

    private OperationalIssueReport ImportIssue(string operation, string category, TorrentInfo torrent) => new(
        "import." + operation, "automation", "Arr " + operation + " could not complete",
        "Import or replacement progress could not be confirmed; dependent work is held back.",
        "Check Arr connectivity, its queue, category routing and application logs.",
        ArrInstance: CategoryRoutingHelper.FindArrForProcessingCategory(_config, category) ?? "",
        ClientInstance: torrent.ClientInstanceId, SubjectType: "torrent", SubjectId: torrent.Hash.ToUpperInvariant(), Target: "logs");

    private async Task ResolveImportIssueAsync(OperationalIssueReport issue, TorrentInfo torrent, DateTime started, string resolution, CancellationToken ct)
    {
        if (_issues == null || !_config.IsOperationCurrent() || string.IsNullOrWhiteSpace(issue.ClientInstance)) return;
        await _issues.ResolveVerifiedAsync(issue, started, resolution, ct);
        // Older reports omitted the client. A current sibling cannot resolve that unknown scope.
        if (torrent.AddedOn is <= 0 or > 253402300799 || !_config.ArrInstances.TryGetValue(issue.ArrInstance, out var arr)
            || !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, torrent)) return;
        var added = DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn).UtcDateTime;
        try
        {
            if (!await _dbContext.OperationalIssues.AsNoTracking().AnyAsync(row => row.Code == issue.Code
                    && row.ArrInstance == issue.ArrInstance && row.ClientInstance == "" && row.SubjectType == issue.SubjectType
                    && row.SubjectId == issue.SubjectId && row.ResolvedAt == null && row.LastObserved >= added && row.LastObserved < started, ct))
                return;
            using var legacyCheck = _config.BeginCycle(ct, TimeSpan.FromSeconds(2));
            if (await RescueTorrentUnchangedAsync(torrent, legacyCheck.Token, requireComplete: false)
                && !legacyCheck.IsCancellationRequested && _config.IsOperationCurrent())
                await _issues.ResolveVerifiedAsync(issue with { ClientInstance = "" }, started, resolution, legacyCheck.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug("Legacy unscoped import issue remains held; current client scope could not be verified: {Error}", DiagnosticText.Error(ex));
        }
    }

    private async Task ObserveAsync(string operation, string category, TorrentInfo torrent, DateTime started, bool success, CancellationToken ct, string? evidence = null, Exception? error = null, DateTimeOffset? automaticRecheckEligibleAt = null)
    {
        if (_issues == null) return;
        var issue = ImportIssue(operation, category, torrent);
        if (!success)
        {
            var diagnosis = error != null ? DatabaseFailureDiagnostics.FromException(error, "Arr", operation)
                : FailureObservation.Current ?? FailureDiagnostics.Create("Arr", operation, "unknown");
            issue = issue.WithFailure(diagnosis);
            if (diagnosis.Cause == "database-busy" && diagnosis.Dependency == "SQLite")
                issue = issue with
                {
                    Title = $"Database contention deferred import {operation}",
                    Remediation = "Allow the database operation to retry; check for overlapping writes if contention persists. Existing import evidence is preserved."
                };
        }
        if (!success && automaticRecheckEligibleAt.HasValue)
            issue = issue with { Evidence = (issue.Evidence ?? new IssueEvidence()) with { AutomaticRecheckEligibleAt = automaticRecheckEligibleAt } };
        if (success) await ResolveImportIssueAsync(issue, torrent, started, "Verified recovery", ct);
        else await _issues.ReportAsync(issue.WithEvidence($"Operation={operation}; category={category}; torrent={torrent.Hash}; {evidence ?? "Arr operation returned false without additional response details."}"), ct);
    }

    public async Task<ImportResult> TriggerImportAsync(
        string hash, string contentPath, string category, CancellationToken cancellationToken = default)
    {
        using var failureObservation = FailureObservation.Begin();
        var arr = _config.ArrInstances.Values.FirstOrDefault(instance => instance.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
        if (arr == null) return new() { Message = $"No Arr instance configured for category {category}" };
        if (arr.Type.ToLowerInvariant() is not ("radarr" or "sonarr" or "lidarr" or "readarr"))
            return new() { Message = $"Unknown Arr type: {arr.Type}" };
        // Legacy callers must resolve the same explicit client identity as the processor.
        var torrent = await TorrentClientLookup.FindAsync(_qbitManager, hash, null, _logger, cancellationToken);
        if (torrent == null || !ImportPathEquals(torrent.ContentPath, contentPath))
            return new() { Message = "Import requires one uniquely owned torrent and its current content path." };
        return await TriggerImportAsync(torrent, arr.Category, cancellationToken);
    }

    public Task<bool> IsImportedAsync(TorrentInfo torrent, string category, DateTimeOffset historySince,
        CancellationToken cancellationToken = default)
        => IsImportedCoreAsync(torrent, category, historySince, cancellationToken);

    internal async Task<(bool Imported, bool SourceHeld)> ReadImportStatusAsync(TorrentInfo torrent, string category,
        DateTimeOffset historySince, CancellationToken ct)
    {
        var held = false;
        var imported = await IsImportedCoreAsync(torrent, category, historySince, ct, () => held = true);
        return (imported, held);
    }

    private async Task<bool> IsImportedCoreAsync(TorrentInfo torrent, string category, DateTimeOffset historySince,
        CancellationToken cancellationToken, Action? observeSourceHeld = null)
    {
        using var configuration = _config.BeginOperation();
        using var failureObservation = FailureObservation.Begin();
        cancellationToken.ThrowIfCancellationRequested();
        var verificationStartedAt = DateTime.UtcNow;
        var section = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (section == null || !_config.ArrInstances.TryGetValue(section, out var arr)) return false;

        try
        {
            var key = ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-plan");
            if (ImportReceiptScope.HasConflictingLegacyScope(_dbContext, torrent, arr, "import-plan")) return false;
            var previous = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
                .Select(row => row.Data).SingleOrDefaultAsync(cancellationToken);
            var receipt = previous == null ? null : ImportPlanReceipt.Parse(previous);
            if (receipt?.State == "pending") return false;
            var activeSource = receipt != null && SharedStorageGuard.HasActiveImportSource(_dbContext, receipt);
            var replacedEndpoint = receipt != null && QueueReceiptEndpointScope.Known(receipt.ClientEndpointBinding)
                && QueueReceiptEndpointScope.Known(torrent.EndpointBinding) && receipt.ClientEndpointBinding != torrent.EndpointBinding;
            if (receipt != null && (receipt.AddedOn != torrent.AddedOn || replacedEndpoint))
            {
                if (activeSource) return false;
                receipt = null;
            }
            if (receipt == null && arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
                && MaintenancePersistence.ReadRaw(_dbContext, ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-rescue")) is { } rescueData)
            {
                var rescue = ImportRescueReceipt.Parse(rescueData);
                if (rescue.Stage == "pending" || rescue.Stage == "confirmed" && rescue.AddedOn == torrent.AddedOn
                    && rescue.Server == ArrActivityTracking.ServerKey(arr) && rescue.ClientEndpointBinding == torrent.EndpointBinding)
                {
                    var result = await TryRescueImportCoreAsync(torrent, category, allowSubmission: false, allowMissing: false, cancellationToken);
                    if (result == ImportRescueOutcome.ConfirmedSourceHeld) observeSourceHeld?.Invoke();
                    return result is ImportRescueOutcome.Confirmed or ImportRescueOutcome.ConfirmedSourceHeld;
                }
            }
            if (receipt != null && HasHistoricalImportReceiptScope(receipt, torrent, arr))
            {
                // The durable exact Arr confirmation is historical fact; current sources only
                // determine cleanup eligibility or whether truly new media now needs import.
                var held = true;
                if (!activeSource && HasImportReceiptScope(receipt, torrent, section, arr))
                {
                    try
                    {
                        var nativeEvidence = new HashSet<HistoryInventoryEntry>();
                        var (proof, newMedia) = await ReadConfirmedSourceProofAsync(torrent, receipt, cancellationToken, nativeEvidence);
                        if (newMedia) return false;
                        held = proof != ImportPayloadProof.Matches
                            || !await IsImportQueueClearAsync(arr, torrent, cancellationToken, nativeEvidence)
                            || !await MappedImportEvidenceStillClearAsync(_config, _qbitManager,
                                torrent, receipt, cancellationToken, historyInventory: nativeEvidence);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { _logger.LogDebug("Native source clearance deferred for a historically confirmed import: {Reason}", DiagnosticText.Error(ex)); }
                }
                if (!_config.IsOperationCurrent() || !await ImportReceiptIsCurrentAsync(key, previous!, cancellationToken)) return false;
                if (held) observeSourceHeld?.Invoke();
                return true;
            }
            if (activeSource) return false;
            var type = arr.Type.ToLowerInvariant();
            ImportPlanReceipt? replacedLegacy = null;
            if (receipt != null && !HasImportReceiptScope(receipt, torrent, section, arr))
            {
                // A former Arr URI is not proof of this endpoint. Only replace an old confirmed plan
                // after independently confirming the same complete payload and all prior file claims.
                if (receipt.State != "confirmed" || !receipt.NeedsNativePathProof || receipt.Server == ArrActivityTracking.ServerKey(arr)
                    || !TorrentLibraryIdentity.IsBound(torrent) || torrent.Progress != 1 || torrent.ObservedAmountLeft != 0
                    || receipt.ClientEndpointBinding != null && receipt.ClientEndpointBinding != torrent.EndpointBinding
                    || !HasImportReceiptSourceScope(receipt, torrent, section, arr)
                    || receipt.SavePath != torrent.SavePath || receipt.ContentPath != torrent.ContentPath)
                    return false;
                replacedLegacy = receipt;
                receipt = null;
            }
            if (receipt is { State: "confirmed" } && (torrent.EndpointBinding != null
                    && (receipt.ClientEndpointBinding == null || receipt.NeedsNativePathProof)
                || receipt.RequiresConfirmedNativeMigration(torrent) || receipt.LegacyPathRisk(torrent) || receipt.NeedsNativePathProof && EffectiveLegacyPathRisk(torrent, _config.GetTorrentClient(torrent.ClientInstanceId))))
                return torrent.EndpointBinding != null && await TryBindLegacyConfirmedImportAsync(key, previous!, receipt, torrent, arr, historySince,
                    cancellationToken, observeSourceHeld);
            if (receipt?.RequiresConfirmedNativeMigration(torrent) == true) return false;
            if (receipt != null && !string.Equals(receipt.ClientEndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal))
                return false;
            if (receipt == null && (string.IsNullOrWhiteSpace(torrent.ClientInstanceId)
                || torrent.AddedOn is <= 0 or > 253402300799
                || string.IsNullOrWhiteSpace(torrent.ContentPath)))
                return false;
            if (ImportReceiptScope.HasAmbiguousHistoryIncarnation(_dbContext, torrent)) return false;
            var evidence = new Torrentarr.Infrastructure.Database.Models.ArrActivityOperation
            {
                Type = type,
                DownloadId = torrent.Hash,
                SubmittedAt = Math.Max(torrent.AddedOn, historySince.ToUnixTimeSeconds())
            };
            var eventType = ArrActivityCollector.ImportHistoryEventType(type);
            var since = DateTimeOffset.FromUnixTimeSeconds(evidence.SubmittedAt);
            var history = await ArrActivityCollector.ReadAsync(arr,
                $"history/since?date={Uri.EscapeDataString(since.ToString("O"))}&eventType={eventType}", cancellationToken, ArrEvidenceJson.HistoryForDownload(torrent.Hash));
            var historyObservedAt = _rescueClock.GetUtcNow();
            var matching = history.Where(item => ArrActivityCollector.PositiveImport(item, evidence, historyObservedAt)).ToArray();
            var historyInventory = new HashSet<HistoryInventoryEntry>();
            var imported = matching.Length > 0 && await IsImportQueueClearAsync(arr, torrent, cancellationToken, historyInventory);
            await ObserveAsync("history", category, torrent, verificationStartedAt, true, cancellationToken);
            if (!imported) return false;
            if (receipt == null)
            {
                if (!await ConfirmsUnscopedImportAsync(torrent, section, arr, evidence, matching.OfType<JObject>().ToArray(),
                        key, previous, cancellationToken, historyObservedAt, requirePhysical: replacedLegacy != null, replacedLegacy: replacedLegacy,
                        historyInventory: historyInventory))
                    return false;
                if (replacedLegacy != null && _issues != null && _config.IsOperationCurrent())
                    await _issues.ResolveVerifiedAsync(LegacyBindingIssue(section, torrent), verificationStartedAt,
                        "Current client, payload and per-file Arr import history verified.", cancellationToken);
                await ObserveAsync("preflight", category, torrent, verificationStartedAt, true, cancellationToken);
                return true;
            }
            if (receipt.State == "confirmed" && !await MappedImportEvidenceStillClearAsync(_config, _qbitManager, torrent, receipt,
                    cancellationToken, historyInventory: historyInventory)) return false;
            if (await ReadImportPayloadProofAsync(torrent, receipt, cancellationToken, historyInventory: historyInventory,
                    requireNativeSpelling: matching.Any(item => IsPosixImportPath(item["data"]?["droppedPath"]?.Value<string>()))) != ImportPayloadProof.Matches)
                return false;
            if (!_config.IsOperationCurrent()) return false;
            if (receipt.State == "confirmed")
            {
                if (!_config.IsOperationCurrent() || !await ImportReceiptIsCurrentAsync(key, previous!, cancellationToken)) return false;
                await ObserveAsync("preflight", category, torrent, verificationStartedAt, true, cancellationToken);
                return true;
            }

            // A download-level history event cannot clear a partially imported pack.
            var ambiguousPaths = receipt.Files.SelectMany(file => new[] { file.OwnedPath, ClientPathKey(file.Path) }.Distinct())
                .Where(path => path.Length > 0).GroupBy(path => path).Any(group => group.Count() > 1);
            if (ambiguousPaths) return false;
            if (_qbitManager.GetClient(torrent.ClientInstanceId) is not { } nativeClient
                || await ReadHistoryInventoryAsync(nativeClient, torrent, cancellationToken) is not { } inventory) return false;
            VerifiedImportMapping? mapping = null;
            MappedHistoryIndex? mappedHistory = null;
            if (!HasSingleCurrentDirectSource(_config, torrent, receipt, inventory))
            {
                mapping = await ReadVerifiedImportMappingAsync(_config, arr, torrent, cancellationToken);
                mappedHistory = mapping == null ? null : IndexMappedHistoryPaths(_config, torrent, receipt, mapping, inventory);
                if (mappedHistory == null) return false;
            }
            var historyItems = IndexExternalImportHistory(matching.OfType<JObject>());
            foreach (var file in receipt.Files.Where(file => file.State != "confirmed"))
            {
                if (TryConfirmExternalHistory(historyItems, evidence, file, mapping, mappedHistory, historyObservedAt)) continue;
                if (mapping != null) return false;
                mapping = await ReadVerifiedImportMappingAsync(_config, arr, torrent, cancellationToken);
                mappedHistory = mapping == null ? null : IndexMappedHistoryPaths(_config, torrent, receipt, mapping, inventory);
                if (mappedHistory == null || !TryConfirmExternalHistory(historyItems, evidence, file, mapping, mappedHistory, historyObservedAt)) return false;
            }
            // Clearing a sibling queue row does not attribute its history to this receipt.
            if (!await HasUnambiguousImportSourceAsync(torrent, cancellationToken)
                || !await MappedImportEvidenceStillClearAsync(_config, _qbitManager, torrent, receipt, cancellationToken, historyInventory: historyInventory)
                || await ReadImportPayloadProofAsync(torrent, receipt, cancellationToken, historyInventory: historyInventory) != ImportPayloadProof.Matches
                || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), nativeClient))
                return false;
            SetPlanState(receipt);
            if (receipt.State == "confirmed") receipt.NativePathKeys = true;
            if (receipt.State != "confirmed") return false;
            using (ConfigMutationGuard.EnterActionAdmission(cancellationToken))
            {
                if (!ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), nativeClient)
                    || !await StoreImportPlanAsync(key, receipt, previous, cancellationToken, requireUnambiguousHistory: true)) return false;
            }
            await ObserveAsync("preflight", category, torrent, verificationStartedAt, true, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (ConfigurationBusyException ex) when (AutomationInventoryObservation.IsConfigurationDeferral(ex)) { return false; }
        catch (Exception ex)
        {
            await ObserveAsync("history", category, torrent, verificationStartedAt, false, cancellationToken, DiagnosticText.Error(ex), error: ex);
            _logger.LogWarning("Could not verify Arr import history for {Category} and {Hash}", category, torrent.Hash);
            return false;
        }
    }

    private async Task<bool> ConfirmsUnscopedImportAsync(TorrentInfo torrent, string section, ArrInstanceConfig arr,
        Database.Models.ArrActivityOperation evidence, IReadOnlyList<JObject> history, string key, string? previous, CancellationToken ct,
        DateTimeOffset historyObservedAt, bool requirePhysical = false, ImportPlanReceipt? replacedLegacy = null, HashSet<HistoryInventoryEntry>? historyInventory = null)
    {
        // This rebuild can include newly selected media, even when refreshing an earlier
        // confirmed native-only receipt. Never use ambiguous unscoped history for it.
        if (ImportReceiptScope.HasAmbiguousHistoryIncarnation(_dbContext, torrent)) return false;
        var root = QueuePayloadPath(torrent.ContentPath);
        var settings = _config.GetTorrentClient(torrent.ClientInstanceId);
        if (root == null || settings is not { Disabled: false }
            || !NativeClientPath.TryNormalize(torrent.SavePath, out _) || _qbitManager.GetClient(torrent.ClientInstanceId) is not { } client)
            return false;
        var mapper = new PathMappingService();
        var matcher = new FileFilterMatcher(arr.Torrent);
        var filters = _sharedFilters?.Capture(arr.Torrent);
        if (arr.Torrent.SharedFileFilters.Count > 0 && filters?.Available != true) return false;
        if (await ReadHistoryInventoryAsync(client, torrent, ct) is not { } files
            || !ObserveHistoryInventory(historyInventory, files)) return false;

        var receipt = new ImportPlanReceipt
        {
            Hash = torrent.Hash,
            Client = torrent.ClientInstanceId,
            ClientEndpointBinding = torrent.EndpointBinding,
            Instance = section,
            Server = ArrActivityTracking.ServerKey(arr),
            Type = evidence.Type,
            AddedOn = torrent.AddedOn,
            ContentPath = torrent.ContentPath,
            SavePath = torrent.SavePath,
            CheckedAt = _rescueClock.GetUtcNow().ToUnixTimeSeconds(),
            PolicyFingerprint = PreflightPolicyFingerprint(arr, torrent),
            NativePathKeys = true
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, ImportPlanFile>? priorFiles = null;
        if (replacedLegacy != null)
        {
            priorFiles = new(StringComparer.Ordinal);
            foreach (var prior in replacedLegacy.Files)
                if (!priorFiles.TryAdd(prior.OwnedPath, prior)) return false;
        }
        var decisions = new List<(ImportPlanFile File, FileInfo? Info)>();
        var invalidUnconfirmed = new HashSet<ImportPlanFile>();
        var historyItems = IndexExternalImportHistory(history);
        var scan = TorrentContentScan.ReadSettled(_dbContext, torrent, TorrentContentScan.Policy(_config, torrent, arr.Torrent, filters), files);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryImportFilePath(torrent, file.Name, out var name, out var raw)) return false;
            if (!IsSelectedImportMedia(file, name, matcher, evidence.Type, filters)) continue;
            if (QueuePayloadPath(raw) is not { } owned || !owned.StartsWith(root + "/", StringComparison.Ordinal)
                && owned != root || file.Progress != 1 || !seen.Add(owned)) return false;
            var local = settings.Maintenance.PathMappings.Count > 0 ? mapper.Resolve(raw, settings.Maintenance.PathMappings)
                : new PathMappingResult(raw, LocalRoot: torrent.SavePath);
            var definitivelyInvalid = priorFiles?.GetValueOrDefault(owned)?.State != "confirmed"
                && VerifiedMediaVerdict(scan, file, local, mapper) == TorrentContentScan.ImportVerdict.Invalid;
            // Without a local mapping, a remote native source can still prove selection and history.
            // Never downgrade a configured mapping or a mismatched readable local payload.
            var nativeOnly = settings.Maintenance.PathMappings.Count == 0
                && (NativeClientPath.IsWindows(raw) != OperatingSystem.IsWindows() || !File.Exists(raw));
            if (requirePhysical && nativeOnly) return false;
            FileInfo? info = null;
            if (!nativeOnly)
            {
                if (local.LocalPath == null || local.LocalRoot == null || mapper.ValidateLocalPath(local.LocalPath, local.LocalRoot, true) != null)
                    return false;
                var mapped = QueuePayloadPath(local.LocalPath);
                if (mapped != null && mapped != owned && !seen.Add(mapped)) return false;
                info = new FileInfo(local.LocalPath);
                if (!info.Exists || info.Length <= 0 || info.Length != file.Size) return false;
            }
            else if (file.Size <= 0) return false;
            var decision = new ImportPlanFile
            {
                Path = nativeOnly || historyItems.Contains(owned)
                    ? raw : local.LocalPath!,
                OwnedPath = ClientPathKey(raw),
                NativeOwnedPath = raw,
                NativeFileIndex = file.Index,
                ExternalNativeOnly = nativeOnly,
                PayloadStamp = nativeOnly ? ExternalNativeStamp(raw, file)
                    : ImportFingerprint(ClientPathKey(raw), info!.Length, info.LastWriteTimeUtc.Ticks),
                Reason = "Selected media lacks matching external import history."
            };
            if (priorFiles?.TryGetValue(decision.OwnedPath, out var prior) == true)
                decision.HistoryNotBefore = Math.Max(prior.SubmittedAt, prior.HistoryNotBefore);
            receipt.Files.Add(decision);
            decisions.Add((decision, info));
            if (definitivelyInvalid) invalidUnconfirmed.Add(decision);
        }

        VerifiedImportMapping? mapping = null;
        MappedHistoryIndex? mappedHistory = null;
        var mappingChecked = files.Count > 1;
        if (mappingChecked)
        {
            mapping = await ReadVerifiedImportMappingAsync(_config, arr, torrent, ct);
            mappedHistory = mapping == null ? null : IndexMappedHistoryPaths(_config, torrent, receipt, mapping, files);
            if (mappedHistory == null) return false;
        }
        foreach (var (decision, info) in decisions)
        {
            if (!TryConfirmExternalHistory(historyItems, evidence, decision, mapping, mappedHistory, historyObservedAt))
            {
                if (!mappingChecked)
                {
                    mapping = await ReadVerifiedImportMappingAsync(_config, arr, torrent, ct);
                    mappedHistory = mapping == null ? null : IndexMappedHistoryPaths(_config, torrent, receipt, mapping, files);
                    mappingChecked = true;
                }
                if (mappedHistory == null || !TryConfirmExternalHistory(historyItems, evidence, decision, mapping, mappedHistory, historyObservedAt))
                {
                    // A current media rejection cannot erase a genuine earlier import, including
                    // one performed directly by Arr. Only omit an invalid unsubmitted selection
                    // when the complete history has no candidate for any verified native alias.
                    if (invalidUnconfirmed.Contains(decision) && mappedHistory != null
                        && mappedHistory.Aliases.TryGetValue(decision.OwnedPath, out var aliases)
                        && !ExternalHistoryAt(historyItems, decision, aliases).Any()
                        && history.All(item => item["data"] is JObject data && data["droppedPath"] is JValue { Type: JTokenType.String, Value: string path }
                            && QueuePayloadPath(path) is { } dropped && mappedHistory.CanonicalOwners.TryGetValue(NormalizeQueueAlias(dropped), out var source)
                            && source != null && source != decision.OwnedPath))
                        receipt.Files.Remove(decision);
                    continue;
                }
            }
            if (priorFiles?.Remove(decision.OwnedPath, out var prior) == true
                && (decision.PayloadStamp != prior.PayloadStamp || !prior.MediaIds.ToHashSet().SetEquals(decision.MediaIds)
                    || prior.ParentId != 0 && decision.ParentId != prior.ParentId
                    || prior.AlbumId != 0 && decision.AlbumId != prior.AlbumId)) return false;
            if (info != null)
                decision.Source = ImportFingerprint(decision.OwnedPath, info.Length, info.LastWriteTimeUtc.Ticks,
                    decision.ParentId, string.Join(',', decision.MediaIds));
        }

        // Do not store even partial evidence unless its exact owner and physical payload still match.
        // Recording selected files makes later selection changes enter the ordinary plan-reconciliation path.
        SetPlanState(receipt);
        if (receipt.State == "blocked" || requirePhysical && receipt.State != "confirmed") return false;
        if (priorFiles is { Count: > 0 }) return false;
        var newSelection = new List<string>();
        historyInventory ??= new();
        if (!ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), client)
            || !await HasUnambiguousImportSourceAsync(torrent, ct)
            || !await IsImportQueueClearAsync(arr, torrent, ct, historyInventory)
            || !await MappedImportEvidenceStillClearAsync(_config, _qbitManager, torrent, receipt, ct, historyInventory: historyInventory)
            || await ReadImportPayloadProofAsync(torrent, receipt, ct, newSelection: newSelection, historyInventory: historyInventory,
                requireNativeSpelling: history.Any(item => IsPosixImportPath(item["data"]?["droppedPath"]?.Value<string>()))) != ImportPayloadProof.Matches
            || requirePhysical && newSelection.Count > 0)
            return false;
        // Unlike post-dispatch receipt updates, this fresh proof must not overwrite state from a stale published configuration.
        using (ConfigMutationGuard.EnterActionAdmission(ct))
        {
            if (!_config.IsOperationCurrent() || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), client)
                || !await StoreImportPlanAsync(key, receipt, previous, ct, requireUnambiguousHistory: true)) return false;
        }
        return receipt.State == "confirmed" && newSelection.Count == 0;
    }

    // Arr's fallback history does not identify a client or incarnation. Never infer ownership
    // when another configured client (including an unavailable one) could own the same hash.
    private Task<bool> HasUnambiguousImportSourceAsync(TorrentInfo expected, CancellationToken ct,
        Func<TorrentInfo, bool>? additionalEvidence = null) =>
        HasUnambiguousImportSourceAsync(_config, _qbitManager, expected, ct, additionalEvidence);

    private static async Task<bool> HasUnambiguousImportSourceAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        TorrentInfo expected, CancellationToken ct, Func<TorrentInfo, bool>? additionalEvidence = null)
    {
        if (expected.AddedOn <= 0 || !ConfigCurrent()) return false;
        ITorrentClient? ownerClient = null;
        var observedClients = new List<(string Id, ITorrentClient Client)>();
        foreach (var (id, settings) in config.GetAllTorrentClients())
        {
            var owner = id.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase);
            if (!owner && (string.IsNullOrWhiteSpace(settings.Host) || settings.Host == "CHANGE_ME")) continue;
            var client = settings.Disabled ? null : registry.GetClient(id);
            if (client == null || client.Identity is { } identity && !identity.InstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)) return false;
            observedClients.Add((id, client));
            var current = await client.GetTorrentAsync(expected.Hash, ct);
            if (!ConfigCurrent() || !ReferenceEquals(registry.GetClient(id), client)) return false;
            if (!owner)
            {
                if (current != null) return false;
                continue;
            }
            if (!MatchesOwner(current)) return false;
            ownerClient = client;
        }
        // Sibling queries may have taken time or retired an already-checked connection.
        return ownerClient != null && MatchesOwner(await ownerClient.GetTorrentAsync(expected.Hash, ct))
            && ConfigCurrent() && observedClients.All(entry => ReferenceEquals(registry.GetClient(entry.Id), entry.Client));

        bool ConfigCurrent() => config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending();
        bool MatchesOwner(TorrentInfo? current) => current != null && current.AddedOn == expected.AddedOn
            && current.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)
            && current.EndpointBinding == expected.EndpointBinding && !current.IsAutomationExcluded()
            && expected.HasObservedCategory && current.HasObservedCategory && current.Category == expected.Category
            && ImportPathEquals(current.ContentPath, expected.ContentPath)
            && ImportPathEquals(current.SavePath, expected.SavePath)
            && (additionalEvidence == null || additionalEvidence(current));
    }

    private sealed record VerifiedImportMapping(string Host, string ClientEndpoint, JArray Mappings);

    private static async Task<VerifiedImportMapping?> ReadVerifiedImportMappingAsync(TorrentarrConfig config, ArrInstanceConfig arr,
        TorrentInfo torrent, CancellationToken ct)
    {
        if (config.GetTorrentClient(torrent.ClientInstanceId) is not { Disabled: false } settings
            || QueueClientHost(settings) is not { } host) return null;
        using var queue = OpenParkingQueue(arr);
        var mappings = await queue.Adapter.ReadActivityAsync("remotepathmapping", ct);
        // An explicit empty listing cannot translate another file to this source.
        if (mappings.Count > 0)
        {
            var routes = await ReadQueueClientRoutesAsync(config, queue.Adapter, ct);
            if (!routes.Values.Any(route => route.Instance.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)))
                return null;
        }
        return new(host, ParkingClientIdentity(settings), mappings);
    }

    private static ILookup<string, (JObject Item, int Index)> IndexExternalImportHistory(IEnumerable<JObject> history) =>
        history.Select((item, index) => (Item: item, Index: index, Path: item["data"] is JObject data
                && data["droppedPath"] is JValue { Value: string path } ? ClientPathKey(path) : ""))
            .Where(entry => entry.Path.Length > 0)
            .ToLookup(entry => entry.Path, entry => (entry.Item, entry.Index), StringComparer.Ordinal);

    private static IEnumerable<JObject> ExternalHistoryAt(ILookup<string, (JObject Item, int Index)> history,
        ImportPlanFile file, IEnumerable<string>? mapped = null) =>
        new[] { file.OwnedPath, ClientPathKey(file.Path) }.Concat(mapped ?? []).Distinct(StringComparer.Ordinal)
            .SelectMany(path => history[path]).OrderBy(entry => entry.Index).Select(entry => entry.Item);

    // Existing rejected, undispatched rows can have been imported independently by Arr.
    // Preserve the actual positive history; a failed/ambiguous observation is a durable
    // per-file hold, not permission to forget that path and import it again later.
    private async Task<(HashSet<string> Absent, bool Confirmed)> ReconcileRejectedMediaHistoryAsync(TorrentInfo torrent,
        ArrInstanceConfig arr, IArrImportClient client, ImportPlanReceipt receipt, IReadOnlyList<TorrentFileRecord> files,
        HashSet<string> rejected, HashSet<HistoryInventoryEntry> expected, CancellationToken ct)
    {
        var absent = new HashSet<string>(StringComparer.Ordinal);
        var candidates = receipt.Files.Where(file => file.State is "blocked" or "ready" && file.OwnedPath.Length > 0
            && file.SubmittedAt == 0 && file.CommandId == null && file.SubmissionId == null && !file.ExternalHistoryConfirmed
            && !file.MoveSourceConfirmed && file.MappedHistorySource == null && (rejected.Contains(file.OwnedPath) || file.RejectedMediaHistoryPending)).ToArray();
        if (candidates.Length == 0) return (absent, false);
        foreach (var file in candidates) { file.State = "blocked"; file.RejectedMediaHistoryPending = true; }
        if (ImportReceiptScope.HasAmbiguousHistoryIncarnation(_dbContext, torrent)
            || _qbitManager.GetClient(torrent.ClientInstanceId) is not { } native
            || !ObserveHistoryInventory(expected, files) || !await HasUnambiguousImportSourceAsync(torrent, ct)) return (absent, false);
        var mapping = await ReadVerifiedImportMappingAsync(_config, arr, torrent, ct);
        var mapped = mapping == null ? null : IndexMappedHistoryPaths(_config, torrent, receipt, mapping, files);
        if (mapped == null) return (absent, false);
        var evidence = new Database.Models.ArrActivityOperation { Type = receipt.Type, DownloadId = torrent.Hash, SubmittedAt = torrent.AddedOn };
        var since = DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn).ToString("O");
        var history = await client.ReadImportAsync($"history/since?date={Uri.EscapeDataString(since)}&eventType={ArrActivityCollector.ImportHistoryEventType(receipt.Type)}", ct, row =>
            row["downloadId"] is not JValue { Value: string hash } || string.IsNullOrWhiteSpace(hash) || HashMatches(hash, torrent.Hash)
            || row["data"]?["droppedPath"] is JValue { Value: string path } && QueuePayloadPath(path) is { } dropped
                && mapped.CanonicalOwners.ContainsKey(NormalizeQueueAlias(dropped))) as JArray
            ?? throw new IOException("Invalid rejected-media import history.");
        var observed = _rescueClock.GetUtcNow();
        if (!await HasUnambiguousImportSourceAsync(torrent, ct) || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), native)
            || await ReadHistoryInventoryAsync(native, torrent, ct) is not { } latest || !ObserveHistoryInventory(expected, latest)
            || !_config.IsOperationCurrent()) return (absent, false);
        var rows = history.OfType<JObject>().ToArray();
        var positive = rows.Where(row => ArrActivityCollector.PositiveImport(row, evidence, observed)).ToArray();
        var index = IndexExternalImportHistory(positive);
        var confirmed = false;
        foreach (var file in candidates)
        {
            if (!mapped.Aliases.TryGetValue(file.OwnedPath, out var aliases)) continue;
            if (TryConfirmExternalHistory(index, evidence, file, mapping, mapped, observed))
            { file.RejectedMediaHistoryPending = false; confirmed = true; continue; }
            // Every retained event must be positively attributed to a different known native
            // file. Unscoped/hashless, malformed, old or ambiguous history retains the hold.
            if (!ExternalHistoryAt(index, file, aliases).Any() && rows.All(row =>
                row["data"] is JObject data && data["droppedPath"] is JValue { Value: string path }
                && QueuePayloadPath(path) is { } dropped && (mapped.CanonicalOwners.TryGetValue(NormalizeQueueAlias(dropped), out var source)
                    && source != null && source != file.OwnedPath
                    || receipt.Files.Count(other => other.State == "confirmed" && other.OwnedPath != file.OwnedPath
                        && ClientPathKey(other.Path) == ClientPathKey(dropped)) == 1
                    && !ExternalHistoryAt(index, file, aliases).Any()
                    && !string.Equals(NormalizeQueueAlias(dropped), NormalizeQueueAlias(file.Path), StringComparison.OrdinalIgnoreCase))))
            { absent.Add(file.OwnedPath); file.RejectedMediaHistoryPending = false; }
        }
        return (absent, confirmed);
    }

    private static bool TryConfirmExternalHistory(ILookup<string, (JObject Item, int Index)> history,
        Database.Models.ArrActivityOperation evidence, ImportPlanFile file, VerifiedImportMapping? mapping, MappedHistoryIndex? mappedHistory,
        DateTimeOffset observedAt)
    {
        bool Direct(string dropped) => ExternalImportSourceMatches(file, dropped)
            && (mappedHistory == null || mappedHistory.Owns(file, ClientPathKey(dropped)));
        if (ConfirmExternalImportFile(ExternalHistoryAt(history, file), evidence, file, Direct, observedAt)) return true;
        if (mapping == null || mappedHistory == null) return false;
        string? mappedPath = null;
        if (!ConfirmExternalImportFile(ExternalHistoryAt(history, file, mappedHistory.Aliases[file.OwnedPath]), evidence, file, dropped =>
            {
                if (Direct(dropped)) return true;
                if (!mappedHistory.Matches(file, dropped)) return false;
                mappedPath = QueuePayloadPath(dropped);
                return true;
            }, observedAt) || mappedPath == null) return false;
        file.MappedHistorySource = new(mapping.ClientEndpoint, mappedPath);
        return true;
    }

    private sealed record MappedHistoryIndex(Dictionary<string, string[]> Aliases,
        Dictionary<string, string?> Owners, Dictionary<string, string?> CanonicalOwners, HashSet<string> QueuePaths)
    {
        public bool Matches(ImportPlanFile file, string dropped) => QueuePayloadPath(dropped) is { } path
            && Owns(file, path) && Aliases[file.OwnedPath].Contains(path, StringComparer.Ordinal);

        public bool Owns(ImportPlanFile file, string path) => Owners.TryGetValue(path, out var owner) && owner == file.OwnedPath
            && CanonicalOwners.TryGetValue(NormalizeQueueAlias(path), out var canonical) && canonical == file.OwnedPath;
    }

    private static async Task<List<TorrentFileRecord>?> ReadHistoryInventoryAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct,
        Func<TorrentInfo, bool>? additionalEvidence = null)
    {
        bool Current(TorrentInfo? candidate) => ImportSourceMatches(torrent, candidate, requireComplete: false) && SameNativeSpelling(torrent, candidate!)
            && (additionalEvidence == null || additionalEvidence(candidate!));
        if (!Current(await client.GetTorrentAsync(torrent.Hash, ct))) return null;
        var files = await client.GetTorrentFilesAsync(torrent.Hash, ct);
        return files.Count <= 10000 && TorrentInventoryService.HasUsableFiles(torrent, files)
            && Current(await client.GetTorrentAsync(torrent.Hash, ct)) ? files : null;
    }

    private static MappedHistoryIndex? IndexMappedHistoryPaths(TorrentarrConfig config, TorrentInfo torrent, ImportPlanReceipt? receipt,
        VerifiedImportMapping mapping, IReadOnlyList<TorrentFileRecord> inventory)
    {
        var configured = ReadQueuePathMappings(mapping.Host, mapping.Mappings);
        var settings = config.GetTorrentClient(torrent.ClientInstanceId);
        if (configured == null || settings is not { Disabled: false }
            || QueuePathAliases(torrent.ContentPath, configured, includeMappedRoot: true) is not { } root) return null;
        var aliases = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
        var canonicalOwners = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var queuePaths = root.ToHashSet(StringComparer.Ordinal);
        var mapper = new PathMappingService();
        if (settings.Maintenance.PathMappings.Count > 0)
        {
            var localRoot = mapper.Resolve(torrent.ContentPath, settings.Maintenance.PathMappings);
            if (localRoot.LocalPath != null)
            {
                if (MappingPrefix(localRoot.LocalPath) is not { } path) return null;
                queuePaths.Add(path);
            }
            else if (localRoot.Code != "unmatched-prefix") return null;
        }
        void AddOwner(string source, string path)
        {
            if (path.Length == 0) return;
            if (!owners.TryAdd(path, source) && owners[path] != source) owners[path] = null;
            // Never use filesystem normalization as positive history evidence; only to exclude ambiguous siblings.
            var canonical = NormalizeQueueAlias(path);
            if (!canonicalOwners.TryAdd(canonical, source) && canonicalOwners[canonical] != source) canonicalOwners[canonical] = null;
        }
        // Every source in the native inventory can have historical imports, even if deselected now.
        foreach (var file in inventory)
        {
            if (!TryImportFilePath(torrent, file.Name, out _, out var raw) || !NativeClientPath.MatchesPrefix(raw, torrent.ContentPath)
                || QueuePathAliases(raw, configured) is not { } paths) return null;
            var source = ClientPathKey(raw);
            if (!aliases.TryAdd(source, paths)) return null;
            queuePaths.UnionWith(paths);
            foreach (var path in paths) AddOwner(source, path);
            if (settings.Maintenance.PathMappings.Count == 0) continue;
            var local = mapper.Resolve(raw, settings.Maintenance.PathMappings);
            if (local.LocalPath != null)
            {
                if (QueuePayloadPath(local.LocalPath) is not { } path) return null;
                AddOwner(source, path);
                queuePaths.Add(path);
            }
            else if (local.Code != "unmatched-prefix") return null;
        }
        if (receipt?.Files.Any(file => !aliases.ContainsKey(file.OwnedPath)) == true) return null;
        return new(aliases, owners, canonicalOwners, queuePaths);
    }

    private static bool HasSingleCurrentDirectSource(TorrentarrConfig config, TorrentInfo torrent, ImportPlanReceipt receipt,
        IReadOnlyList<TorrentFileRecord> inventory)
    {
        if (inventory.Count != 1 || !TryImportFilePath(torrent, inventory[0].Name, out _, out var raw)
            || config.GetTorrentClient(torrent.ClientInstanceId) is not { Disabled: false } settings) return false;
        var native = ClientPathKey(raw);
        var local = ClientPathKey(new PathMappingService().Resolve(raw, settings.Maintenance.PathMappings).LocalPath);
        return receipt.Files.All(file => file.OwnedPath == native && ClientPathKey(file.Path) is { Length: > 0 } path
            && (path == native || path == local));
    }

    private readonly record struct HistoryInventoryEntry(int Index, string Name, long Size, double Progress, int Priority);

    private static bool ObserveHistoryInventory(HashSet<HistoryInventoryEntry>? expected, IEnumerable<TorrentFileRecord> files)
    {
        if (expected == null) return true;
        var observed = files.Select(file => new HistoryInventoryEntry(file.Index, file.Name, file.Size, file.Progress, file.Priority));
        if (expected.Count > 0) return expected.SetEquals(observed);
        expected.UnionWith(observed);
        return true;
    }

    private static async Task<bool> MappedImportEvidenceStillClearAsync(TorrentarrConfig config, ITorrentClientRegistry? registry,
        TorrentInfo torrent, ImportPlanReceipt receipt, CancellationToken ct, ITorrentClient? nativeClient = null,
        HashSet<HistoryInventoryEntry>? historyInventory = null, bool requireDirectQueueClearance = false, bool allowAssociatedReceipt = false)
    {
        bool HasReceiptAssociation(ArrInstanceConfig arr) => CategoryRoutingHelper.MatchesArrProcessingRoute(config, arr, torrent)
            || allowAssociatedReceipt && receipt.State == "confirmed"
                && receipt.ClientEndpointBinding == torrent.EndpointBinding && HasImportReceiptScope(receipt, torrent, receipt.Instance, arr);
        // Older external confirmations did not persist a dedicated marker.
        var externalFiles = receipt.Files.Where(file => file.State == "confirmed" && (file.ExternalHistoryConfirmed
            || file.CommandId == null || file.MappedHistorySource != null || file.Reason == "Arr history confirmed this file's external import.")).ToArray();
        if (externalFiles.Length == 0) return true;
        nativeClient ??= registry?.GetClient(torrent.ClientInstanceId);
        if (nativeClient == null || await ReadHistoryInventoryAsync(nativeClient, torrent, ct) is not { } inventory) return false;
        historyInventory ??= new();
        // Both path attribution and the later physical proof must describe the same entire native inventory.
        if (!ObserveHistoryInventory(historyInventory, inventory)) return false;
        if (externalFiles.All(file => file.MappedHistorySource == null)
            && HasSingleCurrentDirectSource(config, torrent, receipt, inventory))
        {
            // Without a registry, even an unavailable configured sibling prevents fresh ownership proof.
            var ownerVerified = registry != null
                ? ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), nativeClient)
                    && await HasUnambiguousImportSourceAsync(config, registry, torrent, ct)
                : config.GetAllTorrentClients().Count(entry => entry.Key.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrWhiteSpace(entry.Value.Host) && entry.Value.Host != "CHANGE_ME") == 1
                    && (nativeClient.Identity == null || nativeClient.Identity.InstanceId.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase))
                    && config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending();
            if (!ownerVerified || !requireDirectQueueClearance) return ownerVerified;
            if (!config.ArrInstances.TryGetValue(receipt.Instance, out var directArr)
                || receipt.Server != ArrActivityTracking.ServerKey(directArr) || receipt.Type != directArr.Type.ToLowerInvariant()
                || !HasReceiptAssociation(directArr)) return false;
            using var directClient = ArrImportClient.Create(directArr);
            return !await HasUnfinishedImportCommandAsync(directClient, torrent.Hash, ct)
                && (await ReadAttributedImportQueueAsync(config, directClient, torrent, ct, registry: registry, nativeClient: nativeClient,
                    historyInventory: historyInventory)).Count == 0
                && config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                && (registry == null || ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), nativeClient));
        }
        if (registry == null || !ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), nativeClient)
            || !config.ArrInstances.TryGetValue(receipt.Instance, out var arr)
            || receipt.Server != ArrActivityTracking.ServerKey(arr) || receipt.Type != arr.Type.ToLowerInvariant()
            || !HasReceiptAssociation(arr)
            || !await HasUnambiguousImportSourceAsync(config, registry, torrent, ct))
            return false;
        var mapping = await ReadVerifiedImportMappingAsync(config, arr, torrent, ct);
        var mappedHistory = mapping == null ? null : IndexMappedHistoryPaths(config, torrent, receipt, mapping, inventory);
        if (mapping == null || mappedHistory == null || externalFiles.Any(file =>
            !mappedHistory.Owns(file, file.OwnedPath) || !mappedHistory.Owns(file, ClientPathKey(file.Path))
            || file.MappedHistorySource is { } source && (source.ClientEndpoint != mapping.ClientEndpoint
                || !mappedHistory.Matches(file, source.DroppedPath)))) return false;

        using var client = ArrImportClient.Create(arr);
        if (await HasUnfinishedImportCommandAsync(client, torrent.Hash, ct)) return false;
        if ((await ReadAttributedImportQueueAsync(config, client, torrent, ct, registry: registry, nativeClient: nativeClient,
                historyInventory: historyInventory, expectedMapping: mapping)).Count != 0 || !config.IsOperationCurrent()) return false;
        // The asynchronous Arr map and queue reads must not hide a changed file inventory.
        return await ReadHistoryInventoryAsync(nativeClient, torrent, ct) is { } currentInventory
            && ObserveHistoryInventory(historyInventory, currentInventory)
            && config.IsOperationCurrent() && ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), nativeClient);
    }

    private async Task<bool> IsImportQueueClearAsync(ArrInstanceConfig arr, TorrentInfo torrent, CancellationToken ct,
        HashSet<HistoryInventoryEntry>? historyInventory = null)
    {
        using var client = ArrImportClient.Create(arr);
        return (await ReadAttributedImportQueueAsync(client, torrent, ct, historyInventory: historyInventory)).Count == 0
            && !await HasUnfinishedImportCommandAsync(client, torrent.Hash, ct);
    }

    public async Task MarkAsImportedAsync(string instanceId, string hash, IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        if (_qbitManager.GetClient(instanceId) is not { } client) return;
        var current = await client.GetTorrentAsync(hash, cancellationToken);
        if (current == null || !current.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)) return;
        current.ClientInstanceId = instanceId;
        await MarkAsImportedAsync(current, tags, cancellationToken);
    }

    public Task MarkAsImportedAsync(TorrentInfo torrent, IEnumerable<string> tags, CancellationToken cancellationToken = default)
        => ApplyImportedTagsAsync(torrent, tags, requireReceipt: false, cancellationToken);

    internal Task MarkConfirmedImportedAsync(TorrentInfo torrent, CancellationToken ct)
        => ApplyImportedTagsAsync(torrent, [TorrentTags.Imported], requireReceipt: true, ct);

    internal Task VerifyConfirmedImportedTagAsync(TorrentInfo torrent, CancellationToken ct)
        => ApplyImportedTagsAsync(torrent, [TorrentTags.Imported], requireReceipt: true, ct, verifyOnly: true);

    private async Task ApplyImportedTagsAsync(TorrentInfo torrent, IEnumerable<string> tags, bool requireReceipt, CancellationToken ct,
        bool verifyOnly = false)
    {
        using var configuration = _config.BeginOperation();
        var client = _qbitManager.GetClient(torrent.ClientInstanceId);
        if (_config.Settings.Tagless || client == null || !client.Capabilities.Tags || !TorrentLibraryIdentity.IsBound(torrent)) return;
        Task<bool> ReceiptCurrentAsync() => TorrentLibraryIdentity.BoundRows(_dbContext, torrent, _config).AnyAsync(row => row.Imported, ct);
        if (verifyOnly && !await ReceiptCurrentAsync()) return;
        async Task<TorrentInfo?> CurrentAsync()
        {
            var current = await client.GetTorrentAsync(torrent.Hash, ct);
            if (current == null || current.IsAutomationExcluded() || !current.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)
                || current.AddedOn != torrent.AddedOn || current.EndpointBinding != torrent.EndpointBinding
                || current.Category != torrent.Category || current.ContentPath != torrent.ContentPath || current.SavePath != torrent.SavePath
                || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), client)) return null;
            if (requireReceipt)
            {
                if (!await ReceiptCurrentAsync()) return null;
                if (!current.HasObservedTags) throw Deferred();
            }
            return current;
        }
        TorrentProcessingDeferredException Deferred() => new(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>());
        var tagList = tags.SelectMany(TorrentTags.Split).Select(TorrentTags.Canonical).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (tagList.Count == 0) tagList.Add(TorrentTags.Imported);
        var current = await CurrentAsync();
        if (current == null) return;
        var missing = tagList.Where(tag => !TorrentTags.Has(current.Tags, tag)).ToList();
        if (missing.Count == 0)
        {
            if (requireReceipt) torrent.Tags = current.Tags;
            return;
        }
        if (verifyOnly) throw Deferred();
        if (!await client.CreateTagsAsync(missing, ct)) throw new IOException("Torrent client did not confirm import tag creation.");
        foreach (var tag in missing)
        {
            var admitted = false;
            var checkedTarget = false;
            async Task<bool> CanDispatchAsync()
            {
                checkedTarget = true;
                var latest = await CurrentAsync();
                if (requireReceipt && latest != null && TorrentTags.Has(latest.Tags, tag)) torrent.Tags = latest.Tags;
                return admitted = latest != null && !TorrentTags.Has(latest.Tags, tag);
            }
            var accepted = client is RegisteredTorrentClient registered
                ? await registered.UpdateVerifiedTagAsync(torrent.Hash, tag, true, CanDispatchAsync, ct)
                : await CanDispatchAsync() && await client.AddTagsAsync([torrent.Hash], [tag], ct);
            if (admitted && !accepted) throw new IOException("Torrent client did not confirm the imported tag assignment.");
            if (requireReceipt)
            {
                if (!checkedTarget) throw Deferred();
                if (admitted)
                {
                    var latest = await CurrentAsync();
                    if (latest == null || !TorrentTags.Has(latest.Tags, tag)) throw Deferred();
                    torrent.Tags = latest.Tags;
                }
            }
        }
    }

    internal static (string Kind, int Id)? ResolveReadarrReSearch(int? bookId, int? authorId)
    {
        if (bookId is int book)
            return ("book", book);
        if (authorId is int author)
            return ("author", author);
        return null;
    }

    /// <summary>
    /// Preserve source files until HnR clearance permits the configured import mode.
    /// Null/blank means the per-Arr TOML key was omitted — use Settings, not Auto.
    /// </summary>
    internal async Task<string> ResolveProtectedImportModeAsync(TorrentInfo torrent, ArrInstanceConfig instance, CancellationToken ct,
        SharedStorageGuard.ProjectionTicket? reservation = null)
    {
        var mode = ResolveImportMode(instance, _config.Settings);
        if (instance.Torrent.RescueBlockedImports || mode.Equals("Copy", StringComparison.OrdinalIgnoreCase) || _seedingService == null
            || SharedStorageGuard.IsShared(_dbContext, torrent) || NativeAliasRecovery.HasUnverified(_dbContext, torrent))
            return "Copy";
        var reserved = false;
        var cleared = false;
        try
        {
            if (!TorrentLibraryIdentity.IsBound(torrent)
                || !await SharedStorageGuard.VerifyIndependentStorageAsync(_dbContext, _config, _qbitManager, torrent, ct, reservation)) return "Copy";
            reserved = reservation != null;
            // Preserve the original ordering: HnR clearance is inspected after the potentially
            // slow storage ownership proof, never borrowed from before it.
            cleared = await _seedingService.HnrAllowsDeleteAsync(torrent, "import source preservation", ct);
            return cleared ? mode : "Copy";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Import will preserve source files for {Hash}: tracker clearance is unavailable", torrent.Hash);
            return "Copy";
        }
        finally
        {
            if (reserved && !cleared) await SharedStorageGuard.FinishProjectionSafelyAsync(_dbContext, reservation!, "not-dispatched");
        }
    }

    internal static string ResolveImportMode(ArrInstanceConfig instance, SettingsConfig settings)
    {
        var perArr = instance.ImportMode?.Trim();
        if (!string.IsNullOrEmpty(perArr))
            return perArr;

        var global = settings.ImportMode?.Trim();
        if (!string.IsNullOrEmpty(global))
            return global;

        return "Auto";
    }
}

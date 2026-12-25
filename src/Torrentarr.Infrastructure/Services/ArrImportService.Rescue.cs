using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal sealed class ImportRescueReceipt
{
    public long AddedOn { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? ClientEndpointBinding { get; set; }
    public string Server { get; set; } = "";
    public string OwnerCategory { get; set; } = "";
    public int MovieId { get; set; }
    public string Path { get; set; } = "";
    public string ContentPath { get; set; } = "";
    public string SavePath { get; set; } = "";
    public long SubmittedAt { get; set; }
    public string Stage { get; set; } = "";
    public bool NativePathKeys { get; set; }
    internal static string Key(TorrentInfo torrent) => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "import-rescue");
    internal static ImportRescueReceipt Parse(string data)
    {
        var receipt = JsonConvert.DeserializeObject<ImportRescueReceipt>(data);
        if (receipt == null || receipt.Stage is not ("pending" or "confirmed" or "unconfirmed" or "clear")
            || receipt.AddedOn <= 0 || receipt.MovieId <= 0 || receipt.SubmittedAt is <= 0 or > 253402300799
            || receipt.ClientEndpointBinding is { } binding && (binding.Length != 64 || !binding.All(Uri.IsHexDigit))
            || string.IsNullOrWhiteSpace(receipt.Server) || receipt.Server.Length != 64 || !receipt.Server.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(receipt.OwnerCategory) || string.IsNullOrWhiteSpace(receipt.Path) || string.IsNullOrWhiteSpace(receipt.ContentPath)
            || string.IsNullOrWhiteSpace(receipt.SavePath))
            throw new InvalidDataException("Stored import rescue evidence is incomplete; preserving its claim.");
        return receipt;
    }

    internal bool MatchesTorrentScope(TorrentInfo torrent) => AddedOn == torrent.AddedOn
        && string.Equals(ClientEndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal)
        && ArrImportService.ImportPathEquals(ContentPath, torrent.ContentPath)
        && ArrImportService.ImportPathEquals(SavePath, torrent.SavePath);

    internal bool LegacyPathRisk(TorrentInfo torrent) => !NativePathKeys && new[] { Path, SavePath, ContentPath, torrent.SavePath, torrent.ContentPath }
        .Any(ArrImportService.IsAmbiguousLegacyPath);

    private static bool HasCurrentConfirmedPlan(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var key = ImportPlanReceipt.Key(torrent);
        var data = db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).FirstOrDefault();
        if (data == null) return false;
        try
        {
            var plan = ImportPlanReceipt.Parse(data);
            return plan.State == "confirmed" && !plan.LegacyPathRisk(torrent) && plan.AddedOn == torrent.AddedOn
                && string.Equals(plan.ClientEndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal)
                && plan.Client.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                && plan.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)
                && ArrImportService.ImportPathEquals(plan.ContentPath, torrent.ContentPath)
                && ArrImportService.ImportPathEquals(plan.SavePath, torrent.SavePath);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
    }

    internal static bool BlocksRemoval(TorrentarrDbContext db, TorrentInfo torrent, TorrentRemovalIntent intent,
        bool allowUnconfirmedImport = false, bool configuredQueueRejection = false)
    {
        if (ImportPlanReceipt.BlocksRemoval(db, torrent, intent, allowUnconfirmedImport, configuredQueueRejection)) return true;
        var key = Key(torrent);
        var data = db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).FirstOrDefault();
        if (data == null) return false;
        ImportRescueReceipt receipt;
        try { receipt = Parse(data); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
        var failed = intent is TorrentRemovalIntent.StalledDownload or TorrentRemovalIntent.RejectedByAllowlist or TorrentRemovalIntent.RejectedByCustomFormat or TorrentRemovalIntent.UnregisteredDownload;
        if (receipt.Stage == "confirmed" && receipt.AddedOn == torrent.AddedOn && (!receipt.MatchesTorrentScope(torrent) || receipt.LegacyPathRisk(torrent)))
            // A current-scope modern receipt can supersede this hold; final deletion still verifies its payload.
            return failed || !HasCurrentConfirmedPlan(db, torrent);
        return receipt.Stage == "pending" || receipt.AddedOn == torrent.AddedOn && receipt.Stage == "confirmed" && failed;
    }
}

public partial class ArrImportService
{
    internal const string RadarrIdMatchWarning = "Found matching movie via grab history, but release was matched to movie by ID. Manual Import required.";
    private static bool SupportedRescue(QueueItem item) => item.Id > 0 && item.MovieId > 0 && item.SizeLeft == 0
        && item.Status.Equals("completed", StringComparison.OrdinalIgnoreCase)
        && string.Equals(item.TrackedDownloadStatus, "warning", StringComparison.OrdinalIgnoreCase)
        && string.Equals(item.TrackedDownloadState, "importBlocked", StringComparison.OrdinalIgnoreCase)
        && item.StatusMessages?.Any(message => message.Title == RadarrIdMatchWarning
            || message.Messages?.Contains(RadarrIdMatchWarning) == true) == true;

    public async Task<ImportRescueOutcome> TryRescueImportAsync(TorrentInfo torrent, string category, CancellationToken ct = default)
    {
        if (torrent.IsAutomationExcluded()) return ImportRescueOutcome.NotApplicable;
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        if (!_config.IsOperationCurrent()) return ImportRescueOutcome.Pending;
        var plan = await ReconcileImportPlanAsync(torrent, category, ct);
        if (plan.HasValue) return plan.Value;
        return await TryRescueImportCoreAsync(torrent, category, allowSubmission: true, allowMissing: false, ct);
    }

    internal async Task<ImportRescueOutcome> ReconcileExistingImportAsync(TorrentInfo torrent, string category, CancellationToken ct)
    {
        if (torrent.IsAutomationExcluded()) return ImportRescueOutcome.NotApplicable;
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        if (!_config.IsOperationCurrent()) return ImportRescueOutcome.Pending;
        var plan = await ReconcileImportPlanAsync(torrent, category, ct);
        return plan ?? await TryRescueImportCoreAsync(torrent, category, allowSubmission: false, allowMissing: false, ct);
    }

    public async Task ReconcileImportRescuesAsync(string category, CancellationToken ct = default)
    {
        await ReconcileMissingImportPlansAsync(category, ct);
        await ReconcileRemovedStalledBlocklistsAsync(category, ct);
        if (!_dbContext.Database.IsSqlite()) return;
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        var instance = CategoryOwnershipHelper.FindArrSectionForCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr)
            || !arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)) return;
        var server = ArrActivityTracking.ServerKey(arr);
        var ownerCategory = CategoryPathHelper.NormalizeCategory(arr.Category).ToUpperInvariant();
        var cursorKey = MaintenancePersistence.Key("", "", $"cursor:import-rescue:{server}:{ownerCategory}");
        var cursor = MaintenancePersistence.Read<ScanCursor>(_dbContext, cursorKey);
        var rows = await _dbContext.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE substr(Key, -14) = '|import-rescue'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END = 'pending'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Server') END = {server}
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.OwnerCategory') END = {ownerCategory}
            ORDER BY CASE WHEN Key > {cursor.Position} THEN 0 ELSE 1 END, Key
            LIMIT 100
            """).AsNoTracking().ToListAsync(ct);
        if (rows.Count == 0) return;
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(30));
        var inventories = new Dictionary<string, (ITorrentClient Client, HashSet<string> Hashes)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (!_config.IsOperationCurrent()) break;
            cursor.Position = row.Key;
            var issue = new OperationalIssueReport("import.rescue-reconciliation", "automation", "Import rescue reconciliation is blocked",
                "Stored import rescue evidence could not be reconciled. Its claim is retained.",
                "Check client connectivity, Arr history and the saved rescue receipt.", ArrInstance: instance,
                SubjectId: row.Key);
            try
            {
                var clientName = _config.GetAllTorrentClients().Keys.FirstOrDefault(name =>
                    row.Key.StartsWith(name.ToUpperInvariant() + "|", StringComparison.Ordinal));
                if (clientName == null) throw new InvalidOperationException("Receipt client is unavailable.");
                var hash = row.Key[(clientName.Length + 1)..^14];
                var receipt = ImportRescueReceipt.Parse(row.Data);
                var client = _qbitManager.GetClient(clientName);
                if (client == null) throw new InvalidOperationException("Receipt client is disconnected.");
                var binding = (client as RegisteredTorrentClient)?.EndpointBinding;
                if (!string.Equals(receipt.ClientEndpointBinding, binding, StringComparison.Ordinal))
                    throw new InvalidOperationException("Receipt endpoint is unavailable or has changed; retaining the pending import.");
                if (!inventories.TryGetValue(clientName, out var observed) || !ReferenceEquals(observed.Client, client))
                {
                    var hashes = (await client.GetTorrentsAsync(cancellationToken: budget.Token))
                        .Select(torrent => torrent.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    observed = (client, hashes);
                    inventories[clientName] = observed;
                }
                if (!ReferenceEquals(_qbitManager.GetClient(clientName), client))
                    throw new InvalidOperationException("Receipt client changed during inventory.");
                if (observed.Hashes.Contains(hash))
                {
                    if (_issues != null) await _issues.ResolveAsync(issue, budget.Token);
                    continue;
                }
                var missing = new TorrentInfo
                {
                    Hash = hash,
                    ClientInstanceId = clientName,
                    Category = category,
                    AddedOn = receipt.AddedOn,
                    EndpointBinding = binding,
                    ContentPath = receipt.ContentPath,
                    SavePath = receipt.SavePath
                };
                await TryRescueImportCoreAsync(missing, category, allowSubmission: false, allowMissing: true, budget.Token);
                if (_issues != null) await _issues.ResolveAsync(issue, budget.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Import rescue reconciliation held for {Instance}; error={ErrorType}", DiagnosticText.Safe(instance), ex.GetType().Name);
                if (_issues != null) await _issues.ReportAsync(issue, ct);
            }
        }
        if (_config.Revision == _config.LatestRevision) MaintenancePersistence.Write(_dbContext, cursorKey, cursor);
    }

    private async Task<ImportRescueOutcome> TryRescueImportCoreAsync(TorrentInfo torrent, string category,
        bool allowSubmission, bool allowMissing, CancellationToken ct)
    {
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        if (!_config.IsOperationCurrent()) return ImportRescueOutcome.Pending;
        var instance = CategoryOwnershipHelper.FindArrSectionForCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr)) return ImportRescueOutcome.NotApplicable;
        var settings = _config.GetTorrentClient(torrent.ClientInstanceId);
        var key = ImportRescueReceipt.Key(torrent);
        var previous = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct);

        var issue = new OperationalIssueReport("import.rescue", "automation", "Import rescue needs attention",
            "A supported import rescue is pending or could not be verified. Competing failed outcomes are held.",
            "Review Arr import history, its queue, and the mapped payload before changing failure policy.",
            ArrInstance: instance, ClientInstance: torrent.ClientInstanceId, SubjectType: "torrent", SubjectId: torrent.Hash.ToUpperInvariant());
        ImportRescueReceipt receipt;
        try { receipt = previous == null ? new() : ImportRescueReceipt.Parse(previous); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            if (_issues != null) await _issues.ReportAsync(issue with
            { Impact = "Stored import rescue evidence is incomplete or unreadable. Its claim is preserved; restore valid database evidence before automatic removal." }, ct);
            return ImportRescueOutcome.Pending;
        }
        var ownerCategory = CategoryPathHelper.NormalizeCategory(arr.Category).ToUpperInvariant();
        var sameBinding = string.Equals(receipt.ClientEndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal);
        var sameEpoch = sameBinding && arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
            && receipt.OwnerCategory == ownerCategory && receipt.AddedOn == torrent.AddedOn && receipt.Server == ArrActivityTracking.ServerKey(arr);
        var sameDownload = sameEpoch && receipt.MatchesTorrentScope(torrent);
        var confirmed = sameDownload && receipt.Stage == "confirmed";
        var legacyPathRisk = receipt.LegacyPathRisk(torrent) || !receipt.NativePathKeys && EffectiveLegacyPathRisk(torrent, settings);
        var receiptSpelling = RequiresNativeSpelling(torrent, settings, [receipt.Path]);
        using var timeout = _config.BeginCycle(ct, TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        try
        {
            // A legacy import claim may already have dispatched; never start a fresh rescue solely because its scope is unknown.
            if (!sameDownload && await TorrentLibraryIdentity.UnverifiedImportRows(_dbContext, torrent).AsNoTracking().AnyAsync(token))
                return ImportRescueOutcome.Pending;
            if (!confirmed && receipt.Stage == "confirmed" && receipt.AddedOn == torrent.AddedOn
                && await TorrentLibraryIdentity.BoundRows(_dbContext, torrent, _config).AsNoTracking().AnyAsync(row =>
                    row.Imported || row.ImportSubmittedAt.HasValue || row.AutoDeletePendingAddedOn.HasValue, token))
                return ImportRescueOutcome.PayloadChanged;
            if (!confirmed && !allowSubmission && receipt.Stage != "pending") return ImportRescueOutcome.NotApplicable;
            if (!confirmed && receipt.Stage != "pending" && (!arr.Torrent.RescueBlockedImports || !arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)))
                return ImportRescueOutcome.NotApplicable;

            if (previous != null && !receipt.NativePathKeys && receipt.AddedOn == torrent.AddedOn && receipt.Stage is "pending" or "confirmed")
            {
                // Old path keys could point at a different file on POSIX. Prove the exact native alias before trusting history.
                if (legacyPathRisk && (!sameDownload || allowMissing) || !allowMissing && (_qbitManager.GetClient(torrent.ClientInstanceId) is not { } nativeClient
                    || !await LegacyRescuePathMatchesAsync(nativeClient, settings, torrent, receipt, token)))
                    return ImportRescueOutcome.Pending;
            }
            if (confirmed && !legacyPathRisk)
                return await RescueTorrentUnchangedAsync(torrent, token, requireMissing: allowMissing, requireNativeSpelling: receiptSpelling)
                    && _config.IsOperationCurrent() ? ImportRescueOutcome.Confirmed : ImportRescueOutcome.Pending;
            if (receipt.Stage == "pending" && (!sameBinding || receipt.Server != ArrActivityTracking.ServerKey(arr)
                || receipt.OwnerCategory != ownerCategory || !arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)))
            {
                if (_issues != null) await _issues.ReportAsync(issue with { Impact = "The pending rescue belongs to an unverified or previous torrent endpoint, Arr server, or category configuration. Its claim is preserved until its original scope can be verified." }, token);
                return ImportRescueOutcome.Pending;
            }
            using var client = new RadarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify);
            var queue = await client.GetAllQueueAsync(token);
            var matching = queue.Where(item => string.Equals(item.DownloadId, torrent.Hash, StringComparison.OrdinalIgnoreCase)).ToArray();
            var now = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
            if (receipt.Stage == "pending" || confirmed && legacyPathRisk)
            {
                // Pending-release queue rows can lack a download ID. They cannot establish that this torrent is absent.
                if (matching.Length == 0 && queue.Any(item => string.IsNullOrWhiteSpace(item.DownloadId)))
                    return ImportRescueOutcome.Pending;
                if (sameDownload)
                {
                    var since = DateTimeOffset.FromUnixTimeSeconds(receipt.SubmittedAt);
                    var history = await ArrActivityCollector.ReadAsync(arr,
                        $"history/since?date={Uri.EscapeDataString(since.ToString("O"))}&eventType=3", token);
                    var operation = new ArrActivityOperation { Type = "radarr", DownloadId = torrent.Hash, SubmittedAt = receipt.SubmittedAt };
                    if (history.Any(item => ArrActivityCollector.PositiveImport(item, operation)
                        && ArrActivityCollector.NativeHistoryId(item["movieId"]) == receipt.MovieId
                        && ImportPathEquals(item["data"]!["droppedPath"]!.Value<string>(), receipt.Path)) && matching.Length == 0
                        && !await RescueImportActiveAsync(client, instance, receipt, torrent, token)
                        && await RescueTorrentUnchangedAsync(torrent, token, requireMissing: allowMissing, requireNativeSpelling: receiptSpelling))
                    {
                        // A missing-torrent scan does not revisit confirmed receipts. Publish both records together.
                        await using var completion = allowMissing ? await _dbContext.Database.BeginTransactionAsync(token) : null;
                        receipt.Stage = "confirmed";
                        if (!allowMissing) receipt.NativePathKeys = true;
                        if (!await StoreRescueAsync(key, receipt, previous, token)) return ImportRescueOutcome.Pending;
                        if (completion != null)
                        {
                            await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                                UPDATE torrentlibrary SET imported = 1, importsubmittedat = NULL
                                WHERE hash = {torrent.Hash} COLLATE NOCASE AND qbitinstance = {torrent.ClientInstanceId} COLLATE NOCASE
                                    AND arrinstance = {instance} COLLATE NOCASE AND torrentaddedon = {receipt.AddedOn}
                                    AND clientendpointbinding = {receipt.ClientEndpointBinding} AND arrserverbinding = {TorrentLibraryIdentity.ArrBinding(receipt.Server, "radarr")}
                                """, token);
                            await completion.CommitAsync(token);
                        }
                        if (_issues != null) await _issues.ResolveAsync(issue, token);
                        _logger.LogInformation("Import rescue confirmed by Arr history for {Hash} on {Instance}", torrent.Hash, instance);
                        return ImportRescueOutcome.Confirmed;
                    }
                }
                if (confirmed || legacyPathRisk || now - receipt.SubmittedAt < 15 * 60) return ImportRescueOutcome.Pending;
                if (!await RescueTorrentUnchangedAsync(torrent, token, requireMissing: allowMissing, requireNativeSpelling: receiptSpelling)) return ImportRescueOutcome.Pending;
                if (matching.Any(item => string.Equals(item.TrackedDownloadState, "importing", StringComparison.OrdinalIgnoreCase)))
                    return ImportRescueOutcome.Pending;
                if (await RescueImportActiveAsync(client, instance, receipt, torrent, token))
                    return ImportRescueOutcome.Pending;
                receipt.Stage = "unconfirmed";
                if (!await StoreRescueAsync(key, receipt, previous, token)) return ImportRescueOutcome.Pending;
                if (_issues != null) await _issues.ReportAsync(issue with { Impact = "The import rescue confirmation window expired. Success was not observed; fresh failure handling may resume." }, token);
                _logger.LogWarning("Import rescue confirmation expired for {Hash} on {Instance}; fresh failure handling may resume", torrent.Hash, instance);
                return ImportRescueOutcome.Unconfirmed;
            }

            if (matching.Length != 1 || !SupportedRescue(matching[0]))
            {
                if (sameEpoch && receipt.Stage == "unconfirmed" && matching.Length == 1
                    && matching[0].MovieId == receipt.MovieId && matching[0].SizeLeft == 0
                    && string.Equals(matching[0].Status, "completed", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(matching[0].TrackedDownloadStatus, "ok", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(matching[0].TrackedDownloadState, "importPending", StringComparison.OrdinalIgnoreCase)
                    && RescueOutputMatches(torrent, matching[0].OutputPath, settings?.Maintenance.PathMappings ?? []))
                {
                    receipt.Stage = "clear";
                    if (!await StoreRescueAsync(key, receipt, previous, token)) return ImportRescueOutcome.Pending;
                }
                return ImportRescueOutcome.NotApplicable;
            }
            if (sameEpoch && receipt.Stage is not ("" or "clear")) return ImportRescueOutcome.Unconfirmed;
            if (!CategoryOwnershipHelper.ArrOwnsTorrent(_config, arr, torrent) || torrent.AddedOn <= 0
                || torrent.Progress < 1 || torrent.AmountLeft != 0 || torrent.CompletionOn <= 0
                || now - torrent.CompletionOn < 60 || !TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State))
                return ImportRescueOutcome.NotApplicable;
            var torrentClient = _qbitManager.GetClient(torrent.ClientInstanceId);
            if (settings == null || torrentClient == null || string.IsNullOrWhiteSpace(torrent.ContentPath)
                || settings.Maintenance.PathMappings.Count == 0)
                return ImportRescueOutcome.NotApplicable;
            if (!RescueOutputMatches(torrent, matching[0].OutputPath, settings.Maintenance.PathMappings)) return ImportRescueOutcome.NotApplicable;
            var filters = _sharedFilters?.Capture(arr.Torrent);
            if (arr.Torrent.SharedFileFilters.Count > 0 && filters?.Available != true) return ImportRescueOutcome.Pending;
            var files = await torrentClient.GetTorrentFilesAsync(torrent.Hash, token);
            var preview = await client.GetManualImportsAsync(matching[0].DownloadId!, token);
            var prepared = PrepareRescueFile(torrent, matching[0], arr.Torrent, settings.Maintenance.PathMappings, files, preview, filters, token);
            if (prepared == null) return ImportRescueOutcome.NotApplicable;
            var freshQueue = (await client.GetAllQueueAsync(token)).Where(item => string.Equals(item.DownloadId, torrent.Hash, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (freshQueue.Length != 1 || freshQueue[0].Id != matching[0].Id || freshQueue[0].MovieId != matching[0].MovieId
                || !string.Equals(freshQueue[0].DownloadId, matching[0].DownloadId, StringComparison.Ordinal)
                || !SupportedRescue(freshQueue[0]) || !RescueOutputMatches(torrent, freshQueue[0].OutputPath, settings.Maintenance.PathMappings))
                return ImportRescueOutcome.NotApplicable;
            using (var importClient = ArrImportClient.Create(arr))
            {
                Task<JToken> Read(string resource) => importClient.ReadImportAsync(resource, token);
                var movie = await Read($"movie/{freshQueue[0].MovieId}");
                if (movie is not JObject current || !ExactMedia(current, freshQueue[0].MovieId!.Value)
                    || await ReadMovieFileIdAsync(Read, current, freshQueue[0].MovieId!.Value) != 0)
                    return ImportRescueOutcome.NotApplicable;
                if (arr.Search.ForceMinimumCustomFormat)
                {
                    var refreshed = PrepareRescueFile(torrent, freshQueue[0], arr.Torrent, settings.Maintenance.PathMappings,
                        files, await client.GetManualImportsAsync(freshQueue[0].DownloadId!, token), filters, token);
                    var profile = await ReadFormatProfileAsync(Read, current);
                    if (refreshed == null || !JToken.DeepEquals(prepared.File, refreshed.File)
                        || AssessCustomFormat(CustomFormatScore(refreshed.Candidate, profile), [], true, ReadMinimumFormatScore(profile))
                            != FormatAssessment.Accepted)
                        return ImportRescueOutcome.NotApplicable;
                }
            }
            var strictSpelling = RequiresNativeSpelling(torrent, settings, [prepared.File["path"]?.Value<string>()]);
            var currentFile = new FileInfo(prepared.LocalPath);
            if (!currentFile.Exists || currentFile.Length != prepared.Size || currentFile.LastWriteTimeUtc.Ticks != prepared.Modified
                || !await RescueTorrentUnchangedAsync(torrent, token, requireNativeSpelling: strictSpelling)
                || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), torrentClient))
                return ImportRescueOutcome.NotApplicable;
            var claim = new ImportRescueReceipt
            {
                AddedOn = torrent.AddedOn,
                ClientEndpointBinding = torrent.EndpointBinding,
                Server = ArrActivityTracking.ServerKey(arr),
                OwnerCategory = ownerCategory,
                MovieId = matching[0].MovieId!.Value,
                Path = prepared.File["path"]!.Value<string>()!,
                ContentPath = torrent.ContentPath,
                SavePath = torrent.SavePath,
                SubmittedAt = _rescueClock.GetUtcNow().ToUnixTimeSeconds(),
                Stage = "pending",
                NativePathKeys = true
            };
            await using (var transaction = await _dbContext.Database.BeginTransactionAsync(token))
            {
                if (FailedTorrentReceipt.BlocksRemoval(_dbContext, torrent)
                    || !await StoreRescueAsync(key, claim, previous, token)) return ImportRescueOutcome.Pending;
                await transaction.CommitAsync(token);
            }
            var claimed = JsonConvert.SerializeObject(claim);
            using var clientActivity = ArrActivityTracking.ForClient(torrent.ClientInstanceId);
            using var activity = ArrActivityTracking.Begin(_dbContext, _logger, instance, arr, "import", torrent.Hash);
            CommandResponse? command;
            var dispatched = false;
            try
            {
                bool CurrentPolicy() => _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                    && CategoryOwnershipHelper.ArrOwnsTorrent(_config, arr, torrent)
                    && ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), torrentClient);
                if (!CurrentPolicy() || !await ImportReceiptIsCurrentAsync(key, claimed, token)
                    || !await RescueTorrentUnchangedAsync(torrent, token, requireNativeSpelling: strictSpelling))
                    throw new MutationNotDispatchedException("Configuration or torrent endpoint changed before import rescue dispatch.");
                var current = await torrentClient.GetTorrentAsync(torrent.Hash, token);
                currentFile.Refresh();
                if (!ImportSourceMatches(torrent, current, requireComplete: true) || strictSpelling && !SameNativeSpelling(torrent, current!)
                    || !CurrentPolicy() || new PathMappingService().ValidateLocalPath(prepared.LocalPath, prepared.LocalRoot, true) != null
                    || !currentFile.Exists || currentFile.Length != prepared.Size || currentFile.LastWriteTimeUtc.Ticks != prepared.Modified)
                    throw new MutationNotDispatchedException("Torrent or payload changed before import rescue dispatch.");
                token.ThrowIfCancellationRequested();
                dispatched = true;
                command = await client.ImportMatchedFileAsync(prepared.File, token);
            }
            catch (MutationNotDispatchedException)
            {
                await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claimed, previous);
                return ImportRescueOutcome.Pending;
            }
            catch when (!dispatched)
            {
                await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claimed, previous);
                throw;
            }
            _logger.LogInformation("Import rescue submitted for {Hash} on {Instance}; command={CommandId}; confirmation is pending", torrent.Hash, instance, command?.Id);
            return ImportRescueOutcome.Pending;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var reason = ex is JsonException or FormatException or InvalidCastException or InvalidOperationException
                ? "Arr rescue evidence was unavailable or malformed." : DiagnosticText.Error(ex);
            if (_issues != null) await _issues.ReportAsync(issue.WithEvidence(reason), ct);
            _logger.LogWarning("Import rescue could not be verified for {Hash} on {Instance}: {Reason}", torrent.Hash, instance, reason);
            return ImportRescueOutcome.Pending;
        }
    }

    private async Task<bool> RescueImportActiveAsync(RadarrClient client, string instance, ImportRescueReceipt receipt,
        TorrentInfo torrent, CancellationToken token)
    {
        var knownCommands = await _dbContext.ArrActivityOperations.AsNoTracking()
            .Where(operation => operation.Instance == instance && operation.Server == receipt.Server && operation.Type == "radarr"
                && operation.ClientInstance == torrent.ClientInstanceId && operation.DownloadId == torrent.Hash.ToUpperInvariant()
                && operation.Kind == "import" && operation.SubmittedAt >= receipt.SubmittedAt)
            .Select(operation => operation.CommandId).ToListAsync(token);
        var commands = await client.GetCommandsAsync(token);
        return commands.Any(command => SearchExecutor.IsActiveCommandStatus(command.Status)
            && (knownCommands.Contains(command.Id)
                || knownCommands.Count == 0 && string.Equals(command.Name, "ManualImport", StringComparison.OrdinalIgnoreCase)));
    }

    private async Task<bool> StoreRescueAsync(string key, ImportRescueReceipt receipt, string? previous, CancellationToken ct)
    {
        if (!_config.IsOperationCurrent()) return false;
        var data = JsonConvert.SerializeObject(receipt);
        return await _dbContext.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key,Data) VALUES ({key},{data}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data WHERE Data={previous ?? ""}", ct) == 1;
    }

    private async Task<bool> RescueTorrentUnchangedAsync(TorrentInfo expected, CancellationToken ct, bool requireMissing = false,
        bool requireComplete = true, bool requireNativeSpelling = false)
    {
        var matches = new List<TorrentInfo>();
        ITorrentClient? source = null;
        foreach (var (id, settings) in _config.GetAllTorrentClients())
        {
            if (string.IsNullOrWhiteSpace(settings.Host) || settings.Host == "CHANGE_ME") continue;
            if (settings.Disabled) return false;
            var client = _qbitManager.GetClient(id);
            if (client == null) return false;
            if (id.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase))
            {
                source = client;
                if (source is RegisteredTorrentClient registered
                    && !string.Equals(registered.EndpointBinding, expected.EndpointBinding, StringComparison.Ordinal))
                    return false;
            }
            foreach (var current in await client.GetTorrentsAsync(cancellationToken: ct))
                if (current.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    current.ClientInstanceId = id;
                    matches.Add(current);
                }
            if (!ReferenceEquals(_qbitManager.GetClient(id), client)) return false;
        }
        if (source == null || !ReferenceEquals(_qbitManager.GetClient(expected.ClientInstanceId), source)) return false;
        if (matches.Count == 0) return requireMissing
            && (expected.EndpointBinding == null || source is RegisteredTorrentClient verified
                && verified.EndpointBinding == expected.EndpointBinding);
        return !requireMissing && matches.Count == 1 && !matches[0].IsAutomationExcluded() && matches[0].ClientInstanceId == expected.ClientInstanceId
            && string.Equals(matches[0].EndpointBinding, expected.EndpointBinding, StringComparison.Ordinal)
            && matches[0].AddedOn == expected.AddedOn && matches[0].Category == expected.Category
            && ImportPathEquals(matches[0].ContentPath, expected.ContentPath)
            && ImportPathEquals(matches[0].SavePath, expected.SavePath)
            && (!requireNativeSpelling || SameNativeSpelling(expected, matches[0]))
            && (!requireComplete || matches[0].Progress >= 1 && matches[0].ObservedAmountLeft == 0);
    }

    private static bool RescueOutputMatches(TorrentInfo torrent, string? outputPath, IReadOnlyList<PathMappingConfig> mappings)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return false;
        var local = new PathMappingService().Resolve(torrent.ContentPath, mappings).LocalPath;
        return ImportPathEquals(outputPath, torrent.ContentPath) || local != null && ImportPathEquals(outputPath, local);
    }

    internal static string ClientPathKey(string? path)
    {
        if (!NativeClientPath.TryNormalize(path, out var normalized)) return "";
        normalized = normalized.TrimEnd('/');
        return NativeClientPath.IsWindows(path) ? normalized.ToUpperInvariant() : normalized;
    }

    internal static bool ImportPathEquals(string? left, string? right) => NativeClientPath.TryNormalize(left, out _)
        && NativeClientPath.TryNormalize(right, out _) && ClientPathKey(left) == ClientPathKey(right);

    internal static bool IsAmbiguousLegacyPath(string? path) => path?.StartsWith('/') == true && path.Contains('\\');

    private static bool AppliesImportMapping(TorrentInfo torrent, PathMappingConfig mapping) =>
        NativeClientPath.MatchesPrefix(torrent.ContentPath, mapping.ClientPath)
        || NativeClientPath.MatchesPrefix(mapping.ClientPath, torrent.ContentPath)
        || NativeClientPath.MatchesPrefix(torrent.SavePath, mapping.ClientPath);

    private static bool EffectiveLegacyPathRisk(TorrentInfo torrent, TorrentClientInstanceConfig? settings) =>
        settings?.Maintenance.PathMappings.Any(mapping => IsAmbiguousLegacyPath(mapping.LocalPath) && AppliesImportMapping(torrent, mapping)) == true;

    private static bool IsPosixImportPath(string? path) => NativeClientPath.TryNormalize(path, out _) && !NativeClientPath.IsWindows(path);

    private static bool RequiresNativeSpelling(TorrentInfo torrent, TorrentClientInstanceConfig? settings, IEnumerable<string?> paths) =>
        NativeClientPath.IsWindows(torrent.SavePath) && (paths.Any(IsPosixImportPath)
            || settings?.Maintenance.PathMappings.Any(mapping => IsPosixImportPath(mapping.LocalPath) && AppliesImportMapping(torrent, mapping)) == true);

    private static bool SameNativeSpelling(TorrentInfo expected, TorrentInfo current) =>
        NativeClientPath.TryNormalize(expected.SavePath, out var save) && NativeClientPath.TryNormalize(current.SavePath, out var currentSave)
        && save == currentSave && NativeClientPath.TryNormalize(expected.ContentPath, out var root)
        && NativeClientPath.TryNormalize(current.ContentPath, out var currentRoot) && root == currentRoot;

    private static async Task<bool> LegacyRescuePathMatchesAsync(ITorrentClient client, TorrentClientInstanceConfig? settings,
        TorrentInfo torrent, ImportRescueReceipt receipt, CancellationToken ct)
    {
        if (!receipt.MatchesTorrentScope(torrent) || settings == null) return false;
        var files = await client.GetTorrentFilesAsync(torrent.Hash, ct);
        if (files.Count is 0 or > 10000) return false;
        var paths = new PathMappingService();
        var matched = 0;
        foreach (var file in files)
        {
            if (!TryImportFilePath(torrent, file.Name, out _, out var remote)
                || !NativeClientPath.MatchesPrefix(remote, torrent.ContentPath)) return false;
            var mapped = paths.Resolve(remote, settings.Maintenance.PathMappings);
            if (!ImportPathEquals(receipt.Path, remote) && !ImportPathEquals(receipt.Path, mapped.LocalPath)) continue;
            if (file.Progress != 1 || mapped.LocalPath == null || mapped.LocalRoot == null
                || paths.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot, true) != null
                || new FileInfo(mapped.LocalPath) is not { Exists: true } info || info.Length != file.Size) return false;
            matched++;
        }
        var current = await client.GetTorrentAsync(torrent.Hash, ct);
        return matched == 1 && ImportSourceMatches(torrent, current, requireComplete: true)
            && (!RequiresNativeSpelling(torrent, settings, [receipt.Path]) || SameNativeSpelling(torrent, current!));
    }

    private static async Task<bool> LegacyRescueAllowsRemovalAsync(TorrentarrDbContext db, ITorrentClient client,
        TorrentarrConfig config, TorrentInfo torrent, CancellationToken ct)
    {
        var key = ImportRescueReceipt.Key(torrent);
        var saved = db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data);
        var json = await saved.SingleOrDefaultAsync(ct);
        if (json == null) return true;
        var receipt = ImportRescueReceipt.Parse(json);
        if (receipt.NativePathKeys || receipt.Stage != "confirmed" || receipt.AddedOn != torrent.AddedOn) return true;
        var settings = config.GetTorrentClient(torrent.ClientInstanceId);
        return !receipt.LegacyPathRisk(torrent) && !EffectiveLegacyPathRisk(torrent, settings)
            && await LegacyRescuePathMatchesAsync(client, settings, torrent, receipt, ct)
            && json == await saved.SingleOrDefaultAsync(ct);
    }

    private static bool TryImportFilePath(TorrentInfo torrent, string name, out string relative, out string path)
    {
        path = "";
        // The filters historically interpret a backslash as a directory separator. Do not select or exclude such POSIX names.
        return NativeClientPath.TryNormalizeRelative(name, NativeClientPath.IsWindows(torrent.SavePath), out relative)
            && !relative.Contains('\\') && !relative.Contains(':') && NativeClientPath.TryJoin(torrent.SavePath, relative, out path);
    }

    private static string? AppendImportPath(string destination, string relative)
    {
        if (relative.Length == 0) return QueuePayloadPath(destination);
        if (NativeClientPath.IsWindows(destination) && relative.Split('/').Any(part => part.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0
            || part.EndsWith('.') || part.EndsWith(' '))) return null;
        return NativeClientPath.TryJoin(destination, relative, out var translated) ? QueuePayloadPath(translated) : null;
    }

    private static string? TranslateImportPath(string path, string source, string destination)
    {
        if (!NativeClientPath.TryNormalize(path, out var raw) || !NativeClientPath.TryNormalize(source, out var root)
            || !NativeClientPath.MatchesPrefix(path, source)) return null;
        var relative = raw[root.Length..].TrimStart('/');
        return AppendImportPath(destination, relative);
    }

    internal sealed record RescueFile(JObject File, JObject Candidate, string LocalPath, string LocalRoot, long Size, long Modified);
    private sealed record RescueOwnedFile(TorrentFileRecord File, string? LocalPath, string? LocalRoot);
    internal static RescueFile? PrepareRescueFile(TorrentInfo torrent, QueueItem queue, TorrentConfig policy,
        IReadOnlyList<PathMappingConfig> mappings, IReadOnlyList<TorrentFileRecord> files, JArray preview, SharedFileFilterService.View? filters, CancellationToken ct = default)
    {
        if (preview.Count > 1000 || policy.SharedFileFilters.Count > 0 && filters?.Available != true
            || preview.Any(item => item is not JObject resource || resource["path"]?.Type != JTokenType.String
                || string.IsNullOrWhiteSpace(resource["path"]!.Value<string>()))) return null;
        var paths = new PathMappingService();
        var matcher = new FileFilterMatcher(policy);
        var eligible = new Dictionary<string, RescueOwnedFile>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryImportFilePath(torrent, file.Name, out var name, out var path)) return null;
            if (matcher.LocalReason(name) != null || filters?.Match(name) != null) continue;
            var mapping = paths.Resolve(path, mappings);
            var mappedFile = new RescueOwnedFile(file, mapping.LocalPath, mapping.LocalRoot);
            foreach (var alias in new[] { path, mapping.LocalPath }.OfType<string>())
            {
                var key = ClientPathKey(alias);
                if (eligible.TryGetValue(key, out var existing) && existing != mappedFile) return null;
                eligible[key] = mappedFile;
            }
        }
        var candidates = preview.OfType<JObject>().Where(item => eligible.ContainsKey(ClientPathKey(item["path"]?.Value<string>()))).ToArray();
        if (candidates.Length != 1) return null;
        var candidate = candidates[0];
        var candidatePath = ClientPathKey(candidate["path"]?.Value<string>());
        if (candidate["path"]?.Value<string>() is not { } rawCandidate || !NativeClientPath.MatchesPrefix(rawCandidate, queue.OutputPath)) return null;
        if (ArrQueuePaging.HasAmbiguousFields(candidate) || queue.MovieId is not (> 0 and var movieId) || !ExactMedia(candidate["movie"], movieId)
            || !ExactOptionalField(candidate, "movieFileId") || !ArrCatalogInventory.OptionalInteger(candidate["movieFileId"], 0)
            || FormatInteger(candidate["movieFileId"]) > 0 || candidate["downloadId"]?.Type != JTokenType.String
            || !string.Equals(candidate["downloadId"]?.Value<string>(), torrent.Hash, StringComparison.OrdinalIgnoreCase)
            || candidate["rejections"] is not JArray { Count: 0 } || candidate["quality"] is not JObject quality || ArrQueuePaging.HasAmbiguousFields(quality)
            || quality["quality"] is not JObject qualityType || ArrQueuePaging.HasAmbiguousFields(qualityType)
            || FormatInteger(qualityType["id"]) is not > 0 || candidate["languages"] is not JArray { Count: > 0 }) return null;
        var owned = eligible[candidatePath];
        if (owned.File.Progress is not >= 1 || owned.LocalPath == null || owned.LocalRoot == null
            || paths.ValidateLocalPath(owned.LocalPath, owned.LocalRoot, true) != null) return null;
        var info = new FileInfo(owned.LocalPath);
        if (!info.Exists || info.Length <= 0 || owned.File.Size <= 0 || info.Length != owned.File.Size
            || candidate["size"] is not JValue { Type: JTokenType.Integer, Value: long size } || size != info.Length) return null;
        var payload = new JObject
        {
            ["path"] = candidate["path"]!.DeepClone(),
            ["movieId"] = queue.MovieId,
            ["downloadId"] = candidate["downloadId"]!.DeepClone(),
            ["quality"] = candidate["quality"]!.DeepClone(),
            ["languages"] = candidate["languages"]!.DeepClone()
        };
        foreach (var field in new[] { "releaseGroup", "folderName", "indexerFlags" })
            if (candidate[field] != null) payload[field] = candidate[field]!.DeepClone();
        return new(payload, candidate, info.FullName, owned.LocalRoot, info.Length, info.LastWriteTimeUtc.Ticks);
    }
}

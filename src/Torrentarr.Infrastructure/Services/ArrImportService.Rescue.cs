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

internal sealed record ImportRescuePayload(int Index, string NativePath, string LocalPath, string LocalRoot, long Size, long Modified);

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
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? SubmissionId { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? Instance { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? CommandId { get; set; }
    public string Stage { get; set; } = "";
    public bool NativePathKeys { get; set; }
    public ImportRescuePayload? Payload { get; set; }
    internal static string Key(TorrentInfo torrent) => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "import-rescue");
    internal static ImportRescueReceipt Parse(string data)
    {
        var receipt = JsonConvert.DeserializeObject<ImportRescueReceipt>(data);
        if (receipt == null || receipt.Stage is not ("pending" or "confirmed" or "unconfirmed" or "clear")
            || receipt.AddedOn <= 0 || receipt.MovieId <= 0 || receipt.SubmittedAt is <= 0 or > 253402300799
            || receipt.SubmissionId != null && (!Guid.TryParseExact(receipt.SubmissionId, "N", out var submission) || submission == Guid.Empty)
            || receipt.ClientEndpointBinding is { } binding && (binding.Length != 64 || !binding.All(Uri.IsHexDigit))
            || string.IsNullOrWhiteSpace(receipt.Server) || receipt.Server.Length != 64 || !receipt.Server.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(receipt.OwnerCategory) || string.IsNullOrWhiteSpace(receipt.Path) || string.IsNullOrWhiteSpace(receipt.ContentPath)
            || string.IsNullOrWhiteSpace(receipt.SavePath)
            || receipt.Payload is { } payload && (payload.Index < 0 || payload.Size <= 0 || payload.Modified <= 0
                || !NativeClientPath.MatchesPrefix(payload.NativePath, receipt.ContentPath)
                || !NativeClientPath.MatchesPrefix(payload.LocalPath, payload.LocalRoot)
                || !ArrImportService.ImportPathEquals(receipt.Path, payload.NativePath) && !ArrImportService.ImportPathEquals(receipt.Path, payload.LocalPath)))
            throw new InvalidDataException("Stored import rescue evidence is incomplete; preserving its claim.");
        return receipt;
    }

    internal bool MatchesTorrentScope(TorrentInfo torrent) => AddedOn == torrent.AddedOn
        && string.Equals(ClientEndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal)
        && ArrImportService.ImportPathEquals(ContentPath, torrent.ContentPath)
        && ArrImportService.ImportPathEquals(SavePath, torrent.SavePath);

    internal bool LegacyPathRisk(TorrentInfo torrent) => !NativePathKeys && new[] { Path, SavePath, ContentPath, torrent.SavePath, torrent.ContentPath }
        .Any(ArrImportService.IsAmbiguousLegacyPath);

    private static bool HasCurrentConfirmedPlan(TorrentarrDbContext db, TorrentInfo torrent, ImportRescueReceipt rescue)
    {
        foreach (var data in ImportReceiptScope.Rows(db, torrent, "import-plan").Select(row => row.Data).ToArray())
        {
            try
            {
                var plan = ImportPlanReceipt.Parse(data);
                if (plan.Server != rescue.Server || plan.Type != "radarr") continue;
                if (plan.State == "confirmed" && !plan.LegacyPathRisk(torrent) && !plan.RequiresConfirmedNativeMigration(torrent) && plan.AddedOn == torrent.AddedOn
                    && string.Equals(plan.ClientEndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal)
                    && plan.Client.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                    && plan.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)
                    && ArrImportService.ImportPathEquals(plan.ContentPath, torrent.ContentPath)
                    && ArrImportService.ImportPathEquals(plan.SavePath, torrent.SavePath)) return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
        }
        return false;
    }

    internal static bool BlocksRemoval(TorrentarrDbContext db, TorrentInfo torrent, TorrentRemovalIntent intent,
        bool allowUnconfirmedImport = false, bool configuredQueueRejection = false, bool mediaRejection = false)
    {
        if (ImportPlanReceipt.BlocksRemoval(db, torrent, intent, allowUnconfirmedImport, configuredQueueRejection, mediaRejection)
            || ImportReceiptScope.HasConflictingLegacyRows(db, torrent, "import-rescue")) return true;
        var failed = intent is TorrentRemovalIntent.StalledDownload or TorrentRemovalIntent.RejectedByAllowlist or TorrentRemovalIntent.RejectedByCustomFormat or TorrentRemovalIntent.UnregisteredDownload or TorrentRemovalIntent.RedundantUnprotectedDownload;
        foreach (var data in ImportReceiptScope.Rows(db, torrent, "import-rescue").Select(row => row.Data).ToArray())
        {
            ImportRescueReceipt receipt;
            try { receipt = Parse(data); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
            if (receipt.Stage == "confirmed" && receipt.AddedOn == torrent.AddedOn && (!receipt.MatchesTorrentScope(torrent) || receipt.LegacyPathRisk(torrent)))
            {
                // Only a modern receipt from this Arr endpoint can supersede the hold.
                if (failed || !HasCurrentConfirmedPlan(db, torrent, receipt)) return true;
                continue;
            }
            if (receipt.Stage == "pending" || receipt.AddedOn == torrent.AddedOn && receipt.Stage == "confirmed" && failed) return true;
        }
        return false;
    }
}

public partial class ArrImportService
{
    internal const string RadarrIdMatchWarning = "Found matching movie via grab history, but release was matched to movie by ID. Manual Import required.";
    private static bool SupportedRescue(QueueItem item) => item.Id > 0 && item.MovieId > 0 && item.SizeLeft == 0
        && string.Equals(item.Status, "completed", StringComparison.OrdinalIgnoreCase)
        && string.Equals(item.TrackedDownloadStatus, "warning", StringComparison.OrdinalIgnoreCase)
        && string.Equals(item.TrackedDownloadState, "importBlocked", StringComparison.OrdinalIgnoreCase)
        && item.StatusMessages?.Any(message => message.Title == RadarrIdMatchWarning
            || message.Messages?.Contains(RadarrIdMatchWarning) == true) == true;

    private async Task<QueueItem[]> ReadLegacyRescueQueueAsync(RadarrClient client, TorrentInfo torrent, CancellationToken ct,
        bool requireUnambiguousHash = false, HashSet<HistoryInventoryEntry>? historyInventory = null)
    {
        var rows = await ReadAttributedImportQueueAsync(client, torrent, ct, requireUnambiguousHash, historyInventory);
        foreach (var row in rows.Cast<JObject>())
        {
            if (!ExactOptionalField(row, "movieId") || !ArrCatalogInventory.OptionalInteger(row["movieId"], 0)
                || !ExactOptionalField(row, "sizeleft") || row["sizeleft"] is { Type: not JTokenType.Null } left
                    && (left is not JValue { Type: JTokenType.Integer, Value: long bytes } || bytes < 0)
                || !ExactOptionalField(row, "statusMessages") || !ValidWarningMessages(row["statusMessages"]))
                throw new IOException("Arr rescue queue lacks exact movie, completion or warning evidence.");
        }
        return rows.Cast<JObject>().Select(row => row.ToObject<QueueItem>() ?? throw new IOException("Invalid Arr rescue queue row.")).ToArray();
    }

    private static bool ValidWarningMessages(JToken? token) => token == null || token.Type == JTokenType.Null
        || token is JArray messages && messages.All(item => item is JObject message && !ArrQueuePaging.HasAmbiguousFields(message)
            && ExactOptionalField(message, "title") && message["title"] is not { Type: not (JTokenType.Null or JTokenType.String) }
            && ExactOptionalField(message, "messages") && (message["messages"] is null or { Type: JTokenType.Null }
                || message["messages"] is JArray details && details.All(detail => detail.Type == JTokenType.String)));

    private static bool SameRescueQueue(QueueItem expected, QueueItem current, TorrentInfo torrent, IReadOnlyList<PathMappingConfig> mappings) =>
        expected.Id == current.Id && expected.MovieId == current.MovieId && SupportedRescue(current)
        && string.Equals(expected.DownloadId, current.DownloadId, StringComparison.Ordinal)
        && string.Equals(expected.DownloadClient, current.DownloadClient, StringComparison.Ordinal)
        && ImportPathEquals(expected.OutputPath, current.OutputPath) && RescueOutputMatches(torrent, current.OutputPath, mappings)
        && JToken.DeepEquals(JToken.FromObject(expected.StatusMessages ?? []), JToken.FromObject(current.StatusMessages ?? []));

    public async Task<ImportRescueOutcome> TryRescueImportAsync(TorrentInfo torrent, string category, CancellationToken ct = default)
    {
        if (torrent.IsAutomationExcluded()) return ImportRescueOutcome.NotApplicable;
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        if (!_config.IsOperationCurrent()) return ImportRescueOutcome.Pending;
        var plan = await ReconcileImportPlanAsync(torrent, category, ct);
        if (plan.HasValue) return plan.Value;
        // A bound imported flag written before external plans were persisted needs current proof,
        // not another blind import or removal based on that old boolean.
        if (await NeedsImportProofAsync(_dbContext, _config, torrent, ct))
        {
            var legacy = await TryRescueImportCoreAsync(torrent, category, allowSubmission: false, allowMissing: false, ct);
            if (legacy != ImportRescueOutcome.NotApplicable) return legacy;
            var status = await ReadImportStatusAsync(torrent, category, DateTimeOffset.UnixEpoch, ct);
            if (status.Imported) return status.SourceHeld ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Confirmed;
            return await ReconcileImportPlanAsync(torrent, category, ct) ?? ImportRescueOutcome.Pending;
        }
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
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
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
                var remainder = row.Key[(clientName.Length + 1)..];
                var separator = remainder.IndexOf('|');
                if (separator <= 0) throw new InvalidDataException("Invalid import rescue receipt key.");
                var hash = remainder[..separator];
                var receipt = ImportRescueReceipt.Parse(row.Data);
                var identity = new TorrentInfo
                {
                    ClientInstanceId = clientName,
                    Hash = hash,
                    AddedOn = receipt.AddedOn,
                    EndpointBinding = receipt.ClientEndpointBinding
                };
                if (row.Key != ImportRescueReceipt.Key(identity)
                    && row.Key != ImportReceiptScope.Key(identity, receipt.Server, "radarr", "import-rescue"))
                    throw new InvalidDataException("Import rescue receipt key does not match its saved Arr scope.");
                if (ImportReceiptScope.HasConflictingLegacyScope(_dbContext, identity, arr, "import-rescue")
                    || ImportReceiptScope.ResolveKey(_dbContext, identity, arr, "import-rescue") != row.Key
                    || MaintenancePersistence.ReadRaw(_dbContext, row.Key) != row.Data)
                    throw new InvalidDataException("Conflicting or changed import rescue receipts; preserving both claims.");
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
                    var current = await client.GetTorrentAsync(hash, budget.Token);
                    if (current != null) current.ClientInstanceId = clientName;
                    if (current != null && !current.IsAutomationExcluded() && ReferenceEquals(_qbitManager.GetClient(clientName), client)
                        && receipt.MatchesTorrentScope(current) && !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, current))
                        await TryRescueImportCoreAsync(current, category, allowSubmission: false, allowMissing: false, budget.Token);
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
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr)) return ImportRescueOutcome.NotApplicable;
        var settings = _config.GetTorrentClient(torrent.ClientInstanceId);
        var key = ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-rescue");
        var previous = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct);

        var issue = new OperationalIssueReport("import.rescue", "automation", "Import rescue needs attention",
            "A supported import rescue is pending or could not be verified. Competing failed outcomes are held.",
            "Review Arr import history, its queue, and the mapped payload before changing failure policy.",
            ArrInstance: instance, ClientInstance: torrent.ClientInstanceId, SubjectType: "torrent", SubjectId: torrent.Hash.ToUpperInvariant());
        if (ImportReceiptScope.HasConflictingLegacyScope(_dbContext, torrent, arr, "import-rescue"))
        {
            if (_issues != null) await _issues.ReportAsync(issue with { Impact = "Conflicting historical and scoped import rescues are retained; neither claim is replayed." }, ct);
            return ImportRescueOutcome.Pending;
        }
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
        var sameHistoricalIntegration = sameBinding && arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
            && receipt.AddedOn == torrent.AddedOn && receipt.Server == ArrActivityTracking.ServerKey(arr);
        var sameEpoch = sameHistoricalIntegration && receipt.OwnerCategory == ownerCategory;
        var sameDownload = sameEpoch && receipt.MatchesTorrentScope(torrent);
        var confirmed = sameDownload && receipt.Stage == "confirmed";
        var legacyPathRisk = receipt.LegacyPathRisk(torrent) || !receipt.NativePathKeys && EffectiveLegacyPathRisk(torrent, settings);
        var needsPayloadRebind = !receipt.NativePathKeys || receipt.Payload == null || legacyPathRisk;
        ImportRescuePayload? verifiedPayload = null;
        var receiptSpelling = RequiresNativeSpelling(torrent, settings, [receipt.Path]);
        using var timeout = _config.BeginCycle(ct, TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        async Task<ImportRescueOutcome> HistoricalHeldAsync()
            => previous != null && _config.IsOperationCurrent() && await ImportReceiptIsCurrentAsync(key, previous, ct)
                ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Pending;
        async Task<(ImportPayloadProof Proof, ImportRescuePayload? Payload)> CurrentPayloadAsync(Action? observeNewSelectedMedia = null)
        {
            if (_qbitManager.GetClient(torrent.ClientInstanceId) is not { } nativeClient) return (ImportPayloadProof.Unavailable, null);
            var newMedia = false;
            var proof = await ReadLegacyRescuePayloadAsync(_dbContext, nativeClient, settings, torrent, receipt, arr.Torrent, _sharedFilters, token, () => newMedia = true);
            if (!_config.IsOperationCurrent() || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), nativeClient)
                || !await ImportReceiptIsCurrentAsync(key, previous!, token)) return (ImportPayloadProof.Unavailable, null);
            if (newMedia) observeNewSelectedMedia?.Invoke();
            return proof;
        }
        async Task<bool> PayloadStillVerifiedAsync()
        {
            if (allowMissing) return !needsPayloadRebind;
            var (proof, payload) = await CurrentPayloadAsync();
            return proof == ImportPayloadProof.Matches && payload != null && verifiedPayload != null
                && SameRescuePayload(verifiedPayload, payload, receiptSpelling);
        }
        try
        {
            // A legacy import claim may already have dispatched; never start a fresh rescue solely because its scope is unknown.
            if (!sameDownload && await TorrentLibraryIdentity.UnverifiedImportRows(_dbContext, torrent).AsNoTracking().AnyAsync(token))
                return ImportRescueOutcome.Pending;
            if (!confirmed && receipt.Stage == "confirmed" && sameHistoricalIntegration)
                return await HistoricalHeldAsync();
            if (!confirmed && receipt.Stage == "confirmed" && receipt.AddedOn == torrent.AddedOn
                && await TorrentLibraryIdentity.BoundRows(_dbContext, torrent, _config).AsNoTracking().AnyAsync(row =>
                    row.Imported || row.ImportSubmittedAt.HasValue || row.AutoDeletePendingAddedOn.HasValue, token))
                return ImportRescueOutcome.Pending;
            if (!confirmed && !allowSubmission && receipt.Stage != "pending") return ImportRescueOutcome.NotApplicable;
            if (!confirmed && receipt.Stage != "pending" && (!arr.Torrent.RescueBlockedImports || !arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)))
                return ImportRescueOutcome.NotApplicable;

            if (receipt.Stage == "pending" && (!sameBinding || receipt.Server != ArrActivityTracking.ServerKey(arr)
                || receipt.OwnerCategory != ownerCategory || !arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)))
            {
                if (_issues != null) await _issues.ReportAsync(issue with { Impact = "The pending rescue belongs to an unverified or previous torrent endpoint, Arr server, or category configuration. Its claim is preserved until its original scope can be verified." }, token);
                return ImportRescueOutcome.Pending;
            }
            if (sameDownload && receipt.Stage is "pending" or "confirmed")
            {
                if (allowMissing)
                {
                    // A missing download cannot supply whole-payload proof for an older, single-path receipt.
                    if (needsPayloadRebind) return ImportRescueOutcome.Pending;
                }
                else
                {
                    if (confirmed && !needsPayloadRebind && !await RescueTorrentUnchangedAsync(torrent, token, requireNativeSpelling: receiptSpelling))
                        return await HistoricalHeldAsync();
                    var newMedia = false;
                    var (proof, payload) = await CurrentPayloadAsync(() => newMedia = true);
                    if (confirmed && receipt.Payload != null && proof != ImportPayloadProof.Matches)
                        return proof == ImportPayloadProof.Changed && newMedia ? ImportRescueOutcome.PayloadChanged
                            : await HistoricalHeldAsync();
                    if (proof != ImportPayloadProof.Matches || payload == null) return ImportRescueOutcome.Pending;
                    verifiedPayload = payload;
                }
            }
            else if (receipt.Stage == "pending") return ImportRescueOutcome.Pending;
            if (confirmed && !needsPayloadRebind)
            {
                if (allowMissing)
                    return await RescueTorrentUnchangedAsync(torrent, token, requireMissing: true, requireNativeSpelling: receiptSpelling)
                        && _config.IsOperationCurrent() ? ImportRescueOutcome.Confirmed : ImportRescueOutcome.Pending;
                using var observedClient = new RadarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify);
                var queueHeld = (await ReadLegacyRescueQueueAsync(observedClient, torrent, token, requireUnambiguousHash: true)).Length > 0
                    || await RescueImportActiveAsync(observedClient, instance, receipt, torrent, token);
                if (!_config.IsOperationCurrent() || !await ImportReceiptIsCurrentAsync(key, previous!, token)) return ImportRescueOutcome.Pending;
                return queueHeld ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Confirmed;
            }
            using var client = new RadarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify);
            var queueInventory = new HashSet<HistoryInventoryEntry>();
            var matching = await ReadLegacyRescueQueueAsync(client, torrent, token,
                requireUnambiguousHash: receipt.Stage == "pending" || confirmed && needsPayloadRebind, historyInventory: queueInventory);
            var now = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
            if (receipt.Stage == "pending" || confirmed && needsPayloadRebind)
            {
                // Legacy reconciliation requires unambiguous hash history, not merely an empty owned queue.
                if (sameDownload)
                {
                    var since = DateTimeOffset.FromUnixTimeSeconds(receipt.SubmittedAt);
                    var history = await ArrActivityCollector.ReadAsync(arr,
                        $"history/since?date={Uri.EscapeDataString(since.ToString("O"))}&eventType=3", token, ArrEvidenceJson.HistoryForDownload(torrent.Hash));
                    var operation = new ArrActivityOperation { Type = "radarr", DownloadId = torrent.Hash, SubmittedAt = receipt.SubmittedAt };
                    var historyObservedAt = _rescueClock.GetUtcNow();
                    if (history.Any(item => ArrActivityCollector.PositiveImport(item, operation, historyObservedAt)
                        && ArrActivityCollector.NativeHistoryId(item["movieId"]) == receipt.MovieId
                        && ImportPathEquals(item["data"]!["droppedPath"]!.Value<string>(), receipt.Path)) && matching.Length == 0
                        && !await RescueImportActiveAsync(client, instance, receipt, torrent, token)
                        && await RescueTorrentUnchangedAsync(torrent, token, requireMissing: allowMissing, requireNativeSpelling: receiptSpelling)
                        && await PayloadStillVerifiedAsync())
                    {
                        // A missing-torrent scan does not revisit confirmed receipts. Publish both records together.
                        await using var completion = allowMissing ? await _dbContext.Database.BeginTransactionAsync(token) : null;
                        receipt.Stage = "confirmed";
                        if (!allowMissing)
                        {
                            receipt.NativePathKeys = true;
                            receipt.Payload = verifiedPayload;
                        }
                        if (!await StoreRescueAsync(key, receipt, previous, token)) return ImportRescueOutcome.Pending;
                        if (completion != null)
                        {
                            _ = TorrentLibraryIdentity.UniqueRows(_dbContext, torrent.Hash, torrent.ClientInstanceId);
                            await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                                UPDATE torrentlibrary SET imported = 1, importsubmittedat = NULL
                                WHERE hash = {torrent.Hash} COLLATE NOCASE AND torrentarr_client_id_equals(qbitinstance, {torrent.ClientInstanceId})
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
                if (confirmed || needsPayloadRebind || now - receipt.SubmittedAt < 15 * 60) return ImportRescueOutcome.Pending;
                if (!await RescueTorrentUnchangedAsync(torrent, token, requireMissing: allowMissing, requireNativeSpelling: receiptSpelling)) return ImportRescueOutcome.Pending;
                if (matching.Any(item => string.Equals(item.TrackedDownloadState, "importing", StringComparison.OrdinalIgnoreCase)))
                    return ImportRescueOutcome.Pending;
                if (await RescueImportActiveAsync(client, instance, receipt, torrent, token) || !await PayloadStillVerifiedAsync())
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
            if (!CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, torrent) || torrent.AddedOn <= 0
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
            if (queueInventory.Count > 0 && !ObserveHistoryInventory(queueInventory, files)) return ImportRescueOutcome.Pending;
            var preview = await client.GetManualImportsAsync(matching[0].DownloadId!, token);
            var prepared = PrepareRescueFile(_dbContext, torrent, matching[0], arr.Torrent, settings.Maintenance.PathMappings, files, preview, filters, token);
            if (prepared == null || !await VerifyRescueMediaAsync(torrent, arr, files, prepared, filters, token))
                return ImportRescueOutcome.NotApplicable;
            var freshQueue = await ReadLegacyRescueQueueAsync(client, torrent, token, historyInventory: queueInventory);
            if (freshQueue.Length != 1 || !SameRescueQueue(matching[0], freshQueue[0], torrent, settings.Maintenance.PathMappings))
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
                    var refreshed = PrepareRescueFile(_dbContext, torrent, freshQueue[0], arr.Torrent, settings.Maintenance.PathMappings,
                        files, await client.GetManualImportsAsync(freshQueue[0].DownloadId!, token), filters, token);
                    var profile = await ReadFormatProfileAsync(Read, current);
                    if (refreshed == null || !await VerifyRescueMediaAsync(torrent, arr, files, refreshed, filters, token)
                        || !JToken.DeepEquals(prepared.File, refreshed.File)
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
                SubmissionId = Guid.NewGuid().ToString("N"),
                Instance = instance,
                Stage = "pending",
                NativePathKeys = true,
                Payload = RescuePayload(prepared)
            };
            await using (var transaction = await _dbContext.Database.BeginTransactionAsync(token))
            {
                if (FailedTorrentReceipt.BlocksRemoval(_dbContext, torrent)
                    || ImportReceiptScope.OtherUnsettled(_dbContext, torrent, key)
                    || !await StoreRescueAsync(key, claim, previous, token)) return ImportRescueOutcome.Pending;
                await transaction.CommitAsync(token);
            }
            var claimed = JsonConvert.SerializeObject(claim);
            using var clientActivity = ArrActivityTracking.ForClient(torrent.ClientInstanceId);
            using var activity = ArrActivityTracking.Begin(_dbContext, _logger, instance, arr, "import", torrent.Hash,
                torrentAddedOn: torrent.AddedOn, clientEndpointBinding: torrent.EndpointBinding,
                peerServers: ArrCommandIncarnation.PeerServerKeys(arr, ArrCommandIncarnation.PeerSettings(_config, arr)));
            CommandResponse? command;
            var dispatched = false;
            try
            {
                bool CurrentPolicy() => _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                    && CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, torrent)
                    && ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), torrentClient);
                if (!CurrentPolicy() || !await ImportReceiptIsCurrentAsync(key, claimed, token)
                    || !await RescueTorrentUnchangedAsync(torrent, token, requireNativeSpelling: strictSpelling))
                    throw new MutationNotDispatchedException("Configuration or torrent endpoint changed before import rescue dispatch.");
                var dispatchQueue = await ReadLegacyRescueQueueAsync(client, torrent, token, historyInventory: queueInventory);
                if (dispatchQueue.Length != 1 || !SameRescueQueue(freshQueue[0], dispatchQueue[0], torrent, settings.Maintenance.PathMappings)
                    || await HasUnfinishedImportCommandAsync(client, torrent.Hash, token))
                    throw new MutationNotDispatchedException("Arr rescue queue or command changed before dispatch.");
                // The old local file can still exist after the client renames or deselects its file.
                var currentFiles = await torrentClient.GetTorrentFilesAsync(torrent.Hash, token);
                if (!CurrentPolicy() || !await ImportReceiptIsCurrentAsync(key, claimed, token)
                    || queueInventory.Count > 0 && !ObserveHistoryInventory(queueInventory, currentFiles))
                    throw new MutationNotDispatchedException("Import rescue claim or native file inventory changed during file verification.");
                var current = await torrentClient.GetTorrentAsync(torrent.Hash, token);
                if (!ImportSourceMatches(torrent, current, requireComplete: true) || strictSpelling && !SameNativeSpelling(torrent, current!))
                    throw new MutationNotDispatchedException("Torrent changed before import rescue dispatch.");
                var currentPrepared = PrepareRescueFile(_dbContext, current!, dispatchQueue[0], arr.Torrent, settings.Maintenance.PathMappings,
                    currentFiles, preview, _sharedFilters?.Capture(arr.Torrent), token);
                if (!CurrentPolicy() || currentPrepared == null || !SameRescueSelection(prepared, currentPrepared, strictSpelling)
                    || !await VerifyRescueMediaAsync(current!, arr, currentFiles, currentPrepared, _sharedFilters?.Capture(arr.Torrent), token))
                    throw new MutationNotDispatchedException("Native file selection or payload changed before import rescue dispatch.");
                token.ThrowIfCancellationRequested();
                dispatched = true;
                using var submission = ArrActivityTracking.ForSubmission(claim.SubmissionId!, claim.SubmittedAt, "ManualImport");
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
            if (command?.Id is > 0)
            {
                claim.CommandId = command.Id;
                // Record only metadata about this already-dispatched claim; a lost CAS never authorizes replay.
                await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claimed, JsonConvert.SerializeObject(claim));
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
            if (!allowMissing && confirmed && !needsPayloadRebind)
            {
                try { return await HistoricalHeldAsync(); }
                catch (Exception error) when (error is JsonException or InvalidDataException or System.Data.Common.DbException) { }
            }
            return ImportRescueOutcome.Pending;
        }
    }

    private async Task<bool> RescueImportActiveAsync(RadarrClient client, string instance, ImportRescueReceipt receipt,
        TorrentInfo torrent, CancellationToken token)
    {
        ClientIdentityQuery.Prepare(_dbContext);
        var knownCommands = await _dbContext.ArrActivityOperations.AsNoTracking()
            .Where(operation => operation.Instance == instance && operation.Server == receipt.Server && operation.Type == "radarr"
                && ClientIdentityQuery.Matches(operation.ClientInstance, torrent.ClientInstanceId) && operation.DownloadId == torrent.Hash.ToUpperInvariant()
                && operation.Kind == "import" && operation.SubmittedAt >= receipt.SubmittedAt
                && (receipt.SubmissionId == null || operation.SubmissionId == receipt.SubmissionId)
                && (operation.TorrentAddedOn == null || operation.TorrentAddedOn == torrent.AddedOn)
                && (operation.ClientEndpointBinding == null || operation.ClientEndpointBinding == torrent.EndpointBinding))
            .Select(operation => operation.CommandId).ToListAsync(token);
        var commands = ArrCommandInventory.Validate(await ((IArrImportClient)client).ReadImportAsync("command", token));
        // A contradictory native name or timestamp cannot prove an active receipt is settled.
        // The durable receipt also retains its ID when optional activity persistence failed.
        return HasUnfinishedImportCommand(commands, torrent.Hash) || commands.Cast<JObject>().Any(command =>
            ArrCommandInventory.IsActive(command["status"]!.Value<string>()) &&
            (receipt.CommandId == command["id"]!.Value<int>() || knownCommands.Contains(command["id"]!.Value<int>())));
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

    private static async Task<(ImportPayloadProof Proof, ImportRescuePayload? Payload)> ReadLegacyRescuePayloadAsync(
        TorrentarrDbContext db, ITorrentClient client, TorrentClientInstanceConfig? settings, TorrentInfo torrent, ImportRescueReceipt receipt,
        TorrentConfig policy, SharedFileFilterService? sharedFilters, CancellationToken ct, Action? observeNewSelectedMedia = null)
    {
        if (!receipt.MatchesTorrentScope(torrent) || settings == null) return (ImportPayloadProof.Unavailable, null);
        var files = await client.GetTorrentFilesAsync(torrent.Hash, ct);
        var current = await client.GetTorrentAsync(torrent.Hash, ct);
        var strictSpelling = RequiresNativeSpelling(torrent, settings, [receipt.Path]);
        if (!ImportSourceMatches(torrent, current, requireComplete: true) || strictSpelling && !SameNativeSpelling(torrent, current!)
            || !TryReadSelectedRescueFiles(db, current!, policy, settings.Maintenance.PathMappings, files, sharedFilters?.Capture(policy), ct, out var selected))
            return (ImportPayloadProof.Unavailable, null);
        // The imported native index survives a rename or mapping change. Other selected
        // media require their own Arr evidence, even if the old file was deselected.
        var oldIndexPresent = receipt.Payload is { } saved && files.Any(existing => existing.Index == saved.Index);
        if (receipt.Payload is { } prior && selected.Any(file => file.File.Index != prior.Index
                && (oldIndexPresent || !ImportPathEquals(prior.NativePath, file.NativePath) && !ImportPathEquals(receipt.Path, file.NativePath)
                        && !ImportPathEquals(receipt.Path, file.LocalPath))))
        {
            observeNewSelectedMedia?.Invoke();
            return (ImportPayloadProof.Changed, null);
        }
        if (selected.Count != 1) return (ImportPayloadProof.Changed, null);
        var owned = selected[0];
        if (owned.File.Progress != 1 || owned.LocalPath == null || owned.LocalRoot == null
            || new PathMappingService().ValidateLocalPath(owned.LocalPath, owned.LocalRoot, true) != null
            || new FileInfo(owned.LocalPath) is not { Exists: true } info || info.Length <= 0 || info.Length != owned.File.Size)
            return (ImportPayloadProof.Unavailable, null);
        if (!ImportPathEquals(receipt.Path, owned.NativePath) && !ImportPathEquals(receipt.Path, owned.LocalPath))
            return (ImportPayloadProof.Changed, null);
        var observed = new ImportRescuePayload(owned.File.Index, owned.NativePath, info.FullName, owned.LocalRoot, info.Length, info.LastWriteTimeUtc.Ticks);
        return receipt.Payload != null && !SameRescuePayload(receipt.Payload, observed, strictSpelling)
            ? (ImportPayloadProof.Changed, null) : (ImportPayloadProof.Matches, observed);
    }

    private static async Task<bool> LegacyRescueAllowsRemovalAsync(TorrentarrDbContext db, ITorrentClient client,
        TorrentarrConfig config, TorrentInfo torrent, SharedFileFilterService? sharedFilters, string? originalCategory, CancellationToken ct,
        bool requireConfirmed = false, IReadOnlySet<string>? verifiedRadarrServers = null)
    {
        var saved = ImportReceiptScope.Rows(db, torrent, "import-rescue").OrderBy(row => row.Key);
        var observations = await saved.ToArrayAsync(ct);
        var settings = config.GetTorrentClient(torrent.ClientInstanceId);
        var category = CategoryRoutingHelper.ResolveProcessingCategory(config, originalCategory ?? torrent.Category, torrent.ClientInstanceId);
        var section = category == null ? null : CategoryRoutingHelper.FindArrForProcessingCategory(config, category);
        var routeConfirmed = false;
        foreach (var observation in observations)
        {
            var receipt = ImportRescueReceipt.Parse(observation.Data);
            if (receipt.Stage == "pending") return false;
            if (receipt.Stage != "confirmed" || receipt.AddedOn != torrent.AddedOn) continue;
            // A modern proof already validated in this same Arr endpoint can replace its legacy receipt,
            // but another integration's proof never clears this one.
            if (verifiedRadarrServers?.Contains(receipt.Server) == true) continue;
            var association = receipt.Instance ?? section;
            if (association == null || !config.ArrInstances.TryGetValue(association, out var arr) || !arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
                || receipt.Server != ArrActivityTracking.ServerKey(arr)
                || receipt.Instance == null && receipt.OwnerCategory != CategoryPathHelper.NormalizeCategory(arr.Category).ToUpperInvariant()
                || receipt.Payload == null || !receipt.NativePathKeys || receipt.LegacyPathRisk(torrent)) return false;
            var proof = await ReadLegacyRescuePayloadAsync(db, client, settings, torrent, receipt, arr.Torrent, sharedFilters, ct);
            if (proof.Proof != ImportPayloadProof.Matches) return false;
            routeConfirmed |= association == section;
        }
        return (!requireConfirmed || routeConfirmed) && config.IsOperationCurrent()
            && observations.Select(row => (row.Key, row.Data)).SequenceEqual((await saved.ToArrayAsync(ct)).Select(row => (row.Key, row.Data)));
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

    internal sealed record RescueFile(JObject File, JObject Candidate, int Index, string NativePath, int Priority,
        string LocalPath, string LocalRoot, long Size, long Modified);
    private sealed record RescueOwnedFile(TorrentFileRecord File, string NativePath, string? LocalPath, string? LocalRoot);

    private static ImportRescuePayload RescuePayload(RescueFile file) =>
        new(file.Index, file.NativePath, file.LocalPath, file.LocalRoot, file.Size, file.Modified);

    private static bool SameRescuePayload(ImportRescuePayload prepared, ImportRescuePayload current, bool strictSpelling) =>
        prepared.Index == current.Index && prepared.Size == current.Size && prepared.Modified == current.Modified
        && ImportPathEquals(prepared.NativePath, current.NativePath) && (!strictSpelling || prepared.NativePath == current.NativePath)
        && ImportPathEquals(prepared.LocalPath, current.LocalPath) && ImportPathEquals(prepared.LocalRoot, current.LocalRoot);

    private static bool SameRescueSelection(RescueFile prepared, RescueFile current, bool strictSpelling) =>
        prepared.Priority == current.Priority && SameRescuePayload(RescuePayload(prepared), RescuePayload(current), strictSpelling)
        && JToken.DeepEquals(prepared.File, current.File);

    private static bool TryReadSelectedRescueFiles(TorrentarrDbContext db, TorrentInfo torrent, TorrentConfig policy, IReadOnlyList<PathMappingConfig> mappings,
        IReadOnlyList<TorrentFileRecord> files, SharedFileFilterService.View? filters, CancellationToken ct, out List<RescueOwnedFile> selected)
    {
        selected = [];
        if (files.Count > 10000 || !TorrentInventoryService.HasUsableFiles(torrent, files)
            || policy.SharedFileFilters.Count > 0 && filters?.Available != true) return false;
        var byIndex = files.ToDictionary(file => file.Index);
        var held = new HashSet<int>();
        // An unmatched automation receipt is not evidence that a file was deselected by the user.
        // Leave legacy aliases for the priority reconciler to restore; never guess their identity here.
        foreach (var entry in SharedFileFilterPriorities.Read(db, torrent).Entries.Where(entry => entry.Priority > 0))
            if (!byIndex.TryGetValue(entry.Index, out var file) || !entry.Matches(file) || !held.Add(entry.Index)) return false;
        var paths = new PathMappingService();
        var matcher = new FileFilterMatcher(policy);
        var observed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryImportFilePath(torrent, file.Name, out var name, out var path)
                || !NativeClientPath.MatchesPrefix(path, torrent.ContentPath)) return false;
            var mapping = paths.Resolve(path, mappings);
            foreach (var alias in new[] { path, mapping.LocalPath }.OfType<string>())
            {
                var key = ClientPathKey(alias);
                if (key.Length == 0 || observed.TryGetValue(key, out var index) && index != file.Index) return false;
                observed[key] = file.Index;
            }
            // A newly allowed media file temporarily held by Torrentarr is still part of the payload.
            // Wait for native priority restoration before certifying the legacy single-file import.
            if (file.Priority == 0 && held.Contains(file.Index) && IsImportMedia(name, "radarr")
                && IsAllowedByImportFilters(name, matcher, filters)) return false;
            if (IsSelectedImportMedia(file, name, matcher, "radarr", filters))
                selected.Add(new(file, path, mapping.LocalPath, mapping.LocalRoot));
        }
        return true;
    }

    private async Task<bool> VerifyRescueMediaAsync(TorrentInfo torrent, ArrInstanceConfig arr, IReadOnlyList<TorrentFileRecord> files,
        RescueFile prepared, SharedFileFilterService.View? filters, CancellationToken ct)
    {
        var file = files.SingleOrDefault(entry => entry.Index == prepared.Index);
        if (file == null) return false;
        var scan = TorrentContentScan.ReadSettled(_dbContext, torrent, TorrentContentScan.Policy(_config, torrent, arr.Torrent, filters), files);
        var verdict = TorrentContentScan.ForImport(scan, file, prepared.LocalPath);
        if (verdict == TorrentContentScan.ImportVerdict.Invalid) return false;
        if (!_mediaScanRequired || verdict is TorrentContentScan.ImportVerdict.Valid or TorrentContentScan.ImportVerdict.NotRequired) return true;
        if (scan?.CheckedAt != null) await TorrentContentScan.InvalidateAsync(_dbContext, torrent, scan, ct);
        return false;
    }

    internal static RescueFile? PrepareRescueFile(TorrentarrDbContext db, TorrentInfo torrent, QueueItem queue, TorrentConfig policy,
        IReadOnlyList<PathMappingConfig> mappings, IReadOnlyList<TorrentFileRecord> files, JArray preview, SharedFileFilterService.View? filters, CancellationToken ct = default)
    {
        if (preview.Count > 1000 || preview.Any(item => item is not JObject resource || resource["path"]?.Type != JTokenType.String
                || string.IsNullOrWhiteSpace(resource["path"]!.Value<string>()))
            || !TryReadSelectedRescueFiles(db, torrent, policy, mappings, files, filters, ct, out var selected) || selected.Count != 1) return null;
        var owned = selected[0];
        var paths = new PathMappingService();
        var candidates = preview.OfType<JObject>().Where(item => ImportPathEquals(item["path"]?.Value<string>(), owned.NativePath)
            || ImportPathEquals(item["path"]?.Value<string>(), owned.LocalPath)).ToArray();
        if (candidates.Length != 1) return null;
        var candidate = candidates[0];
        if (candidate["path"]?.Value<string>() is not { } rawCandidate || !NativeClientPath.MatchesPrefix(rawCandidate, queue.OutputPath)) return null;
        if (ArrQueuePaging.HasAmbiguousFields(candidate) || queue.MovieId is not (> 0 and var movieId) || !ExactMedia(candidate["movie"], movieId)
            || !ExactOptionalField(candidate, "movieFileId") || !ArrCatalogInventory.OptionalInteger(candidate["movieFileId"], 0)
            || FormatInteger(candidate["movieFileId"]) > 0 || candidate["downloadId"]?.Type != JTokenType.String
            || !string.Equals(candidate["downloadId"]?.Value<string>(), torrent.Hash, StringComparison.OrdinalIgnoreCase)
            || candidate["rejections"] is not JArray { Count: 0 } || candidate["quality"] is not JObject quality || ArrQueuePaging.HasAmbiguousFields(quality)
            || quality["quality"] is not JObject qualityType || ArrQueuePaging.HasAmbiguousFields(qualityType)
            || FormatInteger(qualityType["id"]) is not > 0 || candidate["languages"] is not JArray { Count: > 0 }) return null;
        if (owned.File.Progress != 1 || owned.LocalPath == null || owned.LocalRoot == null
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
        return new(payload, candidate, owned.File.Index, owned.NativePath, owned.File.Priority,
            info.FullName, owned.LocalRoot, info.Length, info.LastWriteTimeUtc.Ticks);
    }
}

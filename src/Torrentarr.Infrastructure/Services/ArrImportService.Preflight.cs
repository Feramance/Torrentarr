using System.Security.Cryptography;
using System.Text;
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

internal sealed record MappedImportSource(string ClientEndpoint, string DroppedPath);

internal sealed class ImportPlanFile
{
    public string Path { get; set; } = "";
    public string Source { get; set; } = "";
    public string OwnedPath { get; set; } = "";
    public string? NativeOwnedPath { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? NativeFileIndex { get; set; }
    public string PayloadStamp { get; set; } = "";
    public bool ExternalNativeOnly { get; set; }
    public bool ExternalHistoryConfirmed { get; set; }
    public string Fingerprint { get; set; } = "";
    public string State { get; set; } = "blocked";
    public string Reason { get; set; } = "";
    public string[]? RejectionMessages { get; set; }
    public int[] MediaIds { get; set; } = [];
    public int ParentId { get; set; }
    public int AlbumId { get; set; }
    public int? IncomingScore { get; set; }
    public int?[] ExistingScores { get; set; } = [];
    public long SubmittedAt { get; set; }
    public long HistoryNotBefore { get; set; }
    public bool HistoryFenceFromRejectedPayload { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool RejectedMediaHistoryPending { get; set; }
    public int? CommandId { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? SubmissionId { get; set; }
    public string? DispatchMode { get; set; }
    public string? MoveSourceScope { get; set; }
    public bool MoveSourceConfirmed { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool StorageDispatchSettled { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public int StorageSettlementVersion { get; set; }
    public MappedImportSource? MappedHistorySource { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public CurrentImportContentProof? CurrentContentProof { get; set; }
}

internal sealed class ImportPlanReceipt
{
    public string Hash { get; set; } = "";
    public string Client { get; set; } = "";
    public string? ClientEndpointBinding { get; set; }
    public string Instance { get; set; } = "";
    public string Server { get; set; } = "";
    public string Type { get; set; } = "";
    public long AddedOn { get; set; }
    public string ContentPath { get; set; } = "";
    public string SavePath { get; set; } = "";
    public long CheckedAt { get; set; }
    public string? PolicyFingerprint { get; set; }
    public bool AwaitingInitialPayloadProof { get; set; }
    public bool QueueRejectionReconciled { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool MediaRejectionReconciled { get; set; }
    public bool NativePathKeys { get; set; }
    public string State { get; set; } = "blocked";
    public List<ImportPlanFile> Files { get; set; } = [];
    internal static string Key(TorrentInfo torrent) => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "import-plan");
    internal static ImportPlanReceipt Parse(string json)
    {
        var value = JsonConvert.DeserializeObject<ImportPlanReceipt>(json);
        if (value == null || value.AddedOn <= 0 || string.IsNullOrWhiteSpace(value.Hash)
            || string.IsNullOrWhiteSpace(value.Client) || string.IsNullOrWhiteSpace(value.Instance)
            || !string.IsNullOrEmpty(value.ClientEndpointBinding) && (value.ClientEndpointBinding.Length != 64 || !value.ClientEndpointBinding.All(Uri.IsHexDigit))
            || value.Server is not { Length: 64 } || !value.Server.All(Uri.IsHexDigit)
            || !string.IsNullOrEmpty(value.PolicyFingerprint) && (value.PolicyFingerprint.Length != 64 || !value.PolicyFingerprint.All(Uri.IsHexDigit))
            || value.Type is not ("radarr" or "sonarr" or "lidarr" or "readarr")
            || value.State is not ("blocked" or "pending" or "partial" or "confirmed")
            || string.IsNullOrWhiteSpace(value.ContentPath) || string.IsNullOrWhiteSpace(value.SavePath)
            || value.Files == null || value.Files.Any(file => file == null
                || file.State is not ("blocked" or "ready" or "pending" or "failed" or "confirmed")
                || file.MediaIds == null || file.ExistingScores == null || file.Source == null || file.Path == null || file.NativeFileIndex < 0
                || file.SubmissionId != null && (!Guid.TryParseExact(file.SubmissionId, "N", out var submission) || submission == Guid.Empty)
                || file.StorageDispatchSettled && (file.SubmissionId == null || file.DispatchMode is not ("move" or "auto") || file.State is not ("confirmed" or "failed"))
                || file.StorageSettlementVersion is not (0 or 2) || file.StorageSettlementVersion == 2
                    && (!file.StorageDispatchSettled || file.CommandId is not > 0 || file.SubmittedAt <= 0 || string.IsNullOrEmpty(file.OwnedPath) || string.IsNullOrEmpty(file.Path))
                || file.Fingerprint == null || file.OwnedPath == null || file.Reason == null
                || file.RejectedMediaHistoryPending && (file.State != "blocked" || file.SubmittedAt != 0 || file.CommandId != null || file.SubmissionId != null || file.ExternalHistoryConfirmed)
                || file.RejectionMessages?.Any(string.IsNullOrWhiteSpace) == true
                || file.CurrentContentProof is { } currentProof && (value.Type != "radarr" || file.State != "confirmed"
                    || file.MediaIds.Length != 1 || string.IsNullOrWhiteSpace(file.NativeOwnedPath)
                    || !QueueReceiptEndpointScope.Known(currentProof.SourceStamp) || !QueueReceiptEndpointScope.Known(currentProof.DestinationStamp)
                    || currentProof.Length <= 0 || currentProof.MovieFileId <= 0 || currentProof.CheckedAt <= DateTime.UnixEpoch.Ticks
                    || currentProof.CheckedAt > DateTime.UtcNow.Ticks
                    || (currentProof.CheckedAt - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond < value.AddedOn
                    || !Guid.TryParseExact(currentProof.CheckToken, "N", out _)
                    || !NativeClientPath.TryNormalize(currentProof.Destination, out var proofPath) || proofPath != currentProof.Destination)
                || file.MappedHistorySource is { } mapped && (file.State != "confirmed"
                    || mapped.ClientEndpoint is not { Length: 64 } || !mapped.ClientEndpoint.All(Uri.IsHexDigit)
                    || string.IsNullOrWhiteSpace(mapped.DroppedPath))
                || file.ExternalNativeOnly && (string.IsNullOrEmpty(file.NativeOwnedPath) || string.IsNullOrEmpty(file.PayloadStamp)
                    || file.CommandId != null || file.DispatchMode != null || file.MoveSourceScope != null || file.MoveSourceConfirmed)
                || file.MoveSourceConfirmed && (file.State != "confirmed" || file.CommandId is not > 0
                    || file.DispatchMode is not ("move" or "auto") || string.IsNullOrEmpty(file.MoveSourceScope))
                || file.State is "pending" or "confirmed" && (file.SubmittedAt <= 0 || file.MediaIds.Length == 0 || file.Source.Length == 0)))
            throw new InvalidDataException("Invalid import plan; preserving its submission claims.");
        var expected = value.Files.Any(file => file.State == "pending") ? "pending"
            : value.Files.Count > 0 && value.Files.All(file => file.State == "confirmed") ? "confirmed"
            : value.Files.Any(file => file.State == "confirmed") ? "partial" : "blocked";
        if (expected != value.State || value.QueueRejectionReconciled && !value.IsUndispatchedBlockedPlan()
            || value.MediaRejectionReconciled && (!value.IsUndispatchedMediaRejectionPlan() || value.Files.Any(file => file.RejectedMediaHistoryPending)))
            throw new InvalidDataException("Import plan outcome is inconsistent with its files.");
        return value;
    }

    internal bool IsUndispatchedBlockedPlan() => State == "blocked" && !AwaitingInitialPayloadProof && Files.Count > 0
        && Files.All(file => file.State == "blocked" && file.SubmittedAt == 0 && file.CommandId == null
            && (file.HistoryNotBefore == 0 || file.HistoryFenceFromRejectedPayload) && !file.MoveSourceConfirmed && file.MappedHistorySource == null);

    internal bool NeedsNativePathProof => !NativePathKeys || Files.Any(file => file.State == "confirmed" && string.IsNullOrEmpty(file.NativeOwnedPath));

    internal bool RequiresConfirmedNativeMigration(TorrentInfo torrent) => NeedsNativePathProof
        && Files.Any(file => file.State == "confirmed") && (torrent.EndpointBinding != null || NativePathKeys);

    internal bool LegacyPathRisk(TorrentInfo torrent) => NeedsNativePathProof && (new[] { SavePath, ContentPath, torrent.SavePath, torrent.ContentPath }
        .Concat(Files.SelectMany(file => new[] { file.Path, file.OwnedPath, file.NativeOwnedPath, file.MappedHistorySource?.DroppedPath }))
        .Any(ArrImportService.IsAmbiguousLegacyPath));

    internal bool IsReconciledQueueRejection(TorrentInfo torrent) => QueueRejectionReconciled && ReconciledRejectionIdentity(torrent);
    internal bool IsUndispatchedMediaRejectionPlan() => IsUndispatchedBlockedPlan()
        && Files.All(file => file.SubmissionId == null && !file.ExternalHistoryConfirmed && file.CurrentContentProof == null);
    internal bool IsReconciledMediaRejection(TorrentInfo torrent) => MediaRejectionReconciled
        && IsUndispatchedMediaRejectionPlan() && Files.All(file => !file.RejectedMediaHistoryPending) && ReconciledRejectionIdentity(torrent);
    private bool ReconciledRejectionIdentity(TorrentInfo torrent) => IsUndispatchedBlockedPlan() && !LegacyPathRisk(torrent)
        && AddedOn == torrent.AddedOn && ClientEndpointBinding is { Length: 64 } && ClientEndpointBinding == torrent.EndpointBinding
        && Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase) && Client.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
        && ArrImportService.ImportPathEquals(ContentPath, torrent.ContentPath)
        && ArrImportService.ImportPathEquals(SavePath, torrent.SavePath);

    internal static bool BlocksRemoval(TorrentarrDbContext db, TorrentInfo torrent, TorrentRemovalIntent intent,
        bool allowUnconfirmedImport = false, bool configuredQueueRejection = false, bool mediaRejection = false)
    {
        if (ImportReceiptScope.HasConflictingLegacyRows(db, torrent, "import-plan")) return true;
        foreach (var json in ImportReceiptScope.Rows(db, torrent, "import-plan").Select(row => row.Data).ToArray())
        {
            try
            {
                var receipt = Parse(json);
                if (receipt.Files.Any(file => file.State == "pending")) return true;
                if (receipt.AddedOn != torrent.AddedOn) continue;
                if (receipt.LegacyPathRisk(torrent) || receipt.RequiresConfirmedNativeMigration(torrent)) return true;
                if (configuredQueueRejection && receipt.IsReconciledQueueRejection(torrent)) continue;
                if (mediaRejection && intent == TorrentRemovalIntent.RejectedByAllowlist && receipt.IsReconciledMediaRejection(torrent)) continue;
                if ((!allowUnconfirmedImport && receipt.State != "confirmed") || intent is TorrentRemovalIntent.StalledDownload
                    or TorrentRemovalIntent.RejectedByAllowlist or TorrentRemovalIntent.RejectedByCustomFormat or TorrentRemovalIntent.UnregisteredDownload or TorrentRemovalIntent.RedundantUnprotectedDownload)
                    return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
        }
        return false;
    }
}

public partial class ArrImportService
{
    private const int ImportPreflightCooldownSeconds = 900;

    private string PreflightPolicyFingerprint(ArrInstanceConfig arr, TorrentInfo torrent)
    {
        var client = _config.GetTorrentClient(torrent.ClientInstanceId);
        return ImportFingerprint(arr.Managed, arr.SearchOnly, arr.Category, arr.MatchSubcategories, arr.ImportMode,
            _config.Settings.ImportMode, arr.Torrent, arr.Search.ForceMinimumCustomFormat,
            ImportFingerprint(arr.APIKey, arr.SkipTLSVerify),
            client?.Host, client?.Port, client?.Type, client?.ManagedCategories, client?.MatchSubcategories,
            client?.DownloadPath, client?.Maintenance.PathMappings, client?.Maintenance.ExcludedTags,
            client?.Maintenance.ExcludedCategories, ImportFingerprint(client?.AuthMode, client?.APIKey, client?.UserName, client?.Password, client?.SkipTLSVerify),
            _config.Settings.SharedFileFilters.Where(definition => arr.Torrent.SharedFileFilters.Contains(definition.Name)).ToArray(),
            _config.Trackers);
    }

    private static DateTimeOffset? PreflightRecheckEligibleAt(ImportPlanReceipt plan) =>
        plan.Files.Any(file => file.State == "pending" || file.State == "ready" && file.HistoryNotBefore > 0) ? null
            : DateTimeOffset.FromUnixTimeSeconds(plan.CheckedAt).AddSeconds(ImportPreflightCooldownSeconds);

    private sealed record PreparedImport(ImportPlanFile Decision, JObject? Payload, string? LocalPath, long Size, long Modified, bool PreviewOmitted = false, string? LocalRoot = null);

    public async Task<ImportResult> TriggerImportAsync(TorrentInfo torrent, string category, CancellationToken cancellationToken = default)
    {
        if (torrent.IsAutomationExcluded()) return new() { Message = "Torrent is excluded from automation." };
        using var failureObservation = FailureObservation.Begin();
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        var verificationStartedAt = DateTime.UtcNow;
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr))
            return new() { Message = $"No Arr instance configured for category {category}" };
        var key = ImportReceiptScope.Key(torrent, ArrActivityTracking.ServerKey(arr), arr.Type, "import-plan");
        string? previous = null;
        ImportPlanReceipt? receipt = null;
        var readable = false;
        var same = false;
        string? policyFingerprint = null;
        try
        {
            key = ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-plan");
            if (ImportReceiptScope.HasConflictingLegacyScope(_dbContext, torrent, arr, "import-plan"))
                return Held("Conflicting historical and scoped import receipts are retained; no import is replayed.");
            previous = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(cancellationToken);
            readable = previous == null;
            var now = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
            receipt = previous == null ? null : ImportPlanReceipt.Parse(previous);
            readable = true;
            if (!_config.IsOperationCurrent()) return Held("Configuration activation is pending.");
            if (receipt != null && (receipt.Files.Any(file => file.State == "pending") || SharedStorageGuard.HasActiveImportSource(_dbContext, receipt)))
                return Held("Import submission is awaiting reconciliation.");
            if (receipt != null && receipt.AddedOn == torrent.AddedOn && (receipt.RequiresConfirmedNativeMigration(torrent) || receipt.LegacyPathRisk(torrent)
                    || receipt.NeedsNativePathProof && EffectiveLegacyPathRisk(torrent, _config.GetTorrentClient(torrent.ClientInstanceId)))
                && receipt.Files.Any(file => file.SubmittedAt > 0 || file.State == "confirmed"))
                return Held("A saved import used ambiguous native path evidence; fresh history and payload verification are required.");
            var sameIntegrationAndTorrent = receipt != null && receipt.AddedOn == torrent.AddedOn && receipt.Server == ArrActivityTracking.ServerKey(arr)
                && receipt.Client.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase) && HashMatches(receipt.Hash, torrent.Hash)
                && string.Equals(receipt.ClientEndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal)
                && receipt.Type == arr.Type.ToLowerInvariant();
            same = sameIntegrationAndTorrent && receipt!.Instance == instance
                && ImportPathEquals(receipt.ContentPath, torrent.ContentPath)
                && ImportPathEquals(receipt.SavePath, torrent.SavePath);
            if (sameIntegrationAndTorrent && !same && receipt!.Files.Any(file => file.State == "confirmed"))
                return Held("A historically confirmed import has a changed source or processing binding; independent reconciliation is required before another import.");
            ImportPlanFile? historicalRescue = null;
            if (arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
                && ImportReceiptScope.HasConflictingLegacyScope(_dbContext, torrent, arr, "import-rescue"))
                return Held("Conflicting historical and scoped import rescues are retained; no import is replayed.");
            if (arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
                && MaintenancePersistence.ReadRaw(_dbContext, ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-rescue")) is { } rescueData)
            {
                var rescue = ImportRescueReceipt.Parse(rescueData);
                if (rescue.Stage == "pending") return Held("An import rescue is awaiting reconciliation.");
                if (rescue.Stage == "confirmed" && rescue.AddedOn == torrent.AddedOn && rescue.Server == ArrActivityTracking.ServerKey(arr)
                    && (rescue.ClientEndpointBinding == torrent.EndpointBinding || rescue.ClientEndpointBinding == null))
                {
                    if (!rescue.MatchesTorrentScope(torrent) || !rescue.NativePathKeys || rescue.LegacyPathRisk(torrent)
                        || rescue.Payload is not { } payload || ClientPathKey(payload.NativePath) is not { Length: > 0 } path)
                        return Held("The previously confirmed rescue needs independent source attribution before another import.");
                    // The original rescue receipt retains its command. Carry its exact historical
                    // file confirmation into a modern plan without fabricating a new submission.
                    var stamp = ImportFingerprint(path, payload.Size, payload.Modified);
                    historicalRescue = new ImportPlanFile
                    {
                        OwnedPath = path,
                        NativeOwnedPath = payload.NativePath,
                        NativeFileIndex = payload.Index,
                        Path = rescue.Path,
                        PayloadStamp = stamp,
                        Source = ImportFingerprint("historical-rescue", path, stamp, rescue.MovieId),
                        State = "confirmed",
                        Reason = "Previously verified Arr import rescue.",
                        MediaIds = [rescue.MovieId],
                        ParentId = rescue.MovieId,
                        SubmittedAt = rescue.SubmittedAt,
                        ExternalHistoryConfirmed = true
                    };
                }
            }
            policyFingerprint = PreflightPolicyFingerprint(arr, torrent);
            if (same && receipt!.PolicyFingerprint == policyFingerprint && now - receipt.CheckedAt < ImportPreflightCooldownSeconds && !receipt.Files.Any(file => file.State == "ready"
                && file.HistoryNotBefore > 0 && file.HistoryNotBefore <= now) && !MediaInspectionAdvanced(receipt, arr, torrent))
                return Held("Import eligibility is cooling down.", routine: true);
            if (!CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, torrent) || torrent.AddedOn <= 0
                || torrent.Progress < 1 || torrent.AmountLeft != 0 || torrent.CompletionOn <= 0
                || now - torrent.CompletionOn < 60 || !TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State))
                return Held("Import requires an owned, completed and stable torrent.");
            using var activityClient = ArrActivityTracking.ForClient(torrent.ClientInstanceId);
            using var activity = ArrActivityTracking.Begin(_dbContext, _logger, instance, arr, "import", torrent.Hash,
                torrentAddedOn: torrent.AddedOn, clientEndpointBinding: torrent.EndpointBinding,
                peerServers: ArrCommandIncarnation.PeerServerKeys(arr, ArrCommandIncarnation.PeerSettings(_config, arr)));
            using var timeout = _config.BeginCycle(cancellationToken, TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            using var client = ArrImportClient.Create(arr);
            var queueInventory = new HashSet<HistoryInventoryEntry>();
            var queue = await ReadAttributedImportQueueAsync(client, torrent, ct, historyInventory: queueInventory);
            if (queue.Any(item => string.Equals(item["trackedDownloadState"]?.Value<string>(), "importing", StringComparison.OrdinalIgnoreCase)))
                return Held("Arr is already importing this download.");
            if (queue.First?["id"]?.Value<int?>() is > 0 and var rejectedRow
                && queue.All(item => IsFailedImportWarning(arr.Type, item["status"]?.Value<string>(), item["trackedDownloadStatus"]?.Value<string>(),
                    item["trackedDownloadState"]?.Value<string>()))
                && await DeferConfiguredQueueRejectionAsync(arr, rejectedRow, torrent, category, ct))
                return Held("Superseded by current configured Arr rejection policy.", routine: true);
            static string PreviewResource(string downloadId) =>
                $"manualimport?downloadId={Uri.EscapeDataString(downloadId)}&filterExistingFiles=true&replaceExistingFiles=true";
            var downloadId = queue.First?["downloadId"]?.Value<string>() ?? torrent.Hash;
            var previewResource = PreviewResource(downloadId);
            var preview = await client.ReadImportAsync(previewResource, ct) as JArray
                ?? throw new IOException("Invalid manual import preview.");
            // Stock Radarr and Sonarr track qBittorrent IDs in uppercase, including downloads missing from the queue.
            var upperId = downloadId.ToUpperInvariant();
            if (preview.Count == 0 && queue.Count == 0 && (arr.Type.ToLowerInvariant() is "radarr" or "sonarr")
                && upperId != downloadId && downloadId.Length is 40 or 64 && downloadId.All(Uri.IsHexDigit))
            {
                previewResource = PreviewResource(upperId);
                preview = await client.ReadImportAsync(previewResource, ct) as JArray
                    ?? throw new IOException("Invalid manual import preview.");
            }
            var torrentClient = _qbitManager.GetClient(torrent.ClientInstanceId) ?? throw new IOException("Torrent client is unavailable.");
            var files = await torrentClient.GetTorrentFilesAsync(torrent.Hash, ct);
            // A native rename can make a confirmed path disappear and look like a new file.
            // Do not dispatch another import until every historical native path is accounted for.
            var historicalFiles = (same ? receipt!.Files.Where(file => file.State == "confirmed") : [])
                .Concat(historicalRescue == null ? [] : [historicalRescue]).ToArray();
            if (historicalFiles.Length > 0)
            {
                var nativePaths = new Dictionary<string, TorrentFileRecord>(StringComparer.Ordinal);
                if (!TorrentInventoryService.HasUsableFiles(torrent, files)
                    || !ImportSourceMatches(torrent, await torrentClient.GetTorrentAsync(torrent.Hash, ct), requireComplete: true)
                    || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), torrentClient)
                    || files.Any(file => !TryImportFilePath(torrent, file.Name, out _, out var raw) || !nativePaths.TryAdd(ClientPathKey(raw), file))
                    || !ObserveHistoryInventory(queueInventory, files))
                    return Held("A previously confirmed native file path is no longer verified; another import could replay it.");
                foreach (var historical in historicalFiles)
                {
                    if (!nativePaths.TryGetValue(historical.OwnedPath, out var file)
                        || historical.NativeFileIndex.HasValue && historical.NativeFileIndex != file.Index)
                        return Held("A previously confirmed native file path or index changed; another import could replay it.");
                    // Older native-only evidence already included the native index in its stamp.
                    if (historical.NativeFileIndex == null && historical.ExternalNativeOnly
                        && historical.NativeOwnedPath is { } path && historical.PayloadStamp == ExternalNativeStamp(path, file))
                        historical.NativeFileIndex = file.Index;
                }
            }
            var rejectedMediaPaths = new HashSet<string>(StringComparer.Ordinal);
            var prepared = await PrepareImportFilesAsync(torrent, arr, client, queue, files, preview, ct, rejectedMediaPaths);
            var rejectedHistory = same ? await ReconcileRejectedMediaHistoryAsync(torrent, arr, client, receipt!, files, rejectedMediaPaths, queueInventory, ct)
                : (Absent: new HashSet<string>(StringComparer.Ordinal), Confirmed: false);
            if (historicalFiles.Any(file => file.NativeFileIndex == null)
                && prepared.Any(item => item.Decision.State == "ready" && !historicalFiles.Any(file => file.OwnedPath == item.Decision.OwnedPath)))
                return Held("An older confirmed import lacks native file-index evidence; another import could replay it.");
            // The queue and preview reads can span several seconds. Fence the observation,
            // not the second in which that preflight originally began.
            var reviewedAt = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
            var next = new ImportPlanReceipt
            {
                Hash = torrent.Hash,
                Client = torrent.ClientInstanceId,
                ClientEndpointBinding = torrent.EndpointBinding,
                Instance = instance,
                Type = arr.Type.ToLowerInvariant(),
                Server = ArrActivityTracking.ServerKey(arr),
                AddedOn = torrent.AddedOn,
                ContentPath = torrent.ContentPath,
                SavePath = torrent.SavePath,
                CheckedAt = reviewedAt,
                PolicyFingerprint = policyFingerprint,
                NativePathKeys = true,
                // Older blocked placeholders did not carry an explicit flag.
                AwaitingInitialPayloadProof = same && (receipt!.AwaitingInitialPayloadProof
                    || receipt.Files.Any(file => file.OwnedPath.Length == 0))
            };
            foreach (var item in prepared)
            {
                var historical = same && item.Decision.OwnedPath.Length > 0
                    ? receipt!.Files.FirstOrDefault(file => file.State == "confirmed" && file.OwnedPath == item.Decision.OwnedPath) : null;
                if (historicalRescue != null && historicalRescue.OwnedPath == item.Decision.OwnedPath)
                {
                    if (historical != null && !historical.MediaIds.ToHashSet().SetEquals(historicalRescue.MediaIds))
                        return Held("A modern import and historical rescue have contradictory media associations.");
                    historical ??= historicalRescue;
                }
                if (historical != null)
                {
                    // A current source stamp cannot invalidate an already confirmed Arr file. Never
                    // replay that path. A contradictory new media association needs separate proof.
                    if (!item.PreviewOmitted && item.Decision.MediaIds.Length > 0
                        && (historical.ParentId != item.Decision.ParentId || historical.AlbumId != item.Decision.AlbumId
                            || !historical.MediaIds.ToHashSet().SetEquals(item.Decision.MediaIds)))
                        return Held("A previously imported file now has a contradictory media association.");
                    item.Decision.State = "confirmed";
                    historical.NativeOwnedPath ??= item.Decision.NativeOwnedPath;
                    next.Files.Add(historical);
                    continue;
                }
                var heldHistory = same && item.Decision.OwnedPath.Length > 0
                    ? receipt!.Files.FirstOrDefault(file => file.OwnedPath == item.Decision.OwnedPath && file.RejectedMediaHistoryPending) : null;
                if (heldHistory != null)
                {
                    item.Decision.State = "blocked";
                    next.Files.Add(heldHistory);
                    continue;
                }
                var old = same ? receipt!.Files.FirstOrDefault(file => file.State != "confirmed"
                    && file.Source.Length > 0 && file.Source == item.Decision.Source) : null;
                var earlier = same && item.Decision.OwnedPath.Length > 0
                    ? receipt!.Files.FirstOrDefault(file => file.OwnedPath == item.Decision.OwnedPath) : null;
                if (earlier != null)
                {
                    item.Decision.HistoryNotBefore = earlier.State == "confirmed" || earlier.PayloadStamp != item.Decision.PayloadStamp
                        ? Math.Max(earlier.HistoryNotBefore, reviewedAt + 1) : earlier.HistoryNotBefore;
                    // Retain the history fence for future imports, but a rejected, never-dispatched payload
                    // replacement can itself be reconciled if fresh history still proves no import.
                    item.Decision.HistoryFenceFromRejectedPayload = earlier.State == "blocked" && earlier.SubmittedAt == 0
                        && earlier.CommandId == null && !earlier.MoveSourceConfirmed && earlier.MappedHistorySource == null
                        && (receipt!.QueueRejectionReconciled || receipt.MediaRejectionReconciled || earlier.HistoryFenceFromRejectedPayload);
                }
                else if (same && receipt!.State == "confirmed" && item.Decision.OwnedPath.Length > 0)
                    item.Decision.HistoryNotBefore = reviewedAt + 1;
                if (next.AwaitingInitialPayloadProof && item.Decision.PayloadStamp.Length > 0
                    && string.IsNullOrEmpty(earlier?.PayloadStamp))
                    item.Decision.HistoryNotBefore = Math.Max(item.Decision.HistoryNotBefore, reviewedAt + 1);
                if (old?.State == "failed" && old.Fingerprint == item.Decision.Fingerprint)
                {
                    item.Decision.State = "failed";
                    item.Decision.Reason = old.Reason;
                    item.Decision.SubmittedAt = old.SubmittedAt;
                    item.Decision.CommandId = old.CommandId;
                    item.Decision.SubmissionId = old.SubmissionId;
                    item.Decision.DispatchMode = old.DispatchMode;
                    item.Decision.StorageDispatchSettled = old.StorageDispatchSettled;
                    item.Decision.StorageSettlementVersion = old.StorageSettlementVersion;
                }
                next.Files.Add(item.Decision);
            }
            // Keep historical confirmations even while a source is absent or deselected. Native
            // source verification remains separate and can still block payload removal.
            if (same) next.Files.AddRange(receipt!.Files.Where(old => (old.State == "confirmed" || old.HistoryNotBefore > 0 || old.RejectedMediaHistoryPending)
                && old.OwnedPath.Length > 0 && !next.Files.Any(file => file.OwnedPath == old.OwnedPath)
                && !(rejectedMediaPaths.Contains(old.OwnedPath) && rejectedHistory.Absent.Contains(old.OwnedPath))).Select(old => old.State == "confirmed" || old.RejectedMediaHistoryPending ? old : new ImportPlanFile
                {
                    OwnedPath = old.OwnedPath,
                    Path = old.Path,
                    HistoryNotBefore = Math.Max(old.HistoryNotBefore, reviewedAt + 1),
                    Reason = "Previously observed import source could not be verified in the current torrent."
                }));
            if (historicalRescue != null && !next.Files.Any(file => file.OwnedPath == historicalRescue.OwnedPath))
                next.Files.Add(historicalRescue);
            // The invalidation second cannot prove which payload Arr imported. Keep the
            // candidate eligible but do not claim or dispatch it until the fence opens.
            var ready = prepared.Where(item => item.Decision.State == "ready" && item.Decision.HistoryNotBefore <= reviewedAt).ToArray();
            foreach (var item in prepared.Where(item => item.Decision.State == "ready" && item.Decision.HistoryNotBefore > reviewedAt))
                item.Decision.Reason = "Waiting until older import history can no longer match this payload.";
            if (ready.Length > 0)
            {
                foreach (var item in ready)
                {
                    var info = new FileInfo(item.LocalPath!);
                    if (!info.Exists || info.Length != item.Size || info.LastWriteTimeUtc.Ticks != item.Modified)
                        return Held("Payload changed during import preflight.");
                }
                // Refresh library evidence immediately before claiming a replacement.
                var freshQueue = await ReadAttributedImportQueueAsync(client, torrent, ct, historyInventory: queueInventory);
                if (freshQueue.Any(item => string.Equals(item["trackedDownloadState"]?.Value<string>(), "importing", StringComparison.OrdinalIgnoreCase)))
                    return Held("Arr started importing during preflight.");
                var freshPreview = await client.ReadImportAsync(previewResource, ct) as JArray ?? throw new IOException("Invalid refreshed import preview.");
                var refreshed = await PrepareImportFilesAsync(torrent, arr, client, freshQueue,
                    await torrentClient.GetTorrentFilesAsync(torrent.Hash, ct), freshPreview, ct);
                if (ready.Any(item => !refreshed.Any(fresh => fresh.Decision.State == "ready"
                    && fresh.Decision.Fingerprint == item.Decision.Fingerprint && JToken.DeepEquals(fresh.Payload, item.Payload))))
                    return Held("Import eligibility changed during preflight.");
                if (await HasUnfinishedImportCommandAsync(client, torrent.Hash, ct))
                    return Held("An import command is already active for this download.");
                if (!await RescueTorrentUnchangedAsync(torrent, ct)) return Held("Torrent identity changed or is ambiguous across clients.");
                // Record one submission second for the whole command, after the evidence refresh.
                var submittedAt = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
                var submissionId = Guid.NewGuid().ToString("N");
                foreach (var item in ready)
                {
                    item.Decision.State = "pending";
                    item.Decision.SubmittedAt = submittedAt;
                    item.Decision.SubmissionId = submissionId;
                    item.Decision.StorageDispatchSettled = false;
                    item.Decision.StorageSettlementVersion = 0;
                    item.Decision.HistoryFenceFromRejectedPayload = false;
                }
            }
            var importMode = ready.Length > 0 ? await ResolveProtectedImportModeAsync(torrent, arr, ct) : "Copy";
            if (importMode.ToLowerInvariant() is "move" or "auto")
            {
                foreach (var item in ready)
                    item.Decision.MoveSourceScope = MoveSourceScope(item.LocalPath, item.LocalRoot, requirePresent: true);
                if (ready.Any(item => item.Decision.MoveSourceScope == null))
                {
                    _logger.LogInformation("Import will copy because a moved source could not be verified safely on this mount.");
                    importMode = "Copy";
                }
            }
            foreach (var item in ready) item.Decision.DispatchMode = importMode.ToLowerInvariant();
            SetPlanState(next);
            if (!await StoreImportPlanAsync(key, next, previous, ct, requireUnambiguousHistory: rejectedHistory.Confirmed)) return Held("Another observer owns this import decision.");
            var claimed = JsonConvert.SerializeObject(next);
            SharedStorageGuard.ProjectionTicket? sourceReservation = null;
            var reservationOutcome = "not-dispatched";
            async Task FinishSourceReservationAsync()
            {
                if (sourceReservation != null) await SharedStorageGuard.FinishProjectionSafelyAsync(_dbContext, sourceReservation, reservationOutcome);
                sourceReservation = null;
            }
            async Task<ImportResult> NotDispatchedAsync(string reason)
            {
                await FinishSourceReservationAsync();
                await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claimed, previous);
                return Held(reason);
            }
            try
            {
                if (next.Files.Any(file => file.Reason == SonarrInstalledFileUnavailable))
                {
                    if (_issues != null)
                        await _issues.ReportAsync(ImportIssue("preflight", category, torrent) with
                        {
                            Title = "Sonarr installed-file metadata unavailable",
                            Impact = "Import replacement is held because the existing episode file could not be verified.",
                            Remediation = "Check Sonarr's episode-file API/database errors. Torrentarr preserves the existing files and rechecks automatically.",
                            Severity = "warning",
                            Evidence = new(Detail: SonarrInstalledFileUnavailable, Failure: FailureDiagnostics.Create("Arr", "GET installed episode file", "service", 500),
                                AutomaticRecheckEligibleAt: PreflightRecheckEligibleAt(next))
                        }, ct);
                }
                else await ObserveAsync("preflight", category, torrent, verificationStartedAt, true, ct);
                var changed = receipt == null || receipt.State != next.State || JsonConvert.SerializeObject(receipt.Files) != JsonConvert.SerializeObject(next.Files);
                if (changed)
                    await RecordImportPlanAsync(torrent, next, next.State);
                if (ready.Length == 0) return Held("No new eligible files: " + string.Join("; ", next.Files.Select(file => file.Reason).Where(reason => reason.Length > 0).Distinct()), routine: same && !changed || next.Files.All(file => file.State == "confirmed" || file.Reason == MediaInspectionPending));
                // Revalidate after the durable claim and its reporting/history awaits. A changed
                // source or lost HnR clearance is known not to have been dispatched.
                bool CurrentPolicy() => _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                    && ReferenceEquals(torrentClient, _qbitManager.GetClient(torrent.ClientInstanceId))
                    && CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, torrent)
                    && PreflightPolicyFingerprint(arr, torrent) == policyFingerprint;
                if (!CurrentPolicy() || !await RescueTorrentUnchangedAsync(torrent, ct)
                    || !await ImportReceiptIsCurrentAsync(key, claimed, ct))
                    return await NotDispatchedAsync("Import source or identity changed before dispatch.");
                Func<TorrentInfo, bool>? clearanceStillCurrent = null;
                if (!importMode.Equals("Copy", StringComparison.OrdinalIgnoreCase))
                {
                    var fresh = await torrentClient.GetTorrentAsync(torrent.Hash, ct);
                    if (!ImportSourceMatches(torrent, fresh, requireComplete: true))
                        return await NotDispatchedAsync("Import source changed before protection clearance.");
                    fresh!.ClientInstanceId = torrent.ClientInstanceId;
                    var ratio = fresh.Ratio;
                    var seedingTime = fresh.SeedingTime;
                    var ticket = new SharedStorageGuard.ProjectionTicket(ready[0].Decision.SubmissionId!, "import-source", ReceiptKey: key, ExpectedFiles: ready.Length);
                    sourceReservation = ticket;
                    if (!importMode.Equals(await ResolveProtectedImportModeAsync(fresh, arr, ct, ticket), StringComparison.OrdinalIgnoreCase))
                        return await NotDispatchedAsync("Import source preservation mode changed before dispatch.");
                    clearanceStillCurrent = current => current.Ratio >= ratio && current.SeedingTime >= seedingTime;
                }
                if (await HasUnfinishedImportCommandAsync(client, torrent.Hash, ct))
                    return await NotDispatchedAsync("An import command became active after preflight.");
                if (await ReadImportPayloadProofAsync(_dbContext, torrentClient, _config, _sharedFilters, torrent, next, ct,
                        submittedFiles: ready.Select(item => item.Decision).ToArray(), additionalEvidence: clearanceStillCurrent,
                        historyInventory: queueInventory.Count > 0 ? queueInventory : null, requireMediaScan: _mediaScanRequired) != ImportPayloadProof.Matches
                    || !CurrentPolicy()
                    || ready.Any(item => item.Decision.MoveSourceScope != null
                        && item.Decision.MoveSourceScope != MoveSourceScope(item.LocalPath, item.LocalRoot, requirePresent: true)))
                    return await NotDispatchedAsync("Import source, identity or protection changed before dispatch.");
                ct.ThrowIfCancellationRequested();
            }
            catch
            {
                await FinishSourceReservationAsync();
                if (ready.Length > 0) await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claimed, previous);
                throw;
            }
            // Claim first, then POST once. A definitive rejection releases only this submission's claim.
            int commandId;
            try
            {
                var dispatchSecond = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
                if (ready.Any(item => Math.Max(item.Decision.HistoryNotBefore, item.Decision.SubmittedAt) > dispatchSecond))
                {
                    await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claimed, previous);
                    return Held("Waiting until older import history can no longer match this payload.", routine: true);
                }
                using var submission = ArrActivityTracking.ForSubmission(ready[0].Decision.SubmissionId!, ready[0].Decision.SubmittedAt, "ManualImport");
                reservationOutcome = "uncertain";
                commandId = await client.SubmitImportAsync(new JArray(ready.Select(item => item.Payload!)), importMode, ct);
                reservationOutcome = "accepted";
            }
            catch (MutationNotDispatchedException)
            {
                reservationOutcome = "not-dispatched";
                await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claimed, previous);
                return Held("Configuration changed or the import was cancelled before dispatch.");
            }
            catch (ImportSubmissionRejectedException ex)
            {
                reservationOutcome = "rejected";
                foreach (var item in ready)
                {
                    item.Decision.State = "blocked";
                    item.Decision.Reason = ex.Message;
                    item.Decision.SubmittedAt = 0;
                    item.Decision.SubmissionId = null;
                }
                next.CheckedAt = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
                SetPlanState(next);
                var rejected = JsonConvert.SerializeObject(next);
                // Record the known outcome even if the request was cancelled or a new config was accepted during the POST.
                if (await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claimed, rejected))
                    await RecordImportPlanAsync(torrent, next, "failed");
                await ObserveAsync("preflight", category, torrent, verificationStartedAt, false, cancellationToken, ex.Message, error: ex);
                return Held(ex.Message);
            }
            finally { await FinishSourceReservationAsync(); }
            foreach (var item in ready) item.Decision.CommandId = commandId;
            await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claimed, JsonConvert.SerializeObject(next));
            return new() { Success = true, CommandId = commandId, Message = $"ManualImport {commandId} submitted for {ready.Length} files; awaiting confirmation" };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DateTimeOffset? retryEligibleAt = null;
            if (readable && torrent.AddedOn > 0 && !string.IsNullOrWhiteSpace(torrent.ContentPath) && !string.IsNullOrWhiteSpace(torrent.SavePath))
            {
                // An obsolete non-pending receipt cannot supply proof or a cooldown for the current identity.
                // Pending submission claims returned earlier and must never be replaced here.
                var blocked = same ? receipt! : new ImportPlanReceipt
                {
                    Hash = torrent.Hash,
                    Client = torrent.ClientInstanceId,
                    ClientEndpointBinding = torrent.EndpointBinding,
                    Instance = instance,
                    Type = arr.Type.ToLowerInvariant(),
                    Server = ArrActivityTracking.ServerKey(arr),
                    AddedOn = torrent.AddedOn,
                    ContentPath = torrent.ContentPath,
                    SavePath = torrent.SavePath,
                    CheckedAt = _rescueClock.GetUtcNow().ToUnixTimeSeconds(),
                    AwaitingInitialPayloadProof = true,
                    Files = [new() { Reason = "Import evidence is unavailable: " + DiagnosticText.Error(ex) }]
                };
                blocked.CheckedAt = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
                blocked.PolicyFingerprint = policyFingerprint;
                try
                {
                    if (await StoreImportPlanAsync(key, blocked, previous, cancellationToken))
                    {
                        if (policyFingerprint != null) retryEligibleAt = PreflightRecheckEligibleAt(blocked);
                        if (!same) await RecordImportPlanAsync(torrent, blocked, "blocked");
                    }
                }
                catch (Exception persistenceError) when (persistenceError is not OperationCanceledException)
                { _logger.LogWarning("Import decision persistence unavailable: {Error}", DiagnosticText.Error(persistenceError)); }
            }
            await ObserveAsync("preflight", category, torrent, verificationStartedAt, false, cancellationToken, DiagnosticText.Error(ex), error: ex,
                automaticRecheckEligibleAt: retryEligibleAt);
            _logger.LogWarning("Import preflight held for {Hash}: {Error}", torrent.Hash, DiagnosticText.Error(ex));
            return Held("Import evidence or submission is unavailable; saved claims are retained.");
        }
    }

    private static ImportResult Held(string reason, bool routine = false) => new() { Deferred = true, RoutineDeferral = routine, Message = reason };

    private async Task<bool> StoreImportPlanAsync(string key, ImportPlanReceipt receipt, string? previous, CancellationToken ct,
        bool requireUnambiguousHistory = false)
    {
        if (!_config.IsOperationCurrent() || !_dbContext.Database.IsSqlite()) return false;
        var old = previous == null ? null : ImportPlanReceipt.Parse(previous);
        if (old != null)
        {
            foreach (var group in old.Files.Where(file => file.SubmissionId != null
                && SharedStorageGuard.HasActiveImportSource(_dbContext, file.SubmissionId)).GroupBy(file => file.SubmissionId))
            {
                // A receipt can change state, but it cannot discard the membership of a live source claim.
                var before = group.Select(file => (file.Path, file.OwnedPath, file.SubmittedAt, file.DispatchMode)).ToHashSet();
                var after = receipt.Files.Where(file => file.SubmissionId == group.Key)
                    .Select(file => (file.Path, file.OwnedPath, file.SubmittedAt, file.DispatchMode)).ToArray();
                if (before.Count != group.Count() || after.Length != before.Count || !before.SetEquals(after)
                    || old.Hash != receipt.Hash || old.ClientEndpointBinding != receipt.ClientEndpointBinding || old.AddedOn != receipt.AddedOn
                    || old.Server != receipt.Server || old.SavePath != receipt.SavePath || old.ContentPath != receipt.ContentPath) return false;
            }
        }
        var newSubmission = receipt.State == "pending" && (old is not { State: "pending" } || receipt.Files.Any(file => file.State == "pending"
            && !old.Files.Any(prior => prior.State == "pending" && prior.SubmissionId == file.SubmissionId)));
        await using var transaction = (newSubmission || requireUnambiguousHistory) && _dbContext.Database.CurrentTransaction == null
            ? await _dbContext.Database.BeginTransactionAsync(ct) : null;
        if (requireUnambiguousHistory && ImportReceiptScope.HasAmbiguousHistoryIncarnation(_dbContext, new TorrentInfo
        { ClientInstanceId = receipt.Client, Hash = receipt.Hash, AddedOn = receipt.AddedOn, EndpointBinding = receipt.ClientEndpointBinding })) return false;
        if (newSubmission && ImportReceiptScope.OtherUnsettled(_dbContext,
                new TorrentInfo { ClientInstanceId = receipt.Client, Hash = receipt.Hash }, key)) return false;
        var data = JsonConvert.SerializeObject(receipt);
        // A reconciled/deleted plan must not be re-created by an observer holding its old receipt.
        var changed = (previous == null
            ? await _dbContext.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key,Data) VALUES ({key},{data}) ON CONFLICT(Key) DO NOTHING", ct)
            : await _dbContext.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={previous}", ct)) == 1;
        if (changed && transaction != null) await transaction.CommitAsync(ct);
        return changed;
    }

    private static void SetPlanState(ImportPlanReceipt receipt)
    {
        receipt.State = receipt.Files.Any(file => file.State == "pending") ? "pending"
            : receipt.Files.Count > 0 && receipt.Files.All(file => file.State == "confirmed") ? "confirmed"
            : receipt.Files.Any(file => file.State == "confirmed") ? "partial" : "blocked";
        if (receipt.State == "confirmed") receipt.AwaitingInitialPayloadProof = false;
        if (!receipt.IsUndispatchedBlockedPlan()) receipt.QueueRejectionReconciled = false;
        if (!receipt.IsUndispatchedMediaRejectionPlan() || receipt.Files.Any(file => file.RejectedMediaHistoryPending)) receipt.MediaRejectionReconciled = false;
    }

    private static Task RecordImportPlanAsync(TorrentInfo torrent, ImportPlanReceipt receipt, string outcome) => WorkerHistory.RecordAsync(new()
    {
        Type = "import",
        SubjectType = "torrent",
        SubjectId = torrent.Hash,
        ClientInstance = torrent.ClientInstanceId,
        Summary = "Import " + outcome + " · " + torrent.Name,
        Outcome = outcome,
        Details = new JObject { ["method"] = "ManualImport", ["files"] = JArray.FromObject(receipt.Files.Take(500)) }.ToString(Formatting.None)
    });

    internal static async Task<bool> IsImportInactiveAsync(TorrentarrConfig config, ArrInstanceConfig arr,
        TorrentInfo torrent, CancellationToken ct, bool includeSecondary = false, ITorrentClientRegistry? registry = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = ArrImportClient.Create(arr);
        var historyInventory = new HashSet<HistoryInventoryEntry>();
        var nativeClient = registry?.GetClient(torrent.ClientInstanceId);
        var queue = await ReadAttributedImportQueueAsync(config, client, torrent, timeout.Token, registry: registry,
            nativeClient: nativeClient, historyInventory: historyInventory);
        if (!queue.All(item => KnownInactiveState(arr.Type, item["trackedDownloadState"]?.Value<string>()))
            || await HasUnfinishedImportCommandAsync(client, torrent.Hash, timeout.Token)) return false;
        if (!includeSecondary)
            return await ImportHistoryInventoryStillCurrentAsync(config, registry, torrent, historyInventory, timeout.Token, nativeClient);

        var endpoint = RadarrSearchReceipt.CanonicalEndpoint(arr.URI);
        foreach (var other in RemovalImportIntegrations(config, torrent))
        {
            if (other.Type.Equals(arr.Type, StringComparison.OrdinalIgnoreCase)
                && RadarrSearchReceipt.CanonicalEndpoint(other.URI) == endpoint) continue;
            using var secondary = ArrImportClient.Create(other);
            if (await HasUnfinishedImportCommandAsync(secondary, torrent.Hash, timeout.Token)
                || (await ReadAttributedImportQueueAsync(config, secondary, torrent, timeout.Token, registry: registry,
                    nativeClient: nativeClient, historyInventory: historyInventory)).Count != 0) return false;
        }
        return await ImportHistoryInventoryStillCurrentAsync(config, registry, torrent, historyInventory, timeout.Token, nativeClient);
    }

    private static async Task<bool> ImportHistoryInventoryStillCurrentAsync(TorrentarrConfig config,
        ITorrentClientRegistry? registry, TorrentInfo torrent, HashSet<HistoryInventoryEntry> expected, CancellationToken ct,
        ITorrentClient? nativeClient)
    {
        if (expected.Count == 0) return true;
        bool CurrentClient() => nativeClient != null && ReferenceEquals(registry?.GetClient(torrent.ClientInstanceId), nativeClient)
            && (nativeClient.Identity == null || nativeClient.Identity.InstanceId.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase))
            && config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending();
        // Later command/queue reads may outlive the file paths used to exclude an anonymous row.
        return CurrentClient() && await ReadHistoryInventoryAsync(nativeClient!, torrent, ct) is { } inventory
            && ObserveHistoryInventory(expected, inventory) && CurrentClient();
    }

    private static bool KnownInactiveState(string type, string? value)
    {
        var state = value?.ToLowerInvariant();
        return state is "downloading" or "importpending" or "imported" or "ignored"
            || (type.ToLowerInvariant() switch
            {
                "sonarr" or "radarr" => state is "importblocked" or "failedpending" or "failed",
                "lidarr" => state is "importblocked" or "importfailed" or "downloadfailedpending" or "downloadfailed",
                "readarr" => state is "importfailed" or "downloadfailedpending" or "downloadfailed",
                _ => false
            });
    }

    private static async Task<bool> HasUnfinishedImportCommandAsync(IArrImportClient client, string hash, CancellationToken ct)
        => HasUnfinishedImportCommand(await client.ReadImportAsync("command", ct, activeCommandsOnly: true) as JArray
            ?? throw new IOException("Invalid import command evidence."), hash);

    private static bool HasUnfinishedImportCommand(JArray commands, string hash)
    {
        foreach (var command in commands.Cast<JObject>())
        {
            if (!ArrCommandInventory.IsActive(command["status"]!.Value<string>())) continue;
            var body = command["body"] as JObject;
            var name = command["name"]!.Value<string>()!.ToLowerInvariant();
            var import = name is "manualimport" or "downloadedmoviesscan" or "downloadedepisodesscan"
                or "downloadedalbumsscan" or "downloadedbooksscan";
            var ids = DownloadIds(command).Concat(DownloadIds(body)).ToArray();
            var anonymousFiles = false;
            if (body?.Property("files", StringComparison.OrdinalIgnoreCase) is { } fileProperty
                && (fileProperty.Name != "files" || fileProperty.Value.Type is not (JTokenType.Array or JTokenType.Null)))
                throw new IOException("Invalid Arr command file evidence.");
            // RenameFiles carries library file IDs in all four Arrs, not import file objects.
            if (body?["files"] is JArray files
                && !(name == "renamefiles" && files.All(file => file is JValue { Type: JTokenType.Integer, Value: long id }
                    && id is > 0 and <= int.MaxValue)))
            {
                if (files.Any(file => file is not JObject)) throw new IOException("Invalid Arr command file evidence.");
                var fileIds = files.Cast<JObject>().Select(file => DownloadIds(file).ToArray()).ToArray();
                anonymousFiles = ids.Length == 0 && fileIds.Any(file => file.Length == 0);
                ids = ids.Concat(fileIds.SelectMany(file => file)).ToArray();
            }
            if (ids.Any(id => id.Equals(hash, StringComparison.OrdinalIgnoreCase))
                || import && (ids.Length == 0 || anonymousFiles))
                return true;
        }
        return false;

        static IEnumerable<string> DownloadIds(JObject? item)
        {
            if (item == null) yield break;
            foreach (var field in new[] { "downloadClientId", "downloadId" })
            {
                var properties = item.Properties().Where(p => p.Name.Equals(field, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (properties.Length > 1 || properties.Length == 1
                    && (properties[0].Name != field || properties[0].Value.Type is not (JTokenType.String or JTokenType.Null)))
                    throw new IOException("Invalid Arr command download identity.");
                if (properties.FirstOrDefault()?.Value.Value<string>() is { } id && !string.IsNullOrWhiteSpace(id)) yield return id;
            }
        }
    }

    private Task<JArray> ReadAttributedImportQueueAsync(IArrImportClient client, TorrentInfo torrent, CancellationToken ct,
        bool requireUnambiguousHash = false, HashSet<HistoryInventoryEntry>? historyInventory = null)
        => ReadAttributedImportQueueAsync(_config, client, torrent, ct, registry: _qbitManager,
            requireUnambiguousHash: requireUnambiguousHash, historyInventory: historyInventory);

    private static async Task<JArray> ReadAttributedImportQueueAsync(TorrentarrConfig config, IArrImportClient client,
        TorrentInfo torrent, CancellationToken ct, ITorrentClientRegistry? registry = null, ITorrentClient? nativeClient = null,
        bool requireUnambiguousHash = false, HashSet<HistoryInventoryEntry>? historyInventory = null, VerifiedImportMapping? expectedMapping = null)
    {
        var records = await ReadImportQueueRecordsAsync(client, ct);
        var sameHash = records.Where(item => HashMatches(item["downloadId"]?.Value<string>(), torrent.Hash)).ToArray();
        var named = sameHash.Where(item => !string.IsNullOrWhiteSpace(item["downloadClient"]?.Value<string>())).ToArray();
        var anonymous = records.Where(item => string.IsNullOrWhiteSpace(item["downloadId"]?.Value<string>())).ToArray();
        if (requireUnambiguousHash && sameHash.Length == 0 && anonymous.Length > 0)
            throw new IOException("An ID-less Arr queue row prevents verification of legacy rescue history.");
        if (named.Length == 0 && anonymous.Length == 0) return new JArray(sameHash);
        if (client is not IArrActivityClient adapter) throw new IOException("Arr download-client evidence is unavailable.");
        var routes = await ReadQueueClientRoutesAsync(config, adapter, ct);
        if (named.Any(item => !routes.ContainsKey(item["downloadClient"]!.Value<string>()!)))
            throw new IOException("An Arr queue row reports an unverified download client.");

        bool IndependentEndpoint(JObject item) =>
            routes.TryGetValue(item["downloadClient"]?.Value<string>() ?? "", out var route)
            && !route.Instance.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase);
        // Legacy rescue history has no download-client identity and old claims lack a verified route.
        if (requireUnambiguousHash && sameHash.Any(IndependentEndpoint))
            throw new IOException("A foreign same-hash Arr queue row prevents verification of legacy rescue history.");
        var unresolved = anonymous.Where(item => !IndependentEndpoint(item)).ToArray();
        if (unresolved.Length > 0)
        {
            // An ID-less row is not queue clearance unless its independent payload is positively established.
            const string unknown = "An Arr queue row has no verifiable download ID or independent payload.";
            if (unresolved.Any(item => !string.IsNullOrWhiteSpace(item["downloadClient"]?.Value<string>())
                    && !routes.ContainsKey(item["downloadClient"]!.Value<string>()!))
                || config.GetTorrentClient(torrent.ClientInstanceId) is not { Disabled: false } settings
                || QueueClientHost(settings) is not { } host
                || !routes.Values.Any(route => route.Instance.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)))
                throw new IOException(unknown);
            var outputs = unresolved.Select(item => item["outputPath"]?.Value<string>()).ToArray();
            if (outputs.Any(output => QueuePayloadPath(output) == null
                || RescueOutputMatches(torrent, output, settings.Maintenance.PathMappings))) throw new IOException(unknown);
            nativeClient ??= registry?.GetClient(torrent.ClientInstanceId);
            bool CurrentClient() => nativeClient != null && (registry == null || ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), nativeClient))
                && (nativeClient.Identity == null || nativeClient.Identity.InstanceId.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase))
                && config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending();
            historyInventory ??= new();
            if (!CurrentClient() || await ReadHistoryInventoryAsync(nativeClient!, torrent, ct) is not { } inventory
                || !ObserveHistoryInventory(historyInventory, inventory)) throw new IOException(unknown);

            var mappings = await adapter.ReadActivityAsync("remotepathmapping", ct);
            var mapping = new VerifiedImportMapping(host, ParkingClientIdentity(settings), mappings);
            if (expectedMapping != null && (expectedMapping.ClientEndpoint != mapping.ClientEndpoint
                || !expectedMapping.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
                || !SameQueueMappings(host, expectedMapping.Mappings, mappings))) throw new IOException(unknown);
            // A nested file mapping need not apply to the torrent's content root.
            var indexed = IndexMappedHistoryPaths(config, torrent, null, mapping, inventory);
            if (indexed == null) throw new IOException(unknown);
            var aliases = indexed.QueuePaths.Select(NormalizeQueueAlias).ToArray();
            if (outputs.Select(output => NormalizeQueueAlias(QueuePayloadPath(output)!))
                .Any(output => aliases.Any(alias => QueueAliasesOverlap(output, alias)))) throw new IOException(unknown);
            if (await ReadHistoryInventoryAsync(nativeClient!, torrent, ct) is not { } currentInventory
                || !ObserveHistoryInventory(historyInventory, currentInventory) || !CurrentClient()) throw new IOException(unknown);
        }
        // Unnamed same-hash rows remain in scope. Only an independently verified endpoint may exclude one.
        return new JArray(sameHash.Where(item => !IndependentEndpoint(item)));
    }

    // Treat repeated separators and Windows trailing dots/spaces as potential aliases.
    private static string NormalizeQueueAlias(string value) => "/" + string.Join('/', value.Replace('\\', '/')
        .Split('/', StringSplitOptions.RemoveEmptyEntries).Select(part => part.Normalize().TrimEnd('.', ' ')));

    private static bool QueueAliasesOverlap(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase)
        || left == "/" || right == "/"
        || left.StartsWith(right + "/", StringComparison.OrdinalIgnoreCase) || right.StartsWith(left + "/", StringComparison.OrdinalIgnoreCase);

    private static Task<List<JObject>> ReadImportQueueRecordsAsync(IArrImportClient client, CancellationToken ct) =>
        ArrQueuePaging.ReadAllAsync<JObject>(async (page, size) =>
        {
            var response = ArrQueuePaging.ValidatePage(await client.ReadImportAsync(
                $"queue?page={page}&pageSize={size}&includeUnknownSeriesItems=true&includeUnknownMovieItems=true&includeUnknownArtistItems=true&includeUnknownAuthorItems=true", ct), page);
            return (response["page"]!.Value<int>(), response["pageSize"]!.Value<int>(),
                response["totalRecords"]!.Value<int>(), ((JArray)response["records"]!).Cast<JObject>().ToList());
        }, item => item["id"]!.Value<int>(), ct);

    private static bool IsSelectedImportMedia(TorrentFileRecord file, string name, FileFilterMatcher matcher,
        string type, SharedFileFilterService.View? filters) =>
        file.Priority > 0 && IsImportMedia(name, type) && IsAllowedByImportFilters(name, matcher, filters);

    private static bool IsAllowedByImportFilters(string name, FileFilterMatcher matcher, SharedFileFilterService.View? filters)
        => matcher.LocalReason(name) == null && filters?.Match(name) == null;

    internal static bool IsImportMedia(string name, string type)
    {
        var suffix = Path.GetExtension(name).ToLowerInvariant();
        return type switch
        {
            // Native MediaFileExtensions.cs from Sonarr 3–5, Radarr 3–7 and Lidarr 1–4;
            // keep existing recognized formats conservatively without changing the user allowlist.
            "radarr" or "sonarr" => suffix is ".mkv" or ".mp4" or ".avi" or ".mov" or ".wmv" or ".flv" or ".webm"
                or ".m4v" or ".ts" or ".m2ts" or ".mpg" or ".mpeg" or ".vob" or ".ogm" or ".strm"
                or ".3gp" or ".asf" or ".asx" or ".avc" or ".bin" or ".bivx" or ".dat" or ".divx" or ".dv"
                or ".dvr-ms" or ".fli" or ".ifo" or ".img" or ".iso" or ".m2v" or ".m3u" or ".nrg" or ".nsv"
                or ".nuv" or ".ogv" or ".pva" or ".qt" or ".rm" or ".rmvb" or ".svq3" or ".ty" or ".viv"
                or ".vp3" or ".wpl" or ".wtv" or ".xvid" || type == "radarr" && suffix == ".mk3d",
            "lidarr" => suffix is ".flac" or ".mp3" or ".m4a" or ".aac" or ".ogg" or ".opus" or ".wav" or ".wma"
                or ".aiff" or ".alac" or ".ape" or ".dsf" or ".dff" or ".wv"
                or ".mp2" or ".m4b" or ".m4p" or ".oga" or ".aif" or ".aifc",
            _ => suffix is not (".!qb" or ".parts") && ArrSectionHelper.ReadarrAllowlist.Contains(suffix)
        };
    }

    private static TorrentContentScan.ImportVerdict VerifiedMediaVerdict(TorrentContentScan.Scan? scan, TorrentFileRecord file,
        PathMappingResult local, PathMappingService paths)
    {
        if (!MediaValidationService.RequiresProbe(file.Name)) return TorrentContentScan.ImportVerdict.NotRequired;
        if (local.LocalPath == null || local.LocalRoot == null || paths.ValidateLocalPath(local.LocalPath, local.LocalRoot, true) != null)
            return TorrentContentScan.ImportVerdict.Pending;
        return TorrentContentScan.ForImport(scan, file, local.LocalPath);
    }

    private const string MediaInspectionPending = "Native media inspection is pending.";

    private bool MediaInspectionAdvanced(ImportPlanReceipt receipt, ArrInstanceConfig arr, TorrentInfo torrent)
    {
        var pending = receipt.Files.Where(file => file.Reason == MediaInspectionPending && file.NativeFileIndex.HasValue)
            .Select(file => file.NativeFileIndex!.Value).ToHashSet();
        if (pending.Count == 0) return false;
        var shared = _sharedFilters?.Capture(arr.Torrent);
        var scan = TorrentContentScan.ReadSettled(_dbContext, torrent, TorrentContentScan.Policy(_config, torrent, arr.Torrent, shared));
        return scan?.Files.Any(file => pending.Contains(file.Index) && file.NativeVersion != null && file.ProbeRevision == TorrentContentScan.CurrentProbeRevision && file.Verdict is "valid" or "invalid") == true;
    }

    private async Task<List<PreparedImport>> PrepareImportFilesAsync(TorrentInfo torrent, ArrInstanceConfig arr, IArrImportClient client,
        JArray queue, IReadOnlyList<TorrentFileRecord> inventory, JArray preview, CancellationToken ct, ISet<string>? rejectedMediaPaths = null)
    {
        if (preview.Count > 1000 || inventory.Count > 10000 || preview.Any(item => item is not JObject))
            throw new IOException("Invalid or excessive import inventory.");
        var inventoryPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in inventory)
            if (!TryImportFilePath(torrent, file.Name, out _, out var path) || !inventoryPaths.Add(ClientPathKey(path)))
                throw new IOException("Torrent inventory has an ambiguous or repeated file path.");
        var matcher = new FileFilterMatcher(arr.Torrent);
        var filters = _sharedFilters?.Capture(arr.Torrent);
        if (arr.Torrent.SharedFileFilters.Count > 0 && filters?.Available != true) throw new IOException("Shared file filters are unavailable.");
        var settings = _config.GetTorrentClient(torrent.ClientInstanceId) ?? throw new IOException("Client settings are unavailable.");
        var paths = new PathMappingService();
        var type = arr.Type.ToLowerInvariant();
        var scan = TorrentContentScan.ReadSettled(_dbContext, torrent, TorrentContentScan.Policy(_config, torrent, arr.Torrent, filters), inventory);
        var result = new List<PreparedImport>();
        var evidence = new Dictionary<string, JToken>(StringComparer.Ordinal);
        async Task<JToken> Read(string resource)
        {
            if (!evidence.TryGetValue(resource, out var value)) evidence[resource] = value = await client.ReadImportAsync(resource, ct);
            return value;
        }
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in inventory)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryImportFilePath(torrent, file.Name, out var name, out var ownedPath))
                throw new IOException("Torrent file path is ambiguous or escapes its download root.");
            if (!IsSelectedImportMedia(file, name, matcher, type, filters)) continue;
            var local = settings.Maintenance.PathMappings.Count > 0 ? paths.Resolve(ownedPath, settings.Maintenance.PathMappings)
                : new PathMappingResult(ownedPath, LocalRoot: torrent.SavePath);
            var probeVerdict = VerifiedMediaVerdict(scan, file, local, paths);
            if (probeVerdict == TorrentContentScan.ImportVerdict.Invalid)
            {
                // A proven rejection retires only an undispatched selection; historic imports remain evidence.
                rejectedMediaPaths?.Add(ClientPathKey(ownedPath));
                continue;
            }
            if (_mediaScanRequired && probeVerdict == TorrentContentScan.ImportVerdict.Pending && scan?.CheckedAt != null)
                await TorrentContentScan.InvalidateAsync(_dbContext, torrent, scan, ct);
            var aliases = new HashSet<string>(StringComparer.Ordinal) { ClientPathKey(ownedPath) };
            if (local.LocalPath != null) aliases.Add(ClientPathKey(local.LocalPath));
            var owned = ClientPathKey(ownedPath);
            if (!NativeClientPath.MatchesPrefix(ownedPath, torrent.ContentPath)) throw new IOException("Torrent file is outside its content path.");
            foreach (var item in queue)
            {
                var output = item["outputPath"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(output)) continue;
                if (TranslateImportPath(ownedPath, torrent.ContentPath, output) is { } translated) aliases.Add(translated);
                if (ImportPathEquals(ownedPath, torrent.ContentPath) && AppendImportPath(output, name.Split('/')[^1]) is { } inFolder)
                    aliases.Add(inFolder);
            }
            var matches = preview.OfType<JObject>().Where(item => aliases.Contains(ClientPathKey(item["path"]?.Value<string>()))).ToArray();
            var decision = new ImportPlanFile { OwnedPath = owned, NativeOwnedPath = ownedPath, NativeFileIndex = file.Index, Path = matches.Length == 1 ? matches[0]["path"]!.Value<string>()! : ownedPath };
            var info = local.LocalPath == null ? null : new FileInfo(local.LocalPath);
            string? payloadReason = file.Progress != 1 ? "File is incomplete."
                : local.LocalPath == null || local.LocalRoot == null || paths.ValidateLocalPath(local.LocalPath, local.LocalRoot, true) != null ? "Payload is missing, inaccessible or unsafe."
                : info == null || !info.Exists || info.Length <= 0 || file.Size != info.Length ? "Payload size does not match the completed torrent file." : null;
            if (payloadReason == null) decision.PayloadStamp = ImportFingerprint(owned, info!.Length, info.LastWriteTimeUtc.Ticks);
            var reason = payloadReason ?? (_mediaScanRequired && probeVerdict == TorrentContentScan.ImportVerdict.Pending
                ? MediaInspectionPending : null) ?? (matches.Length != 1 ? "Arr preview does not identify exactly one owned file."
                : !used.Add(ClientPathKey(decision.Path)) ? "Arr preview ambiguously maps multiple torrent files to one source." : null);
            JObject? payload = null;
            if (reason == null)
            {
                var candidate = matches[0];
                if (ArrQueuePaging.HasAmbiguousFields(candidate) || candidate["path"]?.Type != JTokenType.String
                    || candidate["downloadId"]?.Type != JTokenType.String
                    || !string.Equals(candidate["downloadId"]?.Value<string>(), torrent.Hash, StringComparison.OrdinalIgnoreCase)
                    || candidate["size"] is not JValue { Type: JTokenType.Integer, Value: long size } || size != info!.Length
                    || candidate["quality"] is not JObject quality || ArrQueuePaging.HasAmbiguousFields(quality)
                    || quality["quality"] is not JObject qualityType || ArrQueuePaging.HasAmbiguousFields(qualityType)
                    || FormatInteger(qualityType["id"]) is not > 0)
                    reason = "Arr preview lacks consistent download, size or quality evidence.";
                else
                {
                    // Retain original message boundaries. Joining them for display loses exact matching information.
                    if (candidate["rejections"] is JArray sourceRejections && sourceRejections.All(item => item is JObject
                            && !string.IsNullOrWhiteSpace(item["reason"]?.Value<string>())))
                        decision.RejectionMessages = sourceRejections.Select(item => item["reason"]!.Value<string>()!).ToArray();
                    payload = await PrepareImportTargetAsync(type, candidate, decision, arr.Search.ForceMinimumCustomFormat, Read, ct);
                    if (payload == null) reason = decision.Reason;
                    else if (candidate["rejections"] is not JArray rejections) reason = "Arr rejection evidence is unavailable.";
                    else if (rejections.Count > 0 && !arr.Torrent.RescueBlockedImports)
                        reason = "Arr rejected this file: " + string.Join("; ", rejections.Select(rejection => rejection["reason"]?.Value<string>() ?? "Unknown rejection"));
                    else if (rejections.Any(rejection => !IsImportPolicyRejection(rejection["reason"]?.Value<string>())))
                        reason = "Arr reports a structural or unrecognized rejection: " + string.Join("; ", rejections.Select(rejection => rejection["reason"]?.Value<string>()));
                }
                decision.Source = ImportFingerprint(owned, info!.Length, info.LastWriteTimeUtc.Ticks, decision.ParentId, string.Join(',', decision.MediaIds));
                decision.Fingerprint = ImportFingerprint(decision.Source, candidate["quality"], candidate["languages"], candidate["releaseGroup"],
                    candidate["indexerFlags"], candidate["releaseType"], candidate["rejections"], decision.IncomingScore,
                    string.Join(',', decision.ExistingScores), decision.Fingerprint);
            }
            decision.State = reason == null ? "ready" : "blocked";
            decision.Reason = reason ?? "Identified file passes import policy.";
            result.Add(new(decision, reason == null ? payload : null, local.LocalPath, info?.Exists == true ? info.Length : 0,
                info?.Exists == true ? info.LastWriteTimeUtc.Ticks : 0, PreviewOmitted: matches.Length == 0, LocalRoot: local.LocalRoot));
        }
        var ambiguousPaths = result.GroupBy(item => ClientPathKey(item.Decision.Path))
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var duplicateTargets = type == "readarr" ? new HashSet<int>() : result.Where(item => item.Payload != null)
            .SelectMany(item => item.Decision.MediaIds).GroupBy(id => id).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        foreach (var item in result.Where(item => ambiguousPaths.Contains(ClientPathKey(item.Decision.Path))
            || item.Decision.MediaIds.Any(duplicateTargets.Contains)))
        { item.Decision.State = "blocked"; item.Decision.Reason = "Multiple source files ambiguously target the same media."; }
        if (result.Count == 0) result.Add(new(new() { Reason = "No allowed media files are available for import." }, null, null, 0, 0));
        return result;
    }

    // Override selection policy, never filesystem, parsing, identity or integrity failures.
    internal static bool IsImportPolicyRejection(string? reason) => reason != null && new[]
    {
        "Not a Custom Format upgrade", "Not an upgrade for existing", "Not a quality upgrade", "Existing file meets cutoff",
        "Quality for release in queue already meets cutoff", "Release was matched to movie by ID", "Found matching movie via grab history, but release was matched to movie by ID",
        "Quality is not wanted in profile", "Quality is not allowed in this quality profile", "Custom Format score is below minimum",
        "Not a preferred word upgrade"
    }.Any(prefix => reason.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static string ImportFingerprint(params object?[] parts) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(parts))));

    internal const string SonarrInstalledFileUnavailable = "Sonarr installed-file metadata is unavailable (HTTP 500); preserve existing files and retry.";

    private static bool ExactMedia(JToken? value, int id) => value is JObject item
        && !ArrQueuePaging.HasAmbiguousFields(item) && FormatInteger(item["id"]) == id;

    private static bool ExactFileOwner(JToken? value, int fileId, string ownerField, int ownerId) =>
        ExactMedia(value, fileId) && FormatInteger(value![ownerField]) == ownerId;

    private static bool ExactOptionalField(JObject item, string field) =>
        item.Property(field, StringComparison.OrdinalIgnoreCase) is not { Name: var name } || name == field;

    private static int? NativeFileId(JObject item, string kind, string ownerField, int ownerId)
    {
        var link = kind + "FileId";
        var embeddedName = kind + "File";
        if (ArrQueuePaging.HasAmbiguousFields(item) || !ExactOptionalField(item, link)
            || !ExactOptionalField(item, embeddedName) || !ExactOptionalField(item, "hasFile")) return null;
        var rawId = item[link];
        var fileId = FormatInteger(rawId);
        var presence = item["hasFile"];
        var embedded = item[embeddedName];
        var hasEmbedded = embedded is { Type: not JTokenType.Null };
        if (rawId != null && fileId is not >= 0 || presence is { Type: not (JTokenType.Boolean or JTokenType.Null) }) return null;
        if (hasEmbedded)
        {
            if (embedded is not JObject || FormatInteger(embedded["id"]) is not (> 0 and var embeddedId)
                || !ExactFileOwner(embedded, embeddedId, ownerField, ownerId)
                || fileId.HasValue && fileId != embeddedId) return null;
            if (kind == "track" && FormatInteger(embedded["albumId"]) != FormatInteger(item["albumId"])) return null;
            if (kind == "movie" && presence?.Type == JTokenType.Boolean) fileId ??= embeddedId;
        }
        if (presence?.Type == JTokenType.Boolean)
        {
            var installed = presence.Value<bool>();
            // Radarr v3 has no top-level file ID, but positively reports hasFile and its embedded file.
            if (kind == "movie" && !installed && !hasEmbedded) fileId ??= 0;
            return fileId.HasValue && installed == (fileId > 0) && (!hasEmbedded || installed) ? fileId : null;
        }
        // Modern Radarr's separately loaded statistics may omit/null hasFile; its native link is authoritative.
        return kind == "movie" && fileId.HasValue ? fileId : null;
    }

    private static async Task<int?> ReadMovieFileIdAsync(Func<string, Task<JToken>> read, JObject movie, int movieId)
    {
        var fileId = NativeFileId(movie, "movie", "movieId", movieId);
        // A legacy boolean alone cannot distinguish a truncated modern response from genuine absence.
        if (fileId == 0 && movie["movieFileId"] == null
            && await read($"moviefile?movieId={movieId}") is not JArray { Count: 0 }) return null;
        return fileId;
    }

    private static async Task<JObject> ReadSonarrEpisodeEvidenceAsync(Func<string, Task<JToken>> read, int seriesId, int episodeId)
    {
        JToken current;
        try { current = await read($"episode/{episodeId}"); }
        catch (ArrApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.InternalServerError)
        {
            var inventory = await read($"episode?seriesId={seriesId}") as JArray ?? throw new IOException("Missing current Sonarr episode inventory.");
            var ids = new HashSet<int>();
            if (inventory.Any(item => !TryReadSiblingLink(item, "seriesId", seriesId, null, "episodeFileId", out var id, out _) || !ids.Add(id)))
                throw new IOException("Sonarr episode inventory is incomplete or ambiguous.");
            current = inventory.SingleOrDefault(item => FormatInteger(item["id"]) == episodeId)
                ?? throw new IOException("Missing requested Sonarr episode in its confirmed parent inventory.");
        }
        if (current is not JObject result || !ExactMedia(result, episodeId) || FormatInteger(result["seriesId"]) != seriesId
            || NativeFileId(result, "episode", "seriesId", seriesId) == null)
            throw new IOException("Sonarr did not verify the current episode identity and file presence.");
        return result;
    }

    private static async Task<JToken> ReadLidarrTrackFileAsync(Func<string, Task<JToken>> read, int fileId, int artistId, int albumId)
    {
        bool IsExact(JToken? file) => ExactFileOwner(file, fileId, "artistId", artistId) && FormatInteger(file!["albumId"]) == albumId;
        JToken detail;
        try { detail = await read($"trackfile/{fileId}"); }
        catch (ArrApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.InternalServerError)
        {
            // Lidarr's detail endpoint also reads audio tags; the ID-filtered list returns the scored resource without that extra read.
            if (await read($"trackfile?trackFileIds={fileId}") is JArray { Count: 1 } files && IsExact(files[0])) return files[0]!;
            throw new IOException("Lidarr did not verify the installed track file and its album.");
        }
        if (!IsExact(detail)) throw new IOException("Lidarr did not verify the installed track file and its album.");
        return detail;
    }

    private static async Task<JArray> ReadVerifiedReadarrFilesAsync(Func<string, Task<JToken>> read, JObject book, int bookId, int authorId)
    {
        var files = await ReadFormatFileListAsync(read, "bookfile", "bookId", bookId);
        if (files.Any(file => FormatInteger(file["bookId"]) != bookId || FormatInteger(file["authorId"]) != authorId
                || !ExactOptionalField((JObject)file, "editionId") || file["editionId"] != null && FormatInteger(file["editionId"]) is not > 0)
            || !ExactOptionalField(book, "hasFile") || book["hasFile"] is { Type: not (JTokenType.Null or JTokenType.Boolean) }
            || book["hasFile"]?.Value<bool?>() is bool hasFile && hasFile != (files.Count > 0)
            || !ArrCatalogInventory.ValidFileCount(book, "bookFileCount") || !ExactOptionalField(book, "foreignEditionId")
            || book["foreignEditionId"] is { Type: not (JTokenType.Null or JTokenType.String) })
            throw new IOException("Book file inventory is inconsistent.");
        var advertised = FormatInteger((book["statistics"] as JObject)?["bookFileCount"]);
        if (advertised > files.Count) throw new IOException("Book file inventory is incomplete.");
        var editions = await read($"edition?bookId={bookId}") as JArray ?? throw new IOException("Missing native book editions.");
        var editionIds = new HashSet<int>();
        var editionKeys = new HashSet<string>(StringComparer.Ordinal);
        var monitored = new List<int>();
        foreach (var edition in editions)
        {
            if (edition is not JObject item || ArrQueuePaging.HasAmbiguousFields(item)
                || FormatInteger(item["id"]) is not (> 0 and var id) || !editionIds.Add(id) || FormatInteger(item["bookId"]) != bookId
                || item["foreignEditionId"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(item["foreignEditionId"]!.Value<string>())
                || !editionKeys.Add(item["foreignEditionId"]!.Value<string>()!) || item["monitored"]?.Type != JTokenType.Boolean)
                throw new IOException("Invalid or repeated native book edition.");
            if (!item["monitored"]!.Value<bool>()) continue;
            if (!string.Equals(item["foreignEditionId"]!.Value<string>(), book["foreignEditionId"]?.Value<string>(), StringComparison.Ordinal))
                throw new IOException("Book statistics do not identify their monitored edition.");
            monitored.Add(id);
        }
        // No monitored edition means there is no authoritative count, not that every edition is empty.
        var noMonitoredEdition = monitored.Count == 0 && string.IsNullOrEmpty(book["foreignEditionId"]?.Value<string>())
            && advertised == null && files.Count == 0;
        bool HasEdition(JToken file) => ExactOptionalField((JObject)file, "editionId")
            && FormatInteger(file["editionId"]) is > 0 and var id && editionIds.Contains(id);
        if (!noMonitoredEdition)
        {
            if (monitored.Count != 1 || advertised == null) throw new IOException("Book file inventory cannot be confirmed against a monitored edition.");
            var monitoredId = monitored[0];
            // Stock file resources omit editionId. Only a sole known edition makes the monitored count apply to every file.
            if (editionIds.Count == 1 && advertised == files.Count && files.All(file => file["editionId"] == null || FormatInteger(file["editionId"]) == monitoredId)) return files;
            if (!files.All(HasEdition) || files.Count(file => FormatInteger(file["editionId"]) == monitoredId) != advertised)
                throw new IOException("Book file inventory does not identify all monitored edition files.");
        }
        // The statistics only count monitored files. Corroborate every other edition through the independent author inventory.
        var authorFiles = await ReadFormatFileListAsync(read, "bookfile", "authorId", authorId);
        if (authorFiles.Any(file => FormatInteger(file["authorId"]) != authorId || FormatInteger(file["bookId"]) is not > 0))
            throw new IOException("Invalid author file inventory.");
        var sameBook = authorFiles.Where(file => FormatInteger(file["bookId"]) == bookId).ToArray();
        if (!sameBook.All(HasEdition) || !sameBook.Select(file => (FormatInteger(file["id"]), FormatInteger(file["editionId"])))
                .ToHashSet().SetEquals(files.Select(file => (FormatInteger(file["id"]), FormatInteger(file["editionId"])))))
            throw new IOException("Book file inventory is incomplete across editions.");
        return files;
    }

    private static bool TryReadSiblingLink(JToken row, string parentField, int parentId, int? albumId, string fileField,
        out int id, out int fileId)
    {
        id = fileId = 0;
        if (row is not JObject item || ArrQueuePaging.HasAmbiguousFields(item)
            || !ReadImportInteger(item["id"], 1, out id) || !ReadImportInteger(item[parentField], 1, out var parent) || parent != parentId
            || albumId.HasValue && (!ReadImportInteger(item["albumId"], 1, out var album) || album != albumId)
            || !ReadImportInteger(item[fileField], 0, out fileId) || item["hasFile"]?.Type != JTokenType.Boolean)
            return false;
        return NativeFileId(item, fileField[..^6], parentField, parentId) == fileId;
    }

    private static bool ReadImportInteger(JToken? value, int minimum, out int result)
    {
        result = 0;
        if (value is not JValue { Type: JTokenType.Integer, Value: long number } || number < minimum || number > int.MaxValue) return false;
        result = (int)number;
        return true;
    }

    private static bool SiblingCountsMatch(JToken owner, string type, int parentId, int? albumId, JToken? releaseId,
        IReadOnlyDictionary<int, int> links)
    {
        var lidarr = type == "lidarr";
        var totalField = lidarr ? "totalTrackCount" : "totalEpisodeCount";
        var installedField = lidarr ? "trackFileCount" : "episodeFileCount";
        if (owner is not JObject media || !ReadImportInteger(media["id"], 1, out var ownerId) || ownerId != (lidarr ? albumId : parentId)
            || lidarr && (!ReadImportInteger(media["artistId"], 1, out var artistId) || artistId != parentId)
            || !ArrCatalogInventory.ValidFileCount(media, totalField) || !ArrCatalogInventory.ValidFileCount(media, installedField)) return false;
        var statistics = media["statistics"] as JObject;
        var total = statistics?[totalField]?.Value<int?>();
        var installed = statistics?[installedField]?.Value<int?>();
        // Both applications count media links, not distinct files: a file may cover several tracks or episodes.
        if (total.HasValue && total != links.Count || installed.HasValue && installed != links.Values.Count(fileId => fileId > 0)) return false;
        if (total.HasValue || installed.HasValue) return true;
        // Older Lidarr omits statistics for unreleased albums. The one monitored release still carries its total track count.
        if (!lidarr || !ReadImportInteger(releaseId, 1, out var selectedReleaseId) || media["releases"] is not JArray releases) return false;
        var releaseIds = new HashSet<int>();
        var selected = 0;
        int? releaseTotal = null;
        foreach (var release in releases)
        {
            if (release is not JObject resource || ArrQueuePaging.HasAmbiguousFields(resource)
                || !ReadImportInteger(resource["id"], 1, out var id) || !releaseIds.Add(id)
                || !ReadImportInteger(resource["albumId"], 1, out var album) || album != albumId
                || resource["monitored"]?.Type != JTokenType.Boolean) return false;
            if (!resource["monitored"]!.Value<bool>()) continue;
            selected++;
            if (id == selectedReleaseId && ReadImportInteger(resource["trackCount"], 1, out var count)) releaseTotal = count;
        }
        return selected == 1 && releaseTotal == links.Count;
    }

    private static async Task<JObject?> PrepareImportTargetAsync(string type, JObject candidate, ImportPlanFile decision,
        bool enforceMinimum, Func<string, Task<JToken>> read, CancellationToken ct)
    {
        var parentName = type switch { "radarr" => "movie", "sonarr" => "series", "lidarr" => "artist", _ => "author" };
        var parent = candidate[parentName] as JObject;
        var childrenName = type switch { "sonarr" => "episodes", "lidarr" => "tracks", "readarr" => "books", _ => "" };
        var children = type is "radarr" or "readarr"
            ? new JArray(candidate[type == "radarr" ? "movie" : "book"]?.DeepClone() ?? JValue.CreateNull())
            : candidate[childrenName] as JArray;
        if (parent == null || ArrQueuePaging.HasAmbiguousFields(parent) || FormatInteger(parent["id"]) is not (> 0 and var parentId)
            || children is not { Count: > 0 } || children.Any(child => child is not JObject media || ArrQueuePaging.HasAmbiguousFields(media)
                || FormatInteger(media["id"]) is not > 0 || !ExactOptionalField(media, parentName + "Id")
                || media[parentName + "Id"] != null && FormatInteger(media[parentName + "Id"]) != parentId))
        { decision.Reason = "Arr has not unambiguously identified the media."; return null; }
        var ids = children.Select(child => FormatInteger(child["id"])!.Value).Order().ToArray();
        if (ids.Distinct().Count() != ids.Length) { decision.Reason = "Arr supplied duplicate media identities."; return null; }
        var albumId = type == "lidarr" && candidate["album"] is JObject albumCandidate && !ArrQueuePaging.HasAmbiguousFields(albumCandidate)
            ? FormatInteger(albumCandidate["id"]) : null;
        var releaseId = type == "lidarr" ? FormatInteger(candidate["albumReleaseId"]) : null;
        if (type == "lidarr" && (albumId is not > 0 || releaseId is not > 0 || children.Any(child => FormatInteger(child["albumId"]) != albumId)))
        { decision.Reason = "Arr has not identified one album release and its tracks."; return null; }
        if (type == "readarr" && (candidate["foreignEditionId"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(candidate["foreignEditionId"]!.Value<string>())))
        { decision.Reason = "Arr has not identified a book edition."; return null; }
        decision.ParentId = parentId;
        decision.MediaIds = ids;
        var currentParent = await ReadFormatResourceAsync(read, parentName, parentId);
        var profileOwner = type switch
        {
            "lidarr" => await ReadFormatResourceAsync(read, "album", albumId!.Value),
            "readarr" => await ReadFormatResourceAsync(read, "book", ids.Single()),
            _ => currentParent
        };
        if (type is "lidarr" or "readarr" && FormatInteger(profileOwner[parentName + "Id"]) != parentId)
            throw new IOException("Current media does not belong to its identified parent.");
        var profile = type is "lidarr" or "readarr" ? await ReadEffectiveFormatProfileAsync(read, profileOwner, currentParent)
            : await ReadFormatProfileAsync(read, currentParent);
        var incoming = CustomFormatScore(candidate, profile);
        decision.IncomingScore = incoming;
        var existingScores = new List<int?>();
        var fileIds = new List<int>();
        var selectedLinks = new Dictionary<int, int>();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var childName = type switch { "radarr" => "movie", "sonarr" => "episode", "lidarr" => "track", _ => "book" };
            var current = type == "radarr" ? currentParent : type == "lidarr"
                ? (await read($"track?trackIds={id}") as JArray)?.SingleOrDefault() ?? throw new IOException("Missing current track.")
                : type == "sonarr" ? await ReadSonarrEpisodeEvidenceAsync(read, parentId, id) : profileOwner;
            if (current is not JObject item || !ExactMedia(item, id)
                || type != "radarr" && FormatInteger(item[parentName + "Id"]) != parentId
                || type == "lidarr" && FormatInteger(item["albumId"]) != albumId)
                throw new IOException("Current item does not belong to its identified parent.");
            var fileIdName = childName + "FileId";
            int? fileId = null;
            if (type is "sonarr" or "lidarr")
            {
                if (!TryReadSiblingLink(item, parentName + "Id", parentId, albumId, fileIdName, out var mediaId, out var linkedFile)
                    || mediaId != id) throw new IOException("Current media file link is unavailable or inconsistent.");
                selectedLinks.Add(id, linkedFile);
                fileId = linkedFile;
            }
            else if (type == "radarr") fileId = await ReadMovieFileIdAsync(read, item, id);
            if (type != "readarr" && fileId == null) throw new IOException("Missing or inconsistent current file identity.");
            JArray existingFiles;
            try
            {
                existingFiles = type == "readarr" ? await ReadVerifiedReadarrFilesAsync(read, item, id, parentId) : fileId > 0
                    ? new JArray(type == "lidarr" ? await ReadLidarrTrackFileAsync(read, fileId.Value, parentId, albumId!.Value)
                        : await read($"{childName}file/{fileId}"))
                    : new JArray();
            }
            catch (ArrApiException ex) when (type == "sonarr" && ex.StatusCode == System.Net.HttpStatusCode.InternalServerError)
            {
                decision.Reason = SonarrInstalledFileUnavailable;
                return null;
            }
            foreach (var existing in existingFiles)
            {
                if (FormatInteger(existing["id"]) is not (> 0 and var installedId)
                    || type != "readarr" && (installedId != fileId || !ExactFileOwner(existing, installedId, parentName + "Id", parentId)))
                    throw new IOException("Missing current file metadata or native owner.");
                fileIds.Add(installedId);
                existingScores.Add(CustomFormatScore(existing, profile));
            }
        }
        if (type is "sonarr" or "lidarr" && fileIds.Count > 0)
        {
            var sonarr = type == "sonarr";
            var inventoryResource = sonarr ? $"episode?seriesId={parentId}" : $"track?albumId={albumId}";
            var siblings = await read(inventoryResource) as JArray ?? throw new IOException("Missing current media inventory.");
            var fileField = sonarr ? "episodeFileId" : "trackFileId";
            var links = new Dictionary<int, int>();
            foreach (var sibling in siblings)
                if (!TryReadSiblingLink(sibling, parentName + "Id", parentId, albumId, fileField, out var siblingId, out var linkedFile)
                    || !links.TryAdd(siblingId, linkedFile)) throw new IOException("Invalid or repeated sibling media identity or file link.");
            if (selectedLinks.Any(pair => !links.TryGetValue(pair.Key, out var linkedFile) || linkedFile != pair.Value))
                throw new IOException("Sibling inventory did not confirm every selected file link.");
            var owner = sonarr ? currentParent : await read($"album/{albumId}");
            if (!SiblingCountsMatch(owner, type, parentId, albumId, candidate["albumReleaseId"], links))
                throw new IOException("Sibling media inventory does not match the authoritative library counts.");
            if (links.Any(pair => fileIds.Contains(pair.Value) && !selectedLinks.ContainsKey(pair.Key)))
            { decision.Reason = "Replacing a shared library file would affect media outside this source file's targets."; return null; }
        }
        if (type == "lidarr")
        {
            var album = profileOwner;
            var albumFiles = await ReadFormatFileListAsync(read, "trackfile", "albumId", albumId!.Value);
            if (FormatInteger(album["artistId"]) != parentId || albumFiles.Any(file => FormatInteger(file["albumId"]) != albumId
                || FormatInteger(file["artistId"]) != parentId) || album["releases"] is not JArray releases
                || fileIds.Any(fileId => !albumFiles.Any(file => FormatInteger(file["id"]) == fileId)))
                throw new IOException("Missing current album release or file identity.");
            var releaseIds = new HashSet<int>();
            var monitored = new List<int>();
            foreach (var release in releases)
            {
                if (release is not JObject item || ArrQueuePaging.HasAmbiguousFields(item) || FormatInteger(item["id"]) is not (> 0 and var id)
                    || !releaseIds.Add(id) || FormatInteger(item["albumId"]) != albumId || item["monitored"]?.Type != JTokenType.Boolean)
                    throw new IOException("Missing or ambiguous native album release identity.");
                if (item["monitored"]!.Value<bool>()) monitored.Add(id);
            }
            if (!releaseIds.Contains(releaseId!.Value) || monitored.Count > 1 || (monitored.Count != 1 || monitored[0] != releaseId)
                && (albumFiles.Count > 0 || !ArrCatalogInventory.ValidFileCount(album, "trackFileCount")
                    || FormatInteger((album["statistics"] as JObject)?["trackFileCount"]) != 0))
            { decision.Reason = "Switching an album release would change existing track identities; review the release in Arr."; return null; }
        }
        decision.ExistingScores = existingScores.ToArray();
        decision.Fingerprint = ImportFingerprint(fileIds);
        var formatAssessment = AssessCustomFormat(incoming, existingScores, enforceMinimum, ReadMinimumFormatScore(profile));
        if (formatAssessment != FormatAssessment.Accepted)
        {
            decision.Reason = formatAssessment switch
            {
                FormatAssessment.BelowCurrent => "Incoming custom-format score is lower than an existing item.",
                FormatAssessment.BelowMinimum => "Incoming custom-format score is below the quality profile minimum.",
                _ => "Required custom-format scores are unavailable."
            };
            return null;
        }
        var payload = new JObject
        {
            ["path"] = candidate["path"]!.DeepClone(),
            ["downloadId"] = candidate["downloadId"]!.DeepClone(),
            [parentName + "Id"] = parentId,
            ["quality"] = candidate["quality"]!.DeepClone()
        };
        if (type is "sonarr" or "lidarr") payload[type == "sonarr" ? "episodeIds" : "trackIds"] = new JArray(ids);
        if (type == "readarr")
        {
            payload["bookId"] = ids[0];
            payload["foreignEditionId"] = candidate["foreignEditionId"]!.DeepClone();
        }
        if (type == "lidarr")
        {
            decision.AlbumId = albumId!.Value;
            payload["albumId"] = albumId.Value;
            payload["albumReleaseId"] = releaseId!.Value;
        }
        foreach (var field in new[] { "languages", "releaseGroup", "folderName", "indexerFlags", "releaseType" })
            if (candidate[field] != null) payload[field] = candidate[field]!.DeepClone();
        return payload;
    }

    private static JObject? SelectFormatProfile(JToken inventory, int? id)
    {
        if (inventory is not JArray profiles || profiles.Any(item => item is not JObject profile
            || ArrQueuePaging.HasAmbiguousFields(profile) || FormatInteger(profile["id"]) is not > 0
            || !ArrCatalogInventory.OptionalInteger(profile["minFormatScore"])
            || profile.Property("minFormatScore", StringComparison.OrdinalIgnoreCase)?.Name is not (null or "minFormatScore"))
            || profiles.Select(item => FormatInteger(item["id"])).Distinct().Count() != profiles.Count)
            throw new IOException("Arr quality profile inventory is incomplete or ambiguous.");
        return profiles.Cast<JObject>().SingleOrDefault(profile => FormatInteger(profile["id"]) == id);
    }

    internal static int? CustomFormatScore(JToken file, JObject? profile)
    {
        if (file is not JObject item || ArrQueuePaging.HasAmbiguousFields(item)) return null;
        if (file["customFormatScore"] is { Type: not JTokenType.Null } native) return FormatInteger(native);
        if (file["customFormats"] is not JArray formats || profile?["formatItems"] is not JArray weights
            || formats.Any(format => format is not JObject value || ArrQueuePaging.HasAmbiguousFields(value)
                || FormatInteger(format["id"]) is not > 0)
            || formats.Select(format => FormatInteger(format["id"])).Distinct().Count() != formats.Count
            || weights.Any(weight => weight is not JObject value || ArrQueuePaging.HasAmbiguousFields(value)
                || FormatInteger(weight["format"]) is not > 0 || FormatInteger(weight["score"]) == null)
            || weights.Select(weight => FormatInteger(weight["format"])).Distinct().Count() != weights.Count)
            return null;
        var byFormat = weights.ToDictionary(weight => FormatInteger(weight["format"])!.Value,
            weight => FormatInteger(weight["score"])!.Value);
        var score = 0;
        foreach (var format in formats)
        {
            if (!byFormat.TryGetValue(FormatInteger(format["id"])!.Value, out var weight)) return null;
            score = checked(score + weight);
        }
        return score;
    }

    private Task<bool> ImportReceiptIsCurrentAsync(string key, string json, CancellationToken ct) =>
        _dbContext.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key == key && row.Data == json, ct);

    private enum ImportPayloadProof { Unavailable, Matches, Changed }

    private Task<ImportPayloadProof> ReadImportPayloadProofAsync(TorrentInfo torrent, ImportPlanReceipt receipt,
        CancellationToken ct, IReadOnlySet<ImportPlanFile>? provenMoves = null, List<string>? newSelection = null, bool requireNativeSpelling = false,
        HashSet<HistoryInventoryEntry>? historyInventory = null, Action? observeIncompletePayload = null,
        Action? observeChangedSourceStamp = null, IReadOnlyList<ImportPlanFile>? settlementFiles = null,
        Action? observeNewSelectedMedia = null, string? originalCategory = null) =>
        _qbitManager.GetClient(torrent.ClientInstanceId) is { } client
            ? ReadImportPayloadProofAsync(_dbContext, client, _config, _sharedFilters, torrent, receipt, ct, provenMoves, newSelection,
                requireNativeSpelling: requireNativeSpelling, allowNativeHistoryOnly: true, historyInventory: historyInventory,
                observeIncompletePayload: observeIncompletePayload, observeChangedSourceStamp: observeChangedSourceStamp, settlementFiles: settlementFiles,
                observeNewSelectedMedia: observeNewSelectedMedia, originalCategory: originalCategory)
            : Task.FromResult(ImportPayloadProof.Unavailable);

    private async Task<(ImportPayloadProof Proof, bool NewMedia)> ReadConfirmedSourceProofAsync(TorrentInfo torrent, ImportPlanReceipt receipt,
        CancellationToken ct, HashSet<HistoryInventoryEntry>? historyInventory = null, string? originalCategory = null)
    {
        var newMedia = false;
        try
        {
            var proof = await ReadImportPayloadProofAsync(torrent, receipt, ct, historyInventory: historyInventory,
                observeNewSelectedMedia: () => newMedia = true, originalCategory: originalCategory);
            return (proof, newMedia);
        }
        catch (Exception ex) when (newMedia && ex is not OperationCanceledException)
        {
            // A positively identified new selection does not disappear if another native source read fails.
            _logger.LogDebug("Native source clearance deferred after new selected media was observed: {Reason}", DiagnosticText.Error(ex));
            return (ImportPayloadProof.Unavailable, true);
        }
    }

    private static bool ImportSourceMatches(TorrentInfo expected, TorrentInfo? torrent, bool requireComplete) =>
        torrent != null && HashMatches(torrent.Hash, expected.Hash) && torrent.AddedOn == expected.AddedOn && !torrent.IsAutomationExcluded()
        && string.Equals(torrent.EndpointBinding, expected.EndpointBinding, StringComparison.Ordinal)
        && expected.HasObservedCategory && torrent.HasObservedCategory && torrent.Category == expected.Category
        && ImportPathEquals(torrent.SavePath, expected.SavePath)
        && ImportPathEquals(torrent.ContentPath, expected.ContentPath)
        && (!requireComplete || torrent.Progress >= 1 && torrent.ObservedAmountLeft == 0
            && torrent.CompletionOn == expected.CompletionOn && TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State));

    private static async Task<ImportPayloadProof> ReadImportPayloadProofAsync(TorrentarrDbContext db, ITorrentClient client,
        TorrentarrConfig config, SharedFileFilterService? sharedFilters, TorrentInfo expected, ImportPlanReceipt receipt,
        CancellationToken ct, IReadOnlySet<ImportPlanFile>? provenMoves = null, List<string>? newSelection = null, string? originalCategory = null,
        IReadOnlyList<ImportPlanFile>? submittedFiles = null, Func<TorrentInfo, bool>? additionalEvidence = null,
        bool requireNativeSpelling = false, bool allowNativeHistoryOnly = false, HashSet<HistoryInventoryEntry>? historyInventory = null,
        Action? observeIncompletePayload = null, Action? observeChangedSourceStamp = null, IReadOnlyList<ImportPlanFile>? settlementFiles = null,
        bool allowAssociatedReceipt = false, Action? observeNewSelectedMedia = null, bool requireMediaScan = false)
    {
        var category = CategoryRoutingHelper.ResolveProcessingCategory(config, originalCategory ?? expected.Category, expected.ClientInstanceId);
        if (!string.Equals(receipt.ClientEndpointBinding, expected.EndpointBinding, StringComparison.Ordinal)
            || !config.ArrInstances.TryGetValue(receipt.Instance, out var arr) || receipt.Type != arr.Type.ToLowerInvariant()
            || receipt.Server != ArrActivityTracking.ServerKey(arr)) return ImportPayloadProof.Unavailable;
        if ((category == null || CategoryRoutingHelper.FindArrForProcessingCategory(config, category) != receipt.Instance)
            && (!allowAssociatedReceipt || receipt.State != "confirmed" || !HasImportReceiptScope(receipt, expected, receipt.Instance, arr)))
            return ImportPayloadProof.Unavailable;
        FileFilterMatcher matcher;
        try { matcher = new FileFilterMatcher(arr.Torrent); }
        catch (FileFilterMatcher.PatternException) { return ImportPayloadProof.Unavailable; }
        var settings = config.GetTorrentClient(expected.ClientInstanceId);
        var files = submittedFiles ?? settlementFiles ?? (provenMoves == null ? receipt.Files : receipt.Files.Where(file => file.State is "pending" or "confirmed").ToList());
        var legacyPathRisk = receipt.LegacyPathRisk(expected) || receipt.NeedsNativePathProof && EffectiveLegacyPathRisk(expected, settings);
        if (settings is not { Disabled: false } || files.Count == 0 || files.Any(file => string.IsNullOrEmpty(file.OwnedPath)
            || string.IsNullOrEmpty(file.PayloadStamp))) return ImportPayloadProof.Unavailable;
        var strictSpelling = requireNativeSpelling && NativeClientPath.IsWindows(expected.SavePath)
            || RequiresNativeSpelling(expected, settings, files.SelectMany(file => new[] { file.Path, file.MappedHistorySource?.DroppedPath }));
        bool IsExpected(TorrentInfo? torrent) => ImportSourceMatches(expected, torrent, requireComplete: submittedFiles != null)
            && (!strictSpelling || SameNativeSpelling(expected, torrent!)) && (additionalEvidence == null || additionalEvidence(torrent!));
        var current = await client.GetTorrentAsync(expected.Hash, ct);
        if (!IsExpected(current)) return ImportPayloadProof.Unavailable;

        var inventory = await client.GetTorrentFilesAsync(expected.Hash, ct);
        // File inventory is keyed only by hash. Verify the same torrent still owns it.
        if (inventory.Count > 10000 || !TorrentInventoryService.HasUsableFiles(expected, inventory) || !IsExpected(await client.GetTorrentAsync(expected.Hash, ct))
            || !ObserveHistoryInventory(historyInventory, inventory)) return ImportPayloadProof.Unavailable;
        var heldState = inventory.Any(file => file.Priority <= 0 && IsImportMedia(file.Name, receipt.Type))
            ? SharedFileFilterPriorities.Read(db, expected) : null;
        var heldPriorities = heldState?.Entries.Where(entry => entry.Priority > 0).ToList() ?? [];
        var selectionBeforeAliasProbe = heldPriorities.Count == 0 ? null
            : inventory.Select(file => (file.Index, file.Name, file.Size, file.Priority)).ToHashSet();
        var legacyAliases = await SharedFileFilterPriorities.ResolveLegacyAliasesAsync(client, expected, heldPriorities, inventory, ct);
        if (legacyAliases.Count > 0)
        {
            if (legacyAliases.Values.Any(name => name == null)) return ImportPayloadProof.Unavailable;
            // Version evidence may outlive the file observation; refresh both the native selection and identity.
            var currentInventory = await client.GetTorrentFilesAsync(expected.Hash, ct);
            if (currentInventory.Count > 10000 || !TorrentInventoryService.HasUsableFiles(expected, currentInventory)
                || selectionBeforeAliasProbe?.SetEquals(currentInventory.Select(file => (file.Index, file.Name, file.Size, file.Priority))) != true
                || !IsExpected(await client.GetTorrentAsync(expected.Hash, ct))
                || !ObserveHistoryInventory(historyInventory, currentInventory)) return ImportPayloadProof.Unavailable;
            var currentHeldState = SharedFileFilterPriorities.Read(db, expected);
            if (currentHeldState.ReceiptId != heldState!.ReceiptId || !currentHeldState.Entries.SequenceEqual(heldState.Entries))
                return ImportPayloadProof.Unavailable;
            inventory = currentInventory;
        }
        var ownedFiles = new Dictionary<string, (string Remote, TorrentFileRecord File, string Name)>(StringComparer.Ordinal);
        foreach (var file in inventory)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryImportFilePath(current!, file.Name, out var name, out var remote)
                || !NativeClientPath.MatchesPrefix(remote, current!.ContentPath)
                || !ownedFiles.TryAdd(ClientPathKey(remote), (remote, file, name))) return ImportPayloadProof.Unavailable;
        }

        var planned = receipt.Files.Where(file => file.NativeFileIndex == null).Select(file => file.OwnedPath).ToHashSet(StringComparer.Ordinal);
        var plannedIndexes = receipt.Files.Where(file => file.NativeFileIndex.HasValue).Select(file => file.NativeFileIndex!.Value).ToHashSet();
        var confirmed = receipt.Files.Where(file => file.State == "confirmed").ToArray();
        var missingConfirmedPath = confirmed.Any(file => !ownedFiles.TryGetValue(file.OwnedPath, out var observed)
            || file.NativeFileIndex.HasValue && file.NativeFileIndex != observed.File.Index);
        if (missingConfirmedPath && submittedFiles != null) return ImportPayloadProof.Unavailable;
        var added = new List<string>();
        var filters = arr.Torrent.SharedFileFilters.Count > 0 ? sharedFilters?.Capture(arr.Torrent) : null;
        var scan = arr.Torrent.SharedFileFilters.Count > 0 && filters?.Available != true ? null
            : TorrentContentScan.ReadSettled(db, current!, TorrentContentScan.Policy(config, current!, arr.Torrent, filters), inventory);
        var paths = new PathMappingService();
        foreach (var (path, (remote, file, name)) in ownedFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (planned.Contains(path) || plannedIndexes.Contains(file.Index) || !IsImportMedia(name, receipt.Type)) continue;
            // Do not mistake priorities lowered by Torrentarr for a user's deselection.
            if (file.Priority <= 0 && !heldPriorities.Any(entry => entry.Matches(file))
                && !legacyAliases.ContainsKey(file.Index)) continue;
            if (arr.Torrent.SharedFileFilters.Count > 0)
            {
                filters ??= sharedFilters?.Capture(arr.Torrent);
                if (filters?.Available != true) return ImportPayloadProof.Unavailable;
            }
            try
            {
                var local = settings.Maintenance.PathMappings.Count > 0 ? paths.Resolve(remote, settings.Maintenance.PathMappings)
                    : new PathMappingResult(remote, LocalRoot: current!.SavePath);
                if (VerifiedMediaVerdict(scan, file, local, paths) == TorrentContentScan.ImportVerdict.Invalid) continue;
                if (IsAllowedByImportFilters(name, matcher, filters)
                    && (!legacyAliases.TryGetValue(file.Index, out var original) || original == null || filters?.Match(original) == null))
                    added.Add(path);
            }
            catch (FileFilterMatcher.PatternException) { return ImportPayloadProof.Unavailable; }
        }
        // Without the original indices in the current inventory, a changed index or reused
        // filename cannot prove that the user selected genuinely new media.
        var observedIndexes = inventory.Select(file => file.Index).ToHashSet();
        var ambiguousSelection = added.Count > 0 && confirmed.Any(file => file.NativeFileIndex == null
            || !observedIndexes.Contains(file.NativeFileIndex.Value));
        if (ambiguousSelection) added.Clear();
        // Keep per-file command claims separate from newly selected media.
        var changed = ambiguousSelection || newSelection == null && added.Count > 0;
        if (added.Count > 0) observeNewSelectedMedia?.Invoke();
        newSelection?.AddRange(added);

        var checkedPaths = new HashSet<string>(StringComparer.Ordinal);
        var incompletePayload = false;
        var sourceStampChanged = false;
        var exactSourceSpelling = true;
        static bool ExactPath(string? left, string? right) => NativeClientPath.TryNormalize(left, out var a)
            && NativeClientPath.TryNormalize(right, out var b) && a == b;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!ownedFiles.TryGetValue(file.OwnedPath, out var item) || item.File.Priority <= 0
                || file.NativeFileIndex.HasValue && file.NativeFileIndex != item.File.Index)
            {
                changed = true;
                continue;
            }
            if (file.ExternalNativeOnly)
            {
                exactSourceSpelling = false;
                if (!allowNativeHistoryOnly || item.File.Progress != 1 || item.File.Size <= 0)
                    return ImportPayloadProof.Unavailable;
                if (file.PayloadStamp != ExternalNativeStamp(item.Remote, item.File)) changed = true;
                // A newly available mapping can contradict a prior native observation. Absence or an
                // inaccessible mount alone cannot do so, but a readable different-size file can.
                if (settings.Maintenance.PathMappings.Count > 0)
                {
                    var resolvedMapping = paths.Resolve(item.Remote, settings.Maintenance.PathMappings);
                    if (resolvedMapping.LocalPath != null && resolvedMapping.LocalRoot != null
                        && paths.ValidateLocalPath(resolvedMapping.LocalPath, resolvedMapping.LocalRoot, true) == null)
                    {
                        var mappedInfo = new FileInfo(resolvedMapping.LocalPath);
                        if (mappedInfo.Exists && mappedInfo.Length != item.File.Size) changed = true;
                    }
                }
                continue;
            }
            var local = settings.Maintenance.PathMappings.Count > 0
                ? paths.Resolve(item.Remote, settings.Maintenance.PathMappings)
                : new PathMappingResult(item.Remote, LocalRoot: current!.SavePath);
            if (local.LocalPath == null || local.LocalRoot == null
                || !checkedPaths.Add(ClientPathKey(local.LocalPath))) return ImportPayloadProof.Unavailable;
            // Legacy alias keys cannot certify a different native file, even when its size and timestamp match.
            if (legacyPathRisk && !ImportPathEquals(file.Path, item.Remote) && !ImportPathEquals(file.Path, local.LocalPath))
                return ImportPayloadProof.Unavailable;
            if (file.NativeOwnedPath != null && (!NativeClientPath.TryNormalize(file.NativeOwnedPath, out var savedNative)
                || !NativeClientPath.TryNormalize(item.Remote, out var native) || !ImportPathEquals(savedNative, native)
                || savedNative != native && (!NativeClientPath.IsWindows(file.Path)
                    || file.MappedHistorySource is { } mapped && !NativeClientPath.IsWindows(mapped.DroppedPath))))
                return ImportPayloadProof.Unavailable;
            exactSourceSpelling &= ExactPath(file.Path, item.Remote) || ExactPath(file.Path, local.LocalPath);
            file.NativeOwnedPath = item.Remote;
            if (file.MoveSourceConfirmed || provenMoves?.Contains(file) == true) exactSourceSpelling = false;
            if ((file.MoveSourceConfirmed || provenMoves?.Contains(file) == true)
                && MatchesMoveAbsence(file, local.LocalPath, local.LocalRoot))
            {
                file.MoveSourceConfirmed = true;
                continue;
            }
            if (file.MoveSourceConfirmed)
            {
                // A reappearing source is new evidence only on the previously trusted mount.
                if (file.MoveSourceScope != MoveSourceScope(local.LocalPath, local.LocalRoot, requirePresent: true))
                    return ImportPayloadProof.Unavailable;
                changed = true;
                continue;
            }
            if (item.File.Progress != 1)
            {
                if (observeIncompletePayload == null || item.File.Progress is not (>= 0 and < 1)
                    || paths.ValidateLocalPath(local.LocalPath, local.LocalRoot) != null || Directory.Exists(local.LocalPath))
                    return ImportPayloadProof.Unavailable;
                incompletePayload = true;
                continue;
            }
            if (paths.ValidateLocalPath(local.LocalPath, local.LocalRoot, true) != null)
                return ImportPayloadProof.Unavailable;
            if (requireMediaScan && submittedFiles != null && VerifiedMediaVerdict(scan, item.File, local, paths)
                is not (TorrentContentScan.ImportVerdict.Valid or TorrentContentScan.ImportVerdict.NotRequired))
            {
                if (scan?.CheckedAt != null) await TorrentContentScan.InvalidateAsync(db, current!, scan, ct);
                return ImportPayloadProof.Unavailable;
            }
            var info = new FileInfo(local.LocalPath);
            if (!info.Exists) return ImportPayloadProof.Unavailable;
            if (info.Length <= 0 || info.Length != item.File.Size) changed = true;
            else if (file.CurrentContentProof != null
                ? !MatchesHistoricalNativeSourceProof(file.CurrentContentProof, local.LocalPath, info.Length)
                : file.PayloadStamp != ImportFingerprint(file.OwnedPath, info.Length, info.LastWriteTimeUtc.Ticks))
                sourceStampChanged = true;
        }
        if (incompletePayload)
        {
            // Only consolidate a missing payload issue when no independent selection or fingerprint change exists.
            if (!changed && !sourceStampChanged) observeIncompletePayload?.Invoke();
            return ImportPayloadProof.Unavailable;
        }
        // Presentation only: a same-spelling complete source with matching size but a different
        // saved fingerprint is a distinct hold; selection, size or other changes are not this proof.
        if (!changed && sourceStampChanged && exactSourceSpelling && IsCompleteImportedPayload(expected)
            && current != null && IsCompleteImportedPayload(current) && ImportSourceMatches(expected, current, requireComplete: true))
            observeChangedSourceStamp?.Invoke();
        return changed || sourceStampChanged ? ImportPayloadProof.Changed : ImportPayloadProof.Matches;
    }

    private static string ExternalNativeStamp(string path, TorrentFileRecord file) =>
        ImportFingerprint("external-native", path, file.Index, file.Size);

    private static bool MatchesMoveAbsence(ImportPlanFile file, string? source, string? root) =>
        file.MoveSourceScope != null && file.MoveSourceScope == MoveSourceScope(source, root, requirePresent: false);

    // Verify the same mapped root and mount. Directory.Exists/File.Exists alone would
    // conflate a removed source with an inaccessible path or a missing mount.
    private static string? MoveSourceScope(string? source, string? root, bool requirePresent)
    {
        if (source == null || root == null) return null;
        try
        {
            var paths = new PathMappingService();
            if (paths.ValidateLocalPath(root, root) != null || !paths.IsSafeDescendant(source, root)) return null;
            var rootId = RecycleFileIdentity.ReadBackupIdentity(root, directory: true);
            if (rootId == null) return null;
            var mount = FreeSpaceService.StorageIdentity(root, distinguishMounts: true);
            var parent = root;
            var relative = Path.GetRelativePath(root, source).Split(Path.DirectorySeparatorChar);
            for (var i = 0; i < relative.Length; i++)
            {
                var path = Path.Combine(parent, relative[i]);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return !requirePresent && FreeSpaceService.StorageIdentity(parent, distinguishMounts: true) == mount
                        && RecycleFileIdentity.ReadBackupIdentity(root, directory: true) == rootId
                        ? ImportFingerprint(ClientPathKey(root), ClientPathKey(source), rootId, mount) : null;
                }
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                    || attributes.HasFlag(FileAttributes.Directory) != (i < relative.Length - 1)) return null;
                if (i == relative.Length - 1)
                    return requirePresent && FreeSpaceService.StorageIdentity(path, distinguishMounts: true) == mount
                        && RecycleFileIdentity.ReadBackupIdentity(root, directory: true) == rootId
                        ? ImportFingerprint(ClientPathKey(root), ClientPathKey(source), rootId, mount) : null;
                parent = path;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    private static bool ArrVerifiedMove(ImportPlanReceipt receipt, ImportPlanFile file, JArray commands, JArray history, DateTimeOffset historyObservedAt, DateTimeOffset commandObservedAt)
    {
        if (file.DispatchMode is not ("move" or "auto") || string.IsNullOrEmpty(file.MoveSourceScope)
            || file.CommandId is not > 0 || QueuePayloadPath(file.Path) is not { } source) return false;
        var matches = commands.OfType<JObject>().Where(command => command.Value<int?>("id") == file.CommandId).Take(2).ToArray();
        if (matches.Length != 1) return false;
        var command = matches[0];
        if (!string.Equals(command.Value<string>("name"), "ManualImport", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(command.Value<string>("status"), "completed", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(command.Value<string>("result"), "successful", StringComparison.OrdinalIgnoreCase)
            || command["body"] is not JObject body
            || !string.Equals(body.Value<string>("importMode"), file.DispatchMode, StringComparison.OrdinalIgnoreCase)
            || body["files"] is not JArray submitted || submitted.OfType<JObject>().Count(item =>
                HashMatches(item.Value<string>("downloadId"), receipt.Hash)
                && QueuePayloadPath(item.Value<string>("path")) == source) != 1) return false;
        if (ArrActivityCollector.ImportEvidenceTime(command["started"]) is not { } start
            || ArrActivityCollector.ImportEvidenceTime(command["ended"]) is not { } end || end < start || end > commandObservedAt) return false;
        var operation = new ArrActivityOperation
        {
            Type = receipt.Type,
            DownloadId = receipt.Hash,
            SubmittedAt = Math.Max(file.SubmittedAt, file.HistoryNotBefore)
        };
        return file.MediaIds.All(id => history.OfType<JObject>().Any(item =>
            ArrActivityCollector.ImportEvidenceTime(item["date"]) is { } time && time >= start && time <= end
            && ConfirmsImportFile(item, operation, file, id, historyObservedAt)
            && QueuePayloadPath(item["data"]?["droppedPath"]?.Value<string>()) == source
            && QueuePayloadPath(item["data"]?["importedPath"]?.Value<string>()) is { } destination && destination != source
            && !string.Equals(item["data"]?["importMode"]?.Value<string>(), "copy", StringComparison.OrdinalIgnoreCase)));
    }

    private static Task<bool> NeedsImportProofAsync(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo torrent, CancellationToken ct)
    {
        var owner = TorrentLibraryIdentity.ResolveProcessingScope(config, torrent);
        var policy = config.ArrInstances.GetValueOrDefault(owner.Arr)?.Torrent;
        var required = policy?.RequireImportConfirmationBeforeRemoval == true;
        var autoDelete = policy?.AutoDelete == true;
        return TorrentLibraryIdentity.BoundRows(db, torrent, config).AsNoTracking()
            .AnyAsync(row => row.Imported && (required || autoDelete && row.AutoDeletePendingAddedOn == torrent.AddedOn), ct);
    }

    internal static async Task<bool> ConfirmedImportStillAllowsRemovalAsync(TorrentarrDbContext db, ITorrentClient client,
        TorrentarrConfig config, TorrentInfo torrent, CancellationToken ct, SharedFileFilterService? sharedFilters = null,
        ITorrentClientRegistry? registry = null, bool configuredQueueRejection = false, string? originalCategory = null,
        bool requireFreshImportClearance = false, bool allowNativeHistoryOnly = false)
    {
        using var configuration = config.BeginOperation();
        try
        {
            if (NativeAliasRecovery.HasUnverified(db, torrent)) return false;
            if (CategoryRoutingHelper.ResolveProcessingCategory(config, originalCategory ?? torrent.Category, torrent.ClientInstanceId) == null
                && !ConfigValidationHelper.ValidateArrCategoryPaths(config).Ok) return false;
            if (ImportRescueReceipt.BlocksRemoval(db, torrent, TorrentRemovalIntent.OrdinaryRetirement,
                allowUnconfirmedImport: true, configuredQueueRejection: configuredQueueRejection)) return false;
            var saved = ImportReceiptScope.Rows(db, torrent, "import-plan").OrderBy(row => row.Key);
            var observations = await saved.ToArrayAsync(ct);
            var rescues = ImportReceiptScope.Rows(db, torrent, "import-rescue").OrderBy(row => row.Key);
            var rescueObservations = await rescues.ToArrayAsync(ct);
            async Task<bool> StillCurrentAsync() => observations.Select(row => (row.Key, row.Data))
                .SequenceEqual((await saved.ToArrayAsync(ct)).Select(row => (row.Key, row.Data)))
                && rescueObservations.Select(row => (row.Key, row.Data))
                    .SequenceEqual((await rescues.ToArrayAsync(ct)).Select(row => (row.Key, row.Data)));
            var requireConfirmed = requireFreshImportClearance && await NeedsImportProofAsync(db, config, torrent, ct);
            if (observations.Length == 0)
                return await LegacyRescueAllowsRemovalAsync(db, client, config, torrent, sharedFilters, originalCategory, ct, requireConfirmed)
                    && (!requireFreshImportClearance || await FreshImportClearanceAsync(config, registry, client, torrent, ct))
                    && config.IsOperationCurrent() && await StillCurrentAsync();
            var historyInventory = new HashSet<HistoryInventoryEntry>();
            var verifiedRadarrServers = new HashSet<string>(StringComparer.Ordinal);
            var verifiedCurrentPlan = false;
            foreach (var observation in observations)
            {
                var receipt = ImportPlanReceipt.Parse(observation.Data);
                if (receipt.Files.Any(file => file.State == "pending") || SharedStorageGuard.HasActiveImportSource(db, receipt)) return false;
                if (receipt.AddedOn == torrent.AddedOn && receipt.NeedsNativePathProof
                    && EffectiveLegacyPathRisk(torrent, config.GetTorrentClient(torrent.ClientInstanceId))) return false;
                if (configuredQueueRejection && receipt.AddedOn == torrent.AddedOn)
                {
                    if (!receipt.IsReconciledQueueRejection(torrent)
                        || await ReadImportPayloadProofAsync(db, client, config, sharedFilters, torrent, receipt, ct, originalCategory: originalCategory) != ImportPayloadProof.Matches) return false;
                    continue;
                }
                if (receipt.QueueRejectionReconciled && receipt.AddedOn == torrent.AddedOn) return false;
                if (receipt.AddedOn != torrent.AddedOn || receipt.State != "confirmed")
                {
                    if (requireConfirmed && receipt.AddedOn == torrent.AddedOn) return false;
                    continue;
                }
                if (!receipt.Client.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(receipt.ClientEndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal)
                    || !HashMatches(receipt.Hash, torrent.Hash) || !ImportPathEquals(receipt.ContentPath, torrent.ContentPath)
                    || !ImportPathEquals(receipt.SavePath, torrent.SavePath)
                    || !await MappedImportEvidenceStillClearAsync(config, registry, torrent, receipt, ct, client, historyInventory,
                        requireDirectQueueClearance: !requireFreshImportClearance, allowAssociatedReceipt: true)
                    || await ReadImportPayloadProofAsync(db, client, config, sharedFilters, torrent, receipt, ct,
                        allowNativeHistoryOnly: allowNativeHistoryOnly, historyInventory: historyInventory, allowAssociatedReceipt: true) != ImportPayloadProof.Matches) return false;
                verifiedCurrentPlan = true;
                if (receipt.Type == "radarr") verifiedRadarrServers.Add(receipt.Server);
            }
            if (!await LegacyRescueAllowsRemovalAsync(db, client, config, torrent, sharedFilters, originalCategory, ct,
                    requireConfirmed && !verifiedCurrentPlan, verifiedRadarrServers)) return false;
            return (!requireFreshImportClearance || configuredQueueRejection && observations.All(row =>
                    ImportPlanReceipt.Parse(row.Data).AddedOn == torrent.AddedOn)
                || await FreshImportClearanceAsync(config, registry, client, torrent, ct, historyInventory))
                && config.IsOperationCurrent() && await StillCurrentAsync();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is ArrApiException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException
            or HttpRequestException or TimeoutException or ArgumentException or FormatException or NotSupportedException or System.Data.Common.DbException)
        { return false; }
    }

    private static IEnumerable<ArrInstanceConfig> RemovalImportIntegrations(TorrentarrConfig config, TorrentInfo torrent) =>
        config.ArrInstances.Values.Where(arr => CategoryRoutingHelper.MatchesArrProcessingRoute(config, arr, torrent)
            || !string.IsNullOrWhiteSpace(arr.URI) && arr.URI != "CHANGE_ME"
                && !string.IsNullOrWhiteSpace(arr.APIKey) && arr.APIKey is not ("CHANGE_ME" or "your-radarr-api-key"
                    or "your-sonarr-api-key" or "your-lidarr-api-key" or "your-readarr-api-key" or "your-4k-radarr-api-key"));

    // A prior import receipt proves what the Arr did, not that it is still idle now.
    // A different Arr category does not make its import of this same client/hash independent.
    internal static Task<bool> FreshImportClearanceAsync(TorrentarrConfig config, ITorrentClientRegistry? registry,
        ITorrentClient torrentClient, TorrentInfo torrent, CancellationToken ct)
        => FreshImportClearanceAsync(config, registry, torrentClient, torrent, ct, historyInventory: null);

    private static async Task<bool> FreshImportClearanceAsync(TorrentarrConfig config, ITorrentClientRegistry? registry,
        ITorrentClient torrentClient, TorrentInfo torrent, CancellationToken ct, HashSet<HistoryInventoryEntry>? historyInventory)
    {
        if (torrent.Progress < 1 || torrent.AmountLeft != 0) return true;
        var integrations = RemovalImportIntegrations(config, torrent).ToArray();
        if (integrations.Length == 0) return true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            historyInventory ??= new();
            foreach (var integration in integrations)
            {
                using var arr = ArrImportClient.Create(integration);
                if (await HasUnfinishedImportCommandAsync(arr, torrent.Hash, timeout.Token)
                    || (await ReadAttributedImportQueueAsync(config, arr, torrent, timeout.Token, registry: registry, nativeClient: torrentClient,
                        historyInventory: historyInventory)).Count != 0) return false;
            }
            var current = await torrentClient.GetTorrentAsync(torrent.Hash, timeout.Token);
            if (current == null || current.IsAutomationExcluded()
                || !current.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)
                || torrent.AddedOn <= 0 || current.AddedOn != torrent.AddedOn
                || current.EndpointBinding != torrent.EndpointBinding || current.Category != torrent.Category
                || current.SavePath != torrent.SavePath || current.ContentPath != torrent.ContentPath
                || current.Progress < 1 || current.ObservedAmountLeft != 0
                || torrent.Ratio >= 0 && (!double.IsFinite(current.Ratio) || current.Ratio < torrent.Ratio))
                return false;
            if (torrent.SeedingTime >= 0 && current.SeedingTime < 0)
                await TrackerObservation.RefreshPropertiesAsync(torrentClient, current, timeout.Token, readSeedingTime: true);
            return (torrent.SeedingTime < 0 || current.SeedingTime >= torrent.SeedingTime)
                && await ImportHistoryInventoryStillCurrentAsync(config, registry, torrent, historyInventory, timeout.Token, torrentClient)
                && config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                && ReferenceEquals(registry?.GetClient(torrent.ClientInstanceId), torrentClient);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is ArrApiException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException
            or HttpRequestException or TimeoutException or ArgumentException or FormatException or NotSupportedException)
        { return false; }
    }

    private static bool HasImportReceiptScope(ImportPlanReceipt receipt, TorrentInfo torrent, string section, ArrInstanceConfig arr) =>
        receipt.Server == ArrActivityTracking.ServerKey(arr) && HasImportReceiptSourceScope(receipt, torrent, section, arr);

    private static bool HasHistoricalImportReceiptScope(ImportPlanReceipt receipt, TorrentInfo torrent, ArrInstanceConfig arr)
        => receipt.State == "confirmed" && !receipt.NeedsNativePathProof && TorrentLibraryIdentity.IsBound(torrent)
            && receipt.ClientEndpointBinding == torrent.EndpointBinding && receipt.Server == ArrActivityTracking.ServerKey(arr)
            && receipt.AddedOn == torrent.AddedOn && HashMatches(receipt.Hash, torrent.Hash)
            && receipt.Client.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
            && receipt.Type == arr.Type.ToLowerInvariant();

    private static bool HasImportReceiptSourceScope(ImportPlanReceipt receipt, TorrentInfo torrent, string section, ArrInstanceConfig arr) =>
        receipt.AddedOn == torrent.AddedOn && HashMatches(receipt.Hash, torrent.Hash)
        && receipt.Client.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
        && receipt.Instance == section
        && receipt.Type == arr.Type.ToLowerInvariant()
        && ImportPathEquals(receipt.ContentPath, torrent.ContentPath)
        && ImportPathEquals(receipt.SavePath, torrent.SavePath);

    private static OperationalIssueReport LegacyBindingIssue(string section, TorrentInfo torrent) => new(
        "import.legacy-binding", "automation", "Previously confirmed import requires fresh client evidence",
        "The saved import is not replayed. Dependent payload removal remains held until its client and history can be verified.",
        "Check the original Arr connection, download client, file history, and payload.",
        ArrInstance: section, ClientInstance: torrent.ClientInstanceId,
        SubjectType: "torrent", SubjectId: torrent.Hash.ToUpperInvariant());

    internal static bool IsRecoveringImportedPayload(TorrentInfo torrent) =>
        (string.Equals(torrent.State, "downloading", StringComparison.OrdinalIgnoreCase) || string.Equals(torrent.State, "forcedDL", StringComparison.OrdinalIgnoreCase))
        && torrent.Progress is > 0 and < 1 && torrent.ObservedAmountLeft > 0 && torrent.ReportedHasMetadata != false;

    internal static bool IsCompleteImportedPayload(TorrentInfo torrent) => torrent.Progress == 1 && torrent.ObservedAmountLeft == 0
        && torrent.CompletionOn > 0 && torrent.ReportedHasMetadata != false && TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State);

    // The upper summary may defer to a fresh concrete report only for this exact observed
    // incarnation, configuration and saved receipt. Never rely on a hash alone.
    internal static string? RecoveringImportScope(TorrentInfo torrent, string? receipt, long revision)
        => receipt == null || !TorrentLibraryIdentity.IsBound(torrent) ? null
            : "source-recovery:" + ImportFingerprint(torrent.ClientInstanceId, torrent.Hash.ToUpperInvariant(), torrent.AddedOn,
                torrent.EndpointBinding, torrent.Category, torrent.SavePath, torrent.ContentPath, revision, receipt);

    internal static OperationalIssueReport LibraryBindingIssue(string section, TorrentInfo torrent, bool missingPayload = false,
        bool recoveringPayload = false, string? recoveryScope = null, bool changedPayload = false)
    {
        var issue = new OperationalIssueReport("import.library-binding", "automation", "Stored import needs current client evidence",
            "A historical import or submission cannot yet be attributed to this torrent endpoint; automatic replay and payload removal remain held.",
            "Restore the original Arr history and client connection so the current payload and any prior import can be verified.",
            ArrInstance: section, ClientInstance: torrent.ClientInstanceId,
            SubjectType: "torrent", SubjectId: torrent.Hash.ToUpperInvariant());
        if (changedPayload) return (issue with
        {
            Impact = "The complete native torrent source no longer matches its saved native-file fingerprint; the recorded import status is retained and automatic replay and payload removal remain held.",
            Remediation = "Verify the native torrent using its client's current file and piece evidence. Arr history is checked separately for import status; no comparison with imported library files is needed."
        }).WithEvidence(DiagnosticText.Safe($"Client state={torrent.State}; source={torrent.ContentPath}"
            + (recoveryScope == null ? "" : $"; proof={recoveryScope}")));
        if (recoveringPayload) return (issue with
        {
            Impact = "The previously imported source is currently downloading again; the historical import claim is retained and automatic replay and payload removal remain held.",
            Remediation = "Allow the current download to finish. Torrentarr will recheck the native payload and original import history; tracker protection remains unchanged."
        }).WithEvidence(DiagnosticText.Safe($"Client state={torrent.State}; progress={torrent.Progress.ToString("P2", System.Globalization.CultureInfo.InvariantCulture)}; "
            + $"remaining bytes={torrent.ObservedAmountLeft?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}; source={torrent.ContentPath}"
            + (recoveryScope == null ? "" : $"; proof={recoveryScope}")));
        return missingPayload ? (issue with
        {
            Impact = "The torrent client reports missing files; the historical import claim is retained and automatic replay and payload removal remain held.",
            Remediation = "Restore the missing source at the torrent's current content path. Configured error recovery may recheck the torrent, but cannot recreate missing data."
        }).WithEvidence(DiagnosticText.Safe($"Client state={torrent.State}; source={torrent.ContentPath}")) : issue;
    }

    private async Task<bool> TryConsolidateIncompleteLegacyPayloadAsync(OperationalIssueReport legacyIssue, TorrentInfo torrent, ImportPlanReceipt receipt,
        string key, string previous, ITorrentClient? native, DateTime started, CancellationToken ct, bool changedPayload = false)
    {
        // An incomplete or changed source is the same blocker only when original history, receipt and current
        // client identity are proven. Other legacy binding failures must remain independently visible.
        try
        {
            var category = TorrentLibraryIdentity.ResolveProcessingScope(_config, torrent).Category;
            Task<bool> CurrentUnboundLibraryAsync() => TorrentLibraryIdentity.UnverifiedImportRows(_dbContext, torrent).AsNoTracking()
                .AnyAsync(row => row.Imported && row.TorrentAddedOn == torrent.AddedOn && row.ArrInstance == receipt.Instance
                    && row.Category == category, ct);
            var missingPayload = torrent.State.Equals("missingFiles", StringComparison.OrdinalIgnoreCase);
            var recoveringPayload = IsRecoveringImportedPayload(torrent);
            if (_issues == null || !missingPayload && !recoveringPayload && !changedPayload
                || changedPayload && !IsCompleteImportedPayload(torrent)
                || receipt.Files.Any(file => file.MoveSourceConfirmed)
                || native == null
                || !await ImportReceiptIsCurrentAsync(key, previous, ct) || !await CurrentUnboundLibraryAsync()
                || !_config.IsOperationCurrent() || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), native))
                return false;
            var actionable = LibraryBindingIssue(receipt.Instance, torrent, missingPayload, recoveringPayload,
                recoveryScope: recoveringPayload || changedPayload ? RecoveringImportScope(torrent, previous, _config.Revision) : null,
                changedPayload: changedPayload);
            await _issues.ReportAsync(actionable, ct);
            return missingPayload
                ? await _issues.ConsolidateRepresentedAsync(legacyIssue, actionable, started,
                    "Consolidated into the current missing-source library import issue. Historical receipt and removal safeguards remain held.", ct)
                : actionable.Evidence?.Detail is { } detail && await _issues.ConsolidateRepresentedAsync(legacyIssue, actionable, started,
                    changedPayload ? "Consolidated into the current changed-source library import issue. Historical receipt and removal safeguards remain held."
                        : "Consolidated into the current downloading-source library import issue. Historical receipt and removal safeguards remain held.", detail, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Legacy import issue consolidation deferred: {Reason}", DiagnosticText.Error(ex));
            return false;
        }
    }

    private async Task<bool> TryBindLegacyConfirmedImportAsync(string key, string previous, ImportPlanReceipt receipt,
        TorrentInfo torrent, ArrInstanceConfig arr, DateTimeOffset historySince, CancellationToken ct, Action? observeSourceHeld = null)
    {
        if (!_dbContext.Database.IsSqlite() || !_config.IsOperationCurrent() || receipt.State != "confirmed"
            || receipt.ClientEndpointBinding != null && (receipt.ClientEndpointBinding != torrent.EndpointBinding
                || !receipt.NeedsNativePathProof)
            || torrent.EndpointBinding is not { Length: 64 } binding
            || !binding.All(Uri.IsHexDigit) || !HasImportReceiptScope(receipt, torrent, receipt.Instance, arr)
            || torrent.AddedOn is <= 0 or > 253402300799)
            return false;

        var started = DateTime.UtcNow;
        var issue = LegacyBindingIssue(receipt.Instance, torrent);
        async Task<bool> HoldAsync()
        {
            if (_issues != null && _config.IsOperationCurrent())
                await _issues.ReportAsync(issue, ct);
            return false;
        }
        var unbound = receipt.ClientEndpointBinding == null;
        if (unbound && ImportReceiptScope.HasAmbiguousHistoryIncarnation(_dbContext, torrent)) return await HoldAsync();
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(30));
        var token = budget.Token;
        var since = Math.Max(torrent.AddedOn, historySince.ToUnixTimeSeconds());
        using var client = ArrImportClient.Create(arr);
        var history = await ArrActivityCollector.ReadAsync(arr,
            $"history/since?date={Uri.EscapeDataString(DateTimeOffset.FromUnixTimeSeconds(since).ToString("O"))}"
            + $"&eventType={ArrActivityCollector.ImportHistoryEventType(receipt.Type)}", token, ArrEvidenceJson.HistoryForDownload(torrent.Hash));
        var historyObservedAt = _rescueClock.GetUtcNow();
        var paths = receipt.Files.SelectMany(file => new[] { file.OwnedPath, ClientPathKey(file.Path), file.MappedHistorySource?.DroppedPath }
            .Where(path => !string.IsNullOrEmpty(path)).Distinct(StringComparer.Ordinal));
        var entries = history.OfType<JObject>().ToArray();
        var historyIndex = IndexExternalImportHistory(entries);
        bool HasFileHistory(ImportPlanFile file, IEnumerable<JObject> candidates, Func<string, bool> matchesSource)
        {
            var operation = new ArrActivityOperation
            {
                Type = receipt.Type,
                DownloadId = torrent.Hash,
                SubmittedAt = Math.Max(since, Math.Max(file.SubmittedAt, file.HistoryNotBefore))
            };
            var matches = candidates.Where(item => ArrActivityCollector.PositiveImport(item, operation, historyObservedAt)
                && item["data"]?["droppedPath"]?.Value<string>() is { Length: > 0 } dropped && matchesSource(dropped)).ToArray();
            return file.MediaIds.All(id => matches.Any(item => MatchesImportMedia(item, receipt.Type, file, id)));
        }
        if (paths.GroupBy(path => path, StringComparer.Ordinal).Any(group => group.Count() > 1)
            || receipt.Files.Any(file => !HasFileHistory(file, ExternalHistoryAt(historyIndex, file,
                file.MappedHistorySource is { } source ? [source.DroppedPath] : null),
                dropped => ExternalImportSourceMatches(file, dropped)
                    || file.MappedHistorySource is { } mapped && QueuePayloadPath(dropped) == mapped.DroppedPath)))
            return await HoldAsync();

        // Only this candidate is mutated until fresh history, current native payload and queue evidence all agree.
        receipt.ClientEndpointBinding = binding;
        var historyEvidence = new ArrActivityOperation { Type = receipt.Type, DownloadId = torrent.Hash, SubmittedAt = since };
        var posixHistory = entries.Any(item => ArrActivityCollector.PositiveImport(item, historyEvidence, historyObservedAt)
            && IsPosixImportPath(item["data"]?["droppedPath"]?.Value<string>()));
        var missingNative = receipt.Files.Where(file => string.IsNullOrEmpty(file.NativeOwnedPath)).ToArray();
        foreach (var file in missingNative) file.NativeOwnedPath = null;
        var historyInventory = new HashSet<HistoryInventoryEntry>();
        if (!await HasUnambiguousImportSourceAsync(torrent, token)) return await HoldAsync();
        var incompletePayload = false;
        var changedSourceStamp = false;
        if (await ReadImportPayloadProofAsync(torrent, receipt, token, requireNativeSpelling: posixHistory,
                historyInventory: historyInventory, observeIncompletePayload: () => incompletePayload = true,
                observeChangedSourceStamp: () => changedSourceStamp = true) != ImportPayloadProof.Matches
            && !incompletePayload && !changedSourceStamp)
            return await HoldAsync();

        var settings = _config.GetTorrentClient(torrent.ClientInstanceId);
        if (missingNative.Length > 0 && NativeClientPath.IsWindows(torrent.SavePath)
            && (posixHistory || RequiresNativeSpelling(torrent, settings, missingNative.Select(file => file.Path))))
        {
            // Old case-folded Windows keys cannot prove a case-sensitive Arr/local spelling.
            var mapper = new PathMappingService();
            VerifiedImportMapping? mapping = null;
            MappedHistoryIndex? mappedHistory = null;
            static bool SameSpelling(string? candidate, string? expected) => NativeClientPath.TryNormalize(candidate, out var path)
                && NativeClientPath.TryNormalize(expected, out var other) && path == other;
            foreach (var file in missingNative.Where(file => file.MappedHistorySource == null))
            {
                var local = mapper.Resolve(file.NativeOwnedPath!, settings?.Maintenance.PathMappings ?? []).LocalPath;
                if (SameSpelling(file.Path, file.NativeOwnedPath) || SameSpelling(file.Path, local)) continue;
                mapping ??= await ReadVerifiedImportMappingAsync(_config, arr, torrent, token);
                if (mapping == null) return await HoldAsync();
                if (mappedHistory == null)
                {
                    if (_qbitManager.GetClient(torrent.ClientInstanceId) is not { } nativeClient
                        || await ReadHistoryInventoryAsync(nativeClient, torrent, token) is not { } inventory
                        || !ObserveHistoryInventory(historyInventory, inventory)) return await HoldAsync();
                    mappedHistory = IndexMappedHistoryPaths(_config, torrent, receipt, mapping, inventory);
                }
                if (mappedHistory == null || !IsPosixImportPath(file.Path) || QueuePayloadPath(file.Path) is not { } dropped
                    || !HasFileHistory(file, historyIndex[dropped].Select(entry => entry.Item), historyPath => QueuePayloadPath(historyPath) == dropped)
                    || !mappedHistory.Matches(file, file.Path)) return await HoldAsync();
                file.MappedHistorySource = new(mapping.ClientEndpoint, dropped);
            }
        }
        foreach (var file in receipt.Files) file.ExternalHistoryConfirmed = true;
        var native = incompletePayload || changedSourceStamp ? _qbitManager.GetClient(torrent.ClientInstanceId) : null;
        if (await HasUnfinishedImportCommandAsync(client, torrent.Hash, token)
            || (await ReadAttributedImportQueueAsync(client, torrent, token, requireUnambiguousHash: true, historyInventory: historyInventory)).Count != 0
            || !await MappedImportEvidenceStillClearAsync(_config, _qbitManager, torrent, receipt, token, historyInventory: historyInventory)
            || !await HasUnambiguousImportSourceAsync(torrent, token, incompletePayload
                ? current => SameNativeSpelling(torrent, current)
                    && (torrent.State.Equals("missingFiles", StringComparison.OrdinalIgnoreCase)
                        ? current.State.Equals("missingFiles", StringComparison.OrdinalIgnoreCase)
                        : IsRecoveringImportedPayload(torrent) && IsRecoveringImportedPayload(current))
                : changedSourceStamp ? current => SameNativeSpelling(torrent, current)
                    && IsCompleteImportedPayload(current) && ImportSourceMatches(torrent, current, requireComplete: true) : null))
            return await HoldAsync();
        // Reobserve the exact changed-source fingerprint after the slow history/queue checks.
        if (changedSourceStamp)
        {
            var stillChanged = false;
            if (await ReadImportPayloadProofAsync(torrent, receipt, token, requireNativeSpelling: posixHistory,
                    historyInventory: historyInventory, observeChangedSourceStamp: () => stillChanged = true) != ImportPayloadProof.Changed
                || !stillChanged || !await HasUnambiguousImportSourceAsync(torrent, token,
                    current => SameNativeSpelling(torrent, current) && IsCompleteImportedPayload(current)
                        && ImportSourceMatches(torrent, current, requireComplete: true)))
                return await HoldAsync();
        }
        // Missing or incomplete source evidence still cannot bind an ambiguous legacy claim.
        // An exact completed source with changed metadata does not undo verified Arr history.
        if (incompletePayload)
            return await TryConsolidateIncompleteLegacyPayloadAsync(issue, torrent, receipt, key, previous, native, started, token)
                ? false : await HoldAsync();
        using (ConfigMutationGuard.EnterActionAdmission(token))
        {
            if (!_config.IsOperationCurrent()) return false;
            receipt.NativePathKeys = true;
            if (!await StoreImportPlanAsync(key, receipt, previous, token, requireUnambiguousHistory: unbound)) return false;
        }

        if (changedSourceStamp) observeSourceHeld?.Invoke();
        if (_issues != null)
            await _issues.ResolveVerifiedAsync(issue, started, changedSourceStamp
                ? "Exact historical Arr import verified; native source removal remains independently held."
                : "Current client, payload and per-file Arr import history verified.", token);
        return true;
    }

    private async Task<bool?> TryBindExternalNativeImportAsync(TorrentInfo torrent, string instance, ArrInstanceConfig arr,
        ImportPlanReceipt receipt, string key, string previous, CancellationToken ct, HashSet<HistoryInventoryEntry>? historyInventory)
    {
        var native = receipt.Files.Where(file => file.ExternalNativeOnly).ToArray();
        var mappings = _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.PathMappings;
        if (native.Length == 0 || mappings is not { Count: > 0 }) return null;
        var mapper = new PathMappingService();
        // A newly configured but unavailable path is not a reason to poll Arr history every scan.
        if (native.Any(file => file.NativeOwnedPath == null || !File.Exists(mapper.Resolve(file.NativeOwnedPath, mappings).LocalPath)))
            return null;
        var evidence = new ArrActivityOperation { Type = receipt.Type, DownloadId = torrent.Hash, SubmittedAt = receipt.Files.Min(file => file.SubmittedAt) };
        try
        {
            var since = DateTimeOffset.FromUnixTimeSeconds(evidence.SubmittedAt).ToString("O");
            var history = await ArrActivityCollector.ReadAsync(arr,
                $"history/since?date={Uri.EscapeDataString(since)}&eventType={ArrActivityCollector.ImportHistoryEventType(receipt.Type)}", ct, ArrEvidenceJson.HistoryForDownload(torrent.Hash));
            var historyObservedAt = _rescueClock.GetUtcNow();
            var matching = history.OfType<JObject>().Where(item => ArrActivityCollector.PositiveImport(item, evidence, historyObservedAt)).ToArray();
            var historyIndex = IndexExternalImportHistory(matching);
            if (receipt.Files.Any(file => !file.MediaIds.All(id => ExternalHistoryAt(historyIndex, file,
                file.MappedHistorySource is { } source ? [source.DroppedPath] : null).Any(item =>
                    MatchesImportMedia(item, receipt.Type, file, id)
                    && item["data"]?["droppedPath"]?.Value<string>() is { } dropped
                    && (ExternalImportSourceMatches(file, dropped)
                        || file.MappedHistorySource is { } mapped && QueuePayloadPath(dropped) == mapped.DroppedPath)
                    && ArrActivityCollector.ImportEvidenceTime(item["date"])?.ToUnixTimeSeconds() >= file.SubmittedAt))))
                return false;
            // Keep the existing native receipt unless a complete mapped source/history proof replaces it atomically.
            return await ConfirmsUnscopedImportAsync(torrent, instance, arr, evidence, matching, key, previous, ct, historyObservedAt,
                requirePhysical: true, historyInventory: historyInventory);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("The optional native-to-local import proof could not be verified: {ErrorType}.", ex.GetType().Name);
            return false;
        }
    }

    internal static OperationalIssueReport PendingImportScopeIssue(string arr, string client, string hash) => new(
        "import.pending-scope", "automation", "Pending import belongs to an earlier Arr or torrent binding",
        "The saved import may already have run. It is not replayed, and payload removal remains held.",
        "Restore the original Arr connection and torrent binding to verify the saved operation.",
        ArrInstance: arr, ClientInstance: client, SubjectType: "torrent", SubjectId: hash.ToUpperInvariant());

    private async Task<ImportRescueOutcome?> ReconcileImportPlanAsync(TorrentInfo torrent, string category, CancellationToken ct,
        bool allowMissing = false, bool allowAssociatedReconciliation = false)
    {
        if (torrent.IsAutomationExcluded()) return ImportRescueOutcome.NotApplicable;
        using var failureObservation = FailureObservation.Begin();
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        var arr = instance == null ? null : _config.ArrInstances.GetValueOrDefault(instance);
        var associatedCategory = allowAssociatedReconciliation ? category : null;
        if (arr != null && instance != null && ImportReceiptScope.HasConflictingLegacyScope(_dbContext, torrent, arr, "import-plan"))
        {
            if (_issues != null) await _issues.ReportAsync(PendingImportScopeIssue(instance, torrent.ClientInstanceId, torrent.Hash)
                .WithEvidence("Conflicting historical and scoped import receipts are retained; neither claim is replayed."), ct);
            return ImportRescueOutcome.Pending;
        }
        var key = arr == null ? ImportPlanReceipt.Key(torrent) : ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-plan");
        var previous = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct);
        if (previous == null)
        {
            // A rescue in this integration must reconcile its own saved claim. The
            // cross-integration dispatch fence still applies before any new submission.
            if (arr != null && arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
                && MaintenancePersistence.ReadRaw(_dbContext, ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-rescue")) != null)
                return null;
            if (!ImportReceiptScope.OtherUnsettled(_dbContext, torrent, key)) return null;
            if (_issues != null && _config.IsOperationCurrent())
            {
                foreach (var other in ImportReceiptScope.Rows(_dbContext, torrent, "import-plan").Where(row => row.Key != key).ToArray())
                {
                    try
                    {
                        var pending = ImportPlanReceipt.Parse(other.Data);
                        if (pending.State == "pending" || SharedStorageGuard.HasActiveImportSource(_dbContext, pending))
                            await _issues.ReportAsync(PendingImportScopeIssue(pending.Instance, torrent.ClientInstanceId, torrent.Hash)
                                .WithEvidence("A different Arr integration has an unresolved import submission."), ct);
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
                }
            }
            return ImportRescueOutcome.Pending;
        }
        var verificationStartedAt = DateTime.UtcNow;
        try
        {
            var receipt = ImportPlanReceipt.Parse(previous);
            var scopeIssue = PendingImportScopeIssue(receipt.Instance, torrent.ClientInstanceId, torrent.Hash);
            async Task<ImportRescueOutcome?> HoldIfPendingAsync()
            {
                if (!receipt.Files.Any(file => file.State == "pending") && !SharedStorageGuard.HasActiveImportSource(_dbContext, receipt)) return null;
                if (_issues != null && _config.IsOperationCurrent())
                    await _issues.ReportAsync(scopeIssue.WithEvidence(
                        "The current Arr, torrent incarnation, or payload paths do not match the saved import."), ct);
                return ImportRescueOutcome.Pending;
            }
            Task ResolveScopeAsync(CancellationToken token) => _issues?.ResolveVerifiedAsync(scopeIssue, verificationStartedAt,
                "The saved import was reconciled in its original scope without replay.", token) ?? Task.CompletedTask;
            async Task<ImportRescueOutcome> BindHistoricalAsync(ArrInstanceConfig integration, CancellationToken token)
            {
                var held = false;
                if (allowMissing || !await TryBindLegacyConfirmedImportAsync(key, previous, receipt, torrent, integration,
                        DateTimeOffset.UnixEpoch, token, observeSourceHeld: () => held = true))
                    return ImportRescueOutcome.Pending;
                return held ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Confirmed;
            }
            if (instance == null || arr == null)
                return await HoldIfPendingAsync() ?? ImportRescueOutcome.Pending;
            if (!HasImportReceiptScope(receipt, torrent, instance, arr))
                return HasHistoricalImportReceiptScope(receipt, torrent, arr)
                    && _config.IsOperationCurrent() && await ImportReceiptIsCurrentAsync(key, previous, ct)
                    ? ImportRescueOutcome.ConfirmedSourceHeld : await HoldIfPendingAsync();
            if (!string.Equals(receipt.ClientEndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal))
            {
                if (receipt is { State: "confirmed", ClientEndpointBinding: null } && torrent.EndpointBinding != null)
                    return await BindHistoricalAsync(arr, ct);
                return await HoldIfPendingAsync();
            }
            var legacyPathRisk = receipt.LegacyPathRisk(torrent)
                || receipt.NeedsNativePathProof && EffectiveLegacyPathRisk(torrent, _config.GetTorrentClient(torrent.ClientInstanceId));
            if (receipt.State == "confirmed" && (legacyPathRisk || receipt.RequiresConfirmedNativeMigration(torrent)))
                return await BindHistoricalAsync(arr, ct);
            if (receipt.RequiresConfirmedNativeMigration(torrent) || legacyPathRisk && allowMissing) return ImportRescueOutcome.Pending;
            if (receipt.State != "pending" && SharedStorageGuard.HasActiveImportSource(_dbContext, receipt))
            {
                if (allowMissing) return ImportRescueOutcome.Pending;
                var settlementHeld = HasHistoricalImportReceiptScope(receipt, torrent, arr)
                    ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Pending;
                using var settlementClient = ArrImportClient.Create(arr);
                using var settlementTimeout = _config.BeginCycle(ct, TimeSpan.FromSeconds(30));
                var settlementToken = settlementTimeout.Token;
                var settlementNow = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
                if (settlementNow - receipt.CheckedAt < 60) return settlementHeld;
                var candidates = receipt.Files.Where(file => file.SubmissionId != null && file.DispatchMode is "move" or "auto"
                    && file.StorageSettlementVersion != 2 && SharedStorageGuard.HasActiveImportSource(_dbContext, file.SubmissionId)).ToArray();
                if (candidates.Length == 0) return settlementHeld; // The exact receipt is awaiting durable retirement.
                var settlementSince = DateTimeOffset.FromUnixTimeSeconds(candidates.Min(file => file.SubmittedAt)).ToString("O");
                var settlementHistory = await settlementClient.ReadImportAsync($"history/since?date={Uri.EscapeDataString(settlementSince)}&eventType={ArrActivityCollector.ImportHistoryEventType(receipt.Type)}",
                    settlementToken, ArrEvidenceJson.HistoryForDownload(receipt.Hash)) as JArray ?? throw new IOException("Invalid import history.");
                var settlementHistoryObservedAt = _rescueClock.GetUtcNow();
                var settlementCommands = await ReadSettlementCommandsAsync(settlementClient, receipt, candidates, settlementToken);
                await SettleImportSourcesAsync(torrent, receipt, arr, settlementClient, settlementCommands, settlementHistory, settlementHistoryObservedAt, settlementToken, associatedCategory);
                receipt.CheckedAt = settlementNow;
                SetPlanState(receipt);
                if (await StoreImportPlanAsync(key, receipt, previous, settlementToken))
                    await SharedStorageGuard.RetireVerifiedImportSourcesAsync(_dbContext, key, receipt, settlementToken);
                return settlementHeld;
            }
            if (receipt.State is "blocked" or "partial")
            {
                if (!allowMissing && receipt.State == "partial" && await NeedsImportProofAsync(_dbContext, _config, torrent, ct)
                    && await ReadImportPayloadProofAsync(torrent, receipt, ct, originalCategory: associatedCategory) != ImportPayloadProof.Unavailable
                    && _config.IsOperationCurrent() && await ImportReceiptIsCurrentAsync(key, previous, ct))
                    return ImportRescueOutcome.PayloadChanged;
                return ImportRescueOutcome.NotApplicable;
            }
            using var client = ArrImportClient.Create(arr);
            using var timeout = _config.BeginCycle(ct, TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            var now = _rescueClock.GetUtcNow().ToUnixTimeSeconds();
            if (receipt.State == "pending" && now - receipt.CheckedAt < 60) return ImportRescueOutcome.Pending;
            var historyInventory = receipt.State == "confirmed" ? new HashSet<HistoryInventoryEntry>() : null;
            var queue = await ReadAttributedImportQueueAsync(client, torrent, token, historyInventory: historyInventory);
            if (receipt.State == "confirmed")
            {
                var (proof, newMedia) = allowMissing
                    ? (await RescueTorrentUnchangedAsync(torrent, token, requireMissing: true) ? ImportPayloadProof.Matches : ImportPayloadProof.Unavailable, false)
                    : await ReadConfirmedSourceProofAsync(torrent, receipt, token, historyInventory, associatedCategory);
                if (!_config.IsOperationCurrent() || !await ImportReceiptIsCurrentAsync(key, previous, token))
                    return ImportRescueOutcome.Pending;
                if (newMedia) return ImportRescueOutcome.PayloadChanged;
                if (!allowMissing && proof != ImportPayloadProof.Matches && HasHistoricalImportReceiptScope(receipt, torrent, arr))
                {
                    // Only genuinely new selected media can require another import. Native
                    // disappearance or changed source evidence instead holds destructive actions.
                    await ResolveScopeAsync(token);
                    return ImportRescueOutcome.ConfirmedSourceHeld;
                }
                var cleanupHeld = proof != ImportPayloadProof.Matches || queue.Count > 0
                    || await HasUnfinishedImportCommandAsync(client, torrent.Hash, token)
                    || !await MappedImportEvidenceStillClearAsync(_config, _qbitManager, torrent, receipt, token,
                        historyInventory: historyInventory, allowAssociatedReceipt: allowAssociatedReconciliation);
                if (!_config.IsOperationCurrent() || !await ImportReceiptIsCurrentAsync(key, previous, token))
                    return ImportRescueOutcome.Pending;
                if (cleanupHeld) return !allowMissing && HasHistoricalImportReceiptScope(receipt, torrent, arr)
                    ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Pending;
                if (!allowMissing && receipt.Files.Any(file => file.ExternalNativeOnly))
                {
                    var rebound = await TryBindExternalNativeImportAsync(torrent, instance, arr, receipt, key, previous, token, historyInventory);
                    if (!_config.IsOperationCurrent() || rebound != true && !await ImportReceiptIsCurrentAsync(key, previous, token))
                        return ImportRescueOutcome.Pending;
                    if (rebound == false)
                    {
                        // The attempted refresh may have observed a changed selection after the earlier proof.
                        var refreshedInventory = new HashSet<HistoryInventoryEntry>();
                        (proof, newMedia) = await ReadConfirmedSourceProofAsync(torrent, receipt, token, refreshedInventory, associatedCategory);
                        if (newMedia) return ImportRescueOutcome.PayloadChanged;
                        var refreshHeld = proof != ImportPayloadProof.Matches
                            || !await IsImportQueueClearAsync(arr, torrent, token, refreshedInventory)
                            || !await MappedImportEvidenceStillClearAsync(_config, _qbitManager, torrent, receipt, token,
                                historyInventory: refreshedInventory, allowAssociatedReceipt: allowAssociatedReconciliation);
                        if (!_config.IsOperationCurrent() || !await ImportReceiptIsCurrentAsync(key, previous, token))
                            return ImportRescueOutcome.Pending;
                        if (refreshHeld) return HasHistoricalImportReceiptScope(receipt, torrent, arr)
                            ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Pending;
                    }
                }
                await ResolveScopeAsync(token);
                await ObserveAsync("confirmation", category, torrent, verificationStartedAt, true, token);
                return ImportRescueOutcome.Confirmed;
            }
            var pending = receipt.Files.Where(file => file.State == "pending").ToArray();
            var since = DateTimeOffset.FromUnixTimeSeconds(pending.Min(file => file.SubmittedAt)).ToString("O");
            var history = await client.ReadImportAsync($"history/since?date={Uri.EscapeDataString(since)}&eventType={ArrActivityCollector.ImportHistoryEventType(receipt.Type)}", token, ArrEvidenceJson.HistoryForDownload(receipt.Hash)) as JArray
                ?? throw new IOException("Invalid import history.");
            var historyObservedAt = _rescueClock.GetUtcNow();
            var commands = await ReadSettlementCommandsAsync(client, receipt, receipt.Files.Where(file => file.DispatchMode is "move" or "auto"
                && file.StorageSettlementVersion != 2 && (file.State == "pending" || SharedStorageGuard.HasActiveImportSource(_dbContext, file.SubmissionId))), token);
            var provenMoves = new HashSet<ImportPlanFile>();
            if (!allowMissing)
            {
                var moveCandidates = pending.Where(file => file.DispatchMode is "move" or "auto"
                    && file.CommandId is > 0 && !string.IsNullOrEmpty(file.MoveSourceScope)).ToArray();
                var commandObservedAt = _rescueClock.GetUtcNow();
                provenMoves.UnionWith(moveCandidates.Where(file => ArrVerifiedMove(receipt, file, commands, history, historyObservedAt, commandObservedAt)));
            }
            var newSelection = new List<string>();
            if (!await RescueTorrentUnchangedAsync(torrent, token, requireMissing: allowMissing,
                    requireComplete: provenMoves.Count == 0 && !receipt.Files.Any(file => file.MoveSourceConfirmed))
                || !allowMissing && await ReadImportPayloadProofAsync(torrent, receipt, token, provenMoves, newSelection,
                    settlementFiles: pending, originalCategory: associatedCategory) != ImportPayloadProof.Matches)
                return ImportRescueOutcome.Pending;
            foreach (var file in pending)
            {
                var operation = new ArrActivityOperation
                {
                    Type = receipt.Type,
                    DownloadId = receipt.Hash,
                    SubmittedAt = Math.Max(file.SubmittedAt, file.HistoryNotBefore)
                };
                if (file.MediaIds.All(id => history.OfType<JObject>().Any(item => ConfirmsImportFile(item, operation, file, id, historyObservedAt))))
                { file.State = "confirmed"; file.Reason = "Arr history confirmed this file's media import."; continue; }
                var command = commands.OfType<JObject>().FirstOrDefault(item => item["id"]?.Value<int?>() == file.CommandId);
                var status = command?["status"]?.Value<string>()?.ToLowerInvariant();
                if (command != null && now - file.SubmittedAt >= 900
                    && status is "completed" or "failed" or "aborted" or "cancelled" or "canceled")
                {
                    file.State = "failed";
                    file.Reason = "Arr did not confirm this file's import. " + DiagnosticText.Safe(command!["message"]?.Value<string>()
                        ?? command["exception"]?.Value<string>() ?? status);
                }
                // Missing command receipts are uncertain, even after the confirmation window; never replay them.
            }
            // The original Arr may settle its existing claim after rerouting; new selections
            // belong to current processing, not the old integration's reconciliation.
            if (allowAssociatedReconciliation) newSelection.Clear();
            // Fresh selection is not part of the old command, and old history cannot prove it.
            var selectionFence = _rescueClock.GetUtcNow().ToUnixTimeSeconds() + 1;
            receipt.Files.AddRange(newSelection.Select(path => new ImportPlanFile
            {
                Path = path,
                OwnedPath = path,
                HistoryNotBefore = selectionFence,
                Reason = "Selected after the prior import was submitted."
            }));
            receipt.CheckedAt = now;
            SetPlanState(receipt);
            // File history may be written before the import command finishes. Do not mark the
            // plan complete (or let its caller tag/move the torrent) while that command may still run.
            if (receipt.State == "confirmed" && (commands.Cast<JObject>().Any(command =>
                    ArrCommandInventory.IsActive(command["status"]!.Value<string>())
                    && pending.Any(file => file.CommandId == command["id"]!.Value<int>()))
                || await HasUnfinishedImportCommandAsync(client, torrent.Hash, token)))
            {
                // Keep the original pending files and throttle repeated evidence reads. Only touch
                // this exact receipt; a sibling may already have reconciled or replaced it.
                if (_config.IsOperationCurrent() && _dbContext.Database.IsSqlite())
                    await _dbContext.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data, '$.CheckedAt', {now}) WHERE Key={key} AND Data={previous}", token);
                return ImportRescueOutcome.Pending;
            }
            if (!allowMissing)
                await SettleImportSourcesAsync(torrent, receipt, arr, client, commands, history, historyObservedAt, token, associatedCategory);
            SetPlanState(receipt);
            // Settlement can itself await native file observations. Fence newly selected media at
            // publication, rather than allowing history from before the final source read.
            if (newSelection.Count > 0)
            {
                var finalFence = _rescueClock.GetUtcNow().ToUnixTimeSeconds() + 1;
                foreach (var file in receipt.Files.Where(file => newSelection.Contains(file.OwnedPath)))
                    file.HistoryNotBefore = Math.Max(file.HistoryNotBefore, finalFence);
            }
            if (!allowMissing && receipt.State == "confirmed") receipt.NativePathKeys = true;
            if (!await StoreImportPlanAsync(key, receipt, previous, token)) return ImportRescueOutcome.Pending;
            await SharedStorageGuard.RetireVerifiedImportSourcesAsync(_dbContext, key, receipt, token);
            if (SharedStorageGuard.HasActiveImportSource(_dbContext, receipt))
                return !allowMissing && HasHistoricalImportReceiptScope(receipt, torrent, arr)
                    ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Pending;
            if (receipt.State != "pending")
            {
                await ResolveScopeAsync(token);
                await RecordImportPlanAsync(torrent, receipt, receipt.State);
            }
            if (receipt.State == "confirmed" && queue.Count == 0)
            {
                await ObserveAsync("confirmation", category, torrent, verificationStartedAt, true, token);
                // The exact new submission is now confirmed. Older imported sources remain
                // historical facts, but a separate full-source proof decides cleanup eligibility.
                if (!allowMissing)
                {
                    var (confirmedProof, newlySelected) = await ReadConfirmedSourceProofAsync(torrent, receipt, token, originalCategory: associatedCategory);
                    if (newlySelected) return ImportRescueOutcome.PayloadChanged;
                    if (confirmedProof != ImportPayloadProof.Matches) return ImportRescueOutcome.ConfirmedSourceHeld;
                }
                return ImportRescueOutcome.Confirmed;
            }
            if (receipt.Files.Any(file => file.State == "pending"))
            {
                if (pending.Any(file => now - file.SubmittedAt >= 900))
                    await ObserveAsync("confirmation", category, torrent, verificationStartedAt, false, token, "An import submission remains uncertain; automatic replay and payload removal are held.");
                return ImportRescueOutcome.Pending;
            }
            return newSelection.Count > 0 ? ImportRescueOutcome.PayloadChanged : ImportRescueOutcome.NotApplicable;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await ObserveAsync("confirmation", category, torrent, verificationStartedAt, false, ct, DiagnosticText.Error(ex), error: ex);
            if (!allowMissing && arr != null && previous != null && _config.IsOperationCurrent())
            {
                try
                {
                    if (HasHistoricalImportReceiptScope(ImportPlanReceipt.Parse(previous), torrent, arr)
                        && await ImportReceiptIsCurrentAsync(key, previous, ct)) return ImportRescueOutcome.ConfirmedSourceHeld;
                }
                catch (Exception error) when (error is JsonException or InvalidDataException or System.Data.Common.DbException) { }
            }
            return ImportRescueOutcome.Pending;
        }
    }

    private static bool ExternalImportSourceMatches(ImportPlanFile file, string dropped)
        => ClientPathKey(dropped) is { Length: > 0 } path && (path == ClientPathKey(file.Path) || path == file.OwnedPath);

    private static bool ConfirmExternalImportFile(IEnumerable<JObject> history, ArrActivityOperation operation, ImportPlanFile file,
        Func<string, bool> sourceMatches, DateTimeOffset observedAt)
    {
        if (string.IsNullOrWhiteSpace(file.OwnedPath) || string.IsNullOrWhiteSpace(file.PayloadStamp)) return false;
        if (file.HistoryNotBefore > operation.SubmittedAt)
            operation = new() { Type = operation.Type, DownloadId = operation.DownloadId, SubmittedAt = file.HistoryNotBefore };
        var matches = history.Where(item => ArrActivityCollector.PositiveImport(item, operation, observedAt)
            && item["data"]?["droppedPath"]?.Value<string>() is { Length: > 0 } dropped
            && sourceMatches(dropped)).ToArray();
        if (file.MediaIds.Length == 0)
        {
            var field = operation.Type switch { "radarr" => "movieId", "sonarr" => "episodeId", "readarr" => "bookId", "lidarr" => "trackId", _ => null };
            var parent = operation.Type switch { "radarr" => "movieId", "sonarr" => "seriesId", "readarr" => "authorId", "lidarr" => "artistId", _ => null };
            if (field == null || parent == null) return false;
            var ids = matches.Select(item => ArrActivityCollector.NativeHistoryId(item[field])!.Value).Distinct().ToArray();
            var parents = matches.Select(item => ArrActivityCollector.NativeHistoryId(item[parent])!.Value).Distinct().ToArray();
            if (ids.Length == 0 || operation.Type is "radarr" or "readarr" && ids.Length != 1 || parents.Length != 1
                || file.ParentId != 0 && file.ParentId != parents[0]) return false;
            if (operation.Type == "lidarr")
            {
                var albums = matches.Select(item => ArrActivityCollector.NativeHistoryId(item["albumId"])!.Value).Distinct().ToArray();
                if (albums.Length != 1 || file.AlbumId != 0 && file.AlbumId != albums[0]) return false;
                file.AlbumId = albums[0];
            }
            file.ParentId = parents[0];
            file.MediaIds = ids;
        }
        else if (!file.MediaIds.All(id => matches.Any(item => MatchesImportMedia(item, operation.Type, file, id))))
            return false;
        file.Source = file.Source.Length > 0 ? file.Source : ImportFingerprint(file.OwnedPath, file.PayloadStamp);
        file.SubmittedAt = Math.Max(1, operation.SubmittedAt);
        file.State = "confirmed";
        file.ExternalHistoryConfirmed = true;
        file.Reason = "Arr history confirmed this file's external import.";
        return true;
    }

    internal static bool ConfirmsImportFile(JObject item, ArrActivityOperation operation, ImportPlanFile file, int id, DateTimeOffset observedAt)
    {
        if (!ArrActivityCollector.PositiveImport(item, operation, observedAt)) return false;
        var dropped = item["data"]!["droppedPath"]!.Value<string>()!;
        return ImportPathEquals(dropped, file.Path) && MatchesImportMedia(item, operation.Type, file, id);
    }

    private static bool MatchesImportMedia(JObject item, string type, ImportPlanFile file, int id) => type switch
    {
        "radarr" => ArrActivityCollector.NativeHistoryId(item["movieId"]) == id,
        "sonarr" => ArrActivityCollector.NativeHistoryId(item["episodeId"]) == id
            && (file.ParentId == 0 || ArrActivityCollector.NativeHistoryId(item["seriesId"]) == file.ParentId),
        "readarr" => ArrActivityCollector.NativeHistoryId(item["bookId"]) == id
            && (file.ParentId == 0 || ArrActivityCollector.NativeHistoryId(item["authorId"]) == file.ParentId),
        "lidarr" => ArrActivityCollector.NativeHistoryId(item["trackId"]) == id && file.AlbumId > 0 && file.ParentId > 0
            && ArrActivityCollector.NativeHistoryId(item["albumId"]) == file.AlbumId
            && ArrActivityCollector.NativeHistoryId(item["artistId"]) == file.ParentId,
        _ => false
    };

    private async Task ReconcileMissingImportPlansAsync(string category, CancellationToken ct)
    {
        if (!_dbContext.Database.IsSqlite()) return;
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        if (!_config.IsOperationCurrent()) return;
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr)) return;
        var server = ArrActivityTracking.ServerKey(arr);
        var cursorKey = MaintenancePersistence.Key("", "", "cursor:import-plan:" + server + ":" + instance);
        var cursor = MaintenancePersistence.Read<ScanCursor>(_dbContext, cursorKey);
        var rows = await _dbContext.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE substr(Key, -12) = '|import-plan'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.State') END = 'pending'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Instance') END = {instance}
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Server') END = {server}
            ORDER BY CASE WHEN Key > {cursor.Position} THEN 0 ELSE 1 END, Key LIMIT 100
            """).AsNoTracking().ToListAsync(ct);
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(30));
        foreach (var row in rows)
        {
            if (budget.IsCancellationRequested || !_config.IsOperationCurrent()) break;
            cursor.Position = row.Key;
            try
            {
                var receipt = ImportPlanReceipt.Parse(row.Data);
                var torrent = new TorrentInfo
                {
                    Hash = receipt.Hash,
                    ClientInstanceId = receipt.Client,
                    AddedOn = receipt.AddedOn,
                    Category = category,
                    ContentPath = receipt.ContentPath,
                    SavePath = receipt.SavePath
                };
                var selectedKey = ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-plan");
                if (ImportReceiptScope.HasConflictingLegacyScope(_dbContext, torrent, arr, "import-plan")
                    || selectedKey != row.Key || MaintenancePersistence.ReadRaw(_dbContext, row.Key) != row.Data)
                {
                    if (_issues != null)
                        await _issues.ReportAsync(PendingImportScopeIssue(instance, receipt.Client, receipt.Hash)
                            .WithEvidence("Conflicting historical and scoped import receipts are retained; neither claim is replayed."), budget.Token);
                    continue;
                }
                var client = _qbitManager.GetClient(receipt.Client);
                torrent.EndpointBinding = (client as RegisteredTorrentClient)?.EndpointBinding;
                if (client == null || torrent.EndpointBinding != receipt.ClientEndpointBinding) continue;
                var matching = (await client.GetTorrentsAsync(cancellationToken: budget.Token))
                    .Where(item => item.Hash.Equals(receipt.Hash, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (!ReferenceEquals(_qbitManager.GetClient(receipt.Client), client) || matching.Length > 1) continue;
                var missing = matching.Length == 0;
                if (!missing)
                {
                    var current = matching[0];
                    current.ClientInstanceId = receipt.Client;
                    if (current.IsAutomationExcluded() || current.EndpointBinding != receipt.ClientEndpointBinding
                        || !HasImportReceiptScope(receipt, current, instance, arr)
                        || CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, current)) continue;
                    // The original Arr may settle a previous command after category reassignment.
                    // Observe the actual native category; never dispatch or synthesize a route.
                    torrent = current;
                }
                if (await ReconcileImportPlanAsync(torrent, category, budget.Token, allowMissing: missing,
                        allowAssociatedReconciliation: !missing) == ImportRescueOutcome.Confirmed)
                {
                    _ = TorrentLibraryIdentity.UniqueRows(_dbContext, receipt.Hash, receipt.Client);
                    await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE torrentlibrary SET imported=1, importsubmittedat=NULL
                        WHERE hash={receipt.Hash} COLLATE NOCASE AND torrentarr_client_id_equals(qbitinstance, {receipt.Client})
                            AND arrinstance={instance} COLLATE NOCASE AND torrentaddedon={receipt.AddedOn}
                            AND clientendpointbinding={receipt.ClientEndpointBinding} AND arrserverbinding={TorrentLibraryIdentity.ArrBinding(receipt.Server, receipt.Type)}
                        """, budget.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Import plan reconciliation held for {Instance}: {Error}", instance, DiagnosticText.Error(ex));
            }
        }
        if (rows.Count > 0 && _config.Revision == _config.LatestRevision) MaintenancePersistence.Write(_dbContext, cursorKey, cursor);
    }
}

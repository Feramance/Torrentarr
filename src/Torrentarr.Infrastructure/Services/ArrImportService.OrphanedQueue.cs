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

namespace Torrentarr.Infrastructure.Services;

public partial class ArrImportService
{
    // Only Radarr and Sonarr currently expose the parser/catalog evidence needed
    // to prove absence; unsupported or ambiguous Arr responses never authorize retirement.
    internal static bool IsOrphanQueueWarning(string type, string? status, string? trackedStatus, string? state)
        => type.ToLowerInvariant() is "radarr" or "sonarr"
            && string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
            && string.Equals(trackedStatus, "warning", StringComparison.OrdinalIgnoreCase)
            && string.Equals(state, "importBlocked", StringComparison.OrdinalIgnoreCase);

    internal static bool TryReadOrphanQueueRow(string type, JObject row, out int? parent)
    {
        parent = null;
        if (ArrQueuePaging.HasAmbiguousFields(row) || type is not ("radarr" or "sonarr")
            || row["id"]?.Type != JTokenType.Integer || row["id"]!.Value<int>() <= 0
            || row["downloadId"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(row["downloadId"]!.Value<string>())
            || row["downloadClient"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(row["downloadClient"]!.Value<string>())
            || row["sizeleft"]?.Type != JTokenType.Integer || row["sizeleft"]!.Value<long>() != 0
            || !IsOrphanQueueWarning(type, row["status"]?.Value<string>(), row["trackedDownloadStatus"]?.Value<string>(), row["trackedDownloadState"]?.Value<string>())
            || !TryReadHistoricalExternalId(row, type == "radarr" ? "movieId" : "seriesId", out var id))
            return false;
        if (type == "sonarr")
        {
            if (!TryReadHistoricalExternalId(row, "episodeId", out var episode) || episode != null) return false;
            if (row.Property("episodeIds", StringComparison.OrdinalIgnoreCase) is { } episodes
                && (episodes.Name != "episodeIds" || episodes.Value.Type != JTokenType.Null && episodes.Value is not JArray { Count: 0 })) return false;
        }
        if (id != null) parent = int.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    internal static bool OrphanImportClaimsInactive(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (NativeAliasRecovery.HasUnverified(db, torrent)
            || ImportReceiptScope.HasConflictingLegacyRows(db, torrent, "import-plan")
            || ImportReceiptScope.HasConflictingLegacyRows(db, torrent, "import-rescue")
            || FailedTorrentReceipt.BlocksRemoval(db, torrent)
            || HasPendingSecondaryQueueAttribution(db, torrent)) return false;
        try
        {
            foreach (var row in ImportReceiptScope.Rows(db, torrent, "import-plan").Select(row => row.Data).ToArray())
            {
                var plan = ImportPlanReceipt.Parse(row);
                if (plan.State == "pending" || plan.Files.Any(file => file.State == "pending" || file.RejectedMediaHistoryPending)
                    || SharedStorageGuard.HasActiveImportSource(db, plan)) return false;
            }
            if (ImportReceiptScope.Rows(db, torrent, "import-rescue").Select(row => row.Data).ToArray()
                .Select(ImportRescueReceipt.Parse).Any(receipt => receipt.Stage is "pending" or "unconfirmed")) return false;
            var recent = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 900;
            return !TorrentLibraryIdentity.IncarnationRows(db, torrent).Any(row => row.ImportSubmittedAt > recent);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException) { return false; }
    }

    // A named Arr download-client route and hash identify an orphan candidate even when
    // its historical output path differs from the native path. Final retirement still verifies
    // the current incarnation, every Arr association, HnR and physical file references.
    internal async Task<TorrentInfo?> ResolveOrphanedQueueTorrentAsync(ArrInstanceConfig owner, int queueId, string hash, CancellationToken ct)
    {
        using var arr = ArrImportClient.Create(owner);
        if (arr is not IArrActivityClient adapter) return null;
        var rows = await ReadImportQueueRecordsAsync(arr, ct);
        var row = rows.SingleOrDefault(item => item["id"]!.Value<int>() == queueId);
        if (row == null || !TryReadOrphanQueueRow(owner.Type.ToLowerInvariant(), row, out _)
            || !HashMatches(row["downloadId"]!.Value<string>(), hash)) return null;
        var routes = await ReadQueueClientRoutesAsync(adapter, ct);
        if (!routes.TryGetValue(row["downloadClient"]!.Value<string>()!, out var route)
            || _config.GetTorrentClient(route.Instance) is not { Disabled: false }
            || _qbitManager.GetClient(route.Instance) is not { } native) return null;
        var torrent = await native.GetTorrentAsync(hash, ct);
        if (torrent == null || !HashMatches(torrent.Hash, hash) || !TorrentLibraryIdentity.IsBound(torrent)
            || !ReferenceEquals(_qbitManager.GetClient(route.Instance), native) || !_config.IsOperationCurrent()
            || ConfigMutationGuard.IsRenamePending()) return null;
        torrent.ClientInstanceId = route.Instance;
        return CategoryRoutingHelper.MatchesArrProcessingRoute(_config, owner, torrent) ? torrent : null;
    }

    private static void IgnoreQueueCompletionEstimate(JArray rows)
    {
        // Stock Arrs recompute this display estimate for completed items; it is not identity or import evidence.
        foreach (var row in rows.OfType<JObject>()) row.Remove("estimatedCompletionTime");
    }

    internal async Task<bool> OrphanedQueueStillVerifiedAsync(ArrInstanceConfig owner, int queueId, TorrentInfo torrent, CancellationToken ct)
    {
        using var configuration = _config.BeginOperation();
        if (!owner.Managed || owner.SearchOnly || !TorrentLibraryIdentity.IsBound(torrent)
            || !TorrentProcessor.IsUnregisteredCleanupScope(_config, torrent)
            || !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, owner, torrent)
            || !TorrentStateCommands.StorageDownloadCompleted(torrent) || !OrphanImportClaimsInactive(_dbContext, torrent)
            || _qbitManager.GetClient(torrent.ClientInstanceId) is not { } native) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            var historyInventory = new HashSet<HistoryInventoryEntry>();
            var queues = new List<(ArrInstanceConfig Arr, JArray Rows, HashSet<int> Known, JToken? Parsed)>();
            var ownerPresent = false;
            var plans = ImportReceiptScope.Rows(_dbContext, torrent, "import-plan").Select(row => row.Data).ToArray().Select(ImportPlanReceipt.Parse).ToArray();
            var rescues = ImportReceiptScope.Rows(_dbContext, torrent, "import-rescue").Select(row => row.Data).ToArray().Select(ImportRescueReceipt.Parse).ToArray();
            foreach (var integration in RemovalImportIntegrations(_config, torrent))
            {
                using var arr = ArrImportClient.Create(integration);
                if (await HasUnfinishedImportCommandAsync(arr, torrent.Hash, token)) return false;
                var rows = await ReadAttributedImportQueueAsync(_config, arr, torrent, token, registry: _qbitManager,
                    nativeClient: native, historyInventory: historyInventory);
                var known = new HashSet<int>();
                JToken? parsed = null;
                if (rows.Count != 0)
                {
                    if (!integration.Managed || integration.SearchOnly) return false;
                    var server = ArrActivityTracking.ServerKey(integration);
                    var type = integration.Type.ToLowerInvariant();
                    foreach (var item in rows)
                    {
                        if (item is not JObject row || !TryReadOrphanQueueRow(type, row, out var parent)) return false;
                        if (parent.HasValue) known.Add(parent.Value);
                        if (ReferenceEquals(integration, owner) && row["id"]!.Value<int>() == queueId) ownerPresent = true;
                    }
                    foreach (var plan in plans.Where(plan => plan.AddedOn == torrent.AddedOn && plan.Server == server && plan.Type == type))
                        known.UnionWith(plan.Files.SelectMany(file => type == "radarr" ? file.MediaIds.Append(file.ParentId) : [file.ParentId]).Where(id => id > 0));
                    if (type == "radarr")
                        known.UnionWith(rescues.Where(receipt => receipt.AddedOn == torrent.AddedOn && receipt.Server == server).Select(receipt => receipt.MovieId));
                    parsed = await ReadOrphanMediaAbsenceAsync(arr, type, torrent.Name, known, token);
                    if (parsed == null) return false;
                }
                IgnoreQueueCompletionEstimate(rows);
                queues.Add((integration, rows, known, parsed));
            }
            if (!ownerPresent) return false;
            // Do not allow changed queue associations or newly started imports after slow catalog reads.
            foreach (var (integration, priorRows, known, parsed) in queues)
            {
                using var arr = ArrImportClient.Create(integration);
                if (parsed != null && !JToken.DeepEquals(parsed, await ReadOrphanMediaAbsenceAsync(arr, integration.Type.ToLowerInvariant(), torrent.Name, known, token))) return false;
                if (await HasUnfinishedImportCommandAsync(arr, torrent.Hash, token)) return false;
                var rows = await ReadAttributedImportQueueAsync(_config, arr, torrent, token, registry: _qbitManager,
                    nativeClient: native, historyInventory: historyInventory);
                IgnoreQueueCompletionEstimate(rows);
                if (!JToken.DeepEquals(rows, priorRows)) return false;
            }
            var current = await native.GetTorrentAsync(torrent.Hash, token);
            return current != null && string.Equals(torrent.Name, current.Name, StringComparison.Ordinal)
                && ImportSourceMatches(torrent, current, requireComplete: true) && current.Tags == torrent.Tags
                && TorrentStateCommands.StorageDownloadCompleted(current) && OrphanImportClaimsInactive(_dbContext, torrent)
                && await ImportHistoryInventoryStillCurrentAsync(_config, _qbitManager, torrent, historyInventory, token, native)
                && _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                && ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), native);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is ArrApiException or JsonException or InvalidDataException or IOException
            or HttpRequestException or ArgumentException or FormatException or OverflowException or NotSupportedException)
        { return false; }
    }

    private static async Task<JToken?> ReadOrphanMediaAbsenceAsync(IArrImportClient client, string type, string title,
        IReadOnlySet<int> known, CancellationToken ct)
    {
        if (type is not ("radarr" or "sonarr") || string.IsNullOrWhiteSpace(title)) return null;
        var parsed = await client.ReadImportAsync("parse?title=" + Uri.EscapeDataString(title), ct);
        var absent = HistoricalMediaAbsencePredicate(type, known, parsed);
        return absent != null && !await client.AnyMediaCatalogRowAsync(row => !absent(row), ct) ? parsed : null;
    }

    // A previous execution failure is not an ongoing orphan issue when the
    // authoritative Arr has since restored the item or removed its queue row.
    // Unknown routes, malformed observations and unavailable services never clear it.
    internal async Task ReconcileOrphanWarningsAsync(ArrInstanceConfig owner, IReadOnlySet<string>? dueClients, CancellationToken ct)
    {
        if (_issues == null || owner.Type.ToLowerInvariant() is not ("radarr" or "sonarr")
            || CategoryRoutingHelper.FindArrForProcessingCategory(_config, owner.Category) is not { } section) return;
        const string prefix = "torrent.removal.";
        var code = prefix + TorrentRemovalIntent.OrphanedCompletedQueue;
        ClientIdentityQuery.Prepare(_dbContext);
        var warnings = await _dbContext.OperationalIssues.AsNoTracking().Where(row => row.ResolvedAt == null
            && row.Code == code && ClientIdentityQuery.Matches(row.ArrInstance, section) && row.SubjectType == "torrent").ToListAsync(ct);
        foreach (var warning in warnings)
        {
            if (dueClients != null && !dueClients.Contains(warning.ClientInstance)) continue;
            var started = DateTime.UtcNow;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            try
            {
                if (_qbitManager.GetClient(warning.ClientInstance) is not { } native
                    || _config.GetTorrentClient(warning.ClientInstance) is not { Disabled: false }
                    || await native.GetTorrentAsync(warning.SubjectId.ToLowerInvariant(), token) is not { } torrent
                    || !TorrentLibraryIdentity.IsBound(torrent)) continue;
                torrent.ClientInstanceId = warning.ClientInstance;
                if (DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn).UtcDateTime > warning.LastObserved
                    || !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, owner, torrent)) continue;
                using var arr = ArrImportClient.Create(owner);
                async Task<JArray> ReadRowsAsync()
                {
                    var evidence = await ReadAttributedImportQueueAsync(_config, arr, torrent, token,
                        registry: _qbitManager, nativeClient: native);
                    IgnoreQueueCompletionEstimate(evidence);
                    return evidence;
                }
                var rows = await ReadRowsAsync();
                if (!await OrphanWarningNoLongerAppliesAsync(arr, owner.Type.ToLowerInvariant(), torrent.Name, rows, token)
                    || !JToken.DeepEquals(rows, await ReadRowsAsync())
                    || !await OrphanWarningNoLongerAppliesAsync(arr, owner.Type.ToLowerInvariant(), torrent.Name, rows, token)
                    || await native.GetTorrentAsync(torrent.Hash, token) is not { } latest
                    || !string.Equals(torrent.Name, latest.Name, StringComparison.Ordinal)
                    || !ImportSourceMatches(torrent, latest, requireComplete: true)
                    || !ReferenceEquals(_qbitManager.GetClient(warning.ClientInstance), native)
                    || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) continue;
                await _issues.TryResolveExactVerifiedAsync(new(code, "automation", "", "", "",
                    ArrInstance: warning.ArrInstance, ClientInstance: warning.ClientInstance, SubjectType: warning.SubjectType, SubjectId: warning.SubjectId),
                    new(warning.Id, warning.ArrInstance, warning.LastObserved, warning.Occurrences, warning.EvidenceJson), started,
                    "The current attributed Arr queue or restored library association no longer requires orphan retirement.", ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is ArrApiException or JsonException or InvalidDataException or IOException
                or HttpRequestException or ArgumentException or FormatException or OverflowException or NotSupportedException)
            { }
        }
    }

    private static async Task<bool> OrphanWarningNoLongerAppliesAsync(IArrImportClient arr, string type, string title,
        JArray rows, CancellationToken ct)
    {
        if (rows.Count == 0) return true;
        var entity = type == "radarr" ? "movie" : "series";
        var parents = new HashSet<int>();
        var stillBlocked = false;
        foreach (var item in rows)
        {
            if (item is not JObject row || ArrQueuePaging.HasAmbiguousFields(row)
                || row["downloadClient"] is not JValue { Value: string client } || string.IsNullOrWhiteSpace(client)
                || row["status"] is not JValue { Value: string status } || string.IsNullOrWhiteSpace(status)
                || row["trackedDownloadStatus"] is not JValue { Value: string tracked } || string.IsNullOrWhiteSpace(tracked)
                || row["trackedDownloadState"] is not JValue { Value: string state } || string.IsNullOrWhiteSpace(state)
                || !TryReadHistoricalExternalId(row, entity + "Id", out var parent)) return false;
            if (status.Equals("completed", StringComparison.OrdinalIgnoreCase)
                && (tracked.Equals("ok", StringComparison.OrdinalIgnoreCase) || tracked.Equals("warning", StringComparison.OrdinalIgnoreCase))
                && (state.Equals("importPending", StringComparison.OrdinalIgnoreCase)
                    || state.Equals("importing", StringComparison.OrdinalIgnoreCase)
                    || state.Equals("imported", StringComparison.OrdinalIgnoreCase))) continue;
            if (!IsOrphanQueueWarning(type, status, tracked, state)) return false;
            stillBlocked = true;
            if (parent != null) parents.Add(int.Parse(parent, System.Globalization.CultureInfo.InvariantCulture));
        }
        if (!stillBlocked) return true;
        // A parser resource or a current queue parent is positive only if the
        // exact internal ID exists in the independently fetched, validated catalog.
        var resource = await arr.ReadImportAsync("parse?title=" + Uri.EscapeDataString(title), ct);
        if (resource is not JObject parsed || ArrQueuePaging.HasAmbiguousFields(parsed)) return false;
        if (parsed[entity] is JObject media && !ArrQueuePaging.HasAmbiguousFields(media)
            && TryReadHistoricalExternalId(media, "id", out var parsedId) && parsedId != null)
            parents.Add(int.Parse(parsedId, System.Globalization.CultureInfo.InvariantCulture));
        if (parents.Count == 0) return false;
        return await arr.AnyMediaCatalogRowAsync(row => row["id"]?.Type == JTokenType.Integer && parents.Contains(row["id"]!.Value<int>()), ct);
    }

    // Only run the expensive Arr identity proof when fresh HnR/cleanup policy permits
    // retirement. The normal historical disposition continues passive HnR reporting.
    internal async Task<bool> TryRetireOrphanedQueueAsync(ArrInstanceConfig owner, int queueId, TorrentInfo torrent,
        ISafeDeletionService deletion, CancellationToken ct)
    {
        if (_seedingService == null || !TorrentLibraryIdentity.IsBound(torrent)
            || !TorrentStateCommands.StorageDownloadCompleted(torrent) || !TorrentProcessor.IsUnregisteredCleanupScope(_config, torrent))
            return false;
        var started = DateTime.UtcNow;
        var section = CategoryRoutingHelper.FindArrForProcessingCategory(_config, owner.Category);
        var decision = await _seedingService.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.OrphanedCompletedQueue, ct);
        // HnR-protected torrents normally need no expensive additional Arr reads.
        // If a generic binding issue is active, prove the orphan before resolving only
        // that historical classification; independent media/storage faults remain visible.
        var passiveBinding = false;
        if (decision?.IsExpectedPolicyDeferral() == true && _issues != null && section != null)
        {
            ClientIdentityQuery.Prepare(_dbContext);
            passiveBinding = await _dbContext.OperationalIssues.AsNoTracking().AnyAsync(row => row.ResolvedAt == null
                && (row.Code == "import.library-binding" || row.Code == "import.legacy-binding")
                && row.ArrInstance == section && ClientIdentityQuery.Matches(row.ClientInstance, torrent.ClientInstanceId)
                && row.SubjectType == "torrent" && row.SubjectId.ToUpper() == torrent.Hash.ToUpperInvariant(), ct);
        }
        if (decision?.Allowed != true && !passiveBinding || !await OrphanedQueueStillVerifiedAsync(owner, queueId, torrent, ct)) return false;
        if (section != null) await ResolveHistoricalReportsAsync(section, torrent, started, started, ct);
        if (decision?.Allowed != true) return true;
        var result = await deletion.RemoveOrphanedCompletedTorrentAsync(torrent,
            token => OrphanedQueueStillVerifiedAsync(owner, queueId, torrent, token), ct);
        var report = new OperationalIssueReport("torrent.removal." + TorrentRemovalIntent.OrphanedCompletedQueue, "automation",
            "Orphaned torrent retirement blocked", "", "Wait for verified native and Arr evidence; do not bypass HnR or shared-file protection.",
            ArrInstance: section ?? "", ClientInstance: torrent.ClientInstanceId, SubjectType: "torrent", SubjectId: torrent.Hash.ToUpperInvariant(),
            Severity: "warning", Target: "maintenance");
        if (!result.Success)
        {
            var reason = DiagnosticText.Safe(result.Error ?? "No confirmed removal.");
            _logger.LogInformation("Orphaned Arr queue retirement deferred: {Reason}", reason);
            if (_issues != null && result.RemovalDecision?.IsExpectedPolicyDeferral() != true
                && (result.NativeDeletionFailed || result.ExecutionFailed || result.RemovalDecision is { Blockers.Count: > 0 }))
                await _issues.ReportAsync(report with
                {
                    Impact = reason,
                    Evidence = new IssueEvidence(Removal:
                    new(torrent.Name, torrent.Category, TorrentRemovalIntent.OrphanedCompletedQueue.ToString(), reason, result.RemovalDecision?.Blockers ?? []))
                });
        }
        else if (_issues != null && _qbitManager.GetClient(torrent.ClientInstanceId) is RegisteredTorrentClient { EndpointBinding: { } endpoint } registered
            && endpoint == torrent.EndpointBinding)
        {
            using var configuration = _config.BeginOperation();
            var absenceStarted = DateTime.UtcNow;
            if (await registered.GetTorrentAsync(torrent.Hash, ct) == null && ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), registered)
                && _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending())
            {
                registered.RequireCurrentInventory();
                await _issues.ResolveVerifiedAsync(report, absenceStarted, "Confirmed native absence after orphan retirement.", ct);
            }
        }
        return true;
    }
}

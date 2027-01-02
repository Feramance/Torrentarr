using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

public sealed class ArrActivityCollector(IServiceScopeFactory scopes, IServiceProvider services,
    TorrentarrConfig config, ILogger<ArrActivityCollector> logger) : BackgroundService
{
    private long _lastPrune;
    private bool _historyPruneBacklog;
    private const int HistoryBatchLimit = 500;
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var supervisor = services.GetService<IProcessOrchestrator>();
                var statuses = supervisor == null ? new Dictionary<string, ProcessStatus>() : await supervisor.GetProcessStatusAsync();
                await CollectAsync(DateTimeOffset.UtcNow, statuses, ReadAsync, ct, () => DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Arr activity collection unavailable"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal static Task<JArray> ReadAsync(ArrInstanceConfig settings, string resource, CancellationToken ct)
        => ReadAsync(settings, resource, ct, null);

    internal static async Task<JArray> ReadAsync(ArrInstanceConfig settings, string resource, CancellationToken ct, Func<JObject, bool>? retainHistory)
    {
        using IArrActivityClient client = settings.Type.ToLowerInvariant() switch
        {
            "radarr" => new RadarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
            "sonarr" => new SonarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
            "lidarr" => new LidarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
            "readarr" => new ReadarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
            _ => throw new InvalidOperationException("Unsupported Arr activity type")
        };
        return await client.ReadActivityAsync(resource, ct, retainHistory);
    }

    internal async Task CollectAsync(DateTimeOffset now, IReadOnlyDictionary<string, ProcessStatus> statuses,
        Func<ArrInstanceConfig, string, CancellationToken, Task<JArray>> read, CancellationToken ct = default,
        Func<DateTimeOffset>? clock = null)
    {
        using var configuration = config.BeginOperation();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await TorrentCommandProcessLease.RecoverExitedAsync(db, ct);
        try { await TagAssignmentCommands.FlushPendingAsync(db, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { logger.LogWarning(ex, "Unable to persist completed tag command outcomes; retrying on the next activity pass"); }
        // Register current endpoints before attributing older evidence. A failed association
        // must not suppress healthy integrations or unrelated command recovery.
        var unavailableEndpoints = new HashSet<(string Type, string Endpoint)>();
        foreach (var settings in config.ArrInstances.Values.Where(settings => settings.Type is "radarr" or "sonarr" or "lidarr" or "readarr"
            && !string.IsNullOrWhiteSpace(settings.URI) && settings.URI != "CHANGE_ME")
            .DistinctBy(settings => (settings.Type, RadarrSearchReceipt.CanonicalEndpoint(settings.URI))))
        {
            try
            {
                using var recovery = SqliteFailureLogging.EnterRecovery("Arr endpoint association observation");
                await ArrCommandIncarnation.ResolvePeerServerKeysAsync(db, settings, ArrCommandIncarnation.PeerSettings(config, settings), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                unavailableEndpoints.Add((settings.Type, RadarrSearchReceipt.CanonicalEndpoint(settings.URI)));
                logger.LogDebug(ex, "Arr endpoint association unavailable for {Type}", settings.Type);
            }
        }
        var issues = scope.ServiceProvider.GetService<IOperationalIssueReporter>();
        var minute = now.ToUnixTimeSeconds() / 60;
        foreach (var (name, settings) in config.ArrInstances.ToArray())
        {
            if (!settings.Managed || settings.Type is not ("radarr" or "sonarr" or "lidarr" or "readarr")) continue;
            var status = statuses.GetValueOrDefault(name);
            var fresh = status?.IsAlive == true && status.ConfigRevision >= config.Revision && status.LastHeartbeat is { } heartbeat
                && now.UtcDateTime - heartbeat <= TimeSpan.FromSeconds(15) && heartbeat <= now.UtcDateTime;
            var observed = fresh;
            try
            {
                using var recovery = SqliteFailureLogging.EnterRecovery("Arr completion evidence observation");
                if (unavailableEndpoints.Contains((settings.Type, RadarrSearchReceipt.CanonicalEndpoint(settings.URI))))
                    throw new InvalidDataException("Arr endpoint association unavailable; holding command evidence.");
                // Repeated callers in one minute must not poll Arr again or rewrite coverage.
                var serverKey = ArrActivityTracking.ServerKey(settings);
                if (await db.ArrActivitySamples.AnyAsync(s => s.Instance == name && s.Server == serverKey && s.Type == settings.Type && s.Minute == minute, ct)) continue;
                var pending = await db.ArrActivityOperations.Where(o => o.Instance == name && o.Outcome == "pending").ToListAsync(ct);
                var eligible = new List<ArrActivityOperation>();
                foreach (var operation in pending)
                {
                    if (operation.Server != serverKey || operation.Type != settings.Type || operation.SubmittedAt < now.ToUnixTimeSeconds() - 604800)
                        operation.Outcome = "expired";
                    else eligible.Add(operation);
                }
                var historyPending = await db.WorkerHistory.Where(e => (e.ReconciliationInstance ?? e.Instance) == name && e.Outcome == "submitted" && e.CommandId != null).ToListAsync(ct);
                if (eligible.Count > 0 || historyPending.Count > 0)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    var commands = ArrCommandInventory.Validate(await read(settings, "command", timeout.Token));
                    var server = ArrActivityTracking.ServerKey(settings);
                    var hasImports = eligible.Any(o => o.Kind == "import");
                    var importPlans = new List<ImportPlanReceipt>();
                    if (hasImports || historyPending.Any(entry => entry.Type == "import"))
                    {
                        var planRows = await db.MaintenanceState.FromSqlInterpolated($"""
                            SELECT Key, Data FROM torrentarr_maintenance_state
                            WHERE substr(Key, -12) = '|import-plan'
                                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Instance') END = {name}
                                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Server') END = {server}
                            """).AsNoTracking().ToListAsync(ct);
                        foreach (var row in planRows)
                        {
                            try { importPlans.Add(ImportPlanReceipt.Parse(row.Data)); }
                            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException)
                            { logger.LogDebug("Import history receipt is unavailable for {Instance}", name); }
                        }
                    }
                    JArray history = [];
                    if (hasImports)
                    {
                        // Readarr can finish a file before the POST response records the activity operation.
                        var since = DateTimeOffset.FromUnixTimeSeconds(eligible.Where(o => o.Kind == "import").Min(o =>
                            ReadarrCommandFiles(o, importPlans).Select(ReadarrHistoryFloor).DefaultIfEmpty(o.SubmittedAt).Min()));
                        var eventType = ImportHistoryEventType(settings.Type, aggregateLidarr: true);
                        history = await read(settings, $"history/since?date={Uri.EscapeDataString(since.ToString("O"))}&eventType={eventType}", timeout.Token);
                    }
                    var historyObservedAt = clock?.Invoke() ?? now;
                    var historyIds = historyPending.Where(e => e.CommandId.HasValue).Select(e => e.CommandId!.Value).Distinct().ToList();
                    var relevantIds = eligible.Select(operation => operation.CommandId).Concat(historyIds).Distinct().ToArray();
                    var peers = ArrCommandIncarnation.PeerSettings(config, settings);
                    var peerServers = await ArrCommandIncarnation.ResolvePeerServerKeysAsync(db, settings, peers, ct);
                    var knownIncarnations = await ReadKnownIncarnationsAsync(db, relevantIds, [name], settings, ct, peers: peers);
                    var possibleServers = peerServers.Concat(knownIncarnations.Select(row => row.Server)).Distinct().ToArray();
                    await ReconcileAsync(db, eligible, commands, history, now, ct, importPlans, settings, knownIncarnations, peers, historyObservedAt);
                    var rescueKeys = historyPending.Where(entry => entry.Type == "import" && entry.SubmissionId != null
                        && entry.SubjectType == "torrent" && entry.ClientInstance.Length > 0 && entry.SubjectId.Length > 0)
                        .SelectMany(RescueReceiptKeys).Distinct().ToArray();
                    var rescueReceipts = new Dictionary<string, ImportRescueReceipt>(StringComparer.Ordinal);
                    if (rescueKeys.Length > 0)
                    {
                        var rescueRows = await db.MaintenanceState.AsNoTracking().Where(row => rescueKeys.Contains(row.Key)).ToListAsync(ct);
                        foreach (var row in rescueRows)
                        {
                            try { rescueReceipts[row.Key] = ImportRescueReceipt.Parse(row.Data); }
                            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException)
                            { logger.LogDebug("Import rescue history receipt is unavailable for {Instance}", name); }
                        }
                    }
                    var historyOperations = await db.ArrActivityOperations.Where(o => peerServers.Contains(o.Server)
                        && o.Type == settings.Type && historyIds.Contains(o.CommandId)).ToListAsync(ct);
                    ReconcileHistory(historyPending, historyOperations, commands, server, settings.Type, now, importPlans, rescueReceipts, knownIncarnations, possibleServers);
                }
                try { await ObserveSearchGrabsAsync(db, name, settings, now, read, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogDebug("Search grab evidence unavailable for {Instance}: {Error}", name,
                    Torrentarr.Core.Services.DiagnosticText.Error(ex));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { observed = false; logger.LogDebug(ex, "Arr completion evidence unavailable for {Instance}", name); }
            if (!config.IsOperationCurrent()) return;
            using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
            if (!config.IsOperationCurrent()) return;
            db.ArrActivitySamples.Add(new ArrActivitySample
            {
                Instance = name,
                Server = ArrActivityTracking.ServerKey(settings),
                Type = settings.Type,
                Minute = minute,
                QueueDepth = fresh && status!.QueueCount is >= 0 ? status.QueueCount : null,
                CompletionObserved = observed
            });
            await db.SaveChangesAsync(ct);
            // Every integration's observations are committed; do not retain its EF graph
            // while collecting the next integration's independent history.
            db.ChangeTracker.Clear();
        }
        if (!config.IsOperationCurrent()) return;
        using var retentionAdmission = ConfigMutationGuard.EnterActionAdmission(ct);
        var retentionDue = minute - _lastPrune >= 60;
        if (retentionDue || _historyPruneBacklog)
        {
            try
            {
                var staleHistory = now.AddDays(-7);
                var updated = await SqliteWriteRetry.RunAsync(db, "expire worker history submissions",
                    token => db.WorkerHistory.Where(e => e.Outcome == "submitted" && e.Timestamp < staleHistory)
                        .OrderBy(e => e.Timestamp).ThenBy(e => e.Id).Take(HistoryBatchLimit)
                        .ExecuteUpdateAsync(update => update.SetProperty(e => e.Outcome, "unknown").SetProperty(e => e.CompletedAt, now), token), ct, logger, issues);
                var deleted = await SqliteWriteRetry.RunAsync(db, "prune worker history",
                    token => PruneHistoryAsync(db, config.Settings.HistoryRetentionDays, now, token), ct, logger, issues);
                _historyPruneBacklog = updated == HistoryBatchLimit || deleted == HistoryBatchLimit;
            }
            catch (SqliteWriteBusyException) { _historyPruneBacklog = true; }
        }
        if (retentionDue)
        {
            var oldestMinute = minute / ArrActivityApi.HourBucketMinutes * ArrActivityApi.HourBucketMinutes - ArrActivityApi.WeekMinutes;
            await db.ArrActivitySamples.Where(s => s.Minute < oldestMinute).ExecuteDeleteAsync(ct);
            var expiredSubmission = now.ToUnixTimeSeconds() - ArrActivityApi.WeekMinutes * 60;
            await db.ArrActivityOperations.Where(o => o.ConfirmedAt != null
                ? o.ConfirmedAt < oldestMinute * 60
                : o.SubmittedAt < expiredSubmission).ExecuteDeleteAsync(ct);
            await db.SearchDecisions.Where(d => d.ObservedAt < expiredSubmission).ExecuteDeleteAsync(ct);
            await db.RetirementUploads.Where(o => o.Seen < expiredSubmission).ExecuteDeleteAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM torrentarr_maintenance_state
                WHERE Key LIKE '%||search-rest:%'
                    AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.SearchRestUntil') END < {now.ToUnixTimeSeconds()}
                """, ct);
            await PruneCommandReceiptsAsync(db, now, ct);
            _lastPrune = minute;
        }
    }

    private async Task ObserveSearchGrabsAsync(TorrentarrDbContext db, string instance, ArrInstanceConfig arr,
        DateTimeOffset now, Func<ArrInstanceConfig, string, CancellationToken, Task<JArray>> read, CancellationToken ct)
    {
        var since = arr.Search.UnsuccessfulSearchRestMinutes > 0 ? now.AddDays(-7) : now.AddMinutes(-30);
        var server = ArrActivityTracking.ServerKey(arr);
        ILookup<int, ArrActivityOperation>? confirmed = null;
        var recentCompletion = now.ToUnixTimeSeconds() - SearchItemRest.ConfirmationSeconds - 15 * 60;
        if (arr.Search.UnsuccessfulSearchRestMinutes > 0)
        {
            var completedIds = await db.ArrActivityOperations.AsNoTracking().Where(operation => operation.Instance == instance
                && operation.Server == server && operation.Type == arr.Type && operation.Kind == "search" && operation.Outcome == "completed"
                && operation.ConfirmedAt >= recentCompletion).Select(operation => operation.CommandId).Distinct().ToArrayAsync(ct);
            confirmed = (await db.ArrActivityOperations.AsNoTracking().Where(operation => operation.Instance == instance
                && operation.Server == server && operation.Type == arr.Type && completedIds.Contains(operation.CommandId)).ToListAsync(ct))
                .ToLookup(operation => operation.CommandId);
        }
        var recent = now.AddMinutes(-30).ToUnixTimeSeconds();
        var decisions = new List<(SearchDecision Row, SearchDecisionHistory.Decision? Entry)>();
        await foreach (var row in db.SearchDecisions.AsNoTracking().Where(d => d.Instance == instance
                && d.ObservedAt > since.ToUnixTimeSeconds() && d.Key.StartsWith("submitted:") && d.GrabbedAt == null && d.NoGrabAt == null)
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            var entry = System.Text.Json.JsonSerializer.Deserialize<SearchDecisionHistory.Decision>(row.Data);
            if (!SearchDecisionHistory.MatchesSource(entry, server, arr.Type) || entry!.SubmittedAt is not long submitted) continue;
            if (confirmed != null && row.ObservedAt < recent
                && !(entry.CommandId is int command && ArrCommandIncarnation.MatchSubmission(confirmed[command], command, submitted, entry.SubmissionId)
                    is { Kind: "search", Outcome: "completed", ConfirmedAt: long completedAt } && completedAt >= recentCompletion)) continue;
            decisions.Add((row, entry));
        }
        if (decisions.Count == 0) return;
        since = DateTimeOffset.FromUnixTimeSeconds(decisions.Min(pair => pair.Entry!.SubmittedAt!.Value));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var history = await read(arr, $"history/since?date={Uri.EscapeDataString(since.ToString("O"))}&eventType=1", timeout.Token);
        if (!config.IsOperationCurrent()) return;
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        var grabs = SearchGrabIndex.TryCreate(decisions.Select(pair => pair.Entry!), history);
        foreach (var (row, entry) in decisions)
        {
            var grabbed = grabs == null ? FindSearchGrab(entry!, history, now) : grabs.Find(entry!, now);
            if (grabbed.HasValue || confirmed != null) db.Attach(row);
            row.GrabbedAt = grabbed;
        }
        await SearchItemRest.ReconcileAsync(db, instance, arr, decisions, history, now, ct, grabs, ArrCommandIncarnation.PeerSettings(config, arr));
    }

    internal static long? FindSearchGrab(SearchDecisionHistory.Decision decision, JArray history, DateTimeOffset now)
    {
        if (decision.SubmittedAt is not long submitted) return null;
        var itemField = GrabField(decision.Item.Type);
        if (itemField == null) return null;
        var ids = (decision.CoveredIds ?? []).ToHashSet();
        return history.OfType<JObject>().Where(entry =>
                entry["eventType"]?.Value<string>()?.ToLowerInvariant() is "grabbed" or "1"
                && int.TryParse(entry[itemField]?.Value<string>(), out var id) && ids.Contains(id)
                && !string.IsNullOrWhiteSpace(entry["downloadId"]?.Value<string>()))
            .Select(entry => EvidenceTimestamp(entry["date"]))
            .Where(date => date >= submitted && date <= now.ToUnixTimeSeconds())
            .Select(date => (long?)date).Min();
    }

    private static string? GrabField(string type) => type.ToLowerInvariant() switch
    {
        "movie" => "movieId",
        "episode" => "episodeId",
        "album" => "albumId",
        "artist" => "artistId",
        "book" => "bookId",
        "author" => "authorId",
        _ => null
    };

    internal sealed class SearchGrabIndex
    {
        private readonly Dictionary<(string Field, int Id), List<long>> _dates = [];

        internal static SearchGrabIndex? TryCreate(IEnumerable<SearchDecisionHistory.Decision> decisions, JArray history)
        {
            var index = new SearchGrabIndex();
            try
            {
                var fields = new Dictionary<string, HashSet<int>>();
                foreach (var decision in decisions.Where(decision => decision.SubmittedAt.HasValue))
                {
                    if (GrabField(decision.Item.Type) is not { } field) continue;
                    if (!fields.TryGetValue(field, out var ids)) fields[field] = ids = [];
                    ids.UnionWith(decision.CoveredIds ?? []);
                }
                if (fields.Count == 0) return index;
                foreach (var entry in history.OfType<JObject>())
                {
                    if (entry["eventType"]?.Value<string>()?.ToLowerInvariant() is not ("grabbed" or "1")) continue;
                    foreach (var (field, ids) in fields)
                    {
                        if (!int.TryParse(entry[field]?.Value<string>(), out var id) || !ids.Contains(id)
                            || string.IsNullOrWhiteSpace(entry["downloadId"]?.Value<string>())) continue;
                        if (!index._dates.TryGetValue((field, id), out var dates)) index._dates[(field, id)] = dates = [];
                        dates.Add(EvidenceTimestamp(entry["date"]));
                    }
                }
                foreach (var dates in index._dates.Values) dates.Sort();
                return index;
            }
            // Keep the original per-decision error behavior for malformed history/legacy data.
            catch (Exception ex) when (ex is ArgumentException or InvalidCastException or FormatException or NullReferenceException
                or Newtonsoft.Json.JsonException or OverflowException or InvalidOperationException)
            { return null; }
        }

        internal long? Find(SearchDecisionHistory.Decision decision, DateTimeOffset now)
        {
            if (decision.SubmittedAt is not long submitted || GrabField(decision.Item.Type) is not { } field) return null;
            long? earliest = null;
            var limit = now.ToUnixTimeSeconds();
            foreach (var id in decision.CoveredIds ?? [])
            {
                if (!_dates.TryGetValue((field, id), out var dates)) continue;
                var index = dates.BinarySearch(submitted);
                if (index < 0) index = ~index;
                if (index < dates.Count && dates[index] <= limit && (earliest == null || dates[index] < earliest.Value)) earliest = dates[index];
            }
            return earliest;
        }
    }

    internal static long EvidenceTimestamp(JToken? token) => token switch
    {
        JValue { Value: DateTime date } when date.Kind != DateTimeKind.Unspecified => new DateTimeOffset(date).ToUnixTimeSeconds(),
        JValue { Value: DateTimeOffset date } => date.ToUnixTimeSeconds(),
        JValue { Value: string text } when DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var date) => date.ToUnixTimeSeconds(),
        _ => -1L
    };

    internal static async Task<int> PruneCommandReceiptsAsync(TorrentarrDbContext db, DateTimeOffset now, CancellationToken ct = default)
    {
        var cutoff = now.AddDays(-7).UtcTicks;
        var removed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM torrentarr_maintenance_state
            WHERE Key IN (
                SELECT Key FROM torrentarr_maintenance_state
                WHERE (Key LIKE '%|state-command' AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END
                    IN ('confirmed', 'superseded', 'rejected', 'not-dispatched')
                    AND COALESCE(CASE WHEN json_valid(Data) THEN json_type(Data, '$.PairKey') END, 'null') = 'null'
                    AND NOT EXISTS (SELECT 1 FROM torrentarr_maintenance_state projection
                        WHERE projection.Key = 'monitor:shared-storage-projection:' || CASE WHEN json_valid(torrentarr_maintenance_state.Data) THEN json_extract(torrentarr_maintenance_state.Data, '$.ActionId') END)
                    OR Key LIKE '%|tag-command:%' AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END
                    IN ('confirmed', 'rejected', 'not-dispatched'))
                    AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.RecordedAt') END < {cutoff}
                ORDER BY Key LIMIT {HistoryBatchLimit}
            )
            """, ct);
        if (removed >= HistoryBatchLimit) return removed;
        // Terminal-looking JSON is not sufficient authority to discard an unreadable
        // policy fence. Validate the exact key and semantic receipt, then CAS-prune.
        var candidates = db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key LIKE '|%|native-policy-command' AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END
                IN ('confirmed', 'superseded', 'rejected', 'not-dispatched')
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.RecordedAt') END < {cutoff}
            ORDER BY Key
            """).AsNoTracking();
        // Finish reading before writes; keep at most a batch of validated keys in memory.
        var valid = new List<(string Key, string Data)>();
        await foreach (var row in candidates.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!TorrentStateCommands.CanPruneNativePolicyReceipt(row.Key, row.Data, cutoff)) continue;
            valid.Add((row.Key, row.Data));
            if (valid.Count + removed >= HistoryBatchLimit) break;
        }
        foreach (var row in valid)
            removed += await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key={row.Key} AND Data={row.Data}", ct);
        return removed;
    }

    internal static Task<int> PruneHistoryAsync(TorrentarrDbContext db, int days, DateTimeOffset now, CancellationToken ct = default)
    {
        var cutoff = days >= (now - DateTimeOffset.MinValue).TotalDays ? DateTimeOffset.MinValue : now.AddDays(-Math.Max(1, days));
        return db.WorkerHistory.Where(e => e.Outcome != "submitted" && (e.CompletedAt ?? e.Timestamp) < cutoff
                && (!(e.Type == "torrent-removal" && e.Details == "{\"duplicate\":true,\"deleteFiles\":false}" || e.Type == "native-policy-reconciliation") || !db.OperationalIssues.Any(issue =>
                    issue.ResolvedAt == null && (issue.SubjectId == e.RunId && (issue.Code == MaintenanceCoordinator.DuplicateRecoveryIssueCode
                        || issue.Code == TorrentStateCommands.NativePolicyIssueCode) || issue.Code == TorrentStateCommands.NativePolicyUnreadableCode
                        && issue.SubjectId == e.ClientEndpointBinding + ":" + e.SubjectId.ToUpper()))))
            .OrderBy(e => e.CompletedAt ?? e.Timestamp).ThenBy(e => e.Id)
            .Take(HistoryBatchLimit).ExecuteDeleteAsync(ct);
    }

    internal static void ReconcileHistory(List<WorkerHistoryEvent> events, List<ArrActivityOperation> operations,
        JArray commands, string server, string arrType, DateTimeOffset now, IReadOnlyList<ImportPlanReceipt>? importPlans = null,
        IReadOnlyDictionary<string, ImportRescueReceipt>? rescueReceipts = null, IReadOnlyList<ArrActivityOperation>? knownIncarnations = null,
        IReadOnlyCollection<string>? peerServers = null)
    {
        string Namespace(string key, string type) => type == arrType && peerServers?.Contains(key) == true ? server : key;
        var historyIncarnations = events.Select((entry, index) => (entry, index))
            .Where(item => item.entry.CommandId is > 0 && item.entry.ArrType != null)
            .Select(item => HistoryIncarnation(item.entry, item.index));
        var allIncarnations = ArrCommandIncarnation.NormalizeKnown(operations.Concat(knownIncarnations ?? []).Concat(historyIncarnations))
            .ToLookup(operation => (Namespace(operation.Server, operation.Type), operation.Type, operation.CommandId));
        for (var index = 0; index < events.Count; index++)
        {
            var entry = events[index];
            if (entry.Server != server || !string.Equals(entry.ArrType, arrType, StringComparison.OrdinalIgnoreCase) || entry.Timestamp < now.AddDays(-7)) { entry.Outcome = "unknown"; entry.CompletedAt = now; continue; }
            var command = commands.FirstOrDefault(c => c["id"]?.Value<int>() == entry.CommandId);
            var group = operations.Where(o => o.CommandId == entry.CommandId && o.Server == entry.Server && o.Type == arrType
                && o.Instance == (entry.ReconciliationInstance ?? entry.Instance)).ToArray();
            if (entry.CommandId is not > 0 || entry.SubmittedAt is not > 0) continue;
            var submissionId = string.IsNullOrWhiteSpace(entry.SubmissionId) ? null : entry.SubmissionId;
            var historyIdentity = HistoryIncarnation(entry, index);
            var knownGroup = entry.CommandId is int numericId
                ? allIncarnations[(server, arrType, numericId)].ToArray() : [];
            // Explicitly contradictory durable acceptance is not equivalent to absent optional
            // activity tracking. Never bypass it through a history projection or receipt fallback.
            if (submissionId != null && group.Any(row => row.SubmissionId == submissionId
                && (row.IdentityConflict || row.SubmittedAt != entry.SubmittedAt || row.Kind != entry.Type
                    || !ArrCommandIncarnation.CompatibleEvidence(row, historyIdentity)
                    || entry.Type == "import" && (!string.Equals(row.DownloadId, entry.SubjectId, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(row.ClientInstance, entry.ClientInstance, StringComparison.OrdinalIgnoreCase)
                        || row.TorrentAddedOn != entry.TorrentAddedOn || row.ClientEndpointBinding != entry.ClientEndpointBinding)))) continue;
            var operation = entry.CommandId is int commandId
                ? ArrCommandIncarnation.MatchSubmission(group, commandId, entry.SubmittedAt, submissionId) : null;
            if (operation != null && (operation.Kind != entry.Type || !ArrCommandIncarnation.CompatibleEvidence(operation, historyIdentity))) operation = null;
            // Old history has no stable receipt. It cannot borrow a persisted terminal result
            // when additional old or modern invocations are known, even if its second matches.
            if (submissionId == null && knownGroup.Length > 1) operation = null;
            if (operation != null && entry.Type == "import" && (entry.SubjectType != "torrent"
                || !string.Equals(entry.SubjectId, operation.DownloadId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(entry.ClientInstance, operation.ClientInstance, StringComparison.OrdinalIgnoreCase)
                || entry.TorrentAddedOn != operation.TorrentAddedOn || entry.ClientEndpointBinding != operation.ClientEndpointBinding)) operation = null;
            if (operation != null && !ArrCommandIncarnation.CanObserve(operation, command, knownGroup)) command = null;
            // Prefer a persisted matching terminal search observation to a reused remote command id.
            if (entry.Type == "search" && operation?.Outcome is "completed" or "failed")
            {
                entry.Outcome = operation.Outcome;
                entry.CompletedAt = now;
                continue;
            }
            if (entry.Type == "import" && MatchImportHistoryPlan(entry, operation, importPlans) is { } match)
            {
                var (plan, files) = match;
                if (files.All(file => file.State == "confirmed")) entry.Outcome = plan.State == "confirmed" ? "completed" : "partial";
                else if (files.All(file => file.State != "pending")) entry.Outcome = files.Any(file => file.State == "confirmed") ? "partial" : "failed";
                if (entry.Outcome != "submitted") entry.CompletedAt = now;
                UpdateImportHistoryDetails(entry, operation != null || UniqueHistoryNativeProof(entry, command, knownGroup) ? command : null, files);
                continue;
            }
            if (entry.Type == "import" && ConfirmedImportRescue(entry, rescueReceipts))
            {
                entry.Outcome = "completed";
                entry.CompletedAt = now;
                UpdateImportHistoryDetails(entry, operation != null || UniqueHistoryNativeProof(entry, command, knownGroup) ? command : null, []);
                continue;
            }
            if (entry.SubmittedAt is long submitted && operation == null)
            {
                // Optional activity persistence can fail. Known siblings from the history,
                // decisions and durable accepted receipts still preclude ambiguous native proof.
                if (submissionId != null)
                {
                    if (!UniqueHistoryNativeProof(entry, command, knownGroup)) continue;
                }
                else
                {
                    if (ArrEvidenceJson.ExplicitTime(command?["queued"])?.ToUnixTimeSeconds() is not long at
                        || at <= 0 || submitted is <= 0 or > 253402300799 || Math.Abs(at - submitted) > 60
                        || !ArrCommandIncarnation.CanObserve(historyIdentity, command, knownGroup)) continue;
                }
            }
            var state = command?["status"]?.Value<string>()?.ToLowerInvariant();
            var result = command?["result"]?.Value<string>()?.ToLowerInvariant();
            if (entry.Type == "import" && (command?["name"]?.Value<string>() == "ManualImport"
                || operation?.CommandName == "ManualImport"))
            {
                // A lost receipt must not fall back to whole-download success from one history event.
                UpdateImportHistoryDetails(entry, command, []);
                continue;
            }
            if (state is "failed" or "aborted" or "cancelled" or "canceled" || result is "failed" or "unsuccessful" or "2")
                entry.Outcome = "failed";
            else if (entry.Type == "import")
            {
                if (operation?.Outcome == "completed") entry.Outcome = "completed";
                else if (operation?.Outcome == "failed") entry.Outcome = "failed";
            }
            else if (state == "completed" && result is "successful" or "1") entry.Outcome = "completed";
            if (entry.Outcome is "completed" or "failed") entry.CompletedAt = now;
            if (entry.Type == "import") UpdateImportHistoryDetails(entry, command, []);
        }
    }

    private static ArrActivityOperation HistoryIncarnation(WorkerHistoryEvent entry, int localIndex = 0) => new()
    {
        Instance = entry.ReconciliationInstance ?? entry.Instance,
        Server = entry.Server,
        Type = entry.ArrType!,
        Kind = entry.Type,
        SubmissionId = !string.IsNullOrWhiteSpace(entry.SubmissionId) ? entry.SubmissionId : ArrCommandIncarnation.LegacyHistoryPrefix + (entry.Id > 0 ? entry.Id.ToString() : $"local:{localIndex}"),
        CommandId = entry.CommandId!.Value,
        SubmittedAt = entry.SubmittedAt ?? 0,
        NativeQueuedAt = entry.NativeQueuedAt,
        CommandName = entry.CommandName,
        DownloadId = entry.SubjectType == "torrent" ? entry.SubjectId : "",
        ClientInstance = entry.ClientInstance,
        TorrentAddedOn = entry.TorrentAddedOn,
        ClientEndpointBinding = entry.ClientEndpointBinding
    };

    private static bool UniqueHistoryNativeProof(WorkerHistoryEvent entry, JToken? command, IReadOnlyList<ArrActivityOperation> known)
        => entry.SubmissionId != null && entry.CommandId is > 0 && entry.SubmittedAt is > 0 && entry.ArrType != null
            && HistoryNativeMatches(entry, command) && ArrCommandIncarnation.CanObserve(HistoryIncarnation(entry), command, known);

    private static bool HistoryNativeMatches(WorkerHistoryEvent entry, JToken? command)
        => entry.NativeQueuedAt is long native && native > 0 && command?["queued"] is { Type: not JTokenType.Null } queued
            && ArrEvidenceJson.ExplicitTime(queued)?.ToUnixTimeSeconds() == native && !string.IsNullOrEmpty(entry.CommandName)
            && string.Equals(entry.CommandName, command["name"]?.Value<string>(), StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> RescueReceiptKeys(WorkerHistoryEvent entry)
    {
        yield return MaintenancePersistence.Key(entry.ClientInstance, entry.SubjectId, "import-rescue");
        if (entry.ArrType == "radarr" && QueueReceiptEndpointScope.Known(entry.Server))
            yield return ImportReceiptScope.Key(new TorrentInfo { ClientInstanceId = entry.ClientInstance, Hash = entry.SubjectId },
                entry.Server, "radarr", "import-rescue");
    }

    private static bool ConfirmedImportRescue(WorkerHistoryEvent entry, IReadOnlyDictionary<string, ImportRescueReceipt>? receipts)
        => entry.ArrType == "radarr" && entry.SubjectType == "torrent" && entry.ClientInstance.Length > 0 && entry.SubjectId.Length > 0
            && entry.CommandId is > 0 && entry.SubmittedAt is > 0 && entry.TorrentAddedOn is > 0 && !string.IsNullOrEmpty(entry.SubmissionId)
            && receipts != null && RescueReceiptKeys(entry).Select(key => receipts.GetValueOrDefault(key)).OfType<ImportRescueReceipt>()
                .Count(receipt => receipt.Stage == "confirmed" && receipt.SubmissionId == entry.SubmissionId && receipt.CommandId == entry.CommandId
                    && receipt.SubmittedAt == entry.SubmittedAt && receipt.Server == entry.Server && receipt.AddedOn == entry.TorrentAddedOn
                    && receipt.ClientEndpointBinding == entry.ClientEndpointBinding && receipt.Instance == (entry.ReconciliationInstance ?? entry.Instance)) == 1;

    private static (ImportPlanReceipt Plan, ImportPlanFile[] Files)? MatchImportHistoryPlan(WorkerHistoryEvent entry,
        ArrActivityOperation? operation, IReadOnlyList<ImportPlanReceipt>? plans)
    {
        if (entry.CommandId is not > 0 || entry.SubmittedAt is not > 0 || string.IsNullOrEmpty(entry.SubmissionId)
            || entry.TorrentAddedOn is not > 0 || entry.SubjectType != "torrent" || string.IsNullOrEmpty(entry.SubjectId)
            || string.IsNullOrEmpty(entry.ClientInstance)) return null;
        if (operation != null && (operation.DownloadId != entry.SubjectId.ToUpperInvariant()
            || !string.Equals(operation.ClientInstance, entry.ClientInstance, StringComparison.OrdinalIgnoreCase)
            || operation.TorrentAddedOn != entry.TorrentAddedOn || operation.ClientEndpointBinding != entry.ClientEndpointBinding)) return null;
        var matches = (plans ?? []).Where(plan => plan.Server == entry.Server && plan.Type == entry.ArrType
            && plan.Instance == (entry.ReconciliationInstance ?? entry.Instance) && plan.AddedOn == entry.TorrentAddedOn
            && plan.ClientEndpointBinding == entry.ClientEndpointBinding
            && string.Equals(plan.Hash, entry.SubjectId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(plan.Client, entry.ClientInstance, StringComparison.OrdinalIgnoreCase))
            .Select(plan => (Plan: plan, Files: plan.Files.Where(file => file.SubmissionId == entry.SubmissionId).ToArray()))
            .Where(match => match.Files.Length > 0 && match.Files.All(file => file.CommandId == entry.CommandId && file.SubmittedAt == entry.SubmittedAt)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static void UpdateImportHistoryDetails(WorkerHistoryEvent entry, JToken? command, IReadOnlyList<ImportPlanFile> files)
    {
        JObject details;
        try { details = JObject.Parse(entry.Details); }
        catch (Newtonsoft.Json.JsonException) { details = new(); }
        if (command != null)
        {
            details["commandStatus"] = command["status"]?.DeepClone();
            details["commandResult"] = command["result"]?.DeepClone();
            var reason = command["message"]?.Value<string>() ?? command["exception"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(reason))
            {
                var safe = Torrentarr.Core.Services.DiagnosticText.Safe(reason);
                details["failureReason"] = safe[..Math.Min(2000, safe.Length)];
            }
        }
        if (files.Count > 0) details["files"] = JArray.FromObject(files.Take(500));
        entry.Details = details.ToString(Newtonsoft.Json.Formatting.None);
    }

    internal static async Task ReconcileAsync(TorrentarrDbContext db, List<ArrActivityOperation> pending,
        JArray commands, JArray history, DateTimeOffset now, CancellationToken ct = default,
        IReadOnlyList<ImportPlanReceipt>? importPlans = null, ArrInstanceConfig? settings = null, IReadOnlyList<ArrActivityOperation>? knownIncarnations = null,
        IReadOnlyList<KeyValuePair<string, ArrInstanceConfig>>? peers = null, DateTimeOffset? historyObservedAt = null)
    {
        var observedAt = historyObservedAt ?? now;
        var importHashes = pending.Where(operation => operation.Kind == "import").Select(operation => operation.DownloadId.ToUpperInvariant()).Distinct().ToArray();
        var commandIds = pending.Select(operation => operation.CommandId).Distinct().ToArray();
        var instances = pending.Select(operation => operation.Instance).Distinct().ToArray();
        var aliases = settings == null ? [] : await ArrCommandIncarnation.ResolvePeerServerKeysAsync(db, settings, peers, ct);
        var canonicalServer = settings == null ? null : ArrActivityTracking.ServerKey(settings);
        string Namespace(string key, string type) => settings != null && settings.Type == type && aliases.Contains(key) ? canonicalServer! : key;
        var scopes = pending.Select(operation => (operation.Server, operation.Type))
            .Concat(settings == null ? [] : aliases.Select(key => (Server: key, Type: settings.Type))).Distinct().ToArray();
        var servers = scopes.Select(scope => scope.Server).Distinct().ToArray();
        var types = scopes.Select(scope => scope.Type).Distinct().ToArray();
        var previousImports = importHashes.Length == 0 ? [] : await db.ArrActivityOperations
            .Where(operation => operation.Kind == "import" && servers.Contains(operation.Server) && types.Contains(operation.Type)
                && importHashes.Contains(operation.DownloadId.ToUpper())).ToListAsync(ct);
        var confirmedImports = previousImports.Where(operation => operation.Outcome == "completed").ToList();
        // A native history ID belongs to the provider endpoint, not one logical
        // section. The single host collector serializes claims across sections.
        var historyIds = history.OfType<JObject>().Select(row => NativeHistoryId(row["id"]))
            .OfType<int>().Select(id => "history:" + id.ToString(System.Globalization.CultureInfo.InvariantCulture)).Distinct().ToArray();
        var peerClaims = importHashes.Length == 0 || historyIds.Length == 0 ? [] : await db.ArrActivityOperations.AsNoTracking()
            .Where(operation => operation.Kind == "import" && operation.EvidenceId != null
                && servers.Contains(operation.Server) && types.Contains(operation.Type) && historyIds.Contains(operation.EvidenceId))
            .Select(operation => new { operation.Server, operation.Type, operation.EvidenceId }).ToListAsync(ct);
        // Older removed aliases cannot be reverse-mapped from a raw SHA. Do not assign a
        // matching same-hash history event again merely because its old endpoint is unknown.
        var ambiguousHistory = new List<(string Hash, string? EvidenceId)>();
        if (settings != null && importHashes.Length > 0 && historyIds.Length > 0)
        {
            var candidates = await db.ArrActivityOperations.AsNoTracking().Where(operation => operation.Kind == "import"
                && operation.Type == settings.Type && operation.Outcome == "completed" && !aliases.Contains(operation.Server)
                && importHashes.Contains(operation.DownloadId.ToUpper()) && (settings.Type == "readarr"
                    || operation.EvidenceId != null && historyIds.Contains(operation.EvidenceId)))
                .Select(operation => new { operation.Server, operation.DownloadId, operation.EvidenceId }).ToListAsync(ct);
            var unmapped = await ArrCommandIncarnation.UnmappedServerKeysAsync(db, settings.Type,
                candidates.Select(operation => operation.Server).Distinct().ToArray(), ct);
            ambiguousHistory.AddRange(candidates.Where(operation => unmapped.Contains(operation.Server))
                .Select(operation => (operation.DownloadId, operation.EvidenceId)));
        }
        var claimed = peerClaims.Where(claim => scopes.Contains((claim.Server, claim.Type)))
            .Select(claim => (Namespace(claim.Server, claim.Type), claim.Type, claim.EvidenceId)).ToHashSet();
        claimed.UnionWith(previousImports.Where(operation => operation.EvidenceId != null)
            .Select(operation => (Namespace(operation.Server, operation.Type), operation.Type, operation.EvidenceId)));
        // Readarr publishes one event per file/media pair. Keep every selected ID in
        // the durable operation receipt, while retaining the legacy primary EvidenceId.
        var uncertainClaims = new HashSet<(string Server, string Type)>();
        if (historyIds.Length > 0 && pending.Any(operation => operation.Kind == "import" && operation.Type == "readarr"))
        {
            var wanted = historyIds.ToHashSet(StringComparer.Ordinal);
            var claims = db.ArrActivityOperations.AsNoTracking().Where(operation => operation.Type == "readarr"
                && operation.EvidenceIds != null && servers.Contains(operation.Server))
                .Select(operation => new { operation.Server, operation.Type, operation.EvidenceId, operation.EvidenceIds });
            // Stream the bounded retained activity projection; retain only IDs in the current history.
            await foreach (var claim in claims.AsAsyncEnumerable().WithCancellation(ct))
            {
                var key = (Namespace(claim.Server, claim.Type), claim.Type);
                try
                {
                    var ids = JArray.Parse(claim.EvidenceIds!);
                    if (ids.Count == 0 || ids.Any(item => item.Type != JTokenType.String
                        || item.Value<string>() is not { } id || !id.StartsWith("history:", StringComparison.Ordinal)
                        || !int.TryParse(id.AsSpan(8), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) || number <= 0
                        || id != "history:" + number.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        || ids.Values<string>().Distinct(StringComparer.Ordinal).Count() != ids.Count
                        || !ids.Values<string>().Contains(claim.EvidenceId, StringComparer.Ordinal))
                        uncertainClaims.Add(key);
                    else claimed.UnionWith(ids.Select(item => item.Value<string>()).Where(id => id != null && wanted.Contains(id))
                        .Select(id => (key.Item1, key.Item2, id)));
                }
                catch (Newtonsoft.Json.JsonException) { uncertainClaims.Add(key); }
            }
        }
        var siblings = commandIds.Length == 0 ? new List<ArrActivityOperation>() : await db.ArrActivityOperations.AsNoTracking()
            .Where(operation => commandIds.Contains(operation.CommandId) && servers.Contains(operation.Server) && types.Contains(operation.Type)).ToListAsync(ct);
        var known = knownIncarnations ?? await ReadKnownIncarnationsAsync(db, commandIds, instances, settings, ct, scopes, peers);
        var possibleServers = aliases.Concat(known.Where(operation => operation.Type == settings?.Type).Select(operation => operation.Server)).ToHashSet(StringComparer.Ordinal);
        var incarnations = ArrCommandIncarnation.NormalizeKnown(siblings.Concat(pending).Concat(known))
            .ToLookup(operation => (settings?.Type == operation.Type && possibleServers.Contains(operation.Server) ? canonicalServer! : Namespace(operation.Server, operation.Type), operation.Type, operation.CommandId));
        foreach (var operation in pending.OrderBy(o => o.SubmittedAt).ThenBy(o => o.CommandId))
        {
            if (operation.Outcome != "pending") continue;
            var command = commands.FirstOrDefault(c => c["id"]?.Value<int>() == operation.CommandId);
            var group = incarnations[(Namespace(operation.Server, operation.Type), operation.Type, operation.CommandId)].ToArray();
            if (group.Length > 1) operation.ReusedCommandId = true;
            if (!ArrCommandIncarnation.CanObserve(operation, command, group)) continue;
            var state = command?["status"]?.Value<string>()?.ToLowerInvariant();
            if (state is "failed" or "aborted" or "cancelled" or "canceled") { operation.Outcome = "failed"; continue; }
            var result = command?["result"]?.Value<string>()?.ToLowerInvariant();
            if (result is "failed" or "unsuccessful" or "2") { operation.Outcome = "failed"; continue; }
            if (result is "unknown" or "0") continue;
            if (state != "completed" && !(operation.Kind == "import" && command == null)) continue;
            if (operation.Kind == "search" && result is not ("successful" or "1")) continue;
            if (operation.Kind == "import")
            {
                if (confirmedImports.Any(o => o.Instance == operation.Instance && o.Server == operation.Server && o.Type == operation.Type && o.DownloadId == operation.DownloadId
                    && o.ConfirmedAt >= operation.SubmittedAt && string.Equals(o.ClientInstance, operation.ClientInstance, StringComparison.OrdinalIgnoreCase)
                    && o.TorrentAddedOn == operation.TorrentAddedOn && o.ClientEndpointBinding == operation.ClientEndpointBinding))
                { operation.Outcome = "duplicate"; continue; }
                var claimScope = (Namespace(operation.Server, operation.Type), operation.Type);
                if (uncertainClaims.Contains(claimScope)) continue;
                bool Unclaimed(JToken item)
                {
                    var evidenceId = "history:" + item["id"]!.Value<string>();
                    if (claimed.Contains((claimScope.Item1, claimScope.Item2, evidenceId))
                        || settings?.Type == operation.Type && aliases.Contains(operation.Server)
                            && ambiguousHistory.Any(prior => string.Equals(prior.Hash, operation.DownloadId, StringComparison.OrdinalIgnoreCase)
                                && (operation.Type == "readarr" || prior.EvidenceId == evidenceId))) return false;
                    // A legacy Readarr aggregate receipt stored only one event and its
                    // confirmation timestamp could precede later file events. We cannot prove
                    // other same-hash history on that endpoint unclaimed without the old list.
                    return operation.Type != "readarr" || !confirmedImports.Any(prior => prior.Type == "readarr" && prior.EvidenceIds == null
                        && Namespace(prior.Server, prior.Type) == claimScope.Item1
                        && string.Equals(prior.DownloadId, operation.DownloadId, StringComparison.OrdinalIgnoreCase));
                }
                // Readarr publishes per-file history, not a whole-download success event.
                string[]? evidenceIds;
                if (operation.Type == "readarr")
                    evidenceIds = ReadarrCommandEvidence(operation, importPlans, history, Unclaimed, observedAt);
                else
                {
                    var evidence = history.FirstOrDefault(h => PositiveImport(h, operation, observedAt, aggregateLidarr: true) && Unclaimed(h));
                    evidenceIds = evidence == null ? null : ["history:" + evidence["id"]!.Value<string>()];
                }
                if (evidenceIds is not { Length: > 0 }) continue;
                operation.EvidenceId = evidenceIds[0];
                if (operation.Type == "readarr") operation.EvidenceIds = Newtonsoft.Json.JsonConvert.SerializeObject(evidenceIds);
                claimed.UnionWith(evidenceIds.Select(id => (claimScope.Item1, claimScope.Item2, (string?)id)));
            }
            operation.Outcome = "completed";
            operation.ConfirmedAt = (operation.Kind == "import" ? observedAt : now).ToUnixTimeSeconds();
            if (operation.Kind == "import") confirmedImports.Add(operation);
        }
    }

    // Optional activity writes can fail after acceptance. Durable history, decisions and
    // exact accepted receipt projections still fence reused numeric IDs before reconciliation.
    internal static async Task<List<ArrActivityOperation>> ReadKnownIncarnationsAsync(TorrentarrDbContext db,
        int[] ids, string[] instances, ArrInstanceConfig? settings, CancellationToken ct,
        IReadOnlyList<(string Server, string Type)>? sourceScopes = null, IReadOnlyList<KeyValuePair<string, ArrInstanceConfig>>? peers = null)
    {
        var result = new List<ArrActivityOperation>();
        if (!db.Database.IsSqlite() || ids.Length == 0) return result;
        var aliases = settings == null ? [] : await ArrCommandIncarnation.ResolvePeerServerKeysAsync(db, settings, peers, ct);
        var scopes = (sourceScopes ?? []).Concat(settings == null ? [] : aliases
            .Select(key => (Server: key, Type: settings.Type))).Distinct().ToArray();
        var hasScopes = scopes.Length > 0;
        var includeUnmapped = settings != null;
        var servers = scopes.Select(scope => scope.Server).Distinct().ToArray();
        var types = scopes.Select(scope => scope.Type).Distinct().ToArray();
        bool InScope(string instance, string server, string? type) => !string.IsNullOrEmpty(type)
            && (includeUnmapped ? type == settings!.Type : hasScopes ? scopes.Contains((server, type)) : instances.Contains(instance));
        var historyQuery = db.WorkerHistory.AsNoTracking().Where(entry => entry.CommandId != null && ids.Contains(entry.CommandId.Value));
        historyQuery = hasScopes ? historyQuery.Where(entry => (includeUnmapped || servers.Contains(entry.Server)) && entry.ArrType != null && types.Contains(entry.ArrType))
            : historyQuery.Where(entry => instances.Contains(entry.ReconciliationInstance ?? entry.Instance));
        var history = await historyQuery.Select(entry => new
        {
            entry.Id,
            Instance = entry.ReconciliationInstance ?? entry.Instance,
            entry.Server,
            entry.ArrType,
            entry.Type,
            entry.CommandId,
            entry.SubmissionId,
            entry.SubmittedAt,
            entry.CommandName,
            entry.NativeQueuedAt,
            entry.SubjectType,
            entry.SubjectId,
            entry.ClientInstance,
            entry.TorrentAddedOn,
            entry.ClientEndpointBinding
        }).ToListAsync(ct);
        result.AddRange(history.Where(entry => InScope(entry.Instance, entry.Server, entry.ArrType))
            .Select(entry => new ArrActivityOperation
            {
                Instance = entry.Instance,
                Server = entry.Server,
                Type = entry.ArrType!,
                Kind = entry.Type,
                CommandId = entry.CommandId!.Value,
                SubmissionId = !string.IsNullOrWhiteSpace(entry.SubmissionId) ? entry.SubmissionId : ArrCommandIncarnation.LegacyHistoryPrefix + entry.Id,
                SubmittedAt = entry.SubmittedAt ?? 0,
                CommandName = entry.CommandName,
                NativeQueuedAt = entry.NativeQueuedAt,
                DownloadId = entry.SubjectType == "torrent" ? entry.SubjectId : "",
                ClientInstance = entry.ClientInstance,
                TorrentAddedOn = entry.TorrentAddedOn,
                ClientEndpointBinding = entry.ClientEndpointBinding
            }));
        var instanceJson = System.Text.Json.JsonSerializer.Serialize(instances);
        var serverJson = System.Text.Json.JsonSerializer.Serialize(servers);
        var idsJson = System.Text.Json.JsonSerializer.Serialize(ids);
        var decisions = await db.SearchDecisions.FromSqlInterpolated($"""
            SELECT * FROM torrentarr_search_decisions WHERE Key LIKE 'submitted:%' AND CASE WHEN json_valid(Data) THEN
                json_extract(Data,'$.CommandId') IN (SELECT value FROM json_each({idsJson}))
                AND (({hasScopes} AND ({includeUnmapped} OR json_extract(Data,'$.Server') IN (SELECT value FROM json_each({serverJson}))))
                    OR (NOT {hasScopes} AND Instance IN (SELECT value FROM json_each({instanceJson})))) END
            """).AsNoTracking().Select(row => new { row.Instance, row.Key, row.Data }).ToListAsync(ct);
        foreach (var row in decisions)
        {
            SearchDecisionHistory.Decision? decision;
            try { decision = System.Text.Json.JsonSerializer.Deserialize<SearchDecisionHistory.Decision>(row.Data); }
            catch (System.Text.Json.JsonException) { continue; }
            var type = SearchDecisionHistory.SourceType(decision)?.ToLowerInvariant();
            if (decision is not { CommandId: > 0, Outcome: "submitted" } || !InScope(row.Instance, decision.Server, type)) continue;
            var scope = decision.Item?.Scope;
            var name = scope is "MoviesSearch" or "SeriesSearch" or "SeasonSearch" or "EpisodeSearch" or "ArtistSearch" or "AlbumSearch"
                or "AuthorSearch" or "BookSearch" ? scope : null;
            result.Add(new()
            {
                Instance = row.Instance,
                Server = decision.Server,
                Type = type!,
                Kind = "search",
                CommandId = decision.CommandId.Value,
                SubmissionId = !string.IsNullOrWhiteSpace(decision.SubmissionId) ? decision.SubmissionId : ArrCommandIncarnation.LegacyDecisionPrefix + row.Key,
                SubmittedAt = decision.SubmittedAt ?? 0,
                CommandName = name
            });
        }
        // Include old accepted import plans as witnesses, not as proof of completion. The
        // old submitter assigned one second and command ID to all files in one receipt batch.
        var imports = await db.Database.SqlQuery<IncarnationProjection>($"""
            SELECT m.Key AS ReceiptKey, 0 AS Rescue, json_extract(m.Data,'$.Instance') AS Instance,json_extract(m.Data,'$.Server') AS Server,json_extract(m.Data,'$.Type') AS Type,
                   json_extract(f.value,'$.CommandId') AS CommandId,
                   CASE WHEN json_type(f.value,'$.SubmissionId')='text' THEN json_extract(f.value,'$.SubmissionId') END AS SubmissionId,
                   CASE WHEN json_type(f.value,'$.SubmittedAt')='integer' THEN json_extract(f.value,'$.SubmittedAt') END AS SubmittedAt,
                   CASE WHEN json_type(m.Data,'$.Hash')='text' THEN json_extract(m.Data,'$.Hash') END AS DownloadId,
                   CASE WHEN json_type(m.Data,'$.Client')='text' THEN json_extract(m.Data,'$.Client') END AS ClientInstance,
                   CASE WHEN json_type(m.Data,'$.AddedOn')='integer' THEN json_extract(m.Data,'$.AddedOn') END AS TorrentAddedOn,
                   CASE WHEN json_type(m.Data,'$.ClientEndpointBinding')='text' THEN json_extract(m.Data,'$.ClientEndpointBinding') END AS ClientEndpointBinding
            FROM torrentarr_maintenance_state m, json_each(CASE WHEN json_valid(m.Data) THEN m.Data ELSE '[]' END, '$.Files') f
            WHERE m.Key LIKE '%|import-plan' AND CASE WHEN json_valid(m.Data) AND json_valid(f.value) THEN
              (({hasScopes} AND ({includeUnmapped} OR json_extract(m.Data,'$.Server') IN (SELECT value FROM json_each({serverJson}))))
                OR (NOT {hasScopes} AND json_extract(m.Data,'$.Instance') IN (SELECT value FROM json_each({instanceJson}))))
              AND json_type(m.Data,'$.Instance')='text' AND json_type(m.Data,'$.Server')='text' AND json_type(m.Data,'$.Type')='text'
              AND json_type(f.value,'$.CommandId')='integer' AND json_extract(f.value,'$.CommandId') IN (SELECT value FROM json_each({idsJson})) END
            UNION
            SELECT Key, 1, json_extract(Data,'$.Instance'),json_extract(Data,'$.Server'),'radarr',json_extract(Data,'$.CommandId'),
                   CASE WHEN json_type(Data,'$.SubmissionId')='text' THEN json_extract(Data,'$.SubmissionId') END,
                   CASE WHEN json_type(Data,'$.SubmittedAt')='integer' THEN json_extract(Data,'$.SubmittedAt') END, NULL, NULL,
                   CASE WHEN json_type(Data,'$.AddedOn')='integer' THEN json_extract(Data,'$.AddedOn') END,
                   CASE WHEN json_type(Data,'$.ClientEndpointBinding')='text' THEN json_extract(Data,'$.ClientEndpointBinding') END
            FROM torrentarr_maintenance_state WHERE Key LIKE '%|import-rescue' AND CASE WHEN json_valid(Data) THEN
              (({hasScopes} AND ({includeUnmapped} OR json_extract(Data,'$.Server') IN (SELECT value FROM json_each({serverJson}))))
                OR (NOT {hasScopes} AND json_extract(Data,'$.Instance') IN (SELECT value FROM json_each({instanceJson}))))
              AND json_type(Data,'$.Instance')='text' AND json_type(Data,'$.Server')='text'
              AND json_type(Data,'$.CommandId')='integer' AND json_extract(Data,'$.CommandId') IN (SELECT value FROM json_each({idsJson})) END
            """).ToListAsync(ct);
        foreach (var row in imports.Where(row => InScope(row.Instance, row.Server, row.Type)))
        {
            var parts = row.Rescue ? row.ReceiptKey.Split('|', 3) : [];
            result.Add(new()
            {
                Instance = row.Instance,
                Server = row.Server,
                Type = row.Type,
                Kind = "import",
                CommandId = row.CommandId,
                SubmissionId = !string.IsNullOrWhiteSpace(row.SubmissionId) ? row.SubmissionId :
                    (row.Rescue ? ArrCommandIncarnation.LegacyRescuePrefix : ArrCommandIncarnation.LegacyPlanPrefix)
                    + $"{row.ReceiptKey}:{row.CommandId}:{row.SubmittedAt}",
                SubmittedAt = row.SubmittedAt ?? 0,
                CommandName = "ManualImport",
                DownloadId = row.DownloadId ?? (parts.Length == 3 ? parts[1] : ""),
                ClientInstance = row.ClientInstance ?? (parts.Length == 3 ? parts[0] : ""),
                TorrentAddedOn = row.TorrentAddedOn,
                ClientEndpointBinding = row.ClientEndpointBinding
            });
        }
        if (settings != null)
        {
            var activity = await db.ArrActivityOperations.AsNoTracking().Where(operation => operation.Type == settings.Type
                && ids.Contains(operation.CommandId)).ToListAsync(ct);
            result.AddRange(activity);
            var unknownWitnesses = await ArrCommandIncarnation.UnmappedServerKeysAsync(db, settings.Type,
                result.Select(operation => operation.Server).Where(server => !aliases.Contains(server)).Distinct().ToArray(), ct);
            if (instances.Length > 0)
            {
                var endpointPeers = peers ?? [new KeyValuePair<string, ArrInstanceConfig>(instances[0], settings)];
                var receipts = (await RadarrSearchReceipt.AcceptedIncarnationsAsync(db, settings, endpointPeers, aliases, ids, ct))
                    .Concat(await OtherArrSearchReceipt.AcceptedIncarnationsAsync(db, settings, endpointPeers, ids, ct));
                foreach (var receipt in receipts)
                {
                    // A canonical receipt may outlive its logical section. If a surviving exact
                    // accepted witness confirms the same dispatch, preserve its original raw key
                    // rather than fabricating a second invocation under the current raw URL.
                    var match = result.Where(row => (aliases.Contains(row.Server) || unknownWitnesses.Contains(row.Server))
                        && row.Type == receipt.Type && row.Kind == receipt.Kind
                        && string.Equals(row.Instance, receipt.Instance, StringComparison.OrdinalIgnoreCase)
                        && row.CommandId == receipt.CommandId && row.SubmissionId == receipt.SubmissionId
                        && row.SubmittedAt == receipt.SubmittedAt && ArrCommandIncarnation.CompatibleEvidence(row, receipt))
                        .DistinctBy(row => (row.Instance, row.Server)).Take(2).ToArray();
                    if (match is [var prior]) { receipt.Instance = prior.Instance; receipt.Server = prior.Server; }
                    result.Add(receipt);
                }
            }
            var unknown = await ArrCommandIncarnation.UnmappedServerKeysAsync(db, settings.Type,
                result.Select(operation => operation.Server).Where(server => !aliases.Contains(server)).Distinct().ToArray(), ct);
            result.RemoveAll(operation => operation.Type != settings.Type || !aliases.Contains(operation.Server) && !unknown.Contains(operation.Server));
        }
        return result;
    }

    private sealed class IncarnationProjection
    {
        public string ReceiptKey { get; set; } = "";
        public bool Rescue { get; set; }
        public string Instance { get; set; } = "";
        public string Server { get; set; } = "";
        public string Type { get; set; } = "";
        public int CommandId { get; set; }
        public string? SubmissionId { get; set; }
        public long? SubmittedAt { get; set; }
        public string? DownloadId { get; set; }
        public string? ClientInstance { get; set; }
        public long? TorrentAddedOn { get; set; }
        public string? ClientEndpointBinding { get; set; }
    }

    private static ImportPlanFile[] ReadarrCommandFiles(ArrActivityOperation operation, IReadOnlyList<ImportPlanReceipt>? plans)
    {
        if (operation.Type != "readarr") return [];
        var matching = (plans ?? []).Where(plan => plan.State == "confirmed" && plan.Type == operation.Type
            && plan.Server == operation.Server && plan.Instance == operation.Instance
            && plan.Hash.Equals(operation.DownloadId, StringComparison.OrdinalIgnoreCase)
            && plan.Client.Equals(operation.ClientInstance, StringComparison.OrdinalIgnoreCase)
            && plan.AddedOn <= operation.SubmittedAt
            && (ArrCommandIncarnation.Legacy(operation) || plan.AddedOn == operation.TorrentAddedOn
                && plan.ClientEndpointBinding == operation.ClientEndpointBinding)).Take(2).ToArray();
        if (matching.Length != 1) return [];
        var files = matching[0].Files.Where(file => file.CommandId == operation.CommandId
            && (ArrCommandIncarnation.Legacy(operation) ? file.SubmissionId == null : file.SubmissionId == operation.SubmissionId)).ToArray();
        return files.All(file => file.State == "confirmed" && file.MediaIds.Length > 0
            && file.SubmittedAt > 0 && file.SubmittedAt >= matching[0].AddedOn
            && (ArrCommandIncarnation.Legacy(operation) ? file.SubmittedAt <= operation.SubmittedAt && operation.SubmittedAt - file.SubmittedAt <= 60
                : file.SubmittedAt == operation.SubmittedAt)
            && file.HistoryNotBefore <= operation.SubmittedAt) ? files : [];
    }

    private static long ReadarrHistoryFloor(ImportPlanFile file) => Math.Max(file.SubmittedAt, file.HistoryNotBefore);

    private static string[]? ReadarrCommandEvidence(ArrActivityOperation operation, IReadOnlyList<ImportPlanReceipt>? plans,
        JArray history, Func<JToken, bool> unclaimed, DateTimeOffset observedAt)
    {
        var files = ReadarrCommandFiles(operation, plans);
        if (files.Length == 0) return null;
        var selected = new List<string>();
        foreach (var file in files)
        {
            var proof = new ArrActivityOperation { Type = operation.Type, DownloadId = operation.DownloadId, SubmittedAt = ReadarrHistoryFloor(file) };
            foreach (var id in file.MediaIds)
            {
                var match = history.OfType<JObject>().FirstOrDefault(item => ArrImportService.ConfirmsImportFile(item, proof, file, id, observedAt) && unclaimed(item));
                if (match == null) return null;
                selected.Add("history:" + match["id"]!.Value<string>());
            }
        }
        return selected.Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static int ImportHistoryEventType(string type, bool aggregateLidarr = false) =>
        aggregateLidarr && type.Equals("lidarr", StringComparison.OrdinalIgnoreCase) ? 8 : 3;

    internal static int? NativeHistoryId(JToken? value) => value is JValue { Type: JTokenType.Integer, Value: long number }
        && number is > 0 and <= int.MaxValue ? (int)number : null;

    internal static DateTimeOffset? ImportEvidenceTime(JToken? token) => ArrEvidenceJson.ExplicitTime(token);

    internal static bool PositiveImport(JToken history, ArrActivityOperation operation, DateTimeOffset observedAt, bool aggregateLidarr = false)
    {
        aggregateLidarr &= operation.Type == "lidarr";
        if (history is not JObject row || ArrQueuePaging.HasAmbiguousFields(row) || NativeHistoryId(row["id"]) == null
            || string.IsNullOrEmpty(operation.DownloadId) || row["downloadId"] is not JValue { Value: string downloadId }
            || !string.Equals(downloadId, operation.DownloadId, StringComparison.OrdinalIgnoreCase)
            || ImportEvidenceTime(row["date"]) is not { } date || date.ToUnixTimeSeconds() < Math.Max(0, operation.SubmittedAt) || date > observedAt)
            return false;
        var expected = operation.Type switch
        {
            "lidarr" => aggregateLidarr ? "downloadImported" : "trackFileImported",
            "readarr" => "bookFileImported",
            "radarr" or "sonarr" => "downloadFolderImported",
            _ => null
        };
        var numeric = ImportHistoryEventType(operation.Type, aggregateLidarr);
        if (expected == null || !(row["eventType"] is JValue { Value: string name }
                && (string.Equals(name, expected, StringComparison.OrdinalIgnoreCase) || name == numeric.ToString(System.Globalization.CultureInfo.InvariantCulture))
            || row["eventType"] is JValue { Type: JTokenType.Integer, Value: long code } && code == numeric))
            return false;
        if (!aggregateLidarr && (row["data"] is not JObject data || ArrQueuePaging.HasAmbiguousFields(data)
            || data["droppedPath"] is not JValue { Value: string dropped } || string.IsNullOrWhiteSpace(dropped))) return false;
        return operation.Type switch
        {
            "radarr" => NativeHistoryId(row["movieId"]) != null,
            "sonarr" => NativeHistoryId(row["seriesId"]) != null && NativeHistoryId(row["episodeId"]) != null,
            "readarr" => NativeHistoryId(row["authorId"]) != null && NativeHistoryId(row["bookId"]) != null,
            "lidarr" => NativeHistoryId(row["artistId"]) != null && NativeHistoryId(row["albumId"]) != null
                && (aggregateLidarr || NativeHistoryId(row["trackId"]) != null),
            _ => false
        };
    }
}

public sealed record ArrActivityPoint(DateTimeOffset Timestamp, int? QueueDepth, int? SearchesCompleted,
    int? ImportsConfirmed, int QueueSamples, int CompletionSamples, int ExpectedSamples);
public sealed record ArrActivitySeries(string Instance, string Type, List<ArrActivityPoint> Points);
public sealed record ArrActivityHistory(string Range, int BucketMinutes, DateTimeOffset GeneratedAt, List<ArrActivitySeries> Series);

public static class ArrActivityApi
{
    internal const int HourBucketMinutes = 60;
    internal const int WeekMinutes = 7 * 24 * 60;

    public static void MapArrActivity(this IEndpointRouteBuilder app) => app.MapGet("/web/statistics/arr-activity",
        async (string? range, string? worker, TorrentarrConfig config, TorrentarrDbContext db, CancellationToken ct) =>
        {
            using var configuration = config.BeginOperation();
            range ??= "24h";
            if (range is not ("1h" or "24h" or "7d")) return Results.BadRequest(new { error = "range must be 1h, 24h, or 7d" });
            if (!string.IsNullOrEmpty(worker) && !config.ArrInstances.ContainsKey(worker))
                return Results.BadRequest(new { error = "Unknown Arr worker" });
            var canonicalWorker = string.IsNullOrEmpty(worker) ? null : config.ArrInstances.Keys.First(n => n.Equals(worker, StringComparison.OrdinalIgnoreCase));
            return Results.Ok(await QueryAsync(db, config, range, canonicalWorker, DateTimeOffset.UtcNow, ct));
        });

    public static async Task<ArrActivityHistory> QueryAsync(TorrentarrDbContext db, TorrentarrConfig config,
        string range, string? worker, DateTimeOffset now, CancellationToken ct = default)
    {
        var (duration, bucket) = range switch
        {
            "1h" => (60, 1),
            "24h" => (1440, 60),
            "7d" => (WeekMinutes, HourBucketMinutes),
            _ => throw new ArgumentOutOfRangeException(nameof(range))
        };
        var end = now.ToUnixTimeSeconds() / 60 / bucket * bucket;
        var start = end - duration;
        var samples = await db.ArrActivitySamples.AsNoTracking().Where(s => s.Minute >= start && s.Minute < end
            && (worker == null || worker == "" || s.Instance == worker))
            .GroupBy(s => new { s.Instance, s.Server, s.Type, Bucket = s.Minute / bucket * bucket })
            .Select(g => new
            {
                g.Key.Instance,
                g.Key.Server,
                g.Key.Type,
                g.Key.Bucket,
                LastObserved = g.Max(s => s.Minute) * 60,
                QueueDepth = g.Average(s => (double?)s.QueueDepth),
                QueueSamples = g.Count(s => s.QueueDepth != null),
                CompletionSamples = g.Count(s => s.CompletionObserved)
            }).ToListAsync(ct);
        var events = await db.ArrActivityOperations.AsNoTracking().Where(o => o.Outcome == "completed" && o.ConfirmedAt >= start * 60 && o.ConfirmedAt < end * 60
            && (worker == null || worker == "" || o.Instance == worker))
            .GroupBy(o => new { o.Instance, o.Server, o.Type, Bucket = o.ConfirmedAt!.Value / 60 / bucket * bucket })
            .Select(g => new
            {
                g.Key.Instance,
                g.Key.Server,
                g.Key.Type,
                g.Key.Bucket,
                LastObserved = g.Max(o => o.ConfirmedAt!.Value),
                Searches = g.Count(o => o.Kind == "search"),
                Imports = g.Count(o => o.Kind == "import")
            }).ToListAsync(ct);
        // Current configured workers must never inherit earlier endpoints' samples or commands.
        var identities = config.ArrInstances.ToDictionary(a => a.Key, a => (Server: ArrActivityTracking.ServerKey(a.Value), Type: a.Value.Type));
        // Retired worker names retain their last observed source, rather than combining multiple sources.
        var historical = samples.Select(s => (s.Instance, s.Server, s.Type, s.LastObserved))
            .Concat(events.Select(e => (e.Instance, e.Server, e.Type, e.LastObserved)))
            .Where(s => !identities.ContainsKey(s.Instance)).GroupBy(s => s.Instance);
        foreach (var group in historical)
        {
            var latest = group.OrderByDescending(s => s.LastObserved).ThenByDescending(s => s.Server.Length > 0)
                .ThenBy(s => s.Server, StringComparer.Ordinal).ThenBy(s => s.Type, StringComparer.Ordinal).First();
            identities[group.Key] = (latest.Server, latest.Type);
        }
        bool Matches(string name, string server, string type) => identities[name] == (server, type);
        var currentSamples = samples.Where(s => Matches(s.Instance, s.Server, s.Type)).ToList();
        var currentEvents = events.Where(s => Matches(s.Instance, s.Server, s.Type)).ToList();
        var names = config.ArrInstances.Where(a => a.Value.Managed && (string.IsNullOrEmpty(worker) || a.Key == worker))
            .Select(a => a.Key).Union(currentSamples.Select(s => s.Instance)).Union(currentEvents.Select(s => s.Instance)).Order().ToList();
        var sampleLookup = currentSamples.ToLookup(s => (s.Instance, s.Bucket));
        var eventLookup = currentEvents.ToLookup(s => (s.Instance, s.Bucket));
        var series = names.Select(name => new ArrActivitySeries(name, identities[name].Type,
            Enumerable.Range(0, duration / bucket).Select(i =>
            {
                var minute = start + i * bucket;
                var rows = sampleLookup[(name, minute)].ToList();
                var queueSamples = rows.Sum(s => s.QueueSamples);
                var coverage = rows.Sum(s => s.CompletionSamples);
                var completed = eventLookup[(name, minute)].ToList();
                var searches = completed.Sum(e => e.Searches);
                var imports = completed.Sum(e => e.Imports);
                return new ArrActivityPoint(DateTimeOffset.FromUnixTimeSeconds(minute * 60),
                    queueSamples == 0 ? null : (int)Math.Round(rows.Sum(s => (s.QueueDepth ?? 0) * s.QueueSamples) / queueSamples,
                        MidpointRounding.AwayFromZero),
                    coverage == 0 && searches == 0 ? null : searches,
                    coverage == 0 && imports == 0 ? null : imports, queueSamples, coverage, bucket);
            }).ToList())).ToList();
        return new(range, bucket, now, series);
    }
}

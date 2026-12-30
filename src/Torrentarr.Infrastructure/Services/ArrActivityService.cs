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
                await CollectAsync(DateTimeOffset.UtcNow, statuses, ReadAsync, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Arr activity collection unavailable"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal static async Task<JArray> ReadAsync(ArrInstanceConfig settings, string resource, CancellationToken ct)
    {
        using IArrActivityClient client = settings.Type.ToLowerInvariant() switch
        {
            "radarr" => new RadarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
            "sonarr" => new SonarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
            "lidarr" => new LidarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
            "readarr" => new ReadarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
            _ => throw new InvalidOperationException("Unsupported Arr activity type")
        };
        return await client.ReadActivityAsync(resource, ct);
    }

    internal async Task CollectAsync(DateTimeOffset now, IReadOnlyDictionary<string, ProcessStatus> statuses,
        Func<ArrInstanceConfig, string, CancellationToken, Task<JArray>> read, CancellationToken ct = default)
    {
        using var configuration = config.BeginOperation();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await TorrentCommandProcessOwner.RecoverExitedAsync(db, ct);
        try { await TagAssignmentCommands.FlushPendingAsync(db, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { logger.LogWarning(ex, "Unable to persist completed tag command outcomes; retrying on the next activity pass"); }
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
                    await ReconcileAsync(db, eligible, commands, history, now, ct, importPlans);
                    var historyIds = historyPending.Where(e => e.CommandId.HasValue).Select(e => e.CommandId!.Value).Distinct().ToList();
                    var historyOperations = await db.ArrActivityOperations.Where(o => o.Instance == name && o.Server == server
                        && o.Type == settings.Type && historyIds.Contains(o.CommandId)).ToListAsync(ct);
                    ReconcileHistory(historyPending, historyOperations, commands, server, settings.Type, now, importPlans);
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
        HashSet<(int CommandId, long SubmittedAt)>? confirmed = null;
        if (arr.Search.UnsuccessfulSearchRestMinutes > 0)
        {
            var recentCompletion = now.ToUnixTimeSeconds() - SearchItemRest.ConfirmationSeconds - 15 * 60;
            var completed = await db.ArrActivityOperations.AsNoTracking().Where(operation => operation.Instance == instance
                && operation.Server == server && operation.Type == arr.Type && operation.Kind == "search" && operation.Outcome == "completed"
                && operation.ConfirmedAt >= recentCompletion)
                .Select(operation => new { operation.CommandId, operation.SubmittedAt }).ToListAsync(ct);
            confirmed = completed.Select(operation => (operation.CommandId, operation.SubmittedAt)).ToHashSet();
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
                && !(entry.CommandId is int command && confirmed.Contains((command, submitted)))) continue;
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
        await SearchItemRest.ReconcileAsync(db, instance, arr, decisions, history, now, ct, grabs);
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

    internal static Task<int> PruneCommandReceiptsAsync(TorrentarrDbContext db, DateTimeOffset now, CancellationToken ct = default)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM torrentarr_maintenance_state
            WHERE Key IN (
                SELECT Key FROM torrentarr_maintenance_state
                WHERE (Key LIKE '%|state-command' AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END
                    IN ('confirmed', 'superseded', 'rejected', 'not-dispatched')
                    OR Key LIKE '%|tag-command:%' AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END
                    IN ('confirmed', 'rejected', 'not-dispatched'))
                    AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.RecordedAt') END < {now.AddDays(-7).UtcTicks}
                ORDER BY Key LIMIT {HistoryBatchLimit}
            )
            """, ct);

    internal static Task<int> PruneHistoryAsync(TorrentarrDbContext db, int days, DateTimeOffset now, CancellationToken ct = default)
    {
        var cutoff = days >= (now - DateTimeOffset.MinValue).TotalDays ? DateTimeOffset.MinValue : now.AddDays(-Math.Max(1, days));
        return db.WorkerHistory.Where(e => e.Outcome != "submitted" && (e.CompletedAt ?? e.Timestamp) < cutoff)
            .OrderBy(e => e.CompletedAt ?? e.Timestamp).ThenBy(e => e.Id)
            .Take(HistoryBatchLimit).ExecuteDeleteAsync(ct);
    }

    internal static void ReconcileHistory(List<WorkerHistoryEvent> events, List<ArrActivityOperation> operations,
        JArray commands, string server, string arrType, DateTimeOffset now, IReadOnlyList<ImportPlanReceipt>? importPlans = null)
    {
        foreach (var entry in events)
        {
            if (entry.Server != server || !string.Equals(entry.ArrType, arrType, StringComparison.OrdinalIgnoreCase) || entry.Timestamp < now.AddDays(-7)) { entry.Outcome = "unknown"; entry.CompletedAt = now; continue; }
            var command = commands.FirstOrDefault(c => c["id"]?.Value<int>() == entry.CommandId);
            var operation = operations.FirstOrDefault(o => o.CommandId == entry.CommandId && o.Server == entry.Server
                && o.Type == arrType && entry.SubmittedAt != null && Math.Abs(o.SubmittedAt - entry.SubmittedAt.Value) <= 5);
            // Prefer a persisted matching terminal search observation to a reused remote command id.
            if (entry.Type == "search" && operation?.Outcome is "completed" or "failed")
            {
                entry.Outcome = operation.Outcome;
                entry.CompletedAt = now;
                continue;
            }
            if (entry.SubmittedAt is long submitted && operation == null)
            {
                var knownOtherSubmission = operations.Any(o => o.CommandId == entry.CommandId && o.Server == entry.Server && o.Type == arrType);
                if (knownOtherSubmission) continue;
                if (DateTimeOffset.TryParse(command?["queued"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var queued)
                    && Math.Abs(queued.ToUnixTimeSeconds() - submitted) > 60) continue;
            }
            var state = command?["status"]?.Value<string>()?.ToLowerInvariant();
            var result = command?["result"]?.Value<string>()?.ToLowerInvariant();
            if (entry.Type == "import" && importPlans?.FirstOrDefault(plan =>
                    plan.Files.Any(file => file.CommandId == entry.CommandId)) is { } plan)
            {
                var files = plan.Files.Where(file => file.CommandId == entry.CommandId).ToArray();
                if (files.All(file => file.State == "confirmed")) entry.Outcome = plan.State == "confirmed" ? "completed" : "partial";
                else if (files.All(file => file.State != "pending")) entry.Outcome = files.Any(file => file.State == "confirmed") ? "partial" : "failed";
                if (entry.Outcome != "submitted") entry.CompletedAt = now;
                UpdateImportHistoryDetails(entry, command, files);
                continue;
            }
            if (entry.Type == "import" && command?["name"]?.Value<string>() == "ManualImport")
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
        IReadOnlyList<ImportPlanReceipt>? importPlans = null)
    {
        var importInstances = pending.Where(o => o.Kind == "import").Select(o => o.Instance).Distinct().ToList();
        var importServers = pending.Where(o => o.Kind == "import").Select(o => o.Server).Distinct().ToList();
        var importHashes = pending.Where(o => o.Kind == "import").Select(o => o.DownloadId).Distinct().ToList();
        var previousImports = importInstances.Count == 0 ? new List<ArrActivityOperation>() : await db.ArrActivityOperations
            .Where(o => o.Kind == "import" && importInstances.Contains(o.Instance) && importServers.Contains(o.Server) && importHashes.Contains(o.DownloadId)).ToListAsync(ct);
        var claimed = previousImports.Where(o => o.EvidenceId != null).Select(o => (o.Instance, o.Server, o.Type, o.EvidenceId)).ToHashSet();
        var confirmedImports = previousImports.Where(o => o.Outcome == "completed").ToList();
        foreach (var operation in pending.OrderBy(o => o.SubmittedAt).ThenBy(o => o.CommandId))
        {
            if (operation.Outcome != "pending") continue;
            var command = commands.FirstOrDefault(c => c["id"]?.Value<int>() == operation.CommandId);
            if (command?["queued"] is { Type: not JTokenType.Null } queued)
            {
                var queuedAt = EvidenceTimestamp(queued);
                // A reset Arr can reuse numeric command IDs. Contradictory or unreadable
                // queued evidence cannot settle an earlier submission, even on failure.
                if (queuedAt < 0 || operation.SubmittedAt is <= 0 or > 253402300799
                    || Math.Abs(queuedAt - operation.SubmittedAt) > 60) continue;
            }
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
                    && o.ConfirmedAt >= operation.SubmittedAt)) { operation.Outcome = "duplicate"; continue; }
                bool Unclaimed(JToken item) => !claimed.Contains((operation.Instance, operation.Server, operation.Type, "history:" + item["id"]!.Value<string>()));
                // Readarr publishes per-file history, not a whole-download success event.
                var evidence = operation.Type == "readarr"
                    ? ReadarrCommandEvidence(operation, importPlans, history, Unclaimed)
                    : history.FirstOrDefault(h => PositiveImport(h, operation, aggregateLidarr: true) && Unclaimed(h));
                if (evidence == null) continue;
                operation.EvidenceId = "history:" + evidence["id"]!.Value<string>();
                claimed.Add((operation.Instance, operation.Server, operation.Type, operation.EvidenceId));
            }
            operation.Outcome = "completed";
            operation.ConfirmedAt = now.ToUnixTimeSeconds();
            if (operation.Kind == "import") confirmedImports.Add(operation);
        }
    }

    private static ImportPlanFile[] ReadarrCommandFiles(ArrActivityOperation operation, IReadOnlyList<ImportPlanReceipt>? plans)
    {
        if (operation.Type != "readarr") return [];
        var matching = (plans ?? []).Where(plan => plan.State == "confirmed" && plan.Type == operation.Type
            && plan.Server == operation.Server && plan.Instance == operation.Instance
            && plan.Hash.Equals(operation.DownloadId, StringComparison.OrdinalIgnoreCase)
            && plan.Client.Equals(operation.ClientInstance, StringComparison.OrdinalIgnoreCase)
            && plan.AddedOn <= operation.SubmittedAt).Take(2).ToArray();
        if (matching.Length != 1) return [];
        var files = matching[0].Files.Where(file => file.CommandId == operation.CommandId).ToArray();
        return files.All(file => file.State == "confirmed" && file.MediaIds.Length > 0
            && file.SubmittedAt > 0 && file.SubmittedAt >= matching[0].AddedOn
            && file.SubmittedAt <= operation.SubmittedAt && operation.SubmittedAt - file.SubmittedAt <= 60
            && file.HistoryNotBefore <= operation.SubmittedAt) ? files : [];
    }

    private static long ReadarrHistoryFloor(ImportPlanFile file) => Math.Max(file.SubmittedAt, file.HistoryNotBefore);

    private static JToken? ReadarrCommandEvidence(ArrActivityOperation operation, IReadOnlyList<ImportPlanReceipt>? plans,
        JArray history, Func<JToken, bool> unclaimed)
    {
        var files = ReadarrCommandFiles(operation, plans);
        if (files.Length == 0) return null;
        JToken? selected = null;
        foreach (var file in files)
        {
            var proof = new ArrActivityOperation { Type = operation.Type, DownloadId = operation.DownloadId, SubmittedAt = ReadarrHistoryFloor(file) };
            foreach (var id in file.MediaIds)
            {
                var matches = history.OfType<JObject>().Where(item => ArrImportService.ConfirmsImportFile(item, proof, file, id)).ToArray();
                if (matches.Length == 0) return null;
                selected ??= matches.FirstOrDefault(unclaimed);
            }
        }
        return selected;
    }

    internal static int ImportHistoryEventType(string type, bool aggregateLidarr = false) =>
        aggregateLidarr && type.Equals("lidarr", StringComparison.OrdinalIgnoreCase) ? 8 : 3;

    internal static int? NativeHistoryId(JToken? value) => value is JValue { Type: JTokenType.Integer, Value: long number }
        && number is > 0 and <= int.MaxValue ? (int)number : null;

    // Stock history emits an ISO timestamp with an explicit UTC/offset, not an ambiguous local date.
    internal static DateTimeOffset? ImportEvidenceTime(JToken? token) => token switch
    {
        JValue { Value: DateTime date } when date.Kind != DateTimeKind.Unspecified => new DateTimeOffset(date),
        JValue { Value: DateTimeOffset date } => date,
        JValue { Value: string text } when (text.EndsWith('Z') || text.Length > 6 && text[^6] is '+' or '-' && text[^3] == ':')
            && DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date) => date,
        _ => null
    };

    internal static bool PositiveImport(JToken history, ArrActivityOperation operation, bool aggregateLidarr = false)
    {
        aggregateLidarr &= operation.Type == "lidarr";
        if (history is not JObject row || ArrQueuePaging.HasAmbiguousFields(row) || NativeHistoryId(row["id"]) == null
            || string.IsNullOrEmpty(operation.DownloadId) || row["downloadId"] is not JValue { Value: string downloadId }
            || !string.Equals(downloadId, operation.DownloadId, StringComparison.OrdinalIgnoreCase)
            || ImportEvidenceTime(row["date"]) is not { } date || date.ToUnixTimeSeconds() < Math.Max(0, operation.SubmittedAt))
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

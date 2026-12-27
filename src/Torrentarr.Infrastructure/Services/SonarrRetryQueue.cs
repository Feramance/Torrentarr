using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// Keeps the historical Sonarr table/API name while sharing durable replacement handling across Arr types.
public static class SonarrRetryQueue
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static SemaphoreSlim Gate(string instance) => Gates.GetOrAdd(instance, _ => new(1, 1));
    private static OperationalIssueReport Issue(SonarrSearchRetry retry) => new("import.replacement", "automation",
        "Replacement search could not complete", "The replacement request is preserved for retry; completion has not been confirmed.",
        "Check Arr connectivity, command access and Logs. Torrentarr retries the saved request after recovery.",
        ArrInstance: retry.ArrInstance, SubjectType: SubjectType(retry), SubjectId: Subject(retry));

    internal static Task EnqueueVerifiedAsync(TorrentarrDbContext db, string instance, string hash, string actionId,
        string server, string ownerCategory, IReadOnlyList<SearchCandidate> candidates, CancellationToken ct)
    {
        var serialized = JsonSerializer.Serialize(candidates);
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO torrentarr_sonarr_search_retries
                (ArrInstance, DownloadId, ActionId, Server, OwnerCategory, CandidatesJson, BlocklistPending, ConsecutiveFailures)
            VALUES ({instance}, {hash.ToUpperInvariant()}, {actionId}, {server}, {CategoryPathHelper.NormalizeCategory(ownerCategory)}, {serialized}, 0, 0)
            ON CONFLICT(ArrInstance, DownloadId, ActionId) DO NOTHING
            """, ct);
    }

    public static Task<bool> ExecuteAsync(TorrentarrDbContext db, ISearchExecutor executor,
        string instanceName, ILogger logger, CancellationToken ct, ArrInstanceConfig? config = null,
        IOperationalIssueReporter? issues = null)
        => ExecuteAsync(db, executor, instanceName, logger, ct, config, issues, null);

    public static async Task<bool> ExecuteAsync(TorrentarrDbContext db, ISearchExecutor executor,
        string instanceName, ILogger logger, CancellationToken ct, ArrInstanceConfig? config,
        IOperationalIssueReporter? issues, DateTimeOffset? deadline)
        => (await ExecuteWithEvidenceAsync(db, executor, instanceName, logger, ct, config, issues, deadline)).CapacityUnavailable;

    public static async Task<(bool CapacityUnavailable, bool Verified)> ExecuteWithEvidenceAsync(TorrentarrDbContext db,
        ISearchExecutor executor, string instanceName, ILogger logger, CancellationToken ct, ArrInstanceConfig? config,
        IOperationalIssueReporter? issues, DateTimeOffset? deadline)
    {
        var gate = Gate(instanceName);
        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var pending = await db.SonarrSearchRetries.Where(r => r.ArrInstance == instanceName
                    && (r.RetryAfterUnixSeconds == null || r.RetryAfterUnixSeconds <= now))
                .OrderBy(r => r.RetryAfterUnixSeconds ?? long.MaxValue).ThenBy(r => r.DownloadId).ThenBy(r => r.ActionId).ToListAsync(ct);
            logger.LogDebug("Replacement retry queue for {Instance}: pending={Count}; deadline={Deadline:O}", instanceName, pending.Count, deadline);
            foreach (var retry in pending)
            {
                using var retryScope = logger.BeginScope(new Dictionary<string, object> { ["ProcessInstance"] = instanceName, ["Operation"] = "ReplacementRetry", ["TorrentHash"] = retry.DownloadId });
                ct.ThrowIfCancellationRequested();
                if (deadline is { } end && end - DateTimeOffset.UtcNow <= TimeSpan.FromMinutes(1))
                { logger.LogDebug("Replacement retry deferred: less than one minute remains before deadline {Deadline:O}", end); break; }
                await db.Entry(retry).ReloadAsync(ct);
                if (db.Entry(retry).State == EntityState.Detached || retry.RetryAfterUnixSeconds > now) continue;
                string? failure = null;
                var completed = false;
                var stop = false;
                var capacityUnavailable = false;
                var candidateRejected = false;
                if (retry.BlocklistPending)
                {
                    if (issues != null)
                        await issues.ReportAsync(new("import.legacy-blocklist", "automation",
                            "Legacy blocklist needs review", "The saved retry lacks verified torrent-client and queue ownership.",
                            "Review the release in Arr before blocklisting or searching manually.", ArrInstance: instanceName,
                            SubjectType: "torrent", SubjectId: retry.DownloadId), ct);
                    continue;
                }
                if (config == null || string.IsNullOrWhiteSpace(retry.Server) || string.IsNullOrWhiteSpace(retry.OwnerCategory)
                    || retry.Server != ArrActivityTracking.ServerKey(config)
                    || !CategoryPathHelper.CategoryEquals(retry.OwnerCategory, config.Category))
                {
                    if (issues != null) await issues.ReportAsync(ScopeIssue(retry), ct);
                    continue;
                }
                try
                {
                    using var searchHolds = new SonarrSearchHolds.RetryCompletion(Subject(retry));
                    var candidates = JsonSerializer.Deserialize<List<SearchCandidate>>(retry.CandidatesJson)!;
                    var result = await (deadline.HasValue
                        ? executor.ExecuteSearchesAsync(instanceName, candidates, deadline, ct)
                        : executor.ExecuteSearchesAsync(instanceName, candidates, ct));
                    if (result.LoopCompleted)
                        db.SonarrSearchRetries.Remove(retry);
                    else
                        retry.CandidatesJson = JsonSerializer.Serialize((result.RetryCandidates ?? candidates)
                            .Where(c => !result.SearchedIds.Contains(c.ArrId)));
                    await searchHolds.CommitProgressAsync(db, ct);
                    await searchHolds.ReleaseRecordedSonarrHoldsAsync(db, logger);
                    completed = result.LoopCompleted;
                    capacityUnavailable = result.CapacityUnavailable;
                    logger.LogDebug("Replacement retry result: commandsAccepted={Accepted}; itemsSearched={Items}; completed={Completed}; budgetExhausted={BudgetExhausted}; onlyRetryResolutionFailed={ResolutionOnly}",
                        result.SearchesTriggered, result.ItemsSearched, completed, result.BudgetExhausted, result.OnlyRetryResolutionFailed);
                    if (!completed && result.Errors.Count > 0) failure = string.Join("; ", result.Errors);
                    candidateRejected = result.CandidateRejected && !result.CapacityUnavailable && !result.BudgetExhausted;
                    stop = !completed && !result.OnlyRetryResolutionFailed && !candidateRejected;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    // Discard uncommitted search changes before recording the failed attempt.
                    await db.Entry(retry).ReloadAsync(ct);
                    failure = DiagnosticText.Error(ex);
                    stop = true;
                }
                if (completed)
                {
                    if (issues != null)
                    {
                        var issue = Issue(retry);
                        var scopeIssue = ScopeIssue(retry);
                        if (!string.IsNullOrEmpty(retry.ActionId))
                        {
                            await issues.ResolveAsync(issue, ct);
                            await issues.ResolveAsync(scopeIssue with { SubjectType = "torrent" }, ct);
                        }
                        await issues.ResolveAsync(scopeIssue, ct);
                        // Older failures were keyed by torrent, not action. A sibling may still need recovery.
                        if (!await db.SonarrSearchRetries.AnyAsync(row => row.ArrInstance == retry.ArrInstance
                            && row.DownloadId == retry.DownloadId, ct))
                            await issues.ResolveAsync(issue with { SubjectType = "torrent", SubjectId = retry.DownloadId }, ct);
                    }
                }
                else
                {
                    retry.ConsecutiveFailures = failure == null ? 0 : Math.Min(retry.ConsecutiveFailures, int.MaxValue - 1) + 1;
                    retry.RetryAfterUnixSeconds = candidateRejected
                        ? DateTimeOffset.UtcNow.AddMinutes(Math.Min(60, Math.Max(1, retry.ConsecutiveFailures) * 5L)).ToUnixTimeSeconds()
                        : null;
                    await db.SaveChangesAsync(ct);
                    if (failure != null)
                    {
                        var evidence = $"Phase=search; hash={retry.DownloadId}; category={config?.Category ?? "unavailable"}; failed attempts={retry.ConsecutiveFailures}; {failure}";
                        logger.LogWarning("Replacement search for {Instance} retained for retry: {Evidence}", instanceName, evidence);
                        if (issues != null && retry.ConsecutiveFailures >= 3)
                            await issues.ReportAsync(Issue(retry).WithEvidence(evidence), ct);
                    }
                }
                // Capacity limits retain work without creating an operational issue.
                if (capacityUnavailable) return (true, false);
                if (stop) break;
            }
            // The due list excludes held or delayed rows; capacity alone cannot establish recovery.
            return (false, !await db.SonarrSearchRetries.AnyAsync(row => row.ArrInstance == instanceName, ct));
        }
        finally { gate.Release(); }
    }

    private static OperationalIssueReport ScopeIssue(SonarrSearchRetry retry) => new("import.replacement-scope", "automation",
        "Replacement search needs Arr ownership verification",
        "The saved replacement is held because its original Arr endpoint or category could not be verified.",
        "Restore the original endpoint and category. For a retry without verified scope, review the release and search manually.",
        ArrInstance: retry.ArrInstance, SubjectType: SubjectType(retry),
        SubjectId: Subject(retry));

    private static string SubjectType(SonarrSearchRetry retry) =>
        string.IsNullOrEmpty(retry.ActionId) ? "torrent" : "replacement-action";

    private static string Subject(SonarrSearchRetry retry) =>
        string.IsNullOrEmpty(retry.ActionId) ? retry.DownloadId : $"{retry.DownloadId}/{retry.ActionId}";
}

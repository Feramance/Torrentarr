using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Services;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Logging;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Endpoints;

public static class OperationalIssueEndpoints
{

    private static (string Code, string Arr, string Client, string SubjectType, string SubjectId) IssueKey(OperationalIssueReport report)
        => (report.Code, report.ArrInstance.ToUpperInvariant(), report.ClientInstance.ToUpperInvariant(), report.SubjectType, OperationalIssueReporter.SubjectKey(report.SubjectType, report.ClientInstance, report.SubjectId));

    private static IReadOnlyList<PendingOperationalIssue> Pending(IOperationalIssueReporter reporter, IServiceProvider services)
    {
        var config = services.GetRequiredService<TorrentarrConfig>();
        return reporter.Pending.Concat(services.GetService<WorkerProcessSupervisor>()?.GetPendingIssues() ?? [])
            .Select(p => p with { Report = OperationalIssueReporter.CanonicalReport(config, p.Report) })
            .GroupBy(p => IssueKey(p.Report)).Select(group =>
            {
                var failure = group.Where(p => !p.Resolved).MaxBy(p => p.ObservedAt);
                // A verification completed later cannot clear a failure observed after its check began.
                var recovery = group.Where(p => p.Resolved && (failure == null || failure.ObservedAt <= p.ObservedAt
                    && (p.VerificationStartedAt == null || failure.ObservedAt < p.VerificationStartedAt)))
                    .MaxBy(p => (p.VerificationStartedAt is { } started && started <= p.ObservedAt ? started : p.ObservedAt,
                        p.VerificationStartedAt == null || p.VerificationStartedAt > p.ObservedAt));
                return recovery ?? failure!;
            }).ToList();
    }

    private static async Task<IReadOnlyList<PendingOperationalIssue>> WithRecoveryAliasesAsync(TorrentarrDbContext db,
        IReadOnlyList<PendingOperationalIssue> updates, IServiceProvider services, CancellationToken ct)
    {
        var recoveries = updates.Where(p => p.Resolved && !OperationalIssueReporter.IsClientSubject(p.Report)).ToArray();
        if (recoveries.Length == 0) return updates;
        var aliases = await OperationalIssueReporter.HistoricalClientAliasesAsync(db,
            services.GetRequiredService<TorrentarrConfig>(), recoveries.Select(p => p.Report), ct);
        return updates.Concat(recoveries.SelectMany(p => aliases[p.Report.ClientInstance]
            .Where(name => name != p.Report.ClientInstance).Select(name => p with { Report = p.Report with { ClientInstance = name } }))).ToArray();
    }

    // Persisted group keys use SQLite NOCASE, not Unicode case folding. Retain separately stored historical aliases.
    private static string StoredCaseKey(string name) => string.Concat(name.Select(c => c is >= 'a' and <= 'z' ? char.ToUpperInvariant(c) : c));

    private static DateTime VisibilityCutoff(IServiceProvider services)
        => (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().UtcDateTime - OperationalIssue.VisibilityGracePeriod;

    private static bool IsVisible(PendingOperationalIssue issue, DateTime cutoff)
        => !issue.Resolved && (issue.FirstObserved ?? issue.ObservedAt) <= cutoff
            && issue.Report.Code is not ("thumbnail.fetch" or "config.migration");

    private static IQueryable<long> PendingIssueIds(TorrentarrDbContext db, IReadOnlyList<PendingOperationalIssue> pending)
    {
        // Use the provider's full-precision SQLite DateTime text format, not a millisecond date conversion.
        static string SqliteTime(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", System.Globalization.CultureInfo.InvariantCulture);
        ClientIdentityQuery.Prepare(db);
        var json = System.Text.Json.JsonSerializer.Serialize(pending.Select(p => new
        {
            code = p.Report.Code,
            arr = p.Report.ArrInstance,
            client = p.Report.ClientInstance,
            type = p.Report.SubjectType,
            id = p.Report.SubjectId,
            resolved = p.Resolved,
            selfRecovery = p.Resolved && OperationalIssueReporter.IsClientSubject(p.Report),
            through = SqliteTime(p.ObservedAt),
            verified = p.VerificationStartedAt is { } started ? SqliteTime(started) : null
        }));
        // Match the exact persisted identity and retain both timestamp guards for pending recoveries.
        return db.OperationalIssues.FromSqlInterpolated($"""
            SELECT issue.* FROM json_each({json}) pending
            JOIN torrentarr_operational_issues issue ON issue.Code = json_extract(pending.value, '$.code')
                AND issue.ArrInstance = json_extract(pending.value, '$.arr') COLLATE NOCASE
                AND issue.SubjectType = json_extract(pending.value, '$.type')
                AND ((json_extract(pending.value, '$.selfRecovery') = 1
                    AND torrentarr_client_id_equals(issue.ClientInstance, json_extract(pending.value, '$.client'))
                    AND torrentarr_client_id_equals(issue.SubjectId, json_extract(pending.value, '$.id')))
                    OR (json_extract(pending.value, '$.selfRecovery') = 0
                        AND issue.ClientInstance = json_extract(pending.value, '$.client') COLLATE NOCASE
                        AND issue.SubjectId = json_extract(pending.value, '$.id')))
            WHERE issue.ResolvedAt IS NULL AND (json_extract(pending.value, '$.resolved') = 0
                OR (issue.LastObserved <= json_extract(pending.value, '$.through')
                    AND (json_extract(pending.value, '$.verified') IS NULL OR issue.LastObserved < json_extract(pending.value, '$.verified'))))
            """).Select(i => i.Id);
    }

    private static IQueryable<OperationalIssue> VisibleOpen(TorrentarrDbContext db,
        DateTime cutoff, IReadOnlyList<PendingOperationalIssue> pending)
    {
        var query = db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null && i.FirstObserved <= cutoff
            && i.Code != "thumbnail.fetch" && i.Code != "config.migration");
        return WithoutPending(db, query, pending.Where(p => p.Resolved).ToArray());
    }

    private static IQueryable<OperationalIssue> VisibleActive(TorrentarrDbContext db,
        DateTime cutoff, IReadOnlyList<PendingOperationalIssue> pending)
        => VisibleOpen(db, cutoff, pending).Where(i => i.DismissedAt == null || i.Severity != "warning");

    private static IQueryable<OperationalIssue> Dismissed(TorrentarrDbContext db,
        DateTime cutoff, IReadOnlyList<PendingOperationalIssue> pending)
        => VisibleOpen(db, cutoff, pending).Where(i => i.DismissedAt != null && i.Severity == "warning");

    private static async Task<List<PendingOperationalIssue>> VisiblePendingAsync(TorrentarrDbContext db,
        IReadOnlyList<PendingOperationalIssue> updates, DateTime cutoff, CancellationToken ct)
    {
        var candidates = updates.Where(p => !p.Resolved && p.Report.Code is not ("thumbnail.fetch" or "config.migration")).ToArray();
        if (candidates.Length == 0) return [];
        var codes = candidates.Select(p => p.Report.Code).Distinct().ToArray();
        var subjects = candidates.Select(p => p.Report.SubjectId).Distinct().ToArray();
        var selfSubjects = candidates.Any(p => OperationalIssueReporter.IsClientSubject(p.Report));
        var persisted = await db.OperationalIssues.AsNoTracking().Where(i => codes.Contains(i.Code) && (subjects.Contains(i.SubjectId) || selfSubjects && i.SubjectType == "client"))
            .Select(i => new { i.Code, i.ArrInstance, i.ClientInstance, i.SubjectType, i.SubjectId, i.Severity, i.FirstObserved, i.LastObserved, i.ResolvedAt, i.DismissedAt })
            .ToListAsync(ct);
        var byKey = persisted.ToLookup(i => (i.Code, i.ArrInstance.ToUpperInvariant(), i.ClientInstance.ToUpperInvariant(), i.SubjectType, OperationalIssueReporter.SubjectKey(i.SubjectType, i.ClientInstance, i.SubjectId)));
        var visible = new List<PendingOperationalIssue>();
        foreach (var candidate in candidates)
        {
            var update = candidate;
            // Older databases may already have Unicode-case aliases. Prefer the actual stored spelling without merging history.
            var saved = byKey[IssueKey(update.Report)]
                .OrderBy(i => OperationalIssueReporter.IsClientSubject(update.Report) && i.ResolvedAt.HasValue)
                .ThenByDescending(i => i.ArrInstance == update.Report.ArrInstance && i.ClientInstance == update.Report.ClientInstance && i.SubjectId == update.Report.SubjectId)
                .ThenByDescending(i => i.LastObserved).FirstOrDefault();
            if (saved != null)
            {
                if (saved.LastObserved > update.ObservedAt
                    || saved.ResolvedAt == null && saved.LastObserved == update.ObservedAt
                        && (saved.Severity == "error" || saved.Severity == update.Report.Severity)) continue;
                if (saved.ResolvedAt == null)
                {
                    if (saved.DismissedAt != null && update.Report.Severity == "warning") continue;
                    if (saved.FirstObserved < (update.FirstObserved ?? update.ObservedAt)) update = update with { FirstObserved = saved.FirstObserved };
                }
                update = update with { Report = update.Report with { ArrInstance = saved.ArrInstance, ClientInstance = saved.ClientInstance, SubjectId = saved.SubjectId } };
            }
            if (IsVisible(update, cutoff)) visible.Add(update);
        }
        return visible;
    }

    private static IQueryable<OperationalIssue> WithoutPending(TorrentarrDbContext db, IQueryable<OperationalIssue> query,
        IReadOnlyList<PendingOperationalIssue> pending)
    {
        if (pending.Count == 0) return query;
        var hidden = PendingIssueIds(db, pending);
        return query.Where(i => !hidden.Contains(i.Id));
    }

    private sealed record IssueDismissalRequest(bool? Dismissed, string? Category, string? Severity, string? Instance, string? Q);

    private static IQueryable<OperationalIssue> ApplyFilters(TorrentarrDbContext db, IQueryable<OperationalIssue> query,
        string? category, string? severity, string? instance, string? q)
    {
        if (category != null) query = query.Where(i => i.Category == category);
        if (severity != null) query = query.Where(i => i.Severity == severity);
        if (!string.IsNullOrWhiteSpace(instance))
        {
            ClientIdentityQuery.Prepare(db);
            query = query.Where(i => ClientIdentityQuery.Matches(i.ArrInstance, instance) || ClientIdentityQuery.Matches(i.ClientInstance, instance));
        }
        if (!string.IsNullOrWhiteSpace(q))
            query = query.Where(i => i.Title.Contains(q) || i.Impact.Contains(q) || i.SubjectId.Contains(q)
                || (i.EvidenceJson != null && i.EvidenceJson.Contains(q)));
        return query;
    }

    private static bool MatchesFilters(OperationalIssueReport report, string? category, string? severity, string? instance, string? q) =>
        (category == null || report.Category == category) && (severity == null || report.Severity == severity)
        && (string.IsNullOrWhiteSpace(instance) || report.ArrInstance.Equals(instance, StringComparison.OrdinalIgnoreCase) || report.ClientInstance.Equals(instance, StringComparison.OrdinalIgnoreCase))
        && (string.IsNullOrWhiteSpace(q) || report.Title.Contains(q, StringComparison.Ordinal)
            || report.Impact.Contains(q, StringComparison.Ordinal) || report.SubjectId.Contains(q, StringComparison.Ordinal)
            || report.Evidence != null && System.Text.Json.JsonSerializer.Serialize(report.Evidence).Contains(q, StringComparison.Ordinal));

    private static async Task DescribeSubjectsAsync(List<OperationalIssue> items, IServiceProvider services, CancellationToken ct)
    {
        var automation = services.GetService<TorrentAutomationService>();
        var nativeSubjects = services.GetService<NativeIssueSubjectLookup>();
        var db = services.GetRequiredService<TorrentarrDbContext>();
        var config = services.GetRequiredService<TorrentarrConfig>();
        using var configSnapshot = config.BeginOperation();
        var monitor = services.GetService<OperationalIssueMonitor>();
        if (monitor != null)
        {
            var workers = items.Any(i => i.ResolvedAt == null && i.Code is "worker.search" or "worker.torrent")
                && services.GetService<IProcessOrchestrator>() is { } supervisor
                ? await supervisor.GetProcessStatusAsync() : null;
            var observedAt = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            var previewProgress = monitor.PreviewProgress(db, items);
            foreach (var item in items)
                item.RepairProgress = monitor.RepairProgress(item, workers?.GetValueOrDefault(item.ArrInstance), observedAt, previewProgress);
            automation?.DescribeHealthyRecoveryProgress(db, items, observedAt, ct);
        }
        await SearchRecoveryEvidence.DescribeProgressAsync(db, config, items, ct);
        foreach (var item in items)
        {
            item.ConfiguredClientInstance = ConfigReferencePresentation.CanonicalId(config.TorrentClients.Keys, item.ClientInstance);
            item.ConfiguredArrInstance = ConfigReferencePresentation.CanonicalId(config.ArrInstances.Keys, item.ArrInstance);
            if (item.Code.StartsWith("torrent.removal.", StringComparison.Ordinal) || item.Code == "torrent.file-filter.inspection")
            {
                var arr = item.ConfiguredArrInstance;
                // qBit-only processing runs in the Host. Historical category-only keys do not
                // identify a worker reliably, so use the aggregate instead of inventing a stream.
                item.RelatedLogStream = arr != null ? "worker-" + ServiceLogSink.SafeName(arr)
                    : item.ArrInstance.Length == 0 ? "torrentarr" : "all";
            }
            else if (item.ArrInstance.Length > 0)
                item.RelatedLogStream = "worker-" + ServiceLogSink.SafeName(item.ConfiguredArrInstance ?? item.ArrInstance);
        }
        var torrents = items.Where(i => i.SubjectType == "torrent").ToArray();
        var hashes = torrents.Where(i => i.ClientInstance.Length == 0 && i.ArrInstance.Length > 0)
            .Select(i => i.SubjectId.ToUpperInvariant()).Distinct().ToArray();
        var matches = hashes.Length == 0 ? [] : await db.TorrentLibrary.AsNoTracking()
            .Where(t => hashes.Contains(t.Hash.ToUpper()))
            .Select(t => new { Hash = t.Hash.ToUpper(), Arr = t.ArrInstance, t.QbitInstance }).ToListAsync(ct);
        // SQLite UPPER only folds ASCII; normalize the Arr identity alongside the issue in .NET.
        var associations = matches.Select(t => (t.Hash, Arr: t.Arr.ToUpperInvariant(), t.QbitInstance)).Distinct()
            .ToLookup(t => (t.Hash, t.Arr), t => t.QbitInstance);
        // Bound native display work to this response; unavailable clients fall back
        // to the issue's identity, never an old native display inventory.
        using var subjectBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        subjectBudget.CancelAfter(TimeSpan.FromSeconds(3));
        var subjects = new Dictionary<(string Client, string Hash), TorrentSubjectDisplay?>();
        foreach (var item in torrents)
        {
            ct.ThrowIfCancellationRequested();
            var client = item.ClientInstance;
            if (client.Length == 0 && item.ArrInstance.Length > 0)
            {
                var candidates = associations[(item.SubjectId.ToUpperInvariant(), item.ArrInstance.ToUpperInvariant())].Take(2).ToArray();
                if (candidates.Length == 1) client = candidates[0];
            }
            if (client.Length > 0)
            {
                var observed = item.EvidenceForDisplay?.TorrentSubject;
                if (observed?.Matches(client, item.SubjectId) != true) observed = null;
                // Evidence recorded with the incident is history, not a cached
                // native inventory. Show it when the exact current source is unavailable.
                var name = observed?.Name;
                var category = observed?.Category;
                if (!item.ResolvedAt.HasValue && nativeSubjects != null
                    && observed?.NativeAddedOn is > 0 && observed.NativeEndpointBinding != null)
                {
                    var key = (client.ToUpperInvariant(), item.SubjectId.ToUpperInvariant());
                    if (!subjects.TryGetValue(key, out var lookup) && subjects.Count < 32 && !subjectBudget.IsCancellationRequested)
                        subjects[key] = lookup = await nativeSubjects.GetAsync(client, item.SubjectId, subjectBudget.Token);
                    if (lookup != null && NativeIssueSubjectLookup.MatchesIssue(lookup, item, observed))
                    {
                        name = lookup.Name;
                        category = lookup.Category;
                    }
                }
                item.SubjectName = name == null ? null : DiagnosticText.Safe(name);
                item.SubjectCategory = category == null ? null : DiagnosticText.Safe(category);
            }
            if (item.SubjectCategory == null && config.ArrInstances.TryGetValue(item.ArrInstance, out var arr))
                item.SubjectCategory = DiagnosticText.Safe(arr.Category);
        }
    }

    public static void MapOperationalIssueEndpoints(this WebApplication app, string prefix)
    {
        app.MapPut(prefix + "/issues/{id:long}/dismissal", async (long id, IssueDismissalRequest request,
            TorrentarrDbContext db, IOperationalIssueReporter reporter, IServiceProvider services, CancellationToken ct) =>
        {
            if (request.Dismissed is not { } dismiss || request.Category is not (null or "automation" or "system")
                || request.Severity is not (null or "warning" or "error")) return Results.BadRequest();
            var updates = await WithRecoveryAliasesAsync(db, Pending(reporter, services), services, ct);
            var cutoff = VisibilityCutoff(services);
            var pending = await VisiblePendingAsync(db, updates, cutoff, ct);
            var open = ApplyFilters(db, WithoutPending(db, VisibleOpen(db, cutoff, updates), pending),
                request.Category, request.Severity, request.Instance, request.Q);
            var anchor = await open.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
            if (anchor == null) return Results.NotFound();
            DateTime? at = dismiss ? (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().UtcDateTime : null;
            await open.Where(i => i.Category == anchor.Category && i.Code == anchor.Code
                && i.ArrInstance == anchor.ArrInstance && i.ClientInstance == anchor.ClientInstance
                && i.Severity == "warning" && (dismiss ? i.DismissedAt == null : i.DismissedAt != null))
                .ExecuteUpdateAsync(setters => setters.SetProperty(i => i.DismissedAt, at), ct);
            return Results.NoContent();
        });
        app.MapGet(prefix + "/issues/summary", async (TorrentarrDbContext db, IOperationalIssueReporter reporter, IServiceProvider services, CancellationToken ct) =>
        {
            var updates = Pending(reporter, services);
            var cutoff = VisibilityCutoff(services);
            var pending = updates.Where(p => IsVisible(p, cutoff)).ToList();
            try
            {
                updates = await WithRecoveryAliasesAsync(db, updates, services, ct);
                var visiblePending = await VisiblePendingAsync(db, updates, cutoff, ct);
                var savedCounts = await WithoutPending(db, VisibleActive(db, cutoff, updates), visiblePending)
                    .GroupBy(i => new { i.Category, i.ArrInstance, i.ClientInstance, i.Code })
                    .Select(g => new { g.Key.Category, severity = g.Any(i => i.Severity == "error") ? "error" : "warning", g.Key.ArrInstance, g.Key.ClientInstance, g.Key.Code, affected = g.Count() }).ToListAsync(ct);
                var counts = savedCounts.Concat(visiblePending.Select(p => new
                {
                    p.Report.Category,
                    severity = p.Report.Severity,
                    p.Report.ArrInstance,
                    p.Report.ClientInstance,
                    p.Report.Code,
                    affected = 1
                }))
                    .GroupBy(i => (i.Category, Arr: StoredCaseKey(i.ArrInstance), Client: StoredCaseKey(i.ClientInstance), i.Code))
                    .Select(g => new
                    {
                        g.Key.Category,
                        severity = g.Any(i => i.severity == "error") ? "error" : "warning",
                        g.First().ArrInstance,
                        g.First().ClientInstance,
                        g.Key.Code,
                        affected = g.Sum(i => i.affected)
                    }).ToList();
                var savedInstances = await db.OperationalIssues.AsNoTracking().Select(i => i.ArrInstance)
                    .Concat(db.OperationalIssues.AsNoTracking().Select(i => i.ClientInstance)).Where(i => i != "").Distinct().ToListAsync(ct);
                var instances = savedInstances.Concat(visiblePending.SelectMany(p => new[] { p.Report.ArrInstance, p.Report.ClientInstance }))
                    .Where(i => i.Length > 0).DistinctBy(StoredCaseKey).OrderBy(i => i).ToList();
                return Results.Ok(new { available = true, activeGroups = counts.Count, counts, instances, pending = visiblePending });
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                var instances = pending.SelectMany(p => new[] { p.Report.ArrInstance, p.Report.ClientInstance })
                    .Where(i => i.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(i => i).ToList();
                return Results.Ok(new { available = false, activeGroups = (int?)null, counts = Array.Empty<object>(), instances, pending });
            }
        });
        app.MapGet(prefix + "/issues", async (TorrentarrDbContext db, IOperationalIssueReporter reporter, IServiceProvider services,
            string? category, string? state, string? severity, string? instance, string? q, int? page, int? page_size, CancellationToken ct) =>
        {
            if (category is not (null or "automation" or "system") || state is not (null or "active" or "resolved" or "dismissed") || severity is not (null or "warning" or "error"))
                return Results.BadRequest(new { error = "Invalid issue filter." });
            var updates = Pending(reporter, services);
            var cutoff = VisibilityCutoff(services);
            var pending = state is null or "active" ? updates.Where(p => IsVisible(p, cutoff)
                && MatchesFilters(p.Report, category, severity, instance, q)).ToList() : [];
            var currentPage = Math.Max(0, page ?? 0);
            var pageSize = Math.Clamp(page_size ?? 50, 1, 100);
            try
            {
                var issues = db.OperationalIssues.AsNoTracking();
                updates = await WithRecoveryAliasesAsync(db, updates, services, ct);
                var visiblePending = await VisiblePendingAsync(db, updates, cutoff, ct);
                var query = state switch
                {
                    "resolved" => issues.Where(i => i.ResolvedAt != null),
                    "dismissed" => WithoutPending(db, Dismissed(db, cutoff, updates), visiblePending),
                    _ => WithoutPending(db, VisibleActive(db, cutoff, updates), visiblePending)
                };
                query = ApplyFilters(db, query, category, severity, instance, q);
                var resolved = ApplyFilters(db, issues.Where(i => i.ResolvedAt != null), category, severity, instance, q);
                var grouped = query.GroupBy(i => new { i.Code, i.Category, i.ArrInstance, i.ClientInstance })
                    .Select(g => new
                    {
                        id = g.Min(i => i.Id),
                        g.Key.Code,
                        g.Key.Category,
                        g.Key.ArrInstance,
                        g.Key.ClientInstance,
                        severity = g.Any(i => i.Severity == "error") ? "error" : "warning",
                        hasWarnings = g.Any(i => i.Severity == "warning"),
                        title = g.Max(i => i.Title),
                        impact = g.Max(i => i.Impact),
                        remediation = g.Max(i => i.Remediation),
                        target = g.Max(i => i.Target),
                        firstObserved = g.Min(i => i.FirstObserved),
                        lastObserved = g.Max(i => i.LastObserved),
                        resolvedAt = g.Max(i => i.ResolvedAt),
                        affected = g.Count(),
                        occurrences = g.Sum(i => i.Occurrences),
                        hasResolvedItems = state != "resolved" && resolved.Any(i => i.Category == g.Key.Category
                            && i.Code == g.Key.Code && i.ArrInstance == g.Key.ArrInstance && i.ClientInstance == g.Key.ClientInstance),
                        examples = g.OrderByDescending(i => i.LastObserved).ThenBy(i => i.Id).Take(5).ToList()
                    });
                var total = await grouped.CountAsync(ct);
                var groups = await grouped.OrderBy(g => g.severity == "error" ? 0 : 1).ThenByDescending(g => g.lastObserved)
                    .Skip(Pagination.Offset(currentPage, pageSize)).Take(pageSize).ToListAsync(ct);
                var items = new List<object>();
                var currentConfig = services.GetRequiredService<TorrentarrConfig>();
                using var configSnapshot = currentConfig.BeginOperation();
                var subjects = new List<OperationalIssue>();
                foreach (var group in groups)
                {
                    var examples = group.examples;
                    subjects.AddRange(examples);
                    items.Add(new
                    {
                        group.id,
                        group.Code,
                        group.Category,
                        group.ArrInstance,
                        group.ClientInstance,
                        configuredClientInstance = ConfigReferencePresentation.CanonicalId(currentConfig.TorrentClients.Keys, group.ClientInstance),
                        configuredArrInstance = ConfigReferencePresentation.CanonicalId(currentConfig.ArrInstances.Keys, group.ArrInstance),
                        group.severity,
                        group.hasWarnings,
                        group.title,
                        impact = group.affected == 1 ? group.impact : $"{group.affected} affected subjects. Expand each subject below for its own failure evidence.",
                        remediation = group.affected == 1 ? group.remediation : "Follow the specific remediation shown for each affected subject.",
                        group.target,
                        group.firstObserved,
                        group.lastObserved,
                        group.resolvedAt,
                        group.affected,
                        group.occurrences,
                        group.hasResolvedItems,
                        examples
                    });
                }
                await DescribeSubjectsAsync(subjects, services, ct);
                return Results.Ok(new
                {
                    available = true,
                    items,
                    total,
                    page = currentPage,
                    pageSize,
                    pending = state is null or "active"
                    ? visiblePending.Where(p => MatchesFilters(p.Report, category, severity, instance, q)).ToList() : []
                });
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return Results.Ok(new { available = false, items = Array.Empty<object>(), total = (int?)null, page = currentPage, pageSize, pending }); }
        });
        app.MapGet(prefix + "/issues/{id:long}", async (long id, TorrentarrDbContext db, IOperationalIssueReporter reporter, IServiceProvider services,
            int? page, int? page_size, string? state, string? category, string? severity, string? instance, string? q, CancellationToken ct) =>
        {
            if (state is not (null or "active" or "resolved" or "dismissed") || category is not (null or "automation" or "system")
                || severity is not (null or "warning" or "error"))
                return Results.BadRequest(new { error = "Invalid issue filter." });
            try
            {
                var cutoff = VisibilityCutoff(services);
                var updates = await WithRecoveryAliasesAsync(db, Pending(reporter, services), services, ct);
                var issues = db.OperationalIssues.AsNoTracking();
                var pending = await VisiblePendingAsync(db, updates, cutoff, ct);
                var active = WithoutPending(db, VisibleActive(db, cutoff, updates), pending);
                var dismissed = WithoutPending(db, Dismissed(db, cutoff, updates), pending);
                var visible = issues.Where(i => i.ResolvedAt != null).Union(active);
                var issue = await visible.Union(dismissed).SingleOrDefaultAsync(i => i.Id == id, ct);
                if (issue == null) return Results.NotFound();
                var query = (state switch
                {
                    "active" => active,
                    "resolved" => issues.Where(i => i.ResolvedAt != null),
                    "dismissed" => dismissed,
                    _ => visible
                }).Where(i => i.Category == issue.Category && i.Code == issue.Code && i.ArrInstance == issue.ArrInstance && i.ClientInstance == issue.ClientInstance);
                query = ApplyFilters(db, query, category, severity, instance, q);
                var current = Math.Max(0, page ?? 0); var size = Math.Clamp(page_size ?? 50, 1, 100);
                var items = await query.OrderBy(i => i.ResolvedAt != null).ThenByDescending(i => i.LastObserved).ThenBy(i => i.Id).Skip(Pagination.Offset(current, size)).Take(size).ToListAsync(ct);
                await DescribeSubjectsAsync(items, services, ct);
                var ids = items.Select(i => i.Id).ToArray();
                if (ids.Length > 0)
                {
                    var repairs = await db.OperationalRepairAttempts.AsNoTracking().Where(a => ids.Contains(a.IssueId))
                        .GroupBy(a => a.IssueId).Select(g => g.OrderByDescending(a => a.FinishedAt).ThenByDescending(a => a.Id).Take(12).ToList())
                        .ToListAsync(ct);
                    var byIssue = repairs.SelectMany(group => group).ToLookup(a => a.IssueId);
                    foreach (var item in items)
                        item.RepairHistory = byIssue[item.Id].OrderByDescending(a => a.FinishedAt).ThenByDescending(a => a.Id)
                            .Select(a => new OperationalRepairHistoryEntry(new DateTimeOffset(a.StartedAt, TimeSpan.Zero),
                                new DateTimeOffset(a.FinishedAt, TimeSpan.Zero), a.Outcome, a.Detail)).ToArray();
                }
                return Results.Ok(new { available = true, total = await query.CountAsync(ct), items, page = current, pageSize = size });
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return Results.Json(new { available = false, error = "Issue history unavailable." }, statusCode: 503); }
        });
    }
}

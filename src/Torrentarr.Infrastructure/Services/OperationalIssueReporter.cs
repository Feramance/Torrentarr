using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

public sealed class OperationalIssueReporter(IServiceScopeFactory scopes, ILogger<OperationalIssueReporter> logger,
    TorrentarrConfig config, TimeProvider? clock = null, ITorrentCacheService? cache = null) : BackgroundService, IOperationalIssueReporter
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, PendingOperationalIssue> _pending = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly object _gate = new();
    private IReadOnlyList<PendingOperationalIssue> SnapshotPending() { lock (_gate) return _pending.Values.ToArray(); }
    public IReadOnlyList<PendingOperationalIssue> Pending
    {
        get
        {
            var revision = config.LatestRevision;
            return SnapshotPending().Where(update => update.LidarrMetadataScope == null).Select(update => IsRecycleTarget(update.Report) && update.Resolved
                && update.ConfigurationRevision != revision ? update.BufferedFailure : update).OfType<PendingOperationalIssue>().ToArray();
        }
    }
    private static bool IsRecycleTarget(OperationalIssueReport report) => report.Code == RecyclePreviewEvidence.Code
        && report.SubjectType is RecyclePreviewEvidence.Subject or RecyclePreviewEvidence.DiscoverySubject;
    private static string Key(OperationalIssueReport r) => System.Text.Json.JsonSerializer.Serialize(new[] { r.Code, r.ArrInstance.ToUpperInvariant(), r.ClientInstance.ToUpperInvariant(), r.SubjectType, SubjectKey(r.SubjectType, r.ClientInstance, r.SubjectId) });
    internal static bool IsClientSubject(OperationalIssueReport report) => report.SubjectType == "client" && report.ClientInstance.Length > 0
        && ClientIdentityQuery.Matches(report.ClientInstance, report.SubjectId);
    internal static bool IsAffectedGroup(OperationalIssueReport report) => report.SubjectType is "client" or "tracker"
        && report.Code is "automation.protection" or "automation.tracker-accounting" or "automation.tracker-registration" or "automation.tracker-peer-limit" or "automation.client-network";
    internal static string SubjectKey(string type, string client, string subject) => type == "client" && client.Length > 0
        && ClientIdentityQuery.Matches(client, subject) && ConfigValidationHelper.IsPersistedClientIdSafe(subject)
            ? subject.ToUpperInvariant() : subject;
    internal static OperationalIssueReport CanonicalReport(TorrentarrConfig config, OperationalIssueReport report)
    {
        if (report.Code == RecyclePreviewEvidence.Code && report.SubjectType == RecyclePreviewEvidence.HistoricalSubject) return report;
        var client = CanonicalClientId(config, report.ClientInstance);
        return report with { ClientInstance = client, SubjectId = IsClientSubject(report) ? client : report.SubjectId };
    }

    // SQLite NOCASE folds ASCII only; known client IDs use the configured spelling before persistence.
    internal static string CanonicalClientId(TorrentarrConfig config, string id)
        => config.TorrentClients.Keys
            .FirstOrDefault(name => name.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? id;
    internal static async Task<ILookup<string, string>> HistoricalClientAliasesAsync(TorrentarrDbContext db,
        TorrentarrConfig config, IEnumerable<OperationalIssueReport> reports, CancellationToken ct)
    {
        var configuredNames = config.TorrentClients.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = reports.Where(r => r.ClientInstance.Any(c => c > 127) && configuredNames.Contains(r.ClientInstance)).ToArray();
        if (candidates.Length == 0) return Array.Empty<string>().ToLookup(name => name, StringComparer.OrdinalIgnoreCase);
        var codes = candidates.Select(r => r.Code).Distinct().ToArray();
        var subjects = candidates.Select(r => r.SubjectId).Distinct().ToArray();
        var names = await db.OperationalIssues.AsNoTracking().Where(i => codes.Contains(i.Code) && subjects.Contains(i.SubjectId))
            .Select(i => i.ClientInstance).Distinct().ToListAsync(ct);
        var candidateNames = candidates.Select(r => r.ClientInstance).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Where(candidateNames.Contains).ToLookup(name => name, StringComparer.OrdinalIgnoreCase);
    }

    public Task ReportAsync(OperationalIssueReport report, CancellationToken ct = default) => SubmitAsync(new(report, false, _clock.GetUtcNow().UtcDateTime, config.Revision), ct);
    internal Task ReportSharedStorageAsync(OperationalIssueReport report, DateTime observed, CancellationToken ct)
        => SubmitAsync(new(report, false, observed, config.Revision), ct);
    internal Task ReportLidarrMetadataAsync(OperationalIssueReport report, DateTime observed, LidarrMetadataIssueScope failure, CancellationToken ct)
        => SubmitAsync(new(report, false, observed, config.Revision) { LidarrMetadataScope = failure }, ct);
    internal Task ResolveLidarrMetadataVerifiedAsync(OperationalIssueReport report, DateTime verifiedStarted, LidarrMetadataIssueScope scope, CancellationToken ct)
        => SubmitAsync(new(report, true, _clock.GetUtcNow().UtcDateTime, config.Revision,
            Resolution: "Current installed-file inventory was verified.", VerificationStartedAt: verifiedStarted)
        { LidarrMetadataScope = scope }, ct);
    public Task ResolveAsync(OperationalIssueReport report, CancellationToken ct = default) => SubmitAsync(new(report, true, _clock.GetUtcNow().UtcDateTime, config.Revision), ct);
    public Task ResolveVerifiedAsync(OperationalIssueReport report, DateTime verificationStartedAt, string resolution, CancellationToken ct = default)
        => SubmitAsync(new(report, true, _clock.GetUtcNow().UtcDateTime, config.Revision,
            Resolution: resolution, VerificationStartedAt: verificationStartedAt), ct);
    // Durable recovery proof already supplies the retry. Never buffer a resolution that
    // could overwrite a later failure whose timestamp is equal to the original one.
    public async Task<bool> TryResolveExactVerifiedAsync(OperationalIssueReport report, OperationalIssueVersion version,
        DateTime verificationStartedAt, string resolution, CancellationToken ct = default)
    {
        if (version.Id <= 0 || version.LastObserved >= verificationStartedAt
            || !version.ArrInstance.Equals(report.ArrInstance, StringComparison.OrdinalIgnoreCase)) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        try
        {
            using var configuration = config.BeginOperation();
            using var processing = ConfigMutationGuard.EnterProcessing();
            await _writes.WaitAsync(token);
            try
            {
                using var admission = ConfigMutationGuard.EnterActionAdmission(token);
                lock (_gate)
                    if (_pending.TryGetValue(Key(CanonicalReport(config, report)), out var pending) && !pending.Resolved) return false;
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                if (!db.Database.IsSqlite() || !config.IsOperationCurrent()) return false;
                var previousCommandTimeout = db.Database.GetCommandTimeout();
                db.Database.SetCommandTimeout(1);
                var connection = (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection();
                var previousTimeout = connection.DefaultTimeout;
                connection.DefaultTimeout = 1;
                try
                {
                    using var recovery = SqliteFailureLogging.EnterRecovery("exact issue recovery verification");
                    var at = _clock.GetUtcNow().UtcDateTime;
                    if (at < verificationStartedAt) return false;
                    var safeResolution = DiagnosticText.Safe(resolution);
                    await using var tx = await db.Database.BeginTransactionAsync(token);
                    var updated = await db.OperationalIssues.Where(row => row.Id == version.Id && row.Code == report.Code
                        && row.ArrInstance == version.ArrInstance && row.ClientInstance == report.ClientInstance
                        && row.SubjectType == report.SubjectType && row.SubjectId == report.SubjectId
                        && row.ResolvedAt == null && row.LastObserved == version.LastObserved
                        && row.Occurrences == version.Occurrences && row.EvidenceJson == version.EvidenceJson
                        && row.LastObserved < verificationStartedAt).ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.ResolvedAt, at).SetProperty(row => row.Resolution, safeResolution), token);
                    // Keep LastObserved unchanged: a delayed same-time failure must still be able to reopen this row.
                    if (updated != 1 || !config.IsOperationCurrent()) return false;
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT OR IGNORE INTO torrentarr_operational_repair_attempts (IssueId, StartedAt, FinishedAt, Outcome, Detail)
                    VALUES ({version.Id}, {verificationStartedAt}, {at}, 'verified', {safeResolution})
                    """, token);
                    await tx.CommitAsync(token);
                    return true;
                }
                finally
                {
                    connection.DefaultTimeout = previousTimeout;
                    db.Database.SetCommandTimeout(previousCommandTimeout);
                }
            }
            finally { _writes.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or UnauthorizedAccessException or ConfigurationBusyException)
        {
            logger.LogDebug("Exact issue recovery deferred ({ErrorType}); the failure remains active", ex.GetType().Name);
            return false;
        }
    }

    public Task ResolveLocalProtectionAsync(OperationalIssueReport report, CancellationToken ct = default) => SubmitAsync(new(report, true,
        _clock.GetUtcNow().UtcDateTime, config.Revision, Resolution: "Configured local protection requirements met; tracker-account clearance was not verified"), ct);
    public Task ConsolidateAsync(OperationalIssueReport report, CancellationToken ct = default) => SubmitAsync(new(report, true,
        _clock.GetUtcNow().UtcDateTime, config.Revision, Resolution: "Consolidated into tracker/client accounting status; HnR protection remains active"), ct);

    public Task<bool> ConsolidateRepresentedAsync(OperationalIssueReport report, OperationalIssueReport representedBy,
        DateTime observedBefore, string resolution, CancellationToken ct = default)
        => ConsolidateRepresentedCoreAsync(report, representedBy, observedBefore, resolution, null, ct);

    public Task<bool> ConsolidateRepresentedAsync(OperationalIssueReport report, OperationalIssueReport representedBy,
        DateTime observedBefore, string resolution, string representedEvidenceDetail, CancellationToken ct)
        => string.IsNullOrWhiteSpace(representedEvidenceDetail) ? Task.FromResult(false)
            : ConsolidateRepresentedCoreAsync(report, representedBy, observedBefore, resolution, DiagnosticText.Safe(representedEvidenceDetail), ct);

    private async Task<bool> ConsolidateRepresentedCoreAsync(OperationalIssueReport report, OperationalIssueReport representedBy,
        DateTime observedBefore, string resolution, string? exactEvidenceDetail, CancellationToken ct)
    {
        using var configuration = config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        report = CanonicalReport(config, report);
        representedBy = CanonicalReport(config, representedBy);
        if (report.Code == representedBy.Code || representedBy.Code is "thumbnail.fetch" or "config.migration"
            || report.SubjectType != "torrent" || representedBy.SubjectType != report.SubjectType
            || string.IsNullOrWhiteSpace(report.ArrInstance) || string.IsNullOrWhiteSpace(report.ClientInstance)
            || string.IsNullOrWhiteSpace(report.SubjectId) || report.SubjectId != representedBy.SubjectId
            || !report.ArrInstance.Equals(representedBy.ArrInstance, StringComparison.OrdinalIgnoreCase)
            || !report.ClientInstance.Equals(representedBy.ClientInstance, StringComparison.OrdinalIgnoreCase))
            return false;
        // The actionable issue must already be persisted. Do not enqueue a speculative resolution
        // in the heartbeat, and never write a verified-repair receipt for presentation consolidation.
        await FlushAsync(ct);
        await _writes.WaitAsync(ct);
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("represented issue consolidation");
            if (!config.IsOperationCurrent()) return false;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            if (!db.Database.IsSqlite()) return false;
            ClientIdentityQuery.Prepare(db);
            var impact = DiagnosticText.Safe(representedBy.Impact);
            var remediation = DiagnosticText.Safe(representedBy.Remediation);
            var at = _clock.GetUtcNow().UtcDateTime;
            if (at < observedBefore) return false;
            var visibilityCutoff = at - OperationalIssue.VisibilityGracePeriod;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var represented = db.OperationalIssues.AsNoTracking().Where(row => row.Code == representedBy.Code
                && row.ResolvedAt == null && row.FirstObserved <= visibilityCutoff
                && (row.DismissedAt == null || row.Severity != "warning")
                && row.LastObserved >= observedBefore && row.SubjectType == report.SubjectType
                && row.SubjectId == report.SubjectId && ClientIdentityQuery.Matches(row.ArrInstance, report.ArrInstance)
                && ClientIdentityQuery.Matches(row.ClientInstance, report.ClientInstance)
                && row.Impact == impact && row.Remediation == remediation);
            async Task<bool> IsRepresentedAsync() => exactEvidenceDetail == null ? await represented.AnyAsync(ct)
                : (await represented.ToListAsync(ct)).Any(row => row.TryReadVerificationEvidence(out var evidence)
                    && evidence?.Detail == exactEvidenceDetail);
            if (!await IsRepresentedAsync()) return false;
            lock (_gate)
            {
                if (_pending.ContainsKey(Key(representedBy))) return false;
                if (_pending.TryGetValue(Key(report), out var pending) && !pending.Resolved && pending.ObservedAt >= observedBefore)
                    return true;
            }
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE torrentarr_operational_issues AS redundant SET ResolvedAt={at}, Resolution={DiagnosticText.Safe(resolution)}
                WHERE Code={report.Code} AND ResolvedAt IS NULL AND LastObserved < {observedBefore}
                    AND SubjectType={report.SubjectType} AND SubjectId={report.SubjectId}
                    AND torrentarr_client_id_equals(ArrInstance,{report.ArrInstance}) AND torrentarr_client_id_equals(ClientInstance,{report.ClientInstance})
                    AND EXISTS (SELECT 1 FROM torrentarr_operational_issues AS current WHERE current.Code={representedBy.Code}
                        AND current.ResolvedAt IS NULL AND current.FirstObserved <= {visibilityCutoff}
                        AND (current.DismissedAt IS NULL OR current.Severity != 'warning')
                        AND current.LastObserved >= {observedBefore}
                        AND current.SubjectType=redundant.SubjectType AND current.SubjectId=redundant.SubjectId
                        AND torrentarr_client_id_equals(current.ArrInstance,redundant.ArrInstance)
                        AND torrentarr_client_id_equals(current.ClientInstance,redundant.ClientInstance)
                        AND current.Impact={impact} AND current.Remediation={remediation}
                        AND ({exactEvidenceDetail} IS NULL OR CASE WHEN json_valid(current.EvidenceJson)
                            THEN json_extract(current.EvidenceJson, '$.Detail') END = {exactEvidenceDetail}))
                """, ct);
            // No redundant row is also a successful consolidation, but a replaced proof is not.
            if (exactEvidenceDetail != null && !await IsRepresentedAsync()) return false;
            await transaction.CommitAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Issue consolidation deferred: {Reason}", DiagnosticText.Error(ex));
            return false;
        }
        finally { _writes.Release(); }
    }

    public Task DeferRoutineTrackerRecoveryAsync(OperationalIssueReport report, CancellationToken ct = default) => SubmitAsync(new(report, true,
        _clock.GetUtcNow().UtcDateTime, config.Revision, Resolution: "Consolidated: routine tracker recovery continues in torrent automation"), ct);

    internal void QueueDatabaseIssue(OperationalIssueReport report, bool resolved)
        => Enqueue(new(report, resolved, _clock.GetUtcNow().UtcDateTime, config.Revision));

    private async Task SubmitAsync(PendingOperationalIssue update, CancellationToken ct)
    {
        Enqueue(update);
        await FlushAsync(ct);
    }

    private void Enqueue(PendingOperationalIssue update)
    {
        var report = CanonicalReport(config, update.Report);
        update = update with { Report = report };
        var evidence = report.Evidence;
        TorrentSubjectDisplay? subject = null;
        if (!update.Resolved && report is { SubjectType: "torrent", ClientInstance.Length: > 0, SubjectId.Length: > 0 })
        {
            var name = cache?.GetName(report.ClientInstance, report.SubjectId) ?? evidence?.Removal?.Name;
            var category = cache?.GetCategory(report.ClientInstance, report.SubjectId) ?? evidence?.Removal?.Category;
            var observed = (cache as DbTorrentCacheService)?.GetObservedSubject(report.ClientInstance, report.SubjectId);
            if (observed == null && evidence?.TorrentSubject is { } supplied && supplied.Matches(report.ClientInstance, report.SubjectId))
                observed = supplied;
            if (name != null || category != null || observed != null)
                subject = new(report.ClientInstance, report.SubjectId, SafeOptional(name ?? observed?.Name), SafeOptional(category ?? observed?.Category),
                    observed?.NativeAddedOn, observed?.NativeEndpointBinding);
        }
        if (subject != null) evidence ??= new();
        update = update with
        {
            Report = update.Report with
            {
                Title = DiagnosticText.Safe(update.Report.Title),
                Impact = DiagnosticText.Safe(update.Report.Impact),
                Remediation = DiagnosticText.Safe(update.Report.Remediation),
                Evidence = evidence == null ? null : evidence with
                {
                    Detail = SafeOptional(evidence.Detail),
                    TorrentSubject = subject,
                    Failure = evidence.Failure is { } failure ? failure with
                    {
                        Dependency = DiagnosticText.Safe(failure.Dependency),
                        Operation = DiagnosticText.Safe(failure.Operation),
                        Cause = DiagnosticText.Safe(failure.Cause),
                        Confidence = DiagnosticText.Safe(failure.Confidence),
                        Summary = DiagnosticText.Safe(failure.Summary),
                        Remediation = DiagnosticText.Safe(failure.Remediation),
                        TransportStatus = SafeOptional(failure.TransportStatus)
                    } : null,
                    Removal = evidence.Removal is { } removal ? new TorrentRemovalEvidence(
                        DiagnosticText.Safe(removal.Name), DiagnosticText.Safe(removal.Category),
                        DiagnosticText.Safe(removal.Intent), SafeOptional(removal.Context),
                        removal.Blockers.Select(blocker => new RemovalBlocker(DiagnosticText.Safe(blocker.Code),
                            DiagnosticText.Safe(blocker.Reason), DiagnosticText.Safe(blocker.Remediation))).ToArray()) : null,
                    Operations = evidence.Operations?.Select(DiagnosticText.Safe).ToArray(),
                    TorrentHashes = evidence.TorrentHashes?.Select(DiagnosticText.Safe).ToArray(),
                    Files = evidence.Files?.Take(5).Select(file => new Torrentarr.Core.Models.MaintenanceDiagnosticExample(
                        SafeOptional(file.TorrentHash), SafeOptional(file.TorrentName),
                        SafeOptional(file.ClientPath), SafeOptional(file.LocalPath))).ToArray()
                }
            }
        };
        lock (_gate)
        {
            var key = Key(update.Report);
            var previous = _pending.GetValueOrDefault(key);
            // Use the same evidence watermark as the persisted issue, not when verification finished.
            if (previous != null && (previous.VerificationStartedAt ?? previous.ObservedAt) > update.ObservedAt)
                return;
            if (update.VerificationStartedAt is { } started && previous is { Resolved: false } && previous.ObservedAt >= started)
                return;
            var priorFailure = previous is { Resolved: false } ? previous : previous?.BufferedFailure;
            if (!update.Resolved && update.LidarrMetadataScope is { } currentMetadata
                && priorFailure is { LidarrMetadataScope: { } priorMetadata }
                && priorFailure.ConfigurationRevision == update.ConfigurationRevision
                && currentMetadata.Server == priorMetadata.Server && currentMetadata.Category == priorMetadata.Category
                && currentMetadata.CatalogVersion == priorMetadata.CatalogVersion)
            {
                // Keep every independently failed cohort within a bounded buffered
                // observation. Overflow becomes a conservative whole-catalog fault,
                // rather than silently forgetting either older or newer held rows.
                var rows = currentMetadata.Rows.Length == 0 || priorMetadata.Rows.Length == 0 ? []
                    : currentMetadata.Rows.Concat(priorMetadata.Rows).Distinct().Take(MetadataFaultLimit + 1).ToArray();
                update = update with { LidarrMetadataScope = currentMetadata with { Rows = rows.Length > MetadataFaultLimit ? [] : rows } };
            }
            if (!update.Resolved && IsCategoryUnavailableWarning(update.Report) && previous is { Resolved: false, Report.Severity: "error" })
                return;
            if (previous is { Resolved: false } && IsAffectedGroup(update.Report))
            {
                if (update.Resolved && update.VerificationStartedAt.HasValue)
                {
                    var pendingHashes = TorrentAutomationService.KnownAffectedHashes(previous.Report.Evidence);
                    var verifiedHashes = TorrentAutomationService.KnownAffectedHashes(update.Report.Evidence);
                    if (pendingHashes == null || verifiedHashes == null || !pendingHashes.All(hash => verifiedHashes.Contains(hash, StringComparer.OrdinalIgnoreCase))) return;
                }
                else if (!update.Resolved && update.Report.Evidence is { } current)
                    update = update with { Report = update.Report with { Evidence = TorrentAutomationService.MergeAffectedScope(current, [previous.Report.Evidence]) } };
            }
            if (!update.Resolved && previous is { Resolved: false }
                && previous.Report.Evidence?.TorrentSubject is { } known
                && known.Matches(update.Report.ClientInstance, update.Report.SubjectId)
                && update.Report.Evidence?.TorrentSubject == null)
                update = update with
                {
                    Report = update.Report with
                    {
                        Evidence = (update.Report.Evidence ?? new()) with { TorrentSubject = known }
                    }
                };
            update = update with
            {
                FirstObserved = previous?.FirstObserved ?? (update.Resolved ? null : update.ObservedAt),
                BufferedFailure = update.Resolved && (IsRecycleTarget(update.Report) || update.LidarrMetadataScope != null)
                    ? previous is { Resolved: false } ? previous : previous?.BufferedFailure : null,
                Report = update.Resolved && previous is { Resolved: false }
                    ? previous.Report
                    : update.Report
            };
            if (_pending.Count < 100 || _pending.ContainsKey(key)) _pending[key] = update;
            else logger.LogWarning("Issue reporting backlog is full; additional issue updates remain in application logs");
        }
    }

    private static bool IsCategoryUnavailableWarning(OperationalIssueReport report)
        => report is { Code: "torrent.processing", SubjectType: "category", Severity: "warning" };

    private static string? SafeOptional(string? value) => value == null ? null : DiagnosticText.Safe(value);

    internal async Task FlushAsync(CancellationToken ct)
    {
        try
        {
            using var configuration = config.BeginOperation();
            using var processing = ConfigMutationGuard.EnterProcessing();
            await _writes.WaitAsync(ct);
            try
            {
                foreach (var queued in SnapshotPending())
                {
                    var update = queued;
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                    var r = update.Report;
                    var reloader = scope.ServiceProvider.GetService<IConfigReloader>();
                    var client = reloader?.ResolveInstanceName(r.ClientInstance, update.ConfigurationRevision) ?? r.ClientInstance;
                    var recycleTarget = IsRecycleTarget(r);
                    var renamed = !ClientIdentityQuery.Matches(client, r.ClientInstance);
                    var staleRevision = update.ConfigurationRevision != config.Revision;
                    var sharedReport = (SharedStorageGuard.IsSharedIssue(r.Code) || r.Code == SharedStorageGuard.ProspectiveCode
                        || r.Code == NativeAliasRecovery.IssueCode || r.Code == SharedStorageGuard.ProjectionCode) && !update.Resolved;
                    var lidarrFailure = update.LidarrMetadataScope;
                    using var metadataBudget = lidarrFailure != null && db.Database.IsSqlite() ? new MetadataWriteBudget(db, ct) : null;
                    var writeCt = metadataBudget?.Token ?? ct;
                    try
                    {
                        using var recovery = metadataBudget != null ? SqliteFailureLogging.EnterRecovery("Lidarr metadata issue persistence") : null;
                        using var recycleAdmission = recycleTarget || sharedReport || lidarrFailure != null ? ConfigMutationGuard.EnterActionAdmission(writeCt) : null;
                        if ((recycleTarget || sharedReport || lidarrFailure != null) && !config.IsOperationCurrent()) return;
                        if (recycleTarget && update.Resolved && (renamed || staleRevision))
                        {
                            // Drop only the superseded recovery authority; the original observation still belongs in history.
                            if (update.BufferedFailure is not { } failure)
                            {
                                RemovePending(queued);
                                continue;
                            }
                            update = failure;
                            r = update.Report;
                            client = reloader?.ResolveInstanceName(r.ClientInstance, update.ConfigurationRevision) ?? r.ClientInstance;
                            renamed = !ClientIdentityQuery.Matches(client, r.ClientInstance);
                            staleRevision = update.ConfigurationRevision != config.Revision;
                        }
                        var selfSubject = IsClientSubject(r);
                        if (recycleTarget && r.SubjectType == RecyclePreviewEvidence.Subject && (renamed || staleRevision))
                        {
                            if (await RecycleIssueRename.RebindPendingAsync(db, config, r, client, writeCt) is { } rebound) r = rebound;
                            else if (renamed)
                                // No exact alias: retain old evidence under a separate, nonrecoverable historical scope.
                                r = r with { SubjectType = RecyclePreviewEvidence.HistoricalSubject };
                        }
                        else if (reloader != null) r = r with
                        {
                            ArrInstance = reloader.ResolveInstanceName(r.ArrInstance, update.ConfigurationRevision),
                            ClientInstance = client,
                            SubjectId = selfSubject ? client : r.SubjectId
                        };
                        r = CanonicalReport(config, r);
                        var at = update.ObservedAt;
                        var verificationStarted = update.VerificationStartedAt;
                        var lastObserved = verificationStarted ?? at;
                        var evidenceJson = r.Evidence == null ? null : JsonSerializer.Serialize(r.Evidence);
                        var attributionScope = r.Code == "import.stalled-blocklist" && !update.Resolved
                            ? ArrImportService.QueueAttributionScope(config) : null;
                        if (db.Database.IsRelational())
                        {
                            ClientIdentityQuery.Prepare(db);
                            await using var identityTransaction = selfSubject || sharedReport || lidarrFailure != null ? await db.Database.BeginTransactionAsync(writeCt) : null;
                            if (lidarrFailure != null)
                            {
                                if (staleRevision || await CurrentLidarrIssueScopeAsync(db, r, lidarrFailure, update, writeCt) is not { } counts)
                                {
                                    RemovePending(queued);
                                    if (update.Resolved && update.BufferedFailure is { } failure) Enqueue(failure);
                                    continue;
                                }
                                if (update.Resolved && counts.Refresh is { } refresh)
                                {
                                    await RefreshLidarrFaultEvidenceAsync(db, refresh, counts.Failed, counts.Pending, counts.Binding!, update, writeCt);
                                    if (identityTransaction != null) await identityTransaction.CommitAsync(writeCt);
                                    RemovePending(queued);
                                    continue;
                                }
                                if (!update.Resolved)
                                {
                                    r = r.WithEvidence(lidarrFailure.Rows.Length > 0
                                        ? $"Independently checked items with unavailable inventory: {counts.Failed}; total items awaiting verification: {counts.Pending} (at last failure observation)."
                                        : $"Catalog items awaiting verified inventory: {counts.Pending}.");
                                    evidenceJson = LidarrEvidenceJson(r.Evidence, counts.Binding);
                                }
                            }
                            if (sharedReport && (staleRevision || !SharedStorageGuard.CanPublish(db, r, at)))
                            {
                                RemovePending(queued);
                                continue;
                            }
                            OperationalIssue? existing = null;
                            List<OperationalIssue> logicalRows = [];
                            if (selfSubject)
                            {
                                logicalRows = await db.OperationalIssues.AsNoTracking().Where(i => i.Code == r.Code && i.ArrInstance == r.ArrInstance
                                    && i.SubjectType == r.SubjectType && ClientIdentityQuery.Matches(i.ClientInstance, r.ClientInstance)
                                    && ClientIdentityQuery.Matches(i.SubjectId, r.SubjectId)).ToListAsync(writeCt);
                                existing = logicalRows.OrderBy(i => i.ResolvedAt.HasValue)
                                    .ThenByDescending(i => i.ClientInstance == r.ClientInstance && i.SubjectId == r.SubjectId)
                                    .ThenByDescending(i => i.LastObserved).FirstOrDefault();
                                if (existing != null) r = r with { ClientInstance = existing.ClientInstance, SubjectId = existing.SubjectId };
                            }
                            if (update.Resolved)
                            {
                                await using var transaction = verificationStarted.HasValue && !selfSubject && identityTransaction == null
                                    ? await db.Database.BeginTransactionAsync(writeCt) : null;
                                // A failure and recovery during the same outage still belong in resolved history.
                                var inserted = 0;
                                if (update.FirstObserved.HasValue)
                                    inserted = await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO torrentarr_operational_issues (Code, Category, ArrInstance, ClientInstance, SubjectType, SubjectId, Severity, Title, Impact, Remediation, EvidenceJson, Target, FirstObserved, LastObserved, ResolvedAt, Resolution, Occurrences) VALUES ({r.Code}, {r.Category}, {r.ArrInstance}, {r.ClientInstance}, {r.SubjectType}, {r.SubjectId}, {r.Severity}, {r.Title}, {r.Impact}, {r.Remediation}, {evidenceJson}, {r.Target}, {update.FirstObserved.Value}, {lastObserved}, {at}, {update.Resolution ?? "Verified recovery"}, 1)", writeCt);
                                var aliases = selfSubject ? null : await HistoricalClientAliasesAsync(db, config, [r], writeCt);
                                var names = aliases == null ? [r.ClientInstance] : aliases[r.ClientInstance].Append(r.ClientInstance).Distinct().ToArray();
                                var namesJson = JsonSerializer.Serialize(names);
                                var hasActive = update.FirstObserved.HasValue || await db.OperationalIssues.AsNoTracking().AnyAsync(i =>
                                    i.ResolvedAt == null && i.Code == r.Code && i.ArrInstance == r.ArrInstance && i.SubjectType == r.SubjectType
                                    && (selfSubject ? ClientIdentityQuery.Matches(i.ClientInstance, r.ClientInstance) && ClientIdentityQuery.Matches(i.SubjectId, r.SubjectId)
                                        : names.Contains(i.ClientInstance) && i.SubjectId == r.SubjectId), writeCt);
                                var updated = hasActive
                                    ? await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_operational_issues SET ResolvedAt={at}, Resolution={update.Resolution ?? "Verified recovery"}, LastObserved={lastObserved} WHERE Code={r.Code} AND ArrInstance={r.ArrInstance} COLLATE NOCASE AND SubjectType={r.SubjectType} AND (({selfSubject} AND torrentarr_client_id_equals(ClientInstance, {r.ClientInstance}) AND torrentarr_client_id_equals(SubjectId, {r.SubjectId})) OR (NOT {selfSubject} AND ClientInstance COLLATE NOCASE IN (SELECT value FROM json_each({namesJson})) AND SubjectId={r.SubjectId})) AND (ResolvedAt IS NULL OR ({update.FirstObserved.HasValue} AND (NOT {selfSubject} OR (ClientInstance={r.ClientInstance} COLLATE NOCASE AND SubjectId={r.SubjectId})))) AND LastObserved <= {at} AND ({verificationStarted} IS NULL OR LastObserved < {verificationStarted})", writeCt)
                                    : 0;
                                if (verificationStarted is { } started && (inserted > 0 || updated > 0))
                                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                                        INSERT OR IGNORE INTO torrentarr_operational_repair_attempts (IssueId, StartedAt, FinishedAt, Outcome, Detail)
                                        SELECT Id, {started}, {(at < started ? started : at)}, 'verified', {SafeOptional(update.Resolution)}
                                        FROM torrentarr_operational_issues
                                        WHERE Code={r.Code} AND ArrInstance={r.ArrInstance} COLLATE NOCASE
                                            AND SubjectType={r.SubjectType}
                                            AND (({selfSubject} AND torrentarr_client_id_equals(ClientInstance, {r.ClientInstance}) AND torrentarr_client_id_equals(SubjectId, {r.SubjectId}))
                                                OR (NOT {selfSubject} AND ClientInstance COLLATE NOCASE IN (SELECT value FROM json_each({namesJson})) AND SubjectId={r.SubjectId}))
                                            AND ResolvedAt={at} AND LastObserved={lastObserved}
                                        """, writeCt);
                                if (transaction != null) await transaction.CommitAsync(writeCt);
                            }
                            else
                            {
                                await db.Database.ExecuteSqlInterpolatedAsync($$"""
                                    INSERT INTO torrentarr_operational_issues
                                        (Code, Category, ArrInstance, ClientInstance, SubjectType, SubjectId, Severity, Title, Impact, Remediation, EvidenceJson, Target, FirstObserved, LastObserved, Occurrences)
                                    VALUES ({{r.Code}}, {{r.Category}}, {{r.ArrInstance}}, {{r.ClientInstance}}, {{r.SubjectType}}, {{r.SubjectId}},
                                        {{r.Severity}}, {{r.Title}}, {{r.Impact}}, {{r.Remediation}}, {{evidenceJson}}, {{r.Target}},
                                        {{update.FirstObserved ?? at}}, {{at}}, 1)
                                    ON CONFLICT(Code, ArrInstance, ClientInstance, SubjectType, SubjectId) DO UPDATE SET
                                        FirstObserved=CASE WHEN ResolvedAt IS NULL THEN FirstObserved ELSE excluded.FirstObserved END,
                                        LastObserved=excluded.LastObserved,
                                        DismissedAt=CASE WHEN ResolvedAt IS NULL AND excluded.Severity = 'warning' THEN DismissedAt ELSE NULL END,
                                        ResolvedAt=NULL, Resolution=NULL, Occurrences=Occurrences+1, Severity=excluded.Severity,
                                        Title=excluded.Title, Impact=excluded.Impact, Remediation=excluded.Remediation,
                                        EvidenceJson=NULLIF(json_patch(COALESCE(
                                            CASE WHEN ResolvedAt IS NULL AND Code='import.stalled-blocklist' AND json_valid(EvidenceJson)
                                                AND json_extract(EvidenceJson, '$.AffectedArrScope')={{attributionScope}}
                                            THEN json_set(COALESCE(excluded.EvidenceJson, '{}'),
                                                '$.AffectedArrInstances', json_extract(EvidenceJson, '$.AffectedArrInstances'),
                                                '$.AffectedArrCheckedAt', json_extract(EvidenceJson, '$.AffectedArrCheckedAt'),
                                                '$.AffectedArrScanOffset', json_extract(EvidenceJson, '$.AffectedArrScanOffset'),
                                                '$.AffectedArrScope', json_extract(EvidenceJson, '$.AffectedArrScope'))
                                            ELSE excluded.EvidenceJson END, '{}'),
                                            CASE WHEN ResolvedAt IS NULL AND SubjectType='torrent' AND ClientInstance != ''
                                                AND json_valid(EvidenceJson)
                                                AND json_extract(EvidenceJson, '$.TorrentSubject.ClientInstance')=ClientInstance COLLATE NOCASE
                                                AND json_extract(EvidenceJson, '$.TorrentSubject.Hash')=SubjectId COLLATE NOCASE
                                                AND json_extract(excluded.EvidenceJson, '$.TorrentSubject') IS NULL
                                            THEN json_object('TorrentSubject', json_extract(EvidenceJson, '$.TorrentSubject'))
                                            ELSE '{}' END), '{}'),
                                        Target=excluded.Target
                                    WHERE LastObserved <= excluded.LastObserved
                                        AND NOT (ResolvedAt IS NULL AND Severity='error' AND {{IsCategoryUnavailableWarning(r)}})
                                    """, writeCt);
                                if (existing is { ResolvedAt: null } && existing.LastObserved <= at)
                                {
                                    // Retain every original row and its evidence. Only identical ongoing logical duplicates can be classified as consolidated.
                                    foreach (var duplicate in logicalRows.Where(i => i.Id != existing.Id && i.ResolvedAt == null && i.LastObserved <= at
                                        && i.Severity == existing.Severity && i.EvidenceJson == existing.EvidenceJson
                                        && (i.EvidenceJson != null || i.Title == existing.Title && i.Impact == existing.Impact && i.Remediation == existing.Remediation)))
                                        await db.OperationalIssues.Where(i => i.Id == duplicate.Id && i.ResolvedAt == null && i.LastObserved == duplicate.LastObserved
                                            && i.EvidenceJson == duplicate.EvidenceJson).ExecuteUpdateAsync(set => set
                                                .SetProperty(i => i.ResolvedAt, at).SetProperty(i => i.Resolution, "Consolidated duplicate client-subject identity; the fault remains active"), writeCt);
                                }
                            }
                            if (identityTransaction != null) await identityTransaction.CommitAsync(writeCt);
                        }
                        else
                        {
                            if (lidarrFailure != null)
                            {
                                if (staleRevision || await CurrentLidarrIssueScopeAsync(db, r, lidarrFailure, update, writeCt) is not { } counts)
                                {
                                    RemovePending(queued);
                                    if (update.Resolved && update.BufferedFailure is { } failure) Enqueue(failure);
                                    continue;
                                }
                                if (update.Resolved && counts.Refresh is { } refresh)
                                {
                                    await RefreshLidarrFaultEvidenceAsync(db, refresh, counts.Failed, counts.Pending, counts.Binding!, update, writeCt);
                                    RemovePending(queued);
                                    continue;
                                }
                                if (!update.Resolved)
                                {
                                    r = r.WithEvidence(lidarrFailure.Rows.Length > 0
                                        ? $"Independently checked items with unavailable inventory: {counts.Failed}; total items awaiting verification: {counts.Pending} (at last failure observation)."
                                        : $"Catalog items awaiting verified inventory: {counts.Pending}.");
                                    evidenceJson = LidarrEvidenceJson(r.Evidence, counts.Binding);
                                }
                            }
                            var item = await db.OperationalIssues.SingleOrDefaultAsync(i => i.Code == r.Code && i.ArrInstance == r.ArrInstance && i.ClientInstance == r.ClientInstance && i.SubjectType == r.SubjectType && i.SubjectId == r.SubjectId, writeCt);
                            if (item == null && (!update.Resolved || update.FirstObserved.HasValue))
                            {
                                item = new()
                                {
                                    Code = r.Code,
                                    Category = r.Category,
                                    ArrInstance = r.ArrInstance,
                                    ClientInstance = r.ClientInstance,
                                    SubjectType = r.SubjectType,
                                    SubjectId = r.SubjectId,
                                    FirstObserved = update.FirstObserved ?? at,
                                    Title = r.Title,
                                    Impact = r.Impact,
                                    Remediation = r.Remediation,
                                    EvidenceJson = evidenceJson,
                                    Severity = r.Severity,
                                    Target = r.Target,
                                    Occurrences = update.Resolved ? 1 : 0
                                };
                                db.Add(item);
                            }
                            if (item != null && item.LastObserved <= at && (verificationStarted == null || item.LastObserved < verificationStarted)
                                && (update.Resolved || item.ResolvedAt != null || item.Severity != "error" || !IsCategoryUnavailableWarning(r)))
                            {
                                if (item.ResolvedAt != null) item.FirstObserved = update.FirstObserved ?? at;
                                if (!update.Resolved && (item.ResolvedAt != null || r.Severity != "warning")) item.DismissedAt = null;
                                var wasActive = item.ResolvedAt == null;
                                item.LastObserved = lastObserved; item.ResolvedAt = update.Resolved ? at : null;
                                item.Resolution = update.Resolved ? update.Resolution ?? "Verified recovery" : null;
                                if (!update.Resolved)
                                {
                                    var updatedEvidence = r.Evidence;
                                    if (item.Code == "import.stalled-blocklist" && wasActive
                                        && item.Evidence is { AffectedArrCheckedAt: not null } current
                                        && current.AffectedArrScope == attributionScope)
                                        updatedEvidence = (updatedEvidence ?? new()) with
                                        {
                                            AffectedArrInstances = current.AffectedArrInstances,
                                            AffectedArrCheckedAt = current.AffectedArrCheckedAt,
                                            AffectedArrScanOffset = current.AffectedArrScanOffset,
                                            AffectedArrScope = current.AffectedArrScope
                                        };
                                    if (wasActive && item.SubjectType == "torrent" && updatedEvidence?.TorrentSubject == null
                                        && item.Evidence?.TorrentSubject is { } subject && subject.Matches(r.ClientInstance, r.SubjectId))
                                        updatedEvidence = (updatedEvidence ?? new()) with { TorrentSubject = subject };
                                    evidenceJson = lidarrFailure != null ? evidenceJson : updatedEvidence == null ? null : JsonSerializer.Serialize(updatedEvidence);
                                    item.Occurrences++; item.Title = r.Title; item.Impact = r.Impact; item.Remediation = r.Remediation;
                                    item.EvidenceJson = evidenceJson; item.Severity = r.Severity; item.Target = r.Target;
                                }
                                await db.SaveChangesAsync(writeCt);
                            }
                        }
                        RemovePending(queued);
                    }
                    catch (Exception ex) when (metadataBudget != null && !ct.IsCancellationRequested
                        && (ex is OperationCanceledException && writeCt.IsCancellationRequested
                            || SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 }))
                    {
                        // This item intentionally has a much shorter writer budget.
                        // Keep its evidence for retry without delaying unrelated reports.
                        logger.LogDebug("Lidarr metadata issue verification deferred within its write budget; observation retained.");
                    }
                }
            }
            finally { _writes.Release(); }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && (ex is OperationCanceledException
            || SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 }))
        { }
        catch (Exception ex) { logger.LogWarning("Issue history could not be saved ({ErrorType}); reports retained for retry", ex.GetType().Name); }
    }

    private sealed class MetadataWriteBudget : IDisposable
    {
        private readonly TorrentarrDbContext _db;
        private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
        private readonly CancellationTokenSource _deadline;
        private readonly int? _previousCommandTimeout;
        private readonly int _previousDefaultTimeout;

        internal MetadataWriteBudget(TorrentarrDbContext db, CancellationToken ct)
        {
            _db = db;
            _connection = (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection();
            _previousCommandTimeout = db.Database.GetCommandTimeout();
            _previousDefaultTimeout = _connection.DefaultTimeout;
            _deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _deadline.CancelAfter(TimeSpan.FromSeconds(2));
            db.Database.SetCommandTimeout(1);
            _connection.DefaultTimeout = 1;
        }

        internal CancellationToken Token => _deadline.Token;
        public void Dispose()
        {
            _db.Database.SetCommandTimeout(_previousCommandTimeout);
            _connection.DefaultTimeout = _previousDefaultTimeout;
            _deadline.Dispose();
        }
    }

    // Persist only opaque exact cohort identities inside the existing issue evidence.
    // The display model ignores this private property; no API/schema expansion is needed.
    private const int MetadataFaultLimit = 1024;
    private sealed record MetadataFaultRow(int EntryId, string Identity);
    private sealed record MetadataFaultBinding(string Server, string Category, bool WholeCatalog, MetadataFaultRow[] Rows);
    private static MetadataFaultRow FaultRow(LidarrMetadataFailureRow row) => new(row.EntryId,
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            row.EntryId,
            row.ArrId,
            row.ArtistId,
            row.ForeignAlbumId,
            row.QualityProfileId,
            row.Monitored,
            // SQLite may materialize DateTime as Unspecified. The original exact
            // record equality compares ticks, not JSON's time-zone suffix.
            ReleaseDateTicks = row.ReleaseDate?.Ticks
        }))));

    private static string LidarrEvidenceJson(IssueEvidence? evidence, MetadataFaultBinding? binding)
    {
        var json = JsonSerializer.SerializeToNode(evidence ?? new IssueEvidence())!.AsObject();
        json["LidarrFaultBinding"] = JsonSerializer.SerializeToNode(binding);
        return json.ToJsonString();
    }

    private static MetadataFaultBinding? ReadLidarrBinding(OperationalIssue? issue)
    {
        try
        {
            if (issue?.EvidenceJson == null) return null;
            using var json = JsonDocument.Parse(issue.EvidenceJson);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("LidarrFaultBinding", out var value)) return null;
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("WholeCatalog", out var whole)
                || whole.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            var binding = value.Deserialize<MetadataFaultBinding>();
            return binding is { Rows: not null, Server.Length: > 0, Category: not null }
                && (binding.WholeCatalog ? binding.Rows.Length == 0 : binding.Rows.Length is > 0 and <= MetadataFaultLimit)
                && binding.Rows.All(row => row is { EntryId: > 0, Identity.Length: 64 } && row.Identity.All(ch => ch is >= '0' and <= '9' or >= 'A' and <= 'F')) ? binding : null;
        }
        catch (JsonException) { return null; }
    }

    private static async Task<(int Failed, int Pending, MetadataFaultBinding? Binding, OperationalIssue? Refresh)?> CurrentLidarrIssueScopeAsync(TorrentarrDbContext db,
        OperationalIssueReport report, LidarrMetadataIssueScope failure, PendingOperationalIssue update, CancellationToken ct)
    {
        var instance = report.ArrInstance;
        var catalog = await SearchCatalogState.ReadAsync(db, SearchCatalogState.ObservationKey(instance), ct);
        // The Ready/At transition of this same catalog version is expected after
        // full synchronization. A different generation or regression to unready is not.
        if (catalog == null || catalog.Server != failure.Server || catalog.Category != failure.Category || catalog.Version != failure.CatalogVersion
            || failure.CatalogReady && !catalog.Ready || !catalog.Ready && catalog.At != failure.CatalogAt) return null;
        var held = db.Albums.AsNoTracking().Where(album => album.ArrInstance == instance && album.Reason == SonarrSearchScope.FileMetadataUnavailable);
        var pending = await held.CountAsync(ct);
        if (update.Resolved && pending == 0) return (0, 0, null, null);
        var active = await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(row => row.Code == report.Code
            && row.ArrInstance == instance && row.ClientInstance == report.ClientInstance && row.SubjectType == report.SubjectType
            && row.SubjectId == report.SubjectId && row.ResolvedAt == null, ct);
        var previous = ReadLidarrBinding(active);
        var sameBinding = previous != null && previous.Server == failure.Server && previous.Category == failure.Category;
        var buffered = update.BufferedFailure?.LidarrMetadataScope;
        var bufferedCurrent = buffered != null && buffered.Server == failure.Server && buffered.Category == failure.Category
            && buffered.CatalogVersion == failure.CatalogVersion;
        // Old unscoped warnings and true full-catalog failures require full verification.
        var whole = active != null && (!sameBinding || previous!.WholeCatalog)
            || buffered != null && (!bufferedCurrent || buffered.Rows.Length == 0);
        var newRows = update.Resolved ? [] : failure.Rows.Select(FaultRow).ToArray();
        var oldRows = sameBinding ? previous!.Rows : [];
        var bufferedRows = bufferedCurrent ? buffered!.Rows.Select(FaultRow) : [];
        var ids = newRows.Concat(oldRows).Concat(bufferedRows).Select(row => row.EntryId).Distinct().ToArray();
        var current = ids.Length == 0 ? new HashSet<MetadataFaultRow>() : (await held.Where(album => ids.Contains(album.EntryId)).ToArrayAsync(ct))
            .Select(album => FaultRow(ArrSyncService.MetadataFailureRow(album))).ToHashSet();
        if (update.Resolved)
        {
            // A new/changed catalog may only retire an exact old cohort once its
            // complete ready inventory is authoritative. Never clear a real whole-catalog fault piecemeal.
            if (!catalog.Ready || whole || active == null && buffered == null) return null;
            var remaining = oldRows.Where(current.Contains).Distinct().ToArray();
            if (bufferedRows.Any(current.Contains)) return null;
            if (remaining.Length > 0)
                return active != null && remaining.Length < oldRows.Length && update.BufferedFailure == null
                    ? (remaining.Length, pending, new(failure.Server, failure.Category, false, remaining), active) : null;
            return (0, pending, null, null);
        }
        if (failure.Rows.Length == 0)
            return pending > 0 ? (pending, pending, new(failure.Server, failure.Category, true, []), null) : null;
        var confirmed = newRows.Where(current.Contains).ToArray();
        if (confirmed.Length == 0) return null;
        var retained = confirmed.Concat(oldRows.Where(current.Contains)).Distinct().ToArray();
        // Cap diagnostic metadata rather than retaining unbounded history. A true
        // oversized fault becomes a conservatively whole-catalog warning.
        whole |= retained.Length > MetadataFaultLimit;
        return (whole ? pending : retained.Length, pending, new(failure.Server, failure.Category, whole, whole ? [] : retained), null);
    }

    private static async Task RefreshLidarrFaultEvidenceAsync(TorrentarrDbContext db, OperationalIssue active, int failed, int pending,
        MetadataFaultBinding binding, PendingOperationalIssue update, CancellationToken ct)
    {
        if (update.VerificationStartedAt is not { } started || active.LastObserved >= started
            || !active.TryReadVerificationEvidence(out var prior) || prior == null) return;
        var raw = LidarrEvidenceJson(prior with
        { Detail = $"Independently checked items with unavailable inventory: {failed}; total items awaiting verification: {pending} (at last exact cohort check)." }, binding);
        var rows = db.OperationalIssues.Where(row => row.Id == active.Id && row.ResolvedAt == null
            && row.LastObserved == active.LastObserved && row.EvidenceJson == active.EvidenceJson);
        if (db.Database.IsRelational())
            await rows.ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceJson, raw), ct);
        else if (await rows.SingleOrDefaultAsync(ct) is { } row)
        {
            row.EvidenceJson = raw;
            await db.SaveChangesAsync(ct);
        }
    }

    private void RemovePending(PendingOperationalIssue queued)
    {
        lock (_gate) { var key = Key(queued.Report); if (_pending.GetValueOrDefault(key) == queued) _pending.Remove(key); }
    }

    private DateTime _nextCleanup;
    internal async Task MaintainHistoryAsync(CancellationToken ct)
    {
        using var configuration = config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var now = DateTime.UtcNow;
        var arrs = config.ArrInstances.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clients = config.GetAllTorrentClients();
        // SQLite's NOCASE is ASCII-only: compare active identities using the configuration's ordinal semantics.
        var active = await db.OperationalIssues.Where(i => i.ResolvedAt == null &&
            (i.ArrInstance != "" || i.ClientInstance != "" || i.Code == "torrent.processing" && i.SubjectType == "category")).ToListAsync(ct);
        var retirementCandidates = active.Where(i => i.ArrInstance != "" && !arrs.Contains(i.ArrInstance)
            || i.ClientInstance != "" && !clients.ContainsKey(i.ClientInstance));
        // Historical removal and file-filter warnings stored the owning category rather than an Arr section name.
        bool RetainedHistoricalCategory(OperationalIssue issue)
        {
            if (!clients.TryGetValue(issue.ClientInstance, out var client)) return false;
            if (issue.Code != "torrent.file-filter.inspection" && !issue.Code.StartsWith("torrent.removal.", StringComparison.Ordinal)) return false;
            var owner = CategoryRoutingHelper.ResolveProcessingCategory(config, issue.ArrInstance, issue.ClientInstance);
            if (CategoryPathHelper.CategoryEquals(issue.ArrInstance, owner)) return true;
            // File-filter inspection recovery verifies the original row by client/hash; a still-configured or ambiguously owned category is not a removed instance.
            return issue.Code == "torrent.file-filter.inspection" && (owner != null
                || client.ManagedCategories.Any(category => CategoryPathHelper.CategoryEquals(category, issue.ArrInstance))
                || config.ArrInstances.Values.Any(arr => CategoryPathHelper.CategoryEquals(arr.Category, issue.ArrInstance)));
        }
        var retired = retirementCandidates.Where(i => !RetainedHistoricalCategory(i));
        foreach (var issue in retired) { issue.ResolvedAt = now; issue.Resolution = "Instance removed from configuration"; }
        // Raw configured categories retain ownership evidence even while disabled, conflicting or unreachable.
        var configuredCategories = config.ArrInstances.Values.Select(arr => arr.Category)
            .Concat(clients.Values.SelectMany(client => client.ManagedCategories))
            .Concat([config.Settings.FailedCategory, config.Settings.RecheckCategory])
            .Select(CategoryPathHelper.NormalizeCategory).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? DefinitiveProcessingScope(string owner)
        {
            // A special/native alias or an ambiguous Arr owner is not a definite handoff.
            if (new[] { config.Settings.FailedCategory, config.Settings.RecheckCategory }
                .Select(CategoryPathHelper.NormalizeCategory).Contains(owner, StringComparer.OrdinalIgnoreCase)) return null;
            var rawArrs = config.ArrInstances.Where(p => CategoryPathHelper.NormalizeCategory(p.Value.Category)
                .Equals(owner, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (rawArrs.Length > 0)
            {
                if (rawArrs.Length != 1) return null;
                var arr = rawArrs[0];
                return arr.Value is { Managed: true, SearchOnly: false }
                    && !string.IsNullOrWhiteSpace(arr.Value.URI) && arr.Value.URI != "CHANGE_ME"
                    && CategoryRoutingHelper.FindArrForProcessingCategory(config, owner) == arr.Key ? arr.Key : null;
            }
            return clients.Any(p => !p.Value.Disabled && !string.IsNullOrWhiteSpace(p.Value.Host) && p.Value.Host != "CHANGE_ME"
                && CategoryRoutingHelper.ResolveProcessingCategory(config, owner, p.Key) == owner) ? "" : null;
        }
        foreach (var issue in active.Where(i => i.ResolvedAt == null && i.Code == "torrent.processing"
            && i.SubjectType == "category" && i.ClientInstance == ""))
        {
            var owner = CategoryPathHelper.NormalizeCategory(issue.SubjectId);
            if (owner.Length == 0 || owner != issue.SubjectId) continue;
            if (issue.ArrInstance.Length > 0)
            {
                var oldArr = config.ArrInstances.FirstOrDefault(p => p.Key.Equals(issue.ArrInstance, StringComparison.OrdinalIgnoreCase));
                if (oldArr.Value == null) continue;
                var current = CategoryPathHelper.NormalizeCategory(oldArr.Value.Category);
                // The old instance must have definitively moved, not merely become disabled or ambiguous.
                if (current.Equals(owner, StringComparison.OrdinalIgnoreCase)
                    || DefinitiveProcessingScope(current) != oldArr.Key) continue;
            }
            if (!configuredCategories.Contains(owner))
            {
                issue.ResolvedAt = now;
                issue.Resolution = "Category removed from configuration";
            }
            else if (DefinitiveProcessingScope(owner) is { } currentScope
                && !currentScope.Equals(issue.ArrInstance, StringComparison.OrdinalIgnoreCase))
            {
                issue.ResolvedAt = now;
                issue.Resolution = "Category processing route changed in configuration";
            }
        }
        await using var cleanupTransaction = now >= _nextCleanup && db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (now >= _nextCleanup)
        {
            var cutoff = now.AddDays(-30);
            if (db.Database.IsRelational())
                await db.OperationalRepairAttempts.Where(i => i.FinishedAt < cutoff).ExecuteDeleteAsync(ct);
            var expired = await db.OperationalIssues.Where(i => i.ResolvedAt < cutoff).ToListAsync(ct);
            await ProfileGroupRecovery.StageExpiredProofsAsync(db, expired.Where(i => i.SubjectType == "profile" && (i.Code == "profile.restore" || i.Code == "profile.prepare"))
                .ToDictionary(i => i.Id, i => i.Code), ct);
            db.OperationalIssues.RemoveRange(expired);
        }
        await db.SaveChangesAsync(ct);
        if (cleanupTransaction != null) await cleanupTransaction.CommitAsync(ct);
        if (now >= _nextCleanup) _nextCleanup = now.AddDays(1);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {

        while (!stoppingToken.IsCancellationRequested)
        {
            await FlushAsync(stoppingToken);
            try
            {
                await MaintainHistoryAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning("Issue history maintenance unavailable ({ErrorType})", ex.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}

using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal sealed class RecyclePreviewEvidence
{
    internal const string CodeSuffix = "recycle-recovery-required";
    internal const string Code = "maintenance.preview." + CodeSuffix;
    internal const string Root = "root";
    internal const string Subject = "preview-recycle";
    internal const string DiscoverySubject = "preview-recycle-discovery";
    internal const string HistoricalSubject = "preview-recycle-historical";
    private const string LegacyVerified = "Recorded recycle inspection targets verified.";
    internal sealed record Failure(string Key, string Message, string Remediation, MaintenanceDiagnosticExample? Example);
    internal bool RootVerified { get; set; }
    internal bool RootAccessible { get; set; }
    internal RecycleReservationReferences? ReservationOwnership { get; set; }
    internal bool Complete { get; set; } = true;
    internal bool PlanningDeferred { get; set; }
    internal string? DiscoveryPosition { get; set; }
    internal HashSet<string> Verified { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> Retired { get; } = new(StringComparer.Ordinal);
    internal List<Failure> Failures { get; } = [];

    private bool VerifiedTarget(string key) => key == Root ? RootVerified : (RootAccessible || RootVerified) && (Verified.Contains(key) || Retired.Contains(key));

    private static OperationalIssueReport ReportFor(OperationalIssue row) => new(row.Code, row.Category, row.Title,
        row.Impact, row.Remediation, row.ArrInstance, row.ClientInstance, row.SubjectType, row.SubjectId, row.Severity, row.Target);

    // Historical diagnostics stored at most five examples. Only a strictly unsampled set identifies every old entry.
    private static (IssueEvidence Evidence, (string Key, MaintenanceDiagnosticExample Example)[] Targets)? LegacyScope(OperationalIssue row)
    {
        if (!row.TryReadVerificationEvidence(out var evidence) || evidence == null) return null;
        if (evidence.Detail == LegacyVerified && evidence.AffectedFiles == 0 && evidence.AffectedTorrents == 0)
            return (evidence, []);
        if (evidence.Files is not { Length: > 0 and < 5 } files || evidence.AffectedFiles != 0
            || evidence.AffectedTorrents != files.Select(f => f.TorrentHash).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count()
            || files.Any(f => string.IsNullOrWhiteSpace(f.LocalPath) || !Path.IsPathFullyQualified(f.LocalPath))) return null;
        try
        {
            var targets = files.Select(f => (RecycleLedger.Key(row.ClientInstance, f.LocalPath!), f)).ToArray();
            return targets.Select(t => t.Item1).Distinct(StringComparer.Ordinal).Count() == targets.Length ? (evidence, targets) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    internal static string DiscoveryKey(string path)
    {
        // Raw listing faults identify an exact directory spelling, not a physical
        // ownership alias. Case-sensitive volumes can contain two distinct names.
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return "discovery:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical)));
    }

    internal static string? DiscoveryPath(OperationalIssue row)
    {
        if (row.SubjectType != DiscoverySubject || !row.TryReadVerificationEvidence(out var evidence)
            || evidence?.Files is not { Length: 1 } files || files[0].LocalPath is not { } path || !Path.IsPathFullyQualified(path)) return null;
        try { return DiscoveryKey(path) == row.SubjectId ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    internal static IEnumerable<string> ExactTargetKeys(OperationalIssue row)
        => row.SubjectType == Subject && row.SubjectId != Root ? [row.SubjectId]
            : row.SubjectType == "preview" && LegacyScope(row) is { } known ? known.Targets.Select(target => target.Key) : [];

    private static bool SelectedLegacy(OperationalIssue row, MaintenancePlan preview)
    {
        var names = row.SubjectId.Split(',');
        if (!names.All(name => Enum.TryParse<MaintenanceOperation>(name, out var op) && preview.Operations.Contains(op))
            || !names.Contains(nameof(MaintenanceOperation.RecycleRetention), StringComparer.Ordinal)) return false;
        // A combined historical issue cannot be retired if another selected operation was skipped or not verified.
        return names.Where(name => name != nameof(MaintenanceOperation.RecycleRetention)).All(name => preview.OperationResults.Any(r =>
            r.Operation == Enum.Parse<MaintenanceOperation>(name) && ClientIdentityQuery.Matches(r.ClientInstanceId, row.ClientInstance)
            && r.State == "ready" && string.IsNullOrEmpty(r.Reason)));
    }

    internal static async Task ObserveAsync(TorrentarrDbContext db, IOperationalIssueReporter issues, MaintenancePlan preview,
        IReadOnlyDictionary<string, RecyclePreviewEvidence> proofs, DateTime started, CancellationToken ct, Func<bool>? operationCurrent = null)
    {
        bool Current() => operationCurrent?.Invoke() != false && DateTime.UtcNow >= started;
        if (preview.CriticalErrors.Count != 0 || !Current()) return;
        var rows = await db.OperationalIssues.AsNoTracking().Where(i => i.Code == Code && i.ResolvedAt == null
            && (i.SubjectType == "preview" || i.SubjectType == Subject || i.SubjectType == DiscoverySubject)).ToListAsync(ct);
        foreach (var (client, proof) in proofs)
        {
            if (!Current()) return;
            var clientRows = rows.Where(row => ClientIdentityQuery.Matches(row.ClientInstance, client)).ToArray();
            var legacy = clientRows.Where(row => row.SubjectType == "preview").ToArray();
            var existing = clientRows.Where(row => row.SubjectType is Subject or DiscoverySubject).ToArray();
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var aliases in MaintenanceCoordinator.GroupPreviewIssues(legacy.Where(row => row.LastObserved < started)))
            {
                if (!Current()) return;
                var scopes = aliases.Select(row => (Row: row, Scope: LegacyScope(row))).ToArray();
                var selected = aliases.All(row => SelectedLegacy(row, preview));
                bool Recovered((OperationalIssue Row, (IssueEvidence Evidence, (string Key, MaintenanceDiagnosticExample Example)[] Targets)? Scope) item)
                    => item.Scope is { } known ? known.Targets.All(target => proof.VerifiedTarget(target.Key))
                        : proof.RootVerified && proof.Complete && proof.Failures.Count == 0;
                if (selected && scopes.All(Recovered))
                {
                    using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                    if (!Current()) return;
                    await issues.ResolveVerifiedAsync(ReportFor(aliases[0]), started, "Verified by maintenance recycle inspection", ct);
                    continue;
                }
                foreach (var (row, scope) in scopes)
                {
                    if (scope is not { } known || known.Targets.Length == 0) continue;
                    var failed = known.Targets.Where(target => proof.Failures.Any(failure => failure.Key == target.Key)).Select(target => target.Key).ToArray();
                    var remaining = known.Targets.Where(target => !selected || !proof.VerifiedTarget(target.Key)).Select(target => target.Example).ToArray();
                    if (remaining.Length == known.Targets.Length && failed.Length == 0) continue;
                    // Reduce only proven old scope. A newly observed overlapping failure advances its watermark, even when evidence is unchanged.
                    var next = known.Evidence with
                    {
                        Files = remaining.Length == 0 ? known.Evidence.Files : remaining,
                        AffectedTorrents = remaining.Select(f => f.TorrentHash).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                        Detail = remaining.Length == 0 ? LegacyVerified : known.Evidence.Detail
                    };
                    var json = JsonSerializer.Serialize(next);
                    var current = db.OperationalIssues.Where(i => i.Id == row.Id && i.ResolvedAt == null && i.LastObserved == row.LastObserved
                        && i.EvidenceJson == row.EvidenceJson);
                    using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                    if (!Current()) return;
                    try
                    {
                        if (failed.Length == 0)
                            await current.ExecuteUpdateAsync(set => set.SetProperty(i => i.EvidenceJson, json), ct);
                        else
                        {
                            var observed = DateTime.UtcNow;
                            if (observed < started) return;
                            if (await current.ExecuteUpdateAsync(set => set.SetProperty(i => i.EvidenceJson, json)
                                .SetProperty(i => i.LastObserved, observed).SetProperty(i => i.Occurrences, i => i.Occurrences + 1), ct) == 1)
                                covered.UnionWith(failed);
                        }
                    }
                    catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or DbUpdateException)
                    { /* Leave the old scope intact; the current failure is reported separately below. */ }
                }
            }
            foreach (var failure in proof.Failures)
            {
                if (!Current()) return;
                // Retain a known old aggregate instead of counting the same exact entry twice.
                if (covered.Contains(failure.Key) && !existing.Any(row => row.SubjectId == failure.Key)) continue;
                var example = failure.Example;
                using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                if (!Current()) return;
                await issues.ReportAsync(new(Code, "automation", failure.Message, failure.Message, failure.Remediation,
                    ClientInstance: client, SubjectType: failure.Key.StartsWith("discovery:", StringComparison.Ordinal) ? DiscoverySubject : Subject, SubjectId: failure.Key, Severity: "warning", Target: "maintenance",
                    Evidence: new IssueEvidence(Operations: [nameof(MaintenanceOperation.RecycleRetention)],
                        AffectedFiles: 0, AffectedTorrents: example?.TorrentHash == null ? 0 : 1,
                        Files: example == null ? [] : [example])), ct);
            }
            foreach (var aliases in MaintenanceCoordinator.GroupPreviewIssues(existing.Where(row => row.LastObserved < started)))
            {
                if (!Current()) return;
                if (aliases.All(row => row.TryReadVerificationEvidence(out _) && proof.VerifiedTarget(row.SubjectId)))
                {
                    using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                    if (!Current()) return;
                    var resolution = aliases[0].SubjectType == DiscoverySubject && proof.Retired.Contains(aliases[0].SubjectId)
                        ? "The directory is no longer in the configured recycle discovery scope; no storage change was performed."
                        : "Verified by maintenance recycle inspection";
                    await issues.ResolveVerifiedAsync(ReportFor(aliases[0]), started, resolution, ct);
                }
            }
        }
    }
}

// A single normalized path index serves all lexical checks in one preview.
// Exclude only the exact receipt key; identical paths with other owners still conflict.
internal sealed class RecycleReservationPathIndex
{
    private readonly Dictionary<string, (string Owner, bool Multiple)> _owners = new(SafeDeletionService.OrphanReferenceComparer);
    private readonly string[] _ordered;
    private static StringComparison Comparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static string Key(string path) => SafeDeletionService.OrphanReferenceKey(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));

    internal RecycleReservationPathIndex(IEnumerable<(string Owner, string Path)> paths, CancellationToken ct)
    {
        foreach (var (owner, path) in paths)
        {
            ct.ThrowIfCancellationRequested();
            var key = Key(path);
            if (!_owners.TryGetValue(key, out var observed)) _owners[key] = (owner, false);
            else if (!observed.Multiple && observed.Owner != owner) _owners[key] = (observed.Owner, true);
        }
        _ordered = _owners.Keys.Order(SafeDeletionService.OrphanReferenceComparer).ToArray();
    }

    internal bool Conflicts(string path, bool directory = false, string? excludeKey = null)
    {
        bool OtherOwner(string key) => _owners.TryGetValue(key, out var owner)
            && (excludeKey == null || owner.Multiple || owner.Owner != excludeKey);
        var key = Key(path);
        for (string? ancestor = key; !string.IsNullOrEmpty(ancestor); ancestor = Path.GetDirectoryName(ancestor))
            if (OtherOwner(ancestor)) return true;
        if (!directory) return false;
        var prefix = Path.EndsInDirectorySeparator(key) ? key : key + Path.DirectorySeparatorChar;
        var position = Array.BinarySearch(_ordered, prefix, SafeDeletionService.OrphanReferenceComparer);
        if (position < 0) position = ~position;
        for (; position < _ordered.Length && _ordered[position].StartsWith(prefix, Comparison); position++)
            if (OtherOwner(_ordered[position])) return true;
        return false;
    }
}

// A recycle entry excludes only its own active key; a terminal receipt at the
// exact active destination is independent, but every other physical path is reserved.
internal sealed class RecycleReservationReferences
{
    private readonly (string Key, string Path)[] _active;
    private readonly string[] _retired;
    private readonly CancellationToken _ct;
    private readonly OrphanReferenceIndex.ReservationSnapshot _snapshot;
    private readonly Lazy<OrphanReferenceIndex?> _all;
    private OrphanReferenceIndex? _lastPreviewIndex;

    internal RecycleReservationReferences(IEnumerable<RecycleEntry> active, IEnumerable<string> retired, CancellationToken ct,
        OrphanReferenceIndex.ReservationSnapshot? snapshot = null)
    {
        _active = active.SelectMany(entry => ActivePaths(entry).Select(path => (entry.Key, path))).ToArray();
        _retired = retired.Distinct(StringComparer.Ordinal).ToArray();
        _ct = ct;
        _snapshot = snapshot ?? new();
        _all = new(() => Build(_active.Select(reservation => reservation.Path).Concat(_retired)));
    }

    internal static IEnumerable<string> ActivePaths(RecycleEntry entry) => (entry.State switch
    {
        "preparing" or "needs-recovery" => new[] { entry.Source, entry.Destination },
        "committed" => [entry.Destination],
        _ => []
    }).Concat(entry.PrivateCopies ?? []).Where(Path.IsPathFullyQualified);

    internal static bool ExactPath(string first, string second) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.Ordinal);

    private OrphanReferenceIndex? Build(IEnumerable<string> paths)
    {
        var reserved = paths.Distinct(StringComparer.Ordinal).ToArray();
        if (reserved.Length == 0) return null;
        var index = new OrphanReferenceIndex(new TorrentInventory(), _ct, reserved, allowSmb: true, snapshot: _snapshot, payloadReservations: reserved);
        if (_snapshot.PreviewBatch && index.IsComplete) _lastPreviewIndex = index;
        return index;
    }

    internal bool CompletePreviewBatch()
    {
        if (!_snapshot.PreviewBatch) return true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        try
        {
            if (_lastPreviewIndex?.RevalidateReservations(checkRetirementFences: false, finalToken: token) == false
                || !_snapshot.CompletePreviewBatch(token)) return false;
            if (_lastPreviewIndex != null)
            {
                if (!_lastPreviewIndex.RevalidateRetirementFences(token)) return false;
            }
            else
            {
                foreach (var fence in _snapshot.RetirementFences)
                {
                    token.ThrowIfCancellationRequested();
                    if (!fence(token)) return false;
                }
            }
            token.ThrowIfCancellationRequested();
            return true;
        }
        catch (OperationCanceledException) when (!_ct.IsCancellationRequested) { return false; }
    }

    internal OrphanReferenceIndex? ForActive(RecycleEntry? entry = null) => entry == null ? _all.Value
        : Build(_active.Where(reservation => reservation.Key != entry.Key).Select(reservation => reservation.Path)
            .Concat(_retired.Where(path => !ExactPath(path, entry.Destination))));

    internal static bool IsSafe(OrphanReferenceIndex? ownership, string path, bool directory, bool inspectPayload = true)
        => ownership == null || ownership.CanRemove(path, directory, inspectPayload: inspectPayload) == true;
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Services;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public partial class TorrentProcessor
{
    private string ContentScanPolicy(TorrentInfo torrent, TorrentConfig? cfg, SharedFileFilterService.View? shared = null)
        => TorrentContentScan.Policy(_config, torrent, cfg, shared);

    private async Task<TorrentContentScan.Scan?> EnsureContentScanAsync(TorrentInfo torrent, ITorrentClient client,
        TorrentConfig? cfg, CancellationToken ct, IReadOnlyList<TorrentFileRecord>? files = null, SharedFileFilterService.View? shared = null, bool requireCurrentProbeRevision = false)
    {
        if (_mediaValidation == null || !TorrentContentScan.Complete(torrent)) return null;
        shared ??= cfg == null ? null : CaptureSharedFilters(cfg);
        if (cfg?.SharedFileFilters.Count > 0 && shared?.Available != true) return null;
        var policy = ContentScanPolicy(torrent, cfg, shared);
        var previous = TorrentContentScan.ReadSettled(_dbContext, torrent, policy, files);
        if (previous is { CheckedAt: not null })
        {
            // Old probe formats are not proof for a new import/rejection action. Do not
            // re-probe already imported historical torrents just because recognition rules changed.
            if (requireCurrentProbeRevision && previous.Files.Any(file => file.Priority > 0 && file.Downloaded
                    && MediaValidationService.RequiresProbe(file.Name) && file.Verdict is "valid" or "invalid"
                    && file.ProbeRevision != TorrentContentScan.CurrentProbeRevision))
            {
                await TorrentContentScan.InvalidateAsync(_dbContext, torrent, previous, ct);
                previous = TorrentContentScan.ReadSettled(_dbContext, torrent, policy, files);
            }
            else
            {
                await ReconcileContentScanIssueAsync(torrent, previous, ct);
                return previous;
            }
        }
        FileFilterMatcher? matcher;
        try { matcher = cfg == null ? null : new FileFilterMatcher(cfg); }
        catch (FileFilterMatcher.PatternException ex) { await ReportPatternHoldAsync(torrent, ex.Message); return null; }
        async Task<bool> Current(CancellationToken token)
        {
            var latest = await client.GetTorrentAsync(torrent.Hash, token);
            return latest != null && !latest.IsAutomationExcluded() && TorrentContentScan.Complete(latest)
                && TorrentInventoryService.MatchesPayloadObservation(torrent, latest) && latest.Category == torrent.Category
                && latest.CompletionOn == torrent.CompletionOn && latest.Size == torrent.Size && latest.ObservedTotalSize == torrent.ObservedTotalSize
                && FilePriorityTargetCurrent(client, torrent);
        }
        try
        {
            var inspectedRoots = new HashSet<string>(SafeDeletionService.OrphanReferenceComparer);
            var scan = await TorrentContentScan.InspectAsync(_dbContext, torrent, client, _mediaValidation, policy,
                name => ResolveReferencedLocalPath(torrent, name, inspectedRoots), name => (matcher?.LocalReason(name), shared?.Match(name)), Current, ct, files, _clock);
            if (scan == null && !_mediaValidation.IsFFprobeAvailable && !_contentProbeUnavailableReported && _issues != null)
            {
                _contentProbeUnavailableReported = true;
                await _issues.ReportAsync(MediaValidationService.ProbeIssue, ct);
            }
            if ((scan ?? TorrentContentScan.ReadSettled(_dbContext, torrent, policy, files)) is { } settled
                && (settled.CheckedAt.HasValue || settled.UpdatedAt != previous?.UpdatedAt))
                await ReconcileContentScanIssueAsync(torrent, settled, ct);
            return scan;
        }
        catch (FileFilterMatcher.PatternException ex) { await ReportPatternHoldAsync(torrent, ex.Message); return null; }
    }

    private const string ContentScanIssueCode = "media.content-scan-unverified";

    private async Task ReconcileContentScanIssueAsync(TorrentInfo torrent, TorrentContentScan.Scan scan, CancellationToken ct)
    {
        if (_issues == null || scan.UnverifiedAt == 0 || !_config.IsOperationCurrent()) return;
        var report = new OperationalIssueReport(ContentScanIssueCode, "automation", "Native media scan could not be verified",
            "A completed native torrent contains media that could not be verified against its current file manifest.",
            "Verify the native torrent's selected files and storage. No deletion or recheck is authorized by this discrepancy alone.",
            ClientInstance: torrent.ClientInstanceId, SubjectType: "torrent", SubjectId: torrent.Hash, Severity: "warning", Target: "maintenance");
        if (scan.CheckedAt is { } checkedAt)
        {
            // Recover even if the worker stopped after saving the checked receipt and before resolving its issue.
            _cache.DiagnosticChanged(torrent.ClientInstanceId, torrent.Hash, ContentScanIssueCode, null);
            ClientIdentityQuery.Prepare(_dbContext);
            if (await _dbContext.OperationalIssues.AsNoTracking().AnyAsync(row => row.ResolvedAt == null && row.Code == ContentScanIssueCode
                    && row.SubjectType == "torrent" && row.SubjectId == torrent.Hash
                    && ClientIdentityQuery.Matches(row.ClientInstance, torrent.ClientInstanceId), ct))
                await _issues.ResolveVerifiedAsync(report, new DateTime(checkedAt, DateTimeKind.Utc), "Native content scan verified", ct);
            return;
        }
        var failures = scan.Files.Where(file => file.UnverifiedObservations >= 2).ToArray();
        if (failures.Length == 0) return;
        var detail = string.Join("; ", failures.Take(5).Select(file => file.ObservedLength is { } length && length != file.Size
            ? $"File {file.Index}: native expected {file.Size} bytes, storage reports {length} bytes"
            : file.UnverifiedReason == "native-version-unavailable" ? $"File {file.Index}: stable native file identity unavailable"
            : $"File {file.Index}: native path or storage evidence unavailable"));
        // The historical-import path intentionally invalidates volatile filter state. Deduplicate
        // independently verified retries against the durable issue as well, not that cache alone.
        ClientIdentityQuery.Prepare(_dbContext);
        var outstanding = await _dbContext.OperationalIssues.AsNoTracking().Where(row => row.ResolvedAt == null && row.Code == ContentScanIssueCode
            && row.SubjectType == "torrent" && row.SubjectId == torrent.Hash
            && ClientIdentityQuery.Matches(row.ClientInstance, torrent.ClientInstanceId)).ToListAsync(ct);
        var scopedDetail = $"Native addition {scan.AddedOn}; {detail}";
        if (outstanding.Any(row => row.TryReadVerificationEvidence(out var evidence) && evidence?.Detail == scopedDetail)) return;
        _logger.LogWarning("Native content scan remains unverified for {Hash}: {Detail}", torrent.Hash, detail);
        await _issues.ReportAsync(report with { Evidence = new(Detail: scopedDetail, AffectedFiles: failures.Length, AffectedTorrents: 1) }, ct);
    }

    internal static bool AllEligibleImportMediaRejected(TorrentContentScan.Scan scan, string arrType)
    {
        var eligible = scan.Files.Where(file => file.Priority > 0 && file.Downloaded && file.LocalExclusion == null
            && file.SharedExclusion == null && ArrImportService.IsImportMedia(file.Name, arrType.ToLowerInvariant())).ToArray();
        return scan.CheckedAt.HasValue && eligible.Length > 0 && eligible.All(file => MediaValidationService.RequiresProbe(file.Name)
            && file.Verdict == "invalid" && file.NativeVersion != null && file.ProbeRevision == TorrentContentScan.CurrentProbeRevision);
    }
}

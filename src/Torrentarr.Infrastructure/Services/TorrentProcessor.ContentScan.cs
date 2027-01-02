using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

public partial class TorrentProcessor
{
    private string ContentScanPolicy(TorrentInfo torrent, TorrentConfig? cfg, SharedFileFilterService.View? shared = null)
    {
        var payload = JsonConvert.SerializeObject(new
        {
            cfg?.FileExtensionAllowlist,
            cfg?.FileNameExclusionRegex,
            cfg?.FolderExclusionRegex,
            cfg?.CaseSensitiveMatches,
            cfg?.AutoDelete,
            cfg?.SharedFileFilters,
            Shared = shared?.Lists.Select(list => new { list.Name, list.Source, list.ContentHash }),
            Mappings = _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.PathMappings
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private async Task<TorrentContentScan.Scan?> EnsureContentScanAsync(TorrentInfo torrent, ITorrentClient client,
        TorrentConfig? cfg, CancellationToken ct, IReadOnlyList<TorrentFileRecord>? files = null, SharedFileFilterService.View? shared = null)
    {
        if (_mediaValidation == null || !TorrentContentScan.Complete(torrent)) return null;
        shared ??= cfg == null ? null : CaptureSharedFilters(cfg);
        if (cfg?.SharedFileFilters.Count > 0 && shared?.Available != true) return null;
        var policy = ContentScanPolicy(torrent, cfg, shared);
        if (TorrentContentScan.ReadChecked(_dbContext, torrent, policy, files) is { } saved) return saved;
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
                name => ResolveReferencedLocalPath(torrent, name, inspectedRoots), name => (matcher?.LocalReason(name), shared?.Match(name)), Current, ct, files);
            if (scan == null && !_mediaValidation.IsFFprobeAvailable && !_contentProbeUnavailableReported && _issues != null)
            {
                _contentProbeUnavailableReported = true;
                await _issues.ReportAsync(MediaValidationService.ProbeIssue, ct);
            }
            return scan;
        }
        catch (FileFilterMatcher.PatternException ex) { await ReportPatternHoldAsync(torrent, ex.Message); return null; }
    }

    internal static bool HasValidScannedContent(TorrentContentScan.Scan scan)
    {
        var eligible = scan.Files.Where(file => !IsIgnoredAuxiliaryFile(file.Name) && file.Downloaded
            && file.Verdict != "not-downloaded" && file.LocalExclusion == null).ToArray();
        // Companion files (subtitles, artwork etc.) must not mask corrupt media.
        if (eligible.Any(file => MediaValidationService.RequiresProbe(file.Name)))
            return eligible.Any(file => file.Verdict == "valid");
        return eligible.Any(file => file.Verdict == "not-media");
    }
}

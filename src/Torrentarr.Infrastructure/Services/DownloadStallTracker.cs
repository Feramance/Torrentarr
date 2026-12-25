using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public sealed class DownloadStallTracker
{
    private sealed record Observation(string Category, long AddedOn, string State, long Downloaded,
        long AmountLeft, long Seen, long Since, long ConfigRevision);
    private readonly ConcurrentDictionary<(string Client, string Hash), Observation> _observations = new();

    internal static long AdditionalGraceSeconds(TorrentInfo torrent, ArrInstanceConfig? arr, int delay)
        => IsMetadata(torrent) ? (arr?.Torrent.MetadataStallMinutes ?? 0) * 60L
            : arr?.Torrent.ResetStallOnDownloadProgress == true ? Math.Max(0, delay) * 60L : 0;

    internal static bool IsMetadata(TorrentInfo torrent)
        => string.Equals(torrent.State, "metaDL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(torrent.State, "forcedMetaDL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(torrent.State, "metadata", StringComparison.OrdinalIgnoreCase);

    internal static long? ObserveDeadline(TorrentarrDbContext db, TorrentClientInstanceConfig? client,
        TorrentInfo torrent, long now, long resumedAt, long duration, bool additional)
    {
        if (!db.Database.IsSqlite()) return null;
        if (!PersistedTorrentTimers.IsFresh(torrent, now, client?.TorrentScanIntervalSeconds ?? 30)
            || torrent.ObservedAtUnixSeconds <= resumedAt) return null;
        var observedAt = torrent.ObservedAtUnixSeconds;
        var metadata = IsMetadata(torrent);
        if (torrent.Progress >= 1 || !SeedingService.HasConsistentRemovalProgress(torrent, TorrentRemovalIntent.StalledDownload))
            return null;
        if (additional && !metadata && torrent.ObservedDownloaded is not >= 0)
            return null;
        var nativeReference = metadata ? torrent.AddedOn : torrent.LastActivity;
        var native = nativeReference > 0 && nativeReference <= observedAt;
        if (!additional && !native && !CanObserveBaseFallback(torrent)) return null;
        var reference = native ? Math.Max(Math.Max(nativeReference, torrent.AddedOn), resumedAt) : 0;
        var kind = additional ? metadata ? PersistedTorrentTimers.MetadataObservation : PersistedTorrentTimers.DownloadObservation
            : native ? PersistedTorrentTimers.Download : PersistedTorrentTimers.DownloadBaseObservation;
        if (!additional && native && !metadata)
        {
            var previous = db.TorrentTimers.AsNoTracking().SingleOrDefault(t => t.Client == torrent.ClientInstanceId.ToUpperInvariant()
                && t.Hash == torrent.Hash.ToUpperInvariant() && t.AddedOn == torrent.AddedOn && t.Kind == PersistedTorrentTimers.DownloadBaseObservation);
            if (previous is { StartedAtUtc: > 0 })
            {
                var fallbackEvidence = PersistedTorrentTimers.Evidence(client, torrent, (false, true), (torrent.Downloaded, torrent.ObservedDownloaded.HasValue), (torrent.AmountLeft, torrent.ObservedAmountLeft.HasValue), (0L, true), (resumedAt, true));
                if (reference > previous.StartedAtUtc || CanObserveBaseFallback(torrent)
                    && (PersistedTorrentTimers.HasPositiveEvidenceChange(previous.Evidence, fallbackEvidence) || previous.Category != CategoryPathHelper.NormalizeCategory(torrent.Category)))
                    PersistedTorrentTimers.Forget(db, torrent, observedAt, PersistedTorrentTimers.DownloadBaseObservation);
                else if (CanObserveBaseFallback(torrent))
                    PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.DownloadBaseObservation, fallbackEvidence,
                        observedAt, observedAt, duration, resumedAt);
            }
        }
        return PersistedTorrentTimers.Observe(db, torrent, kind,
            PersistedTorrentTimers.Evidence(client, torrent, (metadata, true), (torrent.Downloaded, torrent.ObservedDownloaded.HasValue),
                (torrent.AmountLeft, torrent.ObservedAmountLeft.HasValue), (reference, native || !additional), (resumedAt, true)),
            observedAt, additional || !native ? observedAt : reference, duration, additional && native ? reference : resumedAt)?.ExpiresAtUtc;
    }

    // When the native last-activity timestamp is not available, only verified stalled payload observations can start a base clock.
    internal static bool CanObserveBaseFallback(TorrentInfo torrent)
        => !IsMetadata(torrent) && !torrent.IsAutomationExcluded() && !torrent.SuperSeeding
            && !TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused) && torrent.Progress is >= 0 and < 1
            && torrent.HasObservedCategory && !string.IsNullOrEmpty(torrent.SavePath) && !string.IsNullOrEmpty(torrent.ContentPath)
            && torrent.ObservedDownloaded is >= 0 && torrent.AmountLeft > 0 && torrent.ReportedDownloadSpeed == 0
            && (string.Equals(torrent.State, "stalledDL", StringComparison.OrdinalIgnoreCase)
                || string.Equals(torrent.State, "downloading", StringComparison.OrdinalIgnoreCase) && torrent.ReportedAvailability is >= 0 and < 1);

    internal static void Reset(TorrentarrDbContext db, TorrentInfo torrent, long observedAt)
        => PersistedTorrentTimers.Forget(db, torrent, observedAt, PersistedTorrentTimers.Download,
            PersistedTorrentTimers.DownloadBaseObservation, PersistedTorrentTimers.MetadataObservation, PersistedTorrentTimers.DownloadObservation);

    internal static void ResetAdditional(TorrentarrDbContext db, TorrentInfo torrent, long observedAt)
        => PersistedTorrentTimers.Forget(db, torrent, observedAt,
            PersistedTorrentTimers.MetadataObservation, PersistedTorrentTimers.DownloadObservation);

    internal (long Seconds, bool Progress) Observe(TorrentInfo torrent, bool stalled, long now,
        int gapSeconds, long configRevision, long resumedAt = 0)
    {
        var key = (torrent.ClientInstanceId.ToUpperInvariant(), torrent.Hash.ToUpperInvariant());
        if (!stalled || torrent.AddedOn <= 0 || now <= resumedAt)
        {
            _observations.TryRemove(key, out _);
            return (0, false);
        }

        var next = new Observation(torrent.Category, torrent.AddedOn, torrent.State, torrent.Downloaded,
            torrent.AmountLeft, now, now, configRevision);
        var progress = false;
        var observation = _observations.AddOrUpdate(key, next, (_, previous) =>
        {
            var continuous = previous.ConfigRevision == configRevision && previous.Category == next.Category
                && previous.AddedOn == next.AddedOn && previous.State == next.State
                && previous.Since > resumedAt && now >= previous.Seen && now - previous.Seen <= gapSeconds;
            progress = continuous && next.Downloaded > previous.Downloaded
                && next.AmountLeft >= 0 && next.AmountLeft < previous.AmountLeft;
            if (!continuous || progress || next.Downloaded < previous.Downloaded || next.AmountLeft > previous.AmountLeft)
                return next;
            return next with { Since = previous.Since };
        });
        return (now - observation.Since, progress);
    }

    internal void InvalidateClient(string clientId)
    {
        var normalized = clientId.ToUpperInvariant();
        foreach (var entry in _observations)
            if (entry.Key.Client == normalized)
                _observations.TryRemove(entry);
    }

    internal void ForgetMissing(string clientId, string? category, IReadOnlyList<TorrentInfo> torrents)
    {
        if (_observations.IsEmpty) return;
        var normalized = clientId.ToUpperInvariant();
        var present = torrents.Select(t => t.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _observations)
            if (entry.Key.Client == normalized && !present.Contains(entry.Key.Hash)
                && (category == null || CategoryPathHelper.CategoryEquals(entry.Value.Category, category)))
                _observations.TryRemove(entry);
    }

}

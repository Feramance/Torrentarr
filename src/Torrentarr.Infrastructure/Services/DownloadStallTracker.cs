using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;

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
        => torrent.State.Equals("metaDL", StringComparison.OrdinalIgnoreCase)
            || torrent.State.Equals("forcedMetaDL", StringComparison.OrdinalIgnoreCase)
            || torrent.State.Equals("metadata", StringComparison.OrdinalIgnoreCase);

    internal static long? ObserveDeadline(TorrentarrDbContext db, TorrentClientInstanceConfig? client,
        TorrentInfo torrent, long now, long resumedAt, long duration, bool additional)
    {
        if (!db.Database.IsSqlite()) return null;
        if (additional && PendingAdditionalStallReset.IsPending(db, torrent.ClientInstanceId)) return null;
        if (!PersistedTorrentTimers.IsFresh(torrent, now, client?.TorrentScanIntervalSeconds ?? 30)
            || torrent.ObservedAtUnixSeconds <= resumedAt) return null;
        var observedAt = torrent.ObservedAtUnixSeconds;
        var metadata = IsMetadata(torrent);
        var reference = Math.Max(metadata ? torrent.AddedOn : torrent.LastActivity, resumedAt);
        var kind = !additional ? PersistedTorrentTimers.Download : metadata
            ? PersistedTorrentTimers.MetadataObservation : PersistedTorrentTimers.DownloadObservation;
        return PersistedTorrentTimers.Observe(db, torrent, kind,
            PersistedTorrentTimers.Evidence(client, torrent, metadata, torrent.Downloaded, torrent.AmountLeft,
                reference, resumedAt), observedAt, additional ? observedAt : reference, duration, resumedAt)?.ExpiresAtUtc;
    }

    internal static void Reset(TorrentarrDbContext db, TorrentInfo torrent, long observedAt)
        => PersistedTorrentTimers.Forget(db, torrent, observedAt, PersistedTorrentTimers.Download,
            PersistedTorrentTimers.MetadataObservation, PersistedTorrentTimers.DownloadObservation);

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

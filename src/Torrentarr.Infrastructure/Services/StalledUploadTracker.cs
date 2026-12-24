using System.Collections.Concurrent;
using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Process-lifetime clock of when each torrent was first seen in qBittorrent
/// <c>stalledUP</c>. Matches qBitrr <c>_stalled_up_since</c> (5.14.4), keyed by
/// qBit instance + hash so two clients cannot share or reset each other's clock.
/// Must be a singleton — a scoped <see cref="SeedingService"/> would reset every cycle.
/// </summary>
public sealed class StalledUploadTracker
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _since = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (long AddedOn, long Uploaded, DateTimeOffset Since, DateTimeOffset Last)> _disconnected
        = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;
    internal DateTimeOffset UtcNow => _time.GetUtcNow();

    public StalledUploadTracker()
        : this(TimeProvider.System)
    {
    }

    public StalledUploadTracker(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>
    /// Record or clear the first time this instance+hash was seen in stalled upload.
    /// Returns the stamp, or null when the torrent is not currently stalled.
    /// Queued, paused, stopped, forced, and actively uploading states reset the clock.
    /// </summary>
    public DateTimeOffset? Touch(string? instanceName, string? hash, bool isStalledUpload)
    {
        var key = Key(instanceName, hash);
        if (key == null)
            return null;

        if (!isStalledUpload)
        {
            _since.TryRemove(key, out _);
            return null;
        }

        return _since.GetOrAdd(key, _ => _time.GetUtcNow());
    }

    /// <summary>
    /// True when qBitrr-style observed stalledUP duration is at least <paramref name="limitSeconds"/>.
    /// The first stalled loop never meets the limit (elapsed is ~0).
    /// </summary>
    public bool IdleMeets(string? instanceName, string? hash, int limitSeconds)
    {
        if (limitSeconds <= 0)
            return false;
        var key = Key(instanceName, hash);
        if (key == null || !_since.TryGetValue(key, out var since))
            return false;
        return (_time.GetUtcNow() - since).TotalSeconds >= limitSeconds;
    }

    public void Clear()
    {
        _since.Clear();
        _disconnected.Clear();
    }

    internal void ForgetDisconnected(string instanceName, string hash)
    {
        if (Key(instanceName, hash) is { } key) _disconnected.TryRemove(key, out _);
    }

    internal void ForgetDisconnected(string instanceName)
    {
        var prefix = instanceName + "\0";
        foreach (var key in _disconnected.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            _disconnected.TryRemove(key, out _);
    }

    internal static bool HasVerifiedIdlePayload(TorrentInfo torrent) => torrent.Progress == 1
        && torrent.ObservedAmountLeft == 0 && torrent.ReportedUploadSpeed == 0;

    internal void Touch(TorrentInfo torrent)
    {
        if (SeedingService.IsStalledUploadState(torrent.State) && HasVerifiedIdlePayload(torrent))
            Touch(torrent.ClientInstanceId, torrent.Hash, true);
        else if (DefinitelyInterruptsUpload(torrent, torrent.State, legacy: true))
            Touch(torrent.ClientInstanceId, torrent.Hash, false);
    }

    internal static bool CanObserveDisconnected(TorrentInfo torrent, string state)
        => HasVerifiedIdlePayload(torrent) && torrent.AddedOn > 0
            && (SeedingService.IsStalledUploadState(state) || state.Equals("uploading", StringComparison.OrdinalIgnoreCase)
                || state.Equals("seeding", StringComparison.OrdinalIgnoreCase))
            && !torrent.SuperSeeding && !torrent.IsAutomationExcluded()
            && torrent.ObservedConnectedSeeds == 0 && torrent.ObservedConnectedLeechers == 0
            && torrent.ObservedUploaded is >= 0;

    // Missing counters or an unknown state withhold an observation; they do not prove an interruption.
    internal static bool DefinitelyInterruptsUpload(TorrentInfo torrent, string state, bool legacy = false)
    {
        state ??= "";
        var eligibleState = SeedingService.IsStalledUploadState(state)
            || !legacy && (state.Equals("uploading", StringComparison.OrdinalIgnoreCase) || state.Equals("seeding", StringComparison.OrdinalIgnoreCase));
        var knownState = SeedingService.IsUploadingState(state) || SeedingService.IsDownloadingState(state)
            || SeedingService.IsStoppedState(state) || state.StartsWith("checking", StringComparison.OrdinalIgnoreCase)
            || state.Equals("error", StringComparison.OrdinalIgnoreCase) || state.Equals("missingFiles", StringComparison.OrdinalIgnoreCase);
        return knownState && !eligibleState || torrent.SuperSeeding || torrent.IsAutomationExcluded()
            || torrent.AmountLeft > 0 || torrent.Progress is > 0 and < 1
            || torrent.UploadSpeed > 0 || torrent.ObservedConnectedSeeds > 0 || torrent.ObservedConnectedLeechers > 0;
    }

    internal TimeSpan? ObserveDisconnected(TorrentInfo torrent, IReadOnlyList<TorrentTracker>? trackers, TimeSpan maximumGap,
        string? stateOverride = null)
    {
        var key = Key(torrent.ClientInstanceId, torrent.Hash);
        if (key == null) return null;
        if (!CanObserveDisconnected(torrent, stateOverride ?? torrent.State) || trackers == null || MaintenanceRecovery.HealthyTracker(trackers))
        {
            if (DefinitelyInterruptsUpload(torrent, stateOverride ?? torrent.State)
                || trackers != null && MaintenanceRecovery.HealthyTracker(trackers))
                _disconnected.TryRemove(key, out _);
            return null;
        }
        var now = _time.GetUtcNow();
        var uploaded = torrent.ObservedUploaded!.Value;
        var observation = _disconnected.AddOrUpdate(key, _ => (torrent.AddedOn, uploaded, now, now), (_, previous) =>
            previous.AddedOn == torrent.AddedOn && previous.Uploaded == uploaded && now >= previous.Last && now - previous.Last <= maximumGap
                ? (torrent.AddedOn, uploaded, previous.Since, now)
                : (torrent.AddedOn, uploaded, now, now));
        return observation.Last - observation.Since;
    }

    public void Evict(string? instanceName, params string?[] hashes)
    {
        foreach (var hash in hashes)
        {
            var key = Key(instanceName, hash);
            if (key != null)
            {
                _since.TryRemove(key, out _);
                _disconnected.TryRemove(key, out _);
            }
        }
    }

    public void Evict(string? instanceName, IEnumerable<string> hashes)
    {
        foreach (var hash in hashes)
            Evict(instanceName, hash);
    }

    private static string? Key(string? instanceName, string? hash)
    {
        if (string.IsNullOrEmpty(hash))
            return null;
        return $"{instanceName ?? ""}\0{hash}";
    }
}

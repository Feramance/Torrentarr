using Torrentarr.Core.Configuration;

namespace Torrentarr.Core.Services;

/// <summary>Per-client (or shared-storage) deadlines owned by one processing loop.</summary>
public sealed class TorrentScanSchedule(TimeProvider clock, IEqualityComparer<string>? comparer = null)
{
    private readonly Dictionary<string, DateTimeOffset> _next = new(comparer ?? StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deferred = new(comparer ?? StringComparer.OrdinalIgnoreCase);
    private long _revision = -1;

    private DateTimeOffset? _fullRecoveryAt;
    public bool RecoveryPending { get; private set; }
    public bool FullRecoveryRequired => _fullRecoveryAt is { } at && at <= clock.GetUtcNow();

    public void RequireFullRecovery(TimeSpan? delay = null)
    {
        RecoveryPending = true;
        _fullRecoveryAt = clock.GetUtcNow() + (delay ?? TimeSpan.Zero);
    }

    public void AwaitRecoveryTargets()
    {
        RecoveryPending = true;
        _fullRecoveryAt = null;
    }

    public void CompleteRecovery(bool full)
    {
        if (full)
        {
            RecoveryPending = false;
            _fullRecoveryAt = null;
        }
        else if (RecoveryPending && _fullRecoveryAt == null && _deferred.Count == 0) RequireFullRecovery();
    }

    public static Dictionary<string, int> Intervals(TorrentarrConfig config) => config.GetAllTorrentClients()
        .Where(pair => !pair.Value.Disabled).ToDictionary(pair => pair.Key, pair => pair.Value.TorrentScanIntervalSeconds, StringComparer.OrdinalIgnoreCase);

    public void Reset()
    {
        _next.Clear();
        _deferred.Clear();
        if (RecoveryPending) RequireFullRecovery();
    }

    public void RetryDeferred(Exception error, ISet<string> due)
        => RetryDeferred(TorrentProcessingDeferredException.ClientIdsFrom(error), due);

    public void RetryDeferred(IEnumerable<string> clientIds, ISet<string> due)
    {
        // Only a client in this scan can acquire expedited retry priority.
        var keys = clientIds.Where(due.Contains).ToArray();
        due.ExceptWith(keys);
        var retry = clock.GetUtcNow().AddSeconds(5);
        foreach (var key in keys)
            if (_next.ContainsKey(key))
            {
                _deferred.Add(key);
                _next[key] = retry;
            }
    }

    public HashSet<string> TakeDue(IReadOnlyDictionary<string, int> intervals, long revision)
        => TakeDue(intervals, revision, out _);

    public HashSet<string> TakeDue(IReadOnlyDictionary<string, int> intervals, long revision, out bool fullRecovery)
        => TakeDue(intervals, revision, deferredOnly: false, out fullRecovery);

    public HashSet<string> TakeDeferredDue(IReadOnlyDictionary<string, int> intervals, long revision)
        => TakeDue(intervals, revision, deferredOnly: true, out _);

    private HashSet<string> TakeDue(IReadOnlyDictionary<string, int> intervals, long revision, bool deferredOnly, out bool fullRecovery)
    {
        if (_revision != revision) { Reset(); _revision = revision; }
        foreach (var key in _next.Keys.Where(key => !intervals.ContainsKey(key)).ToList())
        {
            _next.Remove(key);
            _deferred.Remove(key);
        }
        var now = clock.GetUtcNow();
        var verifyFull = !deferredOnly && _fullRecoveryAt is { } recoveryAt && recoveryAt <= now;
        fullRecovery = verifyFull;
        var due = intervals.Keys.Where(key => (!deferredOnly || _deferred.Contains(key))
            && (verifyFull || !_next.TryGetValue(key, out var at) || at <= now)).ToHashSet(_next.Comparer);
        foreach (var key in due)
        {
            _deferred.Remove(key);
            _next[key] = now.AddSeconds(intervals[key]);
        }
        return due;
    }

    public TimeSpan? DeferredDelay
    {
        get
        {
            if (_deferred.Count == 0) return null;
            var delay = _deferred.Min(key => _next[key]) - clock.GetUtcNow();
            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }
    }

    public void Complete(IEnumerable<string> keys, IReadOnlyDictionary<string, int> intervals)
    {
        var now = clock.GetUtcNow();
        foreach (var key in keys)
        {
            if (!_next.TryGetValue(key, out var at) || at > now) continue;
            var interval = TimeSpan.FromSeconds(intervals[key]);
            // Skip missed ticks instead of starting overlapping or catch-up scans.
            _next[key] = at + interval * ((now - at).Ticks / interval.Ticks + 1);
        }
    }

    public TimeSpan Delay
    {
        get
        {
            if (_next.Count == 0) return TimeSpan.FromSeconds(30);
            var next = _next.Values.Min();
            if (_fullRecoveryAt is { } full && full < next) next = full;
            var delay = next - clock.GetUtcNow();
            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }
    }
}

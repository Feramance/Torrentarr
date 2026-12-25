namespace Torrentarr.Infrastructure.Services;

/// <summary>Bounded fixed-window per-address admission shared by local authentication endpoints.</summary>
internal sealed class AuthenticationRateLimiter(int maxAttempts, TimeProvider? clock = null)
{
    internal const int Capacity = 4096;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, long StartedAt)> _windows = new();
    private readonly object _sync = new();

    public bool TryAcquire(string key)
    {
        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            // Windows begin in timestamp order. Expiry is amortized O(1), with a single bounded
            // queue node per active address; repeated attempts cannot grow the queue or extend a window.
            while (_windows.TryPeek(out var oldest) && _clock.GetElapsedTime(oldest.StartedAt, now) > Window)
            {
                _windows.Dequeue();
                _attempts.Remove(oldest.Key);
            }

            if (_attempts.TryGetValue(key, out var count))
            {
                if (count >= maxAttempts) return false;
                _attempts[key] = count + 1;
                return true;
            }

            // Do not evict an active address or unlock a throttled address under IP rotation.
            if (_attempts.Count >= Capacity) return false;
            _attempts.Add(key, 1);
            _windows.Enqueue((key, now));
            return true;
        }
    }
}

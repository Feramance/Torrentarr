namespace Torrentarr.Infrastructure.Services;

/// <summary>Unauthenticated forced metadata refreshes are limited to 6 requests per 15 minutes per client.</summary>
public static class MetaForceRateLimiter
{
    private static AuthenticationRateLimiter _attempts = new(6);

    public static bool TryAcquire(string key) => Volatile.Read(ref _attempts).TryAcquire(key);

    internal static void ResetForTests(TimeProvider? clock = null) =>
        Interlocked.Exchange(ref _attempts, new AuthenticationRateLimiter(6, clock));
}

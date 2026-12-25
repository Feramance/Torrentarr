namespace Torrentarr.Infrastructure.Services;

/// <summary>Per-IP rate limiter for login endpoint: 10 attempts per 15 minutes.</summary>
public static class LoginRateLimiter
{
    private static readonly AuthenticationRateLimiter Attempts = new(10);
    public static bool TryAcquire(string key) => Attempts.TryAcquire(key);
}

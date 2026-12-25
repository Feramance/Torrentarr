namespace Torrentarr.Infrastructure.Services;

/// <summary>Per-IP rate limiter for set-password endpoint to mitigate brute-force of setup token.</summary>
public static class SetPasswordRateLimiter
{
    private static readonly AuthenticationRateLimiter Attempts = new(5);
    public static bool TryAcquire(string key) => Attempts.TryAcquire(key);
}

using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class AuthenticationRateLimiterTests
{
    [Fact]
    public void PublicEndpointLimitsRemainIndependent()
    {
        var key = Guid.NewGuid().ToString("N");
        for (var i = 0; i < 10; i++) Assert.True(LoginRateLimiter.TryAcquire(key));
        Assert.False(LoginRateLimiter.TryAcquire(key));
        for (var i = 0; i < 5; i++) Assert.True(SetPasswordRateLimiter.TryAcquire(key));
        Assert.False(SetPasswordRateLimiter.TryAcquire(key));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public void RotatingAddressesCannotAdmitUnboundedWindowsOrEvictActiveThrottle(int maxAttempts)
    {
        var clock = new TestClock();
        var limiter = new AuthenticationRateLimiter(maxAttempts, clock);
        const string exhausted = "2001:db8:f00d::1";
        for (var i = 0; i < maxAttempts; i++) Assert.True(limiter.TryAcquire(exhausted));
        Assert.False(limiter.TryAcquire(exhausted));

        clock.Elapsed += TimeSpan.FromMinutes(1);
        var admitted = Enumerable.Range(1, AuthenticationRateLimiter.Capacity * 2)
            .Count(i => limiter.TryAcquire($"2001:db8:{i:x}::2"));
        Assert.Equal(AuthenticationRateLimiter.Capacity - 1, admitted);
        Assert.False(limiter.TryAcquire(exhausted));
        // Existing addresses remain usable up to their original limit while capacity is full.
        Assert.True(limiter.TryAcquire("2001:db8:1::2"));
        Assert.False(limiter.TryAcquire("2001:db8:ffff::3"));

        clock.Elapsed += TimeSpan.FromMinutes(14);
        Assert.False(limiter.TryAcquire(exhausted)); // Existing exact 15-minute boundary remains throttled.
        Assert.False(limiter.TryAcquire("2001:db8:ffff::3"));
        clock.Elapsed += TimeSpan.FromTicks(1);
        Assert.True(limiter.TryAcquire("2001:db8:ffff::3"));
        Assert.False(limiter.TryAcquire("2001:db8:ffff::4")); // The other windows are still active.
        clock.Elapsed += TimeSpan.FromMinutes(1);
        Assert.True(limiter.TryAcquire("2001:db8:ffff::4"));
        for (var i = 0; i < maxAttempts; i++) Assert.True(limiter.TryAcquire(exhausted));
        Assert.False(limiter.TryAcquire(exhausted));
    }

    [Fact]
    public void ConcurrentAdmissionNeverExceedsPerAddressOrGlobalCapacity()
    {
        var limiter = new AuthenticationRateLimiter(5, new TestClock());
        var admitted = 0;
        Parallel.For(0, 100, _ =>
        {
            if (limiter.TryAcquire("2001:db8:f00d::1")) Interlocked.Increment(ref admitted);
        });
        Assert.Equal(5, admitted);
        admitted = 0;
        Parallel.For(0, AuthenticationRateLimiter.Capacity * 2, i =>
        {
            if (limiter.TryAcquire($"2001:db8:{i:x}::2")) Interlocked.Increment(ref admitted);
        });
        Assert.Equal(AuthenticationRateLimiter.Capacity - 1, admitted);
        Assert.False(limiter.TryAcquire("2001:db8:f00d::1"));
    }

    private sealed class TestClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }
}

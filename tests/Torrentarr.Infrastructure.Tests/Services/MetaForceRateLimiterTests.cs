using FluentAssertions;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class MetaForceRateLimiterTests : IDisposable
{
    public MetaForceRateLimiterTests() => MetaForceRateLimiter.ResetForTests();

    public void Dispose() => MetaForceRateLimiter.ResetForTests();

    [Fact]
    public void TryAcquire_AllowsSixThenRejects()
    {
        for (var i = 0; i < 6; i++)
            MetaForceRateLimiter.TryAcquire("meta-force:test").Should().BeTrue();

        MetaForceRateLimiter.TryAcquire("meta-force:test").Should().BeFalse();
        MetaForceRateLimiter.TryAcquire("meta-force:other").Should().BeTrue();
    }

    [Fact]
    public void FullCapacityRecoversAtTheOriginalWindowExpiryWithoutEvictingActiveKeys()
    {
        var clock = new TestClock();
        MetaForceRateLimiter.ResetForTests(clock);
        const string exhausted = "meta-force:2001:db8:f00d::1";
        for (var i = 0; i < 6; i++) Assert.True(MetaForceRateLimiter.TryAcquire(exhausted));
        clock.Elapsed += TimeSpan.FromMinutes(1);
        for (var i = 1; i < AuthenticationRateLimiter.Capacity; i++)
            Assert.True(MetaForceRateLimiter.TryAcquire($"meta-force:2001:db8:{i:x}::2"));
        Assert.False(MetaForceRateLimiter.TryAcquire(exhausted));
        Assert.False(MetaForceRateLimiter.TryAcquire("meta-force:2001:db8:ffff::3"));

        clock.Elapsed += TimeSpan.FromMinutes(14);
        Assert.False(MetaForceRateLimiter.TryAcquire(exhausted));
        Assert.False(MetaForceRateLimiter.TryAcquire("meta-force:2001:db8:ffff::3"));
        clock.Elapsed += TimeSpan.FromTicks(1);
        Assert.True(MetaForceRateLimiter.TryAcquire("meta-force:2001:db8:ffff::3"));
        Assert.False(MetaForceRateLimiter.TryAcquire("meta-force:2001:db8:ffff::4"));

        clock.Elapsed += TimeSpan.FromMinutes(1);
        Assert.True(MetaForceRateLimiter.TryAcquire("meta-force:2001:db8:ffff::4"));
        for (var i = 0; i < 6; i++) Assert.True(MetaForceRateLimiter.TryAcquire(exhausted));
        Assert.False(MetaForceRateLimiter.TryAcquire(exhausted));
    }

    [Fact]
    public void RotatingAddressesCannotAdmitUnboundedMetadataRefreshWindows()
    {
        const string exhausted = "meta-force:2001:db8:f00d::1";
        for (var i = 0; i < 6; i++) Assert.True(MetaForceRateLimiter.TryAcquire(exhausted));
        Assert.False(MetaForceRateLimiter.TryAcquire(exhausted));

        var admitted = Enumerable.Range(1, 8192).Count(i => MetaForceRateLimiter.TryAcquire($"meta-force:2001:db8:{i:x}::2"));
        Assert.Equal(4095, admitted);
        Assert.False(MetaForceRateLimiter.TryAcquire(exhausted));
        Assert.True(MetaForceRateLimiter.TryAcquire("meta-force:2001:db8:1::2"));
        Assert.False(MetaForceRateLimiter.TryAcquire("meta-force:2001:db8:ffff::3"));
    }

    private sealed class TestClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }
}

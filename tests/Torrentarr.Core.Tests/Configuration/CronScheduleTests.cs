using System.Globalization;
using FluentAssertions;
using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public sealed class CronScheduleTests
{
    [Theory]
    [InlineData("* * * * *", "2026-12-14T17:30:00.0004321Z", "2026-12-14T17:31:00Z")]
    [InlineData("0 0 29 2 *", "2096-03-01T00:00:00Z", "2104-02-29T00:00:00Z")]
    [InlineData("0 0 29 2 4", "2024-02-29T00:00:00Z", "2052-02-29T00:00:00Z")]
    [InlineData("*/15 * * * *", "2026-12-14T18:30:00+01:00", "2026-12-14T17:45:00Z")]
    [InlineData("15 3 * * 7", "2026-12-13T03:15:00Z", "2026-12-20T03:15:00Z")]
    [InlineData("0 3 30 2 *", "2026-12-14T17:30:00Z", null)]
    [InlineData("59 23 * * *", "9999-12-31T23:59:00Z", null)]
    public void NextReturnsTheNextExactUtcOccurrence(string schedule, string instant, string? expected)
    {
        var from = DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture);
        DateTimeOffset? expectedNext = expected == null ? null : DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture);

        var next = CronSchedule.Next(schedule, from);

        next.Should().Be(expectedNext);
        if (next.HasValue) CronSchedule.Matches(schedule, next.Value.UtcDateTime).Should().BeTrue();
    }
}

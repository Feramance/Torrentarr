using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class WorkerIssueRepairProgressTests
{
    [Theory]
    [InlineData("search")]
    [InlineData("torrent")]
    public void FreshRunningCycleAfterFailureShowsCheckingWithoutResolving(string kind)
    {
        var config = new TorrentarrConfig();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IOperationalIssueReporter>(), config, NullLogger<OperationalIssueMonitor>.Instance);
        var now = DateTimeOffset.UtcNow;
        var started = now.AddMinutes(-20);
        var loop = new WorkerLoopProgress("Running", started);
        var issue = Failure(kind, started.AddSeconds(-1));
        var state = new ProcessStatus
        {
            Name = "fixture",
            IsAlive = true,
            ConfigRevision = config.LatestRevision,
            LastHeartbeat = now.AddSeconds(-1).UtcDateTime,
            Search = kind == "search" ? loop : null,
            Torrent = kind == "torrent" ? loop : null
        };

        var progress = monitor.RepairProgress(issue, state, now);
        progress!.State.Should().Be("checking");
        progress.LastAttemptAt.Should().Be(started);
        issue.ResolvedAt.Should().BeNull();
        issue.Severity.Should().Be("error");
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("dead")]
    [InlineData("restarting")]
    [InlineData("wrong worker")]
    [InlineData("old revision")]
    [InlineData("stale heartbeat")]
    [InlineData("future heartbeat")]
    [InlineData("sleeping")]
    [InlineData("failed")]
    [InlineData("completed")]
    [InlineData("earlier cycle")]
    [InlineData("expired cycle")]
    [InlineData("heartbeat before cycle")]
    [InlineData("other loop")]
    public void NoCheckingWithoutEvidenceOfANewerActiveCurrentCycle(string observation)
    {
        var config = new TorrentarrConfig();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IOperationalIssueReporter>(), config, NullLogger<OperationalIssueMonitor>.Instance);
        var now = DateTimeOffset.UtcNow;
        var loop = new WorkerLoopProgress("Running", now.AddSeconds(-5));
        var issue = Failure("search", now.AddSeconds(-10));
        var state = new ProcessStatus
        {
            Name = "fixture",
            IsAlive = true,
            ConfigRevision = config.LatestRevision,
            LastHeartbeat = now.AddSeconds(-1).UtcDateTime,
            Search = loop
        };
        switch (observation)
        {
            case "unavailable": state.LastHeartbeat = null; break;
            case "dead": state.IsAlive = false; break;
            case "restarting": state.RestartRequested = true; break;
            case "wrong worker": state.Name = "sibling"; break;
            case "old revision": state.ConfigRevision--; break;
            case "stale heartbeat": state.LastHeartbeat = now.AddSeconds(-15).UtcDateTime; break;
            case "future heartbeat": state.LastHeartbeat = now.AddSeconds(1).UtcDateTime; break;
            case "sleeping": state.Search = loop with { Phase = "Sleeping", WakeAt = now.AddMinutes(1) }; break;
            case "failed": state.Search = loop with { Phase = "Error" }; break;
            case "completed": state.Search = loop with { LastSuccess = now.AddSeconds(-2) }; break;
            case "earlier cycle": issue.LastObserved = loop.StartedAt.UtcDateTime; break;
            case "expired cycle":
                state.Search = loop with { StartedAt = now - WorkerLoopProgress.CycleTimeout - TimeSpan.FromSeconds(1) };
                issue.LastObserved = state.Search.StartedAt.AddSeconds(-1).UtcDateTime;
                break;
            case "heartbeat before cycle": state.LastHeartbeat = loop.StartedAt.AddSeconds(-1).UtcDateTime; break;
            case "other loop": state.Torrent = loop; state.Search = null; break;
        }

        monitor.RepairProgress(issue, state, now).Should().BeNull();
        issue.ResolvedAt.Should().BeNull();
    }

    private static OperationalIssue Failure(string loop, DateTimeOffset failedAt) => new()
    {
        Code = $"worker.{loop}",
        ArrInstance = "fixture",
        SubjectType = "loop",
        SubjectId = loop,
        LastObserved = failedAt.UtcDateTime,
        Severity = "error"
    };
}

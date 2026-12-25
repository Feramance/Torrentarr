using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class ImportIssueRepairProgressTests
{
    [Theory]
    [InlineData("import.preflight", 30, "waiting")]
    [InlineData("import.preflight", null, "upstream")]
    [InlineData("import.preflight", 0, "upstream")]
    [InlineData("import.preflight", -30, "upstream")]
    [InlineData("import.other", 30, "upstream")]
    public void OnlyCurrentVerifiedImportCooldownShowsNextRecheckEligibility(string code, int? eligibleInSeconds, string expectedState)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IOperationalIssueReporter>(), new TorrentarrConfig(), NullLogger<OperationalIssueMonitor>.Instance);
        var now = DateTimeOffset.UtcNow;
        var lastFailure = now.AddSeconds(-20);
        DateTimeOffset? next = eligibleInSeconds.HasValue ? now.AddSeconds(eligibleInSeconds.Value) : null;
        var issue = new OperationalIssue
        {
            Code = code,
            ArrInstance = "fixture",
            LastObserved = lastFailure.UtcDateTime,
            Severity = "error",
            EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(
                Failure: FailureDiagnostics.Create("Arr", "read import candidates", "rate-limit", retryAt: now.AddMinutes(2)),
                AutomaticRecheckEligibleAt: next))
        };

        var progress = monitor.RepairProgress(issue, observedAt: now);
        progress!.State.Should().Be(expectedState);
        progress.NextAttemptAt.Should().Be(expectedState == "waiting" ? next : null);
        progress.LastAttemptAt.Should().Be(expectedState == "waiting" ? lastFailure : null);
        issue.ResolvedAt.Should().BeNull();
        issue.Severity.Should().Be("error");
    }
}

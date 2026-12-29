using FluentAssertions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TrackerAccountingStandbyTests
{
    private static OperationalIssue Issue(string code = "automation.tracker-accounting", string host = "example.test")
        => new() { Code = code, SubjectType = "tracker", SubjectId = host };

    private static TorrentTracker Tracker(string host, int status, string message = "", int tier = 0)
        => new() { Url = $"https://{host}/announce", Status = status, Msg = message, Tier = tier };

    [Theory]
    [InlineData(1, "", true)]
    [InlineData(2, "", true)]
    [InlineData(1, "Tracker Busy", false)]
    [InlineData(2, "Tracker Busy", false)]
    [InlineData(3, "", false)]
    [InlineData(4, "", false)]
    [InlineData(5, "", false)]
    [InlineData(6, "", false)]
    public void CanonicalAccountingRequiresAWorkingTrackerAndNoOtherMatchingFailure(int secondary, string message, bool verified)
    {
        var rules = new[] { new TrackerConfig { Uri = "https://example.test" } };
        var observations = new[] { Tracker("active.example.test", 2), Tracker("standby.example.test", secondary, message, tier: 1) };
        TorrentAutomationService.VerifiedCanonicalAccountingStandby(Issue(), observations, rules).Should().Be(verified);
    }

    [Fact]
    public void UnrelatedHealthyTrackerCannotReplaceCanonicalAccountingEvidence()
    {
        var observations = new[] { Tracker("standby.example.test", 1), Tracker("unrelated.test", 2), Tracker("active.example.test", 2, tier: -1) };
        var rules = new[] { new TrackerConfig { Uri = "https://example.test" }, new TrackerConfig { Uri = "https://unrelated.test" } };
        TorrentAutomationService.VerifiedCanonicalAccountingStandby(Issue(), observations, rules).Should().BeFalse();
        TorrentAutomationService.VerifiedCanonicalAccountingStandby(Issue(host: "standby.example.test"), observations, rules).Should().BeFalse();
    }

    [Fact]
    public void EveryExactCanonicalRuleNeedsItsOwnWorkingTrackerEvidence()
    {
        var observations = new[] { Tracker("standby.example.test", 1), Tracker("explicit-alias.test", 2) };
        var rules = new[]
        {
            new TrackerConfig { Uri = "https://example.test", Aliases = ["explicit-alias.test"] },
            new TrackerConfig { Uri = "https://example.test" }
        };
        TorrentAutomationService.VerifiedCanonicalAccountingStandby(Issue(), observations, rules).Should().BeFalse();
    }

    [Fact]
    public void AliasOnlyHealthCannotBypassAnOverlappingCanonicalParentRule()
    {
        var observations = new[] { Tracker("standby.child.example.test", 1), Tracker("explicit-alias.test", 2) };
        var rules = new[]
        {
            new TrackerConfig { Uri = "https://child.example.test", Aliases = ["explicit-alias.test"] },
            new TrackerConfig { Uri = "https://example.test" }
        };
        TorrentAutomationService.VerifiedCanonicalAccountingStandby(Issue(host: "child.example.test"), observations, rules).Should().BeFalse();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(4, false)]
    public void CanonicalEndpointMustWorkAndExplicitAliasesMustNotReportFailure(int aliasStatus, bool verified)
    {
        var observations = new[] { Tracker("active.child.example.test", 2), Tracker("explicit-alias.test", aliasStatus) };
        var rules = new[]
        {
            new TrackerConfig { Uri = "https://child.example.test", Aliases = ["explicit-alias.test"] },
            new TrackerConfig { Uri = "https://example.test" }
        };
        TorrentAutomationService.VerifiedCanonicalAccountingStandby(Issue(host: "child.example.test"), observations, rules).Should().Be(verified);
    }

    [Theory]
    [InlineData("automation.tracker-registration")]
    [InlineData("automation.tracker-peer-limit")]
    [InlineData("automation.client-network")]
    [InlineData("automation.protection")]
    public void StandbyRuleDoesNotRetireOtherIssueTypes(string code)
    {
        var rules = new[] { new TrackerConfig { Uri = "https://example.test" } };
        var observations = new[] { Tracker("active.example.test", 2), Tracker("standby.example.test", 1) };
        TorrentAutomationService.VerifiedCanonicalAccountingStandby(Issue(code), observations, rules).Should().BeFalse();
    }
}

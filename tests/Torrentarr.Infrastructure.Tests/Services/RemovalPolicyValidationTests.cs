using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class RemovalPolicyValidationTests
{
    [Theory]
    [InlineData(null, -1, -1, false)]
    [InlineData(-1, -1, -1, false)]
    [InlineData(1, -1, 60, true)]
    [InlineData(1, 1, -1, false)]
    [InlineData(2, 1, -1, true)]
    [InlineData(2, -1, 60, false)]
    [InlineData(3, -1, -1, true)]
    [InlineData(3, -1, 60, false)]
    [InlineData(3, 1, -1, false)]
    [InlineData(4, -1, 60, true)]
    [InlineData(4, 1, -1, true)]
    [InlineData(4, 1, 60, false)]
    [InlineData(2, double.NaN, 60, true)]
    public void EffectiveModeRequiresAppropriatePositiveLimits(int? mode, double ratio, int time, bool contradictory)
    {
        var config = Config(mode, ratio, time);
        RemovalPolicyValidation.Find(config).Any().Should().Be(contradictory);
    }

    [Fact]
    public void ValidatesTheLiteralNativeCategoryOverrideRatherThanItsCanonicalAlias()
    {
        var config = Config(3, 2, -1);
        config.TorrentClients["fixture"].CategorySeeding.Categories.Add(new() { Name = "FAILED /Child", RemoveTorrent = 2 });
        RemovalPolicyValidation.Find(config).Should().ContainSingle().Which.Should().Be(new RemovalPolicyValidation.Contradiction(
            "fixture", "FAILED /Child", "", "Time-only removal requires a positive MaxSeedingTime."));
    }

    [Fact]
    public void ValidatesCategoryArrAndTrackerPoliciesInRuntimePrecedence()
    {
        var config = Config(3, 2, -1);
        config.TorrentClients["fixture"].CategorySeeding.Categories.Add(new() { Name = "movies", RemoveTorrent = 4 });
        config.ArrInstances["radarr"] = new()
        {
            Category = "movies",
            Torrent = new() { SeedingMode = new() { MaxSeedingTime = 90 } }
        };
        config.Trackers.Add(new() { Uri = "https://t.example/secret", ClientIds = ["fixture"], RemoveTorrent = 2 });
        config.Trackers.Add(new() { Uri = "https://sub.t.example/secret", ClientIds = ["fixture"], Priority = 1, MaxSeedingTime = 100 });

        var problems = RemovalPolicyValidation.Find(config).ToArray();
        problems.Should().ContainSingle().Which.Should().Be(new RemovalPolicyValidation.Contradiction(
            "fixture", "", "t.example", "Time-only removal requires a positive MaxSeedingTime."));
        problems[0].Description.Should().NotContain("secret");

        config.TorrentClients["fixture"].CategorySeeding.RemoveTorrent = -1;
        RemovalPolicyValidation.Find(config).Should().BeEmpty("Never Remove must survive all overlays");
    }

    [Fact]
    public void LowerScopedAliasIsValidatedWhenArrOnlyMatchesPrimary()
    {
        var config = Config(3, 2, -1);
        config.ArrInstances["radarr"] = new() { Category = "movies" };
        config.Trackers.Add(new() { Uri = "tracker.example", Aliases = ["alternate.example"], ClientIds = ["fixture"], RemoveTorrent = 2, Priority = 10 });
        config.Trackers.Add(new() { Uri = "tracker.example", ArrInstances = ["radarr"], RemoveTorrent = 3, Priority = 1 });
        var problems = RemovalPolicyValidation.Find(config).Where(issue => issue.Category == "movies").ToArray();
        problems.Should().ContainSingle().Which.Tracker.Should().Be("alternate.example");
    }

    [Fact]
    public void AlternateVetoDoesNotApplyToUnconfiguredSubdomain()
    {
        var config = Config(3, 2, -1);
        config.Trackers.Add(new() { Uri = "tracker.example", Aliases = ["alternate.example"], ClientIds = ["fixture"], RemoveTorrent = -1 });
        config.Trackers.Add(new() { Uri = "sub.alternate.example", ClientIds = ["fixture"], RemoveTorrent = 2 });
        RemovalPolicyValidation.Find(config).Should().ContainSingle().Which.Tracker.Should().Be("sub.alternate.example");
    }

    [Theory]
    [InlineData(3, -1, 2, -1, false)]
    [InlineData(2, -1, 3, -1, true)]
    [InlineData(2, -1, -1, -1, false)]
    public void ArrRuleTakesPrecedenceOnSameHostEvenWithLowerPriority(int arrMode, int arrTime,
        int clientMode, int clientTime, bool contradictory)
    {
        var config = Config(3, 2, -1);
        config.ArrInstances["radarr"] = new() { Category = "movies" };
        config.Trackers.Add(new()
        {
            Uri = "https://same.example/client",
            ClientIds = ["fixture"],
            RemoveTorrent = clientMode,
            MaxSeedingTime = clientTime,
            Priority = 10
        });
        config.Trackers.Add(new()
        {
            Uri = "https://same.example/arr",
            ArrInstances = ["radarr"],
            RemoveTorrent = arrMode,
            MaxSeedingTime = arrTime,
            Priority = 1
        });

        RemovalPolicyValidation.Find(config).Any(problem => problem.Category == "movies" && problem.Tracker == "same.example")
            .Should().Be(contradictory);
    }

    [Fact]
    public void CaseDistinctCategoryOverridesAreValidatedIndependently()
    {
        var config = Config(3, 2, -1);
        config.TorrentClients["fixture"].CategorySeeding.Categories.Add(new() { Name = "movies", RemoveTorrent = 1 });
        config.TorrentClients["fixture"].CategorySeeding.Categories.Add(new() { Name = "Movies", RemoveTorrent = 2 });

        RemovalPolicyValidation.Find(config).Should().ContainSingle().Which.Category.Should().Be("Movies");
    }

    [Fact]
    public void SaveAcceptsExistingContradictionButRejectsNewOnesAndAllowsFixes()
    {
        var current = Config(2, 1, -1);
        using var reloader = new ConfigReloader(NullLogger<ConfigReloader>.Instance, current,
            new ConfigurationLoader(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "config.toml")));
        reloader.Validate(Config(2, 1, -1)).Ok.Should().BeTrue();
        reloader.Validate(Config(2, 1, 60)).Ok.Should().BeTrue();
        var result = reloader.Validate(Config(4, 1, -1));
        result.Ok.Should().BeFalse();
        result.Error.Should().Contain("fixture").And.Contain("Ratio-and-time");
    }

    [Fact]
    public async Task ExistingContradictionIsReportedAndResolvesAfterCorrectionAndMonitorRestart()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var config = Config(2, 1, -1);
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, config);
        using (var monitor = new OperationalIssueMonitor(scopes, reporter, config, NullLogger<OperationalIssueMonitor>.Instance))
            await monitor.InspectAsync(default);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(issue => issue.Code == "config.removal-policy");
        issue.ClientInstance.Should().Be("fixture");
        issue.ResolvedAt.Should().BeNull();
        issue.Impact.Should().Contain("MaxSeedingTime");

        config.TorrentClients["fixture"].CategorySeeding.MaxSeedingTime = 60;
        using var restarted = new OperationalIssueMonitor(scopes, reporter, config, NullLogger<OperationalIssueMonitor>.Instance);
        await restarted.InspectAsync(default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync(issue => issue.Code == "config.removal-policy"))
            .ResolvedAt.Should().NotBeNull();
    }

    private static TorrentarrConfig Config(int? mode, double ratio, int time) => new()
    {
        TorrentClients =
        {
            ["fixture"] = new()
            {
                Host = "http://127.0.0.1",
                CategorySeeding = new() { RemoveTorrent = mode, MaxUploadRatio = ratio, MaxSeedingTime = time }
            }
        }
    };
}

using Microsoft.Extensions.DependencyInjection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SonarrSearchHoldTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sonarr-search-hold-scope-");
    private TorrentarrDbContext Open() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseSqlite($"Data Source={Path.Combine(_root.FullName, "state.db")};Pooling=False").Options);
    private static readonly ArrInstanceConfig Server = new() { Type = "sonarr", URI = "http://fixture.test:8080/" };
    private static SonarrSearchPlan Plan(string kind, int? series, int? season, int episode)
    {
        var candidate = new SearchCandidate { SeriesId = series, SeasonNumber = season, ArrId = episode };
        return new(candidate, kind, [candidate], 1, 1);
    }

    [Fact]
    public async Task ExistingSeasonHoldBlocksBroaderAndNarrowerOverlapButNotDisjointPlans()
    {
        await using (var first = Open())
        {
            await first.Database.EnsureCreatedAsync();
            var claim = await SonarrSearchHolds.ClaimAsync(first, "one", Server, Plan("SeasonSearch", 1, 2, 20), default);
            claim.Claim.Should().NotBeNull();
        }
        await using var second = Open();
        var canonical = new ArrInstanceConfig { Type = "sonarr", URI = "http://FIXTURE.TEST:8080" };
        (await SonarrSearchHolds.ClaimAsync(second, "alias", canonical, Plan("EpisodeSearch", 1, 2, 21), default)).Claim.Should().BeNull();
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("SeriesSearch", 1, null, 30), default)).Claim.Should().BeNull();
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("EpisodeSearch", null, null, 99), default)).Claim.Should().BeNull();
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("EpisodeSearch", 1, 3, 30), default)).Claim.Should().NotBeNull();
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("SeriesSearch", 2, null, 40), default)).Claim.Should().NotBeNull();
        var existing = await SonarrSearchHolds.ListAsync(second);
        var originalSeason = existing.Single(h => h.Command == "SeasonSearch");
        (await SonarrSearchHolds.ReleaseOfflineAsync(second, originalSeason.Id)).Should().BeTrue();
        (await SonarrSearchHolds.ListAsync(second)).Select(h => h.Id).Should()
            .BeEquivalentTo(existing.Where(h => h.Id != originalSeason.Id).Select(h => h.Id));
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("EpisodeSearch", 1, 2, 21), default)).Claim.Should().NotBeNull();
    }

    [Fact]
    public async Task OverlappingClaimsAreAtomicAcrossIndependentContexts()
    {
        await using (var init = Open()) await init.Database.EnsureCreatedAsync();
        using var entry = new Barrier(2);
        async Task<SonarrSearchHolds.Admission> Race(string kind, int episode)
        {
            await using var db = Open();
            entry.SignalAndWait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            return await SonarrSearchHolds.ClaimAsync(db, "one", Server, Plan(kind, 1, 2, episode), default);
        }
        var results = await Task.WhenAll(Task.Run(() => Race("SeasonSearch", 20)), Task.Run(() => Race("EpisodeSearch", 21)));
        results.Should().ContainSingle(r => r.Claim != null);
        await using var reopened = Open();
        (await SonarrSearchHolds.ListAsync(reopened)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedSafeReleaseIsRetriedAtAdmissionWithoutClearingAnAmbiguousHold(bool proofWritable)
    {
        var rejected = Plan("SeriesSearch", 1, null, 20);
        Guid ambiguousId;
        Guid rejectedId;
        await using (var first = Open())
        {
            await first.Database.EnsureCreatedAsync();
            var ambiguous = await SonarrSearchHolds.ClaimAsync(first, "one", Server, Plan("SeriesSearch", 2, null, 21), default);
            ambiguousId = ambiguous.Claim!.Id;
            var admitted = await SonarrSearchHolds.ClaimAsync(first, "one", Server, rejected, default);
            rejectedId = admitted.Claim!.Id;
            await first.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fail_hold_cleanup BEFORE UPDATE ON torrentarr_maintenance_state
                BEGIN SELECT RAISE(ABORT, 'simulated failed hold cleanup'); END;
                """);

            if (!proofWritable) await first.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fail_release_proof BEFORE INSERT ON torrentarr_maintenance_state
                WHEN NEW.Key LIKE 'sonarr-search-release:v1:%'
                BEGIN SELECT RAISE(ABORT, 'simulated failed proof'); END;
                """);
            // Caller only requests this after definitive rejection or recorded progress.
            await SonarrSearchHolds.TryReleaseAsync(first, admitted, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            (await SonarrSearchHolds.ListAsync(first)).Select(hold => hold.Id).Should().BeEquivalentTo(new[] { ambiguousId, rejectedId });
            await first.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_hold_cleanup");
            if (!proofWritable) await first.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_release_proof");
        }

        await using var reopened = Open();
        if (!proofWritable)
        {
            (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, rejected, default)).Claim.Should().BeNull("an unrecorded refusal cannot authorize replay after restart");
            (await SonarrSearchHolds.ListAsync(reopened)).Select(hold => hold.Id).Should().BeEquivalentTo(new[] { ambiguousId, rejectedId });
            return;
        }
        var proof = await reopened.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.StartsWith("sonarr-search-release:v1:"));
        await reopened.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={new string('B', 64)} WHERE Key={proof.Key}");
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, rejected, default)).Claim.Should().BeNull("a digest mismatch is not release evidence");
        await reopened.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={proof.Data} WHERE Key={proof.Key}");
        await reopened.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_stale_proof_cleanup BEFORE DELETE ON torrentarr_maintenance_state
            WHEN OLD.Key LIKE 'sonarr-search-release:v1:%'
            BEGIN SELECT RAISE(ABORT, 'fixture cleanup failure'); END
            """);
        var fresh = await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, rejected, default);
        fresh.Claim.Should().NotBeNull();
        fresh.Claim!.Id.Should().NotBe(rejectedId);
        (await reopened.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key == proof.Key)).Should().BeTrue("optional proof cleanup must not strand the committed new claim");
        await reopened.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_stale_proof_cleanup");
        (await SonarrSearchHolds.ListAsync(reopened)).Select(hold => hold.Id).Should().BeEquivalentTo(new[] { ambiguousId, fresh.Claim.Id });
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, Plan("EpisodeSearch", 2, 1, 21), default))
            .Claim.Should().BeNull();
    }

    [Theory]
    [InlineData("SeriesSearch")]
    [InlineData("SeasonSearch")]
    public async Task LargeBroadHoldsUseBoundedProofAndCannotMissAnOverlap(string command)
    {
        var covered = Enumerable.Range(1, 10001).Select(episode => new SearchCandidate
        { SeriesId = 1, SeasonNumber = 2, ArrId = episode }).ToList();
        var broad = new SonarrSearchPlan(covered[0], command, covered, covered.Count, covered.Count);
        Guid original;
        await using (var first = Open())
        {
            await first.Database.EnsureCreatedAsync();
            var ordinary = await SonarrSearchHolds.ClaimAsync(first, "one", Server,
                broad with { Covered = covered.GetRange(0, 10000) }, default);
            ordinary.Claim!.Scope.EndpointWide.Should().BeFalse();
            ordinary.Claim.Scope.KnownIds.Should().HaveCount(10000);
            (await SonarrSearchHolds.ReleaseOfflineAsync(first, ordinary.Claim.Id)).Should().BeTrue();
            var admitted = await SonarrSearchHolds.ClaimAsync(first, "one", Server, broad, default);
            admitted.Claim!.Scope.EndpointWide.Should().BeTrue();
            var row = await first.MaintenanceState.AsNoTracking().SingleAsync();
            row.Data.Length.Should().BeLessThan(512);
            original = admitted.Claim.Id;
        }

        await using var reopened = Open();
        // Contradictory series/season metadata for the last covered ID must not permit a different command.
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, Plan("EpisodeSearch", 10, 4, 10001), default))
            .Claim.Should().BeNull();
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, Plan("EpisodeSearch", null, null, 20000), default))
            .Claim.Should().BeNull();
        (await SonarrSearchHolds.ReleaseOfflineAsync(reopened, original)).Should().BeTrue();
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, Plan("EpisodeSearch", 10, 4, 10001), default))
            .Claim.Should().NotBeNull();
        await Assert.ThrowsAsync<InvalidDataException>(() => SonarrSearchHolds.ClaimAsync(reopened, "one", Server,
            broad with { Command = "EpisodeSearch" }, default));
    }

    [Fact]
    public async Task ReplacementConsumptionAndAcceptedClaimCommitTogetherBeforeWorkerExit()
    {
        await using var db = Open();
        await db.Database.EnsureCreatedAsync();
        var claim = await SonarrSearchHolds.ClaimAsync(db, "one", Server, Plan("EpisodeSearch", 1, 2, 20), default);
        var retry = new Torrentarr.Infrastructure.Database.Models.SonarrSearchRetry
        {
            ArrInstance = "one",
            DownloadId = "fixture",
            ActionId = "replace",
            CandidatesJson = "[]"
        };
        db.SonarrSearchRetries.Add(retry);
        await db.SaveChangesAsync();
        using (var completion = new SonarrSearchHolds.RetryCompletion("fixture/replace"))
        {
            SonarrSearchHolds.RetryCompletion.Defer(claim);
            db.SonarrSearchRetries.Remove(retry);
            await completion.CommitProgressAsync(db, default);
            // A worker can exit immediately after the progress commit; no later release is assumed.
        }
        await using var reopened = Open();
        (await reopened.SonarrSearchRetries.AsNoTracking().ToListAsync()).Should().BeEmpty();
        (await SonarrSearchHolds.ListAsync(reopened)).Should().BeEmpty("consumed replacement progress and its accepted claim must survive together");
    }

    [Fact]
    public async Task CommittedProgressAndExactSonarrClaimAreAtomic()
    {
        await using var db = Open();
        await db.Database.EnsureCreatedAsync();
        db.Episodes.Add(new() { ArrInstance = "one", ArrId = 20 });
        await db.SaveChangesAsync();
        var claim = await SonarrSearchHolds.ClaimAsync(db, "one", Server, Plan("EpisodeSearch", 1, 2, 20), default);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_hold_cleanup BEFORE DELETE ON torrentarr_maintenance_state
            WHEN OLD.Key LIKE 'sonarr-search-holds:%' BEGIN SELECT RAISE(ABORT, 'fixture'); END;
            """);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Episodes.Where(row => row.ArrId == 20).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Searched, true));
            Func<Task> release = () => SonarrSearchHolds.ReleaseCommittedAsync(db, claim, default);
            await release.Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
        }
        (await db.Episodes.AsNoTracking().SingleAsync()).Searched.Should().BeFalse();
        (await SonarrSearchHolds.ListAsync(db)).Should().ContainSingle();
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_hold_cleanup");
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Episodes.Where(row => row.ArrId == 20).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Searched, true));
            await SonarrSearchHolds.ReleaseCommittedAsync(db, claim, default);
            await tx.CommitAsync();
        }
        (await db.Episodes.AsNoTracking().SingleAsync()).Searched.Should().BeTrue();
        (await SonarrSearchHolds.ListAsync(db)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("missing-acceptance", false)]
    [InlineData("different-episode", false)]
    [InlineData("reused-command", false)]
    [InlineData("wrong-endpoint", false)]
    [InlineData("replacement", false)]
    [InlineData("legacy", false)]
    [InlineData("new-pass", false)]
    [InlineData("eligibility-changed", false)]
    [InlineData("renamed", true)]
    [InlineData("renamed-original-present", false)]
    public async Task AcceptedOrdinaryHoldRequiresExactCurrentEpisodeAndSubmissionEvidence(string scenario, bool recovered)
    {
        await using var db = Open();
        await db.Database.EnsureCreatedAsync();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = Server.URI, Category = "series" };
        var config = new TorrentarrConfig(); config.ArrInstances["one"] = arr;
        var cursor = new SearchYearCursor(); cursor.ObserveScope(db, "one", arr);
        var airDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var candidate = new SearchCandidate
        {
            ArrId = 20,
            SeriesId = 1,
            SeasonNumber = 2,
            EpisodeNumber = scenario == "legacy" ? null : 3,
            AirDate = airDate
        };
        var plan = new SonarrSearchPlan(candidate, "EpisodeSearch", [candidate], 1, 1);
        var episode = new Torrentarr.Infrastructure.Database.Models.EpisodeFilesModel
        { ArrInstance = "one", ArrId = 20, ArrSeriesId = 1, SeasonNumber = 2, EpisodeNumber = 3, AirDateUtc = airDate };
        db.Episodes.Add(episode); await db.SaveChangesAsync();
        var claim = await SonarrSearchHolds.ClaimAsync(db, "one", arr, plan, default, replacement: scenario == "replacement");
        var aged = claim.Claim! with { Created = DateTimeOffset.UtcNow.AddHours(-2) };
        if (scenario == "legacy") aged = aged with { OrdinaryCoverageDigest = null, SearchGeneration = null, EligibilityDigest = null };
        if (scenario.StartsWith("renamed", StringComparison.Ordinal)) aged = aged with { Instance = "old" };
        if (scenario == "renamed-original-present") config.ArrInstances["old"] = arr;
        var raw = System.Text.Json.JsonSerializer.Serialize(new[] { aged });
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={raw} WHERE Key={claim.Key}");
        if (scenario == "different-episode") episode.EpisodeNumber = 9;
        if (scenario == "eligibility-changed") episode.HasFile = true;
        if (scenario != "missing-acceptance")
            db.ArrActivityOperations.Add(new()
            {
                Instance = "one",
                Server = scenario == "wrong-endpoint" ? "obsolete" : ArrActivityTracking.ServerKey(arr),
                Type = "sonarr",
                Kind = "search",
                SubmissionId = aged.Id.ToString("N"),
                CommandName = "EpisodeSearch",
                CommandId = 8,
                SubmittedAt = aged.Created.ToUnixTimeSeconds() + 1,
                Outcome = "pending",
                ReusedCommandId = scenario == "reused-command"
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        if (scenario == "new-pass")
        {
            cursor.CompletePass(db, "one", false);
            cursor.ClearCompletion(db, "one");
        }
        var count = await SonarrSearchHolds.ReconcileAcceptedProgressAsync(db, config, "one", arr,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        count.Should().Be(recovered ? 1 : 0);
        (await db.Episodes.AsNoTracking().SingleAsync()).Searched.Should().Be(recovered);
        (await SonarrSearchHolds.ListAsync(db)).Should().HaveCount(recovered ? 0 : 1);
    }

    [Fact]
    public async Task OldUncertainHoldIsVisibleWithoutReplayAndOnlyExactLocalReleaseClearsReport()
    {
        await using var db = Open();
        await db.Database.EnsureCreatedAsync();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = Server.URI, Category = "series" };
        var config = new TorrentarrConfig(); config.ArrInstances["one"] = arr;
        var claim = await SonarrSearchHolds.ClaimAsync(db, "one", arr, Plan("EpisodeSearch", 1, 2, 20), default);
        var aged = claim.Claim! with { Created = DateTimeOffset.UtcNow.AddHours(-2) };
        var raw = System.Text.Json.JsonSerializer.Serialize(new[] { aged });
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={raw} WHERE Key={claim.Key}");
        await using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "one", arr, reporter, default);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync();
        issue.Code.Should().Be("search.sonarr-hold");
        issue.SubjectId.Should().Be(aged.Id.ToString("N"));
        issue.ResolvedAt.Should().BeNull();
        (await SonarrSearchHolds.ListAsync(db)).Should().ContainSingle();
        (await SonarrSearchHolds.OutstandingClaimsRepresentedAsync(db, arr, default)).Should().BeFalse("the new diagnostic has not passed the visibility grace");
        var visibleAt = DateTime.UtcNow.AddMinutes(-1);
        await db.OperationalIssues.Where(row => row.Id == issue.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FirstObserved, visibleAt));
        (await SonarrSearchHolds.OutstandingClaimsRepresentedAsync(db, arr, default)).Should().BeTrue();
        await db.OperationalIssues.Where(row => row.Id == issue.Id).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DismissedAt, DateTime.UtcNow));
        (await SonarrSearchHolds.OutstandingClaimsRepresentedAsync(db, arr, default)).Should().BeFalse("dismissed hold is not a visible replacement for a worker issue");
        // Disposable fixture only: model an explicitly authorised local operator release.
        (await SonarrSearchHolds.ReleaseOfflineAsync(db, aged.Id)).Should().BeTrue();
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "one", arr, reporter, default);
        var resolved = await db.OperationalIssues.AsNoTracking().SingleAsync();
        resolved.ResolvedAt.Should().NotBeNull();
        resolved.Resolution.Should().Contain("historical remote outcome not inferred");
    }

    [Fact]
    public async Task OrphanedSearchClaimHasOneCurrentEndpointRepresentativeEvenWithMultiplePeers()
    {
        await using var db = Open(); await db.Database.EnsureCreatedAsync();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = Server.URI, Category = "series" };
        var config = new TorrentarrConfig(); config.ArrInstances["second"] = arr; config.ArrInstances["first"] = arr;
        var claim = await SonarrSearchHolds.ClaimAsync(db, "removed", arr, Plan("EpisodeSearch", 1, 2, 20), default);
        var aged = claim.Claim! with { Created = DateTimeOffset.UtcNow.AddHours(-2) };
        var raw = System.Text.Json.JsonSerializer.Serialize(new[] { aged });
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={raw} WHERE Key={claim.Key}");
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "second", arr, reporter, default);
        (await db.OperationalIssues.AsNoTracking().ToListAsync()).Should().BeEmpty();
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "first", arr, reporter, default);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync();
        issue.ArrInstance.Should().Be("first"); issue.SubjectId.Should().Be(aged.Id.ToString("N"));
        issue.Impact.Should().Contain("original worker is no longer active");
        (await SonarrSearchHolds.ListAsync(db)).Should().ContainSingle();
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "second", arr, reporter, default);
        (await db.OperationalIssues.AsNoTracking().CountAsync()).Should().Be(1);
        await db.OperationalIssues.Where(row => row.Id == issue.Id).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FirstObserved, DateTime.UtcNow.AddMinutes(-1)));
        config.ArrInstances["aaa"] = arr;
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "aaa", arr, reporter, default);
        (await db.OperationalIssues.AsNoTracking().CountAsync()).Should().Be(1, "a newly added earlier peer cannot duplicate an existing representative");
        config.ArrInstances["first"] = new ArrInstanceConfig { Type = "sonarr", URI = Server.URI, Category = "series", Managed = false };
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "aaa", arr, reporter, default);
        await db.OperationalIssues.Where(row => row.ArrInstance == "aaa").ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FirstObserved, DateTime.UtcNow.AddMinutes(-1)));
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "aaa", arr, reporter, default);
        (await db.OperationalIssues.AsNoTracking().Where(row => row.ResolvedAt == null).Select(row => row.ArrInstance).ToArrayAsync()).Should().Equal("aaa");
        (await db.OperationalRepairAttempts.AsNoTracking().CountAsync()).Should().Be(0, "presentation consolidation is not a verified repair");
        (await SonarrSearchHolds.ListAsync(db)).Should().ContainSingle();
        (await SonarrSearchHolds.ReleaseOfflineAsync(db, aged.Id)).Should().BeTrue(); // disposable fixture only
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "aaa", arr, reporter, default);
        (await db.OperationalIssues.AsNoTracking().CountAsync(row => row.ResolvedAt == null)).Should().Be(0);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task AcceptedReplacementRecoveryConsumesOnlyItsExactCoveredQueueSubset(bool changeCoveredCandidate, bool newPass, bool recovered)
    {
        await using var db = Open();
        await db.Database.EnsureCreatedAsync();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = Server.URI, Category = "series" };
        var config = new TorrentarrConfig(); config.ArrInstances["one"] = arr;
        var cursor = new SearchYearCursor(); cursor.ObserveScope(db, "one", arr);
        var air = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var covered = new SearchCandidate
        {
            ArrId = 20,
            SeriesId = 1,
            SeasonNumber = 2,
            EpisodeNumber = 3,
            AirDate = air,
            Type = "Episode",
            Reason = "Retry"
        };
        var other = new SearchCandidate
        {
            ArrId = 21,
            SeriesId = 1,
            SeasonNumber = 2,
            EpisodeNumber = 4,
            AirDate = air,
            Type = "Episode",
            Reason = "Retry"
        };
        var retry = new Torrentarr.Infrastructure.Database.Models.SonarrSearchRetry
        {
            ArrInstance = "one",
            DownloadId = "fixture",
            ActionId = "action",
            Server = ArrActivityTracking.ServerKey(arr),
            OwnerCategory = arr.Category,
            CandidatesJson = System.Text.Json.JsonSerializer.Serialize(new[] { covered, other })
        };
        db.SonarrSearchRetries.Add(retry);
        db.Episodes.Add(new() { ArrInstance = "one", ArrId = 20, ArrSeriesId = 1, SeasonNumber = 2, EpisodeNumber = 3, AirDateUtc = air });
        await db.SaveChangesAsync();
        SonarrSearchHolds.Admission admitted;
        using (var ambient = new SonarrSearchHolds.RetryCompletion("fixture/action"))
            admitted = await SonarrSearchHolds.ClaimAsync(db, "one", arr, new(covered, "EpisodeSearch", [covered], 1, 1), default, replacement: true);
        admitted.Claim!.Replacement.Should().NotBeNull();
        var aged = admitted.Claim with { Created = DateTimeOffset.UtcNow.AddHours(-2) };
        var saved = System.Text.Json.JsonSerializer.Serialize(new[] { aged });
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={saved} WHERE Key={admitted.Key}");
        if (changeCoveredCandidate)
        {
            covered.EpisodeNumber = 9;
            retry.CandidatesJson = System.Text.Json.JsonSerializer.Serialize(new[] { covered, other });
        }
        db.ArrActivityOperations.Add(new()
        {
            Instance = "one",
            Server = ArrActivityTracking.ServerKey(arr),
            Type = "sonarr",
            Kind = "search",
            SubmissionId = aged.Id.ToString("N"),
            CommandName = "EpisodeSearch",
            CommandId = 8,
            SubmittedAt = aged.Created.ToUnixTimeSeconds() + 1,
            Outcome = "pending"
        });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        if (newPass)
        {
            cursor.CompletePass(db, "one", false);
            cursor.ClearCompletion(db, "one");
        }
        var count = await SonarrSearchHolds.ReconcileAcceptedProgressAsync(db, config, "one", arr,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        count.Should().Be(recovered ? 1 : 0);
        var contents = System.Text.Json.JsonSerializer.Deserialize<SearchCandidate[]>((await db.SonarrSearchRetries.AsNoTracking().SingleAsync()).CandidatesJson)!;
        contents.Select(candidate => candidate.ArrId).Should().Equal(recovered ? new[] { 21 } : new[] { 20, 21 });
        (await db.Episodes.AsNoTracking().SingleAsync()).Searched.Should().Be(recovered && !newPass);
        (await SonarrSearchHolds.ListAsync(db)).Should().HaveCount(recovered ? 0 : 1);
    }

    [Fact]
    public async Task MalformedReplacementBindingRemainsHeldAndReportsUnreadableEvidence()
    {
        await using var db = Open();
        await db.Database.EnsureCreatedAsync();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = Server.URI, Category = "series" };
        var config = new TorrentarrConfig(); config.ArrInstances["one"] = arr;
        var claim = await SonarrSearchHolds.ClaimAsync(db, "one", arr, Plan("EpisodeSearch", 1, 2, 20), default);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$[0].Replacement',json('{{}}')) WHERE Key={claim.Key}");
        Func<Task> read = async () => { await SonarrSearchHolds.ListAsync(db); };
        await read.Should().ThrowAsync<InvalidDataException>();
        await using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalIssueReporter>.Instance, config);
        await SonarrSearchHolds.ObserveOutstandingAsync(db, config, "one", arr, reporter, default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).Title.Should().Be("Sonarr saved search holds cannot be verified");
        (await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key == claim.Key)).Should().BeTrue();
        (await SonarrSearchHolds.OutstandingClaimsRepresentedAsync(db, arr, default)).Should().BeFalse();
    }

    public void Dispose() => _root.Delete(true);
}

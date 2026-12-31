using Torrentarr.Infrastructure.ApiClients.Arr;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class SearchExecutorTests
{
    private static SearchExecutor CreateService(TorrentarrConfig? config = null, TorrentarrDbContext? dbContext = null)
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = dbContext ?? new TorrentarrDbContext(options);
        var cfg = config ?? new TorrentarrConfig();

        var switcher = new QualityProfileSwitcherService(
            NullLogger<QualityProfileSwitcherService>.Instance,
            db);

        return new SearchExecutor(
            NullLogger<SearchExecutor>.Instance,
            cfg,
            db,
            switcher);
    }

    private static TestSearchExecutor CreateTestService(
        TorrentarrConfig? config = null,
        TorrentarrDbContext? dbContext = null, SearchSubmissionTiming? timing = null, ILogger<SearchExecutor>? logger = null, IOperationalIssueReporter? issues = null)
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = dbContext ?? new TorrentarrDbContext(options);
        var cfg = config ?? new TorrentarrConfig();

        var switcher = new QualityProfileSwitcherService(
            NullLogger<QualityProfileSwitcherService>.Instance,
            db);

        return new TestSearchExecutor(
            logger ?? NullLogger<SearchExecutor>.Instance,
            cfg,
            db,
            switcher, timing, issues: issues);
    }

    [Fact]
    public void SearchScopeDisposesEveryOwnedArrClient()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var provider = new ServiceCollection()
            .AddScoped<ISearchExecutor>(_ => CreateService(dbContext: db)).BuildServiceProvider();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var getClient = typeof(SearchExecutor).GetMethod("GetOrCreateClient", flags)!;
        var transports = new List<HttpClient>();
        try
        {
            ISearchExecutor executor;
            using (var scope = provider.CreateScope())
            {
                executor = scope.ServiceProvider.GetRequiredService<ISearchExecutor>();
                foreach (var type in new[] { "radarr", "sonarr", "lidarr", "readarr" })
                {
                    var config = new ArrInstanceConfig { Type = type, URI = "http://127.0.0.1:1", APIKey = "fixture" };
                    var client = getClient.Invoke(executor, [type, config])!;
                    getClient.Invoke(executor, [type, config]).Should().BeSameAs(client);
                    var transport = client.GetType().GetField("_client", flags)!.GetValue(client)!;
                    var http = (HttpClient)transport.GetType().GetProperty("HttpClient", flags)!.GetValue(transport)!;
                    // This checks the actual owned HttpClient without performing any network I/O.
                    ((Action)http.CancelPendingRequests).Should().NotThrow();
                    transports.Add(http);
                }
            }

            foreach (var http in transports)
                ((Action)http.CancelPendingRequests).Should().Throw<ObjectDisposedException>();
            Action reopen = () => getClient.Invoke(executor, ["after-scope", new ArrInstanceConfig { Type = "radarr", URI = "http://127.0.0.1:1" }]);
            reopen.Should().Throw<TargetInvocationException>().WithInnerException<ObjectDisposedException>();
        }
        finally
        {
            foreach (var http in transports) http.Dispose();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchSubmission_LogsAttemptAndActualOutcomeAtInformation(bool accepted)
    {
        var logger = new ActivityLogger<SearchExecutor>();
        var service = CreateTestService(CreateConfigWithRadarr(), logger: logger);
        service.TriggerAccepted = accepted;
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1, Title = "Example", Type = "Movie", Reason = "Missing" }]);
        logger.Messages.Should().Contain(m => m.Contains("Searching for:") && m.Contains("Example"));
        logger.Messages.Should().Contain(m => m.Contains(accepted ? "Search accepted" : "search not triggered"));
        if (!accepted) logger.Messages.Should().NotContain(m => m.Contains("Search accepted"));
        result.SearchesTriggered.Should().Be(accepted ? 1 : 0);
    }

    [Theory]
    [InlineData("claim Arr search", true)]
    [InlineData("claim Radarr search", true)]
    [InlineData("claim or release Sonarr search", false)]
    public async Task SqliteClaimFailureBindsTheActualAttemptToItsItemReport(string operation, bool bound)
    {
        var reporter = new Mock<IOperationalIssueReporter>();
        OperationalIssueReport? observed = null;
        reporter.Setup(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, CancellationToken>((issue, _) => observed = issue).Returns(Task.CompletedTask);
        var config = CreateConfigWithRadarr();
        var service = CreateTestService(config, issues: reporter.Object);
        service.OnTrigger = _ =>
        {
            FailureObservation.Record(FailureDiagnostics.Create("SQLite", operation, "database-busy", transport: "5/5"));
            return false;
        };
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1, Title = "Example", Type = "Movie", Reason = "Missing" }]);
        result.Errors.Should().HaveCount(1);
        if (!bound)
        {
            result.SearchDispatchFailure.Should().BeNull();
            observed!.Evidence!.SearchDispatchFailure.Should().BeNull();
            return;
        }
        result.SearchDispatchFailure.Should().NotBeNull();
        result.SearchDispatchFailure!.SubjectId.Should().Be("1");
        result.SearchDispatchFailure.AttemptId.Should().NotBe(Guid.Empty);
        result.SearchDispatchFailure.EndpointBinding.Should().Be(SearchDispatchFailureBinding.Bind(config.ArrInstances["Radarr-test"], result.SearchDispatchFailure.AttemptId));
        observed.Should().NotBeNull();
        observed!.Code.Should().Be("search.submission");
        observed.SubjectId.Should().Be("1");
        observed.Evidence!.SearchDispatchFailure.Should().Be(result.SearchDispatchFailure);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SearchAcceptanceEvidenceRequiresCommittedProgress(bool failProgress, bool accepted)
    {
        var config = CreateConfigWithRadarr();
        var service = CreateTestService(config);
        service.FailProgressSave = failProgress;
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1, Type = "Movie", Reason = "Missing" }]);
        if (accepted)
            result.AcceptedDispatches.Should().Equal(new SearchDispatchAcceptance("1", SearchDispatchFailureBinding.Bind(config.ArrInstances["Radarr-test"], Guid.Empty), FreshDispatch: true));
        else result.AcceptedDispatches.Should().BeEmpty();
    }

    [Fact]
    public async Task RejectionCooldownIsTypedBoundedAndRetainsOtherScopesWhenFull()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var clock = new ManualClock();
        var timing = new SearchSubmissionTiming();
        var scope = new SearchSubmissionTiming.CandidateScope("LIBRARY", "server", "SeasonSearch", "season:1:2");
        await timing.RememberRejectionAsync(db, scope, clock.Now, 600, default);
        (await timing.RejectionCoolingDownAsync(db, scope, clock.Now.AddMinutes(19), default)).Should().BeTrue();
        (await timing.RejectionCoolingDownAsync(db, scope, clock.Now.AddMinutes(20), default)).Should().BeFalse();
        (await timing.RejectedAsync(db, scope.Instance, default)).Contains(scope).Should().BeTrue("the next untouched scope can still go first");
        foreach (var other in new[]
                 {
                     scope with { Instance = "OTHER" }, scope with { Server = "replacement" },
                     scope with { Command = "SeriesSearch" }, scope with { Subject = "season:1:3" }
                 })
            (await timing.RejectedAsync(db, scope.Instance, default)).Contains(other).Should().BeFalse();
        var independent = scope with { Instance = "OTHER" };
        await timing.RememberRejectionAsync(db, independent, clock.Now, 600, default);
        for (var i = 0; i < SearchSubmissionTiming.RejectionLimit; i++)
            await timing.RememberRejectionAsync(db, scope with { Subject = $"season:2:{i}" }, clock.Now.AddSeconds(i + 1), 600, default);
        (await timing.RejectedAsync(db, scope.Instance, default)).Contains(scope).Should().BeFalse("inserting beyond the cap evicts only the oldest expiry");
        (await timing.RejectedAsync(db, independent.Instance, default)).Should().Contain(independent);
        (await timing.RejectedAsync(db, scope.Instance, default)).Contains(scope with { Subject = "season:2:0" }).Should().BeTrue();
        var last = scope with { Subject = $"season:2:{SearchSubmissionTiming.RejectionLimit - 1}" };
        (await timing.RejectedAsync(db, scope.Instance, default)).Contains(last).Should().BeTrue();
        await timing.ClearRejectionAsync(db, last, default);
        timing = new SearchSubmissionTiming();
        (await timing.RejectedAsync(db, scope.Instance, default)).Contains(last).Should().BeFalse();
    }

    [Fact]
    public async Task DurableReplacementContextDoesNotApplyProactiveCooldownToOldCandidateReason()
    {
        var executor = CreateTestService(CreateConfigWithRadarr());
        var attempted = new List<int>();
        executor.OnTrigger = candidate =>
        {
            attempted.Add(candidate.ArrId);
            ArrActivityTracking.RecordCandidateRejection();
            return false;
        };

        using var replacement = new SonarrSearchHolds.RetryCompletion("hash/action");
        var result = await executor.ExecuteSearchesAsync("Radarr-test",
        [
            new() { ArrId = 1, Type = "Movie", Reason = "Missing" },
            new() { ArrId = 2, Type = "Movie", Reason = "Missing" }
        ]);
        attempted.Should().Equal(1);
        result.CandidateRejected.Should().BeTrue();
        result.LoopCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task PreviouslyHeldRadarrSearchDoesNotStopAnotherMovie()
    {
        var service = CreateTestService(CreateConfigWithRadarr(searchLoopDelay: 300));
        var clock = new ManualClock();
        service.Clock = clock;
        service.OnTrigger = candidate => candidate.ArrId == 1
            ? throw new RadarrSearchSubmissionUnknownException(previouslyHeld: true)
            : true;

        var result = await service.ExecuteSearchesAsync("Radarr-test",
        [
            new() { ArrId = 1, Type = "Movie", Reason = "Missing" },
            new() { ArrId = 2, Type = "Movie", Reason = "Missing" }
        ], clock.Now.AddMinutes(2), default);

        result.SearchedIds.Should().Equal(2);
        result.Errors.Should().BeEmpty();
        result.HeldSubmissions.Should().Be(1);
        result.BudgetExhausted.Should().BeFalse();
        result.LoopCompleted.Should().BeTrue();
        clock.Delays.Should().BeEmpty();
    }

    [Fact]
    public async Task ItemRestDefersOnlyTheAffectedProactiveItem()
    {
        var config = CreateConfigWithRadarr();
        config.ArrInstances["Radarr-test"].Search.UnsuccessfulSearchRestMinutes = 60;
        var clock = new ManualClock { Now = DateTimeOffset.Parse("2026-11-21T12:00:00Z") };
        var expiry = clock.Now.AddMinutes(1).ToUnixTimeSeconds();
        var service = CreateTestService(config);
        service.Clock = clock;
        service.Pacing = () => new(null, null, Rest: new(new Dictionary<string, long> { ["1:MOVIE"] = expiry }));
        SearchCandidate[] candidates = [new() { ArrId = 1, Type = "Movie", Reason = "Missing" },
            new() { ArrId = 2, Type = "Movie", Reason = "Upgrade" }];
        var result = await service.ExecuteSearchesAsync("Radarr-test", candidates);
        result.SearchedIds.Should().Equal(2);
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(expiry);
        result = await service.ExecuteSearchesAsync("Radarr-test", [candidates[0]]);
        result.SearchedIds.Should().Equal(1);
        service.Pacing = () => throw new InvalidOperationException("Replacements should skip rest.");
        result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1, Type = "Movie", Reason = "Retry" }]);
        result.SearchedIds.Should().Equal(1);
    }

    [Fact]
    public async Task LibraryAndQuietHourGatesHoldProactiveWorkButAllowReplacements()
    {
        var config = CreateConfigWithRadarr();
        var arr = config.ArrInstances["Radarr-test"];
        arr.Search.RequireRadarrAvailability = true;
        var service = CreateTestService(config);
        service.Clock = new ManualClock { Now = DateTimeOffset.Parse("2026-11-21T23:00:00Z") };
        service.Pacing = () => new(null, null, new(new Dictionary<int, SearchLibraryEvidence>
        { [1] = new(null, false), [2] = new(null, true) }));
        SearchCandidate[] candidates = [new() { ArrId = 1, Type = "Movie", Reason = "Missing" },
            new() { ArrId = 2, Type = "Movie", Reason = "Upgrade" }];
        var result = await service.ExecuteSearchesAsync("Radarr-test", candidates);
        result.SearchedIds.Should().Equal(2);
        service.TriggeredCandidates.Clear();
        arr.Search.QuietHoursEnabled = true;
        result = await service.ExecuteSearchesAsync("Radarr-test", candidates);
        result.SearchesTriggered.Should().Be(0);
        service.Pacing = () => throw new InvalidOperationException("Replacements should not observe proactive gates.");
        result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1, Type = "Movie", Reason = "Retry" }]);
        result.SearchedIds.Should().Equal(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TagExclusionDoesNotHoldTheSearchYear(bool changesBeforeSubmission)
    {
        var config = CreateConfigWithRadarr();
        var arr = config.ArrInstances["Radarr-test"];
        arr.Search.SearchByYear = true;
        arr.Search.ExcludeTags = ["skip"];
        var service = CreateTestService(config);
        var observed = 0;
        service.Pacing = () => new(null, null, new(new Dictionary<int, SearchLibraryEvidence>
        {
            [1] = new(changesBeforeSubmission && ++observed == 1 ? [] : ["skip"], null)
        }));

        var result = await service.ExecuteSearchesAsync("Radarr-test",
            [new() { ArrId = 1, Type = "Movie", Reason = "Missing", Year = 2020 }]);

        result.LoopCompleted.Should().BeTrue();
        service.TriggeredCandidates.Should().BeEmpty();
    }

    [Fact]
    public async Task PacingChecksFreshEvidenceAndKeepsReplacementSearchesIndependent()
    {
        var config = CreateConfigWithRadarr();
        config.ArrInstances["Radarr-test"].Search.ActiveDownloadCeiling = 2;
        config.ArrInstances["Radarr-test"].Search.RecentGrabCooldownMinutes = 2;
        var clock = new ManualClock { Now = DateTimeOffset.Parse("2026-11-17T12:00:00Z") };
        var service = CreateTestService(config);
        service.Clock = clock;
        var observed = 0;
        var grabs = new Dictionary<int, long> { [1] = clock.Now.ToUnixTimeSeconds() - 30 };
        service.Pacing = () => new(++observed == 1 ? 1 : 2, grabs);
        SearchCandidate[] candidates = [new() { ArrId = 1, Type = "Movie", Reason = "Missing" },
            new() { ArrId = 2, Type = "Movie", Reason = "Upgrade" }];
        var result = await service.ExecuteSearchesAsync("Radarr-test", candidates);
        result.LoopCompleted.Should().BeFalse();
        service.TriggeredCandidates.Should().BeEmpty();
        observed.Should().Be(2);

        service.Pacing = () => new(1, grabs);
        result = await service.ExecuteSearchesAsync("Radarr-test", candidates);
        result.SearchedIds.Should().Equal(2);
        service.Pacing = () => throw new InvalidOperationException("A replacement search should skip pacing.");
        result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1, Type = "Movie", Reason = "Retry" }]);
        result.SearchedIds.Should().Equal(1);
    }

    [Fact]
    public async Task EmptySearch_ExplainsWhyNothingWasSubmittedAtInformation()
    {
        var logger = new ActivityLogger<SearchExecutor>();
        var service = CreateTestService(CreateConfigWithRadarr(), logger: logger);
        await service.ExecuteSearchesAsync("Radarr-test", []);
        logger.Messages.Should().Contain(m => m.Contains("no candidates") && m.Contains("Radarr-test"));
    }

    private static TorrentarrConfig CreateConfigWithRadarr(int searchLoopDelay = 30, int searchLimit = 5)
    {
        var config = new TorrentarrConfig();
        config.Settings.SearchLoopDelay = searchLoopDelay;
        config.ArrInstances["Radarr-test"] = new ArrInstanceConfig
        {
            URI = "http://localhost:7878",
            APIKey = "test-key",
            Category = "movies-radarr",
            Type = "radarr",
            Managed = true,
            Search = new SearchConfig
            {
                SearchMissing = true,
                SearchLimit = searchLimit
            }
        };
        return config;
    }

    [Fact]
    public async Task Deadline_YieldsBeforeDelayAndPreservesPartialProgress()
    {
        var service = CreateTestService(CreateConfigWithRadarr(searchLoopDelay: 300));
        var clock = new ManualClock(); service.Clock = clock;
        SearchCandidate[] candidates = [new() { ArrId = 1, Type = "Movie" }, new() { ArrId = 2, Type = "Movie" }];
        var result = await service.ExecuteSearchesAsync("Radarr-test", candidates, clock.GetUtcNow().AddMinutes(2), default);
        result.BudgetExhausted.Should().BeTrue();
        result.LoopCompleted.Should().BeFalse();
        result.Errors.Should().BeEmpty();
        result.SearchedIds.Should().Equal(1);
        result.ItemsSearched.Should().Be(1);
        result.SearchesTriggered.Should().Be(1);
        var next = await service.ExecuteSearchesAsync("Radarr-test", candidates.Where(c => !result.SearchedIds.Contains(c.ArrId)),
            clock.GetUtcNow().AddMinutes(10), default);
        next.LoopCompleted.Should().BeTrue();
        service.TriggeredCandidates.Select(c => c.ArrId).Should().Equal(1, 2);
    }

    [Fact]
    public async Task BudgetYield_PreservesRemainingDelayAcrossExecutorScopesAndInstances()
    {
        var config = CreateConfigWithRadarr(searchLoopDelay: 300);
        var other = CreateConfigWithRadarr(searchLoopDelay: 300).ArrInstances["Radarr-test"];
        other.URI = "http://localhost:7879";
        other.Category = "other-movies";
        config.ArrInstances["Other"] = other;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var timing = new SearchSubmissionTiming();
        var clock = new ManualClock();
        var first = CreateTestService(config, dbContext: db, timing: timing); first.Clock = clock;
        SearchCandidate[] candidates = [new() { ArrId = 1 }, new() { ArrId = 2 }];
        var yielded = await first.ExecuteSearchesAsync("Radarr-test", candidates, clock.Now.AddMinutes(2), default);
        yielded.SearchedIds.Should().Equal(1);
        var next = CreateTestService(config, dbContext: db, timing: new SearchSubmissionTiming()); next.Clock = clock;
        var stillPending = await next.ExecuteSearchesAsync("Radarr-test", candidates.Skip(1), clock.Now.AddMinutes(2), default);
        stillPending.BudgetExhausted.Should().BeTrue();
        next.TriggeredCandidates.Should().BeEmpty();
        // A different instance is not held back by this instance's outstanding delay.
        (await next.ExecuteSearchesAsync("Other", candidates.Take(1), clock.Now.AddMinutes(2), default)).SearchesTriggered.Should().Be(1);
        clock.Now += TimeSpan.FromMinutes(1);
        var resumed = await next.ExecuteSearchesAsync("Radarr-test", candidates.Skip(1), clock.Now.AddMinutes(10), default);
        resumed.SearchedIds.Should().Equal(2);
        resumed.LoopCompleted.Should().BeTrue();
        clock.Delays.Should().Equal(TimeSpan.FromMinutes(4));
    }

    [Fact]
    public async Task PacingReservationAfterMissingAcknowledgementRecoversConservativelyAndOnlyOnce()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var timing = new SearchSubmissionTiming();
        var clock = new ManualClock();
        SearchSubmissionTiming.Reservation pending;
        using (var owner = new SearchPredispatchOwnership.ActiveClaim())
        {
            pending = await timing.ReserveAsync(db, "fixture", owner.Id, clock.Now, TimeSpan.FromMinutes(5), default);
            await FluentActions.Awaiting(() => timing.RemainingDelayAsync(db, "fixture", clock.Now, TimeSpan.FromMinutes(5), default)).Should().ThrowAsync<IOException>();
        }
        timing = new SearchSubmissionTiming(); clock.Now += TimeSpan.FromMinutes(30);
        (await timing.RemainingDelayAsync(db, "fixture", clock.Now, TimeSpan.FromMinutes(5), default)).Should().Be(TimeSpan.FromMinutes(5));
        clock.Now += TimeSpan.FromMinutes(1);
        (await timing.RemainingDelayAsync(db, "fixture", clock.Now, TimeSpan.FromMinutes(5), default)).Should().Be(TimeSpan.FromMinutes(4));
        await FluentActions.Awaiting(() => timing.CompleteAsync(db, pending, clock.Now, true)).Should().ThrowAsync<IOException>();
        (await timing.RemainingDelayAsync(db, "other", clock.Now, TimeSpan.FromMinutes(5), default)).Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"LastAtTicks\":0,\"Pending\":null}")]
    [InlineData("{\"LastAtTicks\":\"0\",\"Pending\":null,\"Owner\":null}")]
    [InlineData("{\"LastAtTicks\":1,\"LastAtTicks\":0,\"Pending\":null,\"Owner\":null}")]
    public async Task DamagedCadenceCannotAuthorizeAnotherDispatch(string raw)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        db.MaintenanceState.Add(new() { Key = "FIXTURE||search-cadence:v1", Data = raw }); await db.SaveChangesAsync();
        var timing = new SearchSubmissionTiming(); var clock = new ManualClock();
        await FluentActions.Awaiting(() => timing.RemainingDelayAsync(db, "fixture", clock.Now, TimeSpan.FromMinutes(5), default)).Should().ThrowAsync<InvalidDataException>();
        using var owner = new SearchPredispatchOwnership.ActiveClaim();
        await FluentActions.Awaiting(() => timing.ReserveAsync(db, "fixture", owner.Id, clock.Now, TimeSpan.Zero, default)).Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task SqliteOnlyBackupOfActivePacingReservationRemainsRecoverableWithoutOwnerLease()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-search-timing-backup-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.db");
            var backup = Path.Combine(directory.FullName, "backup.db");
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={source};Pooling=False").Options);
            await db.Database.EnsureCreatedAsync();
            var timing = new SearchSubmissionTiming(); var clock = new ManualClock();
            using var owner = new SearchPredispatchOwnership.ActiveClaim();
            await timing.ReserveAsync(db, "fixture", owner.Id, clock.Now, TimeSpan.FromMinutes(5), default);
            var original = await db.MaintenanceState.AsNoTracking().SingleAsync();
            (await DatabaseHealthService.BackupFileAsync(source, backup, NullLogger.Instance)).Should().BeTrue();
            (await db.MaintenanceState.AsNoTracking().SingleAsync()).Data.Should().Be(original.Data);
            await using var restored = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={backup};Pooling=False").Options);
            (await timing.RemainingDelayAsync(restored, "fixture", clock.Now, TimeSpan.FromMinutes(5), default)).Should().Be(TimeSpan.FromMinutes(5));
            await FluentActions.Awaiting(() => timing.RemainingDelayAsync(db, "fixture", clock.Now, TimeSpan.FromMinutes(5), default)).Should().ThrowAsync<IOException>();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SharedSubmissionGate_CancellationDoesNotLeakTheInstanceLock()
    {
        var timing = new SearchSubmissionTiming();
        var service = CreateTestService(CreateConfigWithRadarr(), timing: timing);
        var gate = timing.Gate("Radarr-test");
        await gate.WaitAsync();
        using var stop = new CancellationTokenSource();
        try
        {
            var waiting = service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }], DateTimeOffset.UtcNow.AddMinutes(10), stop.Token);
            waiting.IsCompleted.Should().BeFalse();
            stop.Cancel();
            await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        }
        finally { gate.Release(); }
        (await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }])).SearchesTriggered.Should().Be(1);
    }

    [Fact]
    public async Task Deadline_RecheckedAfterCapacityReadBeforeProfileChanges()
    {
        var service = CreateTestService(CreateConfigWithRadarr());
        var clock = new ManualClock(); service.Clock = clock;
        var deadline = clock.GetUtcNow().AddMinutes(2);
        service.OnCapacityRead = () => clock.Now = deadline;
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }], deadline, default);
        result.BudgetExhausted.Should().BeTrue();
        service.TriggeredCandidates.Should().BeEmpty();
    }

    [Fact]
    public async Task Deadline_DoesNotShortenConfiguredDelay()
    {
        var service = CreateTestService(CreateConfigWithRadarr(searchLoopDelay: 1));
        var clock = new ManualClock(); service.Clock = clock;
        var started = clock.Now;
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }, new() { ArrId = 2 }],
            clock.Now.AddMinutes(2), default);
        result.LoopCompleted.Should().BeTrue();
        clock.Delays.Should().Equal(TimeSpan.FromSeconds(1));
        (clock.Now - started).Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Deadline_RecheckedAfterWaitingBeforeAnotherSubmission()
    {
        var service = CreateTestService(CreateConfigWithRadarr(searchLoopDelay: 1));
        var clock = new ManualClock(); service.Clock = clock;
        var deadline = clock.GetUtcNow().AddMinutes(2);
        var reads = 0;
        service.OnCapacityRead = () => { if (++reads == 4) clock.Now = deadline; };
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }, new() { ArrId = 2 }], deadline, default);
        result.BudgetExhausted.Should().BeTrue();
        result.SearchedIds.Should().Equal(1);
        result.Errors.Should().BeEmpty();
        service.TriggeredCandidates.Should().ContainSingle();
    }

    [Fact]
    public async Task Deadline_DoesNotSwallowCancellation()
    {
        var service = CreateTestService(CreateConfigWithRadarr());
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await FluentActions.Awaiting(() => service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }],
            DateTimeOffset.UtcNow.AddMinutes(2), stop.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Deadline_WaitsForCapacityWithoutDiscardingSubmissionSpacing()
    {
        var service = CreateTestService(CreateConfigWithRadarr(searchLoopDelay: 300, searchLimit: 1));
        var clock = new ManualClock();
        service.Clock = clock;
        service.OnCapacityRead = () => service.ActiveCommandCount = clock.Now < DateTimeOffset.UnixEpoch.AddMinutes(1) ? 1 : 0;
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }, new() { ArrId = 2 }], clock.Now.AddMinutes(10), default);
        result.SearchesTriggered.Should().Be(2);
        result.LoopCompleted.Should().BeTrue();
        clock.Delays.Should().Equal(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Deadline_PermanentlyFullCapacityYieldsWithoutSearching()
    {
        var service = CreateTestService(CreateConfigWithRadarr(searchLimit: 1));
        var clock = new ManualClock(); service.Clock = clock;
        service.ActiveCommandCount = 1;
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }], clock.Now.AddMinutes(2), default);
        result.BudgetExhausted.Should().BeTrue();
        result.LoopCompleted.Should().BeFalse();
        result.Errors.Should().BeEmpty();
        service.TriggeredCandidates.Should().BeEmpty();
        clock.Delays.Should().Equal(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task CapacityPolling_PropagatesCancellationAndReleasesGate()
    {
        var service = CreateTestService(CreateConfigWithRadarr(searchLimit: 1));
        var clock = new ManualClock(); service.Clock = clock;
        using var stop = new CancellationTokenSource();
        var reads = 0;
        service.ActiveCommandCount = 1;
        service.OnCapacityRead = () => { if (++reads == 2) stop.Cancel(); };
        await FluentActions.Awaiting(() => service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }], clock.Now.AddMinutes(10), stop.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        service.ActiveCommandCount = 0;
        service.OnCapacityRead = null;
        (await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }])).SearchesTriggered.Should().Be(1);
    }

    [Fact]
    public async Task ProgressFailure_PreservesAcceptanceButStopsFurtherSubmissions()
    {
        var service = CreateTestService(CreateConfigWithRadarr());
        service.FailProgressSave = true;
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }, new() { ArrId = 2 }]);
        result.SearchesTriggered.Should().Be(1);
        result.ItemsSearched.Should().Be(0);
        result.SearchedIds.Should().BeEmpty();
        result.Errors.Should().ContainSingle();
        result.LoopCompleted.Should().BeFalse();
        service.TriggeredCandidates.Should().ContainSingle();
    }

    [Fact]
    public async Task AcceptedSearch_RealProgressSaveFailureIsNotAcknowledged()
    {
        var config = CreateConfigWithRadarr();
        await using var db = new RejectingProgressDb(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Movies.Add(new() { ArrId = 1, ArrInstance = "Radarr-test" });
        await db.SaveChangesAsync();
        db.RejectWrites = true;

        var service = new TriggerOnlySearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        var result = await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }, new() { ArrId = 2 }]);
        result.SearchesTriggered.Should().Be(1);
        result.SearchedIds.Should().BeEmpty();
        result.Errors.Should().ContainSingle();
        result.LoopCompleted.Should().BeFalse();
        db.ChangeTracker.Clear();
        (await db.Movies.SingleAsync()).Searched.Should().BeFalse();
    }

    [Fact]
    public async Task ImmediateReplacement_DoesNotWaitForAnotherSubmissionGate()
    {
        var timing = new SearchSubmissionTiming();
        var service = CreateTestService(CreateConfigWithRadarr(), timing: timing);
        var gate = timing.Gate("Radarr-test");
        await gate.WaitAsync();
        try
        {
            var pending = service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1, Reason = "Retry" }]);
            pending.IsCompleted.Should().BeTrue();
            var result = await pending;
            result.LoopCompleted.Should().BeFalse();
            result.SearchesTriggered.Should().Be(0);
            result.Errors.Should().BeEmpty();
        }
        finally { gate.Release(); }
    }

    [Fact]
    public async Task ConfigurationPublicationDuringCapacityRead_DefersBeforeSubmission()
    {
        var config = CreateConfigWithRadarr();
        var service = CreateTestService(config);
        service.OnCapacityRead = () => config.Apply(config, 2);
        using var snapshot = config.BeginOperation();
        await FluentActions.Awaiting(() => service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }], DateTimeOffset.UtcNow.AddMinutes(10), default))
            .Should().ThrowAsync<ConfigurationBusyException>();
        service.TriggeredCandidates.Should().BeEmpty();
    }

    [Fact]
    public async Task ConfigurationSignal_InterruptsSubmissionDelayBeforeAnotherCommand()
    {
        var config = CreateConfigWithRadarr(searchLoopDelay: 300);
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.WaitForChangeAsync(0, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback(() => config.Apply(config, 2)).Returns(Task.CompletedTask);

        var service = new TestSearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db),
            configReloader: reloader.Object);
        using var snapshot = config.BeginOperation();
        await FluentActions.Awaiting(() => service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }, new() { ArrId = 2 }]))
            .Should().ThrowAsync<ConfigurationBusyException>();
        service.TriggeredCandidates.Should().ContainSingle();
        reloader.Verify(r => r.WaitForChangeAsync(0, It.Is<TimeSpan>(d => d.TotalSeconds > 299 && d.TotalSeconds <= 300), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnrelatedPublication_DoesNotShortenSearchSpacing()
    {
        var config = CreateConfigWithRadarr(searchLoopDelay: 30);
        var components = ConfigurationDependencies.Calculate(Newtonsoft.Json.JsonConvert.SerializeObject(config), 1);
        config.Apply(config, 1, components);
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var reloader = new Mock<IConfigReloader>();
        var clock = new ManualClock();
        var waits = new List<TimeSpan>();
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback((long _, TimeSpan delay, CancellationToken _) =>
            {
                waits.Add(delay);
                if (waits.Count == 1)
                {
                    clock.Now += TimeSpan.FromSeconds(3);
                    config.Apply(config, 2, components);
                }
                else clock.Now += delay;
            }).Returns(Task.CompletedTask);

        var service = new TestSearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db),
            configReloader: reloader.Object)
        { Clock = clock };
        using var snapshot = config.BeginOperation("Radarr-test");

        await service.ExecuteSearchesAsync("Radarr-test", [new() { ArrId = 1 }, new() { ArrId = 2 }]);

        waits.Should().Equal(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(27));
        service.TriggeredCandidates.Should().HaveCount(2);
    }

    private sealed class RejectingProgressDb(DbContextOptions<TorrentarrDbContext> options) : TorrentarrDbContext(options)
    {
        public bool RejectWrites { get; set; }
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
            => RejectWrites ? Task.FromException<int>(new IOException("Database unavailable")) : base.SaveChangesAsync(cancellationToken);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public List<TimeSpan> Delays { get; } = [];
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            Now += dueTime;
            return new Timer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    [Fact]
    public void Constructor_CreatesInstance()
    {
        var service = CreateService();
        service.Should().NotBeNull();
    }

    [Fact]
    public void CanSearch_WhenUnderLimit_ReturnsTrue()
    {
        var service = CreateService();

        var result = service.CanSearch(2, 5);

        result.Should().BeTrue();
    }

    [Fact]
    public void CanSearch_WhenAtLimit_ReturnsFalse()
    {
        var service = CreateService();

        var result = service.CanSearch(5, 5);

        result.Should().BeFalse();
    }

    [Fact]
    public void CanSearch_WhenOverLimit_ReturnsFalse()
    {
        var service = CreateService();

        var result = service.CanSearch(10, 5);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteSearchesAsync_NoInstance_ReturnsEmpty()
    {
        var service = CreateService();
        var candidates = new List<SearchCandidate>
        {
            new() { ArrId = 1, Title = "Test Movie", Type = "Movie" }
        };

        var result = await service.ExecuteSearchesAsync("nonexistent", candidates);

        result.SearchesTriggered.Should().Be(0);
        result.SearchedIds.Should().BeEmpty();
        result.LoopCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteSearchesAsync_NoCandidates_ReturnsEmpty()
    {
        var config = CreateConfigWithRadarr();
        var service = CreateService(config);

        var result = await service.ExecuteSearchesAsync("Radarr-test", Enumerable.Empty<SearchCandidate>());

        result.SearchesTriggered.Should().Be(0);
        result.LoopCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteSearchesAsync_OrdersByPriority()
    {
        var config = CreateConfigWithRadarr();
        var service = CreateTestService(config);
        var candidates = new List<SearchCandidate>
        {
            new() { ArrId = 1, Title = "Upgrade Movie", Type = "Movie", Priority = 4, Reason = "Upgrade" },
            new() { ArrId = 2, Title = "Missing Movie", Type = "Movie", Priority = 1, Reason = "Missing" },
            new() { ArrId = 3, Title = "CF Movie", Type = "Movie", Priority = 2, Reason = "CustomFormat" }
        };

        var result = await service.ExecuteSearchesAsync("Radarr-test", candidates);

        result.SearchedIds.Should().ContainInOrder(2, 3, 1);
        service.TriggeredCandidates.Select(c => c.ArrId).Should().ContainInOrder(2, 3, 1);
        result.LoopCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteSearchesAsync_PrioritizesTodaysReleases()
    {
        var config = CreateConfigWithRadarr();
        var service = CreateTestService(config);
        var candidates = new List<SearchCandidate>
        {
            new() { ArrId = 1, Title = "Old Episode", Type = "Episode", Priority = 1, IsTodaysRelease = false },
            new() { ArrId = 2, Title = "Today Episode", Type = "Episode", Priority = 1, IsTodaysRelease = true }
        };

        var result = await service.ExecuteSearchesAsync("Radarr-test", candidates);

        result.SearchedIds.Should().ContainInOrder(2, 1);
        service.TriggeredCandidates.Select(c => c.ArrId).Should().ContainInOrder(2, 1);
    }

    [Fact]
    public async Task GetActiveCommandCountAsync_NoInstance_ReturnsZero()
    {
        var service = CreateService();

        var result = await service.GetActiveCommandCountAsync("nonexistent");

        result.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteSearchesAsync_RespectsSearchLimit()
    {
        var config = CreateConfigWithRadarr(searchLoopDelay: 0, searchLimit: 2);
        var service = CreateTestService(config);
        service.ActiveCommandCount = 2;
        var candidates = new List<SearchCandidate>
        {
            new() { ArrId = 1, Title = "Movie 1", Type = "Movie", Priority = 1 },
            new() { ArrId = 2, Title = "Movie 2", Type = "Movie", Priority = 1 },
            new() { ArrId = 3, Title = "Movie 3", Type = "Movie", Priority = 1 }
        };

        var result = await service.ExecuteSearchesAsync("Radarr-test", candidates);

        result.SearchedIds.Should().BeEmpty();
        service.TriggeredCandidates.Should().BeEmpty();
        result.LoopCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteSearchesAsync_ReadarrBooks_OrdersAndTriggers()
    {
        var config = new TorrentarrConfig();
        config.Settings.SearchLoopDelay = 1;
        config.ArrInstances["Readarr-Books"] = new ArrInstanceConfig
        {
            URI = "http://localhost:8787",
            APIKey = "test-key",
            Category = "readarr-books",
            Type = "readarr",
            Managed = true,
            Search = new SearchConfig { SearchMissing = true, SearchLimit = 5 }
        };
        var service = CreateTestService(config);
        var candidates = new List<SearchCandidate>
        {
            new() { ArrId = 2, Title = "Upgrade Book", Type = "Book", Priority = 4, AuthorId = 1, BookId = 2 },
            new() { ArrId = 1, Title = "Missing Book", Type = "Book", Priority = 1, AuthorId = 1, BookId = 1 }
        };

        var result = await service.ExecuteSearchesAsync("Readarr-Books", candidates);

        result.SearchedIds.Should().ContainInOrder(1, 2);
        service.TriggeredCandidates.Select(c => c.Type).Should().OnlyContain(t => t == "Book");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldRadarrSearchAllowsProactiveTraversalButKeepsReplacement(bool replacement)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        const string instance = "Radarr-held";
        var config = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "radarr", URI = "http://localhost:7878", Category = "movies" };
        config.ArrInstances[instance] = arr;
        if (replacement)
        {
            db.SonarrSearchRetries.Add(new()
            {
                ArrInstance = instance,
                DownloadId = "ABC",
                ActionId = "prior",
                Server = ArrActivityTracking.ServerKey(arr),
                OwnerCategory = arr.Category,
                CandidatesJson = """[{"ArrId":8,"Type":"Movie","Reason":"Retry"}]"""
            });
            await db.SaveChangesAsync();
        }
        var executor = new HoldingRadarrExecutor(config, db);
        if (replacement)
        {
            await SonarrRetryQueue.ExecuteAsync(db, executor, instance, NullLogger.Instance, default, arr);
            (await db.SonarrSearchRetries.SingleAsync()).CandidatesJson.Should().Contain("8");
        }
        else
        {
            var held = await executor.ExecuteSearchesAsync(instance, [new() { ArrId = 8, Type = "Movie", Reason = "Missing" }]);
            held.LoopCompleted.Should().BeTrue("the year cursor may advance past already-held work");
            held.Errors.Should().BeEmpty();
            held.HeldSubmissions.Should().Be(1);
            held.ItemsSearched.Should().Be(0);
        }
    }

    private sealed class HoldingRadarrExecutor(TorrentarrConfig config, TorrentarrDbContext db)
        : SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db))
    {
        public override Task<int> GetActiveCommandCountAsync(string instance, CancellationToken ct = default)
            => Task.FromResult(0);

        protected override Task<bool> TriggerSearchForCandidateAsync(string instance, ArrInstanceConfig arr, SearchCandidate candidate,
            bool useSeriesSearch, CancellationToken ct) => throw new Torrentarr.Infrastructure.ApiClients.Arr.RadarrSearchSubmissionUnknownException(previouslyHeld: true);
    }

    [Fact]
    public async Task MarkAsSearched_ScopesToArrInstance()
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new TorrentarrDbContext(options);
        db.Books.AddRange(
            new BookFilesModel
            {
                EntryId = 1,
                ArrInstance = "Readarr-Books",
                Title = "Target",
                ArrId = 10,
                Searched = false,
                Upgrade = false
            },
            new BookFilesModel
            {
                EntryId = 2,
                ArrInstance = "Readarr-Comics",
                Title = "Other instance",
                ArrId = 10,
                Searched = false,
                Upgrade = false
            });
        await db.SaveChangesAsync();

        var config = new TorrentarrConfig();
        config.Settings.SearchLoopDelay = 0;
        config.ArrInstances["Readarr-Books"] = new ArrInstanceConfig
        {
            URI = "http://localhost:8787",
            APIKey = "test-key",
            Category = "readarr-books",
            Type = "readarr",
            Search = new SearchConfig { SearchLimit = 5 }
        };

        var service = new TriggerOnlySearchExecutor(
            NullLogger<SearchExecutor>.Instance,
            config,
            db,
            new QualityProfileSwitcherService(
                NullLogger<QualityProfileSwitcherService>.Instance,
                db));

        await service.ExecuteSearchesAsync("Readarr-Books",
        [
            new SearchCandidate { ArrId = 10, Title = "Target", Type = "Book" }
        ]);

        var books = await db.Books.OrderBy(b => b.EntryId).ToListAsync();
        books[0].Searched.Should().BeTrue();
        books[0].Upgrade.Should().BeTrue();
        books[1].Searched.Should().BeFalse();
        books[1].Upgrade.Should().BeFalse();
    }
}

internal sealed class TestSearchExecutor : SearchExecutor
{
    public bool TriggerAccepted { get; set; } = true;
    public Func<SearchCandidate, bool>? OnTrigger { get; set; }
    public bool FailProgressSave { get; set; }
    public int ActiveCommandCount { get; set; }
    public Action? OnCapacityRead { get; set; }
    public Func<SearchPacingObservation>? Pacing { get; set; }
    public List<SearchCandidate> TriggeredCandidates { get; } = new();

    public TestSearchExecutor(
        ILogger<SearchExecutor> logger,
        TorrentarrConfig config,
        TorrentarrDbContext db,
        QualityProfileSwitcherService profileSwitcher, SearchSubmissionTiming? timing = null, IConfigReloader? configReloader = null, IOperationalIssueReporter? issues = null)
        : base(logger, config, db, profileSwitcher, issues, timing ?? new SearchSubmissionTiming(), configReloader)
    {
    }

    public override Task<int> GetActiveCommandCountAsync(string instanceName, CancellationToken cancellationToken = default)
    {
        OnCapacityRead?.Invoke();
        return Task.FromResult(ActiveCommandCount);
    }

    internal override Task<SearchPacingObservation> ObservePacingAsync(ArrInstanceConfig arr, CancellationToken ct) =>
        Pacing == null ? base.ObservePacingAsync(arr, ct) : Task.FromResult(Pacing());

    protected override Task<bool> TriggerSearchForCandidateAsync(
        string instanceName,
        ArrInstanceConfig arrConfig,
        SearchCandidate candidate,
        bool useSeriesSearch,
        CancellationToken cancellationToken)
    {
        TriggeredCandidates.Add(candidate);
        return Task.FromResult(OnTrigger?.Invoke(candidate) ?? TriggerAccepted);
    }

    protected override Task MarkAsSearchedAsync(
        string instanceName,
        ArrInstanceConfig arrConfig,
        SearchCandidate candidate,
        CancellationToken cancellationToken)
        => FailProgressSave ? Task.FromException(new IOException("Progress save failed")) : Task.CompletedTask;
}

internal sealed class TriggerOnlySearchExecutor : SearchExecutor
{
    public TriggerOnlySearchExecutor(
        ILogger<SearchExecutor> logger,
        TorrentarrConfig config,
        TorrentarrDbContext db,
        QualityProfileSwitcherService profileSwitcher)
        : base(logger, config, db, profileSwitcher)
    {
    }

    public override Task<int> GetActiveCommandCountAsync(string instanceName, CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    protected override Task<bool> TriggerSearchForCandidateAsync(
        string instanceName,
        ArrInstanceConfig arrConfig,
        SearchCandidate candidate,
        bool useSeriesSearch,
        CancellationToken cancellationToken)
        => Task.FromResult(true);
}

public class SearchCandidateTests
{
    [Fact]
    public void SearchCandidate_Defaults()
    {
        var candidate = new SearchCandidate();

        candidate.ArrId.Should().Be(0);
        candidate.Title.Should().BeEmpty();
        candidate.Type.Should().BeEmpty();
        candidate.Reason.Should().BeEmpty();
        candidate.Priority.Should().Be(0);
        candidate.IsTodaysRelease.Should().BeFalse();
    }

    [Fact]
    public void SearchCandidate_WithProperties()
    {
        var candidate = new SearchCandidate
        {
            ArrId = 123,
            Title = "Test Movie",
            Type = "Movie",
            Reason = "Missing",
            Priority = 1,
            Year = 2024,
            SeriesId = 456,
            SeasonNumber = 1,
            EpisodeNumber = 1,
            IsTodaysRelease = true
        };

        candidate.ArrId.Should().Be(123);
        candidate.Title.Should().Be("Test Movie");
        candidate.Type.Should().Be("Movie");
        candidate.Reason.Should().Be("Missing");
        candidate.Priority.Should().Be(1);
        candidate.Year.Should().Be(2024);
        candidate.SeriesId.Should().Be(456);
        candidate.SeasonNumber.Should().Be(1);
        candidate.EpisodeNumber.Should().Be(1);
        candidate.IsTodaysRelease.Should().BeTrue();
    }
}

using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class ClientScanSchedulingTests
{
    [Fact]
    public async Task FilteredProcessingAndSeeding_DoNotReadOrMutateOtherClients()
    {
        var fast = Client(); var slow = Client();
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fast"] = fast.Object, ["slow"] = slow.Object });
        var config = Configuration();
        config.Settings.Tagless = true;
        using var db = Database();
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding);
        var due = new HashSet<string> { "fast" };
        await processor.ProcessTorrentsAsync("movies", due);
        await seeding.UpdateSeedingTagsAsync("movies", due);
        await seeding.RemoveCompletedTorrentsAsync("movies", due);
        fast.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        slow.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task ProtectionInspectionStartsAnotherClientWhileFirstInventoryIsBlocked()
    {
        var fast = Client();
        var slow = Client();
        var third = Client();
        var thirdObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fast.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string? _, string? _, CancellationToken ct) =>
            {
                blocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new List<TorrentInfo>();
            });
        slow.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string? _, string? _, CancellationToken ct) =>
            {
                observed.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new List<TorrentInfo>();
            });
        third.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => thirdObserved.TrySetResult()).ReturnsAsync([]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("fast")).Returns(fast.Object);
        registry.Setup(r => r.GetClient("slow")).Returns(slow.Object);
        registry.Setup(r => r.GetClient("third")).Returns(third.Object);
        var config = Configuration();
        config.TorrentClients["third"] = new() { Host = "fixture" };
        using var provider = new ServiceCollection()
            .AddScoped(_ => Database())
            .AddSingleton(Mock.Of<ISeedingService>())
            .BuildServiceProvider();
        using var service = new TorrentAutomationService(config, registry.Object,
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var inspection = service.InspectProtectionAsync(cancellation.Token);
        try
        {
            await Task.WhenAll(blocked.Task, observed.Task, thirdObserved.Task).WaitAsync(cancellation.Token);
            inspection.IsCompleted.Should().BeFalse();
        }
        finally
        {
            await cancellation.CancelAsync();
            await FluentActions.Awaiting(() => inspection).Should().ThrowAsync<OperationCanceledException>();
        }
    }

    [Fact]
    public async Task ConfirmedMissingTrackerTargetDoesNotAbortProtectionSweepOrPersistStaleSubject()
    {
        var client = Client();
        var gone = new TorrentInfo { Hash = "gone", AddedOn = 1, IsPrivate = false };
        var healthy = new TorrentInfo { Hash = "healthy", AddedOn = 2, IsPrivate = false };
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([gone, healthy]);
        client.Setup(c => c.GetTorrentTrackersAsync(gone.Hash, It.IsAny<CancellationToken>())).ThrowsAsync(new NativeTorrentAbsentException());
        client.Setup(c => c.GetTorrentTrackersAsync(healthy.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("fast")).Returns(client.Object);
        var root = TestPaths.CreateTempSubdirectory("torrentarr-confirmed-absent-");
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={Path.Combine(root.FullName, "state.db")};Pooling=False").Options;
            using var db = new TorrentarrDbContext(options);
            db.Database.EnsureCreated();
            using var provider = new ServiceCollection().AddScoped(_ => new TorrentarrDbContext(options)).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
            using var service = new TorrentAutomationService(Configuration(), registry.Object,
                provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
            await service.InspectProtectionAsync(default);
            service.ObservedIdentity(db, "fast", gone.Hash).Should().BeNull();
            service.ObservedIdentity(db, "fast", healthy.Hash).Should().NotBeNull();
            service.GetStatus().Inspections.Single(x => x.ClientInstanceId == "fast").ConsecutiveFailures.Should().Be(0);
            client.Verify(c => c.GetTorrentTrackersAsync(healthy.Hash, It.IsAny<CancellationToken>()), Times.Once());
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task ProtectionInspectionLimitsConcurrentTrackerFetchesPerClient()
    {
        var client = Client();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 6).Select(i => new TorrentInfo { Hash = $"hash-{i}", IsPrivate = false }).ToList());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var threeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exceededLimit = new TaskCompletionSource();
        var inFlight = 0;
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) =>
            {
                var active = Interlocked.Increment(ref inFlight);
                if (active == 3) threeStarted.TrySetResult();
                if (active > 3) exceededLimit.TrySetResult();
                try { await release.Task.WaitAsync(ct); }
                finally { Interlocked.Decrement(ref inFlight); }
                return new List<TorrentTracker>();
            });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("fast")).Returns(client.Object);
        using var provider = new ServiceCollection().AddScoped(_ => Database()).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        using var service = new TorrentAutomationService(Configuration(), registry.Object,
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var inspection = service.InspectProtectionAsync(cancellation.Token);
        try { await threeStarted.Task.WaitAsync(cancellation.Token); }
        finally
        {
            release.TrySetResult();
            await inspection;
        }
        exceededLimit.Task.IsCompleted.Should().BeFalse();
        client.Verify(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(6));
    }

    [Fact]
    public async Task ProtectionInspections_FollowClientIntervalsAndKeepFailureBackoff()
    {
        var fast = Client(); var slow = Client();
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("fast")).Returns(fast.Object);
        registry.Setup(r => r.GetClient("slow")).Returns(slow.Object);
        var config = Configuration();
        using var provider = new ServiceCollection().AddScoped(_ => Database()).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var clock = new ScanClock();
        using var service = new TorrentAutomationService(config, registry.Object,
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { Clock = clock };
        await service.InspectProtectionAsync(default);
        clock.Now += TimeSpan.FromSeconds(5);
        await service.InspectProtectionAsync(default);
        fast.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        slow.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        fast.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("offline"));
        clock.Now += TimeSpan.FromSeconds(5);
        await service.InspectProtectionAsync(default);
        clock.Now += TimeSpan.FromSeconds(5);
        await service.InspectProtectionAsync(default);
        fast.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(120);
        await service.InspectProtectionAsync(default);
        slow.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("unavailable")]
    [InlineData("mixed")]
    [InlineData("retired")]
    [InlineData("busy")]
    [InlineData("restart-warning")]
    public async Task QBitOnlyCategoryLoop_ProcessesOnlyDueClientsAndStopsCleanly(string scenario)
    {
        var clock = new ScanClock();
        var config = Configuration();
        if (scenario != "normal")
        {
            config.TorrentClients["fast"].TorrentScanIntervalSeconds = 30;
            config.TorrentClients["slow"].TorrentScanIntervalSeconds = 600;
        }
        if (scenario == "mixed") config.TorrentClients["missing"] = new() { Host = "fixture", ManagedCategories = ["movies"], TorrentScanIntervalSeconds = 600 };
        var seen = new List<HashSet<string>>();
        var partial = new List<(DateTimeOffset At, HashSet<string> Ids)>();
        var full = new List<HashSet<string>>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var verified = false;
        var processor = new Mock<ITorrentProcessor>();
        if (scenario == "restart-warning")
            processor.Setup(p => p.HasUnresolvedProcessingFailureAsync("movies", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var slow = new HashSet<string> { "slow" };
        processor.Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string>? ids, CancellationToken ct) =>
            {
                seen.Add(ids!.ToHashSet());
                if (scenario == "mixed")
                    throw new TorrentProcessingUnavailableException("client offline", new HashSet<string> { "fast" }, new HashSet<string> { "missing" });
                if (scenario == "unavailable") throw new TorrentProcessingUnavailableException("client offline", unavailableClientIds: slow);
                if (scenario == "retired") throw new TorrentProcessingDeferredException(slow);
                if (scenario == "busy") throw new TorrentProcessingDeferredException(slow, new HashSet<string>());
                if (clock.Now >= DateTimeOffset.UnixEpoch.AddSeconds(120)) stop.Cancel();
                return Task.CompletedTask;
            });
        processor.Setup(p => p.ProcessDeferredTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string> ids, CancellationToken ct) =>
            {
                partial.Add((clock.Now, ids.ToHashSet()));
                if (scenario == "unavailable" && clock.Now < DateTimeOffset.UnixEpoch.AddSeconds(35))
                    throw new TorrentProcessingUnavailableException("still offline", unavailableClientIds: slow);
                return Task.CompletedTask;
            });
        processor.Setup(p => p.ProcessRecoveryTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string> ids, CancellationToken ct) =>
            {
                full.Add(ids.ToHashSet());
                if (scenario == "restart-warning" && full.Count == 1)
                    throw new TorrentProcessingUnavailableException("still offline", unavailableClientIds: slow);
                verified = true;
                return Task.CompletedTask;
            });
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (verified) stop.Cancel();
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>());
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var provider = new ServiceCollection().AddSingleton(processor.Object).AddSingleton(Mock.Of<ISeedingService>())

            .AddSingleton(new QBitCategoryEnsureService(NullLogger<QBitCategoryEnsureService>.Instance, config, registry.Object)).BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var states = new ProcessStateManager();
        var logger = new Mock<ILogger<QBitCategoryWorkerManager>>();
        using var manager = new QBitCategoryWorkerManager(logger.Object, config, scopes, states, connectivity.Object, reloader.Object)
        { Clock = clock };
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(QBitCategoryWorkerManager).GetMethod("RunCategoryLoopAsync", flags)!
            .Invoke(manager, ["movies", "state", stop.Token])!;
        try { await running; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (scenario == "normal")
        {
            seen.Should().HaveCount(25);
            seen.Count(ids => ids.Contains("slow")).Should().Be(2);
            seen.Should().OnlyContain(ids => ids.Contains("fast"));
            partial.Should().BeEmpty();
            full.Should().BeEmpty();
            return;
        }
        verified.Should().BeTrue();
        seen.Should().HaveCount(scenario == "restart-warning" ? 0 : 1);
        var expected = scenario == "mixed" ? new[] { "fast", "slow", "missing" } : ["fast", "slow"];
        if (seen.Count > 0) seen[0].Should().BeEquivalentTo(expected);
        full.Should().HaveCount(scenario == "restart-warning" ? 2 : 1).And.OnlyContain(ids => ids.SetEquals(expected));
        partial.Should().HaveCount(scenario == "unavailable" ? 7 : 1);
        partial[0].At.Should().Be(DateTimeOffset.UnixEpoch.AddSeconds(5));
        if (scenario == "mixed") partial[0].Ids.Should().BeEquivalentTo(["fast", "missing"]);
        else partial[0].Ids.Should().Equal("slow");
        if (scenario == "unavailable")
        {
            partial.Single(p => p.At == DateTimeOffset.UnixEpoch.AddSeconds(30)).Ids.Should().BeEquivalentTo(["fast", "slow"]);
            partial.Last().At.Should().Be(DateTimeOffset.UnixEpoch.AddSeconds(35));
            partial.Last().Ids.Should().Equal("slow");
        }
        logger.Invocations.Where(i => i.Method.Name == "Log").Should().NotContain(i => (LogLevel)i.Arguments[0]! == LogLevel.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QBitOnlyCategoryRecoveryWaitsForFullCadenceAndRetainsIssueUntilFullProof(bool missing)
    {
        var clock = new ScanClock();
        var config = Configuration();
        config.TorrentClients["fast"].TorrentScanIntervalSeconds = 30;
        config.TorrentClients["slow"].TorrentScanIntervalSeconds = 600;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var processor = new Mock<ITorrentProcessor>();
        var seen = new List<(string Kind, DateTimeOffset At, HashSet<string> Ids)>();
        bool recovered = false;
        processor.Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string>? ids, CancellationToken _) =>
            {
                seen.Add(("normal", clock.Now, ids!.ToHashSet()));
                throw new IOException("Synthetic genuine failure");
            });
        processor.Setup(p => p.ProcessDeferredTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string> ids, CancellationToken _) =>
            {
                seen.Add(("partial", clock.Now, ids.ToHashSet()));
                return Task.CompletedTask;
            });
        processor.Setup(p => p.ProcessRecoveryTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string> ids, CancellationToken _) =>
            {
                seen.Add(("full", clock.Now, ids.ToHashSet()));
                if (missing && seen.Count(s => s.Kind == "full") == 1)
                    throw new TorrentProcessingUnavailableException("Slow client unavailable", unavailableClientIds: new HashSet<string> { "slow" });
                recovered = true;
                return Task.CompletedTask;
            });
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (recovered) stop.Cancel();
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>());
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var provider = new ServiceCollection().AddSingleton(processor.Object).AddSingleton(Mock.Of<ISeedingService>())

            .AddSingleton(new QBitCategoryEnsureService(NullLogger<QBitCategoryEnsureService>.Instance, config, registry.Object)).BuildServiceProvider();
        using var manager = new QBitCategoryWorkerManager(NullLogger<QBitCategoryWorkerManager>.Instance, config,
            provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), connectivity.Object, reloader.Object)
        { Clock = clock };
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(QBitCategoryWorkerManager).GetMethod("RunCategoryLoopAsync", flags)!
            .Invoke(manager, ["movies", "state", stop.Token])!;
        try { await running; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        recovered.Should().BeTrue();
        seen.Where(s => s.Kind == "normal").Should().ContainSingle();
        seen.Where(s => s.Kind == "partial" && s.At < DateTimeOffset.UnixEpoch.AddSeconds(600))
            .Should().HaveCount(19).And.OnlyContain(s => s.Ids.Count == 1 && s.Ids.Contains("fast"));
        var full = seen.Where(s => s.Kind == "full").ToList();
        full.Should().HaveCount(missing ? 2 : 1);
        full[0].At.Should().Be(DateTimeOffset.UnixEpoch.AddSeconds(600));
        foreach (var scan in full) scan.Ids.Should().BeEquivalentTo(["fast", "slow"]);
        if (missing)
        {
            var partial = seen.Single(s => s.Kind == "partial" && s.At >= DateTimeOffset.UnixEpoch.AddSeconds(600));
            partial.At.Should().Be(DateTimeOffset.UnixEpoch.AddSeconds(605));
            partial.Ids.Should().Equal("slow");
            full[1].At.Should().Be(partial.At);
        }
    }

    private static Mock<ITorrentClient> Client()
    {
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return client;
    }
    private static TorrentarrConfig Configuration()
    {
        var config = new TorrentarrConfig();
        config.Settings.LoopSleepTimer = 3600;
        config.TorrentClients["fast"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 5, ManagedCategories = ["movies"] };
        config.TorrentClients["slow"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 120, ManagedCategories = ["movies"] };
        return config;
    }
    private static TorrentarrDbContext Database() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private sealed class ScanClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Host.Tests;

public class ProcessOrchestratorServiceTests
{
    [Fact]
    public async Task FailedCategoryRemovalReceivesExactObservedTorrent()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture" };
        var target = new TorrentInfo
        {
            Hash = "failed",
            ClientInstanceId = "one",
            Category = config.Settings.FailedCategory,
            AddedOn = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds(),
            SavePath = "/downloads",
            ContentPath = "/downloads/failed",
            EndpointBinding = "fixture"
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([target]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(true, false, 0));
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), deletion.Object);
        var method = typeof(ProcessOrchestratorService).GetMethod("ProcessSpecialCategoriesAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service, [CancellationToken.None, new HashSet<string> { "one" }])!;
        deletion.Verify(d => d.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == target.Hash && t.AddedOn == target.AddedOn
            && t.EndpointBinding == target.EndpointBinding && t.Category == target.Category), TorrentRemovalIntent.SeedingLimit,
            It.IsAny<CancellationToken>()), Times.Once());
        deletion.Verify(d => d.RemoveTorrentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("special", "success")]
    [InlineData("special", "failure")]
    [InlineData("category", "success")]
    [InlineData("category", "failure")]
    [InlineData("priority", "success")]
    [InlineData("priority", "fallback")]
    [InlineData("priority", "failure")]
    [InlineData("category", "shutdown")]
    public async Task InventoryObservation_OnlyConfirmedAbsenceOrPresentInterruptionFencesTimers(string operation, string outcome)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        var seen = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10;
        foreach (var (client, hash, category) in new[] { ("ONE", "MISSING", "movies"), ("ONE", "OTHER", "tv"), ("ONE", "PRESENT-UP", "tv"), ("ONE", "PRESENT-DL", "tv"), ("ONE", "PRESENT-MOVIE", "movies"), ("SIBLING", "MISSING", "movies") })
        {
            foreach (var kind in new[] { "download-observation", "upload", "download" })
                db.TorrentTimers.Add(new()
                {
                    Client = client,
                    Hash = hash,
                    AddedOn = 1,
                    Category = category,
                    Kind = kind,
                    Evidence = "fixture",
                    ObservedAtUtc = seen,
                    StartedAtUtc = seen,
                    ExpiresAtUtc = seen + 60
                });
        }
        await db.SaveChangesAsync();
        using var ct = new CancellationTokenSource();
        var clientMock = new Mock<ITorrentClient>();
        // The complete response contains an unmanaged category; local filtering must not retire it.
        List<TorrentInfo> full =
        [
            new() { Hash = "present-up", AddedOn = 1, Category = "tv", State = "stalledUP", Progress = 1, NumSeeds = 0, NumLeechs = 0, Uploaded = 0 },
            new() { Hash = "present-dl", AddedOn = 1, Category = "tv", State = "stalledDL", Progress = 0.3 },
            new() { Hash = "present-movie", AddedOn = 1, Category = "movies", State = "stalledUP", Progress = 1, NumSeeds = 0, NumLeechs = 0, Uploaded = 0 }
        ];
        clientMock.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? category, string? _, CancellationToken _) => category == null ? full : full.Where(t => t.Category == category).ToList());
        if (outcome == "failure")
            clientMock.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("fixture read failure"));
        if (outcome == "fallback")
            clientMock.Setup(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>())).ThrowsAsync(new NotSupportedException());
        if (outcome == "shutdown") ct.Cancel();
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = clientMock.Object });
        var seeding = Mock.Of<ISeedingService>();
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(seeding).BuildServiceProvider();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var categories = new HashSet<string> { "movies" };
        var clients = new HashSet<string> { "one" };
        var method = typeof(ProcessOrchestratorService).GetMethod(operation switch
        {
            "special" => "ProcessSpecialCategoriesAsync",
            "category" => "PreSortTrackerTagSyncAsync",
            _ => "SortManagedTorrentsByTrackerPriorityAsync"
        },
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        object[] args = operation switch
        {
            "special" => [ct.Token, clients],
            "category" => [seeding, categories, clients, ct.Token],
            _ => [categories, clients, ct.Token]
        };
        if (outcome == "shutdown")
            await FluentActions.Awaiting(() => (Task)method.Invoke(service, args)!).Should().ThrowAsync<OperationCanceledException>();
        else await (Task)method.Invoke(service, args)!;
        var timers = db.TorrentTimers.AsNoTracking().ToList();
        timers.Where(t => t.Client == "SIBLING").Should().OnlyContain(t => t.StartedAtUtc == seen);
        foreach (var timer in timers.Where(t => t.Client == "ONE"))
        {
            bool reset = outcome is "success" or "fallback"
                    && (timer.Hash switch
                    {
                        "PRESENT-MOVIE" => timer.Kind == "download-observation",
                        "PRESENT-UP" => operation != "category" && timer.Kind == "download-observation",
                        "PRESENT-DL" => operation != "category" && timer.Kind == "upload",
                        _ => operation != "category"
                    });
            // Only a successful complete inventory establishes absence; a failed read or category-filtered omission does not.
            // An incompatible observed state only interrupts the relevant observation clock.
            timer.StartedAtUtc.Should().Be(reset ? 0 : seen, $"{operation}/{outcome}/{timer.Hash}/{timer.Kind}");
        }
        if (outcome == "fallback")
            clientMock.Verify(c => c.GetTorrentsAsync(null, "added_on", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TrackerSort_OnlyMovesTorrentsMatchingAnEnabledRule()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new()
        {
            Trackers =
            [
                new() { Uri = "low.example", SortTorrents = true, Priority = 1 },
                new() { Uri = "high.example", SortTorrents = true, Priority = 2, AddTags = ["high"] },
                new() { Uri = "disabled.example", Priority = 100 }
            ]
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new() { Hash = "low", Category = "movies", Priority = 1 },
            new() { Hash = "unmatched", Category = "movies", Priority = 2 },
            new() { Hash = "high", Category = "movies", Priority = 3, Tags = "high" }
        ]);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) =>
                [new() { Url = $"https://{(hash == "low" ? "low" : "disabled")}.example/announce" }]);
        var moved = new List<string>();
        client.Setup(c => c.SetTopPriorityAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((hash, _) => moved.Add(hash)).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance, config, registry.Object,
            provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var method = typeof(ProcessOrchestratorService).GetMethod("SortManagedTorrentsByTrackerPriorityAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service, [new HashSet<string> { "movies" }, new HashSet<string> { "one" }, CancellationToken.None])!;

        moved.Should().Equal("low", "high");
    }

    [Fact]
    public async Task TrackerSort_ShutdownCancellationPropagatesWithoutErrorOrFallback()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, "priority", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cancellation.Token));
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        var entries = new Mock<Microsoft.Extensions.Logging.ILogger>();
        var factory = new Mock<Microsoft.Extensions.Logging.ILoggerFactory>();
        factory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(entries.Object);
        var logger = new Microsoft.Extensions.Logging.Logger<ProcessOrchestratorService>(factory.Object);
        using var provider = new ServiceCollection().BuildServiceProvider();
        using var service = new ProcessOrchestratorService(logger, new(), registry.Object,
            provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), Mock.Of<ISafeDeletionService>());
        var method = typeof(ProcessOrchestratorService).GetMethod("SortManagedTorrentsByTrackerPriorityAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await FluentActions.Awaiting(() => (Task)method.Invoke(service,
            [new HashSet<string> { "movies" }, new HashSet<string> { "one" }, cancellation.Token])!)
            .Should().ThrowAsync<OperationCanceledException>();
        client.Verify(c => c.GetTorrentsAsync(null, "added_on", It.IsAny<CancellationToken>()), Times.Never());
        entries.Invocations.Where(i => i.Method.Name == "Log").Should().NotContain(i =>
            (Microsoft.Extensions.Logging.LogLevel)i.Arguments[0]! == Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreeSpace_ConfigSaveWakesSingleManagerAndRefreshesClientMonitors(bool removeCategories)
    {
        var config = new TorrentarrConfig();
        config.Settings.LoopSleepTimer = 3600;
        config.TorrentClients["one"] = new() { Host = "localhost", UserName = "test", Password = "test", ManagedCategories = ["movies"] };
        config.TorrentClients["two"] = new() { Host = "localhost", UserName = "test", Password = "test", ManagedCategories = ["tv"] };
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>());
        registry.Setup(r => r.IsConnected()).Returns(true);
        var passes = 0;
        var manager = new Mock<IFreeSpaceService>();
        manager.Setup(m => m.ProcessScheduledAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlySet<string> categories, TorrentScanSchedule _, CancellationToken _) =>
            {
                Interlocked.Increment(ref passes);
                return Task.FromResult(new FreeSpacePassResult(0, 0, 0, categories.Count > 0 && TorrentPolicyHelper.EnableFreeSpace(config)));
            });
        using var provider = new ServiceCollection().AddSingleton(manager.Object).BuildServiceProvider();
        var states = new ProcessStateManager();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states, Mock.Of<ISafeDeletionService>());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 1);
            manager.Verify(m => m.ProcessScheduledAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()), Times.Once);
            config.TorrentClients["one"].FreeSpace = [new() { Path = Path.GetTempPath(), Limit = "1G", Enabled = true }];
            config.TorrentClients["two"].FreeSpace = [new() { Path = Path.GetTempPath(), Limit = "2G", Enabled = true }];
            service.NotifyConfigurationChanged();
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 2 && states.GetState("FreeSpaceManager")!.Alive);
            manager.Verify(m => m.ProcessScheduledAsync(It.Is<IReadOnlySet<string>>(c => c.Contains("movies") && c.Contains("tv")), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            if (removeCategories)
            {
                foreach (var client in config.TorrentClients.Values) client.ManagedCategories = [];
                TorrentPolicyHelper.InvalidateMonitoredPolicyCategoriesCache(config);
            }
            else foreach (var client in config.TorrentClients.Values) client.FreeSpace[0].Enabled = false;
            service.NotifyConfigurationChanged();
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 3 && !states.GetState("FreeSpaceManager")!.Alive);
            manager.Verify(m => m.ProcessScheduledAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientScans_UseIndependentIntervalsRegardlessOfDatabaseRefresh(bool failFirstPass)
    {
        var config = new TorrentarrConfig();
        config.Settings.LoopSleepTimer = 3600;
        config.TorrentClients["fast"] = new() { Host = "fixture", UserName = "test", Password = "test", TorrentScanIntervalSeconds = 5 };
        config.TorrentClients["slow"] = new() { Host = "fixture", UserName = "test", Password = "test", TorrentScanIntervalSeconds = 120 };
        config.TorrentClients["fast"].ManagedCategories = ["movies"];
        config.TorrentClients["fast"].Trackers = [new() { SortTorrents = true }];
        var fast = new Mock<ITorrentClient>();
        var slow = new Mock<ITorrentClient>();
        foreach (var client in new[] { fast, slow })
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        slow.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Category = config.Settings.FailedCategory, AddedOn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() },
                new() { Category = config.Settings.RecheckCategory, AddedOn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }]);
        var clock = new ManualClock();
        var attempts = 0;
        var readsAtLastFastFetch = 0;
        fast.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Volatile.Write(ref readsAtLastFastFetch, clock.Reads);
                var attempt = Interlocked.Increment(ref attempts);
                return attempt == 1 && failFirstPass
                    ? Task.FromException<List<TorrentInfo>>(new IOException("temporary failure"))
                    : Task.FromResult(new List<TorrentInfo>());
            });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fast"] = fast.Object, ["slow"] = slow.Object });
        registry.Setup(r => r.IsConnected()).Returns(true);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<ISeedingService>()).BuildServiceProvider();
        var states = new ProcessStateManager();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry.Object, provider.GetRequiredService<IServiceScopeFactory>(), states,
            Mock.Of<ISafeDeletionService>())
        { Clock = clock };
        await service.StartAsync(CancellationToken.None);
        try
        {
            // Wait until the loop has finished the pass and computed its sleep deadline.
            await WaitUntilAsync(() => Volatile.Read(ref attempts) == 3 &&
                clock.Reads >= Volatile.Read(ref readsAtLastFastFetch) + 4);
            // One special-category read, one tracker sync, and one queue-sort read per due client.
            fast.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
            slow.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
            clock.Advance(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => Volatile.Read(ref attempts) == 6 &&
                clock.Reads >= Volatile.Read(ref readsAtLastFastFetch) + 4);
            slow.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
            states.GetState("Failed")!.CategoryCount.Should().Be(1);
            states.GetState("Recheck")!.CategoryCount.Should().Be(1);
            clock.Advance(TimeSpan.FromSeconds(115));
            await WaitUntilAsync(() => slow.Invocations.Count(i => i.Method.Name == nameof(ITorrentClient.GetTorrentsAsync)) == 6);
            config.TorrentClients.Remove("slow");
            service.NotifyConfigurationChanged();
            await WaitUntilAsync(() => states.GetState("Failed")!.CategoryCount == 0 && states.GetState("Recheck")!.CategoryCount == 0);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task FreeSpace_ReconnectionWakesManagerBeforeNextDeadline()
    {
        var config = new TorrentarrConfig();
        config.Settings.LoopSleepTimer = 3600;
        config.TorrentClients["one"] = new()
        {
            Type = "fake",
            Host = "fixture",
            UserName = "test",
            Password = "test",
            ManagedCategories = ["movies"],
            FreeSpace = [new() { Path = Path.GetTempPath(), Enabled = true, Limit = "1G" }]
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.2");
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(client.Object);
        using var registry = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var passes = 0;
        var manager = new Mock<IFreeSpaceService>();
        manager.Setup(m => m.ProcessScheduledAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<TorrentScanSchedule>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref passes);
                return Task.FromResult(new FreeSpacePassResult(0, 0, 0, true));
            });
        using var provider = new ServiceCollection().AddSingleton(manager.Object).AddSingleton(db).BuildServiceProvider();
        var clock = new ManualClock();
        using var service = new ProcessOrchestratorService(NullLogger<ProcessOrchestratorService>.Instance,
            config, registry, provider.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(),
            Mock.Of<ISafeDeletionService>())
        { Clock = clock };
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 1);
            var reads = clock.Reads;
            await WaitUntilAsync(() => clock.Reads > reads);
            (await registry.ForceReconnectAsync("one", config.TorrentClients["one"])).Should().BeTrue();
            await WaitUntilAsync(() => Volatile.Read(ref passes) == 2);
            clock.GetUtcNow().Should().Be(DateTimeOffset.UnixEpoch);
        }
        finally { await service.StopAsync(CancellationToken.None); }
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.Ticks;
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public override DateTimeOffset GetUtcNow()
        {
            var now = new DateTimeOffset(Interlocked.Read(ref _ticks), TimeSpan.Zero);
            Interlocked.Increment(ref _reads);
            return now;
        }
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
}

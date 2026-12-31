using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Moq;
using Serilog.Core;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using FluentAssertions;
using Serilog.Events;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class LiveConfigurationRuntimeTests
{
    private sealed class RecordingLogger : ILogger<LiveConfigurationRuntime>, IDisposable
    {
        public List<string> Messages { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => this;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception) + (exception?.ToString() ?? ""));
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task RuntimeRetriesOptionalRetiredCacheWithoutAnotherConfigurationRevision()
    {
        var config = new TorrentarrConfig();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        MaintenancePersistence.Write(db, "Retired||lidarr-profile-transition-cache", new { Fixture = true });
        MaintenancePersistence.Write(db, "RETIRED||search-year-runtime", new { Fixture = true });
        MaintenancePersistence.Write(db, "ACTIVE||search-year", new { Fixture = true });
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_cache_prune BEFORE DELETE ON torrentarr_maintenance_state
            WHEN OLD.Key = 'Retired||lidarr-profile-transition-cache' BEGIN SELECT RAISE(ABORT, 'fixture'); END
            """);
        var reloader = new Mock<IConfigReloader>();
        reloader.SetupGet(r => r.Revision).Returns(12);
        var clientRegistry = new Mock<ITorrentClientRegistry>();
        clientRegistry.Setup(c => c.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polls = 0;
        reloader.Setup(r => r.WaitForChangeAsync(12, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan _, CancellationToken ct) =>
            {
                reloader.Verify(r => r.Acknowledge("runtime", 12, null), Times.Once);
                if (++polls == 1)
                {
                    db.MaintenanceState.AsNoTracking().Should().HaveCount(3);
                    db.Database.ExecuteSqlRaw("DROP TRIGGER reject_cache_prune");
                    return Task.CompletedTask;
                }
                db.MaintenanceState.AsNoTracking().Should().BeEmpty();
                recovered.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            });
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<IProcessOrchestrator>()).BuildServiceProvider();
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, clientRegistry.Object, services,
            new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await runtime.StartAsync(default);
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            reloader.Verify(r => r.Acknowledge("runtime", 12, null), Times.Once);
            polls.Should().Be(2);
        }
        finally { await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task NewAcceptedRevisionCannotPruneOldWorkerBeforeItsHandoff()
    {
        var config = new TorrentarrConfig();
        config.ArrInstances["old"] = new() { Type = "lidarr" };
        config.Apply(config, 12);
        var next = new TorrentarrConfig();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        MaintenancePersistence.Write(db, "old||lidarr-profile-transition-cache", new { Fixture = true });
        MaintenancePersistence.Write(db, "OLD||search-year-runtime", new { Fixture = true });
        var reloader = new Mock<IConfigReloader>();
        var acknowledged = false;
        var injected = false;
        reloader.Setup(r => r.Acknowledge("runtime", 12, null)).Callback(() => acknowledged = true);
        reloader.SetupGet(r => r.Revision).Returns(() =>
        {
            if (acknowledged && !injected)
            {
                // The old revision equality check succeeds just as a new configuration is accepted.
                config.Apply(next, 13);
                injected = true;
                return 12L;
            }
            return injected ? 13L : 12L;
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(c => c.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long revision, TimeSpan _, CancellationToken ct) =>
            {
                if (revision == 12)
                {
                    db.MaintenanceState.AsNoTracking().Should().HaveCount(2);
                    return Task.CompletedTask;
                }
                db.MaintenanceState.AsNoTracking().Should().BeEmpty();
                done.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            });
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<IProcessOrchestrator>()).BuildServiceProvider();
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, registry.Object, services,
            new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await runtime.StartAsync(default);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            reloader.Verify(r => r.Acknowledge("runtime", 12, null), Times.Once);
            reloader.Verify(r => r.Acknowledge("runtime", 13, null), Times.Once);
        }
        finally { await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task OptionalCachePruningRetriesWhenAdmissionLockCannotBeOpened()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-cache-admission-");
        try
        {
            var blocked = Path.Combine(directory.FullName, "blocked");
            File.WriteAllText(blocked, "fixture");
            var configPath = Path.Combine(blocked, "config.toml");
            var config = new TorrentarrConfig();
            config.BindPublicationPath(configPath);
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync();
            await db.Database.EnsureCreatedAsync();
            MaintenancePersistence.Write(db, "RETIRED||search-year-runtime", new { Fixture = true });
            var reloader = new Mock<IConfigReloader>();
            reloader.SetupGet(r => r.Revision).Returns(config.Revision);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(c => c.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(0);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var polls = 0;
            reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Returns((long _, TimeSpan _, CancellationToken ct) =>
                {
                    if (++polls == 1)
                    {
                        db.MaintenanceState.AsNoTracking().Should().ContainSingle();
                        File.Delete(blocked);
                        Directory.CreateDirectory(blocked);
                        ConfigurationLoader.GetDataDirectoryPath(configPath).Should().Be(blocked);
                        File.WriteAllText(Path.Combine(blocked, "active-config.json"), "{\"Revision\":" + config.Revision + "}");
                        return Task.CompletedTask;
                    }
                    db.MaintenanceState.AsNoTracking().Should().BeEmpty();
                    finished.TrySetResult();
                    return Task.Delay(Timeout.InfiniteTimeSpan, ct);
                });
            await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<IProcessOrchestrator>()).BuildServiceProvider();
            using var runtime = new LiveConfigurationRuntime(config, reloader.Object, registry.Object, services,
                new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
            try
            {
                await runtime.StartAsync(default);
                await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                polls.Should().Be(2);
            }
            finally { await runtime.StopAsync(default); }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task RetiredCachePruneCannotDiscardCursorRekeyedByNewConfiguration()
    {
        var config = new TorrentarrConfig();
        config.ArrInstances["old"] = new() { Type = "radarr" };
        config.Apply(config, 12);
        var next = new TorrentarrConfig();
        next.ArrInstances["new"] = new() { Type = "radarr" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var cursor = new SearchYearCursor();
        config.ArrInstances["old"].Search.SearchByYear = true;
        next.ArrInstances["new"].Search.SearchByYear = true;
        cursor.CurrentYear(db, "old", config.ArrInstances["old"], [2000, 2010]).Should().Be(2000);
        cursor.CompletePass(db, "old", true).Should().BeTrue();
        var reloader = new Mock<IConfigReloader>();
        var acknowledged = false;
        var injected = false;
        reloader.Setup(r => r.Acknowledge("runtime", 12, null)).Callback(() => acknowledged = true);
        reloader.SetupGet(r => r.Revision).Returns(() =>
        {
            if (acknowledged && !injected)
            {
                db.Database.ExecuteSqlRaw("UPDATE torrentarr_maintenance_state SET Key='NEW||search-year-runtime' WHERE Key='OLD||search-year-runtime'");
                config.Apply(next, 13);
                injected = true;
                return 12L;
            }
            return injected ? 13L : 12L;
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(c => c.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long revision, TimeSpan _, CancellationToken ct) =>
            {
                try { cursor.Peek(db, "new").Should().Be(2010); }
                catch (Exception ex) { finished.TrySetException(ex); return Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                if (revision == 12) return Task.CompletedTask;
                finished.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            });
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(Mock.Of<IProcessOrchestrator>()).BuildServiceProvider();
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, registry.Object, services,
            new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await runtime.StartAsync(default);
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task StandaloneRuntimeDoesNotPruneAnotherHostsCurrentAllocationOrWorkerCaches()
    {
        var config = new TorrentarrConfig();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var hostObservations = new FreeSpaceObservations();
        var allocation = new FreeSpaceObservations.Allocation(20, 40, DateTimeOffset.UtcNow, null);
        await hostObservations.SetAsync(db, "client", "/downloads", config.Revision, allocation, default);
        MaintenancePersistence.Write(db, "Host||lidarr-profile-transition-cache", new { Fixture = true });
        MaintenancePersistence.Write(db, "HOST||search-year-runtime", new { Fixture = true });
        var reloader = new Mock<IConfigReloader>();
        reloader.SetupGet(r => r.Revision).Returns(config.Revision);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reloader.Setup(r => r.WaitForChangeAsync(config.Revision, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan _, CancellationToken ct) => { observed.TrySetResult(); return Task.Delay(Timeout.InfiniteTimeSpan, ct); });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(c => c.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(new FreeSpaceObservations()).BuildServiceProvider();
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, registry.Object, services,
            new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await runtime.StartAsync(default);
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            hostObservations.Get(db, "client", "/downloads", config.Revision).Should().Be(allocation);
            db.MaintenanceState.AsNoTracking().Should().HaveCount(2);
        }
        finally { await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task RepeatedRuntimeFailure_LogsOnlyOnceAndNeverLeaksExceptionMessage()
    {
        var config = new TorrentarrConfig();
        var reloader = new Mock<IConfigReloader>();
        reloader.SetupGet(r => r.Revision).Returns(12);
        var attempts = 0;
        var twice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Acknowledge runs after the warning, unlike the ReconcileAsync callback.
        reloader.Setup(r => r.Acknowledge("runtime", 12, It.IsAny<string>()))
            .Callback((string _, long ignoredRevision, string? error) =>
            {
                if (error != null && Interlocked.Increment(ref attempts) >= 2)
                    twice.TrySetResult();
            });
        var clients = new Mock<ITorrentClientRegistry>();
        clients.Setup(c => c.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(),
                true, It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromException<int>(new IOException("https://internal.example/?apiKey=secret")));
        using var services = new ServiceCollection().BuildServiceProvider();
        using var logger = new RecordingLogger();
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, clients.Object, services,
            new LoggingLevelSwitch(), logger);
        try
        {
            await runtime.StartAsync(default);
            await twice.Task.WaitAsync(TimeSpan.FromSeconds(12));
            logger.Messages.Should().ContainSingle();
            logger.Messages.Single().Should().NotContain("secret").And.NotContain("internal.example");
        }
        finally { await runtime.StopAsync(default); }
    }


    [Fact]
    public async Task Runtime_RetriesFailedClientActivationBeforeAcknowledgingSuccess()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["active"] = new() { Host = "fixture" };
        config.TorrentClients["disabled"] = new() { Host = "offline", Disabled = true };
        config.TorrentClients["placeholder"] = new();
        var reloader = new Mock<IConfigReloader>();
        reloader.SetupGet(r => r.Revision).Returns(2);
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan _, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct));
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reloader.Setup(r => r.Acknowledge("runtime", 2, It.IsAny<string>()))
            .Callback((string _, long _, string? error) =>
            {
                if (error == null) applied.TrySetResult();
                else failed.TrySetResult(error);
            });
        var clients = new Mock<ITorrentClientRegistry>();
        clients.SetupSequence(c => c.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(0).ReturnsAsync(1);
        using var services = new ServiceCollection().BuildServiceProvider();
        var levelSwitch = new LoggingLevelSwitch();
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, clients.Object, services,
            levelSwitch, NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await runtime.StartAsync(default);
            var firstError = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            firstError.Should().Contain("revision 2").And.Contain("active");
            applied.Task.IsCompleted.Should().BeFalse();
            levelSwitch.MinimumLevel = LogEventLevel.Verbose;
            await applied.Task.WaitAsync(TimeSpan.FromSeconds(10));
            levelSwitch.MinimumLevel.Should().Be(LogEventLevel.Verbose);
            clients.Verify(c => c.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), true, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
        finally { await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task Runtime_ReportsSafeErrorWhenReconciliationThrows()
    {
        var config = new TorrentarrConfig();
        var reloader = new Mock<IConfigReloader>();
        reloader.SetupGet(r => r.Revision).Returns(3);
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        reloader.Setup(r => r.Acknowledge("runtime", 3, It.IsAny<string>()))
            .Callback((string _, long _, string? error) =>
            {
                if (error != null) reported.TrySetResult(error);
            });
        var clients = new Mock<ITorrentClientRegistry>();
        clients.Setup(c => c.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("http://internal.example/?apiKey=secret"));
        using var services = new ServiceCollection().BuildServiceProvider();
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, clients.Object, services,
            new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await runtime.StartAsync(default);
            var error = await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
            error.Should().Contain("revision 3").And.Contain("IOException");
            error.Should().NotContain("secret").And.NotContain("internal.example");
        }
        finally { await runtime.StopAsync(default); }
    }

    [Fact]
    public async Task Runtime_ReconcilesCategoryWorkersBeforeAcknowledgingEachRevision()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Type = "fake", Host = "fixture", ManagedCategories = ["old"] };
        var states = new ProcessStateManager();
        using var scopes = new ServiceCollection().BuildServiceProvider();
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return false;
        });
        using var manager = new QBitCategoryWorkerManager(NullLogger<QBitCategoryWorkerManager>.Instance,
            config, scopes.GetRequiredService<IServiceScopeFactory>(), states, connectivity.Object);
        var workers = (System.Collections.Concurrent.ConcurrentDictionary<string, (Task Task, CancellationTokenSource Cts)>)typeof(QBitCategoryWorkerManager)
            .GetField("_workers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(manager)!;
        using var services = new ServiceCollection().AddSingleton(manager).BuildServiceProvider();
        var reloader = new Mock<IConfigReloader>();
        long revision = 1;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reloader.SetupGet(r => r.Revision).Returns(() => Volatile.Read(ref revision));
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan _, CancellationToken ct) => Task.Delay(10, ct));
        reloader.Setup(r => r.Acknowledge("runtime", It.IsAny<long>(), null)).Callback((string _, long applied, string? _) =>
        {
            if (applied == 1) { workers.Should().ContainKey("old"); first.SetResult(); }
            else { workers.Should().ContainKey("new").And.NotContainKey("old"); second.SetResult(); }
        });
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.2");
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(client.Object);
        using var clients = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object], config);
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, clients, services,
            new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await runtime.StartAsync(default);
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            config.TorrentClients["one"].ManagedCategories = ["new"];
            Volatile.Write(ref revision, 2);
            await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
            client.Verify(c => c.GetVersionAsync(It.IsAny<CancellationToken>()), Times.Once(), "category edits do not probe unrelated connections");
        }
        finally { await runtime.StopAsync(default); await manager.SuspendAsync(); }
    }

    [Theory]
    [InlineData("trace", LogEventLevel.Verbose)]
    [InlineData("DEBUG", LogEventLevel.Debug)]
    [InlineData("WARN", LogEventLevel.Warning)]
    [InlineData("ERROR", LogEventLevel.Error)]
    [InlineData("CRITICAL", LogEventLevel.Fatal)]
    [InlineData(null, LogEventLevel.Information)]
    [InlineData("unknown", LogEventLevel.Information)]
    public void ParseLevel_MapsConfiguredLevels(string? value, LogEventLevel expected)
    {
        LiveConfigurationRuntime.ParseLevel(value).Should().Be(expected);
    }
}

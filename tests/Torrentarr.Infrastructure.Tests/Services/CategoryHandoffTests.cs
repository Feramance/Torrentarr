using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Serilog.Core;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

[Collection(nameof(ConfigReloaderTests))]
public sealed class CategoryHandoffTests : IDisposable
{
    private readonly DirectoryInfo _configDirectory = Directory.CreateTempSubdirectory("category-handoff-config-");
    private readonly string? _previousConfig = Environment.GetEnvironmentVariable("TORRENTARR_CONFIG");
    private readonly string? _previousOverride = ConfigurationLoader.TestConfigPathOverride;

    public CategoryHandoffTests()
    {
        var path = Path.Combine(_configDirectory.FullName, "config.toml");
        Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", path);
        ConfigurationLoader.TestConfigPathOverride = path;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", _previousConfig);
        ConfigurationLoader.TestConfigPathOverride = _previousOverride;
        _configDirectory.Delete(true);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task QBitLoopDoesNotProcessNewArrOwnerWhileRuntimeReconciliationIsDelayed(bool duringConnectivity, bool connectedResult)
    {
        var config = Config(arr: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var processor = new Mock<ITorrentProcessor>();
        var calls = 0;
        processor.Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref calls) > (duringConnectivity ? 0 : 1)) unexpected.TrySetResult();
                return Task.CompletedTask;
            });
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(async () =>
        {
            if (duringConnectivity)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(deadline.Token); // Native response can arrive after cycle invalidation.
            }
            return connectedResult;
        });
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async (long revision, TimeSpan _, CancellationToken ct) =>
            {
                if (!duringConnectivity && revision == 0)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(deadline.Token);
                }
                else await Task.Delay(Timeout.Infinite, ct);
            });
        using var provider = Services(config, connectivity.Object, processor.Object, reloader.Object).BuildServiceProvider();
        var manager = provider.GetRequiredService<QBitCategoryWorkerManager>();
        var workers = Workers(manager);
        try
        {
            await manager.SyncWorkersWithConfigAsync();
            await entered.Task.WaitAsync(deadline.Token);
            var original = workers["movies"].Task;
            config.Apply(Config(arr: true), 1);
            release.TrySetResult();
            (await Task.WhenAny(original, unexpected.Task).WaitAsync(deadline.Token)).Should().BeSameAs(original);
            Volatile.Read(ref calls).Should().Be(duringConnectivity ? 0 : 1);
        }
        finally { release.TrySetResult(); await manager.SuspendAsync(); }
    }

    [Fact]
    public async Task RuntimeReplacesCompletedCategoryWhenOwnershipFlipsAwayAndBackBeforeReconciliation()
    {
        var config = Config(arr: false);
        var workerWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerWake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtimeWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtimeWake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = 0;
        var processor = new Mock<ITorrentProcessor>();
        processor.Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref calls) == 2) replacement.TrySetResult();
                return Task.CompletedTask;
            });
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var workerReloader = new Mock<IConfigReloader>();
        workerReloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async (long revision, TimeSpan _, CancellationToken ct) =>
            {
                if (revision == 0)
                {
                    workerWaiting.TrySetResult(); await workerWake.Task.WaitAsync(ct);
                }
                else await Task.Delay(Timeout.Infinite, ct);
            });
        var runtimeReloader = new Mock<IConfigReloader>();
        runtimeReloader.SetupGet(r => r.Revision).Returns(() => config.LatestRevision);
        runtimeReloader.Setup(r => r.Acknowledge("runtime", 2, null)).Callback(() => acknowledged.TrySetResult());
        runtimeReloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async (long revision, TimeSpan _, CancellationToken ct) =>
            {
                if (revision == 0)
                {
                    runtimeWaiting.TrySetResult(); await runtimeWake.Task.WaitAsync(ct);
                }
                else await Task.Delay(Timeout.Infinite, ct);
            });
        using var provider = Services(config, connectivity.Object, processor.Object, workerReloader.Object).BuildServiceProvider();
        var manager = provider.GetRequiredService<QBitCategoryWorkerManager>();
        using var runtime = new LiveConfigurationRuntime(config, runtimeReloader.Object, Registry().Object, provider,
            new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await runtime.StartAsync(deadline.Token);
            await Task.WhenAll(workerWaiting.Task, runtimeWaiting.Task).WaitAsync(deadline.Token);
            var old = Workers(manager)["movies"].Task;
            config.Apply(Config(arr: true), 1);
            workerWake.TrySetResult();
            await old.WaitAsync(deadline.Token);
            config.Apply(Config(arr: false), 2);
            runtimeWake.TrySetResult();
            await acknowledged.Task.WaitAsync(deadline.Token);
            Workers(manager)["movies"].Task.Should().NotBeSameAs(old);
            await replacement.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            workerWake.TrySetResult(); runtimeWake.TrySetResult();
            await runtime.StopAsync(default);
            await manager.SuspendAsync();
        }
    }

    [SkippableFact]
    public async Task ForwardHandoffDefersIndependentArrLaunchAndRuntimeAckUntilTimedOutQBitWorkerExits()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses disposable Unix child process fixtures.");
        var config = Config(arr: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var processor = new Mock<ITorrentProcessor>();
        processor.Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { entered.TrySetResult(); await release.Task.WaitAsync(deadline.Token); });
        var reloader = RuntimeReloader(config, acknowledged, pending);
        var launches = 0;
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var provider = Services(config, connectivity.Object, processor.Object, reloader.Object, _ => { Interlocked.Increment(ref launches); return Child(); }).BuildServiceProvider();
        var manager = provider.GetRequiredService<QBitCategoryWorkerManager>();
        var supervisor = provider.GetRequiredService<WorkerProcessSupervisor>();
        var orchestrator = (IProcessOrchestrator)supervisor;
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, Registry().Object, provider,
            new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await manager.SyncWorkersWithConfigAsync();
            await entered.Task.WaitAsync(deadline.Token);
            var old = Workers(manager)["movies"].Task;
            config.Apply(Config(arr: true), 1);
            // The supervisor can also launch from watchdog or retry, independently of runtime reconciliation.
            (await supervisor.ReconcileConfigurationAsync(deadline.Token)).Should().BeFalse();
            Volatile.Read(ref launches).Should().Be(0);
            await runtime.StartAsync(deadline.Token);
            await pending.Task.WaitAsync(deadline.Token);
            reloader.Verify(r => r.Acknowledge("runtime", 1, It.Is<string?>(message => message != null
                && message.Contains("previous category worker") && message.Contains("retrying automatically"))));
            old.IsCompleted.Should().BeFalse();
            acknowledged.Task.IsCompleted.Should().BeFalse();
            Volatile.Read(ref launches).Should().Be(0);
            release.TrySetResult();
            await acknowledged.Task.WaitAsync(deadline.Token);
            old.IsCompleted.Should().BeTrue();
            Volatile.Read(ref launches).Should().Be(1);
        }
        finally
        {
            release.TrySetResult();
            await runtime.StopAsync(default);
            await manager.SuspendAsync();
            await orchestrator.StopAsync();
        }
    }

    [SkippableTheory]
    [InlineData(false, "movies")]
    [InlineData(true, "movies")]
    [InlineData(false, "movies/4k")]
    public async Task ReverseHandoffWaitsForPriorArrProcessExitIncludingCategoryChange(bool changeCategory, string managedCategory)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses disposable Unix child process fixtures.");
        var root = Directory.CreateTempSubdirectory("category-handoff-");
        var stopping = Path.Combine(root.FullName, "stopping");
        var release = Path.Combine(root.FullName, "release");
        var config = Config(arr: true);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloader = RuntimeReloader(config, acknowledged, pending);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            connected.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return false;
        });
        var launches = new List<ProcessStartInfo>();
        using var provider = Services(config, connectivity.Object, Mock.Of<ITorrentProcessor>(), reloader.Object, _ =>
        {
            var info = launches.Count == 0 ? new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { "-c", "read command; touch \"$1\"; while [ ! -f \"$2\" ]; do sleep 0.05; done", "fixture", stopping, release },
                UseShellExecute = false,
                RedirectStandardInput = true
            } : Child();
            launches.Add(info);
            return info;
        }).BuildServiceProvider();
        var manager = provider.GetRequiredService<QBitCategoryWorkerManager>();
        var supervisor = provider.GetRequiredService<WorkerProcessSupervisor>();
        var orchestrator = (IProcessOrchestrator)supervisor;
        using var runtime = new LiveConfigurationRuntime(config, reloader.Object, Registry().Object, provider,
            new LoggingLevelSwitch(), NullLogger<LiveConfigurationRuntime>.Instance);
        try
        {
            await orchestrator.StartAsync(deadline.Token);
            var pid = (await supervisor.GetProcessStatusAsync())["Radarr"].ProcessId!.Value;
            using var old = Process.GetProcessById(pid);
            config.Apply(Config(arr: changeCategory, category: "new", managedCategory: managedCategory), 1);
            // A standalone config sync must also refuse a still-active prior Arr owner.
            await manager.SyncWorkersWithConfigAsync();
            Workers(manager).Should().NotContainKey(managedCategory);
            await runtime.StartAsync(deadline.Token);
            while (!File.Exists(stopping)) await Task.Delay(20, deadline.Token);
            old.HasExited.Should().BeFalse();
            connected.Task.IsCompleted.Should().BeFalse();
            acknowledged.Task.IsCompleted.Should().BeFalse();
            File.WriteAllText(release, "");
            await acknowledged.Task.WaitAsync(deadline.Token);
            await connected.Task.WaitAsync(deadline.Token);
            old.HasExited.Should().BeTrue();
            launches.Should().HaveCount(changeCategory ? 2 : 1);
            launches[0].Environment[WorkerHeartbeat.LaunchCategoryVariable].Should().Be("movies");
            if (changeCategory)
            {
                launches[1].Environment[WorkerHeartbeat.LaunchCategoryVariable].Should().Be("new");
                (await supervisor.GetProcessStatusAsync())["Radarr"].ProcessId.Should().NotBe(pid);
            }
        }
        finally
        {
            File.WriteAllText(release, "");
            await runtime.StopAsync(default);
            await manager.SuspendAsync();
            await orchestrator.StopAsync();
            root.Delete(true);
        }
    }

    [SkippableFact]
    public async Task IndependentArrLaunchHoldsDescendantButAllowsDistinctCaseAndSibling()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses disposable Unix child process fixtures.");
        var config = Config(arr: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var processor = new Mock<ITorrentProcessor>();
        processor.Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { entered.TrySetResult(); await release.Task.WaitAsync(deadline.Token); });
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var launched = new List<string>();
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan _, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct));
        using var provider = Services(config, connectivity.Object, processor.Object, reloader.Object, name =>
        { launched.Add(name); return Child(); }).BuildServiceProvider();
        var manager = provider.GetRequiredService<QBitCategoryWorkerManager>();
        var supervisor = provider.GetRequiredService<WorkerProcessSupervisor>();
        try
        {
            await manager.SyncWorkersWithConfigAsync();
            await entered.Task.WaitAsync(deadline.Token);
            var next = Config(arr: true, category: "movies/4k");
            next.ArrInstances["Sonarr"] = new() { Managed = true, Type = "sonarr", URI = "http://fixture", Category = "Movies" };
            next.ArrInstances["Lidarr"] = new() { Managed = true, Type = "lidarr", URI = "http://fixture", Category = "shows" };
            config.Apply(next, 1);
            (await supervisor.ReconcileConfigurationAsync(deadline.Token)).Should().BeFalse();
            launched.Should().BeEquivalentTo(["Sonarr", "Lidarr"]);
            release.TrySetResult();
            await manager.SuspendAsync();
            (await supervisor.ReconcileConfigurationAsync(deadline.Token)).Should().BeTrue();
            launched.Should().BeEquivalentTo(["Sonarr", "Lidarr", "Radarr"]);
        }
        finally
        {
            release.TrySetResult();
            await manager.SuspendAsync();
            await ((IProcessOrchestrator)supervisor).StopAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArrWorkerCannotAdoptAnotherCategoryWithoutSupervisorHandoff(bool changeCategory)
    {
        var config = Config(arr: true, category: changeCategory ? "old" : "movies");
        var initial = config.ArrInstances["Radarr"];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        var processor = new Mock<ITorrentProcessor>();
        processor.Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => stop.Cancel()).Returns(Task.CompletedTask);
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName("Radarr", 0)).Returns("Radarr");
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(() => { stop.Cancel(); return Task.CompletedTask; });
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var services = Services(config, connectivity.Object, processor.Object, reloader.Object);
        services.AddSingleton(reloader.Object).AddSingleton(Mock.Of<ITorrentCacheService>());
        using var provider = services.BuildServiceProvider();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.2");
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(client.Object);
        using var registry = new QBittorrentConnectionManager(
            NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object], config);
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, initial,
            new WorkerContext { InstanceName = "Radarr" }, provider, registry, connectivity.Object, new SearchYearCursor(), new WorkerRuntimeMetrics());
        config.Apply(Config(arr: true), 1);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(ArrWorkerService).GetField("_initialized", flags)!.SetValue(worker, true);
        typeof(ArrWorkerService).GetField("_initializedRevision", flags)!.SetValue(worker, 1L);
        typeof(ArrWorkerService).GetField("_qbitSetupComplete", flags)!.SetValue(worker, true);
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunTorrentLoopAsync", flags)!.Invoke(worker, [stop.Token])!;
        try { await running.WaitAsync(deadline.Token); }
        finally { stop.Cancel(); }
        processor.Verify(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()),
            changeCategory ? Times.Never() : Times.Once());
    }

    private static TorrentarrConfig Config(bool arr, string category = "movies", string managedCategory = "movies")
    {
        var config = new TorrentarrConfig();
        var overlap = arr && (CategoryPathHelper.CategoryEquals(category, managedCategory)
            || CategoryPathHelper.IsSubcategoryOf(category, managedCategory) || CategoryPathHelper.IsSubcategoryOf(managedCategory, category));
        config.TorrentClients["one"] = new() { Type = "fake", Host = "fixture", ManagedCategories = overlap ? [] : [managedCategory], TorrentScanIntervalSeconds = 5, MatchSubcategories = true };
        if (arr) config.ArrInstances["Radarr"] = new()
        {
            Managed = true,
            Type = "radarr",
            URI = "http://fixture",
            Category = category,
            RssSyncTimer = 0,
            RefreshDownloadsTimer = 0
        };
        return config;
    }

    private static ServiceCollection Services(TorrentarrConfig config, IConnectivityService connectivity, ITorrentProcessor processor,
        IConfigReloader reloader, Func<string, ProcessStartInfo>? start = null)
    {
        var services = new ServiceCollection();
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>());
        services.AddSingleton(processor).AddSingleton(Mock.Of<ISeedingService>()).AddSingleton<IImportPathTracker, ImportPathTracker>()
            .AddSingleton(new QBitCategoryEnsureService(NullLogger<QBitCategoryEnsureService>.Instance, config, registry.Object));
        services.AddSingleton(sp => new QBitCategoryWorkerManager(NullLogger<QBitCategoryWorkerManager>.Instance, config,
            sp.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), connectivity, reloader));
        if (start != null) services.AddSingleton(sp => new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            start, scopes: sp.GetRequiredService<IServiceScopeFactory>(), categoryWorkers: sp.GetRequiredService<QBitCategoryWorkerManager>()));
        return services;
    }

    private static ConcurrentDictionary<string, (Task Task, CancellationTokenSource Cts)> Workers(QBitCategoryWorkerManager manager) =>
        (ConcurrentDictionary<string, (Task Task, CancellationTokenSource Cts)>)typeof(QBitCategoryWorkerManager)
            .GetField("_workers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;

    private static ProcessStartInfo Child() => new("/bin/sh")
    { ArgumentList = { "-c", "read command" }, UseShellExecute = false, RedirectStandardInput = true };

    private static Mock<IConfigReloader> RuntimeReloader(TorrentarrConfig config, TaskCompletionSource acknowledged, TaskCompletionSource pending)
    {
        var reloader = new Mock<IConfigReloader>();
        reloader.SetupGet(r => r.Revision).Returns(() => config.LatestRevision);
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan _, CancellationToken ct) => Task.Delay(10, ct));
        reloader.Setup(r => r.Acknowledge("runtime", 1, It.IsAny<string?>())).Callback((string _, long _, string? error) =>
        { if (error == null) acknowledged.TrySetResult(); else pending.TrySetResult(); });
        return reloader;
    }

    private static Mock<ITorrentClientRegistry> Registry()
    {
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.ReconcileAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        return registry;
    }
}

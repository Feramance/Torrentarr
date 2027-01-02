using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class WorkerLifecycleTests
{
    [Fact]
    public async Task StoppedWorker_RetainsStructuredLastObservation()
    {
        var config = Config();
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance);
        var observations = (Dictionary<string, WorkerHeartbeat>)typeof(WorkerProcessSupervisor)
            .GetField("_lastObservations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(supervisor)!;
        var heartbeat = new WorkerHeartbeat { Instance = "Radarr", SearchesTriggered = 0, ItemsSearched = 12, CategoryCount = 40, DownloadingCount = 3, ObservedAt = DateTimeOffset.UtcNow };
        observations["Radarr"] = System.Text.Json.JsonSerializer.Deserialize<WorkerHeartbeat>(System.Text.Json.JsonSerializer.Serialize(heartbeat, WorkerHeartbeat.JsonOptions), WorkerHeartbeat.JsonOptions)!;
        var status = (await supervisor.GetProcessStatusAsync())["Radarr"];
        status.IsAlive.Should().BeFalse();
        status.SearchesTriggered.Should().Be(0);
        status.ItemsSearched.Should().Be(12);
        status.CategoryCount.Should().Be(40);
        status.DownloadingCount.Should().Be(3);
        status.ObservationError.Should().Contain("last successful");
    }

    [Fact]
    public void Heartbeat_RejectsPriorProcessAndDetectsStuckLoopDespiteFreshPublisher()
    {
        var now = DateTimeOffset.UtcNow;
        var heartbeat = new WorkerHeartbeat
        {
            Instance = "Radarr",
            Pid = 12,
            Heartbeat = now,
            Torrent = new("Running", now.AddMinutes(-31)),
            Search = new("Sleeping", now.AddHours(-1), now.AddMinutes(5))
        };
        heartbeat.Matches("Radarr", 13, now.AddSeconds(-1)).Should().BeFalse();
        heartbeat.Matches("Sonarr", 12, now.AddSeconds(-1)).Should().BeFalse();
        heartbeat.Matches("Radarr", 12, now.AddSeconds(1)).Should().BeFalse();
        heartbeat.Matches("radarr", 12, now.AddSeconds(-1)).Should().BeTrue();
        heartbeat.IsStalled(now).Should().BeTrue();
        heartbeat.Search!.IsStalled(now).Should().BeFalse();
        heartbeat.Search.IsStalled(now.AddMinutes(6)).Should().BeTrue();
    }

    [Fact]
    public async Task FailedLaunch_RetriesToLimit_AndStopsCleanly()
    {
        var attempts = 0;
        var config = Config();
        config.Settings.ProcessRestartDelay = 0;
        config.Settings.MaxProcessRestarts = 2;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => { Interlocked.Increment(ref attempts); throw new IOException("launch failed"); });
        var orchestrator = (IProcessOrchestrator)supervisor;
        await orchestrator.StartAsync();
        await WaitUntil(() => Volatile.Read(ref attempts) == 3);
        await orchestrator.StopAsync();
        attempts.Should().Be(3);
        (await supervisor.GetProcessStatusAsync())["Radarr"].Status.Should().Be("Stopped");
        (await supervisor.GetProcessStatusAsync())["Radarr"].LastFailure.Should().Contain("launch failed");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MonitorRecoversOnlyObservedExitedOwnerAfterInitialDatabaseBusyBudget(bool pauseWorkers)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var database = $"Data Source=worker-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        using var connection = new SqliteConnection(database);
        connection.Open();
        var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(database));
        using var provider = services.BuildServiceProvider();
        using var data = provider.CreateScope();
        var db = data.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.EnsureCreated();
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        var attempts = 0;
        var initialBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRecovery = new ManualResetEventSlim(!pauseWorkers);
        var scopes = new Mock<IServiceScopeFactory>();
        scopes.Setup(scope => scope.CreateScope()).Returns(() =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                initialBusy.TrySetResult();
                releaseRecovery.Wait(TimeSpan.FromSeconds(10));
                throw new SqliteWriteBusyException("synthetic exhausted budget", new SqliteException("busy", 5));
            }
            return provider.CreateScope();
        });
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var ownerPath = Path.Combine(root.FullName, "owner");
            var exitPath = Path.Combine(root.FullName, "exit");
            using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
                _ => new ProcessStartInfo("/bin/sh")
                {
                    ArgumentList = { "-c", $"printf '%s' \"${TorrentStateCommands.WorkerOwnerVariable}\" > \"$1\"; while [ ! -f \"$2\" ]; do sleep 0.02; done; exit 1", "fixture", ownerPath, exitPath },
                    UseShellExecute = false
                }, scopes: scopes.Object);
            await supervisor.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntil(() => File.Exists(ownerPath) && new FileInfo(ownerPath).Length > 0);
                var owner = await File.ReadAllTextAsync(ownerPath);
                const string dead = "fixture|dead|state-command";
                const string other = "fixture|other|state-command";
                db.MaintenanceState.AddRange(
                    new() { Key = dead, Data = System.Text.Json.JsonSerializer.Serialize(new { Stage = "dispatching", Owner = owner }) },
                    new() { Key = other, Data = "{\"Stage\":\"dispatching\",\"Owner\":\"other\"}" });
                await db.SaveChangesAsync();
                File.WriteAllText(exitPath, "");
                await initialBusy.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (pauseWorkers)
                {
                    var orchestrator = (IProcessOrchestrator)supervisor;
                    await orchestrator.StopAsync();
                    releaseRecovery.Set();
                    // Give the monitor a full pass while the orchestrator remains paused.
                    await Task.Delay(TimeSpan.FromSeconds(6));
                    attempts.Should().Be(1);
                    (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == dead)).Data.Should().Contain("dispatching");
                    config.ArrInstances["Radarr"].Managed = false;
                    await orchestrator.StartAsync();
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                while (true)
                {
                    var value = await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == dead, timeout.Token);
                    if (value.Data.Contains("uncertain", StringComparison.Ordinal)) break;
                    await Task.Delay(50, timeout.Token);
                }
                (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == other)).Data.Should().Contain("dispatching");
                attempts.Should().Be(2);
            }
            finally { releaseRecovery.Set(); await supervisor.StopAsync(CancellationToken.None); }
        }
        finally { root.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task HostShutdownWaitsForConfirmedExitAndRetriesDeferredReceiptRecovery()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var database = $"Data Source=worker-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        using var connection = new SqliteConnection(database);
        connection.Open();
        using var provider = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(database)).BuildServiceProvider();
        using var data = provider.CreateScope();
        var db = data.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.EnsureCreated();
        var recoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRecovery = new ManualResetEventSlim();
        var scopes = new Mock<IServiceScopeFactory>();
        var attempts = 0;
        scopes.Setup(scope => scope.CreateScope()).Returns(() =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                recoveryStarted.TrySetResult();
                releaseRecovery.Wait(TimeSpan.FromSeconds(10));
                throw new SqliteWriteBusyException("synthetic exhausted budget", new SqliteException("busy", 5));
            }
            return provider.CreateScope();
        });
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var ownerPath = Path.Combine(root.FullName, "owner");
            using var supervisor = new WorkerProcessSupervisor(Config(), NullLogger<WorkerProcessSupervisor>.Instance,
                _ => new ProcessStartInfo("/bin/sh")
                {
                    ArgumentList = { "-c", $$"""printf '%s' "${{TorrentStateCommands.WorkerOwnerVariable}}" > "$1"; read command""", "fixture", ownerPath },
                    UseShellExecute = false,
                    RedirectStandardInput = true
                }, scopes: scopes.Object);
            await supervisor.StartAsync(CancellationToken.None);
            Task shutdown = Task.CompletedTask;
            try
            {
                await WaitUntil(() => File.Exists(ownerPath) && new FileInfo(ownerPath).Length > 0);
                var owner = await File.ReadAllTextAsync(ownerPath);
                const string dead = "fixture|dead|state-command";
                const string other = "fixture|other|state-command";
                db.MaintenanceState.AddRange(
                    new() { Key = dead, Data = System.Text.Json.JsonSerializer.Serialize(new { Stage = "dispatching", Owner = owner }) },
                    new() { Key = other, Data = """{"Stage":"dispatching","Owner":"other"}""" });
                await db.SaveChangesAsync();
                shutdown = supervisor.StopAsync(CancellationToken.None);
                await recoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var pending = Task.Delay(250);
                (await Task.WhenAny(shutdown, pending)).Should().BeSameAs(pending);
                releaseRecovery.Set();
                await shutdown.WaitAsync(TimeSpan.FromSeconds(8));

                (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == dead)).Data.Should().Contain("uncertain");
                (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == other)).Data.Should().Contain("dispatching");
                attempts.Should().Be(2);
            }
            finally
            {
                releaseRecovery.Set();
                if (shutdown.IsCompletedSuccessfully) await supervisor.StopAsync(CancellationToken.None);
                else await shutdown.WaitAsync(TimeSpan.FromSeconds(8));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task ExitedWorker_RestartsWhileReceiptRecoveryIsWaiting()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config();
        config.Settings.ProcessRestartDelay = 0;
        var launches = 0;
        var recovering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRecovery = new ManualResetEventSlim();
        var scopes = new Mock<IServiceScopeFactory>();
        scopes.Setup(scope => scope.CreateScope()).Returns(() =>
        {
            recovering.TrySetResult();
            releaseRecovery.Wait(TimeSpan.FromSeconds(10));
            throw new IOException("Synthetic delayed receipt recovery");
        });
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { "-c", Interlocked.Increment(ref launches) == 1 ? "exit 1" : "read command" },
                UseShellExecute = false,
                RedirectStandardInput = true
            }, scopes: scopes.Object);
        var orchestrator = (IProcessOrchestrator)supervisor;
        try
        {
            await orchestrator.StartAsync();
            await recovering.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntil(() => Volatile.Read(ref launches) >= 2);
            (await supervisor.GetProcessStatusAsync())["Radarr"].IsAlive.Should().BeTrue();
        }
        finally
        {
            releaseRecovery.Set();
            await orchestrator.StopAsync();
        }
    }

    [SkippableFact]
    public async Task DisablingManagedWorker_StopsRunningProcessOnReconciliation()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config();
        config.Apply(config, 2);
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => new ProcessStartInfo("/bin/sh")
            { ArgumentList = { "-c", "read command" }, UseShellExecute = false, RedirectStandardInput = true });
        var orchestrator = (IProcessOrchestrator)supervisor;
        await orchestrator.StartAsync();
        try
        {
            (await supervisor.GetProcessStatusAsync()).Should().ContainKey("Radarr");
            config.ArrInstances["Radarr"].Managed = false;
            config.Apply(config, 3);
            await supervisor.ReconcileConfigurationAsync();
            (await supervisor.GetProcessStatusAsync()).Should().NotContainKey("Radarr");
        }
        finally { await orchestrator.StopAsync(); }
    }

    [Fact]
    public async Task ReconcileConfiguration_SameRevision_DoesNotBypassRestartBackoff()
    {
        var attempts = 0;
        var config = Config();
        config.Apply(config, 2);
        config.Settings.ProcessRestartDelay = 60;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => { Interlocked.Increment(ref attempts); throw new IOException("launch failed"); });
        var orchestrator = (IProcessOrchestrator)supervisor;
        try
        {
            await supervisor.ReconcileConfigurationAsync();
            await supervisor.ReconcileConfigurationAsync();
            attempts.Should().Be(1);
            (await supervisor.GetProcessStatusAsync())["Radarr"].Status.Should().Be("Backoff");
        }
        finally { await orchestrator.StopAsync(); }
    }

    [Fact]
    public async Task ReconcileConfiguration_CannotRestartExhaustedWorkerUntilRevisionChanges()
    {
        var attempts = 0;
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        config.Apply(config, 2);
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => { Interlocked.Increment(ref attempts); throw new IOException("launch failed"); });
        var orchestrator = (IProcessOrchestrator)supervisor;
        try
        {
            await supervisor.ReconcileConfigurationAsync();
            await supervisor.ReconcileConfigurationAsync();
            attempts.Should().Be(1);
            config.Apply(config, 3);
            await supervisor.ReconcileConfigurationAsync();
            attempts.Should().Be(2);
        }
        finally { await orchestrator.StopAsync(); }
    }

    [Fact]
    public async Task ReconcileConfiguration_AfterInitialStartupDoesNotCircumventDisabledAutoRestart()
    {
        var attempts = 0;
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => { Interlocked.Increment(ref attempts); throw new IOException("launch failed"); });
        var orchestrator = (IProcessOrchestrator)supervisor;
        try
        {
            await orchestrator.StartAsync();
            await supervisor.ReconcileConfigurationAsync();
            attempts.Should().Be(1);
        }
        finally { await orchestrator.StopAsync(); }
    }

    [SkippableFact]
    public async Task ManualRestart_CancelsOldRetryWithoutChargingAllowance()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var attempts = 0;
        var config = Config();
        config.Settings.ProcessRestartDelay = 1;
        config.Settings.MaxProcessRestarts = 1;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ =>
            {
                if (Interlocked.Increment(ref attempts) <= 2) throw new IOException("launch failed");
                return new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "read command" }, UseShellExecute = false, RedirectStandardInput = true };
            });
        var orchestrator = (IProcessOrchestrator)supervisor;
        await orchestrator.StartAsync();
        try
        {
            await supervisor.RestartProcessAsync("Radarr");
            await WaitUntil(() => Volatile.Read(ref attempts) == 3);
            (await supervisor.GetProcessStatusAsync())["Radarr"].IsAlive.Should().BeTrue();
        }
        finally { await orchestrator.StopAsync(); }
        attempts.Should().Be(3);
    }

    [SkippableFact]
    public async Task ConcurrentManualRestarts_LeaveOnlyOneOwnedChild_AndShutdownWaitsForExit()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var children = new List<int>();
        var config = Config();
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { "-c", "read command" },
                UseShellExecute = false,
                RedirectStandardInput = true
            });
        var orchestrator = (IProcessOrchestrator)supervisor;
        await orchestrator.StartAsync();
        children.Add((await supervisor.GetProcessStatusAsync())["Radarr"].ProcessId!.Value);
        try
        {
            await Task.WhenAll(supervisor.RestartProcessAsync("Radarr"), supervisor.RestartProcessAsync("Radarr"));
            children.Add((await supervisor.GetProcessStatusAsync())["Radarr"].ProcessId!.Value);
        }
        finally { await orchestrator.StopAsync(); }
        foreach (var pid in children)
        {
            try { using var process = Process.GetProcessById(pid); process.HasExited.Should().BeTrue(); }
            catch (ArgumentException) { }
        }
    }

    [SkippableFact]
    public async Task ImmediateChildExit_CannotDisposeProcessDuringStatusRead()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => new ProcessStartInfo("/bin/true")
            {
                UseShellExecute = false,
                RedirectStandardInput = true
            });
        var orchestrator = (IProcessOrchestrator)supervisor;
        try
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                await supervisor.RestartProcessAsync("Radarr");
                await supervisor.GetProcessStatusAsync();
                await supervisor.MonitorWorkersAsync();
            }
        }
        finally { await orchestrator.StopAsync(); }
    }

    [SkippableTheory]
    [InlineData("reconcile", true)]
    [InlineData("orchestrator", true)]
    [InlineData("manual", true)]
    [InlineData("reconcile", false)]
    public async Task RestartAllWaitsForDisabledChildExitBeforeAnyReplacement(string contender, bool reenabled)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        using var root = new DisposableHeartbeatDirectory();
        var launches = Path.Combine(root.Directory.FullName, "launches");
        var shutdown = Path.Combine(root.Directory.FullName, "shutdown");
        var release = Path.Combine(root.Directory.FullName, "release");
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { "-c", "printf '%s\\n' \"$$\" >> \"$1\"; read command; printf '%s' \"$command\" > \"$2\"; while [ ! -f \"$3\" ]; do sleep 0.02; done", "fixture", launches, shutdown, release },
                UseShellExecute = false,
                RedirectStandardInput = true
            });
        var orchestrator = (IProcessOrchestrator)supervisor;
        Task? restartAll = null, competing = null;
        await orchestrator.StartAsync();
        try
        {
            await WaitUntil(() => File.Exists(launches) && File.ReadAllLines(launches).Length == 1);
            var firstPid = int.Parse(File.ReadAllLines(launches)[0]);
            using var first = Process.GetProcessById(firstPid);
            var disabled = Config(); disabled.Settings.AutoRestartProcesses = false; disabled.ArrInstances["Radarr"].Managed = false;
            config.Apply(disabled, 2);
            restartAll = supervisor.RestartAllWorkersAsync();
            await WaitUntil(() => File.Exists(shutdown) && File.ReadAllText(shutdown) == "shutdown");
            first.HasExited.Should().BeFalse();
            if (reenabled)
            {
                var enabled = Config(); enabled.Settings.AutoRestartProcesses = false;
                config.Apply(enabled, 3);
            }
            competing = contender switch
            {
                "reconcile" => supervisor.ReconcileConfigurationAsync(),
                "manual" => supervisor.RestartProcessAsync("Radarr"),
                _ => orchestrator.StartAsync()
            };
            await Task.WhenAny(competing, Task.Delay(250));
            if (reenabled && competing.IsCompleted)
                await WaitUntil(() => File.ReadAllLines(launches).Length >= 2);
            first.HasExited.Should().BeFalse("the disposable child is still waiting for its shutdown gate");
            File.ReadAllLines(launches).Should().ContainSingle("no replacement may start until the first worker exits");
            if (reenabled) competing.IsCompleted.Should().BeFalse("worker lifecycle changes share one admission");
            File.WriteAllText(release, "");
            await Task.WhenAll(restartAll, competing).WaitAsync(TimeSpan.FromSeconds(5));
            first.HasExited.Should().BeTrue();
            if (reenabled)
            {
                var pid = (await supervisor.GetProcessStatusAsync())["Radarr"].ProcessId;
                pid.Should().NotBeNull().And.NotBe(firstPid);
                await WaitUntil(() => File.ReadAllLines(launches).Length >= 2);
            }
            else (await supervisor.GetProcessStatusAsync()).Should().NotContainKey("Radarr");
        }
        finally
        {
            File.WriteAllText(release, "");
            if (restartAll != null) await restartAll.WaitAsync(TimeSpan.FromSeconds(12));
            if (competing != null) await competing.WaitAsync(TimeSpan.FromSeconds(12));
            await orchestrator.StopAsync();
            // Baseline deliberately permits an untracked duplicate. Clean up only the fixture children.
            if (File.Exists(launches))
                foreach (var pid in File.ReadAllLines(launches).Select(int.Parse))
                    try { using var child = Process.GetProcessById(pid); if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
                    catch (ArgumentException) { }
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerLaunchRechecksLatestEligibilityAfterPreparingProcess(bool pinnedConfiguration)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config(); config.Settings.AutoRestartProcesses = false;
        using var root = new DisposableHeartbeatDirectory();
        var started = Path.Combine(root.Directory.FullName, "started");
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ =>
            {
                var disabled = Config(); disabled.Settings.AutoRestartProcesses = false; disabled.ArrInstances["Radarr"].Managed = false;
                config.Apply(disabled, 2);
                return new ProcessStartInfo("/bin/sh")
                {
                    ArgumentList = { "-c", "printf 'started' > \"$1\"; read command", "fixture", started },
                    UseShellExecute = false,
                    RedirectStandardInput = true
                };
            });
        var orchestrator = (IProcessOrchestrator)supervisor;
        try
        {
            using var operation = pinnedConfiguration ? config.BeginOperation() : null;
            await orchestrator.StartAsync();
            await Task.Delay(100);
            File.Exists(started).Should().BeFalse("the latest configuration disabled this worker before Process.Start");
        }
        finally { await orchestrator.StopAsync(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingRetry_IsCancelledByConfigRemovalOrShutdown(bool removeInstance)
    {
        var attempts = 0;
        var config = Config();
        config.Settings.ProcessRestartDelay = 1;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => { Interlocked.Increment(ref attempts); throw new IOException("launch failed"); });
        var orchestrator = (IProcessOrchestrator)supervisor;
        await orchestrator.StartAsync();
        if (removeInstance)
        {
            config.ArrInstances.Clear();
            await supervisor.RestartAllWorkersAsync();
        }
        await orchestrator.StopAsync();
        await Task.Delay(1100);
        attempts.Should().Be(1);
    }

    [SkippableFact]
    public async Task CrashedChild_UsesTheSameBoundedRetryPolicyAsLaunchFailure()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var attempts = 0;
        var config = Config();
        config.Settings.ProcessRestartDelay = 0;
        config.Settings.MaxProcessRestarts = 2;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ =>
            {
                Interlocked.Increment(ref attempts);
                return new ProcessStartInfo("/bin/false") { UseShellExecute = false, RedirectStandardInput = true };
            });
        var orchestrator = (IProcessOrchestrator)supervisor;
        await orchestrator.StartAsync();
        try { await WaitUntil(() => Volatile.Read(ref attempts) == 3); }
        finally { await orchestrator.StopAsync(); }
        attempts.Should().Be(3);
    }


    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedWorker_IsRetriedAfterAcknowledgment_UnlessRestored(bool restored)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config();
        config.Apply(config, 2);
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => new ProcessStartInfo("/bin/sh")
            { ArgumentList = { "-c", "read command" }, UseShellExecute = false, RedirectStandardInput = true });
        var orchestrator = (IProcessOrchestrator)supervisor;
        var status = Path.GetTempFileName();
        await orchestrator.StartAsync();
        try
        {
            var pid = (await supervisor.GetProcessStatusAsync())["Radarr"].ProcessId!.Value;
            var files = (Dictionary<string, string>)typeof(WorkerProcessSupervisor)
                .GetField("_statusFiles", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(supervisor)!;
            files["Radarr"] = status;
            var instance = config.ArrInstances["Radarr"];
            config.ArrInstances.Clear();
            await supervisor.StopRemovedWorkersAsync(default);
            (await supervisor.GetProcessStatusAsync()).Should().ContainKey("Radarr");
            if (restored) config.ArrInstances["Radarr"] = instance;
            await File.WriteAllTextAsync(status, System.Text.Json.JsonSerializer.Serialize(new WorkerHeartbeat
            { Instance = "Radarr", Pid = pid, Heartbeat = DateTimeOffset.UtcNow, ConfigRevision = 2 }, WorkerHeartbeat.JsonOptions));
            await supervisor.StopRemovedWorkersAsync(default);
            (await supervisor.GetProcessStatusAsync()).ContainsKey("Radarr").Should().Be(restored);
        }
        finally { await orchestrator.StopAsync(); File.Delete(status); }
    }

    [SkippableFact]
    public async Task HostShutdown_NotifiesAllWorkersBeforeOtherServicesConsumeTheGracePeriod()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        config.ArrInstances["Radarr"].Category = "movies";
        config.ArrInstances["Sonarr"] = new ArrInstanceConfig { Managed = true, Category = "series", URI = "http://127.0.0.1:1" };
        using var root = new DisposableHeartbeatDirectory();
        var path = root.Directory.FullName;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            name => new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { "-c", "touch \"$1/started-$2\"; read command; [ \"$command\" = shutdown ] || exit 1; touch \"$1/received-$2\"; while [ ! -f \"$1/received-$3\" ]; do sleep 0.02; done; touch \"$1/done-$2\"", "fixture", path, name, name == "Radarr" ? "Sonarr" : "Radarr" },
                UseShellExecute = false,
                RedirectStandardInput = true
            });
        var blocker = new AwaitWorkerShutdownService(path);
        using var host = new HostBuilder().ConfigureServices(services =>
        {
            services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(5));
            services.AddSingleton<IHostedService>(supervisor);
            services.AddSingleton<IHostedService>(blocker);
        }).Build();
        await host.StartAsync();
        try
        {
            await WaitUntil(() => File.Exists(Path.Combine(path, "started-Radarr")) && File.Exists(Path.Combine(path, "started-Sonarr")));
            await host.StopAsync();
            blocker.ObservedBoth.Should().BeTrue("workers need their shutdown signals before later services exhaust the host's deadline");
            (await supervisor.GetProcessStatusAsync()).Values.Should().OnlyContain(worker => worker.ProcessId == null);
        }
        finally { await ((IProcessOrchestrator)supervisor).StopAsync(); }
    }

    [SkippableTheory]
    [InlineData("monitor")]
    [InlineData("restart-all")]
    [InlineData("reconcile")]
    public async Task HostShutdown_PreemptsRemainingSerialLifecycleWork(string operation)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        config.ArrInstances["Radarr"].Category = "movies";
        config.ArrInstances["Sonarr"] = new ArrInstanceConfig { Managed = true, Category = "series", URI = "http://127.0.0.1:1" };
        config.ArrInstances["Lidarr"] = new ArrInstanceConfig { Managed = true, Category = "music", URI = "http://127.0.0.1:1" };
        using var root = new DisposableHeartbeatDirectory();
        var path = root.Directory.FullName;
        var launches = 0;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            name =>
            {
                Interlocked.Increment(ref launches);
                return new ProcessStartInfo("/bin/sh")
                {
                    ArgumentList = { "-c", "touch \"$1/started-$2\"; read command; [ \"$command\" = shutdown ] || exit 1; touch \"$1/received-$2\"; if [ \"$2\" = Radarr ]; then while [ ! -f \"$1/release\" ]; do sleep 0.02; done; else while [ ! -f \"$1/received-$3\" ]; do sleep 0.02; done; fi; touch \"$1/done-$2\"", "fixture", path, name, name == "Sonarr" ? "Lidarr" : "Sonarr", "--status-path", Path.Combine(path, $"status-{name}.json") },
                    UseShellExecute = false,
                    RedirectStandardInput = true
                };
            });
        var orchestrator = (IProcessOrchestrator)supervisor;
        await orchestrator.StartAsync();
        Task? running = null, stopping = null;
        try
        {
            await WaitUntil(() => config.ArrInstances.Keys.All(name => File.Exists(Path.Combine(path, $"started-{name}"))));
            if (operation == "monitor")
                foreach (var (name, status) in await supervisor.GetProcessStatusAsync())
                    await File.WriteAllTextAsync(Path.Combine(path, $"status-{name}.json"), System.Text.Json.JsonSerializer.Serialize(new WorkerHeartbeat
                    { Instance = name, Pid = status.ProcessId!.Value, Heartbeat = DateTimeOffset.UtcNow, RestartRequested = true }, WorkerHeartbeat.JsonOptions));
            if (operation == "reconcile")
                foreach (var instance in config.ArrInstances.Values) instance.Managed = false;
            running = operation switch
            {
                "monitor" => supervisor.MonitorWorkersAsync(),
                "restart-all" => supervisor.RestartAllWorkersAsync(),
                _ => supervisor.ReconcileConfigurationAsync()
            };
            await WaitUntil(() => File.Exists(Path.Combine(path, "received-Radarr")));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            stopping = ((IHostedLifecycleService)supervisor).StoppingAsync(timeout.Token);
            File.WriteAllText(Path.Combine(path, "release"), "");
            if (operation == "restart-all")
            {
                await Assert.ThrowsAsync<ConfigurationBusyException>(() => running);
                running = null; // Expected terminal deferral was observed; do not throw again in cleanup.
                await stopping;
            }
            else await Task.WhenAll(running, stopping);
            if (running is Task<bool> reconciled) (await reconciled).Should().BeFalse();
            launches.Should().Be(3);
            foreach (var name in config.ArrInstances.Keys) File.Exists(Path.Combine(path, $"done-{name}")).Should().BeTrue();
        }
        finally
        {
            File.WriteAllText(Path.Combine(path, "release"), "");
            try { await Task.WhenAll(running ?? Task.CompletedTask, stopping ?? Task.CompletedTask); }
            finally { await orchestrator.StopAsync(); }
        }
    }

    [Fact]
    public async Task HostShutdown_DuringFinalWorkerLaunchPreparationCannotAcknowledgeConfiguration()
    {
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        WorkerProcessSupervisor? supervisor = null;
        Task? stopping = null;
        var preparations = 0;
        using var candidate = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ =>
            {
                preparations++;
                stopping = ((IHostedLifecycleService)supervisor!).StoppingAsync(default);
                return new ProcessStartInfo { FileName = "fixture-must-not-launch", UseShellExecute = false };
            });
        supervisor = candidate;
        try
        {
            (await candidate.ReconcileConfigurationAsync()).Should().BeFalse();
            preparations.Should().Be(1);
        }
        finally
        {
            try { if (stopping != null) await stopping; }
            finally { await ((IProcessOrchestrator)candidate).StopAsync(); }
        }
    }

    [Fact]
    public async Task ReversibleWorkerPause_RejectsManualRestartsButAllowsExplicitResume()
    {
        var attempts = 0;
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => { Interlocked.Increment(ref attempts); throw new IOException("fixture launch"); });
        var orchestrator = (IProcessOrchestrator)supervisor;
        try
        {
            await orchestrator.StartAsync();
            await orchestrator.StopAsync();
            await Assert.ThrowsAsync<ConfigurationBusyException>(() => supervisor.RestartProcessAsync("Radarr"));
            await Assert.ThrowsAsync<ConfigurationBusyException>(() => supervisor.RestartAllWorkersAsync());
            attempts.Should().Be(1);
            await orchestrator.StartAsync();
            attempts.Should().Be(2);
        }
        finally { await orchestrator.StopAsync(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostShutdown_CannotBeUndoneByReversibleWorkerResume(bool earlyLifecycle)
    {
        var attempts = 0;
        var config = Config();
        config.Settings.AutoRestartProcesses = false;
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => { Interlocked.Increment(ref attempts); throw new IOException("fixture launch"); });
        var orchestrator = (IProcessOrchestrator)supervisor;
        await orchestrator.StartAsync();
        attempts.Should().Be(1);
        if (earlyLifecycle) await ((IHostedLifecycleService)supervisor).StoppingAsync(default);
        else await supervisor.StopAsync(default);
        await orchestrator.StartAsync();
        attempts.Should().Be(1, "a failed binary update cannot resume workers after host shutdown begins");
    }

    private sealed class AwaitWorkerShutdownService(string path) : IHostedService
    {
        public bool ObservedBoth { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!File.Exists(Path.Combine(path, "done-Radarr")) || !File.Exists(Path.Combine(path, "done-Sonarr")))
                    await Task.Delay(20, cancellationToken);
                ObservedBoth = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }

    [SkippableFact]
    public async Task RequestedRestart_UsesGracefulShutdownBeforeTerminatingWorker()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config(); config.Settings.AutoRestartProcesses = false;
        var evidence = Path.GetTempFileName(); var status = Path.GetTempFileName();
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { "-c", "read command; printf '%s' \"$command\" > \"$1\"", "worker", evidence },
                UseShellExecute = false,
                RedirectStandardInput = true
            });
        var orchestrator = (IProcessOrchestrator)supervisor;
        try
        {
            await orchestrator.StartAsync();
            var pid = (await supervisor.GetProcessStatusAsync())["Radarr"].ProcessId!.Value;
            var files = (Dictionary<string, string>)typeof(WorkerProcessSupervisor)
                .GetField("_statusFiles", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(supervisor)!;
            files["Radarr"] = status;
            await File.WriteAllTextAsync(status, System.Text.Json.JsonSerializer.Serialize(new WorkerHeartbeat
            { Instance = "Radarr", Pid = pid, Heartbeat = DateTimeOffset.UtcNow, RestartRequested = true }, WorkerHeartbeat.JsonOptions));
            await supervisor.MonitorWorkersAsync();
            (await File.ReadAllTextAsync(evidence)).Should().Be("shutdown");
            (await supervisor.GetProcessStatusAsync())["Radarr"].IsAlive.Should().BeFalse();
        }
        finally { await orchestrator.StopAsync(); File.Delete(evidence); File.Delete(status); }
    }

    [SkippableFact]
    public async Task MissingHeartbeatUsesLastObservationThenExpiresWithoutNewEvidence()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses Unix child processes.");
        var config = Config(); config.Settings.AutoRestartProcesses = false;
        using var root = new DisposableHeartbeatDirectory();
        var status = Path.Combine(root.Directory.FullName, "status.json");
        var clock = new HeartbeatClock();
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { "-c", "read command", "--status-path", status },
                UseShellExecute = false,
                RedirectStandardInput = true
            })
        { Clock = clock };
        var orchestrator = (IProcessOrchestrator)supervisor;
        try
        {
            await orchestrator.StartAsync();
            var pid = (await supervisor.GetProcessStatusAsync())["Radarr"].ProcessId!.Value;
            var owners = (Dictionary<Process, string>)typeof(WorkerProcessSupervisor)
                .GetField("_dispatchOwners", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(supervisor)!;
            var report = new WorkerHeartbeat
            {
                Instance = "Radarr",
                Pid = pid,
                LaunchOwner = owners.Single().Value,
                Heartbeat = DateTimeOffset.UtcNow.AddHours(-1),
                LoadedConfigRevision = 12,
                ItemsSearched = 3
            };
            var json = System.Text.Json.JsonSerializer.Serialize(report, WorkerHeartbeat.JsonOptions);
            await File.WriteAllTextAsync(status, json);
            (await supervisor.GetProcessStatusAsync())["Radarr"].ItemsSearched.Should().Be(3,
                "a valid launch identity is independent of the worker clock moving backwards");

            File.Delete(status);
            clock.Elapsed = TimeSpan.FromSeconds(10);
            await supervisor.MonitorWorkersAsync();
            var unavailable = (await supervisor.GetProcessStatusAsync())["Radarr"];
            unavailable.IsAlive.Should().BeTrue();
            unavailable.ProcessId.Should().Be(pid);
            unavailable.ItemsSearched.Should().Be(3);

            // Restoring identical evidence must not reset the timeout.
            await File.WriteAllTextAsync(status, json);
            clock.Elapsed = TimeSpan.FromSeconds(16);
            await supervisor.MonitorWorkersAsync();
            (await supervisor.GetProcessStatusAsync())["Radarr"].IsAlive.Should().BeFalse();
        }
        finally { await orchestrator.StopAsync(); }
    }

    private sealed class HeartbeatClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    private sealed class DisposableHeartbeatDirectory : IDisposable
    {
        internal DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("torrentarr-worker-heartbeat-");
        public void Dispose() => Directory.Delete(recursive: true);
    }

    private static TorrentarrConfig Config()
    {
        var config = new TorrentarrConfig();
        config.Settings.FFprobeAutoUpdate = false;
        config.Settings.AutoRestartProcesses = true;
        config.Settings.ProcessRestartWindow = 3600;
        config.ArrInstances["Radarr"] = new ArrInstanceConfig { Managed = true, URI = "http://127.0.0.1:1" };
        return config;
    }

    private static async Task WaitUntil(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(20, timeout.Token);
    }
}

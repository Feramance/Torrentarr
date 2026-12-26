using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class QBitCategoryWorkerManagerTests
{
    [Fact]
    public async Task ShutdownDrainsCategoryAddedAfterEmptyStartup()
    {
        var config = new TorrentarrConfig();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var state = new ProcessStateManager();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await allowExit.Task.WaitAsync(deadline.Token);
            ct.ThrowIfCancellationRequested();
            return false;
        });
        var startedEmpty = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new Mock<ILogger<QBitCategoryWorkerManager>>();
        logger.Setup(l => l.Log(LogLevel.Debug, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(call =>
            {
                if (call.Arguments[2]?.ToString() == "No qBit-only managed categories to process")
                    startedEmpty.TrySetResult();
            }));
        using var manager = new QBitCategoryWorkerManager(logger.Object,
            config, services.GetRequiredService<IServiceScopeFactory>(), state, connectivity.Object);
        await manager.StartAsync(deadline.Token);
        await startedEmpty.Task.WaitAsync(deadline.Token);
        config.TorrentClients["qBit"] = new() { ManagedCategories = ["added-later"] };
        await manager.SyncWorkersWithConfigAsync();
        await entered.Task.WaitAsync(deadline.Token);

        var stopping = manager.StopAsync(deadline.Token);
        try
        {
            await cancelled.Task.WaitAsync(deadline.Token);
            (await Task.WhenAny(stopping, Task.Delay(150, deadline.Token))).Should().NotBeSameAs(stopping);
        }
        finally
        {
            allowExit.TrySetResult();
            await stopping;
        }
        state.GetState("qbit-added-later")!.Alive.Should().BeFalse();
    }

    [Fact]
    public async Task ConfigSyncRemovesRetiredCategoryStateButPreservesOtherStates()
    {
        var config = new TorrentarrConfig();
        var state = new ProcessStateManager();
        var retired = new ArrProcessState { Name = "qbit-old", Kind = "category", Category = "old", Alive = false, SeedingCount = 8 };
        state.Initialize(retired.Name, retired);
        state.Initialize("host", new ArrProcessState { Name = "host", Kind = "host", Alive = true });
        state.Initialize("Failed", new ArrProcessState { Name = "Failed", Kind = "category", Category = "failed", Alive = true });
        using var services = new ServiceCollection().BuildServiceProvider();
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return false;
        });
        using var manager = new QBitCategoryWorkerManager(NullLogger<QBitCategoryWorkerManager>.Instance,
            config, services.GetRequiredService<IServiceScopeFactory>(), state, connectivity.Object);
        try
        {
            await manager.SyncWorkersWithConfigAsync();
            state.GetState("qbit-old").Should().BeNull();
            state.GetState("host")!.Alive.Should().BeTrue();
            state.GetState("Failed")!.Alive.Should().BeTrue();
            config.TorrentClients["qBit"] = new() { ManagedCategories = ["old"] };
            await manager.SyncWorkersWithConfigAsync();
            state.GetState("qbit-old").Should().NotBeNull().And.NotBeSameAs(retired);
            state.GetState("qbit-old")!.SeedingCount.Should().BeNull();
        }
        finally { await manager.SuspendAsync(); }
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("retire")]
    [InlineData("readd")]
    public async Task DelayedWorkerExitRetainsExactWorkerUntilReconciliation(string operation)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { ManagedCategories = ["slow"] };
        using var services = new ServiceCollection().BuildServiceProvider();
        var states = new ProcessStateManager();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await allowExit.Task.WaitAsync(deadline.Token); // Native operation ignores worker cancellation until it returns.
                ct.ThrowIfCancellationRequested();
            }
            replacementEntered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return false;
        });
        using var manager = new QBitCategoryWorkerManager(NullLogger<QBitCategoryWorkerManager>.Instance,
            config, services.GetRequiredService<IServiceScopeFactory>(), states, connectivity.Object);
        var workers = (ConcurrentDictionary<string, (Task Task, CancellationTokenSource Cts)>)typeof(QBitCategoryWorkerManager)
            .GetField("_workers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        Task stopping = Task.CompletedTask, concurrentSync = Task.CompletedTask;
        try
        {
            await manager.SyncWorkersWithConfigAsync();
            await entered.Task.WaitAsync(deadline.Token);
            var original = workers["slow"];
            if (operation != "restart") config.TorrentClients["qBit"].ManagedCategories = [];
            stopping = operation == "restart" ? manager.RestartCategoryAsync("slow") : manager.SyncWorkersWithConfigAsync();
            await cancelled.Task.WaitAsync(deadline.Token);
            if (operation == "readd") config.TorrentClients["qBit"].ManagedCategories = ["slow"];
            if (operation != "retire") concurrentSync = manager.SyncWorkersWithConfigAsync();

            await Task.WhenAll(stopping, concurrentSync).WaitAsync(deadline.Token);
            workers.Should().ContainKey("slow");
            workers["slow"].Task.Should().BeSameAs(original.Task);
            workers["slow"].Cts.Should().BeSameAs(original.Cts);
            original.Task.IsCompleted.Should().BeFalse();
            original.Cts.Token.IsCancellationRequested.Should().BeTrue();
            Volatile.Read(ref calls).Should().Be(1);
            replacementEntered.Task.IsCompleted.Should().BeFalse();
            if (operation == "restart")
            {
                // The database watchdog can request another restart while this exact task drains.
                await manager.RestartAllCategoriesAsync().WaitAsync(deadline.Token);
                workers["slow"].Task.Should().BeSameAs(original.Task);
                Volatile.Read(ref calls).Should().Be(1);
            }

            allowExit.TrySetResult();
            try { await original.Task.WaitAsync(deadline.Token); }
            catch (OperationCanceledException) { }
            if (operation == "retire")
            {
                while (workers.ContainsKey("slow") || states.GetState("qbit-slow") != null)
                    await Task.Delay(10, deadline.Token);
                Volatile.Read(ref calls).Should().Be(1);
            }
            else
            {
                await replacementEntered.Task.WaitAsync(deadline.Token);
                while (!workers.TryGetValue("slow", out var current) || current.Task == original.Task)
                    await Task.Delay(10, deadline.Token);
                workers["slow"].Task.Should().NotBeSameAs(original.Task);
                states.GetState("qbit-slow")!.Alive.Should().BeTrue();
                states.GetState("qbit-slow")!.Rebuilding.Should().BeFalse();
                Volatile.Read(ref calls).Should().Be(2);
                if (operation == "restart")
                {
                    var replacement = workers["slow"];
                    await manager.RestartCategoryAsync("slow").WaitAsync(deadline.Token);
                    while (Volatile.Read(ref calls) != 3) await Task.Delay(10, deadline.Token);
                    replacement.Task.IsCompleted.Should().BeTrue();
                    workers["slow"].Task.Should().NotBeSameAs(replacement.Task);
                    states.GetState("qbit-slow")!.Alive.Should().BeTrue();
                }
            }
        }
        finally
        {
            allowExit.TrySetResult();
            await Task.WhenAll(stopping, concurrentSync);
            await manager.SuspendAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThrowingCancellationCallbackDoesNotAbandonWorker(bool suspend)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { ManagedCategories = ["slow"] };
        using var services = new ServiceCollection().BuildServiceProvider();
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return false;
        });
        using var manager = new QBitCategoryWorkerManager(NullLogger<QBitCategoryWorkerManager>.Instance,
            config, services.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), connectivity.Object);
        var workers = (ConcurrentDictionary<string, (Task Task, CancellationTokenSource Cts)>)typeof(QBitCategoryWorkerManager)
            .GetField("_workers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        var old = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldCts = new CancellationTokenSource();
        using var registration = oldCts.Token.Register(() =>
        {
            cancelled.TrySetResult();
            throw new InvalidOperationException("fixture callback failure");
        });
        workers["slow"] = (old.Task, oldCts);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stopping = suspend ? manager.SuspendAsync() : manager.RestartCategoryAsync("slow");
        try
        {
            await cancelled.Task.WaitAsync(deadline.Token);
            workers["slow"].Task.Should().BeSameAs(old.Task);
            stopping.IsCompleted.Should().BeFalse();
            old.TrySetResult();
            await stopping.WaitAsync(deadline.Token);
            if (suspend) workers.Should().NotContainKey("slow");
            else workers["slow"].Task.Should().NotBeSameAs(old.Task);
        }
        finally
        {
            old.TrySetResult();
            try { await stopping; }
            catch (AggregateException) { }
            await manager.SuspendAsync();
        }
    }

    [Fact]
    public async Task FailedSuspension_RestartsStoppedWorkersAndWaitsForTimedOutWorkerToExit()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { ManagedCategories = ["fast", "slow"] };
        using var services = new ServiceCollection().BuildServiceProvider();
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return false;
        });
        using var manager = new QBitCategoryWorkerManager(NullLogger<QBitCategoryWorkerManager>.Instance,
            config, services.GetRequiredService<IServiceScopeFactory>(), new ProcessStateManager(), connectivity.Object);
        var workers = (ConcurrentDictionary<string, (Task Task, CancellationTokenSource Cts)>)typeof(QBitCategoryWorkerManager)
            .GetField("_workers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCts = new CancellationTokenSource();
        var slowCts = new CancellationTokenSource();
        workers["fast"] = (Task.CompletedTask, fastCts);
        workers["slow"] = (slow.Task, slowCts);
        try
        {
            await FluentActions.Awaiting(() => manager.SuspendAsync()).Should().ThrowAsync<TimeoutException>();
            workers["fast"].Cts.Should().NotBeSameAs(fastCts);
            workers["slow"].Task.Should().BeSameAs(slow.Task);
            slow.SetResult();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!workers.TryGetValue("slow", out var replacement) || replacement.Task == slow.Task)
                await Task.Delay(10, timeout.Token);
            workers["slow"].Cts.Should().NotBeSameAs(slowCts);
        }
        finally
        {
            slow.TrySetResult();
            await manager.SuspendAsync();
        }
    }
}

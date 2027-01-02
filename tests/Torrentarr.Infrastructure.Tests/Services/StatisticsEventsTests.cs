using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class StatisticsEventsTests
{
    [Fact]
    public async Task ObserverWaitsWithoutSubscribersAndResumesWithoutLosingInvalidation()
    {
        var path = Path.Combine(Path.GetTempPath(), $"torrentarr-idle-statistics-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Pooling=False";
        try
        {
            var services = new ServiceCollection();
            services.AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connectionString));
            services.AddSingleton<ProcessStateManager>();
            using var provider = services.BuildServiceProvider();
            var scopes = new CountingScopes(provider.GetRequiredService<IServiceScopeFactory>());
            using var events = new StatisticsEvents(scopes, NullLogger<StatisticsEvents>.Instance);
            await using var writer = new SqliteConnection(connectionString);
            await writer.OpenAsync();
            await using var command = writer.CreateCommand();
            command.CommandText = "CREATE TABLE observation (value INTEGER)";
            await command.ExecuteNonQueryAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await events.StartAsync(timeout.Token);
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200), timeout.Token);
                scopes.Created.Should().Be(0);
                var (id, reader) = events.Subscribe();
                (await reader.ReadAsync(timeout.Token)).Should().Be(0);
                var active = await reader.ReadAsync(timeout.Token);
                scopes.Created.Should().Be(1);
                command.CommandText = "INSERT INTO observation VALUES (1)";
                await command.ExecuteNonQueryAsync();
                (await reader.ReadAsync(timeout.Token)).Should().BeGreaterThan(active);
                events.Unsubscribe(id);
                await scopes.Disposed.Task.WaitAsync(timeout.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(1200), timeout.Token);
                scopes.Created.Should().Be(1);
                var (second, afterIdle) = events.Subscribe();
                await afterIdle.ReadAsync(timeout.Token);
                await afterIdle.ReadAsync(timeout.Token);
                scopes.Created.Should().Be(2);
                events.Unsubscribe(second);
            }
            finally { await events.StopAsync(default); }
        }
        finally { File.Delete(path); }
    }

    private sealed class CountingScopes(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _created;
        public int Created => Volatile.Read(ref _created);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref _created);
            return new ObservedScope(inner.CreateScope(), () => Disposed.TrySetResult());
        }
        private sealed class ObservedScope(IServiceScope inner, Action disposed) : IServiceScope
        {
            public IServiceProvider ServiceProvider => inner.ServiceProvider;
            public void Dispose() { inner.Dispose(); disposed(); }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Observer_DetectsCommitsFromAnotherConnection_AndCoalescesNotifications(bool withSupervisor)
    {
        var path = Path.Combine(Path.GetTempPath(), $"torrentarr-statistics-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Pooling=False";
        try
        {
            var services = new ServiceCollection();
            services.AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connectionString));
            services.AddSingleton<ProcessStateManager>();
            if (withSupervisor) services.AddSingleton(new WorkerProcessSupervisor(new TorrentarrConfig(), NullLogger<WorkerProcessSupervisor>.Instance));
            using var provider = services.BuildServiceProvider();
            await using var writer = new SqliteConnection(connectionString);
            await writer.OpenAsync();
            await using var command = writer.CreateCommand();
            command.CommandText = "CREATE TABLE observation (value INTEGER)";
            await command.ExecuteNonQueryAsync();
            using var events = new StatisticsEvents(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<StatisticsEvents>.Instance);
            var (id, reader) = events.Subscribe();
            (await reader.ReadAsync()).Should().Be(0);
            await events.StartAsync(default);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var initial = await reader.ReadAsync(timeout.Token); // first runtime snapshot
            command.CommandText = "INSERT INTO observation VALUES (1)";
            await command.ExecuteNonQueryAsync();
            (await reader.ReadAsync(timeout.Token)).Should().BeGreaterThan(initial);
            events.Publish(); events.Publish(); events.Publish();
            (await reader.ReadAsync(timeout.Token)).Should().Be(events.Revision);
            events.Unsubscribe(id);
            await events.StopAsync(timeout.Token);
        }
        finally { File.Delete(path); }
    }
}

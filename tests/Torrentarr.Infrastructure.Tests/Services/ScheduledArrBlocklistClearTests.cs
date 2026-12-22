using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class ScheduledArrBlocklistClearTests : IDisposable
{
    private static readonly DateTimeOffset Sunday = new(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("torrentarr-blocklist-");
    private readonly ServiceProvider _services;
    private readonly TorrentarrConfig _config = new();

    public ScheduledArrBlocklistClearTests()
    {
        _services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite($"Data Source={Path.Combine(_root.FullName, "test.db")};Pooling=False"))
            .BuildServiceProvider();
        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
    }

    private ScheduledArrBlocklistClearService CreateService() => new(_config,
        _services.GetRequiredService<IServiceScopeFactory>(), Mock.Of<IConfigReloader>(), NullLogger<ScheduledArrBlocklistClearService>.Instance);

    private static ArrInstanceConfig Arr(BlocklistServer server, string type = "radarr", string cron = "0 3 * * 0") => new()
    {
        Type = type,
        URI = server.Uri,
        APIKey = "test-key",
        Managed = true,
        ClearBlocklistEnabled = true,
        ClearBlocklistCron = cron
    };

    [Theory]
    [InlineData("radarr", "v3")]
    [InlineData("sonarr", "v3")]
    [InlineData("lidarr", "v1")]
    [InlineData("readarr", "v1")]
    public async Task ReadsEveryPageThenClearsInBatches(string type, string version)
    {
        await using var server = new BlocklistServer(205);
        _config.ArrInstances["arr"] = Arr(server, type);
        using var service = CreateService();
        await service.RunDueAsync(Sunday);

        server.Requests.Select(request => request.Method).Should().Equal("GET", "GET", "GET", "DELETE", "DELETE", "DELETE");
        server.Requests.Where(request => request.Method == "GET").Should().OnlyContain(request => request.Path == $"/api/{version}/blocklist");
        server.Requests.Where(request => request.Method == "DELETE").Should().OnlyContain(request => request.Path == $"/api/{version}/blocklist/bulk");
        server.Requests.Should().OnlyContain(request => request.ApiKey == "test-key");
        server.Deleted.Select(batch => batch.Length).Should().Equal(100, 100, 5);
        server.Deleted.SelectMany(batch => batch).Should().Equal(Enumerable.Range(1, 205));
        server.Records.Should().BeEmpty();
    }

    [Fact]
    public async Task IndependentSchedulesDisabledInstancesAndRestartClaims()
    {
        await using var first = new BlocklistServer(1);
        await using var second = new BlocklistServer(1);
        await using var disabled = new BlocklistServer(1);
        _config.ArrInstances["first"] = Arr(first);
        _config.ArrInstances["second"] = Arr(second, "sonarr", "0 4 * * 0");
        _config.ArrInstances["disabled"] = Arr(disabled);
        _config.ArrInstances["disabled"].ClearBlocklistEnabled = false;
        _config.ArrInstances["unmanaged"] = Arr(disabled, "lidarr");
        _config.ArrInstances["unmanaged"].Managed = false;

        using (var service = CreateService())
        {
            await service.RunDueAsync(Sunday.AddMinutes(-1));
            await service.RunDueAsync(Sunday);
            await service.RunDueAsync(Sunday.AddSeconds(35));
        }
        first.Requests.Should().HaveCount(2);
        second.Requests.Should().BeEmpty();
        disabled.Requests.Should().BeEmpty();

        using var restarted = CreateService();
        await restarted.RunDueAsync(Sunday.AddSeconds(50));
        await restarted.RunDueAsync(Sunday.AddHours(1));
        first.Requests.Should().HaveCount(2);
        second.Deleted.Should().ContainSingle();
        disabled.Requests.Should().BeEmpty();
        await restarted.RunDueAsync(Sunday.AddDays(7));
        first.Requests.Should().HaveCount(3); // Next week reads the empty blocklist and sends no delete.
    }

    [Fact]
    public async Task IncompleteInventoryDoesNotDeleteAndFailureIsIsolated()
    {
        await using var incomplete = new BlocklistServer(205) { InconsistentPage = 2 };
        await using var healthy = new BlocklistServer(1);
        _config.ArrInstances["incomplete"] = Arr(incomplete);
        _config.ArrInstances["healthy"] = Arr(healthy, "lidarr");
        using var service = CreateService();
        await service.RunDueAsync(Sunday);
        incomplete.Deleted.Should().BeEmpty();
        incomplete.Records.Should().HaveCount(205);
        healthy.Records.Should().BeEmpty();
    }

    [Fact]
    public async Task PartialFailureWaitsForNextScheduleAndReadsFreshInventory()
    {
        await using var server = new BlocklistServer(205) { FailDeleteAt = 2 };
        _config.ArrInstances["arr"] = Arr(server);
        using var service = CreateService();
        await service.RunDueAsync(Sunday);
        server.Records.Should().Equal(Enumerable.Range(101, 105));
        server.Deleted.Should().ContainSingle();
        var requests = server.Requests.Count;
        await service.RunDueAsync(Sunday.AddSeconds(20));
        server.Requests.Should().HaveCount(requests);

        server.FailDeleteAt = 0;
        await service.RunDueAsync(Sunday.AddDays(7));
        server.Records.Should().BeEmpty();
        server.Deleted.SelectMany(batch => batch).Should().Equal(Enumerable.Range(1, 205));
    }

    [Fact]
    public async Task ReloadInvalidatesAnInFlightInventoryAndDoesNotOverlapRuns()
    {
        await using var server = new BlocklistServer(1) { PauseRead = true };
        _config.ArrInstances["arr"] = Arr(server, cron: "* * * * *");
        using var service = CreateService();
        var running = service.RunDueAsync(Sunday);
        await server.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.RunDueAsync(Sunday.AddMinutes(1));
        server.Requests.Should().ContainSingle();

        var replacement = new TorrentarrConfig();
        replacement.ArrInstances["arr"] = Arr(server, cron: "* * * * *");
        replacement.ArrInstances["arr"].ClearBlocklistEnabled = false;
        _config.Apply(replacement, 1);
        server.ReleaseRead.TrySetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        await service.RunDueAsync(Sunday.AddMinutes(2));
        server.Deleted.Should().BeEmpty();
        server.Records.Should().ContainSingle();

        var enabled = new TorrentarrConfig();
        enabled.ArrInstances["arr"] = Arr(server, cron: "0 4 * * 0");
        _config.Apply(enabled, 2);
        await service.RunDueAsync(Sunday.AddHours(1));
        server.Records.Should().BeEmpty();
    }

    public void Dispose()
    {
        _services.Dispose();
        _root.Delete(recursive: true);
    }

    private sealed class BlocklistServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _loop;
        private int _deleteAttempts;
        public string Uri { get; }
        public List<int> Records { get; }
        public ConcurrentQueue<(string Method, string Path, string? ApiKey)> Requests { get; } = new();
        public ConcurrentQueue<int[]> Deleted { get; } = new();
        public int FailDeleteAt { get; set; }
        public int InconsistentPage { get; init; }
        public bool PauseRead { get; init; }
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlocklistServer(int count)
        {
            Records = Enumerable.Range(1, count).ToList();
            _listener = LoopbackHttpListener.Start(out var port);
            Uri = $"http://127.0.0.1:{port}";
            _loop = ServeAsync();
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                try
                {
                    var request = context.Request;
                    Requests.Enqueue((request.HttpMethod, request.Url!.AbsolutePath, request.Headers["X-Api-Key"]));
                    string body;
                    if (request.HttpMethod == "GET")
                    {
                        if (PauseRead)
                        {
                            ReadStarted.TrySetResult();
                            await ReleaseRead.Task;
                        }
                        var page = int.Parse(request.QueryString["page"]!);
                        const int pageSize = 100;
                        body = JsonConvert.SerializeObject(new
                        {
                            page,
                            pageSize,
                            totalRecords = Records.Count + (page == InconsistentPage ? 1 : 0),
                            records = Records.Skip((page - 1) * pageSize).Take(pageSize).Select(id => new { id })
                        });
                    }
                    else
                    {
                        using var reader = new StreamReader(request.InputStream);
                        var ids = JObject.Parse(await reader.ReadToEndAsync())["ids"]!.ToObject<int[]>()!;
                        if (++_deleteAttempts == FailDeleteAt)
                            context.Response.StatusCode = 400;
                        else
                        {
                            Deleted.Enqueue(ids);
                            Records.RemoveAll(ids.Contains);
                        }
                        body = "{}";
                    }
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                }
                catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { }
                finally { context.Response.Close(); }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            ReleaseRead.TrySetResult();
            await _loop;
        }
    }
}

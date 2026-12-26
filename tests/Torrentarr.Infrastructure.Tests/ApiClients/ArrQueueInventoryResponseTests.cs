using System.Net;
using System.Collections.Concurrent;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class ArrQueueInventoryResponseTests
{
    private static readonly string[] Apps = ["radarr", "sonarr", "lidarr", "readarr"];

    public static IEnumerable<object[]> InvalidPages()
    {
        string[] bodies =
        [
            """{"page":1,"pageSize":1000}""",
            """{"page":1,"pageSize":1000,"records":[]}""",
            """{"page":1,"pageSize":1000,"totalRecords":0}""",
            """{"page":1,"pageSize":1000,"totalRecords":null,"records":[]}""",
            """{"page":1,"pageSize":1000,"totalRecords":"0","records":[]}""",
            """{"page":"1","pageSize":1000,"totalRecords":0,"records":[]}""",
            """{"page":1,"pageSize":"1000","totalRecords":0,"records":[]}""",
            """{"page":1,"pageSize":1000,"TotalRecords":0,"records":[]}""",
            """{"page":1,"Page":1,"pageSize":1000,"totalRecords":0,"records":[]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"totalRecords":0,"records":[]}""",
            """{"page":1,"pageSize":1000,"totalRecords":0,"records":null}""",
            """{"page":1,"pageSize":1000,"totalRecords":0,"records":{}}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[null]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":0}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":-5}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":"7"}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":7.0}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"Id":7}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":7,"Id":8}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":7,"id":8}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":2,"records":[{"id":7},{"id":7}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":7,"downloadId":42}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":7,"downloadId":"a","DownloadId":null}]}""",
            """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":7,"DownloadId":"a"}]}"""
        ];
        foreach (var app in Apps)
            foreach (var body in bodies)
                yield return [app, body];
    }

    [Theory]
    [MemberData(nameof(InvalidPages))]
    public async Task MalformedSuccessfulPageCannotBecomeVerifiedQueue(string app, string body)
    {
        await using var server = new QueueServer(_ => body);
        await FluentActions.Awaiting(() => ReadAllAsync(app, server)).Should().ThrowAsync<IOException>();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task VerifiedEmptyQueueAndNullableDownloadIdentityRemainValid(string app)
    {
        await using var server = new QueueServer(_ => """{"page":1,"pageSize":1000,"totalRecords":0,"records":[]}""");
        (await ReadAllAsync(app, server)).Should().BeEmpty();

        server.Page = _ => """{"page":1,"pageSize":1000,"totalRecords":3,"records":[{"id":1,"downloadId":null},{"id":2},{"id":3,"downloadId":"abc"}]}""";
        (await ReadAllAsync(app, server)).Should().Equal((1, (string?)null), (2, null), (3, "abc"));
    }

    [Theory]
    [InlineData("radarr", "v3")]
    [InlineData("sonarr", "v3")]
    [InlineData("sonarr", "v5")]
    [InlineData("lidarr", "v3")]
    [InlineData("readarr", "v3")]
    public async Task FullQueueStillUsesVerifiedServerPaging(string app, string sonarrVersion)
    {
        await using var server = new QueueServer(page => page == 1
            ? """{"page":1,"pageSize":2,"totalRecords":3,"records":[{"id":1},{"id":2}]}"""
            : """{"page":2,"pageSize":2,"totalRecords":3,"records":[{"id":3}]}""", sonarrVersion);
        (await ReadAllAsync(app, server)).Select(item => item.Id).Should().Equal(1, 2, 3);
        var flag = app switch
        {
            "radarr" => "includeUnknownMovieItems=true",
            "sonarr" => "includeUnknownSeriesItems=true",
            "lidarr" => "includeUnknownArtistItems=true",
            _ => "includeUnknownAuthorItems=true"
        };
        server.QueueQueries.Should().HaveCount(2).And.OnlyContain(query => query.Contains(flag));
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task SinglePageQueueDepthRequiresExplicitEnvelopeAndRecords(string app)
    {
        await using var server = new QueueServer(_ => """{"totalRecords":0}""");
        await FluentActions.Awaiting(() => ReadTotalAsync(app, server)).Should().ThrowAsync<IOException>();
        server.Page = _ => "";
        await FluentActions.Awaiting(() => ReadTotalAsync(app, server)).Should().ThrowAsync<IOException>();
        server.Page = _ => """{"page":1,"pageSize":1,"totalRecords":17,"records":[{"id":7}]}""";
        (await ReadTotalAsync(app, server)).Should().Be(17);
    }

    public static IEnumerable<object[]> FalseEmptyCases() =>
        Apps.SelectMany(app => new[]
        {
            new object[] { app, """{"page":1,"pageSize":1000}""" },
            new object[] { app, """{"page":1,"pageSize":1000,"totalRecords":1,"records":[{}]}""" }
        });

    [Theory]
    [MemberData(nameof(FalseEmptyCases))]
    public async Task SyncRetainsPersistedQueueUntilVerifiedEmptyPage(string app, string body)
    {
        await using var server = new QueueServer(_ => body);
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        const string instance = "Arr-Fixture";
        db.Add(app switch
        {
            "radarr" => (object)new MovieQueueModel { ArrInstance = instance, QueueId = 7 },
            "sonarr" => new EpisodeQueueModel { ArrInstance = instance, QueueId = 7 },
            "lidarr" => new AlbumQueueModel { ArrInstance = instance, QueueId = 7 },
            _ => new BookQueueModel { ArrInstance = instance, QueueId = 7 }
        });
        await db.SaveChangesAsync();

        var config = new TorrentarrConfig();
        config.ArrInstances[instance] = new() { Type = app, Category = "fixture", URI = server.Url, APIKey = server.Key };
        var service = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, new DatabaseRestartCoordinator());
        IQueryable<int?> ReadIds() => app switch
        {
            "radarr" => db.MovieQueue.AsNoTracking().Select(row => row.QueueId),
            "sonarr" => db.EpisodeQueue.AsNoTracking().Select(row => row.QueueId),
            "lidarr" => db.AlbumQueue.AsNoTracking().Select(row => row.QueueId),
            _ => db.BookQueue.AsNoTracking().Select(row => row.QueueId)
        };

        await service.SyncQueueAsync(instance);
        (await ReadIds().ToListAsync()).Should().Equal(7);

        server.Page = _ => """{"page":1,"pageSize":1000,"totalRecords":0,"records":[]}""";
        await service.SyncQueueAsync(instance);
        (await ReadIds().ToListAsync()).Should().BeEmpty();
    }

    private static async Task<(int Id, string? DownloadId)[]> ReadAllAsync(string app, QueueServer server)
    {
        switch (app)
        {
            case "radarr":
                using (var radarr = new RadarrClient(server.Url, server.Key))
                    return (await radarr.GetAllQueueAsync()).Select(item => (item.Id, item.DownloadId)).ToArray();
            case "sonarr":
                using (var sonarr = new SonarrClient(server.Url, server.Key))
                    return (await sonarr.GetAllQueueAsync()).Select(item => (item.Id, item.DownloadId)).ToArray();
            case "lidarr":
                using (var lidarr = new LidarrClient(server.Url, server.Key))
                    return (await lidarr.GetAllQueueAsync()).Select(item => (item.Id, item.DownloadId)).ToArray();
            default:
                using (var readarr = new ReadarrClient(server.Url, server.Key))
                    return (await readarr.GetAllQueueAsync()).Select(item => (item.Id, item.DownloadId)).ToArray();
        }
    }

    private static async Task<int> ReadTotalAsync(string app, QueueServer server)
    {
        switch (app)
        {
            case "radarr":
                using (var radarr = new RadarrClient(server.Url, server.Key))
                    return (await radarr.GetQueueAsync(pageSize: 1)).TotalRecords;
            case "sonarr":
                using (var sonarr = new SonarrClient(server.Url, server.Key))
                    return (await sonarr.GetQueueAsync(pageSize: 1)).TotalRecords;
            case "lidarr":
                using (var lidarr = new LidarrClient(server.Url, server.Key))
                    return (await lidarr.GetQueueAsync(pageSize: 1)).TotalRecords;
            default:
                using (var readarr = new ReadarrClient(server.Url, server.Key))
                    return (await readarr.GetQueueAsync(pageSize: 1)).TotalRecords;
        }
    }

    private sealed class QueueServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _loop;
        private readonly CancellationTokenSource _stop = new();
        public string Url { get; }
        public string Key { get; } = Guid.NewGuid().ToString("N");
        public ConcurrentQueue<string> QueueQueries { get; } = new();
        public Func<int, string> Page { get; set; }
        public QueueServer(Func<int, string> page, string apiVersion = "v3")
        {
            Page = page;
            _listener = LoopbackHttpListener.Start(out var port);
            Url = $"http://127.0.0.1:{port}";
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        var ctx = await _listener.GetContextAsync().WaitAsync(_stop.Token);
                        var path = ctx.Request.Url!.AbsolutePath;
                        if (path.EndsWith("/queue", StringComparison.Ordinal)) QueueQueries.Enqueue(ctx.Request.Url.Query);
                        var body = path == "/api" ? $"{{\"current\":\"{apiVersion}\"}}"
                            : path.EndsWith("/system/status", StringComparison.Ordinal) ? $"{{\"version\":\"{(apiVersion == "v5" ? "5.0.0" : "3.0.0")}\"}}"
                            : path.EndsWith("/queue", StringComparison.Ordinal) ? Page(int.Parse(ctx.Request.QueryString["page"] ?? "1"))
                            : throw new InvalidOperationException("Unexpected fixture request");
                        ctx.Response.StatusCode = 200;
                        var bytes = Encoding.UTF8.GetBytes(body);
                        ctx.Response.ContentLength64 = bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(bytes, _stop.Token);
                        ctx.Response.Close();
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            });
        }
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
            _listener.Close();
            _stop.Dispose();
        }
    }
}

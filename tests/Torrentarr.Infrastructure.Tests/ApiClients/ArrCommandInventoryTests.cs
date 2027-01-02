using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class ArrCommandInventoryTests
{
    private static readonly string[] Apps = ["radarr", "sonarr", "lidarr", "readarr"];

    public static IEnumerable<object[]> InvalidCommands()
    {
        string[] bodies =
        [
            """[{}]""",
            """[{"id":7,"status":"started"}]""",
            """[{"id":7,"name":"EpisodeSearch"}]""",
            """[{"name":"EpisodeSearch","status":"started"}]""",
            """[{"id":0,"name":"EpisodeSearch","status":"started"}]""",
            """[{"id":-7,"name":"EpisodeSearch","status":"started"}]""",
            """[{"id":"7","name":"EpisodeSearch","status":"started"}]""",
            """[{"id":7.0,"name":"EpisodeSearch","status":"started"}]""",
            """[{"id":7,"name":42,"status":"started"}]""",
            """[{"id":7,"name":" ","status":"started"}]""",
            """[{"id":7,"name":" EpisodeSearch ","status":"started"}]""",
            """[{"id":7,"name":"Episode Search","status":"started"}]""",
            """[{"id":7,"name":"123","status":"started"}]""",
            """[{"id":7,"name":"EpisodeSearch","status":1}]""",
            """[{"id":7,"name":"EpisodeSearch","status":null}]""",
            """[{"id":7,"name":"EpisodeSearch","status":"futureStatus"}]""",
            """[{"Id":7,"name":"EpisodeSearch","status":"started"}]""",
            """[{"id":7,"Name":"EpisodeSearch","status":"started"}]""",
            """[{"id":7,"name":"EpisodeSearch","Status":"started"}]""",
            """[{"id":7,"Id":8,"name":"EpisodeSearch","status":"started"}]""",
            """[{"id":7,"name":"EpisodeSearch","status":"started","status":"completed"}]""",
            """[{"id":7,"name":"EpisodeSearch","status":"started"},{"id":7,"name":"MoviesSearch","status":"completed"}]""",
            """[null]""",
            """[{"id":7,"name":"ManualImport","status":"started","body":{"name":"EpisodeSearch"}}]""",
            """[{"id":7,"name":"EpisodeSearch","status":"started","body":{"name":1}}]"""
        ];
        foreach (var app in Apps)
            foreach (var body in bodies)
                yield return [app, body];
    }

    public static IEnumerable<object[]> NonstandardCommandJson()
    {
        string[] bodies = [
            "[{'id':7,'name':'EpisodeSearch','status':'started'}]",
            """[{"id":7,"name":"EpisodeSearch","status":"started",}]""",
            """[{/* comment */"id":7,"name":"EpisodeSearch","status":"started"}]"""
        ];
        foreach (var app in Apps)
            foreach (var body in bodies)
                yield return [app, body];
    }

    [Theory]
    [MemberData(nameof(NonstandardCommandJson))]
    public async Task NonstandardJsonCommandInventoryCannotBecomeEvidence(string app, string body)
    {
        await using var server = new CommandServer(body);
        await FluentActions.Awaiting(() => ReadTypedAsync(app, server.Url)).Should().ThrowAsync<IOException>();
    }

    [Theory]
    [MemberData(nameof(InvalidCommands))]
    public async Task InvalidCommandInventoryCannotBecomeTypedEvidence(string app, string body)
    {
        await using var server = new CommandServer(body);
        await FluentActions.Awaiting(() => ReadTypedAsync(app, server.Url)).Should().ThrowAsync<IOException>();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task LargeHistoryFilteringKeepsMatchingRowsAndStillValidatesEveryOffScopeIdentity(string app)
    {
        var rows = Enumerable.Range(1, 2000).Select(id => new JObject
        {
            ["id"] = id,
            ["downloadId"] = id == 17 || id == 1700 ? "wanted" : "other",
            ["data"] = new JObject { ["fixture"] = new string('x', 100) }
        }).ToArray();
        string Body(IEnumerable<JObject> items) => new JArray(items).ToString(Newtonsoft.Json.Formatting.None);
        await using var server = new CommandServer(Body(rows));
        using var activity = (IArrActivityClient)Client(app, server.Url);
        using var import = (IArrImportClient)Client(app, server.Url);
        var retain = ArrEvidenceJson.HistoryForDownload("WANTED");
        (await activity.ReadActivityAsync("history/since?date=2026-01-01&eventType=3", default, retain)).Select(row => row["id"]!.Value<int>()).Should().Equal(17, 1700);
        ((JArray)await import.ReadImportAsync("history/since?date=2026-01-01&eventType=3", default, retain)).Select(row => row["id"]!.Value<int>()).Should().Equal(17, 1700);
        server.Body = Body(rows.Append(new JObject { ["id"] = 1, ["downloadId"] = "other" }));
        await FluentActions.Awaiting(() => activity.ReadActivityAsync("history/since?date=2026-01-01&eventType=3", default, retain)).Should().ThrowAsync<Newtonsoft.Json.JsonSerializationException>();
        await FluentActions.Awaiting(() => import.ReadImportAsync("history/since?date=2026-01-01&eventType=3", default, retain)).Should().ThrowAsync<Newtonsoft.Json.JsonSerializationException>();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task ActiveImportCommandReadDiscardsInactiveRowsButValidatesTheEntireInventory(string app)
    {
        var rows = Enumerable.Range(1, 2000).Select(id => new JObject
        {
            ["id"] = id,
            ["name"] = "ManualImport",
            ["status"] = id == 17 || id == 1700 ? "running" : "completed",
            ["body"] = new JObject { ["name"] = "ManualImport", ["downloadId"] = "fixture", ["extra"] = new string('x', 100) }
        }).ToArray();
        string Body(IEnumerable<JObject> items) => new JArray(items).ToString(Newtonsoft.Json.Formatting.None);
        await using var server = new CommandServer(Body(rows));
        using var import = (IArrImportClient)Client(app, server.Url);
        var active = (JArray)await import.ReadImportAsync("command", default, activeCommandsOnly: true);
        active.Select(row => row["id"]!.Value<int>()).Should().Equal(17, 1700);
        active.Should().OnlyContain(row => row["body"]!["downloadId"]!.Value<string>() == "fixture");
        ((JArray)await import.ReadImportAsync("command", default)).Should().HaveCount(2000);
        server.Body = Body(rows.Append(new JObject { ["id"] = 1, ["name"] = "ManualImport", ["status"] = "completed" }));
        await FluentActions.Awaiting(() => import.ReadImportAsync("command", default, activeCommandsOnly: true)).Should().ThrowAsync<IOException>();
        rows[^1]["status"] = "unknown";
        server.Body = Body(rows);
        await FluentActions.Awaiting(() => import.ReadImportAsync("command", default, activeCommandsOnly: true)).Should().ThrowAsync<IOException>();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task RawImportAndActivityReadersRejectUnnamedActiveCommands(string app)
    {
        await using var server = new CommandServer("""[{"id":7,"status":"started"}]""");
        using var activity = (IArrActivityClient)Client(app, server.Url);
        using var import = (IArrImportClient)Client(app, server.Url);
        await FluentActions.Awaiting(() => activity.ReadActivityAsync("command", default)).Should().ThrowAsync<IOException>();
        await FluentActions.Awaiting(() => import.ReadImportAsync("command", default)).Should().ThrowAsync<IOException>();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task TargetedCommandMustProveRequestedIdentity(string app)
    {
        await using var server = new CommandServer("""{"id":8,"name":"ManualImport","status":"completed"}""");
        using var import = (IArrImportClient)Client(app, server.Url);
        await FluentActions.Awaiting(() => import.ReadImportAsync("command/7", default)).Should().ThrowAsync<IOException>();
        server.Body = """{"id":7,"name":"ManualImport","status":"completed"}""";
        (await import.ReadImportAsync("command/7", default))["id"]!.Value<int>().Should().Be(7);
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task MalformedInventoryHoldsSearchCapacityUntilFreshValidObservation(string app)
    {
        await using var server = new CommandServer("""[{}]""");
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = new() { Type = app, URI = server.Url, APIKey = "fixture" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        await FluentActions.Awaiting(() => executor.GetActiveCommandCountAsync("Arr")).Should().ThrowAsync<IOException>();

        server.Body = """[{"id":1,"name":"EpisodeSearch","status":"started"},{"id":2,"name":"EpisodeSearch","status":"queued"},{"id":3,"name":"EpisodeSearch","status":"running"},{"id":4,"name":"EpisodeSearch","status":"completed"},{"id":5,"name":"EpisodeSearch","status":"failed"},{"id":6,"name":"EpisodeSearch","status":"aborted"},{"id":7,"name":"EpisodeSearch","status":"cancelled"},{"id":8,"name":"EpisodeSearch","status":"canceled"},{"id":9,"name":"EpisodeSearch","status":"orphaned"}]""";
        (await executor.GetActiveCommandCountAsync("Arr")).Should().Be(3);
        (await ReadTypedAsync(app, server.Url)).Should().HaveCount(9);
        server.Body = "[]";
        (await executor.GetActiveCommandCountAsync("Arr")).Should().Be(0);
        using var activity = (IArrActivityClient)Client(app, server.Url);
        using var import = (IArrImportClient)Client(app, server.Url);
        (await activity.ReadActivityAsync("command", default)).Should().BeEmpty();
        ((JArray)await import.ReadImportAsync("command", default)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task ImportSubmissionRequiresPositiveUnambiguousReceipt(string app)
    {
        await using var server = new CommandServer("""{"id":"7"}""");
        using var import = (IArrImportClient)Client(app, server.Url);
        foreach (var malformed in new[] { """{"id":"7"}""", """{"id":7,"id":8}""", """{"id":7,"Id":8}""", "{}" })
        {
            server.Body = malformed;
            await FluentActions.Awaiting(() => import.SubmitImportAsync(new JArray(), "Copy", default)).Should().ThrowAsync<IOException>();
        }
        server.Body = """{"id":7}""";
        (await import.SubmitImportAsync(new JArray(), "Copy", default)).Should().Be(7);
    }

    [Theory]
    [InlineData("lidarr-artist")]
    [InlineData("lidarr-album")]
    [InlineData("readarr-author")]
    [InlineData("readarr-book")]
    public async Task DirectOtherArrSearchRequiresVerifiedReceipt(string operation)
    {
        await using var server = new CommandServer("""{"id":7,"id":8}""");
        using var lidarr = new LidarrClient(server.Url, "fixture");
        using var readarr = new ReadarrClient(server.Url, "fixture");
        Task<bool> SendAsync() => operation switch
        {
            "lidarr-artist" => lidarr.SearchArtistAsync(1),
            "lidarr-album" => lidarr.SearchAlbumAsync([1]),
            "readarr-author" => readarr.SearchAuthorAsync(1),
            _ => readarr.SearchBookAsync([1])
        };
        await FluentActions.Awaiting(SendAsync).Should().ThrowAsync<IOException>();
        server.Body = """{"id":7}""";
        (await SendAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task LegacyRadarrManualImportCannotCorrelateAmbiguousReceipt()
    {
        await using var server = new CommandServer("""{"id":7,"id":8}""");
        using var client = new RadarrClient(server.Url, "fixture");
        await FluentActions.Awaiting(() => client.ImportMatchedFileAsync(new JObject(), default)).Should().ThrowAsync<IOException>();
        server.Body = """{"id":7}""";
        (await client.ImportMatchedFileAsync(new JObject(), default))!.Id.Should().Be(7);
    }

    private static object Client(string app, string url) => app switch
    {
        "radarr" => new RadarrClient(url, "fixture"),
        "sonarr" => new SonarrClient(url, "fixture"),
        "lidarr" => new LidarrClient(url, "fixture"),
        _ => new ReadarrClient(url, "fixture")
    };

    private static async Task<List<CommandStatus>> ReadTypedAsync(string app, string url)
    {
        var client = Client(app, url);
        using var disposable = (IDisposable)client;
        return client switch
        {
            RadarrClient radarr => await radarr.GetCommandsAsync(),
            SonarrClient sonarr => await sonarr.GetCommandsAsync(),
            LidarrClient lidarr => await lidarr.GetCommandsAsync(),
            ReadarrClient readarr => await readarr.GetCommandsAsync(),
            _ => throw new InvalidOperationException()
        };
    }

    private sealed class CommandServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        public string Url { get; }
        public string Body { get; set; }
        public CommandServer(string body)
        {
            Body = body;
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
                        var response = path == "/api" ? """{"current":"v3"}"""
                            : path.EndsWith("/system/status", StringComparison.Ordinal) ? """{"version":"4.0.0"}"""
                            : path.EndsWith("/command", StringComparison.Ordinal) || path.Contains("/command/", StringComparison.Ordinal) || path.EndsWith("/history/since", StringComparison.Ordinal) ? Body
                            : throw new InvalidOperationException("Unexpected fixture request");
                        ctx.Response.StatusCode = 200;
                        var bytes = Encoding.UTF8.GetBytes(response);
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

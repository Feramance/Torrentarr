using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using RestSharp;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Endpoints;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class WorkerHistoryTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ServiceProvider _services;
    private readonly ArrInstanceConfig _arr = new() { URI = "http://arr", Type = "radarr" };
    public WorkerHistoryTests()
    {
        _connection.Open();
        _services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(_connection)).BuildServiceProvider();
        using var db = Db();
        db.Database.EnsureCreated();
    }
    private TorrentarrDbContext Db() => new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(_connection).Options);
    private IDisposable Begin(string instance = "Radarr-one", string loop = "search") =>
        WorkerHistory.Begin(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, instance, loop, _arr);
    public void Dispose() { _services.Dispose(); _connection.Dispose(); }

    [Fact]
    public async Task WorkerHistoryRetriesRealSqliteContentionWithoutRepeatingTheArrRequest()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-worker-history-");
        try
        {
            var connectionString = $"Data Source={Path.Combine(directory.FullName, "state.db")};Pooling=False";
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options;
            using var lidarr = new TorrentarrDbContext(options);
            lidarr.Database.EnsureCreated();
            using var writer = lidarr.Database.BeginTransaction();
            lidarr.WorkerHistory.Add(new() { Instance = "Lidarr", Type = "search", Outcome = "submitted" });
            await lidarr.SaveChangesAsync();

            var contention = new ReleaseOnBusy(() => writer.Commit());
            using var services = new ServiceCollection()
                .AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connectionString).AddInterceptors(contention))
                .BuildServiceProvider();
            var log = new ActivityLogger<WorkerHistoryTests>();
            var calls = 0;
            using (WorkerHistory.Begin(services.GetRequiredService<IServiceScopeFactory>(), log, "Radarr", "search", _arr))
            {
                var response = await WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/command", Method.Post)
                    .AddJsonBody(new { name = "MoviesSearch", movieIds = new[] { 42 } }), () =>
                    {
                        calls++;
                        return Task.FromResult(new RestResponse
                        {
                            IsSuccessStatusCode = true,
                            StatusCode = HttpStatusCode.Accepted,
                            Content = """{"id":42}""",
                            ResponseStatus = ResponseStatus.Completed
                        });
                    });
                response.IsSuccessful.Should().BeTrue();
            }

            calls.Should().Be(1);
            contention.Errors.Should().Be(1);
            log.Messages.Should().ContainSingle(m => m.Contains("SQLite write recovered after contention")
                && m.Contains("operation=save worker history") && m.Contains("instance=Radarr")
                && m.Contains("attempts=2") && m.Contains("sqlite=5/"));
            using var verify = new TorrentarrDbContext(options);
            var rows = await verify.WorkerHistory.OrderBy(x => x.Id).ToListAsync();
            rows.Select(x => x.Instance).Should().Equal("Lidarr", "Radarr");
            rows[1].CommandId.Should().Be(42);
            rows[1].Outcome.Should().Be("submitted");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("{\"id\":\"42\"}")]
    [InlineData("{\"id\":42,\"id\":43}")]
    [InlineData("{\"id\":42,\"Id\":43}")]
    public async Task AmbiguousCommandResponseRemainsUnknownInWorkerHistory(string payload)
    {
        using (Begin())
            await WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/command", Method.Post)
                .AddJsonBody(new { name = "MoviesSearch", movieIds = new[] { 42 } }), () => Task.FromResult(new RestResponse
                {
                    IsSuccessStatusCode = true,
                    StatusCode = HttpStatusCode.Accepted,
                    Content = payload,
                    ResponseStatus = ResponseStatus.Completed
                }));
        await using var db = Db();
        var row = await db.WorkerHistory.SingleAsync();
        row.CommandId.Should().BeNull();
        row.Outcome.Should().Be("unknown");
    }

    [Theory]
    [InlineData(200, "accepted")]
    [InlineData(403, "failed")]
    [InlineData(404, "failed")]
    [InlineData(500, "unknown")]
    [InlineData(504, "unknown")]
    [InlineData(-1, "unknown")]
    public async Task NativeRecheckHistoryRecordsRequestAcknowledgementNotCompletedDiskCheck(int status, string outcome)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new Torrentarr.Infrastructure.ApiClients.QBittorrent.QBittorrentClient("127.0.0.1", port, "", "", instanceId: "seedbox");
        using var context = Begin(loop: "torrent");
        var pending = client.RecheckTorrentsAsync(["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"], deadline.Token);
        var request = await listener.GetContextAsync().WaitAsync(deadline.Token);
        request.Request.Url!.AbsolutePath.Should().Be("/api/v2/torrents/recheck");
        request.Request.HttpMethod.Should().Be("POST");
        if (status == -1)
        {
            request.Response.ContentLength64 = 100;
            await request.Response.OutputStream.WriteAsync(new byte[] { 1 }, deadline.Token);
            await request.Response.OutputStream.FlushAsync(deadline.Token);
            request.Response.Abort();
        }
        else
        {
            request.Response.StatusCode = status;
            request.Response.ContentLength64 = 0;
            request.Response.Close();
        }
        if (outcome == "unknown") await FluentActions.Awaiting(() => pending).Should().ThrowAsync<HttpRequestException>();
        else (await pending).Should().Be(status == 200);
        using var db = Db();
        var entry = await db.WorkerHistory.SingleAsync();
        entry.Type.Should().Be("recheck");
        entry.Outcome.Should().Be(outcome);
        entry.CompletedAt.Should().BeNull();
        entry.CommandId.Should().BeNull();
        entry.SubmittedAt.Should().BeNull();
        entry.ClientInstance.Should().Be("seedbox");
        entry.SubjectId.Should().Be("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var details = JObject.Parse(entry.Details);
        if (status > 0) details["httpStatus"]!.Value<int>().Should().Be(status);
        if (status == 200) details["failure"].Should().BeNull();
        else details["failure"].Should().NotBeNull();
    }

    [Fact]
    public async Task OldRecheckAcknowledgementsUseAcceptedOutcomeInFilteredHistoryWithoutRewritingHistory()
    {
        using var db = Db();
        var now = DateTimeOffset.UtcNow;
        db.WorkerHistory.AddRange(
            new WorkerHistoryEvent { Type = "recheck", Instance = "Radarr-one", Outcome = "completed", Timestamp = now.AddMinutes(-3), CompletedAt = now.AddMinutes(-3), Summary = "Old acknowledgement" },
            new WorkerHistoryEvent { Type = "recheck", Instance = "Radarr-one", Outcome = "accepted", Timestamp = now.AddMinutes(-2), Summary = "Current acknowledgement" },
            new WorkerHistoryEvent { Type = "recheck", Instance = "Radarr-one", Outcome = "unknown", Timestamp = now.AddMinutes(-1), Summary = "Lost reply" },
            new WorkerHistoryEvent { Type = "search", Instance = "Radarr-one", Outcome = "completed", Timestamp = now, CompletedAt = now, Summary = "Verified search" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var config = new TorrentarrConfig();
        var page = JsonSerializer.SerializeToElement(await WorkerHistoryEndpoints.ReadAsync(db, config, "Radarr-one", "recheck", null, 2, default));
        page.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("Outcome").GetString()).Should().Equal("unknown", "accepted");
        var older = JsonSerializer.SerializeToElement(await WorkerHistoryEndpoints.ReadAsync(db, config, "Radarr-one", "recheck", page.GetProperty("nextCursor").GetInt64(), 2, default));
        var old = older.GetProperty("entries").EnumerateArray().Should().ContainSingle().Subject;
        old.GetProperty("Outcome").GetString().Should().Be("accepted");
        old.GetProperty("CompletedAt").ValueKind.Should().Be(JsonValueKind.Null);
        older.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
        var search = JsonSerializer.SerializeToElement(await WorkerHistoryEndpoints.ReadAsync(db, config, "Radarr-one", "search", null, 2, default));
        search.GetProperty("entries")[0].GetProperty("Outcome").GetString().Should().Be("completed");
        search.GetProperty("entries")[0].GetProperty("CompletedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
        var persisted = await db.WorkerHistory.AsNoTracking().SingleAsync(e => e.Summary == "Old acknowledgement");
        persisted.Outcome.Should().Be("completed");
        persisted.CompletedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task RemovalHistoryIncludesOnlyTheExactFinalAuthorization(bool? registrationLoss)
    {
        using var context = Begin(loop: "torrent");
        using var subject = WorkerHistory.ForSubject("torrent", "trigger", "Triggering torrent");
        var target = new TorrentInfo { ClientInstanceId = "seedbox", Hash = "record" };
        var decision = registrationLoss.HasValue ? new RemovalDecision([]) { RegistrationLossRetirement = registrationLoss.Value } : null;
        Task<RestResponse> Remove(string client, string hash) => WorkerHistory.ExecuteAsync(
            new RestRequest("/api/v2/torrents/delete", Method.Post).AddParameter("hashes", hash).AddParameter("deleteFiles", "false"),
            () => Task.FromResult(new RestResponse { IsSuccessStatusCode = true, StatusCode = HttpStatusCode.OK, ResponseStatus = ResponseStatus.Completed }), client);

        using (WorkerHistory.ForRemoval(target, TorrentRemovalIntent.SeedingLimit, decision))
        {
            await Remove("seedbox", "RECORD");
            await Remove("other", "record");
            await Remove("seedbox", "record|another");
        }
        await Remove("seedbox", "record");

        using var db = Db();
        var rows = await db.WorkerHistory.OrderBy(e => e.Id).ToListAsync();
        rows.Should().HaveCount(4);
        rows.Should().OnlyContain(row => row.Outcome == "completed" && row.Type == "torrent-removal" && row.SubjectType == "torrent");
        rows.Select(row => row.SubjectId).Should().Equal("RECORD", "record", "record|another", "record");
        using var exact = JsonDocument.Parse(rows[0].Details);
        exact.RootElement.GetProperty("intent").GetString().Should().Be("SeedingLimit");
        exact.RootElement.GetProperty("deleteFiles").GetString().Should().Be("false");
        if (registrationLoss.HasValue)
            exact.RootElement.GetProperty("registrationLossRetirement").GetString().Should().Be(registrationLoss.Value ? "true" : "false");
        else exact.RootElement.TryGetProperty("registrationLossRetirement", out _).Should().BeFalse();
        foreach (var row in rows.Skip(1))
        {
            using var other = JsonDocument.Parse(row.Details);
            other.RootElement.TryGetProperty("intent", out _).Should().BeFalse();
            other.RootElement.TryGetProperty("registrationLossRetirement", out _).Should().BeFalse();
        }
    }

    [Fact]
    public async Task UnknownRemovalOutcomeKeepsTheNativeTargetAndAuthorization()
    {
        using var context = Begin(loop: "torrent");
        using var subject = WorkerHistory.ForSubject("torrent", "trigger", "Triggering torrent");
        using var authorization = WorkerHistory.ForRemoval(new TorrentInfo { ClientInstanceId = "seedbox", Hash = "record" },
            TorrentRemovalIntent.SeedingLimit, new RemovalDecision([]) { RegistrationLossRetirement = true });
        Func<Task> remove = () => WorkerHistory.ExecuteAsync(
            new RestRequest("/api/v2/torrents/delete", Method.Post).AddParameter("hashes", "record").AddParameter("deleteFiles", "false"),
            () => Task.FromException<RestResponse>(new HttpRequestException("Lost reply")), "seedbox");
        await remove.Should().ThrowAsync<HttpRequestException>();

        using var db = Db();
        var row = await db.WorkerHistory.SingleAsync();
        row.SubjectId.Should().Be("record");
        row.ClientInstance.Should().Be("seedbox");
        row.Outcome.Should().Be("unknown");
        using var details = JsonDocument.Parse(row.Details);
        details.RootElement.GetProperty("registrationLossRetirement").GetString().Should().Be("true");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, ResponseStatus.Completed, "unknown")]
    [InlineData(HttpStatusCode.Redirect, ResponseStatus.Completed, "unknown")]
    [InlineData(HttpStatusCode.RequestTimeout, ResponseStatus.Completed, "unknown")]
    [InlineData(HttpStatusCode.TooManyRequests, ResponseStatus.Completed, "unknown")]
    [InlineData(HttpStatusCode.Forbidden, ResponseStatus.Completed, "failed")]
    [InlineData(HttpStatusCode.Forbidden, ResponseStatus.Error, "failed")]
    [InlineData(HttpStatusCode.Forbidden, ResponseStatus.TimedOut, "unknown")]
    public async Task RemovalHistoryDistinguishesConfirmedRefusalFromUncertainDispatch(HttpStatusCode code, ResponseStatus status, string outcome)
    {
        using var context = Begin(loop: "torrent");
        using var authorization = WorkerHistory.ForRemoval(new TorrentInfo { ClientInstanceId = "seedbox", Hash = "record" },
            TorrentRemovalIntent.SeedingLimit, new RemovalDecision([]) { RegistrationLossRetirement = true });
        await WorkerHistory.ExecuteAsync(new RestRequest("/api/v2/torrents/delete", Method.Post)
            .AddParameter("hashes", "record"), () => Task.FromResult(new RestResponse { StatusCode = code, ResponseStatus = status }), "seedbox");
        using var db = Db();
        var entry = await db.WorkerHistory.SingleAsync();
        entry.Outcome.Should().Be(outcome);
        entry.ClientInstance.Should().Be("seedbox");
        entry.SubjectId.Should().Be("record");
        var details = JObject.Parse(entry.Details);
        details["registrationLossRetirement"]!.Value<string>().Should().Be("true");
        details["httpStatus"]!.Value<int>().Should().Be((int)code);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Forbidden, "failed")]
    [InlineData(true, HttpStatusCode.InternalServerError, "unknown")]
    public async Task HostRemovalHistoryKeepsNativeFailureOutcomeAndEndsWithTheRemoval(bool maintenance, HttpStatusCode code, string outcome)
    {
        var target = new TorrentInfo { ClientInstanceId = "one", Hash = "record" };
        Task<RestResponse> Remove() => WorkerHistory.ExecuteAsync(new RestRequest("/api/v2/torrents/delete", Method.Post)
            .AddParameter("hashes", target.Hash).AddParameter("deleteFiles", "false"),
            () => Task.FromResult(new RestResponse { StatusCode = code, ResponseStatus = ResponseStatus.Completed }), "one");
        using (WorkerHistory.BeginHostRemoval(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, maintenance))
        using (WorkerHistory.ForRemoval(target, TorrentRemovalIntent.SeedingLimit, new RemovalDecision([]) { RegistrationLossRetirement = true }))
            await Remove();
        WorkerHistory.IsRecording.Should().BeFalse();
        await Remove();
        using var db = Db();
        var row = await db.WorkerHistory.SingleAsync();
        row.Instance.Should().Be(maintenance ? "Maintenance" : "Torrentarr");
        row.Source.Should().Be("host");
        row.LogStream.Should().Be("all");
        row.ArrType.Should().BeNull();
        row.ClientInstance.Should().Be("one");
        row.SubjectId.Should().Be("record");
        row.Outcome.Should().Be(outcome);
        var details = JObject.Parse(row.Details);
        ((string?)details["intent"]).Should().Be(nameof(TorrentRemovalIntent.SeedingLimit));
        ((string?)details["registrationLossRetirement"]).Should().Be("true");
    }

    private sealed class ReleaseOnBusy(Action release) : DbCommandInterceptor
    {
        internal int Errors { get; private set; }

        public override Task CommandFailedAsync(System.Data.Common.DbCommand command, CommandErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is SqliteException { SqliteErrorCode: 5 }
                && command.CommandText.Contains("INSERT INTO \"torrentarr_worker_history\"", StringComparison.Ordinal)
                && Errors++ == 0) release();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task RecordingFollowsAsyncWorkerIdentityAndKeepsLoopsIndependent()
    {
        using (Begin())
        {
            using (WorkerHistory.Active("Searching movie"))
            {
                WorkerHistory.Describe("Radarr-one", "search", new("Running", DateTimeOffset.UtcNow), _arr).CurrentAction.Should().Be("Searching movie");
                using (Begin("Radarr-two", "torrent"))
                    await WorkerHistory.RecordAsync(new() { Type = "torrent-removal", Summary = "Removed torrent", Outcome = "completed", ClientInstance = "seedbox" });
                await WorkerHistory.RecordAsync(new() { Type = "search", Summary = "Searched movie", Outcome = "submitted" });
            }
            WorkerHistory.Describe("Radarr-one", "search", new("Sleeping", DateTimeOffset.UtcNow), _arr).CurrentAction.Should().BeNull();
        }
        using var db = Db();
        var rows = await db.WorkerHistory.OrderBy(e => e.Id).ToListAsync();
        rows.Select(e => e.Instance).Should().Equal("Radarr-two", "Radarr-one");
        rows.Select(e => e.Loop).Should().Equal("torrent", "search");
        var restored = WorkerHistory.RestoreLast(null, false, "Radarr-one", "search", await WorkerHistory.LastActionsAsync(db, new Dictionary<string, ArrInstanceConfig> { ["Radarr-one"] = _arr, ["Radarr-two"] = _arr }));
        restored!.LastAction.Should().Be("Searched movie");
        restored.CurrentAction.Should().BeNull();
    }

    [Theory]
    [InlineData(typeof(MoviesFilesModel), "movie")]
    [InlineData(typeof(SeriesFilesModel), "series")]
    [InlineData(typeof(EpisodeFilesModel), "episode")]
    [InlineData(typeof(ArtistFilesModel), "artist")]
    [InlineData(typeof(AlbumFilesModel), "album")]
    [InlineData(typeof(TrackFilesModel), "track")]
    [InlineData(typeof(AuthorFilesModel), "author")]
    [InlineData(typeof(BookFilesModel), "book")]
    public async Task CatalogRecordsCommittedAddsRealUpdatesAndDeletes(Type model, string subject)
    {
        using var context = Begin();
        using var observe = WorkerHistory.ObserveCatalog();
        using var db = Db();
        var entity = Activator.CreateInstance(model)!;
        model.GetProperty("ArrInstance")!.SetValue(entity, "Radarr-one");
        model.GetProperty("ArrId")!.SetValue(entity, 42);
        model.GetProperty("Title")?.SetValue(entity, "Original title");
        db.Add(entity);
        await db.SaveChangesWithRetryAsync();
        await db.SaveChangesWithRetryAsync(); // An unchanged sync creates no event.
        if (model.GetProperty("Searched") is { } searched)
        {
            searched.SetValue(entity, true);
            await db.SaveChangesWithRetryAsync(); // Internal search bookkeeping is not a catalog update.
        }
        model.GetProperty("Title")!.SetValue(entity, "Changed title");
        await db.SaveChangesWithRetryAsync();
        db.Remove(entity);
        await db.SaveChangesWithRetryAsync();
        var events = await db.WorkerHistory.OrderBy(e => e.Id).ToListAsync();
        events.Select(e => e.Type).Should().Equal("add", "update", "delete");
        events.Should().OnlyContain(e => e.Source == "observed" && e.SubjectType == subject && e.SubjectId == "42");
        events[1].Details.Should().Contain("Original title").And.Contain("Changed title");
    }

    [Fact]
    public async Task FailedCatalogSaveDoesNotPublishAnEvent()
    {
        using var context = Begin();
        using var observe = WorkerHistory.ObserveCatalog();
        using var db = Db();
        db.Movies.Add(new() { ArrId = 42, ArrInstance = "Radarr-one", Title = null! });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesWithRetryAsync(maxAttempts: 1));
        (await db.WorkerHistory.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RequestsRecordOnceAndNeverPersistCredentialsOrTrackerUrls()
    {
        using var context = Begin();
        var request = new RestRequest("/api/v3/command", Method.Post).AddJsonBody(new { name = "MoviesSearch", movieIds = new[] { 42 }, apiKey = "secret" });
        var response = new RestResponse { IsSuccessStatusCode = true, StatusCode = HttpStatusCode.Accepted, ResponseStatus = ResponseStatus.Completed, Content = "{\"id\":9}" };
        await WorkerHistory.ExecuteAsync(request, () => Task.FromResult(response));
        var tracker = new RestRequest("/api/v2/torrents/addTrackers", Method.Post).AddParameter("hash", "abc").AddParameter("urls", "https://private/secret");
        await WorkerHistory.ExecuteAsync(tracker, () => Task.FromResult(response), "seedbox");
        using var db = Db();
        var rows = await db.WorkerHistory.OrderBy(e => e.Id).ToListAsync();
        rows.Should().HaveCount(2);
        rows[0].Outcome.Should().Be("submitted");
        rows[0].CommandId.Should().Be(9);
        rows[0].Details.Should().Contain("42").And.NotContain("secret");
        rows[1].Details.Should().NotContain("private").And.NotContain("secret");
        rows[1].ClientInstance.Should().Be("seedbox");
    }

    [Fact]
    public async Task TransportFailureAndMissingReceiptRemainUnknownAndHistoryFailureDoesNotRetryMutation()
    {
        using var context = Begin();
        var request = new RestRequest("/api/v3/command", Method.Post).AddJsonBody(new { name = "MoviesSearch" });
        await Assert.ThrowsAsync<IOException>(() => WorkerHistory.ExecuteAsync(request, () => throw new IOException("private")));
        var accepted = new RestResponse { IsSuccessStatusCode = true, StatusCode = HttpStatusCode.Accepted, ResponseStatus = ResponseStatus.Completed, Content = "{}" };
        await WorkerHistory.ExecuteAsync(request, () => Task.FromResult(accepted));
        using var db = Db();
        (await db.WorkerHistory.ToListAsync()).Should().OnlyContain(e => e.Outcome == "unknown");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE torrentarr_worker_history");
        var calls = 0;
        await WorkerHistory.ExecuteAsync(request, () => { calls++; return Task.FromResult(accepted); });
        calls.Should().Be(1);
    }

    [Fact]
    public async Task FailedMutationHistoryRetainsCauseAndRetryEvidenceWithoutResponseSecrets()
    {
        using var context = Begin();
        using var observation = FailureObservation.Begin();
        var request = new RestRequest("/api/v3/command", Method.Post).AddJsonBody(new { name = "MoviesSearch" });
        await WorkerHistory.ExecuteAsync(request, () => Task.FromResult(new RestResponse
        {
            StatusCode = HttpStatusCode.TooManyRequests,
            ResponseStatus = ResponseStatus.Completed,
            Headers = [new HeaderParameter("Retry-After", "120")],
            Content = "token=secret"
        }));
        using var db = Db();
        var entry = await db.WorkerHistory.SingleAsync();
        entry.Outcome.Should().Be("failed");
        var details = JObject.Parse(entry.Details);
        details["failure"]!["Cause"]!.Value<string>().Should().Be("rate-limit");
        details["failure"]!["RetryAt"].Should().NotBeNull();
        entry.Details.Should().NotContain("secret");
        observation.Failure!.Cause.Should().Be("rate-limit");
    }

    [Fact]
    public async Task RevisionCancelledReadDoesNotRecordDependencyFailure()
    {
        using var observation = FailureObservation.Begin();
        using var cycle = new CancellationTokenSource();
        using var dispatch = ConfigMutationGuard.PreserveDispatchedActions(cycle.Token, default);
        await WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/queue", Method.Get), () =>
        {
            cycle.Cancel();
            return Task.FromResult(new RestResponse { ResponseStatus = ResponseStatus.Aborted });
        }, ct: cycle.Token);
        observation.Failure.Should().BeNull();
    }

    [Fact]
    public async Task WorkerHistoryFromReplacedArrTypeCannotCompleteAgainstCurrentCommand()
    {
        var old = new ArrInstanceConfig { URI = _arr.URI, Type = "sonarr" };
        var now = DateTimeOffset.UtcNow;
        using (WorkerHistory.Begin(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, "worker", "search", old))
            await WorkerHistory.RecordAsync(new() { Type = "search", CommandId = 42, Summary = "Former source", Outcome = "submitted", SubmittedAt = now.ToUnixTimeSeconds() });
        using (WorkerHistory.Begin(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, "worker", "search", _arr))
            await WorkerHistory.RecordAsync(new() { Type = "search", CommandId = 42, Summary = "Current source", Outcome = "submitted", SubmittedAt = now.ToUnixTimeSeconds() });
        await using var db = Db();
        var server = ArrActivityTracking.ServerKey(_arr);
        db.WorkerHistory.Add(new() { Instance = "worker", Type = "search", CommandId = 42, Summary = "Unknown legacy source", Outcome = "submitted", Server = server, Timestamp = now });
        await db.SaveChangesAsync();
        var records = await db.WorkerHistory.OrderBy(r => r.Id).ToListAsync();
        var commands = new JArray(new JObject
        {
            ["id"] = 42,
            ["name"] = "MoviesSearch",
            ["status"] = "completed",
            ["result"] = "successful",
            ["queued"] = now.ToString("O")
        });
        ArrActivityCollector.ReconcileHistory(records, [], commands, server, _arr.Type, now);
        records[0].Outcome.Should().Be("unknown");
        records[1].Outcome.Should().Be("completed");
        records[2].Outcome.Should().Be("unknown");
    }

    [Fact]
    public async Task ProcessCardDoesNotRestoreActionFromReplacedEndpoint()
    {
        using (Begin("worker", "search"))
            await WorkerHistory.RecordAsync(new() { Type = "search", Summary = "Former endpoint", Outcome = "completed" });
        await using var db = Db();
        var replacement = new ArrInstanceConfig { Type = _arr.Type, URI = "http://replacement" };
        var actions = await WorkerHistory.LastActionsAsync(db, new Dictionary<string, ArrInstanceConfig> { ["worker"] = replacement });
        actions.Should().BeEmpty("the configured endpoint has been replaced");
        WorkerHistory.Describe("worker", "search", new("Running", DateTimeOffset.UtcNow), replacement).LastAction.Should().BeNull();
        WorkerHistory.Describe("worker", "search", new("Running", DateTimeOffset.UtcNow), _arr).LastAction.Should().Be("Former endpoint");
    }

    [Fact]
    public void ReconciliationRequiresCompletionEvidenceAndKeepsImportSubmissionPending()
    {
        var now = DateTimeOffset.UtcNow;
        var server = ArrActivityTracking.ServerKey(_arr);
        var search = new WorkerHistoryEvent { CommandId = 1, Type = "search", Outcome = "submitted", Server = server, ArrType = _arr.Type, Timestamp = now, SubmittedAt = now.ToUnixTimeSeconds() };
        var import = new WorkerHistoryEvent
        {
            CommandId = 2,
            Type = "import",
            Outcome = "submitted",
            Server = server,
            ArrType = _arr.Type,
            Timestamp = now,
            SubmittedAt = now.ToUnixTimeSeconds(),
            SubmissionId = "import-one",
            SubjectType = "torrent",
            SubjectId = "HASH",
            ClientInstance = "client",
            TorrentAddedOn = now.AddHours(-1).ToUnixTimeSeconds()
        };
        var commands = new JArray(new JObject { ["id"] = 1, ["name"] = "MoviesSearch", ["status"] = "completed", ["result"] = "successful", ["queued"] = now.ToString("O") },
            new JObject { ["id"] = 2, ["status"] = "completed", ["result"] = "successful" });
        ArrActivityCollector.ReconcileHistory([search, import], [], commands, server, _arr.Type, now);
        search.Outcome.Should().Be("completed");
        import.Outcome.Should().Be("submitted");
        ArrActivityCollector.ReconcileHistory([import], [new() { CommandId = 2, Server = server, Type = _arr.Type, Kind = "import", SubmittedAt = now.ToUnixTimeSeconds(), Outcome = "completed",
            SubmissionId = "import-one", DownloadId = "HASH", ClientInstance = "client", TorrentAddedOn = import.TorrentAddedOn }], commands, server, _arr.Type, now);
        import.Outcome.Should().Be("completed");
    }

    [Theory]
    [InlineData(false, "search", "MoviesSearch")]
    [InlineData(true, "search", "MoviesSearch")]
    [InlineData(false, "command", "RssSync")]
    [InlineData(true, "command", "RssSync")]
    public void HistoryOnlyReusedCommandCannotSettleTwoDistinctSubmissions(bool differentQueued, string kind, string name)
    {
        var now = DateTimeOffset.UtcNow;
        var server = ArrActivityTracking.ServerKey(_arr);
        var firstAt = now.AddMinutes(-5).ToUnixTimeSeconds();
        var secondAt = differentQueued ? firstAt + 10 : firstAt;
        WorkerHistoryEvent Entry(string id, long at) => new()
        {
            Instance = "worker",
            Server = server,
            ArrType = _arr.Type,
            Type = kind,
            Outcome = "submitted",
            CommandId = 42,
            SubmissionId = id,
            SubmittedAt = at,
            NativeQueuedAt = at,
            CommandName = name,
            Timestamp = now
        };
        var first = Entry("first", firstAt);
        var second = Entry("second", secondAt);
        var command = new JObject
        {
            ["id"] = 42,
            ["name"] = name,
            ["status"] = "completed",
            ["result"] = "successful",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(secondAt).ToString("O")
        };
        ArrActivityCollector.ReconcileHistory([first, second], [], new JArray(command), server, _arr.Type, now);
        first.Outcome.Should().Be("submitted");
        second.Outcome.Should().Be(differentQueued ? "completed" : "submitted");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacySameSecondHistoryPeersCannotBorrowOneNativeOrPersistedTerminalProof(bool terminalActivity)
    {
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-4).ToUnixTimeSeconds();
        var server = ArrActivityTracking.ServerKey(_arr);
        WorkerHistoryEvent Entry(int id) => new()
        {
            Id = id,
            Instance = "worker",
            Server = server,
            ArrType = "radarr",
            Type = "search",
            Outcome = "submitted",
            CommandId = 42,
            SubmittedAt = at,
            Timestamp = now
        };
        var first = Entry(10); var second = Entry(11);
        var native = new JObject
        {
            ["id"] = 42,
            ["name"] = "MoviesSearch",
            ["status"] = "completed",
            ["result"] = "successful",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(at).ToString("O")
        };
        List<ArrActivityOperation> operations = terminalActivity ? [new() { Instance = "worker", Server = server, Type = "radarr",
            Kind = "search", CommandId = 42, SubmissionId = "legacy:42", SubmittedAt = at, ConfirmedAt = at + 1, Outcome = "completed" }] : [];
        ArrActivityCollector.ReconcileHistory([first, second], operations, new JArray(native), server, "radarr", now);
        first.Outcome.Should().Be("submitted"); second.Outcome.Should().Be("submitted");
    }

    [Theory]
    [InlineData("search", null, "MoviesSearch", true, true)]
    [InlineData("search", null, "RssSync", true, false)]
    [InlineData("search", null, "ManualImport", true, false)]
    [InlineData("command", null, "RssSync", true, false)]
    [InlineData("command", "RssSync", "RssSync", true, true)]
    [InlineData("command", "RssSync", "RefreshMovie", true, false)]
    [InlineData("command", "RssSync", "RssSync", false, false)]
    [InlineData("command", null, null, true, false)]
    [InlineData("search", null, "", true, false)]
    [InlineData("import", null, null, true, false)]
    public void LegacyHistoryOnlyRequiresPositiveSubmissionTimeAndCompatibleCommand(string kind, string? recordedName, string? nativeName, bool timed, bool completed)
    {
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-4).ToUnixTimeSeconds();
        var server = ArrActivityTracking.ServerKey(_arr);
        var entry = new WorkerHistoryEvent
        {
            Id = 1,
            Instance = "worker",
            Server = server,
            ArrType = "radarr",
            Type = kind,
            CommandName = recordedName,
            Outcome = "submitted",
            CommandId = 42,
            SubmittedAt = timed ? at : null,
            Timestamp = now
        };
        var native = new JObject
        {
            ["id"] = 42,
            ["name"] = nativeName,
            ["status"] = "completed",
            ["result"] = "successful",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(at).ToString("O")
        };
        ArrActivityCollector.ReconcileHistory([entry], [], new JArray(native), server, "radarr", now);
        entry.Outcome.Should().Be(completed ? "completed" : "submitted");
    }

    [Theory]
    [InlineData("legacy", "name")]
    [InlineData("legacy", "queued")]
    [InlineData("modern", "name")]
    [InlineData("modern", "queued")]
    public void ExplicitConflictingHistoryCannotBorrowPersistedTerminalOperation(string identity, string conflict)
    {
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-4).ToUnixTimeSeconds();
        var server = ArrActivityTracking.ServerKey(_arr);
        var entry = new WorkerHistoryEvent
        {
            Id = 1,
            Instance = "worker",
            Server = server,
            ArrType = "sonarr",
            Type = "search",
            CommandId = 42,
            SubmissionId = identity == "legacy" ? null : "modern",
            SubmittedAt = at,
            CommandName = "SeriesSearch",
            NativeQueuedAt = at,
            Timestamp = now,
            Outcome = "submitted"
        };
        var operation = new ArrActivityOperation
        {
            Instance = "worker",
            Server = server,
            Type = "sonarr",
            Kind = "search",
            CommandId = 42,
            SubmissionId = identity == "legacy" ? "legacy:42" : "modern",
            SubmittedAt = at,
            CommandName = conflict == "name" ? "EpisodeSearch" : "SeriesSearch",
            NativeQueuedAt = conflict == "queued" ? at + 3 : at,
            Outcome = "completed",
            ConfirmedAt = at + 5
        };
        var native = new JObject
        {
            ["id"] = 42,
            ["name"] = operation.CommandName,
            ["status"] = "completed",
            ["result"] = "successful",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(operation.NativeQueuedAt!.Value).ToString("O")
        };
        ArrActivityCollector.ReconcileHistory([entry], [operation], new JArray(native), server, "sonarr", now);
        entry.Outcome.Should().Be("submitted");
    }

    [Theory]
    [InlineData("2026-12-30", false)]
    [InlineData("2026-12-30T00:00:00", false)]
    [InlineData("12/30/2026 00:00:00 UTC", false)]
    [InlineData("2026-12-30T00:00:00Z", true)]
    [InlineData("2026-12-30T01:00:00+01:00", true)]
    public void NativeQueuedEvidenceRequiresExplicitIsoZoneInReceiptAndHistory(string queued, bool valid)
    {
        var at = DateTimeOffset.Parse("2026-12-30T00:00:00Z").ToUnixTimeSeconds();
        var now = DateTimeOffset.FromUnixTimeSeconds(at + 180);
        var native = new JObject { ["id"] = 42, ["name"] = "MoviesSearch", ["status"] = "completed", ["result"] = "successful", ["queued"] = queued };
        ArrCommandReceipt.ReadQueuedAt(native.ToString()).Should().Be(valid ? at : null);
        var entry = new WorkerHistoryEvent
        {
            Id = 1,
            Instance = "worker",
            Server = ArrActivityTracking.ServerKey(_arr),
            ArrType = "radarr",
            Type = "search",
            Outcome = "submitted",
            CommandId = 42,
            SubmissionId = "modern",
            SubmittedAt = at,
            NativeQueuedAt = at,
            CommandName = "MoviesSearch",
            Timestamp = now
        };
        ArrActivityCollector.ReconcileHistory([entry], [], new JArray(native), entry.Server, "radarr", now);
        entry.Outcome.Should().Be(valid ? "completed" : "submitted");
    }

    [Fact]
    public async Task LegacyAcceptedDecisionOnlyFencesModernReusedCommandEvenWithoutActivityOrHistory()
    {
        using var db = Db();
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-4).ToUnixTimeSeconds();
        var server = ArrActivityTracking.ServerKey(_arr);
        var prior = new SearchDecisionHistory.Decision(new(55, "Movie", null, null, null, null, "Missing", "MoviesSearch"),
            "submitted", 42, at, server, "legacy-cycle", [55]);
        db.SearchDecisions.Add(new() { Instance = "worker", Key = "submitted:legacy-cycle", Data = JsonSerializer.Serialize(prior), ObservedAt = at });
        var current = new ArrActivityOperation
        {
            Instance = "worker",
            Server = server,
            Type = "radarr",
            Kind = "search",
            CommandId = 42,
            SubmissionId = "new",
            SubmittedAt = at,
            CommandName = "MoviesSearch"
        };
        db.ArrActivityOperations.Add(current);
        await db.SaveChangesAsync();
        var native = new JObject { ["id"] = 42, ["name"] = "MoviesSearch", ["status"] = "completed", ["result"] = "successful" };
        await ArrActivityCollector.ReconcileAsync(db, [current], new JArray(native), [], now, settings: _arr);
        current.Outcome.Should().Be("pending"); current.ReusedCommandId.Should().BeTrue();
        native["queued"] = DateTimeOffset.FromUnixTimeSeconds(at).ToString("O");
        await ArrActivityCollector.ReconcileAsync(db, [current], new JArray(native), [], now, settings: _arr);
        current.Outcome.Should().Be("pending");
    }

    [Fact]
    public async Task LegacyImportPlanGroupsOneCommandBatchButRetainsIndependentReceiptsAsCompetingWitnesses()
    {
        using var db = Db();
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-4).ToUnixTimeSeconds();
        var server = ArrActivityTracking.ServerKey(_arr);
        var binding = new string('A', 64);
        ImportPlanReceipt Plan(string hash, string client) => new()
        {
            Instance = "worker",
            Server = server,
            Type = "radarr",
            Hash = hash,
            Client = client,
            ClientEndpointBinding = binding,
            AddedOn = at - 100,
            Files = [new() { CommandId = 42, SubmittedAt = at, Path = "one" },
                new() { CommandId = 42, SubmittedAt = at, Path = "two" }]
        };
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", "hash", "import-plan"), Plan("hash", "client"));
        await db.SaveChangesAsync();
        var known = await ArrActivityCollector.ReadKnownIncarnationsAsync(db, [42], ["worker"], _arr, default);
        known.Should().ContainSingle();
        var existing = new ArrActivityOperation
        {
            Instance = "worker",
            Server = server,
            Type = "radarr",
            Kind = "import",
            CommandId = 42,
            SubmittedAt = at + 30,
            SubmissionId = "legacy:42",
            DownloadId = "HASH",
            ClientInstance = "client"
        };
        ArrCommandIncarnation.NormalizeKnown(known.Append(existing)).Should().HaveCount(2, "unbound legacy activity cannot prove the same torrent incarnation");
        existing.TorrentAddedOn = at - 100;
        existing.ClientEndpointBinding = binding;
        ArrCommandIncarnation.NormalizeKnown(known.Append(existing)).Should().ContainSingle();
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", "other", "import-plan"), Plan("other", "client"));
        await db.SaveChangesAsync();
        known = await ArrActivityCollector.ReadKnownIncarnationsAsync(db, [42], ["worker"], _arr, default);
        known.Should().HaveCount(2);
        var peers = ArrCommandIncarnation.NormalizeKnown(known.Append(existing)).ToArray();
        peers.Should().HaveCount(2, "the scoped plan matches the legacy activity, but a different payload remains an independent witness");
        peers.Should().Contain(row => row.DownloadId == "other");
        var native = new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "completed", ["queued"] = DateTimeOffset.FromUnixTimeSeconds(at).ToString("O") };
        ArrCommandIncarnation.CanObserve(existing, native, peers).Should().BeFalse();
    }

    [Theory]
    [InlineData("radarr", "MoviesSearch", true, false)]
    [InlineData("radarr", "MoviesSearch", false, false)]
    [InlineData("lidarr", "AlbumSearch", false, false)]
    [InlineData("readarr", "BookSearch", true, false)]
    [InlineData("radarr", "MoviesSearch", false, true)]
    [InlineData("lidarr", "AlbumSearch", true, true)]
    public async Task LegacyAcceptedClaimAlreadyFencesNativeIdBeforeWorkerRecovery(string type, string name, bool timed, bool alias)
    {
        using var db = Db();
        var arr = new ArrInstanceConfig { Type = type, URI = "http://fixture" };
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-4).ToUnixTimeSeconds();
        var server = ArrActivityTracking.ServerKey(arr);
        var existing = new ArrActivityOperation
        {
            Instance = "worker",
            Server = server,
            Type = type,
            Kind = "search",
            CommandId = 42,
            SubmissionId = "legacy:42",
            SubmittedAt = at
        };
        db.ArrActivityOperations.Add(existing);
        var marker = Guid.NewGuid();
        var owner = alias ? "alias" : "worker";
        long? submittedAt = timed ? at : null;
        if (type == "radarr")
        {
            var key = MaintenancePersistence.Key(owner, $"V2-{OtherArrSearchReceipt.EndpointHash(arr)}:7", "radarr-search");
            MaintenancePersistence.Write(db, key, new { Marker = $"Torrentarr/{marker:N}", AcceptedId = 42, SubmittedAt = submittedAt });
        }
        else
        {
            var key = $"{OtherArrSearchReceipt.Prefix}{OtherArrSearchReceipt.EndpointHash(arr)}|{name}|7";
            MaintenancePersistence.Write(db, key, new OtherArrSearchReceipt.Hold(marker, owner, name, 7, 42, submittedAt));
        }
        await db.SaveChangesAsync();
        var native = new JObject
        {
            ["id"] = 42,
            ["name"] = name,
            ["status"] = "completed",
            ["result"] = "successful",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(at).ToString("O")
        };
        var peers = new Dictionary<string, ArrInstanceConfig> { ["worker"] = arr };
        if (alias) peers["alias"] = new ArrInstanceConfig { Type = type, URI = "http://FIXTURE:80", Category = "other" };
        var known = await ArrActivityCollector.ReadKnownIncarnationsAsync(db, [42], ["worker"], arr, default, peers: peers.ToArray());
        known.Should().ContainSingle(row => row.Instance == owner && row.SubmissionId != existing.SubmissionId);
        known.Should().Contain(row => row.Instance == existing.Instance && row.SubmissionId == existing.SubmissionId);
        await ArrActivityCollector.ReconcileAsync(db, [existing], new JArray(native), [], now, settings: arr, knownIncarnations: known, peers: peers.ToArray());
        existing.Outcome.Should().Be("pending"); existing.ReusedCommandId.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HistoryNativeProofCannotBypassContradictoryDurableSubmission(bool flaggedConflict)
    {
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-5).ToUnixTimeSeconds();
        var server = ArrActivityTracking.ServerKey(_arr);
        var entry = new WorkerHistoryEvent
        {
            Instance = "worker",
            Server = server,
            ArrType = _arr.Type,
            Type = "search",
            Outcome = "submitted",
            CommandId = 42,
            SubmissionId = "same",
            SubmittedAt = at,
            NativeQueuedAt = at,
            CommandName = "MoviesSearch",
            Timestamp = now
        };
        var conflict = new ArrActivityOperation
        {
            Instance = "worker",
            Server = server,
            Type = _arr.Type,
            Kind = "search",
            CommandId = 42,
            SubmissionId = "same",
            IdentityConflict = flaggedConflict,
            SubmittedAt = flaggedConflict ? at : at + 10,
            NativeQueuedAt = at,
            CommandName = "MoviesSearch"
        };
        var command = new JObject
        {
            ["id"] = 42,
            ["name"] = "MoviesSearch",
            ["status"] = "completed",
            ["result"] = "successful",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(at).ToString("O")
        };
        ArrActivityCollector.ReconcileHistory([entry], [conflict], new JArray(command), server, _arr.Type, now);
        entry.Outcome.Should().Be("submitted");
    }

    [Fact]
    public void ReusedCommandIdWithDifferentSubmissionCannotCompleteOlderHistory()
    {
        var now = DateTimeOffset.UtcNow;
        var server = ArrActivityTracking.ServerKey(_arr);
        var entry = new WorkerHistoryEvent
        {
            CommandId = 42,
            Type = "search",
            Outcome = "submitted",
            Server = server,
            ArrType = _arr.Type,
            Timestamp = now.AddHours(-2),
            SubmittedAt = now.AddHours(-2).ToUnixTimeSeconds()
        };
        var operation = new ArrActivityOperation
        {
            CommandId = 42,
            Server = server,
            Type = _arr.Type,
            SubmittedAt = now.ToUnixTimeSeconds(),
            Outcome = "completed"
        };
        var command = new JObject { ["id"] = 42, ["status"] = "completed", ["result"] = "successful", ["queued"] = now.ToString("O") };
        ArrActivityCollector.ReconcileHistory([entry], [operation], new JArray(command), server, _arr.Type, now);
        entry.Outcome.Should().Be("submitted");
        ArrActivityCollector.ReconcileHistory([entry], [], new JArray(command), server, _arr.Type, now);
        entry.Outcome.Should().Be("submitted");
    }

    [Fact]
    public void ImportHistoryRetainsFailureReasonsAndDoesNotTurnPartialImportsIntoSuccess()
    {
        var now = DateTimeOffset.UtcNow;
        var submitted = now.AddSeconds(-5).ToUnixTimeSeconds();
        var added = now.AddHours(-1).ToUnixTimeSeconds();
        var entry = new WorkerHistoryEvent
        {
            Instance = "worker",
            Type = "import",
            Outcome = "submitted",
            Server = "server",
            ArrType = _arr.Type,
            Timestamp = now,
            CommandId = 42,
            SubmittedAt = submitted,
            SubmissionId = "new-import",
            SubjectType = "torrent",
            SubjectId = "HASH",
            ClientInstance = "client",
            TorrentAddedOn = added,
            CommandName = "ManualImport",
            NativeQueuedAt = submitted
        };
        var command = new JObject
        {
            ["id"] = 42,
            ["name"] = "ManualImport",
            ["status"] = "failed",
            ["message"] = "Permission denied",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(submitted).ToString("O")
        };
        var file = new ImportPlanFile { CommandId = 42, State = "pending", SubmissionId = "new-import", SubmittedAt = submitted };
        var plan = new ImportPlanReceipt
        {
            State = "pending",
            Instance = "worker",
            Server = "server",
            Type = _arr.Type,
            Hash = "HASH",
            Client = "client",
            AddedOn = added,
            Files = [file]
        };
        var old = new ImportPlanReceipt
        {
            State = "confirmed",
            Instance = "worker",
            Server = "server",
            Type = _arr.Type,
            Hash = "HASH",
            Client = "client",
            AddedOn = added - 100,
            Files = [new() { CommandId = 42,
                SubmissionId = "old-import", SubmittedAt = submitted - 100, State = "confirmed" }]
        };
        ArrActivityCollector.ReconcileHistory([entry], [], new JArray(command), "server", _arr.Type, now, [old, plan]);
        entry.Outcome.Should().Be("submitted");
        JObject.Parse(entry.Details)["failureReason"]!.Value<string>().Should().Be("Permission denied");
        file.State = "confirmed";
        plan.State = "partial";
        ArrActivityCollector.ReconcileHistory([entry], [], new JArray(command), "server", _arr.Type, now, [old, plan]);
        entry.Outcome.Should().Be("partial");
        entry.CompletedAt.Should().Be(now);
        entry.Outcome = "submitted";
        entry.CompletedAt = null;
        plan.State = "confirmed";
        var unrelated = new ArrActivityOperation
        {
            CommandId = 42,
            SubmissionId = "old-import",
            Instance = "worker",
            Server = "server",
            Type = _arr.Type,
            Kind = "import",
            SubmittedAt = submitted - 100,
            Outcome = "completed"
        };
        // The exact durable file receipt is positive proof even when optional activity recording failed.
        ArrActivityCollector.ReconcileHistory([entry], [unrelated], [], "server", _arr.Type, now, [old, plan]);
        entry.Outcome.Should().Be("completed");
    }

    [Fact]
    public void ConfirmedRescueReconcilesOnlyExactSubmissionWithoutNativeCommand()
    {
        var now = DateTimeOffset.UtcNow;
        var submitted = now.AddMinutes(-5).ToUnixTimeSeconds();
        var entry = new WorkerHistoryEvent
        {
            Instance = "worker",
            Type = "import",
            Outcome = "submitted",
            Server = "server",
            ArrType = "radarr",
            Timestamp = now,
            CommandId = 42,
            SubmittedAt = submitted,
            SubmissionId = "rescue",
            SubjectType = "torrent",
            SubjectId = "HASH",
            ClientInstance = "client",
            TorrentAddedOn = submitted - 100,
            ClientEndpointBinding = "binding"
        };
        var receipt = new ImportRescueReceipt
        {
            Instance = "worker",
            Stage = "confirmed",
            Server = "server",
            SubmissionId = "rescue",
            CommandId = 43,
            SubmittedAt = submitted,
            AddedOn = submitted - 100,
            ClientEndpointBinding = "binding"
        };
        var receipts = new Dictionary<string, ImportRescueReceipt> { [MaintenancePersistence.Key("client", "HASH", "import-rescue")] = receipt };
        ArrActivityCollector.ReconcileHistory([entry], [], [], "server", "radarr", now, rescueReceipts: receipts);
        entry.Outcome.Should().Be("submitted");
        receipt.CommandId = 42;
        ArrActivityCollector.ReconcileHistory([entry], [], [], "server", "radarr", now, rescueReceipts: receipts);
        entry.Outcome.Should().Be("completed");
        entry.CompletedAt.Should().Be(now);
    }

    [Fact]
    public async Task UpgradeAddsHistoryTableWithoutChangingExistingCatalog()
    {
        using var db = Db();
        db.Movies.Add(new() { ArrId = 42, Title = "Existing movie", ArrInstance = "Radarr-one" });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE torrentarr_worker_history");
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        using (Begin()) await WorkerHistory.RecordAsync(new() { Type = "search", Summary = "After upgrade" });
        (await db.Movies.SingleAsync()).Title.Should().Be("Existing movie");
        (await db.WorkerHistory.SingleAsync()).Summary.Should().Be("After upgrade");
    }

    [Fact]
    public async Task FilteringPaginationRetentionAndRepeatedMigrationPreserveHistory()
    {
        using var context = Begin();
        await WorkerHistory.RecordAsync(new() { Type = "search", Summary = "First" });
        await WorkerHistory.RecordAsync(new() { Type = "import", Summary = "Second" });
        using (Begin("Removed-worker")) await WorkerHistory.RecordAsync(new() { Type = "search", Summary = "Third" });
        using var db = Db();
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var config = new TorrentarrConfig();
        config.ArrInstances["Configured-worker"] = _arr;
        var page = JsonSerializer.SerializeToElement(await WorkerHistoryEndpoints.ReadAsync(db, config, null, "search", null, 1, default));
        page.GetProperty("entries")[0].GetProperty("Summary").GetString().Should().Be("Third");
        page.GetProperty("workers").ToString().Should().Contain("Removed-worker").And.Contain("Configured-worker");
        var next = page.GetProperty("nextCursor").GetInt64();
        var older = JsonSerializer.SerializeToElement(await WorkerHistoryEndpoints.ReadAsync(db, config, "Radarr-one", "search", next, 50, default));
        older.GetProperty("entries").GetArrayLength().Should().Be(1);
        var now = DateTimeOffset.UtcNow;
        var rows = await db.WorkerHistory.OrderBy(e => e.Id).ToListAsync();
        rows[0].Timestamp = now.AddDays(-31);
        rows[1].Timestamp = now.AddDays(-30);
        await db.SaveChangesAsync();
        (await ArrActivityCollector.PruneHistoryAsync(db, 30, now)).Should().Be(1);
        (await db.WorkerHistory.CountAsync()).Should().Be(2);
        db.WorkerHistory.AddRange(Enumerable.Range(0, 501)
            .Select(_ => new WorkerHistoryEvent { Timestamp = now.AddDays(-31) }));
        await db.SaveChangesAsync();
        (await ArrActivityCollector.PruneHistoryAsync(db, 30, now)).Should().Be(500);
        (await ArrActivityCollector.PruneHistoryAsync(db, 30, now)).Should().Be(1);
        (await db.WorkerHistory.CountAsync()).Should().Be(2);
    }
    [Fact]
    public async Task PruneHistoryRetainsPendingAndRecentlyCompletedCommands()
    {
        using var db = Db();
        var now = DateTimeOffset.UtcNow;
        db.WorkerHistory.AddRange(
            new WorkerHistoryEvent { Timestamp = now.AddDays(-2), Outcome = "submitted", Summary = "pending" },
            new WorkerHistoryEvent { Type = "recheck", Timestamp = now.AddDays(-2), Outcome = "accepted", Summary = "retained only through ordinary event period" },
            new WorkerHistoryEvent { Timestamp = now.AddDays(-2), CompletedAt = now.AddHours(-2), Outcome = "completed", Summary = "recent completion" },
            new WorkerHistoryEvent { Timestamp = now.AddDays(-2), CompletedAt = now.AddDays(-1).AddMinutes(-1), Outcome = "completed", Summary = "expired" });
        await db.SaveChangesAsync();
        (await ArrActivityCollector.PruneHistoryAsync(db, 1, now)).Should().Be(2);
        (await db.WorkerHistory.AsNoTracking().OrderBy(e => e.Id).Select(e => e.Summary).ToListAsync()).Should().Equal("pending", "recent completion");
    }

    [Theory]
    [InlineData("torrent-removal", MaintenanceCoordinator.DuplicateRecoveryIssueCode)]
    [InlineData("native-policy-reconciliation", TorrentStateCommands.NativePolicyIssueCode)]
    public async Task PruneHistoryRetainsExactTerminalProofUntilTheActiveIssueIsResolved(string type, string code)
    {
        using var db = Db();
        var now = DateTimeOffset.UtcNow;
        var action = Guid.NewGuid().ToString("N");
        db.WorkerHistory.Add(new WorkerHistoryEvent
        {
            RunId = action,
            Type = type,
            Outcome = "confirmed",
            Timestamp = now.AddDays(-3),
            Details = type == "torrent-removal" ? "{\"duplicate\":true,\"deleteFiles\":false}" : "{}"
        });
        var issue = new OperationalIssue { Code = code, SubjectId = action, FirstObserved = now.UtcDateTime.AddDays(-3), LastObserved = now.UtcDateTime.AddDays(-3) };
        db.OperationalIssues.Add(issue); await db.SaveChangesAsync();
        (await ArrActivityCollector.PruneHistoryAsync(db, 1, now)).Should().Be(0);
        issue.ResolvedAt = now.UtcDateTime; await db.SaveChangesAsync();
        (await ArrActivityCollector.PruneHistoryAsync(db, 1, now)).Should().Be(1);
    }

    [Fact]
    public async Task HistoryReconciliationColumnMigratesExistingDatabaseWithoutChangingOldEntries()
    {
        using var db = Db();
        db.WorkerHistory.Add(new WorkerHistoryEvent { Instance = "Radarr-old", Loop = "search", Server = ArrActivityTracking.ServerKey(_arr), Summary = "preserved", Timestamp = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_worker_history DROP COLUMN ReconciliationInstance");
        db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_worker_history DROP COLUMN ArrType");
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        db.ChangeTracker.Clear();
        var row = await db.WorkerHistory.SingleAsync();
        row.Instance.Should().Be("Radarr-old");
        row.Summary.Should().Be("preserved");
        row.ReconciliationInstance.Should().BeNull();
        row.ArrType.Should().BeNull();
        (await WorkerHistory.LastActionsAsync(db, new Dictionary<string, ArrInstanceConfig> { ["Radarr-old"] = _arr })).Should().BeEmpty();
    }

}

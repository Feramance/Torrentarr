using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class RadarrSearchReceiptTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("radarr-search-");

    private TorrentarrDbContext OpenDatabase() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseSqlite($"Data Source={Path.Combine(_scratch.FullName, "state.db")};Pooling=False").Options);

    [Fact]
    public async Task ManagedAliasCannotSearchOrRestoreProfilesThroughSharedRadarrEndpoint()
    {
        await using var db = OpenDatabase();
        using var listener = LoopbackHttpListener.Start(out var port);
        var config = new TorrentarrConfig();
        var primary = new ArrInstanceConfig { Type = "radarr", URI = $"http://LOCALHOST:{port}/radarr/", Category = "movies" };
        var secondary = new ArrInstanceConfig
        {
            Type = "radarr",
            URI = $"http://localhost:{port}/radarr",
            Category = "movies-4k",
            Search = new SearchConfig { ForceResetTempProfiles = true }
        };
        config.ArrInstances["radarr-a"] = primary;
        config.ArrInstances["radarr-b"] = secondary;
        RadarrSearchReceipt.ManagedAliases(config, secondary).Should().Equal("radarr-a", "radarr-b");

        var restart = new DatabaseRestartCoordinator();
        var profiles = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, restart, runtimeConfig: config);
        var search = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db, profiles, restart);
        var result = await search.ExecuteSearchesAsync("radarr-b", [new SearchCandidate { ArrId = 8, Type = "Movie", Reason = "Missing" }]);
        result.SearchesTriggered.Should().Be(0);
        result.Errors.Should().ContainSingle(text => text.Contains("radarr-a"));
        await profiles.ForceResetAllTempProfilesAsync("radarr-b", secondary);
        listener.GetContextAsync().IsCompleted.Should().BeFalse("secondary alias is held before any HTTP request");

        secondary.URI += "4k";
        RadarrSearchReceipt.ManagedAliases(config, secondary).Should().Equal("radarr-b");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingInventoryThenRestartReconcilesWithoutAnotherPostAndClearsOnlyItsClaim(bool replaceClaim)
    {
        await using (var setup = OpenDatabase())
            await setup.Database.EnsureCreatedAsync();
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var config = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}", Type = "radarr" };
        async Task ReplyAsync(string method, int status, Func<HttpListenerRequest, string> payload)
        {
            var context = await listener.GetContextAsync().WaitAsync(safety.Token);
            context.Request.HttpMethod.Should().Be(method);
            var bytes = Encoding.UTF8.GetBytes(payload(context.Request));
            context.Response.StatusCode = status;
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, safety.Token);
            context.Response.Close();
        }

        string? receipt = null;
        var server = Task.Run(async () =>
        {
            await ReplyAsync("POST", 503, request =>
            {
                receipt = request.Headers["UserAgent"];
                receipt.Should().StartWith("Torrentarr/");
                return "{}";
            });
            await ReplyAsync("GET", 200, _ => "null");
            await ReplyAsync("GET", 200, _ => "[]");
            await ReplyAsync("GET", 200, _ => JsonConvert.SerializeObject(new[]
            {
                new { id = 12, name = "MoviesSearch", clientUserAgent = receipt, body = new { movieIds = new[] { 8 } } }
            }));
        });

        long storedSubmissionTime;
        await using (var original = OpenDatabase())
        {
            var client = new RadarrClient(config.URI, "fixture");
            await FluentActions.Awaiting(() => RadarrSearchReceipt.SubmitAsync(original, "first", config, client, 8, safety.Token))
                .Should().ThrowAsync<RadarrSearchSubmissionUnknownException>();
            var row = await original.MaintenanceState.SingleAsync(safety.Token);
            var storedClaim = JObject.Parse(row.Data);
            storedClaim["Marker"]!.Value<string>().Should().Be(receipt);
            storedSubmissionTime = storedClaim["SubmittedAt"]!.Value<long>();
        }

        await using var restarted = OpenDatabase();
        // A spelling change does not identify a different server or allow another submission.
        config.URI = $"HTTP://127.0.0.1:{port}/";
        var replacementClient = new RadarrClient(config.URI, "fixture");
        var hold = await FluentActions.Awaiting(() => RadarrSearchReceipt.SubmitAsync(restarted, "first", config, replacementClient, 8, safety.Token))
            .Should().ThrowAsync<RadarrSearchSubmissionUnknownException>();
        hold.Which.PreviouslyHeld.Should().BeTrue();
        hold.Which.Message.Should().Contain("Verify Radarr command history");
        await FluentActions.Awaiting(() => RadarrSearchReceipt.SubmitAsync(restarted, "sibling", config, replacementClient, 8, safety.Token))
            .Should().ThrowAsync<RadarrSearchSubmissionUnknownException>();
        Func<Task>? finish = null;
        var acceptedId = 0;
        long? observedSubmission = null;
        using (ArrActivityTracking.Begin(restarted, NullLogger.Instance, "first", config, "search",
            receipt: (id, time) => (acceptedId, observedSubmission) = (id, time), searchCompletion: action => finish = action))
        {
            (await RadarrSearchReceipt.SubmitAsync(restarted, "first", config, replacementClient, 8, safety.Token)).Should().BeTrue();
        }
        acceptedId.Should().Be(12);
        observedSubmission.Should().Be(storedSubmissionTime);
        await server;

        // Accepted command evidence survives even when no further command inventory is available.
        await using var anotherRestart = OpenDatabase();
        var reopened = await anotherRestart.MaintenanceState.SingleAsync(safety.Token);
        JObject.Parse(reopened.Data)["AcceptedId"]!.Value<int>().Should().Be(12);
        (await RadarrSearchReceipt.SubmitAsync(anotherRestart, "first", config, replacementClient, 8, safety.Token)).Should().BeTrue();

        string? newer = null;
        if (replaceClaim)
        {
            newer = JsonConvert.SerializeObject(new { Marker = RadarrClient.NewSearchReceipt() });
            await anotherRestart.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE torrentarr_maintenance_state SET Data={newer} WHERE Key={reopened.Key}", safety.Token);
        }
        if (replaceClaim)
            await FluentActions.Awaiting(finish!).Should().ThrowAsync<IOException>();
        else
            await finish!();
        (await restarted.MaintenanceState.AsNoTracking().Select(row => row.Data).SingleOrDefaultAsync(safety.Token))
            .Should().Be(newer);
    }

    [Fact]
    public async Task ConfirmedProgressAndReceiptCommitTogetherWithoutResettingPacing()
    {
        const string instance = "Radarr";
        const int movieId = 8;
        const long submitted = 1_767_225_600;
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var config = new TorrentarrConfig();
        config.Settings.SearchLoopDelay = 30;
        var arr = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}", Type = "radarr", APIKey = "fixture" };
        config.ArrInstances[instance] = arr;
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        db.Movies.Add(new() { ArrInstance = instance, ArrId = movieId, Title = "Fixture movie" });
        await db.SaveChangesAsync();

        var key = MaintenancePersistence.Key(instance, $"{ArrActivityTracking.ServerKey(arr)}:{movieId}", "radarr-search");
        MaintenancePersistence.Write(db, key, new { Marker = RadarrClient.NewSearchReceipt(), AcceptedId = 12, SubmittedAt = submitted });
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER hold_delete_failure BEFORE DELETE ON torrentarr_maintenance_state
            WHEN OLD.Key LIKE '%|radarr-search'
            BEGIN SELECT RAISE(ABORT, 'fixture interruption'); END
            """, safety.Token);

        var fake = Task.Run(async () =>
        {
            while (!safety.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().WaitAsync(safety.Token); }
                catch (OperationCanceledException) when (safety.IsCancellationRequested) { break; }
                context.Request.HttpMethod.Should().Be("GET");
                var reply = Encoding.UTF8.GetBytes("[]");
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = reply.Length;
                await context.Response.OutputStream.WriteAsync(reply, safety.Token);
                context.Response.Close();
            }
        });
        var timing = new SearchSubmissionTiming();
        var restart = new DatabaseRestartCoordinator();
        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, restart),
            restart, null, timing);
        SearchCandidate[] candidates = [new() { ArrId = movieId, Type = "Movie", Title = "Fixture movie", Reason = "Missing" }];
        try
        {
            var interrupted = await executor.ExecuteSearchesAsync(instance, candidates, safety.Token);
            interrupted.Errors.Should().ContainSingle();
            interrupted.SearchedIds.Should().BeEmpty();
            (await db.Movies.AsNoTracking().SingleAsync(safety.Token)).Searched.Should().BeFalse();
            (await db.MaintenanceState.AnyAsync(row => row.Key == key, safety.Token)).Should().BeTrue();
            timing.RemainingDelay(instance, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30)).Should().Be(TimeSpan.Zero);

            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER hold_delete_failure", safety.Token);
            var recovered = await executor.ExecuteSearchesAsync(instance, candidates, safety.Token);
            recovered.Errors.Should().BeEmpty();
            recovered.SearchedIds.Should().Equal(movieId);
            (await db.Movies.AsNoTracking().SingleAsync(safety.Token)).Searched.Should().BeTrue();
            (await db.MaintenanceState.AnyAsync(row => row.Key == key, safety.Token)).Should().BeFalse();
            timing.RemainingDelay(instance, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30)).Should().Be(TimeSpan.Zero);
            (await db.Database.SqlQueryRaw<long>("SELECT SubmittedAt AS Value FROM torrentarr_arr_operations").SingleAsync(safety.Token))
                .Should().Be(submitted);
        }
        finally
        {
            await safety.CancelAsync();
            await fake;
        }
    }

    [Fact]
    public async Task OfflineRearmOfRestartedPreSendHoldSendsNoCommandAndPreservesOtherReceipts()
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var config = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}", Type = "radarr" };
        var client = new RadarrClient(config.URI, "fixture");
        var keyScope = ArrActivityTracking.ServerKey(config);
        var preSend = Guid.NewGuid();
        var confirmed = Guid.NewGuid();
        var duplicated = Guid.NewGuid();
        string Key(int id) => MaintenancePersistence.Key("first", $"{keyScope}:{id}", "radarr-search");
        await using (var setup = OpenDatabase())
        {
            await setup.Database.EnsureCreatedAsync();
            MaintenancePersistence.Write(setup, Key(8), new { Marker = $"Torrentarr/{preSend:N}" });
            MaintenancePersistence.Write(setup, Key(9), new { Marker = $"Torrentarr/{confirmed:N}", AcceptedId = 0 });
            MaintenancePersistence.Write(setup, Key(10), new { Marker = $"Torrentarr/{duplicated:N}" });
            MaintenancePersistence.Write(setup, Key(11), new { Marker = $"Torrentarr/{duplicated:N}", AcceptedId = 42 });
            await setup.SaveChangesAsync();
        }

        // Restart with the exact persisted state of an interruption before POST.
        await using (var offline = OpenDatabase())
        {
            (await RadarrSearchReceipt.ListOfflineAsync(offline)).Should().ContainEquivalentOf(
                new RadarrSearchReceipt.Hold(preSend, "FIRST", 8));
            (await RadarrSearchReceipt.ListOfflineAsync(offline)).Should().NotContain(row => row.Id == confirmed);
            (await RadarrSearchReceipt.ReleaseOfflineAsync(offline, confirmed)).Should().BeFalse();
            (await RadarrSearchReceipt.ReleaseOfflineAsync(offline, duplicated)).Should().BeFalse();
            (await RadarrSearchReceipt.ReleaseOfflineAsync(offline, preSend)).Should().BeTrue();
            (await RadarrSearchReceipt.ReleaseOfflineAsync(offline, preSend)).Should().BeFalse();
            (await offline.MaintenanceState.Select(row => row.Key).ToListAsync()).Should()
                .BeEquivalentTo(new[] { Key(9), Key(10), Key(11) });
        }

        await using var restarted = OpenDatabase();
        var receive = listener.GetContextAsync();
        receive.IsCompleted.Should().BeFalse("offline rearm has no client and must not send anything");
        var submission = RadarrSearchReceipt.SubmitAsync(restarted, "first", config, client, 8, safety.Token);
        var post = await receive.WaitAsync(safety.Token);
        post.Request.HttpMethod.Should().Be("POST");
        post.Request.Headers["UserAgent"].Should().StartWith("Torrentarr/").And.NotBe($"Torrentarr/{preSend:N}");
        post.Response.StatusCode = 200;
        var body = Encoding.UTF8.GetBytes("""{"id":123}""");
        post.Response.ContentLength64 = body.Length;
        await post.Response.OutputStream.WriteAsync(body, safety.Token);
        post.Response.Close();
        (await submission).Should().BeTrue();
        // Confirmed progress while the receipt persists must not send any subsequent HTTP request.
        (await RadarrSearchReceipt.SubmitAsync(restarted, "first", config, client, 8, safety.Token)).Should().BeTrue();
        var oldKey = Key(8);
        (await restarted.MaintenanceState.AnyAsync(row => row.Key == oldKey, safety.Token)).Should().BeFalse();
        JObject.Parse((await restarted.MaintenanceState.SingleAsync(row => row.Key.EndsWith(":8|radarr-search"), safety.Token)).Data)
            ["AcceptedId"]!.Value<int>().Should().Be(123);
    }

    [Fact]
    public async Task UnidentifiableLegacyEndpointBlocksOnlyItsOldMovieAndInstance()
    {
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var config = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}", Type = "radarr" };
        var client = new RadarrClient(config.URI, "fixture");
        var old = new ArrInstanceConfig { URI = $"HTTP://127.0.0.1:{port}" };
        var oldKey = MaintenancePersistence.Key("first", $"{ArrActivityTracking.ServerKey(old)}:8", "radarr-search");
        MaintenancePersistence.Write(db, oldKey, new { Marker = RadarrClient.NewSearchReceipt() });

        var read = listener.GetContextAsync();
        var held = await FluentActions.Awaiting(() => RadarrSearchReceipt.SubmitAsync(db, "first", config, client, 8, safety.Token))
            .Should().ThrowAsync<RadarrSearchSubmissionUnknownException>();
        held.Which.PreviouslyHeld.Should().BeTrue();
        read.IsCompleted.Should().BeFalse();
        var unaffected = RadarrSearchReceipt.SubmitAsync(db, "first", config, client, 9, safety.Token);
        var post = await read.WaitAsync(safety.Token);
        post.Request.HttpMethod.Should().Be("POST");
        post.Response.StatusCode = 400;
        post.Response.Close();
        (await unaffected).Should().BeFalse();
        (await db.MaintenanceState.SingleAsync(safety.Token)).Key.Should().Be(oldKey);
    }

    [Fact]
    public async Task VerifiedConfigurationRefusalBeforePostReleasesOnlyItsClaim()
    {
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var configPath = Path.Combine(_scratch.FullName, "config.toml");
        File.WriteAllText(Path.Combine(_scratch.FullName, "active-config.json"), """{"Revision":2}""");
        var runtime = new TorrentarrConfig();
        runtime.BindPublicationPath(configPath);
        var config = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}", Type = "radarr" };
        var client = new RadarrClient(config.URI, "fixture");
        using (runtime.BeginOperation())
            await FluentActions.Awaiting(() => RadarrSearchReceipt.SubmitAsync(db, "first", config, client, 8, safety.Token))
                .Should().ThrowAsync<MutationNotDispatchedException>();
        (await db.MaintenanceState.CountAsync(safety.Token)).Should().Be(0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task TemporaryProfileIsPreparedOnlyForNewPost(bool held, bool profileFails)
    {
        const string instance = "Radarr";
        const int movieId = 8;
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        db.Movies.Add(new() { ArrInstance = instance, ArrId = movieId, TmdbId = movieId, Title = "Fixture movie" });
        await db.SaveChangesAsync();

        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var config = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}", Type = "radarr", APIKey = "fixture" };
        config.ArrInstances[instance] = arr;
        arr.Search.UseTempForMissing = true;
        arr.Search.QualityProfileMappings["Normal"] = "Temporary";

        var claimKey = MaintenancePersistence.Key(instance, $"{ArrActivityTracking.ServerKey(arr)}:{movieId}", "radarr-search");
        if (held) MaintenancePersistence.Write(db, claimKey, new { Marker = RadarrClient.NewSearchReceipt() });

        var observed = new List<string>();
        var fake = Task.Run(async () =>
        {
            while (!safety.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().WaitAsync(safety.Token); }
                catch (OperationCanceledException) when (safety.IsCancellationRequested) { break; }
                var key = context.Request.HttpMethod + " " + context.Request.Url!.AbsolutePath;
                observed.Add(key);
                var payload = key switch
                {
                    "GET /api/v3/command" => "[]",
                    "GET /api/v3/movie/8" => """{"id":8,"tmdbId":8,"qualityProfileId":1}""",
                    "GET /api/v3/qualityprofile" => profileFails ? "[]" : """[{"id":1,"name":"Normal"},{"id":2,"name":"Temporary"}]""",
                    "PUT /api/v3/movie/8" => """{"id":8,"qualityProfileId":2}""",
                    "POST /api/v3/command" => """{"id":12}""",
                    _ => throw new InvalidOperationException(key)
                };
                var bytes = Encoding.UTF8.GetBytes(payload);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes, safety.Token);
                context.Response.Close();
            }
        });
        var restart = new DatabaseRestartCoordinator();
        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, restart),
            restart);
        SearchResult result;
        try
        {
            result = await executor.ExecuteSearchesAsync(instance,
                [new() { ArrId = movieId, Type = "Movie", Title = "Fixture movie", Reason = "Missing" }], safety.Token);
        }
        finally
        {
            safety.Cancel();
            await fake;
        }

        if (held)
        {
            observed.Should().OnlyContain(call => call == "GET /api/v3/command");
            result.Errors.Should().BeEmpty();
            result.HeldSubmissions.Should().Be(1);
            result.LoopCompleted.Should().BeTrue("the held movie must not pin the proactive year");
            result.SearchedIds.Should().BeEmpty();
            (await db.MaintenanceState.AnyAsync(row => row.Key == claimKey)).Should().BeTrue();
        }
        else
        {
            observed.Should().Contain("GET /api/v3/qualityprofile");
            (await db.MaintenanceState.AnyAsync(row => row.Key == claimKey)).Should().BeFalse();
            if (profileFails)
            {
                observed.Should().NotContain("POST /api/v3/command");
                result.Errors.Should().ContainSingle().Which.Should().Contain("temporary profile preparation failed");
            }
            else
            {
                observed.Should().ContainInOrder("PUT /api/v3/movie/8", "POST /api/v3/command");
                result.SearchedIds.Should().Equal(movieId);
            }
        }
    }

    [Theory]
    [InlineData(400, true, false, false)]
    [InlineData(400, true, true, false)]
    [InlineData(400, true, true, true)]
    [InlineData(400, false, false, false)]
    [InlineData(401, false, false, false)]
    [InlineData(503, false, false, false)]
    [InlineData(0, false, false, false)]
    public async Task MissingSearchSkipsOnlyDefiniteCandidateRejectionAndCanAdvanceYear(int status, bool structured, bool slow, bool expiredHint)
    {
        const string instance = "Radarr";
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        db.Movies.AddRange(
            new() { ArrInstance = instance, ArrId = 1, Title = "Rejected", Year = 2010, Monitored = true, IsRequest = true },
            new() { ArrInstance = instance, ArrId = 2, Title = "Same year", Year = 2010, Monitored = true, IsRequest = slow },
            new() { ArrInstance = instance, ArrId = 3, Title = "Third movie", Year = slow ? 2010 : 2020, Monitored = true });
        if (slow) db.Movies.Add(new() { ArrInstance = instance, ArrId = 4, Title = "Next year", Year = 2020, Monitored = true });
        await db.SaveChangesAsync();

        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var config = new TorrentarrConfig();
        config.Settings.SearchLoopDelay = 300;
        var arr = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}", Type = "radarr", APIKey = "fixture", Category = "movies" };
        arr.Search.SearchByYear = true;
        arr.Search.SearchLimit = 1;
        config.ArrInstances[instance] = arr;
        var attempts = new List<int>();
        var clock = new TraversalClock();
        var fake = Task.Run(async () =>
        {
            while (!safety.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().WaitAsync(safety.Token); }
                catch (OperationCanceledException) when (safety.IsCancellationRequested) { break; }
                context.Request.Url!.AbsolutePath.Should().Be("/api/v3/command");
                var payload = status == 0 ? """[{"id":9,"name":"MoviesSearch","status":"queued"}]""" : "[]";
                context.Response.StatusCode = 200;
                if (context.Request.HttpMethod == "POST")
                {
                    using var reader = new StreamReader(context.Request.InputStream);
                    var id = JObject.Parse(await reader.ReadToEndAsync(safety.Token))["movieIds"]![0]!.Value<int>();
                    attempts.Add(id);
                    var rejects = id == 1 || slow && id == 2;
                    if (slow && rejects) clock.Now += TimeSpan.FromSeconds(70);
                    context.Response.StatusCode = rejects ? status : 201;
                    payload = rejects ? structured ? """[{"propertyName":"MovieIds"}]""" : "{}" : $"{{\"id\":{20 + id}}}";
                }
                else context.Request.HttpMethod.Should().Be("GET");
                context.Response.ContentType = "application/json";
                context.Response.Close(Encoding.UTF8.GetBytes(payload), true);
            }
        });
        var restart = new DatabaseRestartCoordinator();
        var timing = new SearchSubmissionTiming();
        var years = new SearchYearCursor();

        ArrMediaService NewSearchPass()
        {
            var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
                new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, restart),
                restart, null, timing)
            { Clock = clock };
            return new ArrMediaService(NullLogger<ArrMediaService>.Instance, db, config, executor,
                new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, restart), years);
        }

        try
        {
            DateTimeOffset? deadline = status == 0 ? null : clock.Now.AddMinutes(2);
            var first = await NewSearchPass().SearchMissingMediaAsync("movies", deadline, safety.Token);
            if (slow)
            {
                first.BudgetExhausted.Should().BeTrue();
                first.SearchedIds.Should().BeEmpty();
                clock.Now += TimeSpan.FromMinutes(5);
                var second = await NewSearchPass().SearchMissingMediaAsync("movies", clock.Now.AddMinutes(2), safety.Token);
                second.BudgetExhausted.Should().BeTrue();
                second.SearchedIds.Should().BeEmpty();
                clock.Now += TimeSpan.FromMinutes(expiredHint ? 16 : 5);
                var third = await NewSearchPass().SearchMissingMediaAsync("movies", clock.Now.AddMinutes(2), safety.Token);
                third.SearchedIds.Should().Equal(3);
                if (expiredHint)
                    third.BudgetExhausted.Should().BeTrue("the newly accepted movie uses the normal delay");
                else
                {
                    third.LoopCompleted.Should().BeTrue();
                    years.Advance(instance).Should().BeTrue();
                    clock.Now += TimeSpan.FromMinutes(6);
                    (await NewSearchPass().SearchMissingMediaAsync("movies", clock.Now.AddMinutes(2), safety.Token))
                        .SearchedIds.Should().Equal(4);
                }
            }
            else if (structured)
            {
                first.SearchedIds.Should().Equal(2);
                first.Errors.Should().BeEmpty();
                first.LoopCompleted.Should().BeTrue();
                first.BudgetExhausted.Should().BeFalse();
                years.Advance(instance).Should().BeTrue();
                clock.Now += TimeSpan.FromMinutes(6);
                (await NewSearchPass().SearchMissingMediaAsync("movies", clock.Now.AddMinutes(2), safety.Token))
                    .SearchedIds.Should().Equal(3);
                (await db.Movies.AsNoTracking().SingleAsync(movie => movie.ArrId == 1, safety.Token)).Searched.Should().BeFalse();
            }
            else
            {
                first.SearchedIds.Should().BeEmpty();
                first.LoopCompleted.Should().BeFalse();
            }
        }
        finally
        {
            safety.Cancel();
            await fake;
        }

        int[] expected = expiredHint ? [1, 2, 3] : slow ? [1, 2, 3, 4] : structured ? [1, 2, 3] : status == 0 ? [] : [1];
        attempts.Should().Equal(expected);
    }

    private sealed class TraversalClock : TimeProvider
    {
        private long _now = DateTimeOffset.UtcNow.UtcTicks;
        internal DateTimeOffset Now
        {
            get => new(Interlocked.Read(ref _now), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _now, value.UtcTicks);
        }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => _scratch.Delete(true);
}

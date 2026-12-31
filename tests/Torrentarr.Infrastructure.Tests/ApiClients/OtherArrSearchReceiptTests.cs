using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class OtherArrSearchReceiptTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("other-arr-search-");

    private TorrentarrDbContext OpenDatabase() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseSqlite($"Data Source={Path.Combine(_scratch.FullName, "state.db")};Pooling=False").Options);

    [Theory]
    [InlineData(400, """[{"propertyName":"MovieIds","errorMessage":"Invalid movie"}]""", true)]
    [InlineData(422, """[{"propertyName":"SeasonNumber"},{"propertyName":"SeriesId"}]""", true)]
    [InlineData(400, """[{"propertyName":"baseUrl"}]""", false)]
    [InlineData(400, "<html>gateway bad request</html>", false)]
    [InlineData(401, """[{"propertyName":"MovieIds"}]""", false)]
    [InlineData(503, """[{"propertyName":"MovieIds"}]""", false)]
    public void OnlyStructuredMediaValidationProvesCandidateRejection(int status, string body, bool rejected) =>
        Assert.Equal(rejected, ArrClientResponse.IsCandidateRejection(new RestSharp.RestResponse
        {
            StatusCode = (System.Net.HttpStatusCode)status,
            Content = body
        }));

    [Theory]
    [InlineData("AlbumSearch")]
    [InlineData("AuthorSearch")]
    [InlineData("BookSearch")]
    public async Task GatewayLosesAcceptance_OnePostAndDurableHoldAfterRestart(string command)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var config = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}/" };
        var lidarr = new LidarrClient(config.URI, "fixture");
        var readarr = new ReadarrClient(config.URI, "fixture");
        var writes = 0;
        var relay = Task.Run(async () =>
        {
            while (!deadline.IsCancellationRequested)
            {
                var ctx = await listener.GetContextAsync().WaitAsync(deadline.Token);
                Interlocked.Increment(ref writes);
                Assert.Equal("POST", ctx.Request.HttpMethod);
                Assert.Equal("/api/v1/command", ctx.Request.Url!.AbsolutePath);
                using var reader = new StreamReader(ctx.Request.InputStream);
                Assert.Contains(command, await reader.ReadToEndAsync(deadline.Token));
                // Accepted behind a gateway, which gives the caller no command acknowledgement.
                ctx.Response.StatusCode = 503;
                ctx.Response.Close();
            }
        });
        try
        {
            await using (var first = OpenDatabase())
            {
                await first.Database.EnsureCreatedAsync(deadline.Token);
                var held = await Assert.ThrowsAsync<OtherArrSearchHeldException>(() => Submit(first));
                Assert.False(held.PreviouslyHeld);
                Assert.NotEqual(Guid.Empty, held.Id);
                Assert.Equal(held.Id, Assert.Single(await OtherArrSearchReceipt.ListOfflineAsync(first)).Id);
            }
            await using var reopened = OpenDatabase();
            var again = await Assert.ThrowsAsync<OtherArrSearchHeldException>(() => Submit(reopened));
            Assert.True(again.PreviouslyHeld);
            Assert.Equal(1, Volatile.Read(ref writes));
            Assert.True(await OtherArrSearchReceipt.ReleaseOfflineAsync(reopened, again.Id));
            Assert.Empty(await OtherArrSearchReceipt.ListOfflineAsync(reopened));
            Assert.Equal(1, Volatile.Read(ref writes));
        }
        finally
        {
            deadline.Cancel();
            try { await relay; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }

        Task<bool> Submit(TorrentarrDbContext db) => OtherArrSearchReceipt.SubmitAsync(db, "library", config, command, 8,
            () => command switch
            {
                "AlbumSearch" => lidarr.SubmitAlbumSearchAsync([8], deadline.Token),
                "AuthorSearch" => readarr.SubmitAuthorSearchAsync(8, deadline.Token),
                _ => readarr.SubmitBookSearchAsync([8], deadline.Token)
            }, deadline.Token);
    }

    [Theory]
    [InlineData("AlbumSearch", "{\"id\":23,\"id\":24}")]
    [InlineData("AuthorSearch", "{\"id\":23,\"Id\":24}")]
    [InlineData("BookSearch", "{\"id\":\"23\"}")]
    [InlineData("BookSearch", "{}")]
    [InlineData("AlbumSearch", "{'id':23}")]
    [InlineData("AuthorSearch", "{\"id\":23,}")]
    [InlineData("BookSearch", "{/*comment*/\"id\":23}")]
    public async Task MalformedSuccessCannotReleaseDurableSearchHold(string command, string payload)
    {
        var config = new ArrInstanceConfig { URI = "http://fixture", Type = command == "AlbumSearch" ? "lidarr" : "readarr" };
        var posts = 0;
        Task<RestSharp.RestResponse> Post()
        {
            posts++;
            return Task.FromResult(new RestSharp.RestResponse { IsSuccessStatusCode = true, StatusCode = HttpStatusCode.OK, ResponseStatus = RestSharp.ResponseStatus.Completed, Content = payload });
        }
        await using (var first = OpenDatabase())
        {
            await first.Database.EnsureCreatedAsync();
            await Assert.ThrowsAsync<OtherArrSearchHeldException>(() => OtherArrSearchReceipt.SubmitAsync(first, "library", config, command, 8, Post, default));
            var hold = Assert.Single(await OtherArrSearchReceipt.ListOfflineAsync(first));
            Assert.Null(hold.AcceptedId);
            Assert.NotNull(hold.SubmittedAt);
        }
        await using var reopened = OpenDatabase();
        await Assert.ThrowsAsync<OtherArrSearchHeldException>(() => OtherArrSearchReceipt.SubmitAsync(reopened, "library", config, command, 8, Post, default));
        Assert.Equal(1, posts);
    }

    private static string ReceiptKey(ArrInstanceConfig config, string command, int mediaId) =>
        $"{OtherArrSearchReceipt.Prefix}{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(RadarrSearchReceipt.CanonicalEndpoint(config.URI))))}|{command}|{mediaId}";

    [Theory]
    [InlineData("AlbumSearch")]
    [InlineData("AuthorSearch")]
    [InlineData("BookSearch")]
    public async Task VerifiedAbandonedPredispatchPreparesOnceAndRotatesReceipt(string command)
    {
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        var config = new ArrInstanceConfig { URI = "http://fixture", Type = command == "AlbumSearch" ? "lidarr" : "readarr" };
        var key = ReceiptKey(config, command, 8);
        var id = Guid.NewGuid();
        MaintenancePersistence.Write(db, key, new
        {
            Id = id,
            Instance = "library",
            Command = command,
            MediaId = 8,
            AcceptedId = (int?)null,
            SubmittedAt = (long?)null,
            ReplacementAction = (string?)null,
            Owner = "exited"
        });
        var preparations = 0;
        var posts = 0;
        using var activity = ArrActivityTracking.Begin(db, NullLogger.Instance, "library", config, "search", searchPreparation: () =>
        { preparations++; return Task.FromResult(true); });
        Task<RestSharp.RestResponse> Post()
        {
            Assert.Equal(1, preparations);
            posts++;
            return Task.FromResult(new RestSharp.RestResponse { IsSuccessStatusCode = true, StatusCode = HttpStatusCode.OK, ResponseStatus = RestSharp.ResponseStatus.Completed, Content = """{"id":123}""" });
        }
        Assert.True(await OtherArrSearchReceipt.SubmitAsync(db, "library", config, command, 8, Post, default));
        Assert.True(await OtherArrSearchReceipt.SubmitAsync(db, "library", config, command, 8, Post, default));
        Assert.Equal(1, preparations);
        Assert.Equal(1, posts);
        var receipt = JsonSerializer.Deserialize<OtherArrSearchReceipt.Hold>((await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix))).Data)!;
        Assert.NotEqual(id, receipt.Id);
        Assert.Equal(123, receipt.AcceptedId);
        Assert.NotNull(receipt.SubmittedAt);
    }

    private static Task<RestSharp.RestResponse> AcceptedResponse() => Task.FromResult(new RestSharp.RestResponse
    { IsSuccessStatusCode = true, StatusCode = HttpStatusCode.OK, ResponseStatus = RestSharp.ResponseStatus.Completed, Content = """{"id":123}""" });

    [Theory]
    [InlineData("alias")]
    [InlineData("wrong action")]
    [InlineData("timed")]
    [InlineData("unknown owner")]
    [InlineData("ownerless")]
    [InlineData("missing accepted")]
    [InlineData("missing submitted")]
    [InlineData("missing replacement")]
    [InlineData("duplicate submitted")]
    [InlineData("unknown field")]
    [InlineData("empty id")]
    [InlineData("missing instance")]
    [InlineData("wrong command")]
    [InlineData("wrong media")]
    [InlineData("wrong family")]
    public async Task UnprovenOrMismatchedReceiptCannotPrepareOrPost(string scenario)
    {
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        var config = new ArrInstanceConfig { URI = "http://fixture", Type = scenario == "wrong family" ? "radarr" : "lidarr" };
        var key = ReceiptKey(config, "AlbumSearch", 8);
        var raw = JsonSerializer.SerializeToNode(new OtherArrSearchReceipt.Hold(Guid.NewGuid(), "library", "AlbumSearch", 8, Owner: "exited"))!.AsObject();
        switch (scenario)
        {
            case "alias": raw["Instance"] = "other"; break;
            case "wrong action": raw["ReplacementAction"] = "replacement"; break;
            case "timed": raw["SubmittedAt"] = 123; break;
            case "unknown owner": raw["Owner"] = Guid.NewGuid().ToString("N"); break;
            case "ownerless": raw.Remove("Owner"); break;
            case "missing accepted": raw.Remove("AcceptedId"); break;
            case "missing submitted": raw.Remove("SubmittedAt"); break;
            case "missing replacement": raw.Remove("ReplacementAction"); break;
            case "unknown field": raw["Future"] = true; break;
            case "empty id": raw["Id"] = Guid.Empty.ToString(); break;
            case "missing instance": raw.Remove("Instance"); break;
            case "wrong command": raw["Command"] = "AuthorSearch"; break;
            case "wrong media": raw["MediaId"] = 9; break;
        }
        var data = raw.ToJsonString();
        if (scenario == "duplicate submitted") data = data[..^1] + ",\"SubmittedAt\":null}";
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data})");
        using var activity = ArrActivityTracking.Begin(db, NullLogger.Instance, "library", config, "search", searchPreparation: () =>
            throw new InvalidOperationException("Unproven receipt cannot prepare"));
        var held = await Assert.ThrowsAsync<OtherArrSearchHeldException>(() => OtherArrSearchReceipt.SubmitAsync(db, "library", config, "AlbumSearch", 8,
            () => throw new InvalidOperationException("Unproven receipt cannot post"), default));
        Assert.True(held.PreviouslyHeld);
        Assert.Equal(data, (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix))).Data);
    }

    [Fact]
    public async Task StartupGateAndVerifiedExitRecoverOnlyProvenUntimedOtherArrReceipts()
    {
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        var config = new ArrInstanceConfig { URI = "http://fixture", Type = "readarr" };
        var key = ReceiptKey(config, "BookSearch", 8);
        var exited = Guid.NewGuid().ToString("N");
        var live = Guid.NewGuid().ToString("N");
        using (TorrentCommandProcessOwner.OpenLease(_scratch.FullName, exited)) { }
        using var liveLease = TorrentCommandProcessOwner.OpenLease(_scratch.FullName, live);
        void Write(int id, string? owner, long? submitted = null, int? accepted = null)
            => MaintenancePersistence.Write(db, ReceiptKey(config, "BookSearch", id), new OtherArrSearchReceipt.Hold(Guid.NewGuid(), "library", "BookSearch", id, accepted, submitted, Owner: owner));
        Write(8, null);
        Write(9, exited);
        Write(10, live);
        Write(11, exited, submitted: 123);
        Write(12, null, accepted: 5);
        Write(13, Guid.NewGuid().ToString("N"));
        MaintenancePersistence.Write(db, $"{OtherArrSearchReceipt.Prefix}bad|BookSearch|14", new OtherArrSearchReceipt.Hold(Guid.NewGuid(), "library", "BookSearch", 14));
        MaintenancePersistence.Write(db, ReceiptKey(config, "BookSearch", 15), new OtherArrSearchReceipt.Hold(Guid.NewGuid(), "library", "BookSearch", 16));
        MaintenancePersistence.Write(db, ReceiptKey(config, "NewSearch", 17), new OtherArrSearchReceipt.Hold(Guid.NewGuid(), "library", "NewSearch", 17));
        MaintenancePersistence.Write(db, ReceiptKey(config, "BookSearch", 18), new { Id = Guid.NewGuid(), Instance = "library", Command = "BookSearch", MediaId = 18, SubmittedAt = (long?)null, ReplacementAction = (string?)null });
        var before = await db.MaintenanceState.AsNoTracking().ToDictionaryAsync(row => row.Key, row => row.Data);
        using var oldProcessing = new FileStream(Path.Combine(_scratch.FullName, "old.toml.write-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        var path = Path.Combine(_scratch.FullName, "new.toml");
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Assert.Equal(0, await SearchPredispatchOwnership.RecoverStartupPredispatchAsync(db, path, _scratch.FullName, safety.Token));
        var first = await db.MaintenanceState.AsNoTracking().ToDictionaryAsync(row => row.Key, row => row.Data);
        Assert.Equal("exited", JsonSerializer.Deserialize<OtherArrSearchReceipt.Hold>(first[ReceiptKey(config, "BookSearch", 9)])!.Owner);
        foreach (var (unchanged, data) in before.Where(row => row.Key != ReceiptKey(config, "BookSearch", 9))) Assert.Equal(data, first[unchanged]);
        oldProcessing.Dispose();
        liveLease.Dispose();
        Assert.Equal(1, await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(db, _scratch.FullName, safety.Token));
        Assert.Equal(1, await SearchPredispatchOwnership.RecoverStartupPredispatchAsync(db, path, _scratch.FullName, safety.Token));
        var after = await db.MaintenanceState.AsNoTracking().ToDictionaryAsync(row => row.Key, row => row.Data);
        foreach (var id in new[] { 8, 9, 10 }) Assert.Equal("exited", JsonSerializer.Deserialize<OtherArrSearchReceipt.Hold>(after[ReceiptKey(config, "BookSearch", id)])!.Owner);
        foreach (var (unchanged, data) in before.Where(row => !new[] { 8, 9, 10 }.Any(id => row.Key == ReceiptKey(config, "BookSearch", id)))) Assert.Equal(data, after[unchanged]);
        Assert.Equal(0, await SearchPredispatchOwnership.RecoverStartupPredispatchAsync(db, path, _scratch.FullName, safety.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcceptedLegacyClaimRecoveryDoesNotDuplicateExistingLegacyActivity(bool timed)
    {
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        var config = new ArrInstanceConfig { URI = "http://fixture", Type = "readarr" };
        var submitted = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        MaintenancePersistence.Write(db, ReceiptKey(config, "BookSearch", 8),
            new OtherArrSearchReceipt.Hold(Guid.NewGuid(), "library", "BookSearch", 8, 123, timed ? submitted : null));
        db.ArrActivityOperations.Add(new()
        {
            Instance = "library",
            Server = ArrActivityTracking.ServerKey(config),
            Type = config.Type,
            Kind = "search",
            CommandId = 123,
            SubmissionId = "legacy:42",
            SubmittedAt = submitted
        });
        await db.SaveChangesAsync();
        using var activity = ArrActivityTracking.Begin(db, NullLogger.Instance, "library", config, "search");
        Assert.True(await OtherArrSearchReceipt.SubmitAsync(db, "library", config, "BookSearch", 8,
            () => throw new InvalidOperationException("Accepted legacy claim cannot POST again"), default));
        var operation = await db.ArrActivityOperations.AsNoTracking().SingleAsync();
        Assert.Equal("legacy:42", operation.SubmissionId);
        Assert.True(operation.ReusedCommandId);
        Assert.Equal("pending", operation.Outcome);
    }

    [Fact]
    public async Task ActivePreparationCannotBeStolenByConcurrentCycle()
    {
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        await using var sibling = OpenDatabase();
        var config = new ArrInstanceConfig { URI = "http://fixture", Type = "readarr" };
        MaintenancePersistence.Write(db, ReceiptKey(config, "AuthorSearch", 8), new OtherArrSearchReceipt.Hold(Guid.NewGuid(), "library", "AuthorSearch", 8, Owner: "exited"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var winner = Task.Run(async () =>
        {
            using var activity = ArrActivityTracking.Begin(db, NullLogger.Instance, "library", config, "search", searchPreparation: async () =>
            {
                entered.SetResult();
                await proceed.Task.WaitAsync(safety.Token);
                return true;
            });
            return await OtherArrSearchReceipt.SubmitAsync(db, "library", config, "AuthorSearch", 8, AcceptedResponse, safety.Token);
        });
        try
        {
            await entered.Task.WaitAsync(safety.Token);
            using (ArrActivityTracking.Begin(sibling, NullLogger.Instance, "library", config, "search", searchPreparation: () => throw new InvalidOperationException("Concurrent claimant cannot prepare profiles.")))
            {
                var held = await Assert.ThrowsAsync<OtherArrSearchHeldException>(() => OtherArrSearchReceipt.SubmitAsync(sibling, "library", config, "AuthorSearch", 8,
                    () => throw new InvalidOperationException("Concurrent claimant cannot POST"), safety.Token));
                Assert.True(held.PreviouslyHeld);
            }
            proceed.TrySetResult();
            Assert.True(await winner);
            Assert.Equal(123, JsonSerializer.Deserialize<OtherArrSearchReceipt.Hold>((await sibling.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix))).Data)!.AcceptedId);
        }
        finally { proceed.TrySetResult(); }
    }

    [Fact]
    public async Task SameProcessAbandonedPredispatchRecoversAfterTimedSaveFails()
    {
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        var config = new ArrInstanceConfig { URI = "http://fixture", Type = "lidarr" };
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER timed_save_failure BEFORE UPDATE ON torrentarr_maintenance_state
            WHEN json_extract(NEW.Data, '$.SubmittedAt') IS NOT NULL AND json_extract(OLD.Data, '$.SubmittedAt') IS NULL
            BEGIN SELECT RAISE(ABORT, 'fixture timed save failed'); END;
            """);
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => OtherArrSearchReceipt.SubmitAsync(db, "library", config, "AlbumSearch", 8,
            () => throw new InvalidOperationException("Failed timestamp cannot authorize POST"), default));
        var prior = JsonSerializer.Deserialize<OtherArrSearchReceipt.Hold>((await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix))).Data)!;
        Assert.Null(prior.SubmittedAt);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER timed_save_failure");
        Assert.True(await OtherArrSearchReceipt.SubmitAsync(db, "library", config, "AlbumSearch", 8, AcceptedResponse, default));
        var recovered = JsonSerializer.Deserialize<OtherArrSearchReceipt.Hold>((await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix))).Data)!;
        Assert.NotEqual(prior.Id, recovered.Id);
        Assert.Equal(123, recovered.AcceptedId);
    }

    [Theory]
    [InlineData("radarr", "Movie")]
    [InlineData("lidarr", "Album")]
    [InlineData("readarr", "Book")]
    public async Task CleanupFailureCannotGiveLaterReplacementAnEarlierActionsAcceptance(string provider, string media)
    {
        await WithCommandServerAsync(provider, async (config, arr, countPosts, ct) =>
        {
            await using (var first = OpenDatabase())
            {
                await first.Database.EnsureCreatedAsync(ct);
                await AddCandidateAsync(first, provider, ct);
                await AddRetryAsync(first, arr, media, "ZZ", "a", ct);
                await BlockReceiptCleanupAsync(first, ct);
                var executor = NewExecutor(first, config, new ReceiptClock());
                await SonarrRetryQueue.ExecuteAsync(first, executor, "library", NullLogger.Instance, ct, arr);
                Assert.Equal("a", (await first.SonarrSearchRetries.AsNoTracking().SingleAsync(ct)).ActionId);
                Assert.Single(await first.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix) || row.Key.EndsWith("|radarr-search")).ToListAsync(ct));
                Assert.Equal(1, countPosts());
            }

            // The newer B sorts ahead of A on restart. It must not consume A's command or replay A.
            await using var reopened = OpenDatabase();
            await AddRetryAsync(reopened, arr, media, "AA", "b", ct);
            await reopened.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_receipt_cleanup", ct);
            var clock = new ReceiptClock(); clock.Now += TimeSpan.FromMinutes(1);
            var restarted = NewExecutor(reopened, config, clock);
            await SonarrRetryQueue.ExecuteAsync(reopened, restarted, "library", NullLogger.Instance, ct, arr);
            Assert.Equal("b", (await reopened.SonarrSearchRetries.AsNoTracking().SingleAsync(ct)).ActionId);
            Assert.Empty(await reopened.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix) || row.Key.EndsWith("|radarr-search")).ToListAsync(ct));
            Assert.Equal(1, countPosts());

            clock.Now += TimeSpan.FromMinutes(1);
            await SonarrRetryQueue.ExecuteAsync(reopened, restarted, "library", NullLogger.Instance, ct, arr);
            Assert.Empty(await reopened.SonarrSearchRetries.AsNoTracking().ToListAsync(ct));
            Assert.Empty(await reopened.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix) || row.Key.EndsWith("|radarr-search")).ToListAsync(ct));
            Assert.Equal(2, countPosts());
        });
    }

    [Theory]
    [InlineData("lidarr", "Album", "/api/v1/artist/9", "foreignArtistId")]
    [InlineData("readarr", "Book", "/api/v1/author/9", "foreignAuthorId")]
    public async Task AcceptedProactiveProgressRecoversWithoutPreparingProfilesAgain(
        string provider, string media, string ownerPath, string foreignId)
    {
        var profileReads = 0;
        await WithCommandServerAsync(provider, async (config, arr, countPosts, ct) =>
        {
            await using var db = OpenDatabase();
            await db.Database.EnsureCreatedAsync(ct);
            await AddCandidateAsync(db, provider, ct);
            if (provider == "lidarr") db.Artists.Add(new() { ArrInstance = "library", ArrId = 9 });
            else db.Authors.Add(new() { ArrInstance = "library", ArrId = 9 });
            await db.SaveChangesAsync(ct);
            var clock = new ReceiptClock();
            var timing = new SearchSubmissionTiming();
            var executor = NewExecutor(db, config, clock, timing);
            SearchCandidate candidate = new() { ArrId = 8, Type = media, Reason = "Missing", ArtistId = 9, AuthorId = 9 };
            arr.Search.QualityProfileMappings["Normal"] = "Temporary";
            arr.Search.UseTempForMissing = true;
            var rejected = await executor.ExecuteSearchesAsync("library", [candidate], ct);
            Assert.Contains(rejected.Errors, error => error.Contains("temporary profile preparation failed"));
            Assert.Equal(2, Volatile.Read(ref profileReads));
            Assert.Equal(0, countPosts());
            Assert.Empty(await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix)).ToListAsync(ct));
            Assert.Equal(TimeSpan.Zero, await timing.RemainingDelayAsync(db, "library", clock.Now, TimeSpan.FromSeconds(1), ct));

            arr.Search.UseTempForMissing = false;
            await BlockReceiptCleanupAsync(db, ct);
            var failed = await executor.ExecuteSearchesAsync("library", [candidate], ct);
            Assert.False(failed.LoopCompleted);
            Assert.Empty(failed.SearchedIds);
            Assert.False(await IsPersistedAsSearchedAsync());
            Assert.Single(await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix)).ToListAsync(ct));

            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_receipt_cleanup", ct);
            arr.Search.UseTempForMissing = true;
            clock.Now += TimeSpan.FromMinutes(1);
            var recovered = await executor.ExecuteSearchesAsync("library", [candidate], ct);
            Assert.Equal(8, Assert.Single(recovered.SearchedIds));
            Assert.False(Assert.Single(recovered.AcceptedDispatches).FreshDispatch);
            Assert.True(await IsPersistedAsSearchedAsync());
            Assert.Empty(await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(OtherArrSearchReceipt.Prefix)).ToListAsync(ct));
            Assert.Equal(1, countPosts());
            Assert.Equal(2, Volatile.Read(ref profileReads));
            Assert.Equal(TimeSpan.Zero, await timing.RemainingDelayAsync(db, "library", clock.Now, TimeSpan.FromSeconds(1), ct));

            Task<bool> IsPersistedAsSearchedAsync() => provider == "lidarr"
                ? db.Albums.AsNoTracking().Select(row => row.Searched && row.Upgrade).SingleAsync(ct)
                : db.Books.AsNoTracking().Select(row => row.Searched && row.Upgrade).SingleAsync(ct);
        }, request =>
        {
            Assert.Equal("GET", request.HttpMethod);
            Interlocked.Increment(ref profileReads);
            return request.Url!.AbsolutePath switch
            {
                var path when path == ownerPath => JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["id"] = 9,
                    ["qualityProfileId"] = 1,
                    [foreignId] = "fixture-owner"
                }),
                "/api/v1/qualityprofile" => "[]",
                _ => throw new InvalidOperationException(request.Url.AbsolutePath)
            };
        });
    }

    private static Task BlockReceiptCleanupAsync(TorrentarrDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_receipt_cleanup BEFORE DELETE ON torrentarr_maintenance_state
            WHEN OLD.Key LIKE '%|radarr-search' OR OLD.Key LIKE 'OTHER-ARR-SEARCH|%'
            BEGIN SELECT RAISE(ABORT, 'fixture receipt cleanup failure'); END
            """, ct);

    private static async Task AddCandidateAsync(TorrentarrDbContext db, string provider, CancellationToken ct)
    {
        switch (provider)
        {
            case "radarr": db.Movies.Add(new() { ArrInstance = "library", ArrId = 8, Title = "fixture" }); break;
            case "lidarr": db.Albums.Add(new() { ArrInstance = "library", ArrId = 8, Title = "fixture" }); break;
            case "readarr": db.Books.Add(new() { ArrInstance = "library", ArrId = 8, Title = "fixture" }); break;
        }
        await db.SaveChangesAsync(ct);
    }

    private static async Task AddRetryAsync(TorrentarrDbContext db, ArrInstanceConfig arr, string type, string hash, string action, CancellationToken ct)
    {
        db.SonarrSearchRetries.Add(new()
        {
            ArrInstance = "library",
            DownloadId = hash,
            ActionId = action,
            Server = ArrActivityTracking.ServerKey(arr),
            OwnerCategory = arr.Category,
            CandidatesJson = JsonSerializer.Serialize(new SearchCandidate[] { new() { ArrId = 8, Type = type, Reason = "Retry" } })
        });
        await db.SaveChangesAsync(ct);
    }

    private static SearchExecutor NewExecutor(TorrentarrDbContext db, TorrentarrConfig config, ReceiptClock clock, SearchSubmissionTiming? timing = null)
    {

        return new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db), null, timing ?? new())
        { Clock = clock };
    }

    private static async Task WithCommandServerAsync(string provider,
        Func<TorrentarrConfig, ArrInstanceConfig, Func<int>, CancellationToken, Task> test,
        Func<HttpListenerRequest, string>? profileResponse = null)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var config = new TorrentarrConfig();
        config.Settings.SearchLoopDelay = 1;
        var arr = new ArrInstanceConfig { Type = provider, URI = $"http://127.0.0.1:{port}", APIKey = "fixture", Category = "media" };
        config.ArrInstances["library"] = arr;
        var count = 0;
        var relay = Task.Run(async () =>
        {
            while (!deadline.IsCancellationRequested)
            {
                var ctx = await listener.GetContextAsync().WaitAsync(deadline.Token);
                var commandPath = provider == "radarr" ? "/api/v3/command" : "/api/v1/command";
                var payload = "[]";
                if (ctx.Request.Url!.AbsolutePath != commandPath)
                    payload = (profileResponse ?? throw new InvalidOperationException(ctx.Request.Url.AbsolutePath))(ctx.Request);
                else if (ctx.Request.HttpMethod == "POST")
                {
                    payload = JsonSerializer.Serialize(new { id = Interlocked.Increment(ref count) });
                    ctx.Response.StatusCode = 201;
                }
                else Assert.Equal("GET", ctx.Request.HttpMethod);
                ctx.Response.ContentType = "application/json";
                ctx.Response.Close(Encoding.UTF8.GetBytes(payload), true);
            }
        });
        try { await test(config, arr, () => Volatile.Read(ref count), deadline.Token); }
        finally
        {
            deadline.Cancel();
            try { await relay; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }

    private sealed class ReceiptClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => _scratch.Delete(true);
}

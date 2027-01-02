using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SearchItemRestTests
{
    private static async Task SeedDecisionsAsync(TorrentarrDbContext db, DateTimeOffset now,
        params (SearchDecision Row, SearchDecisionHistory.Decision Entry)[] decisions)
    {
        foreach (var (row, entry) in decisions)
        {
            row.Data = System.Text.Json.JsonSerializer.Serialize(entry);
            row.ObservedAt = now.ToUnixTimeSeconds();
            db.SearchDecisions.Add(row);
        }
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("completed", "[]", true)]
    [InlineData("completed-boundary", "[]", true)]
    [InlineData("completed-recent", "[]", false)]
    [InlineData("completed-late", "[]", false)]
    [InlineData("completed-retry", "[]", false)]
    [InlineData("pending", "[]", false)]
    [InlineData("failed", "[]", false)]
    [InlineData("completed", "[{}]", false)]
    [InlineData("completed", "[{\"eventType\":1,\"movieId\":1,\"date\":\"2026-11-21T11:10:00Z\",\"downloadId\":\"grab\"}]", false)]
    [InlineData("completed", "[{\"eventType\":1,\"movieId\":2,\"date\":\"2026-11-21T11:10:00Z\",\"downloadId\":\"other\"}]", true)]
    [InlineData("completed", "[{\"eventType\":1,\"movieId\":2,\"date\":\"2026-11-21T11:10:00Z\"}]", false)]
    public async Task OnlyReliableCompletedNoGrabStartsPersistedScopedRest(string outcome, string history, bool rests)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTimeOffset.Parse("2026-11-21T12:00:00Z");
        var arr = new ArrInstanceConfig
        {
            URI = "http://fixture",
            Type = "radarr",
            Search = new() { UnsuccessfulSearchRestMinutes = 60 }
        };
        var server = ArrActivityTracking.ServerKey(arr);
        var submitted = now.AddHours(-2).ToUnixTimeSeconds();
        var completed = now.AddMinutes(outcome switch { "completed-recent" => -28, "completed-boundary" => -30, "completed-late" => -46, _ => -40 }).ToUnixTimeSeconds();
        var operation = new ArrActivityOperation
        {
            Instance = "Radarr",
            Server = server,
            Type = arr.Type,
            CommandId = 7,
            SubmittedAt = submitted,
            ConfirmedAt = completed,
            Kind = "search",
            Outcome = outcome.StartsWith("completed") ? "completed" : outcome
        };
        db.ArrActivityOperations.Add(operation);
        db.ArrActivityOperations.Add(new()
        {
            Instance = operation.Instance,
            Server = server,
            Type = "sonarr",
            CommandId = operation.CommandId,
            Kind = "search",
            Outcome = "completed",
            SubmittedAt = submitted,
            ConfirmedAt = completed
        });
        await db.SaveChangesAsync();
        var decision = new SearchDecisionHistory.Decision(new(1, "Movie", null, null, null, null, outcome == "completed-retry" ? "Retry" : "Missing", "Movie"),
            "submitted", 7, submitted, server, "cycle", [1]);
        var row = new SearchDecision { Instance = "Radarr", Key = "submitted:cycle" };
        await SeedDecisionsAsync(db, now, (row, decision));
        var decisions = new List<(SearchDecision, SearchDecisionHistory.Decision?)> { (row, decision) };

        await SearchItemRest.ReconcileAsync(db, "Radarr", arr, decisions, JArray.Parse(history), now, default);
        // A restart or duplicate observation must keep the same expiry.
        await SearchItemRest.ReconcileAsync(db, "Radarr", arr, decisions, JArray.Parse(history), now.AddMinutes(1), default);
        await using var restarted = new TorrentarrDbContext(options);
        var observation = await SearchItemRest.ObserveAsync(restarted, "Radarr", arr, default);
        Assert.Equal(rests, observation.Hold(1, "Movie", 60, now.ToUnixTimeSeconds()) != null);
        Assert.Equal(rests, row.NoGrabAt.HasValue);
        Assert.Null(observation.Hold(2, "Movie", 60, now.ToUnixTimeSeconds()));
        Assert.Null(observation.Hold(1, "EpisodeSearch", 60, now.ToUnixTimeSeconds()));
        Assert.Null(observation.Hold(1, "Movie", 60, completed + SearchItemRest.ConfirmationSeconds + 3600));
        var unrelated = await SearchItemRest.ObserveAsync(restarted, "Other", arr, default);
        Assert.Null(unrelated.Hold(1, "Movie", 60, now.ToUnixTimeSeconds()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusedCommandIdWithSameSubmissionSecondRestAppliesOnlyToVerifiedIncarnation(bool competingLegacyDecision)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTimeOffset.UtcNow;
        var arr = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture", Search = new() { UnsuccessfulSearchRestMinutes = 60 } };
        var server = ArrActivityTracking.ServerKey(arr);
        var submitted = now.AddHours(-2).ToUnixTimeSeconds();
        db.ArrActivityOperations.AddRange(new ArrActivityOperation
        {
            Instance = "worker",
            Server = server,
            Type = arr.Type,
            Kind = "search",
            CommandId = 9,
            SubmissionId = "old",
            SubmittedAt = submitted,
            Outcome = "pending",
            ReusedCommandId = true,
            NativeQueuedAt = submitted,
            CommandName = "MoviesSearch"
        },
            new ArrActivityOperation
            {
                Instance = "worker",
                Server = server,
                Type = arr.Type,
                Kind = "search",
                CommandId = 9,
                SubmissionId = "new",
                SubmittedAt = submitted,
                Outcome = "completed",
                ConfirmedAt = now.AddMinutes(-40).ToUnixTimeSeconds(),
                ReusedCommandId = true,
                NativeQueuedAt = submitted + 2,
                CommandName = "MoviesSearch"
            });
        await db.SaveChangesAsync();
        SearchDecisionHistory.Decision Decide(int id, string? submission) => new(new(id, "Movie", null, null, null, null, "Missing", "Movie"),
            "submitted", 9, submitted, server, "cycle-" + id, [id], arr.Type, true, submission);
        var old = new SearchDecision { Instance = "worker", Key = "submitted:old" };
        var current = new SearchDecision { Instance = "worker", Key = "submitted:new" };
        var legacy = new SearchDecision { Instance = "worker", Key = "submitted:legacy" };
        var first = Decide(1, "old"); var second = Decide(2, "new"); var unbound = Decide(3, null);
        var rows = new List<(SearchDecision, SearchDecisionHistory.Decision)> { (old, first), (current, second) };
        if (competingLegacyDecision) rows.Add((legacy, unbound));
        await SeedDecisionsAsync(db, now, rows.ToArray());
        await SearchItemRest.ReconcileAsync(db, "worker", arr, rows.Select(row => (row.Item1, (SearchDecisionHistory.Decision?)row.Item2)).ToArray(), [], now, default);
        Assert.Null(old.NoGrabAt);
        if (competingLegacyDecision) Assert.Null(current.NoGrabAt); else Assert.NotNull(current.NoGrabAt);
        Assert.Null(legacy.NoGrabAt);
        var rest = await SearchItemRest.ObserveAsync(db, "worker", arr, default);
        Assert.Null(rest.Hold(1, "Movie", 60, now.ToUnixTimeSeconds()));
        if (competingLegacyDecision) Assert.Null(rest.Hold(2, "Movie", 60, now.ToUnixTimeSeconds()));
        else Assert.NotNull(rest.Hold(2, "Movie", 60, now.ToUnixTimeSeconds()));
        Assert.Null(rest.Hold(3, "Movie", 60, now.ToUnixTimeSeconds()));
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("canonical")]
    [InlineData("different")]
    public async Task NativeEndpointAliasFencesRestWithoutMixingDifferentServers(string mode)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        var now = DateTimeOffset.UtcNow;
        var arr = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture", Search = new() { UnsuccessfulSearchRestMinutes = 60 } };
        var server = ArrActivityTracking.ServerKey(arr);
        var alias = new ArrInstanceConfig { Type = "radarr", URI = mode == "canonical" ? "http://FIXTURE:80" : mode == "exact" ? arr.URI : "http://different", Category = "other" };
        var peers = new Dictionary<string, ArrInstanceConfig> { ["first"] = arr, ["second"] = alias }.ToArray();
        var sameServer = mode != "different";
        if (!sameServer) await ArrCommandIncarnation.ResolvePeerServerKeysAsync(db, alias, null, default);
        var submitted = now.AddHours(-2).ToUnixTimeSeconds();
        db.ArrActivityOperations.AddRange(new ArrActivityOperation
        {
            Instance = "first",
            Server = server,
            Type = arr.Type,
            Kind = "search",
            CommandId = 9,
            SubmissionId = "first",
            SubmittedAt = submitted,
            Outcome = "completed",
            ConfirmedAt = now.AddMinutes(-40).ToUnixTimeSeconds(),
            CommandName = "MoviesSearch"
        },
            new ArrActivityOperation
            {
                Instance = "second",
                Server = ArrActivityTracking.ServerKey(alias),
                Type = arr.Type,
                Kind = "search",
                CommandId = 9,
                SubmissionId = "second",
                SubmittedAt = submitted,
                CommandName = "MoviesSearch"
            });
        await db.SaveChangesAsync();
        var row = new SearchDecision { Instance = "first", Key = "submitted:alias" };
        var decision = new SearchDecisionHistory.Decision(new(7, "Movie", null, null, null, null, "Missing", "MoviesSearch"),
            "submitted", 9, submitted, server, "cycle", [7], arr.Type, true, "first");
        await SeedDecisionsAsync(db, now, (row, decision));
        await SearchItemRest.ReconcileAsync(db, "first", arr, [(row, decision)], [], now, default, peers: peers);
        if (sameServer) Assert.Null(row.NoGrabAt); else Assert.NotNull(row.NoGrabAt);
    }

    [Fact]
    public async Task LaterKnownSubmissionFencesOldCompletionWithoutPositiveNativeProof()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTimeOffset.UtcNow;
        var arr = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture", Search = new() { UnsuccessfulSearchRestMinutes = 60 } };
        var server = ArrActivityTracking.ServerKey(arr);
        var submitted = now.AddHours(-2).ToUnixTimeSeconds();
        db.ArrActivityOperations.Add(new()
        {
            Instance = "worker",
            Server = server,
            Type = arr.Type,
            Kind = "search",
            CommandId = 9,
            SubmissionId = "old",
            SubmittedAt = submitted,
            Outcome = "completed",
            ConfirmedAt = now.AddMinutes(-40).ToUnixTimeSeconds(),
            CommandName = "MoviesSearch"
        });
        db.WorkerHistory.Add(new()
        {
            Instance = "worker",
            Server = server,
            ArrType = arr.Type,
            Type = "search",
            Outcome = "submitted",
            CommandId = 9,
            SubmissionId = "new",
            SubmittedAt = submitted + 10,
            Timestamp = now,
            CommandName = "MoviesSearch"
        });
        await db.SaveChangesAsync();
        var decision = new SearchDecisionHistory.Decision(new(1, "Movie", null, null, null, null, "Missing", "Movie"),
            "submitted", 9, submitted, server, "cycle", [1], arr.Type, true, "old");
        var row = new SearchDecision { Instance = "worker", Key = "submitted:old" };
        await SeedDecisionsAsync(db, now, (row, decision));
        await SearchItemRest.ReconcileAsync(db, "worker", arr, [(row, decision)], [], now, default);
        await db.SaveChangesAsync();
        Assert.Null(row.NoGrabAt);
        Assert.True((await db.ArrActivityOperations.AsNoTracking().SingleAsync()).ReusedCommandId);
        Assert.Empty(await db.MaintenanceState.Where(row => row.Key.Contains("|search-rest:")).ToListAsync());
    }

    [Fact]
    public async Task LegacyPotentiallyTruncatedCoverageCannotProveAnUnsuccessfulSearch()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTimeOffset.UtcNow;
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = "http://fixture", Search = new() { UnsuccessfulSearchRestMinutes = 60 } };
        var server = ArrActivityTracking.ServerKey(arr);
        var submitted = now.AddHours(-2).ToUnixTimeSeconds();
        db.ArrActivityOperations.Add(new()
        {
            Instance = "worker",
            Type = arr.Type,
            Server = server,
            Kind = "search",
            CommandId = 1,
            SubmittedAt = submitted,
            ConfirmedAt = now.AddMinutes(-40).ToUnixTimeSeconds(),
            Outcome = "completed"
        });
        await db.SaveChangesAsync();
        var decision = new SearchDecisionHistory.Decision(new(1, "Episode", 1, null, null, null, "Missing", "SeriesSearch"),
            "submitted", 1, submitted, server, "cycle", Enumerable.Range(1, 1000).ToArray(), arr.Type);
        var row = new SearchDecision { Instance = "worker", Key = "submitted:legacy" };
        await SeedDecisionsAsync(db, now, (row, decision));
        await SearchItemRest.ReconcileAsync(db, "worker", arr, [(row, decision)], [], now, default);
        Assert.Null(row.NoGrabAt);
        Assert.Empty(await db.MaintenanceState.Where(row => row.Key.Contains("|search-rest:")).ToListAsync());
        Assert.False(SearchDecisionHistory.HasCompleteCoverage(decision));
        Assert.True(SearchDecisionHistory.HasCompleteCoverage(decision with { CompleteCoverage = true }));
    }

    private sealed class ConcurrentRegistration(string connectionString, string server, long submitted) : DbCommandInterceptor
    {
        public bool Attempted { get; private set; }
        public bool Blocked { get; private set; }
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Attempted && command.CommandText.Contains("UPDATE torrentarr_search_decisions SET NoGrabAt", StringComparison.Ordinal))
            {
                Attempted = true;
                await using var other = new SqliteConnection(connectionString);
                await other.OpenAsync(cancellationToken);
                await using var insert = other.CreateCommand();
                insert.CommandText = """
                    INSERT INTO torrentarr_arr_operations (Instance,Server,Type,CommandId,Kind,ClientInstance,DownloadId,SubmittedAt,Outcome,SubmissionId,ReusedCommandId)
                    VALUES ('worker',$server,'radarr',9,'search','','',$submitted,'pending','new',1)
                    """;
                insert.Parameters.AddWithValue("$server", server); insert.Parameters.AddWithValue("$submitted", submitted + 10);
                insert.CommandTimeout = 1;
                try { await insert.ExecuteNonQueryAsync(cancellationToken); }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) { Blocked = true; }
            }
            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestProofAndDecisionMarkerAreAtomicAgainstConcurrentRegistrationAndWriteFailure(bool rejectRest)
    {
        var path = Path.Combine(Path.GetTempPath(), "torrentarr-search-rest-" + Guid.NewGuid().ToString("N") + ".db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 1 }.ToString();
        var now = DateTimeOffset.UtcNow;
        var arr = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture", Search = new() { UnsuccessfulSearchRestMinutes = 60 } };
        var server = ArrActivityTracking.ServerKey(arr);
        var submitted = now.AddHours(-2).ToUnixTimeSeconds();
        var interceptor = new ConcurrentRegistration(connectionString, server, submitted);
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).AddInterceptors(interceptor).Options;
        try
        {
            await using var db = new TorrentarrDbContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            db.ArrActivityOperations.Add(new()
            {
                Instance = "worker",
                Server = server,
                Type = arr.Type,
                Kind = "search",
                CommandId = 9,
                SubmissionId = "old",
                SubmittedAt = submitted,
                Outcome = "completed",
                ConfirmedAt = now.AddMinutes(-40).ToUnixTimeSeconds(),
                CommandName = "MoviesSearch"
            });
            await db.SaveChangesAsync();
            var decision = new SearchDecisionHistory.Decision(new(1, "Movie", null, null, null, null, "Missing", "Movie"),
                "submitted", 9, submitted, server, "cycle", [1], arr.Type, true, "old");
            var row = new SearchDecision { Instance = "worker", Key = "submitted:old" };
            await SeedDecisionsAsync(db, now, (row, decision));
            if (rejectRest)
            {
                db.Database.ExecuteSqlRaw("""
                    CREATE TRIGGER reject_rest BEFORE INSERT ON torrentarr_maintenance_state
                    WHEN NEW.Key LIKE '%|search-rest:%' BEGIN SELECT RAISE(ABORT, 'fixture rest failure'); END
                    """);
                await Assert.ThrowsAsync<SqliteException>(() => SearchItemRest.ReconcileAsync(db, "worker", arr, [(row, decision)], [], now, default));
            }
            else await SearchItemRest.ReconcileAsync(db, "worker", arr, [(row, decision)], [], now, default);
            Assert.True(interceptor.Attempted);
            Assert.True(interceptor.Blocked, "a competing writer cannot register between proof and rest commit");
            Assert.Equal(!rejectRest, row.NoGrabAt.HasValue);
            Assert.Equal(!rejectRest, (await db.SearchDecisions.AsNoTracking().SingleAsync()).NoGrabAt.HasValue);
            Assert.Equal(rejectRest ? 0 : 1, await db.MaintenanceState.CountAsync(row => row.Key.Contains("|search-rest:")));
            Assert.Equal(1, await db.ArrActivityOperations.CountAsync());
        }
        finally
        {
            File.Delete(path); File.Delete(path + "-wal"); File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task UnavailableStorageDefersOnlyWhenRestIsEnabled()
    {
        var arr = new ArrInstanceConfig { Search = new() { UnsuccessfulSearchRestMinutes = 60 } };
        var unavailable = await SearchItemRest.ObserveAsync(null, "Radarr", arr, default);
        Assert.Contains("unavailable", unavailable.Hold(1, "Movie", 60, 0));
        Assert.Null(unavailable.Hold(1, "Movie", 0, 0));
    }
}

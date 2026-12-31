using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Endpoints;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SearchDecisionHistoryTests
{
    [Fact]
    public void GrabEvidenceRequiresMatchingMediaAndARealDatedGrab()
    {
        var now = DateTimeOffset.Parse("2026-11-17T12:00:00Z");
        var decision = new SearchDecisionHistory.Decision(
            new(1, "Episode", 4, 1, null, null, "Missing", "SeasonSearch"),
            "submitted", 17, now.AddMinutes(-2).ToUnixTimeSeconds(), "server", "cycle", [1, 2]);
        var history = JArray.Parse("""
            [
                {"eventType":"grabbed","episodeId":2,"date":"2026-11-17T11:57:00Z","downloadId":"old"},
                {"eventType":"grabbed","episodeId":3,"date":"2026-11-17T11:59:00Z","downloadId":"wrong"},
                {"eventType":"downloadFolderImported","episodeId":2,"date":"2026-11-17T11:59:00Z","downloadId":"import"},
                {"eventType":"grabbed","episodeId":2,"date":"2026-11-17T11:59:00Z"}
            ]
            """);
        Assert.Null(ArrActivityCollector.FindSearchGrab(decision, history, now));
        history.Add(JObject.Parse("""{"eventType":1,"episodeId":2,"date":"2026-11-17T11:59:00Z","downloadId":"grab"}"""));
        Assert.Equal(now.AddMinutes(-1).ToUnixTimeSeconds(), ArrActivityCollector.FindSearchGrab(decision, history, now));
    }

    [Fact]
    public async Task SearchHistoryDoesNotRelabelOldArrTypeAtTheSameEndpoint()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var now = TimeProvider.System.GetUtcNow();
        var current = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture" };
        var server = ArrActivityTracking.ServerKey(current);
        foreach (var type in new[] { "Episode", "Movie" })
        {
            var decision = new SearchDecisionHistory.Decision(new(1, type, null, null, null, null, "Missing", type),
                "submitted", 1, now.ToUnixTimeSeconds(), server, type, [1]);
            db.SearchDecisions.Add(new()
            {
                Instance = "worker",
                Key = "submitted:" + type,
                ObservedAt = now.ToUnixTimeSeconds(),
                Data = JsonSerializer.Serialize(decision)
            });
        }
        await db.SaveChangesAsync();
        var result = JsonSerializer.SerializeToElement(await SearchDecisionEndpoints.ReadAsync("worker", current, db, TimeProvider.System, default));
        var entries = result.GetProperty("history").EnumerateArray().ToArray();
        Assert.Single(entries);
        Assert.Equal("Movie", entries[0].GetProperty("Item").GetProperty("Type").GetString());
    }

    [Fact]
    public async Task SearchHistoryAppliesDisplayLimitAfterMatchingSource()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var current = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture-a" };
        var other = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture-b" };
        var now = TimeProvider.System.GetUtcNow().ToUnixTimeSeconds();
        var server = ArrActivityTracking.ServerKey(current);
        var otherServer = ArrActivityTracking.ServerKey(other);
        for (var i = 0; i < SearchDecisionHistory.MaxHistory; i++)
        {
            var type = i % 2 == 0 ? "Movie" : "Episode";
            var decision = new SearchDecisionHistory.Decision(new(i + 1, type, null, null, null, null, "Missing", type),
                "submitted", i + 1, now, type == "Movie" ? otherServer : server, $"other-{i}", [i + 1]);
            db.SearchDecisions.Add(new()
            {
                Instance = "worker",
                Key = $"submitted:other-{i}",
                ObservedAt = now,
                Data = JsonSerializer.Serialize(decision)
            });
        }
        var pending = new SearchDecisionHistory.Decision(new(42, "Movie", null, null, null, null, "Missing", "Movie"),
            "submitted", 42, now - 60, server, "pending", [42]);
        db.SearchDecisions.Add(new()
        {
            Instance = "worker",
            Key = "submitted:pending",
            ObservedAt = now - 60,
            Data = JsonSerializer.Serialize(pending)
        });
        await db.SaveChangesAsync();

        var result = JsonSerializer.SerializeToElement(await SearchDecisionEndpoints.ReadAsync("worker", current, db, TimeProvider.System, default));
        var entry = Assert.Single(result.GetProperty("history").EnumerateArray());
        Assert.Equal("pending", entry.GetProperty("CycleId").GetString());

        db.SearchDecisions.Add(new()
        {
            Instance = "worker",
            Key = "unreadable",
            ObservedAt = now + 1,
            Data = "incomplete"
        });
        for (var i = 0; i < SearchDecisionHistory.MaxHistory + 1; i++)
        {
            var decision = pending with { CycleId = $"current-{i}" };
            db.SearchDecisions.Add(new()
            {
                Instance = "worker",
                Key = $"submitted:current-{i}",
                ObservedAt = now + i + 2,
                Data = JsonSerializer.Serialize(decision)
            });
        }
        await db.SaveChangesAsync();
        result = JsonSerializer.SerializeToElement(await SearchDecisionEndpoints.ReadAsync("worker", current, db, TimeProvider.System, default));
        var entries = result.GetProperty("history").EnumerateArray().ToArray();
        Assert.Equal(SearchDecisionHistory.MaxHistory, entries.Length);
        Assert.Equal($"current-{SearchDecisionHistory.MaxHistory}", entries[0].GetProperty("CycleId").GetString());
        Assert.Equal("current-1", entries[^1].GetProperty("CycleId").GetString());
    }

    [Fact]
    public async Task RepointedSearchDecisionCoalescingKeepsSourceOccurrenceCountsIndependent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var first = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture-a" };
        var second = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture-b" };
        var candidate = new SearchCandidate { ArrId = 42, Type = "Movie", Reason = "Missing" };
        var plan = new SonarrSearchPlan(candidate, "", [candidate], 1, 1);
        var original = new SearchDecisionHistory(db, NullLogger.Instance, "worker", first, TimeProvider.System);
        var replacement = new SearchDecisionHistory(db, NullLogger.Instance, "worker", second, TimeProvider.System);
        for (var i = 0; i < 3; i++)
            await original.RecordAsync(plan, "command limit", "cycle", default);
        await replacement.RecordAsync(plan, "command limit", "cycle", default);
        var entries = await db.SearchDecisions.AsNoTracking().ToListAsync();
        Assert.Equal(2, entries.Count);
        foreach (var (config, count) in new[] { (first, 3), (second, 1) })
        {
            var response = JsonSerializer.SerializeToElement(await SearchDecisionEndpoints.ReadAsync("worker", config, db, TimeProvider.System, default));
            var row = Assert.Single(response.GetProperty("history").EnumerateArray());
            Assert.Equal(count, row.GetProperty("Occurrences").GetInt32());
        }
    }

    [Fact]
    public async Task SourceScopedHistoryPreservesLegacyRowsAndSameCycleSubmissions()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var first = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture-a" };
        var second = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture-b" };
        var candidate = new SearchCandidate { ArrId = 42, Type = "Movie", Reason = "Missing" };
        var plan = new SonarrSearchPlan(candidate, "", [candidate], 1, 1);
        var now = TimeProvider.System.GetUtcNow().ToUnixTimeSeconds();
        var legacy = new SearchDecisionHistory.Decision(new(42, "Movie", null, null, null, null, "Missing", "Movie"),
            "command limit", null, null, ArrActivityTracking.ServerKey(first), "legacy", []);
        const string legacyKey = "decision:Movie:42:::Movie:Missing:command limit";
        db.SearchDecisions.Add(new() { Instance = "worker", Key = legacyKey, ObservedAt = now, Occurrences = 5, Data = JsonSerializer.Serialize(legacy) });
        await db.SaveChangesAsync();

        var original = new SearchDecisionHistory(db, NullLogger.Instance, "worker", first, TimeProvider.System);
        var replacement = new SearchDecisionHistory(db, NullLogger.Instance, "worker", second, TimeProvider.System);
        await replacement.RecordAsync(plan, "command limit", "cycle", default);
        await original.RecordAsync(plan, "submitted", "shared-cycle", default, 1, now);
        await replacement.RecordAsync(plan, "submitted", "shared-cycle", default, 1, now);
        var rows = await db.SearchDecisions.AsNoTracking().ToListAsync();
        Assert.Equal(4, rows.Count);
        Assert.Equal(5, rows.Single(r => r.Key == legacyKey).Occurrences);
        Assert.Equal(2, rows.Count(r => r.Key.StartsWith("submitted:")));
        var response = JsonSerializer.SerializeToElement(await SearchDecisionEndpoints.ReadAsync("worker", second, db, TimeProvider.System, default));
        Assert.Equal(2, response.GetProperty("history").GetArrayLength());
        Assert.All(response.GetProperty("history").EnumerateArray(), row => Assert.Equal(1, row.GetProperty("Occurrences").GetInt32()));
    }

    [Fact]
    public async Task LargeSeriesSearchPersistsAllCoveredEpisodesAndMatchesFinalGrab()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = "http://fixture" };
        var now = TimeProvider.System.GetUtcNow();
        var covered = Enumerable.Range(1, 1001).Select(id => new SearchCandidate
        {
            ArrId = id,
            Type = "Episode",
            Reason = "Missing",
            SeriesId = 1
        }).ToArray();
        var plan = new SonarrSearchPlan(covered[0], "SeriesSearch", covered.ToList(), covered.Length, covered.Length);
        var history = new SearchDecisionHistory(db, NullLogger.Instance, "worker", arr, TimeProvider.System);
        await history.RecordAsync(plan, "submitted", "cycle", default, 42, now.AddMinutes(-5).ToUnixTimeSeconds());
        var row = await db.SearchDecisions.AsNoTracking().SingleAsync();
        var decision = JsonSerializer.Deserialize<SearchDecisionHistory.Decision>(row.Data)!;
        Assert.Equal(1001, decision.CoveredIds.Length);
        Assert.True(SearchDecisionHistory.HasCompleteCoverage(decision));
        var grabAt = now.AddMinutes(-1);
        var grabs = new JArray(new JObject
        {
            ["eventType"] = "grabbed",
            ["episodeId"] = 1001,
            ["date"] = grabAt.ToString("O"),
            ["downloadId"] = "fixture"
        });
        Assert.Equal(grabAt.ToUnixTimeSeconds(), ArrActivityCollector.FindSearchGrab(decision, grabs, now));
    }

    [Fact]
    public async Task RecordingPrunesOldAndExcessDecisionsExceptUnreconciledSubmissions()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var now = TimeProvider.System.GetUtcNow().ToUnixTimeSeconds();
        db.SearchDecisions.AddRange(Enumerable.Range(1, SearchDecisionHistory.MaxHistory).Select(age =>
            new SearchDecision { Instance = "Radarr", Key = $"fresh:{age}", ObservedAt = now - age }));
        db.SearchDecisions.AddRange(
            new() { Instance = "Radarr", Key = "submitted:pending", ObservedAt = now - 3600 },
            new() { Instance = "Radarr", Key = "submitted:reconciled", ObservedAt = now - 3600, NoGrabAt = now - 1800 },
            new() { Instance = "Radarr", Key = "expired", ObservedAt = now - SearchDecisionHistory.RetentionSeconds - 1 },
            new() { Instance = "Other", Key = "untouched", ObservedAt = now - SearchDecisionHistory.RetentionSeconds - 1 });
        await db.SaveChangesAsync();

        var history = new SearchDecisionHistory(db, NullLogger.Instance, "Radarr", new() { URI = "http://fixture", Search = { UnsuccessfulSearchRestMinutes = 60 } }, TimeProvider.System);
        var candidate = new SearchCandidate { ArrId = 1000, Type = "Movie", Reason = "Missing" };
        await history.RecordAsync(new(candidate, "", [candidate], 1, 1), "command limit", "cycle", default);

        var retained = await db.SearchDecisions.AsNoTracking().Where(row => row.Instance == "Radarr").ToListAsync();
        Assert.Equal(SearchDecisionHistory.MaxHistory + 1, retained.Count);
        Assert.DoesNotContain(retained, row => row.Key is "expired" or "submitted:reconciled" || row.Key == $"fresh:{SearchDecisionHistory.MaxHistory}");
        Assert.Contains(retained, row => row.Key == "submitted:pending");
        Assert.Contains(retained, row => row.Key.StartsWith("decision:"));
        Assert.True(await db.SearchDecisions.AsNoTracking().AnyAsync(row => row.Instance == "Other" && row.Key == "untouched"));
    }

    [Fact]
    public async Task PreviewDefersSeasonSearchWhenAnyCoveredEpisodeIsOnCooldown()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var arr = new ArrInstanceConfig { Type = "sonarr", Search = { RecentGrabCooldownMinutes = 30 } };
        var now = TimeProvider.System.GetUtcNow().ToUnixTimeSeconds();
        var trigger = new SearchCandidate { ArrId = 1, Type = "Episode", SeriesId = 4, SeasonNumber = 1 };
        var covered = new SearchCandidate { ArrId = 2, Type = "Episode", SeriesId = 4, SeasonNumber = 1 };
        var plan = new SonarrSearchPlan(trigger, "SeasonSearch", [trigger, covered], 2, 2);

        var response = JsonSerializer.SerializeToElement(await SearchDecisionEndpoints.ReadAsync(
            "Sonarr", arr, db, TimeProvider.System, default,
            _ => Task.FromResult(new SearchPacingObservation(null, new Dictionary<int, long> { [2] = now })),
            _ => Task.FromResult<(long, int, SonarrSearchPlan[])?>((now, 1, [plan]))),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var preview = response.GetProperty("preview");
        Assert.Empty(preview.GetProperty("items").EnumerateArray());
        var deferred = Assert.Single(preview.GetProperty("deferred").EnumerateArray());
        Assert.StartsWith("Recent grab cooldown", deferred.GetProperty("reason").GetString());
        Assert.Equal(1, deferred.GetProperty("item").GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task PreviewReadsDurableCursorWithoutSeparateYearProjection()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { URI = "http://localhost:7878", Managed = true, Type = "radarr", Category = "movies" };
        arr.Search.SearchByYear = true;
        arr.Search.SearchMissing = true;
        config.ArrInstances["Radarr"] = arr;
        var cursor = new SearchYearCursor();
        Assert.Equal(2000, cursor.CurrentYear(db, "Radarr", arr, [2000, 2010]));
        Assert.True(cursor.CompletePass(db, "Radarr", true));
        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        var media = new ArrMediaService(NullLogger<ArrMediaService>.Instance, db, config, executor,
            new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db));
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Radarr"),
            new SearchCatalogState(ArrActivityTracking.ServerKey(arr), arr.Category, 1, true, "fixture"));
        db.Movies.AddRange(new() { ArrInstance = "Radarr", ArrId = 1, Monitored = true, Reason = "Missing", Year = 2000 },
            new() { ArrInstance = "Radarr", ArrId = 2, Monitored = true, Reason = "Missing", Year = 2010 });
        await db.SaveChangesAsync();
        var preview = await media.PreviewCurrentAsync("Radarr", arr, default);
        Assert.NotNull(preview);
        Assert.Equal(2, Assert.Single(preview.Value.Plans).Trigger.ArrId);
    }

    [Fact]
    public async Task PreviewReadsCurrentCatalogAndDoesNotMutateHistory()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var arr = new ArrInstanceConfig { URI = "http://localhost:7878", Managed = true, Type = "radarr" };
        var clock = TimeProvider.System;
        var history = new SearchDecisionHistory(db, NullLogger.Instance, "Radarr", arr, clock);
        var unrelated = new SearchDecisionHistory(db, NullLogger.Instance, "Other", arr, clock);
        static SonarrSearchPlan Plan(int id, string reason)
        {
            var candidate = new SearchCandidate { ArrId = id, Reason = reason, Type = "Movie", Title = "private title" };
            return new(candidate, "", [candidate], 1, 1);
        }
        var missing = Plan(1, "Missing");
        var upgrade = Plan(2, "Upgrade");
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr"] = arr;
        arr.Category = "movies";
        arr.Search.SearchByYear = false;
        arr.Search.QualityUnmetSearch = true;

        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db));
        var media = new ArrMediaService(NullLogger<ArrMediaService>.Instance, db, config, executor,
            new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db));
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Radarr"),
            new SearchCatalogState(ArrActivityTracking.ServerKey(arr), arr.Category, clock.GetUtcNow().ToUnixTimeSeconds(), true, "fixture"));
        db.Movies.AddRange(
            new() { ArrInstance = "Radarr", ArrId = 1, Monitored = true, Reason = "Missing", Year = 2000 },
            new()
            {
                ArrInstance = "Radarr",
                ArrId = 2,
                Monitored = true,
                HasFile = true,
                QualityMet = false,
                CustomFormatMet = true,
                Reason = "Quality",
                Year = 2010
            });
        await db.SaveChangesAsync();
        await history.RecordAsync(upgrade, "command limit", "skip-a", default);
        await history.RecordAsync(upgrade, "command limit", "skip-b", default);
        await unrelated.RecordAsync(Plan(3, "Missing"), "command limit", "skip-other", default);

        async Task<JsonElement> ReadAsync() => JsonSerializer.SerializeToElement(
            await SearchDecisionEndpoints.ReadAsync("Radarr", arr, db, clock, default,
                plan: token => media.PreviewCurrentAsync("Radarr", arr, token)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var snapshot = await ReadAsync();
        Assert.Equal(new[] { 1, 2 }, snapshot.GetProperty("preview").GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetInt32()));
        Assert.Equal(2, snapshot.GetProperty("preview").GetProperty("candidateCount").GetInt32());
        Assert.Equal("Quality", snapshot.GetProperty("preview").GetProperty("items")[1].GetProperty("reason").GetString());
        var skip = Assert.Single(snapshot.GetProperty("history").EnumerateArray());
        Assert.Equal(2, skip.GetProperty("occurrences").GetInt32());
        Assert.Equal("Upgrade", skip.GetProperty("item").GetProperty("reason").GetString());

        var submitted = clock.GetUtcNow().ToUnixTimeSeconds();
        await history.RecordAsync(missing, "submitted", "sent", default, 17, submitted);
        await db.Movies.Where(movie => movie.ArrId == 1).ExecuteUpdateAsync(update => update.SetProperty(movie => movie.Searched, true));
        snapshot = await ReadAsync();
        Assert.Equal(2, Assert.Single(snapshot.GetProperty("preview").GetProperty("items").EnumerateArray()).GetProperty("id").GetInt32());
        var send = snapshot.GetProperty("history").EnumerateArray().Single(item => item.GetProperty("outcome").GetString() == "submitted");
        Assert.Equal(JsonValueKind.Null, send.GetProperty("completedAt").ValueKind);
        Assert.DoesNotContain("private title", snapshot.GetRawText());

        db.ArrActivityOperations.Add(new()
        {
            Instance = "Radarr",
            Server = ArrActivityTracking.ServerKey(arr),
            Type = arr.Type,
            CommandId = 17,
            Outcome = "completed",
            Kind = "search",
            SubmittedAt = submitted,
            ConfirmedAt = submitted + 1
        });
        db.ArrActivityOperations.Add(new()
        {
            Instance = "Radarr",
            Server = ArrActivityTracking.ServerKey(arr),
            Type = "sonarr",
            CommandId = 17,
            Outcome = "completed",
            Kind = "search",
            SubmittedAt = submitted,
            ConfirmedAt = submitted + 2
        });
        await db.SaveChangesAsync();
        snapshot = await ReadAsync();
        send = snapshot.GetProperty("history").EnumerateArray().Single(item => item.GetProperty("outcome").GetString() == "submitted");
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(submitted + 1), send.GetProperty("completedAt").GetDateTimeOffset());
        Assert.Equal(3, await db.SearchDecisions.CountAsync());

        arr.Search.ActiveDownloadCeiling = 2;
        var paced = JsonSerializer.SerializeToElement(await SearchDecisionEndpoints.ReadAsync(
            "Radarr", arr, db, clock, default, _ => Task.FromResult(new SearchPacingObservation(2, null)),
            token => media.PreviewCurrentAsync("Radarr", arr, token)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Empty(paced.GetProperty("preview").GetProperty("items").EnumerateArray());
        Assert.Equal("Active-download ceiling reached (2/2)",
            Assert.Single(paced.GetProperty("preview").GetProperty("deferred").EnumerateArray()).GetProperty("reason").GetString());
        Assert.Equal(3, await db.SearchDecisions.CountAsync());
        arr.URI = "http://different:7878";
        Assert.Equal(JsonValueKind.Null, (await ReadAsync()).GetProperty("preview").ValueKind);
    }
}

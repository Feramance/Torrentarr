using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class SonarrEpisodeMetadataRecoveryTests
{
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "foreign-series")]
    [InlineData(true, "foreign-id")]
    [InlineData(true, "duplicate")]
    [InlineData(true, "bad-quality")]
    [InlineData(true, "bad-score")]
    public async Task IsolatedBadFilePreservesOtherMetadataAndMissingSearches(bool expandedFails, string? malformed)
    {
        await using var api = new SonarrFixture(1, 3) { ExpandedFails = expandedFails, Malformed = malformed };
        await using var db = await OpenDb();
        var (sync, config, issues) = Sync(api, db);

        api.Healed = true;
        await sync.SyncAsync("Sonarr");
        var installed = await db.Episodes.AsNoTracking().Where(ep => ep.HasFile).ToListAsync();
        installed.Should().HaveCount(3).And.OnlyContain(ep => ep.CustomFormatScore == 23 && ep.Reason != SonarrSearchScope.FileMetadataUnavailable);
        db.ChangeTracker.Clear();

        api.Healed = false;
        api.BatchRequests.Clear();
        await sync.SyncAsync("Sonarr");
        installed = await db.Episodes.AsNoTracking().Where(ep => ep.HasFile).OrderBy(ep => ep.ArrId).ToListAsync();
        installed.Select(ep => ep.Reason == SonarrSearchScope.FileMetadataUnavailable).Should().Equal(false, true, false);
        installed.Select(ep => ep.CustomFormatScore).Should().Equal(42, 23, 42); // Middle score is stale, never used for search.
        api.BatchRequests.Count.Should().Be(malformed != null ? 1 : 5);
        var episodes = await db.Episodes.AsNoTracking().ToListAsync();
        SonarrSearchScope.Candidates(episodes, config.Search, DateTime.UtcNow).Should().ContainSingle()
            .Which.Reason.Should().Be("Missing");
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.sync.episode-file-metadata"
            && r.Evidence!.Detail!.Contains(": 1.")), It.IsAny<CancellationToken>()), Times.Once());
        db.ChangeTracker.Clear();

        api.Healed = true;
        await sync.SyncAsync("Sonarr");
        (await db.Episodes.AsNoTracking().Where(ep => ep.HasFile).ToListAsync()).Should()
            .OnlyContain(ep => ep.Reason != SonarrSearchScope.FileMetadataUnavailable && ep.CustomFormatScore == 23);
        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.sync.episode-file-metadata"),
            It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task AllBrokenFilesBoundExtraGetsAndRotateAcrossSeriesAndFileIds()
    {
        await using var api = new SonarrFixture(2, 20) { ExpandedFails = true, AllBroken = true };
        await using var db = await OpenDb();
        var (sync, _, issues) = Sync(api, db);
        var firstIds = new List<int[]>();
        var lastIsolatedInFirstSeries = 0;
        for (var pass = 0; pass < 3; pass++)
        {
            api.BatchRequests.Clear();
            var bulkBefore = api.BulkRequests;
            await sync.SyncAsync("Sonarr");
            (api.BulkRequests - bulkBefore).Should().Be(2, "each failed bulk reads only once per series");
            api.BatchRequests.Should().HaveCount(SonarrEpisodeMetadataRecovery.RequestLimit);
            firstIds.Add(api.BatchRequests.First());
            if (pass == 0)
                lastIsolatedInFirstSeries = api.BatchRequests.Last(batch => batch.Length == 1).Single();
            db.ChangeTracker.Clear();
        }
        firstIds[0].Should().Equal(Enumerable.Range(101, 20));
        firstIds[1].Should().Equal(Enumerable.Range(201, 20));
        firstIds[2].First().Should().Be(lastIsolatedInFirstSeries + 1);
        (await db.Episodes.AsNoTracking().Where(ep => ep.HasFile).ToListAsync()).Should().HaveCount(40)
            .And.OnlyContain(ep => ep.CustomFormatScore == null && ep.Reason == SonarrSearchScope.FileMetadataUnavailable);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.sync.episode-file-metadata"),
            It.IsAny<CancellationToken>()), Times.Exactly(3));
        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.sync.episode-file-metadata"),
            It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    private static async Task<TorrentarrDbContext> OpenDb()
    {
        var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private static (ArrSyncService Service, ArrInstanceConfig Arr, Mock<IOperationalIssueReporter> Issues) Sync(SonarrFixture api, TorrentarrDbContext db)
    {
        var config = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = "sonarr", URI = api.Url, Category = "tv", APIKey = "fixture" };
        arr.Search.SearchMissing = true;
        config.ArrInstances["Sonarr"] = arr;
        var issues = new Mock<IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, new DatabaseRestartCoordinator(), null, null, issues.Object);
        return (sync, arr, issues);
    }

    private sealed class SonarrFixture : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _loop;
        private readonly int _seriesCount;
        private readonly int _installedPerSeries;
        private volatile bool _stopping;
        public string Url { get; }
        public bool ExpandedFails { get; init; }
        public string? Malformed { get; init; }
        public bool AllBroken { get; init; }
        public volatile bool Healed;
        public int BulkRequests;
        public ConcurrentQueue<int[]> BatchRequests { get; } = new();

        public SonarrFixture(int seriesCount, int installedPerSeries)
        {
            _seriesCount = seriesCount;
            _installedPerSeries = installedPerSeries;
            _listener = LoopbackHttpListener.Start(out var port);
            Url = $"http://127.0.0.1:{port}";
            _loop = ListenAsync();
        }

        private async Task ListenAsync()
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception ex) when (_stopping && ex is HttpListenerException or ObjectDisposedException) { return; }
                var path = ctx.Request.Url!.AbsolutePath;
                var (status, json) = Read(path, ctx.Request);
                var body = Encoding.UTF8.GetBytes(json);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = body.Length;
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        }

        private (int Status, string Json) Read(string path, HttpListenerRequest request)
        {
            if (request.HttpMethod != "GET") return (405, "{}");
            if (path == "/api") return (200, """{"current":"v3"}""");
            if (path.EndsWith("/system/status", StringComparison.Ordinal)) return (200, """{"version":"4.0.20.3014"}""");
            if (path.EndsWith("/qualityprofile", StringComparison.Ordinal)) return (200, """[{"id":1,"name":"Fixture","minCustomFormatScore":10}]""");
            if (path.EndsWith("/series", StringComparison.Ordinal))
                return (200, JsonSerializer.Serialize(Enumerable.Range(1, _seriesCount)
                    .Select(id => new { id, tvdbId = id, qualityProfileId = 1, title = "Fixture", monitored = true })));
            if (path.EndsWith("/episode", StringComparison.Ordinal) && int.TryParse(request.QueryString["seriesId"], out var series))
            {
                var expanded = request.QueryString["includeEpisodeFile"] == "true";
                if (expanded && ExpandedFails) return (500, "{}");
                var items = new JArray();
                for (var i = 1; i <= _installedPerSeries + 1; i++)
                {
                    var hasFile = i <= _installedPerSeries;
                    var id = series * 100 + i;
                    var row = new JObject
                    {
                        ["id"] = id,
                        ["seriesId"] = series,
                        ["seasonNumber"] = 1,
                        ["episodeNumber"] = i,
                        ["airDateUtc"] = "2020-01-01T00:00:00Z",
                        ["hasFile"] = hasFile,
                        ["monitored"] = true
                    };
                    if (hasFile)
                    {
                        row["episodeFileId"] = id;
                        if (expanded) row["episodeFile"] = new JObject { ["id"] = id }; // HTTP 200 yet incomplete expansion.
                    }
                    items.Add(row);
                }
                return (200, items.ToString());
            }
            if (path.EndsWith("/episodefile", StringComparison.Ordinal))
            {
                var ids = request.QueryString.GetValues("episodeFileIds")?.Select(int.Parse).ToArray();
                if (ids == null)
                {
                    Interlocked.Increment(ref BulkRequests);
                    return (500, "{}");
                }
                BatchRequests.Enqueue(ids);
                if (AllBroken || !Healed && Malformed == null && ids.Contains(102)) return (500, "{}");
                var rows = new JArray(ids.Select(id =>
                {
                    var row = new JObject
                    {
                        ["id"] = id,
                        ["seriesId"] = id / 100,
                        ["quality"] = new JObject { ["quality"] = new JObject { ["id"] = 1 } },
                        ["qualityCutoffNotMet"] = false,
                        ["customFormatScore"] = Healed ? 23 : 42,
                        ["customFormats"] = new JArray()
                    };
                    if (!Healed && id == 102)
                        switch (Malformed)
                        {
                            case "foreign-series": row["seriesId"] = 2; break;
                            case "foreign-id": row["id"] = 9999; break;
                            case "bad-quality": row["quality"] = "unknown"; break;
                            case "bad-score": row["customFormatScore"] = "42"; break;
                        }
                    return row;
                }));
                if (!Healed && Malformed == "duplicate" && ids.Contains(102))
                    rows.Add(rows.Single(row => row["id"]!.Value<int>() == 102).DeepClone());
                return (200, rows.ToString());
            }
            return (404, "{}");
        }

        public async ValueTask DisposeAsync()
        {
            _stopping = true;
            _listener.Close();
            await _loop;
        }
    }
}

using System.Net;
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

public sealed class ArrCatalogInventoryResponseTests
{
    private static readonly (string Path, string Row)[] Catalogs =
    [
        ("movie", """{"id":11,"tmdbId":21,"hasFile":false,"monitored":true,"qualityProfileId":1}"""), ("series", """{"id":11,"tvdbId":21,"monitored":true,"qualityProfileId":1}"""),
        ("artist", """{"id":11,"monitored":true,"qualityProfileId":1}"""), ("album", """{"id":11,"artistId":1,"foreignAlbumId":"one","monitored":true}"""),
        ("author", """{"id":11,"monitored":true,"qualityProfileId":1}"""), ("book", """{"id":11,"authorId":1,"foreignBookId":"one","monitored":true}"""),
        ("episode", """{"id":11,"seriesId":1,"hasFile":false,"monitored":true,"seasonNumber":1}"""), ("track", """{"id":11,"albumId":1,"artistId":1}""")
    ];

    public static IEnumerable<object[]> InvalidCatalogs()
    {
        foreach (var (path, row) in Catalogs)
            foreach (var body in new[] { "", "null", "{}", "[{}]", "[null]", $"[{row},{{}}]", $"[{row},{row}]",
                $"[{row.Replace("\"id\":11", "\"id\":\"11\"")}]", $"[{row.Replace("\"id\":11", "\"id\":11,\"Id\":12")}]",
                $"[{row.Replace("\"id\":11", "\"id\":11,\"id\":12")}]" })
                yield return [path, body];
        foreach (var (path, field) in new[] { ("artist", "foreignArtistId"), ("author", "foreignAuthorId") })
        {
            yield return [path, $"[{{\"id\":11,\"monitored\":true,\"qualityProfileId\":1,\"{field}\":21}}]"];
            yield return [path, $"[{{\"id\":11,\"monitored\":true,\"qualityProfileId\":1,\"{field.ToUpperInvariant()}\":\"unverified\"}}]"];
        }
        yield return ["movie", """[{"id":1,"tmdbId":0,"hasFile":false,"monitored":true,"qualityProfileId":1}]"""];
        yield return ["movie", """[{"id":1,"tmdbId":2,"hasFile":false,"monitored":true,"qualityProfileId":1},{"id":2,"tmdbId":2,"hasFile":false,"monitored":true,"qualityProfileId":1}]"""];
        yield return ["series", """[{"id":1,"tvdbId":"2","monitored":true,"qualityProfileId":1}]"""];
        yield return ["album", """[{"id":1,"artistId":1,"monitored":true,"foreignAlbumId":null}]"""];
        yield return ["album", """[{"id":1,"artistId":1,"monitored":true,"foreignAlbumId":"a"},{"id":2,"artistId":1,"monitored":true,"foreignAlbumId":"a"}]"""];
        yield return ["book", """[{"id":1,"authorId":1,"monitored":true,"foreignBookId":" "}]"""];
        yield return ["album", """[{"id":1,"artistId":1,"monitored":true,"foreignAlbumId":"one","statistics":{"trackFileCount":"0"}}]"""];
        yield return ["album", """[{"id":1,"artistId":1,"monitored":true,"foreignAlbumId":"one","statistics":{"trackFileCount":1,"percentOfTracks":"100"}}]"""];
        yield return ["book", """[{"id":1,"authorId":1,"monitored":true,"foreignBookId":"one","statistics":{"bookFileCount":-1}}]"""];
        yield return ["book", """[{"id":1,"authorId":1,"monitored":true,"foreignBookId":"one","hasFile":"true"}]"""];
        yield return ["book", """[{"id":1,"authorId":1,"monitored":true,"foreignBookId":"one","HasFile":true}]"""];
        yield return ["movie", """[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1}]"""];
        yield return ["movie", """[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"hasFile":"false","movieFileId":0}]"""];
        yield return ["movie", """[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"hasFile":false,"movieFileId":71}]"""];
        yield return ["movie", """[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"hasFile":true,"movieFileId":0}]"""];
        yield return ["movie", """[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"movieFileId":"71"}]"""];
        yield return ["movie", """[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"hasFile":false,"movieFile":{"id":71}}]"""];
        yield return ["movie", """[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"hasFile":true,"movieFile":{"id":"71"}}]"""];
        yield return ["episode", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1}]"""];
        yield return ["episode", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":"false"}]"""];
        yield return ["episode", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":false,"episodeFileId":71}]"""];
        yield return ["episode", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":true}]"""];
        yield return ["episode", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":true,"episodeFileId":"71"}]"""];
        yield return ["episode", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":false,"episodeFile":{"id":71}}]"""];
        yield return ["episode", """[{"id":1,"seriesId":2,"hasFile":false,"seasonNumber":1,"monitored":true}]"""];
        foreach (var (path, row) in Catalogs.Where(item => item.Path != "track"))
        {
            yield return [path, $"[{row.Replace(",\"monitored\":true", "")}]"];
            yield return [path, $"[{row.Replace("\"monitored\":true", "\"monitored\":\"true\"")}]"];
            if (path is "movie" or "series" or "artist" or "author")
                yield return [path, $"[{row.Replace(",\"qualityProfileId\":1", "")}]"];
            if (path is "movie" or "series" or "artist" or "author")
                yield return [path, $"[{row.Replace("\"qualityProfileId\":1", "\"qualityProfileId\":\"1\"")}]"];
            if (path is "album" or "book")
                yield return [path, $"[{row.TrimEnd('}')},\"qualityProfileId\":\"1\"}}]"];
        }
        yield return ["series", """[{"id":1,"tvdbId":2,"monitored":true,"qualityProfileId":1,"seasons":[{"seasonNumber":0}]}]"""];
        yield return ["series", """[{"id":1,"tvdbId":2,"monitored":true,"qualityProfileId":1,"seasons":[{"seasonNumber":0,"monitored":"false"}]}]"""];
        yield return ["series", """[{"id":1,"tvdbId":2,"monitored":true,"qualityProfileId":1,"seasons":[{"monitored":true}]}]"""];
        yield return ["series", """[{"id":1,"tvdbId":2,"monitored":true,"qualityProfileId":1,"seasons":[{"seasonNumber":0,"monitored":true},{"seasonNumber":0,"monitored":false}]}]"""];
        yield return ["episode", """[{"id":1,"seriesId":1,"monitored":true,"hasFile":false}]"""];
        yield return ["episode", """[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":"1","hasFile":false}]"""];
        yield return ["album", """[{"id":1,"artistId":1,"foreignAlbumId":"one","monitored":true,"artist":{"id":1,"qualityProfileId":"1"}}]"""];
        yield return ["track", """[{"id":1,"artistId":2,"albumId":1}]"""];
    }

    public static IEnumerable<object[]> InvalidFullLidarrAlbums()
    {
        foreach (var row in InvalidCatalogs().Where(test => Equals(test[0], "album"))) yield return [row[1]];
        yield return ["""[{"id":1,"artistId":1,"foreignAlbumId":"one","monitored":true},]"""];
        yield return ["""[{'id':1,'artistId':1,'foreignAlbumId':'one','monitored':true}]"""];
        yield return ["""[{"id":1,"artistId":1,"foreignAlbumId":"one","monitored":true}] {}"""];
        yield return ["""[{"id":1,"artistId":1,"foreignAlbumId":"one","monitored":true,"ignored":{"name":1,"name":2}}]"""];
        yield return ["""[{"id":1,"artistId":1,"foreignAlbumId":"first","monitored":true},{"id":2,"artistId":1,"foreignAlbumId":"FIRST","monitored":true}]"""];
    }

    [Theory]
    [MemberData(nameof(InvalidFullLidarrAlbums))]
    public async Task FullLidarrCatalogRetainsStrictWholeInventoryEvidence(string body)
    {
        await using var server = new CatalogServer(name => name == "album" ? body : "[]");
        using var client = new LidarrClient(server.Url, server.Key);
        await FluentActions.Awaiting(() => client.GetAlbumsAsync()).Should().ThrowAsync<IOException>();
    }

    [Fact]
    public void FullLidarrCatalogRowsMatchWholeListIncludingMetadataReferences()
    {
        const string ordinary = """
            [{"id":2,"artistId":10,"foreignAlbumId":"two","title":"second","monitored":true,"releaseDate":"2025-01-02T03:04:05Z",
              "artist":{"id":10,"qualityProfileId":7,"artistName":"fixture","ignored":{"releases":[1,2,3]}},
              "statistics":{"trackFileCount":1,"percentOfTracks":100},"ignored":[{"x":"large ignored field"}]},
             {"id":1,"artistId":20,"foreignAlbumId":"one","title":"first","monitored":false,"qualityProfileId":9,"statistics":null}]
            """;
        const string references = """
            [{"id":1,"artistId":1,"foreignAlbumId":"one","monitored":true,"statistics":{"$id":"stats","trackFileCount":1,"percentOfTracks":100}},
             {"id":2,"artistId":1,"foreignAlbumId":"two","monitored":true,"statistics":{"$ref":"stats"}}]
            """;
        static List<LidarrAlbum> Read(string body, bool stream) => ArrCatalogInventory.Read<LidarrAlbum>(body, "album", "foreignAlbumId",
            parentId: "artistId", additionalEvidence: ArrCatalogInventory.ValidAlbumState, streamRows: stream);
        foreach (var body in new[] { "[]", ordinary, references })
        {
            var original = Read(body, false);
            var streamed = Read(body, true);
            streamed.Select(row => row.Id).Should().Equal(original.Select(row => row.Id));
            Newtonsoft.Json.JsonConvert.SerializeObject(streamed).Should().Be(Newtonsoft.Json.JsonConvert.SerializeObject(original));
        }
        var referenced = Read(references, true);
        referenced[0].Statistics.Should().BeSameAs(referenced[1].Statistics);
    }

    [Fact]
    public void FullLidarrCatalogPreservesLargeOrderedInventoryAndRejectsLateDuplicate()
    {
        const int count = 2048;
        var ignored = new string('x', 1024);
        var rows = Enumerable.Range(1, count).Select(i =>
            $"{{\"id\":{i},\"artistId\":1,\"foreignAlbumId\":\"album-{i}\",\"monitored\":true,\"ignored\":\"{ignored}\"}}").ToArray();
        List<LidarrAlbum> Read(string payload) => ArrCatalogInventory.Read<LidarrAlbum>(payload, "album", "foreignAlbumId",
            parentId: "artistId", additionalEvidence: ArrCatalogInventory.ValidAlbumState, streamRows: true);
        Read("[" + string.Join(',', rows) + "]").Select(row => row.Id).Should().Equal(Enumerable.Range(1, count));
        FluentActions.Invoking(() => Read("[" + string.Join(',', rows.Append(rows[0])) + "]")).Should().Throw<IOException>();
    }

    [Fact]
    public void LargeCatalogRowsMatchWholeListAndRejectLateDuplicates()
    {
        static void Check<T>(string ordinary, Func<string, bool, List<T>> read)
        {
            var second = ordinary.Replace("\"id\":11", "\"id\":12").Replace("\"tmdbId\":21", "\"tmdbId\":22")
                 .Replace("\"tvdbId\":21", "\"tvdbId\":22").Replace("\"foreignBookId\":\"one\"", "\"foreignBookId\":\"two\"")
                .Replace("\"foreignArtistId\":\"one\"", "\"foreignArtistId\":\"two\"").Replace("\"foreignAuthorId\":\"one\"", "\"foreignAuthorId\":\"two\"");
            // Metadata in even an ignored property requires list-level conversion as before.
            var metadata = ordinary.TrimEnd('}') + ",\"ignored\":{\"$id\":\"metadata\",\"value\":1}}";
            foreach (var payload in new[] { "[]", $"[{ordinary},{second}]", $"[{metadata},{second}]" })
                Newtonsoft.Json.JsonConvert.SerializeObject(read(payload, true)).Should()
                    .Be(Newtonsoft.Json.JsonConvert.SerializeObject(read(payload, false)));
            foreach (var malformed in new[] { $"[{ordinary},{second},{ordinary}]", $"[{ordinary},{second},]", $"[{ordinary},{second}] {{}}" })
            {
                FluentActions.Invoking(() => read(malformed, false)).Should().Throw<IOException>();
                FluentActions.Invoking(() => read(malformed, true)).Should().Throw<IOException>();
            }
        }

        Check(Catalogs.Single(row => row.Path == "movie").Row, (body, stream) => ArrCatalogInventory.Read<RadarrMovie>(body,
            "movie", "tmdbId", numericExternalId: true, additionalEvidence: ArrCatalogInventory.ValidMovieState, streamRows: stream));
        Check(Catalogs.Single(row => row.Path == "series").Row, (body, stream) => ArrCatalogInventory.Read<SonarrSeries>(body,
            "series", "tvdbId", numericExternalId: true, additionalEvidence: ArrCatalogInventory.ValidSeriesState, streamRows: stream));
        Check(Catalogs.Single(row => row.Path == "book").Row, (body, stream) => ArrCatalogInventory.Read<ReadarrBook>(body,
            "book", "foreignBookId", parentId: "authorId", additionalEvidence: ArrCatalogInventory.ValidBookState, streamRows: stream));
        Check(Catalogs.Single(row => row.Path == "artist").Row, (body, stream) => ArrCatalogInventory.Read<LidarrArtist>(body,
            "artist", additionalEvidence: item => ArrCatalogInventory.ValidMonitoredProfile(item)
                && ArrCatalogInventory.ValidOptionalExternalIdentity(item, "foreignArtistId"), streamRows: stream));
        Check(Catalogs.Single(row => row.Path == "author").Row, (body, stream) => ArrCatalogInventory.Read<ReadarrAuthor>(body,
            "author", additionalEvidence: item => ArrCatalogInventory.ValidMonitoredProfile(item)
                && ArrCatalogInventory.ValidOptionalExternalIdentity(item, "foreignAuthorId"), streamRows: stream));
        Check(Catalogs.Single(row => row.Path == "track").Row, (body, stream) => ArrCatalogInventory.Read<Track>(body,
            "track", parentId: "artistId", expectedParent: 1, secondParentId: "albumId", streamRows: stream));
        Check("""{"id":11,"albumId":1,"artistId":1,"path":"/fixture/song.flac","size":4}""", (body, stream) => ArrCatalogInventory.Read<TrackFile>(body,
            "artist track file", parentId: "albumId", secondParentId: "artistId", expectedSecondParent: 1,
            additionalEvidence: ArrCatalogInventory.ValidFileMetadata, streamRows: stream));
    }

    [Fact]
    public async Task ArtistTrackStreamingPreservesPositiveAndMissingFileEvidence()
    {
        const string body = """
            [{"id":11,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":7},
             {"id":12,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0},
             {"id":13,"albumId":1,"artistId":1},
             {"id":14,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":0}]
            """;
        await using var server = new CatalogServer(name => name == "track" ? body : "[]");
        using var client = new LidarrClient(server.Url, server.Key);
        var streamed = await client.GetTracksAsync(artistId: 1);
        var whole = await client.GetTracksAsync(albumId: 1);
        streamed.Select(item => item.HasVerifiedFileState).Should().Equal(true, true, false, false);
        whole.Select(item => item.HasVerifiedFileState).Should().Equal(streamed.Select(item => item.HasVerifiedFileState));
        streamed.Select(item => (item.Id, item.HasFile, item.TrackFileId)).Should()
            .Equal(whole.Select(item => (item.Id, item.HasFile, item.TrackFileId)));
    }

    [Theory]
    [MemberData(nameof(InvalidCatalogs))]
    public async Task InvalidCatalogNeverBecomesVerifiedSnapshot(string path, string body)
    {
        await using var server = new CatalogServer(name => name == path ? body : "[]");
        await FluentActions.Awaiting(() => ReadAsync(path, server)).Should().ThrowAsync<IOException>();
    }

    [Theory]
    [InlineData("[{'id':11,'tmdbId':21}]")]
    [InlineData("[{\"id\":11,\"tmdbId\":21},]")]
    [InlineData("[/* malformed wire */{\"id\":11,\"tmdbId\":21}]")]
    public async Task NonstandardJsonCannotBecomeCatalogEvidence(string body)
    {
        await using var server = new CatalogServer(name => name == "movie" ? body : "[]");
        await FluentActions.Awaiting(() => ReadAsync("movie", server)).Should().ThrowAsync<IOException>();
    }

    public static IEnumerable<object[]> ValidCatalogs() => Catalogs.Select(x => new object[] { x.Path, x.Row });

    [Theory]
    [MemberData(nameof(ValidCatalogs))]
    public async Task ExplicitEmptyAndValidIdentitiesRemainAccepted(string path, string row)
    {
        await using var server = new CatalogServer(_ => "[]");
        (await ReadAsync(path, server)).Should().BeEmpty();
        server.Response = _ => $"[{row}]";
        (await ReadAsync(path, server)).Should().Equal(11);
    }

    [Theory]
    [InlineData("""[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"hasFile":true,"movieFile":{"id":71}}]""", true)]
    [InlineData("""[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"hasFile":false}]""", false)]
    [InlineData("""[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"movieFileId":71}]""", true)]
    [InlineData("""[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"hasFile":null,"movieFileId":71}]""", true)]
    [InlineData("""[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"movieFileId":0}]""", false)]
    [InlineData("""[{"id":1,"tmdbId":2,"monitored":true,"qualityProfileId":1,"hasFile":null,"movieFileId":0}]""", false)]
    public async Task RadarrNativePresenceSupportsLegacyBooleanAndModernExplicitFileId(string body, bool installed)
    {
        await using var server = new CatalogServer(_ => body);
        using var client = new RadarrClient(server.Url, server.Key);
        (await client.GetMovieCatalogAsync(default)).Single().HasFile.Should().Be(installed);
    }

    [Theory]
    [InlineData("""[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":true,"episodeFileId":71}]""", true)]
    [InlineData("""[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":false,"episodeFileId":0}]""", false)]
    [InlineData("""[{"id":1,"seriesId":1,"monitored":true,"seasonNumber":1,"hasFile":false}]""", false)]
    public async Task SonarrExplicitPresenceAcceptsLegacyNoFileShape(string body, bool installed)
    {
        await using var server = new CatalogServer(_ => body);
        using var client = new SonarrClient(server.Url, server.Key);
        (await client.GetEpisodesAsync(1)).Single().HasFile.Should().Be(installed);
    }

    public static IEnumerable<object[]> BadSyncCatalogs()
    {
        foreach (var (app, path) in new[] { ("radarr", "movie"), ("sonarr", "series"), ("lidarr", "artist"),
            ("lidarr", "album"), ("readarr", "author"), ("readarr", "book") })
        {
            var valid = Catalogs.Single(x => x.Path == path).Row;
            yield return [app, path, "[{}]"];
            yield return [app, path, $"[{valid},{{}}]"];
        }
        yield return ["lidarr", "album", """[{"id":11,"artistId":99,"foreignAlbumId":"one","monitored":true}]"""];
        yield return ["readarr", "book", """[{"id":11,"authorId":99,"foreignBookId":"one","monitored":true}]"""];
    }

    [Theory]
    [MemberData(nameof(BadSyncCatalogs))]
    public async Task MalformedCatalogPreservesExistingRowsAndProfileRecovery(string app, string path, string body)
    {
        // Child failure must also stop the parent from replacing its previous inventory.
        await using var server = new CatalogServer(name => name == path ? body : name is "artist" or "author" ? """[{"id":11,"monitored":true,"qualityProfileId":1}]""" : "[]");
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        const string instance = "Arr-Fake";
        object prior = app switch
        {
            "radarr" => new MoviesFilesModel { ArrInstance = instance, ArrId = 7, TmdbId = 8, Title = "prior", OriginalProfileId = 1 },
            "sonarr" => new SeriesFilesModel { ArrInstance = instance, ArrId = 7, TvdbId = 8, Title = "prior", OriginalProfileId = 1 },
            "lidarr" => new ArtistFilesModel { ArrInstance = instance, ArrId = 7, Title = "prior", OriginalProfileId = 1 },
            _ => new AuthorFilesModel { ArrInstance = instance, ArrId = 7, Title = "prior", OriginalProfileId = 1 }
        };
        db.Add(prior);
        if (app == "lidarr") db.Albums.Add(new() { ArrInstance = instance, ArrId = 9, ArtistId = 7, ForeignAlbumId = "previous", Title = "prior" });
        if (app == "readarr") db.Books.Add(new() { ArrInstance = instance, ArrId = 9, AuthorId = 7, ForeignBookId = "previous", Title = "prior" });
        await db.SaveChangesAsync();
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances[instance] = new() { Type = app, Category = "fixture", URI = server.Url, APIKey = server.Key };
        var service = new ArrSyncService(NullLogger<ArrSyncService>.Instance, cfg, db);
        await FluentActions.Awaiting(() => service.SyncAsync(instance)).Should().ThrowAsync<IOException>();
        db.ChangeTracker.Clear();
        var ids = app switch
        {
            "radarr" => db.Movies.Select(x => x.ArrId),
            "sonarr" => db.Series.Select(x => x.ArrId),
            "lidarr" => db.Artists.Select(x => x.ArrId),
            _ => db.Authors.Select(x => x.ArrId)
        };
        (await ids.ToListAsync()).Should().Equal(7);
        var profiles = app switch
        {
            "radarr" => db.Movies.Select(x => x.OriginalProfileId),
            "sonarr" => db.Series.Select(x => x.OriginalProfileId),
            "lidarr" => db.Artists.Select(x => x.OriginalProfileId),
            _ => db.Authors.Select(x => x.OriginalProfileId)
        };
        (await profiles.ToListAsync()).Should().Equal(1);
        (await db.MaintenanceState.Where(x => x.Key.Contains("profile-orphan")).CountAsync()).Should().Be(0);
        if (app == "lidarr") (await db.Albums.Select(x => x.ArrId).ToListAsync()).Should().Equal(9);
        if (app == "readarr") (await db.Books.Select(x => x.ArrId).ToListAsync()).Should().Equal(9);
    }

    private static async Task<int[]> ReadAsync(string path, CatalogServer server)
    {
        using var r = new RadarrClient(server.Url, server.Key);
        using var s = new SonarrClient(server.Url, server.Key);
        using var l = new LidarrClient(server.Url, server.Key);
        using var b = new ReadarrClient(server.Url, server.Key);
        return path switch
        {
            "movie" => (await r.GetMovieCatalogAsync(default)).Select(x => x.Id).ToArray(),
            "series" => (await s.GetSeriesAsync()).Select(x => x.Id).ToArray(),
            "artist" => (await l.GetArtistsAsync()).Select(x => x.Id).ToArray(),
            "album" => (await l.GetAlbumsAsync(1)).Select(x => x.Id).ToArray(),
            "author" => (await b.GetAuthorsAsync()).Select(x => x.Id).ToArray(),
            "book" => (await b.GetBooksAsync(1)).Select(x => x.Id).ToArray(),
            "episode" => (await s.GetEpisodesAsync(1)).Select(x => x.Id).ToArray(),
            _ => (await l.GetTracksAsync(artistId: 1)).Select(x => x.Id).ToArray()
        };
    }

    private sealed class CatalogServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        public string Url { get; }
        public string Key { get; } = Guid.NewGuid().ToString("N");
        public Func<string, string> Response { get; set; }
        public CatalogServer(Func<string, string> response)
        {
            Response = response;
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
                        var body = path == "/api" ? """{"current":"v3"}"""
                            : path.EndsWith("/system/status") ? """{"version":"3.0.10"}"""
                            : path.EndsWith("/qualityprofile") ? """[{"id":1,"name":"fixture"}]"""
                            : Response(path.Split('/').Last());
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

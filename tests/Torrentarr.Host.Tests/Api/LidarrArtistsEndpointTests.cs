using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWebCatalog")]
public class LidarrArtistsEndpointTests : IClassFixture<ArrCatalogWebApplicationFactory>
{
    private readonly ArrCatalogWebApplicationFactory _factory;

    public LidarrArtistsEndpointTests(ArrCatalogWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetLidarrArtists_ReturnsShapeWithRollups()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/lidarr/lidarr/artists");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.GetProperty("category").GetString().Should().Be("lidarr");
        json.GetProperty("counts").GetProperty("available").GetInt32().Should().Be(1);
        json.GetProperty("counts_tracks").GetProperty("monitored").GetInt32().Should().Be(2);
        json.GetProperty("artists").GetArrayLength().Should().Be(1);

        var artist = json.GetProperty("artists")[0].GetProperty("artist");
        artist.GetProperty("albumsMonitored").GetInt32().Should().Be(2);
        artist.GetProperty("albumsAvailable").GetInt32().Should().Be(1);
        artist.GetProperty("albumsMissing").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task GetLidarrArtistDetail_ReturnsAlbumsAndTracks()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/lidarr/lidarr/artist/401");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.GetProperty("artist").GetProperty("name").GetString().Should().Be("Artist One");
        json.GetProperty("albums").GetArrayLength().Should().Be(2);
        json.GetProperty("artist").GetProperty("albumCount").GetInt32().Should().Be(2);
        json.GetProperty("artist").GetProperty("trackTotalCount").GetInt32().Should().Be(json.GetProperty("albums").EnumerateArray().Sum(a => a.GetProperty("tracks").GetArrayLength()));
        json.GetProperty("albums")[0].GetProperty("tracks").ValueKind.Should().Be(JsonValueKind.Array);
        var album = json.GetProperty("albums").EnumerateArray().Select(a => a.GetProperty("album")).Single(a => a.GetProperty("hasFile").GetBoolean());
        album.GetProperty("customFormatScore").GetInt32().Should().Be(200);
        album.GetProperty("minCustomFormatScore").GetInt32().Should().Be(50);
        album.GetProperty("customFormatNames").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task GetLidarrArtistDetail_Returns404ForMissingArtist()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/lidarr/lidarr/artist/999");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetLidarrArtists_FiltersMissingAlbums()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/lidarr/lidarr/artists?missing=true");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.GetProperty("artists").GetArrayLength().Should().Be(1);
        json.GetProperty("artists")[0].GetProperty("artist").GetProperty("albumsMissing").GetInt32()
            .Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task GetLidarrArtists_PagesMixedAuthoritativeAndSparseRecords(string prefix)
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);
        // A duplicate legacy artist row must not replace the authority or consume a page.
        db.Artists.AddRange(
            new ArtistFilesModel { ArrInstance = "lidarr", ArrId = 401, Title = "Stale title", Monitored = false },
            new ArtistFilesModel { ArrInstance = "lidarr-sibling", ArrId = 403, Title = "Sibling artist", Monitored = false });
        db.Albums.AddRange(
            new AlbumFilesModel { ArrInstance = "lidarr", ArrId = 503, ArtistId = 403, ArtistTitle = "Artist Also", Monitored = true },
            new AlbumFilesModel { ArrInstance = "lidarr", ArrId = 504, ArtistId = 403, ArtistTitle = "Artist Also", Monitored = false },
            new AlbumFilesModel { ArrInstance = "lidarr-sibling", ArrId = 505, ArtistId = 404, ArtistTitle = "Artist Foreign", Monitored = true });
        await db.SaveChangesAsync();

        using var client = _factory.CreateClientWithApiToken();
        foreach (var filter in new[] { "", "&q=Artist&missing=true&monitored=true" })
        {
            foreach (var (page, id) in new[] { (0, 403), (1, 401) })
            {
                using var response = await client.GetAsync($"{prefix}/lidarr/lidarr/artists?page_size=1&page={page}{filter}");
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                json.RootElement.GetProperty("total").GetInt32().Should().Be(2);
                var artist = json.RootElement.GetProperty("artists").EnumerateArray().Single().GetProperty("artist");
                artist.GetProperty("id").GetInt32().Should().Be(id);
                artist.GetProperty("monitored").GetBoolean().Should().BeTrue();
            }
        }
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task GetLidarrArtists_FallbackDoesNotOverrideKnownArtistMonitoring(string prefix)
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);
        (await db.Artists.SingleAsync(a => a.ArrId == 401)).Monitored = false;
        foreach (var album in await db.Albums.Where(a => a.ArtistId == 401).ToListAsync())
            album.ArtistTitle = "Artist One";
        db.Artists.Add(new ArtistFilesModel { ArrInstance = "lidarr-sibling", ArrId = 403, Title = "Sibling artist" });
        db.Albums.AddRange(
            new AlbumFilesModel { ArrInstance = "lidarr", ArrId = 503, ArtistId = 403, ArtistTitle = "Artist Sparse", Monitored = true },
            new AlbumFilesModel { ArrInstance = "lidarr-sibling", ArrId = 504, ArtistId = 404, ArtistTitle = "Artist Out of Scope", Monitored = true });
        await db.SaveChangesAsync();

        using var client = _factory.CreateClientWithApiToken();
        using var response = await client.GetAsync($"{prefix}/lidarr/lidarr/artists?q=Artist&missing=true&monitored=true");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var rows = json.GetProperty("artists").EnumerateArray().Select(e => e.GetProperty("artist")).ToList();
        rows.Select(a => a.GetProperty("id").GetInt32()).Should().Equal(403);
        rows.Single().GetProperty("name").GetString().Should().Be("Artist Sparse");
        json.GetProperty("total").GetInt32().Should().Be(1);

        using var authoritative = await client.GetAsync($"{prefix}/lidarr/lidarr/artists?q=Artist&missing=true&monitored=false");
        authoritative.StatusCode.Should().Be(HttpStatusCode.OK);
        var existing = JsonDocument.Parse(await authoritative.Content.ReadAsStringAsync()).RootElement;
        existing.GetProperty("artists").EnumerateArray().Select(a => a.GetProperty("artist").GetProperty("id").GetInt32())
            .Should().Equal(401);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task GetLidarrArtistDetail_OpensScopedSparseArtist(string prefix)
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);
        (await db.Artists.SingleAsync(a => a.ArrId == 401)).Monitored = false;
        db.Artists.Add(new ArtistFilesModel { ArrInstance = "lidarr-sibling", ArrId = 403, Title = "Sibling artist" });
        db.Albums.AddRange(
            new AlbumFilesModel { EntryId = 103, ArrInstance = "lidarr", ArrId = 503, ArtistId = 403, ArtistTitle = "Artist Sparse", Title = "Own album", Monitored = true },
            new AlbumFilesModel { EntryId = 104, ArrInstance = "lidarr-sibling", ArrId = 503, ArtistId = 403, ArtistTitle = "Sibling artist", Title = "Sibling album" },
            new AlbumFilesModel { EntryId = 105, ArrInstance = "lidarr-sibling", ArrId = 505, ArtistId = 404, ArtistTitle = "Sibling only" });
        db.Tracks.AddRange(
            new TrackFilesModel { ArrInstance = "lidarr", AlbumId = 103, Title = "Own track", TrackNumber = "A1" },
            new TrackFilesModel { ArrInstance = "lidarr-sibling", AlbumId = 103, Title = "Sibling track" });
        await db.SaveChangesAsync();

        using var client = _factory.CreateClientWithApiToken();
        using var listed = await client.GetAsync($"{prefix}/lidarr/lidarr/artists?q=Sparse&missing=true");
        listed.StatusCode.Should().Be(HttpStatusCode.OK);
        using var list = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
        var id = list.RootElement.GetProperty("artists").EnumerateArray().Single().GetProperty("artist").GetProperty("id").GetInt32();
        id.Should().Be(403);

        using var detail = await client.GetAsync($"{prefix}/lidarr/lidarr/artist/{id}");
        detail.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        var artist = json.RootElement.GetProperty("artist");
        artist.GetProperty("id").GetInt32().Should().Be(id);
        artist.GetProperty("name").GetString().Should().Be("Artist Sparse");
        artist.GetProperty("monitored").GetBoolean().Should().BeTrue();
        artist.GetProperty("albumCount").GetInt32().Should().Be(1);
        artist.GetProperty("trackTotalCount").GetInt32().Should().Be(1);
        var album = json.RootElement.GetProperty("albums").EnumerateArray().Single();
        album.GetProperty("album").GetProperty("title").GetString().Should().Be("Own album");
        var track = album.GetProperty("tracks").EnumerateArray().Single();
        track.GetProperty("title").GetString().Should().Be("Own track");
        track.GetProperty("trackNumber").GetString().Should().Be("A1");

        using var authoritative = await client.GetAsync($"{prefix}/lidarr/lidarr/artist/401");
        authoritative.StatusCode.Should().Be(HttpStatusCode.OK);
        using var known = JsonDocument.Parse(await authoritative.Content.ReadAsStringAsync());
        known.RootElement.GetProperty("artist").GetProperty("monitored").GetBoolean().Should().BeFalse();

        foreach (var missingId in new[] { 404, 999 })
        {
            using var unknown = await client.GetAsync($"{prefix}/lidarr/lidarr/artist/{missingId}");
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using var unconfigured = await client.GetAsync($"{prefix}/lidarr/lidarr-unconfigured/artist/{id}");
        unconfigured.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task CatalogTrackDurationUsesOnlyVerifiedNativeSeconds(string prefix)
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);
        var tracks = await db.Tracks.Where(t => t.ArrInstance == "lidarr").OrderBy(t => t.EntryId).ToListAsync();
        tracks[0].ArrId = 901;
        tracks[0].Duration = 9000;
        tracks[1].Duration = 6000; // historical unit unknown until native resync
        await db.SaveChangesAsync();
        using var client = _factory.CreateClientWithApiToken();
        foreach (var route in new[] { "tracks", "albums?page=0&page_size=50", "artist/401" })
        {
            using var response = await client.GetAsync($"{prefix}/lidarr/lidarr/{route}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var rows = route == "tracks" ? doc.RootElement.GetProperty("tracks").EnumerateArray().ToArray()
                : doc.RootElement.GetProperty("albums").EnumerateArray().SelectMany(album => album.GetProperty("tracks").EnumerateArray()).ToArray();
            var native = rows.Single(t => t.GetProperty("title").GetString() == tracks[0].Title);
            var unverified = rows.Single(t => t.GetProperty("title").GetString() == tracks[1].Title);
            native.GetProperty("duration").GetInt32().Should().Be(9000);
            unverified.GetProperty("duration").ValueKind.Should().Be(JsonValueKind.Null);
        }
    }

    [Fact]
    public async Task GetLidarrArtistDetail_DoesNotMixLocalAndArrIds()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);
        db.Artists.Add(new Torrentarr.Infrastructure.Database.Models.ArtistFilesModel
        {
            EntryId = 401,
            ArrId = 402,
            ArrInstance = "lidarr",
            Title = "Other artist"
        });
        db.Albums.Add(new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        {
            EntryId = 12,
            ArrId = 503,
            ArtistId = 1,
            ArrInstance = "lidarr",
            Title = "Unrelated album"
        });
        await db.SaveChangesAsync();
        using var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/lidarr/lidarr/artist/401");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.GetProperty("artist").GetProperty("name").GetString().Should().Be("Artist One");
        json.GetProperty("albums").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task GetApiLidarrArtists_MirrorsWebShape()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/api/lidarr/lidarr/artists");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.TryGetProperty("artists", out _).Should().BeTrue();
        json.TryGetProperty("counts", out _).Should().BeTrue();
        json.TryGetProperty("counts_tracks", out _).Should().BeTrue();
    }
}

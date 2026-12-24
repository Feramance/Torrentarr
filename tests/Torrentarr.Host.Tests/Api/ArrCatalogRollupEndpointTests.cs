using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWebCatalog")]
public class ArrCatalogRollupEndpointTests : IClassFixture<ArrCatalogWebApplicationFactory>
{
    private readonly ArrCatalogWebApplicationFactory _factory;

    public ArrCatalogRollupEndpointTests(ArrCatalogWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetArr_ReturnsAggregatedCounts()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedAllCatalogDataAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/arr");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.GetProperty("counts").GetProperty("radarr").GetProperty("available").GetInt32().Should().Be(1);
        json.GetProperty("counts").GetProperty("radarr").GetProperty("monitored").GetInt32().Should().Be(2);
        json.GetProperty("counts").GetProperty("radarr").GetProperty("missing").GetInt32().Should().Be(1);
        json.GetProperty("counts").GetProperty("sonarr").GetProperty("available").GetInt32().Should().Be(1);
        json.GetProperty("counts").GetProperty("lidarr").GetProperty("available").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task GetRadarrMovies_ReturnsRollupCounts()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedRadarrMoviesAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/radarr/radarr/movies");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.GetProperty("counts").GetProperty("available").GetInt32().Should().Be(1);
        json.GetProperty("counts").GetProperty("monitored").GetInt32().Should().Be(2);
        json.GetProperty("counts").GetProperty("missing").GetInt32().Should().Be(1);
        var movie = json.GetProperty("movies").EnumerateArray().Single(m => m.GetProperty("id").GetInt32() == 1);
        movie.GetProperty("customFormatScore").GetInt32().Should().Be(0);
        movie.GetProperty("minCustomFormatScore").GetInt32().Should().Be(-5);
        movie.GetProperty("customFormatNames")[0].GetString().Should().Be("HDR");
    }

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task RadarrFilters_ApplyBeforePaging_WithFilteredTotalAndGlobalCounts(string prefix)
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.ClearCatalogDataAsync(db);
        string?[] reasons = [null, "", "Not being searched", "Missing", "Quality", "CustomFormat", "Upgrade"];
        for (var i = 0; i < reasons.Length; i++)
            db.Movies.Add(new MoviesFilesModel
            {
                EntryId = i + 1,
                ArrInstance = i % 2 == 0 ? "Radarr" : "radarr",
                Title = $"Movie {i}",
                Reason = reasons[i],
                Monitored = true,
                MovieFileId = i < 3 ? 10 : 0,
                Year = 2020,
                QualityMet = i < 3,
                IsRequest = i >= 3
            });
        db.Movies.Add(new MoviesFilesModel { EntryId = 99, ArrInstance = "Other", Title = "Movie Other", Reason = "Missing" });
        await db.SaveChangesAsync();
        var client = _factory.CreateClientWithApiToken();
        async Task AssertPage(string query, int total, params int[] ids)
        {
            var response = await client.GetAsync($"/{prefix}/radarr/radarr/movies?page_size=2&{query}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            json.GetProperty("total").GetInt32().Should().Be(total);
            json.GetProperty("movies").EnumerateArray().Select(m => m.GetProperty("id").GetInt32()).Should().Equal(ids);
            json.GetProperty("counts").GetProperty("available").GetInt32().Should().Be(3);
            json.GetProperty("counts").GetProperty("missing").GetInt32().Should().Be(4);
        }
        await AssertPage("has_file=false", 4, 4, 5);
        await AssertPage("has_file=false&page=1", 4, 6, 7);
        await AssertPage("has_file=false&page=2147483647", 4);
        foreach (var (reason, id) in new[] { ("Missing", 4), ("Quality", 5), ("CustomFormat", 6), ("Upgrade", 7) })
            await AssertPage($"reason={reason}", 1, id);
        await AssertPage("reason=Not%20being%20searched", 3, 1, 2);
        await AssertPage("reason=Not%20being%20searched&page=1", 3, 3);
        await AssertPage("q=Movie%205", 1, 6);
        await AssertPage("has_file=false&reason=Missing&q=Movie&year_min=2020&year_max=2020&monitored=true&quality_met=false&is_request=true", 1, 4);
        await AssertPage("q=absent", 0);
        await AssertPage("has_file=true", 3, 1, 2);
        await AssertPage("reason=all", 7, 1, 2);
        await AssertPage("reason=%20", 7, 1, 2);
        await AssertPage("year_min=2021", 0);
        await AssertPage("year_max=2019", 0);
        await AssertPage("monitored=false", 0);
        await AssertPage("quality_met=true&is_request=false", 3, 1, 2);
        await AssertPage("has_file=false&quality_met=true", 0);
    }

    [Fact]
    public async Task GetSonarrSeries_ReturnsRollupCounts()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedSonarrEpisodesAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/sonarr/sonarr/series");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.GetProperty("counts").GetProperty("available").GetInt32().Should().Be(1);
        json.GetProperty("counts").GetProperty("monitored").GetInt32().Should().Be(2);
        json.GetProperty("counts").GetProperty("missing").GetInt32().Should().Be(1);
        var series = json.GetProperty("series")[0];
        series.GetProperty("series").GetProperty("minCustomFormatScore").GetInt32().Should().Be(100);
        var episodes = series.GetProperty("seasons").EnumerateObject().Single().Value.GetProperty("episodes");
        var episode = episodes.EnumerateArray().Single(e => e.GetProperty("hasFile").GetBoolean());
        episode.GetProperty("customFormatScore").GetInt32().Should().Be(-3);
        episode.GetProperty("customFormatNames")[0].GetString().Should().Be("WEB");
    }

    [Fact]
    public async Task GetSonarrSeries_FiltersByReasonBeforePaging()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedSonarrEpisodesAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/sonarr/sonarr/series?reason=Missing");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.GetProperty("total").GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task GetSonarrSeries_CountsFilteredRowsBeforePaging(string prefix)
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedSonarrEpisodesAsync(db);
        db.Series.Add(new SeriesFilesModel { EntryId = 2, ArrInstance = "sonarr", Title = "Complete", ArrId = 202 });
        db.Episodes.Add(new EpisodeFilesModel
        {
            EntryId = 3,
            ArrInstance = "sonarr",
            SeriesId = 2,
            Monitored = true,
            EpisodeFileId = 6,
            ArrId = 303
        });
        await db.SaveChangesAsync();

        var client = _factory.CreateClientWithApiToken();
        await AssertPage("missing=1", 1, 1, "Show");
        await AssertPage("q=Complete", 1, 1, "Complete");
        await AssertPage("q=Complete&page=1", 1, 0);

        async Task AssertPage(string query, int total, int rows, string? title = null)
        {
            using var response = await client.GetAsync($"/{prefix}/sonarr/sonarr/series?page_size=1&{query}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var result = body.RootElement;
            result.GetProperty("total").GetInt32().Should().Be(total);
            var series = result.GetProperty("series");
            series.GetArrayLength().Should().Be(rows);
            if (title != null)
                series[0].GetProperty("series").GetProperty("title").GetString().Should().Be(title);
            var counts = result.GetProperty("counts");
            counts.GetProperty("monitored").GetInt32().Should().Be(3);
            counts.GetProperty("available").GetInt32().Should().Be(2);
            counts.GetProperty("missing").GetInt32().Should().Be(1);
        }
    }

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task CatalogSearchMatchesEpisodeTitlesCaseInsensitivelyWithinSelectedFilters(string prefix)
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedSonarrEpisodesAsync(db);
        var episodes = db.Episodes.OrderBy(e => e.EntryId).ToList();
        episodes[0].Title = "Blue Moon";
        episodes[1].Title = "Éclair 100%_";
        await db.SaveChangesAsync();
        var client = _factory.CreateClientWithApiToken();
        async Task<int> Total(string query) => JsonDocument.Parse(await client.GetStringAsync($"/{prefix}/sonarr/sonarr/series?{query}")).RootElement.GetProperty("total").GetInt32();
        (await Total("q=blue%20moon")).Should().Be(1);
        (await Total("q=blue%20moon&missing=1")).Should().Be(0);
        (await Total("q=show&missing=1")).Should().Be(1);
        (await Total($"q={Uri.EscapeDataString("éCLAIR 100%_")}&missing=1&reason=Missing")).Should().Be(1);
        (await Total($"q={Uri.EscapeDataString("100%X")}")).Should().Be(0);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task CatalogTitleSearchFoldsCaseAcrossArrFamilies(string prefix)
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedRadarrMoviesAsync(db);
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db, clearFirst: false);
        await CatalogTestDataSeeder.SeedReadarrAuthorsAsync(db, clearFirst: false);
        var client = _factory.CreateClientWithApiToken();
        async Task<int> Total(string path) => JsonDocument.Parse(await client.GetStringAsync($"/{prefix}/{path}")).RootElement.GetProperty("total").GetInt32();
        (await Total("radarr/radarr/movies?q=available")).Should().Be(1);
        (await Total("lidarr/lidarr/artists?q=artist%20one")).Should().Be(1);
        (await Total("lidarr/lidarr/albums?q=album%20a")).Should().Be(1);
        (await Total("lidarr/lidarr/tracks?q=track%201")).Should().Be(1);
        (await Total("readarr/readarr-books/authors?q=frank%20herbert")).Should().Be(1);
    }

    [Fact]
    public async Task GetLidarrAlbums_ReturnsRollupCounts()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var response = await client.GetAsync("/web/lidarr/lidarr/albums");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.GetProperty("counts").GetProperty("available").GetInt32().Should().Be(1);
        json.GetProperty("counts").GetProperty("monitored").GetInt32().Should().Be(2);
        json.GetProperty("counts_tracks").GetProperty("available").GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("api")]
    public async Task LidarrFlatAndGroupedFiltersHaveTheirOwnTotalsAndGlobalMonitoredCounts(string prefix)
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedLidarrArtistsAsync(db);
        db.Tracks.AddRange(new TrackFilesModel { EntryId = 102, AlbumId = 10, ArrInstance = "lidarr", Title = "Unmonitored present", Monitored = false, HasFile = true },
            new TrackFilesModel { EntryId = 103, AlbumId = 10, ArrInstance = "lidarr", Title = "Unmonitored missing", Monitored = false, HasFile = false });
        await db.SaveChangesAsync();
        var client = _factory.CreateClientWithApiToken();
        async Task<JsonElement> Get(string path) => JsonDocument.Parse(await client.GetStringAsync($"/{prefix}/lidarr/lidarr/{path}")).RootElement;
        var filtered = await Get("albums?has_file=true&flat_mode=true&page_size=1&page=2");
        filtered.GetProperty("total").GetInt32().Should().Be(3);
        filtered.GetProperty("tracks").EnumerateArray().Should().ContainSingle().Which.GetProperty("albumId").GetInt32().Should().Be(10);
        var grouped = await Get("albums?q=Album%20A&page_size=1");
        grouped.GetProperty("total").GetInt32().Should().Be(1);
        var flat = await Get("albums?flat_mode=true&q=Album%20B");
        flat.GetProperty("total").GetInt32().Should().Be(1);
        flat.GetProperty("tracks").EnumerateArray().Should().ContainSingle().Which.GetProperty("id").GetInt32().Should().Be(101);
        var tracks = await Get("tracks?q=Track%201");
        tracks.GetProperty("total").GetInt32().Should().Be(1);
        var counts = tracks.GetProperty("counts");
        counts.GetProperty("available").GetInt32().Should().Be(1);
        counts.GetProperty("monitored").GetInt32().Should().Be(2);
        counts.GetProperty("missing").GetInt32().Should().Be(1);
        (await Get("albums?flat_mode=true")).GetProperty("total").GetInt32().Should().Be(4);
    }

    [Fact]
    public async Task ApiArr_MirrorsWebCounts()
    {
        _factory.SetConfigEnv();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await CatalogTestDataSeeder.SeedRadarrMoviesAsync(db);

        var client = _factory.CreateClientWithApiToken();
        var web = await client.GetAsync("/web/arr");
        var api = await client.GetAsync("/api/arr");

        web.StatusCode.Should().Be(HttpStatusCode.OK);
        api.StatusCode.Should().Be(HttpStatusCode.OK);

        var webJson = JsonDocument.Parse(await web.Content.ReadAsStringAsync()).RootElement;
        var apiJson = JsonDocument.Parse(await api.Content.ReadAsStringAsync()).RootElement;

        apiJson.GetProperty("counts").GetProperty("radarr").GetProperty("available").GetInt32()
            .Should().Be(webJson.GetProperty("counts").GetProperty("radarr").GetProperty("available").GetInt32());
    }
}

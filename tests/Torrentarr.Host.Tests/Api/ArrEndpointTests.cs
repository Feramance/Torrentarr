using FluentAssertions;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWeb")]
public class ArrEndpointTests : IClassFixture<TorrentarrWebApplicationFactory>
{
    private readonly TorrentarrWebApplicationFactory _factory;

    public ArrEndpointTests(TorrentarrWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("radarr/radarr/movies")]
    [InlineData("sonarr/sonarr/series")]
    [InlineData("lidarr/lidarr/albums")]
    [InlineData("lidarr/lidarr/tracks")]
    public async Task CatalogPageSizesAreBoundedForBothRoutes(string route)
    {
        var client = _factory.CreateClientWithApiToken();
        foreach (var prefix in new[] { "api", "web" })
            foreach (var (requested, expected) in new[] { (int.MinValue, 1), (0, 1), (50, 50), (int.MaxValue, 1000) })
            {
                using var response = await client.GetAsync($"/{prefix}/{route}?page_size={requested}");
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                doc.RootElement.GetProperty("page_size").GetInt32().Should().Be(expected);
            }
    }

    [Fact]
    public async Task GetArr_Returns200()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync("/web/arr");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetRadarrMovies_Returns200_WithPaginatedShape()
    {
        var client = _factory.CreateClientWithApiToken();

        // "radarr" is the category name — empty DB returns empty page
        var response = await client.GetAsync("/web/radarr/radarr/movies");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.TryGetProperty("total", out _).Should().BeTrue();
        json.TryGetProperty("movies", out _).Should().BeTrue();
    }

    [Fact]
    public async Task GetSonarrSeries_Returns200_WithPaginatedShape()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync("/web/sonarr/sonarr/series");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.TryGetProperty("total", out _).Should().BeTrue();
        json.TryGetProperty("series", out _).Should().BeTrue();
    }

    [Fact]
    public async Task GetLidarrAlbums_Returns200_WithPaginatedShape()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync("/web/lidarr/lidarr/albums");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.TryGetProperty("total", out _).Should().BeTrue();
        json.TryGetProperty("albums", out _).Should().BeTrue();
    }
}

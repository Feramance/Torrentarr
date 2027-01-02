using FluentAssertions;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWeb")]
public class StatusEndpointTests : IClassFixture<TorrentarrWebApplicationFactory>
{
    private readonly TorrentarrWebApplicationFactory _factory;

    public StatusEndpointTests(TorrentarrWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetStatus_Returns200()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync("/web/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/web/status")]
    [InlineData("/api/status")]
    public async Task GetStatus_OnlyExposesNamedInstances(string path)
    {
        var response = await _factory.CreateClientWithApiToken().GetAsync(path);
        response.EnsureSuccessStatusCode();
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        json.TryGetProperty("qbit", out _).Should().BeFalse();
        json.GetProperty("qbitInstances").EnumerateObject().Should().BeEmpty();
    }

    [Theory]
    [InlineData("status")]
    [InlineData("qbit/categories")]
    [InlineData("processes")]
    [InlineData("arr")]
    [InlineData("torrents/distribution")]
    public async Task ReadOnlyAliases_ReturnEquivalentJson(string route)
    {
        using var client = _factory.CreateClientWithApiToken();
        using var web = await client.GetAsync($"/web/{route}");
        using var api = await client.GetAsync($"/api/{route}");
        web.EnsureSuccessStatusCode();
        api.EnsureSuccessStatusCode();
        using var webJson = JsonDocument.Parse(await web.Content.ReadAsStringAsync());
        using var apiJson = JsonDocument.Parse(await api.Content.ReadAsStringAsync());
        JsonElement.DeepEquals(webJson.RootElement, apiJson.RootElement).Should().BeTrue();
    }

    [Fact]
    public async Task GetStatus_ArrsMatchConfiguredInstances()
    {
        // Default test config has no Arr instances
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync("/web/status");
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        var arrs = json.GetProperty("arrs");
        arrs.GetArrayLength().Should().Be(0);
    }
}

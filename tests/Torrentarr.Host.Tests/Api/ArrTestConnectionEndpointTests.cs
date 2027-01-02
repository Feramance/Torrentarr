using Microsoft.Extensions.DependencyInjection;
using FluentAssertions;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

/// <summary>
/// Integration tests for the Arr test-connection endpoints:
///   POST /web/arr/test-connection
///   POST /api/arr/test-connection
/// </summary>
[Collection("HostWeb")]
public class ArrTestConnectionEndpointTests : IClassFixture<TorrentarrWebApplicationFactory>
{
    private readonly TorrentarrWebApplicationFactory _factory;

    public ArrTestConnectionEndpointTests(TorrentarrWebApplicationFactory factory)
    {
        _factory = factory;
    }


    [Theory]
    [InlineData("/web/arr/test-connection", "sonarr", null, null)]
    [InlineData("/api/arr/test-connection", "radarr", "http://127.0.0.1:2", null)]
    [InlineData("/web/arr/test-connection", "radarr", null, true)]
    public async Task StoredCredentialTest_RejectsEditedConnectionIdentity(string endpoint, string arrType,
        string? uri, bool? skipTlsVerify)
    {
        using var client = _factory.CreateClientWithApiToken();
        var config = _factory.Services.GetRequiredService<Torrentarr.Core.Configuration.TorrentarrConfig>();
        config.ArrInstances["Radarr-original"] = new() { Type = "radarr", URI = "http://127.0.0.1:1", APIKey = "fixture-secret" };
        try
        {
            using var response = await client.PostAsJsonAsync(endpoint, new { arrType, instanceKey = "Radarr-original", uri, skipTlsVerify });
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            result.GetProperty("success").GetBoolean().Should().BeFalse();
            result.GetProperty("message").GetString().Should().Be("Enter the API key again to test changed connection settings.");
            (await response.Content.ReadAsStringAsync()).Should().NotContain("fixture-secret");
        }
        finally { config.ArrInstances.Remove("Radarr-original"); }
    }

    // ── POST /web/arr/test-connection ─────────────────────────────────────────

    [Fact]
    public async Task PostTestConnection_UnknownArrType_Returns400()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsJsonAsync("/web/arr/test-connection", new
        {
            arrType = "jellyfin",   // not radarr/sonarr/lidarr
            uri = "http://localhost:7878",
            apiKey = "test"
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostTestConnection_UnknownArrType_ResponseHasErrorField()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsJsonAsync("/web/arr/test-connection", new
        {
            arrType = "jellyfin",
            uri = "http://localhost:7878",
            apiKey = "test"
        });

        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.TryGetProperty("error", out _).Should().BeTrue("400 response must have 'error' field");
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    public async Task PostTestConnection_ValidType_Returns200(string arrType)
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsJsonAsync("/web/arr/test-connection", new
        {
            arrType,
            uri = "http://127.0.0.1:1",
            apiKey = "test"
        });

        // Regardless of whether the connection succeeds or fails, the endpoint always returns 200
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    public async Task PostTestConnection_ValidType_ResponseHasSuccessAndMessage(string arrType)
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsJsonAsync("/web/arr/test-connection", new
        {
            arrType,
            uri = "http://127.0.0.1:1",
            apiKey = "test"
        });

        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        // On success: { success, message, systemInfo, qualityProfiles }
        // On failure: { success, message }
        json.TryGetProperty("success", out _).Should().BeTrue("response must have 'success' field");
        json.TryGetProperty("message", out _).Should().BeTrue("response must have 'message' field");
    }

    // ── POST /api/arr/test-connection (mirror) ────────────────────────────────

    [Fact]
    public async Task PostApiTestConnection_UnknownArrType_Returns400()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsJsonAsync("/api/arr/test-connection", new
        {
            arrType = "unknown",
            uri = "http://localhost:7878",
            apiKey = "test"
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostApiTestConnection_ValidType_Returns200WithShape()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsJsonAsync("/api/arr/test-connection", new
        {
            arrType = "radarr",
            uri = "http://127.0.0.1:1",
            apiKey = "test"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;
        json.TryGetProperty("success", out _).Should().BeTrue();
        json.TryGetProperty("message", out _).Should().BeTrue();
    }
}

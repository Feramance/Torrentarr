using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWebLocalAuth")]
public class LoginEndpointTests : IClassFixture<LocalAuthWebApplicationFactory>
{
    private readonly LocalAuthWebApplicationFactory _factory;

    public LoginEndpointTests(LocalAuthWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PostLogin_WrongPassword_Returns401()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithoutApiToken();
        var response = await client.PostAsJsonAsync("/web/login", new
        {
            username = LocalAuthWebApplicationFactory.TestUsername,
            password = "wrong-password"
        });
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PostLogin_CorrectCredentials_Returns200AndSetsCookie()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithoutApiToken();
        var response = await client.PostAsJsonAsync("/web/login", new
        {
            username = LocalAuthWebApplicationFactory.TestUsername,
            password = LocalAuthWebApplicationFactory.TestPassword
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Should().Contain(h => h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("success").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task PostLogin_MissingBody_Returns400()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithoutApiToken();
        var response = await client.PostAsJsonAsync("/web/login", new
        {
            username = "",
            password = ""
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CookieSession_CannotReadApiToken_AndLogoutRequiresAntiforgery()
    {
        _factory.SetConfigEnv();
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var login = await client.PostAsJsonAsync("/web/login", new
        {
            username = LocalAuthWebApplicationFactory.TestUsername,
            password = LocalAuthWebApplicationFactory.TestPassword
        });
        login.EnsureSuccessStatusCode();

        (await client.GetAsync("/web/token")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/api/token")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/web/logout")).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await client.PostAsync("/web/logout", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var session = await client.GetFromJsonAsync<JsonElement>("/web/session");
        session.GetProperty("authenticated").GetBoolean().Should().BeTrue();
        using var logout = new HttpRequestMessage(HttpMethod.Post, "/web/logout");
        logout.Headers.Add("X-CSRF-Token", session.GetProperty("csrfToken").GetString());
        var response = await client.SendAsync(logout);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Be("/login");
        session = await client.GetFromJsonAsync<JsonElement>("/web/session");
        session.GetProperty("authenticated").GetBoolean().Should().BeFalse();
    }

}

/// <summary>
/// GET /web/meta when LocalAuthEnabled = true — verifies the auth flags the frontend reads.
/// Uses LocalAuthWebApplicationFactory (AuthDisabled=false, LocalAuthEnabled=true).
/// </summary>
[Collection("HostWebLocalAuth")]
public class LocalAuthMetaFlagsTests : IClassFixture<LocalAuthWebApplicationFactory>
{
    private readonly LocalAuthWebApplicationFactory _factory;

    public LocalAuthMetaFlagsTests(LocalAuthWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetWebMeta_WithLocalAuthConfig_ReturnsCorrectFlags()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithoutApiToken();
        var response = await client.GetAsync("/web/meta");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("auth_required").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("local_auth_enabled").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("oidc_enabled").GetBoolean().Should().BeFalse();
    }
}

/// <summary>
/// Login endpoint behaviour when LocalAuthEnabled = false (auth-enabled config with no local login).
/// Uses AuthEnabledWebApplicationFactory which has LocalAuthEnabled = false.
/// </summary>
[Collection("HostWebAuth")]
public class LoginDisabledEndpointTests : IClassFixture<AuthEnabledWebApplicationFactory>
{
    private readonly AuthEnabledWebApplicationFactory _factory;

    public LoginDisabledEndpointTests(AuthEnabledWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PostLogin_WhenLocalAuthDisabled_Returns400()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithoutApiToken();
        var response = await client.PostAsJsonAsync("/web/login", new
        {
            username = "admin",
            password = "password"
        });
        // LocalAuthEnabled = false in the auth-enabled factory config
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}

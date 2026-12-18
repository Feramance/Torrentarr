using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWeb")]
public class ConfigurationEventEndpointTests(TorrentarrWebApplicationFactory factory)
{
    [Fact]
    public async Task Events_SendInitialSnapshotAndAcknowledgments_WithoutHoldingConfigurationLease()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = factory.CreateClientWithApiToken();
        using var response = await client.GetAsync("/web/config/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var initial = await reader.ReadLineAsync(timeout.Token);
        initial.Should().StartWith("data: ");
        var json = JsonDocument.Parse(initial![6..]).RootElement;
        json.GetProperty("webui").TryGetProperty("token", out _).Should().BeFalse();
        var reloader = factory.Services.GetRequiredService<IConfigReloader>();
        using (Torrentarr.Core.Configuration.ConfigMutationGuard.EnterPublication(factory.TempConfigPath))
            reloader.Acknowledge("stream-test", reloader.Revision);
        string? line;
        do { line = await reader.ReadLineAsync(timeout.Token); }
        while (line == null || !line.Contains("stream-test"));
        line.Should().Contain("appliedRevision");
    }
}

[Collection("HostWebAuth")]
public class ConfigurationEventAuthenticationTests(AuthEnabledWebApplicationFactory factory)
{
    [Theory]
    [InlineData("/web/config/events")]
    [InlineData("/web/stats/events")]
    public async Task Events_RequireAuthentication(string endpoint)
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}

[Collection("HostWebCatalog")]
public class ConfigurationEventPolicyTransitionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RotatingBearerTokenChangesApiAccessWithoutEndingLocalBrowserSession(bool standalone)
    {
        await using var host = standalone ? null : new TorrentarrWebApplicationFactory();
        await using var web = standalone ? new StandaloneRadarrEndpointTests.StandaloneFactory() : null;
        var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false };
        using var browser = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        using var previous = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        using var current = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        var services = standalone ? web!.Services : host!.Services;
        var config = services.GetRequiredService<TorrentarrConfig>();
        var reloader = services.GetRequiredService<IConfigReloader>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;

        const string protectedRoute = "/api/config/status";
        const string rotatedToken = "fixture-rotated-token";
        previous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.WebUI.Token);
        current.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rotatedToken);

        var credentials = new { username = "fixture", password = "fixture-password" };
        using var setup = await previous.PostAsJsonAsync("/web/auth/set-password", credentials, ct);
        setup.EnsureSuccessStatusCode();
        using var login = await browser.PostAsJsonAsync("/web/login", credentials, ct);
        login.EnsureSuccessStatusCode();
        (await browser.GetFromJsonAsync<JsonElement>("/web/session", ct)).GetProperty("authenticated").GetBoolean().Should().BeTrue();
        using var beforePrevious = await previous.GetAsync(protectedRoute, ct);
        beforePrevious.StatusCode.Should().Be(HttpStatusCode.OK);
        using var beforeCurrent = await current.GetAsync(protectedRoute, ct);
        beforeCurrent.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var rotation = await previous.PostAsJsonAsync("/api/config",
            new { changes = new Dictionary<string, object> { ["WebUI.Token"] = rotatedToken } }, ct);
        rotation.EnsureSuccessStatusCode();
        new ConfigurationLoader(reloader.ConfigPath).Load(persistMigrations: false).WebUI.Token.Should().Be(rotatedToken);

        using var afterPrevious = await previous.GetAsync(protectedRoute, ct);
        afterPrevious.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var afterCurrent = await current.GetAsync(protectedRoute, ct);
        afterCurrent.StatusCode.Should().Be(HttpStatusCode.OK);
        (await browser.GetFromJsonAsync<JsonElement>("/web/session", ct)).GetProperty("authenticated").GetBoolean().Should().BeTrue();
        using var browserToken = await browser.GetAsync("/web/token", ct);
        browserToken.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EnablingAuthenticationClosesAnonymousStreamsAndPreservesBearerAccess(bool standalone, bool passwordSetup)
    {
        await using var host = standalone ? null : new TorrentarrWebApplicationFactory();
        await using var web = standalone ? new StandaloneRadarrEndpointTests.StandaloneFactory() : null;
        var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false };
        using var anonymous = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        using var bearer = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        anonymous.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        var services = standalone ? web!.Services : host!.Services;
        var config = services.GetRequiredService<TorrentarrConfig>();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.WebUI.Token);
        var reloader = services.GetRequiredService<IConfigReloader>();

        const string eventsPath = "/web/config/events";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var anonymousResponse = await anonymous.GetAsync(eventsPath, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var bearerResponse = await bearer.GetAsync(eventsPath, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        anonymousResponse.EnsureSuccessStatusCode();
        bearerResponse.EnsureSuccessStatusCode();

        using var anonymousEvents = new StreamReader(await anonymousResponse.Content.ReadAsStreamAsync(timeout.Token));
        using var bearerEvents = new StreamReader(await bearerResponse.Content.ReadAsStreamAsync(timeout.Token));
        (await anonymousEvents.ReadLineAsync(timeout.Token)).Should().StartWith("data: ");
        (await anonymousEvents.ReadLineAsync(timeout.Token)).Should().BeEmpty();
        (await bearerEvents.ReadLineAsync(timeout.Token)).Should().StartWith("data: ");
        (await bearerEvents.ReadLineAsync(timeout.Token)).Should().BeEmpty();

        if (passwordSetup)
        {
            using var setup = await bearer.PostAsJsonAsync("/web/auth/set-password",
                new { username = "fixture", password = "fixture-password" }, timeout.Token);
            setup.EnsureSuccessStatusCode();
            // The test hosts stop the file watcher. Emit a status update to exercise the still-open bearer stream.
            reloader.Acknowledge("auth-transition-test", reloader.Revision);
        }
        else
        {
            var candidate = new ConfigurationLoader(reloader.ConfigPath).Load();
            candidate.WebUI.AuthDisabled = false;
            candidate.WebUI.Theme = "Dark";
            reloader.Apply(candidate).Should().BeTrue();
        }

        (await anonymousEvents.ReadLineAsync(timeout.Token)).Should().BeNull();
        (await bearerEvents.ReadLineAsync(timeout.Token)).Should()
            .Contain(passwordSetup ? "auth-transition-test" : "\"theme\":\"Dark\"");
        using var rejected = await anonymous.GetAsync(eventsPath, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        rejected.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await bearer.GetAsync("/api/config/status", timeout.Token)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await bearer.PostAsJsonAsync("/api/config", new { changes = new Dictionary<string, object>() }, timeout.Token))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }
}

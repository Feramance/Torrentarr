using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWebCatalog")]
public class OidcEndpointTests
{
    [Theory]
    [InlineData(false, "valid")]
    [InlineData(true, "valid")]
    [InlineData(false, "unavailable")]
    [InlineData(true, "unavailable")]
    [InlineData(false, "redirect-mismatch")]
    [InlineData(true, "redirect-mismatch")]
    [InlineData(false, "rollback")]
    [InlineData(true, "rollback")]
    [InlineData(false, "stream-expiry")]
    [InlineData(false, "stream-logout")]
    [InlineData(false, "claim")]
    [InlineData(false, "issuer")]
    [InlineData(false, "audience")]
    [InlineData(false, "nonce")]
    [InlineData(false, "expired")]
    [InlineData(false, "signature")]
    [InlineData(false, "unsigned")]
    [InlineData(false, "state")]
    [InlineData(false, "disabled")]
    [InlineData(false, "changed")]
    public async Task SignIn_UsesCodeFlowAndRequiresAValidAdminIdentity(bool standalone, string scenario)
    {
        var streamScenario = scenario is "rollback" or "stream-expiry" or "stream-logout";
        using var provider = new TestProvider(scenario);
        await using var host = standalone ? null : new TorrentarrWebApplicationFactory();
        await using var web = standalone ? new StandaloneRadarrEndpointTests.StandaloneFactory("/nested") : null;

        var configPath = standalone ? web!.ConfigPath : host!.TempConfigPath;
        var toml = File.ReadAllText(configPath).ReplaceLineEndings("\n").Replace("AuthDisabled = true", "AuthDisabled = false");
        toml = toml.Replace("[WebUI]", "[WebUI]\nOIDCEnabled = true");
        toml = toml.Replace("\nOIDCEnabled = false\n", "\n");
        toml = standalone
            ? toml.Replace("[WebUI]", "[WebUI]\nBehindHttpsProxy = true")
            : toml.Replace("[WebUI]", "[WebUI]\nUrlBase = '/nested'");
        File.WriteAllText(configPath, toml + """

            [WebUI.OIDC]
            Authority = 'https://idp.example.test'
            ClientId = 'torrentarr'
            ClientSecret = 'test-client-secret'
            AdminClaimType = 'groups'
            AdminClaimValue = 'admins'
            CallbackPath = '/oidc/callback'
            """);

        var browserOptions = new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://torrentarr.example.test")
        };
        using var factory = standalone ? null : host!.WithWebHostBuilder(provider.Configure);
        using var standaloneFactory = standalone ? web!.WithWebHostBuilder(builder =>
        {
            provider.Configure(builder);
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, ProxyTransport>());
        }) : null;
        using var client = standalone ? standaloneFactory!.CreateClient(browserOptions) : factory!.CreateClient(browserOptions);
        var services = standalone ? standaloneFactory!.Services : factory!.Services;
        const string prefix = "/nested";
        if (standalone)
        {
            // The public client URL remains HTTPS through the test proxy.
            // Test the same HTTP listener both with and without trusted forwarding.
            (await client.GetAsync(prefix + "/web/auth/oidc/challenge")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        }
        var challenge = await client.GetAsync(prefix + "/web/auth/oidc/challenge");
        if (scenario is "unavailable" or "redirect-mismatch")
        {
            challenge.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var body = await challenge.Content.ReadAsStringAsync();
            body.Should().Contain("The OIDC sign-in provider is unavailable.")
                .And.NotContain("fixture-provider-diagnostic");
            challenge.Headers.Location.Should().BeNull();
            if (challenge.Headers.TryGetValues("Set-Cookie", out var cookies))
                cookies.Should().NotContain(cookie => cookie.StartsWith("torrentarr_session="));
            (await Session()).GetProperty("authenticated").GetBoolean().Should().BeFalse();
            using var configRequest = new HttpRequestMessage(HttpMethod.Get, prefix + "/web/config");
            configRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            (await client.SendAsync(configRequest)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await client.GetAsync(prefix + "/health")).StatusCode.Should().Be(HttpStatusCode.OK);
            return;
        }

        challenge.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var query = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
        query["response_type"].ToString().Should().Be("code");
        query["code_challenge_method"].ToString().Should().Be("S256");
        var callbackUrl = prefix + "/oidc/callback";
        query["redirect_uri"].ToString().Should().Be(new Uri(client.BaseAddress!, callbackUrl).AbsoluteUri);
        provider.Nonce = query["nonce"];
        provider.CodeChallenge = query["code_challenge"];

        var config = services.GetRequiredService<TorrentarrConfig>();
        if (scenario == "disabled") config.WebUI.OIDCEnabled = false;
        if (scenario == "changed") config.WebUI.OIDC!.AdminClaimValue = "different-admins";

        var callback = await client.PostAsync(callbackUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = "test-authorization-code",
            ["state"] = scenario == "state" ? "" : query["state"].ToString()
        }));
        if (scenario != "valid" && !streamScenario)
        {
            callback.StatusCode.Should().Be(scenario == "claim" ? HttpStatusCode.Forbidden : HttpStatusCode.BadRequest);
            (await Session()).GetProperty("authenticated").GetBoolean().Should().BeFalse();
            return;
        }

        callback.StatusCode.Should().Be(HttpStatusCode.Redirect);
        callback.Headers.Location!.OriginalString.Should().Be(prefix + "/ui");
        callback.Headers.GetValues("Set-Cookie").Should().Contain(value =>
            value.StartsWith("torrentarr_session=") && value.Contains("secure") && value.Contains("httponly"));
        var session = await Session();
        session.GetProperty("authenticated").GetBoolean().Should().BeTrue();
        (await client.GetAsync(prefix + "/web/token")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        if (streamScenario)
        {
            var reloader = services.GetRequiredService<IConfigReloader>();
            if (scenario == "rollback")
            {
                var unrelated = new ConfigurationLoader(configPath).Load();
                unrelated.WebUI.Theme = "Dark";
                reloader.Apply(unrelated).Should().BeTrue();
                (await Session()).GetProperty("authenticated").GetBoolean().Should().BeTrue();
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var response = await client.GetAsync(prefix + "/web/config/events",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            (await reader.ReadLineAsync(timeout.Token)).Should().StartWith("data: ");

            if (scenario == "rollback")
            {
                var disabled = new ConfigurationLoader(configPath).Load();
                disabled.WebUI.OIDCEnabled = false;
                reloader.Apply(disabled).Should().BeTrue();
                // Both transitions are published before this client makes another request.
                reloader.Apply(new ConfigurationLoader(configPath).Load()).Should().BeTrue();
            }
            if (scenario == "stream-logout")
            {
                using var streamLogout = new HttpRequestMessage(HttpMethod.Post, prefix + "/web/logout");
                streamLogout.Headers.Add("X-CSRF-Token", session.GetProperty("csrfToken").GetString());
                (await client.SendAsync(streamLogout, timeout.Token)).StatusCode.Should().Be(HttpStatusCode.Redirect);
            }

            (await reader.ReadToEndAsync(timeout.Token)).Trim().Should().BeEmpty();
            if (scenario == "stream-expiry")
            {
                // The stream timer and cookie validation take separate wall-clock samples.
                while ((await Session()).GetProperty("authenticated").GetBoolean())
                    await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
            }
            (await Session()).GetProperty("authenticated").GetBoolean().Should().BeFalse();
            return;
        }

        const string writePath = prefix + "/web/auth/set-password";
        using var invalidWrite = await client.PostAsJsonAsync(writePath, new { username = "fixture", password = "fixture-password" });
        invalidWrite.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var invalidLogout = new HttpRequestMessage(HttpMethod.Post, prefix + "/web/logout");
        invalidLogout.Headers.Add("X-CSRF-Token", "invalid-token");
        (await client.SendAsync(invalidLogout)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var logout = new HttpRequestMessage(HttpMethod.Post, prefix + "/web/logout");
        logout.Headers.Add("X-CSRF-Token", session.GetProperty("csrfToken").GetString());
        (await client.SendAsync(logout)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await Session()).GetProperty("authenticated").GetBoolean().Should().BeFalse();

        browserOptions.HandleCookies = false;
        using var api = standalone ? standaloneFactory!.CreateClient(browserOptions) : factory!.CreateClient(browserOptions);
        const string apiStatus = prefix + "/api/config/status";
        const string apiConfig = prefix + "/api/config";
        (await api.GetAsync(apiStatus)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-bearer");
        (await api.GetAsync(apiStatus)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.WebUI.Token);
        (await api.GetAsync(apiStatus)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await api.PostAsJsonAsync(apiConfig, new { changes = new Dictionary<string, object>() }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        Task<JsonElement> Session() => client.GetFromJsonAsync<JsonElement>(prefix + "/web/session");
    }

    private sealed class ProxyTransport : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, proceed) =>
            {
                context.Request.Scheme = "http";
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await proceed(context);
            });
            next(app);
        };
    }

    private sealed class TestProvider(string scenario) : HttpMessageHandler
    {
        private const string Issuer = "https://idp.example.test";
        private readonly RSA _key = RSA.Create(2048);
        public string? Nonce { get; set; }
        public string? CodeChallenge { get; set; }

        public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            if (scenario == "stream-expiry")
                services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options =>
                {
                    var signingIn = options.Events.OnSigningIn;
                    options.Events.OnSigningIn = context =>
                    {
                        context.Properties.ExpiresUtc = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5);
                        return signingIn(context);
                    };
                });

            services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
            {
                options.BackchannelHttpHandler = this;
                options.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = Issuer,
                    AuthorizationEndpoint = Issuer + "/authorize",
                    TokenEndpoint = Issuer + "/token",
                    PushedAuthorizationRequestEndpoint = scenario is "unavailable" or "redirect-mismatch" ? Issuer + "/par" : null!,
                    SigningKeys = { new RsaSecurityKey(_key) { KeyId = "test" } }
                };
            });
        });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (scenario is "unavailable" or "redirect-mismatch")
            {
                request.RequestUri!.AbsoluteUri.Should().Be(Issuer + "/par");
                if (scenario == "redirect-mismatch")
                {
                    var par = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                    par["redirect_uri"].ToString().Should().Be("https://torrentarr.example.test/nested/oidc/callback");
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""
                            {"error":"invalid_request","error_description":"Invalid parameter: redirect_uri (fixture-provider-diagnostic)"}
                            """, Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("Bad Gateway") };
            }
            request.RequestUri!.AbsoluteUri.Should().Be(Issuer + "/token");
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            form["code"].ToString().Should().Be("test-authorization-code");
            form["client_secret"].ToString().Should().Be("test-client-secret");
            Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(form["code_verifier"].ToString())))
                .Should().Be(CodeChallenge);

            using var otherKey = scenario == "signature" ? RSA.Create(2048) : null;
            var now = DateTime.UtcNow;
            var token = new JwtSecurityToken(
                scenario == "issuer" ? Issuer + "/other" : Issuer,
                scenario == "audience" ? "another-client" : "torrentarr",
                [
                    new Claim("sub", "test-user"),
                    new Claim("nonce", scenario == "nonce" ? "different-nonce" : Nonce!),
                    new Claim("groups", scenario == "claim" ? "[\"viewers\"]" : "[\"viewers\",\"admins\"]", JsonClaimValueTypes.JsonArray),
                    new Claim("iat", EpochTime.GetIntDate(now).ToString(), ClaimValueTypes.Integer64)
                ],
                now.AddHours(-2),
                scenario == "expired" ? now.AddHours(-1) : now.AddMinutes(10),
                scenario == "unsigned" ? null : new SigningCredentials(
                    new RsaSecurityKey(otherKey ?? _key) { KeyId = "test" }, SecurityAlgorithms.RsaSha256));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    id_token = new JwtSecurityTokenHandler().WriteToken(token),
                    access_token = "test-access-token",
                    token_type = "Bearer"
                })
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _key.Dispose();
            base.Dispose(disposing);
        }
    }
}

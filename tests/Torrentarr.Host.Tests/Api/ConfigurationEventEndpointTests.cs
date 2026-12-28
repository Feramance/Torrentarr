using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Antiforgery;
using Moq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Torrentarr.Infrastructure.Services;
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
    public async Task TokenPolicyRevokesOnlyAffectedStreams(bool standalone, bool queryOnly)
    {
        await using var host = standalone ? null : new TorrentarrWebApplicationFactory();
        await using var web = standalone ? new StandaloneRadarrEndpointTests.StandaloneFactory() : null;
        var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false };
        using var browser = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        using var bearer = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        using var query = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        var services = standalone ? web!.Services : host!.Services;
        var config = services.GetRequiredService<TorrentarrConfig>();
        var reloader = services.GetRequiredService<IConfigReloader>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var oldToken = config.WebUI.Token;
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldToken);
        var credentials = new { username = "fixture", password = "fixture-password" };
        (await bearer.PostAsJsonAsync("/web/auth/set-password", credentials, ct)).EnsureSuccessStatusCode();
        (await browser.PostAsJsonAsync("/web/login", credentials, ct)).EnsureSuccessStatusCode();
        const string eventsPath = "/web/config/events";
        using var bearerResponse = await bearer.GetAsync(eventsPath, HttpCompletionOption.ResponseHeadersRead, ct);
        using var queryResponse = await query.GetAsync(eventsPath + "?token=" + Uri.EscapeDataString(oldToken), HttpCompletionOption.ResponseHeadersRead, ct);
        using var browserResponse = await browser.GetAsync(eventsPath, HttpCompletionOption.ResponseHeadersRead, ct);
        bearerResponse.EnsureSuccessStatusCode();
        queryResponse.EnsureSuccessStatusCode();
        browserResponse.EnsureSuccessStatusCode();
        using var bearerEvents = new StreamReader(await bearerResponse.Content.ReadAsStreamAsync(ct));
        using var queryEvents = new StreamReader(await queryResponse.Content.ReadAsStreamAsync(ct));
        using var browserEvents = new StreamReader(await browserResponse.Content.ReadAsStreamAsync(ct));
        foreach (var reader in new[] { bearerEvents, queryEvents, browserEvents })
        {
            (await reader.ReadLineAsync(ct)).Should().StartWith("data: ");
            (await reader.ReadLineAsync(ct)).Should().BeEmpty();
        }
        using var rotation = await bearer.PostAsJsonAsync("/api/config",
            new
            {
                changes = queryOnly
                ? new Dictionary<string, object> { ["WebUI.AllowInsecureTokenQuery"] = false }
                : new Dictionary<string, object> { ["WebUI.Token"] = "fixture-rotated-token" }
            }, ct);
        rotation.EnsureSuccessStatusCode();
        reloader.Acknowledge("rotation-stream-test", reloader.Revision);
        if (queryOnly)
        {
            string? bearerEvent;
            do { bearerEvent = await bearerEvents.ReadLineAsync(ct); }
            while (bearerEvent != null && !bearerEvent.Contains("rotation-stream-test"));
            bearerEvent.Should().Contain("rotation-stream-test");
        }
        else (await bearerEvents.ReadLineAsync(ct)).Should().BeNull();
        (await queryEvents.ReadLineAsync(ct)).Should().BeNull();
        string? browserEvent;
        do { browserEvent = await browserEvents.ReadLineAsync(ct); }
        while (browserEvent != null && !browserEvent.Contains("rotation-stream-test"));
        browserEvent.Should().Contain("rotation-stream-test");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoginCannotStampOldPasswordProofWithNewCredentials(bool standalone)
    {
        await using var host = standalone ? null : new TorrentarrWebApplicationFactory();
        await using var web = standalone ? new StandaloneRadarrEndpointTests.StandaloneFactory() : null;
        using var hasher = new PausedPasswordHasher();
        void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPasswordHasher>();
            services.AddSingleton<IPasswordHasher>(hasher);
        });
        await using var configuredHost = host?.WithWebHostBuilder(Configure);
        await using var configuredWeb = web?.WithWebHostBuilder(Configure);
        var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false };
        using var setupClient = standalone ? configuredWeb!.CreateClient(options) : configuredHost!.CreateClient(options);
        using var loginClient = standalone ? configuredWeb!.CreateClient(options) : configuredHost!.CreateClient(options);
        var services = standalone ? configuredWeb!.Services : configuredHost!.Services;
        var config = services.GetRequiredService<TorrentarrConfig>();
        var reloader = services.GetRequiredService<IConfigReloader>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        setupClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.WebUI.Token);
        var credentials = new { username = "fixture", password = "old-fixture-password" };
        using var setup = await setupClient.PostAsJsonAsync("/web/auth/set-password", credentials, ct);
        setup.EnsureSuccessStatusCode();
        var pendingLogin = Task.Run(() => loginClient.PostAsJsonAsync("/web/login", credentials, ct), ct);
        try
        {
            await hasher.Started.Task.WaitAsync(ct);
            var candidate = new ConfigurationLoader(reloader.ConfigPath).Load(persistMigrations: false);
            candidate.WebUI.PasswordHash = hasher.HashPassword("new-fixture-password");
            reloader.Apply(candidate).Should().BeTrue();
        }
        finally { hasher.Release.Set(); }
        using var rejected = await pendingLogin;
        (await loginClient.GetFromJsonAsync<JsonElement>("/web/session", ct)).GetProperty("authenticated").GetBoolean().Should().BeFalse();
        rejected.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var accepted = await loginClient.PostAsJsonAsync("/web/login", new { username = "fixture", password = "new-fixture-password" }, ct);
        accepted.EnsureSuccessStatusCode();
        (await loginClient.GetFromJsonAsync<JsonElement>("/web/session", ct)).GetProperty("authenticated").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public async Task PasswordSetupPreservesManualConfigEditAndRejectsStaleAuthorization(bool standalone, bool beforeHash, bool rotateToken)
    {
        await using var host = standalone ? null : new TorrentarrWebApplicationFactory();
        await using var web = standalone ? new StandaloneRadarrEndpointTests.StandaloneFactory() : null;
        using var hasher = new PausedHashPasswordHasher();
        void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPasswordHasher>();
            services.AddSingleton<IPasswordHasher>(hasher);
        });
        await using var configuredHost = host?.WithWebHostBuilder(Configure);
        await using var configuredWeb = web?.WithWebHostBuilder(Configure);
        var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false };
        using var previous = standalone ? configuredWeb!.CreateClient(options) : configuredHost!.CreateClient(options);
        using var current = standalone ? configuredWeb!.CreateClient(options) : configuredHost!.CreateClient(options);
        var services = standalone ? configuredWeb!.Services : configuredHost!.Services;
        var config = services.GetRequiredService<TorrentarrConfig>();
        var reloader = services.GetRequiredService<IConfigReloader>();
        var loader = new ConfigurationLoader(reloader.ConfigPath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var initialToken = config.WebUI.Token;
        previous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", initialToken);
        const string rotated = "fixture-manually-rotated-token";
        current.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rotateToken ? rotated : initialToken);
        var credentials = new { username = "fixture", password = "fixture-password" };
        string ManualEdit()
        {
            var candidate = loader.Load(persistMigrations: false);
            if (rotateToken) candidate.WebUI.Token = rotated;
            candidate.Settings.LoopSleepTimer = 17;
            var edited = loader.SerializeConfig(candidate);
            // Deliberately model a text editor, not Torrentarr's coordinated config writer.
            File.WriteAllText(reloader.ConfigPath, edited);
            return edited;
        }
        string editedText;
        if (beforeHash)
        {
            editedText = ManualEdit();
            hasher.Release.Set();
        }
        else editedText = "";
        var pending = Task.Run(() => previous.PostAsJsonAsync("/web/auth/set-password", credentials, ct), ct);
        try
        {
            if (!beforeHash)
            {
                await hasher.Started.Task.WaitAsync(ct);
                editedText = ManualEdit();
                // The normal watcher/reload cannot acquire publication while hashing.
                reloader.ReloadConfig().Should().BeFalse();
            }
        }
        finally { hasher.Release.Set(); }
        using var rejected = await pending;
        if (beforeHash && !rotateToken)
        {
            rejected.EnsureSuccessStatusCode();
            var saved = loader.Load(persistMigrations: false);
            saved.WebUI.Token.Should().Be(initialToken);
            saved.Settings.LoopSleepTimer.Should().Be(17);
            hasher.VerifyPassword(credentials.password, saved.WebUI.PasswordHash).Should().BeTrue();
            hasher.Calls.Should().Be(1);
            return;
        }
        rejected.StatusCode.Should().Be(HttpStatusCode.Conflict);
        File.ReadAllText(reloader.ConfigPath).Should().Be(editedText);
        loader.Load(persistMigrations: false).WebUI.PasswordHash.Should().BeEmpty();
        if (beforeHash) hasher.Calls.Should().Be(0);
        else hasher.Calls.Should().Be(1);
        reloader.ReloadConfig().Should().BeTrue();
        using var oldToken = await previous.GetAsync("/api/config/status", ct);
        oldToken.StatusCode.Should().Be(rotateToken ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        using var retry = await current.PostAsJsonAsync("/web/auth/set-password", credentials, ct);
        retry.EnsureSuccessStatusCode();
        var persisted = loader.Load(persistMigrations: false);
        persisted.WebUI.Token.Should().Be(rotateToken ? rotated : initialToken);
        persisted.Settings.LoopSleepTimer.Should().Be(17);
        hasher.VerifyPassword(credentials.password, persisted.WebUI.PasswordHash).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoordinatedConfigWriteWaitsForPasswordSetupAndPreservesBothChanges(bool standalone)
    {
        await using var host = standalone ? null : new TorrentarrWebApplicationFactory();
        await using var web = standalone ? new StandaloneRadarrEndpointTests.StandaloneFactory() : null;
        using var hasher = new PausedHashPasswordHasher();
        void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPasswordHasher>();
            services.AddSingleton<IPasswordHasher>(hasher);
        });
        await using var configuredHost = host?.WithWebHostBuilder(Configure);
        await using var configuredWeb = web?.WithWebHostBuilder(Configure);
        var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false };
        using var password = standalone ? configuredWeb!.CreateClient(options) : configuredHost!.CreateClient(options);
        using var writer = standalone ? configuredWeb!.CreateClient(options) : configuredHost!.CreateClient(options);
        var services = standalone ? configuredWeb!.Services : configuredHost!.Services;
        var config = services.GetRequiredService<TorrentarrConfig>();
        var reloader = services.GetRequiredService<IConfigReloader>();
        var loader = new ConfigurationLoader(reloader.ConfigPath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var initialToken = config.WebUI.Token;
        password.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", initialToken);
        writer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", initialToken);
        const string rotated = "fixture-coordinated-token";
        var credentials = new { username = "fixture", password = "fixture-password" };
        var pending = Task.Run(() => password.PostAsJsonAsync("/web/auth/set-password", credentials, ct), ct);
        Task<HttpResponseMessage>? pendingSave = null;
        try
        {
            await hasher.Started.Task.WaitAsync(ct);
            var candidate = loader.Load(persistMigrations: false);
            candidate.WebUI.Token = rotated;
            FluentActions.Invoking(() => loader.SaveConfig(candidate)).Should().Throw<ConfigurationBusyException>();
            reloader.ReloadConfig().Should().BeFalse();
            pendingSave = writer.PostAsJsonAsync("/api/config", new
            {
                changes = new Dictionary<string, object>
                {
                    ["WebUI.Token"] = rotated,
                    ["Settings.LoopSleepTimer"] = 17
                }
            }, ct);
            await Task.Delay(150, ct);
            pendingSave.IsCompleted.Should().BeFalse();
            loader.Load(persistMigrations: false).WebUI.Token.Should().Be(initialToken);
        }
        finally { hasher.Release.Set(); }
        using var accepted = await pending;
        accepted.EnsureSuccessStatusCode();
        using var saved = await pendingSave!;
        saved.EnsureSuccessStatusCode();
        var persisted = loader.Load(persistMigrations: false);
        persisted.WebUI.Token.Should().Be(rotated);
        persisted.Settings.LoopSleepTimer.Should().Be(17);
        hasher.VerifyPassword(credentials.password, persisted.WebUI.PasswordHash).Should().BeTrue();
    }

    private sealed class PausedHashPasswordHasher : IPasswordHasher, IDisposable
    {
        private readonly BCryptPasswordHasher _inner = new();
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public string HashPassword(string password)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Started.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Fixture hash was not released.");
            }
            return _inner.HashPassword(password);
        }
        public bool VerifyPassword(string password, string hash) => _inner.VerifyPassword(password, hash);
        public void Dispose() => Release.Dispose();
    }

    private sealed class PausedPasswordHasher : IPasswordHasher, IDisposable
    {
        private readonly BCryptPasswordHasher _inner = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public string HashPassword(string password) => _inner.HashPassword(password);
        public bool VerifyPassword(string password, string hash)
        {
            if (password == "old-fixture-password")
            {
                Started.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Fixture login was not released.");
            }
            return _inner.VerifyPassword(password, hash);
        }
        public void Dispose() => Release.Dispose();
    }

    [Fact]
    public async Task ConfigWriteRechecksRevocationAfterWaitingForPublication()
    {
        var root = Path.Combine(Path.GetTempPath(), "auth-publication-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var config = new TorrentarrConfig { WebUI = new() { Token = "old-token" } };
            var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writes = 0;
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(config);
            builder.Services.AddWebUIAuthentication(config, root);
            await using var app = builder.Build();
            app.UseAuthentication();
            app.UseWebUIAccessControl();
            app.Use(async (context, next) =>
            {
                admitted.TrySetResult();
                await release.Task.WaitAsync(context.RequestAborted);
                await next(context);
            });
            app.UseConfigPublication(Path.Combine(root, "config.toml"));
            app.MapPost("/api/config", () => { Interlocked.Increment(ref writes); return Results.Ok(); });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StartAsync(timeout.Token);
            using var client = app.GetTestClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "old-token");
            var pending = client.PostAsJsonAsync("/api/config", new { }, timeout.Token);
            try
            {
                await admitted.Task.WaitAsync(timeout.Token);
                config.WebUI = new WebUIConfig { Token = "new-token" };
            }
            finally { release.TrySetResult(); }
            using var rejected = await pending;
            rejected.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            writes.Should().Be(0);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "new-token");
            using var accepted = await client.PostAsJsonAsync("/api/config", new { }, timeout.Token);
            accepted.EnsureSuccessStatusCode();
            writes.Should().Be(1);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, "none")]
    [InlineData(true, "none")]
    [InlineData(false, "logout")]
    [InlineData(true, "logout")]
    [InlineData(false, "policy")]
    [InlineData(true, "policy")]
    public async Task PasswordResetCannotUseSessionRevokedDuringAntiforgery(bool standalone, string revoke)
    {
        await using var host = standalone ? null : new TorrentarrWebApplicationFactory();
        await using var web = standalone ? new StandaloneRadarrEndpointTests.StandaloneFactory() : null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var antiforgery = new Mock<IAntiforgery>();
        antiforgery.Setup(a => a.IsRequestValidAsync(It.IsAny<HttpContext>())).Returns(async (HttpContext ctx) =>
        {
            if (ctx.Request.Path == "/web/auth/set-password")
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ctx.RequestAborted);
            }
            return true;
        });
        void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IAntiforgery>();
            services.AddSingleton(antiforgery.Object);
        });
        await using var configuredHost = host?.WithWebHostBuilder(Configure);
        await using var configuredWeb = web?.WithWebHostBuilder(Configure);
        var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false };
        using var browser = standalone ? configuredWeb!.CreateClient(options) : configuredHost!.CreateClient(options);
        using var bearer = standalone ? configuredWeb!.CreateClient(options) : configuredHost!.CreateClient(options);
        var services = standalone ? configuredWeb!.Services : configuredHost!.Services;
        var config = services.GetRequiredService<TorrentarrConfig>();
        var loader = services.GetRequiredService<ConfigurationLoader>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var credentials = new { username = "fixture", password = "fixture-old-password" };
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.WebUI.Token);
        using var setup = await bearer.PostAsJsonAsync("/web/auth/set-password", credentials, ct);
        setup.EnsureSuccessStatusCode();
        using var login = await browser.PostAsJsonAsync("/web/login", credentials, ct);
        login.EnsureSuccessStatusCode();
        browser.DefaultRequestHeaders.Add("X-CSRF-Token", "fixture-valid-antiforgery-proof");
        var before = File.ReadAllText(loader.ConfigPath);
        var pending = browser.PostAsJsonAsync("/web/auth/set-password", new { username = "fixture", password = "fixture-new-password" }, ct);
        try
        {
            await started.Task.WaitAsync(ct);
            if (revoke == "logout")
            {
                using var logout = await browser.PostAsync("/web/logout", null, ct);
                logout.StatusCode.Should().Be(HttpStatusCode.Redirect);
            }
            else if (revoke == "policy")
            {
                var updated = loader.Load(persistMigrations: false);
                updated.WebUI.PasswordHash = services.GetRequiredService<IPasswordHasher>().HashPassword("fixture-other-password");
                // Simulate a newly published policy and its persisted contents while validation was paused.
                before = loader.SerializeConfig(updated);
                File.WriteAllText(loader.ConfigPath, before);
                config.Apply(updated, config.LatestRevision + 1);
            }
        }
        finally { release.TrySetResult(); }
        using var response = await pending;
        if (revoke != "none")
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            File.ReadAllText(loader.ConfigPath).Should().Be(before);
            var retained = revoke == "policy" ? new { username = "fixture", password = "fixture-other-password" } : credentials;
            using var stillValid = await browser.PostAsJsonAsync("/web/login", retained, ct);
            stillValid.EnsureSuccessStatusCode();
        }
        else response.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryPasswordResetRevokesExistingStatisticsCookieStream(bool standalone)
    {
        await using var host = standalone ? null : new TorrentarrWebApplicationFactory();
        await using var web = standalone ? new StandaloneRadarrEndpointTests.StandaloneFactory() : null;
        var options = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false };
        using var browser = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        using var bearer = standalone ? web!.CreateClient(options) : host!.CreateClient(options);
        var services = standalone ? web!.Services : host!.Services;
        var config = services.GetRequiredService<TorrentarrConfig>();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.WebUI.Token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var credentials = new { username = "fixture", password = "fixture-old-password" };
        using var setup = await bearer.PostAsJsonAsync("/web/auth/set-password", credentials, ct);
        setup.EnsureSuccessStatusCode();
        using var login = await browser.PostAsJsonAsync("/web/login", credentials, ct);
        login.EnsureSuccessStatusCode();
        var session = await browser.GetFromJsonAsync<JsonElement>("/web/session", ct);
        browser.DefaultRequestHeaders.Add("X-CSRF-Token", session.GetProperty("csrfToken").GetString());
        using var response = await browser.GetAsync("/web/stats/events", HttpCompletionOption.ResponseHeadersRead, ct);
        using var events = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        (await events.ReadLineAsync(ct)).Should().StartWith("data: ");
        (await events.ReadLineAsync(ct)).Should().BeEmpty();
        using var reset = await browser.PostAsJsonAsync("/web/auth/set-password", new { username = "fixture", password = "fixture-new-password" }, ct);
        reset.EnsureSuccessStatusCode();
        services.GetRequiredService<StatisticsEvents>().Publish();
        (await events.ReadLineAsync(ct)).Should().BeNull();
        (await browser.GetFromJsonAsync<JsonElement>("/web/session", ct)).GetProperty("authenticated").GetBoolean().Should().BeFalse();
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
        var expected = passwordSetup ? "auth-transition-test" : "\"theme\":\"Dark\"";
        string? bearerEvent;
        do { bearerEvent = await bearerEvents.ReadLineAsync(timeout.Token); }
        while (bearerEvent != null && !bearerEvent.Contains(expected));
        bearerEvent.Should().Contain(expected);
        using var rejected = await anonymous.GetAsync(eventsPath, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        rejected.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await bearer.GetAsync("/api/config/status", timeout.Token)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await bearer.PostAsJsonAsync("/api/config", new { changes = new Dictionary<string, object>() }, timeout.Token))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }
}

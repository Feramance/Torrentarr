extern alias Standalone;
using Torrentarr.Infrastructure.Endpoints;

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Moq;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using System.Net.Http.Json;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWebCatalog")]
public class StandaloneRadarrEndpointTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConfigNewInstancesRejectAmbiguousRuntimeModesWithoutPersistingThem(bool standalone, bool requestedMode)
    {
        var names = new[] { "TORRENTARR_OVERRIDES_SEARCH_ONLY", "TORRENTARR_OVERRIDES_PROCESSING_ONLY" };
        var previous = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in names) Environment.SetEnvironmentVariable(name, "true");
            if (standalone)
            {
                await using var factory = new StandaloneFactory();
                using var client = factory.CreateClient();
                await Verify(client, factory.Services);
            }
            else
            {
                await using var factory = new TorrentarrWebApplicationFactory();
                using var client = factory.CreateClientWithApiToken();
                await Verify(client, factory.Services);
            }
        }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }

        async Task Verify(HttpClient client, IServiceProvider services)
        {
            var config = services.GetRequiredService<TorrentarrConfig>();
            var loader = services.GetRequiredService<ConfigurationLoader>();
            var before = File.ReadAllText(loader.ConfigPath);
            using var arrResponse = await client.PostAsJsonAsync("/web/config", new
            {
                changes = new Dictionary<string, object>
                {
                    ["Lidarr-runtime-fixture"] = new { URI = "CHANGE_ME", Category = "music-runtime-fixture", Managed = false, SearchOnly = requestedMode, ProcessingOnly = requestedMode }
                }
            });
            arrResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await arrResponse.Content.ReadAsStringAsync()).Should().Contain("runtime mode environment overrides");
            using var clientResponse = await client.PostAsJsonAsync("/web/config", new
            {
                changes = new Dictionary<string, object>
                {
                    ["TorrentClient.runtime-fixture"] = new { Host = "CHANGE_ME", Disabled = requestedMode }
                }
            });
            clientResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await clientResponse.Content.ReadAsStringAsync()).Should().Contain("search-only environment override");
            config.ArrInstances.Should().NotContainKey("Lidarr-runtime-fixture");
            config.TorrentClients.Should().NotContainKey("runtime-fixture");
            File.ReadAllText(loader.ConfigPath).Should().Be(before);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigNewClientWithNamedOverrideIsRejectedWithoutSaving(bool standalone)
    {
        const string variable = "TORRENTARR_CLIENT_AUDIT_NAMED_FIXTURE_DISABLED";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "true");
            if (standalone)
            {
                await using var factory = new StandaloneFactory();
                using var client = factory.CreateClient();
                await Verify(client, factory.Services);
            }
            else
            {
                await using var factory = new TorrentarrWebApplicationFactory();
                using var client = factory.CreateClientWithApiToken();
                await Verify(client, factory.Services);
            }
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }

        static async Task Verify(HttpClient client, IServiceProvider services)
        {
            using var allowed = await client.PostAsJsonAsync("/web/config", new
            {
                changes = new Dictionary<string, object> { ["Settings.LoopSleepTimer"] = 19 }
            });
            allowed.IsSuccessStatusCode.Should().BeTrue(await allowed.Content.ReadAsStringAsync());
            var config = services.GetRequiredService<TorrentarrConfig>();
            var loader = services.GetRequiredService<ConfigurationLoader>();
            var before = File.ReadAllText(loader.ConfigPath);
            foreach (var requested in new[] { false, true })
            {
                using var response = await client.PostAsJsonAsync("/web/config", new
                {
                    changes = new Dictionary<string, object>
                    {
                        ["TorrentClient.audit-named-fixture"] = new { Host = "CHANGE_ME", Disabled = requested }
                    }
                });
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await response.Content.ReadAsStringAsync()).Should().Contain("environment overrides for torrent client 'audit-named-fixture'");
                config.TorrentClients.Should().NotContainKey("audit-named-fixture");
                File.ReadAllText(loader.ConfigPath).Should().Be(before);
            }
        }
    }

    [Theory]
    [InlineData(false, "/web/config")]
    [InlineData(false, "/api/config")]
    [InlineData(true, "/web/config")]
    [InlineData(true, "/api/config")]
    public async Task ClientConfigPaths_RejectAmbiguousLiteralIdsAndPreserveIdentityCase(bool standalone, string endpoint)
    {
        if (standalone)
        {
            await using var factory = new StandaloneFactory();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
            await Verify(client, factory.Services);
        }
        else
        {
            await using var factory = new TorrentarrWebApplicationFactory();
            using var client = factory.CreateClientWithApiToken();
            await Verify(client, factory.Services);
        }

        async Task Verify(HttpClient client, IServiceProvider services)
        {
            var config = services.GetRequiredService<TorrentarrConfig>();
            var loader = services.GetRequiredService<ConfigurationLoader>();
            config.TorrentClients["seed"] = new() { Disabled = true, Host = "fixture", Password = "fixture-secret", APIKey = "fixture-key" };
            config.TorrentClients["seed.Disabled"] = new() { Disabled = true, Host = "other" };
            loader.SaveConfig(config);
            var baseline = File.ReadAllText(loader.ConfigPath);

            async Task Reject(Dictionary<string, object?> changes, string expected)
            {
                using var response = await client.PostAsJsonAsync(endpoint, new { changes });
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
                (await response.Content.ReadAsStringAsync()).Should().Contain(expected);
                File.ReadAllText(loader.ConfigPath).Should().Be(baseline);
                config.TorrentClients["seed"].Disabled.Should().BeTrue();
                config.TorrentClients["seed.Disabled"].Host.Should().Be("other");
            }

            await Reject(new() { ["TorrentClient.seed.Disabled"] = null }, "ambiguous");
            await Reject(new() { ["torrentclient.SEED.DISABLED.Host"] = "wrong" }, "ambiguous");
            await Reject(new() { ["TorrentClient.seed.Host"] = "wrong", ["TorrentClient.SEED.Port"] = 1234 }, "case");
            var replacement = new Dictionary<string, TorrentClientInstanceConfig>(config.TorrentClients)
            { ["seed.Host"] = new() { Disabled = true } };
            await Reject(new() { ["TorrentClient"] = replacement, ["TorrentClient.SeEd.HoSt"] = null }, "ambiguous");
            await Reject(new() { ["TorrentClient.seed.Port"] = 1234, ["TorrentClient"] = replacement }, "must precede");

            using (var normal = await client.PostAsJsonAsync(endpoint,
                new { changes = new Dictionary<string, object> { ["torrentclient.SEED.Host"] = "updated", ["torrentclient.SEED.Password"] = "fixture-secret", ["torrentclient.SEED.APIKey"] = "fixture-key" } }))
                normal.StatusCode.Should().Be(HttpStatusCode.OK, await normal.Content.ReadAsStringAsync());
            config.TorrentClients.Should().ContainKey("seed").And.NotContainKey("SEED");
            config.TorrentClients["seed"].Host.Should().Be("updated");
            config.TorrentClients["seed.Disabled"].Host.Should().Be("other");

            // A whole literal map is not parsed as a dotted path and can repair historical IDs.
            var repaired = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, TorrentClientInstanceConfig>>(
                Newtonsoft.Json.JsonConvert.SerializeObject(config.TorrentClients))!;
            repaired.Remove("seed.Disabled");
            repaired["SEED"] = repaired["seed"];
            repaired.Remove("seed");
            using (var whole = await client.PostAsJsonAsync(endpoint,
                new { changes = new Dictionary<string, object> { ["torrentclient"] = repaired } }))
                whole.StatusCode.Should().Be(HttpStatusCode.OK, await whole.Content.ReadAsStringAsync());
            config.TorrentClients.Should().NotContainKey("seed.Disabled");
            config.TorrentClients["seed"].Disabled.Should().BeTrue();
            config.TorrentClients["seed"].Password.Should().Be("fixture-secret");
            config.TorrentClients["seed"].APIKey.Should().Be("fixture-key");

            using (var delete = await client.PostAsJsonAsync(endpoint,
                new { changes = new Dictionary<string, object?> { ["TorrentClient.SEED"] = null } }))
                delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());
            config.TorrentClients.Should().NotContainKey("seed").And.NotContainKey("SEED");
            new ConfigurationLoader(loader.ConfigPath).Load(persistMigrations: false).TorrentClients.Should().NotContainKey("seed");
        }
    }

    [Fact]
    public async Task StandaloneApiConfigRequiresBearerAndReturnsRedactedTypedJson()
    {
        await using var factory = new StandaloneFactory(authDisabled: false);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        using var unauthorized = await client.GetAsync("/api/config");
        unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
        using var response = await client.GetAsync("/api/config");
        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        json.GetProperty("WebUI").GetProperty("Token").GetString().Should().Be(WebUIAuthHelpers.RedactedPlaceholder);
        json.GetProperty("ArrInstances").GetProperty("Radarr").GetProperty("Category").GetString().Should().Be("movies");
        (await response.Content.ReadAsStringAsync()).Should().NotContain("standalone-test");
    }

    [Theory]
    [InlineData("/api/arr/rejection-rules")]
    [InlineData("/web/arr/rejection-rules")]
    public async Task StandaloneArrRejectionRuleEndpointsUseSharedAuthenticatedContract(string path)
    {
        await using var factory = new StandaloneFactory(authDisabled: false);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using var unauthorized = await client.PostAsJsonAsync(path, new { arrType = "radarr" });
        unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
        using var response = await client.PostAsJsonAsync(path, new { arrType = "radarr" });
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        json.GetProperty("version").ValueKind.Should().Be(JsonValueKind.Null);
        json.GetProperty("options").GetArrayLength().Should().Be(0);
        json.GetProperty("message").GetString().Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("TorrentClient.storage-migration-fixture")]
    [InlineData("TorrentClient.qBit-storage-migration-fixture")]
    public async Task StandaloneKeepFreeSpaceProtectionOff_RequiresValidExplicitSave(string section)
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        await ConfigEndpointTests.AssertStorageMigrationSave(client,
            factory.Services.GetRequiredService<ConfigurationLoader>(), "/web/config", section);
    }

    [Fact]
    public async Task StandalonePasswordSetup_RejectsUrlAndMalformedHeaderAndAcceptsBearer()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        await SetPasswordEndpointTests.AssertBootstrapCredentialSources(client, "standalone-test");
    }

    [Theory]
    [InlineData("/web/qbit/overview?instance=missing&summary_only=true", HttpStatusCode.OK, null)]
    [InlineData("/web/qbit/overview/torrents?instance=missing&category=movies&page_size=0", HttpStatusCode.BadRequest,
        "Provide a client and category, a nonnegative page, and a positive page size.")]
    [InlineData("/web/qbit/overview/torrents?instance=missing&category=movies", HttpStatusCode.NotFound,
        "Monitored category not found for this client.")]
    public async Task SharedTorrentOverviewKeepsReadOnlyContractAcrossEntryPoints(string path, HttpStatusCode status, string? error)
    {
        JsonElement hosted;
        using (var host = new TorrentarrWebApplicationFactory())
        using (var client = host.CreateClientWithApiToken())
            hosted = await Read(client);

        await using var standalone = new StandaloneFactory();
        using var standaloneClient = standalone.CreateClient();
        JsonElement.DeepEquals(hosted, await Read(standaloneClient)).Should().BeTrue();

        async Task<JsonElement> Read(HttpClient client)
        {
            using var response = await client.GetAsync(path);
            response.StatusCode.Should().Be(status);
            response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (error != null) body.GetProperty("error").GetString().Should().Be(error);
            else
            {
                body.GetProperty("ready").GetBoolean().Should().BeTrue();
                foreach (var list in new[] { "instances", "categories", "summaries", "matchingSummaries" })
                    body.GetProperty(list).GetArrayLength().Should().Be(0);
                body.GetProperty("observations").EnumerateObject().Should().BeEmpty();
            }
            return body;
        }
    }

    [Fact]
    public async Task StandaloneReconnect_UnknownClientReturnsNotFound()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        var response = await client.PostAsync("/web/torrent-clients/no-such-client/reconnect", null);
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Standalone_CorsPolicyChangesWithoutRestart()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        await CorsEndpointTests.AssertLivePolicyAsync(client, factory.Services.GetRequiredService<TorrentarrConfig>());
    }


    [Fact]
    public async Task StandaloneApplicationStatus_DoesNotWaitForWorkersItDoesNotLaunch()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        var reloader = factory.Services.GetRequiredService<IConfigReloader>();
        var candidate = new ConfigurationLoader(reloader.ConfigPath).Load();
        candidate.ArrInstances["Radarr"].Managed = true;
        reloader.Apply(candidate).Should().BeTrue();
        var status = await client.GetFromJsonAsync<JsonElement>("/web/config/status");
        status.GetProperty("state").GetString().Should().Be("applied");
        status.GetProperty("components").TryGetProperty("worker:Radarr", out _).Should().BeFalse();
    }

    [Fact]
    public async Task StandaloneLiveUrlBaseChange_RefreshesCookiePathsAndClearedHtmlBase()
    {
        await using var factory = new StandaloneFactory("/old");
        using var client = factory.CreateClient();
        var reloader = factory.Services.GetRequiredService<IConfigReloader>();
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        options.Get(CookieAuthenticationDefaults.AuthenticationScheme).Cookie.Path.Should().Be("/old/");
        var candidate = new ConfigurationLoader(reloader.ConfigPath).Load();
        candidate.WebUI.UrlBase = "/new";
        candidate.WebUI.AuthDisabled = false;
        candidate.WebUI.LocalAuthEnabled = true;
        candidate.WebUI.Username = "fixture";
        candidate.WebUI.PasswordHash = BCrypt.Net.BCrypt.HashPassword("fixture-password", 10);
        reloader.Apply(candidate).Should().BeTrue();
        var cookie = options.Get(CookieAuthenticationDefaults.AuthenticationScheme);
        cookie.Cookie.Path.Should().Be("/new/");
        cookie.LoginPath.Value.Should().Be("/new/login");
        cookie.AccessDeniedPath.Value.Should().Be("/new/login");
        using var browser = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var login = await browser.PostAsJsonAsync("/new/web/login", new { username = "fixture", password = "fixture-password" });
        login.EnsureSuccessStatusCode();
        login.Headers.GetValues("Set-Cookie").Should().Contain(value => value.Contains("path=/new/", StringComparison.OrdinalIgnoreCase));
        (await browser.GetFromJsonAsync<JsonElement>("/new/web/session")).GetProperty("authenticated").GetBoolean().Should().BeTrue();
        candidate = new ConfigurationLoader(reloader.ConfigPath).Load();
        candidate.WebUI.UrlBase = "";
        reloader.Apply(candidate).Should().BeTrue();
        (await client.GetStringAsync("/ui")).Should().Contain("<base href=\"/\">");
    }

    [Fact]
    public async Task StandaloneEvents_SendInitialConfigurationSnapshot()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await client.GetAsync("/web/config/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        (await reader.ReadLineAsync(timeout.Token)).Should().StartWith("data: ");
    }

    [Fact]
    public async Task StandaloneStoredCredentials_RejectEditedIdentity()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.ArrInstances["Radarr-original"] = new() { Type = "radarr", URI = "http://127.0.0.1:1", APIKey = "fixture-secret" };
        var response = await client.PostAsJsonAsync("/web/arr/test-connection", new { arrType = "radarr", instanceKey = "Radarr-original", uri = "http://127.0.0.1:2" });
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("success").GetBoolean().Should().BeFalse();
        result.GetProperty("message").GetString().Should().Be("Enter the API key again to test changed connection settings.");
    }

    [Fact]
    public async Task StandaloneTorrentTagMigrationQueuesWhileSettingsCanBeSaved()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var reloader = factory.Services.GetRequiredService<IConfigReloader>();
        using var processing = ConfigMutationGuard.EnterProcessing(reloader.ConfigPath);
        using var migration = await client.PostAsJsonAsync("/web/torrent-tag-migration",
            new { clients = new[] { new { clientId = "missing", legacyTags = new[] { "qBitrr-ignored" } } } }, deadline.Token);
        migration.StatusCode.Should().Be(System.Net.HttpStatusCode.Accepted);
        using var saved = await client.PostAsJsonAsync("/web/config", new { changes = new Dictionary<string, object> { ["Settings.LoopSleepTimer"] = 13 } }, deadline.Token);
        saved.EnsureSuccessStatusCode();
        while (true)
        {
            var job = await client.GetFromJsonAsync<JsonElement>(migration.Headers.Location, deadline.Token);
            var state = job.GetProperty("state").GetString();
            if (state is "completed" or "failed")
            {
                state.Should().Be("completed", job.ToString());
                job.GetProperty("result")[0].GetProperty("error").GetString().Should().Contain("unavailable");
                break;
            }
            await Task.Delay(50, deadline.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneMappingSave_PersistsWhileProcessing(bool canonical)
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        var reloader = factory.Services.GetRequiredService<IConfigReloader>();
        var name = canonical ? "mapping" : "qBit-mapping";
        var initial = new TorrentClientInstanceConfig { Host = "fixture", Disabled = true };
        config.TorrentClients[name] = initial;
        using var processing = ConfigMutationGuard.EnterProcessing(reloader.ConfigPath);
        var expected = new[] { new PathMappingConfig { ClientPath = "/downloads", LocalPath = Path.GetTempPath() } };
        var response = await client.PostAsJsonAsync("/web/config", new
        {
            changes = new Dictionary<string, object> { ["TorrentClient." + name + ".Maintenance.PathMappings"] = expected }
        });
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        new ConfigurationLoader(reloader.ConfigPath).Load().GetTorrentClient(name)!.Maintenance.PathMappings
            .Should().BeEquivalentTo(expected);
    }

    [Theory]
    [InlineData("/web/maintenance/preview", "SharePolicy")]
    [InlineData("/web/maintenance/preview", 8)]
    [InlineData("/web/maintenance/run", "SharePolicy")]
    [InlineData("/web/maintenance/run", 8)]
    public async Task StandaloneMaintenance_RejectsRemovedOperation(string endpoint, object operation)
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync(endpoint, new { operations = new[] { operation } });
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task StandaloneLegacyListsClampPageSizeWithoutChangingTheirOneBasedContract()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        foreach (var route in new[] { "movies", "episodes", "torrents" })
            foreach (var (requested, expected) in new[] { (int.MinValue, 1), (0, 1), (50, 50), (int.MaxValue, 1000) })
            {
                var result = await client.GetFromJsonAsync<JsonElement>($"/web/{route}?page=1&pageSize={requested}");
                result.GetProperty("page").GetInt32().Should().Be(1);
                result.GetProperty("pageSize").GetInt32().Should().Be(expected);
                result.GetProperty("totalPages").GetInt32().Should().BeGreaterThanOrEqualTo(0);
            }
    }

    [Fact]
    public async Task StandaloneRadarr_FiltersBeforePaging_AndKeepsItsContract()
    {
        using var factory = new StandaloneFactory();
        var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        for (var i = 0; i < 55; i++)
            db.Movies.Add(new MoviesFilesModel
            {
                EntryId = i + 1,
                ArrInstance = "Radarr",
                ArrId = i + 1,
                TmdbId = i + 1,
                Title = $"Movie {i:00}",
                Year = 2000 + i,
                Monitored = true,
                HasFile = i < 50,
                MovieFileId = i < 50 ? i + 1 : 0,
                Reason = i < 50 ? "Quality" : "Missing",
                Searched = true
            });
        await db.SaveChangesAsync();
        async Task<JsonElement> Get(string query)
        {
            var response = await client.GetAsync("/web/radarr/movies/movies?" + query);
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        }
        var first = await Get("page=0&page_size=50");
        var second = await Get("page=1&page_size=50");
        first.GetProperty("movies").GetArrayLength().Should().Be(50);
        second.GetProperty("movies").GetArrayLength().Should().Be(5);
        var firstIds = first.GetProperty("movies").EnumerateArray().Select(m => m.GetProperty("id").GetInt32());
        second.GetProperty("movies").EnumerateArray().Select(m => m.GetProperty("id").GetInt32()).Should().NotIntersectWith(firstIds);
        var filtered = await Get("page=0&page_size=2&has_file=false&reason=Missing");
        filtered.GetProperty("total").GetInt32().Should().Be(5);
        filtered.GetProperty("movies").GetArrayLength().Should().Be(2);
        foreach (var movie in filtered.GetProperty("movies").EnumerateArray())
        {
            movie.GetProperty("hasFile").GetBoolean().Should().BeFalse();
            movie.GetProperty("reason").GetString().Should().Be("Missing");
            movie.GetProperty("searched").GetBoolean().Should().BeTrue();
            movie.GetProperty("tmdbId").GetInt32().Should().BePositive();
            movie.GetProperty("arrId").GetInt32().Should().BePositive();
            movie.GetProperty("arrInstance").GetString().Should().Be("Radarr");
        }
        filtered.GetProperty("counts").GetProperty("available").GetInt32().Should().Be(50);
        filtered.GetProperty("counts").GetProperty("missing").GetInt32().Should().Be(5);
        (await Get("page=0&page_size=50&q=absent")).GetProperty("total").GetInt32().Should().Be(0);
        (await Get("page=0&pageSize=2")).GetProperty("movies").GetArrayLength().Should().Be(2);
        (await Get("page=0&pageSize=2147483647")).GetProperty("page_size").GetInt32().Should().Be(1000);
        var lower = await Get("page=0&page_size=0&pageSize=50");
        lower.GetProperty("page_size").GetInt32().Should().Be(1);
        lower.GetProperty("movies").GetArrayLength().Should().Be(1);
        var beyondEnd = await Get("page=2147483647&page_size=2");
        beyondEnd.GetProperty("movies").GetArrayLength().Should().Be(0);
        beyondEnd.GetProperty("total").GetInt32().Should().Be(55);
    }

    [Fact]
    public async Task StandaloneRadarr_AppliesDocumentedMovieFiltersBeforePaging()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var rows = new (int Year, bool Monitored, bool QualityMet, bool IsRequest)[]
        {
            (2019, true, true, true), (2020, true, true, true), (2021, true, true, true),
            (2022, false, true, true), (2022, true, false, true), (2022, true, true, false),
            (2023, true, true, true)
        };
        db.Movies.AddRange(rows.Select((row, i) => new MoviesFilesModel
        {
            EntryId = i + 1,
            ArrId = i + 1,
            ArrInstance = "Radarr",
            Title = $"Fixture movie {i}",
            Year = row.Year,
            Monitored = row.Monitored,
            QualityMet = row.QualityMet,
            IsRequest = row.IsRequest
        }));
        await db.SaveChangesAsync();

        const string endpoint = "/web/radarr/movies/movies";
        var full = await client.GetFromJsonAsync<JsonElement>(endpoint);
        const string filters = "year_min=2020&year_max=2022&monitored=true&quality_met=true&is_request=true";
        foreach (var (page, expectedYear) in new[] { (0, 2021), (1, 2020) })
        {
            var result = await client.GetFromJsonAsync<JsonElement>($"{endpoint}?{filters}&page={page}&pageSize=1");
            result.GetProperty("total").GetInt32().Should().Be(2);
            result.GetProperty("page_size").GetInt32().Should().Be(1);
            result.GetProperty("movies").EnumerateArray().Should().ContainSingle()
                .Which.GetProperty("year").GetInt32().Should().Be(expectedYear);
            JsonElement.DeepEquals(result.GetProperty("counts"), full.GetProperty("counts")).Should().BeTrue();
        }

        var titleSearch = await client.GetFromJsonAsync<JsonElement>($"{endpoint}?q=FIXTURE%20MOVIE%200");
        titleSearch.GetProperty("total").GetInt32().Should().Be(1);
        titleSearch.GetProperty("movies").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("title").GetString().Should().Be("Fixture movie 0");
        var unmonitored = await client.GetFromJsonAsync<JsonElement>($"{endpoint}?monitored=false");
        unmonitored.GetProperty("total").GetInt32().Should().Be(1);
        unmonitored.GetProperty("movies").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("monitored").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LidarrAlbumFiltersAndCanonicalPagingMatchAcrossEntryPoints(bool legacyAlbumFileIds)
    {
        const string endpoint = "/web/lidarr/music/albums";
        (int Id, string Title)[] hosted;
        using (var host = new AuthEnabledWebApplicationFactory())
        using (var client = host.CreateClientWithApiToken())
        {
            await Seed(host.Services);
            hosted = await Read(client, endpoint);
            (await Read(client, "/api/lidarr/music/albums")).Should().Equal(hosted);
            await ReadFlat(client, "/web/lidarr/music");
            await ReadFlat(client, "/api/lidarr/music");
        }

        await using var standalone = new StandaloneFactory(authDisabled: false);
        using var standaloneClient = standalone.CreateClient();
        standaloneClient.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
        await Seed(standalone.Services);
        (await Read(standaloneClient, endpoint)).Should().Equal(hosted);
        await ReadFlat(standaloneClient, "/web/lidarr/music");
        await ReadFlat(standaloneClient, "/api/lidarr/music");
        var legacySecondPage = await standaloneClient.GetFromJsonAsync<JsonElement>($"{endpoint}?page=2&pageSize=1");
        legacySecondPage.GetProperty("page").GetInt32().Should().Be(2);
        legacySecondPage.GetProperty("page_size").GetInt32().Should().Be(1);
        legacySecondPage.GetProperty("albums").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("album").GetProperty("title").GetString().Should().Be("F not requested");
        (await standaloneClient.GetFromJsonAsync<JsonElement>($"{endpoint}?page=1&pageSize=2147483647"))
            .GetProperty("page_size").GetInt32().Should().Be(1000);
        var legacyLower = await standaloneClient.GetFromJsonAsync<JsonElement>($"{endpoint}?page=2&pageSize=0");
        legacyLower.GetProperty("page_size").GetInt32().Should().Be(1);
        legacyLower.GetProperty("albums").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("album").GetProperty("title").GetString().Should().Be("F not requested");

        async Task Seed(IServiceProvider services)
        {
            var cfg = services.GetRequiredService<TorrentarrConfig>();
            cfg.ArrInstances["Lidarr"] = new() { Type = "lidarr", Category = "music" };
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            var rows = new (string Title, bool Monitored, bool HasFile, bool QualityMet, bool Request)[]
            {
                ("A expected", true, true, true, true), ("B expected", true, true, true, true),
                ("C unmonitored", false, true, true, true), ("D missing", true, false, true, true),
                ("E below cutoff", true, true, false, true), ("F not requested", true, true, true, false),
                ("B expected", true, true, true, true)
            };
            db.Albums.AddRange(rows.Select((row, i) => new AlbumFilesModel
            {
                EntryId = i + 1,
                ArrId = i + 1,
                ForeignAlbumId = $"fixture-{i}",
                ArrInstance = "Lidarr",
                Title = row.Title,
                Monitored = row.Monitored,
                HasFile = row.HasFile,
                AlbumFileId = legacyAlbumFileIds ? i + 1 : 0,
                QualityMet = row.QualityMet,
                IsRequest = row.Request
            }));
            db.Tracks.AddRange(rows.Select((row, i) => new TrackFilesModel
            {
                EntryId = 100 + i,
                AlbumId = i + 1,
                ArrInstance = "Lidarr",
                Title = $"Track {i}",
                TrackNumber = "1",
                Monitored = row.Monitored,
                HasFile = row.HasFile
            }));
            await db.SaveChangesAsync();
        }

        static async Task<(int Id, string Title)[]> Read(HttpClient client, string path)
        {
            const string filter = "monitored=true&has_file=true&quality_met=true&is_request=true";
            using var invalid = await client.GetAsync($"{path}?monitored=invalid");
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var albums = new List<(int Id, string Title)>();
            foreach (var page in new[] { 0, 1, 2, 3 })
            {
                var response = await client.GetFromJsonAsync<JsonElement>($"{path}?{filter}&page={page}&page_size=1");
                response.GetProperty("total").GetInt32().Should().Be(3);
                response.GetProperty("page").GetInt32().Should().Be(page);
                response.GetProperty("page_size").GetInt32().Should().Be(1);
                var rows = response.GetProperty("albums").EnumerateArray().ToArray();
                rows.Should().HaveCount(page < 3 ? 1 : 0);
                if (rows.Length == 1)
                {
                    var album = rows[0].GetProperty("album");
                    album.GetProperty("hasFile").GetBoolean().Should().BeTrue();
                    albums.Add((album.GetProperty("id").GetInt32(), album.GetProperty("title").GetString()!));
                }
            }
            albums.Should().Equal((1, "A expected"), (2, "B expected"), (7, "B expected"));
            return albums.ToArray();
        }

        static async Task ReadFlat(HttpClient client, string path)
        {
            var flat = await client.GetFromJsonAsync<JsonElement>($"{path}/albums?flat_mode=true&monitored=true&has_file=true&quality_met=true&is_request=true&page_size=1&page=2");
            flat.GetProperty("total").GetInt32().Should().Be(3);
            flat.GetProperty("tracks").EnumerateArray().Should().ContainSingle().Which.GetProperty("id").GetInt32().Should().Be(106);
            var direct = await client.GetFromJsonAsync<JsonElement>($"{path}/tracks?q=Track%206");
            direct.GetProperty("total").GetInt32().Should().Be(1);
            direct.GetProperty("tracks").EnumerateArray().Should().ContainSingle().Which.GetProperty("id").GetInt32().Should().Be(106);
        }

    }

    [Fact]
    public async Task StandaloneMaintenance_PreviewAndApplyUseRegisteredSeedingService()
    {
        await using var factory = new StandaloneFactory();
        var client = factory.CreateClient();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var response = await client.PostAsJsonAsync("/web/maintenance/preview", new MaintenancePreviewRequest());
        response.EnsureSuccessStatusCode();
        var plan = await response.Content.ReadFromJsonAsync<JsonElement>();
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ISeedingService>().Should().NotBeNull();
        // A disconnected client blocks preview, so exercise apply with a valid empty plan instead.
        config.TorrentClients.Clear();
        var maintenance = factory.Services.GetRequiredService<IMaintenanceCoordinator>();
        var empty = await maintenance.PreviewAsync(new MaintenancePreviewRequest());
        var applied = await client.PostAsJsonAsync("/web/maintenance/apply", new MaintenanceApplyRequest { PlanId = empty.PlanId });
        applied.EnsureSuccessStatusCode();
        plan.GetProperty("planId").GetString().Should().NotBeNullOrWhiteSpace();
        var status = await client.GetFromJsonAsync<JsonElement>("/web/status");
        status.TryGetProperty("qbit", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task StandaloneMaintenance_SessionEndpointsAreGone(string prefix)
    {
        await using var factory = new StandaloneFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "standalone-test");
        foreach (var command in new[] { "arm", "disarm" })
        {
            var response = await client.PostAsJsonAsync(prefix + "/maintenance/" + command, new { });
            response.StatusCode.Should().Be(System.Net.HttpStatusCode.Gone);
            (await response.Content.ReadAsStringAsync()).Should().Contain("Automatic").And.Contain("Manual");
        }
    }

    [Fact]
    public async Task StandaloneTorrentClientList_ReflectsLastProbeWithoutDoingNetworkWork()
    {
        await using var factory = new StandaloneFactory();
        var adapter = new Mock<ITorrentClient>();
        adapter.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        adapter.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("fixture-version");
        var adapterFactory = new Mock<ITorrentClientFactory>();
        adapterFactory.SetupGet(f => f.Type).Returns("qbittorrent");
        adapterFactory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(adapter.Object);
        await using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ITorrentClientFactory>();
            services.AddSingleton(adapterFactory.Object);
        }));
        using var client = configured.CreateClient();
        var config = configured.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients.Clear();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var manager = configured.Services.GetRequiredService<QBittorrentConnectionManager>();
        (await manager.InitializeAsync("one", config.TorrentClients["one"])).Should().BeTrue();

        adapter.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("health probe failed"));
        var response = await client.GetFromJsonAsync<JsonElement>("/web/torrent-clients");
        var entry = response.EnumerateArray().Single(item => item.GetProperty("id").GetString() == "one");
        entry.GetProperty("connected").GetBoolean().Should().BeTrue();
        entry.GetProperty("version").GetString().Should().Be("fixture-version");
        adapter.Verify(c => c.GetVersionAsync(It.IsAny<CancellationToken>()), Times.Once);

        (await manager.EnsureAllConnectedAsync(config.GetAllTorrentClients())).Should().Be(0);
        response = await client.GetFromJsonAsync<JsonElement>("/web/torrent-clients");
        entry = response.EnumerateArray().Single(item => item.GetProperty("id").GetString() == "one");
        entry.GetProperty("connected").GetBoolean().Should().BeFalse();
        entry.GetProperty("health").GetString().Should().Be("unknown");
        entry.GetProperty("version").ValueKind.Should().Be(JsonValueKind.Null);
        adapter.Verify(c => c.GetVersionAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task StandaloneStatus_SeparatesConfigurationFromObservedHealthWithoutProbing()
    {
        await using var factory = new StandaloneFactory();
        var adapter = new Mock<ITorrentClient>();
        adapter.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        adapter.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("fixture-version");
        var adapterFactory = new Mock<ITorrentClientFactory>();
        adapterFactory.SetupGet(f => f.Type).Returns("qbittorrent");
        adapterFactory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(adapter.Object);
        await using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ITorrentClientFactory>();
            services.AddSingleton(adapterFactory.Object);
        }));
        var client = configured.CreateClient();
        var config = configured.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients.Clear();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var unknown = await client.GetFromJsonAsync<JsonElement>("/web/status");
        var unknownClient = unknown.GetProperty("qbitInstances").GetProperty("one");
        unknownClient.GetProperty("configured").GetBoolean().Should().BeTrue();
        unknownClient.GetProperty("health").GetString().Should().Be("unknown");
        unknownClient.GetProperty("observedAt").ValueKind.Should().Be(JsonValueKind.Null);
        unknown.GetProperty("workerSupervisionSupported").GetBoolean().Should().BeFalse();
        adapter.Verify(c => c.LoginAsync(It.IsAny<CancellationToken>()), Times.Never);
        var manager = configured.Services.GetRequiredService<QBittorrentConnectionManager>();
        (await manager.InitializeAsync("one", config.TorrentClients["one"])).Should().BeTrue();

        var status = await client.GetFromJsonAsync<JsonElement>("/web/status");
        var instance = status.GetProperty("qbitInstances").GetProperty("one");
        instance.GetProperty("alive").GetBoolean().Should().BeTrue();
        instance.GetProperty("version").GetString().Should().Be("fixture-version");
        instance.GetProperty("health").GetString().Should().Be("observed");
        instance.GetProperty("observedAt").GetDateTimeOffset().Should().BeBefore(DateTimeOffset.UtcNow);
        status.GetProperty("arrs").EnumerateArray().Should().OnlyContain(arr => !arr.GetProperty("alive").GetBoolean());
        var meta = await client.GetFromJsonAsync<JsonElement>("/web/meta");
        var assembly = typeof(Standalone::Program).Assembly;
        var version = (System.Reflection.AssemblyInformationalVersionAttribute)assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false).Single();
        meta.GetProperty("current_version").GetString().Should().Be(version.InformationalVersion);
        meta.GetProperty("auto_update_supported").GetBoolean().Should().BeFalse();
        adapter.Verify(c => c.LoginAsync(It.IsAny<CancellationToken>()), Times.Once);
        adapter.Verify(c => c.GetVersionAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HostStatus_ReportsWorkerSupportWithoutClaimingConfiguredDependenciesAreAlive()
    {
        await using var host = new AuthEnabledWebApplicationFactory();
        using var client = host.CreateClientWithApiToken();
        var config = host.Services.GetRequiredService<TorrentarrConfig>();
        config.ArrInstances["read-only"] = new() { Type = "radarr", URI = "http://127.0.0.1:1", Managed = false };
        foreach (var route in new[] { "/web/status", "/api/status" })
        {
            var status = await client.GetFromJsonAsync<JsonElement>(route);
            status.GetProperty("workerSupervisionSupported").GetBoolean().Should().BeTrue();
            var arr = status.GetProperty("arrs").EnumerateArray().Single(item => item.GetProperty("name").GetString() == "read-only");
            arr.GetProperty("configured").GetBoolean().Should().BeTrue();
            arr.GetProperty("alive").GetBoolean().Should().BeFalse();
            arr.GetProperty("health").GetString().Should().Be("unmanaged");
            arr.GetProperty("observedAt").ValueKind.Should().Be(JsonValueKind.Null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneConfig_RenameRemovesOldSectionAndPreservesOtherInstances(bool wholeSection)
    {
        await using var factory = new StandaloneFactory();
        var client = factory.CreateClient();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["qBit"] = new()
        {
            Host = "old",
            Disabled = true,
            Password = "secret",
        };
        config.TorrentClients["qBit-other"] = new() { Host = "other", Password = "other-secret" };
        config.TorrentClients["canonical"] = new() { Host = "canonical" };
        var flat = await client.GetFromJsonAsync<JsonElement>("/web/config");
        var changes = new Dictionary<string, object?> { ["TorrentClient.qBit-renamed"] = flat.GetProperty("TorrentClient").GetProperty("qBit").Clone() };
        void RemoveFields(JsonElement value, string prefix)
        {
            foreach (var field in value.EnumerateObject())
                if (field.Value.ValueKind == JsonValueKind.Object) RemoveFields(field.Value, prefix + "." + field.Name);
                else changes[prefix + "." + field.Name] = null;
        }
        if (wholeSection) changes["TorrentClient.qBit"] = null;
        else RemoveFields(flat.GetProperty("TorrentClient").GetProperty("qBit"), "TorrentClient.qBit");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.TorrentLibrary.Add(new() { Hash = "rename-state", QbitInstance = "qBit", Imported = true, FreeSpacePaused = true });
        await db.SaveChangesAsync();
        var response = await client.PostAsJsonAsync("/web/config", new
        {
            changes,
            renames = new Dictionary<string, string> { ["qBit"] = "qBit-renamed" }
        });
        await BackgroundOperationAssertions.RenameCompletedAsync(client, response);
        var state = await db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Hash == "rename-state");
        state.QbitInstance.Should().Be("qBit-renamed"); state.Imported.Should().BeTrue(); state.FreeSpacePaused.Should().BeTrue();

        var saved = new ConfigurationLoader(factory.Services.GetRequiredService<IConfigReloader>().ConfigPath).Load();
        saved.TorrentClients.Should().NotContainKey("qBit");
        saved.TorrentClients["qBit-renamed"].Host.Should().Be("old");
        saved.TorrentClients["qBit-renamed"].Disabled.Should().BeTrue();
        saved.TorrentClients["qBit-renamed"].Password.Should().Be("secret");
        saved.TorrentClients["qBit-other"].Password.Should().Be("other-secret");
        saved.TorrentClients.Should().ContainKey("canonical");
        saved.ArrInstances.Should().ContainKey("Radarr");
        var deleted = await client.PostAsJsonAsync("/web/config", new
        {
            changes = new Dictionary<string, object?> { ["TorrentClient.qBit-renamed"] = null, ["TorrentClient.canonical"] = null }
        });
        deleted.EnsureSuccessStatusCode();
        saved = new ConfigurationLoader(factory.Services.GetRequiredService<IConfigReloader>().ConfigPath).Load();
        saved.TorrentClients.Should().NotContainKey("qBit-renamed");
        saved.TorrentClients.Should().NotContainKey("canonical");
        saved.TorrentClients.Should().ContainKey("qBit-other");
    }

    [Fact]
    public async Task StandaloneConfig_CanonicalRenamePreservesSecretsAndStoredState()
    {
        await using var factory = new StandaloneFactory();
        var client = factory.CreateClient();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["old"] = new()
        {
            Host = "fixture",
            Disabled = true,
            Password = "secret",
        };
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.TorrentLibrary.Add(new() { Hash = "canonical-rename", QbitInstance = "old", FreeSpacePaused = true });
        await db.SaveChangesAsync();
        var response = await client.PostAsJsonAsync("/web/config", new
        {
            renames = new Dictionary<string, string> { ["old"] = "renamed" },
            changes = new Dictionary<string, object?>
            {
                ["TorrentClient.old"] = null,
                ["TorrentClient.renamed"] = new
                {
                    Host = "fixture",
                    Disabled = true,
                    Password = "[redacted]",
                }
            }
        });
        await BackgroundOperationAssertions.RenameCompletedAsync(client, response);
        var saved = new ConfigurationLoader(factory.Services.GetRequiredService<IConfigReloader>().ConfigPath).Load();
        saved.TorrentClients.Should().NotContainKey("old");
        saved.TorrentClients["renamed"].Password.Should().Be("secret");
        var state = await db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Hash == "canonical-rename");
        state.QbitInstance.Should().Be("renamed");
        state.FreeSpacePaused.Should().BeTrue();
    }

    [Fact]
    public async Task NewerConfigRejectsRenameAndPreservesUnknownFields()
    {
        await using var factory = new StandaloneFactory(configVersion: "99.0.0-1");
        var original = File.ReadAllBytes(factory.ConfigPath);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/web/config", new
        {
            changes = new Dictionary<string, object> { ["Radarr"] = new { Category = "renamed" } },
            renames = new Dictionary<string, string> { ["Radarr"] = "Radarr-Renamed" }
        });

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        File.ReadAllBytes(factory.ConfigPath).Should().Equal(original);
        File.Exists(factory.ConfigPath + ".bak").Should().BeFalse();
        File.Exists(factory.ConfigPath + ".rename.json").Should().BeFalse();
    }

    [Theory]
    [InlineData("/web/config")]
    [InlineData("/web/config/full")]
    public async Task ConfigReadsRedactWebhookDestinationAndCredentials(string endpoint)
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        const string webhook = "https://alerts.example/webhook?token=delivery-key";
        config.Settings.IssueAlertsSecretUrl = webhook;
        config.WebUI.OIDC = new OIDCConfig { ClientSecret = "oidc-fixture-key" };
        var arr = config.ArrInstances.Values.Single();
        arr.APIKey = "arr-fixture-key";
        arr.Search.Ombi = new OmbiConfig { OmbiAPIKey = "ombi-fixture-key" };
        arr.Search.Overseerr = new OverseerrConfig { OverseerrAPIKey = "overseerr-fixture-key" };
        config.TorrentClients["seedbox"] = new TorrentClientInstanceConfig { Password = "client-fixture-password" };

        using var document = JsonDocument.Parse(await client.GetStringAsync(endpoint));
        var settingsKey = endpoint.EndsWith("/full") ? "settings" : "Settings";
        document.RootElement.GetProperty(settingsKey).GetProperty("IssueAlertsSecretUrl")
            .GetString().Should().Be("[redacted]");
        var payload = document.RootElement.GetRawText();
        foreach (var secret in new[] { "standalone-test", "oidc-fixture-key", "arr-fixture-key",
                     "ombi-fixture-key", "overseerr-fixture-key", "client-fixture-password" })
            payload.Should().NotContain(secret);
    }

    [Fact]
    public async Task StandaloneLegacyLogTail_PreservesSplitShapeAndMarksTruncation()
    {
        await using var factory = new StandaloneFactory();
        using var client = factory.CreateClient();
        var logs = Path.Combine(Path.GetDirectoryName(factory.ConfigPath)!, "logs");
        Directory.CreateDirectory(logs);
        const string name = "standalone-legacy-tail.log";
        var path = Path.Combine(logs, name);
        await File.WriteAllTextAsync(path, "a\r\nb\r\n");
        using (var normal = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync($"/web/logs/{name}?lines=2")))
        {
            normal.RootElement.GetProperty("lines").EnumerateArray().Select(row => row.GetString()).Should().Equal("b\r", "");
            normal.RootElement.GetProperty("totalLines").GetInt64().Should().Be(3);
            normal.RootElement.TryGetProperty("truncated", out _).Should().BeFalse();
        }
        using (var empty = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync($"/web/logs/{name}?lines=-1")))
        {
            empty.RootElement.GetProperty("lines").GetArrayLength().Should().Be(0);
            empty.RootElement.GetProperty("totalLines").GetInt64().Should().Be(3);
        }
        await File.WriteAllTextAsync(path, new string('x', 64 * 1024 + 1));
        using var limited = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync($"/web/logs/{name}?lines=1"));
        limited.RootElement.GetProperty("truncated").GetBoolean().Should().BeTrue();
        limited.RootElement.GetProperty("totalLines").GetInt64().Should().Be(1);
        limited.RootElement.GetProperty("lines")[0].GetString().Should().EndWith("[Log line truncated]");
    }

    internal sealed class StandaloneFactory : WebApplicationFactory<Standalone::Program>
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "standalone-radarr-" + Guid.NewGuid());
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly string? _previousConfig = Environment.GetEnvironmentVariable("TORRENTARR_CONFIG");
        private readonly string? _previousOverride = ConfigurationLoader.TestConfigPathOverride;
        public string ConfigPath => Path.Combine(_directory, "config.toml");

        public StandaloneFactory(string urlBase = "", string configVersion = "6.14.6", bool authDisabled = true)
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(ConfigPath, $$"""
                [Settings]
                ConfigVersion = '{{configVersion}}'
                [WebUI]
                AuthDisabled = {{(authDisabled ? "true" : "false")}}
                AllowInsecureExposure = true
                Token = 'standalone-test'
                UrlBase = '{{urlBase}}'
                [Radarr]
                URI = 'http://127.0.0.1:1'
                Category = 'movies'
                Managed = false
                """ + (configVersion == "99.0.0-1" ? "\n[FutureSection]\nFutureValue = 'preserve this'\n" : ""));
            Directory.CreateDirectory(Path.Combine(_directory, "wwwroot"));
            File.WriteAllText(Path.Combine(_directory, "wwwroot", "index.html"), "<html><head></head><body></body></html>");
            _connection.Open();
        }
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var path = Path.Combine(_directory, "config.toml");
            Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", path);
            ConfigurationLoader.TestConfigPathOverride = path;
            builder.UseEnvironment("Testing");
            builder.UseWebRoot(Path.Combine(_directory, "wwwroot"));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddHostedService(sp => sp.GetRequiredService<BackgroundOperation<List<TagMigrationResult>>>());
                services.AddHostedService(sp => sp.GetRequiredService<BackgroundOperation<ConfigurationRenameResult>>());
                services.RemoveAll<DbContextOptions<TorrentarrDbContext>>();
                services.RemoveAll<DbContextOptions>();
                services.AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(_connection));
            });
        }
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            _connection.Dispose();
            Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", _previousConfig);
            ConfigurationLoader.TestConfigPathOverride = _previousOverride;
            // The configuration watcher can briefly create files while the test host shuts down.
            // Retry transient directory-not-empty errors instead of failing an otherwise successful test.
            for (var attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
                    break;
                }
                catch (IOException) when (attempt < 5)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)));
                }
            }
        }
    }
}

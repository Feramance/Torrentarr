using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWebCatalog")]
public class ConfigCredentialEndpointTests
{
    [Theory]
    [InlineData(false, "/web/config")]
    [InlineData(false, "/api/config")]
    [InlineData(true, "/web/config")]
    [InlineData(true, "/api/config")]
    public async Task ChangedEndpointCannotReuseOmittedOrRedactedCredentials(bool standalone, string endpoint)
    {
        if (standalone)
        {
            await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
            await Verify(client, factory.Services);
        }
        else
        {
            using var factory = new TorrentarrWebApplicationFactory();
            using var client = factory.CreateClientWithApiToken();
            await Verify(client, factory.Services);
        }

        async Task Verify(HttpClient client, IServiceProvider services)
        {
            var loader = services.GetRequiredService<ConfigurationLoader>();
            var current = services.GetRequiredService<TorrentarrConfig>();
            Seed(current);
            loader.SaveConfig(current);
            var baseline = File.ReadAllText(loader.ConfigPath);

            async Task Reject(Dictionary<string, object?> changes, Dictionary<string, string>? renames = null)
            {
                using var result = await Save(changes, renames);
                result.StatusCode.Should().Be(HttpStatusCode.BadRequest, await result.Content.ReadAsStringAsync());
                (await result.Content.ReadAsStringAsync()).Should().Contain("changed connection settings").And.NotContain("fixture-private");
                File.ReadAllText(loader.ConfigPath).Should().Be(baseline);
                current.TorrentClients["seed"].Host.Should().Be("old.example");
                current.ArrInstances["Radarr-fixture"].URI.Should().Be("https://old.example");
            }
            Task<HttpResponseMessage> Save(Dictionary<string, object?> changes, Dictionary<string, string>? renames = null)
                => client.PostAsJsonAsync(endpoint, new { changes, renames = renames ?? new() });

            await Reject(new() { ["TorrentClient.seed.Host"] = "new.example" });
            await Reject(new() { ["TorrentClient.seed"] = new { Host = "new.example", Disabled = true, Password = "[redacted]", APIKey = "[redacted]" } });
            await Reject(new() { ["Radarr-fixture.URI"] = "https://new.example" });
            await Reject(new() { ["Radarr-fixture"] = new { URI = "https://new.example", Category = "fixture", Managed = false, APIKey = "[redacted]" } });
            await Reject(new() { ["Radarr-fixture.EntrySearch.Ombi.OmbiURI"] = "https://new.example" });
            await Reject(new() { ["Radarr-fixture.EntrySearch.Ombi.SkipTLSVerify"] = true });
            await Reject(new() { ["Radarr-fixture.EntrySearch.Overseerr.OverseerrURI"] = "https://new.example" });
            await Reject(new() { ["Radarr-fixture.EntrySearch.Overseerr.SkipTLSVerify"] = true });
            await Reject(new() { ["WebUI.OIDC.Authority"] = "https://new.example" });
            await Reject(new() { ["TorrentClient.seed"] = null, ["TorrentClient.renamed.Host"] = "new.example", ["TorrentClient.renamed.Disabled"] = true }, new() { ["seed"] = "renamed" });
            await Reject(new() { ["Radarr-fixture"] = null, ["Radarr-renamed.URI"] = "https://new.example", ["Radarr-renamed.Category"] = "fixture", ["Radarr-renamed.Managed"] = false }, new() { ["Radarr-fixture"] = "Radarr-renamed" });

            using (var ordinary = await Save(new() { ["Settings.LoopSleepTimer"] = 19 }))
                ordinary.StatusCode.Should().Be(HttpStatusCode.OK, await ordinary.Content.ReadAsStringAsync());
            using (var rename = await Save(new()
            {
                ["TorrentClient.seed"] = null,
                ["TorrentClient.renamed.Host"] = "old.example",
                ["TorrentClient.renamed.Disabled"] = true,
                ["Radarr-fixture"] = null,
                ["Radarr-renamed.URI"] = "https://old.example",
                ["Radarr-renamed.Category"] = "fixture",
                ["Radarr-renamed.Managed"] = false
            }, new() { ["seed"] = "renamed", ["Radarr-fixture"] = "Radarr-renamed" }))
                await BackgroundOperationAssertions.RenameCompletedAsync(client, rename);
            var afterRename = loader.Load(false);
            afterRename.TorrentClients["renamed"].Password.Should().Be("fixture-private");
            afterRename.TorrentClients["renamed"].APIKey.Should().Be("fixture-private-api");
            afterRename.ArrInstances["Radarr-renamed"].APIKey.Should().Be("fixture-private-arr");

            using var explicitEdit = await Save(new()
            {
                ["TorrentClient.renamed.Host"] = "new.example",
                ["TorrentClient.renamed.Password"] = "fixture-private",
                ["TorrentClient.renamed.APIKey"] = "",
                ["Radarr-renamed.URI"] = "https://new.example",
                ["Radarr-renamed.APIKey"] = "new-key"
            });
            explicitEdit.StatusCode.Should().Be(HttpStatusCode.OK, await explicitEdit.Content.ReadAsStringAsync());
            var saved = loader.Load(false);
            saved.TorrentClients["renamed"].Host.Should().Be("new.example");
            saved.TorrentClients["renamed"].Password.Should().Be("fixture-private");
            saved.TorrentClients["renamed"].APIKey.Should().BeEmpty();
            saved.ArrInstances["Radarr-renamed"].APIKey.Should().Be("new-key");
        }
    }

    [Fact]
    public async Task FullTypedSaveRequiresExplicitCredentialWhenConnectionChanges()
    {
        await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        Seed(config);
        var loader = factory.Services.GetRequiredService<ConfigurationLoader>();
        loader.SaveConfig(config);
        var document = JObject.Parse(await client.GetStringAsync("/api/config"));
        var qbit = (JObject)document["TorrentClients"]!["seed"]!;
        var arr = (JObject)document["ArrInstances"]!["Radarr-fixture"]!;
        var baseline = File.ReadAllText(loader.ConfigPath);
        qbit["Host"] = "new.example";
        arr["URI"] = "https://new.example";
        using (var rejected = await Post())
        {
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await rejected.Content.ReadAsStringAsync()).Should().Contain("changed connection settings").And.NotContain("fixture-private");
        }
        File.ReadAllText(loader.ConfigPath).Should().Be(baseline);
        qbit["Password"] = "fixture-private";
        qbit["APIKey"] = "";
        arr["APIKey"] = "fixture-private-arr";
        using (var accepted = await Post()) accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        var saved = loader.Load(false);
        saved.TorrentClients["seed"].Host.Should().Be("new.example");
        saved.TorrentClients["seed"].Password.Should().Be("fixture-private");
        saved.TorrentClients["seed"].APIKey.Should().BeEmpty();
        saved.ArrInstances["Radarr-fixture"].URI.Should().Be("https://new.example");
        saved.ArrInstances["Radarr-fixture"].APIKey.Should().Be("fixture-private-arr");

        async Task<HttpResponseMessage> Post()
        {
            using var content = new StringContent(document.ToString(), Encoding.UTF8, "application/json");
            return await client.PostAsync("/web/config/save", content);
        }
    }

    [Fact]
    public async Task EnvironmentCredentialCannotBePersistedWithNewHostEvenWithExplicitCurrentValue()
    {
        const string variable = "TORRENTARR_CLIENT_SEED_PASSWORD";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, null);
            using var factory = new TorrentarrWebApplicationFactory();
            using var client = factory.CreateClientWithApiToken();
            var loader = factory.Services.GetRequiredService<ConfigurationLoader>();
            var current = factory.Services.GetRequiredService<TorrentarrConfig>();
            Seed(current);
            loader.SaveConfig(current);
            Environment.SetEnvironmentVariable(variable, "env-fixture-value");
            current.TorrentClients["seed"].Password = "env-fixture-value";
            using (var ordinary = await client.PostAsJsonAsync("/web/config", new { changes = new Dictionary<string, object> { ["Settings.LoopSleepTimer"] = 18 } }))
                ordinary.StatusCode.Should().Be(HttpStatusCode.OK, await ordinary.Content.ReadAsStringAsync());
            var before = File.ReadAllText(loader.ConfigPath);
            using var changed = await client.PostAsJsonAsync("/web/config", new
            {
                changes = new Dictionary<string, object>
                {
                    ["TorrentClient.seed.Host"] = "new.example",
                    ["TorrentClient.seed.Password"] = "env-fixture-value",
                    ["TorrentClient.seed.APIKey"] = ""
                }
            });
            changed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await changed.Content.ReadAsStringAsync()).Should().Contain("connection environment overrides").And.NotContain("env-fixture-value");
            File.ReadAllText(loader.ConfigPath).Should().Be(before);
            before.Should().Contain("fixture-private").And.NotContain("env-fixture-value");
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    private static void Seed(TorrentarrConfig config)
    {
        config.TorrentClients["seed"] = new() { Disabled = true, Host = "old.example", Password = "fixture-private", APIKey = "fixture-private-api" };
        config.ArrInstances["Radarr-fixture"] = new()
        {
            Type = "radarr",
            Managed = false,
            Category = "fixture",
            URI = "https://old.example",
            APIKey = "fixture-private-arr",
            Search = new() { Ombi = new() { OmbiURI = "https://ombi.example", OmbiAPIKey = "fixture-private-ombi" }, Overseerr = new() { OverseerrURI = "https://seerr.example", OverseerrAPIKey = "fixture-private-seerr" } }
        };
        config.WebUI.OIDC = new() { Authority = "https://id.example", ClientSecret = "fixture-private-oidc" };
    }
}

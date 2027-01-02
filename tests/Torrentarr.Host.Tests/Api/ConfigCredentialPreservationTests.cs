using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWebCatalog")]
public class ConfigCredentialPreservationTests
{
    [Theory]
    [InlineData(false, "/web/config")]
    [InlineData(false, "/api/config")]
    [InlineData(true, "/web/config")]
    [InlineData(true, "/api/config")]
    public async Task WholeConfigSectionsAndLeafEditsRetainBoundCredentials(bool standalone, string endpoint)
    {
        if (standalone)
        {
            await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
            await AssertDottedChanges(client, factory.Services, endpoint);
        }
        else
        {
            using var factory = new TorrentarrWebApplicationFactory();
            using var client = factory.CreateClientWithApiToken();
            await AssertDottedChanges(client, factory.Services, endpoint);
        }
    }

    [Fact]
    public async Task StandaloneTypedSaveRetainsCredentialsAndRejectsNewPlaceholder()
    {
        await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
        using var client = factory.CreateClient();
        var current = factory.Services.GetRequiredService<TorrentarrConfig>();
        Seed(current);
        var candidate = JsonSerializer.Deserialize<TorrentarrConfig>(JsonSerializer.Serialize(current))!;
        candidate.TorrentClients["seed.box"].Password = "[redacted]";
        candidate.TorrentClients["seed.box"].APIKey = "[redacted]";
        candidate.ArrInstances["Radarr-fixture"].APIKey = "[redacted]";
        candidate.ArrInstances["Radarr-fixture"].Search.Ombi!.OmbiAPIKey = "[redacted]";
        candidate.ArrInstances["Radarr-fixture"].Search.Overseerr!.OverseerrAPIKey = "[redacted]";
        candidate.WebUI.OIDC!.ClientSecret = "[redacted]";
        candidate.WebUI.Token = "[redacted]";
        candidate.Settings.IssueAlertsSecretUrl = "[redacted]";
        candidate.Settings.LoopSleepTimer = 17;
        using var response = await client.PostAsJsonAsync("/web/config/save", candidate);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var loader = factory.Services.GetRequiredService<ConfigurationLoader>();
        AssertSaved(loader.Load(), "standalone-test");
        loader.Load().Settings.LoopSleepTimer.Should().Be(17);
        var before = File.ReadAllText(loader.ConfigPath);
        candidate.TorrentClients["new"] = new() { Disabled = true, Password = "[redacted]" };
        using var rejected = await client.PostAsJsonAsync("/web/config/save", candidate);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        File.ReadAllText(loader.ConfigPath).Should().Be(before);
        candidate.TorrentClients.Remove("new");
        candidate.Settings.ConfigVersion = "999.0.0-1";
        using var rejectedVersion = await client.PostAsJsonAsync("/web/config/save", candidate);
        rejectedVersion.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        File.ReadAllText(loader.ConfigPath).Should().Be(before);
    }

    [Fact]
    public async Task StandaloneTypedGetRoundTripRetainsCanonicalEntrySearchAndRejectsAmbiguousAlias()
    {
        await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
        Seed(factory.Services.GetRequiredService<TorrentarrConfig>());
        var document = JObject.Parse(await client.GetStringAsync("/api/config"));
        var arr = (JObject)document["ArrInstances"]!["Radarr-fixture"]!;
        arr["EntrySearch"]!["Ombi"]!["OmbiAPIKey"]!.Value<string>().Should().Be("[redacted]");
        document["Settings"]!["LoopSleepTimer"] = 19;
        using var body = new StringContent(document.ToString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/web/config/save", body);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var loader = factory.Services.GetRequiredService<ConfigurationLoader>();
        AssertSaved(loader.Load(), "standalone-test");
        loader.Load().Settings.LoopSleepTimer.Should().Be(19);
        loader.Load().ArrInstances["Radarr-fixture"].Search.SearchRequestsEvery.Should().Be(42);
        var before = File.ReadAllText(loader.ConfigPath);
        arr["Search"] = new JObject { ["SearchRequestsEvery"] = 99 };
        using var ambiguous = new StringContent(document.ToString(), Encoding.UTF8, "application/json");
        using var rejected = await client.PostAsync("/web/config/save", ambiguous);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        File.ReadAllText(loader.ConfigPath).Should().Be(before);
    }

    [Fact]
    public async Task StandaloneTypedSaveKeepsExistingIdentitySpellingAndHistory()
    {
        await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
        var current = factory.Services.GetRequiredService<TorrentarrConfig>();
        Seed(current);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.ArrActivityOperations.Add(new() { Instance = "Radarr-fixture", ClientInstance = "seed.box", CommandId = 42, Type = "radarr", Kind = "search", Server = "fixture" });
        db.TorrentLibrary.Add(new() { QbitInstance = "seed.box", ArrInstance = "Radarr-fixture", Hash = "fixture-history", Imported = true });
        await db.SaveChangesAsync();

        var document = JObject.Parse(await client.GetStringAsync("/api/config"));
        var clients = (JObject)document["TorrentClients"]!;
        var arrs = (JObject)document["ArrInstances"]!;
        clients.Property("seed.box")!.Replace(new JProperty("SEED.BOX", clients["seed.box"]!.DeepClone()));
        arrs.Property("Radarr-fixture")!.Replace(new JProperty("RADARR-FIXTURE", arrs["Radarr-fixture"]!.DeepClone()));
        clients["SEED.BOX"]!["Host"] = "updated";
        clients["SEED.BOX"]!["Password"] = "box-secret";
        clients["SEED.BOX"]!["APIKey"] = "box-key";
        arrs["RADARR-FIXTURE"]!["EntrySearch"]!["SearchRequestsEvery"] = 17;

        using (var response = await Post(document))
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var loader = factory.Services.GetRequiredService<ConfigurationLoader>();
        var saved = loader.Load(persistMigrations: false);
        foreach (var model in new[] { current, saved })
        {
            model.TorrentClients.Keys.ToArray().Should().Contain("seed.box").And.NotContain("SEED.BOX");
            model.ArrInstances.Keys.ToArray().Should().Contain("Radarr-fixture").And.NotContain("RADARR-FIXTURE");
            model.TorrentClients["seed.box"].Host.Should().Be("updated");
            model.ArrInstances["Radarr-fixture"].Search.SearchRequestsEvery.Should().Be(17);
            AssertSaved(model, "standalone-test");
        }
        var clientId = current.TorrentClients.Keys.Single(key => key.Equals("seed.box", StringComparison.OrdinalIgnoreCase));
        var arrId = current.ArrInstances.Keys.Single(key => key.Equals("Radarr-fixture", StringComparison.OrdinalIgnoreCase));
        (await db.ArrActivityOperations.AsNoTracking().SingleAsync(row => row.Instance == arrId && row.ClientInstance == clientId)).CommandId.Should().Be(42);
        (await db.TorrentLibrary.AsNoTracking().SingleAsync(row => row.ArrInstance == arrId && row.QbitInstance == clientId)).Imported.Should().BeTrue();

        var before = File.ReadAllText(loader.ConfigPath);
        foreach (var (map, original, variant) in new[] { (clients, "SEED.BOX", "seed.box"), (arrs, "RADARR-FIXTURE", "Radarr-fixture") })
        {
            map[variant] = map[original]!.DeepClone();
            using var rejected = await Post(document);
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await rejected.Content.ReadAsStringAsync()).Should().Contain("case-insensitive");
            File.ReadAllText(loader.ConfigPath).Should().Be(before);
            map.Remove(variant);
        }
        async Task<HttpResponseMessage> Post(JObject payload)
        {
            using var body = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");
            return await client.PostAsync("/web/config/save", body);
        }
    }

    [Theory]
    [InlineData("/web/config/save")]
    [InlineData("/web/config/save/")]
    [InlineData("/WEB/CONFIG/SAVE")]
    public async Task StandaloneTypedSaveRejectsRetiredProtectionKeysOnEveryRouteVariant(string endpoint)
    {
        await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
        var current = factory.Services.GetRequiredService<TorrentarrConfig>();
        Seed(current);
        current.TorrentClients["seed.box"].CategorySeeding.Protection = new()
        {
            Enabled = true,
            CompletionMode = "and",
            AllowClientRatioClearance = true,
            MinimumRatio = 2,
            MinimumSeedHours = 48
        };
        var loader = factory.Services.GetRequiredService<ConfigurationLoader>();
        loader.SaveConfig(current);
        var before = File.ReadAllText(loader.ConfigPath);
        var document = JObject.Parse(await client.GetStringAsync("/api/config"));
        document["TorrentClients"]!["seed.box"]!["CategorySeeding"]!["HitAndRunMode"] = "disabled";
        document["Settings"]!["LoopSleepTimer"] = 27;

        using var body = new StringContent(document.ToString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(endpoint, body);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().Contain("removed").And.Contain("Protection");
        File.ReadAllText(loader.ConfigPath).Should().Be(before);
        current.TorrentClients["seed.box"].CategorySeeding.Protection!.Enabled.Should().BeTrue();
        current.TorrentClients["seed.box"].CategorySeeding.Protection!.MinimumRatio.Should().Be(2);
    }

    [Fact]
    public async Task StandaloneTypedSaveAuthenticatesBeforeInspectingRetiredProtectionKeys()
    {
        await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory(authDisabled: false);
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var before = File.ReadAllText(factory.ConfigPath);
        using var response = await client.PostAsJsonAsync("/web/config/save", new { HitAndRunMode = "disabled" });
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        File.ReadAllText(factory.ConfigPath).Should().Be(before);
    }

    private static async Task AssertDottedChanges(HttpClient client, IServiceProvider services, string endpoint)
    {
        var current = services.GetRequiredService<TorrentarrConfig>();
        var token = current.WebUI.Token;
        Seed(current);
        var flat = JObject.Parse(await client.GetStringAsync("/web/config"));
        flat["Radarr-fixture"]!["EntrySearch"]!["QualityProfileMappings"]!["Password label"]!.Value<string>().Should().Be("ordinary profile");
        ((JObject)flat["Settings"]!).Property("ConfigVersion")!.Remove();
        var clients = (JObject)flat["TorrentClient"]!;
        // A whole literal map is also the repair path for historical IDs containing dots.
        clients.Property("seed.box")!.Replace(new JProperty("SEED.BOX", clients["seed.box"]!.DeepClone()));
        using var body = new StringContent(new JObject { ["changes"] = flat }.ToString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(endpoint, body);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var loader = services.GetRequiredService<ConfigurationLoader>();
        AssertSaved(loader.Load(), token);
        using var leaves = await client.PostAsJsonAsync(endpoint, new
        {
            changes = new Dictionary<string, object>
            {
                ["Radarr-fixture.EntrySearch.Ombi.OmbiAPIKey"] = "new-ombi-key",
                ["Radarr-fixture.EntrySearch.Overseerr.OverseerrAPIKey"] = "[redacted]",
                ["Radarr-fixture.EntrySearch.QualityProfileMappings.Password label"] = "[redacted]"
            }
        });
        leaves.StatusCode.Should().Be(HttpStatusCode.OK, await leaves.Content.ReadAsStringAsync());
        var saved = loader.Load().ArrInstances["Radarr-fixture"].Search;
        saved.Ombi!.OmbiAPIKey.Should().Be("new-ombi-key");
        saved.Overseerr!.OverseerrAPIKey.Should().Be("overseerr-secret");
        saved.QualityProfileMappings["Password label"].Should().Be("[redacted]");
        var before = File.ReadAllText(loader.ConfigPath);
        using var rejected = await client.PostAsJsonAsync(endpoint, new
        {
            changes = new Dictionary<string, object>
            {
                ["TorrentClient.unrelated"] = new { Disabled = true, Password = "[redacted]" }
            }
        });
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        File.ReadAllText(loader.ConfigPath).Should().Be(before);
    }

    private static void Seed(TorrentarrConfig current)
    {
        current.TorrentClients["seed.box"] = new() { Disabled = true, Password = "box-secret", APIKey = "box-key" };
        current.ArrInstances["Radarr-fixture"] = new()
        {
            Type = "radarr",
            Managed = false,
            Category = "fixture",
            APIKey = "arr-secret",
            Search = new() { SearchRequestsEvery = 42, Ombi = new() { OmbiAPIKey = "ombi-secret" }, Overseerr = new() { OverseerrAPIKey = "overseerr-secret" }, QualityProfileMappings = new() { ["Password label"] = "ordinary profile" } }
        };
        current.WebUI.OIDC = new() { ClientSecret = "oidc-secret" };
        current.Settings.IssueAlertsSecretUrl = "https://example.invalid/fixture-secret";
    }

    private static void AssertSaved(TorrentarrConfig saved, string token)
    {
        var client = saved.TorrentClients.Single(pair => pair.Key.Equals("seed.box", StringComparison.OrdinalIgnoreCase)).Value;
        client.Password.Should().Be("box-secret");
        client.APIKey.Should().Be("box-key");
        var arr = saved.ArrInstances["Radarr-fixture"];
        arr.APIKey.Should().Be("arr-secret");
        arr.Search.Ombi!.OmbiAPIKey.Should().Be("ombi-secret");
        arr.Search.Overseerr!.OverseerrAPIKey.Should().Be("overseerr-secret");
        arr.Search.QualityProfileMappings["Password label"].Should().Be("ordinary profile");
        saved.WebUI.Token.Should().Be(token);
        saved.WebUI.OIDC!.ClientSecret.Should().Be("oidc-secret");
        saved.Settings.IssueAlertsSecretUrl.Should().Be("https://example.invalid/fixture-secret");
    }
}

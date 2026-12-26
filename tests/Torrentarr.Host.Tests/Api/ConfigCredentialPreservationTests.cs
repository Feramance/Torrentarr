using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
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

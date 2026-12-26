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
public class LegacyProtectionScopeEndpointTests
{
    [Theory]
    [InlineData(false, "/web/config")]
    [InlineData(false, "/api/config")]
    [InlineData(true, "/web/config")]
    [InlineData(true, "/api/config")]
    public async Task DottedAndWholeMapConfigSavesPreserveLiteralIdsAndRejectActualLegacyFields(bool standalone, string endpoint)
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
            var values = new Dictionary<string, object> { ["Disabled"] = true, ["Host"] = "fixture" };
            using var dotted = await client.PostAsJsonAsync(endpoint, new
            {
                changes = new Dictionary<string, object>
                {
                    ["TorrentClient.MinSeedRatio"] = values,
                    ["Radarr-fixture"] = new { Category = "fixture", Managed = false },
                    ["Radarr-fixture.EntrySearch.QualityProfileMappings.MinSeedRatio"] = "HD"
                }
            });
            dotted.StatusCode.Should().Be(HttpStatusCode.OK, await dotted.Content.ReadAsStringAsync());
            var config = loader.Load();
            config.TorrentClients["MinSeedRatio"].Host.Should().Be("fixture");
            config.ArrInstances["Radarr-fixture"].Search.QualityProfileMappings["MinSeedRatio"].Should().Be("HD");
            var map = config.TorrentClients.ToDictionary(pair => pair.Key, pair => pair.Value);
            map["HitAndRunMode"] = new() { Disabled = true, Host = "other" };
            map["seed.HitAndRunMode"] = new() { Disabled = true, Host = "literal" };
            using var whole = await client.PostAsJsonAsync(endpoint, new
            {
                changes = new Dictionary<string, object>
                {
                    ["TorrentClient"] = map,
                    ["Radarr-fixture.EntrySearch.QualityProfileMappings"] = new Dictionary<string, string> { ["MinSeedRatio"] = "HD", ["HitAndRunMode"] = "SD" }
                }
            });
            whole.StatusCode.Should().Be(HttpStatusCode.OK, await whole.Content.ReadAsStringAsync());
            config = loader.Load();
            config.TorrentClients["HitAndRunMode"].Host.Should().Be("other");
            config.TorrentClients["seed.HitAndRunMode"].Host.Should().Be("literal");
            config.ArrInstances["Radarr-fixture"].Search.QualityProfileMappings["HitAndRunMode"].Should().Be("SD");
            var before = File.ReadAllText(loader.ConfigPath);
            using var rejected = await client.PostAsJsonAsync(endpoint, new
            {
                changes = new Dictionary<string, object>
                {
                    ["TorrentClient.MinSeedRatio.CategorySeeding.HitAndRunMode"] = "ratio"
                }
            });
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await rejected.Content.ReadAsStringAsync()).Should().Contain("was removed");
            foreach (var id in new[] { "", "  " })
            {
                using var badDotted = await client.PostAsJsonAsync(endpoint, new { changes = new Dictionary<string, object> { [$"TorrentClient.{id}"] = values } });
                badDotted.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await badDotted.Content.ReadAsStringAsync()).Should().Contain("non-blank instance ID");
                using var badWhole = await client.PostAsJsonAsync(endpoint, new
                {
                    changes = new Dictionary<string, object>
                    { ["TorrentClient"] = new Dictionary<string, object> { [id] = values } }
                });
                badWhole.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await badWhole.Content.ReadAsStringAsync()).Should().Contain("non-blank instance ID");
            }
            File.ReadAllText(loader.ConfigPath).Should().Be(before);
        }
    }

    [Fact]
    public async Task StandaloneTypedConfigDistinguishesLiteralMapKeysFromRealPolicyFields()
    {
        await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
        var body = JObject.Parse(await client.GetStringAsync("/api/config"));
        var clients = (JObject)body["TorrentClients"]!;
        clients["MinSeedRatio"] = new JObject { ["Disabled"] = true, ["Host"] = "fixture" };
        body["ArrInstances"]!["Radarr"]!["EntrySearch"]!["QualityProfileMappings"] = new JObject { ["HitAndRunMode"] = "HD" };
        using (var ok = await Post()) ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        var loader = factory.Services.GetRequiredService<ConfigurationLoader>();
        loader.Load().TorrentClients["MinSeedRatio"].Host.Should().Be("fixture");
        loader.Load().ArrInstances["Radarr"].Search.QualityProfileMappings["HitAndRunMode"].Should().Be("HD");
        var before = File.ReadAllText(loader.ConfigPath);
        clients["MinSeedRatio"]!["CategorySeeding"] = new JObject { ["HitAndRunMode"] = "ratio" };
        using (var retired = await Post())
        {
            retired.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await retired.Content.ReadAsStringAsync()).Should().Contain("was removed");
        }
        ((JObject)clients["MinSeedRatio"]!).Property("CategorySeeding")!.Remove();
        clients[" "] = new JObject { ["Disabled"] = true };
        using (var invalid = await Post())
        {
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await invalid.Content.ReadAsStringAsync()).Should().Contain("non-blank instance ID");
        }
        File.ReadAllText(loader.ConfigPath).Should().Be(before);

        async Task<HttpResponseMessage> Post()
        {
            using var content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
            return await client.PostAsync("/web/config/save", content);
        }
    }
}

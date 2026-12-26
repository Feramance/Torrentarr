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
public sealed class MalformedTorrentClientConfigurationTests
{
    [Theory]
    [InlineData(false, "/web/config")]
    [InlineData(false, "/api/config")]
    [InlineData(true, "/web/config")]
    [InlineData(true, "/api/config")]
    public async Task DottedClientSectionsRejectMalformedShapesWithoutSaving(bool standalone, string endpoint)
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
            await using var factory = new TorrentarrWebApplicationFactory();
            using var client = factory.CreateClientWithApiToken();
            await Verify(client, factory.Services);
        }

        async Task Verify(HttpClient client, IServiceProvider services)
        {
            var current = services.GetRequiredService<TorrentarrConfig>();
            var loader = services.GetRequiredService<ConfigurationLoader>();
            current.TorrentClients["fixture"] = new() { Disabled = true, Host = "fixture-host" };
            loader.SaveConfig(current);
            var baseline = File.ReadAllBytes(loader.ConfigPath);

            foreach (var (path, value) in new (string, object?)[]
            {
                ("TorrentClient", "fixture-invalid-value"),
                ("torrentclient", new[] { "fixture-invalid-value" }),
                ("TorrentClient.fixture", "fixture-invalid-value"),
                ("TorrentClient.fixture", new[] { "fixture-invalid-value" }),
                ("TorrentClient", new Dictionary<string, object?> { ["fixture"] = null }),
                ("TorrentClient", new Dictionary<string, object?> { ["fixture"] = "fixture-invalid-value" }),
                ("TorrentClient", new Dictionary<string, object?> { ["fixture"] = new[] { "fixture-invalid-value" } })
            })
            {
                using var response = await client.PostAsJsonAsync(endpoint, new { changes = new Dictionary<string, object?> { [path] = value } });
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
                (await response.Content.ReadAsStringAsync()).Should().Contain("must be an object").And.NotContain("fixture-invalid-value");
                File.ReadAllBytes(loader.ConfigPath).Should().Equal(baseline);
                current.TorrentClients["fixture"].Host.Should().Be("fixture-host");
                current.TorrentClients["fixture"].Disabled.Should().BeTrue();
            }

            using (var empty = await client.PostAsJsonAsync(endpoint,
                new { changes = new Dictionary<string, object> { ["TorrentClient"] = new Dictionary<string, object>() } }))
                empty.StatusCode.Should().Be(HttpStatusCode.OK, await empty.Content.ReadAsStringAsync());
            current.TorrentClients.Should().BeEmpty();

            using (var valid = await client.PostAsJsonAsync(endpoint,
                new { changes = new Dictionary<string, object> { ["TorrentClient"] = new Dictionary<string, object> { ["seed.box"] = new { Disabled = true, Host = "fixture" } } } }))
                valid.StatusCode.Should().Be(HttpStatusCode.OK, await valid.Content.ReadAsStringAsync());
            current.TorrentClients["seed.box"].Disabled.Should().BeTrue();
            loader.Load(persistMigrations: false).TorrentClients["seed.box"].Host.Should().Be("fixture");

            using (var deleted = await client.PostAsJsonAsync(endpoint,
                new { changes = new Dictionary<string, object?> { ["TorrentClient"] = null } }))
                deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
            current.TorrentClients.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task TypedClientSectionsRejectMalformedShapesWithoutSaving()
    {
        await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "standalone-test");
        var current = factory.Services.GetRequiredService<TorrentarrConfig>();
        var loader = factory.Services.GetRequiredService<ConfigurationLoader>();
        current.TorrentClients["fixture"] = new() { Disabled = true, Host = "fixture-host" };
        loader.SaveConfig(current);
        var document = JObject.Parse(await client.GetStringAsync("/api/config"));
        var baseline = File.ReadAllBytes(loader.ConfigPath);

        var validMap = document["TorrentClients"]!.DeepClone();
        foreach (var value in new JToken[]
        {
            new JValue("fixture-invalid-value"), new JArray("fixture-invalid-value"), JValue.CreateNull(),
            new JObject { ["fixture"] = JValue.CreateNull() }, new JObject { ["fixture"] = "fixture-invalid-value" },
            new JObject { ["fixture"] = new JArray("fixture-invalid-value") }
        })
        {
            document["TorrentClients"] = value;
            using var response = await Post();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
            (await response.Content.ReadAsStringAsync()).Should().Contain("must be an object").And.NotContain("fixture-invalid-value");
            File.ReadAllBytes(loader.ConfigPath).Should().Equal(baseline);
            current.TorrentClients["fixture"].Host.Should().Be("fixture-host");
        }

        document["TorrentClients"] = new JObject();
        using (var empty = await Post())
            empty.StatusCode.Should().Be(HttpStatusCode.OK, await empty.Content.ReadAsStringAsync());
        current.TorrentClients.Should().BeEmpty();

        // The literal map can intentionally introduce a configured client again.
        ((JObject)validMap["fixture"]!)["Password"] = "fixture-password";
        ((JObject)validMap["fixture"]!)["APIKey"] = "";
        document["TorrentClients"] = validMap;
        using (var valid = await Post())
            valid.StatusCode.Should().Be(HttpStatusCode.OK, await valid.Content.ReadAsStringAsync());
        current.TorrentClients["fixture"].Host.Should().Be("fixture-host");
        loader.Load(persistMigrations: false).TorrentClients["fixture"].Disabled.Should().BeTrue();

        async Task<HttpResponseMessage> Post()
        {
            using var body = new StringContent(document.ToString(), Encoding.UTF8, "application/json");
            return await client.PostAsync("/web/config/save", body);
        }
    }
}

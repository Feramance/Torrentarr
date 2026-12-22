using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWebCatalog")]
public class ConfigValidationEndpointTests : IClassFixture<ArrCatalogWebApplicationFactory>
{
    private readonly ArrCatalogWebApplicationFactory _factory;

    public ConfigValidationEndpointTests(ArrCatalogWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PostConfig_ValidatesAndAppliesArrBlocklistScheduleLive()
    {
        _factory.SetConfigEnv();
        using var client = _factory.CreateClientWithApiToken();
        var config = _factory.Services.GetRequiredService<TorrentarrConfig>();
        var reloader = _factory.Services.GetRequiredService<IConfigReloader>();
        var original = config.ArrInstances["Radarr"];
        var revision = reloader.Revision;
        using var rejected = await client.PostAsJsonAsync("/web/config", new
        {
            changes = new Dictionary<string, object> { ["Radarr.ClearBlocklistCron"] = "60 3 * * 0" }
        });
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await rejected.Content.ReadAsStringAsync()).Should().Contain("ClearBlocklistCron");
        reloader.Revision.Should().Be(revision);

        try
        {
            using var accepted = await client.PostAsJsonAsync("/web/config", new
            {
                changes = new Dictionary<string, object>
                {
                    ["Radarr.ClearBlocklistEnabled"] = true,
                    ["Radarr.ClearBlocklistCron"] = "20 5 * * 2"
                }
            });
            accepted.EnsureSuccessStatusCode();
            reloader.Revision.Should().BeGreaterThan(revision);
            config.ArrInstances["Radarr"].ClearBlocklistEnabled.Should().BeTrue();
            config.ArrInstances["Radarr"].ClearBlocklistCron.Should().Be("20 5 * * 2");
            config.ArrInstances["Sonarr"].ClearBlocklistEnabled.Should().BeFalse();
            var saved = _factory.Services.GetRequiredService<ConfigurationLoader>().Load();
            saved.ArrInstances["Radarr"].ClearBlocklistCron.Should().Be("20 5 * * 2");
        }
        finally
        {
            using var restored = await client.PostAsJsonAsync("/web/config", new
            {
                changes = new Dictionary<string, object>
                {
                    ["Radarr.ClearBlocklistEnabled"] = original.ClearBlocklistEnabled,
                    ["Radarr.ClearBlocklistCron"] = original.ClearBlocklistCron
                }
            });
            restored.EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task PostConfig_RejectsOverlappingArrCategories()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithApiToken();
        var payload = new
        {
            changes = new Dictionary<string, object>
            {
                ["Radarr-4K"] = new Dictionary<string, object>
                {
                    ["URI"] = "http://radarr-4k:7878",
                    ["APIKey"] = "key",
                    ["Category"] = "radarr/4k"
                }
            }
        };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/web/config", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Overlapping Arr categories");
    }

    [Fact]
    public async Task PostConfig_RejectsOverlappingManagedCategories()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithApiToken();
        var payload = new
        {
            changes = new Dictionary<string, object>
            {
                ["qBit.ManagedCategories"] = new[] { "seed", "seed/tleech" }
            }
        };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/web/config", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Overlapping qBit ManagedCategories");
    }

    [Fact]
    public async Task PostConfig_RejectsArrQBitOverlap()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithApiToken();
        var payload = new
        {
            changes = new Dictionary<string, object>
            {
                ["qBit.ManagedCategories"] = new[] { "radarr" }
            }
        };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/web/config", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Match("*overlaps*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostConfig_RejectsProtectedConfigVersion(bool replaceSettings)
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithApiToken();
        var payload = new
        {
            changes = replaceSettings
                ? new Dictionary<string, object> { ["Settings"] = new { configVersion = "9.9.9" } }
                : new Dictionary<string, object> { ["Settings.ConfigVersion"] = "9.9.9" }
        };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/web/config", content);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Settings.ConfigVersion");
    }

    [Fact]
    public async Task PostConfig_AcceptsValidNonOverlappingChange()
    {
        _factory.SetConfigEnv();
        var client = _factory.CreateClientWithApiToken();
        var payload = new
        {
            changes = new Dictionary<string, object>
            {
                ["webui.theme"] = "dark"
            }
        };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/web/config", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}

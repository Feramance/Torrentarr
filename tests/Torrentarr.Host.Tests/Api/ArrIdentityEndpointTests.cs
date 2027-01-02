using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWebCatalog")]
public sealed class ArrIdentityEndpointTests
{
    [Theory]
    [InlineData(false, "unsafe")]
    [InlineData(false, "case-duplicate")]
    [InlineData(false, "type-mismatch")]
    [InlineData(true, "unsafe")]
    [InlineData(true, "case-duplicate")]
    [InlineData(true, "type-mismatch")]
    public async Task ConfigApiRejectsUnsafeOrAmbiguousArrIdentityWithoutSaving(bool standalone, string scenario)
    {
        if (standalone)
        {
            await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
            using var client = factory.CreateClient();
            await AssertRejected(client, factory.ConfigPath, scenario);
        }
        else
        {
            await using var factory = new TorrentarrWebApplicationFactory();
            using var client = factory.CreateClientWithApiToken();
            await AssertRejected(client, factory.Services.GetRequiredService<ConfigurationLoader>().ConfigPath, scenario);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigApiDerivesCanonicalArrTypeForAValidPrefixedSection(bool standalone)
    {
        if (standalone)
        {
            await using var factory = new StandaloneRadarrEndpointTests.StandaloneFactory();
            using var client = factory.CreateClient();
            await AssertValid(client, factory.ConfigPath, factory.Services.GetRequiredService<TorrentarrConfig>());
        }
        else
        {
            await using var factory = new TorrentarrWebApplicationFactory();
            using var client = factory.CreateClientWithApiToken();
            await AssertValid(client, factory.Services.GetRequiredService<ConfigurationLoader>().ConfigPath,
                factory.Services.GetRequiredService<TorrentarrConfig>());
        }
    }

    private static async Task AssertRejected(HttpClient client, string path, string scenario)
    {
        var before = File.ReadAllText(path);
        Dictionary<string, object> changes;
        string error;
        if (scenario == "unsafe")
        {
            changes = new() { ["Radarr-x/../../active-config"] = new { Type = "radarr", Category = "fixture", Managed = false, URI = "CHANGE_ME" } };
            error = "Arr instance name";
        }
        else if (scenario == "case-duplicate")
        {
            changes = new()
            {
                ["Radarr-identity-fixture"] = new { Category = "fixture-one", Managed = false, URI = "CHANGE_ME" },
                ["radarr-identity-fixture"] = new { Category = "fixture-two", Managed = false, URI = "CHANGE_ME" }
            };
            error = "case-insensitive";
        }
        else
        {
            changes = new() { ["Radarr-identity-fixture"] = new { Type = "sonarr", Category = "fixture", Managed = false, URI = "CHANGE_ME" } };
            error = "Type";
        }

        using var response = await client.PostAsJsonAsync("/web/config", new { changes });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(error);
        File.ReadAllText(path).Should().Be(before);
    }

    private static async Task AssertValid(HttpClient client, string path, TorrentarrConfig config)
    {
        const string section = "Readarr-Identity_Fixture";
        using var response = await client.PostAsJsonAsync("/web/config", new
        {
            changes = new Dictionary<string, object> { [section] = new { Type = "READARR", Category = "identity-fixture", Managed = false, URI = "CHANGE_ME" } }
        });
        response.EnsureSuccessStatusCode();
        new ConfigurationLoader(path).Load(persistMigrations: false).ArrInstances[section].Type.Should().Be("readarr");
        config.ArrInstances[section].Type.Should().Be("readarr");
    }
}

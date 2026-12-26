using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using Torrentarr.Core.Configuration;
using System.Net;
using System.Text;
using System.Text.Json;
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
                ["TorrentClient.qBit.ManagedCategories"] = new[] { "seed", "seed/tleech" }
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
                ["TorrentClient.qBit.ManagedCategories"] = new[] { "radarr" }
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

    [Theory]
    [InlineData("/web/config", "FolderExclusionRegex", "[fixture-private-pattern")]
    [InlineData("/api/config", "FileNameExclusionRegex", "(fixture-private-pattern")]
    [InlineData("/web/config", "FileExtensionAllowlist", "[fixture-private-pattern")]
    [InlineData("/api/config", "FileExtensionAllowlist", " ")]
    public async Task InvalidFileFilterSavePreservesPreviousConfig(string route, string field, string pattern)
    {
        _factory.SetConfigEnv();
        using var client = _factory.CreateClientWithApiToken();
        var config = _factory.Services.GetRequiredService<TorrentarrConfig>();
        var policy = config.ArrInstances["Radarr"].Torrent;
        var original = (field switch
        {
            "FolderExclusionRegex" => policy.FolderExclusionRegex,
            "FileNameExclusionRegex" => policy.FileNameExclusionRegex,
            _ => policy.FileExtensionAllowlist
        }).ToArray();
        var before = File.ReadAllText(_factory.TempConfigPath);
        var revision = config.Revision;
        var key = "Radarr.Torrent." + field;
        using var response = await client.PostAsJsonAsync(route, new { changes = new Dictionary<string, object> { [key] = new[] { pattern } } });
        try
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain(field).And.NotContain("fixture-private-pattern");
            File.ReadAllText(_factory.TempConfigPath).Should().Be(before);
            config.Revision.Should().Be(revision);
        }
        finally
        {
            if (response.IsSuccessStatusCode)
            {
                using var restored = await client.PostAsJsonAsync(route, new { changes = new Dictionary<string, object> { [key] = original } });
                restored.EnsureSuccessStatusCode();
            }
        }
    }

    [Fact]
    public async Task ValidLiteralAndRegexExtensionSaveRemainsSupported()
    {
        _factory.SetConfigEnv();
        using var client = _factory.CreateClientWithApiToken();
        var config = _factory.Services.GetRequiredService<TorrentarrConfig>();
        var original = config.ArrInstances["Radarr"].Torrent.FileExtensionAllowlist.ToArray();
        const string key = "Radarr.Torrent.FileExtensionAllowlist";
        string[] selected = ["mkv", ".!qB", "c++", @"\.(mp4|avi)"];
        try
        {
            using var response = await client.PostAsJsonAsync("/web/config", new { changes = new Dictionary<string, object> { [key] = selected } });
            response.EnsureSuccessStatusCode();
            config.ArrInstances["Radarr"].Torrent.FileExtensionAllowlist.Should().Equal(selected);
        }
        finally
        {
            using var restored = await client.PostAsJsonAsync("/web/config", new { changes = new Dictionary<string, object> { [key] = original } });
            restored.EnsureSuccessStatusCode();
        }
    }

    [Theory]
    [InlineData("/web/config", "AutomaticManagement.PrivateTag")]
    [InlineData("/api/config", "AutomaticManagement.TrackerErrorTag")]
    [InlineData("/web/config", "Hardlinks.Tag")]
    public async Task AmbiguousMaintenanceTagSavePreservesPreviousConfig(string route, string field)
    {
        _factory.SetConfigEnv();
        using var client = _factory.CreateClientWithApiToken();
        var config = _factory.Services.GetRequiredService<TorrentarrConfig>();
        var maintenance = config.GetTorrentClient("qBit")!.Maintenance;
        var original = field switch
        {
            "AutomaticManagement.PrivateTag" => maintenance.AutomaticManagement.PrivateTag,
            "AutomaticManagement.TrackerErrorTag" => maintenance.AutomaticManagement.TrackerErrorTag,
            _ => maintenance.Hardlinks.Tag
        };
        var before = File.ReadAllText(_factory.TempConfigPath);
        var revision = config.Revision;
        var key = "TorrentClient.qBit.Maintenance." + field;
        using var response = await client.PostAsJsonAsync(route, new { changes = new Dictionary<string, object> { [key] = "alpha,beta" } });
        try
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain(field);
            File.ReadAllText(_factory.TempConfigPath).Should().Be(before);
            config.Revision.Should().Be(revision);
        }
        finally
        {
            if (response.IsSuccessStatusCode)
            {
                using var restored = await client.PostAsJsonAsync(route, new { changes = new Dictionary<string, object> { [key] = original } });
                restored.EnsureSuccessStatusCode();
            }
        }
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

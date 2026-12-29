using FluentAssertions;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWeb")]
public class LogsEndpointTests : IClassFixture<TorrentarrWebApplicationFactory>
{
    private readonly TorrentarrWebApplicationFactory _factory;

    public LogsEndpointTests(TorrentarrWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetLogs_Returns200()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync("/web/logs");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetLogs_ReturnsFilesArray()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync("/web/logs");
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        // Should have a "files" array (may be empty if no logs dir yet)
        json.TryGetProperty("files", out var filesEl).Should().BeTrue();
        filesEl.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public async Task GetLogs_FilesArrayContainsObjectsWithNameField()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync("/web/logs");
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.TryGetProperty("files", out var filesEl).Should().BeTrue();
        // If any files exist, each element should have name/size/modified fields
        foreach (var file in filesEl.EnumerateArray())
        {
            file.TryGetProperty("name", out _).Should().BeTrue();
            file.TryGetProperty("size", out _).Should().BeTrue();
            file.TryGetProperty("modified", out _).Should().BeTrue();
        }
    }

    [Fact]
    public async Task LegacyRotation_IsListedReadableAndSearchableWithLevels()
    {
        using var client = _factory.CreateClientWithApiToken();
        var logs = Path.Combine(Torrentarr.Core.Configuration.ConfigurationLoader.GetDataDirectoryPath(), "logs");
        Directory.CreateDirectory(logs);
        var name = $"worker-endpoint-logs-{Guid.NewGuid():N}-20261117.log.1";
        var file = Path.Combine(logs, name);
        const string content = "[INFO] hidden match\n[ERROR] visible match\n";
        await File.WriteAllTextAsync(file, content);
        try
        {
            using var list = JsonDocument.Parse(await client.GetStringAsync("/web/logs"));
            list.RootElement.GetProperty("files").EnumerateArray()
                .Select(entry => entry.GetProperty("name").GetString()).Should().Contain(name);
            using var search = JsonDocument.Parse(await client.GetStringAsync($"/web/logs/{name}/search?q=match&levels=ERROR"));
            search.RootElement.GetProperty("matches").EnumerateArray()
                .Select(entry => entry.GetProperty("text").GetString()).Should().Equal("[ERROR] visible match");
            (await client.GetStringAsync($"/web/logs/{name}/download")).Should().Be(content);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("web", 1000)]
    [InlineData("api", 500)]
    public async Task LegacyPlainTail_PreservesRouteLimitsAndTextResponse(string route, int limit)
    {
        using var client = _factory.CreateClientWithApiToken();
        var logs = Path.Combine(Torrentarr.Core.Configuration.ConfigurationLoader.GetDataDirectoryPath(), "logs");
        Directory.CreateDirectory(logs);
        var name = $"worker-plain-tail-{Guid.NewGuid():N}.log";
        var file = Path.Combine(logs, name);
        var lines = Enumerable.Range(0, 1005).Select(i => $"line {i}").ToArray();
        await File.WriteAllTextAsync(file, string.Join("\r\n", lines) + "\r\n");
        try
        {
            using var response = await client.GetAsync($"/{route}/logs/{name}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
            (await response.Content.ReadAsStringAsync()).Should().Be(string.Join("\n", lines.TakeLast(limit)));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task GetLogFile_Returns404_WhenFileDoesNotExist()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync("/web/logs/nonexistent-totally-fake-file.log");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // These inputs reach our handler (ASP.NET Core routing does not collapse them).
    // Inputs with literal path separators (%2F decoded to /) are rejected by the routing
    // layer before reaching the handler, so we only test the ones that get through.
    [Theory]
    [InlineData("../secret.log")]      // dot-dot traversal
    [InlineData("../../etc/passwd.log")] // multi-level dot-dot
    [InlineData("file.txt")]           // wrong extension
    public async Task GetLogFile_Returns400_WhenNameIsInvalid(string name)
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.GetAsync($"/web/logs/{Uri.EscapeDataString(name)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}

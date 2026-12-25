using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWeb")]
public sealed class ArrRejectionRuleEndpointTests(TorrentarrWebApplicationFactory factory) : IClassFixture<TorrentarrWebApplicationFactory>
{
    private const string Secret = "fixture-arr-key";

    [Theory]
    [InlineData("/web/arr/rejection-rules")]
    [InlineData("/api/arr/rejection-rules")]
    public async Task FreshVersionProbeShowsOnlyVerifiedWordingAndUsesSavedCredentials(string path)
    {
        using var arr = new StubArr();
        using var client = factory.CreateClientWithApiToken();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.ArrInstances["Sonarr-rejection-fixture"] = new() { Type = "sonarr", URI = arr.Uri + "sonarr", APIKey = Secret };
        try
        {
            var request = new { arrType = "sonarr", instanceKey = "Sonarr-rejection-fixture", uri = arr.Uri + "sonarr", apiKey = "[redacted]" };
            var oldCall = client.PostAsJsonAsync(path, request);
            await arr.ReplyAsync("/sonarr/api/v3/system/status", """{"appName":"Sonarr","version":"3.0.10.1567"}""");
            var oldResult = await ReadAsync(oldCall);
            Assert.Equal("3.0.10.1567", oldResult.GetProperty("version").GetString());
            AssertOptions(oldResult, "sonarr", "3.0.10.1567");

            var newCall = client.PostAsJsonAsync(path, request);
            await arr.ReplyAsync("/sonarr/api/v3/system/status", """{"appName":"Sonarr","version":"5.0.0.3190"}""");
            var newResult = await ReadAsync(newCall);
            Assert.Equal("5.0.0.3190", newResult.GetProperty("version").GetString());
            AssertOptions(newResult, "sonarr", "5.0.0.3190");
            Assert.NotEqual(oldResult.GetProperty("options").GetRawText(), newResult.GetProperty("options").GetRawText());
        }
        finally { config.ArrInstances.Remove("Sonarr-rejection-fixture"); }
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(404, false)]
    public async Task LegacyRadarrVerifiesFamilyFromExactLocalLookupWhenStatusLacksAppName(int status, bool valid)
    {
        using var arr = new StubArr();
        using var client = factory.CreateClientWithApiToken();
        var call = client.PostAsJsonAsync("/api/arr/rejection-rules", new { arrType = "radarr", uri = arr.Uri, apiKey = Secret });
        await arr.ReplyAsync("/api/v3/system/status", """{"version":"3.2.2.5080"}""");
        await arr.ReplyAsync("/api/v3/movie?tmdbId=2147483647", valid ? "[]" : "{}", status);
        var result = await ReadAsync(call);
        if (valid)
        {
            Assert.Equal("3.2.2.5080", result.GetProperty("version").GetString());
            AssertOptions(result, "radarr", "3.2.2.5080");
        }
        else AssertUnavailable(result);
    }

    [Theory]
    [InlineData("0.1.0.1248", 29)]
    [InlineData("0.4.18.2805", 30)]
    public async Task ReadarrVersionProbeUsesVerifiedBookAndQueueWarnings(string version, int count)
    {
        using var arr = new StubArr();
        using var client = factory.CreateClientWithApiToken();
        var call = client.PostAsJsonAsync("/api/arr/rejection-rules", new { arrType = "readarr", uri = arr.Uri, apiKey = Secret });
        await arr.ReplyAsync("/api/v1/system/status", JsonSerializer.Serialize(new { appName = "Readarr", version }));
        var result = await ReadAsync(call);
        Assert.Equal(version, result.GetProperty("version").GetString());
        AssertOptions(result, "readarr", version);
        Assert.Equal(count, result.GetProperty("options").GetArrayLength());
        Assert.Contains(result.GetProperty("options").EnumerateArray(), option =>
            option.GetProperty("label").GetString() == "Download wasn't grabbed by Readarr, skipping");
    }

    [Fact]
    public async Task SonarrCanVerifyVersionUsingV5StatusWhenV3IsUnavailable()
    {
        using var arr = new StubArr();
        using var client = factory.CreateClientWithApiToken();
        var call = client.PostAsJsonAsync("/web/arr/rejection-rules", new { arrType = "sonarr", uri = arr.Uri, apiKey = Secret });
        await arr.ReplyAsync("/api/v3/system/status", "{}", 404);
        await arr.ReplyAsync("/api/v5/system/status", """{"appName":"Sonarr","version":"5.0.0.3190"}""");
        var result = await ReadAsync(call);
        AssertOptions(result, "sonarr", "5.0.0.3190");
    }

    [Theory]
    [InlineData("Sonarr", "7.1.2.11103", false)]
    [InlineData("Radarr", "99.99.99.99", true)]
    public async Task MismatchedAppAndUnknownVersionNeverOfferUnverifiedRules(string appName, string version, bool versionVerified)
    {
        using var arr = new StubArr();
        using var client = factory.CreateClientWithApiToken();
        var call = client.PostAsJsonAsync("/api/arr/rejection-rules", new { arrType = "radarr", uri = arr.Uri, apiKey = Secret });
        await arr.ReplyAsync("/api/v3/system/status", JsonSerializer.Serialize(new { appName, version }));
        var result = await ReadAsync(call);
        Assert.Equal(0, result.GetProperty("options").GetArrayLength());
        Assert.Equal(versionVerified ? version : null, result.GetProperty("version").GetString());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task UnknownOrRedirectedConnectionKeepsEmptyOptionsAndDoesNotLeakSecrets()
    {
        using var arr = new StubArr();
        using var client = factory.CreateClientWithApiToken();
        var call = client.PostAsJsonAsync("/api/arr/rejection-rules", new { arrType = "radarr", uri = arr.Uri, apiKey = Secret });
        await arr.ReplyAsync("/api/v3/system/status", "{}", 302, "/redirect");
        AssertUnavailable(await ReadAsync(call));
    }

    [Fact]
    public async Task EndpointRequiresAuthenticationAndRejectsChangedStoredConnectionIdentity()
    {
        using var anonymous = factory.CreateClient();
        using var client = factory.CreateClientWithApiToken();
        using var response = await anonymous.PostAsJsonAsync("/api/arr/rejection-rules", new { arrType = "radarr" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.ArrInstances["Radarr-rejection-fixture"] = new() { Type = "radarr", URI = "http://127.0.0.1:1", APIKey = Secret };
        try
        {
            var result = await ReadAsync(client.PostAsJsonAsync("/api/arr/rejection-rules", new
            {
                arrType = "radarr",
                instanceKey = "Radarr-rejection-fixture",
                uri = "http://127.0.0.1:2",
                apiKey = "[redacted]"
            }));
            AssertUnavailable(result);
            Assert.Contains("Enter the API key again", result.GetProperty("message").GetString());
        }
        finally { config.ArrInstances.Remove("Radarr-rejection-fixture"); }
    }

    private static async Task<JsonElement> ReadAsync(Task<HttpResponseMessage> call)
    {
        using var response = await call;
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Secret, body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    private static void AssertOptions(JsonElement result, string kind, string version)
    {
        var expected = ArrBlocklistRules.OptionsForVersion(kind, version).Select(option => (option.id, option.label)).ToArray();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, result.GetProperty("options").EnumerateArray().Select(option =>
            (option.GetProperty("id").GetString()!, option.GetProperty("label").GetString()!)).ToArray());
    }

    private static void AssertUnavailable(JsonElement result)
    {
        Assert.Equal(JsonValueKind.Null, result.GetProperty("version").ValueKind);
        Assert.Equal(0, result.GetProperty("options").GetArrayLength());
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("message").GetString()));
    }

    private sealed class StubArr : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string Uri { get; }
        public StubArr()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Uri = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Uri);
            _listener.Start();
        }

        public async Task ReplyAsync(string path, string body, int status = 200, string? location = null)
        {
            var request = await _listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(12));
            Assert.Equal("GET", request.Request.HttpMethod);
            Assert.Equal(path, request.Request.Url?.PathAndQuery);
            Assert.Equal(Secret, request.Request.Headers["X-Api-Key"]);
            request.Response.StatusCode = status;
            if (location != null) request.Response.RedirectLocation = location;
            request.Response.ContentType = "application/json";
            var data = Encoding.UTF8.GetBytes(body);
            request.Response.ContentLength64 = data.Length;
            await request.Response.OutputStream.WriteAsync(data);
            request.Response.Close();
        }

        public void Dispose() => _listener.Close();
    }
}

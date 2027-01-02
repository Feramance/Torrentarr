using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Torrentarr.Infrastructure.Services;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

/// <summary>
/// Integration tests for Arr-worker restart endpoints:
///   POST /web/arr/{category}/restart
///   POST /api/arr/{section}/restart
/// </summary>
[Collection("HostWeb")]
public class ArrRestartEndpointTests : IClassFixture<TorrentarrWebApplicationFactory>
{
    private readonly TorrentarrWebApplicationFactory _factory;

    public ArrRestartEndpointTests(TorrentarrWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private sealed class RestartFactory(IProcessOrchestrator worker) : TorrentarrWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services => services.AddSingleton(worker));
        }
    }

    [Theory]
    [InlineData("/web/arr/{0}/restart")]
    [InlineData("/api/arr/{0}/restart")]
    [InlineData("/web/processes/{0}/worker/restart")]
    [InlineData("/api/processes/{0}/worker/restart")]
    public async Task RestartResolvesSectionBeforeExactUnambiguousCategory(string route)
    {
        var worker = new Mock<IProcessOrchestrator>(MockBehavior.Strict);
        worker.Setup(w => w.RestartProcessAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var factory = new RestartFactory(worker.Object);
        using var client = factory.CreateClientWithApiToken();
        factory.Services.GetRequiredService<TorrentarrConfig>().ArrInstances = new()
        {
            ["Radarr-A"] = new() { Category = "movies" },
            ["Radarr-B"] = new() { Category = "Radarr-A" },
            ["Radarr-C"] = new() { Category = "Movies" }
        };

        async Task Request(string name, string? expected)
        {
            using var response = await client.PostAsync(string.Format(route, name), null);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            if (route.Contains("/processes/"))
            {
                var restarted = json.GetProperty("restarted").EnumerateArray().Select(e => e.GetString());
                restarted.Should().Equal(expected == null ? Array.Empty<string>() : [expected]);
            }
            else
            {
                json.GetProperty("success").GetBoolean().Should().Be(expected != null);
                if (expected != null) json.GetProperty("message").GetString().Should().Be($"Restarted {expected}");
            }
            if (expected != null)
                worker.Verify(w => w.RestartProcessAsync(expected, It.IsAny<CancellationToken>()), Times.Once);
            worker.VerifyNoOtherCalls();
            worker.Invocations.Clear();
        }

        await Request("Radarr-A", "Radarr-A"); // Conflicts with B's native category.
        await Request("radarr-a", "Radarr-A"); // Section identity is case-insensitive.
        await Request("Radarr-B", "Radarr-B"); // No matching native category.
        await Request("movies", "Radarr-A");
        await Request("Movies", "Radarr-C"); // Native category identity is case-sensitive.
        await Request("MOVIES", null);
        await Request("missing", null);

        // A category shared by multiple Arr instances is not a restart target.
        factory.Services.GetRequiredService<TorrentarrConfig>().ArrInstances["Radarr-C"].Category = "movies";
        await Request("movies", null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartEndpoints_ReportConflictWhileWorkersAreStopping(bool terminal)
    {
        using var factory = new TorrentarrWebApplicationFactory();
        using var client = factory.CreateClientWithApiToken();
        factory.Services.GetRequiredService<TorrentarrConfig>().ArrInstances = new()
        {
            ["Radarr"] = new() { Category = "movies" }
        };
        var supervisor = factory.Services.GetRequiredService<WorkerProcessSupervisor>();
        if (terminal) await ((IHostedLifecycleService)supervisor).StoppingAsync(default);
        else await ((IProcessOrchestrator)supervisor).StopAsync(default);
        foreach (var prefix in new[] { "/web", "/api" })
            foreach (var route in new[] { "/arr/Radarr/restart", "/processes/Radarr/worker/restart", "/processes/restart_all", "/arr/rebuild" })
            {
                using var response = await client.PostAsync(prefix + route, null);
                response.StatusCode.Should().Be(HttpStatusCode.Conflict, prefix + route);
                var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
                json.GetProperty("error").GetString().Should().Contain(terminal ? "shutdown" : "suspended");
            }
    }

    // ── POST /web/arr/{category}/restart ──────────────────────────────────────

    [Fact]
    public async Task PostArrRestart_Returns200()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsync("/web/arr/radarr/restart", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PostArrRestart_ResponseHasSuccessField()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsync("/web/arr/radarr/restart", null);
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.TryGetProperty("success", out _).Should().BeTrue("response must have 'success' field");
    }

    [Fact]
    public async Task PostArrRestart_ResponseHasMessageField()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsync("/web/arr/radarr/restart", null);
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.TryGetProperty("message", out _).Should().BeTrue("response must have 'message' field");
    }

    [Fact]
    public async Task PostArrRestart_UnknownCategory_SuccessFalse()
    {
        var client = _factory.CreateClientWithApiToken();

        // Test config has no Arr instances so any category is "unknown"
        var response = await client.PostAsync("/web/arr/nonexistent-category/restart", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.GetProperty("success").GetBoolean().Should().BeFalse("category not in config → no worker found");
    }

    [Fact]
    public async Task PostArrRestart_UnknownCategory_MessageContainsCategory()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsync("/web/arr/nonexistent-category/restart", null);
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.GetProperty("message").GetString().Should().Contain("nonexistent-category");
    }

    // ── POST /api/arr/{section}/restart (mirror) ──────────────────────────────

    [Fact]
    public async Task PostApiArrRestart_Returns200()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsync("/api/arr/radarr/restart", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PostApiArrRestart_ResponseHasSameShape()
    {
        var client = _factory.CreateClientWithApiToken();

        var response = await client.PostAsync("/api/arr/radarr/restart", null);
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.TryGetProperty("success", out _).Should().BeTrue();
        json.TryGetProperty("message", out _).Should().BeTrue();
    }
}

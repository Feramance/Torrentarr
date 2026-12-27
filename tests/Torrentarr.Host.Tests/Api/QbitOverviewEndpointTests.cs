using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWeb")]
public sealed class QbitOverviewEndpointTests
{
    [Fact]
    public async Task ConfiguredAllAndAggregateNamesAreNotAggregateRequests()
    {
        using var factory = new OverviewFactory();
        using var http = factory.CreateClientWithApiToken();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients.Clear();
        string[] ids = ["all", "aggregate", "qBit-é"];
        foreach (var id in ids)
        {
            config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = ["movies"] };
            factory.Registry.Setup(r => r.GetClient(id)).Returns(Client(new TorrentInfo { Hash = id, Category = "movies" }));
        }
        ConfigValidationHelper.ValidateTorrentClients(config).Ok.Should().BeTrue();

        async Task<string[]> Read(string route, string? instance, string property, string? identifier = null)
        {
            using var response = await http.GetAsync(route + (instance is null ? "" : "?instance=" + Uri.EscapeDataString(instance)));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            return json.GetProperty(property).EnumerateArray().Select(value =>
                (identifier is null ? value : value.GetProperty(identifier)).GetString()!).ToArray();
        }
        foreach (var (requested, expected) in new[] { ("ALL", "all"), ("aggregate", "aggregate"), ("QBIT-É", "qBit-é") })
        {
            (await Read("/web/qbit/overview", requested, "categories", "qbitInstance")).Should().Equal(expected);
            (await Read("/web/statistics/transfers", requested, "series", "instance")).Should().Equal(expected);
        }
        (await Read("/web/qbit/overview", null, "categories", "qbitInstance")).Should().BeEquivalentTo(ids);
        (await Read("/web/statistics/transfers", null, "series", "instance")).Should().BeEquivalentTo(ids);

        config.TorrentClients["all"].Disabled = true;
        (await Read("/web/qbit/overview", "all", "categories", "qbitInstance")).Should().BeEmpty();
        (await http.GetAsync("/web/statistics/transfers?instance=all")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        config.TorrentClients.Remove("all");
        // The old explicit all spelling remains aggregate only when no client has that identity.
        (await Read("/web/qbit/overview", "all", "categories", "qbitInstance")).Should().BeEquivalentTo(ids.Skip(1));
        (await Read("/web/statistics/transfers", "all", "series", "instance")).Should().BeEquivalentTo(ids.Skip(1));
    }

    [Fact]
    public async Task OverviewAndTorrentPageKeepQuotedPaddedClientIdentity()
    {
        using var factory = new OverviewFactory();
        using var http = factory.CreateClientWithApiToken();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients.Clear();
        foreach (var id in new[] { "qBit", " qBit " })
        {
            config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = ["movies"] };
            factory.Registry.Setup(r => r.GetClient(id)).Returns(Client(new TorrentInfo { Hash = id, Category = "movies" }));
        }
        ConfigValidationHelper.ValidateTorrentClients(config).Ok.Should().BeTrue();
        foreach (var id in new[] { "qBit", " qBit " })
        {
            var query = "?instance=" + Uri.EscapeDataString(id);
            using var overview = await http.GetAsync("/web/qbit/overview" + query);
            overview.StatusCode.Should().Be(HttpStatusCode.OK);
            var overviewJson = await overview.Content.ReadFromJsonAsync<JsonElement>();
            overviewJson.GetProperty("categories").EnumerateArray().Should().ContainSingle().Which
                .GetProperty("qbitInstance").GetString().Should().Be(id);
            using var page = await http.GetAsync("/web/qbit/overview/torrents" + query + "&category=movies");
            page.StatusCode.Should().Be(HttpStatusCode.OK);
            var pageJson = await page.Content.ReadFromJsonAsync<JsonElement>();
            pageJson.GetProperty("torrents").EnumerateArray().Should().ContainSingle().Which
                .GetProperty("hash").GetString().Should().Be(id);
        }
    }

    [Fact]
    public async Task ReconciliationDoesNotBlockOverviewOrRetireHealthySibling()
    {
        using var factory = new OverviewFactory();
        using var http = factory.CreateClientWithApiToken();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        foreach (var id in new[] { "switching", "healthy", "cold" })
            config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = ["movies"] };

        ITorrentClient? switching = Client(new TorrentInfo { Hash = "previous", Category = "movies" });
        var healthy = Client();
        factory.Registry.Setup(r => r.GetClient("switching")).Returns(() => switching);
        factory.Registry.Setup(r => r.GetClient("healthy")).Returns(healthy);
        var busy = false;
        factory.Registry
            .Setup(r => r.EnsureAllConnectedAsync(It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), It.IsAny<CancellationToken>()))
            .Returns(() => busy ? Task.FromException<int>(new TimeoutException("Reconciliation is busy.")) : Task.FromResult(2));

        async Task<JsonElement> Read(string query)
        {
            using var response = await http.GetAsync("/web/qbit/overview" + query);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        static string Page(string id) => "/torrents?instance=" + id + "&category=movies";
        static string? ObservedAt(JsonElement observation) => observation.GetProperty("observedAt").GetString();
        static string? Error(JsonElement observation) => observation.GetProperty("error").GetString();

        var initial = await Read(Page("switching"));
        var previousObservation = ObservedAt(initial.GetProperty("observation"));
        previousObservation.Should().NotBeNull();
        initial.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("previous");

        switching = null;
        busy = true;
        var list = (await Read("")).GetProperty("observations");
        ObservedAt(list.GetProperty("healthy")).Should().NotBeNull();
        Error(list.GetProperty("healthy")).Should().BeNull();
        ObservedAt(list.GetProperty("cold")).Should().BeNull();
        Error(list.GetProperty("cold")).Should().NotBeNull();
        ObservedAt(list.GetProperty("switching")).Should().Be(previousObservation);
        Error(list.GetProperty("switching")).Should().NotBeNull();

        var stale = await Read(Page("switching"));
        stale.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("previous");
        ObservedAt(stale.GetProperty("observation")).Should().Be(previousObservation);
        Error(stale.GetProperty("observation")).Should().NotBeNull();
        (await Read(Page("healthy"))).GetProperty("total").GetInt32().Should().Be(0);
        (await Read(Page("cold"))).GetProperty("total").GetInt32().Should().Be(0);

        switching = Client(new TorrentInfo { Hash = "replacement", Category = "movies" });
        var recovered = await Read(Page("switching"));
        recovered.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("replacement");
        Error(recovered.GetProperty("observation")).Should().BeNull();
        factory.Registry.Verify(r => r.EnsureAllConnectedAsync(
            It.IsAny<IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HeldClientRefreshDoesNotBlockIndependentOverviewIssueOrCatalogReads()
    {
        using var factory = new OverviewFactory();
        using var http = factory.CreateClientWithApiToken();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var cfg = factory.Services.GetRequiredService<TorrentarrConfig>();
        foreach (var id in new[] { "switching", "healthy", "cold" })
            cfg.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        cfg.TorrentClients["disabled"] = new() { Host = "fixture", Disabled = true, ManagedCategories = ["movies"] };
        cfg.TorrentClients["placeholder"] = new() { Host = "CHANGE_ME", ManagedCategories = ["movies"] };
        cfg.ArrInstances["radarr"] = new() { Type = "radarr", Category = "movies" };

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            await CatalogTestDataSeeder.SeedRadarrMoviesAsync(db);
            var observed = DateTime.UtcNow.AddMinutes(-2);
            db.OperationalIssues.Add(new OperationalIssue
            {
                Code = "fixture.independent",
                Category = "service",
                SubjectId = "fixture",
                Title = "Independent fixture issue",
                FirstObserved = observed,
                LastObserved = observed
            });
            await db.SaveChangesAsync(ct);
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switchingMock = new Mock<ITorrentClient>();
        switchingMock.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "previous", Category = "movies" }])
            .Returns(async () =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
                throw new IOException("Fixture inventory could not be refreshed.");
            });
        ITorrentClient switching = switchingMock.Object;
        factory.Registry.Setup(r => r.GetClient("switching")).Returns(() => switching);
        factory.Registry.Setup(r => r.GetClient("healthy")).Returns(Client());

        static string Page(string id) => "/web/qbit/overview/torrents?instance=" + id + "&category=movies";
        static JsonElement Observation(JsonElement response) => response.GetProperty("observation");
        static string? ObservedAt(JsonElement observation) => observation.GetProperty("observedAt").GetString();
        static string? Error(JsonElement observation) => observation.GetProperty("error").GetString();
        Task<JsonElement> Get(string path) => http.GetFromJsonAsync<JsonElement>(path, ct);

        var initial = await Get(Page("switching"));
        var previousObservedAt = ObservedAt(Observation(initial));
        previousObservedAt.Should().NotBeNull();
        initial.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("previous");
        cfg.TorrentClients["switching"].TorrentScanIntervalSeconds++; // Admit a refresh without waiting for the normal cadence.
        var refresh = Get(Page("switching"));
        string? healthyObservedAt;
        try
        {
            await entered.Task.WaitAsync(ct);
            var fresh = await Get(Page("healthy"));
            healthyObservedAt = ObservedAt(Observation(fresh));
            healthyObservedAt.Should().NotBeNull();
            Error(Observation(fresh)).Should().BeNull();
            fresh.GetProperty("total").GetInt32().Should().Be(0);
            var cold = await Get(Page("cold"));
            ObservedAt(Observation(cold)).Should().BeNull();
            Error(Observation(cold)).Should().NotBeNull();
            foreach (var id in new[] { "disabled", "placeholder" })
            {
                using var excluded = await http.GetAsync(Page(id), ct);
                excluded.StatusCode.Should().Be(HttpStatusCode.NotFound);
            }
            var issue = await Get("/api/issues");
            issue.GetProperty("available").GetBoolean().Should().BeTrue();
            issue.GetProperty("items").GetRawText().Should().Contain("Independent fixture issue");
            var catalog = await Get("/api/radarr/movies/movies");
            catalog.GetProperty("total").GetInt32().Should().BeGreaterThan(0);
            refresh.IsCompleted.Should().BeFalse();
        }
        finally { release.TrySetResult(); }

        var stale = await refresh;
        ObservedAt(Observation(stale)).Should().Be(previousObservedAt);
        Error(Observation(stale)).Should().NotBeNull();
        stale.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("previous");

        switching = Client(new TorrentInfo { Hash = "recovered", Category = "movies" });
        var recovered = await Get(Page("switching"));
        Error(Observation(recovered)).Should().BeNull();
        recovered.GetProperty("torrents").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("hash").GetString().Should().Be("recovered");
        ObservedAt(Observation(await Get(Page("healthy")))).Should().Be(healthyObservedAt);
    }

    [Fact]
    public async Task ColdPageDoesNotDisconnectAnotherRegisteredClient()
    {
        using var factory = new TorrentarrWebApplicationFactory();
        var clients = new Mock<ITorrentClientFactory>();
        clients.SetupGet(client => client.Type).Returns("qbittorrent");
        var healthy = new Mock<ITorrentClient>();
        healthy.Setup(client => client.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        healthy.Setup(client => client.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("fixture");
        clients.Setup(client => client.Create("healthy", It.IsAny<TorrentClientInstanceConfig>())).Returns(healthy.Object);
        var cold = new Mock<ITorrentClient>();
        cold.Setup(client => client.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        clients.Setup(client => client.Create("cold", It.IsAny<TorrentClientInstanceConfig>())).Returns(cold.Object);
        using var testHost = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ITorrentClientFactory>();
            services.AddSingleton(clients.Object);
        }));
        using var http = testHost.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        var config = testHost.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["healthy"] = new() { Host = "healthy", ManagedCategories = ["movies"] };
        config.TorrentClients["cold"] = new() { Host = "cold", ManagedCategories = ["movies"] };
        var registry = testHost.Services.GetRequiredService<QBittorrentConnectionManager>();
        (await registry.InitializeAsync("healthy", config.TorrentClients["healthy"])).Should().BeTrue();
        var registeredBefore = registry.GetClient("healthy");
        registeredBefore.Should().NotBeNull();

        using var response = await http.GetAsync("/web/qbit/overview/torrents?instance=cold&category=movies");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await response.Content.ReadFromJsonAsync<JsonElement>();
        page.GetProperty("observation").GetProperty("error").GetString().Should().NotBeNull();
        registry.GetClient("healthy").Should().BeSameAs(registeredBefore);
        clients.Verify(client => client.Create("cold", It.IsAny<TorrentClientInstanceConfig>()), Times.Never);
    }

    private static ITorrentClient Client(params TorrentInfo[] torrents)
    {
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(torrents.ToList());
        return client.Object;
    }

    private sealed class OverviewFactory : TorrentarrWebApplicationFactory
    {
        public Mock<ITorrentClientRegistry> Registry { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITorrentClientRegistry>();
                services.AddSingleton(Registry.Object);
            });
        }
    }
}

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
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWeb")]
public sealed class QbitOverviewEndpointTests
{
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

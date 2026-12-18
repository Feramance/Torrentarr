using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

public class LiveWebListenerTests
{
    [Fact]
    public async Task OccupiedListenerKeepsThePreviousAddressUntilTheCandidateServesTheSameApp()
    {
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        var candidatePort = ((IPEndPoint)busy.LocalEndpoint).Port;
        using var original = new TcpListener(IPAddress.Loopback, 0);
        original.Start();
        var oldPort = ((IPEndPoint)original.LocalEndpoint).Port;
        original.Stop();

        var config = new TorrentarrConfig();
        config.WebUI.Host = "127.0.0.1";
        config.WebUI.Port = oldPort;
        var reloader = new Mock<IConfigReloader>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(reloader.Object);
        var live = new LiveWebConfiguration(builder.WebHost, config.WebUI);
        await using var app = builder.Build();
        live.Attach(app, config);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await app.StartAsync(deadline.Token);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        var oldAddress = $"http://127.0.0.1:{oldPort}";
        var newAddress = $"http://127.0.0.1:{candidatePort}";
        using var stream = await client.GetAsync(oldAddress + "/web/config/events", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(deadline.Token));
        var initial = await ReadUntilAsync(_ => true);
        var initialProof = initial.GetProperty("listener").GetProperty("proof").GetString();
        config.WebUI.Port = candidatePort;
        reloader.Raise(r => r.ConfigReloaded += null, new ConfigReloadedEventArgs { Success = true });
        var failed = await ReadUntilAsync(evt => evt.GetProperty("listener").GetProperty("error").ValueKind == JsonValueKind.String);
        failed.GetProperty("listener").GetProperty("error").GetString().Should().Contain("Correct the saved address before restarting");
        failed.GetProperty("listener").GetProperty("savedPort").GetInt32().Should().Be(candidatePort);
        failed.GetProperty("webui").GetProperty("port").GetInt32().Should().Be(oldPort);
        (await client.GetStringAsync(oldAddress + "/web/listener-proof", deadline.Token)).Should().Be(initialProof);

        busy.Stop();
        reloader.Raise(r => r.ConfigReloaded += null, new ConfigReloadedEventArgs { Success = true });
        var ready = await ReadUntilAsync(evt => evt.GetProperty("webui").GetProperty("port").GetInt32() == candidatePort);
        var proof = ready.GetProperty("listener").GetProperty("proof").GetString();
        proof.Should().NotBeNullOrWhiteSpace().And.NotBe(initialProof);
        (await client.GetStringAsync(newAddress + "/web/listener-proof", deadline.Token)).Should().Be(proof);

        async Task<JsonElement> ReadUntilAsync(Func<JsonElement, bool> predicate)
        {
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                using var document = JsonDocument.Parse(line[6..]);
                if (predicate(document.RootElement)) return document.RootElement.Clone();
            }
            throw new InvalidOperationException("The listener status stream ended before the expected state.");
        }
    }
}

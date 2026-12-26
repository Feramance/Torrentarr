using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class LiveWebConfigurationTests
{
    [Theory]
    [InlineData(9696)]
    [InlineData(9797)]
    public async Task AuthenticationStaysOnWhenRequestedLoopbackListenerIsNotEffective(int requestedPort)
    {
        // Model the effective listener without opening a socket or using a deployed instance.
        var live = new LiveWebConfiguration(WebApplication.CreateBuilder().WebHost, new WebUIConfig
        {
            Host = "0.0.0.0",
            Port = 9696
        });
        var candidate = new TorrentarrConfig
        {
            WebUI = new() { Host = "127.0.0.1", Port = requestedPort, AuthDisabled = true }
        };
        live.ValidateAuthenticationChange(candidate).Should().NotBeNull();

        using var services = new ServiceCollection().AddSingleton(candidate).BuildServiceProvider();
        var pipeline = new ApplicationBuilder(services);
        pipeline.UseWebUIAccessControl();
        pipeline.Run(context => { context.Response.StatusCode = StatusCodes.Status204NoContent; return Task.CompletedTask; });
        var request = new DefaultHttpContext { RequestServices = services };
        request.Features.Set(live);
        request.Connection.LocalIpAddress = IPAddress.Loopback;
        request.Connection.LocalPort = 9696;
        request.Request.Path = "/web/config";
        request.Request.Headers.Accept = "application/json";
        await using var body = new MemoryStream();
        request.Response.Body = body;
        await pipeline.Build()(request);
        request.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

        candidate.WebUI.AllowInsecureExposure = true;
        live.ValidateAuthenticationChange(candidate).Should().BeNull();
        live.AllowsOpenAccess(candidate.WebUI, IPAddress.Loopback, 9696).Should().BeTrue();
    }

    [Fact]
    public void EffectiveLoopbackAndUnchangedLegacyPublicBindingKeepExistingAuthBehavior()
    {
        var builder = WebApplication.CreateBuilder();
        var loopback = new WebUIConfig { Host = "::1", Port = 9696, AuthDisabled = true, AllowInsecureExposure = false };
        var loopbackListener = new LiveWebConfiguration(builder.WebHost, loopback);
        loopbackListener.AllowsOpenAccess(loopback, IPAddress.IPv6Loopback, 9696).Should().BeTrue();
        loopbackListener.AllowsOpenAccess(loopback, IPAddress.IPv6Loopback, 9797).Should().BeFalse();

        var legacy = new WebUIConfig { Host = "0.0.0.0", Port = 9696, AuthDisabled = true };
        var legacyListener = new LiveWebConfiguration(WebApplication.CreateBuilder().WebHost, legacy);
        legacyListener.AllowsOpenAccess(legacy, IPAddress.Loopback, 9696).Should().BeTrue();
        legacy.AuthDisabled = false;
        legacyListener.AllowsOpenAccess(legacy, IPAddress.Loopback, 9696).Should().BeFalse();
    }

    [Theory]
    [InlineData("192.0.2.10")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:192.0.2.10")]
    public void NonLoopbackListenerRequiresExplicitAcknowledgement(string host)
    {
        var config = new TorrentarrConfig { WebUI = new() { Host = host, AuthDisabled = true, AllowInsecureExposure = false } };
        var live = new LiveWebConfiguration(WebApplication.CreateBuilder().WebHost, config.WebUI);
        ConfigValidationHelper.WebUIListenerError(config.WebUI).Should().NotBeNull();
        live.ValidateAuthenticationChange(config).Should().NotBeNull();
        live.AllowsOpenAccess(config.WebUI, IPAddress.Parse(host), config.WebUI.Port).Should().BeFalse();
        config.WebUI.AllowInsecureExposure = null;
        live.ValidateAuthenticationChange(config).Should().BeNull();
        live.AllowsOpenAccess(config.WebUI, IPAddress.Parse(host), config.WebUI.Port).Should().BeTrue();
    }

    [Fact]
    public async Task ListenerChange_IsSentBeforeOldListenerCloses_AndNewListenerServes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var config = new TorrentarrConfig { WebUI = new() { Host = "127.0.0.1", Port = 0 } };
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.GetStatus()).Returns(new ConfigurationApplicationStatus(1, "applied", new(), null));
        var builder = WebApplication.CreateBuilder();
        builder.Configuration[WebHostDefaults.ServerUrlsKey] = "http://127.0.0.1:1";
        builder.Configuration["http_ports"] = "1";
        builder.Configuration["https_ports"] = "2";
        builder.Services.AddSingleton(reloader.Object);
        var live = new LiveWebConfiguration(builder.WebHost, config.WebUI);
        builder.Configuration[WebHostDefaults.ServerUrlsKey].Should().BeEmpty();
        builder.Configuration["http_ports"].Should().BeEmpty();
        builder.Configuration["https_ports"].Should().BeEmpty();
        await using var app = builder.Build();
        live.Attach(app, config);
        app.MapGet("/health", () => "ok");
        await app.StartAsync(timeout.Token);
        try
        {
            using var client = new HttpClient();
            using var response = await client.GetAsync(app.Urls.Single() + "/web/config/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            (await reader.ReadLineAsync(timeout.Token)).Should().StartWith("data: ");
            using (var socket = new TcpListener(IPAddress.Loopback, 0))
            {
                socket.Start();
                config.WebUI.Port = ((IPEndPoint)socket.LocalEndpoint).Port;
            }
            config.WebUI.Theme = "Light";
            reloader.Raise(r => r.ConfigReloaded += null, new ConfigReloadedEventArgs { Success = true, Revision = 2 });
            string? message;
            do { message = await reader.ReadLineAsync(timeout.Token); } while (string.IsNullOrEmpty(message));
            var data = JsonDocument.Parse(message![6..]).RootElement;
            data.GetProperty("webui").GetProperty("port").GetInt32().Should().Be(config.WebUI.Port);
            data.GetProperty("webui").GetProperty("theme").GetString().Should().Be("Light");
            response.Dispose();
            while (true)
            {
                try
                {
                    (await client.GetStringAsync($"http://127.0.0.1:{config.WebUI.Port}/health", timeout.Token)).Should().Be("ok");
                    break;
                }
                catch (HttpRequestException) { await Task.Delay(50, timeout.Token); }
            }
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}

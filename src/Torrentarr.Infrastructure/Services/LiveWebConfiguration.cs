using System.Net;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public sealed class LiveWebConfiguration
{
    private readonly ConcurrentDictionary<Guid, Func<Task>> _streams = new();
    private readonly SemaphoreSlim _updates = new(1, 1);
    private const string ListenerProofPath = "/web/listener-proof";
    private readonly ListenerSource _endpoints = new();
    private readonly IConfigurationRoot _listener;
    private volatile ListenerState _active;
    private volatile ListenerState? _candidate;
    private volatile string? _bindError;

    private sealed record ListenerState(string Slot, string Host, int Port, string Proof)
    {
        public IPAddress Address => IPAddress.Parse(Host);
        public string Url => new UriBuilder("http", Host, Port).Uri.GetLeftPart(UriPartial.Authority);
        public bool Accepts(IPAddress? address, int port) => port == Port && address != null
            && (Address.Equals(IPAddress.Any) || Address.Equals(IPAddress.IPv6Any) || Address.Equals(address));
    }

    private sealed class ListenerSource : ConfigurationProvider, IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public void SetEndpoints(ListenerState primary, ListenerState? candidate = null)
        {
            var endpoints = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                [$"Endpoints:{primary.Slot}:Url"] = primary.Url
            };
            if (candidate != null) endpoints[$"Endpoints:{candidate.Slot}:Url"] = candidate.Url;
            Data = endpoints;
            OnReload();
        }
    }

    public LiveWebConfiguration(IWebHostBuilder builder, WebUIConfig config)
    {
        _active = new("A", config.Host, config.Port, Guid.NewGuid().ToString("N"));
        _endpoints.SetEndpoints(_active);
        _listener = new ConfigurationBuilder().Add(_endpoints).Build();
        builder.UseSetting(WebHostDefaults.ServerUrlsKey, "");
        builder.UseSetting("http_ports", "");
        builder.UseSetting("https_ports", "");
        builder.ConfigureKestrel(options => options.Configure(_listener, reloadOnChange: true));
    }

    private static async Task<bool> WaitForBindAsync(ListenerState candidate, string urlBase, CancellationToken stoppingToken)
    {
        var address = candidate.Address;
        if (address.Equals(IPAddress.Any)) address = IPAddress.Loopback;
        else if (address.Equals(IPAddress.IPv6Any)) address = IPAddress.IPv6Loopback;
        if (!IPAddress.IsLoopback(address) && !System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(network => network.GetIPProperties().UnicastAddresses).Any(local => local.Address.Equals(address)))
            return false;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        // A newly bound endpoint can serve a valid proof slowly while the process is busy.
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(3) };
        var probe = new UriBuilder("http", address.ToString(), candidate.Port, urlBase + ListenerProofPath).Uri;
        try
        {
            while (true)
            {
                try
                {
                    if (await http.GetStringAsync(probe, lifetime.Token) == candidate.Proof) return true;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !lifetime.IsCancellationRequested) { }
                await Task.Delay(150, lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { return false; }
    }

    private static bool AllowsOpenAccess(WebUIConfig web, ListenerState listener) =>
        IPAddress.IsLoopback(listener.Address) || web.AllowInsecureExposure == true
        // Preserve the legacy warn-only setting on an unchanged, explicitly configured listener.
        || web.AllowInsecureExposure == null && listener.Host == web.Host && listener.Port == web.Port;

    internal string? ValidateAuthenticationChange(TorrentarrConfig candidate)
    {
        var web = candidate.WebUI;
        var pending = _candidate;
        return web.AuthDisabled && (!AllowsOpenAccess(web, _active) || pending != null && !AllowsOpenAccess(web, pending))
            ? "Keep WebUI authentication enabled until the saved listener is active, or explicitly allow unauthenticated access on the current listener."
            : null;
    }

    internal bool AllowsOpenAccess(WebUIConfig web, IPAddress? requestAddress, int requestPort)
    {
        var active = _active;
        var pending = _candidate;
        // A proven candidate may become active before Kestrel retires the old endpoint.
        var serving = pending != null && pending.Accepts(requestAddress, requestPort) ? pending : active;
        return web.AuthDisabled && AllowsOpenAccess(web, serving)
            && (web.AllowInsecureExposure == true || requestAddress == null || requestPort == 0
                || serving.Accepts(requestAddress, requestPort));
    }

    public void Attach(WebApplication app, TorrentarrConfig config)
    {
        var reloader = app.Services.GetRequiredService<IConfigReloader>();
        if (reloader is ConfigReloader publisher) publisher.ValidateCandidate += ValidateAuthenticationChange;
        reloader.ConfigReloaded += (_, args) =>
        {
            if (args.Success) _ = ApplyListenerAsync();
        };
        async Task ApplyListenerAsync()
        {
            try
            {
                await _updates.WaitAsync(app.Lifetime.ApplicationStopping);
                try
                {
                    var web = config.WebUI;
                    var active = _active;
                    _bindError = null;
                    if (active.Host != web.Host || active.Port != web.Port)
                    {
                        if (active.Port == web.Port)
                        {
                            _bindError = "Changing the bind address on the same port requires restarting Torrentarr.";
                        }
                        else
                        {
                            var candidate = new ListenerState(active.Slot == "A" ? "B" : "A", web.Host, web.Port, Guid.NewGuid().ToString("N"));
                            _candidate = candidate;
                            try
                            {
                                // Leave the known listener in place until the other socket serves this process.
                                _endpoints.SetEndpoints(active, candidate);
                                var bound = await WaitForBindAsync(candidate, UrlBaseHelper.NormalizeUrlBase(web.UrlBase), app.Lifetime.ApplicationStopping);
                                var current = config.LatestWebUI;
                                if (bound && current.Host == candidate.Host && current.Port == candidate.Port)
                                    _active = candidate;
                                else
                                    _bindError = "The saved WebUI listener could not bind. Torrentarr kept its previous address for this session. Correct the saved address before restarting.";
                                await Task.WhenAll(_streams.Values.Select(send => send()));
                            }
                            finally
                            {
                                _candidate = null;
                                _endpoints.SetEndpoints(_active);
                            }
                            return;
                        }
                    }
                    await Task.WhenAll(_streams.Values.Select(send => send()));
                }
                finally { _updates.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { app.Logger.LogWarning(ex, "Live WebUI listener update failed"); }
        }
        app.MapGet(ListenerProofPath, (HttpContext context) =>
        {
            var local = context.Connection.LocalIpAddress;
            var port = context.Connection.LocalPort;
            var candidate = _candidate;
            var active = _active;
            // Do not publish a candidate's proof on the previously active socket.
            var proof = candidate != null && candidate.Accepts(local, port) ? candidate.Proof
                : active.Accepts(local, port) ? active.Proof : null;
            context.Response.Headers.CacheControl = "no-store";
            // Only a process/address marker is public. Do not send browser credentials with the probe.
            context.Response.Headers.AccessControlAllowOrigin = "*";
            return proof == null ? Results.NotFound() : Results.Text(proof);
        });

        app.MapGet("/web/config/events", async (HttpContext context) =>
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            var id = Guid.NewGuid();
            using var writing = new SemaphoreSlim(1, 1);
            using var stopped = context.CreateWebUIStreamLifetime(app.Lifetime.ApplicationStopping);
            string? last = null;
            async Task SendAsync()
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    await writing.WaitAsync(timeout.Token);
                    try
                    {
                        var web = config.WebUI;
                        var active = _active;
                        var json = JsonSerializer.Serialize(new
                        {
                            application = reloader.GetStatus(),
                            webui = new
                            {
                                host = active.Host,
                                port = active.Port,
                                urlBase = UrlBaseHelper.NormalizeUrlBase(web.UrlBase),
                                behindHttpsProxy = web.BehindHttpsProxy,
                                theme = web.Theme,
                                viewDensity = web.ViewDensity,
                                liveArr = web.LiveArr
                            },
                            listener = new
                            {
                                savedHost = web.Host,
                                savedPort = web.Port,
                                proof = active.Proof,
                                error = _bindError
                            }
                        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                        if (json == last) return;
                        // Polling can observe the new config before the reload notification.
                        if (!context.HasCurrentWebUIStreamPolicy())
                        {
                            stopped.Cancel();
                            return;
                        }
                        await context.Response.WriteAsync($"data: {json}\n\n", timeout.Token);
                        await context.Response.Body.FlushAsync(timeout.Token);
                        last = json;
                    }
                    finally { writing.Release(); }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    _streams.TryRemove(id, out _);
                    stopped.Cancel();
                }
            }
            _streams[id] = SendAsync;
            try
            {
                await SendAsync();
                while (!stopped.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stopped.Token);
                    await SendAsync();
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                _streams.TryRemove(id, out _);
                // A broadcast may already own this callback; finish it before disposing its resources.
                await _updates.WaitAsync();
                _updates.Release();
            }
        });
        app.UseWhen(_ => config.WebUI.BehindHttpsProxy, branch => branch.UseForwardedHeaders(new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        }));
        app.Use(async (context, next) =>
        {
            context.Features.Set(this);
            var path = context.Request.Path;
            var pathBase = context.Request.PathBase;
            var prefix = UrlBaseHelper.NormalizeUrlBase(config.WebUI.UrlBase);
            if (prefix.Length > 0 && path.StartsWithSegments(new PathString(prefix), out var matched, out var remaining))
            {
                context.Request.PathBase = pathBase.Add(matched);
                context.Request.Path = remaining;
            }
            try { await next(context); }
            finally { context.Request.Path = path; context.Request.PathBase = pathBase; }
        });
    }
}

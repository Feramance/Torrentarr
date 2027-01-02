using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class ArrRedirectTests
{
    [Theory]
    [InlineData("radarr", false)]
    [InlineData("sonarr", false)]
    [InlineData("lidarr", false)]
    [InlineData("readarr", false)]
    [InlineData("radarr", true)]
    [InlineData("sonarr", true)]
    [InlineData("lidarr", true)]
    [InlineData("readarr", true)]
    public async Task CredentialedArrInventoryDoesNotFollowRedirect(string app, bool skipTls)
    {
        await using var target = new RedirectFixture("[]");
        await using var origin = new RedirectFixture(ctx => ctx.Request.Url!.AbsolutePath switch
        {
            "/proxy/api" => (200, "{\"current\":\"v3\"}"),
            "/proxy/api/v3/system/status" when app == "sonarr" => (200, "{\"version\":\"4.0.0.1\"}"),
            _ => (307, target.BaseUrl)
        });
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = origin.BaseUrl + "/proxy";
        Task Query(string url) => app switch
        {
            "radarr" => new RadarrClient(url, "fixture", skipTls).GetMoviesAsync(safety.Token),
            "sonarr" => new SonarrClient(url, "fixture", skipTls).GetSeriesAsync(safety.Token),
            "lidarr" => new LidarrClient(url, "fixture", skipTls).GetArtistsAsync(safety.Token),
            _ => new ReadarrClient(url, "fixture", skipTls).GetAuthorsAsync(safety.Token)
        };

        // Assert destination first: on vulnerable clients, this shows the actual forwarded key.
        var error = await Record.ExceptionAsync(() => Query(endpoint));
        target.ReceivedKeys.Should().BeEmpty();
        error.Should().BeOfType<ArrApiException>();
        origin.ReceivedKeys.Should().Contain("fixture");
        await using var canonical = new RedirectFixture(ctx => ctx.Request.Url!.AbsolutePath switch
        {
            "/proxy/api" => (200, "{\"current\":\"v3\"}"),
            "/proxy/api/v3/system/status" when app == "sonarr" => (200, "{\"version\":\"4.0.0.1\"}"),
            _ => (200, "[]")
        });
        await Query(canonical.BaseUrl + "/proxy");
        canonical.ReceivedKeys.Should().Contain("fixture");
    }

    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    public async Task OrdinaryQueueMutationDoesNotFollowRedirect(int status)
    {
        await using var target = new RedirectFixture("{}");
        await using var origin = new RedirectFixture(_ => (status, target.BaseUrl));
        var accepted = await new RadarrClient(origin.BaseUrl, "fixture")
            .DeleteFromQueueAsync(1, removeFromClient: false, blocklist: true);
        target.ReceivedKeys.Should().BeEmpty();
        accepted.Should().BeFalse();
        origin.ReceivedKeys.Should().ContainSingle().Which.Should().Be("fixture");
    }

    [Theory]
    [InlineData("radarr", 200, false, false)]
    [InlineData("lidarr", 200, false, false)]
    [InlineData("readarr", 200, false, false)]
    [InlineData("radarr", 400, true, false)]
    [InlineData("lidarr", 400, true, false)]
    [InlineData("readarr", 400, true, false)]
    [InlineData("radarr", 400, false, true)]
    [InlineData("lidarr", 400, false, true)]
    [InlineData("readarr", 400, false, true)]
    public async Task QueueMutationPreservesRequestAndFailureContract(string app, int status, bool singleAttempt, bool throwOnFailure)
    {
        var received = new System.Collections.Concurrent.ConcurrentQueue<(string Method, string Path, string? Remove, string? Blocklist, string? Skip)>();
        await using var origin = new RedirectFixture(ctx =>
        {
            var request = ctx.Request;
            received.Enqueue((request.HttpMethod, request.Url!.AbsolutePath, request.QueryString["removeFromClient"],
                request.QueryString["blocklist"], request.QueryString["skipRedownload"]));
            return (status, "{}");
        });
        async Task<bool> Delete()
        {
            switch (app)
            {
                case "radarr":
                    using (var client = new RadarrClient(origin.BaseUrl, "fixture"))
                        return await client.DeleteFromQueueAsync(17, false, true, skipRedownload: true, throwOnFailure: throwOnFailure, singleAttempt: singleAttempt);
                case "lidarr":
                    using (var client = new LidarrClient(origin.BaseUrl, "fixture"))
                        return await client.DeleteFromQueueAsync(17, false, true, skipRedownload: true, throwOnFailure: throwOnFailure, singleAttempt: singleAttempt);
                default:
                    using (var client = new ReadarrClient(origin.BaseUrl, "fixture"))
                        return await client.DeleteFromQueueAsync(17, false, true, skipRedownload: true, throwOnFailure: throwOnFailure, singleAttempt: singleAttempt);
            }
        }
        if (throwOnFailure)
            await FluentActions.Awaiting(Delete).Should().ThrowAsync<ArrApiException>();
        else
            (await Delete()).Should().Be(status == 200);
        received.Should().ContainSingle().Which.Should().Be(("DELETE", $"/api/{(app == "radarr" ? "v3" : "v1")}/queue/17", "false", "true", "true"));
        origin.ReceivedKeys.Should().ContainSingle().Which.Should().Be("fixture");
    }

    [Theory]
    [InlineData(false, "ApiKey", 302)]
    [InlineData(true, "ApiKey", 307)]
    [InlineData(false, "X-Api-Key", 308)]
    [InlineData(true, "X-Api-Key", 302)]
    public async Task SharedCredentialedHttpClientDoesNotForwardCustomKey(bool skipTls, string header, int status)
    {
        await using var target = new RedirectFixture("[]");
        await using var origin = new RedirectFixture(_ => (status, target.BaseUrl));
        using var http = TlsSkipHelper.CreateHttpClient(skipTls);
        using var request = new HttpRequestMessage(HttpMethod.Get, origin.BaseUrl);
        request.Headers.Add(header, "fixture");
        using var response = await http.SendAsync(request);
        target.ReceivedKeys.Should().BeEmpty();
        ((int)response.StatusCode).Should().Be(status);
        origin.ReceivedKeys.Should().ContainSingle().Which.Should().Be("fixture");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeerrDefaultFetcherRejectsRedirect(bool skipTls)
    {
        await using var target = new RedirectFixture("[]");
        await using var origin = new RedirectFixture(_ => (307, target.BaseUrl));
        var config = new OverseerrConfig { OverseerrURI = origin.BaseUrl, OverseerrAPIKey = "fixture", SkipTLSVerify = skipTls };
        var error = await Record.ExceptionAsync(() => new OverseerrRequestFetcher(NullLogger.Instance)
            .FetchAsync(config, "movie", CancellationToken.None));
        target.ReceivedKeys.Should().BeEmpty();
        error.Should().BeOfType<HttpRequestException>();
        origin.ReceivedKeys.Should().ContainSingle().Which.Should().Be("fixture");
    }

    internal sealed class RedirectFixture : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly Task _server;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string?> _receivedKeys = new();
        internal string BaseUrl { get; }
        internal string?[] ReceivedKeys => _receivedKeys.ToArray();

        internal RedirectFixture(string payload) : this(_ => (200, payload)) { }

        internal RedirectFixture(Func<HttpListenerContext, (int Status, string Value)> respond)
        {
            _listener = LoopbackHttpListener.Start(out var port);
            BaseUrl = $"http://127.0.0.1:{port}";
            _server = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                    _receivedKeys.Enqueue(context.Request.Headers["X-Api-Key"] ?? context.Request.Headers["ApiKey"]);
                    var (status, value) = respond(context);
                    context.Response.StatusCode = status;
                    if (status is >= 300 and < 400)
                        context.Response.RedirectLocation = value;
                    else
                    {
                        var bytes = Encoding.UTF8.GetBytes(value);
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength64 = bytes.Length;
                        await context.Response.OutputStream.WriteAsync(bytes);
                    }
                    context.Response.Close();
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            await _server;
        }
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class QBittorrentInventoryResponseTests
{
    private const string TargetHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Theory]
    [InlineData(200, "null")]
    [InlineData(200, "[{}]")]
    [InlineData(200, "[null]")]
    [InlineData(200, "[{\"hash\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"}]")]
    [InlineData(404, "proxy response")]
    public Task TargetedInventoryDoesNotReportAbsenceForUnreliableResponses(int status, string body) =>
        Request(status, body, "targeted", async action =>
            await FluentActions.Awaiting(action).Should().ThrowAsync<HttpRequestException>());

    [Theory]
    [InlineData("[{}]")]
    [InlineData("[null]")]
    [InlineData("[{\"hash\":null}]")]
    [InlineData("[{\"hash\":\"abc\"}]")]
    public Task FullInventoryRejectsUnidentifiableEntries(string body) =>
        Request(200, body, "torrents", async action =>
            await FluentActions.Awaiting(action).Should().ThrowAsync<HttpRequestException>());

    [Fact]
    public Task TargetedInventoryAcceptsAnExplicitEmptyArray() =>
        Request(200, "[]", "targeted", async action => await action());

    [Theory]
    [InlineData("valid", true)]
    [InlineData("hybrid", true)]
    [InlineData("truncated-hash", false)]
    [InlineData("missing-metadata", false)]
    [InlineData("bad-count", false)]
    [InlineData("bad-hash", false)]
    [InlineData("bad-state", false)]
    [InlineData("changed-incarnation", false)]
    public async Task PieceEvidenceRequiresExactNativeIdentityAndCompleteOrderedVectors(string scenario, bool accepted)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new QBittorrentClient("127.0.0.1", port, "user", "password");
        var v2 = new string('b', 64);
        var requested = scenario == "hybrid" ? v2 : TargetHash;
        var native = scenario == "truncated-hash" ? new string('c', 40) : requested;
        string Properties(long added) => $$"""{"hash":"{{native}}","infohash_v1":"{{TargetHash}}","infohash_v2":"{{(scenario == "hybrid" ? v2 : "")}}","has_metadata":{{(scenario == "missing-metadata" ? "false" : "true")}},"piece_size":4,"total_size":6,"pieces_num":2,"addition_date":{{added}}}""";
        var expectedCalls = scenario switch { "truncated-hash" or "missing-metadata" => 1, "bad-count" => 2, _ => 4 };
        var replies = new[]
        {
            ("properties", Properties(10)),
            ("pieceHashes", scenario == "bad-count" ? "[]" : $"[\"{TargetHash.ToUpperInvariant()}\",\"{(scenario == "bad-hash" ? "invalid" : new string('d', 40))}\"]"),
            ("pieceStates", scenario == "bad-state" ? "[2,3]" : "[2,0]"),
            ("properties", Properties(scenario == "changed-incarnation" ? 11 : 10))
        };
        var server = Task.Run(async () =>
        {
            foreach (var reply in replies.Take(expectedCalls))
            {
                var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
                context.Request.HttpMethod.Should().Be("GET");
                context.Request.Url!.AbsolutePath.Should().Be("/api/v2/torrents/" + reply.Item1);
                context.Request.QueryString["hash"].Should().Be(requested);
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(reply.Item2), timeout.Token);
                context.Response.Close();
            }
        });
        var observed = await client.GetTorrentPieceEvidenceAsync(requested, timeout.Token);
        await server;
        if (!accepted) { observed.Should().BeNull(); return; }
        observed.Should().NotBeNull();
        observed!.V1InfoHash.Should().Be(TargetHash);
        observed.V2InfoHash.Should().Be(scenario == "hybrid" ? v2 : null);
        observed.AddedOn.Should().Be(10);
        observed.PieceSize.Should().Be(4);
        observed.TotalSize.Should().Be(6);
        observed.Hashes.Should().Equal(TargetHash, new string('d', 40));
        observed.States.Should().Equal(2, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PieceEvidenceRejectsOversizedTransportBody(bool chunked)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = new QBittorrentClient("127.0.0.1", port, "user", "password");
        var heldOpen = new List<HttpListenerResponse>();
        var server = Task.Run(async () =>
        {
            var bytes = new byte[64 * 1024];
            try
            {
                while (!timeout.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
                    heldOpen.Add(context.Response);
                    try
                    {
                        context.Response.SendChunked = chunked;
                        if (!chunked) context.Response.ContentLength64 = 8_000_001;
                        var written = chunked ? 8_000_001 : 1;
                        for (var sent = 0; sent < written; sent += bytes.Length)
                            await context.Response.OutputStream.WriteAsync(bytes.AsMemory(0, Math.Min(bytes.Length, written - sent)), timeout.Token);
                        await context.Response.OutputStream.FlushAsync(timeout.Token);
                        // Deliberately never send EOF: the client must reject the oversized body
                        // from its bounded transport read, not after buffering the whole response.
                    }
                    catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException) { }
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            finally { foreach (var response in heldOpen) response.Abort(); }
        });
        try
        {
            (await client.GetTorrentPieceEvidenceAsync(TargetHash, timeout.Token).WaitAsync(TimeSpan.FromSeconds(15))).Should().BeNull();
        }
        finally { timeout.Cancel(); await server; }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TrackerReadDistinguishesItsOwnDeadlineFromCallerCancellation(bool callerCancels, bool renewSession)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(safety.Token);
        var clock = new TrackerReadClock();
        using var client = new QBittorrentClient("127.0.0.1", port, "user", "password") { Clock = clock };
        var read = client.GetTorrentTrackersAsync("fixture", caller.Token);
        var pending = await listener.GetContextAsync().WaitAsync(safety.Token);
        if (renewSession)
        {
            pending.Response.StatusCode = 403;
            pending.Response.ContentLength64 = 0;
            pending.Response.Close();
            pending = await listener.GetContextAsync().WaitAsync(safety.Token);
            pending.Request.Url!.AbsolutePath.Should().Be("/api/v2/auth/login");
        }
        try
        {
            if (callerCancels)
            {
                caller.Cancel();
                (await FluentActions.Awaiting(() => read).Should().ThrowAsync<OperationCanceledException>())
                    .Which.CancellationToken.Should().Be(caller.Token);
            }
            else
            {
                clock.Expire();
                var error = (await FluentActions.Awaiting(() => read).Should().ThrowAsync<HttpRequestException>()).Which;
                error.Should().BeAssignableTo<Torrentarr.Core.Services.IFailureDiagnostic>()
                    .Which.Diagnosis.Cause.Should().Be("timeout");
                caller.IsCancellationRequested.Should().BeFalse();
            }
        }
        finally { pending.Response.Abort(); }
    }

    [Fact]
    public async Task TrackerDeadlineDefersOnlyThatClientUntilTheNextPass()
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var clock = new TrackerReadClock();
        using var slow = new QBittorrentClient("127.0.0.1", port, "user", "password", instanceId: "slow") { Clock = clock };
        using var healthy = new QBittorrentClient("127.0.0.1", port, "user", "password", instanceId: "healthy");
        async Task ReplyAsync(string hash, QBittorrentClient client)
        {
            var reading = client.GetTorrentTrackersAsync(hash, safety.Token);
            var request = await listener.GetContextAsync().WaitAsync(safety.Token);
            request.Request.QueryString["hash"].Should().Be(hash);
            await request.Response.OutputStream.WriteAsync("[]"u8.ToArray(), safety.Token);
            request.Response.Close();
            (await reading).Should().BeEmpty();
        }

        using (new QBittorrentClient.TrackerReadPass())
        {
            var first = slow.GetTorrentTrackersAsync("first", safety.Token);
            var pending = await listener.GetContextAsync().WaitAsync(safety.Token);
            try
            {
                clock.Expire();
                await FluentActions.Awaiting(() => first).Should().ThrowAsync<HttpRequestException>();
                await FluentActions.Awaiting(() => slow.GetTorrentTrackersAsync("skip-this", safety.Token))
                    .Should().ThrowAsync<HttpRequestException>();
                await ReplyAsync("sibling", healthy);
            }
            finally { pending.Response.Abort(); }
        }
        using (new QBittorrentClient.TrackerReadPass())
            await ReplyAsync("fresh-next-pass", slow);
    }

    private sealed class TrackerReadClock : TimeProvider
    {
        private TimerCallback? _callback;
        private object? _state;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            dueTime.Should().Be(TimeSpan.FromSeconds(20));
            _callback = callback;
            _state = state;
            return TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Expire()
        {
            _callback.Should().NotBeNull("the tracker operation should have its own deadline");
            _callback!(_state);
        }
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(400, false)]
    public async Task ReannouncePostsHashesAndReportsClientAcceptance(int status, bool accepted)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            var request = await listener.GetContextAsync().WaitAsync(timeout.Token);
            request.Request.Url!.AbsolutePath.Should().Be("/api/v2/torrents/reannounce");
            request.Request.HttpMethod.Should().Be("POST");
            using var reader = new StreamReader(request.Request.InputStream);
            Uri.UnescapeDataString(await reader.ReadToEndAsync(timeout.Token)).Should().Be("hashes=first|second");
            request.Response.StatusCode = status;
            request.Response.ContentLength64 = 0;
            request.Response.Close();
        });
        using var client = new QBittorrentClient("127.0.0.1", port, "user", "password");
        (await client.ReannounceTorrentsAsync(["first", "second"], timeout.Token)).Should().Be(accepted);
        await server;
    }

    [Theory]
    [InlineData(200, "2.14.1", true, null)]
    [InlineData(200, "2.13.1", false, "support was not confirmed")]
    [InlineData(401, "secret-response", false, "rejected the API key")]
    [InlineData(403, "secret-response", false, "denied API-key access")]
    public async Task ApiKeyAuthentication_UsesBearerWithoutCookieLogin(int status, string response, bool accepted, string? reason)
    {
        const string key = "qbt_ABCDEFGHIJKLMNOPQRSTUVWXYZ01";
        using var listener = LoopbackHttpListener.Start(out var port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task ReplyAsync(string path, int code, string content)
        {
            var request = await listener.GetContextAsync().WaitAsync(timeout.Token);
            request.Request.Url!.AbsolutePath.Should().Be(path);
            request.Request.Headers["Authorization"].Should().Be("Bearer " + key);
            request.Request.Headers["Cookie"].Should().BeNull();
            request.Response.StatusCode = code;
            var bytes = Encoding.UTF8.GetBytes(content);
            request.Response.ContentLength64 = bytes.Length;
            await request.Response.OutputStream.WriteAsync(bytes, timeout.Token);
            request.Response.Close();
        }
        var server = Task.Run(async () =>
        {
            await ReplyAsync("/api/v2/app/webapiVersion", status, response);
            if (!accepted) return;
            await ReplyAsync("/api/v2/torrents/info", 200, "[]");
            await ReplyAsync("/api/v2/torrents/delete", 200, "");
            await ReplyAsync("/api/v2/app/webapiVersion", status, response);
        });
        using var client = new QBittorrentClient("127.0.0.1", port, "user", "password", apiKey: key);
        (await client.LoginAsync(timeout.Token)).Should().Be(accepted);
        if (accepted)
        {
            (await client.GetTorrentsAsync(cancellationToken: timeout.Token)).Should().BeEmpty();
            (await client.DeleteTorrentsAsync(["fixture-hash"], deleteFiles: false, timeout.Token)).Should().BeTrue();
            (await client.LoginAsync(timeout.Token)).Should().BeTrue();
        }
        else
        {
            client.LastConnectionFailure.Should().Contain(reason!).And.NotContain(key).And.NotContain(response);
        }
        await server;
    }

    [Theory]
    [InlineData(401, "private-response private-password", TorrentClientConnectionFailureKind.AuthenticationRejected)]
    [InlineData(200, "Fails.", TorrentClientConnectionFailureKind.AuthenticationRejected)]
    [InlineData(403, "private-response", TorrentClientConnectionFailureKind.Transient)]
    [InlineData(403, "Fails.", TorrentClientConnectionFailureKind.Transient)]
    [InlineData(503, "private-response", TorrentClientConnectionFailureKind.Transient)]
    public async Task FailedPasswordLogin_ClassifiesStockResponsesWithoutExposingTheBody(
        int status, string body, TorrentClientConnectionFailureKind expected)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
                    context.Request.Url!.AbsolutePath.Should().Be("/api/v2/auth/login");
                    context.Response.StatusCode = status;
                    var bytes = Encoding.UTF8.GetBytes(body);
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes, timeout.Token);
                    context.Response.Close();
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        });
        try
        {
            using var client = new QBittorrentClient("127.0.0.1", port, "private-user", "private-password");
            (await client.LoginAsync(timeout.Token)).Should().BeFalse();
            client.LastConnectionFailureKind.Should().Be(expected);
            client.LastLoginFailure.Should().Contain($"HTTP {status}").And.NotContain("private-response").And.NotContain("private-password");
            client.LastConnectionFailure.Should().Contain($"HTTP {status}").And.NotContain("private-response").And.NotContain("private-password");
            if (status == 403)
                client.LastLoginFailure.Should().NotContain("rejected credentials");
        }
        finally
        {
            await timeout.CancelAsync();
            await server;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedLogin_PreservesTransportDiagnosisWithoutCredentials(bool useKey)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Listen();
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // Reset accepted connections; bound non-listening sockets can time out on macOS and Windows.
        var server = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var connection = await socket.AcceptAsync(timeout.Token);
                    connection.LingerState = new LingerOption(true, 0);
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        });
        const string key = "qbt_ABCDEFGHIJKLMNOPQRSTUVWXYZ01";
        using var client = new QBittorrentClient("127.0.0.1", port, "private-user", "private-password", apiKey: useKey ? key : null);
        try
        {
            (await client.LoginAsync(timeout.Token)).Should().BeFalse();
            if (useKey)
                client.LastConnectionFailure.Should().Contain("Unable to reach qBittorrent").And.NotContain(key);
            else
                client.LastConnectionFailure.Should().Contain("transport=").And.MatchRegex(@"(?:Socket error=|Network failure: )\w+\.");
            client.LastConnectionFailure.Should().NotContain("private-user").And.NotContain("private-password");
        }
        finally
        {
            await timeout.CancelAsync();
            await server;
        }
    }

    [Theory]
    [InlineData(403, "", "version")]
    [InlineData(503, "secret-response", "version")]
    [InlineData(403, "", "torrents")]
    [InlineData(403, "", "files")]
    [InlineData(503, "secret-response", "files")]
    [InlineData(403, "", "trackers")]
    [InlineData(404, "proxy-response", "trackers")]
    [InlineData(200, "null", "torrents")]
    [InlineData(200, "{}", "files")]
    [InlineData(200, "invalid", "trackers")]
    [InlineData(200, "", "torrents")]
    public async Task FailedOrInvalidInventory_ThrowsWithoutResponseSecrets(int status, string body, string operation)
    {
        await Request(status, body, operation, async action =>
            (await FluentActions.Awaiting(action).Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().NotContain(body == "" ? "secret" : body));
    }

    [Theory]
    [InlineData("torrents")]
    [InlineData("files")]
    [InlineData("trackers")]
    public async Task SuccessfulEmptyArray_IsAccepted(string operation)
        => await Request(200, "[]", operation, async action => await action());

    [Theory]
    [InlineData(200, "1")]
    [InlineData(200, "0")]
    [InlineData(200, "unknown")]
    [InlineData(404, "")]
    public async Task AlternateSpeedLimits_RequireAnExplicitQBitState(int status, string body)
        => await Request(status, body, "alternate-speed", action => action());

    [Theory]
    [InlineData(200, "v5.2.0")]
    [InlineData(200, "<html>login</html>")]
    [InlineData(403, "Forbidden")]
    public async Task BlankCredentials_VerifyClientConfiguredBypass(int status, string body)
        => await Request(status, body, "bypass", action => action());

    [Theory]
    [InlineData("torrents")]
    [InlineData("files")]
    [InlineData("trackers")]
    [InlineData("version")]
    public async Task ExpiredSession_ReauthenticatesAndRetriesInventoryOnce(string operation)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        var paths = new List<string>();
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                var request = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                paths.Add(request.Request.Url!.AbsolutePath);
                request.Response.StatusCode = i == 0 ? 403 : 200;
                if (i == 1) request.Response.Headers.Add("Set-Cookie", "SID=renewed; Path=/");
                if (i == 2) request.Request.Headers["Cookie"].Should().Contain("SID=renewed");
                var bytes = Encoding.UTF8.GetBytes(i == 1 ? "Ok." : operation == "version" ? "v5.1.0" : "[]");
                request.Response.ContentLength64 = bytes.Length;
                await request.Response.OutputStream.WriteAsync(bytes);
                request.Response.Close();
            }
        });
        using var client = new QBittorrentClient("127.0.0.1", port, "u", "p");
        if (operation == "version") (await client.GetVersionAsync()).Should().Be("v5.1.0");
        else if (operation == "files") await client.GetTorrentFilesAsync("abc");
        else if (operation == "trackers") await client.GetTorrentTrackersAsync("abc");
        else await client.GetTorrentsAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(10));
        paths[1].Should().Be("/api/v2/auth/login");
        paths[2].Should().Be(paths[0]);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(-1)]
    public async Task Delete_DistinguishesRejectionFromUncertainOutcomeWithoutRetry(int status)
    {
        await Request(status, "", "delete", async action =>
        {
            if (status is 200 or 400 or 401 or 403) await action();
            else (await FluentActions.Awaiting(action).Should().ThrowAsync<HttpRequestException>())
                .Which.Message.Should().Contain("outcome is uncertain");
        });
    }

    [Theory]
    [InlineData("download-rate", 400, "http-rejected")]
    [InlineData("upload-rate", 404, "http-rejected")]
    [InlineData("download-rate", 504, "timeout")]
    [InlineData("upload-rate", 504, "timeout")]
    public Task ConfiguredRateMutationsRetainRealNativeFailureEvidence(string operation, int status, string cause) =>
        Request(status, "", operation, async action =>
        {
            using var observation = FailureObservation.Begin();
            await action();
            observation.Failure.Should().NotBeNull();
            observation.Failure!.Cause.Should().Be(cause);
            observation.Failure.HttpStatus.Should().Be(status);
        });

    private static async Task Request(int status, string body, string operation, Func<Func<Task>, Task> verify)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var cancellation = new CancellationTokenSource();
        var requests = 0;
        var server = Task.Run(async () =>
        {
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    var request = await listener.GetContextAsync().WaitAsync(cancellation.Token);
                    Interlocked.Increment(ref requests);
                    if (operation == "targeted")
                    {
                        request.Request.Url!.AbsolutePath.Should().Be("/api/v2/torrents/info");
                        request.Request.QueryString["hashes"].Should().Be(TargetHash);
                    }
                    if (operation == "alternate-speed")
                        request.Request.Url!.AbsolutePath.Should().Be("/api/v2/transfer/speedLimitsMode");
                    if (operation is "download-rate" or "upload-rate")
                        request.Request.Url!.AbsolutePath.Should().Be(operation == "download-rate" ? "/api/v2/torrents/setDownloadLimit" : "/api/v2/torrents/setUploadLimit");
                    if (operation == "bypass")
                    {
                        request.Request.Url!.AbsolutePath.Should().Be("/api/v2/app/version");
                        request.Request.Headers["Authorization"].Should().BeNull();
                    }
                    if (status == -1)
                    {
                        request.Response.ContentLength64 = 100;
                        await request.Response.OutputStream.WriteAsync(new byte[] { 1 });
                        await request.Response.OutputStream.FlushAsync();
                        request.Response.Abort();
                        continue;
                    }
                    request.Response.StatusCode = status;
                    var bytes = Encoding.UTF8.GetBytes(body);
                    request.Response.ContentLength64 = bytes.Length;
                    await request.Response.OutputStream.WriteAsync(bytes);
                    request.Response.Close();
                }
            }
            catch (OperationCanceledException) { }
        });
        using var client = operation == "bypass"
            ? new QBittorrentClient("127.0.0.1", port, "", "")
            : new QBittorrentClient("127.0.0.1", port, "u", "p");
        Func<Task> action = operation switch
        {
            "delete" => async () => { (await client.DeleteTorrentsAsync(["abc"])).Should().Be(status == 200); }
            ,
            "download-rate" => async () => { (await client.SetDownloadLimitAsync(TargetHash, 1024)).Should().BeFalse(); }
            ,
            "upload-rate" => async () => { (await client.SetUploadLimitAsync(TargetHash, 2048)).Should().BeFalse(); }
            ,
            "version" => async () => { await client.GetVersionAsync(); }
            ,
            "files" => async () => { (await client.GetTorrentFilesAsync("abc")).Should().BeEmpty(); }
            ,
            "targeted" => async () => { (await client.GetTorrentAsync(TargetHash)).Should().BeNull(); }
            ,
            "trackers" => async () => { (await client.GetTorrentTrackersAsync("abc")).Should().BeEmpty(); }
            ,
            "alternate-speed" => async () =>
            {
                bool? expected = status == 200 ? body switch { "0" => false, "1" => true, _ => null } : null;
                (await client.GetAlternateSpeedLimitsStateAsync()).Should().Be(expected);
            }
            ,
            "bypass" => async () => { (await client.LoginAsync()).Should().Be(status == 200 && body == "v5.2.0"); }
            ,
            _ => async () => { (await client.GetTorrentsAsync()).Should().BeEmpty(); }
        };
        try { await verify(() => action().WaitAsync(TimeSpan.FromSeconds(10))); }
        finally
        {
            cancellation.Cancel();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
        requests.Should().Be(operation is "delete" or "bypass" ? 1 : status == 503 ? 4 : status == 403 ? 2 : 1);
    }
}

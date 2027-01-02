using System.Collections.Concurrent;
using System.Net;
using FluentAssertions;
using RestSharp;
using Serilog;
using Serilog.Context;
using Serilog.Core;
using Serilog.Events;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Http;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

[Collection(nameof(ConfigReloaderTests))]
public sealed class HttpDiagnosticLoggingTests
{
    private sealed class Events : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Items { get; } = new();
        public Action<LogEvent>? OnEmit { get; init; }
        public void Emit(LogEvent logEvent)
        {
            Items.Enqueue(logEvent);
            OnEmit?.Invoke(logEvent);
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public ConcurrentDictionary<string, int> Calls { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var count = Calls.AddOrUpdate(path, 1, (_, n) => n + 1);
            if (path == "/cancel") throw new OperationCanceledException(ct);
            var status = path == "/once" || path == "/retry" && count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("private-response-body") });
        }
    }

    [Fact]
    public async Task ExhaustedRetries_LogFinalFailureAndKeepTheOriginalAttemptLimit()
    {
        var events = new Events();
        using var log = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(events).CreateLogger();
        var previous = Log.Logger;
        Log.Logger = log;
        try
        {
            using var handler = new Handler();
            using var client = new RestClient(new RestClientOptions("http://example.test") { ConfigureMessageHandler = _ => handler });
            (await HttpRetryHelper.ExecuteQBitAsync(client, new RestRequest("/once"))).IsSuccessful.Should().BeFalse();
            handler.Calls["/once"].Should().Be(4);
            events.Items.Count(e => e.MessageTemplate.Text.StartsWith("HTTP retry scheduled")).Should().Be(3);
            events.Items.Last().RenderMessage().Should().Contain("attempts=4").And.Contain("status=503").And.Contain("successful=False");
        }
        finally { Log.Logger = previous; }
    }

    [Fact]
    public async Task ConcurrentRequests_LogAttemptsAndRetriesWithoutCrossingContextsOrLeakingSecrets()
    {
        var events = new Events();
        using var log = new LoggerConfiguration().MinimumLevel.Verbose().Enrich.FromLogContext().WriteTo.Sink(events).CreateLogger();
        var previous = Log.Logger;
        Log.Logger = log;
        try
        {
            using var handler = new Handler();
            using var client = new RestClient(new RestClientOptions("http://example.test") { ConfigureMessageHandler = _ => handler });
            async Task Run(string path, string cycle)
            {
                using var instance = LogContext.PushProperty("ProcessInstance", "Arr-" + cycle);
                using var context = LogContext.PushProperty("CycleId", cycle);
                var request = new RestRequest(path + "?apikey=query-secret");
                request.AddHeader("Authorization", "Bearer header-secret");
                (await HttpRetryHelper.ExecuteArrAsync(client, request)).IsSuccessful.Should().BeTrue();
            }
            await Task.WhenAll(Run("/retry", "A"), Run("/success", "B"));
            handler.Calls["/retry"].Should().Be(2);
            handler.Calls["/success"].Should().Be(1);
            var messages = string.Join('\n', events.Items.Select(e => e.RenderMessage()));
            messages.Should().Contain("HTTP retry scheduled").And.Contain("delay=500.0ms").And.Contain("status=503").And.Contain("attempts=2")
                .And.NotContain("query-secret").And.NotContain("header-secret").And.NotContain("private-response-body");
            foreach (var entry in events.Items)
            {
                var cycle = ((ScalarValue)entry.Properties["CycleId"]).Value!.ToString();
                entry.Properties["ProcessInstance"].ToString().Should().Be('"' + "Arr-" + cycle + '"');
                entry.RenderMessage().Should().Contain(cycle == "A" ? "/retry" : "/success");
            }
        }
        finally { Log.Logger = previous; }
    }

    [Fact]
    public async Task ReloadKeepsAdmittedChildRequestButDisallowsAnotherMutation()
    {
        var config = new TorrentarrConfig();
        using var operation = config.BeginOperation();
        using var outer = config.BeginCycle(default);
        using var child = config.BeginCycle(outer.Token, TimeSpan.FromSeconds(10));
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = child.Token.Register(() => cancelled.TrySetResult());
        using var handler = new AwaitingHandler(admitted, release);
        using var client = new RestClient(new RestClientOptions("http://example.test") { ConfigureMessageHandler = _ => handler });
        var pending = HttpRetryHelper.ExecuteQBitOnceAsync(client, new RestRequest("/write", Method.Post), child.Token);
        await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        config.Apply(new TorrentarrConfig(), 1);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.TrySetResult();

        (await pending).IsSuccessful.Should().BeTrue();
        await FluentActions.Awaiting(() =>
            HttpRetryHelper.ExecuteQBitOnceAsync(client, new RestRequest("/write", Method.Post), child.Token))
            .Should().ThrowAsync<MutationNotDispatchedException>();
        handler.Calls.Should().Be(1);
    }

    private sealed class AwaitingHandler(TaskCompletionSource admitted, TaskCompletionSource release) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            admitted.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Ok.") };
        }
    }

    [Theory]
    [InlineData(false, 403, false)]
    [InlineData(true, 404, false)]
    [InlineData(false, 403, true)]
    [InlineData(true, 403, true)]
    [InlineData(false, 404, true)]
    [InlineData(true, 404, true)]
    [InlineData(false, 500, false)]
    [InlineData(true, 504, false)]
    [InlineData(false, 500, true)]
    [InlineData(true, 504, true)]
    public async Task PreparedRunningMutationPreservesDefiniteNativeRefusalAfterResponseCancellation(bool run, int status, bool cancelAfterResponse)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(safety.Token);
        var route = run ? "/api/v2/torrents/start" : "/api/v2/torrents/stop";
        var events = new Events
        {
            OnEmit = e =>
            {
                // The native response is already parsed, but WorkerHistory has not yet classified it.
                if (cancelAfterResponse && e.MessageTemplate.Text.StartsWith("HTTP attempt {Attempt} completed")
                    && e.Properties["HttpOperation"].ToString().Contains(route, StringComparison.Ordinal)) caller.Cancel();
            }
        };
        using var log = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(events).CreateLogger();
        var previous = Log.Logger;
        Log.Logger = log;
        try
        {
            // API-key auth does not take the cookie refresh branch, which already retains explicit 403 evidence.
            using var client = new Torrentarr.Infrastructure.ApiClients.QBittorrent.QBittorrentClient("127.0.0.1", port,
                "", "", apiKey: "fixture");
            var prepare = client.PrepareRunningMutationAsync(["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"], run, caller.Token);
            var version = await listener.GetContextAsync().WaitAsync(safety.Token);
            version.Request.Url!.AbsolutePath.Should().Be("/api/v2/app/version");
            var body = System.Text.Encoding.UTF8.GetBytes("v5.3.0");
            version.Response.ContentLength64 = body.Length;
            await version.Response.OutputStream.WriteAsync(body, safety.Token);
            version.Response.Close();
            var dispatch = await prepare.WaitAsync(safety.Token);
            using var observation = Torrentarr.Core.Services.FailureObservation.Begin();
            var pending = dispatch();
            var request = await listener.GetContextAsync().WaitAsync(safety.Token);
            request.Request.Url!.AbsolutePath.Should().Be(route);
            request.Request.HttpMethod.Should().Be("POST");
            request.Response.StatusCode = status;
            request.Response.ContentLength64 = 0;
            request.Response.Close();
            if (cancelAfterResponse && status >= 500)
            {
                await FluentActions.Awaiting(() => pending.WaitAsync(safety.Token)).Should().ThrowAsync<OperationCanceledException>();
                observation.Failure.Should().BeNull();
            }
            else
            {
                (await pending.WaitAsync(safety.Token)).Should().BeFalse();
                observation.Failure.Should().NotBeNull();
                observation.Failure!.HttpStatus.Should().Be(status);
                Torrentarr.Infrastructure.Services.TorrentStateCommands.IsDefinitiveRejection(observation.Failure)
                    .Should().Be(status < 500);
            }
            caller.IsCancellationRequested.Should().Be(cancelAfterResponse);
            events.Items.Count(e => e.MessageTemplate.Text.StartsWith("HTTP attempt {Attempt} completed")
                && e.Properties["HttpOperation"].ToString().Contains(route, StringComparison.Ordinal)).Should().Be(1);
        }
        finally { Log.Logger = previous; }
    }

    [Fact]
    public async Task SingleAttemptMutationsAndCancellation_NeverAcquireRetriesFromLogging()
    {
        var events = new Events();
        using var log = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(events).CreateLogger();
        var previous = Log.Logger;
        Log.Logger = log;
        try
        {
            using var handler = new Handler();
            using var client = new RestClient(new RestClientOptions("http://example.test") { ConfigureMessageHandler = _ => handler });
            (await HttpRetryHelper.ExecuteQBitOnceAsync(client, new RestRequest("/once", Method.Post), default)).IsSuccessful.Should().BeFalse();
            handler.Calls["/once"].Should().Be(1);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await FluentActions.Awaiting(() => HttpRetryHelper.ExecuteArrAsync(client, new RestRequest("/cancel"), cancelled.Token))
                .Should().ThrowAsync<OperationCanceledException>();
            events.Items.Should().NotContain(e => e.MessageTemplate.Text.StartsWith("HTTP retry scheduled"));
            events.Items.Should().Contain(e => e.RenderMessage().Contains("cancelled=True"));
        }
        finally { Log.Logger = previous; }
    }
}

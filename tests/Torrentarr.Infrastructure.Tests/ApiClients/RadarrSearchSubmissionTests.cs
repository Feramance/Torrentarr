using System.Text;
using FluentAssertions;
using Newtonsoft.Json;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class RadarrSearchSubmissionTests
{
    [Theory]
    [InlineData("matched", true)]
    [InlineData("ordinary manual", false)]
    [InlineData("different movie", false)]
    [InlineData("duplicate receipt", false)]
    [InlineData("missing inventory", false)]
    public async Task UncertainReplyDoesNotResubmitAndReconcilesOnlyAnExactCommand(string scenario, bool observed)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            var post = await listener.GetContextAsync().WaitAsync(safety.Token);
            post.Request.HttpMethod.Should().Be("POST");
            post.Request.Url!.AbsolutePath.Should().Be("/api/v3/command");
            string? receipt = post.Request.Headers["UserAgent"];
            receipt.Should().StartWith("Torrentarr/");
            post.Response.StatusCode = 503;
            post.Response.Close();

            var read = await listener.GetContextAsync().WaitAsync(safety.Token);
            read.Request.HttpMethod.Should().Be("GET");
            read.Request.Url!.AbsolutePath.Should().Be("/api/v3/command");
            var matched = new
            {
                id = 12,
                name = "MoviesSearch",
                clientUserAgent = scenario == "ordinary manual" ? "browser" : receipt,
                body = new { movieIds = new[] { scenario == "different movie" ? 9 : 8 } }
            };
            var ordinary = new { id = 11, name = "MoviesSearch", clientUserAgent = "browser", body = new { movieIds = new[] { 8 } } };
            var report = scenario switch
            {
                "missing inventory" => "null",
                "duplicate receipt" => JsonConvert.SerializeObject(new[] { matched, matched }),
                _ => JsonConvert.SerializeObject(new[] { ordinary, matched })
            };
            var bytes = Encoding.UTF8.GetBytes(report);
            read.Response.ContentLength64 = bytes.Length;
            await read.Response.OutputStream.WriteAsync(bytes, safety.Token);
            read.Response.Close();
        });
        var client = new RadarrClient($"http://127.0.0.1:{port}", "fixture");
        var search = () => client.SearchMovieAsync(8, safety.Token);
        if (observed) (await search()).Should().BeTrue();
        else await search.Should().ThrowAsync<RadarrSearchSubmissionUnknownException>();
        await server;
    }

    [Theory]
    [InlineData("{\"id\":{}}", 0)]
    [InlineData("{\"id\":[]}", 0)]
    [InlineData("{\"id\":922337203685477580812345}", 0)]
    [InlineData("{\"id\":23}", 23)]
    [InlineData("{\"id\":\"23\"}", 23)]
    public async Task SuccessfulResponseRetainsAcceptanceRegardlessOfCommandId(string payload, int expectedId)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var client = new RadarrClient($"http://127.0.0.1:{port}", "fixture");
        int? acceptedId = null;
        var search = client.SearchMovieAsync(8, RadarrClient.NewSearchReceipt(), reconcileOnly: false,
            (id, _) => { acceptedId = id; return Task.CompletedTask; }, safety.Token);
        var post = await listener.GetContextAsync().WaitAsync(safety.Token);
        var bytes = Encoding.UTF8.GetBytes(payload);
        post.Response.ContentLength64 = bytes.Length;
        await post.Response.OutputStream.WriteAsync(bytes, safety.Token);
        post.Response.Close();
        (await search).Should().BeTrue();
        acceptedId.Should().Be(expectedId);
    }

    [Theory]
    [InlineData(201, true)]
    [InlineData(400, false)]
    public async Task DefiniteReplyDoesNotNeedReconciliation(int status, bool accepted)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var client = new RadarrClient($"http://127.0.0.1:{port}", "fixture");
        var search = client.SearchMovieAsync(8, safety.Token);
        var post = await listener.GetContextAsync().WaitAsync(safety.Token);
        post.Response.StatusCode = status;
        post.Response.Close();
        (await search).Should().Be(accepted);
    }
}

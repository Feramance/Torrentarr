using FluentAssertions;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class ArrMutationDispatchTests
{
    [Theory]
    [InlineData("rss")]
    [InlineData("refresh")]
    [InlineData("rescan")]
    public async Task PeriodicAndManualCommandsDoNotReplayAfterAmbiguousReply(string operation)
    {
        // The origin accepts and completes the first command, but its proxy loses the reply.
        // Another POST would create another command, not prove what happened to the first.
        var accepted = 0;
        await using var origin = new ArrRedirectTests.RedirectFixture(context =>
        {
            context.Request.HttpMethod.Should().Be("POST");
            context.Request.Url!.AbsolutePath.Should().Be("/api/v3/command");
            return ++accepted == 1 ? (503, "") : (201, "{\"id\":2}");
        });
        using var observation = FailureObservation.Begin();
        var client = new RadarrClient(origin.BaseUrl, "fixture");
        var acknowledged = operation switch
        {
            "rss" => await client.RssSyncAsync() != null,
            "refresh" => await client.RefreshMonitoredDownloadsAsync() != null,
            _ => await client.RescanAsync()
        };

        accepted.Should().Be(1);
        acknowledged.Should().BeFalse();
        observation.Failure!.HttpStatus.Should().Be(503);
    }

    [Fact]
    public async Task ReadOnlyInventoryStillRetriesTransientFailure()
    {
        var requests = 0;
        await using var origin = new ArrRedirectTests.RedirectFixture(context =>
        {
            context.Request.HttpMethod.Should().Be("GET");
            return ++requests == 1 ? (503, "") : (200, "[]");
        });
        var result = await new RadarrClient(origin.BaseUrl, "fixture").GetMoviesAsync();

        result.Should().BeEmpty();
        requests.Should().Be(2);
    }
}

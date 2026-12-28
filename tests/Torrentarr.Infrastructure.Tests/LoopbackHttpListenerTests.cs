using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Torrentarr.Infrastructure.Tests;

public sealed class LoopbackHttpListenerTests
{
    [Fact]
    public async Task BusyCandidateRetriesAndServesOnAnotherPort()
    {
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        var occupied = ((IPEndPoint)busy.LocalEndpoint).Port;
        using var listener = LoopbackHttpListener.Start(out var port, firstCandidate: occupied);
        Assert.NotEqual(occupied, port);
        Assert.True(busy.Server.IsBound);
        using var http = new HttpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = http.GetAsync($"http://127.0.0.1:{port}/", deadline.Token);
        var context = await listener.GetContextAsync().WaitAsync(deadline.Token);
        context.Response.StatusCode = 204;
        context.Response.Close();
        using var result = await response;
        Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
    }
}

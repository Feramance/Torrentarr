using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Torrentarr.Host.Tests.Api;

internal static class BackgroundOperationAssertions
{
    internal static async Task RenameCompletedAsync(HttpClient client, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var location = response.Headers.Location;
        Assert.NotNull(location);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var job = await client.GetFromJsonAsync<JsonElement>(location, timeout.Token);
            var state = job.GetProperty("state").GetString();
            if (state is "queued" or "running")
            {
                await Task.Delay(50, timeout.Token);
                continue;
            }
            Assert.True(state == "completed", job.ToString());
            return;
        }
    }
}

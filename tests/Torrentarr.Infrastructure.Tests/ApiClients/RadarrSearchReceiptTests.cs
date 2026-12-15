using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class RadarrSearchReceiptTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("radarr-search-");

    private TorrentarrDbContext OpenDatabase() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseSqlite($"Data Source={Path.Combine(_scratch.FullName, "state.db")};Pooling=False").Options);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingInventoryThenRestartReconcilesWithoutAnotherPostAndClearsOnlyItsClaim(bool replaceClaim)
    {
        await using (var setup = OpenDatabase())
            await setup.Database.EnsureCreatedAsync();
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var config = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}", Type = "radarr" };
        async Task ReplyAsync(string method, int status, Func<HttpListenerRequest, string> payload)
        {
            var context = await listener.GetContextAsync().WaitAsync(safety.Token);
            context.Request.HttpMethod.Should().Be(method);
            var bytes = Encoding.UTF8.GetBytes(payload(context.Request));
            context.Response.StatusCode = status;
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, safety.Token);
            context.Response.Close();
        }

        string? receipt = null;
        var server = Task.Run(async () =>
        {
            await ReplyAsync("POST", 503, request =>
            {
                receipt = request.Headers["UserAgent"];
                receipt.Should().StartWith("Torrentarr/");
                return "{}";
            });
            await ReplyAsync("GET", 200, _ => "null");
            await ReplyAsync("GET", 200, _ => "[]");
            // A sibling instance has its own search policy and does not inherit the held receipt.
            await ReplyAsync("POST", 400, request =>
            {
                request.Headers["UserAgent"].Should().NotBe(receipt);
                return "{}";
            });
            await ReplyAsync("GET", 200, _ => JsonConvert.SerializeObject(new[]
            {
                new { id = 12, name = "MoviesSearch", clientUserAgent = receipt, body = new { movieIds = new[] { 8 } } }
            }));
        });

        await using (var original = OpenDatabase())
        {
            var client = new RadarrClient(config.URI, "fixture");
            await FluentActions.Awaiting(() => RadarrSearchReceipt.SubmitAsync(original, "first", config, client, 8, safety.Token))
                .Should().ThrowAsync<RadarrSearchSubmissionUnknownException>();
            var row = await original.MaintenanceState.SingleAsync(safety.Token);
            JObject.Parse(row.Data)["Marker"]!.Value<string>().Should().Be(receipt);
        }

        await using var restarted = OpenDatabase();
        var replacementClient = new RadarrClient(config.URI, "fixture");
        var hold = await FluentActions.Awaiting(() => RadarrSearchReceipt.SubmitAsync(restarted, "first", config, replacementClient, 8, safety.Token))
            .Should().ThrowAsync<RadarrSearchSubmissionUnknownException>();
        hold.Which.PreviouslyHeld.Should().BeTrue();
        hold.Which.Message.Should().Contain("Verify Radarr command history");
        (await RadarrSearchReceipt.SubmitAsync(restarted, "sibling", config, replacementClient, 8, safety.Token)).Should().BeFalse();
        Func<Task>? finish = null;
        var acceptedId = 0;
        using (ArrActivityTracking.Begin(restarted, NullLogger.Instance, "first", config, "search",
            receipt: (id, _) => acceptedId = id, searchCompletion: action => finish = action))
        {
            (await RadarrSearchReceipt.SubmitAsync(restarted, "first", config, replacementClient, 8, safety.Token)).Should().BeTrue();
        }
        acceptedId.Should().Be(12);
        await server;

        // Accepted command evidence survives even when no further command inventory is available.
        await using var anotherRestart = OpenDatabase();
        var reopened = await anotherRestart.MaintenanceState.SingleAsync(safety.Token);
        JObject.Parse(reopened.Data)["AcceptedId"]!.Value<int>().Should().Be(12);
        (await RadarrSearchReceipt.SubmitAsync(anotherRestart, "first", config, replacementClient, 8, safety.Token)).Should().BeTrue();

        string? newer = null;
        if (replaceClaim)
        {
            newer = JsonConvert.SerializeObject(new { Marker = RadarrClient.NewSearchReceipt() });
            await anotherRestart.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE torrentarr_maintenance_state SET Data={newer} WHERE Key={reopened.Key}", safety.Token);
        }
        await finish!();
        (await restarted.MaintenanceState.AsNoTracking().Select(row => row.Data).SingleOrDefaultAsync(safety.Token))
            .Should().Be(newer);
    }

    [Fact]
    public async Task VerifiedConfigurationRefusalBeforePostReleasesOnlyItsClaim()
    {
        await using var db = OpenDatabase();
        await db.Database.EnsureCreatedAsync();
        using var listener = LoopbackHttpListener.Start(out var port);
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var configPath = Path.Combine(_scratch.FullName, "config.toml");
        File.WriteAllText(Path.Combine(_scratch.FullName, "active-config.json"), """{"Revision":2}""");
        var runtime = new TorrentarrConfig();
        runtime.BindPublicationPath(configPath);
        var config = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}", Type = "radarr" };
        var client = new RadarrClient(config.URI, "fixture");
        using (runtime.BeginOperation())
            await FluentActions.Awaiting(() => RadarrSearchReceipt.SubmitAsync(db, "first", config, client, 8, safety.Token))
                .Should().ThrowAsync<MutationNotDispatchedException>();
        (await db.MaintenanceState.CountAsync(safety.Token)).Should().Be(0);
    }

    public void Dispose() => _scratch.Delete(true);
}

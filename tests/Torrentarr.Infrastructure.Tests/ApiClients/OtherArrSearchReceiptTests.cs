using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class OtherArrSearchReceiptTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("other-arr-search-");

    private TorrentarrDbContext OpenDatabase() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseSqlite($"Data Source={Path.Combine(_scratch.FullName, "state.db")};Pooling=False").Options);

    [Theory]
    [InlineData(400, """[{"propertyName":"MovieIds","errorMessage":"Invalid movie"}]""", true)]
    [InlineData(422, """[{"propertyName":"SeasonNumber"},{"propertyName":"SeriesId"}]""", true)]
    [InlineData(400, """[{"propertyName":"baseUrl"}]""", false)]
    [InlineData(400, "<html>gateway bad request</html>", false)]
    [InlineData(401, """[{"propertyName":"MovieIds"}]""", false)]
    [InlineData(503, """[{"propertyName":"MovieIds"}]""", false)]
    public void OnlyStructuredMediaValidationProvesCandidateRejection(int status, string body, bool rejected) =>
        Assert.Equal(rejected, ArrClientResponse.IsCandidateRejection(new RestSharp.RestResponse
        {
            StatusCode = (System.Net.HttpStatusCode)status,
            Content = body
        }));

    [Theory]
    [InlineData("AlbumSearch")]
    [InlineData("AuthorSearch")]
    [InlineData("BookSearch")]
    public async Task GatewayLosesAcceptance_OnePostAndDurableHoldAfterRestart(string command)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var config = new ArrInstanceConfig { URI = $"http://127.0.0.1:{port}/" };
        var lidarr = new LidarrClient(config.URI, "fixture");
        var readarr = new ReadarrClient(config.URI, "fixture");
        var writes = 0;
        var relay = Task.Run(async () =>
        {
            while (!deadline.IsCancellationRequested)
            {
                var ctx = await listener.GetContextAsync().WaitAsync(deadline.Token);
                Interlocked.Increment(ref writes);
                Assert.Equal("POST", ctx.Request.HttpMethod);
                Assert.Equal("/api/v1/command", ctx.Request.Url!.AbsolutePath);
                using var reader = new StreamReader(ctx.Request.InputStream);
                Assert.Contains(command, await reader.ReadToEndAsync(deadline.Token));
                // Accepted behind a gateway, which gives the caller no command acknowledgement.
                ctx.Response.StatusCode = 503;
                ctx.Response.Close();
            }
        });
        try
        {
            await using (var first = OpenDatabase())
            {
                await first.Database.EnsureCreatedAsync(deadline.Token);
                var held = await Assert.ThrowsAsync<OtherArrSearchHeldException>(() => Submit(first));
                Assert.False(held.PreviouslyHeld);
                Assert.NotEqual(Guid.Empty, held.Id);
                Assert.Equal(held.Id, Assert.Single(await OtherArrSearchReceipt.ListOfflineAsync(first)).Id);
            }
            await using var reopened = OpenDatabase();
            var again = await Assert.ThrowsAsync<OtherArrSearchHeldException>(() => Submit(reopened));
            Assert.True(again.PreviouslyHeld);
            Assert.Equal(1, Volatile.Read(ref writes));
            Assert.True(await OtherArrSearchReceipt.ReleaseOfflineAsync(reopened, again.Id));
            Assert.Empty(await OtherArrSearchReceipt.ListOfflineAsync(reopened));
            Assert.Equal(1, Volatile.Read(ref writes));
        }
        finally
        {
            deadline.Cancel();
            try { await relay; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }

        Task<bool> Submit(TorrentarrDbContext db) => OtherArrSearchReceipt.SubmitAsync(db, "library", config, command, 8,
            () => command switch
            {
                "AlbumSearch" => lidarr.SubmitAlbumSearchAsync([8], deadline.Token),
                "AuthorSearch" => readarr.SubmitAuthorSearchAsync(8, deadline.Token),
                _ => readarr.SubmitBookSearchAsync([8], deadline.Token)
            }, deadline.Token);
    }

    public void Dispose() => _scratch.Delete(true);
}

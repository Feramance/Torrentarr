using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TorrentRecordRemovalIdentityTests
{
    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("readded", false)]
    [InlineData("repointed", false)]
    [InlineData("ignored", false)]
    [InlineData("missing", false)]
    [InlineData("after-claim", false)]
    [InlineData("protection-changed", false)]
    [InlineData("lost-reply", false)]
    [InlineData("registration-recovered", false)]
    public async Task StandaloneRecordRemovalRequiresFreshTargetIdentity(string change, bool allowed)
    {
        var config = new TorrentarrConfig(); config.TorrentClients["client"] = new() { Host = "fixture" };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        TorrentInfo Target() => new()
        {
            ClientInstanceId = "client",
            Hash = "record",
            AddedOn = 1,
            EndpointBinding = "endpoint",
            Tags = "",
            Category = "standalone",
            SavePath = "/downloads",
            ContentPath = "/downloads/fixture",
            State = "uploading",
            Progress = 1,
            AmountLeft = 0,
            CompletionOn = 1,
            Ratio = 2,
            SeedingTime = 60,
            IsPrivate = false,
            SuperSeeding = false
        };
        var expected = Target();
        var current = Target();
        if (change == "readded") current.AddedOn++;
        if (change == "repointed") current.EndpointBinding = "other";
        if (change == "ignored") current.Tags = TorrentTags.Ignored;
        var reads = 0;
        client.Setup(c => c.GetTorrentAsync(expected.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (change == "after-claim" && ++reads >= 3)
            {
                var replacement = Target();
                replacement.AddedOn++;
                return replacement;
            }
            return change == "missing" ? null : current;
        });
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentRemovalIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(change == "protection-changed" ? new RemovalDecision([new("hnr", "Not cleared", "Wait")])
                : new RemovalDecision([]) { RegistrationLossRetirement = change == "registration-recovered" });
        client.Setup(c => c.GetTorrentTrackersAsync(expected.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        async Task<bool> Remove() => await TorrentStateCommands.DeleteRecordAsync(db, client.Object, config, expected,
            TorrentStateCommands.Delete, TorrentRemovalIntent.SeedingLimit, seeding.Object, default, registry.Object);
        if (change == "lost-reply")
        {
            client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("Response lost after dispatch"));
            Func<Task> lost = async () => { await Remove(); };
            await lost.Should().ThrowAsync<HttpRequestException>();
            (await Remove()).Should().BeFalse("the uncertain command cannot be replayed");
        }
        else (await Remove()).Should().Be(allowed);
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
            allowed || change == "lost-reply" ? Times.Once() : Times.Never());
        if (change is "after-claim" or "protection-changed" or "lost-reply" or "registration-recovered")
        {
            var receipt = await db.MaintenanceState.AsNoTracking().SingleAsync();
            ((string?)Newtonsoft.Json.Linq.JObject.Parse(receipt.Data)["Stage"])
                .Should().Be(change == "lost-reply" ? "uncertain" : "not-dispatched");
        }
    }
}

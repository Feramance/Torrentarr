using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class SeedingMutationTargetTests
{
    [Theory]
    [InlineData("add", "same")]
    [InlineData("add", "readded")]
    [InlineData("super", "same")]
    [InlineData("super", "ignored")]
    [InlineData("tracker-tag", "same")]
    [InlineData("tracker-tag", "binding")]
    [InlineData("remove", "same")]
    [InlineData("remove", "readded")]
    [InlineData("download", "same")]
    [InlineData("download", "registry")]
    [InlineData("upload", "same")]
    [InlineData("upload", "category")]
    [InlineData("allowed-tag", "same")]
    [InlineData("allowed-tag", "ignored")]
    [InlineData("tagless", "same")]
    [InlineData("tagless", "db-replaced")]
    public async Task MutationsRequireFreshIdentityAfterEvidenceRead(string operation, string change)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.Settings.Tagless = operation == "tagless";
        var rule = new TrackerConfig
        {
            Uri = "https://tracker.example/announce",
            AddTrackerIfMissing = operation == "add",
            RemoveIfExists = operation == "remove",
            SuperSeedMode = operation == "super" ? true : null,
            AddTags = operation == "tracker-tag" ? ["custom"] : []
        };
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            Trackers = [rule],
            CategorySeeding = new()
            {
                DownloadRateLimitPerTorrent = operation == "download" ? 1 : -1,
                UploadRateLimitPerTorrent = operation == "upload" ? 1 : -1
            }
        };
        if (operation is "allowed-tag" or "tagless")
            config.Settings.TrackerRules = [new() { TrackerUrl = rule.Uri }];
        TorrentInfo Item() => new()
        {
            ClientInstanceId = "client",
            Hash = "fixture",
            AddedOn = 1,
            Category = "movies",
            Tags = "",
            EndpointBinding = new string('A', 64),
            IsPrivate = false,
            Progress = 1,
            AmountLeft = 0,
            State = "uploading"
        };
        var original = Item();
        var fresh = Item();
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var registry = new Mock<ITorrentClientRegistry>();
        ITorrentClient registered = client.Object;
        registry.Setup(r => r.GetClient("client")).Returns(() => registered);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([original]);
        client.Setup(c => c.GetTorrentAsync("fixture", It.IsAny<CancellationToken>())).ReturnsAsync(() => fresh);
        client.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([TorrentTags.AllowedSeeding]);
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.AddTrackersAsync("fixture", It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.RemoveTrackersAsync("fixture", It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.SetSuperSeedingAsync("fixture", true, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.SetDownloadLimitAsync("fixture", 1024, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.SetUploadLimitAsync("fixture", 1024, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var library = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = "fixture", QbitInstance = "client" };
        TorrentLibraryIdentity.Bind(library, original, config);
        db.TorrentLibrary.Add(library);
        await db.SaveChangesAsync();

        int reads = 0;
        client.Setup(c => c.GetTorrentTrackersAsync("fixture", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                // Removal reads again after checking the initial target; other actions use the first tracker read.
                if (++reads == (operation == "remove" ? 2 : 1))
                {
                    fresh = Item();
                    if (change == "readded") fresh.AddedOn = 2;
                    if (change == "ignored") fresh.Tags = TorrentInfo.ManualIgnoreTag;
                    if (change == "binding") fresh.EndpointBinding = "replacement";
                    if (change == "registry") registered = Mock.Of<ITorrentClient>();
                    if (change == "category") fresh.Category = "other";
                    if (change == "db-replaced")
                        await db.TorrentLibrary.ExecuteUpdateAsync(s => s.SetProperty(x => x.TorrentAddedOn, 2L));
                }
                return operation == "add" ? [] : [new TorrentTracker { Url = rule.Uri, Status = 2 }];
            });
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        if (operation is "download" or "upload") await service.ApplySeedingLimitsAsync(original);
        else if (operation is "allowed-tag" or "tagless") await service.UpdateSeedingTagsAsync("movies");
        else await service.ApplyTrackerActionsForTorrentAsync(original);

        var expected = change == "same" ? Times.Once() : Times.Never();
        switch (operation)
        {
            case "add": client.Verify(c => c.AddTrackersAsync("fixture", It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), expected); break;
            case "super": client.Verify(c => c.SetSuperSeedingAsync("fixture", true, It.IsAny<CancellationToken>()), expected); break;
            case "tracker-tag": client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(t => t.Contains("custom")), It.IsAny<CancellationToken>()), expected); break;
            case "remove": client.Verify(c => c.RemoveTrackersAsync("fixture", It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), expected); break;
            case "download": client.Verify(c => c.SetDownloadLimitAsync("fixture", 1024, It.IsAny<CancellationToken>()), expected); break;
            case "upload": client.Verify(c => c.SetUploadLimitAsync("fixture", 1024, It.IsAny<CancellationToken>()), expected); break;
            case "allowed-tag": client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(t => t.Contains(TorrentTags.AllowedSeeding)), It.IsAny<CancellationToken>()), expected); break;
            case "tagless": Assert.Equal(change == "same", (await db.TorrentLibrary.AsNoTracking().SingleAsync()).AllowedSeeding); break;
        }
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SeedingRouteScopeTests
{
    [Theory]
    [InlineData("unowned-client", false)]
    [InlineData("disabled-client", false)]
    [InlineData("unconfigured-client", false)]
    [InlineData("owner-removed", false)]
    [InlineData("same-owner", true)]
    [InlineData("descendant-disabled", false)]
    [InlineData("descendant-enabled", true)]
    [InlineData("descendant-explicit-owner", false)]
    [InlineData("case-distinct-config", false)]
    [InlineData("case-distinct-full", false)]
    [InlineData("case-distinct-filter", false)]
    [InlineData("global-arr", true)]
    public async Task SeedingPassesActOnlyOnActualClientCategoryOwner(string scenario, bool secondOwned)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.Settings.Tagless = false;
        TorrentClientInstanceConfig Settings() => new()
        {
            Host = "fixture",
            ManagedCategories = ["movies"],
            CategorySeeding = new()
            {
                RemoveTorrent = 1,
                MaxUploadRatio = 1,
                StalledDelay = 0,
                IgnoreTorrentsYoungerThan = 0,
                DownloadRateLimitPerTorrent = 1,
                UploadRateLimitPerTorrent = 1,
                Protection = new() { Enabled = false }
            },
            Trackers = [new() { Uri = "https://tracker.example/announce", AddTags = ["tracker-tag"] }]
        };
        config.TorrentClients["one"] = Settings(); config.TorrentClients["two"] = Settings();
        var secondCategory = scenario.StartsWith("descendant", StringComparison.Ordinal) ? "movies/child"
            : scenario.StartsWith("case-distinct", StringComparison.Ordinal) ? "Movies" : "movies";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        TorrentInfo Item(string id, char hash, string category) => new()
        {
            ClientInstanceId = id,
            Hash = new string(hash, 40),
            Category = category,
            AddedOn = now - 86400,
            CompletionOn = now - 3600,
            LastActivity = now - 600,
            EndpointBinding = new string(char.ToUpperInvariant(hash), 64),
            Name = "Fixture",
            SavePath = "/downloads",
            ContentPath = $"/downloads/{hash}",
            Progress = 1,
            Ratio = 2,
            SeedingTime = 3600,
            Size = 4,
            TotalSize = 4,
            Downloaded = 4,
            Uploaded = 8,
            AmountLeft = 0,
            UploadSpeed = 0,
            DownloadSpeed = 0,
            State = "uploading",
            IsPrivate = false,
            Tags = ""
        };
        var one = Item("one", 'a', "movies"); var two = Item("two", 'b', secondCategory);
        if (scenario == "global-arr")
        {
            config.ArrInstances["Radarr"] = new() { Category = "movies", Type = "radarr" };
            config.TorrentClients["one"].ManagedCategories = [];
            config.TorrentClients["two"].ManagedCategories = [];
        }
        if (scenario is "descendant-enabled" or "descendant-explicit-owner" or "case-distinct-full")
            config.TorrentClients["two"].MatchSubcategories = true;
        if (scenario == "descendant-explicit-owner") config.TorrentClients["two"].ManagedCategories.Add("movies/child");
        if (scenario == "case-distinct-config") config.TorrentClients["two"].ManagedCategories = ["Movies"];
        foreach (var torrent in new[] { one, two })
        {
            var row = new TorrentLibrary { Hash = torrent.Hash, QbitInstance = torrent.ClientInstanceId, Imported = true };
            TorrentLibraryIdentity.Bind(row, torrent, config);
            db.TorrentLibrary.Add(row);
        }
        await db.SaveChangesAsync();
        if (scenario is "unowned-client" or "owner-removed") config.TorrentClients["two"].ManagedCategories = ["other"];
        if (scenario == "disabled-client") config.TorrentClients["two"].Disabled = true;
        if (scenario == "unconfigured-client") config.TorrentClients.Remove("two");
        // Stock newer qBit category filters may include descendants. The case-filter fixture is malformed native scope.
        Mock<ITorrentClient> Client(TorrentInfo torrent, bool malformed)
        {
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity(torrent.ClientInstanceId, "fixture"));
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string? category, string? _, CancellationToken _) => string.IsNullOrEmpty(category) || malformed
                    || torrent.Category == category || scenario != "descendant-enabled" && torrent.Category.StartsWith(category + "/", StringComparison.Ordinal) ? [torrent] : []);
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            client.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            client.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
            client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            client.Setup(c => c.SetDownloadLimitAsync(torrent.Hash, It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            client.Setup(c => c.SetUploadLimitAsync(torrent.Hash, It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            return client;
        }
        var first = Client(one, false); var second = Client(two, scenario == "case-distinct-filter");
        var clients = new Dictionary<string, ITorrentClient> { ["one"] = first.Object, ["two"] = second.Object };
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(clients);
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns((string id) => clients.GetValueOrDefault(id));
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        if (scenario == "case-distinct-filter") await Assert.ThrowsAsync<AggregateException>(() => service.UpdateSeedingTagsAsync("movies"));
        else await service.UpdateSeedingTagsAsync("movies");
        first.Verify(c => c.AddTagsAsync(It.Is<List<string>>(h => h.Contains(one.Hash)), It.Is<List<string>>(tags => tags.Contains(TorrentTags.AllowedSeeding)), It.IsAny<CancellationToken>()), Times.Once());
        first.Verify(c => c.AddTagsAsync(It.Is<List<string>>(h => h.Contains(one.Hash)), It.Is<List<string>>(tags => tags.Contains("tracker-tag")), It.IsAny<CancellationToken>()), Times.Once());
        second.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), secondOwned ? Times.Exactly(2) : Times.Never());
        second.Verify(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), secondOwned ? Times.AtLeastOnce() : Times.Never());
        second.Verify(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), secondOwned ? Times.Once() : Times.Never());
        if (scenario != "global-arr")
        {
            var removal = await service.RemoveCompletedTorrentsAsync("movies");
            Assert.Equal(scenario == "case-distinct-filter" ? 1 : 0, removal.Errors.Count);
            Assert.Equal(secondOwned ? 2 : 1, removal.TorrentsChecked);
            Assert.Equal(secondOwned ? 2 : 1, removal.TorrentsRemoved);
            first.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once());
            second.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), secondOwned ? Times.Once() : Times.Never());
        }
        if (scenario is "unowned-client" or "disabled-client" or "unconfigured-client" or "owner-removed" or "case-distinct-config")
            second.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never());
        if (scenario is "unowned-client" or "disabled-client" or "unconfigured-client" or "owner-removed" or "case-distinct-full")
        {
            await service.ApplySeedingLimitsAsync(two);
            await service.ApplyTrackerActionsForTorrentAsync(two);
            second.Verify(c => c.SetDownloadLimitAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never());
            second.Verify(c => c.SetUploadLimitAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never());
            second.Verify(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        if (scenario is "case-distinct-config" or "descendant-explicit-owner")
        {
            await service.UpdateSeedingTagsAsync(secondCategory);
            second.Verify(c => c.AddTagsAsync(It.Is<List<string>>(h => h.Contains(two.Hash)), It.Is<List<string>>(tags => tags.Contains(TorrentTags.AllowedSeeding)), It.IsAny<CancellationToken>()), Times.Once());
            // Its explicit owner gets a separate scan, not an earlier parent or case-alias scan.
            first.Verify(c => c.AddTagsAsync(It.Is<List<string>>(h => h.Contains(one.Hash)), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
    }
}

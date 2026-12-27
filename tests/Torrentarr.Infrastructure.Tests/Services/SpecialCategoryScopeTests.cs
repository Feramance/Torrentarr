using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SpecialCategoryScopeTests
{
    [Theory]
    [InlineData("FAILED", "RECHECK", "failed", false, false)]
    [InlineData("FAILED", "RECHECK", "recheck", false, false)]
    [InlineData("", "RECHECK", "", false, false)]
    [InlineData("FAILED", "", "", false, false)]
    [InlineData("FAILED", "RECHECK", "FAILED", true, false)]
    [InlineData("FAILED", "RECHECK", "RECHECK", false, true)]
    [InlineData("FAILED /Child", "RECHECK", "FAILED/Child", false, false)]
    [InlineData("FAILED /Child", "RECHECK", "FAILED /Child", true, false)]
    [InlineData("FAILED", "RECHECK /Child", "RECHECK/Child", false, false)]
    [InlineData("FAILED", "RECHECK /Child", "RECHECK /Child", false, true)]
    public async Task DirectProcessorSpecialActionsRequireExactNativeCategory(
        string failed, string recheck, string observed, bool remove, bool check)
    {
        var config = Config();
        config.Settings.FailedCategory = failed;
        config.Settings.RecheckCategory = recheck;
        var torrent = Torrent(observed);
        var (client, registry) = Client(torrent);
        using var db = Database();
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(s => s.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(true, false, 0));
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new(), seedingService: seeding.Object, safeDeletion: deletion.Object);

        await processor.ProcessTorrentAsync(torrent.Hash);

        deletion.Verify(d => d.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()),
            remove ? Times.Once() : Times.Never());
        client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), check ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("RECHECK", "recheck", false)]
    [InlineData("", "", false)]
    [InlineData(" / ", "", false)]
    [InlineData("RECHECK", "RECHECK", true)]
    [InlineData("RECHECK /Child", "RECHECK/Child", false)]
    [InlineData("RECHECK /Child", "RECHECK /Child", true)]
    public async Task ExplicitRecoveryBoundaryRequiresExactNativeCategory(string configured, string observed, bool check)
    {
        var config = Config();
        config.Settings.RecheckCategory = configured;
        var torrent = Torrent(observed);
        var (client, registry) = Client(torrent);
        using var db = Database();
        (await MaintenanceRecovery.RequestExplicitAsync(db, config, registry.Object, client.Object, torrent, default)).Should().Be(check);
        client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), check ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("RECHECK", "recheck", true)]
    [InlineData("RECHECK", "RECHECK", false)]
    [InlineData("RECHECK", null, false)]
    [InlineData("", "RECHECK", false)]
    [InlineData("   ", "RECHECK", false)]
    public async Task ExplicitRecoveryReceiptRequiresKnownCategoryExit(string configured, string? observed, bool clears)
    {
        var config = Config();
        config.Settings.RecheckCategory = "RECHECK";
        var original = Torrent("RECHECK");
        var (client, registry) = Client(original);
        using var db = Database();
        (await MaintenanceRecovery.RequestExplicitAsync(db, config, registry.Object, client.Object, original, default)).Should().BeTrue();
        var key = MaintenancePersistence.Key("one", original.Hash, "recovery:ExplicitRecheck");
        var receipt = await db.MaintenanceState.AsNoTracking().Where(r => r.Key == key).Select(r => r.Data).SingleAsync();
        MaintenanceRecovery.ObserveExplicitExits(db, "one", [Torrent(observed)], configured, DateTimeOffset.UtcNow, client.Object);
        var actual = await db.MaintenanceState.AsNoTracking().Where(r => r.Key == key).Select(r => r.Data).SingleOrDefaultAsync();
        if (clears) actual.Should().BeNull();
        else if (configured == "RECHECK" && observed == "RECHECK")
        {
            actual.Should().NotBeNull();
            var state = MaintenanceRecovery.Read(db, original, "ExplicitRecheck");
            state.Attempts.Should().Be(1);
            state.Stage.Should().Be("requested");
        }
        else actual.Should().Be(receipt);
    }

    [Fact]
    public async Task ProcessorUsesCurrentSpecialTargetInsteadOfConstructorSnapshot()
    {
        var config = Config();
        config.Settings.FailedCategory = "old";
        using var db = Database();
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>());
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new());
        config.Settings.FailedCategory = "new";
        await processor.ProcessTorrentsAsync("new");
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("old"))
            .Should().ThrowAsync<TorrentProcessingUnavailableException>();
    }

    private static TorrentarrConfig Config()
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.Settings.IgnoreTorrentsYoungerThan = 0;
        config.TorrentClients["one"] = new() { Host = "fixture", CategorySeeding = new() { RemoveTorrent = -1 } };
        return config;
    }

    private static TorrentInfo Torrent(string? category)
    {
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            Name = "fixture",
            ClientInstanceId = "one",
            AddedOn = 1,
            State = "uploading",
            Tags = "",
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            Downloaded = 4,
            Size = 4,
            TotalSize = 4,
            Ratio = 2,
            SeedingTime = 3600,
            CompletionOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
            LastActivity = 1,
            IsPrivate = false,
            SavePath = "/downloads",
            ContentPath = "/downloads/fixture"
        };
        if (category != null) torrent.Category = category;
        return torrent;
    }

    private static (Mock<ITorrentClient> Client, Mock<ITorrentClientRegistry> Registry) Client(TorrentInfo torrent)
    {
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        return (client, registry);
    }

    private static TorrentarrDbContext Database()
    {
        var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        return db;
    }
}

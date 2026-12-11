using Microsoft.EntityFrameworkCore;
using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class TorrentTagMigrationTests
{
    private static readonly string Hash = new('a', 40);
    private static readonly string OtherHash = new('b', 40);
    private const string Ignore = "QBITRR-ignored";
    private const string Custom = "qBitrr-Custom";
    private const string Unused = "qbitrr-unused";
    private const string Destination = "torrentarr-custom";

    [Fact]
    public async Task MigrationCopiesAllConfirmedTagsBeforeDeletingAndCanBeRepeated()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out var inventory, out var torrents, out var calls);
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant()),
            new TagOwnership { Owned = true, AddedOn = 123 });
        var result = await Run(client, db);

        Assert.Null(result.Error);
        Assert.Equal(3, result.TagsMigrated);
        Assert.Equal(1, result.TorrentsUpdated);
        Assert.Equal(["create", "add", "add", "delete"], calls);
        Assert.Equal(["favorite", Destination, TorrentTags.Ignored, "torrentarr-unused"], inventory);
        Assert.True(torrents[Hash].SetEquals(["favorite", TorrentTags.Ignored, Destination]));
        Assert.True(torrents[OtherHash].SetEquals([Destination]));
        Assert.True(MaintenancePersistence.Read<TagOwnership>(db,
            MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant())).Owned);
        Assert.False(MaintenancePersistence.Read<TagOwnership>(db,
            MaintenancePersistence.Key("client", OtherHash, "tag:" + Destination.ToUpperInvariant())).Owned);

        Assert.Equal(new TagMigrationResult("client", 0, 0), await Run(client, db));
        Assert.Equal(4, calls.Count);
    }

    [Fact]
    public async Task RetryAfterUnconfirmedDeletionReusesVerifiedAssignments()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out var inventory, out _, out var calls);
        client.SetupSequence(c => c.DeleteTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false).ReturnsAsync(() =>
            {
                inventory.RemoveAll(TorrentTags.IsLegacy);
                return true;
            });

        Assert.NotNull((await Run(client, db)).Error);
        Assert.Contains(Ignore, inventory);
        Assert.Null((await Run(client, db)).Error);
        Assert.Equal(["create", "add", "add"], calls);
    }

    [Fact]
    public async Task ChangedTargetAfterCopyPreventsLegacyDeletion()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out var inventory, out _, out var calls);
        var destinationKey = MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant());
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant()),
            new TagOwnership { Owned = true, AddedOn = 123 });
        void ConfirmTarget()
        {
            if (calls.Count(call => call == "add") == 2)
                throw new BackgroundOperationException("Client settings changed.");
        }

        await Assert.ThrowsAsync<BackgroundOperationException>(() => TorrentTagMigration.ApplyAsync("client",
            client.Object, new HashSet<string> { Ignore, Custom, Unused }, db, default, ConfirmTarget));
        Assert.Contains(Ignore, inventory);
        Assert.DoesNotContain("delete", calls);
        Assert.False(MaintenancePersistence.Read<TagOwnership>(db, destinationKey).Owned);
        Assert.Null((await Run(client, db)).Error);
        Assert.True(MaintenancePersistence.Read<TagOwnership>(db, destinationKey).Owned);
        Assert.Equal(["create", "add", "add", "delete"], calls);
    }

    [Theory]
    [InlineData("unconfirmed")]
    [InlineData("create-rejected")]
    [InlineData("add-rejected")]
    [InlineData("not-assigned")]
    [InlineData("read-failed")]
    public async Task MigrationKeepsLegacyTagsWhenCopyCannotBeVerified(string failure)
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out var inventory, out _, out var calls);
        if (failure == "unconfirmed") inventory.Add("qBitrr-new");
        if (failure == "create-rejected")
            client.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        if (failure is "add-rejected" or "not-assigned")
            client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(failure == "not-assigned");
        if (failure == "read-failed")
        {
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Unavailable"));
            await Assert.ThrowsAsync<IOException>(() => Run(client, db));
        }
        else Assert.NotNull((await Run(client, db)).Error);

        Assert.Contains(Ignore, inventory);
        Assert.DoesNotContain("delete", calls);
    }

    [Theory]
    [InlineData("qbitrr-ignored", "TORRENTARR-allowed_stalled")]
    [InlineData("torrentarr-ignored", "qBitrr-allowed_stalled")]
    public void ProtectionAndMarkerRemovalRecognizeBothFormats(string ignore, string marker)
    {
        var torrent = new TorrentInfo { Tags = $"favorite, {ignore}, {marker}" };
        Assert.True(torrent.IsAutomationExcluded());
        Assert.True(TorrentTags.Has(torrent.Tags, TorrentTags.AllowedStalled));
        if (marker != TorrentTags.AllowedStalled)
            Assert.Contains(marker, TorrentTags.ForRemoval(torrent.Tags, TorrentTags.AllowedStalled));
        Assert.Equal("qBitrr-favorite", TorrentTags.MatchAny("Torrentarr-favorite", ["qBitrr-favorite"]));
    }

    private static Task<TagMigrationResult> Run(Mock<ITorrentClient> client, TorrentarrDbContext db) =>
        TorrentTagMigration.ApplyAsync("client", client.Object, new HashSet<string> { Ignore, Custom, Unused }, db, default);

    private static TorrentarrDbContext CreateDatabase() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Mock<ITorrentClient> CreateClient(out List<string> inventory,
        out Dictionary<string, HashSet<string>> torrents, out List<string> calls)
    {
        var tags = inventory = [Ignore, Custom, Unused, "favorite", Destination];
        var assignments = torrents = new()
        {
            [Hash] = ["favorite", Ignore, Custom],
            [OtherHash] = [Custom, Destination],
        };
        var actions = calls = [];
        var client = new Mock<ITorrentClient>(MockBehavior.Strict);
        client.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => tags.ToList());
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(() => assignments
            .Select(pair => new TorrentInfo { Hash = pair.Key, Tags = string.Join(", ", pair.Value), AddedOn = 123 }).ToList());
        client.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> names, CancellationToken _) =>
            {
                actions.Add("create");
                tags.AddRange(names);
                return true;
            });
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> hashes, List<string> names, CancellationToken _) =>
            {
                actions.Add("add");
                foreach (var hash in hashes) assignments[hash].UnionWith(names);
                return true;
            });
        client.Setup(c => c.DeleteTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> names, CancellationToken _) =>
            {
                actions.Add("delete");
                foreach (var tag in names)
                {
                    Assert.All(assignments.Values.Where(set => set.Contains(tag)), set =>
                        Assert.Contains(set, current => !TorrentTags.IsLegacy(current) && TorrentTags.Equivalent(tag, current)));
                    tags.Remove(tag);
                    foreach (var set in assignments.Values) set.Remove(tag);
                }
                return true;
            });
        return client;
    }
}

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
    public async Task MigrationCopiesVerifiedAssignmentsWithoutDeletingGlobalAliases()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out var inventory, out var torrents, out var calls);
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant()),
            new TagOwnership { Owned = true, AddedOn = 123 });
        var result = await Run(client, db);

        Assert.Null(result.Error);
        Assert.Equal(2, result.TagsMigrated);
        Assert.Equal(1, result.TorrentsUpdated);
        Assert.Equal(["create", "add", "remove", "add", "remove", "remove"], calls);
        Assert.Contains(Ignore, inventory);
        Assert.Contains(Custom, inventory);
        Assert.Contains(Unused, inventory);
        Assert.Contains(TorrentTags.Ignored, inventory);
        Assert.True(torrents[Hash].SetEquals(["favorite", TorrentTags.Ignored, Destination]));
        Assert.True(torrents[OtherHash].SetEquals([Destination]));
        Assert.True(MaintenancePersistence.Read<TagOwnership>(db,
            MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant())).Owned);
        Assert.False(MaintenancePersistence.Read<TagOwnership>(db,
            MaintenancePersistence.Key("client", OtherHash, "tag:" + Destination.ToUpperInvariant())).Owned);

        Assert.Equal(new TagMigrationResult("client", 0, 0), await Run(client, db));
        Assert.Equal(6, calls.Count);
    }

    [Fact]
    public async Task MigrationDoesNotClaimPreexistingCanonicalTag()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out _);
        assignments[Hash].Add(Destination); // Explicitly assigned by the user.
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant()),
            new TagOwnership { Owned = true, AddedOn = 123 });
        Assert.Null((await Run(client, db)).Error);
        Assert.Contains(Destination, assignments[Hash]);
        Assert.DoesNotContain(Custom, assignments[Hash]);
        Assert.False(MaintenancePersistence.Read<TagOwnership>(db,
            MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant())).Owned);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("previous-endpoint", false)]
    [InlineData("current-endpoint", true)]
    public async Task MigrationTransfersOnlyExactEndpointOwnership(string? previousEndpoint, bool expected)
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out _);
        var previousKey = MaintenancePersistence.Key("client", Hash, "tag:" + Custom.ToUpperInvariant());
        MaintenancePersistence.Write(db, previousKey,
            new TagOwnership { Owned = true, AddedOn = 123, EndpointBinding = previousEndpoint, Tag = Custom });
        var result = await TorrentTagMigration.ApplyAsync("client", client.Object,
            new HashSet<string> { Ignore, Custom, Unused }, db, default, endpointBinding: "current-endpoint");

        Assert.Null(result.Error);
        Assert.Contains(Destination, assignments[Hash]);
        Assert.Equal(expected, MaintenancePersistence.Read<TagOwnership>(db,
            MaintenancePersistence.Key("client", Hash, "tag:" + Destination.ToUpperInvariant())).Owned);
        Assert.Equal(!expected, MaintenancePersistence.Read<TagOwnership>(db, previousKey).Owned);
    }

    [Fact]
    public async Task MigrationKeepsLegacyAssignmentWhenTorrentReaddedAfterCopy()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out var calls);
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => new TorrentInfo
            {
                Hash = hash,
                Tags = string.Join(", ", assignments[hash]),
                AddedOn = hash == Hash && calls.Contains("add") ? 124 : 123
            });
        var result = await Run(client, db);
        Assert.NotNull(result.Error);
        Assert.Contains(Ignore, assignments[Hash]);
        Assert.Contains(Custom, assignments[Hash]);
    }

    [Fact]
    public async Task RetryAfterUnconfirmedRemovalReusesVerifiedAssignments()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out var calls);
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        Assert.NotNull((await Run(client, db)).Error);
        Assert.Contains(Ignore, assignments[Hash]);
        Assert.Contains(TorrentTags.Ignored, assignments[Hash]);
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> hashes, List<string> names, CancellationToken _) =>
            {
                foreach (var hash in hashes) assignments[hash].ExceptWith(names);
                return true;
            });
        Assert.Null((await Run(client, db)).Error);
        Assert.Equal(2, calls.Count(call => call == "add"));
    }

    [Fact]
    public async Task ChangedTargetAfterCopyPreventsLegacyRemoval()
    {
        await using var db = CreateDatabase();
        var client = CreateClient(out _, out var assignments, out var calls);
        void ConfirmTarget()
        {
            if (calls.Contains("add"))
                throw new BackgroundOperationException("Client settings changed.");
        }

        await Assert.ThrowsAsync<BackgroundOperationException>(() => TorrentTagMigration.ApplyAsync("client",
            client.Object, new HashSet<string> { Ignore, Custom, Unused }, db, default, ConfirmTarget));
        Assert.Contains(Ignore, assignments[Hash]);
        Assert.DoesNotContain("remove", calls);
        Assert.Null((await Run(client, db)).Error);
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
        var client = CreateClient(out var inventory, out var assignments, out var calls);
        if (failure == "unconfirmed") assignments[Hash].Add("qBitrr-new");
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
        Assert.Contains(Ignore, assignments[Hash]);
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
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => assignments.TryGetValue(hash, out var value)
                ? new TorrentInfo { Hash = hash, Tags = string.Join(", ", value), AddedOn = 123 } : null);
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> hashes, List<string> names, CancellationToken _) =>
            {
                actions.Add("remove");
                foreach (var hash in hashes)
                    foreach (var tag in names)
                    {
                        Assert.Contains(assignments[hash], current => !TorrentTags.IsLegacy(current) && TorrentTags.Equivalent(tag, current));
                        assignments[hash].Remove(tag);
                    }
                return true;
            });
        return client;
    }
}

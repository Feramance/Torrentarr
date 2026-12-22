using Microsoft.EntityFrameworkCore;
using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class TagAssignmentConcurrencyTests
{
    [Theory]
    [InlineData("dispatching", false, false)]
    [InlineData("dispatching", true, false)]
    [InlineData("uncertain", false, true)]
    public async Task AgedTagCommandWaitsForOriginalDispatchEvenWhenTargetIsObserved(string stage, bool targetObserved, bool mayRetry)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync("one", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentInfo { Hash = "one", Tags = targetObserved ? "torrentarr-custom" : "" });
        var scope = TagAssignmentCommands.Scope("endpoint");
        var first = await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "one",
            "torrentarr-custom", "add", default);
        Assert.NotNull(first);
        MaintenancePersistence.Write(db, first.Key, first.Receipt with
        {
            Stage = stage,
            RecordedAt = DateTime.UtcNow.AddMinutes(-2).Ticks
        });

        var retry = await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "one",
            "torrentarr-custom", "add", default);
        Assert.Equal(mayRetry, retry != null);
    }

    [Theory]
    [InlineData("add", null, "torrentarr-custom", "remove")]
    [InlineData("remove", null, "", "add")]
    [InlineData("migrate", "qBitrr-custom", "torrentarr-custom", "remove")]
    public async Task ExitedTagOwnerReleasesOnlyItsReceiptsAfterFreshObservation(string kind, string? legacy, string observedTags, string nextKind)
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-tag-owner-");
        try
        {
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync();
            await db.Database.EnsureCreatedAsync();
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentAsync("exited", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TorrentInfo { Hash = "exited", Tags = observedTags });
            var scope = TagAssignmentCommands.Scope("endpoint");
            var exitedOwner = Guid.NewGuid().ToString("N");
            var liveOwner = Guid.NewGuid().ToString("N");
            using var liveLease = TorrentCommandProcessOwner.OpenLease(directory.FullName, liveOwner);
            using (TorrentCommandProcessOwner.OpenLease(directory.FullName, exitedOwner)) { }
            var unpublishedOwner = Guid.NewGuid().ToString("N");
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(liveLease.Name)!, unpublishedOwner), []);
            var exited = await Record("exited", exitedOwner);
            var active = await Record("active", liveOwner);
            var ownerless = await Record("ownerless", null);
            var unpublished = await Record("unpublished", unpublishedOwner);
            var before = DateTime.UtcNow.Ticks;

            Assert.Equal(1, await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(db, directory.FullName));
            var recovered = Read(exited);
            Assert.Equal("uncertain", recovered.Stage);
            Assert.True(recovered.RecordedAt >= before);
            Assert.Equal("dispatching", Read(active).Stage);
            Assert.Equal("dispatching", Read(ownerless).Stage);
            Assert.Equal("dispatching", Read(unpublished).Stage);
            Assert.Null(await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "exited", "torrentarr-custom", nextKind, default));
            client.Verify(c => c.GetTorrentAsync("exited", It.IsAny<CancellationToken>()), Times.Never);
            // A stale original result cannot replace the recovery barrier.
            await TagAssignmentCommands.RecordOutcomeAsync(db, exited, "confirmed");
            Assert.Equal("uncertain", Read(exited).Stage);
            MaintenancePersistence.Write(db, exited.Key, recovered with { RecordedAt = DateTime.UtcNow.AddMinutes(-2).Ticks });
            Assert.NotNull(await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "exited", "torrentarr-custom", nextKind, default));
            client.Verify(c => c.GetTorrentAsync("exited", It.IsAny<CancellationToken>()), Times.Once);
            Assert.Null(await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "active", "torrentarr-custom", nextKind, default));
            Assert.Null(await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "ownerless", "torrentarr-custom", nextKind, default));
            Assert.Null(await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "unpublished", "torrentarr-custom", nextKind, default));

            async Task<TagAssignmentCommands.Dispatch> Record(string hash, string? owner)
            {
                var command = await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, hash, "torrentarr-custom", kind, default, legacy);
                Assert.NotNull(command);
                var receipt = command.Receipt with { Owner = owner, RecordedAt = DateTime.UtcNow.AddMinutes(-2).Ticks };
                MaintenancePersistence.Write(db, command.Key, receipt);
                return command with { Receipt = receipt };
            }
            TagAssignmentCommands.Receipt Read(TagAssignmentCommands.Dispatch command) =>
                Newtonsoft.Json.JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(db.MaintenanceState.AsNoTracking().Single(r => r.Key == command.Key).Data)!;
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task DefinitiveTagRejectionDoesNotStrandAssignment()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var client = new Mock<ITorrentClient>();
        client.SetupSequence(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false).ReturnsAsync(true);
        var scope = TagAssignmentCommands.Scope("endpoint");

        Assert.False(await TagAssignmentCommands.ApplyAsync(db, scope, client.Object, ["one"], ["torrentarr-custom"], true, default));
        Assert.True(await TagAssignmentCommands.ApplyAsync(db, scope, client.Object, ["one"], ["torrentarr-custom"], true, default));
    }

    [Fact]
    public async Task OnlyTheConflictingAssignmentIsDeferredAcrossContexts()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tag-commands-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite("Data Source=" + Path.Combine(directory, "test.db") + ";Pooling=False").Options;
            await using var first = new TorrentarrDbContext(options);
            await using var second = new TorrentarrDbContext(options);
            await first.Database.EnsureCreatedAsync();
            var client = new Mock<ITorrentClient>();
            var scope = TagAssignmentCommands.Scope("endpoint");
            var migration = await TagAssignmentCommands.TryDispatchAsync(first, scope, client.Object, "one",
                "torrentarr-custom", "migrate", default, "qBitrr-custom");
            Assert.NotNull(migration);
            Assert.Null(await TagAssignmentCommands.TryDispatchAsync(second, scope, client.Object, "one", "qBitrr-custom", "remove", default));
            Assert.NotNull(await TagAssignmentCommands.TryDispatchAsync(second, scope, client.Object, "two", "torrentarr-custom", "remove", default));
            Assert.NotNull(await TagAssignmentCommands.TryDispatchAsync(second, scope, client.Object, "one", "torrentarr-other", "add", default));
            await TagAssignmentCommands.RecordOutcomeAsync(first, migration!, "confirmed");
            Assert.NotNull(await TagAssignmentCommands.TryDispatchAsync(second, scope, client.Object, "one", "torrentarr-custom", "remove", default));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}

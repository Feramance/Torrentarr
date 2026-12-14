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

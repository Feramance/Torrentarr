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
    [Fact]
    public async Task OnlyTheConflictingAssignmentIsDeferredAcrossContexts()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tag-commands-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite("Data Source=" + Path.Combine(directory, "test.db")).Options;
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
            await TagAssignmentCommands.ConfirmAsync(first, migration!, default);
            Assert.NotNull(await TagAssignmentCommands.TryDispatchAsync(second, scope, client.Object, "one", "torrentarr-custom", "remove", default));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}

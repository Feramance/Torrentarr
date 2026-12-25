using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TorrentCommandProcessOwnerTests
{
    [Fact]
    public async Task RecoveryRequiresAReleasedPublishedLeaseAndDoesNotReplayDeletion()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-owner-");
        try
        {
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync();
            await db.Database.EnsureCreatedAsync();
            var exitedOwner = Guid.NewGuid().ToString("N");
            var liveOwner = Guid.NewGuid().ToString("N");
            using var liveLease = TorrentCommandProcessOwner.OpenLease(directory.FullName, liveOwner);
            using (TorrentCommandProcessOwner.OpenLease(directory.FullName, exitedOwner)) { }
            var unpublishedOwner = Guid.NewGuid().ToString("N");
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(liveLease.Name)!, unpublishedOwner), []);
            var resume = Record("resume", TorrentStateCommands.RoutineResume, exitedOwner);
            var remove = Record("remove", TorrentStateCommands.Delete, exitedOwner);
            var live = Record("live", TorrentStateCommands.RoutineResume, liveOwner);
            var legacy = Record("legacy", TorrentStateCommands.RoutineResume, Guid.NewGuid().ToString("N"));
            var unpublished = Record("unpublished", TorrentStateCommands.RoutineResume, unpublishedOwner);

            var beforeRecovery = DateTime.UtcNow.Ticks;
            (await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(db, directory.FullName)).Should().Be(2);

            TorrentStateCommands.PendingCommand(db, live)?.Stage.Should().Be("dispatching");
            TorrentStateCommands.PendingCommand(db, legacy)?.Stage.Should().Be("dispatching");
            TorrentStateCommands.PendingCommand(db, unpublished)?.Stage.Should().Be("dispatching");
            TorrentStateCommands.PendingCommand(db, resume)?.Stage.Should().Be("uncertain");
            TorrentStateCommands.Reconcile(db, resume, beforeRecovery);
            TorrentStateCommands.PendingCommand(db, resume).Should().NotBeNull();
            TorrentStateCommands.Reconcile(db, resume, DateTime.UtcNow.Ticks + 1);
            TorrentStateCommands.PendingCommand(db, resume).Should().BeNull();
            TorrentStateCommands.TryDispatch(db, remove, TorrentStateCommands.Delete).Should().BeNull();

            liveLease.Dispose();
            (await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(db, directory.FullName)).Should().Be(1);
            TorrentStateCommands.PendingCommand(db, live)?.Stage.Should().Be("uncertain");
            (await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(db, directory.FullName)).Should().Be(0);

            TorrentInfo Record(string hash, string kind, string owner)
            {
                var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = hash, AddedOn = 1, State = "downloading" };
                MaintenancePersistence.Write(db, MaintenancePersistence.Key("one", hash, "state-command"),
                    new TorrentStateCommands.Receipt(Guid.NewGuid().ToString("N"), kind, 1, "dispatching", null,
                        DateTime.UtcNow.AddMinutes(-1).Ticks, "movies", "/downloads", "/downloads/movie", owner));
                return torrent;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

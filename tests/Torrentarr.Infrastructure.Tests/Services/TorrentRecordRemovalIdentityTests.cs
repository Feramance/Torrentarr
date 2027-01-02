using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using RestSharp;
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
    [Fact]
    public async Task CompletedRemovalPreflightRetainsBusyTimerAndRetriesFresh()
    {
        var path = Directory.CreateTempSubdirectory("torrentarr-completed-removal-busy-");
        try
        {
            var connectionString = $"Data Source={Path.Combine(path.FullName, "test.db")};Pooling=False";
            var writerOptions = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options;
            await using var writer = new TorrentarrDbContext(writerOptions);
            Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? held = null;
            var trackerReads = 0;
            var lockAtPreflight = true;
            var lockTimer = new TimerWriteInterruption(() =>
            {
                if (lockAtPreflight && trackerReads >= 3 && held == null)
                    held = writer.Database.BeginTransaction();
            });
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite(connectionString).AddInterceptors(lockTimer).Options;
            await using var db = new TorrentarrDbContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            db.Database.SetCommandTimeout(1);
            ((Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection()).DefaultTimeout = 1;
            var config = new TorrentarrConfig { Settings = { Tagless = true } };
            const string id = "client", category = "standalone";
            config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = [category] };
            config.TorrentClients[id].CategorySeeding.RemoveTorrent = 3;
            config.TorrentClients[id].CategorySeeding.MaxUploadRatio = 1;
            config.TorrentClients[id].CategorySeeding.MaxSeedingTime = 3600;
            config.TorrentClients[id].Trackers = [new() { Uri = "https://tracker.example/announce", Priority = 1 }];
            var clock = new FixtureClock { Now = DateTimeOffset.UtcNow };
            var now = clock.Now.ToUnixTimeSeconds();
            var torrent = new TorrentInfo
            {
                ClientInstanceId = id,
                Hash = "record",
                AddedOn = now - 10000,
                EndpointBinding = new string('A', 64),
                Tags = "",
                Category = category,
                SavePath = "/downloads",
                ContentPath = "/downloads/fixture",
                State = "stalledUP",
                Progress = 1,
                AmountLeft = 0,
                CompletionOn = now - 600,
                Ratio = 2,
                UploadSpeed = 0,
                Uploaded = 0,
                LastActivity = now - 10,
                SeedingTime = 60,
                IsPrivate = false,
                SuperSeeding = false
            };
            var row = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = torrent.Hash, QbitInstance = id, Imported = true, AllowedSeeding = true };
            TorrentLibraryIdentity.Bind(row, torrent, config);
            db.TorrentLibrary.Add(row); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                // Initial limit and HnR observations completed; lock only the final complete-current-torrent decision.
                if (lockAtPreflight)
                {
                    if (++trackerReads == 2) clock.Now = clock.Now.AddSeconds(1);
                }
                return new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 2 } };
            });
            client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient(id)).Returns(client.Object);
            registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [id] = client.Object });
            var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object,
                new StalledUploadTracker(clock), clock);
            try
            {
                var incomplete = await service.RemoveCompletedTorrentsAsync(category);
                held.Should().NotBeNull("only the final preflight was interrupted");
                incomplete.BusyClients.Should().Equal(new[] { id }, $"observed errors: {string.Join("; ", incomplete.Errors)}");
                incomplete.Errors.Should().BeEmpty();
                client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            }
            finally
            {
                if (held != null) { await held.RollbackAsync(); await held.DisposeAsync(); }
            }
            lockAtPreflight = false;
            var recovered = await service.RemoveCompletedTorrentsAsync(category);
            recovered.BusyClients.Should().BeEmpty();
            recovered.Errors.Should().BeEmpty();
            recovered.TorrentsRemoved.Should().Be(1);
            client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally { path.Delete(recursive: true); }
    }

    private sealed class TimerWriteInterruption(Action beforeTimerWrite) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> NonQueryExecuting(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result)
        {
            if (command.CommandText.Contains("INSERT INTO torrentarr_timers", StringComparison.Ordinal))
                beforeTimerWrite();
            return result;
        }
    }

    private sealed class FixtureClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("readded", false)]
    [InlineData("repointed", false)]
    [InlineData("ignored", false)]
    [InlineData("missing", false)]
    [InlineData("after-claim", false)]
    [InlineData("protection-changed", false)]
    [InlineData("lost-reply", false)]
    [InlineData("refused", false)]
    [InlineData("registration-recovered", false)]
    [InlineData("registration-lost", true)]
    [InlineData("timer-busy", false)]
    [InlineData("predispatch-error", false)]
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
            UploadSpeed = 0,
            NumSeeds = 0,
            NumLeechs = 0,
            Uploaded = 0,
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
        var predispatchError = new IOException("Synthetic actual verification failure");
        var evaluation = seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentRemovalIntent>(), It.IsAny<CancellationToken>()));
        if (change == "predispatch-error") evaluation.ThrowsAsync(predispatchError);
        else evaluation.ReturnsAsync(change == "protection-changed" ? new RemovalDecision([new("hnr", "Not cleared", "Wait")])
            : change == "timer-busy" ? new RemovalDecision([new("database.timer-contention", "Busy", "Retry")])
            : new RemovalDecision([]) { RegistrationLossRetirement = change is "registration-recovered" or "registration-lost" });
        client.Setup(c => c.GetTorrentTrackersAsync(expected.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = change == "registration-lost" ? 5 : 2,
                Msg = change == "registration-lost" ? "Torrent not found." : "" }]);
        using var services = new ServiceCollection().BuildServiceProvider();
        using var history = WorkerHistory.Begin(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, "fixture", "torrent", new());
        string? removalDetails = null;
        client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .Returns((List<string> hashes, bool deleteFiles, CancellationToken _) =>
            {
                removalDetails = WorkerHistory.DescribeRequest(new RestRequest("/api/v2/torrents/delete", Method.Post)
                    .AddParameter("hashes", string.Join("|", hashes)).AddParameter("deleteFiles", deleteFiles), "client")?.Details;
                return Task.FromResult(true);
            });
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
        else if (change == "refused")
        {
            client.SetupSequence(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(false).ReturnsAsync(true);
            await FluentActions.Awaiting(async () => { await Remove(); }).Should().ThrowAsync<IOException>();
            var refused = await db.MaintenanceState.AsNoTracking().SingleAsync();
            ((string?)JObject.Parse(refused.Data)["Stage"]).Should().Be("rejected");
            (await Remove()).Should().BeTrue("the next fresh authorization may retry a definite rejection");
        }
        else if (change == "timer-busy")
        {
            var deferred = (await FluentActions.Awaiting(async () => { await Remove(); }).Should().ThrowAsync<TorrentProcessingDeferredException>()).Which;
            deferred.ClientIds.Should().Equal("client");
            deferred.RetiredClientIds.Should().BeEmpty();
        }
        else if (change == "predispatch-error")
            (await FluentActions.Awaiting(async () => { await Remove(); }).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(predispatchError);
        else (await Remove()).Should().Be(allowed);
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
            change == "refused" ? Times.Exactly(2) : allowed || change == "lost-reply" ? Times.Once() : Times.Never());
        if (allowed)
        {
            var details = JObject.Parse(removalDetails!);
            ((string?)details["intent"]).Should().Be("SeedingLimit");
            ((string?)details["registrationLossRetirement"]).Should().Be(change == "registration-lost" ? "true" : "false");
        }
        else removalDetails.Should().BeNull();
        if (change is "after-claim" or "protection-changed" or "lost-reply" or "registration-recovered" or "timer-busy" or "predispatch-error")
        {
            var receipt = await db.MaintenanceState.AsNoTracking().SingleAsync();
            ((string?)Newtonsoft.Json.Linq.JObject.Parse(receipt.Data)["Stage"])
                .Should().Be(change == "lost-reply" ? "uncertain" : "not-dispatched");
        }
    }
}

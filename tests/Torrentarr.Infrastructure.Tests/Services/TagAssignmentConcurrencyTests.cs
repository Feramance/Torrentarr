using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class TagAssignmentConcurrencyTests
{
    [Theory]
    [InlineData("dispatching", 1, true)]
    [InlineData("uncertain", 1, true)]
    [InlineData("dispatching", 180, false)]
    [InlineData("uncertain", -30, false)]
    [InlineData("unrecognized", 1, false)]
    public async Task OnlyValidRecentAdmissionHoldsAreRoutineDeferrals(string stage, int ageSeconds, bool routine)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var client = new Mock<ITorrentClient>();
        var scope = TagAssignmentCommands.Scope("endpoint");
        var dispatch = await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "one", "torrentarr-custom", "add", default);
        Assert.NotNull(dispatch);
        var old = dispatch!.Receipt with
        {
            Stage = stage,
            RecordedAt = DateTime.UtcNow.AddSeconds(-ageSeconds).Ticks,
            Owner = Guid.NewGuid().ToString("N")
        };
        var evidence = Newtonsoft.Json.JsonConvert.SerializeObject(old);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={evidence} WHERE Key={dispatch.Key}");
        var deferred = false;
        Assert.False(await TagAssignmentCommands.ApplyAsync(db, scope, client.Object, ["one"], ["torrentarr-custom"], true,
            default, onAdmissionDeferred: () => deferred = true));
        Assert.Equal(routine, deferred);
        Assert.Equal(evidence, await db.MaintenanceState.AsNoTracking().Select(row => row.Data).SingleAsync());
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ActualTransportRejectionIsNotClassifiedAsAdmissionDeferral()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            FailureObservation.Record(FailureDiagnostics.Create("qBittorrent", "addTags", "http-rejected", 400));
            return false;
        });
        var deferred = false;
        Assert.False(await TagAssignmentCommands.ApplyAsync(db, TagAssignmentCommands.Scope("endpoint"), client.Object,
            ["one"], ["torrentarr-custom"], true, default, onAdmissionDeferred: () => deferred = true));
        Assert.False(deferred);
        Assert.Equal("rejected", Read(await db.MaintenanceState.AsNoTracking().Select(row => row.Data).SingleAsync()).Stage);
    }

    [Fact]
    public async Task BusyOutcomeWriteRetainsEveryBatchMemberUntilAnotherContextCanCommit()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-tag-outcome-");
        try
        {
            var cs = new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "state.db"), Pooling = false }.ToString();
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(cs).Options;
            await using var db = new TorrentarrDbContext(options);
            await db.Database.EnsureCreatedAsync();
            await using var review = new TorrentarrDbContext(options);
            await using var writer = new SqliteConnection(cs);
            await writer.OpenAsync();
            SqliteTransaction? hold = null;
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    hold = writer.BeginTransaction(deferred: false);
                    return true;
                });
            try
            {
                await Assert.ThrowsAsync<SqliteWriteBusyException>(() => TagAssignmentCommands.ApplyAsync(db,
                    TagAssignmentCommands.Scope("endpoint"), client.Object, ["one", "two"], ["torrentarr-custom"], true, default));
                var held = await review.MaintenanceState.AsNoTracking().ToListAsync();
                Assert.Equal(2, held.Count);
                Assert.All(held, row => Assert.Equal("dispatching", Read(row.Data).Stage));
            }
            finally
            {
                hold?.Dispose();
                await TagAssignmentCommands.FlushPendingAsync(review, default);
            }

            var completed = await review.MaintenanceState.AsNoTracking().ToListAsync();
            Assert.Equal(2, completed.Count);
            Assert.All(completed, row => Assert.Equal("confirmed", Read(row.Data).Stage));
            client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task BrokenReceiptWriteDoesNotStrandItsBatchSiblingOrBlockAnotherAssignment()
    {
        var scope = TagAssignmentCommands.Scope("endpoint");
        var key = MaintenancePersistence.Key(scope, "one", "tag-command:TORRENTARR-CUSTOM");
        var failure = new FailOutcomeWrite { OnlyKey = key };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").AddInterceptors(failure).Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        failure.Armed = true;
        try
        {
            await Assert.ThrowsAsync<IOException>(() => TagAssignmentCommands.ApplyAsync(db, scope, client.Object,
                ["one", "two"], ["torrentarr-custom"], true, default));
            Assert.Equal("dispatching", Read(await db.MaintenanceState.AsNoTracking().Where(r => r.Key == key).Select(r => r.Data).SingleAsync()).Stage);
            Assert.Equal("confirmed", Read(await db.MaintenanceState.AsNoTracking().Where(r => r.Key != key).Select(r => r.Data).SingleAsync()).Stage);
            Assert.True(await TagAssignmentCommands.ApplyAsync(db, scope, client.Object,
                ["three"], ["torrentarr-custom"], true, default));
            Assert.Equal("dispatching", Read(await db.MaintenanceState.AsNoTracking().Where(r => r.Key == key).Select(r => r.Data).SingleAsync()).Stage);
            Assert.Equal(2, await db.MaintenanceState.AsNoTracking().CountAsync(r => r.Key != key));
        }
        finally
        {
            failure.Armed = false;
            await TagAssignmentCommands.FlushPendingAsync(db, default);
        }
        Assert.All(await db.MaintenanceState.AsNoTracking().ToListAsync(), row => Assert.Equal("confirmed", Read(row.Data).Stage));
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task BrokenPendingTagOutcomeDoesNotFailAnUnrelatedCategoryOrArrActivity()
    {
        var scope = TagAssignmentCommands.Scope("unrelated-endpoint");
        var key = MaintenancePersistence.Key(scope, "affected", "tag-command:TORRENTARR-CUSTOM");
        var failure = new FailOutcomeWrite { OnlyKey = key };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").AddInterceptors(failure).Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var affected = new Mock<ITorrentClient>();
        var dispatch = await TagAssignmentCommands.TryDispatchAsync(db, scope, affected.Object,
            "affected", "torrentarr-custom", "add", default);
        Assert.NotNull(dispatch);
        failure.Armed = true;
        try
        {
            await Assert.ThrowsAsync<IOException>(() => TagAssignmentCommands.RecordOutcomeAsync(db, dispatch, "confirmed"));
            const string clientId = "healthy-client", category = "standalone";
            var config = new TorrentarrConfig { Settings = { Tagless = true } };
            config.TorrentClients[clientId] = new() { Host = "fixture", ManagedCategories = [category] };
            var item = new TorrentInfo
            {
                Hash = "healthy",
                Name = "synthetic",
                ClientInstanceId = clientId,
                Category = category,
                State = "checkingDL",
                AddedOn = 1,
                Progress = .5,
                AmountLeft = 100,
                Tags = "",
                IsPrivate = false,
                SavePath = "/fixture",
                ContentPath = "/fixture/healthy"
            };
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([item]);
            client.Setup(c => c.GetTorrentAsync(item.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(item);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [clientId] = client.Object });
            registry.Setup(r => r.GetClient(clientId)).Returns(client.Object);
            var issues = new Mock<IOperationalIssueReporter>();
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config,
                new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), issues: issues.Object);
            await processor.ProcessTorrentsAsync(category);
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"
                && r.SubjectType == "category" && r.SubjectId == category), It.IsAny<CancellationToken>()), Times.Once);

            var activityConfig = new TorrentarrConfig();
            activityConfig.ArrInstances["healthy-arr"] = new() { Type = "sonarr", URI = "http://fixture", Managed = true };
            using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
            using var collector = new ArrActivityCollector(services.GetRequiredService<IServiceScopeFactory>(),
                services, activityConfig, NullLogger<ArrActivityCollector>.Instance);
            var now = DateTimeOffset.UtcNow;
            await collector.CollectAsync(now, new Dictionary<string, ProcessStatus>
            {
                ["healthy-arr"] = new() { IsAlive = true, ConfigRevision = activityConfig.Revision, LastHeartbeat = now.UtcDateTime, QueueCount = 1 }
            }, (_, _, _) => Task.FromResult(new JArray()));
            Assert.True((await db.ArrActivitySamples.AsNoTracking().SingleAsync()).CompletionObserved);
            Assert.Equal("dispatching", Read(await db.MaintenanceState.AsNoTracking().Where(r => r.Key == key).Select(r => r.Data).SingleAsync()).Stage);
            affected.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
            affected.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            failure.Armed = false;
            await TagAssignmentCommands.FlushPendingAsync(db, default);
        }
        Assert.Equal("confirmed", Read(await db.MaintenanceState.AsNoTracking().Where(r => r.Key == key).Select(r => r.Data).SingleAsync()).Stage);
    }

    [Fact]
    public async Task LostTagAdmissionAcknowledgementRecordsOnlyTheKnownUnsentClaim()
    {
        var failure = new LostAdmissionAcknowledgement();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").AddInterceptors(failure).Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var client = new Mock<ITorrentClient>();
        failure.Armed = true;
        await Assert.ThrowsAsync<IOException>(() => TagAssignmentCommands.TryDispatchAsync(db,
            TagAssignmentCommands.Scope("endpoint"), client.Object, "one", "torrentarr-custom", "add", default));
        Assert.Equal("dispatching", Read(await db.MaintenanceState.AsNoTracking().Select(r => r.Data).SingleAsync()).Stage);

        await TagAssignmentCommands.FlushPendingAsync(db, default);
        Assert.Equal("not-dispatched", Read(await db.MaintenanceState.AsNoTracking().Select(r => r.Data).SingleAsync()).Stage);
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PendingOutcomeDoesNotCrossPrivateMemoryDatabasesOrOverwriteChangedReceipt()
    {
        var failure = new FailOutcomeWrite();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").AddInterceptors(failure).Options);
        await using var separate = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await separate.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        await separate.Database.EnsureCreatedAsync();
        var client = new Mock<ITorrentClient>();
        var dispatch = await TagAssignmentCommands.TryDispatchAsync(db, TagAssignmentCommands.Scope("endpoint"),
            client.Object, "one", "torrentarr-custom", "add", default);
        Assert.NotNull(dispatch);
        MaintenancePersistence.Write(separate, dispatch.Key, dispatch.Receipt);
        failure.Armed = true;
        await Assert.ThrowsAsync<IOException>(() => TagAssignmentCommands.RecordOutcomeAsync(db, dispatch, "confirmed"));
        // A failed outcome for one receipt does not block another logical assignment.
        Assert.NotNull(await TagAssignmentCommands.TryDispatchAsync(db, TagAssignmentCommands.Scope("endpoint"),
            client.Object, "two", "torrentarr-custom", "add", default));
        failure.Armed = false;

        await TagAssignmentCommands.FlushPendingAsync(separate, default);
        Assert.Equal(dispatch.Receipt, Read(await separate.MaintenanceState.AsNoTracking().Select(r => r.Data).SingleAsync()));
        var newer = dispatch.Receipt with { Id = Guid.NewGuid().ToString("N") };
        MaintenancePersistence.Write(db, dispatch.Key, newer);
        await TagAssignmentCommands.FlushPendingAsync(db, default);
        Assert.Equal(newer, Read(await db.MaintenanceState.AsNoTracking().Where(r => r.Key == dispatch.Key).Select(r => r.Data).SingleAsync()));
    }

    private static TagAssignmentCommands.Receipt Read(string data)
        => Newtonsoft.Json.JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(data)!;

    private sealed class LostAdmissionAcknowledgement : DbCommandInterceptor
    {
        internal bool Armed { get; set; }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && result == 1 && command.CommandText.Contains("INSERT INTO torrentarr_maintenance_state", StringComparison.OrdinalIgnoreCase))
            {
                Armed = false;
                throw new IOException("Injected lost claim acknowledgement.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailOutcomeWrite : DbCommandInterceptor
    {
        internal bool Armed { get; set; }
        internal string? OnlyKey { get; init; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("UPDATE torrentarr_maintenance_state", StringComparison.OrdinalIgnoreCase)
                && (OnlyKey == null || command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, OnlyKey))))
                throw new IOException("Injected tag outcome write failure.");
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(400, "rejected")]
    [InlineData(504, "uncertain")]
    [InlineData(null, "uncertain")]
    public async Task ManagedTagFailureRetainsNativeDiagnosisAndCorrectDurableOutcome(int? status, string stage)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); db.Database.EnsureCreated();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (status.HasValue) FailureObservation.Record(FailureDiagnostics.Create("qBittorrent", "addTags", FailureDiagnostics.HttpCause(status.Value), status));
            return false;
        });
        using var outer = FailureObservation.Begin();
        Assert.False(await TagAssignmentCommands.ApplyAsync(db, TagAssignmentCommands.Scope("endpoint"), client.Object, ["one"], ["torrentarr-custom"], true, default, () => Task.FromResult(true)));
        Assert.Equal(status, outer.Failure?.HttpStatus);
        var receipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(await db.MaintenanceState.AsNoTracking().Select(r => r.Data).SingleAsync());
        Assert.Equal(stage, receipt!.Stage);
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("torrentarr-custom")]
    public async Task RetiredWrapperAfterTagPreparationCannotDispatchAndReleasesClaim(string tag)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var raw = new Mock<ITorrentClient>();
        raw.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("one", "fixture"));
        raw.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var registered = new RegisteredTorrentClient(raw.Object, scopes: services.GetRequiredService<IServiceScopeFactory>());
        await Assert.ThrowsAsync<Torrentarr.Infrastructure.Http.RetiredTorrentClientException>(() =>
            registered.UpdateVerifiedTagAsync("shared", tag, true, () =>
            {
                registered.Dispose();
                return Task.FromResult(true);
            }, default));
        raw.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        var rows = await db.MaintenanceState.AsNoTracking().ToListAsync();
        if (tag.StartsWith("torrentarr-", StringComparison.Ordinal))
        {
            var receipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(Assert.Single(rows).Data)!;
            Assert.Equal("not-dispatched", receipt.Stage);
        }
        else Assert.Empty(rows);
    }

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
        var first = true;
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (!first) return true;
            first = false;
            FailureObservation.Record(FailureDiagnostics.Create("qBittorrent", "addTags", "http-rejected", 400));
            return false;
        });
        var scope = TagAssignmentCommands.Scope("endpoint");

        Assert.False(await TagAssignmentCommands.ApplyAsync(db, scope, client.Object, ["one"], ["torrentarr-custom"], true, default));
        Assert.True(await TagAssignmentCommands.ApplyAsync(db, scope, client.Object, ["one"], ["torrentarr-custom"], true, default));
    }

    [Fact]
    public async Task MaintenanceTagRefusalAfterAliasReadAndAdmissionRetiresUnsentReceipt()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var client = new Mock<ITorrentClient>();
        var aliasesRead = false;
        client.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            aliasesRead = true;
            return ["qBitrr-custom", "torrentarr-custom"];
        });
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var scope = TagAssignmentCommands.Scope("endpoint");

        Assert.False(await TagAssignmentCommands.ApplyAsync(db, scope, client.Object, ["one"], ["torrentarr-custom"], false, default, () =>
        {
            Assert.True(aliasesRead);
            var receipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(db.MaintenanceState.AsNoTracking().Single().Data);
            Assert.Equal("dispatching", receipt!.Stage);
            return Task.FromResult(false);
        }));
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        var retired = Newtonsoft.Json.JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(db.MaintenanceState.AsNoTracking().Single().Data);
        Assert.Equal("not-dispatched", retired!.Stage);
        Assert.True(await TagAssignmentCommands.ApplyAsync(db, scope, client.Object, ["one"], ["torrentarr-custom"], false, default, () => Task.FromResult(true)));
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CancellationAfterTagPreparationIsKnownUnsent()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        using var cts = new CancellationTokenSource();
        var client = new Mock<ITorrentClient>();
        await Assert.ThrowsAsync<Torrentarr.Infrastructure.Http.MutationNotDispatchedException>(() =>
            TagAssignmentCommands.ApplyAsync(db, TagAssignmentCommands.Scope("endpoint"), client.Object, ["one"],
                [TorrentTags.FreeSpacePaused], true, cts.Token, () =>
                {
                    cts.Cancel();
                    return Task.FromResult(true);
                }));
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        var receipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(db.MaintenanceState.AsNoTracking().Single().Data);
        Assert.Equal("not-dispatched", receipt!.Stage);
    }

    [Fact]
    public async Task RegisteredExactMarkerRollbackRevalidatesTargetAndPreservesLegacyAlias()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("fixture", "fake"));
        var marker = TorrentTags.FreeSpacePaused;
        const string legacy = "qBitrr-free_space_paused";
        var assigned = new HashSet<string>(StringComparer.Ordinal) { marker, legacy };
        var addedOn = 2L;
        client.Setup(c => c.GetTorrentAsync("one", It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            new TorrentInfo { Hash = "one", AddedOn = addedOn, Tags = string.Join(",", assigned) });
        client.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([marker, legacy]);
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> _, List<string> tags, CancellationToken _) =>
            {
                assigned.ExceptWith(tags);
                return true;
            });
        using var registered = new RegisteredTorrentClient(client.Object, scopes: services.GetRequiredService<IServiceScopeFactory>());
        async Task<bool> IsExpectedTarget() => (await registered.GetTorrentAsync("one"))?.AddedOn == 1;

        Assert.False(await registered.UpdateVerifiedTagAsync("one", marker, false, IsExpectedTarget, default, exactRemoval: true));
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(2, assigned.Count);
        addedOn = 1;
        Assert.True(await registered.UpdateVerifiedTagAsync("one", marker, false, IsExpectedTarget, default, exactRemoval: true));
        Assert.DoesNotContain(marker, assigned);
        Assert.Contains(legacy, assigned);
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(tags => tags.SequenceEqual(new[] { marker })),
            It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.GetTagsAsync(It.IsAny<CancellationToken>()), Times.Never);
        var receipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(db.MaintenanceState.AsNoTracking().Single().Data);
        Assert.Equal(marker, receipt!.ExactRemoval);

        // Normal logical cleanup still removes both spellings when explicitly requested.
        assigned.Add(marker);
        Assert.True(await registered.RemoveTagsAsync(["one"], [marker]));
        Assert.Empty(assigned);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UncertainExactRemovalUsesExactAssignmentRatherThanLogicalAlias(bool canonicalStillPresent, bool nextAdmitted)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var client = new Mock<ITorrentClient>();
        var marker = TorrentTags.FreeSpacePaused;
        var scope = TagAssignmentCommands.Scope("endpoint");
        var first = await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "one", marker, "remove", default,
            exactRemoval: marker);
        Assert.NotNull(first);
        MaintenancePersistence.Write(db, first.Key, first.Receipt with { Stage = "uncertain", RecordedAt = DateTime.UtcNow.AddMinutes(-2).Ticks });
        client.Setup(c => c.GetTorrentAsync("one", It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentInfo
        {
            Hash = "one",
            Tags = canonicalStillPresent ? marker + ",qBitrr-free_space_paused" : "qBitrr-free_space_paused"
        });
        var next = await TagAssignmentCommands.TryDispatchAsync(db, scope, client.Object, "one", marker, "add", default);
        Assert.Equal(nextAdmitted, next != null);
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

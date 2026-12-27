using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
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

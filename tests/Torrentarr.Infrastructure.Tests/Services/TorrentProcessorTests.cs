using Microsoft.Extensions.DependencyInjection;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

/// <summary>
/// Tests for TorrentProcessor that exercise the no-network fast-exit paths.
/// All public methods guard against a missing qBittorrent client at the top
/// of their implementation and return early without touching the database or
/// making any HTTP calls, so these tests require no live services.
/// </summary>
public sealed class TorrentProcessorTests : IDisposable
{
    private async Task SeedImportScanAsync(string instance, string hash, string path)
    {
        var row = await _db.TorrentLibrary.SingleAsync(item => item.QbitInstance == instance && item.Hash == hash);
        row.ImportScanPath = ImportScanIdentity.PathKey(path); row.ImportScanAtTicks = DateTimeOffset.UtcNow.UtcTicks;
        await _db.SaveChangesAsync();
    }

    private Task<Torrentarr.Infrastructure.Database.Models.TorrentLibrary> ScanRowAsync(string instance, string hash) =>
        _db.TorrentLibrary.AsNoTracking().SingleAsync(item => item.QbitInstance == instance && item.Hash == hash);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreeSpacePausedOnlyAdmitsRemovalWhenAllowedSeedingTagExists(bool hasAllowedSeeding)
    {
        const string id = "client", category = "standalone";
        var config = new TorrentarrConfig();
        config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = [category] };
        var torrent = new TorrentInfo
        {
            Hash = "synthetic",
            Name = "fixture",
            ClientInstanceId = id,
            Category = category,
            State = "downloading",
            AddedOn = 1,
            Progress = .5,
            AmountLeft = 100,
            Tags = hasAllowedSeeding ? $"{TorrentTags.FreeSpacePaused},{TorrentTags.AllowedSeeding}" : TorrentTags.FreeSpacePaused,
            IsPrivate = false,
            SavePath = "/fixture",
            ContentPath = "/fixture/file"
        };
        var raw = new Mock<QBittorrentClient>("127.0.0.1", 1, "fixture", "fixture", false, id, null);
        var native = raw.As<ITorrentClient>();
        native.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity(id, "qbittorrent"));
        native.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        native.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        native.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([TorrentTags.AllowedSeeding, TorrentTags.FreeSpacePaused]);
        native.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options =>
            options.UseSqlite($"Data Source={_dbName};Mode=Memory;Cache=Shared")).BuildServiceProvider();
        using var registered = new RegisteredTorrentClient(raw.Object, scopes: services.GetRequiredService<IServiceScopeFactory>());
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [id] = registered });
        registry.Setup(r => r.GetClient(id)).Returns(registered);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.ShouldRemoveTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object);
        var current = await registered.GetTorrentAsync(torrent.Hash);
        Assert.NotNull(current);
        var resolve = typeof(TorrentProcessor).GetMethod("ResolveLeaveAloneAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var result = await (Task<(bool LeaveAlone, int MaxEta, bool RemoveTorrent)>)resolve.Invoke(processor,
            [current, TorrentState.Downloading, null, CancellationToken.None])!;
        Assert.True(result.LeaveAlone);
        Assert.False(result.RemoveTorrent);
        Assert.Equal(hasAllowedSeeding ? 1 : 0, await _db.MaintenanceState.AsNoTracking().CountAsync(row => row.Key.Contains("|tag-command:")));
        native.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), hasAllowedSeeding ? Times.Once() : Times.Never());
        native.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RoutineTagAdmissionDeferralStopsItemWithoutReportingTransportFailure(bool pending)
    {
        const string id = "client", category = "standalone";
        var config = new TorrentarrConfig();
        config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = [category] };
        var torrent = new TorrentInfo
        {
            Hash = "synthetic",
            Name = "fixture",
            ClientInstanceId = id,
            Category = category,
            State = "downloading",
            AddedOn = 1,
            Progress = .5,
            AmountLeft = 100,
            Tags = "",
            IsPrivate = false,
            SuperSeeding = false,
            SavePath = "/fixture",
            ContentPath = "/fixture/file"
        };
        var raw = new Mock<QBittorrentClient>("127.0.0.1", 1, "fixture", "fixture", false, id, null);
        var native = raw.As<ITorrentClient>();
        native.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity(id, "qbittorrent"));
        native.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        native.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        native.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        native.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([TorrentTags.AllowedSeeding, TorrentTags.AllowedStalled, TorrentTags.FreeSpacePaused]);
        native.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            FailureObservation.Record(FailureDiagnostics.Create("qBittorrent", "addTags", "http-rejected", 400));
            return false;
        });
        using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options =>
            options.UseSqlite($"Data Source={_dbName};Mode=Memory;Cache=Shared")).BuildServiceProvider();
        using var registered = new RegisteredTorrentClient(raw.Object, scopes: services.GetRequiredService<IServiceScopeFactory>());
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [id] = registered });
        registry.Setup(r => r.GetClient(id)).Returns(registered);
        var issues = new Mock<IOperationalIssueReporter>();
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.ShouldRemoveTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<IReadOnlySet<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        if (pending)
        {
            var claim = await TagAssignmentCommands.TryDispatchAsync(_db,
                TagAssignmentCommands.Scope(raw.Object.TagLockEndpoint), raw.Object, torrent.Hash, TorrentTags.AllowedSeeding, "add", default);
            Assert.NotNull(claim);
            MaintenancePersistence.Write(_db, claim!.Key, claim.Receipt with { Stage = "uncertain" });
        }
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, issues: issues.Object);
        var error = await Record.ExceptionAsync(() => processor.ProcessTorrentsAsync(category));
        Assert.NotNull(error);
        if (pending)
        {
            var deferred = Assert.IsType<TorrentProcessingDeferredException>(error);
            deferred.ClientIds.Should().Equal(id);
            deferred.RetiredClientIds.Should().BeEmpty();
            issues.Verify(x => x.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
            native.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        else
        {
            error!.ToString().Should().Contain("Torrent client did not apply the requested tag update");
            issues.Verify(x => x.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == torrent.Hash), It.IsAny<CancellationToken>()), Times.Once);
            native.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        issues.Verify(x => x.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == torrent.Hash), It.IsAny<CancellationToken>()), Times.Never);
        native.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        native.Verify(c => c.PauseTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        native.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        native.Verify(c => c.GetTorrentFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProtectedRecycleUnknownRetainsExactProcessingIssueAndContinuesHealthySibling()
    {
        const string id = "client", category = "standalone";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = [category] };
        TorrentInfo Item(string hash) => new()
        {
            Hash = hash,
            Name = "synthetic",
            ClientInstanceId = id,
            Category = category,
            State = "checkingDL",
            AddedOn = 1,
            Progress = .5,
            AmountLeft = 100,
            Tags = "",
            IsPrivate = false,
            SavePath = "/fixture",
            ContentPath = "/fixture/" + hash
        };
        var first = Item("affected");
        var sibling = Item("sibling");
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([first, sibling]);
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => hash == first.Hash ? first : sibling);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [id] = client.Object });
        registry.Setup(r => r.GetClient(id)).Returns(client.Object);
        var admitted = TorrentStateCommands.TryDispatch(_db, first, TorrentStateCommands.ProtectedRecycle)!;
        var pending = TorrentStateCommands.TryRecordOutcome(_db, admitted, "uncertain")!;
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), issues: issues.Object);
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category)).Should().ThrowAsync<TorrentProcessingDeferredException>();
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == sibling.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && (r.SubjectId == first.Hash || r.SubjectType == "category")), It.IsAny<CancellationToken>()), Times.Never);
        MaintenancePersistence.Write(_db, pending.Key, pending.Receipt with { RecordedAt = DateTime.UtcNow.AddSeconds(-31).Ticks });
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category)).Should().ThrowAsync<AggregateException>();
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == first.Hash
            && r.Evidence!.Detail!.Contains("remains unconfirmed")), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && (r.SubjectId == first.Hash || r.SubjectType == "category")), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        first.AddedOn++;
        await processor.ProcessTorrentsAsync(category);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == first.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("same-endpoint", false)]
    [InlineData("different-endpoint", false)]
    [InlineData("removed", false)]
    [InlineData("same-endpoint", true)]
    [InlineData("different-endpoint", true)]
    [InlineData("configuration", true)]
    public async Task LibraryReadInterruptionDefersExactStaleSourceBeforeAnyMutation(string scenario, bool single)
    {
        const string category = "movies", affected = "retired", healthy = "healthy";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.ArrInstances["radarr"] = new() { Type = "radarr", Category = category };
        config.TorrentClients[affected] = new() { Host = "fixture" };
        config.TorrentClients[healthy] = new() { Host = "fixture" };
        TorrentInfo Item(string id, string hash) => new()
        {
            Hash = hash,
            Name = "synthetic",
            ClientInstanceId = id,
            Category = category,
            State = "checkingUP",
            Progress = 1,
            AmountLeft = 0,
            IsPrivate = false,
            AddedOn = 1,
            SavePath = "/fixture",
            ContentPath = "/fixture/payload"
        };
        var stale = Item(affected, "stale");
        var sibling = Item(healthy, "healthy");
        using var old = new RegisteredTorrentClient(new StubQBittorrentClient(stale));
        using var replacement = new RegisteredTorrentClient(new StubQBittorrentClient(scenario == "different-endpoint" ? 2 : 1, Item(affected, "stale")));
        using var other = new RegisteredTorrentClient(new StubQBittorrentClient(sibling));
        ITorrentClient? current = old;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(() => current == null
            ? new Dictionary<string, ITorrentClient> { [healthy] = other }
            : new Dictionary<string, ITorrentClient> { [affected] = current, [healthy] = other });
        registry.Setup(r => r.GetClient(affected)).Returns(() => current);
        registry.Setup(r => r.GetClient(healthy)).Returns(other);
        var interceptor = new LibrarySourceRace("stale", () =>
        {
            if (scenario == "configuration") config.Apply(config, config.Revision + 1);
            else { old.Dispose(); current = scenario == "removed" ? null : replacement; }
        });
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").AddInterceptors(interceptor).Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var original = new TorrentLibrary { Hash = stale.Hash, QbitInstance = affected, Imported = true, AllowedSeeding = true };
        TorrentLibraryIdentity.Bind(original, stale, config);
        db.TorrentLibrary.Add(original);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, issues: issues.Object);
        Task Scan() => single ? processor.ProcessTorrentAsync(stale.Hash) : processor.ProcessTorrentsAsync(category);
        if (scenario == "configuration")
            (await FluentActions.Awaiting(Scan).Should().ThrowAsync<ConfigurationBusyException>()).Which.Should().BeOfType<ConfigurationBusyException>();
        else
        {
            var deferred = (await FluentActions.Awaiting(Scan).Should().ThrowAsync<TorrentProcessingDeferredException>()).Which;
            deferred.RetiredClientIds.Should().Equal(affected);
        }
        interceptor.Fired.Should().BeTrue();
        seeding.Verify(s => s.ApplySeedingLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == stale.Hash), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && (r.SubjectId == stale.Hash || r.SubjectType == "category")), It.IsAny<CancellationToken>()), Times.Never);
        if (!single)
        {
            seeding.Verify(s => s.ApplySeedingLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == sibling.Hash), It.IsAny<CancellationToken>()), Times.Once);
            seeding.Verify(s => s.RemoveCompletedTorrentsAsync(category, It.Is<IReadOnlySet<string>>(ids => ids.SetEquals(new[] { healthy })), It.IsAny<CancellationToken>()), Times.Once);
        }
        var preserved = await db.TorrentLibrary.AsNoTracking().SingleAsync(t => t.Hash == stale.Hash);
        preserved.Imported.Should().BeTrue();
        preserved.AllowedSeeding.Should().BeTrue();
        preserved.ClientEndpointBinding.Should().Be(old.EndpointBinding);
    }

    private sealed class LibrarySourceRace(string hash, Action interrupt) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _reads;
        public bool Fired { get; private set; }
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("\"torrentlibrary\"", StringComparison.OrdinalIgnoreCase)
                && command.Parameters.Cast<System.Data.Common.DbParameter>().Any(p => p.Value is string value && value.Equals(hash, StringComparison.OrdinalIgnoreCase))
                && ++_reads == 2)
            {
                Fired = true;
                interrupt();
            }
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData("before", false)]
    [InlineData("during", false)]
    [InlineData("before", true)]
    [InlineData("during", true)]
    [InlineData("verified", false)]
    [InlineData("native-absent", false)]
    [InlineData("native-absent", true)]
    [InlineData("verified", true)]
    [InlineData("after-proof", false)]
    [InlineData("after-proof", true)]
    [InlineData("pure", false)]
    [InlineData("busy", false)]
    [InlineData("busy", true)]
    [InlineData("configuration", false)]
    [InlineData("configuration", true)]
    public async Task RetirementBefore404ProofPreservesRealFailureAndDefersStaleClient(string scenario, bool single)
    {
        const string category = "movies", affected = "retired", healthy = "healthy";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients[affected] = new() { Host = "fixture" };
        config.TorrentClients[healthy] = new() { Host = "fixture" };
        config.ArrInstances["Radarr"] = new() { Category = category, Type = "radarr" };
        var target = new TorrentInfo { Hash = "gone", ClientInstanceId = affected, Category = category, State = "uploading", IsPrivate = false, Progress = 1, AmountLeft = 0, AddedOn = 1 };
        var later = new TorrentInfo { Hash = "later", ClientInstanceId = affected, Category = category, State = "checkingUP", AddedOn = 2 };
        var other = new TorrentInfo { Hash = "other", ClientInstanceId = healthy, Category = category, State = "checkingUP", AddedOn = 3 };
        var raw = new Mock<ITorrentClient>();
        using var old = new RegisteredTorrentClient(raw.Object);
        var replacementRaw = new Mock<ITorrentClient>();
        using var replacement = new RegisteredTorrentClient(replacementRaw.Object);
        using var healthyClient = new RegisteredTorrentClient(new StubQBittorrentClient(other));
        ITorrentClient current = old;
        void Retire() { old.Dispose(); current = replacement; }
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(() => new Dictionary<string, ITorrentClient> { [affected] = current, [healthy] = healthyClient });
        registry.Setup(r => r.GetClient(affected)).Returns(() => current);
        registry.Setup(r => r.GetClient(healthy)).Returns(healthyClient);
        var refresh = false;
        raw.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (!refresh) return [target, later];
            if (scenario == "during") Retire();
            if (scenario == "configuration") config.Apply(config, config.Revision + 1);
            if (scenario == "busy") throw new SqliteWriteBusyException(PersistedTorrentTimers.Operation, new SqliteException("database is locked", 5));
            return scenario == "native-absent" ? [later] : [];
        });
        var original = new HttpRequestException("Synthetic missing response", null, System.Net.HttpStatusCode.NotFound);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.ApplySeedingLimitsAsync(It.Is<TorrentInfo>(t => t.Hash == target.Hash), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (scenario is "before" or "pure") Retire();
                refresh = true;
                return Task.FromException(scenario == "pure" ? new RetiredTorrentClientException() : scenario == "native-absent" ? new NativeTorrentAbsentException() : original);
            });
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        var issues = new Mock<IOperationalIssueReporter>();
        if (scenario == "after-proof")
        {
            _db.OperationalIssues.Add(new OperationalIssue
            {
                Code = "torrent.removal.SeedingLimit",
                Category = "automation",
                ClientInstance = affected,
                SubjectType = "torrent",
                SubjectId = target.Hash
            });
            await _db.SaveChangesAsync();
            issues.Setup(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.removal.SeedingLimit"), It.IsAny<CancellationToken>()))
                .Callback<OperationalIssueReport, CancellationToken>((_, _) => Retire()).Returns(Task.CompletedTask);
        }
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, issues: issues.Object);
        async Task Scan()
        {
            using var operation = config.BeginOperation();
            if (single) await processor.ProcessTorrentAsync(target.Hash);
            else await processor.ProcessTorrentsAsync(category);
        }
        if (scenario is "before" or "during" or "busy" or "configuration")
        {
            var mixed = (await FluentActions.Awaiting(Scan).Should().ThrowAsync<AggregateException>()).Which.Flatten().InnerExceptions;
            mixed.Should().Contain(original);
            var deferred = mixed.OfType<TorrentProcessingDeferredException>().Should().ContainSingle().Which;
            deferred.ClientIds.Should().Equal(affected);
            if (scenario is "busy" or "configuration") deferred.RetiredClientIds.Should().BeEmpty();
            else deferred.RetiredClientIds.Should().Equal(affected);
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == target.Hash
                && r.Evidence!.Detail!.Contains("status=404") && r.Evidence.Failure!.HttpStatus == 404), It.IsAny<CancellationToken>()), Times.Once);
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category" && r.Evidence!.Failure!.HttpStatus == 404
                && !r.Evidence.Detail!.Contains(nameof(TorrentProcessingDeferredException))), It.IsAny<CancellationToken>()), single ? Times.Never() : Times.Once());
        }
        else if (scenario is "verified" or "native-absent")
            await Scan();
        else
            (await FluentActions.Awaiting(Scan).Should().ThrowAsync<TorrentProcessingDeferredException>()).Which.ClientIds.Should().Equal(affected);

        if (scenario is not ("before" or "during" or "busy" or "configuration"))
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == target.Hash),
            It.IsAny<CancellationToken>()), scenario is "verified" or "native-absent" ? Times.Once() : Times.Never());
        if (!single && scenario == "native-absent")
        {
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == later.Hash), It.IsAny<CancellationToken>()), Times.Once());
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == other.Hash), It.IsAny<CancellationToken>()), Times.Once());
        }
        if (!single && scenario is not ("verified" or "native-absent"))
        {
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == other.Hash), It.IsAny<CancellationToken>()), scenario == "configuration" ? Times.Never() : Times.Once());
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Never);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == later.Hash), It.IsAny<CancellationToken>()), scenario == "busy" ? Times.Once() : Times.Never());
            if (scenario == "configuration") seeding.Verify(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()), Times.Never);
            else if (scenario == "busy") seeding.Verify(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<CancellationToken>()), Times.Once);
            else seeding.Verify(s => s.RemoveCompletedTorrentsAsync(category, It.Is<IReadOnlySet<string>>(ids => ids.SetEquals(new[] { healthy })), It.IsAny<CancellationToken>()), Times.Once);
        }
        replacementRaw.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("category")]
    [InlineData("single")]
    [InlineData("inventory")]
    [InlineData("single-inventory")]
    [InlineData("persistent")]
    [InlineData("missing")]
    [InlineData("generic")]
    public async Task RetiredImportClientDefersWithoutReportingOrClearingPendingWork(string scenario)
    {
        const string category = "movies", affected = "retired", healthy = "healthy";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients[affected] = new() { Host = "fixture" };
        config.TorrentClients[healthy] = new() { Host = "fixture" };
        if (scenario == "missing") config.TorrentClients["missing"] = new() { Host = "fixture" };
        config.ArrInstances["Radarr"] = new() { Category = category, Type = "radarr", Torrent = { AutoDelete = true } };
        var pending = new TorrentInfo
        {
            Hash = "pending",
            ClientInstanceId = affected,
            Category = category,
            State = "uploading",
            Progress = 1,
            AmountLeft = 0,
            IsPrivate = false,
            AddedOn = 1,
            SavePath = "/fixture",
            ContentPath = "/fixture/pending.mkv",
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1
        };
        var later = new TorrentInfo { Hash = "later", ClientInstanceId = affected, Category = category, State = "checkingUP", AddedOn = 2 };
        var other = new TorrentInfo { Hash = "other", ClientInstanceId = healthy, Category = category, State = "checkingUP", AddedOn = 3 };
        using var old = new RegisteredTorrentClient(new StubQBittorrentClient(pending, later));
        using var replacement = new RegisteredTorrentClient(new StubQBittorrentClient(pending, later));
        using var healthyClient = new RegisteredTorrentClient(new StubQBittorrentClient(other));
        pending.EndpointBinding = old.EndpointBinding;
        var row = new TorrentLibrary { Hash = pending.Hash, QbitInstance = affected, Imported = true, AutoDeletePendingAddedOn = pending.AddedOn };
        TorrentLibraryIdentity.Bind(row, pending, config);
        _db.TorrentLibrary.Add(row);
        await _db.SaveChangesAsync();

        ITorrentClient? current = old;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(() =>
        {
            var clients = new Dictionary<string, ITorrentClient>();
            if (current != null) clients[affected] = current;
            clients[healthy] = healthyClient;
            if (scenario is "inventory" or "single-inventory" && ReferenceEquals(current, old)) { old.Dispose(); current = replacement; }
            return clients;
        });
        registry.Setup(r => r.GetClient(affected)).Returns(() => current);
        registry.Setup(r => r.GetClient(healthy)).Returns(healthyClient);
        var import = new Mock<IArrImportService>();
        var retire = scenario is not ("inventory" or "single-inventory");
        import.Setup(i => i.TryRescueImportAsync(It.Is<TorrentInfo>(t => t.Hash == pending.Hash), category, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (retire)
                {
                    retire = false;
                    if (scenario == "generic") throw new MutationNotDispatchedException("Fixture failed before dispatch.");
                    old.Dispose();
                    current = scenario == "persistent" ? null : replacement;
                }
                return ImportRescueOutcome.NotApplicable;
            });
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.ShouldRemoveTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentRemovalIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([new("hnr.protected", "Fixture keeps protection", "Keep seeding")]));
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        var safeDeletion = new Mock<ISafeDeletionService>();
        var issues = new Mock<IOperationalIssueReporter>();
        TorrentProcessor Processor() => new(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), import.Object, seeding.Object, issues: issues.Object, safeDeletion: safeDeletion.Object);
        var processor = Processor();
        if (scenario == "generic")
        {
            await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category)).Should().ThrowAsync<AggregateException>();
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == pending.Hash), It.IsAny<CancellationToken>()), Times.Once);
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Once);
            return;
        }

        var single = scenario is "single" or "single-inventory";
        if (scenario == "missing")
        {
            var unavailable = (await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category))
                .Should().ThrowAsync<TorrentProcessingUnavailableException>()).Which;
            unavailable.Message.Should().Contain("missing");
            TorrentProcessingDeferredException.ClientIdsFrom(unavailable).Should().Equal(affected);
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"
                && r.SubjectType == "category" && r.Severity == "warning"), It.IsAny<CancellationToken>()), Times.Once);
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"
                && r.SubjectType != "category"), It.IsAny<CancellationToken>()), Times.Never);
        }
        else
        {
            var deferral = (await FluentActions.Awaiting(() => single ? processor.ProcessTorrentAsync(pending.Hash) : processor.ProcessTorrentsAsync(category))
                .Should().ThrowAsync<TorrentProcessingDeferredException>()).Which;
            deferral.ClientIds.Should().Equal(affected);
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        }
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && (r.SubjectId == pending.Hash || r.SubjectType == "category")), It.IsAny<CancellationToken>()), Times.Never);
        if (!single)
        {
            seeding.Verify(s => s.UpdateSeedingTagsAsync(category, It.Is<IReadOnlySet<string>>(ids => ids.SetEquals(new[] { healthy })), It.IsAny<CancellationToken>()), Times.Once);
            seeding.Verify(s => s.RemoveCompletedTorrentsAsync(category, It.Is<IReadOnlySet<string>>(ids => ids.SetEquals(new[] { healthy })), It.IsAny<CancellationToken>()), Times.Once);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == other.Hash), It.IsAny<CancellationToken>()), Times.Once);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == later.Hash), It.IsAny<CancellationToken>()), Times.Never);
        }
        safeDeletion.Invocations.Should().BeEmpty();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(i => i.Hash == pending.Hash)).AutoDeletePendingAddedOn.Should().Be(pending.AddedOn);
        if (scenario == "missing") return;
        if (scenario == "persistent")
        {
            await FluentActions.Awaiting(() => Processor().ProcessTorrentsAsync(category)).Should().ThrowAsync<TorrentProcessingUnavailableException>();
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category" && r.Severity == "warning"), It.IsAny<CancellationToken>()), Times.Once);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == pending.Hash), It.IsAny<CancellationToken>()), Times.Never);
            (await _db.TorrentLibrary.AsNoTracking().SingleAsync(i => i.Hash == pending.Hash)).AutoDeletePendingAddedOn.Should().Be(pending.AddedOn);
            return;
        }
        await Processor().ProcessTorrentsAsync(category);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == pending.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Once);
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync(i => i.Hash == pending.Hash)).AutoDeletePendingAddedOn.Should().Be(pending.AddedOn);
    }

    [Theory]
    [InlineData("tags", false)]
    [InlineData("tags", true)]
    [InlineData("removal", false)]
    [InlineData("removal", true)]
    public async Task MaintenanceRetirementDefersCycleWithoutHidingOtherFailures(string phase, bool realFailure)
    {
        const string category = "movies";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        var clients = new Dictionary<string, ITorrentClient>();
        foreach (var id in new[] { "retired", "healthy" })
        {
            config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = [category] };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            clients[id] = client.Object;
        }
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(clients);
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns((string id) => clients.GetValueOrDefault(id));
        var seeding = new Mock<ISeedingService>();
        var deferred = new TorrentProcessingDeferredException(new HashSet<string> { "retired" });
        var error = new IOException("Synthetic genuine maintenance failure.");
        if (phase == "tags")
        {
            seeding.Setup(s => s.UpdateSeedingTagsAsync(category, It.IsAny<CancellationToken>()))
                .ThrowsAsync(realFailure ? new AggregateException(error, deferred) : deferred);
            seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        }
        else
        {
            var result = new RemovalResult();
            result.DeferredClients.Add("retired");
            if (realFailure) result.Errors.Add(error.Message);
            seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<CancellationToken>())).ReturnsAsync(result);
        }
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, issues: issues.Object);
        if (realFailure)
        {
            var aggregate = (await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category)).Should().ThrowAsync<AggregateException>()).Which;
            var failures = aggregate.Flatten().InnerExceptions;
            failures.Where(ex => ex is not TorrentProcessingDeferredException).Should().ContainSingle().Which.Message.Should().Be(error.Message);
            failures.OfType<TorrentProcessingDeferredException>().Should().ContainSingle().Which.ClientIds.Should().Equal("retired");
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"
                && r.Evidence!.Detail!.Contains(error.Message) && !r.Evidence.Detail.Contains(nameof(TorrentProcessingDeferredException))), It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            (await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category)).Should().ThrowAsync<TorrentProcessingDeferredException>())
                .Which.ClientIds.Should().Equal("retired");
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        }
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Never);
        if (phase == "tags")
            seeding.Verify(s => s.RemoveCompletedTorrentsAsync(category, It.Is<IReadOnlySet<string>>(ids => ids.SetEquals(new[] { "healthy" })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpeditedClientSuccessVerifiesItemButCannotResolveEarlierCategoryFailure(bool missing)
    {
        const string category = "movies", affected = "retired", healthy = "healthy";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients[affected] = new() { Host = "fixture", ManagedCategories = [category] };
        config.TorrentClients[healthy] = new() { Host = "fixture", ManagedCategories = [category] };
        var recovered = new TorrentInfo { Hash = "recovered", ClientInstanceId = affected, Category = category, State = "checkingUP", AddedOn = 1 };
        var old = new Mock<ITorrentClient>();
        old.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([recovered]);
        var other = new Mock<ITorrentClient>();
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [affected] = old.Object, [healthy] = other.Object });
        registry.Setup(r => r.GetClient(affected)).Returns(old.Object);
        registry.Setup(r => r.GetClient(healthy)).Returns(other.Object);
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), issues: issues.Object);
        var requested = new HashSet<string> { affected };
        if (missing)
        {
            config.TorrentClients["missing"] = new() { Host = "fixture", ManagedCategories = [category] };
            requested.Add("missing");
            (await FluentActions.Awaiting(() => processor.ProcessDeferredTorrentsAsync(category, requested))
                .Should().ThrowAsync<TorrentProcessingUnavailableException>()).Which.UnavailableClientIds.Should().Equal("missing");
        }
        else await processor.ProcessDeferredTorrentsAsync(category, requested);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == recovered.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Never);
        other.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealTrackerObservationFlushFailureRetainsEarlierRetiredClientMetadata(bool missing)
    {
        const string category = "movies", affected = "retired", healthy = "healthy";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients[affected] = new() { Host = "fixture", ManagedCategories = [category] };
        config.TorrentClients[healthy] = new() { Host = "fixture", ManagedCategories = [category] };
        if (missing) config.TorrentClients["missing"] = new() { Host = "fixture", ManagedCategories = [category] };
        var raw = new Mock<ITorrentClient>();
        using var retired = new RegisteredTorrentClient(raw.Object);
        retired.Dispose();
        var torrent = new TorrentInfo { Hash = "tracked", ClientInstanceId = healthy, Category = category, State = "checkingUP", IsPrivate = false, AddedOn = 1, Progress = 1, AmountLeft = 0 };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [affected] = retired, [healthy] = client.Object });
        registry.Setup(r => r.GetClient(affected)).Returns(retired);
        registry.Setup(r => r.GetClient(healthy)).Returns(client.Object);
        // A genuine unreadable persisted tracker observation only fails when the buffered scan flushes.
        var key = MaintenancePersistence.Key(healthy, torrent.Hash, "tracker-issue");
        _db.MaintenanceState.Add(new() { Key = key, Data = "{" });
        await _db.SaveChangesAsync();
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, config, registry.Object);
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding, issues: issues.Object);
        var mixed = (await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category)).Should().ThrowAsync<AggregateException>()).Which;
        TorrentProcessingDeferredException.ClientIdsFrom(mixed).Should().Equal(affected);
        if (missing) mixed.Should().BeOfType<TorrentProcessingMixedException>().Which.UnavailableClientIds.Should().Equal("missing");
        mixed.Flatten().InnerExceptions.Should().Contain(ex => ex is Newtonsoft.Json.JsonException);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"
            && !r.Evidence!.Detail!.Contains(nameof(TorrentProcessingDeferredException))), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Never);
        (await _db.MaintenanceState.AsNoTracking().SingleAsync(s => s.Key == key)).Data.Should().Be("{");
    }

    [Theory]
    [InlineData("torrent.processing", "error", false, true)]
    [InlineData("torrent.processing", "warning", false, true)]
    [InlineData("torrent.processing", "warning", true, true)]
    [InlineData("worker.torrent", "error", false, true)]
    [InlineData("worker.torrent", "warning", false, false)]
    [InlineData("other", "error", false, false)]
    public async Task RestartDetectsOnlyUnresolvedRelevantProcessingFailure(string code, string severity, bool standalone, bool expected)
    {
        var config = new TorrentarrConfig();
        if (!standalone) config.ArrInstances["radarr"] = new() { Type = "radarr", Category = "movies" };
        else config.TorrentClients["fixture"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        _db.OperationalIssues.Add(new()
        {
            ArrInstance = standalone ? "" : "RADARR",
            Code = code,
            SubjectType = code == "worker.torrent" ? "loop" : "category",
            SubjectId = code == "worker.torrent" ? "torrent" : "movies",
            Severity = severity
        });
        _db.OperationalIssues.Add(new()
        {
            ArrInstance = "elsewhere",
            Code = "torrent.processing",
            SubjectType = "category",
            SubjectId = "movies",
            Severity = "error"
        });
        _db.OperationalIssues.Add(new()
        {
            ArrInstance = "RADARR",
            Code = "torrent.processing",
            SubjectType = "category",
            SubjectId = "other",
            Severity = "error"
        });
        await _db.SaveChangesAsync();
        var processor = CreateProcessor(config);
        (await processor.HasUnresolvedProcessingFailureAsync("movies")).Should().Be(expected);
    }

    [Fact]
    public async Task GenuineInventoryFailureRetainsMissingClientSeparateFromActualError()
    {
        const string category = "movies";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        foreach (var id in new[] { "failed", "missing", "unrequested" })
            config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = [category] };
        var client = new Mock<ITorrentClient>();
        var genuine = new IOException("Synthetic genuine inventory failure");
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(genuine);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["failed"] = client.Object });
        registry.Setup(r => r.GetClient("failed")).Returns(client.Object);
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), issues: issues.Object);
        var error = (await FluentActions.Awaiting(() => processor.ProcessDeferredTorrentsAsync(category, new HashSet<string> { "failed", "missing" }))
            .Should().ThrowAsync<TorrentProcessingMixedException>()).Which;
        error.UnavailableClientIds.Should().Equal("missing");
        error.Flatten().InnerExceptions.Should().ContainSingle().Which.Should().BeSameAs(genuine);
        TorrentProcessingDeferredException.ClientIdsFrom(error).Should().BeEmpty();
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"
            && r.Severity == "error" && r.Evidence!.Detail!.Contains(genuine.Message)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task BusyTrackerBatchRetainsExactUnpersistedClientScopesUntilFreshWrite()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-tracker-busy-fixture-");
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False").Options;
            await using var db = new TorrentarrDbContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            var config = new TorrentarrConfig();
            var torrents = new[] { "one", "two" }.Select(id => new TorrentInfo
            {
                Hash = "hash-" + id,
                Name = "synthetic",
                ClientInstanceId = id,
                Category = "movies",
                State = "uploading",
                IsPrivate = false,
                AddedOn = 1,
                Progress = 1,
                AmountLeft = 0
            }).ToArray();
            foreach (var torrent in torrents)
            {
                config.TorrentClients[torrent.ClientInstanceId] = new() { Host = "fixture", ManagedCategories = ["movies"] };
                MaintenancePersistence.Write(db, MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "tracker-issue"),
                    new TorrentAutomationIssue(torrent.ClientInstanceId, torrent.Hash, torrent.Name, "Synthetic prior issue", torrent.AddedOn)
                    { ObservedAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
            }
            var seeding = new SeedingService(NullLogger<SeedingService>.Instance, db, config, Mock.Of<ITorrentClientRegistry>());
            async Task ObserveHealthy()
            {
                foreach (var torrent in torrents)
                    await seeding.ObserveTrackerIssueAsync(torrent, [new() { Url = "https://tracker.example/announce", Status = 2 }], default);
            }
            await using var writer = new TorrentarrDbContext(options);
            await using (var held = await writer.Database.BeginTransactionAsync())
            {
                var deferred = await seeding.CollectTrackerObservationsAsync("", "", ObserveHealthy, default);
                deferred.Should().BeEquivalentTo(["one", "two"]);
                await held.RollbackAsync();
            }
            var recovered = await seeding.CollectTrackerObservationsAsync("", "", ObserveHealthy, default);
            recovered.Should().BeEmpty();
            foreach (var torrent in torrents)
                Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentAutomationIssue>(MaintenancePersistence.ReadRaw(db,
                    MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "tracker-issue"))!)!.Cleared.Should().BeTrue();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task BusyTimerDefersOnlyAffectedTorrentAndNextObservationResolvesProcessing()
    {
        var torrent = new TorrentInfo { Hash = "busy-timer", ClientInstanceId = "client", Category = "movies", State = "uploading", AddedOn = 1, IsPrivate = false, Progress = 1, AmountLeft = 0, UploadSpeed = 0 };
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["client"] = new();
        config.ArrInstances["Radarr"] = new() { Category = "movies", Type = "radarr" };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var seeding = new Mock<ISeedingService>();
        seeding.SetupSequence(s => s.ShouldRemoveTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SqliteWriteBusyException(PersistedTorrentTimers.Operation, new SqliteException("database is locked", 5)))
            .ReturnsAsync(false);
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new Mock<IArrImportService>().Object, seeding.Object, issues: issues.Object);
        var deferred = (await FluentActions.Awaiting(() => processor.ProcessTorrentAsync(torrent.Hash))
            .Should().ThrowAsync<TorrentProcessingDeferredException>()).Which;
        deferred.ClientIds.Should().Equal("client");
        deferred.RetiredClientIds.Should().BeEmpty();
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        await processor.ProcessTorrentAsync(torrent.Hash);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, "timer")]
    [InlineData(true, "timer")]
    [InlineData(true, "maintenance")]
    public async Task BusyRequiredProcessingDefersCategoryWithoutRetiringClientOrBlockingHealthyTorrent(bool fullRecovery, string phase)
    {
        const string category = "movies";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.ArrInstances["radarr"] = new() { Type = "radarr", Category = category };
        config.TorrentClients["busy"] = new() { Host = "fixture" };
        config.TorrentClients["healthy"] = new() { Host = "fixture" };
        var busy = new TorrentInfo
        {
            Hash = "busy-timer",
            ClientInstanceId = "busy",
            Category = category,
            State = "uploading",
            AddedOn = 1,
            IsPrivate = false,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0
        };
        var sameClient = new TorrentInfo { Hash = "other", ClientInstanceId = "busy", Category = category, State = "checkingUP", AddedOn = 1 };
        var healthy = new TorrentInfo { Hash = "healthy", ClientInstanceId = "healthy", Category = category, State = "checkingUP", AddedOn = 1 };
        var source = new Mock<ITorrentClient>();
        source.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        source.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([busy, sameClient]);
        source.Setup(c => c.GetTorrentAsync(busy.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(busy);
        var other = new Mock<ITorrentClient>();
        other.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([healthy]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["busy"] = source.Object, ["healthy"] = other.Object });
        registry.Setup(r => r.GetClient("busy")).Returns(source.Object);
        registry.Setup(r => r.GetClient("healthy")).Returns(other.Object);
        var seeding = new Mock<ISeedingService>();
        var timerError = new SqliteWriteBusyException(PersistedTorrentTimers.Operation, new SqliteException("database is locked", 5));
        if (phase == "timer")
            seeding.SetupSequence(s => s.ShouldRemoveTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == busy.Hash), It.IsAny<CancellationToken>()))
                .ThrowsAsync(timerError).ReturnsAsync(false);
        else seeding.Setup(s => s.ShouldRemoveTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        int maintenanceScans = 0;
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var result = new RemovalResult();
                if (phase == "maintenance" && maintenanceScans++ == 0) result.BusyClients.Add("busy");
                return result;
            });
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new Mock<IArrImportService>().Object, seeding.Object, issues: issues.Object);
        var requested = new HashSet<string> { "busy", "healthy" };
        var deferred = (await FluentActions.Awaiting(() => fullRecovery
            ? processor.ProcessRecoveryTorrentsAsync(category, requested) : processor.ProcessTorrentsAsync(category, requested))
            .Should().ThrowAsync<TorrentProcessingDeferredException>()).Which;
        deferred.ClientIds.Should().Equal("busy");
        deferred.RetiredClientIds.Should().BeEmpty();
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == healthy.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == sameClient.Hash), It.IsAny<CancellationToken>()), Times.Once);
        await processor.ProcessRecoveryTorrentsAsync(category, requested);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Once);
        source.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("pausedUP", "protected", true, "unchanged")]
    [InlineData("stoppedUP", "protected", true, "unchanged")]
    [InlineData("stoppedUP", "unknown", false, "unchanged")]
    [InlineData("pausedUP", "eligible", false, "unchanged")]
    [InlineData("pausedUP", "protected", false, "cooldown")]
    [InlineData("pausedUP", "protected", false, "cleared")]
    [InlineData("pausedUP", "protected", false, "absent-before")]
    [InlineData("pausedUP", "protected", false, "absent-after")]
    public async Task FinishedUpload_CustomFormatRejectionResumesOnlyForVerifiedHnr(string state, string protection, bool resumes, string late)
    {
        var torrent = new TorrentInfo
        {
            Hash = "custom-format",
            ClientInstanceId = "client",
            Category = "movies",
            State = state,
            AddedOn = 1,
            IsPrivate = true,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1
        };
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["client"] = new();
        config.ArrInstances["Radarr"] = new() { Category = "movies", Type = "radarr" };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Index = 0, Name = "movie.mkv", Priority = 1 }]);
        var postClaim = false;
        var absentObserved = false;
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            postClaim = TorrentStateCommands.PendingCommand(_db, torrent) != null;
            if (late == (postClaim ? "absent-after" : "absent-before"))
            {
                absentObserved = true;
                throw new NativeTorrentAbsentException();
            }
            return [new TorrentTracker { Url = "https://tracker.example/announce", Status = 2,
                MinAnnounce = postClaim && late == "cooldown" ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() : null }];
        });
        client.Setup(c => c.ResumeTorrentsAsync(new List<string> { torrent.Hash }, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var imports = new Mock<IArrImportService>();
        imports.Setup(i => i.IsCustomFormatUnmetAsync(torrent, "movies", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.FinishedUploadLimitsMet(torrent, It.IsAny<IReadOnlyList<TorrentTracker>>())).Returns(false);
        seeding.Setup(s => s.GetProtectionDecisions(torrent, It.IsAny<IReadOnlyList<TorrentTracker>>(), false))
            .Returns(() => [new() { State = postClaim && late == "cleared" ? "eligible" : protection }]);
        seeding.Setup(s => s.HnrAllowsDeleteAsync(torrent, "CF unmet deletion", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<TorrentProcessor>>();
        var processor = new TorrentProcessor(logger.Object, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), imports.Object, seeding.Object);

        await processor.ProcessTorrentAsync(torrent.Hash);

        if (late is "absent-before" or "absent-after")
        {
            absentObserved.Should().BeTrue();
            logger.Invocations.Where(i => i.Method.Name == "Log" && i.Arguments[0] is Microsoft.Extensions.Logging.LogLevel.Warning
                && i.Arguments[2]?.ToString()?.Contains("Finished upload", StringComparison.Ordinal) == true).Should().BeEmpty();
            TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        }
        if (late is not ("unchanged" or "absent-before")) postClaim.Should().BeTrue();
        client.Verify(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), resumes ? Times.Once() : Times.Never());
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        imports.Verify(i => i.TriggerImportAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null, 0L, true, false)]
    [InlineData(.5, null, true, false)]
    [InlineData(.5, 0L, true, true)]
    [InlineData(.5, 100L, true, true)]
    [InlineData(.5, 101L, true, false)]
    [InlineData(.5, 0L, false, false)]
    [InlineData(-.5, 0L, true, false)]
    [InlineData(1.0, 0L, true, false)]
    public void AvailabilityStallRequiresReportedLowAvailabilityAndSpeed(double? availability, long? speed, bool enabled, bool expected)
    {
        var torrent = new TorrentInfo { State = "downloading", Progress = .5 };
        if (availability.HasValue) torrent.Availability = availability.Value;
        if (speed.HasValue) torrent.DownloadSpeed = speed.Value;
        var arr = new ArrInstanceConfig { Torrent = { StallCheckAvailability = enabled, StallMinimumDownloadSpeed = 100.5 } };
        TorrentProcessor.AvailabilityIndicatesStall(torrent, arr).Should().Be(expected);
    }

    [Theory]
    [InlineData("MatchAny", "Stop", true)]
    [InlineData("MatchAll", "Stop", false)]
    [InlineData("MatchAny", "EnableSuperSeeding", false)]
    [InlineData("MatchAny", null, true)]
    public async Task FinishedUploadHonorsInheritedNativeShareLimits(string mode, string? action, bool blocked)
    {
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, TorrentClientCategory>
        {
            ["movies/4k"] = new() { ShareLimits = new(-2, -2, -2, "Default", "Default") },
            ["movies"] = new() { ShareLimits = new(1, -2, -1, "Default", "Default") }
        });
        client.Setup(c => c.GetGlobalShareLimitsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeShareLimits(-1, 20, -1, mode, action));
        var torrent = new TorrentInfo
        {
            Category = "movies/4k",
            RatioLimit = -2,
            SeedingTimeLimit = -2,
            InactiveSeedingTimeLimit = -1,
            Ratio = 1,
            SeedingTime = 500,
            ShareLimitsMode = "Default",
            ShareLimitAction = "Default"
        };
        (await TorrentProcessor.NativeLimitsBlockResumeAsync(client.Object, torrent, 2000, default)).Should().Be(blocked);
    }

    [Fact]
    public async Task FinishedUploadReadsGlobalShareLimitsThroughRegisteredClient()
    {
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetGlobalShareLimitsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NativeShareLimits(-1, 20, -1, "MatchAny", "Stop"));
        using var registered = new RegisteredTorrentClient(client.Object);
        var torrent = new TorrentInfo
        {
            RatioLimit = -2,
            SeedingTimeLimit = -2,
            InactiveSeedingTimeLimit = -1,
            Ratio = 1,
            SeedingTime = 500,
            ShareLimitsMode = "Default",
            ShareLimitAction = "Default"
        };

        (await registered.GetGlobalShareLimitsAsync(default)).Should().Be(new NativeShareLimits(-1, 20, -1, "MatchAny", "Stop"));
        (await TorrentProcessor.NativeLimitsBlockResumeAsync(registered, torrent, 2000, default)).Should().BeFalse();
    }

    [Fact]
    public async Task FinishedUploadUsesOwningClientFilesAndTrackerLimitBeforeRetry()
    {
        const string tracker = "https://tracker.example/announce";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.ArrInstances["Radarr"] = new() { Category = "movies" };
        config.TorrentClients["one"] = new() { CategorySeeding = new() { RemoveTorrent = 1, MaxUploadRatio = 1 } };
        config.TorrentClients["two"] = new() { CategorySeeding = new() { RemoveTorrent = 1, MaxUploadRatio = 1 } };
        config.Trackers = [new() { ClientIds = ["one"], Uri = tracker, MaxUploadRatio = 3 }];

        TorrentInfo Torrent(string state) => new()
        {
            Hash = "shared",
            Category = "movies",
            Tags = "",
            State = state,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            Ratio = 2,
            AddedOn = 1,
            CompletionOn = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds(),
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1,
            IsPrivate = false
        };
        var first = Torrent("stoppedUP"); first.EndpointBinding = new string('A', 64);
        var second = Torrent("pausedUP"); second.EndpointBinding = new string('B', 64);
        Mock<ITorrentClient> Client(TorrentInfo torrent, List<TorrentFileRecord> files)
        {
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), null, It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(files);
            client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Url = tracker, Status = 2 }]);
            return client;
        }

        var one = Client(first, [new() { Name = "movie.mkv", Priority = 1 }]);
        var two = Client(second, []);
        one.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            FailureObservation.Record(FailureDiagnostics.Create("torrent client", "resume", "http-rejected", 403));
            return false;
        });
        var registry = new Mock<ITorrentClientRegistry>();
        var clients = new Dictionary<string, ITorrentClient> { ["one"] = one.Object, ["two"] = two.Object };
        registry.Setup(r => r.GetAllClients()).Returns(clients);
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns((string id) => clients.GetValueOrDefault(id));
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, config, registry.Object);
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            cache, seedingService: seeding);

        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("movies")).Should().ThrowAsync<AggregateException>();
        (await processor.IsReadyForImportAsync(first.Hash, "one")).Should().BeTrue();
        (await processor.IsReadyForImportAsync(second.Hash, "two")).Should().BeFalse();
        one.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        two.Verify(c => c.GetTorrentFilesAsync(second.Hash, It.IsAny<CancellationToken>()), Times.Once);
        two.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);

        var pauseKey = MaintenancePersistence.Key("one", first.Hash, "routine-pause");
        MaintenancePersistence.Write(_db, pauseKey, new PauseAttribution { Owned = true, AddedOn = first.AddedOn, EndpointBinding = first.EndpointBinding });
        cache.AddToIgnoreCache("one", first.Hash, TimeSpan.FromMinutes(5));
        first.RatioLimit = 1;
        first.ShareLimitAction = "Stop";
        await processor.ProcessTorrentsAsync("movies");
        one.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);

        first.Tags = "qBitrr-ignored";
        two.Setup(c => c.GetTorrentFilesAsync(second.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Name = "movie.mkv", Priority = 1 }]);
        await processor.ProcessTorrentsAsync("movies");
        one.Verify(c => c.GetTorrentFilesAsync(first.Hash, It.IsAny<CancellationToken>()), Times.Exactly(2));
        one.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        two.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(-1, true, true, false, false, false, 1)]
    [InlineData(15, true, true, false, false, false, 1)]
    [InlineData(15, true, false, false, false, false, 0)]
    [InlineData(15, false, true, false, false, false, 0)]
    [InlineData(0, true, true, true, false, false, 1)]
    [InlineData(0, true, true, false, false, false, 0)]
    [InlineData(0, false, true, true, false, false, 1)]
    [InlineData(0, true, true, true, true, false, 0)]
    [InlineData(15, true, true, false, false, true, 0)]
    [InlineData(0, true, true, true, false, true, 0)]
    public async Task StalledBlocklistingOccursDuringGraceOrAfterConfirmedRemoval(
        int delay, bool early, bool isStalled, bool removed, bool recovers, bool freeSpaceOwned, int expected)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients["client"] = new();
        config.ArrInstances["Radarr"] = new()
        {
            Category = "movies",
            Torrent = { StalledDelay = delay, IgnoreTorrentsYoungerThan = 0, ReSearchStalled = early }
        };
        var torrent = new TorrentInfo
        {
            Hash = "stalled",
            ClientInstanceId = "client",
            Category = "movies",
            State = "downloading",
            AddedOn = now - 3600,
            LastActivity = now - (freeSpaceOwned ? 3600 : 60),
            Availability = .5,
            DownloadSpeed = isStalled ? 0 : 1,
            Progress = .5,
            AmountLeft = 100
        };
        if (freeSpaceOwned)
            MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(torrent),
                new PauseAttribution { Owned = true, AddedOn = torrent.AddedOn });
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), null, It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var imports = new Mock<IArrImportService>();
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(torrent, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (recovers) torrent.DownloadSpeed = 1;
            return true;
        });
        seeding.Setup(s => s.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.StalledDownload,
            It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(s => s.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), TorrentRemovalIntent.StalledDownload, It.IsAny<CancellationToken>())).ReturnsAsync(new SafeDeletionResult(removed, false, 0));
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        cache.MarkFilePrioritiesApplied("client", torrent.Hash);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            cache, imports.Object, seeding.Object, safeDeletion: deletion.Object);

        await processor.ProcessTorrentAsync(torrent.Hash);
        imports.Verify(i => i.ProcessStalledBlocklistAsync(torrent, "movies", delay == 0, It.IsAny<CancellationToken>()), Times.Exactly(expected));
        deletion.Verify(s => s.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), TorrentRemovalIntent.StalledDownload,
            It.IsAny<CancellationToken>()), delay == 0 && !recovers && !freeSpaceOwned ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("movies", false)]
    [InlineData("Movies", true)]
    public void RegistrationCleanupExclusionUsesLiteralNativeCategory(string excluded, bool expected)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { ManagedCategories = ["movies"] };
        config.TorrentClients["client"].Maintenance.ExcludedCategories = [excluded];
        var torrent = new TorrentInfo { ClientInstanceId = "client", Category = "movies" };

        TorrentProcessor.IsUnregisteredCleanupScope(config, torrent).Should().Be(expected);
    }

    [Theory]
    [InlineData(" keep ", false)]
    [InlineData("unrelated, keep", false)]
    [InlineData("KEEP, unrelated", false)]
    [InlineData("unrelated, another ", true)]
    public void RegistrationCleanupHonorsNormalizedNativeTagExclusion(string configured, bool expected)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { ManagedCategories = ["movies"] };
        config.TorrentClients["client"].Maintenance.ExcludedTags = [configured];
        var torrent = new TorrentInfo { ClientInstanceId = "client", Category = "movies", Tags = "keep" };
        TorrentProcessor.IsUnregisteredCleanupScope(config, torrent).Should().Be(expected);
    }

    [Fact]
    public void RegistrationCleanupDoesNotExpandTheAutomaticCategoryScope()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { ManagedCategories = ["client-only"] };
        config.ArrInstances["Radarr"] = new() { Category = "movies" };
        var torrent = new TorrentInfo { ClientInstanceId = "client", Category = "movies" };
        TorrentProcessor.IsUnregisteredCleanupScope(config, torrent).Should().BeTrue();
        config.ArrInstances["Radarr"].SearchOnly = true;
        TorrentProcessor.IsUnregisteredCleanupScope(config, torrent).Should().BeFalse();
        torrent.Category = config.Settings.FailedCategory;
        TorrentProcessor.IsUnregisteredCleanupScope(config, torrent).Should().BeFalse();
        torrent.Category = config.Settings.RecheckCategory;
        TorrentProcessor.IsUnregisteredCleanupScope(config, torrent).Should().BeFalse();
        torrent.Category = "unmanaged";
        TorrentProcessor.IsUnregisteredCleanupScope(config, torrent).Should().BeFalse();
        torrent.Category = "client-only";
        TorrentProcessor.IsUnregisteredCleanupScope(config, torrent).Should().BeTrue();
        torrent.Tags = TorrentInfo.ManualIgnoreTag;
        TorrentProcessor.IsUnregisteredCleanupScope(config, torrent).Should().BeFalse();
    }

    [Theory]
    [InlineData("downloading", -1, 0, true, false, false, true)]
    [InlineData("pausedDL", 30, 1024, true, false, false, true)]
    [InlineData("queuedDL", -1, 0, true, false, true, true)]
    [InlineData("downloading", -1, 1025, true, false, false, false)]
    [InlineData("downloading", -1, 0, true, true, false, false)]
    [InlineData("downloading", -1, 0, false, false, false, false)]
    public async Task UnregisteredCleanupUsesFreshInactiveEvidenceAndConfiguredFailureRoute(string state,
        int delay, int speed, bool deleted, bool mixed, bool route, bool eligible)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients["client"] = new() { Host = "fixture" };
        config.ArrInstances["Radarr"] = new()
        {
            Category = "movies",
            ReSearch = true,
            Torrent = { StalledDelay = delay, IgnoreTorrentsYoungerThan = 0, ReSearchStalled = true,
                FailedTorrentAction = route ? FailedTorrentRouting.Move : FailedTorrentRouting.Existing }
        };
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            ClientInstanceId = "client",
            Category = "movies",
            State = state,
            AddedOn = now - 3600,
            LastActivity = now - 60,
            Availability = .5,
            DownloadSpeed = speed,
            Progress = .5,
            AmountLeft = 100
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), null, It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var trackers = new List<TorrentTracker> { new() { Url = "https://first.example/announce", Status = 4,
            Msg = deleted ? "Torrent has been deleted." : "Timed out" } };
        if (mixed) trackers.Add(new() { Url = "https://second.example/announce", Status = 2 });
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var imports = new Mock<IArrImportService>();
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.UnregisteredDownload,
            It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalDecision([]));
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(s => s.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.UnregisteredDownload,
            It.IsAny<CancellationToken>())).ReturnsAsync(new SafeDeletionResult(true, false, 0));
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            cache, imports.Object, seeding.Object, safeDeletion: deletion.Object);
        await processor.ProcessTorrentAsync(torrent.Hash);
        deletion.Verify(s => s.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.UnregisteredDownload,
            It.IsAny<CancellationToken>()), eligible && !route ? Times.Once() : Times.Never());
        imports.Verify(i => i.ParkFailedTorrentAsync(It.IsAny<TorrentInfo>(), "movies", true, true,
            TorrentRemovalIntent.UnregisteredDownload, It.IsAny<CancellationToken>()), eligible && route ? Times.Once() : Times.Never());
        imports.Verify(i => i.ProcessStalledBlocklistAsync(It.IsAny<TorrentInfo>(), "movies", true, It.IsAny<CancellationToken>()),
            eligible && !route ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false, "native-risk", false)]
    [InlineData(false, "cooldown", false)]
    [InlineData(false, "unchanged", true)]
    [InlineData(true, "native-risk", false)]
    [InlineData(true, "cooldown", false)]
    [InlineData(true, "unchanged", true)]
    public async Task WorkerResumeRechecksProtectionAfterClaim(bool owned, string scenario, bool allowed)
    {
        var config = new TorrentarrConfig(); config.Settings.Tagless = true;
        config.TorrentClients["client"] = new() { ManagedCategories = ["movies"], Host = "fixture" };
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "resume-claim",
            AddedOn = 1,
            Category = "movies",
            State = "pausedDL",
            Tags = "",
            IsPrivate = true,
            Progress = .5,
            AmountLeft = 1
        };
        if (owned) MaintenancePersistence.Write(_db, MaintenancePersistence.Key("client", torrent.Hash, "routine-pause"),
            new PauseAttribution { Owned = true, AddedOn = 1 });
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var postClaim = false;
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            postClaim = TorrentStateCommands.PendingCommand(_db, torrent) != null;
            return [new TorrentTracker { Url = "https://tracker.example/announce", Status = 2,
                MinAnnounce = postClaim && scenario == "cooldown" ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() : null }];
        });
        client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.GetProtectionDecisions(It.IsAny<TorrentInfo>(), It.IsAny<IReadOnlyList<TorrentTracker>>(), false))
            .Returns(() => [new() { State = "protected", NativeStopLimitRisk = postClaim && scenario == "native-risk" }]);
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object);
        var method = typeof(TorrentProcessor).GetMethod(owned ? "HandleProtectedPauseAsync" : "ResumePausedDownloadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(processor, [client.Object, torrent, CancellationToken.None])!;
        client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
        postClaim.Should().BeTrue();
    }

    [Theory]
    [InlineData("pausedUP", "movies", "", "protected", false, false, true)]
    [InlineData("stoppedUP", "movies", "", "unknown", false, false, true)]
    [InlineData("pausedUP", "movies", "", "eligible", false, false, true)]
    [InlineData("pausedDL", "movies", "", "native-stop", false, false, true)]
    [InlineData("pausedUP", "outside", "", "protected", false, false, true)]
    [InlineData("pausedUP", "movies", "qBitrr-ignored", "protected", false, false, true)]
    [InlineData("pausedDL", "movies", "qBitrr-free_space_paused", "protected", false, false, true)]
    [InlineData("pausedDL", "movies", "", "protected", true, false, true)]
    [InlineData("pausedDL", "movies", "", "protected", false, true, true)]
    [InlineData("pausedUP", "movies", "", "protected", false, false, false)]
    public async Task ProtectedPause_ResumesOnlyOwnedMonitoredTorrentsWhenStoragePermits(
        string state, string category, string tags, string protection, bool monitor, bool expected, bool owned)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new()
        {
            ManagedCategories = ["movies"],
            FreeSpace = monitor ? [new() { Enabled = true, Path = "/downloads" }] : []
        };
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "client",
            Hash = "protected",
            AddedOn = 1,
            Category = category,
            Tags = tags,
            State = state,
            IsPrivate = true,
            Progress = state.EndsWith("DL") ? .5 : 1
        };
        if (owned) MaintenancePersistence.Write(_db, MaintenancePersistence.Key("client", torrent.Hash, "routine-pause"),
            new PauseAttribution { Owned = true, AddedOn = torrent.AddedOn });
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.GetProtectionDecisions(torrent, It.IsAny<IReadOnlyList<TorrentTracker>>(), false))
            .Returns([new() { State = protection == "native-stop" ? "protected" : protection, NativeStopLimitRisk = protection == "native-stop" }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance,
            registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object);
        var resume = typeof(TorrentProcessor).GetMethod("HandleProtectedPauseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        (await (Task<bool>)resume.Invoke(processor, [client.Object, torrent, CancellationToken.None])!).Should().Be(expected || protection == "native-stop");
        client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
    }

    private readonly string _dbName;
    private readonly SqliteConnection _keepAlive;
    private readonly TorrentarrDbContext _db;

    public TorrentProcessorTests()
    {
        _dbName = $"tproc-{Guid.NewGuid():N}";
        var cs = $"Data Source={_dbName};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(cs);
        _keepAlive.Open();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(cs).Options;
        _db = new TorrentarrDbContext(options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _keepAlive.Dispose();
    }

    private TorrentProcessor CreateProcessor(TorrentarrConfig? config = null, Microsoft.Extensions.Logging.ILogger<TorrentProcessor>? logger = null)
    {
        config ??= new TorrentarrConfig();
        var manager = new QBittorrentConnectionManager(
            NullLogger<QBittorrentConnectionManager>.Instance);
        return new TorrentProcessor(
            logger ?? NullLogger<TorrentProcessor>.Instance,
            manager,
            _db,
            config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance));
    }

    [Theory]
    [InlineData(ImportRescueOutcome.Pending, false)]
    [InlineData(ImportRescueOutcome.Confirmed, true)]
    public async Task ImportRescue_PrecedesCustomFormatFailureAndUsesConfirmedImportState(ImportRescueOutcome outcome, bool imported)
    {
        var config = new TorrentarrConfig(); config.Settings.Tagless = true;
        config.TorrentClients["qBit"] = new() { Host = "fixture" };
        config.ArrInstances["Radarr-Movies"] = new()
        {
            Type = "radarr",
            Category = "movies",
            Torrent = new() { RescueBlockedImports = true, FolderExclusionRegex = [], FileNameExclusionRegex = [], FileExtensionAllowlist = [] },
            Search = new() { CustomFormatUnmetSearch = true }
        };
        var torrent = new TorrentInfo
        {
            Hash = "rescued",
            ClientInstanceId = "qBit",
            Name = "Movie",
            Category = "movies",
            State = "uploading",
            AddedOn = 1,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            CompletionOn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120,
            ContentPath = "/downloads/Movie",
            SavePath = "/downloads"
        };
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent));
        var imports = new Mock<IArrImportService>();
        imports.Setup(service => service.TryRescueImportAsync(It.IsAny<TorrentInfo>(), "movies", It.IsAny<CancellationToken>())).ReturnsAsync(outcome);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), importService: imports.Object,
            seedingService: new Mock<ISeedingService>().Object);
        await processor.ProcessTorrentAsync(torrent.Hash);
        (await _db.TorrentLibrary.SingleAsync()).Imported.Should().Be(imported);
        imports.Verify(service => service.IsCustomFormatUnmetAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        imports.Verify(service => service.ProcessStalledBlocklistAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnavailableSharedList_HoldsFilteringWhileMaintainingTrackerProtection()
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.ArrInstances["Radarr-Movies"] = new() { Category = "movies", Torrent = new() { SharedFileFilters = ["unavailable"] } };
        var torrent = new TorrentInfo
        {
            Hash = "shared-hold",
            Category = "movies",
            ClientInstanceId = "qBit",
            Name = "Movie",
            State = "downloading",
            AddedOn = 1
        };
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent));
        var seeding = new Mock<ISeedingService>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object);
        await processor.ProcessTorrentAsync(torrent.Hash);
        seeding.Verify(service => service.ApplyTrackerActionsForTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        seeding.Verify(service => service.ApplySeedingLimitsAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        seeding.Verify(service => service.ShouldRemoveTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task LegacyImportedFlagIsNotReboundWhenAdditionIsFirstObserved()
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.ArrInstances["Radarr-Movies"] = new() { Category = "movies" };
        var torrent = new TorrentInfo { Hash = "once", Category = "movies", ClientInstanceId = "qBit", AddedOn = 42, State = "checkingDL" };
        _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "qBit", Category = "movies", ArrInstance = "Radarr-Movies", Imported = true });
        await _db.SaveChangesAsync();
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent));
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance));

        await processor.ProcessTorrentAsync(torrent.Hash);

        var stored = await _db.TorrentLibrary.AsNoTracking().SingleAsync();
        stored.TorrentAddedOn.Should().BeNull();
        stored.ClientEndpointBinding.Should().BeNull();
        stored.Imported.Should().BeTrue("the unverified historical claim is retained, not adopted or used as completion proof");
    }

    [Fact]
    public async Task LegacyUnboundImportClaimDoesNotPreventNativeContentScanOrPermitImportReplay()
    {
        using var directory = new DisposableDownloadDirectory();
        var path = Path.Combine(directory.Path, "fixture.mkv");
        await File.WriteAllTextAsync(path, "fixture");
        var config = new TorrentarrConfig(); config.Settings.Tagless = true;
        config.ArrInstances["Radarr-Movies"] = new() { Category = "movies" };
        var torrent = new TorrentInfo
        {
            Hash = "once",
            Category = "movies",
            ClientInstanceId = "qBit",
            AddedOn = 42,
            CompletionOn = 43,
            State = "uploading",
            SavePath = directory.Path,
            ContentPath = path,
            ReportedDownloadPath = "",
            Size = 7,
            TotalSize = 7,
            Progress = 1,
            AmountLeft = 0
        };
        _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "qBit", Category = "movies", ArrInstance = "Radarr-Movies", Imported = true });
        await _db.SaveChangesAsync();
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent) { FileProvider = _ => [new TorrentFile { Index = 0, Name = "fixture.mkv", Size = 7, Progress = 1, Priority = 1 }] });
        var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>())).ReturnsAsync(new MediaValidationResult { IsValid = true, IsMediaFile = true });
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), mediaValidation: media.Object);
        await processor.ProcessTorrentAsync(torrent.Hash);
        await processor.ProcessTorrentAsync(torrent.Hash);
        media.Verify(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>()), Times.Once);
        var stored = await _db.TorrentLibrary.AsNoTracking().SingleAsync();
        stored.TorrentAddedOn.Should().BeNull(); stored.ClientEndpointBinding.Should().BeNull(); stored.Imported.Should().BeTrue();
        var scan = MaintenancePersistence.ReadRaw(_db, MaintenancePersistence.Key("qBit", torrent.Hash, "content-scan:v1"));
        Newtonsoft.Json.Linq.JObject.Parse(scan!)["CheckedAt"]!.Type.Should().Be(Newtonsoft.Json.Linq.JTokenType.Integer);
    }

    [Fact]
    public async Task StableNativeLengthMismatchIsReportedOnceAndVerifiedRecoveryCompletesScan()
    {
        using var directory = new DisposableDownloadDirectory();
        var path = Path.Combine(directory.Path, "fixture.mkv");
        await File.WriteAllTextAsync(path, "short!");
        var config = new TorrentarrConfig(); config.Settings.Tagless = true;
        config.ArrInstances["Radarr-Movies"] = new() { Category = "movies", Type = "radarr", URI = "http://fixture.invalid", APIKey = "fixture" };
        var torrent = new TorrentInfo
        {
            Hash = "mismatch",
            Category = "movies",
            ClientInstanceId = "qBit",
            AddedOn = 42,
            CompletionOn = 43,
            State = "uploading",
            SavePath = directory.Path,
            ContentPath = path,
            ReportedDownloadPath = "",
            Size = 7,
            TotalSize = 7,
            Progress = 1,
            AmountLeft = 0
        };
        _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "qBit", Category = "movies", ArrInstance = "Radarr-Movies", Imported = true });
        await _db.SaveChangesAsync();
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent) { FileProvider = _ => [new TorrentFile { Index = 0, Name = "fixture.mkv", Size = 7, Progress = 1, Priority = 1 }] });
        var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>())).ReturnsAsync(new MediaValidationResult { IsValid = true, IsMediaFile = true });
        var now = DateTimeOffset.UtcNow; var clock = new Mock<TimeProvider>(); clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        var issues = new Mock<IOperationalIssueReporter>();
        OperationalIssueReport? observed = null;
        issues.Setup(i => i.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, CancellationToken>((report, _) => { if (report.Code == TorrentContentScan.IssueCode) observed = report; })
            .Returns(Task.CompletedTask);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), mediaValidation: media.Object, issues: issues.Object, clock: clock.Object);
        const string code = "media.content-scan-unverified";
        await processor.ProcessTorrentAsync(torrent.Hash);
        await processor.ProcessTorrentAsync(torrent.Hash);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == code), It.IsAny<CancellationToken>()), Times.Never);
        now = now.AddMinutes(2);
        await processor.ProcessTorrentAsync(torrent.Hash);
        await processor.ProcessTorrentAsync(torrent.Hash);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == code && r.SubjectId == torrent.Hash
            && r.Evidence!.Detail!.Contains("expected 7 bytes") && r.Evidence.Detail.Contains("reports 6 bytes")), It.IsAny<CancellationToken>()), Times.Once);
        media.Verify(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>()), Times.Never);
        _db.OperationalIssues.Add(new() { Code = code, ClientInstance = "qBit", SubjectType = "torrent", SubjectId = torrent.Hash, LastObserved = now.UtcDateTime, EvidenceJson = System.Text.Json.JsonSerializer.Serialize(observed!.Evidence) });
        await _db.SaveChangesAsync();
        await File.WriteAllTextAsync(path, "fixture");
        now = now.AddMinutes(2);
        await processor.ProcessTorrentAsync(torrent.Hash);
        issues.Verify(i => i.TryResolveExactVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == code && r.SubjectId == torrent.Hash), It.IsAny<OperationalIssueVersion>(), It.IsAny<DateTime>(), "Native content scan verified", It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        await processor.ProcessTorrentAsync(torrent.Hash);
        media.Verify(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>()), Times.Once);
        var raw = MaintenancePersistence.ReadRaw(_db, MaintenancePersistence.Key("qBit", torrent.Hash, "content-scan:v1"));
        Newtonsoft.Json.Linq.JObject.Parse(raw!)["CheckedAt"]!.Type.Should().Be(Newtonsoft.Json.Linq.JTokenType.Integer);
    }

    [Fact]
    public async Task SuccessfulSharedFilterRefreshAllowsSlowDownloadChecks()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "reviewed.txt"), "# no exclusions");
            var config = new TorrentarrConfig();
            config.Settings.Tagless = true;
            config.Settings.SharedFileFilters = [new() { Name = "reviewed", Source = "reviewed.txt" }];
            config.ArrInstances["Radarr-Movies"] = new()
            {
                Category = "movies",
                Torrent = new()
                {
                    SharedFileFilters = ["reviewed"],
                    FolderExclusionRegex = [],
                    FileNameExclusionRegex = [],
                    FileExtensionAllowlist = [],
                    MaximumETA = 60,
                    DoNotRemoveSlow = false,
                    StalledDelay = -1
                }
            };
            using var filterStore = new SharedFilterStoreFixture();
            using var lists = new SharedFileFilterService(config, Mock.Of<IOperationalIssueReporter>(),
                NullLogger<SharedFileFilterService>.Instance, filterStore.Scopes);
            await lists.RefreshAsync(default, directory);
            var torrent = new TorrentInfo
            {
                Hash = "slow",
                ClientInstanceId = "qBit",
                Category = "movies",
                State = "downloading",
                AddedOn = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
                LastActivity = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Eta = 120,
                Progress = .5,
                AmountLeft = 100,
                Availability = 1
            };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([torrent]);
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new() { Name = "video.mkv", Size = 100, Priority = 1 }]);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
            registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["qBit"] = client.Object });
            var seeding = new Mock<ISeedingService>();
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
                new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, sharedFilters: lists);
            await processor.ProcessTorrentAsync(torrent.Hash);
            await processor.ProcessTorrentAsync(torrent.Hash);

            client.Verify(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Exactly(2));
            seeding.Verify(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), "slow torrent deletion", It.IsAny<CancellationToken>()),
                Times.AtLeastOnce);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task LegacyUnwantedAliasRetainsOriginalSharedRuleUntilPolicyChanges()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-legacy-filter-");
        try
        {
            var path = Path.Combine(directory.FullName, "reviewed.txt");
            await File.WriteAllTextAsync(path, @"^Movie/Extras/sample\.mkv$");
            var config = new TorrentarrConfig();
            config.Settings.SharedFileFilters = [new() { Name = "reviewed", Source = "reviewed.txt" }];
            var arr = new ArrInstanceConfig
            {
                Torrent = new()
                {
                    SharedFileFilters = ["reviewed"],
                    FileExtensionAllowlist = [],
                    FileNameExclusionRegex = [],
                    FolderExclusionRegex = []
                }
            };
            using var filterStore = new SharedFilterStoreFixture();
            using var lists = new SharedFileFilterService(config, Mock.Of<IOperationalIssueReporter>(), NullLogger<SharedFileFilterService>.Instance, filterStore.Scopes);
            await lists.RefreshAsync(default, directory.FullName);
            var torrent = new TorrentInfo
            {
                Hash = "legacy-shared",
                ClientInstanceId = "qBit",
                AddedOn = 1,
                EndpointBinding = new string('A', 64),
                Name = "Movie",
                Category = "movies",
                Tags = "",
                State = "downloading",
                Progress = 0,
                AmountLeft = 20,
                SavePath = "/downloads",
                ContentPath = "/downloads/Movie",
                ReportedDownloadPath = ""
            };
            var file = new TorrentFileRecord { Index = 1, Name = "Movie/Extras/sample.mkv", Size = 10, Priority = 6 };
            var media = new TorrentFileRecord { Index = 0, Name = "Movie/video.mkv", Size = 10, Priority = 1 };
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("qBit", "qbittorrent"));
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("v4.2.5");
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([media, file]);
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
            config.TorrentClients["qBit"] = new() { Host = "127.0.0.1", Port = 10003 };
            using var registered = new RegisteredTorrentClient(new LegacyPriorityEndpoint(torrent, () => [media, file], client.Object));
            torrent.EndpointBinding = registered.EndpointBinding;
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(x => x.GetClient(torrent.ClientInstanceId)).Returns(registered);
            client.Setup(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object,
                _db, config, new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, sharedFilters: lists);
            var apply = typeof(TorrentProcessor).GetMethod("ApplyFileFilterAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Task Apply() => (Task)apply.Invoke(processor, [torrent, arr, registered, false, CancellationToken.None, null])!;
            await Apply();
            SharedFileFilterPriorities.Read(_db, torrent).Entries.Should().ContainSingle();
            file.Name = "Movie/Extras/.unwanted/sample.mkv";
            file.Priority = 0;
            await SharedStorageGuard.RecoverProjectionClaimsAsync(_db, config, registry.Object, Mock.Of<IOperationalIssueReporter>(), default);
            await Apply();
            SharedFileFilterPriorities.Read(_db, torrent).Entries.Should().ContainSingle();
            client.Verify(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), 6, It.IsAny<CancellationToken>()), Times.Never());

            await File.WriteAllTextAsync(path, "# rule removed");
            await lists.RefreshAsync(default, directory.FullName);
            await Apply();
            client.Verify(c => c.SetFilePriorityAsync(torrent.Hash, It.Is<int[]>(ids => ids.SequenceEqual(new[] { 1 })), 6,
                It.IsAny<CancellationToken>()), Times.Once());
            SharedFileFilterPriorities.Read(_db, torrent).Entries.Should().BeEmpty();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SharedExclusions_CannotAuthorizeTorrentDeletionAndRestoreOwnedPrioritiesAfterRefresh()
    {
        var directory = TestPaths.CreateTempSubdirectory("torrentarr-shared-exclusions-").FullName;
        try
        {
            var path = Path.Combine(directory, "reviewed.txt");
            await File.WriteAllTextAsync(path, @"\.mkv$");
            var config = new TorrentarrConfig();
            config.Settings.SharedFileFilters = [new() { Name = "reviewed", Source = "reviewed.txt" }];
            var arr = new ArrInstanceConfig
            {
                Torrent = new()
                {
                    SharedFileFilters = ["reviewed"],
                    FolderExclusionRegex = [],
                    FileNameExclusionRegex = [],
                    FileExtensionAllowlist = []
                }
            };
            using var filterStore = new SharedFilterStoreFixture();
            using var lists = new SharedFileFilterService(config, new Mock<IOperationalIssueReporter>().Object,
                NullLogger<SharedFileFilterService>.Instance, filterStore.Scopes);
            await lists.RefreshAsync(default, directory);
            var torrent = new TorrentInfo { Hash = "shared", ClientInstanceId = "qBit", AddedOn = 1, Name = "Movie" };
            var file = new TorrentFileRecord { Index = 0, Name = "Movie/video.mkv", Priority = 1 };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([file]);
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            client.Setup(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
                new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
                seedingService: seeding.Object, sharedFilters: lists);
            var apply = typeof(TorrentProcessor).GetMethod("ApplyFileFilterAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)apply.Invoke(processor, [torrent, arr, client.Object, false, CancellationToken.None, null])!;
            client.Verify(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), 0, It.IsAny<CancellationToken>()), Times.Once);
            seeding.Verify(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), "file filtering", It.IsAny<CancellationToken>()),
                Times.Exactly(3)); // Initial assessment, receipt preparation, and final protection check.
            SharedFileFilterPriorities.Read(_db, torrent).Entries.Should().ContainSingle();

            file.Priority = 0;
            await File.WriteAllTextAsync(path, "# removed after review");
            await lists.RefreshAsync(default, directory);
            await (Task)apply.Invoke(processor, [torrent, arr, client.Object, false, CancellationToken.None, null])!;
            client.Verify(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), 1, It.IsAny<CancellationToken>()), Times.Once);
            SharedFileFilterPriorities.Read(_db, torrent).Entries.Should().BeEmpty();

            // Completed eligible media remains importable alongside a shared-only excluded extra.
            await File.WriteAllTextAsync(path, @"\.exe$");
            await lists.RefreshAsync(default, directory);
            torrent.SavePath = directory;
            torrent.ContentPath = Path.Combine(directory, "Movie");
            Directory.CreateDirectory(torrent.ContentPath);
            await File.WriteAllTextAsync(Path.Combine(torrent.ContentPath, "video.mkv"), "media");
            var extraPath = Path.Combine(torrent.ContentPath, "extra.exe");
            await File.WriteAllTextAsync(extraPath, "extra");
            file.Priority = 1;
            var extra = new TorrentFileRecord { Index = 1, Name = "Movie/extra.exe", Priority = 1 };
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([file, extra]);
            arr.Torrent.AutoDelete = true;
            var task = (Task)apply.Invoke(processor, [torrent, arr, client.Object, true, CancellationToken.None, null])!;
            await task;
            var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
            result.GetType().GetProperty("Ready")!.GetValue(result).Should().Be(true);
            result.GetType().GetProperty("Deleted")!.GetValue(result).Should().Be(false);
            File.Exists(extraPath).Should().BeTrue();
            seeding.Verify(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), "file filtering", It.IsAny<CancellationToken>()), Times.Exactly(7));
        }
        finally { Directory.Delete(directory, true); }
    }

    // ── Constructor ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false, "tracker-after-claim")]
    [InlineData(false, "ratio-after-proof")]
    [InlineData(false, "seed-after-proof")]
    [InlineData(false, "readded-after-proof")]
    [InlineData(false, "unchanged")]
    [InlineData(true, "tracker-after-claim")]
    [InlineData(true, "ratio-after-proof")]
    [InlineData(true, "seed-after-proof")]
    [InlineData(true, "readded-after-proof")]
    [InlineData(true, "competing-check")]
    [InlineData(true, "superseded-claim")]
    [InlineData(true, "dependency-after-claim")]
    [InlineData(true, "sqlite-after-claim")]
    [InlineData(true, "unchanged")]
    public async Task ProcessorInterruptionRechecksHnrAfterDurableAdmission(bool recheck, string scenario)
    {
        var config = new TorrentarrConfig(); config.Settings.Tagless = true;
        config.TorrentClients["client"] = new()
        {
            Host = "fixture",
            ManagedCategories = ["movies"],
            CategorySeeding = new() { RemoveTorrent = -1 },
            Trackers = [new() { Uri = "https://protected.example", Protection = new() { Enabled = true, CompletionMode = "time", MinimumSeedHours = 48 } }]
        };
        var torrent = new TorrentInfo
        {
            Hash = "state-command-fixture",
            ClientInstanceId = "client",
            Name = "Fixture",
            Category = recheck ? config.Settings.RecheckCategory : "movies",
            State = "uploading",
            Tags = "",
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            DownloadSpeed = 0,
            Downloaded = 4,
            Size = 4,
            TotalSize = 4,
            Ratio = 2,
            SeedingTime = 3600,
            AddedOn = 1,
            CompletionOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
            LastActivity = 1,
            IsPrivate = false,
            SavePath = "/downloads",
            ContentPath = "/downloads/fixture.mkv"
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, config, registry.Object);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding);
        var trackers = new List<TorrentTracker> { new() { Url = "https://public.example/announce", Status = 2 } };
        var changed = false;
        var checking = false;
        string? superseded = null;
        var recoveryKey = MaintenancePersistence.Key("client", torrent.Hash, "recovery:ExplicitRecheck");
        TorrentInfo Snapshot()
        {
            var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentInfo>(Newtonsoft.Json.JsonConvert.SerializeObject(torrent))!;
            copy.ClientInstanceId = torrent.ClientInstanceId;
            copy.EndpointBinding = torrent.EndpointBinding;
            return copy;
        }
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (recheck && !changed && scenario is "dependency-after-claim" or "sqlite-after-claim" && MaintenanceRecovery.HasPendingRecheck(_db, torrent))
            {
                changed = true;
                throw scenario == "sqlite-after-claim"
                    ? new SqliteWriteBusyException("fixture verification", new Microsoft.Data.Sqlite.SqliteException("busy", 5))
                    : new HttpRequestException("fresh dependency unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);
            }
            return checking ? [Snapshot(), new() { Hash = "other", State = "checkingUP", ClientInstanceId = "client", AddedOn = 1 }] : [Snapshot()];
        });
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (!changed && (recheck ? MaintenanceRecovery.HasPendingRecheck(_db, torrent) : TorrentStateCommands.PendingCommand(_db, torrent) != null))
            {
                changed = true;
                switch (scenario)
                {
                    case "tracker-after-claim": trackers.Add(new() { Url = "https://protected.example/announce", Status = 4, Msg = "connection timed out" }); break;
                    case "ratio-after-proof": torrent.Ratio = .1; break;
                    case "seed-after-proof": torrent.SeedingTime = 0; break;
                    case "readded-after-proof": torrent.AddedOn++; break;
                    case "competing-check": checking = true; break;
                    case "superseded-claim":
                        var newer = MaintenanceRecovery.Read(_db, torrent, "ExplicitRecheck");
                        newer.Attempts++;
                        MaintenancePersistence.Write(_db, recoveryKey, newer);
                        superseded = Newtonsoft.Json.JsonConvert.SerializeObject(newer);
                        break;
                }
            }
            return trackers;
        });
        client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        if (recheck)
        {
            if (scenario == "dependency-after-claim") await Assert.ThrowsAsync<HttpRequestException>(() => processor.ProcessTorrentAsync(torrent.Hash));
            else if (scenario is "sqlite-after-claim" or "superseded-claim")
            {
                var deferred = await Assert.ThrowsAsync<TorrentProcessingDeferredException>(() => processor.ProcessTorrentAsync(torrent.Hash));
                deferred.ClientIds.Should().BeEquivalentTo(["client"]); deferred.RetiredClientIds.Should().BeEmpty();
            }
            else await processor.ProcessTorrentAsync(torrent.Hash);
        }
        else
        {
            var pause = typeof(TorrentProcessor).GetMethod("PauseForSeedingLimitsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)pause.Invoke(processor, [client.Object, Snapshot(), CancellationToken.None])!;
        }
        var allowed = scenario == "unchanged";
        changed.Should().BeTrue("the tracker evidence must be acquired after the durable admission");
        client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), !recheck && allowed ? Times.Once() : Times.Never());
        client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), recheck && allowed ? Times.Once() : Times.Never());
        if (recheck)
        {
            var raw = _db.MaintenanceState.AsNoTracking().Where(row => row.Key == recoveryKey).Select(row => row.Data).SingleOrDefault();
            if (allowed) Newtonsoft.Json.JsonConvert.DeserializeObject<RecoveryIncident>(raw!)!.Stage.Should().Be("requested");
            else if (superseded != null) raw.Should().Be(superseded);
            else raw.Should().BeNull("known-unsent rejection restores the previous absent recovery receipt");
        }
        else
        {
            var raw = _db.MaintenanceState.AsNoTracking().Single(row => row.Key == MaintenancePersistence.Key("client", torrent.Hash, "state-command")).Data;
            Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(raw)!.Stage.Should().Be(allowed ? "awaiting-observation" : "not-dispatched");
            MaintenancePersistence.Read<PauseAttribution>(_db, MaintenancePersistence.Key("client", torrent.Hash, "routine-pause")).Owned.Should().Be(allowed);
        }
    }

    [Fact]
    public async Task RoutinePause_RequiresHnrService()
    {
        var torrent = new TorrentInfo { ClientInstanceId = "qBit", Hash = "hash", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, State = "uploading", IsPrivate = true };
        var client = new Mock<Torrentarr.Core.Interfaces.ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var processor = CreateProcessor();
        var method = typeof(TorrentProcessor).GetMethod("MayPauseAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        (await (Task<bool>)method.Invoke(processor, [client.Object, torrent, CancellationToken.None])!).Should().BeFalse();
    }

    [Theory]
    [InlineData("http503", 1)]
    [InlineData("timeout", 1)]
    [InlineData("http503", 2)]
    public async Task CategoryImportRereadFailureRetainsProcessingIssueAndContinuesSibling(string failure, int failedRead)
    {
        const string id = "client", category = "movies";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients[id] = new() { Host = "fixture", MatchSubcategories = false };
        config.ArrInstances["Radarr"] = new() { Category = category, Type = "radarr" };
        var added = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        TorrentInfo Item(string hash, string state) => new()
        {
            Hash = hash,
            Name = hash,
            ClientInstanceId = id,
            Category = category,
            State = state,
            AddedOn = added,
            CompletionOn = added + 120,
            Progress = 1,
            AmountLeft = 0,
            EndpointBinding = new string('A', 64),
            Tags = "",
            SavePath = "/fixture",
            ContentPath = "/fixture/" + hash
        };
        var affected = Item("affected", "uploading");
        var sibling = Item("sibling", "checkingUP");
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(category, null, It.IsAny<CancellationToken>())).ReturnsAsync([affected, sibling]);
        client.Setup(c => c.GetTorrentFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentFileRecord { Name = "movie.mkv", Index = 0, Priority = 1, Size = 1, Progress = 1 }]);
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => hash == affected.Hash ? affected : sibling);
        Exception error = failure == "http503"
            ? new HttpRequestException("fixture unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable)
            : new TimeoutException("fixture timeout");
        var reads = 0;
        var recovered = false;
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).Returns(() =>
        {
            if (recovered) return Task.FromResult(new List<TorrentInfo>());
            return ++reads == failedRead ? Task.FromException<List<TorrentInfo>>(error) : Task.FromResult(new List<TorrentInfo> { affected, sibling });
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [id] = client.Object });
        registry.Setup(r => r.GetClient(id)).Returns(client.Object);
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), issues: issues.Object);

        var caught = await Record.ExceptionAsync(() => processor.ProcessTorrentsAsync(category));
        reads.Should().Be(failedRead);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && (r.SubjectId == affected.Hash
            || r.SubjectType == "category")), It.IsAny<CancellationToken>()), Times.Never);
        caught.Should().BeAssignableTo<AggregateException>().Which.Flatten().InnerExceptions.Should().Contain(error);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.ClientInstance == id
            && r.SubjectId == affected.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == sibling.Hash), It.IsAny<CancellationToken>()), Times.Once);

        // A successful full native reread proving absence is different: stale category observation can recover.
        recovered = true;
        await processor.ProcessTorrentsAsync(category);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == affected.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ImportDecision_IsVisibleAtInformation_WhenTorrentIsMissing()
    {
        var logger = new ActivityLogger<TorrentProcessor>();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit-test")).Returns(client.Object);
        var processor = new TorrentProcessor(logger, registry.Object, _db, new(), new TorrentCacheService(NullLogger<TorrentCacheService>.Instance));
        (await processor.IsReadyForImportAsync("missing", "qBit-test")).Should().BeFalse();
        logger.Messages.Should().Contain(m => m.Contains("Import deferred") && m.Contains("missing") && m.Contains("qBit-test"));
    }

    [Fact]
    public void Constructor_WithDefaultConfig_DoesNotThrow()
    {
        var act = () => CreateProcessor();

        act.Should().NotThrow();
    }

    [Fact]
    public void Constructor_SpecialCategoriesComputedFromConfig()
    {
        var config = new TorrentarrConfig();
        config.Settings.FailedCategory = "failed";
        config.Settings.RecheckCategory = "recheck";

        // Construction must succeed regardless of the category values.
        var act = () => CreateProcessor(config);

        act.Should().NotThrow();
    }

    // ── ProcessTorrentsAsync – no clients ─────────────────────────────────────

    [Fact]
    public async Task ProcessTorrentsAsync_NoQBitClients_ReportsUnavailable()
    {
        var svc = CreateProcessor();

        var act = async () => await svc.ProcessTorrentsAsync("radarr-hd");

        await act.Should().ThrowAsync<TorrentProcessingUnavailableException>();
    }

    [Fact]
    public async Task ExpeditedInventoryUnavailableCarriesOnlyRequestedConfiguredClient()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["requested"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        config.TorrentClients["other"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        config.TorrentClients["foreign-category"] = new() { Host = "fixture", ManagedCategories = ["tv"] };
        var processor = CreateProcessor(config);
        var unavailable = (await FluentActions.Awaiting(() => processor.ProcessDeferredTorrentsAsync("movies",
            new HashSet<string> { "requested", "foreign-category" })).Should().ThrowAsync<TorrentProcessingUnavailableException>()).Which;
        unavailable.UnavailableClientIds.Should().Equal("requested");
    }

    [Theory]
    [InlineData("Other", false)]
    [InlineData("movies", false)]
    [InlineData("Movies/Child", true)]
    [InlineData("Movies", true)]
    public async Task FilteredInventoryNeverProcessesForeignOwnerAndWithholdsInvalidClient(string secondCategory, bool validResponse)
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["bad"] = new() { Host = "fixture-bad" };
        config.TorrentClients["good"] = new() { Host = "fixture-good" };
        config.ArrInstances["Radarr"] = new() { Category = "Movies" };
        config.ArrInstances["Other"] = new() { Category = "Other" };
        var old = new TorrentInfo
        {
            Hash = "foreign",
            Category = "Movies",
            ClientInstanceId = "bad",
            AddedOn = 1,
            State = "metaDL",
            ObservedAtUnixSeconds = 100,
            AmountLeft = 0
        };
        Assert.Equal(160, DownloadStallTracker.ObserveDeadline(_db, config.GetTorrentClient("bad"), old, 100, 0, 60, additional: true));
        var input = new TorrentInfo { Hash = "target", Category = "Movies", ClientInstanceId = "bad", State = "checkingUP", AddedOn = 1 };
        var foreign = new TorrentInfo
        {
            Hash = old.Hash,
            Category = secondCategory,
            ClientInstanceId = "bad",
            AddedOn = 2,
            State = "checkingUP"
        };
        var good = new TorrentInfo { Hash = "healthy", Category = "Movies", ClientInstanceId = "good", State = "checkingUP", AddedOn = 1 };
        var badClient = new Mock<ITorrentClient>();
        badClient.Setup(c => c.GetTorrentsAsync("Movies", null, It.IsAny<CancellationToken>())).ReturnsAsync([input, foreign]);
        var goodClient = new Mock<ITorrentClient>();
        goodClient.Setup(c => c.GetTorrentsAsync("Movies", null, It.IsAny<CancellationToken>())).ReturnsAsync([good]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["bad"] = badClient.Object, ["good"] = goodClient.Object });
        registry.Setup(r => r.GetClient("bad")).Returns(badClient.Object);
        registry.Setup(r => r.GetClient("good")).Returns(goodClient.Object);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance));

        if (validResponse) await processor.ProcessTorrentsAsync("Movies");
        else
            await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("Movies")).Should().ThrowAsync<AggregateException>();

        var expected = !validResponse ? new[] { "healthy" } : secondCategory == "Movies"
            ? new[] { "target", "foreign", "healthy" } : new[] { "target", "healthy" };
        (await _db.TorrentLibrary.Select(t => t.Hash).ToListAsync()).Should().BeEquivalentTo(expected);
        if (!validResponse)
        {
            Assert.Equal(160, _db.TorrentTimers.AsNoTracking().Single(t => t.Hash == "FOREIGN" && t.AddedOn == 1
                && t.Kind == PersistedTorrentTimers.MetadataObservation).ExpiresAtUtc);
            badClient.Verify(c => c.GetTorrentsAsync(null, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        badClient.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        badClient.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        badClient.Verify(c => c.SetFilePriorityAsync(It.IsAny<string>(), It.IsAny<int[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PartialClientOutage_ProcessesHealthyInventoryWithoutReportingOverallSuccess()
    {
        var config = new TorrentarrConfig(); config.Settings.Tagless = true;
        config.TorrentClients["qBit-good"] = new() { Host = "fixture", ManagedCategories = ["autobrr"] };
        config.TorrentClients["qBit-missing"] = new() { Host = "fixture", ManagedCategories = ["autobrr"] };
        var torrent = new TorrentInfo { Hash = "healthy", ClientInstanceId = "qBit-good", Category = "autobrr", State = "checkingUP" };
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit-good", new StubQBittorrentClient(torrent));
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance));
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("autobrr"))
            .Should().ThrowAsync<TorrentProcessingUnavailableException>().WithMessage("*qBit-missing*");
        (await _db.TorrentLibrary.SingleAsync()).Hash.Should().Be("healthy");
    }

    [Fact]
    public async Task FailedClientReadDoesNotStarveHealthyClientOrEraseOldEvidence()
    {
        var path = Directory.CreateTempSubdirectory("torrentarr-stall-interruption-").FullName;
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(path, "test.db")};Pooling=False").Options;
            using var db = new TorrentarrDbContext(options);
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            using var writer = new TorrentarrDbContext(options);
            var now = DateTimeOffset.UtcNow;
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            var first = now.ToUnixTimeSeconds();
            var config = new TorrentarrConfig(); config.Settings.Tagless = true;
            config.TorrentClients["bad"] = new() { Host = "fixture-bad", ManagedCategories = ["autobrr"] };
            config.TorrentClients["good"] = new() { Host = "fixture-good", ManagedCategories = ["autobrr"] };
            var interrupted = new TorrentInfo
            {
                Hash = "interrupted",
                ClientInstanceId = "bad",
                Category = "autobrr",
                State = "metaDL",
                AmountLeft = 0,
                AddedOn = first - 3600,
                ObservedAtUnixSeconds = first
            };
            var good = new TorrentInfo { Hash = "healthy", ClientInstanceId = "good", Category = "autobrr", State = "checkingUP" };
            var badCfg = config.GetTorrentClient("bad");
            Assert.Equal(first + 60, DownloadStallTracker.ObserveDeadline(db, badCfg, interrupted, first, 0, 60, additional: true));
            using var held = writer.Database.BeginTransaction();
            writer.Database.ExecuteSqlRaw("UPDATE torrentarr_timers SET ObservedAtUtc=ObservedAtUtc");
            now = now.AddSeconds(30);
            var bad = new Mock<ITorrentClient>();
            bad.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("synthetic read interruption"));
            var healthy = new Mock<ITorrentClient>();
            healthy.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => { held.Commit(); return [good]; });
            healthy.Setup(c => c.GetTorrentFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            healthy.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["bad"] = bad.Object, ["good"] = healthy.Object });
            registry.Setup(r => r.GetClient("good")).Returns(healthy.Object);
            TorrentProcessor Processor(TorrentarrDbContext context) => new(NullLogger<TorrentProcessor>.Instance, registry.Object, context, config,
                new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), clock: clock.Object);
            await Assert.ThrowsAsync<AggregateException>(() => Processor(db).ProcessTorrentsAsync("autobrr"));
            (await db.TorrentLibrary.SingleAsync()).Hash.Should().Be("healthy");
            healthy.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);

            // A failed read never writes an interruption receipt; time remains in the database.
            Assert.Empty(Directory.GetFiles(path, "*.pending", SearchOption.AllDirectories));
            using var reopened = new TorrentarrDbContext(options);
            now = now.AddSeconds(35);
            interrupted.ObservedAtUnixSeconds = now.ToUnixTimeSeconds();
            Assert.Equal(first + 60, DownloadStallTracker.ObserveDeadline(reopened, badCfg, interrupted, now.ToUnixTimeSeconds(), 0, 60, additional: true));
            bad.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([interrupted]);
            var read = typeof(TorrentProcessor).GetMethod("ReadClientTorrentsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.Single(await (Task<List<TorrentInfo>>)read.Invoke(Processor(reopened),
                ["bad", bad.Object, "autobrr", new List<Exception>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), CancellationToken.None])!);
            Assert.Empty(Directory.GetFiles(path, "*.pending", SearchOption.AllDirectories));
            now = now.AddSeconds(1);
            interrupted.ObservedAtUnixSeconds = now.ToUnixTimeSeconds();
            Assert.Equal(first + 60, DownloadStallTracker.ObserveDeadline(reopened, badCfg, interrupted, now.ToUnixTimeSeconds(), 0, 60, additional: true));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public async Task BusyObservedIneligibilityRetainsPendingReceiptUntilFreshEvidence()
    {
        var path = Directory.CreateTempSubdirectory("torrentarr-stall-ineligible-").FullName;
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(path, "test.db")};Pooling=False").Options;
            using var db = new TorrentarrDbContext(options);
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            using var writer = new TorrentarrDbContext(options);
            var now = DateTimeOffset.UtcNow;
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            var first = now.ToUnixTimeSeconds();
            var config = new TorrentarrConfig(); config.Settings.Tagless = true;
            config.TorrentClients["bad"] = new() { Host = "fixture", ManagedCategories = ["tv"] };
            config.ArrInstances["Sonarr"] = new ArrInstanceConfig { Category = "tv", Type = "sonarr" };
            config.ArrInstances["Sonarr"].Torrent.StalledDelay = -1;
            var torrent = new TorrentInfo
            {
                Hash = "interrupted",
                ClientInstanceId = "bad",
                Category = "tv",
                State = "metaDL",
                AmountLeft = 0,
                AddedOn = first - 3600,
                ObservedAtUnixSeconds = first
            };
            var clientConfig = config.GetTorrentClient("bad");
            Assert.Equal(first + 60, DownloadStallTracker.ObserveDeadline(db, clientConfig, torrent, first, 0, 60, additional: true));
            var baseDeadline = DownloadStallTracker.ObserveDeadline(db, clientConfig, torrent, first, 0, 60, additional: false);
            Assert.NotNull(baseDeadline);
            using var held = writer.Database.BeginTransaction();
            writer.Database.ExecuteSqlRaw("UPDATE torrentarr_timers SET ObservedAtUtc=ObservedAtUtc");
            now = now.AddSeconds(30);
            torrent.ObservedAtUnixSeconds = now.ToUnixTimeSeconds();
            torrent.State = "checkingDL"; // A positive interruption must survive write contention.
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, new Mock<ITorrentClientRegistry>().Object,
                db, config, new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), clock: clock.Object);
            var process = typeof(TorrentProcessor).GetMethod("ProcessSingleTorrentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await Assert.ThrowsAsync<SqliteWriteBusyException>(async () =>
                await (Task)process.Invoke(processor, [torrent, "tv", new TorrentProcessingStats(), CancellationToken.None, null])!);
            held.Commit();
            Assert.NotEmpty(Directory.GetFiles(path, "*.pending", SearchOption.AllDirectories));

            using var reopened = new TorrentarrDbContext(options);
            now = now.AddSeconds(35);
            torrent.ObservedAtUnixSeconds = now.ToUnixTimeSeconds();
            torrent.State = "metaDL";
            Assert.Null(DownloadStallTracker.ObserveDeadline(reopened, clientConfig, torrent, now.ToUnixTimeSeconds(), 0, 60, additional: true));
            Assert.True(await PendingAdditionalStallReset.FlushAsync(reopened, "bad", default, NullLogger<TorrentProcessor>.Instance, null));
            Assert.Empty(Directory.GetFiles(path, "*.pending", SearchOption.AllDirectories));
            Assert.Equal(0, reopened.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
            Assert.Equal(now.ToUnixTimeSeconds() + 60, DownloadStallTracker.ObserveDeadline(reopened, clientConfig, torrent, now.ToUnixTimeSeconds(), 0, 60, additional: true));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public async Task QueuedUploadPauseRefusalRetainsProcessingIssueUntilFreshAcceptedRequest()
    {
        const string id = "client", category = "standalone", hash = "queued";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = [category] };
        var torrent = new TorrentInfo
        {
            Hash = hash,
            Name = "synthetic",
            ClientInstanceId = id,
            Category = category,
            State = "queuedUP",
            AddedOn = 1,
            Progress = .5,
            AmountLeft = 100,
            Tags = "",
            IsPrivate = false,
            SavePath = "/fixture",
            ContentPath = "/fixture/data"
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var pauseAccepted = false;
        client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (pauseAccepted) return true;
            FailureObservation.Record(FailureDiagnostics.Create("torrent client", "pause", "http-rejected", 403));
            pauseAccepted = true;
            return false;
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [id] = client.Object });
        registry.Setup(r => r.GetClient(id)).Returns(client.Object);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.ShouldRemoveTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, issues: issues.Object);
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category)).Should().ThrowAsync<AggregateException>();
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        await processor.ProcessTorrentsAsync(category);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, "", false, false, "none", 1)]
    [InlineData(false, "", false, false, "none", 0)]
    [InlineData(true, TorrentInfo.ManualIgnoreTag, false, false, "none", 0)]
    [InlineData(true, TorrentTags.FreeSpacePaused, false, false, "none", 0)]
    [InlineData(true, "", true, false, "none", 0)]
    [InlineData(true, "", false, true, "none", 0)]
    [InlineData(true, "", false, false, "cooldown", 0)]
    [InlineData(true, "", false, false, "native", 0)]
    [InlineData(true, "", false, false, "clear", 1)]
    [InlineData(true, "", false, false, "refused", 1)]
    [InlineData(true, "", false, false, "uncertain", 1)]
    public async Task ManualDownloadResumeObeysCurrentPolicyAndProtection(bool enabled, string tags,
        bool allocated, bool changedEndpoint, string protection, int calls)
    {
        const string name = "qBit-good";
        const string category = "autobrr";
        var config = new TorrentarrConfig(); config.Settings.Tagless = true;
        config.TorrentClients[name] = new() { AutoResume = enabled, Host = "fixture", ManagedCategories = [category] };
        if (allocated) config.TorrentClients[name].FreeSpace.Add(new() { Enabled = true });
        var addedOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        var state = "pausedDL";
        TorrentInfo Row(string endpoint) => new()
        {
            Hash = "manual",
            Name = "manual",
            ClientInstanceId = name,
            Category = category,
            State = state,
            AddedOn = addedOn,
            Progress = 0.5,
            AmountLeft = 100,
            SavePath = "/downloads",
            ContentPath = "/downloads/manual.bin",
            ReportedDownloadPath = "",
            Tags = tags,
            EndpointBinding = endpoint == "verified" ? new string('A', 64) : new string('B', 64)
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync("manual", It.IsAny<CancellationToken>())).ReturnsAsync(() => Row(changedEndpoint ? "new" : "verified"));
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [Row(changedEndpoint ? "new" : "verified")]);
        client.Setup(c => c.GetTorrentsAsync(category, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [Row("verified")]);
        client.Setup(c => c.GetTorrentAsync("manual", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Row(changedEndpoint ? "new" : "verified"));
        var fail = protection is "refused" or "uncertain";
        var resumed = false;
        client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (fail && !resumed)
                FailureObservation.Record(FailureDiagnostics.Create("torrent client", "resume",
                    protection == "uncertain" ? "timeout" : "http-rejected", protection == "uncertain" ? null : 403));
            return !fail || resumed;
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(name)).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [name] = client.Object });
        var seeding = new Mock<ISeedingService>();
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentTracker { Url = "https://tracker.invalid/announce", Tier = 0,
                MinAnnounce = protection == "cooldown" ? DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds() : null }]);
        seeding.Setup(s => s.GetProtectionDecisions(It.IsAny<TorrentInfo>(), It.IsAny<IReadOnlyList<TorrentTracker>>(), false))
            .Returns([new ProtectionDecision { NativeStopLimitRisk = protection == "native" }]);
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: protection is "none" or "refused" or "uncertain" ? null : seeding.Object, issues: issues.Object);

        if (fail)
        {
            await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category)).Should().ThrowAsync<AggregateException>();
            issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == "manual"), It.IsAny<CancellationToken>()), Times.Once);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        }
        else await processor.ProcessTorrentsAsync(category);

        client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(calls));
        if (protection == "refused")
        {
            resumed = true;
            await processor.ProcessTorrentsAsync(category);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == "manual"), It.IsAny<CancellationToken>()), Times.Once);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Once);
            client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
        else if (protection == "uncertain")
        {
            await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category)).Should().ThrowAsync<TorrentProcessingDeferredException>();
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
            state = "downloading"; // Native read now positively verifies the earlier unknown outcome.
            await processor.ProcessTorrentsAsync(category);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == "manual"), It.IsAny<CancellationToken>()), Times.Once);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Once);
            client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Fact]
    public async Task TrackerDeadlineIsReportedOncePerClientAcrossProcessingAndSeeding()
    {
        const string category = "autobrr";
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        var registry = new Mock<ITorrentClientRegistry>();
        var clients = new Dictionary<string, ITorrentClient>(StringComparer.OrdinalIgnoreCase);
        Mock<ITorrentClient> AddClient(string name, params string[] hashes)
        {
            config.TorrentClients[name] = new() { Host = "fixture", ManagedCategories = [category] };
            var torrents = hashes.Select(hash => new TorrentInfo
            {
                Hash = hash,
                Name = hash,
                Category = category,
                ClientInstanceId = name,
                State = "uploading",
                Progress = 1,
                AmountLeft = 0,
                UploadSpeed = 0,
                IsPrivate = true,
                AddedOn = 1
            }).ToList();
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(torrents);
            client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            clients.Add(name, client.Object);
            registry.Setup(r => r.GetClient(name)).Returns(client.Object);
            return client;
        }

        static DependencyHttpException Deadline(string detail) =>
            new(FailureDiagnostics.Create("qBittorrent", "read torrent trackers", "timeout", transport: detail));

        var first = Deadline("first actual tracker deadline");
        var deferred = Deadline("subsequent deferred tracker reads");
        var other = Deadline("second client's actual tracker deadline");
        var unrelated = new IOException("unrelated processing failure");
        var slow = AddClient("slow", "first", "deferred-1", "deferred-2", "unrelated");
        slow.Setup(c => c.GetTorrentTrackersAsync("first", It.IsAny<CancellationToken>()))
            .ThrowsAsync(first);
        slow.Setup(c => c.GetTorrentTrackersAsync(It.Is<string>(hash => hash.StartsWith("deferred-")), It.IsAny<CancellationToken>()))
            .ThrowsAsync(deferred);
        slow.Setup(c => c.GetTorrentTrackersAsync("unrelated", It.IsAny<CancellationToken>())).ThrowsAsync(unrelated);
        var second = AddClient("another-slow", "other");
        second.Setup(c => c.GetTorrentTrackersAsync("other", It.IsAny<CancellationToken>())).ThrowsAsync(other);
        var healthy = AddClient("healthy", "healthy");
        registry.Setup(r => r.GetAllClients()).Returns(clients);

        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, config, registry.Object);
        var reporter = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding, issues: reporter.Object);
        var aggregate = (await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync(category))
            .Should().ThrowAsync<AggregateException>()).Which.Flatten();
        aggregate.InnerExceptions.Count(e => ReferenceEquals(e, first)).Should().Be(1);
        aggregate.InnerExceptions.Count(e => ReferenceEquals(e, other)).Should().Be(1);
        aggregate.InnerExceptions.Count(e => e.Message.Contains(first.Message, StringComparison.Ordinal)).Should().Be(2);
        aggregate.InnerExceptions.Should().Contain(unrelated).And.NotContain(deferred);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(issue => issue.Code == "torrent.processing"
            && issue.SubjectType == "category" && issue.SubjectId == category),
            It.IsAny<CancellationToken>()), Times.Once);
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(issue => issue.Code == "torrent.processing"
            && issue.SubjectType == "category" && issue.SubjectId == category),
            It.IsAny<CancellationToken>()), Times.Never);
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(issue => issue.Code == "torrent.processing"
            && issue.SubjectType == "torrent" && issue.SubjectId == "deferred-1"),
            It.IsAny<CancellationToken>()), Times.Once);
        healthy.Verify(c => c.GetTorrentTrackersAsync("healthy", It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        slow.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NewConfigurationDefersScanUntilTheNextRevisionWithoutReportingFailure()
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["qBit"] = new() { Host = "fixture", ManagedCategories = ["autobrr"] };
        var torrent = new TorrentInfo { Hash = "fixture", Category = "autobrr", State = "checkingUP" };
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent));
        var reporter = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), issues: reporter.Object);

        using (config.BeginOperation())
        {
            config.Apply(config, config.Revision + 1);
            await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("autobrr"))
                .Should().ThrowAsync<ConfigurationBusyException>();
            reporter.VerifyNoOtherCalls();
        }

        await processor.ProcessTorrentsAsync("autobrr");
        reporter.Verify(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()), Times.Never);
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i =>
            i.Code == "torrent.processing" && i.SubjectId == "autobrr"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessTorrentsAsync_SpecialCategoryName_NoQBitClients_DoesNotThrow()
    {
        var config = new TorrentarrConfig();
        config.Settings.FailedCategory = "failed";

        var svc = CreateProcessor(config);

        // Special categories are handled by the host, regardless of client availability.
        var act = async () => await svc.ProcessTorrentsAsync("failed");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task ProcessSingleTorrentAsync_RecheckOnMissingOwningClient_DoesNotUseOtherInstance()
    {
        const string hash = "recheck-hash-0123456789abcdef0123456789abcdef";
        var config = new TorrentarrConfig();
        config.Settings.RecheckCategory = "recheck";

        var manager = new QBittorrentConnectionManager(
            NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit-seedbox", new QBittorrentClient("127.0.0.1", 1, "u", "p"));

        var processor = new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            manager,
            _db,
            config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance));

        var torrent = new TorrentInfo
        {
            Hash = hash,
            Name = "Needs Recheck",
            Category = "recheck",
            State = "uploading",
            QBitInstanceName = "qBit"
        };
        var stats = new TorrentProcessingStats();
        var method = typeof(TorrentProcessor).GetMethod(
            "ProcessSingleTorrentAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        var act = async () => await (Task)method.Invoke(processor, new object?[] { torrent, "recheck", stats, CancellationToken.None, null })!;

        await act.Should().NotThrowAsync();
        stats.Failed.Should().Be(0);
    }

    [Fact]
    public async Task ProcessTorrentsAsync_PreCancelledToken_PreservesCancellation()
    {
        var svc = CreateProcessor();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // No client → exits before any awaited work involving the token.
        var act = async () => await svc.ProcessTorrentsAsync("radarr-hd", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── ProcessSpecialCategoriesAsync ─────────────────────────────────────────

    [Fact]
    public async Task ProcessSpecialCategoriesAsync_DoesNotThrow()
    {
        // This method is now a no-op (handled by the Host orchestrator).
        var svc = CreateProcessor();

#pragma warning disable CS0618 // Intentionally testing the obsolete compatibility shim
        var act = async () => await svc.ProcessSpecialCategoriesAsync();
#pragma warning restore CS0618

        await act.Should().NotThrowAsync();
    }

    // ── ProcessTorrentAsync – no clients ──────────────────────────────────────

    [Fact]
    public async Task ProcessTorrentAsync_NoQBitClients_DoesNotThrow()
    {
        var svc = CreateProcessor();

        var act = async () => await svc.ProcessTorrentAsync("abc123def456");

        await act.Should().NotThrowAsync();
    }

    // ── IsReadyForImportAsync – no clients ────────────────────────────────────

    [Fact]
    public async Task IsReadyForImportAsync_NoQBitClients_ReturnsFalse()
    {
        var svc = CreateProcessor();

        var result = await svc.IsReadyForImportAsync("abc123def456");

        result.Should().BeFalse("no qBittorrent client registered means the torrent cannot be inspected");
    }

    // ── ImportTorrentAsync – no clients ───────────────────────────────────────

    [Fact]
    public async Task ImportTorrentAsync_NoQBitClients_DoesNotThrow()
    {
        var svc = CreateProcessor();

        var act = async () => await svc.ImportTorrentAsync("abc123def456");

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("autobrr", false, false, 0)]
    [InlineData("autobrr", true, false, 0)]
    [InlineData("unowned", true, false, 0)]
    [InlineData("media/anime", true, true, 0)]
    [InlineData("media/anime", true, true, null)]
    [InlineData("media/anime", true, true, 1)]
    [InlineData("media/anime", true, false, 0)]
    public async Task ImportEligibility_RequiresArrOwner(string category, bool hasImportService, bool owned, int? remainingBytes)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { ManagedCategories = ["autobrr"], MatchSubcategories = owned };
        config.ArrInstances["Sonarr"] = new() { Category = "media", Managed = false, SearchOnly = true };
        var torrent = new TorrentInfo
        {
            Hash = "eligibility",
            Category = category,
            QBitInstanceName = "qBit",
            Progress = 1,
            UploadSpeed = 0,
            State = "uploading",
            AddedOn = DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeSeconds(),
            CompletionOn = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeSeconds()
        };
        if (remainingBytes.HasValue) torrent.AmountLeft = remainingBytes.Value;
        _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "qBit", Category = category });
        await _db.SaveChangesAsync();
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent));
        var imports = new Mock<IArrImportService>();
        imports.Setup(i => i.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), "media", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImportResult { Success = true });
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            hasImportService ? imports.Object : null, issues: issues.Object);

        (await processor.IsReadyForImportAsync(torrent.Hash, "qBit")).Should().Be(owned && remainingBytes == 0);
        await processor.ImportTorrentAsync(torrent.Hash, "qBit");

        imports.Verify(i => i.TriggerImportAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            owned && remainingBytes == 0 ? Times.Once() : Times.Never());
        (await _db.TorrentLibrary.SingleAsync()).Imported.Should().BeFalse();
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.ownership"), It.IsAny<CancellationToken>()), Times.Never());
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.ownership" && r.SubjectId == torrent.Hash), It.IsAny<CancellationToken>()), Times.AtLeastOnce());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovalWarningsAfterRestart_ResolveOnlyAfterSuccessfulProcessing(bool processingFails)
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["qBit"] = new() { ManagedCategories = ["autobrr"] };
        var torrent = new TorrentInfo
        {
            Hash = "ignored",
            ClientInstanceId = "qBit",
            Category = "autobrr",
            State = "checkingUP",
            AddedOn = 1
        };
        _db.OperationalIssues.Add(new()
        {
            Code = "torrent.removal.RejectedByAllowlist",
            ClientInstance = "qBit",
            ArrInstance = "PreviousOwner",
            SubjectType = "torrent",
            SubjectId = torrent.Hash,
            Severity = "warning"
        });
        _db.OperationalIssues.AddRange(
            new OperationalIssue { Code = "torrent.removal.RejectedByAllowlist", ClientInstance = "other", ArrInstance = "PreviousOwner", SubjectType = "torrent", SubjectId = torrent.Hash, Severity = "warning" },
            new OperationalIssue { Code = "torrent.removal.RejectedByAllowlist", ClientInstance = "qBit", ArrInstance = "PreviousOwner", SubjectType = "torrent", SubjectId = "other-hash", Severity = "warning" });
        await _db.SaveChangesAsync();
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent));
        var issues = new Mock<IOperationalIssueReporter>();
        var seeding = new Mock<ISeedingService>();
        if (processingFails)
            seeding.Setup(s => s.ApplySeedingLimitsAsync(torrent, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("inspection failed"));
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: processingFails ? seeding.Object : null,
            issues: issues.Object);
        if (processingFails)
            await FluentActions.Awaiting(() => processor.ProcessTorrentAsync(torrent.Hash)).Should().ThrowAsync<IOException>();
        else
            await processor.ProcessTorrentAsync(torrent.Hash);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.removal.RejectedByAllowlist"
            && r.ArrInstance == "PreviousOwner" && r.SubjectId == torrent.Hash), It.IsAny<CancellationToken>()),
            processingFails ? Times.Never() : Times.Once());
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.removal.RejectedByAllowlist"
            && (r.ClientInstance == "other" || r.SubjectId == "other-hash")), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(true, "Radarr-fixture")]
    [InlineData(false, "")]
    public async Task RemovalWarningUsesConfiguredArrSectionNotNativeCategory(bool ownedByArr, string expectedArr)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { ManagedCategories = ownedByArr ? [] : ["native-category"] };
        if (ownedByArr) config.ArrInstances["Radarr-fixture"] = new() { Category = "native-category", Type = "radarr" };
        var torrent = new TorrentInfo
        {
            Hash = "blocked-removal",
            Name = "Fixture",
            Category = "native-category",
            State = "downloading",
            AmountLeft = 100,
            ClientInstanceId = "qBit",
            AddedOn = 1
        };
        var client = new StubQBittorrentClient(torrent);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.CanDeleteTorrentForIntentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.RejectedByAllowlist,
            It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(s => s.RemoveObservedTorrentAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.RejectedByAllowlist,
            It.IsAny<CancellationToken>())).ReturnsAsync(new SafeDeletionResult(false, true, 0, "Fixture removal refused"));
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
            _db, config, new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            seedingService: seeding.Object, safeDeletion: deletion.Object, issues: issues.Object);
        (await processor.DeleteTorrentFromClientAsync(client, torrent, true, CancellationToken.None,
            intent: TorrentRemovalIntent.RejectedByAllowlist)).Should().BeFalse();
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.removal.RejectedByAllowlist"
            && r.ArrInstance == expectedArr && r.ClientInstance == "qBit" && r.SubjectId == torrent.Hash
            && r.Evidence!.Removal!.Category == torrent.Category), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("ambiguous", false)]
    [InlineData("changed-category", false)]
    [InlineData("newer", false)]
    [InlineData("uncertain", false)]
    public async Task VerifiedRemovalDeferralClosesOnlyProvenLegacyCategoryIdentity(string scenario, bool resolves)
    {
        const string category = "Radarr-Legacy";
        const string code = "torrent.removal.RejectedByAllowlist";
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new();
        config.ArrInstances["Radarr-current"] = new() { Category = category, Type = "radarr" };
        if (scenario == "ambiguous") config.ArrInstances[category] = new() { Category = "another", Type = "radarr" };
        var torrent = new TorrentInfo
        {
            Hash = "verified-deferral",
            Name = "Fixture",
            Category = category,
            State = "downloading",
            AmountLeft = 100,
            ClientInstanceId = "qBit",
            AddedOn = 1,
            ObservedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        var prior = new OperationalIssue
        {
            Code = code,
            ArrInstance = category,
            ClientInstance = "qBit",
            SubjectType = "torrent",
            SubjectId = torrent.Hash,
            LastObserved = DateTimeOffset.FromUnixTimeSeconds(torrent.ObservedAtUnixSeconds).UtcDateTime.AddSeconds(scenario == "newer" ? 60 : -60),
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(Removal: new(torrent.Name,
                scenario == "changed-category" ? "another" : category, TorrentRemovalIntent.RejectedByAllowlist.ToString(), null, [])))
        };
        _db.OperationalIssues.Add(prior);
        await _db.SaveChangesAsync();

        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.RejectedByAllowlist, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([new(scenario == "uncertain" ? "torrent.changed" : "hnr.protected", "Fixture seeding obligation", "Keep seeding")]));
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
            _db, config, new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            seedingService: seeding.Object, issues: issues.Object);
        (await processor.DeleteTorrentFromClientAsync(new StubQBittorrentClient(torrent), torrent, true, CancellationToken.None,
            intent: TorrentRemovalIntent.RejectedByAllowlist, requireObservation: true)).Should().BeFalse();
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == code && r.ArrInstance == "Radarr-current"),
            It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == code && r.ArrInstance == category
            && r.ClientInstance == "qBit" && r.SubjectId == torrent.Hash), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            resolves ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task AbsentTorrentClearsBoundPendingAutoDeleteAcrossClientCaseAliasesOnly()
    {
        const string instance = "SeedBox";
        const string category = "movies";
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients[instance] = new() { Host = "fixture", ManagedCategories = [category] };
        config.TorrentClients["Other"] = new() { Host = "other", ManagedCategories = [category] };
        var present = new TorrentInfo { Hash = "still-present", Category = "other-category", AddedOn = 2, ClientInstanceId = instance };
        using var registered = new RegisteredTorrentClient(new ReconciliationInventoryClient(present));
        var binding = registered.EndpointBinding!;
        var wrongBinding = binding == new string('A', 64) ? new string('B', 64) : new string('A', 64);
        _db.TorrentLibrary.AddRange(
            new TorrentLibrary { Hash = "absent", QbitInstance = "seedbox", Category = category, TorrentAddedOn = 1, AutoDeletePendingAddedOn = 1, ClientEndpointBinding = binding },
            new TorrentLibrary { Hash = "wrong-endpoint", QbitInstance = "SEEDBOX", Category = category, TorrentAddedOn = 1, AutoDeletePendingAddedOn = 1, ClientEndpointBinding = wrongBinding },
            new TorrentLibrary { Hash = present.Hash, QbitInstance = "seedbox", Category = category, TorrentAddedOn = 1, AutoDeletePendingAddedOn = 1, ClientEndpointBinding = binding },
            new TorrentLibrary { Hash = "absent", QbitInstance = "Other", Category = category, TorrentAddedOn = 1, AutoDeletePendingAddedOn = 1, ClientEndpointBinding = binding });
        await _db.SaveChangesAsync();
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [instance] = registered });
        registry.Setup(r => r.GetClient(instance)).Returns(registered);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance));
        await processor.ProcessTorrentsAsync(category, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { instance });

        var rows = await _db.TorrentLibrary.AsNoTracking().ToListAsync();
        rows.Single(row => row.Hash == "absent" && row.QbitInstance == "seedbox").AutoDeletePendingAddedOn.Should().BeNull();
        rows.Where(row => row.Hash != "absent" || row.QbitInstance != "seedbox")
            .Should().OnlyContain(row => row.AutoDeletePendingAddedOn == 1);
    }

    private sealed class ReconciliationInventoryClient(TorrentInfo present) : QBittorrentClient("127.0.0.1", 1, "fixture", "fixture")
    {
        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null, CancellationToken cancellationToken = default)
            => Task.FromResult(category == null ? new List<TorrentInfo> { present } : []);
    }

    [Theory]
    [InlineData(true, "favorite, QBITRR-IGNORED")]
    [InlineData(false, "qBitrr-ignored")]
    [InlineData(false, "torrentarr-recovery-hold")]
    public async Task ExcludedTorrentIsSkippedBeforeTrackerAndSeedingActions(bool tagless, string tags)
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = tagless;
        config.TorrentClients["qBit"] = new() { ManagedCategories = ["autobrr"] };
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(new TorrentInfo
        {
            Hash = "ignored",
            QBitInstanceName = "qBit",
            Category = "autobrr",
            Tags = tags
        }));
        var issues = new Mock<IOperationalIssueReporter>();
        var seeding = new Mock<ISeedingService>(MockBehavior.Strict);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, issues: issues.Object);
        await processor.ProcessTorrentAsync("ignored");
        (await processor.IsReadyForImportAsync("ignored", "qBit")).Should().BeFalse();
        seeding.VerifyNoOtherCalls();
        issues.VerifyNoOtherCalls();
        (await _db.TorrentLibrary.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ImportTorrentAsync_DoesNotMarkImportedUntilArrConfirms(bool serviceAvailable, bool readded)
    {
        const string hash = "import-hash";
        const string instance = "qBit";
        var previousSubmission = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();
        var tempFile = Path.GetTempFileName();
        try
        {
            _db.TorrentLibrary.Add(new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
            {
                Hash = hash,
                Category = "radarr-hd",
                QbitInstance = instance,
                TorrentAddedOn = readded ? previousSubmission - 60 : null,
                ImportSubmittedAt = readded ? null : previousSubmission,
                Imported = readded
            });
            await _db.SaveChangesAsync();

            var config = new TorrentarrConfig();
            config.ArrInstances["Radarr-HD"] = new ArrInstanceConfig
            {
                Category = "radarr-hd",
                Type = "radarr"
            };

            var manager = new QBittorrentConnectionManager(
                NullLogger<QBittorrentConnectionManager>.Instance);
            RegisterTestClient(manager, instance, new StubQBittorrentClient(new TorrentInfo
            {
                Hash = hash,
                Category = "radarr-hd",
                ContentPath = tempFile,
                Progress = 1,
                AmountLeft = 0,
                AddedOn = previousSubmission,
                QBitInstanceName = instance
            }));

            var importMock = new Mock<IArrImportService>();
            importMock
                .Setup(s => s.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == hash && t.ContentPath == tempFile), "radarr-hd", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ImportResult { Success = true, Message = "queued" });

            var processor = new TorrentProcessor(
                NullLogger<TorrentProcessor>.Instance,
                manager,
                _db,
                config,
                new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
                serviceAvailable ? importMock.Object : null);

            if (readded) await SeedImportScanAsync(instance, hash, tempFile);
            await processor.ImportTorrentAsync(hash, instance);
            _db.ChangeTracker.Clear();

            var entry = await _db.TorrentLibrary.SingleAsync(t => t.Hash == hash && t.QbitInstance == instance);
            entry.Imported.Should().BeFalse("Torrentarr should wait for Arr to confirm the scan succeeded");
            if (serviceAvailable && readded)
            {
                entry.TorrentAddedOn.Should().Be(previousSubmission);
                entry.ImportSubmittedAt.Should().BeGreaterThan(previousSubmission);
            }
            else
            {
                entry.ClientEndpointBinding.Should().BeNull();
                entry.ImportSubmittedAt.Should().Be(previousSubmission);
            }
            entry.ImportScanAtTicks.HasValue.Should().Be(serviceAvailable && readded);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public async Task MappedImportTracksAndValidatesLocalFilesAndAllowsReusedPathAfterReplacement(bool pruneBeforeReplacement, bool previousMoved, bool twoOldClaims)
    {
        const string instance = "qBit";
        const string category = "radarr-hd";
        using var directory = new DisposableDownloadDirectory();
        var local = Path.Combine(directory.Path, "fixture.mkv");
        var remoteRoot = "/torrentarr-remote-fixture-" + Guid.NewGuid().ToString("N");
        var remote = remoteRoot + "/fixture.mkv";
        await File.WriteAllTextAsync(local, "fixture");
        var hashes = new[] { "mapped-first", "mapped-second" };
        var torrents = hashes.Select(hash => new TorrentInfo
        {
            Hash = hash,
            Category = category,
            ContentPath = remote,
            SavePath = remoteRoot,
            ReportedDownloadPath = "",
            State = "uploading",
            CompletionOn = 2,
            Progress = 1,
            AmountLeft = 0,
            Size = 7,
            TotalSize = 7,
            QBitInstanceName = instance
        }).ToArray();
        static StubQBittorrentClient WithUnavailable(StubQBittorrentClient client, string hash) { client.UnavailableHash = hash; return client; }
        StubQBittorrentClient MakeClient(params TorrentInfo[] entries) => new(entries)
        {
            FileProvider = hash =>
            {
                var item = entries.Single(t => t.Hash == hash);
                var name = Path.GetFileName(item.ContentPath);
                return [new TorrentFile { Index = 0, Name = name, Size = new FileInfo(Path.Combine(directory.Path, name)).Length, Priority = 1, Progress = 1 }];
            }
        };
        _db.TorrentLibrary.AddRange(hashes.Select(hash => new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
        {
            Hash = hash,
            Category = category,
            QbitInstance = instance,
            Imported = false
        }));
        await _db.SaveChangesAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients[instance] = new()
        {
            Host = "fixture",
            DownloadPath = remoteRoot,
            Maintenance = { PathMappings = [new() { ClientPath = remoteRoot, LocalPath = directory.Path }] }
        };
        config.ArrInstances["Radarr-HD"] = new() { Category = category, Type = "radarr", Torrent = { AutoDelete = true } };
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, instance, MakeClient(torrents));
        var imports = new Mock<IArrImportService>();
        imports.Setup(s => s.TriggerImportAsync(It.Is<TorrentInfo>(t => t.ContentPath == remote), category, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImportResult { Success = true });
        var media = new Mock<IMediaValidationService>(MockBehavior.Strict);
        media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(s => s.ValidateFileAsync(local, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaValidationResult { IsValid = true, IsMediaFile = true });
        var deletion = new Mock<ISafeDeletionService>(MockBehavior.Strict);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), imports.Object,
            mediaValidation: media.Object, safeDeletion: deletion.Object);
        await processor.ImportTorrentAsync(hashes[0], instance);
        (await ScanRowAsync(instance, hashes[0])).ImportScanPath.Should().Be(ImportScanIdentity.PathKey(local));
        (await ScanRowAsync(instance, hashes[0])).ImportScanPath.Should().NotBe(ImportScanIdentity.PathKey(remote));
        media.Verify(s => s.ValidateFileAsync(local, It.IsAny<CancellationToken>()), Times.Once);
        if (twoOldClaims)
        {
            var prior = await ScanRowAsync(instance, hashes[0]);
            _db.TorrentLibrary.Add(new()
            {
                Hash = "another-old-hash",
                QbitInstance = prior.QbitInstance,
                ClientEndpointBinding = prior.ClientEndpointBinding,
                TorrentAddedOn = prior.TorrentAddedOn,
                ClientCategory = prior.ClientCategory,
                ArrInstance = prior.ArrInstance,
                Category = prior.Category,
                ArrServerBinding = prior.ArrServerBinding,
                ImportScanPath = prior.ImportScanPath,
                ImportScanAtTicks = prior.ImportScanAtTicks
            });
            await _db.SaveChangesAsync();
        }

        // The same mapped path still belongs to another current torrent; avoid a duplicate scan.
        await processor.ImportTorrentAsync(hashes[1], instance);
        imports.Verify(s => s.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == hashes[1]), category,
            It.IsAny<CancellationToken>()), Times.Never);

        if (!pruneBeforeReplacement && !previousMoved)
        {
            RegisterTestClient(manager, instance, WithUnavailable(MakeClient(torrents[1]), hashes[0]));
            await processor.ImportTorrentAsync(hashes[1], instance);
            imports.Verify(s => s.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == hashes[1]), category,
                It.IsAny<CancellationToken>()), Times.Never);
            (await ScanRowAsync(instance, hashes[0])).ImportScanAtTicks.Should().NotBeNull();
        }
        if (previousMoved)
        {
            File.Move(local, Path.Combine(directory.Path, "previous.mkv"));
            torrents[0].ContentPath = remoteRoot + "/previous.mkv";
            RegisterTestClient(manager, instance, MakeClient(torrents));
        }
        else RegisterTestClient(manager, instance, MakeClient(torrents[1]));
        if (pruneBeforeReplacement)
        {
            File.Delete(local);
            (await ScanRowAsync(instance, hashes[0])).ImportScanAtTicks.Should().NotBeNull("filesystem disappearance alone is not native retirement evidence");
        }
        else
        {
            // A has left the client, but disk replacement happens before any prune can observe a missing path.
            (await ScanRowAsync(instance, hashes[0])).ImportScanAtTicks.Should().NotBeNull();
        }
        await File.WriteAllTextAsync(local, "replacement fixture");
        torrents[1].Size = torrents[1].TotalSize = new FileInfo(local).Length;
        await processor.ImportTorrentAsync(hashes[1], instance);
        imports.Verify(s => s.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == hashes[1] && t.ContentPath == remote), category,
            It.IsAny<CancellationToken>()), Times.Once);
        media.Verify(s => s.ValidateFileAsync(local, It.IsAny<CancellationToken>()), Times.Exactly(2));
        (await ScanRowAsync(instance, hashes[0])).ImportScanAtTicks.HasValue.Should().Be(previousMoved);
        (await ScanRowAsync(instance, hashes[1])).ImportScanPath.Should().Be(ImportScanIdentity.PathKey(local));
        if (twoOldClaims) (await ScanRowAsync(instance, "another-old-hash")).ImportScanAtTicks.Should().BeNull();
        deletion.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ImportTorrentAsync_DirectoryContentPath_TriggersArrImport()
    {
        const string hash = "directory-import-hash";
        const string instance = "qBit";
        var directory = Directory.CreateTempSubdirectory("torrentarr-import-");
        try
        {
            _db.TorrentLibrary.Add(new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
            {
                Hash = hash,
                Category = "radarr-hd",
                QbitInstance = instance,
                Imported = false
            });
            await _db.SaveChangesAsync();
            var config = new TorrentarrConfig();
            config.ArrInstances["Radarr-HD"] = new ArrInstanceConfig { Category = "radarr-hd", Type = "radarr" };
            var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
            RegisterTestClient(manager, instance, new StubQBittorrentClient(new TorrentInfo
            {
                Hash = hash,
                Category = "radarr-hd",
                ContentPath = directory.FullName,
                Progress = 1,
                AmountLeft = 0,
                QBitInstanceName = instance
            }));
            var imports = new Mock<IArrImportService>();
            imports.Setup(service => service.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == hash && t.ContentPath == directory.FullName), "radarr-hd", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ImportResult { Success = true, Message = "queued" });
            var processor = new TorrentProcessor(
                NullLogger<TorrentProcessor>.Instance,
                manager,
                _db,
                config,
                new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
                imports.Object);

            await processor.ImportTorrentAsync(hash, instance);

            imports.VerifyAll();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Regression: CF-unmet deletion must honor HnR protection (qBitrr _hnr_allows_delete parity).
    /// Pre-fix, Branch 1 deleted immediately and bypassed HnrAllowsDeleteAsync.
    /// </summary>
    [Fact]
    public async Task ProcessSingleTorrentAsync_CustomFormatUnmet_BlockedByHnr_DoesNotDelete()
    {
        const string hash = "abc123def4567890123456789012345678901234";
        const string category = "radarr-hd";
        var torrent = new TorrentInfo
        {
            Hash = hash,
            Name = "CF Unmet Torrent",
            Category = category,
            State = "uploading",
            QBitInstanceName = "qBit"
        };

        var config = new TorrentarrConfig
        {
            Settings = { Tagless = true }
        };
        config.ArrInstances["Radarr-HD"] = new ArrInstanceConfig
        {
            Category = category,
            Type = "radarr",
            Search = { CustomFormatUnmetSearch = true }
        };

        var importMock = new Mock<IArrImportService>();
        importMock
            .Setup(s => s.IsCustomFormatUnmetAsync(It.Is<TorrentInfo>(t => t.Hash == hash), category, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var seedingMock = new Mock<ISeedingService>();
        seedingMock
            .Setup(s => s.ApplyTrackerActionsForTorrentAsync(torrent, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        seedingMock
            .Setup(s => s.GetTrackerConfigAsync(torrent, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TrackerConfig?)null);
        seedingMock
            .Setup(s => s.ShouldRemoveTorrentAsync(torrent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        seedingMock
            .Setup(s => s.HnrAllowsDeleteAsync(torrent, "CF unmet deletion", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var manager = new QBittorrentConnectionManager(
            NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new QBittorrentClient("127.0.0.1", 1, "u", "p"));

        var processor = new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            manager,
            _db,
            config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            importMock.Object,
            seedingMock.Object);

        var stats = new TorrentProcessingStats();
        var method = typeof(TorrentProcessor).GetMethod(
            "ProcessSingleTorrentAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)method.Invoke(processor, new object?[] { torrent, category, stats, CancellationToken.None, null })!;

        seedingMock.Verify(
            s => s.HnrAllowsDeleteAsync(torrent, "CF unmet deletion", It.IsAny<CancellationToken>()),
            Times.Once);
        stats.Failed.Should().Be(0, "HnR-blocked CF-unmet torrents must not be deleted");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessSingleTorrentAsync_PendingImport_IsMarkedImportedOnlyAfterArrConfirms(bool filesAvailable)
    {
        const string hash = "pending-import-hash";
        const string category = "radarr-hd";
        const string instance = "qBit";
        _db.TorrentLibrary.Add(new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
        {
            Hash = hash,
            Category = category,
            QbitInstance = instance,
            Imported = false
        });
        await _db.SaveChangesAsync();

        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.ArrInstances["Radarr-HD"] = new ArrInstanceConfig
        {
            Category = category,
            Type = "radarr"
        };

        config.TorrentClients[instance] = new();
        var importMock = new Mock<IArrImportService>();
        importMock
            .SetupSequence(s => s.IsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == hash), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false)
            .ReturnsAsync(true);
        importMock
            .Setup(s => s.MarkAsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == hash), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var manager = new Mock<ITorrentClientRegistry>();
        manager.Setup(r => r.GetClient(instance)).Returns(client.Object);

        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        cache.MarkFileFiltered(instance, hash);
        await SeedImportScanAsync("qBit", hash, "/downloads/completed/item");

        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.FinishedUploadLimitsMet(It.IsAny<TorrentInfo>(), It.IsAny<IReadOnlyList<TorrentTracker>>())).Returns(false);
        var processor = new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            manager.Object,
            _db,
            config,
            cache,
            importMock.Object,
            seedingService: seeding.Object);

        var torrent = new TorrentInfo
        {
            Hash = hash,
            Name = "Ready For Import",
            Category = category,
            State = "stoppedUP",
            Progress = 1.0,
            UploadSpeed = 0,
            CompletionOn = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds(),
            AddedOn = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
            AmountLeft = 0,
            ContentPath = "/downloads/completed/item",
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1,
            IsPrivate = false,
            QBitInstanceName = instance
        };
        torrent.EndpointBinding = new string('A', 64);
        torrent.Tags = "";
        TorrentLibraryIdentity.Bind(_db.TorrentLibrary.Single(), torrent, config);
        await _db.SaveChangesAsync();
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentFilesAsync(hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Name = "movie.mkv", Priority = 1 }]);
        client.Setup(c => c.GetTorrentTrackersAsync(hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var stats = new TorrentProcessingStats();
        var method = typeof(TorrentProcessor).GetMethod(
            "ProcessSingleTorrentAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        var pauseKey = MaintenancePersistence.Key(instance, hash, "routine-pause");
        MaintenancePersistence.Write(_db, pauseKey, new PauseAttribution { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding });
        await (Task)method.Invoke(processor, new object?[] { torrent, category, stats, CancellationToken.None, null })!;
        (await _db.TorrentLibrary.SingleAsync(t => t.Hash == hash && t.QbitInstance == instance)).Imported
            .Should().BeFalse("Arr still reports the item in queue on the first pass");
        client.Verify(c => c.ResumeTorrentsAsync(It.Is<List<string>>(hashes => hashes.Contains(hash)),
            It.IsAny<CancellationToken>()), Times.Once);
        MaintenancePersistence.Read<PauseAttribution>(_db, pauseKey).Owned.Should().BeTrue("the client has not yet been observed running again");

        if (filesAvailable)
            torrent.State = "uploading";
        else
            client.Setup(c => c.GetTorrentFilesAsync(hash, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("The download payload is unavailable."));
        await (Task)method.Invoke(processor, new object?[] { torrent, category, stats, CancellationToken.None, null })!;
        (await _db.TorrentLibrary.SingleAsync(t => t.Hash == hash && t.QbitInstance == instance)).Imported
            .Should().BeTrue("the database flag should flip only after Arr confirms the scan completed");
        importMock.Verify(
            s => s.MarkAsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == hash), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// Regression: torrents first seen in a complete/seeding state never run file filtering (Branch 9),
    /// but must still finalize after Arr confirms import once the scan was triggered (f49384b).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessSingleTorrentAsync_PendingImport_FinalizesWithoutFileFilterWhenArrConfirms(bool repaired)
    {
        const string hash = "complete-first-hash";
        const string category = "radarr-hd";
        const string instance = "qBit";
        _db.TorrentLibrary.Add(new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
        {
            Hash = hash,
            Category = category,
            QbitInstance = instance,
            Imported = false
        });
        await _db.SaveChangesAsync();

        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-HD"] = new ArrInstanceConfig
        {
            Category = category,
            Type = "radarr"
        };

        var importMock = new Mock<IArrImportService>();
        importMock
            .Setup(s => s.IsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == hash), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        importMock
            .Setup(s => s.MarkAsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == hash), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var manager = new QBittorrentConnectionManager(
            NullLogger<QBittorrentConnectionManager>.Instance);
        var torrent = new TorrentInfo
        {
            Hash = hash,
            Name = "Cross Seed Complete",
            Category = category,
            State = "uploading",
            Progress = 1.0,
            UploadSpeed = 0,
            CompletionOn = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds(),
            AddedOn = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
            AmountLeft = 0,
            ContentPath = "/downloads/completed/item",
            QBitInstanceName = instance
        };
        var recoveryObservedAt = DateTimeOffset.UtcNow;
        if (repaired) MaintenancePersistence.Write(_db, MaintenancePersistence.Key(instance, hash, "recovery:ErrorRecovery"),
            new RecoveryIncident { AddedOn = torrent.AddedOn, Attempts = 1, Stage = "checked", FullCheckObserved = true, DispatchConfirmed = true, RequestedAt = recoveryObservedAt.AddMinutes(-2), CheckingAt = recoveryObservedAt.AddMinutes(-1), CompletedAt = recoveryObservedAt, LastObserved = recoveryObservedAt });
        RegisterTestClient(manager, instance, new StubQBittorrentClient(torrent));
        TorrentLibraryIdentity.Bind(_db.TorrentLibrary.Single(), torrent, config); await _db.SaveChangesAsync();

        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        await SeedImportScanAsync("qBit", hash, "/downloads/completed/item");

        var processor = new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            manager,
            _db,
            config,
            cache,
            importMock.Object);

        var stats = new TorrentProcessingStats();
        var method = typeof(TorrentProcessor).GetMethod(
            "ProcessSingleTorrentAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        cache.IsFileFiltered(instance, hash).Should().BeFalse("complete-first torrents skip Branch 9 file filtering");
        // This fixture calls the private state machine directly, bypassing native inventory timestamping.
        torrent.NativeObservationStartedAt = repaired ? recoveryObservedAt.AddTicks(1) : DateTimeOffset.UtcNow;

        await (Task)method.Invoke(processor, new object?[] { torrent, category, stats, CancellationToken.None, null })!;
        (await _db.TorrentLibrary.SingleAsync(t => t.Hash == hash && t.QbitInstance == instance)).Imported
            .Should().BeTrue("pending imports must finalize without requiring IsFileFiltered");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedImport_ReachesSeedingCleanup(bool importedBeforeScan)
    {
        using var directory = new DisposableDownloadDirectory();
        var path = Path.Combine(directory.Path, "movie.mkv");
        await File.WriteAllTextAsync(path, "movie");
        var torrent = new TorrentInfo
        {
            Hash = "accepted-import",
            Category = "movies",
            State = "uploading",
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            ClientInstanceId = "qBit",
            ContentPath = path,
            IsPrivate = false,
            AddedOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
            CompletionOn = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds()
        };
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.ArrInstances["Radarr"] = new() { Category = torrent.Category, Type = "radarr" };
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent));
        var imports = new Mock<IArrImportService>();
        imports.Setup(i => i.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), torrent.Category, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImportResult { Success = true });
        var historyStart = DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn);
        var hasHistory = importedBeforeScan;
        imports.Setup(i => i.IsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash && t.ClientInstanceId == torrent.ClientInstanceId), torrent.Category, historyStart, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => hasHistory);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.ShouldRemoveTorrentAsync(torrent, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        seeding.Setup(s => s.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(s => s.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(true, false, 0));
        var row = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = torrent.Hash, QbitInstance = torrent.ClientInstanceId };
        TorrentLibraryIdentity.Bind(row, torrent, config); _db.TorrentLibrary.Add(row); await _db.SaveChangesAsync();
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        cache.MarkFileFiltered("qBit", torrent.Hash);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config, cache, imports.Object, seeding.Object, safeDeletion: deletion.Object);

        torrent.State = "checkingUP";
        await processor.ProcessTorrentAsync(torrent.Hash);
        (await processor.IsReadyForImportAsync(torrent.Hash, "qBit")).Should().BeFalse();
        await processor.ImportTorrentAsync(torrent.Hash, "qBit");
        imports.Verify(i => i.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), torrent.Category, It.IsAny<CancellationToken>()), Times.Never);
        imports.Verify(i => i.IsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash && t.ClientInstanceId == torrent.ClientInstanceId), torrent.Category, historyStart, It.IsAny<CancellationToken>()), Times.Never);
        deletion.Verify(s => s.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()), Times.Never);

        torrent.State = "uploading";
        await processor.ProcessTorrentAsync(torrent.Hash);
        _db.ChangeTracker.Clear();
        var saved = await _db.TorrentLibrary.SingleAsync();
        if (!importedBeforeScan)
        {
            saved.ImportSubmittedAt.Should().NotBeNull();
            // A new processor must retain the durable scan receipt.
            processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config, cache, imports.Object, seeding.Object, safeDeletion: deletion.Object);
            hasHistory = true;
            await processor.ProcessTorrentAsync(torrent.Hash);
            await _db.Entry(saved).ReloadAsync();
        }
        saved.Imported.Should().BeTrue();
        saved.ImportSubmittedAt.Should().BeNull();

        await SeedImportScanAsync("qBit", torrent.Hash, path);
        await processor.ProcessTorrentAsync(torrent.Hash);
        deletion.Verify(s => s.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()), Times.Once);
        imports.Verify(i => i.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), torrent.Category, It.IsAny<CancellationToken>()),
            importedBeforeScan ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedImportAutoDelete_RetriesAfterRestartWithoutResubmittingImport(bool protectionIncreased)
    {
        const string instance = "qBit";
        const string category = "radarr-hd";
        var torrent = new TorrentInfo
        {
            Hash = "retry-imported",
            SavePath = "/downloads",
            ContentPath = "/downloads/movie.mkv",
            EndpointBinding = new string('A', 64),
            Tags = "",
            Category = category,
            ClientInstanceId = instance,
            State = "uploading",
            AddedOn = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            IsPrivate = false,
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1
        };
        await using var arr = new IdleArrFixture();
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients[instance] = new();
        config.ArrInstances["Radarr-HD"] = new() { Category = category, Type = "radarr", URI = arr.Url, Torrent = { AutoDelete = true } };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var file = new TorrentFileRecord { Name = "movie.mkv", Priority = 1, Size = 5, Progress = 1 };
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([file]);
        client.SetupSequence(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false).ReturnsAsync(true);
        client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(instance)).Returns(client.Object);
        var seeding = new Mock<ISeedingService>();
        var protectedByTracker = false;
        seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new RemovalDecision(protectedByTracker
                ? [new("hnr.protected", "Seeding requirement increased", "Keep seeding")]
                : []));
        seeding.Setup(s => s.FinishedUploadLimitsMet(torrent, It.IsAny<IReadOnlyList<TorrentTracker>>())).Returns(true);
        seeding.Setup(s => s.GetProtectionDecisions(torrent, It.IsAny<IReadOnlyList<TorrentTracker>>(), false))
            .Returns(() => [new() { State = protectedByTracker ? "protected" : "eligible" }]);
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var import = new Mock<IArrImportService>();
        import.Setup(s => s.IsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash && t.ClientInstanceId == torrent.ClientInstanceId), category, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var stamp = (string)typeof(ArrImportService).GetMethod("ExternalNativeStamp", BindingFlags.NonPublic | BindingFlags.Static)!
                    .Invoke(null, [torrent.ContentPath, file])!;
                SaveConfirmedFixtureImport(config, torrent, torrent.ContentPath, stamp, nativeOnly: true);
                return true;
            });
        var row = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = torrent.Hash, QbitInstance = instance };
        TorrentLibraryIdentity.Bind(row, torrent, config); _db.TorrentLibrary.Add(row); await _db.SaveChangesAsync();
        await SeedImportScanAsync(instance, torrent.Hash, "/downloads/item");
        TorrentProcessor Processor() => new(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), import.Object, seeding.Object);
        var method = typeof(TorrentProcessor).GetMethod("ProcessSingleTorrentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task Process(TorrentProcessor processor) => (Task)method.Invoke(processor,
            [torrent, category, new TorrentProcessingStats(), CancellationToken.None, null])!;

        var refusal = await Assert.ThrowsAsync<IOException>(() => Process(Processor()));
        refusal.Message.Should().Contain("did not confirm the record removal");
        _db.ChangeTracker.Clear();
        var saved = await _db.TorrentLibrary.SingleAsync();
        saved.Imported.Should().BeTrue();
        saved.AutoDeletePendingAddedOn.Should().Be(torrent.AddedOn);

        if (protectionIncreased)
        {
            var pauseKey = MaintenancePersistence.Key(instance, torrent.Hash, "routine-pause");
            MaintenancePersistence.Write(_db, pauseKey, new PauseAttribution { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding });
            torrent.State = "stoppedUP";
            protectedByTracker = true;

            await Process(Processor());

            client.Verify(c => c.ResumeTorrentsAsync(It.Is<List<string>>(hashes => hashes.Contains(torrent.Hash)),
                It.IsAny<CancellationToken>()), Times.Once);
            MaintenancePersistence.Read<PauseAttribution>(_db, pauseKey).Owned.Should().BeTrue("the client has not yet been observed running again");
            (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).AutoDeletePendingAddedOn.Should().Be(torrent.AddedOn);
            seeding.Verify(s => s.EvaluateRemovalAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash),
                TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()), Times.Exactly(3));
            client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
            protectedByTracker = false;
            torrent.State = "uploading";
            TorrentStateCommands.Reconcile(_db, torrent, DateTime.UtcNow.Ticks, nonStorageOnly: true);
        }

        await Process(Processor());
        _db.ChangeTracker.Clear();
        (await _db.TorrentLibrary.SingleAsync()).AutoDeletePendingAddedOn.Should().BeNull();
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Exactly(2));
        import.Verify(s => s.IsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash && t.ClientInstanceId == torrent.ClientInstanceId), category, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ConfirmedImportAutoDelete_WaitsForDeferredExcludedFileCleanupAcrossRestart()
    {
        using var directory = new DisposableDownloadDirectory();
        var allowed = Path.Combine(directory.Path, "movie.mkv");
        var excluded = Path.Combine(directory.Path, "sample.txt");
        await File.WriteAllTextAsync(allowed, "movie");
        await File.WriteAllTextAsync(excluded, "sample");
        const string instance = "qBit";
        const string category = "movies";
        var torrent = new TorrentInfo
        {
            Hash = "cleanup-after-import",
            EndpointBinding = new string('A', 64),
            Tags = "",
            ClientInstanceId = instance,
            Category = category,
            State = "uploading",
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            IsPrivate = false,
            SavePath = directory.Path,
            ContentPath = directory.Path,
            AddedOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
            CompletionOn = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds()
        };
        await using var arr = new IdleArrFixture();
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients[instance] = new()
        {
            Maintenance = { PathMappings = [new() { ClientPath = directory.Path, LocalPath = directory.Path }] }
        };
        config.ArrInstances["Radarr"] = new()
        {
            Category = category,
            Type = "radarr",
            URI = arr.Url,
            Torrent = { AutoDelete = true, FileExtensionAllowlist = [@"\.mkv$"] }
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(
            [new() { Index = 0, Name = "movie.mkv", Priority = 1, Size = 5, Progress = 1 }, new() { Index = 1, Name = "sample.txt", Priority = 0, Size = 6, Progress = 1 }]);
        client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(instance)).Returns(client.Object);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        var import = new Mock<IArrImportService>();
        import.Setup(s => s.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), category, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImportResult { Success = true });
        var moveScope = (string)typeof(ArrImportService).GetMethod("MoveSourceScope", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [allowed, directory.Path, true])!;
        moveScope.Should().NotBeNullOrEmpty();
        var stamp = (string)typeof(ArrImportService).GetMethod("ImportFingerprint", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [new object?[] { ArrImportService.ClientPathKey(allowed), 5L, File.GetLastWriteTimeUtc(allowed).Ticks }])!;
        import.SetupSequence(s => s.IsImportedAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash && t.ClientInstanceId == torrent.ClientInstanceId), category, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false).ReturnsAsync(() =>
            {
                SaveConfirmedFixtureImport(config, torrent, allowed, stamp, moveScope: moveScope);
                return true;
            });
        var safeDeletion = new Mock<ISafeDeletionService>();
        safeDeletion.SetupSequence(s => s.DeleteVerifiedUnsharedFileAsync(It.Is<TorrentInfo>(t => t.ClientInstanceId == instance && t.Hash == torrent.Hash && t.AddedOn == torrent.AddedOn), It.Is<TorrentFileRecord>(f => f.Index == 1 && f.Name == "sample.txt"), excluded, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false)
            .ReturnsAsync(() => { File.Delete(excluded); return true; });
        TorrentProcessor Processor() => new(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            import.Object, seeding.Object, safeDeletion: safeDeletion.Object);
        var method = typeof(TorrentProcessor).GetMethod("ProcessSingleTorrentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task Process(TorrentProcessor processor) => (Task)method.Invoke(processor,
            [torrent, category, new TorrentProcessingStats(), CancellationToken.None, null])!;
        var first = Processor();
        await Process(first);
        File.Delete(allowed);
        await Process(first);
        var saved = await _db.TorrentLibrary.SingleAsync();
        saved.Imported.Should().BeTrue();
        saved.AutoDeletePendingAddedOn.Should().Be(torrent.AddedOn);

        var restarted = Processor();
        await Process(restarted);
        await Process(restarted);
        File.Exists(excluded).Should().BeTrue();
        safeDeletion.Verify(s => s.DeleteVerifiedUnsharedFileAsync(It.Is<TorrentInfo>(t => t.ClientInstanceId == instance && t.Hash == torrent.Hash && t.AddedOn == torrent.AddedOn), It.Is<TorrentFileRecord>(f => f.Index == 1 && f.Name == "sample.txt"), excluded, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        await Process(Processor());
        File.Exists(excluded).Should().BeFalse();
        saved.AutoDeletePendingAddedOn.Should().BeNull();
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()), Times.Once);
        import.Verify(s => s.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), category, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.SetFilePriorityAsync(It.IsAny<string>(), It.IsAny<int[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void SaveConfirmedFixtureImport(TorrentarrConfig config, TorrentInfo torrent, string path, string stamp,
        bool nativeOnly = false, string? moveScope = null)
    {
        var owner = TorrentLibraryIdentity.ResolveProcessingScope(config, torrent);
        var arr = config.ArrInstances[owner.Arr];
        MaintenancePersistence.Write(_db, ImportPlanReceipt.Key(torrent), new ImportPlanReceipt
        {
            Hash = torrent.Hash,
            Client = torrent.ClientInstanceId,
            ClientEndpointBinding = torrent.EndpointBinding,
            Instance = owner.Arr,
            Server = ArrActivityTracking.ServerKey(arr),
            Type = arr.Type,
            AddedOn = torrent.AddedOn,
            SavePath = torrent.SavePath,
            ContentPath = torrent.ContentPath,
            NativePathKeys = true,
            State = "confirmed",
            Files = [new ImportPlanFile
            {
                Path = path, OwnedPath = ArrImportService.ClientPathKey(path), NativeOwnedPath = path, PayloadStamp = stamp,
                Source = stamp, ExternalNativeOnly = nativeOnly, State = "confirmed", ParentId = 1, MediaIds = [1], SubmittedAt = torrent.AddedOn,
                CommandId = moveScope == null ? null : 42, DispatchMode = moveScope == null ? null : "move",
                MoveSourceScope = moveScope, MoveSourceConfirmed = moveScope != null
            }]
        });
    }

    [Fact]
    public async Task ExcludedFileCleanup_PassesExactPosixBackslashPathToDeletion()
    {
        if (OperatingSystem.IsWindows()) return;
        using var directory = new DisposableDownloadDirectory();
        var literal = Path.Combine(directory.Path, @"A\B");
        var unrelated = Path.Combine(directory.Path, "A", "B");
        Directory.CreateDirectory(literal);
        Directory.CreateDirectory(unrelated);
        var excluded = Path.Combine(literal, "sample.txt");
        var alias = Path.Combine(unrelated, "sample.txt");
        File.WriteAllText(excluded, "owned");
        File.WriteAllText(alias, "other");
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "qBit",
            Hash = "literal-posix",
            Category = "movies",
            SavePath = @"/downloads/A\B",
            ContentPath = @"/downloads/A\B",
            AddedOn = 1,
            Progress = 1
        };
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new()
        {
            Maintenance = { PathMappings = [new() { ClientPath = "/downloads", LocalPath = directory.Path }] }
        };
        var arr = new ArrInstanceConfig { Torrent = { AutoDelete = true, FileExtensionAllowlist = [@"\.mkv$"] } };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(
            [new() { Index = 0, Name = "movie.mkv", Priority = 1 }, new() { Index = 1, Name = "sample.txt", Priority = 0 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        var safeDeletion = new Mock<ISafeDeletionService>();
        safeDeletion.Setup(s => s.DeleteVerifiedUnsharedFileAsync(torrent, It.Is<TorrentFileRecord>(f => f.Name == "sample.txt"), excluded, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { File.Delete(excluded); return true; });
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            Mock.Of<IArrImportService>(), Mock.Of<ISeedingService>(), safeDeletion: safeDeletion.Object);
        var cleanup = typeof(TorrentProcessor).GetMethod("CompleteExcludedFileCleanupAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        (await (Task<bool>)cleanup.Invoke(processor, [client.Object, torrent, arr, CancellationToken.None])!).Should().BeTrue();
        File.Exists(excluded).Should().BeFalse();
        File.ReadAllText(alias).Should().Be("other");
        safeDeletion.Verify(s => s.DeleteVerifiedUnsharedFileAsync(torrent, It.Is<TorrentFileRecord>(f => f.Name == "sample.txt"), alias, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExcludedFileCleanup_HoldsAmbiguousPosixRelativeBackslashFilter()
    {
        if (OperatingSystem.IsWindows()) return;
        using var directory = new DisposableDownloadDirectory();
        const string literalName = @"title\sample\movie.mkv";
        var literal = Path.Combine(directory.Path, literalName);
        var alias = Path.Combine(directory.Path, "title", "sample", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(alias)!);
        File.WriteAllText(literal, "owned");
        File.WriteAllText(alias, "other");
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "qBit",
            Hash = "literal-filter",
            Category = "movies",
            SavePath = "/downloads",
            ContentPath = "/downloads",
            AddedOn = 1,
            Progress = 1
        };
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new()
        {
            Maintenance = { PathMappings = [new() { ClientPath = "/downloads", LocalPath = directory.Path }] }
        };
        // A literal POSIX filename is not a folder named "sample".
        var arr = new ArrInstanceConfig { Torrent = { AutoDelete = true, FolderExclusionRegex = ["^sample$"] } };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(
            [new() { Index = 0, Name = "allowed.mkv", Priority = 1 }, new() { Index = 1, Name = literalName, Priority = 0 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        var safeDeletion = new Mock<ISafeDeletionService>();
        safeDeletion.Setup(s => s.DeleteVerifiedUnsharedFileAsync(torrent, It.IsAny<TorrentFileRecord>(), alias, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { File.Delete(alias); return true; });
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            Mock.Of<IArrImportService>(), Mock.Of<ISeedingService>(), safeDeletion: safeDeletion.Object);
        var cleanup = typeof(TorrentProcessor).GetMethod("CompleteExcludedFileCleanupAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        (await (Task<bool>)cleanup.Invoke(processor, [client.Object, torrent, arr, CancellationToken.None])!).Should().BeFalse();
        File.ReadAllText(literal).Should().Be("owned");
        File.ReadAllText(alias).Should().Be("other");
        safeDeletion.Verify(s => s.DeleteVerifiedUnsharedFileAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentFileRecord>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ResolveOwnedPathWithoutMapping_UsesNativePosixFileIdentity()
    {
        if (OperatingSystem.IsWindows()) return;
        using var directory = new DisposableDownloadDirectory();
        var literal = Path.Combine(directory.Path, @"A\B", "movie.mkv");
        var alias = Path.Combine(directory.Path, "A", "B", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(literal)!);
        Directory.CreateDirectory(Path.GetDirectoryName(alias)!);
        File.WriteAllText(literal, "owned");
        File.WriteAllText(alias, "other");
        var config = new TorrentarrConfig();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, Mock.Of<ITorrentClientRegistry>(), _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            Mock.Of<IArrImportService>(), Mock.Of<ISeedingService>());
        var resolve = typeof(TorrentProcessor).GetMethod("ResolveReferencedLocalPath", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var torrent = new TorrentInfo { ClientInstanceId = "qBit", SavePath = directory.Path, ContentPath = directory.Path };

        ((string)resolve.Invoke(processor, [torrent, @"A\B/movie.mkv", null])!).Should().Be(literal);
        torrent.ContentPath = Path.Combine(directory.Path, "A");
        Action outside = () => _ = resolve.Invoke(processor, [torrent, "a/B/movie.mkv", null]);
        outside.Should().Throw<TargetInvocationException>().WithInnerException<InvalidOperationException>();
    }

    private sealed class DisposableDownloadDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(TestPaths.TempPath, "torrentarr-cleanup-" + Guid.NewGuid().ToString("N"))).FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [Fact]
    public async Task ProcessSingleTorrentAsync_CompleteOnFirstObservation_IsInspectedAndMarkedFiltered()
    {
        const string hash = "complete-on-startup-hash";
        const string category = "radarr-hd";
        const string instance = "qBit";
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-HD"] = new ArrInstanceConfig
        {
            Category = category,
            Type = "radarr",
            Torrent =
            {
                FolderExclusionRegex = [],
                FileNameExclusionRegex = [],
                FileExtensionAllowlist = []
            }
        };
        var torrent = new TorrentInfo
        {
            Hash = hash,
            Name = "Complete at startup",
            Category = category,
            State = "uploading",
            Progress = 1,
            UploadSpeed = 0,
            AmountLeft = 0,
            AddedOn = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
            CompletionOn = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds(),
            ContentPath = "/downloads/complete",
            QBitInstanceName = instance
        };
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, instance, new StubQBittorrentClient(torrent));
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        var processor = new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            manager,
            _db,
            config,
            cache);
        var method = typeof(TorrentProcessor).GetMethod("ProcessSingleTorrentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)method.Invoke(processor, [torrent, category, new TorrentProcessingStats(), CancellationToken.None, null])!;

        cache.IsFileFiltered(instance, hash).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public async Task CompletedTorrent_ImportsWithoutWaitingForDestructiveClearance(bool removalLimitMet, bool repaired, bool observedRemaining)
    {
        var path = Path.Combine(Path.GetTempPath(), "import-" + Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllTextAsync(path, "video");
        try
        {
            var torrent = new TorrentInfo
            {
                Hash = "repaired",
                Category = "movies",
                State = "uploading",
                Progress = 1,
                UploadSpeed = 0,
                AddedOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
                CompletionOn = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds(),
                ContentPath = path,
                ClientInstanceId = "qBit"
            };
            if (observedRemaining) torrent.AmountLeft = 0;
            var config = new TorrentarrConfig { Settings = { Tagless = true } };
            config.ArrInstances["Radarr"] = new() { Category = "movies", Search = { CustomFormatUnmetSearch = true }, Torrent = { AutoDelete = true } };
            var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
            RegisterTestClient(manager, "qBit", new StubQBittorrentClient(torrent));
            var imports = new Mock<IArrImportService>();
            imports.Setup(i => i.IsCustomFormatUnmetAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), torrent.Category, It.IsAny<CancellationToken>())).ReturnsAsync(repaired);
            imports.Setup(i => i.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), torrent.Category, It.IsAny<CancellationToken>())).ReturnsAsync(new ImportResult { Success = true });
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(s => s.ShouldRemoveTorrentAsync(torrent, It.IsAny<CancellationToken>())).ReturnsAsync(removalLimitMet);
            var deletion = new Mock<ISafeDeletionService>(MockBehavior.Strict);
            var row = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = torrent.Hash, QbitInstance = torrent.ClientInstanceId };
            TorrentLibraryIdentity.Bind(row, torrent, config); _db.TorrentLibrary.Add(row); await _db.SaveChangesAsync();
            var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
            cache.MarkFileFiltered("qBit", torrent.Hash);
            if (repaired) MaintenancePersistence.Write(_db, MaintenancePersistence.Key("qBit", torrent.Hash, "recovery:ErrorRecovery"),
                new RecoveryIncident { AddedOn = torrent.AddedOn, Attempts = 1, Stage = "checked", FullCheckObserved = true, DispatchConfirmed = true, RequestedAt = DateTimeOffset.UtcNow.AddMinutes(-2), CheckingAt = DateTimeOffset.UtcNow.AddMinutes(-1), CompletedAt = DateTimeOffset.UtcNow, LastObserved = DateTimeOffset.UtcNow });
            var validation = new Mock<IMediaValidationService>();
            validation.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            validation.Setup(v => v.ValidateFileAsync(path, It.IsAny<CancellationToken>())).ReturnsAsync(new MediaValidationResult { IsValid = true });
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, config, cache,
                imports.Object, seeding.Object, mediaValidation: validation.Object, safeDeletion: deletion.Object);
            await processor.ProcessTorrentAsync(torrent.Hash);
            imports.Verify(i => i.TriggerImportAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), torrent.Category, It.IsAny<CancellationToken>()),
                observedRemaining ? Times.Once() : Times.Never());
            imports.Verify(i => i.ProcessStalledBlocklistAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            File.Exists(path).Should().BeTrue();
            deletion.VerifyNoOtherCalls();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ResolveStalledSettings_UsesQBitCategoryOverrideForQBitManagedTorrent()
    {
        var config = new TorrentarrConfig
        {
            TorrentClients =
            {
                ["seedbox"] = new TorrentClientInstanceConfig
                {
                    CategorySeeding = new CategorySeedingConfig
                    {
                        StalledDelay = 30,
                        IgnoreTorrentsYoungerThan = 300,
                        Categories =
                        [
                            new CategorySeedingCategoryOverride
                            {
                                Name = " movies ",
                                StalledDelay = 7,
                                IgnoreTorrentsYoungerThan = 42
                            }
                        ]
                    }
                }
            }
        };
        var torrent = new TorrentInfo
        {
            QBitInstanceName = "seedbox",
            Category = "movies"
        };

        var result = TorrentProcessor.ResolveStalledSettings(config, torrent, arrConfig: null);

        result.StalledDelay.Should().Be(7);
        result.IgnoreTorrentsYoungerThan.Should().Be(42);
    }

    [Fact]
    public void ResolveStalledSettings_PrefersArrTorrentSettings()
    {
        var config = new TorrentarrConfig
        {
            TorrentClients =
            {
                ["qBit"] = new TorrentClientInstanceConfig
                {
                    CategorySeeding = new CategorySeedingConfig
                    {
                        StalledDelay = 30,
                        IgnoreTorrentsYoungerThan = 300
                    }
                }
            }
        };
        var torrent = new TorrentInfo { QBitInstanceName = "qBit", Category = "radarr" };
        var arr = new ArrInstanceConfig();
        arr.Torrent.StalledDelay = 12;
        arr.Torrent.IgnoreTorrentsYoungerThan = 120;

        var result = TorrentProcessor.ResolveStalledSettings(config, torrent, arr);

        result.StalledDelay.Should().Be(12);
        result.IgnoreTorrentsYoungerThan.Should().Be(120);
    }

    [Fact]
    public void StalledHandlingEnabled_NegativeDelayRepresentsInfiniteGrace()
    {
        TorrentProcessor.StalledHandlingEnabled(-1).Should().BeFalse();
        TorrentProcessor.StalledHandlingEnabled(0).Should().BeTrue();
    }

    [Fact]
    public async Task StalledCheck_UsesNewSentinelsAndMetadataAddedOnClock()
    {
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        var processor = CreateProcessor(config);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var torrent = new TorrentInfo
        {
            Hash = "stalled-check-hash",
            Category = "tv",
            Name = "stalled",
            ObservedAtUnixSeconds = now,
            AddedOn = now - 1200,
            LastActivity = now - 10,
            Availability = 0,
            QBitInstanceName = "qBit",
            AmountLeft = 0,
            State = "forcedMetaDL"
        };

        var check = typeof(TorrentProcessor).GetMethod(
            "StalledCheckAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var infinite = await (Task<bool>)check.Invoke(processor,
            [torrent, TorrentState.ForcedMetaDL, null, -1, 60, false, now, CancellationToken.None])!;
        var immediate = await (Task<bool>)check.Invoke(processor,
            [torrent, TorrentState.ForcedMetaDL, null, 0, 60, false, now, CancellationToken.None])!;
        var positive = await (Task<bool>)check.Invoke(processor,
            [torrent, TorrentState.ForcedMetaDL, null, 15, 60, false, now, CancellationToken.None])!;

        infinite.Should().BeTrue();
        immediate.Should().BeFalse();
        positive.Should().BeFalse("metadata stall age is based on AddedOn, not LastActivity");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataGrace_RequiresObservedContinuityBeforeRemovalOrEarlyBlocklist(bool earlyBlocklist)
    {
        var clock = new Mock<TimeProvider>();
        var now = DateTimeOffset.UtcNow;
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        var torrent = new TorrentInfo
        {
            Hash = "metadata",
            Name = "Metadata",
            Category = "tv",
            State = "metaDL",
            AmountLeft = 0,
            AddedOn = now.AddHours(-1).ToUnixTimeSeconds()
        };
        using var client = new StubQBittorrentClient(torrent);
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterTestClient(manager, "qBit", client);
        var configuration = new TorrentarrConfig();
        configuration.Settings.Tagless = true;
        configuration.ArrInstances["Sonarr"] = new ArrInstanceConfig { Category = "tv", Type = "sonarr" };
        configuration.ArrInstances["Sonarr"].Torrent.StalledDelay = earlyBlocklist ? -1 : 0;
        configuration.ArrInstances["Sonarr"].Torrent.ReSearchStalled = earlyBlocklist;
        configuration.ArrInstances["Sonarr"].Torrent.MetadataStallMinutes = 1;
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(torrent, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        seeding.Setup(s => s.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.StalledDownload,
            It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(s => s.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.StalledDownload, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(true, false, 0));
        var imports = new Mock<IArrImportService>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, manager, _db, configuration,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            imports.Object, seedingService: seeding.Object, safeDeletion: deletion.Object, clock: clock.Object, downloadStalls: new DownloadStallTracker());
        var process = typeof(TorrentProcessor).GetMethod("ProcessSingleTorrentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task ObserveAsync()
        {
            torrent.ObservedAtUnixSeconds = now.ToUnixTimeSeconds();
            await (Task)process.Invoke(processor, [torrent, "tv", new TorrentProcessingStats(), CancellationToken.None, null])!;
        }
        await ObserveAsync();
        now = now.AddSeconds(59);
        await ObserveAsync();
        deletion.VerifyNoOtherCalls();
        imports.Verify(service => service.ProcessStalledBlocklistAsync(torrent, "tv", false, It.IsAny<CancellationToken>()), Times.Never);
        now = now.AddSeconds(1);
        await ObserveAsync();
        if (earlyBlocklist)
        {
            imports.Verify(service => service.ProcessStalledBlocklistAsync(torrent, "tv", false, It.IsAny<CancellationToken>()), Times.Once);
            deletion.VerifyNoOtherCalls();
        }
        else
            deletion.VerifyAll();
    }

    [Theory]
    [InlineData(null, 0L, false)]
    [InlineData(.5, null, false)]
    [InlineData(1.0, 0L, true)]
    [InlineData(.5, 101L, true)]
    public async Task PartialAvailabilityDoesNotInvalidateObservedDownloadingStall(double? availability, long? speed, bool reset)
    {
        var clock = new Mock<TimeProvider>();
        var now = DateTimeOffset.UtcNow;
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        var first = now.ToUnixTimeSeconds();
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["qBit"] = new() { Host = "fixture", ManagedCategories = ["tv"] };
        config.ArrInstances["Sonarr"] = new()
        {
            Type = "sonarr",
            Category = "tv",
            Torrent = new()
            {
                StalledDelay = 1,
                StallCheckAvailability = true,
                StallMinimumDownloadSpeed = 100,
                ResetStallOnDownloadProgress = true
            }
        };
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, new Mock<ITorrentClientRegistry>().Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), clock: clock.Object);
        var torrent = new TorrentInfo
        {
            Hash = "synthetic",
            Category = "tv",
            State = "downloading",
            AddedOn = first - 3600,
            LastActivity = first - 10,
            Progress = .5,
            Downloaded = 50,
            AmountLeft = 50,
            Availability = .5,
            DownloadSpeed = 0,
            ObservedAtUnixSeconds = first
        };
        var cfg = config.GetTorrentClient("qBit");
        Assert.NotNull(DownloadStallTracker.ObserveDeadline(_db, cfg, torrent, first, 0, 60, additional: false));
        Assert.Equal(first + 60, DownloadStallTracker.ObserveDeadline(_db, cfg, torrent, first, 0, 60, additional: true));
        now = now.AddSeconds(30);
        var partial = new TorrentInfo
        {
            Hash = torrent.Hash,
            Category = torrent.Category,
            State = torrent.State,
            AddedOn = torrent.AddedOn,
            LastActivity = torrent.LastActivity,
            Progress = torrent.Progress,
            Downloaded = torrent.Downloaded,
            AmountLeft = torrent.AmountLeft,
            ObservedAtUnixSeconds = now.ToUnixTimeSeconds()
        };
        if (availability.HasValue) partial.Availability = availability.Value;
        if (speed.HasValue) partial.DownloadSpeed = speed.Value;
        var process = typeof(TorrentProcessor).GetMethod("ProcessSingleTorrentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)process.Invoke(processor, [partial, "tv", new TorrentProcessingStats(), CancellationToken.None, null])!;
        var marker = _db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.DownloadObservation);
        Assert.Equal(reset ? 0 : first, marker.StartedAtUtc);
        now = now.AddSeconds(35);
        torrent.ObservedAtUnixSeconds = now.ToUnixTimeSeconds();
        Assert.Equal(reset ? now.ToUnixTimeSeconds() + 60 : first + 60,
            DownloadStallTracker.ObserveDeadline(_db, cfg, torrent, now.ToUnixTimeSeconds(), 0, 60, additional: true));
    }

    [Theory]
    [InlineData("disabled-policy", true)]
    [InlineData("failed-read", true)]
    [InlineData("missing-client", true)]
    [InlineData("disabled-policy", false)]
    [InlineData("failed-read", false)]
    [InlineData("missing-client", false)]
    [InlineData("positive-state", true)]
    [InlineData("positive-state", false)]
    public async Task AdditionalStallEvidenceResetsOnlyAfterObservedInterruption(string interruption, bool metadata)
    {
        var clock = new Mock<TimeProvider>();
        var now = DateTimeOffset.UtcNow;
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        var torrent = new TorrentInfo
        {
            Hash = "synthetic",
            Name = "Synthetic",
            Category = "tv",
            State = metadata ? "metaDL" : "stalledDL",
            ClientInstanceId = "qBit",
            AddedOn = now.AddHours(-1).ToUnixTimeSeconds(),
            LastActivity = now.AddSeconds(-10).ToUnixTimeSeconds(),
            AmountLeft = metadata ? 0 : 100,
            Downloaded = 0
        };
        var first = now.ToUnixTimeSeconds();
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig { Host = "fixture", ManagedCategories = ["tv"] };
        config.ArrInstances["Sonarr"] = new ArrInstanceConfig { Category = "tv", Type = "sonarr" };
        config.ArrInstances["Sonarr"].Torrent.StalledDelay = metadata ? -1 : 1;
        config.ArrInstances["Sonarr"].Torrent.MetadataStallMinutes = metadata ? 1 : 0;
        config.ArrInstances["Sonarr"].Torrent.ResetStallOnDownloadProgress = !metadata;
        var registry = new Mock<ITorrentClientRegistry>();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("synthetic read interruption"));
        client.Setup(c => c.GetTorrentFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>());
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), clock: clock.Object);
        var process = typeof(TorrentProcessor).GetMethod("ProcessSingleTorrentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task ObserveAsync()
        {
            torrent.ObservedAtUnixSeconds = now.ToUnixTimeSeconds();
            await (Task)process.Invoke(processor, [torrent, "tv", new TorrentProcessingStats(), CancellationToken.None, null])!;
        }

        torrent.ObservedAtUnixSeconds = first;
        var clientConfig = config.GetTorrentClient("qBit");
        Assert.Equal(first + 60, DownloadStallTracker.ObserveDeadline(_db, clientConfig, torrent, first, 0, 60, additional: true));
        var baseDeadline = DownloadStallTracker.ObserveDeadline(_db, clientConfig, torrent, first, 0, 60, additional: false);
        Assert.NotNull(baseDeadline);
        var sibling = new TorrentInfo { ClientInstanceId = "other", Hash = torrent.Hash, Category = "tv", AddedOn = torrent.AddedOn, State = torrent.State, LastActivity = torrent.LastActivity, Downloaded = 0, AmountLeft = metadata ? 0 : 100 };
        sibling.ObservedAtUnixSeconds = first;
        Assert.NotNull(DownloadStallTracker.ObserveDeadline(_db, null, sibling, first, 0, 60, additional: true));

        now = now.AddSeconds(30);
        if (interruption == "failed-read")
        {
            var read = typeof(TorrentProcessor).GetMethod("ReadClientTorrentsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var failures = new List<Exception>();
            Assert.Empty(await (Task<List<TorrentInfo>>)read.Invoke(processor, ["qBit", client.Object, "tv", failures, new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), CancellationToken.None])!);
            Assert.Single(failures);
        }
        else if (interruption == "missing-client")
            await Assert.ThrowsAsync<TorrentProcessingUnavailableException>(() => processor.ProcessTorrentsAsync("tv"));
        else if (interruption == "positive-state")
        {
            var state = torrent.State;
            torrent.State = "checkingDL";
            await ObserveAsync();
            torrent.State = state;
        }
        else
        {
            config.ArrInstances["Sonarr"].Torrent.MetadataStallMinutes = 0;
            config.ArrInstances["Sonarr"].Torrent.ResetStallOnDownloadProgress = false;
            await ObserveAsync();
            config.ArrInstances["Sonarr"].Torrent.MetadataStallMinutes = metadata ? 1 : 0;
            config.ArrInstances["Sonarr"].Torrent.ResetStallOnDownloadProgress = !metadata;
        }
        var kind = metadata ? PersistedTorrentTimers.MetadataObservation : PersistedTorrentTimers.DownloadObservation;
        var marker = _db.TorrentTimers.AsNoTracking().Single(t => t.Client == "QBIT" && t.Kind == kind);
        var reset = interruption == "positive-state";
        Assert.Equal(reset ? (0L, 0L) : (first, first + 60), (marker.StartedAtUtc, marker.ExpiresAtUtc));
        var baseTimer = _db.TorrentTimers.AsNoTracking().Single(t => t.Client == "QBIT" && t.Kind == PersistedTorrentTimers.Download);
        Assert.Equal(reset ? 0 : baseDeadline!.Value, baseTimer.ExpiresAtUtc);
        Assert.Equal(reset ? 0 : baseDeadline!.Value - 60, baseTimer.StartedAtUtc);
        Assert.Equal(first, _db.TorrentTimers.AsNoTracking().Single(t => t.Client == "OTHER").StartedAtUtc);

        now = now.AddSeconds(35);
        torrent.ObservedAtUnixSeconds = now.ToUnixTimeSeconds();
        Assert.Equal(reset ? now.ToUnixTimeSeconds() + 60 : first + 60, DownloadStallTracker.ObserveDeadline(_db, clientConfig, torrent, now.ToUnixTimeSeconds(), 0, 60, additional: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClientInterruptionPreservesBothUploadObservationKinds(bool failedRead)
    {
        var clock = new Mock<TimeProvider>();
        var now = DateTimeOffset.UtcNow;
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        var first = now.ToUnixTimeSeconds();
        var config = new TorrentarrConfig(); config.Settings.Tagless = true;
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig { Host = "fixture", ManagedCategories = ["tv"] };
        var torrent = new TorrentInfo { ClientInstanceId = "qBit", Hash = "synthetic", Category = "tv", AddedOn = first - 3600 };
        var sibling = new TorrentInfo { ClientInstanceId = "other", Hash = torrent.Hash, Category = "tv", AddedOn = torrent.AddedOn };
        foreach (var kind in new[] { PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload, PersistedTorrentTimers.Download })
            Assert.NotNull(PersistedTorrentTimers.Observe(_db, torrent, kind, "fixture", first, first, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(_db, sibling, PersistedTorrentTimers.Upload, "fixture", first, first, 60));

        var registry = new Mock<ITorrentClientRegistry>();
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("synthetic read interruption"));
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>());
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), clock: clock.Object);
        now = now.AddSeconds(30);
        if (failedRead)
        {
            var read = typeof(TorrentProcessor).GetMethod("ReadClientTorrentsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.Empty(await (Task<List<TorrentInfo>>)read.Invoke(processor,
                ["qBit", client.Object, "tv", new List<Exception>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), CancellationToken.None])!);
        }
        else
            await Assert.ThrowsAsync<TorrentProcessingUnavailableException>(() => processor.ProcessTorrentsAsync("tv"));

        var markers = _db.TorrentTimers.AsNoTracking().Where(t => t.Client == "QBIT" && t.Kind != PersistedTorrentTimers.Download).ToList();
        Assert.Equal(2, markers.Count);
        Assert.All(markers, row => Assert.Equal((first, first + 60), (row.StartedAtUtc, row.ExpiresAtUtc)));
        Assert.Equal(first + 60, _db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
        Assert.Equal(first + 60, _db.TorrentTimers.AsNoTracking().Single(t => t.Client == "OTHER").ExpiresAtUtc);

        var freshAt = first + 65;
        foreach (var kind in new[] { PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload })
        {
            var fresh = PersistedTorrentTimers.Observe(_db, torrent, kind, "fixture", freshAt, first, 60)!;
            Assert.Equal((first, first + 60), (fresh.StartedAtUtc, fresh.ExpiresAtUtc));
        }
    }

    [Theory]
    [InlineData("partial", false)]
    [InlineData("absent", true)]
    [InlineData("readded", true)]
    [InlineData("paused", true)]
    [InlineData("unknown-upload-speed", true)]
    [InlineData("unknown-remaining", true)]
    [InlineData("positive-upload-speed", true)]
    public async Task PausedUploadRecheckOnlyResetsTimerForVerifiedChange(string observation, bool reset)
    {
        var now = DateTimeOffset.UtcNow;
        var first = now.ToUnixTimeSeconds() - 10;
        var clock = new Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(now);
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { Host = "fixture" };
        var registry = new Mock<ITorrentClientRegistry>();
        var client = new Mock<ITorrentClient>();
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "qBit",
            Hash = "synthetic",
            Category = "tv",
            State = "pausedUP",
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            AddedOn = first - 3600,
            Tags = "example",
            SuperSeeding = false,
            ContentPath = "/example"
        };
        Assert.NotNull(PersistedTorrentTimers.Observe(_db, torrent, PersistedTorrentTimers.Upload, "fixture", first, first, 60));
        TorrentInfo? current = observation == "absent" ? null : new() { Hash = torrent.Hash, AddedOn = torrent.AddedOn };
        if (observation == "readded") current!.AddedOn++;
        if (observation == "paused") current!.State = "pausedUP";
        if (observation is "unknown-upload-speed" or "unknown-remaining" or "positive-upload-speed")
        {
            current!.State = torrent.State;
            current.Category = torrent.Category;
            current.Progress = torrent.Progress;
            current.Tags = torrent.Tags;
            current.SuperSeeding = torrent.SuperSeeding;
            current.ContentPath = torrent.ContentPath;
            if (observation != "unknown-remaining") current.AmountLeft = 0;
            if (observation != "unknown-upload-speed") current.UploadSpeed = observation == "positive-upload-speed" ? 1 : 0;
            var service = new SeedingService(NullLogger<SeedingService>.Instance, _db, config, registry.Object);
            config.TorrentClients["qBit"].CategorySeeding.RemoveTorrent = 1;
            config.TorrentClients["qBit"].CategorySeeding.MaxUploadRatio = 1;
            current.Ratio = 2;
            Assert.Null(service.FinishedUploadLimitsMet(current, []));
        }
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(current);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), clock: clock.Object);
        var read = typeof(TorrentProcessor).GetMethod("ReadPausedUploadAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Null(await (Task<TorrentInfo?>)read.Invoke(processor, [client.Object, torrent, CancellationToken.None])!);
        Assert.Equal(reset ? 0 : first, _db.TorrentTimers.AsNoTracking().Single().StartedAtUtc);
    }

    [Fact]
    public async Task FailedSafeDeletion_LogsExactReasonOncePerThrottleWindow()
    {
        var torrent = new TorrentInfo
        {
            Hash = "blocked-removal",
            Name = "Movie",
            Category = "movies",
            State = "downloading",
            AmountLeft = 100,
            ClientInstanceId = "qBit",
            QBitInstanceName = "qBit",
            AddedOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
            LastActivity = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds()
        };
        var client = new StubQBittorrentClient(torrent);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(x => x.CanDeleteTorrentForIntentAsync(It.IsAny<TorrentInfo>(),
            TorrentRemovalIntent.RejectedByAllowlist, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(x => x.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), TorrentRemovalIntent.RejectedByAllowlist, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(false, true, 0, "Client rejected native content deletion: HTTP 403."));
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<TorrentProcessor>>();
        var processor = new TorrentProcessor(logger.Object,
            new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance), _db,
            new TorrentarrConfig(), new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, safeDeletion: deletion.Object);
        for (var i = 0; i < 2; i++)
            (await processor.DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, CancellationToken.None,
                intent: TorrentRemovalIntent.RejectedByAllowlist)).Should().BeFalse();
        deletion.Verify(x => x.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), TorrentRemovalIntent.RejectedByAllowlist, It.IsAny<CancellationToken>()), Times.Exactly(2));
        var warnings = logger.Invocations.Where(x => x.Method.Name == "Log"
            && x.Arguments[0] is Microsoft.Extensions.Logging.LogLevel.Warning).ToList();
        warnings.Should().ContainSingle();
        warnings[0].Arguments[2]?.ToString().Should().Contain("Client rejected native content deletion: HTTP 403");
    }

    [Fact]
    public async Task FinalStallGuardDatabaseContentionDefersWithoutClearingPriorRemovalIssueOrDispatching()
    {
        var path = Directory.CreateTempSubdirectory("torrentarr-final-stall-busy-");
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(path.FullName, "test.db")};Pooling=False").Options;
            await using var db = new TorrentarrDbContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            var config = new TorrentarrConfig { Settings = { Tagless = true } };
            const string clientId = "fixture", category = "movies";
            config.TorrentClients[clientId] = new() { Host = "fixture" };
            config.TorrentClients[clientId].CategorySeeding.RemoveTorrent = 3;
            config.ArrInstances["radarr"] = new() { Type = "radarr", Category = category };
            config.ArrInstances["radarr"].Torrent.StalledDelay = 1;
            config.ArrInstances["radarr"].Torrent.ResetStallOnDownloadProgress = true;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var torrent = new TorrentInfo
            {
                Hash = "final-stall",
                Name = "synthetic",
                ClientInstanceId = clientId,
                Category = category,
                EndpointBinding = new string('A', 64),
                AddedOn = now - 3600,
                LastActivity = now - 600,
                ObservedAtUnixSeconds = now - 10,
                State = "stalledDL",
                Progress = .1,
                Downloaded = 100,
                AmountLeft = 900,
                DownloadSpeed = 0,
                Ratio = 0,
                SeedingTime = 0,
                IsPrivate = false,
                SavePath = "/fixture",
                ContentPath = "/fixture/file"
            };
            // Earlier positive native inactivity proof succeeds before another writer locks the final decision.
            var prior = await PersistedTorrentTimers.RetryAsync(db, torrent, () => DownloadStallTracker.ObserveDeadline(db,
                config.TorrentClients[clientId], torrent, now - 10, 0, 60, additional: false), default,
                NullLogger<TorrentProcessor>.Instance, null);
            prior.Should().NotBeNull();
            prior!.Value.Should().BeLessThan(now);
            torrent.ObservedAtUnixSeconds = now;
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient(clientId)).Returns(client.Object);
            var issues = new Mock<IOperationalIssueReporter>();
            var realSeeding = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object, issues: issues.Object);
            await using var writer = new TorrentarrDbContext(options);
            RemovalDecision? decision = null;
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.StalledDownload, It.IsAny<CancellationToken>()))
                .Returns(async (TorrentInfo current, TorrentRemovalIntent intent, CancellationToken ct) =>
                {
                    await using var held = await writer.Database.BeginTransactionAsync(ct);
                    decision = await realSeeding.EvaluateRemovalAsync(current, intent, ct);
                    await held.RollbackAsync(ct);
                    return decision;
                });
            var deletion = new Mock<ISafeDeletionService>();
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config,
                new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object,
                safeDeletion: deletion.Object, issues: issues.Object);
            var deferred = (await FluentActions.Awaiting(() => processor.DeleteTorrentFromClientAsync(client.Object, torrent, true,
                default, intent: TorrentRemovalIntent.StalledDownload, requireObservation: true))
                .Should().ThrowAsync<TorrentProcessingDeferredException>()).Which;
            decision!.Blockers.Should().Contain(b => b.Code == "database.timer-contention");
            deferred.ClientIds.Should().Equal(clientId);
            deferred.RetiredClientIds.Should().BeEmpty();
            deletion.Invocations.Should().BeEmpty();
            client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code.StartsWith("torrent.removal.")), It.IsAny<CancellationToken>()), Times.Never);
            var original = await db.TorrentTimers.AsNoTracking().SingleAsync(t => t.Kind == PersistedTorrentTimers.Download);
            original.ExpiresAtUtc.Should().Be(prior!.Value);
        }
        finally { path.Delete(recursive: true); }
    }

    [Fact]
    public async Task StalledRemoval_DefersManagedFreeSpacePauseWithoutWarning()
    {
        var torrent = new TorrentInfo
        {
            Hash = "storage-paused",
            Category = "tv",
            State = "stalledDL",
            ClientInstanceId = "qBit",
            AddedOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
            Tags = TorrentTags.FreeSpacePaused
        };
        var issues = new Mock<IOperationalIssueReporter>();
        var deletion = new Mock<ISafeDeletionService>();
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<TorrentProcessor>>();
        var processor = new TorrentProcessor(logger.Object,
            new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance), _db, new TorrentarrConfig(),
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            safeDeletion: deletion.Object, issues: issues.Object);
        (await processor.DeleteTorrentFromClientAsync(new StubQBittorrentClient(torrent), torrent, true, CancellationToken.None,
            intent: TorrentRemovalIntent.StalledDownload)).Should().BeFalse();
        deletion.Invocations.Should().BeEmpty();
        issues.Verify(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()), Times.Never);
        logger.Invocations.Where(i => i.Method.Name == "Log" && i.Arguments[0] is Microsoft.Extensions.Logging.LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task StalledRemoval_ForwardsIntentToSafeDeletion()
    {
        var torrent = new TorrentInfo
        {
            Hash = "stalled-removal",
            Name = "Stalled",
            Category = "tv",
            State = "stalledDL",
            AmountLeft = 100,
            ClientInstanceId = "qBit",
            QBitInstanceName = "qBit",
            AddedOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
            LastActivity = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds()
        };
        var client = new StubQBittorrentClient(torrent);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(x => x.CanDeleteTorrentForIntentAsync(It.IsAny<TorrentInfo>(),
            TorrentRemovalIntent.StalledDownload, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(x => x.RemoveObservedTorrentAsync(It.Is<TorrentInfo>(t => t.Hash == torrent.Hash), TorrentRemovalIntent.StalledDownload, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(true, false, 0));
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance,
            new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance), _db,
            new TorrentarrConfig(), new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, safeDeletion: deletion.Object);
        (await processor.DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, CancellationToken.None,
            intent: TorrentRemovalIntent.StalledDownload)).Should().BeTrue();
        deletion.VerifyAll();
    }

    private static void RegisterTestClient(
        QBittorrentConnectionManager manager,
        string instanceName,
        QBittorrentClient client)
    {
        var clientsField = typeof(QBittorrentConnectionManager)
            .GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var clients = (Dictionary<string, Torrentarr.Core.Interfaces.ITorrentClient>)clientsField.GetValue(manager)!;
        clients[instanceName] = client;
    }

    private sealed class LegacyPriorityEndpoint(TorrentInfo torrent, Func<List<TorrentFileRecord>> files, ITorrentClient priorities)
        : QBittorrentClient("127.0.0.1", 10003, "fixture", "fixture", instanceId: "qBit"), ITorrentClient
    {
        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<TorrentInfo> { torrent });
        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default) => Task.FromResult<TorrentInfo?>(torrent);
        public override Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
            => Task.FromResult(files().Select(file => new TorrentFile { Index = file.Index, Name = file.Name, Size = file.Size, Progress = file.Progress, Priority = file.Priority }).ToList());
        public override Task<bool> SetFilePriorityAsync(string hash, int[] fileIds, int priority, CancellationToken ct = default)
            => priorities.SetFilePriorityAsync(hash, fileIds, priority, ct);
        Task<string> ITorrentClient.GetVersionAsync(CancellationToken ct) => Task.FromResult("v4.2.5");
        Task<NativeFileStorageLayout?> ITorrentClient.GetNativeFileStorageLayoutAsync(CancellationToken ct)
            => Task.FromResult<NativeFileStorageLayout?>(new(NativeUnwantedFolderMode.LegacyExposed, false, "/downloads"));
    }

    private sealed class StubQBittorrentClient : QBittorrentClient
    {
        private readonly List<TorrentInfo> _torrents;
        public string? UnavailableHash { get; set; }
        public Func<string, List<TorrentFile>>? FileProvider { get; set; }
        public override Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
            => FileProvider == null ? base.GetTorrentFilesAsync(hash, ct) : Task.FromResult(FileProvider(hash));

        public StubQBittorrentClient(params TorrentInfo[] torrents) : this(1, torrents) { }

        public StubQBittorrentClient(int port, params TorrentInfo[] torrents)
            : base("127.0.0.1", port, "u", "p")
        {
            _torrents = torrents.ToList();
            foreach (var torrent in _torrents)
            {
                torrent.EndpointBinding ??= TagAssignmentCommands.Scope("qbittorrent|" + TagLockEndpoint);
                if (torrent.AddedOn <= 0) torrent.AddedOn = 1;
            }
        }

        public override Task<List<TorrentInfo>> GetTorrentsAsync(
            string? category = null,
            string? sort = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_torrents);

        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
            => string.Equals(UnavailableHash, hash, StringComparison.OrdinalIgnoreCase)
                ? Task.FromException<TorrentInfo?>(new IOException("fixture read unavailable"))
                : Task.FromResult(_torrents.SingleOrDefault(torrent => torrent.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)));
    }
}

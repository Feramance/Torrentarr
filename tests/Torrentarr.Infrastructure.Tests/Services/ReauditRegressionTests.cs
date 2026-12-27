using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class ReauditRegressionTests
{
    private static readonly SearchCandidate[] Candidates = [new() { ArrId = 42, Type = "Movie", Reason = "Retry" }];
    private static Mock<IOperationalIssueReporter> Reporter(List<string> reports, List<string> resolutions)
    {
        var mock = new Mock<IOperationalIssueReporter>();
        mock.Setup(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>())).Callback<OperationalIssueReport, CancellationToken>((r, _) => reports.Add(r.Code)).Returns(Task.CompletedTask);
        mock.Setup(r => r.ResolveAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>())).Callback<OperationalIssueReport, CancellationToken>((r, _) => resolutions.Add(r.Code)).Returns(Task.CompletedTask);
        return mock;
    }
    private static DbContextOptions<TorrentarrDbContext> Options() => new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static ArrInstanceConfig Config(string type, string url) => new() { Type = type, URI = url, APIKey = "test", Category = "media", ReSearch = true };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task BackgroundSyncRetiresMissingPathHoldOnlyAfterQueueAndClientVerification(bool uncertain, bool named)
    {
        using var stub = new ArrStub { QueueOutputPath = "" };
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        config.TorrentClients["owner"] = new() { Host = "fixture" };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config);
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            State = "stalledDL",
            AddedOn = 42,
            ContentPath = "/downloads/current"
        };
        var client = new Mock<ITorrentClient>();
        var reads = 0;
        client.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>()))
            .Returns(() => ++reads == 1 ? Task.FromException<TorrentInfo?>(new IOException()) : Task.FromResult<TorrentInfo?>(torrent));
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        ArrImportService Imports() => new(NullLogger<ArrImportService>.Instance, config, registry.Object, db, issues: reporter);
        await Imports().PrepareStalledBlocklistAsync(torrent, "media");
        var restarted = Imports();
        await restarted.ReconcileImportRescuesAsync("media");
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        if (named)
        {
            stub.QueueDownloadClient = "qBit";
            stub.QueueClientHost = "fixture";
            torrent.State = "stoppedDL";
        }
        else stub.SuccessfulRows.Add(1);
        await restarted.ReconcileImportRescuesAsync("media");
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
        if (uncertain)
            MaintenancePersistence.Write(db, MaintenancePersistence.Key("owner", "ABC", "stalled-queue"),
                new { Arr = "Arr", Stage = "prepared", InFlightRow = 1 });
        await restarted.ReconcileImportRescuesAsync("media");
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync();
        issue.ResolvedAt.HasValue.Should().Be(!uncertain);
        stub.Deletes.Should().Be(0);
        stub.Searches.Should().Be(0);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("null")]
    [InlineData("{\"AffectedArrInstances\":[null]}")]
    [InlineData("{\"Detail\":\"An earlier blocklist response is uncertain.\"}", true)]
    public async Task BackgroundQueueRecoveryIsolatesUnreadableHoldEvidence(string rawEvidence, bool stillQueued = false)
    {
        using var stub = new ArrStub { QueueHash = "BAD", QueueOutputPath = "", QueueDownloadClient = "qBit", QueueClientHost = "fixture" };
        if (!stillQueued) stub.SuccessfulRows.Add(1); // Complete, empty queue snapshot.
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        const string canonical = "Äowner";
        const string alias = "äowner"; // .NET identity matches; SQLite NOCASE does not.
        config.TorrentClients[canonical] = new() { Host = "fixture" };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config);
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((TorrentInfo?)null);
        client.Setup(c => c.GetTorrentAsync("BAD", It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentInfo
        {
            Hash = "BAD",
            ClientInstanceId = canonical,
            Category = "media",
            AddedOn = 42,
            State = "stoppedDL",
            ContentPath = "/downloads/current"
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(It.Is<string>(id => id.Equals(canonical, StringComparison.OrdinalIgnoreCase)))).Returns(client.Object);
        var old = DateTime.UtcNow.AddMinutes(-1);
        OperationalIssue Hold(string hash, string clientId, string? evidence) => new()
        {
            Code = "import.stalled-blocklist",
            ArrInstance = "Arr",
            ClientInstance = clientId,
            SubjectType = "torrent",
            SubjectId = hash,
            LastObserved = old,
            EvidenceJson = evidence
        };
        db.OperationalIssues.AddRange(Hold("BAD", alias, rawEvidence), Hold("BAD", canonical,
            """{"Detail":"An Arr queue row for this hash has no verifiable full output path."}"""),
            Hold("GOOD", canonical, null));
        await db.SaveChangesAsync();

        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, db, issues: reporter);
        await imports.ReconcileImportRescuesAsync("media");

        var holds = await db.OperationalIssues.AsNoTracking().ToListAsync();
        holds.Single(i => i.SubjectId == "GOOD").ResolvedAt.Should().NotBeNull();
        holds.Single(i => i.SubjectId == "GOOD").Resolution.Should().Be(ArrImportService.VerifiedQueueAbsence);
        holds.Where(i => i.SubjectId == "BAD").Should().OnlyContain(i => i.ResolvedAt == null);
        holds.Single(i => i.ClientInstance == alias).EvidenceJson.Should().Be(rawEvidence);
        client.Verify(c => c.GetTorrentAsync("GOOD", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.GetTorrentAsync("BAD", It.IsAny<CancellationToken>()), Times.Never);
        stub.DeleteAttempts.Should().Be(0);
        stub.Searches.Should().Be(0);
        stub.Puts.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundQueueAttributionReportsOnlyIndependentlyVerifiedArrsForTheClientHash(bool resolves)
    {
        using var owner = new ArrStub
        {
            QueueClientHost = "fixture-one",
            QueueOutputPath = resolves ? "" : "/unmatched/Sample",
            RemotePathMappings = """[{"host":"fixture-one","remotePath":"/client-one","localPath":"/arr-a"}]"""
        };
        using var sibling = new ArrStub { QueueClientHost = "fixture-one", QueueDownloadClient = "qBit", QueueOutputPath = "/arr-b/Sample" };
        using var independent = new ArrStub { QueueClientHost = "fixture-two", QueueDownloadClient = "qBit", QueueOutputPath = "/arr-c/Sample" };
        using var caseMismatch = new ArrStub
        {
            QueueClientHost = "fixture-one",
            QueueOutputPath = "/arr-d/sample",
            RemotePathMappings = """[{"host":"fixture-one","remotePath":"/client-one","localPath":"/arr-d"}]"""
        };
        var config = new TorrentarrConfig();
        config.ArrInstances["owner-arr"] = Config("radarr", owner.Url);
        config.ArrInstances["sibling-arr"] = Config("radarr", sibling.Url);
        config.ArrInstances["sibling-arr"].Category = "sibling";
        config.ArrInstances["independent-arr"] = Config("radarr", independent.Url);
        config.ArrInstances["independent-arr"].Category = "independent";
        config.ArrInstances["wrong-case-arr"] = Config("radarr", caseMismatch.Url);
        config.ArrInstances["wrong-case-arr"].Category = "wrong-case";
        config.TorrentClients["one"] = new() { Host = "fixture-one" };
        config.TorrentClients["two"] = new() { Host = "fixture-two" };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config);
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "one",
            Category = "media",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/client-one/Sample"
        };
        var target = new Mock<ITorrentClient>();
        target.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var other = new Mock<ITorrentClient>();
        other.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentInfo
        { Hash = "ABC", ClientInstanceId = "two", Category = "independent", AddedOn = 51, ContentPath = "/client-two/Sample" });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(target.Object);
        registry.Setup(r => r.GetClient("two")).Returns(other.Object);
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, db, issues: reporter);

        await imports.PrepareStalledBlocklistAsync(torrent, "media");
        if (resolves) owner.QueueDownloadClient = "qBit";
        else owner.QueueOutputPath = "/arr-a/Sample";
        await imports.ReconcileImportRescuesAsync("media");

        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync();
        issue.ClientInstance.Should().Be("one");
        issue.ArrInstance.Should().Be("owner-arr");
        issue.ResolvedAt.HasValue.Should().Be(resolves);
        issue.Evidence!.AffectedArrInstances.Should().Equal("owner-arr", "sibling-arr");
        issue.Occurrences.Should().Be(1);
        if (!resolves)
        {
            // Another ordinary report of the same hold cannot erase the verified Arr observations.
            owner.QueueOutputPath = "/unmatched/Sample";
            await imports.PrepareStalledBlocklistAsync(torrent, "media");
            var repeated = await db.OperationalIssues.AsNoTracking().SingleAsync();
            repeated.Evidence!.AffectedArrInstances.Should().Equal("owner-arr", "sibling-arr");
            repeated.Occurrences.Should().Be(2);

            // A complete later queue read can remove a historical match; a failed read cannot.
            owner.QueueOutputPath = "/arr-a/Sample";
            sibling.SuccessfulRows.Add(1);
            var expired = System.Text.Json.JsonSerializer.Serialize(repeated.Evidence with { AffectedArrCheckedAt = DateTime.UtcNow.AddMinutes(-6) });
            await db.OperationalIssues.Where(row => row.Id == repeated.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceJson, expired));
            await imports.ReconcileImportRescuesAsync("media");
            (await db.OperationalIssues.AsNoTracking().SingleAsync()).Evidence!.AffectedArrInstances.Should().Equal("owner-arr");
        }
        new[] { owner, sibling, independent, caseMismatch }.Should().OnlyContain(arr => arr.Deletes == 0 && arr.Searches == 0 && arr.Puts == 0);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("absence")]
    [InlineData("target")]
    [InlineData("registry")]
    [InlineData("unchanged")]
    [InlineData("preserve-prior")]
    public async Task AffectedQueueAttributionRequiresCurrentCopiesAfterMapping(string scenario)
    {
        using var owner = new ArrStub
        {
            QueueClientHost = "fixture-one",
            QueueOutputPath = "/unmatched/Sample",
            RemotePathMappings = """[{"host":"fixture-one","remotePath":"/client-one","localPath":"/arr-a"}]"""
        };
        var config = new TorrentarrConfig();
        config.ArrInstances["owner-arr"] = Config("radarr", owner.Url);
        config.TorrentClients["one"] = new() { Host = "fixture-one" };
        config.TorrentClients["two"] = new() { Host = "fixture-two" };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config);
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "one",
            Category = "media",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/client-one/Sample"
        };
        var target = new Mock<ITorrentClient>();
        target.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var sibling = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "two",
            Category = "independent",
            AddedOn = 51,
            ContentPath = "/client-two/Sample"
        };
        TorrentInfo? siblingNow = scenario == "absence" ? null : sibling;
        var other = new Mock<ITorrentClient>();
        other.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(() => siblingNow);
        ITorrentClient registeredOther = other.Object;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(target.Object);
        registry.Setup(r => r.GetClient("two")).Returns(() => registeredOther);
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, db, issues: reporter);

        await imports.PrepareStalledBlocklistAsync(torrent, "media");
        owner.QueueOutputPath = "/arr-a/Sample";
        if (scenario == "preserve-prior")
        {
            await imports.ReconcileImportRescuesAsync("media");
            var previous = await db.OperationalIssues.AsNoTracking().SingleAsync();
            previous.Evidence!.AffectedArrInstances.Should().Equal("owner-arr");
            var expired = System.Text.Json.JsonSerializer.Serialize(previous.Evidence with { AffectedArrCheckedAt = DateTime.UtcNow.AddMinutes(-6) });
            await db.OperationalIssues.Where(row => row.Id == previous.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceJson, expired));
        }
        owner.OnRemotePathMappingsRead = () =>
        {
            if (scenario is "path" or "absence" or "preserve-prior")
            {
                sibling.ContentPath = "/arr-a/Sample";
                siblingNow = sibling;
            }
            if (scenario == "target") torrent.AddedOn++;
            if (scenario == "registry") registeredOther = Mock.Of<ITorrentClient>();
        };
        await imports.ReconcileImportRescuesAsync("media");

        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync();
        if (scenario is "unchanged" or "preserve-prior") issue.Evidence!.AffectedArrInstances.Should().Equal("owner-arr");
        else (issue.Evidence!.AffectedArrInstances ?? []).Should().BeEmpty();
        issue.ResolvedAt.Should().BeNull();
        owner.DeleteAttempts.Should().Be(0);
        owner.Searches.Should().Be(0);
        owner.Puts.Should().Be(0);
    }

    [Fact]
    public async Task WorkerRechecksCapacityAndCatalogIndependentlyWithoutSearchCandidates()
    {
        using var stub = new ArrStub { RejectCapacity = true };
        var config = new TorrentarrConfig();
        var arr = Config("radarr", stub.Url);
        config.ArrInstances["Arr"] = arr;
        arr.Search.SearchMissing = false;
        config.Settings.LoopSleepTimer = 0;
        using var db = new TorrentarrDbContext(Options());
        using var services = new ServiceCollection().AddLogging().AddSingleton(db).AddSingleton(config)
            .AddSingleton<IOperationalIssueReporter, OperationalIssueReporter>()
            .AddSingleton(Mock.Of<ITorrentClientRegistry>()).AddSingleton(Mock.Of<ISafeDeletionService>())
            .AddSingleton(Mock.Of<IArrMediaService>()).AddSingleton(new DatabaseRestartCoordinator())
            .AddScoped<ArrSyncService>().AddScoped<QualityProfileSwitcherService>()
            .AddScoped<ISearchExecutor, SearchExecutor>().BuildServiceProvider();
        using var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, arr,
            new WorkerContext { InstanceName = "Arr" }, services, manager, Mock.Of<IConnectivityService>(),
            new SearchYearCursor(), new WorkerRuntimeMetrics());
        db.OperationalIssues.Add(new() { ArrInstance = "Arr", Code = "search.capacity", SubjectType = "search" });
        await db.SaveChangesAsync();
        var result = await worker.ProcessSearchAsync(default, null);
        result!.CapacityUnavailable.Should().BeTrue();
        (await db.OperationalIssues.SingleAsync()).ResolvedAt.Should().BeNull();
        stub.RejectCapacity = false;
        stub.RejectCatalog = true;
        await FluentActions.Awaiting(() => worker.ProcessSearchAsync(default)).Should().ThrowAsync<Exception>();
        (await db.OperationalIssues.SingleAsync(i => i.Code == "search.capacity")).ResolvedAt.Should().NotBeNull();
        var catalog = await db.OperationalIssues.SingleAsync(i => i.Code == "arr.sync.catalog");
        catalog.Evidence!.Failure!.HttpStatus.Should().Be(502);
        stub.RejectCatalog = false;
        await worker.ProcessSearchAsync(default);
        catalog.ResolvedAt.Should().NotBeNull();
        stub.Searches.Should().Be(0);
    }

    [Theory]
    [InlineData("unique", true)]
    [InlineData("duplicate", false)]
    [InlineData("unavailable", false)]
    [InlineData("row-changed", false)]
    [InlineData("row-refreshed", true)]
    [InlineData("recovered", false)]
    [InlineData("stopped-after-prepare", false)]
    [InlineData("zero-after-prepare", false)]
    [InlineData("unknown-after-prepare", false)]
    [InlineData("tagged-after-prepare", false)]
    [InlineData("tagless-after-prepare", false)]
    [InlineData("storage-claim-past-stall-delay", false)]
    [InlineData("another-client-storage-claim", true)]
    [InlineData("previous-incarnation-storage-claim", true)]
    [InlineData("stale-after-resume", false)]
    [InlineData("delay-not-met-after-resume", false)]
    [InlineData("fresh-stall-after-resume", true)]
    [InlineData("removed", true)]
    [InlineData("native-category-changed-before-removal", false)]
    [InlineData("before-dispatch", false)]
    [InlineData("after-dispatch", true)]
    [InlineData("readded-after-dispatch", false)]
    [InlineData("stale-path", false)]
    [InlineData("missing-path", false)]
    [InlineData("named-pathless-copy", true)]
    [InlineData("named-path-enriched", true)]
    [InlineData("named-same-path-copy", true)]
    [InlineData("named-other-client", false)]
    [InlineData("named-duplicate-endpoint", false)]
    [InlineData("named-unmapped-path-present", false)]
    [InlineData("named-client-reassigned", false)]
    [InlineData("named-cross-mount", true)]
    [InlineData("named-cross-mount-unverified", false)]
    [InlineData("distinct-copy", true)]
    [InlineData("cross-mount", true)]
    [InlineData("cross-mount-case", false)]
    [InlineData("cross-mount-prefix", false)]
    [InlineData("cross-mount-alias", false)]
    [InlineData("cross-mount-changed", false)]
    public async Task StalledBlocklistRequiresVerifiedClientAndQueueRow(string scenario, bool shouldBlocklist)
    {
        using var stub = new ArrStub();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Arr"] = Config("radarr", stub.Url);
        cfg.ArrInstances["Arr"].Torrent.ReSearchStalled = true;
        cfg.ArrInstances["Arr"].Torrent.StalledDelay = 15;
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        cfg.TorrentClients["other"] = new() { Host = "http://other.example" };
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/downloads/current",
            LastActivity = 100,
            ObservedAtUnixSeconds = 3700
        };
        if (scenario == "native-category-changed-before-removal")
        {
            cfg.TorrentClients["owner"].MatchSubcategories = true;
            torrent.Category = "media/child";
        }
        TorrentInfo? current = torrent;
        var owner = new Mock<ITorrentClient>();
        owner.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        var other = new Mock<ITorrentClient>();
        other.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>()))
            .ReturnsAsync(scenario is "duplicate" or "distinct-copy" or "named-pathless-copy" or "named-same-path-copy" or "cross-mount-alias" ? new TorrentInfo
            {
                Hash = "ABC",
                State = "uploading",
                ContentPath = scenario switch
                {
                    "distinct-copy" => "/other/copy",
                    "cross-mount-alias" => "/other/current",
                    _ => torrent.ContentPath
                }
            } : null);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(owner.Object);
        if (scenario != "unavailable") registry.Setup(r => r.GetClient("other")).Returns(other.Object);

        await using (var original = new TorrentarrDbContext(options))
        {
            await original.Database.EnsureCreatedAsync();
            if (scenario == "stale-path") stub.QueueOutputPath = "/old/torrent";
            if (scenario == "missing-path") stub.QueueOutputPath = "";
            if (scenario.StartsWith("named-", StringComparison.Ordinal))
            {
                if (scenario is not ("named-same-path-copy" or "named-unmapped-path-present" or "named-cross-mount" or "named-cross-mount-unverified")) stub.QueueOutputPath = "";
                stub.QueueDownloadClient = "qBit";
                stub.QueueClientHost = scenario switch
                {
                    "named-other-client" => "other.example",
                    "named-unmapped-path-present" => "unmapped.example",
                    _ => "owner.example"
                };
                if (scenario == "named-duplicate-endpoint") cfg.TorrentClients["other"].Host = "http://owner.example";
                if (scenario is "named-cross-mount" or "named-cross-mount-unverified")
                {
                    stub.QueueOutputPath = "/arr-box/current";
                    if (scenario == "named-cross-mount")
                        stub.RemotePathMappings = """[{"host":"owner.example","remotePath":"/downloads","localPath":"/arr-box"}]""";
                }
            }
            if (scenario.StartsWith("cross-mount", StringComparison.Ordinal))
            {
                stub.QueueClientHost = "owner.example";
                stub.QueueOutputPath = scenario switch
                {
                    "cross-mount-case" => "/arr-box/Current",
                    "cross-mount-prefix" => "/arr-box-extra/current",
                    _ => "/arr-box/current"
                };
                stub.RemotePathMappings = """
                    [{"host":"owner.example","remotePath":"/downloads","localPath":"/arr-box"},
                     {"host":"other.example","remotePath":"/other","localPath":"/arr-box"}]
                    """;
            }
            var service = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, original);
            await service.PrepareStalledBlocklistAsync(torrent, "media");
            if (scenario is "after-dispatch" or "readded-after-dispatch" or "row-changed" or "cross-mount-changed")
                await ArrImportService.RecordStalledDeletionAsync(original, torrent, cfg.TorrentClients["owner"],
                    requireStall: true, rejected: false, default);
        }

        if (scenario is "row-changed" or "row-refreshed") stub.QueueId = 2;
        if (scenario == "cross-mount-changed")
        {
            stub.QueueOutputPath = "/replacement/current";
            stub.RemotePathMappings = """[{"host":"owner.example","remotePath":"/downloads","localPath":"/replacement"}]""";
        }
        if (scenario == "named-path-enriched") stub.QueueOutputPath = torrent.ContentPath;
        if (scenario == "named-client-reassigned") stub.QueueClientHost = "other.example";
        if (scenario == "recovered") torrent.State = "uploading";
        if (scenario == "stopped-after-prepare") torrent.State = "stoppedDL";
        if (scenario == "zero-after-prepare") torrent.AmountLeft = 0;
        if (scenario == "unknown-after-prepare")
            current = new TorrentInfo
            {
                Hash = torrent.Hash,
                ClientInstanceId = torrent.ClientInstanceId,
                Category = torrent.Category,
                AddedOn = torrent.AddedOn,
                State = torrent.State,
                ContentPath = torrent.ContentPath,
                LastActivity = torrent.LastActivity
            };

        if (scenario == "tagged-after-prepare") torrent.Tags = TorrentTags.FreeSpacePaused;
        if (scenario == "native-category-changed-before-removal") torrent.Category = "media /child";
        if (scenario is "removed" or "native-category-changed-before-removal" or "before-dispatch" or "after-dispatch" or "row-changed" or "cross-mount-changed") current = null;
        if (scenario == "readded-after-dispatch")
            current = new TorrentInfo { Hash = torrent.Hash, Category = torrent.Category, AddedOn = 99, ContentPath = torrent.ContentPath };
        await using var db = new TorrentarrDbContext(options);
        if (scenario == "tagless-after-prepare")
        {
            db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = torrent.ClientInstanceId, FreeSpacePaused = true });
            await db.SaveChangesAsync();
        }
        if (scenario is "storage-claim-past-stall-delay" or "another-client-storage-claim" or "previous-incarnation-storage-claim")
            MaintenancePersistence.Write(db, MaintenancePersistence.Key(
                scenario == "another-client-storage-claim" ? "other" : "owner", torrent.Hash, "free-space-pause"),
                new PauseOwnership { Owned = true, AddedOn = scenario == "previous-incarnation-storage-claim" ? 41 : torrent.AddedOn });
        if (scenario is "stale-after-resume" or "delay-not-met-after-resume" or "fresh-stall-after-resume")
        {
            const long resumedAt = 3700;
            var fullDelay = cfg.ArrInstances["Arr"].Torrent.StalledDelay * 60L;
            torrent.ObservedAtUnixSeconds = scenario switch
            {
                "stale-after-resume" => resumedAt - 1,
                "delay-not-met-after-resume" => resumedAt + fullDelay - 1,
                _ => resumedAt + fullDelay
            };
            MaintenancePersistence.Write(db, FreeSpacePauseGuard.Key(torrent),
                new PauseOwnership { AddedOn = torrent.AddedOn, ResumedAt = resumedAt });
        }
        var issues = new Mock<IOperationalIssueReporter>();
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db, issues: issues.Object);
        if (scenario is "before-dispatch" or "after-dispatch" or "readded-after-dispatch" or "row-changed" or "cross-mount-changed")
            await imports.ReconcileImportRescuesAsync("media");
        else
            await imports.ProcessStalledBlocklistAsync(torrent, "media", removed: scenario is "removed" or "native-category-changed-before-removal");

        stub.Deletes.Should().Be(shouldBlocklist ? 1 : 0);
        if (scenario is "tagged-after-prepare" or "tagless-after-prepare" or "storage-claim-past-stall-delay"
            or "stale-after-resume" or "delay-not-met-after-resume")
            issues.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "import.stalled-blocklist"), It.IsAny<CancellationToken>()), Times.Never);
        var retries = await db.SonarrSearchRetries.ToListAsync();
        if (shouldBlocklist)
        {
            stub.LastDelete.Should().Contain(scenario == "row-refreshed" ? "/queue/2" : "/queue/1").And.Contain("removeFromClient=false");
            retries.Should().ContainSingle().Which.BlocklistPending.Should().BeFalse();
        }
        else
            retries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StalledBlocklistKeepsIndependentOutcomesForVerifiedArrServers(bool siblingReachable)
    {
        using var primary = new ArrStub
        {
            QueueDownloadClient = "qBit",
            QueueClientHost = "owner.example",
            QueueOutputPath = "",
            FailedRow = 1,
            FailureStatus = 503
        };
        using var secondary = new ArrStub { QueueDownloadClient = "qBit", QueueClientHost = "owner.example", QueueOutputPath = "" };
        using var otherClientArr = new ArrStub { QueueDownloadClient = "qBit", QueueClientHost = "other.example", QueueOutputPath = "" };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Primary"] = Config("radarr", primary.Url);
        cfg.ArrInstances["Secondary"] = Config("radarr", secondary.Url);
        cfg.ArrInstances["Secondary"].Category = "secondary";
        cfg.ArrInstances["Alias"] = Config("radarr", secondary.Url + "/");
        cfg.ArrInstances["Alias"].Category = "alias";
        cfg.ArrInstances["Other"] = Config("radarr", otherClientArr.Url);
        cfg.ArrInstances["Other"].Category = "other";
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        cfg.TorrentClients["other"] = new() { Host = "http://other.example" };
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/downloads/current",
            LastActivity = 100,
            ObservedAtUnixSeconds = 3700
        };
        TorrentInfo? current = torrent;
        var owner = new Mock<ITorrentClient>();
        owner.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        var other = new Mock<ITorrentClient>();
        other.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(owner.Object);
        if (siblingReachable) registry.Setup(r => r.GetClient("other")).Returns(other.Object);

        await using (var original = new TorrentarrDbContext(options))
        {
            await original.Database.EnsureCreatedAsync();
            foreach (var arr in new[] { "Secondary", "Alias", "Other" })
                original.MovieQueue.Add(new() { ArrInstance = arr, DownloadId = "abc" });
            await original.SaveChangesAsync();
            var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, original);
            await imports.PrepareStalledBlocklistAsync(torrent, "media");
            await ArrImportService.RecordStalledDeletionAsync(original, torrent, cfg.TorrentClients["owner"],
                requireStall: true, rejected: false, default);
            current = null;
            await imports.ProcessStalledBlocklistAsync(torrent, "media", removed: true);
        }
        // A successful peer Arr cannot erase an uncertain outcome from the other server.
        await using var restarted = new TorrentarrDbContext(options);
        primary.FailedRow = null;
        var afterRestart = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, restarted);
        await afterRestart.ReconcileImportRescuesAsync("media");
        await afterRestart.ReconcileImportRescuesAsync("secondary");
        await afterRestart.ReconcileImportRescuesAsync("alias");
        primary.DeleteAttempts.Should().Be(1);
        secondary.DeleteAttempts.Should().Be(1);
        secondary.LastDelete.Should().Contain("removeFromClient=false");
        otherClientArr.DeleteAttempts.Should().Be(0);
        other.Verify(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        var retry = (await restarted.SonarrSearchRetries.ToListAsync()).Should().ContainSingle().Which;
        retry.ArrInstance.Should().Be("Alias");
        retry.OwnerCategory.Should().Be("alias");
    }

    [Fact]
    public async Task ConfiguredQueueRejectionDoesNotDeleteOrBlocklistWithUnmetHnr()
    {
        using var arr = new ArrStub { QueueDownloadClient = "qBit", QueueClientHost = "owner.example", QueueOutputPath = "", QueueState = "importPending" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Arr"] = Config("radarr", arr.Url);
        cfg.ArrInstances["Arr"].ArrErrorCodesToBlocklist = ["fixture rejection"];
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            State = "stalledUP",
            ContentPath = "/downloads/current",
            SavePath = "/downloads"
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([new("hnr.seed-time", "Seed time still required.", "Keep seeding.")]));
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(seeding.Object).BuildServiceProvider();
        var deletion = new SafeDeletionService(registry.Object, Mock.Of<ITorrentInventoryService>(), Mock.Of<IPathMappingService>(),
            cfg, NullLogger<SafeDeletionService>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, cfg, db, new DatabaseRestartCoordinator(),
            registry.Object, deletion, imports: imports);
        await sync.SyncQueueAsync("Arr");
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        arr.DeleteAttempts.Should().Be(0);
        (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.EndsWith("|stalled-queue")))
            .Data.Should().Contain("\"Stage\":\"prepared\"");
    }

    [Theory]
    [InlineData(1, "importing", false)]
    [InlineData(3, "importing", false)]
    [InlineData(3, "importPending", true)]
    public async Task ErrorBlocklistRechecksTheFreshQueueFailureAtTheMutationBoundary(
        int unchangedReads, string refreshedState, bool expectedRemoval)
    {
        using var arr = new ArrStub
        {
            QueueDownloadClient = "qBit",
            QueueClientHost = "owner.example",
            QueueOutputPath = "",
            QueueState = "importPending",
            RefreshedQueueState = refreshedState,
            QueueReadsBeforeStateChange = unchangedReads
        };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Arr"] = Config("radarr", arr.Url);
        cfg.ArrInstances["Arr"].ArrErrorCodesToBlocklist = ["fixture rejection"];
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        cfg.TorrentClients["owner"].Maintenance.RecycleBin.Enabled = true;
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            State = "stalledUP",
            ContentPath = "/downloads/current",
            SavePath = "/downloads"
        };
        var client = new Mock<ITorrentClient>();
        var removed = false;
        client.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(() => removed ? null : torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(service => service.RemoveConfiguredQueueRejectionAsync(torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(),
            It.IsAny<CancellationToken>())).Returns(async (TorrentInfo _, Func<CancellationToken, Task<bool>> verify, CancellationToken token) =>
            {
                (await verify(token)).Should().BeTrue();
                removed = true;
                var changed = await ArrImportService.RecordStalledDeletionAsync(db, torrent, cfg.TorrentClients["owner"],
                    requireStall: false, rejected: false, token, configuredQueueRejection: true);
                changed.Should().Be(1);
                return new SafeDeletionResult(true, false, 1);
            });
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, cfg, db, new DatabaseRestartCoordinator(),
            registry.Object, deletion.Object, imports: imports);
        await sync.SyncQueueAsync("Arr");
        deletion.Verify(service => service.RemoveConfiguredQueueRejectionAsync(torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(),
            It.IsAny<CancellationToken>()), expectedRemoval ? Times.Once() : Times.Never());
        arr.DeleteAttempts.Should().Be(expectedRemoval ? 1 : 0);
    }

    [Fact]
    public async Task OrdinaryConfiguredQueueRejectionDoesNotInheritAnUnrelatedHistoryHold()
    {
        using var arr = new ArrStub
        {
            QueueDownloadClient = "qBit",
            QueueClientHost = "owner.example",
            QueueOutputPath = "",
            QueueState = "importBlocked"
        };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Arr"] = Config("radarr", arr.Url);
        cfg.ArrInstances["Arr"].ArrErrorCodesToBlocklist = ["fixture rejection"];
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        cfg.TorrentClients["owner"].Maintenance.RecycleBin.Enabled = true;
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            State = "stalledUP",
            Tags = "",
            Progress = 1,
            AmountLeft = 0,
            ContentPath = "/downloads/current",
            SavePath = "/downloads",
            EndpointBinding = new string('A', 64)
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(service => service.RemoveConfiguredQueueRejectionAsync(torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(),
            It.IsAny<CancellationToken>())).Returns(async (TorrentInfo _, Func<CancellationToken, Task<bool>> verify, CancellationToken token) =>
            {
                arr.ImportHistory = "[{\"id\":42,\"data\":{\"droppedPath\":\"/unrelated\"},\"eventType\":\"downloadFolderImported\"}]";
                (await verify(token)).Should().BeTrue();
                return new SafeDeletionResult(false, true, 0, "Import history changed", Deferred: true);
            });
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, cfg, db, new DatabaseRestartCoordinator(),
            registry.Object, deletion.Object, imports: imports);
        await sync.SyncQueueAsync("Arr");
        deletion.Verify(service => service.RemoveConfiguredQueueRejectionAsync(torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(),
            It.IsAny<CancellationToken>()), Times.Once());
        arr.DeleteAttempts.Should().Be(0);
    }

    [Theory]
    [InlineData("distinct")]
    [InlineData("overlap")]
    [InlineData("different-row")]
    [InlineData("same")]
    [InlineData("legacy")]
    [InlineData("contradictory")]
    public async Task StalledQueueDoesNotInheritOldNativeEndpointReceipt(string scope)
    {
        using var arr = new ArrStub();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        await db.Database.EnsureCreatedAsync();
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Primary"] = Config("radarr", arr.Url);
        cfg.TorrentClients["owner"] = new() { Host = "fixture" };
        var oldBinding = new string('A', 64);
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            Tags = "",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/downloads/current",
            SavePath = "/downloads",
            LastActivity = 100,
            ObservedAtUnixSeconds = 3700,
            EndpointBinding = scope == "same" ? oldBinding : new string('B', 64)
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
        var legacyKey = MaintenancePersistence.Key("owner", "ABC",
            scope == "contradictory" ? "endpoint:" + torrent.EndpointBinding + "|stalled-queue" : "stalled-queue");
        var old = JObject.FromObject(new
        {
            Arr = "Primary",
            Server = ArrActivityTracking.ServerKey(cfg.ArrInstances["Primary"]),
            Category = "media",
            torrent.AddedOn,
            ClientEndpoint = new string('D', 64),
            Client = torrent.ClientInstanceId,
            torrent.Hash,
            TorrentCategory = torrent.Category,
            Rows = new[] { 1 },
            Candidates,
            Replace = true,
            Stage = "done",
            torrent.ContentPath,
            RequireStall = true
        });
        if (scope != "legacy") old["NativeEndpointBinding"] = oldBinding;
        if (scope is "overlap" or "different-row")
        {
            var attempted = scope == "overlap" ? 1 : 99;
            old["Stage"] = "attempted";
            old["Rows"] = new JArray(attempted);
            old["InFlightRow"] = attempted;
        }
        var secondary = (JObject)old.DeepClone();
        secondary["Arr"] = "Secondary";
        secondary["Stage"] = "prepared";
        secondary["RequireClientRoute"] = true;
        secondary["AttributionPending"] = true;
        MaintenancePersistence.Write(db, legacyKey, old);
        MaintenancePersistence.Write(db, legacyKey + ":secondary", secondary);
        var original = (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == legacyKey)).Data;
        var distinct = scope is "distinct" or "overlap" or "different-row";
        var prepares = distinct && scope != "overlap";

        ArrImportService.HasPendingSecondaryQueueAttribution(db, torrent).Should().Be(!distinct);
        ArrImportService.CanDeferStalledQueueIssue(db, torrent).Should().Be(distinct);
        await imports.PrepareStalledBlocklistAsync(torrent, "media");
        (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == legacyKey)).Data.Should().Be(original);
        var newActions = await db.MaintenanceState.AsNoTracking().Where(row => row.Key != legacyKey && row.Key.Contains("|endpoint:")
            && row.Key.EndsWith("|stalled-queue")).ToListAsync();
        newActions.Should().HaveCount(prepares ? 1 : 0);
        if (prepares)
        {
            newActions[0].Data.Should().Contain(torrent.EndpointBinding).And.Contain("\"Stage\":\"prepared\"");
            (await ArrImportService.RecordStalledDeletionAsync(db, torrent, cfg.TorrentClients["owner"],
                requireStall: true, rejected: false, default)).Should().Be(1);
            (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == newActions[0].Key))
                .Data.Should().Contain("\"Stage\":\"removing\"");
            (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == legacyKey)).Data.Should().Be(original);
        }
        arr.DeleteAttempts.Should().Be(0);
    }

    private sealed class QueueMigrationReadObserver : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public string? Legacy, Canonical;
        public bool Migrated;
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var projection = command.CommandText.Split("FROM", 2, StringSplitOptions.None)[0];
            if (!Migrated && Legacy != null && projection.Contains("\"Data\"") && !projection.Contains("\"Key\"")
                && command.Parameters.Cast<System.Data.Common.DbParameter>().Any(parameter => Equals(parameter.Value, Legacy)))
            {
                using var move = command.Connection!.CreateCommand();
                move.Transaction = command.Transaction;
                move.CommandText = "UPDATE torrentarr_maintenance_state SET Key=$new WHERE Key=$old";
                var oldParameter = move.CreateParameter(); oldParameter.ParameterName = "$old"; oldParameter.Value = Legacy; move.Parameters.Add(oldParameter);
                var newParameter = move.CreateParameter(); newParameter.ParameterName = "$new"; newParameter.Value = Canonical!; move.Parameters.Add(newParameter);
                Migrated = move.ExecuteNonQuery() == 1;
            }
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundLegacyStalledReceiptKeyMigratesWithoutReplayingCompletedQueueAction(bool concurrent)
    {
        using var arr = new ArrStub();
        var observer = new QueueMigrationReadObserver();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").AddInterceptors(observer).Options);
        db.Database.OpenConnection();
        await db.Database.EnsureCreatedAsync();
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Primary"] = Config("radarr", arr.Url);
        cfg.ArrInstances["Primary"].Torrent.ReSearchStalled = true;
        cfg.TorrentClients["owner"] = new() { Host = "fixture" };
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            Tags = "",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/downloads/current",
            SavePath = "/downloads",
            LastActivity = 100,
            ObservedAtUnixSeconds = 3700,
            EndpointBinding = new string('B', 64)
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
        await imports.PrepareStalledBlocklistAsync(torrent, "media");
        var canonical = QueueReceiptEndpointScope.Key(torrent, "stalled-queue");
        var legacy = QueueReceiptEndpointScope.LegacyKey(torrent, "stalled-queue");
        (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Key={legacy} WHERE Key={canonical}")).Should().Be(1);
        if (concurrent)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data, '$.Stage', 'done', '$.ConfirmedRows', json_array(1)) WHERE Key={legacy}");
            observer.Legacy = legacy;
            observer.Canonical = canonical;
            await imports.PrepareStalledBlocklistAsync(torrent, "media");
            observer.Migrated.Should().BeTrue();
            await imports.ProcessStalledBlocklistAsync(torrent, "media", removed: false);
            arr.DeleteAttempts.Should().Be(0);
            (await db.MaintenanceState.AnyAsync(row => row.Key == legacy)).Should().BeFalse();
            (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == canonical)).Data.Should().Contain("\"Stage\":\"done\"");
            (await db.SonarrSearchRetries.CountAsync()).Should().Be(0);
            return;
        }
        await imports.ProcessStalledBlocklistAsync(torrent, "media", removed: false);
        arr.DeleteAttempts.Should().Be(1);
        var raw = await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == canonical);
        JObject.Parse(raw.Data)["Stage"]!.Value<string>().Should().Be("done");
        (await db.MaintenanceState.AnyAsync(row => row.Key == legacy)).Should().BeFalse();
        (await db.SonarrSearchRetries.CountAsync()).Should().Be(1);
        await imports.ProcessStalledBlocklistAsync(torrent, "media", removed: false);
        arr.DeleteAttempts.Should().Be(1);
        (await db.SonarrSearchRetries.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("distinct", true)]
    [InlineData("unbound", true)]
    [InlineData("different-row", false)]
    [InlineData("different-server", false)]
    [InlineData("known-unsent", false)]
    [InlineData("confirmed", false)]
    public async Task LegacyParkingQueueDeleteHoldsOnlyUncertainMatchingArrRowAcrossEndpoints(string scope, bool held)
    {
        using var arr = new ArrStub();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        await db.Database.EnsureCreatedAsync();
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Primary"] = Config("radarr", arr.Url);
        cfg.ArrInstances["Primary"].Torrent.ReSearchStalled = true;
        cfg.TorrentClients["owner"] = new() { Host = "fixture" };
        var oldBinding = scope == "unbound" ? null : new string('A', 64);
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            Tags = "",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/downloads/current",
            SavePath = "/downloads",
            LastActivity = 100,
            ObservedAtUnixSeconds = 3700,
            EndpointBinding = new string('B', 64)
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        var server = scope == "different-server" ? new string('D', 64) : ArrActivityTracking.ServerKey(cfg.ArrInstances["Primary"]);
        var old = new FailedTorrentReceipt(torrent.AddedOn, server, new string('F', 64), "MEDIA", "media", "parked",
            torrent.SavePath, torrent.ContentPath, "queue", [scope == "different-row" ? 99 : 1], false, false, Candidates,
            AttemptedQueueIds: scope == "known-unsent" ? [] : null, ConfirmedQueueIds: scope == "confirmed" ? [1] : null,
            NativeEndpointBinding: oldBinding);
        var key = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, oldBinding == null ? "failed-parking" : $"endpoint:{oldBinding}|failed-parking");
        MaintenancePersistence.Write(db, key, old);
        var original = (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data;
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
        await imports.PrepareStalledBlocklistAsync(torrent, "media");
        (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data.Should().Be(original);
        (await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key.EndsWith("|stalled-queue"))).Should().Be(!held);
        arr.DeleteAttempts.Should().Be(0);
    }

    [Theory]
    [InlineData(false, "unchanged")]
    [InlineData(true, "unchanged")]
    [InlineData(true, "alias")]
    [InlineData(true, "category")]
    [InlineData(true, "endpoint")]
    [InlineData(true, "in-flight")]
    public async Task UnavailableSecondaryQueueHoldsContentUntilFreshAttribution(bool recoveredFromStall, string scopeChange)
    {
        using var primary = new ArrStub();
        using var secondary = new ArrStub { QueueDownloadClient = "qBit", QueueClientHost = "owner.example", QueueOutputPath = "" };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Primary"] = Config("radarr", primary.Url);
        cfg.ArrInstances["Secondary"] = Config("radarr", secondary.Url);
        cfg.ArrInstances["Secondary"].Category = "secondary";
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/downloads/current",
            LastActivity = 100,
            ObservedAtUnixSeconds = 3700
        };
        var owner = new Mock<ITorrentClient>();
        owner.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(owner.Object);
        await using (var original = new TorrentarrDbContext(options))
        {
            await original.Database.EnsureCreatedAsync();
            original.MovieQueue.Add(new() { ArrInstance = "Secondary", DownloadId = "ABC" });
            await original.SaveChangesAsync();
            var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, original);
            await imports.PrepareStalledBlocklistAsync(torrent, "media");
            ArrImportService.HasPendingSecondaryQueueAttribution(original, torrent).Should().BeFalse();
            secondary.RejectQueue = true;
            await imports.PrepareStalledBlocklistAsync(torrent, "media");
            ArrImportService.HasPendingSecondaryQueueAttribution(original, torrent).Should().BeTrue();
        }

        await using var restarted = new TorrentarrDbContext(options);
        ArrImportService.HasPendingSecondaryQueueAttribution(restarted, torrent).Should().BeTrue();
        var persisted = await restarted.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.Contains("|stalled-queue:"));
        persisted.Data.Should().Contain("\"AttributionPending\":true").And.Contain("download-client:19");
        secondary.RejectQueue = false;
        if (scopeChange == "in-flight")
        {
            var uncertain = JObject.Parse(persisted.Data);
            uncertain["InFlightRow"] = 1;
            var raw = uncertain.ToString();
            await restarted.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE torrentarr_maintenance_state SET Data={raw} WHERE Key={persisted.Key}");
        }
        var retry = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, restarted);
        if (recoveredFromStall)
        {
            torrent.State = "downloading";
            var section = "Secondary";
            if (scopeChange == "alias")
            {
                cfg.ArrInstances.Remove(section);
                section = "Renamed";
                cfg.ArrInstances[section] = Config("radarr", secondary.Url);
                cfg.ArrInstances[section].SearchOnly = true;
            }
            if (scopeChange == "category")
            {
                cfg.ArrInstances[section].Category = "changed";
                cfg.TorrentClients["owner"].Host = "http://changed.example";
            }
            if (scopeChange == "endpoint") cfg.ArrInstances[section].URI = primary.Url;
            secondary.SuccessfulRows.Add(1);
            secondary.QueueId = 2;
            secondary.QueueHash = null;
            await retry.ReconcilePreparedQueueAttributionAsync(section);
            ArrImportService.HasPendingSecondaryQueueAttribution(restarted, torrent).Should().BeTrue();
            secondary.QueueHash = "different-download";
            await retry.ReconcilePreparedQueueAttributionAsync(section);
        }
        else await retry.PrepareStalledBlocklistAsync(torrent, "media");
        ArrImportService.HasPendingSecondaryQueueAttribution(restarted, torrent).Should().Be(scopeChange is "endpoint" or "in-flight");
        secondary.DeleteAttempts.Should().Be(0);
        primary.DeleteAttempts.Should().Be(0);
    }

    [Fact]
    public async Task PostImportCleanupHoldsAReaddedTorrentAtTheDeleteBoundary()
    {
        using var stub = new ArrStub();
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        config.TorrentClients["owner"] = new() { Host = "fixture" };
        var inspected = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            Progress = 1,
            AmountLeft = 0,
            ContentPath = "/downloads/current",
            SavePath = "/downloads"
        };
        var replacement = new TorrentInfo
        {
            Hash = inspected.Hash,
            Category = inspected.Category,
            AddedOn = 99,
            Progress = 1,
            AmountLeft = 0,
            ContentPath = "/new/copy",
            SavePath = "/new"
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([inspected]);
        client.Setup(c => c.GetTorrentAsync(inspected.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(replacement);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.EvaluateRemovalAsync(inspected, TorrentRemovalIntent.SeedingLimit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        await using var services = new ServiceCollection().AddSingleton(seeding.Object).BuildServiceProvider();
        var deletion = new SafeDeletionService(registry.Object, Mock.Of<ITorrentInventoryService>(),
            Mock.Of<IPathMappingService>(), config, NullLogger<SafeDeletionService>.Instance,
            services.GetRequiredService<IServiceScopeFactory>());

        var result = await deletion.RemovePostImportTorrentAsync(inspected);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("inspected torrent changed");
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TwoVerifiedActionsSharingAHashSurviveAlongsideTheLegacyRetry()
    {
        using var stub = new ArrStub { ExtraQueueId = 2, ExtraOutputPath = "/other/copy" };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Arr"] = Config("radarr", stub.Url);
        cfg.ArrInstances["Arr"].Torrent.ReSearchStalled = true;
        var first = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/downloads/current"
        };
        var second = new TorrentInfo
        {
            Hash = first.Hash,
            ClientInstanceId = "other",
            Category = "media",
            AddedOn = 43,
            State = "stalledDL",
            AmountLeft = 1,
            ContentPath = "/other/copy"
        };
        var registry = new Mock<ITorrentClientRegistry>();
        foreach (var torrent in new[] { first, second })
        {
            cfg.TorrentClients[torrent.ClientInstanceId] = new() { Host = torrent.ClientInstanceId };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            registry.Setup(r => r.GetClient(torrent.ClientInstanceId)).Returns(client.Object);
        }

        await using (var original = new TorrentarrDbContext(options))
        {
            await original.Database.EnsureCreatedAsync();
            original.SonarrSearchRetries.Add(new() { ArrInstance = "Arr", DownloadId = "ABC", BlocklistPending = true });
            await original.SaveChangesAsync();
            var service = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, original);
            await service.ProcessStalledBlocklistAsync(first, "media", removed: false);
            await service.ProcessStalledBlocklistAsync(second, "media", removed: false);
            await service.ProcessStalledBlocklistAsync(first, "media", removed: false);
        }

        stub.SuccessfulRows.Should().Equal(1, 2);
        await using var restarted = new TorrentarrDbContext(options);
        var retries = await restarted.SonarrSearchRetries.AsNoTracking().ToListAsync();
        retries.Should().ContainSingle(retry => retry.ActionId == "" && retry.BlocklistPending);
        retries.Where(retry => !retry.BlocklistPending).Select(retry => retry.ActionId)
            .Should().HaveCount(2).And.OnlyHaveUniqueItems().And.OnlyContain(id => id.Length > 0);
        var executor = new Mock<ISearchExecutor>();
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = true });
        await SonarrRetryQueue.ExecuteAsync(restarted, executor.Object, "Arr", NullLogger.Instance, default, cfg.ArrInstances["Arr"]);
        executor.Verify(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        (await restarted.SonarrSearchRetries.SingleAsync()).BlocklistPending.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public async Task SafeDeletionRecordsAuthorizationBeforeSendingTheClientRequest(bool responseLost, bool clientChanged, bool retireAfterAdmission)
    {
        using var stub = new ArrStub();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var config = new TorrentarrConfig();
        config.ArrInstances["Arr"] = Config("radarr", stub.Url);
        config.TorrentClients["owner"] = new() { Host = "fixture" };
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            State = "stalledDL",
            AmountLeft = 1,
            SavePath = "/downloads",
            ContentPath = "/downloads/current",
            ReportedDownloadPath = ""
        };
        TorrentInfo? current = torrent;
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(() => current == null ? [] : [current]);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Name = "current", Size = 1, Priority = 1 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.StalledDownload, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection))
            .AddSingleton(seeding.Object).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, db);
        await imports.PrepareStalledBlocklistAsync(torrent, "media");
        var queueKey = MaintenancePersistence.Key("owner", torrent.Hash, "stalled-queue");
        string? QueueStage() => Newtonsoft.Json.Linq.JObject.Parse(
            db.MaintenanceState.AsNoTracking().Single(row => row.Key == queueKey).Data).Value<string>("Stage");
        if (clientChanged)
            registry.Setup(r => r.GetClient("owner")).Returns(() =>
                QueueStage() == "removing" ? null : client.Object);
        client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                QueueStage().Should().Be("removing");
                TorrentStateCommands.PendingCommand(db, torrent).Should().BeEquivalentTo(new
                {
                    Kind = TorrentStateCommands.Remove,
                    Stage = "dispatching"
                });
                if (retireAfterAdmission)
                {
                    config.Apply(new TorrentarrConfig(), 1);
                    registry.Setup(r => r.GetClient("owner")).Returns((ITorrentClient?)null);
                }
                if (!responseLost) return false;
                current = null;
                throw new HttpRequestException("Client response was lost.");
            });
        var paths = new PathMappingService();
        var inventory = new TorrentInventoryService(registry.Object, config, paths, NullLogger<TorrentInventoryService>.Instance);
        var deletion = new SafeDeletionService(registry.Object, inventory,
            paths, config, NullLogger<SafeDeletionService>.Instance,
            services.GetRequiredService<IServiceScopeFactory>());

        if (clientChanged)
        {
            var held = await deletion.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.StalledDownload);
            held.Success.Should().BeFalse();
            held.Deferred.Should().BeTrue();
            QueueStage().Should().Be("prepared");
            client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        else if (responseLost)
            await FluentActions.Awaiting(() => deletion.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.StalledDownload))
                .Should().ThrowAsync<HttpRequestException>();
        else
            (await deletion.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.StalledDownload)).Success.Should().BeFalse();
        var pendingRemoval = TorrentStateCommands.PendingCommand(db, torrent);
        if (responseLost)
            pendingRemoval?.Stage.Should().Be("uncertain");
        else
            pendingRemoval.Should().BeNull("a definitive rejection permits a fresh attempt");
        await imports.ReconcileImportRescuesAsync("media");

        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()),
            clientChanged ? Times.Never() : Times.Once());
        if (retireAfterAdmission)
        {
            config.LatestRevision.Should().Be(1);
            QueueStage().Should().Be("removing");
            TorrentStateCommands.PendingCommand(db, torrent)?.Stage.Should().Be("uncertain");
            stub.Deletes.Should().Be(0);
            (await db.SonarrSearchRetries.CountAsync()).Should().Be(0);
        }
        else
        {
            stub.Deletes.Should().Be(responseLost ? 1 : 0);
            (await db.SonarrSearchRetries.CountAsync()).Should().Be(responseLost ? 1 : 0);
        }
    }

    [Theory]
    [InlineData(false, false, 0, 1, 1)]
    [InlineData(true, false, 0, 0, 0)]
    [InlineData(false, true, 0, 0, 0)]
    [InlineData(false, false, 500, 0, 0)]
    public async Task SonarrDownloadedEpisodeRowsAreOneBlocklistAction(bool otherPath, bool pathChanged, int failureStatus, int expectedDeletes, int expectedRetries)
    {
        using var stub = new ArrStub { ExtraQueueId = 2, ExtraOutputPath = otherPath ? "/downloads/other" : null, ClearDownloadOnDelete = true, FailedRow = failureStatus == 0 ? null : 1, FailureStatus = failureStatus };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Arr"] = Config("sonarr", stub.Url);
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        var torrent = new TorrentInfo { Hash = "ABC", ClientInstanceId = "owner", Category = "media", AddedOn = 42, ContentPath = "/downloads/current" };
        TorrentInfo? current = torrent;
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        await using (var db = new TorrentarrDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
            await imports.PreparePostImportBlocklistAsync(torrent, "media");
            if (pathChanged) stub.ExtraOutputPath = "/downloads/other";
            current = null;
            await imports.ProcessStalledBlocklistAsync(torrent, "media", removed: true);
            var retries = await db.SonarrSearchRetries.ToListAsync();
            retries.Should().HaveCount(expectedRetries);
            if (expectedRetries > 0)
                Newtonsoft.Json.JsonConvert.DeserializeObject<SearchCandidate[]>(retries.Single().CandidatesJson)!
                    .Select(candidate => candidate.ArrId).Should().BeEquivalentTo([42, 43]);
        }

        stub.Deletes.Should().Be(expectedDeletes);
    }

    private sealed class StalledClaimObserver(Action onClaim) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override ValueTask<int> NonQueryExecutedAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (result == 1 && command.Parameters.Cast<System.Data.Common.DbParameter>().Any(parameter =>
                parameter.Value is string value && value.Contains("\"InFlightRow\":1", StringComparison.Ordinal)))
                onClaim();
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData("same", false)]
    [InlineData("same", true)]
    [InlineData("row", false)]
    [InlineData("row", true)]
    [InlineData("replacement", false)]
    [InlineData("replacement", true)]
    [InlineData("recovered", false)]
    [InlineData("registry", true)]
    public async Task StalledBlocklistRechecksNativeAndQueueEvidenceAfterClaim(string change, bool removed)
    {
        using var stub = new ArrStub();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Arr"] = Config("radarr", stub.Url);
        cfg.ArrInstances["Arr"].Torrent.ReSearchStalled = true;
        cfg.ArrInstances["Arr"].Torrent.StalledDelay = 15;
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        var torrent = new TorrentInfo
        {
            Hash = "ABC",
            ClientInstanceId = "owner",
            Category = "media",
            AddedOn = 42,
            ContentPath = "/downloads/current",
            State = "stalledDL",
            AmountLeft = 1,
            LastActivity = 100,
            ObservedAtUnixSeconds = 3700
        };
        TorrentInfo? current = torrent;
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        var claimObserved = false;
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection)
            .AddInterceptors(new StalledClaimObserver(() =>
            {
                if (claimObserved) return;
                claimObserved = true;
                switch (change)
                {
                    case "row": stub.QueueId = 2; break;
                    case "replacement":
                        current = new TorrentInfo
                        {
                            Hash = torrent.Hash,
                            Category = torrent.Category,
                            AddedOn = 43,
                            ContentPath = torrent.ContentPath
                        }; break;
                    case "recovered": current = JObject.FromObject(torrent).ToObject<TorrentInfo>()!; current.State = "downloading"; break;
                    case "registry": registry.Setup(r => r.GetClient("owner")).Returns(new Mock<ITorrentClient>().Object); break;
                }
            })).Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
        if (removed) await imports.PreparePostImportBlocklistAsync(torrent, "media");
        else await imports.PrepareStalledBlocklistAsync(torrent, "media");
        if (removed) current = null;
        await imports.ProcessStalledBlocklistAsync(torrent, "media", removed);
        claimObserved.Should().BeTrue();
        stub.DeleteAttempts.Should().Be(change == "same" ? 1 : 0);
        var data = (await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.EndsWith("|stalled-queue"))).Data;
        JObject.Parse(data)["InFlightRow"]!.Type.Should().Be(JTokenType.Null);
        (await db.SonarrSearchRetries.CountAsync()).Should().Be(change == "same" ? 1 : 0);
        if (change != "same")
        {
            // Nothing was dispatched, so a later exact observation may retry the original intent.
            stub.QueueId = 1;
            current = removed ? null : torrent;
            registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
            await imports.ProcessStalledBlocklistAsync(torrent, "media", removed);
            stub.DeleteAttempts.Should().Be(1);
            (await db.SonarrSearchRetries.CountAsync()).Should().Be(1);
        }
    }

    [Theory]
    [InlineData(400, true)]
    [InlineData(500, false)]
    public async Task StalledBlocklistKeepsConfirmedRowsAndHoldsUncertainResponses(int failureStatus, bool canRetry)
    {
        using var stub = new ArrStub { ExtraQueueId = 2, FailedRow = 2, FailureStatus = failureStatus };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Arr"] = Config("radarr", stub.Url);
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        var torrent = new TorrentInfo { Hash = "ABC", ClientInstanceId = "owner", Category = "media", AddedOn = 42, ContentPath = "/downloads/current" };
        TorrentInfo? current = torrent;
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(client.Object);
        await using (var db = new TorrentarrDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
            await imports.PreparePostImportBlocklistAsync(torrent, "media");
            current = null;
            await imports.ProcessStalledBlocklistAsync(torrent, "media", removed: true);
            (await db.SonarrSearchRetries.CountAsync()).Should().Be(0);
        }

        stub.SuccessfulRows.Should().Equal(1);
        stub.FailedRow = null;
        await using var restarted = new TorrentarrDbContext(options);
        await new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, restarted)
            .ReconcileImportRescuesAsync("media");

        stub.SuccessfulRows.Should().Equal(canRetry ? [1, 2] : [1]);
        (await restarted.SonarrSearchRetries.CountAsync()).Should().Be(canRetry ? 1 : 0);
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task LegacyBlocklistIsHeldWhileConfirmedReplacementContinues(string type)
    {
        using var stub = new ArrStub();
        var arr = Config(type, stub.Url);
        await using var db = new TorrentarrDbContext(Options());
        var executor = new Mock<ISearchExecutor>();
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = true });
        var reports = new List<string>();
        var candidates = System.Text.Json.JsonSerializer.Serialize(Candidates);
        db.SonarrSearchRetries.AddRange(
            new SonarrSearchRetry { ArrInstance = "Arr", DownloadId = "ABC", CandidatesJson = candidates, BlocklistPending = true },
            new SonarrSearchRetry
            {
                ArrInstance = "Arr",
                DownloadId = "DEF",
                CandidatesJson = candidates,
                Server = ArrActivityTracking.ServerKey(arr),
                OwnerCategory = arr.Category
            });
        await db.SaveChangesAsync();

        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, default,
            arr, Reporter(reports, []).Object);

        stub.Deletes.Should().Be(0);
        reports.Should().ContainSingle().Which.Should().Be("import.legacy-blocklist");
        (await db.SonarrSearchRetries.SingleAsync()).DownloadId.Should().Be("ABC");
        executor.Verify(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task RejectedReplacementPersistsAndReports_ThenSuccessfulRetryResolves(string type)
    {
        using var stub = new ArrStub { RejectSearch = true };
        var cfg = new TorrentarrConfig(); cfg.ArrInstances["Arr"] = Config(type, stub.Url);
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        // The production replacement path owns a durable SQLite search receipt.
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.SonarrSearchRetries.Add(new()
        {
            ArrInstance = "Arr",
            DownloadId = "ABC",
            Server = ArrActivityTracking.ServerKey(cfg.ArrInstances["Arr"]),
            OwnerCategory = cfg.ArrInstances["Arr"].Category,
            CandidatesJson = System.Text.Json.JsonSerializer.Serialize(Candidates)
        });
        await db.SaveChangesAsync();
        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, cfg, db,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, new()), new());
        Task Retry() => SonarrRetryQueue.ExecuteAsync(db, executor, "Arr", NullLogger.Instance, default, cfg.ArrInstances["Arr"], reporter.Object);
        await Retry();
        reports.Should().BeEmpty();
        await Retry();
        reports.Should().BeEmpty();
        await Retry();
        reports.Should().Contain("import.replacement");
        resolved.Should().NotContain("import.replacement");
        stub.RejectSearch = false;
        await Retry();
        (await db.SonarrSearchRetries.CountAsync()).Should().Be(0);
        resolved.Should().Contain("import.replacement");
        stub.Searches.Should().Be(4);
        (await db.MaintenanceState.AnyAsync(row => row.Key.EndsWith("|radarr-search"))).Should().BeFalse();
        stub.Deletes.Should().Be(0);
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task FailedCapacityReadCannotPrepareOrSubmit_AndRecoveryClosesIssue(string type)
    {
        using var stub = new ArrStub { RejectCapacity = true };
        var cfg = new TorrentarrConfig(); cfg.ArrInstances["Arr"] = Config(type, stub.Url);
        cfg.ArrInstances["Arr"].Search.UseTempForMissing = true;
        cfg.ArrInstances["Arr"].Search.QualityProfileMappings["Original"] = "Temporary";
        await using var db = new TorrentarrDbContext(Options());
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        var executor = new SearchExecutor(NullLogger<SearchExecutor>.Instance, cfg, db, new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, new()), new(), reporter.Object);
        await FluentActions.Awaiting(() => executor.GetActiveCommandCountAsync("Arr")).Should().ThrowAsync<Exception>();
        if (type == "radarr")
        {
            var result = await executor.ExecuteSearchesAsync("Arr", [new() { ArrId = 42, Reason = "Missing" }]);
            result.CapacityUnavailable.Should().BeTrue();
            result.LoopCompleted.Should().BeFalse();
        }
        stub.Puts.Should().Be(0); stub.Searches.Should().Be(0); reports.Should().Contain("search.capacity");
        stub.RejectCapacity = false;
        (await executor.GetActiveCommandCountAsync("Arr")).Should().Be(0);
        resolved.Should().Contain("search.capacity");
    }

    [Fact]
    public async Task CapacityExhaustionRetainsReplacementWithoutIssue()
    {
        using var stub = new ArrStub();
        var arr = Config("radarr", stub.Url);
        await using var db = new TorrentarrDbContext(Options());
        var executor = new Mock<ISearchExecutor>();
        executor.Setup(e => e.ExecuteSearchesAsync(It.IsAny<string>(), It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SearchResult());
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        db.SonarrSearchRetries.Add(new()
        {
            ArrInstance = "Arr",
            DownloadId = "ABC",
            Server = ArrActivityTracking.ServerKey(arr),
            OwnerCategory = arr.Category,
            CandidatesJson = System.Text.Json.JsonSerializer.Serialize(Candidates)
        });
        await db.SaveChangesAsync();
        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, default, arr, reporter.Object);
        reports.Should().BeEmpty(); resolved.Should().BeEmpty();
        (await db.SonarrSearchRetries.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ReplacementFailureCount_SurvivesRestart_ResetsOnDeferral_AndIgnoresCancellation()
    {
        var arr = Config("radarr", "https://example.test");
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using (var initial = new TorrentarrDbContext(options))
        {
            await initial.Database.EnsureCreatedAsync();
            initial.SonarrSearchRetries.Add(new()
            {
                ArrInstance = "Arr",
                DownloadId = "ABC",
                Server = ArrActivityTracking.ServerKey(arr),
                OwnerCategory = arr.Category,
                ConsecutiveFailures = 2
            });
            await initial.SaveChangesAsync();
        }
        await using var db = new TorrentarrDbContext(options);
        var executor = new Mock<ISearchExecutor>();
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { Errors = ["search rejected"] });
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, default, arr, issues: reporter.Object);
        reports.Should().ContainSingle();
        (await db.SonarrSearchRetries.SingleAsync()).ConsecutiveFailures.Should().Be(3);
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult());
        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, default, arr, issues: reporter.Object);
        (await db.SonarrSearchRetries.SingleAsync()).ConsecutiveFailures.Should().Be(0);
        resolved.Should().BeEmpty("capacity is not verified completion");
        using var cancel = new CancellationTokenSource();
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .Callback(() => cancel.Cancel()).ThrowsAsync(new OperationCanceledException(cancel.Token));
        await FluentActions.Awaiting(() => SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, cancel.Token, arr))
            .Should().ThrowAsync<OperationCanceledException>();
        (await db.SonarrSearchRetries.SingleAsync()).ConsecutiveFailures.Should().Be(0);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("category")]
    [InlineData("unscoped")]
    public async Task ReplacementRetryWaitsForVerifiedScopeWhileOtherRowsContinue(string changed)
    {
        var arr = Config("radarr", "https://arr.example");
        var server = ArrActivityTracking.ServerKey(arr);
        await using var db = new TorrentarrDbContext(Options());
        var candidates = System.Text.Json.JsonSerializer.Serialize(Candidates);
        db.SonarrSearchRetries.AddRange(
            new SonarrSearchRetry
            {
                ArrInstance = "Renamed",
                DownloadId = "ABC",
                ActionId = "first",
                CandidatesJson = candidates,
                Server = changed == "unscoped" ? null : server,
                OwnerCategory = arr.Category
            },
            new SonarrSearchRetry
            {
                ArrInstance = "Renamed",
                DownloadId = "ABC",
                ActionId = "second",
                CandidatesJson = candidates,
                Server = server,
                OwnerCategory = arr.Category
            });
        await db.SaveChangesAsync();
        var configAtDispatch = Config("radarr", changed == "server" ? "https://different.example" : arr.URI);
        if (changed == "category") configAtDispatch.Category = "other";
        var independent = await db.SonarrSearchRetries.FindAsync("Renamed", "ABC", "second");
        independent!.Server = ArrActivityTracking.ServerKey(configAtDispatch);
        independent.OwnerCategory = configAtDispatch.Category;
        await db.SaveChangesAsync();

        var executor = new Mock<ISearchExecutor>();
        executor.Setup(e => e.ExecuteSearchesAsync("Renamed", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = true });
        var reports = new List<string>();
        var reporter = Reporter(reports, []);
        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Renamed", NullLogger.Instance, default, configAtDispatch, reporter.Object);
        reports.Should().ContainSingle().Which.Should().Be("import.replacement-scope");
        (await db.SonarrSearchRetries.SingleAsync()).ActionId.Should().Be("first");
        executor.Verify(e => e.ExecuteSearchesAsync("Renamed", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()), Times.Once);

        if (changed != "unscoped")
        {
            await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Renamed", NullLogger.Instance, default, arr, reporter.Object);
            (await db.SonarrSearchRetries.CountAsync()).Should().Be(0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyOwnershipIssue_RemovalRequiresSuccessfulInventory(bool unavailable)
    {
        var cfg = new TorrentarrConfig(); cfg.Settings.Tagless = true;
        cfg.TorrentClients["qBit"] = new() { ManagedCategories = ["autobrr"] };
        var client = new Mock<ITorrentClient>();
        if (unavailable)
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("offline"));
        else client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["qBit"] = client.Object });
        registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        await using var db = new TorrentarrDbContext(Options());
        db.OperationalIssues.Add(new() { Code = "import.ownership", SubjectType = "torrent", SubjectId = "removed", ClientInstance = "qBit" });
        await db.SaveChangesAsync();
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        reporter.Setup(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(issue => issue.Code == "import.ownership" && issue.ClientInstance == "qBit" && issue.SubjectId == "removed"),
            It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, DateTime, string, CancellationToken>((issue, _, _, _) => resolved.Add(issue.Code)).Returns(Task.CompletedTask);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, cfg,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new(), issues: reporter.Object);
        if (unavailable) await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("autobrr")).Should().ThrowAsync<AggregateException>();
        else await processor.ProcessTorrentsAsync("autobrr");
        resolved.Contains("import.ownership").Should().Be(!unavailable);
    }

    [Fact]
    public async Task ExistingClientObjectRequiresFreshConnectivityForRecovery()
    {
        var cfg = new TorrentarrConfig(); cfg.TorrentClients.Clear(); cfg.TorrentClients["qBit"] = new() { Host = "localhost" };
        var online = false;
        var client = new Mock<ITorrentClient>(); client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).Returns(() => online ? Task.FromResult("5.0") : Task.FromException<string>(new IOException()));
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        await using var services = new ServiceCollection().AddSingleton(registry.Object).BuildServiceProvider();
        using var monitor = new OperationalIssueMonitor(services.GetRequiredService<IServiceScopeFactory>(), reporter.Object, cfg, NullLogger<OperationalIssueMonitor>.Instance);
        await monitor.InspectAsync(default); reports.Should().Contain("client.connection"); resolved.Should().BeEmpty();
        online = true; await monitor.InspectAsync(default); resolved.Should().Contain("client.connection");
    }

    [Fact]
    public async Task FailedTorrentWorkReportsAndFailsCycle_WhileIndependentTorrentsContinue()
    {
        var cfg = new TorrentarrConfig(); cfg.Settings.Tagless = true; cfg.ArrInstances["Arr"] = new() { Type = "radarr", Category = "media" };
        var client = new Mock<ITorrentClient>();
        var bad = new TorrentInfo { Hash = "bad", Category = "media", AddedOn = long.MaxValue };
        var good = new TorrentInfo { Hash = "good", Category = "media", AddedOn = 0, State = "uploading" };
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([bad, good]);
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["qBit"] = client.Object });
        registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        await using var db = new TorrentarrDbContext(Options());
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        var failWork = true;
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(service => service.ApplySeedingLimitsAsync(bad, It.IsAny<CancellationToken>()))
            .Returns(() => failWork ? Task.FromException(new IOException("Injected torrent work failure")) : Task.CompletedTask);
        seeding.Setup(service => service.RemoveCompletedTorrentsAsync("media", It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, cfg, new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new(), seedingService: seeding.Object, issues: reporter.Object);
        var failure = await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("media")).Should().ThrowAsync<AggregateException>();
        failure.Which.Flatten().InnerExceptions.Should().Contain(e => e.Message == "Injected torrent work failure");
        reports.Should().Contain("torrent.processing");
        (await db.TorrentLibrary.AnyAsync(t => t.Hash == "good")).Should().BeTrue();
        failWork = false;
        bad.AddedOn = 0; bad.State = "uploading"; resolved.Clear();
        await processor.ProcessTorrentsAsync("media"); resolved.Should().Contain("torrent.processing");
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("media")).Should().ThrowAsync<AggregateException>();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ClientReadFailureDoesNotDiscardHealthyClientWork(bool failedClientFirst, bool subcategories)
    {
        var cfg = new TorrentarrConfig(); cfg.Settings.Tagless = true;
        cfg.ArrInstances["Arr"] = new() { Type = "radarr", Category = "media" };
        cfg.TorrentClients.Clear();
        cfg.TorrentClients["healthy"] = new() { MatchSubcategories = subcategories };
        cfg.TorrentClients["offline"] = new() { MatchSubcategories = subcategories };
        var healthy = new Mock<ITorrentClient>();
        healthy.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Hash = "kept", Category = subcategories ? "media/sub" : "media", State = "uploading" }]);
        var offline = new Mock<ITorrentClient>();
        offline.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("offline"));
        var clients = new Dictionary<string, ITorrentClient>();
        if (failedClientFirst) clients["offline"] = offline.Object;
        clients["healthy"] = healthy.Object;
        if (!failedClientFirst) clients["offline"] = offline.Object;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(clients);
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns((string id) => clients[id]);
        await using var db = new TorrentarrDbContext(Options());
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, cfg,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new(), issues: reporter.Object);
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("media")).Should().ThrowAsync<AggregateException>();
        (await db.TorrentLibrary.SingleAsync()).QbitInstance.Should().Be("healthy");
        reports.Should().Contain("torrent.processing");
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Never);
        offline.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await processor.ProcessTorrentsAsync("media");
        reporter.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(i => i.SubjectType == "category"), It.IsAny<CancellationToken>()), Times.Once);
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        offline.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException(cancel.Token));
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("media", cancel.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentSeedingMaintenanceRunsBeforeFailureIsPropagated(bool failTags)
    {
        var cfg = new TorrentarrConfig(); cfg.Settings.Tagless = true;
        cfg.ArrInstances["Arr"] = new() { Type = "radarr", Category = "media" };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failTags ? [] : [new() { Hash = "save-failure", Category = "media", AddedOn = long.MaxValue }]);
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["qBit"] = client.Object });
        var seeding = new Mock<ISeedingService>();
        if (failTags) seeding.Setup(s => s.UpdateSeedingTagsAsync("media", It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        else seeding.Setup(s => s.UpdateSeedingTagsAsync("media", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync("media", It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        await using var db = new FailingDb(Options()) { FailAll = !failTags };
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, cfg,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new(), seedingService: seeding.Object);
        var failure = await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("media")).Should().ThrowAsync<AggregateException>();
        if (!failTags) failure.Which.Flatten().InnerExceptions.Should().Contain(e => e.Message == "Injected save failure");
        seeding.Verify(s => s.UpdateSeedingTagsAsync("media", It.IsAny<CancellationToken>()), Times.Once);
        seeding.Verify(s => s.RemoveCompletedTorrentsAsync("media", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReturnedRemovalErrorsPreventRecoveryUntilACompleteSuccessfulCycle()
    {
        var cfg = new TorrentarrConfig(); cfg.Settings.Tagless = true;
        cfg.ArrInstances["Arr"] = new() { Type = "radarr", Category = "media" };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["qBit"] = client.Object });
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.UpdateSeedingTagsAsync("media", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync("media", It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult { Errors = ["Client inventory unavailable during cleanup"] });
        await using var db = new TorrentarrDbContext(Options());
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, cfg,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new(), seedingService: seeding.Object, issues: reporter.Object);
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("media")).Should().ThrowAsync<AggregateException>();
        reports.Should().Contain("torrent.processing"); resolved.Should().BeEmpty();
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync("media", It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        await processor.ProcessTorrentsAsync("media");
        resolved.Should().Contain("torrent.processing");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task PerTorrent404_IsQuietOnlyAfterVerifiedDisappearance(bool stillPresent, bool refreshFails, bool refreshCanceled)
    {
        var cfg = new TorrentarrConfig(); cfg.Settings.Tagless = true;
        cfg.ArrInstances["Arr"] = new() { Type = "radarr", Category = "media" };
        var torrent = new TorrentInfo { Hash = "gone", ClientInstanceId = "client", Category = "media", AddedOn = 1 };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(() => refreshCanceled ? Task.FromException<List<TorrentInfo>>(new OperationCanceledException())
                : refreshFails ? Task.FromException<List<TorrentInfo>>(new IOException("refresh failed"))
                : Task.FromResult(stillPresent ? new List<TorrentInfo> { torrent } : []));
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.ApplySeedingLimitsAsync(torrent, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("inventory missing", null, HttpStatusCode.NotFound));
        await using var db = new TorrentarrDbContext(Options());
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, cfg,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new(), seedingService: seeding.Object, issues: reporter.Object);
        var method = typeof(TorrentProcessor).GetMethod("ProcessObservedTorrentAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Func<Task> action = () => (Task)method.Invoke(processor, [torrent, "media", new TorrentProcessingStats(), DateTime.UtcNow.Ticks, CancellationToken.None, null])!;
        if (refreshCanceled)
        {
            await FluentActions.Awaiting(action).Should().ThrowAsync<OperationCanceledException>();
            reports.Should().BeEmpty();
        }
        else if (refreshFails)
        {
            await FluentActions.Awaiting(action).Should().ThrowAsync<IOException>();
            reports.Should().Contain("torrent.processing");
        }
        else if (stillPresent) await FluentActions.Awaiting(action).Should().ThrowAsync<HttpRequestException>();
        else
        {
            await action();
            reports.Should().BeEmpty();
            resolved.Should().Contain("torrent.processing");
        }
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class FailingDb(DbContextOptions<TorrentarrDbContext> options) : TorrentarrDbContext(options)
    {
        public bool FailAll { get; init; }
        public override Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            if (FailAll) throw new IOException("Injected save failure");
            return base.SaveChangesAsync(ct);
        }
    }

    private sealed class ArrStub : IDisposable
    {
        private readonly HttpListener _listener = new(); private readonly Task _loop;
        public string Url { get; }
        public bool ClearDownloadOnDelete { get; set; }
        public bool RejectSearch { get; set; }
        public bool RejectCapacity { get; set; }
        public bool RejectCatalog { get; set; }
        public bool RejectQueue { get; set; }
        public int? FailedRow { get; set; }
        public int FailureStatus { get; set; }
        public int? ExtraQueueId { get; set; }
        public string? ExtraOutputPath { get; set; }
        public readonly List<int> SuccessfulRows = [];
        public int Deletes, DeleteAttempts, Puts, Searches;
        public int QueueId = 1;
        public string? QueueHash = "ABC";
        public string? QueueState;
        public string? RefreshedQueueState;
        public int QueueReadsBeforeStateChange;
        private int _queueReads;
        public string QueueOutputPath = "/downloads/current";
        public string? QueueDownloadClient;
        public string? QueueClientHost;
        public string? RemotePathMappings;
        public Action? OnRemotePathMappingsRead;
        public string ImportHistory = "[]";
        public string LastDelete = "";
        public ArrStub()
        {
            var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start(); var port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
            Url = $"http://127.0.0.1:{port}"; _listener.Prefixes.Add(Url + "/"); _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context; try { context = await _listener.GetContextAsync(); } catch { break; }
                    var path = context.Request.Url!.AbsolutePath; var method = context.Request.HttpMethod; var body = "[]";
                    if (path.EndsWith("/api")) body = "{\"current\":\"v3\"}";
                    else if (path.EndsWith("/downloadclient") && QueueClientHost != null)
                        body = System.Text.Json.JsonSerializer.Serialize(new[] { new
                        {
                            id = 19, name = "qBit", implementation = "QBittorrent",
                            fields = new[]
                            {
                                new { name = "host", value = (object)QueueClientHost },
                                new { name = "port", value = (object)new TorrentClientInstanceConfig().Port },
                                new { name = "useSsl", value = (object)false }
                            }
                        } });
                    else if (path.EndsWith("/remotepathmapping") && RemotePathMappings != null)
                    {
                        OnRemotePathMappingsRead?.Invoke();
                        body = RemotePathMappings;
                    }
                    else if (path.EndsWith("/history/since")) body = ImportHistory;
                    else if (RejectCatalog && path.EndsWith("/movie")) context.Response.StatusCode = 502;
                    else if (path.EndsWith("/system/status")) body = """{"version":"4.0.0","appName":"Sonarr"}""";
                    else if (RejectQueue && path.EndsWith("/queue")) context.Response.StatusCode = 503;
                    else if (path.EndsWith("/queue"))
                    {
                        var observedQueueState = ++_queueReads > QueueReadsBeforeStateChange
                            ? RefreshedQueueState ?? QueueState : QueueState;
                        var records = new int?[] { QueueId, ExtraQueueId }.OfType<int>().Except(SuccessfulRows)
                            .Select(id => new
                            {
                                id,
                                downloadId = QueueHash,
                                status = QueueState == null ? null : "completed",
                                trackedDownloadStatus = QueueState == null ? null : "warning",
                                trackedDownloadState = observedQueueState,
                                statusMessages = QueueState == null ? null : new[] { new { title = "Import", messages = new[] { "fixture rejection" } } },
                                downloadClient = QueueDownloadClient,
                                outputPath = id == ExtraQueueId ? ExtraOutputPath ?? QueueOutputPath : QueueOutputPath,
                                movieId = id == ExtraQueueId && ExtraOutputPath != null ? 43 : 42,
                                albumId = 42,
                                bookId = 42,
                                episodeId = ClearDownloadOnDelete && id == ExtraQueueId ? 43 : 42,
                                seriesId = 7
                            }).ToArray();
                        body = System.Text.Json.JsonSerializer.Serialize(new { page = 1, pageSize = 1000, totalRecords = records.Length, records });
                    }
                    else if (method == "DELETE")
                    {
                        DeleteAttempts++;
                        LastDelete = context.Request.RawUrl ?? "";
                        var id = int.Parse(path.Split('/')[^1]);
                        if (FailedRow == id) context.Response.StatusCode = FailureStatus;
                        else
                        {
                            Deletes++;
                            SuccessfulRows.Add(id);
                            if (ClearDownloadOnDelete && ExtraQueueId is int sibling) SuccessfulRows.Add(sibling);
                        }
                        body = "{}";
                    }
                    else if (method == "PUT") { Puts++; body = "{}"; }
                    else if (path.EndsWith("/command"))
                    {
                        if (method == "POST")
                        {
                            Searches++;
                            if (RejectSearch) context.Response.StatusCode = 400;
                            else
                            {
                                context.Response.StatusCode = 201;
                                body = System.Text.Json.JsonSerializer.Serialize(new { id = Searches });
                            }
                        }
                        else if (RejectCapacity) context.Response.StatusCode = 400;
                    }
                    context.Response.ContentType = "application/json";
                    var bytes = Encoding.UTF8.GetBytes(body); await context.Response.OutputStream.WriteAsync(bytes); context.Response.Close();
                }
            });
        }
        public void Dispose() { _listener.Close(); _loop.GetAwaiter().GetResult(); }
    }
}

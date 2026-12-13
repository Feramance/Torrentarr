using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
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
    [InlineData("unique", true)]
    [InlineData("duplicate", false)]
    [InlineData("unavailable", false)]
    [InlineData("row-changed", false)]
    [InlineData("recovered", false)]
    [InlineData("removed", true)]
    public async Task StalledBlocklistRequiresVerifiedClientAndQueueRow(string scenario, bool shouldBlocklist)
    {
        using var stub = new ArrStub();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Arr"] = Config("radarr", stub.Url);
        cfg.ArrInstances["Arr"].Torrent.ReSearchStalled = true;
        cfg.TorrentClients["owner"] = new() { Host = "http://owner.example" };
        cfg.TorrentClients["other"] = new() { Host = "http://other.example" };
        var torrent = new TorrentInfo { Hash = "ABC", ClientInstanceId = "owner", Category = "media", AddedOn = 42, State = "stalledDL" };
        TorrentInfo? current = torrent;
        var owner = new Mock<ITorrentClient>();
        owner.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        var other = new Mock<ITorrentClient>();
        other.Setup(c => c.GetTorrentAsync("ABC", It.IsAny<CancellationToken>()))
            .ReturnsAsync(scenario == "duplicate" ? new TorrentInfo { Hash = "ABC", State = "uploading" } : null);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("owner")).Returns(owner.Object);
        if (scenario != "unavailable") registry.Setup(r => r.GetClient("other")).Returns(other.Object);

        await using (var original = new TorrentarrDbContext(options))
        {
            await original.Database.EnsureCreatedAsync();
            var service = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, original);
            await service.PrepareStalledBlocklistAsync(torrent, "media");
        }

        if (scenario == "row-changed") stub.QueueId = 2;
        if (scenario == "recovered") torrent.State = "uploading";
        if (scenario == "removed") current = null;
        await using var db = new TorrentarrDbContext(options);
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, registry.Object, db);
        await imports.ProcessStalledBlocklistAsync(torrent, "media", removed: scenario == "removed");

        stub.Deletes.Should().Be(shouldBlocklist ? 1 : 0);
        var retries = await db.SonarrSearchRetries.ToListAsync();
        if (shouldBlocklist)
        {
            stub.LastDelete.Should().Contain("/queue/1").And.Contain("removeFromClient=false");
            retries.Should().ContainSingle().Which.BlocklistPending.Should().BeFalse();
        }
        else
            retries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task SaveFailurePreventsAnyBlocklisting(string type)
    {
        using var stub = new ArrStub();
        await using var db = new FailingDb(Options()) { FailAll = true };
        await FluentActions.Awaiting(() => SonarrRetryQueue.StageAndExecuteAsync(db, Mock.Of<ISearchExecutor>(), "Arr", "ABC", Candidates.ToList(), Config(type, stub.Url), NullLogger.Instance, null, default)).Should().ThrowAsync<IOException>();
        stub.Deletes.Should().Be(0);
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task CrashAfterDeletePreservesIntent_AndRestartRetriesWithoutDeletingAgain(string type)
    {
        using var stub = new ArrStub();
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var executor = new Mock<ISearchExecutor>();
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SearchResult { LoopCompleted = true });
        await using (var db = new FailingDb(options) { FailConfirmation = true })
        {
            await db.Database.EnsureCreatedAsync();
            (await SonarrRetryQueue.StageAndExecuteAsync(db, executor.Object, "Arr", "ABC", Candidates.ToList(), Config(type, stub.Url), NullLogger.Instance, null, default)).Should().BeFalse();
            stub.Deletes.Should().Be(1);
            executor.Verify(e => e.ExecuteSearchesAsync(It.IsAny<string>(), It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        await using var restarted = new TorrentarrDbContext(options);
        (await restarted.SonarrSearchRetries.SingleAsync()).BlocklistPending.Should().BeTrue();
        var log = new CaptureLogger();
        await SonarrRetryQueue.ExecuteAsync(restarted, executor.Object, "Arr", log, default, Config(type, stub.Url));
        stub.Deletes.Should().Be(1);
        (await restarted.SonarrSearchRetries.CountAsync()).Should().Be(0, log.Message);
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
        await using var db = new TorrentarrDbContext(Options());
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, cfg, Mock.Of<ITorrentClientRegistry>(), db, issues: reporter.Object);
        (await imports.BlocklistAndReSearchAsync("ABC", "media")).Should().BeFalse();
        (await db.SonarrSearchRetries.SingleAsync()).BlocklistPending.Should().BeFalse();
        reports.Should().NotContain("import.replacement");
        (await imports.BlocklistAndReSearchAsync("ABC", "media")).Should().BeFalse();
        reports.Should().NotContain("import.replacement");
        (await imports.BlocklistAndReSearchAsync("ABC", "media")).Should().BeFalse();
        reports.Should().Contain("import.replacement"); resolved.Should().NotContain("import.replacement");
        stub.RejectSearch = false;
        (await imports.BlocklistAndReSearchAsync("ABC", "media")).Should().BeTrue();
        (await db.SonarrSearchRetries.CountAsync()).Should().Be(0);
        resolved.Should().Contain("import.replacement");
        stub.Deletes.Should().Be(1);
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

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task RejectedBlocklistPreservesStagedSearchUntilVerifiedRetry(string type)
    {
        using var stub = new ArrStub { RejectDelete = true };
        await using var db = new TorrentarrDbContext(Options());
        var executor = new Mock<ISearchExecutor>();
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SearchResult { LoopCompleted = true });
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        (await SonarrRetryQueue.StageAndExecuteAsync(db, executor.Object, "Arr", "ABC", Candidates.ToList(), Config(type, stub.Url), NullLogger.Instance, reporter.Object, default)).Should().BeFalse();
        (await db.SonarrSearchRetries.SingleAsync()).BlocklistPending.Should().BeTrue();
        executor.Verify(e => e.ExecuteSearchesAsync(It.IsAny<string>(), It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()), Times.Never);
        reports.Should().BeEmpty();
        (await db.SonarrSearchRetries.SingleAsync()).ConsecutiveFailures.Should().Be(1);
        db.ChangeTracker.Clear();
        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, default, Config(type, stub.Url), reporter.Object);
        reports.Should().BeEmpty();
        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, default, Config(type, stub.Url), reporter.Object);
        reports.Should().ContainSingle().Which.Should().Be("import.replacement"); resolved.Should().BeEmpty();
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Evidence != null && i.Evidence.Detail != null
            && i.Evidence.Detail.Contains("Phase=blocklist") && i.Evidence.Detail.Contains("hash=ABC")
            && i.Evidence.Detail.Contains("category=media") && i.Evidence.Detail.Contains("queue/1")
            && i.Evidence.Detail.Contains("HTTP status=400")), It.IsAny<CancellationToken>()), Times.Once());
        stub.RejectDelete = false;
        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, default, Config(type, stub.Url), reporter.Object);
        (await db.SonarrSearchRetries.CountAsync()).Should().Be(0);
        resolved.Should().Contain("import.replacement");
    }

    [Fact]
    public async Task CapacityExhaustionRetainsReplacementWithoutIssue()
    {
        using var stub = new ArrStub();
        await using var db = new TorrentarrDbContext(Options());
        var executor = new Mock<ISearchExecutor>();
        executor.Setup(e => e.ExecuteSearchesAsync(It.IsAny<string>(), It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SearchResult());
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        (await SonarrRetryQueue.StageAndExecuteAsync(db, executor.Object, "Arr", "ABC", Candidates.ToList(), Config("radarr", stub.Url), NullLogger.Instance, reporter.Object, default)).Should().BeFalse();
        reports.Should().BeEmpty(); resolved.Should().BeEmpty();
        (await db.SonarrSearchRetries.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ReplacementFailureCount_SurvivesRestart_ResetsOnDeferral_AndIgnoresCancellation()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using (var initial = new TorrentarrDbContext(options))
        {
            await initial.Database.EnsureCreatedAsync();
            initial.SonarrSearchRetries.Add(new() { ArrInstance = "Arr", DownloadId = "ABC", ConsecutiveFailures = 2 });
            await initial.SaveChangesAsync();
        }
        await using var db = new TorrentarrDbContext(options);
        var executor = new Mock<ISearchExecutor>();
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { Errors = ["search rejected"] });
        var reports = new List<string>(); var resolved = new List<string>(); var reporter = Reporter(reports, resolved);
        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, default, issues: reporter.Object);
        reports.Should().ContainSingle();
        (await db.SonarrSearchRetries.SingleAsync()).ConsecutiveFailures.Should().Be(3);
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult());
        await SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, default, issues: reporter.Object);
        (await db.SonarrSearchRetries.SingleAsync()).ConsecutiveFailures.Should().Be(0);
        resolved.Should().BeEmpty("capacity is not verified completion");
        using var cancel = new CancellationTokenSource();
        executor.Setup(e => e.ExecuteSearchesAsync("Arr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .Callback(() => cancel.Cancel()).ThrowsAsync(new OperationCanceledException(cancel.Token));
        await FluentActions.Awaiting(() => SonarrRetryQueue.ExecuteAsync(db, executor.Object, "Arr", NullLogger.Instance, cancel.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        (await db.SonarrSearchRetries.SingleAsync()).ConsecutiveFailures.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyOwnershipIssue_RemovalRequiresSuccessfulInventory(bool unavailable)
    {
        var cfg = new TorrentarrConfig(); cfg.Settings.Tagless = true;
        cfg.QBitInstances["qBit"] = new() { ManagedCategories = ["autobrr"] };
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
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, cfg,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new(), issues: reporter.Object);
        if (unavailable) await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("autobrr")).Should().ThrowAsync<AggregateException>();
        else await processor.ProcessTorrentsAsync("autobrr");
        resolved.Contains("import.ownership").Should().Be(!unavailable);
    }

    [Fact]
    public async Task ExistingClientObjectRequiresFreshConnectivityForRecovery()
    {
        var cfg = new TorrentarrConfig(); cfg.QBitInstances.Clear(); cfg.QBitInstances["qBit"] = new() { Host = "localhost" };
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
        cfg.QBitInstances.Clear();
        cfg.QBitInstances["healthy"] = new() { MatchSubcategories = subcategories };
        cfg.QBitInstances["offline"] = new() { MatchSubcategories = subcategories };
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
        Func<Task> action = () => (Task)method.Invoke(processor, [torrent, "media", new TorrentProcessingStats(), CancellationToken.None])!;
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

    private sealed class CaptureLogger : Microsoft.Extensions.Logging.ILogger
    {
        public string Message = "";
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Message += exception?.ToString();
    }
    private sealed class FailingDb(DbContextOptions<TorrentarrDbContext> options) : TorrentarrDbContext(options)
    {
        public bool FailAll { get; init; }
        public bool FailConfirmation { get; init; }
        public override Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            if (FailAll || FailConfirmation && ChangeTracker.Entries<SonarrSearchRetry>().Any(e => e.State == EntityState.Modified && !e.Entity.BlocklistPending)) throw new IOException("Injected save failure");
            return base.SaveChangesAsync(ct);
        }
    }

    private sealed class ArrStub : IDisposable
    {
        private readonly HttpListener _listener = new(); private readonly Task _loop;
        public string Url { get; }
        public bool RejectSearch { get; set; }
        public bool RejectCapacity { get; set; }
        public bool RejectDelete { get; set; }
        public int Deletes, Puts, Searches;
        public int QueueId = 1;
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
                    else if (path.EndsWith("/system/status")) body = """{"version":"4.0.0","appName":"Sonarr"}""";
                    else if (path.EndsWith("/queue")) body = Deletes > 0 ? """{"page":1,"pageSize":1000,"totalRecords":0,"records":[]}""" : $$"""{"page":1,"pageSize":1000,"totalRecords":1,"records":[{"id":{{QueueId}},"downloadId":"ABC","movieId":42,"albumId":42,"bookId":42,"episodeIds":[42],"seriesId":7}]}""";
                    else if (method == "DELETE") { LastDelete = context.Request.RawUrl ?? ""; if (RejectDelete) context.Response.StatusCode = 400; else Deletes++; body = "{}"; }
                    else if (method == "PUT") { Puts++; body = "{}"; }
                    else if (path.EndsWith("/command"))
                    {
                        if (method == "POST") { Searches++; if (RejectSearch) context.Response.StatusCode = 400; }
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

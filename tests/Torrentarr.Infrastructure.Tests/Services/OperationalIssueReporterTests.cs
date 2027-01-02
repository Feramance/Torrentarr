using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class OperationalIssueReporterTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnavailableCategoryWarningCannotDowngradePersistedGenuineFailure(bool relational)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o =>
        {
            if (relational) o.UseSqlite(connection);
            else o.UseInMemoryDatabase("sticky-category-fixture");
        }).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        var failure = new OperationalIssueReport("torrent.processing", "automation", "Genuine failure", "Impact", "Retry",
            ArrInstance: "fixture", SubjectType: "category", SubjectId: "movies", Evidence: new(Detail: "Original evidence"));
        using (var original = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config))
            await original.ReportAsync(failure);
        using var restarted = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var warning = failure with { Severity = "warning", Title = "Client unavailable", Evidence = new(Detail: "Unverified outage") };
        await restarted.ReportAsync(warning);
        await restarted.ReportAsync(warning with { SubjectId = "other" });
        var rows = await db.OperationalIssues.AsNoTracking().ToListAsync();
        var originalRow = rows.Single(i => i.SubjectId == "movies");
        originalRow.Severity.Should().Be("error");
        originalRow.Title.Should().Be(failure.Title);
        originalRow.Evidence!.Detail.Should().Be(failure.Evidence!.Detail);
        originalRow.ResolvedAt.Should().BeNull();
        rows.Single(i => i.SubjectId == "other").Severity.Should().Be("warning");
        await restarted.ResolveAsync(failure);
        (await db.OperationalIssues.AsNoTracking().SingleAsync(i => i.SubjectId == "movies")).ResolvedAt.Should().NotBeNull();
        await restarted.ReportAsync(warning);
        (await db.OperationalIssues.AsNoTracking().SingleAsync(i => i.SubjectId == "movies")).Severity.Should().Be("warning");
    }

    [Fact]
    public async Task UnavailableCategoryWarningCannotOverwritePendingGenuineFailure()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, new TorrentarrConfig());
        var failure = new OperationalIssueReport("torrent.processing", "automation", "Genuine failure", "Impact", "Retry",
            SubjectType: "category", SubjectId: "movies", Evidence: new(Detail: "Original evidence"));
        await reporter.ReportAsync(failure);
        await reporter.ReportAsync(failure with { Severity = "warning", Title = "Client unavailable" });
        reporter.Pending.Should().ContainSingle().Which.Report.Should().Be(failure);
    }

    [Theory]
    [InlineData("automation.client-network")]
    [InlineData("automation.protection")]
    public async Task OngoingClientSubjectIssueReusesIdentityAcrossCaseOnlyTomlReload(string code)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["qBit-é"] = new() { Host = "fixture" };
        var directory = Directory.CreateTempSubdirectory("torrentarr-client-subject-");
        try
        {
            var loader = new ConfigurationLoader(Path.Combine(directory.FullName, "config.toml")); loader.SaveConfig(config);
            using var reloader = new ConfigReloader(NullLogger<ConfigReloader>.Instance, config, loader);
            using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
            var report = new OperationalIssueReport(code, "automation", "Ongoing fault", "Impact", "Retry", ClientInstance: "qBit-é", SubjectType: "client", SubjectId: "qBit-é");
            await reporter.ReportAsync(report);
            var first = await db.OperationalIssues.AsNoTracking().SingleAsync();
            var candidate = new TorrentarrConfig(); candidate.TorrentClients["qBit-É"] = new() { Host = "fixture" };
            loader.SaveConfig(candidate);
            reloader.ReloadConfig().Should().BeTrue();
            config.TorrentClients.Keys.Should().ContainSingle().Which.Should().Be("qBit-É");
            var next = report with { ClientInstance = "qBit-É", SubjectId = "qBit-É", Title = "Still failing" };
            await reporter.ReportAsync(next);
            var row = (await db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null).ToListAsync()).Should().ContainSingle().Subject;
            row.Id.Should().Be(first.Id); row.FirstObserved.Should().Be(first.FirstObserved); row.Occurrences.Should().Be(2); row.Title.Should().Be("Still failing");
            await reporter.ResolveVerifiedAsync(next, DateTime.UtcNow.AddSeconds(1), "Verified recovery");
            (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PendingGroupPreservesAffectedHashesAndRejectsRecoveryWithAnIncompleteProof()
    {
        await using var services = new ServiceCollection().BuildServiceProvider(); // persistence unavailable
        var config = new TorrentarrConfig(); config.TorrentClients["qBit-é"] = new() { Host = "fixture" };
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var first = new OperationalIssueReport("automation.client-network", "automation", "Ongoing fault", "Impact", "Retry", ClientInstance: "qBit-é", SubjectType: "client", SubjectId: "qBit-é", Evidence: new(AffectedTorrents: 2, TorrentHashes: ["A", "B"]));
        await reporter.ReportAsync(first);
        var changed = new TorrentarrConfig(); changed.TorrentClients["qBit-É"] = new() { Host = "fixture" };
        config.Apply(changed, config.Revision + 1);
        var next = first with { ClientInstance = "qBit-É", SubjectId = "qBit-É", Evidence = new(AffectedTorrents: 1, TorrentHashes: ["A"]) };
        await reporter.ReportAsync(next);
        reporter.Pending.Should().ContainSingle().Which.Report.Evidence!.TorrentHashes.Should().BeEquivalentTo(["A", "B"]);
        var watermark = DateTime.UtcNow.AddSeconds(1);
        await reporter.ResolveVerifiedAsync(next, watermark, "Incomplete proof");
        reporter.Pending.Should().ContainSingle().Which.Resolved.Should().BeFalse();
        await reporter.ResolveVerifiedAsync(first, watermark, "Full scope verified");
        reporter.Pending.Should().ContainSingle().Which.Resolved.Should().BeTrue();
    }

    [Fact]
    public async Task ExistingClientSubjectDuplicatesConsolidateWithoutDiscardingDifferentEvidenceOrNewerWatermark()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(); await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["qBit-É"] = new() { Host = "fixture" };
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var report = new OperationalIssueReport("automation.client-network", "automation", "Ongoing fault", "Impact", "Retry", ClientInstance: "qBit-É", SubjectType: "client", SubjectId: "qBit-É", Evidence: new(AffectedTorrents: 1, TorrentHashes: ["same"]));
        await reporter.ReportAsync(report);
        var original = await db.OperationalIssues.AsNoTracking().SingleAsync();
        var matching = new Torrentarr.Infrastructure.Database.Models.OperationalIssue { Code = original.Code, Category = original.Category, Severity = original.Severity, ClientInstance = "qBit-é", SubjectType = "client", SubjectId = "qBit-é", FirstObserved = original.FirstObserved, LastObserved = original.LastObserved, EvidenceJson = original.EvidenceJson };
        var different = new Torrentarr.Infrastructure.Database.Models.OperationalIssue { Code = original.Code, Category = original.Category, Severity = original.Severity, ClientInstance = "qBit-é", SubjectType = "client", SubjectId = "QBIT-é", FirstObserved = original.FirstObserved, LastObserved = original.LastObserved, EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(AffectedTorrents: 1, TorrentHashes: ["independent"])) };
        db.OperationalIssues.AddRange(matching, different); await db.SaveChangesAsync();
        await reporter.ReportAsync(report);
        var rows = await db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Single(i => i.Id == matching.Id).Resolution.Should().Contain("fault remains active");
        rows.Single(i => i.Id == matching.Id).EvidenceJson.Should().Be(matching.EvidenceJson);
        rows.Single(i => i.Id == original.Id).ResolvedAt.Should().BeNull();
        rows.Single(i => i.Id == different.Id).ResolvedAt.Should().BeNull();
        var watermark = DateTime.UtcNow;
        await db.OperationalIssues.Where(i => i.Id == different.Id).ExecuteUpdateAsync(set => set.SetProperty(i => i.LastObserved, watermark));
        await reporter.ResolveVerifiedAsync(report, watermark, "Verified recovery");
        rows = await db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Single(i => i.Id == original.Id).Resolution.Should().Be("Verified recovery");
        rows.Single(i => i.Id == different.Id).ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task ColdRereportPreservesActiveDisplayAndAttributionButNotAfterReopen()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var read = services.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var config = new TorrentarrConfig();
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        cache.SetName("client", hash, "Observed display");
        cache.SetCategory("client", hash, "");
        var report = new OperationalIssueReport("import.stalled-blocklist", "automation", "Delayed", "", "",
            ClientInstance: "client", SubjectType: "torrent", SubjectId: hash);
        using var warm = new OperationalIssueReporter(factory, NullLogger<OperationalIssueReporter>.Instance, config, cache: cache);
        using var cold = new OperationalIssueReporter(factory, NullLogger<OperationalIssueReporter>.Instance, config);
        await warm.ReportAsync(report);
        var attribution = ArrImportService.QueueAttributionScope(config);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE torrentarr_operational_issues
            SET EvidenceJson=json_set(EvidenceJson, '$.AffectedArrInstances', json_array('Fixture Arr'),
                '$.AffectedArrCheckedAt', '2026-12-18T10:00:00Z', '$.AffectedArrScanOffset', 2, '$.AffectedArrScope', {attribution})
            """);
        await cold.ReportAsync(report.WithEvidence("New failure detail"));

        var active = await db.OperationalIssues.AsNoTracking().SingleAsync();
        active.Evidence!.TorrentSubject!.Name.Should().Be("Observed display");
        active.Evidence.TorrentSubject.Category.Should().Be("");
        active.Evidence.AffectedArrInstances.Should().Equal("Fixture Arr");
        active.Evidence.AffectedArrScanOffset.Should().Be(2);
        active.Evidence.Detail.Should().Be("New failure detail");

        await cold.ResolveAsync(report);
        await cold.ReportAsync(report.WithEvidence("Reopened without new observation"));
        var reopened = await db.OperationalIssues.AsNoTracking().SingleAsync();
        reopened.ResolvedAt.Should().BeNull();
        reopened.Evidence!.TorrentSubject.Should().BeNull();
        reopened.Evidence.AffectedArrInstances.Should().BeNull();
    }

    [Fact]
    public async Task NativeIssueSubjectLookupScopesAndRedactsFreshObservations()
    {
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var first = new Mock<ITorrentClient>();
        first.Setup(c => c.GetTorrentAsync(hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentInfo { Hash = hash, AddedOn = 1, Name = "First password=secret-value", Category = "one" });
        var second = new Mock<ITorrentClient>();
        second.Setup(c => c.GetTorrentAsync(hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentInfo { Hash = "different", AddedOn = 1, Name = "Not the requested entry", Category = "two" });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(first.Object);
        registry.Setup(r => r.GetClient("two")).Returns(second.Object);
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new();
        config.TorrentClients["two"] = new();
        var lookup = new NativeIssueSubjectLookup(config, registry.Object);
        var (current, unavailable) = await lookup.GetAsync("one", hash, default);
        unavailable.Should().BeFalse();
        current!.Name.Should().StartWith("First").And.NotContain("secret-value");
        current.Category.Should().Be("one");
        (await lookup.GetAsync("two", hash, default)).Should().Be(((TorrentSubjectDisplay?)null, false), "native hash does not match");
        (await lookup.GetAsync("", hash, default)).Should().Be(((TorrentSubjectDisplay?)null, true));
        registry.Verify(r => r.GetClient(""), Times.Never);
        await lookup.GetAsync("one", hash, default);
        first.Verify(c => c.GetTorrentAsync(hash, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task NativeIssueSubjectLookupRejectsReplacedConnectionAndDoesNotReuseOfflineValues()
    {
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var original = new Mock<ITorrentClient>();
        var pending = new TaskCompletionSource<TorrentInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        original.Setup(c => c.GetTorrentAsync(hash, It.IsAny<CancellationToken>())).Returns(pending.Task);
        var replacement = new Mock<ITorrentClient>();
        replacement.SetupSequence(c => c.GetTorrentAsync(hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentInfo { Hash = hash, AddedOn = 1, Name = "new" }).ThrowsAsync(new IOException("fixture unavailable"))
            .ReturnsAsync(new TorrentInfo { Hash = hash, AddedOn = 1, Name = "recovered" });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(original.Object);
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new();
        var lookup = new NativeIssueSubjectLookup(config, registry.Object);
        var delayed = lookup.GetAsync("one", hash, default);
        registry.Setup(r => r.GetClient("one")).Returns(replacement.Object);
        pending.SetResult(new TorrentInfo { Hash = hash, AddedOn = 1, Name = "old" });
        (await delayed).Should().Be(((TorrentSubjectDisplay?)null, true));
        (await lookup.GetAsync("one", hash, default)).Display!.Name.Should().Be("new");
        (await lookup.GetAsync("one", hash, default)).Should().Be(((TorrentSubjectDisplay?)null, true), "a failed native read must not return an old name");
        (await lookup.GetAsync("one", hash, default)).Display!.Name.Should().Be("recovered");
        replacement.Verify(c => c.GetTorrentAsync(hash, It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task IncidentNameEnrichmentSkipsOnlyRepeatedUnavailableEndpoint()
    {
        var config = new TorrentarrConfig();
        var registry = new Mock<ITorrentClientRegistry>();
        var reads = new List<string>();
        var endpoint = new string('A', 64);
        foreach (var client in new[] { "a-offline", "b-offline", "c-healthy" })
        {
            config.TorrentClients[client] = new() { Host = "fixture-" + client };
            var native = new Mock<ITorrentClient>();
            native.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns((string hash, CancellationToken _) =>
            {
                reads.Add(client);
                return client == "c-healthy" ? Task.FromResult<TorrentInfo?>(new TorrentInfo { Hash = hash, Name = "Healthy fixture", AddedOn = 1, EndpointBinding = endpoint })
                    : Task.FromException<TorrentInfo?>(new HttpRequestException("fixture unavailable"));
            });
            registry.Setup(r => r.GetClient(client)).Returns(native.Object);
        }
        var lookup = new NativeIssueSubjectLookup(config, registry.Object);
        List<OperationalIssueReport> Reports() => new[] { ("a-offline", 'a'), ("a-offline", 'b'), ("b-offline", 'c'), ("c-healthy", 'd') }
            .Select(pair => new OperationalIssueReport("automation.tracker", "automation", "Tracker failure", "", "",
                ClientInstance: pair.Item1, SubjectType: "torrent", SubjectId: new string(pair.Item2, 40),
                Evidence: new(TorrentSubject: new(pair.Item1, new string(pair.Item2, 40), null, null, 1, endpoint)))).ToList();
        var first = Reports();
        await OperationalIssueMonitor.EnrichIncidentSubjectsAsync(first, [], lookup, 0, default);
        reads.Should().Equal("a-offline", "b-offline", "c-healthy");
        first[^1].Evidence!.TorrentSubject!.Name.Should().Be("Healthy fixture");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public async Task IncidentNameEnrichmentDoesNotStarveLaterTorrentOnReachableClient(int absent)
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture" };
        var registry = new Mock<ITorrentClientRegistry>();
        var native = new Mock<ITorrentClient>();
        registry.Setup(r => r.GetClient("one")).Returns(native.Object);
        var endpoint = new string('A', 64);
        var healthy = new string('f', 40);
        native.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) =>
            hash == healthy ? new TorrentInfo { Hash = hash, Name = "Healthy fixture", AddedOn = 1, EndpointBinding = endpoint } : null);
        var current = Enumerable.Range(0, absent).Select(index => index.ToString("x40")).Append(healthy)
            .Select(hash => new OperationalIssueReport("automation.recovery", "automation", "Recovery", "", "",
                ClientInstance: "one", SubjectType: "torrent", SubjectId: hash,
                Evidence: new(TorrentSubject: new("one", hash, null, null, 1, endpoint)))).ToList();
        var lookup = new NativeIssueSubjectLookup(config, registry.Object);
        var cursor = await OperationalIssueMonitor.EnrichIncidentSubjectsAsync(current, [], lookup, 0, default);
        if (absent >= 32)
        {
            current[^1].Evidence!.TorrentSubject!.Name.Should().BeNull();
            cursor.Should().Be(32);
            await OperationalIssueMonitor.EnrichIncidentSubjectsAsync(current, [], lookup, cursor, default);
        }
        current[^1].Evidence!.TorrentSubject!.Name.Should().Be("Healthy fixture");
        native.Verify(c => c.GetTorrentAsync(healthy, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("readded", false)]
    [InlineData("older-incarnation", false)]
    [InlineData("repointed", false)]
    [InlineData("legacy-name-change", false)]
    [InlineData("legacy-same-name", false)]
    [InlineData("unbound", false)]
    [InlineData("missing-added", false)]
    public void NativeIssueSubjectDoesNotAttachAnotherIncarnation(string scenario, bool matches)
    {
        var endpoint = new string('A', 64);
        var historical = new TorrentSubjectDisplay("one", "hash", "original", "movies", 10, endpoint);
        var current = historical with { Name = "current" };
        if (scenario == "readded") current = current with { NativeAddedOn = 30 };
        if (scenario == "older-incarnation") current = current with { NativeAddedOn = 9 };
        if (scenario == "repointed") current = current with { NativeEndpointBinding = new string('B', 64) };
        if (scenario == "missing-added") current = current with { NativeAddedOn = null };
        if (scenario.StartsWith("legacy", StringComparison.Ordinal)) historical = historical with { NativeAddedOn = null, NativeEndpointBinding = null };
        if (scenario == "legacy-same-name") current = current with { Name = "original" };
        NativeIssueSubjectLookup.MatchesIncarnation(current, scenario == "unbound" ? null : historical).Should().Be(matches);
    }

    [Fact]
    public async Task ConsolidationIsRecordedWithoutClaimingHnrRecovery()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using (var scope = services.CreateScope()) await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreatedAsync();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        var issue = new OperationalIssueReport("automation.protection", "automation", "Deadline risk", "Credit unverified", "Keep protected",
            ClientInstance: "client", SubjectType: "torrent", SubjectId: "hash");
        await reporter.ReportAsync(issue);
        await reporter.ConsolidateAsync(issue);
        using var read = services.CreateScope();
        var record = await read.ServiceProvider.GetRequiredService<TorrentarrDbContext>().OperationalIssues.AsNoTracking().SingleAsync();
        record.ResolvedAt.Should().NotBeNull();
        record.Resolution.Should().Contain("Consolidated").And.Contain("HnR protection remains active").And.NotContain("Verified recovery");
    }

    [Fact]
    public async Task PendingEvidenceIsRedactedEvenWhenPersistenceIsUnavailable()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        await reporter.ReportAsync(new("test.failure", "system", "Failed", "GET https://user:secret@host/announce/passkey?token=secret", "password=secret", Evidence: new IssueEvidence(Failure: new FailureDiagnosis(
            "https://user:secret@host/private", "GET https://host/passkey?token=secret", "token=secret", "observed",
            "password=secret", "cookie=secret", TransportStatus: "apikey=secret"))));
        var pending = reporter.Pending.Should().ContainSingle().Subject.Report;
        pending.Impact.Should().Contain("host").And.NotContain("secret").And.NotContain("/passkey");
        pending.Remediation.Should().NotContain("secret");
        System.Text.Json.JsonSerializer.Serialize(pending.Evidence!.Failure).Should().NotContain("secret").And.NotContain("passkey");
    }

    [Fact]
    public async Task HealthyResolvesDoNotAcquireAWriteTransaction_ButActiveRecoveryStillWrites()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var commands = new WriteCounter();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection).AddInterceptors(commands)).BuildServiceProvider();
        using (var scope = services.CreateScope()) await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreatedAsync();
        commands.Writes = 0;
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        var issue = new OperationalIssueReport("test.health", "system", "Unavailable", "Work held", "Retry", ArrInstance: "Arr");
        await reporter.ResolveAsync(issue); await reporter.ResolveAsync(issue);
        commands.Writes.Should().Be(0);
        await reporter.ReportAsync(issue);
        commands.Writes = 0;
        await reporter.ResolveAsync(issue with { ArrInstance = "arr" });
        commands.Writes.Should().Be(1);
        commands.Writes = 0;
        await reporter.ResolveAsync(issue);
        commands.Writes.Should().Be(0);
        using var check = services.CreateScope();
        (await check.ServiceProvider.GetRequiredService<TorrentarrDbContext>().OperationalIssues.SingleAsync()).ResolvedAt.Should().NotBeNull();
    }

    private sealed class WriteCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Writes;
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default)
        { Writes++; return ValueTask.FromResult(result); }
    }

    [Fact]
    public async Task IndependentReportersDeduplicatePersistResolveAndReopen()
    {
        var path = Path.Combine(Path.GetTempPath(), "issues-" + Guid.NewGuid().ToString("N") + ".db");
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite($"Data Source={path};Pooling=False")).BuildServiceProvider();
        using (var scope = services.CreateScope()) await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreatedAsync();
        OperationalIssueReporter Reporter() => new(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        using var one = Reporter(); using var two = Reporter();
        var report = new OperationalIssueReport("test.failure", "automation", "Search skipped", "No unsafe update was sent.", "Check Arr.", ArrInstance: "Arr", SubjectId: "42");
        try
        {
            await Task.WhenAll(one.ReportAsync(report), two.ReportAsync(report));
            using (var scope = services.CreateScope())
            {
                var record = await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().OperationalIssues.SingleAsync();
                record.Occurrences.Should().Be(2); record.ResolvedAt.Should().BeNull();
            }
            DateTime originalStart;
            using (var scope = services.CreateScope())
                originalStart = (await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>()
                    .OperationalIssues.SingleAsync()).FirstObserved;
            using (var restartedWhileOpen = Reporter())
                await restartedWhileOpen.ReportAsync(report);
            using (var scope = services.CreateScope())
                (await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>()
                    .OperationalIssues.SingleAsync()).FirstObserved.Should().Be(originalStart);
            await two.ResolveAsync(report);
            using (var scope = services.CreateScope()) (await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().OperationalIssues.SingleAsync()).ResolvedAt.Should().NotBeNull();
            using var restarted = Reporter(); await restarted.ReportAsync(report);
            using (var scope = services.CreateScope())
            {
                var record = await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().OperationalIssues.SingleAsync();
                record.Occurrences.Should().Be(4); record.ResolvedAt.Should().BeNull();
                record.FirstObserved.Should().BeAfter(originalStart);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task DelayedVerificationDoesNotResolveNewerFailureReportedByAnotherWorker()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var read = services.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var clock = new IssueClock(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var config = new TorrentarrConfig();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var verifier = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, config, clock);
        using var worker = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, config, clock);
        var issue = new OperationalIssueReport("test.health", "automation", "First failure", "Work held", "Retry", ArrInstance: "Arr");
        await worker.ReportAsync(issue);
        clock.Advance();
        var oldVerification = clock.GetUtcNow().UtcDateTime;
        config.Apply(config, 2);
        clock.Advance();
        var newFailure = clock.GetUtcNow().UtcDateTime;
        await worker.ReportAsync(issue with { Title = "Newer failure" });
        clock.Advance();

        await verifier.ResolveVerifiedAsync(issue, oldVerification, "Old check completed");

        var active = await db.OperationalIssues.AsNoTracking().SingleAsync();
        active.ResolvedAt.Should().BeNull();
        active.LastObserved.Should().Be(newFailure);
        active.Title.Should().Be("Newer failure");
        active.Occurrences.Should().Be(2);

        var freshVerification = clock.GetUtcNow().UtcDateTime;
        clock.Advance();
        await verifier.ResolveVerifiedAsync(issue, freshVerification, "New check confirmed recovery");
        var recovered = await db.OperationalIssues.AsNoTracking().SingleAsync();
        recovered.ResolvedAt.Should().Be(clock.GetUtcNow().UtcDateTime);
        recovered.Resolution.Should().Be("New check confirmed recovery");
    }

    [Fact]
    public async Task ExactRecoveryCannotCloseSameTimeDifferentFailureAndDelayedReportCanReopen()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var clock = new IssueClock(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var config = new TorrentarrConfig();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config, clock);
        var report = new OperationalIssueReport("worker.search", "system", "Failed search", "Retry", "Inspect",
            ArrInstance: "Arr", SubjectType: "loop", SubjectId: "search", Evidence: new(Detail: "old"));
        await reporter.ReportAsync(report);
        var original = await db.OperationalIssues.AsNoTracking().SingleAsync();
        OperationalIssueVersion Version(Torrentarr.Infrastructure.Database.Models.OperationalIssue row) => new(row.Id, row.ArrInstance, row.LastObserved, row.Occurrences, row.EvidenceJson);
        await reporter.ReportAsync(report with { Evidence = new(Detail: "different") });
        clock.Advance();
        var started = clock.GetUtcNow().UtcDateTime;
        (await reporter.TryResolveExactVerifiedAsync(report, Version(original), started, "Stale proof")).Should().BeFalse();
        var current = await db.OperationalIssues.AsNoTracking().SingleAsync();
        current.ResolvedAt.Should().BeNull();
        current.Occurrences.Should().Be(2);
        (await reporter.TryResolveExactVerifiedAsync(report, Version(current), started, "Verified current phase")).Should().BeTrue();
        var resolved = await db.OperationalIssues.AsNoTracking().SingleAsync();
        resolved.ResolvedAt.Should().NotBeNull();
        resolved.LastObserved.Should().Be(original.LastObserved);
        (await db.OperationalRepairAttempts.AsNoTracking().ToListAsync()).Should().ContainSingle();
        clock.Shift(-10);
        await reporter.ReportAsync(report with { Evidence = new(Detail: "delayed failure") });
        var reopened = await db.OperationalIssues.AsNoTracking().SingleAsync();
        reopened.ResolvedAt.Should().BeNull();
        reopened.Occurrences.Should().Be(3);
        reopened.Evidence!.Detail.Should().Be("delayed failure");
    }

    private sealed class IssueClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance() => Shift(10);
        public void Shift(int seconds) => now = now.AddSeconds(seconds);
    }

    [Fact]
    public async Task RetentionPrunesOnlyVerifiedProfileProofsForPermanentlyExpiredIssues()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        var config = new TorrentarrConfig(); config.ArrInstances["Arr"] = new();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(); await db.Database.EnsureCreatedAsync();
        var observed = DateTime.UtcNow.AddDays(-40);
        foreach (var (subject, code, resolved) in new[]
        {
            ("42,51", "profile.restore", (DateTime?)DateTime.UtcNow.AddDays(-31)),
            ("52,53", "profile.prepare", (DateTime?)DateTime.UtcNow.AddDays(-31)),
            ("54", "profile.restore", (DateTime?)null),
            ("55", "profile.restore", (DateTime?)DateTime.UtcNow.AddDays(-1)),
            ("56", "unrelated", (DateTime?)DateTime.UtcNow.AddDays(-31))
        })
            db.OperationalIssues.Add(new()
            {
                ArrInstance = "Arr",
                SubjectType = "profile",
                SubjectId = subject,
                Code = code,
                FirstObserved = observed,
                LastObserved = observed,
                ResolvedAt = resolved
            });
        await db.SaveChangesAsync();
        var issues = await db.OperationalIssues.AsNoTracking().ToDictionaryAsync(i => i.SubjectId);
        string Proof(string subject, string operation, string owner) => $"profile-{operation}-group:{issues[subject].Id}:{observed.Ticks}:radarr:{new string('A', 64)}::{owner}";
        var expiredRestore = Proof("42,51", "restore", "42");
        var expiredPrepare = Proof("52,53", "prepare", "52");
        var expiredPreparationRestored = Proof("52,53", "prepare", "53");
        var active = Proof("54", "restore", "54");
        var recent = Proof("55", "restore", "55");
        var unrelated = Proof("56", "restore", "56");
        var malformedKey = Proof("42,51", "restore", "bogus");
        var malformedValue = Proof("42,51", "restore", "51");
        var wrongOperation = Proof("42,51", "prepare", "42");
        foreach (var key in new[] { expiredRestore, active, recent, unrelated, malformedKey })
            db.MaintenanceState.Add(new() { Key = key, Data = ProfileGroupRecovery.Verified });
        foreach (var key in new[] { expiredPrepare, wrongOperation })
            db.MaintenanceState.Add(new() { Key = key, Data = ProfileGroupRecovery.Prepared });
        db.MaintenanceState.Add(new() { Key = expiredPreparationRestored, Data = ProfileGroupRecovery.PreparationRestored });
        db.MaintenanceState.Add(new() { Key = malformedValue, Data = "malformed" });
        await db.SaveChangesAsync();
        await reporter.MaintainHistoryAsync(default);
        (await db.MaintenanceState.AsNoTracking().Select(s => s.Key).ToListAsync()).Should().BeEquivalentTo(active, recent, unrelated, malformedKey, malformedValue, wrongOperation);
        (await db.OperationalIssues.AsNoTracking().Select(i => i.SubjectId).ToListAsync()).Should().BeEquivalentTo("54", "55");
    }

    [Theory]
    [InlineData("torrent.removal.StalledDownload")]
    [InlineData("torrent.file-filter.inspection")]
    public async Task RetentionKeepsActiveIssues_AndRemovedInstancesAreExplicitlyRetired(string removalCode)
    {
        var path = Path.Combine(Path.GetTempPath(), "issues-retention-" + Guid.NewGuid().ToString("N") + ".db");
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite($"Data Source={path};Pooling=False")).BuildServiceProvider();
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { ManagedCategories = ["manual"] };
        config.ArrInstances["Sonarr-TV"] = new() { Category = "tv" };
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        try
        {
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(); await db.Database.EnsureCreatedAsync();
                foreach (var (code, resolved, instance) in new[] { ("old-resolved", (DateTime?)DateTime.UtcNow.AddDays(-31), ""), ("old-active", (DateTime?)null, ""), ("recent", (DateTime?)DateTime.UtcNow.AddDays(-1), ""), ("removed", (DateTime?)null, "Removed-Arr") })
                    db.OperationalIssues.Add(new() { Code = code, Category = "system", ArrInstance = instance, FirstObserved = DateTime.UtcNow.AddDays(-50), LastObserved = DateTime.UtcNow.AddDays(-40), ResolvedAt = resolved });
                foreach (var (category, client) in new[] { ("tv", "qBit"), ("manual", "qBit"), ("old-category", "qBit"), ("tv", "removed-client") })
                    db.OperationalIssues.Add(new() { Code = removalCode, ArrInstance = category, ClientInstance = client });
                await db.SaveChangesAsync();
            }
            await reporter.MaintainHistoryAsync(default);
            using (var scope = services.CreateScope())
            {
                var items = await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().OperationalIssues.ToListAsync();
                items.Should().HaveCount(7); items.Single(i => i.Code == "old-active").ResolvedAt.Should().BeNull();
                items.Single(i => i.Code == "removed").Resolution.Should().Be("Instance removed from configuration");
                items.Where(i => i.Code == removalCode && i.ResolvedAt == null).Select(i => i.ArrInstance)
                    .Should().BeEquivalentTo(new[] { "tv", "manual" });
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task HistoryRetiresOnlyStandaloneCategoryWhoseConfiguredOwnerWasRemoved()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients["active"] = new() { ManagedCategories = [" former ", "active", " Case-Alias ", "conflict"] };
        config.TorrentClients["disabled"] = new() { Disabled = true, ManagedCategories = ["disabled"] };
        config.ArrInstances["arr"] = new() { Category = "arr-category" };
        config.ArrInstances["conflict-1"] = new() { Category = "arr-conflict" };
        config.ArrInstances["conflict-2"] = new() { Category = "arr-conflict" };
        config.Settings.FailedCategory = "conflict";
        config.Settings.RecheckCategory = "special";
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var retained = new[] { "active", "case-alias", "disabled", "conflict", "arr-category", "arr-conflict", "special", "", " raw / owner " };
        foreach (var owner in retained.Append("former"))
            db.OperationalIssues.Add(new() { Code = "torrent.processing", SubjectType = "category", SubjectId = owner });
        db.OperationalIssues.Add(new() { Code = "other", SubjectType = "category", SubjectId = "former" });
        db.OperationalIssues.Add(new() { Code = "torrent.processing", SubjectType = "torrent", SubjectId = "former" });
        await db.SaveChangesAsync();
        await reporter.MaintainHistoryAsync(default);
        (await db.OperationalIssues.AsNoTracking().ToListAsync()).Should().OnlyContain(i => i.ResolvedAt == null);

        config.TorrentClients["active"].ManagedCategories = ["active", " Case-Alias ", "conflict"];
        await reporter.MaintainHistoryAsync(default);
        var rows = await db.OperationalIssues.AsNoTracking().ToListAsync();
        var retired = rows.Where(i => i.ResolvedAt != null).Should().ContainSingle().Which;
        retired.Should().BeEquivalentTo(new { Code = "torrent.processing", SubjectType = "category", SubjectId = "former", Resolution = "Category removed from configuration" });
    }

    [Fact]
    public async Task HistoryRetiresOnlyDefinitivelyReassignedCategoryProcessingScopes()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { Host = "fixture", ManagedCategories = ["hand-to-standalone"] };
        config.TorrentClients["disabled-client"] = new() { Disabled = true, Host = "fixture", ManagedCategories = ["disabled-standalone"] };
        config.ArrInstances["New"] = new() { URI = "http://fixture", Category = "hand-to-arr" };
        config.ArrInstances["Old"] = new() { URI = "http://fixture", Category = "renamed" };
        config.ArrInstances["Other"] = new() { URI = "http://fixture", Category = "hand-to-other" };
        config.ArrInstances["Conflict1"] = new() { URI = "http://fixture", Category = "conflict" };
        config.ArrInstances["Conflict2"] = new() { URI = "http://fixture", Category = "conflict" };
        config.ArrInstances["Disabled"] = new() { URI = "http://fixture", Managed = false, Category = "disabled" };
        config.ArrInstances["Case"] = new() { URI = "http://fixture", Category = "Case-Alias" };
        config.ArrInstances["Inactive"] = new() { URI = "http://fixture", SearchOnly = true, Category = "new-inactive" };
        config.ArrInstances["Keep"] = new() { URI = "http://fixture", Category = "keep" };
        config.Settings.FailedCategory = "special";
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var retired = new[]
        {
            ("", "hand-to-arr"), ("Old", "old-absent"), ("Old", "hand-to-standalone"), ("Old", "hand-to-other")
        };
        var retained = new[]
        {
            ("", "conflict"), ("", "disabled"), ("", "disabled-standalone"), ("", "case-alias"), ("", "special"),
            ("Old", "conflict"), ("Old", "disabled"), ("Old", "case-alias"), ("Old", "special"),
            ("Inactive", "old-inactive"), ("Keep", "keep"), ("New", "hand-to-arr")
        };
        foreach (var (arr, owner) in retired.Concat(retained))
            db.OperationalIssues.Add(new() { Code = "torrent.processing", SubjectType = "category", ArrInstance = arr, SubjectId = owner });
        db.OperationalIssues.Add(new() { Code = "unrelated", SubjectType = "category", ArrInstance = "Old", SubjectId = "old-absent" });
        await db.SaveChangesAsync();

        await reporter.MaintainHistoryAsync(default);

        var rows = await db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Where(i => i.ResolvedAt != null).Select(i => (i.ArrInstance, i.SubjectId)).Should().BeEquivalentTo(retired);
        rows.Single(i => i.ResolvedAt != null && i.SubjectId == "old-absent").Resolution.Should().Be("Category removed from configuration");
        rows.Where(i => i.ResolvedAt != null && i.SubjectId != "old-absent").Should().OnlyContain(i => i.Resolution == "Category processing route changed in configuration");
        rows.Where(i => i.ResolvedAt == null && i.Code == "torrent.processing").Select(i => (i.ArrInstance, i.SubjectId)).Should().BeEquivalentTo(retained);
    }

    [Fact]
    public async Task HistoryMaintenanceRetainsUnicodeClientAliasesUntilActuallyRemoved()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit-Ä"] = new() { ManagedCategories = ["manual"] };
        config.ArrInstances["Sonarr-TV"] = new() { Category = "tv" };
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        const string removal = "torrent.removal.StalledDownload";
        db.OperationalIssues.AddRange(
            new() { Code = "alias", ClientInstance = "qBit-ä", ArrInstance = "SONARR-TV" },
            new() { Code = "removed", ClientInstance = "qBit-å" },
            new() { Code = removal, ClientInstance = "qBit-ä", ArrInstance = "manual" },
            new() { Code = removal, ClientInstance = "qBit-ä", ArrInstance = "tv" },
            new() { Code = removal, ClientInstance = "qBit-ä", ArrInstance = "old-category" },
            new() { Code = removal, ClientInstance = "qBit-å", ArrInstance = "manual" });
        await db.SaveChangesAsync();

        await reporter.MaintainHistoryAsync(default);

        var rows = await db.OperationalIssues.AsNoTracking().ToListAsync();
        rows.Where(i => i.ResolvedAt == null).Select(i => (i.Code, i.ClientInstance, i.ArrInstance)).Should().BeEquivalentTo(new[]
        {
            ("alias", "qBit-ä", "SONARR-TV"), (removal, "qBit-ä", "manual"), (removal, "qBit-ä", "tv")
        });
        rows.Where(i => i.ResolvedAt != null).Should().HaveCount(3).And.OnlyContain(i => i.Resolution == "Instance removed from configuration");
    }

    [Fact]
    public async Task UpgradeAddsIssueTableWithoutChangingExistingTorrentState()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.TorrentLibrary.Add(new() { Hash = "kept", QbitInstance = "client", Imported = true }); await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE torrentarr_operational_issues");
        ManualSqliteMigrations.Apply(db); ManualSqliteMigrations.Apply(db);
        (await db.OperationalIssues.CountAsync()).Should().Be(0);
        (await db.TorrentLibrary.SingleAsync()).Imported.Should().BeTrue();
    }

    [Fact]
    public async Task IncidentThatRecoversDuringDatabaseOutageIsRetainedAsResolvedHistory()
    {
        var path = Path.Combine(Path.GetTempPath(), "issues-recovered-" + Guid.NewGuid().ToString("N") + ".db");
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite($"Data Source={path};Pooling=False")).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        var issue = new OperationalIssueReport("profile.prepare", "automation", "Search skipped", "Original profile preserved", "Check Arr", SubjectId: "42");
        try
        {
            await reporter.ReportAsync(issue);
            var originalStart = reporter.Pending.Single().FirstObserved;
            await reporter.ReportAsync(issue);
            await reporter.ResolveAsync(issue);
            reporter.Pending.Should().ContainSingle(p => p.Resolved && p.FirstObserved == originalStart);
            using (var scope = services.CreateScope()) await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreatedAsync();
            await reporter.FlushAsync(default);
            using (var scope = services.CreateScope())
            {
                var record = await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().OperationalIssues.SingleAsync();
                record.Title.Should().Be("Search skipped"); record.ResolvedAt.Should().NotBeNull(); record.FirstObserved.Should().Be(originalStart!.Value);
            }
            reporter.Pending.Should().BeEmpty();
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BufferedLidarrFailureCohortsRetainStillHeldDisjointEvidenceOnlyWithinSameRevision(bool revisionChanged)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = "http://localhost:12345", Category = "test", APIKey = "test" };
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config);
        var catalog = new SearchCatalogState(ArrActivityTracking.ServerKey(config.ArrInstances["Test"]), "test", 123, true, "one");
        var first = new LidarrMetadataFailureRow(1, 1, 1, "first", 1, true, null);
        var second = new LidarrMetadataFailureRow(2, 2, 1, "second", 1, true, null);
        LidarrMetadataIssueScope Evidence(LidarrMetadataFailureRow row) => new(catalog.Server, catalog.Category, catalog.At, catalog.Ready, catalog.Version, [row]);
        var issue = new OperationalIssueReport("arr.sync.installed-file-metadata", "system", "Metadata unavailable", "", "", ArrInstance: "Test", Severity: "warning");
        var now = DateTime.UtcNow;
        // No schema yet: both actual observations must be buffered, not displayed as unverified.
        await reporter.ReportLidarrMetadataAsync(issue, now.AddSeconds(-1), Evidence(first), default);
        if (revisionChanged)
        {
            var next = new TorrentarrConfig();
            next.ArrInstances["Test"] = new() { Type = "lidarr", URI = "http://localhost:12345", Category = "test", APIKey = "test", Search = new() { CustomFormatUnmetSearch = false } };
            config.Apply(next, config.Revision + 1);
        }
        await reporter.ReportLidarrMetadataAsync(issue, now, Evidence(second), default);
        reporter.Pending.Should().BeEmpty();
        await db.Database.EnsureCreatedAsync();
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Test"), catalog);
        db.Albums.AddRange(new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        { EntryId = 1, ArrId = 1, ArtistId = 1, ForeignAlbumId = "first", QualityProfileId = 1, Monitored = true, ArrInstance = "Test", Reason = SonarrSearchScope.FileMetadataUnavailable },
        new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        { EntryId = 2, ArrId = 2, ArtistId = 1, ForeignAlbumId = "second", QualityProfileId = 1, Monitored = true, ArrInstance = "Test", Reason = "None" });
        await db.SaveChangesAsync();
        await reporter.FlushAsync(default);
        if (revisionChanged) (await db.OperationalIssues.AsNoTracking().CountAsync()).Should().Be(0);
        else
        {
            var active = await db.OperationalIssues.AsNoTracking().SingleAsync();
            active.ResolvedAt.Should().BeNull();
            active.Evidence!.Detail.Should().Contain("unavailable inventory: 1");
        }
    }

    private sealed class DelayedMetadataWriter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        internal bool Delay { get; set; }
        internal int BusyCode { get; set; }
        internal CancellationTokenSource? CancelCaller { get; set; }
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Delay && command.CommandText.Contains("torrentarr_maintenance_state", StringComparison.OrdinalIgnoreCase))
            {
                if (BusyCode != 0)
                {
                    CancelCaller?.Cancel();
                    var busy = new Microsoft.Data.Sqlite.SqliteException("fixture", BusyCode);
                    if (BusyCode == 6) throw new DbUpdateException("fixture", busy);
                    throw busy;
                }
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return result;
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public async Task BoundedLidarrMetadataDeferralDoesNotWarnOrPreventUnrelatedIssueFlush(int busyCode, bool cancelCaller)
    {
        using var stop = new CancellationTokenSource();
        var interceptor = new DelayedMetadataWriter { BusyCode = busyCode, CancelCaller = cancelCaller ? stop : null };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection).AddInterceptors(interceptor)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = "http://localhost:12345", Category = "test", APIKey = "test" };
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<OperationalIssueReporter>>();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), logger.Object, config);
        var catalog = new SearchCatalogState(ArrActivityTracking.ServerKey(config.ArrInstances["Test"]), "test", 123, true, "one");
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Test"), catalog);
        var album = new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        { EntryId = 1, ArrId = 1, ArtistId = 1, ForeignAlbumId = "one", QualityProfileId = 1, Monitored = true, ReleaseDate = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), ArrInstance = "Test", Reason = SonarrSearchScope.FileMetadataUnavailable };
        db.Albums.Add(album); await db.SaveChangesAsync();
        var metadata = new OperationalIssueReport("arr.sync.installed-file-metadata", "system", "Metadata unavailable", "", "", ArrInstance: "Test", Severity: "warning");
        var proof = new LidarrMetadataIssueScope(catalog.Server, catalog.Category, catalog.At, catalog.Ready, catalog.Version, [ArrSyncService.MetadataFailureRow(album)]);
        interceptor.Delay = true;
        await reporter.ReportLidarrMetadataAsync(metadata, DateTime.UtcNow.AddSeconds(-1), proof, stop.Token);
        interceptor.CancelCaller = null;
        await reporter.ReportAsync(new("system.fixture", "system", "Separate failure", "", ""));
        (await db.OperationalIssues.AsNoTracking().Select(row => row.Code).ToListAsync()).Should().Equal("system.fixture");
        logger.Verify(log => log.Log(Microsoft.Extensions.Logging.LogLevel.Warning, It.IsAny<Microsoft.Extensions.Logging.EventId>(),
            It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
        interceptor.Delay = false;
        await reporter.FlushAsync(default);
        (await db.OperationalIssues.AsNoTracking().Select(row => row.Code).ToListAsync()).Should().BeEquivalentTo(["system.fixture", metadata.Code]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BufferedRecycleDiscoveryResolutionCannotCrossConfigurationPublication(bool rename)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var config = new TorrentarrConfig(); config.TorrentClients["Old"] = new();
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>()))
            .Returns((string name, long revision) => rename && name == "Old" && revision < config.LatestRevision ? "New" : name);
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection))
            .AddSingleton(reloader.Object).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config);
        var rawPath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "synthetic-recycle"));
        var issue = new OperationalIssueReport(RecyclePreviewEvidence.Code, "automation", "Listing unavailable", "", "", ClientInstance: "Old",
            SubjectType: RecyclePreviewEvidence.DiscoverySubject, SubjectId: RecyclePreviewEvidence.DiscoveryKey(rawPath),
            Evidence: new IssueEvidence(Files: [new(null, null, null, rawPath)]));
        // Missing schema simulates both failure and resolution buffered during an outage.
        await reporter.ReportAsync(issue);
        await reporter.ResolveVerifiedAsync(issue, DateTime.UtcNow.AddSeconds(1), "Fixture proof");
        reporter.Pending.Should().ContainSingle(update => update.Resolved);
        var next = new TorrentarrConfig(); next.TorrentClients[rename ? "New" : "Old"] = new();
        config.Apply(next, config.Revision + 1);
        reporter.Pending.Should().ContainSingle(update => !update.Resolved);
        await db.Database.EnsureCreatedAsync();
        await reporter.FlushAsync(default);
        var saved = await db.OperationalIssues.AsNoTracking().SingleAsync();
        saved.ResolvedAt.Should().BeNull();
        saved.ClientInstance.Should().Be(rename ? "New" : "Old");
        saved.SubjectType.Should().Be(RecyclePreviewEvidence.DiscoverySubject);
        saved.SubjectId.Should().Be(issue.SubjectId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task BufferedLidarrCohortsPreserveNewestAndSurviveInterveningPartialResolution(bool partialResolution, bool olderHeld)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = "http://localhost:12345", Category = "test", APIKey = "test" };
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config);
        var catalog = new SearchCatalogState(ArrActivityTracking.ServerKey(config.ArrInstances["Test"]), "test", 123, true, "one");
        var issue = new OperationalIssueReport("arr.sync.installed-file-metadata", "system", "Metadata unavailable", "", "", ArrInstance: "Test", Severity: "warning");
        var now = DateTime.UtcNow.AddSeconds(-10);
        LidarrMetadataIssueScope Evidence(params LidarrMetadataFailureRow[] rows) => new(catalog.Server, catalog.Category, catalog.At, catalog.Ready, catalog.Version, rows);
        var albums = Enumerable.Range(1, partialResolution ? 2 : 384).Select(id => new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        {
            EntryId = id,
            ArrId = id,
            ArtistId = 1,
            ForeignAlbumId = $"album-{id}",
            QualityProfileId = 1,
            Monitored = true,
            ArrInstance = "Test",
            Reason = (partialResolution ? id == 1 : olderHeld ? id <= 128 : id > 256) ? SonarrSearchScope.FileMetadataUnavailable : "None"
        }).ToArray();
        if (partialResolution)
        {
            await reporter.ReportLidarrMetadataAsync(issue, now, Evidence(ArrSyncService.MetadataFailureRow(albums[0])), default);
            await reporter.ResolveLidarrMetadataVerifiedAsync(issue, now.AddSeconds(1), Evidence(), default);
            await reporter.ReportLidarrMetadataAsync(issue, DateTime.UtcNow.AddSeconds(1), Evidence(ArrSyncService.MetadataFailureRow(albums[1])), default);
        }
        else
        {
            for (var batch = 0; batch < 3; batch++)
                await reporter.ReportLidarrMetadataAsync(issue, now.AddSeconds(batch), Evidence(albums.Skip(batch * 128).Take(128).Select(ArrSyncService.MetadataFailureRow).ToArray()), default);
        }
        await db.Database.EnsureCreatedAsync();
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Test"), catalog);
        db.Albums.AddRange(albums);
        await db.SaveChangesAsync();
        await reporter.FlushAsync(default);
        var active = await db.OperationalIssues.AsNoTracking().SingleAsync();
        active.ResolvedAt.Should().BeNull();
        active.Evidence!.Detail.Should().Contain($"unavailable inventory: {(partialResolution ? 1 : 128)};");
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(9, true)]
    public async Task BufferedLidarrCohortLimitFallsBackToWholeCatalogOnlyOnOverflow(int batches, bool wholeCatalog)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = "http://localhost:12345", Category = "test", APIKey = "test" };
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config);
        var catalog = new SearchCatalogState(ArrActivityTracking.ServerKey(config.ArrInstances["Test"]), "test", 123, true, "one");
        var issue = new OperationalIssueReport("arr.sync.installed-file-metadata", "system", "Metadata unavailable", "", "", ArrInstance: "Test", Severity: "warning");
        var now = DateTime.UtcNow.AddSeconds(-20);
        LidarrMetadataIssueScope Evidence(params LidarrMetadataFailureRow[] rows) => new(catalog.Server, catalog.Category, catalog.At, catalog.Ready, catalog.Version, rows);
        for (var batch = 0; batch < batches; batch++)
            await reporter.ReportLidarrMetadataAsync(issue, now.AddSeconds(batch), Evidence(Enumerable.Range(batch * 128 + 1, 128)
                .Select(id => new LidarrMetadataFailureRow(id, id, 1, $"album-{id}", 1, true, null)).ToArray()), default);
        await db.Database.EnsureCreatedAsync();
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Test"), catalog);
        var first = new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        { EntryId = 1, ArrId = 1, ArtistId = 1, ForeignAlbumId = "album-1", QualityProfileId = 1, Monitored = true, ArrInstance = "Test", Reason = SonarrSearchScope.FileMetadataUnavailable };
        var unrelated = new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        { EntryId = 2000, ArrId = 2000, ArtistId = 1, ForeignAlbumId = "unrelated", QualityProfileId = 1, Monitored = true, ArrInstance = "Test", Reason = SonarrSearchScope.FileMetadataUnavailable };
        db.Albums.AddRange(first, unrelated); await db.SaveChangesAsync();
        await reporter.FlushAsync(default);
        var active = await db.OperationalIssues.AsNoTracking().SingleAsync();
        using var evidence = System.Text.Json.JsonDocument.Parse(active.EvidenceJson!);
        var binding = evidence.RootElement.GetProperty("LidarrFaultBinding");
        binding.GetProperty("WholeCatalog").GetBoolean().Should().Be(wholeCatalog);
        binding.GetProperty("Rows").GetArrayLength().Should().Be(wholeCatalog ? 0 : 1);
        first.Reason = "None"; await db.SaveChangesAsync();
        await reporter.ResolveLidarrMetadataVerifiedAsync(issue, DateTime.UtcNow, Evidence(), default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.HasValue.Should().Be(!wholeCatalog);
    }

    [Theory]
    [InlineData("missing-mode")]
    [InlineData("empty-cohort")]
    [InlineData("noncanonical-identity")]
    public async Task InvalidLidarrFaultBindingCannotPartiallyClearStillHeldIssue(string malformed)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = "http://localhost:12345", Category = "test", APIKey = "test" };
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config);
        var catalog = new SearchCatalogState(ArrActivityTracking.ServerKey(config.ArrInstances["Test"]), "test", 123, true, "one");
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Test"), catalog);
        var album = new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        { EntryId = 1, ArrId = 1, ArtistId = 1, ForeignAlbumId = "first", QualityProfileId = 1, Monitored = true, ArrInstance = "Test", Reason = SonarrSearchScope.FileMetadataUnavailable };
        db.Albums.Add(album); await db.SaveChangesAsync();
        LidarrMetadataIssueScope Evidence(params LidarrMetadataFailureRow[] rows) => new(catalog.Server, catalog.Category, catalog.At, catalog.Ready, catalog.Version, rows);
        var issue = new OperationalIssueReport("arr.sync.installed-file-metadata", "system", "Metadata unavailable", "", "", ArrInstance: "Test", Severity: "warning");
        await reporter.ReportLidarrMetadataAsync(issue, DateTime.UtcNow.AddSeconds(-1), Evidence(ArrSyncService.MetadataFailureRow(album)), default);
        var active = await db.OperationalIssues.AsNoTracking().SingleAsync();
        var evidence = System.Text.Json.Nodes.JsonNode.Parse(active.EvidenceJson!)!.AsObject();
        var binding = evidence["LidarrFaultBinding"]!.AsObject();
        if (malformed == "missing-mode")
        {
            binding.Remove("WholeCatalog");
            album.Reason = "None";
            db.Albums.Add(new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
            { EntryId = 2, ArrId = 2, ArtistId = 1, ForeignAlbumId = "other", QualityProfileId = 1, Monitored = true, ArrInstance = "Test", Reason = SonarrSearchScope.FileMetadataUnavailable });
            await db.SaveChangesAsync();
        }
        else if (malformed == "empty-cohort") binding["Rows"] = new System.Text.Json.Nodes.JsonArray();
        else binding["Rows"]![0]!["Identity"] = binding["Rows"]![0]!["Identity"]!.GetValue<string>().ToLowerInvariant();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_operational_issues SET EvidenceJson={evidence.ToJsonString()} WHERE Id={active.Id}");
        await reporter.ResolveLidarrMetadataVerifiedAsync(issue, DateTime.UtcNow, Evidence(), default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyVerifiedLidarrFaultCohortResolvesWhileUnrelatedMetadataRemainsHeld(bool wholeCatalog)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.ArrInstances["Test"] = new() { Type = "lidarr", URI = "http://localhost:12345", Category = "test", APIKey = "test" };
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config);
        var catalog = new SearchCatalogState(ArrActivityTracking.ServerKey(config.ArrInstances["Test"]), "test", 123, true, "one");
        MaintenancePersistence.Write(db, SearchCatalogState.ObservationKey("Test"), catalog);
        var first = new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        { EntryId = 1, ArrId = 1, ArtistId = 1, ForeignAlbumId = "first", QualityProfileId = 1, Monitored = true, ArrInstance = "Test", Reason = SonarrSearchScope.FileMetadataUnavailable };
        var second = new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        { EntryId = 2, ArrId = 2, ArtistId = 1, ForeignAlbumId = "second", QualityProfileId = 1, Monitored = true, ArrInstance = "Test", Reason = SonarrSearchScope.FileMetadataUnavailable };
        var third = new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel
        { EntryId = 3, ArrId = 3, ArtistId = 1, ForeignAlbumId = "third", QualityProfileId = 1, Monitored = true, ArrInstance = "Test", Reason = SonarrSearchScope.FileMetadataUnavailable };
        db.Albums.AddRange(first, second, third);
        await db.SaveChangesAsync();
        LidarrMetadataIssueScope Evidence(params LidarrMetadataFailureRow[] rows) => new(catalog.Server, catalog.Category, catalog.At, catalog.Ready, catalog.Version, rows);
        var issue = new OperationalIssueReport("arr.sync.installed-file-metadata", "system", "Metadata unavailable", "", "", ArrInstance: "Test", Severity: "warning");
        await reporter.ReportLidarrMetadataAsync(issue, DateTime.UtcNow.AddSeconds(-1),
            Evidence(wholeCatalog ? [] : [ArrSyncService.MetadataFailureRow(first), ArrSyncService.MetadataFailureRow(second)]), default);
        var prior = await db.OperationalIssues.AsNoTracking().SingleAsync();
        prior.ResolvedAt.Should().BeNull();
        first.Reason = "None";
        await db.SaveChangesAsync();
        await reporter.ResolveLidarrMetadataVerifiedAsync(issue, DateTime.UtcNow, Evidence(), default);
        var partial = await db.OperationalIssues.AsNoTracking().SingleAsync();
        partial.ResolvedAt.Should().BeNull();
        partial.LastObserved.Should().Be(prior.LastObserved);
        if (!wholeCatalog) partial.Evidence!.Detail.Should().Contain("unavailable inventory: 1;");
        second.Reason = "None";
        await db.SaveChangesAsync();
        await reporter.ResolveLidarrMetadataVerifiedAsync(issue, DateTime.UtcNow, Evidence(), default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.HasValue.Should().Be(!wholeCatalog);
        (await db.Albums.AsNoTracking().SingleAsync(album => album.EntryId == 3)).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        third.Reason = "None";
        await db.SaveChangesAsync();
        await reporter.ResolveLidarrMetadataVerifiedAsync(issue, DateTime.UtcNow, Evidence(), default);
        (await db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingIssueOrderingUsesEvidenceTimeDuringDatabaseOutage(bool verifiedRecovery)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var clock = new IssueClock(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, new(), clock);
        var issue = new OperationalIssueReport("test.health", "automation", "Newer failure", "Work held", "Retry");
        await reporter.ReportAsync(issue);
        var originalAt = clock.GetUtcNow().UtcDateTime;
        if (verifiedRecovery)
        {
            clock.Advance();
            var verificationStarted = clock.GetUtcNow().UtcDateTime;
            clock.Advance();
            await reporter.ResolveVerifiedAsync(issue, verificationStarted, "Deferred recovery");
            clock.Shift(-5); // Failure occurred after verification started, before its result was queued.
        }
        else
            clock.Shift(-10);
        var delayedAt = clock.GetUtcNow().UtcDateTime;
        await reporter.ReportAsync(issue with { Title = "Delayed failure" });

        await db.Database.EnsureCreatedAsync();
        await reporter.FlushAsync(default);

        var active = await db.OperationalIssues.AsNoTracking().SingleAsync();
        active.Title.Should().Be(verifiedRecovery ? "Delayed failure" : "Newer failure");
        active.LastObserved.Should().Be(verifiedRecovery ? delayedAt : originalAt);
        active.ResolvedAt.Should().BeNull();
        reporter.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task UnavailableDatabaseDoesNotThrow_BoundsBacklog_AndRetriesAfterMigration()
    {
        var path = Path.Combine(Path.GetTempPath(), "issues-pending-" + Guid.NewGuid().ToString("N") + ".db");
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite($"Data Source={path};Pooling=False")).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        try
        {
            for (var i = 0; i < 105; i++) await reporter.ReportAsync(new("test", "system", "Unavailable", "Held back", "Retry", SubjectId: i.ToString()));
            reporter.Pending.Should().HaveCount(100);
            using (var scope = services.CreateScope()) await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreatedAsync();
            await reporter.FlushAsync(default); reporter.Pending.Should().BeEmpty();
            using (var scope = services.CreateScope()) (await scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().OperationalIssues.CountAsync()).Should().Be(100);
        }
        finally { File.Delete(path); }
    }
}

using System.Net;
using Microsoft.AspNetCore.Hosting;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;
using Moq;

namespace Torrentarr.Host.Tests.Api;

[Collection("HostWeb")]
public sealed class OperationalIssueEndpointTests
{
    private sealed class IssueClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds = 30) => _now = _now.AddSeconds(seconds);
    }

    private sealed class IssueFactory : TorrentarrWebApplicationFactory
    {
        public IssueClock Clock { get; } = new();
        public ITorrentClientRegistry? Registry { get; init; }
        public IProcessOrchestrator? Workers { get; init; }
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                if (Registry != null) services.AddSingleton<ITorrentClientRegistry>(Registry);
                if (Workers != null) services.AddSingleton<IProcessOrchestrator>(Workers);
            });
        }
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task MalformedIssueEvidenceDoesNotHideMixedListOrDetailRows(string prefix)
    {
        using var factory = new IssueFactory();
        using var client = factory.CreateClientWithApiToken();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var at = factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-2);
        var rows = new[] { (Type: "torrent", Id: new string('a', 40), Evidence: "{"), (Type: "service", Id: "broken", Evidence: "{"), (Type: "service", Id: "healthy", Evidence: JsonSerializer.Serialize(new IssueEvidence(Detail: "fixture verified detail"))) };
        foreach (var row in rows)
            db.OperationalIssues.Add(new()
            {
                Code = "test.inspect",
                Category = "automation",
                ClientInstance = "fixture",
                SubjectType = row.Type,
                SubjectId = row.Id,
                EvidenceJson = row.Evidence,
                FirstObserved = at,
                LastObserved = at,
                Occurrences = 1,
                Target = "config"
            });
        await db.SaveChangesAsync();

        var list = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues");
        list.GetProperty("available").GetBoolean().Should().BeTrue();
        var group = list.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("code").GetString() == "test.inspect");
        group.GetProperty("affected").GetInt32().Should().Be(3);
        var detail = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues/" + group.GetProperty("id").GetInt64());
        detail.GetProperty("available").GetBoolean().Should().BeTrue();
        foreach (var result in new[] { group.GetProperty("examples"), detail.GetProperty("items") })
        {
            result.GetArrayLength().Should().Be(3);
            foreach (var item in result.EnumerateArray())
            {
                item.TryGetProperty("evidenceJson", out _).Should().BeFalse();
                var good = item.GetProperty("subjectId").GetString() == "healthy";
                item.GetProperty("evidenceUnavailable").GetBoolean().Should().Be(!good);
                if (good) item.GetProperty("evidence").GetProperty("detail").GetString().Should().Be("fixture verified detail");
                else item.GetProperty("evidence").ValueKind.Should().Be(JsonValueKind.Null);
            }
        }
        var original = await db.OperationalIssues.AsNoTracking().Where(i => i.Code == "test.inspect").ToListAsync();
        original.Count(i => i.EvidenceJson == "{").Should().Be(2);
        FluentActions.Invoking(() => _ = original.First(i => i.EvidenceJson == "{").Evidence).Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task HistoricalIssueRetainsStoredNamesAndSuppliesCanonicalNavigation(string prefix)
    {
        using var factory = new IssueFactory();
        using var client = factory.CreateClientWithApiToken();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["qBit-É"] = new();
        config.ArrInstances["Sonarr-É"] = new();
        config.Trackers = [new() { ClientIds = ["qBit-é"], Uri = "https://fixture.invalid" }];
        config.ArrInstances["Sonarr-É"].Torrent.FailedTorrentDestinations = [new() { Client = "qBit-é", Category = "fixture" }];
        var presented = await client.GetFromJsonAsync<JsonElement>(prefix + "/config");
        presented.GetProperty("Trackers")[0].GetProperty("ClientIds")[0].GetString().Should().Be("qBit-É");
        var arrs = prefix == "/api" ? presented.GetProperty("ArrInstances") : presented;
        arrs.GetProperty("Sonarr-É").GetProperty("Torrent").GetProperty("FailedTorrentDestinations")[0].GetProperty("Client").GetString().Should().Be("qBit-É");
        config.Trackers[0].ClientIds![0].Should().Be("qBit-é");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var row = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = "test.identity",
            Category = "automation",
            ClientInstance = "qBit-é",
            ArrInstance = "Sonarr-é",
            SubjectId = "fixture",
            FirstObserved = factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-2),
            LastObserved = factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-2),
            Target = "config",
            Occurrences = 1
        };
        db.OperationalIssues.Add(row);
        await db.SaveChangesAsync();
        var response = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues");
        var group = response.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("code").GetString() == row.Code);
        foreach (var item in new[] { group, group.GetProperty("examples")[0] })
        {
            item.GetProperty("clientInstance").GetString().Should().Be("qBit-é");
            item.GetProperty("configuredClientInstance").GetString().Should().Be("qBit-É");
            item.GetProperty("configuredArrInstance").GetString().Should().Be("Sonarr-É");
        }
        var detail = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues/" + group.GetProperty("id").GetInt64());
        detail.GetProperty("items")[0].GetProperty("configuredClientInstance").GetString().Should().Be("qBit-É");
        (await db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == row.Id)).ClientInstance.Should().Be("qBit-é");
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task ReadsRedactedWorkerSubjectMetadataWithoutClientRequests(string prefix)
    {
        var registry = new Mock<ITorrentClientRegistry>();
        var remote = new Mock<ITorrentClient>(MockBehavior.Strict);
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns(remote.Object);
        using var factory = new IssueFactory { Registry = registry.Object };
        using var http = factory.CreateClientWithApiToken();
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string first = "first";
        const string second = "second";
        var cfg = factory.Services.GetRequiredService<TorrentarrConfig>();
        var workerCache = new DbTorrentCacheService(factory.Services.GetRequiredService<IServiceScopeFactory>(),
            cfg, NullLogger<DbTorrentCacheService>.Instance, "worker:Fixture");
        using var workerScope = factory.Services.CreateScope();
        var workerDb = workerScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var report = new OperationalIssueReport("fixture.subject", "automation", "Fixture subject", "", "",
            ClientInstance: first, SubjectType: "torrent", SubjectId: hash);
        using var worker = new OperationalIssueReporter(factory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, cfg, factory.Clock, workerCache);
        using (workerCache.BeginObservation(workerDb, new TorrentInfo
        {
            ClientInstanceId = first,
            Hash = hash,
            Name = "Fixture first password=secret-value",
            Category = "fixture-alpha"
        }))
            await worker.ReportAsync(report);
        using (workerCache.BeginObservation(workerDb, new TorrentInfo
        {
            ClientInstanceId = second,
            Hash = hash,
            Name = "Fixture second",
            Category = ""
        }))
            await worker.ReportAsync(report with { ClientInstance = second });
        await worker.ReportAsync(report with { ClientInstance = "" });
        factory.Clock.Advance();

        var data = await http.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=active&q=Fixture%20subject");
        var byClient = data.GetProperty("items").EnumerateArray().ToDictionary(
            group => group.GetProperty("clientInstance").GetString()!, group => group.GetProperty("examples")[0]);
        byClient[first].GetProperty("subjectName").GetString().Should().StartWith("Fixture first").And.NotContain("secret-value");
        byClient[first].GetProperty("subjectCategory").GetString().Should().Be("fixture-alpha");
        byClient[second].GetProperty("subjectName").GetString().Should().Be("Fixture second");
        byClient[second].GetProperty("subjectCategory").GetString().Should().Be("");
        byClient[""].GetProperty("subjectName").ValueKind.Should().Be(JsonValueKind.Null);
        factory.Services.GetRequiredService<ITorrentCacheService>().GetName(first, hash).Should().BeNull();
        remote.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("same")]
    [InlineData("readded")]
    [InlineData("repointed")]
    public async Task ActiveIssueSearchUsesTheSameRecordedIncidentNameAsItsDisplay(string scenario)
    {
        const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var endpoint = new string('A', 64);
        var registry = new Mock<ITorrentClientRegistry>();
        var native = new Mock<ITorrentClient>();
        registry.Setup(r => r.GetClient("one")).Returns(native.Object);
        using var factory = new IssueFactory { Registry = registry.Object };
        using var http = factory.CreateClientWithApiToken();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var added = factory.Clock.GetUtcNow().AddHours(-1).ToUnixTimeSeconds();
        native.Setup(c => c.GetTorrentAsync(hash, It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentInfo
        {
            Hash = hash,
            AddedOn = scenario == "readded" ? added + 10 : added,
            EndpointBinding = scenario == "repointed" ? new string('B', 64) : endpoint,
            Name = "Fresh name",
            Category = "movies"
        });
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        await reporter.ReportAsync(new("fixture.identity", "automation", "Identity test", "", "",
            ClientInstance: "one", SubjectType: "torrent", SubjectId: hash,
            Evidence: new(TorrentSubject: new("one", hash, "Original issue name", "movies", added, endpoint))));
        factory.Clock.Advance();
        var response = await http.GetFromJsonAsync<JsonElement>("/web/issues?q=Original%20issue%20name");
        var example = response.GetProperty("items")[0].GetProperty("examples")[0];
        example.GetProperty("subjectName").GetString().Should().Be("Original issue name");
        response.GetProperty("total").GetInt32().Should().Be(1);
        var unrelated = await http.GetFromJsonAsync<JsonElement>("/web/issues?q=Fresh%20name");
        unrelated.GetProperty("total").GetInt32().Should().Be(0);
        native.Verify(c => c.GetTorrentAsync(hash, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task RemovalIssuesFilterByArrIdentityAndLinkTruthfulLogStreams(string prefix)
    {
        using var factory = new IssueFactory();
        using var client = factory.CreateClientWithApiToken();
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.ArrInstances["Radarr-fixture"] = new() { Category = "native-category", Type = "radarr" };
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        var report = new OperationalIssueReport("torrent.removal.RejectedByAllowlist", "automation", "Fixture removal", "", "",
            ArrInstance: "Radarr-fixture", ClientInstance: "fixture-client", SubjectType: "torrent", SubjectId: "arr-hash");
        await reporter.ReportAsync(report);
        await reporter.ReportAsync(report with { ArrInstance = "", SubjectId = "client-hash" });
        await reporter.ReportAsync(report with { ArrInstance = "native-category", SubjectId = "legacy-hash" });
        factory.Clock.Advance();

        var arr = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?instance=Radarr-fixture&q=Fixture%20removal");
        arr.GetProperty("total").GetInt32().Should().Be(1);
        arr.GetProperty("items")[0].GetProperty("examples")[0].GetProperty("relatedLogStream").GetString().Should().Be("worker-Radarr-fixture");

        var all = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?instance=fixture-client&q=Fixture%20removal");
        all.GetProperty("total").GetInt32().Should().Be(3);
        var examples = all.GetProperty("items").EnumerateArray().ToDictionary(
            item => item.GetProperty("arrInstance").GetString()!, item => item.GetProperty("examples")[0]);
        examples[""].GetProperty("relatedLogStream").GetString().Should().Be("torrentarr");
        examples["native-category"].GetProperty("relatedLogStream").GetString().Should().Be("all");
        examples["native-category"].GetProperty("subjectId").GetString().Should().Be("legacy-hash");
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task RepairProgressUsesObservedBlockersAndVerifiedRecoveryOnly(string prefix)
    {
        using var factory = new IssueFactory();
        using var client = factory.CreateClientWithApiToken();
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        var upstream = new OperationalIssueReport("repair.fixture", "automation", "Repair fixture", "", "",
            ArrInstance: "Sonarr-fixture", Evidence: new(Failure: FailureDiagnostics.Create("Arr", "read queue", "rate-limit")));
        var maintenance = new OperationalIssueReport("maintenance.preview.file-list-failed", "automation", "Preview fixture", "", "",
            ClientInstance: "qBit-fixture", SubjectType: "preview");
        await reporter.ReportAsync(upstream);
        await reporter.ReportAsync(maintenance);
        factory.Clock.Advance();

        async Task<JsonElement> Sample(string state, string code) =>
            (await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state={state}")).GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("code").GetString() == code).GetProperty("examples")[0];
        var blocked = (await Sample("active", upstream.Code)).GetProperty("repairProgress");
        blocked.GetProperty("state").GetString().Should().Be("upstream");
        blocked.GetProperty("nextAttemptAt").ValueKind.Should().Be(JsonValueKind.Null);
        (await Sample("active", maintenance.Code)).GetProperty("repairProgress").ValueKind.Should().Be(JsonValueKind.Null);

        await reporter.ResolveVerifiedAsync(maintenance, DateTime.UtcNow.AddSeconds(1), "Verified by background maintenance inspection");
        var recovered = await Sample("resolved", maintenance.Code);
        var repair = recovered.GetProperty("repairProgress");
        repair.GetProperty("state").GetString().Should().Be("verified");
        repair.GetProperty("verifiedAt").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        var id = recovered.GetProperty("id").GetInt64();
        var detail = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/{id}?state=resolved");
        detail.GetProperty("items")[0].GetProperty("repairProgress").GetProperty("state").GetString().Should().Be("verified");
        detail.GetProperty("items")[0].GetProperty("repairHistory")[0].GetProperty("outcome").GetString().Should().Be("verified");

        factory.Clock.Advance(1);
        await reporter.ReportAsync(maintenance);
        factory.Clock.Advance();
        var recurrent = (await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/{id}?state=active")).GetProperty("items")[0];
        recurrent.GetProperty("resolvedAt").ValueKind.Should().Be(JsonValueKind.Null);
        recurrent.GetProperty("repairProgress").ValueKind.Should().Be(JsonValueKind.Null);
        recurrent.GetProperty("repairHistory")[0].GetProperty("outcome").GetString().Should().Be("verified");
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task ActiveWorkerErrorShowsCheckingOnlyWhileItsNewerCycleIsObserved(string prefix)
    {
        const string instance = "Sonarr-checking";
        var state = new ProcessStatus { Name = instance, IsAlive = true };
        var worker = new Mock<IProcessOrchestrator>(MockBehavior.Strict);
        worker.Setup(w => w.GetProcessStatusAsync()).ReturnsAsync(new Dictionary<string, ProcessStatus> { [instance] = state });
        using var factory = new IssueFactory { Workers = worker.Object };
        using var client = factory.CreateClientWithApiToken();
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        var report = new OperationalIssueReport("worker.search", "system", "Worker search recovery fixture", "", "",
            ArrInstance: instance, SubjectType: "loop", SubjectId: "search");
        await reporter.ReportAsync(report);
        factory.Clock.Advance(45);
        var now = factory.Clock.GetUtcNow();
        state.ConfigRevision = factory.Services.GetRequiredService<TorrentarrConfig>().LatestRevision;
        state.LastHeartbeat = now.UtcDateTime;
        state.Search = new("Running", now.AddSeconds(-5));

        async Task<JsonElement> Sample() =>
            (await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=active&instance={instance}"))
            .GetProperty("items").EnumerateArray().Single().GetProperty("examples")[0];
        var checking = await Sample();
        checking.GetProperty("severity").GetString().Should().Be("error");
        checking.GetProperty("resolvedAt").ValueKind.Should().Be(JsonValueKind.Null);
        checking.GetProperty("repairProgress").GetProperty("state").GetString().Should().Be("checking");

        factory.Clock.Advance(15);
        var stale = await Sample();
        stale.GetProperty("repairProgress").ValueKind.Should().Be(JsonValueKind.Null);
        stale.GetProperty("resolvedAt").ValueKind.Should().Be(JsonValueKind.Null);
        worker.Verify(w => w.GetProcessStatusAsync(), Times.Exactly(2));
        worker.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task DismissalHidesOnlyCurrentWarningsAndSurvivesRepeatedObservations(string prefix)
    {
        using var factory = new IssueFactory();
        using var client = factory.CreateClientWithApiToken();
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        var warning = new OperationalIssueReport("test.dismissal", "automation", "Test warning", "Impact", "Remediation",
            ClientInstance: "qBit-General", SubjectId: "warning", Severity: "warning");
        var second = warning with { SubjectId = "second" };
        var error = warning with { SubjectId = "error", Severity = "error" };
        await reporter.ReportAsync(warning);
        await reporter.ReportAsync(second);
        await reporter.ReportAsync(error);
        factory.Clock.Advance();

        async Task<JsonElement> Group(string state) =>
            (await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state={state}&q=Test%20warning"))
            .GetProperty("items")[0];
        var id = (await Group("active")).GetProperty("id").GetInt64();
        var route = $"{prefix}/issues/{id}/dismissal";
        async Task SetDismissed(bool dismissed) =>
            (await client.PutAsJsonAsync(route, new { dismissed })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await SetDismissed(true);
        (await Group("active")).GetProperty("severity").GetString().Should().Be("error");
        (await Group("active")).GetProperty("affected").GetInt32().Should().Be(1);
        (await Group("dismissed")).GetProperty("affected").GetInt32().Should().Be(2);
        var detail = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/{id}?state=dismissed");
        detail.GetProperty("total").GetInt32().Should().Be(2);
        var summary = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/summary");
        summary.GetProperty("counts").EnumerateArray().Single(item => item.GetProperty("code").GetString() == warning.Code)
            .GetProperty("affected").GetInt32().Should().Be(1);

        await reporter.ReportAsync(warning);
        (await Group("dismissed")).GetProperty("affected").GetInt32().Should().Be(2);
        await SetDismissed(false);
        (await Group("active")).GetProperty("affected").GetInt32().Should().Be(3);
        await SetDismissed(true);
        await reporter.ReportAsync(warning with { Severity = "error" });
        (await Group("active")).GetProperty("affected").GetInt32().Should().Be(2);
        (await Group("dismissed")).GetProperty("affected").GetInt32().Should().Be(1);

        await reporter.ResolveAsync(second);
        factory.Clock.Advance(1);
        await reporter.ReportAsync(second);
        factory.Clock.Advance();
        (await Group("active")).GetProperty("affected").GetInt32().Should().Be(3);
    }

    [Theory]
    [InlineData(TorrentRemovalIntent.RejectedByAllowlist, false)]
    [InlineData(TorrentRemovalIntent.StalledDownload, false)]
    [InlineData(TorrentRemovalIntent.StalledDownload, true)]
    public async Task RemovalWarningsStayActiveUntilRecoveryIsVerified(TorrentRemovalIntent intent, bool removeTorrent)
    {
        using var factory = new IssueFactory();
        using var http = factory.CreateClient();
        const string instance = "qBit-General";
        const string category = "sonarr-tv";
        var allowlist = intent == TorrentRemovalIntent.RejectedByAllowlist;
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.Settings.Tagless = true;
        config.TorrentClients[instance] = new();
        config.ArrInstances["Sonarr-TV"] = new()
        {
            Category = category,
            Torrent = { FileExtensionAllowlist = [@"\.mkv$"], StalledDelay = allowlist ? -1 : 0 }
        };
        var blockedState = allowlist ? "downloading" : "stalledDL";
        var torrent = new TorrentInfo
        {
            Hash = "blocked-removal",
            Category = category,
            ClientInstanceId = instance,
            State = blockedState,
            AddedOn = 1,
            LastActivity = 1,
            Progress = 0.5,
            AmountLeft = 100
        };
        List<TorrentInfo> inventory = [torrent];
        List<TorrentFileRecord> files = [new() { Name = "episode.txt" }];
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => inventory);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => files);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(instance)).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [instance] = client.Object });
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(torrent, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        seeding.Setup(s => s.EvaluateRemovalAsync(torrent, intent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([new("test.blocker", "Original blocker evidence", "Retry after recovery")]));
        var failScan = false;
        seeding.Setup(s => s.ApplySeedingLimitsAsync(torrent, It.IsAny<CancellationToken>()))
            .Returns(() => failScan ? Task.FromException(new IOException("inspection failed")) : Task.CompletedTask);
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync(category, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalResult());
        var cache = factory.Services.GetRequiredService<ITorrentCacheService>();

        async Task Scan(bool fullScan = false)
        {
            using var scope = factory.Services.CreateScope();
            var services = scope.ServiceProvider;
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object,
                services.GetRequiredService<TorrentarrDbContext>(), config, cache,
                seedingService: seeding.Object, issues: services.GetRequiredService<IOperationalIssueReporter>(), clock: factory.Clock);
            if (fullScan) await processor.ProcessTorrentsAsync(category);
            else await processor.ProcessTorrentAsync(torrent.Hash);
        }

        async Task AssertIssue(string state, int count, int occurrences = 0)
        {
            factory.Clock.Advance();
            var response = await http.GetFromJsonAsync<JsonElement>($"/web/issues?state={state}&q={intent}");
            response.GetProperty("available").GetBoolean().Should().BeTrue();
            response.GetProperty("total").GetInt32().Should().Be(count);
            if (count == 0) return;
            var group = response.GetProperty("items")[0];
            group.GetProperty("affected").GetInt32().Should().Be(1);
            group.GetProperty("occurrences").GetInt32().Should().Be(occurrences);
            group.GetProperty("impact").GetString().Should().Contain("Original blocker evidence");
            var blocker = group.GetProperty("examples")[0].GetProperty("evidence").GetProperty("removal").GetProperty("blockers")[0];
            blocker.GetProperty("code").GetString().Should().Be("test.blocker");
            blocker.GetProperty("reason").GetString().Should().Be("Original blocker evidence");
            blocker.GetProperty("remediation").GetString().Should().Be("Retry after recovery");
        }

        await Scan();
        await AssertIssue("active", 1, 1);
        torrent.State = "queuedDL";
        await Scan();
        await AssertIssue("active", 1, 1);
        cache.Clear();
        await Scan();
        await AssertIssue("active", 1, 1);

        torrent.State = blockedState;
        if (allowlist)
        {
            var excluded = files;
            files = [];
            await Scan();
            await AssertIssue("active", 1, 1);
            var unverified = await http.GetFromJsonAsync<JsonElement>("/web/issues?state=active&q=File%20filter%20inspection%20deferred");
            unverified.GetProperty("total").GetInt32().Should().Be(1);
            files = excluded;
        }
        await Scan();
        await AssertIssue("active", 1, 2);
        if (allowlist)
        {
            var verified = await http.GetFromJsonAsync<JsonElement>("/web/issues?state=active&q=File%20filter%20inspection%20deferred");
            verified.GetProperty("total").GetInt32().Should().Be(0);
        }

        files = [new() { Name = "episode.mkv" }];
        torrent.State = "downloading";
        torrent.Availability = 1;
        failScan = true;
        await FluentActions.Awaiting(() => Scan()).Should().ThrowAsync<IOException>();
        await AssertIssue("active", 1, 2);
        failScan = false;
        if (removeTorrent) inventory = [];
        await Scan(fullScan: removeTorrent);
        await AssertIssue("active", 0);
        await AssertIssue("resolved", 1, 2);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task IssuesAreGroupedFilteredAndResolved(string prefix)
    {
        using var factory = new IssueFactory(); using var client = factory.CreateClientWithApiToken();
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        var issue = new OperationalIssueReport("test.profile", "automation", "Search skipped", "Original profile preserved.", "Check profiles.", ArrInstance: "Sonarr-TV", SubjectId: "1", Severity: "warning");
        await reporter.ReportAsync(issue.WithEvidence("password=private-test-value"));
        await reporter.ReportAsync(issue with { SubjectId = "2" });
        factory.Clock.Advance(29);
        var hidden = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues");
        hidden.GetProperty("total").GetInt32().Should().Be(0);
        await reporter.ReportAsync(issue.WithEvidence("password=private-test-value"));
        factory.Clock.Advance(1);
        var newError = issue with { SubjectId = "new-error", Severity = "error" };
        await reporter.ReportAsync(newError);
        var response = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues?category=automation");
        response.GetProperty("available").GetBoolean().Should().BeTrue();
        response.GetProperty("total").GetInt32().Should().Be(1);
        var group = response.GetProperty("items")[0]; group.GetProperty("affected").GetInt32().Should().Be(2);
        group.GetProperty("severity").GetString().Should().Be("warning");
        var details = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues/" + group.GetProperty("id").GetInt64());
        details.GetProperty("total").GetInt32().Should().Be(2);
        await reporter.ResolveAsync(newError);
        await reporter.ResolveAsync(issue);
        var active = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues");
        active.GetProperty("items")[0].GetProperty("affected").GetInt32().Should().Be(1);
        var activeGroup = active.GetProperty("items")[0];
        activeGroup.GetProperty("hasResolvedItems").GetBoolean().Should().BeTrue();
        var scopedDetails = prefix + "/issues/" + activeGroup.GetProperty("id").GetInt64();
        var activeItems = await client.GetFromJsonAsync<JsonElement>(scopedDetails + "?state=active");
        activeItems.GetProperty("total").GetInt32().Should().Be(1);
        var recoveredItems = await client.GetFromJsonAsync<JsonElement>(scopedDetails + "?state=resolved&severity=warning&page_size=1");
        recoveredItems.GetProperty("total").GetInt32().Should().Be(1);
        var recoveredItem = recoveredItems.GetProperty("items")[0];
        recoveredItem.GetProperty("subjectId").GetString().Should().Be("1");
        recoveredItem.GetProperty("evidence").GetProperty("detail").GetString().Should().NotContain("private-test-value");
        recoveredItem.TryGetProperty("evidenceJson", out _).Should().BeFalse();
        var history = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues?state=resolved");
        history.GetProperty("items")[0].GetProperty("affected").GetInt32().Should().Be(2);
        (await client.GetAsync(prefix + "/issues?state=invalid")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var summary = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues/summary");
        summary.GetProperty("activeGroups").GetInt32().Should().Be(1);
        factory.Clock.Advance(1);
        await reporter.ReportAsync(issue);
        var briefIssue = issue with { SubjectId = "brief" };
        await reporter.ReportAsync(briefIssue);
        await reporter.ResolveAsync(briefIssue);
        var stillOne = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues");
        stillOne.GetProperty("items")[0].GetProperty("affected").GetInt32().Should().Be(1);
        factory.Clock.Advance();
        var recurrent = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues");
        recurrent.GetProperty("items")[0].GetProperty("affected").GetInt32().Should().Be(2);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task TorrentSubjectsUseClientScopedNamesAndCategoriesWithoutChangingIdentity(string prefix)
    {
        using var factory = new IssueFactory(); using var client = factory.CreateClientWithApiToken();
        var cache = (DbTorrentCacheService)factory.Services.GetRequiredService<ITorrentCacheService>();
        using var observedScope = factory.Services.CreateScope();
        var observedDb = observedScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        using (cache.BeginObservation(observedDb, new TorrentInfo
        {
            ClientInstanceId = "qBit-General",
            Hash = "abc123",
            Name = "A Returners Magic S02E04",
            Category = "sonarr-anime token=secret"
        }))
        {
            cache.GetName("another-client", "abc123").Should().BeNull();
            await factory.Services.GetRequiredService<IOperationalIssueReporter>().ReportAsync(new(
                "import.ownership", "automation", "Import processing route is unresolved", "Import skipped", "Check category routing",
                ClientInstance: "qBit-General", SubjectType: "torrent", SubjectId: "abc123"));
        }
        factory.Clock.Advance();
        var response = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues");
        var group = response.GetProperty("items")[0];
        var example = group.GetProperty("examples")[0];
        example.GetProperty("subjectId").GetString().Should().Be("abc123");
        example.GetProperty("subjectName").GetString().Should().Be("A Returners Magic S02E04");
        example.GetProperty("subjectCategory").GetString().Should().Be("sonarr-anime token=[redacted]");
        var details = await client.GetFromJsonAsync<JsonElement>(prefix + "/issues/" + group.GetProperty("id").GetInt64());
        details.GetProperty("items")[0].GetProperty("subjectName").GetString().Should().Be("A Returners Magic S02E04");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdIssueMetadataNeverReadsTheRemoteClient(bool fail)
    {
        var torrentClient = new Moq.Mock<Torrentarr.Core.Interfaces.ITorrentClient>();
        if (fail) torrentClient.Setup(c => c.GetTorrentsAsync(null, null, Moq.It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("unavailable"));
        else torrentClient.Setup(c => c.GetTorrentsAsync(null, null, Moq.It.IsAny<CancellationToken>())).ReturnsAsync([
            new Torrentarr.Core.Models.TorrentInfo { Hash = "abc123", Name = "Anime episode", Category = "autobrr" }]);
        var registry = new Moq.Mock<Torrentarr.Core.Interfaces.ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit-General")).Returns(torrentClient.Object);
        using var source = new IssueFactory();
        using var factory = source.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton(registry.Object)));
        using var client = factory.CreateClient();
        await factory.Services.GetRequiredService<IOperationalIssueReporter>().ReportAsync(new(
            "import.ownership", "automation", "Import processing route is unresolved", "Import skipped", "Check category routing",
            ClientInstance: "qBit-General", SubjectType: "torrent", SubjectId: "abc123"));
        source.Clock.Advance();
        var response = await client.GetFromJsonAsync<JsonElement>("/web/issues");
        response.GetProperty("available").GetBoolean().Should().BeTrue();
        var example = response.GetProperty("items")[0].GetProperty("examples")[0];
        example.GetProperty("subjectName").ValueKind.Should().Be(JsonValueKind.Null);
        example.GetProperty("subjectCategory").ValueKind.Should().Be(JsonValueKind.Null);
        torrentClient.Verify(c => c.GetTorrentsAsync(null, null, Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
    }

    [Fact]
    public async Task GroupedPageReturnsOnlyItsFiveExamplesAndItsOwnResolvedHistory()
    {
        using var factory = new IssueFactory();
        using var client = factory.CreateClientWithApiToken();
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        var first = new OperationalIssueReport("sample-first", "automation", "First", "", "", SubjectType: "service");
        var second = first with { Code = "sample-second", Title = "Second" };
        for (var i = 1; i <= 7; i++)
        {
            await reporter.ReportAsync(first with { SubjectId = "first-" + i });
            await reporter.ReportAsync(second with { SubjectId = "second-" + i });
        }
        await reporter.ResolveAsync(first with { SubjectId = "first-1" });
        factory.Clock.Advance();
        var response = await client.GetFromJsonAsync<JsonElement>("/web/issues");
        var groups = response.GetProperty("items").EnumerateArray().ToArray();
        groups.Should().HaveCount(2);
        foreach (var group in groups)
        {
            var isFirst = group.GetProperty("code").GetString() == first.Code;
            group.GetProperty("affected").GetInt32().Should().Be(isFirst ? 6 : 7);
            group.GetProperty("hasResolvedItems").GetBoolean().Should().Be(isFirst);
            var examples = group.GetProperty("examples").EnumerateArray().ToArray();
            examples.Should().HaveCount(5).And.OnlyContain(i => i.GetProperty("subjectId").GetString()!.StartsWith(isFirst ? "first-" : "second-"));
        }
    }

    [Theory]
    [InlineData("Sonarr-Anime", "Sonarr-Anime", 0, false, false)]
    [InlineData("Sonarr-Anime", "Sonarr-Anime", 1, false, false)]
    [InlineData("Sonarr-Anime", "Sonarr-Anime", 2, false, false)]
    [InlineData("Sonarr-Änime", "sonarr-änime", 0, false, false)]
    [InlineData("Sonarr-Änime", "Sonarr-Änime", 1, false, false)]
    [InlineData("Sonarr-Änime", "sonarr-änime", 1, false, false)]
    [InlineData("Sonarr-Änime", "sonarr-änime", 1, true, false)]
    [InlineData("Sonarr-Änime", "sonarr-änime", 2, true, false)]
    [InlineData("Sonarr-Änime", "sonarr-änime", 1, true, true)]
    public async Task ArrOnlyIssues_UseOnlyUnambiguousLibraryAssociation(string arrName, string storedArr, int matches, bool addAlias, bool distinctRawClient)
    {
        using var factory = new IssueFactory();
        using var client = factory.CreateClient();
        var config = factory.Services.GetRequiredService<Torrentarr.Core.Configuration.TorrentarrConfig>();
        config.ArrInstances[arrName] = new() { Category = "sonarr-anime" };
        var unambiguous = matches == 1 && !distinctRawClient;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Torrentarr.Infrastructure.Database.TorrentarrDbContext>();
            for (var n = 0; n < matches; n++)
                db.TorrentLibrary.Add(new() { Hash = "abc123", ArrInstance = storedArr, QbitInstance = "client-" + n });
            // Legacy rows may differ in hash/Arr casing. Only an identical raw client can collapse.
            if (addAlias) db.TorrentLibrary.Add(new()
            {
                Hash = "ABC123",
                ArrInstance = arrName,
                QbitInstance = distinctRawClient ? "CLIENT-0" : "client-0"
            });
            // Same hash belonging to another Arr must not affect the match.
            db.TorrentLibrary.Add(new() { Hash = "abc123", ArrInstance = "Other-Arr", QbitInstance = "wrong" });
            var now = factory.Clock.GetUtcNow().UtcDateTime;
            db.OperationalIssues.Add(new()
            {
                Code = "import.replacement",
                Category = "automation",
                Title = "Replacement failed",
                Impact = "Retrying",
                Remediation = "Check logs",
                ArrInstance = arrName,
                SubjectType = "torrent",
                SubjectId = "ABC123",
                FirstObserved = now,
                LastObserved = now,
                Occurrences = 1,
                EvidenceJson = JsonSerializer.Serialize(new IssueEvidence(
                    TorrentSubject: new("client-0", "ABC123", "Anime episode", "sonarr-anime/season")))
            });
            await db.SaveChangesAsync();
        }
        factory.Clock.Advance();
        var response = await client.GetFromJsonAsync<JsonElement>("/web/issues");
        var group = response.GetProperty("items")[0];
        var example = group.GetProperty("examples")[0];
        example.GetProperty("subjectName").GetString().Should().Be(unambiguous ? "Anime episode" : null);
        example.GetProperty("relatedLogStream").GetString().Should().Be("worker-" + arrName);
        example.GetProperty("subjectCategory").GetString().Should().Be(unambiguous ? "sonarr-anime/season" : "sonarr-anime");
        example.GetProperty("clientInstance").GetString().Should().BeEmpty();
        var history = await client.GetFromJsonAsync<JsonElement>("/web/issues/" + group.GetProperty("id").GetInt64());
        history.GetProperty("items")[0].GetProperty("subjectName").GetString().Should().Be(unambiguous ? "Anime episode" : null);
        history.GetProperty("items")[0].GetProperty("subjectCategory").GetString().Should().Be(unambiguous ? "sonarr-anime/season" : "sonarr-anime");
    }

    [Fact]
    public async Task ActionableMigrationIssuesAreVisibleWhileRetiredNoticesAreHidden()
    {
        using var factory = new IssueFactory();
        using var client = factory.CreateClientWithApiToken();
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        var issue = new OperationalIssueReport("config.migration-action-required", "system", "Migrated configuration needs review",
            "Free-space protection is disabled.", "Configure a readable monitor path.", ClientInstance: "qBit", Target: "config");
        await reporter.ReportAsync(issue);
        await reporter.ReportAsync(issue with { Code = "config.migration" });
        factory.Clock.Advance();

        var response = await client.GetFromJsonAsync<JsonElement>("/web/issues");
        response.GetProperty("total").GetInt32().Should().Be(1);
        var group = response.GetProperty("items")[0];
        group.GetProperty("code").GetString().Should().Be(issue.Code);
        var details = await client.GetFromJsonAsync<JsonElement>("/web/issues/" + group.GetProperty("id").GetInt64());
        details.GetProperty("total").GetInt32().Should().Be(1);
        var summary = await client.GetFromJsonAsync<JsonElement>("/web/issues/summary");
        summary.GetProperty("activeGroups").GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task PendingRecoveryOnlyHidesIssuesItCanResolve(string prefix)
    {
        using var factory = new IssueFactory();
        var now = factory.Clock.GetUtcNow().UtcDateTime;
        var started = now.AddMinutes(-4);
        var finished = now.AddMinutes(-3);
        var scenarios = new (string Code, DateTime Observed, DateTime Completed, DateTime? Started)[]
        {
            ("verified-older", started.AddSeconds(-1), finished, started),
            ("verified-equal-start", started, finished, started),
            ("verified-newer", started.AddSeconds(1), finished, started),
            ("verified-backwards-clock", started.AddSeconds(-1), started.AddSeconds(-2), started),
            ("unverified-equal-completion", finished, finished, null)
        };
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns(scenarios.Select(test => new PendingOperationalIssue(
            new OperationalIssueReport(test.Code, "automation", "Visibility fixture", "Impact", "Retry"),
            true, test.Completed, VerificationStartedAt: test.Started)).ToArray());
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton(reporter.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            db.OperationalIssues.AddRange(scenarios.Select(test => new Torrentarr.Infrastructure.Database.Models.OperationalIssue
            {
                Code = test.Code,
                Category = "automation",
                Title = "Visibility fixture",
                FirstObserved = now.AddMinutes(-10),
                LastObserved = test.Observed
            }));
            await db.SaveChangesAsync();
        }

        string[] Codes(JsonElement rows) => rows.EnumerateArray().Select(i => i.GetProperty("code").GetString()!).ToArray();
        var issues = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?q=Visibility%20fixture");
        Codes(issues.GetProperty("items")).Should().BeEquivalentTo(
            ["verified-equal-start", "verified-newer", "verified-backwards-clock"]);
        var summary = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/summary");
        Codes(summary.GetProperty("counts")).Where(code => scenarios.Any(test => test.Code == code)).Should().BeEquivalentTo(
            ["verified-equal-start", "verified-newer", "verified-backwards-clock"]);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task UnicodeIncidentNameSearchMatchesPersistedAndPendingDisplay(string prefix)
    {
        using var factory = new IssueFactory();
        var now = factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-2);
        const string name = "Pokémon \"例\"";
        OperationalIssueReport Report(string hash) => new("automation.tracker", "automation", "Tracker failure", "Hash only", "Retry",
            ClientInstance: "fixture", SubjectType: "torrent", SubjectId: hash,
            Evidence: new(TorrentSubject: new("fixture", hash, name, "movies", 1, new string('A', 64))));
        var saved = Report(new string('a', 40));
        var pending = Report(new string('b', 40));
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns([new PendingOperationalIssue(pending, false, now)]);
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(reporter.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            db.OperationalIssues.Add(new()
            {
                Code = saved.Code,
                Category = saved.Category,
                ClientInstance = saved.ClientInstance,
                SubjectType = saved.SubjectType,
                SubjectId = saved.SubjectId,
                Title = saved.Title,
                Impact = saved.Impact,
                FirstObserved = now,
                LastObserved = now,
                EvidenceJson = JsonSerializer.Serialize(saved.Evidence)
            });
            await db.SaveChangesAsync();
        }
        var result = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?q={Uri.EscapeDataString(name)}");
        result.GetProperty("available").GetBoolean().Should().BeTrue();
        var group = result.GetProperty("items").EnumerateArray().Single();
        group.GetProperty("affected").GetInt32().Should().Be(1);
        group.GetProperty("examples").EnumerateArray().Single().GetProperty("subjectName").GetString().Should().Be(name);
        var pendingMatch = result.GetProperty("pending").EnumerateArray().Single().GetProperty("report");
        pendingMatch.GetProperty("subjectId").GetString().Should().Be(pending.SubjectId);
        pendingMatch.GetProperty("evidence").GetProperty("torrentSubject").GetProperty("name").GetString().Should().Be(name);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task PendingAndSavedIssuesCountEachCurrentSubjectOnce(string prefix)
    {
        using var factory = new IssueFactory();
        var now = factory.Clock.GetUtcNow().UtcDateTime;
        var outage = new OperationalIssueReport("test.pending", "automation", "Pending warning", "Impact", "Retry",
            ArrInstance: "Sonarr-One", ClientInstance: "qBit-One", SubjectType: "torrent", SubjectId: "same", Severity: "warning");
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns(new[]
        {
            new PendingOperationalIssue(outage with { ArrInstance = "sonarr-one", Severity = "error", Title = "New escalation" }, false, now.AddSeconds(-10)),
            new PendingOperationalIssue(outage with { SubjectId = "saved" }, false, now.AddMinutes(-3)),
            new PendingOperationalIssue(outage with { SubjectId = "pending" }, false, now.AddMinutes(-2)),
            new PendingOperationalIssue(outage with { Code = "test.pending-only", ArrInstance = "Pending-Only", ClientInstance = "New-Client", Title = "Pending only" }, false, now.AddMinutes(-2)),
            new PendingOperationalIssue(outage with { SubjectId = "acknowledged" }, false, now.AddMinutes(-1)),
            new PendingOperationalIssue(outage with { Code = "too-early" }, false, now.AddSeconds(-29)),
            new PendingOperationalIssue(outage with { Code = "thumbnail.fetch" }, false, now.AddMinutes(-1))
        });
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(reporter.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            foreach (var subject in new[] { "same", "saved", "acknowledged" })
                db.OperationalIssues.Add(new()
                {
                    Code = outage.Code,
                    Category = outage.Category,
                    ArrInstance = outage.ArrInstance,
                    ClientInstance = outage.ClientInstance,
                    SubjectType = outage.SubjectType,
                    SubjectId = subject,
                    Title = "Saved warning",
                    Severity = "warning",
                    FirstObserved = now.AddMinutes(-5),
                    LastObserved = now.AddMinutes(-2),
                    DismissedAt = subject == "acknowledged" ? now.AddMinutes(-1) : null
                });
            await db.SaveChangesAsync();
        }
        var summary = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/summary");
        summary.GetProperty("available").GetBoolean().Should().BeTrue();
        var counts = summary.GetProperty("counts").EnumerateArray().Where(i => i.GetProperty("code").GetString()!.StartsWith("test.pending")).ToArray();
        counts.Should().HaveCount(2);
        var mixed = counts.Single(i => i.GetProperty("code").GetString() == outage.Code);
        mixed.GetProperty("affected").GetInt32().Should().Be(3);
        mixed.GetProperty("severity").GetString().Should().Be("error");
        summary.GetProperty("activeGroups").GetInt32().Should().Be(2);
        summary.GetProperty("instances").EnumerateArray().Select(i => i.GetString()).Should().Contain(["Pending-Only", "New-Client"]);
        var issues = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?category=automation");
        issues.GetProperty("total").GetInt32().Should().Be(1); // saved groups only
        issues.GetProperty("items")[0].GetProperty("affected").GetInt32().Should().Be(1);
        issues.GetProperty("items")[0].GetProperty("examples")[0].GetProperty("subjectId").GetString().Should().Be("saved");
        issues.GetProperty("pending").GetArrayLength().Should().Be(3);
        var errors = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?q=New%20escalation&severity=error");
        errors.GetProperty("total").GetInt32().Should().Be(0);
        errors.GetProperty("pending").GetArrayLength().Should().Be(1);
        var pendingOnly = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?instance=Pending-Only");
        pendingOnly.GetProperty("total").GetInt32().Should().Be(0);
        pendingOnly.GetProperty("pending").GetArrayLength().Should().Be(1);
        var dismissed = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=dismissed");
        dismissed.GetProperty("pending").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData("/web", "qBit-ä", "torrent")]
    [InlineData("/web", "qBit-ä", "client")]
    [InlineData("/api", "QBIT-Ä", "torrent")]
    [InlineData("/api", "QBIT-Ä", "client")]
    public async Task PendingUnicodeClientObservationReplacesItsSavedSubjectWithoutDuplicatingCount(string prefix, string pendingClient, string subjectType)
    {
        using var factory = new IssueFactory();
        var now = factory.Clock.GetUtcNow().UtcDateTime;
        const string canonical = "qBit-ä";
        var savedClient = subjectType == "client" ? "QBIT-Ä" : canonical;
        var issue = new OperationalIssueReport("test.unicode-pending", "automation", "Latest error", "Impact", "Retry",
            ClientInstance: pendingClient, SubjectType: subjectType, SubjectId: subjectType == "client" ? pendingClient : "same");
        PendingOperationalIssue[] updates = [new(issue, false, now.AddMinutes(-1))];
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns(() => updates);
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(reporter.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        var config = host.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients[canonical] = new() { Host = "fixture" };
        config.TorrentClients["qBit-å"] = new() { Host = "fixture-other" };
        ConfigValidationHelper.ValidateTorrentClients(config).Ok.Should().BeTrue();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            foreach (var name in new[] { savedClient, "qBit-å" })
                db.OperationalIssues.Add(new()
                {
                    Code = issue.Code,
                    Category = issue.Category,
                    ClientInstance = name,
                    SubjectType = issue.SubjectType,
                    SubjectId = subjectType == "client" ? name : issue.SubjectId,
                    Title = "Older saved warning",
                    Severity = "warning",
                    FirstObserved = now.AddMinutes(-4),
                    LastObserved = now.AddMinutes(-2)
                });
            await db.SaveChangesAsync();
        }
        var summary = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/summary");
        summary.GetProperty("available").GetBoolean().Should().BeTrue();
        var counts = summary.GetProperty("counts").EnumerateArray().Where(o => o.GetProperty("code").GetString() == issue.Code).ToArray();
        counts.Should().HaveCount(2);
        counts.Should().OnlyContain(o => o.GetProperty("affected").GetInt32() == 1);
        counts.Single(o => o.GetProperty("clientInstance").GetString() == savedClient).GetProperty("severity").GetString().Should().Be("error");
        var list = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?category=automation&instance={Uri.EscapeDataString(canonical)}");
        list.GetProperty("available").GetBoolean().Should().BeTrue();
        list.GetProperty("total").GetInt32().Should().Be(0);
        list.GetProperty("pending").EnumerateArray().Should().ContainSingle().Which.GetProperty("report").GetProperty("clientInstance").GetString().Should().Be(savedClient);
        var sibling = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?instance={Uri.EscapeDataString("qBit-å")}");
        sibling.GetProperty("total").GetInt32().Should().Be(1);
        sibling.GetProperty("pending").GetArrayLength().Should().Be(0);

        updates = [new(issue, true, now.AddMinutes(-1), VerificationStartedAt: now.AddMinutes(-1))];
        var recovered = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/summary");
        recovered.GetProperty("available").GetBoolean().Should().BeTrue();
        recovered.GetProperty("counts").EnumerateArray().Where(o => o.GetProperty("code").GetString() == issue.Code)
            .Should().ContainSingle().Which.GetProperty("clientInstance").GetString().Should().Be("qBit-å");
    }

    [Fact]
    public async Task PreexistingUnicodeAliasRowsRemainReadableWithoutMergingOrDiscardingHistory()
    {
        using var factory = new IssueFactory();
        var now = factory.Clock.GetUtcNow().UtcDateTime;
        var issue = new OperationalIssueReport("test.unicode-legacy-alias", "automation", "Latest error", "Impact", "Retry",
            ClientInstance: "qBit-ä", SubjectId: "same");
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns([new(issue, false, now.AddMinutes(-1))]);
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(reporter.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        host.Services.GetRequiredService<TorrentarrConfig>().TorrentClients["qBit-ä"] = new() { Host = "fixture" };
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            foreach (var name in new[] { "qBit-ä", "QBIT-Ä" })
                db.OperationalIssues.Add(new()
                {
                    Code = issue.Code,
                    Category = issue.Category,
                    ClientInstance = name,
                    SubjectId = issue.SubjectId,
                    Title = "Older saved history",
                    FirstObserved = now.AddMinutes(-4),
                    LastObserved = now.AddMinutes(-2)
                });
            await db.SaveChangesAsync();
        }
        var summary = await client.GetFromJsonAsync<JsonElement>("/web/issues/summary");
        summary.GetProperty("available").GetBoolean().Should().BeTrue();
        var counts = summary.GetProperty("counts").EnumerateArray().Where(o => o.GetProperty("code").GetString() == issue.Code).ToArray();
        counts.Should().HaveCount(2).And.OnlyContain(o => o.GetProperty("affected").GetInt32() == 1); // Distinct stored groups remain visible until verified recovery.
        var list = await client.GetFromJsonAsync<JsonElement>($"/web/issues?instance={Uri.EscapeDataString("QBIT-Ä")}");
        list.GetProperty("available").GetBoolean().Should().BeTrue();
        list.GetProperty("total").GetInt32().Should().Be(1);
        list.GetProperty("items")[0].GetProperty("clientInstance").GetString().Should().Be("QBIT-Ä");
        list.GetProperty("pending").GetArrayLength().Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifiedRecoveryClosesHistoricalUnicodeAliasesWithinTheirOwnWatermarks(bool newerAlias)
    {
        using var factory = new IssueFactory();
        var now = factory.Clock.GetUtcNow().UtcDateTime;
        var started = now.AddMinutes(-1);
        var report = new OperationalIssueReport("test.unicode-alias-recovery", "automation", "Recovery test", "Impact", "Retry",
            ClientInstance: "qBit-ä", SubjectId: "same");
        PendingOperationalIssue[] updates = [];
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns(() => updates);
        using var client = factory.CreateClientWithApiToken();
        factory.Services.GetRequiredService<TorrentarrConfig>().TorrentClients["qBit-ä"] = new() { Host = "fixture" };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            foreach (var name in new[] { "qBit-ä", "QBIT-Ä", "qBit-å" })
                db.OperationalIssues.Add(new()
                {
                    Code = report.Code,
                    Category = report.Category,
                    ClientInstance = name,
                    SubjectId = report.SubjectId,
                    Title = report.Title,
                    FirstObserved = now.AddMinutes(-4),
                    LastObserved = newerAlias && name == "QBIT-Ä" ? started : started.AddTicks(-1)
                });
            await db.SaveChangesAsync();
        }
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        var initial = await client.GetFromJsonAsync<JsonElement>("/web/issues/summary");
        initial.GetProperty("activeGroups").GetInt32().Should().Be(3);
        var list = await client.GetFromJsonAsync<JsonElement>("/web/issues");
        list.GetProperty("total").GetInt32().Should().Be(3);

        using var pendingHost = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(reporter.Object)));
        using var pendingClient = pendingHost.CreateClient();
        pendingClient.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        pendingHost.Services.GetRequiredService<TorrentarrConfig>().TorrentClients["qBit-ä"] = new() { Host = "fixture" };
        updates = [new(report, true, now, VerificationStartedAt: started)];
        var pendingList = await pendingClient.GetFromJsonAsync<JsonElement>("/web/issues");
        pendingList.GetProperty("total").GetInt32().Should().Be(newerAlias ? 2 : 1);
        var pendingSummary = await pendingClient.GetFromJsonAsync<JsonElement>("/web/issues/summary");
        pendingSummary.GetProperty("activeGroups").GetInt32().Should().Be(newerAlias ? 2 : 1);

        await factory.Services.GetRequiredService<IOperationalIssueReporter>().ResolveVerifiedAsync(report, started, "Verified");
        using var verify = factory.Services.CreateScope();
        var resolvedDb = verify.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var rows = await resolvedDb.OperationalIssues.Where(i => i.Code == report.Code).ToListAsync();
        rows.Should().HaveCount(3);
        rows.Single(i => i.ClientInstance == "qBit-ä").ResolvedAt.Should().NotBeNull();
        rows.Single(i => i.ClientInstance == "QBIT-Ä").ResolvedAt.HasValue.Should().Be(!newerAlias);
        rows.Single(i => i.ClientInstance == "qBit-å").ResolvedAt.Should().BeNull();
        var historyIds = await resolvedDb.OperationalRepairAttempts.Select(a => a.IssueId).ToListAsync();
        historyIds.Should().BeEquivalentTo(rows.Where(i => i.ResolvedAt.HasValue).Select(i => i.Id));
        var active = await client.GetFromJsonAsync<JsonElement>("/web/issues");
        active.GetProperty("total").GetInt32().Should().Be(newerAlias ? 2 : 1);
        var history = await client.GetFromJsonAsync<JsonElement>("/web/issues?state=resolved");
        history.GetProperty("total").GetInt32().Should().Be(newerAlias ? 1 : 2);
    }

    [Theory]
    [InlineData("qBit-ä")]
    [InlineData("QBIT-Ä")]
    public async Task ReporterUsesConfiguredUnicodeClientIdentityAcrossReportsAndVerifiedRecovery(string subsequentClient)
    {
        using var factory = new IssueFactory(); using var client = factory.CreateClientWithApiToken();
        const string canonical = "qBit-ä";
        var config = factory.Services.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients[canonical] = new() { Host = "fixture" };
        ConfigValidationHelper.ValidateTorrentClients(config).Ok.Should().BeTrue();
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        var issue = new OperationalIssueReport("test.unicode-reporter", "automation", "Warning", "Impact", "Retry",
            ClientInstance: canonical, SubjectType: "torrent", SubjectId: "same", Severity: "warning");
        await reporter.ReportAsync(issue);
        factory.Clock.Advance(1);
        await reporter.ReportAsync(issue with { ClientInstance = subsequentClient, Severity = "error" });
        factory.Clock.Advance(30);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            var rows = db.OperationalIssues.Where(i => i.Code == issue.Code).ToList();
            rows.Should().ContainSingle().Which.ClientInstance.Should().Be(canonical);
            rows[0].Severity.Should().Be("error");
            rows[0].Occurrences.Should().Be(2);
        }
        var aliasList = await client.GetFromJsonAsync<JsonElement>($"/web/issues?instance={Uri.EscapeDataString("QBIT-Ä")}&q=Warning");
        aliasList.GetProperty("total").GetInt32().Should().Be(1);
        await reporter.ResolveVerifiedAsync(issue with { ClientInstance = subsequentClient }, factory.Clock.GetUtcNow().UtcDateTime, "Verified");
        var list = await client.GetFromJsonAsync<JsonElement>("/web/issues?state=active&q=Warning");
        list.GetProperty("total").GetInt32().Should().Be(0);
        var history = await client.GetFromJsonAsync<JsonElement>("/web/issues?state=resolved&q=Warning");
        history.GetProperty("items")[0].GetProperty("examples")[0].GetProperty("clientInstance").GetString().Should().Be(canonical);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task CrossProcessPendingRecoveryCannotHideFailureObservedAfterVerificationStarted(string prefix)
    {
        using var factory = new IssueFactory();
        var now = factory.Clock.GetUtcNow().UtcDateTime;
        var started = now.AddMinutes(-4);
        var finished = now.AddMinutes(-3);
        var failure = new OperationalIssueReport("test.pending-evidence", "automation", "Newer failure", "Impact", "Retry");
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns(new[]
        {
            new PendingOperationalIssue(failure, false, started.AddSeconds(5), FirstObserved: started),
            new PendingOperationalIssue(failure, true, finished, VerificationStartedAt: started),
            new PendingOperationalIssue(failure with { SubjectId = "equal" }, true, finished, VerificationStartedAt: started),
            new PendingOperationalIssue(failure with { SubjectId = "equal" }, false, started),
            new PendingOperationalIssue(failure with { SubjectId = "covered" }, false, started.AddSeconds(-5)),
            new PendingOperationalIssue(failure with { SubjectId = "covered" }, true, finished, VerificationStartedAt: started),
            new PendingOperationalIssue(failure with { SubjectId = "backwards" }, false, started.AddSeconds(-1)),
            new PendingOperationalIssue(failure with { SubjectId = "backwards" }, true, started.AddSeconds(-2), VerificationStartedAt: started),
            new PendingOperationalIssue(failure with { SubjectId = "covered-equal" }, false, started),
            new PendingOperationalIssue(failure with { SubjectId = "covered-equal" }, true, started)
        });
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(reporter.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        var issues = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?q=Newer%20failure");
        issues.GetProperty("pending").EnumerateArray().Select(p => p.GetProperty("report").GetProperty("subjectId").GetString()).Should().BeEquivalentTo(["", "equal", "backwards"]);
        var summary = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/summary");
        summary.GetProperty("counts").EnumerateArray().Single(p => p.GetProperty("code").GetString() == failure.Code).GetProperty("affected").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task PendingReportsAcrossManyWorkerBacklogsDoNotExhaustSqlExpressionDepth()
    {
        using var factory = new IssueFactory();
        var observed = factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        var failure = new OperationalIssueReport("test.pending-bulk", "automation", "Pending backlog", "Impact", "Retry", ClientInstance: "qBit-One");
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns(Enumerable.Range(1, 1000)
            .Select(i => new PendingOperationalIssue(failure with { SubjectId = "pending-" + i }, false, observed)).ToArray());
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(reporter.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            db.OperationalIssues.Add(new()
            {
                Code = failure.Code,
                Category = failure.Category,
                ClientInstance = failure.ClientInstance,
                SubjectId = "saved",
                Title = failure.Title,
                FirstObserved = observed,
                LastObserved = observed
            });
            await db.SaveChangesAsync();
        }
        var summary = await client.GetFromJsonAsync<JsonElement>("/web/issues/summary");
        summary.GetProperty("available").GetBoolean().Should().BeTrue();
        summary.GetProperty("counts").EnumerateArray().Single(p => p.GetProperty("code").GetString() == failure.Code).GetProperty("affected").GetInt32().Should().Be(1001);
        var issues = await client.GetFromJsonAsync<JsonElement>("/web/issues?category=automation");
        issues.GetProperty("available").GetBoolean().Should().BeTrue();
        issues.GetProperty("total").GetInt32().Should().Be(1);
        issues.GetProperty("pending").GetArrayLength().Should().Be(1000);
    }

    [Fact]
    public async Task PendingRecoveryAcrossManyWorkerBacklogsPreservesStrictTimestampWatermarks()
    {
        using var factory = new IssueFactory();
        var started = factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-3);
        var completed = started.AddMinutes(1);
        var failure = new OperationalIssueReport("test.pending-recovery-bulk", "automation", "Recovery backlog", "Impact", "Retry", ClientInstance: "qBit-One");
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns(Enumerable.Range(1, 1000)
            .Select(i => new PendingOperationalIssue(failure with { SubjectId = "pending-" + i }, true, completed, VerificationStartedAt: started)).ToArray());
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(reporter.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            foreach (var (subject, observed) in new[] { ("pending-1", started.AddTicks(-1)), ("pending-2", started), ("pending-3", started.AddTicks(1)), ("other", started.AddMinutes(-1)) })
                db.OperationalIssues.Add(new()
                {
                    Code = failure.Code,
                    Category = failure.Category,
                    ClientInstance = failure.ClientInstance,
                    SubjectId = subject,
                    Title = failure.Title,
                    Severity = "warning",
                    FirstObserved = started.AddMinutes(-2),
                    LastObserved = observed
                });
            await db.SaveChangesAsync();
        }
        var summary = await client.GetFromJsonAsync<JsonElement>("/web/issues/summary");
        summary.GetProperty("available").GetBoolean().Should().BeTrue();
        summary.GetProperty("counts").EnumerateArray().Single(p => p.GetProperty("code").GetString() == failure.Code).GetProperty("affected").GetInt32().Should().Be(3);
        var issues = await client.GetFromJsonAsync<JsonElement>("/web/issues?category=automation");
        issues.GetProperty("available").GetBoolean().Should().BeTrue();
        issues.GetProperty("total").GetInt32().Should().Be(1);
        issues.GetProperty("items")[0].GetProperty("examples").EnumerateArray().Select(i => i.GetProperty("subjectId").GetString())
            .Should().BeEquivalentTo(["pending-2", "pending-3", "other"]);
        issues.GetProperty("pending").GetArrayLength().Should().Be(0);
        var groupId = issues.GetProperty("items")[0].GetProperty("id").GetInt64();
        var detail = await client.GetFromJsonAsync<JsonElement>($"/web/issues/{groupId}?state=active");
        detail.GetProperty("total").GetInt32().Should().Be(3);
        (await client.PutAsJsonAsync($"/web/issues/{groupId}/dismissal", new { dismissed = true })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var dismissed = await client.GetFromJsonAsync<JsonElement>("/web/issues?state=dismissed");
        dismissed.GetProperty("items")[0].GetProperty("affected").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task PendingSubjectKeysCannotCollideWhenInstanceAndSubjectIdsContainDelimiters()
    {
        using var factory = new IssueFactory();
        var observed = factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        var failure = new OperationalIssueReport("test.pending-key", "automation", "Pending key", "Impact", "Retry",
            ArrInstance: "a|b", ClientInstance: "c", SubjectId: "subject|%7C");
        var reporter = new Mock<IOperationalIssueReporter>();
        reporter.SetupGet(r => r.Pending).Returns([new(failure, false, observed)]);
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(reporter.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-api-token");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            foreach (var (arr, torrentClient) in new[] { ("a|b", "c"), ("a", "b|c"), ("a%7cb", "c") })
                db.OperationalIssues.Add(new()
                {
                    Code = failure.Code,
                    Category = failure.Category,
                    ArrInstance = arr,
                    ClientInstance = torrentClient,
                    SubjectId = failure.SubjectId,
                    Title = failure.Title,
                    FirstObserved = observed.AddMinutes(-1),
                    LastObserved = observed.AddSeconds(-1)
                });
            await db.SaveChangesAsync();
        }
        var summary = await client.GetFromJsonAsync<JsonElement>("/web/issues/summary");
        summary.GetProperty("available").GetBoolean().Should().BeTrue();
        summary.GetProperty("counts").EnumerateArray().Where(p => p.GetProperty("code").GetString() == failure.Code).Should().HaveCount(3);
        var list = await client.GetFromJsonAsync<JsonElement>("/web/issues?category=automation");
        list.GetProperty("total").GetInt32().Should().Be(2);
        list.GetProperty("pending").GetArrayLength().Should().Be(1);
        list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("arrInstance").GetString()).Should().BeEquivalentTo(["a", "a%7cb"]);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task FilteredDismissalOnlyChangesWarningsMatchingTheVisibleScope(string prefix)
    {
        using var factory = new IssueFactory(); using var client = factory.CreateClientWithApiToken();
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        var warning = new OperationalIssueReport("test.filtered", "automation", "Target only", "Impact", "Retry",
            ClientInstance: "qBit-One", SubjectId: "A", Severity: "warning");
        await reporter.ReportAsync(warning);
        await reporter.ReportAsync(warning with { SubjectId = "B", Title = "Other warning" });
        factory.Clock.Advance();
        var filter = "category=automation&severity=warning&instance=qBit-One&q=Target%20only";
        var group = (await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?{filter}")).GetProperty("items")[0];
        var route = $"{prefix}/issues/{group.GetProperty("id").GetInt64()}/dismissal";
        var request = new { dismissed = true, category = "automation", severity = "warning", instance = "qBit-One", q = "Target only" };
        (await client.PutAsJsonAsync(route, request with { severity = "invalid" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PutAsJsonAsync(route, request with { q = "Other warning" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PutAsJsonAsync(route, request)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var active = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=active&category=automation");
        active.GetProperty("items")[0].GetProperty("affected").GetInt32().Should().Be(1);
        active.GetProperty("items")[0].GetProperty("examples")[0].GetProperty("subjectId").GetString().Should().Be("B");
        var dismissed = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=dismissed&category=automation");
        dismissed.GetProperty("items")[0].GetProperty("affected").GetInt32().Should().Be(1);
        (await client.PutAsJsonAsync(route, request with { dismissed = false })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var restored = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=active&category=automation");
        restored.GetProperty("items")[0].GetProperty("affected").GetInt32().Should().Be(2);
    }

    [Theory]
    [InlineData("/web")]
    [InlineData("/api")]
    public async Task UnicodeInstanceFilterIncludesStoredAliasesAcrossListDetailsHistoryAndDismissal(string prefix)
    {
        using var factory = new IssueFactory(); using var client = factory.CreateClientWithApiToken();
        const string canonical = "qBit-É", alias = "qBit-é", unrelated = "qBit-è";
        factory.Services.GetRequiredService<TorrentarrConfig>().TorrentClients[canonical] = new() { Host = "fixture" };
        var now = factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-2);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            foreach (var clientName in new[] { canonical, alias, unrelated })
                db.OperationalIssues.Add(new()
                {
                    Code = "test.unicode-filter",
                    Category = "automation",
                    Severity = "warning",
                    ClientInstance = clientName,
                    SubjectId = "active",
                    Title = "Unicode-filter-scope",
                    FirstObserved = now,
                    LastObserved = now
                });
            db.OperationalIssues.Add(new()
            {
                Code = "test.unicode-filter",
                Category = "automation",
                Severity = "warning",
                ClientInstance = alias,
                SubjectId = "resolved",
                Title = "Unicode-filter-scope",
                FirstObserved = now,
                LastObserved = now,
                ResolvedAt = now
            });
            await db.SaveChangesAsync();
        }
        var filter = $"instance={Uri.EscapeDataString(canonical)}&q=Unicode-filter-scope";
        var active = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=active&{filter}");
        active.GetProperty("total").GetInt32().Should().Be(2);
        var group = active.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("clientInstance").GetString() == alias);
        group.GetProperty("hasResolvedItems").GetBoolean().Should().BeTrue();
        var id = group.GetProperty("id").GetInt64();
        var details = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues/{id}?state=active&{filter}");
        details.GetProperty("items").EnumerateArray().Should().ContainSingle();
        var history = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=resolved&{filter}");
        history.GetProperty("total").GetInt32().Should().Be(1);
        history.GetProperty("items")[0].GetProperty("clientInstance").GetString().Should().Be(alias);
        var request = new { dismissed = true, instance = canonical, q = "Unicode-filter-scope" };
        (await client.PutAsJsonAsync($"{prefix}/issues/{id}/dismissal", request)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var dismissed = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=dismissed&{filter}");
        dismissed.GetProperty("items").EnumerateArray().Should().ContainSingle().Which.GetProperty("clientInstance").GetString().Should().Be(alias);
        active = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=active&{filter}");
        active.GetProperty("items").EnumerateArray().Should().ContainSingle().Which.GetProperty("clientInstance").GetString().Should().Be(canonical);
        var sibling = await client.GetFromJsonAsync<JsonElement>($"{prefix}/issues?state=active&instance={Uri.EscapeDataString(unrelated)}&q=Unicode-filter-scope");
        sibling.GetProperty("total").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task DatabaseOutageReturnsUnavailableAndPendingReports_NotHealthyEmptyHistory()
    {
        using var factory = new IssueFactory(); using var client = factory.CreateClientWithApiToken();
        using (var scope = factory.Services.CreateScope())
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(scope.ServiceProvider.GetRequiredService<Torrentarr.Infrastructure.Database.TorrentarrDbContext>().Database, "DROP TABLE torrentarr_operational_issues");
        await factory.Services.GetRequiredService<IOperationalIssueReporter>().ReportAsync(new("config.migration-action-required",
            "system", "Migrated configuration needs review", "Free-space protection is disabled.", "Configure a readable monitor path.", ClientInstance: "Pending-Only"));
        var early = await client.GetFromJsonAsync<JsonElement>("/web/issues");
        early.GetProperty("pending").GetArrayLength().Should().Be(0);
        factory.Clock.Advance();
        var response = await client.GetFromJsonAsync<JsonElement>("/web/issues");
        response.GetProperty("available").GetBoolean().Should().BeFalse(); response.GetProperty("pending").GetArrayLength().Should().Be(1);
        foreach (var filter in new[] { "severity=warning", "q=other%20issue", "category=automation", "instance=other" })
        {
            var filtered = await client.GetFromJsonAsync<JsonElement>("/web/issues?" + filter);
            filtered.GetProperty("pending").GetArrayLength().Should().Be(0);
        }
        var matching = await client.GetFromJsonAsync<JsonElement>("/web/issues?severity=error&q=needs%20review&category=system");
        matching.GetProperty("pending").GetArrayLength().Should().Be(1);
        var summary = await client.GetFromJsonAsync<JsonElement>("/web/issues/summary");
        summary.GetProperty("activeGroups").ValueKind.Should().Be(JsonValueKind.Null);
        summary.GetProperty("instances").EnumerateArray().Select(i => i.GetString()).Should().Contain("Pending-Only");
    }

    [Fact]
    public async Task IssueDetailsExposeVerifiedArrInstancesForTheSpecificTorrentClient()
    {
        using var factory = new IssueFactory();
        using var client = factory.CreateClientWithApiToken();
        var reporter = factory.Services.GetRequiredService<IOperationalIssueReporter>();
        await reporter.ReportAsync(new("import.stalled-blocklist", "automation", "Stalled queue hold", "", "",
            ArrInstance: "Radarr-One", ClientInstance: "qBit-A", SubjectType: "torrent", SubjectId: "ABC",
            Evidence: new(AffectedArrInstances: ["Radarr-One", "Sonarr-One"])));
        factory.Clock.Advance();
        var page = await client.GetFromJsonAsync<JsonElement>("/web/issues");
        var id = page.GetProperty("items")[0].GetProperty("id").GetInt64();
        var detail = await client.GetFromJsonAsync<JsonElement>($"/web/issues/{id}");
        var item = detail.GetProperty("items")[0];
        item.GetProperty("clientInstance").GetString().Should().Be("qBit-A");
        item.GetProperty("evidence").GetProperty("affectedArrInstances").EnumerateArray()
            .Select(arr => arr.GetString()).Should().Equal("Radarr-One", "Sonarr-One");
    }

    [Fact]
    public async Task ApiIssuesRequireToken()
    {
        using var factory = new IssueFactory(); using var client = factory.CreateClient();
        (await client.GetAsync("/api/issues")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/api/issues/summary")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}

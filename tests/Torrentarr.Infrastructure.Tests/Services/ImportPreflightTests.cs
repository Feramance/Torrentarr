using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Torrentarr.Infrastructure.Endpoints;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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

public sealed class ImportPreflightTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "import-preflight-" + Guid.NewGuid().ToString("N"));
    private readonly HttpListener _listener = LoopbackHttpListener.Start(out _);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;
    private readonly TorrentarrConfig _config = new();
    private readonly Mock<ITorrentClient> _client = new();
    private readonly Mock<ITorrentClientRegistry> _registry = new();
    private readonly Clock _clock = new();
    private readonly TorrentInfo _torrent;
    private readonly TorrentarrDbContext _db;
    private readonly List<TorrentFileRecord> _files = [];
    private readonly ConcurrentQueue<JObject> _posts = new();
    private readonly ConcurrentQueue<string> _reads = new();
    private readonly ConcurrentQueue<string> _previewRequests = new();
    private readonly ConcurrentQueue<string> _queueRequests = new();
    private readonly Dictionary<string, JToken> _resources = new();
    private JArray _preview = [];
    private JArray? _siblingInventoryOverride;
    private bool _missingSiblingCounts;
    private JArray _history = [];
    private Dictionary<int, JArray>? _historyByEvent;
    private JArray _commands = [];
    private bool _queueClear;
    private JArray? _queueRows;
    private string? _rawQueueResponse;
    private int _postStatus = 201;
    private int _previewReads;
    private Action? _afterPost;
    private Action? _afterPreview;
    private Action? _afterHistoryRead;
    private Action? _afterCommandRead;
    private Action? _afterQueueRead;
    private Action? _afterMappingRead;
    private bool _changePreviewOnRefresh;
    private string? _failedGetRoute;
    private string? _failedAdditionalGetRoute;
    private string _apiVersion = "v3";
    private const string Type = "sonarr";

    public ImportPreflightTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Pack"));
        _config.TorrentClients["fixture"] = new()
        {
            Host = "fixture",
            Maintenance = new()
            { PathMappings = [new() { ClientPath = "/downloads", LocalPath = _root }] }
        };
        _config.ArrInstances["Arr"] = new()
        {
            URI = _listener.Prefixes.Single(),
            // Ephemeral ports can be reused while previous Sonarr discovery is cached.
            APIKey = Guid.NewGuid().ToString("N"),
            Type = Type,
            Category = "media",
            Torrent = new() { RescueBlockedImports = true, FileExtensionAllowlist = [], FileNameExclusionRegex = [], FolderExclusionRegex = [] }
        };
        _torrent = new()
        {
            Hash = "download",
            ClientInstanceId = "fixture",
            Category = "media",
            Tags = "",
            Name = "Pack",
            AddedOn = 1,
            CompletionOn = _clock.Now.ToUnixTimeSeconds() - 120,
            Progress = 1,
            AmountLeft = 0,
            State = "uploading",
            ContentPath = "/downloads/Pack",
            SavePath = "/downloads"
        };
        _client.SetupGet(client => client.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => [_torrent]);
        _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>())).ReturnsAsync(() => _files);
        _client.Setup(client => client.GetTorrentAsync("download", It.IsAny<CancellationToken>())).ReturnsAsync(_torrent);
        _registry.Setup(registry => registry.GetClient("fixture")).Returns(_client.Object);
        _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = _client.Object });
        _resources["album/20"] = new JObject
        {
            ["id"] = 20,
            ["artistId"] = 10,
            ["releases"] = new JArray(new JObject { ["id"] = 30, ["monitored"] = true })
        };
        _resources["trackfile?albumId=20"] = new JArray(new JObject { ["id"] = 101, ["artistId"] = 10, ["albumId"] = 20 });
        _resources["series/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        _resources["qualityprofile"] = new JArray(new JObject { ["id"] = 1, ["formatItems"] = new JArray(new JObject { ["format"] = 7, ["score"] = 1000 }) });
        _db = OpenDb();
        _db.Database.EnsureCreated();
        _server = ServeAsync();
    }

    private TorrentarrDbContext OpenDb() => new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(
        new SqliteConnectionStringBuilder { DataSource = Path.Combine(_root, "state.db"), Pooling = false }.ToString()).Options);
    private ArrImportService Service(TorrentarrDbContext? db = null) => new(NullLogger<ArrImportService>.Instance, _config, _registry.Object, db ?? _db, clock: _clock);
    private string PlanKey(TorrentInfo torrent) => ImportReceiptScope.Key(torrent, ArrActivityTracking.ServerKey(_config.ArrInstances["Arr"]), _config.ArrInstances["Arr"].Type, "import-plan");
    private ImportPlanReceipt Receipt() => ImportPlanReceipt.Parse(ImportReceiptScope.Rows(_db, _torrent, "import-plan").Single().Data);
    private void Advance(int seconds = 901) => _clock.Now = _clock.Now.AddSeconds(seconds);
    private JObject AddEpisode(string name, int[] ids, int? incoming, params int?[] existing)
    {
        var path = Path.Combine(_root, "Pack", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "data");
        _files.Add(new() { Name = "Pack/" + name, Index = _files.Count, Size = 4, Progress = 1, Priority = 1 });
        if (_files.Count > 1)
        {
            // Multi-source history needs the Arr's current route and explicit mapping inventory.
            _resources.TryAdd("downloadclient", DownloadClientRoute("Torrent client", "fixture"));
            _resources.TryAdd("remotepathmapping", new JArray());
        }
        for (var i = 0; i < ids.Length; i++)
        {
            var fileId = i < existing.Length ? ids[i] + 100 : 0;
            _resources["episode/" + ids[i]] = new JObject { ["id"] = ids[i], ["seriesId"] = 10, ["episodeFileId"] = fileId, ["hasFile"] = fileId > 0 };
            if (fileId > 0) _resources["episodefile/" + fileId] = new JObject { ["id"] = fileId, ["seriesId"] = 10, ["customFormatScore"] = existing[i] };
        }
        var candidate = new JObject
        {
            ["path"] = "/arr/Pack/" + name,
            ["size"] = 4,
            ["downloadId"] = "download",
            ["series"] = new JObject { ["id"] = 10 },
            ["episodes"] = new JArray(ids.Select(id => new JObject { ["id"] = id })),
            ["quality"] = new JObject { ["quality"] = new JObject { ["id"] = 4 } },
            ["customFormatScore"] = incoming,
            ["languages"] = new JArray(new JObject { ["id"] = 1 }),
            ["rejections"] = new JArray()
        };
        _preview.Add(candidate);
        return candidate;
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task BusyReceiptReadDefersWithoutChangingExistingEvidenceAndReportsSqlite(int code)
    {
        AddEpisode("episode.mkv", [1], 1000);
        var key = PlanKey(_torrent);
        // Unreadable/uncertain saved evidence must never be overwritten by a failed read.
        const string existing = "fixture existing receipt";
        _db.MaintenanceState.Add(new() { Key = key, Data = existing });
        await _db.SaveChangesAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_root, "state.db"), Pooling = false }.ToString())
            .AddInterceptors(new BusyReceiptRead(code)).Options);
        var issues = new Mock<IOperationalIssueReporter>();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, db, issues.Object, clock: _clock);
        var result = await service.TriggerImportAsync(_torrent, "media");
        result.Deferred.Should().BeTrue();
        result.Success.Should().BeFalse();
        _posts.Should().BeEmpty();
        (await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data.Should().Be(existing);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.preflight"
            && r.Title.Contains("Database contention") && r.Evidence!.Failure!.Dependency == "SQLite"
            && r.Evidence.Failure.Cause == "database-busy" && r.Evidence.AutomaticRecheckEligibleAt == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class BusyReceiptRead(int code) : DbCommandInterceptor
    {
        private bool _failed;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!_failed && command.CommandText.Contains("torrentarr_maintenance_state", StringComparison.Ordinal))
            {
                _failed = true;
                throw new SqliteException("fixture SQLite busy", code);
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public void ChangedNativeSourceRemediationIsIndependentOfImportedLibraryFiles()
    {
        var issue = ArrImportService.LibraryBindingIssue("Arr", _torrent, changedPayload: true);
        issue.Impact.Should().Contain("saved native-file fingerprint").And.Contain("recorded import status is retained");
        issue.Remediation.Should().Contain("native torrent").And.Contain("Arr history is checked separately for import status");
        issue.Remediation.Should().NotContain("against the original imported payload");
    }

    [Fact]
    public async Task MalformedLegacyFolderFilterHoldsManualImportEvenWithoutAnInternalFolder()
    {
        AddEpisode("episode.mkv", [1], 1000);
        _config.ArrInstances["Arr"].Torrent.FolderExclusionRegex = ["[invalid"];
        var result = await Service().TriggerImportAsync(_torrent, "media");
        result.Success.Should().BeFalse();
        result.Deferred.Should().BeTrue();
        _posts.Should().BeEmpty();
        Receipt().AwaitingInitialPayloadProof.Should().BeTrue();
    }

    [Fact]
    public async Task ImportHistoryIssueRecoveryAndApiStayScopedToClientAndHash()
    {
        _config.TorrentClients["second"] = new() { Host = "second" };
        var second = new TorrentInfo
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "second",
            Category = "media",
            AddedOn = _torrent.AddedOn,
            ContentPath = "/second/Pack",
            SavePath = "/second"
        };
        var sibling = new Mock<ITorrentClient>();
        sibling.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(second);
        _registry.Setup(r => r.GetClient("second")).Returns(sibling.Object);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_config).AddSingleton(_db).AddSingleton<TimeProvider>(new Clock { Now = DateTimeOffset.UtcNow.AddMinutes(2) });
        builder.Services.AddSingleton<IOperationalIssueReporter>(sp => new OperationalIssueReporter(sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, _config));
        await using var app = builder.Build();
        app.MapOperationalIssueEndpoints("/web");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var reporter = app.Services.GetRequiredService<IOperationalIssueReporter>();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        async Task AssertActiveAsync(params string[] clients)
        {
            var active = await _db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null).ToListAsync();
            active.Select(i => i.ClientInstance).Should().BeEquivalentTo(clients);
            active.All(i => i.Code == "import.history" && i.ArrInstance == "Arr" && i.SubjectId == "DOWNLOAD").Should().BeTrue();
            var summary = await http.GetFromJsonAsync<JsonElement>("/web/issues/summary");
            summary.GetProperty("available").GetBoolean().Should().BeTrue();
            summary.GetProperty("activeGroups").GetInt32().Should().Be(clients.Length);
            var counts = summary.GetProperty("counts").EnumerateArray().ToArray();
            counts.Select(g => g.GetProperty("clientInstance").GetString()).Should().BeEquivalentTo(clients);
            counts.All(g => g.GetProperty("affected").GetInt32() == 1).Should().BeTrue();
            foreach (var client in new[] { "fixture", "second", "Arr" })
            {
                var expected = clients.Where(id => id == client || client == "Arr").ToArray();
                var rows = await http.GetFromJsonAsync<JsonElement>("/web/issues?state=active&instance=" + client);
                rows.GetProperty("available").GetBoolean().Should().BeTrue();
                rows.GetProperty("total").GetInt32().Should().Be(expected.Length);
                var groups = rows.GetProperty("items").EnumerateArray().ToArray();
                groups.Select(g => g.GetProperty("clientInstance").GetString()).Should().BeEquivalentTo(expected);
                groups.All(g => g.GetProperty("affected").GetInt32() == 1).Should().BeTrue();
            }
        }
        _failedGetRoute = "history/since";
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        await AssertActiveAsync("fixture");
        _failedGetRoute = null;
        (await service.IsImportedAsync(second, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        await AssertActiveAsync("fixture");
        _failedGetRoute = "history/since";
        (await service.IsImportedAsync(second, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        await AssertActiveAsync("fixture", "second");
        _failedGetRoute = null;
        (await service.IsImportedAsync(second, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        await AssertActiveAsync("fixture");
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        await AssertActiveAsync();
    }

    [Theory]
    [InlineData("unique", true)]
    [InlineData("duplicate", false)]
    [InlineData("unreachable", false)]
    [InlineData("newer", false)]
    [InlineData("different-incarnation", false)]
    public async Task LegacyUnscopedImportIssueOnlyClearsAfterUniqueCurrentEvidence(string scenario, bool resolves)
    {
        if (scenario is "duplicate" or "unreachable")
        {
            _config.TorrentClients["second"] = new() { Host = "second" };
            if (scenario == "duplicate")
            {
                var sibling = new Mock<ITorrentClient>();
                sibling.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new TorrentInfo { Hash = _torrent.Hash, ClientInstanceId = "second" }]);
                _registry.Setup(r => r.GetClient("second")).Returns(sibling.Object);
            }
        }
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        var legacy = new OperationalIssueReport("import.history", "automation", "Legacy history failure", "", "",
            ArrInstance: "Arr", SubjectType: "torrent", SubjectId: "DOWNLOAD");
        await reporter.ReportAsync(legacy);
        if (scenario == "different-incarnation")
        {
            var added = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _torrent.AddedOn = added;
            await _db.OperationalIssues.ExecuteUpdateAsync(setters => setters.SetProperty(i => i.LastObserved, DateTimeOffset.FromUnixTimeSeconds(added - 1).UtcDateTime));
        }
        if (scenario == "newer") _afterHistoryRead = () => reporter.ReportAsync(legacy).GetAwaiter().GetResult();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        _afterHistoryRead = null;
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.HasValue.Should().Be(resolves);
    }

    [Fact]
    public async Task ImportHistoryIssueDoesNotClearNewerFailureInSameScope()
    {
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        var issue = new OperationalIssueReport("import.history", "automation", "Current history issue", "", "",
            ArrInstance: "Arr", ClientInstance: "fixture", SubjectType: "torrent", SubjectId: "DOWNLOAD");
        await reporter.ReportAsync(issue);
        _afterHistoryRead = () => reporter.ReportAsync(issue).GetAwaiter().GetResult();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        var current = await _db.OperationalIssues.AsNoTracking().SingleAsync();
        current.ResolvedAt.Should().BeNull();
        current.Occurrences.Should().Be(2);
        _afterHistoryRead = null;
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task LegacyIssueInventoryTimeoutDoesNotChangeVerifiedImport()
    {
        AddDownloadClientRoute("Other client", "other");
        var sibling = Mock.Get(_registry.Object.GetClient("other")!);
        var scanned = false;
        sibling.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string? category, string? sort, CancellationToken token) =>
            {
                _ = category; _ = sort;
                scanned = true;
                await Task.Delay(Timeout.Infinite, token);
                return [];
            });
        _queueClear = true;
        AddEpisode("episode.mkv", [1], 1000);
        var imported = ImportEvent(1, "episode.mkv");
        imported["data"]!["droppedPath"] = _torrent.ContentPath + "/episode.mkv";
        _history = [imported];
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        await reporter.ReportAsync(new("import.history", "automation", "Legacy history failure", "", "",
            ArrInstance: "Arr", SubjectType: "torrent", SubjectId: "DOWNLOAD"));
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch, deadline.Token)).Should().BeTrue();
        scanned.Should().BeTrue();
        var remaining = await _db.OperationalIssues.AsNoTracking().SingleAsync();
        remaining.ClientInstance.Should().BeEmpty();
        remaining.ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task ChangedImportPolicyRechecksBlockedPlanWithoutResettingForPresentationChanges()
    {
        AddEpisode("episode.mkv", [1], 1000, 1100);
        var service = Service();
        (await service.TriggerImportAsync(_torrent, "media")).Deferred.Should().BeTrue();
        var firstFingerprint = Receipt().PolicyFingerprint;
        firstFingerprint.Should().NotBeNullOrEmpty();
        var reads = _reads.Count;
        Advance(30);
        _config.Settings.ConsoleLevel = "Debug";
        (await service.TriggerImportAsync(_torrent, "media")).RoutineDeferral.Should().BeTrue();
        _reads.Count.Should().Be(reads);
        _config.ArrInstances["Arr"].Search.ForceMinimumCustomFormat = true;
        await service.TriggerImportAsync(_torrent, "media");
        _reads.Count.Should().BeGreaterThan(reads);
        Receipt().PolicyFingerprint.Should().NotBe(firstFingerprint);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("rejected", true)]
    [InlineData("prefix-category-rejected", true)]
    [InlineData("rejected-replacement", true)]
    [InlineData("stale-submission", true)]
    [InlineData("selected-id", true)]
    [InlineData("multi-message", true)]
    [InlineData("unselected", false)]
    [InlineData("active-command", false)]
    [InlineData("import-history", false)]
    [InlineData("malformed-history", false)]
    [InlineData("hashless-history", false)]
    [InlineData("shared-history-root", false)]
    [InlineData("mapped-history-root", false)]
    [InlineData("changed-arr-mapping-history", false)]
    [InlineData("history-after-command", false)]
    [InlineData("partial", false)]
    [InlineData("pending", false)]
    [InlineData("payload-changed", false)]
    [InlineData("payload-changed-during-history", false)]
    [InlineData("unknown-payload", false)]
    [InlineData("unknown-reason", false)]
    [InlineData("selected-message-unknown-reason", false)]
    [InlineData("recorded-import", false)]
    [InlineData("recent-submission", false)]
    [InlineData("endpoint-changed", false)]
    [InlineData("confirmed-library", false)]
    [InlineData("mixed-queue", false)]
    [InlineData("config-publication", false)]
    public async Task ConfiguredQueueRejectionReconcilesOnlyTerminalImportClaims(string scenario, bool released)
    {
        if (scenario == "prefix-category-rejected")
        {
            _config.TorrentClients["fixture"].MatchSubcategories = true;
            _torrent.Category = "media/child";
        }
        _torrent.EndpointBinding = new string('A', 64);
        var candidate = AddEpisode("episode.mkv", [1], 1000, scenario == "multi-message" ? 900 : 1100);
        const string customRejection = "A custom; exact rejection";
        if (scenario == "multi-message")
        {
            _config.ArrInstances["Arr"].Torrent.RescueBlockedImports = false;
            candidate["rejections"] = JArray.FromObject(new[] { new { reason = customRejection }, new { reason = "Another rejection" } });
        }
        await Service().TriggerImportAsync(_torrent, "media");
        var plan = Receipt();
        plan.State.Should().Be("blocked");
        var arr = _config.ArrInstances["Arr"];
        arr.Torrent.RescueBlockedImports = false;
        arr.ArrErrorCodesToBlocklist = scenario switch
        {
            "unselected" => ["unrelated error"],
            "selected-id" => ["arr-rule:custom-format-upgrade"],
            "multi-message" => [customRejection],
            _ => ["Not a Custom Format upgrade for existing episode file(s)."]
        };
        var rejection = scenario == "multi-message" ? customRejection
            : "Not a Custom Format upgrade for existing episode file(s). New: [Format] (10) do not improve on Existing: [Format] (10)";
        JObject RejectionRow(int id, string message)
        {
            var row = QueueRow(id, "/downloads/Pack", state: "importBlocked");
            row["status"] = "completed";
            row["trackedDownloadStatus"] = "warning";
            row["statusMessages"] = JArray.FromObject(new[] { new { title = "Import", messages = new[] { message } } });
            return row;
        }
        _queueRows = scenario == "mixed-queue" ? [RejectionRow(5, rejection), RejectionRow(6, "Other failure")] : [RejectionRow(5, rejection)];
        var submitted = scenario == "stale-submission" ? plan.CheckedAt - 1800 : scenario == "recent-submission" ? plan.CheckedAt + 1 : (long?)null;
        var libraryRow = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            ImportSubmittedAt = submitted,
            Imported = scenario == "confirmed-library"
        };
        TorrentLibraryIdentity.Bind(libraryRow, _torrent, _config);
        _db.TorrentLibrary.Add(libraryRow);
        await _db.SaveChangesAsync();
        if (scenario == "active-command")
            _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "started", ["body"] = new JObject { ["name"] = "ManualImport", ["downloadId"] = _torrent.Hash } }];
        if (scenario == "import-history") _history = [ImportEvent(1, "episode.mkv")];
        if (scenario == "malformed-history") _history = [new JObject()];
        if (scenario == "hashless-history")
        {
            var history = ImportEvent(1, "episode.mkv");
            history.Remove("downloadId");
            _history = [history];
        }
        if (scenario is "shared-history-root" or "mapped-history-root")
        {
            var history = ImportEvent(1, "episode.mkv");
            history["downloadId"] = "different-download";
            history["data"]!["droppedPath"] = scenario == "shared-history-root" ? _torrent.ContentPath : Path.Combine(_root, "Pack");
            _history = [history];
        }
        if (scenario == "changed-arr-mapping-history")
        {
            AddDownloadClientRoute("Torrent client", "fixture");
            _queueRows![0]!["downloadClient"] = "Torrent client";
            _queueRows[0]!["outputPath"] = "/new/Pack";
            _resources["remotepathmapping"] = new JArray(new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads", ["localPath"] = "/new" });
            var history = ImportEvent(1, "episode.mkv");
            history["downloadId"] = "different-download";
            history["data"]!["droppedPath"] = "/new/Pack/episode.mkv";
            _history = [history];
        }
        if (scenario == "history-after-command")
        {
            var commandReads = 0;
            _afterCommandRead = () => { if (++commandReads == 2) _history = [ImportEvent(1, "episode.mkv")]; };
        }
        if (scenario == "payload-changed") File.WriteAllText(Path.Combine(_root, "Pack", "episode.mkv"), "different");
        if (scenario == "payload-changed-during-history") _afterHistoryRead = () => File.WriteAllText(Path.Combine(_root, "Pack", "episode.mkv"), "different");
        if (scenario == "endpoint-changed") _torrent.EndpointBinding = new string('B', 64);
        if (scenario == "unknown-payload") plan.AwaitingInitialPayloadProof = true;
        if (scenario == "unknown-reason") plan.Files[0].Reason = "Required custom-format scores are unavailable.";
        if (scenario == "selected-message-unknown-reason")
        {
            plan.Files[0].Reason = "Required custom-format scores are unavailable.";
            plan.Files[0].RejectionMessages = [rejection];
        }
        if (scenario == "recorded-import")
        {
            _db.ArrActivityOperations.Add(new()
            {
                Instance = "Arr",
                CommandId = 99,
                Type = "sonarr",
                Kind = "import",
                ClientInstance = _torrent.ClientInstanceId,
                DownloadId = _torrent.Hash,
                SubmittedAt = plan.CheckedAt,
                Outcome = "pending"
            });
            await _db.SaveChangesAsync();
        }
        if (scenario is "pending" or "partial")
        {
            plan.Files[0].State = scenario == "pending" ? "pending" : "confirmed";
            plan.Files[0].SubmittedAt = plan.CheckedAt;
            plan.State = scenario == "pending" ? "pending" : "confirmed";
            if (scenario == "partial")
            {
                plan.Files.Add(new() { State = "blocked", Path = "/downloads/Pack/rejected.mkv" });
                plan.State = "partial";
            }
        }
        MaintenancePersistence.Write(_db, PlanKey(_torrent), plan);

        using var restarted = OpenDb();
        if (scenario == "changed-arr-mapping-history") _reads.Clear();
        if (scenario == "config-publication")
        {
            var path = Path.Combine(_root, "config.toml");
            var published = Path.Combine(_root, "active-config.json");
            _config.BindPublicationPath(path);
            File.WriteAllText(published, "{\"Revision\":" + _config.Revision + "}");
            _afterHistoryRead = () => File.WriteAllText(published, "{\"Revision\":" + (_config.Revision + 1) + "}");
            using var operation = _config.BeginOperation();
            Func<Task> reconcile = () => Service(restarted).DeferConfiguredQueueRejectionAsync(arr, 5, _torrent, "media", CancellationToken.None);
            await reconcile.Should().ThrowAsync<ConfigurationBusyException>();
        }
        else
            (await Service(restarted).DeferConfiguredQueueRejectionAsync(arr, 5, _torrent, "media", CancellationToken.None)).Should().Be(released);
        Receipt().QueueRejectionReconciled.Should().Be(released);
        if (scenario == "changed-arr-mapping-history") _reads.Should().Contain("history/since");
        if (released)
        {
            ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.RejectedByAllowlist).Should().BeTrue();
            ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.SeedingLimit).Should().BeTrue();
            ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.RejectedByAllowlist, configuredQueueRejection: true).Should().BeFalse();
            (await Service(restarted).DeferConfiguredQueueRejectionAsync(arr, 5, _torrent, "media", CancellationToken.None)).Should().BeTrue();
            if (scenario == "rejected")
            {
                arr.ReSearch = false;
                _config.TorrentClients["fixture"].Maintenance.RecycleBin.Enabled = true;
                var deletion = new Mock<ISafeDeletionService>();
                deletion.Setup(service => service.RemoveConfiguredQueueRejectionAsync(_torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(),
                    It.IsAny<CancellationToken>())).Returns(async (TorrentInfo _, Func<CancellationToken, Task<bool>> verify, CancellationToken token) =>
                    {
                        _history = [ImportEvent(1, "episode.mkv")];
                        (await verify(token)).Should().BeFalse();
                        _history = [];
                        _afterHistoryRead = () =>
                        {
                            using var observer = OpenDb();
                            observer.ArrActivityOperations.Add(new()
                            {
                                Instance = "Arr",
                                CommandId = 999,
                                Type = "sonarr",
                                Kind = "import",
                                ClientInstance = _torrent.ClientInstanceId,
                                DownloadId = _torrent.Hash,
                                SubmittedAt = _torrent.AddedOn + 1,
                                Outcome = "pending"
                            });
                            observer.SaveChanges();
                            _afterHistoryRead = null;
                        };
                        (await verify(token)).Should().BeFalse();
                        return new SafeDeletionResult(false, true, 0, "Import evidence changed", Deferred: true);
                    });
                await Service(restarted).HandleConfiguredQueueRejectionAsync(arr, 5, _torrent, deletion.Object, CancellationToken.None);
                deletion.Verify(service => service.RemoveConfiguredQueueRejectionAsync(_torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(),
                    It.IsAny<CancellationToken>()), Times.Once());
                await restarted.ArrActivityOperations.Where(row => row.CommandId == 999).ExecuteDeleteAsync();
                restarted.ChangeTracker.Clear();
            }
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, CancellationToken.None,
                configuredQueueRejection: true)).Should().BeTrue();
            _torrent.Category = "failed";
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, CancellationToken.None,
                configuredQueueRejection: true, originalCategory: "media")).Should().BeTrue();
            File.WriteAllText(Path.Combine(_root, "Pack", "episode.mkv"), "changed after reconciliation");
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, CancellationToken.None,
                configuredQueueRejection: true, originalCategory: "media")).Should().BeFalse();
            _torrent.Category = scenario == "prefix-category-rejected" ? "media/child" : "media";
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, CancellationToken.None,
                configuredQueueRejection: true)).Should().BeFalse();
        }
        _db.TorrentLibrary.AsNoTracking().Single().ImportSubmittedAt.Should().Be(released ? null : submitted);
        _posts.Should().BeEmpty();
        if (released)
            (await Service(restarted).DeferConfiguredQueueRejectionAsync(arr, 5, _torrent, "media", CancellationToken.None)).Should().BeFalse();
        if (scenario == "rejected-replacement")
        {
            var size = new FileInfo(Path.Combine(_root, "Pack", "episode.mkv")).Length;
            _files[0].Size = size;
            candidate["size"] = size;
            candidate["path"] = "/downloads/Pack/episode.mkv";
            Advance();
            await Service(restarted).TriggerImportAsync(_torrent, "media");
            var replacement = Receipt();
            replacement.QueueRejectionReconciled.Should().BeFalse();
            replacement.Files.Single().HistoryNotBefore.Should().BeGreaterThan(0);
            replacement.Files.Single().HistoryFenceFromRejectedPayload.Should().BeTrue();
            replacement.IsUndispatchedBlockedPlan().Should().BeTrue();
            replacement.Files.Single().Reason.Should().Be("Incoming custom-format score is lower than an existing item.");
            (await Service(restarted).DeferConfiguredQueueRejectionAsync(arr, 5, _torrent, "media", CancellationToken.None)).Should().BeTrue();
            Receipt().QueueRejectionReconciled.Should().BeTrue();
        }
    }

    [Fact]
    public async Task StalePreflightCannotRecreateAConcurrentReconciledImportPlan()
    {
        AddEpisode("episode.mkv", [1], 1000, 1100);
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().State.Should().Be("blocked");
        _resources["episodefile/101"]!["customFormatScore"] = 900;
        Advance();
        _afterPreview = () =>
        {
            using var observer = OpenDb();
            observer.MaintenanceState.Where(row => row.Key == PlanKey(_torrent)).ExecuteDelete();
            _afterPreview = null;
        };
        (await Service().TriggerImportAsync(_torrent, "media")).Deferred.Should().BeTrue();
        _posts.Should().BeEmpty();
        _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PreflightDefersOnlyWhenFreshWholeDownloadIsRejectedAndRescueIsOff(bool mixed, bool rescue)
    {
        AddEpisode("episode.mkv", [1], 1000);
        var arr = _config.ArrInstances["Arr"];
        arr.Torrent.RescueBlockedImports = rescue;
        arr.ArrErrorCodesToBlocklist = ["Not a Custom Format upgrade for existing episode file(s)."];
        JObject Row(int id, string message)
        {
            var row = QueueRow(id, "/downloads/Pack", state: "importPending");
            row["status"] = "completed";
            row["trackedDownloadStatus"] = "warning";
            row["statusMessages"] = JArray.FromObject(new[] { new { title = "Import", messages = new[] { message } } });
            return row;
        }
        const string rejection = "Not a Custom Format upgrade for existing episode file(s). New: [Format] (10) do not improve on Existing: [Format] (10)";
        _queueRows = mixed ? [Row(1, rejection), Row(2, "could import")] : [Row(1, rejection)];
        _failedGetRoute = "manualimport";
        var reporter = new Mock<IOperationalIssueReporter>();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object,
            _db, clock: _clock, issues: reporter.Object);
        var result = await service.TriggerImportAsync(_torrent, "media");
        var deferred = !mixed && !rescue;
        _reads.Any(path => path.StartsWith("manualimport", StringComparison.Ordinal)).Should().Be(!deferred);
        if (deferred) result.RoutineDeferral.Should().BeTrue();
        reporter.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(issue => issue.Code == "import.preflight" && issue.ClientInstance == "fixture"),
            It.IsAny<DateTime>(), "Superseded by current configured Arr rejection policy.", It.IsAny<CancellationToken>()),
            deferred ? Times.Once() : Times.Never());
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyConfirmedPlanRequiresExactNativeMappedPayloadBeforeRecovery(bool exact)
    {
        if (OperatingSystem.IsWindows()) return;
        _torrent.EndpointBinding = new string('B', 64);
        var mapped = Path.Combine(_root, @"A\B");
        var alias = Path.Combine(_root, "A", "B");
        _config.TorrentClients["fixture"].Maintenance.PathMappings[0].LocalPath = mapped;
        AddEpisode("Episode.mkv", [1], 1000);
        Directory.CreateDirectory(Path.Combine(mapped, "Pack"));
        Directory.CreateDirectory(Path.Combine(alias, "Pack"));
        File.WriteAllText(Path.Combine(mapped, "Pack", "Episode.mkv"), "data");
        File.WriteAllText(Path.Combine(alias, "Pack", "Episode.mkv"), "fake");
        var nativePath = Path.Combine(mapped, "Pack", "Episode.mkv");
        _preview[0]!["path"] = nativePath;
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _queueClear = true;
        var imported = ImportEvent(1, "Episode.mkv");
        imported["data"]!["droppedPath"] = nativePath;
        _history = [imported];
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var receipt = Receipt();
        receipt.NativePathKeys = false;
        var file = receipt.Files.Single();
        file.NativeOwnedPath = null;
        if (!exact)
        {
            file.Path = Path.Combine(alias, "Pack", "Episode.mkv");
            imported["data"]!["droppedPath"] = file.Path;
        }
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        Advance();

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(exact);
        Receipt().NativePathKeys.Should().Be(exact);
        if (!exact)
        {
            (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
                registry: _registry.Object)).Should().BeFalse();
        }
        _posts.Should().ContainSingle("an old ambiguous claim cannot be replayed");
    }

    [Theory]
    [InlineData(false, "history", true)]
    [InlineData(false, "malformed-unrelated-history", true)]
    [InlineData(false, "rescue", true)]
    [InlineData(true, "history", true)]
    [InlineData(true, "rescue", true)]
    [InlineData(false, "missing-history", false)]
    [InlineData(true, "changed-payload", false)]
    [InlineData(true, "changed-file-spelling", false)]
    [InlineData(true, "mapped-history", true)]
    [InlineData(true, "mapped-case-mismatch", false)]
    [InlineData(true, "flagged-unbound-mapped", true)]
    [InlineData(true, "flagged-unbound-case-mismatch", false)]
    [InlineData(true, "flagged-bound-mapped", true)]
    [InlineData(true, "flagged-bound-case-mismatch", false)]
    [InlineData(false, "queue-present", false)]
    [InlineData(false, "concurrent-receipt", false)]
    [InlineData(false, "client-replaced", false)]
    public async Task LegacyBoundConfirmedPlanMigratesOnlyAfterFreshExactEvidence(bool windows, string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('B', 64);
        if (windows)
        {
            _torrent.SavePath = @"C:\downloads";
            _torrent.ContentPath = @"C:\downloads\Pack";
            _config.TorrentClients["fixture"].Maintenance.PathMappings[0].ClientPath = _torrent.SavePath;
        }
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        // Both preview and historical import identify the exact mapped file.
        _preview[0]!["path"] = Path.Combine(_root, "Pack", "first.mkv");
        _preview[1]!["path"] = Path.Combine(_root, "Pack", "second.mkv");
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _queueClear = true;
        _history = [ImportEvent(1, "first.mkv"), ImportEvent(2, "second.mkv")];
        _history[0]["data"]!["droppedPath"] = _preview[0]!["path"]!.Value<string>();
        _history[1]["data"]!["droppedPath"] = _preview[1]!["path"]!.Value<string>();
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var receipt = Receipt();
        var flagged = scenario.StartsWith("flagged-", StringComparison.Ordinal);
        var unbound = scenario.StartsWith("flagged-unbound", StringComparison.Ordinal);
        receipt.NativePathKeys = flagged;
        if (unbound) receipt.ClientEndpointBinding = null;
        foreach (var file in receipt.Files) file.NativeOwnedPath = null;
        if (scenario is "mapped-history" or "mapped-case-mismatch" or "flagged-unbound-mapped" or "flagged-unbound-case-mismatch" or "flagged-bound-mapped" or "flagged-bound-case-mismatch")
        {
            AddDownloadClientRoute("Torrent client", "fixture");
            _resources["remotepathmapping"] = new JArray(new JObject
            {
                ["host"] = "fixture",
                ["remotePath"] = @"C:\downloads",
                ["localPath"] = "/arr/mapped"
            });
            receipt.Files[0].Path = "/arr/mapped/Pack/" + (scenario is "mapped-history" or "flagged-unbound-mapped" or "flagged-bound-mapped" ? "first.mkv" : "FIRST.MKV");
            _history[0]["data"]!["droppedPath"] = receipt.Files[0].Path;
        }
        receipt.LegacyPathRisk(_torrent).Should().BeFalse();
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        if (scenario == "malformed-unrelated-history")
        {
            var malformedData = ImportEvent(3, "other.mkv");
            malformedData["downloadId"] = "unrelated";
            malformedData["data"] = new JValue("not an object");
            var malformedPath = ImportEvent(4, "other.mkv");
            malformedPath["data"]!["droppedPath"] = new JObject { ["invalid"] = true };
            _history.Add(malformedData);
            _history.Add(malformedPath);
        }
        if (scenario == "missing-history") _history.RemoveAt(1);
        if (scenario == "changed-payload") File.WriteAllText(Path.Combine(_root, "Pack", "second.mkv"), "changed");
        if (scenario == "changed-file-spelling")
        {
            // A Windows client key is case-folded, but Arr history can name a different POSIX path.
            if (OperatingSystem.IsWindows()) return;
            var intermediate = Path.Combine(_root, "Pack", "temporary-rename.mkv");
            File.Move(Path.Combine(_root, "Pack", "second.mkv"), intermediate);
            File.Move(intermediate, Path.Combine(_root, "Pack", "SECOND.MKV"));
            _files[1].Name = "Pack/SECOND.MKV";
        }
        if (scenario == "queue-present") _queueClear = false;
        if (scenario == "client-replaced") _afterCommandRead = () => _registry.Setup(registry => registry.GetClient("fixture")).Returns((ITorrentClient?)null);
        if (scenario == "concurrent-receipt") _afterHistoryRead = () =>
        {
            using var observer = OpenDb();
            receipt.CheckedAt++;
            MaintenancePersistence.Write(observer, PlanKey(_torrent), receipt);
            _afterHistoryRead = null;
        };
        using var restarted = OpenDb();
        var result = scenario == "rescue"
            ? await Service(restarted).TryRescueImportAsync(_torrent, "media") == ImportRescueOutcome.Confirmed
            : await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch);
        result.Should().Be(expected);
        var saved = Receipt();
        saved.NativePathKeys.Should().Be(flagged || expected);
        saved.ClientEndpointBinding.Should().Be(unbound && !expected ? null : _torrent.EndpointBinding);
        saved.Files.All(file => file.NativeOwnedPath != null).Should().Be(expected);
        if (scenario is "mapped-history" or "flagged-unbound-mapped" or "flagged-bound-mapped") saved.Files[0].MappedHistorySource!.DroppedPath.Should().Be(receipt.Files[0].Path);
        if (flagged && !expected)
        {
            (await Service(restarted).TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent, default,
                registry: _registry.Object)).Should().BeFalse();
        }
        saved.State.Should().Be("confirmed");
        saved.CheckedAt.Should().Be(receipt.CheckedAt);
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData("history", true)]
    [InlineData("rescue", true)]
    [InlineData("missing-file", false)]
    [InlineData("missing-source", false)]
    [InlineData("wrong-file", false)]
    [InlineData("wrong-endpoint", false)]
    [InlineData("wrong-endpoint-older", false)]
    [InlineData("future-receipt", false)]
    public async Task LegacyConfirmedPlanBindsOnlyToCurrentVerifiedFileHistory(string scenario, bool expected)
    {
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _resources["remotepathmapping"] = new JArray(new JObject
        { ["host"] = "fixture", ["remotePath"] = "/downloads", ["localPath"] = "/arr" });
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _queueClear = true;
        _history = [ImportEvent(1, "first.mkv"), ImportEvent(2, "second.mkv")];
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var receipt = Receipt();
        receipt.ClientEndpointBinding = scenario switch
        {
            "wrong-endpoint" or "wrong-endpoint-older" => new string('A', 64),
            "future-receipt" => new string('B', 64),
            _ => null
        };
        if (scenario == "future-receipt") receipt.AddedOn++;
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        _torrent.EndpointBinding = new string('B', 64);
        if (scenario == "wrong-endpoint-older") _torrent.AddedOn++;
        if (scenario == "missing-file") _history.RemoveAt(1);
        if (scenario == "missing-source") _history[1]["data"]!["droppedPath"] = JValue.CreateNull();
        if (scenario == "wrong-file") _history[1]["data"]!["droppedPath"] = "/downloads/Pack/replacement.mkv";

        using var restarted = OpenDb();
        var result = scenario == "rescue"
            ? await Service(restarted).TryRescueImportAsync(_torrent, "media") == ImportRescueOutcome.Confirmed
            : await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch);
        result.Should().Be(expected);
        Receipt().ClientEndpointBinding.Should().Be(expected ? _torrent.EndpointBinding : receipt.ClientEndpointBinding);
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, false, "none", true)]
    [InlineData(true, false, "none", false)]
    [InlineData(true, true, "none", false)]
    [InlineData(true, false, "blocked", false)]
    [InlineData(true, true, "blocked", false)]
    [InlineData(true, false, "unbound", false)]
    [InlineData(true, true, "unbound", false)]
    [InlineData(true, false, "confirmed", true)]
    [InlineData(false, false, "old-pending", false)]
    [InlineData(false, true, "old-pending", false)]
    [InlineData(false, false, "old-rescue-pending", false)]
    [InlineData(false, false, "old-confirmed-overlap", false)]
    [InlineData(false, false, "old-confirmed-before", false)]
    [InlineData(false, false, "old-unsent", true)]
    [InlineData(false, false, "old-rescue-confirmed", false)]
    [InlineData(false, false, "retired-client", false)]
    [InlineData(false, true, "retired-client", false)]
    [InlineData(false, false, "retired-client-rescue", false)]
    public async Task FormerArrReceiptScopeCannotReattributeNativeHistory(bool replaceNative, bool lateReceipt, string currentPlan, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        _queueClear = true;
        _history = [ImportEvent(1, "episode.mkv")];
        _history[0]["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var prior = Receipt();
        var currentKey = PlanKey(_torrent);
        var current = ImportPlanReceipt.Parse(MaintenancePersistence.ReadRaw(_db, currentKey)!);
        // Model the same Arr database behind a replacement URI: its old scope and
        // current history are both observable, but history contains no client endpoint.
        prior.Server = new string('C', 64);
        var retiredClient = currentPlan.StartsWith("retired-client", StringComparison.Ordinal);
        var oldRescue = currentPlan.StartsWith("old-rescue-", StringComparison.Ordinal) || currentPlan == "retired-client-rescue";
        if (retiredClient) prior.Client = "retired";
        var oldIdentity = new TorrentInfo { ClientInstanceId = prior.Client, Hash = prior.Hash };
        var oldKey = ImportReceiptScope.Key(oldIdentity, prior.Server, oldRescue ? "radarr" : prior.Type,
            oldRescue ? "import-rescue" : "import-plan");
        _db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={currentKey}");
        if (replaceNative) _torrent.EndpointBinding = new string('B', 64);
        if (replaceNative || currentPlan.StartsWith("old-", StringComparison.Ordinal)) _torrent.AddedOn++;
        if (currentPlan == "old-confirmed-before") prior.CheckedAt = prior.AddedOn;
        if (currentPlan == "old-pending")
        {
            prior.State = "pending";
            prior.Files.Single().State = "pending";
            prior.Files.Single().ExternalHistoryConfirmed = false;
            prior.Files.Single().CommandId = 99;
        }
        if (currentPlan == "old-unsent")
        {
            prior.State = "blocked";
            prior.Files.Single().State = "blocked";
            prior.Files.Single().SubmittedAt = 0;
            prior.Files.Single().ExternalHistoryConfirmed = false;
        }
        if (currentPlan != "none" && !currentPlan.StartsWith("old-", StringComparison.Ordinal) && !retiredClient)
        {
            current.AddedOn = _torrent.AddedOn;
            current.ClientEndpointBinding = _torrent.EndpointBinding;
            if (currentPlan == "blocked")
            {
                current.State = "blocked";
                current.Files.Single().State = "blocked";
                current.Files.Single().ExternalHistoryConfirmed = false;
            }
            if (currentPlan == "unbound")
            {
                current.ClientEndpointBinding = null;
                current.NativePathKeys = false;
                current.Files.Single().NativeOwnedPath = null;
            }
            MaintenancePersistence.Write(_db, currentKey, current);
        }
        var before = MaintenancePersistence.ReadRaw(_db, currentKey);
        void PublishPrior()
        {
            using var observer = OpenDb();
            if (oldRescue)
                MaintenancePersistence.Write(observer, oldKey, new ImportRescueReceipt
                {
                    Server = prior.Server,
                    ClientEndpointBinding = prior.ClientEndpointBinding,
                    AddedOn = prior.AddedOn,
                    OwnerCategory = "MEDIA",
                    Instance = "Former",
                    MovieId = 10,
                    Path = prior.Files.Single().Path,
                    ContentPath = prior.ContentPath,
                    SavePath = prior.SavePath,
                    SubmittedAt = prior.Files.Single().SubmittedAt,
                    Stage = currentPlan == "old-rescue-pending" ? "pending" : "confirmed",
                    NativePathKeys = true
                });
            else MaintenancePersistence.Write(observer, oldKey, prior);
        }
        if (lateReceipt) _afterHistoryRead = () => { PublishPrior(); _afterHistoryRead = null; };
        else PublishPrior();
        using var restarted = OpenDb();
        (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        var after = MaintenancePersistence.ReadRaw(restarted, currentKey);
        if (!expected || currentPlan == "confirmed") after.Should().Be(before);
        else after.Should().NotBeNull();
        MaintenancePersistence.ReadRaw(restarted, oldKey).Should().NotBeNull();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ObsoleteImportBindingPreservesPendingClaimOrRebindsBlockedCooldown(bool pending, bool clientEndpointChanged)
    {
        if (clientEndpointChanged) _torrent.EndpointBinding = new string('B', 64);
        AddEpisode("episode.mkv", [1], 1000, pending ? 900 : 1100);
        var service = Service();
        (await service.TriggerImportAsync(_torrent, "media")).Success.Should().Be(pending);
        var prior = Receipt();
        if (clientEndpointChanged) _torrent.EndpointBinding = new string('C', 64);
        else prior.Server = new string('A', 64);
        MaintenancePersistence.Write(_db, PlanKey(_torrent), prior);
        Advance();
        _failedGetRoute = "manualimport";
        var reporter = new Mock<IOperationalIssueReporter>();
        service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, issues: reporter.Object);
        var first = await service.TriggerImportAsync(_torrent, "media");
        first.Deferred.Should().BeTrue();
        var current = Receipt();
        if (pending)
        {
            current.Server.Should().Be(prior.Server);
            current.State.Should().Be("pending");
            current.ClientEndpointBinding.Should().Be(prior.ClientEndpointBinding);
            _posts.Should().ContainSingle();
            return;
        }
        current.Server.Should().Be(ArrActivityTracking.ServerKey(_config.ArrInstances["Arr"]));
        current.ClientEndpointBinding.Should().Be(_torrent.EndpointBinding);
        current.AwaitingInitialPayloadProof.Should().BeTrue();
        current.State.Should().Be("blocked");
        current.CheckedAt.Should().Be(_clock.Now.ToUnixTimeSeconds());
        reporter.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "import.preflight"
            && i.Evidence != null && i.Evidence.AutomaticRecheckEligibleAt == DateTimeOffset.FromUnixTimeSeconds(current.CheckedAt).AddMinutes(15)), It.IsAny<CancellationToken>()), Times.Once);
        var reads = _reads.Count;
        Advance(30);
        using var restarted = OpenDb();
        var next = await Service(restarted).TriggerImportAsync(_torrent, "media");
        next.RoutineDeferral.Should().BeTrue();
        _reads.Count.Should().Be(reads);
        _posts.Should().BeEmpty();
        File.Exists(Path.Combine(_root, "Pack", "episode.mkv")).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrokenSingleSonarrEpisodeEvidenceUsesOnlyUniqueSiblingAndHoldsUnverifiedInstalledFile(bool fileUnavailable)
    {
        AddEpisode("episode.mkv", [1], 2306, 2206);
        _failedGetRoute = "episode/1";
        if (fileUnavailable) _failedAdditionalGetRoute = "episodefile/101";
        var issues = new Mock<IOperationalIssueReporter>();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, issues: issues.Object);
        var result = await service.TriggerImportAsync(_torrent, "media");
        result.Success.Should().Be(!fileUnavailable);
        if (!fileUnavailable) { _posts.Should().ContainSingle(); return; }
        _posts.Should().BeEmpty();
        Receipt().Files.Single().Reason.Should().Be(ArrImportService.SonarrInstalledFileUnavailable);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.preflight" && r.ClientInstance == "fixture" && r.Severity == "warning"), It.IsAny<CancellationToken>()), Times.Once);
        File.Exists(Path.Combine(_root, "Pack", "episode.mkv")).Should().BeTrue();
        _failedAdditionalGetRoute = null;
        Advance();
        (await service.TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _posts.Should().ContainSingle();
        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.preflight" && r.ClientInstance == "fixture"),
            It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(2106, 2206, false)]
    [InlineData(2206, 2206, true)]
    [InlineData(2306, 2206, true)]
    public async Task ReplacementUsesPerEpisodeScoreAndAllowsEquality(int incoming, int existing, bool accepted)
    {
        AddEpisode("episode.mkv", [1], incoming, existing)["rejections"] = new JArray(new JObject { ["reason"] = "Not a Custom Format upgrade for existing episode file(s)." });
        var result = await Service().TriggerImportAsync(_torrent, "media");
        result.Success.Should().Be(accepted);
        result.Deferred.Should().Be(!accepted);
        _posts.Count.Should().Be(accepted ? 1 : 0);
        Receipt().Files.Single().IncomingScore.Should().Be(incoming);
        Receipt().Files.Single().ExistingScores.Should().Equal(existing);
        if (accepted)
        {
            _posts.Single()["importMode"]!.Value<string>().Should().Be("Copy");
            _posts.Single()["files"]![0]!["path"]!.Value<string>().Should().Be("/arr/Pack/episode.mkv");
        }
    }

    [Theory]
    [InlineData(null, 1000)]
    [InlineData(1000, null)]
    public async Task UnknownReplacementScoresDoNotDefaultToZero(int? incoming, int? existing)
    {
        AddEpisode("episode.mkv", [1], incoming, existing);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        _posts.Should().BeEmpty();
        Receipt().Files.Single().Reason.Should().Contain("unavailable");
    }

    [Fact]
    public async Task RoutineImportDeferralsKeepCooldownAndRecheckChangedEvidence()
    {
        var service = Service();
        var initial = await service.TriggerImportAsync(_torrent, "media");
        initial.Deferred.Should().BeTrue();
        initial.RoutineDeferral.Should().BeFalse();
        var checkedAt = Receipt().CheckedAt;
        var reads = _reads.Count;
        Advance(899);

        (await service.TriggerImportAsync(_torrent, "media")).RoutineDeferral.Should().BeTrue();
        _reads.Count.Should().Be(reads);
        Receipt().CheckedAt.Should().Be(checkedAt);
        _posts.Should().BeEmpty();

        Advance(1);
        var unchanged = await service.TriggerImportAsync(_torrent, "media");
        unchanged.Deferred.Should().BeTrue();
        unchanged.RoutineDeferral.Should().BeTrue();
        _reads.Count.Should().BeGreaterThan(reads);
        Receipt().CheckedAt.Should().Be(checkedAt + 900);

        AddEpisode("new.mkv", [1], 1000);
        Advance();
        (await service.TriggerImportAsync(_torrent, "media")).Deferred.Should().BeTrue();
        Receipt().Files.Single().HistoryNotBefore.Should().Be(_clock.Now.ToUnixTimeSeconds() + 1);
        _posts.Should().BeEmpty();
        Advance(1);
        var submitted = await service.TriggerImportAsync(_torrent, "media");
        submitted.Success.Should().BeTrue();
        submitted.RoutineDeferral.Should().BeFalse();
        _posts.Should().ContainSingle();

        Advance();
        var pending = await service.TriggerImportAsync(_torrent, "media");
        pending.Deferred.Should().BeTrue();
        pending.RoutineDeferral.Should().BeFalse();
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task MissingMediaImportsWithoutReplacementScores()
    {
        AddEpisode("episode.mkv", [1], null);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
    }

    [Theory]
    [InlineData("v3", "downloadId")]
    [InlineData("v5", "downloadIds")]
    public async Task SonarrPreflightUsesVersionedDownloadParameterForBothPreviews(string version, string parameter)
    {
        _apiVersion = version;
        AddEpisode("episode.mkv", [1], null);

        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();

        _previewRequests.Should().HaveCount(2).And.OnlyContain(path =>
            path == $"/api/{version}/manualimport?{parameter}=download&filterExistingFiles=true&replaceExistingFiles=true");
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData("v3")]
    [InlineData("v5")]
    public async Task EmptySonarrPreviewDoesNotAuthorizeImport(string version)
    {
        if (version == "v5")
        {
            // Simulate an earlier v3 fixture using the same ephemeral endpoint and old shared key.
            var prior = await Torrentarr.Infrastructure.ApiClients.Arr.SonarrApiDiscovery.ResolveAsync(
                _config.ArrInstances["Arr"].URI, "fixture-secret", false);
            prior.ApiVersion.Should().Be("v3");
        }
        _apiVersion = version;
        AddEpisode("episode.mkv", [1], null);
        _preview.Clear();

        var result = await Service().TriggerImportAsync(_torrent, "media");

        result.Success.Should().BeFalse();
        result.Deferred.Should().BeTrue();
        _posts.Should().BeEmpty();
        Receipt().Files.Single().Reason.Should().Contain("exactly one owned file");
    }

    [Fact]
    public async Task BlockedPlanRequiresMatchingFileEvidenceAndDoesNotGateAnotherClient()
    {
        AddEpisode("episode.mkv", [1], 1000, 1100);
        _resources["downloadclient"] = DownloadClientRoute("Torrent client", "fixture");
        _resources["remotepathmapping"] = new JArray(new JObject
        { ["host"] = "fixture", ["remotePath"] = "/downloads", ["localPath"] = "/arr" });
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().State.Should().Be("blocked");

        _queueClear = true;
        _history = [ImportEvent(1, "other.mkv")];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        (await Service().IsImportedAsync(new()
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "other",
            AddedOn = _torrent.AddedOn,
            ContentPath = "/different/client/payload"
        },
            "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        Receipt().State.Should().Be("blocked");

        _history = [ImportEvent(1, "episode.mkv")];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        Receipt().State.Should().Be("confirmed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedUndispatchedPlanCanReconcileMediaRejectionOnlyWithoutImportHistory(bool imported)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000, 1100);
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().IsUndispatchedMediaRejectionPlan().Should().BeTrue();
        _queueClear = true;
        if (imported) _history = [ImportEvent(1, "episode.mkv")];
        var reconciled = await Service().VerifyInactiveForContentRejectionAsync(_torrent, "media");
        reconciled.Should().Be(!imported);
        Receipt().MediaRejectionReconciled.Should().Be(!imported);
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.RejectedByAllowlist, mediaRejection: true).Should().Be(imported);
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.RejectedByAllowlist).Should().BeTrue();
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.StalledDownload).Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalImportHistoryRemainsConfirmedWhenSourceLaterFailsMediaProbe(bool badWasImported)
    {
        AddEpisode("good.mkv", [1], 1000, 900);
        AddEpisode("bad.mkv", [2], 1000, 900);
        _torrent.EndpointBinding = new string('A', 64);
        _torrent.Size = _torrent.TotalSize = 8; _torrent.ReportedDownloadPath = "";
        _resources["remotepathmapping"] = new JArray(new JObject
        { ["host"] = "fixture", ["remotePath"] = "/downloads", ["localPath"] = "/arr" });
        var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string path, CancellationToken _) =>
            path.EndsWith("good.mkv") ? new MediaValidationResult { IsValid = true, IsMediaFile = true }
                : new MediaValidationResult { Failure = FailureDiagnostics.Create("ffprobe", "validate media", "media-rejected") });
        var policy = TorrentContentScan.Policy(_config, _torrent, _config.ArrInstances["Arr"].Torrent, null);
        await TorrentContentScan.InspectAsync(_db, _torrent, _client.Object, media.Object, policy,
            name => Path.Combine(_root, name), _ => (null, null), _ => Task.FromResult(true), default, clock: _clock);
        _queueClear = true;
        _history = badWasImported ? [ImportEvent(1, "good.mkv"), ImportEvent(2, "bad.mkv")] : [ImportEvent(1, "good.mkv")];
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, mediaValidation: media.Object);
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        Receipt().Files.Should().HaveCount(badWasImported ? 2 : 1).And.OnlyContain(file => file.State == "confirmed");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingBlockedPlanChecksExternalHistoryBeforeDroppingRejectedSibling(bool externallyImported)
    {
        AddEpisode("good.mkv", [1], 1000, 900); AddEpisode("bad.mkv", [2], 1000, 900);
        _torrent.EndpointBinding = new string('A', 64); _torrent.Size = _torrent.TotalSize = 8; _torrent.ReportedDownloadPath = "";
        _resources["remotepathmapping"] = new JArray(new JObject
        { ["host"] = "fixture", ["remotePath"] = "/downloads", ["localPath"] = "/arr" });
        var scanned = false; var restored = false;
        var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string path, CancellationToken _) =>
            !scanned ? new MediaValidationResult { Failure = FailureDiagnostics.Create("ffprobe", "validate media", "probe-execution") }
                : path.EndsWith("good.mkv") || restored ? new MediaValidationResult { IsValid = true, IsMediaFile = true }
                : new MediaValidationResult { Failure = FailureDiagnostics.Create("ffprobe", "validate media", "media-rejected") });
        var policy = TorrentContentScan.Policy(_config, _torrent, _config.ArrInstances["Arr"].Torrent, null);
        async Task Scan() => await TorrentContentScan.InspectAsync(_db, _torrent, _client.Object, media.Object, policy,
            name => Path.Combine(_root, name), _ => (null, null), _ => Task.FromResult(true), default, clock: _clock);
        await Scan();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, mediaValidation: media.Object);
        await service.TriggerImportAsync(_torrent, "media"); Receipt().State.Should().Be("blocked");
        if (externallyImported) _history = [ImportEvent(2, "bad.mkv")];
        // A same-size post-import source replacement must not erase the old Arr confirmation.
        var bad = Path.Combine(_root, "Pack", "bad.mkv");
        File.WriteAllText(bad, "fake"); File.SetLastWriteTimeUtc(bad, DateTime.UtcNow.AddMinutes(2));
        scanned = true; Advance(120); await Scan();
        await service.TriggerImportAsync(_torrent, "media");
        ((JArray)_posts.Single()["files"]!).Should().ContainSingle().Which["path"]!.Value<string>().Should().EndWith("good.mkv");
        Receipt().Files.Any(file => file.Path.EndsWith("bad.mkv") && file.State == "confirmed").Should().Be(externallyImported);
        _history = externallyImported ? [ImportEvent(1, "good.mkv"), ImportEvent(2, "bad.mkv")] : [ImportEvent(1, "good.mkv")];
        _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "completed" }];
        Advance(61); await service.TryRescueImportAsync(_torrent, "media");
        if (externallyImported)
        {
            restored = true; File.WriteAllText(bad, "data"); File.SetLastWriteTimeUtc(bad, DateTime.UtcNow.AddMinutes(4));
            Advance(); await Scan(); await service.TriggerImportAsync(_torrent, "media");
            _posts.Should().ContainSingle("historically imported siblings must not be replayed after repairs");
        }
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("pending")]
    public async Task VerifiedMediaGateSubmitsOnlyValidSiblingAndNeverInvalidOrUnverifiedFile(string sibling)
    {
        AddEpisode("good.mkv", [1], 1000, 900);
        AddEpisode("bad.mkv", [2], 1000, 900);
        _torrent.EndpointBinding = new string('A', 64);
        _torrent.Size = _torrent.TotalSize = 8; _torrent.ReportedDownloadPath = "";
        var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string path, CancellationToken _) =>
            path.EndsWith("good.mkv") ? new MediaValidationResult { IsValid = true, IsMediaFile = true }
                : new MediaValidationResult { Failure = FailureDiagnostics.Create("ffprobe", "validate media", sibling == "invalid" ? "media-rejected" : "probe-execution") });
        var policy = TorrentContentScan.Policy(_config, _torrent, _config.ArrInstances["Arr"].Torrent, null);
        await TorrentContentScan.InspectAsync(_db, _torrent, _client.Object, media.Object, policy,
            name => Path.Combine(_root, name), _ => (null, null), _ => Task.FromResult(true), default, clock: _clock);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, mediaValidation: media.Object);
        await service.TriggerImportAsync(_torrent, "media");
        var submitted = (JArray)_posts.Single()["files"]!;
        submitted.Should().ContainSingle().Which["path"]!.Value<string>().Should().EndWith("good.mkv");
        Receipt().Files.Any(file => file.Path.EndsWith("bad.mkv") && file.State == "pending").Should().BeFalse();
        _history = [ImportEvent(1, "good.mkv")];
        _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "completed" }];
        Advance(61);
        await service.TryRescueImportAsync(_torrent, "media");
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(sibling == "invalid");
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task LaterDefinitiveInvalidSiblingRetiresUndispatchedHistoryFenceWithoutReplayingValidImport()
    {
        AddEpisode("good.mkv", [1], 1000, 900); AddEpisode("bad.mkv", [2], 1000, 900);
        _torrent.EndpointBinding = new string('A', 64); _torrent.Size = _torrent.TotalSize = 8; _torrent.ReportedDownloadPath = "";
        var invalid = false;
        var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string path, CancellationToken _) =>
            path.EndsWith("good.mkv") ? new MediaValidationResult { IsValid = true, IsMediaFile = true }
                : new MediaValidationResult { Failure = FailureDiagnostics.Create("ffprobe", "validate media", invalid ? "media-rejected" : "probe-execution") });
        var policy = TorrentContentScan.Policy(_config, _torrent, _config.ArrInstances["Arr"].Torrent, null);
        async Task Scan() => await TorrentContentScan.InspectAsync(_db, _torrent, _client.Object, media.Object, policy,
            name => Path.Combine(_root, name), _ => (null, null), _ => Task.FromResult(true), default, clock: _clock);
        await Scan();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, mediaValidation: media.Object);
        await service.TriggerImportAsync(_torrent, "media");
        _history = [ImportEvent(1, "good.mkv")]; _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "completed" }];
        Advance(61); await service.TryRescueImportAsync(_torrent, "media");
        var receipt = Receipt(); receipt.State.Should().Be("partial");
        var blocked = receipt.Files.Single(file => file.Path.EndsWith("bad.mkv")); blocked.State.Should().Be("blocked");
        blocked.HistoryNotBefore = _clock.Now.ToUnixTimeSeconds(); MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        invalid = true; Advance(120); await Scan();
        await service.TriggerImportAsync(_torrent, "media");
        _posts.Should().ContainSingle();
        Receipt().Files.Should().ContainSingle().Which.State.Should().Be("confirmed");
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MediaGateDoesNotDispatchWhenEvidenceIsMissingOrFileChanged(bool scanned)
    {
        AddEpisode("good.mkv", [1], 1000, 900);
        AddEpisode("other.mkv", [2], 1000, 900);
        _torrent.EndpointBinding = new string('A', 64);
        _torrent.Size = _torrent.TotalSize = 8; _torrent.ReportedDownloadPath = "";
        var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new MediaValidationResult { IsValid = true, IsMediaFile = true });
        if (scanned)
        {
            var policy = TorrentContentScan.Policy(_config, _torrent, _config.ArrInstances["Arr"].Torrent, null);
            (await TorrentContentScan.InspectAsync(_db, _torrent, _client.Object, media.Object, policy,
                name => Path.Combine(_root, name), _ => (null, null), _ => Task.FromResult(true), default)).Should().NotBeNull();
            var path = Path.Combine(_root, "Pack", "good.mkv");
            _afterPreview = () =>
            {
                foreach (var target in new[] { path, Path.Combine(_root, "Pack", "other.mkv") })
                { File.WriteAllText(target, "diff"); File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(2)); }
                _afterPreview = null;
            };
        }
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, mediaValidation: media.Object);
        (await service.TriggerImportAsync(_torrent, "media")).Deferred.Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task PartialPackSubmitsOnlyEligibleFilesAndNeverConfirmsWholeTorrent()
    {
        AddEpisode("good.mkv", [1], 1000, 900);
        AddEpisode("bad.mkv", [2], 1000, 1100);
        await Service().TriggerImportAsync(_torrent, "media");
        (_posts.Single()["files"] as JArray).Should().ContainSingle();
        _history = [ImportEvent(1, "good.mkv")];
        _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "completed" }];
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.NotApplicable);
        Receipt().State.Should().Be("partial");
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.RejectedByCustomFormat).Should().BeTrue();
        Advance();
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().ContainSingle();
        Receipt().State.Should().Be("partial");
    }

    [Fact]
    public async Task VerifiedHistoricalImportRemainsYesWhileItsNativeSourceSettlementIsHeld()
    {
        AddEpisode("good.mkv", [1], 1000, 900);
        AddEpisode("not-selected-for-import.mkv", [2], 1000, 1100);
        var arr = _config.ArrInstances["Arr"];
        arr.ImportMode = "Move";
        arr.Torrent.RescueBlockedImports = false;
        _torrent.ReportedDownloadPath = "";
        using var registered = new RegisteredTorrentClient(new PayloadCheckEndpoint(_torrent, () => _files));
        _torrent.EndpointBinding = registered.EndpointBinding;
        _registry.Setup(registry => registry.GetClient("fixture")).Returns(registered);
        _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = registered });
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(service => service.HnrAllowsDeleteAsync(_torrent, "import source preservation", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, seedingService: seeding.Object);
        (await service.TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _posts.Single()["importMode"]!.Value<string>().Should().Be("Move");
        var receipt = Receipt();
        var file = receipt.Files.Single(file => file.State == "pending");
        SharedStorageGuard.HasActiveImportSource(_db, file.SubmissionId).Should().BeTrue();
        // Simulate the durable publication boundary after exact positive Arr history, before
        // independent source settlement has been confirmed/retired.
        // The rejected sibling is now deselected; only the one actual submitted source
        // belongs to this historical confirmation and its still-active source reservation.
        _files[1].Priority = 0;
        receipt.Files = [file];
        receipt.State = "confirmed"; file.State = "confirmed";
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        var status = await service.ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue(); status.SourceHeld.Should().BeTrue();
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.ConfirmedSourceHeld);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, registered, _config, _torrent, default,
            registry: _registry.Object)).Should().BeFalse();
        SharedStorageGuard.HasActiveImportSource(_db, file.SubmissionId).Should().BeTrue();
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task PartialMoveWaitsForItsExactTerminalCommandAndDoesNotSettleAnotherSubmission()
    {
        AddEpisode("good.mkv", [1], 1000, 900);
        AddEpisode("bad.mkv", [2], 1000, 1100);
        var arr = _config.ArrInstances["Arr"];
        arr.ImportMode = "Move";
        arr.Torrent.RescueBlockedImports = false;
        _torrent.ReportedDownloadPath = "";
        using var registered = new RegisteredTorrentClient(new PayloadCheckEndpoint(_torrent, () => _files));
        _torrent.EndpointBinding = registered.EndpointBinding;
        _registry.Setup(registry => registry.GetClient("fixture")).Returns(registered);
        _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = registered });
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(service => service.HnrAllowsDeleteAsync(_torrent, "import source preservation", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, seedingService: seeding.Object);
        (await service.TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _posts.Single()["importMode"]!.Value<string>().Should().Be("Move");
        var started = _clock.Now; Advance(2);
        _history = [ImportEvent(1, "good.mkv")];
        var command = new JObject
        {
            ["id"] = 42,
            ["name"] = "ManualImport",
            ["status"] = "started",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(Receipt().Files.Single(file => file.State == "pending").SubmittedAt).ToString("O"),
            ["started"] = started.ToString("O"),
            ["body"] = _posts.Single().DeepClone()
        };
        _commands = [command];
        _queueClear = true; Advance(61);
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        var partial = Receipt();
        partial.State.Should().Be("partial");
        var selected = partial.Files.Single(file => file.State == "confirmed");
        selected.StorageSettlementVersion.Should().Be(0);
        var other = partial.Files.Single(file => file.State != "confirmed");
        other.State = "failed"; other.SubmissionId = Guid.NewGuid().ToString("N"); other.DispatchMode = "move";
        other.SubmittedAt = selected.SubmittedAt; other.CommandId = 99;
        MaintenancePersistence.Write(_db, PlanKey(_torrent), partial);
        // Simulate older overlapping durable claims for this receipt; today's admission
        // prevents this, but neither old submission may release the other's reservation.
        var older = JObject.Parse(SharedStorageGuard.ReadProjectionReceipt(_db, selected.SubmissionId!)!);
        older["Ticket"]!["ActionId"] = other.SubmissionId;
        var olderKey = "monitor:shared-storage-projection:" + other.SubmissionId;
        await _db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({olderKey}, {older.ToString(Newtonsoft.Json.Formatting.None)})");
        // An active, exact command is not settlement; after its completion only its own group may retire.
        command["status"] = "completed"; command["result"] = "successful"; command["ended"] = _clock.Now.ToString("O");
        _commands = [command]; Advance(61);
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        var settled = Receipt();
        settled.Files.Single(file => file.SubmissionId == selected.SubmissionId).StorageSettlementVersion.Should().Be(2);
        settled.Files.Single(file => file.SubmissionId == other.SubmissionId).StorageSettlementVersion.Should().Be(0);
        SharedStorageGuard.HasActiveImportSource(_db, selected.SubmissionId).Should().BeFalse();
        SharedStorageGuard.HasActiveImportSource(_db, other.SubmissionId).Should().BeTrue();
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task MultiEpisodeFileMustPassForEveryEpisode()
    {
        AddEpisode("double.mkv", [1, 2], 1000, 900, 1100);
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task IdentifiedSeasonPackNeedsNoQueueSeriesGuess()
    {
        for (var i = 1; i <= 12; i++) AddEpisode($"episode{i}.mkv", [i], 1000, 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        ((JArray)_posts.Single()["files"]!).Count.Should().Be(12);
    }

    [Fact]
    public async Task PolicyForcingRequiresOptInAndNeverOverridesStructuralFailures()
    {
        var candidate = AddEpisode("episode.mkv", [1], 1000, 1000);
        candidate["rejections"] = new JArray(new JObject { ["reason"] = "Not a quality upgrade" });
        _config.ArrInstances["Arr"].Torrent.RescueBlockedImports = false;
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
        Advance();
        _config.ArrInstances["Arr"].Torrent.RescueBlockedImports = true;
        candidate["rejections"] = new JArray(new JObject { ["reason"] = "File is still being unpacked" });
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
        Advance();
        candidate["rejections"] = new JArray(new JObject { ["reason"] = "Not a quality upgrade" });
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
    }

    [Fact]
    public async Task BlockedEvidenceIsRecheckedAfterCooldownWithoutRepeatingCommands()
    {
        AddEpisode("episode.mkv", [1], 900, 1000);
        await Service().TriggerImportAsync(_torrent, "media");
        var count = _reads.Count;
        await Service().TriggerImportAsync(_torrent, "media");
        _reads.Count.Should().Be(count);
        Advance();
        await Service().TriggerImportAsync(_torrent, "media");
        _reads.Count.Should().BeGreaterThan(count);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task RestartAndAmbiguousPostNeverResubmit(int status)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _postStatus = status;
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        _posts.Should().ContainSingle();
        Advance();
        using var restarted = OpenDb();
        _config.ArrInstances["Arr"].Torrent.RescueBlockedImports = false;
        await Service(restarted).TryRescueImportAsync(_torrent, "media");
        await Service(restarted).TriggerImportAsync(_torrent, "media");
        _posts.Should().ContainSingle();
        ImportRescueReceipt.BlocksRemoval(restarted, _torrent, TorrentRemovalIntent.RejectedByAllowlist).Should().BeTrue();
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task DefinitivePostRejectionPermitsIdenticalPreflightAfterCooldown(int status)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _postStatus = status;
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        Receipt().Files.Should().ContainSingle().Which.State.Should().Be("blocked");
        Receipt().Files.Single().Reason.Should().Contain(status.ToString());
        _posts.Should().ContainSingle();

        _postStatus = 201;
        using var restarted = OpenDb();
        (await Service(restarted).TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        _posts.Should().ContainSingle();
        Advance();
        (await Service(restarted).TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _posts.Should().HaveCount(2);
    }

    [Fact]
    public async Task OwnerAppearingAfterAcceptanceHoldsDurableReceiptUntilUniquenessReturns()
    {
        AddEpisode("episode.mkv", [1], 1000);
        var source = Path.Combine(_root, "Pack", "episode.mkv");
        var original = File.ReadAllBytes(source);
        var duplicate = false;
        var protectedBeforeAck = false;
        var sibling = new Mock<ITorrentClient>();
        sibling.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => duplicate ? [new TorrentInfo { Hash = _torrent.Hash, ClientInstanceId = "sibling" }] : []);
        _config.TorrentClients["sibling"] = new() { Host = "sibling" };
        _registry.Setup(registry => registry.GetClient("sibling")).Returns(sibling.Object);
        _afterPost = () =>
        {
            using var observer = OpenDb();
            protectedBeforeAck = ImportRescueReceipt.BlocksRemoval(observer, _torrent, TorrentRemovalIntent.RejectedByAllowlist);
            duplicate = true;
        };
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        protectedBeforeAck.Should().BeTrue();
        _posts.Single()["importMode"]!.Value<string>().Should().Be("Copy");
        _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "completed" }];
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;

        Advance();
        using var restarted = OpenDb();
        (await Service(restarted).TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        (await Service(restarted).TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        Receipt().State.Should().Be("pending");
        ImportRescueReceipt.BlocksRemoval(restarted, _torrent, TorrentRemovalIntent.RejectedByAllowlist).Should().BeTrue();
        _posts.Should().ContainSingle();
        File.ReadAllBytes(source).Should().Equal(original);

        duplicate = false;
        (await Service(restarted).TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        Receipt().State.Should().Be("confirmed");
        _posts.Should().ContainSingle();
        File.ReadAllBytes(source).Should().Equal(original);
    }

    [Fact]
    public async Task ConcurrentObserversShareDurableSubmissionClaim()
    {
        AddEpisode("episode.mkv", [1], 1000);
        using var second = OpenDb();
        await Task.WhenAll(Service().TriggerImportAsync(_torrent, "media"), Service(second).TriggerImportAsync(_torrent, "media"));
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task PendingImportReportsChangedEndpointAndResolvesOnlyAfterOriginalScopeConfirms()
    {
        AddEpisode("episode.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        var arr = _config.ArrInstances.Values.Single();
        var original = arr.URI;
        arr.URI = "http://replacement.invalid";
        var issues = new Mock<IOperationalIssueReporter>();
        using var restarted = OpenDb();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object,
            restarted, clock: _clock, issues: issues.Object);
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        issues.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(i => i.Code == "import.pending-scope"
            && i.ClientInstance == _torrent.ClientInstanceId && i.SubjectId == _torrent.Hash.ToUpperInvariant()
            && !i.Evidence!.Detail!.Contains("replacement.invalid")), It.IsAny<CancellationToken>()), Times.Once);
        Receipt().State.Should().Be("pending");

        arr.URI = original;
        _queueClear = true;
        Advance(61);
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        issues.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.Code == "import.pending-scope"),
            It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _history = [ImportEvent(1, "episode.mkv")];
        Advance(61);
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        issues.Verify(r => r.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(i => i.Code == "import.pending-scope"
            && i.ClientInstance == _torrent.ClientInstanceId), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task CommandCompletionAndQueueDisappearanceAreInsufficientEvidence()
    {
        AddEpisode("episode.mkv", [1], 1000);
        await Service().TriggerImportAsync(_torrent, "media");
        _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "completed" }];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        _history = [ImportEvent(1, "other.mkv")];
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        _history = [ImportEvent(1, "episode.mkv")];
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        Receipt().State.Should().Be("confirmed");
    }

    [Fact]
    public async Task CompletedButUnconfirmedFilesAreNotReplayedUnlessEvidenceChanges()
    {
        AddEpisode("episode.mkv", [1], 1000, 900);
        await Service().TriggerImportAsync(_torrent, "media");
        _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "failed", ["message"] = "Permission denied" }];
        Advance();
        await Service().TryRescueImportAsync(_torrent, "media");
        Receipt().Files.Single().Reason.Should().Contain("Permission denied");
        Advance();
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().ContainSingle();
        ((JObject)_resources["episodefile/101"])["customFormatScore"] = 800;
        Advance();
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Count.Should().Be(2);
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("missing")]
    [InlineData("filtered")]
    [InlineData("incomplete")]
    [InlineData("cross-client")]
    public async Task StructuralAndOwnershipFailuresPreventSubmission(string scenario)
    {
        var candidate = AddEpisode("episode.mkv", [1], 1000);
        if (scenario == "ambiguous") _preview.Add(candidate.DeepClone());
        if (scenario == "missing") File.Delete(Path.Combine(_root, "Pack", "episode.mkv"));
        if (scenario == "filtered") _config.ArrInstances["Arr"].Torrent.FileNameExclusionRegex = ["episode"];
        if (scenario == "incomplete") _files[0].Progress = 0.9;
        if (scenario == "cross-client") _config.TorrentClients["other"] = new() { Host = "other" };
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
    }

    [Fact]
    public void ScoresCanBeCalculatedFromProfileFormatWeights()
    {
        ArrImportService.CustomFormatScore(new JObject { ["customFormats"] = new JArray(new JObject { ["id"] = 7 }) },
            (JObject)((JArray)_resources["qualityprofile"])[0]).Should().Be(1000);
        ArrImportService.CustomFormatScore(new JObject { ["customFormats"] = new JArray(new JObject { ["id"] = 8 }) },
            (JObject)((JArray)_resources["qualityprofile"])[0]).Should().BeNull();
    }

    [Theory]
    [InlineData("duplicate-format")]
    [InlineData("duplicate-weight")]
    [InlineData("string-format")]
    [InlineData("string-weight-id")]
    [InlineData("string-weight-score")]
    [InlineData("string-native-score")]
    public void AmbiguousOrCoercedFormatWeightsCannotFabricateScores(string mode)
    {
        var formats = new JArray(new JObject { ["id"] = 7 });
        var weights = new JArray(new JObject { ["format"] = 7, ["score"] = 1000 });
        var file = new JObject { ["customFormats"] = formats };
        switch (mode)
        {
            case "duplicate-format": formats.Add(formats[0]!.DeepClone()); break;
            case "duplicate-weight": weights.Add(weights[0]!.DeepClone()); break;
            case "string-format": formats[0]!["id"] = "7"; break;
            case "string-weight-id": weights[0]!["format"] = "7"; break;
            case "string-weight-score": weights[0]!["score"] = "1000"; break;
            case "string-native-score": file["customFormatScore"] = "1000"; break;
        }
        ArrImportService.CustomFormatScore(file, new JObject { ["formatItems"] = weights }).Should().BeNull();
    }

    private sealed class PayloadCheckEndpoint(TorrentInfo torrent, Func<List<TorrentFileRecord>> files)
        : Torrentarr.Infrastructure.ApiClients.QBittorrent.QBittorrentClient("127.0.0.1", 10003, "fixture", "fixture", instanceId: "fixture"), ITorrentClient
    {
        public int RecheckCalls { get; private set; }
        public string NativeLookup { get; set; } = "current";
        public bool MissingOtherHashes { get; set; }
        public TorrentInfo Current { get; set; } = torrent;
        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new List<TorrentInfo> { Current });
        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default) =>
            MissingOtherHashes && !hash.Equals(Current.Hash, StringComparison.OrdinalIgnoreCase) ? Task.FromResult<TorrentInfo?>(null) : NativeLookup switch
            {
                "missing" => Task.FromResult<TorrentInfo?>(null),
                "replacement" => Task.FromResult<TorrentInfo?>(new() { Hash = Current.Hash, AddedOn = Current.AddedOn + 1, EndpointBinding = Current.EndpointBinding }),
                "unknown" => Task.FromException<TorrentInfo?>(new HttpRequestException("synthetic endpoint unavailable")),
                _ => Task.FromResult<TorrentInfo?>(Current)
            };
        public override Task<List<Torrentarr.Infrastructure.ApiClients.QBittorrent.TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
            => Task.FromResult(files().Select(file => new Torrentarr.Infrastructure.ApiClients.QBittorrent.TorrentFile
            { Name = file.Name, Index = file.Index, Size = file.Size, Progress = file.Progress, Priority = file.Priority }).ToList());
        Task<NativeFileStorageLayout?> ITorrentClient.GetNativeFileStorageLayoutAsync(CancellationToken ct)
            => Task.FromResult<NativeFileStorageLayout?>(new(NativeUnwantedFolderMode.Direct, false, "/downloads"));
        Task<bool> ITorrentClient.RecheckTorrentsAsync(List<string> hashes, CancellationToken ct)
        { RecheckCalls++; Current.State = "checkingUP"; return Task.FromResult(true); }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task ConfirmedRadarrImportIgnoresPostProcessedLibraryAndHoldsChangedNativeSource(bool endpointless, bool changedSource, bool missingLibrary)
    {
        _config.ArrInstances["Arr"].Type = "radarr";
        _torrent.ReportedDownloadPath = "";
        _torrent.ContentPath = "/downloads/Pack/movie.mkv";
        var native = new PayloadCheckEndpoint(_torrent, () => _files);
        using var registered = new RegisteredTorrentClient(native);
        _torrent.EndpointBinding = registered.EndpointBinding;
        _registry.Setup(registry => registry.GetClient("fixture")).Returns(registered);
        _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = registered });
        _config.TorrentClients["fixture"].Maintenance.PathMappings.Add(new()
        { ClientPath = "/library", LocalPath = Path.Combine(_root, "Library") });
        Directory.CreateDirectory(Path.Combine(_root, "Library"));
        var source = Path.Combine(_root, "Pack", "movie.mkv");
        var destination = Path.Combine(_root, "Library", "movie.mkv");
        AddEpisode("movie.mkv", [10], 1000);
        await File.WriteAllTextAsync(destination, "data");
        _resources["movie/10"] = new JObject { ["id"] = 10, ["path"] = "/library", ["movieFileId"] = 100, ["hasFile"] = true };
        _resources["moviefile/100"] = new JObject { ["id"] = 100, ["movieId"] = 10, ["path"] = "/library/movie.mkv", ["size"] = 4 };
        _resources["downloadclient"] = DownloadClientRoute("Torrent client", "fixture");
        _resources["remotepathmapping"] = new JArray();
        _queueClear = true;
        var historical = ImportEvent(10, "movie.mkv");
        historical["data"]!["droppedPath"] = "/downloads/Pack/movie.mkv";
        historical["data"]!["importedPath"] = "/library/movie.mkv";
        _history = [historical];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var receipt = Receipt();
        var originalStamp = receipt.Files.Single().PayloadStamp;
        if (endpointless) receipt.ClientEndpointBinding = null;
        else
        {
            receipt.NativePathKeys = false;
            receipt.Files.Single().NativeOwnedPath = null;
        }
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        await Task.Delay(25);
        if (changedSource) await File.WriteAllTextAsync(source, "new!");
        await File.WriteAllTextAsync(destination, "post-processed library payload with changed size");
        ((JObject)_resources["moviefile/100"])["size"] = new FileInfo(destination).Length;
        if (missingLibrary) File.Delete(destination);
        var service = Service();
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue("the exact Arr import remains successful");
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(changedSource
            ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Confirmed);
        var current = Receipt();
        current.Files.Single().PayloadStamp.Should().Be(originalStamp, "historical source evidence is immutable");
        current.Files.Single().CurrentContentProof.Should().BeNull();
        (await _db.MaintenanceState.AsNoTracking().CountAsync(row => row.Key.EndsWith("|import-payload-proof"))).Should().Be(0);
        native.RecheckCalls.Should().Be(0, "post-processing is not a reason to dispatch a native recheck");
        if (changedSource)
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, registered, _config, _torrent, default,
                registry: _registry.Object)).Should().BeFalse("import status is not permission to remove changed source data");
        _posts.Should().BeEmpty("confirmed historical imports are never replayed");
    }

    [Theory]
    [InlineData(900, false)]
    [InlineData(1000, true)]
    [InlineData(1100, true)]
    public async Task RadarrUsesMovieScoreAndExactMoviePayload(int incoming, bool accepted)
    {
        _config.ArrInstances["Arr"].Type = "radarr";
        var candidate = AddEpisode("movie.mkv", [1], incoming, 1000);
        candidate.Remove("series"); candidate.Remove("episodes");
        candidate["movie"] = new JObject { ["id"] = 10 };
        _resources["movie/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1, ["movieFileId"] = 100 };
        _resources["moviefile/100"] = new JObject { ["id"] = 100, ["movieId"] = 10, ["customFormatScore"] = 1000 };
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().Be(accepted);
        if (accepted) _posts.Single()["files"]![0]!["movieId"]!.Value<int>().Should().Be(10);
    }

    [Theory]
    [InlineData("candidate-string", false)]
    [InlineData("candidate-float", false)]
    [InlineData("candidate-duplicate", false)]
    [InlineData("current-string", false)]
    [InlineData("file-string-zero", false)]
    [InlineData("file-float-zero", false)]
    [InlineData("file-case-alias", false)]
    [InlineData("hasfile-false", false)]
    [InlineData("hasfile-string", false)]
    [InlineData("wrong-file-id", false)]
    [InlineData("wrong-file-owner", false)]
    [InlineData("string-file-owner", false)]
    [InlineData("missing-file-owner", false)]
    [InlineData("embedded-conflict", false)]
    [InlineData("missing-presence", false)]
    [InlineData("legacy-no-file", true)]
    [InlineData("legacy-no-file-conflict", false)]
    [InlineData("legacy-embedded", true)]
    [InlineData("modern-null-presence", true)]
    [InlineData("modern-absent-presence", true)]
    [InlineData("modern-empty", true)]
    public async Task RadarrManualImportRequiresTypedNativeIdentityAndPresence(string scenario, bool allowed)
    {
        _config.ArrInstances["Arr"].Type = "radarr";
        var candidate = AddEpisode("movie.mkv", [1], 1000);
        candidate.Remove("series"); candidate.Remove("episodes");
        candidate["movie"] = new JObject { ["id"] = 10 };
        var movie = new JObject { ["id"] = 10, ["qualityProfileId"] = 1, ["movieFileId"] = 100, ["hasFile"] = true };
        var file = new JObject { ["id"] = 100, ["movieId"] = 10, ["customFormatScore"] = 900 };
        _resources["movie/10"] = movie;
        _resources["moviefile/100"] = file;
        switch (scenario)
        {
            case "candidate-string": candidate["movie"]!["id"] = "10"; break;
            case "candidate-float": candidate["movie"]!["id"] = 10.0; break;
            case "candidate-duplicate": candidate["movie"]!["Id"] = 10; break;
            case "current-string": movie["id"] = "10"; break;
            case "file-string-zero": movie["movieFileId"] = "0"; movie.Remove("hasFile"); break;
            case "file-float-zero": movie["movieFileId"] = 0.0; movie.Remove("hasFile"); break;
            case "file-case-alias": movie.Remove("movieFileId"); movie["MovieFileId"] = 0; movie["hasFile"] = false; break;
            case "hasfile-false": movie["hasFile"] = false; break;
            case "hasfile-string": movie["hasFile"] = "true"; break;
            case "wrong-file-id": file["id"] = "100"; break;
            case "wrong-file-owner": file["movieId"] = 11; break;
            case "string-file-owner": file["movieId"] = "10"; break;
            case "missing-file-owner": file.Remove("movieId"); break;
            case "embedded-conflict": movie["movieFile"] = new JObject { ["id"] = 101, ["movieId"] = 10 }; break;
            case "missing-presence": movie.Remove("movieFileId"); movie.Remove("hasFile"); break;
            case "legacy-no-file":
            case "legacy-no-file-conflict":
                movie.Remove("movieFileId"); movie["hasFile"] = false;
                _resources["moviefile?movieId=10"] = scenario == "legacy-no-file" ? new JArray() : new JArray(file.DeepClone());
                break;
            case "legacy-embedded": movie.Remove("movieFileId"); movie["movieFile"] = file.DeepClone(); break;
            case "modern-null-presence": movie["hasFile"] = JValue.CreateNull(); break;
            case "modern-absent-presence": movie.Remove("hasFile"); break;
            case "modern-empty": movie["movieFileId"] = 0; movie["hasFile"] = JValue.CreateNull(); break;
        }
        var result = await Service().TriggerImportAsync(_torrent, "media");
        result.Success.Should().Be(allowed, result.Message);
        _posts.Count.Should().Be(allowed ? 1 : 0);
    }

    [Theory]
    [InlineData("parent-string")]
    [InlineData("child-string")]
    [InlineData("child-float")]
    [InlineData("child-parent-conflict")]
    [InlineData("file-owner-string")]
    [InlineData("file-owner-conflict")]
    [InlineData("file-owner-missing")]
    [InlineData("file-id-string")]
    [InlineData("file-id-duplicate")]
    public async Task SonarrManualImportRejectsAmbiguousTypedMediaEvidence(string scenario)
    {
        var candidate = AddEpisode("episode.mkv", [1], 1000, 900);
        var file = (JObject)_resources["episodefile/101"];
        file["seriesId"] = 10;
        switch (scenario)
        {
            case "parent-string": candidate["series"]!["id"] = "10"; break;
            case "child-string": candidate["episodes"]![0]!["id"] = "1"; break;
            case "child-float": candidate["episodes"]![0]!["id"] = 1.0; break;
            case "child-parent-conflict": candidate["episodes"]![0]!["seriesId"] = 11; break;
            case "file-owner-string": file["seriesId"] = "10"; break;
            case "file-owner-conflict": file["seriesId"] = 11; break;
            case "file-owner-missing": file.Remove("seriesId"); break;
            case "file-id-string": file["id"] = "101"; break;
            case "file-id-duplicate": file["Id"] = 101; break;
        }
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("detail", true)]
    [InlineData("detail-wrong-artist", false)]
    [InlineData("duplicate-inventory", false)]
    [InlineData("fallback-weighted", true)]
    [InlineData("fallback-wrong-album", false)]
    [InlineData("fallback-no-score", false)]
    public async Task LidarrComparesTracksIndividuallyAndUsesItsAlbumReleaseContract(string scheme, bool accepted)
    {
        _config.ArrInstances["Arr"].Type = "lidarr";
        _resources["artist/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        for (var id = 1; id <= 2; id++)
        {
            var candidate = AddEpisode($"track{id}.flac", [id], 1000);
            candidate.Remove("series"); candidate.Remove("episodes");
            candidate["artist"] = new JObject { ["id"] = 10 };
            candidate["album"] = new JObject { ["id"] = 20 };
            candidate["albumReleaseId"] = 30;
            candidate["tracks"] = new JArray(new JObject { ["id"] = id, ["albumId"] = 20 });
            _resources[$"track?trackIds={id}"] = new JArray(new JObject { ["id"] = id, ["artistId"] = 10, ["albumId"] = 20, ["trackFileId"] = 100 + id, ["hasFile"] = true });
            _resources[$"trackfile/{100 + id}"] = new JObject { ["id"] = 100 + id, ["artistId"] = 10, ["albumId"] = 20, ["customFormatScore"] = id == 1 ? 900 : 1100 };
        }
        ((JArray)_resources["trackfile?albumId=20"]).Add(new JObject { ["id"] = 102, ["artistId"] = 10, ["albumId"] = 20 });
        if (scheme == "detail-wrong-artist") _resources["trackfile/101"]["artistId"] = 11;
        if (scheme == "duplicate-inventory") ((JArray)_resources["trackfile?albumId=20"]).Add(new JObject { ["id"] = 101 });
        if (scheme.StartsWith("fallback-", StringComparison.Ordinal))
        {
            _failedGetRoute = "trackfile/101";
            var fallback = new JObject
            {
                ["id"] = 101,
                ["artistId"] = 10,
                ["albumId"] = scheme == "fallback-wrong-album" ? 21 : 20,
                ["mediaInfo"] = new JObject { ["audioChannels"] = 2m, ["audioBits"] = "24", ["audioSampleRate"] = "48" },
                ["quality"] = new JObject { ["quality"] = new JObject { ["id"] = 4, ["name"] = "FLAC" } }
            };
            if (scheme != "fallback-no-score") fallback["customFormats"] = new JArray(new JObject { ["id"] = 7 });
            _resources["trackfile?trackFileIds=101"] = new JArray(fallback);
        }
        await Service().TriggerImportAsync(_torrent, "media");
        if (scheme.StartsWith("fallback-", StringComparison.Ordinal)) _reads.Should().Contain("trackfile?trackFileIds=101");
        else _reads.Should().NotContain("trackfile?trackFileIds=101");
        if (!accepted) { _posts.Should().BeEmpty(); return; }
        var payload = (JObject)((JArray)_posts.Single()["files"]!).Single();
        payload["trackIds"]!.Values<int>().Should().Equal(1);
        payload["albumId"]!.Value<int>().Should().Be(20);
        payload["albumReleaseId"]!.Value<int>().Should().Be(30);
        _posts.Single()["replaceExistingFiles"]!.Value<bool>().Should().BeFalse("partial album imports must not delete unselected tracks");
        payload["disableReleaseSwitching"].Should().BeNull();
        _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "completed" }];
        var history = ImportEvent(1, "track1.flac");
        history["eventType"] = "trackFileImported"; history["albumId"] = 20;
        _history = [history];
        Advance(61);
        await Service().TryRescueImportAsync(_torrent, "media");
        Receipt().State.Should().Be("partial");
    }

    [Theory]
    [InlineData("album-string")]
    [InlineData("release-string")]
    [InlineData("track-string")]
    [InlineData("artist-string")]
    [InlineData("native-track-id")]
    [InlineData("native-artist-id")]
    [InlineData("native-album-id")]
    [InlineData("native-file-owner")]
    [InlineData("native-file-owner-missing")]
    [InlineData("native-release-bool")]
    [InlineData("native-release-owner")]
    [InlineData("native-release-duplicate")]
    [InlineData("missing-album-inventory-link")]
    public async Task LidarrManualImportRequiresTypedNativeAlbumReleaseEvidence(string scenario)
    {
        _config.ArrInstances["Arr"].Type = "lidarr";
        var candidate = AddEpisode("track.flac", [1], 1000);
        candidate.Remove("series"); candidate.Remove("episodes");
        candidate["artist"] = new JObject { ["id"] = 10 };
        candidate["album"] = new JObject { ["id"] = 20 }; candidate["albumReleaseId"] = 30;
        candidate["tracks"] = new JArray(new JObject { ["id"] = 1, ["albumId"] = 20 });
        _resources["artist/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        var track = new JObject { ["id"] = 1, ["artistId"] = 10, ["albumId"] = 20, ["trackFileId"] = 101, ["hasFile"] = true };
        _resources["track?trackIds=1"] = new JArray(track);
        var file = new JObject { ["id"] = 101, ["artistId"] = 10, ["albumId"] = 20, ["customFormatScore"] = 900 };
        _resources["trackfile/101"] = file;
        var releases = (JArray)_resources["album/20"]["releases"]!;
        releases[0]!["albumId"] = 20;
        switch (scenario)
        {
            case "album-string": candidate["album"]!["id"] = "20"; break;
            case "release-string": candidate["albumReleaseId"] = "30"; break;
            case "track-string": candidate["tracks"]![0]!["id"] = "1"; break;
            case "artist-string": candidate["artist"]!["id"] = "10"; break;
            case "native-track-id": track["id"] = "1"; break;
            case "native-artist-id": track["artistId"] = "10"; break;
            case "native-album-id": track["albumId"] = "20"; break;
            case "native-file-owner": file["albumId"] = "20"; break;
            case "native-file-owner-missing": file.Remove("albumId"); break;
            case "native-release-bool": releases[0]!["monitored"] = "true"; break;
            case "native-release-owner": releases[0]!["albumId"] = 21; break;
            case "native-release-duplicate": releases.Add(releases[0]!.DeepClone()); break;
            case "missing-album-inventory-link": ((JArray)_resources["trackfile?albumId=20"]).Clear(); break;
        }
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("known-installed", false)]
    [InlineData("unknown-installed", false)]
    [InlineData("positive-empty", true)]
    public async Task LidarrReleaseSwitchRequiresPositiveAbsenceOfInstalledFiles(string scenario, bool allowed)
    {
        _config.ArrInstances["Arr"].Type = "lidarr";
        var candidate = AddEpisode("missing.flac", [1], 1000);
        candidate.Remove("series"); candidate.Remove("episodes");
        candidate["artist"] = new JObject { ["id"] = 10 };
        candidate["album"] = new JObject { ["id"] = 20 }; candidate["albumReleaseId"] = 31;
        candidate["tracks"] = new JArray(new JObject { ["id"] = 1, ["albumId"] = 20 });
        _resources["artist/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        _resources["track?trackIds=1"] = new JArray(new JObject { ["id"] = 1, ["artistId"] = 10, ["albumId"] = 20, ["trackFileId"] = 0, ["hasFile"] = false });
        _resources["trackfile?albumId=20"] = new JArray();
        var album = (JObject)_resources["album/20"];
        ((JArray)album["releases"]!).Add(new JObject { ["id"] = 31, ["albumId"] = 20, ["monitored"] = false });
        if (scenario == "unknown-installed") _missingSiblingCounts = true;
        else album["statistics"] = new JObject { ["trackFileCount"] = scenario == "known-installed" ? 1 : 0 };
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().Be(allowed);
        _posts.Count.Should().Be(allowed ? 1 : 0);
    }

    [Fact]
    public async Task LidarrMultiTrackFileCannotDowngradeAnyTrack()
    {
        _config.ArrInstances["Arr"].Type = "lidarr";
        var candidate = AddEpisode("multi.flac", [1, 2], 1000);
        candidate.Remove("series"); candidate.Remove("episodes");
        candidate["artist"] = new JObject { ["id"] = 10 };
        candidate["album"] = new JObject { ["id"] = 20 }; candidate["albumReleaseId"] = 30;
        candidate["tracks"] = new JArray(new JObject { ["id"] = 1, ["albumId"] = 20 }, new JObject { ["id"] = 2, ["albumId"] = 20 });
        _resources["artist/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        for (var id = 1; id <= 2; id++)
        {
            _resources[$"track?trackIds={id}"] = new JArray(new JObject { ["id"] = id, ["artistId"] = 10, ["albumId"] = 20, ["trackFileId"] = 100 + id, ["hasFile"] = true });
            _resources[$"trackfile/{100 + id}"] = new JObject { ["id"] = 100 + id, ["artistId"] = 10, ["albumId"] = 20, ["customFormatScore"] = id == 1 ? 900 : 1100 };
        }
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("lidarr", true)]
    [InlineData("readarr", true)]
    [InlineData("readarr", false)]
    public async Task LiveFormatAssessmentRequiresUniqueCompleteFileInventory(string type, bool duplicate)
    {
        _config.ArrInstances["Arr"].Type = type;
        var lidarr = type == "lidarr";
        var parent = lidarr ? "artist" : "author";
        var media = lidarr ? "album" : "book";
        var resource = lidarr ? "trackfile" : "bookfile";
        var count = lidarr ? "trackFileCount" : "bookFileCount";
        _queueRows = [new JObject { ["id"] = 5, ["downloadId"] = _torrent.Hash, ["outputPath"] = _torrent.ContentPath, [media + "Id"] = 20, ["customFormatScore"] = 900 }];
        _resources["remotepathmapping"] = new JArray();
        _resources[$"{parent}/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        _resources[$"{media}/20"] = new JObject { ["id"] = 20, [parent + "Id"] = 10, ["statistics"] = new JObject { [count] = 2 } };
        if (!lidarr)
        {
            _resources["book/20"]["foreignEditionId"] = "edition";
            _resources["edition?bookId=20"] = new JArray(new JObject { ["id"] = 30, ["bookId"] = 20, ["foreignEditionId"] = "edition", ["monitored"] = true });
        }
        var file = new JObject { ["id"] = 100, [media + "Id"] = 20, [parent + "Id"] = 10, ["customFormatScore"] = 1000 };
        _resources[$"{resource}?{media}Id=20"] = duplicate ? new JArray(file, file.DeepClone()) : new JArray(file);
        var service = Service();
        (await service.AssessTorrentCustomFormatAsync(_torrent, "media", true, default)).Should().Be(ArrImportService.FormatAssessment.Unavailable);
        _resources[$"{resource}?{media}Id=20"] = lidarr ? new JArray(file.DeepClone()) : new JArray(file.DeepClone(), new JObject { ["id"] = 101, [media + "Id"] = 20, [parent + "Id"] = 10, ["customFormatScore"] = 1000 });
        if (lidarr)
        {
            _resources["track?trackIds=1"] = new JArray(new JObject { ["id"] = 1, ["artistId"] = 10, ["albumId"] = 20, ["trackFileId"] = 100, ["hasFile"] = true });
            _resources["track?trackIds=2"] = new JArray(new JObject { ["id"] = 2, ["artistId"] = 10, ["albumId"] = 20, ["trackFileId"] = 101, ["hasFile"] = true });
            (await service.AssessTorrentCustomFormatAsync(_torrent, "media", true, default)).Should().Be(ArrImportService.FormatAssessment.Unavailable);
            _resources["track?trackIds=2"]![0]!["trackFileId"] = 100;
        }
        (await service.AssessTorrentCustomFormatAsync(_torrent, "media", true, default)).Should().Be(ArrImportService.FormatAssessment.BelowCurrent);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("equal-count-wrong-id", false)]
    [InlineData("wrong-file-artist", false)]
    [InlineData("wrong-track-artist", false)]
    [InlineData("missing-has-file", false)]
    [InlineData("contradictory-has-file", false)]
    [InlineData("missing-link", false)]
    [InlineData("total-mismatch", false)]
    [InlineData("zero-linked", false)]
    [InlineData("zero-positive-percent", false)]
    [InlineData("zero-malformed-percent", false)]
    [InlineData("zero-exact", true)]
    public async Task LidarrLiveFormatRejectionRequiresCurrentLinkedTrackInventory(string scenario, bool rejected)
    {
        _config.ArrInstances["Arr"].Type = "lidarr";
        var zero = scenario.StartsWith("zero-", StringComparison.Ordinal);
        _config.ArrInstances["Arr"].Search.ForceMinimumCustomFormat = zero;
        _resources["qualityprofile"][0]!["minFormatScore"] = 1000;
        _queueRows = [new JObject { ["id"] = 5, ["downloadId"] = _torrent.Hash, ["outputPath"] = _torrent.ContentPath, ["albumId"] = 20, ["customFormatScore"] = 900 }];
        _resources["remotepathmapping"] = new JArray();
        _resources["artist/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        var stats = new JObject
        {
            ["trackFileCount"] = zero ? 0 : 1,
            ["totalTrackCount"] = scenario == "total-mismatch" ? 2 : 1,
            ["percentOfTracks"] = zero ? 0 : 100
        };
        _resources["album/20"] = new JObject { ["id"] = 20, ["artistId"] = 10, ["statistics"] = stats };
        var file = new JObject { ["id"] = 71, ["albumId"] = 20, ["artistId"] = 10, ["customFormatScore"] = 1100 };
        var track = new JObject { ["id"] = 1, ["albumId"] = 20, ["artistId"] = 10, ["trackFileId"] = zero ? 0 : 71, ["hasFile"] = !zero };
        _resources["trackfile?albumId=20"] = zero ? new JArray() : new JArray(file);
        _siblingInventoryOverride = new JArray(track);
        switch (scenario)
        {
            case "equal-count-wrong-id": track["trackFileId"] = 72; break;
            case "wrong-file-artist": file["artistId"] = 11; break;
            case "wrong-track-artist": track["artistId"] = 11; break;
            case "missing-has-file": track.Remove("hasFile"); break;
            case "contradictory-has-file": track["hasFile"] = false; break;
            case "missing-link": track.Remove("trackFileId"); break;
            case "zero-linked": track["trackFileId"] = 72; track["hasFile"] = true; break;
            case "zero-positive-percent": stats["percentOfTracks"] = 10; break;
            case "zero-malformed-percent": stats["percentOfTracks"] = "0"; break;
        }
        var result = await Service().AssessTorrentCustomFormatAsync(_torrent, "media", true, default);
        result.Should().Be(rejected ? zero ? ArrImportService.FormatAssessment.BelowMinimum : ArrImportService.FormatAssessment.BelowCurrent : ArrImportService.FormatAssessment.Unavailable);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task HeldCatalogFormatScoresCannotTriggerRejection(string type)
    {
        _config.ArrInstances["Arr"].Type = type;
        var parent = type switch { "radarr" => "movieId", "sonarr" => "seriesId", "lidarr" => "albumId", _ => "bookId" };
        var queue = new JObject { ["id"] = 5, ["downloadId"] = _torrent.Hash, ["outputPath"] = _torrent.ContentPath, [parent] = 20, ["customFormatScore"] = 900 };
        _queueRows = [queue];
        _resources["remotepathmapping"] = new JArray();
        const string held = SonarrSearchScope.FileMetadataUnavailable;
        Action clear;
        switch (type)
        {
            case "radarr":
                var movie = new Torrentarr.Infrastructure.Database.Models.MoviesFilesModel { ArrInstance = "Arr", ArrId = 20, HasFile = true, MovieFileId = 71, CustomFormatScore = 1100, Reason = held };
                _db.Movies.Add(movie); clear = () => movie.Reason = null; break;
            case "sonarr":
                queue["episodeId"] = 1;
                var episode = new Torrentarr.Infrastructure.Database.Models.EpisodeFilesModel { ArrInstance = "Arr", ArrId = 1, ArrSeriesId = 20, HasFile = true, EpisodeFileId = 71, CustomFormatScore = 1100, Reason = held };
                _db.Episodes.Add(episode); clear = () => episode.Reason = null; break;
            case "lidarr":
                var album = new Torrentarr.Infrastructure.Database.Models.AlbumFilesModel { ArrInstance = "Arr", ArrId = 20, HasFile = true, CustomFormatScore = 1100, Reason = held };
                _db.Albums.Add(album); clear = () => album.Reason = null; break;
            default:
                var book = new Torrentarr.Infrastructure.Database.Models.BookFilesModel { ArrInstance = "Arr", ArrId = 20, HasFile = true, BookFileId = 71, CustomFormatScore = 1100, Reason = held };
                _db.Books.Add(book); clear = () => book.Reason = null; break;
        }
        await _db.SaveChangesAsync();
        (await Service().AssessTorrentCustomFormatAsync(_torrent, "media", false, default)).Should().Be(ArrImportService.FormatAssessment.Unavailable);
        clear();
        await _db.SaveChangesAsync();
        (await Service().AssessTorrentCustomFormatAsync(_torrent, "media", false, default)).Should().Be(ArrImportService.FormatAssessment.BelowCurrent);
    }

    [Theory]
    [InlineData("lidarr", "explicit-lower", true)]
    [InlineData("lidarr", "explicit-higher", false)]
    [InlineData("lidarr", "missing-profile", false)]
    [InlineData("lidarr", "invalid-profile", false)]
    [InlineData("readarr", "explicit-lower", true)]
    [InlineData("readarr", "explicit-higher", false)]
    [InlineData("readarr", "missing-profile", false)]
    [InlineData("readarr", "invalid-profile", false)]
    public async Task LiveRejectionAndImportUseExplicitMediaProfileOverInheritedParent(string type, string scenario, bool accepted)
    {
        var lidarr = type == "lidarr";
        _config.ArrInstances["Arr"].Type = type;
        _config.ArrInstances["Arr"].Search.ForceMinimumCustomFormat = true;
        var candidate = AddEpisode(lidarr ? "track.flac" : "book.epub", [1], 900);
        candidate.Remove("series"); candidate.Remove("episodes");
        var parent = lidarr ? "artist" : "author";
        var media = lidarr ? "album" : "book";
        candidate[parent] = new JObject { ["id"] = 10 };
        candidate[media] = new JObject { ["id"] = 20 };
        _resources[$"{parent}/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        var current = new JObject
        {
            ["id"] = 20,
            [parent + "Id"] = 10,
            ["qualityProfileId"] = scenario == "missing-profile" ? 99 : scenario == "invalid-profile" ? 0 : 2
        };
        _resources[$"{media}/20"] = current;
        _resources["qualityprofile"] = new JArray(
            new JObject { ["id"] = 1, ["minFormatScore"] = scenario == "explicit-lower" ? 1200 : 500 },
            new JObject { ["id"] = 2, ["minFormatScore"] = scenario == "explicit-higher" ? 1200 : 500 });
        if (lidarr)
        {
            candidate["albumReleaseId"] = 30;
            candidate["tracks"] = new JArray(new JObject { ["id"] = 1, ["albumId"] = 20 });
            current["statistics"] = new JObject { ["trackFileCount"] = 0, ["totalTrackCount"] = 1, ["percentOfTracks"] = 0 };
            current["releases"] = new JArray(new JObject { ["id"] = 30, ["monitored"] = true });
            _resources["track?trackIds=1"] = new JArray(new JObject { ["id"] = 1, ["artistId"] = 10, ["albumId"] = 20, ["hasFile"] = false, ["trackFileId"] = 0 });
            _resources["trackfile?albumId=20"] = new JArray();
        }
        else
        {
            candidate["foreignEditionId"] = "edition";
            current["foreignEditionId"] = "edition";
            current["statistics"] = new JObject { ["bookFileCount"] = 0 };
            _resources["edition?bookId=20"] = new JArray(new JObject { ["id"] = 30, ["bookId"] = 20, ["foreignEditionId"] = "edition", ["monitored"] = true });
            _resources["bookfile?bookId=20"] = new JArray();
        }
        _queueRows = [new JObject { ["id"] = 5, ["downloadId"] = _torrent.Hash, ["outputPath"] = _torrent.ContentPath, [media + "Id"] = 20, ["customFormatScore"] = 900 }];
        _resources["remotepathmapping"] = new JArray();
        var result = await Service().AssessTorrentCustomFormatAsync(_torrent, "media", true, default);
        result.Should().Be(accepted ? ArrImportService.FormatAssessment.Accepted
            : scenario == "explicit-higher" ? ArrImportService.FormatAssessment.BelowMinimum : ArrImportService.FormatAssessment.Unavailable);
        _queueRows = null;
        var import = await Service().TriggerImportAsync(_torrent, "media");
        import.Success.Should().Be(accepted, import.Message);
        _posts.Count.Should().Be(accepted ? 1 : 0);
    }

    [Theory]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, false)]
    public async Task ReadarrZeroMonitoredFileCountDoesNotHideAnotherEdition(bool multiple, bool hiddenFile, bool monitored, bool rejected)
    {
        _config.ArrInstances["Arr"].Type = "readarr";
        _config.ArrInstances["Arr"].Search.ForceMinimumCustomFormat = true;
        _resources["qualityprofile"][0]!["minFormatScore"] = 1000;
        _queueRows = [new JObject { ["id"] = 5, ["downloadId"] = _torrent.Hash, ["outputPath"] = _torrent.ContentPath, ["bookId"] = 20, ["customFormatScore"] = 900 }];
        _resources["remotepathmapping"] = new JArray();
        _resources["author/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        _resources["book/20"] = new JObject
        {
            ["id"] = 20,
            ["authorId"] = 10,
            ["foreignEditionId"] = monitored ? new JValue("edition") : JValue.CreateNull(),
            ["statistics"] = monitored ? new JObject { ["bookFileCount"] = 0 } : JValue.CreateNull()
        };
        var editions = new JArray(new JObject { ["id"] = 30, ["bookId"] = 20, ["foreignEditionId"] = "edition", ["monitored"] = monitored });
        if (multiple) editions.Add(new JObject { ["id"] = 31, ["bookId"] = 20, ["foreignEditionId"] = "other", ["monitored"] = false });
        _resources["edition?bookId=20"] = editions;
        _resources["bookfile?bookId=20"] = new JArray();
        _resources["bookfile?authorId=10"] = hiddenFile ? new JArray(new JObject { ["id"] = 71, ["bookId"] = 20, ["authorId"] = 10, ["editionId"] = 31 }) : new JArray();
        (await Service().AssessTorrentCustomFormatAsync(_torrent, "media", true, default)).Should().Be(rejected
            ? ArrImportService.FormatAssessment.BelowMinimum : ArrImportService.FormatAssessment.Unavailable);
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadarrPreflightDefersConfiguredFailedImportToQueueReconciliation()
    {
        var arr = _config.ArrInstances["Arr"];
        arr.Type = "readarr";
        arr.Torrent.RescueBlockedImports = false;
        arr.ArrErrorCodesToBlocklist = ["arr-rule:book-upgrade"];
        _queueRows = [QueueRow(5, "/downloads/Pack", state: "importFailed")];
        _queueRows[0]!["status"] = "completed";
        _queueRows[0]!["trackedDownloadStatus"] = "warning";
        _queueRows[0]!["statusMessages"] = JArray.FromObject(new[] { new { title = "Import", messages = new[] { "Not an upgrade for existing book file(s)" } } });
        var result = await Service().TriggerImportAsync(_torrent, "media");
        result.RoutineDeferral.Should().BeTrue();
        result.Message.Should().Contain("Superseded by current configured Arr rejection policy");
        _previewRequests.Should().BeEmpty();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadarrPreflightRequiresUniqueCompleteFileInventory(bool duplicate)
    {
        _config.ArrInstances["Arr"].Type = "readarr";
        var candidate = AddEpisode("book.epub", [1], 1000);
        candidate.Remove("series"); candidate.Remove("episodes");
        candidate["author"] = new JObject { ["id"] = 10 };
        candidate["book"] = new JObject { ["id"] = 1 }; candidate["foreignEditionId"] = "edition";
        _resources["author/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        _resources["book/1"] = new JObject { ["id"] = 1, ["authorId"] = 10, ["foreignEditionId"] = "edition", ["statistics"] = new JObject { ["bookFileCount"] = 2 } };
        _resources["edition?bookId=1"] = new JArray(new JObject { ["id"] = 20, ["bookId"] = 1, ["foreignEditionId"] = "edition", ["monitored"] = true });
        var file = new JObject { ["id"] = 100, ["bookId"] = 1, ["authorId"] = 10, ["customFormatScore"] = 900 };
        _resources["bookfile?bookId=1"] = duplicate ? new JArray(file, file.DeepClone()) : new JArray(file);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        _posts.Should().BeEmpty();
        _resources["bookfile?bookId=1"] = new JArray(file.DeepClone(), new JObject { ["id"] = 101, ["bookId"] = 1, ["authorId"] = 10, ["customFormatScore"] = 900 });
        Advance();
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse("the first verified payload must fence earlier history");
        Receipt().Files.Single().HistoryNotBefore.Should().Be(_clock.Now.ToUnixTimeSeconds() + 1);
        _posts.Should().BeEmpty();
        Advance(2);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData("single-edition", true)]
    [InlineData("multiple-no-links", false)]
    [InlineData("false-total-match", false)]
    [InlineData("typed-edition-links", true)]
    [InlineData("typed-partial-author", false)]
    [InlineData("string-edition-id", false)]
    [InlineData("case-alias-edition-id", false)]
    [InlineData("wrong-file-owner", false)]
    [InlineData("string-file-count", false)]
    [InlineData("missing-stats-monitored", false)]
    [InlineData("missing-stats-no-monitored", true)]
    [InlineData("null-stats-no-monitored", true)]
    [InlineData("missing-stats-nonempty", false)]
    [InlineData("duplicate-edition", false)]
    public async Task ReadarrManualImportRequiresNativeEditionAndFileCompleteness(string scenario, bool allowed)
    {
        _config.ArrInstances["Arr"].Type = "readarr";
        var candidate = AddEpisode("book.epub", [1], 1000);
        candidate.Remove("series"); candidate.Remove("episodes");
        candidate["author"] = new JObject { ["id"] = 10 };
        candidate["book"] = new JObject { ["id"] = 1 }; candidate["foreignEditionId"] = "edition";
        _resources["author/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        var book = new JObject { ["id"] = 1, ["authorId"] = 10, ["foreignEditionId"] = "edition", ["statistics"] = new JObject { ["bookFileCount"] = 1 } };
        var edition = new JObject { ["id"] = 20, ["bookId"] = 1, ["foreignEditionId"] = "edition", ["monitored"] = true };
        var otherEdition = new JObject { ["id"] = 21, ["bookId"] = 1, ["foreignEditionId"] = "other", ["monitored"] = false };
        var file = new JObject { ["id"] = 100, ["bookId"] = 1, ["authorId"] = 10, ["customFormatScore"] = 900 };
        var files = new JArray(file);
        var editions = new JArray(edition);
        _resources["book/1"] = book;
        _resources["bookfile?bookId=1"] = files;
        _resources["edition?bookId=1"] = editions;
        switch (scenario)
        {
            case "multiple-no-links":
                editions.Add(otherEdition);
                files.Add(new JObject { ["id"] = 101, ["bookId"] = 1, ["authorId"] = 10, ["customFormatScore"] = 900 });
                break;
            case "false-total-match": editions.Add(otherEdition); break;
            case "typed-edition-links":
            case "typed-partial-author":
            case "string-edition-id":
                editions.Add(otherEdition);
                file["editionId"] = 20;
                files.Add(new JObject { ["id"] = 101, ["bookId"] = 1, ["authorId"] = 10, ["editionId"] = scenario == "string-edition-id" ? new JValue("21") : new JValue(21), ["customFormatScore"] = 900 });
                _resources["bookfile?authorId=10"] = scenario == "typed-partial-author"
                    ? new JArray(files.DeepClone().Children().Append(new JObject { ["id"] = 102, ["bookId"] = 1, ["authorId"] = 10, ["editionId"] = 21 }))
                    : files.DeepClone();
                break;
            case "case-alias-edition-id": file["EditionId"] = "20"; break;
            case "wrong-file-owner": file["authorId"] = "10"; break;
            case "string-file-count": book["statistics"]!["bookFileCount"] = "1"; break;
            case "missing-stats-monitored": book.Remove("statistics"); files.Clear(); break;
            case "missing-stats-no-monitored":
            case "null-stats-no-monitored":
                book.Remove("statistics");
                if (scenario == "null-stats-no-monitored") book["statistics"] = JValue.CreateNull();
                book["foreignEditionId"] = JValue.CreateNull(); edition["monitored"] = false; files.Clear();
                _resources["bookfile?authorId=10"] = new JArray();
                break;
            case "missing-stats-nonempty": book.Remove("statistics"); break;
            case "duplicate-edition": editions.Add(edition.DeepClone()); break;
        }
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().Be(allowed);
        _posts.Count.Should().Be(allowed ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadarrUsesSingularBookAndEditionAndHoldsUnscoredReplacements(bool audiobook)
    {
        _config.ArrInstances["Arr"].Type = "readarr";
        var candidate = AddEpisode(audiobook ? "book.m4b" : "book.epub", [1], null);
        candidate.Remove("series"); candidate.Remove("episodes");
        candidate["author"] = new JObject { ["id"] = 10 };
        candidate["book"] = new JObject { ["id"] = 1 }; candidate["foreignEditionId"] = "edition";
        _resources["author/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        var statistics = new JObject { ["bookFileCount"] = 1 };
        _resources["book/1"] = new JObject { ["id"] = 1, ["authorId"] = 10, ["foreignEditionId"] = "edition", ["statistics"] = statistics };
        _resources["edition?bookId=1"] = new JArray(new JObject { ["id"] = 20, ["bookId"] = 1, ["foreignEditionId"] = "edition", ["monitored"] = true });
        _resources["bookfile?bookId=1"] = new JArray(new JObject
        {
            ["id"] = 100,
            ["bookId"] = 1,
            ["authorId"] = 10,
            ["mediaInfo"] = audiobook ? new JObject { ["audioChannels"] = 2m, ["audioCodec"] = "AAC" } : JValue.CreateNull()
        });
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
        _resources["bookfile?bookId=1"] = new JArray();
        Advance();
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        _posts.Should().BeEmpty();
        if (audiobook) statistics["bookFileCount"] = 0;
        else
        {
            _resources["book/1"]["statistics"] = JValue.CreateNull();
            _resources["book/1"]["foreignEditionId"] = JValue.CreateNull();
            _resources["edition?bookId=1"]![0]!["monitored"] = false;
            _resources["bookfile?authorId=10"] = new JArray();
        }
        Advance();
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        var payload = _posts.Single()["files"]![0]!;
        payload["bookId"]!.Value<int>().Should().Be(1);
        payload["foreignEditionId"]!.Value<string>().Should().Be("edition");
        payload["bookIds"].Should().BeNull();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task LidarrPartialTrackHistoryBlocksConfiguredQueueRejection(bool hasTrackHistory, bool released)
    {
        _torrent.EndpointBinding = new string('A', 64);
        var arr = _config.ArrInstances["Arr"]; arr.Type = "lidarr";
        var candidate = AddEpisode("track.flac", [1], 1000);
        candidate.Remove("series"); candidate.Remove("episodes");
        candidate["artist"] = new JObject { ["id"] = 10 };
        candidate["album"] = new JObject { ["id"] = 20 }; candidate["albumReleaseId"] = 30;
        candidate["tracks"] = new JArray(new JObject { ["id"] = 1, ["albumId"] = 20 });
        _resources["artist/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        _resources["track?trackIds=1"] = new JArray(new JObject { ["id"] = 1, ["artistId"] = 10, ["albumId"] = 20, ["trackFileId"] = 101, ["hasFile"] = true });
        _resources["trackfile/101"] = new JObject { ["id"] = 101, ["artistId"] = 10, ["albumId"] = 20, ["customFormatScore"] = 1100 };
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().State.Should().Be("blocked");
        arr.Torrent.RescueBlockedImports = false;
        arr.ArrErrorCodesToBlocklist = ["fixture rejection"];
        var queue = QueueRow(5, "/downloads/Pack", state: "importBlocked");
        queue["status"] = "completed"; queue["trackedDownloadStatus"] = "warning";
        queue["statusMessages"] = JArray.FromObject(new[] { new { title = "Import", messages = new[] { "fixture rejection" } } });
        _queueRows = [queue];
        var row = ImportEvent(1, "track.flac"); row["eventType"] = "trackFileImported";
        _historyByEvent = new() { [3] = hasTrackHistory ? [row] : [], [8] = [] };
        (await Service().DeferConfiguredQueueRejectionAsync(arr, 5, _torrent, "media", CancellationToken.None)).Should().Be(released);
        Receipt().QueueRejectionReconciled.Should().Be(released);
    }

    [Theory]
    [InlineData("lidarr", ".flac", ".aif", true)]
    [InlineData("lidarr", ".flac", ".m4b", true)]
    [InlineData("sonarr", ".mkv", ".ogv", true)]
    [InlineData("radarr", ".mkv", ".mk3d", true)]
    [InlineData("sonarr", ".mkv", ".dvr-ms", true)]
    [InlineData("sonarr", ".mkv", ".txt", false)]
    [InlineData("sonarr", ".mkv", ".mk3d", false)]
    [InlineData("lidarr", ".flac", ".txt", false)]
    public async Task HistoryOnlyRequiresEveryAllowedNativeMediaFormat(string type, string first, string second, bool native)
    {
        _config.ArrInstances["Arr"].Type = type;
        _config.ArrInstances["Arr"].Torrent.FileExtensionAllowlist = [first, second];
        AddEpisode("first" + first, [1], 1000);
        AddEpisode("second" + second, [2], 1000);
        _queueClear = true;
        JObject Event(int id, string name)
        {
            var row = ImportEvent(id, name);
            if (type == "lidarr") row["eventType"] = "trackFileImported";
            row["data"]!["droppedPath"] = "/downloads/Pack/" + name;
            return row;
        }
        _history = [Event(1, "first" + first)];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(!native);
        if (!native) return;
        _history.Add(Event(2, "second" + second));
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
    }

    [Theory]
    [InlineData("second.ogv", true, true)]
    [InlineData("second.dvr-ms", true, true)]
    [InlineData("second.txt", true, false)]
    [InlineData("second.ogv", false, false)]
    public async Task ConfirmedPlanRechecksNewlySelectedAllowedNativeMedia(string filename, bool allowed, bool changed)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _config.ArrInstances["Arr"].Torrent.FileExtensionAllowlist = allowed ? [".mkv", Path.GetExtension(filename)] : [".mkv"];
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        AddEpisode(filename, [2], 1000);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default))
            .Should().Be(!changed);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(changed ? ImportRescueOutcome.PayloadChanged : ImportRescueOutcome.Confirmed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalHistoryConfirmationDoesNotOutliveNewlySelectedMedia(bool missingSource)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default, registry: _registry.Object)).Should().BeTrue();
        _files[1].Priority = 1;
        if (missingSource) File.Delete(Path.Combine(_root, "Pack", "first.mkv"));
        (await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default)).Imported.Should().BeFalse();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default, registry: _registry.Object)).Should().BeFalse();
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
    }

    [Fact]
    public async Task NewlySelectedMediaAfterPendingReceiptSettlementIsNotAlreadyImported()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "first.mkv")];
        _queueClear = true;
        Advance(61);
        var selectedAfterSettlement = false;
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            using var observer = OpenDb();
            if (MaintenancePersistence.ReadRaw(observer, PlanKey(_torrent)) is { } raw && ImportPlanReceipt.Parse(raw).State == "confirmed")
            {
                _files[1].Priority = 1;
                selectedAfterSettlement = true;
            }
            return _files;
        });
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
        selectedAfterSettlement.Should().BeTrue();
        Receipt().Files.Should().ContainSingle().Which.State.Should().Be("confirmed");
        (await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default)).Imported.Should().BeFalse();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object)).Should().BeFalse();
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task LegacyUnscopedImportedFlagRequiresFreshPayloadProofWhenConfigured(bool confirmationRequired, bool staleAutoDelete, bool canRemove)
    {
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _config.ArrInstances["Arr"].Torrent.RequireImportConfirmationBeforeRemoval = confirmationRequired;
        _torrent.EndpointBinding = new string('a', 64);
        var library = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = _torrent.Hash, QbitInstance = _torrent.ClientInstanceId, Imported = true };
        TorrentLibraryIdentity.Bind(library, _torrent, _config);
        if (staleAutoDelete) library.AutoDeletePendingAddedOn = _torrent.AddedOn;
        _db.TorrentLibrary.Add(library);
        await _db.SaveChangesAsync();
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object, requireFreshImportClearance: true)).Should().Be(canRemove);
        if (!confirmationRequired) return;
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
        Receipt().State.Should().Be("partial");
        Receipt().Files.Single(file => file.State == "confirmed").OwnedPath.Should().EndWith("/first.mkv");
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged,
            "a worker restart before clearing the old imported flag must recover the same selection change");
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object, requireFreshImportClearance: true)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedNativeRenameDoesNotBecomeAnotherImport(bool additionalMedia)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "first.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var saved = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        File.Move(Path.Combine(_root, "Pack", "first.mkv"), Path.Combine(_root, "Pack", "renamed.mkv"));
        _files[0].Name = "Pack/renamed.mkv";
        _preview[0]["path"] = "/downloads/Pack/renamed.mkv";
        if (additionalMedia) AddEpisode("second.mkv", [2], 1000);
        var status = await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().Be(!additionalMedia);
        if (!additionalMedia) status.SourceHeld.Should().BeTrue();
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(additionalMedia
            ? ImportRescueOutcome.PayloadChanged : ImportRescueOutcome.ConfirmedSourceHeld);
        Advance();
        (await Service().TriggerImportAsync(_torrent, "media")).Deferred.Should().BeTrue();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object)).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(saved);
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedFileCannotBeReplayedWhenAnotherNativeIndexReusesItsOldPath(bool legacyWithoutIndex)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "first.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var receipt = Receipt();
        receipt.Files.Single().NativeFileIndex.Should().Be(_files[0].Index);
        if (legacyWithoutIndex)
        {
            receipt.Files.Single().NativeFileIndex = null;
            MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        }
        var saved = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        var first = Path.Combine(_root, "Pack", "first.mkv");
        var second = Path.Combine(_root, "Pack", "second.mkv");
        var originalStamp = File.GetLastWriteTimeUtc(first);
        File.Move(first, Path.Combine(_root, "Pack", "renamed.mkv"));
        File.Move(second, first);
        File.SetLastWriteTimeUtc(first, originalStamp);
        _files[0].Name = "Pack/renamed.mkv";
        _files[1].Name = "Pack/first.mkv";
        _preview[0]["path"] = "/downloads/Pack/renamed.mkv";
        _preview[1]["path"] = "/downloads/Pack/first.mkv";
        (await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default)).SourceHeld.Should().BeTrue();
        Advance();
        (await Service().TriggerImportAsync(_torrent, "media")).Deferred.Should().BeTrue();
        _posts.Should().ContainSingle();
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(saved);
    }

    [Fact]
    public async Task NativeRenameAfterNewImportClaimPreventsDispatch()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "first.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        AddEpisode("second.mkv", [2], 1000);
        _preview[0]["path"] = "/downloads/Pack/first.mkv";
        _preview[1]["path"] = "/downloads/Pack/second.mkv";
        Advance();
        var renamed = false;
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            using var observer = OpenDb();
            if (!renamed && MaintenancePersistence.ReadRaw(observer, PlanKey(_torrent)) is { } raw
                && ImportPlanReceipt.Parse(raw).State == "pending")
            {
                File.Move(Path.Combine(_root, "Pack", "first.mkv"), Path.Combine(_root, "Pack", "renamed.mkv"));
                _files[0].Name = "Pack/renamed.mkv";
                renamed = true;
            }
            return _files;
        });
        var attempt = await Service().TriggerImportAsync(_torrent, "media");
        if (!renamed && !attempt.Success) { Advance(); attempt = await Service().TriggerImportAsync(_torrent, "media"); }
        renamed.Should().BeTrue("the original path changed only after the durable new claim: " + attempt.Message);
        attempt.Success.Should().BeFalse();
        _posts.Should().ContainSingle();
        Receipt().Files.Should().Contain(file => file.State == "confirmed" && file.OwnedPath.EndsWith("/first.mkv"));
        Receipt().Files.Should().NotContain(file => file.State == "pending");
    }

    [Fact]
    public async Task HistoricallyConfirmedChangedSourceIsNotReplayedWithNewSelectedMedia()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "first.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var priorStamp = Receipt().Files.Single().PayloadStamp;
        var original = Path.Combine(_root, "Pack", "first.mkv");
        File.WriteAllText(original, "new!");
        File.SetLastWriteTimeUtc(original, File.GetLastWriteTimeUtc(original).AddMinutes(1));
        AddEpisode("second.mkv", [2], 1000);
        _preview[0]["path"] = "/downloads/Pack/first.mkv";
        _preview[1]["path"] = "/downloads/Pack/second.mkv";
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
        Advance();
        var attempt = await Service().TriggerImportAsync(_torrent, "media");
        var firstAttempt = attempt.Message;
        if (!attempt.Success) { Advance(); attempt = await Service().TriggerImportAsync(_torrent, "media"); }
        attempt.Success.Should().BeTrue(firstAttempt + "; " + attempt.Message);
        _posts.Should().HaveCount(2);
        ((JArray)_posts.Last()["files"]!).Should().ContainSingle();
        _posts.Last()["files"]![0]!["path"]!.Value<string>().Should().EndWith("/second.mkv");
        var historical = Receipt().Files.Single(file => file.OwnedPath.EndsWith("/first.mkv"));
        historical.State.Should().Be("confirmed");
        historical.PayloadStamp.Should().Be(priorStamp);
        var secondHistory = ImportEvent(2, "second.mkv");
        secondHistory["data"]!["droppedPath"] = "/downloads/Pack/second.mkv";
        _history.Add(secondHistory);
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.ConfirmedSourceHeld);
        Receipt().Files.Should().OnlyContain(file => file.State == "confirmed");
        Receipt().Files.Single(file => file.OwnedPath.EndsWith("/first.mkv")).PayloadStamp.Should().Be(priorStamp);
        _posts.Should().HaveCount(2);
    }

    [Fact]
    public async Task ModernPlanCarriesVerifiedRescueWithoutResubmittingItsChangedNativeSource()
    {
        _config.ArrInstances["Arr"].Type = "radarr";
        _torrent.EndpointBinding = new string('A', 64);
        var first = AddEpisode("first.mkv", [1], 1000);
        var second = AddEpisode("second.mkv", [2], 1000);
        foreach (var (candidate, id, name) in new[] { (first, 10, "first.mkv"), (second, 11, "second.mkv") })
        {
            candidate.Remove("series"); candidate.Remove("episodes");
            candidate["path"] = "/downloads/Pack/" + name;
            candidate["movie"] = new JObject { ["id"] = id };
            _resources["movie/" + id] = new JObject { ["id"] = id, ["qualityProfileId"] = 1, ["movieFileId"] = id == 10 ? 100 : 0, ["hasFile"] = id == 10 };
        }
        _resources["moviefile/100"] = new JObject { ["id"] = 100, ["movieId"] = 10, ["customFormatScore"] = 1000 };
        var source = new FileInfo(Path.Combine(_root, "Pack", "first.mkv"));
        var sourceStamp = source.LastWriteTimeUtc.Ticks;
        var rescue = new ImportRescueReceipt
        {
            AddedOn = _torrent.AddedOn,
            ClientEndpointBinding = _torrent.EndpointBinding,
            Server = ArrActivityTracking.ServerKey(_config.ArrInstances["Arr"]),
            OwnerCategory = "MEDIA",
            Instance = "Arr",
            MovieId = 10,
            Path = "/downloads/Pack/first.mkv",
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath,
            SubmittedAt = _clock.Now.AddMinutes(-5).ToUnixTimeSeconds(),
            Stage = "confirmed",
            NativePathKeys = true,
            Payload = new(0, "/downloads/Pack/first.mkv", source.FullName, _root, source.Length, sourceStamp)
        };
        var rescueKey = ImportReceiptScope.Key(_torrent, rescue.Server, "radarr", "import-rescue");
        MaintenancePersistence.Write(_db, rescueKey, rescue);
        var historicalRaw = MaintenancePersistence.ReadRaw(_db, rescueKey);
        File.WriteAllText(source.FullName, "new!");
        File.SetLastWriteTimeUtc(source.FullName, new DateTime(sourceStamp, DateTimeKind.Utc).AddMinutes(1));
        _queueClear = true;
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
        var result = await Service().TriggerImportAsync(_torrent, "media");
        result.Success.Should().BeTrue(result.Message);
        _posts.Should().ContainSingle();
        ((JArray)_posts.Single()["files"]!).Should().ContainSingle();
        _posts.Single()["files"]![0]!["movieId"]!.Value<int>().Should().Be(11);
        Receipt().Files.Single(file => file.OwnedPath.EndsWith("/first.mkv")).State.Should().Be("confirmed");
        MaintenancePersistence.ReadRaw(_db, rescueKey).Should().Be(historicalRaw);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectTriggerCannotReplayConfirmedMediaAfterNativeRelocation(bool partial)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        if (partial) AddEpisode("second.mkv", [2], 1000);
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(!partial);
        Receipt().Files.Should().Contain(file => file.State == "confirmed");
        var saved = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        _torrent.SavePath = "/relocated";
        _torrent.ContentPath = "/relocated/Pack";
        Advance();
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(saved);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("queue", false)]
    [InlineData("command", false)]
    [InlineData("transport", false)]
    [InlineData("queue", true)]
    [InlineData("command", true)]
    [InlineData("transport", true)]
    public async Task HistoricalImportStatusStaysConfirmedWhileCurrentArrCleanupIsHeld(string scenario, bool internalReceipt)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        if (internalReceipt) (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = internalReceipt ? Receipt().Files.Single().Path : "/downloads/Pack/first.mkv";
        _history = [history];
        if (internalReceipt)
        {
            Advance(61);
            (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        }
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var saved = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        if (scenario == "queue") _queueClear = false;
        if (scenario == "command") _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "started",
            ["body"] = new JObject { ["downloadId"] = _torrent.Hash } }];
        if (scenario == "transport") _failedGetRoute = "queue";
        var status = await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue(); status.SourceHeld.Should().BeTrue();
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.ConfirmedSourceHeld);
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(saved);
        _posts.Should().HaveCount(internalReceipt ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedImportStatusSurvivesMissingOrWrongSizedNativeSource(bool missing)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var saved = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        var source = Path.Combine(_root, "Pack", "first.mkv");
        if (missing) File.Delete(source); else File.WriteAllText(source, "wrong size");
        var status = await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue();
        status.SourceHeld.Should().BeTrue();
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.ConfirmedSourceHeld);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object)).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(saved);
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task OriginalPendingPlanCanSettleAfterNativeCategoryChangesWithoutReplay()
    {
        AddEpisode("first.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _config.ArrInstances["Other"] = new()
        {
            Type = "sonarr",
            Category = "other",
            URI = _config.ArrInstances["Arr"].URI.TrimEnd('/') + "/secondary/",
            APIKey = "fixture-secondary"
        };
        _torrent.Category = "other";
        _history = [ImportEvent(1, "first.mkv")];
        _queueClear = true;
        Advance(61);
        await Service().ReconcileImportRescuesAsync("media");
        Receipt().State.Should().Be("confirmed");
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task ConfirmedPlanCannotSupersedeIndependentArrRescueSourceFence()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var other = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "other",
            URI = _config.ArrInstances["Arr"].URI.TrimEnd('/') + "/secondary/",
            APIKey = "fixture-secondary",
            Torrent = new() { FileExtensionAllowlist = [], FileNameExclusionRegex = [], FolderExclusionRegex = [] }
        };
        _config.ArrInstances["Other"] = other;
        var source = new FileInfo(Path.Combine(_root, "Pack", "first.mkv"));
        var receipt = new ImportRescueReceipt
        {
            AddedOn = _torrent.AddedOn,
            ClientEndpointBinding = _torrent.EndpointBinding,
            Server = ArrActivityTracking.ServerKey(other),
            OwnerCategory = "OTHER",
            Instance = "Other",
            MovieId = 10,
            Path = "/downloads/Pack/first.mkv",
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath,
            SubmittedAt = _clock.Now.ToUnixTimeSeconds(),
            Stage = "confirmed",
            NativePathKeys = true,
            Payload = new(0, "/downloads/Pack/first.mkv", source.FullName, _root, source.Length, source.LastWriteTimeUtc.Ticks)
        };
        var key = ImportReceiptScope.Key(_torrent, receipt.Server, "radarr", "import-rescue");
        MaintenancePersistence.Write(_db, key, receipt);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object)).Should().BeTrue("the independent rescue initially has current native proof");
        receipt.Payload = receipt.Payload with { Modified = receipt.Payload.Modified - TimeSpan.TicksPerSecond };
        MaintenancePersistence.Write(_db, key, receipt);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object)).Should().BeFalse("the modern plan cannot clear a different Arr's native proof fence");
    }

    [Theory]
    [InlineData("remote", true)]
    [InlineData("configured-missing-source", false)]
    [InlineData("configured-wrong-size", false)]
    public async Task ExternalHistoryRetainsNativeProofWithoutFabricatingPhysicalEvidence(string scenario, bool confirmed)
    {
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        if (scenario == "remote")
        {
            _config.TorrentClients["fixture"].Maintenance.PathMappings.Clear();
            _torrent.SavePath = "/not-mounted-" + Guid.NewGuid().ToString("N");
            _torrent.ContentPath = _torrent.SavePath + "/Pack";
        }
        else if (scenario == "configured-missing-source") File.Delete(Path.Combine(_root, "Pack", "first.mkv"));
        else File.WriteAllText(Path.Combine(_root, "Pack", "first.mkv"), "different size");
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = _torrent.ContentPath + "/first.mkv";
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(confirmed);
        if (!confirmed) return;
        Receipt().Files.Single().ExternalNativeOnly.Should().BeTrue();
        Task<bool> CanRemove(bool allowNative) => ArrImportService.ConfirmedImportStillAllowsRemovalAsync(
            _db, _client.Object, _config, _torrent, default, registry: _registry.Object, allowNativeHistoryOnly: allowNative);
        (await CanRemove(false)).Should().BeFalse("native history must not substitute for a local physical source");
        (await CanRemove(true)).Should().BeTrue("the exact complete native file is verified for record/native removal");
        _files[0].Size++;
        (await CanRemove(true)).Should().BeFalse();
        _files[0].Size--;
        _files[1].Priority = 1;
        (await CanRemove(true)).Should().BeFalse();
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("missing", false)]
    [InlineData("wrong-size", false)]
    [InlineData("no-history", false)]
    [InlineData("changed-native", false)]
    public async Task ExternalNativeHistoryRebindsOnlyAfterVerifiedLocalMappingAndFreshHistory(string scenario, bool rebound)
    {
        AddEpisode("first.mkv", [1], 1000);
        _config.TorrentClients["fixture"].Maintenance.PathMappings.Clear();
        _torrent.SavePath = "/not-mounted-" + Guid.NewGuid().ToString("N");
        _torrent.ContentPath = _torrent.SavePath + "/Pack";
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = _torrent.ContentPath + "/first.mkv";
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        Receipt().Files.Single().ExternalNativeOnly.Should().BeTrue();

        _config.TorrentClients["fixture"].Maintenance.PathMappings = [new() { ClientPath = _torrent.SavePath, LocalPath = _root }];
        if (scenario == "missing") File.Delete(Path.Combine(_root, "Pack", "first.mkv"));
        if (scenario == "wrong-size") File.WriteAllText(Path.Combine(_root, "Pack", "first.mkv"), "different size");
        if (scenario == "no-history") _history = [];
        if (scenario == "changed-native") _files[0].Index++;
        var changed = scenario is "changed-native" or "wrong-size";
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(changed
            ? ImportRescueOutcome.Pending : ImportRescueOutcome.Confirmed,
                "an unbound historical receipt cannot turn changed native evidence into another import");
        Receipt().Files.Single().ExternalNativeOnly.Should().Be(!rebound);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default))
            .Should().Be(rebound);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            allowNativeHistoryOnly: true)).Should().Be(!changed);
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task NativeOnlyRefreshCannotUseFormerEndpointHistoryForNewSelection()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        _config.TorrentClients["fixture"].Maintenance.PathMappings.Clear();
        _torrent.SavePath = "/not-mounted-" + Guid.NewGuid().ToString("N");
        _torrent.ContentPath = _torrent.SavePath + "/Pack";
        _queueClear = true;
        _history = [ImportEvent(1, "first.mkv")];
        _history[0]["data"]!["droppedPath"] = _torrent.ContentPath + "/first.mkv";
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var saved = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        var older = Receipt();
        older.Server = new string('C', 64);
        older.ClientEndpointBinding = new string('B', 64);
        var oldKey = ImportReceiptScope.Key(_torrent, older.Server, older.Type, "import-plan");
        MaintenancePersistence.Write(_db, oldKey, older);
        _config.TorrentClients["fixture"].Maintenance.PathMappings = [new() { ClientPath = _torrent.SavePath, LocalPath = _root }];
        var secondHistory = ImportEvent(2, "second.mkv");
        secondHistory["data"]!["droppedPath"] = _torrent.ContentPath + "/second.mkv";
        _history.Add(secondHistory);
        _afterHistoryRead = () => { _files[1].Priority = 1; _afterHistoryRead = null; };
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
        var current = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        current.Should().Be(saved);
        ImportPlanReceipt.Parse(current!).Files.Single().ExternalNativeOnly.Should().BeTrue();
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse("the new selection has no independently attributed import");
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object, allowNativeHistoryOnly: true)).Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task NativeOnlyRefreshCannotRebindConfirmedPathToDifferentIndexDuringHistoryRead()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        _config.TorrentClients["fixture"].Maintenance.PathMappings.Clear();
        _torrent.SavePath = "/not-mounted-" + Guid.NewGuid().ToString("N");
        _torrent.ContentPath = _torrent.SavePath + "/Pack";
        _queueClear = true;
        _history = [ImportEvent(1, "first.mkv")];
        _history[0]["data"]!["droppedPath"] = _torrent.ContentPath + "/first.mkv";
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var saved = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        Receipt().Files.Single().NativeFileIndex.Should().Be(_files[0].Index);
        _config.TorrentClients["fixture"].Maintenance.PathMappings = [new() { ClientPath = _torrent.SavePath, LocalPath = _root }];
        _afterHistoryRead = () =>
        {
            var first = Path.Combine(_root, "Pack", "first.mkv");
            File.Move(first, Path.Combine(_root, "Pack", "renamed.mkv"));
            File.Move(Path.Combine(_root, "Pack", "second.mkv"), first);
            _files[0].Name = "Pack/renamed.mkv";
            _files[0].Priority = 0;
            _files[1].Name = "Pack/first.mkv";
            _files[1].Priority = 1;
            _afterHistoryRead = null;
        };
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(saved);
        (await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default)).Imported.Should().BeFalse();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object, allowNativeHistoryOnly: true)).Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task PreviouslyConfirmedNativeFileIsNotResubmittedWhenAnotherFileIsSelectedAfterMapping()
    {
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        _config.TorrentClients["fixture"].Maintenance.PathMappings.Clear();
        _torrent.SavePath = "/not-mounted-" + Guid.NewGuid().ToString("N");
        _torrent.ContentPath = _torrent.SavePath + "/Pack";
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = _torrent.ContentPath + "/first.mkv";
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        Receipt().Files.Single().ExternalNativeOnly.Should().BeTrue();

        _config.TorrentClients["fixture"].Maintenance.PathMappings = [new() { ClientPath = _torrent.SavePath, LocalPath = _root }];
        _preview[0]["path"] = _torrent.ContentPath + "/first.mkv";
        _preview[1]["path"] = _torrent.ContentPath + "/second.mkv";
        _files[1].Priority = 1;
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
        Advance();
        var attempt = await Service().TriggerImportAsync(_torrent, "media");
        if (!attempt.Success)
        {
            Advance(2); // A newly selected file has a fresh history fence before its first dispatch.
            attempt = await Service().TriggerImportAsync(_torrent, "media");
        }
        attempt.Success.Should().BeTrue(attempt.Message);
        var submitted = (JArray)_posts.Single()["files"]!;
        submitted.Should().ContainSingle();
        submitted.Single()["path"]!.Value<string>().Should().EndWith("/second.mkv");
        Receipt().Files.Single(file => file.OwnedPath.EndsWith("/first.mkv")).State.Should().Be("confirmed");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task NativeContentRemovalNeedsPhysicalProofWhenMappingIsConfigured(bool mappedMissing, bool allowed)
    {
        AddEpisode("first.mkv", [1], 1000);
        _config.TorrentClients["fixture"].Maintenance.PathMappings.Clear();
        _config.TorrentClients["fixture"].Maintenance.RecycleBin.Enabled = false;
        _torrent.SavePath = "/not-mounted-" + Guid.NewGuid().ToString("N");
        _torrent.ContentPath = _torrent.SavePath + "/Pack/first.mkv";
        _torrent.EndpointBinding = new string('a', 64);
        _torrent.IsPrivate = false;
        _torrent.SuperSeeding = false;
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = _torrent.ContentPath;
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        if (mappedMissing)
        {
            _config.TorrentClients["fixture"].Maintenance.PathMappings = [new() { ClientPath = _torrent.SavePath, LocalPath = _root }];
            File.Delete(Path.Combine(_root, "Pack", "first.mkv"));
        }
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(service => service.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentRemovalIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        _client.Setup(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var mapper = new PathMappingService();
        var inventory = new TorrentInventoryService(_registry.Object, _config, mapper, NullLogger<TorrentInventoryService>.Instance);
        if (!mappedMissing)
        {
            var native = await inventory.CollectAsync(new Dictionary<string, InventoryRequirements>
            { ["fixture"] = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.NativeOwnership });
            native.IsComplete.Should().BeTrue(string.Join("; ", native.Diagnostics.Select(item => item.Message)));
            native.Torrents.Should().ContainSingle().Which.FilesComplete.Should().BeTrue();
        }
        using var services = new ServiceCollection().AddScoped<TorrentarrDbContext>(_ => OpenDb())
            .AddSingleton<ISeedingService>(seeding.Object).BuildServiceProvider();
        var deletion = new SafeDeletionService(_registry.Object, inventory, mapper, _config, NullLogger<SafeDeletionService>.Instance,
            services.GetRequiredService<IServiceScopeFactory>());
        var result = await deletion.RemoveObservedTorrentAsync(_torrent, TorrentRemovalIntent.SeedingLimit);
        result.Success.Should().Be(allowed, result.Error);
        if (!allowed)
        {
            result.Deferred.Should().BeTrue();
            result.RemovalDecision!.Blockers.Should().Contain(blocker => blocker.Code == "import.payload-changed");
        }
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordRemovalRechecksExternalSelectionAfterProtectionDecision(bool change)
    {
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        _torrent.EndpointBinding = new string('a', 64);
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        _client.Setup(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(service => service.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentRemovalIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (change) _files[1].Priority = 1;
                return new RemovalDecision([]);
            });
        (await TorrentStateCommands.DeleteRecordAsync(_db, _client.Object, _config, _torrent,
            TorrentStateCommands.Delete, TorrentRemovalIntent.SeedingLimit, seeding.Object, default, _registry.Object)).Should().Be(!change);
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
            change ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task HistoryOnlyRechecksSelectionAfterLateQueueRead()
    {
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        _torrent.EndpointBinding = new string('a', 64);
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        var reads = 0;
        _afterCommandRead = () => { if (++reads == 2) _files[1].Priority = 1; };
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        reads.Should().BeGreaterThanOrEqualTo(2);
        _files[1].Priority.Should().Be(1);
        // The atomic native inventory fence refuses to publish a stale plan.
        // Ordinary processing can evaluate the newly selected files afresh.
        _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.NotApplicable);
        _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task ExternalHistoryMustNotTreatAutomationHeldMediaAsUserDeselection()
    {
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _torrent.EndpointBinding = new string('a', 64);
        _client.Setup(client => client.SetFilePriorityAsync(_torrent.Hash, It.IsAny<int[]>(), 0, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await SharedFileFilterPriorities.ReconcileAsync(_db, _client.Object, _torrent, _files, [_files[1]], () => true,
            _ => Task.FromResult(true), default)).Should().BeTrue();
        _files[1].Priority = 0;
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default)).Should().BeFalse();
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
    }

    [Fact]
    public async Task LidarrHistoryOnlyRequiresSelectedFilesNotAggregateAlbum()
    {
        _config.ArrInstances["Arr"].Type = "lidarr";
        AddEpisode("first.flac", [1], 1000);
        AddEpisode("second.flac", [2], 1000);
        _queueClear = true;
        JObject Event(int id, string path, string eventType = "trackFileImported") => new()
        {
            ["id"] = 1000 + id,
            ["downloadId"] = "download",
            ["eventType"] = eventType,
            ["artistId"] = 10,
            ["albumId"] = 20,
            ["trackId"] = id,
            ["date"] = _clock.Now.ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = path }
        };
        _history = [Event(1, _torrent.ContentPath, "downloadImported")];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        _history = [Event(1, "/downloads/Pack/first.flac")];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        var second = Event(2, "/downloads/Pack/second.flac");
        second["id"] = 1001; _history.Add(second);
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse("duplicate history identifiers cannot prove two files");
        second["id"] = 1002;
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        _reads.Should().Contain("history/since");
    }

    [Theory]
    [InlineData("radarr", "downloadFolderImported", "movieId", "movieId")]
    [InlineData("sonarr", "downloadFolderImported", "episodeId", "seriesId")]
    [InlineData("lidarr", "trackFileImported", "trackId", "artistId")]
    [InlineData("readarr", "bookFileImported", "bookId", "authorId")]
    public void FileHistoryRequiresActualMediaAndExactSource(string type, string eventName, string entity, string parent)
    {
        var operation = new Torrentarr.Infrastructure.Database.Models.ArrActivityOperation
        { Type = type, DownloadId = "download", SubmittedAt = 1 };
        var file = new ImportPlanFile { Path = "/arr/Pack/file", ParentId = type == "radarr" ? 1 : 10, AlbumId = 20, MediaIds = [1] };
        var row = new JObject
        {
            ["id"] = 1,
            ["downloadId"] = "download",
            ["eventType"] = eventName,
            ["date"] = _clock.Now.ToString("O"),
            ["albumId"] = 20,
            [parent] = file.ParentId,
            [entity] = 1,
            ["data"] = new JObject { ["droppedPath"] = file.Path }
        };
        ArrImportService.ConfirmsImportFile(row, operation, file, 1, _clock.Now).Should().BeTrue();
        row["date"] = _clock.Now.AddHours(1).ToString("O");
        ArrImportService.ConfirmsImportFile(row, operation, file, 1, _clock.Now).Should().BeFalse();
        row["date"] = _clock.Now.ToString("O");
        row[entity] = 2;
        ArrImportService.ConfirmsImportFile(row, operation, file, 1, _clock.Now).Should().BeFalse();
        row[entity] = 1;
        row["data"]!["droppedPath"] = "/arr/Pack/other";
        ArrImportService.ConfirmsImportFile(row, operation, file, 1, _clock.Now).Should().BeFalse();
        row["data"] = new JObject();
        ArrImportService.ConfirmsImportFile(row, operation, file, 1, _clock.Now).Should().BeFalse();
    }

    [Fact]
    public void LidarrMultiTrackFileNeedsEachTrackInTheSameAlbumAndArtist()
    {
        var operation = new Torrentarr.Infrastructure.Database.Models.ArrActivityOperation
        { Type = "lidarr", DownloadId = "download", SubmittedAt = 1 };
        var file = new ImportPlanFile { Path = "/arr/Pack/multi.flac", ParentId = 10, AlbumId = 20, MediaIds = [1, 2] };
        var row = ImportEvent(1, "multi.flac"); row["eventType"] = "trackFileImported";
        ArrImportService.ConfirmsImportFile(row, operation, file, 1, _clock.Now).Should().BeTrue();
        ArrImportService.ConfirmsImportFile(row, operation, file, 2, _clock.Now).Should().BeFalse();
        row["trackId"] = 2; row["albumId"] = 21;
        ArrImportService.ConfirmsImportFile(row, operation, file, 2, _clock.Now).Should().BeFalse();
        row["albumId"] = 20; row["artistId"] = 11;
        ArrImportService.ConfirmsImportFile(row, operation, file, 2, _clock.Now).Should().BeFalse();
        row["artistId"] = 10;
        ArrImportService.ConfirmsImportFile(row, operation, file, 2, _clock.Now).Should().BeTrue();
    }

    [Fact]
    public async Task LidarrHistoryOnlyCanConfirmSelectedSingleFileRoot()
    {
        _config.ArrInstances["Arr"].Type = "lidarr";
        AddEpisode("first.flac", [1], 1000);
        _torrent.ContentPath = "/downloads/Pack/first.flac";
        _queueClear = true;
        var row = ImportEvent(1, "first.flac");
        row["eventType"] = "trackFileImported";
        row["data"]!["droppedPath"] = _torrent.ContentPath;
        _history = [row];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
    }

    [Theory]
    [InlineData("media/child", true)]
    [InlineData("media /child", false)]
    public async Task HistoryOnlyRechecksExactNativeCategoryAfterSiblingAwait(string observedCategory, bool confirmed)
    {
        _config.ArrInstances["Arr"].Category = _torrent.Category = "media/child";
        AddEpisode("first.mkv", [1], 1000);
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        _config.TorrentClients["sibling"] = new() { Host = "sibling" };
        var sibling = new Mock<ITorrentClient>();
        var replacement = JObject.FromObject(_torrent).ToObject<TorrentInfo>()!;
        replacement.Category = observedCategory;
        sibling.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>()))
            .Callback(() => _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(replacement))
            .ReturnsAsync((TorrentInfo?)null);
        _registry.Setup(registry => registry.GetClient("sibling")).Returns(sibling.Object);
        (await Service().IsImportedAsync(_torrent, "media/child", DateTimeOffset.UnixEpoch)).Should().Be(confirmed);
    }

    [Theory]
    [InlineData("media/child", true)]
    [InlineData("media /child", false)]
    public async Task ConfirmedImportRequiresExactNativeCategoryAfterFileInventory(string observedCategory, bool confirmed)
    {
        _config.ArrInstances["Arr"].Category = _torrent.Category = "media/child";
        AddEpisode("episode.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media/child")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media/child")).Should().Be(ImportRescueOutcome.Confirmed);
        var observed = JObject.FromObject(_torrent).ToObject<TorrentInfo>()!;
        observed.Category = observedCategory;
        var readInventory = false;
        _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { readInventory = true; return _files; });
        _client.Setup(client => client.GetTorrentAsync("download", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => readInventory ? observed : _torrent);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default)).Should().Be(confirmed);
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task HistoryOnlyRechecksOwnerAfterSiblingAwait()
    {
        AddEpisode("first.mkv", [1], 1000);
        _queueClear = true;
        var history = ImportEvent(1, "first.mkv");
        history["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [history];
        _config.TorrentClients["sibling"] = new() { Host = "sibling" };
        var sibling = new Mock<ITorrentClient>();
        var replacement = new TorrentInfo
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "fixture",
            AddedOn = 2,
            Category = _torrent.Category,
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath
        };
        sibling.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>()))
            .Callback(() => _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(replacement))
            .ReturnsAsync((TorrentInfo?)null);
        _registry.Setup(registry => registry.GetClient("sibling")).Returns(sibling.Object);
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
    }

    [Fact]
    public async Task ReadarrUnscopedHistoryRequiresEverySelectedBookFile()
    {
        _config.ArrInstances["Arr"].Type = "readarr";
        AddEpisode("first.m4b", [1], 1000);
        AddEpisode("second.m4b", [1], 1000);
        _queueClear = true;
        JObject BookHistory(string path) => new()
        {
            ["id"] = 1001,
            ["downloadId"] = "download",
            ["bookId"] = 1,
            ["authorId"] = 10,
            ["eventType"] = "bookFileImported",
            ["date"] = _clock.Now.ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = path }
        };
        _history = [BookHistory(_torrent.ContentPath)];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse("an entity import is not a content-root receipt");
        _history = [BookHistory("/downloads/Pack/first.m4b")];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        var second = BookHistory("/downloads/Pack/second.m4b"); second["id"] = 1002;
        _history.Add(second);
        _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "started",
            ["body"] = new JObject { ["downloadId"] = _torrent.Hash } }];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse("history-only confirmation cannot outlive an active command");
        _commands[0]["status"] = "completed";
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
    }

    [Theory]
    [InlineData("bookFileImported", true, false)]
    [InlineData("3", true, false)]
    [InlineData("downloadImported", false, false)]
    [InlineData("8", false, false)]
    [InlineData("bookFileImported", false, true)]
    public async Task ReadarrImportHistoryConfirmsOnlyExactBookFile(string eventType, bool confirmsFirst, bool missingPath)
    {
        _config.ArrInstances["Arr"].Type = "readarr";
        foreach (var name in new[] { "first.m4b", "second.m4b" })
        {
            var candidate = AddEpisode(name, [1], 1000);
            candidate.Remove("series"); candidate.Remove("episodes");
            candidate["author"] = new JObject { ["id"] = 10 };
            candidate["book"] = new JObject { ["id"] = 1 };
            candidate["foreignEditionId"] = "edition";
        }
        _resources["author/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
        _resources["book/1"] = new JObject { ["id"] = 1, ["authorId"] = 10, ["foreignEditionId"] = "edition", ["statistics"] = new JObject { ["bookFileCount"] = 0 } };
        _resources["edition?bookId=1"] = new JArray(new JObject { ["id"] = 20, ["bookId"] = 1, ["foreignEditionId"] = "edition", ["monitored"] = true });
        _resources["bookfile?bookId=1"] = new JArray();
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        (_posts.Single()["files"] as JArray).Should().HaveCount(2);
        var evidence = ImportEvent(1, "first.m4b");
        evidence.Remove("episodeId"); evidence["bookId"] = 1; evidence["eventType"] = eventType;
        if (missingPath) evidence["data"] = new JObject();
        _history = [evidence]; _queueClear = true; Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        Receipt().Files.Single(file => file.Path.EndsWith("first.m4b")).State.Should().Be(confirmsFirst ? "confirmed" : "pending");
        Receipt().Files.Single(file => file.Path.EndsWith("second.m4b")).State.Should().Be("pending");
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        var first = ImportEvent(1, "first.m4b"); first.Remove("episodeId"); first["bookId"] = 1; first["eventType"] = "bookFileImported";
        var second = ImportEvent(1, "second.m4b"); second.Remove("episodeId"); second["bookId"] = 1; second["eventType"] = "bookFileImported"; second["id"] = 1002;
        _history = [first, second]; Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task CorruptReceiptProtectsPayloadAndCannotBeOverwritten()
    {
        MaintenancePersistence.Write(_db, PlanKey(_torrent), new { State = "pending", Server = (string?)null });
        await Service().TriggerImportAsync(_torrent, "media");
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.RejectedByAllowlist).Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task SourceChangesAfterConfirmationHoldRemovalWithoutErasingHistoricalImport()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        await Service().TriggerImportAsync(_torrent, "media");
        _history = [ImportEvent(1, "episode.mkv")]; _queueClear = true;
        Advance(61);
        await Service().TryRescueImportAsync(_torrent, "media");
        File.WriteAllText(Path.Combine(_root, "Pack", "episode.mkv"), "changed");
        Advance();
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().State.Should().Be("confirmed");
        Receipt().Files.Should().OnlyContain(file => file.State == "confirmed");
        var status = await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue(); status.SourceHeld.Should().BeTrue();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object)).Should().BeFalse();
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task MissingFromPreviewRetainsHistoricalConfirmationWithoutReplay(bool changePayload, bool missingFromInventory)
    {
        var good = AddEpisode("good.mkv", [1], 1000, 900);
        AddEpisode("held.mkv", [2], 1000, 1100);
        await Service().TriggerImportAsync(_torrent, "media");
        _history = [ImportEvent(1, "good.mkv")];
        Advance(61);
        await Service().TryRescueImportAsync(_torrent, "media");
        var original = Receipt().Files.Single(file => file.OwnedPath.EndsWith("/good.mkv"));
        original.State.Should().Be("confirmed");

        good.Remove(); // Real Arr previews may omit an already imported file.
        var payload = Path.Combine(_root, "Pack", "good.mkv");
        if (changePayload)
        {
            File.WriteAllText(payload, "new!");
            File.SetLastWriteTimeUtc(payload, File.GetLastWriteTimeUtc(payload).AddMinutes(1));
        }
        if (missingFromInventory) _files.RemoveAt(0);
        Advance();
        await Service().TriggerImportAsync(_torrent, "media");

        var retained = Receipt().Files.Single(file => file.OwnedPath.EndsWith("/good.mkv"));
        retained.State.Should().Be("confirmed", "source changes must not erase the earlier import or replay it");
        retained.PayloadStamp.Should().Be(original.PayloadStamp);
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Move", true, "moved", true)]
    [InlineData("Auto", true, "moved", true)]
    [InlineData("Auto", true, "source-present", true)]
    [InlineData("Move", true, "new-media-pending", false)]
    [InlineData("Move", true, "new-media-confirmed", true)]
    [InlineData("Auto", true, "sidecar", true)]
    [InlineData("Move", true, "excluded-media", true)]
    [InlineData("Move", true, "targeted-command", true)]
    [InlineData("Auto", true, "reported-copy", false)]
    [InlineData("Copy", true, "moved", false)]
    [InlineData("Move", false, "moved", false)]
    [InlineData("Move", true, "failed-command", false)]
    [InlineData("Move", true, "missing-command", false)]
    [InlineData("Move", true, "legacy-receipt", false)]
    [InlineData("Move", true, "wrong-history", false)]
    [InlineData("Move", true, "stale-history", false)]
    [InlineData("Move", true, "same-second-stale", false)]
    [InlineData("Move", true, "same-second-fresh", true)]
    [InlineData("Move", true, "changed-mapping", false)]
    [InlineData("Move", true, "replacement-source", false)]
    public async Task ReconcileAuthorizedMoveOnlyFromVerifiedCommandHistoryAndSourceEvidence(
        string mode, bool clearance, string outcome, bool confirmed)
    {
        AddEpisode("episode.mkv", [1], 1000);
        var arr = _config.ArrInstances["Arr"];
        arr.ImportMode = mode;
        arr.Torrent.RescueBlockedImports = false;
        if (outcome == "excluded-media")
        {
            arr.Torrent.FileNameExclusionRegex = ["excluded"];
            AddEpisode("excluded.mkv", [2], 1000);
        }
        if (outcome is "new-media-pending" or "new-media-confirmed")
        {
            AddEpisode("selected-later.mkv", [2], 1000);
            _files[1].Priority = 0;
        }
        if (outcome == "sidecar")
        {
            // Keep the native torrent multi-file from dispatch; the later extra sidecar changes only the vector.
            _files.Add(new() { Name = "Pack/existing.nfo", Index = _files.Count, Size = 4, Progress = 1, Priority = 0 });
        }
        // A source-moving import needs a current registered native endpoint and physically proven layout.
        _torrent.ReportedDownloadPath = "";
        if (_files.Count == 1) _torrent.ContentPath = "/downloads/Pack/episode.mkv";
        var advanceOnFileRead = false;
        using var registered = new RegisteredTorrentClient(new PayloadCheckEndpoint(_torrent, () =>
        {
            if (advanceOnFileRead) Advance(2);
            return _files;
        }));
        _torrent.EndpointBinding = registered.EndpointBinding;
        _registry.Setup(registry => registry.GetClient("fixture")).Returns(registered);
        _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = registered });
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(service => service.HnrAllowsDeleteAsync(_torrent, "import source preservation", It.IsAny<CancellationToken>()))
            .ReturnsAsync(clearance);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db,
            clock: _clock, seedingService: seeding.Object);
        (await service.TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        var sentMode = clearance ? mode : "Copy";
        _posts.Single()["importMode"]!.Value<string>().Should().Be(sentMode);
        if (outcome == "legacy-receipt")
        {
            var legacy = Receipt();
            legacy.Files.Single().DispatchMode = null;
            legacy.Files.Single().MoveSourceScope = null;
            MaintenancePersistence.Write(_db, PlanKey(_torrent), legacy);
        }
        var started = outcome.StartsWith("same-second", StringComparison.Ordinal)
            ? DateTimeOffset.FromUnixTimeSeconds(_clock.Now.ToUnixTimeSeconds()).AddMilliseconds(500) : _clock.Now;
        var source = Path.Combine(_root, "Pack", "episode.mkv");
        var savedModified = File.GetLastWriteTimeUtc(source);
        var library = Directory.CreateDirectory(Path.Combine(_root, "library-fixture"));
        if (outcome != "source-present")
            File.Move(source, Path.Combine(library.FullName, "episode.mkv"));
        if (outcome == "replacement-source") File.WriteAllText(source, "unrelated replacement");
        if (outcome == "changed-mapping")
            _config.TorrentClients["fixture"].Maintenance.PathMappings[0].LocalPath =
                Directory.CreateDirectory(Path.Combine(_root, "unrelated-mount-fixture")).FullName;
        if (outcome != "source-present")
        {
            _files[0].Progress = 0;
            _torrent.Progress = 0;
            _torrent.AmountLeft = 4;
            _torrent.State = "missingFiles";
        }
        Advance(2);
        var imported = ImportEvent(1, outcome == "wrong-history" ? "different.mkv" : "episode.mkv");
        imported["data"]!["importedPath"] = "/library-fixture/episode.mkv";
        if (outcome == "reported-copy") imported["data"]!["importMode"] = "copy";
        if (outcome == "stale-history") imported["date"] = _clock.Now.AddSeconds(-3).ToString("O");
        if (outcome is "same-second-stale" or "same-second-fresh")
            imported["date"] = started.AddMilliseconds(outcome == "same-second-stale" ? -250 : 250).ToString("O");
        _history = [imported];
        var command = new JObject
        {
            ["id"] = 42,
            ["name"] = "ManualImport",
            ["status"] = outcome == "failed-command" ? "failed" : "completed",
            ["result"] = outcome == "failed-command" ? "unsuccessful" : "successful",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(Receipt().Files.First(file => file.SubmittedAt > 0).SubmittedAt).ToString("O"),
            ["started"] = started.ToString("O"),
            ["ended"] = _clock.Now.ToString("O"),
            ["body"] = _posts.Single().DeepClone()
        };
        _commands = outcome is "missing-command" or "targeted-command" ? [] : [command];
        if (outcome == "targeted-command") _resources["command/42"] = command;
        _queueClear = true;
        arr.ImportMode = "Copy"; // Reconciliation may use only the persisted dispatch mode, not today's setting.
        if (outcome == "new-media-pending")
        {
            _files[1].Priority = 1;
            advanceOnFileRead = true;
            _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => { Advance(2); return _files; });
        }
        if (outcome == "sidecar") AddEpisode("extra.txt", [2], 1000);
        Advance(61);
        using var restarted = OpenDb();

        (await Service(restarted).TryRescueImportAsync(_torrent, "media")).Should()
            .Be(confirmed ? ImportRescueOutcome.Confirmed
                : outcome == "new-media-pending" ? ImportRescueOutcome.PayloadChanged : ImportRescueOutcome.Pending);
        Receipt().State.Should().Be(confirmed ? "confirmed" : outcome == "new-media-pending" ? "partial" : "pending");
        if (outcome == "new-media-pending")
        {
            Receipt().Files.Should().Contain(file => file.MoveSourceConfirmed && file.State == "confirmed");
            Receipt().Files.Should().Contain(file => file.OwnedPath.EndsWith("/selected-later.mkv")
                && file.State == "blocked" && file.HistoryNotBefore > _clock.Now.ToUnixTimeSeconds());
            (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        }
        _posts.Should().ContainSingle();
        if (confirmed)
        {
            (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object,
                _config, _torrent, default)).Should().BeTrue();
            _config.Settings.Tagless = true;
            var libraryRow = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = _torrent.Hash, QbitInstance = "fixture" };
            TorrentLibraryIdentity.Bind(libraryRow, _torrent, _config);
            restarted.TorrentLibrary.Add(libraryRow);
            await restarted.SaveChangesAsync();
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, restarted, _config,
                Mock.Of<ITorrentCacheService>(), importService: Service(restarted));
            await processor.ProcessTorrentsAsync("media");
            (await restarted.TorrentLibrary.AsNoTracking().SingleAsync()).Imported.Should().BeTrue();

            if (outcome == "excluded-media")
            {
                arr.Torrent.FileNameExclusionRegex = [];
                (await Service(restarted).TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
                (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object,
                    _config, _torrent, default)).Should().BeFalse();
            }
            if (outcome == "new-media-confirmed")
            {
                _files[1].Priority = 1;
                (await Service(restarted).TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
                (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
                (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object,
                    _config, _torrent, default)).Should().BeFalse();
            }
            if (outcome is not ("source-present" or "new-media-confirmed" or "excluded-media" or "sidecar"))
            {
                File.WriteAllText(source, "new!");
                File.SetLastWriteTimeUtc(source, savedModified);
                _files[0].Progress = 1;
                _torrent.Progress = 1;
                _torrent.AmountLeft = 0;
                _torrent.State = "uploading";
                var status = await Service(restarted).ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
                status.Imported.Should().BeTrue("the original completed Arr move remains historical fact");
                status.SourceHeld.Should().BeTrue("a reappearing native source does not prove removal eligibility");
                (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object,
                    _config, _torrent, default)).Should().BeFalse();
                _queueClear = false;
                Advance();
                (await Service(restarted).TriggerImportAsync(_torrent, "media")).Deferred.Should().BeTrue();
                Receipt().Files.Single().MoveSourceConfirmed.Should().BeTrue("retain the original confirmed move evidence");
                Receipt().Files.Single().State.Should().Be("confirmed");
            }
            _posts.Should().ContainSingle();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConfirmationBeforePreflightRequiresCurrentReceiptPayload(bool previouslyConfirmed, bool unavailable)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        if (previouslyConfirmed)
            (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var key = PlanKey(_torrent);
        string Saved() => _db.MaintenanceState.AsNoTracking().Single(row => row.Key == key).Data;
        var before = Saved();
        if (unavailable)
            _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("fixture read unavailable"));
        else
        {
            var payload = Path.Combine(_root, "Pack", "episode.mkv");
            File.WriteAllText(payload, "new!");
            File.SetLastWriteTimeUtc(payload, File.GetLastWriteTimeUtc(payload).AddMinutes(1));
        }

        // Exercise the same public checks used by TorrentProcessor finalization, without rescanning preflight.
        using var restarted = OpenDb();
        (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(previouslyConfirmed,
            "verified historical confirmation is independent of current native source safety");
        (await Service(restarted).TryRescueImportAsync(_torrent, "media")).Should().Be(
            previouslyConfirmed ? ImportRescueOutcome.ConfirmedSourceHeld : ImportRescueOutcome.Pending);
        if (previouslyConfirmed)
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object,
                _config, _torrent, default)).Should().BeFalse();
        Saved().Should().Be(before);
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialExternalHistoryConfirmationMustNotCommitAgainstStalePublication(bool changed)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        AddDownloadClientRoute("Torrent client", "fixture");
        _resources["remotepathmapping"] = new JArray();
        _queueClear = true;
        var first = ImportEvent(1, "first.mkv");
        first["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [first];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        Receipt().State.Should().Be("partial");
        Receipt().Files.Single(file => file.State == "confirmed").MediaIds.Should().Equal(1);
        string Stored() => _db.MaintenanceState.AsNoTracking().Single(row => row.Key == PlanKey(_torrent)).Data;
        var before = Stored();
        var second = ImportEvent(2, "second.mkv");
        second["data"]!["droppedPath"] = "/downloads/Pack/second.mkv";
        _history.Add(second);
        var path = Path.Combine(_root, "config.toml");
        var published = Path.Combine(_root, "active-config.json");
        _config.BindPublicationPath(path);
        File.WriteAllText(published, "{\"Revision\":" + _config.Revision + "}");
        if (changed) _afterHistoryRead = () => File.WriteAllText(published, "{\"Revision\":" + (_config.Revision + 1) + "}");
        using var restarted = OpenDb();
        var issues = new Mock<IOperationalIssueReporter>();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object,
            restarted, issues: issues.Object, clock: _clock);
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(!changed);
        if (changed) Stored().Should().Be(before);
        else Receipt().State.Should().Be("confirmed");
        issues.Verify(reporter => reporter.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()), Times.Never());
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task ExternalHistoryCannotConfirmChangedFileInPartialReceiptBeforePreflight()
    {
        AddEpisode("first.mkv", [1], 1000, 900);
        AddEpisode("second.mkv", [2], 1000, 1100);
        await Service().TriggerImportAsync(_torrent, "media");
        _history = [ImportEvent(1, "first.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.NotApplicable);
        Receipt().State.Should().Be("partial");

        var payload = Path.Combine(_root, "Pack", "first.mkv");
        File.WriteAllText(payload, "new!");
        File.SetLastWriteTimeUtc(payload, File.GetLastWriteTimeUtc(payload).AddMinutes(1));
        _history = [ImportEvent(1, "first.mkv"), ImportEvent(2, "second.mkv")];

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        Receipt().State.Should().Be("partial");
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData("v4.2.5", true)]
    [InlineData("v4.3.0", false)]
    [InlineData("unknown", false)]
    public async Task LegacyUnwantedOwnedPriorityCannotHideNewlyAllowedImportMedia(string version, bool verified)
    {
        _torrent.EndpointBinding = new string('A', 64);
        _client.SetupGet(client => client.Identity).Returns(new TorrentClientIdentity("fixture", "qbittorrent"));
        _client.Setup(client => client.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(version);
        AddEpisode("episode.mkv", [1], 1000);
        AddEpisode("excluded.mkv", [2], 1000);
        var arr = _config.ArrInstances["Arr"];
        var filterPath = Path.Combine(_root, "reviewed.txt");
        _config.Settings.SharedFileFilters = [new() { Name = "reviewed", Source = "reviewed.txt" }];
        arr.Torrent.SharedFileFilters = ["reviewed"];
        using var filterStore = new SharedFilterStoreFixture();
        using var shared = new SharedFileFilterService(_config, Mock.Of<IOperationalIssueReporter>(), NullLogger<SharedFileFilterService>.Instance, filterStore.Scopes);
        await File.WriteAllTextAsync(filterPath, @"^Pack/excluded\.mkv$");
        await shared.RefreshAsync(default, _root);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, sharedFilters: shared, clock: _clock);
        (await service.TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _client.Setup(client => client.SetFilePriorityAsync(_torrent.Hash, It.IsAny<int[]>(), 0, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        (await SharedFileFilterPriorities.ReconcileAsync(_db, _client.Object, _torrent, _files, [_files[1]], () => true,
            _ => Task.FromResult(true), default)).Should().BeTrue();
        _files[1].Priority = 0;
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);

        var unwanted = Path.Combine(_root, "Pack", ".unwanted");
        Directory.CreateDirectory(unwanted);
        File.Move(Path.Combine(_root, "Pack", "excluded.mkv"), Path.Combine(unwanted, "excluded.mkv"));
        _files[1].Name = "Pack/.unwanted/excluded.mkv";
        Task<bool> CanRemove() => ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default, shared);
        (await CanRemove()).Should().Be(verified);

        await File.WriteAllTextAsync(filterPath, "# rule removed");
        await shared.RefreshAsync(default, _root);
        (await CanRemove()).Should().BeFalse("Torrentarr-owned ignored media is newly eligible and must not be treated as user deselection");
        SharedFileFilterPriorities.Read(_db, _torrent).Entries.Should().ContainSingle();
    }

    [Theory]
    [InlineData("local")]
    [InlineData("shared")]
    [InlineData("shared-owned-priority")]
    public async Task CurrentFilterPolicyRechecksPreviouslyExcludedMediaBeforeConfirmationOrRemoval(string policy)
    {
        AddEpisode("episode.mkv", [1], 1000);
        AddEpisode("excluded.mkv", [2], 1000);
        var arr = _config.ArrInstances["Arr"];
        var filterPath = Path.Combine(_root, "reviewed.txt");
        using var filterStore = new SharedFilterStoreFixture();
        using var shared = new SharedFileFilterService(_config, Mock.Of<IOperationalIssueReporter>(),
            NullLogger<SharedFileFilterService>.Instance, filterStore.Scopes);
        if (policy == "local")
            arr.Torrent.FileNameExclusionRegex = ["excluded"];
        else
        {
            _config.Settings.SharedFileFilters = [new() { Name = "reviewed", Source = "reviewed.txt" }];
            arr.Torrent.SharedFileFilters = ["reviewed"];
            await File.WriteAllTextAsync(filterPath, "excluded");
            await shared.RefreshAsync(default, _root);
        }
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db,
            sharedFilters: shared, clock: _clock);
        (await service.TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        if (policy == "shared-owned-priority")
        {
            _client.Setup(client => client.SetFilePriorityAsync(_torrent.Hash, It.IsAny<int[]>(), 0, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            (await SharedFileFilterPriorities.ReconcileAsync(_db, _client.Object, _torrent, _files, [_files[1]], () => true,
                _ => Task.FromResult(true), default))
                .Should().BeTrue();
            _files[1].Priority = 0;
        }
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        Task<bool> CanRemove(SharedFileFilterService? provider) => ArrImportService.ConfirmedImportStillAllowsRemovalAsync(
            _db, _client.Object, _config, _torrent, default, provider);
        (await CanRemove(shared)).Should().BeTrue();
        if (policy != "local") (await CanRemove(null)).Should().BeFalse("unavailable shared policy cannot validate an exclusion");
        if (policy == "shared")
        {
            _files[1].Priority = 0;
            (await CanRemove(null)).Should().BeTrue("the user deselected this file and no unplanned media is selected");
            _files[1].Priority = 1;
        }
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        if (policy == "local") arr.Torrent.FileNameExclusionRegex = [];
        else
        {
            await File.WriteAllTextAsync(filterPath, "unrelated");
            await shared.RefreshAsync(default, _root);
        }
        (await service.TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.PayloadChanged);
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        (await CanRemove(shared)).Should().BeFalse();
        _posts.Should().ContainSingle();
        Receipt().Files.Should().ContainSingle().Which.OwnedPath.Should().EndWith("/episode.mkv");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalRemovalDoesNotTrustReceiptFromOldOrAmbiguousArrOwner(bool competingOwner)
    {
        AddEpisode("episode.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        Task<bool> CanRemove() => ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default);
        (await CanRemove()).Should().BeTrue();
        if (competingOwner)
            _config.ArrInstances["Competing"] = new() { Category = "media", Type = "sonarr", URI = _listener.Prefixes.Single() };
        else _config.ArrInstances["Arr"].URI = _listener.Prefixes.Single() + "replacement/";
        (await CanRemove()).Should().BeFalse();
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task FinalRemovalProofRequiresUnchangedReceiptAfterFileRead()
    {
        AddEpisode("episode.mkv", [1], 1000);
        await Service().TriggerImportAsync(_torrent, "media");
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var receipt = Receipt();
        receipt.CheckedAt++;
        _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                using var writer = OpenDb();
                MaintenancePersistence.Write(writer, PlanKey(_torrent), receipt);
                return _files;
            });

        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object,
            _config, _torrent, default)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessorDoesNotFinalizeChangedReceiptBeforePreflight(bool changed)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        await Service().TriggerImportAsync(_torrent, "media");
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        _config.Settings.Tagless = true;
        _torrent.State = "stoppedUP"; // The processor checks IsImportedAsync before rescue/preflight on this path.
        var libraryRow = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
        {
            Hash = _torrent.Hash,
            Category = "media",
            ArrInstance = "Arr",
            QbitInstance = "fixture",
            TorrentAddedOn = _torrent.AddedOn,
            ImportSubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        TorrentLibraryIdentity.Bind(libraryRow, _torrent, _config); _db.TorrentLibrary.Add(libraryRow);
        await _db.SaveChangesAsync();

        if (changed)
        {
            var payload = Path.Combine(_root, "Pack", "episode.mkv");
            File.WriteAllText(payload, "new!");
            File.SetLastWriteTimeUtc(payload, File.GetLastWriteTimeUtc(payload).AddMinutes(1));
        }

        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, _db, _config,
            Mock.Of<ITorrentCacheService>(), importService: Service());
        await processor.ProcessTorrentsAsync("media");

        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object,
            _config, _torrent, default)).Should().Be(!changed);
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).Imported.Should().BeTrue("the previously verified Arr import remains historical fact");
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("replaced-during-inventory")]
    public async Task ProcessorPreservesConfirmedImportWhileNativeSourceEvidenceIsHeld(string observation)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        using var restarted = OpenDb();
        _config.Settings.Tagless = true;
        _config.ArrInstances["Arr"].Torrent.AutoDelete = true;
        var libraryRow = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
        {
            Hash = _torrent.Hash,
            Category = "media",
            ArrInstance = "Arr",
            QbitInstance = "fixture",
            TorrentAddedOn = _torrent.AddedOn,
            Imported = true,
            AutoDeletePendingAddedOn = _torrent.AddedOn
        };
        TorrentLibraryIdentity.Bind(libraryRow, _torrent, _config); restarted.TorrentLibrary.Add(libraryRow);
        await restarted.SaveChangesAsync();

        var source = Path.Combine(_root, "Pack", "episode.mkv");
        if (observation == "missing")
            File.Delete(source);
        else
        {
            File.WriteAllText(source, "new!");
            File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddMinutes(1));
        }
        if (observation == "replaced-during-inventory")
        {
            var readInventory = false;
            _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => { readInventory = true; return _files; });
            var replacement = new TorrentInfo
            {
                Hash = _torrent.Hash,
                AddedOn = _torrent.AddedOn + 1,
                EndpointBinding = _torrent.EndpointBinding,
                ClientInstanceId = _torrent.ClientInstanceId,
                Category = _torrent.Category,
                ContentPath = _torrent.ContentPath,
                SavePath = _torrent.SavePath
            };
            _client.Setup(client => client.GetTorrentAsync("download", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => readInventory ? replacement : _torrent);
        }

        Advance();
        if (observation == "changed") _queueClear = false; // Queue supplies the Arr-side mount alias.
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, restarted, _config,
            Mock.Of<ITorrentCacheService>(), importService: Service(restarted));
        await processor.ProcessTorrentsAsync("media");

        var imported = await restarted.TorrentLibrary.AsNoTracking().SingleAsync();
        imported.Imported.Should().BeTrue("the verified historical receipt must not be replayed");
        imported.AutoDeletePendingAddedOn.Should().Be(_torrent.AddedOn, "retain configured cleanup intent while native evidence is held");
        Receipt().Files.Single().State.Should().Be("confirmed");
        var status = await Service(restarted).ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue(); status.SourceHeld.Should().BeTrue();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object,
            _config, _torrent, default)).Should().BeFalse();
        _posts.Should().ContainSingle();
        if (observation == "changed")
        {
            Advance();
            await processor.ProcessTorrentsAsync("media");
            Receipt().Files.Single().State.Should().Be("confirmed");
            _posts.Should().ContainSingle();
        }
    }

    [Fact]
    public async Task HistoricalImportDoesNotReconfirmOrReplayChangedNativeSourceAtTheSamePath()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        await Service().TriggerImportAsync(_torrent, "media");
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var originalStamp = Receipt().Files.Single().PayloadStamp;
        _preview.Clear();
        var payload = Path.Combine(_root, "Pack", "episode.mkv");
        File.WriteAllText(payload, "new!");
        File.SetLastWriteTimeUtc(payload, File.GetLastWriteTimeUtc(payload).AddMinutes(1));
        Advance();
        await Service().TriggerImportAsync(_torrent, "media");
        var status = await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue(); status.SourceHeld.Should().BeTrue();
        Receipt().State.Should().Be("confirmed");
        Receipt().Files.Single().PayloadStamp.Should().Be(originalStamp);
        Advance(2);
        var newer = ImportEvent(1, "episode.mkv");
        newer["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        _history = [newer];
        status = await Service().ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue(); status.SourceHeld.Should().BeTrue("a later history row alone does not establish native source integrity");
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
            registry: _registry.Object)).Should().BeFalse();
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task HistoricalImportIsNotReplayedAfterNativeSourceStampChangeAcrossRestart()
    {
        _torrent.EndpointBinding = new string('A', 64);
        _config.Settings.Tagless = true;
        AddEpisode("episode.mkv", [1], 1000);
        _db.TorrentLibrary.Add(new() { Hash = _torrent.Hash, Category = "media", ArrInstance = "Arr", QbitInstance = "fixture", TorrentAddedOn = 1 });
        await _db.SaveChangesAsync();
        TorrentProcessor Processor(TorrentarrDbContext db) => new(NullLogger<TorrentProcessor>.Instance, _registry.Object, db, _config,
            Mock.Of<ITorrentCacheService>(), importService: Service(db));
        await Processor(_db).ImportTorrentAsync(_torrent.Hash, _torrent.ClientInstanceId);
        _posts.Should().ContainSingle();
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        var stamp = Receipt().Files.Single().PayloadStamp;
        var payload = Path.Combine(_root, "Pack", "episode.mkv");
        File.WriteAllText(payload, "new!");
        File.SetLastWriteTimeUtc(payload, File.GetLastWriteTimeUtc(payload).AddMinutes(1));
        Advance();
        await Processor(_db).ImportTorrentAsync(_torrent.Hash, _torrent.ClientInstanceId);
        await Processor(_db).ProcessTorrentsAsync("media");
        _posts.Should().ContainSingle();
        Receipt().Files.Single().State.Should().Be("confirmed");
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).Imported.Should().BeTrue();
        using var restarted = OpenDb();
        Advance();
        await Processor(restarted).ImportTorrentAsync(_torrent.Hash, _torrent.ClientInstanceId);
        var status = await Service(restarted).ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue(); status.SourceHeld.Should().BeTrue();
        Receipt().Files.Single().PayloadStamp.Should().Be(stamp);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object,
            _config, _torrent, default, registry: _registry.Object)).Should().BeFalse();
        _posts.Should().ContainSingle();
    }

    private static JArray DownloadClientRoute(string label, string host) => new(new JObject
    {
        ["id"] = 19,
        ["name"] = label,
        ["implementation"] = "QBittorrent",
        ["fields"] = new JArray(
            new JObject { ["name"] = "host", ["value"] = host },
            new JObject { ["name"] = "port", ["value"] = new TorrentClientInstanceConfig().Port },
            new JObject { ["name"] = "useSsl", ["value"] = false })
    });

    private void AddDownloadClientRoute(string label, string host, bool sameHashCopy = false)
    {
        _resources["downloadclient"] = DownloadClientRoute(label, host);
        _config.TorrentClients["other"] = new() { Host = "other" };
        var other = new Mock<ITorrentClient>();
        var sibling = sameHashCopy ? new TorrentInfo
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "other",
            AddedOn = 2,
            SavePath = "/other",
            ContentPath = "/other/Pack",
            Category = "independent"
        } : null;
        other.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sibling == null ? [] : [sibling]);
        other.Setup(client => client.GetTorrentAsync("download", It.IsAny<CancellationToken>())).ReturnsAsync(sibling);
        _registry.Setup(registry => registry.GetClient("other")).Returns(other.Object);
    }

    private static JObject QueueRow(int id, string output, string? client = null, string? state = null) =>
        new() { ["id"] = id, ["downloadId"] = "download", ["outputPath"] = output, ["downloadClient"] = client, ["trackedDownloadState"] = state };

    [Theory]
    [InlineData("other", true)]
    [InlineData("unknown", false)]
    public async Task PreflightIgnoresOnlyPositivelyIndependentQueueRows(string routeHost, bool accepted)
    {
        AddEpisode("episode.mkv", [1], 1000);
        AddDownloadClientRoute("Other client", routeHost);
        _queueRows = [QueueRow(5, "/arr/Pack"), QueueRow(6, "/different/Pack", "Other client", "importing")];

        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().Be(accepted);
        _posts.Should().HaveCount(accepted ? 1 : 0);
    }

    [Theory]
    [InlineData("Other client", true)]
    [InlineData("unrecognized", false)]
    [InlineData(null, false)]
    public async Task ImportConfirmationIgnoresOnlyVerifiedIndependentSameHashRows(string? label, bool confirmed)
    {
        AddEpisode("episode.mkv", [1], 1000);
        await Service().TriggerImportAsync(_torrent, "media");
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        AddDownloadClientRoute("Other client", "other", sameHashCopy: true);
        _queueRows = [QueueRow(6, "/other/Pack", label, "importing")];

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(confirmed);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should()
            .Be(confirmed ? ImportRescueOutcome.Confirmed : ImportRescueOutcome.Pending);
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData("confirmed", "matching-queue")]
    [InlineData("confirmed", "active-command")]
    [InlineData("confirmed", "unknown-command")]
    [InlineData("confirmed", "clear")]
    [InlineData("history-only", "matching-queue")]
    [InlineData("history-only", "active-command")]
    [InlineData("history-only", "clear")]
    [InlineData("history-only", "readded")]
    [InlineData("history-only", "excluded")]
    [InlineData("history-only", "counter-reset")]
    [InlineData("history-only", "ratio-reset")]
    [InlineData("history-only", "unknown-seed")]
    [InlineData("history-only", "legacy-seed")]
    [InlineData("history-only", "legacy-wrong-identity")]
    public async Task RecordDeletionRechecksCurrentArrImportClearance(string proof, string change)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _torrent.Ratio = 1.5;
        _torrent.SeedingTime = 600;
        if (proof == "confirmed")
        {
            (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
            _history = [ImportEvent(1, "episode.mkv")];
            _queueClear = true;
            Advance(61);
            (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        }
        else
        {
            _queueClear = true;
            _history = [ImportEvent(1, "episode.mkv")];
            _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
        }

        if (change == "matching-queue")
            _queueRows = [QueueRow(88, "/downloads/Pack", state: "importing")];
        else if (change == "active-command" || change == "unknown-command")
        {
            _commands = [new JObject { ["id"] = 42, ["status"] = "started", ["name"] = "ManualImport",
                ["body"] = new JObject { ["name"] = "ManualImport", ["downloadId"] = change == "active-command" ? _torrent.Hash : null } }];
        }

        if (change is "readded" or "excluded" or "counter-reset" or "ratio-reset"
            or "unknown-seed" or "legacy-seed" or "legacy-wrong-identity")
        {
            var current = JObject.FromObject(_torrent).ToObject<TorrentInfo>()!;
            if (change == "readded") current.AddedOn++;
            if (change == "excluded") current.Tags = TorrentTags.Ignored;
            if (change == "counter-reset") current.SeedingTime--;
            if (change == "ratio-reset") current.Ratio -= .1;
            if (change is "unknown-seed" or "legacy-seed" or "legacy-wrong-identity") current.SeedingTime = -1;
            if (change is "legacy-seed" or "legacy-wrong-identity")
                _client.Setup(client => client.GetTorrentPropertiesAsync(_torrent.Hash, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new TorrentPropertiesRecord { AdditionDate = _torrent.AddedOn + (change == "legacy-wrong-identity" ? 1 : 0), SeedingTime = 601 });
            _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(current);
        }
        using var restarted = OpenDb();
        _client.Setup(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var expected = change is "clear" or "legacy-seed";
        var removalSeeding = new Mock<ISeedingService>();
        removalSeeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentRemovalIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        (await TorrentStateCommands.DeleteRecordAsync(restarted, _client.Object, _config, _torrent,
            TorrentStateCommands.Delete, TorrentRemovalIntent.SeedingLimit, removalSeeding.Object, default, _registry.Object)).Should().Be(expected);
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
            expected ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("same-route", false)]
    [InlineData("different-route", true)]
    [InlineData("different-route-unrelated-command", true)]
    [InlineData("different-route-ambiguous-command", false)]
    [InlineData("unknown-route", false)]
    [InlineData("partial-route-map", false)]
    [InlineData("unnamed-route", false)]
    [InlineData("active-command", false)]
    [InlineData("anonymous-command", false)]
    [InlineData("queue-unavailable", false)]
    [InlineData("clear", true)]
    [InlineData("placeholder", true)]
    [InlineData("example-placeholder", true)]
    [InlineData("unowned-category", false)]
    public async Task OrdinaryRecordRemovalRequiresFreshSecondaryArrClearance(string scenario, bool allowed)
    {
        _queueClear = true;
        await using var secondary = new ImportPreflightTests();
        var secondaryArr = secondary._config.ArrInstances["Arr"];
        secondaryArr.Type = "radarr";
        secondaryArr.Category = "another-category";
        secondaryArr.Managed = false;
        secondaryArr.SearchOnly = true;
        secondaryArr.APIKey = scenario switch
        {
            "placeholder" => "CHANGE_ME",
            "example-placeholder" => "your-radarr-api-key",
            _ => "secondary-fixture"
        };
        _config.ArrInstances["Secondary"] = secondaryArr;
        _config.TorrentClients["other"] = new() { Host = "other" };
        secondary._queueClear = true;
        if (scenario == "unowned-category") _torrent.Category = "standalone";
        if (scenario is "same-route" or "different-route" or "unknown-route" or "unnamed-route" or "unowned-category" or "partial-route-map"
            or "different-route-unrelated-command" or "different-route-ambiguous-command")
        {
            var independent = scenario.StartsWith("different-route", StringComparison.Ordinal) || scenario == "partial-route-map";
            secondary.AddDownloadClientRoute("Named client", independent ? "other" : scenario == "unknown-route" ? "unverified" : "fixture");
            secondary._queueRows = [QueueRow(88, "/downloads/Pack", scenario == "unnamed-route" ? null : "Named client", "importing")];
            if (scenario == "partial-route-map")
                secondary._queueRows.Add(QueueRow(89, "/downloads/Pack", "Unknown client", "importing"));
        }
        if (scenario is "active-command" or "anonymous-command" or "different-route-unrelated-command" or "different-route-ambiguous-command")
            secondary._commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "started",
                ["body"] = new JObject { ["name"] = "ManualImport", ["downloadId"] = scenario == "different-route-unrelated-command" ? "another-hash"
                    : scenario == "anonymous-command" ? null : _torrent.Hash } }];
        if (scenario == "queue-unavailable") secondary._failedGetRoute = "queue";

        _client.Setup(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(service => service.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentRemovalIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        (await TorrentStateCommands.DeleteRecordAsync(_db, _client.Object, _config, _torrent,
            TorrentStateCommands.Delete, TorrentRemovalIntent.SeedingLimit, seeding.Object, default, _registry.Object)).Should().Be(allowed);
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
        if (scenario is "placeholder" or "example-placeholder") secondary._reads.Should().BeEmpty();
        else secondary._reads.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("duplicate-download", false)]
    [InlineData("case-shadow", false)]
    [InlineData("numeric-download", false)]
    [InlineData("coerced-page", false)]
    [InlineData("coerced-row", false)]
    [InlineData("duplicate-row", false)]
    [InlineData("anonymous-no-path", false)]
    [InlineData("anonymous-unknown-client", false)]
    [InlineData("anonymous-mapped-payload", false)]
    [InlineData("anonymous-mapped-child", false)]
    [InlineData("anonymous-mapped-parent", false)]
    [InlineData("anonymous-mapped-repeated-separator", false)]
    [InlineData("anonymous-mapping-unavailable", false)]
    [InlineData("anonymous-mapping-ambiguous", false)]
    [InlineData("anonymous-invalid-path", false)]
    [InlineData("verified-other-endpoint", true)]
    [InlineData("verified-other-payload", true)]
    [InlineData("known-different-id", true)]
    public async Task ConfirmedImportRequiresStrictOwnedRawQueueEvidence(string scenario, bool clear)
    {
        AddEpisode("episode.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _history = [ImportEvent(1, "episode.mkv")];
        _queueClear = true;
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);

        if (scenario == "duplicate-download")
            _rawQueueResponse = """{"page":1,"pageSize":100,"totalRecords":1,"records":[{"id":6,"downloadId":"download","downloadId":"other","trackedDownloadState":"importing"}]}""";
        else if (scenario == "coerced-page")
            _rawQueueResponse = """{"page":"1","pageSize":100,"totalRecords":0,"records":[]}""";
        else
        {
            var row = QueueRow(6, "/arr/Pack", state: "importing");
            row["downloadId"] = JValue.CreateNull();
            switch (scenario)
            {
                case "case-shadow":
                    row["downloadId"] = "other";
                    row["DownloadId"] = "download";
                    break;
                case "numeric-download":
                    row["downloadId"] = 123;
                    break;
                case "coerced-row":
                    row["id"] = "6";
                    row["downloadId"] = "other";
                    break;
                case "duplicate-row":
                    row["downloadId"] = "other";
                    _queueRows = [row, row.DeepClone()];
                    break;
                case "anonymous-no-path":
                    row.Remove("outputPath");
                    break;
                case "anonymous-unknown-client":
                    row["downloadClient"] = "unverified";
                    row.Remove("outputPath");
                    break;
                case "verified-other-endpoint":
                    AddDownloadClientRoute("Other client", "other");
                    row["downloadClient"] = "Other client";
                    row.Remove("outputPath");
                    break;
                case "known-different-id":
                    row["downloadId"] = "other";
                    break;
                default:
                    AddDownloadClientRoute("Torrent client", "fixture");
                    var mapping = new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads", ["localPath"] = "/arr" };
                    if (scenario != "anonymous-mapping-unavailable")
                        _resources["remotepathmapping"] = scenario == "anonymous-mapping-ambiguous"
                            ? new JArray(mapping, mapping.DeepClone()) : new JArray(mapping);
                    row["outputPath"] = scenario switch
                    {
                        "anonymous-mapped-child" => "/arr/Pack/episode.mkv",
                        "anonymous-mapped-parent" => "/arr",
                        "anonymous-mapped-repeated-separator" => "/arr//Pack",
                        "anonymous-invalid-path" => "/arr/Pack/../Other",
                        "anonymous-mapping-unavailable" or "anonymous-mapping-ambiguous" or "verified-other-payload" => "/arr/Other",
                        _ => "/arr/Pack"
                    };
                    break;
            }
            _queueRows ??= [row];
        }

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(clear);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should()
            .Be(clear ? ImportRescueOutcome.Confirmed : ImportRescueOutcome.Pending);
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData("sonarr", "includeUnknownSeriesItems")]
    [InlineData("radarr", "includeUnknownMovieItems")]
    [InlineData("lidarr", "includeUnknownArtistItems")]
    [InlineData("readarr", "includeUnknownAuthorItems")]
    public async Task RawImportQueueRequestsIncludeTheAppsUnknownItems(string type, string parameter)
    {
        var arr = _config.ArrInstances["Arr"];
        arr.Type = type;
        _queueClear = true;
        (await ArrImportService.IsImportInactiveAsync(_config, arr, _torrent, default)).Should().BeTrue();
        _queueRequests.Should().ContainSingle().Which.Should().Contain(parameter + "=true");
    }

    [Theory]
    [InlineData("importPending", true)]
    [InlineData("importing", false)]
    [InlineData("unrecognized", false)]
    public async Task ImportInactivityRequiresARecognizedNonImportingState(string state, bool inactive)
    {
        _queueRows = [QueueRow(6, "/downloads/Pack", state: state)];
        (await ArrImportService.IsImportInactiveAsync(_config, _config.ArrInstances["Arr"], _torrent, default)).Should().Be(inactive);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExternalHistoryRequiresBothOwnedQueueClearanceAndUniqueHistoryOwnership(bool sameHashCopy, bool confirmed)
    {
        AddEpisode("episode.mkv", [1], 1000);
        AddDownloadClientRoute("Other client", "other", sameHashCopy);
        _queueRows = [QueueRow(6, "/other/Pack", "Other client", "importing")];
        var imported = ImportEvent(1, "episode.mkv");
        imported["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        _history = [imported];

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(confirmed);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExternalHistoryWithBlockedReceiptRequiresUniqueOwnership(bool sameHashCopy, bool confirmed)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _preview.Clear();
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().State.Should().Be("blocked");

        AddDownloadClientRoute("Other client", "other", sameHashCopy);
        _queueRows = [QueueRow(6, "/other/Pack", "Other client", "importing")];
        var imported = ImportEvent(1, "episode.mkv");
        imported["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        _history = [imported];

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(confirmed);
        Receipt().State.Should().Be(confirmed ? "confirmed" : "blocked");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeWindowsMappedImportRequiresStableRawTargetAfterDurableClaim(bool changed)
    {
        _torrent.SavePath = @"C:\downloads\Main";
        _torrent.ContentPath = @"C:\downloads\Main\Pack";
        _config.TorrentClients["fixture"].Maintenance.PathMappings[0].ClientPath = @"C:\downloads";
        AddEpisode("Episode.mkv", [1], 1000);
        Directory.CreateDirectory(Path.Combine(_root, "Main", "Pack"));
        File.WriteAllText(Path.Combine(_root, "Main", "Pack", "Episode.mkv"), "data");
        var afterClaimFiles = false;
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            using var observer = OpenDb();
            if (observer.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent))) afterClaimFiles = true;
            return _files;
        });
        _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            changed && afterClaimFiles ? new TorrentInfo
            {
                Hash = _torrent.Hash,
                AddedOn = _torrent.AddedOn,
                ClientInstanceId = _torrent.ClientInstanceId,
                Category = _torrent.Category,
                ContentPath = @"C:\downloads\main\Pack",
                SavePath = @"C:\downloads\main",
                Progress = 1,
                AmountLeft = 0,
                State = _torrent.State,
                Tags = _torrent.Tags,
                CompletionOn = _torrent.CompletionOn
            } : _torrent);

        var result = await Service().TriggerImportAsync(_torrent, "media");
        afterClaimFiles.Should().BeTrue();
        result.Success.Should().Be(!changed);
        _posts.Count.Should().Be(changed ? 0 : 1);
        if (changed) _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeWindowsMappedHistoryRequiresStableRawTargetAcrossFileInventory(bool changed)
    {
        _torrent.SavePath = @"C:\downloads\Main";
        _torrent.ContentPath = @"C:\downloads\Main\Pack";
        _config.TorrentClients["fixture"].Maintenance.PathMappings[0].ClientPath = @"C:\downloads";
        AddEpisode("Episode.mkv", [1], 1000);
        Directory.CreateDirectory(Path.Combine(_root, "Main", "Pack"));
        File.WriteAllText(Path.Combine(_root, "Main", "Pack", "Episode.mkv"), "data");
        _preview.Clear();
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().State.Should().Be("blocked");
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = @"C:\downloads",
            ["localPath"] = "/arr/mapped"
        });
        var imported = ImportEvent(1, "Episode.mkv");
        imported["data"]!["droppedPath"] = "/arr/mapped/Main/Pack/Episode.mkv";
        _history = [imported];
        var afterFiles = false;
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            afterFiles = true;
            return _files;
        });
        _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            changed && afterFiles ? new TorrentInfo
            {
                Hash = _torrent.Hash,
                AddedOn = _torrent.AddedOn,
                ClientInstanceId = _torrent.ClientInstanceId,
                Category = _torrent.Category,
                ContentPath = @"C:\downloads\main\Pack",
                SavePath = @"C:\downloads\main",
                Progress = 1,
                AmountLeft = 0,
                State = _torrent.State
            } : _torrent);

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(!changed);
        Receipt().State.Should().Be(changed ? "blocked" : "confirmed");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Episode.mkv", true)]
    [InlineData("EPISODE.MKV", false)]
    public async Task NativeWindowsSourceMappedToPosixUsesActualClientSpelling(string droppedName, bool expected)
    {
        _torrent.SavePath = @"C:\downloads";
        _torrent.ContentPath = @"C:\downloads\Pack";
        _config.TorrentClients["fixture"].Maintenance.PathMappings[0].ClientPath = @"C:\downloads";
        AddEpisode("Episode.mkv", [1], 1000);
        _preview.Clear();
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().State.Should().Be("blocked");
        Receipt().Files.Single().OwnedPath.Should().Be("C:/DOWNLOADS/PACK/EPISODE.MKV");
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = @"C:\downloads\Pack",
            ["localPath"] = "/arr/mapped"
        });
        var imported = ImportEvent(1, "Episode.mkv");
        imported["data"]!["droppedPath"] = "/arr/mapped/" + droppedName;
        _history = [imported];

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        Receipt().State.Should().Be(expected ? "confirmed" : "blocked");
        if (expected)
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent,
                default, registry: _registry.Object)).Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativePosixSourceCannotBeTranslatedAsWindowsSeparators(bool representable)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = representable ? "A" : @"A\B";
        _torrent.SavePath = "/downloads/" + directory;
        _torrent.ContentPath = _torrent.SavePath + "/Pack";
        Directory.CreateDirectory(Path.Combine(_root, directory, "Pack"));
        File.WriteAllText(Path.Combine(_root, directory, "Pack", "Episode.mkv"), "data");
        AddEpisode("Episode.mkv", [1], 1000);
        _preview.Clear();
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().State.Should().Be("blocked");
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads",
            ["localPath"] = @"C:\mapped"
        });
        var imported = ImportEvent(1, "Episode.mkv");
        imported["data"]!["droppedPath"] = @"C:\mapped\" + (representable ? "A" : @"A\B") + @"\Pack\Episode.mkv";
        _history = [imported];

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(representable);
        Receipt().State.Should().Be(representable ? "confirmed" : "blocked");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("verified", true)]
    [InlineData("same-hash-sibling", false)]
    [InlineData("wrong-route", false)]
    [InlineData("matching-basename-only", false)]
    [InlineData("no-mapping", false)]
    [InlineData("mapping-error", false)]
    [InlineData("ambiguous-mapping", false)]
    [InlineData("anonymous-mapped-output", false)]
    [InlineData("active-command", false)]
    public async Task BlockedImportAcceptsOnlyAnExactSourceFromVerifiedArrRemoteMapping(string scenario, bool expected)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _preview.Clear();
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().State.Should().Be("blocked");
        Receipt().Files.Single().OwnedPath.Should().Be("/downloads/Pack/episode.mkv");
        Receipt().Files.Single().PayloadStamp.Should().NotBeEmpty();

        AddDownloadClientRoute("Torrent client", scenario == "wrong-route" ? "other" : "fixture", scenario == "same-hash-sibling");
        _queueClear = true;
        var mapping = new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack", ["localPath"] = "/arr/library/other-mount" };
        if (scenario != "no-mapping")
            _resources["remotepathmapping"] = new JArray(
                new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads", ["localPath"] = "/arr/unrelated" }, mapping);
        if (scenario == "ambiguous-mapping")
            ((JArray)_resources["remotepathmapping"]).Add(mapping.DeepClone());
        if (scenario == "mapping-error") _failedGetRoute = "remotepathmapping";
        if (scenario == "anonymous-mapped-output")
        {
            var anonymous = QueueRow(88, "/arr/library/other-mount");
            anonymous["downloadId"] = JValue.CreateNull();
            _queueRows = [anonymous];
        }
        if (scenario == "active-command")
            _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "started",
                ["body"] = new JObject { ["name"] = "ManualImport", ["downloadId"] = _torrent.Hash } }];
        var imported = ImportEvent(1, "episode.mkv");
        imported["data"]!["droppedPath"] = scenario == "matching-basename-only"
            ? "/arr/library/other-mount/unrelated/episode.mkv" : "/arr/library/other-mount/episode.mkv";
        _history = [imported];

        using var restarted = OpenDb();
        var issues = new Mock<IOperationalIssueReporter>();
        var verification = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object,
            restarted, issues: issues.Object, clock: _clock);
        (await verification.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        Receipt().State.Should().Be(expected ? "confirmed" : "blocked");
        _posts.Should().BeEmpty();
        issues.Verify(reporter => reporter.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.preflight" && r.ClientInstance == "fixture"),
            It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), expected ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task UnscopedImportMustNotConfirmSelectedFileFromDeselectedAlias()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("A/episode.mkv", [1], 1000);
        AddEpisode("B/episode.mkv", [2], 1000);
        _files[1].Priority = 0;
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(
            new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack/B", ["localPath"] = "/downloads/Pack/A" });
        var mappedB = ImportEvent(2, "B/episode.mkv");
        mappedB["data"]!["droppedPath"] = "/downloads/Pack/A/episode.mkv";
        _history = [mappedB];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        if (_db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)))
            Receipt().Files.Should().NotContain(file => file.OwnedPath == "/downloads/Pack/A/episode.mkv" && file.State == "confirmed");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnscopedImportMustNotConfirmTwoNativeFilesFromOneMappedAlias(bool mixed)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("A/episode.mkv", [1], 1000);
        AddEpisode("B/episode.mkv", [2], 1000);
        if (mixed) AddEpisode("C/episode.mkv", [3], 1000);
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(
            new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack/B", ["localPath"] = "/downloads/Pack/A" },
            new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack/C", ["localPath"] = "/arr/C" });
        var mappedB = ImportEvent(2, "B/episode.mkv");
        mappedB["data"]!["droppedPath"] = "/downloads/Pack/A/episode.mkv";
        var nativeB = ImportEvent(2, "B/episode.mkv");
        nativeB["id"] = 2002;
        nativeB["data"]!["droppedPath"] = "/downloads/Pack/B/episode.mkv";
        _history = [mappedB, nativeB];
        if (mixed)
        {
            var mappedC = ImportEvent(3, "C/episode.mkv");
            mappedC["data"]!["droppedPath"] = "/arr/C/episode.mkv";
            _history.Add(mappedC);
        }
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        if (_db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)))
            Receipt().Files.Should().NotContain(file => file.OwnedPath == "/downloads/Pack/A/episode.mkv" && file.State == "confirmed");
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task UnscopedImportMustNotTrustMappingWithAnAmbiguousSibling()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("A/episode.mkv", [1], 1000);
        AddEpisode("B/episode.mkv", [2], 1000);
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(
            new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack/A", ["localPath"] = "/arr/shared" },
            new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack/B", ["localPath"] = "/arr/shared" },
            new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack/B", ["localPath"] = "/arr/other" });
        var mappedB = ImportEvent(2, "B/episode.mkv");
        mappedB["data"]!["droppedPath"] = "/arr/shared/episode.mkv";
        var nativeB = ImportEvent(2, "B/episode.mkv");
        nativeB["id"] = 2002;
        nativeB["data"]!["droppedPath"] = "/downloads/Pack/B/episode.mkv";
        _history = [mappedB, nativeB];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("clear", true)]
    [InlineData("empty-no-route", true)]
    [InlineData("nonempty-no-route", false)]
    [InlineData("missing-mapping", false)]
    [InlineData("changed-before-save", false)]
    public async Task UnscopedDirectPackRequiresExplicitFreshMappingProof(string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("A/episode.mkv", [1], 1000);
        AddEpisode("B/episode.mkv", [2], 1000);
        if (scenario is "empty-no-route" or "nonempty-no-route") _resources.Remove("downloadclient");
        if (scenario == "nonempty-no-route") _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack/B",
            ["localPath"] = "/arr/B"
        });
        if (scenario == "missing-mapping") _resources.Remove("remotepathmapping");
        _queueClear = true;
        var mappingReads = 0;
        _afterMappingRead = () =>
        {
            if (++mappingReads == 1 && scenario == "changed-before-save")
                _resources["remotepathmapping"] = new JArray(new JObject
                {
                    ["host"] = "fixture",
                    ["remotePath"] = "/downloads/Pack/B",
                    ["localPath"] = "/downloads/Pack/A"
                });
        };
        var a = ImportEvent(1, "A/episode.mkv");
        a["data"]!["droppedPath"] = "/downloads/Pack/A/episode.mkv";
        var b = ImportEvent(2, "B/episode.mkv");
        b["data"]!["droppedPath"] = "/downloads/Pack/B/episode.mkv";
        _history = [a, b];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        if (expected)
        {
            Receipt().State.Should().Be("confirmed");
            mappingReads.Should().Be(2);
            using var restarted = OpenDb();
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
                default, registry: _registry.Object)).Should().BeTrue();
            _resources["remotepathmapping"] = new JArray(new JObject
            {
                ["host"] = "fixture",
                ["remotePath"] = "/downloads/Pack/B",
                ["localPath"] = "/downloads/Pack/A"
            });
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
                default, registry: _registry.Object)).Should().BeFalse();
        }
        else
        {
            _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
            if (scenario == "changed-before-save") mappingReads.Should().Be(2);
        }
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeselectedSourceCannotRenameIntoHistoryAliasAfterFinalMappingInventory(bool existingReceipt)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("A/episode.mkv", [1], 1000);
        AddEpisode("B/other.mkv", [2], 1000);
        _files[1].Priority = 0;
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack/B",
            ["localPath"] = "/downloads/Pack/A"
        });
        var imported = ImportEvent(1, "A/episode.mkv");
        imported["data"]!["droppedPath"] = "/downloads/Pack/A/episode.mkv";
        _history = [imported];
        if (existingReceipt) (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var renamed = new TorrentFileRecord
        {
            Index = _files[1].Index,
            Name = "Pack/B/episode.mkv",
            Priority = 0,
            Size = _files[1].Size,
            Progress = _files[1].Progress
        };
        var reads = 0;
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++reads >= (existingReceipt ? 3 : 4) ? [_files[0], renamed] : _files);
        if (existingReceipt)
        {
            using var restarted = OpenDb();
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
                default, registry: _registry.Object)).Should().BeFalse();
            Receipt().State.Should().Be("confirmed");
        }
        else
        {
            (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
            _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
        }
        reads.Should().BeGreaterThanOrEqualTo(existingReceipt ? 3 : 4);
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task LateMappedQueueReadCannotHideNewlySelectedMedia()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _files[1].Priority = 0;
        _queueClear = true;
        var imported = ImportEvent(1, "first.mkv");
        imported["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history = [imported];
        var reads = 0;
        _afterCommandRead = () => { if (++reads == 3) _files[1].Priority = 1; };
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        reads.Should().BeGreaterThanOrEqualTo(3);
        _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("direct", false)]
    [InlineData("independent", true)]
    [InlineData("foreign", true)]
    public async Task AnonymousQueueClearanceUsesNestedMappingsEvenForSingleDirectHistory(string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("B/episode.mkv", [1], 1000);
        AddDownloadClientRoute(scenario == "foreign" ? "Other client" : "Torrent client", scenario == "foreign" ? "other" : "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack/B",
            ["localPath"] = "/arr/B"
        });
        var anonymous = QueueRow(88, scenario == "independent" ? "/arr/Other" : "/arr/B");
        anonymous["downloadId"] = JValue.CreateNull();
        if (scenario == "foreign") anonymous["downloadClient"] = "Other client";
        _queueRows = [anonymous];
        var imported = ImportEvent(1, "B/episode.mkv");
        imported["data"]!["droppedPath"] = "/downloads/Pack/B/episode.mkv";
        _history = [imported];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        _posts.Should().BeEmpty();
        if (scenario == "foreign") _reads.Should().NotContain("remotepathmapping");
        if (!expected) _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
    }

    [Theory]
    [InlineData("clear", true)]
    [InlineData("independent", true)]
    [InlineData("overlap", false)]
    [InlineData("active-command", false)]
    [InlineData("queue-unavailable", false)]
    public async Task PersistedSingleDirectHistoryRequiresCurrentPrimaryImportClearanceForDefaultRemoval(string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("B/episode.mkv", [1], 1000);
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack/B",
            ["localPath"] = "/arr/B"
        });
        var imported = ImportEvent(1, "B/episode.mkv");
        imported["data"]!["droppedPath"] = "/downloads/Pack/B/episode.mkv";
        _history = [imported];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        if (scenario is "independent" or "overlap")
        {
            var anonymous = QueueRow(88, scenario == "overlap" ? "/arr/B" : "/arr/Other");
            anonymous["downloadId"] = JValue.CreateNull();
            _queueRows = [anonymous];
        }
        if (scenario == "queue-unavailable") _failedGetRoute = "queue";
        if (scenario == "active-command")
            _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "started",
                ["body"] = new JObject { ["name"] = "ManualImport", ["downloadId"] = _torrent.Hash } }];
        using var restarted = OpenDb();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
            default, registry: _registry.Object)).Should().Be(expected);
        if (scenario == "clear") _reads.Should().NotContain("remotepathmapping");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SecondaryArrAnonymousQueueClearanceIncludesNestedNativeFileMapping(bool overlaps, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("B/episode.mkv", [1], 1000);
        _queueClear = true;
        await using var secondary = new ImportPreflightTests();
        var arr = secondary._config.ArrInstances["Arr"];
        arr.Type = "radarr"; arr.Category = "secondary"; arr.Managed = false; arr.SearchOnly = true;
        _config.ArrInstances["Secondary"] = arr;
        secondary.AddDownloadClientRoute("Torrent client", "fixture");
        secondary._queueClear = true;
        secondary._resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack/B",
            ["localPath"] = "/arr/B"
        });
        var anonymous = QueueRow(88, overlaps ? "/arr/B" : "/arr/Other");
        anonymous["downloadId"] = JValue.CreateNull();
        secondary._queueRows = [anonymous];
        (await ArrImportService.FreshImportClearanceAsync(_config, _registry.Object, _client.Object, _torrent, default)).Should().Be(expected);
        _posts.Should().BeEmpty();
        secondary._posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("fresh", "secondary-change", false)]
    [InlineData("fresh", "unchanged", true)]
    [InlineData("fresh", "no-anonymous", true)]
    [InlineData("inactive", "primary-change", false)]
    [InlineData("inactive", "secondary-change", false)]
    [InlineData("inactive", "client-replaced", false)]
    [InlineData("inactive", "unchanged", true)]
    [InlineData("inactive", "no-anonymous", true)]
    public async Task FinalImportClearanceCannotReuseAnonymousProofAcrossLaterCommandReads(string operation, string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("A/episode.mkv", [1], 1000);
        AddEpisode("B/other.mkv", [2], 1000);
        _files[1].Priority = 0;
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack/B",
            ["localPath"] = "/arr/B"
        });
        if (scenario != "no-anonymous")
        {
            var anonymous = QueueRow(88, "/arr/B/episode.mkv");
            anonymous["downloadId"] = JValue.CreateNull();
            _queueRows = [anonymous];
        }
        await using var secondary = new ImportPreflightTests();
        var arr = secondary._config.ArrInstances["Arr"];
        arr.Type = "radarr"; arr.Category = "secondary"; arr.Managed = false; arr.SearchOnly = true;
        _config.ArrInstances["Secondary"] = arr;
        secondary._queueClear = true;
        var changed = false;
        void RenameDeselectedFile()
        {
            changed = true;
            _files[1].Name = "Pack/B/episode.mkv";
        }
        if (scenario == "primary-change") _afterCommandRead = RenameDeselectedFile;
        if (scenario == "secondary-change") secondary._afterCommandRead = RenameDeselectedFile;
        if (scenario == "client-replaced") secondary._afterCommandRead = () =>
        {
            var replacement = new Mock<ITorrentClient>();
            replacement.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(_torrent);
            replacement.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => _files);
            _registry.Setup(registry => registry.GetClient("fixture")).Returns(replacement.Object);
        };
        var result = operation == "fresh"
            ? await ArrImportService.FreshImportClearanceAsync(_config, _registry.Object, _client.Object, _torrent, default)
            : await ArrImportService.IsImportInactiveAsync(_config, _config.ArrInstances["Arr"], _torrent, default,
                includeSecondary: scenario != "primary-change", registry: _registry.Object);
        result.Should().Be(expected);
        changed.Should().Be(scenario.EndsWith("change", StringComparison.Ordinal));
        if (scenario == "no-anonymous")
            _client.Verify(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>()), Times.Never());
        _posts.Should().BeEmpty();
        secondary._posts.Should().BeEmpty();
    }

    [Fact]
    public async Task PredispatchImportCannotReuseAnonymousQueueProofAfterDeselectedFileRename()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("A/episode.mkv", [1], 1000);
        AddEpisode("B/other.mkv", [2], 1000);
        _files[1].Priority = 0;
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack/B",
            ["localPath"] = "/arr/B"
        });
        var anonymous = QueueRow(88, "/arr/B/episode.mkv");
        anonymous["downloadId"] = JValue.CreateNull();
        _queueRows = [QueueRow(6, "/arr/Pack"), anonymous];
        var reads = 0;
        _afterCommandRead = () => { if (++reads == 2) _files[1].Name = "Pack/B/episode.mkv"; };
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeFalse();
        reads.Should().BeGreaterThanOrEqualTo(2);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("changed", false)]
    [InlineData("no-anonymous", true)]
    public async Task AnonymousQueueIndependenceRequiresStableNativeInventoryOnlyWhenNecessary(string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("B/episode.mkv", [1], 1000);
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack/B",
            ["localPath"] = "/arr/B"
        });
        if (scenario != "no-anonymous")
        {
            var anonymous = QueueRow(88, "/arr/Other");
            anonymous["downloadId"] = JValue.CreateNull();
            _queueRows = [anonymous];
        }
        if (scenario == "missing") _files.Clear();
        if (scenario == "changed") _afterMappingRead = () => _files[0].Name = "Pack/B/renamed.mkv";
        (await ArrImportService.FreshImportClearanceAsync(_config, _registry.Object, _client.Object, _torrent, default)).Should().Be(expected);
        if (scenario == "no-anonymous")
        {
            _client.Verify(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>()), Times.Never());
            _reads.Should().NotContain("remotepathmapping");
        }
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task MappedHistoryCannotUseAnEarlierFileMapForLaterAnonymousQueueClearance(bool change, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("B/episode.mkv", [1], 1000);
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        var mapping = new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack/B", ["localPath"] = "/arr/old" };
        _resources["remotepathmapping"] = new JArray(mapping);
        var anonymous = QueueRow(88, "/arr/new");
        anonymous["downloadId"] = JValue.CreateNull();
        _queueRows = [anonymous];
        var imported = ImportEvent(1, "B/episode.mkv");
        imported["data"]!["droppedPath"] = "/arr/old/episode.mkv";
        _history = [imported];
        var reads = 0;
        _afterMappingRead = () => { if (++reads == 4 && change) mapping["localPath"] = "/arr/new"; };
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        reads.Should().BeGreaterThanOrEqualTo(5);
        _posts.Should().BeEmpty();
        if (!expected) _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
    }

    [Theory]
    [InlineData("Case", "case", false)]
    [InlineData("café", "cafe\u0301", false)]
    [InlineData("Folder", "Folder. ", false)]
    [InlineData("First", "Other", true)]
    public async Task MappedHistoryCannotDistinguishSiblingsByAmbiguousFilesystemAlias(string first, string second, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("A/episode.mkv", [1], 1000);
        AddEpisode("B/episode.mkv", [2], 1000);
        _files[1].Priority = 0;
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(
            new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack/A", ["localPath"] = "/arr/" + first },
            new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack/B", ["localPath"] = "/arr/" + second });
        var imported = ImportEvent(1, "A/episode.mkv");
        imported["data"]!["droppedPath"] = "/arr/" + first + "/episode.mkv";
        _history = [imported];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        _posts.Should().BeEmpty();
        if (!expected) _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
    }

    [Theory]
    [InlineData("/", false, true)]
    [InlineData("/", true, false)]
    [InlineData("Z:/", false, true)]
    [InlineData("Z:/", true, false)]
    public async Task FullPackMappingToFilesystemRootAllowsExactFilesButHoldsAnonymousQueue(string root, bool anonymousQueue, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack",
            ["localPath"] = root
        });
        var first = ImportEvent(1, "first.mkv");
        first["data"]!["droppedPath"] = root + "first.mkv";
        var second = ImportEvent(2, "second.mkv");
        second["data"]!["droppedPath"] = root + "second.mkv";
        _history = [first, second];
        if (anonymousQueue)
        {
            var anonymous = QueueRow(88, root + "other");
            anonymous["downloadId"] = JValue.CreateNull();
            _queueRows = [anonymous];
        }
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        _posts.Should().BeEmpty();
        if (!expected) _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
        else Receipt().State.Should().Be("confirmed");
    }

    [Fact]
    public async Task AnonymousQueueParentOfNestedMappedFilePreventsImportClearance()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("B/episode.mkv", [1], 1000);
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack/B",
            ["localPath"] = "/arr/B"
        });
        var anonymous = QueueRow(88, "/arr/B");
        anonymous["downloadId"] = JValue.CreateNull();
        _queueRows = [anonymous];
        var imported = ImportEvent(1, "B/episode.mkv");
        imported["data"]!["droppedPath"] = "/arr/B/episode.mkv";
        _history = [imported];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task HistoricalDirectImportRetainsStatusButHoldsCleanupForNewlyObservedSameHashSibling()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        _queueClear = true;
        var imported = ImportEvent(1, "episode.mkv");
        imported["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        _history = [imported];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        using var restarted = OpenDb();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent, default)).Should().BeTrue();
        AddDownloadClientRoute("Torrent client", "fixture", sameHashCopy: true);
        var current = await Service(restarted).ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        current.Imported.Should().BeTrue(); current.SourceHeld.Should().BeTrue();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
            default, registry: _registry.Object)).Should().BeFalse();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent, default)).Should().BeFalse();
        _registry.Setup(registry => registry.GetClient("other")).Returns((ITorrentClient?)null);
        current = await Service(restarted).ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        current.Imported.Should().BeTrue(); current.SourceHeld.Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task HistoricalDirectImportRetainsStatusButHoldsCleanupAfterAliasChange()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        _queueClear = true;
        var original = Path.Combine(_root, "Pack", "episode.mkv");
        var imported = ImportEvent(1, "episode.mkv");
        imported["data"]!["droppedPath"] = original;
        _history = [imported];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        Receipt().Files.Single().Path.Should().Be(original);

        var newRoot = Path.Combine(_root, "changed-mapping");
        Directory.CreateDirectory(Path.Combine(newRoot, "Pack"));
        var copy = Path.Combine(newRoot, "Pack", "episode.mkv");
        File.Copy(original, copy);
        File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(original));
        _config.TorrentClients["fixture"].Maintenance.PathMappings = [new() { ClientPath = "/downloads", LocalPath = newRoot }];
        AddDownloadClientRoute("Torrent client", "fixture");
        _resources["remotepathmapping"] = new JArray();
        using var restarted = OpenDb();
        var current = await Service(restarted).ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
        current.Imported.Should().BeTrue(); current.SourceHeld.Should().BeTrue();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
            default, registry: _registry.Object)).Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task LargeMappedPackConfirmsEveryFileWithTwoFreshMappingReads()
    {
        const int fileCount = 1000;
        _torrent.EndpointBinding = new string('A', 64);
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack",
            ["localPath"] = "/arr/mapped"
        });
        for (var id = 1; id <= fileCount; id++)
        {
            var name = $"episode-{id}.mkv";
            AddEpisode(name, [id], 1000);
            var imported = ImportEvent(id, name);
            imported["data"]!["droppedPath"] = "/arr/mapped/" + name;
            _history.Add(imported);
        }
        var mappingReads = 0;
        _afterMappingRead = () => mappingReads++;
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        Receipt().Files.Should().HaveCount(fileCount).And.OnlyContain(file => file.State == "confirmed" && file.MappedHistorySource != null);
        mappingReads.Should().Be(2);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("verified", true)]
    [InlineData("same-hash-sibling", false)]
    [InlineData("wrong-route", false)]
    [InlineData("matching-basename-only", false)]
    [InlineData("no-mapping", false)]
    [InlineData("ambiguous-mapping", false)]
    [InlineData("anonymous-mapped-output", false)]
    [InlineData("active-command", false)]
    [InlineData("second-selected-file", false)]
    [InlineData("wrong-physical-size", false)]
    [InlineData("two-to-one-mapping", false)]
    [InlineData("changed-before-save", false)]
    public async Task UnscopedImportAcceptsOnlyAnExactSourceFromVerifiedArrRemoteMapping(string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode(scenario == "two-to-one-mapping" ? "A/episode.mkv" : "episode.mkv", [1], 1000);
        if (scenario == "two-to-one-mapping") AddEpisode("B/episode.mkv", [2], 1000);
        if (scenario == "second-selected-file") AddEpisode("second.mkv", [2], 1000);
        if (scenario == "wrong-physical-size") File.WriteAllText(Path.Combine(_root, "Pack", "episode.mkv"), "wrong size");
        AddDownloadClientRoute("Torrent client", scenario == "wrong-route" ? "other" : "fixture", scenario == "same-hash-sibling");
        _queueClear = true;
        var mapping = new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack", ["localPath"] = "/arr/library/other-mount" };
        if (scenario != "no-mapping") _resources["remotepathmapping"] = new JArray(mapping);
        if (scenario == "ambiguous-mapping") ((JArray)_resources["remotepathmapping"]).Add(mapping.DeepClone());
        if (scenario == "two-to-one-mapping")
        {
            mapping["remotePath"] = "/downloads/Pack/A";
            var secondMap = (JObject)mapping.DeepClone();
            secondMap["remotePath"] = "/downloads/Pack/B";
            ((JArray)_resources["remotepathmapping"]).Add(secondMap);
        }
        var mappingReads = 0;
        if (scenario == "changed-before-save") _afterMappingRead = () =>
        {
            if (++mappingReads == 1) mapping["localPath"] = "/arr/changed";
        };
        if (scenario == "anonymous-mapped-output")
        {
            var anonymous = QueueRow(88, "/arr/library/other-mount");
            anonymous["downloadId"] = JValue.CreateNull();
            _queueRows = [anonymous];
        }
        if (scenario == "active-command")
            _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "started",
                ["body"] = new JObject { ["name"] = "ManualImport", ["downloadId"] = _torrent.Hash } }];
        var imported = ImportEvent(1, "episode.mkv");
        imported["data"]!["droppedPath"] = scenario == "matching-basename-only"
            ? "/arr/library/other-mount/unrelated/episode.mkv" : "/arr/library/other-mount/episode.mkv";
        _history = [imported];

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        if (expected)
        {
            Receipt().State.Should().Be("confirmed");
            Receipt().Files.Single().MappedHistorySource!.DroppedPath.Should().Be("/arr/library/other-mount/episode.mkv");
            using var restarted = OpenDb();
            (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
                default, registry: _registry.Object)).Should().BeTrue();
            mapping["localPath"] = "/arr/changed";
            var status = await Service(restarted).ReadImportStatusAsync(_torrent, "media", DateTimeOffset.UnixEpoch, default);
            status.Imported.Should().BeTrue("the previously verified Arr history is immutable");
            status.SourceHeld.Should().BeTrue();
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
                default, registry: _registry.Object)).Should().BeFalse();
        }
        else if (scenario is "two-to-one-mapping" or "changed-before-save")
        {
            _db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)).Should().BeFalse();
            if (scenario == "changed-before-save") mappingReads.Should().BeGreaterThanOrEqualTo(2);
        }
        else if (_db.MaintenanceState.AsNoTracking().Any(row => row.Key == PlanKey(_torrent)))
            Receipt().State.Should().NotBe("confirmed");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("verified", true)]
    [InlineData("verified-bound", true)]
    [InlineData("modern", false)]
    [InlineData("partial", false)]
    [InlineData("pending", false)]
    [InlineData("wrong-client-endpoint", false)]
    [InlineData("wrong-source-path", false)]
    [InlineData("wrong-instance", false)]
    [InlineData("missing-history", false)]
    [InlineData("history-before-prior-fence", false)]
    [InlineData("duplicate-prior-path", false)]
    [InlineData("deselected-old-file", false)]
    [InlineData("changed-media-id", false)]
    [InlineData("different-known-parent", false)]
    [InlineData("changed-stamp", false)]
    [InlineData("incomplete-torrent", false)]
    [InlineData("config-publication", false)]
    [InlineData("concurrent-receipt", false)]
    public async Task LegacyConfirmedPlanWithDifferentServerRequiresIndependentCompleteCurrentProof(string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("first.mkv", [1], 1000);
        AddEpisode("second.mkv", [2], 1000);
        _queueClear = true;
        _history = [ImportEvent(1, "first.mkv"), ImportEvent(2, "second.mkv")];
        _history[0]["data"]!["droppedPath"] = "/downloads/Pack/first.mkv";
        _history[1]["data"]!["droppedPath"] = "/downloads/Pack/second.mkv";
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var receipt = Receipt();
        var currentServer = receipt.Server;
        receipt.Server = new string('B', 64);
        if (scenario != "modern")
        {
            if (scenario != "verified-bound") receipt.ClientEndpointBinding = null;
            receipt.NativePathKeys = false;
            foreach (var file in receipt.Files)
            {
                file.NativeOwnedPath = null;
                file.ParentId = 0;
            }
        }
        if (scenario == "partial") { receipt.State = "partial"; receipt.Files[1].State = "blocked"; }
        if (scenario == "pending") { receipt.State = "pending"; receipt.Files[1].State = "pending"; }
        if (scenario == "wrong-client-endpoint") receipt.ClientEndpointBinding = new string('C', 64);
        if (scenario == "wrong-source-path") receipt.ContentPath = "/downloads/another";
        if (scenario == "wrong-instance") receipt.Instance = "Different Arr";
        if (scenario == "different-known-parent") receipt.Files[0].ParentId = 99;
        if (scenario == "history-before-prior-fence") receipt.Files[0].HistoryNotBefore = _clock.Now.AddDays(1).ToUnixTimeSeconds();
        if (scenario == "duplicate-prior-path") receipt.Files[1].OwnedPath = receipt.Files[0].OwnedPath;
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        string Stored() => _db.MaintenanceState.AsNoTracking().Single(row => row.Key == PlanKey(_torrent)).Data;
        var before = Stored();

        AddDownloadClientRoute("Torrent client", "fixture");
        _resources["remotepathmapping"] = new JArray(new JObject
        { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack", ["localPath"] = "/arr/current" });
        _history[0]["data"]!["droppedPath"] = "/arr/current/first.mkv";
        _history[1]["data"]!["droppedPath"] = "/arr/current/second.mkv";
        if (scenario == "missing-history") _history.RemoveAt(1);
        if (scenario == "deselected-old-file") _files[1].Priority = 0;
        if (scenario == "changed-media-id") _history[0]["episodeId"] = 3;
        if (scenario == "changed-stamp")
        {
            var file = Path.Combine(_root, "Pack", "first.mkv");
            File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(5));
        }
        if (scenario == "incomplete-torrent") { _torrent.Progress = .9; _torrent.AmountLeft = 1; }
        if (scenario == "concurrent-receipt") _afterHistoryRead = () =>
        {
            using var observer = OpenDb();
            receipt.CheckedAt++;
            MaintenancePersistence.Write(observer, PlanKey(_torrent), receipt);
            _afterHistoryRead = null;
            before = Stored();
        };
        if (scenario == "config-publication")
        {
            var path = Path.Combine(_root, "config.toml");
            var published = Path.Combine(_root, "active-config.json");
            _config.BindPublicationPath(path);
            File.WriteAllText(published, "{\"Revision\":" + _config.Revision + "}");
            _afterHistoryRead = () => File.WriteAllText(published, "{\"Revision\":" + (_config.Revision + 1) + "}");
        }
        using var restarted = OpenDb();
        (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(expected);
        if (expected)
        {
            var saved = Receipt();
            saved.Server.Should().Be(currentServer);
            saved.ClientEndpointBinding.Should().Be(_torrent.EndpointBinding);
            saved.NativePathKeys.Should().BeTrue();
            saved.Files.Should().HaveCount(2).And.OnlyContain(file => file.ParentId == 10 && file.MappedHistorySource != null);
            (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        }
        else Stored().Should().Be(before);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("verified", true, true)]
    [InlineData("missing-history", false, false)]
    [InlineData("ambiguous-mapping", false, false)]
    [InlineData("newer-failure", true, false)]
    public async Task LegacyBindingIssueRecoversOnlyAfterVerifiedDifferentServerReceipt(string scenario, bool imported, bool resolves)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        _queueClear = true;
        var entry = ImportEvent(1, "episode.mkv");
        entry["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        _history = [entry];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var receipt = Receipt();
        receipt.NativePathKeys = false;
        receipt.ClientEndpointBinding = null;
        receipt.Files.Single().NativeOwnedPath = null;
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        _history = [];
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        var original = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "import.legacy-binding");
        original.ResolvedAt.Should().BeNull();
        original.ArrInstance.Should().Be("Arr");
        original.ClientInstance.Should().Be("fixture");
        var other = new OperationalIssueReport("import.legacy-binding", "automation", "Other client hold", "", "",
            ArrInstance: "Arr", ClientInstance: "other", SubjectType: "torrent", SubjectId: "DOWNLOAD");
        await reporter.ReportAsync(other);

        // The old receipt now names a previous server; new evidence must stand independently.
        var current = receipt.Server;
        receipt.Server = new string('B', 64);
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        AddDownloadClientRoute("Torrent client", "fixture");
        var mapping = new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack", ["localPath"] = "/arr/current" };
        _resources["remotepathmapping"] = new JArray(mapping);
        if (scenario == "ambiguous-mapping") ((JArray)_resources["remotepathmapping"]).Add(mapping.DeepClone());
        entry["data"]!["droppedPath"] = "/arr/current/episode.mkv";
        if (scenario != "missing-history") _history = [entry];
        if (scenario == "newer-failure") _afterHistoryRead = () => reporter.ReportAsync(other with { ClientInstance = "fixture" }).GetAwaiter().GetResult();
        (await service.IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(imported);
        Receipt().Server.Should().Be(imported ? current : receipt.Server);
        var observed = await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == original.Id);
        observed.ResolvedAt.HasValue.Should().Be(resolves);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "import.legacy-binding" && i.ClientInstance == "other")).ResolvedAt.Should().BeNull();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("same-scope", true)]
    [InlineData("missing-history", false)]
    [InlineData("active-command", false)]
    [InlineData("wrong-library", false)]
    [InlineData("newer-legacy", false)]
    [InlineData("multi-sole-missing", true)]
    [InlineData("changed-before-missing", false)]
    [InlineData("changed-after-missing", false)]
    [InlineData("added-selection", false)]
    [InlineData("invalid-mapping", false)]
    [InlineData("new-underlying", false)]
    [InlineData("windows-mapped-exact", true)]
    [InlineData("windows-mapped-case-mismatch", false)]
    [InlineData("windows-mapped-unavailable", false)]
    [InlineData("late-sibling-copy", false)]
    [InlineData("late-sibling-unavailable", false)]
    [InlineData("recovering", true)]
    [InlineData("recovering-missing-history", false)]
    [InlineData("recovering-active-command", false)]
    [InlineData("recovering-stopped", false)]
    [InlineData("recovering-zero-remaining", false)]
    [InlineData("recovering-other-arr", false)]
    [InlineData("recovering-endpoint-changed", false)]
    public async Task MissingLegacyPayloadConsolidatesOnlyTheIdenticalCurrentBlocker(string scenario, bool consolidated)
    {
        _torrent.EndpointBinding = new string('A', 64);
        var windows = scenario.StartsWith("windows-", StringComparison.Ordinal);
        if (windows)
        {
            _torrent.SavePath = @"C:\downloads";
            _torrent.ContentPath = @"C:\downloads\Pack";
            _config.TorrentClients["fixture"].Maintenance.PathMappings[0].ClientPath = _torrent.SavePath;
        }
        AddEpisode("episode.mkv", [1], 1000);
        _queueClear = true;
        var historical = ImportEvent(1, "episode.mkv");
        historical["data"]!["droppedPath"] = windows ? @"C:\downloads\Pack\episode.mkv" : "/downloads/Pack/episode.mkv";
        _history = [historical];
        var multi = scenario is "multi-sole-missing" or "changed-before-missing" or "changed-after-missing" or "invalid-mapping";
        if (multi)
        {
            AddEpisode("second.mkv", [2], 1000);
            var second = ImportEvent(2, "second.mkv");
            second["data"]!["droppedPath"] = "/downloads/Pack/second.mkv";
            _history.Add(second);
        }
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var receipt = Receipt();
        receipt.NativePathKeys = false;
        foreach (var file in receipt.Files) file.NativeOwnedPath = null;
        if (windows || scenario.StartsWith("late-sibling-", StringComparison.Ordinal))
        {
            // Older command-backed plans did not set the external-history marker until migration.
            var file = receipt.Files.Single();
            file.CommandId = 1;
            file.ExternalHistoryConfirmed = false;
            file.Reason = "Import command confirmed.";
        }
        if (windows)
        {
            AddDownloadClientRoute("Torrent client", "fixture");
            _resources["remotepathmapping"] = new JArray(new JObject
            {
                ["host"] = "fixture",
                ["remotePath"] = _torrent.SavePath,
                ["localPath"] = "/arr/mapped"
            });
            receipt.Files.Single().Path = "/arr/mapped/Pack/" + (scenario == "windows-mapped-case-mismatch" ? "EPISODE.MKV" : "episode.mkv");
            historical["data"]!["droppedPath"] = receipt.Files.Single().Path;
            if (scenario == "windows-mapped-unavailable") _resources["remotepathmapping"] = new JArray();
        }
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        var original = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        _db.TorrentLibrary.Add(new()
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            Category = "media",
            ArrInstance = scenario is "wrong-library" or "recovering-other-arr" ? "Other" : "Arr",
            Imported = true,
            TorrentAddedOn = _torrent.AddedOn
        });
        await _db.SaveChangesAsync();
        var recovering = scenario.StartsWith("recovering", StringComparison.Ordinal);
        _torrent.State = recovering ? scenario == "recovering-stopped" ? "stoppedDL" : "downloading" : "missingFiles";
        _torrent.Progress = .5;
        _torrent.AmountLeft = scenario == "recovering-zero-remaining" ? 0 : 2;
        var missingIndex = scenario == "changed-before-missing" ? 1 : 0;
        _files[missingIndex].Progress = .5;
        if (scenario == "changed-before-missing") File.WriteAllText(Path.Combine(_root, "Pack", "episode.mkv"), "different");
        if (scenario == "changed-after-missing") File.WriteAllText(Path.Combine(_root, "Pack", "second.mkv"), "different");
        if (scenario == "added-selection") AddEpisode("added.mkv", [3], 1000);
        if (scenario == "invalid-mapping")
            _config.TorrentClients["fixture"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads/Pack/second.mkv", LocalPath = Path.Combine(_root, "unavailable") });

        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, _config);
        var legacy = new OperationalIssueReport("import.legacy-binding", "automation", "Historical claim", "", "",
            ArrInstance: "Arr", ClientInstance: "fixture", SubjectType: "torrent", SubjectId: "DOWNLOAD");
        await reporter.ReportAsync(legacy);
        await reporter.ReportAsync(legacy with { ClientInstance = "other" });
        await reporter.ReportAsync(legacy with { ArrInstance = "Other" });
        if (scenario != "new-underlying")
        {
            var underlying = ArrImportService.LibraryBindingIssue("Arr", _torrent, missingPayload: !recovering, recoveringPayload: recovering);
            await reporter.ReportAsync(underlying);
            await _db.OperationalIssues.Where(row => row.Code == underlying.Code)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FirstObserved, DateTime.UtcNow.AddMinutes(-1)));
        }
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        if (scenario is "missing-history" or "recovering-missing-history") _history = [];
        if (scenario == "recovering-endpoint-changed") _afterHistoryRead = () => _torrent.EndpointBinding = new string('B', 64);
        if (scenario is "active-command" or "recovering-active-command") _commands = new JArray(new JObject { ["id"] = 1, ["name"] = "ManualImport", ["status"] = "started" });
        if (scenario == "newer-legacy") _afterHistoryRead = () => reporter.ReportAsync(legacy).GetAwaiter().GetResult();
        var lateSiblingChanged = false;
        if (scenario.StartsWith("late-sibling-", StringComparison.Ordinal))
        {
            _config.TorrentClients["sibling"] = new() { Host = "sibling" };
            var sibling = new Mock<ITorrentClient>();
            sibling.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => lateSiblingChanged ? new TorrentInfo { Hash = _torrent.Hash, ClientInstanceId = "sibling" } : null);
            _registry.Setup(registry => registry.GetClient("sibling")).Returns(() =>
                lateSiblingChanged && scenario == "late-sibling-unavailable" ? null : sibling.Object);
            _afterQueueRead = () => lateSiblingChanged = true;
        }

        (await service.ReconcileExistingImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(ImportRescueOutcome.Pending);
        var existing = await _db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == legacy.Code
            && row.ClientInstance == legacy.ClientInstance && row.ArrInstance == legacy.ArrInstance);
        existing.ResolvedAt.HasValue.Should().Be(consolidated);
        if (scenario.StartsWith("late-sibling-", StringComparison.Ordinal)) lateSiblingChanged.Should().BeTrue();
        if (consolidated)
        {
            existing.Resolution.Should().Contain("Consolidated").And.Contain("safeguards remain held");
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == "import.library-binding")).ResolvedAt.Should().BeNull();
        }
        (await _db.OperationalIssues.AsNoTracking().Where(row => row.Code == legacy.Code && row.Id != existing.Id).ToListAsync())
            .Should().OnlyContain(row => row.ResolvedAt == null);
        (await _db.OperationalRepairAttempts.AsNoTracking().AnyAsync(row => row.IssueId == existing.Id)).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(original);
        (await TorrentLibraryIdentity.UnverifiedImportRows(_db, _torrent).AnyAsync()).Should().BeTrue();
        ImportPlanReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("stamp-only", true)]
    [InlineData("size", false)]
    [InlineData("path", false)]
    [InlineData("selection", false)]
    [InlineData("file-incomplete", false)]
    [InlineData("native-progress-invalid", false)]
    [InlineData("native-metadata-missing", false)]
    [InlineData("history-missing", false)]
    [InlineData("queue-active", false)]
    [InlineData("other-owner", false)]
    [InlineData("late-owner", false)]
    [InlineData("endpoint-changed", false)]
    [InlineData("receipt-changed", false)]
    public async Task ChangedLegacySourceConsolidatesOnlyTheIdenticalCompletePayloadHold(string scenario, bool consolidated)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        _resources["remotepathmapping"] = new JArray(new JObject
        {
            ["host"] = "fixture",
            ["remotePath"] = "/downloads/Pack",
            ["localPath"] = "/arr/mapped"
        });
        AddEpisode("episode.mkv", [1], 1000);
        var historical = ImportEvent(1, "episode.mkv");
        historical["data"]!["droppedPath"] = "/arr/mapped/episode.mkv";
        _history = [historical];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var receipt = Receipt();
        receipt.Files.Single().MappedHistorySource.Should().NotBeNull();
        receipt.NativePathKeys = false;
        receipt.Files.Single().NativeOwnedPath = null;
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        var original = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        var library = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            Category = "media",
            ArrInstance = "Arr",
            Imported = true,
            TorrentAddedOn = _torrent.AddedOn
        };
        _db.TorrentLibrary.Add(library);
        await _db.SaveChangesAsync();
        _torrent.State = "stalledUP"; _torrent.Progress = 1; _torrent.AmountLeft = 0;
        var payload = Path.Combine(_root, "Pack", "episode.mkv");
        File.SetLastWriteTimeUtc(payload, File.GetLastWriteTimeUtc(payload).AddMinutes(1));
        if (scenario == "size") File.WriteAllText(payload, "different size");
        if (scenario == "path")
        {
            File.Move(payload, Path.Combine(_root, "Pack", "other.mkv"));
            _files[0].Name = "Pack/other.mkv";
        }
        if (scenario == "selection") AddEpisode("second.mkv", [2], 1000);
        if (scenario == "file-incomplete") _files[0].Progress = .5;
        if (scenario is "native-progress-invalid" or "native-metadata-missing")
            _client.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                var current = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentInfo>(Newtonsoft.Json.JsonConvert.SerializeObject(_torrent))!;
                current.ClientInstanceId = _torrent.ClientInstanceId; current.EndpointBinding = _torrent.EndpointBinding;
                if (scenario == "native-progress-invalid") current.Progress = 1.1;
                else current.ReportedHasMetadata = false;
                return current;
            });
        if (scenario == "history-missing") _history = [];
        if (scenario == "queue-active") _commands = new JArray(new JObject { ["id"] = 1, ["name"] = "ManualImport", ["status"] = "started" });
        var lateOwner = false;
        if (scenario is "other-owner" or "late-owner")
        {
            _config.TorrentClients["other"] = new() { Host = "other" };
            var other = new Mock<ITorrentClient>();
            other.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
                scenario == "other-owner" || lateOwner ? new TorrentInfo { Hash = _torrent.Hash, ClientInstanceId = "other" } : null);
            _registry.Setup(r => r.GetClient("other")).Returns(other.Object);
            if (scenario == "late-owner")
            {
                var queueReads = 0;
                var fileReadsAfterFinalQueue = 0;
                _afterQueueRead = () => queueReads++;
                _client.Setup(c => c.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
                {
                    // The mapped-history proof performs its final inventory read after its second
                    // empty queue read. The next inventory is the changed-source fingerprint reread.
                    if (queueReads >= 2 && ++fileReadsAfterFinalQueue == 2) lateOwner = true;
                    return _files;
                });
            }
        }
        if (scenario == "endpoint-changed") _afterHistoryRead = () => _torrent.EndpointBinding = new string('B', 64);
        var expectedReceipt = original;
        if (scenario == "receipt-changed") _afterQueueRead = () =>
        {
            receipt.CheckedAt++;
            MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
            expectedReceipt = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        };
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, _config);
        var generic = ArrImportService.LibraryBindingIssue("Arr", _torrent);
        var legacy = new OperationalIssueReport("import.legacy-binding", "automation", "Historical claim", "", "",
            ArrInstance: "Arr", ClientInstance: "fixture", SubjectType: "torrent", SubjectId: "DOWNLOAD");
        await reporter.ReportAsync(legacy);
        await reporter.ReportAsync(generic);
        await _db.OperationalIssues.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.FirstObserved, DateTime.UtcNow.AddMinutes(-2))
            .SetProperty(row => row.LastObserved, DateTime.UtcNow.AddMinutes(-1)));
        if (consolidated) _config.ArrInstances["Arr"].Torrent.AutoDelete = true;
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, _db, _config,
            Mock.Of<ITorrentCacheService>(), importService: service, issues: reporter);
        var reconcile = typeof(TorrentProcessor).GetMethod("ReconcileUnboundImportAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        if (scenario == "late-owner")
        {
            (await service.ReconcileExistingImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(ImportRescueOutcome.Pending);
            lateOwner.Should().BeTrue("the sibling must appear during the final fingerprint inventory, not before");
        }
        else (await (Task<bool>)reconcile.Invoke(processor, [_torrent, library, "media", CancellationToken.None])!).Should().BeFalse();
        var old = await _db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == legacy.Code);
        old.ResolvedAt.HasValue.Should().Be(consolidated);
        var current = await _db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == generic.Code);
        if (consolidated)
        {
            current.ResolvedAt.Should().NotBeNull("exact historical import was verified without a new import");
            (await TorrentLibraryIdentity.UnverifiedImportRows(_db, _torrent).AnyAsync()).Should().BeFalse();
            library.Imported.Should().BeTrue();
            library.AutoDeletePendingAddedOn.Should().Be(_torrent.AddedOn, "retain configured cleanup intent but never dispatch while source is held");
            Receipt().Files.Single().PayloadStamp.Should().Be(receipt.Files.Single().PayloadStamp);
            (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent, default,
                registry: _registry.Object)).Should().BeFalse();
            _posts.Should().BeEmpty();
            return;
        }
        current.ResolvedAt.Should().BeNull();
        current.Impact.Should().Be(generic.Impact);
        (await _db.OperationalRepairAttempts.AsNoTracking().AnyAsync(row => row.IssueId == old.Id)).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(expectedReceipt);
        (await TorrentLibraryIdentity.UnverifiedImportRows(_db, _torrent).AnyAsync()).Should().BeTrue();
        ImportPlanReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("stale", false)]
    [InlineData("other-endpoint", false)]
    [InlineData("readded", false)]
    [InlineData("receipt-changed", false)]
    [InlineData("other-subject", false)]
    [InlineData("other-arr", false)]
    public async Task ProcessorPreservesOnlyFreshRecoveringSourceEvidenceForTheExactClaim(string scenario, bool represented)
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        _queueClear = true;
        var historical = ImportEvent(1, "episode.mkv");
        historical["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        _history = [historical];
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        var receipt = Receipt();
        receipt.NativePathKeys = false;
        receipt.Files.Single().NativeOwnedPath = null;
        MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
        var original = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        var library = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            Category = "media",
            ArrInstance = "Arr",
            Imported = true,
            TorrentAddedOn = _torrent.AddedOn
        };
        _db.TorrentLibrary.Add(library);
        await _db.SaveChangesAsync();
        _torrent.State = "downloading"; _torrent.Progress = .5; _torrent.AmountLeft = 2;
        _files[0].Progress = .5;
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, _config);
        var generic = ArrImportService.LibraryBindingIssue("Arr", _torrent);
        var marker = ArrImportService.RecoveringImportScope(_torrent, original, _config.Revision);
        var actionable = ArrImportService.LibraryBindingIssue("Arr", _torrent, recoveringPayload: true, recoveryScope: marker);
        await reporter.ReportAsync(actionable);
        await _db.OperationalIssues.Where(row => row.Code == actionable.Code).ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.FirstObserved, DateTime.UtcNow.AddMinutes(-2))
            .SetProperty(row => row.LastObserved, DateTime.UtcNow.AddMinutes(-1)));
        if (scenario != "fresh") _history = [];
        var expectedReceipt = original;
        if (scenario is "other-endpoint" or "readded" or "receipt-changed" or "other-subject" or "other-arr")
        {
            var foreignTorrent = new TorrentInfo
            {
                ClientInstanceId = _torrent.ClientInstanceId,
                Hash = _torrent.Hash,
                Category = _torrent.Category,
                SavePath = _torrent.SavePath,
                ContentPath = _torrent.ContentPath,
                State = _torrent.State,
                AddedOn = scenario == "readded" ? _torrent.AddedOn + 1 : _torrent.AddedOn,
                EndpointBinding = scenario == "other-endpoint" ? new string('B', 64) : _torrent.EndpointBinding
            };
            var unrelated = scenario switch
            {
                "other-endpoint" or "readded" => ArrImportService.LibraryBindingIssue("Arr", foreignTorrent, recoveringPayload: true,
                    recoveryScope: ArrImportService.RecoveringImportScope(foreignTorrent, original, _config.Revision)),
                "other-subject" => actionable with { SubjectId = "OTHER" },
                "other-arr" => actionable with { ArrInstance = "Other" },
                _ => actionable
            };
            _afterHistoryRead = () =>
            {
                if (scenario == "receipt-changed")
                {
                    receipt.CheckedAt++;
                    MaintenancePersistence.Write(_db, PlanKey(_torrent), receipt);
                    expectedReceipt = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
                }
                reporter.ReportAsync(unrelated).GetAwaiter().GetResult();
            };
        }
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, _db, _config,
            Mock.Of<ITorrentCacheService>(), importService: service, issues: reporter);
        var reconcile = typeof(TorrentProcessor).GetMethod("ReconcileUnboundImportAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        (await (Task<bool>)reconcile.Invoke(processor, [_torrent, library, "media", CancellationToken.None])!).Should().BeFalse();
        var current = await _db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == generic.Code
            && row.ArrInstance == generic.ArrInstance && row.ClientInstance == generic.ClientInstance && row.SubjectId == generic.SubjectId);
        current.ResolvedAt.Should().BeNull();
        current.Impact.Should().Be(represented ? actionable.Impact : generic.Impact);
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(expectedReceipt);
        (await TorrentLibraryIdentity.UnverifiedImportRows(_db, _torrent).AnyAsync()).Should().BeTrue();
        ImportPlanReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("downloading", 0.5, 1L, true)]
    [InlineData("downloading", 0.5, null, false)]
    [InlineData("downloading", 0.5, 0L, false)]
    [InlineData("downloading", 1, 1L, false)]
    [InlineData("missingFiles", 0.5, 1L, false)]
    [InlineData("stoppedDL", 0.5, 1L, false)]
    public void RecoveringImportedPayloadRequiresPositivePartialNativeObservation(string state, double progress, long? remaining, bool expected)
    {
        var torrent = new TorrentInfo { State = state, Progress = progress };
        if (remaining.HasValue) torrent.AmountLeft = remaining.Value;
        ArrImportService.IsRecoveringImportedPayload(torrent).Should().Be(expected);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("alternate-marker", false)]
    [InlineData("missing-marker", false)]
    [InlineData("replaced-before-cas", false)]
    public async Task RecoveringIssueConsolidationRequiresTheExactVisibleEvidenceAtMutation(string scenario, bool consolidated)
    {
        var interceptor = new RepresentedIssueReplacement();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(
            new SqliteConnectionStringBuilder { DataSource = Path.Combine(_root, "state.db"), Pooling = false }.ToString())
            .AddInterceptors(interceptor).Options);
        await using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var clock = new Clock();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, _config, clock);
        var legacy = new OperationalIssueReport("import.legacy-binding", "automation", "Historical claim", "", "",
            ArrInstance: "Arr", ClientInstance: "fixture", SubjectType: "torrent", SubjectId: "DOWNLOAD");
        var underlying = ArrImportService.LibraryBindingIssue("Arr", _torrent, recoveringPayload: true,
            recoveryScope: "source-recovery:" + new string('A', 64));
        var alternate = ArrImportService.LibraryBindingIssue("Arr", _torrent, recoveringPayload: true,
            recoveryScope: "source-recovery:" + new string('B', 64));
        await reporter.ReportAsync(legacy);
        clock.Now = clock.Now.AddSeconds(1);
        var watermark = clock.Now.UtcDateTime;
        clock.Now = clock.Now.AddSeconds(1);
        await reporter.ReportAsync(scenario switch
        {
            "alternate-marker" => alternate,
            "missing-marker" => underlying with { Evidence = null },
            _ => underlying
        });
        await db.OperationalIssues.Where(row => row.Code == underlying.Code).ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.FirstObserved, clock.Now.UtcDateTime.AddMinutes(-1)));
        interceptor.Replacement = scenario == "replaced-before-cas" ? JsonSerializer.Serialize(alternate.Evidence) : null;
        var applied = await reporter.ConsolidateRepresentedAsync(legacy, underlying, watermark,
            "Consolidated; fault remains active", underlying.Evidence!.Detail!, default);
        applied.Should().Be(consolidated);
        if (scenario == "replaced-before-cas") interceptor.Replaced.Should().BeTrue();
        var saved = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == legacy.Code);
        saved.ResolvedAt.HasValue.Should().Be(consolidated);
        (await db.OperationalRepairAttempts.AsNoTracking().AnyAsync(row => row.IssueId == saved.Id)).Should().BeFalse();
    }

    private sealed class RepresentedIssueReplacement : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        internal string? Replacement { get; set; }
        internal bool Replaced { get; private set; }
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Replacement != null && command.CommandText.Contains("UPDATE torrentarr_operational_issues AS redundant", StringComparison.Ordinal))
            {
                // Simulate a replacement at the transactional SQL boundary, after pre-read verification.
                await using var update = command.Connection!.CreateCommand();
                update.Transaction = command.Transaction;
                update.CommandText = "UPDATE torrentarr_operational_issues SET EvidenceJson=$json WHERE Code='import.library-binding'";
                var value = update.CreateParameter(); value.ParameterName = "$json"; value.Value = Replacement;
                update.Parameters.Add(value);
                await update.ExecuteNonQueryAsync(cancellationToken);
                Replacement = null; Replaced = true;
            }
            return result;
        }
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("other-client", false)]
    [InlineData("other-arr", false)]
    [InlineData("other-subject", false)]
    [InlineData("other-cause", false)]
    [InlineData("underlying-missing", false)]
    [InlineData("underlying-old", false)]
    [InlineData("underlying-resolved", false)]
    [InlineData("underlying-dismissed", false)]
    [InlineData("underlying-too-new", false)]
    [InlineData("hidden-thumbnail", false)]
    [InlineData("hidden-migration", false)]
    [InlineData("newer-redundant", false)]
    public async Task RepresentedIssueConsolidationRequiresCurrentExactActionableIssue(string scenario, bool consolidated)
    {
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        var clock = new Clock();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, _config, clock);
        var legacy = new OperationalIssueReport("import.legacy-binding", "automation", "Historical claim", "", "",
            ArrInstance: "Arr", ClientInstance: "fixture", SubjectType: "torrent", SubjectId: "DOWNLOAD");
        var underlying = ArrImportService.LibraryBindingIssue("Arr", _torrent, missingPayload: true);
        underlying = scenario switch
        {
            "hidden-thumbnail" => underlying with { Code = "thumbnail.fetch" },
            "hidden-migration" => underlying with { Code = "config.migration" },
            _ => underlying
        };
        await reporter.ReportAsync(legacy);
        if (scenario == "underlying-old") await reporter.ReportAsync(underlying);
        clock.Now = clock.Now.AddSeconds(1);
        var watermark = clock.Now.UtcDateTime;
        clock.Now = clock.Now.AddSeconds(1);
        if (scenario is not ("underlying-missing" or "underlying-old"))
        {
            var observed = scenario switch
            {
                "other-client" => underlying with { ClientInstance = "other" },
                "other-arr" => underlying with { ArrInstance = "Other" },
                "other-subject" => underlying with { SubjectId = "OTHER" },
                "other-cause" => underlying with { Impact = "Different unresolved failure" },
                "underlying-dismissed" => underlying with { Severity = "warning" },
                _ => underlying
            };
            await reporter.ReportAsync(observed);
            if (scenario != "underlying-too-new")
                await _db.OperationalIssues.Where(row => row.Code == observed.Code)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FirstObserved, clock.Now.UtcDateTime.AddSeconds(-30)));
            if (scenario == "underlying-resolved") await reporter.ResolveAsync(observed);
            if (scenario == "underlying-dismissed")
                await _db.OperationalIssues.Where(row => row.Code == observed.Code)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DismissedAt, clock.Now.UtcDateTime));
        }
        if (scenario == "newer-redundant") await reporter.ReportAsync(legacy);
        await reporter.ConsolidateRepresentedAsync(legacy, underlying, watermark, "Consolidated; fault remains active");
        var saved = await _db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == legacy.Code);
        saved.ResolvedAt.HasValue.Should().Be(consolidated);
        if (consolidated) saved.Resolution.Should().Be("Consolidated; fault remains active");
        (await _db.OperationalRepairAttempts.AsNoTracking().AnyAsync(row => row.IssueId == saved.Id)).Should().BeFalse();
    }

    [Theory]
    [InlineData("radarr", "alternate")]
    [InlineData("sonarr", "alternate")]
    [InlineData("radarr", "original")]
    [InlineData("sonarr", "original")]
    [InlineData("radarr", "parsed-multiple")]
    [InlineData("sonarr", "parsed-multiple")]
    [InlineData("radarr", "external-id")]
    [InlineData("sonarr", "external-id")]
    [InlineData("radarr", "imdb-id")]
    [InlineData("radarr", "known-id")]
    [InlineData("radarr", "parsed-internal-id")]
    [InlineData("sonarr", "parsed-episodes")]
    [InlineData("radarr", "malformed-alternate")]
    [InlineData("sonarr", "malformed-alternate")]
    [InlineData("radarr", "malformed-id")]
    [InlineData("sonarr", "malformed-parsed-alias")]
    [InlineData("radarr", "managed-entity")]
    [InlineData("sonarr", "managed-entity")]
    public void HistoricalAbsenceRejectsManagedAliasesAndMalformedEvidence(string type, string scenario)
    {
        var movie = type == "radarr";
        var entity = movie ? "movie" : "series";
        var info = new JObject { [movie ? "movieTitle" : "seriesTitle"] = "Example Title" };
        var parsed = new JObject { [movie ? "parsedMovieInfo" : "parsedEpisodeInfo"] = info };
        var idField = movie ? "tmdbId" : "tvdbId";
        var catalog = new JObject { ["id"] = 10, ["title"] = "Unrelated", [idField] = 100, ["imdbId"] = "tt12345" };
        var known = new HashSet<int>();
        switch (scenario)
        {
            case "alternate": catalog["alternateTitles"] = new JArray(new JObject { ["title"] = "Éxample-title" }); break;
            case "original": catalog["originalTitle"] = "Example Title"; break;
            case "parsed-multiple":
                if (movie) info["movieTitles"] = new JArray("Unrelated");
                else info["seriesTitleInfo"] = new JObject { ["allTitles"] = new JArray("Unrelated") };
                break;
            case "external-id": info[idField] = 100; break;
            case "imdb-id": info["imdbId"] = "TT12345"; break;
            case "known-id": known.Add(10); break;
            case "parsed-internal-id": parsed[entity + "Id"] = 10; break;
            case "parsed-episodes": parsed["episodes"] = new JArray(new JObject { ["id"] = 1 }); break;
            case "malformed-alternate": catalog["alternateTitles"] = new JArray(new JObject { ["title"] = 123 }); break;
            case "malformed-id": info[idField] = "100"; break;
            case "malformed-parsed-alias": info["seriesTitleInfo"] = new JObject { ["allTitles"] = new JArray(123) }; break;
            case "managed-entity": parsed[entity] = new JObject { ["id"] = 99 }; break;
        }
        (ArrImportService.HistoricalMediaAbsencePredicate(type, known, parsed)?.Invoke(catalog) == true).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OrphanRetirementDoesNotRequireBlocklistRulesAndNeverDispatchesWhileHnrProtected(bool hnrClear, bool? newerReport)
    {
        _torrent.EndpointBinding = new string('A', 64);
        var owner = _config.ArrInstances["Arr"];
        owner.ArrErrorCodesToBlocklist = [];
        owner.Torrent.RescueBlockedImports = true;
        _queueRows = new JArray(new JObject
        {
            ["id"] = 5,
            ["downloadId"] = _torrent.Hash,
            ["downloadClient"] = "Torrent client",
            ["status"] = "completed",
            ["trackedDownloadStatus"] = "warning",
            ["trackedDownloadState"] = "importBlocked",
            ["sizeleft"] = 0,
            ["outputPath"] = "/arr/Pack"
        });
        _resources["downloadclient"] = DownloadClientRoute("Torrent client", "fixture");
        _resources["remotepathmapping"] = new JArray();
        _resources["series"] = new JArray();
        _resources["parse"] = new JObject { ["parsedEpisodeInfo"] = new JObject { ["seriesTitle"] = "Example" } };
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, _config);
        var incident = new OperationalIssueReport("torrent.removal.OrphanedCompletedQueue", "automation", "Retirement blocked", "Old incident", "Retry",
            ArrInstance: "Arr", ClientInstance: "fixture", SubjectType: "torrent", SubjectId: _torrent.Hash.ToUpperInvariant(), Severity: "warning");
        var retired = false;
        RegisteredTorrentClient? registered = null;
        if (newerReport.HasValue)
        {
            await reporter.ReportAsync(incident);
            var native = new Mock<Torrentarr.Infrastructure.ApiClients.QBittorrent.QBittorrentClient>("fixture", 8080, "user", "password", false, "fixture", null);
            native.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).Returns(async () =>
            {
                if (!retired) return _torrent;
                if (newerReport == true) await reporter.ReportAsync(incident with { Impact = "New incarnation" });
                return null;
            });
            native.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => [_torrent]);
            registered = new RegisteredTorrentClient(native.Object);
            _torrent.EndpointBinding = registered.EndpointBinding;
            _registry.Setup(registry => registry.GetClient("fixture")).Returns(registered);
            _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = registered });
        }
        using var registration = registered;
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(service => service.EvaluateRemovalAsync(_torrent, TorrentRemovalIntent.OrphanedCompletedQueue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(hnrClear ? new RemovalDecision([]) : new RemovalDecision([new("hnr.protected", "Protected", "Wait")]));
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(service => service.RemoveOrphanedCompletedTorrentAsync(_torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<CancellationToken>()))
            .Returns(async (TorrentInfo _, Func<CancellationToken, Task<bool>> verify, CancellationToken token) =>
            {
                (await verify(token)).Should().BeTrue();
                retired = true;
                return new SafeDeletionResult(true, true, 0);
            });
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, seedingService: seeding.Object, issues: newerReport.HasValue ? reporter : null);
        (await service.TryRetireOrphanedQueueAsync(owner, 5, _torrent, deletion.Object, default)).Should().Be(hnrClear);
        deletion.Verify(service => service.RemoveOrphanedCompletedTorrentAsync(_torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<CancellationToken>()), hnrClear ? Times.Once() : Times.Never());
        if (!hnrClear) _reads.Should().BeEmpty();
        _posts.Should().BeEmpty();
        if (newerReport.HasValue)
        {
            var saved = await _db.OperationalIssues.AsNoTracking().SingleAsync(row => row.Code == incident.Code);
            if (newerReport.Value) { saved.ResolvedAt.Should().BeNull(); saved.Impact.Should().Be("New incarnation"); }
            else saved.ResolvedAt.Should().NotBeNull();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandledOrphanDoesNotFallThroughToConfiguredRejectionOnSiblingQueueRows(bool configuredRejection)
    {
        _torrent.EndpointBinding = new string('A', 64);
        var owner = _config.ArrInstances["Arr"];
        owner.Torrent.RescueBlockedImports = false;
        owner.ArrErrorCodesToBlocklist = configuredRejection ? ["fixture rejection"] : [];
        JObject Row(int id)
        {
            var row = QueueRow(id, _torrent.ContentPath, "Torrent client", "importBlocked");
            row["status"] = "completed";
            row["trackedDownloadStatus"] = "warning";
            row["sizeleft"] = 0;
            row["statusMessages"] = JArray.FromObject(new[] { new { title = "Import", messages = new[] { "fixture rejection" } } });
            return row;
        }
        _queueRows = [Row(5), Row(6)];
        _resources["downloadclient"] = DownloadClientRoute("Torrent client", "fixture");
        _resources["series"] = new JArray();
        _resources["parse"] = new JObject { ["parsedEpisodeInfo"] = new JObject { ["seriesTitle"] = "Example" } };
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(service => service.EvaluateRemovalAsync(_torrent, TorrentRemovalIntent.OrphanedCompletedQueue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(service => service.RemoveOrphanedCompletedTorrentAsync(_torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                ConfigMutationGuard.HasCycleBudget(TimeSpan.FromMinutes(11)).Should().BeTrue("the 15-second queue-read deadline must not govern native removal");
                return new SafeDeletionResult(false, true, 0, "Wait", Deferred: true);
            });
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, clock: _clock, seedingService: seeding.Object);
        using var cycle = _config.BeginCycle(default, TimeSpan.FromMinutes(30));
        await new ArrSyncService(NullLogger<ArrSyncService>.Instance, _config, _db, _registry.Object, deletion.Object, imports: imports)
            .SyncQueueForTorrentCycleAsync("Arr", null, cycle.Token);
        deletion.Verify(service => service.RemoveOrphanedCompletedTorrentAsync(_torrent, It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<CancellationToken>()), Times.Once());
        // Initial queue sync, two orphan discoveries and the first orphan's two-read proof; no competing rejection resolution.
        _queueRequests.Should().HaveCount(5);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("queue-absent", true)]
    [InlineData("import-pending", true)]
    [InlineData("import-pending-estimate", true)]
    [InlineData("import-pending-changed-path", false)]
    [InlineData("restored", true)]
    [InlineData("still-orphan", false)]
    [InlineData("unknown-client", false)]
    [InlineData("malformed", false)]
    [InlineData("malformed-pending", false)]
    [InlineData("renamed", false)]
    [InlineData("unavailable", false)]
    [InlineData("newer-warning", false)]
    public async Task OrphanWarningClearsOnlyAfterVerifiedRecovery(string scenario, bool resolves)
    {
        _torrent.EndpointBinding = new string('A', 64);
        var owner = _config.ArrInstances["Arr"];
        var row = new JObject
        {
            ["id"] = 5,
            ["downloadId"] = _torrent.Hash,
            ["downloadClient"] = "Torrent client",
            ["status"] = "completed",
            ["trackedDownloadStatus"] = "warning",
            ["trackedDownloadState"] = "importBlocked",
            ["sizeleft"] = 0,
            ["outputPath"] = "/arr/Pack"
        };
        _queueRows = new JArray(row);
        _resources["downloadclient"] = DownloadClientRoute("Torrent client", "fixture");
        _resources["remotepathmapping"] = new JArray();
        _resources["series"] = new JArray();
        _resources["parse"] = new JObject { ["parsedEpisodeInfo"] = new JObject { ["seriesTitle"] = "Example" } };
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, _config);
        var issue = new OperationalIssueReport("torrent.removal.OrphanedCompletedQueue", "automation", "Retirement blocked", "", "",
            ArrInstance: "Arr", ClientInstance: "fixture", SubjectType: "torrent", SubjectId: "DOWNLOAD");
        await reporter.ReportAsync(issue);
        switch (scenario)
        {
            case "queue-absent": _queueRows = []; break;
            case "import-pending": row["trackedDownloadState"] = "importPending"; break;
            case "import-pending-estimate":
            case "import-pending-changed-path":
                row["trackedDownloadState"] = "importPending";
                row["estimatedCompletionTime"] = "2027-01-02T18:53:00Z";
                // The second response must be different, not merely the fixture after serialization.
                _afterQueueRead = () =>
                {
                    if (_queueRequests.Count != 1) return;
                    var replacement = (JObject)row.DeepClone();
                    if (scenario == "import-pending-estimate") replacement["estimatedCompletionTime"] = "2027-01-02T18:53:15Z";
                    else replacement["outputPath"] = "/arr/Changed";
                    _queueRows = [replacement];
                };
                break;
            case "restored":
                _resources["parse"] = new JObject { ["series"] = new JObject { ["id"] = 10 } };
                _resources["series"] = new JArray(new JObject
                {
                    ["id"] = 10,
                    ["tvdbId"] = 100,
                    ["title"] = "Example",
                    ["monitored"] = true,
                    ["qualityProfileId"] = 1
                });
                break;
            case "unknown-client": row["downloadClient"] = "Unknown"; break;
            case "malformed": row.Remove("trackedDownloadStatus"); break;
            case "malformed-pending": row["trackedDownloadState"] = "importPending"; row["status"] = "unrecognized"; break;
            case "renamed":
                row["trackedDownloadState"] = "importPending";
                _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
                {
                    var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentInfo>(Newtonsoft.Json.JsonConvert.SerializeObject(_torrent))!;
                    copy.EndpointBinding = _torrent.EndpointBinding;
                    copy.ClientInstanceId = _torrent.ClientInstanceId;
                    return copy;
                });
                _afterQueueRead = () => _torrent.Name = "Different title";
                break;
            case "unavailable": _failedGetRoute = "queue"; break;
            case "newer-warning":
                row["trackedDownloadState"] = "importPending";
                _afterQueueRead = () => reporter.ReportAsync(issue).GetAwaiter().GetResult();
                break;
        }
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        await service.ReconcileOrphanWarningsAsync(owner, null, default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync()).ResolvedAt.HasValue.Should().Be(resolves);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("radarr", "stale-output", true)]
    [InlineData("sonarr", "stale-output", true)]
    [InlineData("radarr", "unknown-route", false)]
    [InlineData("sonarr", "unnamed-route", false)]
    [InlineData("radarr", "changed-hash", false)]
    [InlineData("sonarr", "wrong-category", false)]
    public async Task DiscoverOrphanByNamedEndpointAndHashRatherThanHistoricalOutput(string type, string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        var owner = _config.ArrInstances["Arr"];
        owner.Type = type;
        var row = new JObject
        {
            ["id"] = 5,
            ["downloadId"] = _torrent.Hash,
            ["downloadClient"] = "Torrent client",
            ["status"] = "completed",
            ["trackedDownloadStatus"] = "warning",
            ["trackedDownloadState"] = "importBlocked",
            ["sizeleft"] = 0,
            ["outputPath"] = "/old/path/other"
        };
        _queueRows = new JArray(row);
        _resources["downloadclient"] = DownloadClientRoute("Torrent client", "fixture");
        if (scenario == "unknown-route") row["downloadClient"] = "Unknown";
        if (scenario == "unnamed-route") row.Remove("downloadClient");
        if (scenario == "changed-hash") row["downloadId"] = "other";
        if (scenario == "wrong-category") _torrent.Category = "other";
        var found = await Service().ResolveOrphanedQueueTorrentAsync(owner, 5, _torrent.Hash, default);
        (found != null).Should().Be(expected);
        if (found != null) found.AddedOn.Should().Be(_torrent.AddedOn);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("radarr", "absent", true)]
    [InlineData("sonarr", "absent", true)]
    [InlineData("radarr", "null", true)]
    [InlineData("sonarr", "zero", true)]
    [InlineData("radarr", "stale-positive", true)]
    [InlineData("sonarr", "existing-positive", false)]
    [InlineData("radarr", "parser-match", false)]
    [InlineData("sonarr", "catalog-match", false)]
    [InlineData("sonarr", "malformed-parent", false)]
    [InlineData("radarr", "ambiguous-parent", false)]
    [InlineData("sonarr", "associated-episode", false)]
    [InlineData("radarr", "active-import", false)]
    [InlineData("sonarr", "changed-queue", false)]
    [InlineData("radarr", "refreshed-estimate", true)]
    [InlineData("sonarr", "refreshed-estimate", true)]
    [InlineData("radarr", "changed-output", false)]
    [InlineData("radarr", "unknown-route", false)]
    [InlineData("sonarr", "unnamed-route", false)]
    [InlineData("radarr", "missing-size", false)]
    [InlineData("radarr", "no-queue", false)]
    [InlineData("radarr", "former-import", true)]
    public async Task OrphanedQueueRequiresFreshAuthoritativeAbsence(string type, string scenario, bool expected)
    {
        _torrent.EndpointBinding = new string('A', 64);
        _config.ArrInstances["Arr"].Type = type;
        var movie = type == "radarr";
        var parent = movie ? "movieId" : "seriesId";
        var entity = movie ? "movie" : "series";
        var row = new JObject
        {
            ["id"] = 5,
            ["downloadId"] = _torrent.Hash,
            ["downloadClient"] = "Torrent client",
            ["status"] = "completed",
            ["trackedDownloadStatus"] = "warning",
            ["trackedDownloadState"] = "importBlocked",
            ["sizeleft"] = 0,
            ["outputPath"] = "/arr/Pack"
        };
        _resources["downloadclient"] = DownloadClientRoute("Torrent client", "fixture");
        _resources["remotepathmapping"] = new JArray();
        _resources[entity] = new JArray();
        var parsed = new JObject
        {
            [movie ? "parsedMovieInfo" : "parsedEpisodeInfo"] =
            new JObject { [movie ? "movieTitle" : "seriesTitle"] = "Example" }
        };
        _resources["parse"] = parsed;
        _queueRows = new JArray(row);
        var library = new JObject
        {
            ["id"] = 10,
            [movie ? "tmdbId" : "tvdbId"] = 123,
            ["title"] = "Unrelated",
            ["monitored"] = true,
            ["qualityProfileId"] = 1
        };
        if (movie) library["hasFile"] = false;
        switch (scenario)
        {
            case "null": row[parent] = JValue.CreateNull(); break;
            case "zero": row[parent] = 0; break;
            case "stale-positive": row[parent] = 10; break;
            case "existing-positive": row[parent] = 10; _resources[entity] = new JArray(library); break;
            case "parser-match": parsed[entity] = new JObject { ["id"] = 10 }; break;
            case "catalog-match": library["title"] = "Example"; _resources[entity] = new JArray(library); break;
            case "malformed-parent": row[parent] = "0"; break;
            case "ambiguous-parent": row["MovieId"] = 0; break;
            case "associated-episode": row["episodeId"] = 5; break;
            case "active-import": _commands = new JArray(new JObject { ["id"] = 10, ["name"] = "ManualImport", ["status"] = "started", ["body"] = new JObject() }); break;
            case "changed-queue":
                _afterCommandRead = () => { if (_queueRequests.Count == 1) row["trackedDownloadState"] = "importPending"; };
                break;
            case "refreshed-estimate":
                row["estimatedCompletionTime"] = "2027-01-02T18:53:00Z";
                _afterCommandRead = () => { if (_queueRequests.Count == 1) row["estimatedCompletionTime"] = "2027-01-02T18:53:15Z"; };
                break;
            case "changed-output":
                _afterCommandRead = () => { if (_queueRequests.Count == 1) row["outputPath"] = "/arr/Changed"; };
                break;
            case "unknown-route": row["downloadClient"] = "Unknown"; break;
            case "unnamed-route": row.Remove("downloadClient"); break;
            case "missing-size": row.Remove("sizeleft"); break;
            case "no-queue": _queueRows = []; break;
            case "former-import":
                _db.TorrentLibrary.Add(new()
                {
                    Hash = _torrent.Hash,
                    QbitInstance = _torrent.ClientInstanceId,
                    Category = "media",
                    ArrInstance = "Arr",
                    Imported = true,
                    TorrentAddedOn = _torrent.AddedOn,
                    AutoDeletePendingAddedOn = _torrent.AddedOn
                });
                await _db.SaveChangesAsync();
                break;
        }
        (await Service().OrphanedQueueStillVerifiedAsync(_config.ArrInstances["Arr"], 5, _torrent, default)).Should().Be(expected);
        _posts.Should().BeEmpty();
        if (scenario == "former-import") (await _db.TorrentLibrary.SingleAsync()).Imported.Should().BeTrue();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    public void HistoricalAbsenceAcceptsStockOmittedEntityAndUnrelatedAliases(string type)
    {
        var movie = type == "radarr";
        var info = new JObject { [movie ? "movieTitle" : "seriesTitle"] = "Example Title" };
        var parsed = new JObject { [movie ? "parsedMovieInfo" : "parsedEpisodeInfo"] = info };
        var catalog = new JObject
        {
            ["id"] = 10,
            ["title"] = "Unrelated",
            ["originalTitle"] = "Another",
            ["alternateTitles"] = new JArray(new JObject { ["title"] = "Other" })
        };
        ArrImportService.HistoricalMediaAbsencePredicate(type, new HashSet<int>(), parsed)!(catalog).Should().BeTrue();
    }

    [Fact]
    public async Task OrdinaryHistoricalClaimUsesCurrentImportHistoryWithoutCatalogOrParser()
    {
        AddEpisode("episode.mkv", [1], 1000);
        _torrent.EndpointBinding = new string('A', 64);
        _db.TorrentLibrary.Add(new()
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            Category = "media",
            ArrInstance = "Arr",
            Imported = true,
            TorrentAddedOn = _torrent.AddedOn
        });
        await _db.SaveChangesAsync();
        _queueClear = true;
        var imported = ImportEvent(1, "episode.mkv");
        imported["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        _history = [imported];
        _client.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            _torrent.Tags = TorrentTags.Imported;
            return true;
        });
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, _db, _config,
            Mock.Of<ITorrentCacheService>(), importService: Service());
        await processor.ImportTorrentAsync(_torrent.Hash, _torrent.ClientInstanceId);
        var library = await _db.TorrentLibrary.AsNoTracking().SingleAsync();
        library.ClientEndpointBinding.Should().Be(_torrent.EndpointBinding);
        _torrent.Tags.Should().Be(TorrentTags.Imported);
        _reads.Should().Contain("history/since").And.NotContain("parse").And.NotContain("series");
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task CachedHistoricalDispositionCannotConcealConflictingImportReceipts()
    {
        AddEpisode("episode.mkv", [1], 1000);
        _torrent.EndpointBinding = new string('A', 64);
        _db.TorrentLibrary.Add(new()
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            Category = "media",
            ArrInstance = "Arr",
            Imported = true,
            TorrentAddedOn = _torrent.AddedOn
        });
        await _db.SaveChangesAsync();
        _resources["parse"] = new JObject { ["parsedEpisodeInfo"] = new JObject { ["seriesTitle"] = "Example" } };
        _resources["series"] = new JArray();
        _queueRows = new JArray(new JObject
        {
            ["id"] = 5,
            ["downloadId"] = "download",
            ["status"] = "completed",
            ["trackedDownloadState"] = "importBlocked",
            ["outputPath"] = "/arr/Pack"
        });
        (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", default)).Should().Be(HistoricalImportDisposition.Verified);
        var plan = new ImportPlanReceipt
        {
            Hash = _torrent.Hash,
            Client = _torrent.ClientInstanceId,
            ClientEndpointBinding = _torrent.EndpointBinding,
            Instance = "Arr",
            Server = ArrActivityTracking.ServerKey(_config.ArrInstances["Arr"]),
            Type = "sonarr",
            AddedOn = _torrent.AddedOn,
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath,
            NativePathKeys = true,
            State = "confirmed",
            Files = [new() { State = "confirmed", SubmittedAt = 3, Source = "source", Path = "/downloads/Pack/episode.mkv",
                NativeOwnedPath = "/downloads/Pack/episode.mkv", OwnedPath = "/downloads/Pack/episode.mkv", ParentId = 10, MediaIds = [1] }]
        };
        MaintenancePersistence.Write(_db, PlanKey(_torrent), plan);
        plan.Files[0].MediaIds = [2];
        MaintenancePersistence.Write(_db, ImportPlanReceipt.Key(_torrent), plan);
        (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", default, cachedOnly: true)).Should().Be(HistoricalImportDisposition.Unverified);
        (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", default)).Should().Be(HistoricalImportDisposition.Unverified);
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task PersistedHistoricalProofRetriesIssueResolutionWithoutClosingNewerFailure()
    {
        AddEpisode("episode.mkv", [1], 1000);
        _torrent.EndpointBinding = new string('A', 64);
        _db.TorrentLibrary.Add(new()
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            Category = "media",
            ArrInstance = "Arr",
            Imported = true,
            TorrentAddedOn = _torrent.AddedOn
        });
        await _db.SaveChangesAsync();
        _resources["parse"] = new JObject { ["parsedEpisodeInfo"] = new JObject { ["seriesTitle"] = "Example" } };
        _resources["series"] = new JArray();
        _queueRows = new JArray(new JObject
        {
            ["id"] = 5,
            ["downloadId"] = "download",
            ["status"] = "completed",
            ["trackedDownloadState"] = "importBlocked",
            ["outputPath"] = "/arr/Pack"
        });
        await using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, _config, _clock);
        var library = ArrImportService.LibraryBindingIssue("Arr", _torrent);
        var legacy = library with { Code = "import.legacy-binding" };
        _clock.Now = DateTimeOffset.UtcNow.AddMinutes(-1);
        await reporter.ReportAsync(library);
        // Persist without reporting recovery, simulating a crash between DB proof and issue resolution.
        (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(HistoricalImportDisposition.Verified);
        _clock.Now = DateTimeOffset.UtcNow.AddMinutes(1);
        await reporter.ReportAsync(legacy);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, reporter, clock: _clock);
        // Deployments and identical config publications advance the in-memory revision,
        // but must not reopen an independently verified historical claim.
        _config.Apply(_config, _config.Revision + 1);
        _reads.Clear();
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None, cachedOnly: true))
            .Should().Be(HistoricalImportDisposition.Current);
        _reads.Should().BeEmpty();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == library.Code)).ResolvedAt.Should().NotBeNull();
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == legacy.Code)).ResolvedAt.Should().BeNull();
        // A temporary upstream error during an overdue recheck retains, but never
        // grants authorization from, the last verified observation.
        var key = ArrImportService.HistoricalDispositionKey(_torrent);
        var proof = JObject.Parse(MaintenancePersistence.ReadRaw(_db, key)!);
        proof["CheckedAt"] = DateTime.UtcNow.AddHours(-1);
        _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={proof.ToString(Newtonsoft.Json.Formatting.None)} WHERE Key={key}");
        _failedGetRoute = "series";
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None, cachedOnly: true))
            .Should().Be(HistoricalImportDisposition.Pending);
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None))
            .Should().Be(HistoricalImportDisposition.Pending);
        var pending = JObject.Parse(MaintenancePersistence.ReadRaw(_db, key)!);
        pending["Disposition"]!.Value<string>().Should().Be("retry-pending");
        JToken.DeepEquals(pending["LastVerified"], proof).Should().BeTrue();
        _reads.Clear();
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None))
            .Should().Be(HistoricalImportDisposition.Pending);
        _reads.Should().BeEmpty();
        _failedGetRoute = null;
        // A lower-level current import failure must not be retired by the later
        // historical check's timestamp; only the caller's earlier watermark may do so.
        _clock.Now = DateTimeOffset.UtcNow;
        await reporter.ReportAsync(ArrImportService.LibraryBindingIssue("Arr", _torrent, changedPayload: true));
        _clock.Now = DateTimeOffset.UtcNow.AddMinutes(1);
        pending["CheckedAt"] = DateTime.UtcNow.AddMinutes(-2);
        _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={pending.ToString(Newtonsoft.Json.Formatting.None)} WHERE Key={key}");
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None))
            .Should().Be(HistoricalImportDisposition.Current);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == library.Code)).ResolvedAt.Should().BeNull();
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None, cachedOnly: true)).Should().Be(HistoricalImportDisposition.Unverified);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == library.Code)).ResolvedAt.Should().BeNull();
        var verified = JObject.Parse(MaintenancePersistence.ReadRaw(_db, key)!);
        verified["CheckedAt"] = DateTime.UtcNow.AddHours(-1);
        _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={verified.ToString(Newtonsoft.Json.Formatting.None)} WHERE Key={key}");
        _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Torrentarr.Infrastructure.Http.DependencyHttpException(FailureDiagnostics.Create("qBit", "files", "connection")));
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(HistoricalImportDisposition.Pending);
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None, cachedOnly: true))
            .Should().Be(HistoricalImportDisposition.Unverified, "the independent source issue must continue ordinary recovery even during the historical retry wait");
        _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>())).ReturnsAsync(() => _files);
        _config.ArrInstances["Arr"].Torrent.RescueBlockedImports = false;
        _failedGetRoute = "series";
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None))
            .Should().Be(HistoricalImportDisposition.Unverified);
        (await service.TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None, cachedOnly: true))
            .Should().Be(HistoricalImportDisposition.Unverified);
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("removed", true)]
    [InlineData("radarr-removed", true)]
    [InlineData("refreshed-estimate", true)]
    [InlineData("radarr-refreshed-estimate", true)]
    [InlineData("changed-historical-path", false)]
    [InlineData("changed-historical-status", false)]
    [InlineData("managed", false)]
    [InlineData("parsed-owner", false)]
    [InlineData("active-command", false)]
    [InlineData("different-incarnation", false)]
    [InlineData("queue-not-complete", false)]
    [InlineData("catalog-failed", false)]
    [InlineData("catalog-added-during-final-queue", false)]
    [InlineData("parse-changed-during-final-queue", false)]
    [InlineData("native-name-changed-during-final-queue", false)]
    [InlineData("native-name-changed-during-final-files", false)]
    [InlineData("native-error-during-final-files", false)]
    [InlineData("native-incomplete-during-final-files", false)]
    [InlineData("native-completion-changed-during-final-files", false)]
    [InlineData("missing-file", false)]
    public async Task HistoricalImportClaimRetainedWithoutCreatingImportConfirmation(string scenario, bool expected)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _torrent.EndpointBinding = new string('A', 64);
        _db.TorrentLibrary.Add(new()
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            Category = "media",
            ArrInstance = "Arr",
            Imported = true,
            TorrentAddedOn = scenario == "different-incarnation" ? 2 : _torrent.AddedOn
        });
        await _db.SaveChangesAsync();
        var radarr = scenario.StartsWith("radarr-", StringComparison.Ordinal);
        if (radarr) _config.ArrInstances["Arr"].Type = "radarr";
        var entity = radarr ? "movie" : "series";
        _resources["parse"] = new JObject
        {
            [radarr ? "parsedMovieInfo" : "parsedEpisodeInfo"] = new JObject { [radarr ? "movieTitle" : "seriesTitle"] = "Example" },
            [entity] = scenario == "parsed-owner" ? new JObject { ["id"] = 10 } : JValue.CreateNull()
        };
        _resources[entity] = scenario == "managed"
            ? new JArray(new JObject
            {
                ["id"] = 10,
                ["tvdbId"] = 100,
                ["title"] = "Example",
                ["monitored"] = true,
                ["qualityProfileId"] = 1
            })
            : new JArray();
        _queueRows = new JArray(new JObject
        {
            ["id"] = 5,
            ["downloadId"] = "download",
            ["status"] = scenario == "queue-not-complete" ? "downloading" : "completed",
            ["trackedDownloadState"] = "importBlocked",
            ["outputPath"] = "/arr/Pack"
        });
        if (scenario is "refreshed-estimate" or "radarr-refreshed-estimate" or "changed-historical-path" or "changed-historical-status")
        {
            _queueRows[0]!["estimatedCompletionTime"] = "2027-01-02T18:53:00Z";
            _afterQueueRead = () =>
            {
                if (_queueRequests.Count != 1) return;
                var replacement = (JObject)_queueRows[0]!.DeepClone();
                if (scenario == "changed-historical-path") replacement["outputPath"] = "/arr/Changed";
                else if (scenario == "changed-historical-status") replacement["trackedDownloadState"] = "importPending";
                else replacement["estimatedCompletionTime"] = "2027-01-02T18:53:15Z";
                _queueRows = [replacement];
            };
        }
        if (scenario == "active-command") _commands = new JArray(new JObject { ["id"] = 1, ["name"] = "ManualImport", ["status"] = "started" });
        if (scenario == "catalog-failed") _failedGetRoute = "series";
        if (scenario == "catalog-added-during-final-queue") _afterQueueRead = () =>
        {
            if (_queueRequests.Count == 2)
                _resources["series"] = new JArray(new JObject
                {
                    ["id"] = 10,
                    ["tvdbId"] = 100,
                    ["title"] = "Localized title",
                    ["monitored"] = true,
                    ["qualityProfileId"] = 1,
                    ["alternateTitles"] = new JArray(new JObject { ["title"] = "Example" })
                });
        };
        if (scenario == "parse-changed-during-final-queue") _afterQueueRead = () =>
        {
            if (_queueRequests.Count == 2)
                _resources["parse"] = new JObject { ["parsedEpisodeInfo"] = new JObject { ["seriesTitle"] = "Another title" } };
        };
        if (scenario == "native-name-changed-during-final-queue") _afterQueueRead = () =>
        {
            if (_queueRequests.Count == 2)
                _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentInfo
                {
                    Hash = _torrent.Hash,
                    ClientInstanceId = _torrent.ClientInstanceId,
                    Category = _torrent.Category,
                    EndpointBinding = _torrent.EndpointBinding,
                    AddedOn = _torrent.AddedOn,
                    CompletionOn = _torrent.CompletionOn,
                    Progress = 1,
                    AmountLeft = 0,
                    State = _torrent.State,
                    ContentPath = _torrent.ContentPath,
                    SavePath = _torrent.SavePath,
                    Tags = _torrent.Tags,
                    Name = "Renamed"
                });
        };
        var fileReads = 0;
        if (scenario.EndsWith("-during-final-files", StringComparison.Ordinal))
            _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                if (++fileReads == 2)
                    _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentInfo
                    {
                        Hash = _torrent.Hash,
                        ClientInstanceId = _torrent.ClientInstanceId,
                        Category = _torrent.Category,
                        EndpointBinding = _torrent.EndpointBinding,
                        AddedOn = _torrent.AddedOn,
                        CompletionOn = scenario == "native-completion-changed-during-final-files" ? _torrent.CompletionOn + 1 : _torrent.CompletionOn,
                        Progress = scenario == "native-incomplete-during-final-files" ? 0.5 : 1,
                        AmountLeft = scenario == "native-incomplete-during-final-files" ? 2 : 0,
                        State = scenario == "native-error-during-final-files" ? "missingFiles" : _torrent.State,
                        ContentPath = _torrent.ContentPath,
                        SavePath = _torrent.SavePath,
                        Tags = _torrent.Tags,
                        Name = scenario == "native-name-changed-during-final-files" ? "Renamed" : _torrent.Name
                    });
                return _files;
            });
        if (scenario == "missing-file") _files[0].Progress = 0.5;
        (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(expected
            ? HistoricalImportDisposition.Verified : HistoricalImportDisposition.Unverified);
        if (scenario is "catalog-added-during-final-queue" or "parse-changed-during-final-queue")
        {
            _queueRequests.Should().HaveCount(2);
            _reads.Count(route => route == "parse").Should().Be(2);
            _reads.Count(route => route == "series").Should().Be(2);
        }
        if (scenario == "native-name-changed-during-final-queue")
        {
            _queueRequests.Should().HaveCount(2);
            _reads.Count(route => route == "parse").Should().Be(1);
        }
        if (scenario.EndsWith("-during-final-files", StringComparison.Ordinal))
        {
            fileReads.Should().Be(2);
            _queueRequests.Should().HaveCount(2);
            _reads.Count(route => route == "parse").Should().Be(1);
        }
        var disposition = MaintenancePersistence.ReadRaw(_db, ArrImportService.HistoricalDispositionKey(_torrent));
        (disposition != null && JObject.Parse(disposition)["Disposition"]?.Value<string>() == "historical-media-not-managed").Should().Be(expected);
        if (expected)
        {
            _reads.Clear();
            (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(HistoricalImportDisposition.Current);
            _reads.Should().BeEmpty();
            // A confirmed contradiction invalidates pending authority even when
            // a later check encounters a transient upstream error in the same scope.
            var key = ArrImportService.HistoricalDispositionKey(_torrent);
            var old = JObject.Parse(MaintenancePersistence.ReadRaw(_db, key)!);
            old["CheckedAt"] = DateTime.UtcNow.AddHours(-1);
            _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={old.ToString(Newtonsoft.Json.Formatting.None)} WHERE Key={key}");
            ((JObject)_resources["parse"])[entity] = new JObject { ["id"] = 10 };
            (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(HistoricalImportDisposition.Unverified);
            var rejected = JObject.Parse(MaintenancePersistence.ReadRaw(_db, key)!);
            rejected["CheckedAt"] = DateTime.UtcNow.AddHours(-1);
            _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={rejected.ToString(Newtonsoft.Json.Formatting.None)} WHERE Key={key}");
            _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new Torrentarr.Infrastructure.Http.DependencyHttpException(FailureDiagnostics.Create("qBit", "files", "connection")));
            (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(HistoricalImportDisposition.Unverified);
            // Simulate process loss after a checking marker was persisted but
            // before a negative result could be finalized. It cannot inherit authority.
            rejected["Disposition"] = "checking";
            rejected["PendingAuthority"] = false;
            _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={rejected.ToString(Newtonsoft.Json.Formatting.None)} WHERE Key={key}");
            (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(HistoricalImportDisposition.Unverified);
            _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>())).ReturnsAsync(() => _files);
            // The changed config independently invalidates the previous proof.
            _config.ArrInstances["Arr"].Torrent.RescueBlockedImports = false;
            (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(HistoricalImportDisposition.Unverified);
        }
        var library = await _db.TorrentLibrary.AsNoTracking().SingleAsync();
        library.Imported.Should().BeTrue();
        library.ClientEndpointBinding.Should().BeNull();
        // Negative attempts are paced independently; they never become successful disposition.
        if (!expected && disposition != null)
        {
            _reads.Clear();
            (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(HistoricalImportDisposition.Unverified);
            _reads.Should().BeEmpty();
        }
        (await _db.MaintenanceState.AnyAsync(row => row.Key == PlanKey(_torrent))).Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task HistoricalConfirmedPlanWithoutQueueIsPreserved(bool endpointChanged, bool expected)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _torrent.EndpointBinding = new string('A', 64);
        _db.TorrentLibrary.Add(new()
        {
            Hash = _torrent.Hash,
            QbitInstance = _torrent.ClientInstanceId,
            Category = "media",
            ArrInstance = "Arr",
            Imported = true,
            TorrentAddedOn = _torrent.AddedOn
        });
        await _db.SaveChangesAsync();
        var plan = new ImportPlanReceipt
        {
            Hash = _torrent.Hash,
            Client = _torrent.ClientInstanceId,
            Instance = "Arr",
            ClientEndpointBinding = endpointChanged ? new string('B', 64) : _torrent.EndpointBinding,
            Server = ArrActivityTracking.ServerKey(_config.ArrInstances["Arr"]),
            Type = "sonarr",
            AddedOn = _torrent.AddedOn,
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath,
            State = "confirmed",
            Files = [new() { State = "confirmed", Path = "/downloads/Pack/episode.mkv", Source = "/arr/Pack/episode.mkv",
                OwnedPath = "/downloads/Pack/episode.mkv", MediaIds = [1], SubmittedAt = 2 }]
        };
        MaintenancePersistence.Write(_db, PlanKey(_torrent), plan);
        var original = MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent));
        _queueClear = true;
        _resources["series"] = new JArray();
        _resources["parse"] = new JObject { ["parsedEpisodeInfo"] = new JObject { ["seriesTitle"] = "Example" } };

        (await Service().TryReconcileHistoricalImportAsync(_torrent, "media", CancellationToken.None)).Should().Be(expected
            ? HistoricalImportDisposition.Verified : HistoricalImportDisposition.Unverified);
        MaintenancePersistence.ReadRaw(_db, PlanKey(_torrent)).Should().Be(original);
        ImportPlanReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();
        (await TorrentLibraryIdentity.UnverifiedImportRows(_db, _torrent).AnyAsync()).Should().BeTrue();
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("active-command")]
    [InlineData("anonymous-row")]
    [InlineData("changed-mapping")]
    [InlineData("same-hash-copy")]
    public async Task ConfirmedMappedHistoryDoesNotAuthorizeEarlierPayloadAcrossFreshUncertainty(string changed)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _preview.Clear();
        await Service().TriggerImportAsync(_torrent, "media");
        AddDownloadClientRoute("Torrent client", "fixture");
        _queueClear = true;
        var mapping = new JObject { ["host"] = "fixture", ["remotePath"] = "/downloads/Pack", ["localPath"] = "/arr/mapped" };
        _resources["remotepathmapping"] = new JArray(mapping);
        var imported = ImportEvent(1, "episode.mkv");
        imported["data"]!["droppedPath"] = "/arr/mapped/episode.mkv";
        _history = [imported];

        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        Receipt().Files.Single().MappedHistorySource!.DroppedPath.Should().Be("/arr/mapped/episode.mkv");
        using var restarted = OpenDb();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
            default, registry: _registry.Object)).Should().BeTrue();

        if (changed == "active-command")
            _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "started",
                ["body"] = new JObject { ["name"] = "ManualImport", ["downloadId"] = _torrent.Hash } }];
        else if (changed == "anonymous-row")
        {
            var anonymous = QueueRow(88, "/arr/mapped");
            anonymous["downloadId"] = JValue.CreateNull();
            _queueRows = [anonymous];
        }
        else if (changed == "changed-mapping") mapping["localPath"] = "/arr/no-longer-matching";
        else if (changed == "same-hash-copy") AddDownloadClientRoute("Torrent client", "fixture", sameHashCopy: true);

        var clear = changed == "clear";
        (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().Be(clear);
        (await Service(restarted).TryRescueImportAsync(_torrent, "media")).Should().Be(clear ? ImportRescueOutcome.Confirmed : ImportRescueOutcome.Pending);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(restarted, _client.Object, _config, _torrent,
            default, registry: _registry.Object)).Should().Be(clear);
        _client.Setup(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var removalSeeding = new Mock<ISeedingService>();
        removalSeeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentRemovalIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([]));
        (await TorrentStateCommands.DeleteRecordAsync(restarted, _client.Object, _config, _torrent,
            TorrentStateCommands.Delete, TorrentRemovalIntent.SeedingLimit, removalSeeding.Object, default, _registry.Object)).Should().Be(clear);
        _client.Verify(client => client.DeleteTorrentsAsync(It.Is<List<string>>(hashes => hashes.SequenceEqual(new[] { _torrent.Hash })),
            false, It.IsAny<CancellationToken>()), clear ? Times.Once() : Times.Never());
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportEvidenceFailureReportsTheEndpointWithoutQueryValues()
    {
        AddEpisode("episode.mkv", [1], 1000);
        _failedGetRoute = "manualimport";
        var issues = new Mock<IOperationalIssueReporter>();
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object,
            _db, issues: issues.Object, clock: _clock);

        var result = await service.TriggerImportAsync(_torrent, "media");

        result.Success.Should().BeFalse();
        _posts.Should().BeEmpty();
        issues.Verify(reporter => reporter.ReportAsync(It.Is<OperationalIssueReport>(issue =>
            issue.Code == "import.preflight" && issue.Evidence != null
            && issue.Evidence.Failure != null && issue.Evidence.Failure.Operation == "GET api/v3/manualimport"),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce());
    }

    [Fact]
    public async Task InventoryRecoveryFencesHistoryEvenWhenPreviewOmitsTheFirstVerifiedPayload()
    {
        AddEpisode("episode.mkv", [1], 1000);
        _preview.Clear();
        _queueClear = true;
        _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("inventory unavailable"));
        await Service().TriggerImportAsync(_torrent, "media");
        Receipt().AwaitingInitialPayloadProof.Should().BeTrue();
        Receipt().Files.Single().OwnedPath.Should().BeEmpty();

        Advance(60);
        var outageEvent = ImportEvent(1, "episode.mkv");
        outageEvent["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        Advance();
        var sameSecondEvent = ImportEvent(1, "episode.mkv");
        sameSecondEvent["id"] = 1002;
        sameSecondEvent["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        _history = [outageEvent, sameSecondEvent];
        _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _files);
        using var restarted = OpenDb();
        await Service(restarted).TriggerImportAsync(_torrent, "media");
        var firstFence = _clock.Now.ToUnixTimeSeconds() + 1;
        Receipt().Files.Single().PayloadStamp.Should().NotBeEmpty();
        Receipt().Files.Single().HistoryNotBefore.Should().Be(firstFence);
        (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();

        Advance();
        await Service(restarted).TriggerImportAsync(_torrent, "media");
        Receipt().Files.Single().HistoryNotBefore.Should().Be(firstFence);
        (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();

        var fresh = ImportEvent(1, "episode.mkv");
        fresh["id"] = 1003;
        fresh["data"]!["droppedPath"] = "/downloads/Pack/episode.mkv";
        _history.Add(fresh);
        (await Service(restarted).IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        Receipt().AwaitingInitialPayloadProof.Should().BeFalse();
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessorUsesMappedStorageAndPassesClientIdentityToImportService()
    {
        _torrent.EndpointBinding = new string('A', 64);
        AddEpisode("episode.mkv", [1], 1000);
        _db.TorrentLibrary.Add(new() { Hash = _torrent.Hash, Category = "media", ArrInstance = "Arr", QbitInstance = "fixture", TorrentAddedOn = 1 });
        await _db.SaveChangesAsync();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, _registry.Object, _db, _config,
            Mock.Of<ITorrentCacheService>(), importService: Service());
        await processor.ImportTorrentAsync(_torrent.Hash, "fixture");
        _posts.Should().ContainSingle();
        (await _db.TorrentLibrary.SingleAsync()).ImportSubmittedAt.Should().NotBeNull();
        (await _db.TorrentLibrary.SingleAsync()).Imported.Should().BeFalse();
    }

    [Fact]
    public async Task UnnamedActiveCommandCannotProveImportInactive()
    {
        AddEpisode("episode.mkv", [1], 1000);
        _commands = [new JObject { ["id"] = 123, ["status"] = "started" }];
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sonarr", "seriesId")]
    [InlineData("radarr", "movieId")]
    [InlineData("lidarr", "artistId")]
    [InlineData("readarr", "authorId")]
    public async Task StockRenameFileIDsDoNotObscureImportInactivity(string type, string entity)
    {
        var arr = _config.ArrInstances["Arr"];
        arr.Type = type;
        _queueClear = true;
        var body = new JObject { ["name"] = "RenameFiles", [entity] = 10, ["files"] = new JArray(101, 102) };
        _commands = [new JObject { ["id"] = 43, ["name"] = "RenameFiles", ["status"] = "started", ["body"] = body }];
        (await ArrImportService.IsImportInactiveAsync(_config, arr, _torrent, default)).Should().BeTrue();
        (await ArrImportService.FreshImportClearanceAsync(_config, _registry.Object, _client.Object, _torrent, default)).Should().BeTrue();
        _reads.Should().Contain("command");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData("stock-rename", true)]
    [InlineData("matching-command-id", false)]
    [InlineData("matching-body-id", false)]
    [InlineData("unrelated-body-id", true)]
    [InlineData("string-id", false)]
    [InlineData("zero-id", false)]
    [InlineData("negative-id", false)]
    [InlineData("overflow-id", false)]
    [InlineData("float-id", false)]
    [InlineData("null-id", false)]
    [InlineData("mixed-ids", false)]
    [InlineData("case-alias", false)]
    [InlineData("duplicate-field", false)]
    [InlineData("invalid-id-field", false)]
    [InlineData("unknown-command", false)]
    [InlineData("import-integer-files", false)]
    [InlineData("import-matching-files", false)]
    [InlineData("import-anonymous-files", false)]
    [InlineData("import-other-files", true)]
    public async Task RenameFileEvidenceDoesNotHideAnActiveImportOrBlockVerifiedConfirmation(string scenario, bool confirmed)
    {
        AddEpisode("episode.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _queueClear = true;
        _history = [ImportEvent(1, "episode.mkv")];
        var body = new JObject { ["name"] = "RenameFiles", ["seriesId"] = 10, ["files"] = new JArray(101, 102) };
        var command = new JObject { ["id"] = 43, ["name"] = "RenameFiles", ["status"] = "started", ["body"] = body };
        _commands = [command];
        switch (scenario)
        {
            case "matching-command-id": command["downloadId"] = _torrent.Hash; break;
            case "matching-body-id": body["downloadClientId"] = _torrent.Hash; break;
            case "unrelated-body-id": body["downloadId"] = "other"; break;
            case "string-id": body["files"] = new JArray("101"); break;
            case "zero-id": body["files"] = new JArray(0); break;
            case "negative-id": body["files"] = new JArray(-1); break;
            case "overflow-id": body["files"] = new JArray((long)int.MaxValue + 1); break;
            case "float-id": body["files"] = new JArray(1.0); break;
            case "null-id": body["files"] = new JArray(JValue.CreateNull()); break;
            case "mixed-ids": body["files"] = new JArray(101, new JObject()); break;
            case "case-alias": body["Files"] = body["files"]!.DeepClone(); body.Remove("files"); break;
            case "duplicate-field": body["Files"] = body["files"]!.DeepClone(); break;
            case "invalid-id-field": body["downloadId"] = 12; break;
            case "unknown-command": command["name"] = body["name"] = "UnknownCommand"; break;
            case "import-integer-files": command["name"] = body["name"] = "ManualImport"; break;
            case "import-matching-files":
            case "import-anonymous-files":
            case "import-other-files":
                // A stock rename must not hide a distinct active import later in the inventory.
                _commands = [command, new JObject { ["id"] = 44, ["name"] = "ManualImport", ["status"] = "started",
                    ["body"] = new JObject { ["files"] = new JArray(scenario == "import-anonymous-files" ? new JObject()
                        : new JObject { ["downloadId"] = scenario == "import-matching-files" ? _torrent.Hash : "other" }) } }];
                break;
        }
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should()
            .Be(confirmed ? ImportRescueOutcome.Confirmed : ImportRescueOutcome.Pending);
        Receipt().State.Should().Be(confirmed ? "confirmed" : "pending");
        (await ArrImportService.FreshImportClearanceAsync(_config, _registry.Object, _client.Object, _torrent, default)).Should().Be(confirmed);
        _posts.Should().ContainSingle();
        if (!confirmed)
        {
            _commands = [];
            Advance(61);
            (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
            _posts.Should().ContainSingle();
        }
    }

    [Theory]
    [InlineData(42, "other", true)]
    [InlineData(43, "download", true)]
    [InlineData(43, "other", false)]
    public async Task FirstImportConfirmationRequiresNoActiveMatchingCommand(int id, string hash, bool hold)
    {
        AddEpisode("episode.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        var pendingBefore = Receipt();
        _queueClear = true;
        _history = [ImportEvent(1, "episode.mkv")];
        _commands = [new JObject { ["id"] = id, ["name"] = "ManualImport", ["status"] = "started",
            ["body"] = new JObject { ["downloadId"] = hash } }];
        Advance(61);
        (await Service().TryRescueImportAsync(_torrent, "media")).Should()
            .Be(hold ? ImportRescueOutcome.Pending : ImportRescueOutcome.Confirmed);
        Receipt().State.Should().Be(hold ? "pending" : "confirmed");
        if (hold)
        {
            var checkpoint = Receipt();
            var reads = _reads.Count;
            (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
            _reads.Should().HaveCount(reads, "immediate worker cycles must not repeat command/history/queue reads");
            checkpoint.CheckedAt.Should().Be(_clock.Now.ToUnixTimeSeconds());
            checkpoint.Files.Should().BeEquivalentTo(pendingBefore.Files, "an active import must never persist locally confirmed files");
            _commands[0]["status"] = "completed";
            Advance(59);
            (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
            _reads.Should().HaveCount(reads);
            Advance(1);
            (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
            Receipt().State.Should().Be("confirmed");
        }
        _commands = [new JObject { ["id"] = 55, ["name"] = "ManualImport", ["status"] = "started",
            ["body"] = new JObject { ["downloadId"] = _torrent.Hash } }];
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeFalse();
        _commands[0]["status"] = "completed";
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Confirmed);
        (await Service().IsImportedAsync(_torrent, "media", DateTimeOffset.UnixEpoch)).Should().BeTrue();
        _posts.Should().ContainSingle();
    }

    [Fact]
    public async Task ActiveImportCheckpointCannotReplaceNewerPendingReceipt()
    {
        AddEpisode("episode.mkv", [1], 1000);
        (await Service().TriggerImportAsync(_torrent, "media")).Success.Should().BeTrue();
        _queueClear = true;
        _history = [ImportEvent(1, "episode.mkv")];
        _commands = [new JObject { ["id"] = 42, ["name"] = "ManualImport", ["status"] = "started",
            ["body"] = new JObject { ["downloadId"] = _torrent.Hash } }];
        Advance(61);
        var newer = _clock.Now.ToUnixTimeSeconds() + 5;
        _afterCommandRead = () =>
        {
            _afterCommandRead = null;
            using var observer = OpenDb();
            var key = PlanKey(_torrent);
            var replacement = ImportPlanReceipt.Parse(observer.MaintenanceState.AsNoTracking().Single(row => row.Key == key).Data);
            replacement.CheckedAt = newer;
            replacement.Files.Single().Reason = "Newer observer evidence";
            MaintenancePersistence.Write(observer, key, replacement);
        };
        (await Service().TryRescueImportAsync(_torrent, "media")).Should().Be(ImportRescueOutcome.Pending);
        var held = Receipt();
        held.CheckedAt.Should().Be(newer);
        held.State.Should().Be("pending");
        held.Files.Single().Reason.Should().Be("Newer observer evidence");
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedImportFilesRequireEachDownloadIdentityUnlessWholeCommandIsScoped(bool anonymousFile)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _commands = [new JObject { ["id"] = 123, ["name"] = "ManualImport", ["status"] = "started",
            ["body"] = new JObject { ["files"] = new JArray(new JObject { ["downloadId"] = "other" },
                anonymousFile ? new JObject() : new JObject { ["downloadId"] = "other" }) } }];
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().HaveCount(anonymousFile ? 0 : 1);
    }

    [Fact]
    public async Task ActiveArrImportPreventsCompetingSubmission()
    {
        AddEpisode("episode.mkv", [1], 1000);
        _commands = [new JObject { ["id"] = 1, ["name"] = "ManualImport", ["status"] = "started", ["body"] = new JObject { ["downloadClientId"] = "download" } }];
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RechecksTorrentOwnershipAfterRefreshingImportEvidence(bool secondOwnerAppears)
    {
        AddEpisode("episode.mkv", [1], 1000);
        _config.TorrentClients["sibling"] = new() { Host = "sibling" };
        var sibling = new Mock<ITorrentClient>();
        _registry.Setup(registry => registry.GetClient("sibling")).Returns(sibling.Object);
        var fileReads = 0;
        _client.Setup(client => client.GetTorrentFilesAsync("download", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { fileReads++; return _files; });
        var duplicate = new TorrentInfo
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "sibling",
            Name = "Pack",
            AddedOn = 2,
            Category = "media",
            Progress = 1,
            State = "uploading",
            ContentPath = "/downloads/Pack",
            SavePath = "/downloads"
        };
        sibling.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => secondOwnerAppears && fileReads >= 2 ? [duplicate] : []);

        var result = await Service().TriggerImportAsync(_torrent, "media");

        fileReads.Should().BeGreaterThanOrEqualTo(2);
        if (secondOwnerAppears)
        {
            result.Deferred.Should().BeTrue();
            _posts.Should().BeEmpty();
        }
        else
        {
            _posts.Should().ContainSingle();
        }
    }

    [Fact]
    public async Task ChangedArrIdentityDuringPreflightPreventsSubmission()
    {
        AddEpisode("episode.mkv", [1], 1000);
        _changePreviewOnRefresh = true;
        _resources["episode/2"] = new JObject { ["id"] = 2, ["seriesId"] = 10, ["episodeFileId"] = 0, ["hasFile"] = false };
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
    }

    [Fact]
    public async Task MissingTorrentCanReconcilePositiveHistoryAfterRestartWithoutSubmitting()
    {
        AddEpisode("episode.mkv", [1], 1000);
        await Service().TriggerImportAsync(_torrent, "media");
        _history = [ImportEvent(1, "episode.mkv")]; _queueClear = true;
        Advance(61);
        _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        using var restarted = OpenDb();
        await Service(restarted).ReconcileImportRescuesAsync("media");
        Receipt().State.Should().Be("confirmed");
        _posts.Should().ContainSingle();
    }

    [Theory]
    [InlineData("sonarr", "empty")]
    [InlineData("sonarr", "missing-link")]
    [InlineData("sonarr", "partial")]
    [InlineData("sonarr", "wrong-parent")]
    [InlineData("sonarr", "wrong-link")]
    [InlineData("sonarr", "coerced")]
    [InlineData("sonarr", "duplicate")]
    [InlineData("sonarr", "missing-counts")]
    [InlineData("sonarr", "shared")]
    [InlineData("sonarr", "valid")]
    [InlineData("lidarr", "empty")]
    [InlineData("lidarr", "missing-link")]
    [InlineData("lidarr", "partial")]
    [InlineData("lidarr", "wrong-parent")]
    [InlineData("lidarr", "wrong-link")]
    [InlineData("lidarr", "coerced")]
    [InlineData("lidarr", "duplicate")]
    [InlineData("lidarr", "missing-counts")]
    [InlineData("lidarr", "shared")]
    [InlineData("lidarr", "valid")]
    [InlineData("lidarr", "legacy-release-count")]
    [InlineData("lidarr", "multi-track")]
    public async Task ReplacementRequiresCompleteLinkedSiblingInventory(string type, string scenario)
    {
        _config.ArrInstances["Arr"].Type = type;
        var sonarr = type == "sonarr";
        var multi = scenario == "multi-track";
        var candidate = AddEpisode(sonarr ? "one.mkv" : "one.flac", multi ? [1, 2] : [1], 1000, 900, 900);
        var field = sonarr ? "episodeFileId" : "trackFileId";
        var parent = sonarr ? "seriesId" : "artistId";
        if (!sonarr)
        {
            candidate.Remove("series"); candidate.Remove("episodes");
            candidate["artist"] = new JObject { ["id"] = 10 };
            candidate["album"] = new JObject { ["id"] = 20 };
            candidate["albumReleaseId"] = 30;
            candidate["tracks"] = new JArray((multi ? new[] { 1, 2 } : [1]).Select(id => new JObject { ["id"] = id, ["albumId"] = 20 }));
            _resources["artist/10"] = new JObject { ["id"] = 10, ["qualityProfileId"] = 1 };
            _resources["trackfile/101"] = new JObject { ["id"] = 101, ["customFormatScore"] = 900, ["artistId"] = 10, ["albumId"] = 20 };
        }
        JObject Sibling(int id, int fileId) => new()
        {
            ["id"] = id,
            [parent] = 10,
            [field] = fileId,
            ["hasFile"] = fileId > 0,
            ["albumId"] = 20
        };
        var first = Sibling(1, 101);
        var second = Sibling(2, scenario is "partial" or "shared" or "multi-track" ? 101 : 0);
        if (sonarr) _resources["episode/2"] = second;
        else
        {
            _resources["track?trackIds=1"] = new JArray(first);
            _resources["track?trackIds=2"] = new JArray(second);
        }
        _siblingInventoryOverride = new JArray(first.DeepClone(), second.DeepClone());
        switch (scenario)
        {
            case "empty": _siblingInventoryOverride.Clear(); break;
            case "missing-link": ((JObject)_siblingInventoryOverride[1]!).Remove(field); break;
            case "partial": _siblingInventoryOverride.RemoveAt(1); break;
            case "wrong-parent": _siblingInventoryOverride[1]![parent] = 11; break;
            case "wrong-link": _siblingInventoryOverride[0]![field] = 999; break;
            case "coerced": _siblingInventoryOverride[1]![field] = "0"; break;
            case "duplicate": _siblingInventoryOverride.Add(first.DeepClone()); break;
            case "missing-counts": _missingSiblingCounts = true; break;
            case "legacy-release-count":
                _missingSiblingCounts = true;
                _resources["album/20"]["releases"]![0]!["trackCount"] = 2;
                break;
        }
        var result = await Service().TriggerImportAsync(_torrent, "media");
        var allowed = scenario is "valid" or "legacy-release-count" or "multi-track";
        result.Success.Should().Be(allowed, result.Message);
        _posts.Count.Should().Be(allowed ? 1 : 0);
        if (!allowed) Receipt().State.Should().Be("blocked");
    }

    [Theory]
    [InlineData("during-hnr")]
    [InlineData("after-claim-readded")]
    [InlineData("hnr-clearance-change")]
    [InlineData("hnr-counter-reset")]
    [InlineData("reporter-failure")]
    [InlineData("active-command-after-claim")]
    [InlineData("unknown-command-after-claim")]
    [InlineData("after-claim-file")]
    [InlineData("after-claim-priority")]
    [InlineData("after-claim-registry")]
    [InlineData("after-claim-config")]
    [InlineData("unchanged")]
    public async Task ImportClaimRevalidatesSourceAndCurrentIncarnationAfterAwait(string scenario)
    {
        AddEpisode("one.mkv", [1], 1000);
        _torrent.Ratio = 2;
        _torrent.SeedingTime = 3600;
        _torrent.ReportedDownloadPath = "";
        _torrent.ContentPath = "/downloads/Pack/one.mkv";
        var native = new PayloadCheckEndpoint(_torrent, () => _files);
        using var registered = new RegisteredTorrentClient(native);
        _torrent.EndpointBinding = registered.EndpointBinding;
        _registry.Setup(registry => registry.GetClient("fixture")).Returns(registered);
        _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = registered });
        var replacement = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentInfo>(Newtonsoft.Json.JsonConvert.SerializeObject(_torrent))!;
        replacement.ClientInstanceId = _torrent.ClientInstanceId;
        replacement.EndpointBinding = _torrent.EndpointBinding;
        replacement.AddedOn++;
        void Readd()
        {
            native.Current = replacement;
        }
        var arr = _config.ArrInstances["Arr"];
        arr.ImportMode = "Move"; arr.Torrent.RescueBlockedImports = false;
        var protection = new Mock<ISeedingService>();
        var clearanceCalls = 0;
        protection.Setup(service => service.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                clearanceCalls++;
                if (scenario == "during-hnr") Readd();
                if (scenario == "hnr-counter-reset" && clearanceCalls == 2)
                {
                    replacement.AddedOn = _torrent.AddedOn;
                    replacement.Ratio = 0;
                    replacement.SeedingTime = 0;
                    Readd();
                }
                return scenario != "hnr-clearance-change" || clearanceCalls == 1;
            });
        var issues = new Mock<IOperationalIssueReporter>();
        var activated = false;
        issues.Setup(reporter => reporter.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(issue => issue.Code == "import.preflight" && issue.ClientInstance == _torrent.ClientInstanceId), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                Receipt().State.Should().Be("pending");
                activated = true;
                switch (scenario)
                {
                    case "after-claim-readded": Readd(); break;
                    case "reporter-failure": throw new IOException("Fixture reporting failure");
                    case "active-command-after-claim":
                    case "unknown-command-after-claim":
                        _commands = [new JObject { ["id"] = 77, ["name"] = "ManualImport",
                            ["status"] = scenario == "active-command-after-claim" ? "started" : "futureStatus",
                            ["body"] = new JObject { ["downloadId"] = _torrent.Hash } }];
                        break;
                    case "after-claim-file": File.WriteAllText(Path.Combine(_root, "Pack", "one.mkv"), "changed payload"); break;
                    case "after-claim-priority": _files[0].Priority = 0; break;
                    case "after-claim-registry": _registry.Setup(registry => registry.GetClient("fixture")).Returns(Mock.Of<ITorrentClient>()); break;
                    case "after-claim-config": _config.Apply(_config, 2); break;
                }
            }).Returns(Task.CompletedTask);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object,
            _db, issues: issues.Object, clock: _clock, seedingService: protection.Object);
        var result = await service.TriggerImportAsync(_torrent, "media");
        var allowed = scenario == "unchanged";
        result.Success.Should().Be(allowed, result.Message);
        if (scenario != "during-hnr") activated.Should().BeTrue();
        _posts.Count.Should().Be(allowed ? 1 : 0);
        if (!allowed) _db.MaintenanceState.AsNoTracking().Where(row => row.Key == PlanKey(_torrent)).AsEnumerable()
            .Should().NotContain(row => ImportPlanReceipt.Parse(row.Data).State == "pending");
    }

    [Fact]
    public async Task ExistingMultiEpisodeFileCannotLoseUntargetedEpisodes()
    {
        AddEpisode("episode.mkv", [1], 1000, 900);
        _resources["episode/2"] = new JObject { ["id"] = 2, ["seriesId"] = 10, ["episodeFileId"] = 101, ["hasFile"] = true };
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
        Receipt().Files.Single().Reason.Should().Contain("outside");
    }

    [Fact]
    public async Task AmbiguousLocalPathAliasesCannotApproveTheFirstFile()
    {
        AddEpisode("A/episode.mkv", [1], 1000);
        AddEpisode("B/episode.mkv", [2], 1000);
        _preview.RemoveAt(1);
        _preview[0]!["path"] = Path.Combine(_root, "Pack", "episode.mkv");
        File.WriteAllText(Path.Combine(_root, "Pack", "episode.mkv"), "data");
        _config.TorrentClients["fixture"].Maintenance.PathMappings =
        [new() { ClientPath = "/downloads/Pack/A", LocalPath = Path.Combine(_root, "Pack") },
         new() { ClientPath = "/downloads/Pack/B", LocalPath = Path.Combine(_root, "Pack") }];
        await Service().TriggerImportAsync(_torrent, "media");
        _posts.Should().BeEmpty();
    }

    private JObject ImportEvent(int episodeId, string name) => new()
    {
        ["id"] = episodeId + 1000,
        ["downloadId"] = "download",
        ["episodeId"] = episodeId,
        ["seriesId"] = 10,
        ["authorId"] = 10,
        ["artistId"] = 10,
        ["albumId"] = 20,
        ["trackId"] = episodeId,
        ["movieId"] = episodeId,
        ["eventType"] = "downloadFolderImported",
        ["date"] = _clock.Now.ToString("O"),
        ["data"] = new JObject { ["droppedPath"] = "/arr/Pack/" + name }
    };

    private JArray SiblingInventory(string type) => type == "sonarr"
        ? new JArray(_resources.Where(pair => pair.Key.StartsWith("episode/", StringComparison.Ordinal)).Select(pair => pair.Value.DeepClone()))
        : new JArray(_resources.Where(pair => pair.Key.StartsWith("track?trackIds=", StringComparison.Ordinal)).SelectMany(pair => (JArray)pair.Value).Select(item => item.DeepClone()));

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().WaitAsync(_stop.Token); }
            catch (Exception) when (_stop.IsCancellationRequested) { break; }
            try
            {
                var route = context.Request.Url!.AbsolutePath.Split('/', 4).Last();
                _reads.Enqueue(route == "trackfile" ? route + context.Request.Url.Query : route);
                if (route == "queue") _queueRequests.Enqueue(context.Request.Url.PathAndQuery);
                JToken response;
                if ((route == _failedGetRoute || route == _failedAdditionalGetRoute) && context.Request.HttpMethod == "GET")
                {
                    context.Response.StatusCode = 500;
                    response = new JObject { ["message"] = "Fixture internal error." };
                }
                else if (route == "system/status") response = new JObject { ["version"] = _apiVersion == "v5" ? "5.0.0" : "4.0.0" };
                else if (route == "queue" && _rawQueueResponse != null)
                {
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(_rawQueueResponse), _stop.Token);
                    context.Response.Close();
                    continue;
                }
                else if (route == "queue")
                {
                    response = new JObject
                    {
                        ["page"] = 1,
                        ["pageSize"] = 100,
                        ["totalRecords"] = _queueRows?.Count ?? (_queueClear ? 0 : 1),
                        ["records"] = _queueRows ?? (_queueClear ? new JArray() : new JArray(new JObject { ["id"] = 5, ["downloadId"] = "download", ["status"] = "completed", ["outputPath"] = "/arr/Pack" }))
                    };
                    _afterQueueRead?.Invoke();
                }
                else if (route == "manualimport")
                {
                    _previewRequests.Enqueue(context.Request.Url.PathAndQuery);
                    var parameter = _apiVersion == "v5" ? "downloadIds" : "downloadId";
                    var wrongParameter = _apiVersion == "v5" ? "downloadId" : "downloadIds";
                    if (context.Request.QueryString[parameter] != "download" || context.Request.QueryString[wrongParameter] != null)
                    {
                        context.Response.StatusCode = 500;
                        response = new JObject { ["message"] = "Missing version-specific download parameter." };
                    }
                    else
                    {
                        if (++_previewReads > 1 && _changePreviewOnRefresh) _preview[0]!["episodes"] = new JArray(new JObject { ["id"] = 2 });
                        response = _preview.DeepClone();
                        _afterPreview?.Invoke();
                    }
                }
                else if (route == "history/since")
                {
                    response = _historyByEvent != null && int.TryParse(context.Request.QueryString["eventType"], out var eventType)
                        ? _historyByEvent.GetValueOrDefault(eventType, []).DeepClone() : _history.DeepClone();
                    _afterHistoryRead?.Invoke();
                }
                else if (route == "command" && context.Request.HttpMethod == "GET")
                {
                    response = _commands.DeepClone();
                    _afterCommandRead?.Invoke();
                }
                else if (route == "command")
                {
                    using var reader = new StreamReader(context.Request.InputStream);
                    _posts.Enqueue(JObject.Parse(await reader.ReadToEndAsync()));
                    _afterPost?.Invoke();
                    context.Response.StatusCode = _postStatus;
                    response = new JObject { ["id"] = 42, ["status"] = "queued" };
                }
                else if (route == "episode") response = _siblingInventoryOverride?.DeepClone() ?? SiblingInventory("sonarr");
                else if (route == "track" && context.Request.QueryString["albumId"] != null)
                    response = _siblingInventoryOverride?.DeepClone() ?? SiblingInventory("lidarr");
                else if (_resources.TryGetValue(route + context.Request.Url.Query, out var resource)
                    || _resources.TryGetValue(route, out resource))
                {
                    response = resource.DeepClone();
                    if (route == "remotepathmapping") _afterMappingRead?.Invoke();
                }
                else { context.Response.StatusCode = 404; response = new JObject(); }
                if (route is "series/10" or "album/20" && response is JObject parent)
                {
                    var sonarr = route == "series/10";
                    var noun = sonarr ? "Episode" : "Track";
                    var siblings = SiblingInventory(sonarr ? "sonarr" : "lidarr");
                    if (!_missingSiblingCounts && parent["statistics"] == null)
                        parent["statistics"] = new JObject
                        {
                            ["total" + noun + "Count"] = siblings.Count,
                            [noun.ToLowerInvariant() + "FileCount"] = siblings.Count(item => item[noun.ToLowerInvariant() + "FileId"]?.Value<int?>() is > 0)
                        };
                    if (!sonarr && parent["releases"] is JArray releases)
                        foreach (var release in releases.OfType<JObject>())
                        {
                            release["albumId"] ??= 20;
                            if (!_missingSiblingCounts) release["trackCount"] ??= siblings.Count;
                        }
                }
                var bytes = System.Text.Encoding.UTF8.GetBytes(response.ToString());
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(bytes, _stop.Token);
                context.Response.Close();
            }
            catch (Exception) when (_stop.IsCancellationRequested) { break; }
        }
    }

    // xUnit v2 invokes IAsyncLifetime, while nested fixtures use await using.
    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Close(); await _server;
        _db.Dispose(); _stop.Dispose(); Directory.Delete(_root, true);
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

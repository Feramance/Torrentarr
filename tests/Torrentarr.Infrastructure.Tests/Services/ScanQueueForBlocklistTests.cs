using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

/// <summary>
/// Tests for ArrSyncService.ScanQueueForBlocklistAsync.
/// status == completed, trackedDownloadStatus == warning, trackedDownloadState is pending/blocked import or a Readarr failed import,
/// and custom messages are exact; built-in upgrade rules recognize known Arr variants.
/// </summary>
public class ScanQueueForBlocklistTests
{
    private static (int Id, string? DownloadId, string? Status, string? TrackedDownloadStatus,
        string? TrackedDownloadState, string? OutputPath, List<StatusMessage>? StatusMessages)
        Item(int id, string? downloadId, string? status, string? trackedStatus, string? state,
            List<StatusMessage>? msgs, string? outputPath = null)
        => (id, downloadId, status, trackedStatus, state, outputPath, msgs);

    private static async Task<IReadOnlyList<int>> RunQueueAsync(ArrInstanceConfig cfg,
        IEnumerable<(int Id, string? DownloadId, string? Status, string? TrackedDownloadStatus,
            string? TrackedDownloadState, string? OutputPath, List<StatusMessage>? StatusMessages)> items,
        bool allowed = true, bool ambiguous = false, bool sonarrV5 = false, string? priorHold = null, bool resolvePriorHold = false,
        int? readarrPartialImportAfterChecks = null, bool newerPriorHold = false, string? otherBlocker = null, bool rawPriorHold = false,
        string? activeImportScenario = null)
    {
        var rows = items.Select(item => new
        {
            id = item.Id,
            downloadId = item.DownloadId,
            downloadClient = "qBit",
            status = item.Status,
            trackedDownloadStatus = item.TrackedDownloadStatus,
            trackedDownloadState = item.TrackedDownloadState,
            outputPath = item.OutputPath ?? "/downloads/" + item.DownloadId,
            statusMessages = item.StatusMessages?.Select(message => new { title = message.Title, messages = message.Messages }).ToArray(),
            movieId = item.Id,
            seriesId = item.Id,
            episodeId = sonarrV5 ? (int?)null : item.Id,
            episodeIds = sonarrV5 ? new[] { item.Id } : null,
            albumId = item.Id,
            bookId = item.Id
        }).ToArray();
        using var listener = LoopbackHttpListener.Start(out var port);
        cfg.URI = $"http://127.0.0.1:{port}";
        cfg.APIKey = Guid.NewGuid().ToString("N");
        if (string.IsNullOrEmpty(cfg.Type)) cfg.Type = "radarr";
        cfg.Category = "movies";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var blocklisted = new List<int>();
        var readarrHistoryChecks = 0;
        var commandReads = 0;
        var priorImportCycle = activeImportScenario != null;
        var requests = ServeAsync();

        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        config.TorrentClients["one"].Maintenance.RecycleBin.Enabled = false;
        if (ambiguous) config.TorrentClients["two"] = new() { Host = "sibling", ManagedCategories = ["movies"] };
        config.ArrInstances["Fixture"] = cfg;
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var issues = new Mock<IOperationalIssueReporter>();
        if (priorHold != null)
        {
            db.OperationalIssues.Add(new()
            {
                Code = "import.stalled-blocklist",
                ArrInstance = "Fixture",
                ClientInstance = "one",
                SubjectType = "torrent",
                SubjectId = rows.Single().downloadId!,
                LastObserved = DateTime.UtcNow.AddMinutes(newerPriorHold ? 1 : -1),
                EvidenceJson = rawPriorHold ? priorHold : JsonSerializer.Serialize(new IssueEvidence(Detail: priorHold))
            });
            await db.SaveChangesAsync();
        }
        var torrents = rows.Where(row => row.downloadId != null).DistinctBy(row => row.downloadId)
            .ToDictionary(row => row.downloadId!, row => new TorrentInfo
            {
                Hash = row.downloadId!,
                ClientInstanceId = "one",
                Category = "movies",
                AddedOn = 42,
                State = "stalledUP",
                Tags = "",
                Progress = 1,
                AmountLeft = 0,
                ContentPath = row.outputPath,
                SavePath = "/downloads"
            }, StringComparer.OrdinalIgnoreCase);
        var mappedRoot = TestPaths.CreateTempSubdirectory("queue-blocklist-");
        config.TorrentClients["one"].Maintenance.PathMappings = [new() { ClientPath = "/downloads", LocalPath = mappedRoot.FullName }];
        foreach (var torrent in torrents.Values) File.WriteAllText(Path.Combine(mappedRoot.FullName, torrent.Hash), "data");
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => new List<TorrentFileRecord> { new() { Name = hash, Index = 0, Size = 4, Priority = 1, Progress = 1 } });
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => torrents.GetValueOrDefault(hash));
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => torrents.Values.ToList());
        var clientDeletes = new List<int>();
        client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> hashes, bool _, CancellationToken _) =>
            {
                allowed.Should().BeTrue("HnR authorization must precede the test transport boundary");
                var hash = hashes.Should().ContainSingle().Which;
                var journal = db.MaintenanceState.AsNoTracking().AsEnumerable()
                    .Single(row => row.Key == QueueReceiptEndpointScope.Key(torrents[hash], "stalled-queue"));
                journal.Data.Should().Contain("\"Stage\":\"removing\"").And.Contain("\"ConfiguredQueueRejection\":true");
                clientDeletes.Add(rows.Single(row => row.downloadId == hash).id);
                return torrents.Remove(hash);
            });
        using var registered = new RegisteredTorrentClient(new BoundRemovalTestEndpoint(client.Object, config.TorrentClients["one"].Host, "one"));
        foreach (var torrent in torrents.Values) torrent.EndpointBinding = registered.EndpointBinding;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns(registered);
        var protection = new Mock<ISeedingService>();
        protection.Setup(service => service.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit,
            It.IsAny<CancellationToken>())).ReturnsAsync(allowed ? new RemovalDecision([])
                : new RemovalDecision(otherBlocker == null
                    ? [new("hnr.seed-time", "Seed time still required.", "Keep seeding.")]
                    : [new("hnr.seed-time", "Seed time still required.", "Keep seeding."), new(otherBlocker, "Other hold.", "Retry later.")]));
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(protection.Object).BuildServiceProvider();
        var mapper = new PathMappingService();
        var inventory = new TorrentInventoryService(registry.Object, config, mapper, NullLogger<TorrentInventoryService>.Instance);
        var deletion = new SafeDeletionService(registry.Object, inventory, mapper,
            config, NullLogger<SafeDeletionService>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, db, issues: priorHold == null ? null : issues.Object);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, registry.Object, deletion, imports: imports);
        try
        {
            if (priorImportCycle)
            {
                await imports.HandleConfiguredQueueRejectionAsync(cfg, rows.Single().id, torrents.Values.Single(), deletion, deadline.Token);
                issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.stalled-blocklist"
                    && r.Evidence!.Detail == priorHold), It.IsAny<CancellationToken>()), Times.Once());
                (await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key.EndsWith("|stalled-queue"))).Should().BeFalse();
                priorImportCycle = false;
            }
            await sync.SyncQueueAsync("Fixture", deadline.Token);
            if (!allowed && !ambiguous && activeImportScenario is not ("active" or "unknown"))
                protection.Verify(service => service.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit,
                    It.IsAny<CancellationToken>()), Times.AtLeastOnce);
            clientDeletes.Should().Equal(blocklisted, "only acknowledged, journaled torrent removals can blocklist the Arr row");
            if (priorHold != null)
                issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "import.stalled-blocklist"),
                    It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), resolvePriorHold ? Times.Once() : Times.Never());
            if (activeImportScenario == "recovered" && resolvePriorHold)
            {
                var prepared = (await db.MaintenanceState.AsNoTracking().ToListAsync()).Single(row => row.Key.EndsWith("|stalled-queue"));
                prepared.Data.Should().Contain("\"Stage\":\"prepared\"").And.Contain("\"InFlightRow\":null")
                    .And.Contain("\"NativeEndpointBinding\":\"" + registered.EndpointBinding + "\"");
            }
            if (rawPriorHold)
            {
                var oldHold = await db.OperationalIssues.AsNoTracking().SingleAsync();
                oldHold.EvidenceJson.Should().Be(priorHold);
                oldHold.ResolvedAt.Should().BeNull();
            }
            return blocklisted;
        }
        finally
        {
            listener.Close();
            await requests;
            mappedRoot.Delete(recursive: true);
        }

        async Task ServeAsync()
        {
            while (listener.IsListening)
            {
                HttpListenerContext request;
                try { request = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                var path = request.Request.Url!.AbsolutePath;
                var body = "[]";
                if (path.EndsWith("/api", StringComparison.Ordinal)) body = sonarrV5 ? """{"current":"v5"}""" : """{"current":"v3"}""";
                else if (path.EndsWith("/system/status", StringComparison.Ordinal)) body = sonarrV5 ? """{"version":"5.0.0.3190","appName":"Sonarr"}""" : """{"version":"4.0.0","appName":"Sonarr"}""";
                else if (path.EndsWith("/downloadclient", StringComparison.Ordinal))
                    body = JsonSerializer.Serialize(new[] { new
                    {
                        id = 19, name = "qBit", implementation = "QBittorrent",
                        fields = new[] { new { name = "host", value = (object)"fixture" },
                            new { name = "port", value = (object)new TorrentClientInstanceConfig().Port },
                            new { name = "useSsl", value = (object)false } }
                    } });
                else if (path.EndsWith("/queue", StringComparison.Ordinal))
                {
                    var records = rows.Where(row => !blocklisted.Contains(row.id)).ToArray();
                    body = JsonSerializer.Serialize(new { page = 1, pageSize = 1000, totalRecords = records.Length, records });
                }
                else if (activeImportScenario != null && path.EndsWith("/command", StringComparison.Ordinal))
                {
                    if (priorImportCycle && ++commandReads >= 2 || !priorImportCycle && activeImportScenario == "active")
                        body = JsonSerializer.Serialize(new[] { new { id = 1, name = "ManualImport", status = "started", body = new { downloadId = rows.Single().downloadId } } });
                    else if (!priorImportCycle && activeImportScenario == "unknown") body = "null";
                }
                else if (readarrPartialImportAfterChecks is { } checks && path.EndsWith("/history/since", StringComparison.Ordinal)
                    && request.Request.QueryString["eventType"] == "3" && readarrHistoryChecks++ >= checks)
                    body = JsonSerializer.Serialize(new[] { new { id = 80, eventType = "bookFileImported", downloadId = rows.Single().downloadId } });
                else if (request.Request.HttpMethod == "DELETE")
                {
                    request.Request.QueryString["removeFromClient"].Should().Be("false");
                    request.Request.QueryString["blocklist"].Should().Be("true");
                    blocklisted.Add(int.Parse(path.Split('/')[^1]));
                    body = "{}";
                }
                request.Response.ContentType = "application/json";
                request.Response.Close(System.Text.Encoding.UTF8.GetBytes(body), true);
            }
        }
    }

    [Theory]
    [InlineData("sonarr", "episode", ". New: [] (-1) do not improve on Existing: [HD] (20)", true)]
    [InlineData("radarr", "movie", ". AfterRename: [] (0) do not improve on Existing: [HDR] (5) even though BeforeRename: [HDR] (10) did.", true)]
    [InlineData("radarr", "movie", "", true)]
    [InlineData("radarr", "movie", ". New: unexpected text", false)]
    [InlineData("radarr", "episode", ". New: [] (-1) do not improve on Existing: [HD] (20)", false)]
    [InlineData("lidarr", "movie", ". New: [] (-1) do not improve on Existing: [HD] (20)", false)]
    public async Task Scan_RecognizesOnlyKnownUpgradeRejections(string type, string media, string suffix, bool shouldDelete)
    {
        var cfg = new ArrInstanceConfig
        {
            Type = type,
            ArrErrorCodesToBlocklist = ["Not a Custom Format upgrade for existing " + (type == "sonarr" ? "episode" : "movie") + " file(s)."]
        };
        var items = new[] { Item(42, "hashX", "completed", "warning", "importPending",
            [new StatusMessage { Messages = [$"Not a Custom Format upgrade for existing {media} file(s){suffix}"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        if (shouldDelete) deleted.Should().Equal(42);
        else deleted.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Not a preferred word upgrade for existing movie file(s)", true)]
    [InlineData("Not a Custom Format upgrade for existing movie file(s).", true)]
    [InlineData("not a custom format upgrade", true)]
    [InlineData("Not a Custom Format Upgrade in an unrelated context", false)]
    public async Task Scan_MigratedUpgradeRuleStillMatchesLegacyQueueMessage(string message, bool shouldDelete)
    {
        var cfg = new ArrInstanceConfig { Type = "radarr", ArrErrorCodesToBlocklist = ["Not a Custom Format upgrade for existing movie file(s)."] };
        var items = new[] { Item(42, "hashX", "completed", "warning", "importPending",
            [new StatusMessage { Messages = [message] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        if (shouldDelete) deleted.Should().Equal(42);
        else deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task Scan_EmptyBlocklist_NeverCallsDelete()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = [] };
        var items = new[] { Item(1, "abc", "completed", "warning", "importPending",
            [new StatusMessage { Messages = ["Corrupt video file"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("empty blocklist means scan is skipped entirely");
    }

    [Fact]
    public async Task Scan_StatusNotCompleted_ItemSkipped()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt video file"] };
        var items = new[] { Item(2, "h2", "downloading", "warning", "importPending",
            [new StatusMessage { Messages = ["Corrupt video file"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("status must be completed");
    }

    [Fact]
    public async Task Scan_TrackedStatusNotWarning_ItemSkipped()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt video file"] };
        var items = new[] { Item(2, "h2", "completed", "ok", "importPending",
            [new StatusMessage { Messages = ["Corrupt video file"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("trackedDownloadStatus must be warning");
    }

    [Theory]
    [InlineData("downloading")]
    [InlineData("importing")]
    [InlineData("imported")]
    [InlineData("failedPending")]
    public async Task Scan_NonRejectionState_ItemSkipped(string state)
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt video file"] };
        var items = new[] { Item(3, "h3", "completed", "warning", state,
            [new StatusMessage { Messages = ["Corrupt video file"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("only pending or blocked import rejections are eligible");
    }

    [Fact]
    public async Task Scan_ExactMessageMatch_DeleteCalled()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt video file"] };
        var items = new[] { Item(42, "hashX", "completed", "warning", "importPending",
            [new StatusMessage { Messages = ["Corrupt video file"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().ContainSingle().Which.Should().Be(42);
    }

    [Theory]
    [InlineData("importPending", true, true, false)]
    [InlineData("importBlocked", true, true, true)]
    [InlineData("importBlocked", true, false, true)]
    [InlineData("importBlocked", false, true, true)]
    public async Task SonarrBlockedRejectionRequiresConfiguredMessageAndHnrClearance(string state, bool configured, bool allowed, bool sonarrV5)
    {
        var cfg = new ArrInstanceConfig { Type = "sonarr", ArrErrorCodesToBlocklist = ["Not a Custom Format upgrade for existing episode file(s)."] };
        var message = configured ? "Not a Custom Format upgrade for existing episode file(s). New: [] (-1) do not improve on Existing: [HD] (20)"
            : "Series title mismatch; automatic import is not possible.";
        var deleted = await RunQueueAsync(cfg, [Item(42, "hashX", "completed", "warning", state,
            [new StatusMessage { Messages = [message] }])], allowed, sonarrV5: sonarrV5);
        if (configured && allowed) deleted.Should().ContainSingle().Which.Should().Be(42);
        else deleted.Should().BeEmpty();
    }

    [Theory]
    [InlineData("readarr", "completed", "warning", "importFailed", true, true, true)]
    [InlineData("readarr", "completed", "warning", "importFailed", true, false, false)]
    [InlineData("readarr", "completed", "warning", "importFailed", false, true, false)]
    [InlineData("readarr", "downloading", "warning", "importFailed", true, true, false)]
    [InlineData("readarr", "completed", "ok", "importFailed", true, true, false)]
    [InlineData("readarr", "completed", "warning", "downloading", true, true, false)]
    [InlineData("radarr", "completed", "warning", "importFailed", true, true, false)]
    public async Task ReadarrFailedImportRequiresConfiguredWarningAndHnrClearance(string kind, string status,
        string trackedStatus, string state, bool configured, bool allowed, bool expected)
    {
        var cfg = new ArrInstanceConfig { Type = kind, ArrErrorCodesToBlocklist = ["Not an upgrade for existing book file(s)"] };
        var message = configured ? "Not an upgrade for existing book file(s)" : "Unable to parse file";
        var deleted = await RunQueueAsync(cfg, [Item(42, "hashX", status, trackedStatus, state,
            [new StatusMessage { Messages = [message] }])], allowed);
        if (expected) deleted.Should().ContainSingle().Which.Should().Be(42);
        else deleted.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReadarrFailedImportNeverBlocklistsAnAlreadyPartiallyImportedDownload(int checksBeforeImport)
    {
        var cfg = new ArrInstanceConfig { Type = "readarr", ArrErrorCodesToBlocklist = ["Not an upgrade for existing book file(s)"] };
        var deleted = await RunQueueAsync(cfg, [Item(42, "hashX", "completed", "warning", "importFailed",
            [new StatusMessage { Messages = ["Not an upgrade for existing book file(s)"] }])], readarrPartialImportAfterChecks: checksBeforeImport);
        deleted.Should().BeEmpty("Readarr event 3 proves a book was imported even though the download has an importFailed warning");
    }

    [Theory]
    [InlineData("IOException: An affected Arr still has an active import; preserve its payload.", true, false, null, false, "recovered")]
    [InlineData("IOException: An affected Arr still has an active import; preserve its payload.", false, false, null, false, "active")]
    [InlineData("IOException: An affected Arr still has an active import; preserve its payload.", false, false, null, false, "unknown")]
    [InlineData("IOException: An affected Arr still has an active import; preserve its payload.", false, false, "database.timer-contention", false, "recovered")]
    [InlineData("IOException: An affected Arr queue row is not a configured rejection.", true)]
    [InlineData("SqliteException: SQLite Error 5: 'database is locked'.", true)]
    [InlineData("SqliteException: SQLite Error 6: 'database table is locked'.", true)]
    [InlineData("SqliteException: SQLite Error 19: 'constraint failed'.", false)]
    [InlineData("IOException: An earlier blocklist response is uncertain. Verify the Arr blocklist before retrying.", false)]
    [InlineData("IOException: Native removal requires verified file references across all torrent clients.", false)]
    [InlineData("SqliteException: SQLite Error 5: 'database is locked'.", false, true)]
    [InlineData("SqliteException: SQLite Error 5: 'database is locked'.", false, false, "database.timer-contention")]
    [InlineData("{broken", false, false, null, true)]
    [InlineData("null", false, false, null, true)]
    [InlineData("{\"Detail\":\"IOException: An affected Arr queue row is not a configured rejection.\",\"TorrentHashes\":[null]}", false, false, null, true)]
    public async Task VerifiedBlockedRejectionRetiresOnlyOldVerifiedLocalErrorsDuringHnrWait(string priorHold,
        bool resolvePriorHold, bool newerPriorHold = false, string? otherBlocker = null, bool rawPriorHold = false,
        string? activeImportScenario = null)
    {
        var cfg = new ArrInstanceConfig { Type = "sonarr", ArrErrorCodesToBlocklist = ["Not a Custom Format upgrade for existing episode file(s)."] };
        var deleted = await RunQueueAsync(cfg, [Item(42, "hashX", "completed", "warning", "importBlocked",
            [new StatusMessage { Messages = ["Not a Custom Format upgrade for existing episode file(s). New: [] (-1) do not improve on Existing: [HD] (20)"] }])],
            allowed: false, sonarrV5: true, priorHold: priorHold, resolvePriorHold: resolvePriorHold,
            newerPriorHold: newerPriorHold, otherBlocker: otherBlocker, rawPriorHold: rawPriorHold, activeImportScenario: activeImportScenario);
        deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task Scan_SubstringMessage_DoesNotMatch()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt video file"] };
        var items = new[] { Item(42, "hashX", "completed", "warning", "importPending",
            [new StatusMessage { Messages = ["Corrupt video file or severe data loss"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("qBitrr matches error messages exactly, not as substrings");
    }

    [Fact]
    public async Task Scan_MessageDoesNotContainCode_NoDelete()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt"] };
        var items = new[] { Item(5, "h5", "completed", "warning", "importPending",
            [new StatusMessage { Messages = ["No suitable files were found"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("message doesn't contain any blocklist code");
    }

    [Fact]
    public async Task Scan_NullStatusMessages_NoDelete()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt"] };
        var items = new[] { Item(6, "h6", "completed", "warning", "importPending", null) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("null StatusMessages produces no messages to match");
    }

    [Fact]
    public async Task Scan_NullInnerMessages_NoDelete()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt"] };
        var items = new[] { Item(7, "h7", "completed", "warning", "importPending",
            [new StatusMessage { Messages = null }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("null inner Messages list produces no messages to match");
    }

    [Fact]
    public async Task Scan_StatusFields_AreCaseInsensitive_CodesAreExact()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt video file"] };
        var items = new[] { Item(8, "h8", "COMPLETED", "WARNING", "IMPORTPENDING",
            [new StatusMessage { Messages = ["Corrupt video file"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().ContainSingle().Which.Should().Be(8);
    }

    [Fact]
    public async Task Scan_CodeMatch_IsCaseSensitive()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt video file"] };
        var items = new[] { Item(8, "h8", "completed", "warning", "importPending",
            [new StatusMessage { Messages = ["corrupt video file"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("error-code membership is case-sensitive");
    }

    [Fact]
    public async Task Scan_MultipleItems_OnlyMatchingOnesDeleted()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt"] };

        var items = new[]
        {
            Item(10, "h10", "completed", "warning", "importPending",
                [new StatusMessage { Messages = ["Corrupt"] }]),
            Item(11, "h11", "completed", "warning", "downloading",
                [new StatusMessage { Messages = ["Corrupt"] }]),
            Item(12, "h12", "ok", "warning", "importPending",
                [new StatusMessage { Messages = ["Corrupt"] }]),
            Item(13, "h13", "completed", "warning", "importPending",
                [new StatusMessage { Messages = ["No match here"] }]),
        };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().ContainSingle().Which.Should().Be(10);
    }

    [Fact]
    public async Task Scan_MultipleMatchingCodes_FirstMatchTriggersDelete()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["CodeA", "CodeB"] };
        var items = new[] { Item(20, "h20", "completed", "warning", "importPending",
            [new StatusMessage { Messages = ["CodeB"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().ContainSingle().Which.Should().Be(20);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ProtectedOrAmbiguousCleanupPreservesQueueAndFiles(bool allowed, bool ambiguous)
    {
        var path = Path.GetTempFileName();
        try
        {
            var deleted = await RunQueueAsync(new() { ArrErrorCodesToBlocklist = ["Corrupt"] },
                [Item(1, "hashX", "completed", "warning", "importPending",
                    [new StatusMessage { Title = Path.GetFileName(path), Messages = ["Corrupt"] }], Path.GetDirectoryName(path))],
                allowed, ambiguous);
            deleted.Should().BeEmpty();
            File.Exists(path).Should().BeTrue();
        }
        finally { File.Delete(path); }
    }
}

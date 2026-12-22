using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Sockets;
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
/// qBitrr: status == completed, trackedDownloadStatus == warning, trackedDownloadState == importPending,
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
        bool allowed = true, bool ambiguous = false)
    {
        var rows = items.Select(item => new
        {
            id = item.Id,
            downloadId = item.DownloadId,
            status = item.Status,
            trackedDownloadStatus = item.TrackedDownloadStatus,
            trackedDownloadState = item.TrackedDownloadState,
            outputPath = item.OutputPath ?? "/downloads/" + item.DownloadId,
            statusMessages = item.StatusMessages?.Select(message => new { title = message.Title, messages = message.Messages }).ToArray(),
            movieId = item.Id,
            seriesId = item.Id,
            episodeId = item.Id,
            albumId = item.Id,
            bookId = item.Id
        }).ToArray();
        using var listener = new HttpListener();
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        cfg.URI = $"http://127.0.0.1:{port}";
        cfg.APIKey = "fixture";
        if (string.IsNullOrEmpty(cfg.Type)) cfg.Type = "radarr";
        cfg.Category = "movies";
        listener.Prefixes.Add(cfg.URI + "/");
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var blocklisted = new List<int>();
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
        var torrents = rows.Where(row => row.downloadId != null).DistinctBy(row => row.downloadId)
            .ToDictionary(row => row.downloadId!, row => new TorrentInfo
            {
                Hash = row.downloadId!,
                ClientInstanceId = "one",
                Category = "movies",
                AddedOn = 42,
                State = "stalledUP",
                ContentPath = row.outputPath,
                SavePath = "/downloads"
            }, StringComparer.OrdinalIgnoreCase);
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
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
                    .Single(row => row.Key == MaintenancePersistence.Key("one", hash, "stalled-queue"));
                journal.Data.Should().Contain("\"Stage\":\"removing\"").And.Contain("\"ConfiguredQueueRejection\":true");
                clientDeletes.Add(rows.Single(row => row.downloadId == hash).id);
                return torrents.Remove(hash);
            });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns(client.Object);
        var protection = new Mock<ISeedingService>();
        protection.Setup(service => service.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit,
            It.IsAny<CancellationToken>())).ReturnsAsync(allowed ? new RemovalDecision([])
                : new RemovalDecision([new("hnr.seed-time", "Seed time still required.", "Keep seeding.")]));
        await using var services = new ServiceCollection().AddSingleton(db).AddSingleton(protection.Object).BuildServiceProvider();
        var deletion = new SafeDeletionService(registry.Object, Mock.Of<ITorrentInventoryService>(), Mock.Of<IPathMappingService>(),
            config, NullLogger<SafeDeletionService>.Instance, services.GetRequiredService<IServiceScopeFactory>());
        var imports = new ArrImportService(NullLogger<ArrImportService>.Instance, config, registry.Object, db);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db,
            new DatabaseRestartCoordinator(), registry.Object, deletion, imports: imports);
        try
        {
            await sync.SyncQueueAsync("Fixture", deadline.Token);
            if (!allowed && !ambiguous)
                protection.Verify(service => service.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.SeedingLimit,
                    It.IsAny<CancellationToken>()), Times.AtLeastOnce);
            clientDeletes.Should().Equal(blocklisted, "only acknowledged, journaled torrent removals can blocklist the Arr row");
            return blocklisted;
        }
        finally
        {
            listener.Close();
            await requests;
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
                if (path.EndsWith("/api", StringComparison.Ordinal)) body = """{"current":"v3"}""";
                else if (path.EndsWith("/system/status", StringComparison.Ordinal)) body = """{"version":"4.0.0","appName":"Sonarr"}""";
                else if (path.EndsWith("/queue", StringComparison.Ordinal))
                {
                    var records = rows.Where(row => !blocklisted.Contains(row.id)).ToArray();
                    body = JsonSerializer.Serialize(new { page = 1, pageSize = 1000, totalRecords = records.Length, records });
                }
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

    [Fact]
    public async Task Scan_StateNotImportPending_ItemSkipped()
    {
        var cfg = new ArrInstanceConfig { ArrErrorCodesToBlocklist = ["Corrupt video file"] };
        var items = new[] { Item(3, "h3", "completed", "warning", "downloading",
            [new StatusMessage { Messages = ["Corrupt video file"] }]) };

        var deleted = await RunQueueAsync(cfg, items);

        deleted.Should().BeEmpty("state 'downloading' is not 'importPending'");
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

    [Fact]
    public void ResolveBlocklistedCleanupTarget_RejectsRootedTitle()
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"torrentarr-bl-{Guid.NewGuid():N}"));
        var outside = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"torrentarr-out-{Guid.NewGuid():N}.txt"));

        ArrSyncService.ResolveBlocklistedCleanupTarget(dir, outside).Should().BeNull();
        ArrSyncService.ResolveBlocklistedCleanupTarget(dir, Path.DirectorySeparatorChar + "etc" + Path.DirectorySeparatorChar + "passwd")
            .Should().BeNull();
    }

    [Fact]
    public void ResolveBlocklistedCleanupTarget_RejectsParentTraversal()
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"torrentarr-bl-{Guid.NewGuid():N}"));
        ArrSyncService.ResolveBlocklistedCleanupTarget(dir, ".." + Path.DirectorySeparatorChar + "passwd")
            .Should().BeNull();
        ArrSyncService.ResolveBlocklistedCleanupTarget(dir, Path.Combine("nested", "..", "..", "passwd"))
            .Should().BeNull();
    }

    [Fact]
    public void ResolveBlocklistedCleanupTarget_AllowsRelativeChild()
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"torrentarr-bl-{Guid.NewGuid():N}"));
        var expected = Path.GetFullPath(Path.Combine(dir, "folder", "bad.mkv"));
        ArrSyncService.ResolveBlocklistedCleanupTarget(dir, Path.Combine("folder", "bad.mkv"))
            .Should().Be(expected);
    }

    [Fact]
    public void ResolveBlocklistedCleanupTarget_RejectsFilesystemRootOutputPath()
    {
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()));
        volumeRoot.Should().NotBeNullOrEmpty();
        ArrSyncService.ResolveBlocklistedCleanupTarget(volumeRoot, "etc").Should().BeNull();
        ArrSyncService.ResolveBlocklistedCleanupTarget(Path.DirectorySeparatorChar.ToString(), "etc")
            .Should().BeNull();
    }

    [Fact]
    public void ResolveBlocklistedCleanupTarget_RejectsInvalidPathCharacters()
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"torrentarr-bl-{Guid.NewGuid():N}"));
        ArrSyncService.ResolveBlocklistedCleanupTarget(dir, "bad\0name").Should().BeNull();

        foreach (var ch in Path.GetInvalidFileNameChars())
        {
            if (ch is '/' or '\\' or '\0')
                continue;

            ArrSyncService.ResolveBlocklistedCleanupTarget(dir, "file" + ch + "name").Should().BeNull();
        }

        if (OperatingSystem.IsWindows())
        {
            ArrSyncService.ResolveBlocklistedCleanupTarget(dir, "Who?").Should().BeNull();
        }
    }
}

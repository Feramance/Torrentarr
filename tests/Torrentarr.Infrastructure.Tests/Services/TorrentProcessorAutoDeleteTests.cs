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
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TorrentProcessorAutoDeleteTests : IDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly TorrentarrDbContext _db;

    public TorrentProcessorAutoDeleteTests()
    {
        var cs = $"Data Source=tproc-ad-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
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

    private TorrentProcessor CreateProcessor(
        IArrImportService? import = null,
        IMediaValidationService? media = null, ISafeDeletionService? deletion = null, TorrentInfo? torrent = null, bool autoDelete = false, ISeedingService? seeding = null)
    {
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-Movies"] = new ArrInstanceConfig { Type = "radarr", Category = "movies", URI = "http://fixture.invalid", APIKey = "fixture", Torrent = { AutoDelete = autoDelete } };
        ITorrentClientRegistry registry = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        if (torrent != null)
        {
            config.TorrentClients[torrent.ClientInstanceId] = new() { Host = "fixture", ManagedCategories = ["movies"], DownloadPath = torrent.SavePath };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
            var file = torrent.ContentPath;
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([
                new() { Index = 0, Name = Path.GetRelativePath(torrent.SavePath, file), Size = new FileInfo(file).Length, Progress = 1, Priority = 1 }]);
            var registered = new Mock<ITorrentClientRegistry>();
            registered.Setup(r => r.GetClient(torrent.ClientInstanceId)).Returns(client.Object);
            registered.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [torrent.ClientInstanceId] = client.Object });
            registry = registered.Object;
        }
        return new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            registry,
            _db,
            config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            import,
            mediaValidation: media, safeDeletion: deletion, seedingService: seeding);
    }

    private static TorrentInfo CompletedTorrent(string directory) => new()
    {
        Hash = "abc",
        Name = "movie",
        Category = "movies",
        ContentPath = Path.Combine(directory, "movie.mkv"),
        SavePath = directory,
        ClientInstanceId = "one",
        EndpointBinding = new string('A', 64),
        AddedOn = 1,
        CompletionOn = 2,
        State = "uploading",
        Progress = 1,
        AmountLeft = 0,
        Size = 1,
        TotalSize = 1,
        ReportedDownloadPath = ""
    };

    [Fact]
    public async Task AutoDeleteOff_DoesNotProbeOrBlocklist()
    {
        var media = new Mock<IMediaValidationService>(MockBehavior.Strict);
        media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        var import = new Mock<IArrImportService>(MockBehavior.Strict);
        var processor = CreateProcessor(import.Object, media.Object);
        var dir = Path.Combine(TestPaths.TempPath, "torrentarr-ad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            await processor.RunPostImportAutoDeleteCleanupAsync(
                new TorrentInfo { Hash = "abc", Name = "movie", Category = "movies", ContentPath = dir },
                new ArrInstanceConfig { Category = "movies", Type = "radarr", Torrent = { AutoDelete = false } },
                dir,
                CancellationToken.None);

            Directory.Exists(dir).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefinitivelyInvalidSingleFileNeverImportsAndBlocklistsOnlyAfterSafeRemoval(bool allowed)
    {
        var dir = TestPaths.CreateTempSubdirectory("torrentarr-invalid-preimport-");
        try
        {
            var path = Path.Combine(dir.FullName, "movie.mkv"); await File.WriteAllTextAsync(path, "x");
            var torrent = CompletedTorrent(dir.FullName);
            _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = torrent.ClientInstanceId, Category = torrent.Category });
            await _db.SaveChangesAsync();
            var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            media.Setup(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>())).ReturnsAsync(new MediaValidationResult { Failure = FailureDiagnostics.Create("ffprobe", "validate media", "media-rejected") });
            var import = new Mock<IArrImportService>();
            import.Setup(i => i.VerifyInactiveForContentRejectionAsync(It.IsAny<TorrentInfo>(), "movies", It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var deletion = new Mock<ISafeDeletionService>();
            deletion.Setup(d => d.RemoveRejectedContentTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<Func<string, bool>>(), It.IsAny<Func<bool>>(), It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SafeDeletionResult(allowed, true, 0));
            var processor = CreateProcessor(import.Object, media.Object, deletion.Object, torrent, autoDelete: true);
            await processor.ImportTorrentAsync(torrent.Hash, torrent.ClientInstanceId);
            import.Verify(i => i.TriggerImportAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            deletion.Verify(d => d.RemoveRejectedContentTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<Func<string, bool>>(), It.IsAny<Func<bool>>(), It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<CancellationToken>()), Times.Once);
            import.Verify(i => i.ProcessStalledBlocklistAsync(It.IsAny<TorrentInfo>(), "movies", true, It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
            File.Exists(path).Should().BeTrue("the fixture only simulates the protected removal boundary");
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MediaRejectionDoesNotReconcileProtectedTorrentOrDeleteRepairedPayload(bool protectedTorrent)
    {
        var dir = TestPaths.CreateTempSubdirectory("torrentarr-media-race-");
        try
        {
            var path = Path.Combine(dir.FullName, "movie.mkv"); await File.WriteAllTextAsync(path, "x");
            var torrent = CompletedTorrent(dir.FullName);
            var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            media.Setup(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>())).ReturnsAsync(new MediaValidationResult { Failure = FailureDiagnostics.Create("ffprobe", "validate media", "media-rejected") });
            var import = new Mock<IArrImportService>();
            import.Setup(i => i.VerifyInactiveForContentRejectionAsync(It.IsAny<TorrentInfo>(), "movies", It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            { File.WriteAllText(path, "y"); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2)); return true; });
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.RejectedByAllowlist, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RemovalDecision(protectedTorrent ? [new("hnr.protected", "protected", "wait")] : []));
            var deletion = new Mock<ISafeDeletionService>();
            var processor = CreateProcessor(import.Object, media.Object, deletion.Object, torrent, autoDelete: true, seeding: seeding.Object);
            await processor.RunPostImportAutoDeleteCleanupAsync(torrent, new ArrInstanceConfig { Type = "radarr", Category = "movies", Torrent = { AutoDelete = true } }, path, default, beforeImport: true);
            import.Verify(i => i.VerifyInactiveForContentRejectionAsync(It.IsAny<TorrentInfo>(), "movies", It.IsAny<CancellationToken>()), protectedTorrent ? Times.Never() : Times.Once());
            deletion.VerifyNoOtherCalls(); File.Exists(path).Should().BeTrue();
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AutoDeleteOn_ZeroValidMedia_RequiresProtectedRemoval(bool allowed, bool inspectionUnavailable)
    {
        var dir = Path.Combine(TestPaths.TempPath, "torrentarr-ad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "movie.mkv"), "x");

        var media = new Mock<IMediaValidationService>();
        media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(m => m.ValidateFileAsync(Path.Combine(dir, "movie.mkv"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaValidationResult { IsValid = false, Failure = FailureDiagnostics.Create("ffprobe", "validate media", inspectionUnavailable ? "probe-execution" : "media-rejected") });

        var import = new Mock<IArrImportService>();

        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(d => d.RemovePostImportTorrentAsync(It.Is<TorrentInfo>(torrent => torrent.Hash == "abc"), It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<Func<string, bool>>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(allowed, true, 0));
        var torrent = CompletedTorrent(dir);
        var processor = CreateProcessor(import.Object, media.Object, deletion.Object, torrent);

        await processor.RunPostImportAutoDeleteCleanupAsync(
            torrent,
            new ArrInstanceConfig { Category = "movies", Type = "radarr", Torrent = { AutoDelete = true } },
            dir,
            CancellationToken.None);

        import.Verify(i => i.ProcessStalledBlocklistAsync(It.Is<TorrentInfo>(torrent => torrent.Hash == "abc"), "movies", true, It.IsAny<CancellationToken>()), allowed && !inspectionUnavailable ? Times.Once() : Times.Never());
        deletion.Verify(d => d.RemovePostImportTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<Func<string, bool>>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()), inspectionUnavailable ? Times.Never() : Times.Once());
        Directory.Exists(dir).Should().BeTrue("the protected deletion service owns content removal");
        Directory.Delete(dir, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoDeleteCannotUseUnknownExtensionAsProofOfZeroValidMedia(bool timeout)
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-ad-pattern-");
        try
        {
            var path = Path.Combine(directory.FullName, timeout ? "movie." + new string('a', 100) + "!" : "movie.mkv");
            await File.WriteAllTextAsync(path, "data");
            var media = new Mock<IMediaValidationService>(MockBehavior.Strict);
            media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            var import = new Mock<IArrImportService>();
            var deletion = new Mock<ISafeDeletionService>();
            deletion.Setup(d => d.RemovePostImportTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<Func<string, bool>>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SafeDeletionResult(true, true, 1));
            var processor = CreateProcessor(import.Object, media.Object, deletion.Object);
            var config = new ArrInstanceConfig
            {
                Category = "movies",
                Torrent = { AutoDelete = true,
                FileExtensionAllowlist = timeout ? [@"\.(a+)+$"] : ["[invalid"] }
            };
            await processor.RunPostImportAutoDeleteCleanupAsync(new TorrentInfo { Hash = "abc", Category = "movies", ContentPath = path },
                config, path, CancellationToken.None);
            File.ReadAllText(path).Should().Be("data");
            deletion.Verify(d => d.RemovePostImportTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<Func<CancellationToken, Task<bool>>>(), It.IsAny<Func<string, bool>>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task AutoDeleteOn_ValidMedia_LeavesFilesAndSkipsBlocklist()
    {
        var dir = Path.Combine(TestPaths.TempPath, "torrentarr-ad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "movie.mkv"), "x");

        var media = new Mock<IMediaValidationService>();
        media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        media.Setup(m => m.ValidateFileAsync(Path.Combine(dir, "movie.mkv"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaValidationResult { IsValid = true, IsMediaFile = true });

        var import = new Mock<IArrImportService>(MockBehavior.Strict);
        var torrent = CompletedTorrent(dir);
        var processor = CreateProcessor(import.Object, media.Object, torrent: torrent);

        try
        {
            await processor.RunPostImportAutoDeleteCleanupAsync(
                torrent,
                new ArrInstanceConfig { Category = "movies", Type = "radarr", Torrent = { AutoDelete = true } },
                dir,
                CancellationToken.None);

            Directory.Exists(dir).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}

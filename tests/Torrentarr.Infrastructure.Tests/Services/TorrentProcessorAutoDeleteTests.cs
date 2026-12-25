using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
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
        IMediaValidationService? media = null, ISafeDeletionService? deletion = null)
    {
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-Movies"] = new ArrInstanceConfig { Type = "radarr", Category = "movies" };
        return new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
            _db,
            config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            new DatabaseRestartCoordinator(),
            import,
            mediaValidation: media, safeDeletion: deletion);
    }

    [Fact]
    public async Task AutoDeleteOff_DoesNotProbeOrBlocklist()
    {
        var media = new Mock<IMediaValidationService>(MockBehavior.Strict);
        var import = new Mock<IArrImportService>(MockBehavior.Strict);
        var processor = CreateProcessor(import.Object, media.Object);
        var dir = Path.Combine(Path.GetTempPath(), "torrentarr-ad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            await processor.RunPostImportAutoDeleteCleanupAsync(
                new TorrentInfo { Hash = "abc", Name = "movie", Category = "movies", ContentPath = dir },
                new ArrInstanceConfig { Category = "movies", Torrent = { AutoDelete = false } },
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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AutoDeleteOn_ZeroValidMedia_RequiresProtectedRemoval(bool allowed, bool inspectionUnavailable)
    {
        var dir = Path.Combine(Path.GetTempPath(), "torrentarr-ad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "junk.txt"), "x");

        var media = new Mock<IMediaValidationService>();
        media.Setup(m => m.ValidateDirectoryAsync(
                dir,
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyCollection<string>?>()))
            .ReturnsAsync(new DirectoryValidationResult { DirectoryPath = dir, ValidFiles = 0, Failure = inspectionUnavailable ? FailureDiagnostics.Create("ffprobe", "validate media", "probe-execution") : null });

        var import = new Mock<IArrImportService>();

        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(d => d.RemovePostImportTorrentAsync(It.Is<TorrentInfo>(torrent => torrent.Hash == "abc"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SafeDeletionResult(allowed, true, 0));
        var processor = CreateProcessor(import.Object, media.Object, deletion.Object);

        await processor.RunPostImportAutoDeleteCleanupAsync(
            new TorrentInfo { Hash = "abc", Name = "movie", Category = "movies", ContentPath = dir },
            new ArrInstanceConfig { Category = "movies", Torrent = { AutoDelete = true } },
            dir,
            CancellationToken.None);

        import.Verify(i => i.ProcessStalledBlocklistAsync(It.Is<TorrentInfo>(torrent => torrent.Hash == "abc"), "movies", true, It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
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
            var import = new Mock<IArrImportService>();
            var deletion = new Mock<ISafeDeletionService>();
            deletion.Setup(d => d.RemovePostImportTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>()))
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
            deletion.Verify(d => d.RemovePostImportTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task AutoDeleteOn_ValidMedia_LeavesFilesAndSkipsBlocklist()
    {
        var dir = Path.Combine(Path.GetTempPath(), "torrentarr-ad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "movie.mkv"), "x");

        var media = new Mock<IMediaValidationService>();
        media.Setup(m => m.ValidateDirectoryAsync(
                dir,
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyCollection<string>?>()))
            .ReturnsAsync(new DirectoryValidationResult { DirectoryPath = dir, ValidFiles = 1 });

        var import = new Mock<IArrImportService>(MockBehavior.Strict);
        var processor = CreateProcessor(import.Object, media.Object);

        try
        {
            await processor.RunPostImportAutoDeleteCleanupAsync(
                new TorrentInfo { Hash = "abc", Name = "movie", Category = "movies", ContentPath = dir },
                new ArrInstanceConfig { Category = "movies", Torrent = { AutoDelete = true } },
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

using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TorrentContentScanTests
{
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _time;
        internal void Advance() => _time = _time.AddMinutes(2);
    }
    [Fact]
    public async Task ScanCheckpointsSuccessfulFilesAndReusesThemAcrossRestartAndPolicyChange()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-content-scan-");
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={Path.Combine(root.FullName, "state.db")};Pooling=False").Options;
            var mediaRoot = Directory.CreateDirectory(Path.Combine(root.FullName, "media"));
            foreach (var name in new[] { "a.mkv", "b.mkv" }) File.WriteAllText(Path.Combine(mediaRoot.FullName, name), "fixture");
            var torrent = new TorrentInfo
            {
                ClientInstanceId = "one",
                Hash = "hash",
                EndpointBinding = new string('A', 64),
                AddedOn = 1,
                CompletionOn = 2,
                State = "uploading",
                Progress = 1,
                AmountLeft = 0,
                Size = 14,
                TotalSize = 14,
                SavePath = "/downloads",
                ContentPath = "/downloads/media",
                ReportedDownloadPath = "",
                Category = "movies"
            };
            var files = new List<TorrentFileRecord> { new() { Index = 0, Name = "media/a.mkv", Priority = 1, Size = 7, Progress = 1 },
                new() { Index = 1, Name = "media/b.mkv", Priority = 1, Size = 7, Progress = 1 } };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(files);
            var media = new Mock<IMediaValidationService>();
            media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            var transient = true;
            media.Setup(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string path, CancellationToken _) =>
                transient && path.EndsWith("b.mkv") ? new MediaValidationResult { Failure = FailureDiagnostics.Create("ffprobe", "validate media", "probe-execution") }
                    : new MediaValidationResult { IsValid = true, IsMediaFile = true });
            var clock = new ManualClock();
            Task<TorrentContentScan.Scan?> Scan(TorrentarrDbContext db, string policy) => TorrentContentScan.InspectAsync(db, torrent, client.Object, media.Object, policy,
                name => Path.Combine(root.FullName, name), name => (policy == "exclude" && name.EndsWith("b.mkv") ? "excluded" : null, null), _ => Task.FromResult(true), default, clock: clock);
            await using (var db = new TorrentarrDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                (await Scan(db, "first")).Should().BeNull("one transient probe cannot mark the torrent as scanned");
                TorrentContentScan.ReadChecked(db, torrent, "first").Should().BeNull();
            }
            transient = false;
            clock.Advance();
            await using (var db = new TorrentarrDbContext(options))
            {
                (await Scan(db, "first"))!.Files.Should().OnlyContain(file => file.Verdict == "valid");
                media.Verify(m => m.ValidateFileAsync(It.Is<string>(path => path.EndsWith("a.mkv")), It.IsAny<CancellationToken>()), Times.Once);
                media.Verify(m => m.ValidateFileAsync(It.Is<string>(path => path.EndsWith("b.mkv")), It.IsAny<CancellationToken>()), Times.Exactly(2));
                client.Invocations.Clear();
                (await Scan(db, "first")).Should().NotBeNull();
                client.Verify(c => c.GetTorrentFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
                var changed = await Scan(db, "exclude");
                changed!.Files.Single(file => file.Index == 1).LocalExclusion.Should().Be("excluded");
                media.Verify(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
                await TorrentContentScan.MarkFilterAppliedAsync(db, torrent, "exclude", default);
                TorrentContentScan.ReadChecked(db, torrent, "exclude")!.FilterApplied.Should().BeTrue();
                torrent.AddedOn++;
                TorrentContentScan.ReadChecked(db, torrent, "exclude").Should().BeNull();
                (await Scan(db, "exclude")).Should().NotBeNull();
                media.Verify(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(5));
                torrent.ClientInstanceId = "two";
                TorrentContentScan.ReadChecked(db, torrent, "exclude").Should().BeNull();
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task IncompleteSelectedFilesNeverCompleteScanAndPriorityZeroFilesAreRecordedAsNotDownloaded()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-content-selection-");
        try
        {
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var torrent = new TorrentInfo
            {
                ClientInstanceId = "one",
                Hash = "hash",
                EndpointBinding = new string('A', 64),
                AddedOn = 1,
                CompletionOn = 2,
                State = "uploading",
                Progress = 1,
                AmountLeft = 0,
                Size = 7,
                TotalSize = 14,
                SavePath = "/downloads",
                ContentPath = "/downloads/media",
                ReportedDownloadPath = ""
            };
            Directory.CreateDirectory(Path.Combine(root.FullName, "media"));
            File.WriteAllText(Path.Combine(root.FullName, "media", "a.mkv"), "fixture");
            var files = new List<TorrentFileRecord> { new() { Index = 0, Name = "media/a.mkv", Priority = 1, Size = 7, Progress = 1 },
                new() { Index = 1, Name = "media/b.mkv", Priority = 1, Size = 7, Progress = .2 } };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(files);
            var media = new Mock<IMediaValidationService>();
            media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            media.Setup(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new MediaValidationResult { IsValid = true, IsMediaFile = true });
            var clock = new ManualClock();
            Task<TorrentContentScan.Scan?> Scan() => TorrentContentScan.InspectAsync(db, torrent, client.Object, media.Object, "policy", name => Path.Combine(root.FullName, name), _ => (null, null), _ => Task.FromResult(true), default, clock: clock);
            (await Scan()).Should().BeNull();
            (await Scan()).Should().BeNull("retry backoff suppresses repeated probes on the next loop");
            clock.Advance();
            files[1].Priority = 0;
            var receipt = await Scan();
            receipt!.Files.Single(file => file.Index == 1).Verdict.Should().Be("not-downloaded");
            media.Verify(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
            torrent.AmountLeft = 5;
            TorrentContentScan.ReadChecked(db, torrent, "policy").Should().BeNull();
        }
        finally { root.Delete(recursive: true); }
    }
    [Fact]
    public async Task ReplacedMediaAndChangedNativeFileVectorInvalidateNegativeAndFilteringEvidence()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-content-invalid-");
        try
        {
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            var path = Path.Combine(root.FullName, "a.mkv");
            File.WriteAllText(path, "fixture");
            var torrent = new TorrentInfo
            {
                ClientInstanceId = "one",
                Hash = "hash",
                EndpointBinding = new string('A', 64),
                AddedOn = 1,
                CompletionOn = 2,
                State = "uploading",
                Progress = 1,
                AmountLeft = 0,
                Size = 7,
                TotalSize = 7,
                SavePath = "/downloads",
                ContentPath = "/downloads/a.mkv",
                ReportedDownloadPath = ""
            };
            var files = new List<TorrentFileRecord> { new() { Index = 0, Name = "a.mkv", Priority = 1, Size = 7, Progress = 1 } };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(files);
            var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            var repaired = false;
            media.Setup(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>())).ReturnsAsync(() => repaired
                ? new MediaValidationResult { IsValid = true, IsMediaFile = true }
                : new MediaValidationResult { Failure = FailureDiagnostics.Create("ffprobe", "validate media", "media-rejected") });
            string PathFor(string name) => Path.Combine(root.FullName, name);
            Task<TorrentContentScan.Scan?> Scan() => TorrentContentScan.InspectAsync(db, torrent, client.Object, media.Object, "policy", PathFor,
                _ => (null, null), _ => Task.FromResult(true), default, files);
            var first = (await Scan())!;
            first.Files.Single().Verdict.Should().Be("invalid");
            var mtime = File.GetLastWriteTimeUtc(path);
            File.Delete(path); File.WriteAllText(path, "repaired"[..7]); File.SetLastWriteTimeUtc(path, mtime);
            repaired = true;
            (await TorrentContentScan.VerifyNegativeEvidenceAsync(db, torrent, client.Object, first, PathFor, default)).Should().BeFalse();
            TorrentContentScan.ReadChecked(db, torrent, "policy").Should().BeNull();
            var fresh = (await Scan())!;
            fresh.Files.Single().Verdict.Should().Be("valid");
            await TorrentContentScan.MarkFilterAppliedAsync(db, torrent, "policy", default);
            TorrentContentScan.ReadChecked(db, torrent, "policy", files)!.FilterApplied.Should().BeTrue();
            files[0].Priority = 0;
            TorrentContentScan.ReadChecked(db, torrent, "policy", files).Should().BeNull();
            files[0].Priority = 1; files[0].Name = "renamed.mkv";
            TorrentContentScan.ReadChecked(db, torrent, "policy", files).Should().BeNull();
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task CompetingProcessingHelpersShareOneDurableProbeAndOnlyConfirmedAbsenceRetiresItsReceipt()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-content-lease-");
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite($"Data Source={Path.Combine(root.FullName, "state.db")};Pooling=False").Options;
            await using var first = new TorrentarrDbContext(options);
            await first.Database.EnsureCreatedAsync();
            await using var second = new TorrentarrDbContext(options);
            var path = Path.Combine(root.FullName, "a.mkv"); File.WriteAllText(path, "fixture");
            var torrent = new TorrentInfo
            {
                ClientInstanceId = "one",
                Hash = "hash",
                EndpointBinding = new string('A', 64),
                AddedOn = 1,
                CompletionOn = 2,
                State = "uploading",
                Progress = 1,
                AmountLeft = 0,
                Size = 7,
                TotalSize = 7,
                SavePath = "/downloads",
                ContentPath = "/downloads/a.mkv",
                ReportedDownloadPath = ""
            };
            var files = new List<TorrentFileRecord> { new() { Index = 0, Name = "a.mkv", Priority = 1, Size = 7, Progress = 1 } };
            var client = new Mock<ITorrentClient>(); client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(files);
            var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = new TaskCompletionSource<MediaValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            media.Setup(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>())).Returns(() => { started.TrySetResult(); return result.Task; });
            Task<TorrentContentScan.Scan?> Scan(TorrentarrDbContext db) => TorrentContentScan.InspectAsync(db, torrent, client.Object, media.Object, "policy", _ => path,
                _ => (null, null), _ => Task.FromResult(true), default);
            var scan = Scan(first);
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                (await Scan(second)).Should().BeNull("another processing route is already probing this exact incarnation");
            }
            finally { result.TrySetResult(new MediaValidationResult { IsValid = true, IsMediaFile = true }); }
            (await scan).Should().NotBeNull();
            (await Scan(second)).Should().NotBeNull();
            media.Verify(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>()), Times.Once);
            var observed = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeSeconds();
            await TorrentContentScan.ForgetAbsentAsync(second, "one", new string('B', 64), [], observed, default);
            TorrentContentScan.ReadChecked(second, torrent, "policy").Should().NotBeNull();
            await TorrentContentScan.ForgetAbsentAsync(second, "one", torrent.EndpointBinding!, [torrent], observed, default);
            TorrentContentScan.ReadChecked(second, torrent, "policy").Should().NotBeNull();
            await TorrentContentScan.ForgetAbsentAsync(second, "one", torrent.EndpointBinding!, [], observed, default);
            TorrentContentScan.ReadChecked(second, torrent, "policy").Should().BeNull();
        }
        finally { root.Delete(recursive: true); }
    }

}

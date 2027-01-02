using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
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
    public void EarlyObservationPrioritizesLowProgressWithoutIncludingInactiveOrExcludedTorrents()
    {
        TorrentInfo Torrent(double progress, string state = "downloading", string tags = "") => new()
        { Progress = progress, AmountLeft = progress < 1 ? 10 : 0, State = state, Tags = tags };
        var low = Torrent(.01); var near = Torrent(.08); var high = Torrent(.5);
        TorrentContentScan.PrioritizeEarlyObservations([high, Torrent(1), Torrent(.02, "stoppedDL"),
            Torrent(.03, tags: "torrentarr-ignored"), near, low]).Should().Equal(low, near, high);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreliminaryPrefixContainsOnlyContiguousNativeHashVerifiedBytes(bool matches)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-prefix-proof-");
        try
        {
            var source = Path.Combine(root.FullName, "movie.mkv.!qB");
            var copy = Path.Combine(root.FullName, "prefix.mkv");
            var data = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
            var hashes = Enumerable.Range(0, 3).Select(i => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(data.AsSpan(i * 4, 4)))).ToArray();
            var torrent = new TorrentInfo { Hash = new string('A', 40), AddedOn = 1 };
            var file = new TorrentFileRecord { Name = "movie.mkv", Index = 0, Size = 12, Priority = 1, Progress = .3, PieceRange = [0, 2] };
            var pieces = new TorrentPieceEvidence(torrent.Hash, null, torrent.AddedOn, 4, 12, hashes, [2, 0, 2]);
            TorrentContentScan.TryVerifiedPrefixLength(torrent, file, pieces, out var length).Should().BeTrue();
            length.Should().Be(4, "a later verified piece does not make the intervening hole safe to probe");
            if (!matches) data[0] = 0;
            await File.WriteAllBytesAsync(source, data);
            (await TorrentContentScan.CopyVerifiedPrefixAsync(source, copy, pieces, length, default)).Should().Be(matches);
            if (matches) (await File.ReadAllBytesAsync(copy)).Should().Equal(data.Take(4));
            TorrentContentScan.TryVerifiedPrefixLength(torrent, file, pieces with { AddedOn = 2 }, out _).Should().BeFalse();
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("invalid")]
    public void CachedProbeWithoutReliableNativeVersionCannotAuthorizeImportOrRejection(string verdict)
    {
        var file = new TorrentFileRecord { Name = "movie.mkv", Index = 0, Size = 7, Priority = 1, Progress = 1 };
        var evidence = new TorrentContentScan.FileEvidence(0, file.Name, file.Size, file.Priority, true,
            "/downloads/movie.mkv", 123, verdict, null, null);
        var receipt = new TorrentContentScan.Scan(new string('A', 64), 1, "layout", "policy", null, 0, 123, [evidence]);
        TorrentContentScan.ForImport(receipt, file, evidence.LocalPath).Should().Be(TorrentContentScan.ImportVerdict.Pending);
    }

    [Theory]
    [InlineData(3, false, false)]
    [InlineData(100, false, false)]
    [InlineData(100, true, false)]
    [InlineData(100, false, true)]
    public async Task PreliminarySingleFileRecognitionUsesIncompleteSuffixOnceAndNeverMarksLifetimeScanComplete(int pieceCount, bool firstLayoutUnavailable, bool firstProbeUnavailable)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-early-probe-");
        try
        {
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            await db.Database.EnsureCreatedAsync();
            using var history = WorkerHistory.Begin(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, "fixture", "torrent", new());
            var path = Path.Combine(root.FullName, "movie.mkv");
            var data = Enumerable.Range(1, pieceCount * 4).Select(value => (byte)value).ToArray();
            var progress = 1d / pieceCount;
            await File.WriteAllBytesAsync(path + ".!qB", data);
            var config = new Torrentarr.Core.Configuration.TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture" };
            var torrent = new TorrentInfo
            {
                Hash = new string('A', 40),
                ClientInstanceId = "one",
                EndpointBinding = new string('B', 64),
                AddedOn = 1,
                State = "downloading",
                Progress = progress,
                AmountLeft = data.Length - 4,
                Size = data.Length,
                TotalSize = data.Length,
                SavePath = root.FullName,
                ContentPath = path,
                ReportedDownloadPath = ""
            };
            var file = new TorrentFileRecord { Name = "movie.mkv", Index = 0, Size = data.Length, Priority = 1, Progress = progress, PieceRange = [0, pieceCount - 1] };
            var hashes = Enumerable.Range(0, pieceCount).Select(i => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(data.AsSpan(i * 4, 4)))).ToArray();
            var client = new Mock<ITorrentClient>(); client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("one", "qbittorrent"));
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([file]);
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            client.Setup(c => c.GetTorrentPieceEvidenceAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentPieceEvidence(torrent.Hash, null, torrent.AddedOn, 4, data.Length, hashes, Enumerable.Range(0, pieceCount).Select(index => index == 0 ? 2 : 0).ToArray()));
            var layoutAvailable = !firstLayoutUnavailable;
            client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => layoutAvailable ? new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, true) : null);
            var probeAvailable = !firstProbeUnavailable;
            var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            media.Setup(m => m.RecognizePartialMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string prefix, CancellationToken _) =>
            {
                Path.GetExtension(prefix).Should().Be(".mkv"); File.ReadAllBytes(prefix).Should().Equal(data.Take(4)); return probeAvailable ? true : (bool?)null;
            });
            media.Setup(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>())).ReturnsAsync(new MediaValidationResult { IsValid = true, IsMediaFile = true });
            var clock = new ManualClock();
            await TorrentContentScan.InspectEarlyAsync(db, config, torrent, client.Object, media.Object, clock, default);
            clock.Advance();
            layoutAvailable = true; probeAvailable = true;
            await TorrentContentScan.InspectEarlyAsync(db, config, torrent, client.Object, media.Object, clock, default);
            var raw = MaintenancePersistence.ReadRaw(db, MaintenancePersistence.Key("one", torrent.Hash, "content-scan:v1"));
            var early = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentContentScan.Scan>(raw!)!;
            early.CheckedAt.Should().BeNull(); early.Early!.Recognized.Should().BeTrue();
            var record = await db.WorkerHistory.AsNoTracking().SingleAsync();
            record.Type.Should().Be("media-validation");
            record.Summary.Should().Contain("recognized; full validation remains pending");
            record.TorrentAddedOn.Should().Be(torrent.AddedOn);
            record.ClientEndpointBinding.Should().Be(torrent.EndpointBinding);
            media.Verify(m => m.RecognizePartialMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), firstProbeUnavailable ? Times.Exactly(2) : Times.Once());
            media.Verify(m => m.ValidateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            File.Move(path + ".!qB", path);
            torrent.Progress = 1; torrent.AmountLeft = 0; torrent.State = "uploading"; torrent.CompletionOn = 2; file.Progress = 1;
            var final = await TorrentContentScan.InspectAsync(db, torrent, client.Object, media.Object, "policy", _ => path, _ => (null, null), _ => Task.FromResult(true), default, clock: clock);
            final!.CheckedAt.Should().NotBeNull(); final.Early!.Recognized.Should().BeTrue();
            media.Verify(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally { root.Delete(recursive: true); }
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
            TorrentContentScan.ForImport(fresh, files[0], path).Should().Be(TorrentContentScan.ImportVerdict.Valid);
            var oldProbe = fresh with { Files = [fresh.Files[0] with { ProbeRevision = 1 }] };
            TorrentContentScan.ForImport(oldProbe, files[0], path).Should().Be(TorrentContentScan.ImportVerdict.Pending);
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

    [Theory]
    [InlineData("bound", true)]
    [InlineData("legacy", true)]
    [InlineData("wrong-endpoint", false)]
    [InlineData("wrong-source", false)]
    [InlineData("present", false)]
    [InlineData("newer-issue", false)]
    [InlineData("no-reporter", false)]
    public async Task VerifiedAbsenceResolvesOnlyExactContentScanIssueAndRetiresReceipt(string scenario, bool resolves)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        var clock = new ManualClock();
        var endpoint = new string('A', 64);
        var scan = new TorrentContentScan.Scan(endpoint, 42, "layout", "policy", null, 0, null,
            [new(0, "test.mkv", 7, 1, true, "/downloads/test.mkv", null, null, null, null,
                UnverifiedReason: "native-length-mismatch", ObservedLength: 6, UnverifiedObservations: 2)],
            UpdatedAt: clock.GetUtcNow().UtcTicks, UnverifiedAt: clock.GetUtcNow().UtcTicks);
        var key = MaintenancePersistence.Key("one", "hash", "content-scan:v1");
        MaintenancePersistence.Write(db, key, scan);
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new();
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OperationalIssueReporter>.Instance, config, clock);
        var issueScan = scenario == "wrong-endpoint" ? scan with { Endpoint = new string('B', 64) } : scan;
        var report = new OperationalIssueReport(TorrentContentScan.IssueCode, "automation", "Unverified", "", "",
            ClientInstance: "one", SubjectType: "torrent", SubjectId: "hash",
            Evidence: new(Detail: TorrentContentScan.IssueDetail(issueScan, scenario == "legacy")));
        await reporter.ReportAsync(report);
        clock.Advance();
        var observed = clock.GetUtcNow().ToUnixTimeSeconds();
        if (scenario == "newer-issue") await reporter.ReportAsync(report);
        await TorrentContentScan.ForgetAbsentAsync(db, "one", scenario == "wrong-source" ? new string('B', 64) : endpoint,
            scenario == "present" ? [new() { Hash = "hash" }] : [], observed, default, scenario == "no-reporter" ? null : reporter);
        var current = await db.OperationalIssues.AsNoTracking().SingleAsync();
        current.ResolvedAt.HasValue.Should().Be(resolves);
        (MaintenancePersistence.ReadRaw(db, key) == null).Should().Be(resolves);
    }

}

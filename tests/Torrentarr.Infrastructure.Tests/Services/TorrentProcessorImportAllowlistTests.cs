using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TorrentProcessorImportAllowlistTests : IDisposable
{
    [Fact]
    public async Task NewProtection_RestoresOnlyRecordedFilePriorities()
    {
        var torrent = Torrent("/downloads/Movie");
        var cleared = true;
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(torrent, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => cleared);
        var excluded = TorrentFile(1, "Movie/sample.txt");
        var userDisabled = TorrentFile(2, "Movie/user.txt");
        userDisabled.Priority = 0;
        var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), excluded, userDisabled]);
        var processor = CreateProcessor(seeding.Object);
        Ready(await ApplyAsync(processor, torrent, Config(false), client, false)).Should().BeTrue();
        SharedFileFilterPriorities.Read(_db, torrent).Entries.Should().ContainSingle().Which.Index.Should().Be(1);
        excluded.Priority = 0;
        cleared = false;
        Ready(await ApplyAsync(processor, torrent, Config(false), client, false)).Should().BeTrue();
        SharedFileFilterPriorities.Read(_db, torrent).Entries.Should().BeEmpty();
        client.PriorityCalls.Should().Be(2, "only Torrentarr's recorded priority is restored");
        userDisabled.Priority.Should().Be(0);
    }

    [Theory]
    [InlineData("rebound")]
    [InlineData("legacy")]
    [InlineData("same")]
    public async Task PriorityReceipt_CannotRestoreFromAnUnrelatedEndpoint(string scenario)
    {
        var torrent = Torrent("/downloads/Movie");
        torrent.EndpointBinding = scenario == "legacy" ? null : "first";
        var file = TorrentFile(1, "Movie/sample.txt");
        var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), file]);
        Ready(await ApplyAsync(CreateProcessor(), torrent, Config(false), client, false)).Should().BeTrue();
        file.Priority = 0;
        var replacement = Torrent("/downloads/Movie");
        replacement.EndpointBinding = scenario == "same" ? torrent.EndpointBinding : "replacement";
        client.CurrentTorrent = replacement;
        var config = Config(false);
        config.Torrent.FileExtensionAllowlist = [];
        Ready(await ApplyAsync(CreateProcessor(), replacement, config, client, false)).Should().BeTrue();
        client.PriorityCalls.Should().Be(scenario == "same" ? 2 : 1);
    }

    [Theory]
    [InlineData("readded")]
    [InlineData("ignored")]
    [InlineData("rebound")]
    [InlineData("file")]
    [InlineData("hnr")]
    [InlineData("late-ignored")]
    [InlineData("late-file")]
    [InlineData("late-priority")]
    [InlineData("late-hnr")]
    [InlineData("same")]
    public async Task PriorityMutation_RequiresFreshTargetFilesAndProtection(string scenario)
    {
        var torrent = Torrent("/downloads/Movie");
        torrent.EndpointBinding = "current";
        var fresh = Torrent("/downloads/Movie");
        fresh.EndpointBinding = scenario == "rebound" ? "replacement" : "current";
        if (scenario == "readded") fresh.AddedOn++;
        if (scenario == "ignored") fresh.Tags = TorrentInfo.ManualIgnoreTag;
        var files = new List<TorrentFile> { TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample.txt") };
        var late = Torrent("/downloads/Movie");
        late.EndpointBinding = fresh.EndpointBinding;
        late.Tags = TorrentInfo.ManualIgnoreTag;
        var latePriority = TorrentFile(1, "Movie/sample.txt");
        latePriority.Priority = 0;
        var client = new FileClient(files)
        {
            CurrentTorrent = fresh,
            LatestFiles = scenario == "file"
                ? [TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/different.txt")] : files,
            FinalTorrent = scenario == "late-ignored" ? late : null,
            FinalFiles = scenario == "late-file"
                ? [TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/different.txt")]
                : scenario == "late-priority" ? [files[0], latePriority] : null
        };
        var observations = 0;
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                observations++;
                return (scenario != "hnr" || observations == 1)
                    && (scenario != "late-hnr" || observations < 3);
            });
        Ready(await ApplyAsync(CreateProcessor(seeding.Object), torrent, Config(false), client, false)).Should().Be(scenario == "same");
        client.PriorityCalls.Should().Be(scenario == "same" ? 1 : 0);
        SharedFileFilterPriorities.Read(_db, torrent).Entries.Count.Should().Be(scenario == "same" ? 1 : 0);
    }

    [Theory]
    [InlineData("ignored")]
    [InlineData("size")]
    public async Task PrioritiesStayUntouchedWhenRestorationEvidenceChanges(string scenario)
    {
        var torrent = Torrent("/downloads/Movie");
        torrent.EndpointBinding = "current";
        var excluded = TorrentFile(1, "Movie/sample.txt");
        var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), excluded]);
        var processor = CreateProcessor();
        Ready(await ApplyAsync(processor, torrent, Config(false), client, false)).Should().BeTrue();
        excluded.Priority = 0;
        if (scenario == "size") excluded.Size++;
        var fresh = Torrent("/downloads/Movie");
        fresh.EndpointBinding = torrent.EndpointBinding;
        if (scenario == "ignored") fresh.Tags = TorrentInfo.ManualIgnoreTag;
        client.CurrentTorrent = fresh;
        var updated = Config(false);
        updated.Torrent.FileExtensionAllowlist = [];
        var result = await ApplyAsync(processor, torrent, updated, client, false);
        Ready(result).Should().Be(scenario == "size");
        client.PriorityCalls.Should().Be(1);
        SharedFileFilterPriorities.Read(_db, torrent).Entries.Count.Should().Be(scenario == "ignored" ? 1 : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilePriorityDispatch_OnlyKnownUnsentRemovesTheReceipt(bool knownUnsent)
    {
        var torrent = Torrent("/downloads/Movie");
        torrent.EndpointBinding = "current";
        var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample.txt")])
        {
            PriorityException = knownUnsent ? new Torrentarr.Infrastructure.Http.MutationNotDispatchedException("configuration changed")
                : new IOException("lost response")
        };
        if (knownUnsent)
            Ready(await ApplyAsync(CreateProcessor(), torrent, Config(false), client, false)).Should().BeFalse();
        else
            (await Assert.ThrowsAsync<IOException>(() => ApplyAsync(CreateProcessor(), torrent, Config(false), client, false)))
                .Message.Should().Be("lost response");
        client.PriorityCalls.Should().Be(1);
        SharedFileFilterPriorities.Read(_db, torrent).Entries.Count.Should().Be(knownUnsent ? 0 : 1);
    }

    private readonly SqliteConnection _connection;
    private readonly TorrentarrDbContext _db;

    public TorrentProcessorImportAllowlistTests()
    {
        _connection = new SqliteConnection($"Data Source=allowlist-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        _connection.Open();
        _db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task PriorityFailure_RemainsPendingForRetry()
    {
        var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample.txt")])
        {
            PriorityResult = false
        };

        var torrent = Torrent("/downloads/Movie");
        await Assert.ThrowsAsync<DependencyHttpException>(() => ApplyAsync(CreateProcessor(), torrent, Config(autoDelete: false), client, completed: false));
        client.PriorityCalls.Should().Be(1);
        SharedFileFilterPriorities.Read(_db, torrent).Entries.Should().BeEmpty("a definitive rejection cannot create priority ownership");
    }

    [Fact]
    public async Task PriorityException_RemainsPendingForRetry()
    {
        var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample.txt")])
        {
            PriorityException = new IOException("qBit unavailable")
        };

        var torrent = Torrent("/downloads/Movie");
        (await Assert.ThrowsAsync<IOException>(() => ApplyAsync(CreateProcessor(), torrent, Config(autoDelete: false), client, completed: false)))
            .Message.Should().Be("qBit unavailable");
        SharedFileFilterPriorities.Read(_db, torrent).Entries.Should().ContainSingle("an unconfirmed native action must retain its receipt");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedTorrent_AutoDelete_RemovesOnlyOwnedDisallowedFiles(bool repaired)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-allowlist-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            var allowed = Path.Combine(content.FullName, "movie.mkv");
            var disallowed = Path.Combine(content.FullName, "sample.txt");
            var sibling = Path.Combine(root.FullName, "unrelated.txt");
            await File.WriteAllTextAsync(allowed, "video");
            await File.WriteAllTextAsync(disallowed, "sample");
            await File.WriteAllTextAsync(sibling, "keep");
            var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample.txt")]);

            var seeding = new Mock<ISeedingService>();
            seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var deletion = new Mock<ISafeDeletionService>();
            deletion.Setup(d => d.DeleteVerifiedUnsharedFileAsync(It.IsAny<TorrentInfo>(), It.Is<TorrentFileRecord>(f => f.Index == 1 && f.Name == "Movie/sample.txt"), disallowed, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => { File.Delete(disallowed); return true; });
            var torrent = Torrent(content.FullName);
            if (repaired) MaintenancePersistence.Write(_db, MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "recovery:ErrorRecovery"),
                new RecoveryIncident { AddedOn = torrent.AddedOn, Stage = "checked", Attempts = 1 });
            var result = await ApplyAsync(CreateProcessor(seeding.Object, deletion: deletion.Object), torrent, Config(autoDelete: true), client, completed: true);

            Ready(result).Should().BeTrue("cleanup restrictions must not block allowed imports");
            File.Exists(allowed).Should().BeTrue();
            File.Exists(disallowed).Should().Be(repaired);
            File.Exists(sibling).Should().BeTrue();
            deletion.Verify(d => d.DeleteVerifiedUnsharedFileAsync(It.IsAny<TorrentInfo>(), It.Is<TorrentFileRecord>(f => f.Index == 1 && f.Name == "Movie/sample.txt"), disallowed, It.IsAny<CancellationToken>()), repaired ? Times.Never() : Times.Once());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompletedTorrent_AutoDelete_WaitsWhenAllowedFileIsUnavailable()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-allowed-unavailable-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            var disallowed = Path.Combine(content.FullName, "sample.txt");
            await File.WriteAllTextAsync(disallowed, "sample");
            var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample.txt")]);

            var result = await ApplyAsync(CreateProcessor(), Torrent(content.FullName), Config(autoDelete: true), client, completed: true);

            Ready(result).Should().BeFalse();
            File.Exists(disallowed).Should().BeTrue("cleanup must wait for accessible allowed content");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompletedTorrent_WithoutAutoDelete_WaitsWhenAllowedFileIsUnavailable()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-no-delete-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            await File.WriteAllTextAsync(Path.Combine(content.FullName, "sample.txt"), "sample");
            var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample.txt")]);

            var result = await ApplyAsync(CreateProcessor(), Torrent(content.FullName), Config(autoDelete: false), client, completed: true);

            Ready(result).Should().BeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(".nfo")]
    [InlineData(".txt")]
    public async Task CompletedTorrent_MetadataSidecars_DoNotBlockImportWithoutAutoDelete(string extension)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-metadata-import-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            var movie = Path.Combine(content.FullName, "movie.mkv");
            var metadata = Path.Combine(content.FullName, "release" + extension);
            await File.WriteAllTextAsync(movie, "valid video");
            await File.WriteAllTextAsync(metadata, "tracker metadata");
            var client = new FileClient([
                TorrentFile(0, "Movie/movie.mkv"),
                TorrentFile(1, "Movie/release" + extension)]);

            var result = await ApplyAsync(CreateProcessor(), Torrent(content.FullName), Config(autoDelete: false), client, completed: true);

            Ready(result).Should().BeTrue();
            File.Exists(movie).Should().BeTrue();
            File.Exists(metadata).Should().BeTrue("import never removes files owned by a seeding torrent");
            client.PriorityCalls.Should().Be(1);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompletedTorrent_DisallowedExtras_DoNotBlockConfiguredMedia()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-disallowed-import-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            await File.WriteAllTextAsync(Path.Combine(content.FullName, "movie.mkv"), "valid video");
            await File.WriteAllTextAsync(Path.Combine(content.FullName, "extra.dat"), "unwanted extra");
            var client = new FileClient([
                TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/extra.dat")]);

            Ready(await ApplyAsync(CreateProcessor(), Torrent(content.FullName), Config(autoDelete: false), client, completed: true))
                .Should().BeTrue();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompletedTorrent_DoesNotResubmitPriorityAlreadySetToZero()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-priority-zero-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            await File.WriteAllTextAsync(Path.Combine(content.FullName, "sample.txt"), "sample");
            var excluded = TorrentFile(1, "Movie/sample.txt");
            excluded.Priority = 0;
            var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), excluded]);

            var result = await ApplyAsync(CreateProcessor(), Torrent(content.FullName), Config(autoDelete: false), client, completed: true);

            Ready(result).Should().BeFalse();
            client.PriorityCalls.Should().Be(0);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompletedTorrent_WhenContentDirectoryIsEmpty_RemainsPending()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-no-file-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample.txt")]);

            var result = await ApplyAsync(CreateProcessor(), Torrent(content.FullName), Config(autoDelete: false), client, completed: true);

            Ready(result).Should().BeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompletedTorrent_WithoutAutoDelete_IsReadyWhenAllowedFileExistsAndDisallowedFileWasNeverWritten()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-no-disallowed-file-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            await File.WriteAllTextAsync(Path.Combine(content.FullName, "movie.mkv"), "video");
            var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample.txt")]);

            var result = await ApplyAsync(CreateProcessor(), Torrent(content.FullName), Config(autoDelete: false), client, completed: true);

            Ready(result).Should().BeTrue();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AuxiliaryFiles_DoNotBlockAnOtherwiseAllowedTorrent()
    {
        var client = new FileClient([
            TorrentFile(0, "Movie/movie.mkv"),
            TorrentFile(1, "Movie/.DS_Store"),
            TorrentFile(2, "Movie/desktop.ini"),
            TorrentFile(3, "Movie/.parts")]);

        var result = await ApplyAsync(CreateProcessor(), Torrent("/downloads/Movie"), Config(autoDelete: false), client, completed: true);

        Ready(result).Should().BeTrue();
        client.PriorityCalls.Should().Be(0);
    }

    [Fact]
    public async Task AllFilesExcluded_WhenHnrBlocksDeletion_RemainsPending()
    {
        var torrent = Torrent("/downloads/Movie");
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(torrent, "file filtering", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var client = new FileClient([TorrentFile(0, "Movie/sample.txt")]);

        var result = await ApplyAsync(CreateProcessor(seeding.Object), torrent, Config(autoDelete: true), client, completed: true);

        Ready(result).Should().BeFalse();
        Deleted(result).Should().BeFalse();
        client.PriorityCalls.Should().Be(0);
        seeding.VerifyAll();
    }

    [Theory]
    [InlineData(".txt")]
    [InlineData(".png")]
    [InlineData(".exe")]
    [InlineData(".rar")]
    [InlineData(".mkv")]
    public async Task PartialExclusion_WhenHnrBlocksCleanup_DoesNotBlockImport(string extension)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-hnr-cleanup-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            await File.WriteAllTextAsync(Path.Combine(content.FullName, "movie.mkv"), "video");
            var excludedPath = Path.Combine(content.FullName, "sample" + extension);
            await File.WriteAllTextAsync(excludedPath, "sample");
            var torrent = Torrent(content.FullName);
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(s => s.HnrAllowsDeleteAsync(torrent, "file filtering", It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            var client = new FileClient([TorrentFile(0, "Movie/movie.mkv"), TorrentFile(1, "Movie/sample" + extension)]);

            var cfg = Config(autoDelete: true);
            cfg.Torrent.FileNameExclusionRegex = ["sample"];
            var result = await ApplyAsync(CreateProcessor(seeding.Object), torrent, cfg, client, completed: true);

            Ready(result).Should().BeTrue("valid media can be imported without deleting H&R-protected excluded files");
            File.Exists(excludedPath).Should().BeTrue();
            seeding.VerifyAll();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompletedTorrent_WhenStorageIsUnavailable_RemainsPending()
    {
        var unavailableRoot = Path.Combine(TestPaths.TempPath, $"torrentarr-offline-{Guid.NewGuid():N}");
        var torrent = Torrent(Path.Combine(unavailableRoot, "Movie"));
        torrent.SavePath = unavailableRoot;
        var client = new FileClient([
            TorrentFile(0, "Movie/movie.mkv"),
            TorrentFile(1, "Movie/sample.txt")]);

        var result = await ApplyAsync(
            CreateProcessor(), torrent, Config(autoDelete: false), client, completed: true);

        Ready(result).Should().BeFalse();
        Directory.Exists(unavailableRoot).Should().BeFalse();
    }

    [Fact]
    public async Task CompletedTorrent_WhenContentRootIsMissingButSavePathExists_RemainsPending()
    {
        var saveRoot = TestPaths.CreateTempSubdirectory("torrentarr-empty-mount-");
        try
        {
            var torrent = Torrent(Path.Combine(saveRoot.FullName, "Movie"));
            torrent.SavePath = saveRoot.FullName;
            var client = new FileClient([
                TorrentFile(0, "Movie/movie.mkv"),
                TorrentFile(1, "Movie/sample.txt")]);

            var result = await ApplyAsync(
                CreateProcessor(), torrent, Config(autoDelete: false), client, completed: true);

            Ready(result).Should().BeFalse();
        }
        finally
        {
            saveRoot.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurableAppliedFilterRecoversBothPriorInspectionAndRemovalWarnings(bool cleanup)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-filter-receipt-");
        try
        {
            var path = Path.Combine(root.FullName, "movie.mkv");
            await File.WriteAllTextAsync(path, "fixture");
            var arr = Config(true); arr.Category = "radarr";
            var config = new TorrentarrConfig(); config.ArrInstances["Radarr"] = arr;
            var torrent = Torrent(path); torrent.EndpointBinding = new string('A', 64); torrent.State = "uploading";
            torrent.Progress = 1; torrent.AmountLeft = 0; torrent.Size = 7; torrent.TotalSize = 7; torrent.CompletionOn = 2; torrent.ReportedDownloadPath = "";
            var client = new FileClient([new TorrentFile { Index = 0, Name = "movie.mkv", Size = 7, Priority = 1, Progress = 1 }]) { CurrentTorrent = torrent };
            var issues = new Mock<IOperationalIssueReporter>();
            var processor = CreateProcessor(issues: issues.Object, config: config);
            var policy = (string)typeof(TorrentProcessor).GetMethod("ContentScanPolicy", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(processor, [torrent, arr.Torrent, null])!;
            var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
            media.Setup(m => m.ValidateFileAsync(path, It.IsAny<CancellationToken>())).ReturnsAsync(new MediaValidationResult { IsValid = true, IsMediaFile = true });
            (await TorrentContentScan.InspectAsync(_db, torrent, client, media.Object, policy, _ => path, _ => (null, null), _ => Task.FromResult(true), default)).Should().NotBeNull();
            await TorrentContentScan.MarkFilterAppliedAsync(_db, torrent, policy, default);
            foreach (var code in new[] { "torrent.file-filter.inspection", "torrent.removal.RejectedByAllowlist" })
                _db.OperationalIssues.Add(new() { Code = code, ClientInstance = torrent.ClientInstanceId, SubjectType = "torrent", SubjectId = torrent.Hash });
            await _db.SaveChangesAsync();
            if (cleanup)
            {
                var method = typeof(TorrentProcessor).GetMethod("CompleteExcludedFileCleanupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                (await (Task<bool>)method.Invoke(processor, [client, torrent, arr, CancellationToken.None])!).Should().BeTrue();
            }
            else Ready(await ApplyAsync(processor, torrent, arr, client, true)).Should().BeTrue();
            var reconcile = typeof(TorrentProcessor).GetMethod("ReconcileRemovalWarningsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)reconcile.Invoke(processor, [torrent, torrent.Category, CancellationToken.None])!;
            foreach (var code in new[] { "torrent.file-filter.inspection", "torrent.removal.RejectedByAllowlist" })
                issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == code && r.SubjectId == torrent.Hash), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
            client.PriorityCalls.Should().Be(0);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task AllowlistWarning_ReportsChangesAndRecurrenceAfterResolution()
    {
        var logger = new Mock<ILogger<TorrentProcessor>>();
        var protection = new Mock<ISeedingService>();
        protection.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var processor = CreateProcessor(protection.Object, logger: logger.Object);
        var torrent = Torrent("/downloads/Movie");
        var client = new FileClient([TorrentFile(0, "Movie/bad.exe")]);
        await ApplyAsync(processor, torrent, Config(false), client, true);
        await ApplyAsync(processor, torrent, Config(false), client, true);
        await ApplyAsync(processor, torrent, Config(false), new FileClient([TorrentFile(0, "Movie/other.exe")]), true);
        await ApplyAsync(processor, torrent, Config(false), new FileClient([TorrentFile(0, "Movie/movie.mkv")]), true);
        await ApplyAsync(processor, torrent, Config(false), client, true);
        var logs = logger.Invocations.Where(i => i.Method.Name == "Log"
            && i.Arguments[2]?.ToString()?.StartsWith("Import blocked by file allowlist") == true).ToList();
        logs.Count(i => (LogLevel)i.Arguments[0]! == LogLevel.Warning).Should().Be(3);
        logs.Count(i => (LogLevel)i.Arguments[0]! == LogLevel.Debug).Should().Be(1);
        client.PriorityCalls.Should().Be(0, "HnR protection preserves downloads while import rejection is reported");
    }

    [Theory]
    [InlineData("hnr.protected", LogLevel.Information)]
    [InlineData("hnr.unknown", LogLevel.Information)]
    [InlineData("torrent.minimum-age,stalled.grace", LogLevel.Information)]
    [InlineData("torrent.minimum-age", LogLevel.Information)]
    [InlineData("torrent.minimum-age,client.disconnected", LogLevel.Warning)]
    [InlineData("stalled.grace", LogLevel.Warning)]
    [InlineData("hnr.protected,client.disconnected", LogLevel.Warning)]
    [InlineData("allowlist.files-unavailable", LogLevel.Warning)]
    public async Task AllowlistDeferralAfterCacheReset_UsesProtectionDecisionSeverity(string blockers, LogLevel expected)
    {
        var logger = new Mock<ILogger<TorrentProcessor>>();
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        var protection = new Mock<ISeedingService>();
        protection.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var decision = new RemovalDecision(blockers.Split(',').Select(code => new RemovalBlocker(code, "Observed blocker", "Recheck")).ToArray());
        protection.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.RejectedByAllowlist, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => decision);
        var processor = CreateProcessor(protection.Object, cache: cache, logger: logger.Object);
        var torrent = Torrent("/downloads/Movie");
        var client = new FileClient([TorrentFile(0, "Movie/release.rar")]);
        await ApplyAsync(processor, torrent, Config(false), client, true);
        await ApplyAsync(processor, torrent, Config(false), client, true);
        cache.Clear();
        await ApplyAsync(processor, torrent, Config(false), client, true);
        if (expected == LogLevel.Information)
        {
            // Escalate immediately if fresh evidence detects an unexpected blocker.
            decision = new RemovalDecision([new("client.disconnected", "Unable to verify files", "Retry")]);
            await ApplyAsync(processor, torrent, Config(false), client, true);
        }
        var levels = logger.Invocations.Where(i => i.Method.Name == "Log"
            && i.Arguments[2]?.ToString()?.StartsWith("Import blocked by file allowlist") == true)
            .Select(i => (LogLevel)i.Arguments[0]!).ToArray();
        levels.Should().Equal(expected == LogLevel.Information
            ? new[] { expected, LogLevel.Debug, expected, LogLevel.Warning }
            : new[] { expected, LogLevel.Debug, expected });
        client.PriorityCalls.Should().Be(0);
    }

    [Fact]
    public async Task AllowlistAgeContextCannotHideInspectionFailure()
    {
        var protection = new Mock<ISeedingService>();
        var issues = new Mock<IOperationalIssueReporter>();
        var deletion = new Mock<ISafeDeletionService>();
        var failure = new IOException("Fixture protection inspection failed.");
        protection.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        protection.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), TorrentRemovalIntent.RejectedByAllowlist,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemovalDecision([new("torrent.minimum-age", "Too young", "Wait"),
                new("stalled.grace", "Grace not elapsed", "Wait")])
            { InspectionError = failure });
        var client = new FileClient([TorrentFile(0, "Movie/release.rar")]);
        var processor = CreateProcessor(protection.Object, deletion: deletion.Object, issues: issues.Object);
        var actual = await Assert.ThrowsAsync<IOException>(() => ApplyAsync(processor, Torrent("/downloads/Movie"), Config(false), client, completed: true));
        actual.Should().BeSameAs(failure);
        issues.Verify(i => i.ResolveAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()), Times.Never);
        client.PriorityCalls.Should().Be(0);
        deletion.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Movie/release.rar", true)]
    [InlineData("Movie/release.r00", true)]
    [InlineData("Movie/release.R123", true)]
    [InlineData("Movie/release.exe", false)]
    public async Task RejectedContent_ExplainsArchivesWithoutAllowingImport(string name, bool archive)
    {
        var logger = new Mock<ILogger<TorrentProcessor>>();
        var client = new FileClient([TorrentFile(0, name), TorrentFile(1, "Movie/sample.mkv")]);
        Ready(await ApplyAsync(CreateProcessor(logger: logger.Object), Torrent("/downloads/Movie"), Config(false), client, true)).Should().BeFalse();
        var message = logger.Invocations.Single(i => i.Method.Name == "Log"
            && i.Arguments[2]?.ToString()?.StartsWith("Import blocked by file allowlist") == true).Arguments[2]!.ToString()!;
        message.Should().Contain(name).And.Contain("extension");
        message.Contains("archive contents cannot be imported").Should().Be(archive);
        message.Should().NotContain("archive-only");
        client.PriorityCalls.Should().Be(1);
    }

    [Theory]
    [InlineData("Movie/release.rar", "allowlist.hnr", "archive-only")]
    [InlineData("Movie/.DS_Store", "allowlist.auxiliary-only", "only contains auxiliary files")]
    public async Task RejectedContent_ReportsPreciseHoldAndNeverChangesProtectedPriorities(string path, string code, string detail)
    {
        var protection = new Mock<ISeedingService>();
        var issues = new Mock<IOperationalIssueReporter>();
        var client = new FileClient([TorrentFile(0, path)]);
        var result = await ApplyAsync(CreateProcessor(protection.Object, issues: issues.Object),
            Torrent("/downloads/Movie"), Config(false), client, completed: true);
        Ready(result).Should().BeFalse();
        Deleted(result).Should().BeFalse();
        client.PriorityCalls.Should().Be(0);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.removal.RejectedByAllowlist"
            && r.Evidence!.Removal!.Blockers.Any(b => b.Code == code && b.Reason.Contains(detail))),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("extension-invalid", "FileExtensionAllowlist")]
    [InlineData("extension-matched-before-invalid", "FileExtensionAllowlist")]
    [InlineData("extension-timeout", "FileExtensionAllowlist")]
    [InlineData("extension-matched-before-timeout", "FileExtensionAllowlist")]
    [InlineData("extension-blank", "FileExtensionAllowlist")]
    [InlineData("filename-invalid", "FileNameExclusionRegex")]
    [InlineData("folder-invalid", "FolderExclusionRegex")]
    [InlineData("filename-timeout", "FileNameExclusionRegex")]
    [InlineData("folder-timeout", "FolderExclusionRegex")]
    public async Task UnknownFileFilterCannotAuthorizePriorityOrTorrentRemoval(string scenario, string field)
    {
        var issues = new Mock<IOperationalIssueReporter>();
        var deletion = new Mock<ISafeDeletionService>();
        var config = Config(autoDelete: true);
        var longExtension = "." + new string('a', 180) + "!";
        var path = "Movie/movie.mkv";
        switch (scenario)
        {
            case "extension-invalid": config.Torrent.FileExtensionAllowlist = ["[invalid"]; break;
            case "extension-matched-before-invalid": config.Torrent.FileExtensionAllowlist = [".mkv", "[invalid"]; break;
            case "extension-timeout": config.Torrent.FileExtensionAllowlist = [@"\.(a+)+$"]; path = "Movie/movie" + longExtension; break;
            case "extension-matched-before-timeout": config.Torrent.FileExtensionAllowlist = [longExtension, @"\.(a+)+$"]; path = "Movie/movie" + longExtension; break;
            case "extension-blank": config.Torrent.FileExtensionAllowlist = [" "]; break;
            case "filename-invalid": config.Torrent.FileNameExclusionRegex = ["[invalid"]; break;
            case "folder-invalid": config.Torrent.FolderExclusionRegex = ["[invalid"]; break;
            case "filename-timeout": config.Torrent.FileNameExclusionRegex = [@"^(a+)+$"]; path = "Movie/" + new string('a', 180) + "!.mkv"; break;
            case "folder-timeout": config.Torrent.FolderExclusionRegex = [@"^(a+)+$"]; path = "Movie/" + new string('a', 180) + "!/movie.mkv"; break;
        }
        var client = new FileClient([TorrentFile(0, path)]);
        var torrent = Torrent("/downloads/Movie");
        var processor = CreateProcessor(deletion: deletion.Object, issues: issues.Object);
        var result = await ApplyAsync(processor, torrent, config, client, completed: true);
        Ready(result).Should().BeFalse();
        Deleted(result).Should().BeFalse();
        client.PriorityCalls.Should().Be(0);
        deletion.Verify(d => d.RemoveRejectedAllowlistTorrentAsync(It.IsAny<TorrentInfo>(),
            It.IsAny<Func<CancellationToken, Task<bool?>>>(), It.IsAny<CancellationToken>()), Times.Never());
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.file-filter.inspection"
            && r.Evidence!.Removal!.Blockers.Any(b => b.Code == "allowlist.pattern-unavailable" && b.Reason.Contains(field))
            && !r.Impact.Contains("[invalid")), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task UnknownPatternRevokesOnlyCachedFilterProofAndIssueClearsAfterFreshSuccess()
    {
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        var torrent = Torrent("/downloads/Movie");
        cache.MarkFileFiltered(torrent.ClientInstanceId, torrent.Hash);
        cache.MarkFilePrioritiesApplied(torrent.ClientInstanceId, torrent.Hash);
        cache.SetName(torrent.ClientInstanceId, torrent.Hash, "original name");
        cache.MarkFileFiltered("other-client", torrent.Hash);
        var config = new TorrentarrConfig();
        var arr = Config(false);
        arr.Category = torrent.Category;
        arr.Torrent.FileExtensionAllowlist = ["[invalid"];
        config.ArrInstances["Radarr"] = arr;
        var issues = new Mock<IOperationalIssueReporter>();
        const string inspectionCode = "torrent.file-filter.inspection";
        _db.OperationalIssues.Add(new()
        {
            Code = inspectionCode,
            Category = "automation",
            ClientInstance = torrent.ClientInstanceId,
            SubjectType = "torrent",
            SubjectId = torrent.Hash,
            ArrInstance = "Radarr",
            LastObserved = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();
        var processor = CreateProcessor(cache: cache, issues: issues.Object, config: config);
        var client = new FileClient([TorrentFile(0, "Movie/movie.mkv")]);
        var reconcile = typeof(TorrentProcessor).GetMethod("ReconcileRemovalWarningsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Ready(await ApplyAsync(processor, torrent, arr, client, completed: true)).Should().BeFalse();
        await (Task)reconcile.Invoke(processor, [torrent, torrent.Category, CancellationToken.None])!;
        cache.IsFileFiltered(torrent.ClientInstanceId, torrent.Hash).Should().BeFalse();
        cache.AreFilePrioritiesApplied(torrent.ClientInstanceId, torrent.Hash).Should().BeFalse();
        cache.GetName(torrent.ClientInstanceId, torrent.Hash).Should().Be("original name");
        cache.IsFileFiltered("other-client", torrent.Hash).Should().BeTrue();
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == inspectionCode), It.IsAny<CancellationToken>()), Times.Never());

        arr.Torrent.FileExtensionAllowlist = [".mkv"];
        Ready(await ApplyAsync(processor, torrent, arr, client, completed: true)).Should().BeTrue();
        await (Task)reconcile.Invoke(processor, [torrent, torrent.Category, CancellationToken.None])!;
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == inspectionCode), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task UnavailableSharedFilter_ReportsActionableHoldWithoutTouchingPriorities()
    {
        var issues = new Mock<IOperationalIssueReporter>();
        var client = new FileClient([TorrentFile(0, "Movie/movie.mkv")]);
        var config = Config(false);
        config.Torrent.SharedFileFilters = ["not-loaded"];
        Ready(await ApplyAsync(CreateProcessor(issues: issues.Object), Torrent("/downloads/Movie"), config, client, true)).Should().BeFalse();
        client.PriorityCalls.Should().Be(0);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Evidence!.Removal!.Blockers
            .Any(b => b.Code == "allowlist.shared-unavailable" && b.Remediation.Contains("next refresh"))),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedContent_RefreshesFilesBeforeAuthorizingCleanup(bool eligibleFileAppears)
    {
        var torrent = Torrent("/downloads/Movie");
        var client = new FileClient([TorrentFile(0, "Movie/release.rar")])
        {
            CurrentTorrent = torrent,
            LatestFiles = [TorrentFile(0, eligibleFileAppears ? "Movie/release.mkv" : "Movie/release.rar")]
        };
        var protection = new Mock<ISeedingService>();
        protection.Setup(s => s.HnrAllowsDeleteAsync(torrent, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        protection.Setup(s => s.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist,
            It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var deletion = new Mock<ISafeDeletionService>();
        deletion.Setup(s => s.RemoveRejectedAllowlistTorrentAsync(torrent,
            It.IsAny<Func<CancellationToken, Task<bool?>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SafeDeletionResult(true, false, 1));
        var result = await ApplyAsync(CreateProcessor(protection.Object, deletion: deletion.Object), torrent, Config(false), client, true);
        Deleted(result).Should().Be(!eligibleFileAppears);
        deletion.Verify(s => s.RemoveRejectedAllowlistTorrentAsync(torrent,
            It.IsAny<Func<CancellationToken, Task<bool?>>>(), It.IsAny<CancellationToken>()), eligibleFileAppears ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SingleFileResolution_DoesNotSelectSiblingWithQbitFileName(bool mapped)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-single-");
        try
        {
            var content = Path.Combine(root.FullName, "actual-download.mkv");
            var sibling = Path.Combine(root.FullName, "name-from-qbit.txt");
            File.WriteAllText(content, "content");
            File.WriteAllText(sibling, "sibling");
            var torrent = Torrent(content);
            var config = new TorrentarrConfig();
            if (mapped)
            {
                torrent.SavePath = "/downloads";
                torrent.ContentPath = "/downloads/actual-download.mkv";
                config.TorrentClients[torrent.ClientInstanceId] = new()
                {
                    Maintenance = new() { PathMappings = [new() { ClientPath = "/downloads", LocalPath = root.FullName }] }
                };
            }
            var processor = CreateProcessor(config: config);
            var method = typeof(TorrentProcessor).GetMethod("ResolveReferencedLocalPath", BindingFlags.NonPublic | BindingFlags.Instance)!;

            var resolveSibling = () => method.Invoke(processor, [torrent, "name-from-qbit.txt", null]);
            resolveSibling.Should().Throw<TargetInvocationException>().WithInnerException<InvalidOperationException>();
            method.Invoke(processor, [torrent, "actual-download.mkv", null]).Should().Be(Path.GetFullPath(content));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AutoDelete_PathTraversal_RemainsBlockedAndDoesNotDeleteOutsideContentRoot()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-traversal-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            var allowed = Path.Combine(content.FullName, "movie.mkv");
            var outside = Path.Combine(root.FullName, "outside.txt");
            await File.WriteAllTextAsync(allowed, "video");
            await File.WriteAllTextAsync(outside, "keep");
            var client = new FileClient([
                TorrentFile(0, "Movie/movie.mkv"),
                TorrentFile(1, "../outside.txt")]);

            var result = await ApplyAsync(CreateProcessor(), Torrent(content.FullName), Config(autoDelete: true), client, completed: true);

            Ready(result).Should().BeFalse();
            File.Exists(outside).Should().BeTrue();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AutoDelete_IntermediateSymlink_RemainsBlockedAndDoesNotDeleteTarget()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = TestPaths.CreateTempSubdirectory("torrentarr-symlink-");
        try
        {
            var content = Directory.CreateDirectory(Path.Combine(root.FullName, "Movie"));
            var outside = Directory.CreateDirectory(Path.Combine(root.FullName, "outside"));
            var target = Path.Combine(outside.FullName, "sample.txt");
            await File.WriteAllTextAsync(target, "keep");
            await File.WriteAllTextAsync(Path.Combine(content.FullName, "movie.mkv"), "video");
            Directory.CreateSymbolicLink(Path.Combine(content.FullName, "linked"), outside.FullName);
            var client = new FileClient([
                TorrentFile(0, "Movie/movie.mkv"),
                TorrentFile(1, "Movie/linked/sample.txt")]);

            var result = await ApplyAsync(CreateProcessor(), Torrent(content.FullName), Config(autoDelete: true), client, completed: true);

            Ready(result).Should().BeFalse();
            File.Exists(target).Should().BeTrue();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AutoDelete_ContentRootSymlink_RemainsBlockedAndDoesNotDeleteTarget()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = TestPaths.CreateTempSubdirectory("torrentarr-root-symlink-");
        try
        {
            var outside = Directory.CreateDirectory(Path.Combine(root.FullName, "outside"));
            var target = Path.Combine(outside.FullName, "sample.txt");
            await File.WriteAllTextAsync(target, "keep");
            var contentLink = Path.Combine(root.FullName, "Movie");
            await File.WriteAllTextAsync(Path.Combine(outside.FullName, "movie.mkv"), "video");
            Directory.CreateSymbolicLink(contentLink, outside.FullName);
            var client = new FileClient([
                TorrentFile(0, "Movie/movie.mkv"),
                TorrentFile(1, "Movie/sample.txt")]);

            var result = await ApplyAsync(CreateProcessor(), Torrent(contentLink), Config(autoDelete: true), client, completed: true);

            Ready(result).Should().BeFalse();
            File.Exists(target).Should().BeTrue();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AllowlistWarning_ShowsBoundedExamplesAndSuppressesRetries()
    {
        var logger = new Mock<ILogger<TorrentProcessor>>();
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var processor = CreateProcessor(seeding.Object, logger: logger.Object);
        var files = Enumerable.Range(0, 8).Select(i => TorrentFile(i, $"Movie/sample{i}.txt")).ToList();
        var client = new FileClient(files);
        var torrent = Torrent("/downloads/Movie");
        Ready(await ApplyAsync(processor, torrent, Config(false), client, true)).Should().BeFalse();
        Ready(await ApplyAsync(processor, torrent, Config(false), client, true)).Should().BeFalse();
        var warning = logger.Invocations.Where(i => i.Method.Name == "Log" && i.Arguments[0] is LogLevel.Warning
            && i.Arguments[2]?.ToString()?.StartsWith("Import blocked by file allowlist") == true)
            .Should().ContainSingle().Subject!.Arguments[2]?.ToString();
        warning.Should().Contain("8 total, 3 more").And.Contain("sample0.txt").And.Contain("sample4.txt").And.NotContain("sample5.txt");
    }

    [Theory]
    [InlineData("hnr.protected", LogLevel.Information)]
    [InlineData("hnr.unknown", LogLevel.Information)]
    [InlineData("hnr.unknown.deadline-unachievable,seeding.limit", LogLevel.Information)]
    [InlineData("hnr.protected.deadline-critical,seeding.limit", LogLevel.Information)]
    [InlineData("hnr.unknown.native-stop-risk.deadline-warning", LogLevel.Information)]
    [InlineData("hnr.protected.deadline-critical,client.disconnected", LogLevel.Warning)]
    [InlineData("hnr.protected.native-stop-risk", LogLevel.Information)]
    [InlineData("hnr.protected,seeding.limit", LogLevel.Information)]
    [InlineData("stalled.grace", LogLevel.Information)]
    [InlineData("torrent.minimum-age,seeding.minimum,seeding.removal-disabled", LogLevel.Information)]
    [InlineData("hnr.unknown,seeding.limit", LogLevel.Information)]
    [InlineData("torrent.changed", LogLevel.Information)]
    [InlineData("hnr.protected.deadline-warning,stalled.grace", LogLevel.Information)]
    [InlineData("allowlist.hnr,torrent.minimum-age,stalled.grace", LogLevel.Information)]
    [InlineData("allowlist.hnr,torrent.minimum-age,client.disconnected", LogLevel.Warning)]
    [InlineData("allowlist.hnr,stalled.grace", LogLevel.Warning)]
    [InlineData("storage.mapping", LogLevel.Warning)]
    public async Task RemovalDiagnostics_ReportIssuesIndependentlyOfLogSuppression(string code, LogLevel firstLevel)
    {
        var logger = new Mock<ILogger<TorrentProcessor>>();
        var issues = new Mock<IOperationalIssueReporter>();
        var config = new TorrentarrConfig();
        var torrent = Torrent("/downloads/Movie");
        var client = new FileClient([]) { CurrentTorrent = torrent };
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { [torrent.ClientInstanceId] = client });
        registry.Setup(r => r.GetClient(torrent.ClientInstanceId)).Returns(client);
        var processor = new TorrentProcessor(logger.Object, registry.Object, _db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), issues: issues.Object);
        var method = typeof(TorrentProcessor).GetMethod("LogRemovalBlocked", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task Block(string reason, string blocker = "")
        {
            var decision = new RemovalDecision((blocker.Length == 0 ? code : blocker).Split(',')
                .Select(code => new RemovalBlocker(code, reason, "Review settings")).ToArray());
            await (Task)method.Invoke(processor, [torrent, TorrentRemovalIntent.RejectedByAllowlist, decision.Reason, null, decision])!;
        }
        await Block("ratio=0.048; seed=480000s");
        await Block("ratio=0.049; seed=480300s");
        config.Apply(new TorrentarrConfig
        {
            Settings = { Tagless = true },
            TorrentClients = { [torrent.ClientInstanceId] = new() { ManagedCategories = [torrent.Category] } }
        }, 1);
        await Block("ratio=0.050; seed=480600s");
        var logs = logger.Invocations.Where(i => i.Method.Name == "Log").ToList();
        logs.Select(i => (LogLevel)i.Arguments[0]!).Should().Equal(firstLevel, LogLevel.Debug, firstLevel);
        var expectedWait = firstLevel == LogLevel.Information;
        issues.Verify(i => i.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()), expectedWait ? Times.Never() : Times.Exactly(3));
        issues.Verify(i => i.ResolveAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()), expectedWait ? Times.Exactly(3) : Times.Never());
        await Block("new blocker", "client.disconnected");
        ((LogLevel)logger.Invocations.Last(i => i.Method.Name == "Log").Arguments[0]!).Should().Be(LogLevel.Warning);
        // A successful fresh observation in a qBit-only category is actual
        // recovery evidence for an obsolete Arr allowlist warning.
        torrent.State = "checkingUP";
        await processor.ProcessTorrentAsync(torrent.Hash, CancellationToken.None);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.removal.RejectedByAllowlist"
            && r.ClientInstance == torrent.ClientInstanceId && r.SubjectId == torrent.Hash), It.IsAny<CancellationToken>()),
            expectedWait ? Times.Exactly(4) : Times.Once());
        await Block("new blocker", "client.disconnected");
        ((LogLevel)logger.Invocations.Last(i => i.Method.Name == "Log").Arguments[0]!).Should().Be(LogLevel.Warning);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task RemovalDiagnostic_NeverPersistsAnEmptyReason(string reason)
    {
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = CreateProcessor(issues: issues.Object);
        var method = typeof(TorrentProcessor).GetMethod("LogRemovalBlocked", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)method.Invoke(processor, [Torrent("/downloads/Movie"), TorrentRemovalIntent.RejectedByAllowlist,
            reason, null, null])!;

        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Impact.Contains("No removal decision was supplied")
            && r.Evidence!.Removal!.Context!.Contains("wait for fresh inspection")), It.IsAny<CancellationToken>()), Times.Once);
    }

    private TorrentProcessor CreateProcessor(
        ISeedingService? seeding = null,
        ITorrentCacheService? cache = null, ISafeDeletionService? deletion = null, ILogger<TorrentProcessor>? logger = null,
        IOperationalIssueReporter? issues = null, TorrentarrConfig? config = null) => new(
        logger ?? NullLogger<TorrentProcessor>.Instance,
        new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
        _db,
        config ?? new TorrentarrConfig(),
        cache ?? new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
        seedingService: seeding ?? ClearedProtection(), safeDeletion: deletion, issues: issues);

    private static ISeedingService ClearedProtection()
    {
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        return seeding.Object;
    }

    private static ArrInstanceConfig Config(bool autoDelete) => new()
    {
        Torrent =
        {
            FolderExclusionRegex = [],
            FileNameExclusionRegex = [],
            FileExtensionAllowlist = [".mkv"],
            AutoDelete = autoDelete
        }
    };

    private static TorrentInfo Torrent(string contentPath) => new()
    {
        Hash = "allowlist-hash",
        AddedOn = 1,
        Name = "Movie",
        Category = "radarr",
        Tags = "",
        SuperSeeding = false,
        AmountLeft = 1,
        ContentPath = contentPath,
        SavePath = Path.GetDirectoryName(contentPath) ?? contentPath,
        QBitInstanceName = "qBit"
    };

    private static TorrentFile TorrentFile(int index, string name) => new() { Index = index, Name = name, Priority = 1 };

    private static async Task<object> ApplyAsync(
        TorrentProcessor processor,
        TorrentInfo torrent,
        ArrInstanceConfig config,
        QBittorrentClient client,
        bool completed)
    {
        // Supply the native progress/remaining-byte evidence matching the requested fixture state.
        torrent.Progress = completed ? 1 : 0;
        torrent.AmountLeft = completed ? 0 : 1;
        if (client is FileClient fixture) fixture.CurrentTorrent ??= torrent;
        var method = typeof(TorrentProcessor).GetMethod("ApplyFileFilterAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)method.Invoke(processor, [torrent, config, client, completed, CancellationToken.None, null])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Ready(object result) => (bool)result.GetType().GetProperty("Ready")!.GetValue(result)!;
    private static bool Deleted(object result) => (bool)result.GetType().GetProperty("Deleted")!.GetValue(result)!;

    private sealed class FileClient(List<TorrentFile> files) : QBittorrentClient("127.0.0.1", 1, "u", "p"), ITorrentClient
    {
        public bool PriorityResult { get; init; } = true;
        public Exception? PriorityException { get; init; }
        public int PriorityCalls { get; private set; }
        public List<TorrentFile>? LatestFiles { get; init; }
        public List<TorrentFile>? FinalFiles { get; init; }
        public TorrentInfo? CurrentTorrent { get; set; }
        public TorrentInfo? FinalTorrent { get; init; }
        private int _fileReads;
        private int _torrentReads;

        Task<string> ITorrentClient.GetVersionAsync(CancellationToken ct) => Task.FromResult("v5.3.1");

        public override Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default) =>
            Task.FromResult(++_fileReads >= 3 && FinalFiles != null ? FinalFiles : _fileReads > 1 && LatestFiles != null ? LatestFiles : files);

        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default) =>
            Task.FromResult(++_torrentReads > 1 && FinalTorrent != null ? FinalTorrent : CurrentTorrent);

        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<List<TorrentInfo>>(CurrentTorrent == null ? [] : [CurrentTorrent]);

        public override Task<bool> SetFilePriorityAsync(string hash, int[] fileIds, int priority, CancellationToken ct = default)
        {
            PriorityCalls++;
            if (PriorityException != null)
                throw PriorityException;
            if (!PriorityResult) FailureObservation.Record(FailureDiagnostics.Create("qBittorrent", "filePrio", "http-rejected", 400));
            return Task.FromResult(PriorityResult);
        }
    }
}

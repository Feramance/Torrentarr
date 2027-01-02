using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class FreeSpaceReviewTests : IDisposable
{
    [Theory]
    [InlineData("downloading", false, true)]
    [InlineData("uploading", true, true)]
    [InlineData("stalledUP", true, true)]
    [InlineData("stoppedUP", true, true)]
    [InlineData("checkingUP", true, false)]
    public async Task StorageResumeSettlesAfterFreshCompletionOrActiveDownload(string state, bool complete, bool settled)
    {
        var torrent = new TorrentInfo
        {
            Hash = "finish",
            ClientInstanceId = "one",
            AddedOn = 1,
            State = "pausedDL",
            Category = "movies",
            AmountLeft = 1
        };
        var client = Client("one", false, torrent);
        _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "one", FreeSpacePaused = true, TorrentAddedOn = 1 });
        await _db.SaveChangesAsync();
        (await Resume()).Should().BeTrue();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().NotBeNull();

        torrent.State = state;
        if (complete) { torrent.Progress = 1; torrent.AmountLeft = 0; }
        await Resume();
        (TorrentStateCommands.PendingCommand(_db, torrent) == null).Should().Be(settled);
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().Be(!settled);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StorageResumeWaitsForObservedZeroRemainingBeforeReleasingItsMarker()
    {
        var torrent = new TorrentInfo
        {
            Hash = "finish-unknown-remaining",
            ClientInstanceId = "one",
            AddedOn = 1,
            State = "pausedDL",
            Category = "movies",
            AmountLeft = 1
        };
        var client = Client("one", false, torrent);
        _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "one", FreeSpacePaused = true, TorrentAddedOn = 1 });
        await _db.SaveChangesAsync();
        (await Resume()).Should().BeTrue();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().NotBeNull();

        var current = new TorrentInfo
        {
            Hash = torrent.Hash,
            ClientInstanceId = "one",
            AddedOn = torrent.AddedOn,
            State = "stalledUP",
            Category = torrent.Category,
            SavePath = torrent.SavePath,
            Progress = 1
        };
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([current]);
        client.Setup(c => c.GetTorrentAsync(current.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(current);
        await Resume();

        TorrentStateCommands.PendingCommand(_db, current).Should().NotBeNull();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeTrue();

        current.AmountLeft = 0;
        await Resume();
        TorrentStateCommands.PendingCommand(_db, current).Should().BeNull();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingStorageCommandReconcilesWhenAllocationDisabled(bool removeCategories)
    {
        var torrent = new TorrentInfo
        {
            Hash = "disabled",
            ClientInstanceId = "one",
            AddedOn = 1,
            State = "pausedDL",
            Category = "movies",
            AmountLeft = 1
        };
        var client = Client("one", false, torrent);
        _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "one", FreeSpacePaused = true, TorrentAddedOn = 1 });
        await _db.SaveChangesAsync();
        (await Resume()).Should().BeTrue();
        if (!removeCategories) _config.TorrentClients["one"].FreeSpace[0].Enabled = false;
        torrent.State = "downloading";
        var categories = removeCategories ? new HashSet<string>() : new HashSet<string> { "movies" };
        var result = await Service().ProcessAsync(categories);
        result.Available.Should().BeFalse();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeFalse();
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
        client.Invocations.Clear();
        await Service().ProcessAsync(categories);
        client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, 100, true, false, true, "current", 1)]
    [InlineData(true, 100, false, true, true, "current", 1)]
    [InlineData(false, 100, true, false, true, "current", 0)]
    [InlineData(true, 30, true, false, true, "current", 0)]
    [InlineData(true, 100, true, false, false, "current", 0)]
    [InlineData(true, 100, true, false, true, "previous", 0)]
    [InlineData(true, 100, true, false, true, null, 0)]
    public async Task DisablingLastMonitorReconcilesOnlyOwnedPausesWithVerifiedCapacity(bool mapped, long capacity,
        bool originalTagless, bool currentTagless, bool autoResume, string? savedEndpoint, int expectedResumes)
    {
        var owned = new TorrentInfo { Hash = "owned", EndpointBinding = "current", AddedOn = 1, State = "stoppedDL", Category = "movies", AmountLeft = 40 };
        var running = new TorrentInfo { Hash = "running", AddedOn = 1, State = "downloading", Category = "movies", AmountLeft = 5 };
        var manual = new TorrentInfo { Hash = "manual", AddedOn = 1, State = "stoppedDL", Category = "movies", AmountLeft = 5 };
        var ignored = new TorrentInfo { Hash = "ignored", AddedOn = 1, State = "stoppedDL", Category = "movies", Tags = TorrentTags.Ignored, AmountLeft = 5 };
        var client = Client("one", true, owned, running, manual, ignored);
        var settings = _config.TorrentClients["one"];
        var fixturePath = Path.GetTempPath();
        settings.FreeSpace[0].Enabled = false;
        settings.AutoResume = autoResume;
        if (mapped) settings.Maintenance.PathMappings.Add(new() { ClientPath = fixturePath, LocalPath = TestPaths.TempPath });
        if (originalTagless)
        {
            _db.TorrentLibrary.Add(new() { Hash = owned.Hash, QbitInstance = "one", FreeSpacePaused = true, TorrentAddedOn = owned.AddedOn });
            await _db.SaveChangesAsync();
        }
        else owned.Tags = TorrentTags.FreeSpacePaused + ",custom";
        _config.Settings.Tagless = currentTagless;
        foreach (var torrent in new[] { owned, ignored })
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "free-space-pause"),
                new PauseAttribution { AddedOn = torrent.AddedOn, EndpointBinding = savedEndpoint, Owned = true, PauseObserved = true });
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new(),
            read: _ => new("diagnostic-disk", 1000, capacity));

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(expectedResumes);
        client.Verify(c => c.ResumeTorrentAsync(owned.Hash, It.IsAny<CancellationToken>()), Times.Exactly(expectedResumes));
        client.Verify(c => c.ResumeTorrentAsync(It.Is<string>(h => h != owned.Hash), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.PauseTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        if (expectedResumes > 0)
        {
            FreeSpaceService.OwnsStoragePause(owned, "one", _db).Should().BeTrue("the accepted resume still requires a fresh observation");
            owned.State = "downloading";
            await service.ProcessAsync(new HashSet<string> { "movies" });
            FreeSpaceService.OwnsStoragePause(owned, "one", _db).Should().BeFalse();
            if (originalTagless)
                (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeFalse();
            else
            {
                owned.Tags.Should().Be("custom");
                client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(t => t.Count == 1 && t.Contains(TorrentTags.FreeSpacePaused)), It.IsAny<CancellationToken>()), Times.Once);
            }
        }
        else
        {
            FreeSpaceService.OwnsStoragePause(owned, "one", _db).Should().Be(savedEndpoint == "current");
            if (!autoResume)
            {
                owned.State = "stoppedUP";
                owned.Progress = 1;
                owned.AmountLeft = 0;
                await service.ProcessAsync(new HashSet<string>());
                FreeSpaceService.OwnsStoragePause(owned, "one", _db).Should().BeFalse("completion settles the storage mark without resuming the torrent");
                (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeFalse();
                client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            }
        }
    }

    [Theory]
    [InlineData("65", true, 0)]
    [InlineData("10", true, 1)]
    [InlineData("10", false, 0)]
    public async Task DisabledClientMonitorStillHonorsOtherClientsSharedDiskReserve(string reserve, bool autoResume, int expectedResumes)
    {
        var waiting = new TorrentInfo { Hash = "waiting", AddedOn = 1, State = "pausedDL", Category = "movies", AmountLeft = 40, EndpointBinding = "endpoint" };
        var running = new TorrentInfo { Hash = "committed", AddedOn = 1, State = "downloading", Category = "movies", AmountLeft = 5 };
        var retired = Client("retired", false, waiting);
        Client("peer", false, running);
        _config.TorrentClients["retired"].FreeSpace[0].Enabled = false;
        _config.TorrentClients["retired"].AutoResume = autoResume;
        _config.TorrentClients["peer"].FreeSpace[0].Limit = reserve;
        _config.TorrentClients["retired"].Maintenance.PathMappings.Add(new() { ClientPath = Path.GetTempPath(), LocalPath = TestPaths.TempPath });
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("retired", waiting.Hash, "free-space-pause"),
            new PauseAttribution { AddedOn = waiting.AddedOn, EndpointBinding = waiting.EndpointBinding, Owned = true, PauseObserved = true });
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(expectedResumes);
        retired.Verify(c => c.ResumeTorrentAsync(waiting.Hash, It.IsAny<CancellationToken>()), Times.Exactly(expectedResumes));
        retired.Verify(c => c.PauseTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false, "58", 0, false)]
    [InlineData(true, false, "10", 1, false)]
    [InlineData(true, true, "10", 0, true)]
    [InlineData(false, false, "10", 0, false)]
    public async Task ManualPauseWithoutOwnMonitorUsesVerifiedPeerDiskBudget(bool mapped, bool independent,
        string reserve, int expectedResumes, bool routineAllowed)
    {
        var waiting = new TorrentInfo { Hash = "waiting", AddedOn = 1, State = "pausedDL", Category = "movies", AmountLeft = 40, Progress = 0.5 };
        var running = new TorrentInfo { Hash = "running", AddedOn = 2, State = "downloading", Category = "movies", AmountLeft = 5 };
        var own = Client("own", false, waiting, running);
        Client("peer", false);
        var settings = _config.TorrentClients["own"];
        settings.FreeSpace.Clear();
        var monitor = _config.TorrentClients["peer"].FreeSpace[0];
        monitor.Path = Path.Combine(TestPaths.TempPath, "peer-monitor");
        monitor.Limit = reserve;
        if (mapped)
            settings.Maintenance.PathMappings.Add(new() { ClientPath = Path.GetTempPath(), LocalPath = TestPaths.TempPath });
        var independentPath = Path.TrimEndingDirectorySeparator(TestPaths.TempPath);
        var other = independent ? independentPath : Path.Combine(independentPath, "different");
        var service = new SharedDiskService(_config, _registry.Object, _db, other);

        FreeSpaceService.AllowsUnallocatedResume(_config, waiting, settings,
            path => path == other ? "other" : "shared").Should().Be(routineAllowed);
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(expectedResumes);
        own.Verify(c => c.ResumeTorrentAsync(waiting.Hash, It.IsAny<CancellationToken>()), Times.Exactly(expectedResumes));
        own.Verify(c => c.PauseTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 0)]
    [InlineData(true, true, 0)]
    public async Task LegacyMarkerDoesNotAuthorizeResumeOrMarkerRemoval(bool mapped, bool ambiguous, int expected)
    {
        var torrent = new TorrentInfo
        {
            Hash = "legacy",
            AddedOn = 1,
            State = "pausedDL",
            Category = "movies",
            AmountLeft = 10,
            EndpointBinding = "current",
            Tags = TorrentTags.FreeSpacePaused + ",custom",
            ClientInstanceId = "one"
        };
        var client = Client("one", true, torrent);
        if (mapped)
            _config.TorrentClients["one"].Maintenance.PathMappings.Add(new() { ClientPath = Path.GetTempPath(), LocalPath = TestPaths.TempPath });
        if (ambiguous)
        {
            torrent.EndpointBinding = "old";
            var pending = TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Resume)!;
            TorrentStateCommands.RecordOutcome(_db, pending, "uncertain");
            torrent.EndpointBinding = "current";
        }
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(expected);
        if (expected > 0)
        {
            torrent.State = "downloading";
            await service.ProcessAsync(new HashSet<string> { "movies" });
            TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        }
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Exactly(expected));
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        torrent.Tags.Should().Be(TorrentTags.FreeSpacePaused + ",custom");
        FreeSpaceService.OwnsStoragePause(torrent, "one", _db).Should().BeFalse();
    }

    [Fact]
    public async Task ActiveMonitorHonorsAutoResumeDisabled()
    {
        var torrent = new TorrentInfo { Hash = "paused", AddedOn = 1, State = "pausedDL", Category = "movies", AmountLeft = 40 };
        var client = Client("one", false, torrent);
        _config.TorrentClients["one"].AutoResume = false;
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(0);
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OlderFreeSpacePassCannotOverwriteCurrentGeneration()
    {
        var observations = new FreeSpaceObservations();
        var current = new FreeSpaceObservations.Allocation(20, 40, DateTimeOffset.UtcNow, null);
        await observations.SetAsync(_db, "one", "/fixture", 2, current, default);
        await observations.SetAsync(_db, "one", "/fixture", 1, new(1, 2, DateTimeOffset.UtcNow, "Old policy"), default);
        observations.Get(_db, "one", "/fixture", 2).Should().Be(current);
        observations.Get(_db, "one", "/fixture", 1).Should().BeNull();
    }

    [Fact]
    public async Task FreeSpaceObservationsRespectPlatformPathCaseAndClientCase()
    {
        var observations = new FreeSpaceObservations();
        var upper = new FreeSpaceObservations.Allocation(20, 40, DateTimeOffset.UtcNow, "Blocked", true);
        var lower = new FreeSpaceObservations.Allocation(5, 95, DateTimeOffset.UtcNow, null);
        await observations.SetAsync(_db, "one", "/mnt/Media", 2, upper, default);
        await observations.SetAsync(_db, "ONE", "/mnt/media", 2, lower, default);
        observations.Get(_db, "ONE", "/mnt/Media", 2).Should().Be(OperatingSystem.IsWindows() ? lower : upper);
        observations.Get(_db, "one", "/mnt/media", 2).Should().Be(lower);
    }

    [Fact]
    public async Task FailedPublicationFencesOldStoredAllocationUntilFreshSuccessfulWrite()
    {
        var observations = new FreeSpaceObservations();
        var initial = new FreeSpaceObservations.Allocation(20, 40, DateTimeOffset.UtcNow, null);
        await observations.SetAsync(_db, "one", "/fixture", 2, initial, default);
        _db.Database.ExecuteSqlRaw("CREATE TRIGGER fixture_fail_observation BEFORE UPDATE ON torrentarr_free_space_observations BEGIN SELECT RAISE(ABORT, 'fixture failure'); END");
        await observations.SetAsync(_db, "one", "/fixture", 2, new(0, 0, DateTimeOffset.UtcNow, "failed", true), default);
        observations.Get(_db, "one", "/fixture", 2).Should().BeNull();
        _db.Set<FreeSpaceObservationRecord>().AsNoTracking().Single().CommittedBytes.Should().Be(20);
        _db.Database.ExecuteSqlRaw("DROP TRIGGER fixture_fail_observation");
        var current = new FreeSpaceObservations.Allocation(15, 50, DateTimeOffset.UtcNow, null);
        await observations.SetAsync(_db, "one", "/fixture", 2, current, default);
        observations.Get(_db, "one", "/fixture", 2).Should().Be(current);
    }

    [Fact]
    public async Task ReconcilePrunesObsoletePathsAndPreviousSessionAllocations()
    {
        Client("one", false);
        var path = _config.TorrentClients["one"].FreeSpace[0].Path;
        var observations = new FreeSpaceObservations();
        var current = new FreeSpaceObservations.Allocation(20, 40, DateTimeOffset.UtcNow, null);
        await observations.SetAsync(_db, "one", path, _config.Revision, current, default);
        await observations.SetAsync(_db, "one", "/obsolete", _config.Revision, current, default);
        await observations.ReconcileAsync(_db, _config, default);
        _db.Set<FreeSpaceObservationRecord>().AsNoTracking().Should().ContainSingle();
        observations.Get(_db, "one", path, _config.Revision).Should().Be(current);
        var restarted = new FreeSpaceObservations();
        restarted.Get(_db, "one", path, _config.Revision).Should().BeNull();
        await restarted.ReconcileAsync(_db, _config, default);
        _db.Set<FreeSpaceObservationRecord>().AsNoTracking().Should().BeEmpty();
    }

    [Fact]
    public async Task CancelledOrStalePassCannotRecreateObsoletePublicationAfterReconcile()
    {
        Client("one", false);
        var path = _config.TorrentClients["one"].FreeSpace[0].Path;
        var revision = _config.Revision;
        var observations = new FreeSpaceObservations();
        var allocation = new FreeSpaceObservations.Allocation(20, 40, DateTimeOffset.UtcNow, null);
        await observations.SetAsync(_db, "one", path, revision, allocation, default, config: _config);
        _config.Apply(new TorrentarrConfig(), revision + 1);
        await observations.ReconcileAsync(_db, _config, default);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => observations.SetAsync(_db, "one", path, revision, allocation, cancelled.Token, config: _config));
        await observations.SetAsync(_db, "one", path, revision, allocation, default, config: _config);
        await observations.ReconcileAsync(_db, _config, default);
        _db.Set<FreeSpaceObservationRecord>().AsNoTracking().Should().BeEmpty();
        var fence = (System.Collections.IDictionary)typeof(FreeSpaceObservations).GetField("_unpublished",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(observations)!;
        fence.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedTargetInventoryOrDiskCannotPublishVerifiedAllocation(bool clientUnavailable)
    {
        var client = Client("one", false);
        var inaccessible = !clientUnavailable;
        if (clientUnavailable)
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("fixture unavailable"));
        var observations = new FreeSpaceObservations();
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, observations,
            read: _ => inaccessible ? throw new IOException("fixture inaccessible disk") : new("diagnostic-disk", 1000, 100));
        await service.ProcessAsync(new HashSet<string> { "movies" });
        (await service.GetFreeSpaceStatsAsync()).Single().AllocationVerificationStartedAt.Should().BeNull();
        inaccessible = false;
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        await service.ProcessAsync(new HashSet<string> { "movies" });
        (await service.GetFreeSpaceStatsAsync()).Single().AllocationVerificationStartedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task UnconfiguredClientCannotPublishVerifiedAllocationUntilObserved()
    {
        var client = Client("one", false);
        _clients.Remove("one");
        _config.TorrentClients["one"].Host = "CHANGE_ME";
        var observations = new FreeSpaceObservations();
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, observations,
            read: _ => new("diagnostic-disk", 1000, 100));
        await service.ProcessAsync(new HashSet<string> { "movies" });
        (await service.GetFreeSpaceStatsAsync()).Single().AllocationVerificationStartedAt.Should().BeNull();
        _config.TorrentClients["one"].Host = "fixture";
        _clients["one"] = client.Object;
        await service.ProcessAsync(new HashSet<string> { "movies" });
        (await service.GetFreeSpaceStatsAsync()).Single().AllocationVerificationStartedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task FreeSpaceStatsDoNotReuseOldAllocationsAfterConfigurationChange()
    {
        Client("one", false);
        var observations = new FreeSpaceObservations();
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, observations);
        await service.ProcessAsync(new HashSet<string> { "movies" });
        (await service.GetFreeSpaceStatsAsync()).Single().RemainingAllocationBytes.Should().Be(99);
        var replacement = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentarrConfig>(Newtonsoft.Json.JsonConvert.SerializeObject(_config))!;
        replacement.TorrentClients["one"].FreeSpace[0].Limit = "10";
        _config.Apply(replacement, 1);
        var stats = (await service.GetFreeSpaceStatsAsync()).Single();
        stats.ThresholdBytes.Should().Be(10);
        stats.RemainingAllocationBytes.Should().BeNull();
        await service.ProcessAsync(new HashSet<string> { "movies" });
        (await service.GetFreeSpaceStatsAsync()).Single().RemainingAllocationBytes.Should().Be(90);
    }

    [Fact]
    public async Task CompletedDownloadSupersedesPendingStoragePauseWithoutSendingAnotherCommand()
    {
        var torrent = new TorrentInfo
        {
            Hash = "completed-pause",
            ClientInstanceId = "one",
            AddedOn = 1,
            State = "downloading",
            Category = "movies",
            AmountLeft = 1
        };
        var client = Client("one", false, torrent);
        SetLimit(long.MaxValue.ToString());
        (await Pause()).Should().BeTrue();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().NotBeNull();
        torrent.State = "stoppedUP"; torrent.Progress = 1; torrent.AmountLeft = 0;
        await Resume();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeFalse();
        client.Verify(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReceiptRetentionKeepsUncertainAndRecentCommands()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, stage, receiptAge) in new[]
        {
            ("old|state-command", "confirmed", 8),
            ("pending|state-command", "uncertain", 8),
            ("recent|state-command", "confirmed", 1),
            ("tag|tag-command:TORRENTARR-EXAMPLE", "confirmed", 8),
            ("unrelated|free-space-pause", "confirmed", 8)
        })
            MaintenancePersistence.Write(_db, key, new { Stage = stage, RecordedAt = now.AddDays(-receiptAge).UtcTicks });

        (await ArrActivityCollector.PruneCommandReceiptsAsync(_db, now)).Should().Be(2);
        _db.MaintenanceState.Select(row => row.Key).Should().BeEquivalentTo(
            "pending|state-command", "recent|state-command", "unrelated|free-space-pause");
    }

    [Fact]
    public async Task ExitedWorkerReceiptsRequireFreshEvidenceAndDoNotReleaseOtherWriters()
    {
        var exited = Guid.NewGuid().ToString("N");
        var other = Guid.NewGuid().ToString("N");
        const long exitObservedAt = 100;
        var resumed = new TorrentInfo { Hash = "resume", ClientInstanceId = "one", AddedOn = 1, State = "downloading" };
        var removal = new TorrentInfo { Hash = "remove", ClientInstanceId = "one", AddedOn = 1, State = "downloading" };
        var live = new TorrentInfo { Hash = "live", ClientInstanceId = "one", AddedOn = 1, State = "downloading" };
        var legacy = new TorrentInfo { Hash = "legacy", ClientInstanceId = "one", AddedOn = 1, State = "downloading" };
        void Add(TorrentInfo torrent, string kind, string? owner) =>
            MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "state-command"),
                new TorrentStateCommands.Receipt(Guid.NewGuid().ToString("N"), kind, 1, "dispatching", null,
                    exitObservedAt - 2, "movies", "/downloads", "/downloads/movie", owner));

        Add(resumed, TorrentStateCommands.RoutineResume, exited);
        Add(removal, TorrentStateCommands.Delete, exited);
        Add(live, TorrentStateCommands.RoutineResume, other);
        Add(legacy, TorrentStateCommands.RoutineResume, null);
        (await TorrentStateCommands.MarkExitedWorkerCommandsUncertainAsync(_db, exited, exitObservedAt, default))
            .Should().Be(2);

        TorrentStateCommands.Reconcile(_db, resumed, exitObservedAt - 1);
        TorrentStateCommands.PendingCommand(_db, resumed)?.Stage.Should().Be("uncertain");
        TorrentStateCommands.Reconcile(_db, resumed, exitObservedAt + 1);
        TorrentStateCommands.PendingCommand(_db, resumed).Should().BeNull();
        TorrentStateCommands.Reconcile(_db, removal, exitObservedAt + 1);
        TorrentStateCommands.PendingCommand(_db, removal)?.Stage.Should().Be("uncertain");
        TorrentStateCommands.TryDispatch(_db, removal, TorrentStateCommands.Delete).Should().BeNull();
        TorrentStateCommands.PendingCommand(_db, live)?.Stage.Should().Be("dispatching");
        TorrentStateCommands.PendingCommand(_db, legacy)?.Stage.Should().Be("dispatching");
    }

    [Fact]
    public async Task RoutineResumeDefersToStorageAndKeepsOwnershipUntilObserved()
    {
        var torrent = new TorrentInfo { Hash = "owned", ClientInstanceId = "one", AddedOn = 1, State = "pausedDL" };
        var client = Client("one", true, torrent);
        client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var routineKey = MaintenancePersistence.Key("one", torrent.Hash, "routine-pause");
        var storageKey = FreeSpacePauseGuard.Key(torrent);
        var ownership = new PauseAttribution { Owned = true, AddedOn = 1 };
        MaintenancePersistence.Write(_db, routineKey, ownership);
        MaintenancePersistence.Write(_db, storageKey, ownership);

        (await TorrentStateCommands.SetRunningAsync(_db, _config, _registry.Object, client.Object, torrent, true, DateTime.UtcNow.Ticks, default)).Should().BeFalse();
        client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        MaintenancePersistence.Write(_db, storageKey, new PauseAttribution());

        (await TorrentStateCommands.SetRunningAsync(_db, _config, _registry.Object, client.Object, torrent, true, DateTime.UtcNow.Ticks, default)).Should().BeTrue();
        MaintenancePersistence.Read<PauseAttribution>(_db, routineKey).Owned.Should().BeTrue();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().NotBeNull();

        torrent.State = "downloading";
        TorrentStateCommands.Reconcile(_db, torrent, DateTime.UtcNow.Ticks, nonStorageOnly: true);
        MaintenancePersistence.Read<PauseAttribution>(_db, routineKey).Owned.Should().BeFalse();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
    }

    [Theory]
    [InlineData("resume", "current", true)]
    [InlineData("pause", "current", true)]
    [InlineData("park", "current", true)]
    [InlineData("management", "current", true)]
    [InlineData("resume", "readded", false)]
    [InlineData("pause", "ignored", false)]
    [InlineData("park", "readded", false)]
    [InlineData("management", "endpoint", false)]
    [InlineData("resume", "ignored", false)]
    [InlineData("pause", "endpoint", false)]
    [InlineData("park", "ignored", false)]
    [InlineData("management", "readded", false)]
    public async Task DurableStateClaimCannotMutateDifferentOrIgnoredCurrentTorrent(string action, string observation, bool dispatched)
    {
        var torrent = new TorrentInfo
        {
            Hash = "guarded-state",
            ClientInstanceId = "one",
            AddedOn = 1,
            EndpointBinding = "bound-client",
            Category = "movies",
            State = action == "resume" ? "pausedDL" : "downloading",
            ContentPath = "/fixture/movie",
            Tags = ""
        };
        var client = Client("one", true, torrent);
        var current = Newtonsoft.Json.Linq.JObject.FromObject(torrent).ToObject<TorrentInfo>()!;
        current.ClientInstanceId = torrent.ClientInstanceId;
        current.EndpointBinding = torrent.EndpointBinding;
        if (observation == "readded") current.AddedOn++;
        if (observation == "ignored") current.Tags = TorrentTags.Ignored;
        if (observation == "endpoint") current.EndpointBinding = "changed";
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(current);
        client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "new", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var observedAt = DateTime.UtcNow.Ticks;
        var accepted = action is "resume" or "pause"
            ? await TorrentStateCommands.SetRunningAsync(_db, _config, _registry.Object, client.Object, torrent, action == "resume", observedAt, default, ownRoutinePause: true)
            : (await TorrentStateCommands.ChangePlacementAsync(_db, _config, _registry.Object, client.Object, torrent, action == "park" ? "new" : null, observedAt, default)).Success;

        accepted.Should().Be(dispatched);
        client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), dispatched && action == "resume" ? Times.Once() : Times.Never());
        client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), dispatched && action == "pause" ? Times.Once() : Times.Never());
        client.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), dispatched && action == "park" ? Times.Once() : Times.Never());
        client.Verify(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), dispatched && action == "management" ? Times.Once() : Times.Never());
        if (!dispatched)
        {
            TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
            MaintenancePersistence.Read<PauseAttribution>(_db, MaintenancePersistence.Key("one", torrent.Hash, "routine-pause")).Owned.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("current", true)]
    [InlineData("readded", false)]
    [InlineData("ignored", false)]
    [InlineData("endpoint", false)]
    [InlineData("newer-marker", false)]
    [InlineData("superseded-claim", false)]
    public async Task PostJournalRoutinePauseCannotAffectReplacementOrIgnoredTorrent(string change, bool accepted)
    {
        var torrent = new TorrentInfo
        {
            Hash = "routine-journal",
            ClientInstanceId = "one",
            AddedOn = 1,
            EndpointBinding = "endpoint",
            Category = "movies",
            State = "downloading",
            Tags = "",
            AmountLeft = 100
        };
        var client = Client("one", true, torrent);
        var key = MaintenancePersistence.Key("one", torrent.Hash, "routine-pause");
        var current = CopyTorrent(torrent);
        var wrote = false;
        var newerMarker = false;
        string? supersedingAction = null;
        _journalWrites.Observe = command =>
        {
            if (wrote || !command.Parameters.Cast<DbParameter>().Any(p => p.Value is string value && value == key)) return;
            wrote = true;
            if (change is "readded" or "newer-marker") current.AddedOn++;
            if (change == "endpoint") current.EndpointBinding = "replacement";
            if (change == "ignored") current.Tags = TorrentTags.Ignored;
        };
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (wrote && change == "newer-marker" && !newerMarker)
            {
                newerMarker = true;
                MaintenancePersistence.Write(_db, key, new PauseAttribution
                {
                    Owned = true,
                    AddedOn = current.AddedOn,
                    EndpointBinding = current.EndpointBinding
                });
            }
            if (wrote && change == "superseded-claim" && supersedingAction == null)
            {
                var row = _db.MaintenanceState.AsNoTracking().Single(r => r.Key.EndsWith("|state-command"));
                var receipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(row.Data)!;
                supersedingAction = Guid.NewGuid().ToString("N");
                MaintenancePersistence.Write(_db, row.Key, receipt with { ActionId = supersedingAction });
            }
            return current;
        });
        client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var result = await TorrentStateCommands.SetRunningAsync(_db, _config, _registry.Object, client.Object, torrent, false,
            DateTime.UtcNow.Ticks, default, ownRoutinePause: true);
        wrote.Should().BeTrue();
        result.Should().Be(accepted);
        client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), accepted ? Times.Once() : Times.Never());
        var marker = MaintenancePersistence.Read<PauseAttribution>(_db, key);
        marker.Owned.Should().Be(accepted || change is "newer-marker" or "superseded-claim");
        if (change == "newer-marker") marker.AddedOn.Should().Be(current.AddedOn);
        if (change == "superseded-claim")
        {
            supersedingAction.Should().NotBeNull();
            TorrentStateCommands.PendingCommand(_db, torrent)!.ActionId.Should().Be(supersedingAction);
        }
        else if (!accepted) TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
    }

    [Theory]
    [InlineData(false, "refused")]
    [InlineData(true, "refused")]
    [InlineData(false, "timeout")]
    [InlineData(true, "timeout")]
    [InlineData(false, "unknown")]
    [InlineData(true, "unknown")]
    public async Task RoutineActionFailureRetainsExactReceiptAndRequiresFreshEvidence(bool run, string failureKind)
    {
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "one",
            Hash = "routine-failure",
            AddedOn = 1,
            EndpointBinding = "endpoint",
            Category = "movies",
            State = run ? "pausedDL" : "downloading",
            Tags = "",
            AmountLeft = 100
        };
        var client = Client("one", true, torrent);
        var accepted = false;
        var uncertain = failureKind != "refused";
        Task<bool> Send()
        {
            if (!accepted && failureKind != "unknown")
                FailureObservation.Record(FailureDiagnostics.Create("torrent client", "running state",
                    uncertain ? "timeout" : "http-rejected", uncertain ? null : 403));
            return Task.FromResult(accepted);
        }
        client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).Returns(Send);
        client.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).Returns(Send);
        Task<bool> Request() => TorrentStateCommands.SetRunningAsync(_db, _config, _registry.Object, client.Object, torrent, run,
            DateTime.UtcNow.Ticks, default, ownRoutinePause: true, throwOnFailure: true);
        await FluentActions.Awaiting(Request).Should().ThrowAsync<Exception>();
        var row = _db.MaintenanceState.AsNoTracking().Single(r => r.Key.EndsWith("|state-command"));
        var receipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(row.Data)!;
        receipt.Stage.Should().Be(uncertain ? "uncertain" : "rejected");
        if (uncertain)
        {
            (await Request()).Should().BeFalse("the unknown dispatch is not blindly repeated");
            FluentActions.Invoking(() => TorrentStateCommands.RequireKnownRoutineOutcome(_db, torrent)).Should().Throw<TorrentProcessingDeferredException>();
            torrent.State = run ? "downloading" : "pausedDL";
            TorrentStateCommands.Reconcile(_db, torrent, DateTime.UtcNow.Ticks);
            FluentActions.Invoking(() => TorrentStateCommands.RequireKnownRoutineOutcome(_db, torrent)).Should().NotThrow();
        }
        else
        {
            accepted = true;
            (await Request()).Should().BeTrue();
        }
        client.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(run ? uncertain ? 1 : 2 : 0));
        client.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(!run ? uncertain ? 1 : 2 : 0));
    }

    [Fact]
    public async Task DefinitivelyRejectedRoutinePausePreservesPreviouslyUnconfirmedOwnership()
    {
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "one",
            Hash = "prior-routine",
            AddedOn = 1,
            EndpointBinding = "endpoint",
            Category = "movies",
            State = "downloading",
            Tags = "",
            AmountLeft = 100
        };
        var client = Client("one", true, torrent);
        var key = MaintenancePersistence.Key("one", torrent.Hash, "routine-pause");
        var previous = new PauseAttribution
        {
            Owned = true,
            AddedOn = torrent.AddedOn,
            EndpointBinding = torrent.EndpointBinding,
            ResumedAt = 123
        };
        MaintenancePersistence.Write(_db, key, previous);
        client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            FailureObservation.Record(FailureDiagnostics.Create("torrent client", "pause", "http-rejected", 403));
            return false;
        });
        (await TorrentStateCommands.SetRunningAsync(_db, _config, _registry.Object, client.Object, torrent, false,
            DateTime.UtcNow.Ticks, default, ownRoutinePause: true)).Should().BeFalse();
        MaintenancePersistence.Read<PauseAttribution>(_db, key).Should().BeEquivalentTo(previous);
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
    }

    [Theory]
    [InlineData("pause", "current", true)]
    [InlineData("pause", "readded", false)]
    [InlineData("pause", "ignored", false)]
    [InlineData("pause", "remaining-fits", false)]
    [InlineData("pause", "unknown", false)]
    [InlineData("pause", "missing-tags", false)]
    [InlineData("resume", "current", true)]
    [InlineData("resume", "readded", false)]
    [InlineData("resume", "ignored", false)]
    [InlineData("resume", "remaining", false)]
    [InlineData("resume", "running", false)]
    [InlineData("resume", "unknown", false)]
    [InlineData("resume", "missing-tags", false)]
    [InlineData("marker", "readded", false)]
    [InlineData("marker", "ignored", false)]
    [InlineData("marker", "missing-tags", false)]
    public async Task PostJournalStorageMutationRechecksActualCurrentTarget(string action, string change, bool dispatched)
    {
        var resume = action == "resume";
        var torrent = new TorrentInfo
        {
            Hash = "storage-journal",
            ClientInstanceId = "named",
            AddedOn = 1,
            EndpointBinding = "endpoint",
            Category = "movies",
            State = resume ? "pausedDL" : "downloading",
            AmountLeft = resume ? 20 : 1000,
            Tags = resume ? TorrentTags.FreeSpacePaused : ""
        };
        var client = Client("named", true, torrent);
        var current = torrent;
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        var key = MaintenancePersistence.Key("named", torrent.Hash, "free-space-pause");
        if (resume)
            MaintenancePersistence.Write(_db, key, new PauseAttribution
            {
                Owned = true,
                AddedOn = torrent.AddedOn,
                EndpointBinding = torrent.EndpointBinding,
                PauseObserved = true
            });
        var wrote = false;
        _journalWrites.Observe = command =>
        {
            if (wrote || !WritesReceipt(command, resume ? TorrentStateCommands.Resume : TorrentStateCommands.Pause,
                action == "marker" ? "preparing-pause" : "dispatching", action == "marker" ? "tag" : null)) return;
            wrote = true;
            if (change == "current") return;
            current = CopyTorrent(torrent);
            if (change == "readded") { current.AddedOn++; current.Tags = "replacement-marker"; }
            if (change == "ignored") current.Tags = string.Join(",", TorrentTags.Split(current.Tags).Append(TorrentTags.Ignored));
            if (change == "remaining-fits") current.AmountLeft = 20;
            if (change == "remaining") current.AmountLeft = 40;
            if (change == "running") current.State = "downloading";
            if (change is "unknown" or "missing-tags")
            {
                current = new TorrentInfo
                {
                    Hash = torrent.Hash,
                    ClientInstanceId = "named",
                    AddedOn = torrent.AddedOn,
                    EndpointBinding = torrent.EndpointBinding,
                    Category = torrent.Category,
                    SavePath = torrent.SavePath,
                    ContentPath = torrent.ContentPath,
                    State = torrent.State
                };
                if (change == "unknown") current.Tags = torrent.Tags;
                else current.AmountLeft = torrent.ObservedAmountLeft!.Value;
            }
        };
        var observations = new FreeSpaceObservations();
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, observations);
        var result = await service.ProcessAsync(new HashSet<string> { "movies" });
        wrote.Should().BeTrue();
        (resume ? result.Resumed : result.Paused).Should().Be(dispatched ? 1 : 0);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), resume && dispatched ? Times.Once() : Times.Never());
        client.Verify(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), !resume && dispatched ? Times.Once() : Times.Never());
        if (action == "marker") client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        if (change == "readded")
        {
            current.Tags.Should().Be("replacement-marker");
            client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        if (resume && !dispatched)
            MaintenancePersistence.Read<PauseAttribution>(_db, key).Owned.Should().BeTrue("the old pause reason is not cleared by an unsent resume");
        if (!dispatched)
        {
            var receipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(
                _db.MaintenanceState.AsNoTracking().Single(row => row.Key.EndsWith("|state-command")).Data)!;
            receipt.Stage.Should().NotBe("dispatching").And.NotBe("uncertain");
        }
        var stats = (await service.GetFreeSpaceStatsAsync()).Single();
        if (change == "remaining-fits" || change == "running")
        {
            stats.CommittedBytes.Should().Be(20);
            stats.BlockedReason.Should().BeNull();
        }
        if (resume && change == "remaining") stats.CommittedBytes.Should().Be(0);
        if (!resume && change == "unknown") stats.CommittedBytes.Should().BeNull();
        if (resume && change == "unknown") stats.CommittedBytes.Should().Be(0);
    }

    [Theory]
    [InlineData("gone", null)]
    [InlineData("readded", null)]
    [InlineData("unavailable", null)]
    [InlineData("missing-metadata", 20L)]
    [InlineData("unknown-bytes", null)]
    [InlineData("ignored", 20L)]
    [InlineData("stopped", 0L)]
    public async Task PreJournalPauseDeferralUsesFreshCommitment(string change, long? committed)
    {
        var torrent = new TorrentInfo
        {
            Hash = "pre-journal",
            ClientInstanceId = "named",
            AddedOn = 1,
            EndpointBinding = "endpoint",
            Category = "movies",
            State = "downloading",
            AmountLeft = 1000,
            Tags = ""
        };
        var client = Client("named", true, torrent);
        TorrentInfo? current = CopyTorrent(torrent);
        current.AmountLeft = 20;
        if (change == "gone") current = null;
        if (change == "readded") current!.AddedOn++;
        if (change == "ignored") current!.Tags = TorrentTags.Ignored;
        if (change == "stopped") current!.State = "stoppedDL";
        if (change is "missing-metadata" or "unknown-bytes")
        {
            current = new TorrentInfo
            {
                Hash = torrent.Hash,
                ClientInstanceId = torrent.ClientInstanceId,
                AddedOn = torrent.AddedOn,
                EndpointBinding = torrent.EndpointBinding,
                Category = torrent.Category,
                SavePath = torrent.SavePath,
                ContentPath = torrent.ContentPath,
                State = torrent.State
            };
            if (change == "missing-metadata") current.AmountLeft = 20;
        }
        var read = client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()));
        if (change == "unavailable") read.ThrowsAsync(new IOException("fixture read unavailable"));
        else read.ReturnsAsync(() => current);
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Paused.Should().Be(0);
        client.Verify(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Never());
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        (await service.GetFreeSpaceStatsAsync()).Single().CommittedBytes.Should().Be(committed);
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("readded")]
    [InlineData("unavailable")]
    public async Task PreJournalResumeDeferralDoesNotClaimUnobservedCommitment(string change)
    {
        var torrent = new TorrentInfo
        {
            Hash = "pre-resume",
            ClientInstanceId = "named",
            AddedOn = 1,
            EndpointBinding = "endpoint",
            Category = "movies",
            State = "stoppedDL",
            AmountLeft = 20,
            Tags = ""
        };
        var client = Client("named", true, torrent);
        TorrentInfo? current = CopyTorrent(torrent);
        if (change == "gone") current = null;
        if (change == "readded") current!.AddedOn++;
        var read = client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()));
        if (change == "unavailable") read.ThrowsAsync(new IOException("fixture read unavailable"));
        else read.ReturnsAsync(() => current);
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(0);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Never());
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        (await service.GetFreeSpaceStatsAsync()).Single().CommittedBytes.Should().BeNull();
    }

    [Fact]
    public async Task RecheckAndOrdinaryStateChangesDeferOnlyIncompatibleDispatch()
    {
        var torrent = new TorrentInfo { Hash = "checking", ClientInstanceId = "one", AddedOn = 1, State = "pausedDL", Category = "movies" };
        var client = Client("one", true, torrent);
        _config.TorrentClients["one"].Maintenance.Enabled = true;
        _config.TorrentClients["one"].Maintenance.Repair.Enabled = true;
        client.Setup(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var previouslySent = TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.RoutinePause);
        Assert.NotNull(previouslySent);

        var first = await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, client.Object, torrent, "RepairPaused", new(), default);
        first.Deferred.Should().BeTrue();
        client.Verify(c => c.RecheckTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);

        TorrentStateCommands.RecordOutcome(_db, previouslySent, "confirmed");
        (await MaintenanceRecovery.RequestWithResultAsync(_db, _config, _registry.Object, client.Object, torrent, "RepairPaused", new(), default))
            .Success.Should().BeTrue();
        TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Park).Should().BeNull();
        TorrentStateCommands.TryDispatch(_db,
            new TorrentInfo { ClientInstanceId = "one", Hash = "unrelated", AddedOn = 1 }, TorrentStateCommands.Park)
            .Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlacementBlocksAnIncompatibleCommandUntilFreshTargetIsObserved(bool category)
    {
        var torrent = new TorrentInfo { Hash = "moving", ClientInstanceId = "one", AddedOn = 1, State = "downloading" };
        var client = Client("one", true, torrent);
        client.Setup(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "new", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.SetAutomaticManagementAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var target = category ? "new" : null;

        var result = await TorrentStateCommands.ChangePlacementAsync(_db, _config, _registry.Object, client.Object, torrent, target, DateTime.UtcNow.Ticks, default);
        result.Success.Should().BeTrue();
        TorrentStateCommands.PendingCommand(_db, torrent)?.Stage.Should().Be("awaiting-observation");
        TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Delete).Should().BeNull();
        if (category) torrent.Category = target!;
        else torrent.AutoManaged = true;
        torrent.State = "moving";
        TorrentStateCommands.Reconcile(_db, torrent, DateTime.UtcNow.Ticks, nonStorageOnly: true);
        TorrentStateCommands.PendingCommand(_db, torrent).Should().NotBeNull();
        torrent.State = "downloading";
        TorrentStateCommands.Reconcile(_db, torrent, DateTime.UtcNow.Ticks, nonStorageOnly: true);
        TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Delete).Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RoutineOwnedPause_AlsoUsesCoordinatedStorageAllocation(bool lowSpace)
    {
        var torrent = new TorrentInfo
        {
            Hash = "owned",
            AddedOn = 1,
            State = "pausedDL",
            Category = "movies",
            AmountLeft = lowSpace ? long.MaxValue : 1
        };
        var client = Client("one", true, torrent);
        MaintenancePersistence.Write(_db, MaintenancePersistence.Key("one", torrent.Hash, "routine-pause"),
            new PauseAttribution { Owned = true, AddedOn = 1 });
        (await Service().ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(lowSpace ? 0 : 1);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), lowSpace ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task FreeSpaceResumesOnlyExactOwnedClientCategory()
    {
        TorrentInfo Target(string hash, string category) => new()
        {
            Hash = hash,
            Category = category,
            AddedOn = 1,
            State = "pausedDL",
            AmountLeft = 1,
            Tags = ""
        };
        var owned = Target("owned", "Movies"); var wrongCase = Target("wrong-case", "movies");
        var otherClient = Target("foreign", "Movies");
        var one = Client("one", true, owned, wrongCase); var two = Client("two", true, otherClient);
        _config.TorrentClients["one"].ManagedCategories = ["Movies"];
        _config.TorrentClients["two"].ManagedCategories = ["other"];
        var result = await Service().ProcessAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Movies" });
        result.Resumed.Should().Be(1);
        one.Verify(c => c.ResumeTorrentAsync(owned.Hash, It.IsAny<CancellationToken>()), Times.Once());
        one.Verify(c => c.ResumeTorrentAsync(wrongCase.Hash, It.IsAny<CancellationToken>()), Times.Never());
        two.Verify(c => c.ResumeTorrentAsync(otherClient.Hash, It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData("native-risk", false)]
    [InlineData("cooldown", false)]
    [InlineData("unchanged", true)]
    public async Task StorageResumeRechecksTrackerProtectionAfterClaim(string scenario, bool allowed)
    {
        var torrent = new TorrentInfo { Hash = "protected", AddedOn = 1, State = "pausedDL", Category = "movies", Tags = "", AmountLeft = 1, IsPrivate = true };
        var client = Client("one", true, torrent);
        var postClaim = false;
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            postClaim = TorrentStateCommands.PendingCommand(_db, torrent) != null;
            return [new TorrentTracker { Url = "https://tracker.example/announce", Status = 2,
                MinAnnounce = postClaim && scenario == "cooldown" ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() : null }];
        });
        var seeding = new Mock<Torrentarr.Core.Services.ISeedingService>();
        seeding.Setup(s => s.GetProtectionDecisions(It.IsAny<TorrentInfo>(), It.IsAny<IReadOnlyList<TorrentTracker>>(), false))
            .Returns(() => [new() { State = "protected", NativeStopLimitRisk = postClaim && scenario == "native-risk" }]);
        var service = new FreeSpaceService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, seeding: seeding.Object);
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(allowed ? 1 : 0);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), allowed ? Times.Once() : Times.Never());
        postClaim.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, "", false, true)]
    [InlineData(false, "", false, false)]
    [InlineData(true, TorrentTags.Ignored, false, false)]
    [InlineData(true, "qBitrr-free_space_paused,qBitrr-ignored", false, false)]
    [InlineData(true, "", true, false)]
    public async Task ManualPause_UsesEnabledFreeSpaceMonitorUnlessIgnoredOrUnsafe(
        bool enabled, string tags, bool nativeStopLimit, bool resumes)
    {
        var torrent = new TorrentInfo
        {
            Hash = "protected",
            AddedOn = 1,
            State = "pausedDL",
            Category = "movies",
            Tags = tags,
            AmountLeft = 1,
            IsPrivate = true
        };
        var client = Client("one", true, torrent);
        _config.TorrentClients["one"].FreeSpace[0].Enabled = enabled;
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var seeding = new Mock<Torrentarr.Core.Services.ISeedingService>();
        seeding.Setup(s => s.GetProtectionDecisions(torrent, It.IsAny<IReadOnlyList<TorrentTracker>>(), false))
            .Returns([new() { State = "protected", NativeStopLimitRisk = nativeStopLimit }]);
        var service = new FreeSpaceService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, seeding: seeding.Object);
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(resumes ? 1 : 0);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Exactly(resumes ? 1 : 0));
    }

    [Theory]
    [InlineData("protected")]
    [InlineData("running")]
    [InlineData("ignored")]
    public async Task ManualPauseUsesFreshStateForSharedCapacity(string freshState)
    {
        var alreadyRunning = freshState == "running";
        var withheld = new TorrentInfo
        {
            Hash = "withheld",
            State = "pausedDL",
            Category = "movies",
            AmountLeft = 60,
            AddedOn = 1,
            IsPrivate = true
        };
        var eligible = new TorrentInfo
        {
            Hash = "eligible",
            State = "pausedDL",
            Category = "movies",
            AmountLeft = 60,
            AddedOn = 2
        };
        var first = Client("one", true, withheld);
        var second = Client("two", true, eligible);
        if (freshState != "protected")
            first.Setup(c => c.GetTorrentAsync(withheld.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentInfo
            {
                Hash = withheld.Hash,
                AddedOn = withheld.AddedOn,
                Category = withheld.Category,
                SavePath = withheld.SavePath,
                ContentPath = withheld.ContentPath,
                State = alreadyRunning ? "downloading" : "pausedDL",
                AmountLeft = alreadyRunning ? 75 : 60,
                Tags = freshState == "ignored" ? TorrentTags.Ignored : ""
            });
        first.Setup(c => c.GetTorrentTrackersAsync(withheld.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        second.Setup(c => c.GetTorrentTrackersAsync(eligible.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var seeding = new Mock<Torrentarr.Core.Services.ISeedingService>();
        seeding.Setup(s => s.GetProtectionDecisions(withheld, It.IsAny<IReadOnlyList<TorrentTracker>>(), false))
            .Returns([new() { State = "protected", NativeStopLimitRisk = true }]);
        SetLimit("10");
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new(), seeding.Object);

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(alreadyRunning ? 0 : 1);
        first.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        second.Verify(c => c.ResumeTorrentAsync(eligible.Hash, It.IsAny<CancellationToken>()), Times.Exactly(alreadyRunning ? 0 : 1));
        (await service.GetFreeSpaceStatsAsync()).Should().OnlyContain(stats =>
            stats.CommittedBytes == (alreadyRunning ? 75 : 60) && stats.RemainingAllocationBytes == (alreadyRunning ? 15 : 30)
            && (stats.BlockedReason == null) == !alreadyRunning);
    }

    [Fact]
    public async Task IgnoreTagAddedAfterInventoryPreventsManualResume()
    {
        var paused = new TorrentInfo { Hash = "manual", State = "pausedDL", Category = "movies", AmountLeft = 1, AddedOn = 1 };
        var client = Client("one", true, paused);
        client.Setup(c => c.GetTorrentAsync(paused.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(new TorrentInfo
        {
            Hash = paused.Hash,
            State = paused.State,
            Category = paused.Category,
            AmountLeft = paused.AmountLeft,
            AddedOn = paused.AddedOn,
            SavePath = paused.SavePath,
            Tags = TorrentTags.Ignored
        });
        (await Resume()).Should().BeFalse();
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoragePressureLeavesIgnoredRunningTorrentAndItsMarkerUntouched(bool supportsTags)
    {
        var torrent = new TorrentInfo
        {
            Hash = "ignored",
            AddedOn = 1,
            State = "downloading",
            Category = "movies",
            AmountLeft = long.MaxValue,
            Tags = "QbitRR-IGNORED, qBitrr-free_space_paused"
        };
        var client = Client("one", supportsTags, torrent);
        _config.Settings.Tagless = !supportsTags;
        (await Service().ProcessAsync(new HashSet<string> { "movies" })).Paused.Should().Be(0);
        client.Verify(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private readonly TorrentarrConfig _config = new();
    private readonly Mock<ITorrentClientRegistry> _registry = new();
    private readonly Dictionary<string, ITorrentClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly TorrentarrDbContext _db;
    private readonly JournalWriteObserver _journalWrites = new();

    private sealed class JournalWriteObserver : DbCommandInterceptor
    {
        public Action<DbCommand>? Observe { get; set; }
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Observe?.Invoke(command);
            return result;
        }
    }

    private static bool WritesReceipt(DbCommand command, string kind, string stage, string? marker = null) =>
        command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is string value
            && value.Contains("\"Kind\":\"" + kind + "\"", StringComparison.Ordinal)
            && value.Contains("\"Stage\":\"" + stage + "\"", StringComparison.Ordinal)
            && (marker == null || value.Contains("\"RollbackMarker\":\"" + marker + "\"", StringComparison.Ordinal)));

    private static TorrentInfo CopyTorrent(TorrentInfo torrent)
    {
        var copy = Newtonsoft.Json.Linq.JObject.FromObject(torrent).ToObject<TorrentInfo>()!;
        copy.ClientInstanceId = torrent.ClientInstanceId;
        copy.EndpointBinding = torrent.EndpointBinding;
        return copy;
    }

    public FreeSpaceReviewTests()
    {
        _registry.Setup(r => r.GetAllClients()).Returns(_clients);
        _registry.Setup(r => r.GetClient(It.IsAny<string>())).Returns((string id) => _clients.GetValueOrDefault(id));
        _db = new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").AddInterceptors(_journalWrites).Options);
        _db.Database.OpenConnection(); _db.Database.EnsureCreated();
    }

    private Mock<ITorrentClient> Client(string id, bool tags, params TorrentInfo[] torrents)
    {
        _config.TorrentClients[id] = new() { Host = "fixture", ManagedCategories = ["movies"], DownloadPath = Path.GetTempPath(), FreeSpace = [new() { Path = Path.GetTempPath(), Enabled = true, Limit = "1" }] };
        foreach (var torrent in torrents)
        {
            torrent.SavePath = Path.GetTempPath();
            if (!torrent.HasObservedCategory) torrent.Category = "";
            if (tags && !torrent.HasObservedTags) torrent.Tags = "";
        }
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent with { Tags = tags });
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(torrents.ToList());
        client.Setup(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => torrents.FirstOrDefault(t => t.Hash == hash));
        client.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.PauseTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _clients[id] = client.Object;
        return client;
    }
    private FreeSpaceService Service() => new(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db);

    [Theory]
    [InlineData("dispatching", false)]
    [InlineData("uncertain", true)]
    [InlineData("awaiting-observation", true)]
    public void RetryWaitsForLocalDispatchToFinish(string stage, bool canRetry)
    {
        var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = "retry", AddedOn = 1, State = "downloading" };
        var first = TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Pause)!;
        MaintenancePersistence.Write(_db, first.Key, first.Receipt with
        {
            Stage = stage,
            RecordedAt = DateTime.UtcNow.AddMinutes(-2).Ticks
        });

        var retry = TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Pause,
            observationStartedAt: DateTime.UtcNow.Ticks);
        (retry != null).Should().Be(canRetry);
    }

    [Fact]
    public void SameIncarnationNeedsAnObservationAfterTransportEnded()
    {
        var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = "early", AddedOn = 1, State = "downloading" };
        var first = TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Pause)!;
        var started = first.Receipt with { RecordedAt = DateTime.UtcNow.AddSeconds(-10).Ticks };
        MaintenancePersistence.Write(_db, first.Key, started);

        torrent.State = "stoppedDL";
        var early = started.RecordedAt + TimeSpan.TicksPerSecond;
        TorrentStateCommands.Reconcile(_db, torrent, early);
        TorrentStateCommands.PendingCommand(_db, torrent)?.Stage.Should().Be("dispatching");

        TorrentStateCommands.RecordOutcome(_db, first with { Receipt = started }, "awaiting-observation");
        TorrentStateCommands.Reconcile(_db, torrent, early);
        TorrentStateCommands.PendingCommand(_db, torrent).Should().NotBeNull();
        TorrentStateCommands.Reconcile(_db, torrent, DateTime.UtcNow.Ticks);
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedCommandCanSettleWhenOriginalIncarnationDisappears(bool absent)
    {
        var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = "old", AddedOn = 1 };
        var first = TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Delete)!;
        var observedAt = first.Receipt.RecordedAt + 1;
        if (absent)
        {
            var inventory = new FreeSpaceInventory();
            inventory.ObservedClients["one"] = observedAt;
            TorrentStateCommands.ReconcileAbsent(_db, inventory);
        }
        else
        {
            var replacement = new TorrentInfo { ClientInstanceId = "one", Hash = "old", AddedOn = 2 };
            TorrentStateCommands.Reconcile(_db, replacement, observedAt);
        }
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
    }

    [Fact]
    public void StaleIncarnationCannotReplaceOrSettleNewerDispatch()
    {
        var current = new TorrentInfo { ClientInstanceId = "one", Hash = "shared", AddedOn = 2 };
        var stale = new TorrentInfo { ClientInstanceId = "one", Hash = "shared", AddedOn = 1 };
        var command = TorrentStateCommands.TryDispatch(_db, current, TorrentStateCommands.Delete)!;
        var observedAt = command.Receipt.RecordedAt + 1;

        TorrentStateCommands.Reconcile(_db, stale, observedAt);
        TorrentStateCommands.PendingCommand(_db, current).Should().NotBeNull();
        TorrentStateCommands.TryDispatch(_db, stale, TorrentStateCommands.Delete,
            observationStartedAt: observedAt).Should().BeNull();
    }

    [Fact]
    public async Task ReloadRejectedBeforeDispatchReleasesRoutinePauseClaim()
    {
        var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = "shared", AddedOn = 1 };
        var client = Client("one", true, torrent);
        client.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Torrentarr.Infrastructure.Http.MutationNotDispatchedException("Configuration changed."));

        await Assert.ThrowsAsync<Torrentarr.Infrastructure.Http.MutationNotDispatchedException>(() =>
            TorrentStateCommands.SetRunningAsync(_db, _config, _registry.Object, client.Object, torrent, false, DateTime.UtcNow.Ticks,
                CancellationToken.None, ownRoutinePause: true));

        Assert.Null(TorrentStateCommands.PendingCommand(_db, torrent));
        Assert.False(MaintenancePersistence.Read<PauseAttribution>(
            _db, MaintenancePersistence.Key("one", "shared", "routine-pause")).Owned);
        Assert.NotNull(TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Delete));
    }

    [Fact]
    public async Task RetiredWrapperBeforeRoutineDispatchReleasesKnownUnsentPauseClaim()
    {
        var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = "shared", AddedOn = 1, State = "downloading" };
        var transport = Client("one", true, torrent);
        using var registered = new RegisteredTorrentClient(transport.Object);
        _clients["one"] = registered;
        transport.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            registered.Dispose();
            return torrent;
        });

        await Assert.ThrowsAsync<Torrentarr.Infrastructure.Http.RetiredTorrentClientException>(() =>
            TorrentStateCommands.SetRunningAsync(_db, _config, _registry.Object, registered, torrent, false,
                DateTime.UtcNow.Ticks, default, ownRoutinePause: true));
        Assert.Null(TorrentStateCommands.PendingCommand(_db, torrent));
        Assert.False(MaintenancePersistence.Read<PauseAttribution>(_db,
            MaintenancePersistence.Key("one", "shared", "routine-pause")).Owned);
        transport.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task LostDispatchAcrossReloadStaysPendingUntilAReplacementIsObserved()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(directory.FullName, "torrentarr.db")};Pooling=False").Options;
            var media = Path.Combine(directory.FullName, "owned.txt");
            await File.WriteAllTextAsync(media, "fixture");
            var original = new TorrentInfo { ClientInstanceId = "one", Hash = "shared", AddedOn = 1, State = "downloading", ContentPath = media };
            var replacement = new TorrentInfo { ClientInstanceId = "one", Hash = "shared", AddedOn = 2, State = "stoppedDL", ContentPath = media };
            var oldTransport = new Mock<ITorrentClient>();
            var newTransport = new Mock<ITorrentClient>();
            var oldRevision = true;
            using var retired = new RegisteredTorrentClient(oldTransport.Object, isCurrent: () => oldRevision);
            using var current = new RegisteredTorrentClient(newTransport.Object);
            _config.TorrentClients["one"] = new() { Host = "fixture" };
            _clients["one"] = retired;
            oldTransport.Setup(c => c.GetTorrentAsync(original.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(original);
            newTransport.Setup(c => c.GetTorrentAsync(replacement.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(replacement);
            var heldResponse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            oldTransport.Setup(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .Returns(heldResponse.Task);
            newTransport.Setup(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            using (var host = new TorrentarrDbContext(options))
            using (var worker = new TorrentarrDbContext(options))
            {
                host.Database.EnsureCreated();
                var dispatch = TorrentStateCommands.SetRunningAsync(host, _config, _registry.Object, retired, original, false, 0, default);
                var admitted = TorrentStateCommands.PendingCommand(worker, original)!;
                Assert.Equal("dispatching", admitted.Stage);
                oldRevision = false;
                _clients["one"] = current;
                retired.Dispose();
                try
                {
                    Assert.False(await TorrentStateCommands.SetRunningAsync(worker, _config, _registry.Object, current, original, true, admitted.RecordedAt + 1, default));
                    await Assert.ThrowsAsync<Torrentarr.Infrastructure.Http.RetiredTorrentClientException>(() =>
                        retired.PauseTorrentsAsync(["different"]));
                }
                finally
                {
                    heldResponse.SetException(new HttpRequestException("Fixture lost the admitted response."));
                    await Assert.ThrowsAsync<HttpRequestException>(() => dispatch);
                }
            }

            using var reopened = new TorrentarrDbContext(options);
            var uncertain = TorrentStateCommands.PendingCommand(reopened, original)!;
            Assert.Equal("uncertain", uncertain.Stage);
            Assert.False(await TorrentStateCommands.SetRunningAsync(reopened, _config, _registry.Object, current, original, true, uncertain.RecordedAt + 1, default));
            newTransport.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
            TorrentStateCommands.Reconcile(reopened, replacement, uncertain.RecordedAt);
            Assert.NotNull(TorrentStateCommands.PendingCommand(reopened, original));
            TorrentStateCommands.Reconcile(reopened, replacement, uncertain.RecordedAt + 1);
            Assert.Null(TorrentStateCommands.PendingCommand(reopened, original));
            Assert.True(await TorrentStateCommands.SetRunningAsync(reopened, _config, _registry.Object, current, replacement, true, uncertain.RecordedAt + 1, default));
            Assert.Null(TorrentStateCommands.TryDispatch(reopened, original, TorrentStateCommands.Delete));
            oldTransport.Verify(c => c.PauseTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
            newTransport.Verify(c => c.ResumeTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.Equal("fixture", await File.ReadAllTextAsync(media));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void ConflictingDispatchIsRecordedWithoutProcessOwnedTorrentLocks()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(directory.FullName, "torrentarr.db")};Pooling=False").Options;
            using var host = new TorrentarrDbContext(options);
            using var worker = new TorrentarrDbContext(options);
            host.Database.EnsureCreated();
            var torrent = new TorrentInfo { ClientInstanceId = "qBit", Hash = "abc", AddedOn = 1, State = "downloading" };
            var workerTorrent = new TorrentInfo { ClientInstanceId = "QBIT", Hash = "ABC", AddedOn = 1 };
            var pause = TorrentStateCommands.TryDispatch(host, torrent, TorrentStateCommands.Pause);
            Assert.NotNull(pause);
            Assert.Null(TorrentStateCommands.TryDispatch(worker, workerTorrent, TorrentStateCommands.Remove));
            Assert.NotNull(TorrentStateCommands.TryDispatch(worker,
                new TorrentInfo { ClientInstanceId = "QBIT", Hash = "unrelated", AddedOn = 1 }, TorrentStateCommands.Remove));
            TorrentStateCommands.RecordOutcome(host, pause!, "awaiting-observation");
            torrent.State = "stoppedDL";
            TorrentStateCommands.Reconcile(worker, torrent, DateTime.UtcNow.Ticks);
            Assert.Null(TorrentStateCommands.PendingCommand(host, torrent));
            Assert.Empty(directory.GetFiles("*.lock"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("downloading", 20, 1)]
    [InlineData("stoppedDL", 20, 1)]
    [InlineData("downloading", 100, 0)]
    public async Task PendingCommand_OnlyWithholdsOtherResumesWhenCapacityCannotBeReserved(
        string state, long bytes, int expectedResumes)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(directory.FullName, "torrentarr.db")};Pooling=False").Options;
            using var db = new TorrentarrDbContext(options);
            using var worker = new TorrentarrDbContext(options);
            db.Database.EnsureCreated();
            var busy = new TorrentInfo
            {
                Hash = "busy",
                ClientInstanceId = "one",
                AddedOn = 1,
                Category = "movies",
                State = state,
                AmountLeft = bytes
            };
            var candidate = new TorrentInfo
            {
                Hash = "candidate",
                ClientInstanceId = "one",
                AddedOn = 2,
                Category = "movies",
                State = "stoppedDL",
                AmountLeft = 10,
                Tags = TorrentTags.FreeSpacePaused
            };
            var client = Client("one", true, busy, candidate);
            SetLimit("10");
            var service = new SharedDiskService(_config, _registry.Object, db, "other");
            Assert.NotNull(TorrentStateCommands.TryDispatch(worker, busy, TorrentStateCommands.Remove));
            var result = await service.ProcessAsync(new HashSet<string> { "movies" });
            result.Resumed.Should().Be(expectedResumes);
            client.Verify(c => c.ResumeTorrentAsync("candidate", It.IsAny<CancellationToken>()), Times.Exactly(expectedResumes));
            client.Verify(c => c.ResumeTorrentAsync("busy", It.IsAny<CancellationToken>()), Times.Never);
            client.Verify(c => c.PauseTorrentAsync("busy", It.IsAny<CancellationToken>()), Times.Never);
            Assert.Empty(directory.GetFiles("*.lock"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SharedDiskReopenedWorkerDoesNotReuseLostReplyOrPauseOwnershipForReplacement()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(directory.FullName, "torrentarr.db")};Pooling=False").Options;
            var busy = new TorrentInfo { Hash = "shared", ClientInstanceId = "one", AddedOn = 1, Category = "movies", State = "downloading", AmountLeft = 100 };
            var candidate = new TorrentInfo { Hash = "candidate", ClientInstanceId = "two", AddedOn = 1, Category = "movies", State = "stoppedDL", AmountLeft = 10, Tags = TorrentTags.FreeSpacePaused };
            var first = Client("one", true, busy);
            var second = Client("two", true, candidate);
            SetLimit("10");
            using (var worker = new TorrentarrDbContext(options))
            {
                worker.Database.EnsureCreated();
                var sent = TorrentStateCommands.TryDispatch(worker, busy, TorrentStateCommands.Pause);
                Assert.NotNull(sent);
                TorrentStateCommands.RecordOutcome(worker, sent, "uncertain");
                MaintenancePersistence.Write(worker, FreeSpacePauseGuard.Key(busy),
                    new PauseAttribution { Owned = true, AddedOn = busy.AddedOn });
            }

            using var reopened = new TorrentarrDbContext(options);
            var service = new SharedDiskService(_config, _registry.Object, reopened, "other");
            (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(0);
            busy.AddedOn = 2; // The same hash was removed and manually added again while paused.
            busy.State = "stoppedDL";
            (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(1);
            first.Verify(c => c.ResumeTorrentAsync("shared", It.IsAny<CancellationToken>()), Times.Never);
            second.Verify(c => c.ResumeTorrentAsync("candidate", It.IsAny<CancellationToken>()), Times.Once);
            TorrentStateCommands.PendingCommand(reopened, busy).Should().BeNull();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task FreeSpaceRetainsOwnershipDuringAStaleStallAndRecordsTheResume(bool tags, bool manualResume)
    {
        var torrent = new TorrentInfo { Hash = "abc", State = "stalledDL", Category = "movies", AmountLeft = 1, AddedOn = 1 };
        var client = Client("named", tags, torrent);
        SetLimit(long.MaxValue.ToString());
        (await Pause()).Should().BeTrue();

        SetLimit("1");
        (await Resume()).Should().BeFalse();
        FreeSpacePauseGuard.Read(_db, torrent).Owned.Should().BeTrue();

        torrent.State = "stoppedDL";
        if (manualResume)
        {
            SetLimit(long.MaxValue.ToString());
            (await Resume()).Should().BeFalse();
            FreeSpacePauseGuard.Read(_db, torrent).PauseObserved.Should().BeTrue();
            torrent.State = "stalledDL";
            SetLimit("1");
        }
        (await Resume()).Should().Be(!manualResume);
        if (!manualResume)
        {
            FreeSpacePauseGuard.Read(_db, torrent).Owned.Should().BeTrue();
            torrent.State = "stalledDL";
            (await Resume()).Should().BeFalse();
        }
        var claim = FreeSpacePauseGuard.Read(_db, torrent);
        claim.Owned.Should().BeFalse();
        claim.ResumedAt.Should().BeGreaterThan(torrent.AddedOn);
        FreeSpacePauseGuard.IsOwnedOrMarked(_db, torrent).Should().BeFalse();
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()),
            manualResume ? Times.Never() : Times.Once());
    }

    private void SetLimit(string limit)
    {
        foreach (var client in _config.TorrentClients.Values)
            foreach (var monitor in client.FreeSpace) monitor.Limit = limit;
    }
    private async Task<bool> Pause() => (await Service().ProcessAsync(new HashSet<string> { "movies", "" })).Paused > 0;
    private async Task<bool> Resume() => (await Service().ProcessAsync(new HashSet<string> { "movies", "" })).Resumed > 0;

    [Theory]
    [InlineData("pausedDL")]
    [InlineData("stoppedDL")]
    public async Task MarkedDownloadWaitsUntilItFitsAboveReserve(string state)
    {
        var torrent = new TorrentInfo
        {
            Hash = "reserved",
            State = state,
            Category = "movies",
            AddedOn = 1,
            Tags = "qBitrr-free_space_paused",
            AmountLeft = 90
        };
        var client = Client("client", true, torrent);
        SetLimit("10");
        var service = new SharedDiskService(_config, _registry.Object, _db, "disk");
        var categories = new HashSet<string> { "movies" };

        (await service.ProcessAsync(categories)).Resumed.Should().Be(0);
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        torrent.AmountLeft = 89;
        (await service.ProcessAsync(categories)).Resumed.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedPauseSurvivesRecheckAndMissingTagAcrossServiceInstances(bool readded)
    {
        var torrent = new TorrentInfo { Hash = "check", AddedOn = 1, State = "downloading", Category = "movies", AmountLeft = 1 };
        var client = Client("client", true, torrent);
        SetLimit(long.MaxValue.ToString());
        (await Pause()).Should().BeTrue();
        torrent.State = "checkingDL";
        SetLimit("1");
        (await Resume()).Should().BeFalse();
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        torrent.State = "stoppedDL";
        torrent.Tags = "";
        if (readded) torrent.AddedOn = 2;
        (await Resume()).Should().BeTrue();
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
        FreeSpaceService.OwnsStoragePause(torrent, "client", _db).Should().Be(!readded,
            "a fresh manual resume must not inherit the previous torrent's ownership");
        torrent.State = "downloading";
        await Resume();
        FreeSpaceService.OwnsStoragePause(torrent, "client", _db).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LegacyPauseRecoveryRequiresRecheckAndNoLaterResume(bool resumed, bool readded)
    {
        const string hash = "abc123";
        var torrent = new TorrentInfo { Hash = hash, AddedOn = readded ? 2_000_000_000 : 1, State = "stoppedDL" };
        var item = new FreeSpaceTorrent("qBit-General", Mock.Of<ITorrentClient>(), torrent);
        var lines = new List<string>
        {
            $"""[2026-12-06 14:05:40][INFO    ][Torrentarr          ]FreeSpace: ["qBit-General"] Paused "{hash}": insufficient available storage""",
            $"""[2026-12-06 14:05:57][INFO    ][Torrentarr          ]FreeSpace: ["qBit-General"] Evaluating ["Movie"] ("{hash}"): state="stoppedDL", marker=True, remaining=0,""",
            $"""[2026-12-06 16:24:55][INFO    ][Torrentarr          ]FreeSpace: ["qBit-General"] Evaluating ["Movie"] ("{hash}"): state="checkingDL", marker=True, remaining=0,""",
            $"""[2026-12-06 16:26:01][INFO    ][Torrentarr          ]FreeSpace: ["qBit-General"] Evaluating ["Movie"] ("{hash}"): state="checkingDL", marker=False, remaining=0,""",
            $"""[2026-12-06 16:26:41][INFO    ][Torrentarr          ]FreeSpace: ["qBit-General"] Evaluating ["Movie"] ("{hash}"): state="stoppedDL", marker=False, remaining=0,"""
        };
        if (resumed) lines.Add($"""[2026-12-06 16:27:00]FreeSpace: ["qBit-General"] Resumed "{hash}": storage allocation permits download""");
        LegacyFreeSpacePauses.Find(lines, [item]).Should().HaveCount(resumed || readded ? 0 : 1);
        LegacyFreeSpacePauses.Find(lines.Skip(1), [item]).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task BulkPauseAndResume_UseOwningCapabilitiesAndDatabase(bool globalTagless, bool trackerRecoveryEnabled)
    {
        var torrent = new TorrentInfo { Hash = "abc", State = "downloading", Category = "movies", AmountLeft = 1 };
        var client = Client("named", false, torrent);
        _config.GetTorrentClient("named")!.TrackerRecoveryEnabled = trackerRecoveryEnabled;
        _config.Settings.Tagless = globalTagless;
        SetLimit(long.MaxValue.ToString());
        (await Pause()).Should().BeTrue();
        var paused = await _db.TorrentLibrary.AsNoTracking().SingleAsync();
        paused.QbitInstance.Should().Be("named"); paused.FreeSpacePaused.Should().BeTrue();
        torrent.State = "pausedDL";
        SetLimit("1");
        (await Resume()).Should().BeTrue();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeTrue();
        torrent.State = "downloading";
        (await Resume()).Should().BeFalse();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeFalse();
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("failed")]
    public async Task UnavailableClient_DoesNotBlockHealthyOwnedResume(string failure)
    {
        var paused = new TorrentInfo { Hash = "abc", State = "pausedDL", Category = "movies", Tags = TorrentTags.FreeSpacePaused, AmountLeft = 1 };
        var healthy = Client("healthy", true, paused);
        _config.TorrentClients["unknown"] = new() { Host = "fixture" };
        if (failure == "failed")
        {
            var failed = Client("unknown", true);
            failed.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException());
        }
        (await Resume()).Should().BeTrue();
        healthy.Verify(c => c.ResumeTorrentAsync("abc", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconnectedClient_IsReallocatedWithoutLosingOfflineCommandEvidence()
    {
        var older = new TorrentInfo { Hash = "old", AddedOn = 1, State = "downloading", Category = "movies", AmountLeft = 80 };
        var target = new TorrentInfo { Hash = "target", AddedOn = 2, State = "stoppedDL", Category = "movies", Tags = TorrentTags.FreeSpacePaused, AmountLeft = 40 };
        var manual = new TorrentInfo { Hash = "manual", AddedOn = 3, State = "stoppedDL", Category = "movies", AmountLeft = 9, Tags = TorrentTags.Ignored };
        var reconnecting = Client("old", true, older);
        var healthy = Client("healthy", true, target, manual);
        older.ClientInstanceId = "old";
        var receipt = TorrentStateCommands.TryDispatch(_db, older, TorrentStateCommands.Resume);
        Assert.NotNull(receipt);
        TorrentStateCommands.RecordOutcome(_db, receipt, "uncertain");
        _clients.Remove("old");
        SetLimit("10");
        healthy.Setup(c => c.PauseTorrentAsync("target", It.IsAny<CancellationToken>())).Callback(() => target.State = "stoppedDL").ReturnsAsync(true);
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        var categories = new HashSet<string> { "movies" };

        (await service.ProcessAsync(categories)).Resumed.Should().Be(1);
        TorrentStateCommands.PendingCommand(_db, older)?.Stage.Should().Be("uncertain");
        var offlineStats = await service.GetFreeSpaceStatsAsync();
        offlineStats.Should().OnlyContain(stats => stats.CommittedBytes == 40);
        offlineStats.Single(stats => stats.ClientInstanceId == "old").BlockedReason.Should().Contain("unavailable");

        target.State = "downloading";
        _clients["old"] = reconnecting.Object;
        (await service.ProcessAsync(categories)).Paused.Should().Be(1);
        var reconnectedStats = await service.GetFreeSpaceStatsAsync();
        reconnectedStats.Should().OnlyContain(stats => stats.CommittedBytes == 80);
        reconnectedStats.Single(stats => stats.ClientInstanceId == "old").BlockedReason.Should().NotContain("unavailable");
        healthy.Verify(c => c.ResumeTorrentAsync("manual", It.IsAny<CancellationToken>()), Times.Never);
        reconnecting.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        _clients.Clear();
        (await service.ProcessAsync(categories)).Available.Should().BeFalse();
        (await service.GetFreeSpaceStatsAsync()).Should().OnlyContain(stats => stats.CommittedBytes == 0
            && stats.BlockedReason != null && stats.BlockedReason.Contains("unavailable"));
    }

    [Fact]
    public async Task CommittedDownloads_ReportReachableOvercommitAboveAvailableCapacity()
    {
        Client("healthy", true,
            new TorrentInfo { Hash = "first", State = "downloading", Category = "other", AmountLeft = 90 },
            new TorrentInfo { Hash = "second", State = "downloading", Category = "other", AmountLeft = 70 });
        SetLimit("10");
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        await service.ProcessAsync(new HashSet<string> { "movies" });
        var stats = (await service.GetFreeSpaceStatsAsync()).Single();
        stats.CommittedBytes.Should().Be(160);
        stats.RemainingAllocationBytes.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledClient_DoesNotBlockActiveClientResume(bool categoryPass)
    {
        var paused = new TorrentInfo { Hash = "abc", State = "pausedDL", Category = "movies", Tags = "qBitrr-free_space_paused", AmountLeft = 1 };
        var healthy = Client("healthy", true, paused);
        _config.TorrentClients["disabled"] = new() { Host = "fixture", Disabled = true };

        if (categoryPass) await Service().ProcessAsync(new HashSet<string> { "movies" });
        else (await Resume()).Should().BeTrue();

        healthy.Verify(c => c.ResumeTorrentAsync("abc", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CategoryPass_AccountsForUnmanagedActiveDownloads()
    {
        var paused = new TorrentInfo { Hash = "paused", State = "pausedDL", Category = "movies", Tags = "qBitrr-free_space_paused", AmountLeft = 1 };
        var active = new TorrentInfo { Hash = "active", State = "downloading", Category = "other", AmountLeft = long.MaxValue / 2 };
        var client = Client("one", true, paused, active);
        await Service().ProcessAsync(new HashSet<string> { "movies" });
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.PauseTorrentAsync("active", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AcknowledgedPause_DoesNotReleaseCapacityUntilStoppedStateIsObserved()
    {
        var candidate = new TorrentInfo { Hash = "candidate", AddedOn = 1, State = "stoppedDL", Category = "movies", AmountLeft = 10, Tags = TorrentTags.FreeSpacePaused };
        var active = new TorrentInfo { Hash = "active", AddedOn = 2, State = "downloading", Category = "movies", AmountLeft = 90 };
        var client = Client("one", true, candidate, active);
        SetLimit("10");
        var service = new SharedDiskService(_config, _registry.Object, _db, "other");
        var categories = new HashSet<string> { "movies" };
        var first = await service.ProcessAsync(categories);
        first.Paused.Should().Be(1);
        first.Resumed.Should().Be(0);
        active.State = "stoppedDL";
        var second = await service.ProcessAsync(categories);
        second.Resumed.Should().Be(1);
        client.Verify(c => c.ResumeTorrentAsync("candidate", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnobservedResume_RetainsAllocationAcrossPasses()
    {
        var first = new TorrentInfo { Hash = "first", AddedOn = 1, State = "stoppedDL", Category = "movies", AmountLeft = 60, Tags = TorrentTags.FreeSpacePaused };
        var second = new TorrentInfo { Hash = "second", AddedOn = 2, State = "stoppedDL", Category = "movies", AmountLeft = 60, Tags = TorrentTags.FreeSpacePaused };
        var client = Client("one", true, first, second);
        SetLimit("10");
        var service = new SharedDiskService(_config, _registry.Object, _db, "other");
        var categories = new HashSet<string> { "movies" };
        (await service.ProcessAsync(categories)).Resumed.Should().Be(1);
        (await service.ProcessAsync(categories)).Resumed.Should().Be(0);
        client.Verify(c => c.ResumeTorrentAsync("first", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.ResumeTorrentAsync("second", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FailedProtectivePause_DiscardsEarlierPlannedResume()
    {
        var paused = new TorrentInfo { Hash = "paused", State = "pausedDL", Category = "movies", Tags = "qBitrr-free_space_paused", AmountLeft = 1, AddedOn = 1 };
        var active = new TorrentInfo { Hash = "active", State = "downloading", Category = "movies", AmountLeft = long.MaxValue / 2, AddedOn = 2 };
        var client = Client("one", true, paused, active);
        client.Setup(c => c.PauseTorrentAsync("active", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        await Service().ProcessAsync(new HashSet<string> { "movies" });
        client.Verify(c => c.PauseTorrentAsync("active", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("disconnected")]
    [InlineData("failed")]
    [InlineData("malformed")]
    [InlineData("empty")]
    [InlineData("shutdown")]
    public async Task FullStorageInventory_FencesOnlyAuthoritativeClientObservations(string outcome)
    {
        var affected = Client("one", true);
        var healthy = new TorrentInfo
        {
            Hash = "present",
            ClientInstanceId = "two",
            AddedOn = 1,
            Category = "unmanaged",
            State = "stalledUP",
            Progress = 1,
            NumSeeds = 0,
            NumLeechs = 0,
            Uploaded = 0
        };
        Client("two", true, healthy);
        var seen = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10;
        var old = new TorrentInfo { Hash = "missing", ClientInstanceId = "one", AddedOn = 1, Category = "movies" };
        foreach (var item in new[] { old, healthy })
            PersistedTorrentTimers.Observe(_db, item, PersistedTorrentTimers.Upload, "fixture", seen, seen, 60).Should().NotBeNull();
        PersistedTorrentTimers.Observe(_db, old, PersistedTorrentTimers.DownloadObservation, "fixture", seen, seen, 60).Should().NotBeNull();
        PersistedTorrentTimers.Observe(_db, old, PersistedTorrentTimers.Download, "fixture", seen, seen, 60).Should().NotBeNull();
        using var ct = new CancellationTokenSource();
        if (outcome == "disconnected") _clients.Remove("one");
        else if (outcome == "failed") affected.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("fixture read failure"));
        else if (outcome == "malformed") affected.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo()]);
        else if (outcome == "shutdown") ct.Cancel();
        var categories = new HashSet<string> { "movies" };
        if (outcome == "shutdown")
            await FluentActions.Awaiting(() => Service().ProcessAsync(categories, ct.Token)).Should().ThrowAsync<OperationCanceledException>();
        else await Service().ProcessAsync(categories, ct.Token);
        var rows = _db.TorrentTimers.AsNoTracking().ToList();
        rows.Single(r => r.Client == "TWO").StartedAtUtc.Should().Be(seen);
        rows.Where(r => r.Client == "ONE" && r.Kind != PersistedTorrentTimers.Download).Should().HaveCount(2)
            .And.OnlyContain(r => r.StartedAtUtc == (outcome == "empty" ? 0 : seen));
        rows.Single(r => r.Client == "ONE" && r.Kind == PersistedTorrentTimers.Download).StartedAtUtc
            .Should().Be(outcome == "empty" ? 0 : seen);
    }

    [Fact]
    public async Task Cancellation_IsNotAnEmptyInventory()
    {
        var client = Client("one", true);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());
        await FluentActions.Awaiting(() => FreeSpaceInventory.ReadAsync(_config, _registry.Object, NullLogger.Instance, default))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(null, 1, false)]
    [InlineData(1L, 0, false)]
    [InlineData(2L, 2, true)]
    [InlineData(null, 0, true)]
    public async Task TaglessPauseGuardRejectsKnownPriorAdditionAndRetainsUncontradictedLegacyMarkers(
        long? recordedAddedOn, long claimAddedOn, bool marked)
    {
        var torrent = new TorrentInfo { Hash = "abc", ClientInstanceId = "one", AddedOn = 2, State = "stalledDL", Category = "movies" };
        _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "one", FreeSpacePaused = true, TorrentAddedOn = recordedAddedOn });
        await _db.SaveChangesAsync();
        if (claimAddedOn > 0) MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(torrent), new PauseAttribution
        {
            AddedOn = claimAddedOn,
            Owned = true
        });

        FreeSpacePauseGuard.IsOwnedOrMarked(_db, torrent).Should().Be(marked);
        FreeSpacePauseGuard.IsTaglessMarked(_db, torrent).Should().Be(marked);
    }

    [Fact]
    public async Task SameHashOnDifferentClients_HasIndependentMarkers()
    {
        var first = Client("one", false, new TorrentInfo { Hash = "abc", State = "pausedDL", Category = "movies", AmountLeft = 1 });
        var second = Client("two", false, new TorrentInfo
        {
            Hash = "abc",
            State = "pausedDL",
            Category = "movies",
            AmountLeft = 1,
            Tags = TorrentTags.Ignored
        });
        _db.TorrentLibrary.Add(new() { Hash = "abc", QbitInstance = "one", FreeSpacePaused = true });
        await _db.SaveChangesAsync();
        (await Resume()).Should().BeTrue();
        first.Verify(c => c.ResumeTorrentAsync("abc", It.IsAny<CancellationToken>()), Times.Once);
        second.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
    [Fact]
    public async Task RejectedResume_PreservesDatabasePauseMarker()
    {
        var client = Client("named", false, new TorrentInfo { Hash = "abc", State = "pausedDL", AmountLeft = 1 });
        _db.TorrentLibrary.Add(new() { Hash = "abc", QbitInstance = "named", FreeSpacePaused = true });
        await _db.SaveChangesAsync();
        client.Setup(c => c.ResumeTorrentAsync("abc", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        (await Resume()).Should().BeFalse();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarkerCleanupFailure_ReconcilesOnNextActivePassWithoutRepausing(bool tags)
    {
        var torrent = new TorrentInfo
        {
            Hash = "abc",
            Category = "movies",
            State = "pausedDL",
            Tags = "qBitrr-free_space_paused",
            AmountLeft = 1
        };
        var client = Client("named", tags, torrent);
        _db.TorrentLibrary.Add(new() { Hash = "abc", QbitInstance = "named", FreeSpacePaused = true });
        await _db.SaveChangesAsync();
        if (!tags) await _db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_clear BEFORE UPDATE ON torrentlibrary WHEN NEW.freespacepaused=0 BEGIN SELECT RAISE(ABORT, 'rejected'); END;");
        var rejectClear = true;
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { if (rejectClear) return false; torrent.Tags = ""; return true; });
        client.Setup(c => c.ResumeTorrentAsync("abc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { torrent.State = "downloading"; return true; });
        (await Resume()).Should().BeTrue();
        (await Resume()).Should().BeFalse();
        torrent.State.Should().Be("downloading");
        client.Verify(c => c.PauseTorrentAsync("abc", It.IsAny<CancellationToken>()), Times.Never);
        if (!tags) (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeTrue();
        rejectClear = false;
        if (!tags) await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_clear");
        await Resume();
        if (!tags) (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeFalse();
        else torrent.Tags.Should().BeEmpty();
        torrent.State = "pausedDL";
        torrent.Tags = TorrentTags.Ignored;
        (await Resume()).Should().BeFalse();
        client.Verify(c => c.ResumeTorrentAsync("abc", It.IsAny<CancellationToken>()), Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualPauseDuringLowSpace_IsNotMarkedAndResumesWhenCapacityReturns(bool tags)
    {
        var client = Client("named", tags, new TorrentInfo { Hash = "abc", State = "pausedDL", Category = "movies", AmountLeft = 1 });
        SetLimit(long.MaxValue.ToString());
        await Service().ProcessAsync(new HashSet<string> { "movies" });
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        (await _db.TorrentLibrary.CountAsync()).Should().Be(0);
        SetLimit("1");
        (await Resume()).Should().BeTrue();
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RejectedPause_RollsBackMarkerAndDoesNotClaimLaterManualPause(bool tags, bool bulk)
    {
        var torrent = new TorrentInfo { Hash = "abc", Category = "movies", State = "downloading", AmountLeft = 1 };
        var client = Client("named", tags, torrent);
        client.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> _, List<string> values, CancellationToken _) => { if (values.Contains(TorrentTags.FreeSpacePaused)) torrent.Tags = TorrentTags.FreeSpacePaused; return true; });
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> _, List<string> values, CancellationToken _) => { if (values.Contains(TorrentTags.FreeSpacePaused)) torrent.Tags = ""; return true; });
        client.Setup(c => c.PauseTorrentAsync("abc", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        SetLimit(long.MaxValue.ToString());
        if (bulk) (await Pause()).Should().BeFalse();
        else await Service().ProcessAsync(new HashSet<string> { "movies" });
        if (tags)
        {
            torrent.Tags.Should().BeEmpty();
            client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(values => values.Contains(TorrentTags.FreeSpacePaused)),
                It.Is<CancellationToken>(ct => !ct.CanBeCanceled)), Times.Once);
        }
        else (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeFalse();
        torrent.State = "pausedDL";
        SetLimit("1");
        (await Resume()).Should().BeTrue();
        FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().BeFalse();
        client.Verify(c => c.ResumeTorrentAsync("abc", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task RejectedBoundPause_RollsBackOnlyItsOwnMarker(bool tags, bool preexisting, bool rollbackFails)
    {
        var torrent = new TorrentInfo
        {
            Hash = "bound",
            Category = "movies",
            State = "downloading",
            AmountLeft = 1000,
            AddedOn = 1,
            EndpointBinding = "fixture-endpoint",
            Tags = preexisting && tags ? TorrentTags.FreeSpacePaused : ""
        };
        var client = Client("named", tags, torrent);
        if (!tags && preexisting)
        {
            _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "named", FreeSpacePaused = true, TorrentAddedOn = 1 });
            await _db.SaveChangesAsync();
        }
        client.Setup(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var removeFails = rollbackFails;
        if (!tags && rollbackFails)
            await _db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_pause_rollback BEFORE UPDATE ON torrentlibrary WHEN NEW.freespacepaused=0 BEGIN SELECT RAISE(ABORT, 'rejected'); END;");
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => !removeFails);
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Paused.Should().Be(0);
        bool Marked() => tags ? TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused)
            : _db.TorrentLibrary.AsNoTracking().Any(row => row.FreeSpacePaused);
        Marked().Should().Be(preexisting || rollbackFails);
        FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().BeFalse();
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()),
            tags && !preexisting ? Times.Once() : Times.Never());
        var receipt = TorrentStateCommands.PendingCommand(_db, torrent);
        if (rollbackFails)
        {
            receipt.Should().NotBeNull();
            receipt!.Stage.Should().Be("rejected-marker-rollback");
            TorrentStateCommands.CanObserveOutcome(receipt, DateTime.UtcNow.Ticks).Should().BeFalse();
            TorrentStateCommands.CanRetry(receipt, TorrentStateCommands.Pause, DateTime.UtcNow.Ticks, 0).Should().BeFalse();
            TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Resume).Should().BeNull();
            torrent.State = "pausedDL";
            TorrentStateCommands.Reconcile(_db, torrent, DateTime.UtcNow.Ticks);
            TorrentStateCommands.PendingCommand(_db, torrent).Should().Be(receipt);
            removeFails = false;
            if (!tags) await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_pause_rollback");
            torrent.Category = "changed";
            torrent.SavePath = Path.Combine(Path.GetTempPath(), "changed");
            if (tags)
            {
                _config.Settings.Tagless = true; // Receipt must still clear its original backing store.
                torrent.Tags += "," + TorrentTags.Ignored + ",custom";
            }
            _config.TorrentClients["named"].FreeSpace[0].Enabled = false;
            await service.ProcessAsync(new HashSet<string>());
            Marked().Should().BeFalse();
            if (tags)
            {
                TorrentTags.Has(torrent.Tags, TorrentTags.Ignored).Should().BeTrue();
                TorrentTags.Split(torrent.Tags).Should().Contain("custom");
            }
            FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().BeFalse();
            TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        }
        else receipt.Should().BeNull();
        var finalReceipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(
            _db.MaintenanceState.AsNoTracking().Single(row => row.Key.EndsWith("|state-command")).Data);
        finalReceipt!.Stage.Should().Be("rejected");
        if (!preexisting) TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Resume).Should().NotBeNull();
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RejectedPausePreservesPriorOwnedClaim(bool tags, bool preexisting)
    {
        var torrent = new TorrentInfo
        {
            Hash = "prior",
            Category = "movies",
            State = "downloading",
            AmountLeft = 1000,
            AddedOn = 1,
            EndpointBinding = "endpoint",
            Tags = preexisting ? TorrentTags.FreeSpacePaused : ""
        };
        var client = Client("named", tags, torrent);
        var key = MaintenancePersistence.Key("named", torrent.Hash, "free-space-pause");
        // Already observed running after a confirmed stop legitimately retires that prior claim; the
        // earlier possible pause here has not yet been observed.
        var prior = new PauseAttribution { Owned = true, AddedOn = 1, EndpointBinding = "endpoint", PauseObserved = false, ResumedAt = 123 };
        MaintenancePersistence.Write(_db, key, prior);
        client.Setup(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        await service.ProcessAsync(new HashSet<string> { "movies" });
        MaintenancePersistence.Read<PauseAttribution>(_db, key).Should().BeEquivalentTo(prior);
        if (tags) TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused).Should().Be(preexisting);
        else _db.TorrentLibrary.AsNoTracking().Any(row => row.FreeSpacePaused).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BoundPauseNeverClaimsReplacementOrExistingMarkerAfterTagPreparation(bool replaced)
    {
        var torrent = new TorrentInfo
        {
            Hash = "late-preparation",
            Category = "movies",
            State = "downloading",
            AmountLeft = 1000,
            AddedOn = 1,
            EndpointBinding = "endpoint"
        };
        var client = Client("named", true, torrent);
        var current = torrent;
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        client.Setup(c => c.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                current = new TorrentInfo
                {
                    Hash = torrent.Hash,
                    Category = torrent.Category,
                    SavePath = torrent.SavePath,
                    State = torrent.State,
                    AmountLeft = 1000,
                    AddedOn = replaced ? 2 : 1,
                    EndpointBinding = torrent.EndpointBinding,
                    Tags = TorrentTags.FreeSpacePaused
                };
                return true;
            });
        await new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new())
            .ProcessAsync(new HashSet<string> { "movies" });

        current.Tags.Should().Be(TorrentTags.FreeSpacePaused);
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Never);
        FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().BeFalse();
    }

    [Fact]
    public async Task RegisteredRejectedPauseRollsBackOnlyCanonicalMarkerNotIndependentAlias()
    {
        const string alias = "qBitrr-free_space_paused";
        var torrent = new TorrentInfo { Hash = "exact-marker", Category = "movies", State = "downloading", AmountLeft = 1000, AddedOn = 1 };
        var transport = Client("named", true, torrent);
        transport.Setup(c => c.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([TorrentTags.FreeSpacePaused, alias]);
        transport.Setup(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { torrent.Tags = TorrentTags.FreeSpacePaused; return true; });
        transport.Setup(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { torrent.Tags += "," + alias; return false; });
        transport.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<string> _, List<string> tags, CancellationToken _) =>
            {
                torrent.Tags = string.Join(",", TorrentTags.Split(torrent.Tags).Where(tag => !tags.Contains(tag, StringComparer.Ordinal)));
                return true;
            });
        using var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();
        using var registered = new RegisteredTorrentClient(transport.Object, scopes: services.GetRequiredService<IServiceScopeFactory>());
        _clients["named"] = registered;
        await new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new())
            .ProcessAsync(new HashSet<string> { "movies" });

        transport.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.Is<List<string>>(tags => tags.SequenceEqual(new[] { TorrentTags.FreeSpacePaused })),
            It.IsAny<CancellationToken>()), Times.Once);
        torrent.Tags.Should().Be(alias);
        FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().BeFalse();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
    }

    [Fact]
    public async Task PauseSupersededBeforeDispatchRollsBackMarkerWithoutClaimingManualStop()
    {
        var torrent = new TorrentInfo { Hash = "manual", Category = "movies", State = "downloading", AmountLeft = 1000, AddedOn = 1, EndpointBinding = "endpoint" };
        var client = Client("named", true, torrent);
        var reads = 0;
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (++reads == 4) torrent.State = "pausedDL";
            return torrent;
        });
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        await service.ProcessAsync(new HashSet<string> { "movies" });
        client.Verify(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Never);
        TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused).Should().BeFalse();
        FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().BeFalse();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(
            _db.MaintenanceState.AsNoTracking().Single(row => row.Key.EndsWith("|state-command")).Data)!.Stage.Should().Be("superseded");
    }

    [Fact]
    public async Task BoundPauseWithoutObservedAdditionCannotPrepareMarkerOrDispatch()
    {
        var torrent = new TorrentInfo { Hash = "unknown", Category = "movies", State = "downloading", AmountLeft = 1000, EndpointBinding = "endpoint" };
        var client = Client("named", true, torrent);
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        await service.ProcessAsync(new HashSet<string> { "movies" });
        client.Verify(c => c.AddTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Never);
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
    }

    [Fact]
    public async Task PauseTransportNotDispatchedRollsBackMarkerWithoutUnknownOutcome()
    {
        var torrent = new TorrentInfo { Hash = "unsent", Category = "movies", State = "downloading", AmountLeft = 1000, AddedOn = 1, EndpointBinding = "endpoint" };
        var client = Client("named", true, torrent);
        client.Setup(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Torrentarr.Infrastructure.Http.MutationNotDispatchedException("Fixture revision changed."));
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        await service.ProcessAsync(new HashSet<string> { "movies" });
        TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused).Should().BeFalse();
        FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().BeFalse();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(
            _db.MaintenanceState.AsNoTracking().Single(row => row.Key.EndsWith("|state-command")).Data)!.Stage.Should().Be("not-dispatched");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackNeverMutatesReaddedOrReboundTorrent(bool rebound)
    {
        var torrent = new TorrentInfo { Hash = "replacement", Category = "movies", State = "downloading", AmountLeft = 1000, AddedOn = 1, EndpointBinding = "endpoint" };
        var client = Client("named", true, torrent);
        client.Setup(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        await service.ProcessAsync(new HashSet<string> { "movies" });
        TorrentStateCommands.PendingCommand(_db, torrent)!.Stage.Should().Be("rejected-marker-rollback");
        if (rebound) torrent.EndpointBinding = "replacement-endpoint"; else torrent.AddedOn = 2;
        torrent.State = "pausedDL";
        _config.TorrentClients["named"].FreeSpace[0].Enabled = false;
        client.Setup(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await service.ProcessAsync(new HashSet<string>());
        client.Verify(c => c.RemoveTagsAsync(It.IsAny<List<string>>(), It.IsAny<List<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused).Should().BeTrue();
        FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().BeFalse();
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(
            _db.MaintenanceState.AsNoTracking().Single(row => row.Key.EndsWith("|state-command")).Data)!.Stage
            .Should().Be(rebound ? "rejected-marker-rollback" : "rejected");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitedPausePreparationAndPossibleDispatchAreReconciledDifferently(bool dispatched)
    {
        var torrent = new TorrentInfo
        {
            Hash = "crash",
            Category = "movies",
            State = "pausedDL",
            AmountLeft = 1000,
            AddedOn = 1,
            EndpointBinding = "endpoint",
            Tags = TorrentTags.FreeSpacePaused
        };
        var client = Client("named", true, torrent);
        torrent.ClientInstanceId = "named";
        var command = TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Pause, prepareStoragePause: true)!;
        var owner = Guid.NewGuid().ToString("N");
        MaintenancePersistence.Write(_db, command.Key, command.Receipt with
        {
            Owner = owner,
            RollbackMarker = "tag",
            Stage = dispatched ? "dispatching" : "preparing-pause"
        });
        (await TorrentStateCommands.MarkExitedWorkerCommandsUncertainAsync(_db, owner, DateTime.UtcNow.Ticks, default)).Should().Be(1);
        TorrentStateCommands.PendingCommand(_db, torrent)!.Stage.Should().Be(dispatched ? "uncertain" : "not-dispatched-marker-rollback");
        _config.TorrentClients["named"].FreeSpace[0].Enabled = false;
        await Service().ProcessAsync(new HashSet<string>());
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused).Should().Be(dispatched);
        FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().Be(dispatched);
        if (dispatched) FreeSpacePauseGuard.Read(_db, torrent).PauseObserved.Should().BeTrue();
        client.Verify(c => c.PauseTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PresentUnreadableCommandCannotInterruptHealthyStoragePause()
    {
        var bad = new TorrentInfo
        {
            Hash = new string('a', 40),
            ClientInstanceId = "named",
            AddedOn = 1,
            Category = "movies",
            State = "downloading",
            AmountLeft = 1000,
            EndpointBinding = new string('A', 64)
        };
        var healthy = new TorrentInfo
        {
            Hash = new string('b', 40),
            ClientInstanceId = "named",
            AddedOn = 1,
            Category = "movies",
            State = "downloading",
            AmountLeft = 1000,
            EndpointBinding = new string('A', 64)
        };
        var client = Client("named", true, bad, healthy);
        var key = MaintenancePersistence.Key(bad.ClientInstanceId, bad.Hash, "endpoint:" + bad.EndpointBinding + "|state-command");
        var malformed = Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            PairKey = "other",
            Kind = TorrentStateCommands.Delete,
            Stage = "uncertain",
            EndpointBinding = bad.EndpointBinding,
            AddedOn = "broken"
        });
        _db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {malformed})");
        SetLimit(long.MaxValue.ToString());
        (await Service().ProcessAsync(new HashSet<string> { "movies" })).Paused.Should().Be(1);
        client.Verify(c => c.PauseTorrentAsync(bad.Hash, It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.PauseTorrentAsync(healthy.Hash, It.IsAny<CancellationToken>()), Times.Once);
        MaintenancePersistence.ReadRaw(_db, key).Should().Be(malformed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingDuplicatePairIsInspectedWithoutAllocation(bool managed)
    {
        var candidate = new TorrentInfo
        {
            Hash = new string('a', 40),
            ClientInstanceId = "named",
            AddedOn = 1,
            EndpointBinding = new string('A', 64),
            Category = "movies",
            Tags = "",
            State = "stalledUP",
            Progress = 1,
            AmountLeft = 0,
            CompletionOn = 2,
            SavePath = Path.GetTempPath(),
            ContentPath = Path.Combine(Path.GetTempPath(), "fixture")
        };
        var survivor = CopyTorrent(candidate);
        survivor.Hash = new string('b', 40);
        var client = Client("named", true, survivor);
        _config.TorrentClients["named"].FreeSpace[0].Enabled = false;
        var pair = TorrentStateCommands.TryDispatchDuplicatePair(_db, candidate, survivor, new string('D', 64) + ":" + new string('E', 64));
        pair.Should().NotBeNull();
        TorrentStateCommands.RecordOutcome(_db, pair!.Value.Removal, "awaiting-observation");
        TorrentStateCommands.HasPendingDuplicatePairs(_db).Should().BeTrue();
        await Service().ProcessAsync(managed ? new HashSet<string> { "movies" } : new HashSet<string>());
        client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        var next = TorrentStateCommands.NextDuplicatePair(_db, DateTime.UtcNow.Ticks);
        next.Should().NotBeNull();
        var inventory = await FreeSpaceInventory.ReadAsync(_config, _registry.Object, NullLogger.Instance, default, scope: next!.Value.Clients);
        await TorrentStateCommands.ReconcileDuplicatePairsAsync(_db, inventory, (_, _, _) => Task.FromResult(false), (_, _, _) => Task.FromResult(true), default, next.Value.Key);
        TorrentStateCommands.PendingCommand(_db, candidate)!.PairRemovalObservedAt.Should().NotBeNull();
        TorrentStateCommands.PendingCommand(_db, survivor).Should().NotBeNull();
        TorrentStateCommands.HasPendingDuplicatePairs(_db).Should().BeTrue();
        client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task LostBoundPauseReplyRetainsPossibleOwnershipUntilFreshStop()
    {
        var torrent = new TorrentInfo { Hash = "lost", Category = "movies", State = "downloading", AmountLeft = 1000, AddedOn = 1, EndpointBinding = "endpoint" };
        var client = Client("named", true, torrent);
        client.Setup(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("lost reply"));
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        await service.ProcessAsync(new HashSet<string> { "movies" });
        TorrentStateCommands.PendingCommand(_db, torrent)!.Stage.Should().Be("uncertain");
        FreeSpaceService.OwnsStoragePause(torrent, "named", _db).Should().BeTrue();
        FreeSpacePauseGuard.Read(_db, torrent).PauseObserved.Should().BeFalse();
        torrent.State = "pausedDL";
        _config.TorrentClients["named"].FreeSpace[0].Enabled = false;
        await service.ProcessAsync(new HashSet<string>());
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        FreeSpacePauseGuard.Read(_db, torrent).PauseObserved.Should().BeTrue();
        TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedLibraryMarkerAbsenceCannotClearReplacementLibraryRow(bool replacement)
    {
        var torrent = new TorrentInfo { Hash = "library", ClientInstanceId = "named", AddedOn = 1, EndpointBinding = "endpoint" };
        var command = TorrentStateCommands.TryDispatch(_db, torrent, TorrentStateCommands.Pause)!;
        var rollback = TorrentStateCommands.TryRecordOutcome(_db, command, "rejected-marker-rollback", rollbackMarker: "library")!;
        _db.TorrentLibrary.Add(new()
        {
            Hash = torrent.Hash,
            QbitInstance = "named",
            FreeSpacePaused = true,
            TorrentAddedOn = replacement ? 2 : 1,
            ClientEndpointBinding = torrent.EndpointBinding
        });
        _db.SaveChanges();
        var inventory = new FreeSpaceInventory();
        inventory.ObservedClients["named"] = rollback.Receipt.RecordedAt + 1;
        inventory.ObservedEndpoints["named"] = "endpoint";
        TorrentStateCommands.ReconcileAbsent(_db, inventory);
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        _db.TorrentLibrary.AsNoTracking().Single().FreeSpacePaused.Should().Be(replacement);
    }

    [Fact]
    public async Task UncertainPause_RetainsMarkerForSafety()
    {
        var torrent = new TorrentInfo { Hash = "abc", Category = "movies", State = "downloading", AmountLeft = 1 };
        var client = Client("named", false, torrent);
        client.Setup(c => c.PauseTorrentAsync("abc", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("response lost"));
        SetLimit(long.MaxValue.ToString());
        (await Pause()).Should().BeFalse();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).FreeSpacePaused.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DiagnosticsIdentifyFailedOperation_AndSummarizeEveryCompletedPass(bool resume, bool accepted)
    {
        var torrent = new TorrentInfo
        {
            Hash = "diagnostic-hash",
            State = resume ? "pausedDL" : "downloading",
            Category = "movies",
            Tags = resume ? "qBitrr-free_space_paused" : "",
            AmountLeft = resume ? 1 : 1000
        };
        var client = Client("diagnostic-client", true, torrent);
        client.Setup(c => c.PauseTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(accepted);
        client.Setup(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(accepted);
        var logger = new DiagnosticLogger();
        var observations = new FreeSpaceObservations();
        var result = await new DiagnosticService(logger, _config, _registry.Object, _db, observations)
            .ProcessAsync(new HashSet<string> { "movies" });
        observations.Get(_db, "diagnostic-client", Path.GetTempPath(), _config.Revision)!.EnforcementFailed.Should().Be(!accepted);
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Debug && e.Message.Contains("Evaluating"));
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Information && e.Message.Contains("Evaluating"));
        var summary = logger.Entries.Single(e => e.Message.Contains("cycle completed"));
        summary.Level.Should().Be(LogLevel.Information);
        summary.Message.Should().Contain($"paused={(accepted && !resume ? 1 : 0)}")
            .And.Contain($"resumed={(accepted && resume ? 1 : 0)}")
            .And.Contain($"resumesWithheld={!accepted || !resume}");
        if (!accepted)
        {
            var failure = logger.Entries.Single(e => e.Exception != null);
            failure.Message.Should().Contain("diagnostic-client").And.Contain("diagnostic-hash")
                .And.Contain(resume ? "Resume" : "mark and pause");
            failure.Exception.Should().BeOfType<IOException>();
        }
        else logger.Entries.Should().OnlyContain(e => e.Exception == null);
        (resume ? result.Resumed : result.Paused).Should().Be(accepted ? 1 : 0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FreeSpaceRefreshesAfterFinalNativeRead(bool remounted, bool unchanged)
    {
        var torrent = new TorrentInfo
        {
            Hash = "late-space",
            ClientInstanceId = "one",
            AddedOn = 1,
            State = "stoppedDL",
            Category = "movies",
            AmountLeft = 40
        };
        var client = Client("one", true, torrent);
        SetLimit("10");
        var finalRead = false;
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (TorrentStateCommands.PendingCommand(_db, torrent) != null) finalRead = true;
            return torrent;
        });
        var observations = new FreeSpaceObservations();
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, observations,
            read: _ => new(finalRead && remounted ? "other-disk" : "diagnostic-disk", 1000, finalRead && !unchanged && !remounted ? 30 : 100));
        var result = await service.ProcessAsync(new HashSet<string> { "movies" });
        finalRead.Should().BeTrue();
        result.Resumed.Should().Be(unchanged ? 1 : 0);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), unchanged ? Times.Once() : Times.Never());
        (TorrentStateCommands.PendingCommand(_db, torrent) != null).Should().Be(unchanged);
        var receipt = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(_db.MaintenanceState.AsNoTracking()
            .Single(row => row.Key == MaintenancePersistence.Key("one", torrent.Hash, "state-command")).Data)!;
        receipt.Stage.Should().Be(unchanged ? "awaiting-observation" : "not-dispatched");
        if (!remounted)
            observations.Get(_db, "one", Path.GetTempPath(), _config.Revision)!.CommittedBytes.Should().Be(unchanged ? 40 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreeSpace_RefreshesBudgetAndIdentityBeforeDispatch(bool remounted)
    {
        var torrent = new TorrentInfo { Hash = "waiting", State = "stoppedDL", Category = "movies", AmountLeft = 40 };
        var client = Client("one", true, torrent);
        var readings = 0;
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new(), read: _ =>
        {
            var first = ++readings == 1;
            return new(!first && remounted ? "other-disk" : "diagnostic-disk", 1000, first || remounted ? 100 : 30);
        });

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(0);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Never);
        TorrentStateCommands.PendingCommand(_db, torrent).Should().BeNull();
        readings.Should().Be(2);
    }

    [Fact]
    public async Task FreeSpace_UsesLowestAvailableSampleFromSharedMonitorPaths()
    {
        var torrent = new TorrentInfo { Hash = "waiting", State = "stoppedDL", Category = "movies", AmountLeft = 40 };
        Client("roomy", true);
        var client = Client("limited", true, torrent);
        var constrained = Path.Combine(Path.GetTempPath(), "fixture-constrained");
        _config.TorrentClients["limited"].FreeSpace[0].Path = constrained;
        torrent.SavePath = constrained;
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new(),
            read: path => new("diagnostic-disk", 1000, path == constrained ? 30 : 100));

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(0);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreeSpace_OnlyFallsBackToParentForConfirmedMissingSavePaths(bool denied)
    {
        var torrent = new TorrentInfo { Hash = "waiting", State = "stoppedDL", Category = "movies", AmountLeft = 40 };
        var client = Client("one", true, torrent);
        torrent.SavePath = Path.Combine(Path.GetTempPath(), "fixture-probe");
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new(), identify: path =>
        {
            if (path == torrent.SavePath)
                throw denied ? new UnauthorizedAccessException("fixture denied") : new DirectoryNotFoundException("fixture absent");
            return "diagnostic-disk";
        });

        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(denied ? 0 : 1);
        client.Verify(c => c.ResumeTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>()), denied ? Times.Never() : Times.Once());
    }

    private sealed class DiagnosticService(ILogger<FreeSpaceService> logger, TorrentarrConfig config,
        ITorrentClientRegistry registry, TorrentarrDbContext db, FreeSpaceObservations observations,
        Torrentarr.Core.Services.ISeedingService? seeding = null, Func<string, FreeSpaceService.StorageSpace>? read = null,
        Func<string, string>? identify = null)
        : FreeSpaceService(logger, config, registry, db, observations, seeding: seeding)
    {
        protected override string IdentifyStorage(string path) => identify?.Invoke(path) ?? "diagnostic-disk";
        protected override StorageSpace ReadSpace(string path) => read?.Invoke(path) ?? new("diagnostic-disk", 1000, 100);
    }

    private sealed class DiagnosticLogger : ILogger<FreeSpaceService>
    {
        public List<(string Message, Exception? Exception, LogLevel Level)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((formatter(state, exception), exception, level));
    }

    private sealed class SharedDiskService(TorrentarrConfig config, ITorrentClientRegistry registry, TorrentarrDbContext db, string otherDisk,
        TorrentAutomationService? automation = null, Torrentarr.Core.Services.ISeedingService? seeding = null)
        : FreeSpaceService(NullLogger<FreeSpaceService>.Instance, config, registry, db, seeding: seeding, automation: automation)
    {
        protected override string IdentifyStorage(string path) => path == otherDisk ? "other" : "shared";
        protected override StorageSpace ReadSpace(string path) => new(IdentifyStorage(path), 1000, 100);
    }

    [Theory]
    [InlineData("movies")]
    [InlineData("other")]
    public async Task ClientMonitoringAnotherDisk_StillReservesSharedDiskDownloads(string category)
    {
        var active = new TorrentInfo { Hash = "active", State = "downloading", Category = category, AmountLeft = 80 };
        var paused = new TorrentInfo { Hash = "paused", State = "pausedDL", Category = "movies", Tags = "qBitrr-free_space_paused", AmountLeft = 50 };
        var first = Client("one", true, active);
        var second = Client("two", true, paused);
        var other = Path.Combine(Path.GetTempPath(), "other-disk");
        _config.TorrentClients["one"].FreeSpace[0].Path = other;
        SetLimit("10");
        var service = new SharedDiskService(_config, _registry.Object, _db, other);
        var result = await service.ProcessAsync(new HashSet<string> { "movies" });
        result.Resumed.Should().Be(0);
        second.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        first.Verify(c => c.PauseTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedClientMonitoringAnotherDisk_DoesNotBlockHealthyResume(bool malformed)
    {
        var active = new TorrentInfo { Hash = "active", State = "downloading", Category = "movies", AmountLeft = 80 };
        var paused = new TorrentInfo { Hash = "paused", State = "pausedDL", Category = "movies", Tags = "qBitrr-free_space_paused", AmountLeft = 50 };
        var failed = Client("one", true, active);
        var healthy = Client("two", true, paused);
        var other = Path.Combine(Path.GetTempPath(), "other-disk");
        _config.TorrentClients["one"].FreeSpace[0].Path = other;
        SetLimit("10");
        var inventory = failed.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()));
        if (malformed) inventory.ReturnsAsync([new TorrentInfo()]);
        else inventory.ThrowsAsync(new HttpRequestException());
        var service = new SharedDiskService(_config, _registry.Object, _db, other);
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(1);
        healthy.Verify(c => c.ResumeTorrentAsync("paused", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null, false, "movies")]
    [InlineData(-1L, false, "movies")]
    [InlineData(null, false, "unmanaged")]
    [InlineData(-1L, false, "unmanaged")]
    [InlineData(null, true, "movies")]
    [InlineData(-1L, true, "unmanaged")]
    public async Task UnknownCommitmentHoldsOnlyItsSharedStorageResumes(long? amount, bool separateDisk, string category)
    {
        var active = new TorrentInfo { Hash = "active-unknown", State = "downloading", Category = category, AddedOn = 1 };
        if (amount.HasValue) active.AmountLeft = amount.Value;
        var paused = new TorrentInfo { Hash = "paused-known", State = "pausedDL", Category = "movies", Tags = TorrentTags.FreeSpacePaused, AmountLeft = 20, AddedOn = 2 };
        var first = Client("one", true, active);
        var second = Client("two", true, paused);
        var other = Path.Combine(Path.GetTempPath(), "other-disk");
        if (separateDisk)
        {
            active.SavePath = other;
            _config.TorrentClients["one"].FreeSpace[0].Path = other;
        }
        var service = new SharedDiskService(_config, _registry.Object, _db, other);
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(separateDisk ? 1 : 0);
        second.Verify(c => c.ResumeTorrentAsync(paused.Hash, It.IsAny<CancellationToken>()), Times.Exactly(separateDisk ? 1 : 0));
        first.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    public async Task UnknownRemainingBytesStillAllowProtectivePauseBelowKnownReserve(long? amount)
    {
        var active = new TorrentInfo { Hash = "unknown", State = "downloading", Category = "movies", AddedOn = 1 };
        if (amount.HasValue) active.AmountLeft = amount.Value;
        var client = Client("one", true, active);
        SetLimit("110");
        var service = new SharedDiskService(_config, _registry.Object, _db, "other-disk");
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Paused.Should().Be(1);
        client.Verify(c => c.PauseTorrentAsync(active.Hash, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnknownCommitmentDoesNotPublishInventedZeroBytes()
    {
        var active = new TorrentInfo { Hash = "unknown", State = "downloading", Category = "movies", AddedOn = 1 };
        Client("one", true, active);
        var service = new DiagnosticService(NullLogger<FreeSpaceService>.Instance, _config, _registry.Object, _db, new());
        await service.ProcessAsync(new HashSet<string> { "movies" });
        var stats = (await service.GetFreeSpaceStatsAsync()).Single();
        stats.CommittedBytes.Should().BeNull();
        stats.RemainingAllocationBytes.Should().BeNull();
        stats.BlockedReason.Should().Contain("unknown remaining bytes");
        active.AmountLeft = 20;
        await service.ProcessAsync(new HashSet<string> { "movies" });
        stats = (await service.GetFreeSpaceStatsAsync()).Single();
        stats.CommittedBytes.Should().Be(20);
        stats.RemainingAllocationBytes.Should().Be(79);
        stats.BlockedReason.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    public async Task PausedDownloadWithUnknownBytesIsNeverResumed(long? amount)
    {
        var paused = new TorrentInfo { Hash = "paused-unknown", State = "pausedDL", Category = "movies", Tags = TorrentTags.FreeSpacePaused, AddedOn = 1 };
        if (amount.HasValue) paused.AmountLeft = amount.Value;
        var client = Client("one", true, paused);
        var service = new SharedDiskService(_config, _registry.Object, _db, "other-disk");
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(0);
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    public async Task UnknownBytesOnFreshlyRunningDownloadHoldRemainingResumes(long? amount)
    {
        var first = new TorrentInfo { Hash = "first", State = "pausedDL", Category = "movies", Tags = TorrentTags.FreeSpacePaused, AmountLeft = 20, AddedOn = 1 };
        var second = new TorrentInfo { Hash = "second", State = "pausedDL", Category = "movies", Tags = TorrentTags.FreeSpacePaused, AmountLeft = 20, AddedOn = 2 };
        var client = Client("one", true, first, second);
        var running = new TorrentInfo { Hash = first.Hash, State = "downloading", Category = first.Category, AddedOn = first.AddedOn, SavePath = first.SavePath };
        if (amount.HasValue) running.AmountLeft = amount.Value;
        client.SetupSequence(c => c.GetTorrentAsync(first.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(first).ReturnsAsync(running);
        var service = new SharedDiskService(_config, _registry.Object, _db, "other-disk");
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(0);
        client.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("downloading", false)]
    [InlineData("queuedDL", false)]
    [InlineData("pausedDL", true)]
    [InlineData("uploading", true)]
    public async Task UnmappedActiveDownloads_WithholdResumesWithoutPausingUnknownPaths(string state, bool resumes)
    {
        var unknown = new TorrentInfo { Hash = "unknown", State = state, Category = "movies", AmountLeft = 80 };
        var paused = new TorrentInfo { Hash = "paused", State = "pausedDL", Category = "movies", Tags = "qBitrr-free_space_paused", AmountLeft = 1 };
        var first = Client("one", true, unknown);
        var second = Client("two", true, paused);
        unknown.SavePath = "/remote/unmapped";
        _config.TorrentClients["one"].Maintenance.PathMappings = [new() { ClientPath = "/known", LocalPath = Path.GetTempPath() }];
        (await Service().ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(resumes ? 1 : 0);
        first.Verify(c => c.PauseTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        second.Verify(c => c.ResumeTorrentAsync("paused", It.IsAny<CancellationToken>()), resumes ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("downloading")]
    [InlineData("pausedDL")]
    public async Task SharedDisk_AllocatesOldestFirstAcrossClientLocalQueuePositions(string state)
    {
        var newer = new TorrentInfo { Hash = "new", State = state, Category = "movies", AmountLeft = 60, AddedOn = 2, Priority = 1, Tags = "qBitrr-free_space_paused" };
        var older = new TorrentInfo { Hash = "old", State = state, Category = "movies", AmountLeft = 60, AddedOn = 1, Priority = 2, Tags = "qBitrr-free_space_paused" };
        var first = Client("new", true, newer);
        var second = Client("old", true, older);
        SetLimit("10");
        var service = new SharedDiskService(_config, _registry.Object, _db, "other-disk");
        await service.ProcessAsync(new HashSet<string> { "movies" });
        first.Verify(c => c.PauseTorrentAsync("new", It.IsAny<CancellationToken>()), state == "downloading" ? Times.Once() : Times.Never());
        first.Verify(c => c.ResumeTorrentAsync("new", It.IsAny<CancellationToken>()), Times.Never);
        second.Verify(c => c.PauseTorrentAsync("old", It.IsAny<CancellationToken>()), Times.Never);
        second.Verify(c => c.ResumeTorrentAsync("old", It.IsAny<CancellationToken>()), state == "pausedDL" ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task SharedDisk_OlderPauseOnlyDisplacesNewerActiveDownloadWhenEligible(bool ignored, bool confirmsPause, bool resumes)
    {
        var older = new TorrentInfo
        {
            Hash = "old",
            State = "stoppedDL",
            Category = "movies",
            AmountLeft = 60,
            AddedOn = 1,
            Tags = ignored ? TorrentTags.Ignored : ""
        };
        var newer = new TorrentInfo { Hash = "new", State = "downloading", Category = "movies", AmountLeft = 60, AddedOn = 2 };
        var first = Client("old", true, older);
        var second = Client("new", true, newer);
        var actions = new List<string>();
        second.Setup(c => c.PauseTorrentAsync("new", It.IsAny<CancellationToken>())).Callback(() =>
        {
            actions.Add("pause");
            if (confirmsPause) newer.State = "stoppedDL";
        }).ReturnsAsync(true);
        first.Setup(c => c.ResumeTorrentAsync("old", It.IsAny<CancellationToken>())).Callback(() => actions.Add("resume")).ReturnsAsync(true);
        SetLimit("10");
        var service = new SharedDiskService(_config, _registry.Object, _db, "other-disk");
        var pass = await service.ProcessAsync(new HashSet<string> { "movies" });
        pass.Resumed.Should().Be(resumes ? 1 : 0);
        actions.Should().Equal(ignored ? [] : resumes ? ["pause", "resume"] : ["pause"]);
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(40, false, false)]
    [InlineData(0, true, false)]
    public async Task SharedDiskPrioritizesAnOwnedHnrPauseAfterActiveReservations(long activeBytes, bool announceCooldown, bool resumes)
    {
        var older = new TorrentInfo
        {
            Hash = "older",
            AddedOn = 1,
            State = "pausedDL",
            Category = "movies",
            AmountLeft = 60,
            Tags = "qBitrr-free_space_paused",
            IsPrivate = false
        };
        var urgent = new TorrentInfo
        {
            Hash = "urgent",
            AddedOn = DateTimeOffset.UtcNow.AddDays(-5).ToUnixTimeSeconds(),
            State = "pausedDL",
            Category = "movies",
            AmountLeft = 60,
            Tags = "qBitrr-free_space_paused",
            Progress = 0.5,
            IsPrivate = true,
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            InactiveSeedingTimeLimit = -1
        };
        var active = new TorrentInfo
        {
            Hash = "active",
            AddedOn = 2,
            State = "downloading",
            Category = "movies",
            AmountLeft = activeBytes,
            IsPrivate = false
        };
        var client = Client("one", true, older, urgent, active);
        long? minAnnounce = null;
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string hash, CancellationToken _) => hash == urgent.Hash
                ? [new() { Url = "https://tracker.example/announce", Status = 2, MinAnnounce = minAnnounce }] : []);
        _config.TorrentClients["one"].TrackerRecoveryEnabled = true;
        _config.TorrentClients["one"].Trackers = [new() { Uri = "https://tracker.example", Protection = new() { CompletionMode = "time", FulfillmentHours = 168 } }];
        SetLimit("10");
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<Torrentarr.Core.Services.ISeedingService>(seeding)
            .BuildServiceProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object, services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TorrentAutomationService>.Instance);
        await automation.InspectProtectionAsync(default);
        var now = DateTimeOffset.UtcNow;
        var expectedDeadline = automation.UpcomingRecoveryStart("one", urgent, now);
        expectedDeadline.Should().NotBeNull();
        automation.UpcomingRecoveryStarts(_db, "one", [urgent, older], now, default)
            .Should().ContainKey(urgent.Hash).WhoseValue.Should().Be(expectedDeadline!.Value);

        if (announceCooldown) minAnnounce = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        var service = new SharedDiskService(_config, _registry.Object, _db, "other-disk", automation, seeding);
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(resumes ? 1 : 0);
        client.Verify(c => c.ResumeTorrentAsync("urgent", It.IsAny<CancellationToken>()), resumes ? Times.Once() : Times.Never());
        client.Verify(c => c.ResumeTorrentAsync("older", It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.PauseTorrentAsync("active", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("automation.tracker-accounting", "tracker", "partial")]
    [InlineData("automation.tracker-accounting", "tracker", "all-absent-or-excluded")]
    [InlineData("automation.tracker-accounting", "tracker", "incomplete")]
    [InlineData("automation.tracker-accounting", "tracker", "malformed")]
    [InlineData("automation.tracker-registration", "tracker", "partial")]
    [InlineData("automation.tracker-peer-limit", "tracker", "partial")]
    [InlineData("automation.client-network", "client", "partial")]
    [InlineData("automation.protection", "tracker", "partial")]
    public async Task PartiallyExcludedGroupRetainsUnverifiedAffectedTorrent(string code, string subjectType, string scope)
    {
        var excluded = new TorrentInfo { Hash = "excluded", ClientInstanceId = "one", AddedOn = 1, State = "uploading", Category = "movies", IsPrivate = true, Tags = TorrentInfo.ManualIgnoreTag };
        var unverified = new TorrentInfo { Hash = "unverified", ClientInstanceId = "one", AddedOn = 1, State = "uploading", Category = "movies", IsPrivate = true, RatioLimit = -1, SeedingTimeLimit = -1 };
        var client = scope == "all-absent-or-excluded" ? Client("one", true, excluded) : Client("one", true, excluded, unverified);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.0.0");
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        using var inspection = new ServiceCollection().AddSingleton(_db).AddSingleton<Torrentarr.Core.Services.ISeedingService>(seeding).BuildServiceProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object, inspection.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).AddSingleton(_registry.Object).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        var old = DateTime.UtcNow.AddMinutes(-1);
        var issue = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = code,
            Category = "automation",
            ClientInstance = "one",
            SubjectType = subjectType,
            SubjectId = subjectType == "client" ? "one" : "tracker.example",
            FirstObserved = old,
            LastObserved = old,
            EvidenceJson = scope == "malformed" ? "{" : System.Text.Json.JsonSerializer.Serialize(new Torrentarr.Core.Services.IssueEvidence(AffectedTorrents: 2, TorrentHashes: scope == "incomplete" ? null : [excluded.Hash, unverified.Hash], Files: scope == "incomplete" ? [new(excluded.Hash, "excluded", null, null)] : [new(excluded.Hash, "excluded", null, null), new(unverified.Hash, "unverified", null, null)]))
        };
        _db.OperationalIssues.Add(issue); await _db.SaveChangesAsync();
        await automation.InspectProtectionAsync(default);
        automation.HasObservedFullInventory("one").Should().BeTrue();
        automation.IsExcluded("one", excluded.Hash).Should().BeTrue();
        automation.VerifiedTrackerRecovery(issue).HasValue.Should().Be(scope == "all-absent-or-excluded");
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == issue.Id)).ResolvedAt.HasValue.Should().Be(scope == "all-absent-or-excluded");
    }

    [Theory]
    [InlineData("mixed", true)]
    [InlineData("network-on-one-host", true)]
    [InlineData("all-healthy", true)]
    [InlineData("unobserved", false)]
    [InlineData("uncovered-host", false)]
    [InlineData("replacement-too-new", false)]
    [InlineData("replacement-dismissed", false)]
    [InlineData("replacement-different-hash", false)]
    [InlineData("replacement-case-alias", true)]
    [InlineData("inverse-visible", true)]
    [InlineData("inverse-dismissed", false)]
    [InlineData("inverse-different-hash", false)]
    [InlineData("newer-network-observation", false)]
    [InlineData("equivalent-alternate", true)]
    [InlineData("unrelated-alternate", false)]
    public async Task HistoricalClientNetworkGroupRequiresVerifiedHealthyOrVisibleReplacementForEveryHash(string scenario, bool resolved)
    {
        var healthy = new TorrentInfo { Hash = "healthy", ClientInstanceId = "one", AddedOn = 1, State = "uploading", Category = "movies", IsPrivate = true, Progress = 1, AmountLeft = 0, RatioLimit = -1, SeedingTimeLimit = -1, InactiveSeedingTimeLimit = -1 };
        var affected = new TorrentInfo { Hash = "affected", ClientInstanceId = "one", AddedOn = 1, State = "uploading", Category = "movies", IsPrivate = true, Progress = 1, AmountLeft = 0, RatioLimit = -1, SeedingTimeLimit = -1, InactiveSeedingTimeLimit = -1 };
        var client = Client("one", true, healthy, affected);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.0.0");
        var inverse = scenario.StartsWith("inverse-", StringComparison.Ordinal);
        var failure = inverse || scenario == "network-on-one-host" ? "Connection timed out" : "Tracker Busy";
        var firstTracker = new TorrentTracker { Url = "https://first.example/announce", Status = inverse ? 4 : 2, Msg = inverse ? failure : "" };
        var secondTracker = new TorrentTracker { Url = "https://second.example/announce", Status = scenario == "all-healthy" ? 2 : 4, Msg = scenario == "all-healthy" ? "" : failure };
        var trackerRows = scenario switch
        {
            "unobserved" => [],
            "uncovered-host" => new List<TorrentTracker> { secondTracker, new() { Url = "https://unrelated.example/announce", Status = 1 } },
            "equivalent-alternate" or "unrelated-alternate" => [secondTracker, new() { Url = "https://alternate.example/announce", Status = 2 }],
            _ => [secondTracker]
        };
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) => hash == healthy.Hash ? [firstTracker] : trackerRows);
        _config.TorrentClients["one"].Trackers =
        [
            new() { Uri = "first.example", Protection = new() { MinimumSeedHours = 48 } },
            new() { Uri = "second.example", Aliases = scenario == "equivalent-alternate" ? ["alternate.example"] : [], Protection = new() { MinimumSeedHours = 48 } }
        ];
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        using var inspection = new ServiceCollection().AddSingleton(_db).AddSingleton<Torrentarr.Core.Services.ISeedingService>(seeding).BuildServiceProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object, inspection.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).AddSingleton(_registry.Object).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        var old = DateTime.UtcNow.AddMinutes(-2);
        var issue = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = inverse ? "automation.tracker-accounting" : "automation.client-network",
            Category = "automation",
            ClientInstance = "one",
            SubjectType = inverse ? "tracker" : "client",
            SubjectId = inverse ? "second.example" : "one",
            FirstObserved = old,
            LastObserved = old,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new Torrentarr.Core.Services.IssueEvidence(AffectedTorrents: inverse ? 1 : 2, TorrentHashes: inverse ? [affected.Hash] : [healthy.Hash, affected.Hash]))
        };
        _db.OperationalIssues.Add(issue);
        var replacement = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = inverse ? "automation.client-network" : "automation.tracker-accounting",
            Category = "automation",
            ClientInstance = scenario == "replacement-case-alias" ? "ONE" : "one",
            SubjectType = inverse ? "client" : "tracker",
            SubjectId = inverse ? "one" : "second.example",
            FirstObserved = scenario == "replacement-too-new" ? DateTime.UtcNow : old,
            LastObserved = old,
            Severity = "warning",
            DismissedAt = scenario is "replacement-dismissed" or "inverse-dismissed" ? old : null,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new Torrentarr.Core.Services.IssueEvidence(AffectedTorrents: 1, TorrentHashes: [scenario is "replacement-different-hash" or "inverse-different-hash" ? healthy.Hash : affected.Hash]))
        };
        if (scenario is not ("all-healthy" or "equivalent-alternate" or "unrelated-alternate")) _db.OperationalIssues.Add(replacement);
        await _db.SaveChangesAsync();
        await automation.InspectProtectionAsync(default);
        automation.HasObservedFullInventory("one").Should().BeTrue();
        if (scenario == "newer-network-observation")
        {
            issue.LastObserved = DateTime.UtcNow.AddSeconds(1);
            await _db.SaveChangesAsync();
        }
        await monitor.InspectAsync(default);
        (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == issue.Id)).ResolvedAt.HasValue.Should().Be(resolved);
        if (scenario is "mixed" or "network-on-one-host" or "inverse-visible")
            (await _db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Id == replacement.Id)).ResolvedAt.Should().BeNull();
    }

    [Fact]
    public async Task VerifiedTrackerRecoveryFindsHistoricalUnicodeClientAliasWithoutClearingNewerFailure()
    {
        const string canonical = "qBit-É", alias = "qBit-é", other = "qBit-è";
        var torrent = new TorrentInfo { Hash = "present", ClientInstanceId = canonical, AddedOn = 1, State = "uploading", Category = "movies", IsPrivate = true, RatioLimit = -1, SeedingTimeLimit = -1 };
        var unverified = new TorrentInfo { Hash = "unverified", ClientInstanceId = canonical, AddedOn = 1, State = "uploading", Category = "movies", IsPrivate = true, RatioLimit = -1, SeedingTimeLimit = -1 };
        var client = Client(canonical, true, torrent, unverified);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.0.0");
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string hash, CancellationToken _) => hash == torrent.Hash ? [new() { Url = "https://tracker.example/announce", Status = 2 }] : []);
        _config.TorrentClients[canonical].Trackers = [new() { Uri = "https://tracker.example", Protection = new() { MinimumSeedHours = 48 } }];
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        using var inspection = new ServiceCollection().AddSingleton(_db).AddSingleton<Torrentarr.Core.Services.ISeedingService>(seeding).BuildServiceProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object, inspection.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton(automation).AddSingleton(_registry.Object).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var reporter = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, _config);
        using var monitor = new OperationalIssueMonitor(scopes, reporter, _config, NullLogger<OperationalIssueMonitor>.Instance);
        var old = DateTime.UtcNow.AddMinutes(-1);
        _db.OperationalIssues.AddRange(new() { Code = "automation.tracker", Category = "automation", ClientInstance = alias, SubjectType = "torrent", SubjectId = torrent.Hash, FirstObserved = old, LastObserved = old },
            new() { Code = "automation.tracker", Category = "automation", ClientInstance = other, SubjectType = "torrent", SubjectId = torrent.Hash, FirstObserved = old, LastObserved = old });
        var group = new[] { (Client: alias, Hash: torrent.Hash), (Client: canonical, Hash: unverified.Hash) }
            .Select(item => new Torrentarr.Infrastructure.Database.Models.OperationalIssue
            {
                Code = "automation.tracker-accounting",
                Category = "automation",
                ClientInstance = item.Client,
                SubjectType = "tracker",
                SubjectId = "tracker.example",
                FirstObserved = old,
                LastObserved = old,
                EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new Torrentarr.Core.Services.IssueEvidence(AffectedTorrents: 1, TorrentHashes: [item.Hash]))
            }).ToArray();
        _db.OperationalIssues.AddRange(group);
        await _db.SaveChangesAsync();
        await automation.InspectProtectionAsync(default);
        automation.HasObservedFullInventory(canonical).Should().BeTrue();
        automation.VerifiedTrackerRecovery(group[0]).Should().NotBeNull();
        automation.VerifiedTrackerRecovery(group[1]).Should().BeNull();
        var started = automation.LastInventoryStartedAt(canonical).UtcDateTime;
        started.Should().BeAfter(old);
        _db.OperationalIssues.Add(new() { Code = "automation.tracker", Category = "automation", ClientInstance = canonical, SubjectType = "torrent", SubjectId = torrent.Hash, FirstObserved = old, LastObserved = started });
        await _db.SaveChangesAsync();
        await monitor.InspectAsync(default);
        var rows = await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == "automation.tracker").ToListAsync();
        rows.Single(i => i.ClientInstance == alias).Resolution.Should().Contain("Verified a working tracker");
        rows.Single(i => i.ClientInstance == canonical).ResolvedAt.Should().BeNull();
        rows.Single(i => i.ClientInstance == other).ResolvedAt.Should().BeNull();
        (await _db.OperationalIssues.AsNoTracking().Where(i => i.Code == "automation.tracker-accounting").ToListAsync()).Should().HaveCount(2).And.OnlyContain(i => i.ResolvedAt == null);
    }

    [Theory]
    [InlineData("2001:db8::1", true)]
    [InlineData("2001:db8::2", false)]
    public async Task HistoricalIpv6TrackerIssueRequiresExactHost(string subject, bool expected)
    {
        var torrent = new TorrentInfo { Hash = "present", ClientInstanceId = "one", AddedOn = 1, State = "uploading", Category = "movies", IsPrivate = true, RatioLimit = -1, SeedingTimeLimit = -1 };
        var client = Client("one", true, torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([
            new() { Url = "https://[2001:db8::1]/announce", Status = 2 }
        ]);
        _config.TorrentClients["one"].Trackers = [new() { Uri = "tracker.example", Aliases = ["[2001:db8::1]"], Protection = new() { MinimumSeedHours = 48 } }];
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<Torrentarr.Core.Services.ISeedingService>(seeding).BuildServiceProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        var issue = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = "automation.tracker-accounting",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = subject,
            LastObserved = DateTime.UtcNow.AddSeconds(-1),
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new Torrentarr.Core.Services.IssueEvidence(AffectedTorrents: 1, TorrentHashes: [torrent.Hash]))
        };
        await automation.InspectProtectionAsync(default);
        automation.VerifiedTrackerRecovery(issue).HasValue.Should().Be(expected);
    }

    [Theory]
    [InlineData(false, "alternate.example", false)]
    [InlineData(true, "alternate.example", true)]
    [InlineData(true, "sub.alternate.example", false)]
    [InlineData(true, "sub.tracker.example", true)]
    public async Task HistoricalTrackerIssueRecoveryRequiresAnExplicitAlternateRule(bool configured, string healthyHost, bool expected)
    {
        var torrent = new TorrentInfo { Hash = "present", ClientInstanceId = "one", AddedOn = 1, State = "uploading", Category = "movies", IsPrivate = true, RatioLimit = -1, SeedingTimeLimit = -1 };
        var client = Client("one", true, torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([
            new() { Url = "https://tracker.example/announce", Status = 4, Msg = "Connection timed out" },
            new() { Url = $"https://{healthyHost}/announce", Status = 2 }
        ]);
        _config.TorrentClients["one"].Trackers = [new() { Uri = "tracker.example", Aliases = configured ? ["alternate.example"] : [], Protection = new() { MinimumSeedHours = 48 } }];
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<Torrentarr.Core.Services.ISeedingService>(seeding).BuildServiceProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        var issue = new Torrentarr.Infrastructure.Database.Models.OperationalIssue
        {
            Code = "automation.tracker-accounting",
            ClientInstance = "one",
            SubjectType = "tracker",
            SubjectId = "tracker.example",
            LastObserved = DateTime.UtcNow.AddSeconds(-1),
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new Torrentarr.Core.Services.IssueEvidence(AffectedTorrents: 1, TorrentHashes: [torrent.Hash]))
        };
        await automation.InspectProtectionAsync(default);
        automation.VerifiedTrackerRecovery(issue).HasValue.Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProtectionVerificationRejectsSupersededInventory(bool replaceClient)
    {
        var torrent = new TorrentInfo { Hash = "present", ClientInstanceId = "one", AddedOn = 1, State = "uploading", Category = "movies", IsPrivate = true, RatioLimit = -1, SeedingTimeLimit = -1 };
        var client = Client("one", true, torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        _config.TorrentClients["one"].Trackers = [new() { Uri = "https://tracker.example", Protection = new() { MinimumSeedHours = 48 } }];
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<Torrentarr.Core.Services.ISeedingService>(seeding).BuildServiceProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        var issue = new Torrentarr.Infrastructure.Database.Models.OperationalIssue { ClientInstance = "one", SubjectType = "torrent", SubjectId = "present", LastObserved = DateTime.UtcNow.AddSeconds(-1) };
        await automation.InspectProtectionAsync(default);
        automation.LastInventoryStartedAt("one").Should().NotBe(default);
        automation.VerifiedDispositionAt(issue, [torrent.Hash]).Should().NotBeNull();
        automation.VerifiedTrackerRecovery(issue).Should().NotBeNull();
        automation.GetStatus().Inspections.Single().LastSucceededAt.Should().NotBeNull();
        automation.GetStatus().Protection.Should().NotBeEmpty();

        client.Invocations.Clear();
        if (replaceClient)
        {
            var trackers = _config.TorrentClients["one"].Trackers;
            client = Client("one", true, torrent);
            _config.TorrentClients["one"].Trackers = trackers;
            client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        }
        else _config.Apply(_config, _config.Revision + 1);
        automation.LastInventoryStartedAt("one").Should().Be(default);
        automation.HasObservedFullInventory("one").Should().BeFalse();
        automation.VerifiedDispositionAt(issue, [torrent.Hash]).Should().BeNull();
        automation.VerifiedTrackerRecovery(issue).Should().BeNull();
        automation.GetStatus().Inspections.Single().LastSucceededAt.Should().BeNull();
        automation.GetStatus().Protection.Should().BeEmpty();
        await automation.InspectProtectionAsync(default);
        client.Verify(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()), Times.Once());
        automation.VerifiedDispositionAt(issue, [torrent.Hash]).Should().NotBeNull();
        automation.VerifiedTrackerRecovery(issue).Should().NotBeNull();
        automation.GetStatus().Protection.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProtectionFailureBackoffDoesNotBelongToReplacementConfigOrClient(bool replaceClient)
    {
        var client = Client("one", true);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("fixture unavailable"));
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<Torrentarr.Core.Services.ISeedingService>(seeding).BuildServiceProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        await automation.InspectProtectionAsync(default);
        automation.GetStatus().Inspections.Single().ConsecutiveFailures.Should().Be(1);
        if (replaceClient) client = Client("one", true);
        else
        {
            _config.Apply(_config, _config.Revision + 1);
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        }
        client.Invocations.Clear();
        automation.GetStatus().Inspections.Single().ConsecutiveFailures.Should().Be(0);
        automation.GetStatus().Inspections.Single().LastError.Should().BeNull();
        await automation.InspectProtectionAsync(default);
        client.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once());
        automation.GetStatus().Inspections.Single().LastSucceededAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData("current", true)]
    [InlineData("previous", false)]
    public async Task VerifiedManagedPauseRequiresObservedEndpoint(string savedEndpoint, bool verified)
    {
        var torrent = new TorrentInfo
        {
            Hash = "owned",
            ClientInstanceId = "one",
            EndpointBinding = new string('A', 64),
            AddedOn = 1,
            State = "stoppedDL",
            Category = "movies",
            AmountLeft = 1,
            IsPrivate = false
        };
        var client = Client("one", false, torrent);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "one", FreeSpacePaused = true, TorrentAddedOn = 1 });
        await _db.SaveChangesAsync();
        MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(torrent), new PauseAttribution { Owned = true, AddedOn = 1, EndpointBinding = savedEndpoint == "current" ? new string('A', 64) : new string('B', 64) });
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, _db, _config, _registry.Object);
        using var services = new ServiceCollection().AddSingleton(_db).AddSingleton<Torrentarr.Core.Services.ISeedingService>(seeding).BuildServiceProvider();
        using var automation = new TorrentAutomationService(_config, _registry.Object, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        var issue = new Torrentarr.Infrastructure.Database.Models.OperationalIssue { ClientInstance = "one", SubjectId = torrent.Hash, LastObserved = DateTime.UtcNow.AddSeconds(-1) };
        await automation.InspectProtectionAsync(default);
        (automation.VerifiedManagedPause(issue, _db) != null).Should().Be(verified);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedSubcategory_ResumesAfterSpaceRecovers(bool tags)
    {
        var torrent = new TorrentInfo { Hash = "child", Category = "movies/4k", State = "pausedDL", Tags = "qBitrr-free_space_paused", AmountLeft = 89 };
        var client = Client("one", tags, torrent);
        _config.TorrentClients["one"].ManagedCategories = ["movies"];
        _config.TorrentClients["one"].MatchSubcategories = true;
        if (!tags) { _db.TorrentLibrary.Add(new() { Hash = "child", QbitInstance = "one", FreeSpacePaused = true }); await _db.SaveChangesAsync(); }
        SetLimit("10");
        var service = new SharedDiskService(_config, _registry.Object, _db, "other");
        (await service.ProcessAsync(new HashSet<string> { "movies" })).Resumed.Should().Be(1);
        client.Verify(c => c.ResumeTorrentAsync("child", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CategoryOwnedByAnotherClient_IsNotAutomaticallyResumed()
    {
        Client("owner", true);
        var other = Client("other", true, new TorrentInfo { Hash = "foreign", Category = "movies", State = "pausedDL", Tags = "qBitrr-free_space_paused", AmountLeft = 1 });
        _config.TorrentClients["other"].ManagedCategories = [];
        var result = await Service().ProcessAsync(new HashSet<string> { "movies" });
        result.Resumed.Should().Be(0);
        other.Verify(c => c.ResumeTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    public void Dispose() => _db.Dispose();
}

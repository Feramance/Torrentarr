using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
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

public class ActiveWorkerSearchTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerStartupDistinguishesConfigurationDeferralFromActualFailure(bool busy)
    {
        using var api = new ArrSyncStub();
        api.Responses["queue"] = """{"page":1,"pageSize":1,"totalRecords":0,"records":[]}""";
        using var registry = CreateFakeRegistry();
        var instance = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            URI = api.Url,
            RssSyncTimer = 0,
            RefreshDownloadsTimer = 0,
            Search = new() { UseTempForMissing = true }
        };
        var reloader = new Mock<IConfigReloader>();
        var attempts = 0;
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reloader.Setup(r => r.ReloadConfig()).Returns(() =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                if (busy) return false;
                throw new IOException("Fixture startup failure");
            }
            retried.TrySetResult();
            return true;
        });
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct));
        var reporter = new ActivityLogger<ArrWorkerService>(busy ? LogLevel.Warning : LogLevel.Error);
        using var harness = new Harness(instance, skipSync: false, reloader: reloader.Object, registry: registry);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var worker = new ArrWorkerService(reporter, config, instance, new WorkerContext { InstanceName = "Radarr" },
            harness.Provider, registry, connectivity.Object, new SearchYearCursor(), harness.Metrics);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await worker.StartAsync(deadline.Token);
            await retried.Task.WaitAsync(deadline.Token);
        }
        finally { await worker.StopAsync(deadline.Token); }
        if (busy) reporter.Messages.Should().NotContain(m => m.StartsWith("Worker initialization ", StringComparison.Ordinal));
        else reporter.Messages.Should().Contain(m => m.StartsWith("Worker initialization failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SearchOnlyWorkerRetriesStartupProfileResetBeforeSearchAfterConfigurationDeferral()
    {
        using var api = new ArrSyncStub();
        api.Responses["queue"] = """{"page":1,"pageSize":1,"totalRecords":0,"records":[]}""";
        api.Responses["movie/41"] = """{"id":41,"tmdbId":41,"title":"Fixture","qualityProfileId":7}""";
        api.Responses["qualityprofile"] = """[{"id":7,"name":"Main"},{"id":99,"name":"Temp"}]""";
        api.Responses["movie"] = """[{"id":41,"tmdbId":41,"title":"Fixture","monitored":true,"year":2000,"qualityProfileId":7,"hasFile":false}]""";
        var instance = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            URI = api.Url,
            SearchOnly = true,
            RssSyncTimer = 0,
            RefreshDownloadsTimer = 0,
            Search = new()
            {
                SearchMissing = true,
                UseTempForMissing = true,
                ForceResetTempProfiles = true,
                TempProfileResetTimeoutMinutes = 0,
                QualityProfileMappings = new() { ["Main"] = "Temp" }
            }
        };
        var reloader = new Mock<IConfigReloader>();
        var attempts = 0;
        reloader.Setup(r => r.ReloadConfig()).Returns(() => Interlocked.Increment(ref attempts) > 1);
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct));
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, useProfileSwitcher: true);
        harness.Db.Movies.Add(new MoviesFilesModel
        {
            EntryId = 41,
            ArrId = 41,
            TmdbId = 41,
            ArrInstance = "Radarr",
            OriginalProfileId = 7,
            CurrentProfileId = 99,
            QualityProfileId = 99,
            ProfileRecoveryBinding = QualityProfileSwitcherService.BindingPrefix(instance) + "41"
        });
        await harness.Db.SaveChangesAsync();
        var searched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                searched.TrySetResult(harness.Db.Movies.AsNoTracking().Single(m => m.ArrId == 41).OriginalProfileId == null);
                return new SearchResult { LoopCompleted = false };
            });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await harness.Worker.StartAsync(deadline.Token);
            (await searched.Task.WaitAsync(deadline.Token)).Should().BeTrue("the startup profile reset must run before search, despite the deferred initialization");
        }
        finally { await harness.Worker.StopAsync(deadline.Token); }
    }

    [Fact]
    public async Task SearchOnlyWorkerReadsLocalArrAndSearchesWithoutConnectivityGate()
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = $"http://127.0.0.1:{port}",
            Category = "movies",
            SearchOnly = true,
            RssSyncTimer = 0,
            RefreshDownloadsTimer = 0,
            Search = new() { SearchMissing = true }
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reads = new System.Collections.Concurrent.ConcurrentBag<string>();
        var server = Respond();
        using var harness = new Harness(instance, skipSync: false);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients.Clear();
        var probe = new Mock<IConnectivityService>();
        probe.Setup(p => p.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var searched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                searched.TrySetResult();
                return new SearchResult { LoopCompleted = false };
            });
        using var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, instance,
            new WorkerContext { InstanceName = "Radarr" }, harness.Provider, manager, probe.Object, new SearchYearCursor(), harness.Metrics);
        try
        {
            await worker.StartAsync(deadline.Token);
            await searched.Task.WaitAsync(deadline.Token);
            reads.Should().Contain("/api/v3/movie").And.Contain("/api/v3/qualityprofile");
            manager.GetAllClients().Should().BeEmpty();
            probe.Verify(p => p.IsConnectedAsync(It.IsAny<CancellationToken>()), Times.Never);
            Mock.Get(harness.Provider.GetRequiredService<ITorrentProcessor>()).VerifyNoOtherCalls();
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            deadline.Cancel();
            await server;
        }

        async Task Respond()
        {
            try
            {
                while (!deadline.IsCancellationRequested)
                {
                    var request = await listener.GetContextAsync().WaitAsync(deadline.Token);
                    var path = request.Request.Url!.AbsolutePath;
                    reads.Add(path);
                    request.Response.ContentType = "application/json";
                    request.Response.Close(System.Text.Encoding.UTF8.GetBytes(path == "/api/v3/queue" ? """{"page":1,"pageSize":1,"totalRecords":0,"records":[]}""" : "[]"), true);
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchOnlyResolvesOnlyItsPreviousTorrentIssue(bool searchOnly)
    {
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            URI = "http://fixture",
            Category = "movies",
            SearchOnly = searchOnly,
            RssSyncTimer = 0,
            RefreshDownloadsTimer = 0
        };
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>()))
            .Returns((string name, long _) => name);
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, useIssueReporter: true);
        var reporter = harness.Provider.GetRequiredService<IOperationalIssueReporter>();
        foreach (var (arr, loop) in new[] { ("Radarr", "torrent"), ("Radarr", "search"), ("Sonarr", "torrent") })
            await reporter.ReportAsync(new("worker." + loop, "system", "Cycle failed", "Impact", "Remediation",
                ArrInstance: arr, SubjectType: "loop", SubjectId: loop, Target: "processes"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        reloader.Setup(r => r.WaitForChangeAsync(0, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan _, CancellationToken ct) =>
            {
                timeout.Cancel();
                return Task.FromCanceled(ct);
            });
        var method = typeof(ArrWorkerService).GetMethod("RunTorrentLoopAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await ((Task)method.Invoke(harness.Worker, [timeout.Token])!).WaitAsync(TimeSpan.FromSeconds(10));
        reloader.Verify(r => r.WaitForChangeAsync(0, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Once);

        var issues = await harness.Db.OperationalIssues.AsNoTracking().ToListAsync();
        issues.Should().HaveCount(3);
        var torrentIssue = issues.Single(i => i.ArrInstance == "Radarr" && i.Code == "worker.torrent");
        torrentIssue.ResolvedAt.HasValue.Should().Be(searchOnly);
        torrentIssue.Resolution.Should().Be(searchOnly ? "Torrent processing disabled by search-only mode" : null);
        issues.Where(i => i.ArrInstance != "Radarr" || i.Code != "worker.torrent").Should().OnlyContain(i => i.ResolvedAt == null);
        harness.Metrics.Torrent.LastSuccess.Should().BeNull();
    }

    [Fact]
    public async Task SearchOnlyRetriesRetirementDroppedAtReporterCapacityWithoutMarkingASuccess()
    {
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            URI = "http://fixture",
            Category = "movies",
            SearchOnly = true,
            RssSyncTimer = 0,
            RefreshDownloadsTimer = 0
        };
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>()))
            .Returns((string name, long _) => name);
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, useIssueReporter: true);
        var reporter = (OperationalIssueReporter)harness.Provider.GetRequiredService<IOperationalIssueReporter>();
        foreach (var (arr, loop) in new[] { ("Radarr", "torrent"), ("Radarr", "search"), ("Sonarr", "torrent") })
            await reporter.ReportAsync(new("worker." + loop, "system", "Cycle failed", "Impact", "Remediation",
                ArrInstance: arr, SubjectType: "loop", SubjectId: loop, Target: "processes"));
        for (var n = 0; n < 100; n++)
            reporter.QueueDatabaseIssue(new("fixture.backlog", "system", "Fixture backlog", "Impact", "Remediation",
                ArrInstance: "Radarr", SubjectType: "fixture", SubjectId: n.ToString()), resolved: false);
        reporter.Pending.Should().HaveCount(100);

        var previousSuccess = DateTimeOffset.UtcNow.AddMinutes(-10);
        harness.Metrics.Torrent = new("Idle", previousSuccess, LastSuccess: previousSuccess);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var samples = new List<DateTime?>();
        reloader.Setup(r => r.WaitForChangeAsync(0, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async (long _, TimeSpan _, CancellationToken ct) =>
            {
                var torrentIssue = await harness.Db.OperationalIssues.AsNoTracking().SingleAsync(
                    issue => issue.ArrInstance == "Radarr" && issue.Code == "worker.torrent", ct);
                samples.Add(torrentIssue.ResolvedAt);
                if (samples.Count == 3) timeout.Cancel();
            });
        var method = typeof(ArrWorkerService).GetMethod("RunTorrentLoopAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await ((Task)method.Invoke(harness.Worker, [timeout.Token])!).WaitAsync(TimeSpan.FromSeconds(15));

        samples.Should().HaveCount(3);
        samples[0].Should().BeNull("the first resolution was dropped by the real saturated reporter");
        samples[1].Should().NotBeNull("the next search-only cycle retries after the reporter flushes");
        samples[2].Should().Be(samples[1], "repeating retirement does not rewrite a closed issue");
        var issues = await harness.Db.OperationalIssues.AsNoTracking().ToListAsync();
        issues.Should().HaveCount(103);
        issues.Where(i => i.ArrInstance != "Radarr" || i.Code != "worker.torrent").Should().OnlyContain(i => i.ResolvedAt == null);
        (await harness.Db.OperationalRepairAttempts.CountAsync()).Should().Be(1);
        harness.Metrics.Torrent.LastSuccess.Should().Be(previousSuccess);
    }

    [Fact]
    public async Task UnavailableTorrentCycle_WaitsWithoutAdvancingLastSuccess()
    {
        var instance = new ArrInstanceConfig { Managed = true, URI = "http://fixture", Category = "movies", RssSyncTimer = 0, RefreshDownloadsTimer = 0 };
        var reloader = new Mock<IConfigReloader>(); reloader.Setup(r => r.ReloadConfig()).Returns(true);
        using var harness = new Harness(instance, skipSync: false, reloader: reloader.Object);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["missing"] = new() { Type = "fake", Host = "fixture" };
        Mock.Get(harness.Provider.GetRequiredService<ITorrentProcessor>())
            .Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TorrentProcessingUnavailableException("Client unavailable"));
        var client = new Mock<Torrentarr.Core.Interfaces.ITorrentClient>();
        client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var factory = new Mock<Torrentarr.Core.Interfaces.ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(client.Object);
        using var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
        var connectivity = new Mock<IConnectivityService>(); connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, instance,
            new WorkerContext { InstanceName = "Radarr" }, harness.Provider, manager, connectivity.Object, new SearchYearCursor(), harness.Metrics);
        foreach (var field in new[] { "_initialized", "_qbitSetupComplete" })
            typeof(ArrWorkerService).GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(worker, true);
        var previous = DateTimeOffset.UtcNow.AddHours(-1);
        harness.Metrics.Torrent = new("Sleeping", previous, LastSuccess: previous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        reloader.Setup(r => r.WaitForChangeAsync(0, TimeSpan.FromSeconds(5), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan _, CancellationToken ct) =>
            {
                harness.Metrics.Torrent.Phase.Should().Be("Waiting for client");
                harness.Metrics.Torrent.LastSuccess.Should().Be(previous);
                timeout.Cancel();
                return Task.FromCanceled(ct);
            });
        var method = typeof(ArrWorkerService).GetMethod("RunTorrentLoopAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await FluentActions.Awaiting(() => (Task)method.Invoke(worker, [timeout.Token])!).Should().ThrowAsync<OperationCanceledException>();
        reloader.Verify(r => r.WaitForChangeAsync(0, TimeSpan.FromSeconds(5), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task TorrentSleep_WakesOnRecoveryWithoutConfigurationChange()
    {
        var client = new Mock<Torrentarr.Core.Interfaces.ITorrentClient>();
        client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.3");
        var factory = new Mock<Torrentarr.Core.Interfaces.ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(client.Object);
        using var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
        var reloader = new Mock<IConfigReloader>();
        var instance = new ArrInstanceConfig();
        using var harness = new Harness(instance, reloader: reloader.Object);
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance,
            harness.Provider.GetRequiredService<TorrentarrConfig>(), instance,
            new WorkerContext { InstanceName = "Radarr" }, harness.Provider, manager,
            Mock.Of<IConnectivityService>(), new SearchYearCursor(), harness.Metrics);
        reloader.Setup(r => r.WaitForChangeAsync(0, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async (long _, TimeSpan delay, CancellationToken ct) =>
            {
                delay.Should().Be(TimeSpan.FromSeconds(5));
                await manager.InitializeAsync("one", new TorrentClientInstanceConfig { Type = "fake", Host = "fixture" }, ct);
            });
        var method = typeof(ArrWorkerService).GetMethod("SleepLoopAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await ((Task)method.Invoke(worker, ["Torrent", "Sleeping", TimeSpan.FromHours(1), timeout.Token, 0L])!).WaitAsync(timeout.Token);
        manager.IsConnected("one").Should().BeTrue();
        reloader.Verify(r => r.WaitForChangeAsync(0, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchDispatchReleasesCommittedTrackingButPreservesPendingChanges(bool pending)
    {
        var instance = new ArrInstanceConfig { Search = new SearchConfig { SearchMissing = true } };
        using var harness = new Harness(instance, sqlite: true);
        var movie = new MoviesFilesModel { ArrInstance = "Radarr", ArrId = 1, Title = "original" };
        harness.Db.Movies.Add(movie);
        await harness.Db.SaveChangesAsync();
        if (pending) movie.Title = "pending";
        harness.Media.Setup(m => m.SearchMissingMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var tracked = harness.Db.ChangeTracker.Entries<MoviesFilesModel>().ToArray();
                if (pending)
                {
                    tracked.Should().ContainSingle();
                    tracked[0].State.Should().Be(EntityState.Modified);
                    tracked[0].Entity.Title.Should().Be("pending");
                }
                else tracked.Should().BeEmpty();
                return new SearchResult { LoopCompleted = true };
            });
        await harness.Worker.ProcessSearchAsync(default);
        harness.Media.Verify(m => m.SearchMissingMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(3600, 60, 60)]
    [InlineData(20, 300, 300)]
    [InlineData(600, 120, 120)]
    [InlineData(5, 0, 5)]
    public async Task SearchTiming_UsesConfiguredIntervalsAndReusesCatalog(int refreshSeconds, int searchSeconds, int tickSeconds)
    {
        var instance = new ArrInstanceConfig { Search = new SearchConfig { SearchRequestsEvery = searchSeconds } };
        using var harness = new Harness(instance);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.Settings.LoopSleepTimer = refreshSeconds;
        var clock = new TestClock(); harness.Worker.Clock = clock;
        harness.Media.Setup(m => m.SearchMissingMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = false });
        harness.Worker.SearchTickSeconds.Should().Be(tickSeconds);
        harness.Worker.CatalogSyncDue.Should().BeTrue();
        await harness.Worker.ProcessSearchAsync(default);
        harness.Worker.CatalogSyncDue.Should().BeFalse();
        harness.Worker.SearchLoopDelay.Should().Be(TimeSpan.FromSeconds(Math.Min(refreshSeconds, Math.Max(5, searchSeconds))));
        clock.Now += TimeSpan.FromSeconds(Math.Max(5, searchSeconds));
        await harness.Worker.ProcessSearchAsync(default);
        harness.Media.Verify(m => m.SearchMissingMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        clock.Now += TimeSpan.FromSeconds(refreshSeconds);
        harness.Worker.CatalogSyncDue.Should().BeTrue();
        await harness.Worker.ProcessSearchAsync(default);
        harness.Worker.CatalogSyncDue.Should().BeFalse();
        config.Apply(config, config.Revision + 1);
        harness.Worker.CatalogSyncDue.Should().BeTrue();
        instance.Search.SearchRequestsEvery = 7;
        harness.Worker.SearchTickSeconds.Should().Be(7);
    }

    [Theory]
    [InlineData(0, 0, 300)]
    [InlineData(0, 10, 300)]
    [InlineData(10, 0, 300)]
    [InlineData(10, 20, 30)]
    public void LidarrMetadataRetriesFasterOnlyWhileVerifiedRepairsAreProgressing(int recovered, int pending, int seconds)
    {
        ArrWorkerService.LidarrMetadataRetryInterval(recovered, pending).Should().Be(TimeSpan.FromSeconds(seconds));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LidarrMetadataRecoveryIsIndependentOfSearchCapacity(bool capacityUnavailable)
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":2,"percentOfTracks":50}}]""";
        api.Responses["trackfile"] = "[]";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":false,"trackFileId":0}]""";
        var instance = new ArrInstanceConfig
        {
            Type = "lidarr",
            URI = api.Url,
            Category = "music",
            Search = new SearchConfig { SearchMissing = false, SearchRequestsEvery = 3600 }
        };
        using var harness = new Harness(instance, sqlite: true, skipSync: false);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.Settings.LoopSleepTimer = 7200;
        var clock = new TestClock(); harness.Worker.Clock = clock;
        await harness.Worker.ProcessSearchAsync(default);
        (await harness.Db.Albums.AsNoTracking().SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        api.Responses["album"] = "not-json";
        api.Responses["album/1"] = """{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100},"artist":{"id":1,"qualityProfileId":1}}""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        if (capacityUnavailable)
        {
            harness.Db.OperationalIssues.Add(new() { Code = "search.capacity", ArrInstance = "Radarr", SubjectType = "service" });
            await harness.Db.SaveChangesAsync();
            harness.Executor.Setup(e => e.GetActiveCommandCountAsync("Radarr", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("capacity unavailable"));
        }
        clock.Now += TimeSpan.FromMinutes(4);
        await harness.Worker.ProcessSearchAsync(default);
        (await harness.Db.Albums.AsNoTracking().SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable);
        clock.Now += TimeSpan.FromMinutes(1);
        var result = await harness.Worker.ProcessSearchAsync(default, null);
        (await harness.Db.Albums.AsNoTracking().SingleAsync()).Reason.Should().Be(SonarrSearchScope.FileMetadataUnavailable,
            "search scheduling must not own metadata recovery");
        (await harness.Worker.RefreshLidarrMetadataAsync(default)).Should().BeTrue();
        (await harness.Db.Albums.AsNoTracking().SingleAsync()).Reason.Should().Be("None");
        var track = await harness.Db.Tracks.AsNoTracking().SingleAsync();
        track.HasFile.Should().BeTrue();
        track.TrackFileId.Should().Be(71);
        if (capacityUnavailable) result!.CapacityUnavailable.Should().BeTrue();
        harness.Media.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpgradeOnly_IsNotDisabledByMissingSearchFlag(bool exclusive)
    {
        var instance = new ArrInstanceConfig { Search = new SearchConfig { SearchMissing = false, DoUpgradeSearch = exclusive, QualityUnmetSearch = !exclusive } };
        using var harness = new Harness(instance);
        harness.Media.Setup(m => m.SearchQualityUpgradesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = true });
        await harness.Worker.ProcessSearchAsync(default);
        harness.Media.Verify(m => m.SearchQualityUpgradesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ConflictingSpecialCategory_PreservesCatalogButHoldsNormalSearch(bool searchOnly, bool dispatch)
    {
        var instance = new ArrInstanceConfig { Category = "ordinary", SearchOnly = searchOnly, Search = new() { SearchMissing = true } };
        using var harness = new Harness(instance);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.Settings.FailedCategory = "ordinary";
        harness.Media.Setup(m => m.SearchMissingMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = false });
        await harness.Worker.ProcessSearchAsync(default);
        harness.Worker.CatalogSyncDue.Should().BeFalse();
        harness.Media.Verify(m => m.SearchMissingMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            dispatch ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task MissingSearchErrorDoesNotDispatchAdditiveUpgrade()
    {
        var instance = new ArrInstanceConfig { Search = new SearchConfig { QualityUnmetSearch = true } };
        using var harness = new Harness(instance);
        harness.Media.Setup(m => m.SearchMissingMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { Errors = ["command acknowledgement unknown"] });
        var result = await harness.Worker.ProcessSearchAsync(default, null);
        result!.Errors.Should().Equal("command acknowledgement unknown");
        harness.Media.Verify(m => m.SearchQualityUpgradesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AdditiveResult_RetainsErrorsBudgetAndIdsWithoutCompletingPass()
    {
        var instance = new ArrInstanceConfig { Search = new SearchConfig { QualityUnmetSearch = true } };
        using var harness = new Harness(instance);
        harness.Media.Setup(m => m.SearchMissingMediaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { SearchesTriggered = 1, ItemsSearched = 1, SearchedIds = [1], LoopCompleted = true });
        harness.Media.Setup(m => m.SearchQualityUpgradesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { SearchesTriggered = 1, ItemsSearched = 1, SearchedIds = [2], Errors = ["save failed"], BudgetExhausted = true });
        var result = await harness.Worker.ProcessSearchAsync(default, null);
        result!.SearchesTriggered.Should().Be(2);
        result.SearchedIds.Should().Equal(1, 2);
        result.Errors.Should().Equal("save failed");
        result.BudgetExhausted.Should().BeTrue();
        result.LoopCompleted.Should().BeFalse();
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 3, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredSearch_PreservesMetricsAndSkipsAdditiveUpgrade(bool capacityUnavailable)
    {
        var config = new ArrInstanceConfig
        {
            Category = "movies",
            Search = new SearchConfig
            {
                SearchMissing = true,
                QualityUnmetSearch = true,
                SearchRequestsEvery = 3600
            }
        };
        using var harness = new Harness(config);
        var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", deadline, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult
            {
                SearchesTriggered = 2,
                ItemsSearched = 2,
                BudgetExhausted = !capacityUnavailable,
                CapacityUnavailable = capacityUnavailable
            });
        await harness.Worker.ProcessSearchAsync(CancellationToken.None, deadline);
        harness.Metrics.SearchSummary.Should().Contain("2 searches triggered");
        harness.Media.Verify(m => m.SearchQualityUpgradesAsync(It.IsAny<string>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.Db.SearchActivity.Should().ContainSingle();
    }

    [Theory]
    [InlineData("sonarr", false)]
    [InlineData("sonarr", true)]
    [InlineData("radarr", false)]
    [InlineData("radarr", true)]
    [InlineData("lidarr", false)]
    [InlineData("lidarr", true)]
    [InlineData("readarr", false)]
    [InlineData("readarr", true)]
    public async Task ReplacementRetries_RunOnWorkerCycle_WhenScheduledSearchIsDisabled(string type, bool processingOnly)
    {
        var config = new ArrInstanceConfig
        {
            Type = type,
            Category = "media",
            ReSearch = true,
            ProcessingOnly = processingOnly,
            Search = new SearchConfig { SearchMissing = false }
        };
        using var harness = new Harness(config, sqlite: true);
        harness.Db.SonarrSearchRetries.Add(new()
        {
            ArrInstance = "Radarr",
            DownloadId = "ABC",
            Server = ArrActivityTracking.ServerKey(config),
            OwnerCategory = config.Category,
            CandidatesJson = """[{"ArrId":1,"SeriesId":7,"Reason":"Retry","Type":"Episode"}]"""
        });
        await harness.Db.SaveChangesAsync();
        harness.Executor.Setup(e => e.ExecuteSearchesAsync("Radarr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = true, SearchesTriggered = 1 });

        await harness.Worker.ProcessSearchAsync(CancellationToken.None);

        harness.Executor.Verify(e => e.ExecuteSearchesAsync("Radarr",
            It.Is<IEnumerable<SearchCandidate>>(c => c.Single().ArrId == 1), It.IsAny<CancellationToken>()), Times.Once);
        harness.Db.SonarrSearchRetries.Should().BeEmpty();
        harness.Media.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, false, 1, 0)]
    [InlineData(true, false, 0, 1)]
    [InlineData(false, true, 1, 1)]
    public async Task Search_RunsExclusiveOrAdditiveModes_AndPersistsAcrossRestart(bool exclusive, bool additive, int missingCalls, int upgradeCalls)
    {
        var config = new ArrInstanceConfig
        {
            Category = "movies",
            Search = new SearchConfig
            {
                SearchMissing = true,
                DoUpgradeSearch = exclusive,
                QualityUnmetSearch = additive,
                SearchRequestsEvery = 3600
            }
        };
        using var harness = new Harness(config);
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { SearchesTriggered = 2, ItemsSearched = 3 });
        harness.Media.Setup(m => m.SearchQualityUpgradesAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { SearchesTriggered = 1, ItemsSearched = 1 });
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()), Times.Exactly(missingCalls));
        harness.Media.Verify(m => m.SearchQualityUpgradesAsync("movies", It.IsAny<CancellationToken>()), Times.Exactly(upgradeCalls));
        var metrics = new WorkerRuntimeMetrics();
        using var log = new Serilog.LoggerConfiguration().CreateLogger();
        await ArrWorkerService.LoadSearchActivityAsync(harness.Provider, "Radarr", metrics, log, CancellationToken.None);
        metrics.SearchSummary.Should().Be(harness.Metrics.SearchSummary);
        metrics.SearchTimestamp.Should().Be(harness.Metrics.SearchTimestamp);
        metrics.MetricType.Should().Be("search");
        harness.Db.SearchActivity.Should().ContainSingle();
    }

    [Fact]
    public async Task AdditiveUpgrade_ResumesDeferredPhaseAcrossRestartWithFreshMissingScan()
    {
        var config = new ArrInstanceConfig
        {
            Category = "movies",
            Search = new() { SearchMissing = true, QualityUnmetSearch = true, SearchRequestsEvery = 5 }
        };
        using var harness = new Harness(config, sqlite: true);
        var clock = new TestClock();
        harness.Worker.Clock = clock;
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SearchResult { LoopCompleted = true });
        var upgrades = 0;
        harness.Media.Setup(m => m.SearchQualityUpgradesAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++upgrades == 1 ? new SearchResult { BudgetExhausted = true } : new SearchResult { LoopCompleted = true });
        await harness.Worker.ProcessSearchAsync(default);
        new SearchYearCursor().MissingPhaseCompleted(harness.Db, "Radarr").Should().BeTrue();
        using var restarted = harness.CreateWorker(config);
        restarted.Clock = clock;
        clock.Now += TimeSpan.FromSeconds(5);
        (await restarted.ProcessSearchAsync(default, null))!.SearchesTriggered.Should().Be(0);
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()), Times.Exactly(2));
        harness.Media.Verify(m => m.SearchQualityUpgradesAsync("movies", It.IsAny<CancellationToken>()), Times.Exactly(2));
        new SearchYearCursor().MissingPhaseCompleted(harness.Db, "Radarr").Should().BeFalse();
        clock.Now += TimeSpan.FromSeconds(5);
        await restarted.ProcessSearchAsync(default);
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task DeferredUpgrade_ProcessesNewMissingWorkInSameYearAfterRestart()
    {
        var config = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            Search = new()
            { SearchMissing = true, QualityUnmetSearch = true, SearchByYear = true, SearchRequestsEvery = 5 }
        };
        using var harness = new Harness(config, sqlite: true);
        var clock = new TestClock(); harness.Worker.Clock = clock;
        harness.Db.Movies.Add(new MoviesFilesModel { EntryId = 1, ArrId = 1, ArrInstance = "Radarr", Year = 2015, Monitored = true, HasFile = true, Searched = true });
        await harness.Db.SaveChangesAsync();
        var cursor = new SearchYearCursor();
        (await cursor.RefreshYearAsync(harness.Db, "Radarr", config, default)).Should().Be(2015);
        var accepted = new List<int>();
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var ids = await harness.Db.Movies.AsNoTracking().Where(m => !m.HasFile && !m.Searched)
                    .Select(m => m.ArrId).ToListAsync();
                accepted.AddRange(ids);
                await harness.Db.Movies.Where(m => ids.Contains(m.ArrId))
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.Searched, true));
                return new SearchResult { LoopCompleted = true, SearchesTriggered = ids.Count, ItemsSearched = ids.Count };
            });
        harness.Media.Setup(m => m.SearchQualityUpgradesAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SearchResult { BudgetExhausted = true });
        await harness.Worker.ProcessSearchAsync(default);
        cursor.MissingPhaseCompleted(harness.Db, "Radarr").Should().BeTrue();
        harness.Db.Movies.Add(new MoviesFilesModel { EntryId = 2, ArrId = 2, ArrInstance = "Radarr", Year = 2015, Monitored = true, HasFile = false });
        await harness.Db.SaveChangesAsync();
        using var restarted = harness.CreateWorker(config); restarted.Clock = clock;
        clock.Now += TimeSpan.FromSeconds(5);
        await restarted.ProcessSearchAsync(default);
        accepted.Should().Equal(new[] { 2 }, "new eligible work must not wait behind an indefinitely deferred upgrade");
        clock.Now += TimeSpan.FromSeconds(5);
        await restarted.ProcessSearchAsync(default);
        accepted.Should().Equal(new[] { 2 }, "persisted progress still prevents duplicate search submissions");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdditiveUpgrade_RefreshesRetiredYearBeforeResumingMissingCheckpoint(bool empty)
    {
        var config = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            Search = new()
            { SearchMissing = true, QualityUnmetSearch = true, SearchByYear = true, SearchRequestsEvery = 5 }
        };
        using var harness = new Harness(config, sqlite: true);
        var clock = new TestClock(); harness.Worker.Clock = clock;
        harness.Db.Movies.AddRange(new MoviesFilesModel { EntryId = 1, ArrInstance = "Radarr", Year = 2010, Monitored = true },
            new MoviesFilesModel { EntryId = 2, ArrInstance = "Radarr", Year = 2015, Monitored = true });
        await harness.Db.SaveChangesAsync();
        var cursor = new SearchYearCursor();
        (await cursor.RefreshYearAsync(harness.Db, "Radarr", config, default)).Should().Be(2010);
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await cursor.RefreshYearAsync(harness.Db, "Radarr", config, default);
                return new SearchResult { LoopCompleted = true };
            });
        harness.Media.Setup(m => m.SearchQualityUpgradesAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SearchResult { BudgetExhausted = true });
        await harness.Worker.ProcessSearchAsync(default);
        cursor.MissingPhaseCompleted(harness.Db, "Radarr").Should().BeTrue();
        await harness.Db.Movies.Where(m => m.Year == 2010 || empty).ExecuteDeleteAsync();
        using var restarted = harness.CreateWorker(config); restarted.Clock = clock;
        clock.Now += TimeSpan.FromSeconds(5);
        await restarted.ProcessSearchAsync(default);
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()), Times.Exactly(2));
        cursor.Peek(harness.Db, "Radarr").Should().Be(empty ? (int?)null : 2015);
    }

    [Fact]
    public async Task ProactiveHeldSearch_DoesNotPinYearTraversal()
    {
        var config = new ArrInstanceConfig { Type = "radarr", Category = "movies", Search = new() { SearchMissing = true, SearchByYear = true } };
        using var harness = new Harness(config, sqlite: true);
        var cursor = new SearchYearCursor();
        cursor.CurrentYear(harness.Db, "Radarr", config, [2010, 2015]).Should().Be(2010);
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = true, HeldSubmissions = 1 });
        await harness.Worker.ProcessSearchAsync(default);
        cursor.Peek(harness.Db, "Radarr").Should().Be(2015, "held proactive work must not block visiting disjoint years");
    }

    [Fact]
    public async Task DisabledSearch_DoesNotCallMedia_AndRequestTimeoutPropagates()
    {
        var config = new ArrInstanceConfig { Category = "movies", Search = new SearchConfig { SearchMissing = false } };
        using var harness = new Harness(config);
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        harness.Media.VerifyNoOtherCalls();
        config.Search.DoUpgradeSearch = true;
        harness.Media.Setup(m => m.SearchQualityUpgradesAsync("movies", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("request timeout"));
        await FluentActions.Awaiting(() => harness.Worker.ProcessSearchAsync(CancellationToken.None)).Should().ThrowAsync<TaskCanceledException>();
    }

    [Fact]
    public async Task CompletedLoop_PreservesFlagsUntilSearchDue_AndResetsOnlyThisInstance()
    {
        var config = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            Search = new SearchConfig
            {
                SearchMissing = true,
                SearchAgainOnSearchCompletion = true,
                SearchRequestsEvery = 3600
            }
        };
        using var harness = new Harness(config, sqlite: true);
        var clock = new TestClock();
        harness.Worker.Clock = clock;
        harness.Db.Movies.AddRange(new MoviesFilesModel { EntryId = 1, ArrInstance = "Radarr", Searched = true, Upgrade = true },
            new MoviesFilesModel { EntryId = 2, ArrInstance = "Other", Searched = true, Upgrade = true },
            new MoviesFilesModel { EntryId = 3, ArrInstance = "Radarr", Searched = false, Upgrade = true });
        await harness.Db.SaveChangesAsync();
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = true });
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()), Times.Once);
        harness.Db.ChangeTracker.Clear();
        (await harness.Db.Movies.SingleAsync(m => m.ArrInstance == "Radarr" && m.EntryId == 1)).Searched.Should().BeTrue();
        (await harness.Db.Movies.SingleAsync(m => m.ArrInstance == "Radarr" && m.EntryId == 1)).Upgrade.Should().BeTrue();
        using var restarted = harness.CreateWorker(config);
        restarted.Clock = clock;
        await restarted.ProcessSearchAsync(CancellationToken.None);
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()), Times.Once,
            "a restart within the interval must not dispatch another pass or consume its completion marker");
        harness.Db.ChangeTracker.Clear();
        (await harness.Db.Movies.SingleAsync(m => m.ArrInstance == "Radarr" && m.EntryId == 1)).Searched.Should().BeTrue();
        config.ProcessingOnly = true;
        config.Search.SearchRequestsEvery = 0;
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        config.ProcessingOnly = false;
        config.Search.SearchMissing = false;
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        harness.Db.ChangeTracker.Clear();
        (await harness.Db.Movies.SingleAsync(m => m.ArrInstance == "Radarr" && m.EntryId == 1)).Searched.Should().BeTrue();
        config.Search.SearchMissing = true;
        clock.Now += TimeSpan.FromSeconds(5);
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        harness.Db.ChangeTracker.Clear();
        var own = await harness.Db.Movies.SingleAsync(m => m.ArrInstance == "Radarr" && m.EntryId == 1);
        own.Searched.Should().BeFalse();
        own.Upgrade.Should().BeFalse();
        (await harness.Db.Movies.SingleAsync(m => m.ArrInstance == "Other")).Searched.Should().BeTrue();
        (await harness.Db.Movies.SingleAsync(m => m.ArrInstance == "Other")).Upgrade.Should().BeTrue();
        var unsearched = await harness.Db.Movies.SingleAsync(m => m.EntryId == 3);
        unsearched.Searched.Should().BeFalse();
        unsearched.Upgrade.Should().BeTrue();
    }

    [Fact]
    public async Task CompletedLoop_WithSuccessfulSync_PreservesProgressDuringThrottleAndRestart()
    {
        using var api = new ArrSyncStub();
        var config = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            URI = api.Url,
            Search = new SearchConfig { SearchMissing = true, SearchAgainOnSearchCompletion = true, SearchRequestsEvery = 3600 }
        };
        using var harness = new Harness(config, sqlite: true, skipSync: false);
        var calls = 0;
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (++calls > 1)
                    (await harness.Db.Movies.AsNoTracking().SingleAsync()).Searched.Should().BeTrue();
                await harness.Db.Movies.ExecuteUpdateAsync(s => s.SetProperty(m => m.Searched, true).SetProperty(m => m.Upgrade, true));
                harness.Db.ChangeTracker.Clear();
                return new SearchResult { LoopCompleted = true };
            });
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        await harness.Worker.ProcessSearchAsync(CancellationToken.None);
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()), Times.Once);
        harness.Db.ChangeTracker.Clear();
        (await harness.Db.Movies.SingleAsync()).Searched.Should().BeTrue();
        (await harness.Db.Movies.SingleAsync()).Upgrade.Should().BeTrue();
        using var restarted = harness.CreateWorker(config);
        await restarted.ProcessSearchAsync(CancellationToken.None);
        harness.Db.ChangeTracker.Clear();
        (await harness.Db.Movies.SingleAsync()).Searched.Should().BeTrue();
        (await harness.Db.Movies.SingleAsync()).Upgrade.Should().BeTrue();
    }

    [Fact]
    public async Task RepeatReset_RollsBackSearchedFlagsWhenCompletionWriteFails()
    {
        var config = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            Search = new() { SearchMissing = true, SearchAgainOnSearchCompletion = true, SearchRequestsEvery = 5 }
        };
        using var harness = new Harness(config, sqlite: true);
        var clock = new TestClock();
        harness.Worker.Clock = clock;
        harness.Db.Movies.Add(new MoviesFilesModel { EntryId = 1, ArrInstance = "Radarr", Searched = true, Upgrade = true });
        await harness.Db.SaveChangesAsync();
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = true });
        await harness.Worker.ProcessSearchAsync(default);
        harness.Db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER cursor_reset_failure BEFORE INSERT ON torrentarr_maintenance_state
            WHEN NEW.Key = 'RADARR||search-year-runtime' AND json_extract(NEW.Data, '$.Completed') = 0
            BEGIN SELECT RAISE(ABORT, 'fixture reset completion failure'); END
            """);
        clock.Now += TimeSpan.FromSeconds(5);
        await FluentActions.Awaiting(() => harness.Worker.ProcessSearchAsync(default)).Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
        harness.Db.ChangeTracker.Clear();
        var movie = await harness.Db.Movies.SingleAsync();
        movie.Searched.Should().BeTrue();
        movie.Upgrade.Should().BeTrue();
        new SearchYearCursor().ObserveScope(harness.Db, "Radarr", config).Should().BeTrue();
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()), Times.Once);
        harness.Db.Database.ExecuteSqlRaw("DROP TRIGGER cursor_reset_failure");
        clock.Now += TimeSpan.FromSeconds(5);
        await harness.Worker.ProcessSearchAsync(default);
        harness.Db.ChangeTracker.Clear();
        (await harness.Db.Movies.SingleAsync()).Searched.Should().BeFalse();
    }

    [Fact]
    public async Task BusyLoops_AcknowledgeCompletedRevisionWithoutSleeping()
    {
        using var api = new ArrSyncStub();
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            Category = "movies",
            URI = api.Url,
            ProcessingOnly = true,
            RssSyncTimer = 0,
            RefreshDownloadsTimer = 0
        };
        using var harness = new Harness(instance, skipSync: false);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.Settings.LoopSleepTimer = 0;
        // An unchanged component can finish its pinned cycle after a new global publication.
        var components = ConfigurationDependencies.Calculate(Newtonsoft.Json.JsonConvert.SerializeObject(config), 42);
        config.Apply(config, 42, components);
        var connectivity = new Mock<IConnectivityService>();
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, instance,
            new WorkerContext { InstanceName = "Radarr" }, harness.Provider,
            new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
            connectivity.Object, new SearchYearCursor(), harness.Metrics);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ArrWorkerService).GetField("_initialized", flags)!.SetValue(worker, true);
        typeof(ArrWorkerService).GetField("_initializedRevision", flags)!.SetValue(worker, 42L);
        typeof(ArrWorkerService).GetField("_qbitSetupComplete", flags)!.SetValue(worker, true);
        foreach (var loop in new[] { "Torrent", "Search" })
        {
            config.Apply(config, 42, components);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var calls = 0;
            connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(() =>
            {
                if (++calls == 2)
                {
                    stop.Cancel();
                    throw new OperationCanceledException(stop.Token);
                }
                config.Apply(config, 43, components);
                return Task.FromResult(true);
            });
            await (Task)typeof(ArrWorkerService).GetMethod($"Run{loop}LoopAsync", flags)!.Invoke(worker, [stop.Token])!;
            calls.Should().Be(2);
            if (loop == "Torrent") harness.Metrics.Torrent.LastSuccess.Should().BeNull("no client inventory was due for inspection");
            else harness.Metrics.Search.LastSuccess.Should().NotBeNull();
            (loop == "Torrent" ? harness.Metrics.TorrentRevision : harness.Metrics.SearchRevision).Should().Be(42);
        }
        harness.Metrics.Snapshot("Radarr").ConfigRevision.Should().Be(42);
    }

    [Theory]
    [InlineData("Torrent")]
    [InlineData("Search")]
    public async Task RenameDuringConnectivity_DiscardsThePinnedCycle(string loop)
    {
        var reloader = new Mock<IConfigReloader>();
        var instance = new ArrInstanceConfig { Managed = true, URI = "http://localhost", Category = "movies" };
        using var harness = new Harness(instance, reloader: reloader.Object);
        instance.URI = "http://localhost";
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.Settings.LoopSleepTimer = 0;
        config.Apply(config, 42);
        var renamed = new TorrentarrConfig { Settings = config.Settings };
        renamed.ArrInstances["Radarr-renamed"] = instance;
        var renamedSnapshotPublished = false;
        reloader.Setup(r => r.ReloadConfig()).Returns(() =>
        {
            renamedSnapshotPublished.Should().BeTrue();
            config.Apply(renamed, 43);
            return true;
        });
        reloader.Setup(r => r.ResolveInstanceName("Radarr", 0))
            .Returns(() => config.LatestRevision == 43 ? "Radarr-renamed" : "Radarr");
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = 0;
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).Returns(async () =>
        {
            if (++calls == 2)
            {
                stop.Cancel();
                throw new OperationCanceledException(stop.Token);
            }
            connected.SetResult();
            await release.Task.WaitAsync(stop.Token);
            return true;
        });
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, instance,
            new WorkerContext { InstanceName = "Radarr" }, harness.Provider,
            new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
            connectivity.Object, new SearchYearCursor(), harness.Metrics);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ArrWorkerService).GetField("_initialized", flags)!.SetValue(worker, true);
        var running = (Task)typeof(ArrWorkerService).GetMethod($"Run{loop}LoopAsync", flags)!.Invoke(worker, [stop.Token])!;
        await connected.Task.WaitAsync(stop.Token);
        renamedSnapshotPublished = true;
        release.SetResult();
        await running;
        reloader.Verify(r => r.ReloadConfig(), Times.Once);
        harness.Metrics.InstanceName.Should().Be("Radarr-renamed");
        typeof(ArrWorkerService).GetField(loop == "Torrent" ? "_consecutiveErrors" : "_consecutiveSearchErrors", flags)!
            .GetValue(worker).Should().Be(0);
        harness.Metrics.Torrent.LastSuccess.Should().BeNull();
        harness.Metrics.Search.LastSuccess.Should().BeNull();
        harness.Db.Movies.Should().BeEmpty();
    }

    [Fact]
    public async Task DueTorrentPassReadsConfiguredArrQueueBeforeNormalProcessing()
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        var arr = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            URI = listener.Prefixes.Single(),
            ArrErrorCodesToBlocklist = ["fixture rejection"],
            RssSyncTimer = 0,
            RefreshDownloadsTimer = 0
        };
        using var harness = new Harness(arr, sqlite: true, skipSync: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pass = harness.Worker.ProcessTorrentsAsync(deadline.Token, new HashSet<string> { "fixture" });
        var request = await listener.GetContextAsync().WaitAsync(deadline.Token);
        request.Request.Url!.AbsolutePath.Should().Be("/api/v3/queue");
        var processor = Mock.Get(harness.Provider.GetRequiredService<ITorrentProcessor>());
        processor.Verify(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        request.Response.ContentType = "application/json";
        request.Response.Close(System.Text.Encoding.UTF8.GetBytes("""{"page":1,"pageSize":1000,"totalRecords":0,"records":[]}"""), true);
        await pass.WaitAsync(deadline.Token);
        processor.Verify(p => p.ProcessTorrentsAsync("movies", It.Is<IReadOnlySet<string>>(ids => ids.SetEquals(new[] { "fixture" })),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TorrentPass_FiltersClientReadsAndPreservesOtherClientsMetrics()
    {
        var instance = new ArrInstanceConfig { Type = "radarr", Category = "movies", RssSyncTimer = 0, RefreshDownloadsTimer = 0 };
        using var harness = new Harness(instance);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        var fast = new Mock<Torrentarr.Core.Interfaces.ITorrentClient>();
        var slow = new Mock<Torrentarr.Core.Interfaces.ITorrentClient>();
        foreach (var client in new[] { fast, slow })
        {
            client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
            client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.3");
        }
        fast.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 4).Select(_ => new Torrentarr.Core.Models.TorrentInfo { Category = "movies" }).ToList());
        slow.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 7).Select(_ => new Torrentarr.Core.Models.TorrentInfo { Category = "movies" }).ToList());
        var factory = new Mock<Torrentarr.Core.Interfaces.ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>()))
            .Returns((string id, TorrentClientInstanceConfig _) => id == "fast" ? fast.Object : slow.Object);
        using var registry = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
        config.Settings.LoopSleepTimer = 3600;
        config.TorrentClients["fast"] = new() { Type = "fake", Host = "fixture", TorrentScanIntervalSeconds = 5 };
        config.TorrentClients["slow"] = new() { Type = "fake", Host = "fixture", TorrentScanIntervalSeconds = 120 };
        await registry.EnsureAllConnectedAsync(config.GetAllTorrentClients());
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, instance,
            new WorkerContext { InstanceName = "Radarr" }, harness.Provider, registry, Mock.Of<IConnectivityService>(),
            new SearchYearCursor(), harness.Metrics);
        await worker.ProcessTorrentsAsync(default, new HashSet<string> { "fast", "slow" });
        harness.Metrics.CategoryCount.Should().Be(11);
        fast.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 2).Select(_ => new Torrentarr.Core.Models.TorrentInfo { Category = "movies" }).ToList());
        await worker.ProcessTorrentsAsync(default, new HashSet<string> { "fast" });
        harness.Metrics.CategoryCount.Should().Be(9);
        slow.Verify(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        Mock.Get(harness.Provider.GetRequiredService<ITorrentProcessor>()).Verify(p => p.ProcessTorrentsAsync("movies",
            It.Is<IReadOnlySet<string>>(ids => ids.SetEquals(new[] { "fast" })), It.IsAny<CancellationToken>()), Times.Once);

        using var listener = LoopbackHttpListener.Start(out var port);
        instance.URI = $"http://127.0.0.1:{port}";
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var queuePoll = worker.RefreshQueueDepthAsync(testDeadline.Token);
        var request = await listener.GetContextAsync().WaitAsync(testDeadline.Token);
        request.Request.Url!.AbsolutePath.Should().Be("/api/v3/queue");
        request.Request.QueryString["pageSize"].Should().Be("1");
        await worker.ProcessTorrentsAsync(testDeadline.Token, new HashSet<string> { "fast" })
            .WaitAsync(TimeSpan.FromSeconds(3));
        queuePoll.IsCompleted.Should().BeFalse();
        request.Response.ContentType = "application/json";
        request.Response.Close(System.Text.Encoding.UTF8.GetBytes("""{"page":1,"pageSize":1,"totalRecords":17,"records":[{"id":1}]}"""), true);
        await queuePoll.WaitAsync(testDeadline.Token);
        harness.Metrics.Snapshot("Radarr").QueueCount.Should().Be(17);

        var timedOutPoll = worker.RefreshQueueDepthAsync(testDeadline.Token);
        var held = await listener.GetContextAsync().WaitAsync(testDeadline.Token);
        harness.Metrics.Snapshot("Radarr").QueueCount.Should().Be(17);
        await timedOutPoll.WaitAsync(TimeSpan.FromSeconds(12));
        held.Response.Abort();
        harness.Metrics.Snapshot("Radarr").QueueCount.Should().BeNull();

        var oldRevisionPoll = worker.RefreshQueueDepthAsync(testDeadline.Token);
        var oldRevisionRequest = await listener.GetContextAsync().WaitAsync(testDeadline.Token);
        config.Apply(config, 1);
        oldRevisionRequest.Response.ContentType = "application/json";
        oldRevisionRequest.Response.Close(System.Text.Encoding.UTF8.GetBytes("""{"page":1,"pageSize":1,"totalRecords":99,"records":[{"id":1}]}"""), true);
        await oldRevisionPoll.WaitAsync(testDeadline.Token);
        harness.Metrics.Snapshot("Radarr").QueueCount.Should().BeNull();

        var clock = new TestClock(); worker.Clock = clock;
        instance.RssSyncTimer = 1;
        typeof(ArrWorkerService).GetField("_lastRssSync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(worker, clock.Now.UtcDateTime);
        worker.PeriodicCommandDelay(TimeSpan.FromSeconds(120)).Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task SearchLoopReportsCursorWriteFailureAsFinalization()
    {
        using var api = new ArrSyncStub();
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            SearchOnly = true,
            Search = new() { SearchMissing = true, SearchRequestsEvery = 5 }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new TestClock();
        var dispatches = 0;
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        var issues = new Mock<IOperationalIssueReporter>();
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, issueReporter: issues.Object);
        harness.Worker.Clock = clock;
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                dispatches++;
                if (dispatches == 2) return new SearchResult { LoopCompleted = false, BudgetExhausted = true };
                if (dispatches == 1)
                    // The initial scope and dispatch succeeded; only the completion write fails.
                    harness.Db.Database.ExecuteSqlRaw("""
                    CREATE TRIGGER cursor_write_failure BEFORE INSERT ON torrentarr_maintenance_state
                    WHEN NEW.Key = 'RADARR||search-year-runtime' BEGIN SELECT RAISE(ABORT, 'fixture cursor failure'); END
                    """);
                return new SearchResult { LoopCompleted = true };
            });
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (dispatches == 1)
                {
                    issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"
                        && r.Evidence != null && r.Evidence.Operations!.Contains("Finalization")
                        && !r.Evidence.Operations!.Contains("Preparation")), It.IsAny<CancellationToken>()), Times.Once);
                    harness.Db.Database.ExecuteSqlRaw("DROP TRIGGER IF EXISTS cursor_write_failure");
                }
                if (dispatches <= 2)
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"), It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Never);
                else
                {
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"), It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Once);
                    stop.Cancel();
                }
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(harness.Worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"
            && r.Evidence != null && r.Evidence.Operations!.Contains("Finalization")
            && !r.Evidence.Operations!.Contains("Preparation")), It.IsAny<CancellationToken>()), Times.Once);
        dispatches.Should().Be(3);
        harness.Metrics.Search.LastSuccess.Should().NotBeNull();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SearchCycle_DoesNotResetFlagsWithoutBothCompletionAndRepeat(bool completed, bool repeat)
    {
        var instance = new ArrInstanceConfig
        {
            Type = "radarr",
            Category = "movies",
            Search = new SearchConfig { SearchAgainOnSearchCompletion = repeat, SearchRequestsEvery = 5, SearchMissing = true }
        };
        using var harness = new Harness(instance, sqlite: true);
        var clock = new TestClock();
        harness.Worker.Clock = clock;
        harness.Db.Movies.Add(new MoviesFilesModel { EntryId = 1, ArrInstance = "Radarr", Searched = true, Upgrade = true });
        await harness.Db.SaveChangesAsync();
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = completed });
        await harness.Worker.ProcessSearchAsync(default);
        clock.Now += TimeSpan.FromSeconds(5);
        await harness.Worker.ProcessSearchAsync(default);
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<CancellationToken>()), Times.Exactly(2));
        harness.Db.ChangeTracker.Clear();
        var movie = await harness.Db.Movies.SingleAsync();
        movie.Searched.Should().BeTrue();
        movie.Upgrade.Should().BeTrue();
    }

    [Fact]
    public void SearchGate_UsesIndependentWorkerIntervalsAndDoesNotAdvanceWhenDisabled()
    {
        var instance = new ArrInstanceConfig { Search = new SearchConfig { SearchRequestsEvery = 10, SearchMissing = false } };
        using var harness = new Harness(instance);
        using var second = harness.CreateWorker(instance);
        var clock = new TestClock();
        harness.Worker.Clock = second.Clock = clock;
        harness.Worker.ShouldRunSearch().Should().BeFalse();
        instance.Search.SearchMissing = true;
        harness.Worker.ShouldRunSearch().Should().BeTrue();
        clock.Now += TimeSpan.FromSeconds(5);
        harness.Worker.ShouldRunSearch().Should().BeFalse();
        second.ShouldRunSearch().Should().BeTrue();
        clock.Now += TimeSpan.FromSeconds(5);
        harness.Worker.ShouldRunSearch().Should().BeTrue();
        second.ShouldRunSearch().Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 0, "radarr", 120)]
    [InlineData(-1, -1, "radarr", 120)]
    [InlineData(1, 0, "radarr", 5)]
    [InlineData(0, 1, "radarr", 5)]
    [InlineData(0, 1, "lidarr", 120)]
    public void PeriodicCommandDelay_OnlySchedulesEnabledSupportedTimers(int rss, int refresh, string type, int expected)
    {
        using var harness = new Harness(new ArrInstanceConfig { Type = type, RssSyncTimer = rss, RefreshDownloadsTimer = refresh });
        harness.Worker.Clock = new TestClock();
        harness.Worker.PeriodicCommandDelay(TimeSpan.FromSeconds(120)).Should().Be(TimeSpan.FromSeconds(expected));
    }

    [Theory]
    [InlineData("radarr", false)]
    [InlineData("radarr", true)]
    [InlineData("sonarr", false)]
    [InlineData("sonarr", true)]
    public async Task PeriodicNotDispatchedCommandStaysDueWithoutWarning(string type, bool refresh)
    {
        using var api = new ArrSyncStub();
        api.Responses["command"] = """{"id":123,"status":"queued"}""";
        var posts = 0;
        api.OnRead = route => { if (route == "command") Interlocked.Increment(ref posts); };
        using var registry = CreateFakeRegistry();
        var instance = new ArrInstanceConfig
        {
            Type = type,
            URI = api.Url,
            Category = "fixture",
            RssSyncTimer = refresh ? 0 : 1,
            RefreshDownloadsTimer = refresh ? 1 : 0
        };
        using var harness = new Harness(instance, skipSync: false, registry: registry);
        var runtime = harness.Provider.GetRequiredService<TorrentarrConfig>();
        var logger = new ActivityLogger<ArrWorkerService>(LogLevel.Warning);
        using var worker = new ArrWorkerService(logger, runtime, instance, new WorkerContext { InstanceName = "Radarr" },
            harness.Provider, registry, Mock.Of<IConnectivityService>(), new SearchYearCursor(), harness.Metrics);
        worker.Clock = new TestClock();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var directory = Directory.CreateTempSubdirectory("torrentarr-periodic-command-");
        try
        {
            runtime.BindPublicationPath(Path.Combine(directory.FullName, "config.toml"));
            var publication = Path.Combine(directory.FullName, "active-config.json");
            File.WriteAllText(publication, """{"Revision":2}""");
            using (runtime.BeginOperation()) await worker.RunPeriodicCommandsAsync(deadline.Token);
            posts.Should().Be(0);
            logger.Messages.Should().BeEmpty();
            worker.PeriodicCommandDelay(TimeSpan.FromSeconds(120)).Should().Be(TimeSpan.FromSeconds(5));
            File.WriteAllText(publication, Newtonsoft.Json.JsonConvert.SerializeObject(new { Revision = runtime.LatestRevision }));
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                using (runtime.BeginOperation())
                    await FluentActions.Awaiting(() => worker.RunPeriodicCommandsAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
            }
            posts.Should().Be(0);
            worker.PeriodicCommandDelay(TimeSpan.FromSeconds(120)).Should().Be(TimeSpan.FromSeconds(5));
            using (runtime.BeginOperation()) await worker.RunPeriodicCommandsAsync(deadline.Token);
            posts.Should().Be(1);
            logger.Messages.Should().BeEmpty();
            worker.PeriodicCommandDelay(TimeSpan.FromSeconds(120)).Should().Be(TimeSpan.FromMinutes(1));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, "malformed")]
    [InlineData(true, "malformed")]
    [InlineData(false, "empty")]
    [InlineData(true, "empty")]
    [InlineData(false, "accepted")]
    [InlineData(true, "accepted")]
    public async Task PeriodicSlowReplyConsumesTickWithoutImmediateReplay(bool refresh, string reply)
    {
        using var api = new ArrSyncStub();
        api.Responses["command"] = reply switch
        {
            "malformed" => "malformed",
            "empty" => "",
            _ => """{"id":123,"status":"queued"}"""
        };
        var posts = 0;
        var clock = new TestClock();
        api.OnRead = route =>
        {
            // A response can arrive after the configured cadence has elapsed.
            if (route == "command" && Interlocked.Increment(ref posts) == 1) clock.Now += TimeSpan.FromSeconds(65);
        };
        using var registry = CreateFakeRegistry();
        var instance = new ArrInstanceConfig
        {
            Type = "radarr",
            URI = api.Url,
            Category = "fixture",
            RssSyncTimer = refresh ? 0 : 1,
            RefreshDownloadsTimer = refresh ? 1 : 0
        };
        using var harness = new Harness(instance, skipSync: false, registry: registry);
        var logger = new ActivityLogger<ArrWorkerService>(LogLevel.Warning);
        var runtime = harness.Provider.GetRequiredService<TorrentarrConfig>();
        using var worker = new ArrWorkerService(logger, runtime, instance, new WorkerContext { InstanceName = "Radarr" },
            harness.Provider, registry, Mock.Of<IConnectivityService>(), new SearchYearCursor(), harness.Metrics);
        worker.Clock = clock;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.RunPeriodicCommandsAsync(deadline.Token);
        posts.Should().Be(1);
        if (reply == "malformed") logger.Messages.Should().ContainSingle(message => message.Contains("next attempt at the configured interval"));
        else logger.Messages.Should().BeEmpty();
        worker.PeriodicCommandDelay(TimeSpan.FromSeconds(120)).Should().Be(TimeSpan.FromMinutes(1));
        clock.Now += TimeSpan.FromSeconds(5);
        await worker.RunPeriodicCommandsAsync(deadline.Token);
        posts.Should().Be(1);
        clock.Now += TimeSpan.FromSeconds(55);
        api.Responses["command"] = """{"id":124,"status":"queued"}""";
        await worker.RunPeriodicCommandsAsync(deadline.Token);
        posts.Should().Be(2);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("unavailable")]
    [InlineData("mixed")]
    [InlineData("retired")]
    [InlineData("busy")]
    [InlineData("restart-warning")]
    public async Task ActiveTorrentLoop_ProcessesOnlyDueClientsAndStopsCleanly(string scenario)
    {
        using var api = new ArrSyncStub();
        using var registry = CreateFakeRegistry();
        var instance = new ArrInstanceConfig { Type = "radarr", Category = "movies", URI = api.Url, RssSyncTimer = 0, RefreshDownloadsTimer = 0 };
        var clock = new TestClock();
        var initial = clock.Now;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var fullVerified = false;
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (fullVerified) stop.Cancel();
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        var issues = new Mock<IOperationalIssueReporter>();
        using var harness = new Harness(instance, skipSync: false, reloader: reloader.Object, registry: registry, issueReporter: issues.Object);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["fast"] = new() { Type = "fake", Host = "fixture", TorrentScanIntervalSeconds = scenario == "normal" ? 5 : 30 };
        config.TorrentClients["slow"] = new() { Type = "fake", Host = "fixture", TorrentScanIntervalSeconds = scenario == "normal" ? 120 : 600 };
        if (scenario == "mixed") config.TorrentClients["missing"] = new() { Type = "fake", Host = "fixture", TorrentScanIntervalSeconds = scenario == "normal" ? 120 : 600 };
        await registry.EnsureAllConnectedAsync(config.GetAllTorrentClients());
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, instance,
            new WorkerContext { InstanceName = "Radarr" }, harness.Provider, registry, connectivity.Object, new SearchYearCursor(), harness.Metrics)
        { Clock = clock };
        var lastSuccess = DateTimeOffset.UtcNow.AddMinutes(-1);
        harness.Metrics.Torrent = harness.Metrics.Torrent with { LastSuccess = lastSuccess };
        var seen = new List<HashSet<string>>();
        var processor = Mock.Get(harness.Provider.GetRequiredService<ITorrentProcessor>());
        var partial = new List<(DateTimeOffset At, HashSet<string> Ids)>();
        var full = new List<HashSet<string>>();
        DateTimeOffset? successBeforeFull = null;
        if (scenario == "restart-warning")
            processor.Setup(p => p.HasUnresolvedProcessingFailureAsync("movies", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var slow = new HashSet<string> { "slow" };
        processor.Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string>? ids, CancellationToken ct) =>
            {
                seen.Add(ids!.ToHashSet());
                if (scenario == "mixed")
                    throw new TorrentProcessingUnavailableException("client offline", new HashSet<string> { "fast" },
                        new HashSet<string> { "missing" });
                if (scenario == "unavailable")
                    throw new TorrentProcessingUnavailableException("client offline", unavailableClientIds: slow);
                if (scenario == "retired") throw new TorrentProcessingDeferredException(slow);
                if (scenario == "busy") throw new TorrentProcessingDeferredException(slow, new HashSet<string>());
                if (clock.Now >= initial.AddSeconds(120)) stop.Cancel();
                return Task.CompletedTask;
            });
        processor.Setup(p => p.ProcessDeferredTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string> ids, CancellationToken ct) =>
            {
                partial.Add((clock.Now, ids.ToHashSet()));
                if (scenario == "unavailable" && clock.Now < initial.AddSeconds(35))
                    throw new TorrentProcessingUnavailableException("still offline", unavailableClientIds: slow);
                return Task.CompletedTask;
            });
        processor.Setup(p => p.ProcessRecoveryTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string> ids, CancellationToken ct) =>
            {
                full.Add(ids.ToHashSet());
                if (scenario == "restart-warning" && full.Count == 1)
                    throw new TorrentProcessingUnavailableException("still offline", unavailableClientIds: slow);
                successBeforeFull = harness.Metrics.Torrent.LastSuccess;
                fullVerified = true;
                return Task.CompletedTask;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ArrWorkerService).GetField("_initialized", flags)!.SetValue(worker, true);
        typeof(ArrWorkerService).GetField("_qbitSetupComplete", flags)!.SetValue(worker, true);
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunTorrentLoopAsync", flags)!.Invoke(worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (scenario == "normal")
        {
            seen.Should().HaveCount(25);
            seen.Count(ids => ids.Contains("slow")).Should().Be(2);
            seen.Should().OnlyContain(ids => ids.Contains("fast"));
            partial.Should().BeEmpty();
            full.Should().BeEmpty();
            return;
        }
        seen.Should().HaveCount(scenario == "restart-warning" ? 0 : 1);
        var expected = scenario == "mixed" ? new[] { "fast", "slow", "missing" } : ["fast", "slow"];
        if (seen.Count > 0) seen[0].Should().BeEquivalentTo(expected);
        full.Should().HaveCount(scenario == "restart-warning" ? 2 : 1).And.OnlyContain(ids => ids.SetEquals(expected));
        partial.Should().HaveCount(scenario == "unavailable" ? 7 : 1);
        partial[0].At.Should().Be(initial.AddSeconds(5));
        if (scenario == "mixed") partial[0].Ids.Should().BeEquivalentTo(["fast", "missing"]);
        else partial[0].Ids.Should().Equal("slow");
        if (scenario == "unavailable")
        {
            partial.Single(p => p.At == initial.AddSeconds(30)).Ids.Should().BeEquivalentTo(["fast", "slow"]);
            partial.Last().At.Should().Be(initial.AddSeconds(35));
            partial.Last().Ids.Should().Equal("slow");
        }
        successBeforeFull.Should().Be(lastSuccess);
        harness.Metrics.Torrent.LastSuccess.Should().BeAfter(lastSuccess);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.torrent"), It.IsAny<CancellationToken>()),
            Times.Exactly(scenario is "unavailable" or "mixed" ? 1 : 0));
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.torrent"), It.IsAny<CancellationToken>()), Times.Once);
        typeof(ArrWorkerService).GetField("_consecutiveErrors", flags)!.GetValue(worker).Should().Be(0);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("all")]
    [InlineData("one")]
    [InlineData("mixed")]
    [InlineData("full")]
    [InlineData("full-no-retired")]
    [InlineData("recovery-unavailable")]
    [InlineData("recovery-retired")]
    [InlineData("restart")]
    public async Task ActiveTorrentLoop_RetriesOnlyRetiredClientDuringActualErrorBackoff(string scenario)
    {
        using var api = new ArrSyncStub();
        using var registry = CreateFakeRegistry();
        var instance = new ArrInstanceConfig { Type = "radarr", Category = "movies", URI = api.Url, RssSyncTimer = 0, RefreshDownloadsTimer = 0 };
        var verifyFull = scenario is "full" or "full-no-retired" or "recovery-unavailable" or "recovery-retired" or "restart";
        var clock = new TestClock();
        var initial = clock.Now;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ordinaryRecovered = false;
        int? counterBeforeOrdinary = null;
        DateTimeOffset? ordinaryAt = null, lastSuccessBeforeOrdinary = null;
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (ordinaryRecovered) stop.Cancel();
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        var issues = new Mock<IOperationalIssueReporter>();
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, registry: registry, issueReporter: issues.Object);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["retired"] = new() { Type = "fake", Host = "fixture", TorrentScanIntervalSeconds = verifyFull ? 600 : 120 };
        config.TorrentClients["healthy"] = new() { Type = "fake", Host = "fixture", TorrentScanIntervalSeconds = scenario == "full-no-retired" ? 600 : verifyFull ? 30 : 120 };
        var retired = new HashSet<string> { "retired" };
        if (scenario is "one" or "mixed")
        {
            config.TorrentClients["retired-but-recovered"] = new() { Type = "fake", Host = "fixture", TorrentScanIntervalSeconds = 120 };
            retired.Add("retired-but-recovered");
        }
        await registry.EnsureAllConnectedAsync(config.GetAllTorrentClients());
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, instance,
            new WorkerContext { InstanceName = "Radarr" }, harness.Provider, registry, connectivity.Object, new SearchYearCursor(), harness.Metrics)
        { Clock = clock };
        var lastSuccess = DateTimeOffset.UtcNow.AddMinutes(-1);
        harness.Metrics.Torrent = harness.Metrics.Torrent with { LastSuccess = lastSuccess };
        var processor = Mock.Get(harness.Provider.GetRequiredService<ITorrentProcessor>());
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var consecutiveErrors = typeof(ArrWorkerService).GetField("_consecutiveErrors", flags)!;
        var normal = new List<HashSet<string>>();
        var expedited = new List<HashSet<string>>();
        var full = new List<HashSet<string>>();
        if (scenario == "restart") processor.Setup(p => p.HasUnresolvedProcessingFailureAsync("movies", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        processor.Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string>? ids, CancellationToken ct) =>
            {
                normal.Add(ids!.ToHashSet());
                if (normal.Count > 1) stop.Cancel();
                if (scenario == "full-no-retired") throw new IOException("Real fixture failure");
                throw new AggregateException(new IOException("Real fixture failure"), new TorrentProcessingDeferredException(retired));
            });
        processor.Setup(p => p.ProcessDeferredTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string> ids, CancellationToken ct) =>
            {
                expedited.Add(ids.ToHashSet());
                if (full.Count == 0) clock.Now.Should().Be(initial.AddSeconds(5 * expedited.Count));
                else clock.Now.Should().Be(initial.AddSeconds(scenario == "restart" ? 5 : 125));
                if (expedited.Count == 1 && scenario == "all")
                    throw new TorrentProcessingUnavailableException("No connected torrent client is available for the requested scan.");
                if (expedited.Count == 1 && scenario == "one")
                    throw new TorrentProcessingUnavailableException("One client could not be inspected", unavailableClientIds: new HashSet<string> { "retired" });
                if (expedited.Count == 1 && scenario == "mixed")
                    throw new TorrentProcessingMixedException(new HashSet<string> { "retired" }, [new IOException("New genuine failure")]);
                if (!verifyFull) stop.Cancel();
                return Task.CompletedTask;
            });
        processor.Setup(p => p.ProcessRecoveryTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IReadOnlySet<string> ids, CancellationToken ct) =>
            {
                full.Add(ids.ToHashSet());
                if (full.Count == 1 && scenario is "recovery-unavailable" or "restart")
                    throw new TorrentProcessingUnavailableException("One client could not be inspected", unavailableClientIds: new HashSet<string> { "retired" });
                if (full.Count == 1 && scenario == "recovery-retired")
                    throw new TorrentProcessingDeferredException(new HashSet<string> { "retired" });
                ordinaryAt = clock.Now;
                counterBeforeOrdinary = (int)consecutiveErrors.GetValue(worker)!;
                lastSuccessBeforeOrdinary = harness.Metrics.Torrent.LastSuccess;
                ordinaryRecovered = true;
                return Task.CompletedTask;
            });
        typeof(ArrWorkerService).GetField("_initialized", flags)!.SetValue(worker, true);
        typeof(ArrWorkerService).GetField("_qbitSetupComplete", flags)!.SetValue(worker, true);
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunTorrentLoopAsync", flags)!.Invoke(worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        normal.Should().HaveCount(scenario == "restart" ? 0 : 1);
        if (scenario != "restart") normal[0].Should().BeEquivalentTo(retired.Append("healthy"));
        var partialRecovery = scenario is "recovery-unavailable" or "recovery-retired" or "restart";
        full.Should().HaveCount(verifyFull ? partialRecovery ? 2 : 1 : 0);
        foreach (var scan in full) scan.Should().BeEquivalentTo(retired.Append("healthy"));
        if (verifyFull)
        {
            ordinaryAt.Should().Be(initial.AddSeconds(scenario == "restart" ? 5 : partialRecovery ? 125 : 120));
            counterBeforeOrdinary.Should().Be(scenario == "restart" ? 0 : 1);
            lastSuccessBeforeOrdinary.Should().Be(lastSuccess);
        }
        expedited.Should().HaveCount(scenario == "full-no-retired" ? 0 : scenario is "all" or "one" or "mixed" or "recovery-unavailable" or "recovery-retired" ? 2 : 1);
        if (expedited.Count > 0) expedited[0].Should().BeEquivalentTo(retired);
        if (expedited.Count > 1) expedited[1].Should().Equal("retired");
        consecutiveErrors.GetValue(worker).Should().Be(verifyFull ? 0 : scenario == "mixed" ? 2 : 1);
        if (verifyFull) harness.Metrics.Torrent.LastSuccess.Should().BeAfter(lastSuccess);
        else harness.Metrics.Torrent.LastSuccess.Should().Be(lastSuccess);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.torrent"), It.IsAny<CancellationToken>()), Times.Exactly(scenario == "restart" ? 0 : scenario == "mixed" ? 2 : 1));
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.torrent"), It.IsAny<CancellationToken>()), Times.Exactly(verifyFull ? 1 : 0));
        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.torrent"), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OptionalSearchEvidencePermissionFailureDoesNotFailWorkerCycle()
    {
        using var harness = new Harness(new ArrInstanceConfig(), sqlite: true);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var method = typeof(ArrWorkerService).GetMethod("ReadOptionalSearchProofAsync", flags)!;
        Func<CancellationToken, Task<bool>> denied = _ => throw new UnauthorizedAccessException("fixture lock unavailable");
        var result = (Task<bool>)method.Invoke(harness.Worker, [harness.Provider, denied, CancellationToken.None])!;
        (await result).Should().BeFalse();
    }

    [Fact]
    public async Task VerifiedLidarrMetadataPhaseSurvivesWorkerRecreationUntilFreshMissingHealth()
    {
        using var api = new ArrSyncStub();
        api.Responses["album"] = """[{"id":1,"foreignAlbumId":"one","artistId":1,"monitored":true,"qualityProfileId":1,"releaseDate":"2000-01-01T00:00:00Z","statistics":{"trackFileCount":1,"percentOfTracks":100}}]""";
        api.Responses["trackfile"] = """[{"id":71,"albumId":1,"artistId":1,"qualityCutoffNotMet":false,"customFormatScore":13}]""";
        api.Responses["track"] = """[{"id":1,"albumId":1,"artistId":1,"hasFile":true,"trackFileId":71}]""";
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "lidarr",
            URI = api.Url,
            Category = "music",
            SearchOnly = true,
            Search = new() { SearchMissing = true, SearchRequestsEvery = 600, SearchAgainOnSearchCompletion = false }
        };
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, useIssueReporter: true);
        var failure = new OperationalIssue
        {
            Code = "worker.search",
            ArrInstance = "Radarr",
            SubjectType = "loop",
            SubjectId = "search",
            FirstObserved = DateTime.UtcNow.AddMinutes(-5),
            LastObserved = DateTime.UtcNow.AddMinutes(-5),
            Occurrences = 1,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(Operations: ["Metadata", "Missing"]))
        };
        harness.Db.OperationalIssues.Add(failure);
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();
        var clock = new TestClock();
        harness.Worker.Clock = clock;
        var dispatches = 0;
        harness.Media.Setup(m => m.SearchMissingMediaAsync("music", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (++dispatches == 1)
                {
                    var currentFailure = await harness.Db.OperationalIssues.AsNoTracking().SingleAsync(issue => issue.Code == "worker.search");
                    var durable = await SearchRecoveryEvidence.ReadAsync(harness.Db, "Radarr", currentFailure, instance, default);
                    durable.Should().NotBeNull("metadata proof is durable before invoking the next phase");
                    durable!.Verified.Should().Be(8);
                    return new SearchResult { BudgetExhausted = true };
                }
                var result = new SearchResult { BudgetExhausted = true, SearchesTriggered = 1, ItemsSearched = 1 };
                result.AcceptedDispatches.Add(new("8", SearchDispatchFailureBinding.Bind(instance, Guid.Empty), FreshDispatch: true));
                return result;
            });

        async Task RunOneCycle(ArrWorkerService worker)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Returns((long _, TimeSpan _, CancellationToken ct) =>
                {
                    stop.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                });
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(worker, [stop.Token])!;
            try { await running.WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        await RunOneCycle(harness.Worker);
        var first = await harness.Db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "worker.search");
        first.ResolvedAt.Should().BeNull();
        var proof = await SearchRecoveryEvidence.ReadAsync(harness.Db, "Radarr", first, instance, default);
        proof.Should().NotBeNull();
        proof!.Verified.Should().Be(8, "metadata was verified but no search was accepted");
        clock.Now += TimeSpan.FromSeconds(601);
        using var restarted = harness.CreateWorker(instance);
        restarted.Clock = clock;
        await RunOneCycle(restarted);
        dispatches.Should().Be(2);
        var resolved = await harness.Db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "worker.search");
        resolved.ResolvedAt.Should().NotBeNull();
        resolved.Resolution.Should().Be("Current search phases verified; historical submission outcome not inferred");
        (await harness.Db.OperationalRepairAttempts.AsNoTracking().Where(attempt => attempt.IssueId == failure.Id).ToListAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SearchLoopRetainsDispatchFailureThroughCatalogOnlyCycles(bool throws, bool upgrade)
    {
        using var api = new ArrSyncStub();
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            SearchOnly = true,
            Search = new() { SearchMissing = true, QualityUnmetSearch = upgrade, SearchRequestsEvery = 600 }
        };
        var clock = new TestClock();
        var start = clock.Now;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        var issues = new Mock<IOperationalIssueReporter>();
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, issueReporter: issues.Object);
        harness.Provider.GetRequiredService<TorrentarrConfig>().Settings.LoopSleepTimer = 180;
        harness.Worker.Clock = clock;
        var lastSuccess = DateTimeOffset.UtcNow.AddMinutes(-1);
        harness.Metrics.Search = harness.Metrics.Search with { LastSuccess = lastSuccess };
        var dispatches = new List<DateTimeOffset>();
        var catalogs = new List<DateTimeOffset>();
        var attemptId = Guid.NewGuid();
        var binding = new SearchDispatchFailureBinding("1", attemptId, SearchDispatchFailureBinding.Bind(instance, attemptId));
        api.OnRead = path => { if (path == "movie") catalogs.Add(clock.Now); };
        Task<SearchResult> Dispatch()
        {
            dispatches.Add(clock.Now);
            if (dispatches.Count == 1)
            {
                if (throws) throw new IOException("actual dispatch failure");
                return Task.FromResult(new SearchResult { Errors = ["actual dispatch failure"], SearchDispatchFailure = binding });
            }
            return Task.FromResult(new SearchResult { LoopCompleted = true });
        }
        if (upgrade)
        {
            harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new SearchResult { LoopCompleted = true });
            harness.Media.Setup(m => m.SearchQualityUpgradesAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
                .Returns(Dispatch);
        }
        else harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .Returns(Dispatch);
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (dispatches.Count > 1)
                {
                    harness.Metrics.Search.LastSuccess.Should().BeAfter(lastSuccess);
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"), It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Once);
                    stop.Cancel();
                }
                else
                {
                    harness.Metrics.Search.LastSuccess.Should().Be(lastSuccess);
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"), It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Never);
                }
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(harness.Worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        dispatches.Should().Equal(start, start.AddSeconds(600));
        catalogs.Should().Contain(start.AddSeconds(180));
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"
            && r.Evidence != null && r.Evidence.Operations!.Contains(upgrade ? "Upgrade" : "Missing")
            && r.Evidence.SearchDispatchFailure == (throws ? null : binding)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchLoopRecoversActualCatalogOrRetryQueueFailureWithoutNewDispatch(bool retryQueue)
    {
        using var api = new ArrSyncStub();
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            SearchOnly = true,
            ReSearch = retryQueue,
            Search = new() { SearchMissing = true, SearchRequestsEvery = 600 }
        };
        var clock = new TestClock();
        var start = clock.Now;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        var issues = new Mock<IOperationalIssueReporter>();
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, issueReporter: issues.Object);
        harness.Provider.GetRequiredService<TorrentarrConfig>().Settings.LoopSleepTimer = 180;
        harness.Worker.Clock = clock;
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchResult { LoopCompleted = true });
        DateTimeOffset? previousSuccess = null;
        var injected = false;
        var failed = false;
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (!injected)
                {
                    previousSuccess = harness.Metrics.Search.LastSuccess;
                    previousSuccess.Should().NotBeNull();
                    issues.Invocations.Clear();
                    if (retryQueue)
                        harness.Db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_sonarr_search_retries RENAME TO withheld_retries");
                    else api.Responses["movie"] = "[{}]";
                    injected = true;
                }
                else if (!failed)
                {
                    harness.Metrics.Search.LastSuccess.Should().Be(previousSuccess);
                    issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"
                        && r.Evidence != null && r.Evidence.Operations!.Contains(retryQueue ? "RetryQueue" : "Catalog")), It.IsAny<CancellationToken>()), Times.Once);
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"), It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Never);
                    if (retryQueue)
                        harness.Db.Database.ExecuteSqlRaw("ALTER TABLE withheld_retries RENAME TO torrentarr_sonarr_search_retries");
                    else api.Responses.Remove("movie");
                    failed = true;
                }
                else if (harness.Metrics.Search.LastSuccess > previousSuccess)
                {
                    clock.Now.Should().BeBefore(start.AddSeconds(600));
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"), It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Once);
                    stop.Cancel();
                }
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(harness.Worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        failed.Should().BeTrue();
        harness.Metrics.Search.LastSuccess.Should().BeAfter(previousSuccess!.Value);
        harness.Media.Verify(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("held")]
    [InlineData("partial")]
    [InlineData("not-due")]
    [InlineData("scope")]
    [InlineData("legacy")]
    public async Task SearchLoopRequiresVerifiedRetryQueueDrain(string scenario)
    {
        using var api = new ArrSyncStub();
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            SearchOnly = true,
            ReSearch = true,
            Search = new() { SearchMissing = false }
        };
        var clock = new TestClock();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        var issues = new Mock<IOperationalIssueReporter>();
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, issueReporter: issues.Object);
        harness.Provider.GetRequiredService<TorrentarrConfig>().Settings.LoopSleepTimer = 180;
        harness.Worker.Clock = clock;
        harness.Db.OperationalIssues.Add(new()
        {
            Code = "worker.search",
            ArrInstance = "Radarr",
            SubjectType = "loop",
            SubjectId = "search",
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(Operations: ["RetryQueue"]))
        });
        harness.Db.SonarrSearchRetries.Add(new()
        {
            ArrInstance = "Radarr",
            DownloadId = "ABC",
            Server = scenario == "scope" ? "unverified" : ArrActivityTracking.ServerKey(instance),
            OwnerCategory = instance.Category,
            BlocklistPending = scenario == "legacy",
            RetryAfterUnixSeconds = scenario == "not-due" ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() : null,
            CandidatesJson = """[{"ArrId":1,"Reason":"Retry"},{"ArrId":2,"Reason":"Retry"}]"""
        });
        await harness.Db.SaveChangesAsync();
        var previousSuccess = DateTimeOffset.UtcNow.AddMinutes(-1);
        harness.Metrics.Search = harness.Metrics.Search with { LastSuccess = previousSuccess };
        var attempts = 0;
        var cycle = 0;
        var verified = false;
        harness.Executor.Setup(e => e.ExecuteSearchesAsync("Radarr", It.IsAny<IEnumerable<SearchCandidate>>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<SearchCandidate> candidates, DateTimeOffset? _, CancellationToken _) =>
            {
                attempts++;
                if (cycle == 0)
                    return scenario switch
                    {
                        "error" => new SearchResult { Errors = ["command refused"] },
                        "held" => new SearchResult { HeldSubmissions = 1, OnlyRetryResolutionFailed = true },
                        "partial" => new SearchResult { SearchesTriggered = 1, SearchedIds = [1], BudgetExhausted = true },
                        _ => throw new InvalidOperationException("Held retry must not dispatch")
                    };
                candidates.Select(c => c.ArrId).Should().Equal(scenario == "partial" ? [2] : [1, 2]);
                return new SearchResult { LoopCompleted = true };
            });
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (cycle++ == 0)
                {
                    harness.Metrics.Search.LastSuccess.Should().Be(previousSuccess);
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"), It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Never);
                    var retry = harness.Db.SonarrSearchRetries.Single();
                    retry.RetryAfterUnixSeconds = null;
                    retry.Server = ArrActivityTracking.ServerKey(instance);
                    retry.BlocklistPending = false;
                    harness.Db.SaveChanges();
                }
                else
                {
                    harness.Db.SonarrSearchRetries.Should().BeEmpty();
                    harness.Metrics.Search.LastSuccess.Should().BeAfter(previousSuccess);
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"), It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Once);
                    verified = true;
                    stop.Cancel();
                }
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(harness.Worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        verified.Should().BeTrue();
        attempts.Should().Be(scenario is "scope" or "legacy" or "not-due" ? 1 : 2);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task SearchLoopRestoresPersistedFailurePhaseAndDoesNotTreatHeldDispatchAsRecovery(bool legacyEvidence, bool disable, bool additive)
    {
        using var api = new ArrSyncStub();
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            SearchOnly = true,
            Search = new() { SearchMissing = true, QualityUnmetSearch = additive, SearchRequestsEvery = 600, SearchAgainOnSearchCompletion = false }
        };
        var clock = new TestClock();
        var start = clock.Now;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        var issues = new Mock<IOperationalIssueReporter>();
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, issueReporter: issues.Object);
        harness.Provider.GetRequiredService<TorrentarrConfig>().Settings.LoopSleepTimer = 180;
        harness.Worker.Clock = clock;
        harness.Db.OperationalIssues.Add(new()
        {
            Code = "worker.search",
            ArrInstance = "Radarr",
            SubjectType = "loop",
            SubjectId = "search",
            EvidenceJson = legacyEvidence ? null : System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(Operations: ["Missing"]))
        });
        // An unrelated client-scoped issue is not the worker's own failure.
        harness.Db.OperationalIssues.Add(new()
        {
            Code = "worker.search",
            ArrInstance = "Radarr",
            ClientInstance = "other",
            SubjectType = "loop",
            SubjectId = "search",
            LastObserved = DateTime.UtcNow,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(Operations: ["Upgrade"]))
        });
        await harness.Db.SaveChangesAsync();
        var previousSuccess = DateTimeOffset.UtcNow.AddMinutes(-1);
        harness.Metrics.Search = harness.Metrics.Search with { LastSuccess = previousSuccess };
        var dispatches = 0;
        DateTime? firstDispatchAt = null, finalDispatchAt = null;
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++dispatches == 1)
                {
                    firstDispatchAt = DateTime.UtcNow;
                    return new SearchResult { LoopCompleted = true, HeldSubmissions = 1 };
                }
                finalDispatchAt = DateTime.UtcNow;
                return new SearchResult { LoopCompleted = true };
            });
        harness.Media.Setup(m => m.SearchQualityUpgradesAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SearchResult { LoopCompleted = true });
        var changed = false;
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (dispatches > 1 || disable && changed && clock.Now > start)
                {
                    if (disable)
                    {
                        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"),
                            It.IsAny<DateTime>(), It.Is<string>(r => r.Contains("disabled")), It.IsAny<CancellationToken>()), Times.Once);
                        dispatches.Should().Be(1);
                    }
                    else
                    {
                        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"),
                            It.Is<DateTime>(at => at <= (legacyEvidence ? firstDispatchAt!.Value : finalDispatchAt!.Value)),
                            "Verified recovery", It.IsAny<CancellationToken>()), Times.Once);
                        clock.Now.Should().Be(start.AddSeconds(600));
                    }
                    stop.Cancel();
                }
                else
                {
                    harness.Metrics.Search.LastSuccess.Should().Be(previousSuccess);
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"), It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Never);
                    if (disable)
                    {
                        instance.Search.SearchMissing = false;
                        changed = true;
                    }
                }
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(harness.Worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        dispatches.Should().Be(disable ? 1 : 2);
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("different-subject", false)]
    [InlineData("changed-credential", false)]
    [InlineData("unbound", false)]
    [InlineData("multi-phase", false)]
    [InlineData("pending-conflict", false)]
    public async Task RepeatedBoundSearchFailureRetainsOnlyTheSameAuthoritativeSubject(string scenario, bool shouldResolve)
    {
        using var api = new ArrSyncStub();
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            SearchOnly = true,
            Search = new() { SearchMissing = true, SearchRequestsEvery = 600, SearchAgainOnSearchCompletion = false }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, useIssueReporter: true);
        var reporter = (OperationalIssueReporter)harness.Provider.GetRequiredService<IOperationalIssueReporter>();
        harness.Provider.GetRequiredService<TorrentarrConfig>().Settings.LoopSleepTimer = 180;
        var clock = new TestClock();
        harness.Worker.Clock = clock;
        var previousSuccess = DateTimeOffset.UtcNow.AddMinutes(-10);
        harness.Metrics.Search = harness.Metrics.Search with { LastSuccess = previousSuccess };
        var attempts = new List<SearchDispatchFailureBinding>();
        var dispatches = 0;
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                dispatches++;
                if (dispatches <= 2)
                {
                    var attempt = Guid.NewGuid();
                    var binding = new SearchDispatchFailureBinding(dispatches == 2 && scenario == "different-subject" ? "2" : "1",
                        attempt, SearchDispatchFailureBinding.Bind(instance, attempt));
                    attempts.Add(binding);
                    if (dispatches == 2 && scenario == "pending-conflict")
                        reporter.QueueDatabaseIssue(new("worker.search", "system", "Another search failure", "", "",
                            ArrInstance: "Radarr", SubjectType: "loop", SubjectId: "search", Evidence: new(Operations: ["Missing"])), resolved: false);
                    return new SearchResult { Errors = ["claim failed"], SearchDispatchFailure = dispatches == 1 && scenario == "unbound" ? null : binding };
                }
                var result = new SearchResult { BudgetExhausted = true, SearchesTriggered = 1, ItemsSearched = 1 };
                result.AcceptedDispatches.Add(new(attempts[1].SubjectId, SearchDispatchFailureBinding.Bind(instance, Guid.Empty)));
                return result;
            });
        var sampled = new HashSet<int>();
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async (long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (dispatches > 0 && sampled.Add(dispatches))
                {
                    var issue = await harness.Db.OperationalIssues.SingleAsync(i => i.Code == "worker.search" && i.ArrInstance == "Radarr", ct);
                    await harness.Db.Entry(issue).ReloadAsync(ct);
                    if (dispatches == 1)
                    {
                        issue.ResolvedAt.Should().BeNull();
                        issue.EvidenceForDisplay!.SearchDispatchFailure.Should().Be(scenario == "unbound" ? null : attempts[0]);
                        if (scenario == "changed-credential") instance.APIKey = "changed-fixture-key";
                        if (scenario == "multi-phase")
                        {
                            issue.EvidenceJson = System.Text.Json.JsonSerializer.Serialize(issue.EvidenceForDisplay! with { Operations = ["Catalog", "Missing"] });
                            await harness.Db.SaveChangesAsync(ct);
                        }
                    }
                    else if (dispatches == 2)
                    {
                        issue.ResolvedAt.Should().BeNull();
                        issue.EvidenceForDisplay!.SearchDispatchFailure.Should().Be(shouldResolve ? attempts[1] : null);
                    }
                    else
                    {
                        issue.ResolvedAt.HasValue.Should().Be(shouldResolve);
                        harness.Metrics.Search.LastSuccess.Should().Be(previousSuccess, "a bounded pass did not finish its remaining work");
                        stop.Cancel();
                    }
                }
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(harness.Worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        sampled.Should().BeEquivalentTo([1, 2, 3]);
        dispatches.Should().Be(3);
    }

    [Theory]
    [InlineData("busy", 1)]
    [InlineData("io", 2)]
    [InlineData("timeout", 2)]
    public async Task OptionalBoundedSearchProofFailureKeepsTheOriginalBindingForLaterRecovery(string failure, int proofRead)
    {
        using var api = new ArrSyncStub();
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            SearchOnly = true,
            Search = new() { SearchMissing = true, SearchRequestsEvery = 600, SearchAgainOnSearchCompletion = false }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        var interceptor = new OptionalProofReadFailure(failure);
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, useIssueReporter: true, interceptor: interceptor);
        harness.Db.Database.SetCommandTimeout(17);
        harness.Provider.GetRequiredService<TorrentarrConfig>().Settings.LoopSleepTimer = 180;
        var clock = new TestClock();
        harness.Worker.Clock = clock;
        var failedAt = DateTime.UtcNow.AddMinutes(-5);
        var attempt = Guid.NewGuid();
        var binding = new SearchDispatchFailureBinding("1", attempt, SearchDispatchFailureBinding.Bind(instance, attempt));
        var originalEvidence = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(Operations: ["Missing"], SearchDispatchFailure: binding));
        harness.Db.OperationalIssues.Add(new()
        {
            Code = "worker.search",
            ArrInstance = "Radarr",
            SubjectType = "loop",
            SubjectId = "search",
            FirstObserved = failedAt,
            LastObserved = failedAt,
            Occurrences = 1,
            EvidenceJson = originalEvidence
        });
        await harness.Db.SaveChangesAsync();
        var previousSuccess = DateTimeOffset.UtcNow.AddMinutes(-10);
        harness.Metrics.Search = harness.Metrics.Search with { LastSuccess = previousSuccess };
        var dispatches = 0;
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // Arm only after accepted progress, never during the ordinary pre-dispatch failure load.
                if (++dispatches == 1) interceptor.ReadsUntilFailure = proofRead;
                var result = new SearchResult { BudgetExhausted = true, SearchesTriggered = 1, ItemsSearched = 1 };
                result.AcceptedDispatches.Add(new("1", SearchDispatchFailureBinding.Bind(instance, Guid.Empty)));
                return result;
            });
        var sampled = new HashSet<int>();
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns(async (long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (dispatches > 0 && sampled.Add(dispatches))
                {
                    interceptor.Injections.Should().Be(1);
                    harness.Db.Database.GetCommandTimeout().Should().Be(17);
                    var issue = await harness.Db.OperationalIssues.AsNoTracking().SingleAsync(i => i.Code == "worker.search" && i.ArrInstance == "Radarr", ct);
                    issue.EvidenceJson.Should().Be(originalEvidence);
                    issue.Occurrences.Should().Be(1, "an optional diagnostic failure must not report a new search failure");
                    harness.Metrics.Search.LastSuccess.Should().Be(previousSuccess, "a bounded pass did not finish its remaining work");
                    if (dispatches == 1)
                    {
                        issue.LastObserved.Should().Be(failedAt);
                        issue.ResolvedAt.Should().BeNull();
                    }
                    else
                    {
                        issue.ResolvedAt.Should().NotBeNull();
                        stop.Cancel();
                    }
                }
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(harness.Worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        sampled.Should().BeEquivalentTo([1, 2]);
        dispatches.Should().Be(2);
    }

    private sealed class OptionalProofReadFailure(string failure) : DbCommandInterceptor
    {
        internal int ReadsUntilFailure { get; set; }
        internal int Injections { get; private set; }
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (ReadsUntilFailure > 0 && command.CommandText.Contains("torrentarr_operational_issues", StringComparison.Ordinal)
                && --ReadsUntilFailure == 0)
            {
                Injections++;
                command.CommandTimeout.Should().Be(1);
                if (failure == "busy") throw new SqliteException("Fixture evidence read busy", 5);
                if (failure == "io") throw new IOException("Fixture evidence read interrupted");
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return result;
        }
    }

    [Theory]
    [InlineData("verified", true)]
    [InlineData("open-item", false)]
    [InlineData("open-case-alias", false)]
    [InlineData("resolved-case-alias", true)]
    [InlineData("unrelated-worker", true)]
    [InlineData("malformed-evidence", false)]
    [InlineData("pending-item", false)]
    [InlineData("wrong-phase", false)]
    [InlineData("unbound", false)]
    [InlineData("fresh-unbound", true)]
    [InlineData("fresh-unbound-wrong-scope", false)]
    [InlineData("fresh-unbound-held", false)]
    [InlineData("fresh-unbound-capacity", false)]
    [InlineData("persisted-full-proof", true)]
    [InlineData("dropped-item", false)]
    [InlineData("wrong-endpoint", false)]
    [InlineData("generic-resolution", false)]
    [InlineData("wrong-success-endpoint", false)]
    [InlineData("wrong-credential", false)]
    [InlineData("no-work", false)]
    [InlineData("held", false)]
    [InlineData("capacity", false)]
    public async Task BoundedSearchOnlyRecoversAProvablyRepairedDispatchFailure(string scenario, bool shouldResolve)
    {
        using var api = new ArrSyncStub();
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            SearchOnly = true,
            Search = new() { SearchMissing = true, SearchRequestsEvery = 600, SearchAgainOnSearchCompletion = false }
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        var reporter = new Mock<IOperationalIssueReporter>();
        if (scenario == "pending-item")
            reporter.SetupGet(r => r.Pending).Returns([new PendingOperationalIssue(new OperationalIssueReport(
                "search.progress", "system", "pending", "", "", ArrInstance: "Radarr", SubjectType: "search", SubjectId: "2"), false, DateTime.UtcNow)]);
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, issueReporter: reporter.Object);
        if (scenario is "open-case-alias" or "resolved-case-alias")
        {
            // Upgrade fixtures can retain binary collation from the original issue table.
            var ddl = await harness.Db.Database.SqlQueryRaw<string>("SELECT sql AS Value FROM sqlite_master WHERE name='torrentarr_operational_issues'").SingleAsync();
            ddl.Should().Contain("COLLATE NOCASE");
            await harness.Db.Database.ExecuteSqlRawAsync("DROP TABLE torrentarr_operational_issues");
            await harness.Db.Database.ExecuteSqlRawAsync(ddl.Replace("COLLATE NOCASE", "COLLATE BINARY", StringComparison.Ordinal));
        }
        harness.Worker.Clock = new TestClock();
        var failedAt = DateTime.UtcNow.AddMinutes(-5);
        var diagnosis = FailureDiagnostics.Create("SQLite", "claim Arr search", "database-busy", transport: "5/5");
        var attemptId = Guid.NewGuid();
        var binding = new SearchDispatchFailureBinding("1", attemptId, SearchDispatchFailureBinding.Bind(instance, attemptId));
        var failedBinding = scenario == "wrong-endpoint" ? binding with { EndpointBinding = "obsolete" } : binding;
        if (scenario == "wrong-credential") instance.APIKey = "changed-key";
        harness.Db.OperationalIssues.Add(new()
        {
            Code = "worker.search",
            ArrInstance = "Radarr",
            SubjectType = "loop",
            SubjectId = "search",
            FirstObserved = failedAt,
            LastObserved = failedAt,
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(
                Detail: "IOException: Search cycle partially failed: " + diagnosis.Summary,
                Operations: [scenario == "wrong-phase" ? "Upgrade" : "Missing"],
                Files: scenario == "malformed-evidence" ? [null!] : null,
                SearchDispatchFailure: scenario == "unbound" || scenario.StartsWith("fresh-unbound", StringComparison.Ordinal) ? null : failedBinding))
        });
        OperationalIssue Item(string id) => new()
        {
            Code = "search.submission",
            ArrInstance = "Radarr",
            SubjectType = "search",
            SubjectId = id,
            FirstObserved = failedAt.AddSeconds(-17),
            LastObserved = failedAt.AddSeconds(5),
            ResolvedAt = failedAt.AddSeconds(5),
            Resolution = "Verified recovery",
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(Failure: diagnosis,
                SearchDispatchFailure: scenario == "dropped-item" ? binding with { SubjectId = id, AttemptId = Guid.NewGuid() } : failedBinding))
        };
        harness.Db.OperationalIssues.Add(Item(scenario == "dropped-item" ? "2" : "1"));
        if (scenario is "open-item" or "open-case-alias" or "resolved-case-alias" or "unrelated-worker")
            harness.Db.OperationalIssues.Add(new()
            {
                Code = "search.progress",
                ArrInstance = scenario == "open-item" ? "Radarr" : scenario == "unrelated-worker" ? "other" : "RADARR",
                SubjectType = "search",
                SubjectId = "2",
                ResolvedAt = scenario == "resolved-case-alias" ? failedAt : null
            });
        await harness.Db.SaveChangesAsync();
        if (scenario == "persisted-full-proof")
        {
            var failure = await harness.Db.OperationalIssues.SingleAsync(issue => issue.Code == "worker.search");
            await SearchRecoveryEvidence.WriteAsync(harness.Db, "Radarr", failure,
                SearchRecoveryEvidence.For(failure, instance, 64, failedAt.AddSeconds(1), false), default);
        }
        if (scenario == "open-case-alias")
            (await harness.Db.OperationalIssues.AnyAsync(i => i.Code == "search.progress" && i.ArrInstance == "Radarr"))
                .Should().BeFalse("the old equality query cannot see the unresolved case alias in a legacy table");
        var previousSuccess = DateTimeOffset.UtcNow.AddMinutes(-10);
        harness.Metrics.Search = harness.Metrics.Search with { LastSuccess = previousSuccess };
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var result = new SearchResult
                {
                    BudgetExhausted = true,
                    SearchesTriggered = scenario is "no-work" or "persisted-full-proof" ? 0 : 1,
                    ItemsSearched = scenario is "no-work" or "persisted-full-proof" ? 0 : 1,
                    HeldSubmissions = scenario is "held" or "fresh-unbound-held" ? 1 : 0,
                    CapacityUnavailable = scenario is "capacity" or "fresh-unbound-capacity"
                };
                if (scenario is not ("no-work" or "persisted-full-proof")) result.AcceptedDispatches.Add(new(
                    scenario is "dropped-item" or "generic-resolution" ? "2" : "1",
                    scenario is "wrong-success-endpoint" or "fresh-unbound-wrong-scope" ? "other" : SearchDispatchFailureBinding.Bind(instance, Guid.Empty),
                    FreshDispatch: scenario.StartsWith("fresh-unbound", StringComparison.Ordinal)));
                return result;
            });
        var observed = false;
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan _, CancellationToken ct) =>
            {
                reporter.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"),
                    It.IsAny<DateTime>(), scenario.StartsWith("fresh-unbound", StringComparison.Ordinal) ? "Current search phases verified; historical submission outcome not inferred" : "Verified recovery", It.IsAny<CancellationToken>()), shouldResolve ? Times.Once() : Times.Never());
                harness.Metrics.Search.LastSuccess.Should().Be(previousSuccess, "a bounded pass did not finish its remaining work");
                observed = true;
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(harness.Worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        observed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchLoopRequiresFreshProviderPollForPersistedRequestFailure(bool malformedEvidence)
    {
        using var api = new ArrSyncStub();
        api.Responses["Request/movie"] = "not-json";
        var instance = new ArrInstanceConfig
        {
            Managed = true,
            Type = "radarr",
            URI = api.Url,
            Category = "movies",
            SearchOnly = true,
            Search = new()
            {
                SearchMissing = true,
                SearchRequestsEvery = 600,
                SearchAgainOnSearchCompletion = false,
                Ombi = new() { SearchOmbiRequests = true, OmbiURI = api.Url, OmbiAPIKey = "fixture" }
            }
        };
        var clock = new TestClock();
        var start = clock.Now;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reloader = new Mock<IConfigReloader>();
        reloader.Setup(r => r.ReloadConfig()).Returns(true);
        reloader.Setup(r => r.ResolveInstanceName(It.IsAny<string>(), It.IsAny<long>())).Returns((string name, long _) => name);
        var issues = new Mock<IOperationalIssueReporter>();
        using var harness = new Harness(instance, sqlite: true, skipSync: false, reloader: reloader.Object, issueReporter: issues.Object);
        harness.Provider.GetRequiredService<TorrentarrConfig>().Settings.LoopSleepTimer = 180;
        harness.Worker.Clock = clock;
        harness.Db.OperationalIssues.Add(new()
        {
            Code = "worker.search",
            ArrInstance = "Radarr",
            SubjectType = "loop",
            SubjectId = "search",
            // A malformed stored array cannot narrow recovery to the otherwise readable Missing phase.
            EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(
                Operations: [malformedEvidence ? "Missing" : "Requests"], Files: malformedEvidence ? [null!] : null))
        });
        await harness.Db.SaveChangesAsync();
        var previousSuccess = DateTimeOffset.UtcNow.AddMinutes(-1);
        harness.Metrics.Search = harness.Metrics.Search with { LastSuccess = previousSuccess };
        var dispatches = 0;
        var providerPolls = 0;
        api.OnRead = path => { if (path == "Request/movie") Interlocked.Increment(ref providerPolls); };
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { dispatches++; return new SearchResult { LoopCompleted = true }; });
        reloader.Setup(r => r.WaitForChangeAsync(It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((long _, TimeSpan delay, CancellationToken ct) =>
            {
                if (dispatches == 2)
                {
                    providerPolls.Should().Be(2);
                    harness.Metrics.Search.LastSuccess.Should().BeAfter(previousSuccess);
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"),
                        It.IsAny<DateTime>(), "Verified recovery", It.IsAny<CancellationToken>()), Times.Once);
                    stop.Cancel();
                }
                else
                {
                    providerPolls.Should().Be(1);
                    harness.Metrics.Search.LastSuccess.Should().Be(previousSuccess);
                    issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "worker.search"),
                        It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
                    api.Responses["Request/movie"] = "[]";
                }
                ct.ThrowIfCancellationRequested();
                clock.Now += delay;
                return Task.CompletedTask;
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var running = (Task)typeof(ArrWorkerService).GetMethod("RunSearchLoopAsync", flags)!.Invoke(harness.Worker, [stop.Token])!;
        try { await running.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        clock.Now.Should().Be(start.AddSeconds(600));
    }

    [Theory]
    [InlineData("Processing", "GetBackoffDelay", "_consecutiveErrors")]
    [InlineData("Search", "GetSearchBackoffDelay", "_consecutiveSearchErrors")]
    public void WorkerBackoffCannotDecayBeforeItsActualDeadline(string operation, string delayMethod, string counter)
    {
        using var harness = new Harness(new ArrInstanceConfig());
        var clock = new TestClock();
        harness.Worker.Clock = clock;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var type = typeof(ArrWorkerService);
        var handle = type.GetMethod("Handle" + operation + "Error", flags)!;
        var delay = type.GetMethod(delayMethod, flags)!;
        var count = type.GetField(counter, flags)!;
        for (var i = 0; i < 3; i++) handle.Invoke(harness.Worker, null);
        delay.Invoke(harness.Worker, null).Should().Be(TimeSpan.FromMinutes(10));
        for (var i = 0; i < 119; i++)
        {
            clock.Now += TimeSpan.FromSeconds(5);
            delay.Invoke(harness.Worker, null).Should().Be(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(5 * (i + 1)));
            count.GetValue(harness.Worker).Should().Be(3);
        }
        clock.Now += TimeSpan.FromSeconds(5);
        delay.Invoke(harness.Worker, null).Should().Be(TimeSpan.Zero);
        count.GetValue(harness.Worker).Should().Be(3);
        clock.Now += TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1);
        delay.Invoke(harness.Worker, null).Should().Be(TimeSpan.Zero);
        count.GetValue(harness.Worker).Should().Be(0);
    }

    [Fact]
    public async Task ActiveWorker_SearchRunsWhileTorrentProcessingIsInFlight()
    {
        using var api = new ArrSyncStub();
        using var registry = CreateFakeRegistry();
        var instance = new ArrInstanceConfig { Type = "radarr", Category = "movies", URI = api.Url, RssSyncTimer = 0, RefreshDownloadsTimer = 0 };
        // Full worker startup, including queue-depth polling, uses only disposable fake endpoints.
        api.Responses["queue"] = """{"page":1,"pageSize":1,"totalRecords":0,"records":[]}""";
        using var harness = new Harness(instance, skipSync: false, registry: registry);
        var config = harness.Provider.GetRequiredService<TorrentarrConfig>();
        config.TorrentClients["fixture"] = new() { Type = "fake", Host = "fixture", TorrentScanIntervalSeconds = 5 };
        var connectivity = new Mock<IConnectivityService>();
        connectivity.Setup(c => c.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var worker = new ArrWorkerService(NullLogger<ArrWorkerService>.Instance, config, instance,
            new WorkerContext { InstanceName = "Radarr" }, harness.Provider, registry, connectivity.Object, new SearchYearCursor(), harness.Metrics);
        var enteredTorrent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTorrent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Mock.Get(harness.Provider.GetRequiredService<ITorrentProcessor>())
            .Setup(p => p.ProcessTorrentsAsync("movies", It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, IReadOnlySet<string>? ids, CancellationToken ct) =>
            {
                enteredTorrent.TrySetResult();
                await releaseTorrent.Task.WaitAsync(ct);
            });
        harness.Media.Setup(m => m.SearchMissingMediaAsync("movies", It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await enteredTorrent.Task.WaitAsync(deadline.Token);
                searched.TrySetResult();
                return new SearchResult { LoopCompleted = false };
            });
        try
        {
            await worker.StartAsync(deadline.Token);
            await searched.Task.WaitAsync(deadline.Token);
            releaseTorrent.Task.IsCompleted.Should().BeFalse();
            harness.Metrics.Torrent.Phase.Should().Be("Running");
            harness.Metrics.Search.Phase.Should().NotBe("Disabled");
        }
        finally
        {
            releaseTorrent.TrySetResult();
            await worker.StopAsync(deadline.Token);
        }
    }

    private static QBittorrentConnectionManager CreateFakeRegistry()
    {
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(() =>
        {
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
            client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("5.3");
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            client.Setup(c => c.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, TorrentClientCategory> { ["movies"] = new() });
            return client.Object;
        });
        return new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
    }

    private sealed class Harness : IDisposable
    {
        public Mock<IArrMediaService> Media { get; } = new(MockBehavior.Strict);
        public Mock<ISearchExecutor> Executor { get; } = new(MockBehavior.Strict);
        public WorkerRuntimeMetrics Metrics { get; } = new();
        public ServiceProvider Provider { get; }
        public TorrentarrDbContext Db { get; }
        public ArrWorkerService Worker { get; }
        public Harness(ArrInstanceConfig instance, bool sqlite = false, bool skipSync = true, IConfigReloader? reloader = null, bool useIssueReporter = false, ITorrentClientRegistry? registry = null, IOperationalIssueReporter? issueReporter = null, bool useProfileSwitcher = false, IInterceptor? interceptor = null)
        {
            var config = new TorrentarrConfig();
            config.ArrInstances["Radarr"] = instance;
            if (skipSync) instance.URI = ""; // Other tests isolate the search cycle from sync.
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>();
            if (sqlite) options.UseSqlite("Data Source=:memory:");
            else options.UseInMemoryDatabase(Guid.NewGuid().ToString());
            if (interceptor != null) options.AddInterceptors(interceptor);
            Db = new TorrentarrDbContext(options.Options);
            if (sqlite) Db.Database.OpenConnection();
            Db.Database.EnsureCreated();
            var services = new ServiceCollection();
            services.AddSingleton(config).AddSingleton(Db).AddSingleton(Media.Object).AddSingleton(Executor.Object);
            if (reloader != null) services.AddSingleton(reloader);
            services.AddSingleton(Mock.Of<ITorrentProcessor>()).AddSingleton(Mock.Of<ITorrentCacheService>());
            services.AddSingleton(new StalledUploadTracker());
            if (registry != null)
            {
                services.AddSingleton(new QBitCategoryEnsureService(NullLogger<QBitCategoryEnsureService>.Instance, config, registry));
                services.AddSingleton(Mock.Of<ISeedingService>());
            }

            if (useProfileSwitcher)
                services.AddSingleton(new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, Db));
            services.AddSingleton(Microsoft.Extensions.Logging.Abstractions.NullLogger<ArrSyncService>.Instance as Microsoft.Extensions.Logging.ILogger<ArrSyncService>);
            services.AddScoped<ArrSyncService>();
            if (issueReporter != null)
            {
                // Older mock assertions observe the verified recovery call; the exact
                // reporter CAS itself is independently exercised in reporter tests.
                Mock.Get(issueReporter).Setup(r => r.TryResolveExactVerifiedAsync(It.IsAny<OperationalIssueReport>(),
                    It.IsAny<OperationalIssueVersion>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .Returns(async (OperationalIssueReport report, OperationalIssueVersion _, DateTime started, string resolution, CancellationToken ct) =>
                    {
                        await issueReporter.ResolveVerifiedAsync(report, started, resolution, ct);
                        return true;
                    });
                services.AddSingleton(issueReporter);
            }
            else if (useIssueReporter)
                services.AddSingleton<IOperationalIssueReporter>(sp => new OperationalIssueReporter(
                    sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, config));
            Provider = services.BuildServiceProvider();
            Worker = CreateWorker(instance);
        }
        public ArrWorkerService CreateWorker(ArrInstanceConfig instance) =>
            new(NullLogger<ArrWorkerService>.Instance, Provider.GetRequiredService<TorrentarrConfig>(), instance,
                new WorkerContext { InstanceName = "Radarr" }, Provider,
                new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
                Mock.Of<IConnectivityService>(), new SearchYearCursor(), Metrics);
        public void Dispose() { Worker.Dispose(); Provider.Dispose(); Db.Dispose(); }
    }
}

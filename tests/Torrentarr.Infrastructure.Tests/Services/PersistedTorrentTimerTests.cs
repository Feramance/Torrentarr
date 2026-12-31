using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Torrentarr.Infrastructure.Database.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class PersistedTorrentTimerTests
{
    [Theory]
    [InlineData("library")]
    [InlineData("receipt")]
    [InlineData("issue")]
    public void DistinctOrdinalClientIdentitiesCannotInheritEarlierTimer(string provenance)
    {
        const string firstId = "qBit-ſ", secondId = "qBit-S";
        Assert.False(firstId.Equals(secondId, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(firstId.ToUpperInvariant(), secondId.ToUpperInvariant());
        Assert.Equal(MaintenancePersistence.Key(firstId, "example", "download"), MaintenancePersistence.Key(secondId, "example", "download"));
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var first = Item(); first.ClientInstanceId = firstId;
        var second = Item(); second.ClientInstanceId = secondId;
        var cfg = new TorrentClientInstanceConfig { Host = "fixture" };
        var config = new TorrentarrConfig(); config.TorrentClients[firstId] = cfg; config.TorrentClients[secondId] = cfg;
        Assert.Contains("share a persisted", LegacyClientIdentityGuard.Error(db, config));
        config.TorrentClients.Remove(secondId);
        Assert.Contains("cannot safely", LegacyClientIdentityGuard.Error(db, config));
        // Simulate history written by a build that accepted the exceptional client ID.
        var earlierEvidence = PersistedTorrentTimers.Evidence(cfg, first, (0L, true));
        var laterEvidence = PersistedTorrentTimers.Evidence(cfg, second, (0L, true));
        Assert.Equal(earlierEvidence, laterEvidence);
        var earlier = PersistedTorrentTimers.Observe(db, first, PersistedTorrentTimers.Upload, earlierEvidence, 100, 100, 60)!;
        Assert.Equal(100, earlier.StartedAtUtc);
        switch (provenance)
        {
            case "library": db.TorrentLibrary.Add(new() { Hash = first.Hash, QbitInstance = firstId }); break;
            case "receipt": MaintenancePersistence.Write(db, MaintenancePersistence.Key(firstId, first.Hash, "import-plan"), new { Client = firstId }); break;
            case "issue": db.OperationalIssues.Add(new() { Code = "fixture", ClientInstance = firstId }); break;
        }
        db.MaintenanceState.Add(new() { Key = "OTHER|EXAMPLE|fixture", Data = "unrelated malformed data" });
        db.SaveChanges();
        config.TorrentClients.Remove(firstId); config.TorrentClients[secondId] = cfg;
        Assert.Contains("distinct historical client", LegacyClientIdentityGuard.Error(db, config));
        Assert.Throws<InvalidDataException>(() => LegacyClientIdentityGuard.EnsureSafe(db, config));
        var saved = Assert.Single(db.TorrentTimers.AsNoTracking());
        Assert.Equal((100L, 160L), (saved.StartedAtUtc, saved.ExpiresAtUtc));
        config.TorrentClients.Remove(secondId); config.TorrentClients["café"] = cfg;
        LegacyClientIdentityGuard.EnsureSafe(db, config);
        second.ClientInstanceId = "CAFÉ";
        var later = PersistedTorrentTimers.Observe(db, second, PersistedTorrentTimers.Upload, laterEvidence, 500, 500, 60)!;
        Assert.Equal(500, later.StartedAtUtc);
        Assert.Equal(2, db.TorrentTimers.Count());
    }

    [Fact]
    public void ReloadDoesNotPublishClientWithAmbiguousHistoricalIdentity()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        db.TorrentLibrary.Add(new() { Hash = "example", QbitInstance = "qBit-ſ" }); db.SaveChanges();
        using var services = new ServiceCollection().AddScoped(_ => fixture.Open()).BuildServiceProvider();
        var current = new TorrentarrConfig(); current.TorrentClients["café"] = new() { Host = "fixture" };
        var candidate = new TorrentarrConfig(); candidate.TorrentClients["qBit-S"] = new() { Host = "fixture" };
        using var reloader = new ConfigReloader(NullLogger<ConfigReloader>.Instance, current,
            new ConfigurationLoader(Path.Combine(fixture.DirectoryPath, "config.toml")),
            scopes: services.GetRequiredService<IServiceScopeFactory>());
        Assert.True(reloader.Validate(current).Ok);
        Assert.False(reloader.Apply(candidate));
        Assert.Contains("distinct historical client", reloader.GetStatus().Error);
        Assert.True(current.TorrentClients.ContainsKey("café"));
        Assert.False(current.TorrentClients.ContainsKey("qBit-S"));
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance, current,
            new ConfigurationLoader(Path.Combine(fixture.DirectoryPath, "config.toml")), worker: true,
            scopes: services.GetRequiredService<IServiceScopeFactory>());
        File.WriteAllText(worker.SnapshotPath, Newtonsoft.Json.JsonConvert.SerializeObject(new ConfigurationSnapshot(1, candidate)));
        Assert.False(worker.ReloadConfig());
        Assert.Contains("distinct historical client", worker.GetStatus().Error);
        Assert.True(current.TorrentClients.ContainsKey("café"));
    }

    [Fact]
    public void RestartKeepsBothDatesAndOnlyApplicableChangeRecalculatesExpiry()
    {
        using var fixture = new Fixture();
        var torrent = Item();
        using (var first = fixture.Open())
        {
            // Simulate updating an existing database; EnsureCreated cannot add this table.
            first.Database.ExecuteSqlRaw("DROP TABLE torrentarr_timers");
            ManualSqliteMigrations.Apply(first);
            ManualSqliteMigrations.Apply(first);
            var timer = PersistedTorrentTimers.Observe(first, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60)!;
            Assert.Equal((100L, 160L), (timer.StartedAtUtc, timer.ExpiresAtUtc));
        }

        using var reopened = fixture.Open();
        var saved = Assert.Single(reopened.TorrentTimers);
        Assert.Equal((100L, 160L), (saved.StartedAtUtc, saved.ExpiresAtUtc));
        var after = PersistedTorrentTimers.Observe(reopened, torrent, PersistedTorrentTimers.Upload, "idle", 500, 500, 80)!;
        Assert.Equal((100L, 180L), (after.StartedAtUtc, after.ExpiresAtUtc));
        Assert.Null(PersistedTorrentTimers.Observe(reopened, torrent, PersistedTorrentTimers.Upload, "old", 499, 499, 20));
        var progressed = PersistedTorrentTimers.Observe(reopened, torrent, PersistedTorrentTimers.Upload, "uploaded-more", 501, 501, 80)!;
        Assert.Equal((501L, 581L), (progressed.StartedAtUtc, progressed.ExpiresAtUtc));
    }

    [Fact]
    public void ForgetAbsentTimerDoesNotContendWithAnIndependentWriter()
    {
        using var fixture = new Fixture();
        using var writer = fixture.Open();
        writer.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
        using var reader = fixture.Open();
        var unrelated = Item();
        unrelated.Hash = "unrelated";
        using var transaction = writer.Database.BeginTransaction();
        PersistedTorrentTimers.Observe(writer, unrelated, PersistedTorrentTimers.Upload, "idle", 100, 100, 60);
        // Healthy torrents without a timer need no write lock, even while another worker writes.
        PersistedTorrentTimers.Forget(reader, Item(), 100, PersistedTorrentTimers.Upload);
        transaction.Commit();
        Assert.Equal("UNRELATED", Assert.Single(reader.TorrentTimers).Hash);
    }

    [Fact]
    public async Task RepeatedObservationNeedsNoWriteAndChangedEvidenceRetriesAfterBusyWriter()
    {
        using var fixture = new Fixture();
        using var writer = fixture.Open();
        writer.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
        using var observer = fixture.Open();
        var torrent = Item();
        var first = PersistedTorrentTimers.Observe(observer, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60)!;
        using var transaction = writer.Database.BeginTransaction();
        var duplicate = PersistedTorrentTimers.Observe(observer, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60)!;
        Assert.Equal(first.ExpiresAtUtc, duplicate.ExpiresAtUtc);
        var attempts = 0;
        var committed = await PersistedTorrentTimers.RetryAsync(observer, torrent, () =>
        {
            attempts++;
            try
            {
                return PersistedTorrentTimers.Observe(observer, torrent, PersistedTorrentTimers.Upload, "progress", 120, 120, 60);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
            {
                transaction.Commit();
                throw;
            }
        }, default);
        Assert.True(attempts >= 2);
        Assert.Equal(180, committed!.ExpiresAtUtc);
        Assert.Equal("progress", Assert.Single(observer.TorrentTimers).Evidence);
    }

    [Fact]
    public async Task ExhaustedTimerContentionPreservesOldEvidenceAndLaterScanRecovers()
    {
        using var fixture = new Fixture();
        using var writer = fixture.Open();
        writer.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
        using var observer = fixture.Open();
        var torrent = Item();
        PersistedTorrentTimers.Observe(observer, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60);
        using var transaction = writer.Database.BeginTransaction();
        await Assert.ThrowsAsync<SqliteWriteBusyException>(() => PersistedTorrentTimers.RetryAsync(observer, torrent,
            () => PersistedTorrentTimers.Observe(observer, torrent, PersistedTorrentTimers.Upload, "progress", 120, 120, 60), default));
        Assert.Equal("idle", Assert.Single(observer.TorrentTimers).Evidence);
        transaction.Commit();
        var fresh = await PersistedTorrentTimers.RetryAsync(observer, torrent,
            () => PersistedTorrentTimers.Observe(observer, torrent, PersistedTorrentTimers.Upload, "progress", 140, 140, 60), default);
        Assert.Equal(200, fresh!.ExpiresAtUtc);
    }

    [Fact]
    public void ForgetRemovesOnlyMatchingTimersNotNewerEvidence()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60);
        PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.LegacyUpload, "idle", 110, 110, 60);
        PersistedTorrentTimers.Forget(db, torrent, 105, PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload);
        Assert.Equal(PersistedTorrentTimers.LegacyUpload, Assert.Single(db.TorrentTimers.Where(t => t.StartedAtUtc > 0)).Kind);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InvalidationFencesDelayedObservationsAcrossReopen(bool prune, bool missing)
    {
        using var fixture = new Fixture();
        var torrent = Item();
        using (var first = fixture.Open())
        {
            Assert.NotNull(PersistedTorrentTimers.Observe(first, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60));
            if (prune)
            {
                torrent.State = "uploading";
                torrent.NumLeechs = 1;
                await PersistedTorrentTimers.ForgetMissingAsync(first, torrent.ClientInstanceId, null,
                    missing ? [] : [torrent], 120, default);
            }
            else
                PersistedTorrentTimers.Forget(first, torrent, 120, PersistedTorrentTimers.Upload);
        }

        using var reopened = fixture.Open();
        Assert.Null(PersistedTorrentTimers.Observe(reopened, torrent, PersistedTorrentTimers.Upload, "idle", 119, 100, 60));
        Assert.Null(PersistedTorrentTimers.Observe(reopened, torrent, PersistedTorrentTimers.Upload, "idle", 120, 100, 60));
        var fresh = PersistedTorrentTimers.Observe(reopened, torrent, PersistedTorrentTimers.Upload, "idle", 121, 100, 60)!;
        Assert.Equal((121L, 181L), (fresh.StartedAtUtc, fresh.ExpiresAtUtc));
        PersistedTorrentTimers.Forget(reopened, torrent, 120, PersistedTorrentTimers.Upload);
        var later = PersistedTorrentTimers.Observe(reopened, torrent, PersistedTorrentTimers.Upload, "idle", 130, 130, 60)!;
        Assert.Equal((121L, 181L), (later.StartedAtUtc, later.ExpiresAtUtc));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusyInventoryInterruptionRetainsObservationalFenceUntilRecovery(bool missing)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
        using var writer = fixture.Open();
        var now = 100L;
        var metadata = Item(); metadata.State = "metaDL"; metadata.Hash = "metadata";
        var upload = Item(); upload.Hash = "upload";
        var sibling = Item(); sibling.ClientInstanceId = "second";
        var unaffected = Item(); unaffected.Hash = "same-client";
        Assert.NotNull(PersistedTorrentTimers.Observe(db, metadata, PersistedTorrentTimers.MetadataObservation, "idle", now, now, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, upload, PersistedTorrentTimers.Upload, "idle", now, now, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, metadata, PersistedTorrentTimers.Download, "base", now, now, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, sibling, PersistedTorrentTimers.Upload, "idle", now, now, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, unaffected, PersistedTorrentTimers.Upload, "idle", now, now, 60));

        using var held = writer.Database.BeginTransaction();
        writer.Database.ExecuteSqlRaw("UPDATE torrentarr_timers SET ObservedAtUtc=ObservedAtUtc");
        metadata.State = "downloading";
        upload.NumLeechs = 1;
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, missing ? [unaffected] : [metadata, upload, unaffected], 120, default);
        held.Commit();

        metadata.State = "metaDL"; upload.NumLeechs = 0;
        Assert.Null(PersistedTorrentTimers.Observe(db, metadata, PersistedTorrentTimers.MetadataObservation, "idle", 130, 130, 60));
        Assert.Null(PersistedTorrentTimers.Observe(db, upload, PersistedTorrentTimers.Upload, "idle", 130, 130, 60));
        Assert.Equal(100, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).StartedAtUtc);
        Assert.Equal(100, db.TorrentTimers.AsNoTracking().Single(t => t.Client == "SECOND").StartedAtUtc);

        // A successful later inventory must reconcile the previous interruption first.
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [metadata, upload, unaffected], 140, default);
        var download = PersistedTorrentTimers.Observe(db, metadata, PersistedTorrentTimers.MetadataObservation, "idle", 141, 100, 60)!;
        var seeding = PersistedTorrentTimers.Observe(db, upload, PersistedTorrentTimers.Upload, "idle", 141, 100, 60)!;
        Assert.Equal((141L, 201L), (download.StartedAtUtc, download.ExpiresAtUtc));
        Assert.Equal((141L, 201L), (seeding.StartedAtUtc, seeding.ExpiresAtUtc));
        Assert.Equal(missing ? 0 : 100, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).StartedAtUtc);
        Assert.Equal(100, db.TorrentTimers.AsNoTracking().Single(t => t.Hash == "SAME-CLIENT").StartedAtUtc);
    }

    [Theory]
    [InlineData(PersistedTorrentTimers.Upload)]
    [InlineData(PersistedTorrentTimers.LegacyUpload)]
    public async Task BusyDirectUploadInvalidationHoldsOnlyUploadObservationEvidence(string kind)
    {
        using var fixture = new Fixture();
        var errors = new List<string>();
        using var db = fixture.OpenLogged(errors.Add);
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
        using var writer = fixture.Open();
        var torrent = Item();
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, kind, "idle", 100, 100, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.MetadataObservation, "additional", 100, 100, 60));
        using var held = writer.Database.BeginTransaction();
        writer.Database.ExecuteSqlRaw("UPDATE torrentarr_timers SET ObservedAtUtc=ObservedAtUtc");
        await Assert.ThrowsAsync<SqliteWriteBusyException>(() => PersistedTorrentTimers.RetryAsync(db, torrent, () =>
        {
            PersistedTorrentTimers.Forget(db, torrent, 120, kind);
            return true;
        }, default));
        held.Commit();
        Assert.DoesNotContain(errors, error => error.Contains("UPDATE \"torrentarr_timers\"", StringComparison.OrdinalIgnoreCase));
        Assert.Null(PersistedTorrentTimers.Observe(db, torrent, kind, "idle", 130, 130, 60));
        Assert.Equal(100, PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.MetadataObservation, "additional", 130, 130, 60)!.StartedAtUtc);
        Assert.True(await PendingAdditionalStallReset.FlushAsync(db, torrent.ClientInstanceId, default, NullLogger<SeedingService>.Instance, null));
        var fresh = PersistedTorrentTimers.Observe(db, torrent, kind, "idle", 131, 100, 60)!;
        Assert.Equal((131L, 191L), (fresh.StartedAtUtc, fresh.ExpiresAtUtc));
    }

    [Fact]
    public void ExactProviderTimerResetParticipatesInTheCurrentTransaction()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60));
        using (var transaction = db.Database.BeginTransaction())
        {
            PersistedTorrentTimers.Forget(db, torrent, 120, PersistedTorrentTimers.Upload);
            Assert.Equal(0, Assert.Single(db.TorrentTimers.AsNoTracking()).StartedAtUtc);
            transaction.Rollback();
        }
        using var reopened = fixture.Open();
        Assert.Equal(100, Assert.Single(reopened.TorrentTimers.AsNoTracking()).StartedAtUtc);
    }

    [Fact]
    public void NonBusyDirectTimerResetFailureRemainsVisibleAndDoesNotMutateTheTimer()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60));
        db.Database.ExecuteSqlRaw("CREATE TRIGGER fixture_abort_reset BEFORE UPDATE OF StartedAtUtc ON torrentarr_timers WHEN NEW.StartedAtUtc=0 BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        var failure = Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => PersistedTorrentTimers.Forget(db, torrent, 120, PersistedTorrentTimers.Upload));
        Assert.NotEqual(5, failure.SqliteErrorCode);
        Assert.NotEqual(6, failure.SqliteErrorCode);
        Assert.Equal(100, Assert.Single(db.TorrentTimers.AsNoTracking()).StartedAtUtc);
    }

    [Fact]
    public async Task ActiveIdentityKeepsInvalidationFenceBeyondFreshnessWindow()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60));
        PersistedTorrentTimers.Forget(db, torrent, 120, PersistedTorrentTimers.Upload);

        torrent.NumLeechs = 1;
        await PersistedTorrentTimers.ForgetMissingAsync(db, torrent.ClientInstanceId, null, [torrent], 1000, default);
        var marker = Assert.Single(db.TorrentTimers.AsNoTracking());
        Assert.Equal((0L, 0L, 1000L), (marker.StartedAtUtc, marker.ExpiresAtUtc, marker.ObservedAtUtc));
        Assert.Null(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "idle", 999, 100, 60));

        torrent.NumLeechs = 0;
        var fresh = PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "idle", 1001, 100, 60)!;
        Assert.Equal((1001L, 1061L), (fresh.StartedAtUtc, fresh.ExpiresAtUtc));
    }

    [Fact]
    public async Task ReaddedTorrentAndSameHashOnOtherClientAreIndependent()
    {
        using var fixture = new Fixture();
        await using var db = fixture.Open();
        var torrent = Item();
        var second = Item();
        second.ClientInstanceId = "second";
        PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60);
        PersistedTorrentTimers.Observe(db, second, PersistedTorrentTimers.Upload, "idle", 110, 110, 60);

        torrent.AddedOn = 120;
        await PersistedTorrentTimers.ForgetMissingAsync(db, torrent.ClientInstanceId, null, [torrent], 120, default);
        var readded = PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "idle", 121, 121, 60)!;
        Assert.Equal(121, readded.StartedAtUtc);
        Assert.Equal(110, db.TorrentTimers.Single(t => t.Client == "SECOND").StartedAtUtc);

        await PersistedTorrentTimers.ForgetMissingAsync(db, torrent.ClientInstanceId, null, [], 150, default);
        Assert.Equal("SECOND", Assert.Single(db.TorrentTimers.Where(t => t.StartedAtUtc > 0)).Client);
        var freshnessWindow = 2L * TorrentScanInterval.AllowedSeconds.Max();
        await PersistedTorrentTimers.ForgetMissingAsync(db, torrent.ClientInstanceId, null, [], 150 + freshnessWindow, default);
        Assert.Contains(db.TorrentTimers, t => t.Client == "ONE" && t.AddedOn == torrent.AddedOn && t.StartedAtUtc == 0);
        await PersistedTorrentTimers.ForgetMissingAsync(db, torrent.ClientInstanceId, null, [], 151 + freshnessWindow, default);
        Assert.Equal("SECOND", Assert.Single(db.TorrentTimers).Client);
    }

    [Fact]
    public void DownloadDeadlineNeedsFreshEvidenceAfterDowntimeAndProgressResetsAdditionalGrace()
    {
        using var fixture = new Fixture();
        var torrent = Item();
        torrent.State = "stalledDL";
        torrent.Progress = .5;
        torrent.Downloaded = 0;
        torrent.AmountLeft = 100;
        torrent.ObservedAtUnixSeconds = 100;
        torrent.LastActivity = 80;
        var client = new TorrentClientInstanceConfig { TorrentScanIntervalSeconds = 5 };
        using (var first = fixture.Open())
        {
            Assert.Equal(140, DownloadStallTracker.ObserveDeadline(first, client, torrent, 100, 0, 60, additional: false));
            Assert.Equal(160, DownloadStallTracker.ObserveDeadline(first, client, torrent, 100, 0, 60, additional: true));
        }
        using var db = fixture.Open();
        Assert.Null(DownloadStallTracker.ObserveDeadline(db, client, torrent, 201, 0, 60, additional: true));
        torrent.ObservedAtUnixSeconds = 201;
        Assert.Equal(160, DownloadStallTracker.ObserveDeadline(db, client, torrent, 201, 0, 60, additional: true));
        torrent.ObservedAtUnixSeconds = 210;
        torrent.Downloaded = 50;
        torrent.AmountLeft = 10;
        torrent.LastActivity = 208;
        Assert.Equal(270, DownloadStallTracker.ObserveDeadline(db, client, torrent, 210, 0, 60, additional: true));
        torrent.ObservedAtUnixSeconds = 215;
        Assert.Equal(275, DownloadStallTracker.ObserveDeadline(db, client, torrent, 215, 213, 60, additional: true));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("tracker-failure")]
    [InlineData("ineligible")]
    public async Task OnlyProvenUploadObservationInterruptionEndsContinuity(string interruption)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new()
        {
            Host = "fixture",
            CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60 }
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("synthetic tracker read interruption"));
        var registry = new Mock<ITorrentClientRegistry>();
        if (interruption != "missing") registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var clock = new TestClock { Now = DateTimeOffset.UtcNow.AddMinutes(-3) };
        var torrent = Item();
        torrent.IsPrivate = false;
        torrent.AddedOn = clock.Now.AddHours(-2).ToUnixTimeSeconds();
        var first = clock.Now.ToUnixTimeSeconds();
        foreach (var kind in new[] { PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload, PersistedTorrentTimers.Download })
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first, first, 60));
        clock.Now = clock.Now.AddSeconds(30);
        torrent.ObservedAtUnixSeconds = clock.Now.ToUnixTimeSeconds();
        if (interruption == "ineligible") torrent.NumLeechs = 1;
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config,
            registry.Object, new StalledUploadTracker(clock), clock);
        if (interruption == "tracker-failure")
            await Assert.ThrowsAsync<HttpRequestException>(() => service.SeedingLimitsMetAsync(torrent));
        else
            Assert.False(await service.SeedingLimitsMetAsync(torrent));

        var markers = db.TorrentTimers.AsNoTracking().Where(t => t.Kind != PersistedTorrentTimers.Download).ToList();
        Assert.Equal(2, markers.Count);
        Assert.All(markers, row => Assert.Equal(interruption == "ineligible" ? (0L, 0L) : (first, first + 60), (row.StartedAtUtc, row.ExpiresAtUtc)));
        Assert.Equal(first + 60, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
    }

    [Theory]
    [InlineData("authorization")]
    [InlineData("hnr")]
    [InlineData("configured-lookup")]
    [InlineData("config-read")]
    public async Task TrackerFailuresPreserveUploadEvidenceAndBlockConnectedChecks(string operation)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new()
        {
            Host = "fixture",
            CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60 }
        };
        if (operation is "configured-lookup" or "config-read")
            config.TorrentClients["one"].Trackers = [new() { Uri = "https://tracker.example/announce" }];
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("synthetic read interruption"));
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var clock = new TestClock { Now = DateTimeOffset.UtcNow.AddMinutes(-3) };
        var first = clock.Now.ToUnixTimeSeconds();
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "one",
            Hash = "example",
            Category = "tv",
            State = "stalledUP",
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            Uploaded = 0,
            IsPrivate = false,
            AddedOn = first - 3600,
            ObservedAtUnixSeconds = first
        };
        foreach (var kind in new[] { PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload, PersistedTorrentTimers.Download })
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first, first, 60));
        clock.Now = clock.Now.AddSeconds(30);
        torrent.ObservedAtUnixSeconds = clock.Now.ToUnixTimeSeconds();
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config,
            registry.Object, new StalledUploadTracker(clock), clock);
        if (operation == "authorization")
            Assert.False((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit)).Allowed);
        else if (operation == "hnr")
            await Assert.ThrowsAsync<HttpRequestException>(() => service.HnrAllowsDeleteAsync(torrent, "synthetic"));
        else if (operation == "configured-lookup")
            await Assert.ThrowsAsync<HttpRequestException>(() => service.SeedingLimitsMetAsync(torrent));
        else
            await Assert.ThrowsAsync<HttpRequestException>(() => service.GetTrackerConfigAsync(torrent));

        var markers = db.TorrentTimers.AsNoTracking().Where(t => t.Kind != PersistedTorrentTimers.Download).ToList();
        Assert.Equal(2, markers.Count);
        Assert.All(markers, row => Assert.Equal((first, first + 60), (row.StartedAtUtc, row.ExpiresAtUtc)));
        Assert.Equal(first + 60, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
    }

    [Theory]
    [InlineData("shutdown")]
    [InlineData("timeout")]
    [InlineData("null")]
    public async Task TrackerReadWithoutEvidenceNeverErasesTimer(string reason)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        var clock = new TestClock { Now = DateTimeOffset.UtcNow.AddMinutes(-3) };
        var first = clock.Now.ToUnixTimeSeconds();
        torrent.AddedOn = first - 3600;
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "idle", first, first, 60));
        clock.Now = clock.Now.AddSeconds(30);
        var client = new Mock<ITorrentClient>();
        using var cancellation = new CancellationTokenSource();
        if (reason == "null")
            client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((List<TorrentTracker>)null!);
        else
            client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());
        if (reason == "shutdown") cancellation.Cancel();
        var read = () => TrackerObservation.ReadAsync(client.Object, torrent, cancellation.Token);
        if (reason == "null") await Assert.ThrowsAsync<IOException>(read);
        else await Assert.ThrowsAsync<OperationCanceledException>(read);
        var saved = Assert.Single(db.TorrentTimers.AsNoTracking());
        Assert.Equal(first, saved.StartedAtUtc);
    }

    [Theory]
    [InlineData("startup")]
    [InlineData("client-failure")]
    [InlineData("tracker-failure")]
    public async Task RestartAndReconnectRetainUnchangedUploadTimer(string interruption)
    {
        using var fixture = new Fixture();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new()
        {
            Host = "fixture",
            TorrentScanIntervalSeconds = 5,
            CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60 }
        };
        var registry = new Mock<ITorrentClientRegistry>();
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var tracker = new TorrentTracker { Url = "https://tracker.example/announce", Status = 4, Msg = "timed out" };
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([tracker]);
        var clock = new TestClock { Now = DateTimeOffset.UtcNow.AddMinutes(-3) };
        var first = clock.Now.ToUnixTimeSeconds();
        var torrent = Item();
        torrent.AddedOn = first - 3600;
        torrent.IsPrivate = false;
        torrent.ObservedAtUnixSeconds = first;
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        SeedingService Service(TorrentarrDbContext db) => new(NullLogger<SeedingService>.Instance, db, config,
            registry.Object, new StalledUploadTracker(clock), clock);
        using (var db = fixture.Open()) Assert.False(await Service(db).SeedingLimitsMetAsync(torrent));

        clock.Now = clock.Now.AddSeconds(90);
        using var services = new ServiceCollection().AddScoped(_ => fixture.Open())
            .AddScoped<ISeedingService>(sp => Service(sp.GetRequiredService<TorrentarrDbContext>())).BuildServiceProvider();
        using var automation = new TorrentAutomationService(config, registry.Object,
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance)
        { Clock = clock };
        if (interruption == "startup") registry.Setup(r => r.GetClient("one")).Returns((ITorrentClient?)null);
        else if (interruption == "client-failure")
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("fixture"));
        else
            client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("fixture"));
        await automation.InspectProtectionAsync(default);
        using (var db = fixture.Open())
        {
            var saved = db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Upload);
            Assert.Equal((first, first + 60), (saved.StartedAtUtc, saved.ExpiresAtUtc));
        }
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([tracker]);
        clock.Now = clock.Now.AddMinutes(2);
        await automation.InspectProtectionAsync(default);
        using var reopened = fixture.Open();
        var fresh = reopened.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Upload);
        Assert.Equal((first, first + 60), (fresh.StartedAtUtc, fresh.ExpiresAtUtc));
        Assert.True(await Service(reopened).SeedingLimitsMetAsync(torrent));
    }

    [Fact]
    public async Task CategoryOmissionAndMissingFieldsCannotInvalidateAnExistingTimer()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "fixture", 100, 100, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.MetadataObservation, "fixture", 100, 100, 60));
        await PersistedTorrentTimers.ForgetMissingAsync(db, torrent.ClientInstanceId, "tv", [], 120, default);
        var unknown = new TorrentInfo { Hash = torrent.Hash, AddedOn = torrent.AddedOn, ClientInstanceId = torrent.ClientInstanceId };
        await PersistedTorrentTimers.ForgetMissingAsync(db, torrent.ClientInstanceId, null, [unknown], 130, default);
        Assert.All(db.TorrentTimers.AsNoTracking(), t => Assert.Equal(100, t.StartedAtUtc));
        Assert.Null(PersistedTorrentTimers.Observe(db, unknown, PersistedTorrentTimers.Upload, "fixture", 135, 135, 60));
        await PersistedTorrentTimers.ForgetMissingAsync(db, torrent.ClientInstanceId, null, [], 140, default);
        Assert.All(db.TorrentTimers.AsNoTracking(), t => Assert.Equal(0, t.StartedAtUtc));
    }

    [Theory]
    [InlineData("movies/child", "movies /child", true)]
    [InlineData("movies /child", "movies/child", true)]
    [InlineData("movies/child", "movies/child", false)]
    public async Task RawNativeCategoryChangeReestablishesOnlyAffectedSyntheticTimer(string original, string current, bool changed)
    {
        using var fixture = new Fixture();
        var torrent = Item();
        torrent.Category = original;
        var sibling = Item();
        sibling.ClientInstanceId = "other";
        using (var db = fixture.Open())
        {
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "fixture", 100, 100, 60));
            Assert.NotNull(PersistedTorrentTimers.Observe(db, sibling, PersistedTorrentTimers.Upload, "fixture", 100, 100, 60));
        }
        using var reopened = fixture.Open();
        // A category-filtered omission is not proof of removal, even when the requested category is a similar native path.
        await PersistedTorrentTimers.ForgetMissingAsync(reopened, torrent.ClientInstanceId, current, [], 170, default);
        Assert.Equal(100, reopened.TorrentTimers.AsNoTracking().Single(t => t.Client == "ONE").StartedAtUtc);
        torrent.Category = current;
        await PersistedTorrentTimers.ForgetMissingAsync(reopened, torrent.ClientInstanceId, null, [torrent], 180, default);
        Assert.Equal(changed ? 0 : 100, reopened.TorrentTimers.AsNoTracking().Single(t => t.Client == "ONE").StartedAtUtc);
        var observed = PersistedTorrentTimers.Observe(reopened, torrent, PersistedTorrentTimers.Upload, "fixture", 181, 181, 60);
        Assert.NotNull(observed);
        Assert.Equal(current, observed.Category);
        Assert.Equal(changed ? 181 : 100, observed.StartedAtUtc);
        Assert.Equal(changed ? 241 : 160, observed.ExpiresAtUtc);
        Assert.Equal(100, reopened.TorrentTimers.AsNoTracking().Single(t => t.Client == "OTHER").StartedAtUtc);
    }

    [Fact]
    public void SyntheticDownloadFallbackRestartsForRawCategoryChangeButNativeTimestampTakesPriority()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        torrent.Category = "movies/child";
        torrent.State = "stalledDL";
        torrent.Progress = .5;
        torrent.Downloaded = 50;
        torrent.AmountLeft = 50;
        torrent.DownloadSpeed = 0;
        torrent.SavePath = "/downloads";
        torrent.ContentPath = "/downloads/example";
        torrent.ObservedAtUnixSeconds = 100;
        Assert.Equal(160, DownloadStallTracker.ObserveDeadline(db, null, torrent, 100, 0, 60, additional: false));
        torrent.Category = "movies /child";
        torrent.LastActivity = 80;
        torrent.ObservedAtUnixSeconds = 200;
        Assert.Equal(140, DownloadStallTracker.ObserveDeadline(db, null, torrent, 200, 0, 60, additional: false));
        Assert.Equal(0, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.DownloadBaseObservation).StartedAtUtc);
        torrent.LastActivity = 0;
        torrent.ObservedAtUnixSeconds = 201;
        Assert.Equal(261, DownloadStallTracker.ObserveDeadline(db, null, torrent, 201, 0, 60, additional: false));
    }

    [Fact]
    public async Task NativeSeedingTimeTakesPriorityWithoutWaivingHnr()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
        using var writer = fixture.Open();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60 } };
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 4, Msg = "Timed out" } };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var clock = new TestClock { Now = DateTimeOffset.UtcNow };
        var torrent = Item();
        torrent.AddedOn = clock.Now.AddHours(-2).ToUnixTimeSeconds();
        torrent.ObservedAtUnixSeconds = clock.Now.ToUnixTimeSeconds();
        torrent.SeedingTime = 600;
        torrent.IsPrivate = false;
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object, new StalledUploadTracker(clock), clock);
        using (var held = writer.Database.BeginTransaction())
        {
            writer.Database.ExecuteSqlRaw("UPDATE torrentarr_timers SET ObservedAtUtc=ObservedAtUtc");
            Assert.True(await service.SeedingLimitsMetAsync(torrent));
            Assert.Null(service.IdleSeedingLimitAt(torrent, trackers, clock.Now));
            held.Commit();
        }
        Assert.Empty(db.TorrentTimers);
        Assert.True((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit)).Allowed);
        torrent.IsPrivate = true;
        config.TorrentClients["one"].Trackers = [new()
        {
            Uri = "https://tracker.example", Protection = new() { Enabled = true, CompletionMode = "time", FulfillmentHours = 168 }
        }];
        Assert.Contains((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit)).Blockers,
            b => b.Code.StartsWith("hnr.", StringComparison.Ordinal));
    }

    [Fact]
    public void OriginalFingerprintUpgradesWithoutChangingStoredDates()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        torrent.CompletionOn = 20;
        torrent.LastActivity = 30;
        torrent.SavePath = "/example";
        torrent.ContentPath = "/example/file";
        var cfg = new TorrentClientInstanceConfig { Host = "fixture" };
        var originalValues = new object?[] { torrent.CompletionOn, torrent.ObservedUploaded, torrent.LastActivity };
        var original = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { Host = cfg.Host, Port = cfg.Port, Type = cfg.Type, torrent.SavePath, torrent.ContentPath, Values = originalValues })));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, original, 100, 100, 60));
        var evidence = PersistedTorrentTimers.Evidence(cfg, torrent, (torrent.CompletionOn, true), (torrent.ObservedUploaded, true), (torrent.LastActivity, true));
        var restored = PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, evidence, 200, 200, 60);
        Assert.Equal((100L, 160L), (restored!.StartedAtUtc, restored.ExpiresAtUtc));
        Assert.StartsWith("v1|", restored.Evidence);
    }

    [Theory]
    [InlineData(80, 160)]
    [InlineData(120, 190)]
    public void NewlyAvailableNativeActivityResetsOnlyForPositiveNewerActivity(long activity, long expiry)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        torrent.State = "stalledDL";
        torrent.Progress = .5;
        torrent.Downloaded = 50;
        torrent.AmountLeft = 50;
        torrent.SavePath = "/example";
        torrent.ContentPath = "/example/file";
        torrent.ObservedAtUnixSeconds = 100;
        Assert.Equal(160, DownloadStallTracker.ObserveDeadline(db, null, torrent, 100, 0, 60, additional: true));
        torrent.ObservedAtUnixSeconds = 130;
        torrent.LastActivity = activity;
        Assert.Equal(expiry, DownloadStallTracker.ObserveDeadline(db, null, torrent, 130, 0, 60, additional: true));
    }

    [Theory]
    [InlineData("activity")]
    [InlineData("save-path")]
    [InlineData("content-path")]
    public void PartialPayloadEvidencePreservesEstablishedClock(string omission)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        torrent.State = "stalledDL";
        torrent.Progress = .5;
        torrent.Downloaded = 50;
        torrent.AmountLeft = 50;
        torrent.LastActivity = 80;
        torrent.SavePath = "/example";
        torrent.ContentPath = "/example/file";
        torrent.ObservedAtUnixSeconds = 100;
        Assert.Equal(160, DownloadStallTracker.ObserveDeadline(db, null, torrent, 100, 0, 60, additional: true));
        var partial = Item();
        partial.State = torrent.State;
        partial.Progress = torrent.Progress;
        partial.Downloaded = torrent.Downloaded;
        partial.AmountLeft = torrent.AmountLeft;
        partial.LastActivity = omission == "activity" ? 0 : torrent.LastActivity;
        partial.SavePath = omission == "save-path" ? "" : torrent.SavePath;
        partial.ContentPath = omission == "content-path" ? "" : torrent.ContentPath;
        partial.ObservedAtUnixSeconds = 200;
        Assert.Null(DownloadStallTracker.ObserveDeadline(db, null, partial, 200, 0, 60, additional: true));
        Assert.Equal(100, db.TorrentTimers.AsNoTracking().Single().StartedAtUtc);
        torrent.ObservedAtUnixSeconds = 201;
        Assert.Equal(160, DownloadStallTracker.ObserveDeadline(db, null, torrent, 201, 0, 60, additional: true));
        torrent.ObservedAtUnixSeconds = 202;
        torrent.LastActivity = 202;
        Assert.Equal(262, DownloadStallTracker.ObserveDeadline(db, null, torrent, 202, 0, 60, additional: true));
    }

    [Theory]
    [InlineData("completion")]
    [InlineData("activity")]
    [InlineData("save-path")]
    [InlineData("content-path")]
    [InlineData("uploaded")]
    [InlineData("upload-speed")]
    [InlineData("remaining")]
    [InlineData("legacy-upload-speed")]
    [InlineData("legacy-remaining")]
    public async Task PartialUploadEvidencePreservesEstablishedClock(string omission)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60 } };
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 4, Msg = "Timed out" } };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var clock = new TestClock { Now = DateTimeOffset.UtcNow };
        var first = clock.Now.ToUnixTimeSeconds();
        var torrent = Item();
        torrent.AddedOn = first - 3600;
        torrent.CompletionOn = first - 1800;
        torrent.LastActivity = first - 1200;
        torrent.Uploaded = 50;
        torrent.SavePath = "/example";
        torrent.ContentPath = "/example/file";
        torrent.IsPrivate = false;
        torrent.ObservedAtUnixSeconds = first;
        var legacy = omission == "uploaded" || omission.StartsWith("legacy-", StringComparison.Ordinal);
        if (legacy)
        {
            // Legacy stalled upload clocks permit a last-activity-only observation.
            torrent = new TorrentInfo
            {
                ClientInstanceId = torrent.ClientInstanceId,
                Hash = torrent.Hash,
                Category = torrent.Category,
                State = torrent.State,
                AddedOn = torrent.AddedOn,
                CompletionOn = torrent.CompletionOn,
                LastActivity = torrent.LastActivity,
                Uploaded = torrent.Uploaded,
                SavePath = torrent.SavePath,
                ContentPath = torrent.ContentPath,
                Progress = 1,
                AmountLeft = 0,
                UploadSpeed = 0,
                IsPrivate = false,
                ObservedAtUnixSeconds = first
            };
        }
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object, new StalledUploadTracker(clock), clock);
        Assert.False(await service.SeedingLimitsMetAsync(torrent));
        clock.Now = clock.Now.AddSeconds(70);
        var partial = new TorrentInfo
        {
            ClientInstanceId = torrent.ClientInstanceId,
            Hash = torrent.Hash,
            Category = torrent.Category,
            State = torrent.State,
            AddedOn = torrent.AddedOn,
            CompletionOn = omission == "completion" ? 0 : torrent.CompletionOn,
            LastActivity = omission == "activity" ? 0 : torrent.LastActivity,
            SavePath = omission == "save-path" ? "" : torrent.SavePath,
            ContentPath = omission == "content-path" ? "" : torrent.ContentPath,
            Progress = 1,
            IsPrivate = false,
            ObservedAtUnixSeconds = clock.Now.ToUnixTimeSeconds()
        };
        if (!omission.EndsWith("remaining", StringComparison.Ordinal)) partial.AmountLeft = 0;
        if (!omission.EndsWith("upload-speed", StringComparison.Ordinal)) partial.UploadSpeed = 0;
        if (omission != "uploaded") partial.Uploaded = torrent.Uploaded;
        if (!legacy) { partial.NumSeeds = 0; partial.NumLeechs = 0; }
        Assert.False(await service.SeedingLimitsMetAsync(partial));
        if (omission.EndsWith("upload-speed", StringComparison.Ordinal) || omission.EndsWith("remaining", StringComparison.Ordinal))
        {
            Assert.Null(service.IdleSeedingLimitAt(partial, trackers, clock.Now));
            var expectedBlocker = omission.EndsWith("remaining", StringComparison.Ordinal) ? "torrent.invalid-evidence" : "seeding.limit";
            Assert.Contains((await service.EvaluateRemovalAsync(partial, TorrentRemovalIntent.SeedingLimit)).Blockers,
                blocker => blocker.Code == expectedBlocker);
        }
        Assert.Equal(first, db.TorrentTimers.AsNoTracking().Single().StartedAtUtc);
        clock.Now = clock.Now.AddSeconds(1);
        torrent.ObservedAtUnixSeconds = clock.Now.ToUnixTimeSeconds();
        Assert.True(await service.SeedingLimitsMetAsync(torrent));
        torrent.Uploaded++;
        clock.Now = clock.Now.AddSeconds(1);
        torrent.ObservedAtUnixSeconds = clock.Now.ToUnixTimeSeconds();
        Assert.False(await service.SeedingLimitsMetAsync(torrent));
        Assert.Equal(torrent.ObservedAtUnixSeconds, db.TorrentTimers.AsNoTracking().Single().StartedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshInterruptionFencesDelayedFirstObservationWithoutResettingSibling(bool direct)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var item = Item();
        var sibling = Item();
        sibling.Hash = "sibling";
        Assert.NotNull(PersistedTorrentTimers.Observe(db, sibling, PersistedTorrentTimers.Upload, "idle", 100, 100, 60));
        if (direct) PersistedTorrentTimers.Forget(db, item, 120, PersistedTorrentTimers.Upload);
        else
        {
            item.State = "checkingUP";
            await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [item, sibling], 120, default);
        }
        using var delayed = fixture.Open();
        Assert.Null(PersistedTorrentTimers.Observe(delayed, item, PersistedTorrentTimers.Upload, "idle", 110, 110, 60));
        Assert.Single(delayed.TorrentTimers);
        var sameScanCandidate = Item();
        sameScanCandidate.Hash = "same-scan";
        Assert.NotNull(PersistedTorrentTimers.Observe(delayed, sameScanCandidate, PersistedTorrentTimers.Upload, "idle", 120, 120, 60));
        Assert.Equal(100, PersistedTorrentTimers.Observe(delayed, sibling, PersistedTorrentTimers.Upload, "idle", 121, 121, 60)!.StartedAtUtc);
        Assert.Equal(121, PersistedTorrentTimers.Observe(delayed, item, PersistedTorrentTimers.Upload, "idle", 121, 121, 60)!.StartedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContradictoryOrUnknownRemainingBytesCannotAccrueStallTimeOrErasePersistedDeadline(bool unknown)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        torrent.State = "stalledDL";
        torrent.Progress = .5;
        torrent.AmountLeft = 50;
        torrent.Downloaded = 50;
        torrent.LastActivity = 80;
        torrent.ObservedAtUnixSeconds = 100;
        Assert.Equal(140, DownloadStallTracker.ObserveDeadline(db, null, torrent, 100, 0, 60, additional: false));
        var json = Newtonsoft.Json.Linq.JObject.FromObject(torrent);
        if (unknown) json.Remove("amount_left");
        else json["amount_left"] = 0;
        var partial = json.ToObject<TorrentInfo>()!;
        partial.ClientInstanceId = torrent.ClientInstanceId;
        partial.ObservedAtUnixSeconds = 200;
        Assert.Null(DownloadStallTracker.ObserveDeadline(db, null, partial, 200, 0, 60, additional: false));
        Assert.Equal(140, db.TorrentTimers.AsNoTracking().Single().ExpiresAtUtc);
        torrent.ObservedAtUnixSeconds = 201;
        Assert.Equal(140, DownloadStallTracker.ObserveDeadline(db, null, torrent, 201, 0, 60, additional: false));
    }

    [Fact]
    public void PartialPayloadObservationCannotAccrueAdditionalStallTime()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        torrent.State = "stalledDL";
        torrent.Progress = .5;
        torrent.AmountLeft = 50;
        torrent.Downloaded = 50;
        torrent.LastActivity = 80;
        torrent.ObservedAtUnixSeconds = 100;
        Assert.Equal(160, DownloadStallTracker.ObserveDeadline(db, null, torrent, 100, 0, 60, additional: true));
        var partial = new TorrentInfo
        {
            Hash = torrent.Hash,
            AddedOn = torrent.AddedOn,
            ClientInstanceId = torrent.ClientInstanceId,
            Category = torrent.Category,
            State = torrent.State,
            Progress = .5,
            AmountLeft = 50,
            LastActivity = 80,
            ObservedAtUnixSeconds = 200
        };
        Assert.Null(DownloadStallTracker.ObserveDeadline(db, null, partial, 200, 0, 60, additional: true));
        Assert.Equal(100, db.TorrentTimers.AsNoTracking().Single().StartedAtUtc);
        torrent.ObservedAtUnixSeconds = 201;
        Assert.Equal(160, DownloadStallTracker.ObserveDeadline(db, null, torrent, 201, 0, 60, additional: true));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1000L)]
    public async Task MissingNativeActivityUsesPersistentVerifiedIdleFallback(long activity)
    {
        using var fixture = new Fixture();
        var torrent = Item();
        torrent.State = "stalledDL";
        torrent.Progress = .5;
        torrent.Downloaded = 50;
        torrent.AmountLeft = 50;
        torrent.DownloadSpeed = 0;
        torrent.SavePath = "/downloads";
        torrent.ContentPath = "/downloads/example";
        torrent.LastActivity = activity;
        torrent.ObservedAtUnixSeconds = 100;
        var client = new TorrentClientInstanceConfig { TorrentScanIntervalSeconds = 5 };
        using (var db = fixture.Open())
            Assert.Equal(160, DownloadStallTracker.ObserveDeadline(db, client, torrent, 100, 0, 60, additional: false));
        using var reopened = fixture.Open();
        torrent.ObservedAtUnixSeconds = 200;
        Assert.Equal(160, DownloadStallTracker.ObserveDeadline(reopened, client, torrent, 200, 0, 60, additional: false));
        torrent.Downloaded = 60;
        torrent.AmountLeft = 40;
        torrent.ObservedAtUnixSeconds = 201;
        Assert.Equal(261, DownloadStallTracker.ObserveDeadline(reopened, client, torrent, 201, 0, 60, additional: false));
        torrent.LastActivity = 190;
        torrent.ObservedAtUnixSeconds = 210;
        Assert.Equal(250, DownloadStallTracker.ObserveDeadline(reopened, client, torrent, 210, 0, 60, additional: false));
        Assert.Equal(201, reopened.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.DownloadBaseObservation).StartedAtUtc);
        torrent.LastActivity = 0;
        torrent.ObservedAtUnixSeconds = 215;
        Assert.Equal(261, DownloadStallTracker.ObserveDeadline(reopened, client, torrent, 215, 0, 60, additional: false));
        torrent.LastActivity = 220;
        torrent.ObservedAtUnixSeconds = 225;
        Assert.Equal(280, DownloadStallTracker.ObserveDeadline(reopened, client, torrent, 225, 0, 60, additional: false));
        Assert.Equal(0, reopened.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.DownloadBaseObservation).StartedAtUtc);
        torrent.LastActivity = 0;
        torrent.ObservedAtUnixSeconds = 230;
        Assert.Equal(290, DownloadStallTracker.ObserveDeadline(reopened, client, torrent, 230, 0, 60, additional: false));
        var unknown = new TorrentInfo { ClientInstanceId = "one", Hash = "unknown", AddedOn = 1, Category = "tv", Progress = .5, AmountLeft = 50, State = "stalledDL", DownloadSpeed = 0, SavePath = "/downloads", ContentPath = "/downloads/unknown", ObservedAtUnixSeconds = 210 };
        Assert.Null(DownloadStallTracker.ObserveDeadline(reopened, client, unknown, 210, 0, 60, additional: false));
    }

    [Fact]
    public async Task ReopenedWorkerAndFinalAuthorizationUseSameUploadDeadlineWithoutWaivingHnr()
    {
        using var fixture = new Fixture();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new()
        {
            Host = "fixture",
            TorrentScanIntervalSeconds = 5,
            CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60 }
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var trackers = new List<TorrentTracker> { new() { Url = "https://tracker.example/announce", Status = 4, Msg = "Timed out" } };
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(trackers);
        var clock = new TestClock { Now = DateTimeOffset.UtcNow.AddMinutes(-3) };
        var torrent = Item();
        torrent.IsPrivate = false;
        torrent.AddedOn = clock.Now.AddHours(-2).ToUnixTimeSeconds();
        torrent.ObservedAtUnixSeconds = clock.Now.ToUnixTimeSeconds();
        SeedingService Service(TorrentarrDbContext db) => new(NullLogger<SeedingService>.Instance, db, config,
            registry.Object, new StalledUploadTracker(clock), clock);
        using (var first = fixture.Open())
            Assert.False(await Service(first).SeedingLimitsMetAsync(torrent));

        clock.Now = clock.Now.AddMinutes(3);
        using var reopened = fixture.Open();
        var service = Service(reopened);
        Assert.False(await service.SeedingLimitsMetAsync(torrent));
        torrent.ObservedAtUnixSeconds = clock.Now.ToUnixTimeSeconds();
        Assert.True(await service.SeedingLimitsMetAsync(torrent));
        Assert.True((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit)).Allowed);

        torrent.IsPrivate = true;
        config.TorrentClients["one"].Trackers = [new()
        {
            Uri = "https://tracker.example", Protection = new() { Enabled = true, CompletionMode = "time", FulfillmentHours = 168 }
        }];
        var guarded = await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit);
        Assert.Contains(guarded.Blockers, b => b.Code.StartsWith("hnr.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, 0, 0, 0)]
    [InlineData(false, 0, 0, 0)]
    [InlineData(true, 1, null, 0)]
    [InlineData(false, 1, null, 0)]
    [InlineData(true, null, null, 10)]
    [InlineData(false, null, null, 10)]
    public async Task LegacyUploadDeadlineRestartsAfterIneligibleObservation(bool prune, int? seeds, int? leechers, long speed)
    {
        using var fixture = new Fixture();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new()
        {
            Host = "fixture",
            TorrentScanIntervalSeconds = 5,
            CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60 }
        };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var clock = new TestClock { Now = DateTimeOffset.UtcNow.AddMinutes(-3) };
        var start = clock.Now.ToUnixTimeSeconds();
        TorrentInfo Observation(long offset, int? observedSeeds = null, int? observedLeechers = null, long uploadSpeed = 0)
        {
            var torrent = new TorrentInfo
            {
                ClientInstanceId = "one",
                Hash = "example",
                AddedOn = start - 300,
                Category = "tv",
                State = "stalledUP",
                Progress = 1,
                AmountLeft = 0,
                Uploaded = 0,
                IsPrivate = false,
                ObservedAtUnixSeconds = start + offset,
                UploadSpeed = uploadSpeed
            };
            if (observedSeeds.HasValue) torrent.NumSeeds = observedSeeds.Value;
            if (observedLeechers.HasValue) torrent.NumLeechs = observedLeechers.Value;
            return torrent;
        }
        using var db = fixture.Open();
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config,
            registry.Object, new StalledUploadTracker(clock), clock);
        Assert.False(await service.SeedingLimitsMetAsync(Observation(0)));
        Assert.Equal(start, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.LegacyUpload).StartedAtUtc);
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(start + 30);
        var interrupted = Observation(30, seeds, leechers, speed);
        if (prune)
            await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [interrupted], start + 30, default);
        else
            Assert.False(await service.SeedingLimitsMetAsync(interrupted));
        var marker = db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.LegacyUpload);
        var interruptedByActivity = seeds > 0 || leechers > 0 || speed > 0;
        Assert.Equal(interruptedByActivity ? (0L, 0L, start + 30) : (start, start + 60, start),
            (marker.StartedAtUtc, marker.ExpiresAtUtc, marker.ObservedAtUtc));

        clock.Now = DateTimeOffset.FromUnixTimeSeconds(start + 65);
        Assert.Equal(!interruptedByActivity, await service.SeedingLimitsMetAsync(Observation(65)));
        var expectedStart = interruptedByActivity ? start + 65 : start;
        Assert.Equal(expectedStart, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.LegacyUpload).StartedAtUtc);
        // An older observation must not erase the fresh interval.
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [interrupted], start + 30, default);
        Assert.Equal(expectedStart, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.LegacyUpload).StartedAtUtc);
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(start + 125);
        Assert.True(await service.SeedingLimitsMetAsync(Observation(125)));
    }

    [Theory]
    [InlineData("tags-failed")]
    [InlineData("removal-failed")]
    [InlineData("tags-missing")]
    [InlineData("removal-missing")]
    [InlineData("privacy-failed")]
    public async Task SecondaryAutomationReadsPreserveTimersWithoutAuthoritativeAbsence(string operation)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["tv"] };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = client.Object });
        var clock = new TestClock { Now = DateTimeOffset.UtcNow.AddMinutes(-3) };
        var first = clock.Now.ToUnixTimeSeconds();
        var torrent = Item();
        torrent.AddedOn = first - 3600;
        torrent.IsPrivate = operation == "privacy-failed" ? null : false;
        foreach (var kind in new[] { PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload, PersistedTorrentTimers.DownloadObservation })
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first, first, 60));
        clock.Now = clock.Now.AddSeconds(30);
        torrent.ObservedAtUnixSeconds = clock.Now.ToUnixTimeSeconds();
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object, new StalledUploadTracker(clock), clock);
        var inventory = client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()));
        if (operation is "tags-failed" or "removal-failed")
            inventory.ThrowsAsync(new HttpRequestException("synthetic inventory read failure"));
        else
            inventory.ReturnsAsync([]);
        client.Setup(c => c.GetTorrentPropertiesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("synthetic privacy read failure"));
        client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        if (operation == "tags-failed")
            await Assert.ThrowsAsync<AggregateException>(() => service.UpdateSeedingTagsAsync("tv"));
        else if (operation == "tags-missing")
            await service.UpdateSeedingTagsAsync("tv");
        else if (operation.StartsWith("removal", StringComparison.Ordinal))
            await service.RemoveCompletedTorrentsAsync("tv");
        else
            await service.ApplySeedingLimitsAsync(torrent);
        var rows = db.TorrentTimers.AsNoTracking().ToList();
        Assert.All(rows, row => Assert.Equal((first, first + 60), (row.StartedAtUtc, row.ExpiresAtUtc)));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("mismatched")]
    [InlineData("timeout")]
    [InlineData("shutdown")]
    public async Task InventoryObservationSeparatesCategoryScopeAndClientFailure(string operation)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var clock = new TestClock { Now = DateTimeOffset.UtcNow.AddMinutes(-3) };
        var first = clock.Now.ToUnixTimeSeconds();
        var firstTorrent = Item();
        firstTorrent.AddedOn = first - 3600;
        var sibling = Item();
        sibling.AddedOn = firstTorrent.AddedOn;
        sibling.Hash = "sibling";
        sibling.Category = "movies";
        var other = Item();
        other.AddedOn = firstTorrent.AddedOn;
        other.ClientInstanceId = "other";
        foreach (var torrent in new[] { firstTorrent, sibling, other })
            foreach (var kind in new[] { PersistedTorrentTimers.DownloadObservation, PersistedTorrentTimers.Upload, PersistedTorrentTimers.Download })
                Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first, first, 60));
        clock.Now = clock.Now.AddSeconds(30);
        var client = new Mock<ITorrentClient>();
        using var cancellation = new CancellationTokenSource();
        var read = client.Setup(c => c.GetTorrentsAsync("tv", null, It.IsAny<CancellationToken>()));
        if (operation == "success") read.ReturnsAsync([]);
        else if (operation == "mismatched")
        {
            // Wrong-scope row looks like a replacement incarnation of the previously observed torrent.
            var wrong = Item();
            wrong.AddedOn = firstTorrent.AddedOn + 1;
            wrong.Category = "movies";
            read.ReturnsAsync([wrong]);
        }
        else read.ThrowsAsync(new OperationCanceledException("synthetic interruption"));
        if (operation == "shutdown") cancellation.Cancel();
        if (operation == "success")
            await AutomationInventoryObservation.ReadAsync(db, new TorrentarrConfig(), "one", client.Object, "tv", clock, cancellation.Token, NullLogger.Instance);
        else if (operation == "mismatched")
            await Assert.ThrowsAsync<IOException>(() => AutomationInventoryObservation.ReadAsync(db, new TorrentarrConfig(), "one", client.Object, "tv", clock, cancellation.Token, NullLogger.Instance));
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AutomationInventoryObservation.ReadAsync(db, new TorrentarrConfig(), "one", client.Object, "tv", clock, cancellation.Token, NullLogger.Instance));
        var rows = db.TorrentTimers.AsNoTracking().ToList();
        Assert.All(rows, row =>
        {
            Assert.Equal(first + 60, row.ExpiresAtUtc);
        });
    }

    [Theory]
    [InlineData("stalledDL", "pausedDL", "tv", "", true)]
    [InlineData("stalledDL", "stoppedDL", "tv", "", true)]
    [InlineData("stalledDL", "queuedDL", "tv", "", true)]
    [InlineData("stalledDL", "checkingDL", "tv", "", true)]
    [InlineData("stalledDL", "uploading", "tv", "", true)]
    [InlineData("stalledDL", "stalledDL", "tv", TorrentTags.FreeSpacePaused, true)]
    [InlineData("metaDL", "metaDL", "tv", TorrentTags.Ignored, true)]
    [InlineData("stalledDL", "stalledDL", "movies", "", true)]
    [InlineData("stalledDL", "stalledDL", "tv", "", false)]
    [InlineData("stalledDL", "downloading", "tv", "", false)]
    [InlineData("metaDL", "forcedMetaDL", "tv", "", false)]
    public async Task AuthoritativeInventoryFencesDefiniteAdditionalStallInterruptions(string priorState, string observedState,
        string category, string tags, bool interrupted)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var first = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120;
        var torrent = Item();
        torrent.AddedOn = first - 3600;
        torrent.Progress = 0.3;
        torrent.State = priorState;
        var kind = DownloadStallTracker.IsMetadata(torrent) ? PersistedTorrentTimers.MetadataObservation : PersistedTorrentTimers.DownloadObservation;
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first, first, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Download, "base", first, first, 60));
        torrent.State = observedState;
        torrent.Category = category;
        torrent.Tags = tags;
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [torrent], first + 20, default);
        var row = db.TorrentTimers.AsNoTracking().Single(t => t.Kind == kind);
        Assert.Equal(interrupted ? 0 : first, row.StartedAtUtc);
        Assert.Equal(first + 60, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
        torrent.State = priorState;
        torrent.Category = "tv";
        torrent.Tags = "";
        var after = PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first + 21, first + 21, 60);
        Assert.Equal(interrupted ? first + 21 : first, Assert.IsType<Torrentarr.Infrastructure.Database.Models.TorrentTimer>(after).StartedAtUtc);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AuthoritativeInventoryFencesUploadCategoryChange(bool legacy, bool changed)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var first = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120;
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            ClientInstanceId = "one",
            AddedOn = first - 3600,
            Category = "tv",
            State = "stalledUP",
            Progress = 1,
            UploadSpeed = 0,
            AmountLeft = 0,
            Uploaded = 0
        };
        if (!legacy) { torrent.NumSeeds = 0; torrent.NumLeechs = 0; }
        var kind = legacy ? PersistedTorrentTimers.LegacyUpload : PersistedTorrentTimers.Upload;
        Assert.True(legacy ? SeedingService.CanObserveLegacyUpload(torrent, torrent.State)
            : StalledUploadTracker.CanObserveDisconnected(torrent, torrent.State));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first, first, 60));
        torrent.Category = changed ? "movies" : "tv";
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [torrent], first + 20, default);
        Assert.Equal(changed ? 0 : first, db.TorrentTimers.AsNoTracking().Single().StartedAtUtc);
        torrent.Category = "tv";
        var restarted = PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first + 21, first + 21, 60);
        Assert.Equal(changed ? first + 21 : first, Assert.IsType<Torrentarr.Infrastructure.Database.Models.TorrentTimer>(restarted).StartedAtUtc);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0.5, false)]
    [InlineData(1.0, true)]
    public async Task DownloadingInventoryOnlyFencesKnownHealthyAvailability(double? availability, bool interrupted)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        torrent.State = "downloading";
        torrent.Progress = 0.3;
        if (availability.HasValue) torrent.Availability = availability.Value;
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.DownloadObservation, "fixture", 100, 100, 60));
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [torrent], 120, default);
        Assert.Equal(interrupted ? 0 : 100, db.TorrentTimers.AsNoTracking().Single().StartedAtUtc);
    }

    [Theory]
    [InlineData("forcedDL", 0.3, true)]
    [InlineData("downloading", 1.0, true)]
    [InlineData("downloading", 0.3, false)]
    [InlineData("unknown", 0.3, false)]
    public async Task PayloadObservationDoesNotCarryAcrossDefinitelyIneligibleArrStates(string observedState, double progress, bool interrupted)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        torrent.State = "stalledDL";
        torrent.Progress = 0.3;
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.DownloadObservation, "fixture", 100, 100, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Download, "base", 100, 100, 60));
        torrent.State = observedState;
        torrent.Progress = progress;
        torrent.Availability = 0.5;
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [torrent], 120, default);
        Assert.Equal(interrupted ? 0 : 100, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.DownloadObservation).StartedAtUtc);
        Assert.Equal(160, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
        torrent.State = "stalledDL";
        torrent.Progress = 0.3;
        Assert.Equal(interrupted ? 121 : 100,
            PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.DownloadObservation, "fixture", 121, 121, 60)!.StartedAtUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusyPendingReceiptFlushRetainsBothLatestInventoryInterruptions(bool uploadPending)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
        using var writer = fixture.Open();
        var download = Item();
        download.Hash = "download";
        download.State = "stalledDL";
        download.Progress = 0.3;
        var upload = Item();
        upload.Hash = "upload";
        var sibling = Item();
        sibling.ClientInstanceId = "second";
        Assert.NotNull(PersistedTorrentTimers.Observe(db, download, PersistedTorrentTimers.DownloadObservation, "fixture", 100, 100, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, download, PersistedTorrentTimers.Download, "base", 100, 100, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, upload, PersistedTorrentTimers.Upload, "fixture", 100, 100, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, sibling, PersistedTorrentTimers.Upload, "fixture", 100, 100, 60));
        PendingAdditionalStallReset.Record(db, "one", 110, NullLogger.Instance, upload: uploadPending);
        using (var held = writer.Database.BeginTransaction())
        {
            writer.Database.ExecuteSqlRaw("UPDATE torrentarr_timers SET ObservedAtUtc=ObservedAtUtc");
            download.State = "pausedDL";
            upload.State = "pausedUP";
            await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [download, upload], 120, default);
            held.Commit();
        }
        Assert.True(await PendingAdditionalStallReset.FlushAsync(db, "one", default, NullLogger.Instance, null));
        Assert.Null(PersistedTorrentTimers.Observe(db, download, PersistedTorrentTimers.DownloadObservation, "fixture", 115, 115, 60));
        Assert.Null(PersistedTorrentTimers.Observe(db, upload, PersistedTorrentTimers.Upload, "fixture", 115, 115, 60));
        Assert.Equal(121, PersistedTorrentTimers.Observe(db, download, PersistedTorrentTimers.DownloadObservation, "fixture", 121, 121, 60)!.StartedAtUtc);
        Assert.Equal(121, PersistedTorrentTimers.Observe(db, upload, PersistedTorrentTimers.Upload, "fixture", 121, 121, 60)!.StartedAtUtc);
        Assert.Equal(160, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
        Assert.Equal(160, db.TorrentTimers.AsNoTracking().Single(t => t.Client == "SECOND").ExpiresAtUtc);
    }

    [Fact]
    public async Task UnreadablePendingReceiptDoesNotLoseLatestInventoryInterruption()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var torrent = Item();
        torrent.State = "stalledDL";
        torrent.Progress = 0.3;
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.DownloadObservation, "fixture", 100, 100, 60));
        PendingAdditionalStallReset.Record(db, "one", 110, NullLogger.Instance, upload: true);
        var folder = Assert.Single(Directory.GetDirectories(db.Database.GetDbConnection().DataSource + ".stall-interruptions"));
        var invalid = Path.Combine(folder, "invalid.pending");
        File.WriteAllText(invalid, "");
        torrent.State = "pausedDL";
        await Assert.ThrowsAsync<InvalidDataException>(() => PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [torrent], 120, default));
        File.Delete(invalid);
        Assert.True(await PendingAdditionalStallReset.FlushAsync(db, "one", default, NullLogger.Instance, null));
        Assert.Null(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.DownloadObservation, "fixture", 115, 115, 60));
        Assert.Equal(121, PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.DownloadObservation, "fixture", 121, 121, 60)!.StartedAtUtc);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task KnownFreeSpaceHoldFencesExistingUploadObservation(bool legacy, bool direct, bool noObservationTime)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var first = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120;
        var clock = new TestClock { Now = DateTimeOffset.FromUnixTimeSeconds(first + 20) };
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            ClientInstanceId = "one",
            AddedOn = first - 3600,
            Category = "tv",
            State = "stalledUP",
            Progress = 1,
            UploadSpeed = 0,
            AmountLeft = 0,
            Uploaded = 0,
            IsPrivate = false,
            ObservedAtUnixSeconds = noObservationTime ? 0 : first + 20
        };
        if (!legacy) { torrent.NumSeeds = 0; torrent.NumLeechs = 0; }
        var kind = legacy ? PersistedTorrentTimers.LegacyUpload : PersistedTorrentTimers.Upload;
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first, first, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Download, "base", first, first, 60));
        if (direct)
        {
            var config = new TorrentarrConfig();
            config.TorrentClients["one"] = new() { Host = "fixture", CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60 } };
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTorrentTrackersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient("one")).Returns(client.Object);
            MaintenancePersistence.Write(db, FreeSpacePauseGuard.Key(torrent), new PauseAttribution { Owned = true, AddedOn = torrent.AddedOn });
            var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object, new StalledUploadTracker(clock), clock);
            Assert.False(await service.SeedingLimitsMetAsync(torrent));
            MaintenancePersistence.Write(db, FreeSpacePauseGuard.Key(torrent), new PauseAttribution());
        }
        else
        {
            torrent.Tags = TorrentTags.FreeSpacePaused;
            await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [torrent], first + 20, default);
            torrent.Tags = "";
        }
        Assert.Equal(0, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == kind).StartedAtUtc);
        Assert.Equal(first + 60, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
        Assert.Equal(first + 21, PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first + 21, first + 21, 60)!.StartedAtUtc);
    }

    [Fact]
    public void FreshHostRegistrationLossFencesBothUploadObservationKinds()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var first = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120;
        var clock = new TestClock { Now = DateTimeOffset.FromUnixTimeSeconds(first) };
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", CategorySeeding = new() { RemoveTorrent = 2, MaxSeedingTime = 60 } };
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, Mock.Of<ITorrentClientRegistry>(), new StalledUploadTracker(clock), clock);
        var torrent = Item();
        torrent.AddedOn = first - 3600;
        torrent.ObservedAtUnixSeconds = first;
        var unavailable = new List<TorrentTracker> { new() { Tier = 0, Status = 5, Url = "https://tracker.example/announce", Msg = "Connection timed out." } };
        var rejected = new List<TorrentTracker> { new() { Tier = 0, Status = 5, Url = "https://tracker.example/announce", Msg = "Torrent not found." } };
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(first + 60), service.IdleSeedingLimitAt(torrent, unavailable, clock.Now));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.LegacyUpload, "fixture", first, first, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Download, "base", first, first, 60));
        clock.Now = clock.Now.AddSeconds(20);
        torrent.ObservedAtUnixSeconds = first + 20;
        Assert.Null(service.IdleSeedingLimitAt(torrent, rejected, clock.Now));
        Assert.All(db.TorrentTimers.AsNoTracking().Where(t => t.Kind != PersistedTorrentTimers.Download), row => Assert.Equal(0, row.StartedAtUtc));
        Assert.Equal(first + 60, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
        clock.Now = clock.Now.AddSeconds(1);
        torrent.ObservedAtUnixSeconds = first + 21;
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(first + 81), service.IdleSeedingLimitAt(torrent, unavailable, clock.Now));
    }

    [Theory]
    [InlineData(PersistedTorrentTimers.Upload, true, true)]
    [InlineData(PersistedTorrentTimers.LegacyUpload, true, true)]
    [InlineData(PersistedTorrentTimers.DownloadObservation, true, true)]
    [InlineData(PersistedTorrentTimers.MetadataObservation, true, true)]
    [InlineData(PersistedTorrentTimers.Upload, false, true)]
    [InlineData(PersistedTorrentTimers.LegacyUpload, false, true)]
    [InlineData(PersistedTorrentTimers.DownloadObservation, false, true)]
    [InlineData(PersistedTorrentTimers.MetadataObservation, false, true)]
    [InlineData(PersistedTorrentTimers.Upload, true, false)]
    [InlineData(PersistedTorrentTimers.LegacyUpload, false, false)]
    [InlineData(PersistedTorrentTimers.DownloadObservation, true, false)]
    [InlineData(PersistedTorrentTimers.MetadataObservation, false, false)]
    public async Task AuthoritativeInventoryFencesMatchingTaglessStorageHold(string kind, bool owned, bool matching)
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        var first = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120;
        var isDownload = kind is PersistedTorrentTimers.DownloadObservation or PersistedTorrentTimers.MetadataObservation;
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            ClientInstanceId = "one",
            Category = "tv",
            AddedOn = first - 3600,
            EndpointBinding = "fixture-endpoint",
            Progress = isDownload ? 0.3 : 1,
            State = kind == PersistedTorrentTimers.MetadataObservation ? "metaDL" : isDownload ? "stalledDL" : "stalledUP",
            Uploaded = 0
        };
        if (kind == PersistedTorrentTimers.Upload) { torrent.NumSeeds = 0; torrent.NumLeechs = 0; }
        var sibling = Item();
        sibling.ClientInstanceId = "second";
        sibling.Hash = torrent.Hash;
        sibling.AddedOn = torrent.AddedOn;
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first, first, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Download, "base", first, first, 60));
        Assert.NotNull(PersistedTorrentTimers.Observe(db, sibling, PersistedTorrentTimers.Upload, "fixture", first, first, 60));
        var key = FreeSpacePauseGuard.Key(torrent);
        MaintenancePersistence.Write(db, key, new PauseAttribution
        {
            Owned = owned,
            AddedOn = torrent.AddedOn,
            EndpointBinding = matching ? torrent.EndpointBinding : "previous-endpoint"
        });
        if (!owned)
        {
            db.TorrentLibrary.Add(new() { Hash = torrent.Hash, QbitInstance = "one", TorrentAddedOn = torrent.AddedOn, FreeSpacePaused = true });
            await db.SaveChangesAsync();
        }
        // Client attribution comes from the authoritative request, not the unannotated inventory row.
        torrent.ClientInstanceId = "";
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [torrent], first + 20, default);
        torrent.ClientInstanceId = "one";
        Assert.Equal(matching ? 0 : first, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == kind && t.Client == "ONE").StartedAtUtc);
        Assert.Equal(first + 60, db.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download).ExpiresAtUtc);
        Assert.Equal(first + 60, db.TorrentTimers.AsNoTracking().Single(t => t.Client == "SECOND").ExpiresAtUtc);
        MaintenancePersistence.Write(db, key, new PauseAttribution());
        if (!owned)
        {
            db.TorrentLibrary.Single(t => t.Hash == torrent.Hash && t.QbitInstance == "one").FreeSpacePaused = false;
            await db.SaveChangesAsync();
        }
        Assert.Equal(matching ? first + 21 : first, PersistedTorrentTimers.Observe(db, torrent, kind, "fixture", first + 21, first + 21, 60)!.StartedAtUtc);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    public async Task DelayedInventoryCannotInvalidateNewlyObservedIdentity(int secondsBetweenReads, bool replaceEndpoint)
    {
        using var fixture = new Fixture();
        await using var oldDb = fixture.Open();
        await using var newDb = fixture.Open();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "old" };
        var clock = new TestClock { Now = DateTimeOffset.FromUnixTimeSeconds(100) };
        var response = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = AutomationInventoryObservation.ReadAsync(oldDb, config, "one", null,
            () => response.Task, clock, default, NullLogger.Instance);
        clock.Now = clock.Now.AddSeconds(secondsBetweenReads);
        var observedAt = clock.Now.ToUnixTimeSeconds();
        var torrent = Item();
        torrent.AddedOn = observedAt;
        if (replaceEndpoint)
        {
            var next = new TorrentarrConfig();
            next.TorrentClients["one"] = new() { Host = "new" };
            config.Apply(next, 1);
            torrent.AddedOn = 1; // Even an identity with the original timestamp may represent a different endpoint.
        }
        Assert.NotNull(PersistedTorrentTimers.Observe(newDb, torrent, PersistedTorrentTimers.Upload, "idle", observedAt, observedAt, 60));
        clock.Now = clock.Now.AddSeconds(3);
        response.SetResult([]);
        if (replaceEndpoint) await Assert.ThrowsAsync<ConfigurationBusyException>(() => pending);
        else await pending;
        var saved = Assert.Single(newDb.TorrentTimers.AsNoTracking());
        Assert.Equal(observedAt + 60, saved.ExpiresAtUtc);
        // A later authoritative absence must still reset the timer.
        await AutomationInventoryObservation.ReadAsync(newDb, config, "one", null,
            () => Task.FromResult(new List<TorrentInfo>()), clock, default, NullLogger.Instance);
        Assert.Equal(0, Assert.Single(newDb.TorrentTimers.AsNoTracking()).ExpiresAtUtc);
    }

    [Fact]
    public async Task RetiredRegisteredInventoryCannotReconcileTimers()
    {
        using var fixture = new Fixture();
        await using var oldDb = fixture.Open();
        await using var newDb = fixture.Open();
        var config = new TorrentarrConfig();
        var clock = new TestClock { Now = DateTimeOffset.FromUnixTimeSeconds(100) };
        var client = new Mock<ITorrentClient>();
        var response = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).Returns(response.Task);
        using var registered = new RegisteredTorrentClient(client.Object);
        var pending = AutomationInventoryObservation.ReadAsync(oldDb, config, "one", registered, null, clock, default, NullLogger.Instance);
        registered.Dispose();
        var torrent = Item();
        Assert.NotNull(PersistedTorrentTimers.Observe(newDb, torrent, PersistedTorrentTimers.Upload, "idle", 100, 100, 60));
        response.SetResult([]);
        await Assert.ThrowsAnyAsync<ConfigurationBusyException>(() => pending);
        Assert.Equal(160, Assert.Single(newDb.TorrentTimers.AsNoTracking()).ExpiresAtUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InventoryRetainsRequestStartEvenWhenResponseIsDelayed(bool authoritative)
    {
        using var fixture = new Fixture();
        await using var db = fixture.Open();
        var clock = new TestClock { Now = DateTimeOffset.FromUnixTimeSeconds(100) };
        var item = Item();
        item.LastActivity = 80;
        var response = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = AutomationInventoryObservation.ReadAsync(db, new TorrentarrConfig(), "one", null,
            () => response.Task, clock, default, NullLogger.Instance, authoritative: authoritative);
        clock.Now = clock.Now.AddSeconds(3);
        response.SetResult([item]);
        var observed = Assert.Single(await pending);
        Assert.Equal((100L, 1L, 80L), (observed.ObservedAtUnixSeconds, observed.AddedOn, observed.LastActivity));
    }

    [Fact]
    public async Task BatchedInventoryReconciliationRechecksExactRowsAndKeepsLargeSnapshotsBounded()
    {
        using var fixture = new Fixture();
        using var writer = fixture.Open();
        writer.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
        const long observedAt = 2000, old = 1000;
        var rows = Enumerable.Range(0, 1200).Select(i => StoredTimer($"BULK-{i}", old)).ToList();
        rows.AddRange([
            StoredTimer("PRUNE", old, invalidated: true), StoredTimer("RECENT", observedAt - 1, invalidated: true),
            StoredTimer("RESURRECT", old, invalidated: true), StoredTimer("NEWER", old),
            StoredTimer("PRESENT", old, invalidated: true), StoredTimer("SAME-SECOND", observedAt),
            StoredTimer("UNKNOWN", old), StoredTimer("GENERATION", old),
            StoredTimer("GENERATION", observedAt + 1, addedOn: observedAt + 1),
            StoredTimer("BULK-0", old, client: "OTHER"), StoredTimer("BULK-0", old, kind: "UPLOAD"),
            StoredTimer("BULK-0", old, client: "one"), StoredTimer("NUL\0HASH", old),
            StoredTimer("NUL", observedAt + 1), StoredTimer("QUOTED-\"-\\-É", old)
        ]);
        writer.TorrentTimers.AddRange(rows);
        writer.SaveChanges();
        writer.ChangeTracker.Clear();
        var interceptor = new TimerBatchObserver(() =>
        {
            // Race both a delayed revival and newer evidence after the inventory snapshot but before the write.
            writer.Database.ExecuteSqlInterpolated($"""
                UPDATE torrentarr_timers SET ObservedAtUtc = {observedAt - 1}, StartedAtUtc = 1500, ExpiresAtUtc = 2100, Evidence = 'delayed'
                WHERE Client = 'ONE' AND Hash = 'RESURRECT' AND Kind = 'upload'
                """);
            writer.Database.ExecuteSqlInterpolated($"""
                UPDATE torrentarr_timers SET ObservedAtUtc = {observedAt + 1}, StartedAtUtc = {observedAt + 1}, ExpiresAtUtc = {observedAt + 61}, Evidence = 'newer'
                WHERE Client = 'ONE' AND Hash = 'NEWER' AND Kind = 'upload'
                """);
        });
        using var db = fixture.Open(interceptor);
        var present = Item(); present.Hash = "PRESENT"; present.State = "pausedUP";
        var unknown = new TorrentInfo { ClientInstanceId = "one", Hash = "UNKNOWN", AddedOn = 0 };
        var readded = Item(); readded.Hash = "GENERATION"; readded.AddedOn = observedAt + 1;
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", null, [present, unknown, readded], observedAt, default);

        var saved = db.TorrentTimers.AsNoTracking().ToList();
        TorrentTimer Read(string hash, string client = "ONE", long addedOn = 1, string kind = PersistedTorrentTimers.Upload)
            => Assert.Single(saved, t => t.Hash == hash && t.Client == client && t.AddedOn == addedOn && t.Kind == kind);
        void Reset(string hash) => Assert.Equal((observedAt, 0L, 0L, ""),
            (Read(hash).ObservedAtUtc, Read(hash).StartedAtUtc, Read(hash).ExpiresAtUtc, Read(hash).Evidence));
        Assert.Equal(1200, saved.Count(t => t.Client == "ONE" && t.Kind == PersistedTorrentTimers.Upload && t.Hash.StartsWith("BULK-", StringComparison.Ordinal)));
        Assert.All(saved.Where(t => t.Client == "ONE" && t.Kind == PersistedTorrentTimers.Upload && t.Hash.StartsWith("BULK-", StringComparison.Ordinal)),
            t => Assert.Equal((observedAt, 0L, 0L, ""), (t.ObservedAtUtc, t.StartedAtUtc, t.ExpiresAtUtc, t.Evidence)));
        foreach (var hash in new[] { "PRESENT", "SAME-SECOND", "RESURRECT", "GENERATION", "NUL\0HASH", "QUOTED-\"-\\-É" }) Reset(hash);
        Assert.DoesNotContain(saved, t => t.Hash == "PRUNE");
        Assert.Equal(observedAt - 1, Read("RECENT").ObservedAtUtc);
        Assert.Equal((observedAt + 1, observedAt + 1, "newer"), (Read("NEWER").ObservedAtUtc, Read("NEWER").StartedAtUtc, Read("NEWER").Evidence));
        Assert.Equal(old, Read("UNKNOWN").ObservedAtUtc);
        Assert.Equal(observedAt + 1, Read("GENERATION", addedOn: observedAt + 1).ObservedAtUtc);
        Assert.Equal(observedAt + 1, Read("NUL").ObservedAtUtc);
        Assert.Equal(old, Read("BULK-0", client: "OTHER").ObservedAtUtc);
        Assert.Equal(old, Read("BULK-0", kind: "UPLOAD").ObservedAtUtc);
        Assert.Equal(old, Read("BULK-0", client: "one").ObservedAtUtc);
        Assert.Equal(1, interceptor.Updates);
        Assert.Equal(1, interceptor.Prunes);
        Assert.InRange(interceptor.MaximumParameters, 1, 10);
    }

    [Fact]
    public async Task BatchedCategoryInventoryCannotPruneOmittedOrUnknownIdentity()
    {
        using var fixture = new Fixture();
        using var db = fixture.Open();
        db.TorrentTimers.AddRange(StoredTimer("PRESENT", 100), StoredTimer("OMITTED", 100, invalidated: true), StoredTimer("UNKNOWN", 100));
        db.SaveChanges();
        db.ChangeTracker.Clear();
        var present = Item(); present.Hash = "PRESENT"; present.State = "pausedUP";
        var unknown = new TorrentInfo { ClientInstanceId = "one", Hash = "UNKNOWN", AddedOn = 0 };
        await Assert.ThrowsAsync<IOException>(() => PersistedTorrentTimers.ForgetMissingAsync(db, "one", "tv", [present, new TorrentInfo { Hash = " " }], 1000, default));
        Assert.All(db.TorrentTimers.AsNoTracking(), t => Assert.Equal(100L, t.ObservedAtUtc));
        await PersistedTorrentTimers.ForgetMissingAsync(db, "one", "tv", [present, unknown], 1000, default);
        var rows = db.TorrentTimers.AsNoTracking().ToDictionary(t => t.Hash);
        Assert.Equal((1000L, 0L), (rows["PRESENT"].ObservedAtUtc, rows["PRESENT"].StartedAtUtc));
        Assert.Equal((100L, 0L), (rows["OMITTED"].ObservedAtUtc, rows["OMITTED"].StartedAtUtc));
        Assert.Equal((100L, 99L), (rows["UNKNOWN"].ObservedAtUtc, rows["UNKNOWN"].StartedAtUtc));
    }

    private static TorrentTimer StoredTimer(string hash, long observed, bool invalidated = false, string client = "ONE",
        long addedOn = 1, string kind = PersistedTorrentTimers.Upload) => new()
        {
            Client = client,
            Hash = hash,
            AddedOn = addedOn,
            Kind = kind,
            Category = "tv",
            ObservedAtUtc = observed,
            StartedAtUtc = invalidated ? 0 : observed - 1,
            ExpiresAtUtc = invalidated ? 0 : observed + 59,
            Evidence = invalidated ? "" : "fixture"
        };

    private sealed class TimerBatchObserver(Action beforeUpdate) : DbCommandInterceptor
    {
        public int Updates { get; private set; }
        public int Prunes { get; private set; }
        public int MaximumParameters { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("WITH interrupted AS", StringComparison.Ordinal))
            {
                if (++Updates == 1) beforeUpdate();
                MaximumParameters = Math.Max(MaximumParameters, command.Parameters.Count);
            }
            else if (command.CommandText.Contains("DELETE FROM torrentarr_timers", StringComparison.Ordinal))
            {
                Prunes++;
                MaximumParameters = Math.Max(MaximumParameters, command.Parameters.Count);
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static TorrentInfo Item() => new()
    {
        ClientInstanceId = "one",
        Hash = "example",
        AddedOn = 1,
        Category = "tv",
        State = "stalledUP",
        Progress = 1,
        AmountLeft = 0,
        UploadSpeed = 0,
        Uploaded = 0,
        NumSeeds = 0,
        NumLeechs = 0
    };

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("torrentarr-timers-").FullName;
        public string DirectoryPath => _directory;

        public TorrentarrDbContext Open(params IInterceptor[] interceptors) => OpenCore(null, interceptors);
        public TorrentarrDbContext OpenLogged(Action<string> log) => OpenCore(log, []);
        private TorrentarrDbContext OpenCore(Action<string>? log, IInterceptor[] interceptors)
        {
            var builder = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(_directory, "test.db")};Pooling=False").AddInterceptors(interceptors);
            if (log != null) builder.LogTo(log, Microsoft.Extensions.Logging.LogLevel.Error);
            var db = new TorrentarrDbContext(builder.Options);
            db.Database.EnsureCreated();
            return db;
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}

using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;
using Torrentarr.Infrastructure.Tests.Database;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Tests.Services;

public class DbTorrentCacheServiceTests
{
    [Fact]
    public void SQLiteStateSurvivesPassAndServiceRestartWithoutRetainingInventoryOrOtherIncarnations()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var config = new TorrentarrConfig();
        DbTorrentCacheService NewCache(string owner = "worker:Fixture") =>
            new(provider.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<DbTorrentCacheService>.Instance, owner);
        var torrent = new TorrentInfo
        {
            ClientInstanceId = "one",
            Hash = "AABB",
            AddedOn = 42,
            Category = "fixture",
            Name = "Current name",
            EndpointBinding = new string('A', 64),
            ContentPath = "/fixture/pack",
            SavePath = "/fixture"
        };
        var first = NewCache();
        using (first.BeginPass())
        using (first.BeginObservation(db, torrent))
        {
            first.GetName("one", "AABB").Should().Be("Current name");
            first.GetCategory("one", "AABB").Should().Be("fixture");
            first.MarkFileFiltered("one", "aabb");
            first.MarkFilePrioritiesApplied("ONE", "AABB");
            first.AddToIgnoreCache("one", "AABB", TimeSpan.FromMinutes(5));
            first.MarkAllowlistRetry("one", "AABB");
            first.DiagnosticChanged("one", "AABB", "fixture", "evidence").Should().BeTrue();
            first.SetName("one", "AABB", "Observed name");
            first.SetCategory("one", "AABB", "fixture");
        }
        first.GetName("one", "AABB").Should().BeNull();
        first.IsFileFiltered("one", "AABB").Should().BeFalse();
        db.MaintenanceState.AsNoTracking().Single().Data.Should().NotContain("Observed name");
        using (first.BeginObservation(db, torrent))
        {
            first.IsFileFiltered("one", "AABB").Should().BeTrue();
            first.AreFilePrioritiesApplied("one", "AABB").Should().BeTrue();
        }
        var restarted = NewCache();
        using (restarted.BeginObservation(db, torrent))
        {
            // A changed file inventory while offline cannot inherit positive flags.
            restarted.IsFileFiltered("one", "AABB").Should().BeFalse();
            restarted.AreFilePrioritiesApplied("one", "AABB").Should().BeFalse();
            restarted.IsInIgnoreCache("one", "AABB").Should().BeTrue();
            restarted.IsAllowlistRetryCoolingDown("one", "AABB", TimeSpan.FromMinutes(5)).Should().BeTrue();
            restarted.DiagnosticChanged("one", "AABB", "fixture", "evidence").Should().BeFalse();
            restarted.IsFileFiltered("two", "AABB").Should().BeFalse();
            restarted.GetName("one", "AABB").Should().Be("Current name");
        }
        var separate = NewCache("worker:Other");
        using (separate.BeginObservation(db, torrent))
            separate.IsFileFiltered("one", "AABB").Should().BeFalse();
        torrent.AddedOn++;
        using (restarted.BeginObservation(db, torrent))
        {
            restarted.IsFileFiltered("one", "AABB").Should().BeFalse();
            restarted.IsInIgnoreCache("one", "AABB").Should().BeFalse();
        }
        torrent.AddedOn--;
        using (restarted.BeginObservation(db, torrent))
            restarted.IsFileFiltered("one", "AABB").Should().BeFalse();
    }

    [Fact]
    public void PolicyChangesAndMalformedStateRequireFreshChecks()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var config = new TorrentarrConfig();
        var cache = new DbTorrentCacheService(provider.GetRequiredService<IServiceScopeFactory>(), config,
            NullLogger<DbTorrentCacheService>.Instance, "host");
        var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = "AABB", AddedOn = 42, EndpointBinding = new string('A', 64) };
        using (cache.BeginObservation(db, torrent)) cache.MarkFileFiltered("one", "AABB");
        db.Database.ExecuteSqlRaw("UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.Filtered','true')");
        using (cache.BeginObservation(db, torrent)) cache.IsFileFiltered("one", "AABB").Should().BeFalse();
        using (cache.BeginObservation(db, torrent)) cache.MarkFileFiltered("one", "AABB");
        config.Settings.IgnoreTorrentsYoungerThan++;
        using (cache.BeginObservation(db, torrent)) cache.IsFileFiltered("one", "AABB").Should().BeFalse();
        db.Database.ExecuteSqlRaw("UPDATE torrentarr_maintenance_state SET Data='invalid-json'");
        using (cache.BeginObservation(db, torrent)) cache.IsFileFiltered("one", "AABB").Should().BeFalse();
        db.MaintenanceState.AsNoTracking().Single().Data.Should().NotBe("invalid-json");
        using (cache.BeginObservation(db, torrent)) cache.MarkFileFiltered("one", "AABB");
        torrent.EndpointBinding = null;
        using (cache.BeginObservation(db, torrent)) cache.IsFileFiltered("one", "AABB").Should().BeFalse();
    }
    [Fact]
    public void PublicationAndUncommittedCacheCannotProvidePositiveFileEvidence()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var config = new TorrentarrConfig();
        DbTorrentCacheService NewCache() => new(provider.GetRequiredService<IServiceScopeFactory>(), config,
            NullLogger<DbTorrentCacheService>.Instance, "host");
        var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = "AABB", AddedOn = 42, EndpointBinding = new string('A', 64) };
        var cache = NewCache();
        using (cache.BeginObservation(db, torrent)) cache.MarkFileFiltered("one", "AABB");
        config.Apply(new TorrentarrConfig(), config.LatestRevision + 1);
        using (cache.BeginObservation(db, torrent)) cache.IsFileFiltered("one", "AABB").Should().BeFalse();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_cache BEFORE UPDATE ON torrentarr_maintenance_state BEGIN SELECT RAISE(ABORT, 'fixture'); END;");
        using (cache.BeginObservation(db, torrent)) cache.MarkFileFiltered("one", "AABB");
        using (cache.BeginObservation(db, torrent)) cache.IsFileFiltered("one", "AABB").Should().BeFalse();
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_cache");
        var sibling = NewCache();
        using (cache.BeginObservation(db, torrent))
        {
            cache.MarkFileFiltered("one", "AABB");
            using (sibling.BeginObservation(db, torrent))
                sibling.AddToIgnoreCache("one", "AABB", TimeSpan.FromMinutes(5));
        }
        // The stale whole-observation acknowledgement must not overwrite the newer sibling.
        using (sibling.BeginObservation(db, torrent))
        {
            sibling.IsInIgnoreCache("one", "AABB").Should().BeTrue();
            sibling.IsFileFiltered("one", "AABB").Should().BeFalse();
        }
    }

    [Fact]
    public void BusyCacheUpdateDoesNotLogErrorOrRetainInvalidatedPositiveState()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-cache-");
        try
        {
            var errors = new List<string>();
            var connectionString = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite(connectionString).LogTo(errors.Add, Microsoft.Extensions.Logging.LogLevel.Error).Options);
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            db.Database.SetCommandTimeout(4);
            using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
            var cache = new DbTorrentCacheService(provider.GetRequiredService<IServiceScopeFactory>(), new TorrentarrConfig(),
                NullLogger<DbTorrentCacheService>.Instance, "host");
            var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = "AABB", AddedOn = 42, EndpointBinding = new string('A', 64) };
            using (cache.BeginObservation(db, torrent))
            {
                cache.MarkFileFiltered("one", "AABB");
                cache.MarkFilePrioritiesApplied("one", "AABB");
            }
            var original = db.MaintenanceState.AsNoTracking().Single().Data;
            using var writer = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
            using (var transaction = writer.Database.BeginTransaction())
            {
                writer.Database.ExecuteSqlRaw("UPDATE torrentarr_maintenance_state SET Data=Data");
                using (cache.BeginObservation(db, torrent))
                {
                    cache.IsFileFiltered("one", "AABB").Should().BeTrue();
                    cache.InvalidateFileFiltering("one", "AABB");
                }
                transaction.Commit();
            }
            db.MaintenanceState.AsNoTracking().Single().Data.Should().Be(original);
            errors.Should().BeEmpty();
            db.Database.GetCommandTimeout().Should().Be(4);
            using (cache.BeginObservation(db, torrent))
            {
                cache.IsFileFiltered("one", "AABB").Should().BeFalse();
                cache.AreFilePrioritiesApplied("one", "AABB").Should().BeFalse();
            }
            using (cache.BeginObservation(db, torrent)) cache.MarkFileFiltered("one", "AABB");
            using (cache.BeginObservation(db, torrent))
                cache.IsFileFiltered("one", "AABB").Should().BeTrue();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("cas")]
    [InlineData("rollback")]
    [InlineData("abort")]
    public void UnconfirmedInvalidationCannotRevivePositiveState(string failure)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var logger = new RecordingSqliteLogger<DbTorrentCacheService>();
        var cache = new DbTorrentCacheService(provider.GetRequiredService<IServiceScopeFactory>(), new TorrentarrConfig(), logger, "host");
        var torrent = new TorrentInfo { ClientInstanceId = "one", Hash = "AABB", AddedOn = 42, EndpointBinding = new string('A', 64) };
        var other = new TorrentInfo { ClientInstanceId = "one", Hash = "CCDD", AddedOn = 42, EndpointBinding = new string('A', 64) };
        foreach (var item in new[] { torrent, other })
            using (cache.BeginObservation(db, item))
            {
                cache.MarkFileFiltered(item.ClientInstanceId, item.Hash);
                cache.MarkFilePrioritiesApplied(item.ClientInstanceId, item.Hash);
            }
        var key = db.MaintenanceState.AsNoTracking().ToList().First(row => row.Key.EndsWith(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("ONE\0AABB"))), StringComparison.Ordinal)).Key;
        string? preserved = null;
        using (cache.BeginObservation(db, other))
        {
            cache.IsFileFiltered("one", "CCDD").Should().BeTrue();
            using (var transaction = failure == "rollback" ? db.Database.BeginTransaction() : null)
            {
                if (failure == "abort")
                    db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_cache BEFORE UPDATE ON torrentarr_maintenance_state BEGIN SELECT RAISE(ABORT, 'fixture'); END;");
                using (cache.BeginObservation(db, torrent))
                {
                    cache.IsFileFiltered("one", "AABB").Should().BeTrue();
                    if (failure == "cas")
                    {
                        db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.Diagnostics.fixture','newer') WHERE Key={key}");
                        preserved = db.MaintenanceState.AsNoTracking().Single(row => row.Key == key).Data;
                    }
                    cache.InvalidateTorrent("one", "AABB");
                }
                transaction?.Rollback();
                if (failure == "abort") db.Database.ExecuteSqlRaw("DROP TRIGGER reject_cache");
            }
            if (failure == "abort") logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Message.Contains("19/1811"));
            if (preserved != null) db.MaintenanceState.AsNoTracking().Single(row => row.Key == key).Data.Should().Be(preserved);
            // Even another already-loaded observation cannot republish its old positive epoch.
            cache.IsFileFiltered("one", "CCDD").Should().BeFalse();
            cache.MarkFileFiltered("one", "CCDD");
            cache.IsFileFiltered("one", "CCDD").Should().BeFalse();
        }
        foreach (var item in new[] { torrent, other })
            using (cache.BeginObservation(db, item))
            {
                cache.IsFileFiltered(item.ClientInstanceId, item.Hash).Should().BeFalse();
                cache.AreFilePrioritiesApplied(item.ClientInstanceId, item.Hash).Should().BeFalse();
            }
        using (cache.BeginObservation(db, torrent)) cache.MarkFileFiltered("one", "AABB");
        using (cache.BeginObservation(db, torrent)) cache.IsFileFiltered("one", "AABB").Should().BeTrue();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ExplicitInvalidationWithIncompleteIdentityFencesPreviousPositiveFlags(bool missingAddedOn, bool entireTorrent)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var cache = new DbTorrentCacheService(provider.GetRequiredService<IServiceScopeFactory>(), new TorrentarrConfig(),
            NullLogger<DbTorrentCacheService>.Instance, "host");
        var bound = new TorrentInfo { ClientInstanceId = "one", Hash = "AABB", AddedOn = 42, EndpointBinding = new string('A', 64) };
        var incomplete = new TorrentInfo
        {
            ClientInstanceId = "one",
            Hash = "AABB",
            AddedOn = missingAddedOn ? 0 : 42,
            EndpointBinding = missingAddedOn ? bound.EndpointBinding : null
        };
        using (cache.BeginObservation(db, bound))
        {
            cache.MarkFileFiltered("one", "AABB");
            cache.MarkFilePrioritiesApplied("one", "AABB");
        }
        using (cache.BeginObservation(db, incomplete)) cache.IsFileFiltered("one", "AABB").Should().BeFalse();
        using (cache.BeginObservation(db, bound)) cache.IsFileFiltered("one", "AABB").Should().BeTrue();
        using (cache.BeginObservation(db, incomplete))
        {
            if (entireTorrent) cache.InvalidateTorrent("one", "AABB");
            else cache.InvalidateFileFiltering("one", "AABB");
        }
        using (cache.BeginObservation(db, bound))
        {
            cache.IsFileFiltered("one", "AABB").Should().BeFalse();
            cache.AreFilePrioritiesApplied("one", "AABB").Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedResetOfChangedBindingFencesExplicitInvalidationOnly(bool invalidate)
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-cache-binding-");
        try
        {
            var connectionString = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
            var cache = new DbTorrentCacheService(provider.GetRequiredService<IServiceScopeFactory>(), new TorrentarrConfig(),
                NullLogger<DbTorrentCacheService>.Instance, "host");
            var torrent = new TorrentInfo
            {
                ClientInstanceId = "one",
                Hash = "AABB",
                AddedOn = 42,
                EndpointBinding = new string('A', 64),
                SavePath = "/fixture/a",
                ContentPath = "/fixture/a/item"
            };
            using (cache.BeginObservation(db, torrent))
            {
                cache.MarkFileFiltered("one", "AABB");
                cache.MarkFilePrioritiesApplied("one", "AABB");
            }
            var original = db.MaintenanceState.AsNoTracking().Single().Data;
            using var writer = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
            using (var transaction = writer.Database.BeginTransaction())
            {
                writer.Database.ExecuteSqlRaw("UPDATE torrentarr_maintenance_state SET Data=Data");
                torrent.SavePath = "/fixture/b"; torrent.ContentPath = "/fixture/b/item";
                using (cache.BeginObservation(db, torrent))
                {
                    cache.IsFileFiltered("one", "AABB").Should().BeFalse();
                    if (invalidate) cache.InvalidateFileFiltering("one", "AABB");
                }
                transaction.Commit();
            }
            db.MaintenanceState.AsNoTracking().Single().Data.Should().Be(original);
            torrent.SavePath = "/fixture/a"; torrent.ContentPath = "/fixture/a/item";
            using (cache.BeginObservation(db, torrent))
            {
                cache.IsFileFiltered("one", "AABB").Should().Be(!invalidate);
                cache.AreFilePrioritiesApplied("one", "AABB").Should().Be(!invalidate);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void ExpiryPruningDiscardsMalformedAndUnboundedTimestamps()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var cache = new DbTorrentCacheService(provider.GetRequiredService<IServiceScopeFactory>(), new TorrentarrConfig(),
            NullLogger<DbTorrentCacheService>.Instance, "host");
        const string prefix = "torrent-runtime-cache:v1:fixture:";
        MaintenancePersistence.Write(db, prefix + "text", new { Expires = "oops" });
        MaintenancePersistence.Write(db, prefix + "huge", new { Expires = long.MaxValue });
        MaintenancePersistence.Write(db, prefix + "expired", new { Expires = DateTime.UtcNow.AddMinutes(-1).Ticks });
        MaintenancePersistence.Write(db, prefix + "valid", new { Expires = DateTime.UtcNow.AddMinutes(10).Ticks });
        cache.CleanExpired();
        db.MaintenanceState.AsNoTracking().Select(row => row.Key).Should().Equal(prefix + "valid");
    }

}

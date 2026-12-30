using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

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

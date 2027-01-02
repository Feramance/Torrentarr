using System.Data.Common;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class AutomationInventorySnapshotTests : IDisposable
{
    private sealed class CacheQueries : DbCommandInterceptor
    {
        internal int Count { get; set; }
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            if (command.CommandText.Contains("torrentarr_inventory_cache", StringComparison.OrdinalIgnoreCase)) Count++;
            return result;
        }
    }

    private readonly CacheQueries _queries = new();
    private readonly TorrentarrDbContext _db;

    public AutomationInventorySnapshotTests()
    {
        _db = new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").AddInterceptors(_queries).Options);
        _db.Database.OpenConnection();
        _db.Database.EnsureCreated();
    }

    private static TorrentInfo Item(string hash, string name = "original") => new() { Hash = hash, Name = name, Tags = name, Category = "movies", AddedOn = 123 };
    private AutomationInventoryEntry? Read(AutomationInventorySnapshot snapshot, string hash, AutomationInventorySnapshot.ReadCache? cache = null)
        => snapshot.TryGetValue(_db, hash, out var item, cache) ? item : null;

    [Fact]
    public void ReadsOriginalNativeFieldsAcrossBatchesAndPreservesUnknowns()
    {
        var started = new DateTimeOffset(2026, 12, 1, 23, 0, 0, TimeSpan.FromHours(1)).AddTicks(123);
        var snapshot = new AutomationInventorySnapshot("client");
        var torrent = Item("hash", "α");
        torrent.State = "pausedDL"; torrent.Tags = " Mixed, tags "; torrent.Progress = 0.125; torrent.NativeObservationStartedAt = started;
        for (var i = 0; i < 65; i++) snapshot.Add(Item($"other-{i}"));
        snapshot.Add(torrent);
        var before = AutomationInventoryEntry.From(torrent);
        torrent.Name = "changed"; torrent.Hash = "second"; torrent.AmountLeft = 0; torrent.ReportedHasMetadata = false;
        snapshot.Add(torrent);
        snapshot.Finish(_db, () => true, default);
        Read(snapshot, "HASH").Should().Be(before);
        Read(snapshot, "hash")!.NativeObservationStartedAt!.Value.EqualsExact(started).Should().BeTrue();
        Read(snapshot, "second").Should().Be(AutomationInventoryEntry.From(torrent));
        // A missing hash in an intact generation is a definite absence, not unavailable evidence.
        Read(snapshot, "absent").Should().BeNull();
        snapshot.IsAvailable.Should().BeTrue();
    }

    [Fact]
    public void OperationLocalCacheReadsEachHashOnceAndNeverReusesAnotherGeneration()
    {
        var first = new AutomationInventorySnapshot("client");
        first.Add(Item("a", "first-a")); first.Add(Item("b", "first-b"));
        first.Finish(_db, () => true, default);
        _queries.Count = 0;
        var cache = new AutomationInventorySnapshot.ReadCache();
        for (var i = 0; i < 64; i++) Read(first, "a", cache)!.Tags.Should().Be("first-a");
        Read(first, "b", cache)!.Tags.Should().Be("first-b");
        _queries.Count.Should().Be(2);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        FluentActions.Invoking(() => first.TryGetValue(_db, "a", out _, cache, cancelled.Token)).Should().Throw<OperationCanceledException>();
        var replacement = new AutomationInventorySnapshot("client"); replacement.Add(Item("a", "new"));
        replacement.Finish(_db, () => true, default);
        Read(replacement, "a", cache)!.Tags.Should().Be("new");
        Read(first, "a", new AutomationInventorySnapshot.ReadCache()).Should().BeNull();
        first.IsAvailable.Should().BeFalse();
    }

    [Fact]
    public void TrackerProtectionAndAttemptStateSurvivesOnlyInCommittedSnapshot()
    {
        var snapshot = new AutomationInventorySnapshot("client");
        var torrent = Item("hash");
        var at = new DateTimeOffset(2026, 12, 1, 23, 0, 0, TimeSpan.Zero);
        var tracker = new TorrentTracker { Url = "https://tracker.example/announce", Status = 2, Tier = 0, NumSeeds = 4 };
        var decision = new ProtectionDecision { ClientInstanceId = "client", TorrentHash = "hash", State = "protected", Tracker = "tracker.example" };
        snapshot.Add(torrent);
        snapshot.UpdateProcessing(torrent.Hash, (_, state) => state with
        {
            Inspection = new(at, [TrackerHealthEvidence.From(tracker)], torrent.AddedOn),
            Protection = [decision],
            Attempt = new(7, torrent.AddedOn),
            Partial = new(torrent.AddedOn, torrent.EndpointBinding, torrent.Category, [decision])
        });
        snapshot.Add(Item("unrelated"));
        snapshot.Finish(_db, () => true, default);
        var cache = new AutomationInventorySnapshot.ReadCache();
        snapshot.HasPartialRisk(_db, cache).Should().BeTrue();
        snapshot.ProtectionHashes(_db, cache).Should().Equal("HASH");
        var saved = Read(snapshot, "hash")!.Processing!;
        saved.Inspection!.At.Should().Be(at);
        saved.Inspection.Trackers.Should().BeEquivalentTo([TrackerHealthEvidence.From(tracker)]);
        saved.Protection.Should().ContainSingle().Which.State.Should().Be("protected");
        saved.Protection.Single().ObservedSeedSeconds.Should().Be(-1);
        saved.Protection.Single().RemainingSeedSeconds.Should().Be(-1);
        saved.Protection.Single().TorrentName.Should().BeEmpty();
        saved.Protection.Single().TrackerMessage.Should().BeNull();
        var raw = System.Text.Encoding.UTF8.GetString(_db.Set<AutomationInventoryRecord>().AsNoTracking().Single(row => row.Hash == "HASH").Data);
        raw.Should().NotContain("https://").And.NotContain("NumSeeds");
        saved.Partial!.AddedOn.Should().Be(torrent.AddedOn);
        saved.Attempt.Should().Be(new AutomationTrackerAttempt(7, torrent.AddedOn));
        Read(snapshot, "unrelated")!.Processing.Should().BeNull();
        // A completed snapshot has no mutable working state to retain or update between loops.
        snapshot.UpdateProcessing(torrent.Hash, (_, state) => state with { Inspection = null });
        Read(snapshot, "hash")!.Processing!.Inspection.Should().NotBeNull();
    }

    [Fact]
    public void BoundedPrefetchReadsSixtyFourIdentitiesWithOneSelect()
    {
        var snapshot = new AutomationInventorySnapshot("client");
        var hashes = Enumerable.Range(0, 64).Select(i => $"hash-{i}").ToArray();
        foreach (var hash in hashes) snapshot.Add(Item(hash));
        snapshot.Finish(_db, () => true, default);
        _queries.Count = 0;
        var cache = new AutomationInventorySnapshot.ReadCache();
        snapshot.Prefetch(_db, hashes, cache).Should().BeTrue();
        foreach (var hash in hashes) Read(snapshot, hash, cache)!.Hash.Should().Be(hash);
        _queries.Count.Should().Be(1);
    }

    [Fact]
    public void ManifestIsReadOncePerOperationAndCannotMistakeDeletedKnownKeyForAbsence()
    {
        var snapshot = new AutomationInventorySnapshot("client");
        snapshot.Add(Item("known")); snapshot.Finish(_db, () => true, default);
        var cache = new AutomationInventorySnapshot.ReadCache();
        _queries.Count = 0;
        for (var i = 0; i < 64; i++) Read(snapshot, $"absent-{i}", cache).Should().BeNull();
        _queries.Count.Should().Be(65); // one indexed lookup per hash and one sorted manifest read
        snapshot.IsAvailable.Should().BeTrue();
        _db.Database.ExecuteSqlRaw("DELETE FROM torrentarr_inventory_cache WHERE Hash='KNOWN'");
        Read(snapshot, "known", cache).Should().BeNull();
        snapshot.IsAvailable.Should().BeFalse();
    }

    [Fact]
    public void SeparateReadConnectionSeesReplacementWhileLedgerReaderPinsOldSnapshot()
    {
        var directory = Directory.CreateTempSubdirectory("tarr-cache-wal-");
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(directory.FullName, "cache.db")};Pooling=False").Options;
            using var oldReader = new TorrentarrDbContext(options);
            oldReader.Database.EnsureCreated();
            oldReader.Database.OpenConnection();
            oldReader.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            var old = new AutomationInventorySnapshot("client"); old.Add(Item("hash", "old"));
            old.Finish(oldReader, () => true, default);
            using var command = oldReader.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT Hash FROM torrentarr_inventory_cache ORDER BY Hash";
            using var reader = command.ExecuteReader();
            reader.Read().Should().BeTrue();
            using var writer = new TorrentarrDbContext(options);
            var replacement = new AutomationInventorySnapshot("client"); replacement.Add(Item("hash", "new"));
            replacement.Finish(writer, () => true, default);
            using var inventoryReader = new TorrentarrDbContext(options);
            replacement.TryGetValue(inventoryReader, "hash", out var entry).Should().BeTrue();
            entry.Tags.Should().Be("new");
            replacement.IsAvailable.Should().BeTrue();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("marker")]
    [InlineData("row")]
    [InlineData("corrupt")]
    [InlineData("generation")]
    public void MissingCorruptOrWrongGenerationNeverProvesAbsence(string damage)
    {
        var snapshot = new AutomationInventorySnapshot("client"); snapshot.Add(Item("hash"));
        snapshot.Finish(_db, () => true, default);
        _db.Database.ExecuteSqlRaw(damage switch
        {
            "marker" => "DELETE FROM torrentarr_inventory_cache WHERE Hash=''",
            "row" => "DELETE FROM torrentarr_inventory_cache WHERE Hash='HASH'",
            "generation" => "UPDATE torrentarr_inventory_cache SET Generation='other'",
            _ => "UPDATE torrentarr_inventory_cache SET Data=CAST('[null]' AS BLOB) WHERE Hash='HASH'"
        });
        Read(snapshot, "hash").Should().BeNull();
        snapshot.IsAvailable.Should().BeFalse();
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("superseded")]
    [InlineData("write-failure")]
    public void IncompleteReplacementCannotBorrowEarlierEvidence(string outcome)
    {
        var previous = new AutomationInventorySnapshot("client"); previous.Add(Item("hash", "previous"));
        previous.Finish(_db, () => true, default);
        var next = new AutomationInventorySnapshot("client"); next.Add(Item("hash", "next"));
        if (outcome == "write-failure")
        {
            _db.Database.ExecuteSqlRaw("""
                CREATE TRIGGER reject_cache BEFORE INSERT ON torrentarr_inventory_cache
                BEGIN SELECT RAISE(ABORT, 'fixture'); END;
                """);
            Assert.Throws<SqliteException>(() => next.Finish(_db, () => true, default));
        }
        else next.Finish(_db, () => outcome != "superseded", new CancellationToken(outcome == "cancelled"));
        Read(next, "hash").Should().BeNull();
        next.IsAvailable.Should().BeFalse();
        Read(previous, "hash")!.Tags.Should().Be("previous");
    }

    [Fact]
    public void SnapshotStagesWhileAnotherConnectionOwnsSharedWriter()
    {
        var directory = Directory.CreateTempSubdirectory("tarr-cache-stage-");
        try
        {
            var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={Path.Combine(directory.FullName, "cache.db")};Pooling=False").Options;
            using var db = new TorrentarrDbContext(options);
            db.Database.EnsureCreated();
            db.Database.OpenConnection();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            db.Database.ExecuteSqlRaw("PRAGMA temp_store=MEMORY");
            db.Database.ExecuteSqlRaw("PRAGMA temp.cache_size=-321");
            using var competing = new SqliteConnection(db.Database.GetConnectionString());
            competing.Open();
            using var writer = competing.BeginTransaction(deferred: false);
            var snapshot = new AutomationInventorySnapshot("client");
            for (var index = 0; index < 8; index++) snapshot.Add(Item($"hash-{index}"));
            var checks = 0;
            snapshot.Finish(db, () => { if (++checks == 5) writer.Commit(); return true; }, default);
            snapshot.IsAvailable.Should().BeTrue();
            db.Set<AutomationInventoryRecord>().Count().Should().Be(9);
            snapshot.TryGetValue(db, "hash-7", out _).Should().BeTrue();
            using var check = db.Database.GetDbConnection().CreateCommand();
            check.CommandText = "SELECT count(*) FROM sqlite_temp_master WHERE name='torrentarr_inventory_stage'";
            check.ExecuteScalar().Should().Be(0L);
            check.CommandText = "PRAGMA temp_store";
            check.ExecuteScalar().Should().Be(2L);
            check.CommandText = "PRAGMA temp.cache_size";
            check.ExecuteScalar().Should().Be(-321L);
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class FailStagingDrop : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            if (command.CommandText.StartsWith("DROP TABLE IF EXISTS temp.torrentarr_inventory_stage", StringComparison.Ordinal))
                throw new SqliteException("Fixture staging cleanup failed", 5);
            return result;
        }
    }

    [Fact]
    public void FailedPostPublicationCleanupRetainsSnapshotAndEvictsContaminatedPoolConnection()
    {
        var directory = Directory.CreateTempSubdirectory("tarr-cache-stage-cleanup-");
        var connectionString = $"Data Source={Path.Combine(directory.FullName, "cache.db")};Pooling=True";
        try
        {
            var snapshot = new AutomationInventorySnapshot("client"); snapshot.Add(Item("old"));
            using (var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite(connectionString).AddInterceptors(new FailStagingDrop()).Options))
            {
                db.Database.EnsureCreated();
                db.Database.OpenConnection();
                db.Database.ExecuteSqlRaw("PRAGMA temp_store=FILE");
                Assert.Throws<SqliteException>(() => snapshot.Finish(db, () => true, default));
                snapshot.IsAvailable.Should().BeTrue();
            }
            using var next = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
            snapshot.TryGetValue(next, "old", out _).Should().BeTrue();
            var replacement = new AutomationInventorySnapshot("client"); replacement.Add(Item("new"));
            replacement.Finish(next, () => true, default);
            replacement.TryGetValue(next, "new", out _).Should().BeTrue();
        }
        finally
        {
            using var connection = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(connection);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SnapshotDoesNotChangeUnrelatedTemporaryObjects()
    {
        _db.Database.ExecuteSqlRaw("PRAGMA temp_store=MEMORY; CREATE TEMP TABLE unrelated_stage (value TEXT); INSERT INTO unrelated_stage VALUES ('unchanged')");
        var snapshot = new AutomationInventorySnapshot("client"); snapshot.Add(Item("hash"));
        Assert.Throws<IOException>(() => snapshot.Finish(_db, () => true, default));
        snapshot.IsAvailable.Should().BeFalse();
        using var check = _db.Database.GetDbConnection().CreateCommand();
        check.CommandText = "SELECT value FROM unrelated_stage";
        check.ExecuteScalar().Should().Be("unchanged");
        check.CommandText = "PRAGMA temp_store";
        check.ExecuteScalar().Should().Be(2L);
    }

    [Fact]
    public void FailedFinalBatchRollsBackTheEntireGeneration()
    {
        var previous = new AutomationInventorySnapshot("client"); previous.Add(Item("old"));
        previous.Finish(_db, () => true, default);
        var next = new AutomationInventorySnapshot("client");
        for (var i = 0; i < 65; i++) next.Add(Item($"new-{i}"));
        _db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER reject_tail BEFORE INSERT ON torrentarr_inventory_cache WHEN NEW.Hash='NEW-64'
            BEGIN SELECT RAISE(ABORT, 'fixture'); END;
            """);
        Assert.Throws<SqliteException>(() => next.Finish(_db, () => true, default));
        _db.Set<AutomationInventoryRecord>().Count().Should().Be(2);
        Read(next, "new-0").Should().BeNull();
        Read(previous, "old").Should().NotBeNull();
    }

    [Fact]
    public void SmallerReplacementRetiresTailAndSeparatesClients()
    {
        var previous = new AutomationInventorySnapshot("Öne"); previous.Add(Item("old"));
        previous.Finish(_db, () => true, default);
        var other = new AutomationInventorySnapshot("One"); other.Add(Item("hash", "other"));
        other.Finish(_db, () => true, default);
        var next = new AutomationInventorySnapshot("öNE"); next.Add(Item("hash", "new"));
        next.Finish(_db, () => true, default);
        Read(previous, "old").Should().BeNull();
        Read(next, "hash")!.Tags.Should().Be("new");
        Read(other, "hash")!.Tags.Should().Be("other");
        _db.Set<AutomationInventoryRecord>().Count().Should().Be(4);
        AutomationInventorySnapshot.PruneRemovedClients(_db, ["öNe"]);
        Read(next, "hash")!.Tags.Should().Be("new");
        Read(other, "hash").Should().BeNull();
    }

    public void Dispose() => _db.Dispose();
    [Fact]
    public void ProtectionManifestStaysCompactForThousandsOfRows()
    {
        var snapshot = new AutomationInventorySnapshot("client");
        for (var i = 0; i < 2048; i++)
        {
            var torrent = Item($"{i:x40}");
            snapshot.Add(torrent, new(Protection: []));
        }
        snapshot.Finish(_db, () => true, default);
        var marker = _db.Set<AutomationInventoryRecord>().AsNoTracking().Single(row => row.Hash == "");
        marker.Data.Length.Should().BeLessThan(288);
        var cache = new AutomationInventorySnapshot.ReadCache();
        var keys = snapshot.ProtectionHashes(_db, cache).ToArray();
        keys.Should().HaveCount(2048);
        foreach (var batch in keys.Chunk(64))
        {
            cache.ResetEntries();
            snapshot.Prefetch(_db, batch, cache).Should().BeTrue();
            foreach (var hash in batch) Read(snapshot, hash, cache)!.Processing!.Protection.Should().NotBeNull();
        }
    }
    [Fact]
    public void EmptyProtectionCoverageDoesNotReadInventoryPayloads()
    {
        var snapshot = new AutomationInventorySnapshot("client");
        for (var i = 0; i < 2048; i++)
        {
            var excluded = Item($"{i:x40}");
            excluded.Tags = TorrentInfo.ManualIgnoreTag;
            snapshot.Add(excluded, new(Protection: []));
        }
        snapshot.ProtectionHashes(_db, new()).Should().BeEmpty();
        snapshot.Finish(_db, () => true, default);
        _queries.Count = 0;
        snapshot.ProtectionHashes(_db, new()).Should().BeEmpty();
        _queries.Count.Should().Be(2); // compact marker plus verified keys, no payload reads
    }
    [Fact]
    public void SparseProtectionReadsOnlyVerifiedProjectedKeysAndRejectsBrokenProjection()
    {
        var snapshot = new AutomationInventorySnapshot("client");
        for (var i = 0; i < 2048; i++)
        {
            var excluded = Item($"{i:x40}");
            excluded.Tags = TorrentInfo.ManualIgnoreTag;
            snapshot.Add(excluded, new(Protection: []));
        }
        snapshot.Add(Item("protected"), new(Protection: []));
        snapshot.Finish(_db, () => true, default);
        _queries.Count = 0;
        var cache = new AutomationInventorySnapshot.ReadCache();
        var keys = snapshot.ProtectionHashes(_db, cache).ToArray();
        keys.Should().Equal("PROTECTED");
        snapshot.Prefetch(_db, keys, cache).Should().BeTrue();
        Read(snapshot, "protected", cache).Should().NotBeNull();
        _queries.Count.Should().Be(4); // marker, verified keys, protected key projection, one payload batch
        _db.Database.ExecuteSqlRaw("UPDATE torrentarr_inventory_cache SET HasProtection=0 WHERE Hash='PROTECTED'");
        snapshot.ProtectionHashes(_db, new()).Should().BeEmpty();
        snapshot.IsAvailable.Should().BeFalse();
    }
    [Fact]
    public void ValidLegacyManifestDoesNotLoseProtectionWhenMigratedProjectionFlagsAreFalse()
    {
        var snapshot = new AutomationInventorySnapshot("client");
        snapshot.Add(Item("protected"), new(Protection: []));
        snapshot.Add(Item("unrelated"));
        snapshot.Finish(_db, () => true, default);
        var marker = _db.Set<AutomationInventoryRecord>().AsNoTracking().Single(row => row.Hash == "");
        var original = System.Text.Json.JsonSerializer.Deserialize<AutomationInventorySnapshot.Manifest>(marker.Data)!;
        var legacy = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { original.Count, original.KeyDigest, original.HasPartialRisk, HasProtection = true });
        var digest = System.Security.Cryptography.SHA256.HashData(legacy);
        _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_inventory_cache SET Data={legacy}, Digest={digest} WHERE Hash='' ");
        _db.Database.ExecuteSqlRaw("UPDATE torrentarr_inventory_cache SET HasProtection=0");
        var cache = new AutomationInventorySnapshot.ReadCache();
        var keys = snapshot.ProtectionHashes(_db, cache).ToArray();
        keys.Should().Equal("PROTECTED", "UNRELATED");
        snapshot.Prefetch(_db, keys, cache).Should().BeTrue();
        Read(snapshot, "protected", cache)!.Processing!.Protection.Should().NotBeNull();
        snapshot.IsAvailable.Should().BeTrue();
    }
}

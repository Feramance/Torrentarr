using Newtonsoft.Json.Linq;
using Torrentarr.Infrastructure.Database.Models;
using System.Data.Common;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Database;

public class ManualSqliteMigrationsTests
{
    [Fact]
    public void ApplyRemovesLocallyStoredNativeSeedingNumbersAndRetainsProtectiveEvidence()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var key = "ONE|HASH|protection:example.invalid:fixture";
        var limits = "ONE|HASH|native-limits";
        var malformed = "ONE|OTHER|protection:example.invalid:fixture";
        var independent = "ONE|HASH|some-other-receipt";
        var unused = "ONE|OTHER2|protection:example.invalid:fixture";
        db.MaintenanceState.AddRange(
            new() { Key = key, Data = """{"AddedOn":1,"CompletionOn":2,"MaximumDownloadPercent":100,"HealthySeeding":true,"SeedSeconds":3600,"ClientSeedSeconds":5000,"ClientRatio":1.5,"EligibleSince":"2026-01-01T00:00:00Z"}""" },
            new() { Key = limits, Data = """{"AddedOn":1,"PreviousRatioLimit":2,"PreviousTimeLimit":300,"SeedSeconds":0,"ClientSeedSeconds":0,"ClientRatio":0}""" },
            new() { Key = malformed, Data = """{"AddedOn":1,"SeedSeconds":"invalid","ClientSeedSeconds":0,"ClientRatio":0}""" },
            new() { Key = unused, Data = """{"AddedOn":1,"HealthySeeding":true,"EligibleSince":"2026-01-01T00:00:00Z"}""" },
            new() { Key = independent, Data = """{"seed":"unrelated"}""" });
        db.SaveChanges();
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var rows = db.MaintenanceState.AsNoTracking().ToDictionary(row => row.Key, row => row.Data);
        rows[key].Should().NotContain("SeedSeconds").And.NotContain("ClientRatio").And.NotContain("HealthySeeding");
        rows[unused].Should().Be("""{"AddedOn":1,"EligibleSince":"2026-01-01T00:00:00Z"}""");
        var proof = Newtonsoft.Json.Linq.JObject.Parse(rows[key]);
        proof["EverSeeded"]!.Value<bool>().Should().BeTrue();
        proof["EverSeededOrTransferred"]!.Value<bool>().Should().BeTrue();
        proof["MaximumDownloadPercent"]!.Value<int>().Should().Be(100);
        proof["EligibleSince"]!.Type.Should().Be(Newtonsoft.Json.Linq.JTokenType.Null);
        Newtonsoft.Json.Linq.JObject.Parse(rows[limits])["PreviousRatioLimit"]!.Value<int>().Should().Be(2);
        Newtonsoft.Json.Linq.JObject.Parse(rows[malformed])["InvalidHistoricalEvidence"]!.Value<bool>().Should().BeTrue();
        rows[malformed].Should().NotContain("SeedSeconds").And.NotContain("ClientRatio");
        rows[independent].Should().Be("""{"seed":"unrelated"}""");
    }

    [Fact]
    public void ApplyDropsIncidentDisplayNamesWithoutChangingRecoveryEvidence()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var tracker = "ONE|HASH|tracker-issue";
        var recovery = "ONE|HASH|recovery:RepairPaused";
        var malformed = "ONE|OTHER|recovery:ErrorRecovery";
        db.MaintenanceState.AddRange(
            new() { Key = tracker, Data = """{"TorrentName":"native name","AddedOn":42,"Reason":"rejected","Cleared":false}""" },
            new() { Key = recovery, Data = """{"TorrentName":"native name","AddedOn":42,"Stage":"requested","Attempts":2}""" },
            new() { Key = malformed, Data = "unreadable" });
        db.SaveChanges();
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var rows = db.MaintenanceState.AsNoTracking().ToDictionary(row => row.Key, row => row.Data);
        rows[tracker].Should().Be("""{"TorrentName":"","AddedOn":42,"Reason":"rejected","Cleared":false}""");
        rows[recovery].Should().Be("""{"TorrentName":"","AddedOn":42,"Stage":"requested","Attempts":2}""");
        rows[malformed].Should().Be("unreadable");
    }

    [Fact]
    public void ApplyConvertsLegacyUploadCounterToEqualityProofAndPreservesTheTimer()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_retirement_upload");
        db.Database.ExecuteSqlRaw("CREATE TABLE torrentarr_retirement_upload (Client TEXT NOT NULL, Hash TEXT NOT NULL, Identity TEXT NOT NULL, Category TEXT NOT NULL, AddedOn INTEGER NOT NULL, Uploaded INTEGER NOT NULL, Seen INTEGER NOT NULL, Since INTEGER NOT NULL, PRIMARY KEY (Client, Hash))");
        db.Database.ExecuteSqlRaw("INSERT INTO torrentarr_retirement_upload VALUES ('ONE','HASH','identity','movies',1,456,30,10), ('ONE','ABSENT','','',0,-1,50,50)");
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('torrentarr_retirement_upload') WHERE name='Uploaded'").Single().Should().Be(0);
        var rows = db.RetirementUploads.AsNoTracking().ToDictionary(row => row.Hash);
        rows["HASH"].UploadFingerprint.Should().Be(RetirementGuard.UploadEvidence(456));
        rows["HASH"].Since.Should().Be(10);
        rows["HASH"].Seen.Should().Be(30);
        rows["ABSENT"].UploadFingerprint.Should().BeEmpty();
        rows["ABSENT"].Since.Should().Be(50);
    }

    [Fact]
    public void Apply_AddsTrackAlbumIndexWithoutReplacingFullInstanceIndexOrRows()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("DROP INDEX idx_arrinstance_album_tracks");
        db.Tracks.AddRange(new TrackFilesModel { ArrInstance = "fixture", AlbumId = 1, ArrId = 1 },
            new TrackFilesModel { ArrInstance = "fixture", AlbumId = 2, ArrId = 2 });
        db.SaveChanges();
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        db.Tracks.AsNoTracking().Count().Should().Be(2);
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN SELECT entryid, albumid, hasfile FROM trackfilesmodel WHERE arrinstance='fixture' AND albumid IN (1, 2)";
        using (var reader = command.ExecuteReader())
        {
            reader.Read().Should().BeTrue();
            reader.GetString(3).Should().Contain("idx_arrinstance_album_tracks").And.Contain("albumid=?");
        }
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_arrinstance_tracks', 'idx_arrinstance_album_tracks')";
        Convert.ToInt32(command.ExecuteScalar()).Should().Be(2);
    }

    [Fact]
    public void Apply_IndexesExactSharedStorageEndpointIncarnationAcrossAliases()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN SELECT Data FROM torrentarr_maintenance_state WHERE substr(Key,-15)='|shared-storage' AND substr(Key,instr(Key,'|')+1)='HASH|endpoint:FIXTURE:1|shared-storage'";
        using var reader = command.ExecuteReader();
        reader.Read().Should().BeTrue();
        reader.GetString(3).Should().Contain("idx_shared_storage_endpoint_incarnation").And.Contain("<expr>=?");
    }

    [Fact]
    public void Apply_IndexesOnlyRecycleOwnershipCandidatesAndPreservesHistory()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated(); ManualSqliteMigrations.Apply(db);
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "synthetic-recycle-history"));
        using (var transaction = db.Database.BeginTransaction())
        {
            for (var i = 0; i < 1000; i++)
            {
                var destination = Path.Combine(root, $"file-{i}.bin");
                var entry = new RecycleEntry(RecycleLedger.Key("fixture", destination), "fixture", destination, destination,
                    DateTimeOffset.UtcNow, "purged")
                { StorageRoot = root, DestinationWitness = new(destination, root, "parent", "root", "mount"), DestinationRetiredAt = DateTime.UtcNow.Ticks };
                MaintenancePersistence.Write(db, entry.Key, entry);
                var proofKey = RecycleLedger.RetirementProofKey(entry.Key);
                var exact = Newtonsoft.Json.JsonConvert.SerializeObject(entry);
                db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({proofKey}, {exact})");
            }
            foreach (var state in new[] { "preparing", "purged" })
            {
                var destination = Path.Combine(root, state + ".bin");
                var entry = new RecycleEntry(RecycleLedger.Key("fixture", destination), "fixture", destination, destination, DateTimeOffset.UtcNow, state) { StorageRoot = root };
                MaintenancePersistence.Write(db, entry.Key, entry);
            }
            transaction.Commit();
        }
        // Historical byte companions without current native parent versions cannot exclude ownership.
        RecycleLedger.ReadProtectiveEntries(db).Should().HaveCount(1002);
        db.MaintenanceState.AsNoTracking().Count(row => row.Key.Contains("|recycle:")).Should().Be(1002);
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN SELECT Key, Data FROM torrentarr_maintenance_state WHERE " + RecycleLedger.ProtectivePredicate;
        using var reader = command.ExecuteReader(); reader.Read().Should().BeTrue();
        reader.GetString(3).Should().Contain("idx_recycle_protection_candidates");
        reader.Close();
        var malformedDestination = Path.Combine(root, "malformed.bin");
        var malformed = new RecycleEntry(RecycleLedger.Key("fixture", malformedDestination), "fixture", malformedDestination, malformedDestination,
            DateTimeOffset.UtcNow, "purged")
        { StorageRoot = root, DestinationWitness = new(malformedDestination, root, "parent", "root", "mount"), DestinationRetiredAt = DateTime.UtcNow.AddDays(1).Ticks };
        MaintenancePersistence.Write(db, malformed.Key, malformed);
        FluentActions.Invoking(() => RecycleLedger.ReadProtectiveEntries(db)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void UnchangedRecoveryCursorVerifiesCasWithoutWriting()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        const string key = "fixture:cursor";
        MaintenancePersistence.TryCommitInspectionCursor(db, key, null, "row").Should().BeTrue();
        MaintenancePersistence.ReadInspectionCursor(db, key, out var original).Should().Be("row");
        db.Database.ExecuteSqlRaw("UPDATE torrentarr_maintenance_state SET Data=Data WHERE Key='missing'").Should().Be(0);
        MaintenancePersistence.TryCommitInspectionCursor(db, key, original, "row").Should().BeTrue();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT changes()";
            Convert.ToInt64(command.ExecuteScalar()).Should().Be(0);
        }
        MaintenancePersistence.TryCommitInspectionCursor(db, key, original, "newer").Should().BeTrue();
        MaintenancePersistence.TryCommitInspectionCursor(db, key, original, "row").Should().BeFalse();
        MaintenancePersistence.ReadInspectionCursor(db, key, out _).Should().Be("newer");
    }

    [Fact]
    public void Apply_RetiresImportPayloadComparisonIndexesWithoutDeletingHistoricalEvidence()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("CREATE INDEX idx_import_payload_proof_due ON torrentarr_maintenance_state (Key)");
        db.Database.ExecuteSqlRaw("CREATE INDEX idx_import_payload_proof_history ON torrentarr_maintenance_state (Key)");
        const string key = "FIXTURE|HASH|import-payload-proof";
        const string evidence = "{\"Mismatch\":true}";
        db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {evidence})");
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_import_payload_proof_due','idx_import_payload_proof_history')";
        ((long)command.ExecuteScalar()!).Should().Be(0);
        MaintenancePersistence.ReadRaw(db, key).Should().Be(evidence);
    }

    [Fact]
    public void Apply_IndexesExactImportHistoryHashAcrossClientScopes()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        ManualSqliteMigrations.Apply(db);
        using var command = connection.CreateCommand();
        command.CommandText = """
            EXPLAIN QUERY PLAN SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE (substr(Key, -12) = '|import-plan' OR substr(Key, -14) = '|import-rescue')
                AND substr(Key, instr(Key, '|') + 1) >= 'HASH|'
                AND substr(Key, instr(Key, '|') + 1) < 'HASH}'
            """;
        using var reader = command.ExecuteReader();
        reader.Read().Should().BeTrue();
        reader.GetString(3).Should().Contain("idx_import_history_hash");
    }

    [Fact]
    public async Task CurrentRecycleParentGroupExcludesHistoryButReappearanceRestoresProtection()
    {
        var root = Directory.CreateTempSubdirectory("torrentarr-retired-parent-group-");
        try
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
            db.Database.EnsureCreated(); ManualSqliteMigrations.Apply(db);
            var version = RootHardlinkInspector.ReadDirectoryChangeVersion(root.FullName);
            if (version == null) return; // Unsupported storage retains the versionless candidate fallback.
            var origin = RecycleLedger.ParentOrigin(version)!;
            var identity = RecycleFileIdentity.ReadBackupIdentity(root.FullName, directory: true)!;
            var mount = FreeSpaceService.StorageIdentity(root.FullName, distinguishMounts: true);
            using (var transaction = db.Database.BeginTransaction())
            {
                for (var index = 0; index < 1000; index++)
                {
                    var name = $"file-{index}.bin";
                    var destination = Path.Combine(root.FullName, name);
                    File.Exists(destination).Should().BeFalse();
                    var entry = new RecycleEntry(RecycleLedger.Key("fixture", destination), "fixture", destination, destination,
                        DateTimeOffset.UtcNow, "purged")
                    {
                        StorageRoot = root.FullName,
                        DestinationWitness = new(destination, root.FullName, identity, identity, mount,
                            $"{origin}:{1_700_000_000 + index}:{index}", root.FullName, name),
                        DestinationRetiredAt = DateTime.UtcNow.Ticks
                    };
                    MaintenancePersistence.Write(db, entry.Key, entry);
                    var proofKey = RecycleLedger.RetirementProofKey(entry.Key);
                    var exact = Newtonsoft.Json.JsonConvert.SerializeObject(entry);
                    db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({proofKey}, {exact})");
                }
                transaction.Commit();
            }
            RecycleLedger.ReadProtectiveEntries(db).Should().BeEmpty();
            var recreated = Path.Combine(root.FullName, "file-0.bin");
            var modified = Directory.GetLastWriteTimeUtc(root.FullName);
            File.WriteAllText(recreated, "recreated");
            File.WriteAllText(Path.Combine(root.FullName, "FILE-1.BIN"), "case");
            File.WriteAllText(Path.Combine(root.FullName, "file-2.bin.extra"), "not the same name");
            Directory.SetLastWriteTimeUtc(root.FullName, modified);
            RecycleLedger.ReadProtectiveEntries(db).Select(entry => Path.GetFileName(entry.Destination))
                .Should().BeEquivalentTo(["file-0.bin", "file-1.bin"]);
            // Simulate a filesystem whose ctime did not visibly advance. Exact
            // current byte companion and directory version are still not absence proof.
            var key = RecycleLedger.Key("fixture", recreated);
            var prior = RecycleLedger.ReadEntry(key, MaintenancePersistence.ReadRaw(db, key)!);
            var equalVersion = prior with
            { DestinationWitness = prior.DestinationWitness! with { ParentVersion = RootHardlinkInspector.ReadDirectoryChangeVersion(root.FullName) } };
            MaintenancePersistence.Write(db, key, equalVersion);
            var equalVersionProofKey = RecycleLedger.RetirementProofKey(key);
            var equalVersionJson = Newtonsoft.Json.JsonConvert.SerializeObject(equalVersion);
            db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={equalVersionJson} WHERE Key={equalVersionProofKey}");
            RecycleLedger.ReadProtectiveEntries(db).Should().Contain(entry => entry.Destination == recreated);
            db.MaintenanceState.AsNoTracking().Count(row => row.Key.Contains("|recycle:")).Should().Be(1000);
            void ReplaceWitness(int index, string? altered)
            {
                var destination = Path.Combine(root.FullName, $"file-{index}.bin");
                var receiptKey = RecycleLedger.Key("fixture", destination);
                var stored = RecycleLedger.ReadEntry(receiptKey, MaintenancePersistence.ReadRaw(db, receiptKey)!);
                var changed = stored with { DestinationWitness = stored.DestinationWitness! with { ParentVersion = altered } };
                MaintenancePersistence.Write(db, receiptKey, changed);
                var companion = RecycleLedger.RetirementProofKey(receiptKey);
                var raw = Newtonsoft.Json.JsonConvert.SerializeObject(changed);
                db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={raw} WHERE Key={companion}");
            }
            ReplaceWitness(3, "malformed");
            ReplaceWitness(4, $"{Guid.NewGuid():D}:{string.Join(":", version.Split(':').Skip(1))}");
            var corrupted = RecycleLedger.RetirementProofKey(RecycleLedger.Key("fixture", Path.Combine(root.FullName, "file-5.bin")));
            db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data='corrupted' WHERE Key={corrupted}");
            RecycleLedger.ReadProtectiveEntries(db).Select(entry => Path.GetFileName(entry.Destination))
                .Should().BeEquivalentTo(["file-0.bin", "file-1.bin", "file-3.bin", "file-4.bin", "file-5.bin"]);
            RecycleLedger.RegisterParentOrigin(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + RecycleLedger.ProtectiveQuery;
            command.Parameters.AddWithValue("$stable", "[]");
            command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            using var reader = command.ExecuteReader();
            var plan = new List<string>();
            while (reader.Read()) plan.Add(reader.GetString(3));
            string.Join("\n", plan).Should().Contain("SEARCH stable").And.Contain("SEARCH present").And.Contain("Name=?");
            reader.Close();
            var crossBootKey = RecycleLedger.Key("fixture", Path.Combine(root.FullName, "file-4.bin"));
            var crossBoot = RecycleLedger.ReadEntry(crossBootKey, MaintenancePersistence.ReadRaw(db, crossBootKey)!);
            RecycleLedger.MatchesDestinationOrigin(crossBoot).Should().BeFalse();
            var crossBootProof = RecycleLedger.RetirementProofKey(crossBootKey);
            db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={crossBootProof}");
            await RecycleLedger.RecoverRetiredDestinationsAsync(db, default);
            MaintenancePersistence.ReadRaw(db, crossBootProof).Should().BeNull("a reused mount number across boots cannot republish absence evidence");
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Apply_CreatesReleasedMetadataCacheInExistingDatabaseAndPreservesRow()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_release_metadata");
        db.Database.ExecuteSqlRaw("CREATE TABLE torrentarr_issue_subject_cache (Client TEXT NOT NULL, Hash TEXT NOT NULL, Name TEXT, PRIMARY KEY (Client, Hash))");
        db.Database.ExecuteSqlRaw("INSERT INTO torrentarr_issue_subject_cache VALUES ('CLIENT','HASH','fixture')");
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_free_space_observations");
        ManualSqliteMigrations.Apply(db);
        db.Set<ReleaseMetadataCacheRecord>().Add(new()
        {
            ProviderBinding = "binding",
            MediaType = "movie",
            TmdbId = 42,
            ReleaseDateUtcTicks = new DateTime(2020, 1, 1).Ticks,
            CachedAtUtcTicks = DateTime.UtcNow.Ticks
        });
        db.Set<FreeSpaceObservationRecord>().Add(new()
        {
            Client = "CLIENT",
            Path = "/fixture",
            Session = "session",
            Revision = 1,
            CompletedAtUtcTicks = DateTime.UtcNow.Ticks,
            CommittedBytes = 10
        });
        db.SaveChanges();
        ManualSqliteMigrations.Apply(db);
        db.Set<FreeSpaceObservationRecord>().AsNoTracking().Single().CommittedBytes.Should().Be(10);
        db.Set<ReleaseMetadataCacheRecord>().AsNoTracking().Single().TmdbId.Should().Be(42);
        db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sqlite_master WHERE name='torrentarr_issue_subject_cache'")
            .Single().Should().Be(0);
    }

    [Fact]
    public void Apply_UpgradesInventoryProjectionAndRemovesObsoletePresentationCacheIdempotently()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_inventory_cache");
        db.Database.ExecuteSqlRaw("CREATE TABLE torrentarr_inventory_cache (Client TEXT NOT NULL, Hash TEXT NOT NULL, Generation TEXT NOT NULL, Data BLOB NOT NULL, Digest BLOB NOT NULL, PRIMARY KEY (Client, Hash))");
        db.Database.ExecuteSqlRaw("INSERT INTO torrentarr_inventory_cache VALUES ('CLIENT','HASH','OLD',X'0102',X'03')");
        db.Database.ExecuteSqlRaw("CREATE TABLE torrentarr_statistics_cache (Client TEXT NOT NULL PRIMARY KEY, Data BLOB)");
        db.Database.ExecuteSqlRaw("CREATE TABLE torrentarr_statistics_cache_rows (Client TEXT NOT NULL PRIMARY KEY, Data BLOB)");
        db.Database.ExecuteSqlRaw("INSERT INTO torrentarr_statistics_cache VALUES ('CLIENT',X'0405')");
        db.Database.ExecuteSqlRaw("INSERT INTO torrentarr_statistics_cache_rows VALUES ('CLIENT',X'0607')");
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        db.Set<AutomationInventoryRecord>().AsNoTracking().Should().BeEmpty("legacy raw inventory is not operational authority after migration");
        db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sqlite_master WHERE name IN ('torrentarr_statistics_cache','torrentarr_statistics_cache_rows')")
            .Single().Should().Be(0);
    }

    [Fact]
    public void Apply_RetiresOnlyObsoleteArtworkIssuesWithoutDeletingHistory()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        var observed = DateTime.UtcNow.AddDays(-7);
        db.OperationalIssues.AddRange(
            new() { Code = "thumbnail.fetch", SubjectId = "old", FirstObserved = observed, LastObserved = observed, Occurrences = 7, EvidenceJson = "{}" },
            new() { Code = "thumbnail.fetch", SubjectId = "resolved", FirstObserved = observed, LastObserved = observed, ResolvedAt = observed, Resolution = "Existing resolution" },
            new() { Code = "arr.api", SubjectId = "other", FirstObserved = observed, LastObserved = observed });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        ManualSqliteMigrations.Apply(db);
        var retired = db.OperationalIssues.AsNoTracking().Single(i => i.SubjectId == "old");
        retired.ResolvedAt.Should().NotBeNull();
        retired.Resolution.Should().Be("Artwork availability is not an operational issue");
        retired.FirstObserved.Should().Be(observed);
        retired.LastObserved.Should().Be(observed);
        retired.Occurrences.Should().Be(7);
        retired.EvidenceJson.Should().Be("{}");
        db.OperationalIssues.AsNoTracking().Single(i => i.SubjectId == "resolved").Resolution.Should().Be("Existing resolution");
        db.OperationalIssues.AsNoTracking().Single(i => i.SubjectId == "other").ResolvedAt.Should().BeNull();
        ManualSqliteMigrations.Apply(db);
        db.OperationalIssues.AsNoTracking().Single(i => i.SubjectId == "old").ResolvedAt.Should().Be(retired.ResolvedAt);
        db.OperationalIssues.Count().Should().Be(3);
    }

    [Fact]
    public void Apply_RecoveryPrefixIndexSeeksActualEfQueryWithoutChangingEvidence()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var capture = new RecoveryQueryPlan();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connection).AddInterceptors(capture).Options);
        db.Database.EnsureCreated();
        // Approximate a 480-torrent, multi-receipt maintenance inventory.
        db.Database.ExecuteSqlRaw("""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i < 8799)
            INSERT INTO torrentarr_maintenance_state (Key, Data)
            SELECT printf('OWNER|%040X|record:%d', i % 480, i / 480), 'unrelated' FROM n
            """);
        db.Database.ExecuteSqlRaw("""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i < 479)
            INSERT INTO torrentarr_maintenance_state (Key, Data)
            SELECT printf('OWNER|%040X|recovery:RepairPaused', i), '{{}}' FROM n
            """);
        var torrent = new TorrentInfo { ClientInstanceId = "owner_%\\", Hash = "item", EndpointBinding = new string('A', 64), AddedOn = 42 };
        var key = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, $"endpoint:{torrent.EndpointBinding}|recovery:RepairPaused");
        // The case-insensitive query must not dismiss a contradictory non-canonical receipt or change primary-key case sensitivity.
        var malformedKey = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "endpoint:bad|RECOVERY:RepairPaused");
        var state = new RecoveryIncident { AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, Stage = "requested", Attempts = 1 };
        var raw = Newtonsoft.Json.JsonConvert.SerializeObject(state);
        db.MaintenanceState.Add(new() { Key = key, Data = raw });
        db.MaintenanceState.Add(new() { Key = malformedKey, Data = "malformed" });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        Action read = () => MaintenanceRecovery.Read(db, torrent, "RepairPaused");
        read.Should().Throw<InvalidDataException>();
        capture.Plans.Last().Should().Contain(plan => plan.Contains("SCAN ", StringComparison.Ordinal));
        db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key = {malformedKey}");
        var before = MaintenanceRecovery.Read(db, torrent, "RepairPaused");
        before.Stage.Should().Be("requested");
        before.Attempts.Should().Be(1);
        var count = db.MaintenanceState.Count(row => row.Key != "monitor:native-inventory-projection:v2");

        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);

        db.MaintenanceState.Count(row => row.Key != "monitor:native-inventory-projection:v2").Should().Be(count);
        MaintenanceRecovery.Read(db, torrent, "RepairPaused").Should().BeEquivalentTo(before);
        capture.Plans.Last().Should().Contain(plan => plan.Contains("SEARCH ", StringComparison.Ordinal)
            && plan.Contains("idx_maintenance_recovery_prefix", StringComparison.Ordinal));
        db.MaintenanceState.Add(new() { Key = malformedKey, Data = "malformed" });
        db.SaveChanges();
        read.Should().Throw<InvalidDataException>();
        db.MaintenanceState.Add(new() { Key = key.ToLowerInvariant(), Data = raw });
        db.SaveChanges();
        db.MaintenanceState.Count(row => row.Key != "monitor:native-inventory-projection:v2").Should().Be(count + 2);
    }

    [Fact]
    public void AutomationStatus_RecoveryInventoryUsesPartialIndexAndRetainsUnreadableRows()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var capture = new RecoveryQueryPlan();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connection).AddInterceptors(capture).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i < 999)
            INSERT INTO torrentarr_maintenance_state (Key, Data)
            SELECT printf('OWNER|%040X|record:unrelated', i), 'unrelated' FROM n
            """);
        var config = new TorrentarrConfig();
        config.TorrentClients["owner"] = new() { Host = "fixture" };
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var automation = new TorrentAutomationService(config, Mock.Of<ITorrentClientRegistry>(),
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentAutomationService>.Instance);
        var malformedKey = MaintenancePersistence.Key("owner", "other", "endpoint:malformed|recovery:RepairPaused");
        db.MaintenanceState.Add(new() { Key = malformedKey, Data = "malformed" });
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("owner", "item", "recovery:ErrorRecovery"),
            new RecoveryIncident { Stage = "requested", Attempts = 1, AddedOn = 42 });
        db.SaveChanges();
        var before = automation.GetStatus();
        before.Recovery.Should().ContainSingle(row => row.Stage == "requested");
        before.UnreadableEvidence.Should().ContainSingle(row => row.Code == "automation.recovery" && row.Operation == MaintenanceOperation.RepairPaused);
        capture.Plans.Last().Should().Contain(plan => plan.Contains("SCAN ", StringComparison.Ordinal)
            && !plan.Contains("idx_maintenance_recovery_prefix", StringComparison.Ordinal));

        ManualSqliteMigrations.Apply(db);
        var after = automation.GetStatus();
        after.Should().BeEquivalentTo(before);
        capture.Plans.Last().Should().Contain(plan => plan.Contains("idx_maintenance_recovery_prefix", StringComparison.Ordinal));
        MaintenancePersistence.ReadRaw(db, malformedKey).Should().Be("malformed");
    }

    private sealed class RecoveryQueryPlan : DbCommandInterceptor
    {
        internal List<List<string>> Plans { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            if (!command.CommandText.Contains("instr(lower(", StringComparison.Ordinal)
                || !command.CommandText.Contains("|recovery:", StringComparison.Ordinal)) return result;
            using var explain = command.Connection!.CreateCommand();
            explain.Transaction = command.Transaction;
            explain.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
            foreach (DbParameter parameter in command.Parameters)
            {
                var copy = explain.CreateParameter();
                copy.ParameterName = parameter.ParameterName;
                copy.Value = parameter.Value;
                explain.Parameters.Add(copy);
            }
            using var reader = explain.ExecuteReader();
            var plan = new List<string>();
            while (reader.Read()) plan.Add(reader.GetString(3));
            Plans.Add(plan);
            return result;
        }
    }

    [Theory]
    [InlineData("parking", "verified", true)]
    [InlineData("stalled", "verified", true)]
    [InlineData("secondary", "verified", true)]
    [InlineData("parking", "active", false)]
    [InlineData("secondary", "active", false)]
    [InlineData("parking", "unbound", false)]
    [InlineData("stalled", "unbound", false)]
    [InlineData("parking", "uncertain", false)]
    [InlineData("stalled", "uncertain", false)]
    [InlineData("parking", "collision", false)]
    [InlineData("secondary", "collision", false)]
    [InlineData("stalled", "wrong-client", false)]
    [InlineData("stalled", "malformed-binding", false)]
    [InlineData("stalled", "lowercase-binding", false)]
    public void Apply_MigratesOnlyCompletedVerifiedQueueReceiptKeys(string kind, string evidence, bool migrates)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        var binding = new string('A', 64);
        var action = kind switch { "parking" => "failed-parking", "secondary" => "stalled-queue:" + new string('B', 64), _ => "stalled-queue" };
        var legacy = "OWNER|ABC|" + action;
        var canonical = $"OWNER|ABC|endpoint:{binding}|{action}";
        var receipt = Newtonsoft.Json.Linq.JObject.FromObject(new
        {
            Stage = evidence == "active" ? "queue" : "done",
            NativeEndpointBinding = evidence == "unbound" ? null : evidence == "malformed-binding" ? new string('Z', 64)
                : evidence == "lowercase-binding" ? binding.ToLowerInvariant() : binding,
            AddedOn = 42,
            Server = new string('C', 64),
            ClientHost = new string('D', 64),
            OwnerCategory = "MEDIA",
            Source = "media",
            Destination = "parked",
            SavePath = "/downloads",
            ContentPath = "/downloads/item",
            QueueIds = new[] { 1 },
            Blocklist = true,
            Replace = false,
            Candidates = Array.Empty<object>(),
            AttemptedQueueIds = new[] { 1 },
            ConfirmedQueueIds = evidence == "uncertain" ? Array.Empty<int>() : new[] { 1 },
            Arr = "Primary",
            Client = evidence == "wrong-client" ? "other" : "owner",
            Hash = "abc",
            Rows = new[] { 1 },
            ConfirmedRows = new[] { 1 },
            InFlightRow = evidence == "uncertain" ? 1 : (int?)null,
            QueueEvidence = new Dictionary<int, string> { [1] = "verified" }
        });
        var raw = receipt.ToString(Newtonsoft.Json.Formatting.None);
        db.MaintenanceState.Add(new() { Key = legacy, Data = raw });
        if (evidence == "collision") db.MaintenanceState.Add(new() { Key = canonical, Data = "{}" });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var rows = db.MaintenanceState.AsNoTracking().Where(row => row.Key != "monitor:native-inventory-projection:v2").ToDictionary(row => row.Key, row => row.Data);
        rows.Should().HaveCount(evidence == "collision" ? 2 : 1);
        rows[migrates ? canonical : legacy].Should().Be(raw);
        if (evidence == "collision") rows[canonical].Should().Be("{}");
        if (migrates) rows.Should().NotContainKey(legacy);
    }

    [Fact]
    public void Apply_ClearsLegacyMovieZeroWithoutClearingConfirmedZero()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Movies.AddRange(
            new() { Title = "Legacy", ArrInstance = "Radarr", HasFile = true, CustomFormatScore = 0 },
            new() { Title = "Confirmed", ArrInstance = "Radarr", HasFile = true, CustomFormatScore = 0, CustomFormatNames = [] },
            new() { Title = "Negative", ArrInstance = "Radarr", HasFile = true, CustomFormatScore = -10 });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        ManualSqliteMigrations.Apply(db);

        var movies = db.Movies.ToDictionary(movie => movie.Title);
        movies["Legacy"].CustomFormatScore.Should().BeNull();
        movies["Legacy"].HasFile.Should().BeTrue();
        movies["Confirmed"].CustomFormatScore.Should().Be(0);
        movies["Negative"].CustomFormatScore.Should().Be(-10);
        movies["Legacy"].CustomFormatScore = 0;
        db.SaveChanges();
        db.ChangeTracker.Clear();
        ManualSqliteMigrations.Apply(db);
        db.Movies.Single(movie => movie.Title == "Legacy").CustomFormatScore.Should().Be(0);
    }

    [Fact]
    public void Apply_AddsNullableCustomFormatNamesToExistingCatalog()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Movies.Add(new() { ArrInstance = "Radarr", Title = "Movie", HasFile = true, MovieFileId = 4, CustomFormatScore = -4 });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        db.Database.ExecuteSqlRaw("""
            ALTER TABLE moviesfilesmodel DROP COLUMN customformatnames;
            ALTER TABLE episodefilesmodel DROP COLUMN customformatnames;
            ALTER TABLE albumfilesmodel DROP COLUMN customformatnames;
            ALTER TABLE bookfilesmodel DROP COLUMN customformatnames;
            """);

        ManualSqliteMigrations.Apply(db);
        var movie = db.Movies.Single();
        movie.CustomFormatScore.Should().Be(-4);
        movie.CustomFormatNames.Should().BeNull();
        movie.CustomFormatNames = [];
        db.SaveChanges();
        db.ChangeTracker.Clear();
        db.Movies.Single().CustomFormatNames.Should().BeEmpty();

        db.Episodes.Add(new() { ArrInstance = "Sonarr", CustomFormatNames = ["HDR"] });
        db.Albums.Add(new() { ArrInstance = "Lidarr", CustomFormatNames = ["Lossless"] });
        db.Books.Add(new() { ArrInstance = "Readarr", CustomFormatNames = ["EPUB"] });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        ManualSqliteMigrations.Apply(db);
        db.Episodes.Single().CustomFormatNames.Should().Equal("HDR");
        db.Albums.Single().CustomFormatNames.Should().Equal("Lossless");
        db.Books.Single().CustomFormatNames.Should().Equal("EPUB");
    }

    [Fact]
    public void Apply_PreservesExistingRetryCandidatesWithoutAssumingScope()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("""
            DROP TABLE torrentarr_sonarr_search_retries;
            CREATE TABLE torrentarr_sonarr_search_retries (
                ArrInstance TEXT NOT NULL, DownloadId TEXT NOT NULL, CandidatesJson TEXT NOT NULL DEFAULT '[]',
                PRIMARY KEY (ArrInstance, DownloadId)
            );
            """);
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO torrentarr_sonarr_search_retries VALUES ('Sonarr-test', 'ABC', '[{\"ArrId\":42}]')";
        command.ExecuteNonQuery();
        ManualSqliteMigrations.Apply(db);
        var retry = db.SonarrSearchRetries.Single();
        retry.BlocklistPending.Should().BeFalse();
        retry.Server.Should().BeNull();
        retry.OwnerCategory.Should().BeNull();
        retry.CandidatesJson.Should().Contain("42");
        retry.ConsecutiveFailures.Should().Be(0);
        retry.ConsecutiveFailures = 2;
        retry.BlocklistPending = true; db.SaveChanges();
        db.ChangeTracker.Clear();
        db.SonarrSearchRetries.Single().BlocklistPending.Should().BeTrue();
        db.SonarrSearchRetries.Single().ConsecutiveFailures.Should().Be(2);
    }

    [Fact]
    public void Apply_PreservesCurrentRetryRowsAndAllowsIndependentActionsForTheSameDownload()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("""
            DROP TABLE torrentarr_sonarr_search_retries;
            CREATE TABLE torrentarr_sonarr_search_retries (
                ArrInstance TEXT NOT NULL, DownloadId TEXT NOT NULL, CandidatesJson TEXT NOT NULL,
                BlocklistPending INTEGER NOT NULL, ConsecutiveFailures INTEGER NOT NULL, PRIMARY KEY (ArrInstance, DownloadId)
            );
            """);
        var legacyCandidates = """[{"ArrId":42}]""";
        var searchCandidates = """[{"ArrId":43}]""";
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO torrentarr_sonarr_search_retries VALUES ('Sonarr-test','ABC',{legacyCandidates},1,3);
            INSERT INTO torrentarr_sonarr_search_retries VALUES ('Sonarr-test','DEF',{searchCandidates},0,2);
            """);

        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var legacy = db.SonarrSearchRetries.AsNoTracking().Single(retry => retry.DownloadId == "ABC");
        legacy.ActionId.Should().BeEmpty();
        legacy.BlocklistPending.Should().BeTrue();
        legacy.ConsecutiveFailures.Should().Be(3);
        legacy.CandidatesJson.Should().Contain("42");
        var searchOnly = db.SonarrSearchRetries.AsNoTracking().Single(retry => retry.DownloadId == "DEF");
        searchOnly.BlocklistPending.Should().BeFalse();
        searchOnly.ConsecutiveFailures.Should().Be(2);

        db.SonarrSearchRetries.Add(new() { ArrInstance = legacy.ArrInstance, DownloadId = legacy.DownloadId, ActionId = "verified" });
        db.SaveChanges();
        db.SonarrSearchRetries.AsNoTracking().Count(retry => retry.DownloadId == "ABC").Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_RecoversOnlyUniqueVerifiedRetryScopesFromCompletedReceipts(bool scoped)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("""
            ALTER TABLE torrentarr_sonarr_search_retries DROP COLUMN Server;
            ALTER TABLE torrentarr_sonarr_search_retries DROP COLUMN OwnerCategory;
            INSERT INTO torrentarr_sonarr_search_retries
                (ArrInstance, DownloadId, ActionId, CandidatesJson, BlocklistPending, ConsecutiveFailures) VALUES
                ('Arr', 'ABC', 'parked', '[]', 0, 0), ('Arr', 'ABC', 'stalled', '[]', 0, 0),
                ('Arr', 'XYZ', 'missing', '[]', 0, 0), ('Arr', 'ABC', 'ambiguous', '[]', 0, 0);
            """);
        var server = new string('A', 64);
        var parking = $$$"""{"Stage":"done","Server":"{{{server}}}","OwnerCategory":"MEDIA","Source":"Media/4K","Replace":true,"ActionId":"parked","QueueEvidence":{"1":"Movie:1"}}""";
        var stalled = $$$"""{"Stage":"done","Server":"{{{server}}}","Arr":"Arr","Hash":"ABC","Category":"Media","Replace":true,"ActionId":"stalled","QueueEvidence":{"2":"Movie:2"}}""";
        var prefix = "";
        if (scoped)
        {
            var binding = new string('B', 64);
            prefix = "endpoint:" + binding + "|";
            parking = parking.Insert(1, "\"NativeEndpointBinding\":\"" + binding + "\",");
            stalled = stalled.Insert(1, "\"NativeEndpointBinding\":\"" + binding + "\",");
            var inconsistent = stalled.Replace("\"stalled\"", "\"missing\"", StringComparison.Ordinal)
                .Replace("\"ABC\"", "\"XYZ\"", StringComparison.Ordinal);
            var wrongKey = "ONE|XYZ|endpoint:" + new string('C', 64) + "|stalled-queue";
            db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({wrongKey}, {inconsistent})");
        }
        var ambiguous = stalled.Replace("\"stalled\"", "\"ambiguous\"", StringComparison.Ordinal);
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES
                ({"ONE|ABC|" + prefix + "failed-parking"}, {parking}), ({"ONE|ABC|" + prefix + "stalled-queue"}, {stalled}),
                ({"TWO|ABC|" + prefix + "stalled-queue"}, {ambiguous}), ({"THREE|ABC|" + prefix + "stalled-queue"}, {ambiguous});
            """);

        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var rows = db.SonarrSearchRetries.ToDictionary(row => row.ActionId);
        foreach (var verified in new[] { "parked", "stalled" })
        {
            rows[verified].Server.Should().Be(server);
            rows[verified].OwnerCategory.Should().Be("Media");
        }
        foreach (var unverified in new[] { "missing", "ambiguous" })
        {
            rows[unverified].Server.Should().BeNull();
            rows[unverified].OwnerCategory.Should().BeNull();
        }
    }

    [Fact]
    public void Apply_CreatesReadarrTablesOnPreExistingSqliteFile()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE moviesfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE episodefilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE seriesfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE albumfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE artistfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE trackfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT, albumid INTEGER);
                CREATE TABLE moviequeuemodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE episodequeuemodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE albumqueuemodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE filesqueued (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE torrentlibrary (entryid INTEGER PRIMARY KEY);
                """;
            cmd.ExecuteNonQuery();
        }

        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connection)
            .Options;
        using var ctx = new TorrentarrDbContext(options);
        ctx.Database.EnsureCreated();
        ManualSqliteMigrations.Apply(ctx);

        var tables = new List<string>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        tables.Should().Contain("bookfilesmodel");
        tables.Should().Contain("authorfilesmodel");
        tables.Should().Contain("bookqueuemodel");
        tables.Should().Contain("torrentarr_sonarr_search_retries");
        ctx.SonarrSearchRetries.Add(new() { ArrInstance = "Sonarr-test", DownloadId = "ABC" });
        ctx.SaveChanges();
        ManualSqliteMigrations.Apply(ctx);
        ctx.SonarrSearchRetries.Single().DownloadId.Should().Be("ABC");
        ctx.SonarrSearchRetries.Single().BlocklistPending.Should().BeFalse();
        ctx.SonarrSearchRetries.Single().BlocklistPending = true;
        ctx.SaveChanges();
        ctx.ChangeTracker.Clear();
        ctx.SonarrSearchRetries.Single().BlocklistPending.Should().BeTrue();
    }

    [Fact]
    public void PendingHistoryIndexPreservesExactReconciliationIdentity()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.WorkerHistory.AddRange(
            new() { Instance = "Current", Outcome = "submitted", CommandId = 1 },
            new() { Instance = "Former", ReconciliationInstance = "Current", Outcome = "submitted", CommandId = 2 },
            new() { Instance = "Current", ReconciliationInstance = "Other", Outcome = "submitted", CommandId = 3 },
            new() { Instance = "Current", ReconciliationInstance = "", Outcome = "submitted", CommandId = 4 },
            new() { Instance = "Current", Outcome = "completed", CommandId = 5 },
            new() { Instance = "Current", Outcome = "submitted" },
            new() { Instance = "current", Outcome = "submitted", CommandId = 6 });
        db.SaveChanges();
        var instance = "Current";
        var query = db.WorkerHistory.AsNoTracking().Where(e => (e.ReconciliationInstance ?? e.Instance) == instance
            && e.Outcome == "submitted" && e.CommandId != null);
        var ids = query.Select(e => e.CommandId).OrderBy(id => id);
        var before = ids.ToArray();
        before.Should().Equal(1, 2);

        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);

        ids.ToArray().Should().Equal(before);
        // Verify the actual EF-generated SQL, including its instance parameter, uses the index.
        var sql = query.ToQueryString();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql[sql.IndexOf("SELECT", StringComparison.Ordinal)..];
        var parameter = System.Text.RegularExpressions.Regex.Match(command.CommandText, @"@\w+").Value;
        parameter.Should().NotBeEmpty();
        command.Parameters.AddWithValue(parameter, instance);
        using var reader = command.ExecuteReader();
        reader.Read().Should().BeTrue();
        reader.GetString(3).Should().Contain("IX_history_pending_reconciliation");
    }

    [Fact]
    public async Task HistoryIncarnationLookupUsesThePartialIndexForRealEfQueryIncludingTerminalLegacyRows()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var capture = new IncarnationQueryPlan();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connection).AddInterceptors(capture).Options);
        db.Database.EnsureCreated();
        db.WorkerHistory.AddRange(
            new() { Instance = "Current", ArrType = "radarr", Type = "command", CommandId = 1, SubmittedAt = 10, SubmissionId = "one", Outcome = "completed" },
            new() { Instance = "Former", ReconciliationInstance = "Current", ArrType = "radarr", Type = "search", CommandId = 2, SubmittedAt = 20, Outcome = "submitted" },
            new() { Instance = "Current", ReconciliationInstance = "Other", ArrType = "radarr", CommandId = 2 },
            new() { Instance = "Current", ArrType = "radarr", CommandId = 9 });
        await db.SaveChangesAsync();
        var before = await ArrActivityCollector.ReadKnownIncarnationsAsync(db, [1, 2], ["Current", "Current-two"], null, default);
        before.Select(row => row.CommandId).Should().BeEquivalentTo(new[] { 1, 2 });
        capture.Plans.Last().Should().Contain(line => line.Contains("SCAN ", StringComparison.Ordinal)
            && !line.Contains("IX_history_command_incarnations", StringComparison.Ordinal));
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var after = await ArrActivityCollector.ReadKnownIncarnationsAsync(db, [1, 2], ["Current", "Current-two"], null, default);
        after.Should().BeEquivalentTo(before);
        capture.Plans.Last().Should().Contain(line => line.Contains("IX_history_command_incarnations", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndpointIncarnationLookupUsesTypeCommandIndexAndPreservesUnmappedCompetitors()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var capture = new IncarnationQueryPlan();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connection).AddInterceptors(capture).Options);
        db.Database.EnsureCreated();
        var arr = new ArrInstanceConfig { Type = "radarr", URI = "http://fixture" };
        var server = ArrActivityTracking.ServerKey(arr);
        var alias = new ArrInstanceConfig { Type = "radarr", URI = "http://FIXTURE:80", Category = "other" };
        var aliasServer = ArrActivityTracking.ServerKey(alias);
        var distinct = new ArrInstanceConfig { Type = "radarr", URI = "http://distinct.fixture" };
        var distinctServer = ArrActivityTracking.ServerKey(distinct);
        await ArrCommandIncarnation.ResolvePeerServerKeysAsync(db, distinct, null, default);
        var peers = new Dictionary<string, ArrInstanceConfig> { ["Current"] = arr, ["Alias"] = alias }.ToArray();
        db.WorkerHistory.AddRange(
            new() { Instance = "Current", Server = server, ArrType = "radarr", Type = "search", CommandId = 1, SubmittedAt = 10, SubmissionId = "one" },
            new() { Instance = "Alias", Server = aliasServer, ArrType = "radarr", Type = "search", CommandId = 2, SubmittedAt = 20 },
            new() { Instance = "Current", Server = "different", ArrType = "radarr", CommandId = 2 },
            new() { Instance = "Current", Server = distinctServer, ArrType = "radarr", CommandId = 2 },
            new() { Instance = "Current", Server = server, ArrType = "sonarr", CommandId = 2 });
        await db.SaveChangesAsync();
        var before = await ArrActivityCollector.ReadKnownIncarnationsAsync(db, [1, 2], ["Current"], arr, default, peers: peers);
        // An unmapped historical key may still identify the same physical endpoint;
        // a verified different endpoint and another Arr type are excluded.
        before.Select(row => row.Server).Should().BeEquivalentTo(new[] { server, aliasServer, "different" });
        before.Should().OnlyContain(row => row.Type == "radarr");
        capture.Plans.Last().Should().Contain(line => line.Contains("SCAN ", StringComparison.Ordinal)
            && !line.Contains("IX_history_type_command_incarnations", StringComparison.Ordinal));
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var after = await ArrActivityCollector.ReadKnownIncarnationsAsync(db, [1, 2], ["Current"], arr, default, peers: peers);
        after.Should().BeEquivalentTo(before);
        capture.Plans.Last().Should().Contain(line => line.Contains("IX_history_type_command_incarnations", StringComparison.Ordinal));
    }

    private sealed class IncarnationQueryPlan : DbCommandInterceptor
    {
        internal List<List<string>> Plans { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("torrentarr_worker_history", StringComparison.Ordinal)
                || !command.CommandText.Contains("COALESCE", StringComparison.Ordinal)) return ValueTask.FromResult(result);
            using var explain = command.Connection!.CreateCommand();
            explain.Transaction = command.Transaction;
            explain.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
            foreach (DbParameter parameter in command.Parameters)
            {
                var copy = explain.CreateParameter();
                copy.ParameterName = parameter.ParameterName;
                copy.Value = parameter.Value;
                explain.Parameters.Add(copy);
            }
            using var reader = explain.ExecuteReader();
            var plan = new List<string>();
            while (reader.Read()) plan.Add(reader.GetString(3));
            Plans.Add(plan);
            return ValueTask.FromResult(result);
        }
    }

}

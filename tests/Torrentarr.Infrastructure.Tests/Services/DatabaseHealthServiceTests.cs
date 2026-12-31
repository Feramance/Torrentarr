using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

/// <summary>
/// Tests for DatabaseHealthService using a named in-memory SQLite database.
/// Each test instance gets its own isolated in-memory DB via a unique GUID name.
/// The keepalive connection prevents the named in-memory database from being
/// destroyed between the OpenAsync/CloseAsync calls the service makes internally.
/// </summary>
public sealed class DatabaseHealthServiceTests : IDisposable
{
    private readonly string _dbName;
    private readonly SqliteConnection _keepAlive;
    private readonly TorrentarrDbContext _dbContext;
    private readonly DatabaseHealthService _svc;

    public DatabaseHealthServiceTests()
    {
        // Unique name per test instance — named shared-cache keeps data alive across
        // multiple connection open/close cycles within the test.
        _dbName = $"dbhealth-{Guid.NewGuid():N}";
        var connectionString = $"Data Source={_dbName};Mode=Memory;Cache=Shared";

        // Keep one connection open so the named in-memory database is not destroyed
        // when the service closes its own connections internally.
        _keepAlive = new SqliteConnection(connectionString);
        _keepAlive.Open();

        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connectionString)
            .Options;

        _dbContext = new TorrentarrDbContext(options);
        _dbContext.Database.EnsureCreated();

        _svc = new DatabaseHealthService(
            NullLogger<DatabaseHealthService>.Instance, _dbContext);
    }

    [Fact]
    public async Task OnlineBackupNeverTurnsAnEarlierPredispatchSnapshotIntoPermissionToResend()
    {
        var root = Directory.CreateTempSubdirectory("torrentarr-search-backup-");
        try
        {
            var source = Path.Combine(root.FullName, "source.db");
            var snapshot = Path.Combine(root.FullName, "snapshot.db");
            var restoredDirectory = root.CreateSubdirectory("restored").FullName;
            var restoredFile = Path.Combine(restoredDirectory, "torrentarr.db");
            TorrentarrDbContext Open(string file) => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={file};Pooling=False").Options);
            using var db = Open(source);
            db.Database.EnsureCreated();
            var hash = new string('A', 64);
            var records = new List<(string Key, string Data, bool Predispatch)>();
            var owners = new string?[] { null, SearchPredispatchOwnership.ExitedOwner, SearchPredispatchOwnership.CurrentOwner };
            var index = 0;
            foreach (var owner in owners)
            {
                foreach (var timed in new[] { false, true })
                {
                    var id = Guid.NewGuid();
                    var item = ++index;
                    long? submitted = timed ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : null;
                    var radarr = System.Text.Json.JsonSerializer.Serialize(new
                    { Marker = $"Torrentarr/{id:N}", AcceptedId = (int?)null, SubmittedAt = submitted, ReplacementAction = (string?)null, Owner = owner, SubmissionVersion = 1 });
                    records.Add((MaintenancePersistence.Key("Fixture", $"V2-{hash}:{item}", "radarr-search"), radarr, !timed));
                    foreach (var command in new[] { "AlbumSearch", "AuthorSearch", "BookSearch" })
                    {
                        var other = System.Text.Json.JsonSerializer.Serialize(new OtherArrSearchReceipt.Hold(id, "Fixture", command, item,
                            SubmittedAt: submitted, Owner: owner, SubmissionVersion: 1));
                        records.Add(($"{OtherArrSearchReceipt.Prefix}{hash}|{command}|{item}", other, !timed));
                    }
                }
            }
            var confirmedKey = MaintenancePersistence.Key("Fixture", $"V2-{hash}:99", "radarr-search");
            records.Add((confirmedKey, System.Text.Json.JsonSerializer.Serialize(new
            { Marker = $"Torrentarr/{Guid.NewGuid():N}", AcceptedId = 12, SubmittedAt = 123L, Owner = SearchPredispatchOwnership.CurrentOwner }), false));
            records.Add(($"{OtherArrSearchReceipt.Prefix}{hash}|AlbumSearch|99", System.Text.Json.JsonSerializer.Serialize(
                new OtherArrSearchReceipt.Hold(Guid.NewGuid(), "Fixture", "AlbumSearch", 99, AcceptedId: 10, SubmittedAt: 123, Owner: SearchPredispatchOwnership.ExitedOwner)), false));
            records.Add((MaintenancePersistence.Key("Fixture", $"V2-{hash}:100", "radarr-search"), "{invalid", false));
            records.Add(($"{OtherArrSearchReceipt.Prefix}{hash}|BookSearch|101", "{\"AcceptedId\":null,\"SubmittedAt\":null}", false));
            foreach (var record in records)
                db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({record.Key}, {record.Data})");
            (await DatabaseHealthService.BackupFileAsync(source, snapshot, NullLogger.Instance)).Should().BeTrue();
            // Source process is still live and can advance an old untimed row after capture.
            var original = records.First(row => row.Predispatch);
            var advanced = System.Text.Json.Nodes.JsonNode.Parse(original.Data)!.AsObject();
            advanced["SubmittedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={advanced.ToJsonString()} WHERE Key={original.Key}");
            foreach (var row in records.Where(row => row.Key != original.Key))
                MaintenancePersistence.ReadRaw(db, row.Key).Should().Be(row.Data);
            File.Copy(snapshot, restoredFile);
            using var restored = Open(restoredFile);
            await SearchPredispatchOwnership.RecoverStartupPredispatchAsync(restored, Path.Combine(restoredDirectory, "config.toml"), restoredDirectory);
            foreach (var row in records)
            {
                var raw = MaintenancePersistence.ReadRaw(restored, row.Key)!;
                if (!row.Predispatch) { raw.Should().Be(row.Data); continue; }
                using var parsed = System.Text.Json.JsonDocument.Parse(raw);
                parsed.RootElement.GetProperty("Owner").GetString().Should().Be(SearchPredispatchOwnership.BackupOwner);
                SearchPredispatchOwnership.CanTakeOver(Guid.Empty, SearchPredispatchOwnership.BackupOwner).Should().BeFalse();
                parsed.RootElement.GetProperty("SubmittedAt").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
            }
            File.Exists(restoredFile).Should().BeTrue();
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task OnlineBackupPreservesUncertainCommandsForCleanOfflineRestoreWithoutTouchingLiveOwner()
    {
        var root = Directory.CreateTempSubdirectory("torrentarr-owner-backup-");
        try
        {
            var sourceDirectory = root.CreateSubdirectory("source").FullName;
            var source = Path.Combine(sourceDirectory, "torrentarr.db");
            var backup = Path.Combine(root.FullName, "snapshot.db");
            var restoredDirectory = root.CreateSubdirectory("restored").FullName;
            var restoredFile = Path.Combine(restoredDirectory, "torrentarr.db");
            var rawDirectory = root.CreateSubdirectory("raw").FullName;
            var rawFile = Path.Combine(rawDirectory, "torrentarr.db");
            TorrentarrDbContext Open(string file) => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={file};Pooling=False").Options);
            using var db = Open(source);
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            var owner = Guid.NewGuid().ToString("N");
            using var liveLease = TorrentCommandProcessOwner.OpenLease(sourceDirectory, owner);
            const string binding = "fixture-endpoint";
            var recorded = DateTime.UtcNow.AddMinutes(-1).Ticks;
            Torrentarr.Core.Models.TorrentInfo Record(string hash, string kind, string stage, long timestamp = 0, string? marker = null)
            {
                var torrent = new Torrentarr.Core.Models.TorrentInfo
                {
                    ClientInstanceId = "one",
                    Hash = hash,
                    AddedOn = 1,
                    EndpointBinding = binding,
                    Category = "movies",
                    SavePath = "/downloads",
                    ContentPath = "/downloads/movie",
                    State = "downloading"
                };
                MaintenancePersistence.Write(db, Key(torrent), new TorrentStateCommands.Receipt(Guid.NewGuid().ToString("N"), kind, torrent.AddedOn,
                    stage, null, timestamp == 0 ? recorded : timestamp, torrent.Category, torrent.SavePath, torrent.ContentPath, owner, binding, marker));
                return torrent;
            }
            string Key(Torrentarr.Core.Models.TorrentInfo torrent) => MaintenancePersistence.Key("one", torrent.Hash, $"endpoint:{binding}|state-command");
            TorrentStateCommands.Receipt Read(TorrentarrDbContext database, Torrentarr.Core.Models.TorrentInfo torrent)
                => Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(MaintenancePersistence.ReadRaw(database, Key(torrent))!)!;
            var resume = Record("resume", TorrentStateCommands.RoutineResume, "dispatching");
            var delete = Record("delete", TorrentStateCommands.Delete, "dispatching");
            var preparing = Record("prepare", TorrentStateCommands.Pause, "preparing-pause", marker: "tag");
            var future = Record("future", TorrentStateCommands.RoutineResume, "dispatching", DateTime.UtcNow.AddMinutes(2).Ticks);
            var replacement = Record("replacement", TorrentStateCommands.RoutineResume, "dispatching");
            var acknowledged = Record("acknowledged", TorrentStateCommands.RoutineResume, "awaiting-observation");
            var rejected = Record("rejected", TorrentStateCommands.RoutinePause, "rejected");
            var tagKey = MaintenancePersistence.Key("synthetic-scope", "taghash", "tag-command:TORRENTARR-ALLOWED_SEEDING");
            var tag = new TagAssignmentCommands.Receipt(Guid.NewGuid().ToString("N"), "add", "torrentarr-allowed_seeding", null, recorded, "dispatching", owner);
            MaintenancePersistence.Write(db, tagKey, tag);
            const string malformed = "{invalid";
            const string malformedKey = "ONE|MALFORMED|state-command";
            const string unrelatedKey = "ONE|OTHER|unrelated";
            const string incompleteKey = "ONE|INCOMPLETE|state-command";
            const string unrelated = "{\"Stage\":\"dispatching\",\"RecordedAt\":1}";
            db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({malformedKey}, {malformed}), ({unrelatedKey}, {unrelated}), ({incompleteKey}, {unrelated})");
            var sourceRows = db.MaintenanceState.AsNoTracking().ToDictionary(row => row.Key, row => row.Data);

            // Raw SQLite output deliberately has no application-level offline restoration normalization.
            await using (var rawSource = new SqliteConnection($"Data Source={source};Mode=ReadOnly;Pooling=False"))
            await using (var rawBackup = new SqliteConnection($"Data Source={rawFile};Pooling=False"))
            {
                await rawSource.OpenAsync(); await rawBackup.OpenAsync(); rawSource.BackupDatabase(rawBackup);
            }
            var beforeBackup = DateTime.UtcNow.Ticks;
            Assert.True(await DatabaseHealthService.BackupFileAsync(source, backup, NullLogger.Instance));
            File.Copy(backup, restoredFile);
            Directory.Exists(Path.Combine(restoredDirectory, ".torrentarr-command-owners")).Should().BeFalse();
            using var restored = Open(restoredFile);
            using var restoredLease = TorrentCommandProcessOwner.OpenLease(restoredDirectory, Guid.NewGuid().ToString("N"));
            (await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(restored, restoredDirectory)).Should().Be(0);
            File.Exists(Path.Combine(restoredDirectory, ".torrentarr-command-owners", owner)).Should().BeFalse();
            foreach (var torrent in new[] { resume, delete, preparing, future, replacement })
            {
                var saved = Read(restored, torrent);
                saved.Stage.Should().Be("uncertain");
                saved.RecordedAt.Should().BeGreaterThanOrEqualTo(Math.Max(beforeBackup, Read(db, torrent).RecordedAt));
                saved.Should().Be(Read(db, torrent) with { Stage = "uncertain", RecordedAt = saved.RecordedAt });
            }
            Read(restored, acknowledged).Should().Be(Read(db, acknowledged));
            Read(restored, rejected).Should().Be(Read(db, rejected));
            Newtonsoft.Json.JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(MaintenancePersistence.ReadRaw(restored, tagKey)!)
                .Should().Be(tag with { Stage = "uncertain", RecordedAt = Read(restored, resume).RecordedAt });
            MaintenancePersistence.ReadRaw(restored, malformedKey).Should().Be(malformed);
            MaintenancePersistence.ReadRaw(restored, unrelatedKey).Should().Be(unrelated);
            MaintenancePersistence.ReadRaw(restored, incompleteKey).Should().Be(unrelated);
            var native = new Mock<Torrentarr.Core.Interfaces.ITorrentClient>();
            (await TagAssignmentCommands.TryDispatchAsync(restored, "synthetic-scope", native.Object, "taghash", tag.Tag, "add", default)).Should().BeNull();
            native.Verify(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
            var beforeProof = beforeBackup - 1;
            TorrentStateCommands.Reconcile(restored, resume, beforeProof);
            TorrentStateCommands.PendingCommand(restored, resume).Should().NotBeNull();
            var otherEndpoint = new Torrentarr.Core.Models.TorrentInfo
            {
                ClientInstanceId = "one",
                Hash = resume.Hash,
                AddedOn = resume.AddedOn,
                EndpointBinding = "different-endpoint",
                State = "downloading"
            };
            TorrentStateCommands.Reconcile(restored, otherEndpoint, DateTime.UtcNow.Ticks + 1);
            TorrentStateCommands.PendingCommand(restored, resume).Should().NotBeNull();
            TorrentStateCommands.Reconcile(restored, resume, DateTime.UtcNow.Ticks + 1);
            Read(restored, resume).Stage.Should().Be("confirmed");
            replacement.AddedOn++;
            TorrentStateCommands.Reconcile(restored, replacement, DateTime.UtcNow.Ticks + 1);
            Read(restored, replacement).Stage.Should().Be("superseded", "a replacement cannot confirm the prior incarnation's command");
            TorrentStateCommands.Reconcile(restored, delete, DateTime.UtcNow.Ticks + 1);
            TorrentStateCommands.TryDispatch(restored, delete, TorrentStateCommands.Delete).Should().BeNull("unchanged native state cannot prove an uncertain removal failed");
            TorrentStateCommands.TryDispatch(restored, preparing, TorrentStateCommands.Pause, observationStartedAt: DateTime.UtcNow.Ticks + 1)
                .Should().BeNull("a potentially admitted source pause requires the normal fresh retry proof");
            preparing.State = "stoppedDL";
            TorrentStateCommands.Reconcile(restored, preparing, DateTime.UtcNow.Ticks + 1);
            Read(restored, preparing).Stage.Should().Be("confirmed");

            using var raw = Open(rawFile);
            using var rawLease = TorrentCommandProcessOwner.OpenLease(rawDirectory, Guid.NewGuid().ToString("N"));
            (await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(raw, rawDirectory)).Should().Be(0);
            TorrentStateCommands.Reconcile(raw, resume, DateTime.UtcNow.Ticks + 1);
            Read(raw, resume).Stage.Should().Be("dispatching", "missing owner markers in an unnormalized snapshot are not liveness proof");
            (await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(db, sourceDirectory)).Should().Be(0);
            db.MaintenanceState.AsNoTracking().ToDictionary(row => row.Key, row => row.Data).Should().BeEquivalentTo(sourceRows);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupDoesNotTransferAdditionalStallContinuityEvidence(bool pendingInterruption)
    {
        var path = Directory.CreateTempSubdirectory("torrentarr-stall-backup-").FullName;
        try
        {
            var source = Path.Combine(path, "source.db");
            var destination = Path.Combine(path, "backup.db");
            TorrentarrDbContext Open(string file) => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={file};Pooling=False").Options);
            using var db = Open(source);
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            var first = DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeSeconds();
            var torrent = new Torrentarr.Core.Models.TorrentInfo
            {
                ClientInstanceId = "fixture",
                Hash = "synthetic",
                AddedOn = first - 3600,
                Category = "tv"
            };
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.MetadataObservation, "additional", first, first, 60));
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.DownloadObservation, "additional", first, first, 60));
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.DownloadBaseObservation, "additional", first, first, 60));
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Upload, "additional", first, first, 60));
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.LegacyUpload, "additional", first, first, 60));
            Assert.NotNull(PersistedTorrentTimers.Observe(db, torrent, PersistedTorrentTimers.Download, "ordinary", first, first - 10, 60));
            if (pendingInterruption)
            {
                PendingAdditionalStallReset.Record(db, torrent.ClientInstanceId, first + 30, NullLogger.Instance);
                PendingAdditionalStallReset.Record(db, torrent.ClientInstanceId, first + 30, NullLogger.Instance, upload: true);
            }

            var beforeBackup = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Assert.True(await DatabaseHealthService.BackupFileAsync(source, destination, NullLogger.Instance));
            Assert.Empty(Directory.GetFiles(path, "*.tmp*", SearchOption.TopDirectoryOnly));
            using var restored = Open(destination);
            var markers = restored.TorrentTimers.AsNoTracking().Where(t => t.Kind != PersistedTorrentTimers.Download).ToList();
            Assert.Equal(5, markers.Count);
            Assert.All(markers, marker =>
            {
                Assert.Equal((0L, 0L), (marker.StartedAtUtc, marker.ExpiresAtUtc));
                Assert.True(marker.ObservedAtUtc >= beforeBackup);
            });
            var ordinary = restored.TorrentTimers.AsNoTracking().Single(t => t.Kind == PersistedTorrentTimers.Download);
            Assert.Equal((first - 10, first + 50), (ordinary.StartedAtUtc, ordinary.ExpiresAtUtc));
            var fresh = markers.Max(t => t.ObservedAtUtc) + 1;
            var interval = PersistedTorrentTimers.Observe(restored, torrent, PersistedTorrentTimers.MetadataObservation,
                "additional", fresh, first, 60)!;
            Assert.Equal((fresh, fresh + 60), (interval.StartedAtUtc, interval.ExpiresAtUtc));
            Assert.All(db.TorrentTimers.AsNoTracking().Where(t => t.Kind != PersistedTorrentTimers.Download),
                original => Assert.Equal((first, first + 60), (original.StartedAtUtc, original.ExpiresAtUtc)));
            if (pendingInterruption)
            {
                Assert.Equal(2, Directory.GetFiles(source + ".stall-interruptions", "*.pending", SearchOption.AllDirectories).Length);
                Assert.True(await PendingAdditionalStallReset.FlushAsync(db, torrent.ClientInstanceId, default, NullLogger.Instance, null));
            }
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _keepAlive.Dispose();
    }

    // ── CheckHealthAsync ──────────────────────────────────────────────────────

    [Fact]
    public async Task BackupNormalizesPathsAndPreservesExistingCopyOnFailure()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-backup-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.db");
            var destination = Path.Combine(directory.CreateSubdirectory("backup").FullName, Path.GetFileName(source));
            var logger = new Mock<ILogger>();
            await using (var connection = new SqliteConnection($"Data Source={source};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE test (value INTEGER); INSERT INTO test VALUES (42);";
                await command.ExecuteNonQueryAsync();
            }
            var backedUp = await DatabaseHealthService.BackupFileAsync(source,
                Path.GetRelativePath(Directory.GetCurrentDirectory(), destination), logger.Object);
            var loggedErrors = logger.Invocations.SelectMany(call => call.Arguments.OfType<Exception>());
            backedUp.Should().BeTrue("an ordinary destination must work; logged errors: {0}", string.Join(", ", loggedErrors));
            (await DatabaseHealthService.BackupFileAsync(source, source, logger.Object)).Should().BeFalse();
            var alternateCase = Path.Combine(directory.FullName, "SOURCE.DB");
            var isAlias = File.Exists(alternateCase);
            var expectedSuccess = !isAlias && !OperatingSystem.IsWindows();
            var original = await File.ReadAllBytesAsync(source);
            (await DatabaseHealthService.BackupFileAsync(source, alternateCase, logger.Object)).Should().Be(expectedSuccess);
            (await File.ReadAllBytesAsync(source)).Should().Equal(original);
            File.Exists(alternateCase).Should().Be(isAlias || expectedSuccess);
            if (expectedSuccess) File.Delete(alternateCase);

            var alternateCompanion = alternateCase + "-WAL";
            (await DatabaseHealthService.BackupFileAsync(source, alternateCompanion, logger.Object)).Should().Be(expectedSuccess);
            if (expectedSuccess) File.Delete(alternateCompanion);
            File.Exists(alternateCompanion).Should().BeFalse();
            var previous = await File.ReadAllBytesAsync(destination);
            await File.WriteAllTextAsync(source, "invalid sqlite");
            (await DatabaseHealthService.BackupFileAsync(source, destination, logger.Object)).Should().BeFalse();
            (await File.ReadAllBytesAsync(destination)).Should().Equal(previous);
            directory.GetFiles("*", SearchOption.AllDirectories).Should().HaveCount(2);

            var restored = Path.Combine(directory.FullName, "restored.db");
            File.Copy(destination, restored);
            await using var reopened = new SqliteConnection($"Data Source={restored};Mode=ReadOnly;Pooling=False");
            await reopened.OpenAsync();
            await using var read = reopened.CreateCommand();
            read.CommandText = "PRAGMA integrity_check";
            (await read.ExecuteScalarAsync()).Should().Be("ok");
            read.CommandText = "SELECT value FROM test";
            (await read.ExecuteScalarAsync()).Should().Be(42L);
        }
        finally { directory.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task BackupReservesMissingCompanionThroughMacUnicodeAlias()
    {
        Skip.IfNot(OperatingSystem.IsMacOS());
        var directory = Directory.CreateTempSubdirectory("torrentarr-backup-unicode-");
        try
        {
            var source = Path.Combine(directory.FullName, "caf\u00e9.db");
            var alternate = Path.Combine(directory.FullName, "cafe\u0301.db");
            await using (var connection = new SqliteConnection($"Data Source={source};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE test (value INTEGER); INSERT INTO test VALUES (42);";
                await command.ExecuteNonQueryAsync();
            }
            var isAlias = File.Exists(alternate);
            var companion = alternate + "-wal";
            File.Exists(companion).Should().BeFalse("the backup must reserve a companion name before SQLite creates it");
            var original = await File.ReadAllBytesAsync(source);
            (await DatabaseHealthService.BackupFileAsync(source, companion, NullLogger.Instance)).Should().Be(!isAlias);
            File.Exists(companion).Should().Be(!isAlias);
            (await File.ReadAllBytesAsync(source)).Should().Equal(original);
        }
        finally { directory.Delete(recursive: true); }
    }

    [SkippableTheory]
    [InlineData("")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public async Task BackupRejectsHardlinksToSourceAndCompanions(string suffix)
    {
        Skip.IfNot(RecycleFileIdentity.IsSupported);
        var directory = Directory.CreateTempSubdirectory("torrentarr-backup-hardlink-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.db");
            var original = source + suffix;
            var destination = Path.Combine(directory.CreateSubdirectory("backup").FullName, "snapshot.db");
            await using (var connection = new SqliteConnection($"Data Source={source};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE test (value INTEGER); INSERT INTO test VALUES (42);";
                await command.ExecuteNonQueryAsync();
            }
            if (suffix.Length != 0) await File.WriteAllTextAsync(original, "fixture companion");
            var originalBytes = await File.ReadAllBytesAsync(original);
            var sourceBytes = await File.ReadAllBytesAsync(source);
            bool linked = OperatingSystem.IsWindows()
                ? CreateHardLink(destination, original, IntPtr.Zero)
                : Link(original, destination) == 0;
            linked.Should().BeTrue("the destination must be a physical alias of the protected file");
            var logger = new Mock<ILogger>();

            (await DatabaseHealthService.BackupFileAsync(source, destination, logger.Object)).Should().BeFalse();
            var failures = logger.Invocations.SelectMany(call => call.Arguments.OfType<Exception>()).ToArray();
            failures.Should().ContainSingle().Which.Message.Should().Contain("resolves to the source database");
            (await File.ReadAllBytesAsync(original)).Should().Equal(originalBytes);
            (await File.ReadAllBytesAsync(destination)).Should().Equal(originalBytes);
            (await File.ReadAllBytesAsync(source)).Should().Equal(sourceBytes);
            directory.GetFiles("*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally { directory.Delete(recursive: true); }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string existingFileName,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newFileName);

    [Fact]
    public async Task BackupRefusesDestinationWithActiveWalAndAllowsRetryAfterClose()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-backup-active-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.db");
            var destination = Path.Combine(directory.FullName, "backup.db");
            SqliteConnection Open(string path) => new($"Data Source={path};Pooling=False");
            async Task<object?> Execute(SqliteConnection connection, string sql)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                return await command.ExecuteScalarAsync();
            }

            await using var input = Open(source);
            await input.OpenAsync();
            await Execute(input, "CREATE TABLE test (value INTEGER); INSERT INTO test VALUES (42);");
            (await DatabaseHealthService.BackupFileAsync(source, destination, NullLogger.Instance)).Should().BeTrue();

            await using (var prior = Open(destination))
            {
                await prior.OpenAsync();
                (await Execute(prior, "PRAGMA journal_mode=WAL;")).Should().Be("wal");
                await Execute(prior, "PRAGMA wal_autocheckpoint=0;");
                await Execute(prior, "UPDATE test SET value=7;");
                await Execute(input, "UPDATE test SET value=43;");
                File.Exists(destination + "-wal").Should().BeTrue();
                File.Exists(destination + "-shm").Should().BeTrue();

                var logger = new Mock<ILogger>();
                (await DatabaseHealthService.BackupFileAsync(source, destination, logger.Object)).Should().BeFalse();
                logger.Invocations.SelectMany(call => call.Arguments.OfType<IOException>()).Should()
                    .Contain(error => error.Message.Contains("SQLite companion files"));
                await using var reopened = Open(destination);
                await reopened.OpenAsync();
                (await Execute(reopened, "SELECT value FROM test")).Should().Be(7L);
                (await Execute(prior, "SELECT value FROM test")).Should().Be(7L);
                directory.GetFiles("*.tmp").Should().BeEmpty();
            }

            (await DatabaseHealthService.BackupFileAsync(source, destination, NullLogger.Instance)).Should().BeTrue();
            await using var restored = Open(destination);
            await restored.OpenAsync();
            (await Execute(restored, "PRAGMA quick_check")).Should().Be("ok");
            (await Execute(restored, "SELECT value FROM test")).Should().Be(43L);
        }
        finally { directory.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task BackupRejectsSourceThroughWindowsDirectoryJunction()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Requires a native Windows directory junction.");
        var directory = Directory.CreateTempSubdirectory("torrentarr-backup-junction-");
        var junction = Path.Combine(directory.FullName, "alias");
        try
        {
            var source = Path.Combine(directory.CreateSubdirectory("actual").FullName, "source.db");
            await using (var connection = new SqliteConnection($"Data Source={source};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE test (value INTEGER); INSERT INTO test VALUES (42);";
                await command.ExecuteNonQueryAsync();
            }

            using var create = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c mklink /J alias actual")
            {
                UseShellExecute = false,
                WorkingDirectory = directory.FullName
            })!;
            try
            {
                await create.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException)
            {
                try { create.Kill(); }
                catch (InvalidOperationException) when (create.HasExited) { }
                await create.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                throw;
            }
            create.ExitCode.Should().Be(0);
            File.GetAttributes(junction).Should().HaveFlag(FileAttributes.ReparsePoint);
            var original = await File.ReadAllBytesAsync(source);
            var destination = Path.Combine(junction, "source.db");
            (await File.ReadAllBytesAsync(destination)).Should().Equal(original);

            var logger = new Mock<ILogger>();
            (await DatabaseHealthService.BackupFileAsync(source, destination, logger.Object)).Should().BeFalse();
            logger.Invocations.SelectMany(call => call.Arguments.OfType<IOException>()).Should()
                .ContainSingle(error => error.Message.Contains("Backup destination resolves to the source database"));
            (await File.ReadAllBytesAsync(source)).Should().Equal(original);
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction);
            directory.Delete(recursive: true);
        }
    }

    [SkippableFact]
    public async Task BackupToSameNameInSearchableButUnlistableDirectories()
    {
        if (!OperatingSystem.IsLinux()) { Skip.If(true, "Requires Linux directory search permissions."); return; }
        Skip.If(Environment.UserName == "root", "Requires a user subject to filesystem permissions.");
        var scratch = Directory.CreateTempSubdirectory("torrentarr-backup-search-");
        try
        {
            var source = Path.Combine(scratch.FullName, "torrentarr.db");
            var parent = Directory.CreateDirectory(Path.Combine(scratch.FullName, "unlistable"));
            var leaf = parent.CreateSubdirectory("destination");
            var destination = Path.Combine(leaf.FullName, Path.GetFileName(source));
            await using (var original = new SqliteConnection($"Data Source={source};Pooling=False"))
            {
                await original.OpenAsync();
                await using var insert = original.CreateCommand();
                insert.CommandText = "CREATE TABLE fixture (value INTEGER); INSERT INTO fixture VALUES (42);";
                await insert.ExecuteNonQueryAsync();
            }

            const UnixFileMode searchable = UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(parent.FullName, searchable);
            File.SetUnixFileMode(leaf.FullName, searchable);
            try
            {
                Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(leaf.FullName));
                Assert.True(await DatabaseHealthService.BackupFileAsync(source, destination, NullLogger.Instance));
                await using var backup = new SqliteConnection($"Data Source={destination};Mode=ReadOnly;Pooling=False");
                await backup.OpenAsync();
                await using var query = backup.CreateCommand();
                query.CommandText = "SELECT value FROM fixture";
                Assert.Equal(42L, await query.ExecuteScalarAsync());
            }
            finally
            {
                File.SetUnixFileMode(leaf.FullName, searchable | UnixFileMode.UserRead);
                File.SetUnixFileMode(parent.FullName, searchable | UnixFileMode.UserRead);
            }
        }
        finally { scratch.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public async Task BackupDoesNotReplaceOrCreateSourceJournalFiles(string suffix)
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-backup-companions-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.db");
            var companion = source + suffix;
            await using var writer = new SqliteConnection($"Data Source={source};Pooling=False");
            await writer.OpenAsync();
            await using var command = writer.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE test (value INTEGER); INSERT INTO test VALUES (42);";
            await command.ExecuteNonQueryAsync();
            var prior = File.Exists(companion) ? await ReadCompanionAsync(companion) : null;
            (prior != null).Should().Be(suffix != "-journal");

            (await DatabaseHealthService.BackupFileAsync(source, companion, NullLogger.Instance)).Should().BeFalse();

            if (!OperatingSystem.IsWindows())
            {
                var alias = Path.Combine(directory.FullName, "parent-alias");
                Directory.CreateSymbolicLink(alias, directory.FullName);
                var fromAlias = Path.Combine(alias, Path.GetFileName(companion));
                (await DatabaseHealthService.BackupFileAsync(source, fromAlias, NullLogger.Instance)).Should().BeFalse();
            }

            if (prior == null) File.Exists(companion).Should().BeFalse();
            else (await ReadCompanionAsync(companion)).Should().Equal(prior);
            command.CommandText = "SELECT value FROM test";
            (await command.ExecuteScalarAsync()).Should().Be(42L);
        }
        finally { directory.Delete(recursive: true); }

        static async Task<byte[]> ReadCompanionAsync(string path)
        {
            await using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var bytes = new MemoryStream();
            await file.CopyToAsync(bytes);
            return bytes.ToArray();
        }
    }

    [Fact]
    public async Task PassiveCheckpointReportsPinnedFramesAndRecoversAfterReaderLeaves()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-wal-");
        try
        {
            var settings = $"Data Source={Path.Combine(directory.FullName, "state.db")};Pooling=False";
            await using var writer = new SqliteConnection(settings);
            await writer.OpenAsync();
            await using var write = writer.CreateCommand();
            write.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE example (value TEXT); INSERT INTO example VALUES ('prior');";
            await write.ExecuteNonQueryAsync();
            await using var reader = new SqliteConnection(settings);
            await reader.OpenAsync();
            using var snapshot = reader.BeginTransaction(deferred: true);
            await using var query = reader.CreateCommand();
            query.Transaction = snapshot;
            query.CommandText = "SELECT count(*) FROM example";
            (await query.ExecuteScalarAsync()).Should().Be(1L);
            write.CommandText = "INSERT INTO example VALUES ('new');";
            await write.ExecuteNonQueryAsync();

            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(settings).Options);
            var service = new DatabaseHealthService(NullLogger<DatabaseHealthService>.Instance, db);
            var blocked = await service.SampleWalAsync();
            blocked!.RemainingFrames.Should().BeGreaterThan(0);
            (await service.CheckHealthAsync()).IsHealthy.Should().BeTrue();
            snapshot.Commit();
            (await service.SampleWalAsync())!.RemainingFrames.Should().Be(0);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PeriodicMaintenanceAlertsAfterThreeGrowingBacklogsAndChecksIntegrityHourly()
    {
        var db = new Mock<IDatabaseHealthService>();
        db.SetupSequence(service => service.SampleWalAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatabaseWalSample(0, 100, 25, PeriodicWalCheckpointService.WalWarningBytes + 1))
            .ReturnsAsync(new DatabaseWalSample(0, 110, 25, PeriodicWalCheckpointService.WalWarningBytes + 1))
            .ReturnsAsync(new DatabaseWalSample(0, 115, 25, PeriodicWalCheckpointService.WalWarningBytes + 1))
            .ReturnsAsync(new DatabaseWalSample(0, 115, 115, PeriodicWalCheckpointService.WalWarningBytes + 1));
        db.Setup(service => service.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatabaseHealthResult { IsHealthy = true });
        await using var provider = new ServiceCollection().AddSingleton(db.Object).BuildServiceProvider();
        var issues = new Mock<IOperationalIssueReporter>();
        using var maintenance = new PeriodicWalCheckpointService(NullLogger<PeriodicWalCheckpointService>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(), issues.Object);
        var now = DateTimeOffset.UtcNow;
        await maintenance.SampleAsync(now, default);
        await maintenance.SampleAsync(now.AddMinutes(5), default);
        issues.Verify(r => r.ReportAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()), Times.Never);
        await maintenance.SampleAsync(now.AddMinutes(10), default);
        issues.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "database.wal-backlog"), It.IsAny<CancellationToken>()), Times.Once);
        await maintenance.SampleAsync(now.AddHours(1), default);
        issues.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "database.wal-backlog"), It.IsAny<CancellationToken>()), Times.Once);
        db.Verify(service => service.CheckHealthAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task PeriodicMaintenanceResolvesPersistedBacklogAfterRestartAndVerifiedRecovery()
    {
        var db = new Mock<IDatabaseHealthService>();
        var backlog = new DatabaseWalSample(0, 100, 25, PeriodicWalCheckpointService.WalWarningBytes + 1);
        var recovered = new DatabaseWalSample(0, 100, 100, PeriodicWalCheckpointService.WalWarningBytes + 1);
        db.SetupSequence(service => service.SampleWalAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(backlog).ReturnsAsync(backlog).ReturnsAsync(backlog)
            .ReturnsAsync((DatabaseWalSample?)null).ReturnsAsync(recovered).ReturnsAsync(recovered);
        db.Setup(service => service.CheckHealthAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatabaseHealthResult { IsHealthy = true });
        await using var provider = new ServiceCollection().AddSingleton(db.Object).BuildServiceProvider();
        var issues = new Mock<IOperationalIssueReporter>();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var now = DateTimeOffset.UtcNow;
        using (var original = new PeriodicWalCheckpointService(NullLogger<PeriodicWalCheckpointService>.Instance, scopes, issues.Object))
        {
            for (var i = 0; i < 3; i++)
                await original.SampleAsync(now.AddMinutes(i * 5), default);
        }
        issues.Verify(r => r.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "database.wal-backlog"), It.IsAny<CancellationToken>()), Times.Once);
        using var restarted = new PeriodicWalCheckpointService(NullLogger<PeriodicWalCheckpointService>.Instance, scopes, issues.Object);
        await restarted.SampleAsync(now.AddMinutes(15), default);
        issues.Verify(r => r.ResolveAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()), Times.Never);
        await restarted.SampleAsync(now.AddMinutes(20), default);
        await restarted.SampleAsync(now.AddMinutes(25), default);
        issues.Verify(r => r.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "database.wal-backlog"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CheckHealthAsync_InMemoryDb_IsHealthy()
    {
        var result = await _svc.CheckHealthAsync();

        result.IsHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task CheckHealthAsync_InMemoryDb_MessageIndicatesPassed()
    {
        var result = await _svc.CheckHealthAsync();

        result.Message.Should().Contain("passed");
    }

    [Fact]
    public async Task CheckHealthAsync_CheckedAt_IsRecentUtcNow()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);

        var result = await _svc.CheckHealthAsync();

        result.CheckedAt.Should().BeOnOrAfter(before);
    }

    [Fact]
    public async Task CheckHealthAsync_WithCancellationToken_DoesNotThrow()
    {
        using var cts = new CancellationTokenSource();
        var act = async () => await _svc.CheckHealthAsync(cts.Token);

        await act.Should().NotThrowAsync();
    }

    // ── CheckpointWalAsync ────────────────────────────────────────────────────

    [Fact]
    public async Task CheckpointWalAsync_InMemoryDb_ReturnsTrue()
    {
        // WAL checkpoint on a non-WAL in-memory DB returns 0 pages busy —
        // the service always returns true from this branch.
        var result = await _svc.CheckpointWalAsync();

        result.Should().BeTrue();
    }

    [Fact]
    public async Task CheckpointWalAsync_WithCancellationToken_DoesNotThrow()
    {
        using var cts = new CancellationTokenSource();
        var act = async () => await _svc.CheckpointWalAsync(cts.Token);

        await act.Should().NotThrowAsync();
    }

    // ── VacuumAsync ───────────────────────────────────────────────────────────

    [Fact]
    public async Task VacuumAsync_InMemoryDb_ReturnsTrue()
    {
        var result = await _svc.VacuumAsync();

        result.Should().BeTrue();
    }

    [Fact]
    public async Task VacuumAsync_WithCancellationToken_DoesNotThrow()
    {
        using var cts = new CancellationTokenSource();
        var act = async () => await _svc.VacuumAsync(cts.Token);

        await act.Should().NotThrowAsync();
    }

    // ── GetStatsAsync ─────────────────────────────────────────────────────────

    [Fact]
    public async Task GetStatsAsync_InMemoryDb_DatabasePathMatchesDbName()
    {
        var stats = await _svc.GetStatsAsync();

        // GetDatabasePath() parses the connection string; for "Data Source=<name>;..."
        // SqliteConnectionStringBuilder.DataSource returns the bare name.
        stats.DatabasePath.Should().Be(_dbName);
    }

    [Fact]
    public async Task GetStatsAsync_InMemoryDb_HasPositivePageCount()
    {
        var stats = await _svc.GetStatsAsync();

        stats.PageCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task GetStatsAsync_InMemoryDb_HasPositivePageSize()
    {
        var stats = await _svc.GetStatsAsync();

        stats.PageSize.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task GetStatsAsync_InMemoryDb_HasJournalMode()
    {
        var stats = await _svc.GetStatsAsync();

        stats.JournalMode.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetStatsAsync_InMemoryDb_SizeBytesIsZero()
    {
        // Named in-memory SQLite has no physical file so FileInfo.Exists == false
        // → SizeBytes stays at 0.
        var stats = await _svc.GetStatsAsync();

        stats.SizeBytes.Should().Be(0);
    }

    [Fact]
    public async Task GetStatsAsync_WithCancellationToken_DoesNotThrow()
    {
        using var cts = new CancellationTokenSource();
        var act = async () => await _svc.GetStatsAsync(cts.Token);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task MaintainAsync_InMemoryDb_ReturnsTrue()
    {
        var result = await _svc.MaintainAsync();
        result.Should().BeTrue();
    }

    [Fact]
    public async Task MaintainAsync_BusyCheckpointPreservesCommittedWalRows()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-wal-");
        try
        {
            var path = Path.Combine(directory.FullName, "test.db");
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString();
            await using var writer = new SqliteConnection(connectionString);
            await writer.OpenAsync();
            await using var write = writer.CreateCommand();
            write.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE sample (value INTEGER); INSERT INTO sample VALUES (1);";
            await write.ExecuteNonQueryAsync();

            await using var reader = new SqliteConnection(connectionString);
            await reader.OpenAsync();
            await using var read = reader.CreateCommand();
            read.CommandText = "BEGIN;";
            await read.ExecuteNonQueryAsync();
            read.CommandText = "SELECT COUNT(*) FROM sample;";
            (await read.ExecuteScalarAsync()).Should().Be(1L);

            write.CommandText = "INSERT INTO sample VALUES (2);";
            await write.ExecuteNonQueryAsync();
            write.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            (await write.ExecuteScalarAsync()).Should().Be(1L, "the reader still holds the older snapshot");

            var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options;
            await using var db = new TorrentarrDbContext(options);
            var health = new DatabaseHealthService(NullLogger<DatabaseHealthService>.Instance, db);
            (await health.MaintainAsync()).Should().BeTrue();

            File.Exists(path + "-wal").Should().BeTrue();
            await using var verification = new SqliteConnection(connectionString);
            await verification.OpenAsync();
            await using var count = verification.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM sample;";
            (await count.ExecuteScalarAsync()).Should().Be(2L);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class RetirementGuardTests
{
    [Fact]
    public async Task InventoryInterruptionsShareOneWriterAdmissionAndPreserveNewerOrHealthyRows()
    {
        var commands = new RetirementInterruptionCommands();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connection).AddInterceptors(commands).Options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(0, 60);
        TorrentInfo Item(string hash) => new()
        {
            Hash = hash,
            Category = "movies",
            AddedOn = 1,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            Uploaded = 200
        };
        var active = Item("active");
        var absent = Item("absent");
        var healthy = Item("healthy");
        var newer = Item("newer");
        async Task Observe(TorrentInfo item, long seen)
        {
            item.ObservedAtUnixSeconds = seen;
            await RetirementGuard.EvaluateAsync(db, config, item, seen, default);
        }
        foreach (var item in new[] { active, absent, healthy, newer })
        {
            await Observe(item, 1000);
            await Observe(item, 1060);
        }
        await Observe(newer, 1062);
        active.UploadSpeed = newer.UploadSpeed = 1;
        commands.Armed = true;
        await RetirementGuard.ForgetAsync(db, config, "qBit", null, [active, healthy, newer], 1061, default);
        Assert.Equal(1, commands.Writes);
        var rows = await db.RetirementUploads.AsNoTracking().ToDictionaryAsync(row => row.Hash);
        Assert.Equal(("", 1061L, 1061L), (rows["ACTIVE"].UploadFingerprint, rows["ACTIVE"].Seen, rows["ACTIVE"].Since));
        Assert.Equal(("", 1061L, 1061L), (rows["ABSENT"].UploadFingerprint, rows["ABSENT"].Seen, rows["ABSENT"].Since));
        Assert.Equal((RetirementGuard.UploadEvidence(200), 1060L, 1000L), (rows["HEALTHY"].UploadFingerprint, rows["HEALTHY"].Seen, rows["HEALTHY"].Since));
        Assert.Equal((RetirementGuard.UploadEvidence(200), 1062L, 1000L), (rows["NEWER"].UploadFingerprint, rows["NEWER"].Seen, rows["NEWER"].Since));
    }

    [Fact]
    public async Task BusyInventoryBatchRetainsEveryInterruptionAndDoesNotResetHealthySibling()
    {
        var directory = Directory.CreateTempSubdirectory("retirement-inventory-batch-");
        try
        {
            var file = Path.Combine(directory.FullName, "state.db");
            var cs = $"Data Source={file};Pooling=False;Default Timeout=1";
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(cs).Options);
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
            var config = Config(0, 60);
            TorrentInfo Item(string hash) => new()
            {
                Hash = hash,
                Category = "movies",
                AddedOn = 1,
                Progress = 1,
                AmountLeft = 0,
                UploadSpeed = 0,
                Uploaded = 200
            };
            var first = Item("first");
            var second = Item("second");
            var healthy = Item("healthy");
            async Task<bool> Allowed(TorrentInfo item, long seen)
            {
                item.ObservedAtUnixSeconds = seen;
                return (await RetirementGuard.EvaluateAsync(db, config, item, seen, default)).Count == 0;
            }
            foreach (var torrent in new[] { first, second, healthy })
            {
                Assert.False(await Allowed(torrent, 1000));
                Assert.True(await Allowed(torrent, 1060));
            }
            await using var writer = new SqliteConnection(cs);
            await writer.OpenAsync();
            await using (var hold = writer.BeginTransaction(deferred: false))
            {
                first.UploadSpeed = second.UploadSpeed = 1;
                // Filtered inventory avoids a preceding scope-fence write, so this
                // lock exercises the failed batch of exact hash interruptions.
                await RetirementGuard.ForgetAsync(db, config, "qBit", "movies", [first, second, healthy], 1061, default);
                Assert.True(PendingAdditionalStallReset.IsPending(db, "qBit", retirement: true));
                Assert.Equal(2, Directory.GetFiles(file + ".stall-interruptions", "*.pending", SearchOption.AllDirectories).Length);
                await hold.RollbackAsync();
            }
            first.UploadSpeed = second.UploadSpeed = 0;
            Assert.False(await Allowed(first, 1062));
            Assert.False(await Allowed(second, 1062));
            Assert.True(await Allowed(healthy, 1062));
            Assert.False(PendingAdditionalStallReset.IsPending(db, "qBit", retirement: true));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task RepeatedRetirementScopeFenceDoesNotAcquireTheWriter()
    {
        var commands = new RetirementInterruptionCommands { Armed = true };
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connection).AddInterceptors(commands).Options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(0, 60);

        await RetirementGuard.ForgetAsync(db, config, "qBit", null, [], 1061, default);
        Assert.Equal(1, commands.ScopeWrites);
        await RetirementGuard.ForgetAsync(db, config, "qBit", null, [], 1061, default);
        await RetirementGuard.ForgetAsync(db, config, "qBit", null, [], 1060, default);
        Assert.Equal(1, commands.ScopeWrites);
        await RetirementGuard.ForgetAsync(db, config, "qBit", null, [], 1062, default);
        Assert.Equal(2, commands.ScopeWrites);
        Assert.Equal("1062", MaintenancePersistence.ReadRaw(db,
            MaintenancePersistence.Key("qBit", "$RETIREMENT-SCOPE", RetirementGuard.ScopeFence)));
    }

    private sealed class RetirementInterruptionCommands : DbCommandInterceptor
    {
        internal bool Armed { get; set; }
        internal int Writes { get; private set; }
        internal int ScopeWrites { get; private set; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("INSERT INTO torrentarr_retirement_upload", StringComparison.OrdinalIgnoreCase))
                Writes++;
            if (Armed && command.CommandText.Contains("INSERT INTO torrentarr_maintenance_state", StringComparison.OrdinalIgnoreCase))
                ScopeWrites++;
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData("{}", 0, true)]
    [InlineData("{\"num_complete\":null}", 0, true)]
    [InlineData("{\"num_complete\":-1}", 0, true)]
    [InlineData("{\"num_complete\":0}", 0, true)]
    [InlineData("{\"num_complete\":1}", 0, true)]
    [InlineData("{\"num_complete\":2}", 0, false)]
    [InlineData("{\"num_complete\":3}", 0, false)]
    [InlineData("{\"num_complete\":3}", 61, true)]
    public async Task SeederGuardUsesKnownFreshCounts(string json, int age, bool blocked)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var config = Config(2, 0);
        var torrent = JsonConvert.DeserializeObject<TorrentInfo>(json)!;
        torrent.ObservedAtUnixSeconds = 1000 - age;
        var result = await RetirementGuard.EvaluateAsync(db, config, torrent, 1000, default);
        Assert.Equal(blocked, result.Count > 0);
        if (json.Contains(":0"))
            Assert.Contains("Reported seeders=0;", Assert.Single(result).Reason);
    }

    [Fact]
    public async Task InactivityUsesPersistedContinuousEvidenceAndResetsAfterGapsOrChanges()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(2, 60);
        var item = new TorrentInfo { Hash = "hash", Category = "movies", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200, CompletePeers = 2 };
        async Task<bool> Allowed(long seen, TorrentarrDbContext dbContext)
        {
            item.ObservedAtUnixSeconds = seen;
            return (await RetirementGuard.EvaluateAsync(dbContext, config, item, seen, default)).Count == 0;
        }
        Assert.False(await Allowed(1000, db));
        Assert.False(await Allowed(1059, db));
        await using var restarted = new TorrentarrDbContext(options);
        Assert.True(await Allowed(1060, restarted));
        item.CompletePeers = 1;
        Assert.False(await Allowed(1061, restarted));
        item.CompletePeers = 2;
        item.Uploaded++;
        Assert.False(await Allowed(1062, restarted));
        Assert.True(await Allowed(1122, restarted));
        item.Uploaded = 1;
        Assert.False(await Allowed(1123, restarted));
        Assert.True(await Allowed(1183, restarted));
        Assert.False(await Allowed(1244, restarted));
        Assert.True(await Allowed(1304, restarted));
        await RetirementGuard.ForgetAsync(restarted, config, "qBit", "movies", [], 1305, default);
        Assert.True(await Allowed(1305, restarted)); // A category-filtered omission is not proof of absence.
        await RetirementGuard.ForgetAsync(restarted, config, "qBit", null, [], 1305, default);
        Assert.False(await Allowed(1305, restarted));
        Assert.False(await Allowed(1306, restarted));
        Assert.True(await Allowed(1366, restarted));
        item.AddedOn = 1300;
        Assert.False(await Allowed(1367, restarted));
        Assert.True(await Allowed(1427, restarted));
        config.TorrentClients["qBit"].Host = "other-client";
        Assert.False(await Allowed(1427, restarted));
        Assert.True(await Allowed(1487, restarted));
        var missing = new TorrentInfo
        {
            Hash = item.Hash,
            Category = item.Category,
            AddedOn = item.AddedOn,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            CompletePeers = 2,
            ObservedAtUnixSeconds = 1488
        };
        Assert.Contains(await RetirementGuard.EvaluateAsync(restarted, config, missing, 1488, default),
            blocker => blocker.Code == "retirement.upload-inactivity");
        Assert.False(await Allowed(1489, restarted));
        Assert.True(await Allowed(1549, restarted));
        item.UploadSpeed = 1;
        Assert.False(await Allowed(1550, restarted));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RawCategoryChangeRestartsContinuousRetirementProof(bool inventory, bool changed)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(0, 60);
        var item = new TorrentInfo { Hash = "hash", Category = "movies/child", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200, ObservedAtUnixSeconds = 1000 };
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1000, default));
        item.ObservedAtUnixSeconds = 1060;
        Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1060, default));
        item.Category = changed ? "movies /child" : "movies/child";
        item.ObservedAtUnixSeconds = 1061;
        if (inventory)
            await RetirementGuard.ForgetAsync(db, config, "qBit", null, [item], 1061, default);
        item.ObservedAtUnixSeconds = 1062;
        Assert.Equal(!changed, (await RetirementGuard.EvaluateAsync(db, config, item, 1062, default)).Count == 0);
        var row = db.RetirementUploads.AsNoTracking().Single();
        Assert.Equal(changed ? 1062 : 1000, row.Since);
        Assert.Equal(item.Category, row.Category);
    }

    [Fact]
    public async Task MissingCategoryIsNotAnObservedEmptyCategoryForRetirement()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(0, 60);
        var item = new TorrentInfo { Hash = "hash", Category = "", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200, ObservedAtUnixSeconds = 1000 };
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1000, default));
        item.ObservedAtUnixSeconds = 1060;
        Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1060, default));
        var omitted = new TorrentInfo { Hash = item.Hash, AddedOn = item.AddedOn, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200, ObservedAtUnixSeconds = 1061 };
        Assert.False(omitted.HasObservedCategory);
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, omitted, 1061, default));
        item.ObservedAtUnixSeconds = 1062;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1062, default));
        item.ObservedAtUnixSeconds = 1122;
        Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1122, default));
    }

    [Fact]
    public async Task FilteredInventoryPreservesUnknownButFencesPositiveActivity()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(0, 60);
        var item = new TorrentInfo { Hash = "hash", Category = "movies", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200 };
        item.ObservedAtUnixSeconds = 1000;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1000, default));
        item.ObservedAtUnixSeconds = 1060;
        Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1060, default));
        var unknown = new TorrentInfo { Hash = item.Hash, AddedOn = item.AddedOn };
        await RetirementGuard.ForgetAsync(db, config, "qBit", "movies", [unknown], 1060, default);
        Assert.Equal(1000, db.RetirementUploads.AsNoTracking().Single().Since);
        unknown.UploadSpeed = 1;
        await RetirementGuard.ForgetAsync(db, config, "qBit", "movies", [unknown], 1059, default);
        await RetirementGuard.ForgetAsync(db, config, "qBit", null, [], 1059, default);
        Assert.Equal(1000, db.RetirementUploads.AsNoTracking().Single().Since);
        await RetirementGuard.ForgetAsync(db, config, "qBit", "movies", [unknown], 1060, default);
        Assert.Equal("", db.RetirementUploads.AsNoTracking().Single().UploadFingerprint);
        item.ObservedAtUnixSeconds = 1061;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1061, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingIdleMetricRestartsSeparateRetirementContinuity(bool missingSpeed)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(0, 60);
        var item = new TorrentInfo { Hash = "hash", Category = "movies", AddedOn = 1, Progress = 1, Uploaded = 200, AmountLeft = 0, UploadSpeed = 0 };
        item.ObservedAtUnixSeconds = 1000;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1000, default));
        item.ObservedAtUnixSeconds = 1060;
        Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1060, default));
        var partial = new TorrentInfo
        {
            Hash = item.Hash,
            Category = item.Category,
            AddedOn = item.AddedOn,
            Progress = 1,
            Uploaded = item.Uploaded,
            ObservedAtUnixSeconds = 1061
        };
        if (missingSpeed) partial.AmountLeft = 0;
        else partial.UploadSpeed = 0;
        Assert.Contains(await RetirementGuard.EvaluateAsync(db, config, partial, 1061, default),
            blocker => blocker.Code == "retirement.upload-inactivity");
        var row = db.RetirementUploads.AsNoTracking().Single();
        Assert.Equal((1061L, 1061L, ""), (row.Since, row.Seen, row.UploadFingerprint));
        item.ObservedAtUnixSeconds = 1062;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1062, default));
        item.ObservedAtUnixSeconds = 1122;
        Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1122, default));
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("inventory")]
    [InlineData("inventory-first")]
    public async Task PositiveUploadObservationNeverCountsTowardIdleRetirement(string path)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(0, 60);
        var item = new TorrentInfo { Hash = "hash", Category = "movies", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200, ObservedAtUnixSeconds = 1000 };
        if (path != "inventory-first")
            Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1000, default));
        item.UploadSpeed = 1;
        item.ObservedAtUnixSeconds = 1030;
        if (path == "direct") Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1030, default));
        else await AutomationInventoryObservation.ObserveAsync(db, config, "qBit", null, [item], 1030, default, NullLogger.Instance);
        item.UploadSpeed = 0;
        item.ObservedAtUnixSeconds = 1029;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1030, default));
        item.ObservedAtUnixSeconds = 1030;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1030, default));
        item.ObservedAtUnixSeconds = 1060;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1060, default));
        item.ObservedAtUnixSeconds = 1090;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1090, default));
        item.ObservedAtUnixSeconds = 1120;
        Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1120, default));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task PositiveInventoryWithoutAdditionOrWhileDisabledBreaksContinuity(bool missingAddition, bool disabled)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(0, 60);
        var item = new TorrentInfo { Hash = "hash", Category = "movies", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200 };
        async Task<bool> Allowed(long seen)
        {
            item.ObservedAtUnixSeconds = seen;
            return (await RetirementGuard.EvaluateAsync(db, config, item, seen, default)).Count == 0;
        }
        Assert.False(await Allowed(1000));
        Assert.True(await Allowed(1060));
        if (disabled) config.TorrentClients["qBit"].CategorySeeding.MinimumUploadInactivitySeconds = 0;
        await RetirementGuard.ForgetAsync(db, config, "qBit", "movies", [new TorrentInfo
        { Hash = item.Hash, AddedOn = missingAddition ? 0 : item.AddedOn, UploadSpeed = 1 }], 1061, default);
        config.TorrentClients["qBit"].CategorySeeding.MinimumUploadInactivitySeconds = 60;
        Assert.False(await Allowed(1060));
        Assert.False(await Allowed(1061));
        Assert.False(await Allowed(1062));
        Assert.True(await Allowed(1122));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteInventoryFencesAnOlderFirstIdleObservation(bool present)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var config = Config(0, 60);
        var item = new TorrentInfo { Hash = "hash", Category = "movies", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200, ObservedAtUnixSeconds = 1000 };
        await RetirementGuard.ForgetAsync(db, config, "qBit", null, present ? [item] : [], 1030, default);
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1030, default));
        Assert.Empty(await db.RetirementUploads.ToListAsync());
        item.ObservedAtUnixSeconds = 1030;
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1030, default));
        Assert.Equal("", (await db.RetirementUploads.AsNoTracking().SingleAsync()).UploadFingerprint);
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1030, default));
        item.ObservedAtUnixSeconds = 1060;
        await RetirementGuard.ForgetAsync(db, config, "qBit", null, [item], 1060, default);
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1060, default));
        item.ObservedAtUnixSeconds = 1120;
        await RetirementGuard.ForgetAsync(db, config, "qBit", null, [item], 1120, default);
        Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1120, default));
        item.ObservedAtUnixSeconds = 1150;
        await RetirementGuard.ForgetAsync(db, config, "qBit", null, [item], 1150, default);
        Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1150, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupersededEnabledSnapshotCannotPublishFirstIdleProofAfterDisable(bool remotePublication)
    {
        var directory = Directory.CreateTempSubdirectory("retirement-publication-");
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var config = Config(0, 60);
            config.Apply(Config(0, 60), 1);
            var published = Path.Combine(directory.FullName, "active-config.json");
            if (remotePublication)
            {
                config.BindPublicationPath(Path.Combine(directory.FullName, "config.toml"));
                File.WriteAllText(published, """{"Revision":1}""");
            }
            var item = new TorrentInfo { Hash = "hash", Category = "movies", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200, ObservedAtUnixSeconds = 1000 };
            using (config.BeginOperation())
            {
                var disabled = Config(0, 0);
                if (remotePublication) File.WriteAllText(published, """{"Revision":2}""");
                else config.Apply(disabled, 2);
                await RetirementGuard.ForgetAsync(db, disabled, "qBit", "movies", [new TorrentInfo { Hash = item.Hash, UploadSpeed = 1 }], 1030, default);
                Assert.Empty(await db.RetirementUploads.ToListAsync());
                Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1030, default));
                Assert.Empty(await db.RetirementUploads.ToListAsync());
            }
            config.Apply(Config(0, 60), 3);
            if (remotePublication) File.WriteAllText(published, """{"Revision":3}""");
            using (config.BeginOperation())
            {
                item.ObservedAtUnixSeconds = 1060;
                Assert.NotEmpty(await RetirementGuard.EvaluateAsync(db, config, item, 1060, default));
                item.ObservedAtUnixSeconds = 1120;
                Assert.Empty(await RetirementGuard.EvaluateAsync(db, config, item, 1120, default));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("inventory")]
    [InlineData("absent")]
    [InlineData("counter")]
    public async Task FailedWriterPersistsRetirementReceiptAcrossFreshDatabaseContext(string path)
    {
        var directory = Directory.CreateTempSubdirectory("retirement-receipt-");
        try
        {
            var file = Path.Combine(directory.FullName, "original.db");
            var reopened = Path.Combine(directory.FullName, "reopened.db");
            TorrentarrDbContext Open(string dbPath) => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False;Default Timeout=1", options => options.CommandTimeout(1)).Options);
            var config = Config(0, 60);
            config.TorrentClients["other"] = config.TorrentClients["qBit"];
            var item = new TorrentInfo { Hash = "affected", Category = "movies", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200 };
            var other = new TorrentInfo { Hash = "other", Category = "movies", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200, ClientInstanceId = "other" };
            var sibling = new TorrentInfo { Hash = "sibling", Category = "movies", AddedOn = 1, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200 };
            async Task<bool> Allowed(TorrentarrDbContext db, TorrentInfo torrent, long seen)
            {
                torrent.ObservedAtUnixSeconds = seen;
                return (await RetirementGuard.EvaluateAsync(db, config, torrent, seen, default)).Count == 0;
            }
            await using (var db = Open(file))
            {
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
                Assert.False(await Allowed(db, item, 1000));
                Assert.True(await Allowed(db, item, 1060));
                Assert.False(await Allowed(db, other, 1000));
                Assert.True(await Allowed(db, other, 1060));
                Assert.False(await Allowed(db, sibling, 1000));
                Assert.True(await Allowed(db, sibling, 1060));
                await using var writer = new SqliteConnection($"Data Source={file};Pooling=False");
                await writer.OpenAsync();
                await using (var hold = writer.BeginTransaction(deferred: false))
                {
                    var sample = new TorrentInfo { Hash = item.Hash, Category = item.Category, UploadSpeed = 1, ObservedAtUnixSeconds = 1061 };
                    if (path == "direct") Assert.False(await Allowed(db, sample, 1061));
                    else if (path == "counter")
                    {
                        item.Uploaded = 201;
                        Assert.False(await Allowed(db, item, 1061));
                        item.Uploaded = 200;
                    }
                    else await RetirementGuard.ForgetAsync(db, config, "qBit", path == "absent" ? null : "movies",
                        path == "absent" ? [sibling] : [sample], 1061, default);
                    Assert.True(PendingAdditionalStallReset.IsPending(db, "qBit", retirement: true));
                    Assert.False(PendingAdditionalStallReset.IsPending(db, "qBit"));
                    Assert.False(PendingAdditionalStallReset.IsPending(db, "qBit", upload: true));
                    Assert.False(PendingAdditionalStallReset.IsPending(db, "other", retirement: true));
                    await hold.RollbackAsync();
                }
                await writer.CloseAsync();
                await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE)");
            }
            File.Copy(file, reopened);
            // A different database identity has no process-local pending dictionary: only the durable receipt can recover it.
            var receipts = file + ".stall-interruptions";
            Assert.NotEmpty(Directory.GetFiles(receipts, "*.pending", SearchOption.AllDirectories));
            foreach (var receipt in Directory.GetFiles(receipts, "*.pending", SearchOption.AllDirectories))
            {
                var target = Path.Combine(reopened + ".stall-interruptions", Path.GetRelativePath(receipts, receipt));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(receipt, target);
            }
            await using (var restart = Open(reopened))
            {
                Assert.True(PendingAdditionalStallReset.IsPending(restart, "qBit", retirement: true));
                Assert.False(await Allowed(restart, item, 1060));
                Assert.False(await Allowed(restart, item, 1061));
                Assert.False(await Allowed(restart, item, 1062));
                Assert.True(await Allowed(restart, item, 1122));
                Assert.True(await Allowed(restart, other, 1062));
                Assert.True(await Allowed(restart, sibling, 1062));
                Assert.False(PendingAdditionalStallReset.IsPending(restart, "qBit", retirement: true));
            }
            await using var original = Open(file);
            Assert.True(await PendingAdditionalStallReset.FlushRetirementAsync(original, "qBit", default, NullLogger.Instance));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqliteOnlyBackupRestartsRetirementInactivityWithoutChangingLiveEvidence(bool pendingInterruption)
    {
        var directory = Directory.CreateTempSubdirectory("retirement-backup-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.db");
            var destination = Path.Combine(directory.FullName, "backup.db");
            TorrentarrDbContext Open(string path) => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite($"Data Source={path};Pooling=False;Default Timeout=1", options => options.CommandTimeout(1)).Options);
            var config = Config(0, 60);
            config.TorrentClients["qBit"].TorrentScanIntervalSeconds = 300;
            var last = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10;
            var first = last - 60;
            var item = new TorrentInfo { Hash = "affected", Category = "movies", AddedOn = first - 3600, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 200 };
            var ahead = new TorrentInfo { Hash = "ahead", Category = "movies", AddedOn = first - 3600, Progress = 1, AmountLeft = 0, UploadSpeed = 0, Uploaded = 50 };
            var future = last + 300;
            async Task<bool> Allowed(TorrentarrDbContext db, TorrentInfo torrent, long seen)
            {
                torrent.ObservedAtUnixSeconds = seen;
                return (await RetirementGuard.EvaluateAsync(db, config, torrent, seen, default)).Count == 0;
            }

            await using var live = Open(source);
            await live.Database.EnsureCreatedAsync();
            await live.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
            try
            {
                Assert.False(await Allowed(live, item, first));
                Assert.True(await Allowed(live, item, last));
                Assert.False(await Allowed(live, ahead, future));
                var beforeBackup = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (pendingInterruption)
                {
                    await using var writer = new SqliteConnection($"Data Source={source};Pooling=False");
                    await writer.OpenAsync();
                    await using (var hold = writer.BeginTransaction(deferred: false))
                    {
                        item.UploadSpeed = 1;
                        Assert.False(await Allowed(live, item, last + 1));
                        item.UploadSpeed = 0;
                        Assert.True(PendingAdditionalStallReset.IsPending(live, "qBit", retirement: true));
                        Assert.NotEmpty(Directory.GetFiles(source + ".stall-interruptions", "*.pending", SearchOption.AllDirectories));
                        Assert.True(await DatabaseHealthService.BackupFileAsync(source, destination, NullLogger.Instance));
                        await hold.RollbackAsync();
                    }
                }
                else Assert.True(await DatabaseHealthService.BackupFileAsync(source, destination, NullLogger.Instance));

                var original = live.RetirementUploads.AsNoTracking().Single(row => row.Hash == "AFFECTED");
                Assert.Equal((RetirementGuard.UploadEvidence(200), last, first), (original.UploadFingerprint, original.Seen, original.Since));
                var originalAhead = live.RetirementUploads.AsNoTracking().Single(row => row.Hash == "AHEAD");
                Assert.Equal((RetirementGuard.UploadEvidence(50), future, future), (originalAhead.UploadFingerprint, originalAhead.Seen, originalAhead.Since));
                Assert.Equal(pendingInterruption, PendingAdditionalStallReset.IsPending(live, "qBit", retirement: true));

                await using var restored = Open(destination);
                Assert.False(PendingAdditionalStallReset.IsPending(restored, "qBit", retirement: true));
                var copied = restored.RetirementUploads.AsNoTracking().Single(row => row.Hash == "AFFECTED");
                var fresh = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1;
                Assert.InRange(fresh - last, 1, 600);
                Assert.False(await Allowed(restored, item, fresh));
                Assert.Equal("", copied.UploadFingerprint);
                Assert.True(copied.Seen >= beforeBackup);
                Assert.Equal(copied.Seen, copied.Since);
                var laterWatermark = restored.RetirementUploads.AsNoTracking().Single(row => row.Hash == "AHEAD");
                Assert.Equal(("", future, future), (laterWatermark.UploadFingerprint, laterWatermark.Seen, laterWatermark.Since));
                Assert.False(await Allowed(restored, item, fresh + 59));
                Assert.True(await Allowed(restored, item, fresh + 60));
            }
            finally
            {
                Assert.True(await PendingAdditionalStallReset.FlushRetirementAsync(live, "qBit", default, NullLogger.Instance));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task OrdinaryRemovalRechecksFreshCountsWithoutChangingOtherIntents()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var config = Config(2, 0);
        var torrent = new TorrentInfo
        {
            Hash = "hash",
            AddedOn = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds(),
            Category = "movies",
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            Ratio = 2,
            State = "uploading",
            IsPrivate = false,
            CompletePeers = 3,
            ObservedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        var current = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
        current.CompletePeers = 1;
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentTrackersAsync(torrent.Hash, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Url = "https://tracker.example/announce", Status = 2 }]);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([current]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit")).Returns(client.Object);
        var service = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);

        Assert.True(await service.ShouldRemoveTorrentAsync(torrent));
        Assert.Contains((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.OrdinaryRetirement)).Blockers,
            blocker => blocker.Code == "retirement.seeders");
        Assert.True((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.SeedingLimit)).Allowed);
        current.CompletePeers = 2;
        Assert.True((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.OrdinaryRetirement)).Allowed);
        torrent.State = "stalledUP";
        torrent.ObservedRetirementState = "stoppedUP";
        current.State = "stoppedUP";
        Assert.True((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.OrdinaryRetirement)).Allowed);
        current.State = "checkingUP";
        Assert.False((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.OrdinaryRetirement)).Allowed);
        current.State = "stoppedUP";
        config.TorrentClients["qBit"].CategorySeeding.Protection = new() { Enabled = true, CompletionMode = "ratio", AllowClientRatioClearance = true, AdditionalSeedHours = 0 };
        config.TorrentClients["qBit"].CategorySeeding.Protection!.MinimumRatio = 3;
        Assert.False((await service.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.OrdinaryRetirement)).Allowed);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(2, true)]
    public async Task DelayedAbsenceCannotInterruptNewlyAddedRetirementObservation(int secondsBetweenReads, bool oldIdentityPresent)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var oldDb = new TorrentarrDbContext(options);
        await oldDb.Database.EnsureCreatedAsync();
        await using var newDb = new TorrentarrDbContext(options);
        var config = Config(2, 60);
        var clock = new TestClock { Now = DateTimeOffset.FromUnixTimeSeconds(100) };
        var response = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = AutomationInventoryObservation.ReadAsync(oldDb, config, "qBit", null,
            () => response.Task, clock, default, NullLogger.Instance);
        clock.Now = clock.Now.AddSeconds(secondsBetweenReads);
        var observedAt = clock.Now.ToUnixTimeSeconds();
        var item = new TorrentInfo
        {
            Hash = "hash",
            Category = "movies",
            AddedOn = observedAt,
            Progress = 1,
            AmountLeft = 0,
            UploadSpeed = 0,
            Uploaded = 200,
            CompletePeers = 2,
            ObservedAtUnixSeconds = observedAt
        };
        Assert.NotEmpty(await RetirementGuard.EvaluateAsync(newDb, config, item, observedAt, default));
        Assert.Equal(RetirementGuard.UploadEvidence(200), Assert.Single(newDb.RetirementUploads.AsNoTracking()).UploadFingerprint);
        clock.Now = clock.Now.AddSeconds(3);
        response.SetResult(oldIdentityPresent
            ? [new() { Hash = item.Hash, Category = "movies", AddedOn = 1, UploadSpeed = 1, Uploaded = 50 }]
            : []);
        await pending;
        Assert.Equal(RetirementGuard.UploadEvidence(200), Assert.Single(newDb.RetirementUploads.AsNoTracking()).UploadFingerprint);
        // A later authoritative absence still interrupts the observation.
        await AutomationInventoryObservation.ReadAsync(newDb, config, "qBit", null,
            () => Task.FromResult(new List<TorrentInfo>()), clock, default, NullLogger.Instance);
        Assert.Equal("", Assert.Single(newDb.RetirementUploads.AsNoTracking()).UploadFingerprint);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static TorrentarrConfig Config(int seeders, int seconds)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new()
        {
            CategorySeeding = new()
            {
                RemoveTorrent = 1,
                MaxUploadRatio = 1,
                MinimumReportedSeeders = seeders,
                MinimumUploadInactivitySeconds = seconds
            }
        };
        return config;
    }
}

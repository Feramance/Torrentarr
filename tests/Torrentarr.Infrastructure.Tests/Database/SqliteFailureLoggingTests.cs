using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Database;

internal sealed class RecordingSqliteLogger<T> : ILogger<T>
{
    internal readonly List<(LogLevel Level, EventId Event, string Message)> Entries = [];
    internal Action<LogLevel, EventId>? OnLog { get; set; }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Entries.Add((logLevel, eventId, formatter(state, exception)));
        OnLog?.Invoke(logLevel, eventId);
    }
}

public sealed class SqliteFailureLoggingTests
{
    private sealed class RecordingProvider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;
        public void Dispose() { }
    }

    [Fact]
    public async Task KnownRetryIsDebugButUnscopedBusyAndNonBusyRemainErrors()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-sqlite-logging-");
        try
        {
            var logger = new RecordingSqliteLogger<SqliteFailureLoggingTests>();
            var connectionString = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            using var loggerFactory = LoggerFactory.Create(logging => logging.SetMinimumLevel(LogLevel.Debug)
                .AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning).AddProvider(new RecordingProvider(logger)));
            var builder = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).UseLoggerFactory(loggerFactory);
            builder.ConfigureSqliteFailureLogging(logger);
            using var db = new TorrentarrDbContext(builder.Options);
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            db.Database.SetCommandTimeout(1);
            // An actual SQLite constraint error must be visible even inside the retry boundary.
            db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_fixture BEFORE INSERT ON torrentarr_maintenance_state BEGIN SELECT RAISE(ABORT,'sensitive-fixture'); END;");
            await Assert.ThrowsAsync<SqliteException>(() => SqliteWriteRetry.RunAsync(db, "fixture write",
                ct => db.Database.ExecuteSqlRawAsync("INSERT INTO torrentarr_maintenance_state(Key,Data) VALUES ('fixture','secret-fixture')", ct), default, logger));
            Assert.Contains(logger.Entries, x => x.Level == LogLevel.Error && x.Event == RelationalEventId.CommandError && x.Message.Contains("19/1811"));
            Assert.DoesNotContain(logger.Entries, x => x.Message.Contains("sensitive-fixture") || x.Message.Contains("secret-fixture"));
            db.Database.ExecuteSqlRaw("DROP TRIGGER reject_fixture");
            logger.Entries.Clear();
            using var writer = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
            using (var transaction = writer.Database.BeginTransaction())
            {
                writer.Database.ExecuteSqlRaw("INSERT INTO torrentarr_maintenance_state(Key,Data) VALUES ('writer','fixture')");
                // Release the independent writer after the first real BUSY diagnostic, not before.
                logger.OnLog = (level, id) =>
                {
                    if (level != LogLevel.Debug || id != RelationalEventId.CommandError) return;
                    logger.OnLog = null;
                    transaction.Commit();
                };
                await SqliteWriteRetry.RunAsync(db, "fixture recover",
                    ct => db.Database.ExecuteSqlRawAsync("INSERT INTO torrentarr_maintenance_state(Key,Data) VALUES ('reader','fixture')", ct), default, logger);
            }
            Assert.Contains(logger.Entries, x => x.Level == LogLevel.Debug && x.Event == RelationalEventId.CommandError && x.Message.Contains("5/5"));
            Assert.Contains(logger.Entries, x => x.Level == LogLevel.Information && x.Message.Contains("recovered after contention"));
            Assert.DoesNotContain(logger.Entries, x => x.Level == LogLevel.Error);
            logger.Entries.Clear();
            using (var transaction = writer.Database.BeginTransaction())
            {
                writer.Database.ExecuteSqlRaw("UPDATE torrentarr_maintenance_state SET Data=Data");
                await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("UPDATE torrentarr_maintenance_state SET Data=Data"));
                Assert.Contains(logger.Entries, x => x.Level == LogLevel.Error && x.Event == RelationalEventId.CommandError && x.Message.Contains("5/5"));
                logger.Entries.Clear();
                await Assert.ThrowsAsync<SqliteWriteBusyException>(() => SqliteWriteRetry.RunAsync(db, "fixture exhaustion",
                    ct => db.Database.ExecuteSqlRawAsync("UPDATE torrentarr_maintenance_state SET Data=Data", ct), default));
                Assert.Contains(logger.Entries, x => x.Level == LogLevel.Debug && x.Event == RelationalEventId.CommandError);
                Assert.Contains(logger.Entries, x => x.Level == LogLevel.Warning && x.Message.Contains("write deferred"));
                Assert.DoesNotContain(logger.Entries, x => x.Level == LogLevel.Error);
                transaction.Rollback();
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingSaveAndBulkRetryClassifyOnlyRetryableAttempts(bool save)
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-sqlite-retry-logging-");
        try
        {
            var logger = new RecordingSqliteLogger<SqliteFailureLoggingTests>();
            var connectionString = $"Data Source={Path.Combine(directory.FullName, "test.db")};Pooling=False";
            var builder = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString);
            builder.ConfigureSqliteFailureLogging(logger);
            using var db = new TorrentarrDbContext(builder.Options);
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL");
            db.Database.ExecuteSqlRaw("INSERT INTO torrentarr_maintenance_state(Key,Data) VALUES ('fixture','before')");
            db.Database.SetCommandTimeout(1);
            using var writer = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connectionString).Options);
            string next = "after";
            Task<int> Write(int attempts = 3)
            {
                if (!save) return db.MaintenanceState.Where(row => row.Key == "fixture")
                    .ExecuteUpdateWithRetryAsync(set => set.SetProperty(row => row.Data, next), logger);
                db.MaintenanceState.Single(row => row.Key == "fixture").Data = next;
                return db.SaveChangesWithRetryAsync(logger, maxAttempts: attempts);
            }
            using (var transaction = writer.Database.BeginTransaction())
            {
                writer.Database.ExecuteSqlRaw("UPDATE torrentarr_maintenance_state SET Data=Data");
                logger.OnLog = (level, id) =>
                {
                    if (level != LogLevel.Debug || (id != RelationalEventId.CommandError && id != CoreEventId.SaveChangesFailed)) return;
                    logger.OnLog = null;
                    transaction.Commit();
                };
                Assert.Equal(1, await Write());
            }
            Assert.Contains(logger.Entries, x => x.Level == LogLevel.Debug && (x.Event == RelationalEventId.CommandError || x.Event == CoreEventId.SaveChangesFailed));
            Assert.DoesNotContain(logger.Entries, x => x.Level >= LogLevel.Warning);
            logger.Entries.Clear();
            next = "failed";
            using (var transaction = writer.Database.BeginTransaction())
            {
                writer.Database.ExecuteSqlRaw("UPDATE torrentarr_maintenance_state SET Data=Data");
                if (save) await Assert.ThrowsAsync<DbUpdateException>(() => Write(1));
                else await Assert.ThrowsAsync<SqliteException>(() => Write());
                Assert.Contains(logger.Entries, x => x.Level == LogLevel.Error && (x.Event == RelationalEventId.CommandError || x.Event == CoreEventId.SaveChangesFailed));
                transaction.Rollback();
            }
            db.ChangeTracker.Clear();
            Assert.Equal("after", db.MaintenanceState.AsNoTracking().Single(row => row.Key == "fixture").Data);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SaveChangesAndQueryErrorEventsKeepTheirTypedFailureClassification()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var logger = new RecordingSqliteLogger<SqliteFailureLoggingTests>();
        var builder = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection);
        builder.ConfigureSqliteFailureLogging(logger);
        using var db = new TorrentarrDbContext(builder.Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_fixture BEFORE INSERT ON torrentarr_maintenance_state BEGIN SELECT RAISE(ABORT,'fixture-secret'); END;");
        db.MaintenanceState.Add(new MaintenanceState { Key = "fixture", Data = "fixture-secret" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(logger.Entries, x => x.Level == LogLevel.Error && x.Event == CoreEventId.SaveChangesFailed && x.Message.Contains("19/1811"));
        Assert.DoesNotContain(logger.Entries, x => x.Message.Contains("fixture-secret"));
        logger.Entries.Clear();
        db.ChangeTracker.Clear();
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_maintenance_state");
        await Assert.ThrowsAsync<SqliteException>(() => db.MaintenanceState.AsNoTracking().ToListAsync());
        Assert.Contains(logger.Entries, x => x.Level == LogLevel.Error && x.Event == CoreEventId.QueryIterationFailed && x.Message.Contains("1/1"));
    }
}

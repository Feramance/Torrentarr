using System.Data;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Service for database health monitoring and maintenance.
/// Implements WAL checkpoint, VACUUM, and repair operations.
/// </summary>
public class DatabaseHealthService : IDatabaseHealthService
{
    private static readonly string[] SqliteCompanionSuffixes = ["-wal", "-shm", "-journal"];

    private readonly ILogger<DatabaseHealthService> _logger;
    private readonly TorrentarrDbContext _dbContext;
    private readonly string _dbPath;
    private readonly IOperationalIssueReporter? _issues;

    public DatabaseHealthService(
        ILogger<DatabaseHealthService> logger,
        TorrentarrDbContext dbContext, IOperationalIssueReporter? issues = null)
    {
        _logger = logger;
        _issues = issues;
        _dbContext = dbContext;
        _dbPath = GetDatabasePath();
    }

    public async Task<DatabaseHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var result = new DatabaseHealthResult
        {
            CheckedAt = DateTime.UtcNow
        };

        try
        {
            var stats = await GetStatsAsync(cancellationToken);
            result.SizeBytes = stats.SizeBytes;
            result.WalSizeBytes = stats.WalSizeBytes;
            result.PageCount = stats.PageCount;

            await using var connection = OpenProbeConnection(readOnly: true);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check(1)";
            var checkResult = await command.ExecuteScalarAsync(cancellationToken);

            if (checkResult?.ToString() == "ok")
            {
                result.IsHealthy = true;
                result.Message = "Database integrity check passed";
                _logger.LogDebug("Database health check passed: {Size}MB, WAL: {WalSize}MB",
                    result.SizeBytes / 1024.0 / 1024.0,
                    result.WalSizeBytes / 1024.0 / 1024.0);
            }
            else
            {
                result.IsHealthy = false;
                result.Message = $"Integrity check failed: {checkResult}";
                _logger.LogWarning("Database integrity check failed: {Result}", checkResult);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 })
        {
            result.Deferred = true;
            result.Message = "Database quick check deferred while SQLite was busy.";
            _logger.LogDebug("SQLite health check deferred due to contention");
            return result;
        }
        catch (Exception ex)
        {
            result.IsHealthy = false;
            result.Message = $"Health check error: {DiagnosticText.Error(ex)}";
            _logger.LogError(ex, "Error checking database health");
        }

        if (_issues != null)
        {
            var issue = new OperationalIssueReport("database.health", "system", "Database health could not be confirmed", "Persistent state may be unavailable; safety-sensitive work remains held back.", "Inspect database logs, storage access and recovery status.");
            if (result.IsHealthy) await _issues.ResolveAsync(issue, cancellationToken); else await _issues.ReportAsync(issue.WithEvidence($"Database={_dbPath}; checked={result.CheckedAt:O}; size={result.SizeBytes} bytes; WAL={result.WalSizeBytes} bytes; pages={result.PageCount}; {result.Message}"), cancellationToken);
        }
        return result;
    }

    public async Task<bool> CheckpointWalAsync(CancellationToken cancellationToken = default)
        => await SampleWalAsync(cancellationToken) != null;

    public async Task<DatabaseWalSample?> SampleWalAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = OpenProbeConnection(readOnly: false);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            var wal = new FileInfo(_dbPath + "-wal");
            var sample = new DatabaseWalSample(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2),
                wal.Exists ? wal.Length : 0);
            _logger.LogDebug("SQLite passive checkpoint: busy={Busy}, frames={Frames}, checkpointed={Checkpointed}, remaining={Remaining}, walBytes={WalBytes}",
                sample.Busy, sample.LogFrames, sample.CheckpointedFrames, sample.RemainingFrames, sample.WalSizeBytes);
            return sample;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 })
        {
            _logger.LogDebug("SQLite passive checkpoint deferred due to contention");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SQLite passive checkpoint could not run");
            return null;
        }
    }

    private SqliteConnection OpenProbeConnection(bool readOnly)
    {
        var settings = new SqliteConnectionStringBuilder(_dbContext.Database.GetDbConnection().ConnectionString)
        {
            Pooling = false,
            DefaultTimeout = 1
        };
        if (settings.Mode != SqliteOpenMode.Memory && settings.DataSource != ":memory:")
            settings.Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite;
        return new SqliteConnection(settings.ToString());
    }

    public async Task<bool> VacuumAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var stats = await GetStatsAsync(cancellationToken);
            _logger.LogInformation(
                "Running VACUUM on database: {Path} (current size: {Size}MB)",
                _dbPath, stats.SizeBytes / 1024.0 / 1024.0);

            var connection = _dbContext.Database.GetDbConnection();
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = "VACUUM";
            await command.ExecuteNonQueryAsync(cancellationToken);

            await connection.CloseAsync();

            var newStats = await GetStatsAsync(cancellationToken);
            var savedBytes = stats.SizeBytes - newStats.SizeBytes;

            _logger.LogInformation(
                "VACUUM completed successfully. Size reduced from {OldSize}MB to {NewSize}MB (saved {Saved}MB)",
                stats.SizeBytes / 1024.0 / 1024.0,
                newStats.SizeBytes / 1024.0 / 1024.0,
                savedBytes / 1024.0 / 1024.0);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "VACUUM failed");
            return false;
        }
    }

    public Task<bool> BackupAsync(string destPath, CancellationToken cancellationToken = default)
        => BackupFileAsync(_dbPath, destPath, _logger, cancellationToken);

    public static async Task<bool> BackupFileAsync(string sourcePath, string destinationPath, ILogger logger, CancellationToken ct = default)
    {
        string? temporary = null;
        try
        {
            var sourceFile = new FileInfo(sourcePath);
            if (!sourceFile.Exists) throw new FileNotFoundException("Database file not found.", sourcePath);
            var destinationFile = new FileInfo(destinationPath);
            var destination = destinationFile.FullName;
            if (IsLiveDatabasePath(destination, sourceFile.FullName) || IsResolvedLiveDatabasePath(destinationFile, sourceFile))
                throw new IOException("Backup destination resolves to the source database or one of its SQLite companion files.");

            RejectDestinationWithCompanions(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (new FileStream(temporary, options)) { }

            static SqliteConnection Open(string path, SqliteOpenMode mode) => new(
                new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
            await using (var source = Open(sourcePath, SqliteOpenMode.ReadOnly))
            await using (var backup = Open(temporary, SqliteOpenMode.ReadWriteCreate))
            {
                await source.OpenAsync(ct);
                await backup.OpenAsync(ct);
                source.BackupDatabase(backup);
                await using var check = backup.CreateCommand();
                check.CommandText = "PRAGMA quick_check";
                if (!string.Equals((await check.ExecuteScalarAsync(ct))?.ToString(), "ok", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Database backup failed integrity quick_check.");
            }

            ct.ThrowIfCancellationRequested();
            RejectDestinationWithCompanions(destination);
            File.Move(temporary, destination, overwrite: true);
            logger.LogInformation("Database backup complete: {Destination}", destination);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Database backup failed");
            return false;
        }
        finally
        {
            if (temporary != null && File.Exists(temporary)) File.Delete(temporary);
        }

        static void RejectDestinationWithCompanions(string destination)
        {
            if (SqliteCompanionSuffixes.Any(suffix => File.Exists(destination + suffix)))
                throw new IOException("Backup destination has SQLite companion files. Close its database or select a different path.");
        }

        static bool IsLiveDatabasePath(string destination, string source)
        {
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return destination.Equals(source, comparison)
                || SqliteCompanionSuffixes.Any(suffix => destination.Equals(source + suffix, comparison));
        }

        static bool IsResolvedLiveDatabasePath(FileInfo destination, FileInfo source)
        {
            var resolvedSource = ResolvePath(source);
            var resolvedDestination = ResolvePath(destination);
            return IsLiveDatabasePath(resolvedDestination, resolvedSource)
                || (OperatingSystem.IsLinux()
                    && IsLiveDatabasePath(Path.GetFileName(resolvedDestination), Path.GetFileName(resolvedSource))
                    && Path.GetDirectoryName(resolvedDestination) is { } destinationDirectory
                    && Directory.Exists(destinationDirectory)
                    && RootHardlinkInspector.AreSameDirectory(Path.GetDirectoryName(resolvedSource)!, destinationDirectory));
        }

        static string ResolvePath(FileSystemInfo item)
        {
            var parent = item is DirectoryInfo directory ? directory.Parent : ((FileInfo)item).Directory;
            if (parent == null) return item.FullName;
            if (item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0
                && item.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                return ResolvePath(target);
            return Path.Combine(ResolvePath(parent), item.Name);
        }
    }

    public async Task<bool> MaintainAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_dbPath) || !File.Exists(_dbPath))
            return true;

        if (!await CheckpointWalAsync(cancellationToken))
            _logger.LogWarning("WAL checkpoint failed during database maintenance");

        var health = await CheckHealthAsync(cancellationToken);
        if (health.Deferred) return false;
        if (health.IsHealthy)
        {
            _logger.LogDebug("Database maintenance: health check passed");
            return true;
        }

        _logger.LogError("Database health check failed during maintenance: {Message}. Stop Torrentarr and its workers before recovering the database offline.", health.Message);
        return false;
    }

    public async Task<DatabaseStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        var stats = new DatabaseStats
        {
            DatabasePath = _dbPath
        };

        try
        {
            var fileInfo = new FileInfo(_dbPath);
            if (fileInfo.Exists)
            {
                stats.SizeBytes = fileInfo.Length;
            }

            var walPath = $"{_dbPath}-wal";
            if (File.Exists(walPath))
            {
                stats.WalSizeBytes = new FileInfo(walPath).Length;
            }

            await using var connection = OpenProbeConnection(readOnly: true);
            await connection.OpenAsync(cancellationToken);

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA page_count";
                stats.PageCount = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
            }

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA page_size";
                stats.PageSize = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
            }

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA freelist_count";
                stats.FreePages = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
            }

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode";
                stats.JournalMode = (await command.ExecuteScalarAsync(cancellationToken))?.ToString() ?? "";
            }

            await connection.CloseAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting database stats");
        }

        return stats;
    }

    private string GetDatabasePath()
    {
        var connection = _dbContext.Database.GetDbConnection();
        var connectionString = connection.ConnectionString;

        var builder = new SqliteConnectionStringBuilder(connectionString);
        return builder.DataSource;
    }
}

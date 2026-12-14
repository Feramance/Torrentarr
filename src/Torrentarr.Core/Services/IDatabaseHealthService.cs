namespace Torrentarr.Core.Services;

/// <summary>
/// Service for database health monitoring and maintenance
/// </summary>
public interface IDatabaseHealthService
{
    /// <summary>
    /// Check database integrity
    /// </summary>
    Task<DatabaseHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempt a passive WAL checkpoint.
    /// </summary>
    Task<bool> CheckpointWalAsync(CancellationToken cancellationToken = default);
    Task<DatabaseWalSample?> SampleWalAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Run VACUUM to reclaim space and optimize
    /// </summary>
    Task<bool> VacuumAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Online SQLite backup to <paramref name="destPath"/> (qBitrr <c>backup_database.py</c>).
    /// </summary>
    Task<bool> BackupAsync(string destPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Periodic maintenance: WAL checkpoint and health check.
    /// </summary>
    Task<bool> MaintainAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get database statistics (size, WAL size, page count)
    /// </summary>
    Task<DatabaseStats> GetStatsAsync(CancellationToken cancellationToken = default);
}

public sealed record DatabaseWalSample(int Busy, long LogFrames, long CheckpointedFrames, long WalSizeBytes)
{
    public long RemainingFrames => Math.Max(0, LogFrames - CheckpointedFrames);
}

public class DatabaseHealthResult
{
    public bool IsHealthy { get; set; }
    public bool Deferred { get; set; }
    public string Message { get; set; } = "";
    public long SizeBytes { get; set; }
    public long WalSizeBytes { get; set; }
    public int PageCount { get; set; }
    public DateTime CheckedAt { get; set; } = DateTime.UtcNow;
}

public class DatabaseStats
{
    public long SizeBytes { get; set; }
    public long WalSizeBytes { get; set; }
    public int PageCount { get; set; }
    public int PageSize { get; set; }
    public long FreePages { get; set; }
    public string JournalMode { get; set; } = "";
    public string DatabasePath { get; set; } = "";
}

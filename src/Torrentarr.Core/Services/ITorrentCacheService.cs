namespace Torrentarr.Core.Services;

/// <summary>
/// Service for caching torrent-related data to reduce API calls
/// </summary>
public interface ITorrentCacheService
{
    /// <summary>
    /// Get cached category for a torrent hash
    /// </summary>
    string? GetCategory(string instanceId, string hash);

    /// <summary>
    /// Set cached category for a torrent hash
    /// </summary>
    void SetCategory(string instanceId, string hash, string category);

    /// <summary>
    /// Get cached name for a torrent hash
    /// </summary>
    string? GetName(string instanceId, string hash);

    /// <summary>
    /// Set cached name for a torrent hash
    /// </summary>
    void SetName(string instanceId, string hash, string name);

    /// <summary>
    /// Check if hash is in the timed ignore cache
    /// </summary>
    bool IsInIgnoreCache(string instanceId, string hash);

    /// <summary>
    /// Add hash to timed ignore cache
    /// </summary>
    void AddToIgnoreCache(string instanceId, string hash, TimeSpan duration);

    /// <summary>
    /// Remove hash from ignore cache
    /// </summary>
    void RemoveFromIgnoreCache(string instanceId, string hash);

    /// <summary>
    /// Check if download-phase file priorities have already been applied to this torrent hash.
    /// </summary>
    bool AreFilePrioritiesApplied(string qBitInstanceName, string hash);

    /// <summary>
    /// Mark a torrent hash as having its download-phase file priorities applied.
    /// </summary>
    void MarkFilePrioritiesApplied(string qBitInstanceName, string hash);

    /// <summary>
    /// Clear all caches
    /// </summary>
    void Clear();
    void InvalidateTorrent(string instanceId, string hash);

    /// <summary>
    /// Clean expired entries from all caches
    /// </summary>
    void CleanExpired();

    /// <summary>
    /// Check if completed-file filtering has confirmed this torrent is safe to import.
    /// </summary>
    bool IsFileFiltered(string qBitInstanceName, string hash);

    /// <summary>
    /// Mark a torrent hash as having passed completed-file filtering.
    /// </summary>
    void MarkFileFiltered(string qBitInstanceName, string hash);

    void InvalidateFileFiltering(string instanceId, string hash);

    /// <summary>
    /// Check whether a deferred allowlist cleanup is still inside its retry cooldown.
    /// </summary>
    bool IsAllowlistRetryCoolingDown(string qBitInstanceName, string hash, TimeSpan cooldown);

    /// <summary>
    /// Record a deferred allowlist cleanup so the next retry waits for the cooldown.
    /// </summary>
    void MarkAllowlistRetry(string qBitInstanceName, string hash);

    /// <summary>Report a changed diagnostic; null evidence clears a resolved stream. State is scoped to client and torrent.</summary>
    bool DiagnosticChanged(string instanceId, string hash, string stream, string? evidence);
}

public class TorrentCacheStats
{
    public int CategoryCacheSize { get; set; }
    public int NameCacheSize { get; set; }
    public int IgnoreCacheSize { get; set; }
    public DateTime LastCleaned { get; set; }
}

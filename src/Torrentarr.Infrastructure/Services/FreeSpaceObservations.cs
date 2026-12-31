using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Last completed allocations, shared through the database by the allocator and WebUI.</summary>
public sealed class FreeSpaceObservations
{
    public sealed record Allocation(long? CommittedBytes, long? RemainingBytes, DateTimeOffset CompletedAt, string? BlockedReason,
        bool EnforcementFailed = false, DateTimeOffset? StartedAt = null);
    private readonly string _session = Guid.NewGuid().ToString("N");
    // Only an unavailable-publication fence; no allocation is kept in memory after a pass.
    private sealed record PublicationFence(long Revision, long Sequence);
    private readonly ConcurrentDictionary<(string Client, string Path), PublicationFence> _unpublished = new();
    private long _sequence;
    private readonly SemaphoreSlim _pruneGate = new(1);
    private long _prunedRevision = -1;
    private static (string Client, string Path) Key(string client, string path) =>
        (client.ToUpperInvariant(), OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path);

    public Allocation? Get(TorrentarrDbContext db, string client, string path, long revision)
    {
        var key = Key(client, path);
        if (!db.Database.IsSqlite() || _unpublished.TryGetValue(key, out var failed) && failed.Revision >= revision) return null;
        var timeout = db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("free-space observation read");
            db.Database.SetCommandTimeout(1);
            var row = db.Set<FreeSpaceObservationRecord>().AsNoTracking().SingleOrDefault(item => item.Client == key.Client
                && item.Path == key.Path && item.Session == _session && item.Revision == revision);
            if (row == null || _unpublished.TryGetValue(key, out failed) && failed.Revision >= revision) return null;
            return new(row.CommittedBytes, row.RemainingBytes, new DateTimeOffset(row.CompletedAtUtcTicks, TimeSpan.Zero),
                row.BlockedReason, row.EnforcementFailed, row.StartedAtUtcTicks is { } started ? new DateTimeOffset(started, TimeSpan.Zero) : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { return null; }
        finally { db.Database.SetCommandTimeout(timeout); }
    }

    public async Task SetAsync(TorrentarrDbContext db, string client, string path, long revision, Allocation allocation,
        CancellationToken ct, ILogger? logger = null, IOperationalIssueReporter? issues = null, TorrentarrConfig? config = null)
    {
        if (!db.Database.IsSqlite()) return;
        ct.ThrowIfCancellationRequested();
        await _pruneGate.WaitAsync(ct);
        try
        {
            if (config != null && (!config.IsOperationCurrent() || config.LatestRevision != revision)) return;
            var key = Key(client, path);
            // Fence the previous observation immediately; only an atomic successful publication clears it.
            var fence = new PublicationFence(revision, Interlocked.Increment(ref _sequence));
            _unpublished.AddOrUpdate(key, fence, (_, old) => old.Revision > revision ? old : fence);
            try
            {
                await SqliteWriteRetry.RunAsync(db, "publish free-space observation", token =>
                    db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO torrentarr_free_space_observations (Client, Path, Session, Revision, CommittedBytes, RemainingBytes,
                            CompletedAtUtcTicks, StartedAtUtcTicks, BlockedReason, EnforcementFailed)
                        VALUES ({key.Client}, {key.Path}, {_session}, {revision}, {allocation.CommittedBytes}, {allocation.RemainingBytes},
                            {allocation.CompletedAt.UtcTicks}, {allocation.StartedAt?.UtcTicks}, {allocation.BlockedReason}, {allocation.EnforcementFailed})
                        ON CONFLICT(Client, Path) DO UPDATE SET Session=excluded.Session, Revision=excluded.Revision,
                            CommittedBytes=excluded.CommittedBytes, RemainingBytes=excluded.RemainingBytes,
                            CompletedAtUtcTicks=excluded.CompletedAtUtcTicks, StartedAtUtcTicks=excluded.StartedAtUtcTicks,
                            BlockedReason=excluded.BlockedReason, EnforcementFailed=excluded.EnforcementFailed
                        WHERE Session != excluded.Session OR Revision < excluded.Revision
                            OR Revision = excluded.Revision AND CompletedAtUtcTicks <= excluded.CompletedAtUtcTicks
                        """, token), ct, logger, issues, client: client);
                // A newer already-committed revision/observation also supersedes this attempt.
                _unpublished.TryRemove(new KeyValuePair<(string Client, string Path), PublicationFence>(key, fence));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                logger?.LogDebug(ex, "Free-space observation could not be published; previous allocation withheld.");
            }
        }
        finally { _pruneGate.Release(); }
    }

    internal async Task ReconcileAsync(TorrentarrDbContext db, TorrentarrConfig config, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        await _pruneGate.WaitAsync(ct);
        try
        {
            var revision = config.Revision;
            if (_prunedRevision == revision || !config.IsOperationCurrent()) return;
            var active = config.GetAllTorrentClients().Where(pair => !pair.Value.Disabled)
                .SelectMany(pair => pair.Value.FreeSpace.Where(monitor => monitor.Enabled && !string.IsNullOrWhiteSpace(monitor.Path)).Select(monitor => Key(pair.Key, monitor.Path))).ToHashSet();
            var timeout = db.Database.GetCommandTimeout();
            try
            {
                using var recovery = SqliteFailureLogging.EnterRecovery("free-space observation pruning");
                db.Database.SetCommandTimeout(1);
                var rows = await db.Set<FreeSpaceObservationRecord>().AsNoTracking().Select(row => new { row.Client, row.Path, row.Session, row.Revision }).ToListAsync(ct);
                foreach (var row in rows.Where(row => row.Session != _session || row.Revision < revision || row.Revision == revision && !active.Contains((row.Client, row.Path))))
                    await db.Set<FreeSpaceObservationRecord>().Where(item => item.Client == row.Client && item.Path == row.Path
                        && item.Session == row.Session && item.Revision == row.Revision).ExecuteDeleteAsync(ct);
                foreach (var entry in _unpublished)
                    if (entry.Value.Revision < revision || entry.Value.Revision == revision && !active.Contains(entry.Key)) _unpublished.TryRemove(entry);
                _prunedRevision = revision;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { /* Retry cleanup next pass. */ }
            finally { db.Database.SetCommandTimeout(timeout); }
        }
        finally { _pruneGate.Release(); }
    }
}

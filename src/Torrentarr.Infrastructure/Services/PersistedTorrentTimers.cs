using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Services;
using System.Security.Cryptography;
using System.Text.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal static class PersistedTorrentTimers
{
    internal const string Operation = "persist torrent timers";
    internal static Task<T> RetryAsync<T>(TorrentarrDbContext db, TorrentInfo torrent, Func<T> operation,
        CancellationToken ct, ILogger? logger = null, IOperationalIssueReporter? issues = null)
        => SqliteWriteRetry.RunAsync(db, Operation, _ => Task.FromResult(operation()), ct, logger, issues, client: torrent.ClientInstanceId);

    internal const string Download = "download";
    internal const string MetadataObservation = "metadata-observation";
    internal const string DownloadObservation = "download-observation";
    internal const string DownloadBaseObservation = "download-base-observation";
    internal const string Upload = "upload";
    internal const string LegacyUpload = "legacy-upload";

    internal static string Evidence(TorrentClientInstanceConfig? cfg, TorrentInfo torrent, params object?[] values)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { Host = cfg?.Host, Port = cfg?.Port, Type = cfg?.Type, torrent.SavePath, torrent.ContentPath, Values = values })));

    internal static bool IsFresh(TorrentInfo torrent, long now, int scanInterval)
        => torrent.ObservedAtUnixSeconds > 0 && torrent.ObservedAtUnixSeconds <= now
            && now - torrent.ObservedAtUnixSeconds <= 2L * scanInterval;

    internal static TorrentTimer? Observe(TorrentarrDbContext db, TorrentInfo torrent, string kind, string evidence,
        long observedAt, long start, long duration, long resetBefore = 0)
    {
        if (torrent.AddedOn <= 0 || torrent.AddedOn > observedAt || start <= 0 || start > observedAt
            || duration < 0 || !torrent.HasObservedCategory || string.IsNullOrEmpty(torrent.Hash) || string.IsNullOrEmpty(torrent.ClientInstanceId))
            return null;
        if ((kind is Download or MetadataObservation or DownloadObservation or DownloadBaseObservation) && PendingAdditionalStallReset.IsPending(db, torrent.ClientInstanceId)
            || (kind is Upload or LegacyUpload) && PendingAdditionalStallReset.IsPending(db, torrent.ClientInstanceId, upload: true))
            return null;
        var client = torrent.ClientInstanceId.ToUpperInvariant();
        var hash = torrent.Hash.ToUpperInvariant();
        var category = CategoryPathHelper.NormalizeCategory(torrent.Category);
        var expires = start + duration;
        // A single short write preserves the original start across restarts and recalculates expiry
        // only from the current duration. An older scanner cannot overwrite newer observations.
        var row = WithShortTimeout(db, () =>
        {
            var query = db.TorrentTimers.AsNoTracking().Where(t => t.Client == client && t.Hash == hash
                && t.AddedOn == torrent.AddedOn && t.Kind == kind);
            var existing = query.SingleOrDefault();
            if (existing != null && (existing.ObservedAtUtc > observedAt
                || existing.ObservedAtUtc == observedAt && (existing.StartedAtUtc == 0
                    || existing.Category == category && existing.Evidence == evidence
                    && existing.StartedAtUtc >= resetBefore && existing.StartedAtUtc <= observedAt
                    && existing.ExpiresAtUtc == existing.StartedAtUtc + duration))) return existing;
            db.Database.ExecuteSqlInterpolated($"""
                INSERT INTO torrentarr_timers (Client, Hash, AddedOn, Kind, Category, Evidence, ObservedAtUtc, StartedAtUtc, ExpiresAtUtc)
                VALUES ({client}, {hash}, {torrent.AddedOn}, {kind}, {category}, {evidence}, {observedAt}, {start}, {expires})
                ON CONFLICT (Client, Hash, AddedOn, Kind) DO UPDATE SET
                    StartedAtUtc = CASE WHEN StartedAtUtc = 0 THEN excluded.ObservedAtUtc
                        WHEN Category = excluded.Category AND Evidence = excluded.Evidence
                        AND StartedAtUtc >= {resetBefore} AND StartedAtUtc <= excluded.ObservedAtUtc
                        THEN StartedAtUtc ELSE excluded.StartedAtUtc END,
                    ExpiresAtUtc = CASE WHEN StartedAtUtc = 0 THEN excluded.ObservedAtUtc + {duration}
                        WHEN Category = excluded.Category AND Evidence = excluded.Evidence
                        AND StartedAtUtc >= {resetBefore} AND StartedAtUtc <= excluded.ObservedAtUtc
                        THEN StartedAtUtc + {duration} ELSE excluded.ExpiresAtUtc END,
                    Category = excluded.Category, Evidence = excluded.Evidence, ObservedAtUtc = excluded.ObservedAtUtc
                WHERE excluded.ObservedAtUtc > ObservedAtUtc
                    OR (excluded.ObservedAtUtc = ObservedAtUtc AND StartedAtUtc > 0)
                """);
            return query.SingleOrDefault();
        });
        return row != null && row.StartedAtUtc > 0 && row.ObservedAtUtc == observedAt && row.Evidence == evidence && row.Category == category
            ? row : null;
    }

    internal static void Forget(TorrentarrDbContext db, TorrentInfo torrent, long observedAt, params string[] kinds)
    {
        if (!db.Database.IsSqlite()) return;
        var client = torrent.ClientInstanceId.ToUpperInvariant();
        var hash = torrent.Hash.ToUpperInvariant();
        var query = db.TorrentTimers.Where(t => t.Client == client && t.Hash == hash && t.AddedOn == torrent.AddedOn
            && (t.ObservedAtUtc < observedAt || t.ObservedAtUtc == observedAt && t.StartedAtUtc > 0));
        if (kinds.Length != 0) query = query.Where(t => kinds.Contains(t.Kind));
        // Keep the invalidation timestamp so an older in-flight observation cannot recreate a cleared timer.
        // Never-observed timers remain a no-op and do not acquire SQLite's writer lock.
        try
        {
            WithShortTimeout(db, () => query.Any() ? query.ExecuteUpdate(update => update
                .SetProperty(t => t.ObservedAtUtc, observedAt).SetProperty(t => t.StartedAtUtc, 0)
                .SetProperty(t => t.ExpiresAtUtc, 0).SetProperty(t => t.Evidence, "")) : 0);
        }
        catch (Exception ex) when (observedAt > 0 && torrent.AddedOn > 0
            && SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 })
        {
            foreach (var kind in kinds)
                PendingAdditionalStallReset.RecordTimer(db, torrent.ClientInstanceId, torrent.Hash, torrent.AddedOn, kind, observedAt, NullLogger.Instance);
            throw;
        }
    }

    internal static Task ForgetObservedTimerAsync(TorrentarrDbContext db, string clientId, string hash, long addedOn,
        string kind, long observedAt, CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues)
    {
        var client = clientId.ToUpperInvariant();
        var query = db.TorrentTimers.Where(t => t.Client == client && t.Hash == hash && t.AddedOn == addedOn && t.Kind == kind
            && (t.ObservedAtUtc < observedAt || t.ObservedAtUtc == observedAt && t.StartedAtUtc > 0));
        return SqliteWriteRetry.RunAsync(db, Operation, async token => await query.ExecuteUpdateAsync(update => update
            .SetProperty(t => t.ObservedAtUtc, observedAt).SetProperty(t => t.StartedAtUtc, 0)
            .SetProperty(t => t.ExpiresAtUtc, 0).SetProperty(t => t.Evidence, ""), token), ct, logger, issues, client: clientId);
    }

    internal static Task ForgetObservationsForClientAsync(TorrentarrDbContext db, string clientId, long observedAt,
        bool upload, CancellationToken ct, ILogger? logger = null, IOperationalIssueReporter? issues = null)
    {
        if (!db.Database.IsSqlite()) return Task.CompletedTask;
        var client = clientId.ToUpperInvariant();
        var firstKind = upload ? Upload : MetadataObservation;
        var secondKind = upload ? LegacyUpload : DownloadObservation;
        var query = db.TorrentTimers.Where(t => t.Client == client
            && (t.Kind == firstKind || t.Kind == secondKind || !upload && t.Kind == DownloadBaseObservation)
            && (t.ObservedAtUtc < observedAt || t.ObservedAtUtc == observedAt && t.StartedAtUtc > 0));
        return SqliteWriteRetry.RunAsync(db, Operation, async token =>
            await query.AnyAsync(token) ? await query.ExecuteUpdateAsync(update => update
                .SetProperty(t => t.ObservedAtUtc, observedAt).SetProperty(t => t.StartedAtUtc, 0)
                .SetProperty(t => t.ExpiresAtUtc, 0).SetProperty(t => t.Evidence, ""), token) : 0,
            ct, logger, issues, client: clientId);
    }

    internal static async Task ForgetMissingAsync(TorrentarrDbContext db, string clientId, string? category,
        IReadOnlyList<TorrentInfo> inventory, long observedAt, CancellationToken ct,
        ILogger? logger = null, IOperationalIssueReporter? issues = null)
    {
        if (!db.Database.IsSqlite()) return;
        if (inventory.Any(item => string.IsNullOrWhiteSpace(item.Hash)))
            throw new IOException("Torrent inventory contains an unidentifiable entry; timer reconciliation is withheld.");
        logger ??= NullLogger.Instance;
        var client = clientId.ToUpperInvariant();
        var query = db.TorrentTimers.Where(t => t.Client == client && t.ObservedAtUtc <= observedAt
            && (t.Kind == Download || t.Kind == MetadataObservation || t.Kind == DownloadObservation
                || t.Kind == DownloadBaseObservation || t.Kind == Upload || t.Kind == LegacyUpload));
        var active = inventory.GroupBy(t => (t.Hash.ToUpperInvariant(), t.AddedOn))
            .ToDictionary(g => g.Key, g => g.First());
        var returnedHashes = inventory.Select(t => t.Hash.ToUpperInvariant()).Distinct().ToArray();
        if (category != null) query = query.Where(t => returnedHashes.Contains(t.Hash));
        var inventoryByHash = inventory.ToLookup(t => t.Hash.ToUpperInvariant());
        bool IsAbsent(TorrentTimer row) => !inventoryByHash[row.Hash].Any() ? category == null
            : inventoryByHash[row.Hash].All(item => item.AddedOn > 0 && item.AddedOn != row.AddedOn);
        TorrentTimer[]? expired = null;
        void RecordObservedInterruptions()
        {
            foreach (var row in (expired ?? []).Where(t => t.StartedAtUtc > 0
                || active.ContainsKey((t.Hash, t.AddedOn)) && t.ObservedAtUtc < observedAt))
                PendingAdditionalStallReset.RecordTimer(db, clientId, row.Hash, row.AddedOn, row.Kind, observedAt, logger);
        }
        try
        {
            // Determine concrete interrupted rows even if a previous receipt cannot be flushed yet.
            var storageHolds = new Dictionary<(string Hash, long AddedOn), bool>();
            bool ScopeInterrupted(TorrentTimer row, TorrentInfo item)
            {
                if (item.HasObservedCategory && row.Category != CategoryPathHelper.NormalizeCategory(item.Category)) return true;
                var key = (row.Hash, row.AddedOn);
                if (!storageHolds.TryGetValue(key, out var held))
                    storageHolds[key] = held = FreeSpacePauseGuard.IsOwnedOrMarked(db, clientId, item);
                return held;
            }
            expired = (await query.AsNoTracking().ToListAsync(ct))
                .Where(t => !active.TryGetValue((t.Hash, t.AddedOn), out var item) ? IsAbsent(t) : t.Kind switch
                {
                    Upload => StalledUploadTracker.DefinitelyInterruptsUpload(item, item.State) || ScopeInterrupted(t, item),
                    LegacyUpload => StalledUploadTracker.DefinitelyInterruptsUpload(item, item.State, legacy: true) || ScopeInterrupted(t, item),
                    MetadataObservation => TorrentProcessor.HasKnownNonMetadataState(item)
                        || TorrentProcessor.DefinitelyInterruptsAdditionalStall(item) || ScopeInterrupted(t, item),
                    DownloadBaseObservation => DownloadStallTracker.IsMetadata(item)
                        || TorrentProcessor.DefinitelyInterruptsAdditionalStall(item) || item.ReportedDownloadSpeed > 0 || ScopeInterrupted(t, item),
                    DownloadObservation => DownloadStallTracker.IsMetadata(item)
                        || TorrentProcessor.DefinitelyInterruptsAdditionalStall(item) || ScopeInterrupted(t, item),
                    _ => false
                }).ToArray();
            if (!await PendingAdditionalStallReset.FlushAsync(db, clientId, ct, logger, issues))
            {
                RecordObservedInterruptions();
                return;
            }
            await SqliteWriteRetry.RunAsync(db, Operation, async token =>
            {
                foreach (var t in expired)
                {
                    var current = query.Where(r => r.Hash == t.Hash && r.AddedOn == t.AddedOn && r.Kind == t.Kind);
                    var present = active.ContainsKey((t.Hash, t.AddedOn));
                    await current.Where(r => r.StartedAtUtc > 0 || present && r.ObservedAtUtc < observedAt)
                        .ExecuteUpdateAsync(update => update.SetProperty(r => r.ObservedAtUtc, observedAt)
                            .SetProperty(r => r.StartedAtUtc, 0).SetProperty(r => r.ExpiresAtUtc, 0)
                            .SetProperty(r => r.Evidence, ""), token);
                    // Only full inventory absence can prune old invalidated identities.
                    if (!present && category == null && t.StartedAtUtc == 0 && observedAt - t.ObservedAtUtc > 2L * TorrentScanInterval.AllowedSeconds.Max())
                        await current.Where(r => r.StartedAtUtc == 0 && r.ObservedAtUtc == t.ObservedAtUtc).ExecuteDeleteAsync(token);
                }
                return expired.Length;
            }, ct, logger, issues, client: clientId, completedWrite: count => count > 0);
        }
        catch (SqliteWriteBusyException) when (expired != null)
        {
            // Only rows confirmed interrupted by the authoritative response need a durable fence.
            RecordObservedInterruptions();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            RecordObservedInterruptions();
            throw;
        }
    }

    private static T WithShortTimeout<T>(TorrentarrDbContext db, Func<T> operation)
    {
        var previous = db.Database.GetCommandTimeout();
        try
        {
            db.Database.SetCommandTimeout(1);
            return operation();
        }
        finally { db.Database.SetCommandTimeout(previous); }
    }
}

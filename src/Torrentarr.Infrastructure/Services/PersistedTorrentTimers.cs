using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Data.Sqlite;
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

    private sealed record InFlight(string Database, string Client, string Hash, long AddedOn, string Kind, string Category, long ObservedAt);
    private static readonly ConcurrentDictionary<Guid, InFlight> ObservationsInFlight = new();

    private static InFlight[] InFlightFor(TorrentarrDbContext db, string client, long observedAt)
    {
        var database = PendingAdditionalStallReset.DatabaseIdentity(db);
        return ObservationsInFlight.Values.Where(item => item.Database == database && item.Client == client
            && item.ObservedAt <= observedAt).ToArray();
    }

    private static string Fingerprint(object? value)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // Preserve the original fingerprint for existing databases, but retain per-field fingerprints
    // to distinguish missing evidence from positive changes on subsequent partial responses.
    internal static string Evidence(TorrentClientInstanceConfig? cfg, TorrentInfo torrent, params (object? Value, bool Known)[] values)
    {
        var original = Fingerprint(new
        {
            Host = cfg?.Host,
            Port = cfg?.Port,
            Type = cfg?.Type,
            torrent.SavePath,
            torrent.ContentPath,
            Values = values.Select(v => v.Value).ToArray()
        });
        var parts = new[] { "v1", original, Fingerprint(new { Host = cfg?.Host, Port = cfg?.Port, Type = cfg?.Type }),
            string.IsNullOrEmpty(torrent.SavePath) ? "-" : Fingerprint(torrent.SavePath),
            string.IsNullOrEmpty(torrent.ContentPath) ? "-" : Fingerprint(torrent.ContentPath) };
        return string.Join('|', parts.Concat(values.Select(v => v.Known ? Fingerprint(v.Value) : "-")));
    }

    private static (bool Compatible, bool Unknown) CompareEvidence(string oldEvidence, string newEvidence)
    {
        if (oldEvidence == newEvidence) return (true, false);
        var next = newEvidence.Split('|');
        if (next.Length < 5 || next[0] != "v1") return (false, false);
        if (oldEvidence == next[1]) return (true, false); // exact evidence from the previous release
        var previous = oldEvidence.Split('|');
        if (previous.Length != next.Length || previous[0] != "v1")
            return (false, next.Skip(2).Contains("-"));
        var comparable = previous.Skip(2).Zip(next.Skip(2)).ToArray();
        if (comparable.Any(pair => pair.First != "-" && pair.Second != "-" && pair.First != pair.Second))
            return (false, false);
        return (true, comparable.Any(pair => pair.First != "-" && pair.Second == "-"));
    }

    internal static bool HasPositiveEvidenceChange(string oldEvidence, string newEvidence)
        => CompareEvidence(oldEvidence, newEvidence) is (false, false);

    internal const string DownloadFence = "download-fence";
    internal const string UploadFence = "upload-fence";
    private static bool IsUploadKind(string kind) => kind is Upload or LegacyUpload or UploadFence;
    private static string ScopeFenceKey(string client, bool upload)
        => MaintenancePersistence.Key(client, "$TIMER-SCOPE", upload ? UploadFence : DownloadFence);

    private static void AdvanceScopeFence(TorrentarrDbContext db, string client, bool upload, long observedAt)
    {
        if (observedAt <= 0) return;
        var key = ScopeFenceKey(client, upload);
        var saved = MaintenancePersistence.ReadRaw(db, key);
        if (long.TryParse(saved, out var previous) && previous >= observedAt) return;
        // One watermark per client and timer family, not a row for every healthy torrent.
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, CAST({observedAt} AS TEXT))
            ON CONFLICT (Key) DO UPDATE SET Data=excluded.Data WHERE CAST(Data AS INTEGER) < {observedAt}
            """);
        if (previous / 3600 == observedAt / 3600) return;
        // A no-longer-observed client cannot have a fresh in-flight sample beyond the maximum scan age.
        // Expire only these bookkeeping rows; actual torrent intervals are independent.
        var suffix = $"|$TIMER-SCOPE|{(upload ? UploadFence : DownloadFence)}";
        var cutoff = observedAt - 2L * TorrentScanInterval.AllowedSeconds.Max();
        db.Database.ExecuteSqlInterpolated($"""
            DELETE FROM torrentarr_maintenance_state
            WHERE substr(Key, -length({suffix})) = {suffix} AND CAST(Data AS INTEGER) < {cutoff}
            """);
    }

    internal static Task ApplyPendingScopeFenceAsync(TorrentarrDbContext db, string client, bool upload, long observedAt,
        CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues)
        => SqliteWriteRetry.RunAsync(db, Operation, _ =>
        {
            AdvanceScopeFence(db, client, upload, observedAt);
            return Task.FromResult(true);
        }, ct, logger, issues, client: client);

    private static bool TryAdvanceScopeFence(TorrentarrDbContext db, string client, bool upload, long observedAt, ILogger logger)
    {
        try
        {
            WithShortTimeout(db, () => { AdvanceScopeFence(db, client, upload, observedAt); return true; });
            return true;
        }
        catch (Exception ex) when (SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 })
        {
            PendingAdditionalStallReset.RecordTimer(db, client, "SCOPE", 1, upload ? UploadFence : DownloadFence, observedAt, logger);
            return false;
        }
    }

    internal static bool IsFresh(TorrentInfo torrent, long now, int scanInterval)
        => torrent.ObservedAtUnixSeconds > 0 && torrent.ObservedAtUnixSeconds <= now
            && now - torrent.ObservedAtUnixSeconds <= 2L * scanInterval;

    internal static TorrentTimer? Observe(TorrentarrDbContext db, TorrentInfo torrent, string kind, string evidence,
        long observedAt, long start, long duration, long resetBefore = 0)
    {
        if (torrent.AddedOn <= 0 || torrent.AddedOn > observedAt || start <= 0 || start > observedAt
            || duration < 0 || !torrent.HasObservedCategory || string.IsNullOrEmpty(torrent.Hash) || string.IsNullOrEmpty(torrent.ClientInstanceId))
            return null;
        var client = torrent.ClientInstanceId.ToUpperInvariant();
        var hash = torrent.Hash.ToUpperInvariant();
        // Native category paths are exact identity; configured path normalization loses significant whitespace.
        var category = torrent.Category;
        var observationId = Guid.NewGuid();
        ObservationsInFlight[observationId] = new(PendingAdditionalStallReset.DatabaseIdentity(db), client, hash,
            torrent.AddedOn, kind, category, observedAt);
        try
        {
            if ((kind is Download or MetadataObservation or DownloadObservation or DownloadBaseObservation) && PendingAdditionalStallReset.IsPending(db, torrent.ClientInstanceId)
                || (kind is Upload or LegacyUpload) && PendingAdditionalStallReset.IsPending(db, torrent.ClientInstanceId, upload: true))
                return null;
            var expires = start + duration;
            var scopeKey = ScopeFenceKey(client, IsUploadKind(kind));
            // Timestamps have second precision: permit a first observation from the same authoritative scan.
            // Exact existing timer interruptions at that second still win over delayed writes.
            // A single short write preserves the original start across restarts and recalculates expiry
            // only from the current duration. An older scanner cannot overwrite newer observations.
            var row = WithShortTimeout(db, () =>
            {
                var query = db.TorrentTimers.AsNoTracking().Where(t => t.Client == client && t.Hash == hash
                    && t.AddedOn == torrent.AddedOn && t.Kind == kind);
                var existing = query.SingleOrDefault();
                var comparison = existing == null ? (Compatible: false, Unknown: false) : CompareEvidence(existing.Evidence, evidence);
                // Do not replace an existing clock when a formerly-known field is omitted.
                if (existing is { StartedAtUtc: > 0 } && existing.Category == category && comparison.Unknown) return null;
                var priorEvidence = existing?.Evidence ?? "";
                if (existing != null && (existing.ObservedAtUtc > observedAt
                    || existing.ObservedAtUtc == observedAt && (existing.StartedAtUtc == 0
                        || existing.Category == category && existing.Evidence == evidence
                        && existing.StartedAtUtc >= resetBefore && existing.StartedAtUtc <= observedAt
                        && existing.ExpiresAtUtc == existing.StartedAtUtc + duration))) return existing;
                db.Database.ExecuteSqlInterpolated($"""
                INSERT INTO torrentarr_timers (Client, Hash, AddedOn, Kind, Category, Evidence, ObservedAtUtc, StartedAtUtc, ExpiresAtUtc)
                SELECT {client}, {hash}, {torrent.AddedOn}, {kind}, {category}, {evidence}, {observedAt}, {start}, {expires}
                WHERE NOT EXISTS (SELECT 1 FROM torrentarr_maintenance_state WHERE Key = {scopeKey} AND CAST(Data AS INTEGER) > {observedAt})
                    OR EXISTS (SELECT 1 FROM torrentarr_timers WHERE Client={client} AND Hash={hash} AND AddedOn={torrent.AddedOn} AND Kind={kind})
                ON CONFLICT (Client, Hash, AddedOn, Kind) DO UPDATE SET
                    StartedAtUtc = CASE WHEN StartedAtUtc = 0 THEN excluded.ObservedAtUtc
                        WHEN Category = excluded.Category AND (Evidence = excluded.Evidence OR (Evidence = {priorEvidence} AND {comparison.Compatible}))
                        AND StartedAtUtc >= {resetBefore} AND StartedAtUtc <= excluded.ObservedAtUtc
                        THEN StartedAtUtc ELSE excluded.StartedAtUtc END,
                    ExpiresAtUtc = CASE WHEN StartedAtUtc = 0 THEN excluded.ObservedAtUtc + {duration}
                        WHEN Category = excluded.Category AND (Evidence = excluded.Evidence OR (Evidence = {priorEvidence} AND {comparison.Compatible}))
                        AND StartedAtUtc >= {resetBefore} AND StartedAtUtc <= excluded.ObservedAtUtc
                        THEN StartedAtUtc + {duration} ELSE excluded.ExpiresAtUtc END,
                    Category = excluded.Category, Evidence = excluded.Evidence, ObservedAtUtc = excluded.ObservedAtUtc
                WHERE (excluded.ObservedAtUtc > ObservedAtUtc
                    OR (excluded.ObservedAtUtc = ObservedAtUtc AND StartedAtUtc > 0))
                    AND (Evidence = {priorEvidence} OR Evidence = excluded.Evidence OR StartedAtUtc = 0)
                """);
                return query.SingleOrDefault();
            });
            return row != null && row.StartedAtUtc > 0 && row.ObservedAtUtc == observedAt && row.Evidence == evidence && row.Category == category
                ? row : null;
        }
        finally { ObservationsInFlight.TryRemove(observationId, out _); }
    }

    internal static void Forget(TorrentarrDbContext db, TorrentInfo torrent, long observedAt, params string[] kinds)
    {
        if (!db.Database.IsSqlite()) return;
        var client = torrent.ClientInstanceId.ToUpperInvariant();
        var hash = torrent.Hash.ToUpperInvariant();
        var query = db.TorrentTimers.Where(t => t.Client == client && t.Hash == hash && t.AddedOn == torrent.AddedOn
            && (t.ObservedAtUtc < observedAt || t.ObservedAtUtc == observedAt && t.StartedAtUtc > 0));
        if (kinds.Length != 0) query = query.Where(t => kinds.Contains(t.Kind));
        // An absent row needs an exact receipt only if a first observation could currently be committing.
        // Do not generate a receipt for every unrelated healthy torrent if the database is busy.
        var inFlight = InFlightFor(db, client, observedAt);
        foreach (var upload in kinds.Select(IsUploadKind).Distinct())
            if (!TryAdvanceScopeFence(db, client, upload, observedAt, NullLogger.Instance))
                foreach (var kind in inFlight.Concat(InFlightFor(db, client, observedAt))
                    .Where(item => item.Hash == hash && item.AddedOn == torrent.AddedOn && kinds.Contains(item.Kind)
                        && IsUploadKind(item.Kind) == upload).Select(item => item.Kind).Distinct())
                    PendingAdditionalStallReset.RecordTimer(db, client, hash, torrent.AddedOn, kind, observedAt, NullLogger.Instance);
        // Preserve the interruption timestamp even when a prior first observation is still in flight.
        try
        {
            WithShortTimeout(db, () => query.Any() ? ResetExactTimerRows(db, client, hash, torrent.AddedOn, observedAt, kinds) : 0);
        }
        catch (Exception ex) when (observedAt > 0 && torrent.AddedOn > 0
            && SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 })
        {
            foreach (var kind in kinds)
                PendingAdditionalStallReset.RecordTimer(db, torrent.ClientInstanceId, torrent.Hash, torrent.AddedOn, kind, observedAt, NullLogger.Instance);
            throw;
        }
    }

    // This bounded interruption write can legitimately hit SQLite's single-writer
    // lock. Keep the exact SQL and current transaction, but let the existing retry
    // and durable receipt boundary classify the result rather than emitting EF
    // command/query errors for each recoverable native BUSY attempt.
    private static int ResetExactTimerRows(TorrentarrDbContext db, string client, string hash, long addedOn, long observedAt, string[] kinds)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened) db.Database.OpenConnection();
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandTimeout = db.Database.GetCommandTimeout() ?? connection.DefaultTimeout;
            command.CommandText = """
                UPDATE torrentarr_timers SET ObservedAtUtc=$observed, StartedAtUtc=0, ExpiresAtUtc=0, Evidence=''
                WHERE Client=$client AND Hash=$hash AND AddedOn=$added
                  AND (ObservedAtUtc < $observed OR (ObservedAtUtc = $observed AND StartedAtUtc > 0))
                  AND ($all=1 OR Kind IN (SELECT value FROM json_each($kinds)))
                """;
            command.Parameters.AddWithValue("$client", client);
            command.Parameters.AddWithValue("$hash", hash);
            command.Parameters.AddWithValue("$added", addedOn);
            command.Parameters.AddWithValue("$observed", observedAt);
            command.Parameters.AddWithValue("$all", kinds.Length == 0 ? 1 : 0);
            command.Parameters.AddWithValue("$kinds", JsonSerializer.Serialize(kinds));
            return command.ExecuteNonQuery();
        }
        finally { if (opened) db.Database.CloseConnection(); }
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
        // An identity newly added in the same second as the read might not have existed when it began.
        bool IsAbsent(TorrentTimer row) => row.AddedOn < observedAt && (!inventoryByHash[row.Hash].Any() ? category == null
            : inventoryByHash[row.Hash].All(item => item.AddedOn > 0 && item.AddedOn != row.AddedOn));
        TorrentTimer[]? expired = null;
        void RecordObservedInterruptions()
        {
            foreach (var row in (expired ?? []).Where(t => t.StartedAtUtc > 0
                || active.ContainsKey((t.Hash, t.AddedOn)) && t.ObservedAtUtc < observedAt))
                PendingAdditionalStallReset.RecordTimer(db, clientId, row.Hash, row.AddedOn, row.Kind, observedAt, logger);
        }
        try
        {
            // Fence delayed first observations before selecting the existing rows to reconcile.
            var inFlight = InFlightFor(db, client, observedAt);
            var downloadFence = TryAdvanceScopeFence(db, clientId, upload: false, observedAt, logger);
            var uploadFence = TryAdvanceScopeFence(db, clientId, upload: true, observedAt, logger);
            // Determine concrete interrupted rows even if a previous receipt cannot be flushed yet.
            var storageHolds = new Dictionary<(string Hash, long AddedOn), bool>();
            bool ScopeInterrupted(TorrentTimer row, TorrentInfo item)
            {
                if (item.HasObservedCategory && row.Category != item.Category) return true;
                var key = (row.Hash, row.AddedOn);
                if (!storageHolds.TryGetValue(key, out var held))
                    storageHolds[key] = held = FreeSpacePauseGuard.IsOwnedOrMarked(db, clientId, item);
                return held;
            }
            bool Interrupted(TorrentTimer t) => !active.TryGetValue((t.Hash, t.AddedOn), out var item) ? IsAbsent(t) : t.Kind switch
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
            };
            expired = (await query.AsNoTracking().ToListAsync(ct)).Where(Interrupted).ToArray();
            if (!downloadFence || !uploadFence)
            {
                // A failed writer may have an older first insert not visible in the selected rows.
                // Persist a precise receipt only for such active observations that this inventory actually interrupts.
                foreach (var pending in inFlight.Concat(InFlightFor(db, client, observedAt)).Distinct())
                {
                    if (category != null && !inventoryByHash.Contains(pending.Hash)) continue;
                    var row = new TorrentTimer
                    {
                        Client = pending.Client,
                        Hash = pending.Hash,
                        AddedOn = pending.AddedOn,
                        Kind = pending.Kind,
                        Category = pending.Category
                    };
                    if (Interrupted(row)) PendingAdditionalStallReset.RecordTimer(db, clientId, row.Hash, row.AddedOn, row.Kind, observedAt, logger);
                }
            }
            if (!downloadFence || !uploadFence || !await PendingAdditionalStallReset.FlushAsync(db, clientId, ct, logger, issues))
            {
                RecordObservedInterruptions();
                return;
            }
            // Every interrupted identity must be checked against the *current* row, even an invalidated
            // snapshot: a delayed observation can revive that row before this write. Batch the same
            // guarded updates to avoid taking SQLite's single writer lock once per timer.
            var interruptedJson = JsonSerializer.Serialize(expired.Select(t => new
            {
                t.Hash,
                t.AddedOn,
                t.Kind,
                Present = active.ContainsKey((t.Hash, t.AddedOn))
            }));
            var obsolete = category == null ? expired.Where(t => t.StartedAtUtc == 0
                && !active.ContainsKey((t.Hash, t.AddedOn)) && observedAt - t.ObservedAtUtc > 2L * TorrentScanInterval.AllowedSeconds.Max())
                .Select(t => new { t.Hash, t.AddedOn, t.Kind, t.ObservedAtUtc }).ToArray() : null;
            var obsoleteJson = obsolete is { Length: > 0 } ? JsonSerializer.Serialize(obsolete) : null;
            await SqliteWriteRetry.RunAsync(db, Operation, async token =>
            {
                if (expired.Length > 0)
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        WITH interrupted AS (
                            SELECT json_extract(value, '$.Hash') AS Hash, json_extract(value, '$.AddedOn') AS AddedOn,
                                json_extract(value, '$.Kind') AS Kind, json_extract(value, '$.Present') AS Present
                            FROM json_each({interruptedJson})
                        )
                        UPDATE torrentarr_timers
                        SET ObservedAtUtc = {observedAt}, StartedAtUtc = 0, ExpiresAtUtc = 0, Evidence = ''
                        WHERE Client = {client} AND ObservedAtUtc <= {observedAt}
                            AND ((StartedAtUtc > 0 AND (Hash, AddedOn, Kind) IN (SELECT Hash, AddedOn, Kind FROM interrupted))
                                OR (ObservedAtUtc < {observedAt} AND (Hash, AddedOn, Kind) IN
                                    (SELECT Hash, AddedOn, Kind FROM interrupted WHERE Present = 1)))
                        """, token);
                // Only full inventory absence can prune old invalidated identities. The original observation
                // timestamp still has to match after the update, so a revived row cannot be pruned.
                if (obsoleteJson != null)
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        DELETE FROM torrentarr_timers WHERE Client = {client} AND ObservedAtUtc <= {observedAt} AND StartedAtUtc = 0
                            AND (Hash, AddedOn, Kind, ObservedAtUtc) IN (
                                SELECT json_extract(value, '$.Hash'), json_extract(value, '$.AddedOn'),
                                    json_extract(value, '$.Kind'), json_extract(value, '$.ObservedAtUtc')
                                FROM json_each({obsoleteJson})
                            )
                        """, token);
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

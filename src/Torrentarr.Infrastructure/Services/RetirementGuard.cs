using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal static class RetirementGuard
{
    internal const string Interruption = "retirement-interruption";
    internal const string ScopeFence = "retirement-fence";
    internal const string ScopeReset = "retirement-reset";
    private static string ScopeKey(string client) => MaintenancePersistence.Key(client, "$RETIREMENT-SCOPE", ScopeFence);

    private static void Record(TorrentarrDbContext db, string client, string hash, string kind, long seen)
        => PendingAdditionalStallReset.RecordTimer(db, client, hash, 1, kind, seen, NullLogger.Instance);

    internal static async Task ApplyPendingAsync(TorrentarrDbContext db, string client, string hash, string kind, long seen, CancellationToken ct, bool pending = true)
    {
        var id = client.ToUpperInvariant();
        if (kind == Interruption)
        {
            // Negative evidence is scoped to the hash, even when the addition timestamp is missing.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO torrentarr_retirement_upload (Client, Hash, Identity, Category, AddedOn, UploadFingerprint, Seen, Since)
                VALUES ({id}, {hash}, '', '', 0, '', {seen}, {seen})
                ON CONFLICT (Client, Hash) DO UPDATE SET UploadFingerprint='', Seen=max(Seen, excluded.Seen), Since=max(Seen, excluded.Seen)
                WHERE Seen <= excluded.Seen OR ({pending} AND UploadFingerprint != '' AND Since <= excluded.Seen)
                """, ct);
            return;
        }
        var key = ScopeKey(client);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, CAST({seen} AS TEXT))
            ON CONFLICT (Key) DO UPDATE SET Data=excluded.Data WHERE CAST(Data AS INTEGER) < {seen}
            """, ct);
        if (kind == ScopeReset)
            await db.RetirementUploads.Where(o => o.Client == id && (o.Seen <= seen || o.UploadFingerprint != "" && o.Since <= seen)).ExecuteUpdateAsync(update => update
                .SetProperty(o => o.UploadFingerprint, "").SetProperty(o => o.Since, o => Math.Max(o.Seen, seen)).SetProperty(o => o.Seen, o => Math.Max(o.Seen, seen)), ct);
    }

    private static async Task<bool> PersistInterruptionAsync(TorrentarrDbContext db, string client, string hash, string kind, long seen, CancellationToken ct)
    {
        var oldTimeout = db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("retirement interruption");
            db.Database.SetCommandTimeout(1);
            // An equal or newer scope watermark already fences delayed first observations.
            if (kind == ScopeFence && long.TryParse(MaintenancePersistence.ReadRaw(db, ScopeKey(client)), out var watermark)
                && watermark >= seen) return true;
            await ApplyPendingAsync(db, client, hash, kind, seen, ct, pending: false);
            return true;
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or OperationCanceledException)
        {
            Record(db, client, hash, kind, seen);
            return false;
        }
        finally { db.Database.SetCommandTimeout(oldTimeout); }
    }

    private static async Task<bool> PersistInventoryInterruptionsAsync(TorrentarrDbContext db, string client,
        IReadOnlyCollection<string> hashes, long seen, CancellationToken ct)
    {
        if (hashes.Count == 0) return true;
        var oldTimeout = db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("retirement inventory interruption");
            db.Database.SetCommandTimeout(1);
            var id = client.ToUpperInvariant();
            var batch = JsonSerializer.Serialize(hashes);
            // Same non-pending interruption upsert as ApplyPendingAsync, with
            // one SQLite writer admission for the entire authoritative inventory.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO torrentarr_retirement_upload (Client, Hash, Identity, Category, AddedOn, UploadFingerprint, Seen, Since)
                SELECT {id}, value, '', '', 0, '', {seen}, {seen} FROM json_each({batch}) WHERE true
                ON CONFLICT (Client, Hash) DO UPDATE SET UploadFingerprint='', Seen=max(Seen, excluded.Seen), Since=max(Seen, excluded.Seen)
                WHERE Seen <= excluded.Seen
                """, ct);
            return true;
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or OperationCanceledException)
        {
            // A failed or ambiguously acknowledged statement must retain every
            // interrupted hash. Exact recovery fences are safe even if it committed.
            foreach (var hash in hashes) Record(db, client, hash, Interruption, seen);
            return false;
        }
        finally { db.Database.SetCommandTimeout(oldTimeout); }
    }

    private static bool PositiveActivity(TorrentInfo t) => t.UploadSpeed > 0 || t.AmountLeft > 0 || t.Progress is > 0 and < 1;
    private static bool IdleEvidence(TorrentInfo t) => t.HasObservedCategory && t.Progress == 1 && t.ObservedAmountLeft == 0
        && t.ReportedUploadSpeed == 0 && t.ObservedUploaded is >= 0;

    internal static (int Seeders, int Inactivity) Thresholds(TorrentarrConfig config, TorrentInfo torrent)
    {
        var client = config.GetTorrentClient(torrent.ClientInstanceId);
        if (client == null) return default;
        var policy = SeedingService.ApplyCategoryOverride(client.CategorySeeding, torrent.Category, client.MatchSubcategories);
        return (policy.MinimumReportedSeeders, policy.MinimumUploadInactivitySeconds);
    }

    internal static TorrentRemovalIntent Intent(TorrentarrConfig config, TorrentInfo torrent) =>
        Thresholds(config, torrent) == default ? TorrentRemovalIntent.SeedingLimit : TorrentRemovalIntent.OrdinaryRetirement;

    internal static async Task<List<RemovalBlocker>> EvaluateAsync(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo torrent,
        long now, CancellationToken ct)
    {
        var (seeders, inactivity) = Thresholds(config, torrent);
        if (seeders <= 0 && inactivity <= 0) return [];
        var blockers = new List<RemovalBlocker>();
        var client = config.GetTorrentClient(torrent.ClientInstanceId)!;
        var maxAge = 2 * client.TorrentScanIntervalSeconds;
        var age = now - torrent.ObservedAtUnixSeconds;
        var fresh = torrent.ObservedAtUnixSeconds > 0 && age >= 0 && age <= maxAge;
        var ageText = torrent.ObservedAtUnixSeconds > 0 ? $"{age}s" : "unavailable";

        if (seeders > 0 && (!fresh || torrent.ObservedSeeders is not >= 0 || torrent.ObservedSeeders < seeders))
            blockers.Add(new("retirement.seeders",
                $"Reported seeders={(torrent.ObservedSeeders is >= 0 ? torrent.ObservedSeeders.ToString() : "unavailable")}; minimum={seeders}; observation age={ageText} (limit {maxAge}s).",
                "Wait for a fresh swarm count meeting the required minimum."));
        if (inactivity > 0)
        {
            long? idle = null;
            if (fresh && db.Database.IsSqlite() && !string.IsNullOrWhiteSpace(torrent.Hash))
            {
                try
                {
                    var seen = torrent.ObservedAtUnixSeconds;
                    if (torrent.AddedOn <= 0 || torrent.AddedOn > seen || !IdleEvidence(torrent))
                    {
                        await PersistInterruptionAsync(db, torrent.ClientInstanceId, torrent.Hash.ToUpperInvariant(), Interruption, seen, ct);
                        ct.ThrowIfCancellationRequested();
                    }
                    else if (await PendingAdditionalStallReset.FlushRetirementAsync(db, torrent.ClientInstanceId, ct, NullLogger.Instance))
                    {
                        if (config.IsOperationCurrent())
                        {
                            // Publication may coexist with a processing cycle; do not allow an older
                            // enabled snapshot to first publish idle evidence after a policy disable.
                            using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                            if (config.IsOperationCurrent())
                            {
                                var timeout = db.Database.GetCommandTimeout();
                                try
                                {
                                    using var recovery = SqliteFailureLogging.EnterRecovery("retirement upload observation");
                                    db.Database.SetCommandTimeout(1);
                                    idle = await ObserveAsync(db, client, torrent, torrent.ClientInstanceId, seen, maxAge, ct);
                                }
                                finally { db.Database.SetCommandTimeout(timeout); }
                            }
                        }
                    }
                    else Record(db, torrent.ClientInstanceId, torrent.Hash.ToUpperInvariant(), Interruption, seen);
                }
                catch (ConfigurationBusyException) { /* Stale and unverified snapshots cannot publish positive evidence. */ }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Record(db, torrent.ClientInstanceId, torrent.Hash.ToUpperInvariant(), Interruption, torrent.ObservedAtUnixSeconds);
                    throw;
                }
                catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or UnauthorizedAccessException)
                {
                    // A failed observation could have detected a changed upload counter.
                    Record(db, torrent.ClientInstanceId, torrent.Hash.ToUpperInvariant(), Interruption, torrent.ObservedAtUnixSeconds);
                }
            }
            if (idle == null || idle < inactivity)
                blockers.Add(new("retirement.upload-inactivity",
                    $"Verified upload inactivity={(idle.HasValue ? $"{idle}s" : "unavailable")}; minimum={inactivity}s; observation age={ageText} (limit {maxAge}s).",
                    "Wait for continuous fresh upload-counter evidence."));
        }
        return blockers;
    }

    internal static string UploadEvidence(long uploaded) => uploaded < 0 ? "" : Convert.ToHexString(
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(uploaded.ToString(System.Globalization.CultureInfo.InvariantCulture))));

    private static async Task<long?> ObserveAsync(TorrentarrDbContext db, TorrentClientInstanceConfig client,
        TorrentInfo torrent, string clientId, long seen, int maxGap, CancellationToken ct)
    {
        var id = clientId.ToUpperInvariant();
        var hash = torrent.Hash.ToUpperInvariant();
        if (hash.Length == 0) return null;
        var identity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { client.Host, client.Port, client.Type, torrent.CompletionOn, torrent.ContentPath, torrent.Size })));
        var category = torrent.Category;
        // This optional guard requires continuous *fresh* evidence, unlike persisted idle timers.
        // An explicitly incomplete sample restarts retirement proof and cannot authorize removal.
        var uploaded = UploadEvidence(torrent.ObservedUploaded!.Value);
        // Equal-second first evidence cannot distinguish an inventory absence from a healthy scan.
        // Insert a negative watermark; a newer sample can begin the interval.
        var scopeKey = ScopeKey(clientId);
        var addedOn = torrent.AddedOn;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO torrentarr_retirement_upload (Client, Hash, Identity, Category, AddedOn, UploadFingerprint, Seen, Since)
            SELECT {id}, {hash}, {identity}, {category}, {addedOn},
                CASE WHEN EXISTS (SELECT 1 FROM torrentarr_maintenance_state WHERE Key={scopeKey} AND CAST(Data AS INTEGER) = {seen})
                    AND NOT EXISTS (SELECT 1 FROM torrentarr_retirement_upload WHERE Client={id} AND Hash={hash})
                    THEN '' ELSE {uploaded} END, {seen}, {seen}
            WHERE NOT EXISTS (SELECT 1 FROM torrentarr_maintenance_state WHERE Key={scopeKey} AND CAST(Data AS INTEGER) > {seen})
                OR EXISTS (SELECT 1 FROM torrentarr_retirement_upload WHERE Client={id} AND Hash={hash})
            ON CONFLICT (Client, Hash) DO UPDATE SET
                Since = CASE WHEN Identity = excluded.Identity AND Category = excluded.Category
                    AND AddedOn = excluded.AddedOn AND UploadFingerprint != '' AND UploadFingerprint = excluded.UploadFingerprint
                    AND excluded.Seen - Seen <= {maxGap} THEN Since ELSE excluded.Seen END,
                Identity = excluded.Identity, Category = excluded.Category, AddedOn = excluded.AddedOn, UploadFingerprint = excluded.UploadFingerprint, Seen = excluded.Seen
            WHERE excluded.Seen > Seen OR (excluded.Seen = Seen AND (UploadFingerprint != '' OR excluded.UploadFingerprint = ''))
            """, ct);
        var row = await db.RetirementUploads.AsNoTracking().SingleOrDefaultAsync(o => o.Client == id && o.Hash == hash, ct);
        return !PendingAdditionalStallReset.IsPending(db, clientId, retirement: true) && row != null && row.Seen == seen && row.Identity == identity && row.Category == category
            && row.AddedOn == addedOn && row.UploadFingerprint == uploaded && uploaded.Length != 0 ? seen - row.Since : null;
    }

    internal static async Task ForgetAsync(TorrentarrDbContext db, TorrentarrConfig config, string clientId,
        string? category, IReadOnlyList<TorrentInfo> inventory, long observedAt, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        var client = config.GetTorrentClient(clientId);
        if (client == null) return;
        var id = clientId.ToUpperInvariant();
        if (observedAt <= 0 || inventory.Any(t => t == null || string.IsNullOrWhiteSpace(t.Hash))) return;
        var present = inventory.ToLookup(t => t.Hash.ToUpperInvariant());
        var positive = inventory.Where(PositiveActivity).ToArray();
        var policy = client.CategorySeeding;
        var configured = policy.MinimumUploadInactivitySeconds > 0 || policy.Categories.Any(c => c.MinimumUploadInactivitySeconds > 0);
        var writable = true;
        if (configured && category == null) writable = await PersistInterruptionAsync(db, clientId, "SCOPE", ScopeFence, observedAt, ct);
        List<RetirementUploadObservation> rows;
        try
        {
            rows = await db.RetirementUploads.AsNoTracking().Where(o => o.Client == id && o.Seen <= observedAt).ToListAsync(ct);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or OperationCanceledException)
        {
            // Without a readable row set, a complete inventory can only conservatively invalidate
            // this client's retirement continuity. Filtered inventories can affect returned hashes only.
            if (category == null) Record(db, clientId, "SCOPE", ScopeReset, observedAt);
            else foreach (var hash in present.Select(g => g.Key)) Record(db, clientId, hash, Interruption, observedAt);
            if (ct.IsCancellationRequested) throw;
            return;
        }
        // Do not write retirement observations for clients which have never used this optional guard.
        if (!configured && rows.Count == 0 && !PendingAdditionalStallReset.IsPending(db, clientId, retirement: true)) return;
        // Complete evidence fences delayed first observations without changing existing healthy intervals.
        if (!configured && category == null) writable = await PersistInterruptionAsync(db, clientId, "SCOPE", ScopeFence, observedAt, ct);
        var priorRows = rows.ToDictionary(r => r.Hash);
        var interrupted = positive.Where(t =>
                (!priorRows.TryGetValue(t.Hash.ToUpperInvariant(), out var row) || row.AddedOn < observedAt || row.AddedOn == t.AddedOn)
                && (priorRows.ContainsKey(t.Hash.ToUpperInvariant()) || configured && !t.HasObservedCategory
                    || SeedingService.ApplyCategoryOverride(policy, t.Category, client.MatchSubcategories).MinimumUploadInactivitySeconds > 0))
            .Select(t => t.Hash.ToUpperInvariant()).ToHashSet();
        // Record definite activity, even if inactivity was temporarily disabled or AddedOn is absent.
        foreach (var row in rows)
        {
            if (interrupted.Contains(row.Hash)) continue;
            var changed = present[row.Hash].Any(t => (row.AddedOn < observedAt || t.AddedOn == row.AddedOn)
                && (t.AddedOn > 0 && t.AddedOn != row.AddedOn || t.HasObservedCategory && t.Category != row.Category
                    || t.ObservedUploaded is >= 0 && row.UploadFingerprint.Length != 0 && UploadEvidence(t.Uploaded) != row.UploadFingerprint));
            if (!changed && (category != null || present.Contains(row.Hash) || row.AddedOn >= observedAt)) continue;
            // Retention already prunes old retirement rows; leave negative watermarks durable.
            if (!changed && row.UploadFingerprint.Length == 0) continue;
            interrupted.Add(row.Hash);
        }
        if (writable) writable = await PersistInventoryInterruptionsAsync(db, clientId, interrupted, observedAt, ct);
        else foreach (var hash in interrupted) Record(db, clientId, hash, Interruption, observedAt);
        ct.ThrowIfCancellationRequested();
        // Apply earlier receipts even when the guard is disabled; a later enable must not inherit stale proof.
        try { if (writable) await PendingAdditionalStallReset.FlushRetirementAsync(db, clientId, ct, NullLogger.Instance); }
        catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or UnauthorizedAccessException) { }
    }
}

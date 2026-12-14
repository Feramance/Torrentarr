using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Durable dispatch evidence for incompatible torrent state changes. Reads and unrelated
/// mutations do not participate. No database transaction spans a remote request.
/// </summary>
internal static class TorrentStateCommands
{
    internal const string Pause = "storage-pause";
    internal const string Resume = "storage-resume";
    internal const string Remove = "stall-removal";
    internal const string Delete = "torrent-removal";
    internal const string Park = "failed-category-move";

    internal sealed record Receipt(string ActionId, string Kind, long AddedOn, string Stage, string? TargetCategory,
        long RecordedAt, string Category, string SavePath, string ContentPath);
    internal sealed record Dispatch(string Key, Receipt Receipt, bool Persisted);

    private static string Key(TorrentInfo torrent) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "state-command");

    private static string? ReadRaw(TorrentarrDbContext db, string key) =>
        db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefault();

    private static Receipt Parse(string raw) =>
        JsonConvert.DeserializeObject<Receipt>(raw) ?? throw new InvalidDataException("Invalid torrent command evidence.");

    private static bool Pending(Receipt receipt) => receipt.Stage is "dispatching" or "uncertain" or "awaiting-observation";

    internal static Receipt? PendingCommand(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite()) return null;
        var raw = ReadRaw(db, Key(torrent));
        if (raw == null) return null;
        var receipt = Parse(raw);
        return receipt.AddedOn == torrent.AddedOn && Pending(receipt) ? receipt : null;
    }

    /// <summary>
    /// Atomically record a command only if an incompatible command has not already been
    /// dispatched and, for destructive stall actions, storage protection still permits it.
    /// </summary>
    internal static bool CanRetry(Receipt receipt, string kind, long observationStartedAt, int intervalSeconds) =>
        receipt.Kind == kind && (kind is Pause or Resume)
        && observationStartedAt > receipt.RecordedAt
        && DateTime.UtcNow.Ticks - receipt.RecordedAt >= TimeSpan.FromSeconds(Math.Max(30, intervalSeconds)).Ticks;

    internal static Dispatch? TryDispatch(TorrentarrDbContext db, TorrentInfo torrent, string kind, string? targetCategory = null,
        long observationStartedAt = 0, int retryIntervalSeconds = 30)
    {
        var key = Key(torrent);
        var receipt = new Receipt(Guid.NewGuid().ToString("N"), kind, torrent.AddedOn, "dispatching", targetCategory,
            DateTime.UtcNow.Ticks, torrent.Category, torrent.SavePath, torrent.ContentPath);
        if (!db.Database.IsSqlite()) return new(key, receipt, false);

        using var transaction = db.Database.BeginTransaction();
        var raw = ReadRaw(db, key);
        if (raw != null && Parse(raw) is { } previous && Pending(previous))
        {
            // A fresh incarnation cannot be authorized by a previous command receipt.
            // Retain ambiguous commands against the same incarnation for reconciliation.
            if (previous.AddedOn == torrent.AddedOn && !CanRetry(previous, kind, observationStartedAt, retryIntervalSeconds)) return null;
        }
        if ((kind is Remove or Park) && FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent))
            return null;
        var data = JsonConvert.SerializeObject(receipt);
        var changed = raw == null
            ? db.Database.ExecuteSqlInterpolated($"""
                INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data})
                ON CONFLICT(Key) DO NOTHING
                """)
            : db.Database.ExecuteSqlInterpolated($"""
                UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={raw}
                """);
        if (changed != 1) return null;
        transaction.Commit();
        return new(key, receipt, true);
    }

    internal static void RecordOutcome(TorrentarrDbContext db, Dispatch command, string stage)
    {
        if (!command.Persisted) return;
        var old = JsonConvert.SerializeObject(command.Receipt);
        var data = JsonConvert.SerializeObject(command.Receipt with { Stage = stage });
        db.Database.ExecuteSqlInterpolated($"""
            UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={command.Key} AND Data={old}
            """);
    }

    // Only observed target states settle an ambiguous pause/resume/move. An uncertain
    // deletion against an unchanged live torrent must not be blindly repeated.
    internal static void Reconcile(TorrentarrDbContext db, TorrentInfo torrent, long observationStartedAt, string? onlyKind = null)
    {
        if (!db.Database.IsSqlite()) return;
        var key = Key(torrent);
        var raw = ReadRaw(db, key);
        if (raw == null) return;
        var receipt = Parse(raw);
        if (!Pending(receipt) || observationStartedAt <= receipt.RecordedAt
            || onlyKind != null && receipt.Kind != onlyKind) return;
        var stage = receipt.AddedOn != torrent.AddedOn ? "superseded"
            : receipt.Kind == Pause && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(torrent.State)
                || receipt.Kind == Resume && TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(torrent.State)
                || receipt.Kind == Park && torrent.Category == receipt.TargetCategory
            ? "confirmed" : null;
        if (stage == null) return;
        SetObservedOutcome(db, key, raw, receipt, stage);
    }

    internal static void ReconcileAbsent(TorrentarrDbContext db, FreeSpaceInventory inventory)
    {
        if (!db.Database.IsSqlite()) return;
        var present = inventory.Torrents.Select(item => Key(item.Torrent)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var commands = db.MaintenanceState.AsNoTracking()
            .Where(row => row.Key.EndsWith("|state-command")).Select(row => new { row.Key, row.Data }).ToList();
        foreach (var row in commands)
        {
            if (present.Contains(row.Key)) continue;
            var separator = row.Key.IndexOf('|');
            if (separator <= 0 || !inventory.ObservedClients.TryGetValue(row.Key[..separator], out var observedAt)) continue;
            var receipt = Parse(row.Data);
            if (!Pending(receipt) || observedAt <= receipt.RecordedAt) continue;
            SetObservedOutcome(db, row.Key, row.Data, receipt, receipt.Kind is Remove or Delete ? "confirmed" : "superseded");
        }
    }

    private static void SetObservedOutcome(TorrentarrDbContext db, string key, string raw, Receipt receipt, string stage)
    {
        var data = JsonConvert.SerializeObject(receipt with { Stage = stage });
        db.Database.ExecuteSqlInterpolated($"""
            UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={raw}
            """);
    }
}

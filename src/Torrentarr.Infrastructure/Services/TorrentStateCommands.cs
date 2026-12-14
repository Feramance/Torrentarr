using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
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
    internal const string Park = "failed-category-move";
    internal const string Blocklist = "live-queue-blocklist";

    internal sealed record Receipt(string ActionId, string Kind, long AddedOn, string Stage, string? TargetCategory,
        long RecordedAt);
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
    internal static Dispatch? TryDispatch(TorrentarrDbContext db, TorrentInfo torrent, string kind, string? targetCategory = null)
    {
        var key = Key(torrent);
        var receipt = new Receipt(Guid.NewGuid().ToString("N"), kind, torrent.AddedOn, "dispatching", targetCategory,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (!db.Database.IsSqlite()) return new(key, receipt, false);

        using var transaction = db.Database.BeginTransaction();
        var raw = ReadRaw(db, key);
        if (raw != null && Parse(raw) is { } previous && Pending(previous))
        {
            // A fresh incarnation cannot be authorized by a previous command receipt.
            // Retain ambiguous commands against the same incarnation for reconciliation.
            if (previous.AddedOn == torrent.AddedOn) return null;
        }
        if (kind is Remove or Park or Blocklist && FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent))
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
    internal static void Reconcile(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite()) return;
        var key = Key(torrent);
        var raw = ReadRaw(db, key);
        if (raw == null) return;
        var receipt = Parse(raw);
        if (!Pending(receipt)) return;
        var stage = receipt.AddedOn != torrent.AddedOn ? "superseded"
            : receipt.Kind == Pause && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(torrent.State)
                || receipt.Kind == Resume && TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(torrent.State)
                || receipt.Kind == Park && torrent.Category == receipt.TargetCategory
            ? "confirmed" : null;
        if (stage == null) return;
        var data = JsonConvert.SerializeObject(receipt with { Stage = stage });
        db.Database.ExecuteSqlInterpolated($"""
            UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={raw}
            """);
    }
}

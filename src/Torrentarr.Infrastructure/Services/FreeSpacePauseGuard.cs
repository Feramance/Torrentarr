using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static class FreeSpacePauseGuard
{
    internal const string StallWaitReason = "Free-space pause or resume requires a fresh stall evaluation.";

    internal static string Key(TorrentInfo torrent) => Key(torrent.ClientInstanceId, torrent);

    private static string Key(string clientId, TorrentInfo torrent) =>
        MaintenancePersistence.Key(clientId, torrent.Hash, "free-space-pause");

    internal static PauseOwnership Read(TorrentarrDbContext db, TorrentInfo torrent) => Read(db, torrent.ClientInstanceId, torrent);

    private static PauseOwnership Read(TorrentarrDbContext db, string clientId, TorrentInfo torrent)
    {
        var claim = MaintenancePersistence.Read<PauseOwnership>(db, Key(clientId, torrent));
        return claim.Matches(torrent) ? claim : new();
    }

    internal static bool IsOwnedOrMarked(TorrentarrDbContext db, TorrentInfo torrent, PauseOwnership? claim = null) =>
        IsOwnedOrMarked(db, torrent.ClientInstanceId, torrent, claim);

    internal static bool IsOwnedOrMarked(TorrentarrDbContext db, string clientId, TorrentInfo torrent, PauseOwnership? claim = null) =>
        TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused) || (claim ?? Read(db, clientId, torrent)).Owned
        || IsTaglessMarked(db, clientId, torrent);

    internal static bool IsManagedPause(TorrentarrDbContext db, TorrentInfo torrent) =>
        TorrentStateCommands.IsPaused(torrent) && IsOwnedOrMarked(db, torrent);

    internal static bool IsTaglessMarked(TorrentarrDbContext db, TorrentInfo torrent) => IsTaglessMarked(db, torrent.ClientInstanceId, torrent);

    private static bool IsTaglessMarked(TorrentarrDbContext db, string clientId, TorrentInfo torrent)
    {
        var marked = db.TorrentLibrary.AsNoTracking().Any(row => row.QbitInstance == clientId
            && row.Hash == torrent.Hash && row.FreeSpacePaused
            && (torrent.AddedOn <= 0 || !row.TorrentAddedOn.HasValue || row.TorrentAddedOn <= 0
                || row.TorrentAddedOn == torrent.AddedOn));
        if (!marked || torrent.AddedOn <= 0) return marked;
        var claim = MaintenancePersistence.Read<PauseOwnership>(db, Key(clientId, torrent));
        // A legacy marker is a safety hold, never authority to resume from an unverified endpoint.
        // A marker bound to a different endpoint does not attach to this replacement.
        return claim.EndpointBinding == null && (claim.AddedOn <= 0 || claim.AddedOn == torrent.AddedOn)
            || claim.Matches(torrent);
    }

    // The full stall window starts when the client confirms the download is active again.
    internal static bool StallObservationIsCurrent(TorrentInfo inspected, PauseOwnership claim, int scanInterval, int stalledDelay) =>
        claim.ResumedAt == 0 || inspected.ObservedAtUnixSeconds >= claim.ResumedAt + Math.Max(Math.Max(1, scanInterval), stalledDelay * 60L);

}

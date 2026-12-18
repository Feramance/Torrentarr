using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static class FreeSpacePauseGuard
{
    internal static string Key(TorrentInfo torrent) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "free-space-pause");

    internal static PauseOwnership Read(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var claim = MaintenancePersistence.Read<PauseOwnership>(db, Key(torrent));
        return claim.AddedOn == torrent.AddedOn ? claim : new();
    }

    internal static bool IsOwnedOrMarked(TorrentarrDbContext db, TorrentInfo torrent, PauseOwnership? claim = null) =>
        TorrentTags.Has(torrent.Tags, TorrentTags.FreeSpacePaused) || (claim ?? Read(db, torrent)).Owned
        || db.TorrentLibrary.AsNoTracking().Any(row => row.QbitInstance == torrent.ClientInstanceId
            && row.Hash == torrent.Hash && row.FreeSpacePaused);

    // The full stall window starts when the client confirms the download is active again.
    internal static bool StallObservationIsCurrent(TorrentInfo inspected, PauseOwnership claim, int scanInterval, int stalledDelay) =>
        claim.ResumedAt == 0 || inspected.ObservedAtUnixSeconds >= claim.ResumedAt + Math.Max(Math.Max(1, scanInterval), stalledDelay * 60L);

}

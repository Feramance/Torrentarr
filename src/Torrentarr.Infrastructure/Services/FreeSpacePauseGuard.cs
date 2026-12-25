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

    internal static bool IsManagedPause(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!TorrentStateCommands.IsPaused(torrent) || !TorrentLibraryIdentity.IsBound(torrent)) return false;
        // A legacy or native-only marker can hold processing, but does not attribute the pause to this endpoint.
        return Read(db, torrent).Owned || db.TorrentLibrary.AsNoTracking().Any(row => row.FreeSpacePaused
            && row.QbitInstance.ToUpper() == torrent.ClientInstanceId.ToUpper() && row.Hash.ToUpper() == torrent.Hash.ToUpper()
            && row.ClientEndpointBinding == torrent.EndpointBinding && row.TorrentAddedOn == torrent.AddedOn);
    }

    internal static bool IsTaglessMarked(TorrentarrDbContext db, TorrentInfo torrent) => IsTaglessMarked(db, torrent.ClientInstanceId, torrent);

    private static bool IsTaglessMarked(TorrentarrDbContext db, string clientId, TorrentInfo torrent)
    {
        var row = db.TorrentLibrary.AsNoTracking().SingleOrDefault(row => row.QbitInstance.ToUpper() == clientId.ToUpper() && row.Hash.ToUpper() == torrent.Hash.ToUpper());
        if (row?.FreeSpacePaused != true) return false;
        if (row.ClientEndpointBinding != null)
            return row.ClientEndpointBinding == torrent.EndpointBinding && row.TorrentAddedOn == torrent.AddedOn;
        // Unbound legacy markers are a safety hold, never authority to resume a different endpoint.
        if (row.TorrentAddedOn is > 0 && torrent.AddedOn > 0 && row.TorrentAddedOn != torrent.AddedOn) return false;
        var claim = MaintenancePersistence.Read<PauseOwnership>(db, Key(clientId, torrent));
        return claim.EndpointBinding == null && (claim.AddedOn <= 0 || claim.AddedOn == torrent.AddedOn)
            || claim.Matches(torrent);
    }

    // The full stall window starts when the client confirms the download is active again.
    internal static bool StallObservationIsCurrent(TorrentInfo inspected, PauseOwnership claim, int scanInterval, int stalledDelay) =>
        claim.ResumedAt == 0 || inspected.ObservedAtUnixSeconds >= claim.ResumedAt + Math.Max(Math.Max(1, scanInterval), stalledDelay * 60L);

}

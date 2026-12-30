using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// A scan receipt lives on the exact client/hash/incarnation/Arr-bound library row.
internal static class ImportScanIdentity
{
    internal static string PathKey(string fullPath) => OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;

    internal static DateTimeOffset? SubmittedAt(TorrentLibrary row)
    {
        if (row.ImportScanAtTicks == null && row.ImportScanPath == null) return null;
        if (row.ImportScanAtTicks is not (> 0 and <= 3155378975999999999L))
            throw new InvalidDataException("Invalid persisted import scan receipt; preserving the import hold.");
        return new DateTimeOffset(row.ImportScanAtTicks.Value, TimeSpan.Zero);
    }

    internal static async Task<TorrentLibrary[]> PathClaimsAsync(TorrentarrDbContext db, TorrentInfo torrent, string localPath, CancellationToken ct)
    {
        ClientIdentityQuery.Prepare(db);
        var path = PathKey(localPath);
        return await db.TorrentLibrary.AsNoTracking().Where(row => ClientIdentityQuery.Matches(row.QbitInstance, torrent.ClientInstanceId)
            && row.ClientEndpointBinding == torrent.EndpointBinding && row.ImportScanPath == path).OrderBy(row => row.Id).Take(2).ToArrayAsync(ct);
    }

    internal static async Task<bool> ClearExactAsync(TorrentarrDbContext db, TorrentLibrary claim, bool retireHash, CancellationToken ct)
    {
        if (claim.TorrentAddedOn is not > 0 || claim.ClientEndpointBinding is not { Length: 64 } binding || !binding.All(Uri.IsHexDigit)
            || SubmittedAt(claim) == null) return false;
        var tracked = db.ChangeTracker.Entries<TorrentLibrary>().FirstOrDefault(entry => entry.Entity.Id == claim.Id);
        var rows = db.TorrentLibrary.Where(row => row.Id == claim.Id && row.Hash == claim.Hash && row.QbitInstance == claim.QbitInstance
            && row.ClientEndpointBinding == claim.ClientEndpointBinding && row.TorrentAddedOn == claim.TorrentAddedOn
            && row.ClientCategory == claim.ClientCategory && row.Category == claim.Category && row.ArrInstance == claim.ArrInstance
            && row.ArrServerBinding == claim.ArrServerBinding && row.ImportScanPath == claim.ImportScanPath && row.ImportScanAtTicks == claim.ImportScanAtTicks);
        if (db.Database.IsRelational())
        {
            var changed = retireHash
                ? await rows.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ImportScanPath, (string?)null)
                    .SetProperty(row => row.ImportScanAtTicks, (long?)null), ct)
                : await rows.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ImportScanPath, (string?)null), ct);
            if (changed != 1) return false;
            if (tracked != null)
            {
                // Do not re-publish the stale tracked receipt on a later save.
                tracked.Property(row => row.ImportScanPath).OriginalValue = tracked.Property(row => row.ImportScanPath).CurrentValue = null;
                tracked.Property(row => row.ImportScanPath).IsModified = false;
                if (retireHash)
                {
                    tracked.Property(row => row.ImportScanAtTicks).OriginalValue = tracked.Property(row => row.ImportScanAtTicks).CurrentValue = null;
                    tracked.Property(row => row.ImportScanAtTicks).IsModified = false;
                }
            }
            return true;
        }
        var current = await rows.SingleOrDefaultAsync(ct);
        if (current == null) return false;
        if (retireHash) TorrentLibraryIdentity.ClearScan(current); else current.ImportScanPath = null;
        await db.SaveChangesAsync(ct);
        return true;
    }
}

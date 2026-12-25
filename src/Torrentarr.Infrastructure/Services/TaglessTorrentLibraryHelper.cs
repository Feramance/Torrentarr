using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Tagless-mode helpers for persisting qBitrr tag semantics in TorrentLibrary columns.
/// </summary>
public static class TaglessTorrentLibraryHelper
{
    /// <summary>
    /// Set <see cref="TorrentLibrary.FreeSpacePaused"/> in tagless mode.
    /// When pausing, upserts a row if the torrent is not yet in the database — otherwise
    /// the update is a no-op and TorrentProcessor resumes the free-space pause.
    /// </summary>
    public static async Task SetFreeSpacePausedAsync(
        TorrentarrDbContext db,
        string hash,
        string category,
        string qbitInstance,
        bool paused,
        CancellationToken ct = default, long? addedOn = null)
    {
        var entry = await db.TorrentLibrary
            .FirstOrDefaultAsync(t => t.Hash == hash && t.QbitInstance == qbitInstance, ct);

        if (entry != null)
        {
            if (paused && addedOn is > 0 && entry.TorrentAddedOn is > 0 && entry.TorrentAddedOn != addedOn)
                throw new IOException("Torrent library marker belongs to a different addition.");
            entry.FreeSpacePaused = paused;
            await db.SaveChangesAsync(ct);
            return;
        }

        if (!paused)
            return;

        db.TorrentLibrary.Add(new TorrentLibrary
        {
            Hash = hash,
            Category = category,
            QbitInstance = qbitInstance,
            TorrentAddedOn = addedOn is > 0 ? addedOn : null,
            FreeSpacePaused = true
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // TorrentProcessor.EnsureTorrentInDatabaseAsync may insert the same row concurrently.
            db.ChangeTracker.Clear();
            entry = await db.TorrentLibrary
                .FirstOrDefaultAsync(t => t.Hash == hash && t.QbitInstance == qbitInstance, ct);
            if (entry == null)
                throw;

            if (addedOn is > 0 && entry.TorrentAddedOn is > 0 && entry.TorrentAddedOn != addedOn)
                throw new IOException("Torrent library marker belongs to a different addition.");
            entry.FreeSpacePaused = true;
            await db.SaveChangesAsync(ct);
        }
    }

    // A replacement may already have its own library row. Only clear the marker attached
    // to the observed addition (or an unbound row while that exact torrent is still present).
    internal static void ClearRollbackMarker(TorrentarrDbContext db, string client, string hash, long addedOn, bool allowUnbound)
    {
        var upperHash = hash.ToUpperInvariant();
        db.TorrentLibrary.Where(row => row.QbitInstance == client && row.Hash.ToUpper() == upperHash && row.FreeSpacePaused
                && (row.TorrentAddedOn == addedOn && addedOn > 0
                    || allowUnbound && (!row.TorrentAddedOn.HasValue || row.TorrentAddedOn <= 0)))
            .ExecuteUpdate(setters => setters.SetProperty(row => row.FreeSpacePaused, false));

        // Do not let a tracked copy silently suppress a later attempt to set this marker.
        foreach (var tracked in db.ChangeTracker.Entries<TorrentLibrary>().Where(entry => entry.Entity.QbitInstance == client
            && entry.Entity.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)
            && (entry.Entity.TorrentAddedOn == addedOn && addedOn > 0
                || allowUnbound && entry.Entity.TorrentAddedOn is null or <= 0)).ToArray())
        {
            var property = tracked.Property(row => row.FreeSpacePaused);
            property.CurrentValue = false;
            property.OriginalValue = false;
            property.IsModified = false;
        }
    }
}

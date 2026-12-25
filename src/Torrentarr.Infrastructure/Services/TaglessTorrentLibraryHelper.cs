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
        CancellationToken ct = default, long? addedOn = null, string? endpointBinding = null)
    {
        var hashKey = hash.ToUpperInvariant();
        var clientKey = qbitInstance.ToUpperInvariant();
        var entry = await db.TorrentLibrary.SingleOrDefaultAsync(t => t.Hash.ToUpper() == hashKey && t.QbitInstance.ToUpper() == clientKey, ct);

        if (entry != null)
        {
            if (!TrySet(entry)) return;
            await db.SaveChangesAsync(ct);
            return;
        }

        if (!paused) return;
        db.TorrentLibrary.Add(new TorrentLibrary
        {
            Hash = hash,
            Category = category,
            QbitInstance = qbitInstance,
            TorrentAddedOn = addedOn is > 0 ? addedOn : null,
            ClientEndpointBinding = endpointBinding,
            ClientCategory = category,
            FreeSpacePaused = true
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // TorrentProcessor may insert the same composite key concurrently.
            db.ChangeTracker.Clear();
            entry = await db.TorrentLibrary.SingleOrDefaultAsync(t => t.Hash.ToUpper() == hashKey && t.QbitInstance.ToUpper() == clientKey, ct);
            if (entry == null) throw;
            if (TrySet(entry)) await db.SaveChangesAsync(ct);
        }

        bool TrySet(TorrentLibrary row)
        {
            var knownReplacement = row.ClientEndpointBinding != null && row.ClientEndpointBinding != endpointBinding
                || row.TorrentAddedOn is > 0 && addedOn is > 0 && row.TorrentAddedOn != addedOn;
            if (!paused)
            {
                if (knownReplacement || row.ClientEndpointBinding != null && (addedOn is not > 0 || row.TorrentAddedOn != addedOn)) return false;
                if (row.ClientEndpointBinding == null && endpointBinding != null)
                {
                    var claim = MaintenancePersistence.Read<PauseOwnership>(db, MaintenancePersistence.Key(qbitInstance, hash, "free-space-pause"));
                    if (!claim.Owned || !claim.PauseObserved || claim.EndpointBinding != endpointBinding || claim.AddedOn != addedOn) return false;
                }
                row.FreeSpacePaused = false;
                return true;
            }
            if (knownReplacement)
            {
                if (endpointBinding == null || addedOn is not > 0) throw new IOException("Storage pause target is not bound to the current endpoint.");
                TorrentLibraryIdentity.ClearImport(row);
                row.AllowedSeeding = false; row.AllowedStalled = false;
                row.Category = category; row.ClientCategory = category; row.ArrInstance = ""; row.ArrServerBinding = null;
                row.ClientEndpointBinding = endpointBinding; row.TorrentAddedOn = addedOn;
            }
            // A new storage marker is not proof that existing legacy import flags belong to this endpoint.
            if (row.ClientEndpointBinding == null && endpointBinding != null && !row.Imported
                && !row.ImportSubmittedAt.HasValue && !row.AutoDeletePendingAddedOn.HasValue && !row.FreeSpacePaused)
            {
                row.ClientEndpointBinding = endpointBinding; row.TorrentAddedOn = addedOn;
                row.ClientCategory = category; row.AllowedSeeding = false; row.AllowedStalled = false;
            }
            row.FreeSpacePaused = true;
            return true;
        }
    }

    // A replacement may already have its own library row. Only clear the marker attached
    // to the observed addition (or an unbound row while that exact torrent is still present).
    internal static void ClearRollbackMarker(TorrentarrDbContext db, string client, string hash, long addedOn, bool allowUnbound, string? endpointBinding = null)
    {
        var upperHash = hash.ToUpperInvariant();
        db.TorrentLibrary.Where(row => row.QbitInstance == client && row.Hash.ToUpper() == upperHash && row.FreeSpacePaused
                && (row.ClientEndpointBinding == endpointBinding && row.TorrentAddedOn == addedOn && addedOn > 0
                    || allowUnbound && row.ClientEndpointBinding == null && (!row.TorrentAddedOn.HasValue || row.TorrentAddedOn <= 0 || row.TorrentAddedOn == addedOn)))
            .ExecuteUpdate(setters => setters.SetProperty(row => row.FreeSpacePaused, false));

        // Do not let a tracked copy silently suppress a later attempt to set this marker.
        foreach (var tracked in db.ChangeTracker.Entries<TorrentLibrary>().Where(entry => entry.Entity.QbitInstance == client
            && entry.Entity.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)
            && (entry.Entity.ClientEndpointBinding == endpointBinding && entry.Entity.TorrentAddedOn == addedOn && addedOn > 0
                || allowUnbound && entry.Entity.ClientEndpointBinding == null && (entry.Entity.TorrentAddedOn is null or <= 0 || entry.Entity.TorrentAddedOn == addedOn))).ToArray())
        {
            var property = tracked.Property(row => row.FreeSpacePaused);
            property.CurrentValue = false;
            property.OriginalValue = false;
            property.IsModified = false;
        }
    }
}

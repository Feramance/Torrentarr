using Microsoft.Extensions.Logging;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public static class TrackerObservation
{
    public static async Task ResetInterruptedUploadAsync(TorrentarrDbContext db, TorrentInfo torrent, long interruptedAt,
        CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null)
    {
        try
        {
            await PersistedTorrentTimers.RetryAsync(db, torrent, () =>
            {
                PersistedTorrentTimers.Forget(db, torrent, interruptedAt, PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload);
                return true;
            }, ct, logger, issues);
        }
        catch (SqliteWriteBusyException)
        {
            // The upload-specific pending interruption receipt retains the fence for the next scan.
        }
    }

    internal static async Task RefreshPropertiesAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct,
        bool readPrivacy = false, bool readSeedingTime = false)
    {
        if (torrent.AddedOn <= 0 || !(readPrivacy && !torrent.IsPrivate.HasValue || readSeedingTime && torrent.SeedingTime < 0)) return;
        var properties = await client.GetTorrentPropertiesAsync(torrent.Hash, ct);
        if (properties == null || properties.AdditionDate != torrent.AddedOn) return;
        if (readPrivacy) torrent.IsPrivate ??= properties.IsPrivate;
        // If a privacy lookup was already required, reuse its exact verified time without another request.
        if (torrent.SeedingTime < 0 && properties.SeedingTime >= 0) torrent.SeedingTime = properties.SeedingTime;
    }

    internal static async Task<List<TorrentTracker>> ReadAsync(ITorrentClient client,
        TorrentInfo torrent, CancellationToken ct, bool readPrivacy = false)
    {
        if (readPrivacy) await RefreshPropertiesAsync(client, torrent, ct, readPrivacy: true, readSeedingTime: true);
        return await client.GetTorrentTrackersAsync(torrent.Hash, ct)
            ?? throw new IOException("Tracker observation returned no evidence.");
    }
}

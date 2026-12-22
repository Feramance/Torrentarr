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

    internal static async Task<List<TorrentTracker>> ReadAsync(TorrentarrDbContext? db, ITorrentClient client,
        TorrentInfo torrent, TimeProvider clock, CancellationToken ct, ILogger logger,
        IOperationalIssueReporter? issues = null, bool readPrivacy = false)
    {
        try
        {
            if (readPrivacy && !torrent.IsPrivate.HasValue)
                torrent.IsPrivate = (await client.GetTorrentPropertiesAsync(torrent.Hash, ct))?.IsPrivate;
            return await client.GetTorrentTrackersAsync(torrent.Hash, ct)
                ?? throw new IOException("Tracker observation returned no evidence.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (db != null)
                await ResetInterruptedUploadAsync(db, torrent, clock.GetUtcNow().ToUnixTimeSeconds(), ct, logger, issues);
            throw;
        }
    }
}

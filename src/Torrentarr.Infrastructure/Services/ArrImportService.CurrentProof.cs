using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

// Read older confirmed receipts for their native source version fence only.
// A library destination is not proof of torrent integrity or import status.
internal sealed record CurrentImportContentProof(string SourceStamp, string DestinationStamp, string Destination,
    int MovieFileId, long Length, long CheckedAt, string CheckToken);

public partial class ArrImportService
{
    // Retired dispatch kind; continue observing any checks sent before upgrade.
    internal const string ImportPayloadRecoveryKind = "ImportPayload";

    internal static async Task ObservePayloadChecksAsync(TorrentarrDbContext db, TorrentarrConfig config, string clientId,
        IReadOnlyList<TorrentInfo> torrents, DateTimeOffset observed, CancellationToken ct, ILogger logger)
    {
        if (!db.Database.IsSqlite()) return;
        var prefix = clientId.ToUpperInvariant() + "|";
        var keys = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix) && row.Key.EndsWith("|recovery:" + ImportPayloadRecoveryKind))
            .Select(row => row.Key).ToArrayAsync(ct);
        var hashes = keys.Select(key => key.Split('|')[1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hashes.Count == 0 || config.GetTorrentClient(clientId) is not { } settings) return;
        foreach (var torrent in torrents.Where(torrent => hashes.Contains(torrent.Hash)))
        {
            torrent.ClientInstanceId = clientId;
            try
            {
                if (MaintenanceRecovery.Read(db, torrent, ImportPayloadRecoveryKind).RequestedAt == null) continue;
                await MaintenanceRecovery.ObserveAsync(db, torrent, ImportPayloadRecoveryKind, false, settings.Maintenance.ErrorRecovery,
                    observed, ct, logger);
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or JsonException)
            { logger.LogDebug("Retired import payload check observation deferred ({ErrorType}); evidence retained", ex.GetType().Name); }
        }
    }

    internal static string? CurrentFileStamp(string path, long expectedSize, Microsoft.Win32.SafeHandles.SafeFileHandle? opened = null)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != expectedSize || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
            // Do not assume identity support on a remote or changing filesystem.
            var identity = RecycleFileIdentity.ReadVersionedIndependentFile(path, opened);
            var length = opened == null ? info.Length : RandomAccess.GetLength(opened);
            var modified = opened == null ? info.LastWriteTimeUtc : File.GetLastWriteTimeUtc(opened);
            return identity == null || length != expectedSize ? null : ImportFingerprint(Path.GetFullPath(path), length, modified.Ticks, identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static bool MatchesHistoricalNativeSourceProof(CurrentImportContentProof proof, string source, long length)
        => proof.Length == length && CurrentFileStamp(source, length) == proof.SourceStamp;
}

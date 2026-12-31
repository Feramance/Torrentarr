using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>One liveness marker per process, not per torrent or command.</summary>
public static class TorrentCommandProcessOwner
{
    private static FileStream? _lease;
    internal static string? Id { get; private set; }

    public static void Start(string dataDirectory, string? launchOwner = null)
    {
        if (_lease != null) throw new InvalidOperationException("Command process ownership was already started.");
        var owner = Guid.TryParseExact(launchOwner, "N", out var id) ? id.ToString("N") : Guid.NewGuid().ToString("N");
        // Keep the handle until process exit, even if a managed shutdown times out.
        _lease = OpenLease(dataDirectory, owner);
        Id = owner;
    }

    private static string DirectoryPath(string dataDirectory) => Path.Combine(dataDirectory, ".torrentarr-command-owners");

    // Ownerless legacy search claims cannot identify a worker. Any other marker (even
    // unpublished or inaccessible) denies recovery until the existing exit scan proves it gone.
    internal static bool HasUnverifiedForeignOwner(string dataDirectory)
    {
        try
        {
            var sawOwn = Id == null;
            foreach (var path in Directory.EnumerateFileSystemEntries(DirectoryPath(dataDirectory)))
            {
                var owner = Path.GetFileName(path);
                if (!Guid.TryParseExact(owner, "N", out _)) continue;
                if (owner != Id) return true;
                sawOwn = true;
            }
            return !sawOwn;
        }
        catch (DirectoryNotFoundException) { return Id != null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    internal static FileStream OpenLease(string dataDirectory, string owner)
    {
        var directory = DirectoryPath(dataDirectory);
        Directory.CreateDirectory(directory);
        var lease = new FileStream(Path.Combine(directory, owner), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // Publish only after taking the exclusive handle. Empty files prove nothing.
            lease.WriteByte(1);
            lease.Flush(flushToDisk: true);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public static Task<int> RecoverExitedAsync(TorrentarrDbContext db, CancellationToken ct = default)
        => _lease == null ? Task.FromResult(0) : RecoverExitedAsync(db, Path.GetDirectoryName(_lease.Name)!, ct);

    internal static Task<int> RecoverExitedFromDataDirectoryAsync(TorrentarrDbContext db, string dataDirectory, CancellationToken ct = default)
        => RecoverExitedAsync(db, DirectoryPath(dataDirectory), ct);

    private static async Task<int> RecoverExitedAsync(TorrentarrDbContext db, string directory, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || !Directory.Exists(directory)) return 0;
        var changed = 0;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            ct.ThrowIfCancellationRequested();
            var owner = Path.GetFileName(path);
            if (!Guid.TryParseExact(owner, "N", out _) || owner == Id) continue;
            try
            {
                using (var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (probe.ReadByte() != 1) continue;
                    var exitedAt = DateTime.UtcNow.Ticks;
                    changed += await SqliteWriteRetry.RunAsync(db, "recover prior process dispatches",
                        async token => await TorrentStateCommands.MarkExitedWorkerCommandsUncertainAsync(db, owner, exitedAt, token)
                            + await SearchPredispatchOwnership.MarkRecoverableAsync(db, owner, token)
                            + await SharedStorageGuard.MarkExitedProjectionClaimsUncertainAsync(db, owner, exitedAt, token), ct);
                }
                // Owner IDs cannot be reused. A later sweep only has to check processes still alive.
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Inaccessible or still locked: keep the receipt held.
            }
        }
        return changed;
    }
}

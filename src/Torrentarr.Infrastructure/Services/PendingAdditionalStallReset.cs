using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

// A busy SQLite writer cannot save an interruption. Keep a small, immutable recovery
// receipt outside the database until the timestamp fence is committed.
internal static class PendingAdditionalStallReset
{
    private static readonly ConcurrentDictionary<(string Database, string Client), long> Pending = new();
    private static readonly ConcurrentDictionary<(string Database, string Client), long> PendingUpload = new();

    private static ((string Database, string Client) Key, string? Directory) Scope(TorrentarrDbContext db, string clientId, bool upload)
    {
        var connection = db.Database.GetDbConnection();
        var builder = new SqliteConnectionStringBuilder(connection.ConnectionString);
        var client = clientId.ToUpperInvariant();
        if (builder.Mode == SqliteOpenMode.Memory || builder.DataSource == ":memory:")
        {
            var name = builder.DataSource == ":memory:"
                ? builder.DataSource + RuntimeHelpers.GetHashCode(connection).ToString(CultureInfo.InvariantCulture)
                : builder.DataSource;
            return ((name, client), null);
        }
        var database = Path.GetFullPath(builder.DataSource);
        var folder = Path.Combine(database + ".stall-interruptions",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(client))) + (upload ? "-upload" : ""));
        return ((database, client), folder);
    }

    private static string[] Receipts(string? directory)
    {
        if (directory == null) return [];
        try { return Directory.GetFiles(directory, "*.pending"); }
        catch (DirectoryNotFoundException) { return []; }
    }

    internal static void Record(TorrentarrDbContext db, string clientId, long observedAt, ILogger logger, bool upload = false)
    {
        if (!db.Database.IsSqlite()) return;
        var scope = Scope(db, clientId, upload);
        var pending = upload ? PendingUpload : Pending;
        pending.AddOrUpdate(scope.Key, observedAt, (_, previous) => Math.Max(previous, observedAt));
        if (scope.Directory == null) return;
        try
        {
            Directory.CreateDirectory(scope.Directory);
            var file = Path.Combine(scope.Directory, observedAt.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".pending");
            using var receipt = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            receipt.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the process-local hold if the data directory is also temporarily unavailable.
            logger.LogWarning(ex, "Unable to write the stall interruption receipt for {Client}; additional evidence remains held", clientId);
        }
    }

    internal static void RecordClientInterruption(TorrentarrDbContext db, string clientId, long observedAt, ILogger logger)
    {
        Record(db, clientId, observedAt, logger);
        Record(db, clientId, observedAt, logger, upload: true);
    }

    internal static bool IsPending(TorrentarrDbContext db, string clientId, bool upload = false)
    {
        if (!db.Database.IsSqlite()) return false;
        var scope = Scope(db, clientId, upload);
        var pending = upload ? PendingUpload : Pending;
        return pending.ContainsKey(scope.Key) || Receipts(scope.Directory).Length > 0;
    }

    internal static async Task<bool> FlushAsync(TorrentarrDbContext db, string clientId, CancellationToken ct,
        ILogger logger, IOperationalIssueReporter? issues)
    {
        if (!db.Database.IsSqlite()) return true;
        var download = await FlushKindAsync(db, clientId, upload: false, ct, logger, issues);
        var upload = await FlushKindAsync(db, clientId, upload: true, ct, logger, issues);
        return download && upload;
    }

    private static async Task<bool> FlushKindAsync(TorrentarrDbContext db, string clientId, bool upload,
        CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues)
    {
        var scope = Scope(db, clientId, upload);
        var pending = upload ? PendingUpload : Pending;
        var files = Receipts(scope.Directory);
        var local = pending.TryGetValue(scope.Key, out var observedAt);
        if (!local && files.Length == 0) return true;
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var separator = name.IndexOf('-');
            if (separator <= 0 || !long.TryParse(name.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)
                || timestamp <= 0)
                throw new InvalidDataException("A pending stall interruption receipt has an invalid timestamp.");
            observedAt = Math.Max(observedAt, timestamp);
        }
        await PersistedTorrentTimers.ForgetObservationsForClientAsync(db, clientId, observedAt, upload, ct, logger, issues);
        if (local && pending.TryGetValue(scope.Key, out var saved) && saved <= observedAt)
            pending.TryRemove(new KeyValuePair<(string Database, string Client), long>(scope.Key, saved));
        foreach (var file in files) File.Delete(file);
        return !IsPending(db, clientId, upload);
    }
}

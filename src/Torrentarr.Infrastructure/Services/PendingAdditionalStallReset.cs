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
    private static readonly ConcurrentDictionary<(string Database, string Client, string Hash, long AddedOn, string Kind), long> PendingTimers = new();
    private const string TimerSuffix = ".timer.pending";
    private static bool IsRetirement(string kind) => kind is RetirementGuard.Interruption or RetirementGuard.ScopeFence or RetirementGuard.ScopeReset;
    private static bool IsUpload(string kind) => kind is PersistedTorrentTimers.Upload or PersistedTorrentTimers.LegacyUpload or PersistedTorrentTimers.UploadFence;


    private static ((string Database, string Client) Key, string? Directory) Scope(TorrentarrDbContext db, string clientId, bool upload, bool retirement = false)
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
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(client))) + (retirement ? "-retirement" : upload ? "-upload" : ""));
        return ((database, client), folder);
    }

    internal static string DatabaseIdentity(TorrentarrDbContext db) => Scope(db, "", false).Key.Database;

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

    internal static void RecordTimer(TorrentarrDbContext db, string clientId, string hash, long addedOn, string kind,
        long observedAt, ILogger logger)
    {
        if (!db.Database.IsSqlite() || addedOn <= 0 || observedAt <= 0 || string.IsNullOrEmpty(hash)) return;
        var scope = Scope(db, clientId, IsUpload(kind), IsRetirement(kind));
        var key = (scope.Key.Database, scope.Key.Client, hash.ToUpperInvariant(), addedOn, kind);
        if (kind is PersistedTorrentTimers.UploadFence or PersistedTorrentTimers.DownloadFence
            && PendingTimers.TryGetValue(key, out var existing) && existing >= observedAt) return;
        PendingTimers.AddOrUpdate(key, observedAt, (_, previous) => Math.Max(previous, observedAt));
        if (scope.Directory == null) return;
        try
        {
            Directory.CreateDirectory(scope.Directory);
            // A complete identity in the immutable filename needs no second publish step after a crash.
            var name = string.Join('.', observedAt.ToString(CultureInfo.InvariantCulture), addedOn.ToString(CultureInfo.InvariantCulture),
                kind, Convert.ToHexString(Encoding.UTF8.GetBytes(key.Item3)), Guid.NewGuid().ToString("N")) + TimerSuffix;
            using var receipt = new FileStream(Path.Combine(scope.Directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            receipt.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Unable to write the stall interruption receipt for {Client}; additional evidence remains held", clientId);
        }
    }

    internal static bool IsPending(TorrentarrDbContext db, string clientId, bool upload = false, bool retirement = false)
    {
        if (!db.Database.IsSqlite()) return false;
        var scope = Scope(db, clientId, upload, retirement);
        var pending = upload ? PendingUpload : Pending;
        return (!retirement && pending.ContainsKey(scope.Key)) || PendingTimers.Keys.Any(key =>
            key.Database == scope.Key.Database && key.Client == scope.Key.Client && IsUpload(key.Kind) == upload && IsRetirement(key.Kind) == retirement)
            || Receipts(scope.Directory).Length > 0;
    }

    internal static async Task<bool> FlushAsync(TorrentarrDbContext db, string clientId, CancellationToken ct,
        ILogger logger, IOperationalIssueReporter? issues)
    {
        if (!db.Database.IsSqlite()) return true;
        var download = await FlushKindAsync(db, clientId, upload: false, ct, logger, issues);
        var upload = await FlushKindAsync(db, clientId, upload: true, ct, logger, issues);
        return download && upload;
    }

    internal static Task<bool> FlushRetirementAsync(TorrentarrDbContext db, string clientId, CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null)
        => db.Database.IsSqlite() ? FlushKindAsync(db, clientId, upload: false, ct, logger, issues, retirement: true) : Task.FromResult(true);

    private static async Task<bool> FlushKindAsync(TorrentarrDbContext db, string clientId, bool upload,
        CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues, bool retirement = false)
    {
        var scope = Scope(db, clientId, upload, retirement);
        var pending = upload ? PendingUpload : Pending;
        var files = Receipts(scope.Directory);
        long observedAt = 0;
        var local = !retirement && pending.TryGetValue(scope.Key, out observedAt);
        var exact = PendingTimers.Where(pair => pair.Key.Database == scope.Key.Database && pair.Key.Client == scope.Key.Client
            && IsUpload(pair.Key.Kind) == upload && IsRetirement(pair.Key.Kind) == retirement).ToDictionary();
        if (!local && files.Length == 0 && exact.Count == 0) return true;
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(TimerSuffix, StringComparison.Ordinal))
            {
                var parts = name[..^TimerSuffix.Length].Split('.');
                if (parts.Length != 5 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seen)
                    || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var addedOn)
                    || seen <= 0 || addedOn <= 0 || IsUpload(parts[2]) != upload || IsRetirement(parts[2]) != retirement
                    || parts[2] is not (PersistedTorrentTimers.Upload or PersistedTorrentTimers.LegacyUpload
                        or PersistedTorrentTimers.Download or PersistedTorrentTimers.MetadataObservation or PersistedTorrentTimers.DownloadObservation
                        or PersistedTorrentTimers.DownloadBaseObservation or PersistedTorrentTimers.DownloadFence or PersistedTorrentTimers.UploadFence
                        or RetirementGuard.Interruption or RetirementGuard.ScopeFence or RetirementGuard.ScopeReset))
                    throw new InvalidDataException("A pending timer receipt has an invalid identity.");
                string hash;
                try { hash = Encoding.UTF8.GetString(Convert.FromHexString(parts[3])); }
                catch (FormatException ex) { throw new InvalidDataException("A pending timer receipt has an invalid hash.", ex); }
                if (string.IsNullOrEmpty(hash)) throw new InvalidDataException("A pending timer receipt has an invalid hash.");
                var key = (scope.Key.Database, scope.Key.Client, hash, addedOn, parts[2]);
                exact[key] = Math.Max(exact.GetValueOrDefault(key), seen);
                continue;
            }
            if (retirement) throw new InvalidDataException("A pending retirement receipt has an invalid identity.");
            // Legacy receipts predate exact targeting; preserve their already recorded fence.
            var separator = name.IndexOf('-');
            if (separator <= 0 || !long.TryParse(name.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)
                || timestamp <= 0)
                throw new InvalidDataException("A pending stall interruption receipt has an invalid timestamp.");
            observedAt = Math.Max(observedAt, timestamp);
        }
        if (observedAt > 0)
            await PersistedTorrentTimers.ForgetObservationsForClientAsync(db, clientId, observedAt, upload, ct, logger, issues);
        foreach (var (key, timestamp) in exact)
        {
            if (retirement)
                await SqliteWriteRetry.RunAsync(db, "persist retirement interruption", async token =>
                {
                    await RetirementGuard.ApplyPendingAsync(db, clientId, key.Hash, key.Kind, timestamp, token);
                    return true;
                }, ct, logger, issues, client: clientId);
            else if (key.Kind is PersistedTorrentTimers.DownloadFence or PersistedTorrentTimers.UploadFence)
                await PersistedTorrentTimers.ApplyPendingScopeFenceAsync(db, clientId, upload, timestamp, ct, logger, issues);
            else
                await PersistedTorrentTimers.ForgetObservedTimerAsync(db, clientId, key.Hash, key.AddedOn, key.Kind, timestamp, ct, logger, issues);
            if (PendingTimers.TryGetValue(key, out var savedTimer) && savedTimer <= timestamp)
                PendingTimers.TryRemove(new KeyValuePair<(string Database, string Client, string Hash, long AddedOn, string Kind), long>(key, savedTimer));
        }
        if (local && pending.TryGetValue(scope.Key, out var saved) && saved <= observedAt)
            pending.TryRemove(new KeyValuePair<(string Database, string Client), long>(scope.Key, saved));
        foreach (var file in files) File.Delete(file);
        return !IsPending(db, clientId, upload, retirement);
    }
}

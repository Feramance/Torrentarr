using System.Collections.Concurrent;
using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Storage;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Complete client observations, refreshed at each client's configured scan cadence.</summary>
public sealed class TorrentStatisticsSnapshots(IServiceScopeFactory scopes, ILogger<TorrentStatisticsSnapshots> logger)
{
    public sealed record Snapshot(IReadOnlyList<TorrentInfo> Torrents, DateTimeOffset? ObservedAt, string? Error, int ScanIntervalSeconds)
    { internal string? Generation { get; init; } internal string? SourceConnection { get; init; } }
    private sealed record BoundSnapshot(string Connection, string Generation);
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1);
        public BoundSnapshot? Value;
        public DateTimeOffset NextAttempt;
        public long Revision = -1;
        public int Interval;
        public string? AttemptConnection;
        public bool StorageFailed;
        public ITorrentClient? Client;
    }
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _publication = new();
    private long _prunedRevision = -1;
    private static readonly JsonSerializerOptions Json = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    public sealed record Observation(DateTimeOffset? ObservedAt, string? Error, int ScanIntervalSeconds);
    public Snapshot Unavailable(string id, TorrentarrConfig config) => Unavailable(id, config, false);

    private Snapshot Unavailable(string id, TorrentarrConfig config, bool metadataOnly)
    {
        var settings = config.GetTorrentClient(id);
        var previous = settings != null && IsEnabled(config, id) ? CurrentSnapshot(id, settings, config, metadataOnly) : null;
        return new(previous?.Torrents ?? [], previous?.ObservedAt, "Client is disconnected.", settings?.TorrentScanIntervalSeconds ?? 30) { Generation = previous?.Generation, SourceConnection = previous?.SourceConnection };
    }
    // Use the latest published client set, even when called by an older request snapshot.
    internal void Reconcile(TorrentarrConfig config)
    {
        lock (_publication)
        {
            var removed = false;
            foreach (var entry in _entries)
                if (!IsEnabled(config, entry.Key) || entry.Value.AttemptConnection is { } connection
                    && !HasCurrentConnection(config, entry.Key, connection)) removed |= _entries.TryRemove(entry);
            var revision = config.LatestRevision;
            if (!removed && _prunedRevision == revision) return;
            _prunedRevision = -1;
            // Retry cleanup on subsequent calls if SQLite was busy. The absence of an entry
            // already prevents stale data from being used even if physical cleanup fails.
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                using var bounded = new BoundedTimeout(db);
                var records = db.Set<TorrentStatisticsRecord>().AsNoTracking().Select(row => new { row.Client, row.Generation }).ToArray();
                var retired = records.Where(row => !IsEnabled(config, row.Client)
                    || _entries.GetValueOrDefault(row.Client)?.Value?.Generation != row.Generation).Select(row => row.Client).ToArray();
                if (retired.Length > 0 || db.Set<TorrentStatisticsRow>().AsNoTracking().Any(row => !db.Set<TorrentStatisticsRecord>().Any(header => header.Client == row.Client && header.Generation == row.Generation)))
                {
                    using var transaction = db.Database.BeginTransaction();
                    if (retired.Length > 0)
                    {
                        db.Set<TorrentStatisticsRow>().Where(row => retired.Contains(row.Client)).ExecuteDelete();
                        db.Set<TorrentStatisticsRecord>().Where(row => retired.Contains(row.Client)).ExecuteDelete();
                    }
                    db.Database.ExecuteSqlRaw("DELETE FROM torrentarr_statistics_cache_rows AS r WHERE NOT EXISTS (SELECT 1 FROM torrentarr_statistics_cache AS s WHERE s.Client=r.Client AND s.Generation=r.Generation)");
                    transaction.Commit();
                }
                _prunedRevision = revision;
            }
            catch (Exception ex) { logger.LogDebug(ex, "Could not prune obsolete presentation snapshots; will retry."); }
        }
    }

    private sealed class BoundedTimeout : IDisposable
    {
        private readonly TorrentarrDbContext _db;
        private readonly SqliteConnection _connection;
        private readonly int? _previous;
        private readonly int _defaultTimeout;
        private readonly IDisposable _recovery;
        internal BoundedTimeout(TorrentarrDbContext db)
        {
            _db = db; _connection = (SqliteConnection)db.Database.GetDbConnection();
            _previous = db.Database.GetCommandTimeout(); _defaultTimeout = _connection.DefaultTimeout;
            db.Database.SetCommandTimeout(1); _connection.DefaultTimeout = 1;
            _recovery = SqliteFailureLogging.EnterRecovery("optional statistics snapshot");
        }
        public void Dispose()
        {
            try { _db.Database.SetCommandTimeout(_previous); _connection.DefaultTimeout = _defaultTimeout; }
            finally { _recovery.Dispose(); }
        }
    }

    private static bool IsEnabled(TorrentarrConfig config, string id)
        => config.GetLatestTorrentClient(id) is { Disabled: false };

    private static bool HasCurrentConnection(TorrentarrConfig config, string id, string connection)
        => config.GetLatestTorrentClient(id) is { Disabled: false } latest
            && QBittorrentConnectionManager.ConnectionFingerprint(latest) == connection;

    private Snapshot? CurrentSnapshot(string id, TorrentClientInstanceConfig settings, TorrentarrConfig config, bool metadataOnly)
    {
        var connection = QBittorrentConnectionManager.ConnectionFingerprint(settings);
        var value = _entries.GetValueOrDefault(id)?.Value;
        if (value is null || value.Connection != connection || !HasCurrentConnection(config, id, connection)) return null;
        var snapshot = Read(id, value, metadataOnly);
        return HasCurrentConnection(config, id, connection) && ReferenceEquals(value, _entries.GetValueOrDefault(id)?.Value) ? snapshot : null;
    }

    private static int? ReadCount(TorrentStatisticsRecord record)
    {
        if (!SHA256.HashData(record.Data).AsSpan().SequenceEqual(record.Digest)) return null;
        var count = JsonSerializer.Deserialize<int>(record.Data);
        return count >= 0 ? count : null;
    }

    private static byte[] RowDigest(string client, string generation, long ordinal, string data)
    {
        var prefix = client + "|" + generation + "|" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|";
        var before = Encoding.UTF8.GetByteCount(prefix); var length = checked(before + Encoding.UTF8.GetByteCount(data));
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Encoding.UTF8.GetBytes(prefix.AsSpan(), buffer.AsSpan());
            Encoding.UTF8.GetBytes(data.AsSpan(), buffer.AsSpan(before));
            return SHA256.HashData(buffer.AsSpan(0, length));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static bool ValidRows(TorrentarrDbContext db, string key, string generation, int count)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        connection.CreateFunction<string, string, long, string, byte[], long>("torrentarr_stats_valid", (client, value, ordinal, data, digest) =>
            RowDigest(client, value, ordinal, data).AsSpan().SequenceEqual(digest) ? 1L : 0L, isDeterministic: true);
        using var command = connection.CreateCommand(); command.CommandTimeout = 1;
        command.Transaction = (SqliteTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """
            SELECT COUNT(*), COALESCE(MIN(Ordinal),0), COALESCE(MAX(Ordinal),-1),
              COALESCE(SUM(CASE WHEN json_valid(Data) AND torrentarr_stats_valid(Client,Generation,Ordinal,Data,Digest)=1 THEN 1 ELSE 0 END),0)
            FROM torrentarr_statistics_cache_rows WHERE Client=$client AND Generation=$generation
            """;
        command.Parameters.AddWithValue("$client", key); command.Parameters.AddWithValue("$generation", generation);
        using var reader = command.ExecuteReader();
        return reader.Read() && reader.GetInt64(0) == count && reader.GetInt64(1) == 0
            && reader.GetInt64(2) == count - 1L && reader.GetInt64(3) == count;
    }

    private Snapshot? Read(string id, BoundSnapshot value, bool metadataOnly = false)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            using var bounded = new BoundedTimeout(db);
            db.Database.OpenConnection();
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            using var enlisted = db.Database.UseTransaction(transaction);
            var key = id.ToUpperInvariant();
            var record = db.Set<TorrentStatisticsRecord>().AsNoTracking().SingleOrDefault(row => row.Client == key && row.Generation == value.Generation);
            if (record == null || ReadCount(record) is not int count) return null;
            if (!metadataOnly && !ValidRows(db, key, value.Generation, count)) return null;
            IReadOnlyList<TorrentInfo> torrents = metadataOnly ? [] : db.Set<TorrentStatisticsRow>().AsNoTracking()
                .Where(row => row.Client == key && row.Generation == value.Generation).OrderBy(row => row.Ordinal).Select(row => row.Data)
                .AsEnumerable().Select(data => JsonSerializer.Deserialize<TorrentInfo>(data, Json) ?? throw new InvalidDataException("Invalid statistics row.")).ToList();
            return new(torrents, record.ObservedAt, record.Error, record.Interval) { Generation = value.Generation, SourceConnection = value.Connection };
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Presentation snapshot unavailable; will refresh.");
            return null;
        }
    }

    // These are display fields only, never tracker credentials, storage paths or safety evidence.
    private static string Serialize(TorrentInfo t) => JsonSerializer.Serialize(new
    {
        t.Hash,
        t.Name,
        t.Size,
        t.Progress,
        t.State,
        t.Category,
        t.Ratio,
        t.SeedingTime,
        t.AddedOn,
        t.CompletionOn,
        t.Tags,
        t.Eta,
        t.AmountLeft,
        t.Priority,
        t.TotalSize,
        t.Downloaded,
        t.Uploaded,
        t.DownloadSpeed,
        t.UploadSpeed,
        t.NumSeeds,
        t.NumLeechs,
        t.CompletePeers,
        t.IncompletePeers,
        t.Availability,
        t.TimeActive,
        t.LastActivity,
        t.RatioLimit,
        t.SeedingTimeLimit,
        t.DownloadLimit,
        t.UploadLimit,
        t.ClientInstanceId
    }, Json);

    private bool Publish(string id, TorrentarrConfig config, Entry entry, string connection, long revision,
        ITorrentClient client, Snapshot snapshot, BoundSnapshot? previous)
    {
        lock (_publication)
        {
            bool Current()
            {
                if (!HasCurrentConnection(config, id, connection) || !ReferenceEquals(_entries.GetValueOrDefault(id), entry)) return false;
                if (client is RegisteredTorrentClient registered)
                {
                    try { registered.RequireCurrentInventory(); }
                    catch (RetiredTorrentClientException) { return false; }
                }
                return true;
            }
            if (!Current()) return false;
            var generation = Guid.NewGuid().ToString("N");
            var storageFailed = false;
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                using var bounded = new BoundedTimeout(db);
                using var transaction = db.Database.BeginTransaction();
                var key = id.ToUpperInvariant();
                db.Set<TorrentStatisticsRow>().Where(row => row.Client == key).ExecuteDelete();
                var sqlite = (SqliteConnection)db.Database.GetDbConnection();
                using (var insert = sqlite.CreateCommand())
                {
                    insert.CommandTimeout = 1;
                    insert.Transaction = (SqliteTransaction)transaction.GetDbTransaction();
                    insert.CommandText = "INSERT INTO torrentarr_statistics_cache_rows (Client, Generation, Ordinal, Data, Digest) VALUES ($client,$generation,$ordinal,$data,$digest)";
                    insert.Parameters.AddWithValue("$client", key); insert.Parameters.AddWithValue("$generation", generation);
                    var ordinal = insert.Parameters.Add("$ordinal", SqliteType.Integer);
                    var payload = insert.Parameters.Add("$data", SqliteType.Text);
                    var checksum = insert.Parameters.Add("$digest", SqliteType.Blob);
                    for (var index = 0; index < snapshot.Torrents.Count; index++)
                    {
                        var json = Serialize(snapshot.Torrents[index]); ordinal.Value = index; payload.Value = json;
                        checksum.Value = RowDigest(key, generation, index, json); insert.ExecuteNonQuery();
                    }
                }
                var data = JsonSerializer.SerializeToUtf8Bytes(snapshot.Torrents.Count);
                var digest = SHA256.HashData(data);
                db.Database.ExecuteSqlInterpolated($"""
                    INSERT INTO torrentarr_statistics_cache (Client, Generation, ObservedAt, Error, Interval, Data, Digest)
                    VALUES ({id.ToUpperInvariant()}, {generation}, {snapshot.ObservedAt}, {snapshot.Error}, {snapshot.ScanIntervalSeconds}, {data}, {digest})
                    ON CONFLICT(Client) DO UPDATE SET Generation=excluded.Generation, ObservedAt=excluded.ObservedAt,
                        Error=excluded.Error, Interval=excluded.Interval, Data=excluded.Data, Digest=excluded.Digest
                    """);
                transaction.Commit();
            }
            catch (Exception ex)
            {
                // The native read is valid for this request, but cannot be reused without a verified stored snapshot.
                storageFailed = true;
                logger.LogDebug(ex, "Could not persist presentation snapshot; will refresh.");
            }
            // SQLite may have replaced the old row while the client retired. Never expose the
            // late observation, even as a disconnected fallback for the same configuration.
            if (!Current())
            {
                if (!storageFailed) entry.Value = null;
                return false;
            }
            entry.Client = client;
            entry.AttemptConnection = connection;
            entry.Revision = revision;
            entry.Interval = snapshot.ScanIntervalSeconds;
            entry.NextAttempt = DateTimeOffset.UtcNow.AddSeconds(snapshot.ScanIntervalSeconds);
            entry.Value = storageFailed ? previous : new(connection, generation);
            entry.StorageFailed = storageFailed;
            return true;
        }
    }

    internal sealed record Page(IReadOnlyList<TorrentInfo> Torrents, int Total, int Index, Observation Observation);

    private static bool Matches(string query, string? name, string? tags) => (name ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)
        || tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase)) == true;

    private static Observation Observe(Snapshot snapshot) => new(snapshot.ObservedAt, snapshot.Error, snapshot.ScanIntervalSeconds);

    private static Page LocalPage(Snapshot snapshot, TorrentarrConfig config, string id, string category, string query, bool categoryMatch, int page, int pageSize)
    {
        var matches = snapshot.Torrents.Where(torrent => CategoryRoutingHelper.ResolveProcessingCategory(config, torrent.Category, id) == category
            && (categoryMatch || Matches(query, torrent.Name, torrent.Tags)))
            .OrderBy(torrent => torrent.Name, StringComparer.OrdinalIgnoreCase).ThenBy(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase).ToList();
        var index = Math.Min(page, Math.Max(0, (matches.Count - 1) / pageSize));
        return new(matches.Skip(index * pageSize).Take(pageSize).ToArray(), matches.Count, index, Observe(snapshot));
    }

    private Page? ReadPage(Snapshot snapshot, TorrentarrConfig config, string id, string category, string query, bool categoryMatch, int page, int pageSize)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            using var bounded = new BoundedTimeout(db); db.Database.OpenConnection();
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            using var transaction = connection.BeginTransaction(deferred: true);
            using var enlisted = db.Database.UseTransaction(transaction);
            var key = id.ToUpperInvariant(); var generation = snapshot.Generation!;
            var record = db.Set<TorrentStatisticsRecord>().AsNoTracking().SingleOrDefault(row => row.Client == key && row.Generation == generation);
            if (record == null || ReadCount(record) is not int count || !ValidRows(db, key, generation, count)) return null;
            connection.CreateFunction<string, string?>("torrentarr_stats_owner", value => CategoryRoutingHelper.ResolveProcessingCategory(config, value, id));
            connection.CreateFunction<string?, string?, long>("torrentarr_stats_match", (name, tags) => Matches(query, name, tags) ? 1L : 0L);
            connection.CreateCollation("torrentarr_stats_ordinal", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left, right));
            using var command = connection.CreateCommand(); command.CommandTimeout = 1; command.Transaction = transaction;
            const string filter = """
                FROM torrentarr_statistics_cache_rows WHERE Client=$client AND Generation=$generation
                    AND torrentarr_stats_owner(json_extract(Data,'$.Category'))=$category
                    AND ($categoryMatch OR torrentarr_stats_match(json_extract(Data,'$.Name'), json_extract(Data,'$.Tags'))=1)
                """;
            command.Parameters.AddWithValue("$client", key); command.Parameters.AddWithValue("$generation", generation);
            command.Parameters.AddWithValue("$category", category); command.Parameters.AddWithValue("$categoryMatch", categoryMatch);
            command.CommandText = "SELECT COUNT(*) " + filter;
            var total = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            var index = Math.Min(page, Math.Max(0, (total - 1) / pageSize));
            command.Parameters.AddWithValue("$limit", pageSize); command.Parameters.AddWithValue("$offset", index * pageSize);
            command.CommandText = "SELECT Data " + filter + " ORDER BY json_extract(Data,'$.Name') COLLATE torrentarr_stats_ordinal, json_extract(Data,'$.Hash') COLLATE torrentarr_stats_ordinal, Ordinal LIMIT $limit OFFSET $offset";
            var found = new List<TorrentInfo>(Math.Min(total, pageSize));
            using var reader = command.ExecuteReader();
            while (reader.Read()) found.Add(JsonSerializer.Deserialize<TorrentInfo>(reader.GetString(0), Json) ?? throw new InvalidDataException("Invalid statistics row."));
            return new(found, total, index, Observe(snapshot));
        }
        catch (Exception ex) { logger.LogDebug(ex, "Presentation page unavailable; will refresh."); return null; }
    }

    private bool SnapshotCurrent(string id, TorrentarrConfig config, ITorrentClient? client, Snapshot snapshot)
    {
        if (snapshot.SourceConnection == null || !HasCurrentConnection(config, id, snapshot.SourceConnection)) return false;
        if (snapshot.Generation != null && _entries.GetValueOrDefault(id)?.Value?.Generation != snapshot.Generation) return false;
        if (client is RegisteredTorrentClient registered && snapshot.Error != "Client is disconnected.")
        {
            try { registered.RequireCurrentInventory(); }
            catch (RetiredTorrentClientException) { return false; }
        }
        return true;
    }

    private void InvalidateGeneration(string id, string generation)
    {
        lock (_publication)
            if (_entries.GetValueOrDefault(id) is { } entry && entry.Value?.Generation == generation)
            { entry.Value = null; entry.NextAttempt = default; }
    }

    internal async Task<Page> GetPageAsync(string id, TorrentarrConfig config, ITorrentClient? client, string category, string query,
        bool categoryMatch, int page, int pageSize, CancellationToken ct)
    {
        var snapshot = client == null ? Unavailable(id, config, true) : await GetCoreAsync(id, config, client, true, ct);
        if (snapshot.Generation == null || snapshot.Torrents.Count > 0)
        {
            var local = LocalPage(snapshot, config, id, category, query, categoryMatch, page, pageSize);
            return snapshot.ObservedAt == null || SnapshotCurrent(id, config, client, snapshot) ? local
                : LocalPage(Unavailable(id, config), config, id, category, query, categoryMatch, page, pageSize);
        }
        var result = ReadPage(snapshot, config, id, category, query, categoryMatch, page, pageSize);
        if (result != null && SnapshotCurrent(id, config, client, snapshot)) return result;
        InvalidateGeneration(id, snapshot.Generation);
        // Refresh once after a corrupt/retired generation; never present a partial cached total.
        var fresh = client == null ? Unavailable(id, config) : await GetAsync(id, config, client, ct);
        var fallback = LocalPage(fresh, config, id, category, query, categoryMatch, page, pageSize);
        return fresh.ObservedAt == null || SnapshotCurrent(id, config, client, fresh) ? fallback
            : LocalPage(Unavailable(id, config), config, id, category, query, categoryMatch, page, pageSize);
    }

    internal async Task<(Observation Observation, bool Complete)> VisitAsync(string id, TorrentarrConfig config, ITorrentClient? client,
        Action<TorrentInfo> visit, CancellationToken ct)
    {
        var snapshot = client == null ? Unavailable(id, config, true) : await GetCoreAsync(id, config, client, true, ct);
        if (snapshot.ObservedAt == null) return (Observe(snapshot), false);
        if (snapshot.Generation == null || snapshot.Torrents.Count > 0)
        {
            foreach (var torrent in snapshot.Torrents) { ct.ThrowIfCancellationRequested(); visit(torrent); }
            return SnapshotCurrent(id, config, client, snapshot) ? (Observe(snapshot), true)
                : (new(null, "Client statistics source was retired during observation.", snapshot.ScanIntervalSeconds), false);
        }
        try
        {
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            using var bounded = new BoundedTimeout(db); db.Database.OpenConnection();
            using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            using var enlisted = db.Database.UseTransaction(transaction);
            var key = id.ToUpperInvariant(); var generation = snapshot.Generation;
            var record = db.Set<TorrentStatisticsRecord>().AsNoTracking().SingleOrDefault(row => row.Client == key && row.Generation == generation);
            if (record == null || ReadCount(record) is not int count || !ValidRows(db, key, generation, count)) throw new InvalidDataException("Incomplete statistics rows.");
            await foreach (var data in db.Set<TorrentStatisticsRow>().AsNoTracking().Where(row => row.Client == key && row.Generation == generation)
                .OrderBy(row => row.Ordinal).Select(row => row.Data).AsAsyncEnumerable().WithCancellation(ct))
                visit(JsonSerializer.Deserialize<TorrentInfo>(data, Json) ?? throw new InvalidDataException("Invalid statistics row."));
            return SnapshotCurrent(id, config, client, snapshot) ? (Observe(snapshot), true)
                : (new(null, "Client statistics source was retired during observation.", snapshot.ScanIntervalSeconds), false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            InvalidateGeneration(id, snapshot.Generation!);
            logger.LogDebug(ex, "Presentation row stream unavailable; will refresh.");
            return (new(null, "Client statistics snapshot could not be cached.", snapshot.ScanIntervalSeconds), false);
        }
    }

    public Task<Snapshot> GetAsync(string id, TorrentarrConfig config, ITorrentClient client, CancellationToken ct)
        => GetCoreAsync(id, config, client, false, ct);

    private async Task<Snapshot> GetCoreAsync(string id, TorrentarrConfig config, ITorrentClient client, bool metadataOnly, CancellationToken ct)
    {
        if (!IsEnabled(config, id)) return Unavailable(id, config, metadataOnly);
        var entry = _entries.GetOrAdd(id, _ => new());
        await entry.Gate.WaitAsync(ct);
        try
        {
            var settings = config.GetTorrentClient(id);
            if (settings == null || !IsEnabled(config, id)) return Unavailable(id, config, metadataOnly);
            var connection = QBittorrentConnectionManager.ConnectionFingerprint(settings);
            if (!HasCurrentConnection(config, id, connection)) return Unavailable(id, config, metadataOnly);
            var revision = config.Revision;
            var interval = settings.TorrentScanIntervalSeconds;
            var sameClient = ReferenceEquals(entry.Client, client);
            var previous = entry.Value?.Connection == connection && sameClient ? entry.Value : null;
            if (sameClient && entry.AttemptConnection == connection && entry.NextAttempt > DateTimeOffset.UtcNow
                && entry.Revision == revision && entry.Interval == interval)
            {
                var cached = previous == null ? null : Read(id, previous, metadataOnly);
                if (!HasCurrentConnection(config, id, connection)) return Unavailable(id, config, metadataOnly);
                if (client is RegisteredTorrentClient registered)
                {
                    try { registered.RequireCurrentInventory(); }
                    catch (RetiredTorrentClientException) { return Unavailable(id, config, metadataOnly); }
                }
                if (entry.StorageFailed)
                    return new(cached?.Torrents ?? [], cached?.ObservedAt, "Client statistics snapshot could not be cached.", interval) { Generation = cached?.Generation, SourceConnection = cached?.SourceConnection };
                if (cached != null && cached.ScanIntervalSeconds == interval) return cached;
            }
            Snapshot snapshot;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var torrents = await client.GetTorrentsAsync(cancellationToken: timeout.Token);
                if (!IsEnabled(config, id)) return Unavailable(id, config, metadataOnly);
                foreach (var torrent in torrents) torrent.QBitInstanceName = id;
                snapshot = new(torrents, DateTimeOffset.UtcNow, null, interval);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                var stale = previous == null ? null : Read(id, previous);
                snapshot = new(stale?.Torrents ?? [], stale?.ObservedAt, "Client statistics could not be refreshed.", interval);
            }
            ct.ThrowIfCancellationRequested();
            if (!Publish(id, config, entry, connection, revision, client, snapshot, previous)) return Unavailable(id, config, metadataOnly);
            return snapshot with { Generation = entry.StorageFailed ? null : entry.Value?.Generation, SourceConnection = connection };
        }
        finally
        {
            entry.Gate.Release();
            if (!IsEnabled(config, id)) _entries.TryRemove(new KeyValuePair<string, Entry>(id, entry));
        }
    }
}

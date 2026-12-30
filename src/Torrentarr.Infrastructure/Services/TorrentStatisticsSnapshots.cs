using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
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
    public sealed record Snapshot(IReadOnlyList<TorrentInfo> Torrents, DateTimeOffset? ObservedAt, string? Error, int ScanIntervalSeconds);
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
    public Snapshot Unavailable(string id, TorrentarrConfig config)
    {
        var settings = config.GetTorrentClient(id);
        var previous = settings != null && IsEnabled(config, id) ? CurrentSnapshot(id, settings, config) : null;
        return new(previous?.Torrents ?? [], previous?.ObservedAt, "Client is disconnected.", settings?.TorrentScanIntervalSeconds ?? 30);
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
                db.Database.SetCommandTimeout(1);
                var records = db.Set<TorrentStatisticsRecord>().AsNoTracking().Select(row => new { row.Client, row.Generation }).ToArray();
                var retired = records.Where(row => !IsEnabled(config, row.Client)
                    || _entries.GetValueOrDefault(row.Client)?.Value?.Generation != row.Generation).Select(row => row.Client).ToArray();
                if (retired.Length > 0) db.Set<TorrentStatisticsRecord>().Where(row => retired.Contains(row.Client)).ExecuteDelete();
                _prunedRevision = revision;
            }
            catch (Exception ex) { logger.LogDebug(ex, "Could not prune obsolete presentation snapshots; will retry."); }
        }
    }

    private static bool IsEnabled(TorrentarrConfig config, string id)
        => config.GetLatestTorrentClient(id) is { Disabled: false };

    private static bool HasCurrentConnection(TorrentarrConfig config, string id, string connection)
        => config.GetLatestTorrentClient(id) is { Disabled: false } latest
            && QBittorrentConnectionManager.ConnectionFingerprint(latest) == connection;

    private Snapshot? CurrentSnapshot(string id, TorrentClientInstanceConfig settings, TorrentarrConfig config)
    {
        var connection = QBittorrentConnectionManager.ConnectionFingerprint(settings);
        var value = _entries.GetValueOrDefault(id)?.Value;
        if (value is null || value.Connection != connection || !HasCurrentConnection(config, id, connection)) return null;
        var snapshot = Read(id, value);
        return HasCurrentConnection(config, id, connection) && ReferenceEquals(value, _entries.GetValueOrDefault(id)?.Value) ? snapshot : null;
    }

    private Snapshot? Read(string id, BoundSnapshot value)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            db.Database.SetCommandTimeout(1);
            var key = id.ToUpperInvariant();
            var record = db.Set<TorrentStatisticsRecord>().AsNoTracking().SingleOrDefault(row => row.Client == key && row.Generation == value.Generation);
            if (record == null || !SHA256.HashData(record.Data).AsSpan().SequenceEqual(record.Digest)) return null;
            var torrents = JsonSerializer.Deserialize<List<TorrentInfo>>(record.Data, Json);
            return torrents == null ? null : new(torrents, record.ObservedAt, record.Error, record.Interval);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Presentation snapshot unavailable; will refresh.");
            return null;
        }
    }

    // These are display fields only, never tracker credentials, storage paths or safety evidence.
    private static byte[] Serialize(IReadOnlyList<TorrentInfo> torrents) => JsonSerializer.SerializeToUtf8Bytes(torrents.Select(t => new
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
    }), Json);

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
                db.Database.SetCommandTimeout(1);
                var data = Serialize(snapshot.Torrents);
                var digest = SHA256.HashData(data);
                db.Database.ExecuteSqlInterpolated($"""
                    INSERT INTO torrentarr_statistics_cache (Client, Generation, ObservedAt, Error, Interval, Data, Digest)
                    VALUES ({id.ToUpperInvariant()}, {generation}, {snapshot.ObservedAt}, {snapshot.Error}, {snapshot.ScanIntervalSeconds}, {data}, {digest})
                    ON CONFLICT(Client) DO UPDATE SET Generation=excluded.Generation, ObservedAt=excluded.ObservedAt,
                        Error=excluded.Error, Interval=excluded.Interval, Data=excluded.Data, Digest=excluded.Digest
                    """);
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

    public async Task<Snapshot> GetAsync(string id, TorrentarrConfig config, ITorrentClient client, CancellationToken ct)
    {
        if (!IsEnabled(config, id)) return Unavailable(id, config);
        var entry = _entries.GetOrAdd(id, _ => new());
        await entry.Gate.WaitAsync(ct);
        try
        {
            var settings = config.GetTorrentClient(id);
            if (settings == null || !IsEnabled(config, id)) return Unavailable(id, config);
            var connection = QBittorrentConnectionManager.ConnectionFingerprint(settings);
            if (!HasCurrentConnection(config, id, connection)) return Unavailable(id, config);
            var revision = config.Revision;
            var interval = settings.TorrentScanIntervalSeconds;
            var sameClient = ReferenceEquals(entry.Client, client);
            var previous = entry.Value?.Connection == connection && sameClient ? entry.Value : null;
            if (sameClient && entry.AttemptConnection == connection && entry.NextAttempt > DateTimeOffset.UtcNow
                && entry.Revision == revision && entry.Interval == interval)
            {
                var cached = previous == null ? null : Read(id, previous);
                if (!HasCurrentConnection(config, id, connection)) return Unavailable(id, config);
                if (client is RegisteredTorrentClient registered)
                {
                    try { registered.RequireCurrentInventory(); }
                    catch (RetiredTorrentClientException) { return Unavailable(id, config); }
                }
                if (entry.StorageFailed)
                    return new(cached?.Torrents ?? [], cached?.ObservedAt, "Client statistics snapshot could not be cached.", interval);
                if (cached != null && cached.ScanIntervalSeconds == interval) return cached;
            }
            Snapshot snapshot;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var torrents = await client.GetTorrentsAsync(cancellationToken: timeout.Token);
                if (!IsEnabled(config, id)) return Unavailable(id, config);
                foreach (var torrent in torrents) torrent.QBitInstanceName = id;
                snapshot = new(torrents, DateTimeOffset.UtcNow, null, interval);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                var stale = previous == null ? null : Read(id, previous);
                snapshot = new(stale?.Torrents ?? [], stale?.ObservedAt, "Client statistics could not be refreshed.", interval);
            }
            ct.ThrowIfCancellationRequested();
            return Publish(id, config, entry, connection, revision, client, snapshot, previous) ? snapshot : Unavailable(id, config);
        }
        finally
        {
            entry.Gate.Release();
            if (!IsEnabled(config, id)) _entries.TryRemove(new KeyValuePair<string, Entry>(id, entry));
        }
    }
}

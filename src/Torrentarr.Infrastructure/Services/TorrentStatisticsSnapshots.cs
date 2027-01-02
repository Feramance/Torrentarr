using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Fresh native presentation observations, shared only while the same read is in flight.</summary>
public sealed class TorrentStatisticsSnapshots(ILogger<TorrentStatisticsSnapshots> logger)
{
    public sealed record Snapshot(IReadOnlyList<TorrentInfo> Torrents, DateTimeOffset? ObservedAt, string? Error, int ScanIntervalSeconds)
    {
        internal string? SourceConnection { get; init; }
    }

    public sealed record Observation(DateTimeOffset? ObservedAt, string? Error, int ScanIntervalSeconds);
    internal sealed record Page(IReadOnlyList<TorrentInfo> Torrents, int Total, int Index, Observation Observation);
    private sealed record ReadKey(string Instance, string Connection, long Revision, ITorrentClient Client);
    private readonly ConcurrentDictionary<ReadKey, Lazy<Task<Snapshot>>> _inFlight = new();

    public Snapshot Unavailable(string id, TorrentarrConfig config)
        => new([], null, "Client is disconnected.", config.GetTorrentClient(id)?.TorrentScanIntervalSeconds ?? 30);

    private static Observation Observe(Snapshot snapshot) => new(snapshot.ObservedAt, snapshot.Error, snapshot.ScanIntervalSeconds);

    private static bool Current(TorrentarrConfig config, string id, string connection, ITorrentClient client)
    {
        if (config.GetLatestTorrentClient(id) is not { Disabled: false } latest
            || QBittorrentConnectionManager.ConnectionFingerprint(latest) != connection) return false;
        if (client is RegisteredTorrentClient registered)
        {
            try { registered.RequireCurrentInventory(); }
            catch (RetiredTorrentClientException) { return false; }
        }
        return true;
    }

    public async Task<Snapshot> GetAsync(string id, TorrentarrConfig config, ITorrentClient client, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (config.GetTorrentClient(id) is not { Disabled: false } settings) return Unavailable(id, config);
        var connection = QBittorrentConnectionManager.ConnectionFingerprint(settings);
        if (!Current(config, id, connection, client)) return Unavailable(id, config);
        var key = new ReadKey(id.ToUpperInvariant(), connection, config.Revision, client);
        Lazy<Task<Snapshot>>? read = null;
        read = new Lazy<Task<Snapshot>>(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var torrents = await client.GetTorrentsAsync(cancellationToken: timeout.Token);
                if (!Current(config, id, connection, client)) return Unavailable(id, config);
                foreach (var torrent in torrents) torrent.QBitInstanceName = id;
                return new(torrents, DateTimeOffset.UtcNow, null, settings.TorrentScanIntervalSeconds) { SourceConnection = connection };
            }
            catch (Exception ex)
            {
                logger.LogDebug("Native statistics could not be refreshed for {Client}: {ErrorType}.", id, ex.GetType().Name);
                return new([], null, "Client statistics could not be refreshed.", settings.TorrentScanIntervalSeconds);
            }
            finally
            {
                // A completed inventory is never retained as a fallback or persisted.
                _inFlight.TryRemove(new KeyValuePair<ReadKey, Lazy<Task<Snapshot>>>(key, read!));
            }
        });
        var snapshot = await _inFlight.GetOrAdd(key, read).Value.WaitAsync(ct);
        return snapshot.ObservedAt == null || Current(config, id, connection, client)
            ? snapshot : Unavailable(id, config);
    }

    internal async Task<Page> GetPageAsync(string id, TorrentarrConfig config, ITorrentClient? client, string category, string query,
        bool categoryMatch, int page, int pageSize, CancellationToken ct)
    {
        var snapshot = client == null ? Unavailable(id, config) : await GetAsync(id, config, client, ct);
        if (snapshot.SourceConnection != null && client != null && !Current(config, id, snapshot.SourceConnection, client))
            snapshot = Unavailable(id, config);
        var matches = snapshot.Torrents.Where(torrent => CategoryRoutingHelper.ResolveProcessingCategory(config, torrent.Category, id) == category
            && (categoryMatch || Matches(query, torrent.Name, torrent.Tags)))
            .OrderBy(torrent => torrent.Name, StringComparer.OrdinalIgnoreCase).ThenBy(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase).ToList();
        var index = Math.Min(page, Math.Max(0, (matches.Count - 1) / pageSize));
        return new(matches.Skip(index * pageSize).Take(pageSize).ToArray(), matches.Count, index, Observe(snapshot));
    }

    internal async Task<(Observation Observation, bool Complete)> VisitAsync(string id, TorrentarrConfig config, ITorrentClient? client,
        Action<TorrentInfo> visit, CancellationToken ct)
    {
        var snapshot = client == null ? Unavailable(id, config) : await GetAsync(id, config, client, ct);
        if (snapshot.ObservedAt == null || client == null || snapshot.SourceConnection == null) return (Observe(snapshot), false);
        foreach (var torrent in snapshot.Torrents) { ct.ThrowIfCancellationRequested(); visit(torrent); }
        return Current(config, id, snapshot.SourceConnection, client) ? (Observe(snapshot), true)
            : (new(null, "Client statistics source was retired during observation.", snapshot.ScanIntervalSeconds), false);
    }

    private static bool Matches(string query, string? name, string? tags) => (name ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)
        || tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase)) == true;
}

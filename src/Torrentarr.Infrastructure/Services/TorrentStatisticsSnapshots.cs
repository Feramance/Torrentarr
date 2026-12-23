using System.Collections.Concurrent;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Complete client observations, refreshed at each client's configured scan cadence.</summary>
public sealed class TorrentStatisticsSnapshots
{
    public sealed record Snapshot(IReadOnlyList<TorrentInfo> Torrents, DateTimeOffset? ObservedAt, string? Error, int ScanIntervalSeconds);
    private sealed record Endpoint(string Type, string Host, int Port)
    {
        public static Endpoint From(TorrentClientInstanceConfig config) => new(config.Type, config.Host, config.Port);
    }
    private sealed record BoundSnapshot(Endpoint Endpoint, Snapshot Snapshot);
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1);
        public BoundSnapshot? Value;
        public DateTimeOffset NextAttempt;
        public long Revision = -1;
        public ITorrentClient? Client;
    }
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public sealed record Observation(DateTimeOffset? ObservedAt, string? Error, int ScanIntervalSeconds);
    public Snapshot Unavailable(string id, TorrentarrConfig config)
    {
        var settings = config.GetTorrentClient(id)!;
        var previous = CurrentSnapshot(id, settings);
        return new(previous?.Torrents ?? [], previous?.ObservedAt, "Client is disconnected.", settings.TorrentScanIntervalSeconds);
    }
    public Dictionary<string, Observation> Describe(TorrentarrConfig config, ITorrentClientRegistry registry)
        => config.GetAllTorrentClients().Where(pair => !pair.Value.Disabled && !string.IsNullOrWhiteSpace(pair.Value.Host) && pair.Value.Host != "CHANGE_ME")
            .ToDictionary(pair => pair.Key, pair =>
            {
                var snapshot = CurrentSnapshot(pair.Key, pair.Value);
                return new Observation(snapshot?.ObservedAt, registry.GetClient(pair.Key) == null ? "Client is disconnected." : snapshot?.Error,
                    pair.Value.TorrentScanIntervalSeconds);
            });

    private Snapshot? CurrentSnapshot(string id, TorrentClientInstanceConfig settings)
    {
        var value = _entries.GetValueOrDefault(id)?.Value;
        return value is not null && value.Endpoint == Endpoint.From(settings) ? value.Snapshot : null;
    }

    public async Task<Snapshot> GetAsync(string id, TorrentarrConfig config, ITorrentClient client, CancellationToken ct)
    {
        var entry = _entries.GetOrAdd(id, _ => new());
        await entry.Gate.WaitAsync(ct);
        try
        {
            var settings = config.GetTorrentClient(id)!;
            var endpoint = Endpoint.From(settings);
            var interval = settings.TorrentScanIntervalSeconds;
            if (entry.Value?.Endpoint == endpoint && entry.NextAttempt > DateTimeOffset.UtcNow && entry.Revision == config.Revision
                && entry.Value.Snapshot.ScanIntervalSeconds == interval && ReferenceEquals(entry.Client, client)) return entry.Value.Snapshot;
            var previous = entry.Value?.Endpoint == endpoint && ReferenceEquals(entry.Client, client) ? entry.Value.Snapshot : null;
            entry.Client = client;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var torrents = await client.GetTorrentsAsync(cancellationToken: timeout.Token);
                foreach (var torrent in torrents) torrent.QBitInstanceName = id;
                entry.Value = new(endpoint, new(torrents, DateTimeOffset.UtcNow, null, interval));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                entry.Value = new(endpoint, new(previous?.Torrents ?? [], previous?.ObservedAt,
                    "Client statistics could not be refreshed.", interval));
            }
            entry.Revision = config.Revision;
            entry.NextAttempt = DateTimeOffset.UtcNow.AddSeconds(interval);
            return entry.Value.Snapshot;
        }
        finally { entry.Gate.Release(); }
    }
}

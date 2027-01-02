using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

public sealed record FreeSpaceTorrent(string InstanceName, ITorrentClient Client, TorrentInfo Torrent, long ObservationStartedAt = 0);

public sealed class FreeSpaceInventory
{
    public List<FreeSpaceTorrent> Torrents { get; } = [];
    public HashSet<string> FailedClients { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, long> ObservedClients { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string?> ObservedEndpoints { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Complete => FailedClients.Count == 0;

    public static async Task<FreeSpaceInventory> ReadAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        ILogger logger, CancellationToken ct, TorrentarrDbContext? db = null, IReadOnlySet<string>? scope = null, IReadOnlySet<string>? targetHashes = null)
    {
        ct.ThrowIfCancellationRequested();
        var result = new FreeSpaceInventory();
        var clients = registry.GetAllClients();
        foreach (var (id, cfg) in config.GetAllTorrentClients())
            if ((scope == null || scope.Contains(id)) && !string.IsNullOrWhiteSpace(cfg.Host) && cfg.Host != "CHANGE_ME" && !cfg.Disabled && !clients.ContainsKey(id))
            {
                result.FailedClients.Add(id);
            }
        foreach (var (id, client) in clients)
        {
            if (scope != null && !scope.Contains(id) || config.GetTorrentClient(id) is not { Disabled: false }) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            ct.ThrowIfCancellationRequested();
            // One complete response avoids publishing a client's partially read categories.
            var observedAt = DateTime.UtcNow.Ticks;
            var revision = config.Revision;
            List<TorrentInfo> torrents;
            try
            {
                torrents = await client.GetTorrentsAsync(cancellationToken: timeout.Token)
                    ?? throw new IOException("Torrent inventory was not returned.");
                if (torrents.Any(t => t == null || string.IsNullOrWhiteSpace(t.Hash))
                    || torrents.Select(t => t.Hash).Distinct(StringComparer.OrdinalIgnoreCase).Count() != torrents.Count)
                    throw new IOException("Torrent inventory contains unidentifiable or duplicate entries.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var unexplainedCancellation = ex is OperationCanceledException && !timeout.IsCancellationRequested;
                if (unexplainedCancellation) throw;
                result.FailedClients.Add(id);
                logger.LogWarning(ex, "[{Instance}] FreeSpace: unable to enumerate torrents", id);
                continue;
            }
            try
            {
                if (db != null)
                    await AutomationInventoryObservation.ObserveAsync(db, config, id, null, torrents,
                        new DateTimeOffset(observedAt, TimeSpan.Zero).ToUnixTimeSeconds(), ct, logger, revision: revision, source: client);
            }
            catch (MutationNotDispatchedException)
            {
                result.FailedClients.Add(id);
                continue;
            }
            // The complete response was validated above; retain only the requested
            // identities when a long-running paired proof needs authoritative absence.
            foreach (var torrent in torrents)
            {
                if (targetHashes != null && !targetHashes.Contains(torrent.Hash)) continue;
                torrent.QBitInstanceName = id;
                result.Torrents.Add(new(id, client, torrent, observedAt));
            }
            result.ObservedClients[id] = observedAt;
            result.ObservedEndpoints[id] = (client as RegisteredTorrentClient)?.EndpointBinding ?? torrents.FirstOrDefault()?.EndpointBinding;
        }
        if (!result.Complete) logger.LogWarning("FreeSpace: incomplete download inventory for {Clients}; allocating only for reachable clients", string.Join(", ", result.FailedClients));
        return result;
    }

}

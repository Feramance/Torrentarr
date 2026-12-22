using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public sealed record FreeSpaceTorrent(string InstanceName, ITorrentClient Client, TorrentInfo Torrent, long ObservationStartedAt = 0);

public sealed class FreeSpaceInventory
{
    public List<FreeSpaceTorrent> Torrents { get; } = [];
    public HashSet<string> FailedClients { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, long> ObservedClients { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string?> ObservedEndpoints { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Complete => FailedClients.Count == 0;

    public static async Task PauseAndRollbackMarkerAsync(ITorrentClient client, string hash, Func<Task> clearMarker, CancellationToken ct)
    {
        using var observation = FailureObservation.Begin();
        if (await client.PauseTorrentAsync(hash, ct)) return;
        var cause = observation.Failure?.Summary ?? "No response evidence was supplied.";
        try { await clearMarker(); }
        catch (Exception ex) { throw new IOException("Free-space pause was unconfirmed and marker rollback failed. " + cause, ex); }
        throw new IOException("Torrent client did not confirm free-space pause; pause marker rolled back. " + cause);
    }

    public static async Task ResumeAndClearMarkerAsync(ITorrentClient client, string hash, Func<Task> clearMarker, CancellationToken ct)
    {
        using var observation = FailureObservation.Begin();
        if (!await client.ResumeTorrentAsync(hash, ct))
            throw new IOException("Torrent client did not confirm free-space resume. " + observation.Failure?.Summary);
        await clearMarker();
    }

    public static async Task<FreeSpaceInventory> ReadAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        ILogger logger, CancellationToken ct, TorrentarrDbContext? db = null)
    {
        ct.ThrowIfCancellationRequested();
        var result = new FreeSpaceInventory();
        var clients = registry.GetAllClients();
        foreach (var (id, cfg) in config.GetAllTorrentClients())
            if (!string.IsNullOrWhiteSpace(cfg.Host) && cfg.Host != "CHANGE_ME" && !cfg.Disabled && !clients.ContainsKey(id))
            {
                result.FailedClients.Add(id);
                if (db != null)
                    await AutomationInventoryObservation.RecordFailureAsync(db, id, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct, logger);
            }
        foreach (var (id, client) in clients)
        {
            if (config.GetTorrentClient(id) is not { Disabled: false }) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            ct.ThrowIfCancellationRequested();
            // One complete response avoids publishing a client's partially read categories.
            var observedAt = DateTime.UtcNow.Ticks;
            List<TorrentInfo> torrents;
            try
            {
                torrents = await client.GetTorrentsAsync(cancellationToken: timeout.Token)
                    ?? throw new IOException("Torrent inventory was not returned.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var unexplainedCancellation = ex is OperationCanceledException && !timeout.IsCancellationRequested;
                if (db != null)
                    await AutomationInventoryObservation.RecordFailureAsync(db, id, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct, logger);
                if (unexplainedCancellation) throw;
                result.FailedClients.Add(id);
                logger.LogWarning(ex, "[{Instance}] FreeSpace: unable to enumerate torrents", id);
                continue;
            }
            if (db != null)
                await AutomationInventoryObservation.ObserveAsync(db, id, null, torrents, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct, logger);
            foreach (var torrent in torrents) torrent.QBitInstanceName = id;
            result.Torrents.AddRange(torrents.Select(t => new FreeSpaceTorrent(id, client, t, observedAt)));
            result.ObservedClients[id] = observedAt;
            result.ObservedEndpoints[id] = (client as RegisteredTorrentClient)?.EndpointBinding ?? torrents.FirstOrDefault()?.EndpointBinding;
        }
        if (!result.Complete) logger.LogWarning("FreeSpace: incomplete download inventory for {Clients}; allocating only for reachable clients", string.Join(", ", result.FailedClients));
        return result;
    }

}

using Microsoft.Extensions.Logging;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

internal static class TorrentClientLookup
{
    public static async Task<TorrentInfo?> FindAsync(ITorrentClientRegistry registry, string hash, string? instanceId, ILogger logger, CancellationToken ct)
        => (await FindObservedAsync(registry, hash, instanceId, logger, ct)).Torrent;

    internal static async Task<(TorrentInfo? Torrent, ITorrentClient? Source)> FindObservedAsync(ITorrentClientRegistry registry,
        string hash, string? instanceId, ILogger logger, CancellationToken ct, bool deferRetired = false, TimeProvider? clock = null)
    {
        TorrentInfo? result = null;
        ITorrentClient? source = null;
        var incomplete = false;
        var retired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, ITorrentClient> clients;
        if (instanceId == null) clients = registry.GetAllClients();
        else
            clients = registry.GetClient(instanceId) is { } named
                ? new Dictionary<string, ITorrentClient> { [instanceId] = named }
                : new Dictionary<string, ITorrentClient>();
        foreach (var (id, client) in clients)
        {
            ct.ThrowIfCancellationRequested();
            List<TorrentInfo> torrents;
            var started = (clock ?? TimeProvider.System).GetUtcNow();
            try { torrents = await client.GetTorrentsAsync(cancellationToken: ct); }
            catch (RetiredTorrentClientException) when (deferRetired)
            {
                ct.ThrowIfCancellationRequested();
                retired.Add(id);
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Unable to read torrent client {Instance}", id);
                incomplete = true;
                continue;
            }
            if (client is RegisteredTorrentClient && !ReferenceEquals(registry.GetClient(id), client))
            {
                if (deferRetired) retired.Add(id);
                else incomplete = true;
                continue;
            }
            var found = torrents.FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
            if (found == null) continue;
            if (result != null) throw new InvalidOperationException("Torrent hash belongs to multiple clients; specify an instance.");
            found.ClientInstanceId = id;
            found.NativeObservationStartedAt = started;
            result = found;
            source = client;
        }
        if (instanceId == null && incomplete)
            throw new HttpRequestException("Torrent lookup is incomplete; specify a reachable instance.");
        if (retired.Count > 0) throw new TorrentProcessingDeferredException(retired);
        return (result, source);
    }
}

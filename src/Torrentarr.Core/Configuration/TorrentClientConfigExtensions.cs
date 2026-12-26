namespace Torrentarr.Core.Configuration;

public static class TorrentClientConfigExtensions
{
    public static IReadOnlyDictionary<string, TorrentClientInstanceConfig> GetAllTorrentClients(this TorrentarrConfig config)
    {
        var result = new Dictionary<string, TorrentClientInstanceConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, client) in config.TorrentClients)
            result[id] = client;
        return result;
    }

    public static TorrentClientInstanceConfig? GetTorrentClient(this TorrentarrConfig config, string instanceId)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        var clients = config.TorrentClients;
        if (clients.Comparer.Equals(StringComparer.OrdinalIgnoreCase))
            return clients.GetValueOrDefault(instanceId);
        // Programmatic configs need the same lookup semantics, even before validation.
        TorrentClientInstanceConfig? result = null;
        foreach (var (id, client) in clients)
            if (id.Equals(instanceId, StringComparison.OrdinalIgnoreCase)) result = client;
        return result;
    }
}

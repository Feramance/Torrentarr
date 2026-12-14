using Tomlyn.Model;

namespace Torrentarr.Core.Configuration;

/// <summary>Enable tracker recovery without changing maintenance policy.</summary>
public static class TrackerRecoveryMigration
{
    public static bool Migrate(TomlTable root)
    {
        var clients = root.Where(p => p.Key.Equals("qBit", StringComparison.OrdinalIgnoreCase)
            || p.Key.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value).OfType<TomlTable>().ToList();
        if (root.TryGetValue("TorrentClient", out var value) && value is TomlTable instances)
            clients.AddRange(instances.Values.OfType<TomlTable>());
        var changed = false;
        foreach (var client in clients)
        {
            changed |= client.TryAdd("TrackerRecoveryEnabled", true);
            if (client.TryGetValue("Maintenance", out var maintenanceValue) && maintenanceValue is TomlTable maintenance
                && maintenance.TryGetValue("Unregistered", out var unregisteredValue) && unregisteredValue is TomlTable unregistered
                && unregistered.TryGetValue("Messages", out var configuredMessages) && configuredMessages is TomlArray messages
                && messages.OfType<string>().Count() == messages.Count
                && messages.Cast<string>().SequenceEqual(new[] { "unregistered torrent", "torrent not registered", "torrent not found", "torrent not authorized" }))
            {
                foreach (var message in new UnregisteredMaintenanceConfig().Messages.Skip(4)) messages.Add(message);
                changed = true;
            }
        }
        return changed;
    }

}

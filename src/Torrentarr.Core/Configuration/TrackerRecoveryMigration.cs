using Tomlyn.Model;
using Torrentarr.Core.Models;

namespace Torrentarr.Core.Configuration;

/// <summary>Enable tracker recovery without activating unrelated maintenance operations.</summary>
public static class TrackerRecoveryMigration
{
    public static readonly Version SchemaVersion = new(7, 0, 2);

    public static bool Migrate(TomlTable root)
    {
        var clients = root.Where(p => p.Key.Equals("qBit", StringComparison.OrdinalIgnoreCase)
            || p.Key.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value).OfType<TomlTable>().ToList();
        if (root.TryGetValue("TorrentClient", out var value) && value is TomlTable instances)
            clients.AddRange(instances.Values.OfType<TomlTable>());
        foreach (var client in clients)
        {
            client.TryAdd("TrackerRecoveryEnabled", true);
            var maintenance = Table(client, "Maintenance");
            var policies = Table(maintenance, "Operations");
            if (!maintenance.TryGetValue("Enabled", out var enabled) || enabled is not true)
                foreach (var operation in Enum.GetValues<MaintenanceOperation>().Where(op => op != MaintenanceOperation.UnregisteredCleanup))
                    Table(policies, operation.ToString())["Enabled"] = false;
            maintenance["Enabled"] = true;
            var unregistered = Table(maintenance, "Unregistered");
            unregistered["Enabled"] = true;
            if (unregistered.TryGetValue("Messages", out var configuredMessages) && configuredMessages is TomlArray messages
                && messages.Cast<string>().SequenceEqual(new[] { "unregistered torrent", "torrent not registered", "torrent not found", "torrent not authorized" }))
                foreach (var message in new UnregisteredMaintenanceConfig().Messages.Skip(4)) messages.Add(message);
            var cleanup = Table(policies, nameof(MaintenanceOperation.UnregisteredCleanup));
            cleanup["Enabled"] = true;
            cleanup["ExecutionMode"] = "automatic";
            cleanup["Scope"] = "all";
        }
        return clients.Count > 0;
    }

    private static TomlTable Table(TomlTable parent, string key)
    {
        if (!parent.TryGetValue(key, out var value)) { var table = new TomlTable(); parent[key] = table; return table; }
        return value as TomlTable ?? throw new InvalidDataException($"{key} must be a table.");
    }
}

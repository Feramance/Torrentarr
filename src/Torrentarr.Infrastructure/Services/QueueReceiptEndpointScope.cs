using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

// A config fingerprint is not the native endpoint binding. Only two positively
// known native bindings establish distinct action scopes.
internal static class QueueReceiptEndpointScope
{
    internal static bool Known(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    internal static bool Different(string? saved, TorrentInfo torrent) => Known(saved) && Known(torrent.EndpointBinding)
        && !string.Equals(saved, torrent.EndpointBinding, StringComparison.OrdinalIgnoreCase);

    internal static string Key(TorrentInfo torrent, string kind) => MaintenancePersistence.Key(torrent.ClientInstanceId,
        torrent.Hash, Known(torrent.EndpointBinding) ? "endpoint:" + torrent.EndpointBinding + "|" + kind : kind);

    internal static string LegacyKey(TorrentInfo torrent, string kind) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, kind);

    internal static string ScopedPrefix(TorrentInfo torrent) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "endpoint:");

    internal static bool KeyMatches(string key, string? saved)
    {
        var segments = key.Split('|');
        return segments.Length == 3 || segments.Length == 4 && Known(saved)
            && segments[2] == "endpoint:" + saved;
    }

    internal static bool AppliesToCurrent(string? saved, TorrentInfo torrent) =>
        saved == null || Known(saved) && Known(torrent.EndpointBinding)
            && string.Equals(saved, torrent.EndpointBinding, StringComparison.OrdinalIgnoreCase);
}

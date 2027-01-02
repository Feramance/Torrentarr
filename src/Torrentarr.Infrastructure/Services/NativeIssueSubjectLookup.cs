using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

// Native display data is retrieved only for requested issue subjects, never persisted.
public sealed class NativeIssueSubjectLookup(TorrentarrConfig config, ITorrentClientRegistry registry)
{
    internal async Task<TorrentSubjectDisplay?> GetAsync(string client, string hash, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || hash.Length is not (40 or 64) || !hash.All(Uri.IsHexDigit)
            || config.GetLatestTorrentClient(client) is not { Disabled: false }
            || registry.GetClient(client) is not { } native) return null;
        var revision = config.LatestRevision;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var torrent = await native.GetTorrentAsync(hash, timeout.Token);
            if (torrent == null || !string.Equals(hash, torrent.Hash, StringComparison.OrdinalIgnoreCase)
                || revision != config.LatestRevision || !ReferenceEquals(native, registry.GetClient(client))) return null;
            if (native is RegisteredTorrentClient registered) registered.RequireCurrentInventory();
            return new(client, hash, DiagnosticText.Safe(torrent.Name), DiagnosticText.Safe(torrent.Category));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
}

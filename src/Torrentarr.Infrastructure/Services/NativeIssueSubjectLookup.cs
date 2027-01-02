using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

// Native display data is retrieved only for observed incidents, never as an inventory mirror.
public sealed class NativeIssueSubjectLookup(TorrentarrConfig config, ITorrentClientRegistry registry)
{
    internal async Task<(TorrentSubjectDisplay? Display, bool ClientUnavailable)> GetAsync(string client, string hash, CancellationToken ct)
    {
        if (hash.Length is not (40 or 64) || !hash.All(Uri.IsHexDigit)) return (null, false);
        if (ct.IsCancellationRequested || config.GetLatestTorrentClient(client) is not { Disabled: false }
            || registry.GetClient(client) is not { } native) return (null, true);
        var revision = config.LatestRevision;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var torrent = await native.GetTorrentAsync(hash, timeout.Token);
            if (revision != config.LatestRevision || !ReferenceEquals(native, registry.GetClient(client))) return (null, true);
            if (native is RegisteredTorrentClient registered) registered.RequireCurrentInventory();
            if (torrent == null || torrent.AddedOn <= 0 || !string.Equals(hash, torrent.Hash, StringComparison.OrdinalIgnoreCase)) return (null, false);
            return (new(client, hash, DiagnosticText.Safe(torrent.Name), DiagnosticText.Safe(torrent.Category), torrent.AddedOn, torrent.EndpointBinding), false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return (null, true); }
    }
    internal static bool MatchesIncarnation(TorrentSubjectDisplay? observed, TorrentSubjectDisplay? expected)
        => observed?.NativeAddedOn is > 0 && observed.NativeEndpointBinding != null
            && expected != null && observed.Matches(expected.ClientInstance, expected.Hash)
            && observed.NativeAddedOn == expected.NativeAddedOn && observed.NativeEndpointBinding == expected.NativeEndpointBinding;
}

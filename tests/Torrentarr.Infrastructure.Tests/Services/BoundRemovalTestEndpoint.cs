using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;

namespace Torrentarr.Infrastructure.Tests.Services;

// A real registered endpoint identity with fully disposable in-memory transport.
// These tests exercise removal admission, not an unbound legacy mock or a live client.
internal sealed class BoundRemovalTestEndpoint(ITorrentClient transport, string host, string instanceId)
    : QBittorrentClient(host, 8080, "fixture", "fixture", instanceId: instanceId), ITorrentClient
{
    public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null, CancellationToken cancellationToken = default)
        => transport.GetTorrentsAsync(category, sort, cancellationToken);

    public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
        => transport.GetTorrentAsync(hash, ct);

    public override async Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
        => (await transport.GetTorrentFilesAsync(hash, ct)).Select(file => new TorrentFile
        { Index = file.Index, Name = file.Name, Size = file.Size, Progress = file.Progress, Priority = file.Priority }).ToList();

    Task<bool> ITorrentClient.DeleteTorrentsAsync(List<string> hashes, bool deleteFiles, CancellationToken ct)
        => transport.DeleteTorrentsAsync(hashes, deleteFiles, ct);

    Task<NativeFileStorageLayout?> ITorrentClient.GetNativeFileStorageLayoutAsync(CancellationToken ct)
        => Task.FromResult<NativeFileStorageLayout?>(new(NativeUnwantedFolderMode.Direct, false, "/downloads"));
}

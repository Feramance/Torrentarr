using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;

namespace Torrentarr.Core.Interfaces;

public enum TorrentClientConnectionFailureKind
{
    Unknown,
    AuthenticationRejected,
    Transient
}

public interface ITorrentClient
{
    TorrentClientIdentity Identity { get; }
    TorrentClientCapabilities Capabilities { get; }
    string? LastConnectionFailure { get; }
    TorrentClientConnectionFailureKind LastConnectionFailureKind => TorrentClientConnectionFailureKind.Unknown;

    Task<bool> LoginAsync(CancellationToken ct = default);
    Task<string> GetVersionAsync(CancellationToken ct = default);
    Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null, CancellationToken cancellationToken = default);
    async Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
        => (await GetTorrentsAsync(cancellationToken: ct)).FirstOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
    Task<bool> AddTorrentAsync(string url, string? category = null, string? savePath = null, CancellationToken ct = default);
    /// <summary>Returns false for a definite rejection; throws when the remote removal outcome is uncertain.</summary>
    Task<bool> DeleteTorrentsAsync(List<string> hashes, bool deleteFiles = false, CancellationToken ct = default);
    Task<bool> PauseTorrentsAsync(List<string> hashes, CancellationToken ct = default);
    Task<bool> ResumeTorrentsAsync(List<string> hashes, CancellationToken ct = default);
    Task<bool> PauseTorrentAsync(string hash, CancellationToken ct = default);
    Task<bool> ResumeTorrentAsync(string hash, CancellationToken ct = default);
    Task<bool> SetCategoryAsync(List<string> hashes, string category, CancellationToken ct = default);
    Task<Dictionary<string, TorrentClientCategory>> GetCategoriesAsync(CancellationToken ct = default);
    Task<bool> AddTagsAsync(List<string> hashes, List<string> tags, CancellationToken ct = default);
    Task<bool> RemoveTagsAsync(List<string> hashes, List<string> tags, CancellationToken ct = default);
    Task<bool> CreateTagsAsync(List<string> tags, CancellationToken ct = default);
    Task<bool> DeleteTagsAsync(List<string> tags, CancellationToken ct = default) => Task.FromResult(false);
    Task<List<string>> GetTagsAsync(CancellationToken ct = default);
    Task<List<TorrentTracker>> GetTorrentTrackersAsync(string hash, CancellationToken ct = default);
    Task<TorrentPropertiesRecord?> GetTorrentPropertiesAsync(string hash, CancellationToken ct = default);
    Task<List<TorrentFileRecord>> GetTorrentFilesAsync(string hash, CancellationToken ct = default);
    Task<TorrentPieceEvidence?> GetTorrentPieceEvidenceAsync(string hash, CancellationToken ct = default) => Task.FromResult<TorrentPieceEvidence?>(null);
    Task<bool> ReannounceTorrentsAsync(List<string> hashes, CancellationToken ct = default) => Task.FromResult(false);
    Task<bool> RecheckTorrentsAsync(List<string> hashes, CancellationToken ct = default);
    Task<bool> SetShareLimitsAsync(string hash, double ratioLimit, long seedingTimeLimit, CancellationToken ct = default);
    Task<bool> SetShareLimitsAsync(string hash, double ratioLimit, long seedingTimeLimit, long inactiveSeedingTimeLimit, CancellationToken ct = default) => Task.FromResult(false);
    // Adapters must bind the mutation to a fresh observation of this exact torrent.
    Task<bool> SetShareLimitsAsync(TorrentInfo expected, double ratioLimit, long seedingTimeLimit, long? inactiveSeedingTimeLimit, CancellationToken ct = default)
        => Task.FromResult(false);
    Task<bool> SetDownloadLimitAsync(string hash, long limit, CancellationToken ct = default);
    Task<bool> SetUploadLimitAsync(string hash, long limit, CancellationToken ct = default);
    Task<bool> SetSuperSeedingAsync(string hash, bool enabled, CancellationToken ct = default);
    Task<bool> SetAutomaticManagementAsync(List<string> hashes, bool enabled, CancellationToken ct = default);
    Task<bool> SetTopPriorityAsync(string hash, CancellationToken ct = default);
    Task<bool> AddTrackersAsync(string hash, List<string> urls, CancellationToken ct = default);
    Task<bool> RemoveTrackersAsync(string hash, List<string> urls, CancellationToken ct = default);
    Task<bool> SetFilePriorityAsync(string hash, int[] fileIds, int priority, CancellationToken ct = default);
    Task<bool> CreateCategoryAsync(string name, string? savePath = null, CancellationToken ct = default);
    Task<bool> EditCategoryAsync(string name, string savePath, CancellationToken ct = default);
    Task<bool> DeleteCategoryAsync(string name, CancellationToken ct = default);
    Task<TorrentTransferRecord?> GetTransferInfoAsync(CancellationToken ct = default);
    Task<NativeFileStorageLayout?> GetNativeFileStorageLayoutAsync(CancellationToken ct = default) => Task.FromResult<NativeFileStorageLayout?>(null);
    Task<NativeShareLimits?> GetGlobalShareLimitsAsync(CancellationToken ct = default) => Task.FromResult<NativeShareLimits?>(null);
    Task<bool?> GetAlternateSpeedLimitsStateAsync(CancellationToken ct = default) => Task.FromResult<bool?>(null);
    Task<IReadOnlyDictionary<string, byte[]>> ExportResumeDataAsync(string hash, CancellationToken ct = default);
}

public interface ITorrentClientFactory
{
    string Type { get; }
    ITorrentClient Create(string instanceId, TorrentClientInstanceConfig config);
}

public interface ITorrentClientRegistry
{
    Task<bool> InitializeAsync(string name, TorrentClientInstanceConfig config, CancellationToken ct = default);
    Task<int> EnsureAllConnectedAsync(IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>> instances, CancellationToken ct = default);
    ITorrentClient? GetClient(string instanceId);
    IReadOnlyDictionary<string, ITorrentClient> GetAllClients();
    Task<int> ReconcileAsync(IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>> instances, bool connect = true, CancellationToken ct = default);
    bool IsConnected();
    bool IsConnected(string instanceId);
}

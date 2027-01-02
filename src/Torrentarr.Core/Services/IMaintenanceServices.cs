using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;

namespace Torrentarr.Core.Services;

public interface IPathMappingService
{
    PathMappingResult Resolve(string clientPath, IReadOnlyList<PathMappingConfig> mappings);
    string? ValidateLocalPath(string path, string root, bool requireFile = false);
    string? MapToLocal(string clientPath, IReadOnlyList<PathMappingConfig> mappings);
    IReadOnlyList<string> Validate(IReadOnlyList<PathMappingConfig> mappings);
    bool IsSafeDescendant(string candidate, string root);
}

public interface ITorrentInventoryService
{
    Task<TorrentInventory> CollectAsync(IReadOnlyDictionary<string, InventoryRequirements> requirements, CancellationToken ct = default, string? candidateHash = null);
    Task<TorrentInventory> BuildAsync(IEnumerable<string>? instanceIds = null, CancellationToken ct = default);
}

public interface IHardlinkInspector
{
    Task<int?> GetLinkCountAsync(string path, CancellationToken ct = default);
    Task<HardlinkRootInspection> InspectLibraryRootsAsync(IReadOnlyList<string> files, IReadOnlyList<string> roots,
        IReadOnlyList<string> ignored, int budget, CancellationToken ct = default)
        => Task.FromResult(new HardlinkRootInspection(files.Distinct().ToDictionary(path => path, _ => (bool?)null),
            "Root-aware filesystem identity is unsupported by this inspector."));
}

public sealed record HardlinkRootInspection(IReadOnlyDictionary<string, bool?> LibraryLinks, string Evidence, int InspectedEntries = 0);

public interface ISafeDeletionService
{
    Task<bool> DeleteVerifiedUnsharedFileAsync(TorrentInfo expected, TorrentFileRecord expectedFile, string path, CancellationToken ct = default) => Task.FromResult(false);
    Task<SafeDeletionResult> RemoveTorrentAsync(string clientInstanceId, string hash, bool removeContent, CancellationToken ct = default);
    Task<SafeDeletionResult> RemovePostImportTorrentAsync(TorrentInfo inspected, Func<CancellationToken, Task<bool>> verifyContent,
        Func<string, bool> verifySourceVersion, Func<bool> verifyAllVersions, CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Content-scan-aware removal is unsupported by this deletion service."));
    Task<SafeDeletionResult> RemoveRejectedContentTorrentAsync(TorrentInfo inspected, Func<CancellationToken, Task<bool>> verifyContent,
        Func<string, bool> verifySourceVersion, Func<bool> verifyAllVersions, Func<CancellationToken, Task<bool>> verifyImportInactive, CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Content-scan-aware rejection is unsupported by this deletion service."));
    /// <summary>Keep the original removal trigger across final HnR and content-safety checks.</summary>
    Task<SafeDeletionResult> RemoveTorrentForIntentAsync(string clientInstanceId, string hash, bool removeContent,
        TorrentRemovalIntent intent, CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Intent-aware removal is unsupported by this deletion service."));
    Task<SafeDeletionResult> RemoveObservedTorrentAsync(TorrentInfo expected, TorrentRemovalIntent intent, CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Observed removal is unsupported by this deletion service."));
    Task<SafeDeletionResult> RemoveRejectedAllowlistTorrentAsync(TorrentInfo expected, Func<CancellationToken, Task<bool?>> verify,
        CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Allowlist-aware removal is unsupported by this deletion service."));
    Task<SafeDeletionResult> RemoveConfiguredQueueRejectionAsync(TorrentInfo expected, Func<CancellationToken, Task<bool>> verify,
        CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Journaled Arr queue rejection removal is unsupported."));
    Task<SafeDeletionResult> RemoveOrphanedCompletedTorrentAsync(TorrentInfo expected, Func<CancellationToken, Task<bool>> verify,
        CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Verified orphan retirement is unsupported."));
    Task<SafeDeletionResult> RemoveSlowTorrentAsync(TorrentInfo expected, int maxEta, CancellationToken ct = default, bool respectAlternateSpeedLimits = false)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Slow-download removal is unsupported by this deletion service."));
    Task<SafeDeletionResult> RemoveUnimportedTorrentAsync(TorrentInfo expected, TorrentRemovalIntent intent, CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Removal before import confirmation is unsupported by this deletion service."));
    Task<SafeDeletionResult> RemoveMaintenanceTorrentAsync(string clientInstanceId, string hash, bool removeContent, TorrentInventory inventory, CancellationToken ct = default, string? reviewedRecoveryEscalation = null);
    Task<SafeDeletionResult> RemoveDuplicateTorrentAsync(TorrentInventoryItem candidate, TorrentInventoryItem survivor,
        TorrentInventory inventory, CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Duplicate record removal is unsupported by this deletion service.", Deferred: true));
    Task<SafeDeletionResult> RemoveUnregisteredTorrentAsync(string clientInstanceId, string hash, TorrentInventory inventory, string trackerKey, CancellationToken ct = default)
        => Task.FromResult(new SafeDeletionResult(false, true, 0, "Registration cleanup is unsupported by this deletion service."));
    Task<SafeDeletionResult> QuarantineFileAsync(string clientInstanceId, string localPath, CancellationToken ct = default, string? reviewedIdentity = null);
    Task<SafeDeletionResult> DeleteOrphanFileAsync(string clientInstanceId, string localPath, TorrentInventory? inventory, CancellationToken ct = default, string? reviewedIdentity = null);
    Task<SafeDeletionResult> DeleteEmptyOrphanDirectoryAsync(string clientInstanceId, string localPath, TorrentInventory? inventory, CancellationToken ct = default, string? reviewedIdentity = null);
    IReadOnlyList<string> GetRecoveryPaths() => [];
    IReadOnlyList<RecycleEntry> InspectRecycleEntries(string clientInstanceId) => [];
    IReadOnlyList<RecycleFileSnapshot> InspectRecycleFiles(RecycleEntry entry) => [];
    Task<long> PurgeRecycleEntryAsync(string clientInstanceId, string key, IReadOnlyList<RecycleFileSnapshot> files, CancellationToken ct = default,
        Action<long>? fileDeleted = null, IReadOnlyDictionary<string, string>? reviewedDirectories = null) => throw new NotSupportedException();
    void RegisterLegacyRecycleEntry(string clientInstanceId, string path) => throw new NotSupportedException();
}

public sealed record SafeDeletionResult(bool Success, bool ContentPreserved, long BytesMoved, string? Error = null, bool Deferred = false)
{
    public RemovalDecision? RemovalDecision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public bool NativeDeletionFailed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public bool ExecutionFailed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public bool VerificationIncomplete { get; init; }
}

public interface IMaintenanceCoordinator
{
    MaintenanceStatus GetStatus();
    Task<MaintenanceStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(GetStatus());
    Task<MaintenancePlan> PreviewAsync(MaintenancePreviewRequest request, CancellationToken ct = default);
    Task<MaintenanceRunSummary> ApplyAsync(string planId, CancellationToken ct = default);
    Task<MaintenanceRunSummary> ApplyOnceAsync(string planId, CancellationToken ct = default);
    Task<MaintenanceRunSummary> RunAsync(IEnumerable<string>? instanceIds = null, string trigger = "manual", CancellationToken ct = default, IEnumerable<MaintenanceOperation>? operations = null);
    void Cancel();
    bool Cancel(string runId) => false;
    IReadOnlyList<MaintenanceRunSummary> GetHistory(int limit = 50);
}

public sealed record PathMappingResult(string? LocalPath, string? Code = null, string? Error = null, string? LocalRoot = null);

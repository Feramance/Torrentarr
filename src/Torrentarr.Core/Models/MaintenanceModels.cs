using System.Text.Json.Serialization;

namespace Torrentarr.Core.Models;

public enum MaintenanceOperation
{
    OrphanScan,
    HardlinkAudit,
    UnregisteredCleanup,
    CategoryReconcile,
    AutomaticManagement,
    PrivateTagging,
    TrackerErrorTagging,
    RepairPaused,
    ErrorRecovery = 10,
    RecycleRetention = 9, // 8 is retired; persisted history must keep its original meaning.
    DuplicateTorrentCleanup = 11
}

public enum MaintenanceActionKind
{
    QuarantineFile,
    AddTag,
    RemoveTag,
    SetCategory,
    SetAutomaticManagement,
    Recheck,
    Resume,
    // Retired action IDs stay unused for persisted-history compatibility.
    RecycleContent = 9,
    RegisterRecycleEntry = 14,
    DeleteContent = 15,
    DeleteOrphanFile = 16,
    DeleteEmptyOrphanDirectory = 17,
    ParkTorrent = 18,
    RemoveUnregisteredEntry = 19,
    DeleteExpiredRecycleItem = 13,
    RemoveDuplicateEntry = 20
}

public sealed class MaintenanceAction
{
    [Newtonsoft.Json.JsonIgnore]
    [JsonIgnore]
    public string? ReviewedOrphanIdentity { get; init; }
    [Newtonsoft.Json.JsonIgnore, JsonIgnore]
    public IReadOnlyList<RecycleFileSnapshot> ReviewedRecycleFiles { get; init; } = [];
    [Newtonsoft.Json.JsonIgnore, JsonIgnore]
    public IReadOnlyDictionary<string, string>? ReviewedRecycleDirectories { get; init; }
    [Newtonsoft.Json.JsonIgnore, JsonIgnore]
    public (long AddedOn, string? EndpointBinding, string Category)? ReviewedTorrentTarget { get; set; }
    [Newtonsoft.Json.JsonIgnore, JsonIgnore]
    public string? ReviewedRecoveryEscalation { get; init; }
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public MaintenanceActionKind Kind { get; init; }
    public MaintenanceOperation Operation { get; set; }
    public string ClientInstanceId { get; init; } = "";
    public string? TorrentHash { get; init; }
    public string? TorrentName { get; init; }
    public string? Path { get; init; }
    public long Bytes { get; init; }
    public string Reason { get; init; } = "";
    public Dictionary<string, string> Arguments { get; init; } = new();
    public List<string> RequiredCapabilities { get; init; } = new();
    public bool Destructive { get; init; }
    public string? BlockedReason { get; set; }
}

public sealed class MaintenancePlan
{
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, (string? Original, string Position)> InspectionCursors { get; init; } = new();
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public List<HardlinkPreviewObservation> HardlinkObservations { get; } = [];
    public bool IsDraft { get; init; }
    public string PlanId { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; init; }
    public string ConfigurationFingerprint { get; init; } = "";
    public List<string> ClientInstanceIds { get; init; } = new();
    public List<MaintenanceOperation> Operations { get; init; } = new();
    public List<MaintenanceAction> Actions { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public List<string> CriticalErrors { get; init; } = new();
    public List<MaintenanceDiagnostic> Diagnostics { get; init; } = new();
    public List<MaintenanceOperationResult> OperationResults { get; init; } = new();
    public bool Consumed { get; set; }
    public bool CanContinueInspection { get; set; }
    public int CandidateCount => Actions.Count(a => a.BlockedReason == null);
    public int BlockedCount => Actions.Count(a => a.BlockedReason != null);
    public long CandidateBytes => Actions.Where(a => a.BlockedReason == null).Sum(a => a.Bytes);
}

public sealed record HardlinkPreviewObservation(TorrentInventoryItem Item, TorrentFileInventoryItem? File, string? FileIdentity, string? Failure)
{
    public TorrentInfo Torrent => Item.Torrent;
}

public sealed class MaintenancePreviewRequest
{
    public Dictionary<string, Torrentarr.Core.Configuration.MaintenanceConfig> MaintenanceOverrides { get; init; } = new();
    public List<string> ClientInstanceIds { get; init; } = new();
    public List<MaintenanceOperation> Operations { get; init; } = new();
}

public sealed class MaintenanceApplyRequest
{
    public bool AuthorizeOnce { get; init; }
    public string PlanId { get; init; } = "";
}

public sealed class MaintenanceArmRequest
{
    public List<string> ClientInstanceIds { get; init; } = new();
    public string PlanId { get; init; } = "";
}

public sealed class MaintenanceClientsRequest
{
    public List<MaintenanceOperation> Operations { get; init; } = new();
    public List<string> ClientInstanceIds { get; init; } = new();
}

public sealed class MaintenanceRunSummary
{
    public List<string> SkippedReasons { get; init; } = new();
    public string RunId { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
    public string Trigger { get; init; } = "manual";
    public List<string> ClientInstanceIds { get; init; } = new();
    public int Planned { get; set; }
    public int Blocked { get; init; }
    public int Pending => Math.Max(0, Planned - Applied - Skipped - Failed);
    public List<MaintenanceOperationResult> OperationResults { get; init; } = new();
    public List<MaintenanceDiagnostic> Diagnostics { get; init; } = new();
    public int Applied { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public long BytesMoved { get; set; }
    public long BytesReclaimed { get; set; }
    public string Result { get; set; } = "running";
    public List<string> Errors { get; init; } = new();
}

public sealed class MaintenanceStatus
{
    public string ConfigurationFingerprint { get; init; } = "";
    public List<CleanupClientStatus> Cleanup { get; init; } = [];
    public List<MaintenanceOperationStatus> Operations { get; init; } = new();
    public List<ProtectionDecision> Protection { get; init; } = new();
    public List<MaintenanceRecoveryStatus> Recovery { get; init; } = new();
    public List<MaintenanceInspectionStatus> Inspections { get; init; } = new();
    public bool Running { get; init; }
    public MaintenanceRunSummary? CurrentRun { get; init; }
    public List<MaintenanceRunSummary> CurrentRuns { get; init; } = new();
    public MaintenanceRunSummary? LastRun { get; init; }
    public Dictionary<string, bool> Armed { get; init; } = new();
    public Dictionary<string, List<MaintenanceOperation>> ArmedOperations { get; init; } = new();
    public Dictionary<string, string?> NextScheduledRun { get; init; } = new();
}

public sealed class TorrentInventoryItem
{
    public required TorrentInfo Torrent { get; init; }
    public required TorrentClientView Client { get; init; }
    public List<TorrentFileInventoryItem> Files { get; init; } = new();
    public List<TorrentTracker> Trackers { get; init; } = new();
    public bool TrackersComplete { get; set; }
    public bool FilesComplete { get; set; }
    public bool LocalFilesComplete { get; set; }
    [JsonIgnore]
    public bool RecycleFilesComplete { get; set; }
    [JsonIgnore]
    public NativeFileStorageLayout? NativeFileStorageLayout { get; set; }
    [JsonIgnore]
    public List<string> NativePathReservations { get; } = [];
    [JsonIgnore]
    public bool? StorageWriteRisk { get; set; }
    [JsonIgnore]
    public bool CanRecycleFiles => (LocalFilesComplete || RecycleFilesComplete) && Files.Any(f => !f.ExpectedMissing);
}

public sealed class TorrentFileInventoryItem
{
    public required TorrentFileRecord File { get; init; }
    public required string ClientPath { get; init; }
    public string? LocalPath { get; init; }
    public string? ExpectedLocalPath { get; init; }
    [JsonIgnore]
    public bool ExpectedMissing { get; init; }
    [JsonIgnore]
    public IReadOnlyList<string>? PossibleClientPaths { get; init; }
    [JsonIgnore]
    public IReadOnlyList<string>? PossibleLocalPaths { get; init; }
    [JsonIgnore]
    public bool NativePathAmbiguous { get; init; }
}

public sealed record TorrentClientView(
    TorrentClientIdentity Identity,
    TorrentClientCapabilities Capabilities);

public sealed class TorrentInventory
{
    public bool OwnershipRequested { get; init; } = true;
    public bool OwnershipComplete { get; set; } = true;
    [JsonIgnore]
    public bool GlobalOwnershipScope { get; init; } = true;
    [JsonIgnore]
    public bool IsScopeComplete => OwnershipRequested && OwnershipComplete;
    public bool IsComplete => GlobalOwnershipScope && IsScopeComplete;
    public List<MaintenanceDiagnostic> Diagnostics { get; init; } = new();
    public HashSet<string> InspectedClients { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore]
    public Dictionary<string, string> InspectedEndpointBindings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore]
    public Dictionary<string, List<TorrentInfo>> ScopedExcludedReferences { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<TorrentInventoryItem> Torrents { get; init; } = new();
    public Dictionary<string, List<TorrentInventoryItem>> LocalPathReferences { get; init; } = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    public List<string> Warnings { get; init; } = new();
}

[Flags]
public enum InventoryRequirements
{
    None = 0,
    Metadata = 1,
    Trackers = 2,
    Files = 4,
    LocalFiles = 8,
    GlobalOwnership = 16,
    Properties = 32,
    NativeOwnership = 64,
    ReuseValidatedMappingRoots = 128,
    All = Metadata | Trackers | Files | LocalFiles | GlobalOwnership | Properties
}

public sealed class MaintenanceOperationResult
{
    public string ClientInstanceId { get; init; } = "";
    public MaintenanceOperation Operation { get; init; }
    public string State { get; set; } = "ready";
    public int Examined { get; set; }
    public int Excluded { get; set; }
    public int Uninspectable { get; set; }
    public int Actionable { get; set; }
    public int BlockedActions { get; set; }
    public string? Reason { get; set; }
}

public sealed record MaintenanceDiagnosticExample(string? TorrentHash, string? TorrentName, string? ClientPath, string? LocalPath);

public sealed class MaintenanceDiagnostic
{
    public string Code { get; init; } = "";
    public string Severity { get; init; } = "warning";
    public string ClientInstanceId { get; init; } = "";
    public List<MaintenanceOperation> Operations { get; set; } = new();
    public string Message { get; init; } = "";
    public string Remediation { get; init; } = "";
    public int AffectedFiles { get; set; }
    public int AffectedTorrents { get; set; }
    public List<MaintenanceDiagnosticExample> Examples { get; init; } = new();

    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public HashSet<string> TorrentHashes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static void Add(List<MaintenanceDiagnostic> diagnostics, string code, string client, string message,
        string remediation, MaintenanceDiagnosticExample? example = null, bool file = false,
        IEnumerable<MaintenanceOperation>? operations = null, string severity = "warning")
    {
        var diagnostic = diagnostics.FirstOrDefault(d => d.Code == code && d.ClientInstanceId.Equals(client, StringComparison.OrdinalIgnoreCase));
        if (diagnostic == null)
        {
            diagnostic = new() { Code = code, ClientInstanceId = client, Message = message, Remediation = remediation, Severity = severity };
            diagnostics.Add(diagnostic);
        }
        if (file) diagnostic.AffectedFiles++;
        if (example?.TorrentHash != null && diagnostic.TorrentHashes.Add(example.TorrentHash)) diagnostic.AffectedTorrents++;
        if (example != null && diagnostic.Examples.Count < 5 && !diagnostic.Examples.Contains(example)) diagnostic.Examples.Add(example);
        if (operations != null) diagnostic.Operations = diagnostic.Operations.Concat(operations).Distinct().ToList();
    }
}

public sealed class MaintenanceOperationStatus
{
    public string ClientInstanceId { get; init; } = "";
    public MaintenanceOperation Operation { get; init; }
    public bool Enabled { get; init; }
    public string ExecutionMode { get; init; } = "manual";
    public string Schedule { get; init; } = "";
    public string? NextRun { get; init; }
    public bool Authorized { get; init; }
}

public sealed class MaintenanceRecoveryStatus
{
    public string ClientInstanceId { get; init; } = "";
    public string TorrentHash { get; init; } = "";
    public string TorrentName { get; set; } = "";
    [Newtonsoft.Json.JsonIgnore, JsonIgnore]
    public long? VerifiedAddedOn { get; init; }
    [Newtonsoft.Json.JsonIgnore, JsonIgnore]
    public string? VerifiedEndpointBinding { get; init; }
    public MaintenanceOperation Operation { get; init; }
    public string Stage { get; init; } = "";
    public string Reason { get; init; } = "";
    public int Attempts { get; init; }
    public bool RequiresAttention { get; init; } = true;
    [JsonIgnore]
    public DateTimeOffset? DeferredByFreeSpaceAt { get; init; }
    public DateTimeOffset? FailureSince { get; init; }
}

public sealed class MaintenanceInspectionStatus
{
    public string ClientInstanceId { get; init; } = "";
    public DateTimeOffset? LastSucceededAt { get; init; }
    public DateTimeOffset? NextAttempt { get; init; }
    public int ConsecutiveFailures { get; init; }
    public string? LastError { get; init; }
}

public sealed class TorrentAutomationStatus
{
    public List<ProtectionIssueSummary>? ProtectionIssues { get; init; }
    public List<TorrentAutomationIssue> TrackerIssues { get; init; } = [];
    public List<ProtectionDecision> Protection { get; init; } = [];
    public List<MaintenanceRecoveryStatus> Recovery { get; init; } = [];
    public List<MaintenanceInspectionStatus> Inspections { get; init; } = [];
    [JsonIgnore]
    public List<UnreadableAutomationEvidence> UnreadableEvidence { get; init; } = [];
}

public sealed record UnreadableAutomationEvidence(string ClientInstanceId, string TorrentHash, string Code, MaintenanceOperation? Operation = null);

public sealed record ProtectionIssueSummary(string ClientInstanceId, string Code, string Subject, string Title, int AffectedTorrents);

public sealed record RecycleEntry(string Key, string ClientInstanceId, string Source, string Destination,
    DateTimeOffset RecycledAt, string State, string? TorrentHash = null)
{
    public string? StorageRoot { get; init; }
    [JsonIgnore, Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string[]? PrivateCopies { get; init; }
    [JsonIgnore, Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public Dictionary<string, string>? PrivateCopyParents { get; init; }
    [JsonIgnore, Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public RecycleRenameAlias[]? RenameAliases { get; init; }
    [JsonIgnore, Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public RecycleDestinationWitness? DestinationWitness { get; init; }
    [JsonIgnore, Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public long? DestinationRetiredAt { get; init; }
}

public sealed record RecycleDestinationWitness(string Destination, string Root, string ParentIdentity, string RootIdentity, string MountIdentity, string? ParentVersion = null, string? Parent = null, string? DestinationName = null);

public sealed record RecycleRenameAlias(string Key, string ClientInstanceId, string Source, string Destination, string EndpointBinding);

public sealed class CleanupClientStatus
{
    public string ClientInstanceId { get; init; } = "";
    public bool Automatic { get; init; }
    public DateTimeOffset? NextRun { get; init; }
    public List<string> Notices { get; init; } = [];
}

public sealed record RecycleFileSnapshot(string Path, long Bytes, long LastWriteTicks)
{
    [Newtonsoft.Json.JsonIgnore, JsonIgnore]
    public string? ReviewedIdentity { get; init; }
}

public sealed record TorrentAutomationIssue(string ClientInstanceId, string TorrentHash, string TorrentName, string Reason, long AddedOn)
{
    public bool RequiresAttention { get; init; } = true;
    public bool HeldByHnr { get; init; }
    public DateTimeOffset? ObservedAt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Cleared { get; init; }
}

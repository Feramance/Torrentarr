using Torrentarr.Core.Models;

namespace Torrentarr.Core.Services;

public sealed record IssueEvidence(string? Detail = null, string[]? Operations = null,
    int? AffectedFiles = null, int? AffectedTorrents = null, MaintenanceDiagnosticExample[]? Files = null,
    TorrentRemovalEvidence? Removal = null, FailureDiagnosis? Failure = null, string[]? TorrentHashes = null,
    string[]? AffectedArrInstances = null, DateTime? AffectedArrCheckedAt = null, int AffectedArrScanOffset = 0, string? AffectedArrScope = null,
    TorrentSubjectDisplay? TorrentSubject = null, DateTimeOffset? AutomaticRecheckEligibleAt = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SearchDispatchFailureBinding? SearchDispatchFailure = null);

public sealed record SearchDispatchFailureBinding(string SubjectId, Guid AttemptId, string EndpointBinding)
{
    public static bool IsClaimFailure(FailureDiagnosis? failure) => failure is { Cause: "database-busy", Dependency: "SQLite", Operation: "claim Arr search" or "claim Radarr search" };
    // Salt the fingerprint with the attempt identity; no URI or credential is stored in the receipt.
    public static string Bind(Torrentarr.Core.Configuration.ArrInstanceConfig config, Guid attemptId) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { attemptId, config.Type, URI = config.URI.TrimEnd('/'), config.Category, config.APIKey, config.SkipTLSVerify })));
}

public sealed record TorrentSubjectDisplay(string ClientInstance, string Hash, string? Name, string? Category,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long? NativeAddedOn = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? NativeEndpointBinding = null)
{
    public bool Matches(string client, string hash) => client.Length > 0
        && string.Equals(ClientInstance, client, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Hash, hash, StringComparison.OrdinalIgnoreCase);
}

public sealed record TorrentRemovalEvidence(string Name, string Category, string Intent,
    string? Context, IReadOnlyList<RemovalBlocker> Blockers);

public sealed record OperationalIssueReport(string Code, string Category, string Title, string Impact,
    string Remediation, string ArrInstance = "", string ClientInstance = "", string SubjectType = "service",
    string SubjectId = "", string Severity = "error", string Target = "logs", IssueEvidence? Evidence = null);

// A buffered Lidarr metadata failure may publish only while the same
// catalog generation and exact affected album identity are still held.
public sealed record LidarrMetadataFailureRow(int EntryId, int ArrId, int ArtistId, string ForeignAlbumId, int? QualityProfileId,
    bool Monitored, DateTime? ReleaseDate);
public sealed record LidarrMetadataIssueScope(string Server, string Category, long CatalogAt, bool CatalogReady, string CatalogVersion,
    LidarrMetadataFailureRow[] Rows);

public sealed record PendingOperationalIssue(OperationalIssueReport Report, bool Resolved, DateTime ObservedAt, long ConfigurationRevision = 0, DateTime? FirstObserved = null, string? Resolution = null, DateTime? VerificationStartedAt = null)
{
    // Keep an outage-buffered failure's own evidence and watermark if its later recovery loses authority.
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public PendingOperationalIssue? BufferedFailure { get; init; }
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public LidarrMetadataIssueScope? LidarrMetadataScope { get; init; }
}

public sealed record OperationalIssueVersion(long Id, string ArrInstance, DateTime LastObserved, long Occurrences, string? EvidenceJson);

public interface IOperationalIssueReporter
{
    Task ReportAsync(OperationalIssueReport report, CancellationToken ct = default);
    Task ResolveAsync(OperationalIssueReport report, CancellationToken ct = default);
    Task ResolveVerifiedAsync(OperationalIssueReport report, DateTime verificationStartedAt, string resolution, CancellationToken ct = default)
        => ResolveAsync(report, ct);
    Task<bool> TryResolveExactVerifiedAsync(OperationalIssueReport report, OperationalIssueVersion version, DateTime verificationStartedAt,
        string resolution, CancellationToken ct = default) => Task.FromResult(false);
    Task ResolveLocalProtectionAsync(OperationalIssueReport report, CancellationToken ct = default) => ResolveAsync(report, ct);
    Task ConsolidateAsync(OperationalIssueReport report, CancellationToken ct = default) => ResolveAsync(report, ct);
    Task<bool> ConsolidateRepresentedAsync(OperationalIssueReport report, OperationalIssueReport representedBy,
        DateTime observedBefore, string resolution, CancellationToken ct = default) => Task.FromResult(false);
    Task<bool> ConsolidateRepresentedAsync(OperationalIssueReport report, OperationalIssueReport representedBy,
        DateTime observedBefore, string resolution, string representedEvidenceDetail, CancellationToken ct) => Task.FromResult(false);
    Task DeferRoutineTrackerRecoveryAsync(OperationalIssueReport report, CancellationToken ct = default) => ConsolidateAsync(report, ct);
    IReadOnlyList<PendingOperationalIssue> Pending { get; }
}

public static class OperationalIssueEvidence
{
    public static OperationalIssueReport WithEvidence(this OperationalIssueReport report, string evidence)
        => report with { Evidence = (report.Evidence ?? new IssueEvidence()) with { Detail = evidence } };

    public static OperationalIssueReport WithFailure(this OperationalIssueReport report, FailureDiagnosis? failure)
        => failure == null ? report : report with
        {
            Title = failure.Cause == "unknown" ? report.Title : $"{failure.Dependency}: {failure.Summary}",
            Remediation = failure.Remediation,
            Evidence = (report.Evidence ?? new IssueEvidence()) with { Failure = failure }
        };

    public static OperationalIssueReport WithFailure(this OperationalIssueReport report, Exception error, string dependency, string operation)
        => report.WithFailure(FailureDiagnostics.FromException(error, dependency, operation));
}

using System.Text.Json;
using Torrentarr.Core.Services;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

public sealed record OperationalRepairProgress(string State, DateTimeOffset? LastAttemptAt = null,
    DateTimeOffset? NextAttemptAt = null, DateTimeOffset? VerifiedAt = null,
    string[]? VerifiedOperations = null, string[]? PendingOperations = null, bool? CurrentHealthOnly = null);
public sealed record OperationalRepairHistoryEntry(DateTimeOffset StartedAt, DateTimeOffset FinishedAt, string Outcome, string? Detail);

[Table("torrentarr_operational_issues")]
public sealed class OperationalIssue
{
    internal static readonly TimeSpan VisibilityGracePeriod = TimeSpan.FromSeconds(30);
    [Key] public long Id { get; set; }
    public string Code { get; set; } = "";
    public string Category { get; set; } = "";
    public string ArrInstance { get; set; } = "";
    public string ClientInstance { get; set; } = "";
    public string SubjectType { get; set; } = "service";
    public string SubjectId { get; set; } = "";
    [NotMapped] public string? SubjectName { get; set; }
    [NotMapped] public string? SubjectCategory { get; set; }
    [NotMapped] public string? ConfiguredClientInstance { get; set; }
    [NotMapped] public string? ConfiguredArrInstance { get; set; }
    [NotMapped] public string? RelatedLogStream { get; set; }
    [NotMapped] public OperationalRepairProgress? RepairProgress { get; set; }
    [NotMapped] public IReadOnlyList<OperationalRepairHistoryEntry>? RepairHistory { get; set; }
    public string Severity { get; set; } = "error";
    public string Title { get; set; } = "";
    public string Impact { get; set; } = "";
    public string Remediation { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string? EvidenceJson { get; set; }
    [NotMapped, System.Text.Json.Serialization.JsonIgnore]
    public IssueEvidence? Evidence => EvidenceJson == null ? null : JsonSerializer.Deserialize<IssueEvidence>(EvidenceJson);

    // Keep verification strict; only diagnostic display may fall back on unreadable evidence.
    [NotMapped, System.Text.Json.Serialization.JsonPropertyName("evidence")]
    public IssueEvidence? EvidenceForDisplay => TryReadDisplayEvidence(out var evidence) ? evidence : null;

    [NotMapped]
    public bool EvidenceUnavailable => !TryReadDisplayEvidence(out _);

    private bool TryReadDisplayEvidence(out IssueEvidence? evidence)
    {
        try { evidence = Evidence; return true; }
        catch (JsonException) { evidence = null; return false; }
    }
    public bool TryReadVerificationEvidence(out IssueEvidence? evidence)
    {
        if (EvidenceJson == null) { evidence = null; return true; }
        if (TryReadDisplayEvidence(out evidence) && evidence != null
            && evidence.Files?.Any(file => file == null) != true
            && evidence.Operations?.Any(operation => operation == null) != true
            && evidence.TorrentHashes?.Any(hash => hash == null) != true
            && evidence.AffectedArrInstances?.Any(instance => instance == null) != true
            && (evidence.Removal is not { } removal || removal.Blockers != null && !removal.Blockers.Any(blocker => blocker == null)))
            return true;
        evidence = null;
        return false;
    }

    public string Target { get; set; } = "logs";
    public DateTime FirstObserved { get; set; }
    public DateTime LastObserved { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public DateTime? DismissedAt { get; set; }
    public string? Resolution { get; set; }
    public long Occurrences { get; set; }
}

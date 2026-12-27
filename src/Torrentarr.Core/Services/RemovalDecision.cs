namespace Torrentarr.Core.Services;

public sealed record RemovalBlocker(string Code, string Reason, string Remediation);

public sealed record RemovalDecision(IReadOnlyList<RemovalBlocker> Blockers)
{
    // Tracker/protection incidents report HnR risks; refusing removal is the expected response.
    public bool IsExpectedPolicyDeferral() => Blockers.Count > 0 && Blockers.All(b =>
        b.Code.StartsWith("hnr.", StringComparison.Ordinal)
            || b.Code == "allowlist.hnr" && Blockers.Any(protection => protection.Code.StartsWith("hnr.", StringComparison.Ordinal))
            || b.Code is "torrent.minimum-age" or "torrent.free-space-paused" or "stalled.grace" or "seeding.minimum"
            or "seeding.limit" or "seeding.removal-disabled" or "torrent.changed"
            or "registration.trigger-cleared" or "torrent.protected-category" or "database.timer-contention"
            or "retirement.seeders" or "retirement.upload-inactivity" or "retirement.changed" or "retirement.incomplete");
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public Exception? InspectionError { get; init; }
    public bool RegistrationLossRetirement { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public int? SlowDownloadMaxEta { get; init; }
    public bool Allowed => Blockers.Count == 0;
    public string Reason => string.Join("; ", Blockers.Select(b => $"{b.Code}: {b.Reason} Next: {b.Remediation}"));
}

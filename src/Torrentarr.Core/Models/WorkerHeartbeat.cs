using System.Text.Json;

namespace Torrentarr.Core.Models;

public sealed record WorkerLoopProgress(string Phase, DateTimeOffset StartedAt, DateTimeOffset? WakeAt = null, DateTimeOffset? LastSuccess = null)
{
    public string? CurrentAction { get; init; }
    public DateTimeOffset? CurrentActionAt { get; init; }
    public string? LastAction { get; init; }
    public DateTimeOffset? LastActionAt { get; init; }
    // shortcut: active cycles are capped at 30 minutes; revisit if large libraries need longer.
    public static readonly TimeSpan CycleTimeout = TimeSpan.FromMinutes(30);
    public bool IsStalled(DateTimeOffset now) => now > (WakeAt ?? StartedAt + CycleTimeout) + TimeSpan.FromSeconds(15);
}

public sealed record WorkerHeartbeat
{
    public const string LaunchOwnerVariable = "TORRENTARR_INTERNAL_WORKER_DISPATCH_OWNER";
    public const string LaunchCategoryVariable = "TORRENTARR_INTERNAL_WORKER_CATEGORY";
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public IReadOnlyList<Torrentarr.Core.Services.PendingOperationalIssue> PendingIssues { get; init; } = [];
    public int Version { get; init; } = 2;
    public string Instance { get; init; } = "";
    public int Pid { get; init; }
    public string? LaunchOwner { get; init; }
    public DateTimeOffset Heartbeat { get; init; }
    public bool RestartRequested { get; init; }
    public long ConfigRevision { get; init; }
    public long LoadedConfigRevision { get; init; }
    public int? SearchesTriggered { get; init; }
    public int? ItemsSearched { get; init; }
    public int? DownloadingCount { get; init; }
    public int? SeedingCount { get; init; }
    public DateTimeOffset? ObservedAt { get; init; }
    public string? ObservationError { get; init; }
    public int? PausedLastPass { get; init; }
    public int? ResumedLastPass { get; init; }
    public int? HandledLastPass { get; init; }
    public string? SearchSummary { get; init; }
    public string? SearchTimestamp { get; init; }
    public int? QueueCount { get; init; }
    public int? CategoryCount { get; init; }
    public string? MetricType { get; init; }
    public WorkerLoopProgress? Torrent { get; init; }
    public WorkerLoopProgress? Search { get; init; }

    public bool Matches(string name, int pid, DateTimeOffset started, string? launchOwner = null) =>
        string.Equals(Instance, name, StringComparison.OrdinalIgnoreCase) && Pid == pid
        && (LaunchOwner is { Length: > 0 } ? LaunchOwner == launchOwner : Heartbeat >= started);
    public bool IsStalled(DateTimeOffset now) => Torrent?.IsStalled(now) == true || Search?.IsStalled(now) == true;
    public string DescribeProgress() => $"Torrent: {Torrent?.Phase ?? "Running"}; Search: {Search?.Phase ?? "Running"}";
}

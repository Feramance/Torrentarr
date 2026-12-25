using System.Collections.Concurrent;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Last completed allocations, shared between the scoped allocator and WebUI.</summary>
public sealed class FreeSpaceObservations
{
    public sealed record Allocation(long? CommittedBytes, long? RemainingBytes, DateTimeOffset CompletedAt, string? BlockedReason,
        bool EnforcementFailed = false);
    private sealed record Observation(long Revision, Allocation Allocation);
    private readonly ConcurrentDictionary<(string Client, string Path), Observation> _allocations = new();
    private static (string Client, string Path) Key(string client, string path) =>
        (client.ToUpperInvariant(), OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path);
    public Allocation? Get(string client, string path, long revision) =>
        _allocations.GetValueOrDefault(Key(client, path)) is { } observation && observation.Revision == revision
            ? observation.Allocation : null;
    public void Set(string client, string path, long revision, Allocation allocation)
    {
        var next = new Observation(revision, allocation);
        _allocations.AddOrUpdate(Key(client, path), next, (_, old) => old.Revision > revision ? old : next);
    }
}

using Microsoft.Extensions.Logging;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public static class AutomationInventoryObservation
{
    public static async Task RecordFailureAsync(TorrentarrDbContext db, string clientId, long observedAt,
        CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null)
    {
        PendingAdditionalStallReset.RecordClientInterruption(db, clientId, observedAt, logger);
        try { await PendingAdditionalStallReset.FlushAsync(db, clientId, ct, logger, issues); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Unable to flush stall interruption for {Client}; other clients can continue", clientId);
        }
    }

    public static Task ObserveAsync(TorrentarrDbContext db, string clientId, string? category,
        IReadOnlyList<TorrentInfo> inventory, long observedAt, CancellationToken ct, ILogger logger,
        IOperationalIssueReporter? issues = null)
        => PersistedTorrentTimers.ForgetMissingAsync(db, clientId, category, inventory, observedAt, ct, logger, issues);

    internal static Task<List<TorrentInfo>> ReadAsync(TorrentarrDbContext db, string clientId, ITorrentClient client,
        string? category, TimeProvider clock, CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null,
        bool authoritative = true)
        => ReadAsync(db, clientId, category, () => client.GetTorrentsAsync(category, cancellationToken: ct), clock, ct, logger, issues, authoritative);

    public static async Task<List<TorrentInfo>> ReadAsync(TorrentarrDbContext db, string clientId, string? category,
        Func<Task<List<TorrentInfo>>> read, TimeProvider clock, CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null,
        bool authoritative = true)
    {
        ct.ThrowIfCancellationRequested();
        List<TorrentInfo> inventory;
        try
        {
            inventory = await read()
                ?? throw new IOException("Client inventory returned no evidence.");
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await RecordFailureAsync(db, clientId, clock.GetUtcNow().ToUnixTimeSeconds(), ct, logger, issues);
            throw;
        }
        // A target-only verification may intentionally observe a temporary action-owned state.
        if (authoritative)
            await ObserveAsync(db, clientId, category, inventory, clock.GetUtcNow().ToUnixTimeSeconds(), ct, logger, issues);
        return inventory;
    }
}

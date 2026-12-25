using Microsoft.Extensions.Logging;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public static class AutomationInventoryObservation
{
    public static async Task ObserveAsync(TorrentarrDbContext db, TorrentarrConfig config, string clientId, string? category,
        IReadOnlyList<TorrentInfo> inventory, long observedAt, CancellationToken ct, ILogger logger,
        IOperationalIssueReporter? issues = null)
    {
        try { await PersistedTorrentTimers.ForgetMissingAsync(db, clientId, category, inventory, observedAt, ct, logger, issues); }
        finally { await RetirementGuard.ForgetAsync(db, config, clientId, category, inventory, observedAt, ct); }
    }

    internal static Task<List<TorrentInfo>> ReadAsync(TorrentarrDbContext db, TorrentarrConfig config, string clientId, ITorrentClient client,
        string? category, TimeProvider clock, CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null,
        bool authoritative = true)
        => ReadAsync(db, config, clientId, category, () => client.GetTorrentsAsync(category, cancellationToken: ct), clock, ct, logger, issues, authoritative);

    public static async Task<List<TorrentInfo>> ReadAsync(TorrentarrDbContext db, TorrentarrConfig config, string clientId, string? category,
        Func<Task<List<TorrentInfo>>> read, TimeProvider clock, CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null,
        bool authoritative = true)
    {
        ct.ThrowIfCancellationRequested();
        var inventory = await read()
            ?? throw new IOException("Client inventory returned no evidence.");
        if (!CategoryOwnershipHelper.InventoryMatchesCategoryScope(category, inventory))
            throw new IOException("Client inventory returned entries outside the requested category.");
        // A target-only verification may intentionally observe a temporary action-owned state.
        if (authoritative)
            await ObserveAsync(db, config, clientId, category, inventory, clock.GetUtcNow().ToUnixTimeSeconds(), ct, logger, issues);
        return inventory;
    }
}

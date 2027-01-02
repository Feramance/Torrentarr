using Microsoft.Extensions.Logging;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

public static class AutomationInventoryObservation
{
    public static async Task ObserveAsync(TorrentarrDbContext db, TorrentarrConfig config, string clientId, string? category,
        IReadOnlyList<TorrentInfo> inventory, long observedAt, CancellationToken ct, ILogger logger,
        IOperationalIssueReporter? issues = null, long? revision = null, ITorrentClient? source = null)
    {
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        EnsureCurrent(config, revision ?? config.Revision, source, ct);
        try { await PersistedTorrentTimers.ForgetMissingAsync(db, clientId, category, inventory, observedAt, ct, logger, issues); }
        finally { await RetirementGuard.ForgetAsync(db, config, clientId, category, inventory, observedAt, ct); }
        if (category == null && source is RegisteredTorrentClient { EndpointBinding: { } endpoint })
        {
            try { await TorrentContentScan.ForgetAbsentAsync(db, clientId, endpoint, inventory, observedAt, ct, issues); }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            { logger.LogDebug(ex, "Content scan retirement deferred; authoritative native inventory is unchanged."); }
        }
    }

    internal static Task<List<TorrentInfo>> ReadAsync(TorrentarrDbContext db, TorrentarrConfig config, string clientId, ITorrentClient client,
        string? category, TimeProvider clock, CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null,
        bool authoritative = true)
        => ReadAsync(db, config, clientId, category, () => client.GetTorrentsAsync(category, cancellationToken: ct), clock, ct, logger, issues, authoritative, client);

    public static async Task<List<TorrentInfo>> ReadAsync(TorrentarrDbContext db, TorrentarrConfig config, string clientId, string? category,
        Func<Task<List<TorrentInfo>>> read, TimeProvider clock, CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null,
        bool authoritative = true, ITorrentClient? source = null)
    {
        ct.ThrowIfCancellationRequested();
        var revision = config.Revision;
        EnsureCurrent(config, revision, source, ct);
        var started = clock.GetUtcNow();
        var observedAt = started.ToUnixTimeSeconds();
        var inventory = await read()
            ?? throw new IOException("Client inventory returned no evidence.");
        if (!CategoryRoutingHelper.InventoryMatchesCategoryScope(category, inventory))
            throw new IOException("Client inventory returned entries outside the requested category.");
        EnsureCurrent(config, revision, source, ct);
        foreach (var torrent in inventory)
        {
            torrent.ObservedAtUnixSeconds = observedAt;
            torrent.NativeObservationStartedAt = started;
        }
        // A target-only verification may intentionally observe a temporary action-owned state.
        if (authoritative)
            await ObserveAsync(db, config, clientId, category, inventory, observedAt, ct, logger, issues, revision, source);
        return inventory;
    }

    internal static bool IsConfigurationDeferral(Exception ex)
        => ex is ConfigurationBusyException and not MutationNotDispatchedException;

    internal static void EnsureCurrent(TorrentarrConfig config, long revision, ITorrentClient? source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!config.IsOperationCurrent() || revision != config.LatestRevision)
            throw new ConfigurationBusyException("Client inventory belongs to a superseded configuration.");
        if (source is RegisteredTorrentClient registered) registered.RequireCurrentInventory();
    }
}

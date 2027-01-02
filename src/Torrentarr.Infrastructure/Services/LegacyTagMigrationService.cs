using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Reconcile old automation-owned tag names on the Host, not every worker or a standalone WebUI.</summary>
public sealed class LegacyTagMigrationService(TorrentarrConfig config, ConfigurationLoader loader,
    ITorrentClientRegistry registry, IServiceScopeFactory scopes, ILogger<LegacyTagMigrationService> logger) : BackgroundService
{
    private readonly Dictionary<string, (RegisteredTorrentClient Client, long Revision, DateTimeOffset Next)> _next
        = new(StringComparer.OrdinalIgnoreCase);
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await ReconcileAsync(stoppingToken);
            await Task.Delay(TimeSpan.FromSeconds(15), Clock, stoppingToken);
        }
    }

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        var now = Clock.GetUtcNow();
        using var snapshot = config.BeginOperation();
        var revision = config.Revision;
        if (config.Settings.Tagless) { _next.Clear(); return; }
        var configured = config.GetAllTorrentClients();
        foreach (var id in _next.Keys.ToArray())
            if (!configured.ContainsKey(id)) _next.Remove(id);
        var due = configured.Select(pair => (Id: pair.Key, Target: TorrentClientTagTarget.From(pair.Value),
                Client: registry.GetClient(pair.Key) as RegisteredTorrentClient))
            .Where(item => item.Target != null && item.Client is { Capabilities.Tags: true }
                && QueueReceiptEndpointScope.Known(item.Client.EndpointBinding) && item.Client.TagTarget == item.Target
                && (!_next.TryGetValue(item.Id, out var previous) || previous.Client != item.Client
                    || previous.Revision != revision || previous.Next <= now)).ToArray();
        // Retry each healthy endpoint independently; an unavailable client cannot stall the others.
        var completed = await Task.WhenAll(due.Select(async item =>
        {
            var client = item.Client!;
            using var cycle = config.BeginCycle(ct, TimeSpan.FromSeconds(30));
            var token = cycle.Token;
            void ConfirmTarget()
            {
                token.ThrowIfCancellationRequested();
                if (!config.IsOperationCurrent() || config.LatestRevision != revision
                    || !ReferenceEquals(client, registry.GetClient(item.Id)) || client.TagTarget != item.Target
                    || TorrentClientTagTarget.From(config.GetLatestTorrentClient(item.Id)) != item.Target)
                    throw new ConfigurationBusyException("The tag migration client or configuration changed.");
                client.RequireCurrentInventory();
            }
            var retry = false;
            try
            {
                var result = await ConfigMutationGuard.RunProcessingAsync(loader.ConfigPath, async () =>
                {
                    ConfirmTarget();
                    await using var scope = scopes.CreateAsyncScope();
                    return await client.MigrateAutomaticTagsAsync(item.Id, scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(),
                        torrent => Eligible(config, item.Id, torrent), ConfirmTarget, token);
                }, token);
                retry = result.Error != null;
                if (result.TorrentsUpdated > 0 || result.TagsMigrated > 0)
                    logger.LogInformation("Legacy tag migration for {Client}: {Torrents} torrents updated, {Tags} tag names migrated", item.Id, result.TorrentsUpdated, result.TagsMigrated);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                retry = true;
                logger.LogDebug("Legacy tag migration deferred for {Client} ({ErrorType}); retrying with fresh evidence", item.Id, ex.GetType().Name);
            }
            return (item.Id, Client: client, Revision: revision,
                Next: Clock.GetUtcNow().Add(retry ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5)));
        }));
        foreach (var item in completed) _next[item.Id] = (item.Client, item.Revision, item.Next);
    }

    internal static bool Eligible(TorrentarrConfig config, string clientId, TorrentInfo torrent)
    {
        if (config.Settings.Tagless || config.GetTorrentClient(clientId) is not { Disabled: false }
            || !torrent.HasObservedCategory || !torrent.HasObservedTags || torrent.IsAutomationExcluded()) return false;
        var owner = CategoryRoutingHelper.ResolveProcessingCategory(config, torrent.Category, clientId);
        if (owner == null) return false;
        var arr = CategoryRoutingHelper.FindArrForProcessingCategory(config, owner);
        return arr == null || config.ArrInstances[arr] is { Managed: true, SearchOnly: false } settings
            && !string.IsNullOrWhiteSpace(settings.URI) && settings.URI != "CHANGE_ME";
    }
}

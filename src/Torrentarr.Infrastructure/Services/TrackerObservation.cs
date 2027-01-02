using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public sealed class NativeTorrentAbsentException() : ConfigurationBusyException("The torrent disappeared during native inspection.", transient: true);

public static class TrackerObservation
{
    // In-flight authorization only: compare the actual announce/policy inputs without storing URLs or responses.
    internal static string RemovalAuthorizationDigest(IEnumerable<TorrentTracker> trackers)
        => TagAssignmentCommands.Scope(Newtonsoft.Json.JsonConvert.SerializeObject(trackers.Where(t => t.Tier >= 0)
            .OrderBy(t => t.Url, StringComparer.Ordinal).ThenBy(t => t.Tier).ThenBy(t => t.Status).ThenBy(t => t.Msg, StringComparer.Ordinal)
            .Select(t => new { t.Url, t.Tier, t.Status, t.Msg })));

    public static async Task ResetInterruptedUploadAsync(TorrentarrDbContext db, TorrentInfo torrent, long interruptedAt,
        CancellationToken ct, ILogger logger, IOperationalIssueReporter? issues = null)
    {
        try
        {
            await PersistedTorrentTimers.RetryAsync(db, torrent, () =>
            {
                PersistedTorrentTimers.Forget(db, torrent, interruptedAt, PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload);
                return true;
            }, ct, logger, issues);
        }
        catch (SqliteWriteBusyException)
        {
            // The upload-specific pending interruption receipt retains the fence for the next scan.
        }
    }

    internal static async Task RefreshPropertiesAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct,
        bool readPrivacy = false, bool readSeedingTime = false)
    {
        if (torrent.AddedOn <= 0 || !(readPrivacy && !torrent.IsPrivate.HasValue || readSeedingTime && torrent.SeedingTime < 0)) return;
        using var missing = new WorkerHistory.InventoryNotFoundObservation(client.Identity?.InstanceId ?? torrent.ClientInstanceId, torrent.Hash, "api/v2/torrents/properties");
        var properties = await client.GetTorrentPropertiesAsync(torrent.Hash, ct);
        if (properties == null && missing.HasPendingNotFound
            && client is RegisteredTorrentClient { EndpointBinding: { } endpoint } registered && endpoint == torrent.EndpointBinding
            && await client.GetTorrentAsync(torrent.Hash, ct) == null)
        {
            registered.RequireCurrentInventory();
            missing.ConfirmAbsent();
            throw new NativeTorrentAbsentException();
        }
        if (properties == null || properties.AdditionDate != torrent.AddedOn) return;
        if (readPrivacy) torrent.IsPrivate ??= properties.IsPrivate;
        // If a privacy lookup was already required, reuse its exact verified time without another request.
        if (torrent.SeedingTime < 0 && properties.SeedingTime >= 0) torrent.SeedingTime = properties.SeedingTime;
    }

    internal sealed record ResumeProof(TorrentInfo Observed, IReadOnlyList<TorrentTracker> Trackers)
    {
        internal bool Allows(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo latest, ISeedingService? seeding, DateTimeOffset now,
            bool requireProtected = false)
        {
            if (!SeedingService.SameRemovalCandidate(Observed, latest) || latest.Tags != Observed.Tags
                || latest.SuperSeeding != Observed.SuperSeeding || latest.ObservedAmountLeft != Observed.ObservedAmountLeft
                || latest.CompletionOn != Observed.CompletionOn || latest.Tracker != Observed.Tracker
                || !TorrentProcessor.SameNativeLimits(Observed, latest)
                || Observed.Ratio >= 0 && latest.Ratio < Observed.Ratio
                || latest.SeedingTime >= 0 && latest.SeedingTime < Observed.SeedingTime
                || latest.IsPrivate.HasValue && latest.IsPrivate != Observed.IsPrivate)
                return false;
            // Legacy stock list omits these properties; the same incarnation was just read above.
            latest.IsPrivate ??= Observed.IsPrivate;
            if (latest.SeedingTime < 0) latest.SeedingTime = Observed.SeedingTime;
            if (TrackerRecovery.ResumeCooldownActive(db, config, latest, Trackers, now)) return false;
            var decisions = seeding?.GetProtectionDecisions(latest, Trackers);
            return decisions?.Any(d => d.NativeStopLimitRisk) != true
                && (!requireProtected || decisions?.Any(d => d.State != "eligible") == true);
        }
    }

    internal static async Task<ResumeProof> ReadResumeProofAsync(ITorrentClient client, TorrentInfo current, CancellationToken ct)
        => new(current, await ReadAsync(client, current, ct, readPrivacy: true));

    public static async Task<List<TorrentTracker>> ReadAsync(ITorrentClient client,
        TorrentInfo torrent, CancellationToken ct, bool readPrivacy = false)
    {
        if (readPrivacy) await RefreshPropertiesAsync(client, torrent, ct, readPrivacy: true, readSeedingTime: true);
        using var missing = new WorkerHistory.InventoryNotFoundObservation(client.Identity?.InstanceId ?? torrent.ClientInstanceId, torrent.Hash, "api/v2/torrents/trackers");
        try
        {
            return await client.GetTorrentTrackersAsync(torrent.Hash, ct)
                ?? throw new IOException("Tracker observation returned no evidence.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound
            && client is RegisteredTorrentClient { EndpointBinding: { } endpoint } registered && endpoint == torrent.EndpointBinding)
        {
            // A record-only retirement can race an earlier worker inventory. Suppress
            // the 404 only after this same native endpoint confirms the hash is absent.
            if (await client.GetTorrentAsync(torrent.Hash, ct) == null)
            {
                registered.RequireCurrentInventory();
                missing.ConfirmAbsent();
                throw new NativeTorrentAbsentException();
            }
            throw;
        }
    }
}

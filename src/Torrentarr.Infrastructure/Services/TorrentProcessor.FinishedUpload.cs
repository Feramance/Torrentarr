using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;

namespace Torrentarr.Infrastructure.Services;

public partial class TorrentProcessor
{
    private static bool IsPausedUploadCandidate(TorrentInfo torrent) =>
        ParseTorrentState(torrent.State) == TorrentState.PausedUploading && torrent.Progress == 1;

    internal static bool IsFinishedPausedUpload(TorrentInfo torrent) =>
        IsPausedUploadCandidate(torrent) && torrent.ObservedAmountLeft == 0;

    private async Task<TorrentInfo?> ReadPausedUploadAsync(ITorrentClient client, TorrentInfo observed, CancellationToken ct)
    {
        var revision = _config.Revision;
        var observedAt = _clock.GetUtcNow().ToUnixTimeSeconds();
        var current = await client.GetTorrentAsync(observed.Hash, ct);
        AutomationInventoryObservation.EnsureCurrent(_config, revision, client, ct);
        if (current == null || current.AddedOn <= 0 || !current.HasObservedCategory
            || observed.HasObservedTags && !current.HasObservedTags || observed.HasObservedSuperSeeding && !current.HasObservedSuperSeeding
            || !SeedingService.SameRemovalCandidate(observed, current)
            || !IsFinishedPausedUpload(current) || !StalledUploadTracker.HasVerifiedIdlePayload(current)
            || current.IsAutomationExcluded())
        {
            if (current == null || current.AddedOn > 0 && (current.AddedOn != observed.AddedOn
                || current.HasObservedCategory && current.Category != observed.Category
                || StalledUploadTracker.DefinitelyInterruptsUpload(current, current.State)))
                await TrackerObservation.ResetInterruptedUploadAsync(_dbContext, observed, observedAt, ct, _logger, _issues);
            return null;
        }

        current.ClientInstanceId = observed.ClientInstanceId;
        return current;
    }

    private async Task ResumeFinishedUploadAsync(ITorrentClient client, TorrentInfo torrent, int ignoreYoungerThan,
        bool removalDue, CancellationToken ct)
    {
        var settings = _config.GetTorrentClient(torrent.ClientInstanceId);
        if (_seedingService == null || settings is not { Disabled: false, AutoResume: true } || ResolveOwner(torrent) == null
            || settings.Maintenance.ExcludedCategories.Contains(torrent.Category, StringComparer.Ordinal)
            || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
            return;

        var current = await ReadPausedUploadAsync(client, torrent, ct);
        if (current == null || HasQbitTag(current, FreeSpacePausedTag) || HasTag(current, FreeSpacePausedTag)
            || FreeSpaceService.OwnsStoragePause(current, current.ClientInstanceId, _dbContext)
            || TorrentTags.MatchAny(current.Tags, settings.Maintenance.ExcludedTags) != null)
            return;

        try
        {
            var trackers = await TrackerObservation.ReadAsync(client, current, ct, readPrivacy: true);
            var limitsMet = await PersistedTorrentTimers.RetryAsync(_dbContext, current, () => _seedingService.FinishedUploadLimitsMet(current, trackers), ct, _logger, _issues);
            if (!limitsMet.HasValue || TrackerRecovery.ResumeCooldownActive(_dbContext, _config, current, trackers, _clock.GetUtcNow()))
                return;

            if (removalDue || limitsMet.Value)
            {
                var protection = _seedingService.GetProtectionDecisions(current, trackers);
                if (!protection.Any(decision => decision.State == "protected") || protection.Any(decision => decision.State == "unknown"))
                    return;
            }

            if (await NativeLimitsBlockResumeAsync(client, current, _clock.GetUtcNow().ToUnixTimeSeconds(), ct))
                return;
        }
        catch (NativeTorrentAbsentException) { return; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Finished upload {Hash} on {Client} remains paused because seeding limits could not be verified: {Reason}",
                current.Hash, current.ClientInstanceId, DiagnosticText.Error(ex));
            return;
        }

        var observedAt = DateTime.UtcNow.Ticks;
        var beforeResume = await ReadPausedUploadAsync(client, current, ct);
        if (beforeResume != null) await TrackerObservation.RefreshPropertiesAsync(client, beforeResume, ct, readSeedingTime: true);
        if (beforeResume == null || beforeResume.Tags != current.Tags || beforeResume.Ratio != current.Ratio
            || beforeResume.SeedingTime != current.SeedingTime || !SameNativeLimits(beforeResume, current)
            || HasTag(beforeResume, FreeSpacePausedTag) || FreeSpaceService.OwnsStoragePause(beforeResume, beforeResume.ClientInstanceId, _dbContext)
            || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
            return;

        try
        {
            // Resolve inherited category/global settings after the final torrent observation.
            if (await NativeLimitsBlockResumeAsync(client, beforeResume, _clock.GetUtcNow().ToUnixTimeSeconds(), ct))
                return;
        }
        catch (NativeTorrentAbsentException) { return; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Finished upload {Hash} on {Client} remains paused because native limits could not be verified: {Reason}",
                beforeResume.Hash, beforeResume.ClientInstanceId, DiagnosticText.Error(ex));
            return;
        }

        // A category/global read may have changed the effective limits or torrent identity.
        var final = await ReadPausedUploadAsync(client, beforeResume, ct);
        if (final != null) await TrackerObservation.RefreshPropertiesAsync(client, final, ct, readSeedingTime: true);
        if (final == null || final.Tags != beforeResume.Tags || final.Ratio != beforeResume.Ratio
            || final.SeedingTime != beforeResume.SeedingTime || !SameNativeLimits(final, beforeResume)
            || HasTag(final, FreeSpacePausedTag) || FreeSpaceService.OwnsStoragePause(final, final.ClientInstanceId, _dbContext)
            || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
            return;

        // A durable claim and native route discovery may wait. Resolve the inherited policy again,
        // then evaluate it against the common final target read and actual current time before dispatch.
        NativeShareLimits? dispatchLimits = null;
        TorrentInfo? dispatchObservation = null;
        TrackerObservation.ResumeProof? resumeProof = null;
        async Task<bool> PrepareEligibilityAsync(CancellationToken token)
        {
            dispatchObservation = await ReadPausedUploadAsync(client, final, token);
            if (dispatchObservation == null || dispatchObservation.Tags != final.Tags || !SameNativeLimits(dispatchObservation, final))
                return false;
            try
            {
                resumeProof = await TrackerObservation.ReadResumeProofAsync(client, dispatchObservation, token);
                dispatchLimits = await ResolveNativeLimitsAsync(client, dispatchObservation, token);
                if (dispatchObservation.SeedingTime < 0)
                    await TrackerObservation.RefreshPropertiesAsync(client, dispatchObservation, token, readSeedingTime: true);
                return !NativeLimitsBlockResume(dispatchObservation, dispatchLimits, _clock.GetUtcNow().ToUnixTimeSeconds());
            }
            catch (NativeTorrentAbsentException) { return false; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Finished upload {Hash} on {Client} remains paused because native limits could not be verified: {Reason}",
                    dispatchObservation.Hash, dispatchObservation.ClientInstanceId, DiagnosticText.Error(ex));
                return false;
            }
        }
        bool AuthorizeEligibility(TorrentInfo latest)
        {
            if (dispatchObservation == null || latest.Tags != dispatchObservation.Tags || !SameNativeLimits(latest, dispatchObservation)
                || !IsFinishedPausedUpload(latest) || !StalledUploadTracker.HasVerifiedIdlePayload(latest)) return false;
            // Legacy list results lack seeding time; this invocation just obtained native properties
            // on the same paused incarnation, before the final exact identity check.
            if (latest.SeedingTime < 0 && dispatchObservation.SeedingTime >= 0) latest.SeedingTime = dispatchObservation.SeedingTime;
            if (resumeProof?.Allows(_dbContext, _config, latest, _seedingService, _clock.GetUtcNow()) != true
                || NativeLimitsBlockResume(latest, dispatchLimits, _clock.GetUtcNow().ToUnixTimeSeconds())) return false;
            var limitsMet = _seedingService.FinishedUploadLimitsMet(latest, resumeProof.Trackers);
            if (!limitsMet.HasValue) return false;
            if (!removalDue && !limitsMet.Value) return true;
            var protection = _seedingService.GetProtectionDecisions(latest, resumeProof.Trackers);
            return protection.Any(decision => decision.State == "protected") && !protection.Any(decision => decision.State == "unknown");
        }
        if (await SetRoutineRunningAsync(client, final, true, observedAt, "resume finished upload", ct,
            PrepareEligibilityAsync, AuthorizeEligibility))
            _cache.AddToIgnoreCache(current.ClientInstanceId, current.Hash, TimeSpan.FromSeconds(Math.Max(0, ignoreYoungerThan)));
    }

    private static NativeShareLimits NativeLimits(TorrentInfo torrent) => new(
        torrent.ReportedRatioLimit,
        torrent.ReportedSeedingTimeLimit,
        torrent.InactiveSeedingTimeLimit ?? (torrent.HasVerifiedNoInactiveSeedingTimeLimit ? -1 : null),
        torrent.ShareLimitsMode, torrent.ShareLimitAction);

    internal static bool SameNativeLimits(TorrentInfo first, TorrentInfo second)
        => NativeLimits(first) == NativeLimits(second)
            && first.EffectiveRatioLimit == second.EffectiveRatioLimit
            && first.EffectiveSeedingTimeLimit == second.EffectiveSeedingTimeLimit
            && first.EffectiveInactiveSeedingTimeLimit == second.EffectiveInactiveSeedingTimeLimit
            && first.HasVerifiedNoInactiveSeedingTimeLimit == second.HasVerifiedNoInactiveSeedingTimeLimit;

    internal static async Task<bool> NativeLimitsBlockResumeAsync(ITorrentClient client, TorrentInfo torrent, long now, CancellationToken ct)
        => NativeLimitsBlockResume(torrent, await ResolveNativeLimitsAsync(client, torrent, ct), now);

    internal static async Task<NativeShareLimits?> ResolveNativeLimitsAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
    {
        var (ratio, time, inactive, mode, action) = NativeLimits(torrent);
        if (ratio == null || time == null || inactive == null) return null;
        if (ratio == -1 && time == -1 && inactive == -1) return new(ratio, time, inactive, mode, action);

        // Older versions have neither category share limits nor per-torrent action/mode.
        // Missing fields on a modern client are uncertainty, not permission to inherit.
        var supportsCategories = true;
        if (mode == null || action == null)
        {
            var version = QBittorrentClient.ParseExactVersion(await client.GetVersionAsync(ct));
            ct.ThrowIfCancellationRequested();
            if (version == null
                || version < new Version(4, 1, 0)
                || mode == null && version >= new Version(5, 3)
                || action == null && version >= new Version(5, 2))
                return null;
            supportsCategories = version >= new Version(5, 2);
            mode ??= "MatchAny";
            action ??= "Default";
        }
        if (mode is not ("Default" or "MatchAny" or "MatchAll")
            || action is not ("Default" or "Stop" or "Remove" or "RemoveWithContent" or "EnableSuperSeeding"))
            return null;

        if (supportsCategories && torrent.Category.Length > 0
            && (ratio == -2 || time == -2 || inactive == -2 || mode == "Default" || action == "Default"))
        {
            var categories = await client.GetCategoriesAsync(ct);
            var category = torrent.Category;
            while (category.Length > 0 && (ratio == -2 || time == -2 || inactive == -2 || mode == "Default" || action == "Default"))
            {
                if (!categories.TryGetValue(category, out var entry) || entry.ShareLimits is not { } limits)
                    return null;
                ratio = Inherit(ratio, limits.Ratio);
                time = Inherit(time, limits.SeedingMinutes);
                inactive = Inherit(inactive, limits.InactiveMinutes);
                mode = InheritOption(mode, limits.Mode);
                action = InheritOption(action, limits.Action);
                var slash = category.LastIndexOf('/');
                category = slash < 0 ? "" : category[..slash];
            }
        }

        if (ratio == -2 || time == -2 || inactive == -2 || mode == "Default" || action == "Default")
        {
            var global = await client.GetGlobalShareLimitsAsync(ct);
            if (global == null) return null;
            ratio = Inherit(ratio, global.Ratio);
            time = Inherit(time, global.SeedingMinutes);
            inactive = Inherit(inactive, global.InactiveMinutes);
            mode = InheritOption(mode, global.Mode);
            action = InheritOption(action, global.Action);
        }
        if (mode is not ("MatchAny" or "MatchAll")
            || action is not ("Stop" or "Remove" or "RemoveWithContent" or "EnableSuperSeeding")) return null;
        return new(ratio, time, inactive, mode, action);

        static double? Inherit(double? limit, double? parent) => limit == -2 ? parent : limit;
        static string? InheritOption(string? option, string? parent) => option == "Default" ? parent : option;
    }

    internal static bool NativeLimitsBlockResume(TorrentInfo torrent, NativeShareLimits? limits, long now)
    {
        if (limits == null) return true;
        var (ratio, time, inactive, mode, action) = limits;
        if (!Valid(ratio) || !Valid(time) || !Valid(inactive)
            || Disagrees(torrent.EffectiveRatioLimit, ratio) || Disagrees(torrent.EffectiveSeedingTimeLimit, time)
            || Disagrees(torrent.EffectiveInactiveSeedingTimeLimit, inactive)) return true;
        if (ratio == -1 && time == -1 && inactive == -1) return false;

        var reached = new List<bool>(3);
        if (ratio >= 0)
        {
            if (!double.IsFinite(torrent.Ratio) || torrent.Ratio < -1) return true;
            reached.Add(torrent.Ratio == -1 || torrent.Ratio >= ratio);
        }
        if (time >= 0)
        {
            if (torrent.SeedingTime < 0) return true;
            reached.Add(torrent.SeedingTime >= time * 60);
        }
        if (inactive >= 0)
        {
            if (torrent.LastActivity <= 0 || torrent.LastActivity > now) return true;
            reached.Add(now - torrent.LastActivity >= inactive * 60);
        }
        return action != "EnableSuperSeeding" && reached.Contains(true) && !(mode == "MatchAll" && reached.Contains(false));

        static bool Valid(double? value) => value == -1 || value is >= 0 && double.IsFinite(value.Value);
        static bool Disagrees(double? observed, double? resolved) => observed != null && observed != resolved;
    }
}

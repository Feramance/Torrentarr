using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

public partial class TorrentProcessor
{
    private static bool IsPausedUploadCandidate(TorrentInfo torrent) =>
        ParseTorrentState(torrent.State) == TorrentState.PausedUploading && torrent.Progress == 1;

    internal static bool IsFinishedPausedUpload(TorrentInfo torrent) =>
        IsPausedUploadCandidate(torrent) && torrent.ObservedAmountLeft == 0;

    private async Task<TorrentInfo?> ReadPausedUploadAsync(ITorrentClient client, TorrentInfo observed, CancellationToken ct)
    {
        var current = await client.GetTorrentAsync(observed.Hash, ct);
        if (current == null || current.AddedOn <= 0 || !current.HasObservedCategory
            || observed.HasObservedTags && !current.HasObservedTags || observed.HasObservedSuperSeeding && !current.HasObservedSuperSeeding
            || !SeedingService.SameRemovalCandidate(observed, current)
            || !IsFinishedPausedUpload(current) || !StalledUploadTracker.HasVerifiedIdlePayload(current)
            || current.IsAutomationExcluded())
        {
            if (current == null || current.AddedOn > 0 && (current.AddedOn != observed.AddedOn
                || current.HasObservedCategory && current.Category != observed.Category
                || StalledUploadTracker.DefinitelyInterruptsUpload(current, current.State)))
                await TrackerObservation.ResetInterruptedUploadAsync(_dbContext, observed, _clock.GetUtcNow().ToUnixTimeSeconds(), ct, _logger, _issues);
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
            || settings.Maintenance.ExcludedCategories.Contains(torrent.Category, StringComparer.OrdinalIgnoreCase)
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
            if (!limitsMet.HasValue || TrackerRecovery.ResumeCooldownActive(_dbContext, current.ClientInstanceId, trackers, _clock.GetUtcNow()))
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
            || beforeResume.SeedingTime != current.SeedingTime || NativeLimits(beforeResume) != NativeLimits(current)
            || HasTag(beforeResume, FreeSpacePausedTag) || FreeSpaceService.OwnsStoragePause(beforeResume, beforeResume.ClientInstanceId, _dbContext)
            || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
            return;

        if (await SetRoutineRunningAsync(client, beforeResume, true, observedAt, "resume finished upload", ct))
            _cache.AddToIgnoreCache(current.ClientInstanceId, current.Hash, TimeSpan.FromSeconds(Math.Max(0, ignoreYoungerThan)));
    }

    private static NativeShareLimits NativeLimits(TorrentInfo torrent) => new(
        torrent.EffectiveRatioLimit ?? torrent.ReportedRatioLimit,
        torrent.EffectiveSeedingTimeLimit ?? torrent.ReportedSeedingTimeLimit,
        torrent.EffectiveInactiveSeedingTimeLimit ?? torrent.InactiveSeedingTimeLimit ?? -1,
        torrent.ShareLimitsMode, torrent.ShareLimitAction);

    internal static async Task<bool> NativeLimitsBlockResumeAsync(ITorrentClient client, TorrentInfo torrent, long now, CancellationToken ct)
    {
        var (ratio, time, inactive, mode, action) = NativeLimits(torrent);
        NativeShareLimits? global = null;

        if (ratio == -1 && time == -1 && inactive == -1) return false;

        if (torrent.Category.Length > 0 && (ratio == -2 || time == -2 || inactive == -2 || mode == "Default" || action == "Default"))
        {
            var categories = await client.GetCategoriesAsync(ct);
            if (!categories.ContainsKey(torrent.Category)) return true;
            var category = torrent.Category;
            while (category.Length > 0)
            {
                if (categories.TryGetValue(category, out var entry) && entry.ShareLimits is { } limits)
                {
                    ratio = Inherit(ratio, limits.Ratio);
                    time = Inherit(time, limits.SeedingMinutes);
                    inactive = Inherit(inactive, limits.InactiveMinutes);
                    mode = InheritOption(mode, limits.Mode);
                    action = InheritOption(action, limits.Action);
                }
                var slash = category.LastIndexOf('/');
                category = slash < 0 ? "" : category[..slash];
            }
        }

        if (ratio == -2 || time == -2 || inactive == -2)
        {
            global = await client.GetGlobalShareLimitsAsync(ct);
            if (global == null) return true;
            ratio = Inherit(ratio, global?.Ratio);
            time = Inherit(time, global?.SeedingMinutes);
            inactive = Inherit(inactive, global?.InactiveMinutes);
            mode = InheritOption(mode ?? "Default", global?.Mode);
            action = InheritOption(action ?? "Default", global?.Action);
        }
        if (!Valid(ratio) || !Valid(time) || !Valid(inactive)) return true;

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
        if (!reached.Contains(true) || action == "EnableSuperSeeding" || mode == "MatchAll" && reached.Contains(false))
            return false;

        if (action is null or "Default" || mode == "Default" && reached.Contains(false))
        {
            global ??= await client.GetGlobalShareLimitsAsync(ct);
            mode = InheritOption(mode ?? "Default", global?.Mode);
            action = InheritOption(action ?? "Default", global?.Action);
        }
        return action != "EnableSuperSeeding" && !(mode == "MatchAll" && reached.Contains(false));

        static double? Inherit(double? limit, double? parent) => limit == -2 ? parent ?? limit : limit;
        static string? InheritOption(string? option, string? parent) => option == "Default" ? parent ?? option : option;
        static bool Valid(double? value) => value == -1 || value is >= 0 && double.IsFinite(value.Value);
    }
}

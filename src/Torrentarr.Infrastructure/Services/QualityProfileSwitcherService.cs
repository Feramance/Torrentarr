using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Records profile recovery intent before changing Arr; never overwrites an unrelated profile.</summary>
public class QualityProfileSwitcherService(ILogger<QualityProfileSwitcherService> logger, TorrentarrDbContext db,
    DatabaseRestartCoordinator restartCoordinator, IOperationalIssueReporter? issues = null,
    LidarrProfileTransitions? lidarrTransitions = null, TorrentarrConfig? runtimeConfig = null)
{
    public Task ForceResetAllTempProfilesAsync(string instanceName, ArrInstanceConfig config, CancellationToken ct = default)
        => config.Search.ForceResetTempProfiles || !config.Search.UseTempForMissing ? RunAsync(instanceName, config, null, null, ct) : Task.CompletedTask;

    public Task RestoreTimedOutProfilesAsync(string instanceName, ArrInstanceConfig config, CancellationToken ct = default)
        => !config.Search.UseTempForMissing
            ? RunAsync(instanceName, config, null, null, ct)
            : config.Search.TempProfileResetTimeoutMinutes > 0
                ? RunAsync(instanceName, config, null, DateTime.UtcNow.AddMinutes(-config.Search.TempProfileResetTimeoutMinutes), ct)
                : Task.CompletedTask;

    public async Task<bool> SwitchToTempProfilesAsync(string instanceName, ArrInstanceConfig config,
        IEnumerable<SearchCandidate> candidates, CancellationToken ct = default)
    {
        if (!config.Search.UseTempForMissing || config.Search.QualityProfileMappings.Count == 0) return true;
        var missing = candidates.Where(c => string.Equals(c.Reason, "Missing", StringComparison.OrdinalIgnoreCase)).ToList();
        if (missing.Count == 0) return true;
        return await RunAsync(instanceName, config, missing, null, ct);
    }

    private async Task<bool> RunAsync(string instance, ArrInstanceConfig config, List<SearchCandidate>? candidates, DateTime? cutoff, CancellationToken ct)
    {
        var subject = candidates == null ? "restore" : "prepare";
        using var history = WorkerHistory.ForProfileOperation(subject);
        var ownerIds = candidates?.Select(c => config.Type.ToLowerInvariant() switch
        {
            "sonarr" => c.SeriesId,
            "lidarr" => c.ArtistId,
            "readarr" => c.AuthorId,
            _ => c.ArrId
        }).Where(id => id.HasValue).Select(id => id!.Value).Distinct().Order();
        var failureSubject = ownerIds == null ? "" : string.Join(",", ownerIds);
        try
        {
            switch (config.Type.ToLowerInvariant())
            {
                case "radarr":
                    var aliases = runtimeConfig == null ? [] : RadarrSearchReceipt.ManagedAliases(runtimeConfig, config);
                    if (aliases.Length > 0 && !instance.Equals(aliases[0], StringComparison.OrdinalIgnoreCase))
                    {
                        var issue = RadarrSearchReceipt.AliasIssue(instance, aliases[0]);
                        logger.LogWarning("{Impact}", issue.Impact);
                        if (issues != null) await issues.ReportAsync(issue, ct);
                        return false;
                    }
                    var profileAliases = runtimeConfig == null ? [] : RadarrSearchReceipt.ProfileAliases(runtimeConfig, config);
                    var ids = candidates?.Select(candidate => candidate.ArrId).Distinct().ToArray()
                        ?? (profileAliases.Length < 2 ? [] : await db.Movies.Where(movie => movie.ArrInstance == instance
                            && movie.OriginalProfileId != null).Select(movie => movie.ArrId).ToArrayAsync(ct));
                    if (await RadarrSearchReceipt.HasAliasProfileAsync(db, instance, profileAliases, ids, ct))
                        throw new IOException("A Radarr alias still owns a saved temporary profile for this movie.");
                    var r = new RadarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
                    return await ProcessAsync<MoviesFilesModel>(instance, config, candidates?.Select(c => c.ArrId).ToHashSet(), cutoff,
                        async id => await r.GetMovieAsync(id, ct) is { } media && media.Id == id
                            ? (media.QualityProfileId, media.TmdbId > 0 ? media.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) : null) : (null, null),
                        r.GetQualityProfilesAsync, (id, profile, expected, media) => r.UpdateMovieQualityProfileAsync(id, profile, ct, expected, media), ct);
                case "sonarr":
                    var s = new SonarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
                    return await ProcessAsync<SeriesFilesModel>(instance, config, candidates?.Where(c => c.SeriesId.HasValue).Select(c => c.SeriesId!.Value).ToHashSet(), cutoff,
                        async id => await s.GetSeriesAsync(id, ct) is { } media && media.Id == id
                            ? (media.QualityProfileId, media.TvdbId > 0 ? media.TvdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) : null) : (null, null),
                        s.GetQualityProfilesAsync, (id, profile, expected, media) => s.UpdateSeriesQualityProfileAsync(id, profile, ct, expected, media), ct);
                case "lidarr":
                    var l = new LidarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
                    return await ProcessAsync<ArtistFilesModel>(instance, config, candidates?.Where(c => c.ArtistId.HasValue).Select(c => c.ArtistId!.Value).ToHashSet(), cutoff,
                        async id => await l.GetArtistAsync(id, ct) is { } media && media.Id == id
                            ? (media.QualityProfileId, media.ForeignArtistId) : (null, null),
                        l.GetQualityProfilesAsync, (id, profile, expected, media) => UpdateLidarrAsync(l, instance, id, expected, profile, media, ct), ct);
                case "readarr":
                    var b = new ReadarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
                    return await ProcessAsync<AuthorFilesModel>(instance, config, candidates?.Where(c => c.AuthorId.HasValue).Select(c => c.AuthorId!.Value).ToHashSet(), cutoff,
                        async id => await b.GetAuthorAsync(id, ct) is { } media && media.Id == id
                            ? (media.QualityProfileId, media.ForeignAuthorId) : (null, null),
                        b.GetQualityProfilesAsync, (id, profile, expected, media) => b.UpdateAuthorQualityProfileAsync(id, profile, ct, expected, media), ct);
                default: return false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Profile {Operation} failed for {Instance}; recovery evidence retained", subject, instance);
            if (issues != null) await issues.ReportAsync(Issue(instance, subject, failureSubject).WithEvidence(DiagnosticText.Error(ex)).WithFailure(ex, "Arr", "quality profile"), ct);
            return false;
        }
    }

    private async Task<bool> UpdateLidarrAsync(LidarrClient client, string instance, int artist, int before, int after, string media,
        CancellationToken ct)
    {
        var revision = runtimeConfig?.GetComponentRevision(instance);
        HashSet<(int Id, string ForeignId)>? inherited = null;
        if (lidarrTransitions != null && revision is { } current)
        {
            // Supersede any old observation before a new remote attempt.
            lidarrTransitions.Discard(instance, artist);
            if (before != after && runtimeConfig!.GetLatestComponentRevision(instance) == current)
            {
                try
                {
                    using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probe.CancelAfter(TimeSpan.FromSeconds(5));
                    var albums = await client.GetAlbumsAsync(artist, probe.Token);
                    if (albums.Count is > 0 and <= 256
                        && albums.All(a => a is { Id: > 0 } && a.ArtistId == artist
                            && a.Artist?.Id == artist && a.Artist.QualityProfileId == before && !string.IsNullOrWhiteSpace(a.ForeignAlbumId))
                        && albums.Select(a => a.Id).Distinct().Count() == albums.Count
                        && albums.Select(a => a.ForeignAlbumId).Distinct(StringComparer.Ordinal).Count() == albums.Count)
                        inherited = albums.Where(a => a.QualityProfileId == null).Select(a => (a.Id, a.ForeignAlbumId)).ToHashSet();
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "Lidarr album inheritance is unknown for {Instance}/{Artist}", instance, artist);
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        // Do not replay a possibly accepted PUT without the outer retry's fresh expected-profile read.
        var acknowledged = await client.UpdateArtistQualityProfileAsync(artist, after, ct, before, singleSubmission: true, expectedMedia: media);
        if (acknowledged && inherited is { Count: > 0 } && revision is { } observed
            && runtimeConfig!.GetLatestComponentRevision(instance) == observed)
            lidarrTransitions!.Remember(instance, artist, new(observed, before, after, inherited, System.Diagnostics.Stopwatch.GetTimestamp()));
        return acknowledged;
    }

    internal static string BindingPrefix(ArrInstanceConfig config) => config.Type.ToLowerInvariant() + ":" + ArrActivityTracking.ServerKey(config) + ":";

    // All four catalog owners use the same mapped recovery columns and failure rules.
    private async Task<bool> ProcessAsync<T>(string instance, ArrInstanceConfig config, HashSet<int>? ids, DateTime? cutoff,
        Func<int, Task<(int? Profile, string? Media)>> read, Func<CancellationToken, Task<List<QualityProfile>>> profiles, Func<int, int, int, string, Task<bool>> update, CancellationToken ct) where T : class
    {
        var server = BindingPrefix(config);
        var query = db.Set<T>().Where(e => EF.Property<string>(e, "ArrInstance") == instance);
        if (ids != null) query = query.Where(e => ids.Contains(EF.Property<int>(e, "ArrId")));
        else query = query.Where(e => EF.Property<int?>(e, "OriginalProfileId") != null);
        if (cutoff != null) query = query.Where(e => EF.Property<DateTime?>(e, "LastProfileSwitchTime") < cutoff);
        var rows = await query.ToListAsync(ct);
        if (ids != null && rows.Count != ids.Count) throw new InvalidOperationException("Profile owner is absent from the catalog.");
        List<QualityProfile>? available = null;
        var missingNames = new List<(int ProfileId, int EntryId)>();
        void QueueNameRefresh(object row, int profile, List<EpisodeFilesModel> episodes)
        {
            if (row is MoviesFilesModel movie) missingNames.Add((profile, movie.EntryId));
            else missingNames.AddRange(episodes.Select(episode => (profile, episode.EntryId)));
        }
        var ok = true;
        foreach (var row in rows)
        {
            using var failureObservation = FailureObservation.Begin();
            var entry = db.Entry(row);
            var id = entry.Property<int>("ArrId").CurrentValue;
            using var logScope = logger.BeginScope(new Dictionary<string, object> { ["ProcessInstance"] = instance, ["MediaId"] = id, ["Operation"] = ids == null ? "ProfileRestore" : "ProfilePrepare" });
            var original = entry.Property<int?>("OriginalProfileId");
            var temporary = entry.Property<int?>("CurrentProfileId");
            var binding = entry.Property<string?>("ProfileRecoveryBinding");
            var switchedAt = entry.Property<DateTime?>("LastProfileSwitchTime");
            var issue = Issue(instance, ids == null ? "restore" : "prepare", id.ToString());
            var confirmedEpisodes = new List<EpisodeFilesModel>();
            var catalogRebased = false;
            try
            {
                var legacyPrepare = ids != null && original.CurrentValue.HasValue && string.IsNullOrEmpty(binding.CurrentValue);
                if (original.CurrentValue.HasValue && !legacyPrepare && binding.CurrentValue?.StartsWith(server, StringComparison.Ordinal) != true)
                    throw new InvalidOperationException("Saved profile intent has no verified Arr endpoint or belongs to a different endpoint; manual reconciliation required.");
                var (profile, media) = await read(id);
                var observed = profile ?? throw new IOException("Current Arr profile is unknown.");
                if (string.IsNullOrWhiteSpace(media)) throw new IOException("Arr media identity is unknown.");
                var verifiedBinding = server + media;
                if (original.CurrentValue.HasValue && !legacyPrepare && binding.CurrentValue != verifiedBinding)
                    throw new InvalidOperationException("Saved profile intent belongs to different Arr media; manual reconciliation required.");
                if (legacyPrepare)
                {
                    ValidateCatalogMedia(row, media);
                    available ??= await profiles(ct);
                    var main = available.SingleOrDefault(p => p.Id == original.CurrentValue);
                    if (main == null || !config.Search.QualityProfileMappings.TryGetValue(main.Name, out var targetName))
                        throw new InvalidOperationException("Legacy profile intent does not match a configured main profile.");
                    var target = available.SingleOrDefault(p => p.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new IOException("Configured temporary quality profile is absent.");
                    // A fresh missing search may establish a new intent from current policy; it must not guess a prior restoration.
                    if (target.Id == main.Id || (observed != main.Id && (observed != temporary.CurrentValue || observed != target.Id
                        || config.Search.QualityProfileMappings.Count(pair => pair.Value.Equals(target.Name, StringComparison.OrdinalIgnoreCase)) != 1
                        || config.Search.QualityProfileMappings.ContainsKey(target.Name))))
                        throw new InvalidOperationException("Legacy profile intent cannot be reconciled with the current profile mapping; manual reconciliation required.");
                    binding.CurrentValue = verifiedBinding;
                    temporary.CurrentValue = target.Id;
                    switchedAt.CurrentValue = DateTime.UtcNow;
                    await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                    await WorkerHistory.RecordAsync(new()
                    {
                        Type = "temp-profile",
                        SubjectType = "profile",
                        SubjectId = id.ToString(),
                        Outcome = "completed",
                        Summary = "Reconciled legacy temporary profile using current configuration",
                        Details = System.Text.Json.JsonSerializer.Serialize(new { operation = "reconcile", mainProfileId = main.Id, temporaryProfileId = target.Id })
                    });
                }
                logger.LogTrace("Profile decision: observed={Observed}; original={Original}; temporary={Temporary}; lastSwitch={LastSwitch:O}; restoreBefore={Cutoff:O}; retryLimit={RetryLimit}",
                    observed, original.CurrentValue, temporary.CurrentValue, switchedAt.CurrentValue, cutoff, config.Search.ProfileSwitchRetryAttempts);
                if (original.CurrentValue.HasValue)
                {
                    if (observed != original.CurrentValue && observed != temporary.CurrentValue)
                        throw new InvalidOperationException("Arr profile changed outside Torrentarr; manual reconciliation required.");
                    if (ids == null)
                    {
                        if (observed != original.CurrentValue)
                        {
                            if (!await RetryAsync(() => update(id, original.CurrentValue.Value, observed, media), config, ct))
                                throw new IOException("Arr did not confirm profile restoration.");
                            catalogRebased = await RecordConfirmedProfileAsync(row, observed, original.CurrentValue.Value,
                                null, confirmedEpisodes, ct);
                        }
                        temporary.CurrentValue = original.CurrentValue;
                        original.CurrentValue = null;
                        binding.CurrentValue = null;
                        switchedAt.CurrentValue = null;
                        await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                        if (catalogRebased && temporary.CurrentValue is { } restoredId)
                            QueueNameRefresh(row, restoredId, confirmedEpisodes);
                        if (issues != null) await issues.ResolveAsync(Issue(instance, "prepare", id.ToString()), ct);
                    }
                    else if (observed == original.CurrentValue)
                    {
                        if (!temporary.CurrentValue.HasValue || !await RetryAsync(() => update(id, temporary.CurrentValue.Value, observed, media), config, ct))
                            throw new IOException("Arr did not confirm temporary profile preparation.");
                        var targetId = temporary.CurrentValue.Value;
                        var name = available?.FirstOrDefault(p => p.Id == targetId)?.Name;
                        catalogRebased = await RecordConfirmedProfileAsync(row, observed, targetId, name, confirmedEpisodes, ct);
                        if (catalogRebased)
                        {
                            await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                            if (name == null) QueueNameRefresh(row, targetId, confirmedEpisodes);
                        }
                    }
                }
                else if (ids != null)
                {
                    ValidateCatalogMedia(row, media);

                    available ??= await profiles(ct);
                    var currentName = available.FirstOrDefault(p => p.Id == observed)?.Name
                        ?? throw new IOException("Current quality profile is absent from Arr profiles.");
                    if (!config.Search.QualityProfileMappings.TryGetValue(currentName, out var targetName))
                    {
                        logger.LogInformation("Temporary profile skipped for {Instance}/{Id}: no mapping for {Profile}", instance, id, currentName);
                        continue;
                    }
                    var target = available.FirstOrDefault(p => p.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new IOException("Configured temporary quality profile is absent.");
                    if (target.Id == observed)
                    {
                        logger.LogInformation("Temporary profile unchanged for {Instance}/{Id}: already using {Profile}", instance, id, currentName);
                        continue;
                    }
                    binding.CurrentValue = verifiedBinding;
                    original.CurrentValue = observed;
                    temporary.CurrentValue = target.Id;
                    switchedAt.CurrentValue = DateTime.UtcNow;
                    // Commit intent first. A crash or uncertain PUT must never lose the original profile.
                    await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                    if (!await RetryAsync(() => update(id, target.Id, observed, media), config, ct)) throw new IOException("Arr did not confirm temporary profile preparation.");
                    catalogRebased = await RecordConfirmedProfileAsync(row, observed, target.Id, target.Name, confirmedEpisodes, ct);
                    if (catalogRebased)
                        await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                }
                logger.LogInformation("Profile operation completed for {Instance}/{Id}: operation={Operation}, observedProfile={Profile}", instance, id, ids == null ? "restore" : "prepare", observed);
                if (issues != null) await issues.ResolveAsync(issue, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RestoreUnsavedProfiles(row, catalogRebased, confirmedEpisodes);
                throw;
            }
            catch (Exception ex)
            {
                RestoreUnsavedProfiles(row, catalogRebased, confirmedEpisodes);
                ok = false;
                // Discard uncommitted local changes, including a failed restoration save.
                entry.State = EntityState.Detached;
                logger.LogWarning(ex, "Profile operation failed for {Instance}/{Id}; search skipped and evidence preserved", instance, id);
                if (issues != null) await issues.ReportAsync(issue.WithEvidence($"Subject={id}; operation={issue.Code}; {DiagnosticText.Error(ex)}").WithFailure(failureObservation.Failure ?? FailureDiagnostics.FromException(ex, "Arr", "quality profile")), ct);
            }
        }
        if (ok && issues != null) await issues.ResolveAsync(Issue(instance, ids == null ? "restore" : "prepare", ids == null ? "" : string.Join(",", ids.Order())), ct);
        if (missingNames.Count > 0) await RefreshProfileNamesAsync<T>(instance, missingNames, available, profiles, ct);
        return ok;
    }

    private static void ValidateCatalogMedia(object row, string media)
    {
        var catalogMediaId = row switch
        {
            MoviesFilesModel movie => (int?)movie.TmdbId,
            SeriesFilesModel series => series.TvdbId,
            _ => null
        };
        if (catalogMediaId.HasValue && (catalogMediaId.Value <= 0
            || media != catalogMediaId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            throw new IOException("Arr media identity does not match the catalog; refresh the catalog before preparing a temporary profile.");
    }

    private async Task RefreshProfileNamesAsync<T>(string instance, List<(int ProfileId, int EntryId)> missingNames,
        List<QualityProfile>? available, Func<CancellationToken, Task<List<QualityProfile>>> profiles, CancellationToken ct)
    {
        // The switch intent and cached IDs are already durable. Names are optional display metadata.
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            available ??= await profiles(lookup.Token);
            foreach (var group in missingNames.GroupBy(row => row.ProfileId))
            {
                var name = available.FirstOrDefault(profile => profile.Id == group.Key)?.Name;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var profileId = group.Key;
                var entries = group.Select(row => row.EntryId).ToArray();
                if (typeof(T) == typeof(MoviesFilesModel))
                    await db.Movies.Where(row => row.ArrInstance == instance && entries.Contains(row.EntryId)
                        && row.QualityProfileId == profileId && row.QualityProfileName == null)
                        .ExecuteUpdateAsync(set => set.SetProperty(row => row.QualityProfileName, name), lookup.Token);
                else
                    await db.Episodes.Where(row => row.ArrInstance == instance && entries.Contains(row.EntryId)
                        && row.QualityProfileId == profileId && row.QualityProfileName == null)
                        .ExecuteUpdateAsync(set => set.SetProperty(row => row.QualityProfileName, name), lookup.Token);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Unable to resolve quality profile names for {Instance}", instance);
        }
    }

    // Keep cached profile IDs in step with an acknowledged write, without resetting search progress.
    private async Task<bool> RecordConfirmedProfileAsync(object row, int observed, int target,
        string? targetName, List<EpisodeFilesModel> confirmedEpisodes, CancellationToken ct)
    {
        if (row is MoviesFilesModel movie && movie.QualityProfileId == observed)
        {
            movie.QualityProfileId = target;
            movie.QualityProfileName = targetName;
            return true;
        }

        if (row is not SeriesFilesModel series) return false;
        // Sonarr episodes always inherit their owning series profile.
        var episodes = await db.Episodes.Where(e => e.ArrInstance == series.ArrInstance
            && e.SeriesId == series.EntryId && e.ArrSeriesId == series.ArrId
            && e.QualityProfileId == observed).ToListAsync(ct);
        confirmedEpisodes.AddRange(episodes.Where(e => e.QualityProfileId == observed));
        foreach (var episode in confirmedEpisodes)
        {
            episode.QualityProfileId = target;
            episode.QualityProfileName = targetName;
        }
        return confirmedEpisodes.Count > 0;
    }

    private void RestoreUnsavedProfiles(object row, bool catalogRebased, List<EpisodeFilesModel> confirmedEpisodes)
    {
        if (catalogRebased && row is MoviesFilesModel) Restore(row);
        foreach (var episode in confirmedEpisodes) Restore(episode);

        void Restore(object item)
        {
            var entry = db.Entry(item);
            foreach (var field in new[] { nameof(MoviesFilesModel.QualityProfileId), nameof(MoviesFilesModel.QualityProfileName) })
            {
                var property = entry.Property(field);
                property.CurrentValue = property.OriginalValue;
                property.IsModified = false;
            }
        }
    }

    private static OperationalIssueReport Issue(string instance, string operation, string id = "") => new(
        "profile." + operation, "automation", operation == "restore" ? "Quality profile could not be restored" : "Search skipped: quality profile preparation failed",
        "The affected search is held back. Saved original profiles are preserved; an unrelated profile will not be overwritten.",
        "Check Arr connectivity, profile mappings and database health. Reconcile manual profile changes before retrying.", ArrInstance: instance, SubjectType: "profile", SubjectId: id, Target: "config");

    private async Task<bool> RetryAsync(Func<Task<bool>> action, ArrInstanceConfig config, CancellationToken ct)
    {
        var attempts = Math.Max(1, config.Search.ProfileSwitchRetryAttempts);
        for (var i = 0; i < attempts; i++)
        {
            logger.LogDebug("Profile request attempt {Attempt}/{MaximumAttempts}", i + 1, attempts);
            try
            {
                var accepted = await action();
                logger.LogDebug("Profile request attempt {Attempt}/{MaximumAttempts}: accepted={Accepted}", i + 1, attempts, accepted);
                if (accepted) return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning(ex, "Profile request failed (attempt {Attempt})", i + 1); }
            if (i + 1 < attempts)
            {
                logger.LogDebug("Profile request retry scheduled: delay=1000ms; nextAttempt={Attempt}/{MaximumAttempts}", i + 2, attempts);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        return false;
    }
}

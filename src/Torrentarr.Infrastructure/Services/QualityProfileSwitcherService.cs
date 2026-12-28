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
    private const string StartupRestorePrefix = "startup:";

    private static DateTime? StartupRestoreCutoff(string subject)
        => subject.StartsWith(StartupRestorePrefix, StringComparison.Ordinal)
            && long.TryParse(subject.AsSpan(StartupRestorePrefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var ticks)
            && ticks > 0 && ticks <= DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;

    public async Task ForceResetAllTempProfilesAsync(string instanceName, ArrInstanceConfig config, CancellationToken ct = default)
    {
        if (!config.Search.ForceResetTempProfiles && config.Search.UseTempForMissing) return;
        var cutoff = DateTime.UtcNow;
        var aggregate = StartupRestorePrefix + cutoff.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (await RunAsync(instanceName, config, null, cutoff, ct, aggregateSubject: aggregate) && issues != null)
        {
            var previous = await db.OperationalIssues.AsNoTracking().Where(i => i.ArrInstance == instanceName
                && i.SubjectType == "profile" && i.Code == "profile.restore" && i.ResolvedAt == null)
                .Select(i => i.SubjectId).ToListAsync(ct);
            foreach (var subject in previous.Where(id => StartupRestoreCutoff(id) is { } earlier && earlier < cutoff))
                await issues.ResolveAsync(Issue(instanceName, "restore", subject), ct);
        }
    }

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

    internal async Task RetryStuckProfilesAsync(string instance, ArrInstanceConfig config, IReadOnlyList<QualityProfile> profiles, CancellationToken ct)
    {
        // A configuration change can invalidate receipts for already searched/imported media too.
        // Re-establish verifiable local bindings before deciding whether any new search or restore is eligible.
        var endpointOwners = config.Type.ToLowerInvariant() switch
        {
            "radarr" => await StaleProfileOwnersAsync<MoviesFilesModel>(instance, config, profiles, ct, endpointOnly: true),
            "sonarr" => await StaleProfileOwnersAsync<SeriesFilesModel>(instance, config, profiles, ct, endpointOnly: true),
            "lidarr" => await StaleProfileOwnersAsync<ArtistFilesModel>(instance, config, profiles, ct, endpointOnly: true),
            "readarr" => await StaleProfileOwnersAsync<AuthorFilesModel>(instance, config, profiles, ct, endpointOnly: true),
            _ => []
        };
        if (endpointOwners.Count > 0)
            await RunAsync(instance, config, null, null, ct, profiles, endpointOwners.ToHashSet(), rebindOnly: true);

        var activeQuery = db.OperationalIssues.AsNoTracking().Where(i => i.ArrInstance == instance && i.ResolvedAt == null
            && i.SubjectType == "profile" && (i.Code == "profile.prepare" || i.Code == "profile.restore"))
            .Select(i => new { i.Code, i.SubjectId });
        var active = await activeQuery.ToListAsync(ct);
        var now = DateTime.UtcNow;
        var startupRestores = active.Where(i => i.Code == "profile.restore")
            .Select(i => (i.SubjectId, Cutoff: StartupRestoreCutoff(i.SubjectId)))
            .Where(i => i.Cutoff is { } cutoff && cutoff <= now).OrderByDescending(i => i.Cutoff).ToArray();
        var startupOwners = new HashSet<int>();
        if ((config.Search.ForceResetTempProfiles || !config.Search.UseTempForMissing) && startupRestores.Length > 0)
        {
            // A later actual startup may explicitly cover an earlier cohort. Ordinary retries never advance its cutoff.
            var latest = startupRestores[0];
            var cutoff = latest.Cutoff!.Value;
            startupOwners = (config.Type.ToLowerInvariant() switch
            {
                "radarr" => await StartupOwnersAsync<MoviesFilesModel>(instance, cutoff, ct),
                "sonarr" => await StartupOwnersAsync<SeriesFilesModel>(instance, cutoff, ct),
                "lidarr" => await StartupOwnersAsync<ArtistFilesModel>(instance, cutoff, ct),
                "readarr" => await StartupOwnersAsync<AuthorFilesModel>(instance, cutoff, ct),
                _ => []
            }).ToHashSet();
            if (await RunAsync(instance, config, null, cutoff, ct, profiles, startupOwners, aggregateSubject: latest.SubjectId) && issues != null)
                foreach (var earlier in startupRestores.Skip(1))
                    await issues.ResolveAsync(Issue(instance, "restore", earlier.SubjectId), ct);
            active = await activeQuery.ToListAsync(ct);
        }
        // Old unscoped aggregate failures have no reliable startup cutoff. Do not expand an ambiguous failure
        // into a full retry; leave the normal configured restore policy to handle its own aggregate scope.
        HashSet<int> Subjects(string code) => active.Where(i => i.Code == code)
            .Select(i => int.TryParse(i.SubjectId, out var id) && id > 0 && i.SubjectId == id.ToString() ? id : 0)
            .Where(id => id > 0).ToHashSet();
        var groups = await ProfileGroupRecovery.ReadAsync(db, instance, BindingPrefix(config), ct);
        await groups.ResolveCompletedAsync(issues, ct);
        var restores = config.Type.ToLowerInvariant() switch
        {
            "radarr" => await groups.EligibleOwnersAsync<MoviesFilesModel>(instance, ct),
            "sonarr" => await groups.EligibleOwnersAsync<SeriesFilesModel>(instance, ct),
            "lidarr" => await groups.EligibleOwnersAsync<ArtistFilesModel>(instance, ct),
            "readarr" => await groups.EligibleOwnersAsync<AuthorFilesModel>(instance, ct),
            _ => []
        };
        restores.ExceptWith(startupOwners);
        if (restores.Count > 0)
            await RunAsync(instance, config, null, null, ct, profiles, restores, historicalGroupRecovery: true);
        var prepareGroups = await ProfileGroupRecovery.ReadAsync(db, instance, BindingPrefix(config), ct, prepare: true);
        await prepareGroups.ResolveCompletedAsync(issues, ct);
        var groupedPrepares = config.Type.ToLowerInvariant() switch
        {
            "radarr" => await prepareGroups.EligibleOwnersAsync<MoviesFilesModel>(instance, ct),
            "sonarr" => await prepareGroups.EligibleOwnersAsync<SeriesFilesModel>(instance, ct),
            "lidarr" => await prepareGroups.EligibleOwnersAsync<ArtistFilesModel>(instance, ct),
            "readarr" => await prepareGroups.EligibleOwnersAsync<AuthorFilesModel>(instance, ct),
            _ => []
        };
        groupedPrepares.ExceptWith(restores);
        groupedPrepares.ExceptWith(startupOwners);
        Task VerifyPreparedOwnersAsync() => groupedPrepares.Count == 0 ? Task.CompletedTask
            : RunAsync(instance, config, groupedPrepares.Select(id => new SearchCandidate
            {
                ArrId = id,
                SeriesId = id,
                ArtistId = id,
                AuthorId = id
            }).ToList(), null, ct, profiles, historicalGroupRecovery: true, verifyOnlyHistoricalPreparation: true);
        if (!config.Search.UseTempForMissing || !config.Search.SearchMissing || config.Search.DoUpgradeSearch || config.ProcessingOnly)
        {
            await VerifyPreparedOwnersAsync();
            return;
        }
        var prepares = Subjects("profile.prepare");
        prepares.ExceptWith(restores);
        // Old receipts can be stranded before a per-item error is recorded (for example after a config edit).
        var stale = config.Type.ToLowerInvariant() switch
        {
            "radarr" => await StaleProfileOwnersAsync<MoviesFilesModel>(instance, config, profiles, ct),
            "sonarr" => await StaleProfileOwnersAsync<SeriesFilesModel>(instance, config, profiles, ct),
            "lidarr" => await StaleProfileOwnersAsync<ArtistFilesModel>(instance, config, profiles, ct),
            "readarr" => await StaleProfileOwnersAsync<AuthorFilesModel>(instance, config, profiles, ct),
            _ => []
        };
        prepares.UnionWith(stale.Where(id => !restores.Contains(id)));
        // Retry independent owners without repeating this cycle's startup cohort.
        prepares.ExceptWith(startupOwners);
        var unmonitored = config.Search.Unmonitored;
        // Retry only previously held, still-eligible missing content; do not prepare unrelated catalog items.
        async Task<List<SearchCandidate>> CandidatesForAsync(HashSet<int> ownerIds) => config.Type.ToLowerInvariant() switch
        {
            "radarr" => await db.Movies.AsNoTracking().Where(m => m.ArrInstance == instance && ownerIds.Contains(m.ArrId)
                && !m.HasFile && !m.Searched && (unmonitored || m.Monitored) && m.Reason == "Missing")
                .Select(m => new SearchCandidate { ArrId = m.ArrId, Reason = "Missing" }).ToListAsync(ct),
            "sonarr" => SonarrSearchScope.Candidates(await db.Episodes.AsNoTracking().Where(e => e.ArrInstance == instance
                && ownerIds.Contains(e.ArrSeriesId)).ToListAsync(ct), config.Search, DateTime.UtcNow).Where(c => c.Reason == "Missing").ToList(),
            "lidarr" => await db.Albums.AsNoTracking().Where(a => a.ArrInstance == instance && ownerIds.Contains(a.ArrArtistId)
                && !a.HasFile && !a.Searched && (unmonitored || a.Monitored) && a.Reason == "Missing")
                .Select(a => new SearchCandidate { ArrId = a.ArrId, ArtistId = a.ArrArtistId, Reason = "Missing" }).ToListAsync(ct),
            "readarr" => await db.Books.AsNoTracking().Where(b => b.ArrInstance == instance && ownerIds.Contains(b.ArrAuthorId)
                && !b.HasFile && !b.Searched && (unmonitored || b.Monitored) && b.Reason == "Missing")
                .Select(b => new SearchCandidate { ArrId = b.ArrId, AuthorId = b.ArrAuthorId, Reason = "Missing" }).ToListAsync(ct),
            _ => []
        };
        int OwnerId(SearchCandidate candidate) => config.Type.ToLowerInvariant() switch
        {
            "sonarr" => candidate.SeriesId ?? 0,
            "lidarr" => candidate.ArtistId ?? 0,
            "readarr" => candidate.AuthorId ?? 0,
            _ => candidate.ArrId
        };
        if (prepares.Count > 0)
        {
            var candidates = await CandidatesForAsync(prepares);
            if (candidates.Count > 0) await RunAsync(instance, config, candidates, null, ct, profiles);
            groupedPrepares.ExceptWith(candidates.Select(OwnerId));
        }
        if (groupedPrepares.Count > 0)
        {
            var candidates = await CandidatesForAsync(groupedPrepares);
            if (candidates.Count > 0)
            {
                await RunAsync(instance, config, candidates, null, ct, profiles, historicalGroupRecovery: true);
                groupedPrepares.ExceptWith(candidates.Select(OwnerId));
            }
        }
        // Catalog items no longer eligible for a new search may still have a verified old prepared receipt.
        await VerifyPreparedOwnersAsync();
    }

    private static IQueryable<T> BeforeStartup<T>(IQueryable<T> query, DateTime cutoff) where T : class
        => query.Where(e => EF.Property<DateTime?>(e, "LastProfileSwitchTime") == null
            || EF.Property<DateTime?>(e, "LastProfileSwitchTime") < cutoff);

    private Task<List<int>> StartupOwnersAsync<T>(string instance, DateTime cutoff, CancellationToken ct) where T : class
        => BeforeStartup(db.Set<T>().AsNoTracking().Where(e => EF.Property<string>(e, "ArrInstance") == instance
            && EF.Property<int?>(e, "OriginalProfileId") != null), cutoff).Select(e => EF.Property<int>(e, "ArrId")).ToListAsync(ct);

    private async Task<List<int>> StaleProfileOwnersAsync<T>(string instance, ArrInstanceConfig config, IReadOnlyList<QualityProfile> profiles, CancellationToken ct, bool endpointOnly = false) where T : class
    {
        var rows = await db.Set<T>().AsNoTracking().Where(e => EF.Property<string>(e, "ArrInstance") == instance
            && EF.Property<int?>(e, "OriginalProfileId") != null)
            .Select(e => new
            {
                Id = EF.Property<int>(e, "ArrId"),
                Main = EF.Property<int?>(e, "OriginalProfileId"),
                Temp = EF.Property<int?>(e, "CurrentProfileId"),
                Binding = EF.Property<string?>(e, "ProfileRecoveryBinding")
            }).ToListAsync(ct);
        var server = BindingPrefix(config);
        // Only movie/series catalog rows independently store stable external IDs for unbound legacy receipts.
        var catalogIdentity = typeof(T) == typeof(MoviesFilesModel) || typeof(T) == typeof(SeriesFilesModel);
        if (endpointOnly)
            return rows.Where(row => string.IsNullOrEmpty(row.Binding) ? catalogIdentity : !row.Binding.StartsWith(server, StringComparison.Ordinal))
                .Select(row => row.Id).Where(id => id > 0).ToList();
        var mappings = profiles.Where(p => config.Search.QualityProfileMappings.ContainsKey(p.Name))
            .ToDictionary(p => p.Id, p => profiles.Where(t => t.Name.Equals(config.Search.QualityProfileMappings[p.Name], StringComparison.OrdinalIgnoreCase))
                .Select(t => (int?)t.Id).Take(2).ToArray());
        return rows.Where(row => string.IsNullOrEmpty(row.Binding) || !row.Binding.StartsWith(server, StringComparison.Ordinal)
                || !mappings.TryGetValue(row.Main!.Value, out var target) || target.Length != 1 || target[0] != row.Temp)
            .Select(row => row.Id).Where(id => id > 0).ToList();
    }

    private async Task<bool> RunAsync(string instance, ArrInstanceConfig config, List<SearchCandidate>? candidates, DateTime? cutoff, CancellationToken ct,
        IReadOnlyList<QualityProfile>? verifiedProfiles = null, HashSet<int>? recoveryIds = null, bool rebindOnly = false,
        string aggregateSubject = "", bool historicalGroupRecovery = false, bool verifyOnlyHistoricalPreparation = false)
    {
        var subject = candidates == null && !rebindOnly ? "restore" : "prepare";
        using var history = WorkerHistory.ForProfileOperation(subject);
        var ownerIds = candidates?.Select(c => config.Type.ToLowerInvariant() switch
        {
            "sonarr" => c.SeriesId,
            "lidarr" => c.ArtistId,
            "readarr" => c.AuthorId,
            _ => c.ArrId
        }).Where(id => id.HasValue).Select(id => id!.Value).Distinct().Order();
        var failureSubject = ownerIds != null ? string.Join(",", ownerIds) : aggregateSubject.Length > 0 || recoveryIds == null
            ? aggregateSubject : string.Join(",", recoveryIds.Order());
        try
        {
            switch (config.Type.ToLowerInvariant())
            {
                case "radarr":
                    {
                        var aliases = runtimeConfig == null ? [] : RadarrSearchReceipt.ManagedAliases(runtimeConfig, config);
                        if (aliases.Length > 0 && !instance.Equals(aliases[0], StringComparison.OrdinalIgnoreCase))
                        {
                            var issue = RadarrSearchReceipt.AliasIssue(instance, aliases[0]);
                            logger.LogWarning("{Impact}", issue.Impact);
                            if (issues != null) await issues.ReportAsync(issue, ct);
                            return false;
                        }
                        var profileAliases = runtimeConfig == null ? [] : RadarrSearchReceipt.ProfileAliases(runtimeConfig, config);
                        var startupCutoff = StartupRestoreCutoff(aggregateSubject);
                        var ids = candidates?.Select(candidate => candidate.ArrId).Distinct().ToArray() ?? recoveryIds?.ToArray()
                            ?? (profileAliases.Length < 2 ? [] : await db.Movies.Where(movie => movie.ArrInstance == instance
                                && movie.OriginalProfileId != null && (startupCutoff == null || movie.LastProfileSwitchTime == null
                                    || movie.LastProfileSwitchTime < startupCutoff)).Select(movie => movie.ArrId).ToArrayAsync(ct));
                        var aliasConflicts = await RadarrSearchReceipt.AliasProfileIdsAsync(db, instance, profileAliases, ids, ct);
                        using var r = new RadarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
                        return await ProcessAsync<MoviesFilesModel>(instance, config, candidates?.Select(c => c.ArrId).ToHashSet(), cutoff,
                            async id => await r.GetMovieAsync(id, ct) is { } media && media.Id == id
                                ? (media.QualityProfileId, media.TmdbId > 0 ? media.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) : null) : (null, null),
                            r.GetQualityProfilesAsync, (id, profile, expected, media) => r.UpdateMovieQualityProfileAsync(id, profile, ct, expected, media), ct, verifiedProfiles, recoveryIds, rebindOnly, aggregateSubject, historicalGroupRecovery, verifyOnlyHistoricalPreparation, aliasConflicts);
                    }
                case "sonarr":
                    {
                        using var s = new SonarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
                        return await ProcessAsync<SeriesFilesModel>(instance, config, candidates?.Where(c => c.SeriesId.HasValue).Select(c => c.SeriesId!.Value).ToHashSet(), cutoff,
                            async id => await s.GetSeriesAsync(id, ct) is { } media && media.Id == id
                                ? (media.QualityProfileId, media.TvdbId > 0 ? media.TvdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) : null) : (null, null),
                            s.GetQualityProfilesAsync, (id, profile, expected, media) => s.UpdateSeriesQualityProfileAsync(id, profile, ct, expected, media), ct, verifiedProfiles, recoveryIds, rebindOnly, aggregateSubject, historicalGroupRecovery, verifyOnlyHistoricalPreparation);
                    }
                case "lidarr":
                    {
                        using var l = new LidarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
                        return await ProcessAsync<ArtistFilesModel>(instance, config, candidates?.Where(c => c.ArtistId.HasValue).Select(c => c.ArtistId!.Value).ToHashSet(), cutoff,
                            async id => await l.GetArtistAsync(id, ct) is { } media && media.Id == id
                                ? (media.QualityProfileId, media.ForeignArtistId) : (null, null),
                            l.GetQualityProfilesAsync, (id, profile, expected, media) => UpdateLidarrAsync(l, instance, id, expected, profile, media, ct), ct, verifiedProfiles, recoveryIds, rebindOnly, aggregateSubject, historicalGroupRecovery, verifyOnlyHistoricalPreparation);
                    }
                case "readarr":
                    {
                        using var b = new ReadarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
                        return await ProcessAsync<AuthorFilesModel>(instance, config, candidates?.Where(c => c.AuthorId.HasValue).Select(c => c.AuthorId!.Value).ToHashSet(), cutoff,
                            async id => await b.GetAuthorAsync(id, ct) is { } media && media.Id == id
                                ? (media.QualityProfileId, media.ForeignAuthorId) : (null, null),
                            b.GetQualityProfilesAsync, (id, profile, expected, media) => b.UpdateAuthorQualityProfileAsync(id, profile, ct, expected, media), ct, verifiedProfiles, recoveryIds, rebindOnly, aggregateSubject, historicalGroupRecovery, verifyOnlyHistoricalPreparation);
                    }
                default: return false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Profile {Operation} failed for {Instance}; recovery evidence retained", subject, instance);
            if (issues != null && !historicalGroupRecovery)
            {
                // New batch failures are represented per owner; keep real startup scopes intact.
                var failedOwners = ownerIds?.ToArray() ?? recoveryIds?.ToArray() ?? [];
                if (aggregateSubject.Length == 0 && failedOwners.Length > 1)
                    foreach (var owner in failedOwners)
                        await issues.ReportAsync(Issue(instance, subject, owner.ToString()).WithEvidence(DiagnosticText.Error(ex)).WithFailure(ex, "Arr", "quality profile"), ct);
                else
                    await issues.ReportAsync(Issue(instance, subject, failureSubject).WithEvidence(DiagnosticText.Error(ex)).WithFailure(ex, "Arr", "quality profile"), ct);
            }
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
        Func<int, Task<(int? Profile, string? Media)>> read, Func<CancellationToken, Task<List<QualityProfile>>> profiles, Func<int, int, int, string, Task<bool>> update, CancellationToken ct,
        IReadOnlyList<QualityProfile>? verifiedProfiles, HashSet<int>? recoveryIds, bool rebindOnly, string aggregateSubject,
        bool historicalGroupRecovery, bool verifyOnlyHistoricalPreparation, HashSet<int>? aliasConflicts = null) where T : class
    {
        var subject = ids == null && !rebindOnly ? "restore" : "prepare";
        var server = BindingPrefix(config);
        var query = db.Set<T>().Where(e => EF.Property<string>(e, "ArrInstance") == instance);
        if (ids != null) query = query.Where(e => ids.Contains(EF.Property<int>(e, "ArrId")));
        else query = query.Where(e => EF.Property<int?>(e, "OriginalProfileId") != null);
        if (recoveryIds != null) query = query.Where(e => recoveryIds.Contains(EF.Property<int>(e, "ArrId")));
        if (cutoff != null)
        {
            // Legacy receipts can lack a timestamp, but new preparations always persist their switch time before the PUT.
            query = StartupRestoreCutoff(aggregateSubject).HasValue ? BeforeStartup(query, cutoff.Value)
                : query.Where(e => EF.Property<DateTime?>(e, "LastProfileSwitchTime") < cutoff);
        }
        var rows = await query.ToListAsync(ct);
        var groups = !rebindOnly ? await ProfileGroupRecovery.ReadAsync(db, instance, server, ct) : null;
        var prepareGroups = !rebindOnly ? await ProfileGroupRecovery.ReadAsync(db, instance, server, ct, prepare: true) : null;
        if (ids != null && rows.Count != ids.Count) throw new InvalidOperationException("Profile owner is absent from the catalog.");
        List<QualityProfile>? available = verifiedProfiles?.ToList();
        var missingNames = new List<(int ProfileId, int EntryId)>();
        void QueueNameRefresh(object row, int profile, List<EpisodeFilesModel> episodes)
        {
            if (row is MoviesFilesModel movie) missingNames.Add((profile, movie.EntryId));
            else missingNames.AddRange(episodes.Select(episode => (profile, episode.EntryId)));
        }
        var ok = true;
        var startupAliasBlocked = false;
        foreach (var row in rows)
        {
            using var failureObservation = FailureObservation.Begin();
            var entry = db.Entry(row);
            var id = entry.Property<int>("ArrId").CurrentValue;
            using var logScope = logger.BeginScope(new Dictionary<string, object> { ["ProcessInstance"] = instance, ["MediaId"] = id, ["Operation"] = rebindOnly ? "ProfileReconcile" : ids == null ? "ProfileRestore" : "ProfilePrepare" });
            var original = entry.Property<int?>("OriginalProfileId");
            var temporary = entry.Property<int?>("CurrentProfileId");
            var binding = entry.Property<string?>("ProfileRecoveryBinding");
            var switchedAt = entry.Property<DateTime?>("LastProfileSwitchTime");
            var issue = Issue(instance, subject, ids == null && !rebindOnly
                ? ProfileGroupRecovery.OwnerSubject(id, switchedAt.CurrentValue) : id.ToString());
            var confirmedEpisodes = new List<EpisodeFilesModel>();
            var catalogRebased = false;
            List<MaintenanceState> groupProofs = [];
            var savedOriginal = original.CurrentValue;
            var savedTemporary = temporary.CurrentValue;
            var savedBinding = binding.CurrentValue;
            var savedSwitchTime = switchedAt.CurrentValue;
            var preparedConfirmed = false;
            try
            {
                var scopedRecovery = ids == null ? groups : prepareGroups;
                if (historicalGroupRecovery && (scopedRecovery == null || !scopedRecovery.Pending(id, switchedAt.CurrentValue)
                    || binding.CurrentValue?.StartsWith(server, StringComparison.Ordinal) != true || original.CurrentValue == null
                    || ids != null && original.CurrentValue == temporary.CurrentValue)) continue;
                if (aliasConflicts?.Contains(id) == true)
                {
                    if (aggregateSubject.Length == 0)
                        throw new IOException("A Radarr alias still owns a saved temporary profile for this movie.");
                    // Keep the original aggregate scope active, but do not prevent an independent owner from recovering.
                    startupAliasBlocked = true;
                    ok = false;
                    continue;
                }
                var legacyPrepare = ids != null && original.CurrentValue.HasValue && string.IsNullOrEmpty(binding.CurrentValue);
                if (legacyPrepare && row is not (MoviesFilesModel { TmdbId: > 0 } or SeriesFilesModel { TvdbId: > 0 }))
                    throw new InvalidOperationException("Saved profile intent has no verified historical media identity; manual reconciliation required.");
                var endpointChanged = original.CurrentValue.HasValue && !legacyPrepare
                    && binding.CurrentValue?.StartsWith(server, StringComparison.Ordinal) != true;
                // A verified, currently active configured temporary profile can rebind without a remote write.
                // A direct restore must never apply a receipt from a different endpoint.
                if (rebindOnly && !endpointChanged) continue;
                if (endpointChanged && ids == null && !rebindOnly)
                    throw new InvalidOperationException("Saved profile intent has no verified Arr endpoint or belongs to a different endpoint; manual reconciliation required.");
                var (profile, media) = await read(id);
                var observed = profile ?? throw new IOException("Current Arr profile is unknown.");
                if (string.IsNullOrWhiteSpace(media)) throw new IOException("Arr media identity is unknown.");
                var verifiedBinding = server + media;
                if (verifyOnlyHistoricalPreparation && (savedBinding != verifiedBinding || observed != savedTemporary)) continue;
                if (endpointChanged)
                {
                    ValidateCatalogMedia(row, media);
                    if (row is SeriesFilesModel series && series.TvdbId is not > 0)
                        throw new IOException("The catalog did not verify the current series identity.");
                    var legacyRebind = rebindOnly && row is (MoviesFilesModel or SeriesFilesModel) && string.IsNullOrEmpty(binding.CurrentValue);
                    var parts = binding.CurrentValue?.Split(':', 3);
                    if (!legacyRebind && (parts is not { Length: 3 } || parts[0] != config.Type.ToLowerInvariant()
                        || parts[1].Length != 64 || !parts[1].All(Uri.IsHexDigit) || parts[2] != media)
                        || observed != temporary.CurrentValue || observed == original.CurrentValue)
                        throw new InvalidOperationException("Saved profile intent cannot be verified against current Arr media and profile.");
                    available ??= await profiles(ct);
                    var main = available.SingleOrDefault(p => p.Id == original.CurrentValue);
                    var live = available.SingleOrDefault(p => p.Id == observed);
                    if (main == null || live == null || !config.Search.QualityProfileMappings.TryGetValue(main.Name, out var targetName)
                        || !live.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase)
                        || available.Count(p => p.Name.Equals(main.Name, StringComparison.OrdinalIgnoreCase)) != 1
                        || available.Count(p => p.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase)) != 1
                        || config.Search.QualityProfileMappings.ContainsKey(live.Name)
                        || config.Search.QualityProfileMappings.Count(p => p.Value.Equals(live.Name, StringComparison.OrdinalIgnoreCase)) != 1)
                        throw new InvalidOperationException("Saved profile intent cannot be verified against current configured mapping.");
                    // The newly verified intent is already satisfied; persist the identity without any remote mutation.
                    binding.CurrentValue = verifiedBinding;
                    await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                    await WorkerHistory.RecordAsync(new()
                    {
                        Type = "temp-profile",
                        SubjectType = "profile",
                        SubjectId = id.ToString(),
                        Outcome = "completed",
                        Summary = "Reconciled temporary profile intent using verified media and configuration"
                    });
                    if (rebindOnly)
                    {
                        if (issues != null) await issues.ResolveAsync(issue, ct);
                        continue;
                    }
                }
                if (original.CurrentValue.HasValue && !legacyPrepare && binding.CurrentValue != verifiedBinding)
                    throw new InvalidOperationException("Saved profile intent belongs to different Arr media; manual reconciliation required.");
                if (legacyPrepare || (verifiedProfiles != null && original.CurrentValue.HasValue))
                {
                    if (legacyPrepare) ValidateCatalogMedia(row, media);
                    available ??= await profiles(ct);
                    var main = available.SingleOrDefault(p => p.Id == original.CurrentValue);
                    var live = available.SingleOrDefault(p => p.Id == observed)
                        ?? throw new IOException("Current quality profile is absent from Arr profiles.");
                    var reverse = config.Search.QualityProfileMappings.Where(p => p.Value.Equals(live.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                    var uniqueReverse = reverse.Length == 1 && !config.Search.QualityProfileMappings.ContainsKey(live.Name);
                    if (main == null && verifiedProfiles != null)
                    {
                        // A deleted main ID is no longer restorable. Use only a freshly observed configured main,
                        // or the unique main mapped to the still-active saved temporary profile.
                        if (observed != temporary.CurrentValue && config.Search.QualityProfileMappings.ContainsKey(live.Name))
                            main = live;
                        else if (observed == temporary.CurrentValue && uniqueReverse)
                            main = available.SingleOrDefault(p => config.Search.QualityProfileMappings.Comparer.Equals(p.Name, reverse[0].Key));
                    }
                    if (main == null || (observed != main.Id && observed != temporary.CurrentValue))
                        throw new InvalidOperationException("Saved profile does not match the current configured policy; manual reconciliation required.");
                    if (ids != null)
                    {
                        var mapped = config.Search.QualityProfileMappings.TryGetValue(main.Name, out var targetName);
                        if (!mapped && verifiedProfiles == null)
                            throw new InvalidOperationException("Legacy profile intent does not match a configured main profile.");
                        if (mapped) _ = RequireUniqueConfiguredProfile(available, main.Name);
                        var target = mapped ? RequireUniqueConfiguredProfile(available, targetName!) : main;
                        // An old prepare failure cannot authorize a different current mapping.
                        if (historicalGroupRecovery && (original.CurrentValue != main.Id || temporary.CurrentValue != target.Id)) continue;
                        // Do not infer the original of an unbound, already-active temporary profile from an ambiguous mapping.
                        if (legacyPrepare && observed != main.Id && (observed != target.Id || !uniqueReverse))
                            throw new InvalidOperationException("Legacy profile intent cannot be reconciled with the current profile mapping; manual reconciliation required.");
                        if (observed != main.Id && observed != target.Id)
                        {
                            // Restore the verified main before replacing a pending target. If the PUT is uncertain,
                            // the original receipt stays intact and a later fresh read resumes safely.
                            if (!await RetryAsync(() => update(id, main.Id, observed, media), config, ct))
                                throw new IOException("Arr did not confirm restoration before changing the temporary mapping.");
                            catalogRebased = await RecordConfirmedProfileAsync(row, observed, main.Id, main.Name, confirmedEpisodes, ct);
                            observed = main.Id;
                        }
                        if (target.Id == main.Id)
                        {
                            if (observed == main.Id && original.CurrentValue == main.Id && savedBinding == verifiedBinding)
                            {
                                if (groups != null) groupProofs.AddRange(groups.StageVerified(id, switchedAt.CurrentValue));
                                if (prepareGroups != null) groupProofs.AddRange(prepareGroups.StageVerified(id, switchedAt.CurrentValue, preparationRestored: true));
                            }
                            temporary.CurrentValue = main.Id;
                            original.CurrentValue = null;
                            binding.CurrentValue = null;
                            switchedAt.CurrentValue = null;
                            await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                            if (issues != null) await issues.ResolveAsync(issue, ct);
                            continue;
                        }
                        if (legacyPrepare || original.CurrentValue != main.Id || temporary.CurrentValue != target.Id)
                        {
                            if (observed == main.Id && original.CurrentValue == main.Id && savedBinding == verifiedBinding)
                            {
                                if (groups != null) groupProofs.AddRange(groups.StageVerified(id, switchedAt.CurrentValue));
                                if (prepareGroups != null) groupProofs.AddRange(prepareGroups.StageVerified(id, switchedAt.CurrentValue, preparationRestored: true));
                            }
                            original.CurrentValue = main.Id;
                            temporary.CurrentValue = target.Id;
                            binding.CurrentValue = verifiedBinding;
                            switchedAt.CurrentValue = DateTime.UtcNow;
                            await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                            confirmedEpisodes.Clear();
                            catalogRebased = false;
                            await WorkerHistory.RecordAsync(new()
                            {
                                Type = "temp-profile",
                                SubjectType = "profile",
                                SubjectId = id.ToString(),
                                Outcome = "completed",
                                Summary = "Reconciled saved temporary profile using current configuration",
                                Details = System.Text.Json.JsonSerializer.Serialize(new { operation = "reconcile", mainProfileId = main.Id, temporaryProfileId = target.Id })
                            });
                        }
                    }
                    else if (original.CurrentValue != main.Id)
                    {
                        original.CurrentValue = main.Id;
                        await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                    }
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
                        if (groups != null) groupProofs.AddRange(groups.StageVerified(id, switchedAt.CurrentValue));
                        if (prepareGroups != null && savedBinding == verifiedBinding)
                            groupProofs.AddRange(prepareGroups.StageVerified(id, switchedAt.CurrentValue, preparationRestored: true));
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
                        preparedConfirmed = true;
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
                        if (verifiedProfiles != null && issues != null) await issues.ResolveAsync(issue, ct);
                        continue;
                    }
                    _ = RequireUniqueConfiguredProfile(available, currentName);
                    var target = RequireUniqueConfiguredProfile(available, targetName);
                    if (target.Id == observed)
                    {
                        logger.LogInformation("Temporary profile unchanged for {Instance}/{Id}: already using {Profile}", instance, id, currentName);
                        if (verifiedProfiles != null && issues != null) await issues.ResolveAsync(issue, ct);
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
                if (ids != null && prepareGroups != null && savedOriginal.HasValue && savedTemporary.HasValue && savedBinding == verifiedBinding
                    && original.CurrentValue == savedOriginal && temporary.CurrentValue == savedTemporary && binding.CurrentValue == savedBinding
                    && switchedAt.CurrentValue == savedSwitchTime && (preparedConfirmed || observed == savedTemporary)
                    && MatchesConfiguredMapping(config, available, savedOriginal.Value, savedTemporary.Value))
                {
                    var preparedProofs = prepareGroups.StageVerified(id, savedSwitchTime);
                    groupProofs.AddRange(preparedProofs);
                    if (preparedProofs.Count > 0) await db.SaveChangesWithRetryAsync(logger, restartCoordinator, cancellationToken: ct);
                }
                logger.LogInformation("Profile operation completed for {Instance}/{Id}: operation={Operation}, observedProfile={Profile}", instance, id, ids == null ? "restore" : "prepare", observed);
                if (issues != null) await issues.ResolveAsync(issue, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RestoreUnsavedProfiles(row, catalogRebased, confirmedEpisodes);
                foreach (var proof in groupProofs.Where(proof => db.Entry(proof).State == EntityState.Added)) db.Entry(proof).State = EntityState.Detached;
                throw;
            }
            catch (Exception ex)
            {
                RestoreUnsavedProfiles(row, catalogRebased, confirmedEpisodes);
                foreach (var proof in groupProofs.Where(proof => db.Entry(proof).State == EntityState.Added)) db.Entry(proof).State = EntityState.Detached;
                ok = false;
                // Discard uncommitted local changes, including a failed restoration save.
                entry.State = EntityState.Detached;
                logger.LogWarning(ex, "Profile operation failed for {Instance}/{Id}; search skipped and evidence preserved", instance, id);
                if (issues != null && !historicalGroupRecovery) await issues.ReportAsync(issue.WithEvidence($"Subject={id}; operation={issue.Code}; {DiagnosticText.Error(ex)}").WithFailure(failureObservation.Failure ?? FailureDiagnostics.FromException(ex, "Arr", "quality profile")), ct);
            }
        }
        if (startupAliasBlocked)
        {
            var failure = new IOException("A Radarr alias still owns a saved temporary profile for this movie.");
            logger.LogWarning(failure, "Profile {Operation} failed for {Instance}; recovery evidence retained", subject, instance);
            if (issues != null) await issues.ReportAsync(Issue(instance, subject, aggregateSubject).WithEvidence(DiagnosticText.Error(failure))
                .WithFailure(failure, "Arr", "quality profile"), ct);
        }
        var complete = ok && (recoveryIds == null || rows.Count == recoveryIds.Count);
        if (complete && issues != null && (aggregateSubject.Length > 0 || ids == null && recoveryIds == null))
            await issues.ResolveAsync(Issue(instance, subject, aggregateSubject), ct);
        if (groups != null) await groups.ResolveCompletedAsync(issues, ct);
        if (prepareGroups != null) await prepareGroups.ResolveCompletedAsync(issues, ct);
        if (missingNames.Count > 0) await RefreshProfileNamesAsync<T>(instance, missingNames, available, profiles, ct);
        return aggregateSubject.Length > 0 ? complete : ok;
    }

    private static bool MatchesConfiguredMapping(ArrInstanceConfig config, IReadOnlyList<QualityProfile>? profiles, int main, int temporary)
    {
        if (profiles == null || main == temporary) return false; // Catalog sync can verify the mapping on the next independent cycle.
        var mainProfiles = profiles.Where(profile => profile.Id == main).Take(2).ToArray();
        if (mainProfiles.Length != 1 || !config.Search.QualityProfileMappings.TryGetValue(mainProfiles[0].Name, out var target)) return false;
        return profiles.Count(profile => profile.Name.Equals(mainProfiles[0].Name, StringComparison.OrdinalIgnoreCase)) == 1
            && profiles.Count(profile => profile.Name.Equals(target, StringComparison.OrdinalIgnoreCase)) == 1
            && profiles.Any(profile => profile.Id == temporary && profile.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
    }

    private static QualityProfile RequireUniqueConfiguredProfile(IEnumerable<QualityProfile> profiles, string name)
    {
        var matches = profiles.Where(profile => profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches is [var match] ? match : throw new IOException("Configured quality profile name is missing or ambiguous.");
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

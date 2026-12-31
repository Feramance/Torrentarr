using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Database.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

public class SearchExecutor : ISearchExecutor, IDisposable
{
    private readonly ILogger<SearchExecutor> _logger;
    private readonly TorrentarrConfig _config;
    private readonly TorrentarrDbContext _db;
    private readonly QualityProfileSwitcherService _profileSwitcher;
    private readonly IOperationalIssueReporter? _issues;
    private readonly SearchSubmissionTiming _timing;
    private readonly IConfigReloader? _configReloader;
    private readonly ITorrentClientRegistry? _torrentClients;

    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    // Owned per-instance Arr clients, reused only within this executor's scope.
    private readonly Dictionary<string, object> _clientCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal static bool IsActiveCommandStatus(string status) => ArrCommandInventory.IsActive(status);

    private static readonly HashSet<string> SearchCommandNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "MoviesSearch", "MovieSearch", "EpisodeSearch", "SeasonSearch", "SeriesSearch",
        "AlbumSearch", "ArtistSearch", "BookSearch", "AuthorSearch", "MissingMoviesSearch", "MissingEpisodesSearch",
        "CutoffUnmetMoviesSearch", "CutoffUnmetEpisodesSearch"
    };

    public SearchExecutor(
        ILogger<SearchExecutor> logger,
        TorrentarrConfig config,
        TorrentarrDbContext db,
        QualityProfileSwitcherService profileSwitcher, IOperationalIssueReporter? issues = null)
        : this(logger, config, db, profileSwitcher, issues, new SearchSubmissionTiming()) { }

    public SearchExecutor(ILogger<SearchExecutor> logger, TorrentarrConfig config, TorrentarrDbContext db,
        QualityProfileSwitcherService profileSwitcher,
        IOperationalIssueReporter? issues, SearchSubmissionTiming timing, IConfigReloader? configReloader = null,
        ITorrentClientRegistry? torrentClients = null)
    {
        _configReloader = configReloader;
        _torrentClients = torrentClients;
        _timing = timing;
        _logger = logger;
        _config = config;
        _db = db;
        _profileSwitcher = profileSwitcher;
        _issues = issues;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var client in _clientCache.Values.OfType<IDisposable>())
            client.Dispose();
        _clientCache.Clear();
    }

    public Task<SearchResult> ExecuteSearchesAsync(string instanceName, IEnumerable<SearchCandidate> candidates,
        CancellationToken cancellationToken = default)
        => ExecuteSearchesAsync(instanceName, candidates, null, cancellationToken);

    public async Task<SearchResult> ExecuteSearchesAsync(string instanceName, IEnumerable<SearchCandidate> candidates,
        DateTimeOffset? deadline, CancellationToken cancellationToken)
    {
        using var logScope = _logger.BeginScope(new Dictionary<string, object> { ["ProcessInstance"] = instanceName });
        cancellationToken.ThrowIfCancellationRequested();
        var result = new SearchResult();

        bool OutOfBudget(TimeSpan delay) => deadline is { } end && end - Clock.GetUtcNow() <= delay + TimeSpan.FromMinutes(1);
        void Yield()
        {
            result.BudgetExhausted = true;
            _logger.LogInformation("SearchExecutor: cycle budget reached for {Instance}; remaining searches deferred", instanceName);
        }
        if (OutOfBudget(TimeSpan.Zero)) { Yield(); return result; }

        if (!_config.ArrInstances.TryGetValue(instanceName, out var arrConfig))
        {
            _logger.LogWarning("SearchExecutor: no instance named {Name}", instanceName);
            return result;
        }

        var radarrAliases = RadarrSearchReceipt.ManagedAliases(_config, arrConfig);
        if (radarrAliases.Length > 0)
        {
            var issue = RadarrSearchReceipt.AliasIssue(instanceName, radarrAliases[0]);
            if (!instanceName.Equals(radarrAliases[0], StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add(issue.Impact);
                _logger.LogWarning("{Impact}", issue.Impact);
                if (_issues != null) await _issues.ReportAsync(issue, cancellationToken);
                return result;
            }
            if (_issues != null) await _issues.ResolveAsync(issue, cancellationToken);
        }

        var radarrProfileAliases = RadarrSearchReceipt.ProfileAliases(_config, arrConfig);
        var searchLoopDelay = _config.Settings.SearchLoopDelay > 0
            ? _config.Settings.SearchLoopDelay
            : 30;

        var searchLimit = arrConfig.Search.SearchLimit > 0 ? arrConfig.Search.SearchLimit : 5;

        void RequireCurrentConfiguration()
        {
            if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                throw new ConfigurationBusyException("Search deferred because a newer configuration is pending.");
        }

        async Task WaitAsync(TimeSpan delay)
        {
            if (_configReloader != null)
                await _configReloader.WaitForChangeAsync(_config.LatestRevision, delay, cancellationToken);
            else
                await Task.Delay(delay, Clock, cancellationToken);
            RequireCurrentConfiguration();
        }

        async Task<bool> WaitForCapacityAsync()
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireCurrentConfiguration();
                int active;
                try { active = await GetActiveCommandCountAsync(instanceName, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (ConfigurationBusyException) { throw; }
                catch (Exception)
                {
                    // The inventory read reports its own issue. No command was submitted.
                    result.CapacityUnavailable = true;
                    return false;
                }
                RequireCurrentConfiguration();
                _logger.LogDebug("Search capacity for {Instance}: active={Active}/{Limit}", instanceName, active, searchLimit);
                if (CanSearch(active, searchLimit)) return true;
                _logger.LogInformation("Search deferred for {Instance}: command limit reached ({Active}/{Limit})", instanceName, active, searchLimit);
                if (!deadline.HasValue) return false;
                var poll = TimeSpan.FromSeconds(30);
                if (OutOfBudget(poll)) { Yield(); return false; }
                await WaitAsync(poll);
            }
        }

        var candidatesList = OrderCandidates(candidates, arrConfig.Search);
        var history = new SearchDecisionHistory(_db, _logger, instanceName, arrConfig, Clock);
        if (candidatesList.Count == 0)
        {
            _logger.LogInformation("SearchExecutor: no candidates for {Name}", instanceName);
            result.LoopCompleted = true;
            return result;
        }

        _logger.LogInformation("SearchExecutor: {Count} candidates for {Name}, limit={Limit}, delay={Delay}s",
            candidatesList.Count, instanceName, searchLimit, searchLoopDelay);

        var isSonarr = arrConfig.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase);
        var preparesInsideReceipt = arrConfig.Type.ToLowerInvariant() is "radarr" or "lidarr" or "readarr";
        var usePacing = arrConfig.Search.ActiveDownloadCeiling > 0 || arrConfig.Search.RecentGrabCooldownMinutes > 0
            || arrConfig.Search.QuietHoursEnabled || SearchLibraryGates.Enabled(arrConfig.Search)
            || arrConfig.Search.UnsuccessfulSearchRestMinutes > 0;
        string? PacingReason(SearchPacingObservation observation, SonarrSearchPlan plan) =>
            observation.Hold(plan, arrConfig, Clock.GetUtcNow().ToUnixTimeSeconds());
        bool ExcludedByTags(SearchPacingObservation observation, SonarrSearchPlan plan) =>
            plan.Covered.Any(c => SearchLibraryGates.IsTagExclusion(
                observation.Library?.Hold(c.ArrId, c.SeriesId ?? c.ArtistId ?? c.AuthorId, arrConfig)));

        async Task RecordPacingHoldAsync(SonarrSearchPlan plan, string reason, string cycle)
        {
            using var scope = _logger.BeginScope(new Dictionary<string, object> { ["Operation"] = "SearchSubmission", ["CycleId"] = cycle });
            _logger.LogInformation("Proactive search deferred for {Instance} media ID {MediaId}: {Reason}", instanceName, plan.Trigger.ArrId, reason);
            await history.RecordAsync(plan, reason, cycle, cancellationToken);
        }

        var plans = await PrepareOrderedPlansAsync(instanceName, arrConfig, candidatesList, result, cancellationToken);
        // Plans retain only the selected/covered candidates; the full episode inventory was
        // scoped to preparation and is no longer needed during paced remote submissions.
        candidatesList = [];
        candidates = [];

        var pacingDeferred = false;
        if (usePacing && plans.Any(plan => !Replacement(plan)))
        {
            var observation = await ObservePacingAsync(arrConfig, cancellationToken);
            var eligible = new List<SonarrSearchPlan>(plans.Count);
            var recorded = 0;
            foreach (var plan in plans)
            {
                var reason = Replacement(plan) ? null : PacingReason(observation, plan);
                if (reason == null) eligible.Add(plan);
                else
                {
                    pacingDeferred |= !ExcludedByTags(observation, plan);
                    if (recorded++ < SearchDecisionHistory.MaxPreview)
                        await RecordPacingHoldAsync(plan, reason, Guid.NewGuid().ToString("N"));
                }
            }
            plans = eligible;
        }
        var drained = result.Errors.Count == 0 && !pacingDeferred;
        var submissionStopped = pacingDeferred;

        var server = ArrActivityTracking.ServerKey(arrConfig);
        var scopeInstance = instanceName.ToUpperInvariant();
        var provider = arrConfig.Type.ToUpperInvariant();
        var replacementAction = SonarrSearchHolds.RetryCompletion.Subject != null;
        var orderedPlans = plans.Select(plan => (Plan: plan, Scope: replacementAction || Replacement(plan)
            ? (SearchSubmissionTiming.CandidateScope?)null : RejectionScope(scopeInstance, server, provider, plan)));
        var rejected = !replacementAction && plans.Any(plan => !Replacement(plan)) ? await _timing.RejectedAsync(_db, scopeInstance, cancellationToken) : [];
        var timingUncertain = false;
        // A short deadline may admit only one bad command per pass. Even after its cooldown
        // expires, let previously untried work go first; preserve ordering within each group.
        foreach (var (plan, rejectionScope) in orderedPlans.OrderBy(item =>
                     item.Scope is { } scope && rejected.Contains(scope)))
        {
            if (timingUncertain) break;
            RequireCurrentConfiguration();
            using var failureObservation = FailureObservation.Begin();
            var cycle = Guid.NewGuid().ToString("N");
            var candidate = plan.Trigger;
            if (await RadarrSearchReceipt.HasAliasProfileAsync(_db, instanceName, radarrProfileAliases, [candidate.ArrId], cancellationToken))
            {
                var message = "A Radarr alias still owns a saved temporary profile for this movie.";
                result.Errors.Add(message);
                await history.RecordAsync(plan, "profile ownership held", cycle, cancellationToken);
                drained = false;
                submissionStopped = true;
                continue;
            }
            using var historySubject = WorkerHistory.ForSubject(candidate.Type, candidate.ArrId.ToString(), candidate.Title, candidate.Reason, cycle);
            using var candidateScope = _logger.BeginScope(new Dictionary<string, object>
            { ["MediaId"] = candidate.ArrId, ["Operation"] = "SearchSubmission", ["CycleId"] = cycle });
            var gate = _timing.Gate(instanceName);
            if (!deadline.HasValue && !await gate.WaitAsync(0, cancellationToken))
            {
                _logger.LogInformation("Search deferred for {Instance}: another submission owns the instance gate", instanceName);
                await history.RecordAsync(plan, "submission busy", cycle, cancellationToken);
                drained = false; submissionStopped = true; break;
            }
            if (deadline.HasValue) await gate.WaitAsync(cancellationToken);
            try
            {
                RequireCurrentConfiguration();
                if (rejectionScope is { } scope && await _timing.RejectionCoolingDownAsync(_db, scope, Clock.GetUtcNow(), cancellationToken))
                    continue;
                _logger.LogTrace("Search plan for {Title}: mediaId={MediaId}; reason={Reason}; scope={Scope}; coveredIds={CoveredIds}; priority={Priority}; year={Year}; deadline={Deadline:O}; commandLimit={CommandLimit}; submissionDelay={Delay}s",
                    candidate.Title, candidate.ArrId, candidate.Reason, plan.Command.Length == 0 ? arrConfig.Type : plan.Command, string.Join(",", plan.Covered.Select(c => c.ArrId)), candidate.Priority, candidate.Year, deadline, searchLimit, searchLoopDelay);
                cancellationToken.ThrowIfCancellationRequested();
                var delay = await _timing.RemainingDelayAsync(_db, instanceName, Clock.GetUtcNow(), TimeSpan.FromSeconds(searchLoopDelay), cancellationToken);
                if (OutOfBudget(delay))
                {
                    Yield(); drained = false; submissionStopped = true; break;
                }

                if (!await WaitForCapacityAsync())
                {
                    await history.RecordAsync(plan, result.CapacityUnavailable ? "capacity unavailable" : "command limit", cycle, cancellationToken);
                    drained = false; submissionStopped = true; break;
                }

                while ((delay = await _timing.RemainingDelayAsync(_db, instanceName, Clock.GetUtcNow(), TimeSpan.FromSeconds(searchLoopDelay), cancellationToken)) > TimeSpan.Zero
                    && !OutOfBudget(delay))
                {
                    _logger.LogInformation("Search deferred for {Title} [id={ArrId}]: waiting {Seconds:F1}s between submissions", candidate.Title, candidate.ArrId, delay.TotalSeconds);
                    await WaitAsync(delay);
                }
                if (OutOfBudget(delay))
                { Yield(); drained = false; submissionStopped = true; break; }

                var replacement = rejectionScope == null;
                var commandAccepted = false;
                SonarrSearchHolds.Admission? sonarrAdmission = null;
                var sonarrMayHaveDispatched = false;
                try
                {
                    // Recheck capacity after sleeping, before changing any external profile.
                    if (!await WaitForCapacityAsync())
                    { drained = false; submissionStopped = true; break; }
                    if (OutOfBudget(TimeSpan.Zero))
                    { Yield(); drained = false; submissionStopped = true; break; }
                    if (usePacing && !Replacement(plan))
                    {
                        var observation = await ObservePacingAsync(arrConfig, cancellationToken);
                        if (PacingReason(observation, plan) is { } reason)
                        {
                            await RecordPacingHoldAsync(plan, reason, cycle);
                            if (ExcludedByTags(observation, plan)) continue;
                            drained = false; submissionStopped = true;
                            if (observation.DownloadHold(arrConfig.Search.ActiveDownloadCeiling) != null) break;
                            continue;
                        }
                    }
                    async Task<bool> PrepareAsync()
                    {
                        if (!await _profileSwitcher.SwitchToTempProfilesAsync(instanceName, arrConfig, plan.Covered, cancellationToken))
                        {
                            drained = false; submissionStopped = true;
                            result.Errors.Add($"Search skipped for {candidate.Title}: temporary profile preparation failed.");
                            _logger.LogInformation("Search skipped for {Title} [id={ArrId}]: temporary profile preparation failed", candidate.Title, candidate.ArrId);
                            await history.RecordAsync(plan, "temporary profile unavailable", cycle, cancellationToken);
                            return false;
                        }
                        if (!OutOfBudget(TimeSpan.Zero)) return true;
                        Yield(); drained = false; submissionStopped = true;
                        return false;
                    }
                    if (isSonarr && _db.Database.IsSqlite())
                    {
                        sonarrAdmission = await SonarrSearchHolds.ClaimAsync(_db, instanceName, arrConfig, plan, cancellationToken, Replacement(plan));
                        if (sonarrAdmission.Claim == null)
                        {
                            _logger.LogDebug("Sonarr search deferred for {Instance}: {Reason}", instanceName, sonarrAdmission.Reason);
                            if (sonarrAdmission.Saturated)
                            {
                                drained = false;
                                submissionStopped = true;
                                result.Errors.Add(sonarrAdmission.Reason);
                                break;
                            }
                            // Preserve replacement rows, but allow a proactive search-by-year cursor
                            // to move past this held item and visit disjoint work in other years.
                            result.HeldSubmissions++;
                            if (Replacement(plan)) drained = false;
                            await history.RecordAsync(plan, "submission held", cycle, cancellationToken);
                            continue;
                        }
                    }
                    if (!preparesInsideReceipt && !await PrepareAsync())
                    {
                        if (result.BudgetExhausted) break;
                        continue;
                    }
                    var useSeriesSearch = plan.Command == "SeriesSearch";
                    if (isSonarr)
                        _logger.LogInformation("Sonarr {Command}: series={SeriesId}, season={Season}, eligible={Eligible}/{Total}",
                            plan.Command, candidate.SeriesId, candidate.SeasonNumber, plan.EligibleCount, plan.TotalCount);

                    // Log candidate being searched (qBitrr format) - BEFORE attempting trigger
                    var reasonText = string.IsNullOrEmpty(candidate.Reason) ? "" : $"[{candidate.Reason?.Trim('"').Trim()}]";
                    var typeText = (candidate.Type ?? "").Trim('"').Trim();

                    switch (typeText.ToLowerInvariant())
                    {
                        case "movie":
                            _logger.LogInformation(
                                "Searching for: {Title:l} ({Year}) [id={ArrId}|movie]{Reason:l}",
                                candidate.Title, candidate.Year ?? 0, candidate.ArrId, reasonText);
                            break;
                        case "episode":
                            if (useSeriesSearch)
                                _logger.LogInformation(
                                    "Searching for: {Title:l} [id={SeriesId}|series]{Reason:l}",
                                    candidate.Title, candidate.SeriesId, reasonText);
                            else
                                _logger.LogInformation(
                                    "Searching for: {Title:l} | S{SeasonNumber:D2}E{EpisodeNumber:D3} | [id={ArrId}|episode]{Reason:l}",
                                    candidate.Title, candidate.SeasonNumber ?? 0, candidate.EpisodeNumber ?? 0, candidate.ArrId, reasonText);
                            break;
                        case "album":
                            _logger.LogInformation(
                                "Searching for: {ArtistName:l} [id={AlbumId}|album]{Reason:l}",
                                candidate.Title, candidate.ArrId, reasonText);
                            break;
                        default:
                            _logger.LogInformation("Searching for: {Title:l} [id={ArrId}|{Type:l}]{Reason:l}",
                                candidate.Title, candidate.ArrId, typeText, reasonText);
                            break;
                    }

                    RequireCurrentConfiguration();
                    bool triggered;
                    var candidateRejected = false;
                    int? commandId = null;
                    long? submittedAt = null;
                    string? submissionId = null;
                    Func<Task>? finishSearchClaim = null;
                    var recordSubmissionTiming = true;
                    var skipBeforePost = false;
                    using var timingOwner = new SearchPredispatchOwnership.ActiveClaim();
                    var pacingReservation = await _timing.ReserveAsync(_db, instanceName, timingOwner.Id, Clock.GetUtcNow(), TimeSpan.FromSeconds(searchLoopDelay), cancellationToken);
                    try
                    {
                        try { RequireCurrentConfiguration(); cancellationToken.ThrowIfCancellationRequested(); }
                        catch (Exception ex) when (ex is ConfigurationBusyException or OperationCanceledException) { recordSubmissionTiming = false; throw; }
                        if (OutOfBudget(TimeSpan.Zero))
                        { recordSubmissionTiming = false; Yield(); drained = false; submissionStopped = true; break; }
                        using var activity = ArrActivityTracking.Begin(_db, _logger, instanceName, arrConfig, "search",
                            receipt: (id, at, submission) => (commandId, submittedAt, submissionId) = (id, at, submission),
                            searchCompletion: finish => finishSearchClaim = finish,
                            searchPreparation: preparesInsideReceipt ? async () =>
                            {
                                skipBeforePost = !await PrepareAsync();
                                return !skipBeforePost;
                            }
                        : null, searchRecovery: () => recordSubmissionTiming = false, candidateRejection: () => candidateRejected = true,
                            peerServers: ArrCommandIncarnation.PeerServerKeys(arrConfig, ArrCommandIncarnation.PeerSettings(_config, arrConfig)));
                        sonarrMayHaveDispatched = sonarrAdmission?.Claim != null;
                        using var sonarrSubmission = sonarrAdmission?.Claim is { } admissionClaim
                            ? ArrActivityTracking.ForSubmission(admissionClaim.Id.ToString("N"), Clock.GetUtcNow().ToUnixTimeSeconds(), plan.Command) : null;
                        triggered = isSonarr
                            ? await TriggerSonarrSearchAsync(instanceName, arrConfig, plan, cancellationToken)
                            : await TriggerSearchForCandidateAsync(instanceName, arrConfig, candidate, false, cancellationToken);
                        if (!triggered) sonarrMayHaveDispatched = false;
                    }
                    catch (SonarrSearchPreflightException ex)
                    {
                        recordSubmissionTiming = false;
                        sonarrMayHaveDispatched = false;
                        FailureObservation.Record(ex.Diagnosis);
                        triggered = false;
                    }
                    catch (MutationNotDispatchedException) when (isSonarr)
                    {
                        recordSubmissionTiming = false;
                        sonarrMayHaveDispatched = false;
                        cancellationToken.ThrowIfCancellationRequested();
                        throw;
                    }
                    catch (Exception ex) when (PreviouslyHeld(ex))
                    {
                        recordSubmissionTiming = false;
                        throw;
                    }
                    finally
                    {
                        // A definitively rejected proactive command consumed no Arr slot. Charging
                        // the accepted-command delay here can starve the next item every tick.
                        try
                        {
                            // Retain the reservation until a definite refusal's cooldown is durable.
                            // If persistence fails, recovery conservatively waits a full interval.
                            if (candidateRejected && !skipBeforePost && rejectionScope is { } rejectedScope)
                            {
                                using var writeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                await _timing.RememberRejectionAsync(_db, rejectedScope, Clock.GetUtcNow(), arrConfig.Search.SearchRequestsEvery, writeDeadline.Token);
                            }
                            await _timing.CompleteAsync(_db, pacingReservation, Clock.GetUtcNow(), recordSubmissionTiming && !skipBeforePost && (replacement || !candidateRejected));
                        }
                        catch (Exception ex)
                        {
                            // The pre-dispatch reservation survives even if this acknowledgement
                            // fails. Preserve actual acceptance/progress and stop further submissions.
                            timingUncertain = true; drained = false; submissionStopped = true;
                            _logger.LogWarning(ex, "Search timing acknowledgement unavailable; the durable reservation will be recovered before another submission");
                        }
                    }
                    if (skipBeforePost)
                    {
                        if (result.BudgetExhausted) break;
                        continue;
                    }
                    if (triggered)
                    {
                        if (rejectionScope is { } acceptedScope)
                        {
                            try
                            {
                                using var writeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                await _timing.ClearRejectionAsync(_db, acceptedScope, writeDeadline.Token);
                            }
                            catch (Exception ex)
                            {
                                timingUncertain = true; drained = false; submissionStopped = true;
                                _logger.LogWarning(ex, "Accepted search refusal history could not be cleared; preserving acceptance and stopping this pass");
                            }
                        }
                        _logger.LogInformation("Search accepted for {Title} [id={ArrId}, reason={Reason}], covering {Count} items", candidate.Title, candidate.ArrId, candidate.Reason, plan.Covered.Count);
                        commandAccepted = true;
                        result.SearchesTriggered++;
                        await using (var progress = finishSearchClaim == null && sonarrAdmission?.Claim == null ? null
                            : await _db.Database.BeginTransactionAsync(cancellationToken))
                        {
                            await history.RecordAsync(plan, "submitted", cycle, cancellationToken, commandId, submittedAt, submissionId);
                            foreach (var covered in plan.Covered)
                            {
                                if (covered.ArrId <= 0) continue;
                                await MarkAsSearchedAsync(instanceName, arrConfig, covered, cancellationToken);
                                if (progress == null) result.SearchedIds.Add(covered.ArrId);
                            }
                            if (progress != null)
                            {
                                if (!Replacement(plan))
                                {
                                    if (finishSearchClaim != null) await finishSearchClaim();
                                    if (sonarrAdmission?.Claim != null)
                                        await SonarrSearchHolds.ReleaseCommittedAsync(_db, sonarrAdmission, cancellationToken);
                                }
                                await progress.CommitAsync(cancellationToken);
                                if (!Replacement(plan) && sonarrAdmission?.Claim != null) sonarrAdmission = null;
                                result.SearchedIds.AddRange(plan.Covered.Where(covered => covered.ArrId > 0).Select(covered => covered.ArrId));
                            }
                        }
                        if (finishSearchClaim != null && Replacement(plan))
                            SonarrSearchHolds.RetryCompletion.Defer(finishSearchClaim);
                        if (sonarrAdmission?.Claim != null && Replacement(plan))
                            SonarrSearchHolds.RetryCompletion.Defer(sonarrAdmission);
                        else
                            sonarrMayHaveDispatched = false;
                        if (_issues != null)
                        {
                            await _issues.ResolveAsync(SearchIssue(instanceName, "submission", SearchSubject(plan)), cancellationToken);
                            await _issues.ResolveAsync(SearchIssue(instanceName, "progress", SearchSubject(plan)), cancellationToken);
                        }
                        if (!Replacement(plan) && plan.Covered.Any(covered => covered.ArrId > 0))
                            result.AcceptedDispatches.Add(new(SearchSubject(plan), SearchDispatchFailureBinding.Bind(arrConfig, Guid.Empty),
                                recordSubmissionTiming && !timingUncertain));
                    }
                    else
                    {
                        await history.RecordAsync(plan, "submission rejected", cycle, cancellationToken);
                        var failure = FailureObservation.Current ?? FailureDiagnostics.Create("Arr", "search submission", "unknown");
                        var subject = SearchSubject(plan);
                        var issue = SearchIssue(instanceName, "submission", subject).WithFailure(failure)
                            .WithEvidence($"Candidate={candidate.Title}; Arr ID={candidate.ArrId}; endpoint={DiagnosticText.Safe(arrConfig.URI)}; search API returned false; see structured dependency evidence when available.");
                        if (!candidateRejected && !Replacement(plan) && SearchDispatchFailureBinding.IsClaimFailure(failure))
                        {
                            var attempt = Guid.ParseExact(cycle, "N");
                            var binding = new SearchDispatchFailureBinding(subject, attempt, SearchDispatchFailureBinding.Bind(arrConfig, attempt));
                            result.SearchDispatchFailure = binding;
                            issue = issue with { Evidence = issue.Evidence! with { SearchDispatchFailure = binding } };
                        }
                        if (_issues != null) await _issues.ReportAsync(issue, cancellationToken);
                        _logger.LogInformation("SearchExecutor: search not triggered for {Title}", candidate.Title);
                        // Preserve the per-item issue, but do not pin a proactive pass/year.
                        // A saved replacement must stay pending and use its row's retry delay.
                        if (candidateRejected && rejectionScope is not null) continue;
                        submissionStopped = true;
                        drained = false;
                        result.Errors.Add(FailureObservation.Current?.Summary ?? "Search submission could not be confirmed.");
                        result.CandidateRejected = candidateRejected;
                        break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (ConfigurationBusyException) { throw; }
                catch (Exception ex)
                {
                    var previouslyHeld = PreviouslyHeld(ex);
                    if (!previouslyHeld)
                    {
                        submissionStopped = true;
                        drained = false;
                        result.Errors.Add($"Failed to search {candidate.Title}: {DiagnosticText.Error(ex)}");
                    }
                    else
                    {
                        result.HeldSubmissions++;
                        if (Replacement(plan)) drained = false;
                    }
                    if (previouslyHeld)
                        _logger.LogDebug("SearchExecutor: prior search remains held for {Title}", candidate.Title);
                    else
                        _logger.LogError(ex, "SearchExecutor: error searching {Title}", candidate.Title);
                    if (!commandAccepted)
                        await history.RecordAsync(plan, previouslyHeld ? "submission held" : "submission uncertain", cycle, cancellationToken);
                    if (_issues != null)
                    {
                        var issue = SearchIssue(instanceName, commandAccepted ? "progress" : "submission", SearchSubject(plan))
                            .WithEvidence($"Candidate={candidate.Title}; Arr ID={candidate.ArrId}; commandAccepted={commandAccepted}; endpoint={DiagnosticText.Safe(arrConfig.URI)}; {DiagnosticText.Error(ex)}")
                            .WithFailure(DatabaseFailureDiagnostics.FromException(ex, "Arr", "search"));
                        if (ex is RadarrSearchSubmissionUnknownException)
                            issue = issue with { Remediation = "Verify Radarr command history. See the offline Radarr search holds instructions before allowing a retry." };
                        else if (ex is OtherArrSearchHeldException heldSearch)
                            issue = issue with
                            {
                                Remediation = heldSearch.Id != Guid.Empty
                                    ? $"Verify the command in Arr before releasing hold {heldSearch.Id:D}. Stop all Torrentarr processes and use --other-arr-search-holds."
                                    : "The saved hold could not be read. Preserve the database and verify the command before any manual search."
                            };
                        else if (ex is SonarrSearchSubmissionUnknownException sonarrFailure)
                            issue = issue with
                            {
                                Remediation = sonarrAdmission?.Claim is { } held
                                    ? $"{sonarrFailure.Remediation} Review hold {held.Id:D}; see the Sonarr search holds recovery instructions."
                                    : sonarrFailure.Remediation
                            };
                        await _issues.ReportAsync(issue, cancellationToken);
                    }
                    if (previouslyHeld) continue;
                    break;
                }
                finally
                {
                    if (sonarrAdmission?.Claim != null && !sonarrMayHaveDispatched)
                    {
                        await SonarrSearchHolds.TryReleaseAsync(_db, sonarrAdmission, _logger);
                    }
                }
            }
            finally { gate.Release(); }
        }

        result.ItemsSearched = result.SearchedIds.Count;
        result.LoopCompleted = drained;
        result.OnlyRetryResolutionFailed = !drained && !submissionStopped;
        _logger.LogInformation("Search cycle completed: {Commands} searches accepted, {Items} items searched, {Errors} errors, {Held} previously held, drained={Drained}",
            result.SearchesTriggered, result.ItemsSearched, result.Errors.Count, result.HeldSubmissions, result.LoopCompleted);
        return result;
    }

    private static List<SearchCandidate> OrderCandidates(IEnumerable<SearchCandidate> candidates, SearchConfig settings)
    {
        var ordered = candidates.OrderBy(candidate => candidate.Priority).ThenByDescending(candidate => candidate.IsTodaysRelease);
        return (settings.SearchInReverse ? ordered.ThenByDescending(candidate => candidate.Year ?? 0)
            : ordered.ThenBy(candidate => candidate.Year ?? 0)).ToList();
    }

    private static bool PreviouslyHeld(Exception ex) => ex is RadarrSearchSubmissionUnknownException { PreviouslyHeld: true }
        or OtherArrSearchHeldException { PreviouslyHeld: true };

    internal static string SearchSubject(SonarrSearchPlan plan)
    {
        var subject = plan.Command switch
        {
            "SeriesSearch" => $"series:{plan.Trigger.SeriesId}",
            "SeasonSearch" => $"season:{plan.Trigger.SeriesId}:{plan.Trigger.SeasonNumber}",
            _ => plan.Trigger.ArrId.ToString()
        };
        return SonarrSearchHolds.RetryCompletion.Subject is { } retry ? $"replacement:{retry}:{subject}" : subject;
    }

    private static SearchSubmissionTiming.CandidateScope RejectionScope(string instance, string server, string provider,
        SonarrSearchPlan plan)
    {
        var type = plan.Trigger.Type?.ToUpperInvariant() ?? "";
        var command = plan.Command.Length == 0 ? $"{provider}:{type}" : plan.Command;
        var subject = plan.Command == "EpisodeSearch"
            ? string.Join(",", plan.Covered.Select(candidate => candidate.ArrId).Distinct().Order())
            : type == "AUTHOR" ? (plan.Trigger.AuthorId ?? plan.Trigger.ArrId).ToString() : SearchSubject(plan);
        return new(instance, server, command, subject);
    }

    private static bool Replacement(SonarrSearchPlan plan) =>
        plan.Covered.Any(candidate => candidate.Reason.Equals("Retry", StringComparison.OrdinalIgnoreCase));

    internal async Task<List<SonarrSearchPlan>> PlanProactiveAsync(string instance, ArrInstanceConfig arr,
        IEnumerable<SearchCandidate> candidates, CancellationToken ct)
    {
        var ordered = OrderCandidates(candidates, arr.Search);
        if (ordered.Count == 0) return [];
        var inventory = arr.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase)
            ? await ReadEpisodeInventoryAsync(instance, ct) : [];
        return await PlanOrderedAsync(instance, arr, ordered, inventory, ct);
    }

    private async Task<List<SonarrSearchPlan>> PrepareOrderedPlansAsync(string instance, ArrInstanceConfig arr,
        List<SearchCandidate> candidates, SearchResult result, CancellationToken ct)
    {
        var isSonarr = arr.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase);
        var inventory = isSonarr ? await ReadEpisodeInventoryAsync(instance, ct) : [];
        if (isSonarr)
            candidates = await ResolveSonarrRetriesAsync(instance, arr, candidates, inventory, result, ct);
        return await PlanOrderedAsync(instance, arr, candidates, inventory, ct);
    }

    private Task<List<SonarrSearchEpisode>> ReadEpisodeInventoryAsync(string instance, CancellationToken ct) =>
        SonarrSearchScope.Project(_db.Episodes.AsNoTracking().Where(episode => episode.ArrInstance == instance)).ToListAsync(ct);

    private async Task<List<SonarrSearchPlan>> PlanOrderedAsync(string instance, ArrInstanceConfig arr,
        List<SearchCandidate> ordered, List<SonarrSearchEpisode> inventory, CancellationToken ct)
    {
        if (!arr.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase))
            return ordered.Select(candidate => new SonarrSearchPlan(candidate, "", [candidate], 1, 1)).ToList();

        var monitoredSeries = (await _db.Series.AsNoTracking().Where(entry => entry.ArrInstance == instance && entry.Monitored == true)
            .Select(entry => entry.ArrId).ToListAsync(ct)).ToHashSet();
        var plans = SonarrSearchScope.Plan(ordered, inventory, monitoredSeries, arr.Search, Clock.GetUtcNow().UtcDateTime);
        plans = await RestrictSonarrSeriesSearchesAsync(instance, arr, plans, inventory, ct);
        if (arr.Search.RecentGrabCooldownMinutes > 0 || SearchLibraryGates.Enabled(arr.Search)
            || arr.Search.UnsuccessfulSearchRestMinutes > 0)
        {
            // Broad proactive commands could include episodes blocked by an item-specific gate.
            plans = plans.SelectMany(plan => Replacement(plan) ? [plan]
                : plan.Covered.Select(candidate => new SonarrSearchPlan(candidate, "EpisodeSearch", [candidate], 1, 1))).ToList();
        }
        return plans;
    }

    internal virtual Task<SearchPacingObservation> ObservePacingAsync(ArrInstanceConfig arr, CancellationToken ct) =>
        SearchPacing.ObserveAsync(_config, arr, _torrentClients, Clock, ct, _db,
            _config.ArrInstances.FirstOrDefault(pair => ReferenceEquals(pair.Value, arr)).Key);

    private async Task<List<SearchCandidate>> ResolveSonarrRetriesAsync(string instanceName, ArrInstanceConfig config,
        List<SearchCandidate> requested, List<SonarrSearchEpisode> inventory, SearchResult searchResult, CancellationToken ct)
    {
        var knownIds = inventory.Select(e => e.ArrId).ToHashSet();
        var result = requested.Where(c => c.Reason != "Retry" || knownIds.Contains(c.ArrId)).ToList();
        foreach (var group in requested.Where(c => c.Reason == "Retry" && !knownIds.Contains(c.ArrId)).GroupBy(c => c.SeriesId))
        {
            if (group.Key is not > 0)
            {
                _logger.LogWarning("Skipping Sonarr retry without episode/series metadata; cannot verify specials permission");
                searchResult.Errors.Add("Sonarr replacement metadata is incomplete; the retry is retained.");
                continue;
            }
            try
            {
                var episodes = await ((SonarrClient)GetOrCreateClient(instanceName, config)).GetEpisodesAsync(group.Key.Value, ct);
                var retryIds = group.Select(c => c.ArrId).ToHashSet();
                foreach (var episode in episodes.Where(e => e.Id > 0))
                {
                    if (knownIds.Add(episode.Id))
                        inventory.Add(new SonarrSearchEpisode
                        {
                            ArrId = episode.Id,
                            ArrInstance = instanceName,
                            ArrSeriesId = group.Key.Value,
                            SeasonNumber = episode.SeasonNumber,
                            EpisodeNumber = episode.EpisodeNumber,
                            Monitored = episode.Monitored,
                            AirDateUtc = episode.AirDateUtc,
                            HasFile = episode.HasFile,
                            Reason = episode.FileMetadataUnavailable ? SonarrSearchScope.FileMetadataUnavailable : null,
                            Searched = true,
                            Upgrade = true
                        });
                    if (retryIds.Contains(0) || retryIds.Contains(episode.Id))
                        result.Add(new SearchCandidate
                        {
                            ArrId = episode.Id,
                            SeriesId = group.Key,
                            SeasonNumber = episode.SeasonNumber,
                            Type = "Episode",
                            Reason = "Retry"
                        });
                }
                if (!retryIds.Contains(0) && retryIds.Any(id => !knownIds.Contains(id)))
                {
                    searchResult.Errors.Add($"Unresolved Sonarr retry IDs for series {group.Key}");
                    _logger.LogWarning("Skipping unresolved Sonarr retry IDs for series {SeriesId}", group.Key);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                searchResult.Errors.Add($"Cannot resolve Sonarr retry metadata for series {group.Key}: {ex.Message}");
                _logger.LogWarning(ex, "Cannot resolve Sonarr retry metadata for series {SeriesId}; leaving retry unsubmitted", group.Key);
            }
        }
        var resolved = result.DistinctBy(c => c.ArrId).ToList();
        searchResult.RetryCandidates = resolved.Where(c => c.Reason == "Retry")
            .Concat(requested.Where(c => c.Reason == "Retry" &&
                !resolved.Any(r => r.ArrId == c.ArrId || (c.ArrId == 0 && r.SeriesId == c.SeriesId))))
            .DistinctBy(c => c.ArrId).ToList();
        return resolved;
    }

    internal virtual Task<List<SonarrSeries>> GetSonarrSeriesAsync(string instanceName, ArrInstanceConfig config, CancellationToken ct) =>
        ((SonarrClient)GetOrCreateClient(instanceName, config)).GetSeriesAsync(ct);

    private async Task<List<SonarrSearchPlan>> RestrictSonarrSeriesSearchesAsync(string instanceName, ArrInstanceConfig config,
        List<SonarrSearchPlan> plans, List<SonarrSearchEpisode> inventory, CancellationToken ct)
    {
        var allowedSpecials = SonarrSearchScope.SpecialSeries(inventory, config.Search);
        var metadataBySeries = new Dictionary<int, SonarrSeries>();
        if (plans.Any(p => p.Command == "SeriesSearch"))
        {
            try
            {
                metadataBySeries = (await GetSonarrSeriesAsync(instanceName, config, ct))
                    .DistinctBy(s => s.Id).ToDictionary(s => s.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Cannot verify Sonarr series scope; using explicit episodes"); }
        }
        var result = new List<SonarrSearchPlan>();
        Dictionary<(int Series, int Season), int>? seasonPopulations = null;
        foreach (var plan in plans)
        {
            if (plan.Command != "SeriesSearch")
            {
                result.Add(plan);
                continue;
            }
            var metadata = metadataBySeries.GetValueOrDefault(plan.Trigger.SeriesId!.Value);
            var specialsAllowed = allowedSpecials.Contains(plan.Trigger.SeriesId!.Value);
            if (metadata?.Seasons is not { } seasons)
            {
                result.AddRange(plan.Covered.Select(c => new SonarrSearchPlan(c, "EpisodeSearch", [c], 1, 1)));
                continue;
            }
            if (((specialsAllowed && config.Search.Unmonitored) || !seasons.Any(s => s.SeasonNumber == 0 && s.Monitored)) &&
                plan.Covered.All(c => seasons.Any(s => s.Monitored && s.SeasonNumber == c.SeasonNumber)))
            {
                result.Add(plan);
                continue;
            }

            // SeriesSearch has no exclude-specials parameter, so restrict its scope with season commands.
            // Keep only seasons with covered episodes so partial retries can advance past completed seasons.
            if (seasonPopulations == null)
            {
                var observedAt = DateTime.UtcNow;
                seasonPopulations = inventory.Where(episode => episode.Monitored == true && episode.AirDateUtc <= observedAt)
                    .GroupBy(episode => (episode.ArrSeriesId, episode.SeasonNumber)).ToDictionary(group => group.Key, group => group.Count());
            }
            foreach (var group in plan.Covered.Where(candidate => candidate.SeasonNumber.HasValue)
                .GroupBy(candidate => candidate.SeasonNumber!.Value).Where(group => group.Key != 0 || (specialsAllowed && config.Search.Unmonitored)))
            {
                var season = group.Key;
                var covered = group.ToList();
                var trigger = new SearchCandidate
                {
                    SeriesId = plan.Trigger.SeriesId,
                    SeasonNumber = season,
                    Type = "Episode",
                    Title = plan.Trigger.Title
                };
                result.Add(new SonarrSearchPlan(trigger, "SeasonSearch", covered, covered.Count,
                    seasonPopulations.GetValueOrDefault((trigger.SeriesId!.Value, season))));
            }
            result.AddRange(plan.Covered.Where(c => !c.SeasonNumber.HasValue ||
                (c.SeasonNumber == 0 && specialsAllowed && !config.Search.Unmonitored))
                .Select(c => new SonarrSearchPlan(c, "EpisodeSearch", [c], 1, 1)));
        }
        return result;
    }

    internal virtual async Task<bool> TriggerSonarrSearchAsync(string instanceName, ArrInstanceConfig config,
        SonarrSearchPlan plan, CancellationToken ct)
    {
        var client = (SonarrClient)GetOrCreateClient(instanceName, config);
        return await (plan.Command switch
        {
            "SeasonSearch" => client.SearchSeasonAsync(plan.Trigger.SeriesId!.Value, plan.Trigger.SeasonNumber!.Value, ct),
            "SeriesSearch" => client.SearchSeriesAsync(plan.Trigger.SeriesId!.Value, ct),
            _ => client.SearchEpisodeAsync(plan.Covered.Select(c => c.ArrId).ToList(), ct)
        });
    }

    protected virtual object GetOrCreateClient(string instanceName, ArrInstanceConfig arrConfig)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_clientCache.TryGetValue(instanceName, out var cached))
            return cached;
        object client = arrConfig.Type.ToLowerInvariant() switch
        {
            "radarr" => new RadarrClient(arrConfig.URI, arrConfig.APIKey, arrConfig.SkipTLSVerify),
            "sonarr" => new SonarrClient(arrConfig.URI, arrConfig.APIKey, arrConfig.SkipTLSVerify),
            "lidarr" => new LidarrClient(arrConfig.URI, arrConfig.APIKey, arrConfig.SkipTLSVerify),
            "readarr" => new ReadarrClient(arrConfig.URI, arrConfig.APIKey, arrConfig.SkipTLSVerify),
            _ => new object()
        };
        _clientCache[instanceName] = client;
        return client;
    }

    public virtual async Task<int> GetActiveCommandCountAsync(string instanceName, CancellationToken cancellationToken = default)
    {
        if (!_config.ArrInstances.TryGetValue(instanceName, out var arrConfig))
            return 0;

        try
        {
            var rawClient = GetOrCreateClient(instanceName, arrConfig);
            List<CommandStatus> commands = rawClient switch
            {
                RadarrClient r => await r.GetCommandsAsync(cancellationToken),
                SonarrClient s => await s.GetCommandsAsync(cancellationToken),
                LidarrClient l => await l.GetCommandsAsync(cancellationToken),
                ReadarrClient b => await b.GetCommandsAsync(cancellationToken),
                _ => new List<CommandStatus>()
            };

            var activeSearchCommands = commands.Count(c =>
                IsActiveCommandStatus(c.Status) &&
                SearchCommandNames.Contains(c.Name));

            if (_issues != null) await _issues.ResolveAsync(SearchIssue(instanceName, "capacity"), cancellationToken);
            return activeSearchCommands;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SearchExecutor: failed to get commands for {Name}", instanceName);
            if (_issues != null) await _issues.ReportAsync(SearchIssue(instanceName, "capacity").WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "Arr", "search capacity")), cancellationToken);
            throw;
        }
    }

    private static OperationalIssueReport SearchIssue(string instance, string operation, string id = "") => new(
        "search." + operation, "automation", operation == "capacity" ? "Search capacity could not be verified" : operation == "progress" ? "Accepted search progress could not be recorded" : "Arr search could not complete",
        operation == "progress" ? "Arr accepted the command, but local progress could not be recorded; a later retry may repeat it." : "Search submission is held back; affected candidates remain unsearched.", "Check Arr connectivity, command access and Logs before retrying.",
        ArrInstance: instance, SubjectType: "search", SubjectId: id);

    public bool CanSearch(int activeCommandCount, int searchLimit)
    {
        return activeCommandCount < searchLimit;
    }

    protected virtual async Task<bool> TriggerSearchForCandidateAsync(
        string instanceName,
        ArrInstanceConfig arrConfig,
        SearchCandidate candidate,
        bool useSeriesSearch,
        CancellationToken cancellationToken)
    {
        try
        {
            var rawClient = GetOrCreateClient(instanceName, arrConfig);

            switch (rawClient)
            {
                case RadarrClient radarrClient:
                    return await RadarrSearchReceipt.SubmitAsync(_db, instanceName, arrConfig, radarrClient, candidate.ArrId, cancellationToken);

                case LidarrClient lidarrClient:
                    return await OtherArrSearchReceipt.SubmitAsync(_db, instanceName, arrConfig, "AlbumSearch", candidate.ArrId,
                        () => lidarrClient.SubmitAlbumSearchAsync([candidate.ArrId], cancellationToken), cancellationToken);

                case ReadarrClient readarrClient when candidate.Type.Equals("Author", StringComparison.OrdinalIgnoreCase):
                    return await OtherArrSearchReceipt.SubmitAsync(_db, instanceName, arrConfig, "AuthorSearch", candidate.AuthorId ?? candidate.ArrId,
                        () => readarrClient.SubmitAuthorSearchAsync(candidate.AuthorId ?? candidate.ArrId, cancellationToken), cancellationToken);
                case ReadarrClient readarrClient:
                    return await OtherArrSearchReceipt.SubmitAsync(_db, instanceName, arrConfig, "BookSearch", candidate.ArrId,
                        () => readarrClient.SubmitBookSearchAsync([candidate.ArrId], cancellationToken), cancellationToken);

                default:
                    return false;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is ConfigurationBusyException or RadarrSearchSubmissionUnknownException or OtherArrSearchHeldException) { throw; }
        catch (Exception ex)
        {
            FailureObservation.Record(DatabaseFailureDiagnostics.FromException(ex, "Arr", "search submission"));
            _logger.LogWarning("Search submission unavailable for {Title}: {Diagnosis}", candidate.Title, DiagnosticText.Error(ex));
            return false;
        }
    }

    protected virtual async Task MarkAsSearchedAsync(
        string instanceName,
        ArrInstanceConfig arrConfig,
        SearchCandidate candidate,
        CancellationToken cancellationToken)
    {
        try
        {
            // Explicit retries may resolve identities from Arr before they exist in the local catalog.
            switch (arrConfig.Type.ToLowerInvariant())
            {
                case "radarr" when _db.Database.CurrentTransaction != null:
                    // Keep the accepted receipt and flags in one commit without tracking rolled-back progress.
                    var updated = await _db.Movies.Where(m => m.ArrId == candidate.ArrId && m.ArrInstance == instanceName)
                        .ExecuteUpdateWithRetryAsync(setters => setters.SetProperty(m => m.Searched, true)
                            .SetProperty(m => m.Upgrade, true), _logger, cancellationToken);
                    if (updated == 0 && candidate.Reason != "Retry")
                        throw new IOException($"Search progress row is missing for {candidate.ArrId} on {instanceName}.");
                    break;

                case "radarr":
                    var movie = await _db.Movies
                        .FirstOrDefaultAsync(m => m.ArrId == candidate.ArrId && m.ArrInstance == instanceName, cancellationToken);
                    if (movie == null && candidate.Reason != "Retry")
                        throw new IOException($"Search progress row is missing for {candidate.ArrId} on {instanceName}.");
                    if (movie != null)
                    {
                        movie.Searched = true;
                        movie.Upgrade = true;
                        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: cancellationToken);
                    }
                    break;

                case "sonarr" when _db.Database.CurrentTransaction != null:
                    var updatedEpisodes = await _db.Episodes.Where(e => e.ArrId == candidate.ArrId && e.ArrInstance == instanceName)
                        .ExecuteUpdateWithRetryAsync(setters => setters.SetProperty(e => e.Searched, true)
                            .SetProperty(e => e.Upgrade, true), _logger, cancellationToken);
                    if (updatedEpisodes == 0 && candidate.Reason != "Retry")
                        throw new IOException($"Search progress row is missing for {candidate.ArrId} on {instanceName}.");
                    break;

                case "sonarr":
                    var episode = await _db.Episodes
                        .FirstOrDefaultAsync(e => e.ArrId == candidate.ArrId && e.ArrInstance == instanceName, cancellationToken);
                    if (episode == null && candidate.Reason != "Retry")
                        throw new IOException($"Search progress row is missing for {candidate.ArrId} on {instanceName}.");
                    if (episode != null)
                    {
                        episode.Searched = true;
                        episode.Upgrade = true;
                        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: cancellationToken);
                    }
                    break;

                case "lidarr" when _db.Database.CurrentTransaction != null:
                    var updatedAlbums = await _db.Albums.Where(a => a.ArrId == candidate.ArrId && a.ArrInstance == instanceName)
                        .ExecuteUpdateWithRetryAsync(setters => setters.SetProperty(a => a.Searched, true)
                            .SetProperty(a => a.Upgrade, true), _logger, cancellationToken);
                    if (updatedAlbums == 0 && candidate.Reason != "Retry")
                        throw new IOException($"Search progress row is missing for {candidate.ArrId} on {instanceName}.");
                    break;

                case "lidarr":
                    var album = await _db.Albums
                        .FirstOrDefaultAsync(a => a.ArrId == candidate.ArrId && a.ArrInstance == instanceName, cancellationToken);
                    if (album == null && candidate.Reason != "Retry")
                        throw new IOException($"Search progress row is missing for {candidate.ArrId} on {instanceName}.");
                    if (album != null)
                    {
                        album.Searched = true;
                        album.Upgrade = true;
                        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: cancellationToken);
                    }
                    break;

                case "readarr" when candidate.Type.Equals("Author", StringComparison.OrdinalIgnoreCase):
                    break; // An author replacement must not mark a book with the same numeric ID searched.

                case "readarr" when _db.Database.CurrentTransaction != null:
                    var updatedBooks = await _db.Books.Where(b => b.ArrId == candidate.ArrId && b.ArrInstance == instanceName)
                        .ExecuteUpdateWithRetryAsync(setters => setters.SetProperty(b => b.Searched, true)
                            .SetProperty(b => b.Upgrade, true), _logger, cancellationToken);
                    if (updatedBooks == 0 && candidate.Reason != "Retry")
                        throw new IOException($"Search progress row is missing for {candidate.ArrId} on {instanceName}.");
                    break;

                case "readarr":
                    var book = await _db.Books
                        .FirstOrDefaultAsync(b => b.ArrId == candidate.ArrId && b.ArrInstance == instanceName, cancellationToken);
                    if (book == null && candidate.Reason != "Retry")
                        throw new IOException($"Search progress row is missing for {candidate.ArrId} on {instanceName}.");
                    if (book != null)
                    {
                        book.Searched = true;
                        book.Upgrade = true;
                        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: cancellationToken);
                    }
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SearchExecutor: failed to mark {Title} as searched after command acceptance", candidate.Title);
            throw;
        }
    }
}

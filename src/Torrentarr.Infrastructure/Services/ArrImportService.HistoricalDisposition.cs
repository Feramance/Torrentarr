using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal enum HistoricalImportDisposition { Unverified, Pending, Current, Verified }

public partial class ArrImportService
{
    // This is observation evidence, not an import receipt or authorization to remove anything.
    internal static string HistoricalDispositionKey(TorrentInfo torrent) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "historical-import-disposition");

    internal async Task<HistoricalImportDisposition> TryReconcileHistoricalImportAsync(TorrentInfo torrent, string category, CancellationToken ct,
        bool cachedOnly = false, DateTime? libraryVerificationStarted = null)
    {
        if (!_dbContext.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(torrent)
            || torrent.Progress != 1 || torrent.ObservedAmountLeft != 0
            || torrent.IsAutomationExcluded() || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
            || !TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State)
            || MaintenanceRecovery.IsErrorState(torrent, _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new())
            || _qbitManager.GetClient(torrent.ClientInstanceId) is not { } native
            || CategoryRoutingHelper.FindArrForProcessingCategory(_config, category) is not { } section
            || !_config.ArrInstances.TryGetValue(section, out var owner)
            || !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, owner, torrent)
            || owner.Type.ToLowerInvariant() is not ("radarr" or "sonarr"))
            return HistoricalImportDisposition.Unverified;

        var started = DateTime.UtcNow;
        var libraryCheckedAt = libraryVerificationStarted is { } watermark && watermark <= started ? watermark : started;
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(30));
        var token = budget.Token;
        var key = HistoricalDispositionKey(torrent);
        string? claim = null, scope = null;
        JToken? lastVerified = null;
        var retryPending = false;
        var sameVerifiedScope = false;
        bool ContradictoryReceipt() => ImportReceiptScope.HasConflictingLegacyScope(_dbContext, torrent, owner, "import-plan")
            || owner.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
                && ImportReceiptScope.HasConflictingLegacyScope(_dbContext, torrent, owner, "import-rescue");
        try
        {
            if (ContradictoryReceipt()) return HistoricalImportDisposition.Unverified;
            var prior = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
                .Select(row => row.Data).SingleOrDefaultAsync(token);
            var library = await TorrentLibraryIdentity.UniqueRows(_dbContext, torrent.Hash, torrent.ClientInstanceId)
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (library == null || !library.Imported || !TorrentLibraryIdentity.UnverifiedImportClaim(library, torrent)
                || library.TorrentAddedOn != torrent.AddedOn
                || !CategoryPathHelper.CategoryEquals(library.Category, owner.Category)
                || library.ArrInstance != section)
                return HistoricalImportDisposition.Unverified;
            var planKey = ImportReceiptScope.ResolveKey(_dbContext, torrent, owner, "import-plan");
            var saved = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == planKey)
                .Select(row => row.Data).SingleOrDefaultAsync(token);
            var plan = saved == null ? null : ImportPlanReceipt.Parse(saved);
            if (plan != null && (!HasImportReceiptScope(plan, torrent, section, owner)
                    || plan.ClientEndpointBinding != null && plan.ClientEndpointBinding != torrent.EndpointBinding
                    || plan.State != "confirmed"))
                return HistoricalImportDisposition.Unverified;
            // Only passive reporting can use recent evidence; recheck every 15 minutes and
            // immediately after any relevant local/config identity change. Never resume from a cached proof.
            scope = ImportFingerprint("historical-disposition-v5", _config.Settings, _config.Trackers,
                _config.GetAllTorrentClients().OrderBy(pair => pair.Key).ToArray(),
                _config.ArrInstances.OrderBy(pair => pair.Key).ToArray(), torrent.Hash, torrent.ClientInstanceId,
                torrent.EndpointBinding, torrent.AddedOn, torrent.Category, torrent.Name, torrent.SavePath, torrent.ContentPath,
                torrent.CompletionOn, section, library.Id, library.Imported, library.ImportSubmittedAt,
                library.AutoDeletePendingAddedOn, library.TorrentAddedOn, saved);
            var recorded = prior == null ? null : JObject.Parse(prior);
            lastVerified = recorded?["Disposition"]?.Value<string>() == "historical-media-not-managed"
                ? recorded : recorded?["LastVerified"];
            sameVerifiedScope = lastVerified?["Scope"]?.Value<string>() == scope
                && (recorded?["Disposition"]?.Value<string>() == "historical-media-not-managed"
                    || recorded?["Disposition"]?.Value<string>() == "retry-pending"
                        && recorded["PendingAuthority"]?.Value<bool>() == true);
            if (recorded != null && recorded["Scope"]?.Value<string>() == scope
                && recorded["CheckedAt"]?.Value<DateTime>() is { } checkedAt
                && checkedAt <= started && started - checkedAt < TimeSpan.FromSeconds(
                    recorded["Disposition"]?.Value<string>() is "checking" or "retry-pending" ? 60 : ImportPreflightCooldownSeconds))
            {
                if (recorded["Disposition"]?.Value<string>() != "historical-media-not-managed")
                    return sameVerifiedScope && (recorded["Disposition"]?.Value<string>() is "checking" or "retry-pending")
                        && (!cachedOnly || !await HasIndependentHistoricalWarningAsync(section, torrent, token))
                        ? HistoricalImportDisposition.Pending : HistoricalImportDisposition.Unverified;
                // A crash after persisting proof may leave the original issue active.
                // The independent source-fingerprint warning is not evidence this check verifies.
                if (ContradictoryReceipt()) return HistoricalImportDisposition.Unverified;
                var independentCached = await ResolveHistoricalReportsAsync(section, torrent, checkedAt,
                    recorded["LibraryCheckedAt"]?.Value<DateTime>() ?? checkedAt, token);
                // A separate physical source fault still needs ordinary reconciliation;
                // a passive historical disposition cannot suppress that verification.
                return cachedOnly && independentCached ? HistoricalImportDisposition.Unverified : HistoricalImportDisposition.Current;
            }
            // A legacy observation may prioritize fresh revalidation, but only a
            // matching structural scope can defer reporting when that check fails.
            if (cachedOnly) return lastVerified != null
                && (recorded?["Disposition"]?.Value<string>() == "historical-media-not-managed" || sameVerifiedScope)
                && lastVerified["Hash"]?.Value<string>() == torrent.Hash
                && lastVerified["ClientInstanceId"]?.Value<string>() == torrent.ClientInstanceId
                && lastVerified["EndpointBinding"]?.Value<string>() == torrent.EndpointBinding
                && lastVerified["AddedOn"]?.Value<long>() == torrent.AddedOn
                && lastVerified["Category"]?.Value<string>() == torrent.Category
                && lastVerified["SavePath"]?.Value<string>() == torrent.SavePath
                && lastVerified["ContentPath"]?.Value<string>() == torrent.ContentPath
                && lastVerified["Section"]?.Value<string>() == section
                && !await HasIndependentHistoricalWarningAsync(section, torrent, token)
                ? HistoricalImportDisposition.Pending : HistoricalImportDisposition.Unverified;

            // Bound failed scans as well; this marker is not a successful disposition and never
            // suppresses normal import verification or new issue reporting.
            var attempt = JsonConvert.SerializeObject(new
            { Scope = scope, CheckedAt = started, Disposition = "checking", LastVerified = lastVerified, PendingAuthority = false });
            if ((prior == null
                ? await _dbContext.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {attempt}) ON CONFLICT(Key) DO NOTHING", token)
                : await _dbContext.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={attempt} WHERE Key={key} AND Data={prior}", token)) != 1)
                return sameVerifiedScope ? HistoricalImportDisposition.Pending : HistoricalImportDisposition.Unverified;
            prior = claim = attempt;

            // Do not infer native file presence from a stored Imported flag. Both native
            // observations surrounding each file read must retain the parser's complete identity.
            bool CompleteHistoricalEvidence(TorrentInfo candidate) =>
                ImportSourceMatches(torrent, candidate, requireComplete: true)
                && string.Equals(candidate.Name, torrent.Name, StringComparison.Ordinal)
                && !MaintenanceRecovery.IsErrorState(candidate, _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new());
            if (!await HasUnambiguousImportSourceAsync(torrent, token)
                || await ReadHistoryInventoryAsync(native, torrent, token, CompleteHistoricalEvidence) is not { } inventory
                || inventory.Any(file => file.Priority > 0 && file.Progress != 1)
                || !inventory.Any(file => file.Priority > 0 && IsImportMedia(file.Name, owner.Type.ToLowerInvariant())))
                return HistoricalImportDisposition.Unverified;

            var type = owner.Type.ToLowerInvariant();
            var known = plan?.Files.SelectMany(file => type == "radarr"
                    ? file.MediaIds.Append(file.ParentId) : [file.ParentId]).Where(id => id > 0).ToHashSet() ?? [];
            var observed = new HashSet<HistoryInventoryEntry>();
            if (!ObserveHistoryInventory(observed, inventory)) return HistoricalImportDisposition.Unverified;
            var queues = new List<(ArrInstanceConfig Arr, JArray Rows)>();
            var entity = type == "radarr" ? "movie" : "series";
            async Task<JToken?> ReadOwnerAbsenceAsync(IArrImportClient client)
            {
                var parsed = await client.ReadImportAsync("parse?title=" + Uri.EscapeDataString(torrent.Name), token);
                var catalog = await client.ReadImportAsync(entity, token);
                var rows = ArrCatalogInventory.Read<JObject>(catalog.ToString(Formatting.None), entity,
                    type == "radarr" ? "tmdbId" : "tvdbId", numericExternalId: true,
                    additionalEvidence: type == "radarr" ? ArrCatalogInventory.ValidMovieState : ArrCatalogInventory.ValidSeriesState);
                return HistoricalMediaAbsent(type, known, rows, parsed) ? parsed : null;
            }
            JToken? initialParse = null;
            var integrations = RemovalImportIntegrations(_config, torrent).ToArray();
            if (!integrations.Any(arr => ReferenceEquals(arr, owner))) return HistoricalImportDisposition.Unverified;
            foreach (var arr in integrations)
            {
                using var client = ArrImportClient.Create(arr);
                if (await HasUnfinishedImportCommandAsync(client, torrent.Hash, token)) return HistoricalImportDisposition.Unverified;
                var queue = await ReadAttributedImportQueueAsync(_config, client, torrent, token, registry: _qbitManager,
                    nativeClient: native, requireUnambiguousHash: true, historyInventory: observed);
                queues.Add((arr, queue));
                if (!ReferenceEquals(arr, owner))
                {
                    if (queue.Count != 0) return HistoricalImportDisposition.Unverified;
                    continue;
                }
                if (plan == null && queue.Count == 0) return HistoricalImportDisposition.Unverified;
                foreach (var item in queue)
                {
                    // A current incomplete/importable queue row remains actionable; this disposition never clears it.
                    if (item["status"]?.Value<string>()?.ToLowerInvariant() != "completed"
                        || item["trackedDownloadState"]?.Value<string>()?.ToLowerInvariant() != "importblocked") return HistoricalImportDisposition.Unverified;
                    if (!TryReadHistoricalExternalId((JObject)item, entity + "Id", out var id))
                        return HistoricalImportDisposition.Unverified;
                    if (id != null) known.Add(int.Parse(id, System.Globalization.CultureInfo.InvariantCulture));
                }
                initialParse = await ReadOwnerAbsenceAsync(client);
                if (initialParse == null) return HistoricalImportDisposition.Unverified;
            }

            // A command or queue row may become active while catalog/parser requests are in flight.
            foreach (var (arr, priorQueue) in queues)
            {
                using var client = ArrImportClient.Create(arr);
                if (await HasUnfinishedImportCommandAsync(client, torrent.Hash, token)) return HistoricalImportDisposition.Unverified;
                var queue = await ReadAttributedImportQueueAsync(_config, client, torrent, token, registry: _qbitManager,
                    nativeClient: native, requireUnambiguousHash: true, historyInventory: observed);
                if (!JToken.DeepEquals(queue, priorQueue)) return HistoricalImportDisposition.Unverified;
            }

            // Recheck identity and file inventory after potentially slow Arr requests.
            if (!await HasUnambiguousImportSourceAsync(torrent, token)
                || await ReadHistoryInventoryAsync(native, torrent, token, CompleteHistoricalEvidence) is not { } finalInventory
                || !ObserveHistoryInventory(observed, finalInventory)
                || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), native))
                return HistoricalImportDisposition.Unverified;

            // Media can be added while the other Arr queues or native inventory are being checked.
            // Revalidate owner absence and the same parsed identity against its latest catalog.
            using (var client = ArrImportClient.Create(owner))
            {
                if (initialParse == null || await ReadOwnerAbsenceAsync(client) is not { } finalParse
                    || !JToken.DeepEquals(initialParse, finalParse))
                    return HistoricalImportDisposition.Unverified;
            }
            var evidence = JsonConvert.SerializeObject(new
            {
                torrent.Hash,
                torrent.ClientInstanceId,
                torrent.EndpointBinding,
                torrent.AddedOn,
                torrent.Category,
                torrent.SavePath,
                torrent.ContentPath,
                Section = section,
                Server = ArrActivityTracking.ServerKey(owner),
                Scope = scope,
                MediaIds = known.Order().ToArray(),
                CheckedAt = started,
                LibraryCheckedAt = libraryCheckedAt,
                Disposition = "historical-media-not-managed"
            });
            using (ConfigMutationGuard.EnterActionAdmission(token))
            {
                await using var transaction = await _dbContext.Database.BeginTransactionAsync(token);
                if (!_config.IsOperationCurrent() || ContradictoryReceipt() || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), native)
                    || saved != await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == planKey)
                        .Select(row => row.Data).SingleOrDefaultAsync(token))
                    return HistoricalImportDisposition.Unverified;
                var current = await TorrentLibraryIdentity.UniqueRows(_dbContext, torrent.Hash, torrent.ClientInstanceId)
                    .AsNoTracking().SingleOrDefaultAsync(token);
                if (current == null || current.Id != library.Id || !TorrentLibraryIdentity.UnverifiedImportClaim(current, torrent)
                    || current.TorrentAddedOn != library.TorrentAddedOn || current.Imported != library.Imported || current.ImportSubmittedAt != library.ImportSubmittedAt
                    || current.AutoDeletePendingAddedOn != library.AutoDeletePendingAddedOn
                    || current.ArrInstance != library.ArrInstance || current.Category != library.Category)
                    return HistoricalImportDisposition.Unverified;
                var stored = await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE torrentarr_maintenance_state SET Data={evidence} WHERE Key={key} AND Data={prior}", token);
                if (stored != 1 || !_config.IsOperationCurrent()) return HistoricalImportDisposition.Unverified;
                await transaction.CommitAsync(token);
                claim = null;
            }
            if (ContradictoryReceipt()) return HistoricalImportDisposition.Unverified;
            var independentWarning = await ResolveHistoricalReportsAsync(section, torrent, started, libraryCheckedAt, token);
            return independentWarning || !_config.IsOperationCurrent() ? HistoricalImportDisposition.Current : HistoricalImportDisposition.Verified;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            retryPending = sameVerifiedScope;
            return retryPending ? HistoricalImportDisposition.Pending : HistoricalImportDisposition.Unverified;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            retryPending = sameVerifiedScope;
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Historical import disposition remains held for {Hash}: {Error}", torrent.Hash, DiagnosticText.Error(ex));
            var cause = FailureDiagnostics.FromException(ex, "Arr or torrent client", "verify historical import").Cause;
            retryPending = sameVerifiedScope && (cause is "timeout" or "connection" or "dns" or "rate-limit" or "service" or "database-busy"
                || ex is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 });
            return retryPending ? HistoricalImportDisposition.Pending : HistoricalImportDisposition.Unverified;
        }
        finally
        {
            if (claim != null)
            {
                var disposition = retryPending ? "retry-pending" : "attempted";
                try
                {
                    await MaintenancePersistence.FinishClaimAsync(_dbContext, key, claim, JsonConvert.SerializeObject(new
                    { Scope = scope, CheckedAt = started, Disposition = disposition, LastVerified = lastVerified, PendingAuthority = sameVerifiedScope && disposition == "retry-pending" }));
                }
                catch (Exception ex)
                {
                    _logger.LogDebug("Historical import observation could not be finalized: {Error}", DiagnosticText.Error(ex));
                }
            }
        }
    }


    private async Task<bool> HasIndependentHistoricalWarningAsync(string section, TorrentInfo torrent, CancellationToken ct)
    {
        if (_issues == null) return false;
        var generic = LibraryBindingIssue(section, torrent);
        ClientIdentityQuery.Prepare(_dbContext);
        return await _dbContext.OperationalIssues.AsNoTracking().AnyAsync(row => row.ResolvedAt == null
            && row.Code == generic.Code && row.SubjectType == generic.SubjectType && row.SubjectId == generic.SubjectId
            && ClientIdentityQuery.Matches(row.ArrInstance, generic.ArrInstance) && ClientIdentityQuery.Matches(row.ClientInstance, generic.ClientInstance)
            && (row.Impact != generic.Impact || row.Remediation != generic.Remediation), ct)
            || _issues.Pending.Any(p => !p.Resolved && p.Report.Code == generic.Code && p.Report.SubjectType == generic.SubjectType
                && p.Report.SubjectId == generic.SubjectId && p.Report.ArrInstance.Equals(generic.ArrInstance, StringComparison.OrdinalIgnoreCase)
                && p.Report.ClientInstance.Equals(generic.ClientInstance, StringComparison.OrdinalIgnoreCase)
                && (p.Report.Impact != generic.Impact || p.Report.Remediation != generic.Remediation));
    }

    private async Task<bool> ResolveHistoricalReportsAsync(string section, TorrentInfo torrent, DateTime checkedAt, DateTime libraryCheckedAt, CancellationToken ct)
    {
        if (_issues == null || !_config.IsOperationCurrent()) return false;
        const string resolution = "Historical claim retained; current Arr catalog no longer manages this media and no import is active.";
        var legacy = LegacyBindingIssue(section, torrent);
        var generic = LibraryBindingIssue(section, torrent);
        bool IsIndependent(string impact, string remediation) => impact != generic.Impact || remediation != generic.Remediation;
        bool SameSubject(PendingOperationalIssue p) => !p.Resolved
            && p.Report.SubjectType == generic.SubjectType && p.Report.SubjectId == generic.SubjectId
            && p.Report.ArrInstance.Equals(generic.ArrInstance, StringComparison.OrdinalIgnoreCase)
            && p.Report.ClientInstance.Equals(generic.ClientInstance, StringComparison.OrdinalIgnoreCase);
        // Flush only if a matching older buffered observation needs to become a
        // durable exact row before CAS; no generic resolution can overwrite a newer failure.
        if (_issues is OperationalIssueReporter reporter && _issues.Pending.Any(p => SameSubject(p)
            && (p.Report.Code == legacy.Code && p.ObservedAt < checkedAt
                || p.Report.Code == generic.Code && p.ObservedAt < libraryCheckedAt && !IsIndependent(p.Report.Impact, p.Report.Remediation))))
            await reporter.FlushAsync(ct);
        ClientIdentityQuery.Prepare(_dbContext);
        var rows = await _dbContext.OperationalIssues.AsNoTracking().Where(row => row.ResolvedAt == null
            && row.SubjectType == generic.SubjectType && row.SubjectId == generic.SubjectId
            && ClientIdentityQuery.Matches(row.ArrInstance, generic.ArrInstance)
            && ClientIdentityQuery.Matches(row.ClientInstance, generic.ClientInstance)
            && (row.Code == legacy.Code || row.Code == generic.Code)).ToListAsync(ct);
        var independent = rows.Any(row => row.Code == generic.Code && IsIndependent(row.Impact, row.Remediation))
            || _issues.Pending.Any(p => SameSubject(p) && p.Report.Code == generic.Code && IsIndependent(p.Report.Impact, p.Report.Remediation));
        foreach (var row in rows.Where(row => row.Code == legacy.Code && row.LastObserved < checkedAt
            || row.Code == generic.Code && row.LastObserved < libraryCheckedAt && !IsIndependent(row.Impact, row.Remediation)))
        {
            var issue = row.Code == legacy.Code ? legacy : generic;
            // Exact row CAS (including evidence) cannot close a separately reported
            // changed-source failure even if it races this historical observation.
            await _issues.TryResolveExactVerifiedAsync(issue with { ClientInstance = row.ClientInstance },
                new(row.Id, row.ArrInstance, row.LastObserved, row.Occurrences, row.EvidenceJson),
                row.Code == legacy.Code ? checkedAt : libraryCheckedAt, resolution, ct);
        }
        return independent;
    }

    internal static bool HistoricalMediaAbsent(string type, IReadOnlySet<int> priorIds, IReadOnlyList<JObject> catalog, JToken parsed)
    {
        if (type is not ("radarr" or "sonarr")) return false;
        var movie = type == "radarr";
        var entity = movie ? "movie" : "series";
        var parsedName = movie ? "parsedMovieInfo" : "parsedEpisodeInfo";
        var titleField = movie ? "movieTitle" : "seriesTitle";
        if (parsed is not JObject response || ArrQueuePaging.HasAmbiguousFields(response)
            || response[parsedName] is not JObject info || ArrQueuePaging.HasAmbiguousFields(info)
            || info[titleField] is not JValue { Value: string title } || string.IsNullOrWhiteSpace(title)
            || response.Property(entity, StringComparison.OrdinalIgnoreCase) is { } entityProperty
                && (entityProperty.Name != entity || entityProperty.Value.Type != JTokenType.Null))
            return false;

        // Episode resources are positive current media evidence even if the series response is malformed.
        if (!movie && response.Property("episodes", StringComparison.OrdinalIgnoreCase) is { } episodes
            && (episodes.Name != "episodes" || episodes.Value.Type != JTokenType.Null
                && episodes.Value is not JArray { Count: 0 }))
            return false;
        if (!TryReadHistoricalExternalId(info, entity + "Id", out var fromInfoId)
            || !TryReadHistoricalExternalId(response, entity + "Id", out var fromResponseId)
            || fromInfoId != null && fromResponseId != null && fromInfoId != fromResponseId)
            return false;
        var parsedInternalId = fromInfoId ?? fromResponseId;

        // Stock Radarr/Sonarr parsers omit a null entity when mapping fails. A successful parse
        // alone is not absence: independently check every reported title variant and identity.
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!AddHistoricalTitles(info, titles, titleField, "primaryMovieTitle", "originalTitle")
            || !AddHistoricalTitleArray(info, "movieTitles", titles) || titles.Count == 0)
            return false;
        if (info.Property("seriesTitleInfo", StringComparison.OrdinalIgnoreCase) is { } seriesInfo
            && (seriesInfo.Name != "seriesTitleInfo" || seriesInfo.Value.Type != JTokenType.Null
                && (seriesInfo.Value is not JObject seriesTitles || ArrQueuePaging.HasAmbiguousFields(seriesTitles)
                    || !AddHistoricalTitles(seriesTitles, titles, "title", "titleWithoutYear")
                    || !AddHistoricalTitleArray(seriesTitles, "allTitles", titles))))
            return false;
        var idFields = movie ? new[] { "tmdbId", "imdbId" } : ["tvdbId", "tmdbId", "tvMazeId", "tvRageId", "imdbId"];
        var parsedIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in idFields)
        {
            if (!TryReadHistoricalExternalId(info, field, out var fromInfo)
                || !TryReadHistoricalExternalId(response, field, out var fromResponse)
                || fromInfo != null && fromResponse != null && !string.Equals(fromInfo, fromResponse, StringComparison.OrdinalIgnoreCase))
                return false;
            if ((fromInfo ?? fromResponse) is { } id) parsedIds[field] = id;
        }
        foreach (var row in catalog)
        {
            if (ArrQueuePaging.HasAmbiguousFields(row) || !TryReadHistoricalExternalId(row, "id", out var catalogInternalId)
                || catalogInternalId == null || catalogInternalId == parsedInternalId
                || priorIds.Contains(int.Parse(catalogInternalId, System.Globalization.CultureInfo.InvariantCulture))
                || row["title"] is not JValue { Value: string current } || string.IsNullOrWhiteSpace(current))
                return false;
            var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!AddHistoricalTitles(row, aliases, "title", "originalTitle", "cleanTitle", "cleanOriginalTitle", "sortTitle")
                || aliases.Count == 0)
                return false;
            if (row.Property("alternateTitles", StringComparison.OrdinalIgnoreCase) is { } alternate
                && (alternate.Name != "alternateTitles" || alternate.Value.Type != JTokenType.Null
                    && (alternate.Value is not JArray list || list.Any(item => item is not JObject alias
                        || ArrQueuePaging.HasAmbiguousFields(alias)
                        || alias["title"] is not JValue { Value: string name } || string.IsNullOrWhiteSpace(name)
                        || !AddHistoricalTitles(alias, aliases, "title", "cleanTitle")))))
                return false;
            if (aliases.Overlaps(titles)) return false;
            foreach (var field in idFields)
            {
                if (!TryReadHistoricalExternalId(row, field, out var catalogId)
                    || parsedIds.TryGetValue(field, out var parsedId)
                        && (catalogId == null || string.Equals(parsedId, catalogId, StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
        }
        return true;
    }

    private static bool AddHistoricalTitles(JObject source, HashSet<string> titles, params string[] fields)
    {
        foreach (var field in fields)
        {
            if (source.Property(field, StringComparison.OrdinalIgnoreCase) is not { } property) continue;
            if (property.Name != field || property.Value.Type is not (JTokenType.Null or JTokenType.String)) return false;
            if (property.Value.Value<string>() is { } value && !string.IsNullOrWhiteSpace(value)
                && !AddHistoricalTitle(titles, value)) return false;
        }
        return true;
    }

    private static bool AddHistoricalTitleArray(JObject source, string field, HashSet<string> titles)
        => source.Property(field, StringComparison.OrdinalIgnoreCase) is not { } property
            || property.Name == field && (property.Value.Type == JTokenType.Null || property.Value is JArray list
                && list.All(item => item is JValue { Value: string title } && AddHistoricalTitle(titles, title)));

    private static bool AddHistoricalTitle(HashSet<string> titles, string title)
    {
        var normalized = string.Concat(title.Normalize(NormalizationForm.FormD).EnumerateRunes().Where(Rune.IsLetterOrDigit)
            .Select(rune => rune.ToString()));
        if (normalized.Length == 0) return false;
        titles.Add(normalized);
        return true;
    }

    private static bool TryReadHistoricalExternalId(JObject source, string field, out string? id)
    {
        id = null;
        if (source.Property(field, StringComparison.OrdinalIgnoreCase) is not { } property) return true;
        if (property.Name != field) return false;
        if (property.Value.Type == JTokenType.Null) return true;
        if (field == "imdbId")
        {
            if (property.Value is not JValue { Value: string value }) return false;
            if (string.IsNullOrWhiteSpace(value)) return true;
            if (!value.StartsWith("tt", StringComparison.OrdinalIgnoreCase) || value.Length <= 2 || !value[2..].All(char.IsAsciiDigit))
                return false;
            id = value;
            return true;
        }
        if (property.Value.Type != JTokenType.Integer || !int.TryParse(property.Value.ToString(), out var number) || number < 0)
            return false;
        if (number > 0) id = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }
}

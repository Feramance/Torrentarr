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

internal enum HistoricalImportDisposition { Unverified, Current, Verified }

public partial class ArrImportService
{
    // This is observation evidence, not an import receipt or authorization to remove anything.
    internal static string HistoricalDispositionKey(TorrentInfo torrent) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "historical-import-disposition");

    internal async Task<HistoricalImportDisposition> TryReconcileHistoricalImportAsync(TorrentInfo torrent, string category, CancellationToken ct,
        bool cachedOnly = false)
    {
        if (!_dbContext.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(torrent)
            || torrent.Progress != 1 || torrent.ObservedAmountLeft != 0
            || torrent.IsAutomationExcluded() || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
            || !TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State)
            || MaintenanceRecovery.IsErrorState(torrent, _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new())
            || _qbitManager.GetClient(torrent.ClientInstanceId) is not { } native
            || CategoryOwnershipHelper.FindArrSectionForCategory(_config, category) is not { } section
            || !_config.ArrInstances.TryGetValue(section, out var owner)
            || !CategoryOwnershipHelper.ArrOwnsTorrent(_config, owner, torrent)
            || owner.Type.ToLowerInvariant() is not ("radarr" or "sonarr"))
            return HistoricalImportDisposition.Unverified;

        var started = DateTime.UtcNow;
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(30));
        var token = budget.Token;
        try
        {
            var key = HistoricalDispositionKey(torrent);
            var prior = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
                .Select(row => row.Data).SingleOrDefaultAsync(token);
            var library = await TorrentLibraryIdentity.UniqueRows(_dbContext, torrent.Hash, torrent.ClientInstanceId)
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (library == null || !library.Imported || !TorrentLibraryIdentity.UnverifiedImportClaim(library, torrent)
                || library.TorrentAddedOn != torrent.AddedOn
                || !CategoryPathHelper.CategoryEquals(library.Category, owner.Category)
                || library.ArrInstance != section)
                return HistoricalImportDisposition.Unverified;
            var planKey = ImportPlanReceipt.Key(torrent);
            var saved = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == planKey)
                .Select(row => row.Data).SingleOrDefaultAsync(token);
            var plan = saved == null ? null : ImportPlanReceipt.Parse(saved);
            if (plan != null && (!HasImportReceiptScope(plan, torrent, section, owner)
                    || plan.ClientEndpointBinding != null && plan.ClientEndpointBinding != torrent.EndpointBinding
                    || plan.State != "confirmed"))
                return HistoricalImportDisposition.Unverified;
            // Only passive reporting can use recent evidence; recheck every 15 minutes and
            // immediately after any relevant local/config identity change. Never resume from a cached proof.
            var scope = ImportFingerprint("historical-disposition-v4", _config.Revision, _config.Settings, _config.Trackers,
                _config.GetAllTorrentClients().OrderBy(pair => pair.Key).ToArray(),
                _config.ArrInstances.OrderBy(pair => pair.Key).ToArray(), torrent.Hash, torrent.ClientInstanceId,
                torrent.EndpointBinding, torrent.AddedOn, torrent.Category, torrent.Name, torrent.SavePath, torrent.ContentPath,
                torrent.CompletionOn, section, library.Id, library.Imported, library.ImportSubmittedAt,
                library.AutoDeletePendingAddedOn, library.TorrentAddedOn, saved);
            if (prior != null && JObject.Parse(prior) is { } recorded
                && recorded["Scope"]?.Value<string>() == scope
                && recorded["CheckedAt"]?.Value<DateTime>() is { } checkedAt
                && checkedAt <= started && started - checkedAt < TimeSpan.FromSeconds(ImportPreflightCooldownSeconds))
            {
                if (recorded["Disposition"]?.Value<string>() != "historical-media-not-managed")
                    return HistoricalImportDisposition.Unverified;
                // A crash after persisting proof may leave the original issue active. Retry
                // resolution with the original verification watermark, never a new timestamp.
                if (_issues != null && _config.IsOperationCurrent())
                {
                    var issue = LegacyBindingIssue(section, torrent);
                    ClientIdentityQuery.Prepare(_dbContext);
                    var codes = await _dbContext.OperationalIssues.AsNoTracking().Where(row => row.ResolvedAt == null
                            && row.LastObserved < checkedAt && row.SubjectType == issue.SubjectType && row.SubjectId == issue.SubjectId
                            && ClientIdentityQuery.Matches(row.ArrInstance, issue.ArrInstance)
                            && ClientIdentityQuery.Matches(row.ClientInstance, issue.ClientInstance)
                            && (row.Code == "import.library-binding" || row.Code == "import.legacy-binding"))
                        .Select(row => row.Code).Distinct().ToListAsync(token);
                    foreach (var pending in _issues.Pending.Where(p => !p.Resolved && p.ObservedAt < checkedAt
                                 && p.Report.SubjectType == issue.SubjectType && p.Report.SubjectId == issue.SubjectId
                                 && p.Report.ArrInstance.Equals(issue.ArrInstance, StringComparison.OrdinalIgnoreCase)
                                 && p.Report.ClientInstance.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase)
                                 && p.Report.Code is "import.library-binding" or "import.legacy-binding"))
                        codes.Add(pending.Report.Code);
                    foreach (var code in codes.Distinct())
                        await _issues.ResolveVerifiedAsync(issue with { Code = code }, checkedAt,
                            "Historical claim retained; current Arr catalog no longer manages this media and no import is active.", token);
                }
                return HistoricalImportDisposition.Current;
            }
            if (cachedOnly) return HistoricalImportDisposition.Unverified;

            // Bound failed scans as well; this marker is not a successful disposition and never
            // suppresses normal import verification or new issue reporting.
            var attempt = JsonConvert.SerializeObject(new { Scope = scope, CheckedAt = started, Disposition = "attempted" });
            if ((prior == null
                ? await _dbContext.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {attempt}) ON CONFLICT(Key) DO NOTHING", token)
                : await _dbContext.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={attempt} WHERE Key={key} AND Data={prior}", token)) != 1)
                return HistoricalImportDisposition.Unverified;
            prior = attempt;

            // Do not infer native file presence from a stored Imported flag. Both native
            // observations surrounding each file read must retain the parser's complete identity.
            bool CompleteHistoricalEvidence(TorrentInfo candidate) =>
                ImportSourceMatches(torrent, candidate, requireComplete: true)
                && string.Equals(candidate.Name, torrent.Name, StringComparison.Ordinal)
                && !MaintenanceRecovery.IsErrorState(candidate, _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new());
            if (!await IsUniqueExternalImportOwnerAsync(torrent, token)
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
                var queue = await ReadOwnedImportQueueAsync(_config, client, torrent, token, registry: _qbitManager,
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
                var queue = await ReadOwnedImportQueueAsync(_config, client, torrent, token, registry: _qbitManager,
                    nativeClient: native, requireUnambiguousHash: true, historyInventory: observed);
                if (!JToken.DeepEquals(queue, priorQueue)) return HistoricalImportDisposition.Unverified;
            }

            // Recheck identity and file inventory after potentially slow Arr requests.
            if (!await IsUniqueExternalImportOwnerAsync(torrent, token)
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
                Disposition = "historical-media-not-managed"
            });
            using (ConfigMutationGuard.EnterActionAdmission(token))
            {
                await using var transaction = await _dbContext.Database.BeginTransactionAsync(token);
                if (!_config.IsOperationCurrent() || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), native)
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
            }
            if (_issues != null && _config.IsOperationCurrent())
                await _issues.ResolveVerifiedAsync(LegacyBindingIssue(section, torrent), started,
                    "Historical claim retained; current Arr catalog no longer manages this media and no import is active.", token);
            return HistoricalImportDisposition.Verified;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return HistoricalImportDisposition.Unverified; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Historical import disposition remains held for {Hash}: {Error}", torrent.Hash, DiagnosticText.Error(ex));
            return HistoricalImportDisposition.Unverified;
        }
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

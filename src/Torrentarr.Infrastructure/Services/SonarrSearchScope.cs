using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database.Models;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

internal sealed record SonarrSearchPlan(
    SearchCandidate Trigger, string Command, List<SearchCandidate> Covered, int EligibleCount, int TotalCount);

// Read-only population evidence; intentionally excludes unrelated file/profile/catalog metadata.
internal sealed class SonarrSearchEpisode
{
    public int ArrId { get; init; }
    public string ArrInstance { get; init; } = "";
    public int ArrSeriesId { get; init; }
    public string? SeriesTitle { get; init; }
    public int SeasonNumber { get; init; }
    public int EpisodeNumber { get; init; }
    public DateTime? AirDateUtc { get; init; }
    public bool? Monitored { get; init; }
    public bool HasFile { get; init; }
    public string? Reason { get; init; }
    public bool Searched { get; init; }
    public bool Upgrade { get; init; }
    public bool IsRequest { get; init; }
    public bool QualityMet { get; init; }
    public bool CustomFormatMet { get; init; }
}

internal static class SonarrSearchScope
{
    internal const string FileMetadataUnavailable = "FileMetadataUnavailable";

    internal static IQueryable<SonarrSearchEpisode> Project(IQueryable<EpisodeFilesModel> episodes) => episodes.Select(e => new SonarrSearchEpisode
    {
        ArrId = e.ArrId,
        ArrInstance = e.ArrInstance,
        ArrSeriesId = e.ArrSeriesId,
        SeriesTitle = e.SeriesTitle,
        SeasonNumber = e.SeasonNumber,
        EpisodeNumber = e.EpisodeNumber,
        AirDateUtc = e.AirDateUtc,
        Monitored = e.Monitored,
        HasFile = e.HasFile,
        Reason = e.Reason,
        Searched = e.Searched,
        Upgrade = e.Upgrade,
        IsRequest = e.IsRequest,
        QualityMet = e.QualityMet,
        CustomFormatMet = e.CustomFormatMet
    });

    private static bool UnverifiedInstalled(SonarrSearchEpisode episode) => episode.HasFile && episode.Reason == FileMetadataUnavailable;

    internal static List<SearchCandidate> Candidates(IReadOnlyList<SonarrSearchEpisode> inventory, SearchConfig config,
        DateTime now, bool upgradesOnly = false, ILogger? logger = null)
    {
        var specialsAllowed = SpecialSeries(inventory, config);
        var candidates = new List<SearchCandidate>();
        var candidateIds = new HashSet<int>();
        foreach (var episode in inventory)
        {
            if ((!config.Unmonitored && episode.Monitored != true) ||
                (episode.SeasonNumber == 0 && !specialsAllowed.Contains(episode.ArrSeriesId)))
            {
                logger?.LogDebug("Search skipped for {Title} S{Season}E{Episode} [id={ArrId}, instance={Instance}]: monitored={Monitored}, specialsAllowed={Specials}",
                    episode.SeriesTitle, episode.SeasonNumber, episode.EpisodeNumber, episode.ArrId, episode.ArrInstance,
                    episode.Monitored, specialsAllowed.Contains(episode.ArrSeriesId));
                continue;
            }

            if (UnverifiedInstalled(episode)) continue;
            string? reason = null;
            if (config.DoUpgradeSearch)
            {
                if (episode.HasFile && !episode.Upgrade) reason = "Upgrade";
            }
            else if (!episode.Searched)
            {
                if (!episode.HasFile && config.SearchMissing && !upgradesOnly &&
                    episode.Reason != "NotAvailable" && (episode.AirDateUtc.HasValue && episode.AirDateUtc <= now)) reason = "Missing";
                else if (episode.HasFile && config.CustomFormatUnmetSearch && !episode.CustomFormatMet) reason = "CustomFormat";
                else if (episode.HasFile && config.QualityUnmetSearch && !episode.QualityMet) reason = "Quality";
            }
            if (logger?.IsEnabled(LogLevel.Debug) == true)
                logger.LogDebug("Search eligibility for {Title} S{Season}E{Episode} [id={ArrId}, instance={Instance}]: reason={Reason}, hasFile={HasFile}, searched={Searched}, upgrade={Upgrade}, airDate={AirDate}, qualityMet={Quality}, customFormatMet={CustomFormat}",
                    episode.SeriesTitle, episode.SeasonNumber, episode.EpisodeNumber, episode.ArrId, episode.ArrInstance,
                    reason ?? "No enabled search applies", episode.HasFile, episode.Searched, episode.Upgrade, episode.AirDateUtc, episode.QualityMet, episode.CustomFormatMet);
            if (reason == null || !candidateIds.Add(episode.ArrId)) continue;

            candidates.Add(new SearchCandidate
            {
                ArrId = episode.ArrId,
                Title = $"{episode.SeriesTitle} S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}",
                Type = "Episode",
                Reason = reason,
                Priority = reason switch { "Missing" when episode.IsRequest => 0, "Missing" => 1, "CustomFormat" => 2, "Quality" => 3, _ => 4 },
                SeriesId = episode.ArrSeriesId > 0 ? episode.ArrSeriesId : null,
                SeasonNumber = episode.SeasonNumber,
                EpisodeNumber = episode.EpisodeNumber,
                AirDate = episode.AirDateUtc,
                Year = episode.AirDateUtc?.Year,
                IsTodaysRelease = config.PrioritizeTodaysReleases && episode.AirDateUtc >= now.AddHours(-25) && episode.AirDateUtc <= now.AddHours(-1)
            });
        }
        return candidates;
    }

    internal static List<SonarrSearchPlan> Plan(List<SearchCandidate> requested,
        List<SonarrSearchEpisode> inventory, IReadOnlySet<int> monitoredSeries, SearchConfig config, DateTime now)
    {
        var mode = config.SearchBySeries;
        var specialsAllowed = SpecialSeries(inventory, config);
        var needs = Candidates(inventory, config, now).ToDictionary(c => c.ArrId);
        var byId = new Dictionary<int, SonarrSearchEpisode>();
        foreach (var episode in inventory) byId.TryAdd(episode.ArrId, episode);
        var retries = requested.Where(c => c.Reason == "Retry").ToList();
        foreach (var retry in retries)
        {
            if (byId.TryGetValue(retry.ArrId, out var episode))
            {
                retry.SeriesId = episode.ArrSeriesId > 0 ? episode.ArrSeriesId : null;
                retry.SeasonNumber = episode.SeasonNumber;
                retry.EpisodeNumber = episode.EpisodeNumber;
            }
            needs[retry.ArrId] = retry;
        }
        var plans = new List<SonarrSearchPlan>();
        var coveredIds = new HashSet<int>();
        var populationIds = new HashSet<int>();
        var seriesPopulation = new Dictionary<int, int>();
        var seasonPopulation = new Dictionary<(int, int), int>();
        var seriesNeeds = new Dictionary<int, List<SearchCandidate>>();
        var seasonNeeds = new Dictionary<(int, int), List<SearchCandidate>>();
        foreach (var episode in inventory)
        {
            if (episode.Monitored != true || (episode.SeasonNumber == 0 && !specialsAllowed.Contains(episode.ArrSeriesId))
                || !(episode.AirDateUtc <= now)) continue;
            var seriesId = episode.ArrSeriesId;
            var seasonKey = (seriesId, episode.SeasonNumber);
            populationIds.Add(episode.ArrId);
            seriesPopulation[seriesId] = seriesPopulation.GetValueOrDefault(seriesId) + 1;
            seasonPopulation[seasonKey] = seasonPopulation.GetValueOrDefault(seasonKey) + 1;
            if (!needs.TryGetValue(episode.ArrId, out var need)) continue;
            if (!seriesNeeds.TryGetValue(seriesId, out var seriesCandidates))
                seriesNeeds[seriesId] = seriesCandidates = [];
            seriesCandidates.Add(need);
            if (!seasonNeeds.TryGetValue(seasonKey, out var seasonCandidates))
                seasonNeeds[seasonKey] = seasonCandidates = [];
            seasonCandidates.Add(need);
        }
        var unverifiedSeries = inventory.Where(UnverifiedInstalled).Select(e => e.ArrSeriesId).ToHashSet();
        var unverifiedSeasons = inventory.Where(UnverifiedInstalled).Select(e => (e.ArrSeriesId, e.SeasonNumber)).ToHashSet();
        // Explicit series mode used to rescan the entire catalogue for every series.
        // Keep the original needs-then-requested order and exact population scope.
        var explicitSeriesNeeds = mode == "series" ? needs.Values.Concat(requested)
            .Where(candidate => populationIds.Contains(candidate.ArrId)).ToLookup(candidate => candidate.SeriesId) : null;

        foreach (var candidate in requested.DistinctBy(c => c.ArrId))
        {
            if (coveredIds.Contains(candidate.ArrId)) continue;
            if (candidate.Reason != "Retry" && byId.TryGetValue(candidate.ArrId, out var saved) && UnverifiedInstalled(saved)) continue;
            if (candidate.SeasonNumber == 0 && (!candidate.SeriesId.HasValue || !specialsAllowed.Contains(candidate.SeriesId.Value))) continue;
            // A previous pass may already have covered this episode as part of a broader search.
            if (mode == "smart" && byId.ContainsKey(candidate.ArrId) && !needs.ContainsKey(candidate.ArrId)) continue;
            var command = "EpisodeSearch";
            var covered = new List<SearchCandidate> { needs.GetValueOrDefault(candidate.ArrId, candidate) };
            var total = 1;
            var eligible = 1;
            var knownMonitored = byId.TryGetValue(candidate.ArrId, out var known) && known.Monitored == true;
            if (candidate.SeriesId is > 0 && mode == "series" && !unverifiedSeries.Contains(candidate.SeriesId.Value) && knownMonitored && populationIds.Contains(candidate.ArrId))
            {
                command = "SeriesSearch";
                covered = explicitSeriesNeeds![candidate.SeriesId].ToList();
                eligible = covered.DistinctBy(c => c.ArrId).Count();
                total = seriesPopulation.GetValueOrDefault(candidate.SeriesId.Value);
            }
            else if (mode == "season" && candidate.SeriesId is > 0 && candidate.SeasonNumber.HasValue &&
                !unverifiedSeasons.Contains((candidate.SeriesId.Value, candidate.SeasonNumber.Value)) && (config.Unmonitored || candidate.SeasonNumber != 0) && knownMonitored && populationIds.Contains(candidate.ArrId))
            {
                command = "SeasonSearch";
                var seasonKey = (candidate.SeriesId.Value, candidate.SeasonNumber.Value);
                covered = seasonNeeds.GetValueOrDefault(seasonKey, [candidate]);
                eligible = covered.Count;
                total = seasonPopulation.GetValueOrDefault(seasonKey);
            }
            else if (mode == "smart" && candidate.SeriesId is > 0 &&
                byId.TryGetValue(candidate.ArrId, out var current) && current.Monitored == true &&
                populationIds.Contains(candidate.ArrId) && monitoredSeries.Contains(candidate.SeriesId.Value))
            {
                var allSeriesNeeds = seriesNeeds.GetValueOrDefault(candidate.SeriesId.Value, []);
                total = seriesPopulation.GetValueOrDefault(candidate.SeriesId.Value);
                eligible = allSeriesNeeds.Count;
                if (eligible >= 2 && eligible * 2 > total && !unverifiedSeries.Contains(candidate.SeriesId.Value))
                {
                    command = "SeriesSearch";
                    covered = allSeriesNeeds;
                }
                else if (candidate.SeasonNumber.HasValue)
                {
                    var seasonKey = (candidate.SeriesId.Value, candidate.SeasonNumber.Value);
                    var allSeasonNeeds = seasonNeeds.GetValueOrDefault(seasonKey, []);
                    total = seasonPopulation.GetValueOrDefault(seasonKey);
                    eligible = allSeasonNeeds.Count;
                    if (eligible >= 2 && eligible * 2 > total && !unverifiedSeasons.Contains(seasonKey) && (config.Unmonitored || candidate.SeasonNumber != 0))
                    {
                        command = "SeasonSearch";
                        covered = allSeasonNeeds;
                    }
                }
            }
            covered = covered.DistinctBy(c => c.ArrId).ToList();
            plans.Add(new SonarrSearchPlan(candidate, command, covered, eligible, total));
            coveredIds.UnionWith(covered.Select(c => c.ArrId));
        }

        // Queue retries already use one EpisodeSearch payload for all remaining affected IDs.
        if (retries.Count == requested.Count && retries.Count > 0)
        {
            var episodePlans = plans.Where(p => p.Command == "EpisodeSearch").ToList();
            if (episodePlans.Count > 1)
            {
                plans.RemoveAll(p => p.Command == "EpisodeSearch");
                plans.Add(episodePlans[0] with { Covered = episodePlans.SelectMany(p => p.Covered).ToList() });
            }
        }
        return plans;
    }

    internal static HashSet<int> SpecialSeries(IEnumerable<SonarrSearchEpisode> inventory, SearchConfig config) =>
        config.AlsoSearchSpecials
            ? inventory.Where(e => e.ArrSeriesId > 0 && e.SeasonNumber == 0 && e.Monitored == true)
                .Select(e => e.ArrSeriesId).ToHashSet()
            : [];
}

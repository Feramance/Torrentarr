using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Per-Arr year progression stored in SQLite rather than retained catalog data.</summary>
public sealed class SearchYearCursor
{
    private sealed record YearScope(string Endpoint, string Type, string Category, bool Enabled, bool Reverse,
        bool Unmonitored, bool Specials, bool Missing, bool Upgrade, bool Quality, bool Format);

    private sealed record CursorState(YearScope Scope, List<int> Years, int Index, bool Completed,
        DateTime? LastStarted = null, bool MissingCompleted = false, Guid Generation = default, string? PhasePolicy = null);

    internal const string Kind = "search-year-runtime";
    internal static string CacheKey(string instanceName) => MaintenancePersistence.Key(instanceName, "", Kind);

    private static CursorState? Read(TorrentarrDbContext db, string instanceName)
        => Parse(MaintenancePersistence.ReadRaw(db, CacheKey(instanceName)));

    private static CursorState? Parse(string? raw)
    {
        if (raw == null) return null;
        var json = Newtonsoft.Json.Linq.JObject.Parse(raw);
        // Old per-process snapshots were deliberately reset on restart. Never guess which old owner was current.
        if (json["Process"] != null && json["Cursors"] != null && json["Scope"] == null) return null;
        return json.ToObject<CursorState>() is { Scope: not null, Years: not null } state && state.Generation != Guid.Empty
            && state.Index >= 0 && (state.Years.Count == 0 ? state.Index == 0 : state.Index < state.Years.Count)
            ? state : throw new InvalidDataException("Invalid durable search pass; refusing to discard progress.");
    }

    private static void Write(TorrentarrDbContext db, string instanceName, CursorState state)
        => MaintenancePersistence.Write(db, CacheKey(instanceName), state);

    private static YearScope Scope(ArrInstanceConfig config)
    {
        var search = config.Search;
        return new YearScope(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config.URI.TrimEnd('/')))), config.Type.ToUpperInvariant(),
            CategoryPathHelper.NormalizeCategory(config.Category).ToUpperInvariant(), ShouldFilter(config), search.SearchInReverse,
            search.Unmonitored, search.AlsoSearchSpecials, search.SearchMissing, search.DoUpgradeSearch,
            search.QualityUnmetSearch, search.CustomFormatUnmetSearch);
    }

    private CursorState Observe(TorrentarrDbContext db, string instanceName, ArrInstanceConfig config)
    {
        var scope = Scope(config);
        var state = Read(db, instanceName);
        var phasePolicy = SearchDecisionHistory.SettingsKey(config);
        if (state?.Scope == scope)
        {
            if (state.PhasePolicy == phasePolicy) return state;
            var changed = state with { PhasePolicy = phasePolicy, MissingCompleted = false, Generation = Guid.NewGuid() };
            Write(db, instanceName, changed);
            return changed;
        }
        // Filter changes may restart the cursor, but must not consume the completed-loop
        // marker while search is disabled. Only owner, year mode or year order changes reset it.
        var preserveCompletion = state != null && state.Scope.Endpoint == scope.Endpoint && state.Scope.Type == scope.Type
            && state.Scope.Category == scope.Category && state.Scope.Enabled == scope.Enabled
            && (!scope.Enabled || state.Scope.Reverse == scope.Reverse);
        var next = new CursorState(scope, [], 0, preserveCompletion && state!.Completed, state?.LastStarted,
            Generation: Guid.NewGuid(), PhasePolicy: phasePolicy);
        Write(db, instanceName, next);
        return next;
    }

    internal static Guid? RecoveryGeneration(TorrentarrDbContext db, string instance, ArrInstanceConfig config)
    {
        var state = Read(db, instance);
        return state != null && state.Scope == Scope(config) && state.PhasePolicy == SearchDecisionHistory.SettingsKey(config)
            ? state.Generation : null;
    }

    public bool ObserveScope(TorrentarrDbContext db, string instanceName, ArrInstanceConfig config) =>
        Observe(db, instanceName, config).Completed;

    public DateTime? LastStarted(TorrentarrDbContext db, string instanceName) => Read(db, instanceName)?.LastStarted;

    public void MarkStarted(TorrentarrDbContext db, string instanceName, DateTime started)
    {
        if (Read(db, instanceName) is not { } state) throw new InvalidDataException("Search pass is unavailable.");
        Write(db, instanceName, state with { LastStarted = started });
    }

    public bool MissingPhaseCompleted(TorrentarrDbContext db, string instanceName)
        => Read(db, instanceName)?.MissingCompleted == true;

    public void RecordMissingPhase(TorrentarrDbContext db, string instanceName, bool completed)
    {
        if (Read(db, instanceName) is not { } state) throw new InvalidDataException("Search pass is unavailable.");
        if (state.MissingCompleted != completed) Write(db, instanceName, state with { MissingCompleted = completed });
    }

    public int? CurrentYear(TorrentarrDbContext db, string instanceName, ArrInstanceConfig arrConfig, IReadOnlyList<int> years)
    {
        var state = Observe(db, instanceName, arrConfig);
        if (!ShouldFilter(arrConfig)) return null;
        if (years.Count == 0)
        {
            if (state.Years.Count > 0) Write(db, instanceName, state with { Years = [], Index = 0, MissingCompleted = false });
            return null;
        }
        var ordered = OrderYears(years, arrConfig.Search.SearchInReverse);
        if (state.Years.SequenceEqual(ordered) && state.Index >= 0 && state.Index < ordered.Count)
            return ordered[state.Index];
        var previous = state.Index >= 0 && state.Index < state.Years.Count ? state.Years[state.Index] : (int?)null;
        var index = previous is int y ? Math.Max(0, ordered.IndexOf(y)) : 0;
        Write(db, instanceName, state with
        {
            Years = ordered,
            Index = index,
            MissingCompleted = previous == ordered[index] && state.MissingCompleted
        });
        return ordered[index];
    }

    public bool CompletePass(TorrentarrDbContext db, string instanceName, bool filterByYear)
    {
        if (Read(db, instanceName) is not { } state) return false;
        var more = filterByYear && state.Years.Count > 0 && state.Index < state.Years.Count - 1;
        var next = state with
        {
            Index = filterByYear ? (more ? state.Index + 1 : 0) : state.Index,
            Completed = !more,
            MissingCompleted = false
        };
        if (next != state) Write(db, instanceName, next);
        return more;
    }

    internal static async Task<(string? Raw, int? Year)?> ReadPreviewAsync(TorrentarrDbContext db, string instance, ArrInstanceConfig config, CancellationToken ct)
    {
        var key = CacheKey(instance);
        var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        try
        {
            var state = Parse(raw);
            return (raw, state != null && state.Scope == Scope(config) && state.Years.Count > 0 ? state.Years[state.Index] : null);
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException) { return null; }
    }

    public int? Peek(TorrentarrDbContext db, string instanceName) =>
        Read(db, instanceName) is { } state && state.Index >= 0 && state.Index < state.Years.Count
            ? state.Years[state.Index] : null;

    public void ClearCompletion(TorrentarrDbContext db, string instanceName)
    {
        if (Read(db, instanceName) is { Completed: true } state)
            Write(db, instanceName, state with { Completed = false, MissingCompleted = false, Generation = Guid.NewGuid() });
    }

    public static bool ShouldFilter(ArrInstanceConfig arrConfig) =>
        arrConfig.Search.SearchByYear && ArrSectionHelper.SupportsSearchByYear(arrConfig.Type);

    internal async Task<int?> RefreshYearAsync(TorrentarrDbContext db, string instanceName, ArrInstanceConfig config, CancellationToken ct)
        => CurrentYear(db, instanceName, config, await CollectYearsAsync(db, instanceName, config, ct));

    internal static async Task<List<int>> CollectYearsAsync(TorrentarrDbContext db, string instanceName, ArrInstanceConfig config, CancellationToken ct)
    {
        var nowYear = DateTime.UtcNow.Year;
        var includeUnmonitored = config.Search.Unmonitored;
        var years = new HashSet<int>();
        switch (config.Type.ToLowerInvariant())
        {
            case "radarr":
                years.UnionWith(await db.Movies.AsNoTracking()
                    .Where(m => m.ArrInstance == instanceName && (includeUnmonitored || m.Monitored) && m.Year > 0 && m.Year <= nowYear)
                    .Select(m => m.Year).Distinct().ToListAsync(ct));
                break;
            case "sonarr":
                var episodes = db.Episodes.AsNoTracking().Where(e => e.ArrInstance == instanceName
                    && (includeUnmonitored || e.Monitored == true) && e.AirDateUtc != null);
                if (!config.Search.AlsoSearchSpecials) episodes = episodes.Where(e => e.SeasonNumber != 0);
                years.UnionWith((await episodes.Select(e => e.AirDateUtc!.Value.Year).Distinct().ToListAsync(ct)).Where(y => y > 0 && y <= nowYear));
                break;
            case "readarr":
                years.UnionWith((await db.Books.AsNoTracking().Where(b => b.ArrInstance == instanceName
                    && (includeUnmonitored || b.Monitored) && b.ReleaseDate != null)
                    .Select(b => b.ReleaseDate!.Value.Year).Distinct().ToListAsync(ct)).Where(y => y > 0 && y <= nowYear));
                break;
        }
        return OrderYears(years, config.Search.SearchInReverse);
    }

    public static List<int> OrderYears(IEnumerable<int> years, bool searchInReverse) =>
        searchInReverse
            ? years.Distinct().OrderByDescending(y => y).ToList()
            : years.Distinct().OrderBy(y => y).ToList();
}

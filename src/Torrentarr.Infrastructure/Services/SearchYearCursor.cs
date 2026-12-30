using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Per-Arr year progression stored in SQLite rather than retained catalog data.</summary>
public sealed class SearchYearCursor
{
    // A worker restart previously reset this progression. Keep that behavior while
    // storing every cross-cycle cursor and completion marker in the database.
    private static readonly string ProcessSession = Guid.NewGuid().ToString("N");
    private static readonly object SnapshotGate = new();
    private readonly string _session = Guid.NewGuid().ToString("N");

    private sealed record YearScope(string Endpoint, string Type, string Category, bool Enabled, bool Reverse,
        bool Unmonitored, bool Specials, bool Missing, bool Upgrade, bool Quality, bool Format);

    private sealed record CursorState(YearScope Scope, List<int> Years, int Index, bool Completed);
    private sealed record CursorSnapshot(string Process, Dictionary<string, CursorState> Cursors);

    internal static string CacheKey(string instanceName) => MaintenancePersistence.Key(instanceName, "", "search-year-runtime");

    private static CursorSnapshot ReadSnapshot(TorrentarrDbContext db, string instanceName)
    {
        var raw = MaintenancePersistence.ReadRaw(db, CacheKey(instanceName));
        if (raw != null)
        {
            try
            {
                var snapshot = JsonConvert.DeserializeObject<CursorSnapshot>(raw);
                // A process restart resets ordering; authoritative action evidence lives separately.
                if (snapshot?.Process == ProcessSession && snapshot.Cursors != null) return snapshot;
            }
            catch (JsonException) { }
        }
        return new(ProcessSession, []);
    }

    private CursorState? Read(TorrentarrDbContext db, string instanceName) =>
        ReadSnapshot(db, instanceName).Cursors.GetValueOrDefault(_session) is { Scope: not null, Years: not null } state ? state : null;

    private void Write(TorrentarrDbContext db, string instanceName, CursorState state)
    {
        // Independent same-process worker objects must not overwrite one another's cursor.
        lock (SnapshotGate)
        {
            var snapshot = ReadSnapshot(db, instanceName);
            snapshot.Cursors[_session] = state;
            MaintenancePersistence.Write(db, CacheKey(instanceName), snapshot);
        }
    }

    private CursorState Observe(TorrentarrDbContext db, string instanceName, ArrInstanceConfig config)
    {
        var search = config.Search;
        var scope = new YearScope(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config.URI.TrimEnd('/')))), config.Type.ToUpperInvariant(),
            CategoryPathHelper.NormalizeCategory(config.Category).ToUpperInvariant(), ShouldFilter(config), search.SearchInReverse,
            search.Unmonitored, search.AlsoSearchSpecials, search.SearchMissing, search.DoUpgradeSearch,
            search.QualityUnmetSearch, search.CustomFormatUnmetSearch);
        var state = Read(db, instanceName);
        if (state?.Scope == scope) return state;
        // Filter changes may restart the cursor, but must not consume the completed-loop
        // marker while search is disabled. Only owner, year mode or year order changes reset it.
        var preserveCompletion = state != null && state.Scope.Endpoint == scope.Endpoint && state.Scope.Type == scope.Type
            && state.Scope.Category == scope.Category && state.Scope.Enabled == scope.Enabled
            && (!scope.Enabled || state.Scope.Reverse == scope.Reverse);
        var next = new CursorState(scope, [], 0, preserveCompletion && state!.Completed);
        Write(db, instanceName, next);
        return next;
    }

    public bool ObserveScope(TorrentarrDbContext db, string instanceName, ArrInstanceConfig config) =>
        Observe(db, instanceName, config).Completed;

    public int? CurrentYear(TorrentarrDbContext db, string instanceName, ArrInstanceConfig arrConfig, IReadOnlyList<int> years)
    {
        var state = Observe(db, instanceName, arrConfig);
        if (!ShouldFilter(arrConfig) || years.Count == 0) return null;
        var ordered = OrderYears(years, arrConfig.Search.SearchInReverse);
        if (state.Years.SequenceEqual(ordered) && state.Index >= 0 && state.Index < ordered.Count)
            return ordered[state.Index];
        var previous = state.Index >= 0 && state.Index < state.Years.Count ? state.Years[state.Index] : (int?)null;
        var index = previous is int y ? Math.Max(0, ordered.IndexOf(y)) : 0;
        Write(db, instanceName, state with { Years = ordered, Index = index });
        return ordered[index];
    }

    public bool CompletePass(TorrentarrDbContext db, string instanceName, bool filterByYear)
    {
        if (Read(db, instanceName) is not { } state) return false;
        var more = filterByYear && state.Years.Count > 0 && state.Index < state.Years.Count - 1;
        var next = state with { Index = filterByYear ? (more ? state.Index + 1 : 0) : state.Index, Completed = !more };
        if (next != state) Write(db, instanceName, next);
        return more;
    }

    public int? Peek(TorrentarrDbContext db, string instanceName) =>
        Read(db, instanceName) is { } state && state.Index >= 0 && state.Index < state.Years.Count
            ? state.Years[state.Index] : null;

    public void ClearCompletion(TorrentarrDbContext db, string instanceName)
    {
        if (Read(db, instanceName) is { Completed: true } state)
            Write(db, instanceName, state with { Completed = false });
    }

    public static bool ShouldFilter(ArrInstanceConfig arrConfig) =>
        arrConfig.Search.SearchByYear && ArrSectionHelper.SupportsSearchByYear(arrConfig.Type);

    public static List<int> OrderYears(IEnumerable<int> years, bool searchInReverse) =>
        searchInReverse
            ? years.Distinct().OrderByDescending(y => y).ToList()
            : years.Distinct().OrderBy(y => y).ToList();
}

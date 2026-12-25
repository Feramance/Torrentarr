using System.Collections.Concurrent;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Per-Arr-instance year cursor for <c>SearchByYear</c> (qBitrr <c>search_current_year</c>).
/// Filters missing/upgrade search to one library year at a time, then advances when that year drains.
/// </summary>
public sealed class SearchYearCursor
{
    private readonly ConcurrentDictionary<string, CursorState> _states = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct YearScope(string Endpoint, string Type, string Category, bool Enabled, bool Reverse,
        bool Unmonitored, bool Specials, bool Missing, bool Upgrade, bool Quality, bool Format);

    private sealed class CursorState(YearScope scope)
    {
        public YearScope Scope { get; } = scope;
        public List<int> Years { get; set; } = [];
        public int Index { get; set; }
    }

    /// <summary>Reset only when the endpoint or effective year-search policy changes.</summary>
    public bool ObserveScope(string instanceName, ArrInstanceConfig config)
    {
        var search = config.Search;
        var scope = new YearScope(config.URI.TrimEnd('/'), config.Type.ToUpperInvariant(),
            CategoryPathHelper.NormalizeCategory(config.Category).ToUpperInvariant(), ShouldFilter(config), search.SearchInReverse,
            search.Unmonitored, search.AlsoSearchSpecials, search.SearchMissing, search.DoUpgradeSearch,
            search.QualityUnmetSearch, search.CustomFormatUnmetSearch);
        if (_states.TryGetValue(instanceName, out var state) && state.Scope == scope) return false;
        _states[instanceName] = new(scope);
        // Filter changes may restart the cursor, but must not consume the completed-loop
        // marker while search is disabled. Only owner, year mode or year order changes
        // require restarting the worker's completed-loop state.
        return state == null || state.Scope.Endpoint != scope.Endpoint || state.Scope.Type != scope.Type
            || state.Scope.Category != scope.Category || state.Scope.Enabled != scope.Enabled
            || scope.Enabled && state.Scope.Reverse != scope.Reverse;
    }

    /// <summary>
    /// Returns the year this instance should search now, or null when year filtering is off / no years exist.
    /// </summary>
    public int? CurrentYear(string instanceName, ArrInstanceConfig arrConfig, IReadOnlyList<int> years)
    {
        ObserveScope(instanceName, arrConfig);
        if (!ShouldFilter(arrConfig) || years.Count == 0)
            return null;

        var ordered = OrderYears(years, arrConfig.Search.SearchInReverse);
        if (!_states.TryGetValue(instanceName, out var state)) return ordered[0];

        if (!state.Years.SequenceEqual(ordered))
        {
            var previous = state.Index >= 0 && state.Index < state.Years.Count
                ? state.Years[state.Index]
                : (int?)null;
            state.Years = ordered;
            var idx = previous is int y ? ordered.IndexOf(y) : 0;
            state.Index = idx >= 0 ? idx : 0;
        }

        if (state.Index < 0 || state.Index >= state.Years.Count)
            state.Index = 0;

        return state.Years[state.Index];
    }

    /// <summary>
    /// Advance to the next year after the current year drained.
    /// Returns true when another year remains (overall search loop is not complete).
    /// </summary>
    public bool Advance(string instanceName)
    {
        if (!_states.TryGetValue(instanceName, out var state) || state.Years.Count == 0)
            return false;

        if (state.Index >= state.Years.Count - 1)
        {
            state.Index = 0;
            return false;
        }

        state.Index++;
        return true;
    }

    public int? Peek(string instanceName) =>
        _states.TryGetValue(instanceName, out var state) && state.Index >= 0 && state.Index < state.Years.Count
            ? state.Years[state.Index] : null;

    public void Reset(string instanceName) => _states.TryRemove(instanceName, out _);

    public static bool ShouldFilter(ArrInstanceConfig arrConfig) =>
        arrConfig.Search.SearchByYear && ArrSectionHelper.SupportsSearchByYear(arrConfig.Type);

    public static List<int> OrderYears(IEnumerable<int> years, bool searchInReverse) =>
        searchInReverse
            ? years.Distinct().OrderByDescending(y => y).ToList()
            : years.Distinct().OrderBy(y => y).ToList();
}

using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public sealed class SharedFileFilterService(
    TorrentarrConfig config, IOperationalIssueReporter issues, ILogger<SharedFileFilterService> logger) : BackgroundService
{
    public sealed record ListState(string Name, string Source, DateTimeOffset? LoadedAt, DateTimeOffset CheckedAt,
        string? Error, Regex[] Sensitive, Regex[] Insensitive);
    private IReadOnlyDictionary<string, ListState> _states = new Dictionary<string, ListState>();

    public IReadOnlyList<ListState> Status
    {
        get
        {
            var states = Volatile.Read(ref _states);
            return Sources().Select(source => states.TryGetValue(source.Name, out var state)
                && state.Source == (source.Path ?? "") ? state : null).OfType<ListState>().ToArray();
        }
    }

    public sealed record View(bool Available, bool CaseSensitive, IReadOnlyList<ListState> Lists)
    {
        public string? Match(string path)
        {
            if (!Available) throw new InvalidOperationException("Shared file filter list is unavailable.");
            if (path.Length > SharedFileFilterSource.MaxPathLength)
                throw new FormatException("File path exceeds shared filter limit.");
            path = path.Replace('\\', '/');
            foreach (var state in Lists)
            {
                var patterns = CaseSensitive ? state.Sensitive : state.Insensitive;
                if (patterns.Any(pattern => pattern.IsMatch(path)))
                    return $"Shared list '{state.Name}' matched.";
            }
            return null;
        }
    }

    public View Capture(TorrentConfig torrent)
    {
        using var operation = config.BeginOperation();
        var states = Volatile.Read(ref _states);
        if (torrent.SharedFileFilters.Count > 32) return new(false, torrent.CaseSensitiveMatches, []);
        var lists = new List<ListState>();
        foreach (var name in torrent.SharedFileFilters)
        {
            if (!TryGet(name, states, out var state))
                return new(false, torrent.CaseSensitiveMatches, []);
            lists.Add(state);
        }
        return new(true, torrent.CaseSensitiveMatches, lists);
    }

    public bool Available(TorrentConfig torrent) => Capture(torrent).Available;
    public string? Match(string path, TorrentConfig torrent) => Capture(torrent).Match(path);

    private bool TryGet(string name, IReadOnlyDictionary<string, ListState> states, out ListState state)
    {
        state = null!;
        var definitions = config.Settings.SharedFileFilters.Where(item => item.Name == name).ToArray();
        return definitions.Length == 1 && states.TryGetValue(name, out state!) && state.LoadedAt != null
            && state.Source == definitions[0].Source;
    }

    private sealed record Source(string Name, string? Path);
    private Source[] Sources()
    {
        using var operation = config.BeginOperation();
        var definitions = config.Settings.SharedFileFilters;
        var names = definitions.Select(item => item.Name)
            .Concat(config.ArrInstances.Values.SelectMany(arr => arr.Torrent.SharedFileFilters)).Distinct().Take(32);
        return names.Select(name =>
        {
            var candidates = definitions.Where(item => item.Name == name).ToArray();
            return new Source(name, candidates.Length == 1 ? candidates[0].Source : null);
        }).ToArray();
    }

    internal async Task RefreshAsync(CancellationToken ct, string? directory = null) =>
        await RefreshAsync(Sources(), SharedFileFilterSource.ReadAsync, directory ?? ConfigurationLoader.GetDataDirectoryPath(), ct);

    private async Task<bool> RefreshAsync(Source[] sources, Func<string, string, CancellationToken, Task<string>> read,
        string directory, CancellationToken ct)
    {
        var previous = Volatile.Read(ref _states);
        var next = new Dictionary<string, ListState>(StringComparer.Ordinal);
        foreach (var requested in sources)
        {
            if (!sources.SequenceEqual(Sources())) return false;
            var (name, source) = (requested.Name, requested.Path ?? "");
            previous.TryGetValue(name, out var last);
            if (last?.Source != source) last = null;
            string? error = null;
            Regex[] sensitive = [], insensitive = [];
            DateTimeOffset? loaded = last?.LoadedAt;
            try
            {
                if (requested.Path == null || string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
                    throw new FormatException("List name must be unique, nonempty, and at most 80 printable characters.");
                var content = await read(source, directory, ct);
                sensitive = SharedFileFilterSource.Compile(content, true);
                insensitive = SharedFileFilterSource.Compile(content, false);
                loaded = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Source paths and network exception text can contain credentials or local details.
                error = ex is FormatException ? ex.Message : "List could not be read. Check its source, reachability, and encoding.";
                sensitive = last?.Sensitive ?? [];
                insensitive = last?.Insensitive ?? [];
                logger.LogWarning("Shared file filter refresh failed for {ListName}: {Reason}", DiagnosticText.Safe(name), error);
            }
            next[name] = new(name, source, loaded, DateTimeOffset.UtcNow, error, sensitive, insensitive);
        }

        foreach (var removed in previous.Keys.Except(next.Keys))
        {
            if (!sources.SequenceEqual(Sources())) return false;
            await issues.ResolveAsync(new("shared-file-filter", "system", "Shared file filter unavailable", "", "", SubjectId: removed), ct);
        }
        ct.ThrowIfCancellationRequested();
        if (!sources.SequenceEqual(Sources())) return false;
        Volatile.Write(ref _states, next);
        foreach (var state in next.Values)
        {
            if (!sources.SequenceEqual(Sources())) return false;
            var issue = new OperationalIssueReport("shared-file-filter", "system", "Shared file filter unavailable",
                state.LoadedAt == null ? "Torrent processing and import wait for a usable shared list."
                    : "Filtering uses the last valid version while refresh is failing.",
                "Review the list source and format in general settings.", SubjectId: state.Name, Target: "config");
            if (state.Error != null) await issues.ReportAsync(issue.WithEvidence(state.Error), ct);
            else await issues.ResolveAsync(issue, ct);
        }
        return true;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        RunAsync(ConfigurationLoader.GetDataDirectoryPath(), SharedFileFilterSource.ReadAsync, stoppingToken);

    internal async Task RunAsync(string directory, Func<string, string, CancellationToken, Task<string>> read,
        CancellationToken stoppingToken)
    {
        Source[]? lastAttempt = null;
        var nextRefresh = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            // Capture the signal first so a publication during inspection cannot be missed.
            var changed = config.GetConfigurationChangedToken();
            var sources = Sources();
            var delay = nextRefresh - DateTimeOffset.UtcNow;
            if (lastAttempt == null || !lastAttempt.SequenceEqual(sources) || delay <= TimeSpan.Zero)
            {
                lastAttempt = sources;
                try
                {
                    if (!await RefreshAsync(sources, read, directory, stoppingToken))
                    {
                        lastAttempt = null;
                        continue;
                    }
                    nextRefresh = DateTimeOffset.UtcNow.AddMinutes(5);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Shared file filter refresh could not complete");
                    nextRefresh = DateTimeOffset.UtcNow.AddSeconds(30);
                }
                continue;
            }

            using var wake = CancellationTokenSource.CreateLinkedTokenSource(changed, stoppingToken);
            try { await Task.Delay(delay, wake.Token); }
            catch (OperationCanceledException) when (wake.IsCancellationRequested) { }
        }
    }
}

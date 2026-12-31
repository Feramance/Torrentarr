using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public sealed class SharedFileFilterService(
    TorrentarrConfig config, IOperationalIssueReporter issues, ILogger<SharedFileFilterService> logger,
    IServiceScopeFactory scopes) : BackgroundService
{
    private const string Prefix = "shared-file-filter:v1:";
    private sealed record StoredState(string Name, string SourceBinding, string Generation, DateTimeOffset? LoadedAt,
        DateTimeOffset CheckedAt, string? Error, string? Content, string? ContentHash);
    private sealed record Metadata(string Name, string SourceBinding, string Generation, string ContentHash);
    public sealed record ListState(string Name, string Source, DateTimeOffset? LoadedAt, DateTimeOffset CheckedAt,
        string? Error, Regex[] Sensitive, Regex[] Insensitive, string Generation, string? ContentHash);
    private sealed record Source(string Name, string? Path);

    private static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Key(string name) => Prefix + Fingerprint(name);

    private static bool Valid(StoredState state, string key) => state.Name != null
        && key == Key(state.Name) && state.SourceBinding is { Length: 64 } && Guid.TryParseExact(state.Generation, "N", out _)
        && (state.LoadedAt == null ? state.Content == null && state.ContentHash == null
            : state.Content != null && Encoding.UTF8.GetByteCount(state.Content) <= SharedFileFilterSource.MaxBytes
                && state.ContentHash == Fingerprint(state.Content));

    private Dictionary<string, StoredState> ReadState(IReadOnlyCollection<string>? names = null)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        if (db.Database.IsRelational()) db.Database.SetCommandTimeout(1);
        var query = db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(Prefix));
        if (names != null)
        {
            var keys = names.Select(Key).Distinct().ToArray();
            query = query.Where(row => keys.Contains(row.Key));
        }
        var result = new Dictionary<string, StoredState>(StringComparer.Ordinal);
        foreach (var row in query.Select(row => new { row.Key, row.Data }).AsEnumerable())
        {
            try
            {
                if (JsonConvert.DeserializeObject<StoredState>(row.Data) is { } state && Valid(state, row.Key))
                    result[state.Name] = state;
            }
            catch (JsonException) { } // Malformed persisted evidence is never a usable list.
        }
        return result;
    }

    private Dictionary<string, StoredState>? ReadAvailableState(IReadOnlyCollection<string> names)
    {
        if (names.Count == 0) return [];
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("shared file filter state read");
            return ReadState(names);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            logger.LogDebug("Shared file filter state could not be read; deferring dependent processing.");
            return null;
        }
    }

    private static ListState AsList(StoredState state, string source, Regex[]? patterns = null, bool caseSensitive = false)
        => new(state.Name, source, state.LoadedAt, state.CheckedAt, state.Error == null ? null : DiagnosticText.Safe(state.Error),
            caseSensitive ? patterns ?? [] : [], caseSensitive ? [] : patterns ?? [], state.Generation, state.ContentHash);

    public IReadOnlyList<ListState> Status
    {
        get
        {
            var sources = Sources();
            var states = ReadAvailableState(sources.Select(source => source.Name).ToArray());
            return sources.Select(source => states != null && states.TryGetValue(source.Name, out var state)
                && state.SourceBinding == Fingerprint(source.Path ?? "") ? AsList(state, source.Path ?? "") : null)
                .OfType<ListState>().ToArray();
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
                if (patterns.Any(pattern => pattern.IsMatch(path))) return $"Shared list '{state.Name}' matched.";
            }
            return null;
        }
    }

    private List<(StoredState State, string Source)>? Select(TorrentConfig torrent)
    {
        if (torrent.SharedFileFilters.Count > 32) return null;
        var states = ReadAvailableState(torrent.SharedFileFilters);
        if (states == null) return null;
        var lists = new List<(StoredState, string)>();
        foreach (var name in torrent.SharedFileFilters)
        {
            var definitions = config.Settings.SharedFileFilters.Where(item => item.Name == name).ToArray();
            if (definitions.Length != 1 || definitions[0].Source is not { } source || !states.TryGetValue(name, out var state) || state.LoadedAt == null
                || state.SourceBinding != Fingerprint(source)) return null;
            lists.Add((state, source));
        }
        return lists;
    }

    private Dictionary<string, Metadata>? ReadMetadata(IReadOnlyCollection<string> names)
    {
        if (names.Count == 0) return [];
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            if (!db.Database.IsSqlite()) return ReadState(names).Values.Where(state => state.LoadedAt != null && state.ContentHash != null)
                .ToDictionary(state => state.Name, state => new Metadata(state.Name, state.SourceBinding, state.Generation, state.ContentHash!), StringComparer.Ordinal);
            using var connection = new SqliteConnection(db.Database.GetConnectionString()); connection.Open();
            using var command = connection.CreateCommand(); command.CommandTimeout = 1;
            command.CommandText = """
                SELECT Key, json_extract(Value,'$.Name'), json_extract(Value,'$.SourceBinding'), json_extract(Value,'$.Generation'),
                    json_extract(Value,'$.ContentHash'), json_extract(Value,'$.LoadedAt'), json_type(Value,'$.Content'),
                    length(CAST(json_extract(Value,'$.Content') AS BLOB))
                FROM (SELECT Key, CASE WHEN json_valid(Data) THEN Data ELSE '{}' END AS Value
                    FROM torrentarr_maintenance_state WHERE Key IN (SELECT value FROM json_each($keys)))
                WHERE json_type(Value,'$.Name')='text' AND json_type(Value,'$.SourceBinding')='text'
                    AND json_type(Value,'$.Generation')='text' AND json_type(Value,'$.ContentHash')='text'
                    AND json_type(Value,'$.LoadedAt')='text'
                """;
            command.Parameters.AddWithValue("$keys", JsonConvert.SerializeObject(names.Select(Key).Distinct().ToArray()));
            var result = new Dictionary<string, Metadata>(StringComparer.Ordinal);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                if (Enumerable.Range(1, 7).Any(rows.IsDBNull)) continue;
                string key = rows.GetString(0), name = rows.GetString(1), binding = rows.GetString(2),
                    generation = rows.GetString(3), digest = rows.GetString(4);
                if (key != Key(name) || binding.Length != 64 || !Guid.TryParseExact(generation, "N", out _)
                    || digest.Length != 64 || !digest.All(Uri.IsHexDigit) || rows.GetString(6) != "text"
                    || rows.GetInt64(7) > SharedFileFilterSource.MaxBytes || !DateTimeOffset.TryParse(rows.GetString(5), out _)) continue;
                result[name] = new(name, binding, generation, digest);
            }
            return result;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            logger.LogDebug("Shared file filter metadata could not be read; deferring dependent processing.");
            return null;
        }
    }

    private List<(Metadata State, string Source)>? SelectMetadata(TorrentConfig torrent)
    {
        if (torrent.SharedFileFilters.Count > 32) return null;
        var states = ReadMetadata(torrent.SharedFileFilters);
        if (states == null) return null;
        var lists = new List<(Metadata, string)>();
        foreach (var name in torrent.SharedFileFilters)
        {
            var definitions = config.Settings.SharedFileFilters.Where(item => item.Name == name).ToArray();
            if (definitions.Length != 1 || definitions[0].Source is not { } source || !states.TryGetValue(name, out var state)
                || state.SourceBinding != Fingerprint(source)) return null;
            lists.Add((state, source));
        }
        return lists;
    }

    private static bool SameGeneration(View prior, TorrentConfig torrent, List<(Metadata State, string Source)> current)
        => prior.Available && prior.CaseSensitive == torrent.CaseSensitiveMatches && prior.Lists.Count == current.Count
            && prior.Lists.Select(item => (item.Name, item.Source, item.Generation, item.ContentHash))
                .SequenceEqual(current.Select(item => (item.State.Name, item.Source, item.State.Generation, (string?)item.State.ContentHash)));

    public View Capture(TorrentConfig torrent, View? reusable = null)
    {
        using var operation = config.BeginOperation();
        if (reusable != null && SelectMetadata(torrent) is { } metadata && SameGeneration(reusable, torrent, metadata)) return reusable;
        var current = Select(torrent);
        if (current == null) return new(false, torrent.CaseSensitiveMatches, []);
        try
        {
            return new(true, torrent.CaseSensitiveMatches, current.Select(item => AsList(item.State, item.Source,
                SharedFileFilterSource.Compile(item.State.Content!, torrent.CaseSensitiveMatches), torrent.CaseSensitiveMatches)).ToArray());
        }
        catch (FormatException) { return new(false, torrent.CaseSensitiveMatches, []); }
    }

    public bool IsCurrent(TorrentConfig torrent, View prior)
    {
        using var operation = config.BeginOperation();
        return SelectMetadata(torrent) is { } current && SameGeneration(prior, torrent, current);
    }

    public bool Available(TorrentConfig torrent) => Capture(torrent).Available;
    public string? Match(string path, TorrentConfig torrent) => Capture(torrent).Match(path);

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
        // The sole host refresh authority reloads last-good versions from SQLite, including after a restart.
        var previous = ReadState();
        var next = new Dictionary<string, StoredState>(StringComparer.Ordinal);
        foreach (var requested in sources)
        {
            if (!sources.SequenceEqual(Sources())) return false;
            var (name, source) = (requested.Name, requested.Path ?? "");
            var binding = Fingerprint(source);
            previous.TryGetValue(name, out var last);
            if (last?.SourceBinding != binding) last = null;
            string? error = null;
            string? content = last?.Content;
            DateTimeOffset? loaded = last?.LoadedAt;
            try
            {
                if (requested.Path == null || string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
                    throw new FormatException("List name must be unique, nonempty, and at most 80 printable characters.");
                var candidate = await read(source, directory, ct);
                SharedFileFilterSource.Compile(candidate, true);
                SharedFileFilterSource.Compile(candidate, false);
                content = candidate; loaded = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Source paths and network exception text can contain credentials or local details.
                error = ex is FormatException ? ex.Message : "List could not be read. Check its source, reachability, and encoding.";
                logger.LogWarning("Shared file filter refresh failed for {ListName}: {Reason}", DiagnosticText.Safe(name), error);
            }
            next[name] = new(name, binding, Guid.NewGuid().ToString("N"), loaded, DateTimeOffset.UtcNow, error,
                content, content == null ? null : Fingerprint(content));
        }
        ct.ThrowIfCancellationRequested();
        if (!sources.SequenceEqual(Sources())) return false;
        // Publish the whole generation in one database commit, never a partial collection.
        using (var publication = config.BeginOperation())
        using (var admission = ConfigMutationGuard.EnterActionAdmission(ct))
        {
            if (!config.IsOperationCurrent() || !sources.SequenceEqual(Sources())) return false;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            var rows = await db.MaintenanceState.Where(row => row.Key.StartsWith(Prefix)).ToDictionaryAsync(row => row.Key, ct);
            foreach (var state in next.Values)
            {
                var key = Key(state.Name); var data = JsonConvert.SerializeObject(state);
                if (rows.Remove(key, out var row)) row.Data = data;
                else db.MaintenanceState.Add(new() { Key = key, Data = data });
            }
            db.MaintenanceState.RemoveRange(rows.Values);
            await db.SaveChangesWithRetryAsync(logger, cancellationToken: ct);
        }
        string[] activeSubjects;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            activeSubjects = await db.OperationalIssues.AsNoTracking().Where(issue => issue.Code == "shared-file-filter" && issue.ResolvedAt == null)
                .Select(issue => issue.SubjectId).Distinct().ToArrayAsync(ct);
        }
        foreach (var removed in previous.Keys.Concat(activeSubjects).Distinct(StringComparer.Ordinal).Except(next.Keys))
        {
            if (!sources.SequenceEqual(Sources())) return false;
            await issues.ResolveAsync(new("shared-file-filter", "system", "Shared file filter unavailable", "", "", SubjectId: removed), ct);
        }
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

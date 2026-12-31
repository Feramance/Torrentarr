using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// A proof belongs to one exact active failure and one effective search policy.
// It cannot turn a historical submission of unknown outcome into an accepted command.
public static class SearchRecoveryEvidence
{
    internal const string Kind = "search-recovery";
    private const int ValidPhaseBits = (int)(SearchPhase.Preparation | SearchPhase.RetryQueue | SearchPhase.Catalog
        | SearchPhase.Metadata | SearchPhase.Requests | SearchPhase.Reset | SearchPhase.Missing | SearchPhase.Upgrade | SearchPhase.Finalization);
    private const int DispatchPhaseBits = (int)(SearchPhase.Missing | SearchPhase.Upgrade);
    public sealed record State(long IssueId, long ObservedTicks, long Occurrences, string EvidenceDigest, string Scope,
        int Verified, long VerificationStartedTicks, bool CurrentHealthOnly);

    internal static string CacheKey(string instance) => MaintenancePersistence.Key(instance, "", Kind);

    private static string Digest(string? value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static string FailureIdentity(OperationalIssue issue) => Digest(JsonSerializer.Serialize(new { issue.Id, issue.LastObserved, issue.Occurrences, issue.EvidenceJson }));

    public static string Scope(ArrInstanceConfig config) => Digest(JsonSerializer.Serialize(new
    {
        Endpoint = SearchDispatchFailureBinding.Bind(config, Guid.Empty),
        config.Search,
        config.ReSearch,
        config.Managed,
        config.ProcessingOnly,
        config.SearchOnly
    }));

    public static State For(OperationalIssue issue, ArrInstanceConfig config, int verified, DateTime started, bool healthOnly)
        => new(issue.Id, issue.LastObserved.Ticks, issue.Occurrences, Digest(issue.EvidenceJson), Scope(config), verified, started.Ticks, healthOnly);

    public static bool Matches(State state, OperationalIssue issue, ArrInstanceConfig config)
        => state.IssueId == issue.Id && state.ObservedTicks == issue.LastObserved.Ticks && state.Occurrences == issue.Occurrences
            && state.EvidenceDigest == Digest(issue.EvidenceJson) && state.Scope == Scope(config)
            && state.VerificationStartedTicks > issue.LastObserved.Ticks
            && state.VerificationStartedTicks <= DateTime.UtcNow.Ticks && state.Verified > 0 && (state.Verified & ~ValidPhaseBits) == 0
            && (!state.CurrentHealthOnly || (state.Verified & DispatchPhaseBits) != 0);

    internal static async Task DescribeProgressAsync(TorrentarrDbContext db, TorrentarrConfig config,
        IReadOnlyList<OperationalIssue> issues, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        var active = issues.Where(issue => issue.ResolvedAt == null && issue.Code == "worker.search"
            && issue.ClientInstance == "" && issue.SubjectType == "loop" && issue.SubjectId == "search").ToArray();
        if (active.Length == 0) return;
        var keys = active.Select(issue => CacheKey(issue.ArrInstance)).Distinct().ToArray();
        var previous = db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("search recovery display evidence");
            db.Database.SetCommandTimeout(1);
            var rows = await db.MaintenanceState.AsNoTracking().Where(row => keys.Contains(row.Key))
                .ToDictionaryAsync(row => row.Key, row => row.Data, ct);
            foreach (var issue in active)
            {
                if (!config.IsOperationCurrent()) return;
                var arr = config.ArrInstances.FirstOrDefault(pair => pair.Key.Equals(issue.ArrInstance, StringComparison.OrdinalIgnoreCase)).Value;
                if (arr == null || !issue.TryReadVerificationEvidence(out var evidence)
                    || evidence?.Operations is not { Length: > 0 } operations
                    || !rows.TryGetValue(CacheKey(issue.ArrInstance), out var raw)) continue;
                State? state;
                try { state = JsonSerializer.Deserialize<State>(raw); }
                catch (JsonException) { continue; }
                if (state == null || !Matches(state, issue, arr)) continue;
                var verified = Enum.GetValues<SearchPhase>().Where(phase => phase != SearchPhase.None
                    && (state.Verified & (int)phase) != 0).Select(phase => phase.ToString()).ToArray();
                if (verified.Length == 0 || !verified.All(phase => operations.Contains(phase, StringComparer.Ordinal))
                    || operations.Any(operation => !Enum.TryParse<SearchPhase>(operation, out var value)
                        || value == SearchPhase.None || !Enum.IsDefined(value) || value.ToString() != operation)) continue;
                issue.RepairProgress = (issue.RepairProgress ?? new("waiting",
                    LastAttemptAt: new DateTimeOffset(state.VerificationStartedTicks, TimeSpan.Zero))) with
                {
                    VerifiedOperations = verified,
                    PendingOperations = operations.Except(verified, StringComparer.Ordinal).ToArray(),
                    CurrentHealthOnly = state.CurrentHealthOnly
                };
            }
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or UnauthorizedAccessException)
        { /* Optional display evidence does not make the issue list unavailable. */ }
        finally { db.Database.SetCommandTimeout(previous); }
    }

    public static async Task<State?> ReadAsync(TorrentarrDbContext db, string instance, OperationalIssue issue,
        ArrInstanceConfig config, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return null;
        var key = CacheKey(instance);
        var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        if (raw == null) return null;
        try { return JsonSerializer.Deserialize<State>(raw) is { } state && Matches(state, issue, config) ? state : null; }
        catch (JsonException) { return null; }
    }

    public static async Task WriteAsync(TorrentarrDbContext db, string instance, OperationalIssue issue, State state, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || state.VerificationStartedTicks <= issue.LastObserved.Ticks || !await db.OperationalIssues.AsNoTracking().AnyAsync(row => row.Id == issue.Id
            && row.ResolvedAt == null && row.LastObserved == issue.LastObserved && row.Occurrences == issue.Occurrences && row.EvidenceJson == issue.EvidenceJson, ct)) return;
        var key = CacheKey(instance);
        var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        if (raw != null)
        {
            try
            {
                if (JsonSerializer.Deserialize<State>(raw) is { } prior)
                {
                    if (prior.ObservedTicks > state.ObservedTicks || prior.IssueId == state.IssueId && prior.Occurrences > state.Occurrences) return;
                    if (prior.IssueId == state.IssueId && prior.ObservedTicks == state.ObservedTicks && prior.Occurrences == state.Occurrences
                        && prior.EvidenceDigest == state.EvidenceDigest && prior.Scope == state.Scope
                        && prior.Verified > 0 && (prior.Verified & ~ValidPhaseBits) == 0
                        && (!prior.CurrentHealthOnly || (prior.Verified & DispatchPhaseBits) != 0)
                        && prior.VerificationStartedTicks > issue.LastObserved.Ticks && prior.VerificationStartedTicks <= DateTime.UtcNow.Ticks)
                        state = state with
                        {
                            Verified = state.Verified | prior.Verified,
                            VerificationStartedTicks = Math.Min(state.VerificationStartedTicks, prior.VerificationStartedTicks),
                            CurrentHealthOnly = state.CurrentHealthOnly || prior.CurrentHealthOnly
                        };
                }
            }
            catch (JsonException) { /* Fresh verified evidence replaces an unreadable optional proof. */ }
        }
        var next = JsonSerializer.Serialize(state);
        if (raw == next) return;
        // A second observation may have arrived after the query. A CAS prevents us
        // replacing its progress; read-side matching also fences newer failures.
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        if (raw == null)
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {next}) ON CONFLICT(Key) DO NOTHING", ct);
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={key} AND Data={raw}", ct);
    }
}

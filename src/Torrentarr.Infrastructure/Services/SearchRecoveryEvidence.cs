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
            && state.VerificationStartedTicks <= DateTime.UtcNow.Ticks && state.Verified > 0 && (state.Verified & ~511) == 0;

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
                        && prior.Verified > 0 && (prior.Verified & ~511) == 0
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

using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

// Sonarr v4 does not expose a caller receipt. Absence or a matching scope in command history
// cannot prove our POST was accepted or rejected. Keep the claim until local progress or operator release.
public static class SonarrSearchHolds
{
    private const string Prefix = "sonarr-search-holds:";
    private const string ReleasePrefix = "sonarr-search-release:v1:";
    private const int Limit = 64;
    private const int EpisodeLimit = 10000;
    internal sealed record EpisodeScope(int Id, int? Series, int? Season);
    internal sealed record Scope(string Command, int? Series, int? Season, int[] KnownIds, EpisodeScope[] Episodes,
        bool EndpointWide = false)
    {
        internal static Scope FromPlan(SonarrSearchPlan plan)
        {
            var broad = plan.Command is "SeriesSearch" or "SeasonSearch";
            var compact = broad && plan.Covered.Count > EpisodeLimit;
            if (plan.Covered.Any(c => c.ArrId <= 0))
                throw new InvalidDataException("Sonarr search scope is incomplete; no command sent.");
            return new(plan.Command, broad ? plan.Trigger.SeriesId : null,
                plan.Command == "SeasonSearch" ? plan.Trigger.SeasonNumber : null,
                compact ? [] : plan.Covered.Select(c => c.ArrId).ToArray(),
                plan.Command == "EpisodeSearch" ? plan.Covered.Select(c => new EpisodeScope(c.ArrId,
                    c.SeriesId is > 0 ? c.SeriesId : null, c.SeasonNumber is >= 0 ? c.SeasonNumber : null)).ToArray() : [],
                compact);
        }

        internal bool Overlaps(Scope other)
        {
            // Without all episode IDs, stale series/season metadata cannot prove disjointness.
            if (EndpointWide || other.EndpointWide || KnownIds.Intersect(other.KnownIds).Any()) return true;
            if (Series.HasValue && other.Series.HasValue)
                return Series == other.Series && (Season == null || other.Season == null || Season == other.Season);
            return ContainsEpisodeOf(other) || other.ContainsEpisodeOf(this);
        }

        private bool ContainsEpisodeOf(Scope other) => Series.HasValue && other.Episodes.Any(e =>
            (e.Series == null || e.Series == Series) && (Season == null || e.Season == null || e.Season == Season));
    }

    internal sealed record Claim(Guid Id, string Instance, DateTimeOffset Created, Scope Scope);
    internal sealed record Admission(string Key, Claim? Claim, string Reason, bool Saturated = false);
    public sealed record Summary(Guid Id, string Instance, DateTimeOffset Created, string Command,
        int? Series, int? Season, int[] Episodes, bool EndpointWide = false);

    internal static async Task<Admission> ClaimAsync(TorrentarrDbContext db, string instance,
        ArrInstanceConfig config, SonarrSearchPlan plan, CancellationToken ct)
    {
        var normalized = new ArrInstanceConfig { URI = new Uri(config.URI).AbsoluteUri };
        var key = Prefix + ArrActivityTracking.ServerKey(normalized);
        var scope = Scope.FromPlan(plan);
        Validate(scope);
        var wanted = new Claim(Guid.NewGuid(), instance, DateTimeOffset.UtcNow, scope);
        var proofPrefix = ReleaseScope(key);
        var hasProof = await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key.StartsWith(proofPrefix), ct);
        var priorRaw = hasProof ? await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct) : null;
        var proofKeys = (priorRaw == null ? [] : Read(priorRaw)).Select(claim => proofPrefix + claim.Id.ToString("N")).ToArray();
        var proofRows = proofKeys.Length == 0 ? [] : await db.MaintenanceState.AsNoTracking().Where(row => proofKeys.Contains(row.Key))
            .Select(row => new { row.Key, row.Data }).ToListAsync(ct);
        var consumed = new List<(string Key, string Data)>();
        var admission = await EditAsync(db, key, claims =>
        {
            consumed.Clear();
            var cleaned = false;
            foreach (var proof in proofRows)
            {
                if (!Guid.TryParseExact(proof.Key.AsSpan(proofPrefix.Length), "N", out var id) || id == Guid.Empty || !ValidDigest(proof.Data)) continue;
                var matching = claims.Where(claim => claim.Id == id).Take(2).ToArray();
                if (matching.Length == 0) { consumed.Add((proof.Key, proof.Data)); continue; }
                if (matching is not [var prior] || ClaimDigest(prior) != proof.Data) continue;
                claims.Remove(prior); cleaned = true; consumed.Add((proof.Key, proof.Data));
            }
            if (claims.FirstOrDefault(c => c.Scope.Overlaps(scope)) is { } held)
                return (new Admission(key, null, $"Overlaps unresolved Sonarr search {held.Id:D}."), cleaned);
            if (claims.Count >= Limit) return (new Admission(key, null, "Sonarr endpoint has too many unresolved searches; review the offline search holds.", Saturated: true), cleaned);
            claims.Add(wanted);
            return (new Admission(key, wanted, ""), true);
        }, ct);
        // The claim removal is already committed. A stale proof is harmless because its
        // exact random identity cannot match another claim; clean it opportunistically.
        try { if (hasProof) await CleanupReleaseProofsAsync(db, key, proofPrefix, consumed); }
        catch (Exception) { /* A committed admission cannot be stranded by optional cleanup. */ }
        return admission;
    }

    private static async Task CleanupReleaseProofsAsync(TorrentarrDbContext db, string key, string prefix,
        List<(string Key, string Data)> consumed)
    {
        var timeout = db.Database.GetCommandTimeout();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var defaultTimeout = connection.DefaultTimeout;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            db.Database.SetCommandTimeout(1); connection.DefaultTimeout = 1;
            if (!await db.MaintenanceState.AsNoTracking().AnyAsync(row => row.Key.StartsWith(prefix), budget.Token)) return;
            var prior = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(budget.Token);
            var active = (prior == null ? [] : Read(prior)).Select(claim => prefix + claim.Id.ToString("N")).ToArray();
            var stale = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix) && !active.Contains(row.Key))
                .OrderBy(row => row.Key).Take(Limit).Select(row => new { row.Key, row.Data }).ToListAsync(budget.Token);
            consumed.AddRange(stale.Where(row => Guid.TryParseExact(row.Key.AsSpan(prefix.Length), "N", out var id) && id != Guid.Empty && ValidDigest(row.Data))
                .Select(row => (row.Key, row.Data)));
            if (consumed.Count == 0) return;
            var values = JsonSerializer.Serialize(consumed.Select(row => new { row.Key, row.Data }).Distinct());
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM torrentarr_maintenance_state AS state WHERE EXISTS (SELECT 1 FROM json_each({values}) proof
                    WHERE json_extract(proof.value,'$.Key')=state.Key AND json_extract(proof.value,'$.Data')=state.Data)
                """, budget.Token);
        }
        catch (Exception) { /* Stale proof cannot authorize a different claim. Retry cleanup next admission. */ }
        finally { db.Database.SetCommandTimeout(timeout); connection.DefaultTimeout = defaultTimeout; }
    }

    internal static async Task<bool> ReleaseAsync(TorrentarrDbContext db, Admission admission)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        return await ReleaseCoreAsync(db, admission.Key, admission.Claim!.Id, deadline.Token);
    }

    private static string ReleaseScope(string key) => ReleasePrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ":";
    private static string ClaimDigest(Claim claim) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(claim)));
    private static bool ValidDigest(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    internal static async Task TryReleaseAsync(TorrentarrDbContext db, Admission admission, ILogger logger)
    {
        try { await ReleaseAsync(db, admission); }
        catch (Exception ex)
        {
            // Caller only invokes this after definitive refusal/no dispatch or committed
            // acceptance progress. Store that exact evidence independently when the hold row
            // itself cannot be updated, so a new worker can recover it safely.
            try
            {
                if (admission.Claim is not { } claim || !admission.Key.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidDataException("Invalid release proof.");
                var key = ReleaseScope(admission.Key) + claim.Id.ToString("N"); var digest = ClaimDigest(claim);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                await SqliteWriteRetry.RunAsync(db, "Sonarr definitive search release proof", async token =>
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {digest}) ON CONFLICT(Key) DO NOTHING", token);
                    return true;
                }, deadline.Token);
                var saved = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(deadline.Token);
                if (saved != digest) throw new InvalidDataException("Contradictory release proof.");
                logger.LogWarning(ex, "Sonarr search hold {HoldId} cleanup will be retried from durable evidence before the next admission", claim.Id);
            }
            catch (Exception proofError)
            {
                // A genuinely unavailable database cannot acknowledge an outcome. Preserve
                // the unresolved hold rather than guessing or replaying a possibly sent command.
                logger.LogWarning(proofError, "Sonarr search hold {HoldId} release could not be persisted; no automatic replay is allowed", admission.Claim?.Id);
            }
        }
    }

    // Replacement queue progress is committed by the caller, outside SearchExecutor. If it
    // fails or the Worker dies first, do not release an accepted command's hold.
    internal sealed class RetryCompletion : IDisposable
    {
        private static readonly AsyncLocal<RetryCompletion?> Current = new();
        private readonly RetryCompletion? _previous = Current.Value;
        private readonly List<Admission> _accepted = [];

        private readonly List<Func<Task>> _receipts = [];
        private readonly string? _subject;

        internal RetryCompletion(string? subject = null)
        {
            _subject = subject;
            Current.Value = this;
        }

        internal static string? Subject => Current.Value?._subject;
        internal static void Defer(Func<Task> receipt) => Current.Value?._receipts.Add(receipt);
        internal static void Defer(Admission admission) => Current.Value?._accepted.Add(admission);
        internal async Task CommitProgressAsync(TorrentarrDbContext db, CancellationToken ct)
        {
            if (_receipts.Count == 0)
            {
                await db.SaveChangesAsync(ct);
                return;
            }

            // These receipts are positive acceptance evidence. The queue's consumed work
            // and its receipt must survive together or be removed together.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            foreach (var receipt in _receipts) await receipt();
            await transaction.CommitAsync(ct);
            db.ChangeTracker.AcceptAllChanges();
        }

        internal async Task ReleaseRecordedSonarrHoldsAsync(TorrentarrDbContext db, ILogger logger)
        {
            foreach (var admission in _accepted) await TryReleaseAsync(db, admission, logger);
        }
        public void Dispose() => Current.Value = _previous;
    }

    private static Task<bool> ReleaseCoreAsync(TorrentarrDbContext db, string key, Guid id, CancellationToken ct) =>
        EditAsync(db, key, claims =>
        {
            var removed = claims.RemoveAll(c => c.Id == id) != 0;
            return (removed, removed);
        }, ct);

    public static async Task<IReadOnlyList<Summary>> ListAsync(TorrentarrDbContext db, CancellationToken ct = default)
    {
        var data = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(Prefix))
            .Select(row => row.Data).ToListAsync(ct);
        return data.SelectMany(Read).Select(c => new Summary(c.Id, c.Instance, c.Created, c.Scope.Command,
            c.Scope.Series, c.Scope.Season, c.Scope.KnownIds, c.Scope.EndpointWide)).ToArray();
    }

    // Only call under exclusive offline Host ownership, after stopping all Workers.
    public static async Task<bool> ReleaseOfflineAsync(TorrentarrDbContext db, Guid id, CancellationToken ct = default)
    {
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(Prefix)).ToListAsync(ct);
        var matching = rows.Where(row => Read(row.Data).Any(c => c.Id == id)).ToArray();
        return matching.Length == 1 && await ReleaseCoreAsync(db, matching[0].Key, id, ct);
    }

    private static Task<T> EditAsync<T>(TorrentarrDbContext db, string key, Func<List<Claim>, (T, bool)> edit,
        CancellationToken ct) => SqliteWriteRetry.RunAsync(db, "Sonarr search hold", async token =>
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(token);
        try
        {
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var enlisted = await db.Database.UseTransactionAsync(transaction, token);
            var prior = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
                .Select(row => row.Data).SingleOrDefaultAsync(token);
            var claims = prior == null ? [] : Read(prior);
            var (result, changed) = edit(claims);
            if (changed)
            {
                if (claims.Count == 0)
                    await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key = {key}", token);
                else
                {
                    var updated = JsonSerializer.Serialize(claims);
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {updated}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data", token);
                }
            }
            await transaction.CommitAsync(token);
            return result;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }, ct);

    private static List<Claim> Read(string data)
    {
        var claims = JsonSerializer.Deserialize<List<Claim>>(data) ?? throw new InvalidDataException("Invalid Sonarr search holds.");
        if (claims.Count > Limit || claims.Any(c => c == null || c.Id == Guid.Empty || c.Scope == null))
            throw new InvalidDataException("Invalid Sonarr search holds.");
        foreach (var claim in claims) Validate(claim.Scope);
        return claims;
    }

    private static void Validate(Scope scope)
    {
        if (scope.KnownIds == null || scope.Episodes == null
            || (scope.EndpointWide
                ? scope.Command is not ("SeriesSearch" or "SeasonSearch") || scope.KnownIds.Length != 0 || scope.Episodes.Length != 0
                : scope.KnownIds.Length is 0 or > EpisodeLimit || scope.KnownIds.Any(id => id <= 0))
            || scope.Command == "EpisodeSearch" && (scope.Episodes.Length != scope.KnownIds.Length
                || scope.Episodes.Any(e => e == null || e.Id <= 0) || !scope.Episodes.Select(e => e.Id).SequenceEqual(scope.KnownIds))
            || scope.Command is not ("SeriesSearch" or "SeasonSearch" or "EpisodeSearch")
            || scope.Command is ("SeriesSearch" or "SeasonSearch") && scope.Series is not > 0
            || scope.Command == "SeasonSearch" && scope.Season is not >= 0)
            throw new InvalidDataException("Sonarr search scope is incomplete; no command sent.");
    }
}

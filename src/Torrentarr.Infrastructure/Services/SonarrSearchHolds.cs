using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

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

    internal sealed record CoverageIdentity(int Id, int Series, int Season, int Episode, long AirDateTicks);
    internal sealed record ReplacementBinding(string DownloadId, string ActionId, string Server, string OwnerCategory,
        string RetryDigest, string CoverageDigest);
    internal sealed record Claim(Guid Id, string Instance, DateTimeOffset Created, Scope Scope,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? OrdinaryCoverageDigest = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ReplacementBinding? Replacement = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? SearchGeneration = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? EligibilityDigest = null);
    internal sealed record Admission(string Key, Claim? Claim, string Reason, bool Saturated = false);
    public sealed record Summary(Guid Id, string Instance, DateTimeOffset Created, string Command,
        int? Series, int? Season, int[] Episodes, bool EndpointWide = false);

    internal static async Task<Admission> ClaimAsync(TorrentarrDbContext db, string instance,
        ArrInstanceConfig config, SonarrSearchPlan plan, CancellationToken ct, bool replacement = false)
    {
        var key = EndpointKey(config);
        var scope = Scope.FromPlan(plan);
        Validate(scope);
        string? coverage = null, eligibility = null;
        ReplacementBinding? binding = null;
        Guid? generation = null;
        if (!scope.EndpointWide && scope.KnownIds.Distinct().Count() == scope.KnownIds.Length)
        {
            try
            {
                var proof = await CurrentCoverageDigestAsync(db, instance, plan, scope, ct);
                coverage = proof?.Coverage;
                eligibility = proof?.Eligibility;
                if (replacement && coverage != null) binding = await CaptureReplacementAsync(db, instance, config, scope, coverage, ct);
                if (coverage != null) generation = SearchYearCursor.RecoveryGeneration(db, instance, config);
            }
            catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or Newtonsoft.Json.JsonException)
            { /* Optional recovery evidence cannot prevent a normal admitted search. */ }
        }
        var wanted = new Claim(Guid.NewGuid(), instance, DateTimeOffset.UtcNow, scope, replacement ? null : coverage, binding, generation, eligibility);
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
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("consumed search proof cleanup");
            if (hasProof) await CleanupReleaseProofsAsync(db, key, proofPrefix, consumed);
        }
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
    private static bool ValidDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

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
            if (_receipts.Count == 0 && _accepted.Count == 0)
            {
                await db.SaveChangesAsync(ct);
                return;
            }

            // These receipts are positive acceptance evidence. The queue's consumed work
            // and its receipt must survive together or be removed together.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            foreach (var receipt in _receipts) await receipt();
            foreach (var admission in _accepted) await ReleaseCommittedAsync(db, admission, ct);
            await transaction.CommitAsync(ct);
            db.ChangeTracker.AcceptAllChanges();
        }

        public void Dispose() => Current.Value = _previous;
    }

    internal static async Task ReleaseCommittedAsync(TorrentarrDbContext db, Admission admission, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null || admission.Claim is not { } expected
            || !admission.Key.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidDataException("A committed search release requires the exact claim and progress transaction.");
        var key = admission.Key;
        var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        var claims = raw == null ? [] : Read(raw);
        if (claims.Where(claim => claim.Id == expected.Id).Take(2).ToArray() is not [var prior]
            || ClaimDigest(prior) != ClaimDigest(expected))
            throw new IOException("The accepted Sonarr hold changed before progress was committed.");
        claims.Remove(prior);
        var changed = claims.Count == 0
            ? await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key={key} AND Data={raw}", ct)
            : await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonSerializer.Serialize(claims)} WHERE Key={key} AND Data={raw}", ct);
        if (changed != 1) throw new IOException("The accepted Sonarr hold could not be committed with progress.");
    }

    private static Task<bool> ReleaseCoreAsync(TorrentarrDbContext db, string key, Guid id, CancellationToken ct) =>
        EditAsync(db, key, claims =>
        {
            var removed = claims.RemoveAll(c => c.Id == id) != 0;
            return (removed, removed);
        }, ct);

    private const string HoldIssueCode = "search.sonarr-hold";
    private const string HoldSubject = "search-hold";
    private static string EndpointKey(ArrInstanceConfig config)
        => Prefix + ArrActivityTracking.ServerKey(new ArrInstanceConfig { URI = new Uri(config.URI).AbsoluteUri });
    private static string HoldDetail(string key) => "Exact Sonarr search endpoint scope " + key[Prefix.Length..];
    private static async Task<List<Claim>> ReadEndpointClaimsAsync(TorrentarrDbContext db, string key, CancellationToken ct)
    {
        var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        return raw == null ? [] : Read(raw);
    }

    public static async Task ObserveOutstandingAsync(TorrentarrDbContext db, TorrentarrConfig config, string instance,
        ArrInstanceConfig arr, IOperationalIssueReporter reporter, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || !arr.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase)) return;
        var observed = DateTime.UtcNow;
        var key = EndpointKey(arr);
        var detail = HoldDetail(key);
        List<Claim> claims;
        try { claims = await ReadEndpointClaimsAsync(db, key, ct); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            await reporter.ReportAsync(new(HoldIssueCode, "system", "Sonarr saved search holds cannot be verified",
                "Potentially accepted searches remain protected.", "Preserve the database and verify the saved hold evidence before permitting a retry.",
                ArrInstance: instance, SubjectType: HoldSubject, SubjectId: "unreadable:" + key[Prefix.Length..],
                Severity: "error", Target: "processes", Evidence: new(Detail: detail)), ct);
            return;
        }
        var peers = config.ArrInstances.Where(pair => pair.Value.Managed && pair.Value.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(pair.Value.URI, UriKind.Absolute, out _) && EndpointKey(pair.Value) == key).Select(pair => pair.Key)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ThenBy(name => name, StringComparer.Ordinal).ToArray();
        var rows = await db.OperationalIssues.AsNoTracking().Where(row => row.Code == HoldIssueCode && row.ClientInstance == ""
            && row.SubjectType == HoldSubject && row.ResolvedAt == null).ToArrayAsync(ct);
        var ownRows = rows.Where(row => row.ArrInstance.Equals(instance, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var claim in claims)
        {
            if (!config.IsOperationCurrent()) return;
            // Another worker sharing this endpoint may still be finishing a normal dispatch.
            if (claim.Created.UtcDateTime >= observed - WorkerLoopProgress.CycleTimeout - TimeSpan.FromMinutes(1)) continue;
            // The original instance may have been renamed, removed or disabled.
            // Exactly one managed worker represents an orphaned endpoint claim.
            var original = peers.FirstOrDefault(peer => peer.Equals(claim.Instance, StringComparison.OrdinalIgnoreCase));
            var subject = claim.Id.ToString("N");
            bool MatchesClaim(OperationalIssue row) => row.SubjectId == subject && row.TryReadVerificationEvidence(out var evidence)
                && evidence?.Detail == detail && evidence.Operations is [var command] && command == claim.Scope.Command;
            // Prefer a previously published exact current representative, so adding
            // another managed peer cannot duplicate an already outstanding warning.
            var existing = rows.Where(row => row.DismissedAt == null && peers.Contains(row.ArrInstance, StringComparer.OrdinalIgnoreCase)
                    && MatchesClaim(row)).OrderBy(row => row.FirstObserved).ThenBy(row => row.Id).FirstOrDefault();
            var representative = existing?.ArrInstance ?? original ?? peers.FirstOrDefault();
            if (!instance.Equals(representative, StringComparison.OrdinalIgnoreCase)) continue;
            if (existing != null && existing.FirstObserved <= observed - OperationalIssue.VisibilityGracePeriod)
            {
                // Presentation only; a historical warning is not evidence that the remote command outcome changed.
                foreach (var duplicate in rows.Where(row => row.Id != existing.Id && row.LastObserved < observed && MatchesClaim(row)))
                {
                    await ConsolidateHoldPresentationAsync(db, config, key, claim, existing, duplicate, observed, ct);
                }
            }
            if (ownRows.Any(MatchesClaim)) continue;
            await reporter.ReportAsync(new(HoldIssueCode, "system", "Sonarr command outcome requires verification",
                original != null ? "Overlapping searches are withheld because a previous command may have been accepted."
                    : "Overlapping searches are withheld for a previous command whose original worker is no longer active on this endpoint.",
                "Verify the exact command and its covered items before using the documented offline hold-release operation; releasing a hold sends no search.",
                ArrInstance: instance, SubjectType: HoldSubject, SubjectId: subject, Severity: "warning", Target: "processes",
                Evidence: new(Detail: detail, Operations: [claim.Scope.Command])), ct);
        }
        var cleanupRows = instance.Equals(peers.FirstOrDefault(), StringComparison.OrdinalIgnoreCase)
            ? ownRows.Concat(rows.Where(row => !peers.Contains(row.ArrInstance, StringComparer.OrdinalIgnoreCase))).DistinctBy(row => row.Id)
            : ownRows.AsEnumerable();
        foreach (var row in cleanupRows)
        {
            if (!config.IsOperationCurrent()) return;
            if (row.LastObserved >= observed || !row.TryReadVerificationEvidence(out var evidence) || evidence?.Detail != detail) continue;
            var recoveredRead = row.SubjectId == "unreadable:" + key[Prefix.Length..];
            if (!recoveredRead && (!Guid.TryParseExact(row.SubjectId, "N", out var id) || claims.Any(claim => claim.Id == id))) continue;
            var report = new OperationalIssueReport(row.Code, row.Category, row.Title, row.Impact, row.Remediation,
                row.ArrInstance, row.ClientInstance, row.SubjectType, row.SubjectId, row.Severity, row.Target);
            await reporter.TryResolveExactVerifiedAsync(report, new(row.Id, row.ArrInstance, row.LastObserved, row.Occurrences, row.EvidenceJson),
                observed, recoveredRead ? "Current saved holds are readable; unresolved claims remain protected"
                    : "The exact local hold is no longer outstanding; historical remote outcome not inferred", ct);
        }
    }

    private static Task<bool> ConsolidateHoldPresentationAsync(TorrentarrDbContext db, TorrentarrConfig config,
        string key, Claim claim, OperationalIssue representative, OperationalIssue duplicate, DateTime observed, CancellationToken ct)
        => SqliteWriteRetry.RunAsync(db, "Sonarr hold presentation", async token =>
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(token);
            if (!config.IsOperationCurrent()) return false;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var active = await ReadEndpointClaimsAsync(db, key, token);
            if (active.Where(prior => prior.Id == claim.Id).Take(2).ToArray() is not [var prior]
                || ClaimDigest(prior) != ClaimDigest(claim)) return false;
            var cutoff = DateTime.UtcNow - OperationalIssue.VisibilityGracePeriod;
            if (!await db.OperationalIssues.AsNoTracking().AnyAsync(row => row.Id == representative.Id && row.Code == HoldIssueCode
                    && row.ArrInstance == representative.ArrInstance && row.ClientInstance == representative.ClientInstance
                    && row.SubjectType == representative.SubjectType && row.SubjectId == representative.SubjectId
                    && row.ResolvedAt == null && row.DismissedAt == null && row.FirstObserved <= cutoff
                    && row.LastObserved == representative.LastObserved && row.Occurrences == representative.Occurrences && row.EvidenceJson == representative.EvidenceJson, token)) return false;
            var changed = await db.OperationalIssues.Where(row => row.Id == duplicate.Id && row.Code == HoldIssueCode
                    && row.ArrInstance == duplicate.ArrInstance && row.ClientInstance == duplicate.ClientInstance
                    && row.SubjectType == duplicate.SubjectType && row.SubjectId == duplicate.SubjectId
                    && row.ResolvedAt == null && row.LastObserved == duplicate.LastObserved && row.Occurrences == duplicate.Occurrences && row.EvidenceJson == duplicate.EvidenceJson)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ResolvedAt, DateTime.UtcNow)
                    .SetProperty(row => row.Resolution, "Consolidated into the current endpoint representative; the exact Sonarr search hold remains outstanding"), token);
            if (changed != 1 || !config.IsOperationCurrent()) return false;
            await tx.CommitAsync(token);
            return true;
        }, ct);

    private static SearchCandidate[]? ReadRetryCandidates(string json)
    {
        try
        {
            var candidates = JsonSerializer.Deserialize<SearchCandidate[]>(json);
            return candidates != null && candidates.All(candidate => candidate != null && candidate.ArrId > 0 && !string.IsNullOrWhiteSpace(candidate.Type) && !string.IsNullOrWhiteSpace(candidate.Reason))
                && candidates.Select(candidate => candidate.ArrId).Distinct().Count() == candidates.Length ? candidates : null;
        }
        catch (JsonException) { return null; }
    }

    private static string RetryDigest(IEnumerable<SearchCandidate> candidates) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(candidates.OrderBy(candidate => candidate.ArrId).Select(candidate => new
        {
            candidate.ArrId,
            candidate.Type,
            candidate.Reason,
            candidate.SeriesId,
            candidate.SeasonNumber,
            candidate.EpisodeNumber,
            AirDateTicks = candidate.AirDate?.Ticks
        }))));

    private sealed record EpisodeState(int ArrId, int ArrSeriesId, int SeasonNumber, int EpisodeNumber, DateTime? AirDateUtc,
        bool HasFile, bool? Monitored, int? QualityProfileId, bool QualityMet, bool CustomFormatMet, string? Reason,
        int? EpisodeFileId, bool IsRequest);

    private static Task<EpisodeState[]> EpisodeStatesAsync(TorrentarrDbContext db, string instance, int[] ids, CancellationToken ct)
        => db.Episodes.AsNoTracking().Where(row => row.ArrInstance == instance && ids.Contains(row.ArrId))
            .Select(row => new EpisodeState(row.ArrId, row.ArrSeriesId, row.SeasonNumber, row.EpisodeNumber, row.AirDateUtc,
                row.HasFile, row.Monitored, row.QualityProfileId, row.QualityMet, row.CustomFormatMet, row.Reason, row.EpisodeFileId, row.IsRequest))
            .ToArrayAsync(ct);

    private static string EligibilityDigest(IEnumerable<EpisodeState> episodes) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(episodes.OrderBy(row => row.ArrId).Select(row => new
        { row.ArrId, row.HasFile, row.Monitored, row.QualityProfileId, row.QualityMet, row.CustomFormatMet, row.Reason, row.EpisodeFileId, row.IsRequest }))));

    private static async Task<(string Coverage, string Eligibility)?> CurrentCoverageDigestAsync(TorrentarrDbContext db, string instance, SonarrSearchPlan plan,
        Scope scope, CancellationToken ct)
    {
        var ids = scope.KnownIds;
        var episodes = await EpisodeStatesAsync(db, instance, ids, ct);
        if (episodes.Length != ids.Length || episodes.Select(row => row.ArrId).Distinct().Count() != ids.Length
            || episodes.Any(row => row.ArrSeriesId <= 0 || row.SeasonNumber < 0 || row.EpisodeNumber <= 0 || row.AirDateUtc == null)) return null;
        var byId = episodes.ToDictionary(row => row.ArrId);
        if (plan.Covered.Any(candidate => !byId.TryGetValue(candidate.ArrId, out var row)
            || candidate.SeriesId.HasValue && candidate.SeriesId != row.ArrSeriesId
            || candidate.SeasonNumber.HasValue && candidate.SeasonNumber != row.SeasonNumber
            || candidate.EpisodeNumber.HasValue && candidate.EpisodeNumber != row.EpisodeNumber
            || candidate.AirDate.HasValue && candidate.AirDate.Value.Ticks != row.AirDateUtc!.Value.Ticks)) return null;
        return (CoverageDigest(episodes.Select(row => new CoverageIdentity(row.ArrId, row.ArrSeriesId, row.SeasonNumber,
            row.EpisodeNumber, row.AirDateUtc!.Value.Ticks))), EligibilityDigest(episodes));
    }

    private static async Task<ReplacementBinding?> CaptureReplacementAsync(TorrentarrDbContext db, string instance,
        ArrInstanceConfig arr, Scope scope, string coverage, CancellationToken ct)
    {
        var subject = RetryCompletion.Subject;
        if (subject == null || subject.IndexOf('/') is not > 0) return null;
        var separator = subject.IndexOf('/');
        var hash = subject[..separator];
        var action = subject[(separator + 1)..];
        if (string.IsNullOrWhiteSpace(action)) return null;
        var server = ArrActivityTracking.ServerKey(arr);
        var category = CategoryPathHelper.NormalizeCategory(arr.Category);
        if (string.IsNullOrWhiteSpace(category)) return null;
        var row = await db.SonarrSearchRetries.AsNoTracking().SingleOrDefaultAsync(retry => retry.ArrInstance == instance
            && retry.DownloadId == hash && retry.ActionId == action && !retry.BlocklistPending, ct);
        if (row == null || row.Server != server || !CategoryPathHelper.CategoryEquals(row.OwnerCategory, category)
            || ReadRetryCandidates(row.CandidatesJson) is not { } candidates) return null;
        var ids = scope.KnownIds.ToHashSet();
        var subset = candidates.Where(candidate => ids.Contains(candidate.ArrId)).ToArray();
        return subset.Length == 0 ? null : new(hash, action, server, category, RetryDigest(subset), coverage);
    }

    private static async Task<bool> ConsumeVerifiedReplacementAsync(TorrentarrDbContext db, string instance, ArrInstanceConfig arr,
        ReplacementBinding binding, int[] ids, CancellationToken ct)
    {
        if (binding.Server != ArrActivityTracking.ServerKey(arr)
            || !CategoryPathHelper.CategoryEquals(binding.OwnerCategory, arr.Category)) return false;
        var query = db.SonarrSearchRetries.Where(retry => retry.ArrInstance == instance
            && retry.DownloadId == binding.DownloadId && retry.ActionId == binding.ActionId
            && retry.Server == binding.Server && !retry.BlocklistPending);
        var row = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        if (row == null || !CategoryPathHelper.CategoryEquals(row.OwnerCategory, binding.OwnerCategory)
            || ReadRetryCandidates(row.CandidatesJson) is not { } candidates) return false;
        var idSet = ids.ToHashSet();
        var subset = candidates.Where(candidate => idSet.Contains(candidate.ArrId)).ToArray();
        if (subset.Length == 0 || RetryDigest(subset) != binding.RetryDigest) return false;
        var remaining = candidates.Where(candidate => !idSet.Contains(candidate.ArrId)).ToArray();
        query = query.Where(retry => retry.CandidatesJson == row.CandidatesJson && retry.OwnerCategory == row.OwnerCategory);
        var remainingJson = JsonSerializer.Serialize(remaining);
        return (remaining.Length == 0 ? await query.ExecuteDeleteAsync(ct)
            : await query.ExecuteUpdateAsync(setters => setters.SetProperty(retry => retry.CandidatesJson, remainingJson), ct)) == 1;
    }

    // Called only after a fresh verified Sonarr catalog sync. No POST is performed.
    // Legacy, incomplete-coverage and remotely ambiguous holds stay held.
    public static async Task<int> ReconcileAcceptedProgressAsync(TorrentarrDbContext db, TorrentarrConfig config, string instance,
        ArrInstanceConfig arr, ILogger logger, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || !arr.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase)
            || db.ChangeTracker.HasChanges()) return 0;
        var key = EndpointKey(arr);
        var server = ArrActivityTracking.ServerKey(arr);
        var now = DateTime.UtcNow;
        List<Claim> eligible;
        try { eligible = await ReadEndpointClaimsAsync(db, key, ct); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return 0; }
        var count = 0;
        foreach (var claim in eligible.Where(claim => (claim.OrdinaryCoverageDigest != null || claim.Replacement != null)
                     && (claim.Instance.Equals(instance, StringComparison.OrdinalIgnoreCase)
                         // A retained pre-rename claim may have exact migrated activity below.
                         // Never guess that another still-configured instance owns it.
                         || !config.ArrInstances.Keys.Contains(claim.Instance, StringComparer.OrdinalIgnoreCase))
                     && claim.Created.UtcDateTime < now - WorkerLoopProgress.CycleTimeout - TimeSpan.FromMinutes(1)))
        {
            ct.ThrowIfCancellationRequested();
            using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
            if (!config.IsOperationCurrent()) return count;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var active = await ReadEndpointClaimsAsync(db, key, ct);
            if (active.Where(prior => prior.Id == claim.Id).Take(2).ToArray() is not [var prior]
                || ClaimDigest(prior) != ClaimDigest(claim)) continue;
            var submission = claim.Id.ToString("N");
            var activity = await db.ArrActivityOperations.AsNoTracking().Where(row => row.SubmissionId == submission)
                .Take(2).ToArrayAsync(ct);
            if (activity is not [var accepted] || accepted.Instance != instance || accepted.Server != server
                || !string.Equals(accepted.Type, "sonarr", StringComparison.OrdinalIgnoreCase) || accepted.Kind != "search"
                || accepted.CommandName != claim.Scope.Command || accepted.CommandId <= 0 || accepted.IdentityConflict || accepted.ReusedCommandId
                || accepted.ClientInstance != "" || accepted.DownloadId != "" || accepted.TorrentAddedOn != null
                || accepted.SubmittedAt < claim.Created.ToUnixTimeSeconds() || accepted.SubmittedAt > new DateTimeOffset(now).ToUnixTimeSeconds()
                || accepted.Outcome is not ("pending" or "completed")) continue;
            var restoreFlags = claim.SearchGeneration.HasValue && claim.SearchGeneration == SearchYearCursor.RecoveryGeneration(db, instance, arr);
            // Old ordinary acceptance cannot mark a later proactive pass searched.
            // Replacement action consumption has its own exact durable scope.
            if (claim.Replacement == null && !restoreFlags) continue;
            var ids = claim.Scope.KnownIds;
            var decisions = await db.Database.SqlQuery<string>($"""
                SELECT Data AS Value FROM torrentarr_search_decisions
                WHERE CASE WHEN json_valid(Data) THEN json_extract(Data,'$.SubmissionId') END = {submission}
                """).Take(2).ToArrayAsync(ct);
            if (decisions.Length > 1) continue;
            if (decisions is [var data])
            {
                SearchDecisionHistory.Decision? recorded;
                try { recorded = JsonSerializer.Deserialize<SearchDecisionHistory.Decision>(data); }
                catch (JsonException) { continue; }
                if (recorded == null || !SearchDecisionHistory.MatchesSource(recorded, server, "sonarr")
                    || !SearchDecisionHistory.HasCompleteCoverage(recorded) || recorded.Outcome != "submitted"
                    || recorded.CommandId != accepted.CommandId || recorded.SubmittedAt != accepted.SubmittedAt
                    || recorded.Item?.Scope != claim.Scope.Command || !recorded.CoveredIds.Order().SequenceEqual(ids.Order())) continue;
            }
            var episodes = await EpisodeStatesAsync(db, instance, ids, ct);
            if (episodes.Length != ids.Length || episodes.Select(row => row.ArrId).Distinct().Count() != ids.Length
                || episodes.Any(row => row.ArrSeriesId <= 0 || row.SeasonNumber < 0 || row.EpisodeNumber <= 0 || row.AirDateUtc == null)
                || CoverageDigest(episodes.Select(row => new CoverageIdentity(row.ArrId, row.ArrSeriesId, row.SeasonNumber,
                    row.EpisodeNumber, row.AirDateUtc!.Value.Ticks))) != (claim.OrdinaryCoverageDigest ?? claim.Replacement?.CoverageDigest)) continue;
            restoreFlags &= claim.EligibilityDigest != null && claim.EligibilityDigest == EligibilityDigest(episodes);
            if (claim.Replacement == null && !restoreFlags) continue;
            if (claim.Replacement is { } replacement && !await ConsumeVerifiedReplacementAsync(db, instance, arr, replacement, ids, ct)) continue;
            if (restoreFlags)
            {
                var changed = await db.Episodes.Where(row => row.ArrInstance == instance && ids.Contains(row.ArrId))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Searched, true).SetProperty(row => row.Upgrade, true), ct);
                if (changed != ids.Length) throw new IOException("Verified Sonarr search coverage changed before local progress was saved.");
            }
            await ReleaseCommittedAsync(db, new Admission(key, claim, ""), ct);
            if (!config.IsOperationCurrent()) return count;
            await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
            count++;
            logger.LogInformation("Recovered exact accepted Sonarr hold {HoldId} with {Count} locally verified episode identities; current pass flags restored={FlagsRestored}; no search was sent",
                claim.Id, ids.Length, restoreFlags);
        }
        return count;
    }

    public static async Task<bool> OutstandingClaimsRepresentedAsync(TorrentarrDbContext db, ArrInstanceConfig arr, CancellationToken ct, bool requireClaims = false)
    {
        var key = EndpointKey(arr);
        List<Claim> claims;
        try { claims = await ReadEndpointClaimsAsync(db, key, ct); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
        if (claims.Count == 0) return !requireClaims;
        var ids = claims.Select(claim => claim.Id.ToString("N")).ToArray();
        var detail = HoldDetail(key);
        var rows = await db.OperationalIssues.AsNoTracking().Where(row => row.Code == HoldIssueCode && row.ClientInstance == ""
            && row.SubjectType == HoldSubject && row.ResolvedAt == null && row.DismissedAt == null && ids.Contains(row.SubjectId)).ToArrayAsync(ct);
        var visibleBefore = DateTime.UtcNow - Torrentarr.Infrastructure.Database.Models.OperationalIssue.VisibilityGracePeriod;
        return claims.All(claim => rows.Any(row => row.SubjectId == claim.Id.ToString("N") && row.FirstObserved <= visibleBefore
            && row.TryReadVerificationEvidence(out var evidence)
            && evidence?.Detail == detail && evidence.Operations is [var command] && command == claim.Scope.Command));
    }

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
        foreach (var claim in claims)
        {
            Validate(claim.Scope);
            if (string.IsNullOrWhiteSpace(claim.Instance) || claim.Created <= DateTimeOffset.UnixEpoch || claim.SearchGeneration == Guid.Empty
                || claim.EligibilityDigest != null && !ValidDigest(claim.EligibilityDigest)
                || claim.OrdinaryCoverageDigest is { } coverage && (claim.Scope.EndpointWide || !ValidDigest(coverage)
                    || claim.Scope.KnownIds.Distinct().Count() != claim.Scope.KnownIds.Length || claim.Replacement != null)
                || claim.Replacement is { } binding && (claim.Scope.EndpointWide || !ValidDigest(binding.CoverageDigest)
                    || !ValidDigest(binding.RetryDigest) || !ValidDigest(binding.Server) || string.IsNullOrWhiteSpace(binding.DownloadId)
                    || string.IsNullOrWhiteSpace(binding.ActionId) || string.IsNullOrWhiteSpace(binding.OwnerCategory)
                    || claim.Scope.KnownIds.Distinct().Count() != claim.Scope.KnownIds.Length))
                throw new InvalidDataException("Invalid Sonarr search hold identity.");
        }
        return claims;
    }

    private static string CoverageDigest(IEnumerable<CoverageIdentity> identities)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> bytes = stackalloc byte[24];
        foreach (var identity in identities.OrderBy(item => item.Id))
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, identity.Id);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes[4..], identity.Series);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes[8..], identity.Season);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes[12..], identity.Episode);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes[16..], identity.AirDateTicks);
            sha.AppendData(bytes);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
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

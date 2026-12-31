using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

// Radarr has finite command history, not an idempotency endpoint. Unproven absence cannot release a claim.
public static class RadarrSearchReceipt
{
    private const string Kind = "radarr-search";
    private const string MarkerPrefix = "Torrentarr/";
    public sealed record Hold(Guid Id, string Instance, int MovieId);

    private static readonly string[] PredispatchFields = ["Marker", "AcceptedId", "SubmittedAt"];
    private sealed record Claim(string Marker, int? AcceptedId = null, long? SubmittedAt = null, string? ReplacementAction = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Owner = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] long? NativeQueuedAt = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] int? SubmissionVersion = null);

    private static bool TryMarker(string? marker, out Guid id)
    {
        id = Guid.Empty;
        return marker != null && marker.StartsWith(MarkerPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(marker.AsSpan(MarkerPrefix.Length), "N", out id) && id != Guid.Empty;
    }

    private static bool IsV2Key(string key)
    {
        if (!key.EndsWith("|" + Kind, StringComparison.Ordinal)) return false;
        var scope = key.AsSpan(0, key.Length - Kind.Length - 1);
        var separator = scope.LastIndexOf('|');
        var colon = scope.LastIndexOf(':');
        return separator > 0 && colon == separator + 1 + "V2-".Length + 64
            && scope[(separator + 1)..].StartsWith("V2-", StringComparison.Ordinal)
            && scope[(separator + 4)..colon].ToString().All(Uri.IsHexDigit)
            && int.TryParse(scope[(colon + 1)..], out var movieId) && movieId > 0;
    }

    internal static bool IsBackupPredispatch(string key, string raw)
        => IsV2Key(key) && ReadPredispatch(raw) != null;

    private static Claim? ReadPredispatch(string raw)
    {
        Claim? claim;
        try { claim = JsonConvert.DeserializeObject<Claim>(raw); }
        catch (JsonException) { return null; }
        return claim is { AcceptedId: null, SubmittedAt: null } && TryMarker(claim.Marker, out _)
            && SearchPredispatchOwnership.HasExplicitProof(raw, PredispatchFields) ? claim : null;
    }

    // A verified process exit ends its preparation, but is never evidence about a timed POST.
    internal static async Task<int> MarkPredispatchRecoverableAsync(TorrentarrDbContext db, string? owner, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return 0;
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith("|" + Kind)
            && row.Key.Contains("|V2-")).Select(row => new { row.Key, row.Data }).ToListAsync(ct);
        var changed = 0;
        foreach (var row in rows)
        {
            if (!IsV2Key(row.Key)) continue;
            if (ReadPredispatch(row.Data) is not { } claim || claim.Owner != owner) continue;
            var next = JsonConvert.SerializeObject(claim with { Owner = SearchPredispatchOwnership.ExitedOwner });
            // Preserve the key and replacement scope; only the matching search may take over later.
            changed += await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={row.Key} AND Data={row.Data}", ct);
        }
        return changed;
    }

    private static async Task<List<(Hold Hold, string Key, string Data, bool Confirmed)>> ReadHoldsAsync(TorrentarrDbContext db)
    {
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith("|" + Kind))
            .Select(row => new { row.Key, row.Data }).ToListAsync();
        var holds = new List<(Hold, string, string, bool)>();
        foreach (var row in rows)
        {
            Claim? claim;
            try { claim = JsonConvert.DeserializeObject<Claim>(row.Data); }
            catch (JsonException) { continue; }
            if (claim is not { Marker: { } marker } || !TryMarker(marker, out var id)) continue;
            var scope = row.Key.AsSpan(0, row.Key.Length - Kind.Length - 1);
            var separator = scope.LastIndexOf('|');
            var colon = scope.LastIndexOf(':');
            if (separator <= 0 || colon <= separator || !int.TryParse(scope[(colon + 1)..], out var movieId) || movieId <= 0)
                continue;
            holds.Add((new Hold(id, row.Key[..separator], movieId), row.Key, row.Data, claim.AcceptedId is > 0));
        }
        return holds;
    }

    internal static async Task<ArrActivityOperation[]> AcceptedIncarnationsAsync(TorrentarrDbContext db,
        ArrInstanceConfig config, IReadOnlyList<KeyValuePair<string, ArrInstanceConfig>> peers, string[] aliases, int[] ids, CancellationToken ct)
    {
        if (config.Type != "radarr" || ids.Length == 0) return [];
        var canonicalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalEndpoint(config.URI))));
        var idsJson = System.Text.Json.JsonSerializer.Serialize(ids);
        var rows = await db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key LIKE '%|radarr-search' AND CASE WHEN json_valid(Data) THEN
                json_extract(Data,'$.AcceptedId') IN (SELECT value FROM json_each({idsJson})) END
            """).AsNoTracking().Select(row => new { row.Key, row.Data }).ToListAsync(ct);
        var parsed = new List<(string Instance, string Endpoint, bool Canonical, Claim Claim)>();
        foreach (var row in rows)
        {
            var body = row.Key.AsSpan(0, row.Key.Length - Kind.Length - 1);
            var separator = body.LastIndexOf('|');
            var colon = body.LastIndexOf(':');
            if (separator <= 0 || colon <= separator || !int.TryParse(body[(colon + 1)..], out var movieId) || movieId <= 0) continue;
            var endpoint = body[(separator + 1)..colon];
            var canonical = endpoint.StartsWith("V2-", StringComparison.Ordinal);
            if (canonical) endpoint = endpoint[3..];
            if (endpoint.Length != 64 || !endpoint.ToString().All(Uri.IsHexDigit)) continue;
            var keyEndpoint = endpoint.ToString();
            if (canonical && keyEndpoint != canonicalHash) continue; // V2 positively identifies a different endpoint.
            Claim? claim;
            try { claim = JsonConvert.DeserializeObject<Claim>(row.Data); }
            catch (JsonException) { continue; }
            if (claim is not { AcceptedId: > 0 } || !TryMarker(claim.Marker, out _) || !ids.Contains(claim.AcceptedId.Value)) continue;
            parsed.Add((body[..separator].ToString(), keyEndpoint, canonical, claim));
        }
        var unknown = await ArrCommandIncarnation.UnmappedServerKeysAsync(db, config.Type,
            parsed.Where(row => !row.Canonical && row.Endpoint != canonicalHash && !aliases.Contains(row.Endpoint))
                .Select(row => row.Endpoint).Distinct().ToArray(), ct);
        var result = new List<ArrActivityOperation>();
        foreach (var row in parsed)
        {
            if (!row.Canonical && row.Endpoint != canonicalHash && !aliases.Contains(row.Endpoint) && !unknown.Contains(row.Endpoint)) continue;
            var peer = peers.FirstOrDefault(pair => string.Equals(pair.Key, row.Instance, StringComparison.OrdinalIgnoreCase));
            var knownCanonical = row.Canonical || row.Endpoint == canonicalHash;
            var server = knownCanonical ? (peer.Value == null ? ArrActivityTracking.ServerKey(config) : ArrActivityTracking.ServerKey(peer.Value)) : row.Endpoint;
            result.Add(new()
            {
                Instance = peer.Value == null ? row.Instance : peer.Key,
                Type = config.Type,
                Server = server,
                Kind = "search",
                CommandId = row.Claim.AcceptedId!.Value,
                SubmissionId = row.Claim.Marker,
                SubmittedAt = row.Claim.SubmittedAt ?? 0,
                CommandName = "MoviesSearch",
                NativeQueuedAt = row.Claim.NativeQueuedAt
            });
        }
        return result.ToArray();
    }

    public static async Task<Hold[]> ListOfflineAsync(TorrentarrDbContext db) =>
        (await ReadHoldsAsync(db)).Where(row => !row.Confirmed).Select(row => row.Hold).ToArray();

    public static async Task<bool> ReleaseOfflineAsync(TorrentarrDbContext db, Guid id)
    {
        var matches = (await ReadHoldsAsync(db)).Where(row => row.Hold.Id == id).Take(2).ToArray();
        return matches is [var match] && !match.Confirmed && await MaintenancePersistence.FinishClaimAsync(db, match.Key, match.Data, null);
    }

    internal static string CanonicalEndpoint(string endpoint)
    {
        var raw = endpoint.TrimEnd('/');
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            ? uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.UriEscaped).TrimEnd('/') : raw;
    }

    private static IEnumerable<KeyValuePair<string, ArrInstanceConfig>> EndpointSections(TorrentarrConfig config, ArrInstanceConfig arr)
    {
        if (!arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(arr.URI)) return [];
        var endpoint = CanonicalEndpoint(arr.URI);
        return config.ArrInstances.Where(pair => pair.Value.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(pair.Value.URI) && CanonicalEndpoint(pair.Value.URI) == endpoint);
    }

    internal static string[] ManagedAliases(TorrentarrConfig config, ArrInstanceConfig arr) =>
        EndpointSections(config, arr).Where(pair => pair.Value.Managed)
            .OrderBy(pair => pair.Value.ProcessingOnly).ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key).ToArray();

    internal static string[] ProfileAliases(TorrentarrConfig config, ArrInstanceConfig arr) =>
        EndpointSections(config, arr).Select(pair => pair.Key).ToArray();

    internal static OperationalIssueReport AliasIssue(string instance, string primary) => new(
        "radarr.shared-endpoint", "automation", "Radarr search and profile writes held for an alias",
        $"Only the primary managed section ({DiagnosticText.Safe(primary)}) may write searches and profiles to this Radarr endpoint.",
        "Catalog reads remain available. Reconcile any saved profiles or prior command holds under their owning section before changing which section is primary.",
        ArrInstance: instance, Target: "config");

    private static IQueryable<MoviesFilesModel> AliasProfileOwners(TorrentarrDbContext db, string instance, string[] aliases,
        int[] movieIds) => db.Movies.Where(movie => movie.ArrInstance != instance && aliases.Contains(movie.ArrInstance)
            && movie.OriginalProfileId != null && movieIds.Contains(movie.ArrId));

    internal static Task<bool> HasAliasProfileAsync(TorrentarrDbContext db, string instance, string[] aliases,
        int[] movieIds, CancellationToken ct) => aliases.Length < 2 || movieIds.Length == 0 ? Task.FromResult(false)
            : AliasProfileOwners(db, instance, aliases, movieIds).AnyAsync(ct);

    internal static async Task<HashSet<int>> AliasProfileIdsAsync(TorrentarrDbContext db, string instance, string[] aliases,
        int[] movieIds, CancellationToken ct) => aliases.Length < 2 || movieIds.Length == 0 ? []
            : (await AliasProfileOwners(db, instance, aliases, movieIds).Select(movie => movie.ArrId).Distinct().ToListAsync(ct)).ToHashSet();

    internal static async Task<bool> SubmitAsync(TorrentarrDbContext db, string instance, ArrInstanceConfig config,
        RadarrClient client, int movieId, CancellationToken ct)
    {
        var replacementAction = SonarrSearchHolds.RetryCompletion.Subject;
        var canonicalUri = CanonicalEndpoint(config.URI);
        var canonicalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalUri)));
        var currentKey = MaintenancePersistence.Key(instance, $"V2-{canonicalHash}:{movieId}", Kind);
        var key = currentKey;
        using var active = new SearchPredispatchOwnership.ActiveClaim();
        var candidateClaim = new Claim($"{MarkerPrefix}{active.Id:N}", ReplacementAction: replacementAction, Owner: SearchPredispatchOwnership.CurrentOwner, SubmissionVersion: 1);
        var candidate = JsonConvert.SerializeObject(candidateClaim);
        async Task<string?> ReadAsync() => await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        var scope = instance.ToUpperInvariant() + "|";
        var suffix = $":{movieId}|{Kind}";
        var currentSuffix = $"|V2-{canonicalHash}{suffix}";
        var rawLegacySuffix = $"|{ArrActivityTracking.ServerKey(config)}{suffix}";
        var canonicalLegacySuffix = $"|{canonicalHash}{suffix}";
        var legacyRows = db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(scope)
            && !row.Key.StartsWith(scope + "V2-") && row.Key.EndsWith(suffix));
        Task<bool> AliasHoldAsync() => db.MaintenanceState.AsNoTracking().AnyAsync(row => !row.Key.StartsWith(scope)
            && (row.Key.EndsWith(currentSuffix) || row.Key.EndsWith(rawLegacySuffix)
                || row.Key.EndsWith(canonicalLegacySuffix)), ct);

        var stored = await ReadAsync();
        var ownsNewClaim = false;
        if (stored == null)
        {
            // Previous keys stored only a case-sensitive URL hash; an unknown hash can't prove a distinct endpoint.
            var legacy = await legacyRows.OrderBy(row => row.Key).Select(row => new { row.Key, row.Data }).Take(2).ToListAsync(ct);
            if (legacy is [var prior] && (prior.Key == MaintenancePersistence.Key(instance,
                    $"{ArrActivityTracking.ServerKey(config)}:{movieId}", Kind)
                || prior.Key == MaintenancePersistence.Key(instance, $"{canonicalHash}:{movieId}", Kind)))
            {
                key = prior.Key;
                stored = prior.Data;
            }
            else if (legacy.Count != 0)
                throw new RadarrSearchSubmissionUnknownException(previouslyHeld: true);
        }
        if (stored == null)
        {
            // A previously managed alias may still own the external command; do not migrate
            // that receipt to a different catalog/profile owner or start another command.
            if (await AliasHoldAsync())
                throw new RadarrSearchSubmissionUnknownException(previouslyHeld: true);

            ownsNewClaim = await SqliteWriteRetry.RunAsync(db, "claim Radarr search",
                token => db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {candidate}) ON CONFLICT(Key) DO NOTHING", token), ct) == 1;
            stored = ownsNewClaim ? candidate : await ReadAsync();
        }

        Claim? claim;
        try { claim = stored == null ? null : JsonConvert.DeserializeObject<Claim>(stored); }
        catch (JsonException) { throw new RadarrSearchSubmissionUnknownException(previouslyHeld: true); }
        if (claim == null || string.IsNullOrEmpty(claim.Marker) || claim.ReplacementAction != replacementAction)
            throw new RadarrSearchSubmissionUnknownException(previouslyHeld: !ownsNewClaim);

        if (!ownsNewClaim && key == currentKey && claim.AcceptedId == null && claim.SubmittedAt == null
            && TryMarker(claim.Marker, out var priorId) && SearchPredispatchOwnership.CanTakeOver(priorId, claim.Owner)
            && SearchPredispatchOwnership.HasExplicitProof(stored!, PredispatchFields))
        {
            // Rotate the marker before preparing. Another caller may have already acquired it;
            // never run preparation unless this exact compare-and-swap succeeds.
            if (await legacyRows.AnyAsync(ct) || await AliasHoldAsync()
                || !await MaintenancePersistence.FinishClaimAsync(db, key, stored!, candidate))
                throw new RadarrSearchSubmissionUnknownException(previouslyHeld: true);
            ownsNewClaim = true;
            claim = candidateClaim;
            stored = candidate;
        }

        void FinishAfterProgress(string expected) =>
            ArrActivityTracking.CompleteSearchAfterProgress(() => MaintenancePersistence.RemoveAcceptedSearchReceiptAsync(db, key, expected));

        if (!ownsNewClaim) ArrActivityTracking.RecordSearchRecovery();

        // Old releases could persist zero for an ambiguous successful POST. It never proves
        // acceptance, and even an untimed legacy row must not become a fresh submission.
        if (claim.AcceptedId is <= 0)
        {
            var unknown = claim with { AcceptedId = null, SubmittedAt = claim.SubmittedAt ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), NativeQueuedAt = null };
            var corrected = JsonConvert.SerializeObject(unknown);
            if (!await MaintenancePersistence.FinishClaimAsync(db, key, stored!, corrected))
                throw new RadarrSearchSubmissionUnknownException(previouslyHeld: true);
            claim = unknown;
            stored = corrected;
        }

        if (claim.AcceptedId is { } knownId)
        {
            await ArrActivityTracking.RecordObservedCommandAsync(knownId, claim.SubmittedAt, ct,
                claim.SubmittedAt is long previousAt ? new(claim.Marker, previousAt, "MoviesSearch", claim.NativeQueuedAt) : null,
                legacyRecovery: claim.SubmissionVersion != 1 || claim.SubmittedAt == null);
            FinishAfterProgress(stored!);
            return true;
        }

        if (ownsNewClaim)
        {
            bool prepared;
            try { prepared = await ArrActivityTracking.PrepareNewSearchAsync(); }
            catch
            {
                await MaintenancePersistence.FinishClaimAsync(db, key, stored!, null);
                throw;
            }
            if (!prepared)
            {
                await MaintenancePersistence.FinishClaimAsync(db, key, stored!, null);
                return false;
            }

            var timedClaim = claim with { SubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            var timedData = JsonConvert.SerializeObject(timedClaim);
            if (!await MaintenancePersistence.FinishClaimAsync(db, key, stored!, timedData))
                throw new RadarrSearchSubmissionUnknownException(previouslyHeld: true);
            claim = timedClaim;
            stored = timedData;
        }

        try
        {
            using var submission = claim.SubmittedAt is long dispatchAt
                ? ArrActivityTracking.ForSubmission(claim.Marker, dispatchAt, "MoviesSearch") : null;
            var accepted = await client.SearchMovieAsync(movieId, claim.Marker, reconcileOnly: !ownsNewClaim,
                accepted: async (id, queuedAt) =>
                {
                    var next = JsonConvert.SerializeObject(claim with { AcceptedId = id, SubmittedAt = claim.SubmittedAt ?? queuedAt, NativeQueuedAt = queuedAt });
                    try
                    {
                        // A sibling may have recorded the same acceptance; do not overwrite newer evidence.
                        if (!await MaintenancePersistence.FinishClaimAsync(db, key, stored!, next) && await ReadAsync() != next)
                            throw new RadarrSearchSubmissionUnknownException(previouslyHeld: !ownsNewClaim);
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException)
                    {
                        throw new RadarrSearchSubmissionUnknownException(previouslyHeld: !ownsNewClaim);
                    }
                    await ArrActivityTracking.RecordObservedCommandAsync(id, claim.SubmittedAt ?? queuedAt,
                        ConfigMutationGuard.DispatchedActionToken(ct), (claim.SubmittedAt ?? queuedAt) is long observedAt
                            ? new(claim.Marker, observedAt, "MoviesSearch", queuedAt) : null,
                        legacyRecovery: claim.SubmissionVersion != 1 || claim.SubmittedAt == null);
                    FinishAfterProgress(next);
                }, ct);
            if (!accepted && ownsNewClaim) await MaintenancePersistence.FinishClaimAsync(db, key, stored!, null);
            return accepted;
        }
        catch (MutationNotDispatchedException) when (ownsNewClaim)
        {
            await MaintenancePersistence.FinishClaimAsync(db, key, stored!, null);
            throw;
        }
    }
}

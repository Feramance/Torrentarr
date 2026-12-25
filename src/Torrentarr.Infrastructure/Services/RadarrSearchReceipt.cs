using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

// Radarr has finite command history, not an idempotency endpoint. Unproven absence cannot release a claim.
public static class RadarrSearchReceipt
{
    private const string Kind = "radarr-search";
    private const string MarkerPrefix = "Torrentarr/";
    public sealed record Hold(Guid Id, string Instance, int MovieId);

    private const string ExitedOwner = "exited";
    private static readonly string UnregisteredOwner = Guid.NewGuid().ToString("N");
    private static string CurrentOwner => TorrentCommandProcessOwner.Id ?? UnregisteredOwner;
    private static readonly ConcurrentDictionary<string, byte> ActiveMarkers = new(StringComparer.Ordinal);

    private sealed record Claim(string Marker, int? AcceptedId = null, long? SubmittedAt = null, string? ReplacementAction = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Owner = null);

    private sealed class ActiveClaim : IDisposable
    {
        public string Marker { get; } = RadarrClient.NewSearchReceipt();
        public ActiveClaim()
        {
            if (!ActiveMarkers.TryAdd(Marker, 0)) throw new InvalidOperationException("Duplicate local Radarr search marker.");
        }
        public void Dispose() => ActiveMarkers.TryRemove(Marker, out _);
    }

    private static bool ValidMarker(string? marker) => marker != null && marker.StartsWith(MarkerPrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(marker.AsSpan(MarkerPrefix.Length), "N", out var id) && id != Guid.Empty;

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

    // Ownerless V2 rows predate the liveness field. Drain existing processing before marking
    // their preparation abandoned; a worker cannot still be preparing a profile inside this barrier.
    public static Task<int> RecoverStartupPredispatchAsync(TorrentarrDbContext db, string configPath, string dataDirectory, CancellationToken ct = default)
        => ConfigMutationGuard.RunQueuedRenameAsync(configPath, async () =>
        {
            // A prior worker can have a different config path in this same data directory.
            // Its marker must be released before we can assume ownerless preparation stopped.
            try { await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(db, dataDirectory, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
            if (TorrentCommandProcessOwner.HasUnverifiedForeignOwner(dataDirectory)) return 0;
            return await SqliteWriteRetry.RunAsync(db, "recover predispatch Radarr searches",
                token => MarkPredispatchRecoverableAsync(db, null, token), ct);
        }, ct);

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
            Claim? claim;
            try { claim = JsonConvert.DeserializeObject<Claim>(row.Data); }
            catch (JsonException) { continue; }
            if (claim is not { AcceptedId: null, SubmittedAt: null } || claim.Owner != owner || !ValidMarker(claim.Marker)) continue;
            var next = JsonConvert.SerializeObject(claim with { Owner = ExitedOwner });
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
            if (claim is not { Marker: { } marker } || !ValidMarker(marker)) continue;
            var id = Guid.ParseExact(marker.AsSpan(MarkerPrefix.Length), "N");
            var scope = row.Key.AsSpan(0, row.Key.Length - Kind.Length - 1);
            var separator = scope.LastIndexOf('|');
            var colon = scope.LastIndexOf(':');
            if (separator <= 0 || colon <= separator || !int.TryParse(scope[(colon + 1)..], out var movieId) || movieId <= 0)
                continue;
            holds.Add((new Hold(id, row.Key[..separator], movieId), row.Key, row.Data, claim.AcceptedId.HasValue));
        }
        return holds;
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

    internal static Task<bool> HasAliasProfileAsync(TorrentarrDbContext db, string instance, string[] aliases,
        int[] movieIds, CancellationToken ct) =>
        aliases.Length < 2 || movieIds.Length == 0 ? Task.FromResult(false)
            : db.Movies.AnyAsync(movie => movie.ArrInstance != instance && aliases.Contains(movie.ArrInstance)
                && movie.OriginalProfileId != null && movieIds.Contains(movie.ArrId), ct);

    internal static async Task<bool> SubmitAsync(TorrentarrDbContext db, string instance, ArrInstanceConfig config,
        RadarrClient client, int movieId, CancellationToken ct)
    {
        var replacementAction = SonarrSearchHolds.RetryCompletion.Subject;
        var canonicalUri = CanonicalEndpoint(config.URI);
        var canonicalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalUri)));
        var currentKey = MaintenancePersistence.Key(instance, $"V2-{canonicalHash}:{movieId}", Kind);
        var key = currentKey;
        using var active = new ActiveClaim();
        var candidateClaim = new Claim(active.Marker, ReplacementAction: replacementAction, Owner: CurrentOwner);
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
            var legacy = await legacyRows.Select(row => new { row.Key, row.Data }).Take(2).ToListAsync(ct);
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
            && ValidMarker(claim.Marker) && (claim.Owner == ExitedOwner
                || claim.Owner == CurrentOwner && !ActiveMarkers.ContainsKey(claim.Marker)))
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

        if (claim.AcceptedId is { } knownId)
        {
            await ArrActivityTracking.RecordObservedCommandAsync(knownId, claim.SubmittedAt, ct);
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
            var accepted = await client.SearchMovieAsync(movieId, claim.Marker, reconcileOnly: !ownsNewClaim,
                accepted: async (id, queuedAt) =>
                {
                    var next = JsonConvert.SerializeObject(claim with { AcceptedId = id, SubmittedAt = claim.SubmittedAt ?? queuedAt });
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
                        ConfigMutationGuard.DispatchedActionToken(ct));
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

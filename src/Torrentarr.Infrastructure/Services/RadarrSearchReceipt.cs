using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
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

    private sealed record Claim(string Marker, int? AcceptedId = null, long? SubmittedAt = null);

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
            if (claim is not { Marker: { } marker }
                || !marker.StartsWith(MarkerPrefix, StringComparison.Ordinal)
                || !Guid.TryParseExact(marker.AsSpan(MarkerPrefix.Length), "N", out var id) || id == Guid.Empty)
                continue;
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

    internal static async Task<bool> SubmitAsync(TorrentarrDbContext db, string instance, ArrInstanceConfig config,
        RadarrClient client, int movieId, CancellationToken ct)
    {
        var rawUri = config.URI.TrimEnd('/');
        var canonicalUri = Uri.TryCreate(rawUri, UriKind.Absolute, out var uri)
            ? uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.UriEscaped).TrimEnd('/') : rawUri;
        var canonicalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalUri)));
        var key = MaintenancePersistence.Key(instance, $"V2-{canonicalHash}:{movieId}", Kind);
        async Task<string?> ReadAsync() => await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);

        var stored = await ReadAsync();
        var ownsNewClaim = false;
        if (stored == null)
        {
            // Previous keys stored only a case-sensitive URL hash; an unknown hash can't prove a distinct endpoint.
            var scope = instance.ToUpperInvariant() + "|";
            var suffix = $":{movieId}|{Kind}";
            var legacy = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(scope)
                && !row.Key.StartsWith(scope + "V2-") && row.Key.EndsWith(suffix))
                .Select(row => new { row.Key, row.Data }).Take(2).ToListAsync(ct);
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
            var candidate = JsonConvert.SerializeObject(new Claim(RadarrClient.NewSearchReceipt()));
            ownsNewClaim = await SqliteWriteRetry.RunAsync(db, "claim Radarr search",
                token => db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {candidate}) ON CONFLICT(Key) DO NOTHING", token), ct) == 1;
            stored = ownsNewClaim ? candidate : await ReadAsync();
        }

        Claim? claim;
        try { claim = stored == null ? null : JsonConvert.DeserializeObject<Claim>(stored); }
        catch (JsonException) { throw new RadarrSearchSubmissionUnknownException(previouslyHeld: true); }
        if (claim == null || string.IsNullOrEmpty(claim.Marker))
            throw new RadarrSearchSubmissionUnknownException(previouslyHeld: !ownsNewClaim);

        void FinishAfterProgress(string expected) =>
            ArrActivityTracking.CompleteSearchAfterProgress(() => MaintenancePersistence.FinishClaimAsync(db, key, expected, null));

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

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RestSharp;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

// Lidarr and Readarr don't have a verified exact command-recovery marker. Only the
// direct positive command ID is proof; an unmatched, interrupted POST stays held.
public static class OtherArrSearchReceipt
{
    internal const string Prefix = "OTHER-ARR-SEARCH|";
    private static readonly string[] PredispatchFields = ["Id", "Instance", "Command", "MediaId", "AcceptedId", "SubmittedAt", "ReplacementAction"];
    public sealed record Hold(Guid Id, string Instance, string Command, int MediaId, int? AcceptedId = null, long? SubmittedAt = null,
        string? ReplacementAction = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Owner = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        [property: Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)] long? NativeQueuedAt = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        [property: Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)] int? SubmissionVersion = null);

    internal static string EndpointHash(ArrInstanceConfig config) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RadarrSearchReceipt.CanonicalEndpoint(config.URI))));

    internal static string[] CommandsForType(string? type) => type?.ToLowerInvariant() switch
    {
        "lidarr" => ["AlbumSearch"],
        "readarr" => ["AuthorSearch", "BookSearch"],
        _ => []
    };

    private static bool IsPredispatch(string key, string raw, Hold? receipt)
    {
        if (receipt is not { AcceptedId: null, SubmittedAt: null, MediaId: > 0 } || receipt.Id == Guid.Empty
            || string.IsNullOrWhiteSpace(receipt.Instance) || receipt.Command is not ("AlbumSearch" or "AuthorSearch" or "BookSearch")
            || !key.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var body = key.AsSpan(Prefix.Length);
        var suffix = $"|{receipt.Command}|{receipt.MediaId}";
        return body.Length == 64 + suffix.Length && body[64..].SequenceEqual(suffix)
            && body[..64].ToString().All(Uri.IsHexDigit) && SearchPredispatchOwnership.HasExplicitProof(raw, PredispatchFields);
    }

    internal static bool IsBackupPredispatch(string key, string raw) => IsPredispatch(key, raw, Read(raw));

    internal static bool IsPredispatchForInstance(string key, string raw, string instance, string scope)
    {
        var receipt = Read(raw);
        // Renaming an instance does not authorize dispatch; the original process owner stays intact.
        return key.StartsWith(scope, StringComparison.Ordinal) && receipt != null
            && StringComparer.OrdinalIgnoreCase.Equals(receipt.Instance, instance) && IsPredispatch(key, raw, receipt);
    }

    internal static async Task<int> MarkPredispatchRecoverableAsync(TorrentarrDbContext db, string? owner, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return 0;
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(Prefix))
            .Select(row => new { row.Key, row.Data }).ToListAsync(ct);
        var changed = 0;
        foreach (var row in rows)
        {
            var receipt = Read(row.Data);
            if (receipt == null || receipt.Owner != owner || !IsPredispatch(row.Key, row.Data, receipt)) continue;
            var next = JsonSerializer.Serialize(receipt with { Owner = SearchPredispatchOwnership.ExitedOwner });
            changed += await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={row.Key} AND Data={row.Data}", ct);
        }
        return changed;
    }

    internal static async Task<bool> SubmitAsync(TorrentarrDbContext db, string instance, ArrInstanceConfig config,
        string command, int mediaId, Func<Task<RestResponse>> submit, CancellationToken ct)
    {
        if (mediaId <= 0) return false;
        var replacementAction = SonarrSearchHolds.RetryCompletion.Subject;
        var key = $"{Prefix}{EndpointHash(config)}|{command}|{mediaId}";
        using var active = new SearchPredispatchOwnership.ActiveClaim();
        var claim = new Hold(active.Id, instance, command, mediaId, ReplacementAction: replacementAction, Owner: SearchPredispatchOwnership.CurrentOwner, SubmissionVersion: 1);
        var data = JsonSerializer.Serialize(claim);
        var owns = await SqliteWriteRetry.RunAsync(db, "claim Arr search", token =>
            db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO NOTHING", token), ct) == 1;
        if (!owns)
        {
            var existing = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
                .Select(row => row.Data).SingleOrDefaultAsync(ct);
            var prior = Read(existing);
            if (prior == null || prior.Command != command || prior.MediaId != mediaId
                || prior.ReplacementAction != replacementAction || !StringComparer.OrdinalIgnoreCase.Equals(prior.Instance, instance))
                throw new OtherArrSearchHeldException(prior?.Id ?? Guid.Empty, previouslyHeld: true);
            if (prior.AcceptedId is > 0)
            {
                ArrActivityTracking.RecordSearchRecovery();
                await ArrActivityTracking.RecordObservedCommandAsync(prior.AcceptedId.Value, prior.SubmittedAt, ct,
                    prior.SubmittedAt is long previousAt ? new(prior.Id.ToString("N"), previousAt, prior.Command, prior.NativeQueuedAt) : null,
                    legacyRecovery: prior.SubmissionVersion != 1 || prior.SubmittedAt == null);
                ArrActivityTracking.CompleteSearchAfterProgress(() => MaintenancePersistence.RemoveAcceptedSearchReceiptAsync(db, key, existing!));
                return true;
            }
            // Preparation has to own a fresh marker before the first profile side effect.
            if (!IsPredispatch(key, existing!, prior) || !CommandsForType(config.Type).Contains(command, StringComparer.Ordinal)
                || !SearchPredispatchOwnership.CanTakeOver(prior.Id, prior.Owner)
                || !await MaintenancePersistence.FinishClaimAsync(db, key, existing!, data))
                throw new OtherArrSearchHeldException(prior.Id, previouslyHeld: true);
        }

        // A recovered acceptance is already proof. Only a new submission needs the
        // profile that would govern a fresh Arr command.
        bool prepared;
        try { prepared = await ArrActivityTracking.PrepareNewSearchAsync(); }
        catch
        {
            await MaintenancePersistence.FinishClaimAsync(db, key, data, null);
            throw;
        }
        if (!prepared)
        {
            await MaintenancePersistence.FinishClaimAsync(db, key, data, null);
            return false;
        }

        claim = claim with { SubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        var timedData = JsonSerializer.Serialize(claim);
        if (!await MaintenancePersistence.FinishClaimAsync(db, key, data, timedData))
            throw new OtherArrSearchHeldException(claim.Id, previouslyHeld: true);
        data = timedData;

        RestResponse response;
        try
        {
            using var submission = ArrActivityTracking.ForSubmission(claim.Id.ToString("N"), claim.SubmittedAt!.Value, command);
            response = await submit();
        }
        catch (MutationNotDispatchedException)
        {
            await MaintenancePersistence.FinishClaimAsync(db, key, data, null);
            throw;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new OtherArrSearchHeldException(claim.Id);
        }

        if ((int)response.StatusCode is 400 or 401 or 403 or 404 or 422)
        {
            await MaintenancePersistence.FinishClaimAsync(db, key, data, null);
            return false;
        }

        var commandId = ArrCommandReceipt.ReadId(response.Content) ?? 0;
        if (!response.IsSuccessful || commandId <= 0)
        {
            ct.ThrowIfCancellationRequested();
            throw new OtherArrSearchHeldException(claim.Id);
        }

        var queuedAt = ArrCommandReceipt.ReadQueuedAt(response.Content);
        var accepted = JsonSerializer.Serialize(claim with { AcceptedId = commandId, NativeQueuedAt = queuedAt });
        if (!await MaintenancePersistence.FinishClaimAsync(db, key, data, accepted))
            throw new OtherArrSearchHeldException(claim.Id);
        await ArrActivityTracking.RecordObservedCommandAsync(commandId, claim.SubmittedAt, ConfigMutationGuard.DispatchedActionToken(ct),
            new(claim.Id.ToString("N"), claim.SubmittedAt!.Value, command, queuedAt));
        ArrActivityTracking.CompleteSearchAfterProgress(() => MaintenancePersistence.RemoveAcceptedSearchReceiptAsync(db, key, accepted));
        return true;
    }

    private static Hold? Read(string? data)
    {
        try { return data == null ? null : JsonSerializer.Deserialize<Hold>(data); }
        catch (JsonException) { return null; }
    }

    internal static async Task<ArrActivityOperation[]> AcceptedIncarnationsAsync(TorrentarrDbContext db, ArrInstanceConfig config,
        IReadOnlyList<KeyValuePair<string, ArrInstanceConfig>> peers, int[] ids, CancellationToken ct)
    {
        if (config.Type is not ("lidarr" or "readarr") || ids.Length == 0) return [];
        var prefix = Prefix + EndpointHash(config) + "|";
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix))
            .Select(row => new { row.Key, row.Data }).ToListAsync(ct);
        return rows.Select(row => (row.Key, Claim: Read(row.Data)))
            .Where(item => item.Claim is { AcceptedId: > 0, MediaId: > 0 } claim && claim.Id != Guid.Empty
                && !string.IsNullOrWhiteSpace(claim.Instance)
                && CommandsForType(config.Type).Contains(claim.Command, StringComparer.Ordinal) && ids.Contains(claim.AcceptedId.Value)
                && item.Key == $"{prefix}{claim.Command}|{claim.MediaId}")
            .Select(item => item.Claim!)
            .Select(claim => new ArrActivityOperation
            {
                Instance = claim!.Instance,
                Type = config.Type,
                Server = ArrActivityTracking.ServerKey(peers.FirstOrDefault(pair => string.Equals(pair.Key, claim.Instance, StringComparison.OrdinalIgnoreCase)).Value ?? config),
                Kind = "search",
                CommandId = claim!.AcceptedId!.Value,
                SubmissionId = claim.Id.ToString("N"),
                SubmittedAt = claim.SubmittedAt ?? 0,
                CommandName = claim.Command,
                NativeQueuedAt = claim.NativeQueuedAt
            }).ToArray();
    }

    public static async Task<Hold[]> ListOfflineAsync(TorrentarrDbContext db) =>
        (await ReadOfflineAsync(db)).Select(row => row.Hold).ToArray();

    public static async Task<bool> ReleaseOfflineAsync(TorrentarrDbContext db, Guid id)
    {
        var matches = (await ReadOfflineAsync(db)).Where(row => row.Hold.Id == id).Take(2).ToArray();
        return matches is [var match] && await MaintenancePersistence.FinishClaimAsync(db, match.Key, match.Data, null);
    }

    private static async Task<(string Key, string Data, Hold Hold)[]> ReadOfflineAsync(TorrentarrDbContext db) =>
        (await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(Prefix))
            .Select(row => new { row.Key, row.Data }).ToListAsync())
        .Select(row => (row.Key, row.Data, Hold: Read(row.Data)))
        .Where(row => row.Hold is { AcceptedId: null } hold && hold.Id != Guid.Empty)
        .Select(row => (row.Key, row.Data, row.Hold!)).ToArray();
}

internal sealed class OtherArrSearchHeldException(Guid id, bool previouslyHeld = false) : IOException(
    "The Arr search may have been accepted. Automatic replay is held until the command is verified.")
{
    internal Guid Id { get; } = id;
    internal bool PreviouslyHeld { get; } = previouslyHeld;
}

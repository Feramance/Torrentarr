using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Private reviewed previews; a new host epoch cannot execute an old process's preview.</summary>
internal sealed class MaintenancePreviewStore(IServiceScopeFactory scopes, ILogger logger)
{
    private const string Prefix = "maintenance-preview:v1:";
    private readonly string _epoch = Guid.NewGuid().ToString("N");
    private sealed record StoredPlan(int Version, string Epoch, long ExpiresAtTicks, bool Consumed, string Payload, string Digest);
    internal sealed record ReadPlan(MaintenancePlan Plan, string Raw);

    private sealed class PrivateContractResolver : DefaultContractResolver
    {
        protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
        {
            var property = base.CreateProperty(member, memberSerialization);
            // These fields are deliberately hidden from the public preview/API. Include them only
            // in this private payload; never change the public serializer or TypeNameHandling.
            if (member.DeclaringType == typeof(MaintenancePlan) && member.Name == nameof(MaintenancePlan.InspectionCursors)
                || member.DeclaringType == typeof(MaintenanceAction) && member.Name is nameof(MaintenanceAction.ReviewedOrphanIdentity)
                    or nameof(MaintenanceAction.ReviewedRecycleFiles) or nameof(MaintenanceAction.ReviewedRecycleDirectories)
                    or nameof(MaintenanceAction.ReviewedTorrentTarget) or nameof(MaintenanceAction.ReviewedRecoveryEscalation)
                || member.DeclaringType == typeof(RecycleFileSnapshot) && member.Name == nameof(RecycleFileSnapshot.ReviewedIdentity))
                property.Ignored = false;
            return property;
        }
    }

    private static readonly JsonSerializerSettings PayloadSettings = new() { ContractResolver = new PrivateContractResolver(), TypeNameHandling = TypeNameHandling.None };
    private string Key(string planId) => Prefix + _epoch + ":" + planId;
    private static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal async Task SaveAsync(MaintenancePlan plan, CancellationToken ct)
    {
        if (plan.IsDraft || plan.Consumed || plan.HardlinkObservations.Count != 0)
            throw new InvalidOperationException("Only completed, unconsumed maintenance previews may be stored.");
        var payload = JsonConvert.SerializeObject(plan, PayloadSettings);
        var stored = new StoredPlan(1, _epoch, plan.ExpiresAt.UtcTicks, false, payload, Fingerprint(payload));
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.MaintenanceState.Add(new() { Key = Key(plan.PlanId), Data = JsonConvert.SerializeObject(stored) });
        await db.SaveChangesWithRetryAsync(logger, cancellationToken: ct);
    }

    internal async Task<ReadPlan?> ReadAsync(string planId, CancellationToken ct)
    {
        if (!Guid.TryParseExact(planId, "N", out _)) return null;
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var raw = await db.MaintenanceState.AsNoTracking().Where(row => row.Key == Key(planId)).Select(row => row.Data).SingleOrDefaultAsync(ct);
        if (raw == null) return null;
        try
        {
            if (JsonConvert.DeserializeObject<StoredPlan>(raw) is not { Version: 1 } stored || stored.Epoch != _epoch
                || stored.Payload == null || Fingerprint(stored.Payload) != stored.Digest
                || JsonConvert.DeserializeObject<MaintenancePlan>(stored.Payload, PayloadSettings) is not { } plan
                || plan.PlanId != planId || plan.ExpiresAt.UtcTicks != stored.ExpiresAtTicks)
                throw new InvalidDataException("Invalid saved maintenance preview.");
            plan.Consumed = stored.Consumed;
            return new(plan, raw);
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid saved maintenance preview.", ex); }
    }

    internal async Task<bool> ConsumeAsync(ReadPlan reviewed, CancellationToken ct)
    {
        if (reviewed.Plan.Consumed || reviewed.Plan.ExpiresAt <= DateTimeOffset.UtcNow) return false;
        var stored = JsonConvert.DeserializeObject<StoredPlan>(reviewed.Raw)! with { Consumed = true };
        var data = JsonConvert.SerializeObject(stored);
        var key = Key(reviewed.Plan.PlanId);
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        bool consumed;
        if (db.Database.IsSqlite())
            consumed = await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={reviewed.Raw}", ct) == 1;
        else
        {
            var row = await db.MaintenanceState.FindAsync([key], ct);
            consumed = row != null && row.Data == reviewed.Raw;
            if (consumed) { row!.Data = data; await db.SaveChangesAsync(ct); }
        }
        if (consumed) reviewed.Plan.Consumed = true;
        return consumed;
    }

    internal async Task PruneAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        if (db.Database.IsSqlite())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM torrentarr_maintenance_state WHERE substr(Key,1,length({Prefix}))={Prefix}
                AND (CASE WHEN json_valid(Data) THEN json_extract(Data,'$.Epoch') ELSE NULL END IS NOT {_epoch}
                    OR CASE WHEN json_valid(Data) THEN json_extract(Data,'$.Consumed') ELSE 1 END = 1
                    OR CASE WHEN json_valid(Data) THEN json_extract(Data,'$.ExpiresAtTicks') ELSE 0 END <= {now})
                """, ct);
            return;
        }
        var rows = await db.MaintenanceState.Where(row => row.Key.StartsWith(Prefix)).ToListAsync(ct);
        foreach (var row in rows)
        {
            try
            {
                if (JsonConvert.DeserializeObject<StoredPlan>(row.Data) is { } stored && stored.Epoch == _epoch
                    && !stored.Consumed && stored.ExpiresAtTicks > now) continue;
            }
            catch (JsonException) { }
            db.MaintenanceState.Remove(row);
        }
        await db.SaveChangesAsync(ct);
    }
}

using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Endpoints;

public sealed record ConfigurationRenameResult(string Status, bool ConfigReloaded, string ReloadType,
    string[] AffectedInstances, ConfigurationApplicationStatus Application);

public static class ConfigurationRenameEndpoints
{
    public static void MapConfigurationRenameEndpoints(this WebApplication app, string prefix)
    {
        app.MapGet(prefix + "/config/rename-jobs/latest", (BackgroundOperation<ConfigurationRenameResult> jobs) =>
            Results.Ok(jobs.Status));
        app.MapGet(prefix + "/config/rename-jobs/{id:guid}", (Guid id, BackgroundOperation<ConfigurationRenameResult> jobs) =>
            jobs.Status is { } job && job.Id == id ? Results.Ok(job) : Results.NotFound());
    }

    public static IResult Queue(ConfigurationLoader loader, TorrentarrConfig current, TorrentarrConfig updated,
        JObject renames, IServiceScopeFactory scopes, BackgroundOperation<ConfigurationRenameResult> jobs, string prefix)
    {
        var baseline = Snapshot(current);
        var candidate = Snapshot(updated);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ChangedValues(baseline, candidate).ToString() + renames.ToString())));
        var renameMap = renames.Properties().ToDictionary(p => p.Name, p => p.Value.ToString());
        var job = jobs.Submit(key, ct => ConfigMutationGuard.RunQueuedRenameAsync(loader.ConfigPath, async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var reloader = services.GetRequiredService<IConfigReloader>();
            var rebase = Rebase(baseline, candidate, Snapshot(current));
            var merged = rebase.ToObject<TorrentarrConfig>()!;
            TrackerRules.RenameReferences(current, merged, renames);
            FailedTorrentRouting.RenameReferences(current, merged, renames);
            var validation = reloader.Validate(merged);
            if (!validation.Ok) throw new BackgroundOperationException(validation.Error ?? "The renamed settings are invalid.");
            try
            {
                await InstanceRenamePersistence.SaveAsync(current, merged, renames, loader,
                    services.GetRequiredService<TorrentarrDbContext>(), loader.ConfigPath,
                    suspend: () => Task.CompletedTask, ct: ct, publish: () =>
                    {
                        if (!reloader.Apply(merged, renameMap))
                            throw new BackgroundOperationException("The rename was written but could not be published. Configuration recovery is required.");
                    });
            }
            catch (ArgumentException ex) { throw new BackgroundOperationException(ex.Message); }
            var application = reloader.GetStatus();
            return new ConfigurationRenameResult("ok", application.State == "applied", "live", renameMap.Values.ToArray(), application);
        }, ct));
        return job == null
            ? Results.Conflict(new { error = "Another instance rename is already queued or running." })
            : Results.Accepted(prefix + "/config/rename-jobs/" + job.Id, job);
    }

    // Compare effective canonical policies; an unrelated save may materialize implicit defaults.
    private static JObject Snapshot(TorrentarrConfig config)
        => JObject.FromObject(MaintenanceSimplificationMigration.Normalize(config));

    private static JObject ChangedValues(JObject baseline, JObject candidate)
    {
        var changed = new JObject();
        foreach (var name in baseline.Properties().Concat(candidate.Properties()).Select(property => property.Name).Distinct(StringComparer.Ordinal))
        {
            var original = baseline[name];
            var requested = candidate[name];
            if (JToken.DeepEquals(original, requested)) continue;
            changed[name] = original is JObject originalObject && requested is JObject requestedObject
                ? ChangedValues(originalObject, requestedObject)
                : requested?.DeepClone() ?? JValue.CreateNull();
        }
        return changed;
    }

    internal static JObject Rebase(JObject baseline, JObject candidate, JObject latest)
    {
        var merged = (JObject)latest.DeepClone();
        foreach (var name in baseline.Properties().Concat(candidate.Properties()).Select(property => property.Name).Distinct(StringComparer.Ordinal))
        {
            var original = baseline[name];
            var requested = candidate[name];
            if (JToken.DeepEquals(original, requested)) continue;

            var current = latest[name];
            if (original is JObject originalObject && requested is JObject requestedObject && current is JObject currentObject)
            {
                merged[name] = Rebase(originalObject, requestedObject, currentObject);
                continue;
            }

            if (!JToken.DeepEquals(current, original))
                throw new BackgroundOperationException("Settings involved in this rename changed while it was queued. Review the current settings and retry.");
            if (requested == null) merged.Property(name)?.Remove();
            else merged[name] = requested.DeepClone();
        }
        return merged;
    }
}

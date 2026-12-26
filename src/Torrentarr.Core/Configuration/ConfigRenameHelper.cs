using Newtonsoft.Json.Linq;

namespace Torrentarr.Core.Configuration;

public static class ConfigRenameHelper
{
    public static string? RenameScopeError(TorrentarrConfig config, string source, string destination)
    {
        var clients = config.GetAllTorrentClients();
        var sourceArr = config.ArrInstances.Keys.Contains(source, StringComparer.OrdinalIgnoreCase);
        var destinationArr = config.ArrInstances.Keys.Contains(destination, StringComparer.OrdinalIgnoreCase);
        var sourceClient = clients.ContainsKey(source);
        if (sourceArr && sourceClient || sourceClient && destinationArr || sourceArr && clients.ContainsKey(destination))
            return "The configuration rename is ambiguous across Arr and torrent client IDs.";
        if (sourceClient && (ConfigurationLoader.HasClientEnvironmentOverrides(source) || ConfigurationLoader.HasClientEnvironmentOverrides(destination)))
            return "Remove the torrent client environment overrides for both rename IDs and reload before renaming.";
        if (sourceArr && ConfigurationLoader.HasArrModeEnvironmentOverrides())
            return "Remove the Arr runtime mode environment overrides and reload before renaming.";
        return null;
    }

    // Resolve only actual secret fields after binding the candidate, regardless of the input shape.
    // Any rename must have passed the caller's full rename validation first.
    public static void PreserveRedactedSecrets(TorrentarrConfig current, TorrentarrConfig updated, JObject? validatedRenames = null)
    {
        updated.Settings.IssueAlertsSecretUrl = Preserve(updated.Settings.IssueAlertsSecretUrl, current.Settings.IssueAlertsSecretUrl);
        updated.WebUI.Token = Preserve(updated.WebUI.Token, current.WebUI.Token);
        if (updated.WebUI.OIDC is { } oidc)
            oidc.ClientSecret = Preserve(oidc.ClientSecret, current.WebUI.OIDC?.ClientSecret);
        // PasswordHash is independently protected by ValidatePasswordHashForConfigApiSave.
        foreach (var (id, client) in updated.TorrentClients)
        {
            var prior = FindPrior(current.TorrentClients, id);
            client.Password = Preserve(client.Password, prior?.Password);
            client.APIKey = Preserve(client.APIKey, prior?.APIKey);
        }
        foreach (var (id, arr) in updated.ArrInstances)
        {
            var prior = FindPrior(current.ArrInstances, id);
            arr.APIKey = Preserve(arr.APIKey, prior?.APIKey);
            if (arr.Search.Ombi is { } ombi)
                ombi.OmbiAPIKey = Preserve(ombi.OmbiAPIKey, prior?.Search.Ombi?.OmbiAPIKey);
            if (arr.Search.Overseerr is { } overseerr)
                overseerr.OverseerrAPIKey = Preserve(overseerr.OverseerrAPIKey, prior?.Search.Overseerr?.OverseerrAPIKey);
        }

        T? FindPrior<T>(Dictionary<string, T> existing, string id) where T : class
        {
            var source = validatedRenames?.Properties().SingleOrDefault(rename => string.Equals(rename.Value.Value<string>(), id, StringComparison.OrdinalIgnoreCase))?.Name ?? id;
            return existing.Where(pair => pair.Key.Equals(source, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Value).ToArray() is [var prior]
                ? prior : null;
        }

        static string Preserve(string supplied, string? prior) => supplied != "[redacted]" ? supplied
            : prior is not null and not "[redacted]" ? prior
            : throw new ArgumentException("A redacted credential requires an existing value in the same configuration scope. Supply a new value explicitly.");
    }

    public static void PreserveSecrets(TorrentarrConfig config, JObject changes, JObject? renames)
    {
        if (renames == null) return;
        foreach (var rename in renames.Properties())
        {
            var destination = rename.Value.Value<string>() ?? "";
            if (string.IsNullOrWhiteSpace(destination) || destination.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
                throw new ArgumentException("Invalid configuration rename.");
            if (RenameScopeError(config, rename.Name, destination) is { } scopeError)
                throw new ArgumentException(scopeError);
            object source;
            var prefix = destination;
            if (config.TorrentClients.TryGetValue(rename.Name, out var canonical)
                && !config.GetAllTorrentClients().ContainsKey(destination))
            {
                source = canonical;
                prefix = "TorrentClient." + destination;
            }
            else if (config.ArrInstances.TryGetValue(rename.Name, out var arr)
                && ArrSectionHelper.ArrTypeFromSectionName(destination) == ArrSectionHelper.ArrTypeFromSectionName(rename.Name)
                && !config.ArrInstances.Keys.Contains(destination, StringComparer.OrdinalIgnoreCase)) source = arr;
            else throw new ArgumentException("Invalid configuration rename.");

            var sourceObject = JObject.FromObject(source);
            Preserve(sourceObject, prefix);
        }

        void Preserve(JObject source, string prefix)
        {
            foreach (var property in source.Properties())
            {
                var path = prefix + "." + property.Name;
                var supplied = changes.GetValue(path, StringComparison.OrdinalIgnoreCase);
                for (var split = path.LastIndexOf('.'); supplied == null && split > 0; split = path.LastIndexOf('.', split - 1))
                {
                    var nestedValue = changes.GetValue(path[..split], StringComparison.OrdinalIgnoreCase);
                    foreach (var part in path[(split + 1)..].Split('.'))
                        nestedValue = (nestedValue as JObject)?.GetValue(part, StringComparison.OrdinalIgnoreCase);
                    supplied = nestedValue;
                }
                if (property.Name is "Password" or "APIKey" or "Token")
                {
                    if (supplied == null || supplied.Type == JTokenType.String && supplied.Value<string>() == "[redacted]")
                        changes[path] = property.Value.DeepClone();
                }
                else if (property.Value is JObject nested) Preserve(nested, path);
            }
        }
    }
}

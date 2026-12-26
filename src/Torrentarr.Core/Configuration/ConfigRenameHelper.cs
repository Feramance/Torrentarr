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

    public static bool SameEndpoint(string? requested, string? saved) =>
        Uri.TryCreate(requested, UriKind.Absolute, out var candidate)
        && Uri.TryCreate(saved, UriKind.Absolute, out var original)
        && string.Equals(candidate.AbsoluteUri.TrimEnd('/'), original.AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal);

    private static bool EndpointUnchanged(string? requested, string? saved) => requested == saved || SameEndpoint(requested, saved);

    private static string? ClientEndpoint(TorrentClientInstanceConfig client) => client.Host == null ? null
        : (client.Host.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || client.Host.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? client.Host : "http://" + client.Host) + ":" + client.Port;

    // Inherited credentials and omitted rename credentials must reach here as redacted markers,
    // so an explicit re-entry (even the same value) is distinguishable from silent reuse.
    public static void PreserveRedactedSecrets(TorrentarrConfig current, TorrentarrConfig updated, JObject? validatedRenames = null)
    {
        updated.Settings.IssueAlertsSecretUrl = Preserve(updated.Settings.IssueAlertsSecretUrl, current.Settings.IssueAlertsSecretUrl);
        updated.WebUI.Token = Preserve(updated.WebUI.Token, current.WebUI.Token);
        if (updated.WebUI.OIDC is { } oidc)
        {
            var prior = current.WebUI.OIDC;
            oidc.ClientSecret = Preserve(oidc.ClientSecret, prior?.ClientSecret, prior != null
                && EndpointUnchanged(oidc.Authority, prior.Authority) && oidc.ClientId == prior.ClientId);
        }
        // PasswordHash is independently protected by ValidatePasswordHashForConfigApiSave.
        foreach (var (id, client) in updated.TorrentClients)
        {
            var prior = FindPrior(current.TorrentClients, id);
            var sameEndpoint = prior != null && string.Equals(client.Type, prior.Type, StringComparison.OrdinalIgnoreCase)
                && EndpointUnchanged(ClientEndpoint(client), ClientEndpoint(prior)) && client.UserName == prior.UserName
                && client.AuthMode == prior.AuthMode && client.SkipTLSVerify == prior.SkipTLSVerify;
            if (prior != null && !sameEndpoint && ConfigurationLoader.HasClientConnectionEnvironmentOverrides(id))
                throw new ArgumentException("Remove torrent client connection environment overrides and reload before changing connection settings.");
            client.Password = Preserve(client.Password, prior?.Password, sameEndpoint);
            client.APIKey = Preserve(client.APIKey, prior?.APIKey, sameEndpoint);
        }
        foreach (var (id, arr) in updated.ArrInstances)
        {
            var prior = FindPrior(current.ArrInstances, id);
            arr.APIKey = Preserve(arr.APIKey, prior?.APIKey, prior != null
                && string.Equals(arr.Type, prior.Type, StringComparison.OrdinalIgnoreCase)
                && EndpointUnchanged(arr.URI, prior.URI) && arr.SkipTLSVerify == prior.SkipTLSVerify);
            if (arr.Search.Ombi is { } ombi)
            {
                var previous = prior?.Search.Ombi;
                ombi.OmbiAPIKey = Preserve(ombi.OmbiAPIKey, previous?.OmbiAPIKey, previous != null
                    && EndpointUnchanged(ombi.OmbiURI, previous.OmbiURI) && ombi.SkipTLSVerify == previous.SkipTLSVerify);
            }
            if (arr.Search.Overseerr is { } overseerr)
            {
                var previous = prior?.Search.Overseerr;
                overseerr.OverseerrAPIKey = Preserve(overseerr.OverseerrAPIKey, previous?.OverseerrAPIKey, previous != null
                    && EndpointUnchanged(overseerr.OverseerrURI, previous.OverseerrURI) && overseerr.SkipTLSVerify == previous.SkipTLSVerify);
            }
        }

        T? FindPrior<T>(Dictionary<string, T> existing, string id) where T : class
        {
            var source = validatedRenames?.Properties().SingleOrDefault(rename => string.Equals(rename.Value.Value<string>(), id, StringComparison.OrdinalIgnoreCase))?.Name ?? id;
            return existing.Where(pair => pair.Key.Equals(source, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Value).ToArray() is [var prior]
                ? prior : null;
        }

        static string Preserve(string supplied, string? prior, bool sameEndpoint = true)
        {
            if (supplied != "[redacted]") return supplied;
            if (prior is null or "[redacted]")
                throw new ArgumentException("A redacted credential requires an existing value in the same configuration scope. Supply a new value explicitly.");
            if (!sameEndpoint && prior is not ("" or "CHANGE_ME"))
                throw new ArgumentException("Enter the stored credentials again or clear them explicitly to save changed connection settings.");
            return prior;
        }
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
                    if (supplied == null)
                        changes[path] = property.Value.Type == JTokenType.String ? new JValue("[redacted]") : property.Value.DeepClone();
                }
                else if (property.Value is JObject nested) Preserve(nested, path);
            }
        }
    }
}

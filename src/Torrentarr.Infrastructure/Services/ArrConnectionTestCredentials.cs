using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Services;

public static class ArrConnectionTestCredentials
{
    public const string ChangedIdentity = "Enter the API key again to test changed connection settings.";

    public static string? Resolve(TorrentarrConfig config, string? instanceKey, string arrType,
        ref string? uri, ref string? apiKey, ref bool? skipTlsVerify)
    {
        if (string.IsNullOrEmpty(instanceKey) || !string.IsNullOrWhiteSpace(apiKey) && apiKey != "[redacted]") return null;
        if (!config.ArrInstances.TryGetValue(instanceKey, out var saved))
            return "Instance not found or missing URI/APIKey in config";

        var (savedType, savedUri, savedKey, savedSkipTls) = (saved.Type, saved.URI, saved.APIKey, saved.SkipTLSVerify);
        if (!string.Equals(arrType, savedType, StringComparison.OrdinalIgnoreCase)
            || uri != null && !SameEndpoint(uri, savedUri)
            || skipTlsVerify.HasValue && skipTlsVerify.Value != savedSkipTls)
            return ChangedIdentity;

        uri = savedUri;
        apiKey = savedKey;
        skipTlsVerify = savedSkipTls;
        return null;
    }

    private static bool SameEndpoint(string requested, string saved) =>
        Uri.TryCreate(requested, UriKind.Absolute, out var candidate)
        && Uri.TryCreate(saved, UriKind.Absolute, out var original)
        && string.Equals(candidate.AbsoluteUri.TrimEnd('/'), original.AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal);
}

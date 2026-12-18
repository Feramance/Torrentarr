using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Services;

// Qualified evidence only: legacy aggregate flags are never attributed to a provider.
internal sealed record RequestProviderEvidence(string Policy, bool LegacyPending,
    RequestProviderEvidence.Source? Ombi, RequestProviderEvidence.Source? Seerr)
{
    internal const string Kind = "request-provider-evidence";
    internal static string Key(string instance) => MaintenancePersistence.Key(instance, "", Kind);
    internal sealed record Item(int Id, int? Season = null, int? Episode = null);
    internal sealed record Source(string Identity, HashSet<Item> Items);
    internal static string Identity(ArrInstanceConfig arr, string provider, string endpoint, string key,
        bool approved, bool skipTls, bool is4K = false)
        => Fingerprint([arr.Type, arr.URI.TrimEnd('/'), provider, endpoint.TrimEnd('/'), key, approved, skipTls, is4K]);
    internal static string PolicyKey(string? ombi, string? seerr) => Fingerprint([ombi, seerr]);
    private static string Fingerprint(object?[] fields)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(fields))));
}

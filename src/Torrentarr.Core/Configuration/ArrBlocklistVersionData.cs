using System.Text.Json;

namespace Torrentarr.Core.Configuration;

internal static class ArrBlocklistVersionData
{
    private sealed record Profile(Dictionary<string, string> Versions, Dictionary<string, string> Options);
    private static readonly Lazy<Dictionary<string, Profile[]>> Profiles = new(() =>
    {
        using var stream = typeof(ArrBlocklistVersionData).Assembly.GetManifestResourceStream(
            "Torrentarr.Core.Configuration.ArrBlocklistVersions.generated.json")
            ?? throw new InvalidDataException("The Arr rejection source catalogue is missing.");
        return JsonSerializer.Deserialize<Dictionary<string, Profile[]>>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("The Arr rejection source catalogue is invalid.");
    });

    internal static IReadOnlyDictionary<string, string>? Find(string? arrType, string? version)
    {
        if (arrType == null || version == null
            || !Version.TryParse(version.Trim().TrimStart('v'), out var parsed)
            || parsed.Revision < 0
            || !Profiles.Value.TryGetValue(arrType.ToLowerInvariant(), out var profiles)) return null;
        return profiles.FirstOrDefault(profile => profile.Versions.ContainsKey(parsed.ToString()))?.Options;
    }
}

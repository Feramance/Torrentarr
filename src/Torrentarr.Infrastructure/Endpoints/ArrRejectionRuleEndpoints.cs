using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Endpoints;

public static class ArrRejectionRuleEndpoints
{
    public static void MapArrRejectionRuleEndpoints(this WebApplication app, string prefix) =>
        app.MapPost(prefix + "/arr/rejection-rules", async (ArrRejectionRuleRequest request, TorrentarrConfig config, CancellationToken ct) =>
            Results.Ok(await ReadAsync(request, config, ct)));

    private static ArrRejectionRulesResponse Unavailable(string message) => new(null, [], message);

    internal static async Task<ArrRejectionRulesResponse> ReadAsync(ArrRejectionRuleRequest request, TorrentarrConfig config, CancellationToken ct)
    {
        var kind = request.ArrType?.ToLowerInvariant();
        if (kind is not ("radarr" or "sonarr" or "lidarr" or "readarr"))
            return Unavailable("Select a supported Arr application.");
        var uri = request.Uri;
        var apiKey = request.ApiKey;
        var skipTls = request.SkipTlsVerify;
        if (ArrConnectionTestCredentials.Resolve(config, request.InstanceKey, kind, ref uri, ref apiKey, ref skipTls) is { } error)
            return Unavailable(error);
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey == "[redacted]"
            || !Uri.TryCreate(uri, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https")
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            return Unavailable("Enter a valid Arr URL and API key to verify its version.");

        // Read status afresh: a successful old version probe is not evidence that an upgraded instance still uses that wording.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = skipTls == true
                ? HttpClientHandler.DangerousAcceptAnyServerCertificateValidator : null
        })
        { MaxResponseContentBufferSize = 1024 * 1024 };
        var baseUrl = endpoint.AbsoluteUri.TrimEnd('/');
        var api = kind is "sonarr" or "radarr" ? "v3" : "v1";
        try
        {
            http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
            using var initial = await http.GetAsync($"{baseUrl}/api/{api}/system/status", timeout.Token);
            SystemInfo? status;
            if (kind == "sonarr" && initial.StatusCode == HttpStatusCode.NotFound)
            {
                api = "v5";
                using var alternate = await http.GetAsync($"{baseUrl}/api/{api}/system/status", timeout.Token);
                alternate.EnsureSuccessStatusCode();
                status = await alternate.Content.ReadFromJsonAsync<SystemInfo>(cancellationToken: timeout.Token);
            }
            else
            {
                initial.EnsureSuccessStatusCode();
                status = await initial.Content.ReadFromJsonAsync<SystemInfo>(cancellationToken: timeout.Token);
            }
            if (status == null || string.IsNullOrWhiteSpace(status.Version) || !Version.TryParse(status.Version.Trim().TrimStart('v'), out _))
                return Unavailable("Arr returned no verified application version.");
            if (!string.IsNullOrWhiteSpace(status.AppName))
            {
                if (!kind.Equals(status.AppName, StringComparison.OrdinalIgnoreCase))
                    return Unavailable("The connected application does not match the configured Arr type.");
            }
            else if (kind == "radarr" && api == "v3")
            {
                // Radarr v3 status omits AppName, and its route table can fail to serialize.
                // A positive tmdbId uses Radarr's exact local lookup (not AllMovies); require an empty result for a synthetic high ID.
                using var lookup = await http.GetAsync($"{baseUrl}/api/v3/movie?tmdbId=2147483647", timeout.Token);
                lookup.EnsureSuccessStatusCode();
                using var body = await JsonDocument.ParseAsync(await lookup.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
                if (body.RootElement.ValueKind != JsonValueKind.Array || body.RootElement.GetArrayLength() != 0)
                    return Unavailable("The connected application type could not be verified.");
            }
            else
            {
                using var routes = await http.GetAsync($"{baseUrl}/api/{api}/system/routes", timeout.Token);
                routes.EnsureSuccessStatusCode();
                using var body = await JsonDocument.ParseAsync(await routes.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
                if (!HasApplicationRoute(body.RootElement, kind, api))
                    return Unavailable("The connected application type could not be verified.");
            }

            var options = ArrBlocklistRules.OptionsForVersion(kind, status.Version)
                .Select(rule => new ArrRejectionRuleChoice(rule.id, rule.label)).ToArray();
            return new(status.Version, options, options.Length == 0 ? "No rejection wording has been verified for this Arr version." : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or FormatException or InvalidOperationException)
        {
            // Never disclose a URL, key, response body or exception text from an external integration.
            return Unavailable("Couldn't verify the Arr version. Existing selections are preserved.");
        }
    }

    internal static bool HasApplicationRoute(JsonElement element, string kind, string api)
    {
        var resource = kind switch { "radarr" => "movie", "sonarr" => "series", "lidarr" => "artist", "readarr" => "author", _ => null };
        if (resource == null) return false;
        var expected = $"/api/{api}/{resource}";
        bool IsPath(string? value) => value != null && (value.TrimEnd('/').Equals(expected, StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(expected + "/{", StringComparison.OrdinalIgnoreCase));
        bool Contains(JsonElement node) => node.ValueKind switch
        {
            JsonValueKind.Array => node.EnumerateArray().Any(Contains),
            JsonValueKind.Object => node.EnumerateObject().Any(property =>
                (property.Name.Equals("path", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String
                    && IsPath(property.Value.GetString())) || Contains(property.Value)),
            _ => false
        };
        return Contains(element);
    }
}

public sealed record ArrRejectionRuleRequest(string? ArrType, string? Uri, string? ApiKey, string? InstanceKey = null, bool? SkipTlsVerify = null);
public sealed record ArrRejectionRuleChoice(string Id, string Label);
public sealed record ArrRejectionRulesResponse(string? Version, IReadOnlyList<ArrRejectionRuleChoice> Options, string? Message);

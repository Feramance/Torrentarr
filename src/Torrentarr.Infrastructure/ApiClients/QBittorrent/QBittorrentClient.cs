using Torrentarr.Core.Models;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Core.Services;
using System.Net;
using System.Collections.Concurrent;

namespace Torrentarr.Infrastructure.ApiClients.QBittorrent;

/// <summary>
/// qBittorrent WebUI API client using RestSharp
/// </summary>
public class QBittorrentClient : ITorrentClient, IDisposable
{
    private readonly RestClient _client;
    private readonly string _host;
    private readonly int _port;
    private readonly string _username;
    private readonly string _password;
    private readonly string? _apiKey;
    private bool UsesBypass => _apiKey == null && _username.Length == 0 && _password.Length == 0;
    private string? _cookie;
    private Version? _version;
    private DateTimeOffset _versionAt;
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    private readonly SemaphoreSlim _versionGate = new(1, 1);

    public TorrentClientIdentity Identity { get; }
    internal string TagLockEndpoint { get; }
    private static string BaseUrl(string host, int port)
        => host.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || host.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? $"{host}:{port}" : $"http://{host}:{port}";
    internal static string CanonicalEndpoint(string host, int port)
        => new Uri(BaseUrl(host, port)).GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
    public TorrentClientCapabilities Capabilities => TorrentClientCapabilities.QBittorrent;
    public string? LastConnectionFailure { get; private set; }
    public TorrentClientConnectionFailureKind LastConnectionFailureKind { get; private set; }

    /// <summary>Set when <see cref="LoginAsync"/> returns false; excludes response bodies and cookie values.</summary>
    public string? LastLoginFailure { get; private set; }

    public QBittorrentClient(string host, int port, string username, string password, bool skipTlsVerify = false, string instanceId = "qBit", string? apiKey = null)
    {
        Identity = new TorrentClientIdentity(instanceId, "qbittorrent");
        _host = host;
        _port = port;
        _username = username;
        _password = password;
        _apiKey = apiKey;

        // Host may already include a protocol prefix (e.g. "http://192.168.0.240")
        // Avoid double-prefix like "http://http://..."
        var baseUrl = BaseUrl(host, port);
        TagLockEndpoint = CanonicalEndpoint(host, port);
        var options = TlsSkipHelper.CreateRestOptions(baseUrl, skipTlsVerify);
        // Never allow an HTTP redirect to replay a mutation against another endpoint.
        options.FollowRedirects = false;
        _client = new RestClient(options);
        if (apiKey != null) _client.AddDefaultHeader("Authorization", $"Bearer {apiKey}");
    }

    public void Dispose() => _client.Dispose();

    private async Task<RestResponse> ExecuteAsync(RestRequest request, CancellationToken ct, bool recordHistory = true)
    {
        using var scope = Serilog.Context.LogContext.PushProperty("ClientInstance", Identity.InstanceId);
        return recordHistory
            ? await Torrentarr.Infrastructure.Services.WorkerHistory.ExecuteAsync(request,
                () => HttpRetryHelper.ExecuteQBitAsync(_client, request, ct), Identity.InstanceId, ct)
            : await HttpRetryHelper.ExecuteQBitAsync(_client, request, ct);
    }

    private Task<RestResponse> ExecuteAuthenticatedAsync(RestRequest request, CancellationToken ct) =>
        Torrentarr.Infrastructure.Services.WorkerHistory.ExecuteAsync(request, async () =>
        {
            var response = await ExecuteAsync(request, ct, recordHistory: false);
            if (_apiKey == null && !UsesBypass && response.StatusCode == HttpStatusCode.Forbidden
                && response.ResponseStatus is ResponseStatus.Completed or ResponseStatus.Error)
            {
                var read = HttpRetryHelper.IsRead(request);
                try
                {
                    if (await LoginAsync(ct) && read)
                    {
                        Serilog.Log.Debug("qBittorrent session renewed for {ClientInstance}; retrying {Method} {Route}", Identity.InstanceId, request.Method, request.Resource.Split('?', '#')[0]);
                        request.AddOrUpdateHeader("Cookie", _cookie!);
                        response = await ExecuteAsync(request, ct, recordHistory: false);
                    }
                }
                catch (Exception ex) when (!read)
                {
                    // The initial POST was explicitly refused; a failed refresh must not change its outcome.
                    Serilog.Log.Warning("qBittorrent session refresh after a refused mutation failed for {ClientInstance}: {Error}",
                        Identity.InstanceId, DiagnosticText.Error(ex));
                }
                if (!read)
                {
                    // A renewed session is not permission to replay against a possibly re-added torrent.
                    // Preserve the refusal; the next caller must revalidate current target evidence.
                    if (ResponseFailure.Diagnose(response, "qBittorrent", request.Resource) is { } refusal)
                        FailureObservation.Record(refusal);
                }
            }
            return response;
        }, Identity.InstanceId, ct);

    private async Task<Version?> DetectVersionAsync(CancellationToken ct)
    {
        await _versionGate.WaitAsync(ct);
        try
        {
            if (_version != null && Clock.GetUtcNow() - _versionAt < TimeSpan.FromMinutes(30)) return _version;
            try
            {
                var text = (await GetVersionAsync(ct)).Trim();
                var detectedVersion = ParseExactVersion(text);
                if (detectedVersion == null)
                {
                    var match = System.Text.RegularExpressions.Regex.Match(text,
                        @"^[vV]?(\d+\.\d+(?:\.\d+)?)(?:[-+].*|(?:alpha|beta|rc)\d*)?$",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (!match.Success || !Version.TryParse(match.Groups[1].Value, out detectedVersion))
                        throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "version probe", "malformed-response"));
                }
                _version = detectedVersion;
                _versionAt = Clock.GetUtcNow();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Serilog.Log.Warning("qBittorrent [{Instance}] version detection failed ({ErrorType}); using the last known version when still within its fallback window",
                    Identity.InstanceId, ex.GetType().Name);
            }
            ct.ThrowIfCancellationRequested();
            return Clock.GetUtcNow() - _versionAt < TimeSpan.FromHours(1) ? _version : null;
        }
        finally { _versionGate.Release(); }
    }

    private async Task<bool> ExecuteMutationAsync(RestRequest request, string? hash, CancellationToken ct, bool observeFailure = false)
    {
        var response = await ExecuteAuthenticatedAsync(request, ct);
        if (response.IsSuccessful) return true;
        if (!ResponseFailure.IsExplicitMutationRefusal(response)) ConfigMutationGuard.DispatchedActionToken(ct).ThrowIfCancellationRequested();
        var diagnosis = ResponseFailure.Diagnose(response, "qBittorrent", request.Resource)!;
        if (observeFailure) FailureObservation.Record(diagnosis);
        Serilog.Log.Warning("qBittorrent [{Instance}] {Operation} unsuccessful for {Hash}: {Summary}; cause={Cause}; HTTP {Status}, {ResponseStatus}",
            Identity.InstanceId, request.Resource, hash, diagnosis.Summary, diagnosis.Cause, (int)response.StatusCode, response.ResponseStatus);
        return false;
    }

    private static List<T> ReadInventoryList<T>(RestResponse response)
    {
        if (!response.IsSuccessful)
            throw new DependencyHttpException(ResponseFailure.Diagnose(response, "qBittorrent", "inventory")!, response.ErrorException);
        try
        {
            return JsonConvert.DeserializeObject<List<T>>(response.Content ?? "")
                ?? throw new JsonSerializationException("Missing inventory array.");
        }
        catch (JsonException)
        {
            throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "inventory", "malformed-response"));
        }
    }

    private static readonly DefaultJsonNameTable NativeFieldNames = CreateNativeFieldNames();

    private static DefaultJsonNameTable CreateNativeFieldNames()
    {
        var names = new DefaultJsonNameTable();
        // Schema names only, seeded once and never extended with response data.
        foreach (var type in new[] { typeof(TorrentInfo), typeof(TorrentFile), typeof(TorrentTracker), typeof(TorrentProperties), typeof(TorrentClientCategory) })
            foreach (var property in type.GetProperties())
                if (Attribute.GetCustomAttribute(property, typeof(JsonPropertyAttribute)) is JsonPropertyAttribute { PropertyName: { } name })
                    names.Add(name);
        return names;
    }

    private static JsonTextReader StrictReader(string? content) => new(new StringReader(content ?? ""))
    {
        DateParseHandling = DateParseHandling.None,
        PropertyNameTable = NativeFieldNames
    };

    private static JToken ReadStrictJson(string? content)
    {
        using var reader = StrictReader(content);
        var json = JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read()) throw new JsonSerializationException("Unexpected trailing response content.");
        return json;
    }

    private static bool HasAmbiguousFields(JObject row) => row.Properties().Select(p => p.Name)
        .Distinct(StringComparer.OrdinalIgnoreCase).Count() != row.Count;

    private static JObject[] ReadStrictInventoryRows(RestResponse response)
    {
        if (!response.IsSuccessful)
            throw new DependencyHttpException(ResponseFailure.Diagnose(response, "qBittorrent", "inventory")!, response.ErrorException);
        if (response.Content != null) response.RawBytes = null;
        if (ReadStrictJson(response.Content) is not JArray rows)
            throw new JsonSerializationException("Invalid inventory rows.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validated = new JObject[rows.Count];
        for (var index = 0; index < rows.Count; index++)
        {
            if (rows[index] is not JObject item) throw new JsonSerializationException("Invalid inventory rows.");
            names.Clear();
            foreach (var property in item.Properties())
                if (!names.Add(property.Name)) throw new JsonSerializationException("Invalid inventory rows.");
            validated[index] = item;
        }
        return validated;
    }

    private static bool IsIntegerInRange(JToken? token, long min, long max) =>
        token is JValue { Type: JTokenType.Integer, Value: long number } && number >= min && number <= max;

    private async Task<Version?> ReadExactVersionAsync(CancellationToken ct)
    {
        // Legacy wire layouts require a fresh exact version, not the cached mutation compatibility version.
        var text = await GetVersionAsync(ct);
        ct.ThrowIfCancellationRequested();
        return ParseExactVersion(text);
    }

    internal static Version? ParseExactVersion(string? text)
    {
        text = text?.Trim();
        if (text == null) return null;
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        // The signed 4.1.9.1 hotfix is a real stock four-component release.
        return Version.TryParse(text, out var version) && version.Build >= 0
            && (version.Revision < 0 || version == new Version(4, 1, 9, 1)) ? version : null;
    }

    private static bool IsPseudoTracker(JObject row) =>
        row["url"]?.Value<string>() is "** [DHT] **" or "** [PeX] **" or "** [LSD] **";

    private async Task<List<TorrentTracker>> ReadTrackerInventoryAsync(RestResponse response, CancellationToken ct,
        Func<Task<RestResponse>> readAgain, Version? verifiedLegacy = null)
    {
        try
        {
            var rows = ReadStrictInventoryRows(response);
            if (rows.Any(row => row["url"]?.Type != JTokenType.String
                || string.IsNullOrWhiteSpace(row["url"]!.Value<string>()) || row["msg"]?.Type != JTokenType.String
                || !IsPseudoTracker(row) && (!Uri.TryCreate(row["url"]!.Value<string>(), UriKind.Absolute, out var url)
                    || string.IsNullOrEmpty(url.Host))))
                throw new JsonSerializationException("Invalid tracker identity or message evidence.");

            // 4.1.0–4.1.4 emits only real trackers, no tier and translated status strings.
            // Retain the identity and message but never promote a localized status to healthy or terminal.
            if (rows.Length > 0 && rows.All(row => !IsPseudoTracker(row)
                && row["status"]?.Type == JTokenType.String
                && row.Property("tier", StringComparison.OrdinalIgnoreCase) == null))
            {
                var version = verifiedLegacy ?? await ReadExactVersionAsync(ct);
                if (version == null || version < new Version(4, 1, 0) || version > new Version(4, 1, 4))
                    throw new JsonSerializationException("Unverified legacy tracker layout.");
                if (verifiedLegacy == null) return await ReadTrackerInventoryAsync(await readAgain(), ct, readAgain, version);
                foreach (var row in rows) { row["tier"] = 0; row["status"] = -1; }
            }
            else
            {
                foreach (var row in rows)
                {
                    if (IsPseudoTracker(row))
                    {
                        if (!(IsIntegerInRange(row["status"], 0, 0) || IsIntegerInRange(row["status"], 2, 2))
                            || !(IsIntegerInRange(row["tier"], -1, -1) || row["tier"]?.Type == JTokenType.String && row["tier"]!.Value<string>() == ""))
                            throw new JsonSerializationException("Invalid pseudo-tracker status or tier evidence.");
                    }
                    else if (!IsIntegerInRange(row["status"], 1, 6) || !IsIntegerInRange(row["tier"], 0, int.MaxValue))
                        throw new JsonSerializationException("Invalid tracker status or tier evidence.");
                }

                var pseudo = rows.Where(IsPseudoTracker).ToArray();
                if (pseudo.Any(row => row["tier"]!.Type == JTokenType.String))
                {
                    if (pseudo.Any(row => row["tier"]!.Type != JTokenType.String))
                        throw new JsonSerializationException("Unverified legacy pseudo-tracker layout.");
                    var version = verifiedLegacy ?? await ReadExactVersionAsync(ct);
                    if (version == null || version < new Version(4, 1, 5) || version > new Version(4, 3, 9))
                        throw new JsonSerializationException("Unverified legacy pseudo-tracker layout.");
                    if (verifiedLegacy == null) return await ReadTrackerInventoryAsync(await readAgain(), ct, readAgain, version);
                    foreach (var row in pseudo) row["tier"] = -1;
                }
            }

            var trackers = rows.Select(row => row.ToObject<TorrentTracker>()!).ToList();
            // The same announce URL can be present in different native tiers; conflicting evidence is ambiguous.
            if (trackers.GroupBy(tracker => tracker.Url, StringComparer.Ordinal).Any(group =>
                group.Select(tracker => (tracker.Status, tracker.Msg)).Distinct().Skip(1).Any()))
                throw new JsonSerializationException("Conflicting tracker evidence.");
            return trackers;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "read torrent trackers", "malformed-response"));
        }
    }

    private async Task<List<TorrentFile>> ReadFileInventoryAsync(RestResponse response, CancellationToken ct,
        Func<Task<RestResponse>> readAgain, Version? verifiedLegacy = null)
    {
        try
        {
            var rows = ReadStrictInventoryRows(response);
            if (rows.Any(row => row["name"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(row["name"]!.Value<string>())
                || !IsIntegerInRange(row["size"], 0, long.MaxValue) || !IsIntegerInRange(row["priority"], 0, 7)
                || row["progress"]?.Type is not (JTokenType.Integer or JTokenType.Float)
                || row["progress"]!.Value<double>() is not (>= 0 and <= 1)
                || row.Property("is_seed", StringComparison.OrdinalIgnoreCase) is { } seed
                    && (seed.Name != "is_seed" || seed.Value.Type != JTokenType.Boolean)))
                throw new JsonSerializationException("Invalid file evidence.");

            // 4.1.0–4.3.4 returns the unfiltered file array in native index order without the index field.
            if (rows.Length > 0 && rows.All(row => row.Property("index", StringComparison.OrdinalIgnoreCase) == null))
            {
                var version = verifiedLegacy ?? await ReadExactVersionAsync(ct);
                if (version == null || version < new Version(4, 1, 0) || version > new Version(4, 3, 4))
                    throw new JsonSerializationException("Unverified legacy file layout.");
                if (verifiedLegacy == null) return await ReadFileInventoryAsync(await readAgain(), ct, readAgain, version);
                for (var index = 0; index < rows.Length; index++) rows[index]["index"] = index;
            }
            else if (rows.Any(row => !IsIntegerInRange(row["index"], 0, rows.Length - 1))
                || rows.Select(row => row["index"]!.Value<int>()).Distinct().Count() != rows.Length)
                throw new JsonSerializationException("Invalid or duplicated file indices.");

            return rows.Select(row => row.ToObject<TorrentFile>()!).ToList();
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "read torrent files", "malformed-response"));
        }
    }

    private static bool IsNumberInRange(JToken? value, double min, double max)
        => value?.Type is JTokenType.Integer or JTokenType.Float && value.Value<double>() >= min && value.Value<double>() <= max;

    private static bool IsNativeRatioLimit(JToken? value, bool allowDefault)
        => allowDefault && IsNumberInRange(value, -2, -2)
            || IsNumberInRange(value, -1, -1) || IsNumberInRange(value, 0, double.MaxValue);

    private static bool IsShareLimitAction(JToken? value, bool allowDefault)
        => value?.Type == JTokenType.String && (value.Value<string>() is "Stop" or "Remove" or "RemoveWithContent" or "EnableSuperSeeding"
            || allowDefault && value.Value<string>() == "Default");

    private static bool IsShareLimitMode(JToken? value, bool allowDefault)
        => value?.Type == JTokenType.String && (value.Value<string>() is "MatchAny" or "MatchAll"
            || allowDefault && value.Value<string>() == "Default");

    private static bool OptionalEvidence(JObject row, string name, Func<JToken, bool> valid)
    {
        var property = row.Property(name, StringComparison.OrdinalIgnoreCase);
        if (property == null) return true;
        if (property.Name != name) return false;
        if (property.Value.Type != JTokenType.Null) return valid(property.Value);
        // Nullable observations must survive both omitted values and explicit JSON null.
        property.Remove();
        return true;
    }

    private static readonly string[] OptionalByteObservations = ["dlspeed", "upspeed", "downloaded", "uploaded", "amount_left"];
    private static readonly string[] OptionalPeerObservations = ["num_complete", "num_seeds", "num_leechs"];
    private static readonly string[] OptionalRatioLimits = ["ratio_limit", "max_ratio"];
    private static readonly string[] OptionalTimeLimits = ["seeding_time_limit", "inactive_seeding_time_limit", "max_seeding_time", "max_inactive_seeding_time"];

    private static bool OptionalEvidenceGroup(JObject row, string[] fields, Func<JToken, bool> valid)
    {
        foreach (var field in fields)
            if (!OptionalEvidence(row, field, valid)) return false;
        return true;
    }

    private static void ValidateTorrentInventoryRow(JObject item)
    {
        // Stock inventories always include the identity and action-defining scalar values.
        // Never let a missing/coerced progress or ratio manufacture HnR clearance.
        if (item["hash"]?.Type != JTokenType.String || item["category"]?.Type != JTokenType.String
            || item["tags"]?.Type != JTokenType.String || item["super_seeding"]?.Type != JTokenType.Boolean
            || item["name"]?.Type != JTokenType.String || item["save_path"]?.Type != JTokenType.String
            || item["state"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(item["state"]!.Value<string>())
            || !IsNumberInRange(item["progress"], 0, 1)
            || !(IsNumberInRange(item["ratio"], 0, double.MaxValue) || IsNumberInRange(item["ratio"], -1, -1))
            || !IsIntegerInRange(item["added_on"], 1, long.MaxValue)
            || !IsIntegerInRange(item["completion_on"], -1, long.MaxValue)
            || !IsIntegerInRange(item["last_activity"], long.MinValue, long.MaxValue)
            || !IsIntegerInRange(item["time_active"], 0, long.MaxValue)
            || !IsIntegerInRange(item["eta"], -1, long.MaxValue)
            || !IsIntegerInRange(item["size"], 0, long.MaxValue)
            || !IsIntegerInRange(item["total_size"], -1, long.MaxValue)
            || !OptionalEvidence(item, "private", v => v.Type == JTokenType.Boolean)
            || !OptionalEvidence(item, "has_metadata", v => v.Type == JTokenType.Boolean)
            || !OptionalEvidence(item, "content_path", v => v.Type == JTokenType.String)
            || !OptionalEvidence(item, "download_path", v => v.Type == JTokenType.String)
            || !OptionalEvidence(item, "auto_tmm", v => v.Type == JTokenType.Boolean)
            || !OptionalEvidence(item, "availability", v => IsNumberInRange(v, -1, -1) || IsNumberInRange(v, 0, double.MaxValue))
            || !OptionalEvidenceGroup(item, OptionalByteObservations, v => IsIntegerInRange(v, 0, long.MaxValue))
            || !OptionalEvidenceGroup(item, OptionalPeerObservations, v => IsIntegerInRange(v, -1, int.MaxValue))
            || !OptionalEvidenceGroup(item, OptionalRatioLimits, v => IsNumberInRange(v, -2, -2) || IsNumberInRange(v, -1, -1) || IsNumberInRange(v, 0, double.MaxValue))
            || !OptionalEvidenceGroup(item, OptionalTimeLimits, v => IsIntegerInRange(v, -2, long.MaxValue))
            || !OptionalEvidence(item, "share_limit_action", v => IsShareLimitAction(v, allowDefault: true))
            || !OptionalEvidence(item, "share_limits_mode", v => IsShareLimitMode(v, allowDefault: true)))
            throw new JsonSerializationException("Missing or invalid torrent action evidence.");
        // Native seeding time is mandatory from 4.3.4; only verified older releases may omit it.
        if (item.Property("seeding_time", StringComparison.OrdinalIgnoreCase) is { } time
            && (time.Name != "seeding_time" || !IsIntegerInRange(time.Value, 0, long.MaxValue)))
            throw new JsonSerializationException("Invalid native seeding time.");
    }

    // The usual modern inventory can be validated one row at a time: do not keep both the
    // full JSON graph and the native records. Uncertain legacy layouts fall back to the
    // original whole-response validation and exact-version refresh.
    private static List<TorrentInfo>? TryReadModernInventory(string content, CancellationToken ct)
    {
        if (content.Length < 64 * 1024 || JsonConvert.DefaultSettings != null) return null;
        try
        {
            using var reader = StrictReader(content);
            do { if (!reader.Read()) return null; } while (reader.TokenType == JsonToken.Comment);
            if (reader.TokenType != JsonToken.StartArray) return null;
            var settings = new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
            var serializer = JsonSerializer.CreateDefault();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inventory = new List<TorrentInfo>();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.TokenType == JsonToken.Comment) continue;
                if (reader.TokenType == JsonToken.EndArray) return reader.Read() ? null : inventory;
                if (reader.TokenType != JsonToken.StartObject) return null;
                var row = JObject.Load(reader, settings);
                names.Clear();
                foreach (var property in row.Properties())
                    if (!names.Add(property.Name) || property.Name.StartsWith('$')) return null;
                // Inspect original field presence before optional nulls are removed during validation.
                if (row["seeding_time"] == null || row["ratio_limit"] != null && row["seeding_time_limit"] != null
                    && row.Property("inactive_seeding_time_limit", StringComparison.OrdinalIgnoreCase) == null
                    && row.Property("max_inactive_seeding_time", StringComparison.OrdinalIgnoreCase) == null) return null;
                ValidateTorrentInventoryRow(row);
                var torrent = row.ToObject<TorrentInfo>(serializer);
                if (torrent?.Hash is not { Length: 40 or 64 } hash || !hash.All(Uri.IsHexDigit) || !hashes.Add(hash)) return null;
                inventory.Add(torrent);
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            // Preserve the original parser's failure/version-retry ordering for unusual evidence.
            return null;
        }
    }

    private async Task<(List<TorrentInfo> Torrents, Version? VerifiedVersion, bool VersionChecked)> ReadTorrentInventoryAsync(
        RestResponse response, CancellationToken ct, Func<Task<RestResponse>> readAgain,
        Version? verifiedVersion = null, bool versionChecked = false)
    {
        try
        {
            if (response.IsSuccessful && response.Content is { } content)
            {
                response.RawBytes = null; // The decoded GET response is sufficient for validation.
                if (verifiedVersion == null && !versionChecked && TryReadModernInventory(content, ct) is { } modern)
                    return (modern, null, false);
            }
            var rows = ReadStrictInventoryRows(response);
            var possiblyLegacyContent = rows.Where(row => row.Property("content_path", StringComparison.OrdinalIgnoreCase) == null
                && row.Property("download_path", StringComparison.OrdinalIgnoreCase) == null).ToHashSet();
            var possiblyLegacyInactive = rows.Where(row => row["ratio_limit"] != null && row["seeding_time_limit"] != null
                && row.Property("inactive_seeding_time_limit", StringComparison.OrdinalIgnoreCase) == null
                && row.Property("max_inactive_seeding_time", StringComparison.OrdinalIgnoreCase) == null).ToHashSet();
            foreach (var item in rows) ValidateTorrentInventoryRow(item);
            var missingSeedingTime = rows.Any(row => row["seeding_time"] == null);
            if (verifiedVersion == null && !versionChecked && (missingSeedingTime || possiblyLegacyInactive.Count > 0))
            {
                try { verifiedVersion = await ReadExactVersionAsync(ct); }
                catch (HttpRequestException) when (!missingSeedingTime) { /* Optional native fields remain unknown. */ }
                if (missingSeedingTime && (verifiedVersion == null || verifiedVersion < new Version(4, 1, 0) || verifiedVersion > new Version(4, 3, 3)))
                    throw new JsonSerializationException("Unverified missing native seeding time.");
                // The exact version request can outlast the first inventory's identity/state evidence.
                return await ReadTorrentInventoryAsync(await readAgain(), ct, readAgain, verifiedVersion, versionChecked: true);
            }
            if (missingSeedingTime)
            {
                if (verifiedVersion == null || verifiedVersion < new Version(4, 1, 0) || verifiedVersion > new Version(4, 3, 3))
                    throw new JsonSerializationException("Unverified missing native seeding time.");
                foreach (var row in rows.Where(row => row["seeding_time"] == null))
                {
                    row["seeding_time"] = -1;
                    // Older Qt toTime_t() represents an invalid completion date as an unsigned -1.
                    if (row["completion_on"]!.Value<long>() == uint.MaxValue) row["completion_on"] = -1;
                }
            }
            var legacyInactive = verifiedVersion != null && verifiedVersion >= new Version(4, 1, 0) && verifiedVersion < new Version(4, 6);
            // Stock Web API 2.6.1 (qBittorrent 4.3.1) introduced content_path.
            var legacyContent = verifiedVersion != null && verifiedVersion >= new Version(4, 1, 0) && verifiedVersion < new Version(4, 3, 1);
            var inventory = rows.Select(row =>
            {
                var torrent = row.ToObject<TorrentInfo>()!;
                torrent.HasVerifiedNoInactiveSeedingTimeLimit = legacyInactive && possiblyLegacyInactive.Contains(row);
                torrent.HasVerifiedNoContentPath = legacyContent && possiblyLegacyContent.Contains(row);
                return torrent;
            }).ToList();
            if (inventory.Any(t => t.Hash is not { Length: 40 or 64 } hash || !hash.All(Uri.IsHexDigit))
                || inventory.Select(t => t.Hash).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inventory.Count)
                throw new JsonSerializationException("Invalid or duplicated torrent identity.");
            return (inventory, verifiedVersion, versionChecked || verifiedVersion != null);
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "inventory", "malformed-response"));
        }
    }

    /// <summary>
    /// Authenticate with qBittorrent.
    /// Compatible with qBittorrent 4.x/5.1 (<c>200</c> + <c>Ok.</c> + <c>SID</c>) and
    /// 5.2+ (<c>204</c> empty body + <c>QBT_SID_{port}</c>).
    /// </summary>
    public async Task<bool> LoginAsync(CancellationToken ct = default)
    {
        LastLoginFailure = null;
        LastConnectionFailure = null;
        LastConnectionFailureKind = TorrentClientConnectionFailureKind.Unknown;
        if (_apiKey != null) return await VerifyApiKeyAsync(ct);
        if (UsesBypass)
        {
            var probe = await ExecuteAsync(new RestRequest("/api/v2/app/version"), ct);
            ct.ThrowIfCancellationRequested();
            if (probe.IsSuccessful && IsVersionText(probe.Content?.Trim())) return true;
            LastConnectionFailureKind = TorrentClientConnectionFailureKind.Transient;
            LastLoginFailure = LastConnectionFailure =
                $"Could not verify client-configured authentication bypass (HTTP {(int)probe.StatusCode}; {probe.ResponseStatus}).";
            return false;
        }
        var request = new RestRequest("/api/v2/auth/login", Method.Post);
        request.AddParameter("username", _username);
        request.AddParameter("password", _password);

        var response = await ExecuteAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        var cookies = ExtractLoginCookies(response);

        if (QBittorrentLoginParser.TryAccept(
                (int)response.StatusCode,
                response.Content,
                cookies,
                out var cookieHeader,
                out var failureReason))
        {
            _cookie = cookieHeader;
            return true;
        }

        LastLoginFailure = $"HTTP {(int)response.StatusCode} {response.StatusCode}; {failureReason}";
        LastConnectionFailureKind = response.StatusCode == HttpStatusCode.Unauthorized
            || (response.StatusCode == HttpStatusCode.OK
                && string.Equals(response.Content?.Trim(), "Fails.", StringComparison.OrdinalIgnoreCase))
            ? TorrentClientConnectionFailureKind.AuthenticationRejected
            : TorrentClientConnectionFailureKind.Transient;
        var transport = response.ErrorException == null ? response.ResponseStatus.ToString() : DiagnosticText.Error(response.ErrorException);
        LastConnectionFailure = $"Login endpoint=/api/v2/auth/login; HTTP {(int)response.StatusCode} {response.StatusCode}; failure={LastConnectionFailureKind}; {failureReason}; transport={transport}";
        return false;
    }

    private async Task<bool> VerifyApiKeyAsync(CancellationToken ct)
    {
        var response = await ExecuteAsync(new RestRequest("/api/v2/app/webapiVersion"), ct);
        ct.ThrowIfCancellationRequested();
        var status = response.StatusCode;
        if (response.IsSuccessful && Version.TryParse(response.Content?.Trim(), out var version)
            && version >= new Version(2, 14, 1)) return true;

        LastConnectionFailureKind = status == HttpStatusCode.Unauthorized
            ? TorrentClientConnectionFailureKind.AuthenticationRejected
            : TorrentClientConnectionFailureKind.Transient;
        LastLoginFailure = LastConnectionFailure = status switch
        {
            HttpStatusCode.Unauthorized => "qBittorrent rejected the API key. Check whether it was rotated.",
            HttpStatusCode.Forbidden => "qBittorrent denied API-key access (HTTP 403). Verify the key and that the server supports API keys (qBittorrent 5.2+).",
            HttpStatusCode.OK or HttpStatusCode.NotFound => "API-key support was not confirmed. Verify the qBittorrent endpoint and WebAPI version (2.14.1+).",
            0 => $"Unable to reach qBittorrent ({response.ResponseStatus}).",
            _ => $"qBittorrent API-key verification failed (HTTP {(int)status})."
        };
        return false;
    }

    private static List<QBittorrentLoginCookie> ExtractLoginCookies(RestResponse response)
    {
        var cookies = new List<QBittorrentLoginCookie>();
        if (response.Cookies != null)
        {
            foreach (var cookie in response.Cookies.OfType<System.Net.Cookie>())
            {
                if (!string.IsNullOrEmpty(cookie.Name))
                    cookies.Add(new QBittorrentLoginCookie(cookie.Name, cookie.Value ?? ""));
            }
        }

        if (cookies.Count == 0 && response.Headers != null)
        {
            foreach (var header in response.Headers)
            {
                if (!string.Equals(header.Name, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    continue;
                var raw = header.Value?.ToString();
                if (string.IsNullOrEmpty(raw))
                    continue;
                var firstPart = raw.Split(';', 2)[0];
                var eq = firstPart.IndexOf('=');
                if (eq <= 0)
                    continue;
                cookies.Add(new QBittorrentLoginCookie(
                    firstPart[..eq].Trim(),
                    firstPart[(eq + 1)..].Trim()));
            }
        }

        return cookies;
    }

    /// <summary>
    /// Get application version
    /// </summary>
    public async Task<string> GetVersionAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v2/app/version", Method.Get);
        AddAuthCookie(request);

        var response = await ExecuteAuthenticatedAsync(request, ct);
        if (!response.IsSuccessful)
            throw new DependencyHttpException(ResponseFailure.Diagnose(response, "qBittorrent", "version probe")!, response.ErrorException);
        var version = response.Content ?? "";
        if (_apiKey == null) return version;
        version = version.Trim();
        if (!IsVersionText(version))
            throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "version probe", "malformed-response"));
        return version;
    }

    private static bool IsVersionText(string? text) => text != null && System.Text.RegularExpressions.Regex.IsMatch(text,
        @"^[vV]?\d+\.\d+(?:\.\d+)?(?:[-+][a-zA-Z0-9.+-]+|(?:alpha|beta|rc)\d*)?$");

    /// <summary>
    /// Get all torrents
    /// </summary>
    public virtual Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null, CancellationToken cancellationToken = default)
        => GetTorrentInventoryAsync(category, sort, cancellationToken);

    private async Task<List<TorrentInfo>> GetTorrentInventoryAsync(string? category, string? sort, CancellationToken cancellationToken, Version? verifiedVersion = null)
    {
        async Task<RestResponse> ReadAsync()
        {
            var request = new RestRequest("/api/v2/torrents/info", Method.Get);
            AddAuthCookie(request);
            if (!string.IsNullOrEmpty(category)) request.AddQueryParameter("category", category);
            if (!string.IsNullOrEmpty(sort)) request.AddQueryParameter("sort", sort);
            var response = await ExecuteAuthenticatedAsync(request, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return response;
        }
        var inventory = (await ReadTorrentInventoryAsync(await ReadAsync(), cancellationToken, ReadAsync, verifiedVersion)).Torrents;
        if (!CategoryRoutingHelper.InventoryMatchesCategoryScope(category, inventory))
            throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "category inventory", "malformed-response"));
        return inventory;
    }

    public virtual Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
        => GetTorrentForVersionAsync(hash, ct);

    private async Task<TorrentInfo?> GetTorrentForVersionAsync(string hash, CancellationToken ct, Version? verifiedVersion = null)
    {
        if (hash.Length is not (40 or 64) || !hash.All(Uri.IsHexDigit))
            throw new ArgumentException("Expected a torrent info hash.", nameof(hash));
        async Task<RestResponse> ReadAsync()
        {
            var request = new RestRequest("/api/v2/torrents/info", Method.Get).AddQueryParameter("hashes", hash);
            AddAuthCookie(request);
            var response = await ExecuteAuthenticatedAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            return response;
        }
        var (inventory, exactVersion, versionChecked) = await ReadTorrentInventoryAsync(await ReadAsync(), ct, ReadAsync, verifiedVersion);
        if (inventory.Count == 0) return null;
        if (inventory.Count == 1 && string.Equals(inventory[0].Hash, hash, StringComparison.OrdinalIgnoreCase))
            return inventory[0];
        // 4.1.0 ignores the hashes filter; 4.1.1 introduced it. Reuse an exact
        // layout proof if already observed, then fetch the explicitly unfiltered inventory.
        if (!versionChecked) exactVersion = await ReadExactVersionAsync(ct);
        if (exactVersion == new Version(4, 1, 0))
            return (await GetTorrentInventoryAsync(null, null, ct, exactVersion)).SingleOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
        throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "read torrent by hash", "malformed-response"));
    }

    /// <summary>
    /// Add torrent from URL
    /// </summary>
    public async Task<bool> AddTorrentAsync(string url, string? category = null, string? savePath = null, CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v2/torrents/add", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("urls", url);
        if (!string.IsNullOrEmpty(category))
            request.AddParameter("category", category);
        if (!string.IsNullOrEmpty(savePath))
            request.AddParameter("savepath", savePath);

        var response = await ExecuteAuthenticatedAsync(request, ct);
        if (response.IsSuccessful)
        {
            if (response.Content == "Ok.") return true;
            throw new HttpRequestException("Remote torrent addition outcome is uncertain.");
        }
        if (!ResponseFailure.IsExplicitMutationRefusal(response)) ConfigMutationGuard.DispatchedActionToken(ct).ThrowIfCancellationRequested();
        return false;
    }

    /// <summary>
    /// Delete torrents
    /// </summary>
    public async Task<bool> DeleteTorrentsAsync(List<string> hashes, bool deleteFiles = false, CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v2/torrents/delete", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", string.Join("|", hashes));
        request.AddParameter("deleteFiles", deleteFiles.ToString().ToLower());

        return await ExecuteConfirmedMutationOnceAsync(request, "removal", ct);
    }

    private async Task<bool> ExecuteConfirmedMutationOnceAsync(RestRequest request, string operation, CancellationToken ct)
    {
        // A retry could hide whether an earlier mutation reached the server.
        using var scope = Serilog.Context.LogContext.PushProperty("ClientInstance", Identity.InstanceId);
        var response = await Torrentarr.Infrastructure.Services.WorkerHistory.ExecuteAsync(request,
            () => HttpRetryHelper.ExecuteQBitOnceAsync(_client, request, ct), Identity.InstanceId, ct);
        if (response.IsSuccessful) return true;
        if (ResponseFailure.IsExplicitMutationRefusal(response)) return false;
        ConfigMutationGuard.DispatchedActionToken(ct).ThrowIfCancellationRequested();
        throw new HttpRequestException($"Remote {operation} outcome is uncertain (HTTP {(int)response.StatusCode}).",
            response.ErrorException, response.StatusCode);
    }

    /// <summary>Pause torrents.</summary>
    public async Task<bool> PauseTorrentsAsync(List<string> hashes, CancellationToken ct = default)
        => await (await PrepareRunningMutationAsync(hashes, false, ct))();

    /// <summary>Resume torrents.</summary>
    public async Task<bool> ResumeTorrentsAsync(List<string> hashes, CancellationToken ct = default)
        => await (await PrepareRunningMutationAsync(hashes, true, ct))();

    // Resolve the native route before the caller's final torrent authorization, not after it.
    internal async Task<Func<Task<bool>>> PrepareRunningMutationAsync(List<string> hashes, bool run, CancellationToken ct)
    {
        var targets = string.Join("|", hashes);
        var dispatch = await PrepareRunningSelectionAsync(run, ct);
        return () => dispatch(targets);
    }

    internal async Task<Func<string, Task<bool>>> PrepareRunningSelectionAsync(bool run, CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        var action = version?.Major >= 5 ? (run ? "start" : "stop") : (run ? "resume" : "pause");
        return targets =>
        {
            var request = new RestRequest($"/api/v2/torrents/{action}", Method.Post);
            AddAuthCookie(request);
            request.AddParameter("hashes", targets);
            return ExecuteMutationAsync(request, targets, ct, observeFailure: true);
        };
    }

    /// <summary>
    /// Pause a single torrent
    /// </summary>
    public async Task<bool> PauseTorrentAsync(string hash, CancellationToken ct = default)
    {
        return await PauseTorrentsAsync(new List<string> { hash }, ct);
    }

    /// <summary>
    /// Resume a single torrent
    /// </summary>
    public async Task<bool> ResumeTorrentAsync(string hash, CancellationToken ct = default)
    {
        return await ResumeTorrentsAsync(new List<string> { hash }, ct);
    }

    /// <summary>
    /// Set torrent category
    /// </summary>
    public async Task<bool> SetCategoryAsync(List<string> hashes, string category, CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v2/torrents/setCategory", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", string.Join("|", hashes));
        request.AddParameter("category", category);

        return await ExecuteMutationAsync(request, null, ct);
    }

    /// <summary>
    /// Get all categories
    /// </summary>
    public async Task<Dictionary<string, CategoryInfo>> GetCategoriesAsync(CancellationToken ct = default)
    {
        async Task<RestResponse> ReadAsync()
        {
            var request = new RestRequest("/api/v2/torrents/categories", Method.Get);
            AddAuthCookie(request);
            var response = await ExecuteAuthenticatedAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            return response;
        }
        return await ReadCategoriesAsync(await ReadAsync(), ct, ReadAsync);
    }

    private async Task<Dictionary<string, CategoryInfo>> ReadCategoriesAsync(RestResponse response, CancellationToken ct,
        Func<Task<RestResponse>> readAgain, Version? legacy = null)
    {
        if (!response.IsSuccessful)
            throw new DependencyHttpException(ResponseFailure.Diagnose(response, "qBittorrent", "categories")!, response.ErrorException);
        try
        {
            if (ReadStrictJson(response.Content) is not JObject categories)
                throw new JsonSerializationException("Invalid category inventory.");
            var result = new Dictionary<string, CategoryInfo>(StringComparer.Ordinal);
            foreach (var property in categories.Properties())
            {
                if (property.Value is not JObject row || HasAmbiguousFields(row)
                    || row["name"]?.Type != JTokenType.String || row["name"]!.Value<string>() != property.Name
                    || row["savePath"]?.Type != JTokenType.String)
                    throw new JsonSerializationException("Invalid category identity.");
                var names = new[] { "ratio_limit", "seeding_time_limit", "inactive_seeding_time_limit", "share_limit_action", "share_limits_mode" };
                if (names.All(name => row.Property(name, StringComparison.OrdinalIgnoreCase) == null))
                {
                    var version = legacy ?? await ReadExactVersionAsync(ct);
                    if (version == null || version < new Version(4, 1, 0) || version >= new Version(5, 2))
                        throw new JsonSerializationException("Unverified category share limits.");
                    if (legacy == null) return await ReadCategoriesAsync(await readAgain(), ct, readAgain, version);
                    // Before 5.2 categories had no native share limits.
                    result.Add(property.Name, new CategoryInfo
                    {
                        Name = property.Name,
                        SavePath = row["savePath"]!.Value<string>()!,
                        RatioLimit = -2,
                        SeedingTimeLimit = -2,
                        InactiveSeedingTimeLimit = -2,
                        ShareLimitsMode = "Default",
                        ShareLimitAction = "Default"
                    });
                    continue;
                }

                if (row.Property("share_limits_mode", StringComparison.OrdinalIgnoreCase) == null)
                {
                    var version = legacy ?? await ReadExactVersionAsync(ct);
                    if (version == null || version < new Version(5, 2) || version >= new Version(5, 3))
                        throw new JsonSerializationException("Unverified category mode.");
                    if (legacy == null) return await ReadCategoriesAsync(await readAgain(), ct, readAgain, version);
                    row["share_limits_mode"] = "Default";
                }
                if (!IsNativeRatioLimit(row["ratio_limit"], true)
                    || !IsIntegerInRange(row["seeding_time_limit"], -2, int.MaxValue)
                    || !IsIntegerInRange(row["inactive_seeding_time_limit"], -2, int.MaxValue)
                    || !IsShareLimitAction(row["share_limit_action"], true) || !IsShareLimitMode(row["share_limits_mode"], true))
                    throw new JsonSerializationException("Invalid category share limits.");
                result.Add(property.Name, row.ToObject<CategoryInfo>()!);
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "categories", "malformed-response"));
        }
    }

    /// <summary>
    /// Add tags to torrents
    /// </summary>
    public Task<bool> AddTagsAsync(List<string> hashes, List<string> tags, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/addTags", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", string.Join("|", hashes));
        request.AddParameter("tags", string.Join(",", tags));

        return ExecuteMutationAsync(request, null, ct, observeFailure: true);
    }

    /// <summary>
    /// Remove tags from torrents
    /// </summary>
    public Task<bool> RemoveTagsAsync(List<string> hashes, List<string> tags, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/removeTags", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", string.Join("|", hashes));
        request.AddParameter("tags", string.Join(",", tags));

        return ExecuteMutationAsync(request, null, ct);
    }

    /// <summary>
    /// Create tags in qBittorrent
    /// </summary>
    public Task<bool> CreateTagsAsync(List<string> tags, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/createTags", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("tags", string.Join(",", tags));

        return ExecuteMutationAsync(request, null, ct);
    }

    public Task<bool> DeleteTagsAsync(List<string> tags, CancellationToken ct = default)
    {
        if (tags.Count == 0) return Task.FromResult(true);
        var request = new RestRequest("api/v2/torrents/deleteTags", Method.Post);
        AddAuthCookie(request);
        request.AddParameter("tags", string.Join(",", tags));
        return ExecuteMutationAsync(request, null, ct);
    }

    /// <summary>Get the tag inventory. An unavailable inventory is an error.</summary>
    public async Task<List<string>> GetTagsAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/tags", Method.Get);
        AddAuthCookie(request);
        var response = await ExecuteAuthenticatedAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        return ReadInventoryList<string>(response);
    }

    private static readonly AsyncLocal<TrackerReadPass?> CurrentTrackerReadPass = new();

    internal sealed class TrackerReadPass : IDisposable
    {
        private readonly TrackerReadPass? _previous = CurrentTrackerReadPass.Value;
        private readonly ConcurrentDictionary<string, byte> _timedOutClients = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _reportedTimeouts = new(StringComparer.OrdinalIgnoreCase);

        internal TrackerReadPass() => CurrentTrackerReadPass.Value = this;

        internal bool IsDeferred(string clientId) => _timedOutClients.ContainsKey(clientId);
        internal void Defer(string clientId) => _timedOutClients.TryAdd(clientId, 0);
        internal bool TryReportTimeout(string clientId) => _reportedTimeouts.TryAdd(clientId, 0);

        public void Dispose() => CurrentTrackerReadPass.Value = _previous;
    }

    /// <summary>
    /// Get torrent trackers using one budget across retries and any session renewal.
    /// </summary>
    public async Task<List<TorrentTracker>> GetTorrentTrackersAsync(string hash, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var pass = CurrentTrackerReadPass.Value;
        if (pass?.IsDeferred(Identity.InstanceId) == true)
            throw TrackerReadTimeout("deferred after an earlier tracker deadline in this scan");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20), Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        async Task<RestResponse> ReadAsync()
        {
            var request = new RestRequest("api/v2/torrents/trackers", Method.Get);
            AddAuthCookie(request);
            request.AddQueryParameter("hash", hash);
            var response = await ExecuteAuthenticatedAsync(request, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return response;
        }
        try
        {
            return await ReadTrackerInventoryAsync(await ReadAsync(), linked.Token, ReadAsync);
        }
        catch (Exception ex) when (ex is OperationCanceledException ||
            ex is MutationNotDispatchedException && linked.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            if (!deadline.IsCancellationRequested) throw;
            pass?.Defer(Identity.InstanceId);
            throw TrackerReadTimeout("tracker read deadline expired");
        }
    }

    internal static bool IsTrackerReadTimeout(Exception error, bool duringPassOnly = false) =>
        (!duringPassOnly || CurrentTrackerReadPass.Value != null) &&
        error is IFailureDiagnostic { Diagnosis: { Operation: "read torrent trackers", Cause: "timeout" } };

    // Processing and its follow-on maintenance share one failure result for this pass.
    internal static bool IsRepeatTrackerReadTimeout(string clientId, Exception error) =>
        CurrentTrackerReadPass.Value is { } pass && IsTrackerReadTimeout(error) && !pass.TryReportTimeout(clientId);

    private static DependencyHttpException TrackerReadTimeout(string transport) =>
        new(FailureDiagnostics.Create("qBittorrent", "read torrent trackers", "timeout", transport: transport));

    /// <summary>
    /// Get torrent properties
    /// </summary>
    public async Task<TorrentProperties?> GetTorrentPropertiesAsync(string hash, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/properties", Method.Get);
        AddAuthCookie(request);
        request.AddQueryParameter("hash", hash);

        var response = await ExecuteAuthenticatedAsync(request, ct);
        ct.ThrowIfCancellationRequested();

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            try
            {
                if (ReadStrictJson(response.Content) is not JObject json || HasAmbiguousFields(json))
                    throw new JsonSerializationException("Invalid torrent properties.");
                // Do not mistake a differently cased canonical field for legacy absence.
                foreach (var field in new[] { "private", "is_private", "has_metadata", "piece_size", "pieces_num", "addition_date", "seeding_time" })
                    if (json.Property(field, StringComparison.OrdinalIgnoreCase) is { } property && property.Name != field)
                        throw new JsonSerializationException("Invalid torrent privacy property casing.");
                // Canonical privacy can be explicitly null; never replace it with a deprecated
                // false default. On legacy servers piece metadata proves that is_private is known.
                var metadata = json["has_metadata"];
                var metadataKnown = metadata != null
                    ? metadata.Type == JTokenType.Boolean && metadata.Value<bool>()
                    : json["piece_size"] is { Type: JTokenType.Integer } pieceSize && pieceSize.Value<long>() > 0
                        && json["pieces_num"] is { Type: JTokenType.Integer } pieces && pieces.Value<long>() >= 0;
                var canonical = json.Property("private");
                var privacy = canonical != null ? canonical.Value : json["is_private"];
                bool? isPrivate = privacy?.Type == JTokenType.Boolean
                    && (canonical != null ? metadata == null || metadataKnown : metadataKnown)
                    ? privacy.Value<bool>() : null;
                json.Remove("is_private");
                // Unknown/malformed native counters cannot become a coerced zero or a false identity.
                var addition = IsIntegerInRange(json["addition_date"], 1, long.MaxValue) ? json["addition_date"]!.Value<long>() : 0;
                var seedTime = IsIntegerInRange(json["seeding_time"], 0, long.MaxValue) ? json["seeding_time"]!.Value<long>() : -1;
                json.Remove("addition_date");
                json.Remove("seeding_time");
                var properties = json.ToObject<TorrentProperties>()!;
                properties.IsPrivate = isPrivate;
                properties.AdditionDate = addition;
                properties.SeedingTime = seedTime;
                return properties;
            }
            catch (Exception ex) when (ex is JsonException or OverflowException)
            {
                throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "read torrent properties", "malformed-response"));
            }
        }

        return null;
    }

    private const int MaxPieceResponseBytes = 8_000_000;

    private sealed class BoundedPieceResponse(CancellationToken deadline) : RestSharp.Interceptors.Interceptor
    {
        public override async ValueTask AfterHttpRequest(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            try { await response.Content.LoadIntoBufferAsync(MaxPieceResponseBytes, deadline); }
            catch { response.Dispose(); throw; }
        }
    }

    public async Task<TorrentPieceEvidence?> GetTorrentPieceEvidenceAsync(string hash, CancellationToken ct = default)
    {
        // shortcut: defer very large piece vectors rather than retain unbounded native response data.
        const int maxPieces = 100_000;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        async Task<JToken?> ReadAsync(string operation)
        {
            var request = new RestRequest("api/v2/torrents/" + operation, Method.Get);
            AddAuthCookie(request);
            request.AddQueryParameter("hash", hash);
            request.CompletionOption = HttpCompletionOption.ResponseHeadersRead;
            request.Interceptors = [new BoundedPieceResponse(linked.Token)];
            var response = await ExecuteAuthenticatedAsync(request, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!response.IsSuccessful || response.Content is not { Length: > 0 and <= MaxPieceResponseBytes } content) return null;
            return ReadStrictJson(content);
        }

        static string? ReadHash(JToken? value, int length) => value?.Type == JTokenType.String
            && value.Value<string>() is { } text && text.Length == length && text.All(Uri.IsHexDigit)
            && text.Any(c => c != '0') ? text.ToLowerInvariant() : null;

        (string V1, string? V2, long Added, long Size, long Total, int Count)? ReadIdentity(JToken? value)
        {
            if (value is not JObject json || HasAmbiguousFields(json)
                || json["has_metadata"]?.Type != JTokenType.Boolean || json["has_metadata"]!.Value<bool>() != true
                || ReadHash(json["hash"], hash.Length) is not { } native || !native.Equals(hash, StringComparison.OrdinalIgnoreCase)
                || ReadHash(json["infohash_v1"], 40) is not { } v1
                || !IsIntegerInRange(json["addition_date"], 1, long.MaxValue)
                || !IsIntegerInRange(json["piece_size"], 1, long.MaxValue)
                || !IsIntegerInRange(json["total_size"], 1, long.MaxValue)
                || !IsIntegerInRange(json["pieces_num"], 1, maxPieces)) return null;
            var v2 = ReadHash(json["infohash_v2"], 64);
            if (json["infohash_v2"] is { Type: not JTokenType.Null } v2Value
                && (v2Value.Type != JTokenType.String || !string.IsNullOrEmpty(v2Value.Value<string>()) && v2 == null)) return null;
            if (native != v1 && native != v2) return null; // No truncated-hash inference.
            var size = json["piece_size"]!.Value<long>();
            var total = json["total_size"]!.Value<long>();
            var count = json["pieces_num"]!.Value<int>();
            return 1 + (total - 1) / size == count ? (v1, v2, json["addition_date"]!.Value<long>(), size, total, count) : null;
        }

        try
        {
            if (hash.Length is not (40 or 64) || !hash.All(Uri.IsHexDigit)) return null;
            if (ReadIdentity(await ReadAsync("properties")) is not { } identity
                || await ReadAsync("pieceHashes") is not JArray hashes || hashes.Count != identity.Count
                || await ReadAsync("pieceStates") is not JArray states || states.Count != identity.Count
                || ReadIdentity(await ReadAsync("properties")) != identity) return null;
            var parsedHashes = new string[identity.Count];
            var parsedStates = new int[identity.Count];
            for (var i = 0; i < identity.Count; i++)
            {
                linked.Token.ThrowIfCancellationRequested();
                // Piece hashes themselves may be all zero; their exact value is still a valid vector element.
                if (hashes[i].Type != JTokenType.String || hashes[i].Value<string>() is not { Length: 40 } piece
                    || !piece.All(Uri.IsHexDigit) || !IsIntegerInRange(states[i], 0, 2)) return null;
                parsedHashes[i] = piece.ToLowerInvariant();
                parsedStates[i] = states[i].Value<int>();
            }
            return new(identity.V1, identity.V2, identity.Added, identity.Size, identity.Total, parsedHashes, parsedStates);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is JsonException or OverflowException or HttpRequestException or IOException) { return null; }
    }

    /// <summary>
    /// Recheck torrent
    /// </summary>
    public async Task<bool> ReannounceTorrentsAsync(List<string> hashes, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/reannounce", Method.Post);
        AddAuthCookie(request);
        request.AddParameter("hashes", string.Join("|", hashes));
        return await ExecuteMutationAsync(request, string.Join("|", hashes), ct);
    }

    public async Task<bool> RecheckTorrentsAsync(List<string> hashes, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/recheck", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", string.Join("|", hashes));

        return await ExecuteConfirmedMutationOnceAsync(request, "recheck", ct);
    }

    /// <summary>
    /// Set share limits (ratio and seeding time) for a torrent
    /// </summary>
    public Task<bool> SetShareLimitsAsync(string hash, double ratioLimit, long seedingTimeLimit, long inactiveSeedingTimeLimit, CancellationToken ct = default)
        => SetShareLimitsCoreAsync(hash, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, ct);

    public Task<bool> SetShareLimitsAsync(string hash, double ratioLimit, long seedingTimeLimit, CancellationToken ct = default)
        => SetShareLimitsCoreAsync(hash, ratioLimit, seedingTimeLimit, null, ct);

    public Task<bool> SetShareLimitsAsync(TorrentInfo expected, double ratioLimit, long seedingTimeLimit, long? inactiveSeedingTimeLimit, CancellationToken ct = default)
        => SetShareLimitsCoreAsync(expected.Hash, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, ct, expected);

    internal Task<bool> SetShareLimitsVerifiedAsync(TorrentInfo expected, double ratioLimit, long seedingTimeLimit,
        long? inactiveSeedingTimeLimit, Func<bool>? isCurrent, CancellationToken ct,
        Func<TorrentInfo, CancellationToken, Task<bool>>? authorize = null, Func<TorrentInfo, bool>? finalCheck = null)
        => SetShareLimitsCoreAsync(expected.Hash, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, ct, expected, isCurrent, authorize, finalCheck);

    private async Task<bool> SetShareLimitsCoreAsync(string hash, double ratio, long time, long? inactive, CancellationToken ct,
        TorrentInfo? expected = null, Func<bool>? isCurrent = null,
        Func<TorrentInfo, CancellationToken, Task<bool>>? authorize = null, Func<TorrentInfo, bool>? finalCheck = null)
    {
        var version = expected == null ? await DetectVersionAsync(ct) : await ReadExactVersionAsync(ct);
        if (version == null)
        {
            Serilog.Log.Warning("qBittorrent [{Instance}] setShareLimits skipped for {Hash}: no usable client version is available",
                Identity.InstanceId, hash);
            return false;
        }
        var supportsAction = version >= new Version(5, 2);
        var supportsMode = version >= new Version(5, 3);
        var restoring = expected != null && (ratio != -1 || time != -1 || inactive is not (null or -1));
        long? verifiedLegacySeedingTime = null;
        if (restoring && expected!.SeedingTime >= 0 && version >= new Version(4, 1, 0) && version <= new Version(4, 3, 3))
        {
            // These stock versions omit list seeding time. Verify it before the final raw target read.
            var properties = await GetTorrentPropertiesAsync(hash, ct);
            if (properties == null || properties.AdditionDate != expected.AddedOn || properties.SeedingTime < expected.SeedingTime)
                return false;
            verifiedLegacySeedingTime = properties.SeedingTime;
        }
        TorrentInfo? current = null;
        if (expected != null || supportsAction || (version >= new Version(4, 6) && !inactive.HasValue))
        {
            try
            {
                current = expected == null ? await GetTorrentAsync(hash, ct) : await GetTorrentForVersionAsync(hash, ct, version);
            }
            catch (HttpRequestException ex)
            {
                Serilog.Log.Warning("qBittorrent [{Instance}] setShareLimits skipped for {Hash}: current settings read failed (HTTP {Status})",
                    Identity.InstanceId, hash, (int?)ex.StatusCode);
                return false;
            }
            if (current == null || (version >= new Version(4, 6) && !inactive.HasValue && !current.InactiveSeedingTimeLimit.HasValue)
                || (supportsAction && string.IsNullOrEmpty(current.ShareLimitAction))
                || (supportsMode && string.IsNullOrEmpty(current.ShareLimitsMode))
                || expected != null && !MatchesShareLimitTarget(expected, current, version, inactive))
            {
                Serilog.Log.Warning("qBittorrent [{Instance}] setShareLimits skipped for {Hash}: required current settings are unavailable",
                    Identity.InstanceId, hash);
                return false;
            }
        }
        if (authorize != null)
        {
            if (expected == null || current == null || finalCheck == null) return false;
            // The exact native version/layout is now prepared. Fetch HnR proof before the last target read.
            current.ClientInstanceId = expected.ClientInstanceId;
            current.EndpointBinding = expected.EndpointBinding;
            if (current.SeedingTime < 0 && verifiedLegacySeedingTime.HasValue) current.SeedingTime = verifiedLegacySeedingTime.Value;
            if (!await authorize(current, ct)) return false;
            var latest = await GetTorrentForVersionAsync(hash, ct, version);
            if (latest == null || !MatchesShareLimitTarget(expected, latest, version, inactive)) return false;
            latest.ClientInstanceId = expected.ClientInstanceId;
            latest.EndpointBinding = expected.EndpointBinding;
            if (latest.SeedingTime < 0 && current.SeedingTime >= 0 && version <= new Version(4, 3, 3))
                latest.SeedingTime = current.SeedingTime;
            current = latest;
        }
        if (restoring)
        {
            // Restoring a native limit may activate its removal action immediately.
            var seedTime = current!.SeedingTime < 0 ? verifiedLegacySeedingTime : current.SeedingTime;
            if (current.CompletionOn != expected!.CompletionOn || current.Progress != expected.Progress
                || expected.Ratio >= 0 && (current.Ratio < expected.Ratio || !double.IsFinite(current.Ratio))
                || expected.SeedingTime >= 0 && (seedTime == null || seedTime < expected.SeedingTime))
                return false;
        }
        var request = new RestRequest("api/v2/torrents/setShareLimits", Method.Post);
        AddAuthCookie(request);
        request.AddParameter("hashes", hash);
        request.AddParameter("ratioLimit", ratio);
        request.AddParameter("seedingTimeLimit", time);
        if (version >= new Version(4, 6))
            request.AddParameter("inactiveSeedingTimeLimit", inactive ?? current!.InactiveSeedingTimeLimit!.Value);
        if (supportsAction)
            request.AddParameter("shareLimitAction", current!.ShareLimitAction);
        if (supportsMode)
            request.AddParameter("shareLimitsMode", current!.ShareLimitsMode);
        if (finalCheck != null && (current == null || !finalCheck(current))) return false;
        if (isCurrent != null && !isCurrent()) return false;
        if (authorize == null) return await ExecuteMutationAsync(request, hash, ct);
        using var observation = FailureObservation.Begin();
        if (await ExecuteMutationAsync(request, hash, ct, observeFailure: true)) return true;
        if (observation.Failure is { } diagnosis) throw new DependencyHttpException(diagnosis);
        throw new IOException("Torrent client did not confirm the protected native share limit update.");
    }

    private bool MatchesShareLimitTarget(TorrentInfo expected, TorrentInfo current, Version version, long? inactive)
    {
        if (expected.AddedOn <= 0 || !current.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)
            || expected.ClientInstanceId != Identity.InstanceId
            || expected.EndpointBinding != null && expected.EndpointBinding != Torrentarr.Infrastructure.Services.TagAssignmentCommands.Scope("qbittorrent|" + TagLockEndpoint)
            || !expected.HasObservedCategory || !expected.HasObservedTags || !expected.HasObservedSuperSeeding
            || expected.AddedOn != current.AddedOn || expected.Category != current.Category
            || expected.SavePath != current.SavePath || expected.ContentPath != current.ContentPath
            || !current.HasObservedCategory || !current.HasObservedTags || !current.HasObservedSuperSeeding
            || expected.Tags != current.Tags || expected.SuperSeeding != current.SuperSeeding || current.IsAutomationExcluded()
            || expected.ReportedRatioLimit == null || expected.ReportedSeedingTimeLimit == null
            || current.ReportedRatioLimit != expected.ReportedRatioLimit || current.ReportedSeedingTimeLimit != expected.ReportedSeedingTimeLimit
            || current.InactiveSeedingTimeLimit != expected.InactiveSeedingTimeLimit
            || current.ShareLimitAction != expected.ShareLimitAction || current.ShareLimitsMode != expected.ShareLimitsMode)
            return false;
        return version >= new Version(4, 6)
            ? current.InactiveSeedingTimeLimit != null && inactive.HasValue
            : current.HasVerifiedNoInactiveSeedingTimeLimit && expected.HasVerifiedNoInactiveSeedingTimeLimit && inactive == null;
    }

    /// <summary>
    /// Set download limit for a torrent
    /// </summary>
    public async Task<bool> SetDownloadLimitAsync(string hash, long limit, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/setDownloadLimit", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", hash);
        request.AddParameter("limit", limit);

        return await ExecuteMutationAsync(request, null, ct, observeFailure: true);
    }

    /// <summary>
    /// Set upload limit for a torrent
    /// </summary>
    public async Task<bool> SetUploadLimitAsync(string hash, long limit, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/setUploadLimit", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", hash);
        request.AddParameter("limit", limit);

        return await ExecuteMutationAsync(request, null, ct, observeFailure: true);
    }

    /// <summary>
    /// Set super seeding mode for a torrent
    /// </summary>
    public async Task<bool> SetSuperSeedingAsync(string hash, bool enabled, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/setSuperSeeding", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", hash);
        request.AddParameter("value", enabled ? "true" : "false");

        return await ExecuteMutationAsync(request, null, ct, observeFailure: true);
    }

    public async Task<bool> SetAutomaticManagementAsync(List<string> hashes, bool enabled, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/setAutoManagement", Method.Post);
        AddAuthCookie(request);
        request.AddParameter("hashes", string.Join("|", hashes));
        request.AddParameter("enable", enabled.ToString().ToLowerInvariant());
        return await ExecuteMutationAsync(request, null, ct);
    }

    /// <summary>
    /// Move a torrent to top priority in qBittorrent queue ordering.
    /// </summary>
    public async Task<bool> SetTopPriorityAsync(string hash, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/topPrio", Method.Post);
        AddAuthCookie(request);
        request.AddParameter("hashes", hash);
        return await ExecuteMutationAsync(request, null, ct);
    }

    /// <summary>
    /// Add trackers to a torrent
    /// </summary>
    public async Task<bool> AddTrackersAsync(string hash, List<string> urls, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/addTrackers", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hash", hash);
        request.AddParameter("urls", string.Join("\n", urls));

        return await ExecuteMutationAsync(request, null, ct, observeFailure: true);
    }

    /// <summary>
    /// Remove trackers from a torrent
    /// </summary>
    public async Task<bool> RemoveTrackersAsync(string hash, List<string> urls, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/removeTrackers", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hash", hash);
        request.AddParameter("urls", string.Join("|", urls));

        return await ExecuteMutationAsync(request, null, ct, observeFailure: true);
    }

    /// <summary>
    /// Get files in a torrent
    /// </summary>
    public virtual async Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
    {
        async Task<RestResponse> ReadAsync()
        {
            var request = new RestRequest("api/v2/torrents/files", Method.Get);
            AddAuthCookie(request);
            request.AddQueryParameter("hash", hash);
            var response = await ExecuteAuthenticatedAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            return response;
        }
        return await ReadFileInventoryAsync(await ReadAsync(), ct, ReadAsync);
    }

    /// <summary>
    /// Set file priority for specific files in a torrent.
    /// Priority 0 = do not download; 1 = normal; 6 = high; 7 = maximum.
    /// POST /api/v2/torrents/filePrio
    /// </summary>
    public virtual async Task<bool> SetFilePriorityAsync(string hash, int[] fileIds, int priority, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/filePrio", Method.Post);
        AddAuthCookie(request);
        request.AddParameter("hash", hash);
        request.AddParameter("id", string.Join("|", fileIds));
        request.AddParameter("priority", priority);

        return await ExecuteMutationAsync(request, null, ct, observeFailure: true);
    }

    /// <summary>
    /// Create a new category
    /// </summary>
    public async Task<bool> CreateCategoryAsync(string name, string? savePath = null, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/createCategory", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("category", name);
        if (!string.IsNullOrEmpty(savePath))
            request.AddParameter("savePath", savePath);

        return await ExecuteMutationAsync(request, null, ct);
    }

    /// <summary>
    /// Edit category
    /// </summary>
    public async Task<bool> EditCategoryAsync(string name, string savePath, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/editCategory", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("category", name);
        request.AddParameter("savePath", savePath);

        return await ExecuteMutationAsync(request, null, ct);
    }

    /// <summary>
    /// Delete category
    /// </summary>
    public async Task<bool> DeleteCategoryAsync(string name, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/removeCategories", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("categories", name);

        return await ExecuteMutationAsync(request, null, ct);
    }

    /// <summary>
    /// Get transfer info (global download/upload speeds)
    /// </summary>
    public async Task<TransferInfo?> GetTransferInfoAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/transfer/info", Method.Get);
        AddAuthCookie(request);

        var response = await ExecuteAsync(request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<TransferInfo>(response.Content);
        }

        return null;
    }

    public async Task<NativeFileStorageLayout?> GetNativeFileStorageLayoutAsync(CancellationToken ct = default)
    {
        async Task<JObject?> ReadAsync()
        {
            var request = new RestRequest("api/v2/app/preferences");
            AddAuthCookie(request);
            var response = await ExecuteAuthenticatedAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content)) return null;
            return ReadStrictJson(response.Content) is JObject row && !HasAmbiguousFields(row) ? row : null;
        }
        try
        {
            var preferences = await ReadAsync();
            if (preferences == null) return null;
            var unwanted = preferences.Property("use_unwanted_folder", StringComparison.OrdinalIgnoreCase);
            var mode = NativeUnwantedFolderMode.Unknown;
            if (unwanted?.Name == "use_unwanted_folder" && unwanted.Value.Type == JTokenType.Boolean)
                mode = unwanted.Value.Value<bool>() ? NativeUnwantedFolderMode.Hidden : NativeUnwantedFolderMode.Direct;
            else if (unwanted == null)
            {
                var version = await ReadExactVersionAsync(ct);
                preferences = await ReadAsync();
                if (preferences == null || preferences.Property("use_unwanted_folder", StringComparison.OrdinalIgnoreCase) != null) return null;
                mode = version switch
                {
                    { Major: 4, Minor: 1, Build: >= 0 and <= 9, Revision: -1 } or
                    { Major: 4, Minor: 2, Build: >= 0 and <= 5, Revision: -1 } or
                    { Major: 4, Minor: 1, Build: 9, Revision: 1 } => NativeUnwantedFolderMode.LegacyExposed,
                    { Major: 4, Minor: 3, Build: >= 0 and <= 9, Revision: -1 } or
                    { Major: 4, Minor: 4, Build: >= 0 and <= 5, Revision: -1 } or
                    { Major: 4, Minor: 5, Build: >= 0 and <= 5, Revision: -1 } or
                    { Major: 4, Minor: 6, Build: >= 0 and <= 7, Revision: -1 } => NativeUnwantedFolderMode.Direct,
                    _ => NativeUnwantedFolderMode.Unknown
                };
            }
            var incomplete = preferences["incomplete_files_ext"];
            var defaultSave = preferences["save_path"];
            return new(mode, incomplete?.Type == JTokenType.Boolean ? incomplete.Value<bool>() : null,
                defaultSave?.Type == JTokenType.String ? defaultSave.Value<string>() : null);
        }
        catch (JsonException) { return null; }
    }

    public async Task<NativeShareLimits?> GetGlobalShareLimitsAsync(CancellationToken ct = default)
    {
        async Task<RestResponse> ReadAsync()
        {
            var request = new RestRequest("api/v2/app/preferences");
            AddAuthCookie(request);
            var response = await ExecuteAuthenticatedAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            return response;
        }
        return await ReadGlobalShareLimitsAsync(await ReadAsync(), ct, ReadAsync);
    }

    private async Task<NativeShareLimits?> ReadGlobalShareLimitsAsync(RestResponse response, CancellationToken ct,
        Func<Task<RestResponse>> readAgain, Version? legacy = null)
    {
        if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content)) return null;

        try
        {
            if (ReadStrictJson(response.Content) is not JObject preferences || HasAmbiguousFields(preferences))
                throw new JsonSerializationException("Invalid share limit preferences.");
            double ReadLimit(string key, bool ratio = false)
            {
                var value = preferences[key];
                if (preferences[key + "_enabled"]?.Type != JTokenType.Boolean
                    || !(ratio ? IsNativeRatioLimit(value, false) : IsIntegerInRange(value, -1, int.MaxValue)))
                    throw new JsonSerializationException("Invalid global share limit.");
                var limit = value!.Value<double>();
                if (preferences[key + "_enabled"]!.Value<bool>() != (limit >= 0))
                    throw new JsonSerializationException("Inconsistent global share limit.");
                return limit;
            }
            if (preferences.Property("max_inactive_seeding_time", StringComparison.OrdinalIgnoreCase) == null
                && preferences.Property("max_inactive_seeding_time_enabled", StringComparison.OrdinalIgnoreCase) == null)
            {
                var version = legacy ?? await ReadExactVersionAsync(ct);
                if (version == null || version < new Version(4, 1, 0) || version >= new Version(4, 6))
                    throw new JsonSerializationException("Unverified missing global inactive seeding limit.");
                if (legacy == null) return await ReadGlobalShareLimitsAsync(await readAgain(), ct, readAgain, version);
                preferences["max_inactive_seeding_time"] = -1;
                preferences["max_inactive_seeding_time_enabled"] = false;
            }
            if (preferences.Property("share_limits_mode", StringComparison.OrdinalIgnoreCase) == null)
            {
                var version = legacy ?? await ReadExactVersionAsync(ct);
                if (version == null || version < new Version(4, 1, 0) || version >= new Version(5, 3))
                    throw new JsonSerializationException("Unverified missing global share limit mode.");
                if (legacy == null) return await ReadGlobalShareLimitsAsync(await readAgain(), ct, readAgain, version);
                preferences["share_limits_mode"] = "MatchAny";
            }
            if (!IsShareLimitMode(preferences["share_limits_mode"], false)
                || !IsIntegerInRange(preferences["max_ratio_act"], 0, 3))
                throw new JsonSerializationException("Invalid global share limit mode or action.");
            var action = preferences["max_ratio_act"]!.Value<int>();
            // qBittorrent 4.1 pauses on every action except 1; actions 2 and 3 first appeared in 4.2.
            if (legacy is { Major: 4, Minor: 1 } && action != 1) action = 0;
            return new(ReadLimit("max_ratio", ratio: true), ReadLimit("max_seeding_time"),
                ReadLimit("max_inactive_seeding_time"), preferences["share_limits_mode"]!.Value<string>(),
                action switch
                {
                    0 => "Stop",
                    1 => "Remove",
                    2 => "EnableSuperSeeding",
                    3 => "RemoveWithContent",
                    _ => null
                });
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or InvalidCastException)
        {
            throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "share limit preferences", "malformed-response"));
        }
    }

    public async Task<bool?> GetAlternateSpeedLimitsStateAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v2/transfer/speedLimitsMode");
        AddAuthCookie(request);
        var response = await ExecuteAuthenticatedAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        return response.IsSuccessful ? response.Content?.Trim() switch { "0" => false, "1" => true, _ => null } : null;
    }

    private void AddAuthCookie(RestRequest request)
    {
        if (!string.IsNullOrEmpty(_cookie))
        {
            request.AddHeader("Cookie", _cookie);
        }
    }

    async Task<Dictionary<string, TorrentClientCategory>> ITorrentClient.GetCategoriesAsync(CancellationToken ct)
        => (await GetCategoriesAsync(ct)).ToDictionary(
            pair => pair.Key,
            pair => new TorrentClientCategory { Name = pair.Value.Name, SavePath = pair.Value.SavePath, ShareLimits = pair.Value.ShareLimits });

    async Task<TorrentPropertiesRecord?> ITorrentClient.GetTorrentPropertiesAsync(string hash, CancellationToken ct)
    {
        var value = await GetTorrentPropertiesAsync(hash, ct);
        if (value == null) return null;
        return new TorrentPropertiesRecord
        {
            IsPrivate = value.IsPrivate,
            SavePath = value.SavePath,
            CreationDate = value.CreationDate,
            PieceSize = value.PieceSize,
            Comment = value.Comment,
            TotalWasted = value.TotalWasted,
            TotalUploaded = value.TotalUploaded,
            TotalDownloaded = value.TotalDownloaded,
            UpLimit = value.UpLimit,
            DlLimit = value.DlLimit,
            TimeElapsed = value.TimeElapsed,
            SeedingTime = value.SeedingTime,
            NbConnections = value.NbConnections,
            ShareRatio = value.ShareRatio,
            AdditionDate = value.AdditionDate,
            CompletionDate = value.CompletionDate
        };
    }

    async Task<List<TorrentFileRecord>> ITorrentClient.GetTorrentFilesAsync(string hash, CancellationToken ct)
        => (await GetTorrentFilesAsync(hash, ct)).Select(value => new TorrentFileRecord
        {
            Index = value.Index,
            Name = value.Name,
            Size = value.Size,
            Progress = value.Progress,
            Priority = value.Priority,
            IsSeed = value.IsSeed,
            PieceRange = value.PieceRange,
            Availability = value.Availability
        }).ToList();

    async Task<TorrentTransferRecord?> ITorrentClient.GetTransferInfoAsync(CancellationToken ct)
    {
        var value = await GetTransferInfoAsync(ct);
        if (value == null) return null;
        return new TorrentTransferRecord
        {
            DownloadSpeed = value.DownloadSpeed,
            DownloadedData = value.DownloadedData,
            UploadSpeed = value.UploadSpeed,
            UploadedData = value.UploadedData,
            DownloadRateLimit = value.DownloadRateLimit,
            UploadRateLimit = value.UploadRateLimit,
            DhtNodes = value.DhtNodes,
            ConnectionStatus = value.ConnectionStatus,
            FreeSpaceOnDisk = value.FreeSpaceOnDisk,
            TotalPeerConnections = value.TotalPeerConnections
        };
    }

    public Task<IReadOnlyDictionary<string, byte[]>> ExportResumeDataAsync(string hash, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<string, byte[]>>(new Dictionary<string, byte[]>());
}

/// <summary>
/// Category information from qBittorrent API
/// </summary>
public class CategoryInfo
{
    [JsonProperty("ratio_limit")]
    public double? RatioLimit { get; set; }
    [JsonProperty("seeding_time_limit")]
    public long? SeedingTimeLimit { get; set; }
    [JsonProperty("inactive_seeding_time_limit")]
    public long? InactiveSeedingTimeLimit { get; set; }
    [JsonProperty("share_limits_mode")]
    public string? ShareLimitsMode { get; set; }
    [JsonProperty("share_limit_action")]
    public string? ShareLimitAction { get; set; }

    internal NativeShareLimits ShareLimits => new(RatioLimit, SeedingTimeLimit, InactiveSeedingTimeLimit, ShareLimitsMode, ShareLimitAction);

    [JsonProperty("name")]
    public string Name { get; set; } = "";

    [JsonProperty("savePath")]
    public string SavePath { get; set; } = "";
}

/// <summary>
/// Torrent properties
/// </summary>
public class TorrentProperties
{
    [JsonProperty("is_private")]
    public bool? IsPrivate { get; set; }
    [JsonProperty("save_path")]
    public string SavePath { get; set; } = "";

    [JsonProperty("creation_date")]
    public long CreationDate { get; set; }

    [JsonProperty("piece_size")]
    public long PieceSize { get; set; }

    [JsonProperty("comment")]
    public string Comment { get; set; } = "";

    [JsonProperty("total_wasted")]
    public long TotalWasted { get; set; }

    [JsonProperty("total_uploaded")]
    public long TotalUploaded { get; set; }

    [JsonProperty("total_downloaded")]
    public long TotalDownloaded { get; set; }

    [JsonProperty("up_limit")]
    public long UpLimit { get; set; }

    [JsonProperty("dl_limit")]
    public long DlLimit { get; set; }

    [JsonProperty("time_elapsed")]
    public long TimeElapsed { get; set; }

    [JsonProperty("seeding_time")]
    public long SeedingTime { get; set; } = -1;

    [JsonProperty("nb_connections")]
    public int NbConnections { get; set; }

    [JsonProperty("share_ratio")]
    public double ShareRatio { get; set; }

    [JsonProperty("addition_date")]
    public long AdditionDate { get; set; }

    [JsonProperty("completion_date")]
    public long CompletionDate { get; set; }
}

/// <summary>
/// File in a torrent
/// </summary>
public class TorrentFile
{
    [JsonProperty("index")]
    public int Index { get; set; }

    [JsonProperty("name")]
    public string Name { get; set; } = "";

    [JsonProperty("size")]
    public long Size { get; set; }

    [JsonProperty("progress")]
    public double Progress { get; set; }

    [JsonProperty("priority")]
    public int Priority { get; set; }

    [JsonProperty("is_seed")]
    public bool IsSeed { get; set; }

    [JsonProperty("piece_range")]
    public List<int> PieceRange { get; set; } = new();

    [JsonProperty("availability")]
    public double Availability { get; set; }
}

/// <summary>
/// Transfer info (global speeds)
/// </summary>
public class TransferInfo
{
    [JsonProperty("dl_info_speed")]
    public long DownloadSpeed { get; set; }

    [JsonProperty("dl_info_data")]
    public long DownloadedData { get; set; }

    [JsonProperty("up_info_speed")]
    public long UploadSpeed { get; set; }

    [JsonProperty("up_info_data")]
    public long UploadedData { get; set; }

    [JsonProperty("dl_rate_limit")]
    public long DownloadRateLimit { get; set; }

    [JsonProperty("up_rate_limit")]
    public long UploadRateLimit { get; set; }

    [JsonProperty("dht_nodes")]
    public long DhtNodes { get; set; }

    [JsonProperty("connection_status")]
    public string ConnectionStatus { get; set; } = "";

    [JsonProperty("free_space_on_disk")]
    public long FreeSpaceOnDisk { get; set; }

    [JsonProperty("total_peer_connections")]
    public long TotalPeerConnections { get; set; }
}

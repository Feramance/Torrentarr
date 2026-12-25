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
        string baseUrl;
        if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            host.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            baseUrl = $"{host}:{port}";
        else
            baseUrl = $"http://{host}:{port}";

        TagLockEndpoint = new Uri(baseUrl).GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
        var options = TlsSkipHelper.CreateRestOptions(baseUrl, skipTlsVerify);
        if (apiKey != null) options.FollowRedirects = false;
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
            if (_apiKey == null && !UsesBypass && response.StatusCode == HttpStatusCode.Forbidden && await LoginAsync(ct))
            {
                Serilog.Log.Debug("qBittorrent session renewed for {ClientInstance}; retrying {Method} {Route}", Identity.InstanceId, request.Method, request.Resource.Split('?', '#')[0]);
                request.AddOrUpdateHeader("Cookie", _cookie!);
                response = await ExecuteAsync(request, ct, recordHistory: false);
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
                var match = System.Text.RegularExpressions.Regex.Match(text,
                    @"^[vV]?(\d+\.\d+(?:\.\d+)?)(?:[-+].*|(?:alpha|beta|rc)\d*)?$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var detectedVersion))
                    throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "version probe", "malformed-response"));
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

    private async Task<bool> ExecuteMutationAsync(RestRequest request, string? hash, CancellationToken ct)
    {
        var response = await ExecuteAuthenticatedAsync(request, ct);
        if (response.IsSuccessful) return true;
        ConfigMutationGuard.DispatchedActionToken(ct).ThrowIfCancellationRequested();
        var diagnosis = ResponseFailure.Diagnose(response, "qBittorrent", request.Resource)!;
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

    private static JToken ReadStrictJson(string? content)
    {
        using var reader = new JsonTextReader(new StringReader(content ?? "")) { DateParseHandling = DateParseHandling.None };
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
        if (ReadStrictJson(response.Content) is not JArray rows ||
            rows.Any(row => row is not JObject item || HasAmbiguousFields(item)))
            throw new JsonSerializationException("Invalid inventory rows.");
        return rows.Cast<JObject>().ToArray();
    }

    private static bool IsIntegerInRange(JToken? token, long min, long max) =>
        token is JValue { Type: JTokenType.Integer, Value: long number } && number >= min && number <= max;

    private async Task<bool> IsVerifiedLegacyVersionAsync(Version min, Version max, CancellationToken ct)
    {
        // Legacy wire layouts require a fresh exact version, not the cached mutation compatibility version.
        var text = (await GetVersionAsync(ct)).Trim();
        ct.ThrowIfCancellationRequested();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        return Version.TryParse(text, out var version) && version >= min && version <= max
            && version.Build >= 0 && version.Revision < 0;
    }

    private static bool IsPseudoTracker(JObject row) =>
        row["url"]?.Value<string>() is "** [DHT] **" or "** [PeX] **" or "** [LSD] **";

    private async Task<List<TorrentTracker>> ReadTrackerInventoryAsync(RestResponse response, CancellationToken ct)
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
                if (!await IsVerifiedLegacyVersionAsync(new Version(4, 1, 0), new Version(4, 1, 4), ct))
                    throw new JsonSerializationException("Unverified legacy tracker layout.");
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
                    if (pseudo.Any(row => row["tier"]!.Type != JTokenType.String)
                        || !await IsVerifiedLegacyVersionAsync(new Version(4, 1, 5), new Version(4, 3, 9), ct))
                        throw new JsonSerializationException("Unverified legacy pseudo-tracker layout.");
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

    private async Task<List<TorrentFile>> ReadFileInventoryAsync(RestResponse response, CancellationToken ct)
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
                if (!await IsVerifiedLegacyVersionAsync(new Version(4, 1, 0), new Version(4, 3, 4), ct))
                    throw new JsonSerializationException("Unverified legacy file layout.");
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

    private static List<TorrentInfo> ReadTorrentInventory(RestResponse response)
    {
        if (!response.IsSuccessful)
            throw new DependencyHttpException(ResponseFailure.Diagnose(response, "qBittorrent", "inventory")!, response.ErrorException);
        try
        {
            // Every stock 4.1+ inventory row includes these protection fields, even when empty or false.
            // Do not turn missing fields or coerced JSON values into permission to operate on a torrent.
            if (ReadStrictJson(response.Content) is not JArray rows || rows.Any(row => row is not JObject item
                || HasAmbiguousFields(item) || item["hash"]?.Type != JTokenType.String
                || item["category"]?.Type != JTokenType.String || item["tags"]?.Type != JTokenType.String
                || item["super_seeding"]?.Type != JTokenType.Boolean
                || item.Property("private", StringComparison.OrdinalIgnoreCase) is { } privacy
                    && (privacy.Name != "private" || privacy.Value.Type is not (JTokenType.Boolean or JTokenType.Null))))
                throw new JsonSerializationException("Missing or invalid torrent protection evidence.");
            var inventory = rows.ToObject<List<TorrentInfo>>()!;
            if (inventory.Any(t => t.Hash is not { Length: 40 or 64 } hash || !hash.All(Uri.IsHexDigit))
                || inventory.Select(t => t.Hash).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inventory.Count)
                throw new JsonSerializationException("Invalid or duplicated torrent identity.");
            return inventory;
        }
        catch (JsonException)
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
    public virtual async Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null, CancellationToken cancellationToken = default)
    {
        var request = new RestRequest("/api/v2/torrents/info", Method.Get);
        AddAuthCookie(request);

        if (!string.IsNullOrEmpty(category))
            request.AddQueryParameter("category", category);
        if (!string.IsNullOrEmpty(sort))
            request.AddQueryParameter("sort", sort);

        var response = await ExecuteAuthenticatedAsync(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        return ReadTorrentInventory(response);
    }

    public virtual async Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
    {
        if (hash.Length is not (40 or 64) || !hash.All(Uri.IsHexDigit))
            throw new ArgumentException("Expected a torrent info hash.", nameof(hash));
        var request = new RestRequest("/api/v2/torrents/info", Method.Get).AddQueryParameter("hashes", hash);
        AddAuthCookie(request);
        var response = await ExecuteAuthenticatedAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        var inventory = ReadTorrentInventory(response);
        if (inventory.Count == 0) return null;
        if (inventory.Count == 1 && string.Equals(inventory[0].Hash, hash, StringComparison.OrdinalIgnoreCase))
            return inventory[0];
        // 4.1.0 ignores the hashes filter; 4.1.1 introduced it. Verify the exact version
        // only on a mismatched response and obtain a fresh, explicitly unfiltered inventory.
        var version = (await GetVersionAsync(ct)).Trim();
        if (version.Equals("v4.1.0", StringComparison.OrdinalIgnoreCase) || version == "4.1.0")
            return (await GetTorrentsAsync(cancellationToken: ct)).SingleOrDefault(t => t.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase));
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful && response.Content == "Ok.";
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
        ConfigMutationGuard.DispatchedActionToken(ct).ThrowIfCancellationRequested();
        if ((int)response.StatusCode is >= 400 and < 500
            && response.StatusCode is not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests)
            return false;
        throw new HttpRequestException($"Remote {operation} outcome is uncertain (HTTP {(int)response.StatusCode}).",
            response.ErrorException, response.StatusCode);
    }

    /// <summary>
    /// Pause torrents
    /// </summary>
    public async Task<bool> PauseTorrentsAsync(List<string> hashes, CancellationToken ct = default)
    {
        var version = await DetectVersionAsync(ct);
        var request = new RestRequest(version?.Major >= 5 ? "/api/v2/torrents/stop" : "/api/v2/torrents/pause", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", string.Join("|", hashes));

        return await ExecuteMutationAsync(request, string.Join("|", hashes), ct);
    }

    /// <summary>
    /// Resume torrents
    /// </summary>
    public async Task<bool> ResumeTorrentsAsync(List<string> hashes, CancellationToken ct = default)
    {
        var version = await DetectVersionAsync(ct);
        var request = new RestRequest(version?.Major >= 5 ? "/api/v2/torrents/start" : "/api/v2/torrents/resume", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("hashes", string.Join("|", hashes));

        return await ExecuteMutationAsync(request, string.Join("|", hashes), ct);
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
    }

    /// <summary>
    /// Get all categories
    /// </summary>
    public async Task<Dictionary<string, CategoryInfo>> GetCategoriesAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v2/torrents/categories", Method.Get);
        AddAuthCookie(request);

        var response = await ExecuteAsync(request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<Dictionary<string, CategoryInfo>>(response.Content)
                   ?? new Dictionary<string, CategoryInfo>();
        }

        return new Dictionary<string, CategoryInfo>();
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

        return ExecuteMutationAsync(request, null, ct);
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
        var request = new RestRequest("api/v2/torrents/trackers", Method.Get);
        AddAuthCookie(request);
        request.AddQueryParameter("hash", hash);

        try
        {
            var response = await ExecuteAuthenticatedAsync(request, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return await ReadTrackerInventoryAsync(response, linked.Token);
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

        var response = await ExecuteAsync(request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            try
            {
                if (ReadStrictJson(response.Content) is not JObject json || HasAmbiguousFields(json))
                    throw new JsonSerializationException("Invalid torrent properties.");
                // Do not mistake a differently cased canonical field for legacy absence.
                foreach (var field in new[] { "private", "is_private", "has_metadata", "piece_size", "pieces_num" })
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
                var properties = json.ToObject<TorrentProperties>()!;
                properties.IsPrivate = isPrivate;
                return properties;
            }
            catch (Exception ex) when (ex is JsonException or OverflowException)
            {
                throw new DependencyHttpException(FailureDiagnostics.Create("qBittorrent", "read torrent properties", "malformed-response"));
            }
        }

        return null;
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

    private async Task<bool> SetShareLimitsCoreAsync(string hash, double ratio, long time, long? inactive, CancellationToken ct)
    {
        var version = await DetectVersionAsync(ct);
        if (version == null)
        {
            Serilog.Log.Warning("qBittorrent [{Instance}] setShareLimits skipped for {Hash}: no usable client version is available",
                Identity.InstanceId, hash);
            return false;
        }
        var supportsAction = version >= new Version(5, 2);
        var supportsMode = version >= new Version(5, 3);
        TorrentInfo? current = null;
        if (supportsAction || (version >= new Version(4, 6) && !inactive.HasValue))
        {
            try
            {
                current = await GetTorrentAsync(hash, ct);
            }
            catch (HttpRequestException ex)
            {
                Serilog.Log.Warning("qBittorrent [{Instance}] setShareLimits skipped for {Hash}: current settings read failed (HTTP {Status})",
                    Identity.InstanceId, hash, (int?)ex.StatusCode);
                return false;
            }
            if (current == null || (!inactive.HasValue && !current.InactiveSeedingTimeLimit.HasValue)
                || (supportsAction && string.IsNullOrEmpty(current.ShareLimitAction))
                || (supportsMode && string.IsNullOrEmpty(current.ShareLimitsMode)))
            {
                Serilog.Log.Warning("qBittorrent [{Instance}] setShareLimits skipped for {Hash}: required current settings are unavailable",
                    Identity.InstanceId, hash);
                return false;
            }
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
        return await ExecuteMutationAsync(request, hash, ct);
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
    }

    public async Task<bool> SetAutomaticManagementAsync(List<string> hashes, bool enabled, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/setAutoManagement", Method.Post);
        AddAuthCookie(request);
        request.AddParameter("hashes", string.Join("|", hashes));
        request.AddParameter("enable", enabled.ToString().ToLowerInvariant());
        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
    }

    /// <summary>
    /// Move a torrent to top priority in qBittorrent queue ordering.
    /// </summary>
    public async Task<bool> SetTopPriorityAsync(string hash, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/topPrio", Method.Post);
        AddAuthCookie(request);
        request.AddParameter("hashes", hash);
        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
    }

    /// <summary>
    /// Get files in a torrent
    /// </summary>
    public virtual async Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/files", Method.Get);
        AddAuthCookie(request);
        request.AddQueryParameter("hash", hash);

        var response = await ExecuteAuthenticatedAsync(request, ct);
        ct.ThrowIfCancellationRequested();

        return await ReadFileInventoryAsync(response, ct);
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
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

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
    }

    /// <summary>
    /// Delete category
    /// </summary>
    public async Task<bool> DeleteCategoryAsync(string name, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/torrents/removeCategories", Method.Post);
        AddAuthCookie(request);

        request.AddParameter("categories", name);

        var response = await ExecuteAsync(request, ct);
        return response.IsSuccessful;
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

    public async Task<NativeShareLimits?> GetGlobalShareLimitsAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/app/preferences");
        AddAuthCookie(request);
        var response = await ExecuteAuthenticatedAsync(request, ct);
        if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content)) return null;

        var preferences = Newtonsoft.Json.Linq.JObject.Parse(response.Content);
        double? ReadLimit(string key) => (bool?)preferences[key + "_enabled"] switch
        {
            false => -1,
            true => (double?)preferences[key],
            _ => null
        };
        return new(ReadLimit("max_ratio"), ReadLimit("max_seeding_time"),
            ReadLimit("max_inactive_seeding_time"),
            (string?)preferences["share_limits_mode"] ?? "MatchAny",
            (int?)preferences["max_ratio_act"] switch
            {
                0 => "Stop",
                1 => "Remove",
                2 => "EnableSuperSeeding",
                3 => "RemoveWithContent",
                _ => null
            });
    }

    public async Task<bool?> GetAlternateSpeedLimitsStateAsync(CancellationToken ct = default)
    {
        var request = new RestRequest("/api/v2/transfer/speedLimitsMode");
        AddAuthCookie(request);
        var response = await ExecuteAuthenticatedAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        return response.IsSuccessful ? response.Content?.Trim() switch { "0" => false, "1" => true, _ => null } : null;
    }

    /// <summary>
    /// Get main data (sync API for real-time updates)
    /// </summary>
    public async Task<MainData?> GetMainDataAsync(long? rid = null, CancellationToken ct = default)
    {
        var request = new RestRequest("api/v2/sync/maindata", Method.Get);
        AddAuthCookie(request);

        if (rid.HasValue)
            request.AddQueryParameter("rid", rid.Value);

        var response = await ExecuteAsync(request, ct);

        if (response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
        {
            return JsonConvert.DeserializeObject<MainData>(response.Content);
        }

        return null;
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

    async Task<TorrentClientSnapshot?> ITorrentClient.GetMainDataAsync(long? revision, CancellationToken ct)
    {
        var value = await GetMainDataAsync(revision, ct);
        if (value == null) return null;
        return new TorrentClientSnapshot
        {
            Revision = value.Rid,
            FullUpdate = value.FullUpdate,
            Torrents = value.Torrents,
            TorrentsRemoved = value.TorrentsRemoved,
            Categories = value.Categories?.ToDictionary(
                pair => pair.Key,
                pair => new TorrentClientCategory { Name = pair.Value.Name, SavePath = pair.Value.SavePath }),
            CategoriesRemoved = value.CategoriesRemoved,
            Tags = value.Tags,
            TagsRemoved = value.TagsRemoved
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
    public long SeedingTime { get; set; }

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

/// <summary>
/// Main data for sync API
/// </summary>
public class MainData
{
    [JsonProperty("rid")]
    public long Rid { get; set; }

    [JsonProperty("full_update")]
    public bool? FullUpdate { get; set; }

    [JsonProperty("torrents")]
    public Dictionary<string, TorrentInfo>? Torrents { get; set; }

    [JsonProperty("torrents_removed")]
    public List<string>? TorrentsRemoved { get; set; }

    [JsonProperty("categories")]
    public Dictionary<string, CategoryInfo>? Categories { get; set; }

    [JsonProperty("categories_removed")]
    public List<string>? CategoriesRemoved { get; set; }

    [JsonProperty("tags")]
    public List<string>? Tags { get; set; }

    [JsonProperty("tags_removed")]
    public List<string>? TagsRemoved { get; set; }

    [JsonProperty("server_state")]
    public ServerState? ServerState { get; set; }
}

/// <summary>
/// Server state for sync API
/// </summary>
public class ServerState
{
    [JsonProperty("alltime_dl")]
    public long AllTimeDownloaded { get; set; }

    [JsonProperty("alltime_ul")]
    public long AllTimeUploaded { get; set; }

    [JsonProperty("average_time_queue")]
    public long AverageTimeQueue { get; set; }

    [JsonProperty("connection_status")]
    public string ConnectionStatus { get; set; } = "";

    [JsonProperty("dht_nodes")]
    public long DhtNodes { get; set; }

    [JsonProperty("dl_info_data")]
    public long DownloadData { get; set; }

    [JsonProperty("dl_info_speed")]
    public long DownloadSpeed { get; set; }

    [JsonProperty("dl_rate_limit")]
    public long DownloadRateLimit { get; set; }

    [JsonProperty("free_space_on_disk")]
    public long FreeSpaceOnDisk { get; set; }

    [JsonProperty("global_ratio")]
    public string GlobalRatio { get; set; } = "";

    [JsonProperty("queued_io_jobs")]
    public long QueuedIoJobs { get; set; }

    [JsonProperty("queued_network_jobs")]
    public long QueuedNetworkJobs { get; set; }

    [JsonProperty("read_cache_hits")]
    public string ReadCacheHits { get; set; } = "";

    [JsonProperty("read_cache_overload")]
    public string ReadCacheOverload { get; set; } = "";

    [JsonProperty("refresh_interval")]
    public long RefreshInterval { get; set; }

    [JsonProperty("total_buffers_size")]
    public long TotalBuffersSize { get; set; }

    [JsonProperty("total_peer_connections")]
    public long TotalPeerConnections { get; set; }

    [JsonProperty("total_queued_size")]
    public long TotalQueuedSize { get; set; }

    [JsonProperty("total_wasted_session")]
    public long TotalWastedSession { get; set; }

    [JsonProperty("up_info_data")]
    public long UploadData { get; set; }

    [JsonProperty("up_info_speed")]
    public long UploadSpeed { get; set; }

    [JsonProperty("up_rate_limit")]
    public long UploadRateLimit { get; set; }

    [JsonProperty("use_alt_speed_limits")]
    public bool UseAltSpeedLimits { get; set; }

    [JsonProperty("write_cache_overload")]
    public string WriteCacheOverload { get; set; } = "";
}

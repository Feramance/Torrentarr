using System.Buffers;
using System.Text;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Core.Configuration;

/// <summary>Config validation helpers (qBitrr category_paths.py overlap parity).</summary>
public static class ConfigValidationHelper
{
    public static string? ArrIdentityError(TorrentarrConfig config)
    {
        if (ArrSectionHelper.ValidateSectionNames(config.ArrInstances.Keys) is { } nameError) return nameError;
        foreach (var (name, arr) in config.ArrInstances)
        {
            if (arr == null) return $"Arr instance '{name}' must be an object.";
            if (ArrSectionHelper.TypeError(name, arr.Type) is { } typeError) return typeError;
        }
        return null;
    }

    public static string? NormalizeArrIdentities(TorrentarrConfig config)
    {
        if (ArrIdentityError(config) is { } error) return error;
        foreach (var (name, arr) in config.ArrInstances)
            arr.Type = ArrSectionHelper.ArrTypeFromSectionName(name)!;
        return null;
    }

    // A case-only edit is not an instance rename: persisted activity/state keys use the original spelling.
    public static string? NormalizeExistingInstanceIdentityCases(TorrentarrConfig current, TorrentarrConfig candidate)
    {
        if (candidate.TorrentClients == null || candidate.ArrInstances == null)
            return "TorrentClients and ArrInstances must be objects.";
        if (DuplicateTorrentClientIdError(candidate) is { } clientError) return clientError;
        if (ArrIdentityError(candidate) is { } arrError) return arrError;
        candidate.TorrentClients = PreserveKeys(current.TorrentClients, candidate.TorrentClients);
        candidate.ArrInstances = PreserveKeys(current.ArrInstances, candidate.ArrInstances);
        return null;

        static Dictionary<string, T> PreserveKeys<T>(Dictionary<string, T> existing, Dictionary<string, T> proposed) =>
            proposed.ToDictionary(pair => existing.Keys.FirstOrDefault(id => id.Equals(pair.Key, StringComparison.OrdinalIgnoreCase))
                ?? pair.Key, pair => pair.Value, proposed.Comparer);
    }

    // Reject case-distinct identities in one request before case-insensitive dotted-key merging.
    public static string? ArrSectionChangesError(IEnumerable<string> paths) =>
        ArrSectionHelper.ValidateSectionNames(paths.Select(path => path.Split('.')[0])
            .Where(ArrSectionHelper.IsArrSection).Distinct(StringComparer.Ordinal));

    internal static string? DuplicateArrCategoryError(TorrentarrConfig config)
    {
        var duplicate = config.ArrInstances
            .GroupBy(pair => CategoryPathHelper.NormalizeCategory(pair.Value.Category), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Key.Length > 0 && group.Skip(1).Any());
        return duplicate == null ? null : $"The same Arr category '{duplicate.Key}' is assigned to multiple instances: {string.Join(", ", duplicate.Select(pair => pair.Key))}.";
    }

    public static (bool Ok, string? Error) ValidateArrCategoryPaths(TorrentarrConfig config)
    {
        if (DuplicateArrCategoryError(config) is { } duplicate) return (false, duplicate);
        var categories = config.ArrInstances.Values
            .Select(a => a.Category)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();

        var conflicts = CategoryPathHelper.FindOverlapConflicts(categories);
        if (conflicts.Count > 0)
        {
            var (parent, child) = conflicts[0];
            return (false, $"Overlapping Arr categories: '{parent}' and '{child}' cannot both be configured.");
        }

        return (true, null);
    }

    public static (bool Ok, string? Error) ValidateManagedCategoryPaths(TorrentarrConfig config)
    {
        foreach (var (_, qbit) in config.GetAllTorrentClients())
        {
            var conflicts = CategoryPathHelper.FindOverlapConflicts(qbit.ManagedCategories);
            if (conflicts.Count > 0)
            {
                var (parent, child) = conflicts[0];
                return (false, $"Overlapping qBit ManagedCategories: '{parent}' and '{child}'.");
            }
        }

        return (true, null);
    }

    public static (bool Ok, string? Error) ValidateArrManagedCategoryOverlap(TorrentarrConfig config)
    {
        var arrCategories = config.ArrInstances.Values
            .Select(a => a.Category)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();

        foreach (var (_, qbit) in config.GetAllTorrentClients())
        {
            foreach (var managed in qbit.ManagedCategories)
            {
                var match = CategoryPathHelper.MatchesConfigured(managed, arrCategories, prefix: true)
                    ?? CategoryPathHelper.MatchesConfigured(managed, arrCategories, prefix: false);
                if (match is not null)
                {
                    return (false,
                        $"qBit ManagedCategory '{managed}' overlaps Arr category '{match}'.");
                }

                foreach (var arrCat in arrCategories)
                {
                    if (CategoryPathHelper.MatchesConfigured(arrCat, new[] { managed }, prefix: true) is not null
                        && !CategoryPathHelper.CategoryEquals(arrCat, managed))
                    {
                        return (false,
                            $"Arr category '{arrCat}' overlaps qBit ManagedCategory '{managed}'.");
                    }
                }
            }
        }

        return (true, null);
    }

    public static bool IsNonLoopbackBindHost(string? host) =>
        System.Net.IPAddress.TryParse(host, out var address) && !System.Net.IPAddress.IsLoopback(address);

    /// <summary>Validate the listener before startup and live configuration saves.</summary>
    public static string? WebUIListenerError(WebUIConfig webUi)
    {
        if (webUi.Port is < 1 or > 65535 || !System.Net.IPAddress.TryParse(webUi.Host, out _))
            return "WebUI requires an IP bind address and port between 1 and 65535.";
        if (!webUi.AuthDisabled || webUi.AllowInsecureExposure != false || !IsNonLoopbackBindHost(webUi.Host))
            return null;
        return
            $"WebUI authentication is disabled while listening on a non-loopback interface ({webUi.Host}) " +
            "and WebUI.AllowInsecureExposure is false. Set AllowInsecureExposure = true to acknowledge " +
            "that the full admin API is reachable without credentials; bind WebUI.Host to 127.0.0.1 or ::1; " +
            "or set AuthDisabled = false.";
    }

    public static string? TorrentClientMapShapeError(JToken? value)
    {
        if (value == null) return null;
        if (value is not JObject clients) return "The torrent client configuration must be an object.";
        return clients.Properties().Any(client => client.Value is not JObject)
            ? "Each torrent client entry must be an object." : null;
    }

    // Dotted API paths cannot identify literal client IDs that contain dots. Reject ambiguous
    // paths before either editor resolves them, while still allowing complete literal maps.
    public static string? NormalizeTorrentClientChanges(TorrentarrConfig config, JObject changes)
    {
        const string section = "TorrentClient";
        const string prefix = section + ".";
        var roots = changes.Properties().Where(p => p.Name.Equals(section, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (roots.Length > 1) return "The torrent client section appears more than once (keys are case-insensitive).";
        var root = roots.SingleOrDefault();
        if (root != null && root.Value.Type != JTokenType.Null && TorrentClientMapShapeError(root.Value) is { } shapeError)
            return shapeError;
        var replacement = root?.Value as JObject;
        var ids = replacement?.Properties().Select(p => p.Name).ToArray() ?? [];
        if (ids.Any(string.IsNullOrWhiteSpace)) return "A torrent client requires a non-blank instance ID.";
        var literalIds = config.TorrentClients.Keys.Concat(ids).Where(id => id.Contains('.')).ToArray();
        var paths = changes.Properties()
            .Where(p => p.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(p => (Property: p, Id: p.Name[prefix.Length..].Split('.')[0])).ToArray();

        foreach (var (property, id) in paths)
        {
            if (string.IsNullOrWhiteSpace(id)) return "A torrent client path requires a non-blank instance ID.";
            var literal = literalIds.FirstOrDefault(name =>
                property.Name.Equals(prefix + name, StringComparison.OrdinalIgnoreCase)
                || property.Name.StartsWith(prefix + name + ".", StringComparison.OrdinalIgnoreCase));
            if (literal != null)
                return $"Torrent client path '{property.Name}' is ambiguous with literal ID '{literal}'. Edit config.toml or supply the complete TorrentClient object.";
            if (property.Name.Length == prefix.Length + id.Length && property.Value.Type != JTokenType.Null && property.Value is not JObject)
                return "Each torrent client entry must be an object.";
        }

        var duplicate = ids.Concat(paths.Select(path => path.Id)).Distinct(StringComparer.Ordinal)
            .GroupBy(id => id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Skip(1).Any());
        if (duplicate != null)
            return $"Torrent client IDs are case-insensitive; do not use multiple case variants for '{duplicate.Key}' in one request.";
        if (root != null && changes.Properties().TakeWhile(p => p != root).Any(p => p.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return "A complete TorrentClient object must precede dotted torrent client changes in the same request.";

        string CanonicalId(string id) =>
            config.TorrentClients.Keys.FirstOrDefault(name => name.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? id;

        if (replacement != null)
            foreach (var property in replacement.Properties().ToArray())
            {
                var canonical = CanonicalId(property.Name);
                if (canonical != property.Name) property.Replace(new JProperty(canonical, property.Value.DeepClone()));
            }
        foreach (var (property, id) in paths)
        {
            var canonical = prefix + CanonicalId(id) + property.Name[(prefix.Length + id.Length)..];
            if (canonical != property.Name) property.Replace(new JProperty(canonical, property.Value.DeepClone()));
        }
        if (root != null && root.Name != section) root.Replace(new JProperty(section, root.Value.DeepClone()));
        return null;
    }

    internal static string TorrentClientEnvironmentPrefix(string id)
        => "TORRENTARR_CLIENT_" + string.Concat(id.Select(c => char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_')) + "_";

    public static bool IsPersistedClientIdSafe(string id)
    {
        var remaining = id.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out var consumed) != OperationStatus.Done) return false;
            remaining = remaining[consumed..];
        }
        // Existing durable timer/receipt keys use ToUpperInvariant, which is not ordinal case folding for every Unicode scalar.
        return id.Equals(id.ToUpperInvariant(), StringComparison.OrdinalIgnoreCase);
    }

    public static string? PersistedClientIdentityError(TorrentarrConfig config)
    {
        var collision = config.TorrentClients.Keys.GroupBy(id => id.ToUpperInvariant(), StringComparer.Ordinal)
            .FirstOrDefault(group => group.Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any());
        if (collision != null) return "Distinct torrent client IDs share a persisted automation identity. Use distinct safe names; preserve existing timer and receipt records for manual reconciliation.";
        return config.TorrentClients.Keys.Any(id => !IsPersistedClientIdSafe(id))
            ? "A torrent client ID cannot safely represent its persisted automation identity. Use a well-formed Unicode name whose uppercase is ordinal-equivalent; preserve existing timer and receipt records for manual reconciliation."
            : null;
    }

    internal static string? DuplicateTorrentClientIdError(TorrentarrConfig config)
    {
        if (config.TorrentClients.Keys.Any(string.IsNullOrWhiteSpace)) return "A torrent client requires a non-blank instance ID.";
        var sameSection = config.TorrentClients.Keys
            .GroupBy(id => id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Skip(1).Any());
        if (sameSection != null) return $"Torrent client instance '{sameSection.Key}' is declared more than once (IDs are case-insensitive).";
        var invalid = config.TorrentClients.Keys.FirstOrDefault(id => id.Contains('|'));
        if (invalid != null) return $"Torrent client instance '{invalid}' cannot contain '|'; it is reserved as a persisted state delimiter.";
        if (PersistedClientIdentityError(config) is { } identityError) return identityError;

        string[] fields = ["TYPE", "DISABLED", "AUTO_RESUME", "HOST", "PORT", "USERNAME", "PASSWORD"];
        var collision = config.TorrentClients.Keys.GroupBy(TorrentClientEnvironmentPrefix, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Skip(1).Any()
                && fields.Any(field => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(group.Key + field))));
        return collision == null ? null
            : $"Torrent client environment overrides are ambiguous for {string.Join(", ", collision.Select(id => $"'{id}'"))} ({collision.Key}*). Rename one client or remove the overlapping overrides.";
    }

    public static (bool Ok, string? Error) ValidateTorrentClients(TorrentarrConfig config)
    {
        if (DuplicateTorrentClientIdError(config) is { } duplicate) return (false, duplicate);
        if (ConfigurationLoader.ObsoleteClientEnvironmentError(config) is { } obsoleteError) return (false, obsoleteError);
        foreach (var (id, client) in config.GetAllTorrentClients())
        {
            if (client.CategorySeeding.MinimumReportedSeeders < 0 || client.CategorySeeding.MinimumUploadInactivitySeconds < 0
                || client.CategorySeeding.Categories.Any(category => category.MinimumReportedSeeders < 0 || category.MinimumUploadInactivitySeconds < 0))
                return (false, $"Torrent client '{id}': retirement thresholds must be zero or positive.");
            if (string.IsNullOrWhiteSpace(client.Type)) return (false, $"Torrent client '{id}' requires a Type.");
            if (client.AuthMode is not ("legacy" or "api-key"))
                return (false, $"Torrent client '{id}' has an unknown AuthMode.");
            if (!client.Disabled && client.AuthMode == "api-key" && !IsQBitApiKey(client.APIKey))
                return (false, $"Torrent client '{id}' requires a qBittorrent API key starting with qbt_.");
            foreach (var tracker in client.Trackers)
            {
                var protectionError = TrackerProtectionValidation.Validate(tracker.Protection);
                if (protectionError != null) return (false, $"Torrent client '{id}': {protectionError}");
            }
            var storageError = StorageConfigMigration.Validate(client) ?? MaintenanceConfigValidation.Validate(client.Maintenance)
                ?? MaintenanceConfigValidation.ValidateTagSettings(client.Maintenance) ?? StorageConfigurationValidation.Validate(client);
            if (storageError != null) return (false, $"Torrent client '{id}': {storageError}");
        }
        return (true, null);
    }

    public static bool IsQBitApiKey(string? value) => value is { Length: 32 }
        && value.StartsWith("qbt_", StringComparison.Ordinal) && value.Skip(4).All(char.IsAsciiLetterOrDigit);

    public static string? ValidateCorsOrigins(WebUIConfig webui)
    {
        const string error = "CorsAllowedOrigins must contain HTTP(S) origins with a host and optional port, without wildcards, credentials, paths or trailing slashes.";
        if (webui.CorsAllowedOrigins == null) return error;
        foreach (var origin in webui.CorsAllowedOrigins)
            if (string.IsNullOrWhiteSpace(origin) || origin.Trim() != origin || origin.Contains('*')
                || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || string.IsNullOrEmpty(uri.Host) || !uri.IsWellFormedOriginalString() || uri.UserInfo.Length > 0
                || uri.AbsolutePath != "/" || origin.EndsWith('/') || uri.Query.Length > 0 || uri.Fragment.Length > 0
                || origin.AsSpan(origin.IndexOf("://", StringComparison.Ordinal) + 3).IndexOfAny('/', '?', '#') >= 0)
                return error;
        return null;
    }

    public static string? ValidateOidc(WebUIConfig webUi)
    {
        if (!webUi.OIDCEnabled || webUi.AuthDisabled) return null;
        if (webUi.OIDC is not { } oidc)
            return "OIDC requires a WebUI.OIDC section.";
        if (!oidc.RequireHttpsMetadata || !Uri.TryCreate(oidc.Authority, UriKind.Absolute, out var authority)
            || authority.Scheme != Uri.UriSchemeHttps || authority.UserInfo.Length != 0
            || authority.Query.Length != 0 || authority.Fragment.Length != 0)
            return "OIDC requires an HTTPS authority URL and HTTPS metadata.";
        if (string.IsNullOrWhiteSpace(oidc.ClientId) || string.IsNullOrWhiteSpace(oidc.AdminClaimType)
            || string.IsNullOrWhiteSpace(oidc.AdminClaimValue))
            return "OIDC requires a client ID, admin claim type, and admin claim value.";
        if (!(oidc.Scopes ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("openid"))
            return "OIDC scopes must include openid.";
        var callback = oidc.CallbackPath ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(callback, @"\A(/[a-zA-Z0-9_-]+)+\z"))
            return "OIDC requires a dedicated callback path without a trailing slash.";
        var root = callback.Split('/')[1].ToLowerInvariant();
        if (root is "web" or "api" or "login" or "ui" or "health" or "assets" or "swagger")
            return "The OIDC callback path conflicts with a Torrentarr route.";
        return null;
    }

    public static string? ValidateProtection(TorrentarrConfig config)
    {
        foreach (var (id, client) in config.GetAllTorrentClients())
        {
            var defaults = client.CategorySeeding;
            if (defaults.RemoveTorrent is not (null or -1 or 1 or 2 or 3 or 4)) return $"Torrent client '{id}': invalid removal mode.";
            if (TrackerProtectionValidation.Validate(defaults.Protection) is { } error) return $"Torrent client '{id}': {error}";
            var overrideCategories = defaults.Categories.Select(category => CategoryPathHelper.SeedingOverrideCategory(category.Name)).ToArray();
            if (overrideCategories.Where(category => category.Length > 0).GroupBy(category => category, StringComparer.Ordinal).Any(group => group.Skip(1).Any()))
                return $"Torrent client '{id}': duplicate category seeding overrides.";
            var categories = overrideCategories
                .Concat(config.ArrInstances.Values.Select(arr => CategoryPathHelper.NormalizeCategory(arr.Category)))
                .Prepend("").Distinct(StringComparer.Ordinal);
            foreach (var category in categories)
            {
                var categoryOverride = CategoryPathHelper.FindSeedingOverride(defaults, category, client.MatchSubcategories);
                if (categoryOverride?.RemoveTorrent is not (null or -1 or 1 or 2 or 3 or 4)) return $"Category '{category}': invalid removal mode.";
                var inherited = ProtectionOverrideConfig.Merge(defaults.Protection, categoryOverride?.Protection);
                if (TrackerProtectionValidation.Validate(inherited) is { } categoryError) return $"Category '{category}': {categoryError}";
                foreach (var rule in TrackerRules.ForTorrent(config, new TorrentInfo { ClientInstanceId = id, Category = category }))
                {
                    var resolved = ProtectionOverrideConfig.Merge(inherited, rule.Protection);
                    if (TrackerProtectionValidation.ValidateResolved(resolved?.Resolve()) is { } ruleError) return $"Tracker '{rule.Name ?? TrackerRules.Host(rule.Uri)}' on '{id}', category '{category}': {ruleError}";
                }
            }
        }
        foreach (var (id, arr) in config.ArrInstances)
        {
            if (!double.IsFinite(arr.Torrent.StallMinimumDownloadSpeed) || arr.Torrent.StallMinimumDownloadSpeed < 0)
                return $"Integration '{id}': StallMinimumDownloadSpeed must be a finite, nonnegative number.";
            if (arr.Torrent.MetadataStallMinutes < 0)
                return $"Integration '{id}': MetadataStallMinutes must be zero or positive.";
            if (arr.Search.UnsuccessfulSearchRestMinutes is < 0 or > 10080)
                return $"Integration '{id}': unsuccessful-search rest must be between zero and 10080 minutes.";
            if (arr.Search.IncludeTags.Concat(arr.Search.ExcludeTags).Any(tag => string.IsNullOrWhiteSpace(tag) || tag.Length > 100)
                || arr.Search.IncludeTags.Count > 100 || arr.Search.ExcludeTags.Count > 100)
                return $"Integration '{id}': search tags must be nonempty labels, at most 100 labels of 100 characters.";
            if (arr.Search.RequireRadarrAvailability && !arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase))
                return $"Integration '{id}': the availability gate is supported only for Radarr.";
            if (SearchQuietHours.Validate(arr.Search) is { } quietError)
                return $"Integration '{id}': {quietError}";
            if (arr.Search.RecentGrabCooldownMinutes < 0 || arr.Search.ActiveDownloadCeiling < 0)
                return $"Integration '{id}': RecentGrabCooldownMinutes and ActiveDownloadCeiling must be zero or positive.";
            if (arr.Torrent.SeedingMode?.RemoveTorrent is not (null or -1 or 1 or 2 or 3 or 4))
                return $"Integration '{id}': invalid RemoveTorrent mode.";
        }

        foreach (var rule in TrackerRules.All(config))
            if (rule.RemoveTorrent is not (null or -1 or 1 or 2 or 3 or 4)) return "Invalid tracker removal mode.";
        return null;
    }

    public static string? SharedFileFilterSourceError(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 2048 || source.Any(char.IsControl))
            return "Shared list source must contain at most 2048 printable characters.";
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && !uri.IsFile)
            return uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 && uri.UserInfo.Length == 0
                && uri.Query.Length == 0 && uri.Fragment.Length == 0
                ? null : "Use an HTTPS URL on port 443 with no credentials, query, or fragment.";
        var segments = source.Split(['/', '\\']);
        return segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.Contains(':'))
            ? "Use a relative list path below the Torrentarr data directory." : null;
    }

    public static bool IsConflictingSpecialCategory(TorrentarrConfig config, string? observedCategory)
    {
        var failed = CategoryPathHelper.MatchesSpecialCategory(observedCategory, config.Settings.FailedCategory);
        var recheck = CategoryPathHelper.MatchesSpecialCategory(observedCategory, config.Settings.RecheckCategory);
        if (!failed && !recheck) return false;
        return failed && recheck
            || config.ArrInstances.Values.Any(arr => CategoryPathHelper.NormalizeCategory(arr.Category) == observedCategory)
            || config.GetAllTorrentClients().Values.Any(client =>
                client.ManagedCategories.Any(category => CategoryPathHelper.NormalizeCategory(category) == observedCategory));
    }

    public static string? SpecialCategoryCollisionError(TorrentarrConfig config)
    {
        if (CategoryPathHelper.MatchesSpecialCategory(config.Settings.FailedCategory, config.Settings.RecheckCategory))
            return "FailedCategory and RecheckCategory must identify different native torrent categories.";
        if (IsConflictingSpecialCategory(config, config.Settings.FailedCategory))
            return "FailedCategory conflicts with an Arr or torrent client managed category.";
        if (IsConflictingSpecialCategory(config, config.Settings.RecheckCategory))
            return "RecheckCategory conflicts with an Arr or torrent client managed category.";
        return null;
    }

    public static (bool Ok, string? Error) ValidateAll(TorrentarrConfig config)
    {
        if (ArrIdentityError(config) is { } identityError) return (false, identityError);
        if (SpecialCategoryCollisionError(config) is { } specialError) return (false, specialError);
        if (config.Settings.HistoryRetentionDays <= 0)
            return (false, "History retention must be a positive number of days.");
        var shared = config.Settings.SharedFileFilters;
        if (shared == null || shared.Count > 32 || shared.Any(item => item == null
            || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 80 || item.Name.Any(char.IsControl)
            || SharedFileFilterSourceError(item.Source) != null)
            || shared.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != shared.Count)
            return (false, "Shared file filter lists require up to 32 unique printable names and safe relative-file or HTTPS source syntax.");
        if (config.ArrInstances.Values.Any(arr => arr.Torrent.SharedFileFilters == null
            || arr.Torrent.SharedFileFilters.Count > 32
            || arr.Torrent.SharedFileFilters.Distinct(StringComparer.Ordinal).Count() != arr.Torrent.SharedFileFilters.Count
            || arr.Torrent.SharedFileFilters.Any(name => !shared.Any(item => item.Name == name))))
            return (false, "Arr shared file filter references must name a configured list.");

        foreach (var (name, arr) in config.ArrInstances)
        {
            if (arr.ArrErrorCodesToBlocklist == null || arr.ArrErrorCodesToBlocklist.Any(value => value == null))
                return (false, $"Integration '{name}': Arr error codes to blocklist must contain only strings.");
            try { _ = new FileFilterMatcher(arr.Torrent); }
            catch (FileFilterMatcher.PatternException ex) { return (false, $"Integration '{name}': {ex.Message}"); }
        }
        foreach (var (name, arr) in config.ArrInstances)
            if (FailedTorrentRouting.Validate(config, arr) is { } routeError)
                return (false, $"Integration '{name}': {routeError}");
        if (ValidateProtection(config) is { } hnrError) return (false, hnrError);
        if (TrackerRules.Validate(config) is { } trackerError) return (false, trackerError);
        if (ValidateCorsOrigins(config.WebUI) is { } corsError) return (false, corsError);
        if (ValidateOidc(config.WebUI) is { } oidcError) return (false, oidcError);
        if (config.Settings.IssueAlertsEnabled && IssueAlertDestination(config.Settings) == null)
            return (false, "Issue alerts require an HTTP or HTTPS webhook destination without URL user information or a fragment.");
        if (config.Settings.IssueAlertTypes == null || config.Settings.IssueAlertTypes.Any(type => type is not ("worker" or "import" or "tracker")))
            return (false, "Issue alert types must be worker, import, or tracker.");
        if (WebUIListenerError(config.WebUI) is { } listenerError) return (false, listenerError);

        foreach (var (id, arr) in config.ArrInstances)
            foreach (var tracker in arr.Torrent.Trackers)
            {
                var error = TrackerProtectionValidation.Validate(tracker.Protection);
                if (error != null) return (false, $"Arr '{id}': {error}");
            }

        foreach (var check in new Func<TorrentarrConfig, (bool, string?)>[]
        {
            ValidateArrCategoryPaths,
            ValidateManagedCategoryPaths,
            ValidateArrManagedCategoryOverlap,
            ValidateTorrentClients
        })
        {
            var (ok, error) = check(config);
            if (!ok)
                return (false, error);
        }

        return (true, null);
    }

    public static Uri? IssueAlertDestination(SettingsConfig settings) =>
        Uri.TryCreate(settings.IssueAlertsSecretUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            ? uri : null;
}

using Newtonsoft.Json.Linq;
using Tomlyn.Model;

namespace Torrentarr.Core.Configuration;

/// <summary>One-time import of historical HnR settings; runtime policies have no legacy mode.</summary>
public static class UnifiedProtectionMigration
{
    public static readonly string[] RemovedKeys = ["HitAndRunMode", "HitAndRunClearMode", "MinSeedRatio",
        "MinSeedingTimeDays", "MinSeedingTime", "MinSeedTime", "HitAndRunMinimumDownloadPercent",
        "HitAndRunPartialSeedRatio", "TrackerUpdateBuffer", "RequireLegacyClearance", "PartialPolicy", "ThresholdInclusive"];

    private static bool IsInstanceMap(string name) => name.Equals("TorrentClient", StringComparison.OrdinalIgnoreCase)
        || name.Equals("TorrentClients", StringComparison.OrdinalIgnoreCase) || name.Equals("ArrInstances", StringComparison.OrdinalIgnoreCase);

    private static bool IsSearchSection(string? name) => string.Equals(name, "EntrySearch", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Search", StringComparison.OrdinalIgnoreCase);

    private static bool IsProfileMap(string name) => name.Equals("QualityProfileMappings", StringComparison.OrdinalIgnoreCase);

    public static string? RemovedInputError(JToken input)
    {
        return Visit(input, root: true);

        static string? Visit(JToken value, bool root = false, bool search = false, bool instanceMap = false)
        {
            if (value is JObject obj)
            {
                foreach (var property in obj.Properties())
                {
                    // Instance-map keys are literal IDs, not schema fields (including IDs containing dots).
                    if (instanceMap)
                    {
                        if (Visit(property.Value) is { } instanceError) return instanceError;
                        continue;
                    }
                    var parts = property.Name.Split('.');
                    var map = root && IsInstanceMap(parts[0]);
                    if (map && parts.Length == 1)
                    {
                        if (Visit(property.Value, instanceMap: true) is { } mapError) return mapError;
                        continue;
                    }
                    // For a dotted instance path, the first two segments are the map and its ID.
                    var fields = map ? parts.Skip(2).ToArray() : parts;
                    var profileKeys = search && fields.FirstOrDefault() is { } first && IsProfileMap(first)
                        || fields.Zip(fields.Skip(1)).Any(pair => IsSearchSection(pair.First) && IsProfileMap(pair.Second));
                    if (profileKeys) continue;
                    if (RemovedKeys.Contains(fields.LastOrDefault(), StringComparer.OrdinalIgnoreCase))
                        return $"'{property.Name}' was removed. Reload configuration and use Protection settings; incomplete torrents at the threshold are always preserved.";
                    if (Visit(property.Value, search: IsSearchSection(fields.LastOrDefault())) is { } error) return error;
                }
            }
            else if (value is JArray array)
                foreach (var child in array)
                    if (Visit(child) is { } error) return error;
            return null;
        }
    }

    private static object? Value(TomlTable table, string key) => table.TryGetValue(key, out var value) ? value : null;

    public static bool Migrate(TomlTable root, bool oldSchema = true)
    {
        var changed = false;
        void Visit(object? value, bool root = false, bool search = false)
        {
            if (value is TomlTable table)
            {
                // Visit children first: a Protection table's removed keys are handled by its owner.
                foreach (var (key, child) in table.ToArray())
                {
                    if (root && IsInstanceMap(key) && child is TomlTable instances)
                    {
                        // Each key is a literal instance ID, even when it resembles a retired field.
                        foreach (var instance in instances.Values) Visit(instance);
                    }
                    else if (key != "Protection" && !(search && IsProfileMap(key)))
                        Visit(child, search: IsSearchSection(key));
                }
                var historical = RemovedKeys.Any(table.ContainsKey);
                var protection = table.TryGetValue("Protection", out var existing) ? existing as TomlTable : null;
                if (existing != null && protection == null) throw new InvalidDataException("Protection must be a table.");
                var legacy = protection?.TryGetValue("RequireLegacyClearance", out var useLegacy) == true && Convert.ToBoolean(useLegacy);
                if (historical || legacy)
                {
                    var translate = protection == null || legacy;
                    protection ??= new TomlTable();
                    if (translate)
                    {
                        var modeValue = Value(table, "HitAndRunClearMode") ?? Value(table, "HitAndRunMode");
                        var mode = modeValue is bool flag ? flag ? "and" : "disabled" : modeValue?.ToString()?.Trim().ToLowerInvariant();
                        mode = mode switch { "true" => "and", "false" => "disabled", _ => mode };
                        if (mode != null)
                        {
                            if (mode is not ("disabled" or "and" or "or" or "time" or "ratio"))
                                throw new InvalidDataException("Cannot migrate unknown HnR mode.");
                            protection["Enabled"] = mode != "disabled";
                            if (mode != "disabled")
                            {
                                protection["CompletionMode"] = mode;
                                protection["AllowClientRatioClearance"] = mode is "and" or "or" or "ratio";
                            }
                        }
                        if (table.TryGetValue("MinSeedRatio", out var ratio)) protection["MinimumRatio"] = ratio;
                        var days = Value(table, "MinSeedingTimeDays") ?? Value(table, "MinSeedingTime");
                        if (days == null && table.TryGetValue("MinSeedTime", out var alias))
                        {
                            var amount = Convert.ToDouble(alias);
                            days = amount >= 86400 ? (long)amount / 86400 : amount;
                        }
                        if (days != null) protection["MinimumSeedHours"] = Convert.ToInt32(days) * 24.0;
                        if (table.TryGetValue("HitAndRunMinimumDownloadPercent", out var threshold)) protection["DownloadThresholdPercent"] = threshold;
                        if (table.TryGetValue("TrackerUpdateBuffer", out var buffer))
                            protection["AdditionalSeedHours"] = Convert.ToDouble(Value(protection, "AdditionalSeedHours") ?? 6.0)
                                + DurationParser.ParseToSeconds(buffer, 0) / 3600.0;
                    }
                    else if (!protection.ContainsKey("Enabled")) protection["Enabled"] = true;
                    table["Protection"] = protection;
                    foreach (var key in RemovedKeys) table.Remove(key);
                    changed = true;
                }
                if (protection != null)
                {
                    changed |= MigrateNamedPreset(protection);
                    if (oldSchema && existing != null && !legacy && !protection.ContainsKey("Enabled"))
                    { protection["Enabled"] = true; changed = true; }
                    foreach (var key in new[] { "RequireLegacyClearance", "PartialPolicy", "ThresholdInclusive" })
                        changed |= protection.Remove(key);
                }
            }
            else if (value is IEnumerable<object> items)
                foreach (var child in items) Visit(child);
        }
        Visit(root, root: true);
        return changed;
    }

    private static bool MigrateNamedPreset(TomlTable protection)
    {
        // Compatibility only: convert policies users already selected, never create new ones.
        var preset = Value(protection, "Policy") as string;
        if (preset is not ("onlyencodes" or "torrentleech-power")) return false;

        var timeOnly = preset == "onlyencodes";
        protection["Policy"] = "custom";
        protection["CompletionMode"] = timeOnly ? "time" : Value(protection, "CompletionMode") ?? "or";
        AtLeast("MinimumSeedHours", timeOnly ? 48.0 : 192.0);
        if (Value(protection, "DownloadThresholdPercent") is not { } threshold || Convert.ToDouble(threshold) > 10)
            protection["DownloadThresholdPercent"] = 10.0;
        protection["RequireActiveSeedingDuringGrace"] = timeOnly;
        if (timeOnly)
        {
            protection["AllowClientRatioClearance"] = false;
            protection.TryAdd("FulfillmentHours", 168.0);
        }
        else
            AtLeast("MinimumRatio", 1.0);
        return true;

        void AtLeast(string key, double minimum)
        {
            var configured = Convert.ToDouble(Value(protection, key) ?? 0);
            if (configured >= 0 && configured < minimum) protection[key] = minimum;
        }
    }
}

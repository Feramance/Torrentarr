using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Core.Configuration;

public static class MaintenanceConfigValidation
{
    public static string? Validate(MaintenanceConfig? config)
    {
        if (config == null || config.PathMappings == null)
            return "Maintenance collections must be lists, not null.";
        if (config.Scope is not ("managed" or "all" or "explicit")) return "Maintenance.Scope must be managed, all, or explicit.";
        if (!ValidSchedule(config.Schedule)) return "Maintenance.Schedule must be a valid five-field cron expression (UTC).";
        if (config.Orphans == null || config.Hardlinks == null || config.Unregistered == null || config.Repair == null
            || config.RecycleBin == null || config.AutomaticManagement == null)
            return "Maintenance operation settings must not be null.";
        if (config.PlanTtlMinutes < 1 || config.MinimumTorrentAgeMinutes < 0
            || config.Orphans.MinimumAgeMinutes < 0 || config.Orphans.MaxFilesPerRun < 0
            || config.Unregistered.GraceMinutes < 0 || config.Unregistered.MaxPerTrackerPerRun < 0
            || config.Repair.MaxPerRun < 0 || config.RecycleBin.RetentionDays < 0 || config.RecycleBin.MaxTorrentMovesPerRun < 0)
            return "Maintenance ages, retention, and per-run limits must be non-negative; preview TTL must be positive.";
        if (config.CategoryTransitions == null || config.CategoryMappings == null || config.TrackerAssignments == null
            || config.ExplicitCategories == null || config.ExcludedCategories == null || config.ExcludedTags == null
            || config.Hardlinks.LibraryRoots == null || config.Hardlinks.IgnoredRoots == null
            || config.Orphans.ExcludePatterns == null || config.Hardlinks.Categories == null || config.Hardlinks.ExcludedTags == null
            || config.AutomaticManagement.IgnoredTags == null || config.Unregistered.Messages == null)
            return "Maintenance collections must be lists, not null.";
        if (config.CategoryTransitions.Any(rule => rule == null || string.IsNullOrWhiteSpace(rule.From) || string.IsNullOrWhiteSpace(rule.To) || rule.DelayMinutes < 0))
            return "Category transitions require From, To, and a non-negative delay.";
        if (config.CategoryMappings.Any(rule => rule == null || !NativeClientPath.TryNormalize(rule.ClientPath, out _) || string.IsNullOrWhiteSpace(rule.Category)))
            return "Category mappings require an absolute client save path without traversal and a category.";
        if (config.TrackerAssignments.Any(rule => rule == null || string.IsNullOrWhiteSpace(rule.TrackerContains) || rule.Tags == null))
            return "Tracker assignments require tracker matching text and a tags list.";
        if (config.Operations == null || config.ErrorRecovery == null) return "Maintenance operation policies and recovery must not be null.";
        foreach (var (name, policy) in config.Operations)
        {
            if (!Enum.TryParse<Torrentarr.Core.Models.MaintenanceOperation>(name, out var operation) || !Enum.IsDefined(operation) || policy == null)
                return "Unknown maintenance operation policy.";
            if (policy.Scope is not ("inherit" or "all" or "managed" or "explicit")) return "Invalid operation scope.";
            if (policy.ExecutionMode is not ("manual" or "automatic")) return "Invalid operation execution mode.";
            if (policy.Schedule == null || policy.Schedule.Length > 0 && !ValidSchedule(policy.Schedule)) return "Invalid operation schedule (UTC cron).";
            if (policy.MaxActionsPerRun < 0 || policy.IncludedCategories == null || policy.ExcludedCategories == null || policy.ExcludedTags == null)
                return "Invalid operation scope or action cap.";
        }
        var recovery = config.ErrorRecovery;
        if (recovery.Outcome is not ("keep" or "recycle") || recovery.States == null || recovery.MaxRepairAttempts < 1
            || recovery.MaxPerRun < 0 || recovery.RetryMinutes < 1 || recovery.RecheckTimeoutMinutes < 1 || recovery.SustainedFailureMinutes < 1 || recovery.HealthyResetMinutes < 1)
            return "Invalid error recovery policy.";
        if (config.Orphans.ScanRoots == null || config.Orphans.MaxInspectedFilesPerRun < 1 || config.Hardlinks.MaxInspectedTorrentsPerRun < 1 || config.Hardlinks.MaxInspectedEntriesPerRun is < 1 or > 1000000 || config.RecycleBin.MaxFilesDeletedPerRun < 0)
            return "Invalid scan roots or inspection/deletion cap.";
        if (config.Orphans.ScanRoots.Any(root => !config.PathMappings.Any(m => m != null && m.LocalPath == root)))
            return "Each orphan scan root must match an explicit local path mapping.";
        if (config.Hardlinks.LibraryRoots.Concat(config.Hardlinks.IgnoredRoots).Any(root =>
            string.IsNullOrWhiteSpace(root) || !config.PathMappings.Any(mapping => mapping != null && mapping.LocalPath == root)))
            return "Each hardlink library or ignored root must match an explicit local path mapping.";
        if (config.Hardlinks.LibraryRoots.Count > 32 || config.Hardlinks.IgnoredRoots.Count > 32)
            return "Hardlink audits support at most 32 library and ignored roots.";
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (mapping, index) in config.PathMappings.Select((value, index) => (value, index)))
        {
            if (mapping == null || mapping.ClientPath == null || mapping.LocalPath == null) return $"PathMappings[{index}] requires both paths.";
            if (!NativeClientPath.TryNormalize(mapping.ClientPath, out var prefix))
                return $"PathMappings[{index}].ClientPath must be absolute without traversal segments.";
            if (!StorageConfigMigration.TryNormalizeLocalPath(mapping.LocalPath, out _))
                return $"PathMappings[{index}].LocalPath must be absolute on the Torrentarr host without traversal segments.";
            if (!roots.Add(NativeClientPath.IsWindows(prefix) ? prefix.ToUpperInvariant() : prefix))
                return $"PathMappings[{index}].ClientPath duplicates another mapping.";
        }
        return null;
    }

    public static string? NormalizeSingleTag(string? name)
        => string.IsNullOrWhiteSpace(name) || name.Contains(',') ? null : name.Trim();

    public static string? TagSettingError(MaintenanceConfig config, MaintenanceOperation operation) => operation switch
    {
        MaintenanceOperation.HardlinkAudit when NormalizeSingleTag(config.Hardlinks.Tag) == null
            && (MaintenanceRequirements.Enabled(operation, config) || !string.IsNullOrWhiteSpace(config.Hardlinks.Tag))
            => "Maintenance.Hardlinks.Tag must contain one non-blank tag without commas.",
        MaintenanceOperation.PrivateTagging when !string.IsNullOrWhiteSpace(config.AutomaticManagement.PrivateTag)
            && NormalizeSingleTag(config.AutomaticManagement.PrivateTag) == null
            => "Maintenance.AutomaticManagement.PrivateTag must contain one tag without commas, or be empty.",
        MaintenanceOperation.TrackerErrorTagging when !string.IsNullOrWhiteSpace(config.AutomaticManagement.TrackerErrorTag)
            && NormalizeSingleTag(config.AutomaticManagement.TrackerErrorTag) == null
            => "Maintenance.AutomaticManagement.TrackerErrorTag must contain one tag without commas, or be empty.",
        _ => null
    };

    // Saves and reviewed drafts reject new ambiguous values; old disk configs remain loadable for repair.
    public static string? ValidateTagSettings(MaintenanceConfig config)
        => TagSettingError(config, MaintenanceOperation.HardlinkAudit)
            ?? TagSettingError(config, MaintenanceOperation.PrivateTagging)
            ?? TagSettingError(config, MaintenanceOperation.TrackerErrorTagging);

    private static bool ValidSchedule(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return false;
        var fields = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        (int Min, int Max)[] bounds = [(0, 59), (0, 23), (1, 31), (1, 12), (0, 7)];
        return fields.Length == 5 && fields.Select((field, index) => field.Split(',').All(part =>
        {
            var match = System.Text.RegularExpressions.Regex.Match(part, @"^(\*|[0-9]+(?:-[0-9]+)?)(?:/([0-9]+))?$");
            if (!match.Success || match.Groups[2].Success && (!int.TryParse(match.Groups[2].Value, out var step) || step <= 0)) return false;
            if (match.Groups[1].Value == "*") return true;
            var range = match.Groups[1].Value.Split('-');
            return int.TryParse(range[0], out var start) && int.TryParse(range[^1], out var end)
                && start >= bounds[index].Min && end <= bounds[index].Max && start <= end;
        })).All(valid => valid);
    }

}

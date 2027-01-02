using Tomlyn.Serialization;
using Torrentarr.Core.Models;

namespace Torrentarr.Core.Configuration;

public class MaintenanceOperationPolicy
{
    public bool? Enabled { get; set; }
    public string Scope { get; set; } = "inherit";
    public string ExecutionMode { get; set; } = "manual";
    public string Schedule { get; set; } = "";
    public List<string> IncludedCategories { get; set; } = [];
    public List<string> ExcludedCategories { get; set; } = [];
    public List<string> ExcludedTags { get; set; } = [];
    public int? MaxActionsPerRun { get; set; }
    // Explicit opt-in; only duplicate reconciliation uses this policy.
    public bool? AllowPublicDedupMerge { get; set; }

    internal MaintenanceOperationPolicy WithEnabled(bool enabled)
    {
        var copy = (MaintenanceOperationPolicy)MemberwiseClone();
        copy.Enabled = enabled;
        return copy;
    }
}

public class ErrorRecoveryConfig
{
    [TomlIgnore(Condition = Tomlyn.TomlIgnoreCondition.WhenWriting)]
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Enabled { get; set; }
    public string Outcome { get; set; } = "keep";
    public List<string> States { get; set; } = ["error", "missingFiles"];
    public int MaxRepairAttempts { get; set; } = 1;
    public int MaxPerRun { get; set; } = 2;
    public int RetryMinutes { get; set; } = 10;
    public int RecheckTimeoutMinutes { get; set; } = 60;
    public int SustainedFailureMinutes { get; set; } = 1440;
    public int HealthyResetMinutes { get; set; } = 60;

    internal ErrorRecoveryConfig WithoutLegacyEnablement()
    {
        if (!Enabled) return this;
        var copy = (ErrorRecoveryConfig)MemberwiseClone();
        copy.Enabled = false;
        return copy;
    }
}

public record TrackerProtectionConfig
{
    public string Policy { get; set; } = "custom";
    public double MinimumSeedHours { get; set; } = 48;
    public double MinimumRatio { get; set; } = 1;
    public bool AllowClientRatioClearance { get; set; }
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    public bool RequireActiveSeedingDuringGrace { get; set; }
    public bool Enabled { get; set; } = true;
    public string CompletionMode { get; set; } = "or";
    public double DownloadThresholdPercent { get; set; } = 10;
    public double? FulfillmentHours { get; set; }
    public string DeadlineStart { get; set; } = "added";
    public double AdditionalSeedHours { get; set; } = 6;
    public int AccountingGraceMinutes { get; set; } = 60;
    public double RecoveryReserveHours { get; set; } = 6;
}

public class ProtectionOverrideConfig
{
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? Policy { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public double? MinimumSeedHours { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public double? MinimumRatio { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public bool? AllowClientRatioClearance { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public bool? RequireActiveSeedingDuringGrace { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public bool? Enabled { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? CompletionMode { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public double? DownloadThresholdPercent { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public double? FulfillmentHours { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? DeadlineStart { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public double? AdditionalSeedHours { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public int? AccountingGraceMinutes { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public double? RecoveryReserveHours { get; set; }

    public TrackerProtectionConfig Resolve(TrackerProtectionConfig? inherited = null)
    {
        var defaults = inherited ?? new TrackerProtectionConfig();
        return new()
        {
            Policy = Policy ?? defaults.Policy,
            MinimumSeedHours = MinimumSeedHours ?? defaults.MinimumSeedHours,
            MinimumRatio = MinimumRatio ?? defaults.MinimumRatio,
            AllowClientRatioClearance = AllowClientRatioClearance ?? defaults.AllowClientRatioClearance,
            RequireActiveSeedingDuringGrace = RequireActiveSeedingDuringGrace ?? defaults.RequireActiveSeedingDuringGrace,
            Enabled = Enabled ?? defaults.Enabled,
            CompletionMode = CompletionMode ?? defaults.CompletionMode,
            DownloadThresholdPercent = DownloadThresholdPercent ?? defaults.DownloadThresholdPercent,
            FulfillmentHours = FulfillmentHours ?? defaults.FulfillmentHours,
            DeadlineStart = DeadlineStart ?? defaults.DeadlineStart,
            AdditionalSeedHours = AdditionalSeedHours ?? defaults.AdditionalSeedHours,
            AccountingGraceMinutes = AccountingGraceMinutes ?? defaults.AccountingGraceMinutes,
            RecoveryReserveHours = RecoveryReserveHours ?? defaults.RecoveryReserveHours,
        };
    }

    public static ProtectionOverrideConfig? Merge(ProtectionOverrideConfig? inherited, ProtectionOverrideConfig? overrides)
    {
        if (overrides == null) return inherited;
        if (inherited == null) return overrides;
        return new()
        {
            Policy = overrides.Policy ?? inherited.Policy,
            MinimumSeedHours = overrides.MinimumSeedHours ?? inherited.MinimumSeedHours,
            MinimumRatio = overrides.MinimumRatio ?? inherited.MinimumRatio,
            AllowClientRatioClearance = overrides.AllowClientRatioClearance ?? inherited.AllowClientRatioClearance,
            RequireActiveSeedingDuringGrace = overrides.RequireActiveSeedingDuringGrace ?? inherited.RequireActiveSeedingDuringGrace,
            Enabled = overrides.Enabled ?? inherited.Enabled,
            CompletionMode = overrides.CompletionMode ?? inherited.CompletionMode,
            DownloadThresholdPercent = overrides.DownloadThresholdPercent ?? inherited.DownloadThresholdPercent,
            FulfillmentHours = overrides.FulfillmentHours ?? inherited.FulfillmentHours,
            DeadlineStart = overrides.DeadlineStart ?? inherited.DeadlineStart,
            AdditionalSeedHours = overrides.AdditionalSeedHours ?? inherited.AdditionalSeedHours,
            AccountingGraceMinutes = overrides.AccountingGraceMinutes ?? inherited.AccountingGraceMinutes,
            RecoveryReserveHours = overrides.RecoveryReserveHours ?? inherited.RecoveryReserveHours,
        };
    }
}

public static class MaintenancePolicies
{
    public static MaintenanceOperationPolicy? Get(MaintenanceConfig config, MaintenanceOperation operation)
        => config.Operations.GetValueOrDefault(operation.ToString());
    public static string Mode(MaintenanceConfig config, MaintenanceOperation operation)
        => Get(config, operation)?.ExecutionMode ?? "manual";
    public static string Schedule(MaintenanceConfig config, MaintenanceOperation operation)
        => Get(config, operation) is { Schedule.Length: > 0 } policy ? policy.Schedule : Get(config, operation) == null && operation == MaintenanceOperation.ErrorRecovery ? SuggestedSchedule(operation) : config.Schedule;
    public static string SuggestedSchedule(MaintenanceOperation operation) => operation switch
    {
        MaintenanceOperation.ErrorRecovery => "*/5 * * * *",
        MaintenanceOperation.CategoryReconcile => "*/15 * * * *",
        MaintenanceOperation.OrphanScan => "15 3 * * *",
        MaintenanceOperation.HardlinkAudit => "15 4 * * *",
        MaintenanceOperation.RecycleRetention => "45 4 * * *",
        _ => "*/30 * * * *"
    };
}

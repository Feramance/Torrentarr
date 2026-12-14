namespace Torrentarr.Core.Configuration;

public static class TrackerProtectionValidation
{
    public static string? Validate(ProtectionOverrideConfig? config) => ValidateResolved(config?.Resolve(), requirements: false);

    public static string? ValidateResolved(TrackerProtectionConfig? config, bool requirements = true)
    {
        if (config == null) return null;
        if (config.Policy != "custom")
            return "Named tracker protection presets are no longer supported. Remove Protection.Policy (or set it to custom) and explicitly configure the tracker’s current protection requirements before starting Torrentarr.";
        if (config.CompletionMode is not ("time" or "ratio" or "and" or "or") || config.DeadlineStart is not ("added" or "completed"))
            return "Unknown tracker protection completion mode or deadline start.";
        double[] values = [config.MinimumSeedHours, config.MinimumRatio, config.DownloadThresholdPercent,
            config.AdditionalSeedHours, config.AccountingGraceMinutes, config.RecoveryReserveHours];
        if (values.Any(v => !double.IsFinite(v) || v < 0) || config.DownloadThresholdPercent > 100
            || config.MinimumSeedHours > 876000 || config.AdditionalSeedHours > 876000 || config.RecoveryReserveHours > 876000 || config.AccountingGraceMinutes > 52560000
            || config.FulfillmentHours.HasValue && (!double.IsFinite(config.FulfillmentHours.Value) || config.FulfillmentHours <= 0 || config.FulfillmentHours > 876000))
            return "Tracker protection durations and ratios must be finite and non-negative; fulfillment windows must be positive. Durations cannot exceed 100 years.";
        if (requirements && config.Enabled)
        {
            if (config.CompletionMode == "time" && config.MinimumSeedHours <= 0)
                return "Seeding time clearance requires a positive minimum seed time.";
            if (config.CompletionMode == "ratio" && (config.MinimumRatio <= 0 || !config.AllowClientRatioClearance))
                return "Ratio clearance requires a positive minimum ratio and explicit client ratio clearance.";
        }
        return null;
    }
}

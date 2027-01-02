using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;

namespace Torrentarr.Core.Services;

public static class MaintenanceRequirements
{
    public static bool Enabled(MaintenanceOperation operation, MaintenanceConfig config) => config.Enabled
        && (operation != MaintenanceOperation.RecycleRetention || config.RecycleBin.Enabled && config.RecycleBin.RetentionEnabled)
        && PolicyEnabled(operation, config);

    internal static bool PolicyEnabled(MaintenanceOperation operation, MaintenanceConfig config)
        => MaintenancePolicies.Get(config, operation)?.Enabled ?? (operation switch
        {
            MaintenanceOperation.OrphanScan => config.Orphans.Enabled,
            MaintenanceOperation.HardlinkAudit => config.Hardlinks.Enabled,
            MaintenanceOperation.UnregisteredCleanup => config.Unregistered.Enabled,
            MaintenanceOperation.AutomaticManagement => config.AutomaticManagement.Enabled,
            MaintenanceOperation.PrivateTagging => !string.IsNullOrWhiteSpace(config.AutomaticManagement.PrivateTag),
            MaintenanceOperation.TrackerErrorTagging => !string.IsNullOrWhiteSpace(config.AutomaticManagement.TrackerErrorTag),
            MaintenanceOperation.RepairPaused => config.Repair.Enabled,
            MaintenanceOperation.ErrorRecovery => config.ErrorRecovery.Enabled,
            MaintenanceOperation.DuplicateTorrentCleanup => false,
            _ => true
        });

    public static InventoryRequirements For(MaintenanceOperation operation, MaintenanceConfig config) => operation switch
    {
        MaintenanceOperation.OrphanScan => InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles | InventoryRequirements.GlobalOwnership,
        MaintenanceOperation.HardlinkAudit => InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles,
        MaintenanceOperation.UnregisteredCleanup or MaintenanceOperation.ErrorRecovery => InventoryRequirements.Metadata | InventoryRequirements.Trackers | InventoryRequirements.Properties,
        MaintenanceOperation.CategoryReconcile when config.TrackerAssignments.Count > 0 => InventoryRequirements.Metadata | InventoryRequirements.Trackers,
        MaintenanceOperation.CategoryReconcile or MaintenanceOperation.AutomaticManagement or MaintenanceOperation.RepairPaused => InventoryRequirements.Metadata,
        MaintenanceOperation.TrackerErrorTagging => InventoryRequirements.Metadata | InventoryRequirements.Trackers,
        MaintenanceOperation.PrivateTagging => InventoryRequirements.Metadata | InventoryRequirements.Properties,
        MaintenanceOperation.RecycleRetention => InventoryRequirements.None,
        MaintenanceOperation.DuplicateTorrentCleanup => InventoryRequirements.Metadata | InventoryRequirements.Trackers | InventoryRequirements.Properties
            | InventoryRequirements.Files | InventoryRequirements.LocalFiles | InventoryRequirements.GlobalOwnership,
        _ => InventoryRequirements.Metadata
    };

    public static bool MovesContent(MaintenanceActionKind kind) => kind is MaintenanceActionKind.QuarantineFile
        or MaintenanceActionKind.RecycleContent;
}

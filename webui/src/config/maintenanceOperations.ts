import type {
  MaintenanceAction,
  MaintenanceOperation,
  MaintenanceOperationResult,
} from "../api/types";

export const maintenanceCategories = [
  "Recovery",
  "Organization",
  "Storage",
] as const;
export const maintenanceOperations: {
  operation: MaintenanceOperation;
  title: string;
  category: (typeof maintenanceCategories)[number];
  group: string;
  description: string;
  paths: string[];
  essential: string[];
}[] = [
  {
    operation: "ErrorRecovery",
    title: "Error recovery",
    category: "Recovery",
    group: "Recovery",
    description:
      "Repair errored torrents and control what happens after confirmed failure.",
    paths: ["ErrorRecovery"],
    essential: ["ErrorRecovery.Outcome"],
  },
  {
    operation: "RepairPaused",
    title: "Paused-torrent repair",
    category: "Recovery",
    group: "Recovery",
    description:
      "Resume completed paused torrents or recheck incomplete downloads. Incomplete rechecks also count toward the per-client limit set in Error recovery.",
    paths: ["Repair"],
    essential: ["Repair.ResumeCompleted", "Repair.RecheckIncomplete"],
  },
  {
    operation: "UnregisteredCleanup",
    title: "Unregistered-torrent cleanup",
    category: "Recovery",
    group: "Recovery",
    description:
      "Remove eligible entries after sustained tracker rejection while keeping their files.",
    paths: ["Unregistered"],
    essential: ["Unregistered.CompletedOnly", "Unregistered.ParkIncomplete"],
  },
  {
    operation: "DuplicateTorrentCleanup",
    title: "Duplicate torrent reconciliation",
    category: "Organization",
    group: "Organization",
    description:
      "Remove an eligible duplicate torrent entry only after verifying its native payload, tracker obligations and retained torrent. Never deletes the files.",
    paths: [],
    essential: [],
  },
  {
    operation: "CategoryReconcile",
    title: "Category reconciliation",
    category: "Organization",
    group: "Organization",
    description:
      "Apply category mappings, completion transitions, and tracker assignments.",
    paths: ["CategoryMappings", "CategoryTransitions", "TrackerAssignments"],
    essential: [
      "CategoryMappings",
      "CategoryTransitions",
      "TrackerAssignments",
    ],
  },
  {
    operation: "AutomaticManagement",
    title: "Automatic torrent management",
    category: "Organization",
    group: "Organization",
    description:
      "Enable client automatic management for eligible torrents; category paths may relocate files.",
    paths: ["AutomaticManagement.IgnoredTags"],
    essential: [],
  },
  {
    operation: "PrivateTagging",
    title: "Private-torrent tagging",
    category: "Organization",
    group: "Organization",
    description: "Apply a configured tag to private torrents.",
    paths: ["AutomaticManagement.PrivateTag"],
    essential: ["AutomaticManagement.PrivateTag"],
  },
  {
    operation: "TrackerErrorTagging",
    title: "Tracker-error tagging",
    category: "Organization",
    group: "Organization",
    description:
      "Tag tracker failures and optionally remove cleared tags applied by Torrentarr.",
    paths: [
      "AutomaticManagement.TrackerErrorTag",
      "AutomaticManagement.RemoveClearedTrackerErrorTag",
    ],
    essential: ["AutomaticManagement.TrackerErrorTag"],
  },
  {
    operation: "OrphanScan",
    title: "Orphan-file cleanup",
    category: "Storage",
    group: "Storage",
    description:
      "Recycle unreferenced files when recycling is enabled; otherwise permanently delete them, after checking file references across every torrent client.",
    paths: ["Orphans"],
    essential: ["Orphans.ScanRoots", "Orphans.MinimumAgeMinutes"],
  },
  {
    operation: "HardlinkAudit",
    title: "Hardlink audit",
    category: "Storage",
    group: "Storage",
    description:
      "Find torrents without additional hardlinks or a link in mapped library roots and apply the configured tag.",
    paths: ["Hardlinks"],
    essential: [
      "Hardlinks.Tag",
      "Hardlinks.CountLinksInsideRoot",
      "Hardlinks.LibraryRoots",
      "Hardlinks.IgnoredRoots",
    ],
  },
  {
    operation: "RecycleRetention",
    title: "Recycle-bin retention",
    category: "Storage",
    group: "Storage",
    description:
      "Permanently delete reviewed recycled files after their retention period. Requires both the recycle bin and expired-file deletion to be enabled. Torrent category and tag filters do not apply to recycled files.",
    paths: [
      "RecycleBin.RetentionEnabled",
      "RecycleBin.RetentionDays",
      "RecycleBin.MaxFilesDeletedPerRun",
    ],
    essential: ["RecycleBin.RetentionEnabled", "RecycleBin.RetentionDays"],
  },
];

export function maintenanceToolForPath(
  path: string[],
): MaintenanceOperation | undefined {
  const key = path.slice(1).join(".");
  if (path[1] === "Operations") return path[2] as MaintenanceOperation;
  return maintenanceOperations.find((tool) =>
    tool.paths.some((prefix) => key === prefix || key.startsWith(prefix + ".")),
  )?.operation;
}

export function inspectionOutcome(result?: MaintenanceOperationResult): string {
  if (!result) return "Not checked";
  if (result.state === "disabled") return "Not checked — disabled";
  if (result.state === "blocked" || result.uninspectable > 0)
    return "Could not check completely";
  if (result.actionable > 0) return "Changes available";
  if (result.blockedActions > 0) return "Changes blocked";
  if (result.state === "partial") return "Inspection continues";
  return "Nothing found";
}

export function maintenanceActionTitle(action: MaintenanceAction): string {
  switch (action.kind) {
    case "AddTag":
      return `Add tag “${action.arguments?.tag ?? "configured tag"}”`;
    case "RemoveTag":
      return `Remove Torrentarr-applied tag “${action.arguments?.tag ?? "configured tag"}”`;
    case "SetCategory":
      return `Change category to “${action.arguments?.category ?? "configured category"}”`;
    case "QuarantineFile":
      return "Move file into recycling";
    case "DeleteEmptyOrphanDirectory":
      return "Remove empty orphan folder";
    case "DeleteOrphanFile":
      return "Permanently delete orphan file (recycling disabled)";
    case "RemoveDuplicateEntry":
      return "Remove redundant torrent entry, retain files";
    case "DeleteContent":
      return "Permanently delete content and remove torrent entry (recycling disabled)";
    case "RecycleContent":
      return "Recycle files and remove torrent entry";
    case "RegisterRecycleEntry":
      return "Begin retention for legacy recycled content";
    case "DeleteExpiredRecycleItem":
      return action.arguments?.emptyDirectory === "true"
        ? "Remove empty expired recycle directory"
        : "Permanently delete expired recycle files";
    case "Recheck":
      return "Recheck existing files";
    case "Resume":
      return "Resume torrent";
    case "SetAutomaticManagement":
      return "Enable qBittorrent automatic management";
    default:
      return action.kind;
  }
}

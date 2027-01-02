/**
 * Live summary text for how torrents are handled based on config state.
 * Used by ConfigView Arr and torrent client modals; updates as the user edits (no save required).
 */

import { get } from "lodash-es";
import {
  parseDurationToSeconds,
  parseDurationToMinutes,
} from "./durationUtils";
import type { ConfigDocument } from "../api/types";

function trackerProtectionSummary(
  tracker: Record<string, unknown>,
  name: string,
): string | undefined {
  const policy = tracker.Protection as Record<string, unknown> | undefined;
  if (!policy || typeof policy !== "object") return undefined;
  if (policy.Enabled === false)
    return "Protection is explicitly disabled here. Other applicable tracker obligations still apply.";
  const mode = policy.CompletionMode;
  const details = [
    `Completed clearance: ${mode ?? "inherited"}.`,
    mode !== "ratio" && policy.MinimumSeedHours != null
      ? `Minimum completed seed time: ${policy.MinimumSeedHours} hours.`
      : "",
    mode !== "ratio" && policy.AdditionalSeedHours != null
      ? `Extra seed time: ${policy.AdditionalSeedHours} hours.`
      : "",
    mode === "time"
      ? "Ratio never replaces required seeding time."
      : policy.AllowClientRatioClearance === true
        ? "Client-estimated ratio clearance is explicitly enabled; it cannot guarantee tracker credit."
        : policy.AllowClientRatioClearance === false
          ? "Client-estimated ratio clearance is explicitly disabled."
          : "Client-estimated ratio clearance is inherited.",
    policy.AccountingGraceMinutes != null
      ? `Accounting grace: ${policy.AccountingGraceMinutes} minutes.`
      : "",
    policy.DownloadThresholdPercent != null
      ? `Incomplete torrents at or above ${policy.DownloadThresholdPercent}% are always preserved.`
      : "Incomplete torrents at or above the inherited threshold are preserved.",
  ].filter(Boolean);
  return (
    `- **${name}** — Configured protection. ${details.join(" ")} ` +
    "Settings not specified here inherit from applicable parent rules or use defaults. Unknown obligations remain protected. Every applicable tracker must clear; a missed deadline never permits removal."
  );
}

const REMOVE_TORRENT_LABELS: Record<number, string> = {
  [-1]: "Do not remove",
  1: "On max upload ratio",
  2: "On max seeding time",
  3: "On ratio OR time",
  4: "On ratio AND time",
};

function getVal<T = unknown>(
  state: ConfigDocument | null,
  path: string[],
  fallback: T,
): T {
  if (!state) return fallback;
  const v = get(state, path);
  return (v === undefined || v === null ? fallback : v) as T;
}

function plural(n: number, singular: string, pluralStr: string): string {
  return n === 1 ? singular : pluralStr;
}

function formatSeconds(seconds: number): string {
  if (!Number.isFinite(seconds) || seconds < 0) return "disabled";
  if (seconds >= 86400) {
    const days = Math.round(seconds / 86400);
    return `${days} ${plural(days, "day", "days")}`;
  }
  if (seconds >= 3600) {
    const hours = Math.round(seconds / 3600);
    return `${hours} ${plural(hours, "hour", "hours")}`;
  }
  if (seconds >= 60) {
    const minutes = Math.round(seconds / 60);
    return `${minutes} ${plural(minutes, "minute", "minutes")}`;
  }
  const secs = Math.round(seconds);
  return `${secs} ${plural(secs, "second", "seconds")}`;
}

function formatMinutes(minutes: number): string {
  if (!Number.isFinite(minutes) || minutes < 0) return "disabled";
  if (minutes >= 1440) {
    const days = Math.round(minutes / 1440);
    return `${days} ${plural(days, "day", "days")}`;
  }
  if (minutes >= 60) {
    const hours = Math.round(minutes / 60);
    return `${hours} ${plural(hours, "hour", "hours")}`;
  }
  const mins = Math.round(minutes);
  return `${mins} ${plural(mins, "minute", "minutes")}`;
}

function removeTorrentLabel(num: number): string {
  const n = Number(num);
  return REMOVE_TORRENT_LABELS[n] ?? "Do not remove";
}

function listPreview(arr: unknown[], maxItems = 3, suffix = "\u2026"): string {
  if (!Array.isArray(arr) || arr.length === 0) return "";
  const parts = arr
    .slice(0, maxItems)
    .map((x) => String(x).trim())
    .filter(Boolean);
  if (parts.length === 0) return "";
  const rest = arr.length > maxItems ? suffix : "";
  return parts.join(", ") + rest;
}

/** Build human-readable summary for an Arr instance: lifetime narrative. */
export function getArrTorrentHandlingSummary(
  state: ConfigDocument | null,
): string {
  if (!state || typeof state !== "object") {
    return "No torrent handling rules configured.";
  }

  const blocks: string[] = [];
  const torrent = getVal<Record<string, unknown>>(state, ["Torrent"], {});
  const caseSensitive = Boolean(torrent.CaseSensitiveMatches);
  const folderExcl = Array.isArray(torrent.FolderExclusionRegex)
    ? (torrent.FolderExclusionRegex as string[]).length
    : 0;
  const fileExcl = Array.isArray(torrent.FileNameExclusionRegex)
    ? (torrent.FileNameExclusionRegex as string[]).length
    : 0;
  const allowlist = Array.isArray(torrent.FileExtensionAllowlist)
    ? (torrent.FileExtensionAllowlist as string[])
    : [];
  const allowlistPreview = listPreview(allowlist, 4);
  const autoDelete = Boolean(torrent.AutoDelete);
  const ignoreYounger = parseDurationToSeconds(
    torrent.IgnoreTorrentsYoungerThan,
    -1,
  );
  const maxEta = parseDurationToSeconds(torrent.MaximumETA, -1);
  const maxDeletable =
    Math.round(Number(torrent.MaximumDeletablePercentage) * 10000) / 100;
  const doNotRemoveSlow = Boolean(torrent.DoNotRemoveSlow);
  const stalledDelayMin = parseDurationToMinutes(torrent.StalledDelay, -1);
  const reSearchStalled = Boolean(torrent.ReSearchStalled);

  blocks.push("### How a torrent is handled");

  // 1. New / downloading
  const newParts: string[] = [];
  if (Number.isFinite(ignoreYounger) && ignoreYounger >= 0) {
    newParts.push(
      `New torrents are ignored for the first ${formatSeconds(ignoreYounger)}`,
    );
  }
  if (maxEta >= 0) {
    newParts.push(
      `torrents with estimated time remaining over ${formatSeconds(maxEta)} may be treated as stuck and removed`,
    );
  }
  if (Number.isFinite(maxDeletable) && maxDeletable <= 100) {
    newParts.push(
      `torrents at or below ${maxDeletable}% completion may be removed`,
    );
  }
  newParts.push(
    doNotRemoveSlow
      ? "slow downloads are kept"
      : "slow downloads may be removed",
  );
  newParts.push(
    autoDelete
      ? "non-media files are auto-deleted"
      : "non-media files are kept",
  );
  const matchLine =
    (caseSensitive ? "Case-sensitive" : "Case-insensitive") +
    (folderExcl || fileExcl
      ? ` matching with ${folderExcl + fileExcl} exclusion(s)`
      : "") +
    (allowlistPreview ? ` and allowlist ${allowlistPreview}` : "") +
    ".";
  blocks.push(
    (newParts.length > 0 ? newParts.join("; ") + ". " : "") +
      matchLine.charAt(0).toLowerCase() +
      matchLine.slice(1),
  );

  // 2. If the download stalls
  blocks.push(
    torrent.StallCheckAvailability === false
      ? "Availability checks are disabled. The client’s stalled download and metadata states still qualify."
      : `After file inspection, a download with availability below 1 can qualify as stalled at ${torrent.StallMinimumDownloadSpeed ?? 0} B/s or below.`,
  );
  if (!Number.isFinite(stalledDelayMin) || stalledDelayMin < 0) {
    blocks.push(
      "Stalled downloads have infinite grace and are not removed through stalled handling.",
    );
  } else if (stalledDelayMin === 0) {
    blocks.push(
      "Stalled downloads can be cleaned up once the age and removal checks clear.",
    );
  } else {
    blocks.push(
      `Stalled downloads have ${formatMinutes(stalledDelayMin)} of grace before cleanup can proceed.`,
    );
  }
  blocks.push(
    reSearchStalled && stalledDelayMin !== 0
      ? "Arr can blocklist the release during grace while the torrent remains in the client. A replacement search requires ReSearch."
      : "Arr blocklisting follows confirmed client removal. A replacement search requires ReSearch.",
  );

  // 3. When seeding
  const seeding = getVal<Record<string, unknown>>(
    state,
    ["Torrent", "SeedingMode"],
    {},
  );
  const removeTorrent = Number(seeding.RemoveTorrent ?? -1);
  const maxRatio = Number(seeding.MaxUploadRatio ?? -1);
  const maxTimeSec = parseDurationToSeconds(seeding.MaxSeedingTime, -1);
  const removeDead = Boolean(seeding.RemoveDeadTrackers);
  const removeMessages = Array.isArray(seeding.RemoveTrackerWithMessage)
    ? (seeding.RemoveTrackerWithMessage as string[]).length
    : 0;

  const seedParts: string[] = [];
  seedParts.push(
    `Once seeding, torrents ${removeTorrent === -1 ? "are not removed by ratio or time" : `may be removed ${removeTorrentLabel(removeTorrent).toLowerCase()}`}.`,
  );
  if (Number.isFinite(maxRatio) && maxRatio >= 0) {
    seedParts.push(
      `Maximum ratio is ${maxRatio} (upload ${maxRatio}\u00d7 what you downloaded).`,
    );
  }
  if (Number.isFinite(maxTimeSec) && maxTimeSec >= 0) {
    seedParts.push(`Maximum seeding time is ${formatSeconds(maxTimeSec)}.`);
  }
  if (removeDead || removeMessages > 0) {
    seedParts.push(
      "Tracker messages cannot directly delete torrents. Recovery keeps and reports failed torrents; protection checks guard normal removal.",
    );
  }

  seedParts.push(
    trackerProtectionSummary(seeding, "Category") ??
      "Tracker protection applies; unknown private obligations are preserved.",
  );
  blocks.push(seedParts.join(" "));

  return blocks.join("\n\n");
}

/** Build human-readable summary for a torrent client: lifetime narrative. */
export function getQbitTorrentHandlingSummary(
  state: ConfigDocument | null,
): string {
  if (!state || typeof state !== "object") {
    return "No torrent handling rules configured.";
  }

  const blocks: string[] = [];
  const seeding = getVal<Record<string, unknown>>(
    state,
    ["CategorySeeding"],
    {},
  );
  const managedCats = get(state, ["ManagedCategories"]) as string[] | undefined;
  const matchSubcategories = Boolean(get(state, ["MatchSubcategories"]));
  const managedPreview =
    Array.isArray(managedCats) && managedCats.length > 0
      ? managedCats.slice(0, 3).join(", ") +
        (managedCats.length > 3 ? "\u2026" : "")
      : "";

  const removeTorrent = Number(seeding.RemoveTorrent ?? -1);
  const maxRatio = Number(seeding.MaxUploadRatio ?? -1);
  const maxTimeSec = parseDurationToSeconds(seeding.MaxSeedingTime, -1);
  const dlLimit = Number(seeding.DownloadRateLimitPerTorrent ?? -1);
  const ulLimit = Number(seeding.UploadRateLimitPerTorrent ?? -1);
  const stalledDelayMin = parseDurationToMinutes(seeding.StalledDelay, -1);
  const ignoreYounger = parseDurationToSeconds(
    seeding.IgnoreTorrentsYoungerThan,
    -1,
  );

  blocks.push("### How a torrent is handled");

  // 1. New / in managed category
  if (managedPreview) {
    const scope = matchSubcategories
      ? `When a torrent category matches a managed prefix (Match subcategories is on; e.g. ${managedPreview} matches seed as well as seed/child paths)`
      : `When a torrent is in a managed category exactly (e.g. ${managedPreview})`;
    const newLine =
      scope +
      (Number.isFinite(ignoreYounger) && ignoreYounger >= 0
        ? `, it is left alone for the first ${formatSeconds(ignoreYounger)} so it is not treated as stalled.`
        : ".");
    blocks.push(newLine);
  } else if (Number.isFinite(ignoreYounger) && ignoreYounger >= 0) {
    blocks.push(
      `New torrents are ignored for the first ${formatSeconds(ignoreYounger)} so they are not treated as stalled.`,
    );
  }

  // 2. If the download stalls
  if (!Number.isFinite(stalledDelayMin) || stalledDelayMin < 0) {
    blocks.push(
      "Stalled downloads have infinite grace and are not removed through stalled handling.",
    );
  } else if (stalledDelayMin === 0) {
    let s = "Stalled downloads are cleaned up immediately after the age gate";
    if (managedPreview) {
      s += matchSubcategories
        ? ` for torrents under managed category prefixes (${managedPreview})`
        : ` in ${managedPreview}`;
    }
    s += ".";
    if (Number.isFinite(ignoreYounger) && ignoreYounger >= 0) {
      s += ` New torrents are ignored for the first ${formatSeconds(ignoreYounger)}.`;
    }
    blocks.push(s);
  } else {
    let s = `If the download stops progressing for ${formatMinutes(stalledDelayMin)}`;
    if (managedPreview) {
      s += matchSubcategories
        ? ` for torrents under managed category prefixes (${managedPreview})`
        : ` in ${managedPreview}`;
    }
    s += ", Torrentarr removes it.";
    if (Number.isFinite(ignoreYounger) && ignoreYounger >= 0) {
      s += ` New torrents are ignored for the first ${formatSeconds(ignoreYounger)} (not treated as stalled).`;
    }
    blocks.push(s);
  }

  // 3. When seeding
  const seedParts: string[] = [];
  seedParts.push(
    `Once seeding, a torrent ${removeTorrent === -1 ? "is not removed by ratio or time" : `may be removed ${removeTorrentLabel(removeTorrent).toLowerCase()}`}.`,
  );
  if (Number.isFinite(maxRatio) && maxRatio >= 0) {
    seedParts.push(
      `Maximum ratio is ${maxRatio} (upload ${maxRatio}\u00d7 what you downloaded).`,
    );
  }
  if (Number.isFinite(maxTimeSec) && maxTimeSec >= 0) {
    seedParts.push(`Maximum seeding time is ${formatSeconds(maxTimeSec)}.`);
  }
  seedParts.push(
    dlLimit >= 0 || ulLimit >= 0
      ? "Rate limits are set (per-torrent speed caps)."
      : "Rate limits are off.",
  );
  seedParts.push(
    "Torrents are not removed for being slow or stalled except as above.",
  );
  blocks.push(seedParts.join(" "));

  const retirementRequirements = (policy: Record<string, unknown>) => {
    const seeders = Number(
      policy.MinimumReportedSeeders ?? seeding.MinimumReportedSeeders ?? 0,
    );
    const inactivity = Number(
      policy.MinimumUploadInactivitySeconds ??
        seeding.MinimumUploadInactivitySeconds ??
        0,
    );
    return [
      ...(seeders > 0 ? [`at least ${seeders} reported seeders`] : []),
      ...(inactivity > 0
        ? [`${formatSeconds(inactivity)} of verified upload inactivity`]
        : []),
    ].join(" and ");
  };
  const defaults = retirementRequirements(seeding);
  if (defaults) blocks.push(`Automatic retirement also requires ${defaults}.`);
  const categoryRules = seeding.Categories;
  if (Array.isArray(categoryRules)) {
    for (const rule of categoryRules) {
      if (
        !rule?.Name ||
        (rule.MinimumReportedSeeders == null &&
          rule.MinimumUploadInactivitySeconds == null)
      )
        continue;
      const requirements = retirementRequirements(rule);
      blocks.push(
        requirements
          ? `For ${rule.Name}, automatic retirement also requires ${requirements}.`
          : `For ${rule.Name}, both retirement guards are disabled.`,
      );
    }
  }

  blocks.push(
    trackerProtectionSummary(seeding, "Category") ??
      "Tracker protection applies; unknown private obligations are preserved.",
  );

  return blocks.join("\n\n");
}

/** Describe the rule on its own card as settings change. */
export function getTrackerSummary(tracker: ConfigDocument): string {
  const name = String(tracker.Name ?? "").trim() || "Tracker";
  const protection =
    trackerProtectionSummary(tracker, name) ??
    "Hit & Run inherits the applicable category protection settings.";
  return (
    protection +
    (tracker.SortTorrents
      ? " Queue sorting uses this rule’s priority for matching managed torrents."
      : "")
  );
}

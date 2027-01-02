import { useCallback, useEffect, useRef, useState } from "react";
import { getTorrentAutomationStatus } from "../api/client";
import type { TorrentAutomationStatus } from "../api/types";
import { useInterval } from "../hooks/useInterval";
import type { NavigateTabDetail } from "../utils/navigateTab";

const unknownReasons = {
  "invalid-protection-evidence": {
    label: "Protection evidence needs review",
    guidance:
      "Keep this torrent running and inspect its protection history before permitting removal.",
  },
  "tracker-accounting-unconfirmed": {
    label: "Tracker accounting unconfirmed",
  },
  "no-tracker-reported": {
    label: "No tracker reported",
    guidance: "Check the torrent’s Trackers tab in qBittorrent.",
  },
  "no-matching-tracker-rule": {
    label: "No matching tracker rule",
    guidance: "Check tracker rules for the listed hostname and client.",
  },
} satisfies Record<
  NonNullable<TorrentAutomationStatus["protection"][number]["unknownReason"]>,
  { label: string; guidance?: string }
>;

export function TorrentAutomationIssues({
  clientId,
  protectionRequest,
}: {
  clientId?: string;
  protectionRequest?: {
    group: NonNullable<NavigateTabDetail["qbitProtection"]>;
  };
}) {
  const [status, setStatus] = useState<TorrentAutomationStatus>();
  const [error, setError] = useState("");
  const [dismissedRequest, setDismissedRequest] =
    useState<typeof protectionRequest>();
  const group =
    protectionRequest !== dismissedRequest
      ? protectionRequest?.group
      : undefined;
  const panel = useRef<HTMLDetailsElement>(null);
  const summary = useRef<HTMLElement>(null);
  useEffect(() => {
    if (protectionRequest && panel.current) {
      panel.current.open = true;
      summary.current?.focus();
    }
  }, [protectionRequest, clientId]);
  const request = useRef<AbortController | null>(null);
  const refresh = useCallback(async () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    try {
      const next = await getTorrentAutomationStatus(controller.signal);
      if (controller.signal.aborted) return;
      setStatus(next);
      setError("");
    } catch {
      if (!controller.signal.aborted)
        setError(
          "Torrent automation status is unavailable. Previous observations do not authorize changes.",
        );
    }
  }, []);
  useEffect(() => {
    void refresh();
    return () => request.current?.abort();
  }, [refresh]);
  useInterval(() => {
    void refresh();
  }, 15000);
  const selected = (item: { clientInstanceId: string }) =>
    !clientId || item.clientInstanceId === clientId;
  const protection =
    status?.protection
      .filter(selected)
      .filter(
        (p) =>
          p.state === "unknown" ||
          p.seedingInProgress ||
          p.deadlineRisk !== "none" ||
          p.trackerRegistrationRejected ||
          p.nativeStopLimitRisk ||
          p.storagePauseRisk,
      ) ?? [];
  const recovery = status?.recovery?.filter(selected) ?? [];
  const trackerIssues = status?.trackerIssues?.filter(selected) ?? [];
  const protectionIssues = status?.protectionIssues?.filter(selected);
  const protectionRisk = (p: (typeof protection)[number]) =>
    p.nativeStopLimitRisk ||
    (!p.storagePauseRisk &&
      ["warning", "critical", "unachievable"].includes(p.deadlineRisk));
  const trackerFailure = (p: (typeof protection)[number]) =>
    p.state === "unknown" && p.trackerStatus === 4;
  const failedTrackers = new Set(
    protection
      .filter(trackerFailure)
      .map((p) => `${p.clientInstanceId}|${p.tracker}`),
  ).size;
  const protectionIssueCount =
    protectionIssues?.length ??
    failedTrackers + protection.filter(protectionRisk).length;
  const activeRecovery = recovery.filter(
    (item) =>
      item.requiresAttention !== false &&
      item.stage !== "new" &&
      item.stage !== "checked",
  );
  const recoveryGroups = new Map<string, typeof activeRecovery>();
  for (const item of activeRecovery) {
    const key = `${item.clientInstanceId}|${item.torrentHash.toUpperCase()}`;
    const entries = recoveryGroups.get(key);
    if (entries) entries.push(item);
    else recoveryGroups.set(key, [item]);
  }
  const recoveryOperation = (operation: unknown) =>
    operation === "RepairPaused" ? "Repair paused torrent" : "Error recovery";
  const activeTrackerIssues = trackerIssues.filter(
    (issue) => issue.requiresAttention !== false,
  );
  const issueCount =
    protectionIssueCount + recoveryGroups.size + activeTrackerIssues.length;
  // The backend's grouped issue summaries define the count, not the protection observations.
  const legacyIssue = (p: (typeof protection)[number]) =>
    protectionIssues === undefined && (trackerFailure(p) || protectionRisk(p));
  const legacyProtectionIssues = protection.filter(legacyIssue);
  const visible =
    group === "protection"
      ? protection.filter(
          (p) =>
            p.deadlineRisk !== "none" ||
            p.storagePauseRisk ||
            p.nativeStopLimitRisk,
        )
      : group === "registration"
        ? protection.filter(
            (p) => p.trackerRegistrationRejected || p.trackerReviewRequired,
          )
        : [...legacyProtectionIssues, ...activeTrackerIssues];
  const observations = group
    ? []
    : [
        ...protection.filter((p) => !legacyIssue(p)),
        ...recovery.filter((p) => !activeRecovery.includes(p)),
        ...trackerIssues.filter((p) => !activeTrackerIssues.includes(p)),
      ];
  const renderObservation = (
    item: (typeof observations)[number],
    index: number,
  ) => {
    const explanation =
      "unknownReason" in item && item.unknownReason
        ? unknownReasons[item.unknownReason]
        : undefined;
    return (
      <p key={`${item.clientInstanceId}-${item.torrentHash}-${index}`}>
        <strong>{item.torrentName || item.torrentHash}</strong> ·{" "}
        {item.clientInstanceId} ·{" "}
        {"operation" in item && "stage" in item
          ? `${recoveryOperation(item.operation)} · ${item.stage}: `
          : ""}
        {"tracker" in item && item.tracker ? `${item.tracker} · ` : ""}
        {explanation && (
          <>
            <strong>{explanation.label}</strong> ·{" "}
          </>
        )}
        {item.reason}
        {"deadlineMissed" in item &&
          item.deadlineMissed &&
          (item.storagePauseRisk
            ? " The configured deadline has passed. The tracker obligation remains outstanding."
            : " The configured deadline has passed. Keep the torrent seeding while the obligation is outstanding.")}
        {"estimatedLocalClearance" in item &&
          item.estimatedLocalClearance &&
          ` Estimated local clearance ${new Date(item.estimatedLocalClearance).toLocaleString()} if seeding continues.`}
        {"recoveryStatus" in item &&
          item.recoveryStatus &&
          ` ${item.recoveryStatus}`}
        {"expectedTrackerAnnounce" in item &&
          item.expectedTrackerAnnounce &&
          ` Scheduled announce expected by ${new Date(item.expectedTrackerAnnounce).toLocaleString()}.`}
        {"nextTrackerRetry" in item &&
          item.nextTrackerRetry &&
          ` Next tracker retry: ${new Date(item.nextTrackerRetry).toLocaleString()}.`}
        {"trackerMessage" in item &&
          item.trackerMessage &&
          ` ${item.trackerMessage}`}
        {"recoveryExcluded" in item &&
          item.recoveryExcluded &&
          " Review the exclusion. If a recovery manifest owns the hold, verify the payload and announce before releasing it."}
        {"storagePauseRisk" in item &&
          item.storagePauseRisk &&
          " Waiting for capacity. Torrentarr manages resumption when sufficient space is available."}
        {"trackerReviewRequired" in item &&
          item.trackerReviewRequired &&
          " Preserve the entry and its files while the tracker rejects registration."}
        {explanation && "guidance" in explanation && ` ${explanation.guidance}`}
      </p>
    );
  };
  return (
    <details ref={panel} className="config-section">
      <summary ref={summary}>
        Torrent automation · {issueCount}{" "}
        {issueCount === 1 ? "issue" : "issues"}
      </summary>
      {error && <p role="status">{error}</p>}
      {status?.inspections?.filter(selected).map((i) => (
        <p key={i.clientInstanceId}>
          {i.clientInstanceId}: last protection inspection{" "}
          {i.lastSucceededAt
            ? new Date(i.lastSucceededAt).toLocaleString()
            : "not observed"}
          ; {i.consecutiveFailures} consecutive failures
          {i.nextAttempt
            ? `; next attempt ${new Date(i.nextAttempt).toLocaleString()}`
            : ""}
          .
        </p>
      ))}
      {group && (
        <p>
          {group === "protection"
            ? "Tracker obligation risks"
            : "Tracker registration rejections"}{" "}
          <button
            type="button"
            className="btn small"
            onClick={() => setDismissedRequest(protectionRequest)}
          >
            Show all issues
          </button>
        </p>
      )}
      {!group &&
        protectionIssues?.map((issue) => (
          <p key={`${issue.clientInstanceId}-${issue.code}-${issue.subject}`}>
            <strong>{issue.title}</strong> · {issue.clientInstanceId} ·{" "}
            {issue.affectedTorrents}{" "}
            {issue.affectedTorrents === 1
              ? "affected torrent"
              : "affected torrents"}
          </p>
        ))}
      {visible.map(renderObservation)}
      {!group &&
        Array.from(recoveryGroups, ([key, entries]) => (
          <p key={key}>
            <strong>{entries[0].torrentName || entries[0].torrentHash}</strong>{" "}
            · {entries[0].clientInstanceId}
            {entries.map((item, index) => (
              <span key={`${item.operation}-${index}`}>
                <br />
                {recoveryOperation(item.operation)} · {item.stage}:{" "}
                {item.reason}
              </span>
            ))}
          </p>
        ))}
      {!group && observations.length > 0 && (
        <details>
          <summary>
            Torrent observations (including issue details) ·{" "}
            {observations.length} records
          </summary>
          {observations.map(renderObservation)}
        </details>
      )}
      {status && visible.length === 0 && (group || issueCount === 0) && (
        <p>
          {group
            ? "No current torrents match this issue group."
            : "No reported recovery or protection issues."}
        </p>
      )}
    </details>
  );
}

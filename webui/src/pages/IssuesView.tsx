import { EmptyState } from "../components/EmptyState";
import { Pagination } from "../components/Pagination";
import {
  LoadingState,
  RefreshButton,
  ViewError,
} from "../components/ViewFeedback";
import { STATISTICS_UPDATED } from "../hooks/useStatisticsUpdates";
import { useCallback, useEffect, useRef, useState } from "react";
import {
  getIssueDetails,
  getIssues,
  getIssuesSummary,
  setIssueGroupDismissal,
} from "../api/client";
import type {
  IssueEvidence,
  IssuesResponse,
  OperationalIssue,
  OperationalIssueGroup,
  OperationalRepairProgress,
} from "../api/types";
import { PersistentDetails } from "../components/PersistentDetails";
import { issueGuidance } from "./issueGuidance";
import { CopyButton } from "../components/CopyButton";
import {
  requestNavigateTab,
  type ConfigDestination,
  type NavigableTab,
} from "../utils/navigateTab";

function formatIssueTitle(title: string) {
  const text = title.trim().replace(/\.$/, "");
  if (/^(?:qBittorrent|qBitrr|qBit|ffprobe)\b/.test(text)) return text;
  return text.charAt(0).toUpperCase() + text.slice(1);
}

function issueTitle(
  issue: Pick<OperationalIssue, "code" | "title"> &
    Partial<Pick<OperationalIssue, "evidence">>,
) {
  const failure = issue.evidence?.failure;
  const title =
    failure && failure.cause !== "unknown"
      ? `${failure.dependency}: ${failure.summary}`
      : issueGuidance(issue.code)?.[0] ?? issue.title;
  return formatIssueTitle(title);
}

const countLabel = (count: number, noun: string) =>
  `${count} ${noun}${count === 1 ? "" : "s"}`;

function subjectNoun(group: OperationalIssueGroup) {
  if (group.code === "storage.reserve") return "storage monitor";
  if (group.code.startsWith("maintenance.preview.")) return "maintenance issue";
  if (
    group.examples.length > 0 &&
    group.examples.length === group.affected &&
    group.examples.every((item) => item.subjectType === "torrent")
  )
    return "torrent";
  return "item";
}

function affectedLabel(group: OperationalIssueGroup) {
  const trackerCause = [
    "automation.client-network",
    "automation.tracker-accounting",
    "automation.protection",
    "automation.tracker-peer-limit",
    "automation.tracker-registration",
  ].includes(group.code);
  const torrents =
    group.affected === 1
      ? group.examples[0]?.evidence?.affectedTorrents
      : undefined;
  if (trackerCause)
    return `${countLabel(group.affected, "issue")}${torrents ? ` · ${countLabel(torrents, "affected torrent")}` : ""}`;
  return countLabel(group.affected, subjectNoun(group));
}

function issuePathName(path?: string | null) {
  // POSIX absolute paths can contain a literal backslash in a filename.
  return path
    ?.split(path.startsWith("/") ? "/" : /[/\\]/)
    .filter(Boolean)
    .at(-1);
}

function subjectName(item: OperationalIssue) {
  const file =
    !item.evidenceUnavailable && item.evidence?.files?.length === 1
      ? item.evidence.files[0]
      : undefined;
  switch (item.subjectType) {
    case "preview-hardlink": {
      const hash = /^([a-f0-9]{40}|[a-f0-9]{64})\|[^|]*\|\d+$/i.exec(
        item.subjectId,
      )?.[1];
      if (hash && file?.torrentHash?.toLowerCase() !== hash.toLowerCase())
        return hash;
      return (
        file?.torrentName ||
        file?.torrentHash ||
        hash ||
        "Hardlink torrent unavailable"
      );
    }
    case "preview-recycle-discovery": {
      const name = issuePathName(file?.localPath);
      return name
        ? `Recycle discovery directory: ${name}`
        : "Recycle discovery directory unavailable";
    }
    case "preview-recycle":
    case "preview-recycle-historical": {
      const prefix =
        item.subjectType === "preview-recycle-historical"
          ? "Historical recycle"
          : "Recycle";
      if (item.subjectId === "root") return `${prefix} storage root`;
      const name = issuePathName(file?.localPath);
      return name
        ? `${prefix} entry: ${name}`
        : `${prefix} entry path unavailable`;
    }
    case "preview":
      return "Maintenance preview";
    case "torrent":
      return item.subjectName || item.subjectId || "Torrent name unavailable";
    default:
      return item.subjectId || "Application";
  }
}

function removalEvidence(item: OperationalIssue): IssueEvidence["removal"] {
  if (item.evidence?.removal) return item.evidence.removal;
  if (!item.code.startsWith("torrent.removal.")) return undefined;

  // Older reports use this exact envelope. Keep unfamiliar text visible as-is.
  const legacy =
    /^Torrent=(.*?); hash=([^;]+); client=([^;]*); category=(.*?); intent=(\w+)\. (.+)$/s.exec(
      item.impact,
    );
  if (
    !legacy ||
    legacy[2] !== item.subjectId ||
    legacy[3] !== item.clientInstance
  )
    return undefined;
  const [, name, , , category, intent, detail] = legacy;
  const parts = detail.split(
    /; (?=[a-z][a-z0-9-]*(?:\.[a-z0-9-]+)+: .*? Next: )/s,
  );
  const blockers = parts.map((part) =>
    /^([\w.-]+): (.*?) Next: (.+)$/s.exec(part),
  );
  return blockers.every((match) => match !== null)
    ? {
        name,
        category,
        intent,
        blockers: blockers.map((match) => ({
          code: match![1],
          reason: match![2],
          remediation: match![3],
        })),
      }
    : { name, category, intent, context: detail, blockers: [] };
}

function IssueTechnicalDetails({
  item,
  summary,
}: {
  item: OperationalIssue;
  summary?: string;
}) {
  const evidence = item.evidence;
  const removal = removalEvidence(item);
  const hasPaths = evidence?.files?.some(
    (file) => file.clientPath || file.localPath,
  );
  const operations = evidence?.operations?.map((operation) =>
    operation.replace(/([a-z])([A-Z])/g, "$1 $2"),
  );
  const filesByTorrent = new Map<string, NonNullable<IssueEvidence["files"]>>();
  for (const file of evidence?.files ?? []) {
    const key = file.torrentHash || file.torrentName || "Torrent";
    const files = filesByTorrent.get(key) ?? [];
    files.push(file);
    filesByTorrent.set(key, files);
  }
  const copyText = [
    `Issue ${item.id} · ${item.code}`,
    issueTitle(item),
    `${item.resolvedAt ? "Resolved" : "Active"} · ${item.lastObserved}`,
    item.subjectId,
    item.impact,
    item.remediation,
    item.evidenceUnavailable
      ? "Stored issue evidence is unavailable."
      : undefined,
    evidence?.detail,
    evidence?.failure && JSON.stringify(evidence.failure),
    operations?.join(", "),
    evidence?.affectedArrInstances?.length
      ? `Last verified affected Arr instances: ${evidence.affectedArrInstances.join(", ")}`
      : undefined,
    ...Array.from(filesByTorrent, ([torrent, files]) =>
      [
        torrent,
        ...files.map((file) =>
          [file.clientPath, file.localPath].filter(Boolean).join(" → "),
        ),
      ].join("\n"),
    ),
  ]
    .filter(Boolean)
    .join("\n");

  return (
    <>
      {item.evidenceUnavailable && (
        <p role="status">
          Stored issue evidence is unavailable. The issue remains recorded.
        </p>
      )}
      {evidence?.failure && (
        <div className="issue-failure">
          <p>
            <strong>{issueTitle(item)}</strong>
          </p>
          <p>
            Operation: {evidence.failure.operation} · Cause:{" "}
            {evidence.failure.cause} · Confidence: {evidence.failure.confidence}
          </p>
          <p>{evidence.failure.remediation}</p>
          {evidence.failure.httpStatus != null && (
            <p>HTTP status: {evidence.failure.httpStatus}</p>
          )}
          {evidence.failure.transportStatus && (
            <p>Transport: {evidence.failure.transportStatus}</p>
          )}
          {evidence.failure.retryAt && (
            <p>Advertised retry time: {evidence.failure.retryAt}</p>
          )}
        </div>
      )}
      {!!operations?.length && (
        <p>
          <strong>Affected operations</strong> {operations.join(", ")}
        </p>
      )}
      {!!evidence?.affectedArrInstances?.length && (
        <p>
          <strong>Last verified affected Arr instances</strong>{" "}
          {evidence.affectedArrInstances.join(", ")}
        </p>
      )}
      {(!!evidence?.affectedFiles || !!evidence?.affectedTorrents) && (
        <p>
          {[
            evidence.affectedFiles
              ? countLabel(evidence.affectedFiles, "file")
              : "",
            evidence.affectedTorrents
              ? countLabel(evidence.affectedTorrents, "torrent")
              : "",
          ]
            .filter(Boolean)
            .join(" · ")}
        </p>
      )}
      {filesByTorrent.size > 0 && (
        <div className="issue-file-examples">
          <strong>{hasPaths ? "File examples" : "Torrent examples"}</strong>
          {Array.from(filesByTorrent, ([torrent, files]) => (
            <div key={torrent}>
              <p>{files[0].torrentName || torrent}</p>
              {files.some((file) => file.clientPath || file.localPath) && (
                <ul>
                  {files
                    .filter((file) => file.clientPath || file.localPath)
                    .map((file, index) => (
                      <li key={index}>
                        <details>
                          <summary>
                            {issuePathName(file.clientPath || file.localPath) ||
                              "File path unavailable"}
                          </summary>
                          <dl className="issue-paths">
                            <dt>Client path</dt>
                            <dd>{file.clientPath || "Unavailable"}</dd>
                            <dt>Path Torrentarr checked</dt>
                            <dd>{file.localPath || "Unavailable"}</dd>
                          </dl>
                        </details>
                      </li>
                    ))}
                </ul>
              )}
            </div>
          ))}
        </div>
      )}
      <details className="issue-technical">
        <summary>Technical details</summary>
        {removal ? (
          <>
            <ul>
              <li>
                <strong>Torrent</strong> {removal.name}
              </li>
              <li>
                <strong>Hash</strong> {item.subjectId}
              </li>
              <li>
                <strong>Client</strong> {item.clientInstance}
              </li>
              <li>
                <strong>Category</strong> {removal.category || "Uncategorized"}
              </li>
              <li>
                <strong>Removal rule</strong>{" "}
                {removal.intent.replace(/([a-z])([A-Z])/g, "$1 $2")}
              </li>
            </ul>
            {removal.context && <p>{removal.context}</p>}
            {removal.blockers.length > 0 && (
              <>
                <strong>Removal blockers</strong>
                <ul>
                  {removal.blockers.map((blocker, index) => (
                    <li key={`${blocker.code}-${index}`}>
                      <strong>{blocker.code}</strong>
                      <p>{blocker.reason}</p>
                      <p>
                        <strong>Next step</strong> {blocker.remediation}
                      </p>
                    </li>
                  ))}
                </ul>
              </>
            )}
          </>
        ) : (
          item.impact && item.impact !== summary && <p>{item.impact}</p>
        )}
        {evidence?.detail && <p>{evidence.detail}</p>}
        {!issueGuidance(item.code) && item.remediation && (
          <p>{item.remediation}</p>
        )}
        <p className="muted">
          Issue {item.id} · {item.code}
          {item.subjectId && !removal ? ` · ${item.subjectId}` : ""}
        </p>
        <CopyButton label="Copy details" text={copyText} />
      </details>
    </>
  );
}

function IssueAcknowledgment({
  group,
  state,
  severity,
  instance,
  search,
  refresh,
}: {
  group: OperationalIssueGroup;
  state: string;
  severity: string;
  instance: string;
  search: string;
  refresh: () => Promise<void>;
}) {
  const [savingDismissal, setSavingDismissal] = useState(false);
  const [dismissalError, setDismissalError] = useState("");
  async function changeDismissal() {
    setSavingDismissal(true);
    setDismissalError("");
    try {
      await setIssueGroupDismissal(group.id, state === "active", {
        category: group.category,
        ...(severity ? { severity } : {}),
        ...(instance ? { instance } : {}),
        ...(search ? { q: search } : {}),
      });
      window.dispatchEvent(new Event(STATISTICS_UPDATED));
      await refresh();
    } catch {
      setDismissalError(
        "The acknowledgment could not be updated. Refresh and try again.",
      );
    } finally {
      setSavingDismissal(false);
    }
  }
  if (
    state !== "dismissed" &&
    !(state === "active" && (group.hasWarnings ?? group.severity === "warning"))
  )
    return null;
  return (
    <div className="issue-acknowledgment">
      <button
        type="button"
        className="btn small"
        disabled={savingDismissal}
        onClick={() => void changeDismissal()}
      >
        {state === "dismissed" ? "Restore warnings" : "Acknowledge"}
      </button>
      {dismissalError && <p role="alert">{dismissalError}</p>}
    </div>
  );
}

const repairLabels = {
  checking: "Automatic recheck in progress",
  waiting: "Waiting to retry the automatic recheck",
  blocked: "Automatic recheck blocked: client inspection unavailable",
  upstream: "Last check blocked upstream; no retry time confirmed",
  verified: "Recovery verified by an automatic recheck",
};

function RepairStatus({
  progress,
  context,
  healthyRecoveryGrace = false,
}: {
  progress: OperationalRepairProgress;
  context?: string;
  healthyRecoveryGrace?: boolean;
}) {
  return (
    <span className="muted issue-repair-status">
      {context}
      {healthyRecoveryGrace
        ? "Observing healthy recovery"
        : repairLabels[progress.state]}
      {progress.lastAttemptAt && (
        <>
          {healthyRecoveryGrace ? " · Last observation: " : " · Last attempt: "}
          <time dateTime={progress.lastAttemptAt}>
            {new Date(progress.lastAttemptAt).toLocaleString()}
          </time>
        </>
      )}
      {progress.nextAttemptAt && (
        <>
          {healthyRecoveryGrace
            ? " · Earliest reset: "
            : " · Next check eligible: "}
          <time dateTime={progress.nextAttemptAt}>
            {new Date(progress.nextAttemptAt).toLocaleString()}
          </time>
        </>
      )}
      {!!progress.verifiedOperations?.length && (
        <>
          {" · Verified phases: "}
          {progress.verifiedOperations.join(", ")}
        </>
      )}
      {!!progress.pendingOperations?.length && (
        <>
          {" · Pending phases: "}
          {progress.pendingOperations.join(", ")}
        </>
      )}
      {progress.currentHealthOnly && (
        <>
          {" · Current health only; historical submission outcome not inferred"}
        </>
      )}
      {progress.verifiedAt && (
        <>
          {" · "}
          <time dateTime={progress.verifiedAt}>
            {new Date(progress.verifiedAt).toLocaleString()}
          </time>
        </>
      )}
    </span>
  );
}

function GroupRepairStatus({ group }: { group: OperationalIssueGroup }) {
  for (const state of [
    "checking",
    "blocked",
    "waiting",
    "upstream",
    "verified",
  ] as const) {
    const sample = group.examples.find(
      (item) => item.repairProgress?.state === state,
    );
    if (sample?.repairProgress) {
      return (
        <RepairStatus
          progress={sample.repairProgress}
          healthyRecoveryGrace={
            sample.code === "automation.recovery" &&
            sample.repairProgress.state === "waiting"
          }
          context={group.affected > 1 ? "One affected item: " : undefined}
        />
      );
    }
  }
  return null;
}

function IssueItemRepairStatus({
  item,
  examples,
}: {
  item: OperationalIssue;
  examples: OperationalIssue[];
}) {
  const sample = examples.find((example) => example.id === item.id);
  const progress = (sample ?? item).repairProgress;
  if (!progress) return null;
  return (
    <p>
      <RepairStatus
        progress={progress}
        healthyRecoveryGrace={
          (sample ?? item).code === "automation.recovery" &&
          progress.state === "waiting"
        }
        context={
          !sample && progress.state !== "verified"
            ? "At last detail refresh: "
            : undefined
        }
      />
    </p>
  );
}

function IssueDetails({
  group,
  state,
  severity,
  instance,
  search,
  refresh,
}: {
  group: OperationalIssueGroup;
  state: string;
  severity: string;
  instance: string;
  search: string;
  refresh: () => Promise<void>;
}) {
  type ItemPage = NonNullable<Awaited<ReturnType<typeof getIssueDetails>>>;
  const [current, setCurrent] = useState<{ state: string; result: ItemPage }>();
  const [failed, setFailed] = useState<{ state: string; page: number }>();
  const [loading, setLoading] = useState(false);
  const [changed, setChanged] = useState(false);
  const request = useRef(0);
  const loaded =
    current && (current.state === state || group.hasResolvedItems)
      ? current
      : undefined;
  const items = loaded?.result.items ?? group.examples;
  const total = loaded?.result.total ?? group.affected;
  const page = loaded?.result.page ?? 0;
  const pageSize = loaded?.result.pageSize ?? items.length;
  const showingResolved = state === "active" && loaded?.state === "resolved";
  const load = useCallback(
    async (itemState: string, next: number) => {
      const revision = ++request.current;
      const filters = {
        state: itemState,
        category: group.category,
        severity,
        instance,
        q: search,
      };
      setLoading(true);
      setFailed(undefined);
      try {
        let result = await getIssueDetails(group.id, next, filters);
        if (request.current !== revision) return;
        if (result && next > 0 && !result.items.length) {
          result = await getIssueDetails(
            group.id,
            Math.max(0, Math.ceil(result.total / result.pageSize) - 1),
            filters,
          );
        }
        if (request.current !== revision) return;
        if (result && !result.available)
          throw new Error("Issue items unavailable");
        if (!result || !result.total) {
          setChanged(true);
          setCurrent(undefined);
          await refresh();
          return;
        }
        setChanged(false);
        setCurrent({ state: itemState, result });
      } catch {
        if (request.current === revision)
          setFailed({ state: itemState, page: next });
      } finally {
        if (request.current === revision) setLoading(false);
      }
    },
    [group.id, group.category, severity, instance, search, refresh],
  );

  useEffect(
    () => () => {
      request.current++;
    },
    [],
  );

  const snapshot = JSON.stringify([
    group.id,
    group.lastObserved,
    group.affected,
    group.hasResolvedItems,
    group.examples.map((item) => [
      item.id,
      item.repairProgress?.state,
      item.repairProgress?.lastAttemptAt,
      item.evidence?.affectedArrInstances,
    ]),
  ]);
  const previousSnapshot = useRef(snapshot);
  useEffect(() => {
    if (loading || snapshot === previousSnapshot.current) return;
    previousSnapshot.current = snapshot;
    if (loaded) void load(loaded.state, loaded.result.page);
  }, [loading, snapshot, loaded, load]);

  const diagnosis =
    group.affected === 1 ? group.examples[0]?.evidence?.failure : undefined;
  const guidance = diagnosis ? undefined : issueGuidance(group.code);
  const description = diagnosis?.summary ?? guidance?.[1] ?? group.impact;
  const checks = diagnosis
    ? [diagnosis.remediation]
    : guidance?.[2] ?? (group.remediation ? [group.remediation] : []);
  const configAction = (issue: OperationalIssue, exactSubject: boolean) => {
    const destination: ConfigDestination = {
      client:
        issue.configuredClientInstance || issue.clientInstance || undefined,
      arr: issue.configuredArrInstance || issue.arrInstance || undefined,
    };
    let label = "Open Config";
    switch (issue.code) {
      case "storage.reserve":
        destination.field = "FreeSpace";
        destination.monitorPath = exactSubject ? issue.subjectId : undefined;
        label = destination.monitorPath
          ? "Edit free-space monitor"
          : "Open free-space monitors";
        break;
      case "config.storage":
        destination.field = "Maintenance.PathMappings";
        label = "Edit path mappings";
        break;
      case "config.migration-action-required":
      case "config.migration":
        destination.field = "DownloadPath";
        label = "Check download location";
        break;
      case "client.connection":
      case "config.client":
        destination.field = "Host";
        label = "Check client connection settings";
        break;
      case "import.ownership":
        destination.field = "ManagedCategories";
        label = "Check managed categories";
        break;
      case "profile.prepare":
      case "profile.restore":
        destination.field = "EntrySearch.QualityProfileMappings";
        label = "Check quality profile mappings";
        break;
      case "media.validation-unavailable":
        destination.field = "FFprobeAutoUpdate";
        label = "Check FFprobe settings";
        break;
    }
    return (
      <button
        type="button"
        className="btn small"
        onClick={() =>
          requestNavigateTab({
            tab: "config",
            configDestination: destination,
            preserveConfigDraft: true,
          })
        }
      >
        {label}
      </button>
    );
  };
  const target = (
    [
      "config",
      "logs",
      "processes",
      "radarr",
      "sonarr",
      "lidarr",
      "readarr",
      "qbittorrent",
      "maintenance",
    ].includes(group.target)
      ? group.target
      : "logs"
  ) as NavigableTab;
  const qbitProtection =
    group.code === "automation.protection"
      ? "protection"
      : group.code === "automation.tracker-registration"
        ? "registration"
        : undefined;
  const missingPath =
    group.code === "maintenance.preview.missing-file" &&
    group.affected === 1 &&
    group.examples[0]?.evidence?.affectedFiles === 1
      ? group.examples[0].evidence.files?.[0]?.localPath
      : undefined;
  return (
    <div className="issue-details">
      <section>
        <h4>What happened</h4>
        {description && <p>{description}</p>}
        {missingPath && (
          <p>
            Missing inside Torrentarr <code>{missingPath}</code>
          </p>
        )}
        {!!checks.length && (
          <>
            <h4>What to check</h4>
            <ol>
              {checks.map((step) => (
                <li key={step}>{step}</li>
              ))}
            </ol>
          </>
        )}
        {guidance && (
          <>
            <h4>How to verify</h4>
            <p>{guidance[3]}</p>
          </>
        )}
        <div className="actions issue-actions">
          {target === "config" ? (
            configAction(
              group.examples[0] && group.affected === 1
                ? group.examples[0]
                : group,
              group.affected === 1,
            )
          ) : (
            <button
              type="button"
              className="btn small"
              disabled={Boolean(
                group.clientInstance &&
                  group.configuredClientInstance === null &&
                  (qbitProtection ||
                    target === "maintenance" ||
                    target === "qbittorrent"),
              )}
              onClick={() =>
                requestNavigateTab(
                  qbitProtection
                    ? {
                        tab: "qbittorrent",
                        qbitInstance:
                          group.configuredClientInstance ||
                          group.clientInstance ||
                          undefined,
                        qbitProtection,
                      }
                    : {
                        tab: target,
                        manageClientId:
                          group.configuredClientInstance ||
                          group.clientInstance ||
                          undefined,
                      },
                )
              }
            >
              {qbitProtection
                ? "Review affected torrents"
                : target === "maintenance"
                  ? `Open Manage${group.clientInstance ? ` for ${group.clientInstance}` : ""}`
                  : target === "processes"
                    ? "Check worker in Processes"
                    : target === "logs"
                      ? "Browse application logs"
                      : `Open ${target}`}
            </button>
          )}
          {group.code === "maintenance.preview.missing-file" &&
            group.clientInstance &&
            configAction({ ...group, code: "config.storage" }, false)}
        </div>
      </section>
      <section className="issue-items" aria-busy={loading}>
        <h4>
          {showingResolved || state === "resolved"
            ? "Resolved items"
            : state === "dismissed"
              ? "Acknowledged items"
              : "Affected items"}
        </h4>
        {loading && <p role="status">Loading issue items…</p>}
        {failed && (
          <p role="alert">
            Issue items could not be loaded.{" "}
            <button
              type="button"
              className="btn small"
              onClick={() => void load(failed.state, failed.page)}
            >
              Retry
            </button>
          </p>
        )}
        {changed && (
          <p role="status">
            The matching items changed. The list has been refreshed.
          </p>
        )}
        {!items.length && !loading && <p>No matching items.</p>}
        {items.length > 0 && total > items.length && (
          <p className="muted">
            {loaded
              ? `Showing ${page * pageSize + 1}–${page * pageSize + items.length} of ${total}`
              : `Showing ${items.length} examples of ${total}`}
          </p>
        )}
        <ul className="issue-item-list">
          {items.map((item) => (
            <li key={item.id}>
              <strong>{subjectName(item)}</strong>
              {item.subjectType === "torrent" && (
                <span>
                  {" "}
                  · Category:{" "}
                  {item.subjectCategory === ""
                    ? "Uncategorized"
                    : item.subjectCategory ?? "unavailable"}
                </span>
              )}
              <p className="muted">
                {item.resolvedAt
                  ? `Resolved ${new Date(item.resolvedAt).toLocaleString()} · ${item.resolution ?? "Recovered"}`
                  : `First observed ${new Date(item.firstObserved).toLocaleString()} · Last observed ${new Date(item.lastObserved).toLocaleString()}`}
              </p>
              <IssueItemRepairStatus
                item={item}
                examples={showingResolved ? [] : group.examples}
              />
              {item.repairHistory && item.repairHistory.length > 0 && (
                <details>
                  <summary>Repair history</summary>
                  <ol>
                    {item.repairHistory.map((check) => (
                      <li
                        key={JSON.stringify([check.startedAt, check.outcome])}
                      >
                        <time dateTime={check.finishedAt}>
                          {new Date(check.finishedAt).toLocaleString()}
                        </time>
                        {" · "}
                        {check.outcome === "verified"
                          ? "Recovery verified"
                          : check.outcome === "blocked"
                            ? "Check blocked"
                            : "Recovery not verified"}
                        {check.detail && ` · ${check.detail}`}
                      </li>
                    ))}
                  </ol>
                </details>
              )}
              <IssueTechnicalDetails item={item} summary={description} />
              <div className="actions issue-actions">
                {item.relatedLogStream && (
                  <button
                    type="button"
                    className="btn ghost small"
                    onClick={() =>
                      requestNavigateTab({
                        tab: "logs",
                        relatedLogs: { stream: item.relatedLogStream! },
                      })
                    }
                  >
                    {item.relatedLogStream.startsWith("worker-")
                      ? "Browse worker logs"
                      : "Browse related logs"}
                  </button>
                )}
                {target === "config" &&
                  group.affected > 1 &&
                  item.code === "storage.reserve" &&
                  configAction(item, true)}
              </div>
            </li>
          ))}
        </ul>
        {!loaded && items.length > 0 && (
          <button
            type="button"
            className="btn small ghost"
            disabled={loading}
            onClick={() => void load(state, 0)}
          >
            Load repair history
          </button>
        )}
        <div className="actions issue-pagination">
          {!loaded && items.length < total && (
            <button
              type="button"
              className="btn small"
              disabled={loading}
              onClick={() => void load(state, 0)}
            >
              Show all {state === "resolved" ? "resolved" : "affected"} items
            </button>
          )}
          {loaded && (
            <Pagination
              simple
              label="Issue items"
              currentPage={page}
              totalPages={Math.ceil(total / pageSize)}
              totalItems={total}
              pageSize={pageSize}
              loading={loading}
              onPageChange={(next) => void load(loaded.state, next)}
            />
          )}
          {showingResolved ? (
            <button
              type="button"
              className="btn small"
              disabled={loading}
              onClick={() => {
                setCurrent(undefined);
                setFailed(undefined);
              }}
            >
              Back to affected items
            </button>
          ) : (
            state === "active" &&
            group.hasResolvedItems && (
              <button
                type="button"
                className="btn small"
                disabled={loading}
                onClick={() => void load("resolved", 0)}
              >
                View resolved items
              </button>
            )
          )}
        </div>
      </section>
    </div>
  );
}

export function IssuesView({
  active = true,
  selection,
}: {
  active?: boolean;
  selection?: { instance: string; category: "automation" | "system" };
}) {
  const [category, setCategory] = useState("automation");
  const [state, setState] = useState("active");
  const [severity, setSeverity] = useState("");
  const [instance, setInstance] = useState("");
  const [search, setSearch] = useState("");
  const [page, setPage] = useState(0);
  const [data, setData] = useState<IssuesResponse>();
  const [updatedAt, setUpdatedAt] = useState<string>();
  const [instances, setInstances] = useState<string[]>([]);
  const [error, setError] = useState<string>();
  const [loading, setLoading] = useState(true);
  const request = useRef(0);
  const invalidateRequest = useCallback(() => {
    request.current++;
  }, []);
  useEffect(() => {
    if (!selection) return;
    setInstance(selection.instance);
    setCategory(selection.category);
    setPage(0);
    setData(undefined);
    setLoading(true);
    if (selection.instance)
      setInstances((previous) =>
        Array.from(new Set([...previous, selection.instance])).sort(),
      );
  }, [selection]);
  const load = useCallback(
    async (manual = false) => {
      if (manual) setLoading(true);
      const revision = ++request.current;
      try {
        const result = await getIssues({
          category,
          state,
          page,
          ...(severity ? { severity } : {}),
          ...(instance ? { instance } : {}),
          ...(search ? { q: search } : {}),
        });
        if (request.current !== revision) return;
        if (result.available && result.total !== null) {
          const lastPage = Math.max(
            0,
            Math.ceil(result.total / result.pageSize) - 1,
          );
          if (page > lastPage) {
            setPage(lastPage);
            return;
          }
        }
        setData(result);
        setUpdatedAt(new Date().toLocaleString());
        setError(undefined);
        setLoading(false);
      } catch {
        if (request.current === revision) {
          setError(
            "Issues could not be refreshed. Previously loaded information may be stale.",
          );
          setLoading(false);
        }
      }
    },
    [category, state, severity, instance, search, page],
  );
  useEffect(() => {
    if (!active) return;
    let stopped = false;
    let busy = false;
    const refresh = async () => {
      if (document.hidden || busy || stopped) return;
      busy = true;
      try {
        await load();
        if (stopped) return;
        const summary = await getIssuesSummary();
        if (!stopped)
          setInstances((previous) =>
            Array.from(
              new Set([
                ...previous,
                ...(summary.instances ?? []),
                ...summary.counts
                  .flatMap((c) => [c.arrInstance, c.clientInstance])
                  .filter(Boolean),
              ]),
            ).sort(),
          );
      } catch {
        /* The list has its own error state; summary is optional here. */
      } finally {
        busy = false;
      }
    };
    void refresh();
    const interval = window.setInterval(() => void refresh(), 5000);
    const visible = () => {
      if (!document.hidden) void refresh();
    };
    document.addEventListener("visibilitychange", visible);
    window.addEventListener(STATISTICS_UPDATED, visible);
    return () => {
      stopped = true;
      invalidateRequest();
      window.clearInterval(interval);
      document.removeEventListener("visibilitychange", visible);
      window.removeEventListener(STATISTICS_UPDATED, visible);
    };
  }, [active, invalidateRequest, load]);
  const change = (set: (value: string) => void, value: string) => {
    invalidateRequest();
    set(value);
    setPage(0);
    setLoading(true);
    setData(undefined);
  };
  const pending =
    state === "active"
      ? (data?.pending ?? []).filter(
          (p) =>
            !p.resolved &&
            p.report.category === category &&
            (!severity || p.report.severity === severity),
        )
      : [];
  return (
    <section className="card issues-view" aria-label="Issues">
      <div className="card-body">
        <p className="hint">
          Problems that need attention, grouped by cause and instance. Recovery
          closes an issue after a successful check.
        </p>
        <div
          className="instance-tabs"
          role="tablist"
          aria-label="Issue category"
        >
          {[
            ["automation", "Automation & safety"],
            ["system", "System & services"],
          ].map(([value, label]) => (
            <button
              type="button"
              key={value}
              role="tab"
              id={`issue-tab-${value}`}
              aria-controls="issue-results"
              tabIndex={category === value ? 0 : -1}
              data-category={value}
              onKeyDown={(event) => {
                if (
                  event.key !== "ArrowLeft" &&
                  event.key !== "ArrowRight" &&
                  event.key !== "Home" &&
                  event.key !== "End"
                )
                  return;
                event.preventDefault();
                const next =
                  event.key === "Home"
                    ? "automation"
                    : event.key === "End"
                      ? "system"
                      : value === "automation"
                        ? "system"
                        : "automation";
                change(setCategory, next);
                event.currentTarget.parentElement
                  ?.querySelector<HTMLButtonElement>(
                    `[data-category="${next}"]`,
                  )
                  ?.focus();
              }}
              aria-selected={category === value}
              className={`btn small ${category === value ? "" : "ghost"}`}
              onClick={() => change(setCategory, value)}
            >
              {label}
            </button>
          ))}
        </div>
        <div className="issue-filters page-toolbar">
          <label>
            Status{" "}
            <select
              value={state}
              onChange={(e) => change(setState, e.target.value)}
            >
              <option value="active">Active</option>
              <option value="dismissed">Acknowledged</option>
              <option value="resolved">Resolved · last 30 days</option>
            </select>
          </label>
          <label>
            Severity{" "}
            <select
              value={severity}
              onChange={(e) => change(setSeverity, e.target.value)}
            >
              <option value="">All severities</option>
              <option value="error">Error</option>
              <option value="warning">Warning</option>
            </select>
          </label>
          <label>
            Instance{" "}
            <select
              value={instance}
              onChange={(e) => change(setInstance, e.target.value)}
            >
              <option value="">All instances</option>
              {instances.map((i) => (
                <option key={i}>{i}</option>
              ))}
            </select>
          </label>
          <label>
            Search{" "}
            <input
              type="search"
              value={search}
              onChange={(e) => change(setSearch, e.target.value)}
              placeholder="Title, impact or subject"
            />
          </label>
          {(state !== "active" || severity || instance || search) && (
            <button
              type="button"
              className="btn ghost"
              onClick={() => {
                invalidateRequest();
                setState("active");
                setSeverity("");
                setInstance("");
                setSearch("");
                setPage(0);
                setData(undefined);
                setLoading(true);
              }}
            >
              Clear filters
            </button>
          )}
          <RefreshButton loading={loading} onRefresh={() => void load(true)} />
        </div>
        <div
          id="issue-results"
          role="tabpanel"
          aria-labelledby={`issue-tab-${category}`}
        >
          {error && (
            <ViewError
              message={error}
              staleAt={data ? updatedAt : undefined}
              onRetry={() => void load(true)}
            />
          )}
          {data && !data.available && (
            <p role="alert" className="issue-unavailable">
              Issue history unavailable. This does not mean the system is
              healthy. Pending reports are shown below; check database health
              and Logs.
            </p>
          )}
          {pending.length > 0 && (
            <p className="hint">
              Pending issue reports are shown separately until saved.
            </p>
          )}
          {pending.map((p, i) => (
            <div className="issue-row" key={`${p.report.code}-${i}`}>
              <span
                className={`issue-severity issue-severity--${p.report.severity}`}
              >
                {p.report.severity === "error" ? "Error" : "Warning"}
              </span>
              <strong>{issueTitle(p.report)}</strong>
              <span className="muted">
                {[p.report.arrInstance, p.report.clientInstance]
                  .filter(Boolean)
                  .join(" · ") || "Application"}
              </span>
              <p>
                {(p.report.evidence?.failure
                  ? p.report.evidence.failure.summary
                  : issueGuidance(p.report.code)?.[1]) ?? p.report.impact}
              </p>
              <ol>
                {(
                  (p.report.evidence?.failure
                    ? [p.report.evidence.failure.remediation]
                    : issueGuidance(p.report.code)?.[2]) ?? [
                    p.report.remediation,
                  ]
                )
                  .filter(Boolean)
                  .map((step) => (
                    <li key={step}>{step}</li>
                  ))}
              </ol>
              <span className="muted">Pending persistence</span>
            </div>
          ))}
          {loading && !data && <LoadingState>Loading issues…</LoadingState>}
          {!loading &&
            data?.available &&
            !data.items.length &&
            !pending.length && (
              <EmptyState
                title={
                  state === "active"
                    ? "No active issues match these filters."
                    : state === "dismissed"
                      ? "No acknowledged warnings match these filters."
                      : "No resolved issues match these filters."
                }
              />
            )}
          {data?.items.map((group) => (
            <div
              className="issue-row issue-group"
              key={JSON.stringify([
                group.code,
                group.arrInstance,
                group.clientInstance,
              ])}
            >
              <PersistentDetails>
                <summary className="result-disclosure">
                  <span
                    className="result-disclosure__chevron"
                    aria-hidden="true"
                  />
                  <span
                    className={`issue-severity issue-severity--${group.severity}`}
                  >
                    {group.severity === "error" ? "Error" : "Warning"}
                  </span>
                  <strong>
                    {issueTitle(
                      group.affected === 1 &&
                        group.examples[0]?.evidence?.failure
                        ? group.examples[0]
                        : group,
                    )}
                  </strong>
                  <span>
                    {[group.arrInstance, group.clientInstance]
                      .filter(Boolean)
                      .join(" · ") || "Application"}{" "}
                    · {affectedLabel(group)} ·{" "}
                    {state === "resolved"
                      ? "Resolved"
                      : state === "dismissed"
                        ? "Acknowledged"
                        : "Active"}
                  </span>
                  <time dateTime={group.lastObserved}>
                    {new Date(group.lastObserved).toLocaleString()}
                  </time>
                  <GroupRepairStatus group={group} />
                </summary>
                <IssueDetails
                  key={JSON.stringify([state, severity, instance, search])}
                  group={group}
                  state={state}
                  severity={severity}
                  instance={instance}
                  search={search}
                  refresh={load}
                />
              </PersistentDetails>
              <IssueAcknowledgment
                group={group}
                state={state}
                severity={severity}
                instance={instance}
                search={search}
                refresh={load}
              />
            </div>
          ))}
          {data?.available && (
            <Pagination
              simple
              label="Saved issue groups"
              itemsLabel="saved groups"
              currentPage={data.page}
              totalPages={Math.ceil((data.total ?? 0) / data.pageSize)}
              totalItems={data.total ?? 0}
              pageSize={data.pageSize}
              loading={loading}
              onPageChange={setPage}
            />
          )}
        </div>
      </div>
    </section>
  );
}

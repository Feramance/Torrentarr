import { BreakdownBar } from "../components/Statistics";
import type { QbitActivitySummary } from "../api/types";
import { TransferHistory } from "../components/TransferHistory";
import {
  TORRENT_AGGREGATE_SELECTION,
  useInstanceSelection,
  type InstanceSelectionProps,
} from "../hooks/useInstanceSelection";
import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type JSX,
} from "react";
import { getQbitOverview, getQbitTorrentPage, getStatus } from "../api/client";
import type {
  QbitObservation,
  QbitOverviewCategory,
  QbitTorrentPage,
} from "../api/types";
import { QbitTorrentListRow } from "../components/QbitTorrentListRow";
import { EmptyState } from "../components/EmptyState";
import { Pagination } from "../components/Pagination";
import {
  LoadingState,
  RefreshButton,
  ViewError,
} from "../components/ViewFeedback";
import { useDebounce } from "../hooks/useDebounce";
import { useInterval } from "../hooks/useInterval";
import { TorrentAutomationIssues } from "../components/TorrentAutomationIssues";
import type { NavigateTabDetail } from "../utils/navigateTab";

function formatBytes(bytes: number): string {
  if (bytes === 0) return "0 B";
  const k = 1024;
  const sizes = ["B", "KB", "MB", "GB", "TB"];
  const i = Math.floor(Math.log(bytes) / Math.log(k));
  return `${(bytes / k ** i).toFixed(2)} ${sizes[i]}`;
}

function formatTime(seconds: number): string {
  if (seconds < 0) return "Unknown";
  const totalSeconds = Math.round(seconds);
  if (totalSeconds === 0) return "0s";

  const days = Math.floor(totalSeconds / 86400);
  const hours = Math.floor((totalSeconds % 86400) / 3600);
  const minutes = Math.floor((totalSeconds % 3600) / 60);
  const secs = totalSeconds % 60;

  const parts: string[] = [];
  if (days > 0) parts.push(`${days}d`);
  if (hours > 0) parts.push(`${hours}h`);
  if (minutes > 0) parts.push(`${minutes}m`);
  if (secs > 0 || parts.length === 0) parts.push(`${secs}s`);

  return parts.join(" ");
}

function getRemoveModeText(mode: number): string {
  switch (mode) {
    case -1:
      return "Never";
    case 1:
      return "On Ratio";
    case 2:
      return "On Time";
    case 3:
      return "Ratio OR Time";
    case 4:
      return "Ratio AND Time";
    default:
      return "Unknown";
  }
}

function reconcileQbitSelection(instances: string[], current: string): string {
  if (!instances.length) {
    return TORRENT_AGGREGATE_SELECTION;
  }
  if (instances.length === 1) {
    return instances[0]!;
  }
  if (current === "" || current === TORRENT_AGGREGATE_SELECTION) {
    return TORRENT_AGGREGATE_SELECTION;
  }
  if (!instances.includes(current)) {
    return TORRENT_AGGREGATE_SELECTION;
  }
  return current;
}

function categorySectionKey(cat: QbitOverviewCategory): string {
  const arrPart = cat.arrName ?? "";
  return `${cat.qbitInstance}:${cat.category}:${cat.managedBy}:${arrPart}`;
}

function seedingSummary(cat: QbitOverviewCategory): string {
  if (!cat.seedingConfig) return "Mixed seeding policies";
  const { maxRatio, maxTime, removeMode } = cat.seedingConfig;
  const ratio =
    maxRatio === -1 ? "ratio off" : `max ratio ${maxRatio.toFixed(2)}`;
  const time = maxTime === -1 ? "time off" : `max time ${formatTime(maxTime)}`;
  return `${ratio} · ${time} · ${getRemoveModeText(removeMode)}`;
}

function CategoryTorrents({
  category,
  search,
  revision,
  active,
}: {
  category: QbitOverviewCategory;
  search: string;
  revision: number;
  active: boolean;
}) {
  const { qbitInstance, category: name } = category;
  const [request, setRequest] = useState({ page: 0 });
  const [result, setResult] = useState<QbitTorrentPage>();
  const [settled, setSettled] = useState<{
    request: typeof request;
    revision: number;
  }>();
  const [error, setError] = useState("");
  useEffect(() => {
    if (!active) return;
    const controller = new AbortController();
    void getQbitTorrentPage(
      qbitInstance,
      name,
      request.page,
      search,
      controller.signal,
    )
      .then((response) => {
        if (controller.signal.aborted) return;
        setResult(response);
        setError("");
      })
      .catch((failure: unknown) => {
        if (!controller.signal.aborted)
          setError(
            failure instanceof Error
              ? failure.message
              : "Unable to load torrents.",
          );
      })
      .finally(() => {
        if (!controller.signal.aborted) setSettled({ request, revision });
      });
    return () => controller.abort();
  }, [active, qbitInstance, name, search, request, revision]);

  const loading = settled?.request !== request || settled.revision !== revision;
  const observation = result?.observation;
  const message = error || observation?.error;
  const observedAt = observation?.observedAt;
  return (
    <>
      {message && (
        <ViewError
          message={message}
          staleAt={
            observedAt ? new Date(observedAt).toLocaleString() : undefined
          }
          onRetry={() => setRequest({ page: result?.page ?? request.page })}
        />
      )}
      {!result && loading && <LoadingState>Loading torrents…</LoadingState>}
      {result && result.total === 0 && !message && (
        <EmptyState
          title={
            search ? "No matching torrents" : "No torrents in this category"
          }
        />
      )}
      {result && result.total > 0 && (
        <>
          <div className="qbit-torrent-list" aria-busy={loading}>
            {result.torrents.map((torrent) => (
              <QbitTorrentListRow
                key={torrent.hash || torrent.name}
                torrent={torrent}
              />
            ))}
          </div>
          <Pagination
            simple
            label={`Torrents in ${name} on ${qbitInstance}`}
            itemsLabel="torrents"
            currentPage={result.page}
            totalPages={Math.ceil(result.total / result.pageSize)}
            totalItems={result.total}
            pageSize={result.pageSize}
            loading={loading}
            onPageChange={(page) => setRequest({ page })}
          />
        </>
      )}
    </>
  );
}

interface QbitCategoriesViewProps extends InstanceSelectionProps {
  active: boolean;
  protectionRequest?: {
    group: NonNullable<NavigateTabDetail["qbitProtection"]>;
  };
}

export function QbitCategoriesView({
  active,
  selectedInstance,
  onSelectInstance,
  protectionRequest,
}: QbitCategoriesViewProps): JSX.Element {
  const [instances, setInstances] = useState<string[]>([]);
  const [selection, setSelection] = useInstanceSelection({
    selectedInstance,
    onSelectInstance,
  });
  const [activity, setActivity] = useState<QbitActivitySummary[]>([]);
  const [categories, setCategories] = useState<QbitOverviewCategory[]>([]);
  const [expanded, setExpanded] = useState<Record<string, boolean>>({});
  const [search, setSearch] = useState("");
  const query = useDebounce(search.trim(), 180);
  const authoritativeInstances = useRef<string[] | null>(null);
  const [clientSetRevision, setClientSetRevision] = useState(0);
  const clientScope = JSON.stringify([selection, clientSetRevision]);
  const scope = JSON.stringify([clientScope, query]);
  const scopeRef = useRef(scope);
  scopeRef.current = scope;
  const [loadedScope, setLoadedScope] = useState("");
  const [revision, setRevision] = useState(0);
  const [matchingActivity, setMatchingActivity] = useState<
    QbitActivitySummary[]
  >([]);
  const [overviewError, setOverviewError] = useState<{
    scope: string;
    message: string;
  }>();
  const [instancesError, setInstancesError] = useState("");
  const [loading, setLoading] = useState(false);
  const [instancesLoaded, setInstancesLoaded] = useState(false);
  const [settledScope, setSettledScope] = useState("");
  const [scanInterval, setScanInterval] = useState(30);
  const [observations, setObservations] = useState<
    Record<string, QbitObservation>
  >({});
  const instancesRequest = useRef<AbortController | null>(null);
  const overviewRequest = useRef<{
    scope: string;
    controller: AbortController;
  } | null>(null);
  const [loadedClientScope, setLoadedClientScope] = useState("");

  const isAggregate = selection === TORRENT_AGGREGATE_SELECTION;
  const queryPending = search.trim() !== query;
  const loadedCurrentScope = !queryPending && loadedScope === scope;
  const currentOverviewError =
    !queryPending && overviewError?.scope === scope
      ? overviewError.message
      : "";

  const loadInstances = useCallback(async () => {
    instancesRequest.current?.abort();
    const request = new AbortController();
    instancesRequest.current = request;
    try {
      const status = await getStatus(request.signal);
      if (request.signal.aborted) return;
      const names = Object.keys(status.qbitInstances ?? {}).sort((a, b) =>
        a.localeCompare(b),
      );
      const previous = authoritativeInstances.current;
      if (
        !previous ||
        previous.length !== names.length ||
        previous.some((name, i) => name !== names[i])
      ) {
        authoritativeInstances.current = names;
        // A new membership changes even an aggregate overview with the same query.
        overviewRequest.current?.controller.abort();
        overviewRequest.current = null;
        setClientSetRevision((value) => value + 1);
      }
      setInstances(names);
      setInstancesError("");
      setSelection((prev) => reconcileQbitSelection(names, prev));
    } catch (error) {
      if (!request.signal.aborted)
        setInstancesError(
          error instanceof Error
            ? error.message
            : "Unable to load torrent clients.",
        );
    } finally {
      if (instancesRequest.current === request) {
        instancesRequest.current = null;
        if (!request.signal.aborted) setInstancesLoaded(true);
      }
    }
  }, [setSelection]);

  const loadOverview = useCallback(
    async (showLoading = true) => {
      if (!selection) return;
      if (
        overviewRequest.current?.scope === scope &&
        !overviewRequest.current.controller.signal.aborted
      ) {
        if (showLoading) setLoading(true);
        return;
      }
      overviewRequest.current?.controller.abort();
      const request = { scope, controller: new AbortController() };
      overviewRequest.current = request;
      const currentScope = () =>
        !request.controller.signal.aborted && scopeRef.current === scope;
      if (showLoading) {
        setLoading(true);
      }
      try {
        const instanceArg =
          selection === TORRENT_AGGREGATE_SELECTION ? undefined : selection;
        const data = await getQbitOverview(
          instanceArg,
          {
            summaryOnly: true,
            search: query,
          },
          request.controller.signal,
        );
        if (!currentScope()) return;
        setLoadedClientScope(clientScope);
        setLoadedScope(scope);
        setOverviewError(undefined);
        setMatchingActivity(data.matchingSummaries ?? data.summaries ?? []);
        setRevision((value) => value + 1);
        setCategories(data.categories);
        setActivity(data.summaries ?? []);
        setObservations(data.observations ?? {});
        const intervals = Object.values(data.observations ?? {}).map(
          (value) => value.scanIntervalSeconds,
        );
        if (intervals.length) setScanInterval(Math.min(...intervals));
        if (authoritativeInstances.current === null && data.instances.length) {
          setInstances((prev) => {
            const merged = Array.from(
              new Set([...prev, ...data.instances]),
            ).sort((a, b) => a.localeCompare(b));
            return merged.length === prev.length &&
              merged.every((name, i) => name === prev[i])
              ? prev
              : merged;
          });
        }
      } catch (error) {
        if (currentScope()) {
          setOverviewError({
            scope,
            message:
              error instanceof Error
                ? error.message
                : "Unable to load torrent overview.",
          });
        }
      } finally {
        if (overviewRequest.current === request) {
          overviewRequest.current = null;
          if (currentScope()) {
            setSettledScope(scope);
            setLoading(false);
          }
        }
      }
    },
    [query, scope, selection, clientScope],
  );

  useEffect(() => {
    if (!active) {
      return;
    }
    const id = window.setTimeout(() => {
      void loadInstances();
    }, 0);
    return () => {
      window.clearTimeout(id);
      instancesRequest.current?.abort();
      instancesRequest.current = null;
    };
  }, [active, loadInstances]);

  useEffect(() => {
    if (!active || !selection) {
      return;
    }
    const id = window.setTimeout(() => {
      void loadOverview();
    }, 0);
    return () => {
      window.clearTimeout(id);
      overviewRequest.current?.controller.abort();
      overviewRequest.current = null;
    };
  }, [active, selection, loadOverview]);

  useInterval(
    () => {
      void loadOverview(false);
    },
    active && selection ? scanInterval * 1000 : null,
  );

  const handleRefresh = useCallback(() => {
    void loadInstances();
    void loadOverview();
  }, [loadInstances, loadOverview]);

  const toggleSection = useCallback((key: string) => {
    setExpanded((prev) => ({ ...prev, [key]: !prev[key] }));
  }, []);

  const filteredCategories = useMemo(
    () =>
      loadedCurrentScope
        ? [...categories].sort(
            (a, b) =>
              a.qbitInstance.localeCompare(b.qbitInstance) ||
              a.category.localeCompare(b.category),
          )
        : [],
    [categories, loadedCurrentScope],
  );

  // Honor Processes deep-link focus (expand that category only).
  useEffect(() => {
    if (!active) {
      return;
    }
    let focusCategory: string | null;
    let focusInstance: string | null;
    try {
      focusCategory = sessionStorage.getItem("qbitrr:focusQbitCategory");
      focusInstance = sessionStorage.getItem("torrentarr:focusQbitInstance");
    } catch {
      return;
    }
    if (!focusCategory) return;
    if (search) {
      setSearch("");
      return;
    }
    if (
      !focusInstance &&
      selection !== TORRENT_AGGREGATE_SELECTION &&
      instances.length > 1
    ) {
      setSelection(TORRENT_AGGREGATE_SELECTION);
      return;
    }
    if (focusInstance && selection !== focusInstance) {
      setSelection(focusInstance);
      return;
    }
    if (
      !loadedCurrentScope ||
      !filteredCategories.some(
        (cat) =>
          cat.category === focusCategory &&
          (!focusInstance || cat.qbitInstance === focusInstance),
      )
    )
      return;
    const id = window.setTimeout(() => {
      try {
        sessionStorage.removeItem("qbitrr:focusQbitCategory");
        sessionStorage.removeItem("torrentarr:focusQbitInstance");
      } catch {
        /* Still expand the requested category. */
      }
      setExpanded((prev) => {
        let changed = false;
        const next = { ...prev };
        for (const cat of filteredCategories) {
          const key = categorySectionKey(cat);
          if (
            cat.category === focusCategory &&
            (!focusInstance || cat.qbitInstance === focusInstance) &&
            next[key] !== true
          ) {
            next[key] = true;
            changed = true;
          }
        }
        return changed ? next : prev;
      });
    }, 0);
    return () => window.clearTimeout(id);
  }, [
    active,
    filteredCategories,
    selection,
    loadedCurrentScope,
    setSelection,
    search,
    instances.length,
  ]);

  const summary = useMemo(() => {
    const totalTorrents = matchingActivity.reduce(
      (sum, item) => sum + item.torrentCount,
      0,
    );
    const totalSeeding = matchingActivity.reduce(
      (sum, item) => sum + item.seeding,
      0,
    );
    const totalSize = matchingActivity.reduce(
      (sum, item) => sum + item.totalSize,
      0,
    );
    const qbitCount = filteredCategories.filter(
      (cat) => cat.managedBy === "qbit",
    ).length;
    const arrCount = filteredCategories.filter(
      (cat) => cat.managedBy === "arr",
    ).length;

    return {
      totalTorrents,
      totalSeeding,
      totalSize,
      qbitCount,
      arrCount,
      categoryCount: filteredCategories.length,
    };
  }, [filteredCategories, matchingActivity]);

  const incomplete = Object.values(observations).some(
    (observation) => observation.observedAt == null,
  );
  const summaryLine = !loadedCurrentScope ? (
    <span className="observation-stale">
      {currentOverviewError
        ? "Current filter statistics unavailable"
        : "Awaiting current filter statistics"}
    </span>
  ) : incomplete ? (
    <span className="observation-stale">
      Awaiting complete client statistics
    </span>
  ) : (
    <>
      <div>
        Monitored-category torrent overview
        {search.trim() ? " · Filtered by search" : ""}
        {selection && selection !== TORRENT_AGGREGATE_SELECTION
          ? ` · ${selection}`
          : instances.length > 1
            ? " · All instances"
            : ""}
      </div>
      <div className="qbit-summary-stats">
        <div className="qbit-summary-stat">
          <span className="qbit-summary-stat__label">Categories</span>
          <span className="qbit-summary-stat__value">
            {summary.categoryCount}
          </span>
        </div>
        <div className="qbit-summary-stat">
          <span className="qbit-summary-stat__label">qBit-managed</span>
          <span className="qbit-summary-stat__value">{summary.qbitCount}</span>
        </div>
        <div className="qbit-summary-stat">
          <span className="qbit-summary-stat__label">Arr-managed</span>
          <span className="qbit-summary-stat__value">{summary.arrCount}</span>
        </div>
        <div className="qbit-summary-stat">
          <span className="qbit-summary-stat__label">Torrents</span>
          <span className="qbit-summary-stat__value">
            {summary.totalTorrents.toLocaleString()}
          </span>
        </div>
        <div className="qbit-summary-stat">
          <span className="qbit-summary-stat__label">Seeding</span>
          <span className="qbit-summary-stat__value">
            {summary.totalSeeding.toLocaleString()}
          </span>
        </div>
        <div className="qbit-summary-stat">
          <span className="qbit-summary-stat__label">Total size</span>
          <span className="qbit-summary-stat__value">
            {formatBytes(summary.totalSize)}
          </span>
        </div>
      </div>
    </>
  );

  const showInitialLoading =
    !instancesLoaded ||
    queryPending ||
    (Boolean(selection) &&
      !loadedCurrentScope &&
      (settledScope !== scope || loading));

  let body: JSX.Element;
  if (showInitialLoading) {
    body = <LoadingState>Loading torrent overview…</LoadingState>;
  } else if (!loadedCurrentScope && currentOverviewError) {
    body = <></>;
  } else if (!instances.length) {
    body = (
      <EmptyState
        title="No torrent clients found"
        message="Add a client in Settings / Torrent Clients."
      />
    );
  } else if (filteredCategories.length === 0) {
    body = search.trim() ? (
      <EmptyState title="No categories or torrents match your search" />
    ) : (
      <EmptyState
        title="No monitored categories found"
        message="Configure managed categories for a torrent client or add an integration."
      />
    );
  } else {
    body = (
      <div className="qbit-category-sections">
        {filteredCategories.map((cat) => {
          const key = categorySectionKey(cat);
          const isOpen = Boolean(expanded[key]);
          return (
            <section key={key} className="qbit-category-section">
              <button
                type="button"
                className="qbit-category-section__header result-disclosure"
                aria-expanded={isOpen}
                onClick={() => toggleSection(key)}
              >
                <span
                  className="result-disclosure__chevron"
                  aria-hidden="true"
                />
                <span className="qbit-category-section__title">
                  <span className="qbit-category-section__name">
                    {cat.category}
                  </span>
                  {cat.managedBy === "qbit" ? (
                    <span className="badge badge-qbit">qBit</span>
                  ) : (
                    <span className="badge badge-arr">
                      Arr
                      {cat.arrName ? ` · ${cat.arrName}` : ""}
                    </span>
                  )}
                  {isAggregate && (
                    <span className="badge">{cat.qbitInstance}</span>
                  )}
                </span>
                <span className="qbit-category-section__meta">
                  {cat.torrentCount.toLocaleString()} torrents ·{" "}
                  {cat.seedingCount.toLocaleString()} seeding ·{" "}
                  {formatBytes(cat.totalSize)}
                </span>
                <span className="qbit-category-section__policy hint">
                  {seedingSummary(cat)}
                </span>
              </button>
              {isOpen && (
                <div className="qbit-category-section__body section-stack">
                  <div className="hint">
                    Average ratio {cat.avgRatio.toFixed(2)} · Average seed time{" "}
                    {formatTime(cat.avgSeedingTime)}
                  </div>
                  <CategoryTorrents
                    key={scope}
                    category={cat}
                    search={query}
                    revision={revision}
                    active={active}
                  />
                </div>
              )}
            </section>
          );
        })}
      </div>
    );
  }

  const cardTitle =
    selection && selection !== TORRENT_AGGREGATE_SELECTION
      ? selection
      : "Torrent Overview";
  return (
    <section className="card" aria-label={cardTitle}>
      <div className="card-body">
        <div className="catalog-workspace">
          <div className="pane section-stack">
            <div className="page-toolbar">
              <div className="field toolbar-search">
                <label htmlFor="qbit-search">Search</label>
                <input
                  id="qbit-search"
                  type="search"
                  placeholder="Filter categories or torrents…"
                  value={search}
                  onChange={(event) => setSearch(event.target.value)}
                  disabled={!instances.length}
                />
              </div>
              {search && (
                <button
                  className="btn ghost"
                  type="button"
                  onClick={() => setSearch("")}
                >
                  Clear filters
                </button>
              )}
              <RefreshButton
                loading={loading}
                onRefresh={() => {
                  handleRefresh();
                  window.dispatchEvent(
                    new Event("torrentarr:statistics-refresh"),
                  );
                }}
              />
            </div>
            {instancesError && (
              <ViewError
                message={instancesError}
                onRetry={() => void loadInstances()}
              />
            )}
            {currentOverviewError && (
              <ViewError
                message={
                  loadedCurrentScope
                    ? `${currentOverviewError} Showing last successful results for this filter.`
                    : currentOverviewError
                }
                onRetry={() => void loadOverview()}
              />
            )}
            {loadedClientScope === clientScope &&
              Object.entries(observations).map(([id, value]) =>
                value.error ? (
                  <ViewError
                    key={id}
                    message={`${id}: ${value.error}${value.observedAt ? "" : " Awaiting first successful scan."}`}
                    staleAt={
                      value.observedAt
                        ? new Date(value.observedAt).toLocaleString()
                        : undefined
                    }
                    onRetry={() => void loadOverview()}
                  />
                ) : null,
              )}
            <TransferHistory
              active={active}
              instance={
                selection === TORRENT_AGGREGATE_SELECTION
                  ? undefined
                  : selection || undefined
              }
            />
            {loadedClientScope === clientScope && activity.length > 0 && (
              <div className="activity-summary">
                <h3>Monitored categories</h3>
                <BreakdownBar
                  active={active}
                  label="Monitored torrent activity, deduplicated across categories"
                  values={[
                    {
                      label: "Downloading",
                      value: activity.reduce(
                        (sum, item) => sum + item.downloading,
                        0,
                      ),
                      tone: "teal",
                    },
                    {
                      label: "Seeding",
                      value: activity.reduce(
                        (sum, item) => sum + item.seeding,
                        0,
                      ),
                      tone: "orange",
                    },
                    {
                      label: "Stopped / paused",
                      value: activity.reduce(
                        (sum, item) => sum + item.stopped,
                        0,
                      ),
                      tone: "muted",
                    },
                    {
                      label: "Other",
                      value: activity.reduce(
                        (sum, item) => sum + item.other,
                        0,
                      ),
                      tone: "subtle",
                    },
                  ]}
                />
                <p className="hint">
                  {activity
                    .reduce((sum, item) => sum + item.torrentCount, 0)
                    .toLocaleString()}{" "}
                  unique torrents · independent of category search
                  {activity.length <
                  (selection === TORRENT_AGGREGATE_SELECTION
                    ? instances.length
                    : 1)
                    ? " · Some clients unavailable; showing partial coverage"
                    : ""}
                </p>
              </div>
            )}
            <TorrentAutomationIssues
              clientId={isAggregate ? undefined : selection || undefined}
              protectionRequest={active ? protectionRequest : undefined}
            />
            <div className="arr-catalog-summary">{summaryLine}</div>
            {body}
          </div>
        </div>
      </div>
    </section>
  );
}

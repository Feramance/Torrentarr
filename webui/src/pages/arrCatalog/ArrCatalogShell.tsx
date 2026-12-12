import { RefreshButton, ViewError } from "../../components/ViewFeedback";
import { useInstanceSelection } from "../../hooks/useInstanceSelection";
import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type JSX,
} from "react";
import { CatalogStatistics } from "../../components/CatalogStatistics";
import { getArrList } from "../../api/client";
import type { ArrInfo } from "../../api/types";
import { arrTypeLabel } from "../../config/arrSections";
import { ArrBrowseModeToggle } from "../../components/arr/ArrBrowseModeToggle";
import { useSearch } from "../../context/SearchContext";
import { useToast } from "../../context/ToastContext";
import { useWebUI } from "../../context/WebUIContext";
import { useArrBrowseMode } from "../../hooks/useArrBrowseMode";
import { useArrIconGridPageSize } from "../../hooks/useArrIconGridPageSize";
import type { Hashable } from "../../utils/dataSync";
import { refreshPendingPosterObservers } from "../../utils/sharedIntersectionObserver";
import { ArrCatalogDetailModalHost } from "./ArrCatalogDetailModalHost";
import type {
  ArrCatalogDefinition,
  ArrCatalogModalSelection,
} from "./definition";
import { reconcileArrCatalogSelection } from "./utils";
import { useAggregateCatalogLoader } from "./useAggregateCatalogLoader";

interface ArrCatalogShellProps<
  TInstRow extends Hashable,
  TAggRow extends Hashable,
  TFilters extends Record<string, unknown>,
  TInstSeed,
  TAggSeed,
  TLiveRow,
  TAggResp,
  TRollup,
> {
  readonly definition: ArrCatalogDefinition<
    TInstRow,
    TAggRow,
    TFilters,
    TInstSeed,
    TAggSeed,
    TLiveRow,
    TAggResp,
    TRollup
  >;
  readonly active: boolean;
  readonly selectedInstance?: string;
  readonly onSelectInstance?: (instance: string) => void;
}

/**
 * Shared shell for the Radarr / Sonarr / Lidarr catalog pages.
 *
 * Owns:
 * - Instances list + selection, sidebar + mobile select.
 * - Global search registration with a single ref-based handler (so toggling filters
 *   no longer re-registers — aligned across Arrs).
 * - Browse mode persisted via [`useArrBrowseMode`](../../hooks/useArrBrowseMode.ts).
 * - Icon-grid page-size measurement via
 *   [`useArrIconGridPageSize`](../../hooks/useArrIconGridPageSize.ts).
 * - Filter state (driven by the per-Arr filter spec).
 * - Aggregate state machine via [`useAggregateCatalogLoader`](./useAggregateCatalogLoader.ts).
 * - Per-Arr instance pipeline by calling `definition.useInstancePipeline` (each Arr
 *   chooses flat vs grouped strategy internally).
 * - Detail modal selection + routing to [`ArrCatalogDetailModalHost`](./ArrCatalogDetailModalHost.tsx).
 *
 * Per-Arr definition supplies: filter spec, aggregate adapter, instance pipeline hook,
 * body renderers (aggregate + instance), modal renderer, and search placeholder copy.
 */
export function ArrCatalogShell<
  TInstRow extends Hashable,
  TAggRow extends Hashable,
  TFilters extends Record<string, unknown>,
  TInstSeed,
  TAggSeed,
  TLiveRow,
  TAggResp,
  TRollup,
>({
  definition,
  active,
  selectedInstance,
  onSelectInstance,
}: ArrCatalogShellProps<
  TInstRow,
  TAggRow,
  TFilters,
  TInstSeed,
  TAggSeed,
  TLiveRow,
  TAggResp,
  TRollup
>): JSX.Element {
  const { push } = useToast();
  const [loadError, setLoadError] = useState("");
  const {
    value: globalSearch,
    setValue: setGlobalSearch,
    register,
    clearHandler,
  } = useSearch();
  const { liveArr } = useWebUI();

  const [instances, setInstances] = useState<ArrInfo[]>([]);
  const [selection, setSelection] = useInstanceSelection({
    selectedInstance,
    onSelectInstance,
  });
  const [filters, setFilters] = useState<TFilters>(definition.initialFilters);
  const [modalSelection, setModalSelection] = useState<ArrCatalogModalSelection<
    TInstSeed | TAggSeed
  > | null>(null);

  useEffect(() => {
    if (!active) setModalSelection(null);
  }, [active]);

  const selectionRef = useRef<string | "aggregate" | "">(selection);
  selectionRef.current = selection;
  const globalSearchRef = useRef(globalSearch);
  globalSearchRef.current = globalSearch;
  const backendReadyWarnedRef = useRef(false);

  const { mode: browseMode, setMode: setBrowseMode } = useArrBrowseMode(
    definition.kind,
  );
  const { gridRef, roundPageSize } = useArrIconGridPageSize(
    browseMode === "icon",
    active,
  );

  // After keep-alive unhide, force IntersectionObserver to recheck posters that never loaded.
  useEffect(() => {
    if (!active || browseMode !== "icon") {
      return;
    }
    const id = window.requestAnimationFrame(() => {
      refreshPendingPosterObservers();
    });
    return () => window.cancelAnimationFrame(id);
  }, [active, browseMode]);

  const aggregatePageSize = useMemo(
    () => roundPageSize(definition.aggregate.basePageSize),
    [roundPageSize, definition.aggregate.basePageSize],
  );

  const iconInstancePageSize = useMemo(
    () => roundPageSize(definition.aggregate.basePageSize),
    [roundPageSize, definition.aggregate.basePageSize],
  );

  // Single search-handler registration whose closure reads filter / selection from
  // refs.  Aligned across Arrs (Sonarr previously re-registered when `onlyMissing`
  // toggled — this is harmless because the new handler reads the latest filter
  // value via ref).
  const registerSearchHandler = useCallback(
    (handler: (term: string) => void) => {
      register(handler);
      return () => clearHandler(handler);
    },
    [register, clearHandler],
  );

  const loadInstances = useCallback(async () => {
    try {
      const data = await getArrList();
      setLoadError("");
      if (data.ready === false && !backendReadyWarnedRef.current) {
        backendReadyWarnedRef.current = true;
        push(
          `${arrTypeLabel(definition.arrType)} backend is still initialising. Check the logs if this persists.`,
          "info",
        );
      } else if (data.ready) {
        backendReadyWarnedRef.current = true;
      }
      const filtered = (data.arr || []).filter(
        (arr) => arr.type === definition.arrType,
      );
      setInstances(filtered);
      if (!filtered.length) {
        setSelection("aggregate");
        return;
      }
      const sel = selectionRef.current;
      setSelection(reconcileArrCatalogSelection(filtered, sel));
    } catch (error) {
      setLoadError(
        error instanceof Error
          ? error.message
          : `Unable to load ${arrTypeLabel(definition.arrType)} instances`,
      );
    }
  }, [push, definition.arrType, setSelection]);

  useEffect(() => {
    if (!active) return;
    void loadInstances();
  }, [active, loadInstances]);

  const isAggregate = selection === "aggregate";

  const aggLoader = useAggregateCatalogLoader<
    TAggRow,
    TAggResp,
    TFilters,
    TRollup
  >({
    active,
    selection: isAggregate ? "aggregate" : "",
    instances,
    liveArr,
    globalSearch,
    filters,
    initialFilters: definition.initialFilters,
    adapter: definition.aggregate,
    aggregatePageSize,
  });

  const instanceLabel = useMemo(() => {
    if (!selection || selection === "aggregate") return "";
    return (
      instances.find((i) => i.name === selection)?.name || String(selection)
    );
  }, [instances, selection]);

  const instancePipeline = definition.useInstancePipeline({
    active,
    selection:
      !selection || selection === "aggregate" ? null : (selection as string),
    instanceLabel,
    filters,
    browseMode,
    polling:
      Boolean(active) &&
      Boolean(liveArr) &&
      Boolean(selection) &&
      selection !== "aggregate",
    roundPageSize,
    globalSearchRef,
    registerSearchHandler,
    iconInstancePageSize,
  });

  const loading = isAggregate ? aggLoader.loading : instancePipeline.loading;
  const error =
    loadError || (isAggregate ? aggLoader.error : instancePipeline.error);
  const refresh = () => {
    setLoadError("");
    void loadInstances();
    if (isAggregate) aggLoader.refresh();
    else instancePipeline.refresh();
    window.dispatchEvent(new Event("torrentarr:statistics-refresh"));
  };
  const hasFilters =
    Boolean(globalSearch) ||
    definition.filterControls.some(
      (control) =>
        control.getValue(filters) !==
        control.getValue(definition.initialFilters),
    );
  const clearFilters = () => {
    setGlobalSearch("");
    setFilters(definition.initialFilters);
  };

  const renderContext = useMemo(
    () => ({
      instances,
      instanceCount: instances.length,
      browseMode,
      iconGridRef: gridRef,
      filters,
      selection: (selection || "aggregate") as string | "aggregate",
    }),
    [instances, browseMode, gridRef, filters, selection],
  );

  const handleAggSelect = useCallback(
    (row: TAggRow) => {
      const sel = definition.buildAggregateSelection(row, instances);
      if (sel) setModalSelection(sel);
    },
    [definition, instances],
  );

  const handleInstanceSelect = useCallback(
    (row: TInstRow) => {
      if (!selection || selection === "aggregate") return;
      const sel = definition.buildInstanceSelection(
        row,
        selection,
        instanceLabel,
        instances,
      );
      if (sel) setModalSelection(sel);
    },
    [definition, selection, instanceLabel, instances],
  );

  const catalogTitle =
    instanceLabel ||
    (instances.length > 1
      ? `All ${arrTypeLabel(definition.arrType)}`
      : arrTypeLabel(definition.arrType));

  return (
    <section className="card" aria-label={catalogTitle}>
      <div className="card-body">
        <div className="catalog-workspace">
          <div className="pane section-stack">
            <div className="page-toolbar">
              <div className="field toolbar-search">
                <label htmlFor={`${definition.kind}-search`}>Search</label>
                <input
                  id={`${definition.kind}-search`}
                  type="search"
                  placeholder={definition.searchPlaceholder}
                  value={globalSearch}
                  onChange={(event) => setGlobalSearch(event.target.value)}
                />
              </div>
              {definition.filterControls.map((control) => {
                if (control.mode === "instanceOnly" && isAggregate) {
                  return null;
                }
                return (
                  <div
                    key={control.id}
                    className="field"
                    style={{
                      flex: "0 0 auto",
                      minWidth: `${control.minWidth ?? 140}px`,
                    }}
                  >
                    <label htmlFor={`${definition.kind}-${control.id}`}>
                      {control.label}
                    </label>
                    <select
                      id={`${definition.kind}-${control.id}`}
                      value={control.getValue(filters)}
                      onChange={(event) =>
                        setFilters((prev) =>
                          control.setValue(prev, event.target.value),
                        )
                      }
                    >
                      {control.options.map((opt) => (
                        <option key={opt.value} value={opt.value}>
                          {opt.label}
                        </option>
                      ))}
                    </select>
                  </div>
                );
              })}
              <div className="field" style={{ flex: "0 0 auto" }}>
                <label>View</label>
                <ArrBrowseModeToggle
                  mode={browseMode}
                  onChange={setBrowseMode}
                  idPrefix={definition.kind}
                />
              </div>
              {hasFilters && (
                <button
                  className="btn ghost"
                  type="button"
                  onClick={clearFilters}
                >
                  Clear filters
                </button>
              )}
              <RefreshButton loading={loading} onRefresh={refresh} />
            </div>

            {error && (
              <ViewError
                message={error}
                staleAt={
                  isAggregate
                    ? aggLoader.lastUpdated
                    : instancePipeline.lastUpdated
                }
                onRetry={refresh}
              />
            )}
            <CatalogStatistics
              kind={definition.kind}
              instance={selection || undefined}
              active={active && instances.length > 0}
            />
            {isAggregate
              ? definition.renderAggregateBody({
                  ...renderContext,
                  rows: aggLoader.visibleRows,
                  rowOrder: aggLoader.rowOrder,
                  rowsStore: aggLoader.rowsStore,
                  loading: aggLoader.loading,
                  emptyStateReady: aggLoader.emptyStateReady,
                  total: aggLoader.total,
                  page: aggLoader.page,
                  totalPages: aggLoader.totalPages,
                  aggregatePageSize,
                  summary: aggLoader.summary,
                  lastUpdated: aggLoader.lastUpdated,
                  onPageChange: aggLoader.setPage,
                  onRowSelect: handleAggSelect,
                })
              : selection
                ? definition.renderInstanceBody({
                    ...renderContext,
                    ...instancePipeline,
                    category: selection as string,
                    instanceLabel,
                    onRowSelect: handleInstanceSelect,
                  })
                : null}
          </div>
        </div>
      </div>
      {modalSelection ? (
        <ArrCatalogDetailModalHost
          definition={definition}
          selection={modalSelection}
          instanceStore={instancePipeline.rowsStore}
          aggregateStore={aggLoader.rowsStore}
          onClose={() => setModalSelection(null)}
        />
      ) : null}
    </section>
  );
}

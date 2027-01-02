import { EmptyState } from "../components/EmptyState";
import { LoadingState, ViewError } from "../components/ViewFeedback";
import type { MaintenanceSection } from "../config/settingsSections";
import { BreakdownBar } from "../components/Statistics";
import { CopyButton } from "../components/CopyButton";
import { requestNavigateTab } from "../utils/navigateTab";
import {
  Fragment,
  useCallback,
  useEffect,
  useRef,
  useState,
  type JSX,
} from "react";
import equal from "fast-deep-equal";
import { get, set } from "lodash-es";
import {
  ConfigApiError,
  applyMaintenance,
  cancelMaintenanceRun,
  getConfig,
  getConfigSchema,
  updateConfig,
  getMaintenanceHistory,
  getMaintenanceStatus,
  getTorrentClients,
  maintenanceCommand,
  previewMaintenance,
} from "../api/client";
import type {
  ConfigDocument,
  ConfigurationApplicationStatus,
  MaintenanceOperation,
  MaintenancePlan,
  MaintenanceRunSummary,
  MaintenanceStatus,
  TorrentClientInfo,
} from "../api/types";
import {
  maintenanceActionTitle,
  maintenanceCategories,
  maintenanceOperations,
  maintenanceToolForPath,
} from "../config/maintenanceOperations";
import { useInterval } from "../hooks/useInterval";
import { ConfigFieldsLock, FieldGroup } from "./config/configFieldComponents";
import { SettingsCardStatus } from "./config/ConfigOverviewCard";
import { configureConfigFields, getClientFields } from "./config/configFields";
import { maintenanceSharedGroups } from "./config/configGroups";
import {
  buildSectionChanges,
  editableClientId,
  focusFirstValidationError,
  getValue,
  parseFieldValue,
  setValue,
  validationErrorsFromApi,
} from "./config/configDocumentUtils";
import { validateFieldGroup } from "./config/configValidation";
import { formatConfigSaveMessage } from "./config/configSaveResult";
import type { FieldDefinition, ValidationError } from "./config/configTypes";

const runOutcomeTone: Record<string, string> = {
  success: "completed",
  partial: "blocked",
  failed: "failed",
};

const bytes = (value: number) =>
  value >= 1024 ** 3
    ? `${(value / 1024 ** 3).toFixed(1)} GiB`
    : value >= 1024 ** 2
      ? `${(value / 1024 ** 2).toFixed(1)} MiB`
      : `${value.toLocaleString()} bytes`;
const time = (value?: string | null) =>
  value ? new Date(value).toLocaleString() : "—";

export function MaintenanceView({
  active = true,
  section = "Shared Settings",
  onSectionChange,
  requestedClient,
  onDirtyChange,
}: {
  active?: boolean;
  section?: MaintenanceSection;
  onSectionChange?: (section: MaintenanceSection) => void;
  requestedClient?: { id: string };
  onDirtyChange?: (dirty: boolean) => void;
}): JSX.Element {
  const [clients, setClients] = useState<TorrentClientInfo[]>([]);
  const [clientId, setClientId] = useState("");
  const [config, setConfig] = useState<ConfigDocument>({});
  const [draft, setDraft] = useState<ConfigDocument>({});
  const [fields, setFields] = useState<FieldDefinition[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [status, setStatus] = useState<MaintenanceStatus>();
  const [history, setHistory] = useState<MaintenanceRunSummary[]>([]);
  const [plan, setPlan] = useState<MaintenancePlan>();
  const [previewSection, setPreviewSection] = useState<MaintenanceSection>();
  const [errors, setErrors] = useState<ValidationError[]>([]);
  const validationFocus = useRef<ValidationError | undefined>(undefined);
  const [busy, setBusy] = useState(false);
  const busyRef = useRef(false);
  const [error, setError] = useState("");
  const [loadError, setLoadError] = useState("");
  const [reload, setReload] = useState(0);
  const [application, setApplication] =
    useState<ConfigurationApplicationStatus>();
  const [notice, setNotice] = useState("");
  const [page, setPage] = useState(0);
  const [now, setNow] = useState(Date.now);
  const pendingClient = useRef(requestedClient?.id);
  const activeRef = useRef(active);
  activeRef.current = active;
  const selectedClient = useRef(clientId);
  const refreshRequest = useRef<AbortController | null>(null);
  const settingsRequest = useRef<AbortController | null>(null);
  useEffect(() => {
    const receive = (event: Event) => {
      const next = (event as CustomEvent<ConfigurationApplicationStatus>)
        .detail;
      setApplication((current) =>
        !current || next.acceptedRevision >= current.acceptedRevision
          ? next
          : current,
      );
    };
    window.addEventListener("torrentarr:configuration", receive);
    return () =>
      window.removeEventListener("torrentarr:configuration", receive);
  }, []);

  const dirty = !equal(
    draft.Maintenance,
    (get(config, clientPath(clientId), {}) as ConfigDocument).Maintenance,
  );
  const dirtyRef = useRef(false);
  dirtyRef.current = loaded && dirty;
  useEffect(() => {
    onDirtyChange?.(loaded && dirty);
  }, [dirty, loaded, onDirtyChange]);
  function clientPath(id: string): string[] {
    return ["TorrentClient", id];
  }
  function selectClient(id: string, source = config) {
    if (busyRef.current) return;
    if (
      dirtyRef.current &&
      !window.confirm(
        "Discard unsaved maintenance settings and switch clients?",
      )
    )
      return;
    const path = clientPath(id);
    selectedClient.current = id;
    setClientId(id);
    setDraft(structuredClone(get(source, path, {}) as ConfigDocument));
    setPlan(undefined);
    setErrors([]);
    setPage(0);
    setNotice("");
  }
  const cancelRefresh = useCallback(() => {
    refreshRequest.current?.abort();
    refreshRequest.current = null;
  }, []);
  const refresh = useCallback(
    async (replace = false) => {
      if (!activeRef.current || (refreshRequest.current && !replace)) return;
      cancelRefresh();
      const request = new AbortController();
      refreshRequest.current = request;
      const currentRequest = () =>
        activeRef.current &&
        refreshRequest.current === request &&
        !request.signal.aborted;
      try {
        const [nextClients, nextStatus, nextHistory] = await Promise.all([
          getTorrentClients(request.signal),
          getMaintenanceStatus(request.signal),
          getMaintenanceHistory(request.signal),
        ]);
        if (!currentRequest()) return;
        setClients(nextClients);
        setStatus(nextStatus);
        setHistory(nextHistory);
        setNow(Date.now());
        setPlan((current) =>
          current &&
          nextStatus.configurationFingerprint &&
          current.configurationFingerprint !==
            nextStatus.configurationFingerprint
            ? undefined
            : current,
        );
      } catch (e) {
        if (currentRequest()) {
          setError(String(e));
          request.abort();
        }
      } finally {
        if (refreshRequest.current === request) refreshRequest.current = null;
      }
    },
    [cancelRefresh],
  );
  useEffect(() => {
    if (!active) return;
    activeRef.current = true;
    const request = new AbortController();
    settingsRequest.current = request;
    void Promise.all([
      getConfig(request.signal),
      getConfigSchema(request.signal),
    ])
      .then(([document, schema]) => {
        if (request.signal.aborted || !activeRef.current || dirtyRef.current)
          return;
        setLoadError("");
        configureConfigFields(schema);
        setFields(
          getClientFields().filter(
            (field) => field.path?.[0] === "Maintenance",
          ),
        );
        setConfig(document);
        setLoaded(true);
        const ids = Object.keys(
          (document.TorrentClient as ConfigDocument) ?? {},
        );
        const selected =
          pendingClient.current && ids.includes(pendingClient.current)
            ? pendingClient.current
            : ids.includes(clientId)
              ? clientId
              : ids[0] ?? "";
        pendingClient.current = undefined;
        const path = clientPath(selected);
        selectedClient.current = selected;
        setClientId(selected);
        setDraft(structuredClone(get(document, path, {}) as ConfigDocument));
      })
      .catch((e) => {
        if (!request.signal.aborted && activeRef.current)
          setLoadError(String(e));
      });
    void refresh(true);
    return () => {
      activeRef.current = false;
      request.abort();
      cancelRefresh();
    };
    // Reload saved settings when returning, while preserving a pending draft.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active, cancelRefresh, refresh, reload]);
  useEffect(() => {
    pendingClient.current = requestedClient?.id;
  }, [requestedClient]);
  useEffect(() => {
    const id = pendingClient.current;
    if (busy || !loaded || !id || !get(config, clientPath(id))) return;
    pendingClient.current = undefined;
    if (id !== clientId) selectClient(id);
    // The pending identity changes only on explicit navigation or deferred completion.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [requestedClient, busy, loaded]);
  useEffect(() => {
    const beforeUnload = (event: BeforeUnloadEvent) => {
      if (dirtyRef.current) {
        event.preventDefault();
        event.returnValue = "";
      }
    };
    window.addEventListener("beforeunload", beforeUnload);
    return () => window.removeEventListener("beforeunload", beforeUnload);
  }, []);
  useInterval(
    () => {
      void refresh();
    },
    active ? (status?.running || busy ? 1000 : 10000) : null,
  );
  const act = async (work: () => Promise<void>) => {
    if (busyRef.current) return;
    cancelRefresh();
    busyRef.current = true;
    setBusy(true);
    setError("");
    setNotice("");
    try {
      await work();
      await refresh(true);
    } catch (e) {
      setError(String(e));
    } finally {
      busyRef.current = false;
      setBusy(false);
    }
  };
  const revealErrors = (next: ValidationError[], target = next[0]) => {
    setErrors([...next]);
    const fieldPath = target?.path.slice(clientPath(clientId).length) ?? [];
    const operation = maintenanceToolForPath(fieldPath);
    const tool = maintenanceOperations.find(
      (item) => item.operation === operation,
    );
    validationFocus.current = target;
    onSectionChange?.(tool?.category ?? "Shared Settings");
  };
  useEffect(() => {
    if (active && validationFocus.current) {
      focusFirstValidationError([validationFocus.current]);
      validationFocus.current = undefined;
    }
  }, [active, section, errors]);
  const save = async () => {
    if (busyRef.current || !editableClientId(clientId)) return;
    const path = clientPath(clientId);
    const validation: ValidationError[] = [];
    validateFieldGroup(validation, fields, draft, path, {
      root: config,
      section: draft,
      sectionKey: path.join("."),
    });
    if (validation.length) {
      revealErrors(validation);
      return;
    }
    cancelRefresh();
    settingsRequest.current?.abort();
    busyRef.current = true;
    setBusy(true);
    setError("");
    setNotice("");
    try {
      const next = structuredClone(config);
      set(next, path, draft);
      const changes = buildSectionChanges(
        next,
        config,
        [...path, "Maintenance"].join("."),
        new Map(),
      );
      if (!Object.keys(changes).length) return;
      const result = await updateConfig({ changes });
      setApplication(result.application);
      // A load started before this save cannot restore the old document after dirty clears.
      settingsRequest.current?.abort();
      const saved = await getConfig();
      setConfig(saved);
      setDraft(structuredClone(get(saved, path, {}) as ConfigDocument));
      setErrors([]);
      setPlan(undefined);
      setNotice(
        formatConfigSaveMessage(
          result.reloadType,
          result.configReloaded,
          result.affectedInstances,
          Object.keys(changes),
          result.application,
        ),
      );
      window.dispatchEvent(
        new CustomEvent("torrentarr:manage-saved", {
          detail: { path, maintenance: get(saved, [...path, "Maintenance"]) },
        }),
      );
      await refresh(true);
    } catch (e) {
      if (e instanceof ConfigApiError && e.validationErrors.length)
        revealErrors(validationErrorsFromApi(e.validationErrors));
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      busyRef.current = false;
      setBusy(false);
    }
  };
  const edit = (path: string[], field: FieldDefinition, value: unknown) => {
    if (busyRef.current) return;
    setDraft((previous) => {
      const next = structuredClone(previous);
      setValue(next, path, parseFieldValue(field, value));
      return next;
    });
    setPlan(undefined);
    setErrors([]);
    setNotice("");
  };
  const renderFields = (selected: FieldDefinition[], title: string | null) =>
    selected.length ? (
      <ConfigFieldsLock disabled={busy || !editableClientId(clientId)}>
        <FieldGroup
          title={title}
          fields={selected}
          state={draft}
          basePath={[]}
          sectionKey={clientPath(clientId).join(".")}
          onChange={edit}
          validationErrors={errors}
        />
      </ConfigFieldsLock>
    ) : null;
  const shared = fields.filter(
    (field) => !maintenanceToolForPath(field.path ?? []),
  );
  const expired = !!plan && new Date(plan.expiresAt).getTime() <= now;
  const candidateActions = plan?.actions.filter((a) => !a.blockedReason) ?? [];
  const toRecycle = candidateActions.filter(
    (a) => a.kind === "QuarantineFile" || a.kind === "RecycleContent",
  );
  const emptyOrphanFolders = candidateActions.filter(
    (a) => a.kind === "DeleteEmptyOrphanDirectory",
  );
  const orphanDeletes = candidateActions.filter(
    (a) => a.kind === "DeleteOrphanFile",
  );
  const toDelete = candidateActions.filter((a) => a.kind === "DeleteContent");
  const duplicateRecords = candidateActions.filter(
    (a) => a.kind === "RemoveDuplicateEntry",
  );
  const toPurge = candidateActions.filter(
    (a) => a.kind === "DeleteExpiredRecycleItem",
  );
  const selectedHistory = history.filter((run) =>
    run.clientInstanceIds.includes(clientId),
  );
  const currentRuns =
    status?.currentRuns ?? (status?.currentRun ? [status.currentRun] : []);
  const clientRunning = currentRuns.some((run) =>
    run.clientInstanceIds.includes(clientId),
  );
  const continueInspection =
    !!plan?.canContinueInspection && plan.actions.length === 0;
  const ready =
    !!plan &&
    !expired &&
    !plan.isDraft &&
    !plan.criticalErrors.length &&
    (candidateActions.length > 0 || continueInspection) &&
    !dirty;
  const preview = (operation: MaintenanceOperation) =>
    void act(async () => {
      setPlan(undefined);
      setPage(0);
      setPreviewSection(section);
      const reviewed = await previewMaintenance([clientId], [operation]);
      // A status poll begun while previewing may still describe the earlier configuration.
      cancelRefresh();
      if (activeRef.current && selectedClient.current === clientId)
        setPlan(reviewed);
    });
  return (
    <section aria-label="Maintenance" className="maintenance-workspace">
      <div className="maintenance-workspace__body">
        <div className="page-toolbar manage-toolbar">
          <div className="field">
            <label htmlFor="manage-client">Torrent client</label>
            <select
              id="manage-client"
              aria-label="Torrent client"
              value={clientId}
              disabled={busy}
              onChange={(event) => selectClient(event.target.value)}
            >
              {clients.map((client) => (
                <option key={client.id} value={client.id}>
                  {client.id}
                </option>
              ))}
            </select>
          </div>
          {section !== "Recent Runs" && (
            <>
              <button
                className="btn primary"
                disabled={
                  !loaded ||
                  !clientId ||
                  !editableClientId(clientId) ||
                  !dirty ||
                  busy ||
                  clientRunning
                }
                onClick={() => void save()}
              >
                Save
              </button>
              <button
                className="btn"
                disabled={!dirty || busy}
                onClick={() => {
                  setDraft(
                    structuredClone(
                      get(config, clientPath(clientId), {}) as ConfigDocument,
                    ),
                  );
                  setErrors([]);
                  setNotice("");
                }}
              >
                Discard changes
              </button>
            </>
          )}
        </div>
        {clientId &&
          !editableClientId(clientId) &&
          section !== "Recent Runs" && (
            <p role="status">
              This client ID requires editing config.toml directly.
            </p>
          )}
        {dirty && section !== "Recent Runs" && (
          <p role="status">
            Unsaved settings. Save before checking or running tools.
          </p>
        )}
        {!loaded && !loadError && (
          <LoadingState>Loading settings…</LoadingState>
        )}
        {loadError && (
          <ViewError
            message={loadError}
            onRetry={() => {
              setLoadError("");
              setReload((value) => value + 1);
            }}
          />
        )}
        {loaded && !clientId && (
          <EmptyState title="No torrent clients configured." />
        )}
        {error && <ViewError message={error} />}
        {notice && <p role="status">{notice}</p>}
        {application && application.state !== "applied" && (
          <p role="status">
            {application.error ??
              (application.state === "pending"
                ? "Configuration saved; synchronising configuration with workers"
                : "Configuration could not be applied completely")}
            {Object.entries(application.components ?? {})
              .filter(([, component]) => component.error)
              .map(([name, component]) => (
                <span key={name}>
                  {" "}
                  {name}: {component.error}
                </span>
              ))}
          </p>
        )}
        {errors.length > 0 && (
          <ul role="alert">
            {errors.map(({ path, message }) => (
              <li key={path.join(".")}>
                {message}{" "}
                <button
                  className="btn ghost"
                  onClick={() => revealErrors(errors, { path, message })}
                >
                  Review setting
                </button>
              </li>
            ))}
          </ul>
        )}
        {clientId && loaded && (
          <>
            {section === "Shared Settings" && (
              <div className="maintenance-shared">
                <p>
                  Scope, paths, recycling, and safeguards shared by these tools.
                  Manual applies a reviewed preview once. Automatic runs on the
                  saved schedule, including after restart. Saving enables future
                  scheduled runs and never executes a tool immediately.
                </p>
                {maintenanceSharedGroups(shared).map((group) => (
                  <Fragment key={group.title}>
                    {renderFields(group.fields, group.title)}
                  </Fragment>
                ))}
              </div>
            )}
            {maintenanceCategories
              .filter((category) => category === section)
              .map((category) => (
                <div className="manage-group" key={category}>
                  {maintenanceOperations
                    .filter((tool) => tool.category === category)
                    .map((tool) => {
                      const toolFields = fields.filter(
                        (field) =>
                          maintenanceToolForPath(field.path ?? []) ===
                          tool.operation,
                      );
                      const policyPath = [
                        "Maintenance",
                        "Operations",
                        tool.operation,
                      ];
                      const mode =
                        getValue(draft, [...policyPath, "ExecutionMode"]) ??
                        "manual";
                      const schedule = String(
                        getValue(draft, [...policyPath, "Schedule"]) ||
                          getValue(draft, ["Maintenance", "Schedule"]) ||
                          "Not configured",
                      );
                      const visibleFields = toolFields.filter(
                        (field) =>
                          field.path?.at(-1) !== "Schedule" ||
                          mode === "automatic" ||
                          errors.some((error) =>
                            equal(error.path, [
                              ...clientPath(clientId),
                              ...(field.path ?? []),
                            ]),
                          ),
                      );
                      const essential = visibleFields.filter((field) => {
                        const key = field.path?.slice(1).join(".") ?? "";
                        return (
                          tool.essential.includes(key) ||
                          key === `Operations.${tool.operation}.Enabled` ||
                          key ===
                            `Operations.${tool.operation}.ExecutionMode` ||
                          key === `Operations.${tool.operation}.Schedule`
                        );
                      });
                      const advanced = visibleFields.filter(
                        (field) => !essential.includes(field),
                      );
                      const operationStatus = status?.operations?.find(
                        (item) =>
                          item.clientInstanceId === clientId &&
                          item.operation === tool.operation,
                      );
                      const includesTool = (run: MaintenanceRunSummary) =>
                        run.operationResults?.some(
                          (result) =>
                            result.clientInstanceId === clientId &&
                            result.operation === tool.operation,
                        );
                      const latest = selectedHistory.find(includesTool);
                      const toolRunning = currentRuns.some(includesTool);
                      return (
                        <section
                          className="config-section manage-tool"
                          key={tool.operation}
                          aria-label={tool.title}
                        >
                          <header className="manage-tool-heading">
                            <div>
                              <h2 className="config-section__heading">
                                {tool.title}
                              </h2>
                              <div className="manage-tool-meta">
                                <SettingsCardStatus
                                  label={
                                    operationStatus
                                      ? operationStatus.enabled
                                        ? "Enabled"
                                        : "Disabled"
                                      : "Status unavailable"
                                  }
                                  tone={
                                    operationStatus?.enabled ? "ok" : "neutral"
                                  }
                                />
                                {toolRunning && (
                                  <SettingsCardStatus
                                    label="Running"
                                    tone="ok"
                                  />
                                )}
                                {dirty && (
                                  <span className="config-overview-dirty">
                                    Unsaved settings
                                  </span>
                                )}
                              </div>
                            </div>
                            <dl className="settings-card-facts">
                              <div>
                                <dt>Execution mode</dt>
                                <dd>
                                  {operationStatus
                                    ? operationStatus.executionMode ===
                                      "automatic"
                                      ? "Automatic"
                                      : "Manual"
                                    : "—"}
                                </dd>
                              </div>
                              <div>
                                <dt>Last result</dt>
                                <dd>{latest?.result ?? "Not run"}</dd>
                              </div>
                              <div>
                                <dt>Next run</dt>
                                <dd>{time(operationStatus?.nextRun)}</dd>
                              </div>
                            </dl>
                            <p className="manage-tool-purpose hint">
                              {tool.description}
                            </p>
                          </header>
                          <div className="config-section__body section-stack">
                            {renderFields(essential, null)}
                            {mode === "automatic" && (
                              <p className="hint">
                                Effective schedule (UTC): {schedule}. Save to
                                activate future scheduled runs.
                              </p>
                            )}
                            {renderFields(advanced, "Advanced")}
                            <div className="actions">
                              <button
                                type="button"
                                className="btn ghost"
                                onClick={() =>
                                  onSectionChange?.("Shared Settings")
                                }
                              >
                                Shared settings
                              </button>
                              <button
                                className="btn"
                                disabled={
                                  dirty ||
                                  busy ||
                                  toolRunning ||
                                  !operationStatus?.enabled
                                }
                                onClick={() => preview(tool.operation)}
                              >
                                Check {tool.title.toLowerCase()}
                              </button>
                              {operationStatus?.authorized &&
                                operationStatus.executionMode ===
                                  "automatic" && (
                                  <button
                                    className="btn"
                                    disabled={dirty || busy || toolRunning}
                                    onClick={() =>
                                      void act(async () => {
                                        const result =
                                          (await maintenanceCommand(
                                            "run",
                                            [clientId],
                                            [tool.operation],
                                          )) as MaintenanceRunSummary;
                                        setNotice(
                                          `${result.result}: ${result.applied} changes applied.`,
                                        );
                                      })
                                    }
                                  >
                                    Run now
                                  </button>
                                )}
                            </div>
                          </div>
                        </section>
                      );
                    })}
                </div>
              ))}
          </>
        )}
        {currentRuns.map((run) => (
          <p role="status" key={run.runId}>
            Run in progress ({run.clientInstanceIds.join(", ")}): {run.applied}{" "}
            applied, {run.failed} failed. An action already sent may finish
            after cancellation.{" "}
            <button
              className="btn"
              onClick={() => {
                cancelRefresh();
                void cancelMaintenanceRun(run.runId)
                  .then(() => refresh(true))
                  .catch((e) => {
                    if (activeRef.current) setError(String(e));
                  });
              }}
            >
              Cancel run
            </button>
          </p>
        ))}
        {previewSection === section && (
          <section className="config-section">
            <h2 className="config-section__heading">
              Preview results
              {plan
                ? ` · ${candidateActions.length} changes available`
                : " · Not checked"}
            </h2>
            <div className="config-section__body">
              {!plan ? (
                <p>
                  Not checked. Opening this page does not scan or change files.
                </p>
              ) : (
                <>
                  {expired && (
                    <p role="status">
                      Preview expired. Check again before applying.
                    </p>
                  )}
                  {plan.criticalErrors.map((message) => (
                    <p role="alert" key={message}>
                      {message}
                    </p>
                  ))}
                  <p>
                    To recycle: {toRecycle.length} files (
                    {bytes(toRecycle.reduce((sum, a) => sum + a.bytes, 0))}). To
                    purge: {toPurge.length} entries (
                    {bytes(toPurge.reduce((sum, a) => sum + a.bytes, 0))}).
                    Permanently delete orphan files: {orphanDeletes.length}{" "}
                    files (
                    {bytes(orphanDeletes.reduce((sum, a) => sum + a.bytes, 0))}
                    ). Remove empty orphan folders: {emptyOrphanFolders.length}.
                    Permanently delete through client: {toDelete.length}{" "}
                    torrents (recycling disabled). Remove duplicate records:{" "}
                    {duplicateRecords.length} (files preserved). Blocked
                    candidate actions: {plan.blockedCount}. Blocked operations:{" "}
                    {plan.operationResults?.filter((r) => r.state === "blocked")
                      .length ?? 0}
                    .
                  </p>
                  <ul>
                    {plan.operationResults?.map((result) => (
                      <li key={result.operation}>
                        <strong>
                          {maintenanceOperations.find(
                            (tool) => tool.operation === result.operation,
                          )?.title ?? result.operation}
                          :{" "}
                        </strong>
                        {result.state === "disabled"
                          ? "Not checked — disabled"
                          : result.state === "blocked"
                            ? "Blocked"
                            : result.state === "partial"
                              ? "Partial"
                              : result.actionable
                                ? "Changes available"
                                : "Nothing found"}
                        {result.reason && ` — ${result.reason}`}
                      </li>
                    ))}
                  </ul>
                  {plan.diagnostics?.map((d) => (
                    <p key={`${d.clientInstanceId}-${d.code}`}>
                      {d.message} {d.remediation}
                      {d.examples?.map((example, index) => (
                        <span className="cleanup-path" key={index}>
                          {" "}
                          Client path: {example.clientPath} · Local path:{" "}
                          {example.localPath}
                        </span>
                      ))}
                    </p>
                  ))}
                  {plan.actions.length > 0 && (
                    <div className="table-wrap">
                      <table>
                        <thead>
                          <tr>
                            <th>Change</th>
                            <th>Target / path</th>
                            <th>Reason</th>
                          </tr>
                        </thead>
                        <tbody>
                          {plan.actions
                            .slice(page * 25, (page + 1) * 25)
                            .map((action) => (
                              <tr key={action.id}>
                                <td>{maintenanceActionTitle(action)}</td>
                                <td className="cleanup-path">
                                  {action.kind === "RemoveDuplicateEntry" ? (
                                    <>
                                      <div>
                                        Remove record:{" "}
                                        {action.torrentName ||
                                          action.torrentHash}{" "}
                                        · {action.clientInstanceId} (
                                        {action.torrentHash})
                                      </div>
                                      <div>
                                        Retain record:{" "}
                                        {action.arguments?.survivorClient} (
                                        {action.arguments?.survivorHash})
                                      </div>
                                    </>
                                  ) : (
                                    action.path ||
                                    action.torrentName ||
                                    action.torrentHash
                                  )}
                                </td>
                                <td>{action.blockedReason ?? action.reason}</td>
                              </tr>
                            ))}
                        </tbody>
                      </table>
                    </div>
                  )}
                  {plan.actions.length > 25 && (
                    <div className="actions">
                      <button
                        className="btn"
                        disabled={page === 0}
                        onClick={() => setPage((p) => p - 1)}
                      >
                        Previous
                      </button>
                      <span>Page {page + 1}</span>
                      <button
                        className="btn"
                        disabled={(page + 1) * 25 >= plan.actions.length}
                        onClick={() => setPage((p) => p + 1)}
                      >
                        Next
                      </button>
                    </div>
                  )}
                </>
              )}
              {continueInspection && (
                <p>
                  No file changes in this batch. Record inspection progress,
                  then check again to continue.
                </p>
              )}
              <button
                className="btn primary"
                disabled={!ready || busy || clientRunning}
                onClick={() =>
                  void act(async () => {
                    const reviewed = plan!;
                    setPlan(undefined);
                    const result = await applyMaintenance(
                      reviewed.planId,
                      true,
                    );
                    setNotice(
                      continueInspection
                        ? `${result.result}: no file changes applied. Check again to continue inspection.`
                        : `${result.result}: ${result.applied} changes applied. Recycled ${bytes(result.bytesMoved)}; reclaimed ${bytes(result.bytesReclaimed ?? 0)}.`,
                    );
                  })
                }
              >
                {continueInspection
                  ? "Record inspection progress"
                  : "Apply reviewed changes"}
                {candidateActions.length ? ` (${candidateActions.length})` : ""}
              </button>
            </div>
          </section>
        )}
        {section === "Recent Runs" && (
          <div className="maintenance-history">
            {selectedHistory.length > 0 && (
              <BreakdownBar
                key={clientId}
                active={active}
                unit="operations"
                label="Operation outcomes in the latest 20 displayed runs"
                values={[
                  {
                    label: "Applied",
                    value: selectedHistory
                      .slice(0, 20)
                      .reduce((sum, run) => sum + run.applied, 0),
                    tone: "teal",
                  },
                  {
                    label: "Skipped",
                    value: selectedHistory
                      .slice(0, 20)
                      .reduce((sum, run) => sum + run.skipped, 0),
                    tone: "muted",
                  },
                  {
                    label: "Failed",
                    value: selectedHistory
                      .slice(0, 20)
                      .reduce((sum, run) => sum + run.failed, 0),
                    tone: "danger",
                  },
                ]}
              />
            )}
            {!selectedHistory.length ? (
              <EmptyState title="No runs yet." />
            ) : (
              <div className="history-table-wrap">
                <table className="history-table maintenance-runs-table">
                  <colgroup>
                    <col style={{ width: "16%" }} />
                    <col style={{ width: "10%" }} />
                    <col style={{ width: "12%" }} />
                    <col style={{ width: "12%" }} />
                    <col />
                    <col className="maintenance-runs-controls" />
                  </colgroup>
                  <thead>
                    <tr>
                      <th>Started</th>
                      <th>Result</th>
                      <th>Recycled</th>
                      <th>Reclaimed</th>
                      <th>Details</th>
                      <th className="history-row-actions" scope="col">
                        Actions
                      </th>
                    </tr>
                  </thead>
                  <tbody>
                    {selectedHistory.slice(0, 20).map((run) => (
                      <tr key={run.runId}>
                        <td style={{ overflowWrap: "anywhere" }}>
                          {time(run.startedAt)}
                        </td>
                        <td style={{ overflowWrap: "anywhere" }}>
                          <span
                            className={`history-outcome history-outcome--${runOutcomeTone[run.result] ?? "unknown"}`}
                          >
                            {run.result}
                          </span>
                        </td>
                        <td>{bytes(run.bytesMoved)}</td>
                        <td>{bytes(run.bytesReclaimed ?? 0)}</td>
                        <td>
                          {run.errors.length ? (
                            <div>
                              <p>
                                {run.failed} failed · {run.errors.length}{" "}
                                error(s)
                              </p>
                              <ul
                                style={{
                                  margin: "0.5rem 0",
                                  paddingLeft: "1.25rem",
                                }}
                              >
                                {run.errors.map((error, index) => (
                                  <li
                                    key={index}
                                    style={{
                                      overflowWrap: "anywhere",
                                      whiteSpace: "pre-wrap",
                                    }}
                                  >
                                    {error}
                                  </li>
                                ))}
                              </ul>
                            </div>
                          ) : (
                            `${run.applied} applied, ${run.skipped} skipped, ${run.failed} failed`
                          )}
                        </td>
                        <td className="history-row-actions">
                          <div className="maintenance-run-actions">
                            {/^[0-9a-f]{32}$/.test(run.runId) && (
                              <button
                                type="button"
                                className="btn ghost small"
                                onClick={() =>
                                  requestNavigateTab({
                                    tab: "logs",
                                    relatedLogs: {
                                      stream: "all",
                                      runId: run.runId,
                                      startedAt: run.startedAt,
                                    },
                                  })
                                }
                              >
                                View related logs
                              </button>
                            )}
                            <CopyButton
                              label="Copy details"
                              text={`Maintenance run ${run.runId}\n${run.startedAt}\n${run.result}: ${run.applied} applied, ${run.skipped} skipped, ${run.failed} failed`}
                            />
                          </div>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </div>
        )}
      </div>
    </section>
  );
}

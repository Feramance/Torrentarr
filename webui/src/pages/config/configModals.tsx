import { AuthFormError } from "../../components/AuthCard";
import { LiveSwitch } from "../../components/LiveSwitch";
import { arrTypeFromSectionName } from "../../config/arrSections";
import type { SimpleConfigSection } from "../../config/settingsSections";
import { requestNavigateTab } from "../../utils/navigateTab";
import {
  clientGroups,
  arrGeneralGroups,
  arrSearchGroups,
  arrTorrentGroups,
  simpleGroups,
} from "./configGroups";
import React, {
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type JSX,
} from "react";
import { createPortal } from "react-dom";
import ReactMarkdown from "react-markdown";
import { get } from "lodash-es";
import {
  testArrConnection,
  getArrRejectionRules,
  type ArrRejectionRulesResponse,
  sendIssueAlertTest,
  setPassword as apiSetPassword,
  type TestConnectionResponse,
} from "../../api/client";
import type { ConfigDocument } from "../../api/types";
import { useToast } from "../../context/ToastContext";
import { useWebUI } from "../../context/WebUIContext";
import { THEME_OPTIONS, themeFromValue } from "../../utils/theme";
import { getQbitTorrentHandlingSummary } from "../../config/torrentHandlingSummary";
import { IconImage } from "../../components/IconImage";
import CloseIcon from "../../icons/close.svg";
import DeleteIcon from "../../icons/trash.svg";
import SaveIcon from "../../icons/check-mark.svg";
import RefreshIcon from "../../icons/refresh-arrow.svg";
import { safeClick } from "../../utils/safeClick";
import { getArrFieldSets, getClientFields } from "./configFields";
import {
  ArrTorrentSummary,
  CategoryOverlapAlert,
  ConfigFieldsLock,
  FieldGroup,
} from "./configFieldComponents";
import {
  focusFirstValidationError,
  formatValidationErrors,
} from "./configDocumentUtils";
import { REDACTED_PLACEHOLDER, SERVARR_SECTION_REGEX } from "./configTypes";
import type { FieldDefinition, ValidationError } from "./configTypes";

export function ConfigModalPortal({
  children,
  inline = false,
  onDismiss,
  returnFocus,
}: {
  children: React.ReactNode;
  inline?: boolean;
  onDismiss?: () => void;
  returnFocus?: HTMLElement | null;
}): JSX.Element {
  const root = useRef<HTMLDivElement>(null);
  const instanceModal = Boolean(onDismiss);
  useLayoutEffect(() => {
    if (inline) return;
    const previous =
      returnFocus ?? (document.activeElement as HTMLElement | null);
    const overflow = document.body.style.overflow;
    const app = instanceModal
      ? document.querySelector<HTMLElement>("#root > .console-shell")
      : null;
    const wasInert = app?.inert ?? false;
    document.body.style.overflow = "hidden";
    if (app) app.inert = true;
    const focusable = () =>
      Array.from(
        root.current?.querySelectorAll<HTMLElement>(
          ':is(button:not(:disabled), input:not(:disabled):not([type=hidden]), select:not(:disabled), textarea:not(:disabled), a[href], summary, [tabindex="0"]):not([tabindex="-1"])',
        ) ?? [],
      ).filter(
        (el) =>
          !el.closest("[hidden], [inert]") &&
          !el.closest("details:not([open]) > :not(summary)"),
      );
    focusable()[0]?.focus({ preventScroll: true });
    const trap = (event: KeyboardEvent) => {
      if (event.key !== "Tab") return;
      const items = focusable();
      const first = items[0],
        last = items.at(-1);
      if (event.shiftKey && document.activeElement === first) {
        event.preventDefault();
        last?.focus();
      } else if (!event.shiftKey && document.activeElement === last) {
        event.preventDefault();
        first?.focus();
      }
    };
    document.addEventListener("keydown", trap);
    return () => {
      document.removeEventListener("keydown", trap);
      document.body.style.overflow = overflow;
      if (app) app.inert = wasInert;
      previous?.focus({ preventScroll: true });
    };
  }, [inline, instanceModal, returnFocus]);
  if (inline) return <div className="config-inline-editor">{children}</div>;
  return createPortal(
    <div
      ref={root}
      onKeyDown={(event) => {
        if (event.key === "Escape" && onDismiss && !event.defaultPrevented) {
          event.preventDefault();
          event.stopPropagation();
          onDismiss();
        }
      }}
    >
      {children}
    </div>,
    document.body,
  );
}

function ConfigModalActions({
  inline,
  children,
}: {
  inline: boolean;
  children: React.ReactNode;
}): JSX.Element {
  return inline ? (
    <div className="config-inline-actions">{children}</div>
  ) : (
    <>{children}</>
  );
}

interface InstanceModalOptions {
  saving?: boolean;
  editorRef?: React.Ref<HTMLDivElement>;
  fieldSearch?: React.ReactNode;
  onCancel?: () => void;
  saveError?: string;
  returnFocus?: HTMLElement | null;
}

export interface ArrInstanceModalProps extends InstanceModalOptions {
  keyName: string;
  diskKey?: string;
  state: ConfigDocument | ConfigDocument[keyof ConfigDocument] | null;
  onChange: (path: string[], def: FieldDefinition, value: unknown) => void;
  onRename: (oldName: string, newName: string) => string | void;
  onClose: () => void;
  onSave: () => Promise<boolean>;
  onDelete?: () => void;
  overlapWarnings: string[];
  saveDisabled?: boolean;
  saveBlockedReason?: string;
  validationErrors?: ValidationError[];
}

export function ArrInstanceModal({
  keyName,
  diskKey = keyName,
  state,
  onChange,
  onRename,
  onClose,
  onCancel = onClose,
  saveError,
  onSave,
  onDelete,
  overlapWarnings,
  saving = false,
  saveDisabled = false,
  saveBlockedReason,
  editorRef,
  fieldSearch,
  returnFocus,
  validationErrors = [],
}: ArrInstanceModalProps): JSX.Element {
  const {
    generalFields,
    entryFields,
    qualityFields,
    entryOmbiFields,
    entryOverseerrFields,
    torrentFields,
    seedingFields,
  } = getArrFieldSets(keyName);
  const [nameError, setNameError] = useState("");
  const [savingModal, setSavingModal] = useState(false);
  const editorLocked = savingModal || saving;
  const uri = get(state, ["URI"]) as string | undefined;
  const apiKey = get(state, ["APIKey"]) as string | undefined;
  const skipTlsVerify = get(state, ["SkipTLSVerify"]) === true;
  const arrType = arrTypeFromSectionName(
    SERVARR_SECTION_REGEX.exec(keyName)?.[1],
  );
  const connection = useMemo(
    () => ({ uri, apiKey, skipTlsVerify, arrType, diskKey }),
    [uri, apiKey, skipTlsVerify, arrType, diskKey],
  );
  const currentConnection = useRef<typeof connection | null>(null);
  useLayoutEffect(() => {
    currentConnection.current = connection;
    return () => {
      currentConnection.current = null;
    };
  }, [connection]);
  const [test, setTest] = useState<{
    connection: typeof connection;
    result: TestConnectionResponse | null;
  }>();
  const result = test?.connection === connection ? test.result : undefined;
  const testing = result === null;
  const [rejectionRules, setRejectionRules] = useState<{
    connection: typeof connection;
    result: ArrRejectionRulesResponse | null;
  }>();
  const currentRules =
    rejectionRules?.connection === connection
      ? rejectionRules.result
      : undefined;
  // Separate from the normal connection test/save gate. Unknown versions never display a guessed catalogue.
  useEffect(() => {
    if (!uri?.trim() || !apiKey?.trim() || !arrType) return;
    const controller = new AbortController();
    const request = {
      arrType,
      uri,
      skipTlsVerify,
      ...(apiKey.trim() === REDACTED_PLACEHOLDER
        ? { instanceKey: diskKey }
        : { apiKey }),
    };
    let next: ReturnType<typeof setTimeout>;
    async function refresh() {
      setRejectionRules({ connection, result: null });
      try {
        const response = await getArrRejectionRules(request, controller.signal);
        if (!controller.signal.aborted)
          setRejectionRules({ connection, result: response });
      } catch {
        if (!controller.signal.aborted)
          setRejectionRules({
            connection,
            result: { version: null, options: [] },
          });
      } finally {
        if (!controller.signal.aborted) next = setTimeout(refresh, 30000);
      }
    }
    next = setTimeout(refresh, 300);
    return () => {
      controller.abort();
      clearTimeout(next);
    };
  }, [connection, uri, apiKey, arrType, skipTlsVerify, diskKey]);
  const versionedGeneralFields = generalFields.map((field) =>
    field.ruleOptions === undefined
      ? field
      : {
          ...field,
          ruleOptions: currentRules?.options ?? [],
          ruleVersion: uri && apiKey ? currentRules?.version : null,
          ruleStatus: currentRules?.message,
        },
  );
  const tempProfilesEnabled =
    get(state, ["EntrySearch", "UseTempForMissing"]) === true;

  // Fetch quality profiles on open when connection details are available.
  useEffect(() => {
    if (uri && apiKey) void handleTestConnection(true);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  async function handleTestConnection(silent = false): Promise<boolean> {
    if (!uri?.trim() || !apiKey?.trim() || !arrType) {
      if (!silent) {
        setTest({
          connection,
          result: {
            success: false,
            message: "Enter the URI and API key first.",
          },
        });
      }
      return false;
    }

    setTest({ connection, result: null });
    let outcome: TestConnectionResponse;
    try {
      outcome = await testArrConnection({
        arrType,
        uri,
        skipTlsVerify,
        ...(apiKey.trim() === REDACTED_PLACEHOLDER
          ? { instanceKey: diskKey }
          : { apiKey }),
      });
    } catch {
      outcome = { success: false, message: "Connection test failed." };
    }
    if (currentConnection.current !== connection) return false;
    setTest({ connection, result: outcome });
    return outcome.success;
  }

  const blockedReason =
    nameError ||
    (validationErrors.length || saveDisabled
      ? saveBlockedReason ||
        formatValidationErrors(validationErrors) ||
        "Fix validation errors to save."
      : "");
  const handleSave = async () => {
    if (editorLocked || testing) return;
    if (blockedReason) {
      focusFirstValidationError(validationErrors);
      return;
    }
    setSavingModal(true);
    try {
      const managed = Boolean(get(state, ["Managed"]));

      if (managed && uri && apiKey) {
        const success = await handleTestConnection(false);
        if (!success) {
          return;
        }
      }

      const saved = await onSave();
      if (saved) onClose();
    } finally {
      setSavingModal(false);
    }
  };

  return (
    <ConfigModalPortal
      onDismiss={() => {
        if (!editorLocked) onCancel();
      }}
      returnFocus={returnFocus}
    >
      <div className="modal-backdrop" role="presentation">
        <div
          className="modal config-modal"
          ref={editorRef}
          tabIndex={-1}
          role="dialog"
          aria-modal="true"
          aria-labelledby="arr-instance-modal-title"
          onClick={(e) => e.stopPropagation()}
        >
          <div className="modal-header">
            <h2 id="arr-instance-modal-title">
              Configure <code>{keyName}</code>
            </h2>
            <button
              className="btn ghost"
              type="button"
              onClick={safeClick(onCancel)}
              disabled={editorLocked}
              aria-label="Close"
            >
              Close
            </button>
          </div>
          <div className="modal-body">
            <ConfigFieldsLock disabled={editorLocked}>
              {fieldSearch}
              <ArrTorrentSummary state={state} />
              <CategoryOverlapAlert messages={overlapWarnings} />
              {arrGeneralGroups(versionedGeneralFields).map((group) => (
                <FieldGroup
                  key={group.title}
                  title={group.title}
                  fields={group.fields}
                  state={state}
                  basePath={[]}
                  onChange={(path, def, value) =>
                    onChange([keyName, ...path], def, value)
                  }
                  onRenameSection={onRename}
                  onNameError={setNameError}
                  sectionKey={keyName}
                  validationErrors={validationErrors}
                />
              ))}
              {arrSearchGroups(entryFields).map((group) => (
                <FieldGroup
                  key={group.title}
                  title={group.title}
                  fields={group.fields}
                  state={state}
                  basePath={[]}
                  onChange={(path, def, value) =>
                    onChange([keyName, ...path], def, value)
                  }
                  sectionKey={keyName}
                  validationErrors={validationErrors}
                />
              ))}
              <FieldGroup
                title="Quality profiles"
                fields={qualityFields}
                state={state}
                basePath={[]}
                onChange={(path, def, value) =>
                  onChange([keyName, ...path], def, value)
                }
                sectionKey={keyName}
                validationErrors={validationErrors}
              />
              {tempProfilesEnabled && (
                <FieldGroup
                  title="Quality Profile Mappings"
                  fields={[]}
                  state={state}
                  basePath={[]}
                  onChange={(path, def, value) =>
                    onChange([keyName, ...path], def, value)
                  }
                  sectionKey={keyName}
                  qualityProfiles={
                    result?.success ? result.qualityProfiles : undefined
                  }
                  validationErrors={validationErrors}
                />
              )}
              {entryOmbiFields.length > 0 && (
                <FieldGroup
                  title="Ombi Integration"
                  fields={entryOmbiFields}
                  state={state}
                  basePath={[]}
                  onChange={(path, def, value) =>
                    onChange([keyName, ...path], def, value)
                  }
                  sectionKey={keyName}
                  validationErrors={validationErrors}
                />
              )}
              {entryOverseerrFields.length > 0 && (
                <FieldGroup
                  title="Seerr Integration"
                  description="Supports the legacy Overseerr API and existing Overseerr configuration."
                  fields={entryOverseerrFields}
                  state={state}
                  basePath={[]}
                  onChange={(path, def, value) =>
                    onChange([keyName, ...path], def, value)
                  }
                  sectionKey={keyName}
                  validationErrors={validationErrors}
                />
              )}
              {arrTorrentGroups(torrentFields).map((group) => (
                <FieldGroup
                  key={group.title}
                  title={group.title}
                  fields={group.fields}
                  state={state}
                  basePath={[]}
                  onChange={(path, def, value) =>
                    onChange([keyName, ...path], def, value)
                  }
                  sectionKey={keyName}
                  validationErrors={validationErrors}
                />
              ))}
              <FieldGroup
                title="Seeding"
                fields={seedingFields}
                state={state}
                basePath={[]}
                onChange={(path, def, value) =>
                  onChange([keyName, ...path], def, value)
                }
                sectionKey={keyName}
                validationErrors={validationErrors}
              />
            </ConfigFieldsLock>
          </div>
          {blockedReason ? (
            <div className="modal-footer-note" role="status">
              {blockedReason}
            </div>
          ) : null}
          {result && (
            <div
              className={`config-connection-result alert ${result.success ? "success" : "error"}`}
              role="status"
            >
              <strong>{result.message}</strong>
              {result.success && result.qualityProfiles && (
                <span> · {result.qualityProfiles.length} quality profiles</span>
              )}
            </div>
          )}
          {saveError && (
            <p className="settings-notice settings-notice--error" role="alert">
              {saveError}
            </p>
          )}
          <div className="modal-footer">
            {onDelete && (
              <button
                className="btn danger"
                type="button"
                onClick={safeClick(onDelete)}
                disabled={editorLocked}
              >
                <IconImage src={DeleteIcon} />
                Delete
              </button>
            )}
            <div className="config-modal__footer-actions">
              <button
                className="btn secondary"
                type="button"
                onClick={() => void handleTestConnection()}
                disabled={testing || editorLocked}
              >
                {testing ? (
                  <>
                    <IconImage src={RefreshIcon} />
                    Testing…
                  </>
                ) : (
                  "Test Connection"
                )}
              </button>
              <button
                className="btn ghost"
                type="button"
                onClick={safeClick(onCancel)}
                disabled={editorLocked}
              >
                Cancel
              </button>
              <button
                className="btn primary"
                type="button"
                onClick={() => void handleSave()}
                disabled={editorLocked || testing}
                title={blockedReason || undefined}
              >
                <IconImage src={SaveIcon} />
                {editorLocked ? "Saving..." : "Save"}
              </button>
            </div>
          </div>
        </div>
      </div>
    </ConfigModalPortal>
  );
}

export function QbitTorrentSummary({
  state,
}: {
  state: ConfigDocument | ConfigDocument[keyof ConfigDocument] | null;
}): JSX.Element {
  const summary = useMemo(
    () => getQbitTorrentHandlingSummary(state as ConfigDocument | null),
    [state],
  );
  return (
    <div className="torrent-handling-summary" aria-live="polite">
      <h3>How torrents are handled</h3>
      <div className="torrent-handling-summary-body markdown-content">
        <ReactMarkdown>{summary}</ReactMarkdown>
      </div>
    </div>
  );
}

export interface QbitInstanceModalProps extends InstanceModalOptions {
  manageClientId?: string;
  fieldPathPrefix?: string;
  keyName: string;
  fields?: FieldDefinition[];
  state: ConfigDocument | ConfigDocument[keyof ConfigDocument] | null;
  onChange: (path: string[], def: FieldDefinition, value: unknown) => void;
  onRename: (oldName: string, newName: string) => string | void;
  onClose: () => void;
  onSave: (keepProtectionOff?: boolean) => Promise<boolean>;
  onDelete?: () => void;
  overlapWarnings: string[];
  saveDisabled?: boolean;
  saveBlockedReason?: string;
  validationErrors?: ValidationError[];
}

export function QbitInstanceModal({
  manageClientId,
  fieldPathPrefix,
  keyName,
  fields = getClientFields(),
  state,
  onChange,
  onRename,
  onClose,
  onCancel = onClose,
  saveError,
  onSave,
  onDelete,
  overlapWarnings,
  saving = false,
  saveDisabled = false,
  saveBlockedReason,
  editorRef,
  fieldSearch,
  returnFocus,
  validationErrors = [],
}: QbitInstanceModalProps): JSX.Element {
  const [nameError, setNameError] = useState("");
  const [savingModal, setSavingModal] = useState(false);
  const editorLocked = savingModal || saving;
  const monitors: unknown = get(state, "FreeSpace");
  const migrationNotices: unknown = get(state, "Migration.Notices");
  const canKeepProtectionOff =
    Array.isArray(migrationNotices) &&
    migrationNotices.some(
      (notice) =>
        notice ===
          "legacy monitor ownership is ambiguous; the inherited path is disabled for review" ||
        notice ===
          "no unambiguous local monitor path; free-space protection remains disabled until configured",
    ) &&
    !(Array.isArray(monitors) && monitors.some((monitor) => monitor?.Enabled));

  const blockedReason =
    nameError ||
    (validationErrors.length || saveDisabled
      ? saveBlockedReason ||
        formatValidationErrors(validationErrors) ||
        "Fix validation errors to save."
      : "");
  const handleDone = async (keepProtectionOff = false) => {
    if (editorLocked) return;
    if (blockedReason) {
      focusFirstValidationError(validationErrors);
      return;
    }
    setSavingModal(true);
    try {
      const saved = await onSave(keepProtectionOff);
      if (saved) onClose();
    } finally {
      setSavingModal(false);
    }
  };

  return (
    <ConfigModalPortal
      onDismiss={() => {
        if (!editorLocked) onCancel();
      }}
      returnFocus={returnFocus}
    >
      <div className="modal-backdrop" role="presentation">
        <div
          className="modal config-modal config-modal--torrent-client"
          ref={editorRef}
          tabIndex={-1}
          role="dialog"
          aria-modal="true"
          aria-labelledby="qbit-instance-modal-title"
          onClick={(e) => e.stopPropagation()}
        >
          <div className="modal-header">
            <h2 id="qbit-instance-modal-title">
              Configure <code>{keyName}</code>
            </h2>
            <button
              className="btn ghost"
              type="button"
              onClick={safeClick(onCancel)}
              disabled={editorLocked}
              aria-label="Close"
            >
              Close
            </button>
          </div>
          <div className="modal-body config-modal__client-layout">
            <ConfigFieldsLock disabled={editorLocked}>
              <aside
                className="config-modal__summary"
                aria-label="How torrents are handled"
                tabIndex={0}
              >
                <QbitTorrentSummary state={state} />
              </aside>
              <div className="config-modal__fields">
                {fieldSearch}
                <CategoryOverlapAlert messages={overlapWarnings} />
                {clientGroups(fields)
                  .filter(
                    (group) =>
                      !["Manage", "Storage", "Torrent automation"].includes(
                        group.title,
                      ),
                  )
                  .map((group) => (
                    <React.Fragment key={group.title}>
                      <FieldGroup
                        title={
                          group.fields.length === 1 &&
                          group.fields[0]?.type === "collection"
                            ? null
                            : group.title
                        }
                        fields={group.fields}
                        state={state}
                        basePath={[]}
                        onChange={(path, def, value) =>
                          onChange([keyName, ...path], def, value)
                        }
                        onRenameSection={onRename}
                        onNameError={setNameError}
                        sectionKey={
                          fieldPathPrefix ?? `TorrentClient.${keyName}`
                        }
                        validationErrors={validationErrors}
                      />
                      {group.fields[0]?.path?.at(-1) === "FreeSpace" &&
                        canKeepProtectionOff && (
                          <button
                            type="button"
                            className="btn"
                            disabled={
                              editorLocked ||
                              saveDisabled ||
                              validationErrors.length > 0
                            }
                            onClick={() => void handleDone(true)}
                          >
                            Keep free-space protection off
                          </button>
                        )}
                    </React.Fragment>
                  ))}
                <div className="config-section">
                  <h3>Maintenance</h3>
                  <p>
                    Configure recovery, organization, and storage tools under
                    Settings.
                  </p>
                  <p>
                    {(state as ConfigDocument)?.Maintenance &&
                    ((state as ConfigDocument).Maintenance as ConfigDocument)
                      .Enabled
                      ? "Maintenance enabled"
                      : "Maintenance disabled"}
                  </p>
                  <button
                    type="button"
                    className="btn"
                    disabled={!manageClientId}
                    onClick={() => {
                      onClose();
                      requestNavigateTab({
                        tab: "maintenance",
                        manageClientId,
                        preserveConfigDraft: true,
                      });
                    }}
                  >
                    Open Shared Settings
                  </button>
                  {!manageClientId && (
                    <p>
                      Save this client and its name before opening Shared
                      Settings.
                    </p>
                  )}
                </div>
              </div>
            </ConfigFieldsLock>
          </div>
          {blockedReason ? (
            <div className="modal-footer-note" role="status">
              {blockedReason}
            </div>
          ) : null}
          {saveError && (
            <p className="settings-notice settings-notice--error" role="alert">
              {saveError}
            </p>
          )}
          <div className="modal-footer">
            {onDelete && (
              <button
                className="btn danger"
                type="button"
                onClick={safeClick(onDelete)}
                disabled={editorLocked}
              >
                <IconImage src={DeleteIcon} />
                Delete
              </button>
            )}
            <button
              className="btn ghost"
              type="button"
              onClick={safeClick(onCancel)}
              disabled={editorLocked}
            >
              Cancel
            </button>
            <button
              className="btn primary"
              type="button"
              onClick={() => void handleDone()}
              disabled={editorLocked}
              title={blockedReason || undefined}
            >
              <IconImage src={SaveIcon} />
              {editorLocked ? "Saving..." : "Save"}
            </button>
          </div>
        </div>
      </div>
    </ConfigModalPortal>
  );
}

export interface SimpleConfigModalProps {
  saving?: boolean;
  inline?: boolean;
  title: string;
  section: SimpleConfigSection;
  fields: FieldDefinition[];
  state: ConfigDocument | null;
  basePath: string[];
  onChange: (path: string[], def: FieldDefinition, value: unknown) => void;
  onClose?: () => void;
  onSave?: () => Promise<boolean>;
  showLiveSettings?: boolean;
  onSetPassword?: () => void;
  saveDisabled?: boolean;
  saveBlockedReason?: string;
  validationErrors?: ValidationError[];
}

export function SimpleConfigModal({
  title,
  section,
  fields,
  state,
  basePath,
  onChange,
  onClose,
  onSave,
  showLiveSettings = false,
  onSetPassword,
  saving = false,
  saveDisabled = false,
  saveBlockedReason,
  inline = false,
  validationErrors = [],
}: SimpleConfigModalProps): JSX.Element | null {
  const webUI = useWebUI();
  const { push } = useToast();
  const [savingModal, setSavingModal] = useState(false);
  const editorLocked = savingModal || saving;
  const [testingAlerts, setTestingAlerts] = useState(false);

  async function testAlerts() {
    setTestingAlerts(true);
    try {
      await sendIssueAlertTest();
      push("Issue alert test delivered.", "success");
    } catch (error) {
      push(
        error instanceof Error ? error.message : "Issue alert test failed.",
        "error",
      );
    } finally {
      setTestingAlerts(false);
    }
  }

  const blockedReason =
    validationErrors.length || saveDisabled
      ? saveBlockedReason ||
        formatValidationErrors(validationErrors) ||
        "Fix validation errors to save."
      : "";
  const handleSave = async () => {
    if (!onSave || editorLocked) return;
    if (blockedReason) {
      focusFirstValidationError(validationErrors);
      return;
    }
    setSavingModal(true);
    try {
      const saved = await onSave();
      if (saved) {
        if (!inline) onClose?.();
      }
    } finally {
      setSavingModal(false);
    }
  };

  if (!state) return null;
  return (
    <ConfigModalPortal inline={inline}>
      <div
        className={inline ? "config-inline-backdrop" : "modal-backdrop"}
        role="presentation"
      >
        <div
          className={`modal config-modal${inline ? " section-stack" : ""}`}
          role={inline ? "region" : "dialog"}
          aria-modal={inline ? undefined : true}
          aria-label={title}
          onClick={(event) => event.stopPropagation()}
        >
          {onClose && (
            <div className="modal-header">
              <h2 id={`${title.replace(/\s+/g, "-")}-modal-title`}>{title}</h2>
              <button
                type="button"
                className="btn ghost"
                disabled={editorLocked}
                onClick={onClose}
              >
                <IconImage src={CloseIcon} />
                Close
              </button>
            </div>
          )}
          <div className={`modal-body${inline ? " section-stack" : ""}`}>
            <ConfigFieldsLock disabled={editorLocked}>
              {simpleGroups(section, fields).map((group) => (
                <FieldGroup
                  key={group.title}
                  title={group.title}
                  fields={
                    showLiveSettings
                      ? group.fields.filter(
                          (field) =>
                            !["WebUI.Theme", "WebUI.LiveArr"].includes(
                              field.path?.join(".") ?? "",
                            ),
                        )
                      : group.fields
                  }
                  state={state}
                  basePath={basePath}
                  onChange={onChange}
                  validationErrors={validationErrors}
                >
                  {group.title === "Issue alerts" && (
                    <div className="field--full-width">
                      <button
                        className="btn ghost small"
                        type="button"
                        disabled={testingAlerts}
                        onClick={() => void testAlerts()}
                      >
                        {testingAlerts ? "Sending test…" : "Send test"}
                      </button>
                      <p className="hint">
                        Uses the saved webhook destination.
                      </p>
                    </div>
                  )}
                  {group.title === "Appearance and live display" && (
                    <div className="field--full-width">
                      {showLiveSettings && webUI && (
                        <div className="field-group">
                          <h3 className="field-group-title">Live Settings</h3>
                          <div className="field-group-content">
                            <div className="field">
                              <LiveSwitch
                                label="Live Arr queries"
                                checked={webUI.liveArr}
                                onChange={webUI.setLiveArr}
                              />
                              <p className="field-description">
                                Query Arr services directly. Local statistics
                                refresh independently.
                              </p>
                            </div>
                            <div className="field">
                              <label>Theme</label>
                              <select
                                value={webUI.theme}
                                onChange={(e) =>
                                  webUI.setTheme(themeFromValue(e.target.value))
                                }
                              >
                                {THEME_OPTIONS.map((option) => (
                                  <option
                                    key={option.value}
                                    value={option.value}
                                  >
                                    {option.label}
                                  </option>
                                ))}
                              </select>
                              <p className="field-description">
                                WebUI theme (System, Light, Dark, or Midnight)
                              </p>
                            </div>
                          </div>
                        </div>
                      )}
                    </div>
                  )}
                  {group.title === "Local login" && (
                    <div className="field--full-width">
                      {onSetPassword && (
                        <div className="field-group">
                          <h3 className="field-group-title">
                            Password Management
                          </h3>
                          <div className="field-group-content">
                            <div className="field">
                              <p className="field-description">
                                Set or change the login password for local auth.
                                The password hash is stored securely in config
                                and never exposed via the API.
                              </p>
                              <button
                                className="btn primary"
                                type="button"
                                onClick={onSetPassword}
                              >
                                Set Password
                              </button>
                            </div>
                          </div>
                        </div>
                      )}{" "}
                    </div>
                  )}
                </FieldGroup>
              ))}
            </ConfigFieldsLock>
          </div>
          <ConfigModalActions inline={inline}>
            {blockedReason ? (
              <div className="modal-footer-note" role="status">
                {blockedReason}
              </div>
            ) : null}
            <div className="modal-footer">
              {onSave ? (
                <button
                  className="btn primary"
                  type="button"
                  onClick={() => void handleSave()}
                  disabled={editorLocked}
                  title={blockedReason || undefined}
                >
                  <IconImage src={SaveIcon} />
                  {editorLocked ? "Saving..." : "Save"}
                </button>
              ) : onClose ? (
                <button
                  className="btn primary"
                  type="button"
                  onClick={safeClick(onClose)}
                >
                  <IconImage src={SaveIcon} />
                  Done
                </button>
              ) : null}
            </div>
          </ConfigModalActions>
        </div>
      </div>
    </ConfigModalPortal>
  );
}

export interface SetPasswordModalProps {
  onClose: () => void;
}

export function SetPasswordModal({
  onClose,
}: SetPasswordModalProps): JSX.Element {
  const [username, setUsername] = useState("");
  const [newPassword, setNewPassword] = useState("");
  const [confirm, setConfirm] = useState("");
  const [setupToken, setSetupToken] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);
  const [success, setSuccess] = useState(false);
  const { push } = useToast();

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setError(null);
    if (!username.trim()) {
      setError("Username is required.");
      return;
    }
    if (newPassword.length < 8) {
      setError("Password must be at least 8 characters.");
      return;
    }
    if (newPassword !== confirm) {
      setError("Passwords do not match.");
      return;
    }
    setSubmitting(true);
    try {
      await apiSetPassword({
        username: username.trim(),
        password: newPassword,
        setupToken: setupToken || undefined,
      });
      setSuccess(true);
      push("Password set successfully.", "success");
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to set password.");
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <ConfigModalPortal
      onDismiss={() => {
        if (!submitting) onClose();
      }}
    >
      <div className="modal-backdrop" role="presentation">
        <div
          className="modal"
          role="dialog"
          aria-modal="true"
          aria-labelledby="set-password-modal-title"
          onClick={(e) => e.stopPropagation()}
          style={{ maxWidth: 480 }}
        >
          <div className="modal-header">
            <h2 id="set-password-modal-title">Set Password</h2>
            <button
              className="btn ghost"
              type="button"
              onClick={safeClick(onClose)}
              disabled={submitting}
            >
              <IconImage src={CloseIcon} />
              Close
            </button>
          </div>
          <div className="modal-body">
            {success ? (
              <div style={{ padding: "1rem 0", color: "var(--success)" }}>
                Password set successfully. Auth is now enabled with local login.
              </div>
            ) : (
              <form
                onSubmit={handleSubmit}
                style={{
                  display: "flex",
                  flexDirection: "column",
                  gap: "0.75rem",
                }}
              >
                <div className="field">
                  <label htmlFor="sp-username">Username</label>
                  <input
                    id="sp-username"
                    type="text"
                    autoComplete="username"
                    value={username}
                    onChange={(e) => setUsername(e.target.value)}
                    required
                  />
                </div>
                <div className="field">
                  <label htmlFor="sp-password">New Password</label>
                  <input
                    id="sp-password"
                    type="password"
                    autoComplete="new-password"
                    value={newPassword}
                    onChange={(e) => setNewPassword(e.target.value)}
                    minLength={8}
                    required
                  />
                  <p className="field-description">Minimum 8 characters.</p>
                </div>
                <div className="field">
                  <label htmlFor="sp-confirm">Confirm Password</label>
                  <input
                    id="sp-confirm"
                    type="password"
                    autoComplete="new-password"
                    value={confirm}
                    onChange={(e) => setConfirm(e.target.value)}
                    required
                  />
                </div>
                <div className="field">
                  <label htmlFor="sp-setup-token">
                    Setup Token (optional for signed-in users)
                  </label>
                  <input
                    id="sp-setup-token"
                    type="password"
                    autoComplete="off"
                    value={setupToken}
                    onChange={(e) => setSetupToken(e.target.value)}
                    placeholder="TORRENTARR_SETUP_TOKEN"
                  />
                  <p className="field-description">
                    Signed-in users can change the password without a token.
                    When a setup token is needed, use{" "}
                    <code>TORRENTARR_SETUP_TOKEN</code>. The{" "}
                    <code>WebUI.Token</code> value can be used during first-run
                    setup.
                  </p>
                </div>
                {error && <AuthFormError>{error}</AuthFormError>}
                <div
                  style={{
                    display: "flex",
                    gap: "0.5rem",
                    justifyContent: "flex-end",
                  }}
                >
                  <button
                    className="btn ghost"
                    type="button"
                    onClick={safeClick(onClose)}
                    disabled={submitting}
                  >
                    Cancel
                  </button>
                  <button
                    className="btn primary"
                    type="submit"
                    disabled={submitting}
                  >
                    {submitting ? "Setting…" : "Set Password"}
                  </button>
                </div>
              </form>
            )}
          </div>
          {success && (
            <div className="modal-footer">
              <button
                className="btn primary"
                type="button"
                onClick={safeClick(onClose)}
              >
                Close
              </button>
            </div>
          )}
        </div>
      </div>
    </ConfigModalPortal>
  );
}

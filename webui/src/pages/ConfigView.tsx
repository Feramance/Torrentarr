import {
  findConfigIdentity,
  sameConfigIdentity,
} from "../config/configIdentity";
import { configSections, type ConfigSection } from "../config/settingsSections";
import type { ConfigDestination } from "../utils/navigateTab";
import { TrackerSettings } from "./config/TrackerSettings";
import { trackerRuleFields, trackerScope } from "./config/trackerRuleFields";
import {
  ConfigOverviewCard,
  SettingsCardStatus,
} from "./config/ConfigOverviewCard";
import {
  clientOverviewAddress,
  configOverviewUrl,
} from "./config/configOverviewAddress";
import { ConfigFieldSearch } from "./config/ConfigFieldSearch";
import React, {
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type JSX,
} from "react";
import { produce } from "immer";
import equal from "fast-deep-equal";
import { get, set, unset } from "lodash-es";
import {
  ConfigApiError,
  getConfig,
  getConfigSchema,
  getProcesses,
  refreshUrlBaseFromMeta,
  updateConfig,
  restartProcess,
} from "../api/client";
import type {
  ConfigDocument,
  ConfigRestartRequirement,
  ProcessInfo,
  StatusResponse,
} from "../api/types";
import { useToast } from "../context/ToastContext";
import { getCategoryOverlapWarnings } from "../config/categoryConfigValidation";
import { arrTypeLabel, isArrSection } from "../config/arrSections";
import { ConfirmDialog } from "../components/ConfirmDialog";
import { IconImage } from "../components/IconImage";
import { ShellDialog } from "../components/ShellDialog";
import { EmptyState } from "../components/EmptyState";
import { LoadingState, ViewError } from "../components/ViewFeedback";
import AddIcon from "../icons/plus.svg";
import RadarrIcon from "../icons/radarr.svg";
import SonarrIcon from "../icons/sonarr.svg";
import LidarrIcon from "../icons/lidarr.svg";
import ReadarrIcon from "../icons/readarr.svg";
import {
  configureConfigFields,
  getSchemaDefaults,
  AUTH_SETTINGS_FIELDS,
  SETTINGS_FIELDS,
  WEB_SETTINGS_FIELDS,
} from "./config/configFields";
import {
  buildSectionChanges,
  buildSectionDeleteChanges,
  configSectionPath,
  ensureArrDefaults,
  editableClientId,
  flatten,
  focusFirstValidationError,
  revealConfigTarget,
  formatValidationErrors,
  getValue,
  parseFieldValue,
  prunePendingRenames,
  resolveSectionDiskKey,
  sectionKeysFromChanges,
  setValue,
  validationErrorsFromApi,
} from "./config/configDocumentUtils";
import {
  validateSectionsForSave,
  validateFieldGroup,
} from "./config/configValidation";
import {
  SERVARR_SECTION_REGEX,
  type FieldDefinition,
  type ValidationError,
} from "./config/configTypes";
import {
  ArrInstanceModal,
  ConfigModalPortal,
  QbitInstanceModal,
  SetPasswordModal,
  SimpleConfigModal,
} from "./config/configModals";
import {
  formatConfigSaveMessage,
  shouldRefreshMetaAfterSave,
} from "./config/configSaveResult";

import type { useTagMigration } from "../hooks/useTagMigration";

interface ConfigViewProps {
  section?: ConfigSection;
  onSectionChange?: (section: ConfigSection) => void;
  active?: boolean;
  onDirtyChange?: (dirty: boolean) => void;
  destination?: ConfigDestination;
  clientStatuses?: StatusResponse["qbitInstances"];
  tagMigration?: Pick<
    ReturnType<typeof useTagMigration>,
    "clients" | "openClient"
  >;
}

type PendingSectionDelete = {
  key: string;
};

const INTEGRATION_TYPES = [
  { type: "radarr", icon: RadarrIcon },
  { type: "sonarr", icon: SonarrIcon },
  { type: "lidarr", icon: LidarrIcon },
  { type: "readarr", icon: ReadarrIcon },
] as const;

export function ConfigView(props?: ConfigViewProps): JSX.Element {
  const {
    active = true,
    section = "general",
    onSectionChange,
    onDirtyChange,
    destination,
    clientStatuses,
    tagMigration,
  } = props ?? {};
  const { push } = useToast();
  const [application, setApplication] = useState<
    import("../api/types").ConfigurationApplicationStatus | null
  >(null);
  useEffect(() => {
    const receive = (event: Event) => {
      const next = (
        event as CustomEvent<
          import("../api/types").ConfigurationApplicationStatus
        >
      ).detail;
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
  const [originalConfig, setOriginalConfig] = useState<ConfigDocument | null>(
    null,
  );
  const [formState, setFormState] = useState<ConfigDocument | null>(null);
  useEffect(() => {
    const receive = (event: Event) => {
      const { path, maintenance } = (
        event as CustomEvent<{ path: string[]; maintenance: unknown }>
      ).detail;
      const merge = (current: ConfigDocument | null) =>
        current &&
        produce(current, (draft) => {
          set(draft, [...path, "Maintenance"], structuredClone(maintenance));
        });
      setOriginalConfig(merge);
      setFormState(merge);
    };
    window.addEventListener("torrentarr:manage-saved", receive);
    return () => window.removeEventListener("torrentarr:manage-saved", receive);
  }, []);

  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState("");
  const savingSectionsRef = useRef(new Set<string>());
  const [savingSections, setSavingSections] = useState<ReadonlySet<string>>(
    new Set(),
  );
  const beginSaving = useCallback((keys: string[]) => {
    if (keys.some((key) => savingSectionsRef.current.has(key))) return null;
    keys.forEach((key) => savingSectionsRef.current.add(key));
    setSavingSections(new Set(savingSectionsRef.current));
    return () => {
      keys.forEach((key) => savingSectionsRef.current.delete(key));
      setSavingSections(new Set(savingSectionsRef.current));
    };
  }, []);
  const [renameStatus, setRenameStatus] = useState<"queued" | "running" | null>(
    null,
  );
  const [pendingRenames, setPendingRenames] = useState<Map<string, string>>(
    new Map(),
  );
  const [pendingDelete, setPendingDelete] =
    useState<PendingSectionDelete | null>(null);
  const [deletingSection, setDeletingSection] = useState(false);
  const [confirmDisableAuth, setConfirmDisableAuth] = useState(false);
  const [pendingRestarts, setPendingRestarts] = useState<
    ConfigRestartRequirement[]
  >([]);
  const [confirmRestart, setConfirmRestart] = useState(false);
  const [restarting, setRestarting] = useState(false);
  const recordRestartRequirements = useCallback(
    (requirements: ConfigRestartRequirement[] = []) => {
      if (!requirements.length) return;
      setPendingRestarts((previous) =>
        [...previous, ...requirements].filter(
          (item, index, all) =>
            all.findIndex(
              (other) =>
                other.category === item.category && other.kind === item.kind,
            ) === index,
        ),
      );
      setConfirmRestart(true);
    },
    [],
  );
  const restartSavedComponents = async () => {
    if (restarting) return;
    setRestarting(true);
    setConfirmRestart(false);
    for (const requirement of pendingRestarts) {
      try {
        const result = await restartProcess(
          requirement.category,
          requirement.kind,
        );
        if (result.status !== "restarted" || result.restarted?.length === 0)
          throw new Error(`${requirement.component} did not restart`);
        setPendingRestarts((previous) =>
          previous.filter((item) => item !== requirement),
        );
      } catch (error) {
        push(
          error instanceof Error
            ? error.message
            : `Unable to restart ${requirement.component}`,
          "error",
        );
      }
    }
    setRestarting(false);
  };

  const loadConfig = useCallback(async () => {
    setLoading(true);
    setLoadError("");
    try {
      const [config, schema] = await Promise.all([
        getConfig(),
        getConfigSchema().catch(() => null),
      ]);
      configureConfigFields(schema ?? undefined);
      setOriginalConfig(config);
      // Deep clone config for form state (immer will handle immutability from here)
      setFormState(config ? JSON.parse(JSON.stringify(config)) : null);
      // Clear pending renames when config is loaded
      setPendingRenames(new Map());
    } catch (error) {
      setLoadError(
        error instanceof Error ? error.message : "Failed to load configuration",
      );
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    const id = window.setTimeout(() => {
      void loadConfig();
    }, 0);
    return () => window.clearTimeout(id);
  }, [loadConfig]);

  const handleFieldChange = useCallback(
    (path: string[], def: FieldDefinition, raw: unknown) => {
      if (
        !formState ||
        savingSectionsRef.current.has(
          path[0] === "TorrentClient" ? path.slice(0, 2).join(".") : path[0],
        )
      )
        return;
      const parsed = parseFieldValue(def, raw);
      if (
        path.join(".") === "WebUI.AuthDisabled" &&
        parsed === true &&
        getValue(formState, path) !== true
      ) {
        setConfirmDisableAuth(true);
        return;
      }

      setFormState(
        (previous) =>
          previous &&
          produce(previous, (draft) => {
            setValue(draft, path, parsed);
          }),
      );
    },
    [formState],
  );

  const arrSections = useMemo(() => {
    if (!formState) return [] as Array<[string, ConfigDocument]>;
    return Object.entries(formState).filter(
      ([key, value]) =>
        SERVARR_SECTION_REGEX.test(key) && value && typeof value === "object",
    ) as Array<[string, ConfigDocument]>;
  }, [formState]);

  const torrentClients = useMemo(() => {
    if (!formState) return [];
    return Object.entries((formState.TorrentClient ?? {}) as ConfigDocument)
      .map(([name, value]) => ({ name, value: value as ConfigDocument }))
      .sort((a, b) =>
        a.name.localeCompare(b.name, undefined, {
          numeric: true,
          sensitivity: "base",
        }),
      );
  }, [formState]);
  const clientGroups = useMemo(() => {
    const groups = new Map<string, typeof torrentClients>([
      ["qbittorrent", []],
    ]);
    for (const client of torrentClients) {
      const type =
        String(client.value.Type || "qbittorrent")
          .trim()
          .toLowerCase() || "qbittorrent";
      if (!groups.has(type)) groups.set(type, []);
      groups.get(type)!.push(client);
    }
    return [...groups].sort(([a], [b]) =>
      a === b
        ? 0
        : a === "qbittorrent"
          ? -1
          : b === "qbittorrent"
            ? 1
            : a.localeCompare(b),
    );
  }, [torrentClients]);
  const categoryOverlapWarnings = useMemo(
    () => getCategoryOverlapWarnings(formState),
    [formState],
  );

  const sortedArrSections = useMemo(
    () =>
      [...arrSections].sort(([a], [b]) =>
        a.localeCompare(b, undefined, { numeric: true, sensitivity: "base" }),
      ),
    [arrSections],
  );
  const [workerStatuses, setWorkerStatuses] = useState<ProcessInfo[]>();
  const pollWorkers =
    active &&
    section === "integrations" &&
    sortedArrSections.some(([name]) =>
      Object.hasOwn(originalConfig ?? {}, name),
    );
  useEffect(() => {
    if (!pollWorkers) return;
    let cancelled = false;
    let fetching = false;
    const refresh = async () => {
      if (fetching) return;
      fetching = true;
      try {
        const { processes } = await getProcesses();
        if (!cancelled) {
          setWorkerStatuses(processes?.filter(({ kind }) => kind === "worker"));
        }
      } catch {
        if (!cancelled) setWorkerStatuses(undefined);
      } finally {
        fetching = false;
      }
    };
    void refresh();
    const timer = window.setInterval(() => void refresh(), 15_000);
    return () => {
      cancelled = true;
      window.clearInterval(timer);
      setWorkerStatuses(undefined);
    };
  }, [pollWorkers]);
  const [activeClient, setActiveClient] = useState<string | null>(null);
  const [saveError, setSaveError] = useState("");
  const [saveNotice, setSaveNotice] = useState("");
  const [saveWarning, setSaveWarning] = useState("");
  const [activeArrKey, setActiveArrKey] = useState<string | null>(null);
  const isSettingsOpen = section === "general";
  const isWebSettingsOpen = section === "interface";
  const isAuthSettingsOpen = section === "auth";
  const destinationFocus = useRef<{
    fieldPath: string;
    monitorPath?: string;
  } | null>(null);
  const handledDestination = useRef<ConfigDestination | undefined>(undefined);
  const instanceSection = section === "clients" || section === "integrations";
  const scrollRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (scrollRef.current) scrollRef.current.scrollTop = 0;
  }, [section]);

  const editorRef = useRef<HTMLDivElement>(null);
  const editorTrigger = useRef<HTMLElement | null>(null);
  const [editorRequest, setEditorRequest] = useState(0);
  // Focus the linked field after the popup sets its initial focus, before paint.
  useLayoutEffect(() => {
    const editor = editorRef.current;
    const requested = destinationFocus.current;
    if (!editorRequest || !editor || !requested) return;
    destinationFocus.current = null;

    const headerHeight = instanceSection
      ? 0
      : document.querySelector(".appbar")?.getBoundingClientRect().height ?? 0;
    const findField = (path: string) =>
      [...editor.querySelectorAll<HTMLElement>("[data-field-path]")].find(
        (element) => element.dataset.fieldPath === path,
      );
    const field =
      findField(requested.fieldPath) ??
      (requested.fieldPath.endsWith(".EntrySearch.QualityProfileMappings")
        ? findField(
            requested.fieldPath.replace(
              /QualityProfileMappings$/,
              "UseTempForMissing",
            ),
          )
        : undefined);
    const row =
      requested.monitorPath && field
        ? [...field.querySelectorAll<HTMLElement>("[data-monitor-path]")].find(
            (element) => element.dataset.monitorPath === requested.monitorPath,
          )
        : undefined;
    const target = row || field || editor;
    revealConfigTarget(target);
    const focus =
      requested.monitorPath && !row
        ? field?.querySelector<HTMLElement>(".config-section__heading")
        : target.querySelector<HTMLElement>(
            "input:not([type=hidden]), select, textarea, .config-section__heading[tabindex]",
          );
    target.style.scrollMarginTop = `${headerHeight + 12}px`;
    (target === editor ? editor : focus ?? editor).focus({
      preventScroll: true,
    });
    if (target !== editor)
      target.scrollIntoView?.({ block: "start", behavior: "instant" });
  }, [editorRequest, instanceSection]);
  const [fieldSearch, setFieldSearch] = useState("");
  const [pickerSection, setPickerSection] = useState<
    "clients" | "integrations"
  >();
  useEffect(() => {
    setPickerSection(undefined);
  }, [section, active]);
  const [isSetPasswordOpen, setSetPasswordOpen] = useState(false);
  const [isDirty, setDirty] = useState(false);
  const [serverValidationErrors, setServerValidationErrors] = useState<
    ValidationError[]
  >([]);

  const mergeValidationErrors = useCallback(
    (
      clientErrors: ValidationError[],
      sectionKey: string,
    ): ValidationError[] => {
      if (!serverValidationErrors.length) {
        return clientErrors;
      }
      const allowedRoots = new Set<string>([sectionKey]);
      for (const [oldName, newName] of pendingRenames) {
        if (oldName === sectionKey || newName === sectionKey) {
          allowedRoots.add(oldName);
          allowedRoots.add(newName);
        }
      }
      const seen = new Set(clientErrors.map((error) => error.path.join(".")));
      const merged = [...clientErrors];
      for (const error of serverValidationErrors) {
        const root =
          error.path[0] === "TorrentClient"
            ? error.path.slice(0, 2).join(".")
            : error.path[0];
        if (!root || !allowedRoots.has(root)) {
          continue;
        }
        const key = error.path.join(".");
        if (!seen.has(key)) {
          merged.push(error);
          seen.add(key);
        }
      }
      return merged;
    },
    [serverValidationErrors, pendingRenames],
  );

  const sectionSaveGate = useCallback(
    (
      sectionKey: string,
    ): {
      saveDisabled: boolean;
      saveBlockedReason?: string;
      validationErrors: ValidationError[];
    } => {
      const clientErrors = validateSectionsForSave(
        formState,
        [sectionKey],
        originalConfig,
        false,
      );
      const errors = mergeValidationErrors(clientErrors, sectionKey);
      if (!errors.length) {
        return { saveDisabled: false, validationErrors: [] };
      }
      return {
        saveDisabled: true,
        saveBlockedReason: formatValidationErrors(errors),
        validationErrors: errors,
      };
    },
    [formState, originalConfig, mergeValidationErrors],
  );

  const arrSaveGate = useMemo(
    () =>
      activeArrKey
        ? sectionSaveGate(activeArrKey)
        : { saveDisabled: false, validationErrors: [] as ValidationError[] },
    [activeArrKey, sectionSaveGate],
  );
  const clientSaveGate = useMemo(
    () =>
      activeClient
        ? sectionSaveGate(`TorrentClient.${activeClient}`)
        : { saveDisabled: false, validationErrors: [] as ValidationError[] },
    [activeClient, sectionSaveGate],
  );
  const settingsSaveGate = useMemo(
    () =>
      isSettingsOpen
        ? sectionSaveGate("Settings")
        : { saveDisabled: false, validationErrors: [] as ValidationError[] },
    [isSettingsOpen, sectionSaveGate],
  );
  const webSaveGate = useMemo(
    () =>
      isWebSettingsOpen || isAuthSettingsOpen
        ? sectionSaveGate("WebUI")
        : { saveDisabled: false, validationErrors: [] as ValidationError[] },
    [isWebSettingsOpen, isAuthSettingsOpen, sectionSaveGate],
  );

  useEffect(() => {
    const id = window.setTimeout(() => {
      setServerValidationErrors([]);
    }, 0);
    return () => window.clearTimeout(id);
  }, [formState]);

  useEffect(() => {
    if (!formState || !originalConfig) {
      const id = window.setTimeout(() => {
        setDirty(false);
      }, 0);
      return () => window.clearTimeout(id);
    }
    const flattenedOriginal = flatten(originalConfig);
    const flattenedCurrent = flatten(formState);

    // Keys that are managed dynamically and should not trigger dirty state
    const liveKeys = new Set([
      "WebUI.LiveArr",
      "WebUI.Theme",
      "WebUI.ViewDensity",
    ]);

    let dirty = false;
    for (const [key, value] of Object.entries(flattenedCurrent)) {
      // Skip live WebUI settings
      if (liveKeys.has(key)) continue;

      const originalValue = flattenedOriginal[key];
      // Use fast-deep-equal for accurate comparison (handles arrays, objects, etc.)
      if (!equal(value, originalValue)) {
        dirty = true;
        break;
      }
    }
    if (!dirty) {
      for (const key of Object.keys(flattenedOriginal)) {
        // Skip live WebUI settings
        if (liveKeys.has(key)) continue;

        if (!(key in flattenedCurrent)) {
          dirty = true;
          break;
        }
      }
    }
    const id = window.setTimeout(() => {
      setDirty(dirty);
    }, 0);
    return () => window.clearTimeout(id);
  }, [formState, originalConfig]);

  useEffect(() => {
    onDirtyChange?.(isDirty);
  }, [isDirty, onDirtyChange]);

  useEffect(() => {
    if (!isDirty) return;
    const handleBeforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault();
      event.returnValue = "";
    };
    window.addEventListener("beforeunload", handleBeforeUnload);
    return () => {
      window.removeEventListener("beforeunload", handleBeforeUnload);
    };
  }, [isDirty]);

  useEffect(() => {
    return () => {
      onDirtyChange?.(false);
    };
  }, [onDirtyChange]);

  useEffect(() => {
    if (!activeArrKey) return;
    if (!arrSections.some(([key]) => key === activeArrKey)) {
      const id = window.setTimeout(() => {
        setActiveArrKey(null);
      }, 0);
      return () => window.clearTimeout(id);
    }
  }, [activeArrKey, arrSections]);

  const addArrInstance = useCallback(
    (type: "radarr" | "sonarr" | "lidarr" | "readarr") => {
      if (!formState) return;
      const prefix = type.charAt(0).toUpperCase() + type.slice(1);
      let index = 1;
      let key = `${prefix}-${index}`;
      while (
        Object.keys(formState).some((name) => sameConfigIdentity(name, key))
      ) {
        index += 1;
        key = `${prefix}-${index}`;
      }
      const defaults = ensureArrDefaults(type);
      if (defaults && typeof defaults === "object") {
        (defaults as Record<string, unknown>).Name = key;
      }
      setFormState(
        produce(formState, (draft) => {
          draft[key] = defaults;
        }),
      );
      setActiveArrKey(key);
    },
    [formState],
  );
  const requestDeleteArrInstance = useCallback(
    (key: string) => {
      if (!formState || !(key in formState)) return;
      const keyLower = key.toLowerCase();
      if (
        !keyLower.startsWith("radarr") &&
        !keyLower.startsWith("sonarr") &&
        !keyLower.startsWith("lidarr") &&
        !keyLower.startsWith("readarr")
      ) {
        return;
      }
      setActiveArrKey(null);
      setPendingDelete({ key });
    },
    [formState],
  );

  const handleRenameSection = useCallback(
    (oldName: string, rawNewName: string) => {
      if (!formState) return;
      const newName = rawNewName.trim();
      if (
        savingSectionsRef.current.has(oldName) ||
        savingSectionsRef.current.has(newName)
      )
        return "Wait for the configuration save to finish.";
      if (!newName || newName === oldName) {
        return;
      }
      if (formState[newName]) {
        return `An instance named "${newName}" already exists.`;
      }
      setFormState(
        produce(formState, (draft) => {
          const section = draft[oldName];
          delete draft[oldName];
          draft[newName] = section;
          if (section && typeof section === "object") {
            (section as Record<string, unknown>).Name = newName;
          }
        }),
      );
      // Track this rename to ensure old section is fully deleted on save
      setPendingRenames((prev) => {
        const next = new Map(prev);
        const diskName =
          [...prev].find(([, target]) => target === oldName)?.[0] ?? oldName;
        next.delete(oldName);
        if (diskName === newName) next.delete(diskName);
        else next.set(diskName, newName);
        return next;
      });
      if (activeArrKey === oldName) {
        setActiveArrKey(newName);
      }
    },
    [formState, activeArrKey],
  );

  const handleRenameClient = useCallback(
    (oldName: string, newName: string) => {
      if (!formState) return;
      if (newName === oldName) return;
      const oldKey = `TorrentClient.${oldName}`;
      const newKey = `TorrentClient.${newName}`;
      if (
        savingSectionsRef.current.has(oldKey) ||
        savingSectionsRef.current.has(newKey)
      )
        return "Wait for the configuration save to finish.";
      const diskKey = resolveSectionDiskKey(oldKey, pendingRenames);
      if (
        Object.keys(formState.TorrentClient ?? {}).some((name) =>
          sameConfigIdentity(name, newName),
        ) ||
        Object.keys(formState).some((name) =>
          sameConfigIdentity(name, newName),
        ) ||
        (diskKey !== newKey &&
          Object.keys(originalConfig?.TorrentClient ?? {}).some((name) =>
            sameConfigIdentity(name, newName),
          ))
      )
        return `An instance named "${newName}" already exists.`;
      setFormState(
        produce(formState, (draft) => {
          const clients = draft.TorrentClient as ConfigDocument;
          clients[newName] = clients[oldName];
          delete clients[oldName];
        }),
      );
      setPendingRenames((prev) => {
        const next = new Map(prev);
        const diskKey = resolveSectionDiskKey(oldKey, prev);
        next.delete(oldKey);
        if (
          diskKey === newKey ||
          get(originalConfig, configSectionPath(diskKey)) === undefined
        )
          next.delete(diskKey);
        else next.set(diskKey, newKey);
        return next;
      });
      setActiveClient(newName);
    },
    [formState, originalConfig, pendingRenames],
  );

  const applyConfigSaveResult = useCallback(
    async (
      configReloaded: boolean,
      reloadType: string,
      affectedInstances: string[] | undefined,
      savedSectionKeys: Iterable<string> | "all",
      changedKeys: readonly string[] = [],
      applicationStatus?: import("../api/types").ConfigurationApplicationStatus,
      trackerRenames: Record<string, string> = {},
    ) => {
      const message = formatConfigSaveMessage(
        reloadType,
        configReloaded,
        affectedInstances,
        changedKeys,
        applicationStatus,
      );
      setSaveNotice(message);

      if (shouldRefreshMetaAfterSave(reloadType, changedKeys)) {
        try {
          await refreshUrlBaseFromMeta();
        } catch {
          // meta refresh failed; config was saved — user can reload manually if needed
        }
      }

      if (configReloaded && "caches" in window) {
        try {
          const cacheNames = await caches.keys();
          await Promise.all(
            cacheNames.map((cacheName) => caches.delete(cacheName)),
          );
        } catch {
          // cache clear failed, non-critical
        }
      }

      const saved = await getConfig();
      const keys =
        savedSectionKeys === "all" ? Object.keys(saved) : [...savedSectionKeys];
      setOriginalConfig(saved);
      setFormState((previous) => {
        if (!previous || savedSectionKeys === "all")
          return structuredClone(saved);
        return produce(previous, (draft) => {
          for (const key of keys) {
            const path = configSectionPath(key);
            const value = get(saved, path);
            if (value !== undefined) set(draft, path, structuredClone(value));
            else unset(draft, path);
          }
          if (
            Object.keys(trackerRenames).length &&
            Array.isArray(draft.Trackers)
          ) {
            for (const rule of draft.Trackers as ConfigDocument[]) {
              const scope = trackerScope(rule);
              rule[scope.key] = scope.ids.map(
                (id) =>
                  trackerRenames[
                    findConfigIdentity(Object.keys(trackerRenames), id) ?? ""
                  ] ?? id,
              );
            }
          }
          // Only rebase routes after the returned configuration confirms a client rename.
          const clientRenames = Object.fromEntries(
            Object.entries(trackerRenames).filter(
              ([from, to]) =>
                keys.includes(`TorrentClient.${from}`) &&
                keys.includes(`TorrentClient.${to}`) &&
                Object.hasOwn(saved.TorrentClient ?? {}, to) &&
                !Object.hasOwn(saved.TorrentClient ?? {}, from),
            ),
          );
          if (Object.keys(clientRenames).length) {
            for (const section of Object.keys(draft).filter(isArrSection)) {
              const routes = get(draft, [
                section,
                "Torrent",
                "FailedTorrentDestinations",
              ]);
              if (!Array.isArray(routes)) continue;
              for (const route of routes) {
                if (typeof route?.Client !== "string") continue;
                const from = findConfigIdentity(
                  Object.keys(clientRenames),
                  route.Client,
                );
                if (from !== undefined) route.Client = clientRenames[from];
              }
            }
          }
        });
      });
      setPendingRenames((prev) => prunePendingRenames(prev, savedSectionKeys));
    },
    [],
  );

  const persistPendingDelete = useCallback(async () => {
    if (!pendingDelete || !formState || deletingSection) {
      return;
    }
    const { key } = pendingDelete;
    if (get(formState, configSectionPath(key)) === undefined) {
      setPendingDelete(null);
      return;
    }

    setDeletingSection(true);
    try {
      const changes = buildSectionDeleteChanges(
        key,
        originalConfig,
        pendingRenames,
      );
      if (changes === null) {
        const diskKey = resolveSectionDiskKey(key, pendingRenames);
        setFormState(
          produce(formState, (draft) => {
            unset(draft, configSectionPath(key));
          }),
        );
        setPendingRenames((prev) => prunePendingRenames(prev, [key, diskKey]));
        setActiveClient(null);
        setActiveArrKey(null);
        setPendingDelete(null);
        push(`${key} removed`, "success");
        return;
      }

      const {
        configReloaded,
        reloadType,
        affectedInstances,
        application: applicationStatus,
        restartRequirements,
      } = await updateConfig({
        changes,
      });
      recordRestartRequirements(restartRequirements);
      setServerValidationErrors([]);
      setActiveClient(null);
      setActiveArrKey(null);
      setPendingDelete(null);
      const savedKeys = sectionKeysFromChanges(changes);
      savedKeys.push(key, resolveSectionDiskKey(key, pendingRenames));
      await applyConfigSaveResult(
        configReloaded,
        reloadType,
        affectedInstances,
        savedKeys,
        Object.keys(changes),
        applicationStatus,
      );
    } catch (error) {
      setPendingDelete(null);
      if (error instanceof ConfigApiError && error.validationErrors.length) {
        const apiErrors = validationErrorsFromApi(error.validationErrors);
        setServerValidationErrors(apiErrors);
        push(error.message, "error");
        return;
      }
      push(
        error instanceof Error
          ? error.message
          : "Failed to delete configuration section",
        "error",
      );
    } finally {
      setDeletingSection(false);
    }
  }, [
    pendingDelete,
    formState,
    deletingSection,
    originalConfig,
    pendingRenames,
    push,
    applyConfigSaveResult,
    recordRestartRequirements,
  ]);

  const saveSection = useCallback(
    async (
      sectionKey: string,
      keepProtectionOff = false,
      onValidationError?: (error: ValidationError) => void,
      candidate?: ConfigDocument,
    ): Promise<boolean> => {
      const draftState = candidate ?? formState;
      if (!draftState) return false;
      setSaveError("");
      setSaveWarning("");
      const release = beginSaving([
        sectionKey,
        ...[...pendingRenames]
          .filter(
            ([oldName, newName]) =>
              oldName === sectionKey || newName === sectionKey,
          )
          .flat(),
      ]);
      if (!release) return false;
      try {
        const validationErrors = validateSectionsForSave(
          draftState,
          [sectionKey],
          originalConfig,
          false,
        );
        if (sectionKey === "Trackers") {
          const rules = (draftState.Trackers ?? []) as ConfigDocument[];
          rules.forEach((rule, index) => {
            const path = ["Trackers", String(index)];
            const scope = trackerScope(rule);
            if (scope.ids.length === 0) {
              validationErrors.push({
                path: [...path, scope.key],
                message: "Select at least one instance for this tracker rule.",
              });
            }
            validateFieldGroup(
              validationErrors,
              trackerRuleFields(rule),
              rule,
              path,
              {
                root: draftState,
                section: rule,
              },
            );
          });
        }
        if (validationErrors.length) {
          setSaveError(formatValidationErrors(validationErrors));
          if (onValidationError) onValidationError(validationErrors[0]);
          else
            window.requestAnimationFrame(() =>
              focusFirstValidationError(validationErrors),
            );
          return false;
        }

        const changes = buildSectionChanges(
          draftState,
          originalConfig,
          sectionKey,
          pendingRenames,
        );
        const freeSpaceField = `${sectionKey}.FreeSpace`;
        if (keepProtectionOff)
          changes[freeSpaceField] =
            get(draftState, [...configSectionPath(sectionKey), "FreeSpace"]) ??
            [];
        if (Object.keys(changes).length === 0) {
          if (sectionKey.startsWith("TorrentClient.")) {
            setSaveNotice("Configuration saved");
            return true;
          }
          setSaveError(`No changes detected for ${sectionKey}`);
          return false;
        }

        const renames = Object.fromEntries(
          [...pendingRenames]
            .filter(
              ([oldName, newName]) =>
                (oldName === sectionKey || newName === sectionKey) &&
                oldName !== newName,
            )
            .map(([oldName, newName]) => [
              oldName.replace(/^TorrentClient\./, ""),
              newName.replace(/^TorrentClient\./, ""),
            ]),
        );
        const {
          configReloaded,
          reloadType,
          affectedInstances,
          warning,
          application: applicationStatus,
          restartRequirements,
        } = await updateConfig(
          {
            changes,
            ...(Object.keys(renames).length ? { renames } : {}),
            ...(keepProtectionOff
              ? { keepFreeSpaceProtectionOff: freeSpaceField }
              : {}),
          },
          Object.keys(renames).length ? setRenameStatus : undefined,
        );
        recordRestartRequirements(restartRequirements);
        setSaveWarning(warning ?? "");
        setServerValidationErrors([]);
        const savedKeys = sectionKeysFromChanges(changes);
        for (const [oldName, newName] of pendingRenames) {
          if (oldName === sectionKey || newName === sectionKey) {
            savedKeys.push(oldName, newName);
          }
        }
        await applyConfigSaveResult(
          configReloaded,
          reloadType,
          affectedInstances,
          savedKeys,
          Object.keys(changes),
          applicationStatus,
          renames,
        );
        return true;
      } catch (error) {
        if (error instanceof ConfigApiError && error.validationErrors.length) {
          const apiErrors = validationErrorsFromApi(error.validationErrors);
          setServerValidationErrors(apiErrors);
          setSaveError(error.message);
          if (onValidationError && apiErrors.length)
            onValidationError(apiErrors[0]);
          else
            window.requestAnimationFrame(() =>
              focusFirstValidationError(apiErrors),
            );
          return false;
        }
        setSaveError(
          error instanceof Error
            ? error.message
            : "Failed to update configuration",
        );
        return false;
      } finally {
        if (
          [...pendingRenames.values()].includes(sectionKey) ||
          pendingRenames.has(sectionKey)
        )
          setRenameStatus(null);
        release();
      }
    },
    [
      formState,
      originalConfig,
      pendingRenames,
      applyConfigSaveResult,
      recordRestartRequirements,
      beginSaving,
    ],
  );

  const addClient = (type: string) => {
    let index = 1;
    const names = [
      ...torrentClients.map(({ name }) => name),
      ...Object.keys(formState ?? {}),
    ];
    while (names.some((name) => sameConfigIdentity(name, `client-${index}`)))
      index++;
    const name = `client-${index}`;
    setFormState((previous) =>
      produce(previous ?? {}, (draft) => {
        set(draft, ["TorrentClient", name], {
          ...getSchemaDefaults("TorrentClient"),
          Type: type,
        });
      }),
    );
    setActiveClient(name);
  };

  const cancelInstanceEdit = (key: string) => {
    if (savingSectionsRef.current.has(key)) return;
    const diskKey = resolveSectionDiskKey(key, pendingRenames);
    const path = configSectionPath(key);
    const savedPath = configSectionPath(diskKey);
    const savedValue = originalConfig && get(originalConfig, savedPath);
    setFormState(
      (previous) =>
        previous &&
        produce(previous, (draft) => {
          unset(draft, path);
          if (savedValue !== undefined) setValue(draft, savedPath, savedValue);
          if (
            path[0] === "TorrentClient" &&
            !originalConfig?.TorrentClient &&
            Object.keys(draft.TorrentClient ?? {}).length === 0
          )
            delete draft.TorrentClient;
        }),
    );
    setPendingRenames((previous) =>
      prunePendingRenames(previous, [key, diskKey]),
    );
    setServerValidationErrors([]);
    setSaveError("");
    setActiveArrKey(null);
    setActiveClient(null);
  };

  const chooseEditor = (
    open: () => void,
    trigger: HTMLElement | null = null,
  ) => {
    editorTrigger.current = trigger;
    setSaveError("");
    setActiveArrKey(null);
    setActiveClient(null);
    setFieldSearch("");
    open();
  };
  useEffect(() => {
    setActiveArrKey(null);
    setActiveClient(null);
    setFieldSearch("");
  }, [section]);
  useEffect(() => {
    if (
      !active ||
      !formState ||
      !destination ||
      handledDestination.current === destination
    )
      return;
    const clientName =
      pendingRenames
        .get(`TorrentClient.${destination.client ?? ""}`)
        ?.replace(/^TorrentClient\./, "") ?? destination.client;
    const clientId =
      clientName === undefined
        ? undefined
        : findConfigIdentity(
            torrentClients.map(({ name }) => name),
            clientName,
          );
    const client = torrentClients.find(({ name }) => name === clientId);
    const arrName =
      pendingRenames.get(destination.arr ?? "") ?? destination.arr;
    const arrId =
      arrName === undefined
        ? undefined
        : findConfigIdentity(
            arrSections.map(([name]) => name),
            arrName,
          );
    const arr = arrSections.find(([name]) => name === arrId);
    if (!client && !arr && (clientName || arrName)) return;
    const targetSection = client ? "clients" : arr ? "integrations" : "general";
    if (section !== targetSection && onSectionChange) {
      onSectionChange(targetSection);
      return;
    }
    handledDestination.current = destination;
    if (client && !editableClientId(client.name)) return;
    chooseEditor(() => {
      const section = client
        ? `TorrentClient.${client.name}`
        : arr?.[0] ?? "Settings";
      if (client) {
        setActiveClient(client.name);
      } else if (arr) {
        setActiveArrKey(arr[0]);
      }
      if (destination.field)
        destinationFocus.current = {
          fieldPath: `${section}.${destination.field}`,
          monitorPath: destination.monitorPath,
        };
      setEditorRequest((request) => request + 1);
    });
  }, [
    active,
    formState,
    destination,
    torrentClients,
    arrSections,
    pendingRenames,
    section,
    onSectionChange,
  ]);

  const sectionDirty = (key: string) =>
    !equal(formState?.[key], originalConfig?.[key]);

  const applicationNotice = application && application.state !== "applied" && (
    <p role="status" className="settings-notice">
      {application.error ??
        (application.state === "pending"
          ? "Configuration saved; synchronising configuration with workers"
          : "Some configuration changes could not be applied")}
      {Object.entries(application.components)
        .filter(([, value]) => value.error)
        .map(([name, value]) => (
          <span key={name}>
            {" "}
            {name}: {value.error}
          </span>
        ))}
    </p>
  );

  const notices = (
    <>
      {saveNotice && (
        <p className="settings-notice" role="status">
          {saveNotice}
        </p>
      )}
      {saveWarning && (
        <p className="settings-notice settings-notice--warning" role="status">
          {saveWarning}
        </p>
      )}
      {applicationNotice}
      {renameStatus && (
        <p role="status" className="settings-notice">
          {renameStatus === "queued"
            ? "Instance rename queued."
            : "Renaming instance…"}{" "}
          You can save other settings.
        </p>
      )}
      {pendingRestarts.length > 0 && (
        <p role="status" className="settings-notice">
          Pending restart:{" "}
          {pendingRestarts.map((item) => item.component).join(", ")}.{" "}
          <button
            type="button"
            className="btn small"
            disabled={restarting}
            onClick={() => setConfirmRestart(true)}
          >
            {restarting ? "Restarting…" : "Retry restart"}
          </button>
        </p>
      )}
    </>
  );

  const searchField = (
    <div className="field config-field-search">
      <label htmlFor="config-field-search">Find a setting</label>
      <input
        id="config-field-search"
        type="search"
        value={fieldSearch}
        onChange={(event) => setFieldSearch(event.target.value)}
        placeholder="Search field names and descriptions…"
      />
    </div>
  );

  if (loading || loadError || !formState) {
    return (
      <section className="config-workspace" aria-label="Settings editor">
        {notices}
        {loading ? (
          <LoadingState>Loading configuration…</LoadingState>
        ) : loadError ? (
          <ViewError message={loadError} onRetry={() => void loadConfig()} />
        ) : (
          <EmptyState title="No configuration available." />
        )}
      </section>
    );
  }

  return (
    <>
      <section
        className="config-workspace"
        aria-label="Settings editor"
        ref={scrollRef}
      >
        {isDirty && (
          <p className="settings-notice settings-notice--warning" role="status">
            Unsaved changes
          </p>
        )}
        {notices}
        {active && instanceSection && (
          <div className="page-toolbar settings-add-toolbar">
            <button
              className="btn primary"
              type="button"
              aria-haspopup="dialog"
              onClick={(event) => {
                const trigger = event.currentTarget;
                if (section === "clients" && clientGroups.length === 1)
                  chooseEditor(() => addClient("qbittorrent"), trigger);
                else {
                  editorTrigger.current = trigger;
                  setPickerSection(section);
                }
              }}
            >
              <IconImage src={AddIcon} alt="" />
              {section === "clients" ? "Add torrent client" : "Add integration"}
            </button>
          </div>
        )}
        <div className="config-workspace__layout">
          {section === "trackers" && (
            <TrackerSettings
              rules={(formState.Trackers ?? []) as ConfigDocument[]}
              clientIds={torrentClients
                .filter(({ name }) =>
                  Object.hasOwn(originalConfig?.TorrentClient ?? {}, name),
                )
                .map(({ name }) => name)}
              integrationIds={arrSections
                .filter(([name]) => Object.hasOwn(originalConfig ?? {}, name))
                .map(([name]) => name)}
              onSave={(rules, onValidationError) =>
                saveSection("Trackers", false, onValidationError, {
                  ...formState,
                  Trackers: rules,
                })
              }
              saveError={saveError}
              saving={savingSections.has("Trackers")}
              onOpen={() => setSaveError("")}
            />
          )}
          {section === "clients" && (
            <section
              className="config-overview-grid"
              aria-label="Configured torrent clients"
            >
              {torrentClients.length === 0 && (
                <p className="config-overview-empty hint">
                  No torrent clients configured.
                </p>
              )}
              {clientGroups.map(([type, clients]) => {
                if (!clients.length) return null;
                const typeLabel = type === "qbittorrent" ? "qBittorrent" : type;
                return (
                  <section
                    className="settings-card-group"
                    key={type}
                    aria-label={typeLabel}
                  >
                    <h2 className="settings-card-group__heading">
                      {typeLabel}
                    </h2>
                    {clients.map(({ name, value }) => {
                      const original = get(originalConfig, [
                        "TorrentClient",
                        name,
                      ]) as ConfigDocument | undefined;
                      const categories = Array.isArray(value.ManagedCategories)
                        ? value.ManagedCategories
                        : [];
                      const enabledMonitors = Array.isArray(value.FreeSpace)
                        ? value.FreeSpace.filter(
                            (monitor) => monitor?.Enabled === true,
                          ).length
                        : 0;
                      const statusId = findConfigIdentity(
                        Object.keys(clientStatuses ?? {}),
                        name,
                      );
                      const observed =
                        statusId === undefined
                          ? undefined
                          : clientStatuses?.[statusId];
                      const online =
                        observed?.health === "unknown" ||
                        observed?.health === "unconfigured"
                          ? undefined
                          : observed?.alive;
                      const liveLabel = !original
                        ? "Pending save"
                        : original.Disabled === true
                          ? "Disabled in saved settings"
                          : online === undefined
                            ? "Status unavailable"
                            : online
                              ? "Connected"
                              : "Disconnected";
                      const facts: [string, string][] = [
                        [
                          "Address",
                          clientOverviewAddress(value.Host, value.Port),
                        ],
                        [
                          "Scan interval",
                          `${value.TorrentScanIntervalSeconds ?? 30} s`,
                        ],
                        [
                          "Managed categories",
                          categories.join(", ") || "None assigned",
                        ],
                        [
                          "Include subcategories",
                          value.MatchSubcategories === true ? "Yes" : "No",
                        ],
                        ["Free-space monitors", `${enabledMonitors} enabled`],
                      ];
                      if (!editableClientId(name))
                        facts.push([
                          "Configuration",
                          "This client ID requires editing config.toml directly.",
                        ]);
                      if (type !== "qbittorrent") {
                        facts.push([
                          "Support",
                          "Connection requires a supported client type.",
                        ]);
                      }
                      return (
                        <ConfigOverviewCard
                          key={name}
                          name={name}
                          status={
                            <SettingsCardStatus
                              label={liveLabel}
                              tone={
                                online === undefined
                                  ? "neutral"
                                  : online
                                    ? "ok"
                                    : "bad"
                              }
                            />
                          }
                          enabled={value.Disabled !== true}
                          dirty={!equal(value, original)}
                          active={activeClient === name}
                          editDisabled={!editableClientId(name)}
                          onEdit={(event) =>
                            chooseEditor(
                              () => setActiveClient(name),
                              event.currentTarget,
                            )
                          }
                          additionalActions={
                            original &&
                            tagMigration?.clients.some(
                              (client) =>
                                findConfigIdentity(
                                  torrentClients.map(({ name }) => name),
                                  client.clientId,
                                ) === name,
                            ) ? (
                              <button
                                type="button"
                                className="btn small ghost"
                                onClick={() => tagMigration.openClient(name)}
                              >
                                Migrate legacy tags
                              </button>
                            ) : undefined
                          }
                          facts={facts}
                        />
                      );
                    })}
                  </section>
                );
              })}
            </section>
          )}
          {section === "integrations" && (
            <section
              className="config-overview-grid"
              aria-label="Configured integrations"
            >
              {sortedArrSections.length === 0 && (
                <p className="config-overview-empty hint">
                  No integrations configured.
                </p>
              )}
              {INTEGRATION_TYPES.map(({ type }) => {
                const instances = sortedArrSections.filter(
                  ([name]) => name.split(/[.-]/, 1)[0].toLowerCase() === type,
                );
                if (!instances.length) return null;
                const typeLabel = arrTypeLabel(type);
                return (
                  <section
                    className="settings-card-group"
                    key={type}
                    aria-label={typeLabel}
                  >
                    <h2 className="settings-card-group__heading">
                      {typeLabel}
                    </h2>
                    {instances.map(([name, integration]) => {
                      const saved = originalConfig?.[name] as
                        | ConfigDocument
                        | undefined;
                      const workerId = findConfigIdentity(
                        workerStatuses?.map((status) => status.name) ?? [],
                        name,
                      );
                      const worker =
                        saved && saved.Managed !== false
                          ? workerStatuses?.find(
                              (status) => status.name === workerId,
                            )
                          : undefined;
                      const workerLabel =
                        worker?.status ||
                        (worker?.alive ? "Running" : "Stopped");
                      const liveLabel = !saved
                        ? "Pending save"
                        : saved.Managed === false
                          ? "Disabled in saved settings"
                          : worker
                            ? workerLabel
                            : "Status unavailable";
                      return (
                        <ConfigOverviewCard
                          key={name}
                          name={name}
                          status={
                            <SettingsCardStatus
                              label={liveLabel}
                              tone={
                                !worker ||
                                worker.status === "Supervisor unavailable"
                                  ? "neutral"
                                  : worker.alive
                                    ? "ok"
                                    : worker.status === "Backoff"
                                      ? "partial"
                                      : "bad"
                              }
                            />
                          }
                          enabled={integration.Managed !== false}
                          dirty={sectionDirty(name)}
                          active={activeArrKey === name}
                          onEdit={(event) =>
                            chooseEditor(() => {
                              setActiveArrKey(name);
                            }, event.currentTarget)
                          }
                          facts={[
                            [
                              "Address",
                              configOverviewUrl(integration.URI)?.host ??
                                "Not configured",
                            ],
                            [
                              "Torrent category",
                              String(integration.Category || "Not set"),
                            ],
                            [
                              "Operating mode",
                              integration.ProcessingOnly === true
                                ? "Torrents only"
                                : integration.SearchOnly === true
                                  ? "Search only"
                                  : "Search + torrents",
                            ],
                          ]}
                        />
                      );
                    })}
                  </section>
                );
              })}
            </section>
          )}
          {active &&
            (isSettingsOpen || isWebSettingsOpen || isAuthSettingsOpen) && (
              <div
                className="config-workspace__editor"
                ref={editorRef}
                tabIndex={-1}
              >
                {searchField}
                <ConfigFieldSearch.Provider value={fieldSearch}>
                  {saveError && (
                    <p
                      className="settings-notice settings-notice--error"
                      role="alert"
                    >
                      {saveError}
                    </p>
                  )}
                  {active && isSettingsOpen ? (
                    <SimpleConfigModal
                      inline
                      title={configSections.general}
                      section="general"
                      fields={SETTINGS_FIELDS}
                      state={formState}
                      basePath={[]}
                      onChange={handleFieldChange}
                      onSave={() => saveSection("Settings")}
                      saving={savingSections.has("Settings")}
                      saveDisabled={settingsSaveGate.saveDisabled}
                      saveBlockedReason={settingsSaveGate.saveBlockedReason}
                      validationErrors={settingsSaveGate.validationErrors}
                    />
                  ) : null}
                  {active && isWebSettingsOpen ? (
                    <SimpleConfigModal
                      inline
                      title={configSections.interface}
                      section="interface"
                      fields={WEB_SETTINGS_FIELDS}
                      state={formState}
                      basePath={[]}
                      onChange={handleFieldChange}
                      onSave={() => saveSection("WebUI")}
                      saving={savingSections.has("WebUI")}
                      showLiveSettings={true}
                      saveDisabled={webSaveGate.saveDisabled}
                      saveBlockedReason={webSaveGate.saveBlockedReason}
                      validationErrors={webSaveGate.validationErrors}
                    />
                  ) : null}
                  {active && isAuthSettingsOpen ? (
                    <SimpleConfigModal
                      inline
                      title={configSections.auth}
                      section="auth"
                      fields={AUTH_SETTINGS_FIELDS}
                      state={formState}
                      basePath={[]}
                      onChange={handleFieldChange}
                      onSave={() => saveSection("WebUI")}
                      saving={savingSections.has("WebUI")}
                      onSetPassword={() => setSetPasswordOpen(true)}
                      saveDisabled={webSaveGate.saveDisabled}
                      saveBlockedReason={webSaveGate.saveBlockedReason}
                      validationErrors={webSaveGate.validationErrors}
                    />
                  ) : null}
                  {active && isSetPasswordOpen ? (
                    <SetPasswordModal
                      onClose={() => setSetPasswordOpen(false)}
                    />
                  ) : null}
                  {active && confirmDisableAuth ? (
                    <ConfigModalPortal>
                      <ConfirmDialog
                        title="Disable authentication?"
                        message="Anyone who can reach this WebUI will be able to change settings and control Torrentarr without logging in. Protect access with an authenticated reverse proxy, VPN, or firewall if you disable authentication."
                        confirmLabel="Disable authentication"
                        danger
                        onCancel={() => setConfirmDisableAuth(false)}
                        onConfirm={() => {
                          setFormState((previous) =>
                            previous
                              ? produce(previous, (draft) => {
                                  setValue(
                                    draft,
                                    ["WebUI", "AuthDisabled"],
                                    true,
                                  );
                                })
                              : previous,
                          );
                          setConfirmDisableAuth(false);
                        }}
                      />
                    </ConfigModalPortal>
                  ) : null}
                </ConfigFieldSearch.Provider>
              </div>
            )}
        </div>
      </section>
      {active && instanceSection && (
        <ConfigFieldSearch.Provider value={fieldSearch}>
          {active && activeArrKey && formState ? (
            <ArrInstanceModal
              editorRef={editorRef}
              returnFocus={editorTrigger.current}
              fieldSearch={searchField}
              keyName={activeArrKey}
              diskKey={resolveSectionDiskKey(activeArrKey, pendingRenames)}
              state={(formState[activeArrKey] as ConfigDocument) ?? null}
              onChange={handleFieldChange}
              onRename={handleRenameSection}
              onClose={() =>
                setActiveArrKey((current) =>
                  current === activeArrKey ? null : current,
                )
              }
              saving={savingSections.has(activeArrKey)}
              onCancel={() => cancelInstanceEdit(activeArrKey)}
              saveError={saveError}
              onSave={() => saveSection(activeArrKey)}
              onDelete={
                /^(radarr|sonarr|lidarr|readarr)/i.test(activeArrKey)
                  ? () => requestDeleteArrInstance(activeArrKey)
                  : undefined
              }
              overlapWarnings={categoryOverlapWarnings}
              saveDisabled={arrSaveGate.saveDisabled}
              saveBlockedReason={arrSaveGate.saveBlockedReason}
              validationErrors={arrSaveGate.validationErrors}
            />
          ) : null}
          {active && activeClient ? (
            <QbitInstanceModal
              editorRef={editorRef}
              returnFocus={editorTrigger.current}
              fieldSearch={searchField}
              manageClientId={
                (originalConfig?.TorrentClient as ConfigDocument)?.[
                  activeClient
                ]
                  ? activeClient
                  : undefined
              }
              keyName={activeClient}
              fieldPathPrefix={`TorrentClient.${activeClient}`}
              {...clientSaveGate}
              state={
                (formState.TorrentClient as ConfigDocument)?.[
                  activeClient
                ] as ConfigDocument
              }
              onChange={(path, def, value) =>
                handleFieldChange(["TorrentClient", ...path], def, value)
              }
              onRename={handleRenameClient}
              overlapWarnings={categoryOverlapWarnings}
              onClose={() =>
                setActiveClient((current) =>
                  current === activeClient ? null : current,
                )
              }
              onCancel={() =>
                cancelInstanceEdit(`TorrentClient.${activeClient}`)
              }
              saveError={saveError}
              onSave={(keepProtectionOff) =>
                saveSection(`TorrentClient.${activeClient}`, keepProtectionOff)
              }
              onDelete={() => {
                setPendingDelete({ key: `TorrentClient.${activeClient}` });
                setActiveClient(null);
              }}
              saving={savingSections.has(`TorrentClient.${activeClient}`)}
            />
          ) : null}
        </ConfigFieldSearch.Provider>
      )}
      {active && pickerSection && (
        <ShellDialog
          title={
            pickerSection === "clients"
              ? "Add torrent client"
              : "Add integration"
          }
          className="integration-dialog"
          onClose={() => setPickerSection(undefined)}
        >
          <div
            className="integration-picker"
            role="group"
            aria-label={
              pickerSection === "clients"
                ? "Torrent client type"
                : "Integration type"
            }
          >
            {pickerSection === "clients"
              ? clientGroups.map(([type]) => (
                  <button
                    key={type}
                    type="button"
                    className="integration-picker__option"
                    onClick={() => {
                      setPickerSection(undefined);
                      chooseEditor(
                        () => addClient(type),
                        editorTrigger.current,
                      );
                    }}
                  >
                    {type === "qbittorrent" ? "qBittorrent" : type}
                  </button>
                ))
              : INTEGRATION_TYPES.map(({ type, icon }) => (
                  <button
                    key={type}
                    type="button"
                    className="integration-picker__option"
                    onClick={() => {
                      setPickerSection(undefined);
                      chooseEditor(
                        () => addArrInstance(type),
                        editorTrigger.current,
                      );
                    }}
                  >
                    <IconImage src={icon} alt="" />
                    <span>{arrTypeLabel(type)}</span>
                  </button>
                ))}
          </div>
        </ShellDialog>
      )}
      {active && confirmRestart && (
        <ConfirmDialog
          title="Restart required"
          message={`Configuration saved. Restart these components: ${pendingRestarts.map((item) => item.component).join(", ")}.`}
          confirmLabel="Restart now"
          cancelLabel="Later"
          onConfirm={() => void restartSavedComponents()}
          onCancel={() => setConfirmRestart(false)}
        />
      )}
      {active && pendingDelete ? (
        <ConfirmDialog
          title={`Remove ${pendingDelete.key.replace(/^TorrentClient\./, "")}?`}
          message={`Delete ${pendingDelete.key.replace(/^TorrentClient\./, "")}? This action cannot be undone.`}
          confirmLabel={deletingSection ? "Removing…" : "Remove"}
          cancelLabel="Cancel"
          danger
          onConfirm={() => {
            if (!deletingSection) {
              void persistPendingDelete();
            }
          }}
          onCancel={() => {
            if (!deletingSection) {
              setPendingDelete(null);
            }
          }}
        />
      ) : null}
    </>
  );
}

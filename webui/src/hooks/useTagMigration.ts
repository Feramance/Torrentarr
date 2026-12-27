import {
  findConfigIdentity,
  sameConfigIdentity,
} from "../config/configIdentity";
import { useCallback, useEffect, useRef, useState } from "react";
import {
  getTagMigrationJob,
  getTagMigrationStatus,
  migrateTorrentTags,
  type BackgroundOperation,
  type TagMigrationClient,
  type TagMigrationResult,
} from "../api/client";
import { getUrlBase } from "../api/urlBase";
import { useToast } from "../context/ToastContext";

type Job = BackgroundOperation<TagMigrationResult[]>;

function loadDismissedClients(dismissalKey: string): string[] {
  try {
    const saved: unknown = JSON.parse(
      localStorage.getItem(dismissalKey) ?? "[]",
    );
    return Array.isArray(saved)
      ? saved.filter((id): id is string => typeof id === "string")
      : [];
  } catch {
    return [];
  }
}

export function useTagMigration(connectionKey: string | undefined) {
  const { push } = useToast();
  const [clients, setClients] = useState<TagMigrationClient[]>([]);
  const [unavailable, setUnavailable] = useState<string[]>([]);
  const [inventoryFailed, setInventoryFailed] = useState(false);
  const [refreshVersion, setRefreshVersion] = useState(0);
  const [refreshing, setRefreshing] = useState(false);
  const [errors, setErrors] = useState<{ id?: string; text: string }[]>([]);
  const [job, setJob] = useState<Job | null>(null);
  const [selectedClient, setSelectedClient] = useState<string | null>(null);
  const [closed, setClosed] = useState(false);
  const [busy, setBusy] = useState(false);
  const [dismissalKey] = useState(
    () => `torrentarr:dismissedTagMigrationClients:${getUrlBase()}:exact`,
  );
  const [legacyDismissed] = useState(() =>
    // The old record stored only lowercased IDs. Kelvin sign can also fold to ASCII k.
    loadDismissedClients(dismissalKey.slice(0, -":exact".length)).filter(
      (id) => /^[ -~]*$/.test(id) && !id.includes("k"),
    ),
  );
  const [dismissed, setDismissed] = useState(() =>
    loadDismissedClients(dismissalKey),
  );
  const submitting = useRef(false);
  const submittedClients = useRef<string[] | null>(null);
  const reviewAfterAttempt = useRef<string[] | null | undefined>(undefined);
  const jobId = job?.id;
  const activeJob = job?.state === "queued" || job?.state === "running";

  const isDismissed = useCallback(
    (id: string) =>
      dismissed.includes(id) ||
      legacyDismissed.some((key) => sameConfigIdentity(key, id)),
    [dismissed, legacyDismissed],
  );

  const refresh = useCallback(() => {
    setRefreshVersion((version) => version + 1);
  }, []);

  useEffect(() => {
    window.addEventListener("focus", refresh);
    return () => window.removeEventListener("focus", refresh);
  }, [refresh]);

  useEffect(() => {
    if (connectionKey === undefined || busy || activeJob) return;
    let active = true;
    setRefreshing(true);
    void getTagMigrationStatus()
      .then((status) => {
        if (!active) return;
        const unavailableIds = status.unavailableClients;
        setClients((previous) => [
          ...status.clients,
          ...previous.filter((client) =>
            unavailableIds.includes(client.clientId),
          ),
        ]);
        setUnavailable(unavailableIds);
        setSelectedClient((id) =>
          id !== null &&
          !unavailableIds.includes(id) &&
          !status.clients.some((client) => client.clientId === id)
            ? null
            : id,
        );
        setInventoryFailed(false);
        if (status.job?.state === "queued" || status.job?.state === "running") {
          submittedClients.current = null;
          setJob(status.job);
          return;
        }
        const review = reviewAfterAttempt.current;
        if (review !== undefined) {
          const shouldReview = (id: string) =>
            !isDismissed(id) && (review === null || review.includes(id));
          if (status.clients.some(({ clientId }) => shouldReview(clientId))) {
            setClosed(false);
          }
          // Check again when a client that could not be verified reconnects.
          const pending = unavailableIds.filter(shouldReview);
          reviewAfterAttempt.current = pending.length > 0 ? pending : undefined;
        }
      })
      .catch(() => {
        if (!active) return;
        setInventoryFailed(true);
        if (reviewAfterAttempt.current !== undefined)
          push(
            "Could not verify the remaining legacy tags. Refresh the list to retry.",
            "warning",
          );
      })
      .finally(() => {
        if (active) setRefreshing(false);
      });
    return () => {
      active = false;
    };
  }, [connectionKey, busy, activeJob, isDismissed, refreshVersion, push]);

  useEffect(() => {
    if (!jobId || !activeJob) return;
    let active = true;
    let timer: number;
    const poll = async () => {
      try {
        const updated = await getTagMigrationJob(jobId);
        if (!active) return;
        setJob(updated);
        if (updated.state === "queued" || updated.state === "running") {
          timer = window.setTimeout(poll, 750);
          return;
        }
        reviewAfterAttempt.current = submittedClients.current;
        setRefreshing(true);
        const failures = (updated.result ?? []).filter((entry) => entry.error);
        setErrors(
          updated.error
            ? [{ text: updated.error }]
            : failures.map((entry) => ({
                id: entry.clientId,
                text: `${entry.clientId} — ${entry.error}`,
              })),
        );
        const migrated = (updated.result ?? []).reduce(
          (count, result) => count + result.tagsMigrated,
          0,
        );
        if (migrated > 0) {
          push(
            `Migrated ${migrated} torrent ${migrated === 1 ? "tag" : "tags"}.`,
            "success",
          );
        }
      } catch (error) {
        if (!active) return;
        if (error instanceof Error && error.message.startsWith("404")) {
          reviewAfterAttempt.current = submittedClients.current;
          setRefreshing(true);
          setErrors([
            {
              text: "The migration status expired. Review the current tags and retry.",
            },
          ]);
          setJob(null);
        } else {
          timer = window.setTimeout(poll, 1500);
        }
      }
    };
    timer = window.setTimeout(poll, 750);
    return () => {
      active = false;
      window.clearTimeout(timer);
    };
  }, [jobId, activeJob, push]);

  const shown = clients.filter(({ clientId }) => {
    const id = clientId;
    return selectedClient === null ? !isDismissed(id) : selectedClient === id;
  });
  const targets = shown.filter(
    (client) => !unavailable.includes(client.clientId),
  );
  const inventoryError = inventoryFailed
    ? "Could not refresh the legacy tags. Refresh the list to retry."
    : unavailable.some((id) =>
          selectedClient === null ? !isDismissed(id) : selectedClient === id,
        )
      ? "Some torrent clients could not be checked. Refresh to check them again."
      : null;

  function openClient(id: string) {
    const canonical = findConfigIdentity(
      [
        ...new Set([
          ...clients.map(({ clientId }) => clientId),
          ...unavailable,
        ]),
      ],
      id,
    );
    if (canonical === undefined) return;
    setSelectedClient(canonical);
    setClosed(false);
  }

  function close() {
    setClosed(true);
  }

  function keep() {
    const saved = [
      ...new Set([...dismissed, ...shown.map((client) => client.clientId)]),
    ];
    setDismissed(saved);
    setSelectedClient(null);
    setErrors([]);
    try {
      localStorage.setItem(dismissalKey, JSON.stringify(saved));
    } catch {
      // The dismissal still applies while this WebUI is open.
    }
  }

  async function migrate() {
    if (
      submitting.current ||
      activeJob ||
      refreshing ||
      inventoryFailed ||
      targets.length === 0
    )
      return;
    submitting.current = true;
    submittedClients.current = targets.map((client) => client.clientId);
    setBusy(true);
    setErrors([]);
    try {
      setJob(await migrateTorrentTags(targets));
    } catch (error) {
      reviewAfterAttempt.current = submittedClients.current;
      setRefreshing(true);
      setErrors([
        {
          text:
            error instanceof Error
              ? error.message
              : "Migration failed. Try again.",
        },
      ]);
    } finally {
      submitting.current = false;
      setBusy(false);
    }
  }

  const visibleErrors = errors
    .filter(
      ({ id }) =>
        id === undefined ||
        (selectedClient === null ? !isDismissed(id) : selectedClient === id),
    )
    .map(({ text }) => text);
  const retry =
    !activeJob &&
    targets.some(
      (client) =>
        submittedClients.current?.includes(client.clientId) ??
        job?.state === "completed",
    );

  return {
    clients,
    shown,
    targets,
    openClient,
    close,
    keep,
    migrate,
    refresh,
    closed,
    busy,
    refreshing,
    inventoryError,
    inventoryFailed,
    activeJob,
    errors: visibleErrors,
    retry,
    jobState: job?.state,
    showDialog:
      shown.length > 0 || busy || activeJob || visibleErrors.length > 0,
    openProgress: () => setClosed(false),
  };
}

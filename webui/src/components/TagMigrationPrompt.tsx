import { useCallback, useEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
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
import { ConfirmDialog } from "./ConfirmDialog";

type Job = BackgroundOperation<TagMigrationResult[]>;
const clientKey = (id: string) => id.toLowerCase();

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
    () => `torrentarr:dismissedTagMigrationClients:${getUrlBase()}`,
  );
  const [dismissed, setDismissed] = useState(() =>
    loadDismissedClients(dismissalKey),
  );
  const submitting = useRef(false);
  const submittedClients = useRef<string[] | null>(null);
  const reviewAfterAttempt = useRef<string[] | null | undefined>(undefined);
  const jobId = job?.id;
  const activeJob = job?.state === "queued" || job?.state === "running";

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
        const unavailableIds = status.unavailableClients.map(clientKey);
        setClients((previous) => [
          ...status.clients,
          ...previous.filter((client) =>
            unavailableIds.includes(clientKey(client.clientId)),
          ),
        ]);
        setUnavailable(unavailableIds);
        setSelectedClient((id) =>
          id !== null &&
          !unavailableIds.includes(id) &&
          !status.clients.some((client) => clientKey(client.clientId) === id)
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
            !dismissed.includes(id) && (review === null || review.includes(id));
          if (
            status.clients.some(({ clientId }) =>
              shouldReview(clientKey(clientId)),
            )
          ) {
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
  }, [connectionKey, busy, activeJob, dismissed, refreshVersion, push]);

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
                id: clientKey(entry.clientId),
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
    const id = clientKey(clientId);
    return selectedClient === null
      ? !dismissed.includes(id)
      : selectedClient === id;
  });
  const targets = shown.filter(
    (client) => !unavailable.includes(clientKey(client.clientId)),
  );
  const inventoryError = inventoryFailed
    ? "Could not refresh the legacy tags. Refresh the list to retry."
    : unavailable.some((id) =>
          selectedClient === null
            ? !dismissed.includes(id)
            : selectedClient === id,
        )
      ? "Some torrent clients could not be checked. Refresh to check them again."
      : null;

  function openClient(id: string) {
    setSelectedClient(clientKey(id));
    setClosed(false);
  }

  function close() {
    setClosed(true);
  }

  function keep() {
    const saved = [
      ...new Set([
        ...dismissed,
        ...shown.map((client) => clientKey(client.clientId)),
      ]),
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
    submittedClients.current = targets.map((client) =>
      clientKey(client.clientId),
    );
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
        (selectedClient === null
          ? !dismissed.includes(id)
          : selectedClient === id),
    )
    .map(({ text }) => text);
  const retry =
    !activeJob &&
    targets.some(
      (client) =>
        submittedClients.current?.includes(clientKey(client.clientId)) ??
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

export function TagMigrationPrompt({
  migration,
  visible,
}: {
  migration: ReturnType<typeof useTagMigration>;
  visible: boolean;
}) {
  const {
    activeJob,
    busy,
    refreshing,
    inventoryError,
    inventoryFailed,
    jobState,
    retry,
    shown,
    targets,
    errors,
    closed,
    showDialog,
    openProgress,
    migrate,
    refresh,
    close,
    keep,
  } = migration;

  if ((!visible && !busy) || !showDialog) return null;
  if (closed) {
    return activeJob ? (
      <button type="button" className="btn small ghost" onClick={openProgress}>
        View tag migration progress
      </button>
    ) : null;
  }

  const progress =
    jobState === "queued" ? "Migration queued" : "Migrating tags…";
  const canKeep = !activeJob && !refreshing && shown.length > 0;
  return createPortal(
    <ConfirmDialog
      title="Migrate qBitrr torrent tags?"
      message={
        <>
          <p>
            Torrentarr will copy the tags and their torrent assignments on these
            clients, verify the copies, and then delete the old tags. Pause
            qBitrr and other tools that edit these tags during migration.
          </p>
          {activeJob && <p role="status">{progress}</p>}
          {refreshing && !activeJob && (
            <p role="status">Checking remaining tags…</p>
          )}
          {shown.length > 0 && (
            <ul>
              {shown.map(({ clientId, legacyTags }) => (
                <li key={clientId}>
                  <details>
                    <summary>
                      {clientId} · {legacyTags.length}{" "}
                      {legacyTags.length === 1 ? "tag" : "tags"}
                    </summary>
                    <ul>
                      {legacyTags.map((tag) => (
                        <li key={tag}>{tag}</li>
                      ))}
                    </ul>
                  </details>
                </li>
              ))}
            </ul>
          )}
          {(errors.length > 0 || inventoryError) && (
            <div role="alert">
              {errors.map((error) => (
                <p key={error}>{error}</p>
              ))}
              {inventoryError && <p>{inventoryError}</p>}
            </div>
          )}
          {inventoryError && !activeJob && (
            <button
              type="button"
              className="btn small ghost"
              onClick={refresh}
              disabled={refreshing}
            >
              Refresh tags
            </button>
          )}
        </>
      }
      confirmLabel={
        busy
          ? "Starting…"
          : activeJob
            ? progress
            : errors.length || retry
              ? "Retry migration"
              : "Migrate tags"
      }
      cancelLabel={canKeep ? "Keep legacy tags" : "Close"}
      onConfirm={() => void migrate()}
      onCancel={canKeep ? keep : close}
      onDismiss={close}
      busy={busy}
      confirmDisabled={
        activeJob || refreshing || inventoryFailed || targets.length === 0
      }
    />,
    document.body,
  );
}

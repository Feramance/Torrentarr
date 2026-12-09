import { useEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import {
  getTagMigrationJob,
  getTagMigrationStatus,
  migrateTorrentTags,
  type BackgroundOperation,
  type TagMigrationClient,
  type TagMigrationResult,
} from "../api/client";
import { useToast } from "../context/ToastContext";
import { ConfirmDialog } from "./ConfirmDialog";

const dismissalKey = "torrentarr:tagMigrationDismissed";
type Job = BackgroundOperation<TagMigrationResult[]>;

export function TagMigrationPrompt({
  connectionKey,
  visible,
}: {
  connectionKey: string | undefined;
  visible: boolean;
}) {
  const { push } = useToast();
  const [clients, setClients] = useState<TagMigrationClient[]>([]);
  const [errors, setErrors] = useState<string[]>([]);
  const [job, setJob] = useState<Job | null>(null);
  const [closed, setClosed] = useState(false);
  const [busy, setBusy] = useState(false);
  const submitting = useRef(false);
  const [dismissed, setDismissed] = useState(() => {
    try {
      return sessionStorage.getItem(dismissalKey) === "true";
    } catch {
      return false;
    }
  });
  const activeJob = job?.state === "queued" || job?.state === "running";

  useEffect(() => {
    if (connectionKey === undefined || busy || activeJob || dismissed) return;
    let active = true;
    void getTagMigrationStatus()
      .then((status) => {
        if (!active) return;
        setClients(status.clients);
        if (status.job?.state === "queued" || status.job?.state === "running")
          setJob(status.job);
      })
      .catch(() => {
        // A later connection refresh can detect tags after a transient failure.
      });
    return () => {
      active = false;
    };
  }, [connectionKey, busy, activeJob, dismissed]);

  useEffect(() => {
    if (!job || !activeJob) return;
    let active = true;
    let timer: number;
    const poll = async () => {
      try {
        const updated = await getTagMigrationJob(job.id);
        if (!active) return;
        if (updated.state === "queued" || updated.state === "running") {
          setJob(updated);
          if (updated.state === job.state) timer = window.setTimeout(poll, 750);
          return;
        }
        const failures = (updated.result ?? []).filter((entry) => entry.error);
        setErrors(
          updated.error
            ? [updated.error]
            : failures.map((entry) => `${entry.clientId} — ${entry.error}`),
        );
        setClients((current) =>
          current.filter(
            (client) =>
              updated.error ||
              failures.some((entry) => entry.clientId === client.clientId),
          ),
        );
        setJob(updated);
        const migrated = (updated.result ?? []).reduce(
          (count, result) => count + result.tagsMigrated,
          0,
        );
        if (migrated > 0)
          push(
            `Migrated ${migrated} torrent ${migrated === 1 ? "tag" : "tags"}.`,
            "success",
          );
      } catch (error) {
        if (!active) return;
        if (error instanceof Error && error.message.startsWith("404")) {
          setErrors([
            "The migration status expired. Review the current tags and retry.",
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
  }, [job?.id, job?.state, activeJob, push]);

  const dismiss = () => {
    if (activeJob || errors.length) {
      setClosed(true);
      return;
    }
    setDismissed(true);
    try {
      sessionStorage.setItem(dismissalKey, "true");
    } catch {
      // The prompt stays dismissed for this mounted session.
    }
  };

  const migrate = async () => {
    if (submitting.current || activeJob || clients.length === 0) return;
    submitting.current = true;
    setBusy(true);
    setErrors([]);
    try {
      setJob(await migrateTorrentTags(clients));
    } catch (error) {
      setErrors([
        error instanceof Error ? error.message : "Migration failed. Try again.",
      ]);
    } finally {
      submitting.current = false;
      setBusy(false);
    }
  };

  if (
    dismissed ||
    (!visible && !busy) ||
    (!clients.length && !errors.length && !busy && !activeJob)
  )
    return null;
  if (closed)
    return (
      <button className="btn small ghost" onClick={() => setClosed(false)}>
        {activeJob ? "View tag migration progress" : "Review tag migration"}
      </button>
    );

  const progress =
    job?.state === "queued" ? "Migration queued" : "Migrating tags…";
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
          {clients.length > 0 && (
            <ul>
              {clients.map(({ clientId, legacyTags }) => (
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
          {errors.length > 0 && (
            <div role="alert">
              {errors.map((error) => (
                <p key={error}>{error}</p>
              ))}
            </div>
          )}
        </>
      }
      confirmLabel={
        busy
          ? "Starting…"
          : activeJob
            ? progress
            : errors.length
              ? "Retry migration"
              : "Migrate tags"
      }
      cancelLabel={activeJob || errors.length ? "Close" : "Keep legacy tags"}
      onConfirm={() => void migrate()}
      onCancel={dismiss}
      busy={busy}
      confirmDisabled={activeJob || clients.length === 0}
    />,
    document.body,
  );
}

import { useEffect, useRef, useState } from "react";
import {
  getTagMigrationStatus,
  migrateTorrentTags,
  type TagMigrationClient,
} from "../api/client";
import { useToast } from "../context/ToastContext";
import { ConfirmDialog } from "./ConfirmDialog";

const dismissalKey = "torrentarr:tagMigrationDismissed";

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
  const [busy, setBusy] = useState(false);
  const submitting = useRef(false);
  const [dismissed, setDismissed] = useState(() => {
    try {
      return sessionStorage.getItem(dismissalKey) === "true";
    } catch {
      return false;
    }
  });

  useEffect(() => {
    if (connectionKey === undefined || busy || dismissed) return;
    let active = true;
    void getTagMigrationStatus()
      .then((status) => {
        if (active) setClients(status.clients);
      })
      .catch(() => {
        // A later connection refresh can detect tags after a transient failure.
      });
    return () => {
      active = false;
    };
  }, [connectionKey, busy, dismissed]);

  const dismiss = () => {
    setDismissed(true);
    try {
      sessionStorage.setItem(dismissalKey, "true");
    } catch {
      // The prompt stays dismissed for this mounted session.
    }
  };

  const migrate = async () => {
    if (submitting.current || clients.length === 0) return;
    submitting.current = true;
    setBusy(true);
    setErrors([]);
    try {
      const results = await migrateTorrentTags(clients);
      const failures = results.filter((result) => result.error);
      setClients(
        clients.filter((client) =>
          failures.some((failure) => failure.clientId === client.clientId),
        ),
      );
      setErrors(
        failures.map((result) => `${result.clientId} — ${result.error}`),
      );
      const migrated = results.reduce(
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
    (!clients.length && !errors.length && !busy)
  )
    return null;

  return (
    <ConfirmDialog
      title="Migrate qBitrr torrent tags?"
      message={
        <>
          <p>
            Torrentarr will copy the tags and their torrent assignments on these
            clients, verify the copies, and then delete the old tags. Pause
            qBitrr and other tools that edit these tags during migration.
          </p>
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
        busy ? "Migrating…" : errors.length ? "Retry migration" : "Migrate tags"
      }
      cancelLabel={errors.length ? "Close" : "Keep legacy tags"}
      onConfirm={() => void migrate()}
      onCancel={dismiss}
      busy={busy}
      confirmDisabled={clients.length === 0}
    />
  );
}

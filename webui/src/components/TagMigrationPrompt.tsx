import { createPortal } from "react-dom";
import type { useTagMigration } from "../hooks/useTagMigration";
import { ConfirmDialog } from "./ConfirmDialog";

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

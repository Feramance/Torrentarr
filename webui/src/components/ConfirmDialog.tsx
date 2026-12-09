import { useEffect, useId, useRef, type JSX, type ReactNode } from "react";
import { IconImage } from "./IconImage";
import CloseIcon from "../icons/close.svg";

interface ConfirmDialogProps {
  title: string;
  message: ReactNode;
  busy?: boolean;
  confirmDisabled?: boolean;
  confirmLabel?: string;
  cancelLabel?: string;
  onConfirm: () => void;
  onCancel: () => void;
  onDismiss?: () => void;
  danger?: boolean;
}

export function ConfirmDialog({
  title,
  message,
  busy = false,
  confirmDisabled = false,
  confirmLabel = "Confirm",
  cancelLabel = "Cancel",
  onConfirm,
  onCancel,
  onDismiss = onCancel,
  danger = false,
}: ConfirmDialogProps): JSX.Element {
  const titleId = useId();
  const dialog = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const previous = document.activeElement as HTMLElement | null;
    dialog.current?.querySelector<HTMLButtonElement>("button")?.focus();
    return () => previous?.focus();
  }, []);
  return (
    <div className="modal-backdrop">
      <div
        className="modal"
        ref={dialog}
        role="dialog"
        onKeyDown={(event) => {
          if (event.key === "Escape") {
            event.preventDefault();
            if (!busy) onDismiss();
          }
          if (event.key !== "Tab") return;
          const buttons = dialog.current?.querySelectorAll<HTMLButtonElement>(
            "button:not(:disabled)",
          );
          if (!buttons?.length) return;
          const first = buttons[0],
            last = buttons[buttons.length - 1];
          if (event.shiftKey && document.activeElement === first) {
            event.preventDefault();
            last.focus();
          } else if (!event.shiftKey && document.activeElement === last) {
            event.preventDefault();
            first.focus();
          }
        }}
        aria-modal="true"
        aria-labelledby={titleId}
        aria-busy={busy}
        style={{ maxWidth: "500px" }}
        onClick={(e) => e.stopPropagation()}
      >
        <div className="modal-header">
          <h2 id={titleId}>{title}</h2>
          <button
            className="btn ghost"
            onClick={onDismiss}
            disabled={busy}
            aria-label="Close"
          >
            <IconImage src={CloseIcon} />
          </button>
        </div>
        <div className="modal-body">
          {typeof message === "string" ? (
            <p style={{ margin: 0, lineHeight: 1.6 }}>{message}</p>
          ) : (
            message
          )}
        </div>
        <div className="modal-footer">
          <button className="btn ghost" onClick={onCancel} disabled={busy}>
            {cancelLabel}
          </button>
          <button
            className={`btn ${danger ? "danger" : "primary"}`}
            onClick={onConfirm}
            disabled={busy || confirmDisabled}
          >
            {confirmLabel}
          </button>
        </div>
      </div>
    </div>
  );
}

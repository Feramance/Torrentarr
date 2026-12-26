import type { MouseEventHandler, ReactNode } from "react";

export function SettingsCardStatus({
  label,
  tone,
}: {
  label: string;
  tone: "ok" | "bad" | "partial" | "neutral";
}) {
  return (
    <span className={`settings-card-status process-status--${tone}`}>
      <span className="process-status__dot" aria-hidden="true" />
      {label}
    </span>
  );
}

export function ConfigOverviewCard({
  name,
  subtitle,
  status,
  enabled,
  dirty,
  active,
  editLabel,
  editDisabled,
  onEdit,
  facts,
  additionalActions,
}: {
  name: string;
  subtitle?: string;
  status?: ReactNode;
  enabled?: boolean;
  dirty?: boolean;
  active: boolean;
  editLabel?: string;
  editDisabled?: boolean;
  onEdit: MouseEventHandler<HTMLButtonElement>;
  additionalActions?: ReactNode;
  facts: [label: string, value: ReactNode][];
}) {
  const edit = (
    <button
      type="button"
      className="btn small ghost"
      aria-label={editLabel ?? `Edit ${name}`}
      aria-pressed={active}
      aria-haspopup="dialog"
      disabled={editDisabled}
      onClick={onEdit}
    >
      Edit
    </button>
  );
  return (
    <article
      className={`config-overview-card${active ? " active" : ""}`}
      aria-label={name}
    >
      <header className="config-overview-card__header">
        <h3>{name}</h3>
        <div className="config-overview-card__meta">
          {subtitle && <span>{subtitle}</span>}
          {enabled !== undefined && (
            <span className={enabled ? "config-overview-enabled" : undefined}>
              {enabled ? "Enabled" : "Disabled"}
            </span>
          )}
          {dirty && <span className="config-overview-dirty">Unsaved</span>}
          {status}
        </div>
      </header>
      {additionalActions ? (
        <div className="config-overview-card__actions">
          {edit}
          {additionalActions}
        </div>
      ) : (
        edit
      )}
      <dl>
        {facts.map(([label, value]) => (
          <div key={label}>
            <dt>{label}</dt>
            <dd>{value}</dd>
          </div>
        ))}
      </dl>
    </article>
  );
}

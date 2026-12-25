import { useRef, useState } from "react";
import ReactMarkdown from "react-markdown";
import type { ConfigDocument } from "../../api/types";
import { getTrackerSummary } from "../../config/torrentHandlingSummary";
import { ShellDialog } from "../../components/ShellDialog";
import { ConfigFieldsLock, FieldGroup } from "./configFieldComponents";
import { getSchemaDefaults, completionModeLabel } from "./configFields";
import {
  createDefaultTrackerEntry,
  focusFirstValidationError,
  parseFieldValue,
  setValue,
} from "./configDocumentUtils";
import {
  trackerRemovalLabel,
  trackerRuleFields,
  trackerScope,
} from "./trackerRuleFields";
import { ConfigOverviewCard } from "./ConfigOverviewCard";
import { configOverviewUrl } from "./configOverviewAddress";
import { produce } from "immer";
import { ConfigFieldSearch } from "./ConfigFieldSearch";
import type { FieldDefinition, ValidationError } from "./configTypes";

export function TrackerSettings({
  rules,
  clientIds,
  integrationIds,
  onSave,
  onOpen,
  saveError,
  saving,
}: {
  rules: ConfigDocument[];
  clientIds: string[];
  integrationIds: string[];
  onSave: (
    rules: ConfigDocument[],
    onValidationError: (error: ValidationError) => void,
  ) => Promise<boolean>;
  onOpen: () => void;
  saveError: string;
  saving: boolean;
}) {
  const [selection, setSelection] = useState<{
    index: number;
    rule: ConfigDocument;
  }>();
  const [assignment, setAssignment] = useState<{
    key: "ClientIds" | "ArrInstances";
    ClientIds: string[];
    ArrInstances: string[];
  } | null>(null);
  const [fieldSearch, setFieldSearch] = useState("");
  const [confirmRemove, setConfirmRemove] = useState(false);
  const addButton = useRef<HTMLButtonElement>(null);
  const index = selection?.index ?? -1;
  const rule = selection?.rule;
  const { key, ids } = trackerScope(rule ?? {});
  const scopeLabel =
    key === "ClientIds" ? "Torrent clients" : "Arr integrations";

  const select = (index: number) => {
    if (saving) return;
    onOpen();
    setFieldSearch("");
    setSelection({
      index,
      rule: structuredClone(
        rules[index] ?? { ...createDefaultTrackerEntry(), ClientIds: [] },
      ),
    });
  };

  const close = () => {
    setAssignment(null);
    setConfirmRemove(false);
    setSelection(undefined);
  };

  const changeField = (
    path: string[],
    definition: FieldDefinition,
    value: unknown,
  ) => {
    if (saving) return;
    setSelection(
      (selected) =>
        selected &&
        produce(selected, (draft) => {
          setValue(draft.rule, path, parseFieldValue(definition, value));
        }),
    );
  };

  const replaceScope = (scope: "ClientIds" | "ArrInstances", ids: string[]) => {
    if (saving) return;
    setSelection(
      (selected) =>
        selected &&
        produce(selected, (draft) => {
          draft.rule[scope] = ids;
          delete draft.rule[
            scope === "ClientIds" ? "ArrInstances" : "ClientIds"
          ];
        }),
    );
  };

  const save = async (remove = false) => {
    if (!rule || saving) return;
    const updated = [...rules];
    if (remove) updated.splice(index, 1);
    else updated.splice(index, 1, rule);
    const saved = await onSave(updated, (error) => {
      setFieldSearch("");
      window.requestAnimationFrame(() => focusFirstValidationError([error]));
    });
    if (saved) {
      close();
      if (remove)
        window.requestAnimationFrame(() => addButton.current?.focus());
    }
  };

  return (
    <section className="config-workspace__layout" aria-label="Tracker rules">
      <div className="page-toolbar settings-add-toolbar">
        <button
          ref={addButton}
          className="btn primary"
          type="button"
          aria-haspopup="dialog"
          disabled={saving}
          onClick={() => select(rules.length)}
        >
          Add tracker
        </button>
      </div>
      <div>
        <div
          className="config-overview-grid"
          aria-label="Configured trackers"
          role="group"
        >
          {rules.length === 0 && (
            <p className="config-overview-empty hint">
              No tracker rules configured.
            </p>
          )}
          {rules.map((item, position) => {
            const name = String(item.Name || `Tracker ${position + 1}`);
            const scope = trackerScope(item);
            const protection = item.Protection as ConfigDocument | undefined;
            const facts: [string, string][] = [
              [
                scope.key === "ClientIds"
                  ? "Torrent clients"
                  : "Arr integrations",
                scope.ids.join(", ") || "None selected",
              ],
            ];
            if (protection) {
              facts.push([
                "Completed clearance",
                protection.Enabled === false
                  ? "Disabled"
                  : protection.CompletionMode
                    ? completionModeLabel(String(protection.CompletionMode))
                    : "Inherited",
              ]);
            }

            facts.push([
              "Torrent removal",
              trackerRemovalLabel(item.RemoveTorrent),
            ]);
            return (
              <ConfigOverviewCard
                key={position}
                name={name}
                subtitle={
                  configOverviewUrl(item.Uri ?? item.URI)?.hostname ??
                  "Tracker address not configured"
                }
                active={index === position}
                onEdit={() => select(position)}
                facts={facts}
              />
            );
          })}
        </div>
      </div>
      {rule && (
        <ShellDialog
          title={
            index === rules.length
              ? "Add tracker rule"
              : `Edit ${String(rule.Name || `Tracker ${index + 1}`)}`
          }
          className="tracker-editor-dialog"
          onClose={close}
          dismissOnOutside={false}
          busy={saving}
        >
          <div className="modal-body stack">
            <ConfigFieldsLock disabled={saving}>
              <label className="field config-field-search">
                Find a setting
                <input
                  type="search"
                  value={fieldSearch}
                  onChange={(event) => setFieldSearch(event.target.value)}
                />
              </label>
              <ReactMarkdown>{getTrackerSummary(rule)}</ReactMarkdown>
              <div
                className="tracker-assignments"
                data-field-path={`Trackers.${index}.${key}`}
              >
                <div>
                  <strong>{scopeLabel}</strong>
                  <div>{ids.join(", ") || "None selected"}</div>
                </div>
                <button
                  type="button"
                  className="btn"
                  aria-haspopup="dialog"
                  onClick={() =>
                    setAssignment({
                      key,
                      ClientIds: key === "ClientIds" ? ids : [],
                      ArrInstances: key === "ArrInstances" ? ids : [],
                    })
                  }
                >
                  Edit assignments
                </button>
              </div>
              {assignment && (
                <ShellDialog
                  title="Tracker assignments"
                  className="tracker-assignment-dialog"
                  onClose={() => setAssignment(null)}
                >
                  <div
                    role="group"
                    aria-label="Assignment scope"
                    className="tracker-assignment-scopes"
                  >
                    {(["ClientIds", "ArrInstances"] as const).map((scope) => (
                      <button
                        key={scope}
                        className={`btn${assignment.key === scope ? " primary" : ""}`}
                        type="button"
                        aria-pressed={assignment.key === scope}
                        onClick={() =>
                          setAssignment({ ...assignment, key: scope })
                        }
                      >
                        {scope === "ClientIds"
                          ? "Torrent clients"
                          : "Arr integrations"}
                      </button>
                    ))}
                  </div>
                  {assignment.key === "ArrInstances" && (
                    <p className="hint">
                      Each integration uses its own torrent-client scope.
                    </p>
                  )}
                  <fieldset
                    className="tracker-scope-options"
                    aria-label="Instances"
                  >
                    {(assignment.key === "ClientIds"
                      ? clientIds
                      : integrationIds
                    ).map((id) => {
                      const scope = assignment.key;
                      const selected = assignment[scope].some(
                        (value) => value.toLowerCase() === id.toLowerCase(),
                      );
                      return (
                        <label key={id}>
                          <input
                            type="checkbox"
                            checked={selected}
                            onChange={() =>
                              setAssignment({
                                ...assignment,
                                [scope]: selected
                                  ? assignment[scope].filter(
                                      (value) =>
                                        value.toLowerCase() !==
                                        id.toLowerCase(),
                                    )
                                  : [...assignment[scope], id],
                              })
                            }
                          />
                          {id}
                        </label>
                      );
                    })}
                    {(assignment.key === "ClientIds"
                      ? clientIds
                      : integrationIds
                    ).length === 0 && (
                      <p className="hint">No instances configured.</p>
                    )}
                  </fieldset>
                  <div className="config-actions">
                    <button
                      className="btn"
                      type="button"
                      onClick={() => setAssignment(null)}
                    >
                      Cancel
                    </button>
                    <button
                      className="btn primary"
                      type="button"
                      disabled={assignment[assignment.key].length === 0}
                      onClick={() => {
                        replaceScope(
                          assignment.key,
                          assignment[assignment.key],
                        );
                        setAssignment(null);
                      }}
                    >
                      Apply
                    </button>
                  </div>
                </ShellDialog>
              )}
              <label className="tracker-protection-toggle">
                <input
                  type="checkbox"
                  checked={Boolean(rule.Protection)}
                  onChange={(event) =>
                    changeField(
                      ["Protection"],
                      {} as FieldDefinition,
                      event.target.checked
                        ? getSchemaDefaults("TrackerProtection")
                        : null,
                    )
                  }
                />
                Override inherited protection
              </label>
              <ConfigFieldSearch.Provider value={fieldSearch}>
                <FieldGroup
                  title={null}
                  fields={trackerRuleFields(rule)}
                  state={rule}
                  basePath={[]}
                  sectionKey={`Trackers.${index}`}
                  onChange={changeField}
                />
              </ConfigFieldSearch.Provider>
              {saveError && (
                <p
                  className="settings-notice settings-notice--error"
                  role="alert"
                >
                  {saveError}
                </p>
              )}
            </ConfigFieldsLock>
          </div>
          <div className="modal-footer">
            {index < rules.length && (
              <button
                type="button"
                className="btn danger"
                onClick={() => setConfirmRemove(true)}
                disabled={saving}
              >
                Delete
              </button>
            )}
            <button
              type="button"
              className="btn ghost"
              onClick={close}
              disabled={saving}
            >
              Cancel
            </button>
            <button
              type="button"
              className="btn primary"
              onClick={() => void save()}
              disabled={saving}
            >
              {saving ? "Saving…" : "Save"}
            </button>
          </div>
          {confirmRemove && (
            <ShellDialog
              title="Delete tracker rule?"
              onClose={() => setConfirmRemove(false)}
              dismissOnOutside={false}
            >
              <p>This will remove the tracker rule from the configuration.</p>
              <div className="modal-footer">
                <button
                  type="button"
                  className="btn ghost"
                  onClick={() => setConfirmRemove(false)}
                >
                  Cancel
                </button>
                <button
                  type="button"
                  className="btn danger"
                  onClick={() => {
                    setConfirmRemove(false);
                    void save(true);
                  }}
                >
                  Delete tracker rule
                </button>
              </div>
            </ShellDialog>
          )}
        </ShellDialog>
      )}
    </section>
  );
}

import { FailedTorrentDestinations } from "./FailedTorrentDestinations";
import { useContext } from "react";
import { ConfigFieldSearch } from "./ConfigFieldSearch";
import { SharedFileFilterPreview } from "../../components/SharedFileFilterPreview";
import { ConfigCollectionEditor } from "./ConfigCollectionEditor";
import React, {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type JSX,
} from "react";
import ReactMarkdown from "react-markdown";
import Select from "react-select";
import { getToken } from "../../api/client";
import type { ConfigDocument } from "../../api/types";
import {
  DURATION_UNITS,
  durationDisplayToValue,
  parseDurationDisplay,
  type DurationUnit,
} from "../../config/durationUtils";
import { getSelectStyles } from "../../config/reactSelectTheme";
import { getTooltip } from "../../config/tooltips";
import { getArrTorrentHandlingSummary } from "../../config/torrentHandlingSummary";
import { IconImage } from "../../components/IconImage";
import { TagInput } from "../../components/TagInput";
import { useWebUI } from "../../context/WebUIContext";
import {
  applyTheme,
  isDarkTheme,
  SAVED_THEME,
  themeFromValue,
} from "../../utils/theme";
import AddIcon from "../../icons/plus.svg";
import DeleteIcon from "../../icons/trash.svg";
import RefreshIcon from "../../icons/refresh-arrow.svg";
import VisibilityIcon from "../../icons/visibility.svg";
import { extractTooltipSummary, completionModeLabel } from "./configFields";
import {
  fieldErrorDataPath,
  findFieldErrorMessage,
  getValue,
} from "./configDocumentUtils";
import {
  QBIT_SECTION_REGEX,
  REDACTED_PLACEHOLDER,
  type FieldDefinition,
  type ValidationError,
} from "./configTypes";

function FieldErrorText({ message }: { message?: string }): JSX.Element | null {
  if (!message) {
    return null;
  }
  return (
    <div className="field-error" role="alert">
      {message}
    </div>
  );
}

function renderReloadHint(field: FieldDefinition): JSX.Element | null {
  if (field.requiresRestart) {
    return (
      <div className="field-hint">
        Requires restart: {field.restartComponent ?? "Torrentarr"}
      </div>
    );
  }
  return null;
}

export interface FieldGroupProps {
  children?: React.ReactNode;
  description?: string;
  title: string | null;
  fields: FieldDefinition[];
  state: ConfigDocument | ConfigDocument[keyof ConfigDocument] | null;
  basePath: string[];
  onChange: (path: string[], def: FieldDefinition, value: unknown) => void;
  onRenameSection?: (oldName: string, newName: string) => void;
  qualityProfiles?: Array<{ id: number; name: string }>;
  sectionKey?: string;
  /** Full-path validation errors for the open config section/modal. */
  validationErrors?: ValidationError[];
}

/** Regex for valid in-progress numeric input: empty, "-", or a valid number string */
const NUMERIC_INPUT_RE = /^-?\d*\.?\d*$/;

export function NumberInput({
  label,
  id,
  invalid,
  value,
  onChange,
  placeholder,
}: {
  label?: string;
  id?: string;
  invalid?: boolean;
  value: unknown;
  onChange: (v: string) => void;
  placeholder?: string;
}): JSX.Element {
  const n = Number(value);
  const externalStr =
    value == null || value === "" ? "" : Number.isFinite(n) ? String(n) : "0";
  const [localValue, setLocalValue] = useState(externalStr);
  const isEditing = useRef(false);

  useEffect(() => {
    if (!isEditing.current) {
      queueMicrotask(() => setLocalValue(externalStr));
    }
  }, [externalStr]);

  return (
    <input
      aria-label={label}
      id={id}
      aria-invalid={invalid || undefined}
      type="text"
      inputMode="decimal"
      value={localValue}
      onFocus={() => {
        isEditing.current = true;
      }}
      onBlur={() => {
        isEditing.current = false;
        setLocalValue(externalStr);
      }}
      onChange={(e) => {
        const raw = e.target.value;
        // Only allow numeric characters, optional leading minus, optional decimal
        if (raw !== "" && !NUMERIC_INPUT_RE.test(raw)) return;
        setLocalValue(raw);
        onChange(raw);
      }}
      placeholder={placeholder}
    />
  );
}

export function DurationInput({
  label,
  value,
  onChange,
  placeholder,
  nativeUnit = "seconds",
  allowNegative = false,
  nullable = false,
}: {
  label?: string;
  value: unknown;
  onChange: (v: string | number | null) => void;
  placeholder?: string;
  nativeUnit?: "seconds" | "minutes";
  allowNegative?: boolean;
  nullable?: boolean;
}): JSX.Element {
  const fallback = allowNegative ? -1 : 0;
  const display = parseDurationDisplay(value, nativeUnit, fallback);
  const [num, setNum] = useState(display.number);
  const emptyUnit = nativeUnit === "minutes" ? "m" : "s";
  const [unit, setUnit] = useState<DurationUnit>(
    nullable && value == null ? emptyUnit : display.unit,
  );
  const [rawInput, setRawInput] = useState<string | null>(null);
  const isEditing = useRef(false);
  const unitDirty = useRef(false);

  useEffect(() => {
    if (!isEditing.current) {
      const d = parseDurationDisplay(value, nativeUnit, fallback);
      queueMicrotask(() => {
        setNum(d.number);
        if (!unitDirty.current) {
          setUnit(nullable && value == null ? emptyUnit : d.unit);
        }
      });
    }
  }, [value, nativeUnit, fallback, nullable, emptyUnit]);

  const handleNumChange = (raw: string) => {
    if (raw !== "" && !NUMERIC_INPUT_RE.test(raw)) return;
    setRawInput(raw);
    if (raw === "" && nullable) {
      onChange(null);
      return;
    }
    if (raw === "" || raw === "-") return;
    const n = Number(raw);
    if (!Number.isFinite(n)) return;
    setNum(n);
    unitDirty.current = false;
    const out = durationDisplayToValue(n, unit, nativeUnit, allowNegative);
    onChange(out);
  };

  const handleUnitChange = (newUnit: DurationUnit) => {
    setUnit(newUnit);
    unitDirty.current = true;
    if (
      rawInput === "" ||
      rawInput === "-" ||
      (nullable && value == null && rawInput == null)
    ) {
      return;
    }
    const effectiveNum = rawInput !== null ? Number(rawInput) : num;
    if (!Number.isFinite(effectiveNum)) {
      return;
    }
    setNum(effectiveNum);
    unitDirty.current = false;
    const out = durationDisplayToValue(
      effectiveNum,
      newUnit,
      nativeUnit,
      allowNegative,
    );
    onChange(out);
  };

  const handleFocus = () => {
    isEditing.current = true;
    unitDirty.current = false;
    setRawInput(
      (nullable && value == null) || (num === -1 && allowNegative)
        ? ""
        : String(num),
    );
  };

  const handleBlur = () => {
    isEditing.current = false;
    const pendingRaw = rawInput;
    setRawInput(null);

    if (pendingRaw === "" && nullable) {
      onChange(null);
      return;
    }

    if (pendingRaw === "" && allowNegative) {
      unitDirty.current = false;
      setNum(-1);
      onChange(-1);
      return;
    }

    if (pendingRaw === "" || pendingRaw === "-") {
      const d = parseDurationDisplay(value, nativeUnit, fallback);
      setNum(d.number);
      if (!unitDirty.current) {
        setUnit(d.unit);
      }
      unitDirty.current = false;
      return;
    }

    unitDirty.current = false;
    const d = parseDurationDisplay(value, nativeUnit, fallback);
    setNum(d.number);
    setUnit(d.unit);
  };

  const handleSetDisabled = () => {
    if (!allowNegative) return;
    isEditing.current = false;
    unitDirty.current = false;
    setRawInput(null);
    setNum(-1);
    setUnit("s");
    onChange(-1);
  };

  const isDisabledValue = num === -1 && allowNegative && rawInput === null;
  const displayVal =
    rawInput !== null
      ? rawInput
      : isDisabledValue || (nullable && value == null)
        ? ""
        : String(num);
  const inputPlaceholder =
    allowNegative && (isDisabledValue || rawInput === "")
      ? "Disabled"
      : placeholder;

  return (
    <div className="duration-input">
      <input
        aria-label={label}
        type="text"
        value={displayVal}
        onFocus={handleFocus}
        onBlur={handleBlur}
        onChange={(e) => handleNumChange(e.target.value)}
        placeholder={inputPlaceholder}
      />
      <select
        value={unit}
        onChange={(e) => handleUnitChange(e.target.value as DurationUnit)}
        aria-label="Duration unit"
      >
        {DURATION_UNITS.map((u) => (
          <option key={u.value} value={u.value}>
            {u.label}
          </option>
        ))}
      </select>
      {allowNegative ? (
        <button
          type="button"
          className="btn small ghost duration-input__disabled"
          onClick={handleSetDisabled}
        >
          Use disabled
        </button>
      ) : null}
    </div>
  );
}

export function FieldGroup({
  children,
  description,
  title,
  fields,
  state,
  basePath,
  onChange,
  onRenameSection,
  qualityProfiles = [],
  sectionKey,
  validationErrors = [],
}: FieldGroupProps): JSX.Element {
  const search = useContext(ConfigFieldSearch).trim().toLowerCase();
  const { theme } = useWebUI();
  const selectStyles = useMemo(
    () => getSelectStyles(isDarkTheme(theme)),
    [theme],
  );
  const sectionName = sectionKey ?? basePath[0] ?? "";
  const errorOpts = { sectionKey, basePath };

  if (title === "Quality Profile Mappings") {
    const mappings = (getValue(state as ConfigDocument, [
      "EntrySearch",
      "QualityProfileMappings",
    ]) ?? {}) as Record<string, string>;
    const mappingEntries = Object.entries(mappings);

    // Check if credentials exist (URI and APIKey)
    const hasCredentials = Boolean(
      getValue(state as ConfigDocument, ["URI"]) &&
        getValue(state as ConfigDocument, ["APIKey"]),
    );
    const hasProfiles = qualityProfiles.length > 0;

    const handleAddMapping = () => {
      const nextMappings = { ...mappings, "": "" };
      onChange(
        [...basePath, "EntrySearch", "QualityProfileMappings"],
        {} as FieldDefinition,
        nextMappings,
      );
    };

    const handleUpdateMapping = (
      oldKey: string,
      newKey: string,
      newValue: string,
    ) => {
      const nextMappings = { ...mappings };
      if (oldKey !== newKey) {
        delete nextMappings[oldKey];
      }
      if (newKey.trim()) {
        nextMappings[newKey.trim()] = newValue.trim();
      }
      onChange(
        [...basePath, "EntrySearch", "QualityProfileMappings"],
        {} as FieldDefinition,
        nextMappings,
      );
    };

    const handleDeleteMapping = (key: string) => {
      const nextMappings = { ...mappings };
      delete nextMappings[key];
      onChange(
        [...basePath, "EntrySearch", "QualityProfileMappings"],
        {} as FieldDefinition,
        nextMappings,
      );
    };

    return (
      <section
        className="config-section"
        data-field-path={`${sectionName}.EntrySearch.QualityProfileMappings`}
      >
        <h3 className="config-section__heading" tabIndex={-1}>
          {title}
        </h3>
        <div className="config-section__body">
          <div className="field-description" style={{ marginBottom: "1rem" }}>
            Map main quality profile names to temporary profile names. Items
            will be downgraded to the temp profile when not found, then upgraded
            back to the main profile when available.
          </div>

          {!hasCredentials ? (
            <div className="alert warning">
              ⚠️ Please configure URI and API Key first, then click "Test
              Connection" to load quality profiles
            </div>
          ) : !hasProfiles ? (
            <div className="alert info">
              ℹ️ Click "Test Connection" to load quality profiles from your{" "}
              {sectionName} instance
            </div>
          ) : (
            <>
              <div className="profile-mappings-grid">
                {mappingEntries.map(([mainProfile, tempProfile], index) => (
                  <div key={index} className="profile-mapping-row">
                    <div className="field">
                      <label htmlFor={`main-profile-${index}`}>
                        Main Profile
                      </label>
                      <Select
                        inputId={`main-profile-${index}`}
                        options={qualityProfiles.map((p) => ({
                          value: p.name,
                          label: p.name,
                        }))}
                        value={
                          mainProfile
                            ? { value: mainProfile, label: mainProfile }
                            : null
                        }
                        onChange={(option) =>
                          handleUpdateMapping(
                            mainProfile,
                            option?.value || "",
                            tempProfile,
                          )
                        }
                        placeholder="Select main profile..."
                        isClearable
                        styles={selectStyles}
                        classNamePrefix="react-select"
                      />
                    </div>
                    <div className="field">
                      <label htmlFor={`temp-profile-${index}`}>
                        Temp Profile
                      </label>
                      <Select
                        inputId={`temp-profile-${index}`}
                        options={qualityProfiles.map((p) => ({
                          value: p.name,
                          label: p.name,
                        }))}
                        value={
                          tempProfile
                            ? { value: tempProfile, label: tempProfile }
                            : null
                        }
                        onChange={(option) =>
                          handleUpdateMapping(
                            mainProfile,
                            mainProfile,
                            option?.value || "",
                          )
                        }
                        placeholder="Select temp profile..."
                        isClearable
                        styles={selectStyles}
                        classNamePrefix="react-select"
                      />
                    </div>
                    <button
                      className="btn ghost icon-only"
                      type="button"
                      onClick={() => handleDeleteMapping(mainProfile)}
                      title="Delete mapping"
                    >
                      <IconImage src={DeleteIcon} />
                    </button>
                  </div>
                ))}
              </div>
              <div className="config-actions">
                <button
                  className="btn"
                  type="button"
                  onClick={handleAddMapping}
                >
                  <IconImage src={AddIcon} />
                  Add Profile Mapping
                </button>
              </div>
            </>
          )}
        </div>
      </section>
    );
  }

  const renderedFields = fields.map((field) => {
    if (
      search &&
      !`${title ?? ""} ${field.label} ${field.description ?? ""} ${field.path?.join(".") ?? ""}`
        .toLowerCase()
        .includes(search)
    )
      return null;
    if (field.sectionName) {
      if (!sectionName) {
        return null;
      }
      const tooltip = getTooltip([sectionName]);

      // Determine expected prefix for Arr instances
      let expectedPrefix: string | undefined;
      if (sectionName.startsWith("Radarr")) {
        expectedPrefix = "Radarr";
      } else if (sectionName.startsWith("Sonarr")) {
        expectedPrefix = "Sonarr";
      } else if (sectionName.startsWith("Lidarr")) {
        expectedPrefix = "Lidarr";
      } else if (sectionName.startsWith("Readarr")) {
        expectedPrefix = "Readarr";
      }

      return (
        <SectionNameField
          key={`${sectionName}.__name`}
          label={field.label}
          tooltip={tooltip}
          currentName={sectionName}
          placeholder={field.placeholder}
          expectedPrefix={expectedPrefix}
          onRename={(newName) => onRenameSection?.(sectionName, newName)}
        />
      );
    }

    const pathSegments = field.path ?? [];
    const path = [...basePath, ...pathSegments];
    const key = path.join(".");
    const rawValue =
      path.length > 0 ? getValue(state as ConfigDocument, path) : undefined;
    const formatted =
      field.format?.(rawValue) ??
      (field.type === "checkbox" ? Boolean(rawValue) : String(rawValue ?? ""));
    const tooltip = getTooltip(path);
    const description =
      field.description ??
      extractTooltipSummary(tooltip) ??
      (field.type === "checkbox"
        ? `Enable or disable ${field.label}.`
        : `Set the ${field.label} value.`);

    const errorMessage = findFieldErrorMessage(
      validationErrors,
      pathSegments,
      errorOpts,
    );
    const dataPath = fieldErrorDataPath(pathSegments, errorOpts);
    const fieldClassName = [
      field.fullWidth ? "field field--full-width" : "field",
      errorMessage ? "field--invalid" : "",
    ]
      .filter(Boolean)
      .join(" ");

    if (pathSegments.join(".") === "Torrent.FailedTorrentDestinations") {
      if (
        getValue(state as ConfigDocument, [
          ...basePath,
          "Torrent",
          "FailedTorrentAction",
        ]) !== "move"
      )
        return null;
      return (
        <FailedTorrentDestinations
          key={key}
          dataPath={dataPath}
          category={String(
            getValue(state as ConfigDocument, [...basePath, "Category"]) ?? "",
          )}
          value={Array.isArray(rawValue) ? rawValue : []}
          onChange={(value) => onChange(path, field, value)}
        />
      );
    }

    if (field.secure) {
      return (
        <SecureField
          key={key}
          label={field.label}
          tooltip={tooltip}
          description={description}
          value={String(rawValue ?? "")}
          placeholder={field.placeholder}
          isWebApiToken={key === "WebUI.Token"}
          onChange={(val) => onChange(path, field, val)}
          errorMessage={errorMessage}
          dataFieldPath={dataPath}
        />
      );
    }

    if (
      field.type === "checkbox" &&
      pathSegments.includes("Operations") &&
      pathSegments.at(-1) === "Enabled"
    ) {
      return (
        <label key={key} className={fieldClassName} data-field-path={dataPath}>
          {field.label}
          <select
            aria-label={field.label}
            aria-invalid={errorMessage ? true : undefined}
            value={
              rawValue == null ? "inherit" : rawValue ? "enabled" : "disabled"
            }
            onChange={(event) =>
              onChange(
                path,
                field,
                event.target.value === "inherit"
                  ? null
                  : event.target.value === "enabled",
              )
            }
          >
            <option value="inherit">Use existing operation settings</option>
            <option value="enabled">Enabled</option>
            <option value="disabled">Disabled</option>
          </select>
          <span className="field-description">{description}</span>
          <FieldErrorText message={errorMessage} />
        </label>
      );
    }
    if (field.type === "checkbox") {
      return (
        <div
          key={key}
          className={`checkbox-field${errorMessage ? " field--invalid" : ""}`}
          data-field-path={dataPath}
        >
          <label title={tooltip}>
            <input
              type="checkbox"
              disabled={
                pathSegments.join(".") ===
                  "Maintenance.Hardlinks.CountLinksInsideRoot" && !rawValue
              }
              checked={Boolean(formatted)}
              onChange={(event) => onChange(path, field, event.target.checked)}
              aria-invalid={errorMessage ? true : undefined}
            />
            {field.label}
          </label>
          {description && (
            <div className="field-description">{description}</div>
          )}
          {renderReloadHint(field)}
          <FieldErrorText message={errorMessage} />
        </div>
      );
    }
    if (field.type === "select") {
      // Special handling for Theme field - apply immediately without save
      const isThemeField =
        field.label === "Theme" && path.join(".") === "WebUI.Theme";

      // Normalize the formatted value for theme field (case-insensitive)
      let displayValue = formatted;
      if (isThemeField && typeof formatted === "string") {
        displayValue = SAVED_THEME[themeFromValue(formatted)];
      }

      const optionLabel = (value: string) =>
        field.path?.at(-1) === "FailedTorrentAction"
          ? value === "move"
            ? "Move to a category and keep files"
            : "Use existing policy"
          : field.path?.at(-1) === "AuthMode" && value === "api-key"
            ? "API key"
            : field.path?.at(-1) === "CompletionMode"
              ? completionModeLabel(value)
              : field.path?.at(-1) === "SearchBySeries"
                ? {
                    smart: "Smart",
                    series: "Series",
                    season: "Season",
                    episode: "Episode",
                  }[value] ?? value
                : field.path?.at(-1) === "ExecutionMode"
                  ? {
                      manual: "Manual",
                      automatic: "Automatic",
                    }[value] ?? value
                  : value;
      return (
        <div key={key} className={fieldClassName} data-field-path={dataPath}>
          <label htmlFor={dataPath} title={tooltip}>
            {field.label}
          </label>
          <Select
            inputId={dataPath}
            aria-label={field.label}
            options={(field.options ?? []).map((o) => ({
              value: o,
              label: optionLabel(o),
            }))}
            value={
              displayValue
                ? {
                    value: displayValue,
                    label: optionLabel(String(displayValue)),
                  }
                : null
            }
            onChange={(option) => {
              const newValue = option?.value || "";
              onChange(path, field, newValue);

              // If this is the theme field, apply immediately
              if (isThemeField && typeof newValue === "string" && newValue) {
                const nextTheme = themeFromValue(newValue);
                applyTheme(nextTheme);
                localStorage.setItem("theme", nextTheme);
              }
            }}
            styles={selectStyles}
            aria-invalid={errorMessage ? true : undefined}
          />
          {description && (
            <div className="field-description">{description}</div>
          )}
          {isThemeField ? (
            <div className="field-hint">Theme changes apply immediately</div>
          ) : (
            renderReloadHint(field)
          )}
          <FieldErrorText message={errorMessage} />
        </div>
      );
    }
    if (field.type === "number") {
      return (
        <div key={key} className={fieldClassName} data-field-path={dataPath}>
          <label htmlFor={dataPath} title={tooltip}>
            {field.label}
          </label>
          <NumberInput
            id={dataPath}
            invalid={Boolean(errorMessage)}
            label={field.label}
            value={formatted}
            onChange={(v) => onChange(path, field, v)}
            placeholder={field.placeholder}
          />
          {description && (
            <div className="field-description">{description}</div>
          )}
          {renderReloadHint(field)}
          <FieldErrorText message={errorMessage} />
        </div>
      );
    }
    if (field.type === "duration") {
      return (
        <div key={key} className={fieldClassName} data-field-path={dataPath}>
          <label htmlFor={dataPath} title={tooltip}>
            {field.label}
          </label>
          <DurationInput
            label={field.label}
            value={rawValue}
            onChange={(v) => onChange(path, field, v)}
            placeholder={field.placeholder}
            nativeUnit={field.nativeUnit ?? "seconds"}
            allowNegative={field.allowNegative ?? false}
            nullable={field.required === false}
          />
          {description && (
            <div className="field-description">{description}</div>
          )}
          {renderReloadHint(field)}
          <FieldErrorText message={errorMessage} />
        </div>
      );
    }
    if (field.type === "password") {
      return (
        <div key={key} className={fieldClassName} data-field-path={dataPath}>
          <label htmlFor={dataPath} title={tooltip}>
            {field.label}
          </label>
          <input
            id={dataPath}
            aria-label={field.label}
            type="password"
            value={String(formatted)}
            onChange={(event) => onChange(path, field, event.target.value)}
            placeholder={field.placeholder}
            aria-invalid={errorMessage ? true : undefined}
          />
          {description && (
            <div className="field-description">{description}</div>
          )}
          <FieldErrorText message={errorMessage} />
        </div>
      );
    }
    if (field.type === "collection") {
      return (
        <ConfigCollectionEditor
          key={key}
          field={field}
          value={rawValue}
          dataPath={dataPath}
          validationErrors={validationErrors}
          onChange={(value) => onChange(path, field, value)}
        />
      );
    }
    if (field.type === "tags") {
      // Ensure we always have an array
      let tags: string[] = [];

      if (Array.isArray(formatted)) {
        tags = formatted;
      } else if (Array.isArray(rawValue)) {
        tags = rawValue;
      } else if (typeof formatted === "string" && formatted) {
        tags = formatted
          .split(",")
          .map((s) => s.trim())
          .filter(Boolean);
      } else if (typeof rawValue === "string" && rawValue) {
        tags = rawValue
          .split(",")
          .map((s) => s.trim())
          .filter(Boolean);
      }

      return (
        <div key={key} className={fieldClassName} data-field-path={dataPath}>
          <label htmlFor={dataPath} title={tooltip}>
            {field.label}
          </label>
          {field.options?.length ? (
            <Select
              isMulti
              inputId={dataPath}
              aria-label={field.label}
              aria-invalid={errorMessage ? true : undefined}
              options={field.options.map((value) => ({ label: value, value }))}
              value={tags.map((value) => ({ label: value, value }))}
              onChange={(selection) =>
                onChange(
                  path,
                  field,
                  selection.map(({ value }) => value),
                )
              }
              styles={selectStyles}
            />
          ) : (
            <TagInput
              id={dataPath}
              invalid={Boolean(errorMessage)}
              ariaLabel={field.label}
              value={tags}
              onChange={(newTags) => onChange(path, field, newTags)}
              placeholder={field.placeholder}
            />
          )}
          {description && (
            <div className="field-description">{description}</div>
          )}
          {pathSegments.join(".") === "Torrent.SharedFileFilters" &&
            sectionName && <SharedFileFilterPreview instance={sectionName} />}
          {renderReloadHint(field)}
          <FieldErrorText message={errorMessage} />
        </div>
      );
    }
    return (
      <div key={key} className={fieldClassName} data-field-path={dataPath}>
        <label htmlFor={dataPath} title={tooltip}>
          {field.label}
        </label>
        <input
          id={dataPath}
          aria-label={field.label}
          type="text"
          value={String(formatted)}
          onChange={(event) => onChange(path, field, event.target.value)}
          placeholder={field.placeholder}
          aria-invalid={errorMessage ? true : undefined}
        />
        {description && <div className="field-description">{description}</div>}
        {renderReloadHint(field)}
        <FieldErrorText message={errorMessage} />
      </div>
    );
  });

  if (
    title &&
    search &&
    renderedFields.every((field) => field == null) &&
    !children
  )
    return <></>;
  if (title) {
    return (
      <section className="config-section">
        <h3 className="config-section__heading">{title}</h3>
        <div className="config-section__body field-grid">
          {description && (
            <p className="field-description field--full-width">{description}</p>
          )}
          {renderedFields}
          {children}
        </div>
      </section>
    );
  }

  return <div className="field-grid">{renderedFields}</div>;
}

export function TrackerCard({
  title,
  onClose,
  children,
  fields,
  state,
  basePath,
  onChange,
  onDelete,
}: {
  title: string;
  onClose: () => void;
  children?: React.ReactNode;
  fields: FieldDefinition[];
  state: ConfigDocument | null;
  basePath: string[];
  onChange: (path: string[], def: FieldDefinition, value: unknown) => void;
  onDelete: () => void;
}): JSX.Element {
  // state is the individual tracker object, so read with basePath=[]
  // but onChange needs the full basePath to update the correct location in formState
  const wrappedOnChange = useCallback(
    (path: string[], def: FieldDefinition, value: unknown) => {
      onChange([...basePath, ...path], def, value);
    },
    [basePath, onChange],
  );
  return (
    <section className="card tracker-card">
      <header className="card-header">
        <h4>{title}</h4>
        <button className="btn ghost" type="button" onClick={onClose}>
          Close
        </button>
        <button
          className="btn danger ghost"
          type="button"
          aria-label={`Remove ${title}`}
          onClick={onDelete}
        >
          <IconImage src={DeleteIcon} />
        </button>
      </header>
      <div className="card-body">
        {children}
        <FieldGroup
          title={null}
          fields={fields}
          state={state}
          basePath={[]}
          sectionKey={basePath.join(".")}
          onChange={wrappedOnChange}
        />
      </div>
    </section>
  );
}

export interface SectionNameFieldProps {
  label: string;
  currentName: string;
  placeholder?: string;
  tooltip?: string;
  expectedPrefix?: string;
  onRename: (newName: string) => void;
}

export function SectionNameField({
  label,
  currentName,
  placeholder,
  tooltip,
  expectedPrefix,
  onRename,
}: SectionNameFieldProps): JSX.Element {
  const [value, setValue] = useState(currentName);
  const description =
    extractTooltipSummary(tooltip) ?? `Rename the ${currentName} instance.`;

  useEffect(() => {
    const id = window.setTimeout(() => {
      setValue(currentName);
    }, 0);
    return () => window.clearTimeout(id);
  }, [currentName]);

  const commit = () => {
    const trimmed = value.trim();
    if (!trimmed) {
      setValue(currentName);
      return;
    }

    let adjustedName = trimmed;

    // Check if this is a qBit instance
    const isQbitInstance = QBIT_SECTION_REGEX.test(currentName);

    if (isQbitInstance) {
      // qBit instances must follow qBit-NAME format (or just "qBit" for default)
      if (trimmed === "qBit") {
        // Allow default name
        adjustedName = "qBit";
      } else if (!trimmed.startsWith("qBit-")) {
        // If user entered something without the prefix, prepend it
        adjustedName = `qBit-${trimmed}`;
      }

      // Validate format
      if (adjustedName !== "qBit" && !adjustedName.match(/^qBit-.+$/)) {
        alert(
          `qBit instance name must match format: qBit-NAME\nExample: qBit-seedbox`,
        );
        setValue(currentName);
        return;
      }
    } else {
      // Enforce prefix if specified (for Arr instances)
      if (expectedPrefix && !trimmed.startsWith(expectedPrefix)) {
        // If user entered something without the prefix, prepend it
        adjustedName =
          expectedPrefix + (trimmed.startsWith("-") ? trimmed : `-${trimmed}`);
      }

      // Enforce format: (Rad|Son|Lid|Read)arr-.+ (prefix-suffix with at least one character after dash)
      const formatRegex = /^(Radarr|Sonarr|Lidarr|Readarr)-.+$/;
      if (!formatRegex.test(adjustedName)) {
        // Invalid format - show error and reset
        alert(
          `Instance name must match format: ${expectedPrefix || "(Rad|Son|Lid|Read)arr"}-(name)\nExample: ${expectedPrefix || "Radarr"}-Movies`,
        );
        setValue(currentName);
        return;
      }
    }

    if (adjustedName !== currentName) {
      onRename(adjustedName);
    } else {
      setValue(currentName); // Reset if no actual change
    }
  };

  return (
    <div className="field">
      <label className="field-label">
        <span>{label}</span>
        {tooltip ? (
          <span className="help-icon" title={tooltip} aria-label={tooltip}>
            ?
          </span>
        ) : null}
      </label>
      {description ? <p className="field-description">{description}</p> : null}
      <input
        aria-label={label}
        type="text"
        value={value}
        placeholder={placeholder}
        onChange={(event) => setValue(event.target.value)}
        onBlur={commit}
        onKeyDown={(event) => {
          if (event.key === "Enter") {
            event.preventDefault();
            commit();
          } else if (event.key === "Escape") {
            event.preventDefault();
            setValue(currentName);
          }
        }}
      />
    </div>
  );
}

export interface SecureFieldProps {
  label: string;
  value: string;
  placeholder?: string;
  tooltip?: string;
  description?: string;
  isWebApiToken?: boolean;
  onChange: (value: string) => void;
  errorMessage?: string;
  dataFieldPath?: string;
}

export function SecureField({
  label,
  value,
  placeholder,
  tooltip,
  description,
  isWebApiToken = false,
  onChange,
  errorMessage,
  dataFieldPath,
}: SecureFieldProps): JSX.Element {
  const [showValue, setShowValue] = useState(false);
  const [savedToken, setSavedToken] = useState("");
  const [loadingToken, setLoadingToken] = useState(false);
  const [revealError, setRevealError] = useState<string>();
  const tokenRequest = useRef({ id: 0 });
  const isRedacted = value === REDACTED_PLACEHOLDER;

  useEffect(() => {
    const request = tokenRequest.current;
    return () => {
      request.id++;
    };
  }, []);

  const updateValue = (nextValue: string) => {
    tokenRequest.current.id++;
    setLoadingToken(false);
    setSavedToken("");
    setRevealError(undefined);
    onChange(nextValue);
  };

  const toggleReveal = async () => {
    if (showValue) {
      setShowValue(false);
      setSavedToken("");
      return;
    }
    if (!isRedacted) {
      setShowValue(true);
      return;
    }

    const id = ++tokenRequest.current.id;
    setLoadingToken(true);
    setRevealError(undefined);
    try {
      const { token } = await getToken();
      if (tokenRequest.current.id !== id) return;
      setSavedToken(token);
      setShowValue(true);
    } catch {
      if (tokenRequest.current.id === id) {
        setRevealError("Could not load the saved Web API token.");
      }
    } finally {
      if (tokenRequest.current.id === id) setLoadingToken(false);
    }
  };

  const handleRefresh = () => {
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    const newKey = Array.from(bytes, (byte) =>
      byte.toString(16).padStart(2, "0"),
    ).join("");
    updateValue(newKey);
  };

  return (
    <div
      className={`field secure-field${errorMessage ? " field--invalid" : ""}`}
      data-field-path={dataFieldPath}
    >
      <label htmlFor={dataFieldPath} title={tooltip}>
        {label}
      </label>
      <div className="secure-field__input-group">
        <input
          id={dataFieldPath}
          aria-label={label}
          type={showValue ? "text" : "password"}
          value={isRedacted ? savedToken : value}
          placeholder={
            isRedacted && !showValue
              ? "Value stored. Enter a replacement."
              : placeholder
          }
          onChange={(event) => updateValue(event.target.value)}
          aria-invalid={errorMessage ? true : undefined}
        />
        {isWebApiToken && (
          <>
            <button
              type="button"
              className="btn ghost"
              aria-label={`${showValue ? "Hide" : "Show"} ${label}`}
              disabled={loadingToken}
              onClick={toggleReveal}
            >
              <IconImage src={VisibilityIcon} />
            </button>
            <button
              type="button"
              className="btn ghost"
              aria-label={`Generate ${label}`}
              onClick={handleRefresh}
            >
              <IconImage src={RefreshIcon} />
            </button>
          </>
        )}
      </div>
      {description && <div className="field-description">{description}</div>}
      <FieldErrorText message={errorMessage} />
      <FieldErrorText message={revealError} />
    </div>
  );
}

export function CategoryOverlapAlert({
  messages,
}: {
  messages: string[];
}): JSX.Element | null {
  if (!messages.length) return null;
  return (
    <div className="alert warning" style={{ marginBottom: 16 }} role="status">
      <strong>Category path overlap</strong>
      <ul style={{ margin: "8px 0 0", paddingLeft: 20 }}>
        {messages.map((line) => (
          <li key={line}>{line}</li>
        ))}
      </ul>
    </div>
  );
}

export function ArrTorrentSummary({
  state,
}: {
  state: ConfigDocument | ConfigDocument[keyof ConfigDocument] | null;
}): JSX.Element {
  const summary = useMemo(
    () => getArrTorrentHandlingSummary(state as ConfigDocument | null),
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

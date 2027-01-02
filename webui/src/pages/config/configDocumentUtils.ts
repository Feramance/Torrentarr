import {
  findConfigIdentity,
  sameConfigIdentity,
} from "../../config/configIdentity";
import { getSchemaDefaults } from "./configFields";
import { get, set } from "lodash-es";
import equal from "fast-deep-equal";
import type { ConfigDocument } from "../../api/types";
import { SERVARR_SECTION_REGEX } from "./configTypes";
import type { FieldDefinition, ValidationError } from "./configTypes";

export function parseFieldValue(field: FieldDefinition, raw: unknown): unknown {
  if (
    raw === null ||
    (field.type === "number" &&
      (field.required || field.default === null) &&
      raw === "")
  )
    return null;
  if (field.type === "tags" && Array.isArray(raw)) return raw;
  const parsed = field.parse?.(raw as string | boolean);
  if (parsed !== undefined) return parsed;
  if (field.type === "number")
    return Number.isFinite(Number(raw)) ? Number(raw) : raw;
  return field.type === "checkbox" ? Boolean(raw) : raw;
}

export function isEmptyValue(value: unknown): boolean {
  return (
    value === null ||
    value === undefined ||
    (typeof value === "string" && value.trim() === "") ||
    (Array.isArray(value) && value.length === 0)
  );
}

export function configSectionPath(sectionKey: string): string[] {
  return sectionKey.startsWith("TorrentClient.")
    ? ["TorrentClient", sectionKey.slice("TorrentClient.".length)]
    : [sectionKey];
}

// Dotted config writes cannot safely target IDs containing their path delimiter.
export function editableClientId(id: string): boolean {
  return (
    !!id &&
    !id.includes(".") &&
    !["__proto__", "constructor", "prototype"].includes(id)
  );
}

export function buildSectionChanges(
  formState: ConfigDocument,
  originalConfig: ConfigDocument | null,
  sectionKey: string,
  pendingRenames: Map<string, string>,
): Record<string, unknown> {
  const path = sectionKey.startsWith("TorrentClient.")
    ? sectionKey.split(".")
    : [sectionKey];
  const flattenSection = (document: ConfigDocument) =>
    sectionKey.startsWith("TorrentClient.")
      ? flatten((get(document, path) ?? {}) as ConfigDocument, path)
      : flatten(document);
  const flattenedOriginal = flattenSection(originalConfig ?? {});
  const flattenedCurrent = flattenSection(formState);
  const changes: Record<string, unknown> = {};
  const prefix = `${sectionKey}.`;

  for (const [key, value] of Object.entries(flattenedCurrent)) {
    if (key !== sectionKey && !key.startsWith(prefix)) {
      continue;
    }
    const originalValue = flattenedOriginal[key];
    if (!equal(value, originalValue)) {
      changes[key] = value;
    }
  }

  for (const key of Object.keys(flattenedOriginal)) {
    if (
      (key === sectionKey || key.startsWith(prefix)) &&
      !(key in flattenedCurrent)
    ) {
      changes[key] = null;
    }
  }

  for (const [oldName, newName] of pendingRenames) {
    if (oldName !== sectionKey && newName !== sectionKey) {
      continue;
    }
    if (oldName.startsWith("TorrentClient.")) {
      if (get(originalConfig ?? {}, configSectionPath(oldName)) !== undefined)
        changes[oldName] = null;
      continue;
    }
    for (const key of Object.keys(flattenedOriginal)) {
      if (key === oldName || key.startsWith(`${oldName}.`)) {
        if (!(key in changes)) {
          changes[key] = null;
        }
      }
    }
  }

  if (
    !(sectionKey in formState) &&
    SERVARR_SECTION_REGEX.test(sectionKey) &&
    sectionKey in (originalConfig ?? {})
  ) {
    changes[sectionKey] = null;
  }

  return changes;
}

export function prunePendingRenames(
  pendingRenames: Map<string, string>,
  savedSectionKeys: Iterable<string> | "all",
): Map<string, string> {
  if (savedSectionKeys === "all") {
    return new Map();
  }
  const saved = new Set(savedSectionKeys);
  const next = new Map(pendingRenames);
  for (const [oldName, newName] of pendingRenames) {
    if (saved.has(oldName) || saved.has(newName)) {
      next.delete(oldName);
    }
  }
  return next;
}

/**
 * Resolve the on-disk section name for a form section key.
 * When the section was renamed locally but not saved, disk still uses the old name.
 */
export function resolveSectionDiskKey(
  sectionKey: string,
  pendingRenames: Map<string, string>,
): string {
  for (const [oldName, newName] of pendingRenames) {
    if (newName === sectionKey) {
      return oldName;
    }
  }
  return sectionKey;
}

/**
 * Build a config API payload that deletes a section from disk.
 * Returns null when the section only exists in local form state (never saved).
 */
export function buildSectionDeleteChanges(
  sectionKey: string,
  originalConfig: ConfigDocument | null,
  pendingRenames: Map<string, string>,
): Record<string, null> | null {
  const original = originalConfig ?? {};
  const diskKey = resolveSectionDiskKey(sectionKey, pendingRenames);
  const changes: Record<string, null> = {};
  if (get(original, configSectionPath(diskKey)) !== undefined) {
    changes[diskKey] = null;
  }
  if (
    sectionKey !== diskKey &&
    get(original, configSectionPath(sectionKey)) !== undefined
  ) {
    changes[sectionKey] = null;
  }
  return Object.keys(changes).length > 0 ? changes : null;
}

export function sectionKeysFromChanges(
  changes: Record<string, unknown>,
): string[] {
  const sections = new Set<string>();
  for (const key of Object.keys(changes)) {
    sections.add(
      key.startsWith("TorrentClient.")
        ? key.split(".", 2).join(".")
        : key.split(".")[0] ?? key,
    );
  }
  return [...sections];
}

export function formatValidationErrors(
  validationErrors: ValidationError[],
): string {
  const formatted = validationErrors
    .map((error) => `${error.path.join(".")}: ${error.message}`)
    .join("\n");
  return validationErrors.length === 1
    ? formatted
    : `Please resolve the following issues:\n${formatted}`;
}

/** Convert API dotted-path validation errors into FE ValidationError[]. */
export function validationErrorsFromApi(
  apiErrors: ReadonlyArray<{ path: string; message: string }>,
): ValidationError[] {
  return apiErrors.map((error) => ({
    path: error.path.split(".").filter(Boolean),
    message: error.message,
  }));
}

/** Resolve the message for a field given section/base path conventions used by modals. */
export function findFieldErrorMessage(
  errors: ValidationError[],
  fieldPath: string[],
  options?: { sectionKey?: string; basePath?: string[] },
): string | undefined {
  if (!errors.length || !fieldPath.length) {
    return undefined;
  }
  const basePath = options?.basePath ?? [];
  const sectionKey = options?.sectionKey;
  const candidates = new Set<string>([
    [...basePath, ...fieldPath].join("."),
    fieldPath.join("."),
  ]);
  if (sectionKey) {
    candidates.add([sectionKey, ...fieldPath].join("."));
  }
  const match = errors.find((error) => candidates.has(error.path.join(".")));
  return match?.message;
}

/** Full dotted path used for data-field-path / scroll-into-view. */
export function fieldErrorDataPath(
  fieldPath: string[],
  options?: { sectionKey?: string; basePath?: string[] },
): string {
  const basePath = options?.basePath ?? [];
  if (basePath.length) {
    return [...basePath, ...fieldPath].join(".");
  }
  if (options?.sectionKey) {
    return [options.sectionKey, ...fieldPath].join(".");
  }
  return fieldPath.join(".");
}

export function revealConfigTarget(target: HTMLElement): void {
  const containers: HTMLDetailsElement[] = [];
  let details = target.closest("details");
  while (details) {
    containers.unshift(details);
    details = details.parentElement?.closest("details") ?? null;
  }
  for (const container of containers) container.open = true;
}

export function focusFirstValidationError(errors: ValidationError[]): void {
  if (!errors.length || typeof document === "undefined") {
    return;
  }
  const path = errors[0].path.join(".");
  const el = document.querySelector<HTMLElement>(
    `[data-field-path="${CSS.escape(path)}"]`,
  );
  if (el) revealConfigTarget(el);
  el?.scrollIntoView?.({ behavior: "smooth", block: "center" });
  const focusable =
    el?.querySelector<HTMLElement>(
      '[aria-invalid="true"]:is(input, select, textarea)',
    ) ??
    el?.querySelector<HTMLElement>(
      "input:not([type=hidden]), select, textarea",
    ) ??
    el?.querySelector<HTMLElement>("summary, button:not([hidden])");

  focusable?.focus({ preventScroll: true });
}

export function getValue(doc: ConfigDocument | null, path: string[]): unknown {
  if (!doc) return undefined;
  let value: unknown = doc;
  for (const segment of path) {
    if (!value || typeof value !== "object") return undefined;
    const record = value as Record<string, unknown>;
    const key = findConfigIdentity(Object.keys(record), segment);
    if (key === undefined) return undefined;
    value = record[key];
  }
  return value;
}

export function setValue(
  doc: ConfigDocument,
  path: string[],
  value: unknown,
): void {
  const resolved: string[] = [];
  let current: unknown = doc;
  for (const segment of path) {
    const keys =
      current && typeof current === "object" ? Object.keys(current) : [];
    const matched = findConfigIdentity(keys, segment);
    if (
      matched === undefined &&
      keys.some((key) => sameConfigIdentity(key, segment))
    )
      return;
    const key = matched ?? segment;
    resolved.push(key);
    current =
      current && typeof current === "object"
        ? (current as Record<string, unknown>)[key]
        : undefined;
  }
  set(doc, resolved, value);
}

// Custom flatten to create dot-notation keys (e.g., "Settings.FreeSpace")
// Note: lodash's flatten is for arrays; this is a specialized object flattener
export function flatten(
  doc: ConfigDocument,
  prefix: string[] = [],
): Record<string, unknown> {
  const result: Record<string, unknown> = {};
  for (const [key, value] of Object.entries(doc)) {
    const nextPath = [...prefix, key];
    if (value && typeof value === "object" && !Array.isArray(value)) {
      Object.assign(result, flatten(value as ConfigDocument, nextPath));
    } else {
      result[nextPath.join(".")] = value;
    }
  }
  return result;
}

export function ensureArrDefaults(type: string): ConfigDocument {
  return getSchemaDefaults("Arr", type) as ConfigDocument;
}

/**
 * Default row when adding a tracker in the WebUI.
 *
 * Omits MaxSeedingTime / MaxUploadRatio / MaximumETA so new trackers inherit
 * parent SeedingMode / Torrent limits (tracker -1 must not clear a positive limit).
 * Optional tracker overrides inherit until configured.
 */
export function createDefaultTrackerEntry(): ConfigDocument {
  return { Name: "", URI: "" };
}

import type { ArrInfo } from "../../api/types";

/**
 * Soft cap for instance pipelines that accumulate fetched pages (`keepAllPages`).
 * Keeps pages closest to the most recently touched index so flip-back stays warm
 * without unbounded memory growth.
 */
export const KEEP_ALL_PAGES_SOFT_CAP = 8;

/**
 * Cap a page-index → rows map, preferring pages nearest `touchedPage`.
 * Returns the same reference when already within the cap.
 */
export function softCapCachedPages<T>(
  pages: Record<number, ReadonlyArray<T>>,
  touchedPage: number,
  maxPages: number = KEEP_ALL_PAGES_SOFT_CAP,
): Record<number, ReadonlyArray<T>> {
  const keys = Object.keys(pages).map(Number);
  if (keys.length <= maxPages) {
    return pages;
  }
  const keep = new Set(
    keys
      .map((k) => ({ k, dist: Math.abs(k - touchedPage) }))
      .sort((a, b) => a.dist - b.dist || a.k - b.k)
      .slice(0, maxPages)
      .map((x) => x.k),
  );
  const next: Record<number, ReadonlyArray<T>> = {};
  for (const k of keys) {
    if (keep.has(k)) {
      next[k] = pages[k]!;
    }
  }
  return next;
}

/**
 * Visible rows for a soft-capped `keepAllPages` cache.
 *
 * Always returns the server page at `page` (after optional filtering). Never
 * concatenates cached pages and re-slices with an absolute page index — that
 * breaks once early pages are dropped by {@link softCapCachedPages}.
 */
export function visibleRowsForCachedPage<T>(
  pages: Record<number, ReadonlyArray<T>>,
  page: number,
  filterRows?: (rows: ReadonlyArray<T>) => ReadonlyArray<T>,
): ReadonlyArray<T> {
  const slice = pages[page] ?? [];
  return filterRows ? filterRows(slice) : slice;
}

/**
 * Resolve category key for API/thumbnail calls from aggregate row `__instance` label.
 */
export function categoryForInstanceLabel(
  instances: ArrInfo[],
  label: string,
): string {
  const inst =
    instances.find((i) => i.name === label) ||
    instances.find((i) => i.category === label);
  return (
    inst?.name ||
    inst?.category ||
    instances[0]?.name ||
    instances[0]?.category ||
    ""
  );
}

/**
 * Pick instance vs aggregate after loading filtered Arr list.
 * Multi-instance: default aggregate; invalid selection falls back to aggregate (not first instance).
 */
export function reconcileArrCatalogSelection(
  filtered: ArrInfo[],
  current: string | "aggregate" | "",
): string | "aggregate" {
  if (!filtered.length) {
    return "aggregate";
  }
  if (filtered.length === 1) {
    return filtered[0].name || filtered[0].category;
  }
  if (current === "" || current === "aggregate") {
    return "aggregate";
  }
  if (!filtered.some((arr) => (arr.name || arr.category) === current)) {
    return "aggregate";
  }
  return current;
}

/** Normalize the equivalent Lidarr artist and Readarr author browse row shapes. */
export function normalizeNamedBrowseRows<K extends "artist" | "author">(
  raw: readonly unknown[],
  key: K,
): Record<K, Record<string, unknown>>[] {
  const out: Record<K, Record<string, unknown>>[] = [];
  for (const item of raw) {
    if (!item || typeof item !== "object") continue;
    const o = item as Record<string, unknown>;
    let entity: Record<string, unknown>;
    const nested = o[key];
    if (nested && typeof nested === "object") {
      entity = { ...(nested as Record<string, unknown>) };
    } else if ("id" in o || "name" in o || "Title" in o) {
      entity = { ...o };
      if (entity["name"] === undefined && entity["Title"] !== undefined) {
        entity["name"] = entity["Title"];
      }
    } else {
      continue;
    }
    const rid = entity["id"];
    if (typeof rid === "string" && rid.trim() !== "") {
      const n = Number(rid);
      if (Number.isFinite(n)) entity["id"] = n;
    }
    out.push({ [key]: entity } as Record<K, Record<string, unknown>>);
  }
  return out;
}

export function namedBrowseEntityKey(entity: Record<string, unknown>): string {
  const rawId = entity?.["id"];
  const name = (entity?.["name"] as string | undefined) || "";
  if (typeof rawId === "number" && Number.isFinite(rawId)) {
    return `id:${rawId}`;
  }
  if (typeof rawId === "string" && rawId.trim() !== "") {
    const n = Number(rawId);
    if (Number.isFinite(n)) return `id:${n}`;
  }
  return `n:${name}`;
}

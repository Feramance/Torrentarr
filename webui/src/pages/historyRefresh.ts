import type { WorkerHistoryEvent, WorkerHistoryResponse } from "../api/types";

export function reconcileHistoryRefresh(
  previous: WorkerHistoryResponse | undefined,
  incoming: WorkerHistoryEvent[],
  page: WorkerHistoryResponse,
  workers: string[],
): WorkerHistoryResponse {
  // A complete response range is authoritative; only retain rows below it.
  const cursor = page.nextCursor;
  const older =
    cursor == null
      ? []
      : (previous?.entries ?? []).filter((entry) => entry.id < cursor);
  const entries = new Map(
    [...older, ...incoming].map((entry) => [entry.id, entry]),
  );
  return {
    ...page,
    workers,
    entries: [...entries.values()].sort((a, b) => b.id - a.id),
    nextCursor: older.length ? previous?.nextCursor ?? null : cursor,
  };
}

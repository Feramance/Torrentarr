import { memo, useCallback, useMemo, type KeyboardEvent } from "react";
import { useTable, flexRender, type Row } from "@tanstack/react-table";
import { useRowSnapshot, useRowVersion } from "../hooks/useRowsStore";
import type { RowsStore } from "../utils/rowsStore";
import type { Hashable } from "../utils/dataSync";
import {
  coreTableFeatures,
  type AppColumnDef,
  type CoreTableFeatures,
} from "../tableCore";

/** Table layout follows the row order; row-level subscriptions supply fresh data. */
interface StableTableProps<TData extends Hashable> {
  rowsStore: RowsStore<TData>;
  rowOrder: readonly string[];
  columns: AppColumnDef<TData, unknown>[];
  getRowKey: (row: TData) => string;
  onRowClick?: (row: TData) => void;
}

function StableTableInner<TData extends Hashable>({
  columns,
  getRowKey,
  onRowClick,
  rowOrder,
  rowsStore,
}: StableTableProps<TData>) {
  // Update-only polls preserve rowOrder's reference, avoiding a table layout rebuild.
  const stableData = useMemo(() => {
    const rows: TData[] = [];
    for (const id of rowOrder) {
      const row = rowsStore.getRow(id);
      if (row !== undefined) rows.push(row);
    }
    return rows;
  }, [rowOrder, rowsStore]);

  const table = useTable<CoreTableFeatures, TData>({
    features: coreTableFeatures,
    data: stableData,
    columns,
    getRowId: getRowKey,
  });

  return (
    <div className="table-wrapper">
      <table className="responsive-table">
        <thead>
          {table.getHeaderGroups().map((headerGroup) => (
            <tr key={headerGroup.id}>
              {headerGroup.headers.map((header) => (
                <th key={header.id}>
                  {header.isPlaceholder
                    ? null
                    : flexRender(
                        header.column.columnDef.header,
                        header.getContext(),
                      )}
                </th>
              ))}
            </tr>
          ))}
        </thead>
        <tbody>
          {table.getRowModel().rows.map((row) => {
            const stableKey = getRowKey(row.original);
            return (
              <StableRow
                key={stableKey}
                id={stableKey}
                rowsStore={rowsStore}
                rowProto={row}
                onRowClick={onRowClick}
              />
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

interface StableRowProps<TData extends Hashable> {
  id: string;
  rowsStore: RowsStore<TData>;
  rowProto: Row<CoreTableFeatures, TData>;
  onRowClick?: (row: TData) => void;
}

/**
 * Per-row body.
 *
 * Subscribes to the store by id (so update-only polls re-render this row only when its data
 * version ticks). Renders cells via tanstack-table's column definitions.
 */
function StableRowInner<TData extends Hashable>({
  id,
  rowsStore,
  rowProto,
  onRowClick,
}: StableRowProps<TData>) {
  const fresh = useRowSnapshot(rowsStore, id);
  // Subscribe to the version too so we re-render even if the store decides to swap a row
  // payload to an object that compares ===-equal to the previous one (defensive).
  useRowVersion(rowsStore, id);

  const item = fresh ?? rowProto.original;
  const handleClick = useCallback(() => {
    if (onRowClick && item) onRowClick(item);
  }, [onRowClick, item]);

  const handleKeyDown = useCallback(
    (event: KeyboardEvent<HTMLTableRowElement>) => {
      if (!onRowClick || !item) return;
      if (event.key === "Enter" || event.key === " ") {
        event.preventDefault();
        onRowClick(item);
      }
    },
    [onRowClick, item],
  );

  if (!item) return null;

  return (
    <tr
      onClick={onRowClick ? handleClick : undefined}
      onKeyDown={onRowClick ? handleKeyDown : undefined}
      tabIndex={onRowClick ? 0 : undefined}
      role={onRowClick ? "button" : undefined}
      style={onRowClick ? { cursor: "pointer" } : undefined}
    >
      {rowProto.getVisibleCells().map((cell) => {
        // Build a context that uses the freshest row payload from the store.  We reuse the
        // tanstack-table context object to keep `cell.getValue()` etc. working, but the
        // `row.original` field points to our store's freshest item.
        const baseCtx = cell.getContext();
        // TanStack caches accessor values on the original row; store updates must
        // refresh both the row payload and value helpers without rebuilding the table.
        const value = cell.column.accessorFn?.(item, rowProto.index);
        const freshCtx = {
          ...baseCtx,
          row: {
            ...baseCtx.row,
            original: item,
            getValue: (columnId: string) =>
              baseCtx.table
                .getColumn(columnId)
                ?.accessorFn?.(item, rowProto.index),
          },
          getValue: () => value,
          renderValue: () => value ?? null,
        } as typeof baseCtx;
        freshCtx.cell = {
          ...baseCtx.cell,
          row: freshCtx.row,
          getValue: freshCtx.getValue,
          renderValue: freshCtx.renderValue,
        };
        return (
          <td key={cell.id} data-label={String(cell.column.columnDef.header)}>
            {flexRender(cell.column.columnDef.cell, freshCtx)}
          </td>
        );
      })}
    </tr>
  );
}

const StableRow = memo(StableRowInner) as typeof StableRowInner;

export const StableTable = memo(StableTableInner, (prevProps, nextProps) => {
  // L-2: include every relevant prop in the comparator. The previous version skipped
  // `getRowKey`, so swapping the row id function (e.g. switching from per-instance to
  // aggregate mode) used to silently keep the previous row identity.
  return (
    prevProps.rowsStore === nextProps.rowsStore &&
    prevProps.rowOrder === nextProps.rowOrder &&
    prevProps.columns === nextProps.columns &&
    prevProps.onRowClick === nextProps.onRowClick &&
    prevProps.getRowKey === nextProps.getRowKey
  );
}) as typeof StableTableInner;

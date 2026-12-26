import React from "react";
import { describe, it, expect, vi } from "vitest";
import { act, fireEvent, render, screen } from "@testing-library/react";
import type { AppColumnDef } from "../../tableCore";
import { RowsStore } from "../../utils/rowsStore";
import { StableTable } from "../../components/StableTable";

// ── Shared fixtures ────────────────────────────────────────────────────────────

type Item = {
  id: number;
  name: string;
};

const columns: AppColumnDef<Item, unknown>[] = [
  {
    id: "id",
    header: "ID",
    accessorFn: (row) => row.id,
    cell: (info) => String(info.getValue()),
  },
  {
    id: "name",
    header: "Name",
    accessorFn: (row) => row.name,
    cell: (info) => info.getValue() as string,
  },
];

const data: Item[] = [
  { id: 1, name: "Alpha" },
  { id: 2, name: "Beta" },
];

const getRowKey = (row: Item) => `item-${row.id}`;

function makeStore(items: Item[]) {
  const store = new RowsStore<Item>({
    getKey: getRowKey,
    hashFields: ["name"],
  });
  store.sync(items);
  return store;
}

function renderTable(items: Item[], tableColumns = columns) {
  const store = makeStore(items);
  return render(
    <StableTable
      rowsStore={store}
      rowOrder={store.getSnapshot().rowOrder}
      columns={tableColumns}
      getRowKey={getRowKey}
    />,
  );
}

// ── Column headers ─────────────────────────────────────────────────────────────

describe("StableTable – headers", () => {
  it("renders all column headers", () => {
    renderTable(data);

    expect(screen.getByText("ID")).toBeInTheDocument();
    expect(screen.getByText("Name")).toBeInTheDocument();
  });

  it("renders one <th> per column", () => {
    const { container } = renderTable(data);

    expect(container.querySelectorAll("th")).toHaveLength(columns.length);
  });
});

// ── Cell values ────────────────────────────────────────────────────────────────

describe("StableTable – cell values", () => {
  it("renders cell text for every row", () => {
    renderTable(data);

    expect(screen.getByText("1")).toBeInTheDocument();
    expect(screen.getByText("Alpha")).toBeInTheDocument();
    expect(screen.getByText("2")).toBeInTheDocument();
    expect(screen.getByText("Beta")).toBeInTheDocument();
  });

  it("renders the correct number of body rows", () => {
    const { container } = renderTable(data);

    expect(container.querySelectorAll("tbody tr")).toHaveLength(data.length);
  });

  it("renders the correct number of cells per row", () => {
    const { container } = renderTable(data);

    container.querySelectorAll("tbody tr").forEach((row) => {
      expect(row.querySelectorAll("td")).toHaveLength(columns.length);
    });
  });
});

// ── Empty data ─────────────────────────────────────────────────────────────────

describe("StableTable – empty data", () => {
  it("renders no body rows for empty data array", () => {
    const { container } = renderTable([]);

    expect(container.querySelectorAll("tbody tr")).toHaveLength(0);
  });

  it("still renders headers when data is empty", () => {
    renderTable([]);

    expect(screen.getByText("ID")).toBeInTheDocument();
    expect(screen.getByText("Name")).toBeInTheDocument();
  });
});

// ── data-label attribute ──────────────────────────────────────────────────────

describe("StableTable – data-label attribute", () => {
  it("sets data-label on each <td> matching the column header", () => {
    const { container } = renderTable(data);

    const firstRowCells = container.querySelectorAll("tbody tr:first-child td");
    expect(firstRowCells[0]).toHaveAttribute("data-label", "ID");
    expect(firstRowCells[1]).toHaveAttribute("data-label", "Name");
  });
});

// ── getRowKey ──────────────────────────────────────────────────────────────────

describe("StableTable – getRowKey", () => {
  it("keeps row DOM identity when the store order changes", () => {
    const store = makeStore(data);
    const table = () => (
      <StableTable
        rowsStore={store}
        rowOrder={store.getSnapshot().rowOrder}
        columns={columns}
        getRowKey={getRowKey}
      />
    );
    const { rerender } = render(table());
    const alpha = screen.getByText("Alpha").closest("tr");
    const beta = screen.getByText("Beta").closest("tr");
    act(() => store.sync([data[1], data[0]]));
    rerender(table());
    const rows = screen.getAllByRole("row").slice(1);
    expect(rows).toEqual([beta, alpha]);
    expect(rows[0]).toBe(beta);
    expect(rows[1]).toBe(alpha);
  });

  it("uses the custom store key to select the latest row on click and keyboard", () => {
    const store = makeStore(data);
    const onRowClick = vi.fn();
    render(
      <StableTable
        rowsStore={store}
        rowOrder={store.getSnapshot().rowOrder}
        columns={columns}
        getRowKey={getRowKey}
        onRowClick={onRowClick}
      />,
    );
    const updated = { id: 1, name: "Updated" };
    act(() => store.sync([updated, data[1]]));
    const row = screen.getByRole("button", { name: /Updated/ });
    fireEvent.click(row);
    fireEvent.keyDown(row, { key: "Enter" });
    expect(onRowClick).toHaveBeenCalledTimes(2);
    expect(onRowClick).toHaveBeenNthCalledWith(1, updated);
    expect(onRowClick).toHaveBeenNthCalledWith(2, updated);
  });
});

// ── DOM structure ──────────────────────────────────────────────────────────────

describe("StableTable – DOM structure", () => {
  it("wraps table in .table-wrapper div", () => {
    const { container } = renderTable(data);

    expect(container.querySelector(".table-wrapper")).toBeInTheDocument();
  });

  it("applies .responsive-table class to the <table> element", () => {
    const { container } = renderTable(data);

    expect(
      container.querySelector("table.responsive-table"),
    ).toBeInTheDocument();
  });
});

// ── Custom cell renderer ───────────────────────────────────────────────────────

describe("StableTable – custom cell renderer", () => {
  it("renders output from a custom cell function", () => {
    const customColumns: AppColumnDef<Item, unknown>[] = [
      {
        id: "badge",
        header: "Badge",
        accessorFn: (row) => row.name,
        cell: (info) => `★ ${info.getValue()}`,
      },
    ];

    renderTable([{ id: 1, name: "Test" }], customColumns);

    expect(screen.getByText("★ Test")).toBeInTheDocument();
  });

  it("renders JSX from a custom cell function", () => {
    const customColumns: AppColumnDef<Item, unknown>[] = [
      {
        id: "pill",
        header: "Status",
        accessorFn: (row) => row.id,
        cell: (info) => <span data-testid={`pill-${info.getValue()}`}>ok</span>,
      },
    ];

    renderTable(data, customColumns);

    expect(screen.getByTestId("pill-1")).toBeInTheDocument();
    expect(screen.getByTestId("pill-2")).toBeInTheDocument();
  });
});

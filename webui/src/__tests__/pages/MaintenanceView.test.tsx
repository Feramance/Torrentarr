import { useState } from "react";
import {
  maintenanceSections,
  type MaintenanceSection,
} from "../../config/settingsSections";
import { beforeEach, expect, it, vi } from "vitest";
import {
  render,
  act,
  screen,
  fireEvent,
  waitFor,
  within,
} from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { get, set } from "lodash-es";
import { MaintenanceView } from "../../pages/MaintenanceView";
import * as api from "../../api/client";
import type {
  ConfigDocument,
  ConfigSchemaResponse,
  MaintenancePlan,
  MaintenanceStatus,
} from "../../api/types";
import { CONFIG_SCHEMA } from "../../config/configFields.generated";
import { ToastProvider } from "../../context/ToastContext";
import { WebUIProvider } from "../../context/WebUIContext";
import {
  maintenanceOperations,
  maintenanceToolForPath,
} from "../../config/maintenanceOperations";
import {
  configureConfigFields,
  getClientFields,
  getSchemaDefaults,
} from "../../pages/config/configFields";
vi.mock("../../api/client", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../../api/client")>()),
  getConfig: vi.fn(),
  getConfigSchema: vi.fn(),
  updateConfig: vi.fn(),
  getTorrentClients: vi.fn(),
  getMaintenanceStatus: vi.fn(),
  getMaintenanceHistory: vi.fn(),
  previewMaintenance: vi.fn(),
  applyMaintenance: vi.fn(),
  cancelMaintenanceRun: vi.fn().mockResolvedValue(""),
  maintenanceCommand: vi.fn(),
}));
let status: MaintenanceStatus;
let plan: MaintenancePlan;
let document: ConfigDocument;
function MaintenanceHarness(props: Parameters<typeof MaintenanceView>[0]) {
  const [section, setSection] = useState<MaintenanceSection>("Shared Settings");
  return (
    <>
      <nav aria-label="Maintenance sections">
        {maintenanceSections.map((item) => (
          <button key={item} onClick={() => setSection(item)}>
            {item}
          </button>
        ))}
      </nav>
      <MaintenanceView
        {...props}
        section={section}
        onSectionChange={setSection}
      />
    </>
  );
}
function maintenanceTree(props: Parameters<typeof MaintenanceView>[0] = {}) {
  return (
    <ToastProvider>
      <WebUIProvider>
        <MaintenanceHarness {...props} />
      </WebUIProvider>
    </ToastProvider>
  );
}
function show(props: Parameters<typeof MaintenanceView>[0] = {}) {
  return render(maintenanceTree(props));
}
function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}
function openTool(name: string) {
  const tool = maintenanceOperations.find(({ title }) => title === name)!;
  fireEvent.click(
    screen.getByRole("button", { name: tool.category, exact: true }),
  );
  return screen.getByRole("heading", { name, exact: true }).closest("section")!;
}
async function chooseRecycle() {
  const input = screen.getByLabelText(/Outcome after failed repair/);
  await userEvent.click(input);
  const menu = input.ownerDocument.getElementById(
    input.getAttribute("aria-controls")!,
  );
  expect(menu).not.toBeNull();
  await userEvent.click(within(menu!).getByRole("option", { name: "recycle" }));
}
async function loaded() {
  await screen.findByText("Shared configuration");
}
beforeEach(() => {
  vi.clearAllMocks();
  configureConfigFields(CONFIG_SCHEMA as unknown as ConfigSchemaResponse);
  const client = getSchemaDefaults("TorrentClient");
  set(client, "Maintenance.Enabled", true);
  for (const tool of maintenanceOperations) {
    set(client, ["Maintenance", "Operations", tool.operation, "Enabled"], true);
    set(
      client,
      ["Maintenance", "Operations", tool.operation, "ExecutionMode"],
      "manual",
    );
  }
  document = {
    TorrentClient: {
      one: structuredClone(client),
      two: structuredClone(client),
    },
  };
  status = {
    running: false,
    armed: {},
    configurationFingerprint: "fixture",
    operations: maintenanceOperations.map((tool) => ({
      clientInstanceId: "one",
      operation: tool.operation,
      enabled: true,
      executionMode: "manual",
      authorized: false,
      schedule: "",
      nextRun: null,
    })),
  };
  plan = {
    planId: "reviewed",
    configurationFingerprint: "fixture",
    expiresAt: new Date(Date.now() + 60000).toISOString(),
    clientInstanceIds: ["one"],
    operations: ["OrphanScan"],
    actions: [
      {
        id: "file",
        operation: "OrphanScan",
        kind: "QuarantineFile",
        clientInstanceId: "one",
        path: "/downloads/orphan",
        bytes: 4,
        reason: "Not referenced",
        destructive: true,
        requiredCapabilities: [],
      },
    ],
    warnings: [],
    criticalErrors: [],
    candidateCount: 1,
    blockedCount: 0,
    candidateBytes: 4,
    operationResults: [],
  };
  vi.mocked(api.getConfig).mockImplementation(async () =>
    structuredClone(document),
  );
  vi.mocked(api.getConfigSchema).mockResolvedValue(
    CONFIG_SCHEMA as unknown as ConfigSchemaResponse,
  );
  vi.mocked(api.getTorrentClients).mockResolvedValue(
    ["one", "two"].map((id) => ({
      id,
      type: "qbittorrent",
      connected: true,
      capabilities: {},
      managedCategories: [],
    })),
  );
  vi.mocked(api.getMaintenanceStatus).mockImplementation(async () => status);
  vi.mocked(api.getMaintenanceHistory).mockResolvedValue([]);
  vi.mocked(api.maintenanceCommand).mockResolvedValue(status);
  vi.mocked(api.previewMaintenance).mockImplementation(async () => plan);
  vi.mocked(api.updateConfig).mockImplementation(async ({ changes }) => {
    for (const [path, value] of Object.entries(changes))
      set(document, path, value);
    return {
      configReloaded: true,
      reloadType: "hot",
      affectedInstances: [],
    } as Awaited<ReturnType<typeof api.updateConfig>>;
  });
  vi.mocked(api.applyMaintenance).mockResolvedValue({
    runId: "run",
    clientInstanceIds: ["one"],
    trigger: "once",
    startedAt: new Date().toISOString(),
    planned: 1,
    applied: 1,
    skipped: 0,
    failed: 0,
    bytesMoved: 4,
    result: "success",
    errors: [],
  });
});
it.each(["response", "error"])(
  "keeps a fresh preview when an older poll returns an obsolete %s",
  async (outcome) => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
    try {
      show();
      await loaded();
      const check = within(openTool("Orphan-file cleanup")).getByRole(
        "button",
        { name: "Check orphan-file cleanup" },
      );
      await waitFor(() => expect(check).toBeEnabled());
      const old = deferred<MaintenanceStatus>();
      let oldSignal: AbortSignal | undefined;
      vi.mocked(api.getMaintenanceStatus).mockImplementationOnce((signal) => {
        oldSignal = signal;
        return old.promise;
      });
      await act(() => vi.advanceTimersByTimeAsync(10_000));
      expect(api.getMaintenanceStatus).toHaveBeenCalledTimes(2);
      const fresh = { ...status, configurationFingerprint: "fresh" };
      plan.configurationFingerprint = fresh.configurationFingerprint;
      vi.mocked(api.getMaintenanceStatus).mockResolvedValue(fresh);
      fireEvent.click(check);
      await screen.findByText("/downloads/orphan");
      const apply = () =>
        screen.getByRole("button", { name: /Apply reviewed changes/ });
      await waitFor(() => expect(apply()).toBeEnabled());
      await act(async () => {
        if (outcome === "response")
          old.resolve({
            ...status,
            configurationFingerprint: "old",
            operations: [],
          });
        else old.reject(new Error("obsolete maintenance status"));
      });
      expect(screen.getByText("/downloads/orphan")).toBeVisible();
      expect(apply()).toBeEnabled();
      expect(
        screen.queryByText(/obsolete maintenance status/),
      ).not.toBeInTheDocument();
      expect(oldSignal?.aborted).toBe(true);
      const requests = vi.mocked(api.getMaintenanceStatus).mock.calls;
      expect(requests[2][0]).toBeInstanceOf(AbortSignal);
      expect(requests[2][0]).not.toBe(oldSignal);
    } finally {
      vi.useRealTimers();
    }
  },
);

it("does not overlap a slow polling request and discards it when hidden", async () => {
  vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
  try {
    const view = show({ active: true });
    await loaded();
    const check = within(openTool("Orphan-file cleanup")).getByRole("button", {
      name: "Check orphan-file cleanup",
    });
    await waitFor(() => expect(check).toBeEnabled());
    const old = deferred<MaintenanceStatus>();
    let oldSignal: AbortSignal | undefined;
    vi.mocked(api.getMaintenanceStatus).mockImplementationOnce((signal) => {
      oldSignal = signal;
      return old.promise;
    });
    await act(() => vi.advanceTimersByTimeAsync(20_000));
    expect(api.getMaintenanceStatus).toHaveBeenCalledTimes(2);
    expect(oldSignal?.aborted).toBe(false);
    view.rerender(maintenanceTree({ active: false }));
    await act(async () => old.reject(new Error("hidden maintenance status")));
    expect(
      screen.queryByText(/hidden maintenance status/),
    ).not.toBeInTheDocument();
    expect(oldSignal?.aborted).toBe(true);
    await act(() => vi.advanceTimersByTimeAsync(20_000));
    expect(api.getMaintenanceStatus).toHaveBeenCalledTimes(2);
    view.rerender(maintenanceTree({ active: true }));
    await waitFor(() =>
      expect(api.getMaintenanceStatus).toHaveBeenCalledTimes(3),
    );
    expect(check).toBeEnabled();
  } finally {
    vi.useRealTimers();
  }
});

it("cannot restore an older configuration document after a successful maintenance save", async () => {
  const view = show({ active: true });
  await loaded();
  const old = deferred<ConfigDocument>();
  const oldDocument = structuredClone(document);
  view.rerender(maintenanceTree({ active: false }));
  vi.mocked(api.getConfig).mockImplementationOnce(() => old.promise);
  view.rerender(maintenanceTree({ active: true }));
  openTool("Error recovery");
  await chooseRecycle();
  fireEvent.click(screen.getByRole("button", { name: "Save" }));
  await waitFor(() => expect(api.updateConfig).toHaveBeenCalledTimes(1));
  await waitFor(() =>
    expect(screen.getByRole("button", { name: "Save" })).toBeDisabled(),
  );
  await act(async () => old.resolve(oldDocument));
  expect(
    screen.getByText("recycle", { selector: "div[class*=singleValue]" }),
  ).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Save" })).toBeDisabled();
});

it("scopes the maintenance card summary to its client and tool", async () => {
  const result = {
    clientInstanceId: "one",
    operation: "OrphanScan",
    state: "ready",
    examined: 1,
    excluded: 0,
    uninspectable: 0,
    actionable: 1,
    blockedActions: 0,
  } as const;
  const run = {
    runId: "run",
    clientInstanceIds: ["one", "two"],
    trigger: "automatic",
    startedAt: "2026-01-01T00:00:00Z",
    planned: 1,
    applied: 1,
    skipped: 0,
    failed: 0,
    blocked: 0,
    pending: 0,
    bytesMoved: 0,
    result: "success",
    errors: [],
    diagnostics: [],
    operationResults: [result],
  };
  const nextRun = "2026-01-02T00:00:00Z";
  status.operations = status.operations?.map((operation) =>
    operation.operation === "OrphanScan"
      ? { ...operation, executionMode: "automatic", nextRun }
      : operation,
  );
  status.running = true;
  status.currentRun = run;
  vi.mocked(api.getMaintenanceHistory).mockResolvedValue([run]);

  show();
  await loaded();
  const tool = within(openTool("Orphan-file cleanup"));
  expect(tool.getByText("Running", { exact: true })).toBeVisible();
  expect(tool.getByText("success", { exact: true })).toBeVisible();
  expect(tool.getByText("Automatic", { selector: "dd" })).toBeVisible();
  expect(tool.getByText(new Date(nextRun).toLocaleString())).toBeVisible();
  expect(
    tool.getByRole("button", { name: "Check orphan-file cleanup" }),
  ).toBeDisabled();
  expect(tool.getByRole("button", { name: "Shared settings" })).toBeVisible();
  fireEvent.change(screen.getByRole("combobox", { name: "Torrent client" }), {
    target: { value: "two" },
  });
  expect(tool.queryByText("Running", { exact: true })).not.toBeInTheDocument();
  expect(tool.getByText("Not run", { exact: true })).toBeVisible();
});

it("shows concurrent runs and cancels only the selected run", async () => {
  const run = {
    startedAt: "2026-01-01T00:00:00Z",
    trigger: "automatic",
    planned: 1,
    applied: 0,
    skipped: 0,
    failed: 0,
    blocked: 0,
    pending: 0,
    bytesMoved: 0,
    result: "running",
    errors: [],
    diagnostics: [],
    operationResults: [],
  };
  status.running = true;
  status.currentRuns = [
    { ...run, clientInstanceIds: ["one"], runId: "first" },
    { ...run, clientInstanceIds: ["two"], runId: "second" },
  ];

  show();
  await loaded();
  const secondRun = screen.getByText(/Run in progress \(two\)/);
  fireEvent.click(
    within(secondRun).getByRole("button", { name: "Cancel run" }),
  );
  expect(screen.getByText(/Run in progress \(one\)/)).toBeVisible();
  expect(api.cancelMaintenanceRun).toHaveBeenCalledExactlyOnceWith("second");
});

it("shows the selected category without scanning or mutating", async () => {
  show();
  await loaded();
  expect(
    screen.getByRole("region", { name: "Maintenance" }),
  ).toBeInTheDocument();
  for (const category of ["Recovery", "Organization", "Storage"]) {
    fireEvent.click(screen.getByRole("button", { name: category }));
    for (const tool of maintenanceOperations) {
      const title = screen.queryByRole("heading", {
        name: tool.title,
        exact: true,
      });
      if (tool.category === category) {
        expect(title).toBeInTheDocument();
        expect(title).toBeVisible();
      } else {
        expect(title).not.toBeInTheDocument();
      }
    }
  }
  expect(api.previewMaintenance).not.toHaveBeenCalled();
  expect(api.updateConfig).not.toHaveBeenCalled();
  expect(api.maintenanceCommand).not.toHaveBeenCalled();
});

it("shows library and ignored roots together in the hardlink audit", async () => {
  show();
  await loaded();
  const tool = openTool("Hardlink audit");
  const audit = within(tool);
  const advanced = audit
    .getByRole("heading", { name: "Advanced" })
    .closest("section")!;
  const library = audit.getByRole("textbox", { name: "Library roots" });
  const ignored = audit.getByRole("textbox", {
    name: "Ignored hardlink roots",
  });
  expect(library).toBeVisible();
  expect(ignored).toBeVisible();
  expect(
    audit.getByText(/Each library root must exactly match a Torrentarr path/),
  ).toBeVisible();
  expect(
    audit.getByText(/Each ignored root must exactly match a Torrentarr path/),
  ).toBeVisible();
  expect(advanced).not.toContainElement(library);
  expect(advanced).not.toContainElement(ignored);
  const findLinks = audit.getByRole("checkbox", {
    name: "Find links inside library roots",
  });
  expect(findLinks).toBeEnabled();
  expect(findLinks).not.toBeChecked();
  fireEvent.click(findLinks);
  expect(findLinks).toBeChecked();
  expect(
    within(advanced).getByRole("textbox", {
      name: "Maximum library entries per audit",
    }),
  ).toBeVisible();
});
it("shows multiple tools and their advanced fields together", async () => {
  show();
  await loaded();
  const first = openTool("Error recovery");
  const second = openTool("Paused-torrent repair");
  expect(
    within(first).getByText(
      /Recycle can permanently delete files through the torrent client/,
    ),
  ).toBeVisible();
  expect(
    within(first).getByLabelText(/Repair attempts per incident/),
  ).toBeVisible();
  expect(second).toBeVisible();
});
it("assigns every schema field to exactly one tool or shared settings", () => {
  const fields = getClientFields().filter(
    (field) => field.path?.[0] === "Maintenance",
  );
  expect(fields.length).toBeGreaterThan(90);
  for (const field of fields) {
    const owner = maintenanceToolForPath(field.path!);
    if (owner)
      expect(
        maintenanceOperations.filter((tool) => tool.operation === owner),
      ).toHaveLength(1);
  }
});
it("edits one canonical operation control without showing retired fallback fields", async () => {
  set(
    document,
    "TorrentClient.one.Maintenance.Operations.ErrorRecovery.Enabled",
    true,
  );
  show();
  await loaded();
  const recovery = within(openTool("Error recovery"));
  const enablement = recovery.getByRole("checkbox", {
    name: "Operation enablement",
  });
  expect(enablement).toBeChecked();
  expect(recovery.queryByText("Inherit saved settings")).toBeNull();
  expect(
    recovery.queryByLabelText("Enable error recovery (legacy fallback)"),
  ).toBeNull();

  fireEvent.click(enablement);
  fireEvent.click(screen.getByRole("button", { name: "Save" }));

  await waitFor(() =>
    expect(api.updateConfig).toHaveBeenCalledWith({
      changes: {
        "TorrentClient.one.Maintenance.Operations.ErrorRecovery.Enabled": false,
      },
    }),
  );
  expect(api.previewMaintenance).not.toHaveBeenCalled();
});
it("keeps retention controls with the retention tool rather than shared settings", async () => {
  show();
  await loaded();
  expect(screen.queryByLabelText("Recycle retention (days)")).toBeNull();

  const retention = within(openTool("Recycle-bin retention"));
  expect(retention.getByLabelText("Recycle retention (days)")).toBeVisible();
  expect(
    retention.getByText(
      /requires both the recycle bin and expired-file deletion to be enabled/i,
    ),
  ).toBeVisible();
  expect(
    retention.getByText(
      /deleting expired files requires the recycle bin to be enabled/i,
    ),
  ).toBeVisible();
  expect(
    retention.getByLabelText("Allow deletion of expired recycle files"),
  ).toBeVisible();
  expect(retention.queryByText("Operation scope")).not.toBeInTheDocument();
  expect(retention.queryByText("Included categories")).not.toBeInTheDocument();
  expect(retention.queryByText("Excluded tags")).not.toBeInTheDocument();
  expect(
    retention.getByText(/Torrent category and tag filters do not apply/),
  ).toBeVisible();
});
it("checks only the selected tool and applies a reviewed preview once", async () => {
  show();
  await loaded();
  openTool("Orphan-file cleanup");
  fireEvent.click(
    screen.getByRole("button", { name: "Check orphan-file cleanup" }),
  );
  await screen.findByText("/downloads/orphan");
  expect(api.previewMaintenance).toHaveBeenCalledWith(["one"], ["OrphanScan"]);
  fireEvent.click(screen.getByRole("button", { name: "Recovery" }));
  expect(screen.queryByText(/Preview results/)).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole("button", { name: "Storage" }));
  fireEvent.click(
    screen.getByRole("button", { name: /Apply reviewed changes/ }),
  );
  await waitFor(() =>
    expect(api.applyMaintenance).toHaveBeenCalledWith("reviewed", true),
  );
  expect(await screen.findByText(/success: .* changes applied/)).toBeVisible();
});
it("identifies both exact records in a duplicate cleanup preview before apply", async () => {
  plan = {
    ...plan,
    operations: ["DuplicateTorrentCleanup"],
    actions: [
      {
        id: "duplicate",
        operation: "DuplicateTorrentCleanup",
        kind: "RemoveDuplicateEntry",
        clientInstanceId: "one",
        torrentName: "Example candidate",
        torrentHash: "CANDIDATE-HASH",
        reason: "Preserve files",
        bytes: 0,
        destructive: true,
        requiredCapabilities: [],
        arguments: { survivorClient: "two", survivorHash: "RETAINED-HASH" },
      },
    ],
    operationResults: [
      {
        clientInstanceId: "one",
        operation: "DuplicateTorrentCleanup",
        state: "ready",
        examined: 2,
        excluded: 0,
        uninspectable: 0,
        actionable: 1,
        blockedActions: 0,
      },
    ],
  };
  show();
  await loaded();
  openTool("Duplicate torrent reconciliation");
  fireEvent.click(
    screen.getByRole("button", {
      name: "Check duplicate torrent reconciliation",
    }),
  );
  expect(
    await screen.findByText(/Remove record: Example candidate.*CANDIDATE-HASH/),
  ).toBeVisible();
  expect(screen.getByText(/Retain record: two.*RETAINED-HASH/)).toBeVisible();
  expect(
    screen.getByText(/Remove duplicate records: 1 \(files preserved\)/),
  ).toBeVisible();
  expect(
    screen.getByRole("button", { name: /Apply reviewed changes/ }),
  ).toBeEnabled();
  expect(api.applyMaintenance).not.toHaveBeenCalled();
});
it("records inspection progress for a reviewed batch without file changes", async () => {
  plan = {
    ...plan,
    actions: [],
    candidateCount: 0,
    candidateBytes: 0,
    canContinueInspection: true,
  };
  show();
  await loaded();
  openTool("Orphan-file cleanup");
  fireEvent.click(
    screen.getByRole("button", { name: "Check orphan-file cleanup" }),
  );
  const record = await screen.findByRole("button", {
    name: "Record inspection progress",
  });
  expect(record).toBeEnabled();
  fireEvent.click(record);
  await waitFor(() =>
    expect(api.applyMaintenance).toHaveBeenCalledWith("reviewed", true),
  );
  expect(await screen.findByText(/no file changes applied/)).toBeVisible();
});
it.each([
  { canContinueInspection: false },
  { canContinueInspection: true, isDraft: true },
  { canContinueInspection: true, expiresAt: "2000-01-01T00:00:00.000Z" },
  { canContinueInspection: true, criticalErrors: ["Validation failed"] },
])(
  "cannot record an ineligible empty inspection batch (%o)",
  async (override) => {
    plan = {
      ...plan,
      actions: [],
      candidateCount: 0,
      candidateBytes: 0,
      ...override,
    };
    show();
    await loaded();
    openTool("Orphan-file cleanup");
    fireEvent.click(
      screen.getByRole("button", { name: "Check orphan-file cleanup" }),
    );
    await screen.findByRole("heading", {
      name: /Preview results · 0 changes available/,
    });
    const button = await screen.findByRole("button", {
      name: override.canContinueInspection
        ? "Record inspection progress"
        : "Apply reviewed changes",
    });
    expect(button).toBeDisabled();
    expect(api.applyMaintenance).not.toHaveBeenCalled();
  },
);
it("expands failed run diagnostics without breaking the recent runs table", async () => {
  vi.mocked(api.getMaintenanceHistory).mockResolvedValue([
    {
      runId: "failed-run",
      clientInstanceIds: ["one"],
      trigger: "manual",
      startedAt: new Date().toISOString(),
      completedAt: new Date().toISOString(),
      planned: 1,
      applied: 0,
      skipped: 0,
      failed: 1,
      blocked: 0,
      pending: 0,
      operationResults: [],
      diagnostics: [],
      bytesMoved: 0,
      result: "failed",
      errors: [
        "one: OrphanScan: global ownership inventory incomplete; inaccessible mapping /mnt/media/a-very-long-path",
      ],
    },
  ]);
  show();
  await loaded();
  fireEvent.click(screen.getByRole("button", { name: "Recent Runs" }));
  const table = await screen.findByRole("table");
  expect(table).toHaveClass("history-table");
  expect(
    within(table).getByRole("columnheader", { name: "Actions" }),
  ).toHaveClass("history-row-actions");
  expect(
    within(table).getByRole("button", { name: "Copy details" }).closest("td"),
  ).toHaveClass("history-row-actions");
  expect(
    screen.queryByRole("button", { name: "Save" }),
  ).not.toBeInTheDocument();
  expect(
    screen.getByText(/global ownership inventory incomplete/),
  ).toBeVisible();
});

it("displays specific orphan-scan blockers from preview diagnostics", async () => {
  plan = {
    ...plan,
    actions: [],
    candidateCount: 0,
    blockedCount: 1,
    criticalErrors: [
      "Orphan scan blocked for one: Maintenance.PathMappings has no entries; Maintenance.RecycleBin.Enabled is false.",
    ],
  };
  show();
  await loaded();
  openTool("Orphan-file cleanup");
  fireEvent.click(
    screen.getByRole("button", { name: "Check orphan-file cleanup" }),
  );
  expect(
    await screen.findByText(/Maintenance.PathMappings has no entries/),
  ).toBeVisible();
  expect(api.applyMaintenance).not.toHaveBeenCalled();
});

it("locks the maintenance editor while a save is in flight", async () => {
  const gate = deferred<void>();
  vi.mocked(api.updateConfig).mockImplementationOnce(async ({ changes }) => {
    await gate.promise;
    for (const [path, value] of Object.entries(changes))
      set(document, path, value);
    return {
      configReloaded: true,
      reloadType: "hot",
      affectedInstances: [],
    } as Awaited<ReturnType<typeof api.updateConfig>>;
  });
  const view = show();
  await loaded();
  openTool("Error recovery");
  await chooseRecycle();
  try {
    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(api.updateConfig).toHaveBeenCalled());
    expect(screen.getByLabelText(/Outcome after failed repair/)).toBeDisabled();
    expect(
      screen.getByLabelText(/Outcome after failed repair/).closest("fieldset"),
    ).toHaveAttribute("inert");
    view.rerender(maintenanceTree({ requestedClient: { id: "two" } }));
    expect(screen.getByLabelText("Torrent client")).toHaveValue("one");
  } finally {
    gate.resolve();
  }
  await waitFor(() =>
    expect(screen.getByLabelText(/Outcome after failed repair/)).toBeEnabled(),
  );
  await waitFor(() =>
    expect(screen.getByLabelText("Torrent client")).toHaveValue("two"),
  );
  expect(
    screen.getByText("keep", { selector: "div[class*=singleValue]" }),
  ).toBeVisible();
  expect(
    get(document, "TorrentClient.one.Maintenance.ErrorRecovery.Outcome"),
  ).toBe("recycle");
});

it("saves only changed maintenance paths and never executes on save", async () => {
  show();
  await loaded();
  openTool("Error recovery");
  await chooseRecycle();
  fireEvent.click(screen.getByRole("button", { name: "Save" }));
  await waitFor(() =>
    expect(api.updateConfig).toHaveBeenCalledWith({
      changes: {
        "TorrentClient.one.Maintenance.ErrorRecovery.Outcome": "recycle",
      },
    }),
  );
  expect(api.previewMaintenance).not.toHaveBeenCalled();
  expect(api.applyMaintenance).not.toHaveBeenCalled();
  await waitFor(() =>
    expect(screen.getByRole("button", { name: "Save" })).toBeDisabled(),
  );
});
it("preserves a draft when switching clients is cancelled and discards only after confirmation", async () => {
  const confirm = vi.spyOn(window, "confirm").mockReturnValue(false);
  show();
  await loaded();
  openTool("Error recovery");
  await chooseRecycle();
  fireEvent.change(screen.getByLabelText("Torrent client"), {
    target: { value: "two" },
  });
  expect(screen.getByLabelText("Torrent client")).toHaveValue("one");
  confirm.mockReturnValue(true);
  fireEvent.change(screen.getByLabelText("Torrent client"), {
    target: { value: "two" },
  });
  expect(screen.getByLabelText("Torrent client")).toHaveValue("two");
  expect(
    screen.getByText("keep", { selector: "div[class*=singleValue]" }),
  ).toBeInTheDocument();
  confirm.mockRestore();
});
it("selects the client requested by the configuration shortcut", async () => {
  show({ requestedClient: { id: "two" } });
  await loaded();
  expect(screen.getByLabelText("Torrent client")).toHaveValue("two");
});
it("reveals advanced validation errors and does not save invalid settings", async () => {
  show();
  await loaded();
  openTool("Error recovery");
  fireEvent.change(screen.getByLabelText(/Repair attempts per incident/), {
    target: { value: "0" },
  });
  fireEvent.click(screen.getByRole("button", { name: "Storage" }));
  fireEvent.click(screen.getByRole("button", { name: "Save" }));
  expect(api.updateConfig).not.toHaveBeenCalled();
  await waitFor(() =>
    expect(screen.getAllByRole("alert").length).toBeGreaterThan(0),
  );
  expect(screen.getByLabelText(/Repair attempts per incident/)).toHaveFocus();
});
it("keeps unsaved settings after a failed save", async () => {
  vi.mocked(api.updateConfig).mockRejectedValue(new Error("Save failed"));
  show();
  await loaded();
  openTool("Error recovery");
  await chooseRecycle();
  fireEvent.click(screen.getByRole("button", { name: "Save" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("Save failed");
  expect(
    screen.getByText("recycle", { selector: "div[class*=singleValue]" }),
  ).toBeInTheDocument();
});
it("invalidates preview when settings are edited", async () => {
  show();
  await loaded();
  openTool("Orphan-file cleanup");
  fireEvent.click(
    screen.getByRole("button", { name: "Check orphan-file cleanup" }),
  );
  await screen.findByText("/downloads/orphan");
  openTool("Error recovery");
  await chooseRecycle();
  fireEvent.click(screen.getByRole("button", { name: "Storage" }));
  expect(
    screen.getByRole("button", { name: /Apply reviewed changes/ }),
  ).toBeDisabled();
});

it("offers two modes and preserves a schedule hidden in Manual without executing", async () => {
  show();
  await loaded();
  const card = openTool("Error recovery");
  const ui = within(card);
  expect(
    ui.queryByLabelText("Operation schedule (UTC)"),
  ).not.toBeInTheDocument();
  await userEvent.click(ui.getByLabelText("Execution mode"));
  expect(
    within(screen.getByRole("listbox"))
      .getAllByRole("option")
      .map((option) => option.textContent),
  ).toEqual(["Manual", "Automatic"]);
  await userEvent.click(screen.getByRole("option", { name: "Automatic" }));
  const schedule = ui.getByLabelText("Operation schedule (UTC)");
  fireEvent.change(schedule, { target: { value: "" } });
  expect(ui.getByText(/Effective schedule \(UTC\):/)).toHaveTextContent(
    "*/15 * * * *",
  );
  fireEvent.change(schedule, { target: { value: "*/7 * * * *" } });
  await userEvent.click(ui.getByLabelText("Execution mode"));
  await userEvent.click(screen.getByRole("option", { name: "Manual" }));
  expect(
    ui.queryByLabelText("Operation schedule (UTC)"),
  ).not.toBeInTheDocument();
  await userEvent.click(ui.getByLabelText("Execution mode"));
  await userEvent.click(screen.getByRole("option", { name: "Automatic" }));
  expect(ui.getByLabelText("Operation schedule (UTC)")).toHaveValue(
    "*/7 * * * *",
  );
  expect(api.previewMaintenance).not.toHaveBeenCalled();
  expect(api.applyMaintenance).not.toHaveBeenCalled();
  expect(api.maintenanceCommand).not.toHaveBeenCalled();
  expect(screen.queryByText("Authorize session")).not.toBeInTheDocument();
});

it("reveals an invalid schedule even while the tool is Manual", async () => {
  set(
    document,
    "TorrentClient.one.Maintenance.Operations.ErrorRecovery.Schedule",
    "bad schedule",
  );
  show();
  await loaded();
  const card = openTool("Error recovery");
  expect(
    within(card).queryByLabelText("Operation schedule (UTC)"),
  ).not.toBeInTheDocument();
  await chooseRecycle();
  await userEvent.click(screen.getByRole("button", { name: "Save" }));
  expect(
    await within(card).findByLabelText("Operation schedule (UTC)"),
  ).toBeVisible();
  expect(api.updateConfig).not.toHaveBeenCalled();
});

it("distinguishes permanent orphan deletion, blocked operations and mapped diagnostic paths", async () => {
  plan.actions[0].kind = "DeleteOrphanFile";
  plan.actions.push({
    ...plan.actions[0],
    id: "folder",
    path: "/downloads/empty",
    bytes: 0,
    kind: "DeleteEmptyOrphanDirectory",
  });
  plan.operationResults = [
    {
      clientInstanceId: "one",
      operation: "OrphanScan",
      state: "blocked",
      examined: 0,
      excluded: 0,
      uninspectable: 0,
      actionable: 0,
      blockedActions: 0,
    },
  ];
  plan.diagnostics = [
    {
      code: "missing-file",
      clientInstanceId: "one",
      severity: "warning",
      message: "A sidecar is absent.",
      remediation: "Check its download status.",
      affectedFiles: 1,
      affectedTorrents: 1,
      operations: ["OrphanScan"],
      examples: [
        { clientPath: "/downloads/movie.nfo", localPath: "/local/movie.nfo" },
      ],
    },
  ];
  show();
  await loaded();
  openTool("Orphan-file cleanup");
  fireEvent.click(
    screen.getByRole("button", { name: "Check orphan-file cleanup" }),
  );
  expect(
    await screen.findByText(/Permanently delete orphan files: 1 files/),
  ).toBeVisible();
  expect(
    screen.getByText(/Blocked candidate actions: 0.*Blocked operations: 1/),
  ).toBeVisible();
  expect(
    screen.getByText(/Client path:.*downloads.*Local path:.*local/),
  ).toBeVisible();
  expect(
    screen.getByText("Permanently delete orphan file (recycling disabled)"),
  ).toBeVisible();
  expect(screen.getByText(/Remove empty orphan folders: 1/)).toBeVisible();
  expect(screen.getByText("Remove empty orphan folder")).toBeVisible();
  expect(screen.queryByText(/Recycled:/)).not.toBeInTheDocument();
});

import { requestNavigateTab } from "../../utils/navigateTab";
import React from "react";
import { describe, it, expect, vi, beforeEach } from "vitest";
import {
  act,
  render,
  screen,
  fireEvent,
  waitFor,
  within,
} from "@testing-library/react";
import { AppShell } from "../../AppShell";
import { ToastProvider } from "../../context/ToastContext";
import { SearchProvider } from "../../context/SearchContext";
import { WebUIProvider } from "../../context/WebUIContext";
import * as api from "../../api/client";

vi.mock("../../api/client", async (original) => ({
  ...(await original<typeof import("../../api/client")>()),
  getStatus: vi.fn(),
  getIssuesSummary: vi.fn(),
  getTagMigrationStatus: vi.fn(async () => ({
    clients: [],
    unavailableClients: [],
  })),
  getConfig: vi.fn(async () => ({ WebUI: { LiveArr: false } })),
}));
vi.mock("../../pages/ProcessesView", () => ({
  ProcessesView: () => <p>Worker dashboard</p>,
}));
vi.mock("../../pages/ArrCatalogView", () => ({
  ArrCatalogView: () => <input aria-label="catalog filter" />,
}));
vi.mock("../../pages/ConfigView", () => ({
  ConfigView: ({
    clientStatuses,
  }: {
    clientStatuses?: Record<string, unknown>;
  }) => (
    <span data-testid="configured-client-status">
      {clientStatuses ? Object.keys(clientStatuses).join(",") : "unknown"}
    </span>
  ),
}));
const empty = { ready: true, arrs: [], qbitInstances: {} };
const offline = {
  ...empty,
  arrs: [
    {
      name: "Readarr-books",
      category: "shared",
      type: "readarr",
      alive: false,
    },
  ],
  qbitInstances: {
    transmission: { alive: false, host: "offline", port: 9091, version: null },
  },
};
function view(
  initialMeta = { current_version: "6.15.2", is_test_build: false },
) {
  return render(
    <ToastProvider>
      <SearchProvider>
        <WebUIProvider>
          <AppShell
            authRequired={false}
            onSignOut={() => {}}
            initialMeta={initialMeta}
          />
        </WebUIProvider>
      </SearchProvider>
    </ToastProvider>,
  );
}
beforeEach(() => {
  vi.clearAllMocks();
  localStorage.clear();
  vi.mocked(api.getStatus).mockResolvedValue(empty);
  vi.mocked(api.getIssuesSummary).mockResolvedValue({
    available: true,
    activeGroups: 0,
    counts: [],
    pending: [],
  });
});
function saved() {
  window.dispatchEvent(new Event("torrentarr:config-saved"));
}
describe("configured navigation", () => {
  it("shows the commit and Test Build label together", () => {
    view({ current_version: "6.20.0-1+af26a1fb71b9", is_test_build: true });
    expect(
      screen.getByText("v6.20.0-1+af26a1fb71b9 · Test Build"),
    ).toBeInTheDocument();
  });

  it.each([0, 3])(
    "preserves the accessible issue count %i without a zero badge",
    async (count) => {
      vi.mocked(api.getIssuesSummary).mockResolvedValue({
        available: true,
        activeGroups: count,
        counts: [],
        pending: [],
      });
      view();
      const button = await screen.findByRole("button", {
        name: `Issues ${count} active issue groups`,
      });
      const badge = button.querySelector(".issue-count");
      if (count === 0) expect(badge).toBeNull();
      else expect(badge).toHaveTextContent(String(count));
    },
  );

  it("highlights the current child, using its parent only when the child is hidden", async () => {
    view();
    const parent = screen.getByRole("button", {
      name: "Settings",
      exact: true,
    });
    fireEvent.click(parent);
    const child = screen.getByRole("button", { name: "General", exact: true });
    fireEvent.click(child);
    await screen.findByRole("heading", { name: "Settings / General" });
    expect(child).toHaveAttribute("aria-current", "page");
    expect(parent).not.toHaveClass("active");
    fireEvent.click(parent);
    expect(parent).toHaveAttribute("aria-expanded", "false");
    expect(parent).toHaveClass("active");
  });

  it("retains the parent highlight when the active aggregate loses its visible child", async () => {
    const radarrs = [
      { name: "Radarr-HD", category: "movies", type: "radarr" },
      { name: "Radarr-4K", category: "movies4k", type: "radarr" },
    ];
    vi.mocked(api.getStatus).mockResolvedValue({ ...empty, arrs: radarrs });
    view();
    const parent = await screen.findByRole("button", {
      name: "Radarr",
      exact: true,
    });
    fireEvent.click(parent);
    fireEvent.click(
      screen.getByRole("button", { name: "All instances", exact: true }),
    );
    await screen.findByLabelText("catalog filter");
    expect(parent).not.toHaveClass("active");
    vi.mocked(api.getStatus).mockResolvedValue({
      ...empty,
      arrs: [radarrs[0]],
    });
    act(saved);
    await waitFor(() =>
      expect(
        screen.queryByRole("button", { name: "All instances", exact: true }),
      ).not.toBeInTheDocument(),
    );
    expect(parent).toHaveClass("active");
  });

  it("hides every unavailable Arr/client tab while keeping core views", async () => {
    view();
    await waitFor(() => expect(api.getStatus).toHaveBeenCalled());
    for (const name of [
      "Radarr",
      "Sonarr",
      "Lidarr",
      "Readarr",
      "Torrent Overview",
    ])
      expect(
        screen.queryByRole("button", { name, exact: true }),
      ).not.toBeInTheDocument();
    for (const name of ["Processes", "Logs", "Settings"])
      expect(
        screen.getByRole("button", { name, exact: true }),
      ).toBeInTheDocument();
    expect(screen.queryByLabelText("catalog filter")).not.toBeInTheDocument();
  });
  it("shows configured offline instances, retains page state and removes deleted tabs", async () => {
    vi.mocked(api.getStatus).mockResolvedValue(offline);
    view();
    fireEvent.click(await screen.findByRole("button", { name: "Readarr" }));
    fireEvent.click(
      screen.getByRole("button", {
        name: "Readarr-books",
        exact: true,
      }),
    );
    const filter = await screen.findByLabelText("catalog filter");
    fireEvent.change(filter, { target: { value: "Dune" } });
    const scrollTo = vi.spyOn(window, "scrollTo").mockImplementation(() => {});
    Object.defineProperty(window, "scrollY", {
      value: 420,
      configurable: true,
    });
    fireEvent.click(
      screen.getByRole("button", { name: "Processes", exact: true }),
    );
    fireEvent.click(screen.getByRole("button", { name: "Readarr" }));
    fireEvent.click(
      screen.getByRole("button", { name: "Readarr-books", exact: true }),
    );
    expect(screen.getByLabelText("catalog filter")).toHaveValue("Dune");
    expect(scrollTo).toHaveBeenLastCalledWith(0, 420);
    Object.defineProperty(window, "scrollY", { value: 0, configurable: true });
    scrollTo.mockRestore();
    fireEvent.click(screen.getByRole("button", { name: "Torrent Overview" }));
    expect(
      screen.getByRole("button", { name: "transmission", exact: true }),
    ).toBeInTheDocument();
    vi.mocked(api.getStatus).mockRejectedValueOnce(new Error("offline"));
    saved();
    await waitFor(() => expect(api.getStatus).toHaveBeenCalledTimes(3));
    expect(screen.getByRole("button", { name: "Readarr" })).toBeInTheDocument();
    vi.mocked(api.getStatus).mockResolvedValue(empty);
    saved();
    await waitFor(() =>
      expect(
        screen.queryByRole("button", { name: "Readarr" }),
      ).not.toBeInTheDocument(),
    );
    await waitFor(() =>
      expect(screen.getByText("Worker dashboard")).toBeVisible(),
    );
    expect(screen.queryByLabelText("catalog filter")).not.toBeInTheDocument();
  });
});

it("cannot restore removed navigation from a status response superseded by config save", async () => {
  vi.mocked(api.getStatus).mockResolvedValue(offline);
  view();
  expect(await screen.findByRole("button", { name: "Readarr" })).toBeVisible();
  await waitFor(() => expect(api.getStatus).toHaveBeenCalledTimes(2));
  let resolve!: (status: typeof offline) => void;
  let oldSignal: AbortSignal | undefined;
  vi.mocked(api.getStatus).mockImplementationOnce((signal) => {
    oldSignal = signal;
    return new Promise((res) => {
      resolve = res;
    });
  });
  await act(async () => saved());
  vi.mocked(api.getStatus).mockResolvedValue(empty);
  await act(async () => saved());
  await waitFor(() =>
    expect(
      screen.queryByRole("button", { name: "Readarr" }),
    ).not.toBeInTheDocument(),
  );
  await act(async () => resolve(offline));
  expect(
    screen.queryByRole("button", { name: "Readarr" }),
  ).not.toBeInTheDocument();
  expect(
    screen.queryByRole("button", { name: "Torrent Overview" }),
  ).not.toBeInTheDocument();
  expect(oldSignal?.aborted).toBe(true);
});

it("does not clear fresh client status on a superseded request failure", async () => {
  vi.mocked(api.getStatus).mockResolvedValue(offline);
  view();
  expect(await screen.findByRole("button", { name: "Readarr" })).toBeVisible();
  await waitFor(() => expect(api.getStatus).toHaveBeenCalledTimes(2));
  act(() => requestNavigateTab({ tab: "config" }));
  expect(
    await screen.findByTestId("configured-client-status"),
  ).toHaveTextContent("transmission");
  let reject!: (reason: unknown) => void;
  let oldSignal: AbortSignal | undefined;
  vi.mocked(api.getStatus).mockImplementationOnce((signal) => {
    oldSignal = signal;
    return new Promise((_, rej) => {
      reject = rej;
    });
  });
  await act(async () => saved());
  const latest = {
    ...offline,
    qbitInstances: { replacement: offline.qbitInstances.transmission },
  };
  vi.mocked(api.getStatus).mockResolvedValue(latest);
  await act(async () => saved());
  await waitFor(() =>
    expect(screen.getByTestId("configured-client-status")).toHaveTextContent(
      "replacement",
    ),
  );
  await act(async () => reject(new Error("obsolete status")));
  expect(screen.getByTestId("configured-client-status")).toHaveTextContent(
    "replacement",
  );
  expect(oldSignal?.aborted).toBe(true);
});

it("aborts an in-flight navigation refresh on shell unmount", async () => {
  vi.mocked(api.getStatus).mockResolvedValue(offline);
  const screenView = view();
  expect(await screen.findByRole("button", { name: "Readarr" })).toBeVisible();
  await waitFor(() => expect(api.getStatus).toHaveBeenCalledTimes(2));
  let resolve!: (status: typeof offline) => void;
  let signal: AbortSignal | undefined;
  vi.mocked(api.getStatus).mockImplementationOnce((nextSignal) => {
    signal = nextSignal;
    return new Promise((res) => {
      resolve = res;
    });
  });
  await act(async () => saved());
  screenView.unmount();
  expect(signal?.aborted).toBe(true);
  await act(async () => resolve(offline));
});

it("renders the authenticated shell when browser storage is blocked", async () => {
  vi.spyOn(window, "localStorage", "get").mockImplementation(() => {
    throw new Error("blocked");
  });
  try {
    view();
    expect(await screen.findByText("Worker dashboard")).toBeInTheDocument();
  } finally {
    vi.restoreAllMocks();
  }
});

it("opens Display with persisted controls and returns focus on close", async () => {
  view();
  const trigger = screen.getByRole("button", { name: "Display", exact: true });
  trigger.focus();
  fireEvent.click(trigger);
  const dialog = screen.getByRole("dialog", { name: "Display" });
  expect(trigger).toHaveAttribute("aria-expanded", "true");
  expect(dialog).toHaveAttribute("popover");
  fireEvent.click(
    within(dialog).getByRole("button", { name: "Light", exact: true }),
  );
  expect(document.documentElement).toHaveAttribute("data-theme", "light");
  fireEvent.click(
    within(dialog).getByRole("button", { name: "Compact", exact: true }),
  );
  expect(document.querySelector("[data-density]")).toHaveAttribute(
    "data-density",
    "compact",
  );
  fireEvent.click(
    within(dialog).getByRole("button", { name: "Close Display" }),
  );
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  expect(trigger).toHaveAttribute("aria-expanded", "false");
  expect(trigger).toHaveFocus();
});

it("dismisses Display from its trigger or an outside control", () => {
  view();
  const trigger = screen.getByRole("button", { name: "Display", exact: true });
  fireEvent.click(trigger);
  fireEvent.click(trigger);
  expect(
    screen.queryByRole("dialog", { name: "Display" }),
  ).not.toBeInTheDocument();
  expect(trigger).toHaveFocus();

  fireEvent.click(trigger);
  const outside = screen.getByRole("button", { name: "Check Updates" });
  outside.focus();
  fireEvent.click(outside);
  expect(trigger).toHaveAttribute("aria-expanded", "false");
  expect(outside).toHaveFocus();
});

it("opens Display inside the navigation drawer and closes it first on Escape", () => {
  view();
  fireEvent.click(screen.getByRole("button", { name: "Menu", exact: true }));
  const drawer = screen.getByRole("dialog", { name: "Navigation" });
  const trigger = within(drawer).getByRole("button", {
    name: "Display",
    exact: true,
  });
  fireEvent.click(trigger);
  const display = within(drawer).getByRole("dialog", { name: "Display" });
  expect(trigger).toHaveAttribute("aria-expanded", "true");
  fireEvent.keyDown(
    within(display).getByRole("button", { name: "Close Display" }),
    {
      key: "Escape",
    },
  );
  expect(display).not.toBeInTheDocument();
  expect(drawer).toBeInTheDocument();
  expect(document.documentElement.style.overflow).toBe("hidden");
  expect(document.body.style.overflow).toBe("hidden");
  expect(trigger).toHaveAttribute("aria-expanded", "false");
  expect(trigger).toHaveFocus();
});

it.each(["close", "escape", "navigation", "unmount"])(
  "restores scrolling after navigation drawer %s",
  (action) => {
    const rootOverflow = document.documentElement.style.overflow;
    const bodyOverflow = document.body.style.overflow;
    document.documentElement.style.overflow = "auto";
    document.body.style.overflow = "scroll";
    const { unmount } = view();
    try {
      const trigger = screen.getByRole("button", { name: "Menu", exact: true });
      trigger.focus();
      const focus = vi.spyOn(trigger, "focus");
      fireEvent.click(trigger);
      const drawer = screen.getByRole("dialog", { name: "Navigation" });
      expect(document.documentElement.style.overflow).toBe("hidden");
      expect(document.body.style.overflow).toBe("hidden");
      if (action === "unmount") unmount();
      else if (action === "escape")
        fireEvent(drawer, new Event("cancel", { cancelable: true }));
      else
        fireEvent.click(
          within(drawer).getByRole("button", {
            name: action === "close" ? "Close Navigation" : "History",
            exact: true,
          }),
        );
      expect(
        screen.queryByRole("dialog", { name: "Navigation" }),
      ).not.toBeInTheDocument();
      expect(document.documentElement.style.overflow).toBe("auto");
      expect(document.body.style.overflow).toBe("scroll");
      expect(focus).toHaveBeenCalledWith({ preventScroll: true });
    } finally {
      unmount();
      document.documentElement.style.overflow = rootOverflow;
      document.body.style.overflow = bodyOverflow;
    }
  },
);

it("closes the navigation drawer after switching pages and on Escape", async () => {
  view();
  fireEvent.click(screen.getByRole("button", { name: "Menu", exact: true }));
  const dialog = screen.getByRole("dialog", { name: "Navigation" });
  fireEvent.click(
    within(dialog).getByRole("button", { name: "Settings", exact: true }),
  );
  expect(dialog).toBeInTheDocument();
  fireEvent.click(within(dialog).getByRole("button", { name: "General" }));
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  await waitFor(() =>
    expect(
      screen.getByRole("heading", { name: "Settings / General" }),
    ).toHaveFocus(),
  );
  expect(screen.getByRole("button", { name: "General" })).toHaveAttribute(
    "aria-current",
    "page",
  );
  fireEvent.click(screen.getByRole("button", { name: "Menu", exact: true }));
  fireEvent(
    screen.getByRole("dialog", { name: "Navigation" }),
    new Event("cancel", { bubbles: false, cancelable: true }),
  );
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
});

it("expands Arr choices in the drawer before navigating", async () => {
  vi.mocked(api.getStatus).mockResolvedValue({
    ...empty,
    arrs: [
      { name: "Radarr-HD", category: "movies", type: "radarr" },
      { name: "Radarr-4K", category: "movies4k", type: "radarr" },
    ],
  });
  view();
  fireEvent.click(screen.getByRole("button", { name: "Menu", exact: true }));
  const drawer = screen.getByRole("dialog", { name: "Navigation" });
  fireEvent.click(
    await within(drawer).findByRole("button", {
      name: "Radarr",
      exact: true,
    }),
  );
  expect(
    within(drawer).getByRole("button", { name: "All instances" }),
  ).toBeInTheDocument();
  expect(
    screen.getByRole("dialog", { name: "Navigation" }),
  ).toBeInTheDocument();
  expect(screen.getByRole("heading", { name: "Processes" })).toBeVisible();
  fireEvent.click(within(drawer).getByRole("button", { name: "Radarr-4K" }));
  expect(
    screen.queryByRole("dialog", { name: "Navigation" }),
  ).not.toBeInTheDocument();
  expect(
    await screen.findByRole("heading", { name: "Radarr / Radarr-4K" }),
  ).toBeVisible();
});

it("no longer shows a Help menu in the app bar", () => {
  view();
  expect(
    screen.queryByRole("button", { name: "Help", exact: true }),
  ).not.toBeInTheDocument();
});

it("collapses the desktop navigation to an icon rail", () => {
  view();
  const shell = document.querySelector(".console-shell");
  const trigger = screen.getByRole("button", {
    name: "Collapse navigation",
  });
  expect(trigger).toHaveAttribute("aria-controls", "app-navigation");
  expect(trigger).toHaveAttribute("aria-expanded", "true");
  fireEvent.click(trigger);
  expect(shell).toHaveAttribute("data-nav", "collapsed");
  expect(
    screen.getByRole("button", { name: "Expand navigation" }),
  ).toHaveAttribute("aria-expanded", "false");
  fireEvent.click(screen.getByRole("button", { name: "Expand navigation" }));
  expect(shell).toHaveAttribute("data-nav", "expanded");
  expect(trigger).toHaveAttribute("aria-expanded", "true");
});

it("expands the rail for instance selection and collapses after choosing", async () => {
  vi.mocked(api.getStatus).mockResolvedValue({
    ...empty,
    arrs: [
      { name: "Radarr-HD", category: "movies", type: "radarr" },
      { name: "Radarr-4K", category: "movies4k", type: "radarr" },
    ],
  });
  view();
  const shell = document.querySelector(".console-shell");
  await screen.findByRole("button", { name: "Radarr" });
  fireEvent.click(screen.getByRole("button", { name: "Collapse navigation" }));
  fireEvent.click(screen.getByRole("button", { name: "Radarr", exact: true }));
  expect(shell).toHaveAttribute("data-nav", "expanded");
  expect(screen.getByRole("button", { name: "Radarr-4K" })).toBeInTheDocument();
  expect(screen.getByRole("heading", { name: "Processes" })).toBeVisible();
  fireEvent.click(screen.getByRole("button", { name: "Radarr-4K" }));
  expect(shell).toHaveAttribute("data-nav", "collapsed");
  expect(
    await screen.findByRole("heading", { name: "Radarr / Radarr-4K" }),
  ).toBeVisible();
});

it("collapses an expanded Arr section when leaving that view", async () => {
  vi.mocked(api.getStatus).mockResolvedValue({
    ...empty,
    arrs: [
      { name: "Radarr-HD", category: "movies", type: "radarr" },
      { name: "Radarr-4K", category: "movies4k", type: "radarr" },
    ],
  });
  view();
  const disclosure = await screen.findByRole("button", {
    name: "Radarr",
  });
  fireEvent.click(disclosure);
  expect(screen.getByRole("button", { name: "Radarr-4K" })).toBeInTheDocument();
  fireEvent.click(
    screen.getByRole("button", { name: "Processes", exact: true }),
  );
  expect(disclosure).toHaveAttribute("aria-expanded", "false");
  expect(
    screen.queryByRole("button", { name: "Radarr-4K" }),
  ).not.toBeInTheDocument();
});

it("provides Wiki, GitHub and OpenAPI links on desktop and in the drawer", () => {
  view();
  const resources = screen.getByLabelText("Project resources");
  const wiki = within(resources).getByRole("link", { name: /Wiki/ });
  expect(wiki).toHaveAttribute(
    "href",
    "https://feramance.github.io/Torrentarr/",
  );
  expect(wiki).toHaveAttribute("target", "_blank");
  expect(
    within(resources).getByRole("link", { name: /GitHub/ }),
  ).toHaveAttribute("href", "https://github.com/Feramance/Torrentarr");
  expect(
    within(resources).getByRole("link", { name: /OpenAPI/ }),
  ).toHaveAttribute("href", "/web/docs");
  fireEvent.click(screen.getByRole("button", { name: "Menu", exact: true }));
  const drawer = screen.getByRole("dialog", { name: "Navigation" });
  expect(
    within(drawer).getByRole("link", { name: /Wiki/ }),
  ).toBeInTheDocument();
  expect(within(drawer).getByRole("link", { name: /GitHub/ })).toHaveAttribute(
    "rel",
    "noopener noreferrer",
  );
  expect(within(drawer).getByRole("link", { name: /OpenAPI/ })).toHaveAttribute(
    "rel",
    "noopener noreferrer",
  );
});

it("clears a stale client focus when Arr navigation requests all clients", async () => {
  vi.mocked(api.getStatus).mockResolvedValue(offline);
  view();
  fireEvent.click(
    await screen.findByRole("button", { name: "Torrent Overview" }),
  );
  await screen.findByRole("button", { name: "transmission", exact: true });
  sessionStorage.setItem("torrentarr:focusQbitInstance", "stale");
  window.dispatchEvent(
    new CustomEvent("qbitrr:navigate-tab", {
      detail: { tab: "qbittorrent", qbitCategory: "shared" },
    }),
  );
  expect(sessionStorage.getItem("torrentarr:focusQbitInstance")).toBeNull();
  expect(sessionStorage.getItem("qbitrr:focusQbitCategory")).toBe("shared");
  sessionStorage.clear();
});

it("expands configured instances in the main navigation without replacing the active view", async () => {
  vi.mocked(api.getStatus).mockResolvedValue({
    ...empty,
    arrs: [
      { name: "Radarr-HD", category: "movies", type: "radarr" },
      { name: "Radarr-4K", category: "movies4k", type: "radarr" },
    ],
  });
  view();
  const disclosure = await screen.findByRole("button", {
    name: "Radarr",
  });
  expect(disclosure).toHaveAttribute("aria-expanded", "false");
  fireEvent.click(disclosure);
  expect(disclosure).toHaveAttribute("aria-expanded", "true");
  expect(screen.getByText("Worker dashboard")).toBeVisible();
  fireEvent.click(screen.getByRole("button", { name: "Radarr-4K" }));
  expect(screen.getByRole("button", { name: "Radarr-4K" })).toHaveAttribute(
    "aria-current",
    "page",
  );
  expect(
    screen.getByRole("button", { name: "All instances" }),
  ).toBeInTheDocument();
});

it("keeps only one navigation section expanded at a time", async () => {
  vi.mocked(api.getStatus).mockResolvedValue({
    ...empty,
    arrs: [
      { name: "Radarr-HD", category: "movies", type: "radarr" },
      { name: "Radarr-4K", category: "movies4k", type: "radarr" },
    ],
    qbitInstances: {
      "qBit-home": { alive: true, host: "fixture", port: 1, version: null },
      "qBit-seedbox": {
        alive: true,
        host: "fixture",
        port: 2,
        version: null,
      },
    },
  });
  view();
  const radarr = await screen.findByRole("button", { name: "Radarr" });
  fireEvent.click(radarr);
  expect(screen.getByRole("button", { name: "Radarr-4K" })).toBeInTheDocument();

  const clients = screen.getByRole("button", {
    name: "Torrent Overview",
  });
  fireEvent.click(clients);
  expect(radarr).toHaveAttribute("aria-expanded", "false");
  expect(
    screen.queryByRole("button", { name: "Radarr-4K" }),
  ).not.toBeInTheDocument();
  expect(screen.getByRole("button", { name: "qBit-home" })).toBeInTheDocument();

  fireEvent.click(screen.getByRole("button", { name: "Radarr", exact: true }));
  expect(clients).toHaveAttribute("aria-expanded", "false");
  expect(screen.getByRole("button", { name: "Radarr-4K" })).toBeInTheDocument();
});

it("shows a collapsed section for a single configured instance", async () => {
  vi.mocked(api.getStatus).mockResolvedValue({
    ...empty,
    arrs: [{ name: "Radarr-HD", category: "movies", type: "radarr" }],
    qbitInstances: {
      "qBit-home": { alive: true, host: "fixture", port: 1, version: null },
    },
  });
  view();
  const radarr = await screen.findByRole("button", { name: "Radarr" });
  const clients = screen.getByRole("button", {
    name: "Torrent Overview",
  });
  expect(radarr).toHaveAttribute("aria-expanded", "false");
  expect(clients).toHaveAttribute("aria-expanded", "false");
  expect(
    screen.queryByRole("button", { name: "Radarr-HD", exact: true }),
  ).not.toBeInTheDocument();

  fireEvent.click(radarr);
  expect(radarr).toHaveAttribute("aria-expanded", "true");
  expect(
    screen.getByRole("button", { name: "Radarr-HD", exact: true }),
  ).toBeInTheDocument();
  expect(
    screen.queryByRole("button", { name: "All instances" }),
  ).not.toBeInTheDocument();

  fireEvent.click(
    screen.getByRole("button", { name: "Radarr-HD", exact: true }),
  );
  expect(await screen.findByLabelText("catalog filter")).toBeInTheDocument();
  expect(
    screen.getByRole("heading", { name: "Radarr / Radarr-HD" }),
  ).toBeVisible();
});

it("reveals Settings from the icon rail and opens General from the number shortcut", async () => {
  view();
  fireEvent.click(screen.getByRole("button", { name: "Collapse navigation" }));
  const settings = screen.getByRole("button", { name: "Settings" });
  expect(settings).toHaveAttribute("aria-expanded", "false");
  fireEvent.click(settings);
  expect(
    screen.getByRole("button", { name: "Collapse navigation" }),
  ).toBeInTheDocument();
  expect(settings).toHaveAttribute("aria-expanded", "true");
  fireEvent.click(screen.getByRole("button", { name: "Interface & Access" }));
  expect(
    await screen.findByRole("heading", {
      name: "Settings / Interface & Access",
    }),
  ).toBeInTheDocument();
  fireEvent.keyDown(window, { key: "5" });
  expect(
    await screen.findByRole("heading", { name: "Settings / General" }),
  ).toBeInTheDocument();
});

it("maps legacy navigation events to the corresponding Settings sections", async () => {
  view();
  act(() => requestNavigateTab({ tab: "config" }));
  expect(
    await screen.findByRole("heading", { name: "Settings / General" }),
  ).toBeInTheDocument();
  act(() => requestNavigateTab({ tab: "maintenance", manageClientId: "one" }));
  expect(
    await screen.findByRole("heading", {
      name: "Maintenance / Shared Settings",
    }),
  ).toBeInTheDocument();
  expect(
    screen.getByRole("button", { name: "Shared Settings" }),
  ).toHaveAttribute("aria-current", "page");
});

it("opens Maintenance as a sibling of Settings from the mobile drawer and keyboard", async () => {
  view();
  fireEvent.click(screen.getByRole("button", { name: "Menu", exact: true }));
  const drawer = within(screen.getByRole("dialog", { name: "Navigation" }));
  const maintenance = drawer.getByRole("button", {
    name: "Maintenance",
    exact: true,
  });
  const settings = drawer.getByRole("button", {
    name: "Settings",
    exact: true,
  });
  expect(maintenance.closest(".nav-entry")?.parentElement).toBe(
    settings.closest(".nav-entry")?.parentElement,
  );
  fireEvent.click(maintenance);
  expect(settings).toHaveAttribute("aria-expanded", "false");
  expect(maintenance).toHaveAttribute("aria-expanded", "true");
  fireEvent.click(drawer.getByRole("button", { name: "Recent Runs" }));
  expect(
    await screen.findByRole("heading", { name: "Maintenance / Recent Runs" }),
  ).toHaveFocus();
  expect(screen.getByRole("button", { name: "Recent Runs" })).toHaveAttribute(
    "aria-current",
    "page",
  );
  fireEvent.keyDown(window, { key: "6" });
  expect(
    await screen.findByRole("heading", {
      name: "Maintenance / Shared Settings",
    }),
  ).toBeVisible();
});

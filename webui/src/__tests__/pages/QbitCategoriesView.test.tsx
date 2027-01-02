import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import { TORRENT_AGGREGATE_SELECTION } from "../../hooks/useInstanceSelection";
import { QbitCategoriesView } from "../../pages/QbitCategoriesView";
import { ToastProvider } from "../../context/ToastContext";
import { WebUIProvider } from "../../context/WebUIContext";
import * as api from "../../api/client";
import type {
  QbitOverviewCategory,
  QbitTorrentOverview,
} from "../../api/types";

vi.mock("../../api/client", () => ({
  getConfig: vi.fn(),
  updateConfig: vi.fn(),
  getStatus: vi.fn(),
  getQbitOverview: vi.fn(),
  getQbitTorrentPage: vi.fn(),
  getTransferHistory: vi.fn(async () => ({ series: [] })),
}));
const torrent = (
  name = "Example",
  state = "stalledUP",
): QbitTorrentOverview => ({
  hash: name,
  name,
  category: "movies",
  state,
  tags: ["private"],
  progress: 1,
  priority: 1,
  eta: 0,
  availability: 2,
  size: 1024,
  totalSize: 1024,
  downloaded: 1024,
  uploaded: 2048,
  amountLeft: 0,
  ratio: 2,
  dlspeed: 0,
  upspeed: 12,
  numSeeds: 1,
  numLeechs: 2,
  numComplete: 3,
  numIncomplete: 4,
  addedOn: 1700000000,
  completionOn: 1700000001,
  seedingTime: 3600,
  timeActive: 3600,
  lastActivity: 1700000002,
  ratioLimit: -1,
  seedingTimeLimit: -1,
  dlLimit: -1,
  upLimit: -1,
});
const category = (): QbitOverviewCategory => ({
  category: "movies",
  qbitInstance: "qBit-home",
  managedBy: "arr",
  arrName: "Radarr-1080",
  torrentCount: 2,
  seedingCount: 1,
  totalSize: 2048,
  avgRatio: 2,
  avgSeedingTime: 3600,
  seedingConfig: {
    maxRatio: 2,
    maxTime: 86400,
    removeMode: 3,
    downloadLimit: -1,
    uploadLimit: -1,
  },
  torrents: [torrent(), torrent("Downloading", "downloading")],
});
function view(active = true) {
  return render(
    <ToastProvider>
      <WebUIProvider>
        <QbitCategoriesView active={active} />
      </WebUIProvider>
    </ToastProvider>,
  );
}
beforeEach(() => {
  vi.resetAllMocks();
  sessionStorage.clear();
  vi.mocked(api.getConfig).mockResolvedValue({ WebUI: { LiveArr: false } });
  vi.mocked(api.getStatus).mockResolvedValue({
    qbitInstances: {
      "qBit-home": { alive: true, host: "localhost", port: 8080, version: "5" },
    },
    arrs: [],
  });
  vi.mocked(api.getQbitOverview).mockImplementation(
    async (_client, options) => {
      const torrents =
        options?.search === "Example" ? [torrent()] : category().torrents;
      return {
        instances: ["qBit-home"],
        categories: [
          { ...category(), torrentCount: torrents.length, torrents: [] },
        ],
        ready: true,
      };
    },
  );
  vi.mocked(api.getQbitTorrentPage).mockImplementation(
    async (_client, _category, page, search) => {
      const torrents = search === "Example" ? [torrent()] : category().torrents;
      return {
        torrents,
        page,
        total: torrents.length,
        pageSize: 50,
        observation: { observedAt: null, scanIntervalSeconds: 30, error: null },
      };
    },
  );
});
describe("torrent overview parity", () => {
  it.each(["aggregate", "all"])(
    "treats a configured client named %s as a real scope",
    async (id) => {
      const names = ["aggregate", "all", "qBit-é"];
      vi.mocked(api.getStatus).mockResolvedValue({
        ready: true,
        arrs: [],
        qbitInstances: Object.fromEntries(
          names.map((name) => [
            name,
            { alive: true, host: "fixture", port: 1, version: null },
          ]),
        ),
      });
      vi.mocked(api.getQbitOverview).mockImplementation(async (instance) => ({
        ready: true,
        instances: names,
        categories: names
          .filter((name) => !instance || name === instance)
          .map((name) => ({ ...category(), qbitInstance: name })),
      }));
      render(
        <ToastProvider>
          <WebUIProvider>
            <QbitCategoriesView active selectedInstance={id} />
          </WebUIProvider>
        </ToastProvider>,
      );
      await waitFor(() =>
        expect(api.getQbitOverview).toHaveBeenLastCalledWith(
          id,
          { summaryOnly: true, search: "" },
          expect.any(AbortSignal),
        ),
      );
      await waitFor(() =>
        expect(api.getTransferHistory).toHaveBeenLastCalledWith(id, "24h"),
      );
      expect(
        await screen.findAllByRole("button", { name: /movies.*Arr/ }),
      ).toHaveLength(1);
    },
  );

  it("refreshes transfer history when live updates are disabled", async () => {
    view();
    await waitFor(() => expect(api.getTransferHistory).toHaveBeenCalled());
    const refresh = await screen.findByRole("button", { name: "Refresh" });
    await waitFor(() => expect(refresh).toBeEnabled());
    vi.mocked(api.getTransferHistory).mockClear();
    fireEvent.click(refresh);
    await waitFor(() =>
      expect(api.getTransferHistory).toHaveBeenCalledTimes(1),
    );
  });

  it("loads the only configured instance instead of the aggregate view", async () => {
    view();
    await waitFor(() =>
      expect(api.getQbitOverview).toHaveBeenCalledWith(
        "qBit-home",
        {
          summaryOnly: true,
          search: "",
        },
        expect.any(AbortSignal),
      ),
    );
    expect(screen.queryByText(/All qBittorrent/)).not.toBeInTheDocument();
  });
  it("expands a category into torrent metrics and retains aggregate statistics", async () => {
    view();
    fireEvent.click(await screen.findByRole("button", { name: /movies.*Arr/ }));
    expect(await screen.findByText("Example")).toBeInTheDocument();
    expect(screen.getAllByText("Seeding time").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Peers").length).toBeGreaterThan(0);
    expect(screen.getAllByText("private").length).toBe(2);
    expect(screen.getByText(/Average ratio 2.00/)).toBeInTheDocument();
  });
  it("shows unknown average seed time for legacy inventory without native evidence", async () => {
    vi.mocked(api.getQbitOverview).mockResolvedValue({
      ready: true,
      instances: ["qBit-home"],
      categories: [{ ...category(), avgSeedingTime: -1, torrents: [] }],
    });
    view();
    fireEvent.click(await screen.findByRole("button", { name: /movies.*Arr/ }));
    expect(
      await screen.findByText(/Average seed time Unknown/),
    ).toBeInTheDocument();
  });
  it("loads category pages only when expanded and keeps full totals", async () => {
    vi.mocked(api.getQbitOverview).mockResolvedValue({
      ready: true,
      instances: ["qBit-home"],
      categories: [{ ...category(), torrentCount: 601, torrents: [] }],
    });
    vi.mocked(api.getQbitTorrentPage).mockImplementation(
      async (_client, _category, page) => ({
        torrents: [torrent(page === 0 ? "First result" : "Next result")],
        total: 601,
        pageSize: 50,
        page,
        observation: { observedAt: null, scanIntervalSeconds: 30, error: null },
      }),
    );
    view();
    const categoryButton = await screen.findByRole("button", {
      name: /movies.*601 torrents/,
    });
    expect(api.getQbitTorrentPage).not.toHaveBeenCalled();
    fireEvent.click(categoryButton);
    expect(await screen.findByText("First result")).toBeVisible();
    expect(screen.getByRole("button", { name: "Previous" })).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Next" }));
    expect(await screen.findByText("Next result")).toBeVisible();
    expect(screen.getByText(/Page 2 of 13/)).toBeVisible();
  });
  it("searches torrent names and recalculates the visible category summary", async () => {
    view();
    await screen.findByRole("button", { name: /movies.*Arr/ });
    fireEvent.change(screen.getByLabelText("Search"), {
      target: { value: "Example" },
    });
    const section = await screen.findByRole("button", {
      name: /movies.*Arr.*1 torrent/,
    });
    fireEvent.click(section);
    expect(await screen.findByText("Example")).toBeInTheDocument();
    expect(screen.queryByText("Downloading")).not.toBeInTheDocument();
  });
  it("handles mixed subcategory policies without crashing", async () => {
    vi.mocked(api.getQbitOverview).mockResolvedValue({
      instances: ["qBit-home"],
      categories: [{ ...category(), seedingConfig: null }],
      ready: true,
    });
    view();
    expect(
      await screen.findByText("Mixed seeding policies"),
    ).toBeInTheDocument();
  });
  it("shows a useful empty state when no clients are configured", async () => {
    vi.mocked(api.getStatus).mockResolvedValue({ qbitInstances: {}, arrs: [] });
    vi.mocked(api.getQbitOverview).mockResolvedValue({
      instances: [],
      categories: [],
      ready: true,
    });
    view();
    expect(
      await screen.findByText(/No torrent clients found/),
    ).toBeInTheDocument();
  });
  it("does not fetch an inactive overview", async () => {
    view(false);
    await waitFor(() => expect(api.getConfig).toHaveBeenCalled());
    expect(api.getStatus).not.toHaveBeenCalled();
    expect(api.getQbitOverview).not.toHaveBeenCalled();
  });
});

it("keeps server totals when a category search matches a truncated list", async () => {
  vi.mocked(api.getQbitOverview).mockResolvedValue({
    ready: true,
    instances: ["qBit-home"],
    categories: [{ ...category(), torrentCount: 900, seedingCount: 800 }],
  });
  view();
  await screen.findByRole("button", { name: /movies.*Arr/ });
  fireEvent.change(screen.getByLabelText("Search"), {
    target: { value: "movies" },
  });
  await waitFor(() =>
    expect(api.getQbitOverview).toHaveBeenLastCalledWith(
      "qBit-home",
      { summaryOnly: true, search: "movies" },
      expect.any(AbortSignal),
    ),
  );
  expect(
    await screen.findByRole("button", { name: /movies.*900 torrents/ }),
  ).toBeVisible();
});
it("fetches the newly selected instance while an old overview is pending", async () => {
  vi.mocked(api.getStatus).mockResolvedValue({
    arrs: [],
    qbitInstances: {
      "qBit-home": { alive: true, host: "home", port: 1, version: "5" },
      "qBit-remote": { alive: true, host: "remote", port: 2, version: "5" },
    },
  });
  let old!: (value: Awaited<ReturnType<typeof api.getQbitOverview>>) => void;
  vi.mocked(api.getQbitOverview).mockImplementation((instance) =>
    instance === "qBit-remote"
      ? Promise.resolve({
          ready: true,
          instances: [],
          categories: [
            {
              ...category(),
              category: "remote-only",
              qbitInstance: "qBit-remote",
            },
          ],
        })
      : new Promise((resolve) => {
          old = resolve;
        }),
  );
  const { rerender } = view();
  await waitFor(() => expect(api.getQbitOverview).toHaveBeenCalled());
  rerender(
    <ToastProvider>
      <WebUIProvider>
        <QbitCategoriesView active selectedInstance="qBit-remote" />
      </WebUIProvider>
    </ToastProvider>,
  );
  await screen.findByRole("button", { name: /remote-only/ });
  await act(async () =>
    old({ ready: true, instances: [], categories: [category()] }),
  );
  expect(
    screen.queryByRole("button", { name: /movies.*Arr/ }),
  ).not.toBeInTheDocument();
});

it("clears an old search and opens shared categories across all clients", async () => {
  vi.mocked(api.getStatus).mockResolvedValue({
    ready: true,
    arrs: [],
    qbitInstances: {
      "qBit-home": { alive: true, host: "fixture", port: 1, version: null },
      "qBit-remote": { alive: false, host: "fixture", port: 2, version: null },
    },
  });
  vi.mocked(api.getQbitOverview).mockImplementation(async (instance) => ({
    ready: true,
    instances: ["qBit-home", "qBit-remote"],
    categories: [
      { ...category(), qbitInstance: "qBit-home" },
      { ...category(), qbitInstance: "qBit-remote" },
    ].filter((cat) => !instance || cat.qbitInstance === instance),
  }));
  const node = (active: boolean, selectedInstance = "qBit-home") => (
    <ToastProvider>
      <WebUIProvider>
        <QbitCategoriesView
          active={active}
          selectedInstance={selectedInstance}
        />
      </WebUIProvider>
    </ToastProvider>
  );
  const result = render(node(true));
  await screen.findAllByRole("button", { name: /movies.*Arr/ });
  fireEvent.change(screen.getByLabelText("Search"), {
    target: { value: "not-a-match" },
  });
  result.rerender(node(false));
  sessionStorage.setItem("qbitrr:focusQbitCategory", "movies");
  sessionStorage.removeItem("torrentarr:focusQbitInstance");
  result.rerender(node(true, TORRENT_AGGREGATE_SELECTION));
  await waitFor(() => expect(screen.getByLabelText("Search")).toHaveValue(""));
  expect(screen.queryByLabelText("Instance")).not.toBeInTheDocument();
  await waitFor(() => {
    const buttons = screen.getAllByRole("button", { name: /movies.*Arr/ });
    expect(buttons).toHaveLength(2);
    for (const button of buttons)
      expect(button).toHaveAttribute("aria-expanded", "true");
  });
});

function overview(count: number, name = "movies", instance = "qBit-home") {
  const summary = {
    instance,
    torrentCount: count,
    totalSize: count * 1024,
    downloading: 0,
    seeding: count,
    stopped: 0,
    other: 0,
  };
  return {
    ready: true,
    instances: [instance],
    categories: [
      {
        ...category(),
        category: name,
        qbitInstance: instance,
        torrentCount: count,
        torrents: [],
      },
    ],
    summaries: [summary],
    matchingSummaries: [summary],
  };
}

it("does not present earlier query counts or pages while a new query is pending or unavailable", async () => {
  let reject!: (error: Error) => void;
  vi.mocked(api.getQbitOverview).mockImplementation((_client, options) =>
    options?.search
      ? new Promise((_resolve, failure) => {
          reject = failure;
        })
      : Promise.resolve(overview(42)),
  );
  const { container } = view();
  fireEvent.click(
    await screen.findByRole("button", { name: /movies.*42 torrents/ }),
  );
  await screen.findByText("Example");
  const summary = container.querySelector(".arr-catalog-summary")!;
  expect(summary).toHaveTextContent("Torrents42");

  fireEvent.change(screen.getByLabelText("Search"), {
    target: { value: "new search" },
  });
  expect(
    screen.queryByRole("button", { name: /movies.*42 torrents/ }),
  ).not.toBeInTheDocument();
  expect(screen.queryByText("Example")).not.toBeInTheDocument();
  expect(summary).not.toHaveTextContent("Torrents42");
  await waitFor(() => expect(reject).toBeTypeOf("function"));
  expect(screen.getByText("Loading torrent overview…")).toBeVisible();
  await act(async () => reject(new Error("New search unavailable")));
  expect(await screen.findByText("New search unavailable")).toBeVisible();
  expect(
    screen.queryByRole("button", { name: /movies.*42 torrents/ }),
  ).not.toBeInTheDocument();
  expect(summary).not.toHaveTextContent("Torrents42");
  expect(
    screen.queryByText("No categories or torrents match your search"),
  ).not.toBeInTheDocument();

  vi.mocked(api.getQbitOverview).mockResolvedValue(
    overview(3, "new search results"),
  );
  fireEvent.click(screen.getByRole("button", { name: "Retry" }));
  expect(
    await screen.findByRole("button", {
      name: /new search results.*3 torrents/,
    }),
  ).toBeVisible();
  expect(summary).toHaveTextContent("Torrents3");
});

it("keeps current filter data available during a same-scope refresh failure", async () => {
  vi.mocked(api.getQbitOverview).mockResolvedValue(overview(42));
  view();
  const section = await screen.findByRole("button", {
    name: /movies.*42 torrents/,
  });
  let reject!: (error: Error) => void;
  vi.mocked(api.getQbitOverview).mockImplementation(
    () =>
      new Promise((_resolve, failure) => {
        reject = failure;
      }),
  );
  fireEvent.click(screen.getByRole("button", { name: "Refresh" }));
  expect(section).toBeVisible();
  await act(async () => reject(new Error("Refresh unavailable")));
  expect(await screen.findByText(/Refresh unavailable/)).toBeVisible();
  expect(section).toBeVisible();
});

it.each([false, true])(
  "ignores a superseded torrent-client status response (failed=%s)",
  async (fails) => {
    const status = (instance: string) => ({
      arrs: [],
      qbitInstances: {
        [instance]: { alive: true, host: "fixture", port: 1, version: "5" },
      },
    });
    let resolve!: (value: Awaited<ReturnType<typeof api.getStatus>>) => void;
    let reject!: (error: Error) => void;
    vi.mocked(api.getStatus).mockImplementationOnce(
      () =>
        new Promise((ok, failure) => {
          resolve = ok;
          reject = failure;
        }),
    );
    vi.mocked(api.getStatus).mockResolvedValue(status("qBit-remote"));
    vi.mocked(api.getQbitOverview).mockImplementation(async (instance) =>
      overview(1, `${instance} movies`, instance),
    );
    view();
    await waitFor(() => expect(resolve).toBeTypeOf("function"));
    fireEvent.click(screen.getByRole("button", { name: "Refresh" }));
    await screen.findByRole("button", { name: /qBit-remote movies/ });
    await act(async () => {
      if (fails) reject(new Error("Old status unavailable"));
      else resolve(status("qBit-obsolete"));
    });
    expect(
      screen.queryByText("Old status unavailable"),
    ).not.toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: /qBit-remote movies/ }),
    ).toBeVisible();
    expect(api.getQbitOverview).not.toHaveBeenCalledWith(
      "qBit-obsolete",
      expect.anything(),
      expect.any(AbortSignal),
    );
  },
);

it("cancels a superseded query and does not restore its results or errors when returning to its scope", async () => {
  vi.mocked(api.getQbitOverview).mockResolvedValue(overview(42));
  view();
  await screen.findByRole("button", { name: /movies.*42 torrents/ });
  let firstSignal: AbortSignal | undefined;
  let reject!: (error: Error) => void;
  vi.mocked(api.getQbitOverview).mockImplementationOnce(
    (_client, _options, signal) => {
      firstSignal = signal;
      return new Promise((_resolve, failure) => {
        reject = failure;
      });
    },
  );
  vi.mocked(api.getQbitOverview).mockResolvedValue(
    overview(7, "latest movies"),
  );
  const search = screen.getByLabelText("Search");
  fireEvent.change(search, { target: { value: "old query" } });
  await waitFor(() => expect(firstSignal).toBeDefined());
  fireEvent.change(search, { target: { value: "different query" } });
  await screen.findByRole("button", { name: /latest movies.*7 torrents/ });
  expect(firstSignal?.aborted).toBe(true);
  vi.mocked(api.getQbitOverview).mockResolvedValue(
    overview(3, "current movies"),
  );
  fireEvent.change(search, { target: { value: "old query" } });
  await screen.findByRole("button", { name: /current movies.*3 torrents/ });
  await act(async () => reject(new Error("Obsolete query unavailable")));
  expect(
    screen.queryByText("Obsolete query unavailable"),
  ).not.toBeInTheDocument();
  expect(
    screen.getByRole("button", { name: /current movies.*3 torrents/ }),
  ).toBeVisible();
});

it("cancels both in-flight overview and status when the view is hidden", async () => {
  let statusSignal: AbortSignal | undefined;
  let overviewSignal: AbortSignal | undefined;
  let resolveStatus!: (
    value: Awaited<ReturnType<typeof api.getStatus>>,
  ) => void;
  let rejectOverview!: (error: Error) => void;
  vi.mocked(api.getStatus).mockImplementationOnce((signal) => {
    statusSignal = signal;
    return new Promise((resolve) => {
      resolveStatus = resolve;
    });
  });
  vi.mocked(api.getQbitOverview).mockImplementationOnce(
    (_client, _options, signal) => {
      overviewSignal = signal;
      return new Promise((_resolve, failure) => {
        rejectOverview = failure;
      });
    },
  );
  vi.mocked(api.getQbitOverview).mockResolvedValue(
    overview(3, "current movies"),
  );
  const node = (active: boolean) => (
    <ToastProvider>
      <WebUIProvider>
        <QbitCategoriesView active={active} selectedInstance="qBit-home" />
      </WebUIProvider>
    </ToastProvider>
  );
  const { rerender } = render(node(true));
  await waitFor(() => expect(statusSignal && overviewSignal).toBeDefined());
  rerender(node(false));
  expect(statusSignal?.aborted).toBe(true);
  expect(overviewSignal?.aborted).toBe(true);
  await act(async () => {
    resolveStatus({ arrs: [], qbitInstances: {} });
    rejectOverview(new Error("Hidden query unavailable"));
  });
  rerender(node(true));
  await screen.findByRole("button", { name: /current movies.*3 torrents/ });
  expect(
    screen.queryByText("Hidden query unavailable"),
  ).not.toBeInTheDocument();
});

it("discards a pending aggregate overview when the authoritative client membership changes", async () => {
  const status = (names: string[]) => ({
    arrs: [],
    qbitInstances: Object.fromEntries(
      names.map((instance) => [
        instance,
        { alive: true, host: "fixture", port: 1, version: "5" },
      ]),
    ),
  });
  const aggregate = (names: string[]) => {
    const perClient = names.map((name) =>
      overview(1, `${name} category`, name),
    );
    return {
      ready: true,
      instances: names,
      categories: perClient.flatMap((item) => item.categories),
      summaries: perClient.flatMap((item) => item.summaries),
      matchingSummaries: perClient.flatMap((item) => item.matchingSummaries),
      observations: Object.fromEntries(
        names.map((name) => [
          name,
          {
            observedAt: new Date().toISOString(),
            error: null,
            scanIntervalSeconds: 1,
          },
        ]),
      ),
    };
  };
  const oldNames = ["client-a", "client-b", "client-c"];
  const currentNames = ["client-a", "client-b"];
  vi.mocked(api.getStatus)
    .mockResolvedValueOnce(status(oldNames))
    .mockResolvedValue(status(currentNames));
  let resolveOld!: (
    value: Awaited<ReturnType<typeof api.getQbitOverview>>,
  ) => void;
  let oldSignal: AbortSignal | undefined;
  vi.mocked(api.getQbitOverview)
    .mockResolvedValueOnce(aggregate(oldNames))
    .mockImplementationOnce((_client, _options, signal) => {
      oldSignal = signal;
      return new Promise((resolve) => {
        resolveOld = resolve;
      });
    })
    .mockResolvedValue(aggregate(currentNames));
  const { container } = view();
  await screen.findByRole("button", { name: /client-c category/ });
  await waitFor(() => expect(resolveOld).toBeTypeOf("function"), {
    timeout: 3000,
  });
  const summary = container.querySelector(".arr-catalog-summary")!;
  expect(summary).toHaveTextContent("Torrents3");
  fireEvent.click(screen.getByRole("button", { name: "Refresh" }));
  await waitFor(() => expect(api.getStatus).toHaveBeenCalledTimes(2));
  await act(async () => resolveOld(aggregate(oldNames)));
  expect(
    screen.queryByRole("button", { name: /client-c category/ }),
  ).not.toBeInTheDocument();
  expect(oldSignal?.aborted).toBe(true);
  await screen.findByRole("button", { name: /client-b category/ });
  await waitFor(() => expect(summary).toHaveTextContent("Torrents2"));
  expect(
    screen.queryByRole("button", { name: /client-c category/ }),
  ).not.toBeInTheDocument();
  expect(
    screen.queryByText(/Some clients unavailable; showing partial coverage/),
  ).not.toBeInTheDocument();
});

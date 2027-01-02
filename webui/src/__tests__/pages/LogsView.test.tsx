import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
} from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { LogsView } from "../../pages/LogsView";
import { ToastProvider } from "../../context/ToastContext";
import { WebUIProvider } from "../../context/WebUIContext";
import * as api from "../../api/client";

vi.mock("@melloware/react-logviewer", () => ({
  LazyLog: ({
    text,
    scrollToLine,
    onScroll,
  }: {
    text: string;
    scrollToLine?: number;
    onScroll?: (
      metrics: Pick<
        HTMLDivElement,
        "scrollTop" | "scrollHeight" | "clientHeight"
      >,
    ) => void;
  }) => (
    <div
      data-testid="lazy-log"
      data-scroll-to={scrollToLine}
      onScroll={(event) => onScroll?.(event.currentTarget)}
    >
      <input
        className="react-lazylog-searchbar-input"
        aria-label="Search Log"
      />
      {text.replace(
        new RegExp(String.fromCharCode(27) + "\\[[0-9;]*m", "g"),
        "",
      )}
    </div>
  ),
}));
vi.mock("../../api/client", () => ({
  getConfig: vi.fn(),
  updateConfig: vi.fn(),
  getLogs: vi.fn(),
  getLogTailJson: vi.fn(),
  getLogDelta: vi.fn(),
  searchLogs: vi.fn(),
  getLogDownloadUrl: () => "/download",
  getLogStreamUrl: () => "/stream",
}));
class Stream {
  static instances: Stream[] = [];
  listeners = new Map<string, (event: MessageEvent) => void>();
  close = vi.fn();
  onerror: (() => void) | null = null;
  constructor() {
    Stream.instances.push(this);
  }
  addEventListener(type: string, listener: (event: MessageEvent) => void) {
    this.listeners.set(type, listener);
  }
  send(type: string, content: string) {
    this.listeners.get(type)?.({
      data: JSON.stringify({
        ...payload,
        content,
        rotated: type === "rotated",
      }),
    } as MessageEvent);
  }
}
const payload = {
  start_bytes: 50,
  start_inode: 2,
  content: "[now] INFO : ready\n[now] ERROR : failed\n",
  next_bytes: 100,
  size: 100,
  inode: 1,
  rotated: false,
  truncated: false,
};
function view(
  active = true,
  relatedLogs?: Parameters<typeof LogsView>[0]["relatedLogs"],
) {
  return render(
    <ToastProvider>
      <WebUIProvider>
        <LogsView active={active} relatedLogs={relatedLogs} />
      </WebUIProvider>
    </ToastProvider>,
  );
}
beforeEach(() => {
  vi.resetAllMocks();
  Stream.instances = [];
  vi.stubGlobal("EventSource", Stream);
  vi.mocked(api.getConfig).mockResolvedValue({
    WebUI: { Theme: "Dark", LiveArr: false },
  });
  vi.mocked(api.getLogs).mockResolvedValue({
    files: [{ name: "All.log", size: 100, modified: "2026-10-18" }],
  });
  vi.mocked(api.getLogTailJson).mockResolvedValue(payload);
  vi.mocked(api.getLogDelta).mockResolvedValue({ ...payload, content: "" });
});
afterEach(() => {
  // Unmount first so deferred live-stream effects cannot use EventSource after it is unstubbed.
  cleanup();
  vi.unstubAllGlobals();
});
describe("log viewer parity", () => {
  it("selects the run's log day and can return to normal browsing when history has expired", async () => {
    vi.mocked(api.getLogs).mockResolvedValue({
      files: ["all-20261117.log", "all-20261116.log", "worker-A-20261116.log"],
    });
    const runId = "0123456789abcdef0123456789abcdef";
    vi.mocked(api.searchLogs).mockResolvedValue({
      query: runId,
      truncated: false,
      matches: [],
      files_searched: ["all-20261116.log"],
    });
    view(true, { stream: "all", runId, startedAt: "2026-11-16T23:59:00Z" });
    expect(
      await screen.findByText("No retained logs matched this run."),
    ).toBeVisible();
    expect(api.searchLogs).toHaveBeenCalledWith(
      "all-20261116.log",
      expect.stringContaining(runId),
      {
        regex: true,
        caseSensitive: true,
        includeRotated: true,
        includeDates: true,
        context: 2,
      },
    );
    fireEvent.click(
      screen.getByRole("button", { name: "Return to log browsing" }),
    );
    expect(screen.getByRole("button", { name: "Search file" })).toBeVisible();
  });
  it("falls back to delta polling after repeated stream failures", async () => {
    view();
    await waitFor(() => expect(Stream.instances.length).toBeGreaterThan(0));
    act(() => Stream.instances.at(-1)!.onerror?.());
    await waitFor(() => expect(Stream.instances.length).toBe(2), {
      timeout: 2000,
    });
    act(() => Stream.instances.at(-1)!.onerror?.());
    await waitFor(() => expect(api.getLogDelta).toHaveBeenCalled(), {
      timeout: 3000,
    });
  });
  it("reopens the live stream after refreshing the tail and ignores the old stream", async () => {
    view();
    await waitFor(() => expect(Stream.instances.length).toBe(1));
    const old = Stream.instances[0];
    expect(
      screen.getByRole("textbox", { name: "Find in loaded lines" }),
    ).toBeVisible();
    fireEvent.click(screen.getByRole("button", { name: "Refresh" }));
    await waitFor(() => expect(Stream.instances.length).toBeGreaterThan(1));
    expect(
      screen.getByRole("textbox", { name: "Find in loaded lines" }),
    ).toBeVisible();
    expect(old.close).toHaveBeenCalled();
    act(() => old.send("append", "obsolete append\n"));
    act(() => Stream.instances.at(-1)!.send("append", "fresh append\n"));
    expect(screen.getByTestId("lazy-log")).toHaveTextContent("fresh append");
    expect(screen.getByTestId("lazy-log")).not.toHaveTextContent(
      "obsolete append",
    );
  });
  it("filters loaded lines by level", async () => {
    view();
    await screen.findByTestId("lazy-log");
    fireEvent.click(screen.getByRole("button", { name: "ERROR" }));
    expect(screen.getByTestId("lazy-log")).toHaveTextContent("failed");
    expect(screen.getByTestId("lazy-log")).not.toHaveTextContent("ready");
  });
  it("shows a zero-match state and the actual filtered line count", async () => {
    view();
    await screen.findByTestId("lazy-log");
    fireEvent.click(screen.getByRole("button", { name: "WARNING" }));
    expect(
      screen.getByText("No loaded lines match these filters"),
    ).toBeVisible();
    expect(screen.getByText(/^0 of .* loaded lines$/)).toBeVisible();
    expect(screen.queryByTestId("lazy-log")).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Clear filters" }));
    expect(screen.getByTestId("lazy-log")).toHaveTextContent("ready");
  });
  it("uses one Live control, ignoring events after pausing or leaving the page", async () => {
    const { rerender } = view();
    await waitFor(() => expect(Stream.instances).toHaveLength(1));
    expect(screen.getAllByRole("switch")).toHaveLength(1);
    expect(screen.queryByLabelText("Follow latest")).not.toBeInTheDocument();
    const live = screen.getByRole("switch", { name: "Live" });
    expect(live).toHaveAttribute("aria-checked", "true");
    const stream = Stream.instances[0];
    fireEvent.click(live);
    expect(live).toHaveAttribute("aria-checked", "false");
    expect(stream.close).toHaveBeenCalled();
    act(() => stream.send("append", "[now] INFO : obsolete event\n"));
    expect(screen.getByTestId("lazy-log")).not.toHaveTextContent(
      "obsolete event",
    );
    fireEvent.click(live);
    await waitFor(() => expect(Stream.instances).toHaveLength(2));
    rerender(
      <ToastProvider>
        <WebUIProvider>
          <LogsView active={false} />
        </WebUIProvider>
      </ToastProvider>,
    );
    await waitFor(() => expect(Stream.instances[1].close).toHaveBeenCalled());
  });

  it("uses the same severity and file filters for the loaded window, live data and disk search", async () => {
    vi.mocked(api.getLogTailJson).mockResolvedValue({
      ...payload,
      content:
        "[now] INFO : ready\n[now] ERROR : history match\n    at Earlier()\n",
    });
    vi.mocked(api.searchLogs).mockResolvedValue({
      query: "match",
      truncated: false,
      files_searched: ["All.log"],
      matches: [
        { file: "All.log", line: 42, text: "[now] ERROR : disk match" },
      ],
    });
    view();
    await waitFor(() => expect(Stream.instances).toHaveLength(1));
    fireEvent.click(screen.getByRole("button", { name: "ERROR" }));
    act(() =>
      Stream.instances[0].send(
        "append",
        "[now] INFO : live mentions error: [ERROR]\n[now] [ERR] live match\n    at Later()\n",
      ),
    );
    const viewer = screen.getByTestId("lazy-log");
    expect(viewer).toHaveTextContent("history match");
    expect(viewer).toHaveTextContent("at Earlier()");
    expect(viewer).toHaveTextContent("live match");
    expect(viewer).toHaveTextContent("at Later()");
    expect(viewer).not.toHaveTextContent("ready");
    expect(viewer).not.toHaveTextContent("live mentions");

    fireEvent.change(screen.getByRole("searchbox", { name: "Search file" }), {
      target: { value: "match" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Search file" }));
    await waitFor(() =>
      expect(api.searchLogs).toHaveBeenLastCalledWith(
        "All.log",
        "match",
        expect.objectContaining({ includeRotated: true, levels: ["ERROR"] }),
      ),
    );
    fireEvent.click(screen.getByLabelText("Include rotated"));
    fireEvent.click(screen.getByRole("button", { name: "WARNING" }));
    await waitFor(() =>
      expect(api.searchLogs).toHaveBeenLastCalledWith(
        "All.log",
        "match",
        expect.objectContaining({
          includeRotated: false,
          levels: ["ERROR", "WARNING"],
        }),
      ),
    );

    vi.mocked(api.getLogTailJson).mockResolvedValue({
      ...payload,
      start_line: 40,
      content:
        "[now] INFO : other\n[now] INFO : other\n[now] ERROR : disk match\n",
    });
    fireEvent.click(await screen.findByText("[now] ERROR : disk match"));
    await waitFor(() =>
      expect(screen.getByTestId("lazy-log")).toHaveAttribute(
        "data-scroll-to",
        "1",
      ),
    );
    expect(
      screen.getByRole("button", { name: "Jump to latest" }),
    ).toBeVisible();
  });
  it("opens a rotated disk match without following the old live stream", async () => {
    const current = "all-20261217_002.log";
    const archive = "all-20261217_001.log";
    vi.mocked(api.getLogs).mockResolvedValue({ files: [current, archive] });
    vi.mocked(api.searchLogs).mockResolvedValue({
      query: "fixture-archive",
      truncated: false,
      files_searched: [current, archive],
      matches: [
        {
          file: archive,
          line: 150,
          text: "fixture-archive",
          start_bytes: 10_000_000,
          end_bytes: 10_000_018,
          inode: 42,
        },
      ],
    });
    view();
    await waitFor(() => expect(Stream.instances).toHaveLength(1));
    const old = Stream.instances[0];
    fireEvent.click(screen.getByRole("button", { name: "ERROR" }));
    fireEvent.change(
      screen.getByPlaceholderText("Search log file on server…"),
      {
        target: { value: "fixture-archive" },
      },
    );
    fireEvent.click(screen.getByRole("button", { name: "Search file" }));
    const hit = await screen.findByText("fixture-archive");
    expect(api.searchLogs).toHaveBeenLastCalledWith(
      current,
      "fixture-archive",
      expect.objectContaining({ includeRotated: true, levels: ["ERROR"] }),
    );

    vi.mocked(api.getLogTailJson).mockResolvedValue({
      ...payload,
      start_line: 148,
      content:
        "[now] INFO : before\n[now] ERROR : prior error\n[now] ERROR : selected archive\n",
    });
    fireEvent.click(hit);
    await waitFor(() => {
      expect(api.getLogTailJson).toHaveBeenLastCalledWith(archive, {
        lines: 200,
        aroundLine: 150,
        match: { start: 10_000_000, end: 10_000_018, inode: 42 },
      });
      expect(screen.getByTestId("lazy-log")).toHaveTextContent(
        "selected archive",
      );
    });
    expect(screen.getByTestId("lazy-log")).not.toHaveTextContent("before");
    expect(screen.getByTestId("lazy-log")).toHaveAttribute(
      "data-scroll-to",
      "2",
    );
    expect(old.close).toHaveBeenCalled();
    act(() => old.send("append", "[now] ERROR : obsolete stream"));
    expect(screen.getByTestId("lazy-log")).not.toHaveTextContent(
      "obsolete stream",
    );
    expect(
      screen.getByRole("button", { name: "Jump to latest" }),
    ).toBeVisible();
  });
  it("appends SSE events and replaces the window on rotation", async () => {
    view();
    await waitFor(() => expect(Stream.instances.length).toBeGreaterThan(0));
    act(() =>
      Stream.instances.at(-1)!.send("append", "[now] INFO : appended\n"),
    );
    expect(screen.getByTestId("lazy-log")).toHaveTextContent("appended");
    act(() =>
      Stream.instances.at(-1)!.send("rotated", "[now] INFO : replacement\n"),
    );
    expect(screen.getByTestId("lazy-log")).toHaveTextContent("replacement");
    expect(screen.getByTestId("lazy-log")).not.toHaveTextContent("appended");
  });
  it("keeps older history reachable when an empty byte window advances the cursor", async () => {
    vi.mocked(api.getLogTailJson).mockImplementation(async (_name, options) => {
      if (options?.beforeBytes === 50)
        return {
          ...payload,
          content: "",
          older_bytes: 25,
          line_start_bytes: [],
        };
      if (options?.beforeBytes === 25)
        return {
          ...payload,
          content: "[now] INFO : early café",
          older_bytes: 0,
          line_start_bytes: [0],
        };
      return { ...payload, older_bytes: 50, line_start_bytes: [50, 75] };
    });
    view();
    await screen.findByTestId("lazy-log");
    fireEvent.click(screen.getByRole("button", { name: /Load older/ }));
    await waitFor(() =>
      expect(screen.getByRole("button", { name: /Load older/ })).toBeEnabled(),
    );
    fireEvent.click(screen.getByRole("button", { name: /Load older/ }));
    await waitFor(() => {
      expect(screen.getByTestId("lazy-log")).toHaveTextContent("early café");
      expect(screen.queryByRole("button", { name: /Load older/ })).toBeNull();
    });
  });
  it("loads older windows and searches rotated files", async () => {
    view();
    await screen.findByTestId("lazy-log");
    expect(screen.getByText(/2 loaded lines/)).toBeInTheDocument();
    expect(screen.getByText(/Earlier entries are on disk/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: /Load older/ }));
    await waitFor(() =>
      expect(api.getLogTailJson).toHaveBeenCalledWith(
        "All.log",
        expect.objectContaining({ beforeBytes: 50, sinceBytes: 100, inode: 1 }),
      ),
    );
    vi.mocked(api.searchLogs).mockResolvedValue({
      query: "failure",
      truncated: true,
      files_searched: ["All.log"],
      matches: [{ file: "All.log", line: 50, text: "failure" }],
    });
    fireEvent.change(
      screen.getByPlaceholderText("Search log file on server…"),
      { target: { value: "failure" } },
    );
    fireEvent.click(screen.getByRole("button", { name: "Search file" }));
    await waitFor(() =>
      expect(api.searchLogs).toHaveBeenCalledWith(
        "All.log",
        "failure",
        expect.objectContaining({ includeRotated: true }),
      ),
    );
    expect(await screen.findByText("failure")).toBeInTheDocument();
  });
});

it("filters native Host and Serilog worker levels", async () => {
  vi.mocked(api.getLogTailJson).mockResolvedValue({
    ...payload,
    content:
      "[2026-10-20][ERROR   ][Torrentarr]host failed\n2026-10-20 12:00:00 +00:00 [ERR] worker failed\n[now] INFO : fine\n",
  });
  view();
  await screen.findByTestId("lazy-log");
  fireEvent.click(screen.getByRole("button", { name: "ERROR" }));
  expect(screen.getByTestId("lazy-log")).toHaveTextContent("host failed");
  expect(screen.getByTestId("lazy-log")).toHaveTextContent("worker failed");
  expect(screen.getByTestId("lazy-log")).not.toHaveTextContent("fine");
});

it("serializes slow polls and discards their results after switching files", async () => {
  vi.mocked(api.getLogs).mockResolvedValue({ files: ["All.log", "Other.log"] });
  vi.mocked(api.getLogTailJson).mockImplementation(async (name) => ({
    ...payload,
    content: name,
  }));
  let complete!: (value: typeof payload) => void;
  vi.mocked(api.getLogDelta).mockImplementation(
    () =>
      new Promise((resolve) => {
        complete = resolve;
      }),
  );
  view();
  await waitFor(() => expect(Stream.instances.length).toBeGreaterThan(0));
  vi.useFakeTimers();
  try {
    act(() => Stream.instances.at(-1)!.onerror?.());
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1000);
    });
    act(() => Stream.instances.at(-1)!.onerror?.());
    await act(async () => {
      await vi.advanceTimersByTimeAsync(1800);
    });
    expect(api.getLogDelta).toHaveBeenCalledTimes(1);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3600);
    });
    expect(api.getLogDelta).toHaveBeenCalledTimes(1);
    fireEvent.keyDown(screen.getByLabelText("Log file"), { key: "ArrowDown" });
    fireEvent.click(screen.getByText("Other.log"));
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0);
    });
    await act(async () => complete({ ...payload, content: "obsolete lines" }));
    expect(screen.getByTestId("lazy-log")).toHaveTextContent("Other.log");
    expect(screen.getByTestId("lazy-log")).not.toHaveTextContent(
      "obsolete lines",
    );
  } finally {
    vi.useRealTimers();
  }
});

it("selects the current aggregate instead of the legacy All.log", async () => {
  vi.mocked(api.getLogs).mockResolvedValue({
    files: [
      "All.log",
      "all-20261029.log",
      "all-20261030.log",
      "all-20261030_001.log",
    ],
  });
  view();
  await waitFor(() =>
    expect(api.getLogTailJson).toHaveBeenCalledWith(
      "all-20261030_001.log",
      expect.anything(),
    ),
  );
});

it("keeps exception continuation lines when filtering errors", async () => {
  vi.mocked(api.getLogTailJson).mockResolvedValue({
    ...payload,
    content:
      "[now] ERROR : failed\nIOException: denied\n   at Pause()\n[now] INFO : ready\n",
  });
  view();
  await screen.findByTestId("lazy-log");
  fireEvent.click(screen.getByRole("button", { name: "ERROR" }));
  expect(screen.getByTestId("lazy-log")).toHaveTextContent(
    "IOException: denied",
  );
  expect(screen.getByTestId("lazy-log")).toHaveTextContent("at Pause()");
  expect(screen.getByTestId("lazy-log")).not.toHaveTextContent("ready");
});

it("follows aggregate rollover while live", async () => {
  vi.useFakeTimers();
  try {
    vi.mocked(api.getLogs).mockResolvedValue({ files: ["all-20261030.log"] });
    view();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(50);
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(50);
    });
    expect(api.getLogTailJson).toHaveBeenCalledWith(
      "all-20261030.log",
      expect.anything(),
    );
    vi.mocked(api.getLogs).mockResolvedValue({
      files: ["all-20261030.log", "all-20261031.log"],
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(15050);
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(50);
    });
    expect(api.getLogTailJson).toHaveBeenCalledWith(
      "all-20261031.log",
      expect.anything(),
    );
  } finally {
    vi.useRealTimers();
  }
});

it("follows only the newest explicitly selected worker stream through rollover", async () => {
  vi.useFakeTimers();
  try {
    vi.mocked(api.getLogs).mockResolvedValue({
      files: [
        "all-20261030.log",
        "worker-A-20261030.log",
        "worker-A-20261029.log",
      ],
    });
    view();
    await act(async () => vi.advanceTimersByTimeAsync(100));
    fireEvent.keyDown(screen.getByRole("combobox"), { key: "ArrowDown" });
    fireEvent.click(
      screen.getByRole("option", { name: "A worker · 2026-10-30" }),
    );
    await act(async () => vi.advanceTimersByTimeAsync(100));
    expect(api.getLogTailJson).toHaveBeenLastCalledWith(
      "worker-A-20261030.log",
      expect.anything(),
    );

    vi.mocked(api.getLogs).mockResolvedValue({
      files: [
        "all-20261030_001.log",
        "worker-A-20261030_001.log",
        "worker-A-20261030.log",
      ],
    });
    await act(async () => vi.advanceTimersByTimeAsync(15100));
    await act(async () => vi.advanceTimersByTimeAsync(50));
    expect(api.getLogs).toHaveBeenCalledTimes(2);
    expect(api.getLogTailJson).toHaveBeenLastCalledWith(
      "worker-A-20261030_001.log",
      expect.anything(),
    );
  } finally {
    vi.useRealTimers();
  }
});

it("preserves an explicitly selected historical log during rollover", async () => {
  vi.mocked(api.getLogs).mockResolvedValue({
    files: ["all-20261030.log", "all-20261029.log"],
  });
  view();
  await screen.findByTestId("lazy-log");
  fireEvent.keyDown(screen.getByRole("combobox"), { key: "ArrowDown" });
  fireEvent.click(
    screen.getByRole("option", { name: "All logs · 2026-10-29" }),
  );
  await waitFor(() =>
    expect(api.getLogTailJson).toHaveBeenCalledWith(
      "all-20261029.log",
      expect.anything(),
    ),
  );
  vi.mocked(api.getLogTailJson).mockClear();
  vi.mocked(api.getLogs).mockResolvedValue({
    files: ["all-20261031.log", "all-20261029.log"],
  });
  fireEvent.click(screen.getByRole("button", { name: "More" }));
  fireEvent.click(screen.getByRole("menuitem", { name: "Reload file list" }));
  await waitFor(() => expect(api.getLogs).toHaveBeenCalledTimes(2));
  expect(api.getLogTailJson).not.toHaveBeenCalledWith(
    "all-20261031.log",
    expect.anything(),
  );
});

it.each(["success", "failure"] as const)(
  "ignores an older log list %s after a newer refresh",
  async (oldOutcome) => {
    vi.useFakeTimers();
    try {
      const current = "all-20261030.log";
      const newest = "all-20261031.log";
      const stale = "all-20261029.log";
      const getLogs = vi.mocked(api.getLogs);
      getLogs.mockResolvedValue({ files: [current] });
      view();
      await act(async () => vi.advanceTimersByTimeAsync(100));

      let finishOld!: () => void;
      getLogs.mockImplementationOnce(
        () =>
          new Promise((resolve, reject) => {
            finishOld = () =>
              oldOutcome === "success"
                ? resolve({ files: [stale] })
                : reject(new Error("obsolete failure"));
          }),
      );
      await act(async () => vi.advanceTimersByTimeAsync(15100));
      expect(getLogs).toHaveBeenCalledTimes(2);

      getLogs.mockResolvedValue({ files: [newest, current] });
      fireEvent.click(screen.getByRole("button", { name: "More" }));
      fireEvent.click(
        screen.getByRole("menuitem", { name: "Reload file list" }),
      );
      await act(async () => vi.advanceTimersByTimeAsync(100));
      await act(async () => vi.advanceTimersByTimeAsync(100));
      expect(api.getLogTailJson).toHaveBeenLastCalledWith(
        newest,
        expect.anything(),
      );

      await act(async () => {
        finishOld();
        await vi.advanceTimersByTimeAsync(100);
      });
      expect(api.getLogTailJson).toHaveBeenLastCalledWith(
        newest,
        expect.anything(),
      );
      expect(screen.queryByText(/obsolete failure/)).not.toBeInTheDocument();
      fireEvent.keyDown(screen.getByRole("combobox"), { key: "ArrowDown" });
      expect(
        screen.getByRole("option", { name: "All logs · 2026-10-31" }),
      ).toBeVisible();
      expect(
        screen.queryByRole("option", { name: "All logs · 2026-10-29" }),
      ).not.toBeInTheDocument();
    } finally {
      vi.useRealTimers();
    }
  },
);

it.each(["pause", "scroll"] as const)(
  "preserves the selected file on %s while rollover discovery is in flight",
  async (action) => {
    vi.useFakeTimers();
    try {
      const current = "all-20261030.log";
      const newest = "all-20261031.log";
      const getLogs = vi.mocked(api.getLogs);
      getLogs.mockResolvedValue({ files: [current] });
      view();
      await act(async () => vi.advanceTimersByTimeAsync(100));

      let finish!: () => void;
      getLogs.mockImplementationOnce(
        () =>
          new Promise((resolve) => {
            finish = () => resolve({ files: [newest, current] });
          }),
      );
      await act(async () => vi.advanceTimersByTimeAsync(15100));
      expect(getLogs).toHaveBeenCalledTimes(2);
      if (action === "pause") {
        fireEvent.click(screen.getByRole("switch", { name: "Live" }));
      } else {
        const viewer = screen.getByTestId("lazy-log");
        Object.defineProperty(viewer, "scrollHeight", { value: 1000 });
        Object.defineProperty(viewer, "clientHeight", { value: 200 });
        fireEvent.scroll(viewer, { target: { scrollTop: 500 } });
        expect(
          screen.getByRole("button", { name: "Jump to latest" }),
        ).toBeVisible();
      }

      await act(async () => {
        finish();
        await vi.advanceTimersByTimeAsync(100);
      });
      expect(api.getLogTailJson).toHaveBeenLastCalledWith(
        current,
        expect.anything(),
      );
      fireEvent.keyDown(screen.getByRole("combobox"), { key: "ArrowDown" });
      expect(
        screen.getByRole("option", { name: "All logs · 2026-10-31" }),
      ).toBeVisible();

      fireEvent.click(
        action === "pause"
          ? screen.getByRole("switch", { name: "Live" })
          : screen.getByRole("button", { name: "Jump to latest" }),
      );
      getLogs.mockResolvedValue({ files: [newest, current] });
      await act(async () => vi.advanceTimersByTimeAsync(15100));
      await act(async () => vi.advanceTimersByTimeAsync(100));
      expect(api.getLogTailJson).toHaveBeenLastCalledWith(
        newest,
        expect.anything(),
      );
    } finally {
      vi.useRealTimers();
    }
  },
);

it("shows a retryable failure and keeps the loaded lines during background rollover discovery", async () => {
  vi.useFakeTimers();
  try {
    vi.mocked(api.getLogs).mockResolvedValue({ files: ["all-20261030.log"] });
    view();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(50);
    });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(50);
    });
    vi.mocked(api.getLogs).mockRejectedValue(
      new Error("temporarily unavailable"),
    );
    await act(async () => {
      await vi.advanceTimersByTimeAsync(15050);
    });
    expect(api.getLogs).toHaveBeenCalledTimes(2);
    expect(screen.getByRole("alert")).toHaveTextContent(
      /temporarily unavailable/,
    );
    expect(screen.getByTestId("lazy-log")).toHaveTextContent("ready");
  } finally {
    vi.useRealTimers();
  }
});

it("colours structured log fields and removes padded logger spacing", async () => {
  const { colourLog } = await import("../../pages/logPresentation");
  const source =
    "[2026-10-30 17:06:16][DEBUG   ][Torrentarr        ]Connection started.";
  const rendered = colourLog(source, true);
  expect(rendered).toContain("\x1b[35m[DEBUG]\x1b[0m");
  expect(rendered).toContain("\x1b[34m[Torrentarr]\x1b[0m");
  expect(rendered).toContain(
    "\x1b[37mConnection \x1b[32mstarted\x1b[37m.\x1b[0m",
  );
  expect(rendered).not.toContain("Torrentarr        ");
  const precoloured = "\x1b[31m" + source + "\x1b[0m";
  expect(colourLog(precoloured, true)).toBe(precoloured);
});

it("distinguishes severity colours and retains exception continuation lines", async () => {
  const { colourLog } = await import("../../pages/logPresentation");
  const source = [
    "[2026-10-30][ERROR   ][Torrentarr       ]Failed",
    "   at Service.Run()",
    "[2026-10-30][WARNING ][Torrentarr       ]Retrying",
    "[2026-10-30][INFO    ][Torrentarr       ]Recovered",
  ].join("\n");
  const rendered = colourLog(source, true);
  expect(rendered).toContain("\x1b[31m[ERROR]\x1b[0m");
  expect(rendered).toContain("\x1b[33m[WARNING]\x1b[0m");
  expect(rendered).toContain("\x1b[32m[INFO]\x1b[0m");
  expect(rendered).toContain("   at Service.Run()");
});

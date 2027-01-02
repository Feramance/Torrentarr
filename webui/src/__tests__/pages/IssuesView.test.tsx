import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import {
  afterAll,
  afterEach,
  beforeAll,
  describe,
  expect,
  it,
  vi,
} from "vitest";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { IssuesView } from "../../pages/IssuesView";
import * as clipboard from "../../utils/clipboard";
import { NAVIGATE_TAB_EVENT } from "../../utils/navigateTab";

const group = {
  id: 1,
  code: "profile.prepare",
  category: "automation",
  arrInstance: "Sonarr-TV",
  clientInstance: "",
  severity: "error",
  title: "Search skipped",
  impact: "Original profile preserved",
  remediation: "Check Arr profile mappings",
  target: "config",
  firstObserved: "2026-10-29T10:00:00Z",
  lastObserved: "2026-10-29T10:01:00Z",
  resolvedAt: null,
  affected: 2,
  occurrences: 3,
  examples: [
    {
      id: 1,
      code: "profile.prepare",
      firstObserved: "2026-10-29T10:00:00Z",
      lastObserved: "2026-10-29T10:01:00Z",
      subjectType: "profile",
      subjectId: "42",
      resolvedAt: null,
      title: "Profile 42 failed",
      impact: "Observed profile 7; expected profile 9",
      remediation: "Restore profile 9 before searching",
    },
  ],
};
const server = setupServer(
  http.get("/web/issues", ({ request }) =>
    HttpResponse.json({
      available: true,
      total: 1,
      page: 0,
      pageSize: 50,
      pending: [],
      items:
        new URL(request.url).searchParams.get("category") === "system"
          ? [
              {
                ...group,
                code: "worker.legacy",
                category: "system",
                title: "Worker timed out",
              },
            ]
          : [group],
    }),
  ),
  http.get("/web/issues/summary", () =>
    HttpResponse.json({
      available: true,
      activeGroups: 1,
      counts: [{ arrInstance: "Sonarr-TV", clientInstance: "" }],
      pending: [],
    }),
  ),
);

it("shows verified and pending search recovery phases without claiming historical acceptance", async () => {
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [
          {
            ...group,
            code: "worker.search",
            affected: 1,
            examples: [
              {
                ...group.examples[0],
                code: "worker.search",
                repairProgress: {
                  state: "waiting",
                  verifiedOperations: ["Metadata"],
                  pendingOperations: ["Missing"],
                  currentHealthOnly: true,
                },
              },
            ],
          },
        ],
      }),
    ),
  );
  render(<IssuesView />);
  const progress = await screen.findAllByText("Verified phases: Metadata", {
    exact: false,
  });
  expect(progress).toHaveLength(2);
  expect(progress[0]).toBeVisible();
  for (const status of progress) {
    expect(status).toHaveTextContent("Pending phases: Missing");
    expect(status).toHaveTextContent(
      "historical submission outcome not inferred",
    );
  }
});

it("shows healthy recovery grace as ongoing observation, not a scheduled repeat recheck", async () => {
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [
          {
            ...group,
            code: "automation.recovery",
            examples: [
              {
                ...group.examples[0],
                code: "automation.recovery",
                repairProgress: {
                  state: "waiting",
                  lastAttemptAt: "2026-10-29T09:30:00Z",
                  nextAttemptAt: "2026-10-29T10:15:00Z",
                },
              },
            ],
          },
        ],
      }),
    ),
  );
  render(<IssuesView />);
  const progress = await screen.findByText(
    "One affected item: Observing healthy recovery",
    { exact: false },
  );
  expect(progress).toBeVisible();
  await userEvent.click(progress);
  const detail = await screen.findByText("Observing healthy recovery", {
    exact: false,
    selector: ".issue-item-list .issue-repair-status",
  });
  expect(detail).toBeVisible();
  for (const status of [progress, detail]) {
    expect(status.textContent).toContain("Earliest reset:");
    expect(status.textContent).toContain("Last observation:");
    expect(status.textContent).not.toContain("Last attempt:");
    expect(status.textContent).not.toContain("retry the automatic recheck");
  }
});

it.each([
  ["checking", "Automatic recheck in progress", false],
  ["waiting", "Waiting to retry the automatic recheck", true],
  ["blocked", "Automatic recheck blocked: client inspection unavailable", true],
  ["upstream", "Last check blocked upstream; no retry time confirmed", false],
  ["verified", "Recovery verified by an automatic recheck", false],
] as const)(
  "shows a %s repair status without claiming unobserved timing",
  async (state, label, hasRetry) => {
    server.use(
      http.get("/web/issues", () =>
        HttpResponse.json({
          available: true,
          total: 1,
          page: 0,
          pageSize: 50,
          pending: [],
          items: [
            {
              ...group,
              examples: [
                {
                  ...group.examples[0],
                  repairProgress: {
                    state,
                    nextAttemptAt: hasRetry ? "2026-10-29T10:15:00Z" : null,
                  },
                },
                { ...group.examples[0], id: 2, subjectId: "43" },
              ],
            },
          ],
        }),
      ),
    );
    render(<IssuesView />);
    const status = await screen.findByText(`One affected item: ${label}`, {
      exact: false,
    });
    expect(status).toBeVisible();
    expect(status.textContent?.includes("Next check eligible:")).toBe(hasRetry);
    await userEvent.click(status);
    const detail = await screen.findByText(label, {
      exact: false,
      selector: ".issue-item-list .issue-repair-status",
    });
    expect(detail).toBeVisible();
    expect(detail.closest("li")?.querySelector("strong")).toHaveTextContent(
      "42",
    );
    const sibling = screen.getByText("43", {
      selector: ".issue-item-list li > strong",
    });
    expect(
      sibling.closest("li")?.querySelector(".issue-repair-status"),
    ).toBeNull();
  },
);

it("keeps earlier repair outcomes separate from the current issue status", async () => {
  const subject = group.examples[0];
  const date = "2026-10-29T10:00:00Z";
  server.use(
    http.get("/web/issues/summary", () =>
      HttpResponse.json({
        available: true,
        activeGroups: 1,
        counts: [],
        pending: [],
      }),
    ),
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [{ ...group, affected: 1, examples: [subject] }],
      }),
    ),
    http.get("/web/issues/:id", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        items: [
          {
            ...subject,
            resolvedAt: null,
            repairHistory: [
              { startedAt: date, finishedAt: date, outcome: "verified" },
              { startedAt: date, finishedAt: date, outcome: "blocked" },
            ],
          },
        ],
      }),
    ),
  );
  render(<IssuesView />);
  const load = await screen.findByText("Load repair history", {
    selector: "button",
  });
  const groupDetails = load.closest("details");
  expect(groupDetails).not.toBeNull();
  await userEvent.click(groupDetails!.querySelector("summary")!);
  await userEvent.click(load);
  await userEvent.click(
    await screen.findByText("Repair history", { selector: "summary" }),
  );
  expect(await screen.findByText(/Recovery verified/)).toBeVisible();
  expect(screen.getByText(/Check blocked/)).toBeVisible();
  expect(
    screen.queryByText("Automatic recheck in progress"),
  ).not.toBeInTheDocument();
});

it("shows only the Arr instances verified for the affected torrent record", async () => {
  const subject = {
    ...group.examples[0],
    subjectType: "torrent",
    clientInstance: "qBit-A",
    evidence: { affectedArrInstances: ["Radarr-A", "Sonarr-A"] },
  };
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [{ ...group, affected: 1, examples: [subject] }],
      }),
    ),
  );
  render(<IssuesView />);
  const label = await screen.findByText("Last verified affected Arr instances");
  await userEvent.click(label.closest("details")!.querySelector("summary")!);
  expect(label).toBeVisible();
  expect(label.parentElement).toHaveTextContent("Radarr-A, Sonarr-A");
});

it("acknowledges a collapsed warning group and restores it from the Acknowledged view", async () => {
  let dismissed = false;
  const warning = {
    ...group,
    code: "test.warning",
    severity: "warning",
    hasWarnings: true,
  };
  server.use(
    http.get("/web/issues", ({ request }) => {
      const state = new URL(request.url).searchParams.get("state");
      const visible = dismissed === (state === "dismissed");
      return HttpResponse.json({
        available: true,
        total: visible ? 1 : 0,
        page: 0,
        pageSize: 50,
        pending: [],
        items: visible ? [warning] : [],
      });
    }),
    http.put("/web/issues/1/dismissal", async ({ request }) => {
      dismissed = ((await request.json()) as { dismissed: boolean }).dismissed;
      return new HttpResponse(null, { status: 204 });
    }),
  );
  const user = userEvent.setup();
  render(<IssuesView />);
  const title = await screen.findByText("Search skipped", {
    selector: "summary strong",
  });
  expect(title.closest("details")).not.toHaveAttribute("open");
  await user.click(screen.getByRole("button", { name: "Acknowledge" }));
  await screen.findByText("No active issues match these filters.");
  await user.selectOptions(screen.getByLabelText("Status"), "dismissed");
  await user.click(
    await screen.findByText("Search skipped", { selector: "summary strong" }),
  );
  await user.click(screen.getByRole("button", { name: "Restore warnings" }));
  await screen.findByText("No acknowledged warnings match these filters.");
});

it("shows pending-only reports without an empty active-state claim", async () => {
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 0,
        page: 0,
        pageSize: 50,
        items: [],
        pending: [
          {
            report: {
              ...group.examples[0],
              code: "test.pending",
              category: "automation",
              arrInstance: "Pending-Only",
              clientInstance: "New-Client",
              severity: "warning",
              title: "Pending warning",
              impact: "Pending impact",
              remediation: "Retry",
            },
            resolved: false,
            observedAt: group.lastObserved,
          },
        ],
      }),
    ),
    http.get("/web/issues/summary", () =>
      HttpResponse.json({
        available: true,
        activeGroups: 1,
        instances: ["Pending-Only", "New-Client"],
        counts: [],
        pending: [],
      }),
    ),
  );
  render(<IssuesView />);
  expect(await screen.findByText("Pending warning")).toBeVisible();
  expect(
    screen.queryByText("No active issues match these filters."),
  ).not.toBeInTheDocument();
  expect(
    await screen.findByRole("option", { name: "Pending-Only" }),
  ).toBeVisible();
  expect(screen.getByText("Pending persistence")).toBeVisible();
});

it("carries the displayed warning scope when acknowledging a filtered group", async () => {
  let body: unknown;
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [{ ...group, severity: "warning", hasWarnings: true }],
      }),
    ),
    http.put("/web/issues/1/dismissal", async ({ request }) => {
      body = await request.json();
      return new HttpResponse(null, { status: 204 });
    }),
  );
  const user = userEvent.setup();
  render(<IssuesView />);
  await user.selectOptions(await screen.findByLabelText("Severity"), "warning");
  await user.selectOptions(screen.getByLabelText("Instance"), "Sonarr-TV");
  await user.type(screen.getByRole("searchbox"), "Profile 42");
  await user.click(await screen.findByRole("button", { name: "Acknowledge" }));
  await waitFor(() =>
    expect(body).toEqual({
      dismissed: true,
      category: "automation",
      severity: "warning",
      instance: "Sonarr-TV",
      q: "Profile 42",
    }),
  );
});

it.each([
  ["worker-Radarr-fixture", "Browse worker logs"],
  ["torrentarr", "Browse related logs"],
  ["all", "Browse related logs"],
])("opens the related %s log stream", async (stream, label) => {
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [
          {
            ...group,
            code: "torrent.removal.SeedingLimit",
            target: "maintenance",
            affected: 1,
            examples: [
              {
                ...group.examples[0],
                code: "torrent.removal.SeedingLimit",
                subjectType: "torrent",
                relatedLogStream: stream,
              },
            ],
          },
        ],
      }),
    ),
  );
  const destinations: unknown[] = [];
  const capture = (event: Event) =>
    destinations.push((event as CustomEvent).detail);
  window.addEventListener(NAVIGATE_TAB_EVENT, capture);
  try {
    const user = userEvent.setup();
    render(<IssuesView />);
    await user.click(
      await screen.findByText("Torrent removal was blocked", {
        selector: "summary strong",
      }),
    );
    await user.click(screen.getByRole("button", { name: label }));
    expect(destinations).toEqual([{ tab: "logs", relatedLogs: { stream } }]);
  } finally {
    window.removeEventListener(NAVIGATE_TAB_EVENT, capture);
  }
});

it("routes tracker registration issues to the affected torrent client's filtered panel", async () => {
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [
          {
            ...group,
            code: "automation.tracker-registration",
            clientInstance: "qBit-General",
            subjectType: "tracker",
            subjectId: "tracker.example",
            target: "maintenance",
          },
        ],
      }),
    ),
  );
  const user = userEvent.setup();
  const destinations: unknown[] = [];
  const capture = (event: Event) =>
    destinations.push((event as CustomEvent).detail);
  window.addEventListener(NAVIGATE_TAB_EVENT, capture);
  try {
    render(<IssuesView />);
    await user.click(
      await screen.findByText("Tracker registration needs attention"),
    );
    await user.click(
      screen.getByRole("button", { name: "Review affected torrents" }),
    );
    expect(destinations).toEqual([
      {
        tab: "qbittorrent",
        qbitInstance: "qBit-General",
        qbitProtection: "registration",
      },
    ]);
  } finally {
    window.removeEventListener(NAVIGATE_TAB_EVENT, capture);
  }
});
beforeAll(() => server.listen({ onUnhandledRequest: "error" }));
afterEach(() => server.resetHandlers());
afterAll(() => server.close());

describe("Issues view", () => {
  it("shows one shared network issue with affected torrents underneath", async () => {
    const user = userEvent.setup();
    const root = {
      ...group,
      id: 21,
      code: "automation.client-network",
      arrInstance: "",
      clientInstance: "qBit-General",
      title: "Multiple tracker failures suggest a shared connectivity problem",
      affected: 1,
      impact:
        "DNS failures affect first.example and second.example. All affected torrents remain protected.",
    };
    server.use(
      http.get("/web/issues", () =>
        HttpResponse.json({
          available: true,
          total: 1,
          page: 0,
          pageSize: 50,
          pending: [],
          items: [
            {
              ...root,
              examples: [
                {
                  ...root,
                  subjectType: "client",
                  subjectId: "qBit-General",
                  evidence: {
                    affectedTorrents: 16,
                    detail: "16 HnR deadlines remain unverified.",
                    files: [
                      { torrentHash: "hash", torrentName: "Torrent one" },
                    ],
                  },
                },
              ],
            },
          ],
        }),
      ),
    );
    render(<IssuesView />);
    await screen.findByText(
      "Multiple tracker failures suggest a shared connectivity problem",
    );
    expect(
      screen.getByText(/1 issue · 16 affected torrents/),
    ).toBeInTheDocument();
    expect(screen.queryByText(/16 items/)).not.toBeInTheDocument();
    await user.click(
      screen.getByText(
        "Multiple tracker failures suggest a shared connectivity problem",
      ),
    );
    expect(screen.getByText(/A shared DNS or network problem/)).toBeVisible();
    await user.click(screen.getByText("Technical details"));
    expect(screen.getByText("Torrent one")).toBeVisible();
    expect(
      screen.getByText(/16 HnR deadlines remain unverified/),
    ).toBeVisible();
  });

  it("groups issues, expands actionable details and switches inner tabs", async () => {
    const user = userEvent.setup();
    render(<IssuesView />);
    await screen.findByText("Temporary quality profile could not be prepared");
    expect(screen.getByText(/2 items · Active/)).toBeInTheDocument();
    await user.click(
      screen.getByText("Temporary quality profile could not be prepared"),
    );
    expect(
      screen.getByText(/Verify the configured original and temporary profiles/),
    ).toBeVisible();
    expect(
      screen.getByText(/Observed profile 7; expected profile 9/),
    ).not.toBeVisible();
    await user.click(screen.getByText("Technical details"));
    expect(
      screen.getByText(/Observed profile 7; expected profile 9/),
    ).toBeVisible();
    expect(
      screen.getByRole("button", { name: "Check quality profile mappings" }),
    ).toBeVisible();
    await user.click(screen.getByRole("tab", { name: "System & services" }));
    await screen.findByText("Worker timed out");
    expect(
      screen.getByRole("tab", { name: "System & services" }),
    ).toHaveAttribute("aria-selected", "true");
  });
  it("shows torrent names and categories with hash fallback for unavailable metadata", async () => {
    server.use(
      http.get("/web/issues", () =>
        HttpResponse.json({
          available: true,
          total: 1,
          page: 0,
          pageSize: 50,
          pending: [],
          items: [
            {
              ...group,
              code: "import.ownership",
              examples: [
                {
                  ...group.examples[0],
                  subjectType: "torrent",
                  subjectId: "deadbeef",
                  subjectName: "Anime S02E04",
                  subjectCategory: "sonarr-anime",
                },
                {
                  ...group.examples[0],
                  id: 2,
                  subjectType: "torrent",
                  subjectId: "missinghash",
                },
                {
                  ...group.examples[0],
                  id: 3,
                  subjectType: "torrent",
                  subjectId: "uncategorizedhash",
                  subjectName: "Movie",
                  subjectCategory: "",
                },
              ],
            },
          ],
        }),
      ),
    );
    render(<IssuesView />);
    await userEvent.click(
      await screen.findByText(
        "Import processing route could not be determined",
      ),
    );
    expect(screen.getByText("Anime S02E04")).toBeVisible();
    expect(
      screen.getByText("missinghash", { selector: "strong" }),
    ).toBeVisible();
    expect(screen.getByText("Movie")).toBeVisible();
    for (const id of screen.getAllByText(/deadbeef|uncategorizedhash/))
      expect(id).not.toBeVisible();
  });
  it("does not claim healthy when history is unavailable", async () => {
    server.use(
      http.get("/web/issues", () =>
        HttpResponse.json({
          available: false,
          items: [],
          total: null,
          page: 0,
          pageSize: 50,
          pending: [],
        }),
      ),
    );
    render(<IssuesView />);
    await screen.findByRole("alert");
    expect(screen.getByText(/Issue history unavailable/)).toBeInTheDocument();
    expect(
      screen.queryByText("No active issues match these filters."),
    ).not.toBeInTheDocument();
  });
  it("does not fetch while inactive", () => {
    render(<IssuesView active={false} />);
    expect(screen.getByRole("status")).toHaveTextContent("Loading issues");
  });
});

it("opens scoped system issues and supports arrow-key tabs", async () => {
  const user = userEvent.setup();
  render(
    <IssuesView selection={{ instance: "Sonarr-TV", category: "system" }} />,
  );
  await screen.findByText("Worker timed out");
  expect(screen.getByRole("combobox", { name: "Instance" })).toHaveValue(
    "Sonarr-TV",
  );
  await user.click(screen.getByRole("tab", { name: "System & services" }));
  await user.keyboard("{ArrowLeft}");
  await screen.findByText("Temporary quality profile could not be prepared");
  expect(
    screen.getByRole("tab", { name: "Automation & safety" }),
  ).toHaveFocus();
  expect(screen.getByRole("combobox", { name: "Instance" })).toHaveValue(
    "Sonarr-TV",
  );
});

it("opens recovered items only when available and keeps the card open when an item recovers", async () => {
  let recovered = false;
  const second = { ...group.examples[0], id: 2, subjectId: "43" };
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [
          {
            ...group,
            affected: recovered ? 1 : 2,
            hasResolvedItems: recovered,
          },
        ],
      }),
    ),
    http.get(/\/web\/issues\/\d+$/, ({ request }) => {
      const state = new URL(request.url).searchParams.get("state");
      const items =
        state === "resolved"
          ? [
              {
                ...second,
                resolvedAt: "2026-10-29T11:00:00Z",
                resolution: "Verified recovery",
              },
            ]
          : recovered
            ? group.examples
            : [...group.examples, second];
      return HttpResponse.json({
        available: true,
        total: items.length,
        page: 0,
        pageSize: 50,
        items,
      });
    }),
  );
  const user = userEvent.setup();
  render(<IssuesView />);
  await user.click(
    await screen.findByText("Temporary quality profile could not be prepared"),
  );
  expect(
    screen.queryByRole("button", { name: "View resolved items" }),
  ).toBeNull();
  await user.click(
    screen.getByRole("button", { name: "Show all affected items" }),
  );
  expect(await screen.findByText("43")).toBeVisible();
  recovered = true;
  await user.click(
    screen.getByRole("button", { name: "Refresh", exact: true }),
  );
  await user.click(
    await screen.findByRole("button", { name: "View resolved items" }),
  );
  expect(await screen.findByText(/Verified recovery/)).toBeVisible();
  await user.click(
    screen.getByRole("button", { name: "Back to affected items" }),
  );
  expect(screen.queryByText("43")).toBeNull();
  expect(screen.getByText("42")).toBeVisible();
});

it("retains the current item page on failure and retries a page that shrank", async () => {
  let fail = true;
  let shrank = false;
  const requests: number[] = [];
  server.use(
    http.get(/\/web\/issues\/\d+$/, ({ request }) => {
      const page = Number(new URL(request.url).searchParams.get("page"));
      requests.push(page);
      if (page === 1 && fail) return new HttpResponse(null, { status: 503 });
      return HttpResponse.json({
        available: true,
        total: shrank ? 1 : 2,
        page,
        pageSize: 1,
        items: page === 1 ? [] : group.examples,
      });
    }),
  );
  const user = userEvent.setup();
  render(<IssuesView />);
  await user.click(
    await screen.findByText("Temporary quality profile could not be prepared"),
  );
  await user.click(
    screen.getByRole("button", { name: "Show all affected items" }),
  );
  await user.click(await screen.findByRole("button", { name: "Next" }));
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "Issue items could not be loaded",
  );
  expect(screen.getByText("42")).toBeVisible();
  fail = false;
  shrank = true;
  await user.click(screen.getByRole("button", { name: "Retry" }));
  await screen.findByText("42");
  expect(screen.queryByRole("button", { name: "Previous" })).toBeNull();
  await waitFor(() => expect(requests).toEqual([0, 1, 1, 0]));
});

it.each([1, 7])(
  "shows a missing-file warning for %i files with inspectable paths",
  async (fileCount) => {
    const preview = {
      ...group,
      code: "maintenance.preview.missing-file",
      arrInstance: "",
      clientInstance: "qBit-General",
      target: "maintenance",
      severity: "warning",
      affected: 1,
    };
    server.use(
      http.get("/web/issues", () =>
        HttpResponse.json({
          available: true,
          total: 1,
          page: 0,
          pageSize: 50,
          pending: [],
          items: [
            {
              ...preview,
              examples: [
                {
                  ...preview,
                  subjectType: "preview",
                  subjectId: "OrphanScan",
                  evidence: {
                    affectedFiles: fileCount,
                    affectedTorrents: 1,
                    operations: ["OrphanScan"],
                    files: (fileCount === 1
                      ? ["episode-1.mkv"]
                      : ["episode-1.mkv", "episode-2.mkv"]
                    ).map((name) => ({
                      torrentHash: "123",
                      torrentName: "Season one",
                      clientPath: `/client/${name}`,
                      localPath: `/local/${name}`,
                    })),
                  },
                },
              ],
            },
          ],
        }),
      ),
    );
    const user = userEvent.setup();
    render(<IssuesView />);
    await user.click(
      await screen.findByText(
        "Torrentarr couldn’t find files at their mapped paths",
      ),
    );
    expect(
      screen.getByText(
        `${fileCount} ${fileCount === 1 ? "file" : "files"} · 1 torrent`,
      ),
    ).toBeVisible();
    expect(screen.getByText("Orphan Scan")).toBeVisible();
    expect(screen.getByText("Season one")).toBeVisible();
    expect(screen.getByText(/selected and fully downloaded/)).toBeVisible();
    expect(
      screen.queryByRole("button", { name: "Show all affected items" }),
    ).toBeNull();
    expect(
      screen.queryByRole("button", { name: "View resolved items" }),
    ).toBeNull();
    if (fileCount === 1)
      expect(screen.getAllByText("/local/episode-1.mkv")[0]).toBeVisible();
    await user.click(screen.getByText("episode-1.mkv"));
    expect(screen.getByText("/client/episode-1.mkv")).toBeVisible();
    expect(screen.getAllByText("/local/episode-1.mkv").at(-1)).toBeVisible();
  },
);

it("counts mixed hardlink reports as issues and names each exact torrent in filtered details", async () => {
  const hash = "a".repeat(40);
  const otherHash = "b".repeat(64);
  const endpoint = "c".repeat(64);
  const key = `${hash}|${endpoint}|10`;
  const otherKey = `${otherHash}|${endpoint}|20`;
  const base = {
    ...group.examples[0],
    code: "maintenance.preview.hardlink-inspection-failed",
    category: "automation",
    arrInstance: "",
    clientInstance: "qBit-General",
    severity: "warning",
    target: "maintenance",
  };
  const legacy = {
    ...base,
    subjectType: "preview",
    subjectId: "HardlinkAudit",
  };
  const named = {
    ...base,
    id: 2,
    subjectType: "preview-hardlink",
    subjectId: key,
    evidence: {
      operations: ["HardlinkAudit"],
      affectedTorrents: 1,
      files: [
        {
          torrentHash: hash,
          torrentName: "Example torrent",
          clientPath: null,
          localPath: null,
        },
      ],
    },
  };
  const unavailable = {
    ...base,
    id: 3,
    subjectType: "preview-hardlink",
    subjectId: otherKey,
    evidenceUnavailable: true,
  };
  let details: URLSearchParams | undefined;
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [{ ...group, ...base, affected: 3, examples: [legacy, named] }],
      }),
    ),
    http.get("/web/issues/1", ({ request }) => {
      details = new URL(request.url).searchParams;
      return HttpResponse.json({
        available: true,
        total: 3,
        page: 0,
        pageSize: 50,
        items: [legacy, named, unavailable],
      });
    }),
  );
  const user = userEvent.setup();
  render(<IssuesView />);
  await user.selectOptions(await screen.findByLabelText("Severity"), "warning");
  await user.type(screen.getByRole("searchbox"), "hardlink");
  expect(await screen.findByText(/3 maintenance issues/)).toBeVisible();
  expect(screen.queryByText(/3 maintenance previews/)).toBeNull();
  await user.click(
    screen.getByText("Torrentarr could not verify hardlinks", {
      selector: "summary strong",
    }),
  );
  expect(
    screen.getByText("Maintenance preview", {
      selector: ".issue-item-list > li > strong",
    }),
  ).toBeVisible();
  const heading = screen.getByText("Example torrent", {
    selector: ".issue-item-list > li > strong",
  });
  expect(heading).toBeVisible();
  const technical = within(heading.closest("li")!).getByText(/Issue 2 ·/);
  expect(technical).toHaveTextContent(key);
  expect(technical).not.toBeVisible();
  await user.click(
    screen.getByRole("button", { name: "Show all affected items" }),
  );
  expect(
    await screen.findByText(otherHash, {
      selector: ".issue-item-list > li > strong",
    }),
  ).toBeVisible();
  expect(details?.get("severity")).toBe("warning");
  expect(details?.get("q")).toBe("hardlink");
  expect(screen.getByText(/3 maintenance issues/)).toBeVisible();
});

it("names recycle root and entries without exposing their internal keys as row headings", async () => {
  const base = {
    ...group.examples[0],
    code: "maintenance.preview.recycle-recovery-required",
    category: "automation",
    arrInstance: "",
    clientInstance: "qBit-General",
    severity: "warning",
    target: "maintenance",
    subjectType: "preview-recycle",
  };
  const path = "C:\\recycle\\retained-file.mkv";
  const root = { ...base, subjectId: "root" };
  const entry = {
    ...base,
    id: 2,
    subjectId: "QBIT-GENERAL|RECYCLE|INTERNAL-KEY",
    evidence: {
      operations: ["RecycleRetention"],
      files: [
        {
          torrentHash: null,
          torrentName: null,
          clientPath: null,
          localPath: path,
        },
      ],
    },
  };
  const unknown = {
    ...base,
    id: 3,
    subjectId: "QBIT-GENERAL|RECYCLE|UNKNOWN-KEY",
  };
  const historical = {
    ...entry,
    id: 4,
    subjectType: "preview-recycle-historical",
    subjectId: "QBIT-OLD|RECYCLE|HISTORICAL-KEY",
  };
  const discovery = {
    ...entry,
    id: 5,
    subjectType: "preview-recycle-discovery",
    subjectId: "discovery:INTERNAL-KEY",
    evidence: {
      ...entry.evidence,
      files: [
        { ...entry.evidence.files[0], localPath: "C:\\recycle\\category" },
      ],
    },
  };
  const posixDiscovery = {
    ...discovery,
    id: 7,
    subjectId: "discovery:POSIX-KEY",
    evidence: {
      ...entry.evidence,
      files: [
        { ...entry.evidence.files[0], localPath: "/recycle/category\\part" },
      ],
    },
  };
  const posixEntry = {
    ...entry,
    id: 8,
    subjectId: "RECYCLE:POSIX-KEY",
    evidence: {
      ...entry.evidence,
      files: [
        { ...entry.evidence.files[0], localPath: "/recycle/file\\part.mkv" },
      ],
    },
  };
  const discoveryUnknown = {
    ...unknown,
    id: 6,
    subjectType: "preview-recycle-discovery",
    subjectId: "discovery:UNKNOWN-KEY",
  };
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [
          {
            ...group,
            ...base,
            affected: 8,
            examples: [
              root,
              entry,
              unknown,
              historical,
              discovery,
              discoveryUnknown,
              posixDiscovery,
              posixEntry,
            ],
          },
        ],
      }),
    ),
  );
  const user = userEvent.setup();
  render(<IssuesView />);
  await user.click(
    await screen.findByText("The recycle area needs recovery", {
      selector: "summary strong",
    }),
  );
  expect(screen.getByText(/8 maintenance issues/)).toBeVisible();
  expect(
    screen.getByText("Recycle discovery directory: category", {
      selector: ".issue-item-list > li > strong",
    }),
  ).toBeVisible();
  expect(
    screen.getByText("Recycle discovery directory: category\\part", {
      selector: ".issue-item-list > li > strong",
    }),
  ).toBeVisible();
  expect(
    screen.getByText("Recycle entry: file\\part.mkv", {
      selector: ".issue-item-list > li > strong",
    }),
  ).toBeVisible();
  expect(
    screen.getByText("Recycle discovery directory unavailable", {
      selector: ".issue-item-list > li > strong",
    }),
  ).toBeVisible();
  expect(
    screen.getByText("Historical recycle entry: retained-file.mkv", {
      selector: ".issue-item-list > li > strong",
    }),
  ).toBeVisible();
  const heading = screen.getByText("Recycle entry: retained-file.mkv", {
    selector: ".issue-item-list > li > strong",
  });
  expect(heading).toBeVisible();
  expect(
    screen.getByText("Recycle storage root", {
      selector: ".issue-item-list > li > strong",
    }),
  ).toBeVisible();
  expect(
    screen.getByText("Recycle entry path unavailable", {
      selector: ".issue-item-list > li > strong",
    }),
  ).toBeVisible();
  const row = within(heading.closest("li")!);
  const technical = row.getByText(/Issue 2 ·/);
  expect(technical).toHaveTextContent(entry.subjectId);
  expect(technical).not.toBeVisible();
  await user.click(row.getByText("Technical details"));
  expect(technical).toBeVisible();
  await user.click(row.getByText("retained-file.mkv"));
  expect(row.getByText(path)).toBeVisible();
  const posixRow = within(
    screen
      .getByText("Recycle entry: file\\part.mkv", {
        selector: ".issue-item-list > li > strong",
      })
      .closest("li")!,
  );
  await user.click(posixRow.getByText("Technical details"));
  await user.click(posixRow.getByText("file\\part.mkv"));
  expect(posixRow.getByText("/recycle/file\\part.mkv")).toBeVisible();
});

it("removes a recovered group on automatic refresh", async () => {
  let recovered = false;
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: recovered ? 0 : 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: recovered ? [] : [group],
      }),
    ),
  );
  render(<IssuesView />);
  await screen.findByText("Temporary quality profile could not be prepared");
  recovered = true;
  await screen.findByText("No active issues match these filters.", undefined, {
    timeout: 8000,
  });
  expect(
    screen.queryByText("Temporary quality profile could not be prepared"),
  ).not.toBeInTheDocument();
}, 10000);

it("links grouped storage issues to each affected monitor", async () => {
  const reserve = {
    ...group,
    code: "storage.reserve",
    arrInstance: "",
    clientInstance: "qBit-General",
    title: "Download storage reserve needs attention",
  };
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [
          {
            ...reserve,
            examples: ["/first", "/second"].map((subjectId, index) => ({
              ...reserve,
              id: index + 1,
              subjectType: "storage",
              subjectId,
            })),
          },
        ],
      }),
    ),
  );
  const user = userEvent.setup();
  const destinations: unknown[] = [];
  const capture = (event: Event) =>
    destinations.push((event as CustomEvent).detail);
  window.addEventListener(NAVIGATE_TAB_EVENT, capture);
  try {
    render(<IssuesView />);
    await user.click(
      await screen.findByText(reserve.title, { selector: "summary strong" }),
    );
    await user.click(
      screen.getAllByRole("button", { name: "Edit free-space monitor" })[1]!,
    );
    expect(destinations).toEqual([
      {
        tab: "config",
        configDestination: {
          arr: undefined,
          client: "qBit-General",
          field: "FreeSpace",
          monitorPath: "/second",
        },
        preserveConfigDraft: true,
      },
    ]);
  } finally {
    window.removeEventListener(NAVIGATE_TAB_EVENT, capture);
  }
});

it.each([false, true])(
  "lists torrent metadata and blockers for a removal report (structured: %s)",
  async (structured) => {
    const blockers = [
      {
        code: "torrent.protected-tag",
        reason: "Blocking tag 'free_space_paused' is present",
        remediation: "Resolve the free-space policy.",
      },
      {
        code: "stalled.grace",
        reason: "StalledDelay=1440min; idle=696s; required=86400s",
        remediation:
          "Wait for the stalled grace; a negative delay disables removal.",
      },
    ];
    const issue = {
      ...group.examples[0],
      code: "torrent.removal.SeedingLimit",
      subjectType: "torrent",
      subjectId: "deadbeef",
      subjectName: "Season pack",
      clientInstance: "qBit-General",
      impact:
        "Torrent=Season pack; hash=deadbeef; client=qBit-General; category=sonarranime; intent=SeedingLimit. " +
        blockers
          .map(
            ({ code, reason, remediation }) =>
              `${code}: ${reason} Next: ${remediation}`,
          )
          .join("; "),
      evidence: structured
        ? {
            removal: {
              name: "Season pack",
              category: "sonarranime",
              intent: "SeedingLimit",
              blockers,
            },
          }
        : undefined,
    };
    server.use(
      http.get("/web/issues", () =>
        HttpResponse.json({
          available: true,
          total: 1,
          page: 0,
          pageSize: 50,
          pending: [],
          items: [
            { ...group, code: issue.code, affected: 1, examples: [issue] },
          ],
        }),
      ),
    );
    const user = userEvent.setup();
    render(<IssuesView />);
    await user.click(await screen.findByText("Torrent removal was blocked"));
    await user.click(screen.getByText("Technical details"));
    expect(screen.getByText("Removal rule").closest("li")).toHaveTextContent(
      "Seeding Limit",
    );
    expect(screen.getByText("Hash").closest("li")).toHaveTextContent(
      "deadbeef",
    );
    for (const blocker of blockers) {
      const bullet = screen
        .getByText(blocker.code, { selector: "li strong" })
        .closest("li");
      expect(bullet).toHaveTextContent(blocker.reason);
      expect(bullet).toHaveTextContent(blocker.remediation);
    }
  },
);

it("shows the observed dependency cause instead of static generic guidance", async () => {
  const failure = {
    dependency: "Arr",
    operation: "POST command",
    cause: "rate-limit",
    confidence: "observed",
    summary: "The dependency is throttling requests",
    remediation: "Wait for the advertised retry time.",
    httpStatus: 429,
    transportStatus: "Completed",
    retryAt: "2026-11-30T15:00:00Z",
  };
  const issue = {
    ...group.examples[0],
    code: "search.submission",
    subjectType: "search",
    subjectId: "42",
    title: "Arr: The dependency is throttling requests",
    evidence: { failure },
  };
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [{ ...group, code: issue.code, affected: 1, examples: [issue] }],
      }),
    ),
  );
  render(<IssuesView />);
  await userEvent.click((await screen.findAllByText(issue.title))[0]);
  expect(screen.getByText("HTTP status: 429")).toBeVisible();
  expect(screen.getByText(/Confidence: observed/)).toBeVisible();
  expect(screen.getByText(/Advertised retry time:/)).toBeVisible();
  expect(screen.queryByText("Arr rejected a search")).not.toBeInTheDocument();
});

it("uses the operation title for a resolved legacy error with an unknown cause", async () => {
  using copy = vi.spyOn(clipboard, "copyToClipboard").mockResolvedValue(true);
  const resolvedAt = "2026-12-09T14:15:36Z";
  const issue = {
    ...group.examples[0],
    code: "torrent.processing",
    title: "torrent processing: The cause could not be established",
    subjectType: "category",
    subjectId: "autobrr",
    resolvedAt,
    evidence: {
      detail: "Torrent processing deferred for a configuration change.",
      failure: {
        dependency: "torrent processing",
        operation: "process torrent",
        cause: "unknown",
        confidence: "unknown",
        summary: "The cause could not be established",
        remediation: "Check application logs.",
      },
    },
  };
  server.use(
    http.get("/web/issues", ({ request }) => {
      const resolved =
        new URL(request.url).searchParams.get("state") === "resolved";
      return HttpResponse.json({
        available: true,
        total: resolved ? 1 : 0,
        page: 0,
        pageSize: 50,
        pending: [],
        items: resolved
          ? [{ ...group, ...issue, affected: 1, examples: [issue] }]
          : [],
      });
    }),
  );
  const user = userEvent.setup();
  render(<IssuesView />);
  await user.selectOptions(screen.getByLabelText("Status"), "resolved");
  await user.click(
    await screen.findByText("Torrent processing did not complete", {
      selector: "summary strong",
    }),
  );
  expect(screen.getByText("The cause could not be established")).toBeVisible();
  expect(screen.queryByText(issue.title)).not.toBeInTheDocument();
  await user.click(screen.getByText("Technical details"));
  await user.click(screen.getByRole("button", { name: "Copy details" }));
  expect(copy).toHaveBeenCalledWith(
    expect.stringContaining("\nTorrent processing did not complete\n"),
  );
});

it("formats warning titles for the group, its diagnosed items, and pending reports", async () => {
  const failure = {
    dependency: "tracker",
    operation: "announce",
    cause: "dns",
    confidence: "observed",
    summary: "Name resolution failed.",
    remediation: "Check DNS.",
  };
  const issue = {
    ...group.examples[0],
    code: "automation.tracker-accounting",
    severity: "warning",
    title: "tracker: Name resolution failed.",
    evidence: { failure },
  };
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        items: [
          {
            ...group,
            code: issue.code,
            severity: issue.severity,
            title: issue.title,
            affected: 2,
            examples: [issue],
          },
        ],
        pending: [
          {
            report: {
              ...issue,
              code: "maintenance.preview.legacy",
              category: "automation",
              title: " legacy preview could not complete. ",
              evidence: null,
            },
            resolved: false,
          },
        ],
      }),
    ),
  );
  render(<IssuesView />);
  expect(
    await screen.findByText("Legacy preview could not complete"),
  ).toBeVisible();
  await userEvent.click(
    screen.getByText("Tracker accounting is unavailable", {
      selector: "summary strong",
    }),
  );
  expect(screen.getByText("Tracker: Name resolution failed")).toBeVisible();
});

it("navigates to the server's canonical client without changing historical identity", async () => {
  const identity = {
    clientInstance: "qBit-é",
    configuredClientInstance: "qBit-É",
  };
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [
          {
            ...group,
            ...identity,
            code: "automation.tracker-registration",
            target: "qbittorrent",
            affected: 1,
            examples: [
              {
                ...group.examples[0],
                ...identity,
                code: "automation.tracker-registration",
              },
            ],
          },
        ],
      }),
    ),
  );
  const destinations: unknown[] = [];
  const capture = (event: Event) =>
    destinations.push((event as CustomEvent).detail);
  window.addEventListener(NAVIGATE_TAB_EVENT, capture);
  try {
    render(<IssuesView />);
    await userEvent.click(
      await screen.findByText("Tracker registration needs attention"),
    );
    await userEvent.click(
      screen.getByRole("button", { name: "Review affected torrents" }),
    );
    expect(destinations).toEqual([
      {
        tab: "qbittorrent",
        qbitInstance: "qBit-É",
        qbitProtection: "registration",
      },
    ]);
  } finally {
    window.removeEventListener(NAVIGATE_TAB_EVENT, capture);
  }
});

it("shows unreadable evidence without losing the recorded issue", async () => {
  const subject = {
    ...group.examples[0],
    evidence: null,
    evidenceUnavailable: true,
  };
  server.use(
    http.get("/web/issues", () =>
      HttpResponse.json({
        available: true,
        total: 1,
        page: 0,
        pageSize: 50,
        pending: [],
        items: [{ ...group, affected: 1, examples: [subject] }],
      }),
    ),
  );
  render(<IssuesView />);
  const notice = await screen.findByText(
    "Stored issue evidence is unavailable. The issue remains recorded.",
  );
  await userEvent.click(notice.closest("details")!.querySelector("summary")!);
  expect(notice).toBeVisible();
  expect(
    screen.getByText("Observed profile 7; expected profile 9"),
  ).toBeInTheDocument();
});

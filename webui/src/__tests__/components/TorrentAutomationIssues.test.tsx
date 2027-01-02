import { expect, it, vi } from "vitest";
import { act, render, screen } from "@testing-library/react";
import type { TorrentAutomationStatus } from "../../api/types";
import { TorrentAutomationIssues } from "../../components/TorrentAutomationIssues";
import { getTorrentAutomationStatus } from "../../api/client";

vi.mock("../../api/client", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../../api/client")>()),
  getTorrentAutomationStatus: vi.fn(),
}));

const recoveredStatus: TorrentAutomationStatus = {
  protectionIssues: [],
  protection: [],
  recovery: [],
  inspections: [],
};
const oldIssueStatus: TorrentAutomationStatus = {
  ...recoveredStatus,
  protectionIssues: [
    {
      clientInstanceId: "client",
      code: "automation.client-network",
      subject: "client",
      title: "Old tracker failure",
      affectedTorrents: 1,
    },
  ],
};

it("separates a client named aggregate from all-client issue scope", async () => {
  vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
    ...recoveredStatus,
    protectionIssues: [
      {
        ...oldIssueStatus.protectionIssues![0]!,
        clientInstanceId: "aggregate",
        subject: "aggregate",
        title: "Selected client problem",
      },
      {
        ...oldIssueStatus.protectionIssues![0]!,
        clientInstanceId: "all",
        subject: "all",
        title: "Different client problem",
      },
    ],
  });
  const view = render(<TorrentAutomationIssues clientId="aggregate" />);
  expect(
    await screen.findByText("Torrent automation · 1 issue"),
  ).toBeInTheDocument();
  expect(screen.getByText("Selected client problem")).toBeInTheDocument();
  expect(
    screen.queryByText("Different client problem"),
  ).not.toBeInTheDocument();
  view.rerender(<TorrentAutomationIssues />);
  expect(
    await screen.findByText("Torrent automation · 2 issues"),
  ).toBeInTheDocument();
  expect(screen.getByText("Different client problem")).toBeInTheDocument();
});

it.each(["success", "error"])(
  "ignores stale %s after a newer poll confirms recovery",
  async (oldOutcome) => {
    vi.useFakeTimers();
    const mock = vi.mocked(getTorrentAutomationStatus).mockReset();
    let complete!: (status: TorrentAutomationStatus) => void;
    let fail!: (error: Error) => void;
    mock
      .mockImplementationOnce(
        () =>
          new Promise((resolve, reject) => {
            complete = resolve;
            fail = reject;
          }),
      )
      .mockResolvedValue(recoveredStatus);
    const view = render(<TorrentAutomationIssues clientId="client" />);
    try {
      await act(() => vi.advanceTimersByTimeAsync(15_000));
      expect(
        screen.getByText(/^Torrent automation · 0 issues$/),
      ).toBeInTheDocument();
      expect(
        screen.getByText("No reported recovery or protection issues."),
      ).toBeInTheDocument();
      await act(async () => {
        if (oldOutcome === "success") complete(oldIssueStatus);
        else fail(new Error("Old poll failed"));
      });
      expect(
        screen.getByText(/^Torrent automation · 0 issues$/),
      ).toBeInTheDocument();
      expect(screen.queryByText("Old tracker failure")).not.toBeInTheDocument();
      expect(screen.queryByRole("status")).not.toBeInTheDocument();
      const [oldSignal] = mock.mock.calls[0]!;
      const [currentSignal] = mock.mock.calls[1]!;
      expect(oldSignal?.aborted).toBe(true);
      expect(currentSignal?.aborted).toBe(false);
      view.unmount();
      expect(currentSignal?.aborted).toBe(true);
    } finally {
      view.unmount();
      vi.useRealTimers();
      mock.mockReset();
    }
  },
);

it("retains the current failure instead of displaying a stale success", async () => {
  vi.useFakeTimers();
  const mock = vi.mocked(getTorrentAutomationStatus).mockReset();
  let complete!: (status: TorrentAutomationStatus) => void;
  mock
    .mockImplementationOnce(
      () => new Promise((resolve) => (complete = resolve)),
    )
    .mockRejectedValue(new Error("Current poll failed"));
  const view = render(<TorrentAutomationIssues clientId="client" />);
  try {
    await act(() => vi.advanceTimersByTimeAsync(15_000));
    expect(screen.getByRole("status")).toHaveTextContent(
      "Torrent automation status is unavailable",
    );
    await act(async () => complete(oldIssueStatus));
    expect(screen.getByRole("status")).toHaveTextContent(
      "Torrent automation status is unavailable",
    );
    expect(screen.queryByText("Old tracker failure")).not.toBeInTheDocument();
  } finally {
    view.unmount();
    vi.useRealTimers();
    mock.mockReset();
  }
});

it("cancels hanging polls and stops polling after unmount", async () => {
  vi.useFakeTimers();
  const mock = vi.mocked(getTorrentAutomationStatus).mockReset();
  mock.mockImplementation(
    (signal) =>
      new Promise((_, reject) => {
        signal?.addEventListener(
          "abort",
          () => reject(new DOMException("Aborted", "AbortError")),
          { once: true },
        );
      }),
  );
  const view = render(<TorrentAutomationIssues clientId="client" />);
  try {
    await act(() => vi.advanceTimersByTimeAsync(30_000));
    expect(mock).toHaveBeenCalledTimes(3);
    expect(mock.mock.calls.map(([signal]) => signal?.aborted)).toEqual([
      true,
      true,
      false,
    ]);
    expect(screen.queryByRole("status")).not.toBeInTheDocument();
    view.unmount();
    expect(mock.mock.calls[2]![0]?.aborted).toBe(true);
    await act(() => vi.advanceTimersByTimeAsync(30_000));
    expect(mock).toHaveBeenCalledTimes(3);
  } finally {
    view.unmount();
    vi.useRealTimers();
    mock.mockReset();
  }
});

it("counts a shared client outage once across sixteen affected torrents", async () => {
  vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
    protectionIssues: [
      {
        clientInstanceId: "client",
        code: "automation.client-network",
        subject: "client",
        title: "Torrent client cannot reach multiple trackers",
        affectedTorrents: 16,
      },
    ],
    protection: Array.from({ length: 16 }, (_, i) => ({
      clientInstanceId: "client",
      torrentHash: String(i),
      torrentName: `Affected torrent ${i}`,
      tracker: "tracker.example",
      state: "unknown" as const,
      reason: "HnR protection remains active",
      recoveryStatus: "Announce requested; waiting for a fresh observation.",
      nextTrackerRetry: "2026-11-30T08:00:00Z",
      deadlineRisk: "unachievable",
      nativeStopLimitRisk: false,
      observedSeedSeconds: 0,
      remainingSeedSeconds: 194400,
      localEstimate: true,
    })),
    recovery: [],
    inspections: [],
  });
  render(<TorrentAutomationIssues clientId="client" />);
  await screen.findByText("Affected torrent 0");
  expect(
    screen.getAllByText(/Announce requested; waiting for a fresh observation/),
  ).toHaveLength(16);
  expect(screen.getAllByText(/Next tracker retry:/)).toHaveLength(16);
  expect(screen.getByText(/Torrent automation/)).toHaveTextContent(
    /^Torrent automation · 1 issue$/,
  );
  const issue = screen.getByText(
    "Torrent client cannot reach multiple trackers",
  );
  expect(issue.parentElement).toHaveTextContent("16 affected torrents");
  const observations = screen
    .getByText(/Torrent observations \(including issue details\)/)
    .closest("details");
  expect(observations).not.toHaveAttribute("open");
  expect(screen.getByText("Affected torrent 0").closest("details")).toBe(
    observations,
  );
});

it("shows a missed deadline and an estimated local clearance together", async () => {
  vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
    protection: [
      {
        clientInstanceId: "client",
        torrentHash: "hash",
        torrentName: "Still seeding",
        tracker: "tracker.example",
        state: "protected",
        reason: "Seeding requirements remain unmet.",
        deadlineRisk: "unachievable",
        deadlineMissed: true,
        trackerStatus: 2,
        recoveryExcluded: true,
        estimatedLocalClearance: "2026-12-03T11:00:00Z",
        observedSeedSeconds: 100,
        remainingSeedSeconds: 200,
        localEstimate: true,
      },
    ],
    recovery: [],
    inspections: [],
  });
  render(<TorrentAutomationIssues clientId="client" />);
  const item = (await screen.findByText("Still seeding")).parentElement;
  expect(item).toHaveTextContent("The configured deadline has passed.");
  expect(item).toHaveTextContent("If a recovery manifest owns the hold");
  expect(item).toHaveTextContent(
    /Estimated local clearance .* if seeding continues/,
  );
});

it("opens the selected client's registration group and shows protected rejections", async () => {
  const rejected = {
    clientInstanceId: "client",
    torrentHash: "rejected",
    torrentName: "Rejected entry",
    tracker: "tracker.example",
    state: "unknown",
    reason: "Waiting for tracker accounting.",
    deadlineRisk: "none",
    trackerRegistrationRejected: true,
    trackerReviewRequired: true,
    observedSeedSeconds: 0,
    remainingSeedSeconds: 200,
    localEstimate: true,
  };
  vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
    protection: [
      rejected,
      {
        ...rejected,
        clientInstanceId: "other",
        torrentName: "Different client",
      },
      {
        ...rejected,
        torrentHash: "storage",
        torrentName: "Storage pause",
        trackerRegistrationRejected: false,
        trackerReviewRequired: false,
        storagePauseRisk: true,
      },
    ],
    recovery: [],
    inspections: [],
  });
  render(
    <TorrentAutomationIssues
      clientId="client"
      protectionRequest={{ group: "registration" }}
    />,
  );
  const item = await screen.findByText("Rejected entry");
  expect(item.closest("details")).toHaveAttribute("open");
  expect(item.parentElement).toHaveTextContent(
    "Preserve the entry and its files",
  );
  expect(screen.queryByText("Different client")).not.toBeInTheDocument();
  expect(screen.queryByText("Storage pause")).not.toBeInTheDocument();
});

it.each([
  ["none", false, "0 issues"],
  ["warning", false, "0 issues"],
  ["critical", false, "0 issues"],
  ["unachievable", false, "0 issues"],
  ["unachievable", true, "1 issue"],
] as const)(
  "shows a managed storage pause with %s deadline risk and native limit=%s",
  async (deadlineRisk, nativeStopLimitRisk, count) => {
    vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
      protection: [
        {
          clientInstanceId: "client",
          torrentHash: "abc",
          torrentName: "Protected torrent",
          tracker: "tracker.example",
          state: "protected",
          deadlineRisk,
          deadlineMissed: deadlineRisk === "unachievable",
          storagePauseRisk: true,
          nativeStopLimitRisk,
          reason: "Paused by the free-space allocator.",
          observedSeedSeconds: 0,
          remainingSeedSeconds: 3600,
          localEstimate: true,
        },
      ],
      recovery: [],
      inspections: [],
    });
    render(<TorrentAutomationIssues clientId="client" />);
    const item = (await screen.findByText("Protected torrent")).parentElement;
    expect(screen.getByText(/Torrent automation/)).toHaveTextContent(count);
    expect(item).toHaveTextContent("Waiting for capacity");
    if (deadlineRisk === "unachievable") {
      expect(item).toHaveTextContent("The configured deadline has passed.");
    }
  },
);

it("shows handled tracker rejections without counting them as issues", async () => {
  vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
    protection: [],
    recovery: [],
    inspections: [],
    trackerIssues: [
      {
        clientInstanceId: "client",
        torrentHash: "managed",
        torrentName: "Managed torrent",
        reason: "Automatic cleanup is waiting for the configured grace period.",
        requiresAttention: false,
      },
      {
        clientInstanceId: "client",
        torrentHash: "unmanaged",
        torrentName: "Unmanaged torrent",
        reason: "Tracker rejection needs attention.",
      },
    ],
  });
  render(<TorrentAutomationIssues clientId="client" />);
  await screen.findByText("Managed torrent");
  expect(screen.getByText("Unmanaged torrent")).toBeInTheDocument();
  expect(screen.getByText(/Torrent automation/)).toHaveTextContent("1 issue");
});

it.each(["none", "unknown-eta", "critical"])(
  "reports actual deadline risk (%s) while respecting an ordinary user pause",
  async (deadlineRisk) => {
    vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
      protection: [
        {
          clientInstanceId: "client",
          torrentHash: "abc",
          torrentName: "Example",
          tracker: "tracker.example",
          state: "protected",
          reason: "User/unknown pause attribution blocks automatic resume.",
          deadlineRisk,
          nativeStopLimitRisk: false,
          observedSeedSeconds: 0,
          remainingSeedSeconds: 3600,
          localEstimate: true,
        },
      ],
      recovery: [],
      inspections: [],
    });
    render(<TorrentAutomationIssues clientId="client" />);
    if (deadlineRisk === "none") {
      await screen.findByText(/No reported recovery or protection issues/);
      expect(screen.getByText(/Torrent automation/)).toHaveTextContent(
        "0 issues",
      );
    } else {
      await screen.findByText("Example");
      expect(screen.getByText(/Torrent automation/)).toHaveTextContent(
        deadlineRisk === "critical" ? "1 issue" : "0 issues",
      );
    }
  },
);

it.each([
  ["invalid-protection-evidence", "Protection evidence needs review"],
  ["tracker-accounting-unconfirmed", "Tracker accounting unconfirmed"],
  ["no-tracker-reported", "No tracker reported"],
  ["no-matching-tracker-rule", "No matching tracker rule"],
  [undefined, undefined],
] as const)(
  "shows the protection explanation for %s",
  async (unknownReason, label) => {
    vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
      protection: [
        {
          clientInstanceId: "client",
          torrentHash: "abc",
          torrentName: "Example",
          tracker: "tracker.example",
          state: "unknown",
          unknownReason,
          reason: "Protection evidence retained.",
          deadlineRisk: "none",
          observedSeedSeconds: 0,
          remainingSeedSeconds: 0,
          localEstimate: true,
        },
      ],
      recovery: [],
      inspections: [],
    });
    render(<TorrentAutomationIssues clientId="client" />);
    await screen.findByText(/Protection evidence retained/);
    if (label) expect(screen.getByText(label)).toBeInTheDocument();
    expect(screen.getByText(/Torrent automation/)).toHaveTextContent(
      "0 issues",
    );
  },
);

it("counts a failed tracker once and displays its network error", async () => {
  vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
    protection: ["a", "b"].map((torrentHash) => ({
      clientInstanceId: "client",
      torrentHash,
      torrentName: torrentHash,
      tracker: "tracker.example",
      state: "unknown" as const,
      unknownReason: "tracker-accounting-unconfirmed" as const,
      trackerStatus: 4,
      trackerMessage: "Host not found",
      reason: "Tracker accounting is unconfirmed.",
      deadlineRisk: "none",
      observedSeedSeconds: 0,
      remainingSeedSeconds: 100,
      localEstimate: true,
    })),
    recovery: [],
    inspections: [],
  });
  render(<TorrentAutomationIssues clientId="client" />);
  await screen.findByText("a");
  expect(screen.getByText(/Torrent automation/)).toHaveTextContent("1 issue");
  expect(screen.getAllByText(/Host not found/)).toHaveLength(2);
});

it("keeps routine protection observations separate from actionable tracker issues", async () => {
  vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
    protectionIssues: [],
    protection: [
      {
        clientInstanceId: "client",
        torrentHash: "normal",
        torrentName: "Normal protected seeder",
        tracker: "tracker.example",
        state: "protected",
        seedingInProgress: true,
        reason: "Mandatory observed seeding is in progress.",
        deadlineRisk: "none",
        observedSeedSeconds: 100,
        remainingSeedSeconds: 200,
        localEstimate: true,
      },
    ],
    trackerIssues: [
      {
        clientInstanceId: "client",
        torrentHash: "attention",
        torrentName: "Actionable torrent",
        reason: "Tracker rejection needs attention.",
        requiresAttention: true,
      },
    ],
    recovery: [],
    inspections: [],
  });
  render(<TorrentAutomationIssues clientId="client" />);
  const actionable = await screen.findByText("Actionable torrent");
  expect(screen.getByText(/Torrent automation/)).toHaveTextContent("1 issue");
  const normal = screen.getByText("Normal protected seeder");
  const observations = normal.closest("details");
  expect(observations).not.toHaveAttribute("open");
  expect(actionable.closest("details")).not.toBe(observations);
});

it("counts only verified recovery and tracker issues for the selected client", async () => {
  const active = {
    clientInstanceId: "client",
    torrentHash: "active",
    torrentName: "Confirmed recovery",
    operation: "ErrorRecovery" as const,
    stage: "requested",
    reason: "Awaiting completion",
    attempts: 1,
  };
  vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
    protection: [],
    protectionIssues: [],
    recovery: [
      active,
      {
        ...active,
        torrentHash: "old",
        torrentName: "Unverified recovery",
        requiresAttention: false,
      },
      { ...active, clientInstanceId: "other", torrentName: "Other recovery" },
    ],
    trackerIssues: [
      {
        clientInstanceId: "client",
        torrentHash: "tracker",
        torrentName: "Unverified tracker",
        reason: "Awaiting verification",
        requiresAttention: false,
      },
    ],
    inspections: [],
  });
  render(<TorrentAutomationIssues clientId="client" />);
  const observation = await screen.findByText("Unverified recovery");
  expect(
    screen.getByText(/^Torrent automation · 1 issue$/),
  ).toBeInTheDocument();
  expect(screen.getByText("Confirmed recovery").closest("details")).not.toBe(
    observation.closest("details"),
  );
  expect(screen.getByText("Unverified tracker").closest("details")).toBe(
    observation.closest("details"),
  );
  expect(screen.queryByText("Other recovery")).not.toBeInTheDocument();
});

it("groups separate recovery operations by exact client and torrent without inflating the issue count", async () => {
  const active = {
    clientInstanceId: "client",
    torrentHash: "ABC",
    torrentName: "Shared torrent",
    operation: "ErrorRecovery" as const,
    stage: "checking",
    reason: "Awaiting verified error recovery",
    attempts: 1,
  };
  vi.mocked(getTorrentAutomationStatus).mockResolvedValue({
    ...recoveredStatus,
    recovery: [
      active,
      {
        ...active,
        torrentHash: "abc",
        operation: "RepairPaused",
        stage: "unconfirmed",
        reason: "Paused repair timed out",
      },
      {
        ...active,
        torrentHash: "second",
        torrentName: "Repair only",
        operation: "RepairPaused",
        stage: "requested",
      },
      {
        ...active,
        clientInstanceId: "other",
        torrentName: "Same hash on other client",
        operation: "RepairPaused",
      },
      {
        ...active,
        torrentHash: "old",
        torrentName: "Unreadable paused repair",
        operation: "RepairPaused",
        stage: "evidence-unavailable",
        requiresAttention: false,
      },
    ],
  });
  const view = render(<TorrentAutomationIssues clientId="client" />);
  expect(
    await screen.findByText("Torrent automation · 2 issues"),
  ).toBeInTheDocument();
  const item = screen.getByText("Shared torrent").parentElement!;
  expect(item).toHaveTextContent(
    "Error recovery · checking: Awaiting verified error recovery",
  );
  expect(item).toHaveTextContent(
    "Repair paused torrent · unconfirmed: Paused repair timed out",
  );
  expect(screen.getAllByText("Shared torrent")).toHaveLength(1);
  expect(
    screen.getByText("Unreadable paused repair").parentElement,
  ).toHaveTextContent("Repair paused torrent · evidence-unavailable");
  expect(
    screen.queryByText("Same hash on other client"),
  ).not.toBeInTheDocument();
  view.rerender(<TorrentAutomationIssues />);
  expect(
    await screen.findByText("Torrent automation · 3 issues"),
  ).toBeInTheDocument();
  expect(screen.getByText("Same hash on other client")).toBeInTheDocument();
});

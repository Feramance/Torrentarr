import { expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import { TorrentAutomationIssues } from "../../components/TorrentAutomationIssues";
import { getTorrentAutomationStatus } from "../../api/client";

vi.mock("../../api/client", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../../api/client")>()),
  getTorrentAutomationStatus: vi.fn(),
}));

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
          reason: "User/unknown pause ownership blocks automatic resume.",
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

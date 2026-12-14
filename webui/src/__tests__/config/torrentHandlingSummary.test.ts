import { expect, it } from "vitest";
import {
  getArrTorrentHandlingSummary,
  getQbitTorrentHandlingSummary,
  getTrackerSummary,
} from "../../config/torrentHandlingSummary";
it("describes completion fractions as percentages", () => {
  const summary = getArrTorrentHandlingSummary({
    Torrent: { MaximumDeletablePercentage: 0.99 },
  });
  expect(summary).toContain("99% completion");
  expect(summary).not.toContain("0.99%");
});

it("explains mandatory completion-based protection without claiming legacy-off clearance", () => {
  const summary = getQbitTorrentHandlingSummary({
    CategorySeeding: { Protection: { Enabled: false } },
    Trackers: [
      { Name: "Configured tracker", Protection: { CompletionMode: "time" } },
    ],
  });
  const tracker = getTrackerSummary({
    Name: "Configured tracker",
    Protection: { CompletionMode: "time" },
  });
  expect(tracker).not.toContain("48 hours");
  expect(tracker).toContain("Settings not specified here inherit");
  expect(tracker).toContain("Ratio never replaces required seeding time");
  expect(summary).not.toContain("Configured tracker");
  expect(summary).toContain("Other applicable tracker obligations still apply");
  expect(summary).not.toContain("may be removed as soon as");
});

it("describes legacy tracker-message deletion as disabled", () => {
  const summary = getArrTorrentHandlingSummary({
    Torrent: {
      SeedingMode: {
        RemoveDeadTrackers: true,
        RemoveTrackerWithMessage: ["unregistered"],
      },
    },
  });
  expect(summary).toContain("Tracker messages cannot directly delete torrents");
  expect(summary).not.toContain("can trigger removal");
});

it("describes unified OR clearance and unconditional partial preservation", () => {
  const summary = getTrackerSummary({
    Protection: {
      CompletionMode: "or",
      MinimumRatio: 1,
      AllowClientRatioClearance: true,
      MinimumSeedHours: 192,
    },
  });
  expect(summary).toContain("Completed clearance: or");
  expect(summary).toContain("Minimum completed seed time: 192 hours");
  expect(summary).not.toContain("Accounting grace: 60 minutes");
  expect(summary).toContain(
    "Incomplete torrents at or above the inherited threshold",
  );
});

it("shows retirement requirements with inherited and explicitly disabled settings", () => {
  const summary = getQbitTorrentHandlingSummary({
    CategorySeeding: {
      MinimumReportedSeeders: 3,
      MinimumUploadInactivitySeconds: 3600,
      Categories: [{ Name: "movies", MinimumUploadInactivitySeconds: 0 }],
    },
  });
  expect(summary).toContain("at least 3 reported seeders and");
  expect(summary).toContain("verified upload inactivity");
  expect(summary).toContain(
    "For movies, automatic retirement also requires at least 3 reported seeders.",
  );
});

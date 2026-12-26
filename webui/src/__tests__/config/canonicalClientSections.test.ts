import { expect, it } from "vitest";
import {
  buildSectionChanges,
  buildSectionDeleteChanges,
  editableClientId,
  sectionKeysFromChanges,
} from "../../pages/config/configDocumentUtils";

it("uses only the selected canonical client section even with similar IDs", () => {
  const original = {
    TorrentClient: {
      qBit: { Host: "original", Maintenance: { Enabled: false } },
      "qBit.extra": { Host: "unrelated" },
    },
  };
  const changed = {
    TorrentClient: {
      qBit: { Host: "draft", Maintenance: { Enabled: true } },
      "qBit.extra": { Host: "other draft" },
    },
  };
  const changes = buildSectionChanges(
    changed,
    original,
    "TorrentClient.qBit.Maintenance",
    new Map(),
  );
  expect(changes).toEqual({ "TorrentClient.qBit.Maintenance.Enabled": true });
  expect(sectionKeysFromChanges(changes)).toEqual(["TorrentClient.qBit"]);
  expect(editableClientId("qBit.extra")).toBe(false);
  expect(editableClientId("qBit")).toBe(true);
});

it("renames the canonical client with a whole-section deletion and retains the original disk ID for deletion", () => {
  const old = {
    TorrentClient: { qBit: { Host: "server", Password: "[redacted]" } },
  };
  const next = { TorrentClient: { seedbox: old.TorrentClient.qBit } };
  const renames = new Map([["TorrentClient.qBit", "TorrentClient.seedbox"]]);
  expect(
    buildSectionChanges(next, old, "TorrentClient.seedbox", renames),
  ).toEqual({
    "TorrentClient.qBit": null,
    "TorrentClient.seedbox.Host": "server",
    "TorrentClient.seedbox.Password": "[redacted]",
  });
  expect(
    buildSectionDeleteChanges("TorrentClient.seedbox", old, renames),
  ).toEqual({ "TorrentClient.qBit": null });
});

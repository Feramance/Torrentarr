import { expect, it } from "vitest";
import { findConfigIdentity } from "../../config/configIdentity";
import { getValue, setValue } from "../../pages/config/configDocumentUtils";

it("keeps Unicode client paths independent when reading and changing protection", () => {
  const first = "qBit-İ";
  const second = "qBit-i\u0307";
  const doc = {
    TorrentClient: {
      [first]: { TrackerRecoveryEnabled: true },
      [second]: { TrackerRecoveryEnabled: false },
    },
  };
  expect(
    getValue(doc, ["torrentclient", second, "TrackerRecoveryEnabled"]),
  ).toBe(false);
  setValue(doc, ["torrentclient", second, "TrackerRecoveryEnabled"], true);
  expect(doc.TorrentClient[second].TrackerRecoveryEnabled).toBe(true);
  setValue(doc, ["TorrentClient", first, "trackerrecoveryenabled"], false);
  expect(doc.TorrentClient[second].TrackerRecoveryEnabled).toBe(true);
});

it("accepts a unique ASCII casing alias and refuses ambiguous aliases", () => {
  expect(findConfigIdentity(["qBit", "client"], "QBIT")).toBe("qBit");
  expect(findConfigIdentity(["qBit", "Qbit"], "QBIT")).toBeUndefined();
  expect(findConfigIdentity(["qBit", "Qbit"], "qBit")).toBe("qBit");
  const doc = { id: { enabled: false }, ID: { enabled: true } };
  expect(getValue(doc, ["Id", "enabled"])).toBeUndefined();
  setValue(doc, ["Id", "enabled"], true);
  expect(doc).toEqual({ id: { enabled: false }, ID: { enabled: true } });
});

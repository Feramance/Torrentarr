import { describe, expect, it } from "vitest";
import {
  namedBrowseEntityKey,
  normalizeNamedBrowseRows,
} from "../../pages/arrCatalog/utils";

describe.each(["artist", "author"] as const)(
  "%s browse row normalization",
  (key) => {
    it("preserves nested and flat legacy row behavior without changing input", () => {
      const nested = { id: " 7 ", Title: "Nested title", monitored: true };
      const flat = { id: "8", Title: "Flat title" };
      const raw = [
        null,
        "invalid",
        {},
        { [key]: nested },
        flat,
        { name: "Unknown", id: " " },
        { id: "bad" },
      ];
      expect(normalizeNamedBrowseRows(raw, key)).toEqual([
        { [key]: { ...nested, id: 7 } },
        { [key]: { ...flat, id: 8, name: "Flat title" } },
        { [key]: { name: "Unknown", id: " " } },
        { [key]: { id: "bad" } },
      ]);
      expect(nested.id).toBe(" 7 ");
      expect(flat.id).toBe("8");
    });
  },
);

it.each([
  [{ id: 0, name: "Zero" }, "id:0"],
  [{ id: " 6 ", name: "Six" }, "id:6"],
  [{ id: "", name: "Blank" }, "n:Blank"],
  [{ id: "bad", name: "Unknown" }, "n:Unknown"],
  [{ id: Infinity }, "n:"],
] as const)("retains the original row key for %j", (row, key) => {
  expect(namedBrowseEntityKey(row)).toBe(key);
});

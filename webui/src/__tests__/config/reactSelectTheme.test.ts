import { describe, expect, it } from "vitest";
import { getSelectStyles } from "../../config/reactSelectTheme";

describe("form control focus styling", () => {
  it.each([true, false])(
    "uses a single neutral focus border (dark=%s)",
    (dark) => {
      const styles = getSelectStyles(dark);
      const focused = styles.control({}, { isFocused: true });
      const unfocused = styles.control({}, { isFocused: false });

      expect(focused).toMatchObject({
        borderColor: "var(--on-surface)",
        boxShadow: "none",
        outline: "none",
        "&:hover": { borderColor: "var(--on-surface)" },
      });
      expect(unfocused).toMatchObject({
        borderColor: "var(--control-border)",
        boxShadow: "none",
        outline: "none",
      });
    },
  );
});

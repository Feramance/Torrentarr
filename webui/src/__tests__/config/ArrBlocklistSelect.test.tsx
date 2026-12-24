import { useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { FieldGroup } from "../../pages/config/configFieldComponents";
import { getArrFieldSets } from "../../pages/config/configFields";

vi.mock("../../context/WebUIContext", () => ({
  useWebUI: () => ({ theme: "dark" }),
}));

function rules(section: string) {
  return getArrFieldSets(section).generalFields.find(
    (field) => field.path?.at(-1) === "ArrErrorCodesToBlocklist",
  )!;
}

function Editor({
  initial,
  section = "Sonarr-TV",
  changed,
}: {
  initial: string[];
  section?: string;
  changed: (value: unknown) => void;
}) {
  const [value, setValue] = useState(initial);
  return (
    <FieldGroup
      title={null}
      fields={[rules(section)]}
      basePath={[section]}
      state={{ [section]: { ArrErrorCodesToBlocklist: value } }}
      onChange={(_path, _field, next) => {
        setValue(next as string[]);
        changed(next);
      }}
    />
  );
}

describe("Arr blocklist checkbox dropdown", () => {
  it("uses only the instance's Arr rejection options", () => {
    expect(
      rules("Sonarr-TV").ruleOptions?.some(
        (option) => option.id === "arr-rule:invalid-episode",
      ),
    ).toBe(true);
    expect(
      rules("Sonarr-TV").ruleOptions?.some(
        (option) => option.id === "arr-rule:invalid-movie",
      ),
    ).toBe(false);
    expect(
      rules("Lidarr-Music").ruleOptions?.some(
        (option) => option.id === "arr-rule:sample",
      ),
    ).toBe(false);
    expect(
      rules("Readarr-Books").ruleOptions?.some(
        (option) => option.id === "arr-rule:book-match",
      ),
    ).toBe(true);
  });

  it("selects only the chosen rule and can untick it", async () => {
    const changed = vi.fn();
    render(<Editor initial={[]} changed={changed} />);
    const combo = screen.getByRole("combobox", {
      name: /Arr Error Codes To Blocklist/i,
    });
    combo.focus();
    await userEvent.keyboard("{ArrowDown}");
    const sample = screen.getByRole("option", { name: "Sample" });
    expect(sample).toHaveTextContent("☐");
    await userEvent.click(sample);
    expect(changed).toHaveBeenLastCalledWith(["arr-rule:sample"]);
    expect(screen.getByRole("option", { name: "Sample" })).toHaveTextContent(
      "☑",
    );
    await userEvent.click(screen.getByRole("option", { name: "Sample" }));
    expect(changed).toHaveBeenLastCalledWith([]);
  });

  it("preserves arbitrary configured strings and makes them available to reselect", async () => {
    const changed = vi.fn();
    const legacy = "  My own rejection, case sensitive  ";
    render(<Editor initial={[legacy]} changed={changed} />);
    screen
      .getByRole("combobox", { name: /Arr Error Codes To Blocklist/i })
      .focus();
    await userEvent.keyboard("{ArrowDown}");
    const option = screen.getByRole("option", {
      name: /Legacy exact: My own rejection/,
    });
    expect(option).toHaveTextContent("☑");
    await userEvent.click(option);
    expect(changed).toHaveBeenLastCalledWith([]);
    await userEvent.click(
      screen.getByRole("option", { name: /Legacy exact: My own rejection/ }),
    );
    expect(changed).toHaveBeenLastCalledWith([legacy]);
  });
});

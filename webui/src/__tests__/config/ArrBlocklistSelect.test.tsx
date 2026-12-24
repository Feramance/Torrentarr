import { useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { FieldGroup } from "../../pages/config/configFieldComponents";
import { getArrFieldSets } from "../../pages/config/configFields";

vi.mock("../../context/WebUIContext", () => ({
  useWebUI: () => ({ theme: "dark" }),
}));

const sample = { id: "arr-rule:sample", label: "Sample" };
const quality = "arr-rule:episode-quality";
const oldQuality = {
  id: quality,
  label: "Not an upgrade for existing episode file(s)",
};
const newQuality = {
  id: quality,
  label:
    "Not an upgrade for existing episode file(s). Existing quality: {quality}. New Quality {quality}.",
};

function rules(section: string) {
  return getArrFieldSets(section).generalFields.find(
    (field) => field.path?.at(-1) === "ArrErrorCodesToBlocklist",
  )!;
}

function Editor({
  initial,
  version,
  options,
  changed,
}: {
  initial: string[];
  version: string | null;
  options: { id: string; label: string }[];
  changed: (value: unknown) => void;
}) {
  const [value, setValue] = useState(initial);
  return (
    <FieldGroup
      title={null}
      fields={[
        { ...rules("Sonarr-TV"), ruleVersion: version, ruleOptions: options },
      ]}
      basePath={["Sonarr-TV"]}
      state={{ "Sonarr-TV": { ArrErrorCodesToBlocklist: value } }}
      onChange={(_path, _field, next) => {
        setValue(next as string[]);
        changed(next);
      }}
    />
  );
}

async function openSelector() {
  screen
    .getByRole("combobox", { name: /Arr Error Codes To Blocklist/i })
    .focus();
  await userEvent.keyboard("{ArrowDown}");
}

describe("Version verified Arr blocklist checkbox dropdown", () => {
  it("never exposes the static cross-version union", () => {
    for (const section of [
      "Sonarr-TV",
      "Radarr-Movies",
      "Lidarr-Music",
      "Readarr-Books",
    ]) {
      expect(rules(section).ruleOptions).toEqual([]);
    }
  });

  it("uses verified wording while retaining the same selected ID after an upgrade", async () => {
    const changed = vi.fn();
    const { rerender } = render(
      <Editor
        initial={[quality]}
        changed={changed}
        version="3.0.10.1567"
        options={[oldQuality, sample]}
      />,
    );
    await openSelector();
    expect(
      screen.getByRole("option", { name: oldQuality.label }),
    ).toHaveTextContent("☑");
    expect(
      screen.queryByRole("option", { name: newQuality.label }),
    ).not.toBeInTheDocument();
    await userEvent.keyboard("{Escape}");
    rerender(
      <Editor
        initial={[quality]}
        changed={changed}
        version="5.0.0.3190"
        options={[newQuality, sample]}
      />,
    );
    await openSelector();
    expect(
      screen.queryByRole("option", { name: oldQuality.label }),
    ).not.toBeInTheDocument();
    expect(
      screen.getByRole("option", { name: newQuality.label }),
    ).toHaveTextContent("☑");
    expect(changed).not.toHaveBeenCalled();
  });

  it("selects and deselects only the chosen verified option", async () => {
    const changed = vi.fn();
    render(
      <Editor
        initial={[]}
        changed={changed}
        version="5.0.0.3190"
        options={[newQuality, sample]}
      />,
    );
    await openSelector();
    const option = screen.getByRole("option", { name: "Sample" });
    expect(option).toHaveTextContent("☐");
    await userEvent.click(option);
    expect(changed).toHaveBeenLastCalledWith([sample.id]);
    expect(screen.getByRole("option", { name: "Sample" })).toHaveTextContent(
      "☑",
    );
    await userEvent.click(screen.getByRole("option", { name: "Sample" }));
    expect(changed).toHaveBeenLastCalledWith([]);
  });

  it("preserves hidden custom and retired selections when changing valid checkboxes", async () => {
    const changed = vi.fn();
    const legacy = "  My own rejection, case sensitive  ";
    const retired = "arr-rule:episode-language-legacy";
    render(
      <Editor
        initial={[legacy, retired]}
        changed={changed}
        version="5.0.0.3190"
        options={[newQuality, sample]}
      />,
    );
    expect(
      screen.getByText(/2 saved selections are not verified/),
    ).toBeInTheDocument();
    await openSelector();
    expect(screen.queryByText(/My own rejection/)).not.toBeInTheDocument();
    expect(
      screen.queryByText(/episode-language-legacy/),
    ).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole("option", { name: "Sample" }));
    expect(changed).toHaveBeenLastCalledWith([legacy, retired, sample.id]);
    await userEvent.keyboard("{Escape}");
    await userEvent.click(
      screen.getByRole("button", { name: "Clear unavailable selections" }),
    );
    expect(changed).toHaveBeenLastCalledWith([sample.id]);
  });

  it("does not reveal or discard selections while the Arr version is unverified", () => {
    const changed = vi.fn();
    render(
      <Editor
        initial={[quality, "Custom old wording"]}
        changed={changed}
        version={null}
        options={[newQuality, sample]}
      />,
    );
    expect(
      document.getElementById("Sonarr-TV.ArrErrorCodesToBlocklist"),
    ).toBeDisabled();
    expect(screen.queryByText(/Custom old wording/)).not.toBeInTheDocument();
    expect(screen.queryByText(newQuality.label)).not.toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Clear unavailable selections" }),
    ).not.toBeInTheDocument();
    expect(changed).not.toHaveBeenCalled();
  });
});

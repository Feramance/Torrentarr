import { fireEvent, render } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import { ArrModal } from "./ArrModal";

it("keeps keyboard focus in the modal, closes with Escape, and restores focus", async () => {
  const opener = document.createElement("button");
  document.body.appendChild(opener);
  opener.focus();
  const close = vi.fn();
  const user = userEvent.setup();
  const { getByRole, unmount } = render(
    <ArrModal title="Movie" onClose={close}>
      <a href="/detail">Details</a>
    </ArrModal>,
  );
  const closeButton = getByRole("button", { name: "Close" });
  expect(document.activeElement).toBe(closeButton);
  await user.tab({ shift: true });
  expect(document.activeElement).toBe(getByRole("link"));
  await user.tab();
  expect(document.activeElement).toBe(closeButton);
  fireEvent.keyDown(closeButton, { key: "Escape" });
  expect(close).toHaveBeenCalledOnce();
  unmount();
  expect(document.activeElement).toBe(opener);
  opener.remove();
});

it("wraps keyboard focus through a disclosure and skips its collapsed controls", async () => {
  const user = userEvent.setup();
  const { getByRole, getByText } = render(
    <ArrModal title="Artist" onClose={vi.fn()}>
      <details>
        <summary>Album</summary>
        <a href="/detail">Track details</a>
      </details>
    </ArrModal>,
  );
  const close = getByRole("button", { name: "Close" });
  const summary = getByText("Album");

  await user.tab({ shift: true });
  expect(summary).toHaveFocus();
  await user.tab();
  expect(close).toHaveFocus();

  summary.focus();
  fireEvent.click(summary);
  expect(summary.closest("details")).toHaveProperty("open", true);
  await user.tab();
  expect(getByRole("link", { name: "Track details" })).toHaveFocus();
  await user.tab();
  expect(close).toHaveFocus();
});

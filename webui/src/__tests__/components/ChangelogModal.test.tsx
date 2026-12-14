import { fireEvent, render, screen, within } from "@testing-library/react";
import { expect, it, vi } from "vitest";
import { ChangelogModal } from "../../components/ChangelogModal";

const release = {
  currentVersion: "7.0.0",
  changelog: "Release notes",
  changelogUrl: null,
  repositoryUrl: "",
};

it("keeps the welcome acknowledgement and restores focus on Escape dismissal", () => {
  const trigger = document.body.appendChild(document.createElement("button"));
  trigger.focus();
  const { unmount } = render(
    <ChangelogModal {...release} variant="welcome" onClose={() => unmount()} />,
  );
  try {
    const dialog = screen.getByRole("dialog", {
      name: /welcome to torrentarr/i,
    });
    expect(
      within(dialog).getByRole("button", { name: /close/i }),
    ).toBeVisible();
    expect(
      within(dialog).getByRole("button", { name: "Got it!" }),
    ).toBeVisible();
    fireEvent(dialog, new Event("cancel", { cancelable: true }));
    expect(dialog).not.toBeInTheDocument();
    expect(trigger).toHaveFocus();
  } finally {
    trigger.remove();
  }
});

it("keeps the update dialog open while the update starts", () => {
  const onClose = vi.fn();
  render(
    <ChangelogModal
      {...release}
      variant="updateAvailable"
      updating
      onClose={onClose}
    />,
  );
  const dialog = screen.getByRole("dialog", { name: /update available/i });
  expect(within(dialog).getByRole("button", { name: /close/i })).toBeDisabled();
  fireEvent(dialog, new Event("cancel", { cancelable: true }));
  expect(onClose).not.toHaveBeenCalled();
});

it("restores the launcher even if it lost focus during the update check", () => {
  const { getByRole } = render(<button type="button">Check Updates</button>);
  const launcher = getByRole("button", { name: "Check Updates" });
  const notes = render(
    <ChangelogModal
      {...release}
      variant="upToDate"
      returnFocus={launcher}
      onClose={() => notes.unmount()}
    />,
  );
  fireEvent.click(screen.getByRole("button", { name: /^close/i }));
  expect(launcher).toHaveFocus();
});

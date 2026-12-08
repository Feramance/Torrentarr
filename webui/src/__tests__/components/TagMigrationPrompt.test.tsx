import { beforeEach, expect, it, vi } from "vitest";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { getTagMigrationStatus, migrateTorrentTags } from "../../api/client";
import { TagMigrationPrompt } from "../../components/TagMigrationPrompt";
import { ToastProvider } from "../../context/ToastContext";

vi.mock("../../api/client", () => ({
  getTagMigrationStatus: vi.fn(),
  migrateTorrentTags: vi.fn(),
}));

const client = { clientId: "seedbox", legacyTags: ["qBitrr-ignored"] };
const proposal = { clients: [client], unavailableClients: [] };

function prompt(connectionKey = "connected") {
  return (
    <ToastProvider>
      <TagMigrationPrompt connectionKey={connectionKey} visible />
    </ToastProvider>
  );
}

beforeEach(() => {
  vi.resetAllMocks();
  sessionStorage.clear();
});

it("offers migration when a client reconnects and remembers dismissal for the session", async () => {
  vi.mocked(getTagMigrationStatus)
    .mockResolvedValueOnce({ clients: [], unavailableClients: ["seedbox"] })
    .mockResolvedValue(proposal);
  const view = render(prompt("offline"));
  await waitFor(() => expect(getTagMigrationStatus).toHaveBeenCalledTimes(1));
  expect(screen.queryByRole("dialog")).toBeNull();

  view.rerender(prompt());
  await screen.findByRole("dialog", { name: "Migrate qBitrr torrent tags?" });
  expect(migrateTorrentTags).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button", { name: "Keep legacy tags" }));
  expect(screen.queryByRole("dialog")).toBeNull();

  view.unmount();
  render(prompt());
  expect(getTagMigrationStatus).toHaveBeenCalledTimes(2);
  expect(migrateTorrentTags).not.toHaveBeenCalled();
});

it("migrates only after confirmation and retries a per-client failure", async () => {
  const migrate = vi.mocked(migrateTorrentTags);
  vi.mocked(getTagMigrationStatus).mockResolvedValue(proposal);
  let finish: (
    value: Awaited<ReturnType<typeof migrateTorrentTags>>,
  ) => void = () => {};
  migrate.mockImplementationOnce(
    () =>
      new Promise((resolve) => {
        finish = resolve;
      }),
  );
  const result = { clientId: "seedbox", tagsMigrated: 0, torrentsUpdated: 0 };
  render(prompt());
  fireEvent.click(await screen.findByRole("button", { name: "Migrate tags" }));
  expect(migrate).toHaveBeenCalledWith([client]);
  expect(screen.getByRole("button", { name: "Migrating…" })).toBeDisabled();

  finish([{ ...result, error: "Could not verify assignments." }]);
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "Could not verify assignments.",
  );
  vi.mocked(getTagMigrationStatus).mockResolvedValue({
    clients: [],
    unavailableClients: [],
  });
  migrate.mockResolvedValueOnce([{ ...result, tagsMigrated: 1, error: null }]);
  fireEvent.click(screen.getByRole("button", { name: "Retry migration" }));
  await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
  expect(migrate).toHaveBeenCalledTimes(2);
});

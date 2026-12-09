import { beforeEach, expect, it, vi } from "vitest";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import {
  getTagMigrationJob,
  getTagMigrationStatus,
  migrateTorrentTags,
} from "../../api/client";
import { TagMigrationPrompt } from "../../components/TagMigrationPrompt";
import { ToastProvider } from "../../context/ToastContext";

vi.mock("../../api/client", () => ({
  getTagMigrationStatus: vi.fn(),
  getTagMigrationJob: vi.fn(),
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

it("tracks a confirmed migration while closed and retries a per-client failure", async () => {
  const migrate = vi.mocked(migrateTorrentTags);
  const poll = vi.mocked(getTagMigrationJob);
  vi.mocked(getTagMigrationStatus).mockResolvedValue(proposal);
  migrate.mockResolvedValueOnce({ id: "first", state: "queued" });
  poll.mockResolvedValueOnce({
    id: "first",
    state: "completed",
    result: [
      {
        clientId: "seedbox",
        tagsMigrated: 0,
        torrentsUpdated: 0,
        error: "Could not verify assignments.",
      },
    ],
  });
  render(prompt());
  fireEvent.click(await screen.findByRole("button", { name: "Migrate tags" }));
  expect(migrate).toHaveBeenCalledWith([client]);
  await screen.findByRole("status");
  fireEvent.click(screen.getByText("Close", { selector: "button" }));
  expect(screen.queryByRole("dialog")).toBeNull();
  fireEvent.click(
    await screen.findByRole(
      "button",
      { name: "Review tag migration" },
      { timeout: 2000 },
    ),
  );
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "Could not verify assignments.",
  );

  vi.mocked(getTagMigrationStatus).mockResolvedValue({
    clients: [],
    unavailableClients: [],
  });
  migrate.mockResolvedValueOnce({ id: "retry", state: "queued" });
  poll.mockResolvedValueOnce({
    id: "retry",
    state: "completed",
    result: [
      { clientId: "seedbox", tagsMigrated: 1, torrentsUpdated: 1, error: null },
    ],
  });
  fireEvent.click(screen.getByRole("button", { name: "Retry migration" }));
  await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull(), {
    timeout: 2000,
  });
  expect(migrate).toHaveBeenCalledTimes(2);
});

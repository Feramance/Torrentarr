import { beforeEach, expect, it, vi } from "vitest";
import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import {
  getTagMigrationJob,
  getTagMigrationStatus,
  migrateTorrentTags,
} from "../../api/client";
import { TagMigrationPrompt } from "../../components/TagMigrationPrompt";
import { useTagMigration } from "../../hooks/useTagMigration";
import { ToastProvider } from "../../context/ToastContext";

vi.mock("../../api/client", () => ({
  getTagMigrationStatus: vi.fn(),
  getTagMigrationJob: vi.fn(),
  migrateTorrentTags: vi.fn(),
}));

const client = {
  clientId: "seedbox",
  legacyTags: ["qBitrr-ignored", "qBitrr-imported"],
};
const other = { clientId: "remote", legacyTags: ["qBitrr-ignored"] };
const remaining = { ...client, legacyTags: ["qBitrr-imported"] };
const inventory = (...clients: (typeof client)[]) => ({
  clients,
  unavailableClients: [],
});

function Harness({ connectionKey }: { connectionKey: string }) {
  const migration = useTagMigration(connectionKey);
  return (
    <>
      {migration.clients.map(({ clientId }) => (
        <article key={clientId} aria-label={clientId}>
          <button onClick={() => migration.openClient(clientId)}>
            Migrate legacy tags
          </button>
        </article>
      ))}
      <TagMigrationPrompt migration={migration} visible />
    </>
  );
}

function prompt(connectionKey = "connected") {
  return (
    <ToastProvider>
      <Harness connectionKey={connectionKey} />
    </ToastProvider>
  );
}

beforeEach(() => {
  vi.resetAllMocks();
  localStorage.clear();
  sessionStorage.clear();
});

it("detects tags on reconnect and keeps an explicit dismissal per client across reloads", async () => {
  const status = vi.mocked(getTagMigrationStatus);
  status
    .mockResolvedValueOnce({ clients: [], unavailableClients: ["seedbox"] })
    .mockResolvedValue(inventory(client));
  const view = render(prompt("offline"));
  await waitFor(() => expect(status).toHaveBeenCalledTimes(1));
  expect(screen.queryByRole("dialog")).toBeNull();

  view.rerender(prompt());
  await screen.findByRole("dialog");
  fireEvent.click(screen.getByRole("button", { name: "Keep legacy tags" }));
  expect(screen.queryByRole("dialog")).toBeNull();
  view.unmount();

  status.mockResolvedValue(inventory(client, other));
  render(prompt());
  const dialog = within(await screen.findByRole("dialog"));
  expect(dialog.getByText(/remote/)).toBeInTheDocument();
  expect(dialog.queryByText(/seedbox/)).toBeNull();
  expect(
    within(screen.getByRole("article", { name: "seedbox" })).getByRole(
      "button",
    ),
  ).toBeEnabled();
  expect(migrateTorrentTags).not.toHaveBeenCalled();
});

it("reopens after partial migration and retries only the refreshed remaining tags", async () => {
  const migrate = vi.mocked(migrateTorrentTags);
  const poll = vi.mocked(getTagMigrationJob);
  const status = vi.mocked(getTagMigrationStatus);
  status
    .mockResolvedValueOnce(inventory(client))
    .mockResolvedValueOnce(inventory(remaining))
    .mockResolvedValue(inventory());
  migrate.mockResolvedValueOnce({ id: "first", state: "queued" });
  poll.mockResolvedValueOnce({
    id: "first",
    state: "completed",
    result: [
      {
        clientId: client.clientId,
        tagsMigrated: 0,
        torrentsUpdated: 0,
        error: "Could not verify assignments.",
      },
    ],
  });
  render(prompt());
  fireEvent.click(await screen.findByRole("button", { name: "Migrate tags" }));
  expect(migrate).toHaveBeenCalledWith([client]);
  await screen.findByText("Migration queued", { selector: "p" });
  fireEvent.click(screen.getByRole("button", { name: "Close", exact: true }));
  expect(screen.queryByRole("dialog")).toBeNull();

  const alert = await screen.findByRole("alert", {}, { timeout: 2000 });
  expect(alert).toHaveTextContent("Could not verify assignments.");
  const retry = screen.getByRole("button", { name: "Retry migration" });
  expect(screen.getByText("qBitrr-imported")).toBeInTheDocument();
  expect(screen.queryByText("qBitrr-ignored")).toBeNull();

  migrate.mockResolvedValueOnce({ id: "retry", state: "queued" });
  poll.mockResolvedValueOnce({
    id: "retry",
    state: "completed",
    result: [
      {
        clientId: client.clientId,
        tagsMigrated: 1,
        torrentsUpdated: 1,
        error: null,
      },
    ],
  });
  fireEvent.click(retry);
  expect(migrate).toHaveBeenLastCalledWith([remaining]);
  await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull(), {
    timeout: 2000,
  });
  expect(screen.queryByRole("article", { name: client.clientId })).toBeNull();
});

it("opens a dismissed client from its card and migrates only that client's tags", async () => {
  vi.mocked(getTagMigrationStatus).mockResolvedValue(inventory(client, other));
  vi.mocked(migrateTorrentTags).mockResolvedValue({
    id: "manual",
    state: "queued",
  });
  render(prompt());
  fireEvent.click(
    await screen.findByRole("button", { name: "Keep legacy tags" }),
  );
  expect(screen.queryByRole("dialog")).toBeNull();
  fireEvent.click(
    within(screen.getByRole("article", { name: "seedbox" })).getByRole(
      "button",
    ),
  );
  const dialog = within(await screen.findByRole("dialog"));
  expect(dialog.getByText(/seedbox/)).toBeInTheDocument();
  expect(dialog.queryByText(/remote/)).toBeNull();
  const confirm = dialog.getByRole("button", { name: "Migrate tags" });
  await waitFor(() => expect(confirm).toBeEnabled());
  fireEvent.click(confirm);
  expect(migrateTorrentTags).toHaveBeenCalledWith([client]);
});

it("treats closing the initial prompt as a temporary action", async () => {
  vi.mocked(getTagMigrationStatus).mockResolvedValue(inventory(client));
  const view = render(prompt());
  await screen.findByRole("dialog");
  fireEvent.keyDown(screen.getByRole("dialog"), { key: "Escape" });
  expect(screen.queryByRole("dialog")).toBeNull();
  view.unmount();
  render(prompt());
  expect(await screen.findByRole("dialog")).toBeInTheDocument();
});

it("blocks retries with stale tags when the verification refresh fails", async () => {
  const status = vi.mocked(getTagMigrationStatus);
  status
    .mockResolvedValueOnce(inventory(client))
    .mockRejectedValueOnce(new Error("offline"))
    .mockResolvedValue(inventory(remaining));
  vi.mocked(migrateTorrentTags).mockRejectedValueOnce(
    new Error("Migration request failed"),
  );
  render(prompt());
  fireEvent.click(await screen.findByRole("button", { name: "Migrate tags" }));
  const alert = await screen.findByRole("alert");
  await waitFor(() =>
    expect(alert).toHaveTextContent("Could not refresh the legacy tags"),
  );
  expect(
    screen.getByRole("button", { name: "Retry migration" }),
  ).toBeDisabled();
  fireEvent.click(screen.getByRole("button", { name: "Refresh tags" }));
  await waitFor(() =>
    expect(
      screen.getByRole("button", { name: "Retry migration" }),
    ).toBeEnabled(),
  );
  expect(screen.queryByText("qBitrr-ignored")).toBeNull();
});

it("reopens from the current inventory when the job status expires", async () => {
  vi.mocked(getTagMigrationStatus)
    .mockResolvedValueOnce(inventory(client))
    .mockResolvedValue(inventory(remaining));
  vi.mocked(migrateTorrentTags).mockResolvedValue({
    id: "expired",
    state: "queued",
  });
  vi.mocked(getTagMigrationJob).mockRejectedValue(new Error("404 Not Found"));
  render(prompt());
  fireEvent.click(await screen.findByRole("button", { name: "Migrate tags" }));
  await screen.findByText("Migration queued", { selector: "p" });
  fireEvent.click(screen.getByRole("button", { name: "Close", exact: true }));
  const alert = await screen.findByRole("alert", {}, { timeout: 2000 });
  expect(alert).toHaveTextContent("The migration status expired");
  expect(screen.getByRole("button", { name: "Retry migration" })).toBeEnabled();
  expect(screen.queryByText("qBitrr-ignored")).toBeNull();
});

it("submits only the exact Unicode client selected from its card", async () => {
  const first = { ...client, clientId: "qBit-İ" };
  const second = { ...other, clientId: "qBit-i\u0307" };
  vi.mocked(getTagMigrationStatus).mockResolvedValue(inventory(first, second));
  vi.mocked(migrateTorrentTags).mockResolvedValue({
    id: "manual-unicode",
    state: "queued",
  });
  render(prompt());
  const card = await screen.findByRole("article", {
    name: second.clientId,
    exact: true,
  });
  fireEvent.click(within(card).getByRole("button"));
  const confirm = within(await screen.findByRole("dialog")).getByRole(
    "button",
    { name: "Migrate tags" },
  );
  await waitFor(() => expect(confirm).toBeEnabled());
  fireEvent.click(confirm);
  expect(migrateTorrentTags).toHaveBeenCalledWith([second]);
});

it("retains safe old ASCII dismissals without hiding clients behind ambiguous Unicode keys", async () => {
  localStorage.setItem(
    "torrentarr:dismissedTagMigrationClients:",
    JSON.stringify(["seedbox", "qbit-k", "qbit-i\u0307"]),
  );
  const fixture = ["QBit-K", "QBit-K", "qBit-İ", "qBit-i\u0307"].map(
    (clientId) => ({ ...other, clientId }),
  );
  vi.mocked(getTagMigrationStatus).mockResolvedValue(
    inventory({ ...client, clientId: "SEEDBOX" }, ...fixture),
  );
  render(prompt());
  const dialog = within(await screen.findByRole("dialog"));
  expect(dialog.queryByText(/SEEDBOX/)).toBeNull();
  for (const { clientId } of fixture)
    expect(dialog.getByText(`${clientId} · 1 tag`)).toBeInTheDocument();
});

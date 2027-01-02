import { fireEvent, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { expect, it, vi } from "vitest";
import { getFailedTorrentDestinations } from "../../api/client";
import { FailedTorrentDestinations } from "../../pages/config/FailedTorrentDestinations";

vi.mock("../../api/client", () => ({ getFailedTorrentDestinations: vi.fn() }));

it("offers independent destinations and identifies Arr-managed categories", async () => {
  vi.mocked(getFailedTorrentDestinations).mockResolvedValue([
    {
      client: "local",
      available: true,
      categories: [
        { name: "parked", arrOwner: null, unavailableReason: null },
        { name: "tv", arrOwner: "Sonarr", unavailableReason: "Arr managed" },
      ],
    },
    { client: "seedbox", available: false, categories: [] },
  ]);
  const onChange = vi.fn();
  render(
    <FailedTorrentDestinations
      category="movies"
      value={[{ Client: "seedbox", Category: "other" }]}
      onChange={onChange}
    />,
  );
  const user = userEvent.setup();
  await user.click(await screen.findByText("seedbox → other"));
  expect(
    screen.getByRole("combobox", { name: "Destination on seedbox" }),
  ).toBeDisabled();
  await user.click(screen.getByText("local → No destination"));
  const local = await screen.findByRole("combobox", {
    name: "Destination on local",
  });
  expect(
    screen.getByRole("option", { name: "tv — Arr managed by Sonarr" }),
  ).toBeDisabled();
  fireEvent.change(local, { target: { value: "parked" } });
  expect(onChange).toHaveBeenCalledWith([
    { Client: "seedbox", Category: "other" },
    { Client: "local", Category: "parked" },
  ]);
});

it("edits only the exact destination when Unicode client IDs have the same JS lowercase", async () => {
  const first = "qBit-İ";
  const second = "qBit-i\u0307";
  vi.mocked(getFailedTorrentDestinations).mockResolvedValue(
    [first, second].map((client) => ({
      client,
      available: true,
      categories: ["old", "new"].map((name) => ({
        name,
        arrOwner: null,
        unavailableReason: null,
      })),
    })),
  );
  const onChange = vi.fn();
  render(
    <FailedTorrentDestinations
      category="movies"
      value={[{ Client: first, Category: "old" }]}
      onChange={onChange}
    />,
  );
  await userEvent.click(await screen.findByText(`${second} → No destination`));
  fireEvent.change(
    screen.getByRole("combobox", {
      name: `Destination on ${second}`,
      exact: true,
    }),
    { target: { value: "new" } },
  );
  expect(onChange).toHaveBeenCalledWith([
    { Client: first, Category: "old" },
    { Client: second, Category: "new" },
  ]);
});

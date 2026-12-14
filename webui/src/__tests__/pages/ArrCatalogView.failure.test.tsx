import { expect, it, vi } from "vitest";
import { fireEvent, render, screen } from "@testing-library/react";
import { ArrCatalogView } from "../../pages/ArrCatalogView";

vi.mock("../../pages/arrCatalog/radarrDefinition", () => {
  throw new Error("old deployment chunk missing");
});
it("offers an in-place retry before a full reload when a catalog definition fails", async () => {
  render(<ArrCatalogView kind="radarr" active />);
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "Unable to load catalog",
  );
  expect(screen.queryByRole("button", { name: "Reload page" })).toBeNull();
  fireEvent.click(screen.getByRole("button", { name: "Retry" }));
  expect(
    await screen.findByRole("button", { name: "Reload page" }),
  ).toBeVisible();
});

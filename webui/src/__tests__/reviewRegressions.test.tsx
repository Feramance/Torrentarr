import { LidarrAlbumDetailBody } from "../components/arr/LidarrAlbumDetailBody";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { fireEvent, render, screen, act } from "@testing-library/react";
import { pathnameUrlBase, resetUrlBaseCacheForTests } from "../api/urlBase";
import { sectionHasCategoryChanges } from "../pages/config/configValidation";
import { SecureField } from "../pages/config/configFieldComponents";
import {
  ToastProvider,
  useToast,
  resetToastDedupeForTests,
} from "../context/ToastContext";
import { useArrBrowseMode } from "../hooks/useArrBrowseMode";

beforeEach(() => {
  localStorage.clear();
  resetToastDedupeForTests();
});
afterEach(() => {
  document.querySelector("base")?.remove();
  window.history.replaceState({}, "", "/");
  resetUrlBaseCacheForTests();
  vi.restoreAllMocks();
});

it.each(["/index.html", "/prefix", "/prefix/", "/nested/prefix/ui"])(
  "resolves deployment entry %s",
  (path) => {
    window.history.replaceState({}, "", path);
    expect(pathnameUrlBase()).toBe(
      path === "/index.html"
        ? ""
        : path.startsWith("/nested")
          ? "/nested/prefix"
          : "/prefix",
    );
  },
);
it("uses the injected base for nested bare deployment entries", () => {
  window.history.replaceState({}, "", "/nested/prefix/");
  const base = document.createElement("base");
  base.href = "/nested/prefix/";
  document.head.append(base);
  expect(pathnameUrlBase()).toBe("/nested/prefix");
});
it.each([
  ["Settings", { Settings: { FailedCategory: "new" } }],
  ["qBit", { qBit: { ManagedCategories: ["new"] } }],
  [
    "TorrentClient.remote",
    { TorrentClient: { remote: { ManagedCategories: ["new"] } } },
  ],
  ["Radarr", { Radarr: { Managed: false } }],
])("detects category-affecting edits in %s", (section, edited) => {
  expect(sectionHasCategoryChanges(section, edited, {})).toBe(true);
});
it("generates a 128-bit hex credential without a weak random fallback", () => {
  const random = vi
    .spyOn(crypto, "getRandomValues")
    .mockImplementation((bytes) => {
      (bytes as Uint8Array).fill(171);
      return bytes;
    });
  const change = vi.fn();
  render(
    <SecureField label="Token" value="" onChange={change} isWebApiToken />,
  );
  fireEvent.click(screen.getByRole("button", { name: /generate|refresh/i }));
  expect(random).toHaveBeenCalled();
  expect(change).toHaveBeenCalledWith("ab".repeat(16));
});
it("keeps the saved Web API token redacted and lets the operator reveal a replacement", () => {
  const change = vi.fn();
  const field = (value: string) => (
    <SecureField label="Token" value={value} onChange={change} isWebApiToken />
  );
  const { rerender } = render(field("[redacted]"));
  expect(screen.getByLabelText("Token")).toHaveValue("");
  expect(screen.getByRole("button", { name: "Show Token" })).toBeDisabled();
  fireEvent.change(screen.getByLabelText("Token"), {
    target: { value: "draft-token" },
  });
  expect(change).toHaveBeenCalledWith("draft-token");

  rerender(field("draft-token"));
  fireEvent.click(screen.getByRole("button", { name: "Show Token" }));
  expect(screen.getByLabelText("Token")).toHaveAttribute("type", "text");
  expect(screen.getByLabelText("Token")).toHaveValue("draft-token");
});

it("shows a repeated toast immediately after dismissal", () => {
  let actions!: ReturnType<typeof useToast>;
  function Harness() {
    actions = useToast();
    return (
      <>
        {actions.toasts.map((t) => (
          <p key={t.id}>{t.message}</p>
        ))}
      </>
    );
  }
  render(
    <ToastProvider>
      <Harness />
    </ToastProvider>,
  );
  act(() => actions.push("retry", "error"));
  act(() => actions.dismiss(actions.toasts[0].id));
  act(() => actions.push("retry", "error"));
  expect(screen.getByText("retry")).toBeInTheDocument();
});
it("migrates the previous catalog browse preference to its Torrentarr key", () => {
  localStorage.setItem("qbitrr.arrBrowseMode.radarr", "list");
  localStorage.setItem("torrentarr.arrBrowseMode.radarr", "icon");
  function Harness() {
    return <p>{useArrBrowseMode("radarr").mode}</p>;
  }
  render(<Harness />);
  expect(screen.getByText("list")).toBeInTheDocument();
  expect(localStorage.getItem("torrentarr.arrBrowseMode.radarr")).toBe("list");
  expect(localStorage.getItem("qbitrr.arrBrowseMode.radarr")).toBeNull();
});

it("shows held Lidarr metadata as awaiting automatic verification", () => {
  render(
    <LidarrAlbumDetailBody
      category="music"
      entry={{
        album: { title: "Album", reason: "FileMetadataUnavailable" },
        tracks: [{ id: 1, title: "Track", reason: "FileMetadataUnavailable" }],
      }}
    />,
  );
  expect(screen.getAllByText("Awaiting automatic verification")).toHaveLength(
    2,
  );
  expect(screen.queryByText("FileMetadataUnavailable")).not.toBeInTheDocument();
});

it("displays verified track seconds without guessing legacy units", () => {
  render(
    <LidarrAlbumDetailBody
      category="music"
      entry={{
        album: { title: "Album" },
        totals: { available: 0, monitored: 0 },
        tracks: [
          { id: 1, title: "Long recording", duration: 9000 },
          { id: 2, title: "Short recording", duration: 6 },
          { id: 3, title: "Unknown duration", duration: null },
        ],
      }}
    />,
  );
  expect(screen.getByText("150:00")).toBeInTheDocument();
  expect(screen.getByText("0:06")).toBeInTheDocument();
  expect(
    screen.getByRole("row", { name: /Unknown duration/ }),
  ).toHaveTextContent("—");
});

it("loads and applies backend settings when both browser stores are unavailable", async () => {
  const api = await import("../api/client");
  const { WebUIProvider, useWebUI } = await import("../context/WebUIContext");
  vi.spyOn(api, "getConfig").mockResolvedValue({
    WebUI: { Theme: "Light", ViewDensity: "Compact" },
  });
  vi.spyOn(api, "watchConfiguration").mockImplementation(
    (_receive, signal) =>
      new Promise((resolve) =>
        signal.addEventListener("abort", () => resolve(), { once: true }),
      ),
  );
  vi.spyOn(api, "updateConfig").mockResolvedValue({
    configReloaded: true,
    reloadType: "live",
  });
  for (const store of ["localStorage", "sessionStorage"] as const)
    vi.spyOn(window, store, "get").mockImplementation(() => {
      throw new Error("blocked");
    });
  function Harness() {
    const ui = useWebUI();
    return (
      <button onClick={() => ui.setTheme("dark")}>
        {ui.theme} {ui.viewDensity}
      </button>
    );
  }
  render(
    <ToastProvider>
      <WebUIProvider>
        <Harness />
      </WebUIProvider>
    </ToastProvider>,
  );
  fireEvent.click(await screen.findByRole("button", { name: "light compact" }));
  expect(document.documentElement).toHaveAttribute("data-theme", "dark");
  expect(api.updateConfig).toHaveBeenCalledWith({
    changes: { "WebUI.Theme": "Dark" },
  });
});

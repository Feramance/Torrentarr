import {
  configSections,
  type ConfigSection,
} from "../../config/settingsSections";
import React from "react";
import {
  describe,
  it,
  expect,
  vi,
  beforeAll,
  afterAll,
  afterEach,
} from "vitest";
import {
  act,
  fireEvent,
  render,
  screen,
  within,
  waitFor,
} from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import type { ReactNode } from "react";
import { MaintenanceView } from "../../pages/MaintenanceView";
import { CONFIG_SCHEMA } from "../../config/configFields.generated";
import { NAVIGATE_TAB_EVENT } from "../../utils/navigateTab";
import { ConfigView } from "../../pages/ConfigView";
import { ToastProvider, ToastViewport } from "../../context/ToastContext";
import { WebUIProvider } from "../../context/WebUIContext";
import * as api from "../../api/client";

const server = setupServer(
  http.get("/web/config/schema", () => HttpResponse.json(CONFIG_SCHEMA)),
  http.get("/web/processes", () => HttpResponse.json({ processes: [] })),
  http.post("/web/arr/test-connection", () =>
    HttpResponse.json({ success: true, message: "Connected" }),
  ),
  http.post("/web/arr/rejection-rules", () =>
    HttpResponse.json({ version: null, options: [] }),
  ),
  http.get("/web/torrent-clients", () =>
    HttpResponse.json(
      ["qBit", "seedbox"].map((id) => ({ id, connected: true })),
    ),
  ),
  http.get("/web/maintenance/status", () =>
    HttpResponse.json({ running: false, operations: [], armed: {} }),
  ),
  http.get("/web/maintenance/history", () => HttpResponse.json([])),
);

beforeAll(() => server.listen({ onUnhandledRequest: "bypass" }));
afterEach(() => {
  server.resetHandlers();
  vi.restoreAllMocks();
});
afterAll(() => server.close());

const okUpdateResponse = {
  status: "ok",
  configReloaded: false,
  reloadType: "none",
  affectedInstances: [],
};

// Config with qBit + qBit-1 + one Radarr instance
const configWithInstances = {
  Settings: { LoopSleepTimer: 5, FailedCategory: "failed" },
  WebUI: { Port: 6969, Theme: "Dark", LiveArr: false },
  TorrentClient: {
    qBit: {
      Type: "qbittorrent",
      Host: "localhost",
      Port: 8080,
      Disabled: false,
    },
    "qBit-1": {
      Type: "qbittorrent",
      Host: "192.168.1.100",
      Port: 9090,
      Disabled: false,
    },
  },
  "Radarr-1080": {
    Managed: true,
    URI: "http://radarr:7878",
    APIKey: "abc123",
    Category: "radarr",
  },
};

// Config with only the qBit instance
const configQbitOnly = {
  Settings: { LoopSleepTimer: 5 },
  WebUI: { Port: 6969, LiveArr: false },
  TorrentClient: {
    qBit: {
      Type: "qbittorrent",
      Host: "localhost",
      Port: 8080,
      Disabled: false,
    },
  },
};

function Wrapper({ children }: { children: ReactNode }) {
  return (
    <ToastProvider>
      <WebUIProvider>
        {children}
        <ToastViewport />
      </WebUIProvider>
    </ToastProvider>
  );
}

function ConfigHarness(props: React.ComponentProps<typeof ConfigView>) {
  const [section, setSection] = React.useState<ConfigSection>("general");
  return (
    <>
      <nav aria-label="Configuration sections">
        {(Object.keys(configSections) as ConfigSection[]).map((key) => (
          <button key={key} onClick={() => setSection(key)}>
            {configSections[key]}
          </button>
        ))}
      </nav>
      <ConfigView {...props} section={section} onSectionChange={setSection} />
    </>
  );
}

function renderConfig(props: React.ComponentProps<typeof ConfigView> = {}) {
  return render(<ConfigHarness {...props} />, { wrapper: Wrapper });
}

async function openSection(name: string): Promise<void> {
  await waitFor(() =>
    expect(
      screen.queryByText("Loading configuration…"),
    ).not.toBeInTheDocument(),
  );
  const instance = screen.queryByRole("dialog", { name: /^Configure / });
  if (instance) {
    await userEvent.click(
      within(instance).getByRole("button", { name: "Cancel" }),
    );
  }
  if (
    [
      "General",
      "Interface & Access",
      "Authentication",
      "Integrations",
    ].includes(name)
  ) {
    await userEvent.click(
      screen.getByRole("button", { name: new RegExp(`^${name}(?: •)?$`) }),
    );
    return;
  }
  await userEvent.click(
    screen.getByRole("button", { name: "Torrent Clients", exact: true }),
  );
  let button = screen.queryByRole("button", {
    name: `Edit ${name}`,
    exact: true,
  });
  if (!button) {
    await userEvent.click(
      screen.getByRole("button", { name: "Integrations", exact: true }),
    );
    button = screen.getByRole("button", {
      name: `Edit ${name}`,
      exact: true,
    });
  }
  await userEvent.click(button);
}

it("groups the new Arr fields with the settings they control", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithInstances)),
  );
  renderConfig();
  await openSection("Radarr-1080");

  const group = (name: string) =>
    within(
      screen.getByRole("heading", { name, exact: true }).closest("section")!,
    );
  expect(
    group("Proactive search controls").getByRole("textbox", {
      name: "Active-download ceiling",
    }),
  ).toBeVisible();
  expect(
    group("Quiet hours").getByRole("textbox", { name: "Quiet hours timezone" }),
  ).toBeVisible();
  expect(
    group("Failed torrents and import rescue").getByRole("checkbox", {
      name: "Rescue supported blocked imports",
    }),
  ).toBeVisible();
  expect(
    group("Stall safeguards").getByRole("checkbox", {
      name: "Reset stalled grace on download progress",
    }),
  ).toBeVisible();
  expect(
    group("File filtering").getByRole("textbox", {
      name: "Shared file filter lists",
    }),
  ).toBeVisible();
});

it("offers the supported issue alert types in the General editor", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithInstances)),
  );
  renderConfig();
  const issueTypes = await screen.findByRole("combobox", {
    name: "Issue types",
  });
  await userEvent.click(issueTypes);
  expect(
    within(screen.getByRole("listbox"))
      .getAllByRole("option")
      .map((option) => option.textContent),
  ).toEqual(["worker", "import", "tracker"]);
  await userEvent.click(screen.getByRole("option", { name: "tracker" }));
  expect(screen.getByRole("button", { name: "Remove tracker" })).toBeVisible();
});

it("saves the explicit choice to keep protection off for an unchanged monitor list", async () => {
  const config = {
    ...configQbitOnly,
    TorrentClient: {
      qBit: {
        ...configQbitOnly.TorrentClient.qBit,
        FreeSpace: [],
        Migration: {
          Notices: [
            "no unambiguous local monitor path; free-space protection remains disabled until configured",
          ],
        },
      },
    },
  };
  const save = vi.fn();
  server.use(
    http.get("/web/config", () => HttpResponse.json(config)),
    http.post("/web/config", async ({ request }) => {
      save(await request.json());
      config.TorrentClient.qBit.Migration.Notices = [];
      return HttpResponse.json(okUpdateResponse);
    }),
  );
  renderConfig();
  await openSection("qBit");
  await userEvent.click(
    screen.getByRole("button", { name: "Keep free-space protection off" }),
  );
  await waitFor(() =>
    expect(save).toHaveBeenCalledWith({
      changes: { "TorrentClient.qBit.FreeSpace": [] },
      keepFreeSpaceProtectionOff: "TorrentClient.qBit.FreeSpace",
    }),
  );
  await waitFor(() =>
    expect(
      screen.queryByRole("button", { name: "Keep free-space protection off" }),
    ).not.toBeInTheDocument(),
  );
});

it("requires confirmation before changing the draft to disable authentication", async () => {
  server.use(
    http.get("/web/config", () =>
      HttpResponse.json({
        ...configQbitOnly,
        WebUI: { ...configQbitOnly.WebUI, AuthDisabled: false },
      }),
    ),
  );
  const user = userEvent.setup();
  renderConfig();
  await openSection("Authentication");
  const authDisabled = screen.getByLabelText("Auth Disabled");
  await user.click(authDisabled);
  const warning = screen.getByRole("dialog", {
    name: "Disable authentication?",
  });
  await user.click(within(warning).getByRole("button", { name: "Cancel" }));
  expect(authDisabled).toBeVisible();
  expect(authDisabled).toHaveFocus();
  expect(authDisabled).not.toBeChecked();
  await user.click(authDisabled);
  await user.keyboard("{Escape}");
  expect(authDisabled).toBeVisible();
  expect(authDisabled).toHaveFocus();
  expect(authDisabled).not.toBeChecked();
  await user.click(authDisabled);
  await user.click(
    screen.getByRole("button", { name: "Disable authentication" }),
  );
  expect(authDisabled).toBeVisible();
  expect(authDisabled).toHaveFocus();
  expect(authDisabled).toBeChecked();
});

it("lists every client together by name with the same controls and shared settings", async () => {
  server.use(
    http.get("/web/config", () =>
      HttpResponse.json({
        ...configQbitOnly,
        TorrentClient: {
          ...configQbitOnly.TorrentClient,
          "a-transmission": {
            Type: "transmission",
            Host: "transmission",
            Port: 9091,
            Disabled: true,
          },
          "z-qbit": { Type: "qbittorrent", Host: "seedbox", Port: 8080 },
        },
      }),
    ),
  );
  renderConfig();
  await openSection("a-transmission");
  expect(
    screen.getByRole("navigation", { name: "Configuration sections" }),
  ).toBeInTheDocument();
  expect(
    screen.getByRole("button", { name: "Add torrent client" }),
  ).toBeInTheDocument();
  for (const name of ["a-transmission", "qBit", "z-qbit"]) {
    await openSection(name);
    const editor = screen.getByRole("dialog", {
      name: /^Configure /,
    });
    expect(
      within(editor).getByText("Managed Categories", { exact: true }),
    ).toBeInTheDocument();
    expect(
      within(editor).getByRole("button", { name: "Open Shared Settings" }),
    ).toBeInTheDocument();
    expect(
      within(editor).getByRole("button", { name: "Delete", exact: true }),
    ).toBeInTheDocument();
  }
});

it("keeps the saved configuration section locked across navigation until the request completes", async () => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  const current = {
    ...structuredClone(configWithInstances),
    Settings: {
      ...configWithInstances.Settings,
      ConsoleLevel: "INFO",
      AutoUpdateCron: "0 3 * * 0",
      AutoUpdateChannel: "latest",
    },
  };
  const post = vi.fn(async () => {
    await gate;
    current.Settings.FailedCategory = "failed-updated";
    return HttpResponse.json(okUpdateResponse);
  });
  server.use(
    http.get("/web/config", () => HttpResponse.json(current)),
    http.post("/web/config", post),
  );
  renderConfig();
  const field = await screen.findByLabelText("Failed Category");
  fireEvent.change(field, { target: { value: "failed-updated" } });
  try {
    await userEvent.click(
      screen.getByRole("button", { name: "Save", exact: true }),
    );
    await waitFor(() => expect(post).toHaveBeenCalled());
    expect(field).toBeDisabled();
    await openSection("Interface & Access");
    const port = await screen.findByLabelText("WebUI Port");
    expect(port).toBeEnabled();
    fireEvent.change(port, { target: { value: "7000" } });
    await openSection("General");
    expect(await screen.findByLabelText("Failed Category")).toBeDisabled();
  } finally {
    release();
  }
  await waitFor(() =>
    expect(screen.getByLabelText("Failed Category")).toBeEnabled(),
  );
  await openSection("Interface & Access");
  expect(await screen.findByLabelText("WebUI Port")).toHaveValue("7000");
});

// ── delete button rendering ───────────────────────────────────────────────────

describe("ConfigView – delete button rendering", () => {
  it("renders a Delete button for the qBit instance", async () => {
    server.use(
      http.get("/web/config", () => HttpResponse.json(configWithInstances)),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
    );

    renderConfig();

    // Wait for config to load by checking for a known card header
    await openSection("qBit");
    expect(
      within(
        screen.getByRole("dialog", {
          name: /^Configure /,
        }),
      ).getByRole("button", {
        name: /delete/i,
      }),
    ).toBeInTheDocument();
  });

  it("renders a Delete button for the qBit-1 instance", async () => {
    server.use(
      http.get("/web/config", () => HttpResponse.json(configWithInstances)),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
    );

    renderConfig();

    await openSection("qBit-1");
    expect(
      within(
        screen.getByRole("dialog", {
          name: /^Configure /,
        }),
      ).getByRole("button", {
        name: /delete/i,
      }),
    ).toBeInTheDocument();
  });

  it("renders Delete buttons for Arr instances", async () => {
    server.use(
      http.get("/web/config", () => HttpResponse.json(configWithInstances)),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
    );

    renderConfig();

    await openSection("Radarr-1080");
    expect(
      within(
        screen.getByRole("dialog", {
          name: /^Configure /,
        }),
      ).getByRole("button", {
        name: /delete/i,
      }),
    ).toBeInTheDocument();
  });
});

// ── deleteQbitInstance logic ──────────────────────────────────────────────────

describe("ConfigView – section deletion", () => {
  it("persists only the confirmed section deletion", async () => {
    let current = structuredClone(configWithInstances);
    let changes: Record<string, unknown> = {};
    server.use(
      http.get("/web/config", () => HttpResponse.json(current)),
      http.post("/web/config", async ({ request }) => {
        changes = (
          (await request.json()) as { changes: Record<string, unknown> }
        ).changes;
        current = {
          ...current,
          TorrentClient: Object.fromEntries(
            Object.entries(current.TorrentClient).filter(
              ([key]) => changes[`TorrentClient.${key}`] !== null,
            ),
          ) as typeof current.TorrentClient,
        };
        return HttpResponse.json(okUpdateResponse);
      }),
    );
    const user = userEvent.setup();
    renderConfig();
    await openSection("qBit");
    await user.click(
      within(
        screen.getByRole("dialog", {
          name: /^Configure /,
        }),
      ).getByRole("button", {
        name: /delete/i,
      }),
    );
    await user.click(
      within(screen.getByRole("dialog")).getByRole("button", {
        name: "Remove",
      }),
    );
    await waitFor(() =>
      expect(screen.queryByText("qBit")).not.toBeInTheDocument(),
    );
    expect(changes).toEqual({ "TorrentClient.qBit": null });
    expect(screen.getByText("qBit-1")).toBeInTheDocument();
    expect(screen.queryByText("qBit")).not.toBeInTheDocument();
  });
  it("keeps the section when its confirmation is cancelled", async () => {
    server.use(
      http.get("/web/config", () => HttpResponse.json(configWithInstances)),
    );
    const user = userEvent.setup();
    renderConfig();
    await openSection("qBit-1");
    await user.click(
      within(
        screen.getByRole("dialog", {
          name: /^Configure /,
        }),
      ).getByRole("button", {
        name: /delete/i,
      }),
    );
    await user.click(
      within(screen.getByRole("dialog")).getByRole("button", {
        name: "Cancel",
      }),
    );
    expect(screen.getAllByText("qBit-1").length).toBeGreaterThan(0);
  });
});

describe("ConfigView – equal client names", () => {
  it("explains a duplicate name at the field and blocks saving it", async () => {
    const save = vi.fn(() => HttpResponse.json(okUpdateResponse));
    server.use(
      http.get("/web/config", () => HttpResponse.json(configWithInstances)),
      http.post("/web/config", save),
    );
    const user = userEvent.setup();
    renderConfig();
    await openSection("qBit");
    const editor = within(screen.getByRole("dialog", { name: /^Configure / }));
    const name = editor.getByPlaceholderText("seedbox");
    await user.clear(name);
    await user.type(name, "qBit-1{Tab}");
    expect(name).toHaveAccessibleDescription(
      'An instance named "qBit-1" already exists.',
    );
    await user.click(editor.getByRole("button", { name: "Save" }));
    expect(save).not.toHaveBeenCalled();
    expect(name).toHaveValue("qBit-1");
  });

  it.each([
    [["seedbox-renamed"], "ok"],
    [["seedbox-middle", "seedbox-renamed"], "ok"],
    [["seedbox-renamed"], "retry"],
    [["seedbox-renamed"], "queued"],
    [["seedbox-renamed"], "warning"],
    [["seedbox-renamed", "qBit"], "back"],
  ] as const)(
    "renames qBit through %j with save outcome %s",
    async (names, outcome) => {
      let changes: Record<string, unknown> = {};
      let renames: Record<string, string> = {};
      let saves = 0;
      server.use(
        http.get("/web/config", () =>
          HttpResponse.json({
            ...configQbitOnly,
            Settings: {
              ...configQbitOnly.Settings,
              ConsoleLevel: "INFO",
              NoInternetSleepTimer: 60,
              SearchLoopDelay: -1,
              IgnoreTorrentsYoungerThan: 0,
              AutoUpdateCron: "0 0 * * *",
              AutoUpdateChannel: "latest",
              MaxProcessRestarts: 5,
              ProcessRestartWindow: 3600,
              ProcessRestartDelay: 5,
            },
            WebUI: { ...configQbitOnly.WebUI, Host: "localhost" },
            TorrentClient: {
              qBit: {
                ...configQbitOnly.TorrentClient.qBit,
                CategorySeeding: {
                  MaxUploadRatio: 0,
                  DownloadRateLimitPerTorrent: -1,
                  UploadRateLimitPerTorrent: -1,
                  HitAndRunMode: "disabled",
                },
              },
            },
          }),
        ),
        http.post("/web/config", async ({ request }) => {
          const payload = (await request.json()) as {
            changes: Record<string, unknown>;
            renames: Record<string, string>;
          };
          changes = payload.changes;
          renames = payload.renames;
          saves++;
          if (outcome === "queued")
            return HttpResponse.json(
              { id: "rename-fixture", state: "queued" },
              { status: 202 },
            );
          if (outcome === "retry" && saves === 1)
            return HttpResponse.json(
              {
                error:
                  "Configuration is busy. Retry when processing completes.",
              },
              { status: 409 },
            );
          return HttpResponse.json({
            ...okUpdateResponse,
            warning:
              outcome === "warning"
                ? "Configuration saved, but workers failed to restart"
                : null,
          });
        }),
        http.get("/web/config/rename-jobs/rename-fixture", () =>
          HttpResponse.json({
            id: "rename-fixture",
            state: "completed",
            result: okUpdateResponse,
          }),
        ),
      );
      const user = userEvent.setup();
      renderConfig();
      await openSection("qBit");
      expect(screen.queryByText("(Default)")).not.toBeInTheDocument();

      const dialog = screen.getByRole("dialog", {
        name: /^Configure /,
      });
      for (const newName of names) {
        const name = within(dialog).getByPlaceholderText("seedbox");
        await user.clear(name);
        await user.type(name, `${newName}{Enter}`);
      }
      await user.click(
        within(
          screen.getByRole("dialog", {
            name: /^Configure /,
          }),
        ).getByRole("button", {
          name: /^save$/i,
        }),
      );
      if (outcome === "queued") {
        await screen.findByText(/Instance rename queued/);
        await waitFor(
          () =>
            expect(
              screen.queryByText(/Instance rename queued/),
            ).not.toBeInTheDocument(),
          { timeout: 2500 },
        );
      }
      if (outcome === "retry") {
        await screen.findByText(/configuration is busy/i);
        await user.click(
          within(
            screen.getByRole("dialog", {
              name: /^Configure /,
            }),
          ).getByRole("button", {
            name: /^save$/i,
          }),
        );
      }
      if (outcome === "back")
        await screen.findByText(/no changes detected|configuration saved/i);
      else await waitFor(() => expect(saves).toBeGreaterThan(0));
      if (outcome === "back") {
        expect(renames).toEqual({});
        expect(changes["TorrentClient.qBit.Host"]).not.toBeNull();
        return;
      }
      if (outcome === "warning") {
        expect(
          screen.getByText(
            "Configuration saved, but workers failed to restart",
          ),
        ).toBeInTheDocument();
        expect(
          screen.queryByText(/all instances reloaded/i),
        ).not.toBeInTheDocument();
      }
      if (outcome === "retry") expect(saves).toBe(2);
      expect(changes["TorrentClient.qBit"]).toBeNull();
      expect(changes["TorrentClient.seedbox-renamed.Host"]).toBe("localhost");
      expect(renames).toEqual({ qBit: "seedbox-renamed" });
    },
  );
});

// ── addQbitInstance logic ──────────────────────────────────────────────────────

describe("ConfigView – addQbitInstance behaviour", () => {
  it("clicking 'Add Instance' creates a client-1 card when qBit is the only instance", async () => {
    server.use(
      http.get("/web/config", () => HttpResponse.json(configQbitOnly)),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
    );

    const user = userEvent.setup();

    renderConfig();

    await openSection("qBit");
    expect(screen.queryByText("client-1")).not.toBeInTheDocument();
    expect(
      screen.getAllByRole("button", { name: "Add torrent client" }),
    ).toHaveLength(1);

    const addBtn = screen.getByRole("button", { name: "Add torrent client" });
    await user.click(addBtn);

    // findAllByText: the card header AND the modal title both contain "client-1"
    await screen.findAllByText("client-1");
  });

  it("reuses client-1 after canceling a new client", async () => {
    server.use(
      http.get("/web/config", () => HttpResponse.json(configQbitOnly)),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
    );

    const user = userEvent.setup();

    renderConfig();

    await openSection("qBit");

    // Click once → creates client-1 and opens its configure modal
    const getAddBtn = () =>
      screen.getByRole("button", { name: "Add torrent client" });

    await user.click(getAddBtn());
    // Card header + modal title both show "client-1"
    await screen.findAllByText("client-1");

    await user.keyboard("{Escape}");
    expect(
      screen.queryByRole("article", { name: "client-1" }),
    ).not.toBeInTheDocument();
    await user.click(getAddBtn());
    expect(
      screen.getByRole("dialog", { name: "Configure client-1" }),
    ).toBeVisible();
  });
});

// ── UrlBase field ─────────────────────────────────────────────────────────────

describe("ConfigView – UrlBase field", () => {
  it("renders API schema fields that are marked for UI exposure", async () => {
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          ...configQbitOnly,
          WebUI: {
            ...configQbitOnly.WebUI,
            AllowInsecureExposure: false,
            HiddenSchemaField: false,
          },
        }),
      ),
      http.get("/web/config/schema", () =>
        HttpResponse.json({
          version: 1,
          sections: {
            WebUI: [
              {
                section: "WebUI",
                path: ["AllowInsecureExposure"],
                key: "AllowInsecureExposure",
                label: "Allow Insecure Exposure",
                kind: "checkbox",
                default: false,
                comments: "Acknowledge an intentionally public bind.",
                required: false,
                secure: false,
                uiExpose: true,
                applyLive: false,
                requiresRestart: true,
              },
              {
                section: "WebUI",
                path: ["HiddenSchemaField"],
                key: "HiddenSchemaField",
                label: "Hidden Schema Field",
                kind: "checkbox",
                default: false,
                comments: "Not intended for the editor.",
                required: false,
                secure: false,
                uiExpose: false,
                applyLive: false,
                requiresRestart: true,
              },
            ],
          },
        }),
      ),
    );

    renderConfig();

    await openSection("Interface & Access");

    expect(
      await screen.findByLabelText("Allow Insecure Exposure"),
    ).toBeInTheDocument();
    expect(screen.queryByText("Hidden Schema Field")).not.toBeInTheDocument();
  });

  it("renders Url Base field in Interface & Access modal", async () => {
    server.use(
      http.get("/web/config", () => HttpResponse.json(configQbitOnly)),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
    );

    renderConfig();

    await openSection("Interface & Access");
    expect(await screen.findByText("Url Base")).toBeInTheDocument();
  });

  it("shows validation toast for invalid UrlBase on save", async () => {
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          ...configQbitOnly,
          WebUI: { ...configQbitOnly.WebUI, UrlBase: "no-leading-slash" },
        }),
      ),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
    );

    const user = userEvent.setup();
    renderConfig();

    await openSection("Interface & Access");
    await user.click(screen.getByRole("button", { name: "Save", exact: true }));

    expect(
      (await screen.findAllByText(/UrlBase must start with \//i)).length,
    ).toBeGreaterThan(0);
  });

  it("stores valid UrlBase in form state for save", async () => {
    server.use(
      http.get("/web/config", () => HttpResponse.json(configQbitOnly)),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
    );

    const user = userEvent.setup();
    renderConfig();

    await openSection("Interface & Access");
    await screen.findByText("Url Base");
    const urlBaseField = screen.getByText("Url Base").closest(".field")!;
    const urlBaseInput = within(urlBaseField).getByRole("textbox");
    await user.clear(urlBaseInput);
    await user.type(urlBaseInput, "/qbitrr");

    expect(urlBaseInput).toHaveValue("/qbitrr");
  });
});

describe("ConfigView – Arr Import Mode and Entry Search", () => {
  it("populates Import Mode and Entry Search from API JSON", async () => {
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          ...configWithInstances,
          "Radarr-1080": {
            ...configWithInstances["Radarr-1080"],
            ImportMode: "Copy",
            EntrySearch: {
              SearchMissing: true,
              DoUpgradeSearch: true,
            },
          },
        }),
      ),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
    );

    renderConfig();

    await openSection("Radarr-1080");

    expect(await screen.findByText("Import Mode")).toBeInTheDocument();
    const importModeField = screen.getByText("Import Mode").closest(".field")!;
    expect(within(importModeField).getByText("Copy")).toBeInTheDocument();

    const searchMissing = screen.getByLabelText(
      "Search Missing",
    ) as HTMLInputElement;
    expect(searchMissing.checked).toBe(true);
  });
});

describe("ConfigView – Arr Entry Search and Import Mode", () => {
  it("populates Import Mode and Entry Search from API JSON keys", async () => {
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          ...configWithInstances,
          "Radarr-1080": {
            ...configWithInstances["Radarr-1080"],
            ImportMode: "Copy",
            EntrySearch: {
              SearchMissing: false,
              DoUpgradeSearch: true,
            },
          },
        }),
      ),
      http.post("/web/config", () => HttpResponse.json(okUpdateResponse)),
      http.post("/web/arr/test-connection", () =>
        HttpResponse.json({ success: true, message: "ok" }),
      ),
    );

    renderConfig();

    await openSection("Radarr-1080");

    await screen.findByText("Import Mode");
    const importModeField = screen.getByText("Import Mode").closest(".field")!;
    expect(within(importModeField).getByText("Copy")).toBeInTheDocument();

    await screen.findByText("Search Missing");
    const searchMissing = screen.getByLabelText(/search missing/i);
    expect(searchMissing).not.toBeChecked();

    const upgradeSearch = screen.getByLabelText(/do upgrade search/i);
    expect(upgradeSearch).toBeChecked();
  });
});

describe("ConfigView – section persistence", () => {
  it("saves only the selected section and retains unrelated drafts", async () => {
    const seeding = {
      MaxUploadRatio: 0,
      DownloadRateLimitPerTorrent: -1,
      UploadRateLimitPerTorrent: -1,
      HitAndRunMode: "disabled",
    };
    let stored = {
      ...structuredClone(configWithInstances),
      TorrentClient: {
        ...configWithInstances.TorrentClient,
        qBit: {
          ...configWithInstances.TorrentClient.qBit,
          Password: "[redacted]",
          CategorySeeding: seeding,
        },
      },
    };
    let saved: { changes: Record<string, unknown> } | null = null;
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    server.use(
      http.get("/web/config", () => HttpResponse.json(stored)),
      http.post("/web/config", async ({ request }) => {
        saved = (await request.json()) as { changes: Record<string, unknown> };
        await gate;
        stored = {
          ...stored,
          TorrentClient: {
            ...stored.TorrentClient,
            qBit: {
              ...stored.TorrentClient.qBit,
              Host: String(saved.changes["TorrentClient.qBit.Host"]),
            },
          },
        };
        return HttpResponse.json(okUpdateResponse);
      }),
    );
    const user = userEvent.setup();
    renderConfig();
    await openSection("Interface & Access");
    await user.type(
      within(
        screen.getByRole("region", {
          name: "Interface & Access",
        }),
      ).getByRole("textbox", {
        name: "Url Base",
      }),
      "/draft",
    );

    await openSection("qBit");
    const host = within(
      screen.getByRole("dialog", {
        name: /^Configure /,
      }),
    ).getByRole("textbox", {
      name: "Host",
    });
    await user.clear(host);
    await user.type(host, "seedbox.local");
    try {
      await user.click(
        within(
          screen.getByRole("dialog", {
            name: /^Configure /,
          }),
        ).getByRole("button", {
          name: /^Save$/,
        }),
      );
      await waitFor(() => expect(saved).not.toBeNull());
      expect(host).toBeDisabled();
      expect(host.closest("fieldset")).toHaveAttribute("inert");
      expect(
        screen.getByRole("button", { name: "Open Shared Settings" }),
      ).toBeDisabled();
    } finally {
      release();
    }
    await screen.findByText("Configuration saved");
    await waitFor(() => {
      expect(
        screen.queryByRole("dialog", { name: "Configure qBit" }),
      ).not.toBeInTheDocument();
      expect(
        screen.getByRole("button", { name: "Edit qBit", exact: true }),
      ).toHaveFocus();
    });
    expect(saved!.changes).toEqual({
      "TorrentClient.qBit.Host": "seedbox.local",
    });
    await openSection("Interface & Access");
    expect(
      within(
        screen.getByRole("region", {
          name: "Interface & Access",
        }),
      ).getByRole("textbox", {
        name: "Url Base",
      }),
    ).toHaveValue("/draft");
  });

  it("retains edited values and the dialog when persistence fails", async () => {
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          ...configQbitOnly,
          TorrentClient: {
            qBit: {
              ...configQbitOnly.TorrentClient.qBit,
              CategorySeeding: {
                MaxUploadRatio: 0,
                DownloadRateLimitPerTorrent: -1,
                UploadRateLimitPerTorrent: -1,
                HitAndRunMode: "disabled",
              },
            },
          },
        }),
      ),
      http.post("/web/config", () =>
        HttpResponse.json({ error: "disk unavailable" }, { status: 500 }),
      ),
    );
    const user = userEvent.setup();
    renderConfig();
    await openSection("qBit");
    const host = within(
      screen.getByRole("dialog", {
        name: /^Configure /,
      }),
    ).getByRole("textbox", {
      name: "Host",
    });
    await user.clear(host);
    await user.type(host, "keep-this.local");
    await user.click(
      within(
        screen.getByRole("dialog", {
          name: /^Configure /,
        }),
      ).getByRole("button", {
        name: /^Save$/,
      }),
    );
    await screen.findByText("disk unavailable");
    expect(host).toHaveValue("keep-this.local");
    expect(
      screen.getByRole("dialog", {
        name: /^Configure /,
      }),
    ).toBeInTheDocument();
    expect(screen.queryByText(/Configuration saved/)).not.toBeInTheDocument();
  });
});

it("releases the integration popup and scroll lock while Config is inactive", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithInstances)),
  );
  const { rerender } = renderConfig();
  await openSection("Radarr-1080");
  const dialog = () =>
    screen.queryByRole("dialog", { name: "Configure Radarr-1080" });
  expect(dialog()).toBeInTheDocument();
  expect(document.body.style.overflow).toBe("hidden");
  rerender(<ConfigHarness active={false} />);
  expect(dialog()).not.toBeInTheDocument();
  expect(document.body.style.overflow).toBe("");
  rerender(<ConfigHarness active />);
  expect(dialog()).toBeInTheDocument();
  expect(document.body.style.overflow).toBe("hidden");
  await userEvent.keyboard("{Escape}");
  expect(dialog()).not.toBeInTheDocument();
  expect(document.body.style.overflow).toBe("");
});

it.each([false, true])(
  "saves only edited torrent-client fields (replace password=%s)",
  async (replacePassword) => {
    let changes: Record<string, unknown> = {};
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          ...configQbitOnly,
          TorrentClient: {
            seedbox: {
              Type: "transmission",
              Host: "old-host",
              Port: 9091,
              Password: "[redacted]",
              Maintenance: {
                PathMappings: [
                  {
                    ClientPath: "/old",
                    LocalPath: "/new",
                    FutureProperty: true,
                  },
                ],
              },
            },
          },
        }),
      ),
      http.post("/web/config", async ({ request }) => {
        changes = (
          (await request.json()) as { changes: Record<string, unknown> }
        ).changes;
        return HttpResponse.json(okUpdateResponse);
      }),
    );
    const user = userEvent.setup();
    renderConfig();
    await openSection("seedbox");
    expect(
      screen.getByRole("textbox", { name: "Client Type", exact: true }),
    ).toHaveValue("transmission");
    expect(
      screen.getByText("Path mappings", { selector: "h4" }),
    ).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Open Shared Settings" }),
    ).toBeEnabled();
    const password = screen.getByLabelText("Password", { exact: true });
    expect(password).toHaveValue("");
    if (replacePassword) await user.type(password, "replacement-password");
    const host = screen.getByRole("textbox", { name: "Host", exact: true });
    await user.clear(host);
    await user.type(host, "new-host");
    await user.click(screen.getByRole("button", { name: "Save", exact: true }));
    await waitFor(() =>
      expect(changes).toEqual({
        "TorrentClient.seedbox.Host": "new-host",
        ...(replacePassword
          ? { "TorrentClient.seedbox.Password": "replacement-password" }
          : {}),
      }),
    );
  },
);

it.each([false, true])(
  "saves mapping add/edit/remove/clear and retains a failed draft (alternate ID=%s)",
  async (canonical) => {
    const initial = [
      { ClientPath: "/downloads", LocalPath: "/data", FutureProperty: true },
    ];
    let mappings = initial;
    let fail = false;
    let lastChanges: Record<string, unknown> = {};
    const prefix = canonical ? "TorrentClient.seedbox" : "TorrentClient.qBit";
    const application = {
      acceptedRevision: 20,
      state: "pending",
      components: { processing: { appliedRevision: 19 } },
    };
    const fixture = () => ({
      ...configQbitOnly,
      TorrentClient: canonical
        ? {
            seedbox: {
              Type: "transmission",
              Host: "seedbox",
              Port: 9091,
              Disabled: true,
              Maintenance: { PathMappings: mappings },
            },
          }
        : {
            qBit: {
              ...configQbitOnly.TorrentClient.qBit,
              CategorySeeding: {
                MaxUploadRatio: 0,
                DownloadRateLimitPerTorrent: -1,
                UploadRateLimitPerTorrent: -1,
                HitAndRunMode: "disabled",
              },
              Maintenance: { PathMappings: mappings },
            },
          },
    });
    server.use(
      http.get("/web/config", () => HttpResponse.json(fixture())),
      http.post("/web/config", async ({ request }) => {
        lastChanges = (
          (await request.json()) as { changes: Record<string, unknown> }
        ).changes;
        if (fail)
          return HttpResponse.json(
            { error: "Configuration busy; retry" },
            { status: 409 },
          );
        mappings = lastChanges[
          `${prefix}.Maintenance.PathMappings`
        ] as typeof initial;
        return HttpResponse.json({
          ...okUpdateResponse,
          reloadType: "live",
          application,
        });
      }),
    );
    const user = userEvent.setup();
    render(
      <MaintenanceView
        requestedClient={{ id: canonical ? "seedbox" : "qBit" }}
      />,
      { wrapper: Wrapper },
    );
    const open = () => screen.findByRole("heading", { name: "Path mappings" });
    const save = async () => {
      await user.click(screen.getByRole("button", { name: "Save" }));
      await waitFor(() =>
        expect(screen.getByRole("button", { name: "Save" })).toBeDisabled(),
      );
    };
    await open();
    await user.click(screen.getByText("/downloads → /data", { exact: true }));
    fireEvent.change(
      screen.getByRole("textbox", { name: "Torrentarr path", exact: true }),
      { target: { value: "/edited" } },
    );
    fail = true;
    await user.click(screen.getByRole("button", { name: "Save", exact: true }));
    await screen.findByText("Configuration busy; retry");
    expect(
      screen.getByRole("textbox", { name: "Torrentarr path", exact: true }),
    ).toHaveValue("/edited");
    expect(mappings).toEqual(initial);
    fail = false;
    await user.click(screen.getByRole("button", { name: "Done" }));
    await user.click(screen.getByRole("button", { name: "Add path mapping" }));
    const second = screen.getByRole("group", { name: "Path mapping 2" });
    fireEvent.change(
      within(second).getByRole("textbox", {
        name: "Torrent client path",
        exact: true,
      }),
      { target: { value: "D:\\Downloads\\TV" } },
    );
    fireEvent.change(
      within(second).getByRole("textbox", {
        name: "Torrentarr path",
        exact: true,
      }),
      { target: { value: "/tv files" } },
    );
    await save();
    expect(lastChanges).toEqual({
      [`${prefix}.Maintenance.PathMappings`]: [
        {
          ClientPath: "/downloads",
          LocalPath: "/edited",
          FutureProperty: true,
        },
        { ClientPath: "D:\\Downloads\\TV", LocalPath: "/tv files" },
      ],
    });
    expect(
      screen.getByText(
        "Configuration saved; synchronising configuration with workers",
      ),
    ).toBeInTheDocument();
    await open();
    expect(
      screen.getByText("/downloads → /edited", { exact: true }),
    ).toBeVisible();
    const savedSecond = screen.getByRole("group", { name: "Path mapping 2" });
    if (!savedSecond.hasAttribute("open")) {
      await user.click(savedSecond.querySelector("summary")!);
    }
    await user.click(
      within(savedSecond).getByRole("button", { name: "Remove path mapping" }),
    );
    await save();
    expect(mappings).toHaveLength(1);
    await open();
    await user.click(screen.getByText("/downloads → /edited", { exact: true }));
    await user.click(
      screen.getByRole("button", { name: "Remove path mapping" }),
    );
    await save();
    expect(mappings).toEqual([]);
    await open();
    expect(
      screen.queryByRole("textbox", {
        name: "Torrent client path",
        exact: true,
      }),
    ).not.toBeInTheDocument();
    window.dispatchEvent(
      new CustomEvent("torrentarr:configuration", {
        detail: { ...application, state: "applied" },
      }),
    );
    await waitFor(() =>
      expect(
        screen.queryByText(
          "Configuration saved; synchronising configuration with workers",
        ),
      ).not.toBeInTheDocument(),
    );
    expect(
      screen.queryByText(/Configuration applied live/i),
    ).not.toBeInTheDocument();
    window.dispatchEvent(
      new CustomEvent("torrentarr:configuration", {
        detail: { ...application, acceptedRevision: 19 },
      }),
    );
    expect(
      screen.queryByText(
        "Configuration saved; synchronising configuration with workers",
      ),
    ).not.toBeInTheDocument();
  },
);

it.each([false, true])(
  "round-trips storage settings without editing credentials (alternate ID=%s)",
  async (canonical) => {
    const prefix = canonical ? "TorrentClient.seedbox" : "TorrentClient.qBit";
    let saved: Record<string, unknown> = {};
    const storage = {
      Enabled: false,
      FutureSetting: 42,
      Orphans: { Enabled: false, MinimumAgeMinutes: 60 },
    };
    const client = {
      Type: "qbittorrent",
      Disabled: true,
      Host: "localhost",
      Port: 8080,
      Password: "[redacted]",
      Maintenance: storage,
    };
    const fixture = {
      ...configQbitOnly,
      TorrentClient: canonical ? { seedbox: client } : { qBit: client },
    };
    server.use(
      http.get("/web/config", () => HttpResponse.json(fixture)),
      http.post("/web/config", async ({ request }) => {
        saved = ((await request.json()) as { changes: Record<string, unknown> })
          .changes;
        return HttpResponse.json(okUpdateResponse);
      }),
    );
    const user = userEvent.setup();
    render(
      <MaintenanceView
        section="Storage"
        requestedClient={{ id: canonical ? "seedbox" : "qBit" }}
      />,
      { wrapper: Wrapper },
    );
    await screen.findByRole("heading", { name: "Orphan-file cleanup" });
    fireEvent.change(
      screen.getByLabelText("Minimum orphan file age (minutes)"),
      { target: { value: "120" } },
    );
    await user.click(screen.getByRole("button", { name: "Save", exact: true }));
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Save" })).toBeDisabled(),
    );
    expect(saved).toMatchObject({
      [`${prefix}.Maintenance.Orphans.MinimumAgeMinutes`]: 120,
    });
    expect(Object.keys(saved)).not.toContain(`${prefix}.Password`);
    expect(storage.FutureSetting).toBe(42);
  },
);

it("opens Manage for the saved client without losing its pending connection edits", async () => {
  server.use(http.get("/web/config", () => HttpResponse.json(configQbitOnly)));
  const navigate = vi.fn();
  window.addEventListener(NAVIGATE_TAB_EVENT, navigate);
  try {
    const user = userEvent.setup();
    renderConfig();
    await openSection("qBit");
    fireEvent.change(
      screen.getByRole("textbox", { name: "Host", exact: true }),
      { target: { value: "pending.local" } },
    );
    await user.click(
      screen.getByRole("button", { name: "Open Shared Settings" }),
    );
    expect(navigate.mock.calls[0][0].detail).toEqual({
      tab: "maintenance",
      manageClientId: "qBit",
      preserveConfigDraft: true,
    });
    expect(
      screen.queryByRole("dialog", { name: "Configure qBit" }),
    ).not.toBeInTheDocument();
    await openSection("qBit");
    expect(
      screen.getByRole("textbox", { name: "Host", exact: true }),
    ).toHaveValue("pending.local");
  } finally {
    window.removeEventListener(NAVIGATE_TAB_EVENT, navigate);
  }
});

it("filters inline setting fields without locking page scrolling or losing drafts", async () => {
  server.use(http.get("/web/config", () => HttpResponse.json(configQbitOnly)));
  const user = userEvent.setup();
  renderConfig();
  await user.click(
    await screen.findByRole("button", { name: "Interface & Access" }),
  );
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  expect(document.body.style.overflow).toBe("");
  const search = screen.getByRole("searchbox", {
    name: "Find a setting",
  });
  await user.type(search, "Url Base");
  const url = screen.getByRole("textbox", { name: "Url Base" });
  await user.type(url, "/draft");
  await openSection("qBit");
  await user.click(screen.getByRole("button", { name: /Interface & Access/ }));
  expect(screen.getByRole("textbox", { name: "Url Base" })).toHaveValue(
    "/draft",
  );
});

it.each([false, undefined])(
  "tests the draft from the integration footer and shows mappings only when temporary profiles are enabled (%s)",
  async (enabled) => {
    const profiles = [
      { id: 1, name: "HD" },
      { id: 2, name: "SD" },
    ];
    const requests: unknown[] = [];
    let saves = 0;
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          ...configWithInstances,
          "Radarr-1080": {
            ...configWithInstances["Radarr-1080"],
            APIKey: "[redacted]",
            EntrySearch: {
              UseTempForMissing: enabled,
              QualityProfileMappings: { HD: "SD" },
            },
          },
        }),
      ),
      http.post("/web/arr/test-connection", async ({ request }) => {
        const body = (await request.json()) as { skipTlsVerify?: boolean };
        requests.push(body);
        return HttpResponse.json(
          body.skipTlsVerify
            ? {
                success: true,
                message: "Connected to Radarr",
                qualityProfiles: profiles,
              }
            : { success: false, message: "Cannot reach Radarr" },
        );
      }),
      http.post("/web/config", () => {
        saves++;
        return HttpResponse.json(okUpdateResponse);
      }),
    );
    const user = userEvent.setup();
    renderConfig();
    await openSection("Radarr-1080");
    const dialog = within(
      screen.getByRole("dialog", { name: "Configure Radarr-1080" }),
    );
    const mappings = () =>
      dialog.queryByRole("heading", { name: "Quality Profile Mappings" });
    expect(mappings()).not.toBeInTheDocument();
    await dialog.findByText("Cannot reach Radarr");
    const toggle = dialog.getByRole("checkbox", {
      name: "Use Temp For Missing",
    });
    await user.click(toggle);
    expect(mappings()).toBeVisible();

    fireEvent.change(
      dialog.getByRole("textbox", { name: "URI", exact: true }),
      {
        target: { value: "https://edited.local" },
      },
    );
    const connectionFields = within(
      dialog
        .getByRole("heading", { name: "Connection", exact: true })
        .closest("section")!,
    );
    await user.click(
      connectionFields.getByRole("checkbox", { name: /skip tls verify/i }),
    );
    expect(dialog.queryByText("Cannot reach Radarr")).not.toBeInTheDocument();
    const test = dialog.getByRole("button", { name: "Test Connection" });
    const footer = test.closest(".modal-footer");
    expect(footer).toContainElement(
      dialog.getByRole("button", { name: "Cancel" }),
    );
    expect(footer).toContainElement(
      dialog.getByRole("button", { name: "Save" }),
    );
    await user.click(test);
    await dialog.findByText("Connected to Radarr");
    expect(requests.at(-1)).toEqual({
      arrType: "radarr",
      uri: "https://edited.local",
      instanceKey: "Radarr-1080",
      skipTlsVerify: true,
    });
    const mapping = () => within(mappings()!.closest("section")!);
    expect(mapping().getByText("HD")).toBeVisible();
    expect(mapping().getByText("SD")).toBeVisible();
    await user.click(toggle);
    expect(mappings()).not.toBeInTheDocument();
    await user.click(toggle);
    expect(mapping().getByText("HD")).toBeVisible();
    expect(mapping().getByText("SD")).toBeVisible();
    expect(saves).toBe(0);
  },
);

it("ignores an outdated integration test result after the URI changes", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithInstances)),
  );
  let finish!: (result: api.TestConnectionResponse) => void;
  const connect = vi
    .spyOn(api, "testArrConnection")
    .mockResolvedValueOnce({ success: true, message: "Initial connection" })
    .mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          finish = resolve;
        }),
    );
  renderConfig();
  await openSection("Radarr-1080");
  const dialog = within(
    screen.getByRole("dialog", { name: "Configure Radarr-1080" }),
  );
  await dialog.findByText("Initial connection");
  await userEvent.click(
    dialog.getByRole("button", { name: "Test Connection" }),
  );
  expect(dialog.getByRole("button", { name: "Testing…" })).toBeDisabled();
  fireEvent.change(dialog.getByRole("textbox", { name: "URI", exact: true }), {
    target: { value: "https://edited.local" },
  });
  await act(() => finish({ success: true, message: "Outdated connection" }));
  expect(connect).toHaveBeenCalledTimes(2);
  expect(dialog.queryByText("Outdated connection")).not.toBeInTheDocument();
  expect(dialog.getByRole("button", { name: "Test Connection" })).toBeEnabled();
});

it("shows Arr application cards and opens the selected popup", async () => {
  server.use(
    http.get("/web/config", () =>
      HttpResponse.json({
        ...configWithInstances,
        "Radarr-1080": {
          ...configWithInstances["Radarr-1080"],
          URI: "http://user:secret@radarr:7878/base?apikey=hidden",
        },
        "Sonarr-TV": {
          Managed: false,
          URI: "http://sonarr:8989",
          Category: "tv",
          SearchOnly: true,
        },
      }),
    ),
  );
  renderConfig();
  await screen.findByRole("region", { name: "General" });
  await userEvent.click(
    screen.getByRole("button", { name: "Integrations", exact: true }),
  );
  expect(screen.queryByLabelText("Library instance")).not.toBeInTheDocument();
  const radarr = screen.getByRole("button", {
    name: "Edit Radarr-1080",
    exact: true,
  });
  const radarrCard = screen.getByRole("article", { name: "Radarr-1080" });
  expect(radarrCard).toHaveTextContent("radarr:7878");
  expect(radarrCard).toHaveTextContent("Search + torrents");
  expect(radarrCard).not.toHaveTextContent("secret");
  expect(radarrCard).not.toHaveTextContent("hidden");
  expect(radarr).toHaveAttribute("aria-pressed", "false");
  expect(
    screen.queryByRole("dialog", { name: /^Configure / }),
  ).not.toBeInTheDocument();
  const sonarr = screen.getByRole("button", {
    name: "Edit Sonarr-TV",
    exact: true,
  });
  const sonarrCard = screen.getByRole("article", { name: "Sonarr-TV" });
  expect(sonarrCard).toHaveTextContent("tv");
  expect(sonarrCard).toHaveTextContent("Search only");
  expect(sonarrCard).toHaveTextContent("Disabled");
  await userEvent.click(sonarr);
  expect(sonarr).toHaveAttribute("aria-pressed", "true");
  expect(
    screen.getByRole("heading", { name: "Configure Sonarr-TV" }),
  ).toBeInTheDocument();
});

it.each([
  {
    name: "qBit",
    fields: [
      ["Host", "CHANGE_ME"],
      ["Port", ""],
    ],
  },
  {
    name: "seedbox",
    fields: [
      ["Client Type", " "],
      ["Host", ""],
      ["Port", ""],
    ],
  },
  {
    name: "Radarr-1080",
    fields: [
      ["URI", " "],
      ["API Key", "CHANGE_ME"],
      ["Category", ""],
    ],
  },
])(
  "blocks saving $name when any required field is missing",
  async ({ name, fields }) => {
    let saves = 0;
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          ...configWithInstances,
          TorrentClient: {
            ...configWithInstances.TorrentClient,
            qBit: { ...configWithInstances.TorrentClient.qBit, Disabled: true },
            seedbox: { Type: "qbittorrent", Host: "seedbox", Port: 8080 },
          },
          "Radarr-1080": {
            ...configWithInstances["Radarr-1080"],
            Managed: false,
          },
        }),
      ),
      http.post("/web/config", () => {
        saves++;
        return HttpResponse.json(okUpdateResponse);
      }),
    );
    renderConfig();
    await openSection(name);
    const editor = within(
      screen.getByRole("dialog", { name: `Configure ${name}` }),
    );
    for (const [label, missing] of fields) {
      const input = editor.getByLabelText(label, {
        exact: true,
      }) as HTMLInputElement;
      const configured = input.value;
      fireEvent.change(input, { target: { value: missing } });
      expect(input).toHaveAttribute("aria-invalid", "true");
      await userEvent.click(
        editor.getByRole("button", { name: "Save", exact: true }),
      );
      expect(saves).toBe(0);
      const corrected =
        label === "Host"
          ? "updated.local"
          : label === "Category"
            ? "updated"
            : configured;
      fireEvent.change(input, { target: { value: corrected } });
      expect(input).not.toHaveAttribute("aria-invalid", "true");
    }
    await userEvent.click(
      editor.getByRole("button", { name: "Save", exact: true }),
    );
    await waitFor(() => expect(saves).toBe(1));
  },
);

it("shows one empty state and creates integrations from the top-level picker and discards canceled drafts", async () => {
  server.use(
    http.get("/web/config", () =>
      HttpResponse.json({ Settings: {}, WebUI: {} }),
    ),
  );
  renderConfig();
  await openSection("Integrations");
  expect(screen.queryByLabelText("Integration type")).not.toBeInTheDocument();
  const overview = screen.getByRole("region", {
    name: "Configured integrations",
  });
  expect(
    within(overview).getByText("No integrations configured."),
  ).toBeVisible();
  expect(within(overview).queryByRole("article")).not.toBeInTheDocument();
  for (const type of ["Radarr", "Sonarr", "Lidarr", "Readarr"]) {
    await userEvent.click(
      screen.getByRole("button", { name: "Add integration" }),
    );
    const picker = screen.getByRole("dialog", { name: "Add integration" });
    await userEvent.click(
      within(picker).getByRole("button", { name: type, exact: true }),
    );
    expect(
      screen.getByRole("dialog", { name: `Configure ${type}-1` }),
    ).toBeInTheDocument();
    await userEvent.keyboard("{Escape}");
    expect(
      screen.getByRole("button", { name: "Add integration" }),
    ).toHaveFocus();
  }
  await userEvent.click(
    screen.getByRole("button", { name: "Add integration" }),
  );
  await userEvent.click(
    within(screen.getByRole("dialog", { name: "Add integration" })).getByRole(
      "button",
      { name: "Radarr", exact: true },
    ),
  );
  expect(
    screen.getByRole("dialog", { name: "Configure Radarr-1" }),
  ).toBeVisible();
  await userEvent.keyboard("{Escape}");
  expect(
    screen.queryByRole("article", { name: "Radarr-1" }),
  ).not.toBeInTheDocument();
  await userEvent.click(
    screen.getByRole("button", { name: "Torrent Clients", exact: true }),
  );
  const group = screen.getByRole("region", {
    name: "Configured torrent clients",
  });
  expect(
    within(group).getByText("No torrent clients configured."),
  ).toBeVisible();
  expect(screen.queryByLabelText("Torrent client")).not.toBeInTheDocument();
});

it("groups client types and shows live status only for the effective saved client", async () => {
  server.use(
    http.get("/web/config", () =>
      HttpResponse.json({
        ...configQbitOnly,
        qBit: { Host: "must-not-be-edited", Port: 8081 }, // an obsolete response shape cannot create an editor
        TorrentClient: {
          qBit: {
            Type: "QBITTORRENT",
            Host: "canonical",
            Port: 8080,
            ManagedCategories: ["movies"],
            TorrentScanIntervalSeconds: 60,
            MatchSubcategories: true,
            FreeSpace: [{ Path: "/media", Limit: "10G", Enabled: true }],
          },
          custom: { Type: "Custom", Host: "custom", Port: 1234 },
          transmission: { Type: "transmission", Host: "other", Port: 9091 },
        },
      }),
    ),
  );
  renderConfig({
    clientStatuses: {
      qBit: { alive: true, host: "canonical", port: 8080, version: null },
      transmission: { alive: false, host: "other", port: 9091, version: null },
    },
  });
  await userEvent.click(
    await screen.findByRole("button", { name: "Torrent Clients", exact: true }),
  );
  const group = screen.getByRole("region", {
    name: "Configured torrent clients",
  });
  expect(within(group).getAllByRole("article")).toHaveLength(3);
  expect(within(group).getByText("1 enabled")).toBeVisible();
  expect(within(group).getByText("Yes", { exact: true })).toBeVisible();
  expect(within(group).getByText("movies")).toBeInTheDocument();
  expect(within(group).getByText("60 s")).toBeInTheDocument();
  const canonical = within(group).getByRole("article", {
    name: "qBit",
    exact: true,
  });
  expect(canonical).toHaveTextContent("Connected");
  expect(
    within(group).getByRole("article", { name: "transmission" }),
  ).toHaveTextContent("Disconnected");
  expect(
    within(group).getByRole("article", { name: "custom" }),
  ).toHaveTextContent("Status unavailable");
  await userEvent.click(
    within(group).getByRole("button", { name: "Edit qBit" }),
  );
  expect(
    screen.getByRole("textbox", { name: "Host", exact: true }),
  ).toHaveValue("canonical");
  await userEvent.keyboard("{Escape}");
  const add = screen.getByRole("button", { name: "Add torrent client" });
  await userEvent.click(add);
  const picker = screen.getByRole("dialog", { name: "Add torrent client" });
  await userEvent.click(
    within(picker).getByRole("button", { name: "Close Add torrent client" }),
  );
  expect(picker).not.toBeInTheDocument();
  expect(add).toHaveFocus();
  await userEvent.click(add);
  await userEvent.click(
    within(
      screen.getByRole("dialog", { name: "Add torrent client" }),
    ).getByRole("button", { name: "custom" }),
  );
  expect(
    within(
      screen.getByRole("dialog", { name: "Configure client-1" }),
    ).getByRole("button", { name: "Close" }),
  ).toHaveFocus();
  expect(screen.getByRole("textbox", { name: "Client Type" })).toHaveValue(
    "custom",
  );
  fireEvent.change(screen.getByRole("textbox", { name: "Client Type" }), {
    target: { value: "transmission" },
  });
  expect(
    within(
      within(group).getByRole("region", { name: "transmission" }),
    ).getAllByRole("article"),
  ).toHaveLength(2);
});

it("refreshes integration worker status only while the overview is open", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithInstances)),
  );
  const worker = {
    category: "radarr",
    name: "Radarr-1080",
    kind: "worker",
    pid: 123,
    alive: true,
  };
  let resolvePoll!: (
    value: Awaited<ReturnType<typeof api.getProcesses>>,
  ) => void;
  const load = vi
    .spyOn(api, "getProcesses")
    .mockResolvedValueOnce({ processes: [worker] })
    .mockRejectedValueOnce(new Error("Service unavailable"))
    .mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolvePoll = resolve;
        }),
    )
    .mockResolvedValue({ processes: [{ ...worker, kind: "category" }] });

  renderConfig();
  await screen.findByRole("heading", { name: "Logging", exact: true });
  vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
  try {
    const open = () =>
      fireEvent.click(
        screen.getByRole("button", { name: "Integrations", exact: true }),
      );
    const card = () => screen.getByRole("article", { name: "Radarr-1080" });
    await act(async () => {
      open();
    });
    expect(card()).toHaveTextContent("Running");
    await act(() => vi.advanceTimersByTimeAsync(15_000));
    expect(card()).toHaveTextContent("Status unavailable");
    await act(() => vi.advanceTimersByTimeAsync(30_000));
    expect(load).toHaveBeenCalledTimes(3);

    fireEvent.click(
      screen.getByRole("button", { name: "General", exact: true }),
    );
    await act(async () => resolvePoll({ processes: [worker] }));
    await act(() => vi.advanceTimersByTimeAsync(15_000));
    expect(load).toHaveBeenCalledTimes(3);

    await act(async () => {
      open();
    });
    expect(card()).toHaveTextContent("Status unavailable");
    expect(load).toHaveBeenCalledTimes(4);
  } finally {
    vi.useRealTimers();
  }
});

it.each([
  "ordinary",
  "accept",
  "defer",
  "retry",
  "empty target",
  "failed save",
])(
  "handles %s save requirements independently of legacy reload labels",
  async (scenario) => {
    const requirements = [
      { component: "Radarr search", category: "radarr", kind: "search" },
      { component: "Sonarr torrents", category: "sonarr", kind: "torrent" },
    ];
    const current = {
      ...structuredClone(configQbitOnly),
      WebUI: { ...configQbitOnly.WebUI, Host: "127.0.0.1", UrlBase: "" },
    };
    const restarts: string[] = [];
    let retry = scenario === "retry" || scenario === "empty target";
    let saves = 0;
    server.use(
      http.get("/web/config", () => HttpResponse.json(current)),
      http.post("/web/config", async ({ request }) => {
        saves++;
        const { changes } = (await request.json()) as {
          changes: Record<string, unknown>;
        };
        if (scenario === "failed save")
          return HttpResponse.json({ error: "save failed" }, { status: 500 });
        current.WebUI.UrlBase = String(changes["WebUI.UrlBase"]);
        return HttpResponse.json({
          ...okUpdateResponse,
          reloadType: "full",
          configReloaded: true,
          restartRequirements: scenario === "ordinary" ? [] : requirements,
        });
      }),
      http.post("/web/processes/:category/:kind/restart", ({ params }) => {
        expect(saves).toBe(1);
        restarts.push(`${params.category}/${params.kind}`);
        if (
          retry &&
          params.category === "radarr" &&
          scenario === "empty target"
        )
          return HttpResponse.json({ status: "restarted", restarted: [] });
        if (retry && params.category === "radarr")
          return HttpResponse.json(
            { error: "restart failed" },
            { status: 500 },
          );
        return HttpResponse.json({ status: "restarted" });
      }),
    );
    renderConfig();
    await openSection("Interface & Access");
    expect(
      screen.queryByText(/Applies live|No restart required/),
    ).not.toBeInTheDocument();
    const save = screen.getByRole("button", { name: "Save", exact: true });
    expect(
      screen.queryByRole("dialog", { name: "Restart required" }),
    ).not.toBeInTheDocument();
    if (scenario === "ordinary") {
      await userEvent.click(save);
      await screen.findByText("No changes detected for WebUI");
      expect(saves).toBe(0);
    }
    fireEvent.change(screen.getByRole("textbox", { name: "Url Base" }), {
      target: { value: "/new" },
    });
    await userEvent.click(save);
    if (scenario === "failed save") {
      await screen.findByText("save failed");
      expect(
        screen.queryByRole("dialog", { name: "Restart required" }),
      ).not.toBeInTheDocument();
    } else if (scenario === "ordinary") {
      await screen.findByText("Configuration saved");
      expect(
        screen.queryByRole("dialog", { name: "Restart required" }),
      ).not.toBeInTheDocument();
      expect(
        screen.queryByText(/reloaded|Applied live|without restart/i),
      ).not.toBeInTheDocument();
    } else {
      const dialog = await screen.findByRole("dialog", {
        name: "Restart required",
      });
      expect(dialog).toHaveTextContent("Radarr search, Sonarr torrents");
      expect(
        within(dialog).getByRole("button", { name: "Close" }),
      ).toHaveFocus();
      await userEvent.tab({ shift: true });
      expect(
        within(dialog).getByRole("button", { name: "Restart now" }),
      ).toHaveFocus();
      if (scenario === "defer") {
        await userEvent.click(
          within(dialog).getByRole("button", { name: "Later" }),
        );
        expect(screen.getByText(/Pending restart:/)).toHaveTextContent(
          "Radarr search, Sonarr torrents",
        );
        expect(current.WebUI.UrlBase).toBe("/new");
      } else {
        await userEvent.click(
          within(dialog).getByRole("button", { name: "Restart now" }),
        );
        await waitFor(() => expect(restarts).toHaveLength(2));
        if (scenario === "retry" || scenario === "empty target") {
          await screen.findByText(
            scenario === "retry"
              ? "restart failed"
              : "Radarr search did not restart",
          );
          expect(screen.getByText(/Pending restart:/)).toHaveTextContent(
            "Radarr search",
          );
          expect(screen.getByText(/Pending restart:/)).not.toHaveTextContent(
            "Sonarr torrents",
          );
          retry = false;
          await userEvent.click(
            await screen.findByRole("button", { name: "Retry restart" }),
          );
          await userEvent.click(
            screen.getByRole("button", { name: "Restart now" }),
          );
          await waitFor(() => expect(restarts).toHaveLength(3));
        }
        await waitFor(() =>
          expect(
            screen.queryByText(/Pending restart:/),
          ).not.toBeInTheDocument(),
        );
      }
    }
    if (["ordinary", "defer", "failed save"].includes(scenario))
      expect(restarts).toEqual([]);
  },
);

it.each([
  {
    tab: "Integrations",
    name: "Radarr-1080",
    field: "URI",
    draft: "http://draft:7878",
  },
  { tab: "Torrent Clients", name: "qBit", field: "Host", draft: "draft.local" },
  {
    tab: "Torrent Clients",
    name: "seedbox",
    field: "Host",
    draft: "draft.local",
  },
])(
  "opens $name only on selection and discards its draft on cancel",
  async ({ tab, name, field, draft }) => {
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          ...configWithInstances,
          TorrentClient: {
            ...configWithInstances.TorrentClient,
            seedbox: {
              Type: "qbittorrent",
              Host: "canonical.local",
              Port: 8080,
            },
          },
        }),
      ),
    );
    renderConfig();
    const tabs = await screen.findByRole("navigation", {
      name: "Configuration sections",
    });
    const openTab = () =>
      userEvent.click(
        within(tabs).getByRole("button", { name: tab, exact: true }),
      );
    await openTab();
    expect(
      screen.queryByRole("dialog", { name: /^Configure / }),
    ).not.toBeInTheDocument();
    expect(screen.queryByRole("searchbox")).not.toBeInTheDocument();
    const row = () =>
      screen.getByRole("button", { name: `Edit ${name}`, exact: true });
    await userEvent.click(row());
    expect(
      screen.getByRole("dialog", { name: `Configure ${name}`, exact: true }),
    ).toBeInTheDocument();
    const dialog = screen.getByRole("dialog", {
      name: `Configure ${name}`,
      exact: true,
    });
    expect(dialog).toHaveAttribute("aria-modal", "true");
    expect(dialog.closest(".config-workspace")).toBeNull();
    expect(within(dialog).getByRole("button", { name: "Close" })).toHaveFocus();
    expect(
      within(dialog).getByRole("button", { name: "Save", exact: true }),
    ).toBeVisible();
    const input = screen.getByRole("textbox", { name: field, exact: true });
    const original = (input as HTMLInputElement).value;
    fireEvent.change(input, { target: { value: draft } });
    expect(within(dialog).getByRole("searchbox")).toBeInTheDocument();
    await userEvent.click(
      within(dialog).getByRole("button", { name: "Cancel" }),
    );
    expect(row()).toHaveFocus();
    await userEvent.click(
      within(tabs).getByRole("button", { name: "General", exact: true }),
    );
    await openTab();
    expect(
      screen.queryByRole("dialog", { name: /^Configure / }),
    ).not.toBeInTheDocument();
    expect(screen.queryByRole("searchbox")).not.toBeInTheDocument();
    const card = screen.getByRole("article", { name });
    expect(card).not.toHaveTextContent("Unsaved");
    expect(card).not.toHaveTextContent(draft.replace("http://", ""));
    await userEvent.click(row());
    expect(
      screen.getByRole("textbox", { name: field, exact: true }),
    ).toHaveValue(original);
  },
);

it("keeps the overview scroll position while editing and searching an instance", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithInstances)),
  );
  const previous = HTMLElement.prototype.scrollIntoView;
  const scroll = vi.fn();
  HTMLElement.prototype.scrollIntoView = scroll;
  try {
    renderConfig();
    await screen.findByRole("region", { name: "General" });
    await userEvent.click(
      screen.getByRole("button", { name: "Torrent Clients" }),
    );
    const workspace = screen.getByRole("region", { name: "Settings editor" });
    workspace.scrollTop = 100;
    const trigger = screen.getByRole("button", {
      name: "Edit qBit",
      exact: true,
    });
    await userEvent.click(trigger);
    const dialog = screen.getByRole("dialog", { name: "Configure qBit" });
    await userEvent.type(within(dialog).getByRole("searchbox"), "Connection");
    expect(scroll).not.toHaveBeenCalled();
    await userEvent.keyboard("{Escape}");
    expect(dialog).not.toBeInTheDocument();
    expect(workspace.scrollTop).toBe(100);
    expect(trigger).toHaveFocus();
  } finally {
    HTMLElement.prototype.scrollIntoView = previous;
  }
});

it("opens the integration popup from an issue and focuses the disabled-mappings toggle", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithInstances)),
  );
  renderConfig({
    destination: {
      arr: "Radarr-1080",
      field: "EntrySearch.QualityProfileMappings",
    },
  });
  const popup = await screen.findByRole("dialog", {
    name: "Configure Radarr-1080",
  });
  expect(
    within(popup).getByRole("checkbox", { name: "Use Temp For Missing" }),
  ).toHaveFocus();
  expect(
    within(popup).queryByRole("heading", { name: "Quality Profile Mappings" }),
  ).not.toBeInTheDocument();
});

it("focuses the affected free-space monitor and preserves edits on fallback", async () => {
  server.use(
    http.get("/web/config", () =>
      HttpResponse.json({
        ...configQbitOnly,
        TorrentClient: {
          qBit: {
            ...configQbitOnly.TorrentClient.qBit,
            FreeSpace: [
              { Path: "/first", Limit: "10G", Enabled: true },
              { Path: "/second", Limit: "20G", Enabled: true },
            ],
          },
        },
      }),
    ),
  );
  const { rerender } = renderConfig();
  await openSection("qBit");
  fireEvent.change(screen.getByRole("textbox", { name: "Host", exact: true }), {
    target: { value: "draft-host" },
  });

  rerender(
    <ConfigHarness
      destination={{
        client: "qBit",
        field: "FreeSpace",
        monitorPath: "/second",
      }}
    />,
  );
  const second = await screen.findByRole("group", {
    name: "Free-space monitor 2",
  });
  await waitFor(() =>
    expect(second.contains(document.activeElement)).toBe(true),
  );

  rerender(
    <ConfigHarness
      destination={{
        client: "qBit",
        field: "FreeSpace",
        monitorPath: "/removed",
      }}
    />,
  );
  await waitFor(() =>
    expect(
      screen.getByText("Free-space monitors", { selector: "h4" }),
    ).toHaveFocus(),
  );
  expect(
    screen.getByRole("textbox", { name: "Host", exact: true }),
  ).toHaveValue("draft-host");
});

it("edits General using the existing Settings keys", async () => {
  const originalWebhook = "[redacted]";
  const newWebhook = "https://alerts.example/replacement";
  let changes: Record<string, unknown> = {};
  server.use(
    http.get("/web/config", () =>
      HttpResponse.json({
        ...configWithInstances,
        Settings: {
          ...configWithInstances.Settings,
          ConsoleLevel: "INFO",
          AutoUpdateCron: "0 3 * * 0",
          AutoUpdateChannel: "latest",
          IssueAlertsSecretUrl: originalWebhook,
        },
      }),
    ),
    http.post("/web/config", async ({ request }) => {
      changes = ((await request.json()) as { changes: Record<string, unknown> })
        .changes;
      return HttpResponse.json(okUpdateResponse);
    }),
  );
  renderConfig();
  const general = await screen.findByRole("region", { name: "General" });
  const category = within(general).getByRole("textbox", {
    name: "Failed Category",
  });
  expect(category).toHaveValue("failed");
  fireEvent.change(category, { target: { value: "failed-updated" } });
  const webhook = within(general).getByLabelText("Webhook destination");
  expect(webhook).toHaveValue("");
  fireEvent.change(webhook, { target: { value: newWebhook } });
  await userEvent.click(
    within(general).getByRole("button", { name: "Save", exact: true }),
  );
  await waitFor(() =>
    expect(changes).toEqual({
      "Settings.FailedCategory": "failed-updated",
      "Settings.IssueAlertsSecretUrl": newWebhook,
    }),
  );
});

it("shows a loading error in the Settings workspace and retries", async () => {
  let fail = true;
  server.use(
    http.get("/web/config", () =>
      fail
        ? HttpResponse.json(
            { error: "Configuration unavailable" },
            { status: 500 },
          )
        : HttpResponse.json(configWithInstances),
    ),
  );
  renderConfig();
  const workspace = screen.getByRole("region", { name: "Settings editor" });
  expect(within(workspace).getByText("Loading configuration…")).toBeVisible();
  expect(await within(workspace).findByRole("alert")).toBeVisible();
  fail = false;
  await userEvent.click(
    within(workspace).getByRole("button", { name: "Retry" }),
  );
  expect(await screen.findByRole("region", { name: "General" })).toBeVisible();
});

it("edits tracker scopes with the keyboard and saves only the chosen scope", async () => {
  let savedRules: unknown = [];
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  let posted = false;
  const user = userEvent.setup();
  server.use(
    http.get("/web/config", () =>
      HttpResponse.json({
        ...configWithInstances,
        TorrentClient: {
          ...configWithInstances.TorrentClient,
          "qBit-1": {
            ...configWithInstances.TorrentClient["qBit-1"],
            Disabled: true,
          },
        },
        "Sonarr-TV": { URI: "http://sonarr:8989", Category: "tv" },
        Trackers: savedRules,
      }),
    ),
    http.post("/web/config", async ({ request }) => {
      const body = (await request.json()) as {
        changes: Record<string, unknown>;
      };
      posted = true;
      await gate;
      savedRules = body.changes.Trackers;
      return HttpResponse.json(okUpdateResponse);
    }),
  );
  renderConfig();
  await user.click(screen.getByRole("button", { name: "Trackers" }));
  await user.click(await screen.findByRole("button", { name: "Add tracker" }));
  const tracker = within(
    screen.getByRole("dialog", { name: "Add tracker rule" }),
  );
  const edit = tracker.getByRole("button", { name: "Edit assignments" });
  edit.focus();
  await user.keyboard("{Enter}");
  const dialog = () =>
    within(screen.getByRole("dialog", { name: "Tracker assignments" }));
  expect(dialog().getByRole("button", { name: "Apply" })).toBeDisabled();
  dialog().getByRole("checkbox", { name: "qBit", exact: true }).focus();
  await user.keyboard(" ");
  expect(
    dialog().getByRole("checkbox", { name: "qBit", exact: true }),
  ).toBeChecked();
  expect(dialog().getByRole("checkbox", { name: "qBit-1" })).toBeVisible();
  fireEvent(
    screen.getByRole("dialog", { name: "Tracker assignments" }),
    new Event("cancel", { cancelable: true }),
  );
  expect(edit).toHaveFocus();
  expect(tracker.getByText("None selected")).toBeVisible();

  await user.click(edit);
  expect(
    dialog().getByRole("checkbox", { name: "qBit", exact: true }),
  ).not.toBeChecked();
  await user.click(dialog().getByRole("button", { name: "Arr integrations" }));
  await user.click(dialog().getByRole("checkbox", { name: "Radarr-1080" }));
  await user.click(dialog().getByRole("checkbox", { name: "Sonarr-TV" }));
  await user.click(dialog().getByRole("button", { name: "Apply" }));
  expect(edit).toHaveFocus();
  await user.type(
    tracker.getByRole("textbox", { name: "URI" }),
    "https://tracker.example",
  );
  await user.type(
    tracker.getByRole("textbox", { name: "Alternate tracker hostnames" }),
    "alternate.example{Enter}",
  );
  await user.click(
    tracker.getByRole("checkbox", { name: "Override inherited protection" }),
  );
  await user.click(
    tracker.getByRole("combobox", { name: "Completed torrent clearance" }),
  );
  expect(
    screen.getByRole("option", { name: "Seeding time only" }),
  ).toBeVisible();
  await user.click(screen.getByRole("option", { name: "Ratio only" }));
  try {
    await user.click(tracker.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(posted).toBe(true));
    expect(tracker.getByRole("textbox", { name: "URI" })).toBeDisabled();
    expect(
      tracker.getByRole("button", { name: "Edit assignments" }),
    ).toBeDisabled();
  } finally {
    release();
  }
  await waitFor(() =>
    expect(savedRules).toEqual([
      expect.objectContaining({
        ArrInstances: ["Radarr-1080", "Sonarr-TV"],
        Aliases: ["alternate.example"],
        Protection: expect.objectContaining({ CompletionMode: "ratio" }),
        URI: "https://tracker.example",
      }),
    ]),
  );
  expect(savedRules).not.toEqual([
    expect.objectContaining({ ClientIds: expect.anything() }),
  ]);
  const editSaved = await screen.findByRole("button", {
    name: "Edit Tracker 1",
  });
  expect(screen.queryByRole("dialog", { name: "Add tracker rule" })).toBeNull();
  await user.click(editSaved);
  expect(
    screen.getByText(
      /Incomplete torrents at or above 10% are always preserved/,
    ),
  ).toBeInTheDocument();
});

it("opens tracker dialogs, discards canceled changes and keeps invalid edits open", async () => {
  const user = userEvent.setup();
  const savedRules = vi.fn();
  server.use(
    http.post("/web/config", async ({ request }) => {
      const body = (await request.json()) as {
        changes: Record<string, unknown>;
      };
      const trackers = body.changes.Trackers as { Uri?: string }[];
      if (trackers.some((rule) => rule.Uri === "invalid secret"))
        return HttpResponse.json(
          { error: "URI must identify a tracker host." },
          { status: 400 },
        );
      savedRules(trackers);
      return HttpResponse.json(okUpdateResponse);
    }),
    http.get("/web/config", () =>
      HttpResponse.json({
        ...configWithInstances,
        Trackers: [
          {
            Name: "First",
            Uri: "https://user:secret@first.example/announce/passkey?token=hidden",
            ClientIds: ["qBit"],
            Protection: { CompletionMode: "time", MinimumSeedHours: 30 },
            RemoveTorrent: -1,
          },
          {
            Name: "Second",
            URI: "https://second.example",
            ArrInstances: ["Radarr-1080"],
            Protection: {
              CompletionMode: "ratio",
              AllowClientRatioClearance: true,
            },
          },
        ],
      }),
    ),
  );

  renderConfig();
  await user.click(screen.getByRole("button", { name: "Trackers" }));
  const trackers = within(
    await screen.findByRole("region", { name: "Tracker rules" }),
  );
  const first = trackers.getByRole("button", { name: "Edit First" });
  const second = trackers.getByRole("button", { name: "Edit Second" });
  const editor = () =>
    within(screen.getByRole("dialog", { name: /Edit (First|Second)/ }));
  const uri = () => editor().getByRole("textbox", { name: "URI" });

  const firstCard = trackers.getByRole("article", { name: "First" });
  const secondCard = trackers.getByRole("article", { name: "Second" });
  expect(firstCard).toHaveTextContent("first.example");
  expect(firstCard).toHaveTextContent("Seeding time only");
  expect(firstCard).toHaveTextContent("Never remove");
  expect(firstCard).not.toHaveTextContent(
    /user|secret|announce|passkey|hidden/,
  );
  expect(secondCard).toHaveTextContent("Arr integrationsRadarr-1080");
  expect(secondCard).toHaveTextContent("Ratio only");
  expect(secondCard).toHaveTextContent("second.example");
  expect(trackers.queryByRole("textbox", { name: "URI" })).toBeNull();
  await user.click(first);
  expect(
    editor().getByRole("combobox", {
      name: "Allow client-estimated ratio clearance",
    }),
  ).toHaveValue("inherit");
  expect(editor().getByLabelText("Minimum ratio")).toBeVisible();
  expect(
    editor().getByText(/Blank inherits the parent deadline/),
  ).toBeVisible();
  await user.clear(uri());
  await user.type(uri(), "https://draft.example");
  expect(uri()).toHaveValue("https://draft.example");
  await user.click(editor().getByRole("button", { name: "Cancel" }));
  expect(first).toHaveFocus();
  expect(firstCard).toHaveTextContent("first.example");
  await user.click(second);
  expect(uri()).toHaveValue("https://second.example");
  await user.click(editor().getByRole("button", { name: "Cancel" }));
  await user.click(first);
  await user.clear(uri());
  await user.type(uri(), "invalid secret");
  await user.click(editor().getByRole("button", { name: "Save" }));
  await waitFor(() => expect(editor().getByRole("alert")).toBeVisible());
  expect(uri()).toHaveValue("invalid secret");
  expect(savedRules).not.toHaveBeenCalled();
  await user.clear(uri());
  await user.type(uri(), "https://first.example");
  await user.click(editor().getByRole("button", { name: "Save" }));
  await waitFor(() =>
    expect(savedRules).toHaveBeenCalledWith([
      expect.objectContaining({
        ClientIds: ["qBit"],
        Uri: "https://first.example",
        Protection: { CompletionMode: "time", MinimumSeedHours: 30 },
      }),
      expect.objectContaining({ ArrInstances: ["Radarr-1080"] }),
    ]),
  );
});

it("puts the tag migration action on the matching saved torrent client's card", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithInstances)),
  );
  const openClient = vi.fn();
  renderConfig({
    tagMigration: {
      clients: [{ clientId: "QBIT-1", legacyTags: ["qBitrr-ignored"] }],
      openClient,
    },
  });
  await userEvent.click(
    screen.getByRole("button", { name: "Torrent Clients", exact: true }),
  );
  const clients = within(
    await screen.findByRole("region", { name: "Configured torrent clients" }),
  );
  const eligible = within(clients.getByRole("article", { name: "qBit-1" }));
  const ineligible = within(clients.getByRole("article", { name: "qBit" }));
  expect(
    ineligible.queryByRole("button", { name: "Migrate legacy tags" }),
  ).toBeNull();
  await userEvent.click(
    eligible.getByRole("button", { name: "Migrate legacy tags" }),
  );
  expect(openClient).toHaveBeenCalledWith("qBit-1");
});

const unicodeClients = ["qBit-İ", "qBit-i\u0307"] as const;
const configWithUnicodeClients = {
  ...configQbitOnly,
  TorrentClient: Object.fromEntries(
    unicodeClients.map((id) => [id, configQbitOnly.TorrentClient.qBit]),
  ),
  Trackers: [
    {
      Name: "Fixture",
      Uri: "https://tracker.example",
      ClientIds: [unicodeClients[0]],
    },
  ],
};

it("opens the exact Unicode client from an issue destination", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithUnicodeClients)),
  );
  render(
    <ConfigView
      section="clients"
      destination={{ client: unicodeClients[1], field: "Host" }}
    />,
    { wrapper: Wrapper },
  );
  expect(
    await screen.findByRole("dialog", {
      name: `Configure ${unicodeClients[1]}`,
      exact: true,
    }),
  ).toBeVisible();
  expect(
    screen.queryByRole("dialog", {
      name: `Configure ${unicodeClients[0]}`,
      exact: true,
    }),
  ).toBeNull();
});

it("keeps the protection scope of distinct Unicode clients independent", async () => {
  server.use(
    http.get("/web/config", () => HttpResponse.json(configWithUnicodeClients)),
  );
  render(<ConfigView section="trackers" />, { wrapper: Wrapper });
  fireEvent.click(await screen.findByRole("button", { name: "Edit Fixture" }));
  const editor = within(
    await screen.findByRole("dialog", { name: "Edit Fixture" }),
  );
  fireEvent.click(editor.getByRole("button", { name: "Edit assignments" }));
  const assignment = within(
    await screen.findByRole("dialog", { name: "Tracker assignments" }),
  );
  const first = assignment.getByRole("checkbox", {
    name: unicodeClients[0],
    exact: true,
  });
  const second = assignment.getByRole("checkbox", {
    name: unicodeClients[1],
    exact: true,
  });
  expect(first).toBeChecked();
  expect(second).not.toBeChecked();
  fireEvent.click(second);
  fireEvent.click(first);
  expect(first).not.toBeChecked();
  expect(second).toBeChecked();
});

it("does not substitute the General editor for a missing named issue destination", async () => {
  server.use(http.get("/web/config", () => HttpResponse.json(configQbitOnly)));
  const onSectionChange = vi.fn();
  render(
    <ConfigView
      section="clients"
      onSectionChange={onSectionChange}
      destination={{ client: "missing-client", field: "Host" }}
    />,
    { wrapper: Wrapper },
  );
  await screen.findByRole("region", { name: "Configured torrent clients" });
  expect(onSectionChange).not.toHaveBeenCalled();
  expect(screen.queryByRole("dialog")).toBeNull();
});

it("rebases an unsaved parking destination on a verified torrent client rename", async () => {
  const arr = {
    ...configWithInstances["Radarr-1080"],
    Torrent: {
      FailedTorrentAction: "move",
      FailedTorrentDestinations: [
        { Client: "qBit-A", Category: "park-original" },
      ],
    },
  };
  const torrentClient = {
    ...configQbitOnly.TorrentClient.qBit,
    CategorySeeding: {
      MaxUploadRatio: 0,
      DownloadRateLimitPerTorrent: -1,
      UploadRateLimitPerTorrent: -1,
      HitAndRunMode: "disabled",
    },
  };
  let stored = {
    ...configQbitOnly,
    TorrentClient: { "qBit-A": torrentClient } as Record<
      string,
      typeof torrentClient
    >,
    "Radarr-1080": arr,
  };
  const saves: Record<string, unknown>[] = [];
  server.use(
    http.get("/web/config", () => HttpResponse.json(stored)),
    http.get("/web/config/failed-torrent-destinations", () =>
      HttpResponse.json(
        Object.keys(stored.TorrentClient).map((client) => ({
          client,
          available: true,
          categories: ["park-original", "park-draft"].map((name) => ({
            name,
            arrOwner: null,
            unavailableReason: null,
          })),
        })),
      ),
    ),
    http.post("/web/config", async ({ request }) => {
      const body = (await request.json()) as {
        changes: Record<string, unknown>;
        renames?: Record<string, string>;
      };
      saves.push(body.changes);
      if (body.renames?.["qBit-A"] === "qBit-B") {
        stored = {
          ...stored,
          TorrentClient: { "qBit-B": torrentClient },
          "Radarr-1080": {
            ...arr,
            Torrent: {
              ...arr.Torrent,
              FailedTorrentDestinations: [
                { Client: "qBit-B", Category: "park-original" },
              ],
            },
          },
        };
      }
      return HttpResponse.json(okUpdateResponse);
    }),
  );
  renderConfig();
  await openSection("Radarr-1080");
  fireEvent.click(await screen.findByText("qBit-A → park-original"));
  fireEvent.change(
    screen.getByRole("combobox", { name: "Destination on qBit-A" }),
    { target: { value: "park-draft" } },
  );
  // Navigation retains the unrelated draft; don't use the Cancel button.
  fireEvent.click(
    screen.getByRole("button", { name: "Torrent Clients", exact: true }),
  );
  fireEvent.click(await screen.findByRole("button", { name: "Edit qBit-A" }));
  const dialog = within(
    screen.getByRole("dialog", { name: "Configure qBit-A" }),
  );
  const name = dialog.getByPlaceholderText("seedbox");
  fireEvent.change(name, { target: { value: "qBit-B" } });
  fireEvent.keyDown(name, { key: "Enter" });
  fireEvent.click(
    within(screen.getByRole("dialog", { name: "Configure qBit-B" })).getByRole(
      "button",
      { name: /^save$/i },
    ),
  );
  await waitFor(() =>
    expect(
      screen.queryByRole("dialog", { name: "Configure qBit-B" }),
    ).toBeNull(),
  );
  expect(saves).toHaveLength(1);
  await openSection("Radarr-1080");
  expect(await screen.findByText("qBit-B → park-draft")).toBeInTheDocument();
  fireEvent.click(
    within(
      screen.getByRole("dialog", { name: "Configure Radarr-1080" }),
    ).getByRole("button", { name: /^save$/i }),
  );
  await waitFor(() => expect(saves).toHaveLength(2));
  expect(saves[1]["Radarr-1080.Torrent.FailedTorrentDestinations"]).toEqual([
    { Client: "qBit-B", Category: "park-draft" },
  ]);
});

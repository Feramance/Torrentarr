import React from "react";
import {
  describe,
  it,
  expect,
  beforeAll,
  afterEach,
  beforeEach,
  vi,
} from "vitest";
import { render, screen, waitFor, fireEvent } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { resetUrlBaseCacheForTests } from "../../api/urlBase";

// Initialize lazy routes only after this suite has registered its mocks.
vi.hoisted(() => vi.resetModules());

const sessionWithSetup = {
  authenticated: false,
  cookieAuthenticated: false,
  csrfToken: null,
  auth_required: true,
  local_auth_enabled: true,
  oidc_enabled: false,
  setup_required: true,
  url_base: "",
};
const authDisabledSession = {
  ...sessionWithSetup,
  auth_required: false,
  local_auth_enabled: false,
  setup_required: false,
};

vi.mock("react", async (original) => {
  const actual = await original<typeof import("react")>();
  // Preload lazy routes while this suite's module mocks are in scope.
  const lazy: typeof actual.lazy = (load) => {
    const pending = load();
    return actual.lazy(() => pending);
  };
  return { ...actual, lazy };
});

vi.mock("../../api/client", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../../api/client")>();
  return {
    ...actual,
    watchConfiguration: vi.fn(
      (_receive, signal: AbortSignal) =>
        new Promise<void>((resolve) =>
          signal.addEventListener("abort", () => resolve(), { once: true }),
        ),
    ),
    getConfig: vi.fn(async () => ({ WebUI: { LiveArr: false } })),
    getStatus: vi.fn(async () => ({
      ready: true,
      arrs: [],
      qbitInstances: {},
    })),
    getMeta: vi.fn(async () => ({ current_version: "6.14.5" })),
    getAuthSession: vi.fn(async () => sessionWithSetup),
    setCookieSessionMode: vi.fn(),
    login: vi.fn(),
    setPassword: vi.fn(async () => ({ success: true })),
  };
});

vi.mock("../../pages/ProcessesView", () => ({
  ProcessesView: () => <p>Worker dashboard</p>,
}));
vi.mock("../../pages/LogsView", () => ({ LogsView: () => null }));
vi.mock("../../pages/ArrCatalogView", () => ({ ArrCatalogView: () => null }));
vi.mock("../../pages/QbitCategoriesView", () => ({
  QbitCategoriesView: () => null,
}));
vi.mock("../../pages/MaintenanceView", () => ({
  MaintenanceView: ({
    onDirtyChange,
  }: {
    onDirtyChange: (dirty: boolean) => void;
  }) => {
    const [value, setValue] = React.useState("");
    return (
      <input
        aria-label="mock maintenance value"
        value={value}
        onChange={(event) => {
          setValue(event.target.value);
          onDirtyChange(true);
        }}
      />
    );
  },
}));
vi.mock("../../components/ChangelogModal", () => ({
  ChangelogModal: () => null,
}));

vi.mock("../../pages/ConfigView", () => ({
  ConfigView: ({
    active = true,
    onDirtyChange,
  }: {
    active?: boolean;
    onDirtyChange?: (dirty: boolean) => void;
  }) => {
    const [value, setValue] = React.useState("");
    const [modalOpen, setModalOpen] = React.useState(false);
    React.useEffect(() => {
      if (!active || !modalOpen) return;
      const originalOverflow = document.body.style.overflow;
      document.body.style.overflow = "hidden";
      return () => {
        document.body.style.overflow = originalOverflow;
      };
    }, [active, modalOpen]);
    return (
      <>
        <input
          aria-label="mock config value"
          value={value}
          onChange={(event) => setValue(event.target.value)}
        />
        <button type="button" onClick={() => onDirtyChange?.(true)}>
          Mark config dirty
        </button>
        <button type="button" onClick={() => setModalOpen(true)}>
          Open config modal
        </button>
      </>
    );
  },
}));

import {
  AuthError,
  getMeta,
  getAuthSession,
  getStatus,
  login,
  setPassword,
} from "../../api/client";

let App: typeof import("../../App").default;
beforeAll(async () => {
  await vi.dynamicImportSettled();
  vi.resetModules();
  App = (await import("../../App")).default;
});
afterEach(() => {
  resetUrlBaseCacheForTests();
  vi.mocked(getMeta).mockClear();
  vi.mocked(getStatus).mockResolvedValue({
    ready: true,
    arrs: [],
    qbitInstances: {},
  });
  vi.mocked(getAuthSession).mockResolvedValue(sessionWithSetup);
  vi.mocked(login).mockReset();
  vi.mocked(setPassword).mockResolvedValue({ success: true });
});

describe("App tab lifecycle", () => {
  it("offers distinct navigation for all instances and clients named aggregate or all", async () => {
    vi.stubGlobal("location", {
      pathname: "/ui/",
      replace: vi.fn(),
      reload: vi.fn(),
    } as unknown as Location);
    vi.mocked(getAuthSession).mockResolvedValue(authDisabledSession);
    vi.mocked(getStatus).mockResolvedValue({
      ready: true,
      arrs: [],
      qbitInstances: Object.fromEntries(
        ["aggregate", "all"].map((name) => [
          name,
          { alive: true, host: "fixture", port: 1, version: null },
        ]),
      ),
    });
    const user = userEvent.setup();
    render(<App />);
    await user.click(
      await screen.findByRole(
        "button",
        { name: "Torrent Overview" },
        { timeout: 10000 },
      ),
    );
    await user.click(
      await screen.findByRole("button", { name: "aggregate", exact: true }),
    );
    expect(
      screen.getByRole("heading", { name: "Torrent Overview / aggregate" }),
    ).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "all", exact: true }));
    expect(
      screen.getByRole("heading", { name: "Torrent Overview / all" }),
    ).toBeInTheDocument();
    await user.click(
      screen.getByRole("button", { name: "All instances", exact: true }),
    );
    expect(
      screen.getByRole("heading", { name: "Torrent Overview / All instances" }),
    ).toBeInTheDocument();
  });

  it("releases the Config modal scroll lock when changing tabs", async () => {
    vi.stubGlobal("location", {
      pathname: "/ui/",
      replace: vi.fn(),
      reload: vi.fn(),
    } as unknown as Location);
    vi.mocked(getAuthSession).mockResolvedValue(authDisabledSession);
    const user = userEvent.setup();

    render(<App />);
    await user.click(await screen.findByRole("button", { name: "Settings" }));
    await user.click(screen.getByRole("button", { name: "General" }));
    await user.click(
      await screen.findByRole("button", { name: /open config modal/i }),
    );
    expect(document.body.style.overflow).toBe("hidden");

    await user.click(screen.getByRole("button", { name: /processes/i }));

    expect(document.body.style.overflow).toBe("");
  });

  it("retains clean page state when reactivating the tab", async () => {
    vi.stubGlobal("location", {
      pathname: "/ui/",
      replace: vi.fn(),
      reload: vi.fn(),
    } as unknown as Location);
    vi.mocked(getAuthSession).mockResolvedValue(authDisabledSession);
    const user = userEvent.setup();

    render(<App />);
    await user.click(await screen.findByRole("button", { name: "Settings" }));
    await user.click(screen.getByRole("button", { name: "General" }));
    const input = await screen.findByLabelText("mock config value");
    await user.type(input, "unsaved value");
    await user.click(screen.getByRole("button", { name: /processes/i }));
    await user.click(screen.getByRole("button", { name: "Settings" }));
    await user.click(screen.getByRole("button", { name: "General" }));

    expect(screen.getByLabelText("mock config value")).toHaveValue(
      "unsaved value",
    );
  });

  it("keeps both drafts inside Settings and discards both after one confirmed exit", async () => {
    vi.stubGlobal("location", {
      pathname: "/ui/",
      replace: vi.fn(),
      reload: vi.fn(),
    } as unknown as Location);
    vi.mocked(getAuthSession).mockResolvedValue(authDisabledSession);
    const confirm = vi.spyOn(window, "confirm").mockReturnValue(false);
    const user = userEvent.setup();

    render(<App />);
    await user.click(await screen.findByRole("button", { name: "Settings" }));
    await user.click(screen.getByRole("button", { name: "General" }));
    await user.type(
      await screen.findByLabelText("mock config value"),
      "discard me",
    );
    await user.click(
      screen.getByRole("button", { name: /mark config dirty/i }),
    );
    await user.click(screen.getByRole("button", { name: "Maintenance" }));
    await user.click(screen.getByRole("button", { name: "Recovery" }));
    await user.type(
      await screen.findByLabelText("mock maintenance value"),
      "maintenance draft",
    );
    await user.click(screen.getByRole("button", { name: "Settings" }));
    await user.click(
      screen.getByRole("button", { name: "Interface & Access" }),
    );
    expect(screen.getByLabelText("mock config value")).toHaveValue(
      "discard me",
    );
    await user.click(screen.getByRole("button", { name: "Maintenance" }));
    await user.click(screen.getByRole("button", { name: "Storage" }));
    expect(screen.getByLabelText("mock maintenance value")).toHaveValue(
      "maintenance draft",
    );
    expect(confirm).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: "Processes" }));
    expect(
      screen.getByRole("heading", { name: "Maintenance / Storage" }),
    ).toBeInTheDocument();
    expect(screen.getByLabelText("mock maintenance value")).toHaveValue(
      "maintenance draft",
    );
    expect(confirm).toHaveBeenCalledTimes(1);
    confirm.mockClear().mockReturnValue(true);
    await user.click(screen.getByRole("button", { name: /processes/i }));
    await user.click(screen.getByRole("button", { name: "Settings" }));
    await user.click(screen.getByRole("button", { name: "General" }));

    expect(confirm).toHaveBeenCalledWith(
      "You have unsaved settings. Leave without saving?",
    );
    expect(screen.getByLabelText("mock config value")).toHaveValue("");
    await user.click(screen.getByRole("button", { name: "Maintenance" }));
    await user.click(screen.getByRole("button", { name: "Recovery" }));
    expect(screen.getByLabelText("mock maintenance value")).toHaveValue("");
    expect(confirm).toHaveBeenCalledTimes(1);
    confirm.mockRestore();
  });
});

beforeEach(() => {
  localStorage.clear();
  sessionStorage.clear();
  resetUrlBaseCacheForTests();
  vi.stubGlobal("location", {
    pathname: "/login",
    replace: vi.fn(),
    reload: vi.fn(),
  } as unknown as Location);
});

describe("App login setup flow", () => {
  it("shows setup token field when setup_required is true", async () => {
    render(<App />);

    expect(await screen.findByLabelText(/setup token/i)).toBeInTheDocument();
    expect(getMeta).not.toHaveBeenCalled();
    expect(screen.getByText(/TORRENTARR_SETUP_TOKEN/)).toBeVisible();
    expect(
      screen.getByText(/create your username and password/i),
    ).toBeInTheDocument();
  });

  it("blocks submit when setup token is empty", async () => {
    const user = userEvent.setup();
    render(<App />);

    await screen.findByLabelText(/setup token/i);
    await user.type(screen.getByLabelText(/username/i), "admin");
    await user.type(screen.getByLabelText(/new password/i), "password123");
    await user.type(screen.getByLabelText(/confirm password/i), "password123");
    const form = screen
      .getByRole("button", { name: /set password/i })
      .closest("form")!;
    fireEvent.submit(form);

    expect(
      await screen.findByText("Setup token is required."),
    ).toBeInTheDocument();
    expect(setPassword).not.toHaveBeenCalled();
  });

  it("captures setupToken in set-password POST on success", async () => {
    vi.mocked(login).mockResolvedValue({ success: true });

    const user = userEvent.setup();
    render(<App />);

    await screen.findByLabelText(/setup token/i);
    await user.type(screen.getByLabelText(/username/i), "admin");
    await user.type(screen.getByLabelText(/new password/i), "password123");
    await user.type(screen.getByLabelText(/confirm password/i), "password123");
    await user.type(screen.getByLabelText(/setup token/i), "my-setup-token");
    await user.click(screen.getByRole("button", { name: /set password/i }));

    await waitFor(() => {
      expect(setPassword).toHaveBeenCalledWith({
        username: "admin",
        password: "password123",
        setupToken: "my-setup-token",
      });
    });
  });

  it("switches to setup form when login returns SETUP_REQUIRED", async () => {
    vi.mocked(getAuthSession).mockResolvedValue({
      ...sessionWithSetup,
      setup_required: false,
    });
    vi.mocked(login).mockRejectedValue(
      new AuthError("Password not set", "SETUP_REQUIRED"),
    );

    const user = userEvent.setup();
    render(<App />);

    await screen.findByLabelText(/username/i);
    await user.type(screen.getByLabelText(/username/i), "admin");
    await user.type(screen.getByLabelText(/password/i), "anything");
    await user.click(screen.getByRole("button", { name: /sign in/i }));

    expect(await screen.findByLabelText(/setup token/i)).toBeInTheDocument();
  });
});

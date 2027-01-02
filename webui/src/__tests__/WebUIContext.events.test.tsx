import { act, render, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { WebUIProvider } from "../context/WebUIContext";
import {
  resetToastDedupeForTests,
  ToastProvider,
  ToastViewport,
} from "../context/ToastContext";
import { watchConfiguration } from "../api/client";
import { resetUrlBaseCacheForTests } from "../api/urlBase";
import type { LiveConfigurationEvent } from "../api/types";

vi.mock("../api/client", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../api/client")>();
  return {
    ...actual,
    getConfig: vi.fn(async () => ({ WebUI: {} })),
    updateConfig: vi.fn(),
    watchConfiguration: vi.fn(),
  };
});
let receive: (event: LiveConfigurationEvent) => void;
const replace = vi.fn();
const initial: LiveConfigurationEvent = {
  application: { acceptedRevision: 1, state: "applied", components: {} },
  webui: {
    host: "0.0.0.0",
    port: 6969,
    urlBase: "/old",
    behindHttpsProxy: false,
    theme: "Dark",
    viewDensity: "Comfortable",
    liveArr: false,
  },
};
const proof = "confirmed-listener";
const confirmed: LiveConfigurationEvent = {
  ...initial,
  webui: { ...initial.webui, port: 6970 },
  listener: { savedHost: "0.0.0.0", savedPort: 6970, proof },
};
beforeEach(() => {
  vi.clearAllMocks();
  resetToastDedupeForTests();
  vi.stubGlobal(
    "fetch",
    vi.fn(async () => new Response(proof)),
  );
  localStorage.clear();
  vi.stubGlobal("location", {
    href: "http://localhost:6969/old/ui?filter=active#logs",
    pathname: "/old/ui",
    origin: "http://localhost:6969",
    replace,
  });
  vi.mocked(watchConfiguration).mockImplementation((listener, signal) => {
    receive = listener;
    return new Promise((resolve) =>
      signal.addEventListener("abort", () => resolve(), { once: true }),
    );
  });
});
afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  delete document.documentElement.dataset.palette;
  resetUrlBaseCacheForTests();
});
async function mount() {
  const view = render(
    <ToastProvider>
      <WebUIProvider>
        <p>settings</p>
      </WebUIProvider>
      <ToastViewport />
    </ToastProvider>,
  );
  await waitFor(() => expect(watchConfiguration).toHaveBeenCalled());
  act(() => receive(initial));
  expect(replace).not.toHaveBeenCalled();
  return view;
}
it.each([
  ["/new", false, "http://localhost:6969/new/ui?filter=active#logs"],
  ["/new", true, "http://localhost:6969/new/ui?filter=active#logs"],
  ["", false, "http://localhost:6969/ui?filter=active#logs"],
])(
  "reloads the document after rebasing to %s (proxy=%s)",
  async (urlBase, behindHttpsProxy, expected) => {
    await mount();
    act(() =>
      receive({
        ...initial,
        webui: { ...initial.webui, urlBase, behindHttpsProxy },
      }),
    );
    expect(replace).toHaveBeenCalledExactlyOnceWith(expected);
  },
);
it("combines listener and prefix changes into one document navigation", async () => {
  await mount();
  act(() =>
    receive({
      ...confirmed,
      webui: { ...confirmed.webui, host: "127.0.0.1", urlBase: "/new" },
      listener: { ...confirmed.listener!, savedHost: "127.0.0.1" },
    }),
  );
  await waitFor(() =>
    expect(replace).toHaveBeenCalledExactlyOnceWith(
      "http://127.0.0.1:6970/new/ui",
    ),
  );
});
it("applies theme changes without navigating", async () => {
  await mount();
  act(() =>
    receive({ ...initial, webui: { ...initial.webui, theme: "Light" } }),
  );
  expect(document.documentElement).toHaveAttribute("data-theme", "light");
  expect(replace).not.toHaveBeenCalled();
});

it("applies the midnight palette without navigating", async () => {
  await mount();
  act(() =>
    receive({ ...initial, webui: { ...initial.webui, theme: "Midnight" } }),
  );
  expect(document.documentElement).toHaveAttribute("data-theme", "dark");
  expect(document.documentElement.dataset.palette).toBe("midnight");
  expect(replace).not.toHaveBeenCalled();
});

it("keeps the current document when an unrelated server responds until identity is proven", async () => {
  await mount();
  vi.mocked(fetch).mockResolvedValueOnce(new Response("unrelated web server"));
  let ready!: (response: Response) => void;
  vi.mocked(fetch).mockImplementationOnce(
    () =>
      new Promise((resolve) => {
        ready = resolve;
      }),
  );
  act(() => receive(confirmed));
  expect(replace).not.toHaveBeenCalled();
  await waitFor(() => expect(fetch).toHaveBeenCalledTimes(2));
  expect(replace).not.toHaveBeenCalled();
  expect(fetch).toHaveBeenLastCalledWith(
    new URL("http://localhost:6970/old/web/listener-proof"),
    expect.objectContaining({
      mode: "cors",
      redirect: "error",
      credentials: "omit",
      cache: "no-store",
    }),
  );
  await act(async () => ready(new Response(proof)));
  expect(replace).toHaveBeenCalledExactlyOnceWith(
    "http://localhost:6970/old/ui",
  );
});

// Native AbortSignal timers do not follow Vitest's virtual clock.
function useVirtualProofTimeouts() {
  vi.useFakeTimers();
  return vi.spyOn(AbortSignal, "timeout").mockImplementation((ms) => {
    const controller = new AbortController();
    setTimeout(
      () => controller.abort(new DOMException("Timeout", "TimeoutError")),
      ms,
    );
    return controller.signal;
  });
}

it("accepts a valid listener proof that takes longer than two seconds", async () => {
  await mount();
  useVirtualProofTimeouts();
  vi.mocked(fetch).mockImplementation(
    (_url, options) =>
      new Promise((resolve, reject) => {
        const signal = options!.signal!;
        const timer = setTimeout(() => resolve(new Response(proof)), 2500);
        signal.addEventListener(
          "abort",
          () => {
            clearTimeout(timer);
            reject(signal.reason);
          },
          { once: true },
        );
      }),
  );
  act(() => receive(confirmed));
  await act(async () => vi.advanceTimersByTimeAsync(2000));
  expect(replace).not.toHaveBeenCalled();
  await act(async () => vi.advanceTimersByTimeAsync(500));
  expect(fetch).toHaveBeenCalledTimes(1);
  expect(replace).toHaveBeenCalledExactlyOnceWith(
    "http://localhost:6970/old/ui",
  );
});

it("caps the last listener probe at the original deadline and never trusts a late response", async () => {
  await mount();
  const timeouts = useVirtualProofTimeouts();
  vi.mocked(fetch)
    .mockImplementationOnce(
      () =>
        new Promise((resolve) =>
          setTimeout(() => resolve(new Response("wrong")), 3500),
        ),
    )
    .mockImplementationOnce(
      () =>
        new Promise((resolve) =>
          setTimeout(() => resolve(new Response("wrong")), 3500),
        ),
    )
    .mockImplementationOnce(
      () =>
        new Promise((resolve) =>
          setTimeout(() => resolve(new Response(proof)), 2500),
        ),
    );
  act(() => receive(confirmed));
  await act(async () => vi.advanceTimersByTimeAsync(10_000));
  expect(fetch).toHaveBeenCalledTimes(3);
  expect(timeouts.mock.calls).toEqual([[4000], [4000], [2000]]);
  expect(vi.mocked(fetch).mock.calls[2][1]!.signal!.aborted).toBe(true);
  expect(replace).not.toHaveBeenCalled();
  await act(async () => vi.advanceTimersByTimeAsync(1000));
  expect(fetch).toHaveBeenCalledTimes(3);
  expect(replace).not.toHaveBeenCalled();
});

it.each(["any", "timeout"] as const)(
  "reports a bounded verification error when AbortSignal.%s is unavailable",
  async (method) => {
    await mount();
    useVirtualProofTimeouts();
    const unsupported = vi.spyOn(AbortSignal, method).mockImplementation(() => {
      throw new TypeError("Unsupported AbortSignal API");
    });
    act(() => receive(confirmed));
    await act(async () => vi.advanceTimersByTimeAsync(9999));
    expect(document.querySelector('[role="alert"]')).toBeNull();
    await act(async () => vi.advanceTimersByTimeAsync(1));
    expect(document.querySelector('[role="alert"]')).toHaveTextContent(
      "The new Torrentarr address could not be verified.",
    );
    expect(fetch).not.toHaveBeenCalled();
    expect(replace).not.toHaveBeenCalled();
    const attempts = unsupported.mock.calls.length;
    await act(async () => vi.advanceTimersByTimeAsync(1000));
    expect(unsupported).toHaveBeenCalledTimes(attempts);
  },
);

it("discards superseded listener probes and follows the latest prefix", async () => {
  await mount();
  const probes: Array<{
    signal: AbortSignal;
    ready: (response: Response) => void;
  }> = [];
  vi.mocked(fetch).mockImplementation(
    (_url, options) =>
      new Promise((resolve) => {
        probes.push({ signal: options!.signal!, ready: resolve });
      }),
  );
  act(() => receive(confirmed));
  act(() =>
    receive({
      ...confirmed,
      webui: { ...confirmed.webui, urlBase: "/new" },
    }),
  );
  expect(probes[0].signal.aborted).toBe(true);
  await act(async () => probes[0].ready(new Response(proof)));
  expect(replace).not.toHaveBeenCalled();
  await act(async () => probes[1].ready(new Response(proof)));
  expect(replace).toHaveBeenCalledExactlyOnceWith(
    "http://localhost:6970/new/ui",
  );
});

it("cancels navigation when the provider unmounts", async () => {
  const view = await mount();
  let ready!: (response: Response) => void;
  vi.mocked(fetch).mockImplementationOnce(
    () =>
      new Promise((resolve) => {
        ready = resolve;
      }),
  );
  act(() => receive(confirmed));
  const signal = vi.mocked(fetch).mock.calls[0][1]!.signal!;
  view.unmount();
  expect(signal.aborted).toBe(true);
  await act(async () => ready(new Response(proof)));
  expect(replace).not.toHaveBeenCalled();
});

it("probes and navigates to an IPv6 listener", async () => {
  await mount();
  act(() =>
    receive({
      ...confirmed,
      webui: { ...confirmed.webui, host: "::1" },
      listener: { ...confirmed.listener!, savedHost: "::1" },
    }),
  );
  await waitFor(() =>
    expect(replace).toHaveBeenCalledExactlyOnceWith("http://[::1]:6970/old/ui"),
  );
  expect(fetch).toHaveBeenCalledWith(
    new URL("http://[::1]:6970/old/web/listener-proof"),
    expect.anything(),
  );
});

it("does not probe or navigate to a saved address that failed to bind", async () => {
  await mount();
  act(() =>
    receive({
      ...initial,
      listener: {
        savedHost: "0.0.0.0",
        savedPort: 6970,
        proof: "previous-listener",
        error: "The saved WebUI listener could not bind.",
      },
    }),
  );
  expect(fetch).not.toHaveBeenCalled();
  expect(replace).not.toHaveBeenCalled();
});

it("does not navigate on a different active address event without a proof", async () => {
  await mount();
  act(() => receive({ ...confirmed, listener: undefined }));
  expect(fetch).not.toHaveBeenCalled();
  expect(replace).not.toHaveBeenCalled();
});

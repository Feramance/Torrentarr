import { afterEach, expect, it, vi } from "vitest";
import { verifyListenerProof } from "../../api/client";

afterEach(() => vi.unstubAllGlobals());

it.each([
  [200, "expected-proof", true],
  [200, "different-site", false],
  [404, "expected-proof", false],
])(
  "accepts only a successful readable response with the matching proof (%i)",
  async (status, body, expected) => {
    const fetch = vi.fn(async () => new Response(body, { status }));
    vi.stubGlobal("fetch", fetch);
    const target = new URL("http://127.0.0.1:12345/web/listener-proof");
    const signal = new AbortController().signal;
    await expect(
      verifyListenerProof(target, "expected-proof", signal),
    ).resolves.toBe(expected);
    expect(fetch).toHaveBeenCalledWith(
      target,
      expect.objectContaining({
        credentials: "omit",
        mode: "cors",
        redirect: "error",
        signal,
      }),
    );
  },
);

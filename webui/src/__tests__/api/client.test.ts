import { describe, it, expect, beforeAll, afterAll, afterEach } from "vitest";
import {
  resetUrlBaseCacheForTests,
  setUrlBaseFromMeta,
} from "../../api/urlBase";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import {
  getRadarrMovies,
  getQbitCategories,
  getStatus,
  getIssues,
  getIssuesSummary,
  getIssueDetails,
  getConfig,
  updateConfig,
  login,
  getSession,
  setCookieSessionMode,
  getMeta,
  setPassword,
  AuthError,
  getLidarrArtists,
  getLidarrArtistDetail,
  getReadarrAuthors,
  getReadarrAuthorDetail,
  searchLogs,
  getQbitOverview,
  getTorrentAutomationStatus,
  getTorrentClients,
  getMaintenanceStatus,
  getMaintenanceHistory,
  getConfigSchema,
  getLogStreamUrl,
  getReadarrOpenAuthorUrl,
} from "../../api/client";

const server = setupServer();

beforeAll(() => server.listen({ onUnhandledRequest: "bypass" }));
afterEach(() => {
  server.resetHandlers();
  resetUrlBaseCacheForTests();
});
afterAll(() => server.close());

it("prefixes config, authentication and asset links with the configured URL base", async () => {
  setUrlBaseFromMeta("/torrentarr");
  const requests: string[] = [];
  server.use(
    http.post("/torrentarr/web/:action", ({ request }) => {
      requests.push(new URL(request.url).pathname);
      return HttpResponse.json({ success: true, status: "ok" });
    }),
  );
  await updateConfig({ changes: { "Settings.LoopSleepTimer": 5 } });
  await login({ username: "fixture", password: "fixture" });
  expect(requests).toEqual(["/torrentarr/web/config", "/torrentarr/web/login"]);
  expect(getLogStreamUrl("All.log", 10, 1)).toContain("/torrentarr/web/logs/");
  expect(getReadarrOpenAuthorUrl("Readarr-Test", 1)).toContain(
    "/torrentarr/web/arr/",
  );
});

it("status requests honor the caller's cancellation signal", async () => {
  const status = { protection: [], recovery: [], inspections: [] };
  server.use(
    http.get("/web/torrent-automation/status", () => HttpResponse.json(status)),
  );
  const controller = new AbortController();
  controller.abort();
  await expect(
    getTorrentAutomationStatus(controller.signal),
  ).rejects.toMatchObject({ name: "AbortError" });
  await expect(
    getTorrentAutomationStatus(new AbortController().signal),
  ).resolves.toEqual(status);
});

it("maintenance refresh signals never join a previous signal-less status request", async () => {
  let entered!: () => void;
  let release!: () => void;
  const started = new Promise<void>((resolve) => {
    entered = resolve;
  });
  const waiting = new Promise<void>((resolve) => {
    release = resolve;
  });
  let calls = 0;
  server.use(
    http.get("/web/maintenance/status", async () => {
      if (++calls === 1) {
        entered();
        await waiting;
        return HttpResponse.json({ configurationFingerprint: "old" });
      }
      return HttpResponse.json({ configurationFingerprint: "fresh" });
    }),
  );
  const old = getMaintenanceStatus();
  await started;
  const fresh = getMaintenanceStatus(new AbortController().signal);
  release();
  await expect(old).resolves.toMatchObject({ configurationFingerprint: "old" });
  await expect(fresh).resolves.toMatchObject({
    configurationFingerprint: "fresh",
  });
  expect(calls).toBe(2);
});

it("maintenance clients, status and history honor caller cancellation", async () => {
  server.use(
    http.get("/web/torrent-clients", () => HttpResponse.json([])),
    http.get("/web/maintenance/status", () =>
      HttpResponse.json({ running: false }),
    ),
    http.get("/web/maintenance/history", () => HttpResponse.json([])),
  );
  for (const load of [
    getTorrentClients,
    getMaintenanceStatus,
    getMaintenanceHistory,
  ]) {
    const controller = new AbortController();
    controller.abort();
    await expect(load(controller.signal)).rejects.toMatchObject({
      name: "AbortError",
    });
  }
});

// ── getQbitCategories ────────────────────────────────────────────────────────

describe("getQbitCategories", () => {
  it("deserializes QbitCategoriesResponse correctly", async () => {
    server.use(
      http.get("/web/qbit/categories", () =>
        HttpResponse.json({
          categories: [
            {
              category: "radarr",
              instance: "qBit",
              managedBy: "arr",
              torrentCount: 3,
              seedingCount: 1,
              totalSize: 1024,
              avgRatio: 1.5,
              avgSeedingTime: 86400,
              seedingConfig: {
                maxRatio: 2,
                maxTime: -1,
                removeMode: 3,
                downloadLimit: -1,
                uploadLimit: -1,
              },
            },
          ],
          ready: true,
        }),
      ),
    );

    const result = await getQbitCategories();

    expect(result.categories).toHaveLength(1);
    expect(result.categories[0].category).toBe("radarr");
    expect(result.categories[0].instance).toBe("qBit");
    expect(result.categories[0].managedBy).toBe("arr");
    expect(result.categories[0].torrentCount).toBe(3);
    expect(result.ready).toBe(true);
  });
});

// ── getStatus ────────────────────────────────────────────────────────────────

describe("getStatus", () => {
  it("deserializes StatusResponse correctly", async () => {
    server.use(
      http.get("/web/status", () =>
        HttpResponse.json({
          qbitInstances: {},
          arrs: [],
          ready: true,
        }),
      ),
    );

    const result = await getStatus();

    expect(result.qbitInstances).toEqual({});
    expect(result.arrs).toHaveLength(0);
  });
});

// ── getConfig ────────────────────────────────────────────────────────────────

describe("getConfig", () => {
  it("returns plain config when no warning field", async () => {
    const mockConfig = {
      Settings: { LoopSleepTimer: 5 },
      WebUI: { Port: 6969 },
    };
    server.use(http.get("/web/config", () => HttpResponse.json(mockConfig)));

    const result = await getConfig();

    expect(result).toEqual(mockConfig);
  });

  it("unwraps config when response has {warning, config} structure", async () => {
    const mockConfig = { Settings: { LoopSleepTimer: 5 } };
    server.use(
      http.get("/web/config", () =>
        HttpResponse.json({
          warning: { message: "Config version mismatch" },
          config: mockConfig,
        }),
      ),
    );

    const result = await getConfig();

    expect(result).toEqual(mockConfig);
  });
});

// ── updateConfig ─────────────────────────────────────────────────────────────

describe("updateConfig", () => {
  it("sends POST with correct JSON body", async () => {
    let capturedBody: unknown = null;

    server.use(
      http.post("/web/config", async ({ request }) => {
        capturedBody = await request.json();
        return HttpResponse.json({
          status: "ok",
          configReloaded: false,
          reloadType: "none",
          affectedInstances: [],
        });
      }),
    );

    const payload = { changes: { "Settings.LoopSleepTimer": 10 } };
    await updateConfig(payload);

    expect(capturedBody).toEqual(payload);
  });
});

// ── fetchJson error handling ──────────────────────────────────────────────────

describe("fetchJson error handling", () => {
  it("throws error with server error message on non-OK response", async () => {
    server.use(
      http.get("/web/qbit/categories", () =>
        HttpResponse.json({ error: "Service unavailable" }, { status: 503 }),
      ),
    );

    await expect(getQbitCategories()).rejects.toThrow("Service unavailable");
  });

  it("throws generic error on non-OK response without error field", async () => {
    server.use(
      http.get(
        "/web/qbit/categories",
        () =>
          new HttpResponse(null, {
            status: 500,
            statusText: "Internal Server Error",
          }),
      ),
    );

    await expect(getQbitCategories()).rejects.toThrow("500");
  });
});

// ── login ─────────────────────────────────────────────────────────────────────

describe("login", () => {
  it("returns success on 200", async () => {
    server.use(
      http.post("/web/login", () => HttpResponse.json({ success: true })),
    );
    const result = await login({ username: "admin", password: "password" });
    expect(result.success).toBe(true);
  });

  it("throws AuthError with message on 401", async () => {
    server.use(
      http.post("/web/login", () =>
        HttpResponse.json({ error: "Unauthorized" }, { status: 401 }),
      ),
    );
    await expect(
      login({ username: "admin", password: "wrong" }),
    ).rejects.toThrow("Unauthorized");
  });

  it("throws AuthError with SETUP_REQUIRED code on 403", async () => {
    server.use(
      http.post("/web/login", () =>
        HttpResponse.json(
          { error: "Password not set", code: "SETUP_REQUIRED" },
          { status: 403 },
        ),
      ),
    );
    let caught: unknown;
    try {
      await login({ username: "admin", password: "any" });
    } catch (e) {
      caught = e;
    }
    expect(caught).toBeInstanceOf(AuthError);
    expect((caught as AuthError).code).toBe("SETUP_REQUIRED");
    expect((caught as AuthError).message).toBe("Password not set");
  });

  it("thrown error is also an instanceof Error", async () => {
    server.use(
      http.post("/web/login", () =>
        HttpResponse.json({ error: "Unauthorized" }, { status: 401 }),
      ),
    );
    await expect(
      login({ username: "a", password: "b" }),
    ).rejects.toBeInstanceOf(Error);
  });
});

describe("getSession", () => {
  it("uses the cookie and antiforgery token without the legacy shared token", async () => {
    localStorage.setItem("token", "legacy-api-token");
    setCookieSessionMode(true);
    let authHeaders: string | null = null;
    let csrfHeader: string | null = null;
    server.use(
      http.get("/web/session", () =>
        HttpResponse.json({ authenticated: true, csrfToken: "test-csrf" }),
      ),
      http.post("/web/auth/set-password", ({ request }) => {
        authHeaders = request.headers.get("Authorization");
        csrfHeader = request.headers.get("X-CSRF-Token");
        return HttpResponse.json({ success: true });
      }),
    );
    try {
      await expect(getSession()).resolves.toBe(true);
      await setPassword({ username: "admin", password: "example-password" });
      expect(localStorage.getItem("token")).toBeNull();
      expect(authHeaders).toBeNull();
      expect(csrfHeader).toBe("test-csrf");
    } finally {
      setCookieSessionMode(false);
    }
  });
});

// ── getMeta ───────────────────────────────────────────────────────────────────

describe("getMeta", () => {
  it("deserializes MetaResponse auth fields", async () => {
    server.use(
      http.get("/web/meta", () =>
        HttpResponse.json({
          current_version: "6.1.0",
          latest_version: null,
          update_available: false,
          changelog: null,
          current_version_changelog: null,
          changelog_url: null,
          repository_url: "https://github.com/example/torrentarr",
          homepage_url: "https://github.com/example/torrentarr",
          last_checked: null,
          update_state: {
            in_progress: false,
            last_result: null,
            last_error: null,
            completed_at: null,
          },
          installation_type: "binary",
          binary_download_url: null,
          binary_download_name: null,
          binary_download_size: null,
          binary_download_error: null,
          auth_required: true,
          local_auth_enabled: true,
          oidc_enabled: false,
        }),
      ),
    );

    const result = await getMeta();

    expect(result.auth_required).toBe(true);
    expect(result.local_auth_enabled).toBe(true);
    expect(result.oidc_enabled).toBe(false);
    expect(result.current_version).toBe("6.1.0");
    expect(result.update_available).toBe(false);
  });

  it("auth_required false when auth is disabled", async () => {
    server.use(
      http.get("/web/meta", () =>
        HttpResponse.json({
          current_version: "6.1.0",
          latest_version: null,
          update_available: false,
          changelog: null,
          current_version_changelog: null,
          changelog_url: null,
          repository_url: "",
          homepage_url: "",
          last_checked: null,
          update_state: {
            in_progress: false,
            last_result: null,
            last_error: null,
            completed_at: null,
          },
          installation_type: "binary",
          binary_download_url: null,
          binary_download_name: null,
          binary_download_size: null,
          binary_download_error: null,
          auth_required: false,
          local_auth_enabled: false,
          oidc_enabled: false,
        }),
      ),
    );

    const result = await getMeta();

    expect(result.auth_required).toBe(false);
    expect(result.local_auth_enabled).toBe(false);
  });

  it("deserializes url_base when present", async () => {
    server.use(
      http.get("/web/meta", () =>
        HttpResponse.json({
          current_version: "6.12.3",
          latest_version: null,
          update_available: false,
          changelog: null,
          current_version_changelog: null,
          changelog_url: null,
          repository_url: "",
          homepage_url: "",
          last_checked: null,
          update_state: {
            in_progress: false,
            last_result: null,
            last_error: null,
            completed_at: null,
          },
          installation_type: "binary",
          binary_download_url: null,
          binary_download_name: null,
          binary_download_size: null,
          binary_download_error: null,
          auth_required: false,
          local_auth_enabled: false,
          oidc_enabled: false,
          url_base: "/torrentarr",
        }),
      ),
    );

    const result = await getMeta();
    expect(result.url_base).toBe("/torrentarr");
  });

  it("deserializes setup_required when present", async () => {
    server.use(
      http.get("/web/meta", () =>
        HttpResponse.json({
          current_version: "6.1.0",
          latest_version: null,
          update_available: false,
          changelog: null,
          current_version_changelog: null,
          changelog_url: null,
          repository_url: "",
          homepage_url: "",
          last_checked: null,
          update_state: {
            in_progress: false,
            last_result: null,
            last_error: null,
            completed_at: null,
          },
          installation_type: "binary",
          binary_download_url: null,
          binary_download_name: null,
          binary_download_size: null,
          binary_download_error: null,
          auth_required: true,
          local_auth_enabled: true,
          oidc_enabled: false,
          setup_required: true,
        }),
      ),
    );

    const result = await getMeta();

    expect(result.setup_required).toBe(true);
  });
});

// ── getLidarrArtists / getLidarrArtistDetail ────────────────────────────────

describe("getLidarrArtists", () => {
  it("deserializes artists response and encodes category", async () => {
    let requestedUrl = "";
    server.use(
      http.get("/web/lidarr/*/artists", ({ request }) => {
        requestedUrl = new URL(request.url).pathname;
        return HttpResponse.json({
          category: "my lidarr",
          counts: { available: 1, monitored: 2, missing: 1 },
          counts_tracks: { available: 3, monitored: 4, missing: 1 },
          album_total: 2,
          total: 1,
          page: 0,
          page_size: 25,
          artists: [
            {
              artist: {
                id: 1,
                name: "Artist",
                monitored: true,
                albumsMonitored: 2,
                albumsAvailable: 1,
                albumsMissing: 1,
              },
            },
          ],
        });
      }),
    );

    const result = await getLidarrArtists("my lidarr", 0, 25, "beat");

    expect(requestedUrl).toBe("/web/lidarr/my%20lidarr/artists");
    expect(result.artists).toHaveLength(1);
    expect(result.artists[0].artist.name).toBe("Artist");
    expect(result.counts_tracks?.monitored).toBe(4);
  });

  it("throws on non-OK response", async () => {
    server.use(
      http.get("/web/lidarr/*/artists", () =>
        HttpResponse.json({ error: "bad" }, { status: 500 }),
      ),
    );

    await expect(getLidarrArtists("lidarr", 0, 50)).rejects.toThrow();
  });
});

describe("getLidarrArtistDetail", () => {
  it("deserializes artist detail with albums and tracks", async () => {
    server.use(
      http.get("/web/lidarr/*/artist/:id", () =>
        HttpResponse.json({
          category: "lidarr",
          counts: { available: 1, monitored: 2, missing: 1 },
          counts_tracks: { available: 1, monitored: 2, missing: 1 },
          artist: { id: 5, name: "Detail Artist", monitored: true },
          albums: [
            {
              album: { id: 10, title: "Album", monitored: true, hasFile: true },
              tracks: [
                { id: 100, title: "Track", monitored: true, hasFile: true },
              ],
            },
          ],
        }),
      ),
    );

    const result = await getLidarrArtistDetail("lidarr", 5);
    expect(result.artist.name).toBe("Detail Artist");
    expect(result.albums[0].tracks).toHaveLength(1);
  });

  it("throws on 404", async () => {
    server.use(
      http.get("/web/lidarr/*/artist/:id", () =>
        HttpResponse.json({ error: "Artist not found" }, { status: 404 }),
      ),
    );

    await expect(getLidarrArtistDetail("lidarr", 999)).rejects.toThrow();
  });
});

describe("getReadarrAuthors", () => {
  it("deserializes authors response and encodes category", async () => {
    let requestedUrl = "";
    server.use(
      http.get("/web/readarr/*/authors", ({ request }) => {
        requestedUrl = new URL(request.url).pathname;
        return HttpResponse.json({
          category: "my readarr",
          counts: { available: 1, monitored: 2, missing: 1 },
          total: 1,
          page: 0,
          page_size: 25,
          authors: [
            {
              author: {
                id: 1,
                name: "Author",
                monitored: true,
                bookCount: 2,
                booksMonitored: 2,
                booksAvailable: 1,
              },
            },
          ],
        });
      }),
    );

    const result = await getReadarrAuthors("my readarr", 0, 25, "dune");

    expect(requestedUrl).toBe("/web/readarr/my%20readarr/authors");
    expect(result.authors).toHaveLength(1);
    expect(result.authors[0].author.name).toBe("Author");
  });

  it("throws on non-OK response", async () => {
    server.use(
      http.get("/web/readarr/*/authors", () =>
        HttpResponse.json({ error: "bad" }, { status: 500 }),
      ),
    );

    await expect(getReadarrAuthors("readarr", 0, 50)).rejects.toThrow();
  });
});

describe("getReadarrAuthorDetail", () => {
  it("deserializes author detail with books and no tracks", async () => {
    server.use(
      http.get("/web/readarr/*/author/:id", () =>
        HttpResponse.json({
          category: "readarr",
          counts: { available: 1, monitored: 2, missing: 1 },
          author: { id: 5, name: "Detail Author", monitored: true },
          books: [
            {
              book: { id: 10, title: "Book", monitored: true, hasFile: true },
            },
          ],
        }),
      ),
    );

    const result = await getReadarrAuthorDetail("readarr", 5);
    expect(result.author.name).toBe("Detail Author");
    expect(result.books).toHaveLength(1);
    expect((result.books[0] as { tracks?: unknown }).tracks).toBeUndefined();
  });
});

// ── setPassword ───────────────────────────────────────────────────────────────

describe("setPassword", () => {
  it("returns success on 200", async () => {
    server.use(
      http.post("/web/auth/set-password", () =>
        HttpResponse.json({ success: true }),
      ),
    );
    const result = await setPassword({ username: "admin", password: "newpwd" });
    expect(result.success).toBe(true);
  });

  it("throws with server error message on 403", async () => {
    server.use(
      http.post("/web/auth/set-password", () =>
        HttpResponse.json(
          { error: "Set password not allowed" },
          { status: 403 },
        ),
      ),
    );
    await expect(
      setPassword({ username: "admin", password: "newpwd" }),
    ).rejects.toThrow("Set password not allowed");
  });

  it("sends setupToken when provided", async () => {
    let capturedBody: Record<string, unknown> | null = null;
    server.use(
      http.post("/web/auth/set-password", async ({ request }) => {
        capturedBody = (await request.json()) as Record<string, unknown>;
        return HttpResponse.json({ success: true });
      }),
    );
    await setPassword({
      username: "admin",
      password: "newpwd",
      setupToken: "my-setup-token",
    });
    expect(capturedBody?.setupToken).toBe("my-setup-token");
  });
});

// ── AuthError ─────────────────────────────────────────────────────────────────

describe("AuthError", () => {
  it("is an instanceof Error", () => {
    const err = new AuthError("test");
    expect(err).toBeInstanceOf(Error);
  });

  it("preserves code field", () => {
    const err = new AuthError("msg", "SETUP_REQUIRED");
    expect(err.code).toBe("SETUP_REQUIRED");
    expect(err.message).toBe("msg");
    expect(err.name).toBe("AuthError");
  });

  it("code is undefined when not provided", () => {
    const err = new AuthError("msg");
    expect(err.code).toBeUndefined();
  });
});

describe("searchLogs", () => {
  it("deserializes log search matches", async () => {
    server.use(
      http.get("/web/logs/All.log/search", ({ request }) => {
        const url = new URL(request.url);
        expect(url.searchParams.get("q")).toBe("error");
        return HttpResponse.json({
          query: "error",
          truncated: false,
          matches: [
            {
              file: "All.log",
              line: 2,
              text: "error: boom",
              context_before: [],
              context_after: [],
            },
          ],
          files_searched: ["All.log"],
        });
      }),
    );

    const result = await searchLogs("All.log", "error");
    expect(result.matches).toHaveLength(1);
    expect(result.matches[0].text).toContain("error");
  });
});

describe("getQbitOverview", () => {
  it("deserializes overview categories", async () => {
    server.use(
      http.get("/web/qbit/overview", () =>
        HttpResponse.json({
          instances: ["qBit"],
          categories: [
            {
              category: "radarr",
              instance: "qBit",
              managedBy: "arr",
              torrentCount: 1,
              seedingCount: 1,
              truncated: false,
              torrents: [
                {
                  hash: "abc",
                  name: "Movie",
                  size: 1,
                  progress: 1,
                  state: "uploading",
                  category: "radarr",
                },
              ],
            },
          ],
          ready: true,
        }),
      ),
    );

    const result = await getQbitOverview();
    expect(result.ready).toBe(true);
    expect(result.categories[0].torrents[0].name).toBe("Movie");
  });
});

describe("getConfigSchema", () => {
  it("deserializes schema version and sections", async () => {
    server.use(
      http.get("/web/config/schema", () =>
        HttpResponse.json({
          version: 1,
          sections: {
            WebUI: [
              {
                section: "WebUI",
                path: ["Token"],
                key: "Token",
                kind: "password",
                label: "Token",
                default: "",
                comments: "API token",
                required: false,
                secure: true,
                uiExpose: true,
                applyLive: false,
                requiresRestart: true,
              },
            ],
          },
        }),
      ),
    );

    const result = await getConfigSchema();
    expect(result.version).toBe(1);
    expect(result.sections.WebUI[0].key).toBe("Token");
    expect(result.sections.WebUI[0].secure).toBe(true);
  });
});

it("sends Radarr filters without changing the existing call signature", async () => {
  const urls: URL[] = [];
  server.use(
    http.get("/web/radarr/movies/movies", ({ request }) => {
      urls.push(new URL(request.url));
      return HttpResponse.json({
        movies: [],
        total: 0,
        page: 0,
        page_size: 50,
      });
    }),
  );
  await getRadarrMovies("movies", 0, 50, "");
  await getRadarrMovies("movies", 0, 50, "Wanted", {
    missingOnly: true,
    reasonFilter: "Missing",
  });
  expect(urls[0].searchParams.has("has_file")).toBe(false);
  expect(urls[0].searchParams.has("reason")).toBe(false);
  expect(urls[1].searchParams.get("has_file")).toBe("false");
  expect(urls[1].searchParams.get("reason")).toBe("Missing");
  expect(urls[1].searchParams.get("q")).toBe("Wanted");
});

it.each(["", "/torrentarr"])(
  "prefixes all Issues requests exactly once with URL base %s",
  async (base) => {
    setUrlBaseFromMeta(base);
    const requests: string[] = [];
    server.use(
      http.get(/\/web\/issues(?:\/.*)?$/, ({ request }) => {
        requests.push(
          new URL(request.url).pathname + new URL(request.url).search,
        );
        return HttpResponse.json({
          available: true,
          items: [],
          total: 0,
          counts: [],
        });
      }),
    );
    await getIssues({ category: "automation", page: 2 });
    await getIssuesSummary();
    await getIssueDetails(42, 3);
    expect(requests).toEqual([
      `${base}/web/issues?category=automation&page=2`,
      `${base}/web/issues/summary`,
      `${base}/web/issues/42?page=3`,
    ]);
  },
);

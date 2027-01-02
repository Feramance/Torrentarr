# WebUI Authentication

This page describes Torrentarr's WebUI authentication options: token-only, local username/password, and OpenID Connect (OIDC). For a quick overview and links, see [WebUI Configuration](webui.md). For a step-by-step OIDC example with Authentik, see [OIDC with Authentik](webui-oidc-authentik.md).

---

## Overview

- **AuthDisabled = true:** The WebUI and its administrative web endpoints are open. Direct `/api/*` requests still require the configured token. Use this only when another access control, such as a trusted reverse proxy, protects the WebUI.
- **AuthDisabled = false:** Sign in to the WebUI with local credentials or OIDC. API clients can continue to use `Authorization: Bearer <WebUI.Token>` regardless of the browser sign-in method. The WebUI uses a session cookie after sign-in. **Log out** ends the Torrentarr session using `POST /web/logout`.

**New installs:** When Torrentarr runs for the first time and creates the config file (it did not exist before), the generated config has **AuthDisabled = false** and **LocalAuthEnabled = true** by default. The user is shown a welcome screen to create an admin username and password before accessing the rest of the WebUI. Existing configs (file already present) are unchanged and keep **AuthDisabled = true** unless you edit the auth settings.

---

## Settings reference

### AuthDisabled

```toml
AuthDisabled = true
```

**Type:** Boolean
**Default:** `true` when loading an existing config that does not set this key. When Torrentarr creates a new config file (first run, no config existed), the generated config uses `false` so new installs require auth and a one-time username/password setup.

When `true`, browser access and administrative `/web/*` endpoints do not require credentials. The API token does not protect these endpoints. When `false`, unauthenticated browser requests to `/ui` and other protected paths are redirected to the login page unless the request includes a valid Bearer token.

---

### AllowInsecureExposure

When `AuthDisabled = true`, any non-loopback IP bind (including a specific LAN address, not just `0.0.0.0` or `::`) requires `AllowInsecureExposure = true`. Setting it to `false` rejects that configuration at startup and on save. An omitted setting preserves existing configurations with a startup warning. Prefer a loopback bind (`127.0.0.1` or `::1`) or enable authentication. Host must be an IP address, not a hostname such as `localhost`.

---

### LocalAuthEnabled

```toml
LocalAuthEnabled = false
```

**Type:** Boolean
**Default:** `false`

When `true` (and **AuthDisabled** is false), users can log in with a username and password via the login page or `POST /web/login`. Requires **Username** and **PasswordHash** to be set. The password is never stored in config in plain form; it is set via the login page "Set password" or `POST /web/auth/set-password`.

---

### OIDCEnabled

```toml
OIDCEnabled = false
```

**Type:** Boolean
**Default:** `false`

When `true` (and **AuthDisabled** is false), the login page offers "Sign in with OIDC." Requires a **[WebUI.OIDC]** block with **Authority**, **ClientId**, **AdminClaimType**, and **AdminClaimValue**. Confidential clients also require **ClientSecret**.

---

### Username

```toml
Username = ""
```

**Type:** String
**Default:** `""`

Single admin username for local auth. Used with **PasswordHash** when **LocalAuthEnabled** is true. Set via config or when calling the set-password flow.

---

### PasswordHash

```toml
PasswordHash = ""
```

**Type:** String
**Default:** `""`

BCrypt hash of the local-auth password. Never store a plain password in config.

**Setting the password:**

- **First-time:** Leave **PasswordHash** empty and use "Set password" on the login page. For `POST /web/auth/set-password`, send the username and password in JSON and provide the setup credential in the JSON `setupToken` field. Use `TORRENTARR_SETUP_TOKEN` or the configured `WebUI.Token` for bootstrap. Scripts that pass the API token in the URL must move it to the `Authorization: Bearer <token>` header. Setting a password enables local authentication.
- **Reset:** Set the environment variable **TORRENTARR_SETUP_TOKEN** to a secret value. Call `POST /web/auth/set-password` with the same value in the `setupToken` field along with the new username and password. Torrentarr will update the hash in config.

---

### Legacy AuthMode

Older configs may use a single **AuthMode** key instead of **AuthDisabled**, **LocalAuthEnabled**, and **OIDCEnabled**. Torrentarr maps them as follows:

| AuthMode value | AuthDisabled | LocalAuthEnabled | OIDCEnabled |
|----------------|--------------|------------------|-------------|
| `Disabled` | true | false | false |
| `TokenOnly` | false | false | false |
| `Local` | false | true | false |
| `OIDC` | false | false | true |
| Unknown | Configuration rejected; no migration | | |

Torrentarr automatically migrates this key into the three boolean settings during configuration loading. Existing boolean flags take precedence. Unknown values without canonical flags are rejected rather than disabling authentication. The old key is removed from the migrated configuration; the previous file is kept as a migration backup.

---

## [WebUI.OIDC]

When **OIDCEnabled** is true, add a **\[WebUI.OIDC]** table with your identity provider’s settings.

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| **Authority** | string | `""` | IdP issuer URL (no trailing slash). Example: `https://auth.example.com/application/o/torrentarr`. |
| **ClientId** | string | `""` | OAuth2 client id. |
| **ClientSecret** | string | `""` | OAuth2 client secret (required for confidential clients). |
| **Scopes** | string | `"openid profile"` | Space-separated scopes. Include `openid` and any scope that emits the admin claim. |
| **AdminClaimType** | string | `""` | Exact name of the claim the IdP puts in the ID token. |
| **AdminClaimValue** | string | `""` | Exact claim value Torrentarr requires for administrative access. |
| **CallbackPath** | string | `"/signin-oidc"` | Path Torrentarr uses for the OIDC callback. Must match the **redirect URI** configured at the IdP. |
| **RequireHttpsMetadata** | boolean | `true` | Keep `true`. Torrentarr requires HTTPS discovery for OIDC. |

When Torrentarr is behind a reverse proxy, the redirect URI the IdP must allow is the **public** URL, e.g. `https://torrentarr.example.com/signin-oidc` (same scheme, host, and path as users use to reach Torrentarr).

**Running behind a reverse proxy:** Login and set-password rate limiting (and any IP-based logging) use the connection’s remote IP. Behind a reverse proxy (e.g. Nginx, Traefik), that is usually the proxy’s IP, so all clients share one “IP” and rate limiting applies globally. Configure forwarded headers so Torrentarr sees the real client IP: enable `X-Forwarded-For` and `X-Forwarded-Proto` in your proxy, and set the `TORRENTARR_TRUSTED_PROXIES` environment variable to the proxy's IP address as seen by Torrentarr (for example, `TORRENTARR_TRUSTED_PROXIES=192.168.0.240`). Multiple explicit IPs can be comma-separated; both IPv4 and IPv6 addresses are accepted. Set this variable even for a loopback proxy to enable forwarded header processing. Loopback addresses (both IPv4 and IPv6) remain trusted alongside the explicitly configured addresses. Do **not** enter client IPs or use an untrusted open proxy, or request headers could spoof the client IP and protocol. Restart Torrentarr after changing the environment variable.

For a step-by-step example with one IdP, see [OIDC with Authentik](webui-oidc-authentik.md). For Authentik’s OAuth2/OIDC provider details, see the [Authentik OAuth 2.0 provider](https://docs.goauthentik.io/add-secure-apps/providers/oauth2/) documentation.

---

## Config examples

### Auth disabled (loopback only)

```toml
[WebUI]
Host = "127.0.0.1"
AuthDisabled = true
AllowInsecureExposure = false
LocalAuthEnabled = false
OIDCEnabled = false
Token = ""  # Optional; auto-generated at startup if empty
# ... Host, Port, LiveArr, etc.
```

### Local auth only

```toml
[WebUI]
AuthDisabled = false
LocalAuthEnabled = true
OIDCEnabled = false
Username = "admin"
# PasswordHash set via login page or POST /web/auth/set-password
Token = ""
# ...
```

### OIDC only

```toml
[WebUI]
AuthDisabled = false
LocalAuthEnabled = false
OIDCEnabled = true
Token = ""
# ...

[WebUI.OIDC]
Authority = "https://auth.example.com/application/o/myapp"
ClientId = "your-client-id"
ClientSecret = "your-client-secret"
Scopes = "openid profile"
AdminClaimType = "groups"
AdminClaimValue = "torrentarr-admins"
CallbackPath = "/signin-oidc"
RequireHttpsMetadata = true
```

### Local + OIDC

```toml
[WebUI]
AuthDisabled = false
LocalAuthEnabled = true
OIDCEnabled = true
Username = "admin"
# PasswordHash set via set-password flow
Token = ""
# ...

[WebUI.OIDC]
Authority = "https://auth.example.com/application/o/myapp"
ClientId = "your-client-id"
ClientSecret = "your-client-secret"
Scopes = "openid profile"
AdminClaimType = "groups"
AdminClaimValue = "torrentarr-admins"
CallbackPath = "/signin-oidc"
RequireHttpsMetadata = true
```

---

## Upgrading an OIDC deployment

Configure the required admin claim before upgrading and verify that the IdP emits it in the ID token. Keep the IdP application assigned to administrators only. Check the exact HTTPS callback, including any public URL base, then test sign-in and logout through your proxy. Users sign in again after the upgrade. Rotate `WebUI.Token` if an earlier version supplied it to signed-in browsers, and update any API clients using the old token. Framework-dependent installations require a patched .NET runtime (10.0.16 or later).

Torrentarr logout ends the current browser session and closes its event streams. The IdP may still have its own session. Removing IdP access blocks new Torrentarr sign-ins. An already-issued Torrentarr OIDC session can last up to eight hours. Restarting Torrentarr ends existing browser sessions. Changing the sign-in policy ends sessions for the affected sign-in method. Event streams also close when their session expires. Enabling authentication closes streams that were opened anonymously.

## Troubleshooting

### 401 Unauthorized

- **API (`/api/*`):** Ensure the **Token** is set (or was auto-generated at startup). Prefer sending it as `Authorization: Bearer <token>`. The `?token=<token>` query parameter is supported for GET requests only; avoid it on untrusted or shared links, as tokens in URLs can leak via Referer, server logs, and browser history.
- **Browser:** If **AuthDisabled** is false, either log in (local or OIDC) or send the Bearer token. For local auth, ensure **PasswordHash** has been set (via the login page or set-password).
- Clear browser cache and cookies and check logs for auth-related errors.

### OIDC redirect or callback errors

- **Redirect URI:** The URI registered at the IdP must match exactly: same scheme, host, and path as Torrentarr’s public URL (e.g. `https://torrentarr.example.com/signin-oidc`). Include the configured **UrlBase** in the registered public redirect URI. Use a dedicated **CallbackPath** without a trailing slash.
- **Authority:** Use the IdP issuer URL **without** a trailing slash (Torrentarr trims it).
- **HTTPS:** Serve the public challenge and callback over HTTPS and keep the IdP discovery URL on HTTPS. Keep the Torrentarr HTTP listener private and pass the public host and scheme through the trusted proxy.

---

## Deployment and security

- **CORS:** Set `WebUI.CorsAllowedOrigins` to exact HTTP(S) origins, such as `["https://torrentarr.example.com", "http://localhost:5173"]`. Do not include paths, trailing slashes, wildcards, or credentials. Only list origins you trust to administer Torrentarr. Listed origins receive cross-origin access with credentials; an omitted or empty list preserves access from any origin without credentials. The setting appears under Settings → Interface & Access → API access and applies live in both Host and standalone WebUI. Authentication still applies; CORS does not restrict non-browser clients.
- **HTTPS:** Serve Torrentarr over HTTPS. OIDC session cookies always carry the `Secure` attribute.
- **Disabling authentication:** The configuration editor asks for confirmation before changing `AuthDisabled` to true. Confirming edits the draft; save the section to apply it.

---

## Security pass (release checklist)

Before tagging a release, the following are verified:

- **Login:** BCrypt verification runs before username check to avoid timing-based username enumeration; same generic "Unauthorized" on failure. Rate limit: 10 attempts per 15 minutes per IP.
- **Set-password:** Setup token compared with constant-time `TokenEquals`; rate limit: 5 attempts per 15 minutes per IP. No token or password in logs.
- **API token:** Bearer and `?token=` (GET only) compared with constant-time `TokenEquals`. Prefer `Authorization: Bearer`; query token can leak via Referer or server logs.
- **OIDC:** Authorization code flow uses S256 PKCE. The callback validates the IdP response and required admin claim before issuing a session.
- **Cookies:** Browser cookies are HttpOnly and SameSite=Lax. Cookie-authenticated writes require the antiforgery token from `GET /web/session`, sent in `X-CSRF-Token`.
- **Credential access:** `GET /api/token` and `GET /web/token` require the existing bearer credential. A browser session alone cannot read it.
- **Rate limit key:** Uses `Connection.RemoteIpAddress`. When behind a reverse proxy, configure forwarded headers so the client IP is set correctly (see "Running behind a reverse proxy" above).

---

## See also

- [WebUI Configuration](webui.md) — Host, Port, Token, theme, and other WebUI settings
- [OIDC with Authentik](webui-oidc-authentik.md) — Step-by-step Authentik OIDC setup

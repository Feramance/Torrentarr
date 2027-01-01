# Configuration File Reference

This comprehensive guide explains every setting in Torrentarr's `config.toml` configuration file.

---

## Configuration File Location

### Native Installation

```bash
~/config/config.toml           # Linux/macOS
%USERPROFILE%\config\config.toml  # Windows
```

### Docker Installation

```bash
/config/config.toml  # Inside container
```

Mounted from your host at the path specified in your Docker compose/run command.

---

## File Format

Torrentarr uses **TOML** (Tom's Obvious, Minimal Language) for configuration.

**TOML basics:**

```toml
# Comments start with #
key = "value"
number = 42
boolean = true
list = ["item1", "item2", "item3"]

[Section]
nested_key = "nested value"

[[ArrayOfTables]]
name = "first"

[[ArrayOfTables]]
name = "second"
```

---

## Configuration Sections

Torrentarr's configuration is organized into several sections:

1. **[Settings](#settings-section)** - Global Torrentarr settings
2. **[WebUI](#webui-section)** - Web interface configuration
3. **[TorrentClient](#torrentclient-section)** - torrent client connection
4. **[Sonarr-*](#arr-sections)** - Sonarr instance configuration
5. **[Radarr-*](#arr-sections)** - Radarr instance configuration
6. **[Lidarr-*](#arr-sections)** - Lidarr instance configuration

---

## Settings Section

The `[Settings]` section contains global configuration that applies to all Torrentarr operations.

Use `SharedFileFilters` for [named file filter sources](torrents.md#shared-file-filter-lists).
Use `IssueAlertsEnabled`, `IssueAlertsSecretUrl`, and `IssueAlertTypes` to configure
[issue webhook delivery](../webui/issues.md#webhook-alerts).

### Complete Settings Example

```toml
[Settings]
# Internal config schema version - DO NOT MODIFY
ConfigVersion = "7.1.0"

# Logging
ConsoleLevel = "INFO"
Logging = true

# Timers
NoInternetSleepTimer = 15
LoopSleepTimer = 5
SearchLoopDelay = -1

# Special categories
FailedCategory = "failed"
RecheckCategory = "recheck"

# Torrent processing
Tagless = false
IgnoreTorrentsYoungerThan = 180

# Network
PingURLS = ["one.one.one.one", "dns.google.com"]

# FFprobe
FFprobeAutoUpdate = true

# Auto-updates
AutoUpdateEnabled = false
AutoUpdateCron = "0 3 * * 0"
AutoUpdateChannel = "latest"

# Process management
AutoRestartProcesses = true
MaxProcessRestarts = 5
ProcessRestartWindow = 300
ProcessRestartDelay = 5
```

---

### Migration to unified protection

On upgrade, HnR uses only `Protection` settings. Historical fields are migrated and
removed; incomplete downloads at or above their threshold are always preserved.
Existing seed credit is observed afresh. Review the
[migration and rollout details](seeding.md#unified-protection-and-migration)
before resuming automatic maintenance. This schema intentionally supersedes exact
qBitrr HnR field compatibility; old files can be imported but new writes use Protection.

### ConfigVersion

```toml
ConfigVersion = "7.1.0"
```

**Type:** String
**Default:** The schema version supported by the installed Torrentarr build.
**Required:** Yes (managed automatically)

Internal configuration schema version. **DO NOT MODIFY** this value manually. Torrentarr uses it to detect when config migrations are needed. Updated automatically when Torrentarr migrates an older config to the current format.

The numeric **major** of this field follows Torrentarr’s release policy: **one major version ahead of qBitrr’s** (e.g. while qBitrr is on 5.x, Torrentarr’s line is 6.x). It is not meant to equal qBitrr’s package version.

---

### HistoryRetentionDays

`HistoryRetentionDays = 30` keeps worker action history for 30 days by default. Set a positive number of days in General settings or `[Settings]`; changes apply during the next hourly cleanup. Submitted Arr commands are retained until their outcomes can be reconciled or the seven-day evidence window expires; terminal outcomes are retained from completion or expiry. Native recheck acknowledgements are accepted-request history, not completed disk checks, and follow ordinary event retention. History survives restarts and starts collecting after upgrade. The History page, immediately below Logs, filters worker actions and observed item additions, updates, and deletions by worker and action type.

### ConsoleLevel

```toml
ConsoleLevel = "INFO"
```

**Type:** String
**Default:** `"INFO"`
**Options:** `CRITICAL`, `ERROR`, `WARNING`, `NOTICE`, `INFO`, `DEBUG`, `TRACE`

Controls logging verbosity. Higher levels include all lower levels.

**Level descriptions:**

- `CRITICAL` - Only fatal errors
- `ERROR` - Errors that need attention
- `WARNING` - Warnings and errors
- `NOTICE` - Important notices, warnings, and errors
- `INFO` - **(Recommended)** General information
- `DEBUG` - Detailed debugging information
- `TRACE` - Very verbose, traces all operations

**Recommendation:** Start with `INFO`. Switch to `DEBUG` when troubleshooting.

---

### Logging

```toml
Logging = true
```

**Type:** Boolean
**Default:** `true`

Enable or disable logging to files. When enabled, logs are written to:

- Native: the resolved configuration data directory's `logs/` subdirectory
- Docker: `/config/logs/`

**Log files created:**

- `all-YYYYMMDD.log` - Combined events
- `torrentarr-YYYYMMDD.log` - Host and embedded WebUI
- `webui-YYYYMMDD.log` - Standalone WebUI
- `worker-<safe-name>-YYYYMMDD.log` - Per-worker stream
- `freespace-YYYYMMDD.log` - Free-space decisions

**Recommendation:** Keep enabled for troubleshooting.

---

### Client download paths and free-space monitors

Download roots and space protection are configured per torrent client, outside `[Settings]`:

```toml
[TorrentClient.local]
Type = "qbittorrent"
Host = "localhost"
Port = 8080
DownloadPath = "/downloads"
TorrentScanIntervalSeconds = 30
AutoResume = true
FreeSpace = [
  { Path = "/data/downloads", Enabled = true, Limit = "50G" },
  { Path = "/data/archive", Enabled = false, Limit = "100G" }
]

[[TorrentClient.local.Maintenance.PathMappings]]
ClientPath = "/downloads"
LocalPath = "/data/downloads"
```

`DownloadPath` is the default root **as seen by the client**, used when creating missing categories. Existing category paths are preserved. Monitor `Path` values are absolute paths **as seen by Torrentarr**; mounts must already exist. Path mappings translate between these views without moving files.

Recycling requires explicit mappings for every configured client's file-reference inventory, including when client and Torrentarr paths are identical. A missing mapping keeps affected cleanup pending; it does not indicate a worker crash. For a shared `/downloads` mount visible at the same path in both containers:

```toml
[[TorrentClient.local.Maintenance.PathMappings]]
ClientPath = '/downloads'
LocalPath = '/downloads'
```

Use this example instead of the mapping above when both paths match. For Docker, `LocalPath` is the path **inside Torrentarr's container**, not the host path. Verify the mounted directory and permissions before saving; a mapping does not create a mount. Config reload applies saved mappings on the next worker cycle, which can then perform previously blocked recycling after fresh protection and file-reference checks.

New clients have no monitors. New monitor rows start disabled with a `10G` limit. Limits accept nonnegative bytes or K/M/G/T suffixes (powers of 1024); use `Enabled = false` to disable a row. Duplicate paths are rejected, while temporarily unavailable paths may still be saved.

`AutoResume` defaults to `true` for each torrent client and takes effect immediately on configuration changes and startup. Eligible manual pauses can resume; disabling it preserves paused torrents. Ignored torrents and storage, identity and tracker protection holds always take precedence. Free-space monitoring is configured separately. An explicit legacy `Settings.AutoPauseResume` value is carried into this setting during migration. Automatic paused-torrent repair also skips a verified free-space-attributed pause while that hold is active; a reviewed one-time recheck remains available. A prior unverified recheck receipt is preserved until fresh recovery evidence is available.

`TorrentScanIntervalSeconds` accepts only 5, 15, 30, 60, 90, or 120 seconds; new clients default to 30. Arr and qBit-only torrent processing, tracker sorting, failed/recheck handling, and routine protection inspections follow this per-client interval. Free space checks use the shortest interval among clients sharing each filesystem. Independent filesystems keep separate deadlines. Scans run immediately at startup; configuration changes and client reconnections can wake processing early. Each loop runs sequentially and skips missed ticks; slow operations and error backoff can delay scans. Fresh safety checks and manual actions may run between scans.

Exactly one Host-managed `FreeSpaceManager` reads the client inventories and allocates space per shared filesystem. Clients and paths on the same storage share one budget and the largest enabled reserve. Remaining active unmanaged downloads consume that budget too. Managed downloads are evaluated globally oldest first by added date, reserving each torrent's remaining bytes once, and only downloads that do not fit are paused.

Unavailable enabled paths pause affected managed downloads and withhold resumes; healthy independent storage continues. Unavailable clients do not count toward committed downloads and are re-evaluated after reconnecting. The configured reserve stays in effect. Unresolved active download paths on reachable clients still withhold resumes. An enabled monitor can resume suitable manually paused incomplete torrents; use the ignored tag to keep an individual torrent paused. Disabling or removing a monitor stops its automatic pauses and resumes. Previously submitted actions still reconcile against fresh client observations, including downloads that complete between scans; disabling monitoring does not submit a new resume. Changes apply on the next processing cycle.

#### Migration to 6.20.3

Clients missing `TorrentScanIntervalSeconds` inherit the nearest allowed interval from the saved `Settings.LoopSleepTimer`. Values above 120 map to 120, below 5 to 5, and ties select the longer interval. Explicit valid values are preserved; unsupported explicit values are rejected. Migration saves `config.toml.bak` before persisting the result. New clients default to 30 seconds regardless of the database refresh interval.

#### Migration to 6.20.2

Maintenance remains the canonical per-client configuration and all existing tools remain supported. Configure them under **Maintenance**. Existing maintenance values, scopes, limits, outcomes, and schedules are preserved. Interim Storage and Recovery values fill only missing maintenance settings. Explicit daily cleanup becomes equivalent per-operation scheduling, without enabling unrelated tools. Schema 6.20.2 changes session execution modes to Manual while preserving their schedules. See [Maintenance configuration](maintenance.md).

#### Migration to 6.19.0

The old global `CompletedDownloadFolder`, `FreeSpace`, `FreeSpaceFolder`, `AutoPauseResume`, and `FreeSpaceThresholdGB` fields are migrated automatically, backed up to `config.toml.bak`, and removed from the saved file. Existing per-client values take precedence, including an explicitly empty monitor list.

For one client, a missing download root inherits the old completed folder (reverse-mapped only when unambiguous). The monitor uses the old free-space folder, completed folder, then mapped client download path. The old limit and disabled state are preserved. With multiple clients, explicit client paths are used; ambiguous paths remain disabled and produce warnings for review. Migration does not create path mappings. Migration notices are saved under each client’s `Migration.Notices` for reference. The Issues view reports current configuration failures, including legacy environment overrides that cannot be mapped. Missing mappings required for recycling and invalid/inaccessible configured mapping roots also create issues before cleanup is attempted; those issues resolve after correction.

Legacy `TORRENTARR_SETTINGS_*` environment overrides and their `QBITRR_SETTINGS_*` aliases still apply at runtime through equivalent conversion, without being written to disk. Explicitly empty primary variables suppress their aliases.

---

### NoInternetSleepTimer

```toml
NoInternetSleepTimer = 15
```

**Type:** Integer (seconds)
**Default:** `15`

How long normal processing waits before retrying a failed connectivity check.
A reachable qBittorrent API can satisfy the gate; otherwise Torrentarr probes
`PingURLS`. Failed probes do not prove an internet outage. Search-only Arr
workers are not delayed by this gate.

**Recommendation:** `15` for quick recovery, `60` for slower connections.

---

### LoopSleepTimer — Database refresh interval

```toml
[Settings]
LoopSleepTimer = 3600  # Refresh the Arr catalog into SQLite once an hour

[TorrentClient.local]
TorrentScanIntervalSeconds = 30
```

**Type:** Integer or duration (seconds)
**Default:** `5`

Controls periodic Arr catalog synchronization into SQLite. It does not control torrent scans, free space protection, tracker sorting, failed/recheck processing, or search dispatch. Pause attribution, import results, recovery state, and search progress are persisted immediately when actions occur. Catalog sync runs at startup and after configuration changes, then follows this interval.

Search dispatch uses each Arr instance's `EntrySearch.SearchRequestsEvery`; nonpositive values permit continuous searches with a five-second dispatch floor. `SearchLoopDelay` remains the delay between individual search commands. RSS, refresh-download commands, connection recovery, maintenance schedules, and failure backoff retain their own timing.

---

### SearchLoopDelay

```toml
SearchLoopDelay = -1
```

**Type:** Integer (seconds)
**Default:** `-1` (uses 30 seconds)

Controls the delay **between individual search commands** when processing a batch of searches within a single search loop.

**How it works:**
- When set to `-1` (default): Uses 30 seconds between each search command
- When set to a positive value: Uses that many seconds between each search command
- Applies to both missing media searches and request searches (Overseerr/Ombi)

**Use cases:**
- **Default (`-1`)**: Recommended for most setups - 30 second delay prevents overwhelming indexers
- **Lower values (5-15)**: For faster request processing with high-quality indexers
- **Higher values (60-120)**: For limited indexer API calls or rate-limited trackers

**Example:**
If you have 10 missing movies to search:
- `SearchLoopDelay = -1` → 30 seconds between each movie search (5 minutes total)
- `SearchLoopDelay = 10` → 10 seconds between each movie search (1.7 minutes total)
- `SearchLoopDelay = 60` → 60 seconds between each movie search (10 minutes total)

!!! warning "Indexer Rate Limits"
    Setting this too low may trigger indexer rate limits. Most indexers allow 5-10 API calls per second, but spacing searches prevents hitting these limits.

**Recommendation:** Keep at `-1` for the default 30-second delay, or adjust based on your indexer's rate limits.

---

### FailedCategory

```toml
FailedCategory = "failed"
```

**Type:** String
**Default:** `"failed"`

Exact native qBittorrent category for requesting automatic removal of a failed torrent. A blank value disables it. It must differ from RecheckCategory and ordinary Arr/client-managed category names.

**How to use:**

1. In qBittorrent, move a torrent to this category
2. Torrentarr detects it on next loop
3. Torrentarr checks removal eligibility, including configured seeding and HnR protection, data sharing, and recycle safety
4. If allowed, Torrentarr removes the torrent according to the applicable safe-removal policy; otherwise it retains it. Moving a torrent here does not itself blocklist the Arr item or trigger a replacement search.

**Use cases:**

- Fake/corrupt files
- Wrong content
- Manual intervention needed

---

### RecheckCategory

```toml
RecheckCategory = "recheck"
```

**Type:** String
**Default:** `"recheck"`

Exact native qBittorrent category for requesting a torrent recheck. A blank value disables it. It must differ from FailedCategory and ordinary Arr/client-managed category names.

**How to use:**

1. Move torrent to this category in qBittorrent
2. Torrentarr requests a native recheck when the client supports it and current safety and eligibility checks pass
3. The torrent remains in this category until you move it back; Torrentarr does not repeatedly recheck an unchanged torrent already handled.

**Use cases:**

- Fix "missing files" errors
- After restoring from backup
- After moving download location

---

### Tagless

```toml
Tagless = false
```

**Type:** Boolean
**Default:** `false`

**Advanced feature:** Manage torrents without requiring Arr tags.

When `false` (default):

- Torrentarr uses both category and tags to identify torrents
- More reliable
- Recommended

When `true`:

- Torrentarr uses only categories
- Useful if Arr doesn't apply tags consistently
- May cause conflicts if multiple Arr instances share categories

**Recommendation:** Keep `false` unless you have specific tagging issues.

---

### IgnoreTorrentsYoungerThan

```toml
IgnoreTorrentsYoungerThan = 180
```

**Type:** Integer (seconds)
**Default:** `180` (3 minutes)

Ignore torrents newer than this age for certain operations.

**Applies to:**

- `FailedCategory` processing
- `RecheckCategory` processing
- Some health checks

**Why?**

- Torrents need time to start
- Prevents false "stalled" detection
- Allows metadata to load

**Recommendations:**

- `180` - **(Default)** 3 minutes
- `120` - 2 minutes (faster)
- `300` - 5 minutes (more conservative)

---

### PingURLS

```toml
PingURLS = ["one.one.one.one", "dns.google.com"]
```

**Type:** Array of strings
**Default:** `["one.one.one.one", "dns.google.com"]`

Hosts to probe for the connectivity gate used by normal processing.
Search-only Arr workers use their configured Arr and search dependencies directly:
an unreachable probe target does not stop local catalog polling or searches.

**Requirements:**

- Must be reliable, always-online services
- Must respond to ICMP pings or HTTP
- Must tolerate frequent pings

**Examples:**

```toml
# Cloudflare and Google DNS
PingURLS = ["one.one.one.one", "dns.google.com"]

# Alternative DNS providers
```

```toml
PingURLS = ["1.1.1.1", "8.8.8.8", "9.9.9.9"]

# Mix of services
```

```toml
PingURLS = ["cloudflare.com", "google.com", "github.com"]
```

**Recommendation:** Keep at least 2 URLs for redundancy.

---

### FFprobeAutoUpdate

```toml
FFprobeAutoUpdate = true
```

**Type:** Boolean
**Default:** `true`

Automatically download and update FFprobe binary for media file validation.

When `true`:

- Torrentarr downloads FFprobe from https://ffbinaries.com/downloads
- Automatically updates to latest version
- Stored in config directory (e.g. `~/config/` or `./config/`); ffprobe path can be configured if needed

When `false`:

- You must provide your own FFprobe binary
- Place in config directory or system PATH (e.g. `~/config/` or `ffprobe` on PATH)

**Recommendation:** Keep `true` for automatic management.

---

### AutoUpdateEnabled

```toml
AutoUpdateEnabled = false
```

**Type:** Boolean
**Default:** `false`

Enable automatic Torrentarr updates on a schedule.

When `true`:

- Torrentarr checks for updates on schedule (see `AutoUpdateCron`)
- Downloads and installs latest version
- Restarts automatically
- Logs update in `torrentarr-YYYYMMDD.log`

**Supported installation methods:**

- ✅ Native / binary (cron-driven apply downloads GitHub release asset)
- ⚠️ Docker (prefer `docker pull` / Watchtower; in-container apply is optional)
- ⚠️ `dotnet run` / dev trees (update manually)

**Recommendation:** For Docker, prefer image updates. For native installs, cron apply is optional; always back up config before enabling.

---

### AutoUpdateChannel

```toml
AutoUpdateChannel = "latest"
```

**Type:** String
**Default:** `"latest"`
**Allowed:** `"latest"` | `"stable"` | `"nightly"`

Which GitHub release Torrentarr considers when checking for updates:

- **`latest`** — newest GitHub release, including weekly dependency `[build]` tags.
- **`stable`** — newest patch/minor/major release (skips prereleases and weekly `X.Y.Z-N` builds with `N > 1`; same rule as Docker `:stable`). `X.Y.Z` and `X.Y.Z-1` stay eligible.
- **`nightly`** — check and log only; **do not** download or apply binaries.

Source / `dotnet run` builds never apply binaries (`TORRENTARR_SOURCE_BUILD` / `QBITRR_SOURCE_BUILD`, a `.git` tree, or an unpublished `bin/Debug|Release` entry assembly).

Environment: `TORRENTARR_SETTINGS_AUTO_UPDATE_CHANNEL` (alias `QBITRR_SETTINGS_AUTO_UPDATE_CHANNEL`).

---

### AutoUpdateCron

```toml
AutoUpdateCron = "0 3 * * 0"
```

**Type:** String (cron expression)
**Default:** `"0 3 * * 0"` (Sundays at 3:00 AM)

Cron schedule for automatic updates (when `AutoUpdateEnabled = true`).

**Cron format:**

```
┌─ minute (0-59)
│ ┌─ hour (0-23)
│ │ ┌─ day of month (1-31)
│ │ │ ┌─ month (1-12)
│ │ │ │ ┌─ day of week (0-6, 0=Sunday)
│ │ │ │ │
* * * * *
```

**Examples:**

```toml
# Every Sunday at 3:00 AM
AutoUpdateCron = "0 3 * * 0"

# Every day at 2:00 AM
```

```toml
AutoUpdateCron = "0 2 * * *"

# Every Monday at 4:30 AM
```

```toml
AutoUpdateCron = "30 4 * * 1"

# First day of month at midnight
```

```toml
AutoUpdateCron = "0 0 1 * *"
```

**Tools:** Use [crontab.guru](https://crontab.guru) to validate expressions.

---

### AutoRestartProcesses

```toml
AutoRestartProcesses = true
```

**Type:** Boolean
**Default:** `true`

Automatically restart crashed worker processes.

When `true`:

- Crashed Arr manager processes restart automatically
- Subject to restart limits (see below)
- Prevents infinite crash loops

When `false`:

- Crashed processes stay down
- Only logs failures
- Requires manual intervention

**Recommendation:** Keep `true` for automatic recovery.

---

### MaxProcessRestarts

```toml
MaxProcessRestarts = 5
```

**Type:** Integer
**Default:** `5`

Maximum restart attempts per process within `ProcessRestartWindow`.

**How it works:**

- Process crashes
- Torrentarr restarts it after `ProcessRestartDelay`
- If process crashes `MaxProcessRestarts` times within `ProcessRestartWindow`:
  - Auto-restart disabled for that process
  - Manual intervention required

**Recommendation:** `5` is safe. Increase if you have intermittent issues.

---

### ProcessRestartWindow

```toml
ProcessRestartWindow = 300
```

**Type:** Integer (seconds)
**Default:** `300` (5 minutes)

Time window for tracking restart attempts.

**Example:**

- `MaxProcessRestarts = 5`
- `ProcessRestartWindow = 300`
- If a process restarts 5 times within 5 minutes, auto-restart stops

**Recommendation:** `300` (5 minutes) prevents crash loops while allowing recovery.

---

### ProcessRestartDelay

```toml
ProcessRestartDelay = 5
```

**Type:** Integer (seconds)
**Default:** `5`

Wait time before attempting to restart a crashed process.

**Why wait?**

- Gives system time to recover
- Prevents immediate re-crash
- Allows logs to flush

**Recommendation:** `5` is sufficient. Increase if processes crash immediately after restart.

---

## WebUI Section

The `[WebUI]` section configures Torrentarr's web interface.

### Complete WebUI Example

```toml
[WebUI]
Host = "0.0.0.0"
Port = 6969
Token = ""
AuthDisabled = true
LocalAuthEnabled = false
OIDCEnabled = false
Username = ""
PasswordHash = ""
LiveArr = true

Theme = "Dark"
ViewDensity = "Comfortable"

# Optional: when OIDCEnabled = true
# [WebUI.OIDC]
# Authority = "https://auth.example.com/application/o/myapp"
# ClientId = "your-client-id"
# ClientSecret = "your-client-secret"
# Scopes = "openid profile"
# CallbackPath = "/signin-oidc"
# RequireHttpsMetadata = true
```

---

### Host

```toml
Host = "0.0.0.0"
```

**Type:** String (IP address)
**Default:** `"0.0.0.0"`

IP address the WebUI listens on.

**Options:**

- `0.0.0.0` - **(Default)** Listen on all interfaces
- `127.0.0.1` - Localhost only (secure, but can't access remotely)
- Specific IP - Listen on one network interface

**Recommendation:** `0.0.0.0` for Docker, `127.0.0.1` + reverse proxy for native.

---

### Port

```toml
Port = 6969
```

**Type:** Integer
**Default:** `6969`

TCP port for the WebUI.

**Access:** `http://<host>:<port>/ui`

**Examples:**

```toml
Port = 6969   # http://localhost:6969/ui
```

```toml
Port = 8080   # http://localhost:8080/ui
```

```toml
Port = 443    # https://localhost:443/ui (with reverse proxy)
```

---

### Token

```toml
Token = ""
```

**Type:** String
**Default:** `""` (empty, no authentication)

Bearer token for API authentication.

When **empty:**

- WebUI and API are publicly accessible
- No authentication required

When **set:**

- All `/api/*` endpoints require authentication
- Must include `Authorization: Bearer` header in requests

**Setting up authentication:**

```toml
[WebUI]
Token = "my-secret-token-12345"
```

**Using authenticated API:**

```bash
curl -H "Authorization: Bearer my-secret-token-12345" \
  http://localhost:6969/api/processes
```

**Recommendation:** Set a token if Torrentarr is accessible from the internet.

---

### AuthDisabled, LocalAuthEnabled, OIDCEnabled

**Type:** Boolean
**Defaults:** `AuthDisabled = true`, `LocalAuthEnabled = false`, `OIDCEnabled = false`

Control whether browser users must log in (local username/password and/or OIDC) or can access with token only. See [WebUI Authentication](webui-authentication.md) for full authentication options and [OIDC with Authentik](webui-oidc-authentik.md) for an example IdP setup.

---

### Username, PasswordHash

**Type:** String
**Defaults:** `""`

Used for local auth when **LocalAuthEnabled** is true. **PasswordHash** stores only the hashed password (set via login page or `POST /web/auth/set-password`). See [WebUI Authentication](webui-authentication.md).

---

### OIDC ([WebUI.OIDC])

Optional table when **OIDCEnabled** is true. Keys: **Authority**, **ClientId**, **ClientSecret**, **Scopes**, **CallbackPath**, **RequireHttpsMetadata**. See [WebUI Authentication](webui-authentication.md) for full authentication and [OIDC with Authentik](webui-oidc-authentik.md) for an example IdP setup.

---

### LiveArr

```toml
LiveArr = true
```

**Type:** Boolean
**Default:** `true`

Enable live updates in Arr views (Radarr/Sonarr/Lidarr tabs).

When `true`:

- Real-time status updates
- Progress bars update live
- No manual refresh needed

When `false`:

- Static snapshots
- Must manually refresh page
- Lower resource usage

**Recommendation:** Keep `true` for best UX.

---

### Catalog grouping

Sonarr and Lidarr catalogs always browse as series and artist rows (qBitrr 5.14). The obsolete `GroupSonarr` / `GroupLidarr` keys are stripped on load and are not written back.

---

### Theme

```toml
Theme = "System"
```

**Type:** String
**Default:** `"System"`
**Options:** `System`, `Light`, `Dark`, `Midnight`

WebUI color theme. System follows the operating system preference; Midnight uses a black background.

- `Dark` - Dark mode (easier on eyes)
- `Light` - Light mode (better in bright environments)

**Note:** Users can toggle theme in the WebUI itself. This sets the default.

---

## TorrentClient Section

Each `[TorrentClient.<id>]` section configures a torrent client; `qBit` is an example ID.

### Complete qBit Example

```toml
[TorrentClient.qBit]
Disabled = false
DownloadPath = "/data/downloads"
FreeSpace = [{ Path = "/data/downloads", Enabled = true, Limit = "10G" }]
Host = "localhost"
Port = 8080
UserName = "admin"
Password = "adminpass"
```

`[TorrentClient.<id>]` supports `AuthMode` and `APIKey`.
The default authentication mode is `legacy`. [API key authentication](qbittorrent.md#api-key-authentication)

See [retirement guards](seeding.md#retirement-guards) for client seeding defaults
and category overrides, and [library-aware hardlink auditing](maintenance.md#library-aware-hardlink-auditing)
for root-based storage settings.

---

## Arr Sections

Arr sections follow the naming pattern `[<Type>-<Name>]`:

- `[Radarr-Movies]`
- `[Sonarr-TV]`
- `[Lidarr-Music]`
- `[Readarr-Books]`

Bare type names such as `[Radarr]` are also supported. Arr instance names must
use only ASCII letters, numbers, underscores, and hyphens; names are unique
without regard to case. The section name determines the Arr type, so an
explicit Type value cannot name a different application. Correct an invalid
legacy section name before startup; Torrentarr does not rename its stored state
or worker artifacts automatically.

Each Arr instance has its own section with subsections for:

- `[<Type>-<Name>.EntrySearch]` - Automated searching, including [pacing, library gates, and quiet hours](search/index.md#proactive-search-pacing)
- `[<Type>-<Name>.EntrySearch.Overseerr]` - Request integration (Radarr/Sonarr only)
- `[<Type>-<Name>.Torrent]` - Torrent management, including [shared filters](torrents.md#shared-file-filter-lists), [stall safeguards](torrents.md#qbittorrent-stall-safeguards), and [failed torrent handling](torrents.md#import-rejection-and-deferred-removal)
- `[<Type>-<Name>.Torrent.SeedingMode]` - Seeding configuration
- `[[Trackers]]` with `ArrInstances` - Per-integration tracker rules

For complete Arr configuration documentation:

- [Radarr Configuration](arr/radarr.md)
- [Sonarr Configuration](arr/sonarr.md)
- [Lidarr Configuration](arr/lidarr.md)
- [Readarr Configuration](arr/readarr.md)

---

## Configuration Best Practices

### 1. Start with Example Config

```bash
# Generate example config
torrentarr --gen-config

# Copy to config location
cp config.example.toml ~/config/config.toml
```

---

### 2. Config file path (environment)

To point Torrentarr at a specific config file (e.g. in Docker):

```bash
# Path to config.toml file (QBITRR_CONFIG is also accepted)
export TORRENTARR_CONFIG=/config/config.toml
```

`TORRENTARR_OVERRIDES_DATA_PATH` (alias `QBITRR_OVERRIDES_DATA_PATH`) overrides the database/logs directory. `TORRENTARR_OVERRIDES_SEARCH_ONLY` / `TORRENTARR_OVERRIDES_PROCESSING_ONLY` (and `QBITRR_*` aliases) force search-only or processing-only mode.

Torrentarr also supports a small set of `TORRENTARR_SETTINGS_*` (with `QBITRR_SETTINGS_*` aliases) and `TORRENTARR_CLIENT_<ID>_*` overrides. See [Environment Variables](environment.md).

---

### 3. Validate Your Config

Check for syntax errors with an online TOML validator (e.g. https://www.toml-lint.com/) or by starting Torrentarr and checking logs for config parse errors.

---

### 4. Backup Your Config

```bash
# Before major changes
cp ~/config/config.toml ~/config/config.toml.backup

# Automated backup (cron)
0 0 * * * cp ~/config/config.toml ~/config/config.toml.$(date +\%Y\%m\%d)
```

---

### 5. Version Control

```bash
# Initialize git repo
cd ~/config
git init
git add config.toml
git commit -m "Initial config"

# Track changes
git diff  # See what changed
git commit -am "Adjusted stall delay"
```

---

### 6. Security

**Sensitive data in config:**

```toml
# DON'T commit these to public repos
APIKey = "your-secret-key"
Password = "your-password"
Token = "your-token"
```

**Use the WebUI Config Editor or edit config.toml for secrets.** Torrentarr does not support per-key environment variable overrides; store secrets in `config.toml` with restricted file permissions or use the WebUI.

---

### 7. Documentation

Add comments to your config:

```toml
[Radarr-4K]
# Separate instance for 4K movies
# Uses higher quality profile and longer ETAs
MaximumETA = 172800  # 48 hours for large 4K files
```

---

## Troubleshooting Config Issues

### Config Not Loading

**Symptoms:** Torrentarr uses defaults or doesn't start

**Solutions:**

1. **Check file location:**
   ```bash
   # Native
   ls -l ~/config/config.toml

   # Docker
   docker exec torrentarr ls -l /config/config.toml
   ```

2. **Check file permissions:**
   ```bash
   chmod 644 ~/config/config.toml
   ```

3. **Validate TOML syntax:**
   Use an online TOML validator (e.g. https://www.toml-lint.com/) or start Torrentarr and check logs for config parse errors.

---

### Invalid Value Errors

**Symptoms:** "Invalid value for X" errors in logs

**Solutions:**

1. **Check data types:**
   ```text
   # Wrong
   Port = "6969"  # String

   # Right
   Port = 6969    # Integer
   ```

2. **Check enums:**
   ```text
   # Wrong
   ConsoleLevel = "info"

   # Right
   ConsoleLevel = "INFO"
   ```

---

### Changes Not Applied

**Symptoms:** Modified config not taking effect

**Solution:** Restart Torrentarr after config changes:

```bash
# Native
torrentarr --restart

# Docker
docker restart torrentarr

# Systemd
sudo systemctl restart torrentarr
```

---

### Missing Required Values

**Symptoms:** "Missing required config key" errors

**Solution:** Check these are set:

```toml
[TorrentClient.qBit]
Host = "localhost"  # Required
DownloadPath = "/path/to/downloads"  # Client-side root for category creation
```

---

## Complete Minimal Config

Absolute minimum configuration to get started:

```toml
[Settings]
ConfigVersion = "7.1.0"

[WebUI]
Host = "0.0.0.0"
Port = 6969

[TorrentClient.qBit]
Disabled = false
DownloadPath = "/data/downloads"
FreeSpace = [{ Path = "/data/downloads", Enabled = true, Limit = "10G" }]
Host = "localhost"
Port = 8080
UserName = "admin"
Password = "adminpass"

[Radarr-Movies]
Managed = true
URI = "http://localhost:7878"
APIKey = "your-radarr-api-key"
Category = "radarr-movies"
ReSearch = true
```

---

## Advanced/Hidden Settings

These configuration options exist but are not generated by `torrentarr --gen-config` because they are intended for advanced troubleshooting only.

### Settings.ProcessSpawnTimeoutSeconds

```toml
[Settings]
ProcessSpawnTimeoutSeconds = 60  # Increase if slow storage
```

**Type:** Integer (seconds)
**Default:** 30 seconds
**Added manually to config**

Timeout for spawning Arr instance worker processes during startup.

**When to adjust:**

- Slow disk I/O (network storage, HDD)
- High system load during startup
- Database on slow filesystem

**Behavior:**

- If process doesn't spawn within timeout, startup fails with error
- Increase if seeing "Process spawn timed out" errors
- Do NOT set below 10 seconds

**Default is usually sufficient** - only adjust if experiencing startup timeouts.

---

## Edge Case Behaviors

### Infinite Retry Loops

Torrentarr uses infinite retry loops in specific scenarios for reliability:

#### Quality Profile Fetching (Startup)

**Location:** Torrentarr.Infrastructure (Arr worker services)
**Behavior:** Retries forever until Arr responds with quality profiles

**Retry Strategy:**

- Network errors: Immediate retry
- Server errors: Wait 5 minutes, retry
- Unexpected errors: Give up

**Why:** Quality profiles are required for proper operation. Startup blocks until available.

**Impact:** Startup can hang if Arr is persistently unavailable. Check Arr logs if this occurs.

#### Search Command Posting

**Location:** Torrentarr.Infrastructure (Arr worker services)
**Behavior:** Retries search API call until network succeeds

**Retry Strategy:**

- ChunkedEncodingError: Retry immediately
- ContentDecodingError: Retry immediately
- ConnectionError: Retry immediately
- JSONDecodeError: Retry immediately

**Why:** Ensures search commands are never lost due to transient network issues.

**Impact:** Search processing pauses during Arr downtime but resumes automatically when Arr recovers.

**Note:** `Searched=True` only set AFTER successful API call, so failed searches are retried.

---

## Implementation Details (Not User-Configurable)

### Database WAL Checkpoint

The Host runs a scheduled WAL checkpoint and integrity check. Database recovery
requires stopping the Host and workers.

See [Database Troubleshooting](../troubleshooting/database.md) for details on manual database maintenance.

### TAGLESS Mode Exception

When `Settings.Tagless = true`, Torrentarr emulates tags using database entries EXCEPT for the special `Torrentarr-ignored` tag, which still uses a real qBittorrent tag.

**Why:** The ignore functionality requires a real tag to prevent Torrentarr from processing marked torrents.

**This is intentional design**, not a bug.

---

## See Also

- [Getting Started Guide](../getting-started/index.md)
- [qBittorrent Configuration](qbittorrent.md)
- [Radarr Configuration](arr/radarr.md)
- [Sonarr Configuration](arr/sonarr.md)
- [Lidarr Configuration](arr/lidarr.md)
- [Readarr Configuration](arr/readarr.md)
- [Troubleshooting](../troubleshooting/index.md)

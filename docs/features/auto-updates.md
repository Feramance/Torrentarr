# Auto-Updates

Torrentarr can check [GitHub Releases](https://github.com/Feramance/Torrentarr/releases) for newer versions and, when enabled, **download and apply** a matching **self-contained binary** for the current OS/architecture. Docker deployments should normally be updated by **refreshing the image** (Watchtower, `docker pull`, etc.), not by relying on in-container binary replacement.

---

## Overview

When auto-update runs it:

1. **Checks** the GitHub API for the latest release (cached for about one hour unless forced).
2. **Compares** the published version to the running build.
3. **Applies** an update by downloading the release asset, replacing the running executable, and restarting the process (same mechanism as **Install update** in the WebUI).

`GET /web/meta` (and `GET /api/meta`) report `installation_type` as `"binary"` and include `update_available`, `binary_download_url`, and apply state. Manual and scheduled installation both require a newer release on the currently selected channel; switching to a channel with an older release will not downgrade the running installation. Available manual download links remain visible.

!!! note "What is supported"
    - **Native / binary installs:** Scheduled check + apply when `AutoUpdateEnabled = true`, or manual/WebUI **Install update**.
    - **Docker:** Prefer **Watchtower**, **compose pull**, or your orchestrator. In-container apply is fragile (layers reset on recreate); keep `AutoUpdateEnabled = false` unless you know you want it.
    - **Running from `dotnet run` / unpublished builds:** Treat updates as **manual** (pull latest, rebuild, or use a release binary).

---

## Configuration

Auto-updates are configured under `[Settings]` in `config.toml`:

```toml
[Settings]
# Enable the cron-driven update worker (Host only)
AutoUpdateEnabled = false

# Cron expression (UTC), 5 fields: minute hour day-of-month month day-of-week
AutoUpdateCron = "0 3 * * 0"

# Channel: latest (newest GitHub release, including weekly builds), stable (patch/minor/major only, same as Docker :stable), nightly (check only)
AutoUpdateChannel = "latest"
```

### `AutoUpdateEnabled`

**Type:** Boolean
**Default:** `false`

When `true`, the Host runs `AutoUpdateBackgroundService`: on each matching cron minute it refreshes the release check and, if a newer version is available and no apply is already running, starts the same apply path as **POST /web/update**.

### `AutoUpdateCron`

**Default:** `"0 3 * * 0"` (Sundays 03:00 UTC)

Examples:

```toml
AutoUpdateCron = "0 3 * * *"    # daily 03:00 UTC
```

```toml
AutoUpdateCron = "0 3 * * 0,3"  # Sun and Wed 03:00 UTC
```

```toml
AutoUpdateCron = "0 2 1 * *"    # 1st of month 02:00 UTC
```

### `AutoUpdateChannel`

**Default:** `"latest"`

- `latest` — newest GitHub release, including weekly dependency `[build]` tags.
- `stable` — newest patch/minor/major release (skips prereleases and weekly `X.Y.Z-N` builds with `N > 1`; same rule as Docker `:stable`). `X.Y.Z` and `X.Y.Z-1` stay eligible.
- `nightly` — check/log only; binaries are never downloaded or applied.

Auto-update apply is disabled for source/`dotnet run` builds.

---

## Manual updates

### WebUI

1. Open **Settings** → **Updates** (or your build’s updates screen).
2. **Check for updates** (loads `GET /web/meta`, optionally with force refresh).
3. If an update is available, use **Install update** (calls `POST /web/update`).

### API (Host)

Check meta (includes `update_available`, `latest_version`, `binary_download_url` when resolved):

```bash
curl -s "http://localhost:6969/api/meta?force=1" \
  -H "Authorization: Bearer YOUR_TOKEN"
```

Start apply (downloads asset and replaces executable; process restarts):

```bash
curl -s -X POST "http://localhost:6969/api/update" \
  -H "Authorization: Bearer YOUR_TOKEN"
```

Download info only:

```bash
curl -s "http://localhost:6969/api/download-update" \
  -H "Authorization: Bearer YOUR_TOKEN"
```

---

## Flow (scheduled)

```mermaid
graph TD
    A[Cron matches UTC minute] --> B[Refresh GitHub release check]
    B --> C{Newer than current?}
    C -->|No| D[Log up to date]
    C -->|Yes| E{Apply already in progress?}
    E -->|Yes| D
    E -->|No| F[Download platform asset]
    F --> G[Replace executable and restart]
```

---

## Docker

Recommended:

- Set **`AutoUpdateEnabled = false`** in container config.
- Update with **`docker pull feramance/torrentarr:tag`** and recreate the container, or use **Watchtower** / similar.

If you enable internal auto-update inside a container, the filesystem may still be ephemeral; the **image tag** you deploy should remain the source of truth for production.

---

## Troubleshooting

### Invalid cron

Fix `AutoUpdateCron` to five fields with valid ranges (hour 0–23, etc.). Invalid expressions are rejected and auto-update stays off.

### Apply fails (permissions / disk)

Ensure the process user can write to the executable directory and temp space for the download. Check Host logs and `update_state` on `GET /web/meta`.

### Interrupted binary update

Run only one Host per installation directory and let its process supervisor
finish stopping the old process before starting the replacement. If the
updater is interrupted after it begins replacing the binaries, the next Host
startup checks the installed Host and Worker. It normally restores the previous
Worker when the previous Host is still installed, or keeps the new pair when
both replacements completed.

Automatic binary installation requires matching lengths and SHA-256 digests for
both release assets from GitHub. If a release has no verification metadata,
download and verify the matching binaries manually. After a successful
replacement, the updater keeps the previous pair and blocks further automatic
updates until the new Host starts and each configured Arr Worker reports a
healthy heartbeat with a configuration revision applied and no restart pending.
An early startup heartbeat is not enough. If an unavailable client or Arr
keeps a Worker from applying any configuration revision, the previous pair
remains available for recovery. A Host with no configured Arr workers only
needs to finish its own startup. Retention gives you recovery files if the new pair fails to
start; it does not automatically boot the previous binaries after a startup
failure.

On Windows, the update helper waits for the old Host and Workers to exit
before replacing either file. Let the helper finish before restarting the
Host. If Windows PowerShell cannot compile the helper's file replacement
command, the update fails before changing either executable. Install the
matching release files manually if your system policy forbids this operation.

If startup cannot verify the pair, it stops without launching a Worker. Stop
the Host, Workers and any update helper or automatic restart. Preserve the
`<host-executable>.update-pending` journal and all staged and backup files.
First check that the configured Worker path matches the installation that
started the update; fixing a path mismatch may let automatic recovery run.

If the journal itself is invalid and automatic recovery is not possible,
manually install and verify both executables from the same trusted release,
including the executable at any configured Worker override. Only after
verifying the matching pair, move the invalid journal out of its active path
and keep it with the saved recovery files before restarting. Do not mix
release files or remove recovery evidence to bypass verification. Recovery
does not apply to a self-update that was started by an older release without a
journal.

### No binary for this platform

Release assets follow CI naming (e.g. `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64`). If no asset matches, use **Docker** or **build from source**.

---

## FFprobe auto-update

Torrentarr can download **FFprobe** for media checks (separate from application updates).

```toml
[Settings]
FFprobeAutoUpdate = true
```

When enabled, FFprobe may be fetched (e.g. via ffbinaries) if missing. Paths follow your config directory layout; see [Health monitoring](health-monitoring.md).

---

## Security

- Application updates use **GitHub Releases** for the `Feramance/Torrentarr` repository.
- Outbound HTTPS to `github.com` is required for version checks and downloads.
- Optional: set `GITHUB_TOKEN` if you hit unauthenticated API rate limits.

---

## Best practices

- **Production:** Prefer pinned Docker tags or tested binaries; enable cron apply only if you accept automatic restarts.
- **After updates:** Confirm version in the WebUI and that workers reconnect.
- **Back up** `config.toml` and `torrentarr.db` before first enable.

---

## Related

- [WebUI API reference](../webui/api.md) — `/web/meta`, `/web/update`
- [WebUI configuration](../configuration/webui.md)
- [Binary installation](../getting-started/installation/binary.md)

---

## Summary

- **Binary / native Host:** GitHub release check + optional **cron apply** and **WebUI/API apply**.
- **Docker:** Update the **image** with your platform workflow; internal auto-update is optional and often disabled.
- **From source:** Update by rebuilding or switching to a release binary.

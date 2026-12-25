# Environment Variables

Torrentarr supports a config path override plus section-level environment overrides for `Settings` and literal `[qBit]` section fields.

---

## Config file path override

**Variable:** `TORRENTARR_CONFIG` (alias: `QBITRR_CONFIG`)
**Purpose:** Path to the `config.toml` file (or its directory, depending on deployment).
**Used by:** All Torrentarr processes (Host, WebUI, Workers).

If set, this overrides the default config file search order.

**Examples:**

```bash
# Full path to config file (e.g. Docker or custom path)
export TORRENTARR_CONFIG=/config/config.toml

# Windows (PowerShell)
$env:TORRENTARR_CONFIG = "C:\path\to\config\config.toml"
```

**Docker:**

```yaml
services:
  torrentarr:
    image: feramance/torrentarr:latest
    environment:
      TORRENTARR_CONFIG: /config/config.toml
    volumes:
      - /path/to/config:/config
```

When `TORRENTARR_CONFIG` is set and starts with `/config`, Torrentarr uses `/config` as the base directory for the database (`torrentarr.db`) and logs. Otherwise the data directory is the folder containing that config file. See `ConfigurationLoader.GetDataDirectoryPath()` in the source.

---

## Config file search order (when TORRENTARR_CONFIG is not set)

1. `./.config/config.toml` (under the process current working directory)
2. `~/config/config.toml`
3. `~/.config/qbitrr/config.toml`
4. `~/.config/torrentarr/config.toml`
5. `./config.toml`

The first existing file wins. If none exist, a new default config is created at `./.config/config.toml` (so the database and logs typically live in `./.config/` on first run from that working directory).

---

## Section-level overrides

Torrentarr reads the following environment variables at load time:

- `TORRENTARR_SETTINGS_*` for `Settings` keys.
- `TORRENTARR_QBIT_*` for literal `[qBit]` section connection keys.

For compatibility with qBitrr-style deployments, equivalent `QBITRR_*` aliases are also accepted for these keys.

### Supported `Settings` overrides

- `TORRENTARR_SETTINGS_CONSOLE_LEVEL`
- `TORRENTARR_SETTINGS_LOGGING`
- `TORRENTARR_SETTINGS_COMPLETED_DOWNLOAD_FOLDER`
- `TORRENTARR_SETTINGS_FREE_SPACE`
- `TORRENTARR_SETTINGS_FREE_SPACE_FOLDER`
- `TORRENTARR_SETTINGS_NO_INTERNET_SLEEP_TIMER`
- `TORRENTARR_SETTINGS_LOOP_SLEEP_TIMER`
- `TORRENTARR_SETTINGS_SEARCH_LOOP_DELAY`
- `TORRENTARR_SETTINGS_AUTO_PAUSE_RESUME`
- `TORRENTARR_SETTINGS_FAILED_CATEGORY`
- `TORRENTARR_SETTINGS_RECHECK_CATEGORY`
- `TORRENTARR_SETTINGS_TAGLESS`
- `TORRENTARR_SETTINGS_IGNORE_TORRENTS_YOUNGER_THAN`
- `TORRENTARR_SETTINGS_FFPROBE_AUTO_UPDATE`
- `TORRENTARR_SETTINGS_AUTO_UPDATE_ENABLED`
- `TORRENTARR_SETTINGS_AUTO_UPDATE_CRON`
- `TORRENTARR_SETTINGS_PING_URLS` (comma-separated list)

### Supported literal `[qBit]` section overrides

- `TORRENTARR_QBIT_DISABLED`
- `TORRENTARR_QBIT_HOST`
- `TORRENTARR_QBIT_PORT`
- `TORRENTARR_QBIT_USERNAME`
- `TORRENTARR_QBIT_PASSWORD`
- `TORRENTARR_QBIT_AUTO_RESUME` — override the literal client's automatic resume policy. For a named canonical torrent client, use `TORRENTARR_CLIENT_<ID>_AUTO_RESUME` (the ID is uppercased, punctuation replaced with underscores).

Named client IDs such as `seed-a` and `seed_a` normalize to the same environment prefix. Torrentarr rejects a configuration when a nonempty supported override would apply to multiple clients; use distinct prefixes or remove the overlapping override. Client IDs must not contain `|`, which is reserved for persisted client and torrent identity.

When both `TORRENTARR_*` and `QBITRR_*` variants are present for the same key, `TORRENTARR_*` takes precedence.

### Runtime mode overrides

These force process-wide behaviour (qBitrr `QBITRR_OVERRIDES_*` aliases are accepted):

- `TORRENTARR_OVERRIDES_DATA_PATH` / `QBITRR_OVERRIDES_DATA_PATH` — directory for `torrentarr.db` and logs
- `TORRENTARR_OVERRIDES_SEARCH_ONLY` / `QBITRR_OVERRIDES_SEARCH_ONLY` — set `SearchOnly` on every Arr instance and disable all qBit instances (`true`/`1`/`yes`/`on`)
- `TORRENTARR_OVERRIDES_PROCESSING_ONLY` / `QBITRR_OVERRIDES_PROCESSING_ONLY` — set `ProcessingOnly` on every Arr instance

---

## Related documentation

- [Configuration File](config-file.md) — Full `config.toml` reference
- [Docker Installation](../getting-started/installation/docker.md) — Docker setup
- [qBittorrent Configuration](qbittorrent.md) — qBittorrent connection

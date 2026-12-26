# Environment Variables

Torrentarr supports a config path override plus section-level environment overrides for `Settings` and named torrent clients.

---

## Config file path override

**Variable:** `TORRENTARR_CONFIG` (alias: `QBITRR_CONFIG`)
**Purpose:** Path to the `config.toml` file (or its directory, depending on deployment).
**Used by:** All Torrentarr processes (Host, WebUI, Workers).

A nonempty value overrides the default config file search order. `QBITRR_CONFIG` is used only when `TORRENTARR_CONFIG` is absent; an explicitly empty primary suppresses the alias and uses the normal search order. The Docker entrypoint uses the same precedence for config and data directory ownership.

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
- `TORRENTARR_CLIENT_<ID>_*` for each `[TorrentClient.<id>]` connection.

For compatibility with qBitrr-style deployments, equivalent `QBITRR_SETTINGS_*` aliases are accepted for Settings keys.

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

The historical global storage variables `COMPLETED_DOWNLOAD_FOLDER`, `FREE_SPACE`, `FREE_SPACE_FOLDER` and `AUTO_PAUSE_RESUME` (under either settings prefix) are migration inputs, not current configuration controls. An active old variable blocks settings saves so temporary environment-derived storage monitors cannot become permanent. Loading a file and generating raw configuration defaults remain supported. Replace the old variables with per-client `DownloadPath`, `FreeSpace` and `AutoResume` settings, remove the variables, then reload before making further changes.

### Supported named torrent client overrides

For client ID `qBit`, use the `TORRENTARR_CLIENT_QBIT_` prefix. Other IDs are uppercased and punctuation is replaced with underscores. Supported suffixes are `TYPE`, `DISABLED`, `AUTO_RESUME`, `HOST`, `PORT`, `USERNAME`, and `PASSWORD`.

**Migration:** replace old `TORRENTARR_QBIT_*` / `QBITRR_QBIT_*` connection variables with the corresponding `TORRENTARR_CLIENT_QBIT_*` variables, or with the prefix for the intended client. Remove the obsolete names. If a nonempty obsolete variable remains without a corresponding valid canonical override for client `qBit`, startup refuses to activate the configuration instead of silently using a different endpoint or credentials. If both are set, the canonical override wins and the old name is reported without exposing values. Environment values are runtime-only and are not copied into the migrated TOML or into later configuration saves. To create a client ID with active overrides, edit an overridden client setting, or rename/delete an overridden client, remove the corresponding environment variables and reload first. Existing file settings remain unchanged if a save is rejected.

Named client IDs such as `seed-a` and `seed_a` normalize to the same environment prefix. Torrentarr rejects a configuration when a nonempty supported override would apply to multiple clients; use distinct prefixes or remove the overlapping override. Client IDs must not contain `|`, which is reserved for persisted client and torrent identity.

When both `TORRENTARR_*` and `QBITRR_*` variants are present for the same key, `TORRENTARR_*` takes precedence (an explicitly empty primary also suppresses its alias). Settings, WebUI URL base and runtime-mode environment overrides are not persisted by configuration saves. Remove the override and reload before editing the overridden field.

### Runtime mode overrides

These force process-wide behaviour (qBitrr `QBITRR_OVERRIDES_*` aliases are accepted):

- `TORRENTARR_OVERRIDES_DATA_PATH` / `QBITRR_OVERRIDES_DATA_PATH` — directory for `torrentarr.db` and logs
- `TORRENTARR_OVERRIDES_SEARCH_ONLY` / `QBITRR_OVERRIDES_SEARCH_ONLY` — set `SearchOnly` on every Arr instance and disable all torrent clients, even if an individual client has `DISABLED=false` (`true`/`1`/`yes`/`on`)
- `TORRENTARR_OVERRIDES_PROCESSING_ONLY` / `QBITRR_OVERRIDES_PROCESSING_ONLY` — set `ProcessingOnly` on every Arr instance

Remove active runtime-mode overrides and reload before creating or renaming an Arr instance; search-only mode also blocks creating, removing or renaming torrent clients so configured enablement cannot be lost.

---

## Related documentation

- [Configuration File](config-file.md) — Full `config.toml` reference
- [Docker Installation](../getting-started/installation/docker.md) — Docker setup
- [qBittorrent Configuration](qbittorrent.md) — qBittorrent connection

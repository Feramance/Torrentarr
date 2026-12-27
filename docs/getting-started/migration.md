# Migration Guide

> In native file-log commands below, set `LOG_DIR` to the resolved configuration data directory’s `logs` subdirectory (for example `LOG_DIR=/path/to/data/logs`). Substitute the configured worker name as needed. See [log locations and naming](../troubleshooting/debug-logging.md).

This guide helps you migrate from older versions of Torrentarr or similar tools to the latest version.

---

## Upgrading Torrentarr

### Before You Upgrade

1. **Save your configuration and database as a matched set.** Stop the Host
   and all workers before taking a rollback snapshot. Save your actual
   `config.toml` and use the [database backup procedure](../troubleshooting/database.md#manual-backups).
   If using Docker, back up from the mounted configuration and data storage.
2. **Verify the backup** before upgrading. Keep the saved database and any
   sidecars from the same offline copy together in a separate directory.
3. **Review release notes:**
   - Check [CHANGELOG.md](https://github.com/Feramance/Torrentarr/blob/master/CHANGELOG.md) for breaking changes
   - Review [GitHub Releases](https://github.com/Feramance/Torrentarr/releases) for version-specific notes

---

## Migrating qBitrr torrent tags

The orchestrating Host automatically reconciles old `qBitrr-` automation tags
(`allowed_seeding`, `allowed_stalled`, `free_space_paused`, `hnr_active` and
`imported`) on torrents in enabled, managed categories. It checks at startup,
after reconnecting, after configuration changes and periodically while connected.
Migration waits for fresh torrent and endpoint evidence, adds and verifies the
canonical assignment, and only then removes the matching legacy assignment.
It never deletes a tag definition globally or removes a torrent or its data.
A disconnected client is retried independently of the others.

Manual ignore and recovery-hold tags, custom tags, unmanaged or excluded
categories/torrents, tagless mode and standalone WebUI connections are not
changed automatically. These tags continue to work under either spelling.
After you sign in, the WebUI offers **Migrate tags** for remaining assigned
legacy tags; confirm this if you intend to change user-managed or external-tool
tag assignments. Unused tag definitions are left alone. Choose **Keep legacy
tags** to dismiss the prompt in this browser; **Migrate legacy tags** on each
client's settings card remains available.

Stop qBitrr and other tools that edit the same tags before running Torrentarr
against these clients. Do not have both applications manage the same torrents.

Torrentarr recognizes both spellings and writes new tags using
`torrentarr-`. If you switch back to qBitrr after migrating, restore the legacy
tag names and assignments before running its automation.

## Version-Specific Migration

### Queued changes in the WebUI

Confirmed tag migrations and instance renames run in the background. The WebUI
shows their progress, and ordinary settings saves can still finish while a
migration runs or a rename is queued. After a restart, retry an interrupted tag
migration from the current tags. Torrentarr recovers a rename that reached its
journaled commit phase.

Changing only the capitalization of an Arr section in TOML does not rename its
persisted identity. Torrentarr retains the original published spelling for the
same endpoint across reloads and restarts without rewriting the edit. Keep the
original spelling when changing endpoints. If the previous publication is
unavailable and historical records have another spelling, automation is held
until the original spelling or the affected records can be reconciled. This
check permits unambiguous older category-keyed cache rows without changing them;
profile recovery, endpoint-bound torrent state and operation receipts still use
their exact original identities.

### Config versions and rollback

Torrentarr compares the three numeric version components when applying migrations.
A release build suffix such as `-2` does not trigger a config migration. The release
workflow advances the expected config version when the release version passes the
latest migration boundary and synchronizes the example file and WebUI schema.

Startup validates migrated settings before replacing an older file and saves the
previous version as `config.toml.bak`. Keep a separate copy of your config and
database before upgrading. An older Torrentarr build leaves a newer config file
untouched and rejects config edits until you upgrade or restore a compatible copy.

### Torrent client configuration migration

On startup, old root `[qBit]` and `[qBit-name]` sections move to `[TorrentClient.qBit]` and `[TorrentClient.qBit-name]` respectively. The exact client IDs, connection settings, tracker scopes and category policy are retained. The original configuration is backed up as `config.toml.bak`; keep your own matched config/database backup before upgrading. Config editor requests now use `TorrentClient.<id>.<field>`. If using old client environment variables, migrate them to the new per-ID namespace before starting Torrentarr (see [Environment Variables](../configuration/environment.md)). For rollback to qBitrr or an older build, restore the original configuration and environment variables before starting the old automation; never run both against the same clients.

### Tracker protection in config schema 6.20.5

Torrentarr automatically adds observation-based protection to tracker rules that
use legacy `and` or `or` clearance and have no explicit protection policy.
The legacy ratio, time, and partial-download rules still determine when a
torrent qualifies. Torrentarr confirms qualifying readings with healthy
observations and the configured accounting grace period (60 minutes by default).
This also applies to existing `6.20.5` migrated rules on startup, with a fresh
confirmation window. Enabled category rules also use observation confirmation. Explicit standalone
policies and disabled Hit & Run retain their existing behavior.

### Upgrading from qBitrr or Torrentarr to config schema 6.20.4

Start Torrentarr with your existing `config.toml`. Torrentarr applies the
qBitrr compatibility migrations, then moves client and Arr tracker rules to
top-level `[[Trackers]]` entries. Each rule keeps its original assignment and
settings, including when several rules use the same tracker host. No intermediate
release or manual config edits are required.

The migration saves the original file as `config.toml.bak`. To roll back,
stop Torrentarr and restore that file before starting qBitrr or an older
Torrentarr release. The tracker migration makes no database changes.

### Migrating to v5.8.0+ (Database Consolidation)

!!! warning "Breaking Change: Database Consolidation"
    Version 5.8.0 introduces **single consolidated database** architecture. Old per-instance databases will be automatically deleted and data will be re-synced from your Arr instances.

#### What Changes

**Before (v5.7.x and earlier):**
```
~/config/
├── Radarr-4K.db
├── Radarr-1080.db
├── Sonarr-TV.db
├── Sonarr-4K.db
├── Lidarr.db
└── webui_activity.db
```

**After (v5.8.0+):**
```
~/config/   (or ./config/ native, /config/ Docker)
└── torrentarr.db  (single consolidated database)
```

#### Automatic Migration Process

When you upgrade to v5.8.0+:

1. **New consolidated database is created**
   - Single `torrentarr.db` file with `ArrInstance` field for data isolation
   - Location: `config/torrentarr.db` or `/config/torrentarr.db` (Docker)

2. **Old data is cleaned up** on first startup
   - Records without `ArrInstance` field are automatically removed
   - You'll see: `Database migration: Removed X old records without ArrInstance. Torrentarr will repopulate data from Arr instances.`
   - This ensures data integrity and prevents mixing data between instances

3. **Performance indexes are created**
   - Indexes on `ArrInstance` field improve WebUI query performance
   - You'll see: `Created index: idx_arrinstance_moviesfilesmodel on moviesfilesmodel.ArrInstance` (×11)

4. **Data is automatically re-synced** from Arr instances
   - Takes 5-30 minutes depending on library size
   - Search history, queue state, and tracking data are rebuilt from Arr APIs
   - Each instance's data is properly tagged with its `ArrInstance` name
   - No manual intervention required

#### Benefits

- ✅ **Single file backup** instead of 9+ separate databases
- ✅ **Simplified management** (one VACUUM, one integrity check)
- ✅ **Better performance** (shared connection pool, reduced I/O, indexed queries)
- ✅ **78% less database code** (easier maintenance)
- ✅ **Proper data isolation** (`ArrInstance` field prevents data mixing)
- ✅ **Optimized WebUI queries** (11 indexes on `ArrInstance` field)

#### No Action Required

The migration is **fully automatic**. Just update and restart Torrentarr.

!!! tip "First Startup May Take Longer"
    Allow 5-30 minutes for initial re-sync from Arr APIs on first startup after upgrade.

---

### Migrating from v4.x to v5.x

#### Major Changes

- **Config schema v3:** Adds process auto-restart settings
- **WebUI moved to separate section:** `[WebUI]` replaces `Settings.Host/Port/Token`
- **Quality profile mappings:** Changed from list-based to dict-based

#### Automatic Migration

Torrentarr automatically migrates your config on first run:

```bash
# Native
torrentarr

# Docker
docker-compose up torrentarr
```

You'll see:

```
Config schema upgrade needed (v2 -> v3)
Config backup created: /config/config.toml.backup_20250326_120000
Migrated WebUI Host from Settings to WebUI section
Migration v2→v3: Added process auto-restart configuration settings
Configuration has been updated with migrations and defaults.
```

#### Manual Migration (If Needed)

**1. Move WebUI settings:**

**Old (v4.x):**

```toml
[Settings]
Host = "0.0.0.0"
Port = 6969
Token = "mytoken"
```

**New (v5.x):**

```toml
[WebUI]
Host = "0.0.0.0"
Port = 6969
Token = "mytoken"
LiveArr = true

Theme = "Dark"
```

**2. Update quality profile mappings:**

**Old (v4.x):**

```toml
[Radarr-Movies.Search]
MainQualityProfile = ["Ultra-HD", "HD-1080p"]
TempQualityProfile = ["HD-1080p", "HDTV-720p"]
```

**New (v5.x):**

```toml
[Radarr-Movies.Search]
QualityProfileMappings = {"Ultra-HD" = "HD-1080p", "HD-1080p" = "HDTV-720p"}
```

**3. Add process restart settings (optional):**

```toml
[Settings]
AutoRestartProcesses = true
MaxProcessRestarts = 5
ProcessRestartWindow = 300
ProcessRestartDelay = 5
```

---

### Migrating from v3.x to v4.x

#### Major Changes

- **qBittorrent 5.x support:** Automatic version detection (no config needed)
- **Custom format enhancements:** Better CF score handling
- **Search optimizations:** Smarter series vs. episode search

#### Steps

1. **Review custom format settings:**

```toml
[Radarr-Movies.Search]
CustomFormatUnmetSearch = false  # Enable if using TRaSH guides
ForceMinimumCustomFormat = false  # Enable for strict CF enforcement
```

3. **Update Sonarr search mode:**

```toml
[Sonarr-TV.EntrySearch]
SearchBySeries = "smart"  # New smart mode (recommended)
```

---

### Migrating from v2.x to v3.x

#### Major Changes

- **Multi-instance support:** Better handling of multiple Arr instances
- **Overseerr/Ombi integration:** Request prioritization
- **FFprobe auto-update:** Automatic binary management

#### Steps

1. **Update instance names:**

Ensure all Arr instances follow naming convention:

```toml
# ✅ Correct
[Radarr-Movies]
[Sonarr-TV]
[Lidarr-Music]

# ❌ Incorrect (will be ignored)
[Movies]
[TV]
```

2. **Configure FFprobe (now automatic):**

```toml
[Settings]
FFprobeAutoUpdate = true  # Default, downloads ffprobe automatically
```

3. **Add request integration (optional):**

```toml
[Radarr-Movies.Search.Overseerr]
SearchOverseerrRequests = false
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "your-api-key"
ApprovedOnly = true
Is4K = false
```

---

## Migrating from Other Tools

### From qBittorrent-Manager

qBittorrent-Manager users will find Torrentarr familiar but with many enhancements.

#### Key Differences

| Feature | qBittorrent-Manager | Torrentarr |
|---------|-------------------|--------|
| Arr instances | Single instance | Multiple instances |
| Search automation | Limited | Full automation |
| Request integration | None | Overseerr/Ombi |
| WebUI | None | Full-featured React UI |
| Quality upgrades | Manual | Automated |
| Custom formats | Not supported | Full support |

#### Migration Steps

1. **Install Torrentarr:**
   - Follow [Installation Guide](installation/index.md)

2. **Stop qBittorrent-Manager:**
   ```bash
   systemctl stop qbittorrent-manager
   ```

3. **Create Torrentarr config:**
   ```bash
   torrentarr --gen-config
   ```

4. **Port configuration:**
   - Copy Arr connection details
   - Copy qBittorrent connection details
   - Set categories to match Arr download clients

5. **Test Torrentarr:**
   ```bash
   torrentarr
   ```

6. **Disable qBittorrent-Manager:**
   ```bash
   systemctl disable qbittorrent-manager
   ```

---

### From Arr-Scripts

Users running custom Arr scripts can consolidate functionality into Torrentarr.

#### Torrentarr Replaces These Scripts

- ✅ Stalled torrent removal scripts
- ✅ Missing media search scripts
- ✅ Quality upgrade scripts
- ✅ Import trigger scripts
- ✅ Disk space monitoring scripts

#### Migration Steps

1. **Identify script functionality:**
   - List what each script does
   - Match to Torrentarr features

2. **Configure equivalent Torrentarr settings:**

   **Stalled removal script:**
   ```toml
   [Radarr-Movies.Torrent]
   StalledDelay = 15
   ReSearchStalled = true
```

   **Missing media script:**
   ```toml
   [Radarr-Movies.Search]
   SearchMissing = true
   SearchByYear = true
   SearchAgainOnSearchCompletion = true
```

   **Upgrade script:**
   ```toml
   [Radarr-Movies.Search]
   DoUpgradeSearch = true
   QualityUnmetSearch = true
   CustomFormatUnmetSearch = true
```

3. **Test Torrentarr:**
   - Run in parallel with scripts initially
   - Verify Torrentarr handles all functionality
   - Disable old scripts once confident

---

## Docker Migration

### From Docker Run to Docker Compose

**Old (docker run):**

```bash
docker run -d \
  --name torrentarr \
  -v /path/to/config:/config \
  -p 6969:6969 \
  feramance/torrentarr:latest
```

**New (docker-compose.yml):**

```yaml
version: "3.8"
services:
  torrentarr:
    image: feramance/torrentarr:latest
    container_name: torrentarr
    volumes:
      - /path/to/config:/config
    ports:
      - "6969:6969"
    restart: unless-stopped
```

**Migrate:**

```bash
# Stop old container
docker stop torrentarr
docker rm torrentarr

# Start with compose
docker-compose up -d torrentarr
```

---

### Changing Docker Networks

**Scenario:** Moving from bridge to custom network

**Steps:**

1. **Update docker-compose.yml:**

```yaml
services:
  torrentarr:
    image: feramance/torrentarr:latest
    networks:
      - mediastack  # Add custom network

networks:
  mediastack:
    external: true  # Or create here
```

2. **Update config.toml:**

```toml
[TorrentClient.qBit]
Host = "qbittorrent"  # Use container name, not IP

[Radarr-Movies]
URI = "http://radarr:7878"  # Use container name
```

3. **Recreate container:**

```bash
docker-compose down torrentarr
docker-compose up -d torrentarr
```

---

## Configuration Consolidation

### Multiple Config Files to Single File

If you had split configs (one per Arr instance), consolidate to one `config.toml`:

**Old structure:**

```
config/
├── radarr.toml
├── sonarr.toml
├── lidarr.toml
└── settings.toml
```

**New structure:**

```
config/
└── config.toml  # Single file
```

**Consolidation:**

```toml
# Combine all sections into one file

[Settings]
# Global settings

[TorrentClient.qBit]
# qBittorrent settings

[Radarr-Movies]
# Radarr instance 1

[Radarr-4K]
# Radarr instance 2

[Sonarr-TV]
# Sonarr instance

[Lidarr-Music]
# Lidarr instance
```

---

## Testing Your Migration

### Verification Checklist

After migrating, verify:

- [ ] **qBittorrent connection:**
  - Open WebUI → Processes tab
  - Check qBittorrent status: ✅ Connected

- [ ] **Arr connections:**
  - WebUI → Radarr/Sonarr/Lidarr tabs
  - Verify each shows "Connected"

- [ ] **Torrent monitoring:**
  - Add a test download in Arr
  - Verify Torrentarr processes it
  - Check logs for activity

- [ ] **Search automation:**
  - Add a missing movie/show
  - Wait for search cycle
  - Check logs for search activity

- [ ] **WebUI access:**
  - Open http://localhost:6969
  - Verify all tabs load
  - Check real-time updates work

- [ ] **Logs:**
  - Review logs for errors
  - Look for migration messages
  - Verify expected operations

### Test Commands

```bash
# Check Torrentarr is running
ps aux | grep torrentarr  # Native
docker ps | grep torrentarr  # Docker

# View logs
tail -f "$LOG_DIR"/torrentarr-$(date +%Y%m%d)*.log  # Native
docker logs -f torrentarr  # Docker

# Test API
curl http://localhost:6969/api/health

# Test qBittorrent connection
curl http://localhost:6969/api/qbittorrent/status
```

---

## Rollback Procedure

1. Stop the current Host and all workers. Keep the current configuration,
   database, any remaining SQLite sidecars, and recovery journals together
   in a separate directory.
2. Restore the matching pre-upgrade configuration to the config path used by
   the older release and `torrentarr.db` to its data directory, after moving
   the current set aside. Those locations may differ: `TORRENTARR_CONFIG`
   selects the config, and `TORRENTARR_OVERRIDES_DATA_PATH` overrides the
   database directory. If restoring to new locations, point the deployment at
   both before restarting. See [Restore from Backup](../troubleshooting/database.md#restore-from-backup)
   for verification and which sidecars belong with the restored database.
3. Start the compatible older release. For Docker, restore files on the
   mounted configuration and data storage with the container stopped, then
   pin the older image tag in Compose and start it.

Restoring local state does not undo actions already accepted by qBittorrent or
an Arr service. Check remote state before re-enabling automation.

---

## Getting Help

If you encounter issues during migration:

1. **Check logs for errors:**
   ```bash
   # Enable debug logging
   ConsoleLevel = "DEBUG"
   ```

2. **Review migration messages:**
   - Look for "Config schema upgrade needed"
   - Check for backup file creation
   - Note any migration warnings

3. **Compare configs:**
   ```bash
   diff config.toml.backup config.toml
   ```

4. **Ask for help:**
   - [GitHub Issues](https://github.com/Feramance/Torrentarr/issues)
   - Include:
     - Old version number
     - New version number
     - Migration error messages
     - Relevant log excerpts

---

## Related Documentation

- [Installation Guide](installation/index.md)
- [First Run Configuration](quickstart.md)
- [Configuration Overview](../configuration/index.md)
- [Troubleshooting](../troubleshooting/common-issues.md)

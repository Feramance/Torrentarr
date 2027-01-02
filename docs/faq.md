# Frequently Asked Questions

> In native file-log commands below, set `LOG_DIR` to the resolved configuration data directory’s `logs` subdirectory (for example `LOG_DIR=/path/to/data/logs`). Substitute the configured worker name as needed. See [log locations and naming](troubleshooting/debug-logging.md).

## General Questions

### What is Torrentarr?

Torrentarr is an automation tool that bridges qBittorrent with Radarr, Sonarr, and Lidarr. It monitors torrent health, triggers instant imports, automates searches, manages quality upgrades, and provides a modern web interface for complete control.

### Why do I need Torrentarr?

Torrentarr solves several common problems:

- **Slow imports**: Arr instances only scan for completed downloads every 1-15 minutes. Torrentarr triggers imports instantly.
- **Stalled torrents**: Torrentarr detects and handles stuck downloads automatically.
- **Manual quality upgrades**: Torrentarr can search for better releases automatically.
- **Request management**: Integrates with Overseerr/Ombi to prioritize user requests.
- **Disk space issues**: Automatically pauses torrents when disk space is low.

### Is Torrentarr compatible with my setup?

Torrentarr works with:

- **qBittorrent**: v4.x and v5.x (including 5.2)
- **Radarr**: v3.x, v4.x, v5.x, v6.x, and v7.x
- **Sonarr**: v3.x, v4.x, and v5.x
- **Lidarr**: v1.x and v2.x
- **Runtime**: Self-contained **binary** (no separate .NET install) or **Docker**; **from source** needs a .NET SDK
- **Platforms**: Linux, macOS, Windows, Docker

## Installation Questions

### Which installation method should I use?

- **Docker**: Best for most users. Easy updates, isolated environment.
- **Binary**: Pre-built self-contained executable for native installs.
- **Systemd**: Ideal for running as a Linux service (usually with a binary path).
- **From source**: Clone the repo and `dotnet run` (developers).

[Installation guides →](getting-started/installation/index.md)

### Can I run multiple instances of Torrentarr?

Yes, but each instance needs:

- Its own config directory
- Different port for WebUI (default: 6969)
- Different Arr instances or categories to monitor

### Can I configure multiple Arr instances of the same type?

**Yes!** Torrentarr fully supports running multiple instances of the same Arr type (e.g., Radarr-4K, Radarr-1080p, Sonarr-TV, Sonarr-Anime) in a single Torrentarr installation.

**How it works:**

- Torrentarr maintains a single consolidated database for all Arr instances
- Each instance's data is **completely isolated** using the `ArrInstance` field
- Radarr-4K only sees 4K movies, Radarr-1080p only sees 1080p movies
- Sonarr-TV only sees TV episodes, Sonarr-Anime only sees anime episodes
- Each instance has its own search queue, profile mappings, and settings

**Example configuration:**

```toml
[Radarr-4K]
Category = "radarr-4k"
URI = "http://localhost:7878"
APIKey = "..."

[Radarr-1080p]
Category = "radarr-1080"
URI = "http://localhost:7879"
APIKey = "..."

[Sonarr-TV]
Category = "sonarr-tv"
URI = "http://localhost:8989"
APIKey = "..."

[Sonarr-Anime]
Category = "sonarr-anime"
URI = "http://localhost:8990"
APIKey = "..."
```

**Benefits:**

- Separate quality profiles per use case (4K, 1080p, anime, etc.)
- Independent search schedules and settings
- Different seeding rules per category
- Isolated upgrade searches
- Single Torrentarr instance manages everything

**Important:** The `Category` field MUST be unique for each instance, and must match the download client category configured in your Arr instance.

## Configuration Questions

### Why aren't my torrents being monitored?

Check these common issues:

1. **Categories don't match**: Your Arr download client category must match the category configured in your Arr instance section
2. **Missing tags**: Arr downloads need tags configured
3. **qBittorrent not connected**: Check connection settings in `[TorrentClient.qBit]` section
4. **Wrong credentials**: Verify username and password match qBittorrent settings

### How do I find my Arr API key?

In Radarr/Sonarr/Lidarr:

1. Go to Settings → General
2. Scroll to "Security" section
3. Copy the "API Key" value

### What categories should I use?

Default recommendations:

- `radarr-movies` for Radarr
- `sonarr-tv` for Sonarr
- `lidarr-music` for Lidarr

These must match in:

1. Torrentarr `config.toml`
2. Arr download client configuration
3. qBittorrent category settings (optional)

## Feature Questions

### How does instant import work?

Torrentarr monitors qBittorrent for completed torrents. When a download finishes:

1. Torrentarr records a native content scan and reuses completed file evidence across restarts.
2. Torrentarr submits verified eligible files using Arr’s per-file `ManualImport`. Valid siblings remain eligible; definitively invalid files are omitted and inconclusive files wait for evidence.
3. With `Torrent.AutoDelete`, a completed scan confirming all eligible media are definitively invalid can trigger protected cleanup; unknown evidence cannot. Preliminary recognition of verified partial data never authorizes rejection.

### What is MaxETA?

MaxETA (Maximum Estimated Time of Arrival) is the longest time Torrentarr will wait for a torrent before marking it as failed. For example, `MaximumETA = 604800` means 7 days. If a torrent won't finish within 7 days, Torrentarr marks it as failed, blacklists it in Arr, and triggers a new search.

### How does automated search work?

Torrentarr can automatically search for:

- **Missing media**: Movies/shows/albums not yet downloaded
- **Quality upgrades**: Better releases for existing media
- **Custom format upgrades**: Releases meeting minimum CF scores

Configure search in the Arr instance section of config.toml:

```toml
[Radarr-Movies.Search]
SearchMissing = true
SearchByYear = true
SearchInReverse = false
SearchLimit = 10
```

### Can I use multiple Radarr/Sonarr instances?

Yes! Torrentarr fully supports multiple Arr instances of the same type (e.g., Radarr-4K and Radarr-1080p). Add multiple sections in config.toml:

```toml
[Radarr-Movies]
Category = "radarr-movies"
URI = "http://localhost:7878"
APIKey = "key1"

[Radarr-4K]
Category = "radarr-4k"
URI = "http://localhost:7879"
APIKey = "key2"

[Sonarr-TV]
Category = "sonarr-tv"
URI = "http://localhost:8989"
APIKey = "key3"
```

Each instance runs in its own process with completely isolated data. Torrentarr maintains a single consolidated database but uses the `Category` field to ensure each instance only sees its own movies/series/albums.

See [FAQ: Can I configure multiple Arr instances of the same type?](#can-i-configure-multiple-arr-instances-of-the-same-type) for detailed information about multi-instance data isolation.

### Does Torrentarr support private trackers?

Yes! Torrentarr works with both public and private trackers. You can configure per-tracker settings for:

- MaxETA thresholds
- Ratio limits
- Seeding time limits
- Tag management

[Tracker configuration →](configuration/seeding.md)

## Troubleshooting Questions

### Imports aren't triggering

Common causes:

1. **FFprobe validation failing**: Check logs for media validation errors
2. **File permissions**: Arr instance can't read downloaded files
3. **Path mapping**: Paths don't match between qBittorrent, Arr, and Torrentarr
4. **Category mismatch**: Torrent category doesn't match config

[Troubleshooting guide →](troubleshooting/common-issues.md)

### High CPU or memory usage

Reduce resource usage:

1. **Check the workload**: compare warmed-up usage with catalog-refresh and startup peaks.
2. **Turn off verbose logging**: set `Settings.ConsoleLevel` to INFO or WARNING.
3. **Tune catalog or search scheduling if appropriate**: `Settings.LoopSleepTimer` controls the catalog refresh; per-Arr `EntrySearch.SearchLimit` controls the maximum number of active search commands. Do not slow protection scans simply to meet a CPU target.

[Performance tuning →](troubleshooting/performance.md)

### Docker path issues

Ensure paths are accessible:

1. Mount qBittorrent download directory to Torrentarr container
2. Arr instances need same path mapping
3. Use consistent paths across all containers

Example:

```yaml
torrentarr:
  volumes:
    - /downloads:/downloads  # Same as qBittorrent and Arr
```

[Docker path mapping →](troubleshooting/path-mapping.md)

### Updates failing

Check these:

1. **Deployment**: Native installs use GitHub release assets; Docker installs should usually `docker pull` a new image
2. **Permissions**: User running Torrentarr needs write access
3. **GitHub API rate limit**: Check if you're rate-limited
4. **Docker**: Pull new image instead of using built-in updater

[Update troubleshooting →](troubleshooting/common-issues.md)

## WebUI Questions

### What do the count numbers mean in the Arr views?

When viewing movies/series/albums in the WebUI, you'll see several count indicators:

- **Total**: The **total number of ALL items** for this Arr instance (unfiltered)
- **Available**: Number of items with files downloaded
- **Monitored**: Number of items marked as monitored
- **Missing**: Number of monitored items without files

**Important:** The "Total" count always shows ALL items in that Arr instance, regardless of any active filters (search, year range, quality met, etc.). This lets you see the true size of your library while filtering to specific subsets.

**Example:**
```
Radarr-4K has 500 movies total
Filter by year 2024: Shows 50 movies
Total still displays: 500 (not 50)
```

If you have multiple Arr instances of the same type (e.g., Radarr-4K and Radarr-1080p), each instance shows counts only for its own data. They are completely isolated from each other.

### Can I change the WebUI port?

Yes, set in config.toml:

```toml
[Settings]
WebUIPort = 8080  # Default is 6969
```

### How do I secure the WebUI?

Enable authentication:

```toml
[WebUI]
Token = "your_secret_token_here"
```

Then add `Authorization: Bearer your_secret_token_here` header to API requests.

### Can I access WebUI remotely?

Yes, but secure it first:

1. Enable `WebUIToken` authentication
2. Use a reverse proxy (nginx, Caddy) with HTTPS
3. Don't expose port directly to the internet

## Advanced Questions

### Can I run custom scripts on events?

Not directly, but you can:

1. Monitor logs for specific events
2. Use Arr's "Custom Scripts" feature
3. Build webhooks using Arr's "Connect" feature

### How do I contribute to Torrentarr?

See the [Development Guide](development/index.md) for:

- Code style guidelines
- Development setup
- Pull request process
- Testing requirements

### Where can I request features?

- [GitHub Issues](https://github.com/Feramance/Torrentarr/issues) for bugs and feature ideas

### How do I backup my Torrentarr configuration?

Backup these files/folders:

```bash
# Essential
~/config/config.toml      # Configuration file
~/config/torrentarr.db        # Database

# Optional
$LOG_DIR                 # Resolved data directory/logs (if needed)
```

**Docker backup:**
```bash
docker cp torrentarr:/config/config.toml ./config.toml.backup
docker cp torrentarr:/config/torrentarr.db ./torrentarr.db.backup
```

### Can I run Torrentarr on NAS devices?

Yes! Torrentarr runs on many NAS platforms:

- **Synology**: Docker or native binary
- **QNAP**: Container Station (Docker)
- **Unraid**: Community Applications
- **TrueNAS**: Jails or Docker

[Docker installation guide →](getting-started/installation/docker.md) | [Docker troubleshooting →](troubleshooting/docker.md)

### Does Torrentarr work with VPN?

Yes, Torrentarr works with VPN setups. Common configurations:

1. **qBittorrent behind VPN**: Torrentarr and Arr instances access qBit normally
2. **All containers in VPN**: Ensure proper network configuration
3. **Split tunnel**: Route only torrent traffic through VPN

The key is that Torrentarr must be able to reach qBittorrent and Arr instances on the network.

### What's the difference between instant import and Arr's import?

**Arr's default behavior:**
- Scans download folder every 1-15 minutes
- Import delay: 1-15 minutes after download completes

**Torrentarr's instant import:**
- Monitors qBittorrent events in real-time
- Triggers import command immediately (within seconds)
- Import delay: 5-10 seconds after download completes

Result: **2-15 minutes faster** import to your library.

### Can Torrentarr delete torrents automatically?

Yes, with seeding rules:

```toml
[Radarr-Movies.Torrent.SeedingMode]
MaxUploadRatio = 2.0          # Delete after 2.0 ratio
MaxSeedingTime = 604800       # Or after 7 days
RemoveTorrent = 3             # Remove when EITHER met
```

Options for `RemoveTorrent`:
- `-1` = Never remove
- `1` = Remove when ratio met
- `2` = Remove when time met
- `3` = Remove when EITHER met
- `4` = Remove when BOTH met

[Seeding configuration →](configuration/seeding.md)

### How does FFprobe validation work?

FFprobe inspects completed native audio and video files before import. Torrentarr saves the results and file-filter classification by client, hash and torrent incarnation, and reuses them after restarts. A video must contain an actual video stream, not just audio or attached cover art.

An unavailable probe or incomplete file remains pending; it does not prove corruption. `Torrent.AutoDelete` can use a completed scan confirming no valid eligible content after import, subject to all removal safeguards. FFprobe inspects metadata; it is not a full decode or playback test.

```toml
[Settings]
FFprobeAutoUpdate = true
```

```toml
[Settings]
FFprobeAutoUpdate = true  # Auto-download FFprobe
```

### What happens when disk space is low?

With disk space management enabled:

```toml
[[TorrentClient.qBit.FreeSpace]]
Path = "/downloads"
Enabled = true
Limit = "50G"
```

**Behavior:**
1. Disk space drops below 50GB
2. Torrentarr pauses affected downloading work and preserves completed seeders
3. Arr imports completed downloads (frees space)
4. Space increases above threshold
5. Torrentarr resumes torrents automatically

[Disk space management →](features/disk-space.md)

### Can I use Torrentarr with Prowlarr?

Yes! Prowlarr manages indexers for Radarr/Sonarr/Lidarr. Torrentarr works alongside Prowlarr:

- **Prowlarr**: Manages indexers, syncs to Arr instances
- **Torrentarr**: Monitors torrents, triggers imports, automates searches

They complement each other - no conflicts.

### Does Torrentarr support Usenet?

No, Torrentarr is specifically designed for torrents via qBittorrent. For Usenet:

- Arr instances handle Usenet natively (SABnzbd/NZBGet)
- Torrentarr only monitors qBittorrent categories

### How do I migrate from another tool?

Common migrations:

**From qBittorrent-Manager:**
1. Install Torrentarr
2. Port your category/tag configuration
3. Disable old manager
4. Verify Torrentarr detects torrents

**From manual scripts:**
1. Identify what scripts do
2. Configure equivalent Torrentarr features
3. Test in parallel
4. Remove scripts once verified

[Migration guide →](getting-started/migration.md)

### Can I customize search behavior?

Yes, extensive search customization:

```toml
[Radarr-Movies.Search]
SearchMissing = true              # Auto-search missing
SearchByYear = true               # Order by release year
SearchInReverse = true            # Newest first
SearchLimit = 10                  # Max concurrent
SearchRequestsEvery = 300         # Check every 5 min
DoUpgradeSearch = true            # Search for upgrades
CustomFormatUnmetSearch = true    # Enforce CF scores
```

[Search configuration →](configuration/search/index.md)

### What are custom formats and how does Torrentarr use them?

Custom Formats (CF) are Radarr/Sonarr scoring rules for releases. Torrentarr can:

1. **Enforce minimum scores**: Remove torrents below threshold
2. **Search for CF improvements**: Find releases with better scores
3. **Force quality standards**: Block non-compliant releases

```toml
[Radarr-Movies.Search]
CustomFormatUnmetSearch = true     # Search for CF improvements
ForceMinimumCustomFormat = true    # Remove below threshold
```

[Custom format guide →](features/custom-formats.md)

### How do I handle ratio requirements on private trackers?

Configure per-tracker seeding rules:

```toml
[Radarr-Movies]

[[Trackers]]
ArrInstances = ["Radarr-Movies"]
Name = "PrivateHD"
URI = "https://tracker.privatehd.com"
MaxUploadRatio = 3.0      # Higher ratio for private
MaxSeedingTime = 1209600  # 14 days minimum
RemoveTorrent = 4         # Must meet BOTH requirements
```

This ensures you maintain good standing on private trackers.

[Private tracker setup →](configuration/seeding.md#per-tracker-configuration)

### Can I schedule searches at specific times?

Currently, searches run on intervals:

```toml
SearchRequestsEvery = 300  # Every 5 minutes
```

For advanced scheduling, consider:
- Using cron to restart Torrentarr at specific times
- Adjusting intervals based on your indexer limits
- Request integration for on-demand searches

### How do I troubleshoot "No connection" errors?

**For qBittorrent:**
```bash
# Test connection
curl -u admin:password http://localhost:8080/api/v2/app/version

# Check if running
docker ps | grep qbittorrent
```

**For Arr instances:**
```bash
# Test API
curl -H "X-Api-Key: YOUR_KEY" http://localhost:7878/api/v3/system/status

# Check if running
docker ps | grep radarr
```

**Common fixes:**
1. Use container names in Docker (not `localhost`)
2. Verify ports are correct
3. Check firewall rules
4. Ensure services are running

[Connection troubleshooting →](troubleshooting/common-issues.md#connection-issues)

### Does Torrentarr support Windows?

Yes! Installation options:

1. **Docker Desktop**: Recommended for Windows
2. **Binary**: Download `torrentarr-windows-x64.exe` and `torrentarr-workers-windows-x64.exe` into the same directory from [GitHub Releases](https://github.com/Feramance/Torrentarr/releases)

**Note:** Use Docker or binary; from source requires the .NET SDK.

**Windows-specific notes:**
- Use Windows paths (e.g., `C:\Downloads`)
- PowerShell or CMD for commands
- Docker Desktop requires WSL2

[Binary installation →](getting-started/installation/binary.md)

### How often should I update Torrentarr?

Update frequency depends on your needs:

- **Stable releases**: Every 1-2 months
- **Security updates**: Immediately
- **Feature updates**: When you need new features
- **Development builds**: Only for testing

Enable auto-updates:
```toml
[Settings]
AutoUpdateEnabled = true
AutoUpdateCron = "0 3 * * 0"  # Sundays at 3 AM
```

[Auto-update guide →](features/auto-updates.md)

### Can I use Torrentarr with Plex/Jellyfin/Emby?

Yes! Torrentarr works with any media server:

1. Torrentarr → manages qBittorrent torrents
2. Radarr/Sonarr/Lidarr → organizes media
3. Plex/Jellyfin/Emby → serves media to users

Torrentarr doesn't interact directly with media servers - it works through the Arr stack.

### What's the performance impact of Torrentarr?

Typical resource usage:

- **CPU**: 1-5% average (spikes during scans)
- **RAM**: 100-300 MB
- **Disk**: ~50 MB (application + database)
- **Network**: Minimal (API calls only)

For 100+ torrents:
- CPU: 5-10% during checks
- RAM: 300-500 MB

[Performance tuning →](troubleshooting/performance.md)

### How do I report bugs?

Before reporting:

1. **Check logs** for error messages
2. **Search existing issues** on GitHub
3. **Try latest version** (bug might be fixed)

When reporting:

1. Go to [GitHub Issues](https://github.com/Feramance/Torrentarr/issues)
2. Click "New Issue"
3. Include:
   - Torrentarr version
   - Installation method
   - Error logs (redact sensitive info)
   - Steps to reproduce
   - Expected vs actual behavior

### Can I contribute without coding?

Yes! Non-code contributions:

- **Documentation**: Improve guides and examples
- **Testing**: Test new features and report issues
- **Support**: Help others in Discussions
- **Feedback**: Suggest improvements
- **Translations**: Help translate (future feature)

[Contributing guide →](development/index.md)

---

## Glossary

Quick reference for common terms used throughout Torrentarr documentation.

| Term | Definition |
|------|------------|
| **Arr / *Arr** | Collective term for Radarr (movies), Sonarr (TV shows), and Lidarr (music) |
| **API Key** | Authentication token for *Arr applications (Settings → General → Security) |
| **Blacklist** | Releases that should not be downloaded again |
| **Category** | qBittorrent label used to group torrents; must match between Torrentarr and Arr |
| **Custom Format (CF)** | Radarr/Sonarr scoring rules for release preferences |
| **ETA** | Estimated Time of Arrival — predicted download completion time |
| **Event Loop** | Continuous process monitoring torrents per *Arr instance |
| **FFprobe** | Media file analysis tool for validating completed native downloads |
| **Hash** | Unique 40-character hexadecimal torrent identifier |
| **Health Check** | Monitoring torrent status to detect stalled/failed downloads |
| **Instant Import** | Triggering Arr import immediately when download completes |
| **MaxETA** | Maximum allowed ETA before marking a torrent as failed |
| **Monitored** | Arr status indicating content should be automatically downloaded |
| **EF Core** | .NET ORM used by Torrentarr for SQLite |
| **Quality Cutoff** | Quality level that, once met, stops searching for upgrades |
| **Seed Ratio** | Upload/download ratio (1.0 = uploaded as much as downloaded) |
| **Stalled Torrent** | Torrent with no download progress, usually due to lack of seeders |
| **TOML** | Configuration file format used by Torrentarr (Tom's Obvious, Minimal Language) |
| **Tracker** | Server coordinating BitTorrent peers; public or private |
| **WebUI** | Torrentarr's web-based interface for monitoring and configuration |

### Default Port Numbers

| Service | Default Port |
|---------|--------------|
| Torrentarr WebUI | 6969 |
| qBittorrent | 8080 |
| Radarr | 7878 |
| Sonarr | 8989 |
| Lidarr | 8686 |
| Overseerr | 5055 |
| Ombi | 3579 |

---

## Quick Reference

### Essential Commands

```bash
# Start Torrentarr
torrentarr                              # native binary
docker start torrentarr                 # Docker
sudo systemctl start torrentarr         # Systemd

# View logs
docker logs -f torrentarr               # Docker
journalctl -u torrentarr -f             # Systemd
tail -f "$LOG_DIR"/torrentarr-$(date +%Y%m%d)*.log      # Native

# Access WebUI
http://localhost:6969/ui
```

### Essential Configuration

```toml
# Minimum config
[TorrentClient.qBit]
Host = "localhost"
Port = 8080
UserName = "admin"
Password = "adminpass"

[Radarr-Movies]
URI = "http://localhost:7878"
APIKey = "your-api-key"
Category = "radarr-movies"
```

### Common File Locations

- **Config**: `~/config/config.toml` or `/config/config.toml`
- **Database**: `~/config/torrentarr.db` or `/config/torrentarr.db`
- **Logs**: the resolved configuration data directory’s `logs/` subdirectory (normally `/config/logs/` in Docker)
- **WebUI**: `http://localhost:6969/ui`

---

## Related Documentation

### Getting Started
- [Installation Guide](getting-started/installation/index.md)
- [Quick Start](getting-started/quickstart.md)

### Configuration
- [Complete Configuration Reference](configuration/config-file.md)
- [qBittorrent Setup](configuration/qbittorrent.md)
- [Arr Configuration](configuration/arr/index.md)
- [Search Settings](configuration/search/index.md)

### Features
- [Automated Search](features/automated-search.md)
- [Instant Imports](features/instant-imports.md)
- [Health Monitoring](features/health-monitoring.md)
- [Custom Formats](features/custom-formats.md)

### Troubleshooting
- [Common Issues](troubleshooting/common-issues.md)
- [Docker Problems](troubleshooting/docker.md)
- [Performance Tuning](troubleshooting/performance.md)
- [Path Mapping](troubleshooting/path-mapping.md)

### Advanced
- [Advanced Topics](advanced/index.md)
- [CLI Reference](getting-started/index.md#command-line-reference)
- [API Documentation](webui/api.md)
- [Development Guide](development/index.md)

---

## Need More Help?

- 🐛 **Bug Reports**: [GitHub Issues](https://github.com/Feramance/Torrentarr/issues)
- 📚 **Documentation**: You're reading it!
- 🚀 **Quick Start**: [5-minute setup guide](getting-started/quickstart.md)

# qBittorrent Configuration

Torrentarr connects to qBittorrent's Web UI to monitor and manage torrents. This page covers all qBittorrent-related settings and how to configure the connection.

qBittorrent 4.1.0–4.1.4 reports tracker status as localized text rather than a machine-readable value. Torrentarr preserves tracker obligations when that status cannot be verified; upgrade to 4.1.5 or later for machine-readable tracker health evidence.

---

## Basic Connection Settings

qBittorrent settings belong to each `[TorrentClient.<id>]` section of your `config.toml` file. Here `qBit` is an example client ID.

### Required Settings

```toml
[TorrentClient.qBit]
# qBittorrent WebUI URL/IP - Can be found in Options > Web UI > "IP Address"
Host = "192.168.1.100"

# qBittorrent WebUI Port - Can be found in Options > Web UI > "Port"
Port = 8080

# qBittorrent WebUI Authentication
UserName = "admin"
Password = "your-password"

# If true, do not verify TLS certificates for HTTPS WebUI (self-signed certs).
# Disables MITM protection for that connection — use only on trusted networks.
SkipTLSVerify = false
```

!!! tip "Finding qBittorrent Settings"
    Open qBittorrent → **Tools** → **Options** → **Web UI** tab to find your connection details.

---

## Web UI Location

### Finding Your qBittorrent Web UI Settings

1. Open qBittorrent
2. Go to **Tools** → **Options** (or press `Alt+O`)
3. Navigate to the **Web UI** tab
4. Check the following:
   - **IP Address** – Use this for `Host` (use `localhost` or `127.0.0.1` if Torrentarr is on the same machine)
   - **Port** – Use this for `Port` (default: 8080)
   - **Authentication** section – Use these credentials for `UserName` and `Password`

### Example Values

| Setting | Example | Notes |
|---------|---------|-------|
| `Host` | `localhost` | Same machine as Torrentarr |
| `Host` | `192.168.1.100` | Different machine on local network |
| `Host` | `qbittorrent` | Docker container name in same network |
| `Port` | `8080` | Default qBittorrent WebUI port |
| `UserName` | `admin` | Default username |
| `Password` | `adminadmin` | Default password (change this!) |

---

## Authentication

### Standard Authentication

qBittorrent's Web UI requires username/password authentication by default:

```toml
[TorrentClient.qBit]
Host = "localhost"
Port = 8080
UserName = "admin"
Password = "your-secure-password"
```

!!! warning "Security Best Practice"
    **Never** use the default password in production! Change it in qBittorrent's Web UI settings.

### Bypassed Authentication

If you've enabled "Bypass authentication for clients on localhost" in qBittorrent's Web UI settings:

```toml
[TorrentClient.qBit]
Host = "localhost"
Port = 8080
UserName = ""      # Leave empty
Password = ""      # Leave empty
```

!!! danger "Security Warning"
    Bypassing authentication is **only safe** if qBittorrent's Web UI is not exposed to the internet or your local network. Only use this for single-machine setups.

### API key authentication

qBittorrent 5.2.0 and WebAPI 2.14.1 or later support bearer API keys. Generate
the key in qBittorrent under **Preferences → WebUI → API Key**, then select
**API key** authentication in the Torrentarr client's **Connection** settings.
[qBittorrent API key documentation](https://github.com/qbittorrent/qBittorrent/wiki/API-Key-Authentication-%28%E2%89%A5v5.2.0%29)

```toml
[TorrentClient.qBit]
Host = "https://qbittorrent.example"
Port = 443
AuthMode = "api-key"
APIKey = "qbt_..."
```

The default `AuthMode = "legacy"`
keeps existing username/password and bypass behavior. When rotating a key, replace
it in Torrentarr and reconnect. To clear it, switch to legacy authentication or
disable the client, then clear the key field. Config reads redact the stored key.
If qBittorrent responds with HTTP 403, check both the server version and the key.

---

## Headless Mode

Torrentarr can run in "headless mode" where it **only processes searches** without managing qBittorrent torrents. This is useful if you use a different download client (like Sabnzbd/NZBGet) but still want Torrentarr's automated search features.

### Enabling Headless Mode

```toml
[TorrentClient.qBit]
Disabled = true  # Run without qBittorrent torrent management
```

When `Disabled = true`:

- ✅ **Enabled:** Automated searches for missing media
- ✅ **Enabled:** Overseerr/Ombi request processing
- ✅ **Enabled:** Quality upgrade searches
- ❌ **Disabled:** Torrent health monitoring
- ❌ **Disabled:** Instant imports
- ❌ **Disabled:** Stalled torrent detection
- ❌ **Disabled:** Seeding management
- ❌ **Disabled:** Disk space monitoring

!!! tip "When to Use Headless Mode"
    - You use Usenet (Sabnzbd/NZBGet) for downloads
    - You still want Torrentarr's faster automated search features
    - You have a separate qBittorrent setup you don't want Torrentarr to touch

---

## Docker Configuration

### Same Docker Network

If qBittorrent and Torrentarr are in the same Docker network, use the **container name** as the host:

```toml
[TorrentClient.qBit]
Host = "qbittorrent"  # Docker container name
Port = 8080
UserName = "admin"
Password = "password"
```

**Docker Compose example:**

```yaml
services:
  qbittorrent:
    image: linuxserver/qbittorrent:latest
    container_name: qbittorrent
    ports:
      - "8080:8080"
    networks:
      - media

  torrentarr:
    image: feramance/torrentarr:latest
    container_name: torrentarr
    networks:
      - media
    volumes:
      - /path/to/config:/config

networks:
  media:
```

### Different Networks or Host Network

If qBittorrent is on the host network or a different Docker network, use the **host IP** or **domain name**:

```toml
[TorrentClient.qBit]
Host = "192.168.1.100"  # Host machine IP
Port = 8080
UserName = "admin"
Password = "password"
```

---

## Troubleshooting Connection Issues

### Test Connection Manually

You can test if Torrentarr can reach qBittorrent's API:

```bash
# Replace with your actual values
HOST="localhost"
PORT="8080"
USER="admin"
PASS="password"

# Test login (should return "Ok.")
curl -i --header "Referer: http://$HOST:$PORT" \
  --data "username=$USER&password=$PASS" \
  http://$HOST:$PORT/api/v2/auth/login
```

Expected response:
```
HTTP/1.1 200 OK
...
Ok.
```

### Common Issues

#### "Connection refused" or "Connection timeout"

**Causes:**

- qBittorrent is not running
- Wrong `Host` or `Port` in config
- Firewall blocking connection
- qBittorrent Web UI is disabled

**Solutions:**

1. ✅ Verify qBittorrent is running
2. ✅ Check **Tools** → **Options** → **Web UI** is enabled
3. ✅ Verify `Host` and `Port` match qBittorrent's settings
4. ✅ Check firewall rules allow connections to port 8080
5. ✅ Try `Host = "localhost"` if on the same machine

---

#### "Invalid username or password"

**Causes:**

- Wrong `UserName` or `Password`
- Authentication bypass is enabled but credentials still provided

**Solutions:**

1. ✅ Check credentials in qBittorrent **Web UI** settings
2. ✅ If using authentication bypass, set `UserName = ""` and `Password = ""`
3. ✅ Try logging into qBittorrent's Web UI manually with the same credentials

---



#### Docker: "Name or service not known"

**Causes:**

- Containers are not in the same Docker network
- Wrong container name used

**Solutions:**

1. ✅ Verify both containers are in the same network:
   ```bash
   docker network inspect <network-name>
   ```
2. ✅ Use the exact container name (check `docker ps`)
3. ✅ Try using host IP instead of container name
4. ✅ Ensure qBittorrent's port is exposed if accessing from different networks

---

#### "Unauthorized" errors

**Causes:**

- Session cookie expired
- qBittorrent restarted
- Ban due to too many failed login attempts

**Solutions:**

1. ✅ Restart Torrentarr to establish a new session
2. ✅ Check qBittorrent logs for ban messages
3. ✅ Wait 30 minutes if IP is temporarily banned
4. ✅ Verify credentials are correct

---

## Multi-qBittorrent Support (v5.7.x+)

!!! success "New in v5.7.0"
    Torrentarr now supports managing torrents across **multiple qBittorrent instances** simultaneously! This enables load balancing, redundancy, VPN isolation, and more.

### Overview

With multi-instance support, you can configure multiple qBittorrent instances and Torrentarr will:

- ✅ Monitor torrents across **all instances** for each Arr category
- ✅ Track instance health and automatically skip offline instances
- ✅ Allow torrents to be managed regardless of which instance they're on
- ✅ Retain legacy single-instance section names while validating current client settings

### How It Works

**Key Concept:** Each Arr instance (Radarr/Sonarr/Lidarr) monitors ALL qBittorrent instances. Torrents are identified by **category**, not by which instance they're on.

**Example:**
- Radarr can send downloads to ANY available qBit instance
- Torrentarr monitors ALL instances for torrents in the `radarr-movies` category
- If a Radarr torrent appears on `default` or `seedbox`, Torrentarr manages it the same way

### Configuration Syntax

All qBittorrent instances are treated equally. `qBit` is an ordinary client ID; it can be renamed or deleted like any other instance. Configure each client under `[TorrentClient.<id>]`:

```toml
[TorrentClient.qBit]  # Main instance (conventional name, not special in code)
Host = "localhost"
Port = 8080
UserName = "admin"
Password = "adminpass"

[TorrentClient.qBit-seedbox]  # Second instance (same priority as the first)
Host = "192.168.1.100"
Port = 8080
UserName = "admin"
Password = "seedboxpass"

[TorrentClient.qBit-vpn]  # Third instance
Host = "10.8.0.2"
Port = 8080
UserName = "admin"
Password = "vpnpass"
```

!!! note "Client identity"
    Choose a unique ID for each `[TorrentClient.<id>]` section. IDs compare case-insensitively; use letters, digits, hyphens and underscores for new UI-managed IDs. Existing quoted IDs are preserved during migration when they have an unambiguous persisted identity. Blank IDs, the `|` delimiter, malformed Unicode, and rare names whose uppercase form is not ordinal-equivalent (for example an ID containing the long-s character `ſ`) are rejected rather than conflating independent timers or receipts. If historical client identities conflict, keep the existing database and resolve the conflicting configuration and evidence before resuming automation; Torrentarr does not guess which client corresponds to old state. Old root `[qBit]`/`[qBit-name]` tables are converted on load, not accepted as current config editor sections.

### WebUI Configuration Management

!!! tip "Easy Instance Management"
    You can manage qBittorrent instances directly from the WebUI without manually editing the config file!

Torrentarr's WebUI provides a graphical interface for managing multiple qBittorrent instances:

**Features:**
- ✅ View all configured instances with status indicators
- ✅ Add new instances with form validation
- ✅ Edit existing instance settings (host, port, credentials)
- ✅ Delete instances
- ✅ Rename instances while preserving configuration
- ✅ Enable/disable instances without removing them

**Accessing the Config Editor:**
1. Navigate to `http://your-torrentarr-host:6969/ui`
2. Open **Settings → Torrent Clients** in the navigation menu
3. Use the **Add Instance** button at the lower right, or a row's Configure or Delete controls

**Adding a New Instance:**
1. Click the **Add Instance** button
2. Fill in the form:
   - **Display Name**: Custom identifier (e.g., "qBit-seedbox")
   - **Host**: qBittorrent WebUI hostname or IP address
   - **Port**: qBittorrent WebUI port (usually 8080)
   - **Username**: qBittorrent authentication username (optional)
   - **Password**: qBittorrent authentication password (optional)
   - **Disabled**: Toggle to temporarily disable instance
3. Click "Save" to apply changes
4. Restart Torrentarr to activate the new instance

For more details, see the [WebUI Configuration Editor](../webui/config-editor.md) documentation.

### Use Cases

#### 1. Home + Seedbox Setup

Combine local qBittorrent for fast downloads with remote seedbox for long-term seeding:

```toml
[TorrentClient.qBit]
Host = "localhost"
Port = 8080
UserName = "admin"
Password = "localpass"

[TorrentClient.qBit-seedbox]
Host = "seedbox.example.com"
Port = 8080
UserName = "admin"
Password = "seedboxpass"
```

#### 2. Multiple VPN Endpoints

Run different qBittorrent instances behind different VPN connections:

```toml
[TorrentClient.qBit]
Host = "10.8.0.2"  # US VPN
Port = 8080
UserName = "admin"
Password = "password"

[TorrentClient.qBit-eu]
Host = "10.8.0.3"  # EU VPN
Port = 8080
UserName = "admin"
Password = "password"

[TorrentClient.qBit-asia]
Host = "10.8.0.4"  # Asia VPN
Port = 8080
UserName = "admin"
Password = "password"
```

#### 3. Docker Multi-Container

Isolate different trackers or content types in separate containers:

```toml
[TorrentClient.qBit]
Host = "qbittorrent-public"  # Docker container for public torrents
Port = 8080
UserName = "admin"
Password = "password"

[TorrentClient.qBit-private]
Host = "qbittorrent-private"  # Docker container for private trackers
Port = 8080
UserName = "admin"
Password = "password"
```

**Docker Compose:**
```yaml
services:
  qbittorrent-public:
    image: linuxserver/qbittorrent:latest
    container_name: qbittorrent-public
    ports:
      - "8080:8080"
    networks:
      - media

  qbittorrent-private:
    image: linuxserver/qbittorrent:latest
    container_name: qbittorrent-private
    ports:
      - "8081:8080"
    networks:
      - media

  torrentarr:
    image: feramance/torrentarr:latest
    networks:
      - media
    volumes:
      - ./config:/config
```

### Instance Health Monitoring

Torrentarr automatically monitors the health of each instance and handles failures gracefully:

- **Healthy instances:** Torrents are processed normally
- **Offline instances:** Skipped during each scan loop
- **Failed instances:** Logged but don't block processing of other instances

Check instance health via the WebUI or API:

```bash
curl http://localhost:6969/api/status | jq '.qbitInstances'
```

Response:
```json
{
  "default": {
    "alive": true,
    "host": "localhost",
    "port": 8080,
    "version": "4.6.0"
  },
  "seedbox": {
    "alive": true,
    "host": "192.168.1.100",
    "port": 8080,
    "version": "4.5.5"
  },
  "vpn": {
    "alive": false,
    "host": "10.8.0.2",
    "port": 8080,
    "version": null,
    "error": "Connection timeout"
  }
}
```

### Performance Considerations

Select each client's scan interval according to API capacity and desired response time. New clients default to 30 seconds. Allowed values are 5, 15, 30, 60, 90, and 120 seconds:

```toml
[TorrentClient.local]
TorrentScanIntervalSeconds = 30
```

Clients sharing a filesystem use the fastest client's interval for coordinated free space checks. `Settings.LoopSleepTimer` controls Arr catalog synchronization into SQLite independently of torrent scans.

### Troubleshooting Multi-Instance

#### Instance Not Detected

**Symptoms:** Only `default` instance appears in `/api/status`

**Solutions:**

1. ✅ Check that each `[TorrentClient.<id>]` has its own unique ID
2. ✅ Verify connectivity: `curl http://HOST:PORT/api/v2/app/version`
3. ✅ Check credentials match qBittorrent settings
4. ✅ Review logs for "Failed to initialize instance" messages

#### Torrents Not Processing on Secondary Instance

**Symptoms:** Torrents on `seedbox` ignored, only `default` processed

**Solutions:**

1. ✅ Verify category exists on all instances (Torrentarr creates them automatically)
2. ✅ Check category spelling is exact (case-sensitive)
3. ✅ Confirm torrents have correct Arr tags
4. ✅ Check instance is healthy in `/api/status`

#### Category Creation Fails

**Symptoms:** "Failed to create category on instance X" in logs

**Solutions:**

1. ✅ Verify qBittorrent user has category creation permissions
2. ✅ Check qBittorrent version compatibility
3. ✅ Create category manually in qBittorrent Web UI as workaround
4. ✅ Verify qBittorrent has write access to category save paths

### Migration from Single to Multi-Instance

Migrating from a single qBittorrent instance to multiple is seamless:

**Step 1:** Backup config
```bash
cp ~/config/config.toml ~/config/config.toml.backup
```

**Step 2:** Add new instance sections to `config.toml`
```toml
[TorrentClient.qBit-seedbox]
Host = "192.168.1.100"
Port = 8080
UserName = "admin"
Password = "password"
```

**Step 3:** Restart Torrentarr
```bash
systemctl restart torrentarr  # OR docker restart torrentarr
```

**Step 4:** Verify detection
```bash
curl http://localhost:6969/api/status | jq '.qbitInstances'
```

!!! info "No Database Migration Required"
    The database automatically recreates on restart with the new schema. All torrents will be re-scanned and tracked across all instances.

### Additional Resources

For related documentation, see:

- [API Documentation](../webui/api.md)

---

## Managed Categories & Seeding Settings

Torrentarr can manage qBittorrent categories independently of Radarr/Sonarr/Lidarr. This is useful for torrents that aren't tracked by any Arr instance, such as manually added downloads, private tracker torrents, or long-term seeds.

### Overview

When you add categories to the `ManagedCategories` list, Torrentarr spawns a dedicated worker process that:

- Monitors all torrents in those categories across all configured qBittorrent instances
- Applies download/upload rate limits per torrent
- Enforces ratio and seeding time limits
- Automatically removes torrents when conditions are met (keeps downloaded files)

### Configuration

Add `ManagedCategories` and `CategorySeeding` to your chosen `[TorrentClient.<id>]` section:

```toml
[TorrentClient.qBit]
Host = "localhost"
Port = 8080
UserName = "admin"
Password = "adminpass"

# Categories managed directly by qBit (not by Arr instances)
ManagedCategories = ["downloads", "private-tracker", "manual"]

# Default seeding settings applied to all managed categories
[TorrentClient.qBit.CategorySeeding]
DownloadRateLimitPerTorrent = -1   # KB/s (-1 = no limit)
UploadRateLimitPerTorrent = -1     # KB/s (-1 = no limit)
MaxUploadRatio = -1                # -1 = no limit (e.g. 2.0 = 200%)
MaxSeedingTime = -1                # Seconds (-1 = no limit, 604800 = 7 days)
RemoveTorrent = -1                 # Removal policy (see below)
```

### CategorySeeding Fields

| Field | Default | Unit | Description |
|-------|---------|------|-------------|
| `DownloadRateLimitPerTorrent` | `-1` | KB/s | Per-torrent download speed limit. `-1` disables the limit. |
| `UploadRateLimitPerTorrent` | `-1` | KB/s | Per-torrent upload speed limit. `-1` disables the limit. |
| `MaxUploadRatio` | `-1` | ratio | Maximum share ratio before removal action. `-1` disables. |
| `MaxSeedingTime` | `-1` | seconds | Maximum seeding duration before removal action. `-1` disables. Met when qBittorrent `seeding_time` reaches this value, **or** when Torrentarr has observed a stalled upload (`stalledUP`) for this long. Client-reported seeding time is evaluated first. The stalled clock is not `last_activity`; it persists across Torrentarr restarts and unavailable reads. A positively observed interruption or confirmed absence resets it; queue/pause time does not count. HnR still uses actual `seeding_time` and can block deletion. |
| `RemoveTorrent` | `-1` | mode | When to remove the torrent (see table below). |

### RemoveTorrent Modes

| Value | Mode | Behavior |
|-------|------|----------|
| `-1` | Never | Do not remove torrents automatically |
| `1` | On Ratio | Remove when `MaxUploadRatio` is reached |
| `2` | On Time | Remove when `MaxSeedingTime` is reached |
| `3` | Ratio OR Time | Remove when **either** limit is reached (whichever comes first) |
| `4` | Ratio AND Time | Remove only when **both** limits are reached |

!!! note "Torrent Removal"
    When Torrentarr removes a torrent, the torrent entry is removed from qBittorrent but **downloaded files are preserved** on disk (`delete_files=False`).

### Examples

#### Seed to 2:1 ratio, then remove

```toml
[TorrentClient.qBit]
ManagedCategories = ["downloads"]

[TorrentClient.qBit.CategorySeeding]
MaxUploadRatio = 2.0
RemoveTorrent = 1
```

#### Seed for 7 days or until 3:1 ratio

```toml
[TorrentClient.qBit]
ManagedCategories = ["private-tracker"]

[TorrentClient.qBit.CategorySeeding]
MaxUploadRatio = 3.0
MaxSeedingTime = 604800
RemoveTorrent = 3
```

#### Rate-limit uploads to 500 KB/s, no auto-removal

```toml
[TorrentClient.qBit]
ManagedCategories = ["long-term-seed"]

[TorrentClient.qBit.CategorySeeding]
UploadRateLimitPerTorrent = 500
RemoveTorrent = -1
```

#### Multi-instance with different seeding policies

```toml
[TorrentClient.qBit]
ManagedCategories = ["downloads"]

[TorrentClient.qBit.CategorySeeding]
MaxUploadRatio = 2.0
MaxSeedingTime = 604800
RemoveTorrent = 3

[TorrentClient.qBit-seedbox]
Host = "192.168.1.100"
Port = 8080
UserName = "admin"
Password = "password"
ManagedCategories = ["long-term-seed"]

[TorrentClient.qBit-seedbox.CategorySeeding]
MaxUploadRatio = 5.0
RemoveTorrent = 1
```

### Viewing Managed Categories in the WebUI

The **qBittorrent** tab in the WebUI displays all managed categories with live statistics:

- **Torrent and seeding counts** per category
- **Total size** of torrents in each category
- **Average ratio and seeding time**
- **Configured seeding limits** (max ratio, max time, removal mode)
- **Managed By** indicator showing whether each category is managed by qBit or an Arr instance

Categories refresh automatically at the selected torrent client’s configured `TorrentScanIntervalSeconds` (30 seconds by default). The aggregate view uses the shortest observed client interval while each client retains its own snapshot cadence. This is independent of the "Live Arr" setting.

!!! warning "Category Conflicts"
    `ManagedCategories` cannot overlap with categories used by Arr instances. The WebUI configuration editor validates this automatically.

---

## Advanced Configuration

### Custom TLS/SSL

If qBittorrent's Web UI uses HTTPS:

```toml
[TorrentClient.qBit]
Host = "https://qbittorrent.example.com"  # Include https://
Port = 443
UserName = "admin"
Password = "password"
```

!!! info "Certificate Validation"
    Torrentarr validates SSL certificates by default. Self-signed certificates may cause connection errors. Consider using a proper certificate or a reverse proxy with valid TLS.

### Reverse Proxy

If qBittorrent is behind a reverse proxy (like Nginx or Traefik):

```toml
[TorrentClient.qBit]
Host = "https://qbit.mydomain.com"  # Final WebUI endpoint, including scheme
Port = 443                          # Reverse proxy port
UserName = "admin"
Password = "password"
```

Torrentarr does not follow qBittorrent HTTP redirects. Configure the final WebUI endpoint (including the correct HTTP or HTTPS scheme) rather than an address which redirects. This prevents a state-changing request or authentication data from being replayed at another endpoint. After an explicit session refusal, credentials can be renewed, but a mutation is not resent until the next fresh evaluation.

**Nginx example:**

```nginx
location /qbittorrent/ {
    proxy_pass http://localhost:8080/;
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header Referer "";
}
```

Then configure Torrentarr:

```toml
[TorrentClient.qBit]
Host = "mydomain.com/qbittorrent"
Port = 443
UserName = "admin"
Password = "password"
```

---

## Complete Example

### Minimal Local Setup

```toml
[TorrentClient.qBit]
Host = "localhost"
Port = 8080
UserName = "admin"
Password = "my-secure-password"
```

### Docker Setup (Same Network)

```toml
[TorrentClient.qBit]
Host = "qbittorrent"
Port = 8080
UserName = "admin"
Password = "my-secure-password"
```

### Headless Mode (Search Only)

```toml
[TorrentClient.qBit]
Disabled = true
```

---

## Next Steps

Now that qBittorrent is configured, set up your Arr instances:

- [Radarr Configuration](arr/radarr.md)
- [Sonarr Configuration](arr/sonarr.md)
- [Lidarr Configuration](arr/lidarr.md)

Or explore other settings:

- [Configuration Overview](index.md)
- [Torrent Settings](torrents.md)
- [Search Settings](search/index.md)

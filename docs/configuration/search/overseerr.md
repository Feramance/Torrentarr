# Seerr Integration

> In native file-log commands below, set `LOG_DIR` to the resolved configuration data directory’s `logs` subdirectory (for example `LOG_DIR=/path/to/data/logs`). Substitute the configured worker name as needed. See [log locations and naming](../../troubleshooting/debug-logging.md).

!!! tip "Requestrr Integration"
    Want Discord-based requests? You can use Requestrr with an Overseerr backend,
    then Torrentarr will automatically process those requests.
    [**→ Requestrr Integration Guide**](requestrr.md)

Seerr is a request management and media discovery tool. Torrentarr polls Seerr for movie and TV requests and prioritizes eligible missing items in Radarr and Sonarr. The legacy Overseerr API is also supported. Both servers use the existing `EntrySearch.Overseerr` table and `Overseerr` keys. Keep those settings as-is to continue using Overseerr. If you migrate to Seerr, update `OverseerrURI` or `OverseerrAPIKey` only if the address or key changes.

## Overview

When Seerr integration is enabled, Torrentarr will:

- **Monitor Seerr Requests**: Periodically check for new requests (movies/TV shows)
- **Trigger Automated Searches**: Tell Radarr/Sonarr to search for requested content
- **Respect Request Status**: Only process requests based on their approval/availability status
- **Support 4K Instances**: Separate handling for standard and 4K Radarr/Sonarr instances
- **Cache Release Dates**: Skip searches for content not yet released

---

## How It Works

### Request Flow

```mermaid
graph LR
    A[User Makes Request in Seerr] --> B[Seerr Marks as Approved/Pending]
    B --> C[Torrentarr Polls Seerr API]
    C --> D[Torrentarr Filters by Status & Release Date]
    D --> E[Torrentarr Triggers Search in Arr]
    E --> F[Arr Searches Indexers]
    F --> G[Torrent Downloaded to qBittorrent]
    G --> H[Torrentarr Monitors & Imports]
    H --> I[Seerr Marks as Available]
```

### Key Features

1. **Approved-Only Mode**: Only search for requests that have been approved by admins
2. **Unreleased Content**: Skip searching for movies/shows not yet released
3. **4K Support**: Separate handling for 4K requests using `Is4K` flag
4. **Status Filtering**: Only process requests in "processing" state (not already available)
5. **Efficient Polling**: Caches release dates to avoid redundant API calls

---

When Ombi and Seerr are both enabled, either can give an item request priority.
Torrentarr saves their verified requests separately per Arr instance. A failed
poll keeps the last verified requests from that provider; disabling it removes
its contribution without clearing the other provider's. Changing Seerr's 4K
setting does not carry priority across the two modes. On upgrade, older flags
without provider attribution can remain during an incomplete first refresh
while the observed policy stays unchanged; Torrentarr never assigns them to
either provider.

## Configuration

### Basic Setup (Movies)

```toml
[Radarr-Movies]
Managed = true
URI = "http://localhost:7878"
APIKey = "your-radarr-api-key"
Category = "radarr-movies"

[Radarr-Movies.EntrySearch]
SearchMissing = true  # Must be enabled for request integration
SearchLimit = 5
SearchRequestsEvery = 300  # Seconds between request checks

[Radarr-Movies.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "your-overseerr-api-key"
ApprovedOnly = true  # Only search approved requests
Is4K = false  # Standard quality instance
SkipTLSVerify = false  # Seerr HTTPS only; independent of Arr SkipTLSVerify
```

### Basic Setup (TV Shows)

```toml
[Sonarr-Series]
Managed = true
URI = "http://localhost:8989"
APIKey = "your-sonarr-api-key"
Category = "sonarr-series"

[Sonarr-Series.EntrySearch]
SearchMissing = true
SearchLimit = 5
SearchRequestsEvery = 300  # Seconds between request checks

[Sonarr-Series.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "your-overseerr-api-key"
ApprovedOnly = true
Is4K = false
```

### 4K Instance Setup

For a dedicated 4K Radarr instance:

```toml
[Radarr-4K]
Managed = true
URI = "http://localhost:7879"  # Different port for 4K instance
APIKey = "your-4k-radarr-api-key"
Category = "radarr-4k"

[Radarr-4K.EntrySearch]
SearchMissing = true
SearchLimit = 3  # Lower limit for 4K (fewer releases)
CustomFormatUnmetSearch = true  # Enforce custom format requirements

[Radarr-4K.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "your-overseerr-api-key"
ApprovedOnly = true
Is4K = true  # IMPORTANT: Set to true for 4K instances
```

---

## Configuration Reference

### Required Settings

| Setting | Type | Required | Description |
|---------|------|----------|-------------|
| `SearchOverseerrRequests` | Boolean | Yes | Enable Seerr integration |
| `OverseerrURI` | String | Yes | Full URL to Seerr (e.g., `http://localhost:5055`) |
| `OverseerrAPIKey` | String | Yes | API key from Seerr settings |

Use the final HTTP or HTTPS service URL, including any configured reverse-proxy base path. Authenticated requests do not follow redirects, so an address that redirects to another endpoint must be updated explicitly.

### Optional Settings

| Setting | Type | Default | Description |
|---------|------|---------|-------------|
| `ApprovedOnly` | Boolean | `true` | Only process approved requests (ignore pending) |
| `Is4K` | Boolean | `false` | Set to `true` for 4K instances, `false` for standard |

### Parent Settings (Required)

Seerr integration **requires** these parent settings to be enabled:

```toml
[Radarr-Movies.EntrySearch]
SearchMissing = true  # REQUIRED: Enables search functionality
SearchRequestsEvery = 300  # Seconds between request checks
SearchLimit = 5  # Optional: Max concurrent searches
```

---

## Setup Instructions

### 1. Generate Seerr API Key

1. Open Seerr web interface (e.g., `http://localhost:5055`)
2. Navigate to **Settings** → **General**
3. Scroll down to **API Key** section
4. Copy the API key (or generate a new one)
5. Paste it into your Torrentarr config as `OverseerrAPIKey`

### 2. Verify Seerr Configuration

Ensure Seerr is properly configured:

- **Radarr/Sonarr Integration**: Seerr must be connected to your Arr instances
- **Quality Profiles**: Set default quality profiles for requests
- **Root Folders**: Configure root folders for Radarr/Sonarr
- **User Permissions**: Users should have permission to request content

### 3. Configure Torrentarr

Add the `[EntrySearch.Overseerr]` section to each Arr instance that should process Seerr requests:

```toml
[Radarr-Movies.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "abc123def456"
ApprovedOnly = true
Is4K = false
```

### 4. Restart Torrentarr

```bash
# Docker
docker restart torrentarr

# systemd
sudo systemctl restart torrentarr

# Direct
# Stop and restart the torrentarr process
```

### 5. Verify Integration

Check logs for Seerr activity:

```bash
# Docker
docker logs -f torrentarr 2>&1 | grep -i seerr

# Native
tail -f "$LOG_DIR"/worker-Radarr-Movies-$(date +%Y%m%d)*.log | grep -i seerr
```

Expected log entries:
```
INFO - Seerr requests: 5 pending, 2 approved
INFO - Triggering search for Seerr request: Movie Title (2024)
DEBUG - Seerr URI: http://localhost:5055
DEBUG - Seerr API Key: ***
```

---

## Request Processing Behavior

### Approved-Only Mode (`ApprovedOnly = true`)

Torrentarr will **only** search for requests that have been:
- Approved by an admin in Seerr
- Not already available in your library
- Released (not scheduled for future release)

**Request States Processed:**
- ✅ **Approved** → Torrentarr triggers search in Arr
- ❌ **Pending** → Ignored
- ❌ **Available** → Ignored (already in library)
- ❌ **Declined** → Ignored

### Unavailable Mode (`ApprovedOnly = false`)

Torrentarr will search for **any** requests that are:
- Not yet available in your library
- Released (not scheduled for future release)

**Request States Processed:**
- ✅ **Approved** → Torrentarr triggers search
- ✅ **Pending** → Torrentarr triggers search
- ❌ **Available** → Ignored (already in library)
- ❌ **Declined** → Ignored

!!! warning "Automatic Approval"
    Setting `ApprovedOnly = false` lets Torrentarr prioritize eligible pending requests during a missing-search pass. Approval status in the provider stays as set by its users.

---

## 4K Instance Configuration

### When to Use 4K Instances

Use separate 4K instances if:
- You maintain separate libraries for 4K and 1080p content
- You have different quality profiles for 4K content
- You want to control 4K access separately (e.g., Plex/Emby user restrictions)

### Seerr 4K Setup

In Seerr, configure separate Radarr/Sonarr instances for 4K:

1. **Settings** → **Radarr/Sonarr**
2. Add a new instance for 4K content
3. Set **Is 4K Server** to **Yes**
4. Configure quality profiles for 4K

### Torrentarr 4K Configuration

Create a separate Arr section with `Is4K = true`:

```toml
# Standard instance
[Radarr-Movies]
Managed = true
URI = "http://localhost:7878"
APIKey = "standard-api-key"
Category = "radarr-movies"

[Radarr-Movies.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "overseerr-api-key"
Is4K = false  # Standard quality

# 4K instance
[Radarr-4K]
Managed = true
URI = "http://localhost:7879"
APIKey = "4k-api-key"
Category = "radarr-4k"

[Radarr-4K.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "overseerr-api-key"
Is4K = true  # 4K quality
```

!!! tip "API Key Reuse"
    Both instances can use the **same Seerr API key**. Torrentarr filters requests based on the `Is4K` flag.

---

## Advanced Configuration

### Example 1: Public Instance with Manual Approval

For public Plex servers where admins review all requests:

```toml
[Radarr-Movies.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "your-api-key"
ApprovedOnly = true  # Admins must approve first
Is4K = false

[Radarr-Movies.EntrySearch]
SearchMissing = true
SearchRequestsEvery = 600  # Seconds between request checks
SearchLimit = 3  # Limit concurrent searches
```

### Example 2: Private Instance with Auto-Approval

For family/friends servers where all requests are trusted:

```toml
[Radarr-Movies.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "your-api-key"
ApprovedOnly = false  # Auto-approve all requests
Is4K = false

[Radarr-Movies.EntrySearch]
SearchMissing = true
SearchRequestsEvery = 60  # Seconds between request checks
SearchLimit = 10  # Higher concurrent search limit
```

### Example 3: Dual Instance (Standard + 4K)

For setups with both standard and 4K libraries:

```toml
# Standard Radarr
[Radarr-Movies]
Managed = true
URI = "http://localhost:7878"
APIKey = "standard-api-key"
Category = "radarr-movies"

[Radarr-Movies.EntrySearch]
SearchMissing = true
SearchRequestsEvery = 300  # Seconds between request checks

[Radarr-Movies.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "shared-api-key"
ApprovedOnly = true
Is4K = false

# 4K Radarr
[Radarr-4K]
Managed = true
URI = "http://localhost:7879"
APIKey = "4k-api-key"
Category = "radarr-4k"

[Radarr-4K.EntrySearch]
SearchMissing = true
SearchRequestsEvery = 600  # Seconds between request checks
SearchLimit = 2  # Fewer concurrent searches

[Radarr-4K.EntrySearch.Overseerr]
SearchOverseerrRequests = true
OverseerrURI = "http://localhost:5055"
OverseerrAPIKey = "shared-api-key"
ApprovedOnly = true
Is4K = true  # Separate 4K flag
```

---

## Troubleshooting

### Requests Not Being Searched

**Symptoms:** Seerr requests remain "Requested" or "Approved" but aren't searched

**Solutions:**

1. ✅ Verify `SearchMissing = true` in `[Search]` section
2. ✅ Check `SearchOverseerrRequests = true`
3. ✅ Ensure `OverseerrURI` is correct (include `http://` or `https://`)
4. ✅ Test API key manually:
   ```bash
   curl -H "X-Api-Key: your-api-key" http://localhost:5055/api/v1/request
   ```
5. ✅ Check Torrentarr logs for Seerr errors:
   ```bash
   tail -f "$LOG_DIR"/worker-Radarr-Movies-$(date +%Y%m%d)*.log | grep -i seerr
   ```
6. ✅ Verify content has been **released** (not scheduled for future date)

---

### Connection Errors

**Symptoms:** "Couldn't connect to Seerr" in logs

**Solutions:**

1. ✅ Verify Seerr is running:
   ```bash
   curl http://localhost:5055
   ```
2. ✅ Check `OverseerrURI` uses correct protocol (`http://` vs `https://`)
3. ✅ Ensure no trailing slashes in URI (`http://localhost:5055`, not `http://localhost:5055/`)
4. ✅ Verify firewall rules if Seerr is on a different machine
5. ✅ Check Docker network connectivity (if using containers):
   ```bash
   docker exec torrentarr ping seerr
   ```

---

### Wrong Requests Processed (4K Issues)

**Symptoms:** 4K requests going to standard instance (or vice versa)

**Solutions:**

1. ✅ Verify `Is4K` setting matches your Radarr/Sonarr instance type:
   - Standard instance: `Is4K = false`
   - 4K instance: `Is4K = true`
2. ✅ Check Seerr has separate 4K instances configured
3. ✅ Ensure Seerr requests are marked correctly (4K flag set)
4. ✅ Review Torrentarr logs for request filtering:
   ```bash
   tail -f "$LOG_DIR"/worker-Radarr-4K-$(date +%Y%m%d)*.log | grep -i "4k\|is4k"
   ```

---

### Release Date Caching Issues

**Symptoms:** Torrentarr ignores requests for content not yet released

**Explanation:** Torrentarr caches release dates from TMDB/TVDB via Seerr API to avoid searching for unreleased content.

**Solutions:**

1. ✅ Verify release date in Seerr matches actual release
2. ✅ Wait until release date passes
3. ✅ Restart Torrentarr to clear cache:
   ```bash
   docker restart torrentarr  # Docker
   sudo systemctl restart torrentarr  # systemd
   ```
4. ✅ Check logs for release date detection:
   ```bash
   tail -f "$LOG_DIR"/worker-Radarr-Movies-$(date +%Y%m%d)*.log | grep -i "release"
   ```

---

### Approved Requests Not Triggering

**Symptoms:** Requests approved in Seerr, but Torrentarr doesn't search

**Solutions:**

1. ✅ Verify `ApprovedOnly = true` in config
2. ✅ Check request status in Seerr (must be "Approved", not "Pending")
3. ✅ Ensure content is not already marked "Available" in Seerr
4. ✅ Check Radarr/Sonarr has the content as "Monitored"
5. ✅ Review Torrentarr search logs:
   ```bash
   tail -f "$LOG_DIR"/worker-Radarr-Movies-$(date +%Y%m%d)*.log | grep -i "search\|seerr"
   ```

---

## API Rate Limiting

Torrentarr uses these polling settings:

- **Batch Requests**: Fetches all requests in paginated batches (100 per page)
- **Release Date Cache**: Avoids redundant API calls for release date lookups
- **Configurable Polling**: `SearchRequestsEvery` controls check frequency

### Recommended Polling Intervals

| Instance Size | `SearchRequestsEvery` | Effective Check Interval |
|---------------|------------------------|--------------------------|
| Small (<10 requests/day) | 600 | 10 minutes |
| Medium (10-50 requests/day) | 300 | 5 minutes |
| Large (50+ requests/day) | 60 | 1 minute |

!!! tip "Optimize Performance"
    Higher `SearchRequestsEvery` values reduce API calls but increase latency for request processing. Balance based on your request volume and user expectations.

---

## Integration with Other Features

### Combined with Missing Search

Seerr requests work **alongside** regular missing content searches:

```toml
[Radarr-Movies.EntrySearch]
SearchMissing = true  # Search monitored missing content
SearchLimit = 10  # Total concurrent searches

[Radarr-Movies.EntrySearch.Overseerr]
SearchOverseerrRequests = true  # Also search Seerr requests
ApprovedOnly = true
```

Torrentarr will:
1. Prioritize eligible requested content in Radarr
2. Search for other eligible missing content
3. Apply `SearchLimit` across both groups

---

### Quality Upgrades with Seerr

Combine Seerr requests with quality upgrades:

```toml
[Radarr-Movies.EntrySearch]
SearchMissing = true
QualityUnmetSearch = true  # Search for unmet quality profiles

[Radarr-Movies.EntrySearch.Overseerr]
SearchOverseerrRequests = true
ApprovedOnly = true
```

This ensures:
- New Seerr requests are prioritized during the next missing-search pass
- Existing content is upgraded when better releases appear

---

### Custom Formats with Seerr

Enforce custom format scores for Seerr requests:

```toml
[Radarr-Movies.EntrySearch]
SearchMissing = true
CustomFormatUnmetSearch = true  # Search for CF score improvements
ForceMinimumCustomFormat = true  # Block releases below CF threshold

[Radarr-Movies.EntrySearch.Overseerr]
SearchOverseerrRequests = true
ApprovedOnly = true
```

This ensures Seerr requests respect your custom format requirements (e.g., no hardcoded subs, proper codecs).

---

## Best Practices

### Security

- **Protect API Keys**: Never commit `OverseerrAPIKey` to public repositories
- **Config file**: Store Seerr settings (including API key) in `config.toml` with restricted permissions, or use the WebUI Config Editor. Torrentarr does not support per-setting environment variable overrides.
- **HTTPS**: Use HTTPS for Seerr if exposed to the internet
- **Reverse Proxy**: Place Seerr behind a reverse proxy (Nginx, Caddy, Traefik)

### Performance

- **Adjust Polling**: Set `SearchRequestsEvery` based on request volume
- **Limit Searches**: Keep `SearchLimit` reasonable to avoid overwhelming indexers
- **Monitor Logs**: Watch for rate limiting or connection errors

### User Experience

- **Approval Workflow**: Use `ApprovedOnly = true` for public servers to control content
- **Auto-Approval**: Use `ApprovedOnly = false` for trusted users/family
- **Request Notifications**: Configure Seerr notifications to alert users when content is available

---

## Docker Compose Example

Complete Docker Compose setup with Seerr integration:

```yaml
version: '3.8'
services:
  seerr:
    image: ghcr.io/seerr-team/seerr:latest
    container_name: seerr
    environment:
      - LOG_LEVEL=info
      - TZ=America/New_York
    ports:
      - "5055:5055"
    volumes:
      - /path/to/seerr/config:/app/config
    restart: unless-stopped

  torrentarr:
    image: feramance/torrentarr:latest
    container_name: torrentarr
    environment:
      - TZ=America/New_York
      - TORRENTARR_CONFIG=/config/config.toml
    volumes:
      - /path/to/torrentarr/config:/config
    depends_on:
      - seerr
    restart: unless-stopped
```

For this Compose example, set `OverseerrURI = "http://seerr:5055"`. Configure Seerr in `config.toml` under `[Radarr-Movies.EntrySearch.Overseerr]`: `SearchOverseerrRequests`, `OverseerrURI`, `OverseerrAPIKey`, `ApprovedOnly`, `Is4K`.

---

## Comparison: Seerr vs Ombi

| Feature | Seerr | Ombi |
|---------|-----------|------|
| **User Interface** | Modern, React-based | Older, Angular-based |
| **Media Discovery** | Advanced (TMDB integration) | Basic |
| **Request Management** | Full workflow (approve/decline/comment) | Basic approval |
| **4K Support** | Native | Limited |
| **User Permissions** | Granular (per-user quotas, limits) | Basic roles |
| **Performance** | Fast, lightweight | Can be slow with many users |
| **Torrentarr Support** | Full support (approved/unavailable modes, 4K) | Approved and pending requests |

---

## Next Steps

- **Configure Ombi Integration:** [Ombi Configuration](ombi.md)
- **General Search Configuration:** [Search Configuration](index.md)
- **Radarr Setup:** [Radarr Configuration](../arr/radarr.md)
- **Sonarr Setup:** [Sonarr Configuration](../arr/sonarr.md)
- **Troubleshooting:** [Common Issues](../../troubleshooting/common-issues.md)

# Docker Installation

Docker is the recommended way to run Torrentarr. It provides an isolated, consistent environment that works across all platforms.

## Prerequisites

- Docker installed ([Get Docker](https://docs.docker.com/get-docker/))
- Docker Compose installed (optional but recommended)
- qBittorrent running and accessible
- At least one Arr instance (Radarr, Sonarr, or Lidarr)

## Quick Start

### Using Docker Run

```bash
docker run -d \
  --name torrentarr \
  --restart unless-stopped \
  -p 6969:6969 \
  -v /path/to/config:/config \
  -e PUID=1000 \
  -e PGID=1000 \
  -e TZ=America/New_York \
  feramance/torrentarr:latest
```

### Using Docker Compose

Create a `docker-compose.yml` file:

```yaml
version: "3.8"

services:
  torrentarr:
    image: feramance/torrentarr:latest
    container_name: torrentarr
    restart: unless-stopped
    ports:
      - "6969:6969"
    volumes:
      - /path/to/config:/config
      - /path/to/downloads:/downloads  # Same as qBittorrent
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
```

Then run:

```bash
docker-compose up -d
```

## Image tags

| Tag | Use when |
|-----|----------|
| `feramance/torrentarr:stable` | Prefer the latest feature/fix release (patch/minor/major only; excludes weekly dependency builds) |
| `feramance/torrentarr:latest` | Prefer the newest published release, including weekly dependency builds |
| `feramance/torrentarr:nightly` | Bleeding-edge per-commit builds from `master` |
| `feramance/torrentarr:vX.Y.Z-N` | Pin an exact version (e.g. `v6.14.3-1`) |
| `feramance/torrentarr:X.Y.Z-N` | Same pin without `v` (e.g. `6.14.3-1`, Unraid-friendly) |

Most production installs should use `:stable` or a pinned `v…` tag. Use `:latest` if you want weekly dependency builds automatically.

## Configuration

### Environment Variables

| Variable | Default | Description |
|----------|---------|-------------|
| `TORRENTARR_CONFIG` | `/config/config.toml` | Path to config file |
| `PUID` | `1000` | User ID for file permissions |
| `PGID` | `1000` | Group ID for file permissions |
| `TZ` | `UTC` | Timezone (e.g., `America/New_York`, `Europe/London`) |

`PUID` and `PGID` should match the host user and group that own the directory
mounted at `/config` (`id -u` and `id -g` on Linux). The image attempts to repair
ownership inside `/config` at startup, then runs Torrentarr as that non-root identity. If
the host filesystem rejects part of the repair, existing files may still require
host-side permission changes. Do
not use a `user:` override unless you intentionally want Docker to provide the
runtime identity itself; a non-root override prevents the entrypoint from
repairing ownership.

### Volume Mapping

!!! warning "Path Mapping is Critical"
    Torrentarr, qBittorrent, and your Arr instances MUST all see the same paths for downloads. This is the #1 cause of issues with Docker setups.

**Required volumes:**

- `/config` - Configuration files and database
- `/downloads` - Must match qBittorrent and Arr download paths

**Example:**

If qBittorrent downloads to `/downloads/torrents`, and Radarr expects files in `/downloads/torrents`, then Torrentarr needs the same mount:

```yaml
services:
  qbittorrent:
    volumes:
      - /mnt/storage/downloads:/downloads

  radarr:
    volumes:
      - /mnt/storage/downloads:/downloads

  torrentarr:
    volumes:
      - /mnt/storage/downloads:/downloads  # Same path!
```

## Docker Compose Example (Complete)

Here's a complete example with qBittorrent, Radarr, and Torrentarr:

```yaml
version: "3.8"

services:
  qbittorrent:
    image: lscr.io/linuxserver/qbittorrent:latest
    container_name: qbittorrent
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
      - WEBUI_PORT=8080
    volumes:
      - /path/to/qbittorrent/config:/config
      - /path/to/downloads:/downloads
    ports:
      - "8080:8080"
      - "6881:6881"
      - "6881:6881/udp"
    restart: unless-stopped

  radarr:
    image: lscr.io/linuxserver/radarr:latest
    container_name: radarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - /path/to/radarr/config:/config
      - /path/to/downloads:/downloads
      - /path/to/movies:/movies
    ports:
      - "7878:7878"
    restart: unless-stopped

  torrentarr:
    image: feramance/torrentarr:latest
    container_name: torrentarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - /path/to/torrentarr/config:/config
      - /path/to/downloads:/downloads  # Must match!
    ports:
      - "6969:6969"
    restart: unless-stopped
    depends_on:
      - qbittorrent
      - radarr
```

## Image Tags

| Tag | Description |
|-----|-------------|
| `stable` | Latest feature/fix release (patch/minor/major; recommended for production) |
| `latest` | Newest published release, including weekly dependency builds |
| `nightly` | Per-commit development build from `master` |
| `vX.Y.Z-N` | Pinned version (e.g. `v6.14.3-1`) |
| `X.Y.Z-N` | Same pin without `v` (e.g. `6.14.3-1`, Unraid-friendly) |

**Recommended:** Use `:stable` or a pinned `v…` tag for production, `:nightly` for testing new features.

## Unraid

Do **not** reuse the qBitrr Community Applications template as-is. Torrentarr is a different image and listens on **6969** by default (or `[WebUI].Port` in `config.toml`), not qBitrr’s 8080.

1. Add a container with repository `feramance/torrentarr:latest` (or pin `feramance/torrentarr:v6.14.3` / `feramance/torrentarr:6.14.3`).
2. Map host port **6969** to container **6969** (unless you changed `[WebUI].Port`).
3. Map `/config` to a persistent appdata path (`TORRENTARR_CONFIG` defaults to `/config/config.toml`).
4. Put Torrentarr on the **same Docker network** as qBittorrent (for example `qbittorrentvpn`) and your Arr containers so hostnames like `qbittorrentvpn` / `radarr` resolve.
5. After changing the image tag, **force a pull** (`Pull the image` / recreate) — Unraid will keep an old local image if you only edit the tag field.

qBittorrent 5.2+ is supported. ICMP ping is not required; connectivity uses HTTP/TCP against `Settings.PingURLS`.

## First Run

1. **Start the container:**
   ```bash
   docker-compose up -d
   ```

2. **Check logs:**
   ```bash
   docker logs -f torrentarr
   ```

3. **Configuration file created:**
   Torrentarr will generate `/config/config.toml` on first run

4. **Stop the container to edit config:**
   ```bash
   docker-compose down
   ```

5. **Edit the configuration:**
   ```bash
   nano /path/to/config/config.toml
   ```

6. **Start again:**
   ```bash
   docker-compose up -d
   ```

See the [First Run Guide](../quickstart.md) for detailed configuration steps.

## Accessing the WebUI

Once running, access the WebUI at:

```
http://localhost:6969/ui
```

Or replace `localhost` with your server's IP address.

## Updating

### Docker Compose

```bash
docker-compose pull
docker-compose up -d
```

### Docker Run

```bash
docker pull feramance/torrentarr:latest
docker stop torrentarr
docker rm torrentarr
# Run the docker run command again
```

!!! tip "Docker updates"
    Torrentarr can show when a new release is available, but its built-in updater cannot update Docker installations. Pull the updated image and recreate the container using the commands above or your container manager, keeping the existing volume mappings and configuration.

## Troubleshooting Quick Reference

Having issues? Here are the most common fixes. For detailed troubleshooting, see the [Docker Troubleshooting Guide](../../troubleshooting/docker.md).

### Quick Fixes

| Issue | Quick Fix |
|-------|-----------|
| Container won't start | `docker logs torrentarr` to check errors |
| Permission denied | `sudo chown -R 1000:1000 /path/to/config` |
| Can't connect to qBittorrent | Use container name (`qbittorrent:8080`) if on same network |
| Path not found | Ensure identical volume mappings across all containers |
| Database locked | Stop duplicate containers: `docker ps --filter name=torrentarr` |
| High CPU/memory | Set `LogLevel = "INFO"` and add resource limits |

### Essential Diagnostics

```bash
# Check logs
docker logs torrentarr

# Check container status
docker ps | grep torrentarr

# Check networking
docker exec torrentarr ping -c 3 qbittorrent

# Check paths
docker exec torrentarr ls -la /downloads
```

### Common Configuration Fixes

**Network connectivity:**
```toml
[TorrentClient.qBit]
Host = "qbittorrent"  # Use container name
Port = 8080

[Radarr-Movies]
URI = "http://radarr:7878"  # Use container name
```

**Permissions (docker-compose.yml):**
```yaml
environment:
  - PUID=1000  # Match your user's UID
  - PGID=1000  # Match your user's GID
```

**All containers must use identical volume mappings:**
```yaml
volumes:
  - /mnt/storage/downloads:/downloads  # Same path everywhere
```

For comprehensive troubleshooting including import failures, database issues, and performance optimization, see the [Docker Troubleshooting Guide](../../troubleshooting/docker.md).

---

## Advanced Configuration

### Custom Network

Create a dedicated network for your media stack:

```yaml
networks:
  media:
    driver: bridge

services:
  torrentarr:
    networks:
      - media
    # ... rest of config
```

### Resource Limits

Docker resource limits are optional. If required for your host, size them from measured startup/catalog-refresh peaks and sustained CPU usage with all enabled workers. A low memory cap can kill a worker; a low CPU quota can delay protection and recovery. Confirm ordinary and peak processing after applying limits.

### Health Checks

Add a health check:

```yaml
services:
  torrentarr:
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:6969/api/health"]
      interval: 30s
      timeout: 10s
      retries: 3
      start_period: 40s
```

## Docker Compose Examples

### Example 1: Complete Media Stack

Full stack with qBittorrent, Radarr, Sonarr, and Torrentarr:

```yaml
version: "3.8"

networks:
  media:
    driver: bridge

services:
  qbittorrent:
    image: lscr.io/linuxserver/qbittorrent:latest
    container_name: qbittorrent
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
      - WEBUI_PORT=8080
    volumes:
      - ./qbittorrent:/config
      - /mnt/storage/downloads:/downloads
    ports:
      - "8080:8080"
      - "6881:6881"
      - "6881:6881/udp"
    networks:
      - media
    restart: unless-stopped

  radarr:
    image: lscr.io/linuxserver/radarr:latest
    container_name: radarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - ./radarr:/config
      - /mnt/storage/downloads:/downloads
      - /mnt/storage/movies:/movies
    ports:
      - "7878:7878"
    networks:
      - media
    restart: unless-stopped

  sonarr:
    image: lscr.io/linuxserver/sonarr:latest
    container_name: sonarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - ./sonarr:/config
      - /mnt/storage/downloads:/downloads
      - /mnt/storage/tv:/tv
    ports:
      - "8989:8989"
    networks:
      - media
    restart: unless-stopped

  torrentarr:
    image: feramance/torrentarr:latest
    container_name: torrentarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - ./torrentarr:/config
      - /mnt/storage/downloads:/downloads
    ports:
      - "6969:6969"
    networks:
      - media
    depends_on:
      - qbittorrent
      - radarr
      - sonarr
    restart: unless-stopped
```

### Example 2: With Overseerr

Add request management:

```yaml
version: "3.8"

networks:
  media:
    driver: bridge

services:
  # ... qbittorrent, radarr, sonarr from above ...

  overseerr:
    image: lscr.io/linuxserver/overseerr:latest
    container_name: overseerr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - ./overseerr:/config
    ports:
      - "5055:5055"
    networks:
      - media
    restart: unless-stopped

  torrentarr:
    image: feramance/torrentarr:latest
    container_name: torrentarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - ./torrentarr:/config
      - /mnt/storage/downloads:/downloads
    ports:
      - "6969:6969"
    networks:
      - media
    depends_on:
      - qbittorrent
      - radarr
      - sonarr
      - overseerr
    restart: unless-stopped
```

### Example 3: With VPN

Run qBittorrent through VPN:

```yaml
version: "3.8"

services:
  vpn:
    image: qmcgaw/gluetun
    container_name: vpn
    cap_add:
      - NET_ADMIN
    environment:
      - VPN_SERVICE_PROVIDER=nordvpn
      - VPN_TYPE=openvpn
      - OPENVPN_USER=your_username
      - OPENVPN_PASSWORD=your_password
      - SERVER_COUNTRIES=United States
    volumes:
      - ./gluetun:/gluetun
    ports:
      - "8080:8080"  # qBittorrent WebUI
      - "6881:6881"  # qBittorrent
      - "6881:6881/udp"
    restart: unless-stopped

  qbittorrent:
    image: lscr.io/linuxserver/qbittorrent:latest
    container_name: qbittorrent
    network_mode: "service:vpn"  # Route through VPN
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
      - WEBUI_PORT=8080
    volumes:
      - ./qbittorrent:/config
      - /mnt/storage/downloads:/downloads
    depends_on:
      - vpn
    restart: unless-stopped

  # radarr, sonarr, torrentarr don't need VPN
  radarr:
    image: lscr.io/linuxserver/radarr:latest
    # ... normal config, NOT through VPN
```

### Example 4: With Traefik Reverse Proxy

```yaml
version: "3.8"

networks:
  web:
    external: true
  media:
    driver: bridge

services:
  torrentarr:
    image: feramance/torrentarr:latest
    container_name: torrentarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - ./torrentarr:/config
      - /mnt/storage/downloads:/downloads
    networks:
      - web
      - media
    labels:
      - "traefik.enable=true"
      - "traefik.http.routers.torrentarr.rule=Host(`torrentarr.yourdomain.com`)"
      - "traefik.http.routers.torrentarr.entrypoints=websecure"
      - "traefik.http.routers.torrentarr.tls.certresolver=letsencrypt"
      - "traefik.http.services.torrentarr.loadbalancer.server.port=6969"
    restart: unless-stopped
```

## Best Practices

### 1. Use Named Volumes for Config

```yaml
volumes:
  torrentarr-config:

services:
  torrentarr:
    volumes:
      - torrentarr-config:/config  # Persistent, managed by Docker
      - /mnt/storage/downloads:/downloads
```

### 2. Set Proper Restart Policies

```yaml
services:
  torrentarr:
    restart: unless-stopped  # Don't restart if manually stopped
```

### 3. Use Health Checks

```yaml
services:
  torrentarr:
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:6969/api/health"]
      interval: 30s
      timeout: 10s
      retries: 3
      start_period: 40s
```

### 4. Enable Logging Limits

```yaml
services:
  torrentarr:
    logging:
      driver: "json-file"
      options:
        max-size: "10m"
        max-file: "3"
```

### 5. Use Docker Secrets for API Keys

```yaml
secrets:
  radarr_api_key:
    file: ./secrets/radarr_api_key.txt

services:
  torrentarr:
    secrets:
      - radarr_api_key
    environment:
      - RADARR_API_KEY_FILE=/run/secrets/radarr_api_key
```

## Migration from Other Setups

### From Native Install

1. **Copy config:**
   ```bash
   cp ~/.config/Torrentarr/config.toml /path/to/docker/config/
   ```

2. **Copy database:**
   ```bash
   cp ~/.config/Torrentarr/*.db /path/to/docker/config/
   ```

3. **Update paths in config.toml:**
   - Change `/home/user/downloads` to `/downloads`

4. **Start Docker container**

### From Unraid

1. Use the Torrentarr image (`feramance/torrentarr:latest` or a version tag). Do not keep the qBitrr CA template ports/image.
2. Map `/config` and put the container on the same Docker network as qBittorrent and Arr.
3. Force-pull after changing tags (`v6.12.4` or `6.12.4` both work).
4. Import existing `config.toml` if desired.

## Performance Tips

### 1. Optimize Volume Performance

**Use delegated/cached mounts on macOS:**
```yaml
volumes:
  - /mnt/storage/downloads:/downloads:delegated
```

### 2. Reduce Image Size

**Use specific version tags:**
```yaml
image: feramance/torrentarr:v6.14.3-1  # Not latest
```

### 3. Limit Log Output

```yaml
environment:
  - ConsoleLevel in config.toml [Settings]  # Not DEBUG
```

### 4. Use Local DNS

```yaml
services:
  torrentarr:
    dns:
      - 1.1.1.1
      - 1.0.0.1
    extra_hosts:
      - "radarr:192.168.1.100"
      - "qbittorrent:192.168.1.100"
```

## Next Steps

Ready to configure Torrentarr?

1. **Configure qBittorrent** - [qBittorrent Setup Guide](../../configuration/qbittorrent.md)
2. **Configure Arr Instances** - [Arr Configuration Guide](../../configuration/arr/index.md)
3. **First Run** - [Complete the First Run Setup](../quickstart.md)
4. **Troubleshooting** - [Docker-Specific Issues](../../troubleshooting/docker.md)

---

## Related Documentation

- [Configuration File Reference](../../configuration/config-file.md) - Complete TOML syntax
- [Environment Variables](../../configuration/environment.md) - All ENV vars
- [Path Mapping Guide](../../troubleshooting/path-mapping.md) - Fix path issues
- [Docker Troubleshooting](../../troubleshooting/docker.md) - Comprehensive Docker guide
- [WebUI Access](../../webui/index.md) - Access the web interface

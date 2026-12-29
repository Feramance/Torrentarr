# Docker Troubleshooting

This page covers Docker-specific issues with Torrentarr and their solutions.

---

## Container Won't Start

### Symptom: Container exits immediately after starting

**Check container logs:**

```bash
docker logs torrentarr
```

**Common Causes & Solutions:**

#### 1. Config File Missing or Invalid

**Error:** `FileNotFoundError: [Errno 2] No such file or directory: '/config/config.toml'`

**Solution:**

```bash
# Generate default config
docker run --rm -v /path/to/config:/config feramance/torrentarr:latest --gen-config

# Or create directory and let Torrentarr generate it
mkdir -p /path/to/config
docker-compose up -d torrentarr
```

#### 2. Permission Issues

**Error:** `UnauthorizedAccessException` or `Permission denied` for a file under `/config`

**Solution:**

```bash
# Match the host account used by the container environment.
id -u
id -g
```

Set those values on the container:

```yaml
services:
  torrentarr:
    image: feramance/torrentarr:latest
    environment:
      - PUID=1000  # replace with the output of `id -u`
      - PGID=1000  # replace with the output of `id -g`
    volumes:
      - /path/to/config:/config
```

The entrypoint repairs `/config` ownership before starting Torrentarr. If the
volume is read-only or the filesystem rejects `chown`, fix the host mount
permissions or choose IDs that already have write access.

#### 3. Invalid TOML Syntax

**Error:** `tomlkit.exceptions.ParseError`

**Solution:**

1. Validate config with online TOML parser
2. Check for:
   - Missing quotes around strings
   - Unescaped backslashes in regex (should be `\\b`, not `\b`)
   - Mismatched brackets `[]` or braces `{}`

---

## Networking Issues

### Can't Connect to qBittorrent in Same Docker Network

**Symptom:** `Connection refused` when qBittorrent container is running

**Solution: Use Container Name, Not Localhost**

```yaml
services:
  qbittorrent:
    container_name: qbittorrent
    image: linuxserver/qbittorrent:latest
    networks:
      - mediastack

  torrentarr:
    image: feramance/torrentarr:latest
    networks:
      - mediastack
    volumes:
      - ./config:/config

networks:
  mediastack:
```

**config.toml:**

```toml
[TorrentClient.qBit]
Host = "qbittorrent"  # Use container name, NOT "localhost"
Port = 8080
```

---

### Can't Connect to qBittorrent on Host Network

**Symptom:** qBittorrent is running on host, Torrentarr in Docker can't connect

**Solution: Use Special Docker Host Alias**

**macOS/Windows:**

```toml
[TorrentClient.qBit]
Host = "host.docker.internal"  # Special DNS name
Port = 8080
```

**Linux:**

```toml
[TorrentClient.qBit]
Host = "172.17.0.1"  # Docker bridge IP
Port = 8080
```

**Or use host network mode:**

```yaml
services:
  torrentarr:
    image: feramance/torrentarr:latest
    network_mode: host  # Use host's network directly
    volumes:
      - ./config:/config
```

```toml
[TorrentClient.qBit]
Host = "localhost"  # Now localhost works
Port = 8080
```

!!! warning "Host Network Mode"
    `network_mode: host` bypasses Docker networking. WebUI will be exposed on host's port 6969 directly.

---

### Can't Access WebUI from Browser

**Symptom:** Browser shows "Connection refused" to http://localhost:6969

**Check port mapping:**

```yaml
services:
  torrentarr:
    image: feramance/torrentarr:latest
    ports:
      - "6969:6969"  # host:container
```

**Test from host:**

```bash
curl http://localhost:6969/api/health
```

**If using custom port:**

```yaml
services:
  torrentarr:
    ports:
      - "7000:6969"  # Access via http://localhost:7000
```

**Firewall check:**

```bash
# Linux
sudo ufw allow 6969/tcp

# Check if port is listening
netstat -tuln | grep 6969
```

---

## Volume & Path Issues

### Path Mismatch Between Containers

**Symptom:** Imports fail, "Path not found" errors

**Problem:**

qBittorrent and Arr containers have different volume mappings for the same physical location.

**Example of WRONG setup:**

```yaml
services:
  qbittorrent:
    volumes:
      - /mnt/storage/torrents:/downloads  # qBit sees it as /downloads

  radarr:
    volumes:
      - /mnt/storage/torrents:/data/torrents  # Radarr sees it as /data/torrents
```

Radarr tells qBittorrent to save to `/data/torrents/Movie.mkv`, but qBittorrent doesn't know that path!

**Solution: Use Consistent Paths**

```yaml
services:
  qbittorrent:
    volumes:
      - /mnt/storage/torrents:/data/torrents  # Same inside path

  radarr:
    volumes:
      - /mnt/storage/torrents:/data/torrents  # Same inside path

  torrentarr:
    volumes:
      - /mnt/storage/torrents:/data/torrents  # Same inside path
```

**config.toml:**

```toml
[TorrentClient.qBit]
DownloadPath = "/data/torrents"
```

---

### Torrentarr Can't See Completed Downloads

**Symptom:** Torrents complete but Torrentarr doesn't trigger import

**Check volume mapping:**

```bash
# List files inside Torrentarr container
docker exec torrentarr ls -la /data/torrents

# Compare with qBittorrent save path
docker exec qbittorrent ls -la /downloads
```

**Solution:**

Map the same **host directory** to the same **container path** in all containers.

```yaml
services:
  qbittorrent:
    volumes:
      - /mnt/storage:/data  # Host -> Container

  radarr:
    volumes:
      - /mnt/storage:/data  # Same mapping

  torrentarr:
    volumes:
      - /mnt/storage:/data  # Same mapping
```

---

## Environment Variables

### Config Not Being Honored

**Symptom:** Settings from environment variables not taking effect

**Supported environment variables:**

```yaml
services:
  torrentarr:
    image: feramance/torrentarr:latest
    environment:
      - CONSOLE_LEVEL=DEBUG
      - QBIT_HOST=qbittorrent
      - QBIT_PORT=8080
      - WEBUI_HOST=0.0.0.0
      - WEBUI_PORT=6969
```

**Note:** Config file values take precedence over environment variables.

**To debug:**

```bash
docker exec torrentarr printenv | grep -i qbit
```

---

## Container Health

### Container Constantly Restarting

**Check restart policy:**

```yaml
services:
  torrentarr:
    restart: unless-stopped  # or "always", "on-failure"
```

**Check crash logs:**

```bash
# View last 100 lines before crash
docker logs --tail 100 torrentarr

# Follow logs in real-time
docker logs -f torrentarr
```

**Common causes:**

1. **Config error:** Fix config.toml syntax
2. **Missing dependencies:** Use official image (not custom builds)
3. **Out of memory:** Increase Docker memory limit
4. **Database corruption:** Stop the Host, all Workers and any standalone WebUI using the data directory. Preserve the database, sidecars and recovery journals, then follow [offline recovery](database.md#2-database-corruption). Do not delete the active database.

---

### High Memory Usage

**Check container stats:**

```bash
docker stats torrentarr
```

**Solutions:**

1. **Check any configured memory limit:** Allow enough memory for measured cold-start and active catalog peaks as well as steady use. Do not impose a fixed low cap or disable swap just to report lower memory usage.

2. **Reduce logging:**
   ```toml
   [Settings]
   ConsoleLevel = "WARNING"
```

3. **Disable WebUI live updates:**
   ```toml
   [WebUI]
   LiveArr = false
```

---

## Multi-Container Setup

### Complete Docker Compose Example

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
      - ./qbittorrent/config:/config
      - /mnt/storage:/data
    ports:
      - "8080:8080"
      - "6881:6881"
      - "6881:6881/udp"
    restart: unless-stopped
    networks:
      - mediastack

  radarr:
    image: lscr.io/linuxserver/radarr:latest
    container_name: radarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - ./radarr/config:/config
      - /mnt/storage:/data
    ports:
      - "7878:7878"
    restart: unless-stopped
    networks:
      - mediastack

  sonarr:
    image: lscr.io/linuxserver/sonarr:latest
    container_name: sonarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - ./sonarr/config:/config
      - /mnt/storage:/data
    ports:
      - "8989:8989"
    restart: unless-stopped
    networks:
      - mediastack

  torrentarr:
    image: feramance/torrentarr:latest
    container_name: torrentarr
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=America/New_York
    volumes:
      - ./torrentarr/config:/config
      - /mnt/storage:/data
    ports:
      - "6969:6969"
    restart: unless-stopped
    depends_on:
      - qbittorrent
      - radarr
      - sonarr
    networks:
      - mediastack

networks:
  mediastack:
    driver: bridge
```

**Matching config.toml:**

```toml
[TorrentClient.qBit]
DownloadPath = "/data/torrents"
Host = "qbittorrent"  # Docker service name
Port = 8080
UserName = "admin"
Password = "password"

[Radarr-Movies]
URI = "http://radarr:7878"  # Docker service name
APIKey = "your-api-key"
Category = "radarr-movies"

[Sonarr-TV]
URI = "http://sonarr:8989"  # Docker service name
APIKey = "your-api-key"
Category = "sonarr-tv"

[Settings]

[WebUI]
Host = "0.0.0.0"
Port = 6969


```

---

## Debugging Commands

### View Logs

```bash
# All logs
docker logs torrentarr

# Last 50 lines
docker logs --tail 50 torrentarr

# Follow logs in real-time
docker logs -f torrentarr

# Save logs to file
docker logs torrentarr > torrentarr.log 2>&1
```

### Inspect Container

```bash
# View container details
docker inspect torrentarr

# Check network connectivity
docker exec torrentarr ping -c 3 qbittorrent

# Test curl inside container
docker exec torrentarr curl http://qbittorrent:8080/api/v2/app/version

# Check files inside container
docker exec torrentarr ls -la /config
docker exec torrentarr cat /config/config.toml
```

### Container Shell Access

```bash
# Open shell inside running container
docker exec -it torrentarr /bin/sh

# Or bash if available
docker exec -it torrentarr /bin/bash

# Check environment variables
docker exec torrentarr printenv

# Check process
docker exec torrentarr ps aux | grep torrentarr
```

### Test Connectivity

```bash
# From host to container
curl http://localhost:6969/api/health

# From container to qBittorrent
docker exec torrentarr curl -v http://qbittorrent:8080/api/v2/app/version

# From container to Radarr
docker exec torrentarr curl -H "X-Api-Key: your-api-key" http://radarr:7878/api/v3/system/status
```

---

## Updating Torrentarr

### Pull Latest Image

```bash
# Stop container
docker-compose down torrentarr

# Pull latest image
docker-compose pull torrentarr

# Start container
docker-compose up -d torrentarr

# Or all at once
docker-compose pull && docker-compose up -d
```

### Rollback to Previous Version

```bash
# Use specific version tag
docker-compose down torrentarr
docker pull feramance/torrentarr:5.1.0  # Specific version
docker-compose up -d torrentarr
```

**Or in docker-compose.yml:**

```yaml
services:
  torrentarr:
    image: feramance/torrentarr:5.1.0  # Pin to specific version
```

---

## Backup & Restore

### Backup Configuration

```bash
# Backup config directory
tar -czf torrentarr-backup-$(date +%Y%m%d).tar.gz ./torrentarr/config/

# Or just the config file
cp ./torrentarr/config/config.toml torrentarr-config-backup.toml
```

### Restore Configuration

```bash
# Extract backup
tar -xzf torrentarr-backup-20250326.tar.gz

# Or copy config
cp torrentarr-config-backup.toml ./torrentarr/config/config.toml

# Restart container
docker-compose restart torrentarr
```

---

## Performance Tuning

### Resource Limits

Use Docker resource limits only if needed for your host and size them using your measured workload. There is no universal safe CPU or RAM quota for a workload-dependent, multi-worker application. Verify normal scans, startup and catalog refresh after any change.

### Logging Configuration

```yaml
services:
  torrentarr:
    logging:
      driver: "json-file"
      options:
        max-size: "10m"   # Max log file size
        max-file: "3"     # Keep 3 log files
```

---

## Common Docker Errors

### `dial tcp: lookup qbittorrent: no such host`

**Cause:** Containers not in same Docker network

**Solution:**

```yaml
services:
  qbittorrent:
    networks:
      - mediastack  # Add network

  torrentarr:
    networks:
      - mediastack  # Add same network

networks:
  mediastack:
```

---

### `driver failed programming external connectivity`

**Cause:** Port already in use

**Solution:**

```bash
# Check what's using the port
sudo netstat -tulpn | grep 6969

# Kill process or change port mapping
```

```yaml
services:
  torrentarr:
    ports:
      - "7000:6969"  # Use different host port
```

---

### `error while creating mount source path: mkdir: read-only file system`

**Cause:** Host directory doesn't exist or is read-only

**Solution:**

```bash
# Create directory first
mkdir -p /path/to/config

# Check permissions
ls -ld /path/to/config
sudo chown -R 1000:1000 /path/to/config
```

---

## Related Documentation

- [Installation: Docker](../getting-started/installation/docker.md)
- [Common Issues](common-issues.md)
- [qBittorrent Configuration](../configuration/qbittorrent.md)

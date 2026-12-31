# Process Management

> In native file-log commands below, set `LOG_DIR` to the resolved configuration data directory’s `logs` subdirectory (for example `LOG_DIR=/path/to/data/logs`). Substitute the configured worker name as needed. See [log locations and naming](../troubleshooting/debug-logging.md).

Torrentarr Host supervises a **separate `Torrentarr.Workers` process for each
managed Arr instance**. Each Worker runs its own search and torrent loops.
The WebUI and Host-managed jobs remain separate from those processes.

## Overview

Torrentarr's process management provides:

- **Task isolation**: Search and torrent loops run concurrently per Arr instance
- **Automatic Restart**: Failed tasks are automatically restarted
- **Restart Limits**: Prevents infinite restart loops
- **Real-Time Monitoring**: Track task status via WebUI or logs
- **Graceful Shutdown**: Clean cancellation of all worker tasks

---

## Architecture

### Process Structure

```
Torrentarr.Host
├── Web UI (Kestrel, always online)
├── WorkerProcessSupervisor
│   ├── Radarr Worker process (search and torrent loops)
│   ├── Sonarr Worker process (search and torrent loops)
│   ├── Lidarr Worker process (search and torrent loops)
│   └── Readarr Worker process (search and torrent loops)
├── QBit-only category tasks
├── Free space / failed / recheck orchestrator
└── Auto-update background service
```

### Process and storage boundaries

- Search and torrent loops run within their Arr Worker. A failed Worker does
  not stop the Host or the WebUI.
- The supervisor uses process identity and heartbeats to restart failed Workers.
  An isolated missing heartbeat read is not by itself proof of a failed Worker.
- Host and Workers share the SQLite WAL database and the Host's published
  configuration. Stop the Host and its Workers before offline database repair.
- The separate WebUI-only mode does not start Arr Workers.

---

## Auto-Restart Configuration

### Configuration Options

Add these settings to your `config.toml` under `[Settings]`:

```toml
[Settings]
# Enable automatic process restart (default: true)
AutoRestartProcesses = true

# Maximum restarts within the restart window (default: 5)
MaxProcessRestarts = 5

# Time window for counting restarts in seconds (default: 300 = 5 minutes)
ProcessRestartWindow = 300

# Delay before restarting a failed process in seconds (default: 5)
ProcessRestartDelay = 5
```

### How It Works

1. **Process Failure Detection**: Torrentarr detects when an Arr process terminates unexpectedly
2. **Restart Attempt**: If `AutoRestartProcesses = true`, Torrentarr waits `ProcessRestartDelay` seconds
3. **Restart Count Tracking**: Restart timestamp is recorded for the process
4. **Window Check**: Torrentarr checks if restarts exceed `MaxProcessRestarts` within `ProcessRestartWindow`
5. **Decision**:
   - ✅ **Within Limits**: Process is restarted
   - ❌ **Exceeds Limits**: Auto-restart is disabled for that process (prevents infinite loops)

### Restart Window Explained

The restart window prevents infinite restart loops when a process has a persistent issue:

**Example:**
- `MaxProcessRestarts = 5`
- `ProcessRestartWindow = 300` (5 minutes)

**Scenario 1: Transient Failure (Restarts Allowed)**
```
00:00 - Process starts
00:05 - Process crashes → Restart #1
00:10 - Process crashes → Restart #2
00:15 - Process crashes → Restart #3
00:20 - Process stable (no more crashes)
Result: Restarts continue (within limits)
```

**Scenario 2: Persistent Failure (Restarts Disabled)**
```
00:00 - Process starts
00:05 - Process crashes → Restart #1
00:10 - Process crashes → Restart #2
00:15 - Process crashes → Restart #3
00:20 - Process crashes → Restart #4
00:25 - Process crashes → Restart #5
00:30 - Process crashes → Auto-restart DISABLED (5 restarts in 30 seconds)
Result: Process remains stopped to prevent loop
```

---

## Configuration Examples

### Example 1: Default Settings (Balanced)

```toml
[Settings]
AutoRestartProcesses = true
MaxProcessRestarts = 5
ProcessRestartWindow = 300  # 5 minutes
ProcessRestartDelay = 5     # 5 seconds
```

**Use Case:** General use, balances availability with protection against restart loops

---

### Example 2: High Availability (Aggressive Restart)

```toml
[Settings]
AutoRestartProcesses = true
MaxProcessRestarts = 10      # Allow more restarts
ProcessRestartWindow = 600   # 10-minute window
ProcessRestartDelay = 3      # Restart faster
```

**Use Case:** Critical setups where downtime must be minimized, even with frequent transient failures

---

### Example 3: Conservative (Prevents Loops)

```toml
[Settings]
AutoRestartProcesses = true
MaxProcessRestarts = 3       # Fewer restarts allowed
ProcessRestartWindow = 180   # 3-minute window
ProcessRestartDelay = 10     # Wait longer before restart
```

**Use Case:** Setups prone to configuration issues, prevents rapid restart loops

---

### Example 4: Manual Management (No Auto-Restart)

```toml
[Settings]
AutoRestartProcesses = false
```

**Use Case:** Debugging, development, or when using external process managers (systemd, Docker restart policies)

---

## Monitoring Processes

### Via WebUI

Navigate to the **Processes** tab in the WebUI:

- **Process Status**: Running, Stopped, or Restarting
- **Restart Count**: Number of restarts in the current window
- **Uptime**: How long the process has been running
- **Last Restart**: Timestamp of the last restart

[→ WebUI Processes View Documentation](../webui/processes.md)

---

### Via Logs

**Main Log (`torrentarr-YYYYMMDD.log`):**
```
INFO - Starting Radarr-Movies process (PID: 12345)
WARNING - Radarr-Movies process (PID: 12345) terminated unexpectedly
INFO - Restarting Radarr-Movies process (attempt 1/5)
INFO - Radarr-Movies process restarted successfully (PID: 12346)
```

**Category-Specific Logs (`worker-Radarr-Movies-YYYYMMDD.log`):**
```
INFO - Radarr-Movies manager starting
ERROR - Connection to Radarr failed: [Errno 111] Connection refused
INFO - Radarr-Movies manager shutting down
```

---

### Via CLI

**Check Process Status:**
```bash
# Docker
docker exec torrentarr ps aux | grep "Torrentarr"

# Native (systemd)
systemctl status torrentarr

# Native (direct)
ps aux | grep "Torrentarr"
```

---

## Restart Triggers

### Automatic Restart Triggers

Torrentarr automatically restarts processes when:

1. **Unexpected Process Termination**: Process exits with non-zero code
2. **Segmentation Fault**: Process crashes due to memory error
3. **Unhandled Exception**: Python exception propagates to process level

**NOT Restarted For:**
- ❌ Manual stop via WebUI
- ❌ Graceful shutdown (SIGTERM)
- ❌ Configuration change requiring restart

---

### Manual Restart

**Via WebUI:**
1. Navigate to **Processes** tab
2. Click **Restart** next to the process name
3. Confirm restart action

**Via Docker:**
```bash
# Restart entire Torrentarr container
docker restart torrentarr
```

**Via systemd:**
```bash
# Restart Torrentarr service
sudo systemctl restart torrentarr
```

---

## Graceful Shutdown

Torrentarr uses cooperative shutdown and durable recovery evidence to preserve consistency:

### Shutdown Sequence

1. **Signal Received**: SIGTERM or SIGINT requests host shutdown.
2. **WebUI Shutdown**: ASP.NET Core stops accepting requests as the application shuts down.
3. **Worker Shutdown**: The supervisor sends a shutdown command over standard input; workers cancel their processing loops and stop cooperatively.
4. **Recovery**: Interrupted or uncertain external operations are reconciled on the next startup from durable receipts and current observations.

### Shutdown Timeout

The supervisor waits up to 10 seconds for each worker to exit gracefully, then terminates its process tree if necessary and waits up to 10 more seconds for exit. Shutdown does not guarantee every in-flight operation finished.

---

## Troubleshooting

### Process Won't Start

**Symptoms:** Process immediately crashes after start

**Common Causes:**
1. ✅ Invalid Arr API key or URI
2. ✅ Arr instance is down or unreachable
3. ✅ Port conflict (qBittorrent already connected by another client)
4. ✅ Missing dependencies (ffprobe, etc.)

**Solutions:**
1. Check category-specific log (`logs/worker-Radarr-Movies-YYYYMMDD.log`)
2. Verify Arr connectivity:
   ```bash
   curl -H "X-Api-Key: your-api-key" http://localhost:7878/api/v3/system/status
   ```
3. Test qBittorrent connection:
   ```bash
   curl -u "username:password" http://localhost:8080/api/v2/app/version
   ```

---

### Restart Loop (Auto-Restart Disabled)

**Symptoms:** Process stops restarting after several attempts

**Explanation:** `MaxProcessRestarts` limit reached within `ProcessRestartWindow`

**Solutions:**
1. ✅ Check logs for root cause:
   ```bash
   tail -f "$LOG_DIR"/worker-Radarr-Movies-$(date +%Y%m%d)*.log
   ```
2. ✅ Fix underlying issue (connectivity, configuration, etc.)
3. ✅ Manually restart Torrentarr after fixing:
   ```bash
   docker restart torrentarr  # Docker
   sudo systemctl restart torrentarr  # systemd
   ```
4. ✅ Increase `MaxProcessRestarts` or `ProcessRestartWindow` if transient issues are expected

---

### High Memory Usage

**Symptoms:** Torrentarr consuming excessive RAM

**Explanation:** Each enabled Arr instance has a separate .NET worker process. The host and workers share the database; catalog size, active workload, and process count affect memory usage. Compare cold-start peaks and warmed-up usage for your own workload.

**Solutions:**
1. ✅ Monitor per-process memory:
   ```bash
   docker stats torrentarr  # Docker
   ps aux | grep Torrentarr  # Native
   ```
2. ✅ Disable unused Arr instances (`Managed = false` in config)
3. ✅ Reduce `EntrySearch.SearchLimit` only if fewer concurrent search commands suit your automation needs.

---

### Process Hangs (Unresponsive)

**Symptoms:** Process running but not processing torrents

**Common Causes:**
1. ✅ Event loop blocked by long-running operation
2. ✅ Database lock contention
3. ✅ Network timeout waiting for API response

**Solutions:**
1. ✅ Enable debug logging:
   ```toml
   [Settings]
   ConsoleLevel = "DEBUG"
```
2. ✅ Check for database locks:
   ```bash
   tail -f "$LOG_DIR"/torrentarr-$(date +%Y%m%d)*.log | grep -i "lock"
   ```
3. ✅ Restart process via WebUI or CLI

---

## Best Practices

### Production Deployments

1. **Enable Auto-Restart**: `AutoRestartProcesses = true`
2. **Set Reasonable Limits**: Default settings (5 restarts in 5 minutes) work for most cases
3. **Monitor Logs**: Set up log aggregation or alerts for restart events
4. **Use External Health Checks**: Monitor Torrentarr's WebUI endpoint (`/api/health`) with Uptime Kuma, Healthchecks.io, etc.

---

### Development/Debugging

1. **Disable Auto-Restart**: `AutoRestartProcesses = false`
2. **Enable Debug Logging**: `ConsoleLevel = "DEBUG"`
3. **Run Single Arr Instance**: Simplify debugging by managing one Arr at a time
4. **Use `--no-detach` Flag**: Run in foreground for immediate feedback (systemd/native installs)

---

### Docker Considerations

**Restart Policy:**
```yaml
services:
  torrentarr:
    image: feramance/torrentarr:latest
    restart: unless-stopped  # Container-level restart
    environment:
      - TORRENTARR_CONFIG=/config/config.toml
      # Process restart: set in config.toml [Settings] AutoRestartProcesses = true
```

**Layered Restart:**
- **Docker Restart Policy**: Restarts container if it crashes
- **Torrentarr Auto-Restart**: Restarts individual Arr processes

**Recommendation:** Enable both for maximum availability.

---

## Integration with External Tools

### systemd

**Torrentarr Service (`torrentarr.service`):**
```ini
[Unit]
Description=Torrentarr - qBittorrent and Arr Integration
After=network.target

[Service]
Type=simple
User=torrentarr
WorkingDirectory=/home/torrentarr
ExecStart=/usr/local/bin/torrentarr
Restart=on-failure       # systemd restart on failure
RestartSec=10s           # Wait 10 seconds before restart
StartLimitBurst=5        # Max 5 restarts
StartLimitIntervalSec=300  # Within 5 minutes

[Install]
WantedBy=multi-user.target
```

**Combined with Torrentarr Auto-Restart:**
- systemd restarts Torrentarr if main process crashes
- Torrentarr restarts individual Arr processes if they crash

---

### Docker Compose

**Health Check Example:**
```yaml
services:
  torrentarr:
    image: feramance/torrentarr:latest
    restart: unless-stopped
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:6969/api/health"]
      interval: 30s
      timeout: 10s
      retries: 3
      start_period: 40s
    environment:
      - TORRENTARR_CONFIG=/config/config.toml
      # Auto-restart: set in config.toml [Settings] AutoRestartProcesses = true
```

---

### Monitoring Tools

**Prometheus/Grafana:**
- Scrape Torrentarr metrics endpoint (future feature)
- Alert on process restart count

**Uptime Kuma:**
```yaml
# Monitor Torrentarr WebUI
- name: Torrentarr
  type: HTTP
  url: http://localhost:6969/api/health
  interval: 60
```

**Healthchecks.io:**
```bash
# Cron job to ping healthchecks.io if Torrentarr is running
*/5 * * * * curl -fsS --retry 3 http://localhost:6969/api/health && curl -fsS https://hc-ping.com/YOUR-UUID
```

---

## Advanced Configuration

### Per-Instance Restart Limits (Not Currently Supported)

**Future Feature:** Configure restart limits per Arr instance instead of globally.

**Workaround:** Run multiple Torrentarr instances (one per Arr) with different restart settings.

---

### Custom Restart Delay

Adjust `ProcessRestartDelay` based on failure type:

```toml
[Settings]
# Fast restart for transient issues
ProcessRestartDelay = 3

# Slower restart if Arr startup is slow
```

```toml
[Settings]
ProcessRestartDelay = 15
```

---

## Logging

Process management events are logged to `torrentarr-YYYYMMDD.log`:

```
INFO - Starting Radarr-Movies process (category: radarr-movies, role: manager)
INFO - Radarr-Movies process started with PID 12345
WARNING - Radarr-Movies process (PID 12345) terminated with code 1
INFO - Scheduling restart for Radarr-Movies in 5 seconds (attempt 1/5)
INFO - Restarting Radarr-Movies process
INFO - Radarr-Movies process restarted successfully (PID 12346)
ERROR - Radarr-Movies process exceeded restart limit (5 restarts in 300 seconds)
ERROR - Auto-restart disabled for Radarr-Movies; manual intervention required
```

---

## API Endpoints

**Get Process Status:**
```http
GET /api/processes
```

**Response:**
```json
{
  "processes": [
    {
      "name": "Radarr-Movies",
      "category": "radarr-movies",
      "status": "running",
      "pid": 12345,
      "uptime": 3600,
      "restart_count": 2,
      "last_restart": "2024-01-15T10:30:00Z"
    }
  ]
}
```

[→ Full API Documentation](../webui/api.md)

---

## Next Steps

- **Monitor Processes**: [WebUI Processes View](../webui/processes.md)
- **View Logs**: [WebUI Logs View](../webui/logs.md)
- **Troubleshooting**: [Common Issues](../troubleshooting/common-issues.md)
- **Advanced Topics**: [Architecture](../advanced/architecture.md)

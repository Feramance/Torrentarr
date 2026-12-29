# Performance Troubleshooting

This guide covers performance optimization, resource usage tuning, and troubleshooting slow or resource-heavy Torrentarr deployments.

## Overview

Torrentarr is designed to be lightweight and efficient, but performance can degrade with:

- **Large libraries** (10,000+ movies/series/albums)
- **High torrent counts** (500+ active torrents)
- **Frequent search loops** (aggressive automation)
- **Resource-constrained environments** (Raspberry Pi, low-memory VPS)
- **Network latency** (slow Arr API responses)

This guide helps identify bottlenecks and optimize Torrentarr for your environment.

---

## Performance Symptoms

### CPU Usage Issues

**Sustained CPU above your measured baseline, or CPU saturation delaying work:**

- Event loops running too frequently
- Complex regex operations on large file lists
- Database queries without proper indexes
- FFprobe verification on many files simultaneously

**CPU Spikes**:

- Database updates (normal during library refreshes)
- RSS sync operations
- Search loops triggering simultaneously
- Process restarts

### Memory Usage Issues

**Memory pressure or memory above the comparable workload baseline:**

- Catalog size and enabled worker count
- Large API payloads and database result sets
- Concurrent work during startup and refresh cycles

**Suspected memory leak:** Measure repeated comparable cycles after startup and allow for .NET garbage collection. Sustained growth without corresponding workload growth warrants investigation; a rising sample during one refresh is not proof of a leak.

### Network Issues

**Slow Arr API Responses**:

- Network latency to Arr instances
- Arr instances overloaded (shared with other tools)
- Large API payloads (full library dumps)

**Rate Limiting**:

- qBittorrent API rate limits
- Arr API throttling (429 errors)

---

## Loop Timer Optimization

### Event Loop Timers

Torrentarr has multiple event loops with configurable timers:

| Loop | Purpose | Config key | Default |
|------|---------|------------|---------|
| **Torrent scan** | Check torrents, trigger imports and routine policy work | `TorrentClient.<id>.TorrentScanIntervalSeconds` | 30s |
| **Catalog refresh** | Refresh Arr catalog data | `Settings.LoopSleepTimer` | 5s |
| **Search pacing** | Delay between individual searches | `Settings.SearchLoopDelay` | -1 (30s) |
| **RSS Sync** | Refresh RSS feeds | `<Arr>.RssSyncTimer` | 1min |
| **Refresh Downloads** | Update queue status | `<Arr>.RefreshDownloadsTimer` | 1min |
| **Stall grace** | Time allowed before stalled-download action | `<Arr>.Torrent.StalledDelay` | 15min |

### Torrent scan interval and database refresh

`TorrentScanIntervalSeconds` controls completion/import detection and routine torrent policy work for each client. Choose only 5, 15, 30, 60, 90, or 120 seconds; new clients default to 30. Faster scans issue more API requests. Slow operations and backoff can extend the actual interval.

```toml
[TorrentClient.local]
TorrentScanIntervalSeconds = 30

[Settings]
LoopSleepTimer = 3600  # Periodic Arr catalog refresh into SQLite
```

`LoopSleepTimer` affects catalog refresh cost and catalog freshness independently of torrent response time. Operational writes remain immediate. On migration, missing client scan intervals use the closest allowed interval to the saved legacy timer, capped at 120 seconds.

### Search Loop Delay

**Controls:** Delay between individual search commands when processing a batch of searches.

```toml
[Settings]
SearchLoopDelay = -1  # Delay between each search (-1 = use default 30s)
```

**How it works:**
- When processing multiple missing items (e.g., 10 missing movies), this sets the delay between each individual search
- `-1` (default): Uses 30 seconds between searches
- Positive values: Uses that many seconds between searches

**Tuning Guidance:**

| Use Case | Recommended Value |
|----------|-------------------|
| Most setups (balanced) | -1 (30s default) |
| Fast request processing | 10-15s |
| Rate-limited indexers | 60-120s |

**Impact:**

- **Lower values (5-15s)**:
  - ✅ Faster batch search completion
  - ❌ May trigger indexer rate limits
  - ❌ Higher indexer API usage

- **Higher values (60-120s)**:
  - ✅ Respects indexer rate limits
  - ✅ Lower API usage
  - ❌ Slower batch search completion

**Example:**
Processing 10 missing movies:
- `SearchLoopDelay = -1` → 30s × 10 = 5 minutes total
- `SearchLoopDelay = 10` → 10s × 10 = 1.7 minutes total
- `SearchLoopDelay = 60` → 60s × 10 = 10 minutes total

!!! note "Search Frequency vs Search Delay"
    `SearchLoopDelay` controls the delay **between individual searches** in a batch.
    To control **how often** search loops run, use per-Arr `SearchRequestsEvery` settings.

Trigger searches manually via:

- WebUI "Search" buttons
- Arr instance manual search
- External automation (cron, scripts)

### RSS Sync Timer

**Controls:** How often Torrentarr triggers RSS feed refreshes in Arr instances.

```toml
[Radarr-Movies]
RssSyncTimer = 15  # Minutes between RSS syncs
```

**Tuning Guidance:**

| Use Case | Recommended Timer |
|----------|-------------------|
| High-priority (new releases) | 5-10 min |
| Normal priority | 15-30 min |
| Low priority (backlog only) | 60 min |
| Disabled (Arr handles RSS) | 0 (disabled) |

**Impact:**

- **Lower values**:
  - ✅ Faster new release detection
  - ❌ More Arr API requests
  - ❌ Higher CPU during sync

- **Higher values**:
  - ✅ Reduced Arr API load
  - ❌ Slower new release detection

!!! tip "Let Arr Handle RSS"
    If your Arr instance already has RSS configured with its own timer, you can disable Torrentarr's RSS sync:

    ```toml
    [Radarr-Movies]
    RssSyncTimer = 0
    ```

### Refresh Downloads Timer

**Controls:** How often Torrentarr refreshes the download queue in Arr.

```toml
[Radarr-Movies]
RefreshDownloadsTimer = 1  # Minutes between queue refreshes
```

**Tuning Guidance:**

| Queue Activity | Recommended Timer |
|----------------|-------------------|
| High (many downloads) | 1-2 min |
| Moderate | 5 min |
| Low (few downloads) | 10-15 min |
| Disabled (instant imports only) | 0 |

**Impact:**

- **Lower values**:
  - ✅ Faster queue status updates
  - ❌ More Arr API requests

- **Higher values**:
  - ✅ Reduced Arr API load
  - ❌ Slower queue status updates

---

## Resource Optimization

### CPU Optimization

#### 1. Reduce Loop Frequency

Catalog and non-protection work can be scheduled differently when that meets your automation needs. Do not slow torrent scans simply to meet a resource target. For example:

```toml
[Settings]
LoopSleepTimer = 30  # Catalog refresh, not torrent scan cadence
SearchLoopDelay = 60 # Delay between individual searches

[Radarr-Movies]
RssSyncTimer = 30   # RSS every 30 minutes
RefreshDownloadsTimer = 5 # Queue refresh every 5 minutes
```

These changes affect responsiveness and search timing; they are examples, not required optimizations.

#### 2. Space out search cycles when appropriate

```toml
[Radarr-Movies.EntrySearch]
SearchRequestsEvery = 600 # Minimum interval between search cycles (seconds)
```

This may reduce search-related load but delays subsequent searches. `SearchMissing = false` in the same section disables automated missing searches; use it only if that feature is not needed. `Settings.FFprobeAutoUpdate = false` disables automatic binary updating, not media verification. Keep a working ffprobe binary available for validation.

#### 3. Keep file filter patterns precise

File filters are configured per Arr under `<Arr>.Torrent`. Avoid unnecessary overlapping regular expressions, but keep the same matching behavior; broadening exclusion patterns can affect which files are retained or imported. Keep TOML regex strings single-quoted, for example:

```toml
[Radarr-Movies.Torrent]
FileNameExclusionRegex = ['\bsample\b', '\btrailer\b']
```

This is a syntax example, not a replacement for existing filters. Review changes before saving, then verify the saved filter behavior with the WebUI file-filter preview.

### Memory Optimization

#### 1. Reduce unnecessary log output

```toml
[Settings]
ConsoleLevel = "INFO"
```

File rotation is handled automatically (128 MiB per file, up to eight retained files per log stream and seven-day retention). `Settings.HistoryRetentionDays` controls persisted database history, not log-file rotation.

#### 2. Disable WebUI Live Updates

```toml
[WebUI]
LiveArr = false  # Disable real-time Arr library updates in WebUI
```

Reduces browser polling and associated API requests when live Arr updates are not needed.

#### 3. Size host resources and investigate sustained growth

A low memory limit does not reduce required working memory and may cause worker termination. If host limits are needed, size them from the observed cold-start and active catalog peaks, allowing headroom. Compare resident memory and swap across repeated equivalent cycles. Investigate sustained unexplained growth; a periodic restart only masks it.

### Network Optimization

#### 1. Use Docker Network

Place Torrentarr, qBittorrent, and Arr instances in the same Docker network:

```yaml
networks:
  mediastack:

services:
  qbittorrent:
    networks:
      - mediastack

  radarr:
    networks:
      - mediastack

  torrentarr:
    networks:
      - mediastack
```

**Benefits:**

- ✅ Low latency (internal network)
- ✅ No external network overhead
- ✅ Faster API responses

#### 2. Check slow Arr responses

Check Arr server health, API response timing and network connectivity. If search pacing contributes to load, use per-Arr `<Arr>.EntrySearch.SearchRequestsEvery` to space cycles apart when the resulting delay is acceptable.

---

## Database Optimization

### VACUUM Database

Reclaim space and optimize SQLite:

```bash
# Stop Torrentarr
docker stop torrentarr

# Vacuum database
docker run --rm -v /path/to/config:/config -it alpine sh -c "apk add sqlite && sqlite3 /config/torrentarr.db 'VACUUM;'"

# Restart
docker start torrentarr
```

Use this offline procedure if SQLite space reclamation is needed, after making a backup and stopping all processes that use the database.

### ANALYZE Statistics

Update query planner statistics:

```bash
# Run after Torrentarr is stopped, using a local SQLite installation
# and the actual host path to torrentarr.db (not the runtime container).
sqlite3 /path/to/config/torrentarr.db "ANALYZE;"
```

Use only when investigating a query-planning problem; it is not a routine requirement.

### Database Size Monitoring

```bash
# Check database size
docker exec torrentarr ls -lh /config/torrentarr.db

# Check WAL size
docker exec torrentarr ls -lh /config/torrentarr.db-wal
```

Database size depends on catalog and retained history. Investigate actual disk pressure, excessive growth or unused space rather than assuming a fixed size is too large.

---

## Large Library Handling

### 10,000+ Items

**Symptoms:**

- Database updates take minutes
- Higher peak memory during catalog refreshes
- Slow WebUI Arr views

**Optimizations:**

```toml
[Settings]
LoopSleepTimer = 30  # Less frequent catalog refreshes
SearchLoopDelay = 60  # Increase delay between searches

[Radarr-Movies]
RssSyncTimer = 60  # Slower RSS sync, if suitable
RefreshDownloadsTimer = 10  # Slower queue refresh, if suitable
```

**WebUI:**

Disable live Arr views:

```toml
[WebUI]
LiveArr = false
```

**Database:**

- Follow the offline maintenance procedure when needed
- Monitor database size

### 500+ Active Torrents

**Symptoms:**

- qBittorrent API slow (> 1s responses)
- High CPU during torrent checks
- Frequent loop delays

**Optimizations:**

```toml
[Settings]
LoopSleepTimer = 60  # Refresh the Arr catalog once per minute
# Longer connectivity backoff is optional; it delays recovery from outages.
```

**qBittorrent:**

- Use categories to organize torrents. Retain all torrents required by configured seeding, import and safety policies.

### Multiple Arr Instances

**Symptoms:**

- Event loops overlap, causing CPU spikes
- Database lock contention
- Memory usage proportional to instance count

**Optimizations:**

Different per-Arr RSS intervals can spread periodic work, but they do not guarantee that cycles never overlap. Choose intervals suited to each instance’s automation needs; measure the result.

---

## Monitoring Performance

### CPU and Memory

```bash
# Docker stats
docker stats torrentarr

# Output:
# CONTAINER ID   NAME     CPU %     MEM USAGE / LIMIT     MEM %
# Example output only; values depend on workload.
```

**Interpretation:** Measure the same enabled workers, catalog and torrent count during startup, catalog refreshes and steady operation. Track total memory including swap, per-worker memory, CPU time, and cycle completion. Evaluate changes against your own baseline; no single CPU or memory threshold fits every deployment.

### Event Loop Delays

Check logs for delay messages:

```bash
docker logs torrentarr | grep -i delay
```

**Example Output:**

```
[Radarr-Movies] Delaying loop by 300 seconds (qbit connection error)
[Sonarr-TV] Delaying search loop by 600 seconds (no internet)
```

**Causes:**

- `type=qbit` → qBittorrent connection issues
- `type=internet` → Network connectivity problems
- `type=delay` → Manual delay (e.g., rate limiting)
- `type=no_downloads` → No active downloads (idle)

### API Response Times

Enable debug logging to see API timings:

```toml
[Settings]
ConsoleLevel = "DEBUG"
```

```bash
docker logs torrentarr | grep "API request"
```

**Example:**

```
[Radarr-Movies] API request: GET /api/v3/movie (1.2s)
[Sonarr-TV] API request: GET /api/v3/queue (0.8s)
```

**Normal Response Times:**

- < 1s: Healthy
- 1-3s: Acceptable (large libraries)
- > 3s: Slow (consider optimizing Arr or network)

---

## Troubleshooting Slow Performance

### Step 1: Identify Bottleneck

1. **Check CPU usage:**

   ```bash
   docker stats torrentarr
   ```

   If sustained CPU pressure delays work, proceed to "CPU Optimization".

2. **Check memory usage:**

   ```bash
   docker stats torrentarr
   ```

   If memory pressure or sustained unexplained growth occurs, proceed to "Memory Optimization".

3. **Check event loop delays:**

   ```bash
   docker logs torrentarr | tail -100 | grep -i delay
   ```

   If frequent delays, check qBittorrent/Arr connectivity

4. **Check database size:**

   ```bash
   docker exec torrentarr ls -lh /config/torrentarr.db
   ```

   If storage pressure is abnormal, investigate retention and unused space before offline maintenance.

### Step 2: Apply Optimizations

Based on bottleneck:

**CPU:** Identify the costly cycle first; tune catalog refresh or search pacing only when the resulting change in behavior is acceptable. Keep the required torrent policy and protection cadence.

**Memory:** Reduce unnecessary logging; compare cold and warm measurements and investigate sustained unexplained growth.

**Network:** Check Arr API response times and connectivity.

**Database:** Check database growth, storage pressure and logs, and use offline maintenance only when needed.

### Step 3: Monitor Improvement

After changes, monitor for 1-2 hours:

```bash
# Watch CPU/memory in real-time
docker stats torrentarr

# Tail logs for errors
docker logs -f torrentarr
```

Compare CPU time per completed cycle, cold and steady memory including swap, and successful processing/recovery. Resource savings must not come at the cost of required torrent behavior.

---

## Resource-Constrained Environments

### Raspberry Pi and low-memory VPS

Raspberry Pi and low-memory VPS deployments need enough resources for the host and all enabled Arr workers. Start with the normal configuration. Measure startup and catalog-refresh peaks, then disable unused Arr instances and optional features if that matches your intended automation. If you choose longer catalog or search intervals, verify that the resulting delays are acceptable. Avoid fixed low RAM/CPU caps; use a larger host if necessary for the required catalog and workload.

---

## Advanced Tuning

### Multi-Core Utilization

Torrentarr runs the Host and each managed Arr worker as separate .NET processes. A process may use multiple cores, and the Host also uses CPU. Hard CPU quotas can delay recovery and policy work; size any required quota using your measured workload.

### Process Priority

Lower Torrentarr's process priority:

```yaml
services:
  torrentarr:
    cpu_shares: 512  # Relative CPU weight under contention, not a 50% quota
```

### I/O Scheduling

For systems with high disk I/O:

```yaml
services:
  torrentarr:
    blkio_config:
      weight: 300  # Default 500 (lower = less I/O priority)
```

---

## Performance Benchmarks

Use a comparable before/after workload: identical enabled workers and configuration, catalog and torrent counts, observation period and similar competing host load. Record peak and steady resident memory plus swap, CPU time per completed cycle and time to finish catalog/protection cycles. Report skipped checks and differences in workload. A benchmark from one deployment is not a universal resource requirement.

---

## Quick Reference

### Performance Checklist

- [ ] Catalog and search pacing match required responsiveness
- [ ] Protection and recovery cycles still complete as intended
- [ ] `Settings.ConsoleLevel` is INFO unless detailed diagnostics are needed
- [ ] Startup, catalog peaks and warmed-up CPU/RAM measured on the same workload
- [ ] Database and history retention checked if storage pressure is observed
- [ ] Docker network used when services share a host

### Example configuration

This example adjusts catalog and search pacing without changing the configured torrent scan interval. Choose values only if appropriate for the deployment; do not overwrite existing configuration just to reduce resource usage.

```toml
[Settings]
LoopSleepTimer = 30
SearchLoopDelay = 60
ConsoleLevel = "INFO"

[Radarr-Movies]
RssSyncTimer = 15
RefreshDownloadsTimer = 5

[Radarr-Movies.EntrySearch]
SearchRequestsEvery = 300
```

---

## Related Documentation

- [Debug Logging](debug-logging.md) - Log analysis for performance issues
- [Database Troubleshooting](database.md) - Database optimization
- [Common Issues](common-issues.md) - General troubleshooting
- [Configuration Reference](../configuration/config-file.md) - Full config options

---

## External Resources

- [SQLite Performance Tuning](https://www.sqlite.org/queryplanner.html) - Official SQLite docs
- [Docker Resource Limits](https://docs.docker.com/engine/containers/resource_constraints/) - Docker documentation

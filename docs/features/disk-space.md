# Disk space management

Free-space monitors belong to each torrent client. One manager reserves capacity
across clients sharing the same local filesystem, using the largest configured
reserve for that filesystem. Eligible managed downloads are normally considered oldest first; pending commands and deadline-priority protection work may take precedence. Completed seeders
are preserved; low space does not authorize deleting protected content.

Checks follow the fastest client scan interval on each shared filesystem. Allowed
client intervals are 5, 15, 30, 60, 90, or 120 seconds; new clients default to 30.
Independent filesystems retain their own deadlines. `Settings.LoopSleepTimer`
controls Arr catalog refreshes into SQLite, independently of space protection.

## Configuration

Use **Config → client → Download location**, **Path mappings**, and **Free-space
monitors**. DownloadPath is seen by the torrent client; monitor Path is seen by
Torrentarr. Both must refer to the intended mounted filesystem.

```toml
[TorrentClient.seedbox]
Type = 'qbittorrent'
Host = 'localhost'
Port = 8080
DownloadPath = '/downloads'
TorrentScanIntervalSeconds = 30

[[TorrentClient.seedbox.Maintenance.PathMappings]]
ClientPath = '/downloads'
LocalPath = '/data/downloads'

[[TorrentClient.seedbox.FreeSpace]]
Path = '/data/downloads'
Enabled = false
Limit = '10G'
```

Set Enabled deliberately after verifying paths. Limit accepts non-negative bytes or
K/M/G/T suffixes; invalid values and traversal paths are rejected. Zero reserves no
extra bytes. An unavailable monitor fails conservatively for affected downloads.
If a client's torrent inventory is unavailable, its downloads are excluded from
committed bytes. Torrentarr keeps the configured storage reserve and continues
managing reachable clients. The returning client is included on the next scan.
An unresolved download path on a reachable client still withholds resumes across
monitored storage. Mapped paths use the longest matching prefix; ambiguous
unverified references cannot justify optimistic free-space decisions.

## How it works

For each filesystem the manager uses the lowest reported free-space sample among
its monitor paths, the largest reserve, and unfinished downloads on reachable
clients. Before resuming, it verifies the torrent still belongs to that
filesystem and checks for lower free space again. It cannot infer an independent
quota that the operating system does not report for the configured path.
It pauses applicable downloads when capacity is insufficient. An enabled free-space monitor can resume otherwise
eligible incomplete downloads when they fit above the reserve, even if they were
paused manually. To keep a torrent paused, add the ignored tag
(`torrentarr-ignored`) or turn off the client's free-space monitor. This manager
does not resume completed seeders or override a tracker safety hold.

A failed pause rolls back a newly created marker; tagless clients store pause
markers in SQLite per client/hash. Manual pauses are not tagged as app-attributed
pauses. Reported committed bytes include reachable downloads that consume capacity and pending state changes that can still consume it. A pause acknowledgement alone does not release capacity. Unresolved pressure is reported; files are not deleted to satisfy the
reserve.

## Migration

Global Settings.CompletedDownloadFolder, FreeSpaceFolder, FreeSpace, AutoPauseResume
and FreeSpaceThresholdGB are accepted legacy migration inputs. New saves use per-client
DownloadPath and FreeSpace lists. Single-client unambiguous paths can migrate;
ambiguous multi-client inherited monitors are disabled for review. Existing explicit
per-client settings take precedence. Legacy environment overrides remain compatibility
inputs, not new global controls. See [migration details](../configuration/config-file.md#client-download-paths-and-free-space-monitors).

## Monitoring and troubleshooting

Inspect Config application status, monitor errors and free-space logs. In Docker,
monitor paths must exist inside the container, with the actual download volume mounted.
A path mapping alone cannot create access to a filesystem. Verify mount identity,
permissions, free bytes and required reserve before changing limits.

For repeated pauses, budget unfinished downloads, imports and other applications
sharing the disk. For missing resumes, inspect available capacity, the monitor, and torrent tags.
A delayed worker or unavailable client does not make protected content eligible
for removal.
See [path troubleshooting](../troubleshooting/path-mapping.md) and
[maintenance protection](torrent-maintenance.md).

# qBitrr and Torrentarr

Torrentarr is a **C# port** of [qBitrr](https://github.com/Feramance/qBitrr) (Python). For day-to-day use you only need to know the following.

## What is shared

- **Configuration:** TOML configuration with automatic import of historical qBitrr settings. On upgrade, HnR settings are saved only as `Protection`; see [Configuration](../configuration/config-file.md).
- **Database:** The same **logical** schema for media/queue data; Torrentarr’s file is `torrentarr.db` (not `qbitrr.db`).
- **Goal:** Match qBitrr’s automation behavior (qBittorrent + Radarr, Sonarr, Lidarr, Readarr) with compatible settings.

## What differs (by design)

- **HnR protection:** All incomplete torrents at or above their configured threshold are preserved. Partial ratio clearance and the legacy evaluator are removed; see [seeding migration](../configuration/seeding.md#unified-protection-and-migration).
- **Product release numbers:** Torrentarr’s **major** version is **one ahead** of qBitrr’s (e.g. qBitrr 5.x, Torrentarr 6.x) so the two products are not confused. Your `config.toml` `ConfigVersion` follows Torrentarr’s schema, not qBitrr’s tag.
- **How it runs:** Torrentarr uses a .NET **Host** plus **Web UI** and **per-Arr worker processes**, each running independent search and torrent loops. The Host supervises subprocesses instead of Python’s pathos forks.

## Do I need the parity matrix?

**No**, unless you contribute code or need to compare behavior to upstream. Maintainer-facing detail lives in [contributor-reference.md](contributor-reference.md), the [full parity matrix](full-parity-matrix.md), and the [path-level report](full-parity-path-report.md).

## More reading

- [Getting started](../getting-started/index.md) — install and first run
- [Configuration index](../configuration/index.md)
- [Troubleshooting: database](../troubleshooting/database.md)

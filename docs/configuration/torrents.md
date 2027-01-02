# Torrent Configuration

Torrentarr provides granular control over how torrents are processed, filtered, and managed for each Arr instance. This page covers all torrent-specific settings available in the `[<Arr>-<Name>.Torrent]` section.

---

## Overview

Torrent settings control:

- **File filtering** - Which files to download/ignore based on extensions, names, folders
- **Processing timing** - When to start processing torrents
- **Completion thresholds** - Percentage and ETA requirements
- **Stalled torrent handling** - Detection and removal of stuck downloads
- **Seeding rules** - Per-instance seeding configurations
- **Tracker-specific overrides** - Custom settings per tracker

**Configuration section:**

```toml
[Radarr-Movies.Torrent]
# All torrent settings for this Arr instance
```

---

## File Filtering

### Shared file filter lists

Define reviewed lists under **Settings → General → Shared file filters**. In
**Settings → Integrations**, edit an Arr instance and enter the case-sensitive
list names under **File filtering**.

Each definition pairs a unique `Name` with its `Source`. Use a path relative to
Torrentarr's data directory or a public HTTPS URL as the source.

```toml
[Settings]
SharedFileFilters = [
    { Name = "reviewed", Source = "filters/reviewed.txt" },
    { Name = "public", Source = "https://example.org/torrent-exclusions.txt" },
]

[Radarr-Movies.Torrent]
SharedFileFilters = ["reviewed", "public"]

[Sonarr-TV.Torrent]
SharedFileFilters = ["reviewed"]
```

Use UTF-8 text containing one regular expression per line. Blank lines and lines
starting with `#` are ignored. Expressions match the complete torrent-relative
path with forward slashes, using each Arr's `CaseSensitiveMatches` setting.
For example, `\.exe$` excludes executable files. The format supports .NET's
nonbacktracking regex subset. Lookarounds and backreferences fail validation.
Each source has a 32 KiB limit, at most 128 patterns, and at most 256 characters
per pattern. Matching has a 25 ms per-pattern timeout and a 4096-character path
limit. A source must validate in full before activation.

At most 32 named lists can be configured. Local paths are relative to the
Torrentarr data directory and must identify ordinary files. Parent traversal,
absolute paths, links, and devices are rejected. The data directory must be
operator-controlled. On Linux, source files are opened through directory handles
with no-follow checks. HTTPS sources require port 443 and public addresses,
with no credentials, query, fragment, proxy, or redirects. DNS answers are checked
and the connection uses a vetted address. Fetches have a ten-second timeout.

Each process refreshes lists outside torrent processing every five minutes.
A refresh failure raises an Issue and retains that process's last valid version.
A process starting without a usable version holds affected torrent processing and
imports until loading succeeds. Changing the configured source also holds work
until that source loads. Removing a reference disables its exclusions. Current
local exclusions and extension rules continue to apply.

Shared matches set excluded file priorities to zero. Torrentarr records previous
priorities in its maintenance-state extension before changing them, so it can
restore its own shared-only priority changes when an exclusion stops matching.
The record includes the torrent's added timestamp, file index, and filename.
Restoration does not claim credit for files already disabled by the operator.
Shared-only matches retain the payload and torrent entry. Eligible media can
still import alongside excluded extras.

Expand **Preview saved file filters** in the Arr editor to check an example path.
The preview uses saved settings and the processing matcher, showing each list's
source, last successful load, latest check, and refresh error. An unavailable
list shows a processing hold.

### CaseSensitiveMatches

**Type:** Boolean
**Default:** `false`

Enable case-sensitive regex matching for file/folder exclusions.

```toml
CaseSensitiveMatches = false
```

**Examples:**

| Value | Pattern | Matches |
|-------|---------|---------|
| `false` | `\bsample\b` | `Sample`, `SAMPLE`, `sample` |
| `true` | `\bsample\b` | `sample` only |

---

### FolderExclusionRegex

**Type:** List of regex patterns
**Default:** Common extras/sample folders

Exclude internal torrent subfolders matching these regex patterns from processing. The torrent's top-level title folder is preserved, so a title containing “Special” does not match a rule intended for a `Specials` subfolder.

**Default patterns:**

```toml
FolderExclusionRegex = [
    "\\bextras?\\b",        # Extras, Extra
    "\\bfeaturettes?\\b",   # Featurettes
    "\\bsamples?\\b",       # Samples, Sample
    "\\bscreens?\\b",       # Screens, Screenshots
    "\\bnc(ed|op)?(\\d+)?\\b"  # NCOP, NCED (anime)
]
```

**Anime-specific additions:**

```toml
FolderExclusionRegex = [
    "\\bextras?\\b",
    "\\bsamples?\\b",
    "\\bspecials?\\b",     # Specials (anime)
    "\\bova\\b",           # OVA folders
    "\\bnc(ed|op)?(\\d+)?\\b"
]
```

**Custom examples:**

```toml
# Exclude bonus content
FolderExclusionRegex = [
    "\\bbehind.the.scenes\\b",
    "\\bdeleted.scenes\\b",
    "\\binterviews?\\b"
]
```

!!! warning "Regex Escaping"
    Backslashes must be doubled in TOML strings: `\\b` not `\b`

---

### FileNameExclusionRegex

**Type:** List of regex patterns
**Default:** Common junk file patterns

Exclude individual files matching these regex patterns.

**Default patterns:**

```toml
FileNameExclusionRegex = [
    "\\bncop\\d+?\\b",          # Anime NCOP files
    "\\bnced\\d+?\\b",          # Anime NCED files
    "\\bsample\\b",             # Sample videos
    "brarbg.com\\b",            # RARBG ads
    "\\btrailer\\b",            # Trailers
    "music video",              # Music videos
    "comandotorrents.com"       # Torrent site ads
]
```

**Custom examples:**

```toml
# Block specific release groups
FileNameExclusionRegex = [
    "\\bYIFY\\b",
    "\\bRAR?BG\\b",
    "\\b1337x\\b"
]

```

```toml
# Block unwanted audio tracks
FileNameExclusionRegex = [
    "\\.commentary\\.",
    "\\.ac3\\.audio\\."
]
```

---

### FileExtensionAllowlist

**Type:** List of file extensions
**Default:** Common video/subtitle extensions

Only allow files with these extensions. Regex extension patterns such as `'\.r[0-9]{2}'` are also supported and match the complete extension. Empty list = allow all. Filtering and media validation use the same matcher. Invalid patterns are rejected when saving settings; a legacy invalid pattern or an evaluation timeout holds filtering and cleanup instead of treating media as excluded.

**Default:**

```toml
FileExtensionAllowlist = [
    ".mp4", ".mkv",      # Video files
    ".sub", ".ass", ".srt",  # Subtitles
    ".!qB", ".parts"     # Incomplete download markers
]
```

**Custom examples:**

```toml
# Only MKV and MP4 (no subtitles)
FileExtensionAllowlist = [".mkv", ".mp4"]

# Include audio for music
```

```toml
FileExtensionAllowlist = [".flac", ".mp3", ".m4a", ".alac"]

# Allow all files (empty list)
```

```toml
FileExtensionAllowlist = []
```

!!! tip "Performance"
    Using an allowlist reduces bandwidth by not downloading unwanted files (NFO, images, etc.)

---

### AutoDelete

**Type:** Boolean
**Default:** `false`

Automatically delete files that don't match the allowlist or match exclusion patterns.

```toml
AutoDelete = false
```

**When enabled:**

- Non-playable files (`.exe`, `.txt`, `.nfo`) are deleted immediately
- Files matching `FileNameExclusionRegex` are deleted
- Files not in `FileExtensionAllowlist` are deleted

**Recommendation:** `false` to review files manually before deletion

---

## Processing Timing

### IgnoreTorrentsYoungerThan

**Type:** Integer (seconds)
**Default:** `180` (3 minutes)

Wait this many seconds after torrent is added before processing.

```toml
IgnoreTorrentsYoungerThan = 300  # 5 minutes
```

**Why delay processing?**

- **Metadata downloads:** Torrents need time to fetch file lists
- **Fast starts:** Avoid processing before files begin downloading
- **Duplicate prevention:** Give Arr time to process the download

**Examples:**

```toml
# Fast processing (risky)
IgnoreTorrentsYoungerThan = 60  # 1 minute

# Standard (recommended)
```

```toml
IgnoreTorrentsYoungerThan = 180  # 3 minutes

# Conservative (slow tracker/large torrents)
```

```toml
IgnoreTorrentsYoungerThan = 600  # 10 minutes
```

!!! warning "Too Low Values"
    Values below 60 seconds can cause duplicate imports or missing files.

---

### MaximumETA

**Type:** Integer (seconds) or `-1` (disabled)
**Default:** `-1` (disabled)

Maximum allowed estimated time to completion. Torrents exceeding this are removed.

```toml
MaximumETA = 3600  # 1 hour
```

**How it works:**

- Torrentarr calculates remaining time based on download speed
- If ETA > MaximumETA, torrent is **marked for removal**
- **Removal happens AFTER download completes** (`amount_left == 0`)
- Prevents seeding slow torrents, but allows them to finish downloading

!!! warning "Removal Timing"

    **MaximumETA is enforced AFTER completion, not during download.**

    1. During download: Torrentarr calculates ETA
    2. If ETA > MaximumETA: Torrent marked for removal
    3. **Removal happens**: After `amount_left == 0` (download complete)

    **Why:** Deleting incomplete downloads wastes bandwidth. Torrentarr waits for completion, then removes if it took too long.

    **Example:**
    ```
    MaximumETA = 3600  # 1 hour

    Torrent downloads in 2 hours (exceeds limit)
    → Torrentarr allows it to finish downloading
    → After completion, removes torrent (won't seed)
    ```

**Examples:**

```toml
# Remove torrents taking over 2 hours
MaximumETA = 7200

# Remove torrents taking over 30 minutes
```

```toml
MaximumETA = 1800

# Disabled (no ETA limit)
```

```toml
MaximumETA = -1
```

!!! info "Tracker Override"
    If `MaximumETA` is set on a tracker basis (`[<Arr>.<Torrent>.Trackers.<TrackerName>]`), that value overrides this global setting.

---

### MaximumDeletablePercentage

**Type:** Float (0.0-1.0)
**Default:** `0.99` (99%)

Don't delete torrents that have downloaded more than this percentage.

```toml
MaximumDeletablePercentage = 0.95  # 95%
```

**Why use this?**

Prevents accidentally deleting nearly-complete torrents due to temporary stalls or tracker issues.

**Examples:**

```toml
# Very conservative (only delete if < 50% complete)
MaximumDeletablePercentage = 0.50

# Aggressive (delete even at 99%)
```

```toml
MaximumDeletablePercentage = 0.99

# Never auto-delete based on completion
```

```toml
MaximumDeletablePercentage = 0.01  # Only delete if < 1% complete
```

---

## Stalled Torrent Handling

### DoNotRemoveSlow

**Type:** Boolean
**Default:** `true`

Don't remove slow torrents automatically.

```toml
DoNotRemoveSlow = true
```

**When enabled:**

- Slow torrents are **not** automatically deleted
- Manual intervention required for stuck downloads

**When disabled:**

- Slow/stalled torrents are removed based on `StalledDelay`

**Recommendation:** `true` to avoid removing torrents on slow but working trackers

---

### StalledDelay

**Type:** Integer (minutes), `-1` (infinite grace), or `0` (immediate cleanup)
**Default:** `15` minutes

Maximum time a torrent can remain stalled before removal.

```toml
StalledDelay = 30  # 30 minutes
```

The client can report `stalledDL`, `metaDL`, or `forcedMetaDL`. An inspected torrent in `downloading` can also qualify through the availability and speed settings below. Metadata grace is measured from when the torrent was added. Payload stall grace uses the last activity timestamp.

**Values:**

- `-1` = Infinite grace (never remove through stalled handling)
- `0` = Immediate cleanup (no recovery grace period)
- `> 0` = Minutes until removal

**Examples:**

```toml
# Quick removal (5 minutes)
StalledDelay = 5

# Patient (1 hour)
```

```toml
StalledDelay = 60

# Never remove
```

```toml
StalledDelay = -1
```

---

### StallCheckAvailability and StallMinimumDownloadSpeed

Set these options in each Arr instance's `.Torrent` section.

```toml
[Sonarr-TV.Torrent]
StallCheckAvailability = true
StallMinimumDownloadSpeed = 0
```

With availability checks enabled, an inspected torrent in `downloading` can qualify
when it reports availability from zero up to but below 1 and a nonnegative download
speed at or below the threshold. The threshold is a finite number in bytes per
second. At the default of 0, any positive speed keeps the download out of this check.
Missing or invalid readings cannot trigger this rule. Set `StallCheckAvailability = false`
to skip availability checks. Explicit stalled download and metadata states still qualify.

### qBittorrent stall safeguards

These opt-in settings are under **Stall safeguards** in the Arr integration editor.
Each defaults to `0` or `false`.

| Setting | Behavior |
| --- | --- |
| `MetadataStallMinutes` | Adds an elapsed observation threshold while qBittorrent reports a metadata download state. Ordinary `StalledDelay`, minimum age, and removal protections still apply. |
| `ResetStallOnDownloadProgress` | With a positive `StalledDelay`, requires a continuous payload stall. Torrentarr resets the window when downloaded bytes increase together with a decrease in remaining bytes. Observed rechecks, pauses or payload progress reset continuity; failed reads do not discard saved evidence. |
| `RespectAlternateSpeedLimits` | Holds slow ETA cleanup when qBittorrent reports its alternate limits are active or the current limit mode is unavailable. Other torrent workflows continue under their own rules. |

Persisted stall timestamps survive worker restarts and deployments. An observed
loss of eligibility or relevant progress resets the additional observation window.
Unsuccessful client reads and category-filtered omissions hold actions without resetting timestamps. The ordinary stall threshold remains independent.
Torrentarr requires a fresh observation within twice the client's configured scan
interval before relying on a persisted deadline. Debug logs show elapsed time,
threshold and resets. [qBittorrent WebAPI transfer methods](https://github.com/qbittorrent/qBittorrent/wiki/WebUI-API-%28qBittorrent-5.0%29#get-alternative-speed-limits-state)

### ReSearchStalled

**Type:** Boolean
**Default:** `false`

With `ReSearchStalled = true`, Torrentarr can blocklist the Arr queue entry during
positive or infinite grace after any configured stall observation threshold has
been met. The torrent stays in the client. If the Arr instance
also has `ReSearch = true`, Torrentarr requests a replacement. A release that
recovers after blocklisting may require manual import.

With `ReSearchStalled = false` or `StalledDelay = 0`, Torrentarr waits for
confirmed client removal before blocklisting and requesting any replacement.
Torrentarr identifies the client automatically using the torrent hash and full
content path reported by the client and the Arr queue. No client mapping setting
is needed. Copies with different full paths can be distinguished. A shared,
missing, or unverified path, an unavailable client inventory, or a changed queue
row holds the Arr action and any replacement search. Failed-category moves and
post-import blocklisting use the same check.

After confirmed torrent removal, Torrentarr can resume a saved queue action.
Replacement searches start after Arr confirms each required blocklist operation.
Older saved blocklist requests without association evidence appear in Issues for
manual review. Verified replacement searches remain independent, including when
several actions share the same torrent hash.

```toml
ReSearchStalled = true
```

---

## Seeding Configuration

Seeding settings are configured in the `[<Arr>.Torrent.SeedingMode]` subsection. See **[Seeding Configuration](seeding.md)** for complete details.

**Quick reference:**

```toml
[Radarr-Movies.Torrent.SeedingMode]
DownloadRateLimitPerTorrent = -1        # KB/s download limit (-1 = unlimited)
UploadRateLimitPerTorrent = -1          # KB/s upload limit (-1 = unlimited)
MaxUploadRatio = 2.0                    # Remove after 2:1 ratio
MaxSeedingTime = 43200                  # Remove after 12 hours (seconds)
RemoveTorrent = -1                      # Additional removal delay (seconds)
RemoveDeadTrackers = false              # Report dead trackers; never delete torrents
RemoveTrackerWithMessage = []           # Remove matching tracker URLs; private configured/last URLs preserved
```

While protection is unmet or a private tracker is unmatched, Torrentarr records and
temporarily clears conflicting per-torrent native stop limits so qBittorrent cannot
remove the torrent first. Restored only when Torrentarr still has a receipt for the unlimited
values and the torrent identity matches.

**See also:** [Seeding Configuration Guide](seeding.md)

---

## Tracker-Specific Configuration

Override global torrent settings on a per-tracker basis.

### Tracker Configuration Structure

```toml
[Radarr-Movies]

[[Trackers]]
ArrInstances = ["Radarr-Movies"]
MaximumETA = 1800                       # 30 minutes (overrides global)
DownloadRateLimit = -1
UploadRateLimit = -1
MaxUploadRatio = 3.0                    # Seed to 3:1
MaxSeedingTime = 86400                  # 24 hours
RemoveTorrent = -1
URI = "https://passthepopcorn.me"
```

### Tracker Settings

#### URI

The tracker announce host or URL. A rule matches that host and its subdomains.
Create one rule for each alternate host.

#### MaximumETA (per-tracker)

**Type:** Integer (seconds) or `-1`
**Default:** Inherits global setting

Override global `MaximumETA` for this tracker.

```toml
MaximumETA = 3600  # 1 hour for this tracker only
```

---

#### Download/Upload Rate Limits (per-tracker)

**Type:** Integer (KB/s) or `-1` (unlimited)
**Default:** Inherits global setting

```toml
DownloadRateLimit = 5000  # 5 MB/s
UploadRateLimit = 2000    # 2 MB/s
```

---

#### Seeding Limits (per-tracker)

**Type:** Float (ratio) or Integer (seconds)
**Default:** Inherits global setting

```toml
MaxUploadRatio = 3.0      # Seed to 3:1
MaxSeedingTime = 172800   # 48 hours
```

---

## Complete Configuration Examples

### Example 1: Movies (Radarr)

```toml
[Radarr-Movies.Torrent]
CaseSensitiveMatches = false

# Exclude extras and samples
FolderExclusionRegex = [
    "\\bextras?\\b",
    "\\bfeaturettes?\\b",
    "\\bsamples?\\b",
    "\\bbehind.the.scenes\\b"
]

# Exclude junk files
FileNameExclusionRegex = [
    "\\bsample\\b",
    "\\btrailer\\b",
    "brarbg.com\\b"
]

# Only video/subtitle files
FileExtensionAllowlist = [".mkv", ".mp4", ".srt", ".ass"]

AutoDelete = false
IgnoreTorrentsYoungerThan = 180  # 3 minutes
MaximumETA = 7200  # 2 hours
MaximumDeletablePercentage = 0.95  # 95%

DoNotRemoveSlow = true
StalledDelay = 30  # 30 minutes
ReSearchStalled = false

[Radarr-Movies.Torrent.SeedingMode]
MaxUploadRatio = 2.0
MaxSeedingTime = 43200  # 12 hours
```

---

### Example 2: TV (Sonarr)

```toml
[Sonarr-TV.Torrent]
CaseSensitiveMatches = false

FolderExclusionRegex = [
    "\\bextras?\\b",
    "\\bsamples?\\b"
]

FileNameExclusionRegex = [
    "\\bsample\\b",
    "\\btrailer\\b"
]

FileExtensionAllowlist = [".mkv", ".mp4", ".srt"]

AutoDelete = false
IgnoreTorrentsYoungerThan = 120  # 2 minutes (faster for new episodes)
MaximumETA = 3600  # 1 hour
MaximumDeletablePercentage = 0.99

DoNotRemoveSlow = false  # Remove slow downloads for TV
StalledDelay = 15  # 15 minutes
ReSearchStalled = true  # Re-search quickly for new episodes

[Sonarr-TV.Torrent.SeedingMode]
MaxUploadRatio = 1.5
MaxSeedingTime = 21600  # 6 hours
```

---

### Example 3: Anime (Sonarr)

```toml
[Sonarr-Anime.Torrent]
CaseSensitiveMatches = false

# Anime-specific exclusions
FolderExclusionRegex = [
    "\\bextras?\\b",
    "\\bsamples?\\b",
    "\\bspecials?\\b",
    "\\bova\\b",
    "\\bnc(ed|op)?(\\d+)?\\b"
]

FileNameExclusionRegex = [
    "\\bncop\\d+?\\b",
    "\\bnced\\d+?\\b",
    "\\bsample\\b"
]

FileExtensionAllowlist = [".mkv", ".mp4", ".ass", ".srt"]

AutoDelete = false
IgnoreTorrentsYoungerThan = 300  # 5 minutes (larger files)
MaximumETA = -1  # Disabled (anime can be slow)
MaximumDeletablePercentage = 0.99

DoNotRemoveSlow = true  # Keep slow anime torrents
StalledDelay = 60  # 1 hour
ReSearchStalled = false

[Sonarr-Anime.Torrent.SeedingMode]
MaxUploadRatio = 2.0
MaxSeedingTime = 86400  # 24 hours
```

---

### Example 4: Music (Lidarr)

```toml
[Lidarr-Music.Torrent]
CaseSensitiveMatches = false

FolderExclusionRegex = [
    "\\bscans?\\b",
    "\\bartwork\\b"
]

FileNameExclusionRegex = [
    "\\bcover\\b",
    "\\.log$",
    "\\.cue$"
]

# Allow audio + cue/log for verification
FileExtensionAllowlist = [
    ".flac", ".mp3", ".m4a",
    ".cue", ".log"
]

AutoDelete = false
IgnoreTorrentsYoungerThan = 180
MaximumETA = -1  # No limit for music
MaximumDeletablePercentage = 0.95

DoNotRemoveSlow = true
StalledDelay = -1  # Never remove (music trackers can be slow)
ReSearchStalled = false

[Lidarr-Music.Torrent.SeedingMode]
MaxUploadRatio = 3.0  # Higher ratio for music
MaxSeedingTime = 172800  # 48 hours
```

---

### Example 5: Private Tracker with Custom Rules

```toml
[Radarr-Movies.Torrent]
IgnoreTorrentsYoungerThan = 180
MaximumETA = -1  # Disabled globally
MaximumDeletablePercentage = 0.99
DoNotRemoveSlow = true
StalledDelay = -1

[Radarr-Movies.Torrent.SeedingMode]
MaxUploadRatio = -1  # No global ratio limit
MaxSeedingTime = -1  # No global time limit

# Tracker-specific overrides
[[Trackers]]
ArrInstances = ["Radarr-Movies"]
URI = "https://passthepopcorn.me"
MaximumETA = 1800  # 30 minutes (fast tracker)
MaxUploadRatio = 3.0
MaxSeedingTime = 86400  # 24 hours
DownloadRateLimit = -1
UploadRateLimit = -1

[[Trackers]]
ArrInstances = ["Radarr-Movies"]
URI = "https://broadcasthe.net"
MaximumETA = 3600  # 1 hour
MaxUploadRatio = 2.0
MaxSeedingTime = 172800  # 48 hours (more patient)

[[Trackers]]
ArrInstances = ["Radarr-Movies"]
URI = "https://landof.tv"
MaximumETA = 3600
MaxUploadRatio = 2.0
MaxSeedingTime = 172800
```

---

## Troubleshooting

### Files Not Downloading

**Symptom:** Torrent added but no files download

**Check:**

1. **FileExtensionAllowlist:**
   ```toml
   # If too restrictive, no files match
   FileExtensionAllowlist = [".mkv"]  # Won't download .mp4 files
```

2. **FolderExclusionRegex:**
   ```toml
   # Too broad, excludes everything
   FolderExclusionRegex = [".*"]  # BAD: Matches all folders
```

**Solution:** Widen allowlist or reduce exclusions

---

### Torrents Deleted Too Quickly

**Symptom:** Torrents removed before completing

**Check:**

1. **MaximumETA:**
   ```toml
   MaximumETA = 600  # 10 minutes (too aggressive)
```

2. **StalledDelay:**
   ```toml
   StalledDelay = 5  # 5 minutes (too quick)
```

**Solution:** Increase timeouts or disable with `-1`

---

### Stalled Torrents Not Removed

**Symptom:** Stuck torrents never delete

**Check:**

1. **Stalled cleanup disabled (infinite grace):**
   ```toml
   StalledDelay = -1  # Infinite stalled grace; other cleanup rules may still remove torrents
```

2. **DoNotRemoveSlow enabled:**
   ```toml
   DoNotRemoveSlow = true  # Keeps slow torrents
```

**Solution:** Enable stalled detection:
```toml
DoNotRemoveSlow = false
StalledDelay = 30  # 30 minutes
```

---

### Regex Not Matching

**Symptom:** Exclusion patterns don't work

**Check escaping:**

```toml
# Incorrect
FolderExclusionRegex = ["\bsample\b"]  # Single backslash

# Correct
```

```toml
FolderExclusionRegex = ["\\bsample\\b"]  # Double backslash
```

**Test regex:**

Use online regex testers with test strings:

- Test string: `Sample.mkv`
- Pattern: `\\bsample\\b` (case-insensitive)
- Should match: ✅

---

## Best Practices

### 1. Start Conservative

```toml
# Safe defaults
AutoDelete = false  # Manual review first
MaximumETA = -1  # No automatic removal
StalledDelay = -1  # Manual intervention
```

Test for 1-2 weeks, then enable automated removal.

---

### 2. Use Allowlists for Bandwidth Savings

```toml
# Only download video files
FileExtensionAllowlist = [".mkv", ".mp4"]
```

Saves bandwidth by not downloading NFO, artwork, etc.

---

### 3. Adjust IgnoreTorrentsYoungerThan by Content Type

```toml
# TV (fast processing for new episodes)
IgnoreTorrentsYoungerThan = 120  # 2 minutes

# Movies (larger files, more patient)
```

```toml
IgnoreTorrentsYoungerThan = 300  # 5 minutes

# Music/Anime (very patient)
```

```toml
IgnoreTorrentsYoungerThan = 600  # 10 minutes
```

---

### 4. Use Tracker-Specific Overrides

```toml
# Slow public tracker
[Radarr-Movies]

[[Trackers]]
ArrInstances = ["Radarr-Movies"]
URI = "https://yts.mx"
MaximumETA = -1  # Disable ETA limit
MaxSeedingTime = 3600  # Seed for 1 hour only

# Fast private tracker
[[Trackers]]
ArrInstances = ["Radarr-Movies"]
URI = "https://privatehd.to"
MaximumETA = 1800  # 30 minutes
MaxSeedingTime = 86400  # Seed for 24 hours
```

---

### 5. Monitor Exclusions Impact

Check logs for excluded files:

```
[DEBUG] Excluded folder: /data/torrents/movie-2023/Extras/
[DEBUG] Excluded file: sample.mkv (matches: \\bsample\\b)
```

Adjust patterns if too many valid files are excluded.

---

## Related Documentation

- **[Seeding Configuration](seeding.md)** - Complete seeding and ratio management
- **[qBittorrent Configuration](qbittorrent.md)** - qBittorrent connection setup
- **[Health Monitoring](../features/health-monitoring.md)** - Torrent health checks

---

## Summary

- **File filtering** - Control which files are downloaded with allowlists and exclusions
- **Processing timing** - Delay processing with `IgnoreTorrentsYoungerThan`
- **Completion thresholds** - Set `MaximumETA` and `MaximumDeletablePercentage`
- **Stalled handling** - Configure `StalledDelay` and `DoNotRemoveSlow`
- **Tracker overrides** - Custom settings per tracker for optimal performance
- **Start conservative** and enable automation after testing

## Import rejection and deferred removal

**Require import confirmation before removal** is unchecked by default for each integration, including existing integrations without a saved value. Routine cleanup can remove completed torrents and their downloaded files before import confirmation. To require confirmation, check the box under **Failed torrents and import rescue** or set `RequireImportConfirmationBeforeRemoval = true` in the integration's `Torrent` table.

The effective seeding limits, Hit & Run obligations, and other removal safeguards still apply. An active or uncertain import holds removal, including when Torrentarr cannot verify Arr's queue. Inactive partial imports are eligible for cleanup while the box is unchecked.

Pre-confirmation cleanup also checks Arr's command list for queued or running imports. It requires verified file references across configured torrent clients. Set each client's `Maintenance.PathMappings` so Torrentarr can compare files across mounts. Unverified file references defer cleanup. When another torrent shares the payload, cleanup removes the torrent record and keeps the files.

An import allowlist warning means that the configured rules excluded content needed for import. Executables remain excluded. Rejected `.rar` and split `.r00`/`.r01` archive files are identified in the diagnostic; Torrentarr does not extract archives through this workflow. Use an appropriate unpacking workflow outside Torrentarr or select a release containing allowed media files. Adding archive extensions to the allowlist does not extract them.

Import rejection and cleanup are separate outcomes. H&R can preserve a rejected release until its configured obligations are met. A healthy protection wait is informational; missing mappings, unknown tracker evidence, and tracker deadline or native-stop risks remain actionable warnings. Diagnostics use freshly reported client seed time and the applicable configured time requirement, including any extra seed-time margin; remaining time describes only the time requirement and does not clear unmet ratio obligations.

Unchanged allowlist and removal diagnostics move to Debug after the first message. Changed blockers or configuration produce a fresh message; retries continue normally and operational issues remain current. Suppression is in memory and resets after a restart or cache eviction.

Configured file inclusion/exclusion rules determine import eligibility. If allowed content remains and ordinary readiness checks pass, excluded files remaining on disk do not block import. `AutoDelete` cleanup is independent and retries safely; H&R can prevent that cleanup or torrent removal without suppressing the import. This applies to all excluded file types, with no screenshot or metadata exception list. All-files-excluded releases remain rejected, and unsafe paths, missing storage, failed filtering requests, and Arr failures remain actionable.


## Import preflight and blocked import rescue

Torrentarr checks Arr's manual-import preview, completed torrent files, file filters,
path mappings and current library files before submitting targeted `ManualImport`
commands. It uses paths returned by Arr, including when Arr and the torrent client
see different mount paths. Missing or ambiguous identity, unsafe/inaccessible files,
incomplete payloads and unrecognized structural rejections hold import.

`RescueBlockedImports` defaults to `false` for Radarr, Sonarr, Lidarr and Readarr.
Enable it under **Failed torrents and import rescue** for each integration:

```toml
[Sonarr-TV.Torrent]
RescueBlockedImports = true
```

Without rescue, Arr's rejection decisions are honored. With rescue, identified
files can override supported quality, cutoff and custom-format upgrade rejections,
using Copy mode to preserve the torrent payload. Incoming custom-format scores
must be at least the existing score for every movie, episode, track or book being
replaced. Equal scores permit replacement even when media quality decreases.
Unknown replacement scores hold that file; absent scores are never assumed zero.
Missing media does not require a replacement score. Torrentarr uses Arr's identity
and metadata, rather than guessing matches from filenames.

Season and album packs import eligible files individually. A multi-episode or
multi-track file must pass for all its targets. Replacements that would remove
untargeted media from a shared existing file are held. Existing Lidarr albums
also keep their selected release so partial imports cannot change track identity.
Lower-scoring, unresolved and
structurally blocked files stay out of the command. Partial imports never mark
the entire torrent imported or authorize whole-torrent cleanup.

A durable claim is stored before each command and the POST is sent only once,
without redirects or automatic retries. After a restart, pending claims still
require matching Arr import history. Command acceptance, command completion and
queue disappearance alone do not prove an import. Uncertain submissions with no
command receipt remain protected and raise an Issue after fifteen minutes.
An explicit HTTP 400, 401, or 403 from the submission releases that claim and
allows a fresh preflight after fifteen minutes. Known terminal commands without
positive import evidence become failed after that window and require changed
evidence before resubmission. Blocked eligibility is rechecked at most every
fifteen minutes using fresh library evidence.

History records selected paths, media IDs, incoming/existing scores and reasons
for blocked, submitted, failed, partial or confirmed results. Pending imports
preserve payload removal protection. Inactive partial imports are eligible for
routine cleanup only if import confirmation is optional for their integration.
An initial import is confirmed only after all selected files are confirmed and
no unresolved media remains. Later queue or command activity can hold cleanup,
but does not reverse an already verified import. Post-import cleanup still
requires its normal protection checks.

An attributed, confirmed Arr import is a historical fact. Torrentarr does not
compare the imported library file's contents, size, hash, or modification time
with the torrent. Renaming or post-processing library files does not undo a
successful import or trigger a replacement import.

Native source integrity is checked independently. If the torrent's source files
change or cannot be verified, Torrentarr retains the confirmed import record
and protects the source from unsafe removal or replay. Restore the expected
source and allow independent native recovery and normal hit-and-run checks to
complete. Uncertain submissions and historical events that cannot be attributed
to the correct native torrent and Arr integration remain held; don't fabricate
an import event or disable hit-and-run protection to clear them.

When hit-and-run clearance permits **Move** or **Auto**, a completed import can
leave its source file absent while the torrent remains registered. Torrentarr
can confirm that result only when its saved command, Arr's fresh history and
the original mapped storage all agree. **Copy** still requires the source file.
If the storage can't be verified before sending a move-capable command,
Torrentarr uses **Copy** instead. A legacy pending command without saved move
evidence, or a mount that can't be verified after it changes, can stay held.

Receipts use the existing maintenance-state extension, scoped to the torrent
client, hash, download epoch and Arr server. Existing Radarr matched-by-ID rescue
receipts remain supported. Disabling rescue stops new policy overrides while
pending submissions continue reconciliation, including downloads removed from the
client by Arr. Configuration changes and corrupt receipts preserve pending claims
until valid evidence can be restored.

### Failed torrent action

Under **Failed torrents and import rescue**, each Arr integration can **Use existing policy** (the
default) or **Move to a category and keep files**. For the move policy, select an
existing category on every configured, enabled qBittorrent client. The editor
shows categories on their own clients and identifies destinations managed by Arr.
Torrentarr checks the destination again before applying the move. The source,
failed and recheck categories, and destinations routed to an Arr are unavailable.

Set `FailedTorrentAction = 'move'` and configure a separate
`FailedTorrentDestinations = [{ Client = 'qBit', Category = 'parked' }]` entry per
client in the Arr's Torrent section when using TOML. `Client` is the configured
qBittorrent client ID and `Category` is an existing category on that client.
Torrentarr requires a
fresh, unambiguous torrent identity and manual torrent management with known
absolute save and content paths. It holds automatic or unknown torrent management
because a category change can relocate data.

The worker retains the original torrent and files. Once the new category and the
unchanged paths are confirmed, it clears the saved Arr queue entries using
queue-only removal. Torrentarr identifies those entries automatically from the
hash and full payload path. When blocklisting and replacement are enabled, a
replacement is queued after Arr confirms each blocklist request and a fresh
queue read confirms clearance. Stalled and parked torrent replacements stay
bound to the original Arr endpoint and processing category. An upgrade recovers this
information from a uniquely matching completed receipt when available. If the
original scope cannot be verified, review the held retry in Issues and search
manually, or restore the original endpoint and category to resume a scoped retry.
Pending and confirmed import rescue take precedence over the move.

SQLite records the original client, download epoch, Arr server and processing category,
paths, and queue identities before the category change. Catalog sync can continue the queue step
after a restart, including after the policy is disabled. It reviews up to 50
pending receipts per batch with a 30-second budget. An ambiguous blocklist response
holds the operation for review. After an upgrade, an older receipt without verified
queue evidence can resume automatically only while the torrent is still in its
source category and the saved queue rows can be verified again. A move never falls back to a
torrent or file delete. Its receipt continues to protect the original download
epoch against automatic removal, even after a later category or policy change.

The upstream contracts are documented in the
[qBittorrent category change](https://github.com/qbittorrent/qBittorrent/blob/master/src/base/bittorrent/torrentimpl.cpp)
and the queue controllers for
[Radarr](https://github.com/Radarr/Radarr/blob/develop/src/Radarr.Api.V3/Queue/QueueController.cs),
[Sonarr](https://github.com/Sonarr/Sonarr/blob/develop/src/Sonarr.Api.V3/Queue/QueueController.cs),
[Lidarr](https://github.com/Lidarr/Lidarr/blob/develop/src/Lidarr.Api.V1/Queue/QueueController.cs),
and [Readarr](https://github.com/Readarr/Readarr/blob/develop/src/Readarr.Api.V1/Queue/QueueController.cs).

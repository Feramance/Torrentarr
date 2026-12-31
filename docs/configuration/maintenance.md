# Maintenance configuration

Open **Maintenance → Shared Settings** and select a torrent client. Use **Recovery**, **Organization**, or **Storage** to configure tools. The client editor under **Settings → Torrent Clients** provides an **Open Shared Settings** shortcut.

Tools are grouped under **Recovery**, **Organization**, and **Storage**. Tool settings and advanced controls are visible on each category page. Shared scope, path mappings, recycling, and safeguards are configured once under **Shared settings**.

Save settings before checking a tool. Saving does not run it. **Manual** applies a reviewed preview once. **Automatic** runs on the saved schedule and stays enabled after restart; no restart is required. Saving Automatic enables future scheduled runs and never executes a tool immediately. The schedule is shown beside Automatic, in UTC; blank inherits the shared client schedule. Manual hides the schedule without discarding it. Schedules use UTC; displayed times use your browser timezone.

Every torrent-targeted maintenance preview is bound to the reviewed client, torrent incarnation and category. If the torrent is replaced, its client binding or category changes, or identity cannot be verified, the action is skipped. Create a fresh Manual preview, or allow the next Automatic run to inspect it again. Tracker assignment tags run before category changes within the same organization tool; a completed category change can defer other actions reviewed for the original category.

Scheduled maintenance evaluates the current UTC minute only. It does not replay schedules missed while Torrentarr was offline. Up to two clients can run scheduled maintenance independently at once. The running Host gives priority to the client least recently admitted. A due client already running or over that limit is recorded as skipped in **Recent Runs**, not queued for replay. Conflicting file changes still use the same file-reference checks and may be skipped and reported as a partial run; no conflicting file action is queued.

```toml
[TorrentClient.seedbox]
Type = 'qbittorrent'
Host = 'localhost'
Port = 8080
ManagedCategories = ['movies']

[TorrentClient.seedbox.Maintenance]
Enabled = true
Scope = 'managed'
ExcludedTags = ['keep']

[[TorrentClient.seedbox.Maintenance.PathMappings]]
ClientPath = '/downloads'
LocalPath = '/data/downloads'

[TorrentClient.seedbox.Maintenance.Orphans]
Enabled = true
ScanRoots = ['/data/downloads']
MinimumAgeMinutes = 1440
MaxFilesPerRun = 10

[TorrentClient.seedbox.Maintenance.RecycleBin]
Enabled = true
Path = '/data/recycle'
RetentionEnabled = true
RetentionDays = 30

[TorrentClient.seedbox.Maintenance.Operations.OrphanScan]
Enabled = true
ExecutionMode = 'manual'
Schedule = '15 3 * * *'
```

Older `qBit` / `qBit-*` maintenance sections are accepted only as automatic migration input; after loading, settings are stored under `TorrentClient.<id>.Maintenance`. Duplicate client IDs across the two input styles are rejected.

Path mappings describe the same storage in two namespaces; they do not mount or move folders. Filesystem cleanup needs explicit mappings and scan roots. Never select an Arr library or filesystem root as an orphan scan root.

All original tools and their settings remain supported. Interim `Storage` and `Recovery` settings fill missing canonical maintenance values. Existing canonical values, disabled states, scopes, zero budgets, outcomes, and schedules take precedence. Schema 6.20.2 changes existing `session` execution modes to `manual`; schedules and all other settings remain saved. Tools without an operation policy also default to Manual. Select Automatic explicitly to resume scheduling. Migration never enables unrelated tools.

See [workflow and safety](../features/torrent-maintenance.md), [all controls](maintenance-controls.md), and [examples](../features/maintenance-examples.md).

## Recycling and native deletion

`Maintenance.RecycleBin.Enabled` is opt-in and defaults to `false`. Existing explicit values are preserved. When false, automatic torrent removal and maintenance cleanup send the authorized deletion to the torrent client, including content deletion when requested. Native content deletion still requires a fresh complete file-reference inspection: a sole torrent on the only configured client can use the native file inventory without local mappings. For multiple possible file references, configure local path mappings so Torrentarr can compare paths and file identities. A known shared payload is retained through record-only removal; ambiguous or unavailable file references hold removal. Distinct file identities are accepted only on supported local filesystems, not on independent remote exports that could alias the same payload. Torrent clients do not guarantee that deleting one torrent preserves another torrent using the same file path. Automated removal also requires consistent progress and remaining-byte evidence. A genuine stalled metadata download reporting zero remaining bytes can retire its torrent record, without deleting content, only after an exact native inspection confirms an empty file list. Missing or contradictory payload observations hold removal. Registration-loss cleanup and removal before import confirmation still require their separate path and file-reference checks.

When Torrentarr cannot verify storage references for cleanup that requires it, the Issues page groups mapping problems by client and points to the required client and Torrentarr paths. It rechecks active holds automatically. Even if both paths use the same name, configure the mapping explicitly and verify that the intended storage is mounted inside Torrentarr.

A writable shared reservation is a safety hold, not a reason to relocate or remove either torrent automatically. Both its actual incomplete storage and eventual final path must be independent of other writable or seeding torrents. Changing only the qBittorrent save location may leave the incomplete path shared; moving to a partly populated destination may instead move files out of another torrent's source. Preserve existing payloads and seeding obligations while establishing independent storage. Torrentarr rechecks the native inventory and clears the hold only after it verifies the conflict is gone.

For a paused, eligible incomplete torrent with an exclusive, verifiably mapped native filename alias on supported local Linux storage, enabled automatic paused repair can correct the name without replacing a file. It records the repair durably and waits for an ordered native recheck of all affected aliases before allowing normal writes or removal. Unknown file references, multiple physical names, unsupported filesystems, and unmet tracker protection remain held; the repair does not move shared content or override an ignored tag or disabled automatic resume.

The separate registration-cleanup operation removes only the torrent record. It requires verified mapped paths so Torrentarr can reserve the retained payload against later orphan cleanup. If the payload cannot be reserved, the record stays in the client. A failed recycle operation does not silently switch to this record-only operation.

When true, cleanup moves eligible files to recycling and retains file-reference, shared-file and rollback checks. A recycling failure never falls back to permanent deletion. Maintenance previews label permanent deletion separately, and configuration changes require a new preview. Orphan-file cleanup follows the same recycling setting: it recycles when enabled and permanently deletes individual orphan files when disabled. Both orphan modes require complete global file-reference inspection, explicit local path mappings, and scan roots that exactly match a mapping's Torrentarr path. Local native file and directory identities must also establish that a candidate is independent of every mapped torrent and protected application/recovery path. Bind-mount aliases are protected, and files sharing an indistinguishable native identity are conservatively retained, including distinct hardlink names. The running Torrentarr host and resolved worker binaries, their applicable managed startup files and local dependencies declared by their active SDK dependency manifests, and update recovery artifacts remain protected even when no update is pending. This does not reserve unrelated sibling files; dependencies outside the application bundle or absent from its manifest are not inferred. Linux orphan cleanup can also inspect one CIFS/SMB share mounted with `serverino` and `cache=strict` or `cache=none`, provided its mount boundaries, exact directory entries and stable file identities can be verified. Separate SMB mounts, mixed torrent filesystems, nested mounts, ambiguous identities and files with unverified or multiple hardlinks are deferred. Other remote or unsupported filesystem identities cannot establish independence and are deferred. SMB file-reference inspection retains a 30-second base budget plus one second per 1,000 mapped alias references, capped at three minutes; the local-filesystem budget remains 30 seconds. Exhausting the budget blocks mutation rather than accepting incomplete file-reference evidence. A fresh inspection is required before each mutation and again before unlinking after a cross-filesystem recycle copy. Files of every extension are eligible, including orphaned `.parts` files. Active qBittorrent `.!qB` files and hash-associated `.parts` files are protected. Excluded qBittorrent files may use a hidden `.unwanted` folder. Orphan inspection reserves plausible normal, hidden, and incomplete-file path variants; physical cleanup requires verified native layout and a sole matching path, and defers ambiguous layouts. On a verified CIFS/SMB mount, a stale completed-file `.!qB` lookup is ignored only when the completed identity is stable, the old lookup either identifies the same file or a force-synced lookup confirms it is absent, and two directory observations contain only the native completed name. Torrent recycling leaves empty source folders in place. The orphan scan can remove reviewed empty folders and subfolders after eligible contents are cleaned up; scan/mapping roots, protected paths and nonempty folders remain intact. Inspection walks immediate directory listings in ordinal file order, with children before their parent directory; the per-run file/action limits and a 30-second traversal budget preserve a durable continuation cursor after an accepted run. In Manual mode, a zero-action batch with a changed cursor offers Record inspection progress; accept it and check again to continue. This does not change any files. Incomplete work is reported as partial, never inferred as a clean full scan. An exceptionally large single flat directory still needs its immediate names ordered, so a budget-interrupted listing is retried rather than skipped. An unreadable branch remains recorded as incomplete while other paths continue; it is rechecked on the next sweep, and a partial sweep cannot clear earlier inspection failures. Recycle retention requires an enabled recycle bin. The same reserved application-storage checks also apply to mapped torrent deletion, same-host native paths, filtered files, recycle source and destination paths, and legacy or committed recycle entries. A native removal with confirmed protected content may remove only the torrent record under its normal safety rules; operations with unknown local file references are deferred. Unmapped remote client paths are not assumed to be local.

Issue details show the affected subject's evidence and next action. HTTP request summaries include method, route template, status, duration and request ID: successful requests are DEBUG, 4xx WARNING and 5xx ERROR. Caller cancellations are recorded at DEBUG with status 499; unavailable upstream services return 503 and upstream timeouts return 504. URLs, credentials and tracker passkeys are redacted from diagnostic evidence.

Protected single-file recycling that removes the torrent record first requires the recycle destination to be on the same mount as the source. If the mounts differ, Torrentarr defers without removing the torrent record or moving the payload; it does not fall back to staging the payload first. On the supported path, Torrentarr checks all mapped clients again before moving the payload. This is a snapshot, not an atomic lock across clients and storage. Avoid adding or remapping torrents that share the payload while recycling runs. If an external client adds a reference after the final inventory, the payload may already have moved to recycling; inspect its references and restore it from the recycle bin before resuming the affected torrent.

Rechecks deferred by an active recovery claim or safety limit are recorded as skipped with a reason, rather than as client failures. Missing unselected or incomplete torrent files retain file-reference protection without generating missing-file warnings. Successfully checked orphan prerequisites clear their old alerts even when another selected operation is blocked.

Scheduled previews also reconcile older alerts for the operations they inspect; previews with temporary configuration overrides do not clear production alerts. Tracker observations expire from their original fetch time, and unknown states are rechecked sooner. Recovered or removed torrents clear their tracker alerts during host inspections, without waiting for an Arr worker cycle. Ordinary user pauses remain protected without being counted as automation issues unless an actual protection risk is present. Error recovery and paused-torrent repair show their individual requested, observed, or unconfirmed recheck progress in Manage. Multiple outstanding recovery operations for the same client and torrent count as one recovery issue, and unreadable saved evidence remains a separate warning until verified.


## Maintenance tag names

Maintenance tagging fields (`Hardlinks.Tag`, `AutomaticManagement.PrivateTag`, and
`AutomaticManagement.TrackerErrorTag`) each name one tag. Outer whitespace is
trimmed; comma-separated names are not valid for these single-tag fields.
An existing invalid setting blocks only its affected maintenance operation until
corrected. `TrackerAssignments.Tags` is a list of individual tags; comma-separated
entries are split, trimmed and deduplicated to match the torrent client's tag
format. Configured exclusion and ignored-tag lists likewise match their individual,
trimmed comma-separated entries. Existing manual tags are not adopted by this
normalization.

## Library-aware hardlink auditing

Open **Maintenance → Storage → Hardlink audit** for the selected client. The
library-entry budget is under **Advanced**.

Enable `Maintenance.Hardlinks.CountLinksInsideRoot` to distinguish a library link
from copies linked only inside download or cross-seed folders. List local library
and ignored roots explicitly. Each root must match a `Maintenance.PathMappings`
local root exactly. Configure a separate mapping for a nested ignored folder, and include the corresponding client path even when library files are
outside the torrent download mappings.

```toml
[[TorrentClient.seedbox.Maintenance.PathMappings]]
ClientPath = '/library'
LocalPath = '/data/library'

[[TorrentClient.seedbox.Maintenance.PathMappings]]
ClientPath = '/library/cross-seed'
LocalPath = '/data/library/cross-seed'

[TorrentClient.seedbox.Maintenance.Hardlinks]
Enabled = true
CountLinksInsideRoot = true
LibraryRoots = ['/data/library']
IgnoredRoots = ['/data/library/cross-seed']
MaxInspectedEntriesPerRun = 10000
MaxInspectedTorrentsPerRun = 1000
RemoveClearedTag = true
Tag = 'noHL'
```

The audit examines the largest mapped torrent file, using device and inode
identity to find a different directory entry in the library scope. A cross-seed
link outside that scope supplies no library evidence. Nested library roots are
scanned once. Ignored subtrees are excluded, and an ignored root containing an
entire library root makes coverage unknown.

Root-aware inspection supports 64-bit Linux with local ext2/3/4, XFS, Btrfs,
tmpfs, ramfs, and OverlayFS mounts providing complete `statx` identity. CIFS/SMB,
NFS, other filesystems, and other operating systems produce an explicit unknown
result. The ordinary link-count audit remains available independently.

The scan uses directory handles and refuses symlinks, special files, nested
filesystem mounts, missing paths, incomplete identity, and changing files or
directories. It stops after the entry budget, thirty seconds, or sixty-four
nested directory levels. A preview shares one coverage pass among its selected
torrents. Execution rechecks coverage and shares the configured entry budget
across its actions. A budget-limited run may require another normal run.

Complete coverage without a library link can propose the missing-hardlink tag.
A verified library link can remove only a tag recorded as applied by Torrentarr,
when `RemoveClearedTag` is enabled. Incomplete coverage preserves tags and shows
the reason in maintenance diagnostics. This tool performs tag changes only.

Before enabling automatic tagging, verify that each path mapping points to the
same underlying files the torrent client sees. A valid path and identical file
contents alone do not prove that the configured bind mount points to the right source.

On macOS, orphan cleanup protects paths that differ from a torrent's mapped path only
in case or Unicode spelling. Case-sensitive volumes can therefore retain a separate
file with an ambiguous name rather than risk removing a torrent's file.

## Automatic tracker recovery

`TrackerRecoveryEnabled = true` on each torrent client enables automatic retries for
recoverable tracker failures, including torrents outside Arr categories. Retries
wait 10, 20, then 40 minutes, capped at once per hour, and request at most two torrents
per client per protection inspection. Cooldowns survive restarts. Successful fresh
tracker observations reset them. Client-provided minimum/next announce times are
respected. Rate-limit messages impose a shared cooldown across torrents on the same
tracker and client (at least ten minutes, or the advertised wait when longer),
including when the client still labels the tracker working. Uncontacted copies are
excluded from tracker-failure affected counts; actual deadline risks remain visible
separately. Registration, credential and peer-limit rejections
are retained for attention instead of repeatedly announced.

Torrentarr resumes protected pauses only when its receipt verifies the pause and fresh inventory
confirms native limits are cleared. Manual pauses and ignored/excluded torrents are
preserved. The free-space allocator reserves active downloads first when it has a
Torrentarr-attributed pause with an upcoming HnR deadline. It then gives that pause
priority within the available capacity above the reserve.

The migrated schema preserves existing unregistered cleanup settings. Enable automatic
cleanup explicitly in the client’s maintenance settings. If a prior build already
rewrote the settings, compare the pre-upgrade backup with the current configuration
and restore the affected settings individually. Keep any later operator changes.

An operation's `Scope` can be `inherit` (the default), `all`, `managed`, or `explicit`.
It overrides shared category scope only for that operation. Shared and operation
exclusions still apply. Unregistered cleanup requires repeated, definitive
registration rejection from the same tracker over the sustained-failure interval,
followed by fresh tracker evidence and the ordinary removal and HnR checks.
Eligible cleanup removes the torrent client entry and keeps its files. Torrentarr
records mapped files so later orphan scans also preserve them. When orphan scanning
is configured, cleanup requires mapped file evidence. Unknown obligations keep
the entry protected. Local file rechecks belong to error recovery.

Issue technical details show recovery activity, next retry and unresolved blockers.
Accepted requests alone never establish tracker credit or resolve an issue.

# Torrent maintenance

Open **Maintenance** and choose a section. Select a torrent client, then choose a tool in Recovery, Organization, or Storage. Opening the page does not scan or change torrents or files.

## Tools

| Group | Tools |
| --- | --- |
| Recovery | Error recovery, paused-torrent repair, unregistered-torrent cleanup |
| Organization | Category reconciliation, automatic torrent management, private-torrent tagging, tracker-error tagging, duplicate-torrent reconciliation |
| Storage | Orphan-file cleanup, hardlink audit, recycle-bin retention |

Every original configuration option remains available. Common options appear first, followed by advanced controls. Shared settings hold the maintenance master switch, scope, path mappings, recycle bin, and execution safeguards. Connection, free-space monitoring, seeding, and trackers remain in the client configuration dialog.

## Configure, check, apply

1. Open **Maintenance → Shared Settings**, or use **Open Shared Settings** in a saved torrent client's editor.
2. Enable maintenance and configure the shared settings and chosen tool. Save changes. Saving never runs a tool.
3. Choose the tool's **Check** action. Review proposed mutations, blocked changes, and diagnostics in **Preview results**.
4. Apply the reviewed preview once in Manual, or select Automatic and save to enable future scheduled runs. Automatic remains enabled after restart and requires no restart to activate.

Drafts stay available while moving between Settings and Maintenance. Switching maintenance clients or leaving both groups prompts before discarding changes. Preview plans expire at their configured TTL, execute once, and become invalid after relevant configuration changes. Preview results appear in the originating category. Open **Maintenance → Recent Runs** for history.

## Duplicate torrent cleanup

This optional Organization tool is disabled by default. It proposes removing only a redundant, fully downloaded native torrent **record**, never its files. The retained record must be complete, independently verifiable, in scope and safe from native automatic removal. The candidate must independently clear current tracker protection and applicable Arr import status. Imported library files are never compared to torrent files to establish import status.

**Automatic redundant-record prevention:** Normal monitored-category processing also checks exact shared native destinations on the same client. If a distinct torrent already has the complete identical selected file/piece vector, an idle redundant record can be retired before any applicable HnR threshold has been reached (including durable prior progress), or when no HnR obligation applies. Only a positively verified zero-transfer, zero-progress duplicate can use the unmatched-tracker exception. Known triggered protection, unclear evidence, excluded categories, disabled removal rules and active import/recovery claims prevent this action. The redundant record alone is removed; all files, the other torrent and its tracker registrations remain untouched. Different native locations or clients require the separate full duplicate-maintenance proof, which retains its configured enablement and execution mode.

The tool requires a connected client exposing exact identity, native selected file and completed v1 piece evidence, compatible piece lengths and full nonempty regular-file coverage, plus valid local path mappings. It checks the actual native payloads; records with unsupported layouts, missing file evidence, or differences remain unchanged. Inspection is bounded across batches and can be continued without changing torrents. A check or scheduled run starts with a fresh global native inventory, including file mappings and tracker/property observations, to avoid decisions from incomplete client scope; on large libraries this is more expensive than a normal torrent loop. The duplicate piece/byte verification then processes at most 16 plausible pairs per batch, stops between pairs after its time budget, and reads only those native payloads. Keep this optional tool disabled unless its verified cleanup is needed.

Private tracker membership, passkeys and different-infohash announce URLs are never copied. Explicit **Allow public duplicate tracker merge** permits only an exact already-configured credential-free public announce URL for the same infohash, when that rule authorizes adding it and neither record is private. The retained membership must be observed before any removal. Otherwise the candidate remains untouched. Accepted or uncertain removal requests are reconciled without repeating them; files remain protected until fresh ordered native absence and retained payload evidence verify the result.

## If a move is interrupted

A qBittorrent category or save-path change does not prove that the files moved.
After an interrupted cross-filesystem move, the destination may contain an
incomplete file of the expected size. Do not retry over that file or delete the
original based on the displayed progress.

Keep the original and the incomplete copy separate. Once you have verified which
copy is intact, restore the destination from it and have qBittorrent force a
recheck. Verify completion before removing either copy, and honor the torrent's
seeding requirements.

## Scheduling and protection

Every torrent removal and deletion of referenced torrent content requires current HnR clearance. Manual execution, custom-format rejection, failed categories, import errors, and file exclusions cannot bypass it. Unmet or unknown obligations prevent those deletion actions. They do not block imports, configured pauses/resumes, tracker/category changes, or repair; those actions retain their own scope, capability, path, and file-reference checks. Arr queue removal and blocklisting for failed downloads follow confirmed protected removal; Arr is not asked to remove the torrent independently. Recycle preparation rechecks clearance and restores moved content if clearance changes before client removal.

Manual mode applies a reviewed preview once. Automatic mode runs on the saved schedule without requiring a restart and retains scheduling across restarts. Existing session settings migrate to Manual with their schedules preserved. Cron expressions use UTC. Missed runs are not replayed. Each client's tool only claims a scheduled UTC minute later than the one it last claimed, even after restart. After a clock correction backwards, automatic runs for that tool wait until the clock passes its last claimed minute. You can still review and apply a manual preview.

The maintenance coordinator performs repair execution. Normal torrent processing and protection inspection observe repair incidents and preserve unresolved torrents. Durable request claims prevent duplicate checks across processes. Failed or unconfirmed checks do not authorize deletion. Once healthy, repaired torrents can continue file filtering and Arr imports while removal remains protected until the healthy reset. Recovery recycling requires an explicit outcome, confirmed completion, a continuously observed failure window, and all file-reference and seeding safeguards.

## Completed orphaned Arr queue entries

Normal Radarr and Sonarr queue synchronization can retire a completed, import-blocked download whose current library association is proven absent. Torrentarr verifies the native client, hash and incarnation, exact Arr download-client route, current parser and complete catalogue, and absence of active imports. A missing or stale library ID alone is not sufficient. Other Arr types without equivalent verified parser evidence remain deferred.

This path does not require the title-mismatch blocklist rule, ordinary seeding retirement limits, or a historical import receipt to match a library entry that no longer exists. Current HnR obligations, explicit no-removal/ignore rules, uncertain or active import state, and physical file/recycle safety still apply. Removal uses the normal guarded native deletion path; Arr reconciles its queue after the torrent disappears. No release is blocklisted or searched again, and the historical import record is retained.

## Recycling and retention

When recycling a completed, single-file private torrent with observed seed credit, Torrentarr can remove the torrent record before moving its file on the same filesystem. This checks tracker clearance while the torrent is still seeding, since stopping it can clear the client's tracker status. If the client does not acknowledge the removal or the file or its references change afterward, Torrentarr leaves the original in place for manual recovery.

Recycling records durable source and destination paths and a committed recycling timestamp. Retention starts at that timestamp, rather than the media file's original modification time. Moving files on one filesystem does not reclaim disk space; permanently deleting expired recycled files does.

Incomplete moves and ambiguous references preserve files for manual recovery. Legacy recycled content receives a full retention interval when explicitly registered. Purges revalidate reviewed file size and modification time and respect actual file-count budgets. On Linux, macOS, and Windows they also reject files whose native identity changed or cannot be verified after preview. Orphan cleanup requires a fresh file-reference inventory across configured clients and excludes recycle, resume-data, database, log, and pending recovery paths. Recorded recycled payloads remain protected from orphan cleanup even after changing the recycle path or turning recycling off. Retention reports entries outside the current recycle scope for manual recovery and continues with entries it can verify in the current scope.

## Compatibility

The canonical configuration remains `Maintenance`. Interim `Storage` and `Recovery` layouts are read without discarding original maintenance settings. No optional tool is removed. Missing settings cannot be reconstructed if an earlier saved migration already discarded them; restore them from a backup or configure them again.

See [configuration](../configuration/maintenance.md), [control reference](../configuration/maintenance-controls.md), and [examples](maintenance-examples.md).

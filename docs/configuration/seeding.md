# Seeding configuration

Seeding policies control ordinary removal and rate limits. Hit & Run protection is
a separate prerequisite: meeting an ordinary removal limit never overrides an unmet
or unknown tracker obligation. Client counters are estimates and cannot guarantee
tracker-side credit or uninterrupted service.

Every torrent removal and referenced-file cleanup must pass all applicable protections.
An explicit `RemoveTorrent = -1` (Never remove) at any applicable client, category,
Arr, or matching tracker scope blocks cleanup as well as ordinary seeding removal.
Omitting the setting inherits. Cleanup also stays disabled when no applicable rule enables removal.
Completed torrents must satisfy the effective ratio/time removal policy, including its
configured AND/OR combination and any legacy minimum seeding requirements. Incomplete
torrents must pass minimum age and stalled grace: `StalledDelay = -1` holds them indefinitely,
`0` adds no stalled grace, and positive values require that many idle minutes.
Custom-format failures, failed categories, missing files, Arr errors, and maintenance actions
cannot bypass these checks. HnR retains its veto for all remaining or unverified registrations.

A real tracker that explicitly reports the torrent deleted, not found, or unregistered
in a failure response no longer contributes a protection obligation or tracker-specific
seeding override, but only when every announce URL for that host confirms the loss.
Authentication failures, network errors, unknown statuses and other tracker obligations
remain protected. Tracker recovery reinstates its policy. For a completed torrent with
all real registrations definitively lost, verified zero connected peers and no upload activity,
ratio and seeding-time targets no longer delay configured removal; Never remove and other
ordinary safeguards still apply. In automatically managed categories, an incomplete
torrent whose real trackers all confirm registration loss and whose fresh reported speed
is 0–1,024 B/s may use failed-download handling without the stalled timer. Minimum age,
Never remove, exclusions, free-space and recovery guards, import and shared-file checks,
and configured failed-category routing or recycling still apply. Changed torrent activity,
category, location, or re-addition invalidates an earlier removal decision.

## Persistent idle and stall deadlines

Torrentarr stores idle upload, metadata and stalled-download timer start and expiry
as UTC timestamps in its database, scoped to the client, torrent hash, addition
time and timer type. Restarting or replacing the container does not restart an
unchanged timer; changing the grace duration recalculates its deadline. Client-reported seeding time and valid download activity timestamps are preferred.
An unavailable connection, failed response or omitted torrent in a category-filtered result cannot prove disappearance.
A complete authoritative client inventory or verified lookup can invalidate an absent or replaced torrent; fresh
progress, observed interruption, or a resumed download resets the applicable clock.
An expired timer is only a reason to reevaluate the current torrent: the final
client, storage, import and HnR checks still apply. Time offline is not proof of
tracker seeding credit. A deliberate database-only backup restore is different from
a normal restart: a backup cannot atomically include concurrent on-disk interruption
receipts, so restored observational clocks are conservatively re-established.

## Finished uploads that are paused

Torrentarr recognizes `pausedUP` on qBittorrent 4 and `stoppedUP` on qBittorrent 5.
In managed categories it can resume finished torrents, including manually paused
ones, after checking files and applicable priorities on the owning client.
It resumes when the effective removal threshold is unmet or when verified HnR
obligations still require seeding. An all-excluded torrent retained for HnR can seed
but is withheld from automatic import.

The `qBitrr-ignored` tag skips automatic inspection, import, and resume.
The free-space pause marker and tracker cooldowns withhold resume. A torrent stays
paused when tracker-dependent removal limits cannot be verified or removal is due
and HnR is unknown. Native share limits that would stop or remove the torrent
also withhold resume. A rejected resume is evaluated again on the next scan.

## Configuration structure

Each torrent client has its own `CategorySeeding`. Configure tracker rules under
**Settings → Trackers** or as top-level `[[Trackers]]` entries in TOML.

Each rule requires exactly one nonempty list of instance IDs. Use `ClientIds`
for rules shared by torrent clients and `ArrInstances` for rules scoped to
integration categories. Each selected integration uses its existing torrent-client
scope. Arr overrides take precedence for ordinary tracker behavior, and every
applicable protection obligation still has to clear.

```toml
[TorrentClient.seedbox]
Type = 'qbittorrent'
Host = 'localhost'
Port = 8080

[TorrentClient.seedbox.CategorySeeding]
MaxUploadRatio = -1.0
MaxSeedingTime = -1
RemoveTorrent = -1
Protection = { Enabled = false }

[[Trackers]]
ClientIds = ["seedbox"]
Name = 'My private tracker'
URI = 'https://tracker.example'
Protection = { Enabled = true, CompletionMode = 'time', MinimumSeedHours = 36.0, DownloadThresholdPercent = 10.0, AdditionalSeedHours = 6.0, AccountingGraceMinutes = 60 }
```

Replace the example host and numbers with the hostname and rules reported by your
own tracker. Torrentarr does not discover tracker accounts, requirements, or
alternate domains. List every separate private tracker domain that the client
reports. When alternate hostnames use the same tracker account and accounting rules,
add them to that rule with `Aliases = ["alternate.example"]` (hostnames only).
A successful announce on either configured endpoint provides tracker health evidence
for the same policy; changed announce URLs still invalidate earlier accounting credit.
Do not group unrelated tracker accounts. The primary URI host matches itself and
subdomains, never unrelated suffixes. Each alias matches only its exact hostname.
Internationalized aliases are stored as canonical ASCII IDN hostnames; IPv6 aliases use brackets.
An unmatched private tracker keeps the torrent protected. Preview protection
decisions before enabling automatic removal.

## Tracker protection

A matching tracker with no configured protection inherits client/category protection.
`Protection.Enabled = false` explicitly disables that rule's inherited requirement;
other applicable tracker obligations still apply. Unknown private trackers remain preserved.
No tracker brand has a built-in policy.

### Upgrading from named presets

Torrentarr converts recognized legacy protection presets already present in
`config.toml` to explicit rules and keeps the original as `config.toml.bak`.
The migration applies even if the file already declares the current schema
version. It does not configure new trackers or add hostname aliases. Review
the explicit settings against your provider's current requirements. Unknown
preset values still fail validation rather than weakening a protection rule.

Seeding observations restart for the converted rule without reusing the old
preset's seeding credit. Previously observed download thresholds remain in
effect. Time-only presets that required active seeding through accounting
grace keep that requirement as an explicit setting.

### Protection controls

Each tracker row may have a Protection table. New tracker policies use the following:

| Key | Default and meaning |
| --- | --- |
| Enabled | Omitted fields inherit. The root default is true; false explicitly disables the inherited requirement |
| CompletionMode | `or` by default; `time`, `ratio`, `and`, or `or` for completed torrents only |
| MinimumSeedHours | 48 hours unless set explicitly; enter the tracker's requirement |
| MinimumRatio | 1.0; enter the tracker's requirement if ratio clearance applies |
| AllowClientRatioClearance | false; client ratio alone does not prove tracker acceptance |
| DownloadThresholdPercent | 10%; preservation starts at exactly the configured threshold |
| FulfillmentHours | Absent means no deadline |
| DeadlineStart | `added`; optional `completed` for a configured deadline |
| AdditionalSeedHours | Six additional observed hours after the mandatory minimum |
| AccountingGraceMinutes | 60 minutes of consecutive healthy accounting evidence after requirements are met |
| RecoveryReserveHours | Six hours reserved before the fulfillment boundary for recovery |

Duration/ratio values must be finite and non-negative; a fulfillment window must be
positive. Zero extra margin, accounting grace or reserve disables that allowance.
Minimum time, extra seed margin, accounting grace, recovery reserve, cleanup delay,
and fulfillment deadline are different controls. Zero accounting grace still requires two distinct qualifying observations. Grace resets after
an unhealthy observation or a gap longer than the greater of three minutes and twice the configured scan interval.
Extra seeding after fulfillment is permitted.

### Native counters and uncertainty

Seeding duration and ratio are read from the torrent client, not accumulated or
persisted by Torrentarr. A restart, policy change, or interrupted inspection does
not reset the native counters. Missing or invalid native counters remain unknown.
Torrentarr retains only the necessary identity, historical obligation evidence and
healthy tracker accounting grace timestamps. A tracker/account or policy change
invalidates the previous grace evidence, not the native counters. The remembered
maximum downloaded percentage prevents rechecks from erasing an existing obligation.

Decisions are protected, eligible or unknown, with reasons and native values.
Every applicable obligation is evaluated, including multiple trackers and differing
client/Arr policies for the same tracker. Priority cannot discard another obligation.
Missing tracker health or requirements preserves protection. There is no dead-message
HnR bypass. No ratio infinity, freeleech flag, torrent age or deadline expiry proves clearance.

### Deadline boundaries

Latest recovery start equals fulfillment deadline minus remaining mandatory seeding,
accounting allowance and recovery reserve. Warnings start within 24 hours of that
boundary; at the boundary the risk is critical. If uninterrupted mandatory seeding
plus accounting would already miss the deadline, risk is unachievable. Incomplete
downloads expose a latest completion time; unknown ETA is reported as uncertainty.
A missed deadline preserves protection and triggers reporting/recovery.

Protection checks normally run at least every five minutes when enabled, with
targeted one-minute inspection for deadline or native stop-limit risk. Monitoring runs independently of long maintenance jobs. Outages may delay these checks;
failures back off and preserve protection. These checks cannot guarantee service
availability or tracker-side acceptance. H&R only restricts torrent/content deletion and recycling. Imports, pause/resume, tracker/category changes, and repair follow their configured policies and file-reference checks independently.

Per-torrent native ratio, seed-time and inactive seed-time stop limits can interrupt
protected seeding. Protection temporarily overrides conflicting limits and records
their original values, restoring them after clearance if the user has not changed
them. Private torrents are reconciled even when no tracker policy is configured, so
qBittorrent cannot natively remove an unmatched private torrent before review.
Global client preferences are unchanged. See the [official qBittorrent
share-limit contract](https://github.com/qbittorrent/qBittorrent/wiki/WebUI-API-%28qBittorrent-5.0%29#set-torrent-share-limit).

## Global seeding settings

These are per-client CategorySeeding defaults, with Arr SeedingMode and tracker
ordinary limit overrides where configured. CategorySeeding.Categories can narrow a
category-specific override; matching subcategories requires MatchSubcategories.
Unset values inherit; an explicit negative sentinel preserves the documented disable
semantics. Category override names are case-sensitive native identities, including
spaces inside a path segment. A distinct spelling cannot inherit another category's
override. If a legacy normalized alias could carry a protection or Never Remove
rule and no exact rule resolves the ambiguity, automatic removal is held until the
category spelling is made explicit.

### DownloadRateLimitPerTorrent

KiB/s; -1 means no managed rate setting. Positive values are translated to bytes/s.

### UploadRateLimitPerTorrent

KiB/s; -1 means no managed rate setting. These are per-torrent, not global preferences.

### MaxUploadRatio

Ordinary removal threshold, -1 disables. It does not prove tracker clearance.

### MaxSeedingTime

Ordinary removal time in seconds, -1 disables. Duration strings supported by the
loader are converted to seconds. Stalled-upload timing for ordinary removal is
separate from mandatory completion-based protection observations.

### RemoveTorrent

-1 never; 1 ratio; 2 time; 3 either; 4 both. HnR protection still gates removal.

The effective mode is checked after client, category, Arr, and tracker overrides.
Ratio-only requires a positive ratio, time-only requires a positive duration,
either requires at least one positive limit, and both requires both. An
existing contradictory configuration is shown in Issues without preventing
startup. Saving a new contradiction is rejected. To retire ordinary torrents
that never attract peers, configure mode 3 with a positive time; it does not
waive any HnR obligations.

### Retirement guards

Two optional controls apply to automatic retirement of completed torrents after
the usual ratio or time limits. Tracker protection still applies. Both controls
default to zero, which disables them independently.

```toml
[TorrentClient.qBit.CategorySeeding]
MinimumReportedSeeders = 3
MinimumUploadInactivitySeconds = 3600
```

`MinimumReportedSeeders` uses qBittorrent's reported swarm seeder count. A
reported zero is a count. Missing, unsupported, or stale values hold retirement.
`MinimumUploadInactivitySeconds` uses persisted observations of the uploaded
payload counter. A fresh unchanged counter must span the configured window. [qBittorrent's torrent status serialization](https://github.com/qbittorrent/qBittorrent/blob/master/src/webui/api/serialize/serialize_torrent.cpp), [libtorrent's payload counters](https://libtorrent.org/reference-Torrent_Status.html#all-time-upload-all-time-download)
Uploads, counter resets, identity changes, and missing observations restart the
window. A gap longer than twice the client scan interval breaks continuity.

Open **Settings → Torrent Clients**, edit the client, and find both controls in
**Seeding and Hit & Run**. Use the same keys in `TorrentClient.<id>.CategorySeeding`. Category overrides
inherit the client defaults when blank. Enter zero in an override to disable
that guard for the category. The client editor shows the resulting requirements.
The Host retains inactive observation rows for up to seven days. Disabling the
inactivity guard stops recording samples for that policy. The normal scan gap
rule applies when it is enabled again. Debug logs show the latest evidence,
observation age, and threshold.

### RemoveDeadTrackers

Legacy compatibility flag. True reports matching tracker failures and preserves
the torrent; direct dead-tracker torrent deletion is disabled. False permits
tracker URL removal through RemoveTrackerWithMessage, subject to fresh protection.
Ordinary tracker handling preserves and reports failures. Maintenance recovery may recycle content only after explicit configuration, confirmed repair, sustained failure, and all protection checks.

### RemoveTrackerWithMessage

Tracker-message matching for ordinary tracker handling. Removing a configured
tracker remains subject to fresh protection checks. Private torrents keep the
configured tracker URL and their last remaining announce URL even when a message
matches; removing either would destroy the only way to re-announce. The same protections apply to explicit `RemoveIfExists` actions.

## Per-tracker configuration

### Tracker inheritance

For ordinary limits and tracker actions, Arr-level entries replace client entries
on normalized host collisions. Protection evaluates all applicable obligations
rather than choosing the highest-priority clearance rule.

### Tracker fields

Name is a display label. URI identifies the tracker host. Priority selects ordinary
handling precedence, with configuration order breaking ties; it is not permission to discard another tracker obligation.
MaximumETA is an ordinary slow-download threshold. DownloadRateLimit/UploadRateLimit
are per-torrent KiB/s. MaxUploadRatio/MaxSeedingTime override ordinary limits.
AddTrackerIfMissing, RemoveIfExists, SuperSeedMode and AddTags remain explicit
tracker actions. `SortTorrents` applies only to managed torrents matching an enabled
rule by announce host or configured tag. The tracker editor leaves optional overrides
inherited until configured.

### Unified protection and migration

All HnR rules use one protection evaluator. Incomplete downloads at or above the
configured threshold are always preserved, regardless of ratio, seed counters or
deadline. The highest observed download percentage persists across rechecks.
Only a new torrent incarnation resets that evidence. Unknown evidence blocks clearance.

Client defaults live in `CategorySeeding.Protection`; category overrides use
`CategorySeeding.Categories[].Protection`; tracker rules use `Trackers[].Protection`.
Overrides are sparse: omitted fields inherit client → category → tracker settings.
Every independently applicable tracker obligation must clear.

Old HnR modes and minimums are imported once into Protection and removed from saved
configuration. Completed ratio/time AND/OR requirements are retained; the old tracker
update buffer is added to the extra seed margin in hours. Partial-ratio overrides,
legacy selectors and exclusive threshold switches are removed. New API writes reject
those removed settings. The original config is backed up before a migrated file is written.

Migration retains historical threshold and activity evidence, discards old locally
accumulated seeding counters, and starts tracker accounting grace afresh. Seeding
time and ratio come directly from the current native torrent instance; configuration
changes never reset these counters. A healthy tracker and accounting grace are
still required before local requirements permit removal. Native-limit change
receipts remain intact, and old maintenance approvals must be previewed again.

Before re-enabling automatic maintenance, review decisions for partial, completed,
missing-file and unhealthy-tracker torrents and confirm the new configuration loaded.
Do not assume a paused torrent is safe to resume without known pause attribution.
This does not remove warnings already recorded by the tracker.

## Native stop limits

When protection is explicitly configured, conflicting managed per-torrent stop
limits are recorded and temporarily disabled to preserve seeding. After clearance,
previous values are restored only if the unlimited values still belong to Torrentarr;
later user changes are retained. Private torrents without a matching tracker policy
are also treated as unresolved and keep their native stop limits disabled until
configuration or manual review resolves them. Global qBittorrent preferences are
never changed.
A stopped torrent with unknown pause attribution is reported rather than assumed safe
to resume. Review client global stop/queue settings separately.

## Troubleshooting

Before changing a policy, inspect tracker messages, privacy, completion timestamp,
current state, client counter resets, and the labeled protection evidence.
Mandatory completed seeding time is separate from the optional fulfillment
deadline and is not measured from when a torrent was added.
Client upload/download counters and screenshots cannot establish the exact cause
of a tracker warning. Do not remove/re-add a torrent to try to erase an obligation.

See [Maintenance recovery](../features/torrent-maintenance.md) and
[maintenance configuration](maintenance.md) for safe repair and storage controls.

## Recovering private-tracker torrents

Tracker DNS errors occur on the torrent-client host, which may use a different
resolver, VPN, or proxy from Torrentarr. A reachable qBittorrent WebUI does not prove
working announces. Torrentarr reports failed tracker accounting by client and
hostname; client-reported seeding time is not proof of tracker-account credit during an outage.

`scripts/restore_hnr.py` is a one-off recovery utility, using Python 3.11+ standard
libraries on POSIX systems with durable directory synchronization. Its `--plan` mode reads the configured clients, a consistent database
snapshot, archived `.torrent` files, and mounted media libraries. It creates a
private, resumable metadata index and a hash-keyed manifest bound to each planned
client endpoint, authentication identity and scoped tracker host membership. Archive
filenames are never accepted as proof of torrent identity; distinct raw metadata
files sharing an info hash require manual review, even when only their announce
URLs differ. Identical raw copies are harmless. Keep the manifest, index, and
backups outside version control; torrent metadata contains private announce
credentials. Old manifests without these identity bindings require a fresh plan.

This recovery utility (not Torrentarr itself) accepts only nonblank ASCII client
IDs and scope references, and simple ASCII DNS hostnames or canonical IPv4 addresses
with an optional HTTP(S) scheme in `Host` and a separate `Port`. Host paths, embedded
ports, IPv6 and ambiguous case-variant library rows are held for manual review rather
than using approximate Python casing or URI normalization. An unsupported identity
or address stops planning before any client connection. Tracker aliases are separate
from torrent-client connection addresses: the configuration stores their canonical
ASCII IDN or bracketed IPv6 values, and the recovery tool preserves those exact
hostname distinctions.

```sh
python3 scripts/restore_hnr.py --plan \
  --config /private/config.toml --database /private/torrentarr.db \
  --archive /torrents/torrents --data-root /torrents \
  --library-root /movies --library-root /series \
  --manifest /private/hnr-recovery/manifest.json
```

Before `--apply`, back up client settings and affected metadata, hold Arr workers
and client maintenance, and set the client removal mode to Never remove. Run only
one recovery process per manifest and avoid competing client changes during recovery.
The utility reads explicit TOML, not runtime environment overrides. Remove relevant
client, legacy storage and global mode overrides from the deployment and recovery
process before applying, and verify that the effective workers are held. A changed
client endpoint or authentication identity requires a fresh plan. Supply that held
configuration and the same data root and approved media roots:

```sh
python3 scripts/restore_hnr.py --apply \
  --config /private/config.toml --data-root /torrents \
  --library-root /movies --library-root /series \
  --manifest /private/hnr-recovery/manifest.json
```

Use `--stage-only` with `--apply` to register metadata and reusable content stopped
before a later verification pass. Run the same manifest without `--stage-only` to
continue rechecks and verified starts.

Recovery adds missing metadata stopped in `hnr-recovery` with the `torrentarr-recovery-hold` tag
and an operation-specific recovery tag recorded before the add. A lost add response
can be reconciled only from that exact tag and positively observed native torrent
identity. Missing torrents are eligible only when the raw ASCII library client/hash,
native endpoint binding and prior native added time agree with the scoped native-limit
or protection history receipt. Ratio-only, seeding-time-only and inactivity-time-only
native-limit receipts are recognized. Legacy unbound receipts, missing library
provenance and different endpoint/incarnation evidence remain visible as
`historical-endpoint-unconfirmed`; they cannot authorize an add. Torrents re-added or
appearing independently after planning remain untouched; unknown outcomes without
the recorded tag require manual review, not replay. Existing
native torrents are adopted only at their original save path and through recorded
category, tag and automatic-management transitions. Edits outside those transitions
remain held. Archive tracker evidence is never shared across client instances;
observed live tracker host membership or conflicting historical evidence that differs
from the archived metadata prevents automated recovery. Recovery uses existing files
without overwriting collisions and performs a real piece recheck
before starting a complete torrent. Library matches use sizes and available piece
samples; qBittorrent's full recheck remains the final integrity check. Copies must
preserve enabled configured disk reserves as well as the utility's minimum reserve.
For NAS media, use a single mount of the common parent when possible: separate
mounts can reject hardlinks even when they report the same device ID.
Missing or ambiguous content remains stopped: the utility does not download missing
data, force-start queued uploads, rewrite tracker credentials, or remove existing
torrents. Already-running torrents are left alone.

Successful starts require healthy real tracker evidence for every hostname in the
original metadata. Missing, malformed, conflicting or localized legacy tracker
statuses cannot prove health. Category restoration and removal of recovery-applied tags
also require the same native torrent incarnation, completed data and verified
manual save path; changing automatic torrent management or moving the data leaves
the recovery hold in place. Original native stop limits are recorded in the manifest
for reconciliation with Torrentarr's operation ledger. Recheck dispatch and observed
piece-check completion are recorded against the native incarnation and save path.
Rerun the same manifest after a long recheck or after a queued torrent starts seeding
to continue verification. A lost recheck reply is never replayed without positive
completion or known-unsent evidence, and a resume-data check alone cannot certify
piece verification. Manifest receipts are synchronized to both file and parent directory
before mutation; an unsupported filesystem or synchronization failure stops recovery. Review queued, missing-content,
missing-metadata, verification, and storage-reserve blockers individually. Keep
recovery holds until decisions have been reviewed. Restore original automation
settings after quarantining unresolved candidates. HnR clearance depends on the
tracker's records.

Add `torrentarr-ignored` manually in qBittorrent to skip automated actions on
a torrent. Torrentarr also honors the legacy `qBitrr-ignored` spelling, including
in Tagless mode. Both forms preserve file-reference evidence for cleanup and
exclude the torrent from automated recovery.

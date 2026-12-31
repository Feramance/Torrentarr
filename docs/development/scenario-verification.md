# Scenario verification: issue 629

[Issue #629](https://github.com/Feramance/Torrentarr/issues/629) is the authoritative behavior map, pinned to [master `1ec96688`](https://github.com/Feramance/Torrentarr/tree/1ec96688bdf018164de7b4d0eca72cbc7580d15d). The results below are against [RC `e07f6bb`](https://github.com/Feramance/Torrentarr/tree/e07f6bbadf9c2ada8b12a5a9073f3b96afbbb482) plus the coverage changes and the tracker-card display fix, not a statement about what shipped on master.

The local verification branch also includes the two follow-up fixes in
[PR #625 at `82ef799`](https://github.com/Feramance/Torrentarr/tree/82ef79910ee051b72357f2a5793e53a4e388d6e1).
Their existing regressions cover file-backed worker-history retry (B01),
bounded tracker reads and confirmed torrent disappearance (N01/T02), and
import cooldown with no duplicate pending dispatch (T04). These are not new
coverage changes here and do not close the live combined scenarios.

All 53 scenario IDs and nine combined priorities are listed, not certified. A source comparison is not an execution. TestServer, browser HTTP stubs, packaged worker binaries, and a real deployed service are distinct evidence.

For the latest results, use the [53-row evidence index](https://github.com/Feramance/Torrentarr/issues/629#issuecomment-7739868117) and the [verification log](https://github.com/Feramance/Torrentarr/issues/629#verification-progress). The matrix below retains earlier observations at their recorded revisions. Passing PR checks and testing a PR image do not verify a subsequently published release. The Linux kernel SMB3 read-only mount check was excluded and not run.


## Scenario rows

**Evidence labels describe what is recorded, not overall completion.** A live fixture uses a real packaged process, client, browser, or filesystem for the stated behavior. An automated fixture may stub dependencies or use a TestServer. An inspected fixture was read, not credited as executed here. Anything listed as remaining is unverified in the stated combination. Some rows have more than one type of evidence; the label highlights the strongest relevant evidence for a subcase, not every edge.

An earlier set of targeted packaged checks used Linux x86_64 at [#630 commit `ba53efc`](https://github.com/Feramance/Torrentarr/tree/ba53efc748a8ed999dbddeb1eee3627bc41d5d5a). They used stock qBittorrent 5.3.1 for shared-file references and tracker-loss rollback, Torrentarr 7.1.0-1 for the old-package migration and restore, and a disposable pinned Caddy/Keycloak setup for browser authentication. Earlier runs retain their own revision or release context below. CI status and platform builds do not certify native install, rollback, or mounted filesystem behavior.

| ID | Scenario | Recorded evidence | Evidence / remaining work |
| --- | --- | --- | --- |
| D01 | Fresh Docker/Compose install | Live fixture | Linux/amd64 image from `6a844b1` passed the repository smoke: non-root ownership, config/database persistence and restart, custom health port, and invalid ID/read-only config rejection. A separate network-isolated Compose fixture with a read-only media bind restarted successfully and left the dummy file unchanged. Wrong download binds, CIFS and native ARM64 runtime remain open. |
| D02 | Native, standalone WebUI, and workers | Live fixture | Packaged Linux standalone beside Host verified startup, occupied-port rejection, dummy login/logout, password rotation and session invalidation on restart. Documented GET /api/config now matches Host for typed redacted JSON, rejects anonymous requests, and leaves the WebUI endpoint unchanged. Other platforms and role modes remain open. |
| D03 | Startup with existing state / upgrade / revert | Live fixture | CachyOS Linux x86_64 at ba53efc: a second Host refused the same config directory while the incumbent migrated it. Stopping the incumbent after TOML publication but before a blocked SQLite write left the older backup byte-identical and the database healthy. Restart completed the upgrade. A physical same-directory restore then reopened with the genuine 7.1.0-1 binary and recovered the original marker. At `c67db9d`, a genuine late uniqueness failure rolled back the in-progress SQLite schema change and preserved the two legacy rows; correcting the dummy conflict let the next startup migrate, and a second restart was unchanged. Process death inside a SQL statement and power loss were not exercised. |
| D04 | Update channel and release | Inspected fixture | Inspected fixture: channel changes, stable excludes prereleases, paired downloads and Unix worker rollback. In a mock HTTP fixture, a worker 503 rejects the download pair and retry succeeds. Real platform installs remain open. |
| D05 | Shutdown / unexpected worker loss | Live fixture | Existing fixtures cover launch retry/backoff, stale heartbeats and a shared recheck claim. The packaged Linux smoke held an actual worker's catalog HTTP read open, restarted that worker, observed the old PID exit and the replacement report success. In a separate two-worker run, the Host automatically replaced only a worker killed during a held read. A separate real qBittorrent run verified a worker-attributed resume across abrupt worker death; retirement before and after admission was tested separately; other mutation classes remain open. |
| C01 | Discovery and first run | Automated fixture | Existing fixture: loader migrates legacy stalls and writes backup, refuses unsupported formats, and preserves compatible 5.14.6 from remigration. Deployed mounts/permissions open. |
| C02 | Save vs activate | Automated fixture | Existing authenticated Host fixtures: rejects removed config keys without modifying disk and publishes valid scoped changes. Actual fast consecutive live worker acknowledgments remain open. |
| C03 | Legacy keys, inheritance, and scope | Live fixture | Packaged Linux Host and Firefox retained interleaved shared and scoped legacy tracker rules in source order without filling an inherited flag. Physical rollback preserved exact backup bytes; migration restarted correctly. Exact and case-only duplicate Arr processing routes were rejected; a second Linux Host was refused during interrupted startup migration; power loss and interruption inside SQLite DDL remain open. |
| C04 | Rename / retired client / config rollover | Live fixture | Packaged Linux workers adopted retirement before admission without an obsolete resume. After admission, a worker crash and client re-enable settled the already accepted resume from fresh evidence, without replay. Rapid rename/revision churn and other mutation classes remain open. |
| C05 | Path mapping and file identity | Automated fixture | Existing disposable inventory fixtures: RequiredClientUnavailable_BlocksOwnership and MissingFileCapability_BlocksOwnership deny moves; OrphanApply_RechecksFailuresAndNewOwners checks fresh evidence at apply. Cross-OS alias/mount matrix open. |
| N01 | qBittorrent connectivity | Live fixture | Existing RC fixture assertions: suppressed bad credentials until revision changes, bounded probe timeout/recovery, targeted notification. Disposable qBittorrent v5.3.1 login and read APIs now passed; isolated reconnect across DNS/TLS and multiple versions remains open. |
| N02 | Arr and request-provider connectivity | Live fixture | Existing RC fixture assertions: all failed Arr episodes raises, partial success retained, incomplete later Overseerr page rejects. Real Radarr/Sonarr/Lidarr read APIs passed on the pinned versions below. Packaged workers on stock Radarr showed independent request state while an Ombi-compatible synthetic sibling returned malformed data and then HTTP 503; recovery updated only that scope. Arr transport failures and real provider versions remain open. |
| N03 | Web login, API auth and bootstrap | Live fixture | Linux Release Host and standalone verified local bootstrap, denied unauthenticated reset without disk writes, rotated the password, rejected the old password, and preserved the cookie/Bearer boundary and config redaction. Separate disposable runs returned 429 after the documented setup request limit, without changing TOML. The packaged Host also verified CSRF logout. External identity roles remain separate. |
| N04 | Proxy/OIDC deployment | Live fixture | Packaged Linux Host passed a positive loopback HTTPS flow through Caddy v2.11.9 and Keycloak 26.8.2: discovery and issuer/signing keys, PAR with S256 PKCE, exact form-post callback, accepted signed admin-group token, Secure session and protected reads. A genuine Brave run through disposable Caddy and Keycloak passed HTTPS sign-in and protected JSON with a Secure HttpOnly session. A missing required group stayed signed out, and direct HTTP sign-in was refused. Stopping the provider kept access blocked; the fix returns a sanitized 503 and leaves both UI modes available. Host and standalone browser success and required-role denial passed in this fixture; during a separate genuine HTTPS callback with the token endpoint returning HTTP 502, both modes returned sanitized HTTP 400, kept config inaccessible and did not create a session. With disposable Brave 159.1.101.63, Caddy 2.11.9 and Keycloak 26.8.2, a mismatched registered redirect was rejected by the identity provider in both Host and standalone. The fixed challenge returned generic HTTP 503 with no session; protected config stayed 401 and health stayed 200. Restoring only the local provider registration restored sign-in. Other proxy and identity-provider variants remain open. |
| O01 | Empty vs disabled vs unavailable | Live fixture | Existing RC fixtures: concurrent snapshot sharing, failed refresh retains complete snapshot/no false zero, numeric/zero/missing process metrics. An independent fixture run distinguishes stale data from a fresh-empty sibling and independent recovery. A real qBittorrent disconnect retained the latest row with an explicit stale error while Host and Radarr stayed up. On exact `c67db9d`, stock qBittorrent 4.6.7 and 5.3.1 distinguished a stale populated client from a fresh-empty sibling in both read APIs. Restart refreshed the stale scope independently with no client mutations. Browser/SSE and other version pairs remain open. |
| O02 | Arr catalog family | Live fixture | Existing fixtures cover Radarr prefixes and standalone paging, Lidarr shape and Readarr details. Packaged Firefox and actual Host API traversed 1,051 disposable SQLite-seeded Radarr movies, including empty oversized page numbers. With stock Radarr 7.0.3.10918 at `c67db9d`, a scope’s outage kept the old result readable while its healthy sibling synced; normal retry picked up the recovered catalog and cleared the issue. A separate live config save switched to a replacement catalog and canceled the former endpoint’s held read. The late response did not reappear and the sibling advanced independently. With stock Lidarr 3.1.6.5079, an independently monitored album no longer makes a known unmonitored artist appear monitored. A separate disposable SQLite fixture proves genuinely missing artist fallback still works without crossing instance scope. Equal-title ordering during churn and other provider cases remain open. |
| O03 | Log list, loaded window and history | Live fixture | Existing fixtures cover list/read/search and 404, plus WebUI paused and stale responses. Packaged Firefox showed newest log selection, live append pause/resume and an older pin surviving a new rotation. An exact packaged Linux replay during held maintenance reproduced the plain-text stream missing a recreated log. The fix restored the already-open legacy stream without replaying old contents; JSON rotation and search remained correct. Other OSes and stale/empty mixed-client streams remain open. |
| O04 | Operational issue lifecycle | Automated fixture | Partial (RC, Linux; independent fixture run): operational issue reporter with fake clock, two reporters and SQLite ignores stale verification after configuration revision and fresh report, then clears on newer verification. Full live issue pipeline open. |
| O05 | API/contract parity | Automated fixture | Partial (RC, Linux; independent fixture run): real Host/standalone TestServers compare shared read-only torrent overview ready-empty named shape and JSON 400/404. Not proof of general /api/auth equivalence. |
| S01 | Automatic missing vs manual search | Live fixture | Existing SearchExecutor fixtures: EmptySearch_ExplainsWhyNothingWasSubmittedAtInformation; empty/no-instance execute cases return empty. A pinned disposable Radarr returned a synthetic zero-seeder release for interactive search and rejected it. The exact Torrentarr worker automatically searched only the monitored missing movie; the real Radarr command completed with no grab or download. The indexer responder was synthetic. |
| S02 | Series scope, ordering and queue pressure | Live fixture | Existing SearchExecutor fixtures: priority and today's releases precede ordinary ordering, permanently full deadline yields without search. On stock Sonarr 4.0.20.3014 at ba53efc, a manual search filled one command slot; the packaged worker deferred the disjoint episode, then submitted exactly that one when capacity returned. Season/series overlap and broader ordering remain open. |
| S03 | Requests from Seerr/Ombi/Requestrr | Live fixture | Existing ArrSync fixtures: approved-only Ombi state filters request IDs, failed poll preserves flags, episode-level child states choose eligible episodes. New RC fixture: partial malformed response cannot overwrite confirmed request priority while a healthy sibling with identical IDs gets its new confirmed priority. Real request-service/version matrix open. An exact packaged run using real Radarr and a simulated paginated Seerr responder verified independent standard/4K approval, availability and future-release filters without submitting searches. With disposable stock Ombi 4.53.10 and Sonarr 4.0.20.3014, the old TV-lite poll could not fetch the catalog. The exact fixed worker used the full endpoint and marked only the eligible requested episode, not its available or unrequested siblings, another season, or another series. Configured Sonarr search-command scope is unchanged; the fixture sent no commands or downloads. Other provider versions remain open. |
| S04 | Upgrade and custom format policy | Live fixture | Partial (RC, Linux): real ArrMediaService selection over a disposable Radarr catalog chooses CustomFormat then Quality reasons only for eligible owning-instance movies; excludes missing, already searched, fully met, and same numeric ID on sibling. On stock Radarr 7.0.3.10918 at ba53efc, an actual format minimum rejected only the below-minimum release score; the exact worker searched only the existing below-minimum movie. Sonarr policy parity and actual media replacement remain open. |
| S05 | Accepted, declined and uncertain search | Live fixture | Existing SearchExecutor fixtures distinguish accepted/rejected log outcomes; accepted search with progress-write failure is not acknowledged. Transport restart with exhausted budget remains open. A real Radarr reply lost after a completed search originally caused two commands. The fixed worker reconciled the one command with matching receipt and movie, persisted its ID, and did not resend. A second packaged check also withheld command inventory and restarted the Host; afterward the worker reconciled the persisted marker without submitting again. If Radarr history cannot prove what happened, the automatic search stays held and the operator should verify Radarr before manually searching; there is no automatic expiration. A held movie does not block unrelated candidates or change its temporary quality profile during reconciliation. An uncertain first submission stops its current pass because a capacity snapshot cannot prove Radarr will not enqueue it afterward. The next pass checks capacity again, reconciles the original search, and can continue for unrelated movies. |
| T01 | Discovery and association | Automated fixture | Existing TorrentProcessor fixture: import eligibility requires an verified Arr association; QbitOverviewBuilder fixture checks effective subcategory override. Worker route changes across two actual clients open. |
| T02 | Downloading vs stalled/failed | Automated fixture | Existing TorrentProcessor fixture: availability trigger requires reported low availability and speed; dependency applies Arr vs qBit category precedence, and grace allows blocklist only at specified stage. Real qBit state/version matrix open. |
| T03 | Filtering and file validation | Live fixture | Existing matcher/processor fixtures cover extension case-insensitivity, name/folder regex, and all-files-excluded staying pending when HnR blocks removal. Executed RC Linux with real ffprobe 7.1.6: generated one-second PCM WAV metadata is parsed; separate corrupt file classified media-rejected. Other codecs/platforms remain open. |
| T04 | Completed download and instant/manual import | Live fixture | Packaged Linux worker triggered actual Radarr 7.0.3.10918 import from pinned qBittorrent v5.3.1 after fixing equivalent download-ID casing. Radarr recorded a byte-identical hardlink; the source and qBittorrent record were retained. Stock manual copy passed separately. Arr UI and import concurrency remain open. |
| T05 | Parking, retry, blocklist and re-search | Automated fixture | Existing Reaudit fixture keeps confirmed blocklist rows and holds uncertain responses; pending import rescue blocks native removal even with rule disabled. With disposable SQLite and simulated Sonarr HTTP, the first accepted queue row was not repeated after the second was rejected; only the second was retried, then one replacement search was submitted. No torrent-client removal or automatic Arr redownload was requested. Stock API behavior and broader restart cases remain open. |
| T06 | Cross-seeded and shared content | Live fixture | Two stock qBittorrent 5.3.1 clients with distinct hashes and one shared Linux file: deleting one eligible record preserved the sibling record and original file. A separate unshared payload was staged, fresh tracker evidence became unavailable, and rollback restored the original inode and bytes without sending a removal request. A genuine second reference appearing after staging exposed a stale file-reference check. On the fixed rerun the Host refreshed mapped file references, sent no removal, restored the original inode and kept both records. Cross-OS mounts remain separate. |
| P01 | Tracker scope and precedence | Automated fixture | Existing Core fixture checks client/category/Arr rule order and exact backup; scope matching distinguishes former alias host from configured host. Coverage fixtures: authenticated Host API then TOML reload maintain migrated scope and explicit limits; MSW-backed editor verifies sparse round-trip and unaffected sibling scope. |
| P02 | Time/ratio/deadline protection | Automated fixture | Existing parameterized SharedHnrDecision_RespectsModesAndPartialThresholds checks threshold/mode eligibility against ratio, progress and synthetic observed time. Combined real tracker accounting/clock shifts open. |
| P03 | Tracker recovery, tags and limits | Automated fixture | Existing TrackerRecovery fixtures: exclusion/budget/capability prevent requests, rejected/uncertain operations retain cooldown, and a later manual pause does not retain previous attributed resume. Real reconnect/tag state open. |
| P04 | Free-space low, adequate, or unknown | Live fixture | Partial (RC, Linux): durable unresolved action reserves shared capacity until new incarnation is identified; only eligible mock sibling resumes. Two stock qBittorrent clients on one disposable mount verified reachable-only allocation and reconnect behavior. Other mount and capability variants remain open. A paused candidate withheld before admission no longer takes the reservation needed by another client; unresolved dispatch and urgent protection remain conservatively counted. |
| P05 | Resuming and mutation attribution | Live fixture | Partial (RC, Linux): journal stays uncertain after retirement/lost reply; no second dispatch. A pinned two-client fixture verified worker-attributed resume across worker death without replay or inheriting a newer same-hash incarnation. Other pause/worker variants remain open. |
| P06 | Removal without recycle vs with recycle | Live fixture | Partial (RC, Linux): interrupted journal survives coordinator restart and mapped shared source remains intact; zero native content deletion requests. Other interruption points open. |
| M00 | Manual/automatic lifecycle | Live fixture | Automated coverage verifies single-use plans and revision invalidation. In a packaged Linux fixture, a held fresh tracker read still allowed preview. The same plan was rejected on duplicate apply; an overlapping distinct plan did not mutate the same torrent. Cancellation sent no writes and created no attribution rows. Other modes and clocks remain open. |
| M01 | Orphan scan | Live fixture | Existing disposable tests: symlink directories are not followed; fresh file-reference checks at apply blocks deletion and zero budget avoids enumeration. On exact ba53efc, a read-only remount, unmount and permission loss after preview did not mutate files. A separate stale preview deleted a replacement on a different disposable bind source at the same path. The fix requires the reviewed Linux native identity and skipped the replacement without a write; a fresh preview on the correct mount worked. Other OSes and an external swap after the final check are not covered. |
| M02 | Hardlink audit | Automated fixture | Existing disposable tests: only Torrentarr-applied hardlink tags clear with complete coverage, and apply rescans coverage within shared limit. Filesystem/OS matrix open. |
| M03 | Unregistered cleanup | Automated fixture | Existing fixture: registration confirmation restarts after gap or tracker/torrent identity change; rejected/missing facts before grace do not prove removal eligibility. Real tracker responses open. |
| M04 | Category reconcile | Automated fixture | Existing fixture: category reconciliation uses tracker assignment in preview and apply. Real destination path changes/move interleave open. |
| M05 | Automatic management | Live fixture | Partial (RC, Linux): coordinator Preview/Apply explicitly shows blocked unsupported client with zero commands; supported client runs once and re-preview of observed managed state proposes no duplicate. A packaged Host verified real qBittorrent placement, lost reply and restart/re-add for a disposable fixture. Deliberate cross-filesystem moves remain open. |
| M06 | Private tagging | Automated fixture | Partial (RC, Linux): coordinator diagnoses unknown privacy and only adds tag to known private untagged torrent; existing tag and public row left alone. Real client capability/version and privacy transitions open. |
| M07 | Tracker-error tagging | Live fixture | Partial (RC, Linux): confirmed failed tracker gets tag; after healthy evidence, coordinator removes its persisted Torrentarr-applied tag only, never manual tag. External tracker reconnect/mixed status timing open. In packaged Linux maintenance, zero writes occurred on a tracker transport failure or cancellation, and a later healthy run cleared only the tag whose application receipt matched the current torrent identity. |
| M08 | Paused repair | Automated fixture | Existing fixtures: budget exhaustion skips inventory, completed repair releases claim and healthy reset permits later repair. Real stopped/manual client states open. |
| M09 | Recycle retention | Automated fixture | Existing fixture: retention age uses commit time, detected changed bytes require fresh preview, partial purge counts actual files. Interrupted journal survives coordinator restart in batch 2. |
| M10 | Error recovery | Automated fixture | Existing fixtures: disabled/exhausted attempts do not create unbounded rechecks; recovery requires confirmed completion and continuous failure. Crash points with live client open. |
| M11 | Parallel runs and cancellation | Live fixture | Packaged Linux with a held tracker read verified independent preview, duplicate-plan rejection, competing-action exclusion and cancellation without client writes; a controlled transport failure blocked the action, and a later healthy run succeeded. The qBittorrent protocol fixture was synthetic. More worker/client combinations remain open. |
| B01 | SQLite startup/migrations and health | Live fixture | Automated SQLite migration and backup tests cover ordinary startup. In the exact packaged Linux test, interruption before the SQLite writer acquired its lock left a valid original database; after restart the expected schema repair completed and remained idempotent. Mid-DDL/power loss and other OSes remain unverified. |
| B02 | Backup and restore | Live fixture | Partial (RC, Linux): reserved paths keep source intact; previous backup reopens independently, passes integrity check and retains sentinel. Packaged Linux Host took an online backup and reopened a separate restored DB to observe a newer stopped torrent incarnation after restart. Other OSes, permissions and interruption during backup or restore remain open. |
| B03 | Operation ledger and rollback | Live fixture | Linux tmpfs and stock qBittorrent fixtures verified restored bytes/inodes, no fallback deletion and protection for a newer incarnation across a real crash. Separately, a genuine older Torrentarr binary reopened the previous SQLite backup and config after restoring them in place. Not a complete crash/OS matrix. |
| B04 | Schedules and status projection | Live fixture | Existing RC #628 assertions bound next-run calculation for sparse Gregorian cron; maintenance fixtures persist manual/automatic mode. Real overnight scheduler/restart/clock matrix open. |
| B05 | CI, artifacts and observability | Automated fixture | Existing pre-commit workflow fixtures pin formatters and preserve multiline failure evidence without exposing secrets. Both runtime JSON serializers omit internal maintenance identity fields; the checked schema matches, and pinned qBitrr parity passed across 83 paths and 85 operations. RC CI is distinct from native packaging certification. |

## Combined priority cases

| Case | Scenario | Evidence / remaining work |
| --- | --- | --- |
| P0-1 | A pending command + new config revision + retired client; check revision changes both before and after admission. | Verified for the Linux worker-attributed resume: actual configuration retirement before admission prevented the obsolete request, and retirement after admission with a lost reply and worker death settled the same operation on reconnect without replay. Rename churn and other mutation classes remain open. A real child and file-backed SQLite test also verified deferred receipt recovery after the first bounded database retry exhausted, without delaying restart or mutating another process’s receipt. A temporary pause keeps the confirmed exit for later recovery; actual Host shutdown cancels it. |
| P0-2 | Two worker processes + two clients + shared disk + lost reply + same hash re-added. | Partial (RC, Linux): two live clients on one mount, two independent workers, one worker crash during a Host-admitted write, lost response, and same-hash replacement all ran together. The targeted placement recovered without changing the sibling. Separate real-client tests verified reachable-only commitment, reallocation on reconnect, manual resume through an enabled monitor, and ignored-tag protection. A combined real two-worker/two-client run passed a worker-attributed resume crash on a shared mount. The replacement settled the receipt, the sibling PID and torrent identity stayed unchanged, and a same-hash replacement was not resumed. |
| P0-3 | Recycle with mapped shared content; cancel, restart, and change file references at each meaningful step. | Partial (RC, Linux): coordinator restart preserves stale preparing/needs-recovery entry, fresh shared-file reference keeps source bytes, and restarted service never requests native content deletion. Private tmpfs rollback restored the original hardlink after a simulated lost reply. In a distinct Linux integration fixture, SQLite and simulated tracker observations at the fulfillment deadline verified protection through tracker failure, exact recovery after 60 healthy seconds, and immediate protection when tracker evidence failed again. The fixture did not contact a tracker or remove torrents. Other interruption points/processes, real tracker accounting and live removal remain open. A private tmpfs also verified retained hardlinks and a reopened recovery journal after simulated rejection and lost reply. Fresh tracker evidence blocked removal; no native file delete was issued. A packaged Linux Host was separately killed after the real file move and durable journal write but before a stock qBittorrent request was forwarded. The replacement left the staged file, shared inode and torrent record intact without resending or purge. A second packaged run let qBittorrent accept removal of only the selected record before withholding its reply and killing Host. A newer same-hash replacement stayed untouched, the old command was superseded, and the staged file and sibling inode remained protected. The ledger reports recovery required and has no in-app closure for manual recovery. A separate run detected a new verified reference after staging, rolled back the inode/bytes, and withheld both deletion and an automatic resume on incomplete or changed global file references. |
| P0-4 | Backup to separate normal destinations and rejected reserved/aliased paths across Windows/Linux/macOS; restart and restore into a disposable app. | Partial (RC, Linux): reserved/aliased source rejection, integrity check on the good copy, and a packaged Host that restarted from a separately restored online backup. Exact Windows/macOS CI passed the native SQLite backup, reopen, integrity and sentinel tests; macOS also exercised a temporary parent-directory symlink for companion-path refusal. The packaged Linux smoke independently backed up a live source Host, then started a fresh Host whose API returned the restored sentinel and verified integrity in each copy. Packaged Windows/macOS restore, Windows reparse points, macOS filename-case aliases and interrupted backup/restore remain open. A same-name Linux backup from a searchable but non-listable directory also succeeded as an ordinary user without weakening alias detection. |
| P0-5 | Migration from compatible legacy config, explicit private rules, multiple scopes, ambiguous references, and rollback. | Verified for the scoped Linux fixture: real browser/API preserved all interleaved tracker rows and inherited fields; physical backup rollback and re-migration passed. Exact/case-only ambiguous Arr processing routes fail before disk writes or integration mutations. On exact ba53efc, a second Linux Host was refused while migration was in progress; stopping the first after TOML publication but before the blocked SQLite write did not corrupt data, and restart completed migration. An old binary later reopened the previous config and backup. Power loss, mid-DDL and other platform rollback paths remain open. |
| P1-6 | Actual qBit and supported Arr versions, Host vs standalone, role modes and proxy/OIDC, including disconnects and partial data. | Partial (RC, Linux): qBittorrent, Radarr, Sonarr and Lidarr stock reads; packaged standalone parity for selected authenticated routes; actual worker-triggered Radarr hardlink import; and positive loopback HTTPS OIDC. Other versions, role and browser-cookie variants, providers and combined network failures remain open. |
| P1-7 | Large catalog/datasets + long-running maintenance + rotations + sparse schedule + worker restart. | Verified in one packaged Linux run: while maintenance was held, the log rolled and remained readable, the worker was replaced and completed a successful read, and a 1,051-item catalog still paged without duplicates. Leap-day Monday projection stayed 2044-02-29T00:00:00Z; only one dummy placement and no Arr writes. A second combined packaged run deleted and recreated a shorter streamed log while maintenance and catalog work stayed active; the fixed legacy stream resumed, JSON signalled rotation, and search recovered. External sync, mixed-client stale/empty and other clock boundaries remain open. |
| P1-8 | Live client side effects lost/rejected, real hardlinks and mounted volumes, cross-seed references and path aliases across OSes. | Partial (RC, Linux): separately verified live qBittorrent placement with lost reply and same-inode rollback on a private tmpfs with a simulated lost removal reply. Two stock qBittorrent clients with different hashes shared one mapped file; record-only removal left the sibling and shared bytes alone. A separate staged file was restored on tracker transport loss with no removal request. The scoped Linux stock rerun also verified that a new mapped reference after staging caused Torrentarr to restore the original inode, keep both records and send no removal request (T06/P0-3). Other reference-admission timing windows, broader Windows/macOS mounted-storage combinations and a live tracker clearance transition were not verified by those fixtures. |
| P2-9 | Release packaging, upgrades and restore from supported versions; Windows/macOS/Linux plus Docker/arm64 where shipped. | Linux x64 artifact replacement and rollback passed with disposable state. Platform builds are tracked in PR CI; native install and restore are separate evidence and not implied by build success. |

## Category placement: command accepted versus files moved

In a disposable Linux fixture with qBittorrent 5.3.1, the client accepted the
category change but could not move the generated file to a read-only mount.
The reported category and save path changed; the file remained at its original
location. A transport acknowledgment or an empty follow-up preview is not proof
that the move finished.

After correcting the destination, the client did not retry the move on its own
during the check. Explicitly using **Set Location** on that one disposable
torrent moved it to the writable destination with identical bytes and the same
inode. The ignored torrent and its file were unchanged. This check did not
exercise an interrupted move, an automatic retry, or a live torrent.

In a separate network-isolated Linux test with stock qBittorrent 5.3.1, the
client was killed while it was copying a generated file across filesystems.
The source and control files survived with unchanged checksums. The destination
held an incomplete file of the expected size. A direct retry reported 100%
without replacing the incomplete bytes; a forced recheck dropped progress to
0%. Keeping the original, separating the partial file, restoring the verified
bytes, restarting the client and forcing another recheck returned it to 100%.
Both torrent records remained and no peers or uploads were involved. This test
used the stock client's **Set Location** API, not an interrupted Torrentarr
request.

## Unix updater interruption

At `71e8270`, a disposable Linux x64 fixture stopped the production Unix
updater after it replaced the Worker and before it replaced the Host. The next
launch path contained an old Host and a new Worker. Both backups were intact.
Without the interruption, both new files were installed and staging was
removed. The fixture used marker files and did not publish or install a release.
With the Unix journal in place, an isolated updater child was killed at the
same rename boundary. A normal new invocation of the old Host restored the
old Worker before starting application services; another launch was
idempotent. Guard tests exercise both outcome pairs and reject changed paths,
missing backups, and unknown binary contents. This verifies supervised
process restart, not concurrent Host launches sharing the installation or
physical power loss.

## Repeat the deterministic checks

Run from the repository root with the prerequisites in [Testing](testing.md). The new assertions reuse [test projects](https://github.com/Feramance/Torrentarr/tree/e07f6bbadf9c2ada8b12a5a9073f3b96afbbb482/tests), disposable SQLite and files, and fake external responses. Filters include pre-existing assertions.

```bash
dotnet test tests/Torrentarr.Core.Tests --filter 'FullyQualifiedName~TrackerScopeTests|FullyQualifiedName~TrackerProtectionTests|FullyQualifiedName~MaintenanceCompatibilityTests'
dotnet test tests/Torrentarr.Host.Tests --filter 'FullyQualifiedName~ConfigEndpointTests'
dotnet test tests/Torrentarr.Infrastructure.Tests --filter 'FullyQualifiedName~MaintenanceSafetyTests|FullyQualifiedName~FreeSpaceReviewTests|FullyQualifiedName~AutomationLoggingTests'
dotnet test tests/Torrentarr.Infrastructure.Tests --filter 'FullyQualifiedName~DatabaseHealthServiceTests|FullyQualifiedName~SafeDeletionRecordsAuthorizationBeforeSendingTheClientRequest|FullyQualifiedName~ReloadRejectedBeforeDispatchReleasesRoutinePauseClaim|FullyQualifiedName~ReloadKeepsAdmittedChildRequestButDisallowsAnotherMutation'
dotnet test tests/Torrentarr.Infrastructure.Tests --filter 'FullyQualifiedName~ArrSyncServiceTests|FullyQualifiedName~MediaValidationServiceTests'
(cd webui && npm ci && npx vitest run src/__tests__/pages/ConfigView.test.tsx)
```

| Evidence run | Result | Boundary |
| --- | --- | --- |
| Linux admission, backup and reopened SQLite/recycle priority subset | 32 passed | Local SQLite and mock clients, not independent processes on deployed systems. |
| Linux maintenance and free-space affected families | 381 passed | Before the additional tagging and upgrade cases. |
| Linux tracker Core, authenticated Host config and WebUI config | 70, 39 and 63 passed | Host TestServer persists and reloads TOML. Editor uses stub HTTP, including a rejected edit; no browser-to-Host integration. |
| Linux maintenance and Arr selection affected families | 317 passed | Four Preview/Apply cases and one Radarr catalog selection case, with captured executor instead of a real Arr queue. |
| Linux request poll and media validation | 40 passed, none skipped | Independent mock request scopes. Real local ffprobe 7.1.6 reads generated PCM metadata and rejects a separate corrupt file. |
| Independent Linux fixture runs | 51 UpdateService and 5 statistics tests; later companion validation 89 Host and 14 Infrastructure tests | HTTP staging failure, stale vs empty distinction, late issue reporting and TestServer parity. Counts overlap; do not sum them as unique coverage. |
| Native Linux packaged Host with fake Arr | Three fresh runs passed | Host health, served index and hashed asset, parsed OpenAPI, and real worker PID replacement and successful search after a blocked synthetic Arr catalog request. Restart closed the held connection, shutdown reaped the worker. qBit disabled; fake Arr accepted no mutations; not alternate standalone or a real service pair. |
| Native Linux packaged Host in isolated Firefox | One manual smoke passed | Actual browser navigated the served UI and rendered Processes against fake Arr. Loopback-only namespace; not a checked-in browser test and no real qBit/Arr. |

See the [build workflow](https://github.com/Feramance/Torrentarr/blob/e07f6bbadf9c2ada8b12a5a9073f3b96afbbb482/.github/workflows/build.yml) for the non-live test matrix and Docker smoke. Check each job at its exact revision before claiming OS coverage for the new tests. The Linux runs above do not establish native or CI results on Windows and macOS. The actual ffprobe test needs its executable on PATH and POSIX symlink support; a skip is not a pass.

For packaged process checks, use [Host smoke](https://github.com/Feramance/Torrentarr/blob/e07f6bbadf9c2ada8b12a5a9073f3b96afbbb482/scripts/smoke-standalone.sh) with its [synthetic Arr service](https://github.com/Feramance/Torrentarr/blob/e07f6bbadf9c2ada8b12a5a9073f3b96afbbb482/scripts/smoke-arr.mjs), and see [Docker permissions smoke](https://github.com/Feramance/Torrentarr/blob/e07f6bbadf9c2ada8b12a5a9073f3b96afbbb482/scripts/smoke-docker-permissions.sh). The enhanced blocked catalog and replacement-worker proof was Bash/Linux only. Existing smoke does not establish a real qBit/Arr-version matrix or separate standalone binary packaging.

With disposable published Host and Worker executables, rerun the process smoke as `bash scripts/smoke-standalone.sh <host> <unused-port> <worker>`. The Docker permissions smoke uses a local Docker daemon and disposable volumes: `bash scripts/smoke-docker-permissions.sh`. See [Release Process](release-process.md) for packaged artifacts.

## Disposable real-service evidence

Linux x64 with local Docker 29.10.1; live tests ran against coverage revision
`01243697570198be07901fc5d67078148cdf9a9b`. The self-contained Host and Worker
were built from RC `e07f6bb`; the coverage revision does not change application
source. Each daemon ran in a new labeled container on an internal host-private
bridge. Nothing was published to host ports. No production config, mounts,
trackers or files were used.

| Real fixture | Version observed from API | LinuxServer manifest digest |
| --- | --- | --- |
| qBittorrent | 5.3.1 | `sha256:28815c59056685ecaa8a5daa56c632912093f834268f29763bb51c48600167fc` |
| Radarr | 7.0.3.10918 | `sha256:07d984c203ea7f124d7382cf8155b3a84737f2d7877447259c9d20b69702d994` |
| Sonarr | 4.0.20.3014 | `sha256:b1741c12b620ed9345bafd5b0266c28ac8c44b46a3ee8548ab0f15c501d54156` |
| Lidarr | 3.1.6.5079 | `sha256:d5d36bde027db0f0a220998405133b91f2e0bb72126a581677457c05a251d6e4` |

- **N01/N02: 12 existing live tests passed, zero skips.** qBittorrent login,
    version, inventory, categories and tags; all three Arr system versions
    and catalog reads; Radarr quality profiles. These are connector/read cases,
    not import, search submission, account/tracker, or real request-provider coverage.
- **D02/O01/P05:** The packaged Host saw a private, stopped dummy torrent on
    real qBittorrent. The real Radarr worker completed its empty-catalog loop
    without triggering a search. After the disposable qBittorrent stopped, the
    overview kept its last row and returned an observation error; Host health
    and the Radarr API still answered.
- **D03/B02/B03 boundary:** A packaged online backup passed `PRAGMA quick_check`
    and preserved a fixture marker. Removing only the dummy torrent record
    without its data and adding the same hash again produced a newer
    `added_on`. After starting the Host on a copy of the backup, its overview
    showed the newer stopped incarnation, not the old one. This proves
    restart/restore and real identity observation, **not** rejection of an old
    persisted command, uncertain real writes, or simultaneous workers on a
    shared download mount.

### Repeat with disposable inputs

Use the approved image digests above and a new scratch config with only
fixture endpoints. The private IPv4 addresses can be queried with
`docker inspect --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$owned_name"`.
A Linux host must be able to reach its internal Docker bridge. Allocate a
random localhost port for the Host itself. The qBittorrent temporary password
and Arr API keys belong to these fresh fixtures: read them into a mode-0600
scratch config, never print them, and remove that config after the run. Do
not use your normal app configuration to run the Live filter.

```bash
docker network create --internal --label "torrentarr.fixture=$run_id" "$test_network"
docker pull "lscr.io/linuxserver/$service@$digest"
docker run -d --rm --pull never --name "$owned_name" --network "$test_network" \
  --label "torrentarr.fixture=$run_id" --memory 512m --cpus .8 --pids-limit 150 \
  --security-opt no-new-privileges -e PUID=1000 -e PGID=1000 -e TZ=UTC \
  "lscr.io/linuxserver/$service@$digest"
TORRENTARR_CONFIG="$fixture_config" dotnet test tests/Torrentarr.Infrastructure.Tests/ \
  -c Release --filter 'Category=Live' --logger trx
```

Use the published Host with `TORRENTARR_CONFIG` and `TORRENTARR_WORKER_PATH`
pointing at the scratch config and packaged Worker. Keep updates off and
use a stopped synthetic torrent with no external tracker. Check the
`/web/qbit/overview/torrents` response before and after the disposable client
stops, not a production client. For restore, keep the Host running while
taking its backup, then verify the backup with SQLite and put a verified
copy into a **different disposable config directory**. Start the new Host
only after the old one has stopped.

```bash
TORRENTARR_CONFIG="$fixture_config" "$published_host" --backup-database "$scratch/backup.db"
```

Stop the scratch Host and remove only the explicitly named fixtures
(`docker rm -f -v "$owned_name"` for each one and
`docker network rm "$test_network"`). The executed run verified zero containers
and networks remaining for its label; the pinned public images may remain cached.

### B02: packaged mid-copy interruption diagnostic

On a native test runner, point at the self-contained Host built for that OS
and architecture. This opt-in diagnostic creates its own SQLite database and
starts and terminates only its disposable backup process.

```bash
TORRENTARR_PACKAGED_HOST="$published_host" TORRENTARR_RUN_BACKUP_INTERRUPT_DIAGNOSTIC=1 \
  dotnet test tests/Torrentarr.Infrastructure.Tests/ -c Release \
  --filter 'FullyQualifiedName~PackagedHostBackupPreservesSourceAndPreviousSnapshotAfterMidCopyKill'
```

```powershell
$env:TORRENTARR_PACKAGED_HOST = $publishedHostExe
$env:TORRENTARR_RUN_BACKUP_INTERRUPT_DIAGNOSTIC = '1'
dotnet test tests/Torrentarr.Infrastructure.Tests/ -c Release --filter 'FullyQualifiedName~PackagedHostBackupPreservesSourceAndPreviousSnapshotAfterMidCopyKill'
```

Only a nonempty incomplete stage that remains after the kill proves the
interruption. A missed window reports **skipped** after checking the source and
the intact snapshot, not passed or a product failure. An invalid snapshot or
changed source fails the diagnostic. A passing run also retries against the
same destination with the abandoned stage still present and verifies the new
snapshot. Fixture data and stages are removed afterward. This does not model
power loss and is not required CI.

## Completion checklist

### Additional Linux fixture checks

- **Packaged Host and real qBittorrent 5.3.1:** Manually previewed and applied
  automatic management for a trackerless dummy torrent in a disposable bind
  mount. A loopback fixture forwarded the first placement request and read
  the upstream success, but closed the downstream connection without
  returning the reply. The receipt was `dispatching` during the request
  and became `uncertain`. The app made three further HTTP attempts while
  the fixture was offline; it forwarded none of them. This is not an
  exactly-once transport guarantee. The Host stopped, the fixture replaced
  only the torrent record at the same hash with a newer `added_on`, and a
  restarted Host forwarded one fresh placement command. The dummy file
  bytes were unchanged. A second Host using the same data directory was
  refused; the fixture did not bypass that file-reference guard.
  Cleanup confirmed no run-labeled containers or networks remained; the
  temporary scratch config, credentials, data, and logs were removed.
  Repeated after replaying onto `82ef799` using the rebuilt Linux artifacts
  from this verification branch: one initial forward, three dropped retries,
  persisted uncertainty, one fresh placement after same-hash replacement,
  and unchanged media.
- **Two real clients on one mount (P0-2, partial):** Extended the lost-reply
  case to two separate qBittorrent 5.3.1 containers sharing the same
  disposable media directory and initially reporting the same hash.
  The Host independently showed the newer target incarnation and the
  original sibling incarnation after restart. Only the target accepted
  the recovery placement; the sibling retained its initial identity,
  category, placement setting and normal tracker-policy tag, and was
  stopped at validation. The shared payload was byte-identical.
  This was a Host-dispatched command; worker dispatch and shared-space
  pressure were not exercised in this run.
  A second run added two separate Torrentarr workers, each completing
  both a search pass against a loopback Arr stub and a read against the
  actual clients. While the target Host command was admitted and its
  response was held, the fixture killed a verified child worker. Host
  replaced that worker and the other worker kept its PID. The discarded
  reply left a persisted uncertain receipt; after Host restart and
  same-hash re-add, exactly one new target placement ran. Both replacement
  workers observed the clients, the sibling retained its original
  incarnation and did not receive the placement, and media bytes stayed
  unchanged. The killed worker did not own the write, and the filesystem
  was not under low-space pressure.
- **Previous behavior, before the reachability and manual-pause changes (P04/P05):**
  Two qBittorrent containers shared a disposable mount and both reported
  the same incomplete hash. Raising the sibling's configured reserve above
  the measured free bytes paused the active target and recorded pause
  pause attribution without claiming the manually stopped sibling. The fixture
  lowered the reserve while the sibling API path returned 503. Actual
  storage stats reported unavailable inventory and the target remained
  stopped with its marker. After inventory returned, only the target
  resumed, its marker cleared, and the sibling and dummy files stayed
  unchanged. The fixture varied the reserve, not actual disk occupancy. This
  recorded the old behavior; it is not the expected result for the new policy.
- **Reachable-only commitment and manual resumes (P04/P05):** The rebuilt
  Host applied the higher configured reserve to both disposable clients on
  one mount. After the reserve fell, the reachable client resumed while
  the sibling's inventory returned 503. Committed bytes decreased when the
  sibling became unreachable and increased again after reconnection; the
  configured reserve stayed in effect. An untagged manual pause resumed
  when eligible, while an ignored torrent stayed paused. Disabling the
  target monitor preserved an otherwise eligible manual pause; re-enabling
  it resumed the torrent. The fixture changed reserves rather than filling
  the filesystem, and cleanup removed both disposable clients and their network.
- **Full and read-only Linux backup destination (P0-4):** The actual Host CLI
  first backed up a disposable SQLite database, then refused a second backup
  to a private 1 MiB tmpfs (SQLite Error 13) and to the same mount made
  read-only. Source and previous-backup hashes were unchanged, no temporary
  file remained, and the previous backup returned `quick_check=ok` and its
  original marker. Run `bash scripts/smoke-backup-linux.sh <built Host executable>`
  on a Linux host with user namespaces and sqlite3. This does not replace
  alias and permission checks on macOS and Windows.
  The Linux run exposed a path-safety defect: a second bind mount of the
  source directory let a destination refer to the live database again.
  The backup service now compares directory filesystem identity when a
  destination uses a reserved name. The same fixture verifies rejection
  for the source and all three SQLite companion names through a private
  bind mount without touching or creating any files there. A separate
  mount with the same database filename still works.
  A separate live Linux Host run then took an online backup from an active
  disposable instance. The original advanced its marker to 99; a new Host
  starting from the backup was healthy, returned `quick_check=ok`, and
  retained 42 while the original still held 99.
- **Abrupt worker exit with a healthy sibling (D05):** A Linux Host ran
  two actual worker processes against separate loopback Arr stubs. The
  first stub held a read open; the second worker completed a search pass.
  The fixture verified both child executables and their parent before
  killing only the first worker. The held connection closed, the
  supervisor launched a replacement that completed a search pass, and
  the sibling kept its PID while Host health stayed green. Shutdown reaped
  both verified children. This tests supervisor recovery, not an admitted
  write, shared torrent storage, or a real qBittorrent/Arr pair.
- **Worker-dispatched command survives a lost reply and process death (D05/P0-1):**
  The disposable Linux worker sent one routine resume to qBittorrent 5.3.1,
  which accepted it before the worker was killed. Before the fix, the
  replacement observed the active download but the receipt stayed
  `dispatching`. The Host now changes only the exited child's dispatching
  receipts to uncertain; it does not mark them successful. A fresh
  observation by the replacement settled this resume without sending it
  again. No removal or payload change occurred. In a separate run, saving
  client disablement through the actual Config API while the reply was
  held succeeded. The replacement did not repeat the command. Restoring
  the client let fresh evidence settle the original receipt. Tests keep
  other workers' live receipts and unknown removal outcomes protected.
  Client retirement before admission and a Host crash remain separate.
  A third run used two actual qBittorrent clients on one mount and two
  real workers. The other worker kept its PID and its ignored torrent
  stayed stopped. Removing only the first test client record and re-adding
  the same hash gave a new observed identity; it remained stopped without
  another resume attempt. The unrelated fixture file was unchanged.
- **Mounted rollback:** The maintenance fixture lost a record-removal reply
  while the local file was staged out and a real sibling hardlink was
  readable. On a private Linux tmpfs, rollback restored the original
  link; a write through the sibling was visible at the original path.
  No file-deleting request or resume was sent. The transport was simulated.
  The hardlink fixture now has a Windows creation path alongside macOS
  and Linux, but the new Windows path has not run on NTFS.
- **Native Linux x64 release install, candidate replacement, and rollback (P2-9):**
  Verified the published [v7.1.0-1 Host and Worker](https://github.com/Feramance/Torrentarr/releases/tag/v7.1.0-1)
  against GitHub's SHA-256 digests, then started both with fresh state. Built the
  verification branch's Host and Worker with the repository's self-contained
  publish settings. The released pair created a backup; the candidate pair
  reopened the same state and changed the fixture marker. The released pair
  then started from the earlier backup in a separate directory. Each phase
  reached Host health, served the WebUI, and finished a search-worker pass
  against a loopback Arr stub; each heartbeat PID was checked against the
  expected Worker executable. Restored state passed `quick_check` and retained
  its earlier marker; candidate state was not overwritten. This exercises
  local binary replacement and backup rollback, not auto-update, a schema
  migration, native Windows/macOS, or shipped Docker/arm64 variants.
- **Firefox and packaged Logs:** A Linux manual run selected the newest
  fixture log, showed off/on append behavior, and kept an older selected
  log pinned after a new rotation. This does not cover production logs
  or other browsers.
- **Firefox and packaged Radarr pagination:** With 1,051 disposable SQLite
  rows and no Arr server, the Host API returned 1,000 then 51 unique movies.
  Very large page numbers returned an empty page with the correct total.
  The actual browser grid showed 48 rows per page and traversed 22 pages,
  past its eight-page cache, before disabling Next at the last movie.
- **Offline stock Radarr manual import:** Pinned Radarr 7.0.3.10918
  (scratch schema migration 243) ran in a network-disabled container.
  The fresh disposable database had a synthetic reference and root seeded while
  Radarr was stopped. Authenticated `/api/v3/manualimport` recognized a
  generated two-second 720p source. A `ManualImport` copy command completed,
  and `/api/v3/moviefile` recorded the destination. The source remained,
  and the destination was byte-identical. Temporary scratch and the container
  were removed. This did not test Add Movie, Torrentarr-triggered import,
  qBittorrent, search, hardlinks or concurrency.
- **Caddy and Keycloak with packaged Host:** A Linux loopback-only run used
  the RC's unchanged authentication code. Caddy terminated HTTPS, Keycloak
  advertised its issuer and signing keys, and real provider-issued PAR led
  to a dummy IdP login with S256 PKCE. The exact HTTPS form-post callback
  established a Secure session on Host; protected session and config reads
  succeeded. This used an HTTP client rather than a physical browser, and
  did not test SameSite, hostile inputs, or external infrastructure. Trust
  was confined to the fixture; system trust was unchanged.
- **Firefox and packaged tracker settings:** A tracker supplied by the actual
  Host as `Uri` initially showed an empty announcement field. With the fix,
  the existing URL appeared, an invalid save returned HTTP 400 without
  changing the TOML or closing the dialog, a valid HTTP 200 save persisted
  the edited URL, and the card still showed the new URL after reload.

- [x] Inventory all 53 scenario IDs and nine combined priorities; identify executed, existing-but-inspected, and missing assertions. This is coverage accounting, not 100% verification.
- [x] P0-1 (Linux, worker-attributed resume): actual configuration retirement before admission sent no obsolete command; after admission, the receipt settled on replacement without replay.
- [x] P0-2 (Linux, pinned qBittorrent): two real workers and two real clients shared a disposable mount. The worker-attributed resume was accepted before the worker died; its replacement confirmed the receipt without replay, the sibling stayed stopped with its own identity, and a re-added same-hash torrent did not inherit the prior action. Shared reserve and unavailable inventory passed separately without filling the disk.
- [ ] P0-3: exercise each material interruption window with mapped shared data and restart the actual process; verify on-disk journal, fresh reference enumeration, rollback and no native-delete fallback. Preparing/needs-recovery and shared-file protections passed in disposable coordinator fixtures.
- [ ] P0-4: repeat whole-app restore and alias/reserved-path checks on Windows and macOS. Linux live restore, source companion guards, and full/read-only destination checks passed.
- [x] P0-5 (Linux, scoped migration): packaged browser and API preserved interleaved tracker rows, rejected ambiguous processing routes, and passed physical backup rollback and re-migration. Other interruption and artifact cases are separate.
- [ ] P1-6: provision disposable qBit/Arr version pairs, separate Host and standalone, proxy/TLS and mock IdP, then add failures including disconnects and partial data. In-process Host/standalone shared routes and fixture failures do not qualify.
- [x] P1-7 (Linux, packaged): a 1,051-item catalog, held maintenance, actual log rotation, sparse schedule, and forced worker replacement passed in one disposable run. External sync and broader observability remain separate.
- [ ] P1-8: inject rejected and lost responses against disposable clients; verify real hardlinks and mounted volumes with cross-seed references and OS-specific paths. Do not equate SQLite/mocks and local temp directories with a mount/deployment test.
- [ ] P2-9: record GitHub CI platform build results at the PR head. Native installation, upgrade and restore beyond the listed Linux evidence are not inferred from passing builds.

The consolidated local Linux non-live backend run passed 3,326 tests (563 Core, 525 Host, 2,238 Infrastructure), with no failures or skips. This is a regression-suite result, not a claim that every deployment in this map was executed.

Existing CI can run Node/Vitest, Python contract/tool tests, .NET non-live tests on its host platform matrix, packaged/stub process smoke and configured Docker build/smoke. The new installed-ffprobe test runs only if the executable is on PATH and POSIX symlink support exists; otherwise it is skipped with a reason. The actual external-client, mount, OS deployment/restore and browser-to-Host combinations above need an explicit disposable matrix and their own evidence. Do not run these against production.

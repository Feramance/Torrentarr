# Torrent command coordination

Torrentarr no longer uses hash-bucket free-space lock files or endpoint-wide tag migration lock files. A read or compatible mutation is not contingent on a claim by another process.

- Free-space pauses and resumes record durable dispatch evidence before the client mutation. A stopped observation, rather than a successful HTTP response alone, releases its storage commitment. An unobserved resume retains its allocation. Ambiguous destructive operations must be reconciled, not blindly repeated.
- Removal and category parking use action evidence, fresh torrent identities and configuration revisions. SQLite writes are short and remote calls run outside database transactions. Existing import and tracker/H&R checks remain necessary.
- Tag migration adds and verifies a canonical assignment before removing that torrent's legacy assignment. The global tag definition is retained, since another torrent could acquire it concurrently. A conflicting assignment may be deferred, but unrelated tag writes continue.
- Maintenance runs have independent state and cancellation. The Maintenance view shows each active run and cancels it individually. The existing cancel-all endpoint remains compatible; an individual run can be cancelled with POST to /maintenance/cancel/{runId}. Potentially overlapping filesystem mutations are deferred conservatively, because paths may be shared across clients.

## Storage reservations

Placement, file-selection, destructive native removal, local cleanup and source-moving imports coordinate through durable storage reservations in the same maintenance-state database. Recycle preparation and private copy paths participate in the same generation fence. Expensive file-reference checks and filesystem or remote mutations run outside the short SQLite admission transaction. An overlapping or unverifiable reservation is withheld; contention alone is not a confirmed collision. An accepted or interrupted request retains its reservation until the exact outcome is verified. Recovery rotates through pending claims instead of repeatedly inspecting a slow prefix.

A source-moving import is settled per exact submission, not per entire torrent or import plan. A saved positive Arr acceptance, matching terminal command and command chronology, per-file history, and current physical source evidence are required. Partial plans can reconcile later without repeating a POST. Missing command records or unverifiable source evidence retain the reservation.

Recycle admission checks both existing and proposed reservations under the original file-reference generation, including directory ancestors and physical aliases. Verified terminal recycle destinations leave the hot reference candidate set only after absence on the recorded parent, root and mount is proven and an exact retirement witness is stored. Historical entries remain available; old or changed receipts without verifiable original storage, outstanding private copies, and unreadable evidence remain protected. A repaired archive is retained until its diagnostic has actually cleared.

Offline database copies must keep the matching `torrentarr.db.storage-projections/` emergency outcome receipts and `.torrentarr-command-owners/` leases, when present. The online backup CLI creates a standalone database and conservatively converts prepared reservations to uncertain in the copy only. Never reuse companion files from a different database. See [Database Backup & Restore](../troubleshooting/database.md#database-backup-restore).

## Upgrading

Stop the old Host and **all** old Workers before starting the new version. Do not mix old lock-based and new receipt-based binaries. The existing maintenance-state table stores command receipts; there is no separate coordination service or new schema required. Existing storage and routine pause evidence is retained.

Old free-space lock files and .torrent-tags-*.lock / .intent files are inert under the new implementation. They can be removed after all old binaries have stopped. Never remove lock files while an older process may be using them.

Terminal command receipts are pruned after seven days. Elapsed time or a matching target alone does not clear a dispatch that may still be retrying. Once the request has returned or failed, fresh evidence can reconcile its target. A new incarnation or a verified absence can settle an interrupted state command. If a dispatch was interrupted and the same incarnation remains, stop all Torrentarr processes and check the client and the exact receipt before operator intervention. Ambiguous removals remain held until absence or a different incarnation is observed. Do not delete the database to clear an uncertain command.

## Validation

The draft PR contains regression tests for storage commitments, competing state commands and tag assignments, and compatible maintenance mutations. Multi-process stress testing, complete CI and migration/restart verification are required before release.

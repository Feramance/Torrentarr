# Operational issues

The **Issues** view groups problems by cause and instance. Its badge counts active groups, including unsaved pending reports, not individual log messages or affected torrents. A pending report and its saved counterpart count as one current subject.

- **Automation & safety** contains skipped searches, profile recovery, unresolved import association, tracker problems, and repair diagnostics.
- **System & services** contains worker failures, connectivity, download storage reserves, synchronization, configuration, database health, and update failures.

Expand a group to see what happened, what to check, and how to verify recovery. Use the available actions to open the relevant settings, Manage view, or logs. The affected items list shows examples immediately. **Show all affected items** opens additional pages when available. **View resolved items** opens matching recovered records and their recovery reasons. Maintenance file examples are grouped by torrent. Expand a filename to compare the client path with the path Torrentarr checked. Filter by instance, severity, status, or text. Errors appear before warnings. Acknowledge and Restore warnings only change saved warnings matching the current group and filters. The view refreshes every five seconds while visible. Its navigation count refreshes every 15 seconds.

An issue appears in Active after it has stayed open for 30 seconds. Recovery clears it on the next refresh. Repeated reports of the same failure keep the original grace period, and a recurrence starts a new one. Resolved issues remain available for 30 days. Removing or disabling an instance closes its issues. Renames preserve issue association and history. Config actions open the affected instance and setting when Torrentarr can identify them. Missing artwork uses the normal placeholder.

A search whose temporary profile cannot be safely prepared is skipped and retried later. Torrentarr records the original profile before changing Arr and preserves that record after uncertain requests. A profile changed manually to an unrelated value is not overwritten: check the original and temporary profiles and reconcile the conflict in Arr. Previously lost original profiles cannot be reconstructed automatically.

Replacement-search details are saved before blocklisting. After a restart or uncertain response, Torrentarr reads the complete Arr queue before continuing. Rejected submissions remain queued for retry. A full command queue causes a normal delay; an unreadable command queue blocks profile changes and search submission and creates an issue. Client connectivity and worker recovery require successful fresh observations. On Windows, starting the update helper does not close an update failure; its successful outcome must be confirmed.

Maintenance execution failures are reported once for the selected set of clients. An aggregate failure does not identify which client failed. Open **Maintenance → Recent Runs** for action errors; a successful retry with the same client selection closes the issue. An unrelated successful run does not clear it.

When Torrentarr automatically rechecks maintenance file or tracker-list evidence, the issue shows whether the check is running, waiting to retry, or blocked because the client could not be inspected. Retry times show when another check becomes eligible, not a completion estimate. A recovered issue shows verification only when the background check confirmed it. Some Arr or tracker errors show an observed upstream blocker without claiming an automatic retry is running or scheduled. This status doesn't modify torrents or override protection.

Expand an issue and select **Load repair history** to see completed checks and
verified resolutions. These entries are kept for up to 30 days and survive
restart or a recurrence of the same issue. An interrupted or unverified check
is never recorded as a successful repair.

**Issue history unavailable** means SQLite could not be read, not that the application is healthy. Each process retains up to 100 pending issue updates and retries persistence. Pending worker reports are also carried in worker heartbeats. Pending reports are shown separately in Active until saved, including when history cannot be read. The list’s `total` and pagination count saved groups only; the summary counts the distinct active groups across saved and pending reports. A crash during a database outage can lose pending history. Safety checks do not depend on issue reporting succeeding.

Loading the Issues page never queries torrent clients for names or categories.
It uses existing Host inventory observations and redacted details recorded by
workers for that client and torrent. A standalone WebUI can look up an older
open issue in the background when it identifies a connected client and exact
torrent hash. Issues stay visible if those details are unavailable.

A stalled-queue issue can list the Arr instances that were last verified to
report the same download client and hash. An absent instance may not have been
reachable during verification. The list identifies affected queue records; it
does not authorize queue or file changes.

Routine activity, intentional pauses, disabled features, and a full search-command queue are not issues. Existing logs retain full exception details. The Issues view contains plain-language descriptions without credentials or raw upstream responses. Issue reporting does not send external notifications or perform repairs.

The read-only issue API is available at `/web/issues`, `/web/issues/summary`, and `/web/issues/{id}`, with matching `/api` routes. `/api` requires the existing Bearer token. Lists support `category=automation|system`, `state=active|dismissed|resolved`, `severity=warning|error`, `instance`, `q`, zero-based `page`, and `page_size` (default 50, maximum 100). Details contain saved affected items and available recovered records and accept the same state and list filters. `PUT /web/issues/{id}/dismissal` (also `/api/issues/{id}/dismissal`) accepts `dismissed` plus optional `category`, `severity`, `instance`, and `q` to scope warning changes; without filters it changes the whole saved warning group. Records represent the latest state of each issue identity. The shared SQLite extension table is created automatically on upgrade; no TOML changes are needed.

The historical `arrInstance` and `clientInstance` values remain unchanged. When a current configuration identity is uniquely matched, `configuredArrInstance` and `configuredClientInstance` supply its canonical ID for navigation; otherwise they are null and no unrelated settings are opened.

A subject with an Arr worker has a `relatedLogStream` field that identifies the
log stream for browsing. Use **Browse worker logs** to open it. **Copy details**
is available under **Technical details** and copies the issue ID, status, and available evidence.

## Webhook alerts

In **Settings → General → Issue alerts**, save a webhook destination and select the issue
types to send. Use **Send test** to check the saved destination independently of
automatic delivery. The Host sends selected transitions when alerts are enabled.
An empty selection sends no automatic alerts.

```toml
[Settings]
IssueAlertsEnabled = true
IssueAlertsSecretUrl = "https://alerts.example.net/torrentarr"
IssueAlertTypes = ["worker", "import", "tracker"]
```

Worker alerts require 30 seconds without recovery. Import alerts cover blocked
or unverified imports. Tracker alerts describe potential deadline or protection
risk. Receivers get `eventId`, `type`, `severity`, `instance`, `state`,
`summary`, and `issueId`. Deduplicate retry attempts with the `Idempotency-Key`
header or `eventId`. Requests time out after eight seconds and get at most four
attempts. Redirect responses fail delivery.

Delivery resumes from a saved cursor after a restart. Enabling alerts or changing
the destination or selected types starts a new policy when the Host next checks
the settings. Earlier issues stay in Issues. The Host retains transitions for
30 days and keeps openings for active issues so it can associate a later
resolution. Config reads redact the destination.
Enter a replacement in **Webhook destination**, or choose **Clear destination**,
then save the configuration.

`POST /web/issues/alerts/test` uses existing WebUI authentication. The Host
also supports the token-authenticated `POST /api/issues/alerts/test` alias.
The test sends a payload with `state: "test"` and a null `issueId`.

If saved evidence is unreadable, the issue remains visible with an evidence-unavailable notice; other issues and history remain available. The API reports `evidenceUnavailable: true` and `evidence: null`, without modifying the stored evidence or treating it as proof of recovery.

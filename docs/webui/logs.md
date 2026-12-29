# Logs view

The Logs page reads the same persisted process logs as the console. Select the
combined `all-YYYYMMDD.log` stream or a worker, Host, WebUI or free-space stream.
Files are under `logs/` in the resolved configuration data directory (normally
`/config/logs` in Docker).

## Loaded window and complete history

The initial view loads the last **2,000 lines**. The line count explicitly means
**loaded lines**. The viewer retains at most **20,000 lines** in memory; reaching
that bound does not truncate the file on disk.

- **Load older logs** prepends an earlier window, subject to the viewer limit.
  If a byte window contains only part of an oversized record, keep loading older
  logs to reach records before it.
- **Live** receives new entries using a server event stream, with delta polling as
  a fallback. It pauses when the page is inactive or you load earlier lines.
  Scrolling up stops automatic scrolling, and **Jump to latest** returns to the tail.
- Level buttons apply to the loaded window, new events, and **Search file** results.
  The viewer's find control searches the visible loaded window.
- **Search file** searches on the server; include rotated files for older entries
  from the selected date. Search results are bounded and indicate truncation. Selecting a
  result uses its byte position, including in Unicode logs. If a log was replaced,
  run the search again. Search scans at most 80 MiB and skips records longer
  than 64 KiB with a truncation notice; downloads keep the original text.
- **Download** returns the complete selected file, including entries outside the
  loaded window. Download individual rotated files for previous days. Live updates skip individual records
  larger than the read window and continue with later records. The skipped text
  remains in the downloaded file.

Multiline exception causes and appended operation/cycle/client/torrent context are
preserved. A request accepted by Arr is a submission result; check later observation
messages for completed work.

## Related logs and support details

In **Maintenance → Recent Runs**, **View related logs** searches the aggregate
stream by maintenance run ID. In **Processes → Search activity**, the same action
opens logs for the decision's recorded worker and submission cycle. Related log
searches include retained rotations. If no matching records remain, use
**Return to log browsing** to return to the ordinary stream view.

In **Issues**, **Browse worker logs** opens the known worker stream when
available. **Copy details** copies a redacted support summary from an issue,
maintenance run, or search decision.

## Detail and retention

`Settings.ConsoleLevel` controls both console and file verbosity. DEBUG adds API
attempts/retries and decision reasons; TRACE adds snapshots, effective settings
and rule inputs. Runtime level selection is available from Processes. Persistent
changes belong in the configuration editor. See [Debug logging](../troubleshooting/debug-logging.md).

Use **INFO** for normal operation and enable TRACE temporarily for investigations. Repeated per-item skips and database details require DEBUG/TRACE; cycle summaries and actionable failures remain available at INFO.

Files append on restart and rotate daily or when they reach **128 MiB**. Each stream retains at most **eight files**, with a **seven-day age limit**; whichever limit is reached first applies. While file logging is enabled, the Host or standalone WebUI also checks for expired idle streams hourly on log activity. The selector labels retained files by stream, date and rotation number. A new
size rotation is followed when viewing the latest file of that stream in Live
mode. Selecting an older file keeps it pinned. Plain legacy log files and
numbered archives remain readable under their original names. Individual events
remain intact. Existing oversized files age out through normal retention. Aggregate and per-service streams are retained, and sanitized file-sink diagnostics are written to stderr.

## API

Host exposes these routes under both `/web` and `/api`; standalone WebUI uses
`/web`. Authentication follows the configured WebUI settings.

| Route | Purpose |
| --- | --- |
| `GET /web/logs` | Available files and metadata |
| `GET /web/logs/{name}` | Bounded tail/history or byte delta |
| `GET /web/logs/{name}/stream` | Live events and rotation notifications |
| `GET /web/logs/{name}/search` | Bounded server search. Use comma-separated `levels` to apply severity filters. With rotation enabled, `include_dates=1` searches other retained dates in the same daily stream as well. |
| `GET /web/logs/{name}/download` | Complete file download |
| `POST /web/loglevel` | Runtime verbosity |

For compatibility, requests without `format=json` return the Host's plain-text
last 1000 (`/web`) or 500 (`/api`) lines, or the standalone WebUI's
`{name, lines, totalLines}` JSON. Standalone requests cap `lines` at 20,000;
zero or negative counts return no lines but still count the file. Unusually
large records or tails are bounded to protect memory. A log shortened during
a read can also yield an incomplete tail. Plain text displays a truncation
notice, and standalone JSON includes `truncated: true` when incomplete or limited.
Use Download to obtain the complete file. Structured `format=json` windows are
unchanged.

If entries appear missing, check the selected file/date, loaded window, active level
filters and verbosity first. If no files exist, check `Settings.Logging`, the
resolved configuration directory, filesystem permissions and whether the process
has started. Downloads can contain operational titles, hashes and local paths;
review them before sharing.

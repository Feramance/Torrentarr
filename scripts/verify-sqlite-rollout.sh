#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 2 ]]; then
    printf 'Usage: %s <container ID> <container start timestamp>\n' "$0" >&2
    exit 2
fi

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
expected="$1 $2 healthy"
actual=$(docker inspect --format '{{.Id}} {{.State.StartedAt}} {{.State.Health.Status}}' torrentarr)
if [[ "$actual" != "$expected" ]]; then
    printf 'Torrentarr restarted, changed image, or failed its health check during observation.\n' >&2
    exit 1
fi

deferred=$(docker logs --since "$2" torrentarr 2>&1 |
    awk '/SQLite write deferred|SQLite remained busy while saving the tracker observation/ { count++ } END { print count+0 }')
printf 'Exhausted SQLite writes during observation: %s\n' "$deferred"
if [[ "$deferred" != 0 ]]; then
    exit 1
fi

python3 - "$root/.config" "$2" <<'PY'
import sqlite3
import sys
from contextlib import closing
from datetime import datetime
from pathlib import Path

data = Path(sys.argv[1])
start = datetime.fromisoformat(sys.argv[2].replace("Z", "+00:00")).timestamp()
backups = sorted(data.joinpath("backups").glob("torrentarr.daily-????????.db"))
if not backups or backups[-1].stat().st_mtime < start:
    raise SystemExit("A verified daily database backup is missing after rollout.")

with closing(sqlite3.connect((data / "torrentarr.db").as_uri() + "?mode=ro", uri=True, timeout=1)) as db:
    issues = db.execute("""
        SELECT Code, count(*) FROM torrentarr_operational_issues
        WHERE ResolvedAt IS NULL AND Code IN ('database.health', 'database.wal-backlog', 'database.write-contention')
        GROUP BY Code
        """).fetchall()
    if issues:
        raise SystemExit(f"Active database health issues: {issues}")
    if db.execute("PRAGMA quick_check(1)").fetchone() != ("ok",):
        raise SystemExit("The live database failed quick_check.")

with closing(sqlite3.connect(backups[-1].as_uri() + "?mode=ro&immutable=1", uri=True)) as backup:
    if backup.execute("PRAGMA quick_check(1)").fetchone() != ("ok",):
        raise SystemExit("The latest daily backup failed quick_check.")
print(f"Live database and {backups[-1].name} passed quick_check.")
PY

#!/usr/bin/env bash
set -euo pipefail
umask 077

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
directory="$root/.config/backups"
mkdir -p "$directory"
cd "$directory"

exec 9>.daily-sqlite.lock
if ! flock -n 9; then
    printf '%s\n' 'A Torrentarr database backup is already running.' >&2
    exit 1
fi

stamp=$(date -u +%Y%m%d)
snapshot="torrentarr.daily-$stamp.db"
if [[ ! -s "$snapshot" ]]; then
    # Keep the timeout inside the container so a hung backup can release its SQLite connection.
    docker exec --user "$(id -u):$(id -g)" torrentarr sh -c \
        'umask 077; exec timeout --kill-after=5 90 /app/Torrentarr.Host --backup-database "$1"' \
        backup "/config/backups/$snapshot"
    test -s "$snapshot"
fi

# The backup CLI publishes only after quick_check passes. Prune after it succeeds.
shopt -s nullglob
snapshots=(torrentarr.daily-[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9].db)
export LC_ALL=C
mapfile -t newest_first < <(printf '%s\n' "${snapshots[@]}" | sort -r)
for expired in "${newest_first[@]:14}"; do
    rm -- "$expired"
done

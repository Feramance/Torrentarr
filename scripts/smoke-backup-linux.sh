#!/usr/bin/env bash
# Requires Linux user namespaces, util-linux mount/unshare and sqlite3.
set -euo pipefail

host=$(realpath "${1:?usage: smoke-backup-linux.sh <built Host executable>}")
test -x "$host"

unshare --user --map-root-user --mount --propagation private bash -s -- "$host" <<'FIXTURE'
set -euo pipefail
host=$1
export LC_ALL=C
work=$(mktemp -d)
cleanup() {
  umount "$work/alias" 2>/dev/null || true
  umount "$work/volume" 2>/dev/null || true
  rm -rf -- "$work"
}
trap cleanup EXIT
mkdir "$work/volume" "$work/source" "$work/alias"
mount -t tmpfs -o size=1m,mode=0700 none "$work/volume"
export TORRENTARR_OVERRIDES_DATA_PATH="$work/source"

source="$work/source/torrentarr.db"
copy="$work/volume/torrentarr.db"
sqlite3 "$source" 'CREATE TABLE marker(value); INSERT INTO marker VALUES (42);'
"$host" --backup-database "$copy"
mount --bind "$work/source" "$work/alias"
sha256sum "$source" > "$work/source.sha"
for suffix in "" -wal -shm -journal; do
  code=0
  "$host" --backup-database "$work/alias/torrentarr.db$suffix" > "$work/failure.log" 2>&1 || code=$?
  if [[ "$code" != 1 ]] || ! grep -F 'source database or one of its SQLite companion files' "$work/failure.log"; then
    cat "$work/failure.log" >&2
    exit 1
  fi
done
sha256sum --check --status "$work/source.sha"
test "$(find "$work/source" -maxdepth 1 -type f | wc -l)" = 1

sqlite3 "$source" 'CREATE TABLE payload(bytes); INSERT INTO payload VALUES (zeroblob(2097152));'
sha256sum "$source" "$copy" > "$work/prior.sha"

expect_failed_backup() {
  local code=0
  "$host" --backup-database "$copy" > "$work/failure.log" 2>&1 || code=$?
  if [[ "$code" != 1 ]] || ! grep -Ei "$1" "$work/failure.log"; then
    cat "$work/failure.log" >&2
    return 1
  fi
  sha256sum --check --status "$work/prior.sha"
  test "$(find "$work/volume" -maxdepth 1 -type f | wc -l)" = 1
}

expect_failed_backup 'SQLite Error 13:'
mount -o remount,bind,ro "$work/volume"
expect_failed_backup 'read-only file system'
test "$(sqlite3 -readonly "$copy" 'PRAGMA quick_check; SELECT value FROM marker;')" = $'ok\n42'
echo 'Mount aliases were refused; full and read-only destinations preserved the source and previous usable backup.'
FIXTURE

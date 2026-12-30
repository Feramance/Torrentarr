#!/usr/bin/env bash
set -euo pipefail

binary=${1:?usage: smoke-standalone.sh <published executable>}
port=${2:-6969}
worker_binary=${3:?usage: smoke-standalone.sh <host> <port> <worker>}
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)
work_dir=$(mktemp -d)
updater_launcher_active() {
  [[ -n "${updater_launcher:-}" ]] && jobs -pr | grep -Fx "$updater_launcher" >/dev/null
}
updater_child_active() {
  local ancestor=$1 i
  updater_launcher_active || return 1
  [[ "$ancestor" =~ ^[0-9]+$ && "$ancestor" -gt 1 && "$ancestor" != "$updater_launcher" ]] || return 1
  for ((i=0; i<20; i++)); do
    ancestor=$(ps -p "$ancestor" -o ppid= | tr -d '[:space:]') || return 1
    [[ "$ancestor" =~ ^[0-9]+$ && "$ancestor" -gt 1 ]] || return 1
    [[ "$ancestor" != "$updater_launcher" ]] || return 0
  done
  return 1
}
cleanup() {
  result=$?
  if [[ "$result" != 0 ]]; then
    [[ ! -f "$work_dir/torrentarr.log" ]] || tail -80 "$work_dir/torrentarr.log"
    find "$work_dir/logs" -type f -name '*.log' -exec tail -30 {} \; 2>/dev/null || true
  fi
  if [[ -n "${pid:-}" ]]; then
    kill "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
  fi
  if [[ -n "${updater_launcher:-}" ]]; then
    if updater_child_active "${updater_pid:-}"; then kill -KILL "$updater_pid" 2>/dev/null || true; fi
    if updater_launcher_active; then kill -KILL "$updater_launcher" 2>/dev/null || true; fi
    wait "$updater_launcher" 2>/dev/null || true
  fi
  if [[ -n "${stub_pid:-}" ]]; then kill "$stub_pid" 2>/dev/null || true; wait "$stub_pid" 2>/dev/null || true; fi
  rm -rf "$work_dir"
}
trap cleanup EXIT

extension=""
if [[ "$binary" == *.exe ]]; then
  extension=".exe"
fi
app="$work_dir/torrentarr$extension"
cp "$binary" "$app"
worker="$work_dir/torrentarr-worker$extension"
cp "$worker_binary" "$worker"
chmod +x "$app" "$worker" 2>/dev/null || true
pending="$work_dir/arr-pending"
node "$script_dir/smoke-arr.mjs" "$work_dir/arr-port" "$pending" > "$work_dir/arr-stub.log" 2>&1 &
stub_pid=$!
for _ in $(seq 1 300); do
  [[ -s "$work_dir/arr-port" ]] && break
  kill -0 "$stub_pid" 2>/dev/null || break
  sleep 0.1
done
if [[ ! -s "$work_dir/arr-port" ]] || ! kill -0 "$stub_pid" 2>/dev/null; then
  echo 'Arr smoke stub did not publish its listening port.' >&2
  cat "$work_dir/arr-stub.log" >&2
  exit 1
fi
arr_port=$(cat "$work_dir/arr-port")
if [[ ! "$arr_port" =~ ^[0-9]{1,5}$ ]] || (( arr_port < 1 || arr_port > 65535 )); then
  echo 'Arr smoke stub published an invalid port.' >&2
  exit 1
fi

cat > "$work_dir/config.toml" <<CONFIG
[Settings]
ConfigVersion = "6.14.6"
FFprobeAutoUpdate = false
AutoUpdateEnabled = false
LoopSleepTimer = 5
FailedCategory = "failed"
RecheckCategory = "recheck"
PingURLS = ["http://127.0.0.1:$arr_port"]

[WebUI]
Host = "127.0.0.1"
Port = $port
Token = "standalone-smoke-token"
AuthDisabled = true
LocalAuthEnabled = false
OIDCEnabled = false
LiveArr = false

[qBit]
Disabled = true

[Radarr-Smoke]
Managed = true
URI = "http://127.0.0.1:$arr_port"
APIKey = "smoke"
Category = "smoke"
SearchOnly = true
RssSyncTimer = 0
RefreshDownloadsTimer = 0
[Radarr-Smoke.Search]
SearchMissing = false
CONFIG

touch "$work_dir/torrentarr.db"
TORRENTARR_CONFIG="$work_dir/config.toml" \
TORRENTARR_WORKER_PATH="$worker" \
DOTNET_BUNDLE_EXTRACT_BASE_DIR="$work_dir/extract" \
  "$app" --repair-database

if [[ -n "${TORRENTARR_UPDATER_TEST_ASSEMBLY:-}" ]]; then
  # Kill the actual production updater child at its Worker-first rename boundary.
  download="$work_dir/update-download"
  mkdir "$download"
  printf 'candidate host' > "$download/torrentarr-candidate"
  printf 'candidate worker' > "$download/torrentarr-workers-candidate"
  TORRENTARR_NATIVE_UPDATER_FIXTURE="$work_dir" dotnet vstest "$TORRENTARR_UPDATER_TEST_ASSEMBLY" \
    --TestCaseFilter:FullyQualifiedName~UpdateServiceTests.UnixUpdateChild_WaitAfterInstallingWorker \
    >"$work_dir/updater.log" 2>&1 &
  updater_launcher=$!
  for _ in $(seq 1 160); do
    [[ -s "$work_dir/updater-ready" ]] && break
    kill -0 "$updater_launcher" 2>/dev/null || break
    sleep 0.25
  done
  [[ -s "$work_dir/updater-ready" ]] || { cat "$work_dir/updater.log"; exit 1; }
  updater_pid=$(cat "$work_dir/updater-ready")
  updater_child_active "$updater_pid"
  cmp "$app" "$binary"
  cmp "$worker" "$download/torrentarr-workers-candidate"
  [[ -s "$app.update-pending" ]]
  updater_child_active "$updater_pid"
  kill -KILL "$updater_pid"
  updater_pid=""
  for _ in $(seq 1 80); do
    updater_launcher_active || break
    sleep 0.25
  done
  if updater_launcher_active; then
    cat "$work_dir/updater.log"
    exit 1
  fi
  if wait "$updater_launcher"; then
    echo "The interrupted updater unexpectedly finished normally" >&2
    exit 1
  fi
  updater_launcher=""
  echo "Killed the real updater after Worker replacement and before Host replacement"
else
  # Model the same on-disk interruption on other platforms.
  node - "$app" "$worker" <<'JS'
const fs = require("node:fs");
const {createHash, randomUUID} = require("node:crypto");
const [host, worker] = process.argv.slice(2);
const digest = bytes => createHash("sha256").update(bytes).digest("hex").toUpperCase();
const suffix = randomUUID().replace(/-/g, "");
const oldWorker = digest(fs.readFileSync(worker));
const newWorker = "interrupted update smoke marker";
fs.renameSync(worker, worker + ".bak-" + suffix);
fs.writeFileSync(worker, newWorker);
fs.writeFileSync(host + ".update-pending", JSON.stringify({
  Suffix: suffix, WorkerPath: worker, OldHost: digest(fs.readFileSync(host)),
  NewHost: digest("different host"), OldWorker: oldWorker, NewWorker: digest(newWorker)
}));
JS
fi

TORRENTARR_CONFIG="$work_dir/config.toml" \
TORRENTARR_WORKER_PATH="$worker" \
DOTNET_BUNDLE_EXTRACT_BASE_DIR="$work_dir/extract" \
  "$app" >"$work_dir/torrentarr.log" 2>&1 &
pid=$!
base_url="http://127.0.0.1:$port"

for _ in $(seq 1 60); do
  if curl --fail --silent "$base_url/health" >/dev/null 2>&1; then
    break
  fi
  sleep 0.5
done

curl --fail --silent "$base_url/health" | grep -q '"healthy"'
cmp "$worker_binary" "$worker"
[[ ! -e "$app.update-pending" ]]
echo "Standalone Host restored the matching Worker before startup"
index=$(curl --fail --silent --location "$base_url/ui/")
[[ "$index" == *'<html'* ]]
asset=$(printf '%s\n' "$index" | node -e '
  const html = require("fs").readFileSync(0, "utf8");
  const src = html.match(/<script[^>]*src="((?:\.\/|\/)assets\/[^" ]+\.js)"/);
  if (!src) process.exit(1);
  const base = html.match(/<base[^>]*href="([^"]+)"/);
  console.log(new URL(src[1], new URL(base ? base[1] : "ui/", process.argv[1] + "/")).href);
' "$base_url")
test -n "$asset"
curl --fail --silent --location "$asset" >/dev/null

validate_json() {
  if command -v node >/dev/null 2>&1; then
    node -e 'JSON.parse(require("fs").readFileSync(0, "utf8"));'
  elif command -v pwsh >/dev/null 2>&1; then
    pwsh -NoLogo -NoProfile -NonInteractive \
      -Command '$json = [Console]::In.ReadToEnd(); $null = $json | ConvertFrom-Json'
  elif command -v powershell.exe >/dev/null 2>&1; then
    powershell.exe -NoLogo -NoProfile -NonInteractive \
      -Command '$json = [Console]::In.ReadToEnd(); $null = $json | ConvertFrom-Json'
  else
    echo "No JSON validation runtime found (node, pwsh, or powershell.exe)" >&2
    return 127
  fi
}

curl --fail --silent -H 'Authorization: Bearer standalone-smoke-token' \
  "$base_url/api/openapi.json" | validate_json

status_file="$work_dir/workers/Radarr-Smoke.json"
wait_for_worker() {
  for _ in $(seq 1 60); do
    # No torrent client is configured, so the torrent loop stays idle and lastSuccess remains unset by design.
    if node -e 'const s=JSON.parse(require("fs").readFileSync(process.argv[1])); if(!s.torrent || !s.search?.lastSuccess) process.exit(1)' "$status_file" 2>/dev/null; then return 0; fi
    sleep 0.5
  done
  echo "Worker did not complete both processing loops" >&2
  return 1
}
for _ in $(seq 1 60); do
  if [[ -s "$pending" ]] && worker_pid=$(node -e '
    const s = JSON.parse(require("fs").readFileSync(process.argv[1]));
    if (s.instance !== "Radarr-Smoke" || !Number.isSafeInteger(s.pid) || s.pid <= 1 ||
        s.pid === Number(process.argv[2]) || s.search?.phase !== "Running" || s.search.lastSuccess) process.exit(1);
    console.log(s.pid);
  ' "$status_file" "$pid" 2>/dev/null); then
    break
  fi
  sleep 0.5
done
[[ -n "${worker_pid:-}" && ! -e "$pending.closed" ]] || {
  echo "Worker did not remain active with its first catalog read pending" >&2
  exit 1
}
kill -0 "$worker_pid"
curl --fail --silent --max-time 20 -X POST "$base_url/web/processes/Radarr-Smoke/worker/restart" >/dev/null
next_pid=""
for _ in $(seq 1 60); do
  if next_pid=$(node -e '
    const {pid} = JSON.parse(require("fs").readFileSync(process.argv[1]));
    if (!Number.isSafeInteger(pid) || pid <= 1) process.exit(1);
    console.log(pid);
  ' "$status_file" 2>/dev/null) && [[ "$next_pid" != "$worker_pid" ]]; then
    break
  fi
  sleep 0.5
done
[[ -n "$next_pid" && "$next_pid" != "$worker_pid" ]]
wait_for_worker
[[ -s "$pending.closed" ]] || { echo "Original catalog read survived worker restart" >&2; exit 1; }
if kill -0 "$worker_pid" 2>/dev/null; then echo "Old worker survived restart" >&2; exit 1; fi
worker_pid=$next_pid
kill "$pid"
wait "$pid" || true
pid=""
for _ in $(seq 1 60); do kill -0 "$worker_pid" 2>/dev/null || break; sleep 0.5; done
if kill -0 "$worker_pid" 2>/dev/null; then
  kill "$worker_pid" || true
  echo "Worker survived Host shutdown" >&2
  exit 1
fi
[[ ! -e "$pending.write" ]] || { echo "Read-only Arr fixture received an unexpected mutation" >&2; exit 1; }
echo "Standalone Host/worker startup, restart during a pending Arr read, and shutdown passed"

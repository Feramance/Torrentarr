#!/usr/bin/env python3
"""Plan/apply private-tracker recovery using original metadata and existing files only.

No replacement downloads, force-starts, torrent deletion, or tracker URL rewriting.
The manifest/index must live in a private directory outside version control.
"""
import argparse
import concurrent.futures
import hashlib
import http.cookiejar
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import sqlite3
import ssl
import time
import tomllib
import urllib.error
import urllib.parse
import urllib.request

MANUAL_IGNORE_TAGS = ("torrentarr-ignored", "qBitrr-ignored")
HOLD_TAG = "torrentarr-recovery-hold"
RECOVERY_CATEGORY = "hnr-recovery"
CHECKING_STATES = ("checkingResumeData", "checkingDL", "checkingUP")


def atomic_json(path, value):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    temp = path.with_suffix(path.suffix + ".tmp")
    fd = os.open(temp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as out:
        json.dump(value, out, indent=2)
        out.flush()
        os.fsync(out.fileno())
    os.replace(temp, path)


def host(value):
    return (urllib.parse.urlparse(value if "://" in value else "https://" + value).hostname or "").lower().rstrip(".")


def has_tag(tags, name):
    return any(tag.strip().casefold() == name.casefold() for tag in (tags or "").split(","))


def has_manual_ignore_tag(torrent):
    return any(has_tag(torrent.get("tags", ""), tag) for tag in MANUAL_IGNORE_TAGS)


def matches(actual, configured):
    return bool(configured) and (actual == configured or actual.endswith("." + configured))


def metadata(raw):
    """Hash original bencoded info bytes, never a re-encoded dictionary."""
    if len(raw) > 64 * 1024 * 1024:
        raise ValueError("Metadata exceeds 64 MiB")
    info_range = None

    def parse(pos, depth=0):
        nonlocal info_range
        if depth > 64 or pos >= len(raw):
            raise ValueError("Invalid bencode nesting")
        marker = raw[pos:pos + 1]
        if marker == b"i":
            end = raw.index(b"e", pos)
            return int(raw[pos + 1:end]), end + 1
        if marker in (b"d", b"l"):
            result = {} if marker == b"d" else []
            pos += 1
            while raw[pos:pos + 1] != b"e":
                if marker == b"d":
                    key, pos = parse(pos, depth + 1)
                    if not isinstance(key, bytes) or key in result:
                        raise ValueError("Invalid or duplicate dictionary key")
                    begin = pos
                    result[key], pos = parse(pos, depth + 1)
                    if depth == 0 and key == b"info":
                        info_range = (begin, pos)
                else:
                    value, pos = parse(pos, depth + 1)
                    result.append(value)
            return result, pos + 1
        colon = raw.index(b":", pos)
        length = int(raw[pos:colon])
        end = colon + 1 + length
        if length < 0 or end > len(raw):
            raise ValueError("Invalid byte string")
        return raw[colon + 1:end], end

    top, end = parse(0)
    if end != len(raw) or not isinstance(top, dict) or info_range is None:
        raise ValueError("Invalid torrent metadata")
    info = top[b"info"]
    encoded = raw[slice(*info_range)]

    def component(value):
        text = value.decode("utf-8", errors="strict")
        if text in ("", ".", "..") or "/" in text or "\\" in text or "\0" in text:
            raise ValueError("Unsafe torrent path")
        return text

    name = component(info.get(b"name.utf-8", info[b"name"]))
    files = []
    if b"files" in info:
        for item in info[b"files"]:
            parts = item.get(b"path.utf-8", item[b"path"])
            files.append({"path": str(PurePosixPath(name, *(component(p) for p in parts))), "size": item[b"length"]})
    elif b"length" in info:
        files = [{"path": name, "size": info[b"length"]}]
    else:
        def tree(node, parts):
            for key, value in node.items():
                if key == b"":
                    files.append({"path": str(PurePosixPath(*parts)), "size": value[b"length"]})
                else:
                    tree(value, parts + [component(key)])
        tree(info[b"file tree"], [])
        if len(files) != 1 or files[0]["path"] != name:
            files = [{**f, "path": str(PurePosixPath(name, f["path"]))} for f in files]
    if any(not isinstance(f["size"], int) or f["size"] < 0 for f in files):
        raise ValueError("Invalid file length")
    urls = [top.get(b"announce", b"")]
    for tier in top.get(b"announce-list", []):
        urls.extend(tier if isinstance(tier, list) else [tier])
    hosts = sorted({host(u.decode("utf-8")) for u in urls if isinstance(u, bytes) and u})
    return {"hash": hashlib.sha256(encoded).hexdigest()[:40] if info.get(b"meta version") == 2 and b"pieces" not in info else hashlib.sha1(encoded).hexdigest(), "v2_hash": hashlib.sha256(encoded).hexdigest() if info.get(b"meta version") == 2 else None,
            "digest": hashlib.sha256(raw).hexdigest(), "name": name, "private": info.get(b"private") == 1,
            "hosts": hosts, "files": files, "piece_length": info.get(b"piece length", 0), "pieces": info.get(b"pieces", b"")}


class Client:
    def __init__(self, config):
        base = config["Host"].rstrip("/")
        if "://" not in base:
            base = "http://" + base
        if urllib.parse.urlparse(base).port is None:
            base += ":" + str(config.get("Port", 8080))
        self.base = base + "/api/v2/"
        jar = http.cookiejar.CookieJar()
        handlers = [urllib.request.HTTPCookieProcessor(jar)]
        if config.get("SkipTLSVerify"):
            handlers.append(urllib.request.HTTPSHandler(context=ssl._create_unverified_context()))
        self.http = urllib.request.build_opener(*handlers)
        self.headers = {}
        mode = config.get("AuthMode", "legacy")
        if mode == "api-key":
            self.headers["Authorization"] = "Bearer " + config["APIKey"]
        elif mode == "legacy" and (config.get("UserName") or config.get("Password")):
            response = self.request("auth/login", {"username": config.get("UserName", ""), "password": config.get("Password", "")}, json_response=False)
            if response.strip().lower() == b"fails." or not any(x.name.upper().startswith(("SID", "QBT_SID", "QBIT_SID")) for x in jar):
                raise RuntimeError("qBittorrent session authentication failed")
        version = self.request("app/version", json_response=False).strip()
        if not re.fullmatch(rb"v?[0-9]+(?:\.[0-9]+){1,3}(?:[-+._a-zA-Z0-9]*)", version):
            raise RuntimeError("Client version response did not confirm authentication")
        self.version = tuple(int(v) for v in re.match(rb"v?([0-9]+\.[0-9]+)", version)[1].split(b"."))

    def request(self, endpoint, data=None, json_response=True):
        req = urllib.request.Request(self.base + endpoint, None if data is None else urllib.parse.urlencode(data).encode(), self.headers)
        with self.http.open(req, timeout=40) as response:
            body = response.read()
        return json.loads(body) if json_response else body

    def post(self, endpoint, **data):
        if self.version < (5, 0):
            endpoint = {"torrents/stop": "torrents/pause", "torrents/start": "torrents/resume"}.get(endpoint, endpoint)
        return self.request(endpoint, data, json_response=False)

    def add_stopped(self, raw, save_path):
        boundary = "hnr-" + os.urandom(12).hex()
        body = bytearray()
        fields = {"savepath": save_path, "category": RECOVERY_CATEGORY, "tags": HOLD_TAG,
                  "stopped": "true", "paused": "true", "autoTMM": "false", "skip_checking": "false", "contentLayout": "Original"}
        for key, value in fields.items():
            body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'.encode())
        body.extend(f'--{boundary}\r\nContent-Disposition: form-data; name="torrents"; filename="recovery.torrent"\r\nContent-Type: application/x-bittorrent\r\n\r\n'.encode())
        body.extend(raw)
        body.extend(f'\r\n--{boundary}--\r\n'.encode())
        req = urllib.request.Request(self.base + "torrents/add", bytes(body), {**self.headers, "Content-Type": "multipart/form-data; boundary=" + boundary})
        with self.http.open(req, timeout=60) as response:
            body = response.read().strip()
            if body.lower() not in (b"ok.", b""):
                result = json.loads(body)
                expected = metadata(raw)
                if not isinstance(result, dict) or result.get("success_count") != 1 or result.get("failure_count", 0) != 0 or result.get("pending_count", 0) != 0 or result.get("added_torrent_ids") not in ([expected["hash"]], [expected.get("v2_hash")]):
                    raise RuntimeError("Client rejected metadata addition")


def is_arr(name):
    return re.fullmatch(r"(?:Radarr|Sonarr|Lidarr|Readarr)(?:-.*)?", name) is not None


def clients(config):
    canonical = config.get("TorrentClient", {})
    if not isinstance(canonical, dict):
        raise ValueError("TorrentClient must be a table")
    result = {}
    identities = set()
    legacy = [(k, v) for k, v in config.items() if k.casefold() == "qbit" or k.casefold().startswith("qbit-")]
    for key, value in [*canonical.items(), *legacy]:
        if key.casefold() in identities:
            raise ValueError("Duplicate torrent client ID in recovery configuration")
        if not isinstance(value, dict):
            raise ValueError("Torrent client configuration must be a table")
        identities.add(key.casefold())
        result[key] = value
    return {k: v for k, v in result.items() if not v.get("Disabled") and v.get("Type", "qbittorrent").lower() == "qbittorrent"}


def index_archive(directory, database, workers):
    db = sqlite3.connect(database)
    db.execute("pragma journal_mode=WAL")
    db.execute("create table if not exists metadata(path text primary key, stamp integer, size integer, data text)")
    existing = {p: (stamp, size) for p, stamp, size in db.execute("select path,stamp,size from metadata")}
    paths = list(Path(directory).glob("*.torrent"))
    live_paths = {str(p) for p in paths}
    def read(path):
        try:
            stat = path.stat()
        except FileNotFoundError:
            return None
        if existing.get(str(path)) == (stat.st_mtime_ns, stat.st_size):
            return None
        try:
            value = metadata(path.read_bytes())
            value.pop("pieces")
        except (ValueError, IndexError, KeyError, TypeError, UnicodeError, OSError) as error:
            value = {"error": type(error).__name__}
        return str(path), stat.st_mtime_ns, stat.st_size, json.dumps(value)
    count = 0
    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
        # map batches so an interrupted first run doesn't queue 82k open-file jobs.
        for start in range(0, len(paths), 1000):
            for row in pool.map(read, paths[start:start + 1000]):
                if row:
                    db.execute("insert or replace into metadata values(?,?,?,?)", row)
                count += 1
            db.commit()
            print(f"Metadata indexed {count}/{len(paths)}", flush=True)
    result = {}
    for path, data in db.execute("select path,data from metadata"):
        value = json.loads(data)
        if value.get("private") and path in live_paths:
            value["metadata_path"] = path
            for h in (value["hash"], value.get("v2_hash")):
                if h:
                    result.setdefault(h.lower(), value)
    db.close()
    return result


def local_path(client_path, client_root, data_root):
    relative = PurePosixPath(client_path).relative_to(PurePosixPath(client_root))
    if ".." in relative.parts:
        raise ValueError("Unsafe client path")
    path = Path(data_root).joinpath(*relative.parts)
    if not path.resolve().is_relative_to(Path(data_root).resolve()):
        raise ValueError("Path escapes mounted torrent storage")
    return path


def make_plan(config, db_path, archive, data_root, client_root):
    db = sqlite3.connect(f"file:{Path(db_path).resolve()}?mode=ro", uri=True)
    library = {(str(client).upper(), str(h).lower()): category for client, h, category in db.execute("select qbitinstance,hash,category from torrentlibrary")}
    history = {}
    for key, data in db.execute("select Key,Data from torrentarr_maintenance_state where Key like '%|protection:%' or Key like '%|native-limits'"):
        parts = key.split("|", 2)
        value = json.loads(data)
        identity = (parts[0], parts[1].lower())
        if "|native-limits" in key and value.get("PreviousRatioLimit") is None:
            continue
        if "|protection:" in key:
            value["tracker_host"] = key.split("protection:", 1)[1].rsplit(":", 1)[0]
        history.setdefault(identity, []).append(value)
    plan = {"version": 1, "created": time.time(), "client_root": client_root, "data_root": str(data_root), "entries": [], "coverage": []}
    for client_id, settings in clients(config).items():
        api = Client(settings)
        live = {t["hash"].lower(): t for t in api.request("torrents/info")}
        categories = api.request("torrents/categories")
        default_save = api.request("app/preferences").get("save_path", client_root)
        rules = [r for r in config.get("Trackers", []) if any(x.casefold() == client_id.casefold() for x in r.get("ClientIds", []))]
        for arr_id, arr in config.items():
            if isinstance(arr, dict) and is_arr(arr_id):
                rules.extend(r for r in config.get("Trackers", []) if arr_id in r.get("ArrInstances", []))
        roots = {c.get("savePath", "") for c in categories.values() if c.get("savePath", "").startswith(client_root + "/")}
        roots.update(str(PurePosixPath(client_root, p.name)) for p in Path(data_root).iterdir() if p.is_dir() and p.name != "torrents")
        identities = {h for (name, h) in history if name == client_id.upper()} | set(live)
        counts = {r.get("Name", r.get("URI")): 0 for r in rules}
        for h in sorted(identities):
            meta = archive.get(h)
            torrent = live.get(h)
            category = torrent.get("category", "") if torrent else library.get((client_id.upper(), h), "")
            actual_hosts = meta["hosts"] if meta else [o["tracker_host"] for o in history.get((client_id.upper(), h), []) if "tracker_host" in o]
            if torrent:
                actual_hosts.append(host(torrent.get("tracker", "")))
            matched = [r for r in rules if any(matches(actual, host(r.get("URI", ""))) for actual in actual_hosts)]
            matched = [rule for rule in matched if not rule.get("ArrInstances") or any(
                (category.strip("/") == config.get(arr_id, {}).get("Category", "").strip("/")
                 or (config.get(arr_id, {}).get("MatchSubcategories", settings.get("MatchSubcategories", False))
                     and category.startswith(config.get(arr_id, {}).get("Category", "").rstrip("/") + "/")))
                for arr_id in rule["ArrInstances"])]
            if not matched:
                continue
            for rule in matched:
                counts[rule.get("Name", rule.get("URI"))] = counts.get(rule.get("Name", rule.get("URI")), 0) + 1
            # Running torrents do not need re-adding, moving, checking, or restarting.
            manually_excluded = torrent and has_manual_ignore_tag(torrent)
            if torrent and not manually_excluded and torrent["state"] not in ("missingFiles", "error", "stoppedDL", "pausedDL", "stoppedUP", "pausedUP"):
                continue
            category = torrent.get("category", "") if torrent else library.get((client_id.upper(), h), "")
            save = torrent.get("save_path") if torrent else categories.get(category, {}).get("savePath")
            if not save:
                save = str(PurePosixPath(client_root, category)) if category else default_save
            entry = {"client": client_id, "hash": h, "trackers": sorted({r.get("Name", r.get("URI")) for r in matched}),
                     "category": category, "category_known": bool(torrent) or (client_id.upper(), h) in library, "save_path": save, "present": bool(torrent), "original_state": torrent.get("state") if torrent else None,
                     "original_tags": torrent.get("tags", "") if torrent else "", "status": "planned", "evidence": "live-stopped-or-missing" if torrent else "historical-unverified",
                     "metadata_path": meta.get("metadata_path") if meta else None, "metadata_digest": meta.get("digest") if meta else None,
                     "name": meta.get("name") if meta else torrent.get("name") if torrent else h}
            if manually_excluded:
                entry["status"] = "manual-excluded"
            elif not meta:
                entry["status"] = "missing-metadata"
            elif not save:
                entry["status"] = "unknown-save-path"
            else:
                candidates = [save] + sorted(roots - {save})
                if len(meta["files"]) == 1 and "/" not in meta["files"][0]["path"]:
                    candidates += [str(PurePosixPath(r, Path(meta["name"]).stem)) for r in candidates.copy()]
                layouts = []
                for root in candidates:
                    try:
                        files = [(f, local_path(str(PurePosixPath(root, f["path"])), client_root, data_root)) for f in meta["files"]]
                        found = sum(f["size"] for f, path in files if path.is_file() and path.stat().st_size == f["size"])
                        layouts.append((found, root))
                    except (ValueError, OSError):
                        continue
                best = max(layouts, key=lambda layout: layout[0], default=(0, save))
                entry["existing_bytes"] = best[0]
                entry["total_bytes"] = sum(f["size"] for f in meta["files"])
                if best[0] > 0:
                    entry["data_save_path"] = best[1]
                entry["status"] = "ready" if best[0] == entry["total_bytes"] else "missing-content"
            plan["entries"].append(entry)
        plan["coverage"].append({"client": client_id, "identified": counts, "live_torrents": len(live)})
    db.close()
    return plan


def sample_matches(source, file, offset, meta):
    length = meta["piece_length"]
    if not length or not meta["pieces"]:
        return source.name == PurePosixPath(file["path"]).name
    first = (offset + length - 1) // length
    last = (offset + file["size"]) // length - 1
    if first > last:
        return source.name == PurePosixPath(file["path"]).name
    with source.open("rb") as stream:
        for number in {first, last, (first + last) // 2}:
            expected = meta["pieces"][number * 20:(number + 1) * 20]
            stream.seek(number * length - offset)
            if not expected or hashlib.sha1(stream.read(length)).digest() != expected:
                return False
    return True


def find_library_sources(plan, roots):
    wanted = set()
    for entry in plan["entries"]:
        if entry["status"] == "missing-content" and entry["metadata_path"]:
            wanted.update(f["size"] for f in metadata(Path(entry["metadata_path"]).read_bytes())["files"])
    by_size = {}
    for root in roots:
        count = 0
        for directory, dirs, names in os.walk(root, followlinks=False):
            dirs[:] = [d for d in dirs if d not in ("@eaDir", "#recycle", ".recycle", ".Trash")]
            for name in names:
                path = Path(directory, name)
                if path.is_symlink():
                    continue
                try:
                    size = path.stat().st_size
                except OSError:
                    continue
                if size in wanted:
                    by_size.setdefault(size, []).append(path)
                count += 1
        print(f"Library scanned {root}: {count} files", flush=True)
    for entry in plan["entries"]:
        if entry["status"] != "missing-content" or not entry["metadata_path"] or not entry.get("save_path"):
            continue
        meta = metadata(Path(entry["metadata_path"]).read_bytes())
        sources = []
        missing = []
        offset = 0
        for file in meta["files"]:
            destination = local_path(str(PurePosixPath(entry.get("data_save_path", entry["save_path"]), file["path"])), plan["client_root"], plan["data_root"])
            if not destination.is_file() or destination.stat().st_size != file["size"]:
                candidates = [path for path in by_size.get(file["size"], []) if sample_matches(path, file, offset, meta)]
                if len(candidates) == 1:
                    sources.append({"source": str(candidates[0]), "relative": file["path"], "size": file["size"]})
                else:
                    missing.append({"relative": file["path"], "bytes": file["size"], "reason": "ambiguous" if candidates else "not-found"})
            offset += file["size"]
        entry["library_sources"] = sources
        entry["missing_files"] = missing
        if not missing:
            entry["status"] = "ready"
    return plan


def stage_library_files(entry, plan, allowed_roots, reserve, meta=None):
    roots = [Path(p).resolve() for p in allowed_roots]
    if entry.get("missing_files"):
        return
    expected = {}
    offset = 0
    if meta:
        for file in meta["files"]:
            expected[file["path"]] = (file, offset)
            offset += file["size"]
    for source in entry.get("library_sources", []):
        if meta and (source["relative"] not in expected or source["size"] != expected[source["relative"]][0]["size"]):
            raise ValueError("Library mapping does not match verified metadata")
        path = Path(source["source"])
        if path.is_symlink() or not any(path.resolve().is_relative_to(root) for root in roots):
            raise ValueError("Source is outside approved media roots")
        destination = local_path(str(PurePosixPath(entry.get("data_save_path", entry["save_path"]), source["relative"])), plan["client_root"], plan["data_root"])
        if destination.exists():
            if destination.stat().st_size != source["size"]:
                raise ValueError("destination-conflict")
            continue
        if path.stat().st_size != source["size"]:
            raise ValueError("Library source changed")
        if meta and not sample_matches(path, *expected[source["relative"]], meta):
            raise ValueError("Library source content changed")
        destination.parent.mkdir(parents=True, exist_ok=True)
        try:
            os.link(path, destination)
        except FileExistsError:
            raise ValueError("Destination appeared during recovery")
        except OSError:
            if shutil.disk_usage(destination.parent).free - source["size"] < reserve:
                raise RuntimeError("storage-reserve")
            # Exclusive creation never overwrites existing data. Failed copies remain quarantined.
            with path.open("rb") as src, destination.open("xb") as dst:
                shutil.copyfileobj(src, dst, length=4 * 1024 * 1024)


def set_unlimited(api, torrent):
    fields = {"hashes": torrent["hash"], "ratioLimit": -1, "seedingTimeLimit": -1, "inactiveSeedingTimeLimit": -1}
    for minimum, field, parameter in (((5, 2), "share_limit_action", "shareLimitAction"), ((5, 3), "share_limits_mode", "shareLimitsMode")):
        if getattr(api, "version", (0, 0)) >= minimum:
            if not isinstance(torrent.get(field), str) or not torrent[field]:
                raise RuntimeError("Required current share-limit settings unavailable")
            fields[parameter] = torrent[field]
    api.post("torrents/setShareLimits", **fields)


def tracker_health(api, torrent_hash):
    real = [t for t in api.request("torrents/trackers?hash=" + torrent_hash) if t.get("tier", -1) >= 0]
    return bool(real) and all(t.get("status") == 2 and not t.get("msg") for t in real)


def current(api, torrent_hash):
    rows = api.request("torrents/info?hashes=" + torrent_hash)
    return next((t for t in rows if t["hash"].lower() == torrent_hash.lower()), None)


def same_recovery_incarnation(entry, torrent):
    added_on = entry.get("restored_added_on")
    return bool(torrent) and isinstance(added_on, int) and added_on > 0 and torrent.get("added_on") == added_on


def release_recovery_hold(api, entry, torrent):
    if has_manual_ignore_tag(torrent):
        raise ValueError("manual-excluded")
    category = torrent.get("category")
    expected_category = category
    if category == RECOVERY_CATEGORY and entry.get("category_known", True):
        expected_category = entry["category"]
        api.post("torrents/setCategory", hashes=entry["hash"], category=expected_category)
    elif category not in (RECOVERY_CATEGORY, entry["category"]):
        raise ValueError("recovery-category-changed")
    verified = current(api, entry["hash"])
    if not verified or verified.get("added_on") != torrent.get("added_on") or verified.get("category") != expected_category:
        raise ValueError("recovery-hold-unconfirmed")
    if has_manual_ignore_tag(verified):
        raise ValueError("manual-excluded")
    if not has_tag(entry.get("original_tags", ""), HOLD_TAG) and has_tag(verified.get("tags", ""), HOLD_TAG):
        api.post("torrents/removeTags", hashes=entry["hash"], tags=HOLD_TAG)
        final = current(api, entry["hash"])
        if (not final or final.get("added_on") != torrent.get("added_on") or final.get("category") != expected_category
                or has_tag(final.get("tags", ""), HOLD_TAG)):
            raise ValueError("recovery-hold-unconfirmed")
    entry["hold_released"] = True


def storage_reserve(settings, save_path, minimum):
    reserve = minimum
    for monitor in settings.get("FreeSpace", []):
        root = monitor.get("Path", "").rstrip("/")
        if not monitor.get("Enabled") or not (save_path == root or save_path.startswith(root + "/")):
            continue
        parsed = re.fullmatch(r"([0-9]+)([KMGT]?)", str(monitor["Limit"]).strip().upper())
        if not parsed:
            raise ValueError("Invalid configured storage reserve")
        reserve = max(reserve, int(parsed[1]) * 1024 ** ("KMGT".index(parsed[2]) + 1 if parsed[2] else 0))
    return reserve


def apply_plan(config, plan, manifest, library_roots=(), reserve=50 * 1024**3, stage_only=False):
    if any(c.get("Maintenance", {}).get("Enabled", False) or c.get("CategorySeeding", {}).get("RemoveTorrent") != -1 for c in clients(config).values()):
        raise RuntimeError("Hold client maintenance and set client RemoveTorrent=-1 before recovery")
    if any(v.get("Managed", True) for k, v in config.items() if is_arr(k) and isinstance(v, dict)):
        raise RuntimeError("Hold Arr workers before recovery")
    settings_by_client = clients(config)
    apis = {name: Client(value) for name, value in settings_by_client.items()}
    for entry in plan["entries"]:
        if entry["status"] not in ("ready", "missing-content", "added-stopped", "checking", "waiting-tracker", "queued", "seeding", "recheck-unconfirmed", "error"):
            continue
        api = apis[entry["client"]]
        try:
            torrent = current(api, entry["hash"])
            if torrent and has_manual_ignore_tag(torrent):
                entry["status"] = "manual-excluded"
                continue
            local_path(entry["save_path"], plan["client_root"], plan["data_root"])
            raw = Path(entry["metadata_path"]).read_bytes()
            meta = metadata(raw)
            if entry["hash"] not in (meta["hash"], meta.get("v2_hash")) or meta["digest"] != entry["metadata_digest"] or not meta["private"]:
                raise ValueError("metadata-identity-changed")
            if torrent and not entry.get("managed_by_recovery") and torrent["state"] not in ("missingFiles", "error", "stoppedDL", "pausedDL", "stoppedUP", "pausedUP"):
                entry["status"] = "already-running"
                continue
            if entry.get("managed_by_recovery") and "restored_added_on" in entry and not same_recovery_incarnation(entry, torrent):
                raise ValueError("recovery-incarnation-changed")
            if torrent and entry.get("managed_by_recovery"):
                if entry.get("hold_released"):
                    if torrent["state"] not in ("stalledUP", "uploading", "forcedUP"):
                        entry["status"] = "recovered"
                    continue
                if torrent["state"] == "queuedUP":
                    entry["status"] = "queued"
                    continue
                if torrent["state"] in ("stalledUP", "uploading", "forcedUP"):
                    if not stage_only and same_recovery_incarnation(entry, torrent) and torrent.get("progress") == 1 and tracker_health(api, entry["hash"]):
                        release_recovery_hold(api, entry, torrent)
                        entry["status"] = "seeding"
                    else:
                        entry["status"] = "waiting-tracker"
                    continue
            if not torrent:
                categories = api.request("torrents/categories")
                if RECOVERY_CATEGORY not in categories:
                    api.post("torrents/createCategory", category=RECOVERY_CATEGORY, savePath=plan["client_root"] + "/" + RECOVERY_CATEGORY)
                api.add_stopped(raw, entry.get("data_save_path", entry["save_path"]))
                entry["managed_by_recovery"] = True
                entry["status"] = "added-stopped"
                atomic_json(manifest, plan)
                deadline = time.monotonic() + 15
                torrent = current(api, entry["hash"])
                while torrent is None and time.monotonic() < deadline:
                    time.sleep(.25)
                    torrent = current(api, entry["hash"])
                if torrent is None:
                    raise RuntimeError("Client did not confirm the added torrent")
                if torrent["state"] not in ("stoppedDL", "stoppedUP", "pausedDL", "pausedUP", "checkingResumeData", "checkingDL", "checkingUP"):
                    api.post("torrents/stop", hashes=entry["hash"])
                    raise RuntimeError("Client did not preserve the requested stopped state")
            elif not entry.get("managed_by_recovery"):
                entry["original_auto_tmm"] = torrent.get("auto_tmm")
                api.post("torrents/stop", hashes=entry["hash"])
                api.post("torrents/setAutoManagement", hashes=entry["hash"], enable="false")
                confirmed = current(api, entry["hash"])
                if confirmed is None or confirmed.get("auto_tmm") is not False:
                    raise RuntimeError("Manual data placement was not confirmed")
                if RECOVERY_CATEGORY not in api.request("torrents/categories"):
                    api.post("torrents/createCategory", category=RECOVERY_CATEGORY, savePath=plan["client_root"] + "/" + RECOVERY_CATEGORY)
                api.post("torrents/setCategory", hashes=entry["hash"], category=RECOVERY_CATEGORY)
                api.post("torrents/addTags", hashes=entry["hash"], tags=HOLD_TAG)
                entry["managed_by_recovery"] = True
                atomic_json(manifest, plan)
            if "original_limits" not in entry:
                entry["original_limits"] = {k: torrent.get(k) for k in ("ratio_limit", "seeding_time_limit", "inactive_seeding_time_limit")}
                entry["restored_added_on"] = torrent.get("added_on")
                atomic_json(manifest, plan)
            pending_recheck = entry["status"] == "checking" and (
                entry.get("recheck_observed", False) or torrent["state"] in CHECKING_STATES
            )
            if not pending_recheck:
                destination = entry.get("data_save_path", entry["save_path"])
                local_path(destination, plan["client_root"], plan["data_root"])
                torrent = current(api, entry["hash"])
                if not same_recovery_incarnation(entry, torrent) or torrent.get("auto_tmm") is not False:
                    raise ValueError("recovery-placement-unconfirmed")
                if has_manual_ignore_tag(torrent):
                    raise ValueError("manual-excluded")
                if PurePosixPath(torrent["save_path"]) != PurePosixPath(destination):
                    if torrent["state"] not in ("missingFiles", "error", "stoppedDL", "pausedDL", "stoppedUP", "pausedUP"):
                        raise ValueError("recovery-placement-requires-stopped-torrent")
                    for file in meta["files"]:
                        source_file = local_path(str(PurePosixPath(torrent["save_path"], file["path"])),
                                                 plan["client_root"], plan["data_root"])
                        target_file = local_path(str(PurePosixPath(destination, file["path"])),
                                                 plan["client_root"], plan["data_root"])
                        if source_file.exists() and target_file.exists() and not source_file.samefile(target_file):
                            raise ValueError("recovery-placement-conflicts-with-existing-file")
                    entry["status"] = "added-stopped"
                    entry["recheck_observed"] = False
                    atomic_json(manifest, plan)
                    api.post("torrents/setLocation", hashes=entry["hash"], location=destination)
                    deadline = time.monotonic() + 15
                    while True:
                        torrent = current(api, entry["hash"])
                        if not same_recovery_incarnation(entry, torrent) or torrent.get("auto_tmm") is not False:
                            raise ValueError("recovery-placement-changed")
                        if has_manual_ignore_tag(torrent):
                            raise ValueError("manual-excluded")
                        if PurePosixPath(torrent["save_path"]) == PurePosixPath(destination):
                            break
                        if time.monotonic() >= deadline:
                            raise RuntimeError("Client did not confirm the requested save path")
                        time.sleep(.25)
                required_reserve = storage_reserve(settings_by_client[entry["client"]], destination, reserve)
                stage_library_files(entry, plan, library_roots, required_reserve, meta)
                set_unlimited(api, torrent)
            if stage_only:
                if not pending_recheck:
                    entry["status"] = "missing-content" if entry.get("missing_files") else "added-stopped"
                continue
            if entry.get("missing_files"):
                entry["status"] = "missing-content"
                continue
            if entry["status"] not in ("waiting-tracker", "queued", "seeding"):
                checking_seen = bool(pending_recheck)
                if checking_seen:
                    entry["recheck_observed"] = True
                    atomic_json(manifest, plan)
                else:
                    entry["status"] = "checking"
                    entry["recheck_observed"] = False
                    atomic_json(manifest, plan)
                    api.post("torrents/recheck", hashes=entry["hash"])
                requested_at = time.monotonic()
                while time.monotonic() < requested_at + 600:
                    torrent = current(api, entry["hash"])
                    if not same_recovery_incarnation(entry, torrent):
                        raise ValueError("recovery-incarnation-changed")
                    if has_manual_ignore_tag(torrent):
                        raise ValueError("manual-excluded")
                    checking = torrent["state"] in CHECKING_STATES
                    if checking and not checking_seen:
                        checking_seen = entry["recheck_observed"] = True
                        atomic_json(manifest, plan)
                    if checking_seen and not checking:
                        break
                    if not checking_seen and time.monotonic() - requested_at > 20:
                        entry["status"] = "recheck-unconfirmed"
                        break
                    time.sleep(.25 if not checking_seen else 2)
                else:
                    entry["status"] = "checking"
                    continue
                if not checking_seen:
                    continue
                api.post("torrents/stop", hashes=entry["hash"])
                if not torrent or torrent.get("progress", 0) < 1:
                    entry["status"] = "missing-content"
                    entry["verified_progress"] = torrent.get("progress", 0) if torrent else 0
                    continue
                entry["status"] = "waiting-tracker"
            # No download may start: all files must still be present and fully checked.
            torrent = current(api, entry["hash"])
            if not same_recovery_incarnation(entry, torrent):
                raise ValueError("recovery-incarnation-changed")
            if has_manual_ignore_tag(torrent):
                raise ValueError("manual-excluded")
            if torrent.get("progress", 0) < 1:
                entry["status"] = "missing-content"
                continue
            # DNS must already work for another torrent on each configured tracker host.
            live = api.request("torrents/info")
            witnesses = [t for t in live if t["hash"] != entry["hash"] and any(matches(host(t.get("tracker", "")), h) for h in meta["hosts"])]
            if not any(tracker_health(api, t["hash"]) for t in witnesses[:3]):
                entry["status"] = "waiting-tracker"
                continue
            api.post("torrents/start", hashes=entry["hash"])
            time.sleep(2)
            started = current(api, entry["hash"])
            if started and started["state"] == "queuedUP":
                entry["status"] = "queued"
                continue
            announce_deadline = time.monotonic() + 30
            while not tracker_health(api, entry["hash"]) and time.monotonic() < announce_deadline:
                responses = api.request("torrents/trackers?hash=" + entry["hash"])
                if any(t.get("status") == 4 and t.get("msg") for t in responses if t.get("tier", -1) >= 0):
                    break
                time.sleep(2)
            if not tracker_health(api, entry["hash"]):
                api.post("torrents/stop", hashes=entry["hash"])
                entry["status"] = "waiting-tracker"
                continue
            torrent = current(api, entry["hash"])
            if not same_recovery_incarnation(entry, torrent) or torrent.get("progress") != 1:
                raise ValueError("recovery-incarnation-changed")
            if torrent["state"] == "queuedUP":
                entry["status"] = "queued"
            elif torrent["state"] in ("stalledUP", "uploading", "forcedUP"):
                release_recovery_hold(api, entry, torrent)
                entry["status"] = "seeding"
            else:
                entry["status"] = "waiting-tracker"
        except Exception as error:
            if str(error) == "manual-excluded":
                entry["status"] = "manual-excluded"
                continue
            # Never print exception text: HTTP errors may include private announce URLs.
            entry["status"] = "error"
            entry["error"] = type(error).__name__
            if str(error) in {"storage-reserve", "destination-conflict", "metadata-identity-changed",
                              "recovery-incarnation-changed", "recovery-category-changed", "recovery-hold-unconfirmed"}:
                entry["blocker"] = str(error)
            elif isinstance(error, urllib.error.HTTPError):
                entry["blocker"] = "client-http-" + str(error.code)
            elif isinstance(error, OSError):
                entry["blocker"] = "filesystem-error-" + str(error.errno)
            else:
                entry["blocker"] = "client-or-verification-error"
        finally:
            atomic_json(manifest, plan)
        print(entry["hash"], entry["status"], flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--plan", action="store_true")
    mode.add_argument("--apply", action="store_true")
    parser.add_argument("--config", required=True, type=Path)
    parser.add_argument("--database", type=Path)
    parser.add_argument("--archive", type=Path)
    parser.add_argument("--data-root", type=Path)
    parser.add_argument("--client-root", default="/torrents")
    parser.add_argument("--manifest", required=True, type=Path)
    parser.add_argument("--workers", type=int, default=12)
    parser.add_argument("--library-root", action="append", type=Path, default=[])
    parser.add_argument("--stage-only", action="store_true", help="Restore metadata and reusable data stopped; defer checks and all starts")
    parser.add_argument("--reserve-gib", type=float, default=50)
    args = parser.parse_args()
    os.umask(0o077)
    config = tomllib.loads(args.config.read_text(encoding="utf-8-sig"))
    if args.plan:
        if not all((args.database, args.archive, args.data_root)):
            parser.error("--plan requires --database, --archive and --data-root")
        args.manifest.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
        if not args.archive.is_dir() or not args.data_root.is_dir():
            parser.error("Archive and data root must be readable directories")
        index = index_archive(args.archive, args.manifest.with_suffix(".index.sqlite"), args.workers)
        plan = make_plan(config, args.database, index, args.data_root, args.client_root)
        plan = find_library_sources(plan, args.library_root)
        atomic_json(args.manifest, plan)
    else:
        plan = json.loads(args.manifest.read_text())
        if plan.get("version") != 1:
            parser.error("Unsupported manifest version")
        if not args.data_root or str(args.data_root.resolve()) != str(Path(plan["data_root"]).resolve()) or args.client_root != plan["client_root"]:
            parser.error("--apply requires the same explicit --data-root and --client-root as planning")
        apply_plan(config, plan, args.manifest, args.library_root, int(args.reserve_gib * 1024**3), args.stage_only)
    print(json.dumps({"entries": len(plan["entries"]), "states": {s: sum(e["status"] == s for e in plan["entries"]) for s in sorted({e["status"] for e in plan["entries"]})}}), flush=True)


if __name__ == "__main__":
    main()

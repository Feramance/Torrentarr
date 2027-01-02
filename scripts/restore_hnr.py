#!/usr/bin/env python3
"""Plan/apply private-tracker recovery using original metadata and existing files only.

No replacement downloads, force-starts, torrent deletion, or tracker URL rewriting.
The manifest/index must live in a private directory outside version control.
"""
import argparse
import concurrent.futures
import hashlib
import http.cookiejar
import ipaddress
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import socket
import sqlite3
import ssl
import time
import tomllib
import unicodedata
import urllib.error
import urllib.parse
import urllib.request

MANUAL_IGNORE_TAGS = ("torrentarr-ignored", "qBitrr-ignored")
HOLD_TAG = "torrentarr-recovery-hold"
RECOVERY_CATEGORY = "hnr-recovery"
PIECE_CHECK_STATES = ("checkingDL", "checkingUP")
CHECKING_STATES = ("checkingResumeData", *PIECE_CHECK_STATES)
PAUSED_STATES = ("stoppedDL", "pausedDL", "stoppedUP", "pausedUP")
STOPPED_STATES = ("missingFiles", "error", *PAUSED_STATES)
SEEDING_STATES = ("stalledUP", "uploading", "forcedUP")
MANIFEST_VERSION = 2
# Increment whenever metadata parsing or validation changes.
ARCHIVE_INDEX_VERSION = 1
APPLY_STATES = ("ready", "missing-content", "added-stopped", "checking", "waiting-tracker", "queued", "seeding", "recheck-unconfirmed", "waiting-native-check", "error")


def require_durable_publication():
    if os.name != "posix" or not hasattr(os, "O_DIRECTORY"):
        raise OSError("Recovery requires durable POSIX directory synchronization")


def atomic_json(path, value):
    require_durable_publication()
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    temp = path.with_suffix(path.suffix + ".tmp")
    fd = os.open(temp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as out:
        json.dump(value, out, indent=2)
        out.flush()
        os.fsync(out.fileno())
    os.replace(temp, path)
    # The receipt is not durably published until the directory entry is synchronized.
    directory = os.open(path.parent, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(directory)
    finally:
        os.close(directory)


def host(value):
    try:
        address = value.strip()
        uri = urllib.parse.urlsplit(address if "://" in address else "https://" + address)
        if uri.scheme not in ("http", "https", "udp") or not uri.hostname:
            return ""
        _ = uri.port  # Reject a malformed authority before using its host.
        # urllib.hostname lowercases in context (Greek final sigma), unlike IDNA's
        # per-codepoint case mapping. Preserve the raw authority's hostname until normalization.
        authority = uri.netloc.rsplit("@", 1)[-1]
        if authority.startswith("["):
            match = re.fullmatch(r"\[([^\]]+)\](?::[0-9]+)?", authority)
            if not match:
                return ""
            name = match[1]
        else:
            name, colon, port = authority.partition(":")
            if colon and not re.fullmatch(r"[0-9]+", port):
                return ""
        if ":" in name:
            ip = ipaddress.IPv6Address(name)
            if ip.ipv4_mapped is not None:
                return (f"::ffff:{ip.ipv4_mapped}" + (f"%{ip.scope_id}" if ip.scope_id else "")).lower()
            return str(ip).lower()
        try:
            return str(ipaddress.IPv4Address(socket.inet_aton(name)))
        except OSError:
            pass
        # Uri.IdnHost uses non-transitional IDN normalization; Python's IDNA2003
        # codec would collapse distinct hostnames such as faß.example and fass.example.
        normalized = unicodedata.normalize("NFKC", name.replace("\u00ad", "")).replace("。", ".")
        normalized = unicodedata.normalize("NFC", "".join(ch.lower() for ch in normalized)).removesuffix(".")
        labels = normalized.split(".")
        if any(not label or any(not (ch.isascii() and (ch.isalnum() or ch in "-_") or
                                       not ch.isascii() and unicodedata.category(ch)[0] in "LMNSP") for ch in label) for label in labels):
            return ""
        # Fail closed for contextual/control characters without a standard-library IDNA validator.
        encoded = [label if label.isascii() else "xn--" + label.encode("punycode").decode("ascii") for label in labels]
        return ".".join(encoded) if all(len(label) <= 63 for label in encoded) else ""
    except (ValueError, UnicodeError, AttributeError):
        return ""


def alias_host(value):
    if not isinstance(value, str):
        return ""
    name = value.strip()
    if not name or any(ch.isspace() or ch in "/@?#" for ch in name) or (":" in name and not re.fullmatch(r"\[[^\]]+\]", name)):
        return ""
    normalized = host(name)
    return normalized if normalized and not any(label.startswith("-") for label in normalized.split(".")) else ""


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
    urls = [top[b"announce"]] if b"announce" in top else []
    announce_list = top.get(b"announce-list", [])
    if not isinstance(announce_list, list):
        raise ValueError("Invalid archive tracker authority")
    for tier in announce_list:
        urls.extend(tier if isinstance(tier, list) else [tier])
    if any(not isinstance(url, bytes) or not real_tracker_url(url.decode("utf-8")) for url in urls):
        raise ValueError("Invalid archive tracker authority")
    hosts = sorted({host(url.decode("utf-8")) for url in urls})
    return {"hash": hashlib.sha256(encoded).hexdigest()[:40] if info.get(b"meta version") == 2 and b"pieces" not in info else hashlib.sha1(encoded).hexdigest(), "v2_hash": hashlib.sha256(encoded).hexdigest() if info.get(b"meta version") == 2 else None,
            "digest": hashlib.sha256(raw).hexdigest(), "name": name, "private": info.get(b"private") == 1,
            "hosts": hosts, "files": files, "piece_length": info.get(b"piece length", 0), "pieces": info.get(b"pieces", b"")}


def native_client_address(config):
    value = config.get("Host")
    port = config.get("Port", 8080)
    if not isinstance(value, str) or not value.isascii() or type(port) is not int or not 1 <= port <= 65535:
        raise ValueError("Unsupported recovery client Host or Port")
    match = re.fullmatch(r"(?:(https?)://)?([A-Za-z0-9.-]+)", value, re.ASCII | re.IGNORECASE)
    if not match:
        # The C# client appends :Port to the raw Host; path and embedded port forms are not equivalent.
        raise ValueError("Unsupported recovery client Host; configure a plain ASCII DNS hostname or canonical IPv4 address and separate Port")
    scheme = (match[1] or "http").lower()
    name = match[2].lower()
    try:
        if str(ipaddress.IPv4Address(name)) != name:
            raise ValueError("Unsupported recovery client IPv4 form")
    except ipaddress.AddressValueError:
        labels = name.split(".")
        if len(name) > 253 or not all(re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", label) for label in labels) or not labels[-1][0].isalpha():
            raise ValueError("Unsupported recovery client Host") from None
    return scheme, name, port


def client_base(config):
    scheme, host_name, port = native_client_address(config)
    return f"{scheme}://{host_name}:{port}/api/v2/"


def native_endpoint_binding(config):
    # Match .NET Uri.GetComponents(SchemeAndServer | Path, UriEscaped) for the restricted host shape above.
    scheme, host_name, port = native_client_address(config)
    endpoint = f"{scheme}://{host_name}"
    if port != (443 if scheme == "https" else 80):
        endpoint += ":" + str(port)
    return hashlib.sha256(("qbittorrent|" + endpoint).encode()).hexdigest().upper()


def client_binding(config):
    mode = config.get("AuthMode", "legacy")
    if mode not in ("legacy", "api-key"):
        raise ValueError("Unknown client authentication mode")
    # The private manifest contains only the digest, never the connection credentials.
    credentials = [config.get("UserName", ""), config.get("Password", "")] if mode == "legacy" else [config["APIKey"]]
    return hashlib.sha256(json.dumps([client_base(config), mode, credentials, bool(config.get("SkipTLSVerify"))]).encode()).hexdigest()


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def unique_json_fields(pairs):
    fields = dict(pairs)
    if len(fields) != len(pairs):
        raise ValueError("Ambiguous JSON fields")
    return fields


class Client:
    def __init__(self, config):
        self.base = client_base(config)
        jar = http.cookiejar.CookieJar()
        handlers = [urllib.request.HTTPCookieProcessor(jar), NoRedirect()]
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
        return json.loads(body, object_pairs_hook=unique_json_fields) if json_response else body

    def post(self, endpoint, **data):
        if self.version < (5, 0):
            endpoint = {"torrents/stop": "torrents/pause", "torrents/start": "torrents/resume"}.get(endpoint, endpoint)
        return self.request(endpoint, data, json_response=False)

    def add_stopped(self, raw, save_path, recovery_tag):
        boundary = "hnr-" + os.urandom(12).hex()
        body = bytearray()
        fields = {"savepath": save_path, "category": RECOVERY_CATEGORY, "tags": HOLD_TAG + "," + recovery_tag,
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
    return re.fullmatch(r"(?:radarr|sonarr|lidarr|readarr)(?:-[A-Za-z0-9_-]*)?", name, re.ASCII | re.IGNORECASE) is not None


def arr_instances(config):
    result = {}
    for key, value in config.items():
        if not is_arr(key):
            if re.match(r"(?:radarr|sonarr|lidarr|readarr)(?:-|$)", key.strip(), re.ASCII | re.IGNORECASE):
                raise ValueError("Invalid Arr instance ID in recovery configuration")
            continue
        if key.lower() in result:
            raise ValueError("Duplicate Arr instance ID in recovery configuration")
        if not isinstance(value, dict):
            raise ValueError("Arr instance configuration must be a table")
        result[key.lower()] = value
    return result


def normalized_category(value):
    return "/".join(part.strip() for part in value.split("/") if part.strip())


def arr_category_owner(category, arrs, client, settings):
    # Native categories remain case-sensitive; the deepest configured owner wins.
    if not category or category in (settings.get("FailedCategory", "failed"), settings.get("RecheckCategory", "recheck")):
        return None
    arr_categories = {key: normalized_category(arr.get("Category", "")) for key, arr in arrs.items()}
    candidates = [(path, key) for key, path in arr_categories.items() if path and (category == path or (
        arrs[key].get("MatchSubcategories", client.get("MatchSubcategories", False)) and category.startswith(path + "/")))]
    for value in client.get("ManagedCategories", []):
        path = normalized_category(value)
        if path and path not in arr_categories.values() and (category == path or (
                client.get("MatchSubcategories", False) and category.startswith(path + "/"))):
            candidates.append((path, None))
    if not candidates:
        return None
    path, owner = max(candidates, key=lambda item: len(item[0]))
    if owner is None or sum(value.casefold() == path.casefold() for value in arr_categories.values()) != 1:
        return None
    return owner


def recovery_id_key(value):
    # Python's full Unicode casing expands identifiers that .NET OrdinalIgnoreCase keeps distinct.
    # A one-off recovery must not approximate persisted client identity.
    if not isinstance(value, str) or not value.isascii() or not value.strip() or "|" in value:
        raise ValueError("Recovery requires nonempty ASCII instance IDs without the persisted delimiter")
    return value.lower()


def validate_tracker_scope_ids(config):
    rules = config.get("Trackers", [])
    if not isinstance(rules, list):
        raise ValueError("Recovery tracker rules must be an array")
    for rule in rules:
        if not isinstance(rule, dict):
            raise ValueError("Recovery tracker rule must be a table")
        aliases = rule.get("Aliases", [])
        if not isinstance(aliases, list) or any(not alias_host(alias) for alias in aliases):
            raise ValueError("Recovery tracker aliases must be an array of hostnames")
        normalized_aliases = [alias_host(alias) for alias in aliases]
        if len(set(normalized_aliases)) != len(normalized_aliases) or host(rule.get("URI", "")) in normalized_aliases:
            raise ValueError("Recovery tracker aliases must be unique and distinct from URI")
        for field in ("ClientIds", "ArrInstances"):
            ids = rule.get(field, [])
            if not isinstance(ids, list):
                raise ValueError("Recovery tracker scope must be an array")
            for id in ids:
                recovery_id_key(id)


def clients(config):
    tables = [value for key, value in config.items() if isinstance(key, str) and key.isascii() and key.lower() == "torrentclient"]
    if len(tables) > 1:
        raise ValueError("Duplicate TorrentClient table in recovery configuration")
    canonical = tables[0] if tables else {}
    if not isinstance(canonical, dict):
        raise ValueError("TorrentClient must be a table")
    result = {}
    identities = set()
    legacy = [(k, v) for k, v in config.items() if isinstance(k, str) and re.match(r"qbit(?:-|$)", k, re.ASCII | re.IGNORECASE)]
    for key, value in [*canonical.items(), *legacy]:
        identity = recovery_id_key(key)
        if identity in identities:
            raise ValueError("Duplicate torrent client ID in recovery configuration")
        if not isinstance(value, dict):
            raise ValueError("Torrent client configuration must be a table")
        identities.add(identity)
        result[key] = value
    validate_tracker_scope_ids(config)
    active = {k: v for k, v in result.items() if not v.get("Disabled") and v.get("Type", "qbittorrent").lower() == "qbittorrent"}
    for settings in active.values():
        native_client_address(settings)
    return active


def index_archive(directory, database, workers):
    db = sqlite3.connect(database)
    db.execute("pragma journal_mode=WAL")
    # Invalidate old parser results atomically; an interrupted rebuild can reuse only new rows.
    db.execute("begin immediate")
    version = db.execute("pragma user_version").fetchone()[0]
    if version > ARCHIVE_INDEX_VERSION:
        db.close()
        raise ValueError("Cannot read newer archive metadata index")
    db.execute("create table if not exists metadata(path text primary key, stamp integer, size integer, data text)")
    if version != ARCHIVE_INDEX_VERSION:
        db.execute("delete from metadata")
        db.execute(f"pragma user_version={ARCHIVE_INDEX_VERSION}")
    db.commit()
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
            # Missing or malformed cached host evidence must never authorize recovery.
            if not all(isinstance(name, str) and name for name in value.get("hosts", [])):
                continue
            value["metadata_path"] = path
            for h in (value["hash"], value.get("v2_hash")):
                if h:
                    key = h.lower()
                    previous = result.get(key)
                    if previous is None:
                        result[key] = value
                    elif previous.get("digest") != value["digest"]:
                        # An info hash excludes announce URLs and credentials. Do not select one
                        # of several different raw metadata files for another client's recovery.
                        result[key] = {"ambiguous": True, "name": value["name"],
                                       "hosts": sorted(set(previous["hosts"]) | set(value["hosts"]))}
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


def reject_environment_overrides():
    # This one-off tool reads TOML, not the Host's runtime overrides. Do not silently diverge.
    relevant = {"OVERRIDES_SEARCH_ONLY", "OVERRIDES_PROCESSING_ONLY", "SETTINGS_AUTO_PAUSE_RESUME",
                "SETTINGS_COMPLETED_DOWNLOAD_FOLDER", "SETTINGS_FREE_SPACE", "SETTINGS_FREE_SPACE_FOLDER",
                "SETTINGS_TAGLESS", "SETTINGS_FAILED_CATEGORY", "SETTINGS_RECHECK_CATEGORY"}
    active = sorted(name for name, value in os.environ.items() if value and (
        name.startswith(("TORRENTARR_CLIENT_", "TORRENTARR_QBIT_", "QBITRR_QBIT_"))
        or any(name == prefix + item for prefix in ("TORRENTARR_", "QBITRR_") for item in relevant)))
    if active:
        raise ValueError("Recovery requires explicit TOML without runtime overrides: " + ", ".join(active))


def client_tracker_rules(config, client_id, arrs):
    return [rule for rule in config.get("Trackers", []) if any(recovery_id_key(x) == recovery_id_key(client_id) for x in rule.get("ClientIds", []))
            or any(recovery_id_key(arr_id) in arrs for arr_id in rule.get("ArrInstances", []))]


def rule_matches(rule, actual):
    return matches(actual, host(rule.get("URI", ""))) or bool(actual) and actual in [alias_host(alias) for alias in rule.get("Aliases", [])]


def matched_tracker_rules(rules, hosts, category_owner):
    return [rule for rule in rules if any(rule_matches(rule, actual) for actual in hosts)
            and (not rule.get("ArrInstances") or category_owner in [recovery_id_key(arr_id) for arr_id in rule["ArrInstances"]])]


def matched_tracker_hosts(rules, hosts):
    return sorted({actual for actual in hosts if any(rule_matches(rule, actual) for rule in rules)})


def observed_tracker_hosts(api, torrent_hash):
    rows = read_tracker_rows(api, torrent_hash, legacy_identity=True)
    hosts = {host(row["url"]) for row in rows} if rows else set()
    return hosts if "" not in hosts else set()


def require_tracker_membership(api, torrent_hash, metadata_hosts):
    try:
        live_hosts = observed_tracker_hosts(api, torrent_hash)
    except (OSError, ValueError):
        raise ValueError("tracker-evidence-unconfirmed") from None
    metadata_hosts = tuple(metadata_hosts)
    if not live_hosts or not all(isinstance(name, str) and name for name in metadata_hosts):
        raise ValueError("tracker-evidence-unconfirmed")
    if live_hosts != set(metadata_hosts):
        raise ValueError("tracker-metadata-mismatch")


def native_binding(value):
    return value.upper() if isinstance(value, str) and re.fullmatch(r"[0-9A-Fa-f]{64}", value) else None


def protection_history_binding(kind, value):
    fingerprint = value.get("PolicyFingerprint")
    if not isinstance(fingerprint, str):
        return None
    # The key suffix is SHA256 of the entire policy/endpoint/announce fingerprint, not the endpoint itself.
    match = re.search(r":endpoint:([0-9A-Fa-f]{64}):announce:[0-9A-Fa-f]{64}$", fingerprint)
    if (not match or not fingerprint.startswith(("protection-v2:", "protection-v3:")) or native_binding(kind.rsplit(":", 1)[-1])
            != hashlib.sha256(fingerprint.encode()).hexdigest().upper()):
        return None
    return native_binding(match[1])


def history_record(kind, value):
    if not unambiguous_row(value):
        raise ValueError("Invalid or ambiguous recovery history evidence")
    record = {"added_on": value.get("AddedOn"), "endpoint": None}
    if kind == "native-limits" or kind.startswith("native-limits:"):
        ratio = value.get("PreviousRatioLimit")
        times = [value.get("PreviousTimeLimit"), value.get("PreviousInactiveTimeLimit")]
        if ratio is None and all(limit is None for limit in times):
            return None
        ratio_valid = ratio is None or type(ratio) in (int, float) and (ratio in (-2, -1) or 0 <= ratio <= 1.7976931348623157e308)
        times_valid = all(limit is None or type(limit) is int and -2 <= limit <= 2**63 - 1 for limit in times)
        if ratio_valid and times_valid and kind.startswith("native-limits:"):
            record["endpoint"] = native_binding(kind.split(":", 1)[1])
    elif kind.startswith("protection:"):
        parts = kind[len("protection:"):].rsplit(":", 1)
        if len(parts) != 2:
            return None
        record["tracker_host"] = parts[0]
        record["endpoint"] = protection_history_binding(kind, value)
    else:
        return None
    return record


def read_recovery_history(db_path):
    library, history, seen_history = {}, {}, set()
    db = sqlite3.connect(f"file:{Path(db_path).resolve()}?mode=ro", uri=True)
    try:
        db.execute("BEGIN")  # Keep library and maintenance provenance in the same read snapshot.
        columns = {row[1].lower() for row in db.execute("pragma table_info(torrentlibrary)")}
        evidence_columns = ",".join(column if column in columns else "NULL" for column in ("clientendpointbinding", "torrentaddedon", "clientcategory"))
        for client, h, category, binding, added_on, native_category in db.execute(
                "select qbitinstance,hash,category," + evidence_columns + " from torrentlibrary"):
            client_key = recovery_id_key(client)
            if not valid_hash(h):
                continue
            identity = (client_key, h.lower())
            if identity in library:
                raise ValueError("Ambiguous duplicate torrent library identity in recovery history")
            library[identity] = {"category": category, "endpoint": native_binding(binding), "added_on": added_on, "native_category": native_category}
        for key, data in db.execute("select Key,Data from torrentarr_maintenance_state where Key like '%|protection:%' or Key like '%|native-limits' or Key like '%|native-limits:%'"):
            if not isinstance(key, str):
                raise ValueError("Invalid recovery history key")
            parts = key.split("|", 2)
            client_key = recovery_id_key(parts[0])
            if len(parts) != 3 or not valid_hash(parts[1]):
                continue
            identity = (client_key, parts[1].lower())
            receipt_key = (*identity, parts[2])
            if receipt_key in seen_history:
                raise ValueError("Ambiguous duplicate recovery history identity")
            seen_history.add(receipt_key)
            record = history_record(parts[2], json.loads(data, object_pairs_hook=unique_json_fields))
            if record is not None:
                history.setdefault(identity, []).append(record)
    finally:
        db.close()
    return library, history


def matching_history(library_row, records, endpoint):
    # The uppercase maintenance key alone cannot distinguish every historical Unicode ID.
    # Require the raw ASCII library identity, its binding, and the same prior native incarnation.
    if not library_row or library_row["endpoint"] != endpoint or not positive_timestamp(library_row["added_on"]) or not isinstance(library_row["native_category"], str):
        return []
    return [record for record in records if record["endpoint"] == endpoint and positive_timestamp(record["added_on"])
            and record["added_on"] == library_row["added_on"]]


def make_plan(config, db_path, archive, data_root, client_root):
    reject_environment_overrides()
    arrs = arr_instances(config)
    configured_clients = clients(config)
    library, history = read_recovery_history(db_path)
    plan = {"version": MANIFEST_VERSION, "created": time.time(), "client_root": client_root, "data_root": str(data_root), "entries": [], "coverage": [],
            "client_bindings": {name: client_binding(settings) for name, settings in configured_clients.items()}}
    for client_id, settings in configured_clients.items():
        client_key = recovery_id_key(client_id)
        endpoint = native_endpoint_binding(settings)
        api = Client(settings)
        live = checked_inventory(api.request("torrents/info"))
        categories = api.request("torrents/categories")
        default_save = api.request("app/preferences").get("save_path", client_root)
        rules = client_tracker_rules(config, client_id, arrs)
        roots = {c.get("savePath", "") for c in categories.values() if c.get("savePath", "").startswith(client_root + "/")}
        roots.update(str(PurePosixPath(client_root, p.name)) for p in Path(data_root).iterdir() if p.is_dir() and p.name != "torrents")
        identities = {h for (name, h) in history if name == client_key} | set(live)
        counts = {r.get("Name", r.get("URI")): 0 for r in rules}
        for h in sorted(identities):
            meta = archive.get(h)
            torrent = live.get(h)
            identity = (client_key, h)
            library_row = library.get(identity)
            records = history.get(identity, [])
            verified_history = matching_history(library_row, records, endpoint)
            category = torrent.get("category", "") if torrent else library_row["native_category"] if verified_history else (library_row or {}).get("category") or ""
            archive_hosts = set(meta["hosts"]) if meta else set()
            history_hosts = {o["tracker_host"] for o in records if o.get("tracker_host")}
            verified_hosts = {o["tracker_host"] for o in verified_history if o.get("tracker_host")}
            # Native evidence belongs only to this client's incarnation; never append it to the shared archive.
            actual_hosts = set(archive_hosts if meta else history_hosts)
            if torrent and real_tracker_url(torrent.get("tracker")):
                actual_hosts.add(host(torrent["tracker"]))
            owner = arr_category_owner(category, arrs, settings, config.get("Settings", {}))
            matched = matched_tracker_rules(rules, actual_hosts, owner)
            if not matched:
                continue
            for rule in matched:
                counts[rule.get("Name", rule.get("URI"))] = counts.get(rule.get("Name", rule.get("URI")), 0) + 1
            # Running torrents do not need re-adding, moving, checking, or restarting.
            manually_excluded = torrent and has_manual_ignore_tag(torrent)
            if torrent and not manually_excluded and torrent["state"] not in STOPPED_STATES:
                continue
            save = torrent.get("save_path") if torrent else categories.get(category, {}).get("savePath")
            if not save:
                save = str(PurePosixPath(client_root, category)) if category else default_save
            archive_matched = matched_tracker_hosts(matched, archive_hosts)
            entry = {"client": client_id, "hash": h, "trackers": sorted({r.get("Name", r.get("URI")) for r in matched}),
                     "matched_tracker_hosts": archive_matched,
                     "category": category, "category_known": bool(torrent) or bool(verified_history), "save_path": save, "present": bool(torrent), "original_state": torrent.get("state") if torrent else None,
                     "original_tags": torrent.get("tags", "") if torrent else "", "original_added_on": torrent.get("added_on") if torrent else None, "status": "planned", "evidence": "live-stopped-or-missing" if torrent else "historical-unverified",
                     "metadata_path": meta.get("metadata_path") if meta else None, "metadata_digest": meta.get("digest") if meta else None,
                     "name": meta.get("name") if meta else torrent.get("name") if torrent else h}
            if not torrent and verified_history:
                entry["historical_endpoint"] = endpoint
                entry["historical_added_on"] = library_row["added_on"]
            if manually_excluded:
                entry["status"] = "manual-excluded"
            elif torrent and not valid_target(torrent):
                entry["status"] = "unknown-torrent-identity"
            elif not meta:
                entry["status"] = "missing-metadata"
            elif meta.get("ambiguous"):
                entry["status"] = "ambiguous-metadata"
            elif not archive_matched or not torrent and verified_hosts and not set(archive_matched).intersection(verified_hosts):
                entry["status"] = "tracker-metadata-mismatch"
            elif not torrent and not verified_history:
                entry["status"] = "historical-endpoint-unconfirmed"
            elif not save:
                entry["status"] = "unknown-save-path"
            elif torrent:
                try:
                    require_tracker_membership(api, h, archive_hosts)
                except ValueError as error:
                    entry["status"] = str(error)
            if entry["status"] == "planned":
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


def valid_hash(value):
    return isinstance(value, str) and re.fullmatch(r"(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})", value) is not None


def require_hash(value):
    if not valid_hash(value):
        raise ValueError("recovery-incarnation-changed")


def unambiguous_row(row):
    return isinstance(row, dict) and all(isinstance(key, str) for key in row) and len({key.lower() for key in row}) == len(row)


def exact_client_version(api):
    text = api.request("app/version", json_response=False)
    if not isinstance(text, bytes) or not re.fullmatch(rb"[vV]?[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?", text.strip()):
        return None
    version = tuple(int(part) for part in text.strip().lstrip(b"vV").split(b"."))
    return version if len(version) == 3 or version == (4, 1, 9, 1) else None


def real_tracker_url(value):
    if not isinstance(value, str) or not value or any(char.isspace() or ord(char) < 32 or ord(char) == 127 for char in value):
        return False
    try:
        address = urllib.parse.urlsplit(value)
        return bool(address.scheme in ("http", "https", "udp") and address.hostname and host(value)) and (address.port is None or 0 < address.port <= 65535)
    except ValueError:
        return False


def read_tracker_rows(api, torrent_hash, verified_version=None, legacy_identity=False):
    require_hash(torrent_hash)
    pseudo_urls = ("** [DHT] **", "** [PeX] **", "** [LSD] **")
    try:
        rows = api.request("torrents/trackers?hash=" + torrent_hash)
        if not isinstance(rows, list) or not all(unambiguous_row(row) for row in rows):
            return None
        # Stock 4.1.0–4.1.4 has real URLs but localized statuses and no tiers.
        # Identity-only staging may use verified legacy rows; health never may.
        if legacy_identity and rows and all(real_tracker_url(row.get("url")) and isinstance(row.get("status"), str)
                and isinstance(row.get("msg"), str) and all(key.lower() != "tier" for key in row) for row in rows):
            if len({row["url"] for row in rows}) != len(rows):
                return None
            version = verified_version if verified_version is not None else exact_client_version(api)
            if version is None or not (4, 1, 0) <= version <= (4, 1, 4):
                return None
            return read_tracker_rows(api, torrent_hash, version, legacy_identity=True) if verified_version is None else rows
        real = []
        seen = {}
        tiers = set()
        pseudo_tiers = set()
        for row in rows:
            url, status, message, tier = (row.get(key) for key in ("url", "status", "msg", "tier"))
            if not isinstance(message, str) or type(status) is not int:
                return None  # Localized legacy real statuses can never prove health.
            if url in pseudo_urls:
                if status not in (0, 2) or not (type(tier) is int and tier == -1 or tier == ""):
                    return None
                pseudo_tiers.add(tier)
            elif not real_tracker_url(url) or not (type(tier) is int and 0 <= tier <= 2**31 - 1 and 1 <= status <= 6):
                return None
            else:
                real.append(row)
            if (url, tier) in tiers or url in seen and seen[url] != (status, message):
                return None
            tiers.add((url, tier))
            seen[url] = (status, message)
        if "" in pseudo_tiers:
            if len(pseudo_tiers) != 1:
                return None
            version = verified_version if verified_version is not None else exact_client_version(api)
            if version is None or not (4, 1, 5) <= version <= (4, 3, 9):
                return None
            if verified_version is None:
                return read_tracker_rows(api, torrent_hash, version, legacy_identity=legacy_identity)
        return real
    except (ValueError, TypeError):
        return None


def trackers_healthy(rows, expected_hosts=(), exact=False):
    if not isinstance(rows, (list, tuple)) or not rows or not all(isinstance(row, dict) and type(row.get("status")) is int and row["status"] == 2
                           and row.get("msg") == "" and real_tracker_url(row.get("url")) for row in rows):
        return False
    expected_hosts = tuple(expected_hosts)
    if not all(isinstance(name, str) and name for name in expected_hosts):
        return False
    present = {host(row["url"]) for row in rows}
    expected = set(expected_hosts)
    return present == expected if exact else expected.issubset(present)


def tracker_health(api, torrent_hash, expected_hosts=(), exact=False):
    return trackers_healthy(read_tracker_rows(api, torrent_hash), expected_hosts, exact)


def checked_inventory(rows, require_action_evidence=False):
    if not isinstance(rows, list):
        raise ValueError("recovery-incarnation-changed")
    result = {}
    for row in rows:
        if (not unambiguous_row(row) or not valid_hash(row.get("hash")) or row["hash"].lower() in result
                or require_action_evidence and not valid_target(row)):
            raise ValueError("recovery-incarnation-changed")
        result[row["hash"].lower()] = row
    return result


def positive_timestamp(value):
    return type(value) is int and 0 < value <= 2**63 - 1


def valid_progress(value):
    return type(value) in (int, float) and 0 <= value <= 1


def valid_target(torrent):
    return (positive_timestamp(torrent.get("added_on")) and valid_progress(torrent.get("progress"))
            and all(isinstance(torrent.get(field), str) for field in ("category", "tags", "state", "save_path"))
            and bool(torrent["state"].strip()) and bool(torrent["save_path"].strip())
            and ("auto_tmm" not in torrent or type(torrent["auto_tmm"]) is bool))


def current(api, torrent_hash):
    require_hash(torrent_hash)
    key = torrent_hash.lower()
    rows = checked_inventory(api.request("torrents/info?hashes=" + torrent_hash), require_action_evidence=True)
    if not rows or len(rows) == 1 and key in rows:
        return rows.get(key)
    # Stock 4.1.0 ignores the query parameter; do not infer absence from a filtered mismatch.
    if exact_client_version(api) == (4, 1, 0):
        return checked_inventory(api.request("torrents/info"), require_action_evidence=True).get(key)
    raise ValueError("recovery-incarnation-changed")


def same_recovery_incarnation(entry, torrent):
    added_on = entry.get("restored_added_on")
    return bool(torrent) and positive_timestamp(added_on) and valid_target(torrent) and torrent["added_on"] == added_on


def healthy_witnesses(api, torrent_hash, expected_hosts):
    if not expected_hosts:
        return False
    live = checked_inventory(api.request("torrents/info"))
    for expected in expected_hosts:
        witnesses = [t for key, t in live.items() if key != torrent_hash.lower() and real_tracker_url(t.get("tracker"))
                     and host(t["tracker"]) == expected]
        if not any(tracker_health(api, witness["hash"], [expected]) for witness in witnesses[:3]):
            return False
    return True


def require_incarnation(api, entry):
    torrent = current(api, entry["hash"])
    if not same_recovery_incarnation(entry, torrent):
        raise ValueError("recovery-incarnation-changed")
    if has_manual_ignore_tag(torrent):
        raise ValueError("manual-excluded")
    return torrent


def placement_matches(entry, torrent):
    expected = entry.get("data_save_path", entry.get("save_path"))
    return (torrent.get("auto_tmm") is False and isinstance(expected, str) and bool(expected)
            and PurePosixPath(torrent["save_path"]) == PurePosixPath(expected))


def require_placement(api, entry, complete=False):
    torrent = require_incarnation(api, entry)
    if not placement_matches(entry, torrent) or complete and torrent["progress"] != 1:
        raise ValueError("recovery-placement-changed")
    return torrent


def recheck_receipt(torrent, observed):
    return {"added_on": torrent["added_on"], "save_path": str(PurePosixPath(torrent["save_path"])), "observed": observed}


def valid_recheck_receipt(receipt, torrent):
    return (isinstance(receipt, dict) and positive_timestamp(receipt.get("added_on"))
            and receipt["added_on"] == torrent["added_on"] and isinstance(receipt.get("save_path"), str)
            and bool(receipt["save_path"]) and type(receipt.get("observed")) is bool)


def reconcile_rechecks(entry, torrent):
    pending = entry.get("recheck_pending")
    verified = entry.get("recheck_verified")
    had_verified = "recheck_verified" in entry
    if "recheck_pending" in entry and had_verified:
        raise ValueError("recheck-unconfirmed")
    if "recheck_pending" in entry and (not valid_recheck_receipt(pending, torrent)
            or not placement_matches(entry, torrent) or pending["save_path"] != str(PurePosixPath(torrent["save_path"]))):
        raise ValueError("recheck-unconfirmed")
    if had_verified:
        if not valid_recheck_receipt(verified, torrent) or not verified["observed"]:
            raise ValueError("recheck-unconfirmed")
        # Do not destroy verified ownership or move files after an external placement change.
        # An explicit new destination is safe to recheck only from the known original placement.
        if torrent.get("auto_tmm") is not False or verified["save_path"] != str(PurePosixPath(torrent["save_path"])):
            raise ValueError("recovery-placement-changed")
        if not placement_matches(entry, torrent) or torrent["progress"] != 1:
            entry.pop("recheck_verified")
            verified = None
    if torrent["state"] in PIECE_CHECK_STATES:
        if not placement_matches(entry, torrent):
            raise ValueError("recheck-unconfirmed")
        # A fresh native check on this exact held placement supplies positive evidence;
        # never send another recheck while one is already active or pending.
        pending = recheck_receipt(torrent, True)
        entry["recheck_pending"] = pending
        entry.pop("recheck_verified", None)
        verified = None
    if pending is None and verified is None and not had_verified and ("recheck_observed" in entry
            or entry["status"] in ("checking", "recheck-unconfirmed", "waiting-tracker", "queued", "seeding")):
        raise ValueError("recheck-unconfirmed")  # Old display status is not a scope-bound receipt.
    return pending, verified


def post_to_incarnation(api, entry, endpoint, **fields):
    require_incarnation(api, entry)
    return api.post(endpoint, hashes=entry["hash"], **fields)


ADOPTION_STEPS = ("prepared", "stop", "automatic", "category", "tag")


def tag_set(tags):
    return {part.strip() for part in tags.split(",") if part.strip()}


def verify_adoption(entry, torrent):
    step = entry.get("adoption_step")
    original_tmm = entry.get("original_auto_tmm")
    if (step not in ADOPTION_STEPS or type(original_tmm) is not bool or not same_recovery_incarnation(entry, torrent)
            or torrent["save_path"] != entry["save_path"] or torrent["state"] not in STOPPED_STATES):
        raise ValueError("recovery-adoption-unconfirmed")
    stage = ADOPTION_STEPS.index(step)
    tmm = torrent.get("auto_tmm")
    category = torrent["category"]
    original_tags = tag_set(entry["original_tags"])
    tags = tag_set(torrent["tags"])
    if (type(tmm) is not bool or stage < 2 and tmm != original_tmm or stage == 2 and tmm not in (original_tmm, False) or stage > 2 and tmm is not False
            or stage < 3 and category != entry["category"] or stage == 3 and category not in (entry["category"], RECOVERY_CATEGORY)
            or stage > 3 and category != RECOVERY_CATEGORY or tags != original_tags and (stage < 4 or tags != original_tags | {HOLD_TAG})):
        raise ValueError("recovery-adoption-unconfirmed")


def adopt_existing(api, entry, torrent, plan, manifest):
    if "adoption_step" not in entry:
        if "original_limits" in entry or type(torrent.get("auto_tmm")) is not bool:
            raise ValueError("recovery-adoption-unconfirmed")
        entry["restored_added_on"] = entry["original_added_on"]
        entry["original_auto_tmm"] = torrent["auto_tmm"]
        entry["original_limits"] = {key: torrent.get(key) for key in ("ratio_limit", "seeding_time_limit", "inactive_seeding_time_limit")}
        entry["adoption_step"] = "prepared"
        atomic_json(manifest, plan)

    def observed():
        current_torrent = require_incarnation(api, entry)
        verify_adoption(entry, current_torrent)
        return current_torrent

    def admit(step):
        # Persist only forward transitions before dispatch; an unacknowledged reply may have applied.
        observed()
        entry["adoption_step"] = step
        atomic_json(manifest, plan)
        return observed()

    current_torrent = observed()
    if entry["adoption_step"] == "prepared":
        admit("stop")
        api.post("torrents/stop", hashes=entry["hash"])
        current_torrent = observed()
    if current_torrent["auto_tmm"] is not False:
        if admit("automatic")["auto_tmm"] is not False:
            api.post("torrents/setAutoManagement", hashes=entry["hash"], enable="false")
        current_torrent = observed()
        if current_torrent["auto_tmm"] is not False:
            raise ValueError("recovery-adoption-unconfirmed")
    if current_torrent["category"] != RECOVERY_CATEGORY:
        if RECOVERY_CATEGORY not in api.request("torrents/categories"):
            observed()
            api.post("torrents/createCategory", category=RECOVERY_CATEGORY, savePath=plan["client_root"] + "/" + RECOVERY_CATEGORY)
        if admit("category")["category"] != RECOVERY_CATEGORY:
            api.post("torrents/setCategory", hashes=entry["hash"], category=RECOVERY_CATEGORY)
        current_torrent = observed()
        if current_torrent["category"] != RECOVERY_CATEGORY:
            raise ValueError("recovery-adoption-unconfirmed")
    if not has_tag(current_torrent["tags"], HOLD_TAG):
        if not has_tag(admit("tag")["tags"], HOLD_TAG):
            api.post("torrents/addTags", hashes=entry["hash"], tags=HOLD_TAG)
        current_torrent = observed()
        if not has_tag(current_torrent["tags"], HOLD_TAG):
            raise ValueError("recovery-adoption-unconfirmed")
    entry["managed_by_recovery"] = True
    entry.pop("adoption_step")
    atomic_json(manifest, plan)
    return current_torrent


def claim_added_torrent(entry, torrent):
    # A unique tag recorded BEFORE the add is positive evidence even when its HTTP reply was lost.
    receipt = entry.get("add_pending") or {}
    added_on = torrent.get("added_on") if torrent else None
    if (not positive_timestamp(added_on) or not positive_timestamp(receipt.get("requested_at"))
            or added_on < receipt["requested_at"] or not isinstance(receipt.get("tag"), str)
            or not receipt["tag"].startswith(HOLD_TAG + "-") or not has_tag(torrent.get("tags"), receipt["tag"])
            or not has_tag(torrent.get("tags"), HOLD_TAG) or torrent.get("category") != RECOVERY_CATEGORY
            or torrent.get("save_path") != receipt.get("save_path") or torrent.get("auto_tmm") is not False
            or torrent.get("state") not in STOPPED_STATES + CHECKING_STATES):
        raise ValueError("recovery-add-unconfirmed")
    entry["restored_added_on"] = added_on
    entry["recovery_tag"] = receipt["tag"]
    entry["original_limits"] = {key: torrent.get(key) for key in ("ratio_limit", "seeding_time_limit", "inactive_seeding_time_limit")}
    entry["managed_by_recovery"] = True
    entry["status"] = "added-stopped"
    entry.pop("add_pending")


def release_recovery_hold(api, entry, torrent):
    if not same_recovery_incarnation(entry, torrent) or torrent["progress"] != 1:
        raise ValueError("recovery-incarnation-changed")
    if has_manual_ignore_tag(torrent):
        raise ValueError("manual-excluded")
    if torrent["state"] not in SEEDING_STATES:
        raise ValueError("recovery-hold-unconfirmed")
    if not placement_matches(entry, torrent):
        raise ValueError("recovery-placement-changed")
    # Category assignment can move data under automatic torrent management. Verify
    # the current manual placement immediately before and again after restoring it.
    torrent = require_placement(api, entry, complete=True)
    if torrent["state"] not in SEEDING_STATES:
        raise ValueError("recovery-hold-unconfirmed")
    category = torrent["category"]
    expected_category = category
    if category == RECOVERY_CATEGORY and entry.get("category_known", True):
        expected_category = entry["category"]
        api.post("torrents/setCategory", hashes=entry["hash"], category=expected_category)
    elif category not in (RECOVERY_CATEGORY, entry["category"]):
        raise ValueError("recovery-category-changed")
    verified = require_placement(api, entry, complete=True)
    if verified["category"] != expected_category or verified["state"] not in SEEDING_STATES:
        raise ValueError("recovery-hold-unconfirmed")
    tag = entry.get("recovery_tag")
    remove = [name for name in (HOLD_TAG, tag) if name and has_tag(verified["tags"], name)
              and not has_tag(entry.get("original_tags", ""), name)]
    if remove:
        latest = require_placement(api, entry, complete=True)
        if latest["category"] != expected_category or latest["state"] not in SEEDING_STATES or latest["tags"] != verified["tags"]:
            raise ValueError("recovery-hold-unconfirmed")
        api.post("torrents/removeTags", hashes=entry["hash"], tags=",".join(remove))
        final = require_placement(api, entry, complete=True)
        if final["category"] != expected_category or final["state"] not in SEEDING_STATES or any(has_tag(final["tags"], name) for name in remove):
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
    require_durable_publication()
    reject_environment_overrides()
    settings_by_client = {recovery_id_key(name): settings for name, settings in clients(config).items()}
    if any(c.get("Maintenance", {}).get("Enabled", False) or c.get("CategorySeeding", {}).get("RemoveTorrent") != -1 for c in settings_by_client.values()):
        raise RuntimeError("Hold client maintenance and set client RemoveTorrent=-1 before recovery")
    arrs = arr_instances(config)
    if any(v.get("Managed", True) for v in arrs.values()):
        raise RuntimeError("Hold Arr workers before recovery")
    if plan.get("version") != MANIFEST_VERSION or not isinstance(plan.get("client_bindings"), dict):
        raise ValueError("Unbound recovery manifest; create a fresh plan")
    bindings = {}
    for name, binding in plan["client_bindings"].items():
        key = recovery_id_key(name)
        if key in bindings:
            raise ValueError("Ambiguous duplicate recovery client binding")
        bindings[key] = binding
    if any(name not in settings_by_client or binding != client_binding(settings_by_client[name]) for name, binding in bindings.items()):
        raise ValueError("Recovery client identity changed; create a fresh plan")
    seen_entries = set()
    for entry in plan["entries"]:
        require_hash(entry.get("hash"))
        key = recovery_id_key(entry.get("client"))
        if key not in bindings:
            raise ValueError("Recovery client identity changed; create a fresh plan")
        identity = (key, entry["hash"].lower())
        if identity in seen_entries:
            raise ValueError("Ambiguous duplicate torrent recovery entry")
        seen_entries.add(identity)
    changed = False
    for entry in plan["entries"]:
        if entry["status"] in APPLY_STATES and entry.get("present") is False and not entry.get("managed_by_recovery") and not entry.get("add_pending"):
            settings = settings_by_client[recovery_id_key(entry["client"])]
            if native_binding(entry.get("historical_endpoint")) != native_endpoint_binding(settings) or not positive_timestamp(entry.get("historical_added_on")):
                entry["status"] = entry["blocker"] = "historical-endpoint-unconfirmed"
                changed = True
    if changed:
        atomic_json(manifest, plan)
    active = {recovery_id_key(entry["client"]) for entry in plan["entries"] if entry["status"] in APPLY_STATES}
    apis = {name: Client(settings_by_client[name]) for name in active}
    for entry in plan["entries"]:
        if entry["status"] not in APPLY_STATES:
            continue
        client_key = recovery_id_key(entry["client"])
        api = apis[client_key]
        try:
            torrent = current(api, entry["hash"])
            if torrent and has_manual_ignore_tag(torrent):
                entry["status"] = "manual-excluded"
                continue
            if entry.get("managed_by_recovery"):
                if not same_recovery_incarnation(entry, torrent):
                    raise ValueError("recovery-incarnation-changed")
            elif entry.get("present") is True:
                if (not positive_timestamp(entry.get("original_added_on")) or not torrent
                        or not positive_timestamp(torrent.get("added_on")) or torrent["added_on"] != entry["original_added_on"]):
                    raise ValueError("recovery-incarnation-changed")
                if "adoption_step" in entry:
                    verify_adoption(entry, torrent)
                elif "original_limits" in entry:
                    raise ValueError("recovery-adoption-unconfirmed")
                elif torrent["state"] not in STOPPED_STATES:
                    entry["status"] = "already-running"
                    continue
                elif (torrent["category"] != entry.get("category") or torrent["save_path"] != entry.get("save_path")
                        or tag_set(torrent["tags"]) != tag_set(entry.get("original_tags", ""))):
                    raise ValueError("recovery-incarnation-changed")
            elif entry.get("present") is not False:
                raise ValueError("recovery-incarnation-changed")
            elif entry.get("add_pending"):
                claim_added_torrent(entry, torrent)
                atomic_json(manifest, plan)
            elif torrent is not None:
                raise ValueError("recovery-incarnation-changed")
            local_path(entry["save_path"], plan["client_root"], plan["data_root"])
            raw = Path(entry["metadata_path"]).read_bytes()
            meta = metadata(raw)
            if entry["hash"] not in (meta["hash"], meta.get("v2_hash")) or meta["digest"] != entry["metadata_digest"] or not meta["private"]:
                raise ValueError("metadata-identity-changed")
            scoped_rules = client_tracker_rules(config, entry["client"], arrs)
            owner = arr_category_owner(entry["category"], arrs, settings_by_client[client_key], config.get("Settings", {}))
            intended = matched_tracker_hosts(matched_tracker_rules(scoped_rules, meta["hosts"], owner), meta["hosts"])
            if not intended or entry.get("matched_tracker_hosts") != intended:
                raise ValueError("tracker-scope-changed")
            if torrent and not entry.get("hold_released"):
                require_tracker_membership(api, entry["hash"], meta["hosts"])
            pending_recheck = verified_recheck = None
            if torrent and entry.get("managed_by_recovery"):
                if entry.get("hold_released"):
                    if torrent["state"] not in SEEDING_STATES:
                        entry["status"] = "recovered"
                    continue
                pending_recheck, verified_recheck = reconcile_rechecks(entry, torrent)
                atomic_json(manifest, plan)
                if not pending_recheck and torrent["state"] == "checkingResumeData":
                    entry["status"] = "waiting-native-check"
                    continue
                if not pending_recheck and torrent["state"] in ("queuedUP", *SEEDING_STATES):
                    if not verified_recheck:
                        raise ValueError("recheck-unconfirmed")
                    if torrent["state"] == "queuedUP":
                        entry["status"] = "queued"
                    elif not stage_only and meta["hosts"] and tracker_health(api, entry["hash"], meta["hosts"], exact=True):
                        release_recovery_hold(api, entry, torrent)
                        entry["status"] = "seeding"
                    else:
                        entry["status"] = "waiting-tracker"
                    continue
                if torrent.get("category") != RECOVERY_CATEGORY or not has_tag(torrent.get("tags"), HOLD_TAG):
                    raise ValueError("recovery-hold-unconfirmed")
            if not torrent:
                destination = entry.get("data_save_path", entry["save_path"])
                local_path(destination, plan["client_root"], plan["data_root"])
                categories = api.request("torrents/categories")
                if RECOVERY_CATEGORY not in categories:
                    atomic_json(manifest, plan)  # Fail before any mutation on a non-durable manifest filesystem.
                    api.post("torrents/createCategory", category=RECOVERY_CATEGORY, savePath=plan["client_root"] + "/" + RECOVERY_CATEGORY)
                if current(api, entry["hash"]) is not None:
                    raise ValueError("recovery-incarnation-changed")
                receipt = {"requested_at": int(time.time()), "tag": HOLD_TAG + "-" + os.urandom(16).hex(), "save_path": destination}
                entry["add_pending"] = receipt
                atomic_json(manifest, plan)
                api.add_stopped(raw, destination, receipt["tag"])
                deadline = time.monotonic() + 15
                torrent = current(api, entry["hash"])
                while torrent is None and time.monotonic() < deadline:
                    time.sleep(.25)
                    torrent = current(api, entry["hash"])
                claim_added_torrent(entry, torrent)
                atomic_json(manifest, plan)
                require_tracker_membership(api, entry["hash"], meta["hosts"])
            elif not entry.get("managed_by_recovery"):
                torrent = adopt_existing(api, entry, torrent, plan, manifest)
            if not pending_recheck and torrent["state"] == "checkingResumeData":
                entry["status"] = "waiting-native-check"
                continue
            if not pending_recheck and not verified_recheck and torrent["state"] in PIECE_CHECK_STATES:
                pending_recheck, verified_recheck = reconcile_rechecks(entry, torrent)
                atomic_json(manifest, plan)
            if not pending_recheck and not verified_recheck:
                destination = entry.get("data_save_path", entry["save_path"])
                local_path(destination, plan["client_root"], plan["data_root"])
                torrent = current(api, entry["hash"])
                if not same_recovery_incarnation(entry, torrent) or torrent.get("auto_tmm") is not False:
                    raise ValueError("recovery-placement-unconfirmed")
                if has_manual_ignore_tag(torrent):
                    raise ValueError("manual-excluded")
                if PurePosixPath(torrent["save_path"]) != PurePosixPath(destination):
                    if torrent["state"] not in STOPPED_STATES:
                        raise ValueError("recovery-placement-requires-stopped-torrent")
                    for file in meta["files"]:
                        source_file = local_path(str(PurePosixPath(torrent["save_path"], file["path"])),
                                                 plan["client_root"], plan["data_root"])
                        target_file = local_path(str(PurePosixPath(destination, file["path"])),
                                                 plan["client_root"], plan["data_root"])
                        if source_file.exists() and target_file.exists() and not source_file.samefile(target_file):
                            raise ValueError("recovery-placement-conflicts-with-existing-file")
                    entry["status"] = "added-stopped"
                    atomic_json(manifest, plan)
                    before_move = require_incarnation(api, entry)
                    if (before_move.get("auto_tmm") is not False or before_move["state"] not in STOPPED_STATES
                            or PurePosixPath(before_move["save_path"]) != PurePosixPath(torrent["save_path"])):
                        raise ValueError("recovery-placement-changed")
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
                required_reserve = storage_reserve(settings_by_client[client_key], destination, reserve)
                require_placement(api, entry)
                stage_library_files(entry, plan, library_roots, required_reserve, meta)
                set_unlimited(api, require_placement(api, entry))
            if stage_only:
                if not pending_recheck and not verified_recheck:
                    entry["status"] = "missing-content" if entry.get("missing_files") else "added-stopped"
                continue
            if entry.get("missing_files") and not pending_recheck:
                entry["status"] = "missing-content"
                continue
            if not verified_recheck:
                if not pending_recheck:
                    # Validation before the durable receipt is a known-unsent failure.
                    # Once the receipt exists, any lost reply must be reconciled, never replayed.
                    torrent = require_placement(api, entry)
                    if torrent["state"] == "checkingResumeData":
                        entry["status"] = "waiting-native-check"
                        continue
                    checking = torrent["state"] in PIECE_CHECK_STATES
                    if not checking and torrent["state"] not in STOPPED_STATES:
                        raise ValueError("recheck-unconfirmed")
                    pending_recheck = recheck_receipt(torrent, checking)
                    entry["recheck_pending"] = pending_recheck
                    entry["status"] = "checking"
                    atomic_json(manifest, plan)
                    if not checking:
                        api.post("torrents/recheck", hashes=entry["hash"])
                checking_seen = pending_recheck["observed"]
                requested_at = time.monotonic()
                while time.monotonic() < requested_at + 600:
                    torrent = require_placement(api, entry)
                    checking = torrent["state"] in CHECKING_STATES
                    if torrent["state"] in PIECE_CHECK_STATES and not checking_seen:
                        checking_seen = pending_recheck["observed"] = True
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
                torrent = require_placement(api, entry)
                if torrent["state"] in CHECKING_STATES:
                    entry["status"] = "checking"
                    continue
                if torrent["state"] not in STOPPED_STATES:
                    api.post("torrents/stop", hashes=entry["hash"])
                    torrent = require_placement(api, entry)
                    if torrent["state"] not in STOPPED_STATES:
                        raise ValueError("recheck-unconfirmed")
                entry.pop("recheck_pending")
                entry.pop("recheck_observed", None)
                if torrent["progress"] < 1:
                    entry["status"] = "missing-content"
                    entry["verified_progress"] = torrent["progress"]
                    atomic_json(manifest, plan)
                    continue
                entry["recheck_verified"] = recheck_receipt(torrent, True)
                entry["status"] = "waiting-tracker"
                atomic_json(manifest, plan)
            if entry.get("missing_files"):
                entry["status"] = "missing-content"
                continue
            # No download may start: all files must still be present and fully checked.
            torrent = require_placement(api, entry)
            if torrent["progress"] < 1:
                entry["status"] = "missing-content"
                continue
            # DNS must already work for another torrent on each configured tracker host.
            if not healthy_witnesses(api, entry["hash"], meta["hosts"]):
                entry["status"] = "waiting-tracker"
                continue
            torrent = require_placement(api, entry)
            if torrent["progress"] != 1:
                entry["status"] = "missing-content"
                continue
            if torrent["state"] not in PAUSED_STATES:
                raise ValueError("recheck-unconfirmed")
            require_tracker_membership(api, entry["hash"], meta["hosts"])
            api.post("torrents/start", hashes=entry["hash"])
            time.sleep(2)
            started = require_placement(api, entry, complete=True)
            if started and started["state"] == "queuedUP":
                entry["status"] = "queued"
                continue
            announce_deadline = time.monotonic() + 30
            while True:
                responses = read_tracker_rows(api, entry["hash"])
                if trackers_healthy(responses, meta["hosts"], exact=True):
                    break
                if responses is None or time.monotonic() >= announce_deadline or any(t["status"] == 4 and t["msg"] for t in responses):
                    break
                time.sleep(2)
            if not trackers_healthy(responses, meta["hosts"], exact=True):
                post_to_incarnation(api, entry, "torrents/stop")
                entry["status"] = "waiting-tracker"
                continue
            torrent = current(api, entry["hash"])
            if not same_recovery_incarnation(entry, torrent) or torrent.get("progress") != 1:
                raise ValueError("recovery-incarnation-changed")
            if torrent["state"] == "queuedUP":
                entry["status"] = "queued"
            elif torrent["state"] in SEEDING_STATES:
                release_recovery_hold(api, entry, torrent)
                entry["status"] = "seeding"
            else:
                entry["status"] = "waiting-tracker"
        except Exception as error:
            if str(error) == "manual-excluded":
                entry["status"] = "manual-excluded"
                continue
            if str(error) == "recheck-unconfirmed":
                entry["status"] = "recheck-unconfirmed"
                entry["blocker"] = "recheck-unconfirmed"
                continue
            # Never print exception text: HTTP errors may include private announce URLs.
            entry["status"] = "error"
            entry["error"] = type(error).__name__
            if str(error) in {"storage-reserve", "destination-conflict", "metadata-identity-changed",
                              "recovery-incarnation-changed", "recovery-category-changed", "recovery-hold-unconfirmed", "recovery-add-unconfirmed", "recovery-placement-changed", "tracker-scope-changed", "tracker-metadata-mismatch", "tracker-evidence-unconfirmed", "recovery-adoption-unconfirmed"}:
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
        if plan.get("version") != MANIFEST_VERSION:
            parser.error("Unsupported recovery manifest version; create a fresh plan")
        if not args.data_root or str(args.data_root.resolve()) != str(Path(plan["data_root"]).resolve()) or args.client_root != plan["client_root"]:
            parser.error("--apply requires the same explicit --data-root and --client-root as planning")
        apply_plan(config, plan, args.manifest, args.library_root, int(args.reserve_gib * 1024**3), args.stage_only)
    print(json.dumps({"entries": len(plan["entries"]), "states": {s: sum(e["status"] == s for e in plan["entries"]) for s in sorted({e["status"] for e in plan["entries"]})}}), flush=True)


if __name__ == "__main__":
    main()

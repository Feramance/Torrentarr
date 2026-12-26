import hashlib
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import types
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location("restore_hnr", Path(__file__).parents[2] / "scripts/restore_hnr.py")
r = importlib.util.module_from_spec(spec)
spec.loader.exec_module(r)


def encode(value):
    if isinstance(value, int):
        return b"i" + str(value).encode() + b"e"
    if isinstance(value, bytes):
        return str(len(value)).encode() + b":" + value
    if isinstance(value, list):
        return b"l" + b"".join(encode(x) for x in value) + b"e"
    return b"d" + b"".join(encode(k) + encode(v) for k, v in sorted(value.items())) + b"e"


def torrent(name=b"movie.mkv", payload=b"test"):
    info = {b"name": name, b"private": 1, b"length": len(payload), b"piece length": 4, b"pieces": hashlib.sha1(payload).digest()}
    return encode({b"announce": b"https://tracker.example/announce/passkey", b"info": info}), info


class RecoveryTests(unittest.TestCase):
    def test_backup_client_layouts_reject_duplicate_ids_before_recovery(self):
        self.assertEqual(r.clients({"qBit-old": {"Host": "old.example"}}),
                         {"qBit-old": {"Host": "old.example"}})
        self.assertEqual(r.clients({"TorrentClient": {"new": {"Host": "new.example"}}}),
                         {"new": {"Host": "new.example"}})
        for config in ({"TorrentClient": {"qBit": {}}, "qBit": {"Disabled": True}},
                       {"TorrentClient": {"QBIT": {}}, "qBit": {}},
                       {"TorrentClient": {"a": {}, "A": {"Disabled": True}}}):
            with self.subTest(config=config), self.assertRaisesRegex(ValueError, "Duplicate torrent client ID"):
                r.clients(config)

    def test_hashes_original_info_and_rejects_unsafe_paths(self):
        raw, info = torrent()
        self.assertEqual(r.metadata(raw)["hash"], hashlib.sha1(encode(info)).hexdigest())
        self.assertEqual(r.metadata(raw)["hosts"], ["tracker.example"])
        for name in (b"../private", b"..", b"a\\secret"):
            with self.assertRaises(ValueError):
                r.metadata(torrent(name)[0])

    def test_pure_v2_uses_sha256_identity_and_file_tree(self):
        info = {b"name": b"a.mkv", b"private": 1, b"meta version": 2, b"piece length": 16384,
                b"file tree": {b"a.mkv": {b"": {b"length": 4, b"pieces root": b"x" * 32}}}}
        data = r.metadata(encode({b"info": info}))
        self.assertEqual(data["v2_hash"], hashlib.sha256(encode(info)).hexdigest())
        self.assertEqual(data["files"], [{"path": "a.mkv", "size": 4}])

    def test_204_cookie_login_and_api_key_header(self):
        class Response:
            def __init__(self, body): self.body = body
            def __enter__(self): return self
            def __exit__(self, *args): pass
            def read(self): return self.body
        class HTTP:
            def __init__(self): self.requests = []
            def open(self, req, **kwargs):
                self.requests.append(req)
                return Response(b"" if req.full_url.endswith("auth/login") else b"5.3.0")
        http = HTTP()
        with patch.object(r.http.cookiejar, "CookieJar", return_value=[types.SimpleNamespace(name="QBT_SID_8080")]), patch.object(r.urllib.request, "build_opener", return_value=http):
            r.Client({"Host": "http://client", "Port": 8080, "UserName": "user", "Password": "secret"})
            self.assertEqual(len(http.requests), 2)
            http.requests.clear()
            r.Client({"Host": "http://client", "AuthMode": "api-key", "APIKey": "key"})
            self.assertEqual(http.requests[0].get_header("Authorization"), "Bearer key")

    def test_modern_add_response_confirms_the_expected_identity(self):
        raw, _ = torrent()
        identity = r.metadata(raw)["hash"]
        api = r.Client.__new__(r.Client)
        api.base = "http://client/api/v2/"
        api.headers = {}
        def response(ids):
            return types.SimpleNamespace(open=lambda *a, **k: io.BytesIO(json.dumps({"success_count": 1, "failure_count": 0, "pending_count": 0, "added_torrent_ids": ids}).encode()))
        api.http = response([identity])
        api.add_stopped(raw, "/torrents/movies")
        api.http = response(["wrong-identity"])
        with self.assertRaises(RuntimeError): api.add_stopped(raw, "/torrents/movies")

    def test_modern_limit_update_preserves_action_and_mode(self):
        calls = []
        api = types.SimpleNamespace(version=(5, 3), post=lambda endpoint, **fields: calls.append(fields))
        torrent = {"hash": "abc", "share_limit_action": "Stop", "share_limits_mode": "And"}
        r.set_unlimited(api, torrent)
        self.assertEqual(calls[0]["shareLimitAction"], "Stop")
        self.assertEqual(calls[0]["shareLimitsMode"], "And")
        self.assertEqual(calls[0]["ratioLimit"], -1)
        with self.assertRaises(RuntimeError): r.set_unlimited(api, {"hash": "abc"})

    def test_path_and_copy_cannot_escape_or_overwrite(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            with self.assertRaises(ValueError): r.local_path("/torrents/../secret", "/torrents", root)
            lib = root / "library"
            lib.mkdir()
            (lib / "source").write_bytes(b"test")
            data = root / "data"
            data.mkdir()
            plan = {"client_root": "/torrents", "data_root": str(data)}
            entry = {"save_path": "/torrents/recovered", "library_sources": [{"source": str(lib / "source"), "relative": "movie", "size": 4}]}
            r.stage_library_files(entry, plan, [lib], 0)
            self.assertEqual((data / "recovered/movie").read_bytes(), b"test")
            (data / "recovered/movie").unlink()
            (data / "recovered/movie").write_bytes(b"conflict")
            with self.assertRaises(ValueError): r.stage_library_files(entry, plan, [lib], 0)
            self.assertEqual((data / "recovered/movie").read_bytes(), b"conflict")
            entry["library_sources"][0]["source"] = str(root / "outside")
            with self.assertRaises(ValueError): r.stage_library_files(entry, plan, [lib], 0)

    def test_bad_piece_sample_is_not_selected_even_with_same_size(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "other.mkv"
            path.write_bytes(b"fake")
            meta = r.metadata(torrent()[0])
            self.assertFalse(r.sample_matches(path, meta["files"][0], 0, meta))
            path.write_bytes(b"test")
            self.assertTrue(r.sample_matches(path, meta["files"][0], 0, meta))

    def test_configured_reserve_cannot_be_lowered_by_cli_default(self):
        settings = {"FreeSpace": [{"Path": "/torrents", "Enabled": True, "Limit": "1024G"}]}
        self.assertEqual(r.storage_reserve(settings, "/torrents/radarr", 50 * 1024**3), 1024 * 1024**3)

    def test_missing_metadata_is_reported_from_historical_tracker_evidence(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            db = r.sqlite3.connect(root / "history.db")
            db.execute("create table torrentlibrary(qbitinstance text, hash text, category text)")
            db.execute("create table torrentarr_maintenance_state(Key text, Data text)")
            db.execute("insert into torrentlibrary values('client','abc','movies')")
            db.execute("insert into torrentarr_maintenance_state values(?,?)", ("CLIENT|ABC|protection:tracker.example:legacy", json.dumps({"AddedOn": 1})))
            db.commit(); db.close()
            class API:
                def request(self, endpoint):
                    return {"torrents/info": [], "torrents/categories": {"movies": {"savePath": "/torrents/movies"}}, "app/preferences": {"save_path": "/torrents"}}[endpoint]
            cfg = {"TorrentClient": {"client": {"Host": "client"}}, "Trackers": [{"Name": "Private", "URI": "tracker.example", "ClientIds": ["client"]}]}
            with patch.object(r, "Client", return_value=API()):
                result = r.make_plan(cfg, root / "history.db", {}, root, "/torrents")
            self.assertEqual(result["entries"][0]["status"], "missing-metadata")
            self.assertEqual(result["entries"][0]["category"], "movies")

    def test_stop_and_start_endpoint_follows_qbittorrent_version(self):
        for version, expected in (((4, 6), ("torrents/pause", "torrents/resume")),
                                  ((5, 0), ("torrents/stop", "torrents/start"))):
            with self.subTest(version=version):
                api = r.Client.__new__(r.Client)
                api.version = version
                with patch.object(api, "request") as request:
                    api.post("torrents/stop", hashes="hash")
                    api.post("torrents/start", hashes="hash")
                    self.assertEqual([call.args[0] for call in request.call_args_list], list(expected))

    def test_no_downloads_when_tracker_fails_and_apply_is_idempotent(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            path = root / "archive.torrent"
            raw, _ = torrent()
            path.write_bytes(raw)
            meta = r.metadata(raw)
            entry = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                     "save_path": "/torrents/radarr", "status": "ready", "original_tags": "", "category": "radarr"}
            plan = {"data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            config = {"TorrentClient": {"client": {"Host": "client", "Maintenance": {"Enabled": False}, "CategorySeeding": {"RemoveTorrent": -1}}}}
            class API:
                def __init__(self):
                    self.added = False
                    self.checking = 0
                    self.actions = []
                    self.healthy = False
                    self.started = False
                    self.queued = False
                    self.added_on = 1
                    self.category = r.RECOVERY_CATEGORY
                    self.tags = r.HOLD_TAG
                    self.save_path = "/torrents/radarr"
                def request(self, endpoint):
                    if endpoint == "torrents/categories": return {"hnr-recovery": {}}
                    if endpoint.startswith("torrents/info?hashes="):
                        if not self.added: return []
                        state = "checkingUP" if self.checking == 1 else "queuedUP" if self.queued else "stalledUP" if self.started else "stoppedUP"
                        if self.checking: self.checking += 1
                        return [{"hash": meta["hash"], "state": state, "progress": 1, "tracker": "https://tracker.example",
                                 "added_on": self.added_on, "category": self.category, "tags": self.tags,
                                 "auto_tmm": False, "save_path": self.save_path}]
                    if endpoint == "torrents/info": return [{"hash": "witness", "tracker": "https://tracker.example"}]
                    if endpoint.startswith("torrents/trackers?"): return [{"tier": 0, "status": 2 if self.healthy else 4, "msg": "" if self.healthy else "Host not found"}]
                    raise AssertionError(endpoint)
                def add_stopped(self, raw, save): self.added = True; self.actions.append("add-stopped")
                def post(self, endpoint, **kwargs):
                    self.actions.append(endpoint)
                    if endpoint == "torrents/recheck": self.checking = 1
                    if endpoint == "torrents/start": self.started = self.queued = True
                    if endpoint == "torrents/setCategory": self.category = kwargs["category"]
                    if endpoint == "torrents/setLocation": self.save_path = kwargs["location"]
                    if endpoint == "torrents/removeTags": self.tags = ""
            api = API()
            with patch.object(r, "Client", return_value=api), patch.object(r.time, "sleep"):
                r.apply_plan(config, plan, root / "manifest.json", stage_only=True)
                self.assertEqual(entry["status"], "added-stopped")
                self.assertNotIn("torrents/recheck", api.actions)
                self.assertNotIn("torrents/start", api.actions)
                entry["data_save_path"] = "/torrents/recovered"
                r.apply_plan(config, plan, root / "manifest.json", stage_only=True)
                self.assertEqual(api.save_path, "/torrents/recovered")
                self.assertIn("torrents/setLocation", api.actions)
                self.assertNotIn("torrents/recheck", api.actions)
                with patch.object(r.time, "monotonic", side_effect=[0, 0, 601]):
                    r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["status"], "checking")
                self.assertTrue(entry["recheck_observed"])
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["status"], "waiting-tracker")
                self.assertEqual(api.actions.count("torrents/recheck"), 1)
                self.assertNotIn("torrents/start", api.actions)
                api.healthy = True
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["status"], "queued")
                api.queued = False
                api.healthy = False
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["status"], "waiting-tracker")
                self.assertNotIn("torrents/removeTags", api.actions)
                api.healthy = True
                api.added_on = 2
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["blocker"], "recovery-incarnation-changed")
                self.assertNotIn("torrents/removeTags", api.actions)
                api.added_on = 1
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["status"], "seeding")
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(api.actions.count("torrents/removeTags"), 1)
                self.assertEqual(api.category, "radarr")
                self.assertEqual(api.actions.count("add-stopped"), 1)
                api.started = False
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["status"], "recovered")
                self.assertEqual(api.actions.count("torrents/start"), 1)

    def test_legacy_recovery_manual_tag_leaves_torrent_untouched(self):
        with tempfile.TemporaryDirectory() as temp:
            manifest = Path(temp) / "manifest.json"
            api = Mock()
            api.request.return_value = [{"hash": "hash", "tags": "favorite, QBITRR-IGNORED"}]
            config = {"TorrentClient": {"client": {"CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": "hash", "status": "queued", "managed_by_recovery": True}
            with patch.object(r, "Client", return_value=api):
                r.apply_plan(config, {"entries": [entry]}, manifest)
            self.assertEqual(entry["status"], "manual-excluded")
            api.post.assert_not_called()
            api.add_stopped.assert_not_called()

    def test_release_preserves_preexisting_recovery_tag(self):
        api = Mock()
        entry = {"hash": "hash", "category": "radarr", "original_tags": f"{r.HOLD_TAG}, favorite"}
        api.request.return_value = [{"hash": "hash", "category": "radarr", "tags": f"{r.HOLD_TAG}, favorite"}]
        r.release_recovery_hold(api, entry, {"category": r.RECOVERY_CATEGORY})
        api.post.assert_called_once_with("torrents/setCategory", hashes="hash", category="radarr")
        self.assertTrue(entry["hold_released"])

    def test_release_keeps_hold_when_category_change_is_unconfirmed(self):
        api = Mock()
        torrent = {"hash": "hash", "category": r.RECOVERY_CATEGORY, "tags": r.HOLD_TAG}
        entry = {"hash": "hash", "category": "radarr", "original_tags": ""}
        api.request.return_value = [torrent]
        with self.assertRaisesRegex(ValueError, "recovery-hold-unconfirmed"):
            r.release_recovery_hold(api, entry, torrent)
        api.post.assert_called_once_with("torrents/setCategory", hashes="hash", category="radarr")
        self.assertNotIn("hold_released", entry)


if __name__ == "__main__": unittest.main()

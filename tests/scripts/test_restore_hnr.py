import hashlib
import importlib.util
import io
import email.message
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

    def test_arr_worker_hold_is_case_insensitive_and_duplicates_fail_closed(self):
        client = {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}
        for arr_name in ("radarr-active", "sOnArR-1080", "lidarr", "rEaDaRr-books"):
            with self.subTest(arr_name=arr_name), patch.object(r, "Client") as api:
                config = {"TorrentClient": {"client": client}, arr_name: {"Managed": True}}
                with self.assertRaisesRegex(RuntimeError, "Hold Arr workers"):
                    r.apply_plan(config, {}, Path("unused"))
                api.assert_not_called()
        with patch.object(r, "Client") as api:
            config = {"TorrentClient": {"client": client}, "radarr-main": {"Managed": False}, "Radarr-MAIN": {"Managed": False}}
            with self.assertRaisesRegex(ValueError, "Duplicate Arr instance ID"):
                r.apply_plan(config, {}, Path("unused"))
            with self.assertRaisesRegex(ValueError, "Duplicate Arr instance ID"):
                r.make_plan(config, Path("unused"), {}, Path("unused"), "/torrents")
            api.assert_not_called()

    def test_arr_scoped_planning_resolves_case_insensitive_ids_without_aliasing_native_categories(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            db = r.sqlite3.connect(root / "history.db")
            db.execute("create table torrentlibrary(qbitinstance text, hash text, category text)")
            db.execute("create table torrentarr_maintenance_state(Key text, Data text)")
            db.commit(); db.close()
            categories = ["movies", "movies/other", "Movies", "movies/special", "movies/local", ""]
            torrents = [{"hash": str(i), "category": category, "state": "stoppedUP", "tracker": "https://tracker.example", "added_on": 1,
                         "save_path": "/torrents", "tags": ""} for i, category in enumerate(categories)]
            api = Mock()
            api.request.side_effect = lambda endpoint: {"torrents/info": torrents, "torrents/categories": {}, "app/preferences": {}}[endpoint]
            config = {"TorrentClient": {"client": {"Host": "client", "ManagedCategories": ["movies/local"], "MatchSubcategories": True}},
                      "rAdArr-main": {"Category": "movies", "Managed": False},
                      "sonarr-special": {"Category": "movies/special", "Managed": False},
                      "Trackers": [{"Name": "synthetic", "URI": "tracker.example", "ArrInstances": ["RADARR-MAIN"]}]}
            with patch.object(r, "Client", return_value=api):
                plan = r.make_plan(config, root / "history.db", {}, root, "/torrents")
            self.assertEqual([e["category"] for e in plan["entries"]], ["movies", "movies/other"])
            self.assertEqual([e["original_added_on"] for e in plan["entries"]], [1, 1])
            self.assertEqual(plan["coverage"][0]["identified"], {"synthetic": 2})

    def test_client_redirects_are_not_followed_for_get_or_post(self):
        calls = []
        class HTTP(r.urllib.request.HTTPHandler):
            def http_open(self, request):
                calls.append((request.full_url, request.get_method(), request.get_header("Authorization")))
                headers = email.message.Message()
                if request.full_url.endswith("app/version"):
                    response = r.urllib.response.addinfourl(io.BytesIO(b"5.3.0"), headers, request.full_url, 200)
                    response.msg = "OK"
                    return response
                headers["Location"] = "http://other.example/redirected"
                response = r.urllib.response.addinfourl(io.BytesIO(b""), headers, request.full_url, 302)
                response.msg = "Found"
                return response
        build = r.urllib.request.build_opener
        for method in ("GET", "POST"):
            with self.subTest(method=method), patch.object(r.urllib.request, "build_opener", side_effect=lambda *handlers: build(*handlers, HTTP(), r.urllib.request.ProxyHandler({}))):
                calls.clear()
                api = r.Client({"Host": "http://client.example", "AuthMode": "api-key", "APIKey": "synthetic-key"})
                with self.assertRaises(r.urllib.error.HTTPError) as error:
                    api.request("torrents/info", {"hashes": "abc"} if method == "POST" else None)
                self.assertEqual(error.exception.code, 302)
                error.exception.close()
                self.assertEqual(calls, [("http://client.example:8080/api/v2/app/version", "GET", "Bearer synthetic-key"),
                                         ("http://client.example:8080/api/v2/torrents/info", method, "Bearer synthetic-key")])

    def test_manifest_client_binding_rejects_old_versions_endpoint_auth_and_environment_changes(self):
        settings = {"Host": "https://client.example/prefix", "Port": 7777, "UserName": "user", "Password": "synthetic-password", "CategorySeeding": {"RemoveTorrent": -1}}
        config = {"TorrentClient": {"client": settings}}
        binding = r.client_binding(settings)
        plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": binding}, "entries": [{"client": "client"}]}
        self.assertEqual(r.client_base(settings), "https://client.example:7777/prefix/api/v2/")
        self.assertNotIn("synthetic-password", binding)
        for change in ({"Host": "https://other.example/prefix"}, {"Port": 7778}, {"UserName": "other"}, {"Password": "changed"},
                       {"AuthMode": "api-key", "APIKey": "synthetic-key"}, {"SkipTLSVerify": True}, {"Host": "https://client.example/other"}):
            with self.subTest(change=change), patch.object(r, "Client") as api:
                changed = {"TorrentClient": {"client": {**settings, **change}}}
                with self.assertRaisesRegex(ValueError, "Recovery client identity changed"):
                    r.apply_plan(changed, plan, Path("unused"))
                api.assert_not_called()
        for bad in ({**plan, "version": 1}, {**plan, "client_bindings": {}}, {**plan, "client_bindings": {"client": None}}):
            with patch.object(r, "Client") as api:
                with self.assertRaisesRegex(ValueError, "manifest|identity"):
                    r.apply_plan(config, bad, Path("unused"))
                api.assert_not_called()
        for name in ("TORRENTARR_CLIENT_CLIENT_HOST", "QBITRR_OVERRIDES_PROCESSING_ONLY", "TORRENTARR_SETTINGS_AUTO_PAUSE_RESUME"):
            with self.subTest(name=name), patch.dict(r.os.environ, {name: "synthetic-override"}), patch.object(r, "Client") as api:
                with self.assertRaisesRegex(ValueError, name) as error:
                    r.apply_plan(config, plan, Path("unused"))
                self.assertNotIn("synthetic-override", str(error.exception))
                with self.assertRaisesRegex(ValueError, name):
                    r.make_plan(config, Path("unused"), {}, Path("unused"), "/torrents")
                api.assert_not_called()

    def test_stale_or_unbound_native_torrent_is_never_mutated(self):
        config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            raw, _ = torrent()
            path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            original = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                        "save_path": "/torrents/radarr", "status": "ready", "category": "radarr", "original_tags": "",
                        "present": True, "original_added_on": 1}
            row = {"hash": meta["hash"], "added_on": 1, "category": "radarr", "tags": "", "state": "stoppedUP", "save_path": "/torrents/radarr"}
            for change, rows in (({}, [{**row, "added_on": 2}]), ({}, []), ({"original_added_on": None}, [row]),
                                 ({"original_added_on": True}, [row]), ({"present": False}, [row]),
                                 ({"managed_by_recovery": True}, [row]), ({}, [row, row]), ({}, {}), ({}, [{"state": "stoppedUP"}]),
                                 ({}, [{**row, "category": "other"}])):
                with self.subTest(change=change, rows=rows), patch.object(r, "Client") as client:
                    entry = {**original, **change}
                    plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                            "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
                    api = client.return_value
                    api.request.return_value = rows
                    r.apply_plan(config, plan, root / "manifest.json", stage_only=True)
                    self.assertEqual(entry["blocker"], "recovery-incarnation-changed")
                    api.post.assert_not_called()
                    api.add_stopped.assert_not_called()
            # Native identity changes after the initial observation but before the first POST.
            with patch.object(r, "Client") as client:
                entry = dict(original)
                plan["entries"] = [entry]
                api = client.return_value
                api.request.side_effect = [[row], [{**row, "added_on": 2}]]
                r.apply_plan(config, plan, root / "manifest.json", stage_only=True)
                self.assertEqual(entry["blocker"], "recovery-incarnation-changed")
                api.post.assert_not_called()
                api.add_stopped.assert_not_called()

    def test_existing_torrent_is_held_with_a_durable_identity_before_mutation(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            raw, _ = torrent()
            path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                     "save_path": "/torrents/radarr", "status": "ready", "category": "radarr", "original_tags": "",
                     "present": True, "original_added_on": 1}
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            manifest = root / "manifest.json"
            row = {"hash": meta["hash"], "added_on": 1, "category": "radarr", "tags": "", "state": "stoppedUP",
                   "save_path": "/torrents/radarr", "auto_tmm": True, "ratio_limit": 2}
            api = Mock(version=(4, 6))
            api.request.side_effect = lambda endpoint: {"torrents/categories": {r.RECOVERY_CATEGORY: {}}, "torrents/info?hashes=" + meta["hash"]: [row]}[endpoint]
            lost = [True]
            def post(endpoint, **fields):
                saved = json.loads(manifest.read_text())["entries"][0]
                self.assertEqual(saved["restored_added_on"], 1)
                self.assertEqual(saved["original_limits"]["ratio_limit"], 2)
                if endpoint == "torrents/setAutoManagement":
                    row["auto_tmm"] = False
                    if lost.pop() if lost else False:
                        raise TimeoutError("synthetic lost reply")
                elif endpoint == "torrents/setCategory":
                    row["category"] = fields["category"]
                elif endpoint == "torrents/addTags":
                    row["tags"] = fields["tags"]
            api.post.side_effect = post
            with patch.object(r, "Client", return_value=api):
                r.apply_plan(config, plan, manifest, stage_only=True)
                self.assertEqual(entry["status"], "error")
                self.assertFalse(entry.get("managed_by_recovery", False))
                self.assertEqual(row["auto_tmm"], False)
                resumed = json.loads(manifest.read_text())
                r.apply_plan(config, resumed, manifest, stage_only=True)
                self.assertEqual(resumed["entries"][0]["status"], "added-stopped")
                self.assertTrue(resumed["entries"][0]["managed_by_recovery"])
                self.assertEqual(row["category"], r.RECOVERY_CATEGORY)
                self.assertEqual(row["tags"], r.HOLD_TAG)
                api.add_stopped.assert_not_called()

    def test_lost_add_reply_reconciles_only_a_unique_durable_recovery_tag(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            raw, _ = torrent()
            path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                     "save_path": "/torrents/radarr", "status": "ready", "category": "radarr", "original_tags": "", "present": False}
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            manifest = root / "manifest.json"
            api = Mock(version=(4, 6))
            rows = []
            api.request.side_effect = lambda endpoint: {"torrents/categories": {r.RECOVERY_CATEGORY: {}}, "torrents/info?hashes=" + meta["hash"]: rows}[endpoint]
            def lost_reply(raw, save, tag):
                persisted = json.loads(manifest.read_text())["entries"][0]["add_pending"]
                self.assertEqual(persisted["tag"], tag)
                rows.append({"hash": meta["hash"], "added_on": int(r.time.time()), "category": r.RECOVERY_CATEGORY,
                             "tags": r.HOLD_TAG + "," + tag, "auto_tmm": False, "state": "stoppedUP", "save_path": save})
                raise TimeoutError("synthetic lost reply")
            api.add_stopped.side_effect = lost_reply
            with patch.object(r, "Client", return_value=api):
                r.apply_plan(config, plan, manifest, stage_only=True)
                self.assertEqual(entry["status"], "error")
                api.post.assert_not_called()
                owned_tags = rows[0]["tags"]
                rows[0]["tags"] = r.HOLD_TAG
                unconfirmed = json.loads(manifest.read_text())
                r.apply_plan(config, unconfirmed, manifest, stage_only=True)
                self.assertEqual(unconfirmed["entries"][0]["blocker"], "recovery-add-unconfirmed")
                api.post.assert_not_called()
                rows.clear()
                r.apply_plan(config, unconfirmed, manifest, stage_only=True)
                self.assertEqual(unconfirmed["entries"][0]["blocker"], "recovery-add-unconfirmed")
                api.add_stopped.assert_called_once()
                rows.append({"hash": meta["hash"], "added_on": int(r.time.time()), "category": r.RECOVERY_CATEGORY,
                             "tags": owned_tags, "auto_tmm": False, "state": "stoppedUP", "save_path": "/torrents/radarr"})
                resumed = json.loads(manifest.read_text())
                r.apply_plan(config, resumed, manifest, stage_only=True)
                self.assertEqual(resumed["entries"][0]["status"], "added-stopped")
                self.assertNotIn("add_pending", resumed["entries"][0])
                self.assertEqual(resumed["entries"][0]["restored_added_on"], rows[0]["added_on"])
                api.add_stopped.assert_called_once()
                api.post.assert_called_once()
                self.assertEqual(api.post.call_args.args[0], "torrents/setShareLimits")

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
        api.add_stopped(raw, "/torrents/movies", r.HOLD_TAG + "-test")
        api.http = response(["wrong-identity"])
        with self.assertRaises(RuntimeError): api.add_stopped(raw, "/torrents/movies", r.HOLD_TAG + "-test")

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
                     "save_path": "/torrents/radarr", "status": "ready", "original_tags": "", "category": "radarr", "present": False}
            config = {"TorrentClient": {"client": {"Host": "client", "Maintenance": {"Enabled": False}, "CategorySeeding": {"RemoveTorrent": -1}}}}
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            class API:
                def __init__(self):
                    self.added = False
                    self.checking = 0
                    self.actions = []
                    self.healthy = False
                    self.started = False
                    self.queued = False
                    self.added_on = int(r.time.time())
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
                def add_stopped(self, raw, save, recovery_tag):
                    self.added = True
                    self.added_on = int(r.time.time())
                    self.tags = r.HOLD_TAG + "," + recovery_tag
                    self.actions.append("add-stopped")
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
                original_incarnation = api.added_on
                api.added_on += 1
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["blocker"], "recovery-incarnation-changed")
                self.assertNotIn("torrents/removeTags", api.actions)
                api.added_on = original_incarnation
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
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": "hash", "status": "queued", "managed_by_recovery": True}
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])}, "entries": [entry]}
            with patch.object(r, "Client", return_value=api):
                r.apply_plan(config, plan, manifest)
            self.assertEqual(entry["status"], "manual-excluded")
            api.post.assert_not_called()
            api.add_stopped.assert_not_called()

    def test_release_preserves_preexisting_recovery_tag(self):
        api = Mock()
        entry = {"hash": "hash", "category": "radarr", "original_tags": f"{r.HOLD_TAG}, favorite", "restored_added_on": 1}
        api.request.return_value = [{"hash": "hash", "category": "radarr", "tags": f"{r.HOLD_TAG}, favorite", "added_on": 1}]
        r.release_recovery_hold(api, entry, {"category": r.RECOVERY_CATEGORY, "added_on": 1})
        api.post.assert_called_once_with("torrents/setCategory", hashes="hash", category="radarr")
        self.assertTrue(entry["hold_released"])

    def test_release_keeps_hold_when_category_change_is_unconfirmed(self):
        api = Mock()
        torrent = {"hash": "hash", "category": r.RECOVERY_CATEGORY, "tags": r.HOLD_TAG, "added_on": 1}
        entry = {"hash": "hash", "category": "radarr", "original_tags": "", "restored_added_on": 1}
        api.request.return_value = [torrent]
        with self.assertRaisesRegex(ValueError, "recovery-hold-unconfirmed"):
            r.release_recovery_hold(api, entry, torrent)
        api.post.assert_called_once_with("torrents/setCategory", hashes="hash", category="radarr")
        self.assertNotIn("hold_released", entry)


if __name__ == "__main__": unittest.main()

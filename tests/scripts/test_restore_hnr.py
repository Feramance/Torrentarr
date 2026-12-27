import hashlib
import importlib.util
import io
import email.message
import json
import stat
from pathlib import Path
import tempfile
import types
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location("restore_hnr", Path(__file__).parents[2] / "scripts/restore_hnr.py")
r = importlib.util.module_from_spec(spec)
spec.loader.exec_module(r)

TEST_HASH = "a" * 40
WITNESS_HASH = "b" * 40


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


def bind_tracker_scope(config, entry, meta):
    config["Trackers"] = [{"Name": host, "URI": host, "ClientIds": [entry["client"]]} for host in meta["hosts"]]
    entry["matched_tracker_hosts"] = sorted(meta["hosts"])
    if entry.get("present") is False:
        entry["historical_endpoint"] = r.native_endpoint_binding(config["TorrentClient"][entry["client"]])
        entry["historical_added_on"] = 1


def tracker_rows(meta):
    return [{"url": "https://" + host + "/announce", "tier": i, "status": 4, "msg": "unconfirmed"} for i, host in enumerate(meta["hosts"])]


class RecoveryTests(unittest.TestCase):
    def test_recovery_matches_explicit_alternate_tracker_hosts(self):
        rule = {"URI": "tracker.example", "Aliases": ["alternate.example"], "ClientIds": ["client"]}
        r.validate_tracker_scope_ids({"Trackers": [rule]})
        self.assertEqual(r.matched_tracker_rules([rule], ["alternate.example"], None), [rule])
        self.assertEqual(r.matched_tracker_hosts([rule], ["alternate.example", "notalternate.example", "sub.alternate.example", "sub.tracker.example"]), ["alternate.example", "sub.tracker.example"])
        with self.assertRaisesRegex(ValueError, "aliases must be an array"):
            r.validate_tracker_scope_ids({"Trackers": [{**rule, "Aliases": "alternate.example"}]})

    def test_tracker_hostname_normalization_matches_nontransitional_uri_hosts(self):
        for raw, expected in (("bücher.example", "xn--bcher-kva.example"), ("faß.example", "xn--fa-hia.example"),
                              ("ＦＯＯ.example", "foo.example"), ("例え。テスト", "xn--r8jz45g.xn--zckzah"),
                              ("[2001:0db8::1]", "2001:db8::1"), ("[::ffff:192.0.2.1]", "::ffff:192.0.2.1"),
                              ("127.1", "127.0.0.1"), ("ΟΣ.example", "xn--0xai.example"), ("Ος.example", "xn--0xag.example"),
                              ("foo｡example", "foo.example"), ("[fe80::1%25ETH0]", "fe80::1%25eth0")):
            with self.subTest(raw=raw):
                rule = {"URI": "tracker.example", "Aliases": [raw], "ClientIds": ["client"]}
                r.validate_tracker_scope_ids({"Trackers": [rule]})
                self.assertEqual(r.alias_host(raw), expected)
                self.assertTrue(r.rule_matches(rule, expected))
                self.assertFalse(r.rule_matches(rule, "sub." + expected))
        self.assertFalse(r.rule_matches({"URI": "tracker.example", "Aliases": ["faß.example"]}, "fass.example"))
        self.assertFalse(r.rule_matches({"URI": "tracker.example", "Aliases": ["ΟΣ.example"]}, "xn--0xag.example"))
        for invalid in ("https://alternate.example", "alternate.example:443", "other.example/path", "a\u200db.example", "2001:db8::1", "foo..example", "foo.."):
            with self.subTest(invalid=invalid), self.assertRaisesRegex(ValueError, "aliases must be an array"):
                r.validate_tracker_scope_ids({"Trackers": [{"URI": "tracker.example", "Aliases": [invalid]}]})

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
            torrents = [{"hash": f"{i:040x}", "category": category, "state": "stoppedUP", "tracker": "https://tracker.example", "added_on": 1, "progress": 1,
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
        settings = {"Host": "https://client.example", "Port": 7777, "UserName": "user", "Password": "synthetic-password", "CategorySeeding": {"RemoveTorrent": -1}}
        config = {"TorrentClient": {"client": settings}}
        binding = r.client_binding(settings)
        plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": binding}, "entries": [{"client": "client", "hash": TEST_HASH}]}
        self.assertEqual(r.client_base(settings), "https://client.example:7777/api/v2/")
        self.assertNotIn("synthetic-password", binding)
        for change in ({"Host": "https://other.example"}, {"Port": 7778}, {"UserName": "other"}, {"Password": "changed"},
                       {"AuthMode": "api-key", "APIKey": "synthetic-key"}, {"SkipTLSVerify": True}, {"Host": "http://client.example"}):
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
            bind_tracker_scope(config, original, meta)
            row = {"hash": meta["hash"], "added_on": 1, "category": "radarr", "tags": "", "state": "stoppedUP", "progress": 1, "save_path": "/torrents/radarr", "auto_tmm": False}
            for change, rows in (({}, [{**row, "added_on": 2}]), ({}, []), ({"original_added_on": None}, [row]),
                                 ({"original_added_on": True}, [row]), ({"present": False}, [row]),
                                 ({"managed_by_recovery": True}, [row]), ({}, [row, row]), ({}, {}), ({}, [{"state": "stoppedUP"}]),
                                 ({}, [{**row, "category": "other"}])):
                with self.subTest(change=change, rows=rows), patch.object(r, "Client") as client:
                    entry = {**original, **change}
                    bind_tracker_scope(config, entry, meta)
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
                native_reads = iter([[row], [{**row, "added_on": 2}]])
                api.request.side_effect = lambda endpoint: tracker_rows(meta) if endpoint.startswith("torrents/trackers?") else next(native_reads)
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
            bind_tracker_scope(config, entry, meta)
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            manifest = root / "manifest.json"
            row = {"hash": meta["hash"], "added_on": 1, "category": "radarr", "tags": "", "state": "stoppedUP", "progress": 1,
                   "save_path": "/torrents/radarr", "auto_tmm": True, "ratio_limit": 2}
            api = Mock(version=(4, 6))
            api.request.side_effect = lambda endpoint: {"torrents/categories": {r.RECOVERY_CATEGORY: {}}, "torrents/info?hashes=" + meta["hash"]: [row],
                                                       "torrents/trackers?hash=" + meta["hash"]: tracker_rows(meta)}[endpoint]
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
            bind_tracker_scope(config, entry, meta)
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            manifest = root / "manifest.json"
            api = Mock(version=(4, 6))
            rows = []
            api.request.side_effect = lambda endpoint: {"torrents/categories": {r.RECOVERY_CATEGORY: {}}, "torrents/info?hashes=" + meta["hash"]: rows,
                                                       "torrents/trackers?hash=" + meta["hash"]: tracker_rows(meta)}[endpoint]
            def lost_reply(raw, save, tag):
                persisted = json.loads(manifest.read_text())["entries"][0]["add_pending"]
                self.assertEqual(persisted["tag"], tag)
                rows.append({"hash": meta["hash"], "added_on": int(r.time.time()), "category": r.RECOVERY_CATEGORY,
                             "tags": r.HOLD_TAG + "," + tag, "auto_tmm": False, "state": "stoppedUP", "progress": 1, "save_path": save})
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
                             "tags": owned_tags, "auto_tmm": False, "state": "stoppedUP", "progress": 1, "save_path": "/torrents/radarr"})
                resumed = json.loads(manifest.read_text())
                r.apply_plan(config, resumed, manifest, stage_only=True)
                self.assertEqual(resumed["entries"][0]["status"], "added-stopped")
                self.assertNotIn("add_pending", resumed["entries"][0])
                self.assertEqual(resumed["entries"][0]["restored_added_on"], rows[0]["added_on"])
                api.add_stopped.assert_called_once()
                api.post.assert_called_once()
                self.assertEqual(api.post.call_args.args[0], "torrents/setShareLimits")

    def test_malformed_tracker_authorities_cannot_establish_archive_or_live_membership(self):
        healthy = {"url": "https://tracker.example/announce", "tier": 0, "status": 2, "msg": ""}
        malformed = ("https://first..example/announce", "https://second..example/announce", "https://[2001:db8::1]extra/announce")
        _, info = torrent()
        for url in malformed:
            with self.subTest(url=url):
                self.assertEqual(r.host(url), "")
                self.assertFalse(r.real_tracker_url(url))
                raw = encode({b"announce": healthy["url"].encode(), b"announce-list": [[url.encode()]], b"info": info})
                with self.assertRaisesRegex(ValueError, "Invalid archive tracker authority"):
                    r.metadata(raw)
                invalid = {**healthy, "url": url, "tier": 1}
                rows = [healthy, invalid]
                self.assertFalse(r.trackers_healthy(rows, ["tracker.example", ""], exact=True))
                self.assertFalse(r.trackers_healthy(rows, ["tracker.example"]))
                api = Mock()
                api.request.return_value = rows
                self.assertEqual(r.observed_tracker_hosts(api, TEST_HASH), set())
                with self.assertRaisesRegex(ValueError, "tracker-evidence-unconfirmed"):
                    r.require_tracker_membership(api, TEST_HASH, ["tracker.example", ""])
        self.assertTrue(r.trackers_healthy([healthy], ["tracker.example"], exact=True))
        self.assertFalse(r.trackers_healthy([healthy], ["tracker.example", ""], exact=True))
        self.assertFalse(r.trackers_healthy([healthy], iter(["missing.example"])))
        self.assertFalse(r.trackers_healthy(iter([healthy]), ["tracker.example"]))
        api = Mock()
        api.request.return_value = [healthy]
        with self.assertRaisesRegex(ValueError, "tracker-evidence-unconfirmed"):
            r.require_tracker_membership(api, TEST_HASH, ["tracker.example", ""])
        r.require_tracker_membership(api, TEST_HASH, ["tracker.example"])

    def test_tracker_health_requires_valid_real_rows_and_exact_pseudo_evidence(self):
        healthy = {"url": "https://tracker.example/announce", "tier": 0, "status": 2, "msg": ""}
        other = {**healthy, "url": "udp://other.example:6969/announce"}
        pseudo = {"url": "** [DHT] **", "tier": -1, "status": 2, "msg": ""}
        api = Mock()
        for malformed in ({k: v for k, v in other.items() if k != "tier"}, {**other, "tier": -1},
                          {**other, "tier": True}, {**other, "tier": "0"}, {**other, "tier": 2**31},
                          {**other, "status": True}, {**other, "status": "Working"}, {**other, "status": 7},
                          {**other, "msg": None}, {**other, "url": "not a URL"}, {**pseudo, "url": "** [dht] **"},
                          {**pseudo, "status": 4}, {**pseudo, "tier": 0}, {**other, "Status": 2},
                          healthy, {**healthy, "tier": 1, "status": 4}, None):
            with self.subTest(malformed=malformed):
                api.request.return_value = [healthy, malformed]
                self.assertFalse(r.tracker_health(api, TEST_HASH))
        for rows in ([], [pseudo], {}, [healthy, {**other, "msg": "unconfirmed"}],
                     [{k: v for k, v in {**healthy, "status": "Working"}.items() if k != "tier"}]):
            with self.subTest(rows=rows):
                api.request.return_value = rows
                self.assertFalse(r.tracker_health(api, TEST_HASH))
        api.request.return_value = [healthy, {**healthy, "tier": 1}, other, pseudo]
        self.assertTrue(r.tracker_health(api, TEST_HASH, ["tracker.example", "other.example"]))
        self.assertFalse(r.tracker_health(api, TEST_HASH, ["missing.example"]))
        self.assertFalse(r.tracker_health(api, TEST_HASH, ["example"]))
        legacy = [healthy, {**pseudo, "tier": ""}]
        for version, valid in ((b"4.1.5", True), (b"v4.1.9.1", True), (b"4.3.9", True), (b"4.1.4", False),
                               (b"4.3.9-dev", False), (b"5.0.0", False)):
            with self.subTest(version=version):
                api.reset_mock()
                api.request.side_effect = lambda endpoint, **_: version if endpoint == "app/version" else legacy
                self.assertEqual(r.tracker_health(api, TEST_HASH), valid)
                self.assertEqual([c.args[0] for c in api.request.call_args_list], ["torrents/trackers?hash=" + TEST_HASH, "app/version"] +
                                 (["torrents/trackers?hash=" + TEST_HASH] if valid else []))

    def test_native_json_duplicate_fields_are_rejected_without_aliasing_category_keys(self):
        api = r.Client.__new__(r.Client)
        api.base = "http://client/api/v2/"
        api.headers = {}
        api.http = types.SimpleNamespace(open=lambda *a, **k: io.BytesIO(b'[{"hash":"a","hash":"b"}]'))
        with self.assertRaisesRegex(ValueError, "Ambiguous JSON fields"):
            api.request("torrents/info")
        api.http = types.SimpleNamespace(open=lambda *a, **k: io.BytesIO(b'{"Movies":{},"movies":{}}'))
        self.assertEqual(api.request("torrents/categories"), {"Movies": {}, "movies": {}})

    def test_hash_filter_scope_and_native_scalar_evidence_are_strict(self):
        target = {"hash": TEST_HASH, "added_on": 1, "category": "radarr", "tags": "", "state": "stoppedUP", "progress": 1, "save_path": "/torrents"}
        other = {**target, "hash": WITNESS_HASH}
        api = Mock()
        for malformed in (None, {}, [target, target], [{**target, "hash": "x"}], [{**target, "Hash": TEST_HASH}],
                          [{**target, "added_on": True}], [{**target, "category": None}], [{**target, "tags": []}],
                          [{**target, "state": " "}], [{**target, "save_path": 5}], [{**target, "auto_tmm": 0}],
                          *[[{**target, "progress": value}] for value in (True, "1", None, 1.1, -1, float("nan"), float("inf"))]):
            with self.subTest(malformed=malformed):
                api.reset_mock(); api.request.return_value = malformed
                with self.assertRaisesRegex(ValueError, "recovery-incarnation-changed"):
                    r.current(api, TEST_HASH)
                self.assertEqual(api.request.call_count, 1)
        api.reset_mock()
        for invalid in ("", "abc", "x" * 40, "a" * 39 + "&", None):
            with self.subTest(invalid=invalid), self.assertRaisesRegex(ValueError, "recovery-incarnation-changed"):
                r.current(api, invalid)
        api.assert_not_called(); api.request.assert_not_called()
        api.request.return_value = [{**target, "hash": "F" * 64}]
        self.assertEqual(r.current(api, "f" * 64)["hash"], "F" * 64)
        for version, fallback in ((b"4.1.0", True), (b"4.1.1", False), (b"4.1.0-dev", False), (b"5.3.0", False)):
            for mismatch in ([other], [target, other]):
                with self.subTest(version=version, mismatch=mismatch):
                    api.reset_mock()
                    api.request.side_effect = lambda endpoint, **_: {"app/version": version, "torrents/info?hashes=" + TEST_HASH: mismatch, "torrents/info": [other]}[endpoint]
                    if fallback:
                        self.assertIsNone(r.current(api, TEST_HASH))
                    else:
                        with self.assertRaisesRegex(ValueError, "recovery-incarnation-changed"):
                            r.current(api, TEST_HASH)
                    self.assertEqual([c.args[0] for c in api.request.call_args_list], ["torrents/info?hashes=" + TEST_HASH, "app/version"] +
                                     (["torrents/info"] if fallback else []))
        api.request.side_effect = lambda endpoint, **_: {"app/version": b"4.1.0", "torrents/info?hashes=" + TEST_HASH: [other], "torrents/info": [target, other]}[endpoint]
        self.assertEqual(r.current(api, TEST_HASH), target)

    def test_malformed_manifest_or_mismatched_response_cannot_add_torrent(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            raw, _ = torrent()
            path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                     "save_path": "/torrents/radarr", "status": "ready", "original_tags": "", "category": "radarr", "present": False}
            bind_tracker_scope(config, entry, meta)
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            with patch.object(r, "Client") as client:
                entry["hash"] = "abc"
                with self.assertRaisesRegex(ValueError, "recovery-incarnation-changed"):
                    r.apply_plan(config, plan, root / "manifest.json", stage_only=True)
                client.assert_not_called()
                entry["hash"] = meta["hash"]
                api = client.return_value
                for rows in ([{"hash": "abc"}], [{"hash": WITNESS_HASH}], [{"hash": meta["hash"]}, {"hash": WITNESS_HASH}], {}):
                    entry["status"] = "ready"
                    api.request.side_effect = lambda endpoint, **_: b"5.3.0" if endpoint == "app/version" else rows
                    r.apply_plan(config, plan, root / "manifest.json", stage_only=True)
                    self.assertEqual(entry["blocker"], "recovery-incarnation-changed")
                    api.add_stopped.assert_not_called()
                    api.post.assert_not_called()

    def test_multi_tracker_recovery_needs_all_real_healthy_hosts_and_numeric_completion(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            _, info = torrent()
            raw = encode({b"announce": b"https://a.example/announce", b"announce-list": [[b"https://a.example/announce"], [b"https://b.example/announce"]], b"info": info})
            path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            target = {"hash": meta["hash"], "added_on": 1, "category": r.RECOVERY_CATEGORY, "tags": r.HOLD_TAG, "state": "stoppedUP", "progress": 1,
                      "save_path": "/torrents/radarr", "auto_tmm": False}
            entry = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                     "save_path": "/torrents/radarr", "status": "waiting-tracker", "original_tags": "", "category": "radarr", "present": False,
                     "managed_by_recovery": True, "restored_added_on": 1,
                     "recheck_verified": {"added_on": 1, "save_path": "/torrents/radarr", "observed": True}}
            bind_tracker_scope(config, entry, meta)
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            a = {"url": "https://a.example/announce", "tier": 0, "status": 2, "msg": ""}
            b = {**a, "url": "https://b.example/announce", "tier": 1}
            malformed_b = {k: v for k, v in b.items() if k != "tier"}
            wa = {"hash": TEST_HASH, "tracker": a["url"]}
            wb = {"hash": WITNESS_HASH, "tracker": b["url"]}
            api = Mock(version=(4, 6))
            scenarios = [
                ("missing B", "stoppedUP", 1, [wa], [a], [b], [a, b]),
                ("misattributed B", "stoppedUP", 1, [wa, wb], [a], [a], [a, b]),
                ("malformed B witness", "stoppedUP", 1, [wa, wb], [a], [a, malformed_b], [a, b]),
                ("invalid inventory", "stoppedUP", 1, [wa, wb, {"hash": "bad"}], [a], [b], [a, b]),
                ("malformed target tracker", "stalledUP", 1, [wa, wb], [a], [b], [a, malformed_b]),
                ("missing target tracker", "stalledUP", 1, [wa, wb], [a], [b], [a]),
                ("boolean progress start", "stoppedUP", True, [wa, wb], [a], [b], [a, b]),
                ("boolean progress release", "stalledUP", True, [wa, wb], [a], [b], [a, b]),
            ]
            with patch.object(r, "Client", return_value=api), patch.object(r.time, "sleep"):
                for name, state, progress, live, a_trackers, b_trackers, target_trackers in scenarios:
                    with self.subTest(name=name):
                        api.reset_mock(); entry["status"] = "waiting-tracker"
                        target.update(state=state, progress=progress)
                        api.request.side_effect = lambda endpoint: {"torrents/info?hashes=" + meta["hash"]: [target], "torrents/info": live,
                            "torrents/trackers?hash=" + TEST_HASH: a_trackers, "torrents/trackers?hash=" + WITNESS_HASH: b_trackers,
                            "torrents/trackers?hash=" + meta["hash"]: target_trackers}[endpoint]
                        r.apply_plan(config, plan, root / "manifest.json")
                        actions = [call.args[0] for call in api.post.call_args_list]
                        self.assertNotIn("torrents/start", actions)
                        self.assertNotIn("torrents/setCategory", actions)
                        self.assertNotIn("torrents/removeTags", actions)
                        if progress is True:
                            api.post.assert_not_called()
                        self.assertFalse(entry.get("hold_released", False))
                # The same verified incarnation still cannot release after an external placement change.
                for placement in ({"auto_tmm": True}, {"save_path": "/torrents/moved"}):
                    with self.subTest(placement=placement):
                        api.reset_mock(); entry["status"] = "waiting-tracker"
                        target.update(state="stalledUP", progress=1, auto_tmm=False, save_path="/torrents/radarr")
                        target.update(placement)
                        api.request.side_effect = lambda endpoint: {"torrents/info?hashes=" + meta["hash"]: [target],
                            "torrents/trackers?hash=" + meta["hash"]: [a, b]}[endpoint]
                        r.apply_plan(config, plan, root / "manifest.json")
                        self.assertEqual(entry["blocker"], "recovery-placement-changed")
                        self.assertTrue(entry["recheck_verified"]["observed"])
                        api.post.assert_not_called()
                # Both distinct native hosts now have valid positive evidence and original placement is restored.
                target.update(state="stoppedUP", progress=1, auto_tmm=False, save_path="/torrents/radarr")
                entry["status"] = "waiting-tracker"
                api.reset_mock()
                api.request.side_effect = lambda endpoint: {"torrents/info?hashes=" + meta["hash"]: [target], "torrents/info": [wa, wb],
                    "torrents/trackers?hash=" + TEST_HASH: [a], "torrents/trackers?hash=" + WITNESS_HASH: [b],
                    "torrents/trackers?hash=" + meta["hash"]: [a, b]}[endpoint]
                def post(endpoint, **fields):
                    if endpoint == "torrents/start": target["state"] = "queuedUP"
                    if endpoint == "torrents/setCategory": target["category"] = fields["category"]
                    if endpoint == "torrents/removeTags": target["tags"] = ""
                api.post.side_effect = post
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["status"], "queued")
                self.assertIn("torrents/start", [call.args[0] for call in api.post.call_args_list])
                target["state"] = "stalledUP"
                api.reset_mock()
                r.apply_plan(config, plan, root / "manifest.json")
                self.assertEqual(entry["status"], "seeding")
                self.assertTrue(entry["hold_released"])
                self.assertEqual(target["category"], "radarr")
                self.assertEqual(target["tags"], "")

    def test_lost_recheck_reply_reconciles_real_native_check_without_replaying(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            raw, _ = torrent()
            path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                     "save_path": "/torrents/radarr", "status": "added-stopped", "original_tags": "", "category": "radarr", "present": False,
                     "managed_by_recovery": True, "restored_added_on": 1}
            bind_tracker_scope(config, entry, meta)
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            manifest = root / "manifest.json"
            row = {"hash": meta["hash"], "added_on": 1, "category": r.RECOVERY_CATEGORY, "tags": r.HOLD_TAG, "state": "stoppedUP", "progress": 1,
                   "save_path": "/torrents/radarr", "auto_tmm": False}
            api = Mock(version=(4, 6))
            native_reads = []
            def request(endpoint):
                if endpoint == "torrents/info": return []
                if endpoint.startswith("torrents/trackers?"): return tracker_rows(meta)
                if native_reads: row["state"] = native_reads.pop(0)
                return [dict(row)]
            api.request.side_effect = request
            def uncertain_reply(endpoint, **fields):
                if endpoint == "torrents/recheck":
                    persisted = json.loads(manifest.read_text())["entries"][0]["recheck_pending"]
                    self.assertFalse(persisted["observed"])
                    self.assertEqual(persisted["added_on"], 1)
                    self.assertEqual(persisted["save_path"], row["save_path"])
                    raise TimeoutError("synthetic lost reply")
            api.post.side_effect = uncertain_reply
            with patch.object(r, "Client", return_value=api), patch.object(r.time, "sleep"):
                r.apply_plan(config, plan, manifest)
                self.assertEqual(entry["status"], "error")
                self.assertFalse(entry["recheck_pending"]["observed"])
                self.assertEqual([call.args[0] for call in api.post.call_args_list].count("torrents/recheck"), 1)
                # Neither an idle completed torrent nor checkingResumeData proves a piece check occurred.
                for state in ("stoppedUP", "checkingResumeData"):
                    row["state"] = state
                    restarted = json.loads(manifest.read_text())
                    with patch.object(r.time, "monotonic", side_effect=[0, 0, 21]):
                        r.apply_plan(config, restarted, manifest)
                    self.assertEqual(restarted["entries"][0]["status"], "recheck-unconfirmed")
                    self.assertFalse(restarted["entries"][0]["recheck_pending"]["observed"])
                    self.assertNotIn("recheck_verified", restarted["entries"][0])
                    self.assertEqual([call.args[0] for call in api.post.call_args_list].count("torrents/recheck"), 1)
                # Same incarnation but externally changed path still cannot reconcile the old check.
                row["save_path"] = "/torrents/changed"
                restarted = json.loads(manifest.read_text())
                restarted["entries"][0]["data_save_path"] = row["save_path"]
                r.apply_plan(config, restarted, manifest)
                self.assertEqual(restarted["entries"][0]["status"], "recheck-unconfirmed")
                self.assertEqual([call.args[0] for call in api.post.call_args_list].count("torrents/recheck"), 1)
                row["save_path"] = "/torrents/radarr"
                restarted["entries"][0].pop("data_save_path")
                native_reads.extend(["checkingUP", "checkingUP", "stoppedUP", "stoppedUP", "stoppedUP"])
                r.apply_plan(config, restarted, manifest)
                completed = restarted["entries"][0]
                self.assertEqual(completed["status"], "waiting-tracker")
                self.assertNotIn("recheck_pending", completed)
                self.assertTrue(completed["recheck_verified"]["observed"])
                self.assertEqual(completed["recheck_verified"]["save_path"], row["save_path"])
                self.assertEqual([call.args[0] for call in api.post.call_args_list].count("torrents/recheck"), 1)
                self.assertNotIn("torrents/start", [call.args[0] for call in api.post.call_args_list])
                # A subsequent unrelated error does not erase the durable positive recheck proof.
                completed["status"] = "error"
                r.apply_plan(config, restarted, manifest)
                self.assertEqual(completed["status"], "waiting-tracker")
                self.assertEqual([call.args[0] for call in api.post.call_args_list].count("torrents/recheck"), 1)

    def test_failed_pre_dispatch_native_check_remains_known_unsent_and_can_retry(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            raw, _ = torrent()
            path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                     "save_path": "/torrents/radarr", "status": "added-stopped", "original_tags": "", "category": "radarr", "present": False,
                     "managed_by_recovery": True, "restored_added_on": 1}
            bind_tracker_scope(config, entry, meta)
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            manifest = root / "manifest.json"
            row = {"hash": meta["hash"], "added_on": 1, "category": r.RECOVERY_CATEGORY, "tags": r.HOLD_TAG, "state": "stoppedUP", "progress": 1,
                   "save_path": "/torrents/radarr", "auto_tmm": False}
            api = Mock(version=(4, 6))
            fail_next = []
            first = [True]
            native_reads = []
            def request(endpoint):
                if endpoint == "torrents/info": return []
                if endpoint.startswith("torrents/trackers?"): return tracker_rows(meta)
                if fail_next:
                    fail_next.clear()
                    raise TimeoutError("known unsent before receipt")
                if native_reads: row["state"] = native_reads.pop(0)
                return [dict(row)]
            def post(endpoint, **fields):
                if endpoint == "torrents/setShareLimits" and first:
                    first.clear(); fail_next.append(True)
                if endpoint == "torrents/recheck":
                    native_reads.extend(["checkingUP", "stoppedUP"])
            api.request.side_effect = request
            api.post.side_effect = post
            with patch.object(r, "Client", return_value=api), patch.object(r.time, "sleep"):
                r.apply_plan(config, plan, manifest)
                self.assertEqual(entry["status"], "error")
                self.assertNotIn("recheck_pending", entry)
                self.assertNotIn("torrents/recheck", [call.args[0] for call in api.post.call_args_list])
                restarted = json.loads(manifest.read_text())
                r.apply_plan(config, restarted, manifest)
                self.assertEqual(restarted["entries"][0]["status"], "waiting-tracker")
                self.assertTrue(restarted["entries"][0]["recheck_verified"]["observed"])
                self.assertEqual([call.args[0] for call in api.post.call_args_list].count("torrents/recheck"), 1)
                # Legacy status alone cannot license a replay or fabricate completed verification.
                restarted["entries"][0].pop("recheck_verified")
                restarted["entries"][0]["status"] = "checking"
                restarted["entries"][0]["recheck_observed"] = True
                r.apply_plan(config, restarted, manifest)
                self.assertEqual(restarted["entries"][0]["status"], "recheck-unconfirmed")
                self.assertEqual([call.args[0] for call in api.post.call_args_list].count("torrents/recheck"), 1)

    def test_archive_hosts_never_leak_across_clients_and_wrong_scopes_cannot_add(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            archive_path = root / "original.torrent"
            raw, info = torrent()
            raw = encode({b"announce": b"https://a.example/announce", b"info": info})
            archive_path.write_bytes(raw)
            meta = {**r.metadata(raw), "metadata_path": str(archive_path)}
            identity = meta["hash"]
            archive = {identity: meta}
            data = root / "data"; (data / "movies").mkdir(parents=True)
            (data / "movies" / "movie.mkv").write_bytes(b"test")
            db_path = root / "history.db"
            db = r.sqlite3.connect(db_path)
            db.execute("create table torrentlibrary(qbitinstance text, hash text, category text, clientendpointbinding text, torrentaddedon integer, clientcategory text)")
            db.execute("create table torrentarr_maintenance_state(Key text, Data text)")
            for name in ("y", "z", "conflict"):
                endpoint = r.native_endpoint_binding({"Host": name})
                db.execute("insert into torrentlibrary values(?,?,?,?,?,?)", (name, identity, "movies", endpoint, 1, "movies"))
                db.execute("insert into torrentarr_maintenance_state values(?,?)", (f"{name.upper()}|{identity}|native-limits:{endpoint}", json.dumps({"PreviousRatioLimit": 1, "AddedOn": 1})))
            endpoint = r.native_endpoint_binding({"Host": "conflict"})
            fingerprint = "protection-v2:{}:endpoint:" + endpoint + ":announce:" + "A" * 64
            digest = hashlib.sha256(fingerprint.encode()).hexdigest().upper()
            db.execute("insert into torrentarr_maintenance_state values(?,?)", (f"CONFLICT|{identity}|protection:b.example:{digest}", json.dumps({"AddedOn": 1, "PolicyFingerprint": fingerprint})))
            db.commit(); db.close()
            apis = {name: Mock(version=(4, 6)) for name in ("x", "y", "z", "conflict", "present")}
            config = {"TorrentClient": {name: {"Host": name, "CategorySeeding": {"RemoveTorrent": -1}} for name in apis},
                      "Trackers": [{"Name": f"scope-{name}", "URI": expected, "ClientIds": [name]} for name, expected in
                                   (("x", "b.example"), ("y", "b.example"), ("z", "a.example"), ("conflict", "a.example"), ("present", "a.example"))]}
            row = {"hash": identity, "added_on": 1, "category": "movies", "tags": "", "state": "stoppedUP", "progress": 1,
                   "save_path": "/torrents/movies", "auto_tmm": False}
            rows = {name: [] for name in apis}
            rows["x"] = [{**row, "tracker": "https://b.example/announce"}]
            rows["present"] = [{**row, "tracker": "https://a.example/announce"}]
            tracker_hosts = {name: ["a.example"] for name in apis}
            tracker_hosts["x"] = ["b.example"]
            def request(name, endpoint):
                if endpoint.startswith("torrents/info"): return [dict(t) for t in rows[name]]
                if endpoint == "torrents/categories": return {"movies": {"savePath": "/torrents/movies"}, r.RECOVERY_CATEGORY: {}}
                if endpoint == "app/preferences": return {"save_path": "/torrents"}
                if endpoint.startswith("torrents/trackers?"):
                    return [{"url": "https://" + host + "/announce", "tier": i, "status": 4, "msg": "unconfirmed"} for i, host in enumerate(tracker_hosts[name])]
                raise AssertionError(endpoint)
            for name, api in apis.items():
                api.request.side_effect = lambda endpoint, name=name: request(name, endpoint)
            with patch.object(r, "Client", side_effect=lambda settings: apis[settings["Host"]]):
                plan = r.make_plan(config, db_path, archive, data, "/torrents")
                self.assertEqual(archive[identity]["hosts"], ["a.example"])
                entries = {entry["client"]: entry for entry in plan["entries"]}
                self.assertNotIn("y", entries)
                self.assertEqual(entries["x"]["status"], "tracker-metadata-mismatch")
                self.assertEqual(entries["conflict"]["status"], "tracker-metadata-mismatch")
                self.assertEqual(entries["z"]["status"], "ready")
                self.assertEqual(entries["z"]["matched_tracker_hosts"], ["a.example"])
                self.assertEqual(entries["present"]["status"], "ready")
                # Current live tracker membership can change since planning, even with the same info hash.
                tracker_hosts["present"] = ["b.example"]
                def add_stopped(raw, save, tag):
                    rows["z"] = [{**row, "added_on": int(r.time.time()), "category": r.RECOVERY_CATEGORY,
                                  "tags": r.HOLD_TAG + "," + tag, "save_path": save}]
                apis["z"].add_stopped.side_effect = add_stopped
                wrong = {**entries["z"], "client": "y", "matched_tracker_hosts": ["b.example"],
                         "historical_endpoint": r.native_endpoint_binding(config["TorrentClient"]["y"])}
                plan["entries"].append(wrong)
                r.apply_plan(config, plan, root / "manifest.json", stage_only=True)
                self.assertEqual(wrong["blocker"], "tracker-scope-changed")
                self.assertEqual(entries["present"]["blocker"], "tracker-metadata-mismatch")
                for name in ("x", "y", "conflict", "present"):
                    apis[name].post.assert_not_called()
                    apis[name].add_stopped.assert_not_called()
                apis["z"].add_stopped.assert_called_once()
                self.assertEqual(entries["z"]["status"], "added-stopped")

    def test_archive_index_reparses_old_parser_results_even_when_file_stats_match(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            archive = root / "archive"
            archive.mkdir()
            index = root / "index.sqlite"
            db = r.sqlite3.connect(index)
            db.execute("create table metadata(path text primary key, stamp integer, size integer, data text)")
            db.execute("create table unrelated(value text)")
            db.execute("insert into unrelated values('preserve')")
            fixtures = [
                ("idn", "bücher.example", "bücher.example", "xn--bcher-kva.example"),
                ("ipv6", "[2001:0db8::1]", "2001:0db8::1", "2001:db8::1"),
                ("malformed", "bad..example", "bad..example", None),
            ]
            identities = {}
            for name, authority, cached_host, expected in fixtures:
                _, info = torrent(name.encode())
                raw = encode({b"announce": f"https://{authority}/announce".encode(), b"info": info})
                path = archive / f"{name}.torrent"
                path.write_bytes(raw)
                stamp = path.stat()
                identity = hashlib.sha1(encode(info)).hexdigest()
                identities[name] = identity
                cached = {"private": True, "hash": identity, "hosts": [cached_host], "digest": hashlib.sha256(raw).hexdigest()}
                db.execute("insert into metadata values(?,?,?,?)", (str(path), stamp.st_mtime_ns, stamp.st_size, json.dumps(cached)))
            db.commit()
            db.close()

            with patch.object(r, "metadata", wraps=r.metadata) as parser:
                records = r.index_archive(archive, index, 1)
                self.assertEqual(parser.call_count, len(fixtures))
                for name, _, _, expected in fixtures:
                    if expected is None:
                        self.assertNotIn(identities[name], records)
                    else:
                        self.assertEqual(records[identities[name]]["hosts"], [expected])
                parser.reset_mock()
                self.assertEqual(r.index_archive(archive, index, 1), records)
                parser.assert_not_called()
            db = r.sqlite3.connect(index)
            self.assertEqual(db.execute("select value from unrelated").fetchone(), ("preserve",))
            current = db.execute("pragma user_version").fetchone()[0]
            self.assertGreater(current, 0)
            db.execute(f"pragma user_version={current + 1}")
            db.close()
            with self.assertRaisesRegex(ValueError, "newer archive metadata index"):
                r.index_archive(archive, index, 1)
            db = r.sqlite3.connect(index)
            self.assertEqual(db.execute("pragma user_version").fetchone()[0], current + 1)
            self.assertEqual(db.execute("select count(*) from metadata").fetchone()[0], len(fixtures))
            db.close()

    def test_archive_index_keeps_identical_raw_copies_but_holds_distinct_announce_variants(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp); archive = root / "archive"; archive.mkdir()
            _, info = torrent()
            first = encode({b"announce": b"https://tracker.example/announce/synthetic-one", b"info": info})
            other = encode({b"announce": b"https://tracker.example/announce/synthetic-two", b"info": info})
            different = encode({b"announce": b"https://other.example/announce", b"info": info})
            identity = r.metadata(first)["hash"]
            (archive / "first.torrent").write_bytes(first)
            (archive / "identical.torrent").write_bytes(first)
            index = root / "index.sqlite"
            records = r.index_archive(archive, index, 1)
            self.assertEqual(records[identity]["digest"], r.metadata(first)["digest"])
            self.assertFalse(records[identity].get("ambiguous", False))
            (archive / "other.torrent").write_bytes(other)
            records = r.index_archive(archive, index, 1)
            self.assertTrue(records[identity]["ambiguous"])
            self.assertNotIn("metadata_path", records[identity])
            self.assertNotIn("digest", records[identity])
            (archive / "different.torrent").write_bytes(different)
            records = r.index_archive(archive, index, 1)
            self.assertEqual(records[identity]["hosts"], ["other.example", "tracker.example"])
            db_path = root / "history.db"
            db = r.sqlite3.connect(db_path)
            db.execute("create table torrentlibrary(qbitinstance text, hash text, category text)")
            db.execute("create table torrentarr_maintenance_state(Key text, Data text)")
            db.execute("insert into torrentlibrary values('client',?, 'movies')", (identity,))
            db.execute("insert into torrentarr_maintenance_state values(?,?)", (f"CLIENT|{identity}|native-limits", json.dumps({"PreviousRatioLimit": 1})))
            db.commit(); db.close()
            cfg = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}},
                   "Trackers": [{"Name": "synthetic", "URI": "tracker.example", "ClientIds": ["client"]}]}
            api = Mock()
            api.request.side_effect = lambda endpoint: {"torrents/info": [], "torrents/categories": {}, "app/preferences": {}}[endpoint]
            with patch.object(r, "Client", return_value=api):
                plan = r.make_plan(cfg, db_path, records, root, "/torrents")
                self.assertEqual(plan["entries"][0]["status"], "ambiguous-metadata")
                self.assertIsNone(plan["entries"][0]["metadata_path"])
                r.apply_plan(cfg, plan, root / "manifest.json", stage_only=True)
                api.add_stopped.assert_not_called()
                api.post.assert_not_called()

    def test_interrupted_adoption_requires_original_placement_and_only_owned_mutations(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            raw, _ = torrent(); path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            original = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                        "save_path": "/torrents/radarr", "status": "ready", "original_tags": "favorite", "category": "radarr", "present": True, "original_added_on": 1}
            bind_tracker_scope(config, original, meta)
            for failure, applied in ((endpoint, effect) for endpoint in ("torrents/stop", "torrents/setAutoManagement", "torrents/setCategory", "torrents/addTags") for effect in (True, False)):
                with self.subTest(failure=failure, applied=applied):
                    manifest = root / "manifest.json"
                    row = {"hash": meta["hash"], "added_on": 1, "category": "radarr", "tags": "favorite", "state": "stoppedUP", "progress": 1,
                           "save_path": original["save_path"], "auto_tmm": True, "ratio_limit": 2}
                    plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                            "data_root": str(root), "client_root": "/torrents", "entries": [dict(original)]}
                    api = Mock(version=(4, 6)); lost = [failure]
                    api.request.side_effect = lambda endpoint: {"torrents/categories": {r.RECOVERY_CATEGORY: {}}, "torrents/info?hashes=" + meta["hash"]: [dict(row)],
                                                               "torrents/trackers?hash=" + meta["hash"]: tracker_rows(meta)}[endpoint]
                    def post(endpoint, **fields):
                        unknown = bool(lost and endpoint == lost[0])
                        if unknown:
                            receipt = json.loads(manifest.read_text())["entries"][0]
                            self.assertEqual(receipt["adoption_step"], {"torrents/stop": "stop", "torrents/setAutoManagement": "automatic", "torrents/setCategory": "category", "torrents/addTags": "tag"}[endpoint])
                            if not applied:
                                lost.clear(); raise TimeoutError("synthetic unknown unsent reply")
                        if endpoint == "torrents/setAutoManagement": row["auto_tmm"] = False
                        if endpoint == "torrents/setCategory": row["category"] = fields["category"]
                        if endpoint == "torrents/addTags": row["tags"] += "," + fields["tags"]
                        if unknown:
                            lost.clear(); raise TimeoutError("synthetic lost reply")
                    api.post.side_effect = post
                    with patch.object(r, "Client", return_value=api):
                        r.apply_plan(config, plan, manifest, stage_only=True)
                        self.assertEqual(plan["entries"][0]["status"], "error")
                        self.assertFalse(plan["entries"][0].get("managed_by_recovery", False))
                        correct = dict(row)
                        changes = [{"save_path": "/torrents/elsewhere"}, {"category": "foreign"}, {"tags": "favorite, outsider"}]
                        if failure in ("torrents/stop", "torrents/setAutoManagement"):
                            changes.append({"category": r.RECOVERY_CATEGORY})  # no category POST yet
                        if failure != "torrents/addTags":
                            changes.append({"tags": "favorite," + r.HOLD_TAG})  # no owned tag POST yet
                        if failure in ("torrents/setCategory", "torrents/addTags"):
                            changes.append({"auto_tmm": True})
                        for change in changes:
                            row.update(correct); row.update(change); api.post.reset_mock()
                            resumed = json.loads(manifest.read_text())
                            r.apply_plan(config, resumed, manifest, stage_only=True)
                            self.assertEqual(resumed["entries"][0]["blocker"], "recovery-adoption-unconfirmed")
                            api.post.assert_not_called()
                            api.add_stopped.assert_not_called()
                        row.update(correct); api.post.reset_mock()
                        resumed = json.loads(manifest.read_text())
                        r.apply_plan(config, resumed, manifest, stage_only=True)
                        self.assertTrue(resumed["entries"][0]["managed_by_recovery"])
                        self.assertNotIn("adoption_step", resumed["entries"][0])
                        self.assertEqual(row["category"], r.RECOVERY_CATEGORY)
                        self.assertEqual(row["save_path"], original["save_path"])
                        self.assertEqual(r.tag_set(row["tags"]), {"favorite", r.HOLD_TAG})
                        actions = [call.args[0] for call in api.post.call_args_list]
                        if not applied and failure != "torrents/stop":
                            self.assertIn(failure, actions)
                        else:
                            self.assertNotIn(failure, actions)

    @unittest.skipUnless(r.os.name == "posix", "native durable directory synchronization requires POSIX")
    def test_manifest_directory_is_fsynced_after_rename_and_failure_prevents_add(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp); manifest = root / "manifest.json"
            events = []
            real_fsync, real_replace = r.os.fsync, r.os.replace
            def fsync(fd):
                events.append("directory" if stat.S_ISDIR(r.os.fstat(fd).st_mode) else "file")
                return real_fsync(fd)
            def replace(source, target):
                events.append("rename")
                return real_replace(source, target)
            with patch.object(r.os, "fsync", side_effect=fsync), patch.object(r.os, "replace", side_effect=replace):
                r.atomic_json(manifest, {"receipt": "synthetic"})
            self.assertEqual(events, ["file", "rename", "directory"])
            self.assertEqual(json.loads(manifest.read_text()), {"receipt": "synthetic"})
            raw, _ = torrent(); path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                     "save_path": "/torrents/radarr", "category": "radarr", "original_tags": "", "status": "ready", "present": False}
            bind_tracker_scope(config, entry, meta)
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            api = Mock()
            api.request.side_effect = lambda endpoint: {"torrents/info?hashes=" + meta["hash"]: [], "torrents/categories": {r.RECOVERY_CATEGORY: {}}}[endpoint]
            def fail_directory(fd):
                if stat.S_ISDIR(r.os.fstat(fd).st_mode): raise OSError("synthetic directory fsync failure")
                return real_fsync(fd)
            with patch.object(r.os, "fsync", side_effect=fail_directory), patch.object(r, "Client", return_value=api):
                with self.assertRaisesRegex(OSError, "directory fsync failure"):
                    r.apply_plan(config, plan, manifest, stage_only=True)
                api.post.assert_not_called()
                api.add_stopped.assert_not_called()

    def test_verified_localized_legacy_tracker_rows_only_establish_membership(self):
        rows = [{"url": "https://tracker.example/announce", "status": "translated status", "msg": ""}]
        api = Mock()
        for version in (b"4.1.0", b"4.1.4", b"4.1.5", b"4.1.0-custom"):
            with self.subTest(version=version):
                api.request.side_effect = lambda endpoint, **_: version if endpoint == "app/version" else rows
                expected = {"tracker.example"} if version in (b"4.1.0", b"4.1.4") else set()
                self.assertEqual(r.observed_tracker_hosts(api, TEST_HASH), expected)
                self.assertFalse(r.tracker_health(api, TEST_HASH, ["tracker.example"]))

    @unittest.skipUnless(r.os.name == "posix", "native durable directory synchronization requires POSIX")
    def test_recheck_receipt_directory_sync_failure_is_known_unsent(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp); manifest = root / "manifest.json"
            raw, _ = torrent(); path = root / "archive.torrent"; path.write_bytes(raw)
            meta = r.metadata(raw)
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": meta["hash"], "metadata_path": str(path), "metadata_digest": meta["digest"],
                     "save_path": "/torrents/radarr", "category": "radarr", "original_tags": "", "status": "added-stopped", "present": False,
                     "managed_by_recovery": True, "restored_added_on": 1}
            bind_tracker_scope(config, entry, meta)
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])},
                    "data_root": str(root), "client_root": "/torrents", "entries": [entry]}
            row = {"hash": meta["hash"], "added_on": 1, "category": r.RECOVERY_CATEGORY, "tags": r.HOLD_TAG, "state": "stoppedUP", "progress": 1,
                   "save_path": entry["save_path"], "auto_tmm": False}
            api = Mock(version=(4, 6))
            api.request.side_effect = lambda endpoint: {"torrents/info?hashes=" + meta["hash"]: [row], "torrents/trackers?hash=" + meta["hash"]: tracker_rows(meta)}[endpoint]
            real_fsync = r.os.fsync
            def fail_receipt_directory(fd):
                if stat.S_ISDIR(r.os.fstat(fd).st_mode) and json.loads(manifest.read_text())["entries"][0].get("recheck_pending"):
                    raise OSError("synthetic receipt fsync failure")
                return real_fsync(fd)
            with patch.object(r.os, "fsync", side_effect=fail_receipt_directory), patch.object(r, "Client", return_value=api):
                with self.assertRaisesRegex(OSError, "receipt fsync failure"):
                    r.apply_plan(config, plan, manifest)
                self.assertNotIn("torrents/recheck", [call.args[0] for call in api.post.call_args_list])
                self.assertNotIn("torrents/start", [call.args[0] for call in api.post.call_args_list])

    def test_non_ascii_or_ambiguous_client_provenance_fails_before_client_construction(self):
        settings = {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}
        for config in ({"TorrentClient": {"qBit-Straße": settings}}, {"qBit-Straße": settings},
                       {"TorrentClient": {"qBit-Strasse": settings}, "Trackers": [{"URI": "tracker.example", "ClientIds": ["qBit-Straße"]}]},
                       {"TorrentClient": {"qBit-S": settings, "qBit-ſ": {**settings, "Disabled": True}}}):
            with self.subTest(config=config), patch.object(r, "Client") as api:
                with self.assertRaisesRegex(ValueError, "ASCII instance IDs"):
                    r.make_plan(config, Path("unused"), {}, Path("unused"), "/torrents")
                with self.assertRaisesRegex(ValueError, "ASCII instance IDs"):
                    r.apply_plan(config, {}, Path("unused"))
                api.assert_not_called()
        config = {"TorrentClient": {"qBit-Strasse": settings}}
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp); dbpath = root / "history.db"
            db = r.sqlite3.connect(dbpath)
            db.execute("create table torrentlibrary(qbitinstance text, hash text, category text)")
            db.execute("create table torrentarr_maintenance_state(Key text, Data text)")
            for library_rows, history_rows, error in (
                ([("qBit-Straße", TEST_HASH, "foreign")], [], "ASCII instance IDs"),
                ([("qBit-Strasse", TEST_HASH, "movies")], [(f"QBIT-STRAßE|{TEST_HASH}|native-limits", "{}")], "ASCII instance IDs"),
                ([("qBit-Strasse", TEST_HASH, "movies"), ("QBIT-STRASSE", TEST_HASH.upper(), "other")], [], "Ambiguous duplicate torrent library identity"),
                ([("qBit-Strasse", TEST_HASH, "movies"), ("qbit-strasse", TEST_HASH, "movies")], [], "Ambiguous duplicate torrent library identity"),
                ([], [(f"QBIT-STRASSE|{TEST_HASH}|native-limits", "{}"), (f"qbit-strasse|{TEST_HASH.upper()}|native-limits", "{}")], "Ambiguous duplicate recovery history identity")):
                db.execute("delete from torrentlibrary"); db.execute("delete from torrentarr_maintenance_state")
                db.executemany("insert into torrentlibrary values(?,?,?)", library_rows)
                db.executemany("insert into torrentarr_maintenance_state values(?,?)", history_rows); db.commit()
                with self.subTest(rows=library_rows, history=history_rows), patch.object(r, "Client") as api:
                    with self.assertRaisesRegex(ValueError, error):
                        r.make_plan(config, dbpath, {}, root, "/torrents")
                    api.assert_not_called()
            db.close()
            valid = r.client_binding(settings)
            for bindings, entry_id in (({"qBit-Straße": valid}, "qBit-Strasse"), ({"qBit-Strasse": valid}, "qBit-Straße")):
                plan = {"version": r.MANIFEST_VERSION, "client_bindings": bindings, "entries": [{"client": entry_id, "hash": TEST_HASH}]}
                with patch.object(r, "Client") as api:
                    with self.assertRaisesRegex(ValueError, "ASCII instance IDs"):
                        r.apply_plan(config, plan, root / "manifest.json")
                    api.assert_not_called()

    def test_endpoint_binding_matches_dotnet_uri_and_unsupported_hosts_do_not_connect(self):
        # Golden digests from QBittorrentClient.TagLockEndpoint's exact .NET Uri expression.
        for host, port, digest in (
            ("http://EXAMPLE.COM", 8080, "4675F38DA66582EBA950E5AE279B6A8B3E4BDB67D7A7B2689B46FA7B25ED3222"),
            ("http://example.com", 80, "97017877D3CFB5245900BFAAC19F464F03E3D503B9CE930C07CEB5575C534E43"),
            ("https://example.com", 443, "E8F542052597BA2D83069BC3A8887FE17954753E1ED33A54F55753C16742653B"),
            ("https://EXAMPLE.COM", 8443, "D756485B05992DBA1FF5DE424E78D43CE13500CEC723FCB9BC14A01DDF6AEDF2"),
            ("192.168.0.110", 8080, "AC8EA25AB745B14384B9708E6437D1E9BE987EA6453854723920F25EF0A4F9AB"),
            ("localhost", 80, "8F282D40E260C30D2AFD535B2D64457B8ADF6F234BC0747002A2BFF290C4FC35")):
            with self.subTest(host=host, port=port):
                config = {"Host": host, "Port": port}
                self.assertEqual(r.native_endpoint_binding(config), digest)
                self.assertTrue(r.client_base(config).endswith(f":{port}/api/v2/"))
        for host, port in (("https://proxy.example/tenant", 443), ("client.example:8080", 80), ("https://client.example/", 443),
                           ("http://user:pass@client.example", 80), ("https://client.example?tenant=1", 443), ("https://client.example#fragment", 443),
                           ("127.000.000.001", 8080), ("0x7f000001", 8080), ("[::c0a8:101]", 8080), ("[2001:db8::1]", 8080),
                           ("bücher.example", 8080), ("client", True), ("client", 0), ("client", 65536)):
            settings = {"Host": host, "Port": port, "CategorySeeding": {"RemoveTorrent": -1}}
            config = {"TorrentClient": {"client": settings}}
            with self.subTest(host=host, port=port), patch.object(r, "Client") as api:
                with self.assertRaisesRegex(ValueError, "Unsupported recovery client"):
                    r.make_plan(config, Path("unused"), {}, Path("unused"), "/torrents")
                with self.assertRaisesRegex(ValueError, "Unsupported recovery client"):
                    r.apply_plan(config, {}, Path("unused"))
                api.assert_not_called()
            with patch.object(r.urllib.request, "build_opener") as opener:
                with self.assertRaisesRegex(ValueError, "Unsupported recovery client"):
                    r.Client(settings)
                opener.assert_not_called()

    def test_scoped_history_time_only_receipts_and_ascii_aliases_recover_exact_bound_library_scope(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp); data = root / "data"; (data / "movies" / "manual").mkdir(parents=True)
            settings = {"Host": "https://example.com", "Port": 443, "CategorySeeding": {"RemoveTorrent": -1}}
            config = {"TorrentClient": {"qBit-Main": settings}, "Trackers": [{"Name": "synthetic", "URI": "tracker.example", "ClientIds": ["QBIT-MAIN"]}]}
            endpoint = r.native_endpoint_binding(settings)
            wrong_endpoint = "A" * 64
            dbpath = root / "history.db"; db = r.sqlite3.connect(dbpath)
            db.execute("create table torrentlibrary(qbitinstance text, hash text, category text, clientendpointbinding text, torrentaddedon integer, clientcategory text)")
            db.execute("create table torrentarr_maintenance_state(Key text, Data text)")
            archive, expected = {}, {}
            fingerprint = "protection-v2:{}:endpoint:" + endpoint + ":announce:" + "B" * 64
            fingerprint_hash = hashlib.sha256(fingerprint.encode()).hexdigest().upper()
            cases = [
                ("time", "native-limits:" + endpoint, {"PreviousTimeLimit": 120}, endpoint, 1, True),
                ("inactive", "native-limits:" + endpoint, {"PreviousInactiveTimeLimit": 0}, endpoint, 1, True),
                ("ratio", "native-limits:" + endpoint, {"PreviousRatioLimit": 1}, endpoint, 1, True),
                ("mismatched", "native-limits:" + wrong_endpoint, {"PreviousTimeLimit": 120}, endpoint, 1, False),
                ("library-endpoint", "native-limits:" + endpoint, {"PreviousTimeLimit": 120}, wrong_endpoint, 1, False),
                ("incarnation", "native-limits:" + endpoint, {"PreviousTimeLimit": 120}, endpoint, 2, False),
                ("legacy-unbound", "native-limits", {"PreviousTimeLimit": 120}, endpoint, 1, False),
                ("unknown-library", "native-limits:" + endpoint, {"PreviousTimeLimit": 120}, None, 1, False),
                ("no-raw-library-id", "native-limits:" + endpoint, {"PreviousTimeLimit": 120}, None, None, False),
                ("malformed-prior", "native-limits:" + endpoint, {"PreviousTimeLimit": True}, endpoint, 1, False),
                ("protection", "protection:tracker.example:" + fingerprint_hash, {"PolicyFingerprint": fingerprint}, endpoint, 1, True),
                ("protection-unbound", "protection:tracker.example:" + endpoint, {"PolicyFingerprint": fingerprint}, endpoint, 1, False),
            ]
            for name, kind, evidence, lib_endpoint, lib_added, eligible in cases:
                filename = name + ".mkv"
                raw, _ = torrent(filename.encode()); path = root / (name + ".torrent"); path.write_bytes(raw)
                (data / "movies" / "manual" / filename).write_bytes(b"test")
                meta = {**r.metadata(raw), "metadata_path": str(path)}; h = meta["hash"]
                archive[h] = meta; expected[name] = (h, eligible)
                if name != "no-raw-library-id":
                    db.execute("insert into torrentlibrary values(?,?,?,?,?,?)", ("QbIt-MAIN", h.upper(), "movies", lib_endpoint, lib_added, "movies/manual"))
                db.execute("insert into torrentarr_maintenance_state values(?,?)", (f"qbit-main|{h}|{kind}", json.dumps({**evidence, "AddedOn": 1})))
            db.commit(); db.close()
            rows = []
            api = Mock(version=(4, 6))
            def request(endpoint_path):
                if endpoint_path.startswith("torrents/info"): return rows
                if endpoint_path == "torrents/categories": return {"movies/manual": {"savePath": "/torrents/movies/manual"}, r.RECOVERY_CATEGORY: {}}
                if endpoint_path == "app/preferences": return {"save_path": "/torrents"}
                if endpoint_path.startswith("torrents/trackers?"): return tracker_rows(archive[expected["time"][0]])
                raise AssertionError(endpoint_path)
            api.request.side_effect = request
            with patch.object(r, "Client", return_value=api):
                plan = r.make_plan(config, dbpath, archive, data, "/torrents")
            entries = {entry["hash"]: entry for entry in plan["entries"]}
            self.assertEqual(len(entries), len(cases))
            for name, (h, eligible) in expected.items():
                entry = entries[h]
                with self.subTest(name=name):
                    self.assertEqual(entry["status"], "ready" if eligible else "historical-endpoint-unconfirmed")
                    if eligible:
                        self.assertEqual(entry["historical_endpoint"], endpoint)
                        self.assertEqual(entry["historical_added_on"], 1)
                        self.assertEqual(entry["category"], "movies/manual")
            positive = entries[expected["time"][0]]
            wrong = {**positive, "historical_endpoint": wrong_endpoint}
            bad_plan = {**plan, "entries": [wrong]}
            with patch.object(r, "Client") as client:
                r.apply_plan(config, bad_plan, root / "bad.json", stage_only=True)
                self.assertEqual(wrong["blocker"], "historical-endpoint-unconfirmed")
                client.assert_not_called()
            def add_stopped(raw, save, tag):
                rows.append({"hash": positive["hash"], "added_on": int(r.time.time()), "category": r.RECOVERY_CATEGORY,
                             "tags": r.HOLD_TAG + "," + tag, "state": "stoppedUP", "progress": 1, "save_path": save, "auto_tmm": False})
            api.add_stopped.side_effect = add_stopped
            recased = {**config, "TorrentClient": {"QBIT-MAIN": settings}}
            with patch.object(r, "Client", return_value=api):
                r.apply_plan(recased, {**plan, "entries": [positive]}, root / "manifest.json", stage_only=True)
            self.assertEqual(positive["status"], "added-stopped")
            api.add_stopped.assert_called_once()
            self.assertEqual(api.add_stopped.call_args.args[1], "/torrents/movies/manual")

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
        torrent = {"hash": TEST_HASH, "share_limit_action": "Stop", "share_limits_mode": "And"}
        r.set_unlimited(api, torrent)
        self.assertEqual(calls[0]["shareLimitAction"], "Stop")
        self.assertEqual(calls[0]["shareLimitsMode"], "And")
        self.assertEqual(calls[0]["ratioLimit"], -1)
        with self.assertRaises(RuntimeError): r.set_unlimited(api, {"hash": TEST_HASH})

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
            db.execute("insert into torrentlibrary values('client',?,'movies')", (TEST_HASH,))
            db.execute("insert into torrentarr_maintenance_state values(?,?)", (f"CLIENT|{TEST_HASH.upper()}|protection:tracker.example:legacy", json.dumps({"AddedOn": 1})))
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
                    api.post("torrents/stop", hashes=TEST_HASH)
                    api.post("torrents/start", hashes=TEST_HASH)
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
            bind_tracker_scope(config, entry, meta)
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
                    if endpoint == "torrents/info": return [{"hash": WITNESS_HASH, "tracker": "https://tracker.example"}]
                    if endpoint.startswith("torrents/trackers?"): return [{"url": "https://tracker.example/announce", "tier": 0, "status": 2 if self.healthy else 4, "msg": "" if self.healthy else "Host not found"}]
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
                self.assertTrue(entry["recheck_pending"]["observed"])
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
            api.request.return_value = [{"hash": TEST_HASH, "tags": "favorite, QBITRR-IGNORED", "category": "radarr", "added_on": 1,
                                         "state": "stoppedUP", "save_path": "/torrents/radarr", "progress": 1}]
            config = {"TorrentClient": {"client": {"Host": "client", "CategorySeeding": {"RemoveTorrent": -1}}}}
            entry = {"client": "client", "hash": TEST_HASH, "status": "queued", "managed_by_recovery": True}
            plan = {"version": r.MANIFEST_VERSION, "client_bindings": {"client": r.client_binding(config["TorrentClient"]["client"])}, "entries": [entry]}
            with patch.object(r, "Client", return_value=api):
                r.apply_plan(config, plan, manifest)
            self.assertEqual(entry["status"], "manual-excluded")
            api.post.assert_not_called()
            api.add_stopped.assert_not_called()

    def test_release_preserves_preexisting_recovery_tag(self):
        api = Mock()
        entry = {"hash": TEST_HASH, "category": "radarr", "original_tags": f"{r.HOLD_TAG}, favorite", "restored_added_on": 1,
                 "save_path": "/torrents/radarr"}
        row = {"hash": TEST_HASH, "category": r.RECOVERY_CATEGORY, "tags": f"{r.HOLD_TAG}, favorite", "added_on": 1,
               "state": "stalledUP", "save_path": "/torrents/radarr", "progress": 1, "auto_tmm": False}
        api.request.return_value = [row]
        api.post.side_effect = lambda endpoint, **fields: row.update(category=fields["category"])
        r.release_recovery_hold(api, entry, row)
        api.post.assert_called_once_with("torrents/setCategory", hashes=TEST_HASH, category="radarr")
        self.assertTrue(entry["hold_released"])

    def test_release_keeps_hold_when_category_change_is_unconfirmed(self):
        api = Mock()
        torrent = {"hash": TEST_HASH, "category": r.RECOVERY_CATEGORY, "tags": r.HOLD_TAG, "added_on": 1,
                   "state": "stalledUP", "save_path": "/torrents/radarr", "progress": 1, "auto_tmm": False}
        entry = {"hash": TEST_HASH, "category": "radarr", "original_tags": "", "restored_added_on": 1,
                 "save_path": "/torrents/radarr"}
        api.request.return_value = [torrent]
        with self.assertRaisesRegex(ValueError, "recovery-hold-unconfirmed"):
            r.release_recovery_hold(api, entry, torrent)
        api.post.assert_called_once_with("torrents/setCategory", hashes=TEST_HASH, category="radarr")
        self.assertNotIn("hold_released", entry)

    def test_release_never_restores_category_or_removes_hold_after_placement_changes(self):
        entry = {"hash": TEST_HASH, "category": "radarr", "original_tags": "", "restored_added_on": 1,
                 "save_path": "/torrents/old", "data_save_path": "/torrents/verified"}
        initial = {"hash": TEST_HASH, "category": r.RECOVERY_CATEGORY, "tags": r.HOLD_TAG, "added_on": 1,
                   "state": "stalledUP", "save_path": "/torrents/verified", "progress": 1, "auto_tmm": False}
        for change in ({"auto_tmm": True}, {"save_path": "/torrents/elsewhere"}, {"save_path": "/torrents/old"}):
            with self.subTest(change=change):
                api = Mock()
                api.request.return_value = [{**initial, **change}]
                with self.assertRaisesRegex(ValueError, "recovery-placement-changed"):
                    r.release_recovery_hold(api, entry, initial)
                api.post.assert_not_called()
                self.assertNotIn("hold_released", entry)
        api = Mock()
        api.request.return_value = [{k: v for k, v in initial.items() if k != "auto_tmm"}]
        with self.assertRaisesRegex(ValueError, "recovery-placement-changed"):
            r.release_recovery_hold(api, entry, initial)
        api.post.assert_not_called()
        # If category mutation is acknowledged but placement changed, the recovery tag survives.
        for change in ({"auto_tmm": True}, {"save_path": "/torrents/elsewhere"}):
            with self.subTest(after_category=change):
                api = Mock()
                api.request.side_effect = [[initial], [{**initial, "category": "radarr", **change}]]
                with self.assertRaisesRegex(ValueError, "recovery-placement-changed"):
                    r.release_recovery_hold(api, entry, initial)
                api.post.assert_called_once_with("torrents/setCategory", hashes=TEST_HASH, category="radarr")
                self.assertNotIn("hold_released", entry)



if __name__ == "__main__": unittest.main()

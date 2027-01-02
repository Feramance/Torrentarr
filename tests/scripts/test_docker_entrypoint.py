"""Exercise the POSIX entrypoint without changing real filesystem ownership."""

import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


ENTRYPOINT = Path(__file__).resolve().parents[2] / "docker-entrypoint.sh"


@unittest.skipUnless(os.name == "posix" and shutil.which("sh"), "POSIX entrypoint")
class DockerEntrypointTests(unittest.TestCase):
    def run_entrypoint(self, variables, discover_config=False):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            bin_dir = root / "bin"
            bin_dir.mkdir()
            config = root / "config" / "config.toml"
            alias_config = root / "alias-config" / "config.toml"
            data = root / "state"
            alias_data = root / "shared-media"
            cwd = root / "work"
            cwd.mkdir()
            discovered = cwd / ".config" / "config.toml"
            for path in (config.parent, alias_config.parent, data, alias_data):
                path.mkdir()
            if discover_config:
                discovered.parent.mkdir()
                discovered.touch()
            log = root / "chown-log"
            log.touch()
            # Never run real chown, mkdir, gosu or a root check, including /config and /data.
            commands = {
                "id": "printf '0\\n'",
                "mkdir": ":",
                "chown": 'printf "%s\\n" "$*" >> "$OWNERSHIP_LOG"',
                "gosu": ":",
                "readlink": 'realpath -m -- "$2"',
            }
            for name, body in commands.items():
                mock = bin_dir / name
                mock.write_text("#!/bin/sh\n" + body + "\n")
                mock.chmod(0o755)
            names = ("TORRENTARR_CONFIG", "QBITRR_CONFIG", "TORRENTARR_OVERRIDES_DATA_PATH", "QBITRR_OVERRIDES_DATA_PATH")
            env = {key: value for key, value in os.environ.items() if key not in names}
            paths = {"config": str(config), "alias_config": str(alias_config), "data": str(data), "alias_data": str(alias_data)}
            env.update({"OWNERSHIP_LOG": str(log), "PATH": str(bin_dir) + os.pathsep + os.environ["PATH"], "PUID": "12345", "PGID": "12346"})
            env.update({key: value.format(**paths) for key, value in variables.items()})
            subprocess.run(["sh", str(ENTRYPOINT), "--version"], cwd=cwd, env=env, check=True, capture_output=True, text=True)
            recursive = [line.split(" ", 2)[2] for line in log.read_text().splitlines() if line.startswith("-R ")]
            return {"config": str(config.parent), "alias_config": str(alias_config.parent), "data": str(data),
                    "alias_data": str(alias_data), "discovered": str(discovered.parent)}, recursive

    def test_explicit_empty_primary_data_override_does_not_chown_legacy_media_alias(self):
        paths, recursive = self.run_entrypoint({
            "TORRENTARR_CONFIG": "{config}", "TORRENTARR_OVERRIDES_DATA_PATH": "", "QBITRR_OVERRIDES_DATA_PATH": "{alias_data}"
        })
        self.assertEqual(recursive, [paths["config"]])

    def test_legacy_data_override_applies_only_when_primary_is_absent(self):
        paths, recursive = self.run_entrypoint({"TORRENTARR_CONFIG": "{config}", "QBITRR_OVERRIDES_DATA_PATH": "{alias_data}"})
        self.assertEqual(recursive, [paths["config"], paths["alias_data"]])

    def test_primary_data_override_wins_when_both_are_set(self):
        paths, recursive = self.run_entrypoint({
            "TORRENTARR_CONFIG": "{config}", "TORRENTARR_OVERRIDES_DATA_PATH": "{data}", "QBITRR_OVERRIDES_DATA_PATH": "{alias_data}"
        })
        self.assertEqual(recursive, [paths["config"], paths["data"]])

    def test_legacy_config_alias_when_primary_absent(self):
        paths, recursive = self.run_entrypoint({"QBITRR_CONFIG": "{alias_config}"})
        self.assertEqual(recursive, [paths["alias_config"]])

    def test_explicit_empty_primary_config_suppresses_alias_and_discovers_default(self):
        paths, recursive = self.run_entrypoint({"TORRENTARR_CONFIG": "", "QBITRR_CONFIG": "{alias_config}"}, discover_config=True)
        self.assertEqual(recursive, [paths["discovered"]])

    def test_primary_config_wins_when_both_are_set(self):
        paths, recursive = self.run_entrypoint({"TORRENTARR_CONFIG": "{config}", "QBITRR_CONFIG": "{alias_config}"})
        self.assertEqual(recursive, [paths["config"]])

    def test_relative_config_uses_actual_working_directory(self):
        paths, recursive = self.run_entrypoint({"TORRENTARR_CONFIG": "../config/config.toml"})
        self.assertEqual(recursive, [paths["config"]])

    def test_explicit_config_escaping_docker_root_uses_normalized_parent(self):
        paths, recursive = self.run_entrypoint({"TORRENTARR_CONFIG": "/config/..{config}"})
        self.assertEqual(recursive, [paths["config"]])

    def test_explicit_nested_docker_config_keeps_standard_data_root(self):
        _, recursive = self.run_entrypoint({"QBITRR_CONFIG": "/config/nested/config.toml"})
        self.assertEqual(recursive, ["/config"])


if __name__ == "__main__":
    unittest.main()

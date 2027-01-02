"""Run with Python, PyYAML and bump2version installed; never contacts GitHub."""
import ast
import configparser
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest

import yaml


ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = yaml.safe_load((ROOT / ".github/workflows/release.yml").read_text())
JOBS = WORKFLOW["jobs"]


def step(job, name):
    return next(item for item in JOBS[job]["steps"] if item.get("name") == name)


def run_script(script, cwd, **env):
    return subprocess.run(
        ["bash", "-e", "-o", "pipefail", "-c", script],
        cwd=cwd, env={**os.environ, **env}, capture_output=True, text=True,
    )


class ReleaseWorkflowTests(unittest.TestCase):
    def test_scripts_parse(self):
        for job in JOBS.values():
            for item in job.get("steps", []):
                if "run" not in item:
                    continue
                script = re.sub(r"\$\{\{.*?\}\}", "placeholder", item["run"])
                result = subprocess.run(["bash", "-n"], input=script, text=True,
                                        capture_output=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                for code in re.findall(r"<<'PYEOF'\n(.*?)\nPYEOF", script, re.S):
                    ast.parse(code)

    def test_release_type_selection(self):
        script = step("prepare_release", "Determine release type")["run"]
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "output"
            for release_type in ("patch", "minor", "major", "build"):
                for event in ("push", "workflow_dispatch"):
                    output.write_text("")
                    result = run_script(
                        script, directory, EVENT_NAME=event,
                        COMMIT_MESSAGE=f"[{release_type}] release",
                        INPUT_RELEASE_TYPE=release_type, GITHUB_OUTPUT=str(output),
                        REQUESTED_SHA="a"*40, GITHUB_SHA="a"*40,
                    )
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(output.read_text(), f"value={release_type}\n")
            result = run_script(
                script, directory, EVENT_NAME="push", COMMIT_MESSAGE="ordinary commit",
                INPUT_RELEASE_TYPE="", GITHUB_OUTPUT=str(output),
                REQUESTED_SHA="a"*40, GITHUB_SHA="a"*40,
            )
            self.assertNotEqual(result.returncode, 0)

    def test_release_prs_use_stable_identity_and_full_gate(self):
        script = (ROOT / "scripts/merge-release-pr.sh").read_text()
        self.assertIn('automation/release-$GITHUB_RUN_ID-$kind', script)
        self.assertNotIn("GITHUB_RUN_ATTEMPT", script)
        self.assertIn('scripts/pr-ci-ready.sh', script)
        self.assertIn('--match-head-commit "$expected"', script)
        self.assertIn('test "$(git rev-parse "$hash^")" = "$source_sha"', script)
        self.assertNotIn("[skip ci]", script)
        self.assertIn("scripts/wait-ci-gate.sh", (ROOT / ".github/workflows/release.yml").read_text())

    def test_all_bumps_keep_version_fields_consistent(self):
        config = configparser.ConfigParser(interpolation=None)
        config.read(ROOT / ".bumpversion.cfg")
        major, minor, patch, build = map(
            int, re.fullmatch(r"(\d+)\.(\d+)\.(\d+)-(\d+)",
                             config["bumpversion"]["current_version"]).groups(),
        )
        expected = {
            "patch": f"{major}.{minor}.{patch + 1}-1",
            "minor": f"{major}.{minor + 1}.0-1",
            "major": f"{major + 1}.0.0-1",
            "build": f"{major}.{minor}.{patch}-{build + 1}",
        }
        schema_files = ["src/Torrentarr.Core/Configuration/TorrentarrConfig.cs",
                        "src/Torrentarr.Core/Configuration/ConfigurationLoader.cs", "config.example.toml"]
        loader = (ROOT / schema_files[1]).read_text()
        self.assertIn(f'ReleaseConfigVersion = "{major}.{minor}.{patch}";', loader)
        # The expected config schema version comes only from the release version bumped here.
        # Migrations must not pin their own schema version.
        self.assertIn("Version.Parse(ReleaseConfigVersion)", loader)
        self.assertNotIn("Migration.SchemaVersion", loader)
        schema = f"{major}.{minor}.{patch}"
        self.assertIn("ConfigVersion { get; set; } = ConfigurationLoader.ExpectedConfigVersion;",
                      (ROOT / schema_files[0]).read_text())
        self.assertIn(f'ConfigVersion = "{schema}"', (ROOT / schema_files[2]).read_text())
        files = [section.split(":", 2)[2] for section in config.sections()
                 if section.startswith("bumpversion:file:")]
        for release_type, version in expected.items():
            with self.subTest(release_type=release_type), tempfile.TemporaryDirectory() as directory:
                destination = Path(directory)
                for filename in [".bumpversion.cfg", *files, *schema_files]:
                    target = destination / filename
                    target.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(ROOT / filename, target)
                result = run_script(
                    step("prepare_release", "Bump project version")["run"],
                    directory, RELEASE_TYPE=release_type,
                )
                self.assertEqual(result.returncode, 0, result.stderr)
                result = run_script(
                    step("prepare_release", "Update all version fields")["run"], directory,
                )
                self.assertEqual(result.returncode, 0, result.stderr)
                props = (destination / "Directory.Build.props").read_text()
                self.assertIn(f"<Version>{version}</Version>", props)
                numeric = version.replace("-", ".")
                for field in ("AssemblyVersion", "FileVersion"):
                    self.assertIn(f"<{field}>{numeric}</{field}>", props)
                for filename in files:
                    text = (destination / filename).read_text()
                    if filename == schema_files[1]:
                        self.assertIn(f'ReleaseConfigVersion = "{version.split("-")[0]}";', text)
                        self.assertNotIn("Migration.SchemaVersion", text)
                    else:
                        self.assertIn(version, text)
                # The schema generator synchronizes the example after the release version bump.
                for filename in schema_files:
                    if filename != schema_files[1]:
                        self.assertEqual((destination / filename).read_text(), (ROOT / filename).read_text())

    def test_changelog_works_before_draft_tag_exists(self):
        with tempfile.TemporaryDirectory() as directory:
            env = {
                "GIT_AUTHOR_NAME": "Release test", "GIT_AUTHOR_EMAIL": "test@example.com",
                "GIT_COMMITTER_NAME": "Release test",
                "GIT_COMMITTER_EMAIL": "test@example.com",
                "GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": os.devnull,
            }
            def git(*args):
                result = subprocess.run(
                    ["git", *args], cwd=directory, env={**os.environ, **env},
                    capture_output=True, text=True,
                )
                self.assertEqual(result.returncode, 0, result.stderr)
                return result.stdout.strip()

            git("init")
            changelog = Path(directory) / "CHANGELOG.md"
            changelog.write_text("# Changelog\n\n")
            git("add", "CHANGELOG.md")
            git("commit", "-m", "old change")
            git("tag", "v1.0.0-1")
            git("commit", "--allow-empty", "-m", "[patch] Fix release regression")
            for index in range(55):
                git("commit", "--allow-empty", "-m", f"fix: regression case {index:02d}")
            git("commit", "--allow-empty", "-m", "[skip ci] Bump version to v1.0.1-1")
            code = f"python3 {ROOT / 'scripts/generate-release-changelog.py'}"
            result = run_script(code, directory, VERSION="1.0.1-1", GITHUB_REPOSITORY="example/repository")
            self.assertEqual(result.returncode, 0, result.stderr)
            notes = changelog.read_text()
            self.assertIn("Fix release regression", notes)
            self.assertIn("regression case 00", notes)
            repeated = run_script(code, directory, VERSION="1.0.1-1", GITHUB_REPOSITORY="example/repository")
            self.assertEqual(repeated.returncode, 0, repeated.stderr)
            self.assertEqual(notes, changelog.read_text())
            self.assertNotIn("old change", notes)
            self.assertNotIn("Bump version", notes)
            self.assertEqual(git("tag", "--list", "v1.0.1-1"), "")

    def test_artifacts_are_pinned_and_publication_waits_for_success(self):
        sha = "${{ needs.prepare_release.outputs.release_hash }}"
        for job in ("build_binaries", "build_docker", "docker_candidate"):
            self.assertEqual(JOBS[job]["with"]["revision"], sha)
        self.assertIn("attach_binaries", JOBS["publish_release"]["needs"])
        self.assertIn("changelog", JOBS["publish_release"]["needs"])
        self.assertIn("docker_candidate", JOBS["publish_release"]["needs"])
        self.assertIn("queue: max", (ROOT / ".github/workflows/release.yml").read_text())
        upload = step("attach_binaries", "Upload to draft and verify downloaded assets")["run"]
        self.assertIn(".isDraft", upload)
        self.assertIn("sha256sum --strict -c SHA256SUMS", upload)
        publish = JOBS["publish_release"]["steps"]
        names = [item.get("name") for item in publish]
        self.assertLess(names.index("Publish verified version tags"), names.index("Publish release after all required gates"))
        self.assertLess(names.index("Publish release after all required gates"), names.index("Promote release channels"))
        self.assertNotIn("always()", JOBS["publish_release"].get("if", ""))


if __name__ == "__main__":
    unittest.main()

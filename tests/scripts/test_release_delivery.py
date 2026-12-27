"""Exercise publication decisions with a mocked registry; no network or credentials."""

import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

import yaml


ROOT = Path(__file__).parents[2]
DIGEST = "sha256:" + "a" * 64
OTHER = "sha256:" + "b" * 64


class DockerPromotionTests(unittest.TestCase):
    def promote(self, current, mode, error=""):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            docker = root / "docker"
            docker.write_text(r"""#!/usr/bin/env python3
import json, os, sys
from pathlib import Path
root = Path(os.environ["MOCK_ROOT"])
args = sys.argv[1:]
if args[2] == "inspect":
    state = root / "digest"
    if state.exists():
        print("Digest: " + state.read_text())
    elif os.environ["REGISTRY_ERROR"]:
        print(os.environ["REGISTRY_ERROR"], file=sys.stderr)
        sys.exit(1)
    elif os.environ["CURRENT"]:
        print("Digest: " + os.environ["CURRENT"])
    else:
        print("manifest unknown", file=sys.stderr)
        sys.exit(1)
elif args[2] == "create":
    (root / "digest").write_text(args[-1].split("@")[1])
    (root / "created").write_text(json.dumps(args))
else:
    sys.exit(2)
""")
            docker.chmod(0o755)
            env = dict(os.environ, PATH=f"{root}:{os.environ['PATH']}", MOCK_ROOT=str(root),
                       CURRENT=current, REGISTRY_ERROR=error)
            result = subprocess.run(
                ["bash", str(ROOT / "scripts/promote-docker-image.sh"), "example/repo", DIGEST, mode, "v1"],
                capture_output=True, text=True, env=env,
            )
            return result, (root / "created").exists()

    def test_existing_version_is_never_replaced(self):
        result, created = self.promote(OTHER, "immutable")
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(created)

    def test_resume_existing_matching_digest_is_a_no_op(self):
        result, created = self.promote(DIGEST, "immutable")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse(created)

    def test_missing_version_or_mutable_channel_can_be_promoted(self):
        for current, mode in (("", "immutable"), (OTHER, "mutable")):
            with self.subTest(mode=mode):
                result, created = self.promote(current, mode)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertTrue(created)

    def test_registry_transport_failure_never_promotes(self):
        result, created = self.promote("", "immutable", "connection timed out")
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(created)


class DockerCandidateTests(unittest.TestCase):
    def publish(self, errors, invalid_digest=False):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            docker = root / "docker"
            docker.write_text(r"""#!/usr/bin/env python3
import json, os, sys
from pathlib import Path
root = Path(os.environ["MOCK_ROOT"])
args = sys.argv[1:]
log = root / "calls"
previous = [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []
with log.open("a") as stream:
    print(json.dumps(args), file=stream)
if args[0] == "load":
    (root / "arch").write_text(Path(args[-1]).name.split("-")[1].split(".")[0])
elif args[:2] == ["image", "inspect"]:
    print("linux/" + (root / "arch").read_text())
elif args[0] == "tag":
    (root / "tag").write_text(args[-1])
elif args[0] == "push":
    assert args[1] == (root / "tag").read_text()
    if args[1].endswith("-amd64"):
        attempt = previous.count(args)
        errors = json.loads(os.environ["PUSH_ERRORS"])
        if attempt < len(errors):
            print("A layer already exists", file=sys.stderr)
            print(errors[attempt], file=sys.stderr)
            sys.exit(17)
    (root / args[1].rsplit(":", 1)[1]).touch()
elif args[:3] == ["buildx", "imagetools", "inspect"]:
    tag = args[-1].rsplit(":", 1)[1]
    if not (root / tag).exists():
        print("manifest unknown", file=sys.stderr)
        sys.exit(1)
    digit = "a" if tag.endswith("-amd64") else "b" if tag.endswith("-arm64") else "c"
    print("Digest: " + ("invalid" if os.environ["INVALID_DIGEST"] == "1" else "sha256:" + digit * 64))
elif args[:3] == ["buildx", "imagetools", "create"]:
    (root / args[4].rsplit(":", 1)[1]).touch()
else:
    raise SystemExit("Unexpected command " + str(args))
""")
            docker.chmod(0o755)
            sleep = root / "sleep"
            sleep.write_text('#!/bin/sh\nprintf "%s\\n" "$1" >> "$MOCK_ROOT/sleeps"\n')
            sleep.chmod(0o755)
            env = dict(os.environ, PATH=f"{root}:{os.environ['PATH']}", MOCK_ROOT=str(root),
                       PUSH_ERRORS=json.dumps(errors), INVALID_DIGEST=str(int(invalid_digest)))
            result = subprocess.run(
                ["bash", str(ROOT / "scripts/publish-docker-candidate.sh"), "example/repo", "candidate-42-1", str(root)],
                env=env, capture_output=True, text=True, timeout=15,
            )
            calls = [json.loads(line) for line in (root / "calls").read_text().splitlines()]
            sleeps = (root / "sleeps").read_text().splitlines() if (root / "sleeps").exists() else []
            return result, [call[1] for call in calls if call[0] == "push"], sleeps, [call for call in calls if call[:3] == ["buildx", "imagetools", "create"]]

    def test_unknown_blob_retries_exact_architecture_tag_and_publishes_verified_digests(self):
        result, pushes, sleeps, manifests = self.publish(["unknown blob"])
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.strip(), "sha256:" + "c" * 64)
        self.assertEqual(pushes, ["example/repo:candidate-42-1-amd64"] * 2 + ["example/repo:candidate-42-1-arm64"])
        self.assertEqual(sleeps, ["5"])
        self.assertEqual(manifests, [["buildx", "imagetools", "create", "--tag", "example/repo:candidate-42-1",
                                      "example/repo@" + DIGEST, "example/repo@" + OTHER]])

    def test_unknown_blob_exhaustion_fails_without_manifest(self):
        result, pushes, sleeps, manifests = self.publish(["unknown blob"] * 3)
        self.assertEqual(result.returncode, 17)
        self.assertEqual(pushes, ["example/repo:candidate-42-1-amd64"] * 3)
        self.assertEqual(sleeps, ["5", "10"])
        self.assertEqual(manifests, [])
        self.assertFalse(result.stdout)

    def test_other_push_errors_never_retry_or_publish(self):
        for message in ("denied: access forbidden", "unauthorized: authentication required", "unknown blob\ndenied: access forbidden"):
            with self.subTest(message=message):
                result, pushes, sleeps, manifests = self.publish([message])
                self.assertEqual(result.returncode, 17)
                self.assertEqual(pushes, ["example/repo:candidate-42-1-amd64"])
                self.assertEqual(sleeps, [])
                self.assertEqual(manifests, [])
                self.assertIn(message, result.stderr)

    def test_invalid_registry_digest_never_creates_manifest(self):
        result, pushes, sleeps, manifests = self.publish([], invalid_digest=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(pushes, ["example/repo:candidate-42-1-amd64"])
        self.assertEqual(sleeps, [])
        self.assertEqual(manifests, [])


class ReleaseRecoveryTests(unittest.TestCase):
    def test_retry_reuses_merged_version_pr_without_new_commit(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            repo = root / "repo"
            repo.mkdir()
            env = dict(os.environ, GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1",
                       GIT_AUTHOR_NAME="Release test", GIT_AUTHOR_EMAIL="test@example.com",
                       GIT_COMMITTER_NAME="Release test", GIT_COMMITTER_EMAIL="test@example.com")

            def git(*args):
                result = subprocess.run(["git", *args], cwd=repo, env=env, capture_output=True, text=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                return result.stdout.strip()

            git("init", "--initial-branch=master")
            names = [
                ".bumpversion.cfg", "Directory.Build.props", "Dockerfile", "docs/index.md",
                "src/Torrentarr.Core/Configuration/ConfigurationLoader.cs", "config.example.toml",
                "docs/configuration/config-file.md", "docs/configuration/maintenance-controls.md",
                "webui/src/config/configFields.generated.ts",
            ]
            for name in names:
                path = repo / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("current_version = 1.0.0-1\n" if name == ".bumpversion.cfg" else "original\n")
            git("add", ".")
            git("commit", "-m", "source")
            source = git("rev-parse", "HEAD")
            (repo / ".bumpversion.cfg").write_text("current_version = 1.0.1-1\n")
            git("add", ".bumpversion.cfg")
            git("commit", "-m", "chore(release): version v1.0.1-1")
            expected = git("rev-parse", "HEAD")
            git("remote", "add", "origin", str(repo))
            git("checkout", "--detach", source)
            (repo / ".bumpversion.cfg").write_text("current_version = 1.0.1-1\n")
            gh = root / "gh"
            gh.write_text(r"""#!/usr/bin/env python3
import os, sys
args = sys.argv[1:]
if args[:2] == ["pr", "list"]:
    print("42")
elif args[:2] == ["pr", "view"] and "state" in args:
    print("MERGED")
elif args[:2] == ["pr", "view"] and "mergeCommit" in args:
    print(os.environ["MERGED_SHA"])
else:
    raise SystemExit("Unexpected write operation " + str(args))
""")
            gh.chmod(0o755)
            output = root / "output"
            env.update(PATH=f"{root}:{env['PATH']}", MERGED_SHA=expected,
                       GITHUB_REPOSITORY="test/repo", GITHUB_RUN_ID="42", GITHUB_ACTOR="test",
                       GITHUB_OUTPUT=str(output))
            for _ in range(2):
                result = subprocess.run(
                    ["bash", str(ROOT / "scripts/merge-release-pr.sh"), "version", "1.0.1-1", source],
                    cwd=repo, env=env, capture_output=True, text=True,
                )
                self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(output.read_text().splitlines(), [f"value={expected}"] * 2)
            self.assertEqual(git("rev-parse", "master"), expected)
            self.assertEqual(git("rev-parse", "HEAD"), source)


class PullRequestGateTests(unittest.TestCase):
    def verify(self, gate_conclusion, classification_conclusion, fresh=True):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            gh = root / "gh"
            sha = "a" * 40
            gh.write_text('#!/bin/sh\ntest "$GH_TOKEN" = "read-only" || exit 1\nprintf "%s\n" "$PR_METADATA"\n')
            gh.chmod(0o755)
            python = root / "python3"
            python.write_text('#!/bin/sh\ntest "$GITHUB_TOKEN" = "read-only" || exit 1\nexit "$VERIFY_STATUS"\n')
            python.chmod(0o755)
            metadata = {
                "headRefOid": sha, "baseRefName": "master", "state": "OPEN", "isDraft": False,
                "statusCheckRollup": [
                    {"name": "CI gate", "status": "COMPLETED", "conclusion": gate_conclusion},
                    {"name": "automation/classification", "status": "COMPLETED", "conclusion": classification_conclusion},
                ],
            }
            env = dict(os.environ, PATH=f"{root}:{os.environ['PATH']}",
                       GITHUB_REPOSITORY="test/repo", GH_TOKEN="write-token", CHECKS_TOKEN="read-only",
                       VERIFY_STATUS="0" if fresh else "1", PR_METADATA=json.dumps(metadata))
            return subprocess.run(["bash", str(ROOT / "scripts/pr-ci-ready.sh"), "42", sha],
                                  env=env, capture_output=True, text=True).returncode

    def test_requires_full_gate_and_current_classification(self):
        self.assertEqual(self.verify("SUCCESS", "SUCCESS"), 0)
        self.assertNotEqual(self.verify("FAILURE", "SUCCESS"), 0)
        self.assertNotEqual(self.verify("SUCCESS", "FAILURE"), 0)
        self.assertNotEqual(self.verify("SUCCESS", "SUCCESS", fresh=False), 0)


class WorkflowSyntaxTests(unittest.TestCase):
    def test_all_embedded_bash_scripts_parse(self):
        import re

        for file in sorted((ROOT / ".github/workflows").glob("*.yml")):
            data = yaml.safe_load(file.read_text())
            for job in data["jobs"].values():
                for step in job.get("steps", []):
                    if "run" not in step:
                        continue
                    script = re.sub(r"\$\{\{.*?\}\}", "placeholder", step["run"])
                    with self.subTest(workflow=file.name, step=step.get("name")):
                        result = subprocess.run(["bash", "-n"], input=script, text=True, capture_output=True)
                        self.assertEqual(result.returncode, 0, result.stderr)

    def test_all_external_actions_are_pinned(self):
        import re

        for file in sorted((ROOT / ".github/workflows").glob("*.yml")):
            for ref in re.findall(r"(?m)^\s*(?:-\s*)?uses:\s+([^\s#]+)", file.read_text()):
                if ref.startswith("./"):
                    continue
                self.assertRegex(ref, r"@[a-f0-9]{40}$", file.name)


if __name__ == "__main__":
    unittest.main()

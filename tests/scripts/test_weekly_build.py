import json
import os
from pathlib import Path
import subprocess
import tempfile
import textwrap
import unittest


WORKFLOW = Path(__file__).parents[2] / '.github/workflows/weekly-build.yml'
NOW = 2000000000


class WeeklyBuildTests(unittest.TestCase):
    def run_gate(self, age=604801, paths='webui/package-lock.json\nCHANGELOG.md',
                 subjects='chore: update dependencies', event='schedule', opt_in='false',
                 releases=None, api_failure=False, git_failure='', count=1):
        step = WORKFLOW.read_text().split('      id: should_release\n', 1)[1]
        script = textwrap.dedent(step.split('      run: |\n', 1)[1].split('\n    - name:', 1)[0])
        if releases is None:
            releases = [[{'tag_name': 'v6.16.1-1', 'published_at': '2026-01-01T00:00:00Z', 'draft': False}]]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            commands = {
                'gh': '[[ "$API_FAILURE" != true ]] || exit 1\nprintf "%s" "$RELEASES"',
                'date': 'if [[ "$*" == *"-d"* ]]; then echo "$RELEASE_EPOCH"; else echo "$NOW"; fi',
                'git': '''
                    [[ "$1" != "$GIT_FAILURE" ]] || exit 1
                    case "$1" in
                      rev-list) echo "$COUNT" ;;
                      log) printf '%s\\n' "$SUBJECTS" ;;
                      diff) printf '%s\\n' "$PATHS" ;;
                      *) exit 1 ;;
                    esac
                ''',
            }
            for name, body in commands.items():
                executable = root / name
                executable.write_text('#!/bin/bash\n' + textwrap.dedent(body))
                executable.chmod(0o755)
            output = root / 'output'
            env = dict(os.environ, PATH=f'{root}:{os.environ["PATH"]}',
                       GITHUB_OUTPUT=str(output), GITHUB_REPOSITORY='Feramance/Torrentarr',
                       EVENT_NAME=event, DISPATCH_BUILD_RELEASE=opt_in,
                       RELEASES='\n'.join(json.dumps(page) for page in releases),
                       API_FAILURE=str(api_failure).lower(), NOW=str(NOW),
                       RELEASE_EPOCH=str(NOW-age), COUNT=str(count), SUBJECTS=subjects,
                       PATHS=paths, GIT_FAILURE=git_failure)
            result = subprocess.run(['bash', '-c', script], env=env, capture_output=True, text=True)
            return result.returncode, output.read_text() if output.exists() else '', result.stdout

    def test_age_boundary(self):
        for age, expected in [(0, False), (604799, False), (604800, False), (604801, True)]:
            with self.subTest(age=age):
                code, output, _ = self.run_gate(age=age)
                self.assertEqual(code, 0)
                self.assertEqual(output, f'release={str(expected).lower()}\n')

    def test_ineligible_ranges_are_successful_skips(self):
        for args in [dict(paths='CHANGELOG.md'), dict(paths='src/App.cs'),
                     dict(subjects='[patch] Fix a bug'), dict(paths=''), dict(count=0)]:
            with self.subTest(args=args):
                code, output, _ = self.run_gate(**args)
                self.assertEqual((code, output), (0, 'release=false\n'))

    def test_manual_runs_obey_opt_in_and_age(self):
        for opt_in, age, expected in [('false', 604801, False), ('true', 1, False), ('true', 604801, True)]:
            code, output, _ = self.run_gate(event='workflow_dispatch', opt_in=opt_in, age=age)
            self.assertEqual((code, output), (0, f'release={str(expected).lower()}\n'))

    def test_empty_release_history_skips(self):
        self.assertEqual(self.run_gate(releases=[[]])[:2], (0, 'release=false\n'))

    def test_selects_newest_published_release_across_pages_including_prereleases(self):
        releases = [[{'tag_name': 'old', 'published_at': '2025-01-01T00:00:00Z', 'draft': False}],
                    [{'tag_name': 'draft', 'published_at': '2027-01-01T00:00:00Z', 'draft': True},
                     {'tag_name': 'new', 'published_at': '2026-01-01T00:00:00Z', 'draft': False, 'prerelease': True}]]
        code, output, log = self.run_gate(releases=releases)
        self.assertEqual((code, output), (0, 'release=true\n'))
        self.assertIn('Commits since new:', log)

    def test_api_and_git_errors_fail_without_dispatch(self):
        for args in [dict(api_failure=True), dict(git_failure='rev-list'),
                     dict(git_failure='log'), dict(git_failure='diff')]:
            with self.subTest(args=args):
                code, output, _ = self.run_gate(**args)
                self.assertNotEqual(code, 0)
                self.assertNotIn('release=true', output)


SHA = 'a' * 40


def ci_run(run_id=1, status='completed', conclusion='success', sha=SHA,
           branch='master', event='push'):
    return dict(databaseId=run_id, headSha=sha, headBranch=branch,
                event=event, status=status, conclusion=conclusion)


class BuildTestGateTests(unittest.TestCase):
    def run_gate(self, runs, gate="", remote_sha=SHA, api_failure=False):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            gh = root / "gh"
            gh.write_text(r"""#!/usr/bin/env python3
import json, os, sys
from pathlib import Path
root = Path(os.environ["MOCK_ROOT"])
args = sys.argv[1:]
with (root / "calls").open("a") as stream:
    stream.write(json.dumps(args) + "\n")
if os.environ["API_FAILURE"] == "true":
    sys.exit(1)
if args[0] == "api":
    print(os.environ["REMOTE_SHA"])
elif args[:2] == ["run", "list"]:
    assert args[args.index("--commit") + 1] == "a" * 40
    print(os.environ["RUNS"])
elif args[:2] == ["run", "view"]:
    print(json.dumps({"jobs": [{"name": "CI gate", "conclusion": os.environ["GATE"]}]}))
elif args[:2] == ["workflow", "run"]:
    pass
else:
    sys.exit(2)
""")
            gh.chmod(0o755)
            sleep = root / "sleep"
            sleep.write_text("#!/bin/sh\nexit 0\n")
            sleep.chmod(0o755)
            env = dict(os.environ, PATH=f"{root}:{os.environ['PATH']}", MOCK_ROOT=str(root),
                       GITHUB_REPOSITORY="Feramance/Torrentarr", REMOTE_SHA=remote_sha,
                       RUNS=json.dumps(runs), GATE=gate, API_FAILURE=str(api_failure).lower(),
                       CI_WAIT_ATTEMPTS="2", CI_WAIT_SECONDS="0")
            process = subprocess.run(["bash", str(WORKFLOW.parents[2] / "scripts/wait-ci-gate.sh"), SHA],
                                     env=env, capture_output=True, text=True)
            return process, (root / "calls").read_text()

    def test_matching_success_passes(self):
        for event in ("push", "schedule", "workflow_dispatch"):
            result, _ = self.run_gate([ci_run(event=event, status="completed")], "success")
            self.assertEqual(result.returncode, 0, result.stderr)

    def test_failed_cancelled_or_missing_gate_blocks_release(self):
        for result in ("failure", "cancelled", "skipped", ""):
            process, _ = self.run_gate([ci_run()], result)
            self.assertNotEqual(process.returncode, 0)

    def test_missing_ci_dispatches_once_and_times_out(self):
        process, calls = self.run_gate([])
        self.assertNotEqual(process.returncode, 0)
        self.assertEqual(calls.count('"workflow", "run"'), 1)
        self.assertIn("validate_only=true", calls)

    def test_stale_master_and_api_failure_block_release(self):
        for kwargs in ({"remote_sha": "b" * 40}, {"api_failure": True}):
            process, calls = self.run_gate([], **kwargs)
            self.assertNotEqual(process.returncode, 0)
            self.assertNotIn('"workflow", "run"', calls)

    def test_workflow_binds_release_dispatch_to_verified_sha(self):
        workflow = WORKFLOW.read_text()
        self.assertIn('scripts/wait-ci-gate.sh "$sha"', workflow)
        self.assertIn('-f "source_sha=$current_sha"', workflow)
        self.assertIn('scripts/pr-ci-ready.sh "$number" "$head_sha"', workflow)
        self.assertNotIn('secrets.PAT || secrets.GITHUB_TOKEN', workflow)


if __name__ == '__main__':
    unittest.main()

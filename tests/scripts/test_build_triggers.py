import fnmatch
from pathlib import Path
import re
import unittest


WORKFLOW = Path(__file__).parents[2] / '.github/workflows/build.yml'


class BuildTriggerTests(unittest.TestCase):
    def test_stacked_prs_run_build_matrix_without_enabling_branch_push_releases(self):
        workflow = WORKFLOW.read_text()
        def branches(event):
            match = re.search(rf'  {event}:\n    branches: \[([^\]]+)\]', workflow)
            self.assertIsNotNone(match)
            return [pattern.strip() for pattern in match.group(1).split(',')]
        pr_branches = branches('pull_request')
        for target in ['master', 'main', 'develop', 'releases/6.x', 'release/7.1.1-rc', 'codex/operational-issues-safety-fixes']:
            with self.subTest(target=target):
                self.assertTrue(any(fnmatch.fnmatchcase(target, pattern) for pattern in pr_branches))
        self.assertFalse(any(fnmatch.fnmatchcase('codex/qbittorrent-log-fixes', pattern) for pattern in branches('push')))
        self.assertFalse(any(fnmatch.fnmatchcase('release/7.1.1-rc', pattern) for pattern in branches('push')))

    def test_nightly_waits_for_permission_smoke_on_both_architectures(self):
        workflow = WORKFLOW.read_text()
        match = re.search(r'^  docker-nightly:\n(?:^    .*\n)*?^    needs: \[([^\]]+)\]', workflow, re.M)
        self.assertIsNotNone(match)
        required = {'build', 'docker-permissions', 'docker-permissions-arm64'}
        self.assertLessEqual(required, {job.strip() for job in match.group(1).split(',')})

    def test_nightly_and_its_gates_use_the_same_event_revision(self):
        workflow = WORKFLOW.read_text()
        jobs = {match.group(1): match.group(2) for match in
                re.finditer(r'^  ([\w-]+):\n((?:.*\n)*?)(?=^  [\w-]+:\n|\Z)', workflow, re.M)}
        for job in ['build', 'docker-permissions', 'docker-permissions-arm64', 'docker-nightly']:
            with self.subTest(job=job):
                ref = re.search(r'^        ref: (.+)$', jobs[job], re.M).group(1)
                self.assertRegex(ref, r'github\.sha \}\}$')
                self.assertNotIn('refs/heads/', ref)
        self.assertIn("github.event_name == 'workflow_dispatch' && github.ref_name == github.event.repository.default_branch",
                      jobs['docker-nightly'])

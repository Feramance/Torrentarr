from pathlib import Path
import unittest
import json

import yaml


WORKFLOWS = Path(__file__).parents[2] / ".github/workflows"


def workflow(name):
    return yaml.safe_load((WORKFLOWS / name).read_text())


class BuildTriggerTests(unittest.TestCase):
    def test_all_prs_and_ready_for_review_receive_full_ci(self):
        build = workflow("build.yml")
        triggers = build[True]
        self.assertNotIn("branches", triggers["pull_request"])
        self.assertIn("ready_for_review", triggers["pull_request"]["types"])
        self.assertNotIn("paths", triggers["pull_request"])
        jobs = build["jobs"]
        self.assertEqual(set(jobs["validation"]["needs"]), {"native", "lint", "documentation", "codeql", "publication", "docker"})
        self.assertIn("always()", jobs["gate"]["if"])
        self.assertIn('all(.[]; .result == "success")', jobs["validation"]["steps"][0]["run"])
        for job in ("native", "lint", "documentation", "codeql"):
            self.assertEqual(jobs[job]["with"]["revision"], "${{ github.sha }}")
            self.assertEqual(jobs[job]["if"], "github.event_name != 'push' || !github.event.deleted")

    def test_native_validation_covers_all_release_targets(self):
        native = workflow("native-build.yml")["jobs"]
        matrix = native["native"]["strategy"]["matrix"]["include"]
        self.assertEqual({row["rid"] for row in matrix}, {"linux-x64", "linux-arm64", "win-x64", "osx-x64", "osx-arm64"})
        self.assertEqual(native["native"]["needs"], "frontend")
        self.assertEqual(native["native"]["timeout-minutes"],
                         "${{ matrix.rid == 'osx-x64' && (matrix.shard == 'import-preflight' && 90 || 60) || 45 }}")
        self.assertIn("TORRENTARR_PACKAGED_HOST", str(native["native"]["steps"]))
        intel = [row for row in matrix if row["rid"] == "osx-x64"]
        regular = [row for row in intel if "shard" not in row]
        self.assertEqual(len(regular), 1)
        shards = [row for row in intel if "shard" in row]
        self.assertEqual({row["shard"] for row in shards}, {"import-preflight", "reaudit-discovery", "maintenance-search"})
        self.assertEqual(len(shards), len({row["shard"] for row in shards}))
        parts = regular[0]["filter"].split("&")
        self.assertEqual(parts[0], "Category!=Live")
        self.assertTrue(all(part.startswith("FullyQualifiedName!~") for part in parts[1:]))
        excluded = [part.removeprefix("FullyQualifiedName!~") for part in parts[1:]]
        included = []
        for shard in shards:
            self.assertTrue(shard["filter"].startswith("Category!=Live&("))
            self.assertTrue(shard["filter"].endswith(")"))
            terms = shard["filter"].removeprefix("Category!=Live&(").removesuffix(")").split("|")
            self.assertTrue(all(term.startswith("FullyQualifiedName~") for term in terms))
            included.extend(term.removeprefix("FullyQualifiedName~") for term in terms)
        self.assertTrue(all(token.startswith("Torrentarr.Infrastructure.Tests.") and token.endswith(".") for token in included))
        self.assertCountEqual(included, excluded)
        self.assertEqual(len(included), len(set(included)))
        for name in included:
            self.assertFalse(any(name in other for other in included if other != name))
        test_step = next(step for step in native["native"]["steps"] if step.get("name") == "Run .NET tests (non-live)")
        self.assertEqual(test_step["env"]["TEST_PROJECT"], "${{ matrix.shard && 'tests/Torrentarr.Infrastructure.Tests/' || '.' }}")
        self.assertEqual(test_step["env"]["TEST_FILTER"], "${{ matrix.filter || 'Category!=Live' }}")
        upload = next(step for step in native["native"]["steps"] if step.get("name") == "Upload tested release assets")
        self.assertEqual(upload["if"], "inputs.release_build && !matrix.shard")

    def test_docker_publication_follows_successful_gate_and_digest_validation(self):
        jobs = workflow("build.yml")["jobs"]
        for job in ("preview-candidate", "nightly-candidate"):
            self.assertIn("validation" if job == "preview-candidate" else "gate", jobs[job]["needs"])
            self.assertEqual(jobs[job]["with"]["revision"], "${{ github.sha }}")
        self.assertEqual(jobs["docker-pr"]["needs"], "preview-candidate")
        self.assertEqual(jobs["docker-nightly"]["needs"], "nightly-candidate")
        for job in ("docker-test.yml", "docker-candidate.yml"):
            self.assertIn("amd64", (WORKFLOWS / job).read_text())
            self.assertIn("arm64", (WORKFLOWS / job).read_text())

    def test_ci_and_docker_use_the_same_pinned_sdk(self):
        root = WORKFLOWS.parents[1]
        version = json.loads((root / ".github/dotnet-sdk.json").read_text())["sdk"]["version"]
        self.assertIn(f"dotnet/sdk:{version}", (root / "Dockerfile").read_text())
        for path in WORKFLOWS.glob("*.yml"):
            content = path.read_text()
            if "uses: actions/setup-dotnet@" in content:
                self.assertIn("global-json-file: .github/dotnet-sdk.json", content)

    def test_codeql_fails_on_analysis_errors_and_covers_workflows(self):
        analyze = workflow("codeql.yml")["jobs"]["analyze"]
        self.assertEqual(set(analyze["strategy"]["matrix"]["language"]),
                         {"actions", "python", "csharp", "javascript-typescript"})
        self.assertEqual(analyze["env"]["CODEQL_ACTION_ANALYSIS_KEY"],
                         ".github/workflows/codeql.yml:analyze")
        self.assertFalse(any(step.get("continue-on-error") for step in analyze["steps"]))


if __name__ == "__main__":
    unittest.main()

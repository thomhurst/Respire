import os
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

import yaml

import PullRequestMerge
from PullRequestMerge import Rejected, Stale, check, resolve

ROOT = Path(__file__).resolve().parents[2]
BASE, OLD_BASE, HEAD, MERGE, OLD_MERGE = "b" * 40, "0" * 40, "c" * 40, "d" * 40, "e" * 40


def pull_request(merge=MERGE, head=HEAD, mergeable=True, state="open"):
    return {"state": state, "head": {"sha": head}, "base": {"ref": "main"},
            "merge_commit_sha": merge, "mergeable": mergeable}


class FakeGitHub:
    """Serves one pull request snapshot, base tip and merge parents per attempt."""

    def __init__(self, *attempts):
        self.attempts = list(attempts)
        self.current = None

    def pull_request(self, number):
        self.current = self.attempts.pop(0)
        if isinstance(self.current, Exception):
            raise self.current
        return self.current[0]

    def branch_tip(self, branch):
        assert branch == "main"
        return self.current[1]

    def parents(self, sha):
        return self.current[2]


class CheckTests(unittest.TestCase):
    def test_merge_of_head_into_current_base_is_accepted(self):
        self.assertEqual(check(pull_request(), BASE, [BASE, HEAD], HEAD), MERGE)

    def test_merge_into_older_base_is_stale(self):
        with self.assertRaisesRegex(Stale, "merges into " + OLD_BASE):
            check(pull_request(), BASE, [OLD_BASE, HEAD], HEAD)

    def test_missing_or_foreign_merge_is_stale(self):
        with self.assertRaises(Stale):
            check(pull_request(merge=None), BASE, None, HEAD)
        with self.assertRaises(Stale):
            check(pull_request(), BASE, [BASE, OLD_MERGE], HEAD)
        with self.assertRaises(Stale):
            check(pull_request(), BASE, [BASE], HEAD)

    def test_moved_head_conflict_and_closed_pull_request_are_rejected(self):
        with self.assertRaisesRegex(Rejected, "head moved"):
            check(pull_request(head=OLD_MERGE), BASE, [BASE, OLD_MERGE], HEAD)
        with self.assertRaisesRegex(Rejected, "conflicts"):
            check(pull_request(mergeable=False), BASE, [OLD_BASE, HEAD], HEAD)
        with self.assertRaisesRegex(Rejected, "closed"):
            check(pull_request(state="closed"), BASE, [BASE, HEAD], HEAD)

    def test_unknown_mergeability_still_accepts_a_current_merge(self):
        self.assertEqual(check(pull_request(mergeable=None), BASE, [BASE, HEAD], HEAD), MERGE)


class ResolveTests(unittest.TestCase):
    def resolve(self, github, attempts=3):
        sleeps = []
        result = resolve(github, 7, HEAD, attempts, 10, sleep=sleeps.append, log=lambda *_, **__: None)
        return result, sleeps

    def test_retries_until_github_refreshes_the_merge(self):
        github = FakeGitHub(
            (pull_request(merge=OLD_MERGE), BASE, [OLD_BASE, HEAD]),
            OSError("rate limited"),
            (pull_request(), BASE, [BASE, HEAD]))
        self.assertEqual(self.resolve(github), (MERGE, [10, 10]))

    def test_fails_with_the_stale_parent_when_the_merge_never_refreshes(self):
        github = FakeGitHub(*[(pull_request(merge=OLD_MERGE), BASE, [OLD_BASE, HEAD])] * 2)
        with self.assertRaisesRegex(Rejected, f"merges into {OLD_BASE}, but the base branch is at {BASE}"):
            self.resolve(github, attempts=2)

    def test_rejection_does_not_retry(self):
        github = FakeGitHub((pull_request(head=OLD_MERGE), BASE, [BASE, OLD_MERGE]))
        with self.assertRaisesRegex(Rejected, "head moved"):
            self.resolve(github)


class MainTests(unittest.TestCase):
    def test_writes_the_resolved_candidate(self):
        with TemporaryDirectory() as directory:
            output = Path(directory) / "output"
            github = FakeGitHub((pull_request(), BASE, [BASE, HEAD]))
            with patch.dict(os.environ, {"GITHUB_TOKEN": "token", "GITHUB_OUTPUT": str(output)}), \
                    patch.object(PullRequestMerge, "GitHub", lambda *_: github), \
                    patch("builtins.print"):
                code = PullRequestMerge.main(["resolve", "--repository", "o/r", "--pr", "7", "--head", HEAD,
                                              "--event-merge", OLD_MERGE])
            self.assertEqual((code, output.read_text()), (0, f"candidate={MERGE}\n"))

    def test_requires_full_shas(self):
        with patch.dict(os.environ, {"GITHUB_TOKEN": "token"}), patch("builtins.print"):
            code = PullRequestMerge.main(["resolve", "--repository", "o/r", "--pr", "7", "--head", "abc",
                                          "--event-merge", MERGE])
        self.assertEqual(code, 2)


class WorkflowTests(unittest.TestCase):
    """Pull request callers of benchmark-compare.yml measure the resolved merge, not github.sha."""

    CALLERS = {
        # The plan job also reads the pull request's earlier gate runs (EarlierRegressions.py).
        "benchmark-performance-gate.yml": ("plan", ["compare", "repeat"], {"actions": "read"}),
        "benchmark-connection-contention.yml": ("candidate", ["compare"], {}),
    }

    def test_callers_measure_the_resolved_merge(self):
        for name, (resolver, callers, extra) in self.CALLERS.items():
            with self.subTest(workflow=name):
                text = (ROOT / ".github/workflows" / name).read_text()
                jobs = yaml.load(text, Loader=yaml.BaseLoader)["jobs"]
                self.assertEqual(jobs[resolver]["permissions"], {"contents": "read", "pull-requests": "read", **extra})
                self.assertIn("PullRequestMerge.py resolve", text)
                self.assertEqual(jobs[resolver]["outputs"]["candidate"], "${{ steps.candidate.outputs.candidate }}")
                for caller in callers:
                    self.assertEqual(jobs[caller]["with"]["candidate-sha"],
                                     f"${{{{ needs.{resolver}.outputs.candidate }}}}")
                self.assertNotIn("candidate-sha: ${{ github.sha }}", text)

    def test_every_pull_request_caller_is_covered(self):
        for path in sorted((ROOT / ".github/workflows").glob("benchmark-*.yml")):
            text = path.read_text()
            if "uses: ./.github/workflows/benchmark-compare.yml" in text and "pull_request:" in text:
                self.assertIn(path.name, self.CALLERS)


class ResolverWorkflowTests(unittest.TestCase):
    """Benchmark workflows with their own comparison measure the resolved merge, not github.sha."""

    RESOLVER = "./.github/workflows/resolve-pull-request-merge.yml"
    RESOLVED = "${{ needs.candidate.outputs.candidate }}"
    CALLERS = {
        "benchmark-cluster-replica.yml",
        "benchmark-cluster-routing.yml",
        "benchmark-inflight.yml",
        "benchmark-sentinel-routing.yml",
        "benchmark-standalone-replica.yml",
        "benchmark-transport.yml",
    }

    @staticmethod
    def load(name):
        text = (ROOT / ".github/workflows" / name).read_text(encoding="utf-8")
        return text, yaml.load(text, Loader=yaml.BaseLoader)

    def test_resolver_exposes_the_resolved_merge(self):
        text, workflow = self.load("resolve-pull-request-merge.yml")
        self.assertIn("PullRequestMerge.py resolve", text)
        self.assertEqual(workflow["on"]["workflow_call"]["outputs"]["candidate"]["value"],
                         "${{ jobs.resolve.outputs.candidate }}")
        self.assertEqual(workflow["jobs"]["resolve"]["outputs"]["candidate"],
                         "${{ steps.candidate.outputs.candidate }}")

    def test_callers_measure_the_resolved_merge(self):
        for name in sorted(self.CALLERS):
            with self.subTest(workflow=name):
                text, workflow = self.load(name)
                jobs = workflow["jobs"]
                resolver = jobs.pop("candidate")
                self.assertEqual(resolver["uses"], self.RESOLVER)
                self.assertEqual(resolver["permissions"], {"contents": "read", "pull-requests": "read"})
                self.assertNotIn("github.sha", text)
                for job in jobs.values():
                    needs = job["needs"]
                    self.assertIn("candidate", [needs] if isinstance(needs, str) else needs)
                    self.assertIn(self.RESOLVED, [step.get("with", {}).get("ref") for step in job["steps"]])

    def test_no_label_triggered_benchmark_measures_the_event_merge(self):
        # A resolver checks out github.sha only to run the script, with a sparse checkout.
        for path in sorted((ROOT / ".github/workflows").glob("benchmark-*.yml")):
            _, workflow = self.load(path.name)
            if "pull_request" not in workflow["on"]:
                continue
            for name, job in workflow["jobs"].items():
                for step in job.get("steps", []):
                    options = step.get("with", {})
                    if options.get("ref") == "${{ github.sha }}":
                        with self.subTest(workflow=path.name, job=name):
                            self.assertIn("scripts/workflows/PullRequestMerge.py", options.get("sparse-checkout", ""))


if __name__ == "__main__":
    unittest.main()

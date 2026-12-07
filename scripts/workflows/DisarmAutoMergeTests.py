import os
import shutil
import subprocess
import unittest
from pathlib import Path

import yaml

from PrWorkflowGate import evaluate

PATH = ".github/workflows/disarm-auto-merge.yml"
WORKFLOW = Path(__file__).resolve().parents[2] / PATH

STUBS = r'''
gh() {
  case "$*" in
    "pr merge 42 --disable-auto") return "$DISABLE_EXIT" ;;
    "pr view 42 --json autoMergeRequest --jq .autoMergeRequest != null") echo "$ARMED"; return "$VIEW_EXIT" ;;
    *) echo "Unexpected gh call: $*" >&2; return 1 ;;
  esac
}
'''


class DisarmAutoMergeTests(unittest.TestCase):
    def setUp(self):
        self.workflow = yaml.load(WORKFLOW.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        self.job = self.workflow["jobs"]["disarm-auto-merge"]

    def disarm(self, disable_exit, armed="", view_exit=0):
        # GitHub runs a step without `shell` as `bash -e`.
        return subprocess.run(
            ["bash", "-e", "-c", STUBS + self.job["steps"][0]["run"]],
            env=dict(os.environ, PR="42", DISABLE_EXIT=str(disable_exit), ARMED=armed, VIEW_EXIT=str(view_exit)),
            capture_output=True, text=True, timeout=10,
        ).returncode

    def test_runs_on_pushes_without_pull_request_target(self):
        self.assertEqual(self.workflow["on"], {"pull_request": {"types": ["synchronize"]}})

    def test_skips_forks_and_pull_requests_without_auto_merge(self):
        self.assertEqual(self.job["if"],
                         "github.event.pull_request.auto_merge != null && "
                         "github.event.pull_request.head.repo.full_name == github.repository")

    def test_write_token_job_runs_no_actions_or_checkout(self):
        self.assertEqual([step for step in self.job["steps"] if "uses" in step], [])

    def test_ci_passed_waits_for_this_workflow_and_fails_with_it(self):
        run = {"path": PATH, "event": "pull_request", "id": 1}
        own = ".github/workflows/ci.yml"
        for status, conclusion, expected in [("queued", None, (1, 0)), ("in_progress", None, (1, 0)),
                                             ("completed", "failure", (0, 1)), ("completed", "cancelled", (0, 1)),
                                             ("completed", "startup_failure", (0, 1)),
                                             ("completed", "success", (0, 0)), ("completed", "skipped", (0, 0))]:
            with self.subTest(status=status, conclusion=conclusion):
                pending, failed = evaluate([dict(run, status=status, conclusion=conclusion)], own)
                self.assertEqual((len(pending), len(failed)), expected)

    @unittest.skipUnless(shutil.which("bash"), "bash is required")
    def test_fails_only_when_auto_merge_may_still_be_on(self):
        self.assertEqual(self.disarm(0), 0)
        self.assertEqual(self.disarm(1, armed="false"), 0)
        self.assertNotEqual(self.disarm(1, armed="true"), 0)
        self.assertNotEqual(self.disarm(1, view_exit=1), 0)


if __name__ == "__main__":
    unittest.main()

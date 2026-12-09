import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

import yaml

from PrWorkflowGate import evaluate

PATH = ".github/workflows/disarm-auto-merge.yml"
WORKFLOW = Path(__file__).resolve().parents[2] / PATH

# Resolve bash through PATH: on Windows, a bare "bash" can start WSL from System32, which
# drops the environment.
BASH = shutil.which("bash")

STUBS = r'''
gh() {
  case "$*" in
    "pr view 42 --json headRefOid --jq .headRefOid") echo "$HEAD"; return "$HEAD_EXIT" ;;
    "pr merge 42 --disable-auto") echo disabled >> "$CALLS"; return "$DISABLE_EXIT" ;;
    "pr view 42 --json autoMergeRequest --jq .autoMergeRequest != null") echo "$ARMED"; return "$VIEW_EXIT" ;;
    *) echo "Unexpected gh call: $*" >&2; return 1 ;;
  esac
}
'''


class DisarmAutoMergeTests(unittest.TestCase):
    def setUp(self):
        self.workflow = yaml.load(WORKFLOW.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        self.job = self.workflow["jobs"]["disarm-auto-merge"]

    def disarm(self, disable_exit, armed="", view_exit=0, head="abc", head_exit=0):
        # GitHub runs a step without `shell` as `bash -e`. Returns the exit code and whether
        # the step asked GitHub to turn auto-merge off.
        with tempfile.TemporaryDirectory() as directory:
            calls = Path(directory) / "calls"
            calls.touch()
            code = subprocess.run(
                [BASH, "-e", "-c", STUBS + self.job["steps"][0]["run"]],
                env=dict(os.environ, PR="42", EVENT_HEAD="abc", HEAD=head, HEAD_EXIT=str(head_exit),
                         DISABLE_EXIT=str(disable_exit), ARMED=armed, VIEW_EXIT=str(view_exit),
                         CALLS=str(calls)),
                capture_output=True, text=True, timeout=10,
            ).returncode
            return code, calls.read_text() != ""

    def test_runs_on_pushes_without_pull_request_target(self):
        self.assertEqual(self.workflow["on"], {"pull_request": {"types": ["synchronize"]}})

    def test_skips_forks_and_pull_requests_without_auto_merge(self):
        condition = self.job["if"]
        self.assertIn("github.event.pull_request.auto_merge != null", condition)
        self.assertIn("github.event.pull_request.head.repo.full_name == github.repository", condition)
        self.assertIn("&&", condition)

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

    @unittest.skipUnless(BASH, "bash is required")
    def test_fails_only_when_auto_merge_may_still_be_on(self):
        self.assertEqual(self.disarm(0), (0, True))
        self.assertEqual(self.disarm(1, armed="false"), (0, True))
        self.assertNotEqual(self.disarm(1, armed="true")[0], 0)
        self.assertNotEqual(self.disarm(1, view_exit=1)[0], 0)

    @unittest.skipUnless(BASH, "bash is required")
    def test_run_for_an_older_push_leaves_newer_arming_alone(self):
        self.assertEqual(self.disarm(0, head="def"), (0, False))

    @unittest.skipUnless(BASH, "bash is required")
    def test_disarms_when_the_head_cannot_be_read(self):
        self.assertEqual(self.disarm(0, head="", head_exit=1), (0, True))


if __name__ == "__main__":
    unittest.main()

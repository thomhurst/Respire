import contextlib
import io
import json
import os
import re
import subprocess
import textwrap
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import mock

import yaml

import NightlyPerformanceGate
from NightlyPerformanceGate import previous_head, select_revisions
from PerformanceGate import CATALOG_PATH, REPEAT_RUNTIME_ENVIRONMENT, ROOT, load_catalog, matrix


WORKFLOW = ROOT / ".github/workflows/benchmark-nightly-performance.yml"
PR_WORKFLOW = ROOT / ".github/workflows/benchmark-performance-gate.yml"
COMPARE = ROOT / ".github/workflows/benchmark-compare.yml"
HEAD, PREVIOUS, OLDER = "a" * 40, "b" * 40, "c" * 40


def run(identifier, head_sha, created_at, conclusion="success", event="schedule", branch="main"):
    return {"id": identifier, "head_sha": head_sha, "created_at": created_at, "conclusion": conclusion,
            "event": event, "head_branch": branch, "run_number": identifier}


class RevisionSelectionTests(unittest.TestCase):
    def test_newest_successful_run_is_the_control(self):
        runs = [run(1, OLDER, "2026-12-10T01:30:00Z"), run(2, PREVIOUS, "2026-12-11T01:30:00Z")]
        self.assertEqual(select_revisions(runs, 3, HEAD)[0], PREVIOUS)

    def test_order_of_the_api_response_does_not_matter(self):
        runs = [run(2, PREVIOUS, "2026-12-11T01:30:00Z"), run(1, OLDER, "2026-12-10T01:30:00Z")]
        self.assertEqual(previous_head(runs, 3), PREVIOUS)

    def test_failed_cancelled_and_current_runs_are_ignored(self):
        runs = [run(1, OLDER, "2026-12-09T01:30:00Z"),
                run(2, PREVIOUS, "2026-12-10T01:30:00Z", conclusion="failure"),
                run(3, PREVIOUS, "2026-12-11T01:30:00Z", conclusion="cancelled"),
                run(4, HEAD, "2026-12-12T01:30:00Z")]
        self.assertEqual(select_revisions(runs, 4, HEAD)[0], OLDER)

    def test_runs_from_other_branches_or_events_are_ignored(self):
        runs = [run(1, OLDER, "2026-12-09T01:30:00Z"),
                run(2, PREVIOUS, "2026-12-10T01:30:00Z", branch="feature"),
                run(3, PREVIOUS, "2026-12-11T01:30:00Z", event="push")]
        self.assertEqual(previous_head(runs, 4), OLDER)

    def test_manual_runs_on_main_count(self):
        runs = [run(1, OLDER, "2026-12-10T01:30:00Z"),
                run(2, PREVIOUS, "2026-12-11T09:00:00Z", event="workflow_dispatch")]
        self.assertEqual(previous_head(runs, 3), PREVIOUS)

    def test_the_current_run_number_is_excluded_whatever_its_type(self):
        self.assertIsNone(previous_head([run(7, PREVIOUS, "2026-12-11T01:30:00Z")], "7"))

    def test_a_rerun_of_an_older_run_ignores_newer_runs(self):
        runs = [run(1, OLDER, "2026-12-10T01:30:00Z"), run(3, HEAD, "2026-12-12T01:30:00Z")]
        self.assertEqual(select_revisions(runs, 2, PREVIOUS)[0], OLDER)

    def test_runs_without_a_run_number_are_ignored(self):
        broken = dict(run(2, PREVIOUS, "2026-12-11T01:30:00Z"), run_number=None)
        self.assertEqual(previous_head([run(1, OLDER, "2026-12-10T01:30:00Z"), broken], 3), OLDER)

    def test_unchanged_main_is_skipped(self):
        control, reason = select_revisions([run(1, HEAD, "2026-12-11T01:30:00Z")], 2, HEAD)
        self.assertIsNone(control)
        self.assertIn("has not moved", reason)

    def test_first_run_records_its_head(self):
        control, reason = select_revisions([], 1, HEAD)
        self.assertIsNone(control)
        self.assertIn("records", reason)

    def test_override_replaces_the_previous_head(self):
        runs = [run(1, PREVIOUS, "2026-12-11T01:30:00Z")]
        self.assertEqual(select_revisions(runs, 2, HEAD, OLDER)[0], OLDER)

    def test_override_equal_to_the_head_is_skipped(self):
        self.assertIsNone(select_revisions([], 2, HEAD, HEAD)[0])

    def test_moving_refs_are_rejected(self):
        with self.assertRaisesRegex(ValueError, "control"):
            select_revisions([], 2, HEAD, "origin/main")
        with self.assertRaisesRegex(ValueError, "candidate"):
            select_revisions([], 2, "main")

    def test_runs_without_a_full_head_sha_are_ignored(self):
        self.assertIsNone(previous_head([run(1, "main", "2026-12-11T01:30:00Z")], 2))


class PlanTests(unittest.TestCase):
    def setUp(self):
        self.directory = TemporaryDirectory()
        self.root = Path(self.directory.name)
        self.previous = Path.cwd()
        os.chdir(self.root)
        self.addCleanup(self.cleanup)
        for command in (["init", "-q", "-b", "main"], ["config", "user.email", "test@example.com"],
                        ["config", "user.name", "Test"], ["config", "commit.gpgsign", "false"]):
            subprocess.run(["git", *command], check=True)

    def cleanup(self):
        os.chdir(self.previous)
        self.directory.cleanup()

    def commit(self, path, text):
        target = self.root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text)
        subprocess.run(["git", "add", path], check=True)
        subprocess.run(["git", "commit", "-q", "-m", path], check=True)
        return subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()

    def plan(self, runs, head, control="", wrap=True, catalog=None):
        (self.root / "runs.json").write_text(json.dumps({"workflow_runs": runs} if wrap else runs))
        outputs, summary = self.root / "outputs", self.root / "summary"
        outputs.write_text("")
        summary.write_text("")
        environment = {"GITHUB_OUTPUT": str(outputs), "GITHUB_STEP_SUMMARY": str(summary)}
        with mock.patch.dict(os.environ, environment), contextlib.redirect_stdout(io.StringIO()) as stdout:
            code = NightlyPerformanceGate.main(["--runs", str(self.root / "runs.json"), "--run-number", "99", "--head", head,
                                                "--control", control, *(["--catalog", str(catalog)] if catalog else [])])
        values = dict(line.split("=", 1) for line in outputs.read_text().splitlines())
        self.stdout = stdout.getvalue()
        self.summary = summary.read_text()
        return code, values

    def test_changed_paths_between_heads_select_classes(self):
        catalog = load_catalog()
        entry = catalog["classes"][0]
        previous = self.commit("README.md", "one\n")
        head = self.commit(entry["fixture"], "// changed\n")
        code, values = self.plan([run(1, previous, "2026-12-11T01:30:00Z")], head)
        self.assertEqual(code, 0)
        self.assertEqual(values["control"], previous)
        self.assertEqual(values["candidate"], head)
        selected = [item["name"] for item in json.loads(values["matrix"])["include"]]
        self.assertIn(entry["name"], selected)
        self.assertEqual(values["count"], str(len(selected)))
        self.assertEqual(json.loads(values["matrix"]), matrix(catalog, selected))
        self.assertTrue(self.summary.startswith("## Nightly performance gate plan\n\nComparing"))
        self.assertNotIn("## Performance gate plan", self.summary)
        self.assertIn(entry["name"], self.summary)

    def test_a_catalog_edit_selects_only_the_classes_it_changes(self):
        catalog = load_catalog()
        previous = self.commit(CATALOG_PATH, json.dumps(catalog, indent=2) + "\n")
        edited = json.loads(json.dumps(catalog))
        entry = edited["classes"][0]
        entry["regression-threshold"] = float(entry.get("regression-threshold", 5)) + 1
        head = self.commit(CATALOG_PATH, json.dumps(edited, indent=2) + "\n")
        code, values = self.plan([run(1, previous, "2026-12-11T01:30:00Z")], head, catalog=self.root / CATALOG_PATH)
        self.assertEqual(code, 0)
        self.assertEqual([item["name"] for item in json.loads(values["matrix"])["include"]], [entry["name"]])
        self.assertEqual(values["count"], "1")

    def test_a_catalog_missing_at_the_control_selects_every_class(self):
        catalog = load_catalog()
        previous = self.commit("README.md", "one\n")
        head = self.commit(CATALOG_PATH, json.dumps(catalog, indent=2) + "\n")
        code, values = self.plan([run(1, previous, "2026-12-11T01:30:00Z")], head, catalog=self.root / CATALOG_PATH)
        self.assertEqual(code, 0)
        self.assertEqual(values["count"], str(len(catalog["classes"])))

    def test_a_plain_list_of_runs_is_read(self):
        previous = self.commit("README.md", "one\n")
        head = self.commit("docs.md", "two\n")
        code, values = self.plan([run(1, previous, "2026-12-11T01:30:00Z")], head, wrap=False)
        self.assertEqual((code, values["control"]), (0, previous))

    def test_unchanged_main_plans_nothing(self):
        head = self.commit("README.md", "one\n")
        code, values = self.plan([run(1, head, "2026-12-11T01:30:00Z")], head)
        self.assertEqual(code, 0)
        self.assertEqual((values["count"], values["control"]), ("0", ""))
        self.assertEqual(json.loads(values["matrix"]), {"include": []})

    def diverge(self):
        base = self.commit("README.md", "one\n")
        other = self.commit("docs.md", "two\n")
        subprocess.run(["git", "reset", "-q", "--hard", base], check=True)
        head = self.commit("notes.md", "three\n")
        return base, other, head

    def test_a_previous_head_that_is_not_an_ancestor_measures_from_the_merge_base(self):
        base, other, head = self.diverge()
        code, values = self.plan([run(1, other, "2026-12-11T01:30:00Z")], head)
        self.assertEqual(code, 0)
        self.assertEqual((values["control"], values["candidate"]), (base, head))
        self.assertIn("merge base", self.summary)
        self.assertIn("::warning::The last measured head", self.stdout)

    def test_a_previous_head_ahead_of_main_plans_nothing(self):
        head = self.commit("README.md", "one\n")
        ahead = self.commit("docs.md", "two\n")
        subprocess.run(["git", "reset", "-q", "--hard", head], check=True)
        code, values = self.plan([run(1, ahead, "2026-12-11T01:30:00Z")], head)
        self.assertEqual((code, values["count"], values["control"]), (0, "0", ""))
        self.assertIn("::warning::The last measured head", self.stdout)

    def test_a_previous_head_missing_from_a_fresh_clone_is_fetched(self):
        base, other, head = self.diverge()
        # A force-push left `other` on no branch; a fresh clone of the repository does not have it.
        subprocess.run(["git", "config", "uploadpack.allowAnySHA1InWant", "true"], check=True)
        clone = self.root / "clone"
        subprocess.run(["git", "clone", "-q", "--no-local", str(self.root), str(clone)], check=True)
        missing = subprocess.run(["git", "-C", str(clone), "cat-file", "-e", other + "^{commit}"],
                                 capture_output=True)
        self.assertNotEqual(missing.returncode, 0)
        os.chdir(clone)
        code, values = self.plan([run(1, other, "2026-12-11T01:30:00Z")], head)
        self.assertEqual(code, 0)
        self.assertEqual((values["control"], values["candidate"]), (base, head))
        self.assertIn("merge base", self.summary)
        self.assertIn("::warning::The last measured head", self.stdout)

    def test_a_previous_head_that_cannot_be_fetched_fails(self):
        head = self.commit("README.md", "one\n")
        code, _ = self.plan([run(1, PREVIOUS, "2026-12-11T01:30:00Z")], head)
        self.assertEqual(code, 1)
        self.assertIn(f"::error::Control `{PREVIOUS}` is not in the clone", self.stdout)

    def test_an_override_that_is_not_an_ancestor_fails(self):
        _, other, head = self.diverge()
        code, _ = self.plan([], head, control=other)
        self.assertEqual(code, 1)
        self.assertIn(f"::error::Control `{other}` is not an ancestor", self.stdout)

    def test_invalid_override_fails(self):
        head = self.commit("README.md", "one\n")
        code, _ = self.plan([], head, control="origin/main")
        self.assertEqual(code, 1)
        self.assertIn("::error::The control must be a full commit SHA", self.stdout)


class WorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.workflow = yaml.load(WORKFLOW.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        cls.pr_workflow = yaml.load(PR_WORKFLOW.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        cls.compare = yaml.load(COMPARE.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)

    def test_runs_nightly_and_manually_only_on_main(self):
        self.assertEqual(set(self.workflow["on"]), {"schedule", "workflow_dispatch"})
        for name in ("plan", "verdict"):
            self.assertIn("github.ref == 'refs/heads/main'", self.workflow["jobs"][name]["if"])

    def test_lists_its_own_runs(self):
        step = next(step for step in self.workflow["jobs"]["plan"]["steps"] if "gh api" in step.get("run", ""))
        self.assertIn(f"actions/workflows/{WORKFLOW.name}/runs", step["run"])
        self.assertEqual(self.workflow["permissions"]["actions"], "read")

    def test_compares_two_plain_commits_with_the_pull_request_gate_inputs(self):
        passed = self.workflow["jobs"]["compare"]["with"]
        inputs = self.compare["on"]["workflow_call"]["inputs"]
        self.assertLessEqual(set(passed), set(inputs))
        self.assertEqual(passed["plain-candidate"], "true")
        self.assertEqual(passed["control-sha"], "${{ needs.plan.outputs.control }}")
        self.assertEqual(passed["candidate-sha"], "${{ needs.plan.outputs.candidate }}")
        self.assertEqual(passed["expected-head-sha"], "${{ needs.plan.outputs.candidate }}")
        matrix_inputs = {key: value for key, value in passed.items() if "matrix." in value}
        pr_inputs = {key: value for key, value in self.pr_workflow["jobs"]["compare"]["with"].items() if "matrix." in value}
        self.assertEqual(matrix_inputs, pr_inputs)

    def test_measures_with_the_interval_gate_like_the_pull_request_gate(self):
        for name in ("compare", "repeat"):
            self.assertEqual(self.workflow["jobs"][name]["with"]["interval-gate"], "true")
            self.assertEqual(self.pr_workflow["jobs"][name]["with"]["interval-gate"], "true")

    def test_assesses_the_class_results_like_the_pull_request_gate(self):
        assess, pr_assess = self.workflow["jobs"]["assess"], self.pr_workflow["jobs"]["assess"]
        self.assertEqual(assess["needs"], ["plan", "compare"])
        self.assertEqual(assess["if"], "needs.plan.outputs.count != '0'")
        self.assertEqual(assess["outputs"], pr_assess["outputs"])
        self.assertEqual(assess["steps"], pr_assess["steps"])

    def test_repeats_the_suspected_classes_between_the_same_two_heads(self):
        repeat, compare = self.workflow["jobs"]["repeat"], self.workflow["jobs"]["compare"]
        self.assertEqual(repeat["needs"], ["plan", "assess"])
        self.assertEqual(repeat["if"], "needs.assess.outputs.count != '0'")
        self.assertEqual(repeat["strategy"]["matrix"], "${{ fromJSON(needs.assess.outputs.matrix) }}")
        self.assertEqual(repeat["uses"], compare["uses"])
        passed = dict(repeat["with"])
        self.assertEqual(passed.pop("runtime-environment"), REPEAT_RUNTIME_ENVIRONMENT)
        self.assertEqual(passed, compare["with"])
        self.assertEqual(repeat["with"]["runtime-environment"],
                         self.pr_workflow["jobs"]["repeat"]["with"]["runtime-environment"])

    def test_verdict_reports_a_regression_the_repeat_confirms_as_an_issue(self):
        verdict, pr_verdict = self.workflow["jobs"]["verdict"], self.pr_workflow["jobs"]["verdict"]
        self.assertEqual(verdict["needs"], ["plan", "compare", "assess", "repeat"])
        self.assertEqual(verdict["if"], "always() && github.ref == 'refs/heads/main'")
        checkout, download, combine, issues = verdict["steps"]
        pr_checkout, pr_download, pr_combine = pr_verdict["steps"]
        self.assertEqual((checkout["uses"], download), (pr_checkout["uses"], pr_download))
        self.assertIn("scripts/workflows/RegressionIssues.py", checkout["with"]["sparse-checkout"])
        self.assertEqual(combine, {**pr_combine, "run": pr_combine["run"] + " --confirmed-report confirmed.json"})
        # A failure to open the issues fails the run, which keeps the control in place.
        self.assertEqual(issues["if"], "hashFiles('confirmed.json') != ''")
        self.assertNotIn("continue-on-error", issues)
        self.assertEqual(verdict["permissions"], {"contents": "read", "issues": "write"})
        self.assertTrue(any(re.search(r"PerformanceGate\.py verdict", step.get("run", ""))
                            for step in verdict["steps"]))


class PlainCandidateRevisionTests(unittest.TestCase):
    def run_revision_step(self, plain, control, expected_head, parents=None):
        document = yaml.load(COMPARE.read_text(), Loader=yaml.BaseLoader)
        step = next(step for step in document["jobs"]["compare"]["steps"] if step.get("id") == "revisions")
        with TemporaryDirectory() as directory:
            root = Path(directory)
            output, environment = root / "output", root / "environment"
            variables = dict(HEAD_SHA=HEAD, EXPECTED_HEAD_SHA=expected_head, EVENT_BASE_SHA=control or OLDER,
                             CONTROL_SHA=control, PLAIN_CANDIDATE=plain,
                             GITHUB_OUTPUT=str(output), GITHUB_ENV=str(environment))
            responses = [HEAD + "\n"] + ([parents + "\n"] if parents is not None else [])
            previous = Path.cwd()
            try:
                os.chdir(root)
                with mock.patch.dict(os.environ, variables), mock.patch("subprocess.check_output", side_effect=responses):
                    exec(compile(textwrap.dedent(step["run"]), "<revision-step>", "exec"), {})
                return output.read_text(), (root / "revisions.log").read_text()
            finally:
                os.chdir(previous)

    def test_plain_candidate_uses_the_explicit_control(self):
        output, provenance = self.run_revision_step("true", PREVIOUS, HEAD)
        self.assertEqual(output, "baseline-sha=" + PREVIOUS + "\n")
        self.assertIn("head=" + HEAD, provenance)

    def test_plain_candidate_requires_a_control(self):
        with self.assertRaisesRegex(AssertionError, "pinned full control SHA"):
            self.run_revision_step("true", "", HEAD)

    def test_plain_candidate_must_be_its_own_head(self):
        with self.assertRaisesRegex(AssertionError, "Wrong PR head"):
            self.run_revision_step("true", PREVIOUS, OLDER)

    def test_pull_request_mode_still_requires_a_merge(self):
        with self.assertRaisesRegex(AssertionError, "two-parent PR merge"):
            self.run_revision_step("false", "", HEAD, parents=PREVIOUS)


if __name__ == "__main__":
    unittest.main()

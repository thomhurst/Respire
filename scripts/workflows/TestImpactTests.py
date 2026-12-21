import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import yaml

import TestImpact as impact


def row(name, confidence="project", active=(), run_all=True):
    return dict(version=1, project=f"tests/{name}/{name}.csproj", isTest=True,
                confidence=confidence, activeComponents=list(active), runAll=run_all)


class ImpactTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.jobs = yaml.load((impact.ROOT / ".github/workflows/ci.yml").read_text(),
                             Loader=yaml.BaseLoader)["jobs"]

    def test_every_host_has_the_package_and_a_runner(self):
        hosts = set()
        for folder in ("tests", "samples"):
            for path in (impact.ROOT / folder).glob("*/*.csproj"):
                text = path.read_text()
                if 'Include="TUnit"' in text:
                    self.assertIn('Include="TUnit.Impact"', text, path)
                    hosts.add(path.stem)
        self.assertEqual(hosts - impact.ALL, {"Respire.Pipeline.Tests"})
        self.assertIn("Respire.VectorData.Conformance.Tests", impact.ALL)
        for job in impact.GROUPS.keys() | {"regressions", "source-contracts"}:
            self.assertEqual(self.jobs[job]["needs"], "impact")
            self.assertIn(f"'{job}'", self.jobs[job]["if"])
            self.assertIn(job, self.jobs["ci-passed"]["needs"])
        for links in impact.CONFIG["deployments"].values():
            for component in links:
                self.assertTrue(impact.CONFIG["components"][component]["tests"], component)

    def test_regression_suites_share_one_job_per_runner(self):
        self.assertEqual(impact.RUNNERS.keys(), impact.REGRESSIONS)
        steps = yaml.load((impact.ROOT / ".github/workflows/regressions.yml").read_text(),
                          Loader=yaml.BaseLoader)["jobs"]["regressions"]["steps"]
        conditions = [step.get("if", "") for step in steps if "treenode-filter" in step.get("run", "")]
        for suite in impact.REGRESSIONS:
            self.assertTrue(any(f"'{suite}'" in condition for condition in conditions), suite)
        self.assertEqual(impact.outputs({"net11-unit"} | impact.REGRESSIONS, {"Respire.Tests"}), {
            "jobs": {"net11-unit", "regressions"}, "projects": {"Respire.Tests"},
            "regressions": impact.REGRESSIONS, "runners": {"ubuntu-latest", "windows-latest"}})
        self.assertEqual(impact.outputs({"aggregate-progress"}, set())["runners"], {"ubuntu-latest"})
        self.assertEqual(impact.outputs({"net10-smoke"}, set()),
                         {"jobs": {"net10-smoke"}, "projects": set(), "regressions": set(), "runners": set()})

    def test_protocols_aspire_and_shared_suites(self):
        for project, expected in [
            ("Respire.IntegrationTests", {"net11-integration"}),
            ("Respire.Analyzers.Tests", {"net11-components"}),
            ("Respire.Aspire.IntegrationTests", {"samples"}),
            ("Respire.Aspire.Tests", {"net10-smoke", "net11-components"}),
            ("Respire.Gcp.Tests", {"net11-components"}),
            ("Respire.Hangfire.Acceptance.Tests", {"stackexchange-interop"}),
            ("Respire.VectorData.Conformance.Tests", {"native-aot"}),
        ]:
            self.assertEqual(impact.plan("pull_request", [row(project)]), (expected, {project}))

    def test_source_contracts_only_when_there_is_no_other_link(self):
        source = row("Respire.Tests", "declared", ["source-contracts"], run_all=False)
        self.assertEqual(impact.plan("pull_request", [source]), ({"source-contracts"}, set()))
        for entry in [row("Respire.Tests"), source | {"runAll": True}]:
            self.assertEqual(impact.plan("pull_request", [entry])[0], {"net11-unit", "net10-smoke"})

    def test_workflow_inputs_only_start_their_own_regressions(self):
        component = "regressions-workflow"
        self.assertIn(".github/workflows/regressions.yml", impact.CONFIG["components"][component]["files"])
        hosts = [row(name, "declared", [component], run_all=False)
                 for name in ("Respire.Tests", "Respire.IntegrationTests")]
        self.assertEqual(impact.plan("pull_request", hosts), (impact.REGRESSIONS, set()))
        entries = [row("Respire.Tests", "declared", ["source-contracts", component], run_all=False)]
        self.assertEqual(impact.plan("pull_request", entries),
                         ({"source-contracts"} | impact.REGRESSIONS, set()))

    def test_shared_inputs_and_project_changes_keep_regular_shards(self):
        workflow = "regressions-workflow"
        for entry in [row("Respire.Tests", "declared", [workflow], run_all=True),
                      row("Respire.Tests", "project", [workflow], run_all=False),
                      row("Respire.Tests", "declared", [workflow, "retirement-regressions"], run_all=False)]:
            self.assertEqual(impact.plan("pull_request", [entry]),
                             ({"net10-smoke", "net11-unit"} | impact.REGRESSIONS, {"Respire.Tests"}))

    def test_mixed_regressions_survive_full_project_selection(self):
        entry = row("Respire.Tests", active=["source-contracts", "writer-invariants", "aggregate-progress"])
        self.assertEqual(impact.plan("pull_request", [entry])[0],
                         {"net11-unit", "net10-smoke", "writer-invariants", "aggregate-progress"})

    def test_empty_full_and_invalid(self):
        self.assertEqual(impact.plan("pull_request", []), (set(), set()))
        full = impact.plan("workflow_dispatch")
        self.assertEqual(impact.plan("schedule"), full)
        self.assertEqual(full, (set(impact.GROUPS) | impact.REGRESSIONS, impact.ALL))
        self.assertEqual(impact.plan("pull_request", [row("Respire.Tests", "fallback")]), full)
        for entries in (None, [row("Missing")], [row("Respire.Tests", "inferred")],
                        [row("Respire.Tests", active=["unknown"])], [row("Respire.Tests", run_all="false")]):
            with self.assertRaises(ValueError):
                impact.plan("pull_request", entries)

    def test_gate_rejects_unplanned_skips_and_failures(self):
        needs = {job: {"result": "skipped"} for job in self.jobs["ci-passed"]["needs"]}
        for job in ["impact", "repository-tooling", "net11-unit"]:
            needs[job]["result"] = "success"
        needs["impact"]["outputs"] = {"jobs": '["net11-unit"]'}
        impact.verify(needs)
        for job, result in [("impact", "failure"), ("net11-unit", "skipped"), ("net11-unit", "cancelled"),
                            ("regressions", "failure"), ("repository-tooling", "skipped")]:
            with self.assertRaises(ValueError):
                impact.verify({**needs, job: {"result": result}})

    def test_filter_preserves_solution_and_rejects_empty_builds(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "net11-components.slnf"
            shutil.copy(impact.FILTERS / path.name, path)
            with patch.object(impact, "FILTERS", path.parent):
                impact.narrow_filter("net11-components", {"Respire.Gcp.Tests"})
                self.assertEqual(impact.filter_projects("net11-components"), [row("Respire.Gcp.Tests")["project"]])
                with self.assertRaises(ValueError):
                    impact.narrow_filter("net11-components", set())

    @unittest.skipUnless(os.name == "posix", "Linux runner scripts")
    def test_real_shard_commands_keep_all_variants_and_skip_other_hosts(self):
        for job, count in [("net11-components", 5), ("net10-smoke", 1)]:
            command, = [step["run"] for step in self.jobs[job]["steps"] if "finish_suites" in step.get("run", "")]
            with tempfile.TemporaryDirectory() as folder:
                script = 'dotnet() { echo "$*" >> "$RUNNER_TEMP/calls"; }\n' + command
                subprocess.run(["bash", "-eo", "pipefail", "-c", script], check=True, cwd=impact.ROOT,
                               stdout=subprocess.PIPE, env={**os.environ, "RUNNER_TEMP": folder,
                               "GITHUB_STEP_SUMMARY": os.devnull, "SUITE_MAX_PARALLEL": "10",
                               "PROJECTS": json.dumps(["Respire.Streaming.Tests"])})
                calls = (Path(folder) / "calls").read_text().splitlines()
                self.assertEqual(len(calls), count)
                for call in calls:
                    self.assertIn("--project tests/Respire.Streaming.Tests ", call)
                    self.assertIn("--minimum-expected-tests", call)

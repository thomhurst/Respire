import json
import re
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

import TransportAcceptanceReport as report

REPOSITORY = Path(__file__).resolve().parents[2]
WORKFLOW = REPOSITORY / ".github/workflows/benchmark-transport.yml"
FIXTURE = REPOSITORY / "benchmarks/Respire.Benchmarks/TransportAcceptanceBenchmarks.cs"
GROUP_METHODS = {
    "selection": ("SelectConnection", "ClientPing"),
    "pipeline": ("Pipeline",),
    "writes": ("SmallSet", "LargeSet"),
}
REVISIONS = {"baseline": "a" * 40, "candidate": "b" * 40, "fixture": "b" * 40}


def case(method, connections, mean):
    return {
        "Method": method,
        "Parameters": f"Connections={connections}",
        "Statistics": {"Mean": mean, "N": 15, "StandardDeviation": mean / 10,
                       "ConfidenceInterval": {"Lower": mean * 0.9, "Upper": mean * 1.1}},
        "Memory": {"BytesAllocatedPerOperation": 0},
        "Measurements": [{"IterationStage": "Result", "IterationMode": "Workload", "LaunchIndex": 1,
                          "Nanoseconds": mean * 4, "Operations": 4}],
    }


def memory_lines(connections):
    sample = dict(managedBytes=1, pohBytes=2, pohFragmentedBytes=3, workingSetBytes=4, privateMemoryBytes=5)
    return [f"TRANSPORT_MEMORY {json.dumps(dict(sample, stage=stage, connections=count))}"
            for count in connections for stage in report.STAGES]


class TransportAcceptanceReportTests(unittest.TestCase):
    def setUp(self):
        self.directory = TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name) / "groups"
        self.expected = 2 * sum(len(methods) for methods in GROUP_METHODS.values())
        for mode in report.MODES:
            for group in report.GROUPS:
                self.write_group(group, mode)

    def write_group(self, group, mode, methods=None, revisions=REVISIONS):
        directory = self.root / f"transport-acceptance-{group}-{mode}"
        directory.mkdir(parents=True, exist_ok=True)
        for source, revision in revisions.items():
            (directory / f"{source}.commit").write_text(revision + "\n")
        if group not in report.TIMING_GROUPS:
            return
        methods = GROUP_METHODS[group] if methods is None else methods
        for phase in report.PHASES:
            (directory / f"{phase}.case-count").write_text(str(self.expected))
            (directory / f"{phase}.cpu").write_text("1.5 0.5 95%\n")
            (directory / f"{phase}.log").write_text("\n".join(["noise", *memory_lines((1, 2))]) + "\n")
            reports = directory / "results" / phase / "results"
            reports.mkdir(parents=True, exist_ok=True)
            cases = [case(method, connections, 100.0) for method in methods for connections in (1, 2)]
            (reports / "Transport-report-full-compressed.json").write_text(json.dumps({"Benchmarks": cases}))

    def test_combines_every_group_into_one_summary_per_mode(self):
        output = Path(self.directory.name) / "results"
        summary = report.main(self.root, output)
        for mode in report.MODES:
            text = (output / f"comparison-{mode}.md").read_text()
            self.assertIn(f"error metrics {mode}", text)
            self.assertIn(text, summary)
            for group, methods in GROUP_METHODS.items():
                for method in methods:
                    self.assertIn(f"| {group} | {method} (Connections=2) |", text)
                self.assertIn(f"| {group} | candidate | 1.50 | 0.50 | 95% |", text)

    def test_missing_group_artifact_fails(self):
        for path in (self.root / "transport-acceptance-batch-diagnostics-enabled").iterdir():
            path.unlink()
        (self.root / "transport-acceptance-batch-diagnostics-enabled").rmdir()
        with self.assertRaisesRegex(AssertionError, "Missing group artifact"):
            report.main(self.root, Path(self.directory.name) / "results")

    def test_groups_must_measure_the_same_revisions(self):
        self.write_group("pipeline", "disabled", revisions=dict(REVISIONS, baseline="c" * 40))
        with self.assertRaisesRegex(AssertionError, "different revisions"):
            report.verify_revisions(self.root)

    def test_uncovered_discovered_case_fails(self):
        self.write_group("writes", "enabled", methods=("SmallSet",))
        with self.assertRaisesRegex(AssertionError, "Expected 10 discovered benchmark cases across groups, measured 8"):
            report.combine_phases(self.root, "enabled")

    def test_case_measured_by_two_groups_fails(self):
        self.write_group("writes", "disabled", methods=("SmallSet", "Pipeline"))
        with self.assertRaisesRegex(AssertionError, "Case measured by two groups"):
            report.combine_phases(self.root, "disabled")

    def test_groups_must_agree_on_the_discovered_case_count(self):
        (self.root / "transport-acceptance-pipeline-enabled" / "candidate.case-count").write_text("12")
        with self.assertRaisesRegex(AssertionError, "different case counts"):
            report.combine_phases(self.root, "enabled")


class TransportWorkflowGroupTests(unittest.TestCase):
    def test_timing_groups_cover_every_benchmark_method_once(self):
        text = WORKFLOW.read_text()
        groups = dict(re.findall(r"^\s+- group: ([\w-]+)\n\s+methods: (.*)$", text, re.M))
        self.assertEqual(set(groups), set(report.GROUPS))
        self.assertIn("group: [" + ", ".join(report.GROUPS) + "]", text)
        self.assertEqual(groups["batch-diagnostics"], "''")
        assigned = [method for group in report.TIMING_GROUPS for method in groups[group].split()]
        declared = re.findall(r"\[Benchmark[^\]]*\]\s*(?:\[[^\]]*\]\s*)*public [^(]*? (\w+)\(", FIXTURE.read_text())
        self.assertTrue(declared)
        self.assertEqual(len(assigned), len(set(assigned)))
        self.assertEqual(sorted(assigned), sorted(declared))


if __name__ == "__main__":
    unittest.main()

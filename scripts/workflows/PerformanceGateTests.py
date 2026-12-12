import json
import os
import re
import subprocess
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import mock

import yaml

from PerformanceGate import DEFAULTS, ROOT, judge, load_catalog, main, matrix, select, validate


WORKFLOW = ROOT / ".github/workflows/benchmark-performance-gate.yml"
COMPARE = ROOT / ".github/workflows/benchmark-compare.yml"

SAMPLE = {
    "label": "run-performance-benchmarks",
    "shared": [".github/workflows/benchmark-compare.yml"],
    "fallback": ["src/Respire/*.cs"],
    "classes": [
        {"name": "parser", "fixture": "benchmarks/Respire.Benchmarks/ParserBenchmarks.cs",
         "filter": "*ParserBenchmarks*", "expected-case-count": 2, "expected-methods": "Parse",
         "paths": ["src/Respire/Protocol/*.cs"]},
        {"name": "cache", "fixture": "benchmarks/Respire.Benchmarks/CacheBenchmarks.cs",
         "filter": "*CacheBenchmarks*", "expected-case-count": 3, "expected-methods": "Hit,Miss",
         "zero-allocation-methods": "Hit", "redis-server": True, "job": "Short",
         "paths": ["src/Respire/RespireClientSideCache*.cs", "src/Respire/Protocol/RespWriter.cs"]},
    ],
}


def tracked_files():
    output = subprocess.check_output(["git", "ls-files", "--cached", "--others", "--exclude-standard"], cwd=ROOT, text=True)
    return output.splitlines()


class CatalogTests(unittest.TestCase):
    def test_catalog_is_valid_and_every_pattern_matches_a_tracked_file(self):
        self.assertEqual(validate(load_catalog(), tracked_files()), [])

    def test_every_filter_names_a_class_in_its_fixture(self):
        for entry in load_catalog()["classes"]:
            with self.subTest(name=entry["name"]):
                name = re.match(r"\*?([A-Za-z0-9_]+)", entry["filter"]).group(1)
                source = (ROOT / entry["fixture"]).read_text(encoding="utf-8")
                self.assertRegex(source, rf"\bclass {name}\b")

    def test_class_measurements_are_not_duplicated(self):
        seen = {}
        for entry in load_catalog()["classes"]:
            key = (entry["fixture"], entry["filter"])
            self.assertNotIn(key, seen, f"{entry['name']} repeats {seen.get(key)}")
            seen[key] = entry["name"]

    def test_validation_rejects_malformed_classes(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["classes"][0].update({"fixture": "../Parser.cs", "expected-case-count": 0, "typo": 1,
                                      "zero-allocation-methods": "Other", "job": "Long",
                                      "redis-server": "true", "retained-memory-group-field": "policy"})
        catalog["classes"][1]["name"] = "parser"
        del catalog["classes"][1]["paths"]
        errors = "\n".join(validate(catalog))
        for expected in ("unknown key typo", "duplicate class name", "fixture must be", "expected-case-count",
                         "zero-allocation-methods", "job must be", "redis-server must be a boolean",
                         "group field and values", "missing paths"):
            self.assertIn(expected, errors)

    def test_validation_rejects_patterns_and_fixtures_that_match_nothing(self):
        files = ["benchmarks/Respire.Benchmarks/ParserBenchmarks.cs", "src/Respire/Protocol/RespParser.cs",
                 ".github/workflows/benchmark-compare.yml", "src/Respire/RespireClient.cs"]
        errors = validate(SAMPLE, files)
        self.assertIn("cache: fixture benchmarks/Respire.Benchmarks/CacheBenchmarks.cs does not exist", errors)
        self.assertIn("cache: pattern src/Respire/RespireClientSideCache*.cs matches no file", errors)
        self.assertNotIn("parser: pattern src/Respire/Protocol/*.cs matches no file", errors)


class SelectionTests(unittest.TestCase):
    def selected(self, *changed):
        return select(SAMPLE, list(changed))[0]

    def test_shared_infrastructure_selects_every_class(self):
        self.assertEqual(self.selected(".github/workflows/benchmark-compare.yml"), ["parser", "cache"])

    def test_fixture_selects_only_its_class(self):
        self.assertEqual(self.selected("benchmarks/Respire.Benchmarks/CacheBenchmarks.cs"), ["cache"])

    def test_source_paths_select_matching_classes_in_catalog_order(self):
        self.assertEqual(self.selected("src/Respire/RespireClientSideCache.Mutations.cs"), ["cache"])
        self.assertEqual(self.selected("src/Respire/Protocol/RespWriter.cs"), ["parser", "cache"])
        self.assertEqual(self.selected("src/Respire/Protocol/RespParser.cs"), ["parser"])

    def test_unclaimed_core_source_falls_back_to_every_class(self):
        self.assertEqual(self.selected("src/Respire/RespireClient.cs"), ["parser", "cache"])
        self.assertEqual(self.selected("src/Respire/Internal/ClientCore.cs"), ["parser", "cache"])

    def test_claimed_source_does_not_fall_back(self):
        self.assertEqual(self.selected("src/Respire/Protocol/RespParser.cs", "docs/README.md"), ["parser"])

    def test_unrelated_changes_select_nothing(self):
        self.assertEqual(self.selected("tests/Respire.Tests/ParserTests.cs", "website/docs/index.md",
                                       "src/Respire.Search/Query.cs", "src/Respire/PublicAPI.Unshipped.txt"), [])

    def test_reasons_list_the_changed_files_behind_each_class(self):
        _, reasons = select(SAMPLE, ["src/Respire/Protocol/RespParser.cs", "src/Respire/Protocol/RespWriter.cs"])
        self.assertEqual(reasons["parser"], ["src/Respire/Protocol/RespParser.cs", "src/Respire/Protocol/RespWriter.cs"])
        self.assertEqual(reasons["cache"], ["src/Respire/Protocol/RespWriter.cs"])

    def test_repository_catalog_selects_cache_classes_for_cache_changes(self):
        names, _ = select(load_catalog(), ["src/Respire/RespireClientSideCache.Coalescing.cs"])
        self.assertTrue(names)
        self.assertTrue(all(name.startswith("cache-") for name in names), names)


class MatrixTests(unittest.TestCase):
    def test_entries_carry_every_input_with_benchmark_compare_defaults(self):
        include = matrix(SAMPLE, ["parser", "cache"])["include"]
        parser, cache = include
        self.assertEqual(parser["name"], "parser")
        self.assertEqual(parser["expected_case_count"], 2)
        self.assertEqual(parser["artifact_prefix"], "performance-parser")
        for key, value in DEFAULTS.items():
            self.assertEqual(parser[key.replace("-", "_")], value)
        self.assertIs(cache["redis_server"], True)
        self.assertEqual(cache["job"], "Short")
        self.assertEqual(cache["zero_allocation_methods"], "Hit")

    def test_only_selected_classes_are_included(self):
        self.assertEqual([item["name"] for item in matrix(SAMPLE, ["cache"])["include"]], ["cache"])

    def test_plan_writes_outputs_and_summary(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "catalog.json").write_text(json.dumps(SAMPLE), encoding="utf-8")
            (root / "changed.txt").write_text("src/Respire/Protocol/RespParser.cs\n\n", encoding="utf-8")
            environment = {"GITHUB_OUTPUT": str(root / "output"), "GITHUB_STEP_SUMMARY": str(root / "summary")}
            with mock.patch.dict(os.environ, environment), mock.patch("builtins.print"):
                self.assertEqual(main(["plan", "--catalog", str(root / "catalog.json"),
                                       "--changed", str(root / "changed.txt")]), 0)
            outputs = dict(line.split("=", 1) for line in (root / "output").read_text().splitlines())
            self.assertEqual(outputs["count"], "1")
            self.assertEqual([item["name"] for item in json.loads(outputs["matrix"])["include"]], ["parser"])
            self.assertIn("| parser | `src/Respire/Protocol/RespParser.cs` |", (root / "summary").read_text())


class VerdictTests(unittest.TestCase):
    def test_passing_and_empty_plans_pass(self):
        self.assertIsNone(judge("success", "success", 3))
        self.assertIsNone(judge("success", "skipped", 0))

    def test_failures_fail(self):
        self.assertIn("plan job", judge("failure", "skipped", 0))
        self.assertIn("did not pass", judge("success", "failure", 2))
        self.assertIn("did not pass", judge("success", "cancelled", 2))
        self.assertIn("did not pass", judge("success", "skipped", 2))

    def test_verdict_command_exit_codes(self):
        with mock.patch("builtins.print"):
            self.assertEqual(main(["verdict", "--plan-result", "success", "--compare-result", "skipped", "--count", ""]), 0)
            self.assertEqual(main(["verdict", "--plan-result", "success", "--compare-result", "failure", "--count", "4"]), 1)


class WorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.workflow = yaml.load(WORKFLOW.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        cls.compare = yaml.load(COMPARE.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)

    def test_jobs_run_only_for_the_catalog_label(self):
        label = load_catalog()["label"]
        self.assertEqual(self.workflow["on"]["pull_request"]["types"], ["labeled"])
        for name in ("plan", "verdict"):
            self.assertIn(f"github.event.label.name == '{label}'", self.workflow["jobs"][name]["if"])

    def test_every_matrix_field_reaches_a_benchmark_compare_input(self):
        inputs = self.compare["on"]["workflow_call"]["inputs"]
        passed = self.workflow["jobs"]["compare"]["with"]
        self.assertLessEqual(set(passed), set(inputs))
        fields = set(matrix(load_catalog(), [entry["name"] for entry in load_catalog()["classes"]])["include"][0]) - {"name"}
        referenced = {match for value in passed.values() for match in re.findall(r"matrix\.([a-z_]+)", value)}
        self.assertEqual(referenced, fields)
        for key in fields:
            self.assertIn(f"${{{{ matrix.{key} }}}}", passed[key.replace("_", "-")])

    def test_defaults_match_benchmark_compare(self):
        inputs = self.compare["on"]["workflow_call"]["inputs"]
        for key, value in DEFAULTS.items():
            with self.subTest(key=key):
                expected = str(value).lower() if isinstance(value, bool) else value
                self.assertEqual(inputs[key].get("default", ""), expected)


if __name__ == "__main__":
    unittest.main()

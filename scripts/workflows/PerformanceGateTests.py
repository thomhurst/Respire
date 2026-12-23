import json
import os
import re
import subprocess
import unittest
from fnmatch import fnmatchcase
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import mock

import yaml

import EarlierRegressions
from PerformanceGate import (CATALOG_PATH, DEFAULT_ALLOCATION_TOLERANCE, DEFAULTS, MEASURE_PREFIX, REPEAT_PREFIX,
                             REPEAT_RUNTIME_ENVIRONMENT, ROOT,
                             LAUNCH_ALLOCATIONS, SKIPPED_BASELINE, changed_classes, confirm, detect, fallback_files, identity, judge,
                             launch_allocations, limits, load_cases, load_catalog, main, matrix, select, summary, validate)


WORKFLOW = ROOT / ".github/workflows/benchmark-performance-gate.yml"
COMPARE = ROOT / ".github/workflows/benchmark-compare.yml"

SAMPLE = {
    "label": "run-performance-benchmarks",
    "shared": [".github/workflows/benchmark-compare.yml"],
    "fallback": ["src/Respire/*.cs", "benchmarks/Respire.Benchmarks/*.cs"],
    "unmeasured": ["benchmarks/Respire.Benchmarks/TransportBenchmarks.cs"],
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
            key = (entry["fixture"], entry["filter"], entry.get("runner", "ubuntu-latest"))
            self.assertNotIn(key, seen, f"{entry['name']} repeats {seen.get(key)}")
            seen[key] = entry["name"]

    def test_every_benchmark_source_is_a_fixture_unmeasured_or_a_helper(self):
        catalog = load_catalog()
        fixtures = {entry["fixture"] for entry in catalog["classes"]}
        unmeasured = catalog.get("unmeasured", [])
        sources = [path for path in tracked_files()
                   if path.startswith("benchmarks/Respire.Benchmarks/") and path.endswith(".cs")]
        for path in sources:
            with self.subTest(path=path):
                declares = "[Benchmark" in (ROOT / path).read_text(encoding="utf-8")
                listed = any(fnmatchcase(path, pattern) for pattern in unmeasured)
                if declares:
                    self.assertTrue(path in fixtures or listed,
                                    "add the fixture as a class, or to unmeasured if the gate does not run it")
                else:
                    self.assertFalse(listed, "a helper must fall back to every class, not be unmeasured")
                    self.assertEqual(select(catalog, [path])[0], [entry["name"] for entry in catalog["classes"]])

    def test_validation_rejects_malformed_classes(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["classes"][0].update({"fixture": "../Parser.cs", "expected-case-count": 0, "typo": 1,
                                      "zero-allocation-methods": "Other", "job": "Long",
                                      "redis-server": "true", "retained-memory-group-field": "policy"})
        catalog["unmeasured"] = ["benchmarks/Respire.Benchmarks/CacheBenchmarks.cs"]
        catalog["classes"][1]["name"] = "parser"
        del catalog["classes"][1]["paths"]
        errors = "\n".join(validate(catalog))
        for expected in ("unknown key typo", "duplicate class name", "fixture must be", "expected-case-count",
                         "zero-allocation-methods", "job must be", "redis-server must be a boolean",
                         "group field and values", "missing paths", "is listed as unmeasured"):
            self.assertIn(expected, errors)

    def test_validation_rejects_malformed_compare_options(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["classes"][0].update({"runner": "macos-latest", "retry-topologies": "yes", "large-set-stress": 1,
                                      "retained-memory-dimensions": "owner,policy"})
        errors = "\n".join(validate(catalog))
        for expected in ("runner must be one of", "retry-topologies must be a boolean",
                         "large-set-stress must be a boolean", "retained-memory-dimensions needs retained-memory"):
            self.assertIn(expected, errors)

    def test_compare_options_are_accepted_with_retained_memory(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["classes"][0].update({"runner": "windows-latest", "redis-server": True, "retry-topologies": True,
                                      "large-set-stress": True,
                                      "retained-memory": True, "retained-memory-dimensions": "owner,policy"})
        self.assertEqual(validate(catalog), [])
        entry = matrix(catalog, ["parser"])["include"][0]
        self.assertEqual((entry["runner"], entry["retry_topologies"], entry["large_set_stress"],
                          entry["retained_memory_dimensions"]), ("windows-latest", True, True, "owner,policy"))

    def test_regression_threshold_must_be_a_positive_percentage(self):
        for value, valid in ((7.5, True), (10, True), (0, False), (-1, False), (True, False), ("5", False)):
            with self.subTest(value=value):
                catalog = json.loads(json.dumps(SAMPLE))
                catalog["classes"][0]["regression-threshold"] = value
                errors = [error for error in validate(catalog) if "regression-threshold" in error]
                self.assertEqual(errors, [] if valid else ["parser: regression-threshold must be a positive percentage"])

    def test_regression_threshold_is_not_a_benchmark_compare_input(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["classes"][0]["regression-threshold"] = 10
        self.assertNotIn("regression_threshold", matrix(catalog, ["parser"])["include"][0])

    def test_allocation_tolerance_must_be_a_byte_count_above_the_default(self):
        error = "parser: allocation-tolerance must be a number of bytes above the default 23 B"
        for value, valid in ((24, True), (128, True), (23, False), (0, False), (-1, False), (1.5, False), (True, False),
                             ("64", False)):
            with self.subTest(value=value):
                catalog = json.loads(json.dumps(SAMPLE))
                catalog["classes"][0]["allocation-tolerance"] = value
                errors = [error for error in validate(catalog) if "allocation-tolerance" in error]
                self.assertEqual(errors, [] if valid else [error])

    def test_allocation_tolerance_is_a_gate_setting_that_defaults_to_one_byte_under_the_smallest_object(self):
        self.assertEqual(DEFAULT_ALLOCATION_TOLERANCE, 23)
        catalog = json.loads(json.dumps(SAMPLE))
        self.assertEqual(limits(catalog, "parser"), (5.0, 23, frozenset(), frozenset(), frozenset(), frozenset({"Parse"})))
        catalog["classes"][0].update({"regression-threshold": 10, "allocation-tolerance": 64})
        self.assertEqual(limits(catalog, "parser"), (10.0, 64, frozenset(), frozenset(), frozenset(), frozenset({"Parse"})))
        self.assertNotIn("allocation_tolerance", matrix(catalog, ["parser"])["include"][0])

    def test_allocation_tolerance_parameters_scope_the_tolerance(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["classes"][0].update({"allocation-tolerance": 128,
                                      "allocation-tolerance-parameters": "Scenario=CoalescedSingle,Scenario=CoalescedBurst"})
        self.assertEqual([error for error in validate(catalog) if "allocation-tolerance" in error], [])
        self.assertEqual(limits(catalog, "parser"),
                         (5.0, 128, frozenset({"Scenario=CoalescedSingle", "Scenario=CoalescedBurst"}), frozenset(), frozenset(),
                          frozenset({"Parse"})))
        self.assertNotIn("allocation_tolerance_parameters", matrix(catalog, ["parser"])["include"][0])

    def test_method_scopes_limit_the_threshold_and_the_tolerance(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["classes"][1].update({"regression-threshold": 20, "regression-threshold-methods": "Hit",
                                      "allocation-tolerance": 64, "allocation-tolerance-methods": "Hit,Miss"})
        self.assertEqual(validate(catalog), [])
        self.assertEqual(limits(catalog, "cache"),
                         (20.0, 64, frozenset(), frozenset({"Hit"}), frozenset({"Hit", "Miss"}), frozenset()))
        entry = matrix(catalog, ["cache"])["include"][0]
        self.assertNotIn("regression_threshold_methods", entry)
        self.assertNotIn("allocation_tolerance_methods", entry)

    def test_method_scopes_must_name_expected_methods_beside_their_setting(self):
        for key, setting in (("regression-threshold-methods", "regression-threshold"),
                             ("allocation-tolerance-methods", "allocation-tolerance")):
            shape = f"cache: {key} must be comma-separated expected methods"
            needs = f"cache: {key} needs a positive {setting}"
            for options, expected in (({setting: 10, key: "Hit,Miss"}, []),
                                      ({setting: 10, key: "Hit,"}, [shape]),
                                      ({setting: 10, key: "Hit Miss"}, [shape]),
                                      ({setting: 10, key: "Other"}, [shape]),
                                      ({setting: 10, key: ["Hit"]}, [shape]),
                                      ({key: "Hit"}, [needs]),
                                      ({setting: 0, key: "Hit"}, [needs])):
                with self.subTest(key=key, options=options):
                    catalog = json.loads(json.dumps(SAMPLE))
                    catalog["classes"][1].update(options)
                    self.assertEqual([error for error in validate(catalog) if key in error], expected)

    def test_every_method_of_a_medium_class_is_judged_by_its_fastest_launch(self):
        # Only Medium measures two launches, so a Short or Default class keeps the interval test alone.
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["classes"][0]["expected-methods"] = "Parse,Format"
        self.assertEqual(limits(catalog, "parser")[5], frozenset({"Parse", "Format"}))
        self.assertEqual(limits(catalog, "cache")[5], frozenset())
        catalog["classes"][0]["fastest-launch-methods"] = "Parse"
        self.assertIn("parser: unknown key fastest-launch-methods", validate(catalog))

    def test_allocation_tolerance_parameters_must_be_assignments_beside_a_tolerance(self):
        shape = "parser: allocation-tolerance-parameters must be comma-separated Name=Value parameters"
        needs = "parser: allocation-tolerance-parameters needs a positive allocation-tolerance"
        for options, expected in ((({"allocation-tolerance": 64, "allocation-tolerance-parameters": "Size=1"}), []),
                                  (({"allocation-tolerance": 64, "allocation-tolerance-parameters": "Size"}), [shape]),
                                  (({"allocation-tolerance": 64, "allocation-tolerance-parameters": "Size=1,"}), [shape]),
                                  (({"allocation-tolerance": 64, "allocation-tolerance-parameters": ["Size=1"]}), [shape]),
                                  (({"allocation-tolerance-parameters": "Size=1"}), [needs]),
                                  (({"allocation-tolerance": 0, "allocation-tolerance-parameters": "Size=1"}), [needs])):
            with self.subTest(options=options):
                catalog = json.loads(json.dumps(SAMPLE))
                catalog["classes"][0].update(options)
                self.assertEqual([error for error in validate(catalog) if "allocation-tolerance-parameters" in error], expected)

    def test_retry_topologies_must_be_a_boolean_beside_the_redis_server(self):
        for options, expected in (({"retry-topologies": True, "redis-server": True}, []),
                                  ({"retry-topologies": "true", "redis-server": True},
                                   ["parser: retry-topologies must be a boolean"]),
                                  ({"retry-topologies": True}, ["parser: retry-topologies needs redis-server"])):
            with self.subTest(options=options):
                catalog = json.loads(json.dumps(SAMPLE))
                catalog["classes"][0].update(options)
                self.assertEqual([error for error in validate(catalog) if "retry-topologies" in error], expected)

    def test_topology_script_must_be_an_infra_shell_script(self):
        for script, valid in (("benchmarks/Respire.Benchmarks/infra/topology.sh", True),
                              ("benchmarks/Respire.Benchmarks/infra/nested/topology.sh", False),
                              ("benchmarks/Respire.Benchmarks/infra/../../../evil.sh", False),
                              ("benchmarks/Respire.Benchmarks/infra/topology.py", False),
                              ("scripts/benchmarks/start-cluster-replica.sh", False),
                              (True, False)):
            with self.subTest(script=script):
                catalog = json.loads(json.dumps(SAMPLE))
                catalog["classes"][0]["topology-script"] = script
                errors = [error for error in validate(catalog) if "topology-script" in error]
                self.assertEqual(errors, [] if valid else
                                 ["parser: topology-script must be a .sh file directly under benchmarks/Respire.Benchmarks/infra/"])

    def test_validation_rejects_a_topology_script_that_does_not_exist(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["classes"][0]["topology-script"] = "benchmarks/Respire.Benchmarks/infra/missing.sh"
        errors = validate(catalog, ["benchmarks/Respire.Benchmarks/ParserBenchmarks.cs"])
        self.assertIn("parser: topology-script benchmarks/Respire.Benchmarks/infra/missing.sh does not exist", errors)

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

    def test_unclaimed_core_source_selects_only_the_fallback_classes_when_given(self):
        self.assertEqual(select(SAMPLE, ["src/Respire/RespireClient.cs"], fallback_classes=["cache"])[0], ["cache"])
        self.assertEqual(select(SAMPLE, ["src/Respire/RespireClient.cs", "src/Respire/Protocol/RespParser.cs"],
                                fallback_classes=["cache"])[0], ["parser", "cache"])
        self.assertEqual(select(SAMPLE, [".github/workflows/benchmark-compare.yml"], fallback_classes=["cache"])[0],
                         ["parser", "cache"])

    def test_fallback_classes_must_name_classes(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["fallback-classes"] = ["cache", "missing"]
        self.assertEqual(validate(catalog), ["fallback-classes: missing is not a class"])
        catalog["fallback-classes"] = []
        self.assertEqual(validate(catalog), ["fallback-classes: must be a non-empty list of class names"])

    def test_repository_catalog_narrows_unclaimed_core_source_to_a_few_classes(self):
        catalog = load_catalog()
        core = catalog["fallback-classes"]
        self.assertLessEqual(len(core), 8)
        self.assertEqual(select(catalog, ["src/Respire/RespireClient.cs"], fallback_classes=core)[0],
                         [entry["name"] for entry in catalog["classes"] if entry["name"] in core])

    def test_unclaimed_benchmark_helpers_fall_back_to_every_class(self):
        self.assertEqual(self.selected("benchmarks/Respire.Benchmarks/BenchmarkRedisServer.cs"), ["parser", "cache"])

    def test_unmeasured_fixtures_select_nothing(self):
        self.assertEqual(self.selected("benchmarks/Respire.Benchmarks/TransportBenchmarks.cs"), [])

    def test_fallback_files_lists_only_files_that_fell_back(self):
        changed = ["src/Respire/RespireClient.cs", "src/Respire/Protocol/RespParser.cs",
                   "benchmarks/Respire.Benchmarks/TransportBenchmarks.cs", ".github/workflows/benchmark-compare.yml",
                   "benchmarks/Respire.Benchmarks/BenchmarkRedisServer.cs", "docs/README.md"]
        self.assertEqual(fallback_files(SAMPLE, changed),
                         ["src/Respire/RespireClient.cs", "benchmarks/Respire.Benchmarks/BenchmarkRedisServer.cs"])

    def test_claimed_source_does_not_fall_back(self):
        self.assertEqual(self.selected("src/Respire/Protocol/RespParser.cs", "docs/README.md"), ["parser"])

    def test_unrelated_changes_select_nothing(self):
        self.assertEqual(self.selected("tests/Respire.Tests/ParserTests.cs", "website/docs/index.md",
                                       "src/Respire.Search/Query.cs", "src/Respire/PublicAPI.Unshipped.txt"), [])

    def test_reasons_list_the_changed_files_behind_each_class(self):
        _, reasons = select(SAMPLE, ["src/Respire/Protocol/RespParser.cs", "src/Respire/Protocol/RespWriter.cs"])
        self.assertEqual(reasons["parser"], ["src/Respire/Protocol/RespParser.cs", "src/Respire/Protocol/RespWriter.cs"])
        self.assertEqual(reasons["cache"], ["src/Respire/Protocol/RespWriter.cs"])

    def test_catalog_change_selects_every_class_without_the_base_catalog(self):
        catalog = json.loads(json.dumps(SAMPLE))
        catalog["shared"].append(CATALOG_PATH)
        self.assertEqual(select(catalog, [CATALOG_PATH])[0], ["parser", "cache"])

    def test_catalog_change_selects_only_the_classes_it_edits(self):
        base = json.loads(json.dumps(SAMPLE))
        base["shared"].append(CATALOG_PATH)
        edited = json.loads(json.dumps(base))
        edited["classes"][1]["allocation-tolerance"] = 64
        names, reasons = select(edited, [CATALOG_PATH], base)
        self.assertEqual(names, ["cache"])
        self.assertEqual(reasons["cache"], [CATALOG_PATH])

    def test_catalog_change_selects_new_classes(self):
        base = json.loads(json.dumps(SAMPLE))
        base["classes"].pop()
        self.assertEqual(changed_classes(SAMPLE, base), {"cache"})
        self.assertEqual(select(SAMPLE, [CATALOG_PATH], base)[0], ["cache"])

    def test_catalog_change_to_selection_lists_or_removed_classes_selects_nothing(self):
        base = json.loads(json.dumps(SAMPLE))
        base["classes"].append(dict(base["classes"][0], name="removed"))
        edited = json.loads(json.dumps(SAMPLE))
        edited["fallback"].append("src/Respire.Json/*.cs")
        edited["unmeasured"].append("benchmarks/Respire.Benchmarks/OtherBenchmarks.cs")
        self.assertEqual(select(edited, [CATALOG_PATH], base)[0], [])

    def test_catalog_change_still_combines_with_other_changed_files(self):
        edited = json.loads(json.dumps(SAMPLE))
        edited["classes"][1]["allocation-tolerance"] = 64
        self.assertEqual(select(edited, [CATALOG_PATH, "src/Respire/Protocol/RespParser.cs"], SAMPLE)[0], ["parser", "cache"])
        self.assertEqual(select(edited, [CATALOG_PATH, ".github/workflows/benchmark-compare.yml"], SAMPLE)[0],
                         ["parser", "cache"])

    def test_repository_catalog_lists_itself_as_shared(self):
        # Without the base catalog (for example the nightly gate), a catalog change still selects every class.
        self.assertIn(CATALOG_PATH, load_catalog()["shared"])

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
        self.assertEqual(parser["artifact_prefix"], "performance-measure-parser")
        for key, value in DEFAULTS.items():
            self.assertEqual(parser[key.replace("-", "_")], value)
        self.assertIs(cache["redis_server"], True)
        self.assertEqual(cache["job"], "Short")
        self.assertEqual(cache["zero_allocation_methods"], "Hit")

    def test_only_selected_classes_are_included(self):
        self.assertEqual([item["name"] for item in matrix(SAMPLE, ["cache"])["include"]], ["cache"])

    def test_repeat_entries_use_their_own_artifact_prefix(self):
        self.assertEqual(matrix(SAMPLE, ["cache"], REPEAT_PREFIX)["include"][0]["artifact_prefix"], "performance-repeat-cache")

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
            self.assertNotIn("No class claims these files", (root / "summary").read_text())

    def test_plan_with_the_base_catalog_selects_only_edited_classes(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            edited = json.loads(json.dumps(SAMPLE))
            edited["classes"][0]["regression-threshold"] = 10
            (root / "catalog.json").write_text(json.dumps(edited), encoding="utf-8")
            (root / "base.json").write_text(json.dumps(SAMPLE), encoding="utf-8")
            (root / "changed.txt").write_text(CATALOG_PATH + "\n", encoding="utf-8")
            environment = {"GITHUB_OUTPUT": str(root / "output"), "GITHUB_STEP_SUMMARY": str(root / "summary")}
            with mock.patch.dict(os.environ, environment), mock.patch("builtins.print"):
                self.assertEqual(main(["plan", "--catalog", str(root / "catalog.json"), "--base-catalog", str(root / "base.json"),
                                       "--changed", str(root / "changed.txt")]), 0)
            outputs = dict(line.split("=", 1) for line in (root / "output").read_text().splitlines())
            self.assertEqual([item["name"] for item in json.loads(outputs["matrix"])["include"]], ["parser"])

    def test_plan_selects_only_the_fallback_classes_for_unclaimed_core_source(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            catalog = json.loads(json.dumps(SAMPLE))
            catalog["fallback-classes"] = ["parser"]
            (root / "catalog.json").write_text(json.dumps(catalog), encoding="utf-8")
            (root / "changed.txt").write_text("src/Respire/RespireClient.cs\n", encoding="utf-8")
            environment = {"GITHUB_OUTPUT": str(root / "output"), "GITHUB_STEP_SUMMARY": str(root / "summary")}
            with mock.patch.dict(os.environ, environment), mock.patch("builtins.print"):
                self.assertEqual(main(["plan", "--catalog", str(root / "catalog.json"),
                                       "--changed", str(root / "changed.txt")]), 0)
            outputs = dict(line.split("=", 1) for line in (root / "output").read_text().splitlines())
            self.assertEqual([item["name"] for item in json.loads(outputs["matrix"])["include"]], ["parser"])
            self.assertIn("the core `fallback-classes` only", (root / "summary").read_text())

    def plan_with_earlier(self, changed, earlier):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            catalog = {**SAMPLE, "fallback-classes": ["parser"]}
            (root / "catalog.json").write_text(json.dumps(catalog), encoding="utf-8")
            (root / "changed.txt").write_text(changed + "\n", encoding="utf-8")
            (root / "earlier.json").write_text(json.dumps(earlier), encoding="utf-8")
            environment = {"GITHUB_OUTPUT": str(root / "output"), "GITHUB_STEP_SUMMARY": str(root / "summary")}
            with mock.patch.dict(os.environ, environment), mock.patch("builtins.print"):
                self.assertEqual(main(["plan", "--catalog", str(root / "catalog.json"), "--changed", str(root / "changed.txt"),
                                       "--earlier", str(root / "earlier.json")]), 0)
            outputs = dict(line.split("=", 1) for line in (root / "output").read_text().splitlines())
            names = [item["name"] for item in json.loads(outputs["matrix"])["include"]]
            self.assertEqual(outputs["count"], str(len(names)))
            return names, (root / "summary").read_text()

    def test_plan_adds_an_earlier_regressed_class_outside_the_fallback_classes(self):
        run = {"run": 192, "url": "https://example.test/192"}
        names, text = self.plan_with_earlier("src/Respire/RespireClient.cs", {"cache": run})
        self.assertEqual(names, ["parser", "cache"])
        self.assertIn("| parser | `src/Respire/RespireClient.cs` |", text)
        self.assertIn("| cache | suspected regression in [run 192](https://example.test/192) |", text)
        self.assertIn("1 of them only because an earlier run", text)

    def test_plan_measures_an_earlier_regressed_class_when_no_file_selects_any(self):
        run = {"run": 7, "url": "https://example.test/7"}
        self.assertEqual(self.plan_with_earlier("docs/README.md", {"cache": run})[0], ["cache"])
        self.assertEqual(self.plan_with_earlier("docs/README.md", {})[0], [])

    def test_plan_reports_an_earlier_regressed_class_that_left_the_catalog(self):
        run = {"run": 7, "url": "https://example.test/7"}
        names, text = self.plan_with_earlier("docs/README.md", {"gone": run})
        self.assertEqual(names, [])
        self.assertIn("not measured: gone ([run 7](https://example.test/7))", text)

    def test_summary_lists_fallback_files(self):
        changed = ["src/Respire/RespireClient.cs"]
        names, reasons = select(SAMPLE, changed)
        text = summary(names, reasons, changed, fallback_files(SAMPLE, changed))
        self.assertIn("No class claims these files", text)
        self.assertIn("- `src/Respire/RespireClient.cs`", text)


def case(mean, lower, upper, allocated=0, method="Parse", parameters="Size=1"):
    return {"FullName": f"Bench.{method}({parameters})", "Method": method, "Parameters": parameters,
            "Statistics": {"Mean": mean, "ConfidenceInterval": {"Lower": lower, "Upper": upper}},
            "Memory": {"BytesAllocatedPerOperation": allocated}}


def launched(value, *launch_means, iterations=15):
    """Return `value` with Result workload measurements of `iterations` per launch at the given means."""
    measurements = [{"LaunchIndex": launch, "IterationMode": "Workload", "IterationStage": stage,
                     "Operations": 4, "Nanoseconds": 4 * mean}
                    for launch, mean in enumerate(launch_means, 1) for stage in ("Actual", "Result")
                    for _ in range(iterations)]
    return dict(value, Measurements=measurements)


def phases(a, candidate, b):
    return {"baseline-a": {identity(a): a}, "candidate": {identity(candidate): candidate}, "baseline-b": {identity(b): b}}


def write_artifact(root, name, a, candidate, b, flat=False):
    # download-artifact extracts a pattern's only match straight into the target directory.
    for phase, value in (("baseline-a", a), ("candidate", candidate), ("baseline-b", b)):
        directory = (root if flat else root / f"{name}-net11.0") / "results" / phase / "results"
        directory.mkdir(parents=True)
        (directory / "Bench-report-full-compressed.json").write_text(json.dumps({"Benchmarks": [value]}), encoding="utf-8")


BASE = launched(case(100, 98, 102), 99, 101)
SLOWER = launched(case(110, 108, 112), 109, 111)


class DetectionTests(unittest.TestCase):
    def kinds(self, a, candidate, b, threshold=5.0, tolerance=0):
        return [finding["kind"] for finding in detect(phases(a, candidate, b), threshold, tolerance)]

    def allocations(self, a, candidate, b, tolerance=0):
        return self.kinds(case(100, 98, 102, a), case(100, 98, 102, candidate), case(100, 98, 102, b), tolerance=tolerance)

    def test_slower_candidate_above_both_intervals_is_suspected(self):
        findings = detect(phases(BASE, SLOWER, case(101, 99, 103)), 5.0)
        self.assertEqual([finding["kind"] for finding in findings], ["latency"])
        self.assertEqual(findings[0]["label"], "Parse Size=1")
        self.assertIn("+8.91%", findings[0]["detail"])

    def test_slowdown_is_measured_against_the_slower_baseline(self):
        self.assertEqual(self.kinds(BASE, SLOWER, case(106, 104, 107)), [])

    def test_slowdown_within_the_threshold_is_not_suspected(self):
        self.assertEqual(self.kinds(BASE, case(104, 103, 105), BASE), [])

    def test_overlapping_intervals_are_not_suspected(self):
        self.assertEqual(self.kinds(BASE, case(110, 101, 119), BASE), [])
        self.assertEqual(self.kinds(BASE, SLOWER, case(100, 90, 109)), [])

    def test_the_class_threshold_applies(self):
        self.assertEqual(self.kinds(BASE, SLOWER, BASE, threshold=12), [])
        self.assertEqual(self.kinds(BASE, SLOWER, BASE, threshold=9), ["latency"])

    def test_allocation_above_both_baselines_is_suspected(self):
        self.assertEqual(self.kinds(case(100, 98, 102, 24), case(100, 98, 102, 32), case(100, 98, 102, 24)), ["allocation"])
        self.assertEqual(self.kinds(case(100, 98, 102, 24), case(110, 108, 112, 32), case(101, 99, 103, 24)),
                         ["latency", "allocation"])

    def test_allocation_matching_a_baseline_is_not_suspected(self):
        self.assertEqual(self.kinds(case(100, 98, 102, 24), case(100, 98, 102, 32), case(100, 98, 102, 32)), [])
        self.assertEqual(self.kinds(case(100, 98, 102, 32), case(100, 98, 102, 24), case(100, 98, 102, 32)), [])

    def test_any_growth_over_equal_baselines_is_suspected(self):
        self.assertEqual(self.allocations(346720, 346721, 346720), ["allocation"])
        self.assertEqual(self.allocations(0, 1, 0), ["allocation"])

    def test_allocation_inside_the_baseline_spread_is_not_suspected(self):
        # Two baselines of the same code 82 B apart: a candidate up to 82 B above the larger one is noise.
        self.assertEqual(self.allocations(346661, 346743, 346743), [])
        self.assertEqual(self.allocations(346661, 346825, 346743), [])
        self.assertEqual(self.allocations(346743, 346826, 346661), ["allocation"])

    def test_allocation_must_exceed_the_spread_plus_the_class_tolerance(self):
        self.assertEqual(self.allocations(346720, 346860, 346706, tolerance=128), [])
        self.assertEqual(self.allocations(346720, 346862, 346706, tolerance=128), [])
        self.assertEqual(self.allocations(346720, 346863, 346706, tolerance=128), ["allocation"])
        self.assertEqual(self.allocations(0, 64, 0, tolerance=64), [])
        self.assertEqual(self.allocations(0, 65, 0, tolerance=64), ["allocation"])

    def test_scoped_tolerance_applies_only_to_cases_with_a_listed_parameter(self):
        scoped = frozenset({"Scenario=CoalescedSingle"})

        def kinds(parameters, candidate):
            cases = [case(100, 98, 102, allocated, parameters=parameters) for allocated in (6890, candidate, 6890)]
            return [finding["kind"] for finding in detect(phases(*cases), 5.0, 128, scoped)]

        self.assertEqual(kinds("Scenario=CoalescedSingle", 7018), [])
        self.assertEqual(kinds("Scenario=CoalescedSingle", 7019), ["allocation"])
        self.assertEqual(kinds("Count=2&Scenario=CoalescedSingle", 7018), [])
        # Cases outside the scope keep the default tolerance, so one new object per operation is flagged.
        self.assertEqual(kinds("Scenario=DefaultSingle", 6913), [])
        self.assertEqual(kinds("Scenario=DefaultSingle", 6914), ["allocation"])
        self.assertEqual(kinds("Scenario=CoalescedSingleton", 6914), ["allocation"])
        findings = detect(phases(*(case(100, 98, 102, allocated, parameters="Scenario=DefaultSingle")
                                   for allocated in (24, 48, 24))), 5.0, 128, scoped)
        self.assertIn("tolerance 23 B", findings[0]["detail"])

    def test_catalog_tolerances_clear_measured_baseline_noise(self):
        # Measured noise that is suspected at zero tolerance (A / candidate / B bytes per operation).
        # The job-queue row is the largest increase in 22 runs of its millisecond-poll fixture.
        noise = {"cache-query-hash": ("CachedFields=0&ReuseHashFields=False", [(3936, 4037, 3965), (3998, 4051, 4005)]),
                 "job-queue": ("SchedulingEnabled=False", [(20554, 20687, 20526)]),
                 "single-reply-socket": ("", [(181, 220, 199), (193, 201, 195), (196, 203, 193), (161, 162, 161)]),
                 "cache-publication": ("Coalesce=True", [(3586, 3587, 3586), (3751, 3767, 3742)]),
                 "semaphores": ("Semaphore=True", [(4100, 4114, 4099)]),
                 "idle-read-watchdog-pipelines": ("WatchdogEnabled=True", [(209, 211, 209), (212, 214, 211)])}
        catalog = load_catalog()
        for name, (parameters, measurements) in noise.items():
            for a, candidate, b in measurements:
                with self.subTest(name=name, candidate=candidate):
                    cases = [case(100, 98, 102, allocated, parameters=parameters) for allocated in (a, candidate, b)]
                    self.assertEqual([finding["kind"] for finding in detect(phases(*cases), 5.0, 0)], ["allocation"])
                    self.assertEqual(detect(phases(*cases), *limits(catalog, name)), [])

    def test_job_queue_tolerance_still_flags_growth_of_one_kibibyte_per_operation(self):
        cases = [case(100, 98, 102, allocated, parameters="SchedulingEnabled=False") for allocated in (20554, 21578, 20526)]
        self.assertEqual([finding["kind"] for finding in detect(phases(*cases), *limits(load_catalog(), "job-queue"))],
                         ["allocation"])

    def test_cache_query_hash_tolerance_skips_the_cases_that_read_nothing_from_the_server(self):
        cases = [case(100, 98, 102, allocated, parameters="CachedFields=4&ReuseHashFields=False") for allocated in (96, 120, 96)]
        self.assertEqual([finding["kind"] for finding in detect(phases(*cases), *limits(load_catalog(), "cache-query-hash"))],
                         ["allocation"])

    def test_threshold_methods_scope_the_class_threshold(self):
        def kinds(method):
            cases = [case(*interval, method=method) for interval in ((100, 98, 102), (112, 110, 114), (100, 98, 102))]
            return [finding["kind"] for finding in detect(phases(*cases), 20.0, 0, frozenset(), frozenset({"Hit"}))]

        self.assertEqual(kinds("Hit"), [])
        self.assertEqual(kinds("Miss"), ["latency"])
        cases = [case(*interval, method="Miss") for interval in ((100, 98, 102), (112, 110, 114), (100, 98, 102))]
        self.assertIn("(threshold 5%)", detect(phases(*cases), 20.0, 0, frozenset(), frozenset({"Hit"}))[0]["detail"])

    def test_tolerance_methods_scope_the_tolerance_beside_parameters(self):
        def kinds(method, parameters="Size=1", scoped_parameters=frozenset()):
            cases = [case(100, 98, 102, allocated, method=method, parameters=parameters) for allocated in (1, 64, 1)]
            return [finding["kind"] for finding in detect(phases(*cases), 5.0, 128, scoped_parameters, frozenset(), frozenset({"Hit"}))]

        self.assertEqual(kinds("Hit"), [])
        self.assertEqual(kinds("Miss"), ["allocation"])
        self.assertEqual(kinds("Miss", "Scenario=Coalesced", frozenset({"Scenario=Coalesced"})), [])

    def test_catalog_classes_clear_measured_noise_on_unchanged_code(self):
        # Confirmed on changes that cannot reach the fixture: latency as (mean, lower, upper) ns, allocation as bytes per operation.
        catalog = load_catalog()
        noise = {"cache-classification": ("ClassifyRawCatalogSet", [(3.95, 3.90, 4.00), (4.43, 4.106, 4.75), (3.96, 3.91, 4.003)],
                                          [0, 0, 0]),
                 "large-command-serialization": ("LargeThenSmallPipeline", [(100, 98, 102)] * 3, [174, 364, 171])}
        for name, (method, intervals, allocated) in noise.items():
            with self.subTest(name=name):
                cases = [case(*interval, allocated=bytes_, method=method, parameters="")
                         for interval, bytes_ in zip(intervals, allocated)]
                self.assertNotEqual(detect(phases(*cases), 5.0), [])
                self.assertEqual(detect(phases(*cases), *limits(catalog, name)), [])

        cases = [case(100, 98, 102, allocated, method="Set5MiB", parameters="") for allocated in (1, 2, 1)]
        self.assertEqual(detect(phases(*cases), *limits(catalog, "large-command-serialization")), [])

        # About 4 MiB per operation; the per-operation figure moves with the run's gen2 collection count.
        for allocated in ([4194620, 4194712, 4194639], [4195218, 4195309, 4195208]):
            with self.subTest(name="aggregate-payload", allocated=allocated):
                cases = [case(100, 98, 102, bytes_, method="MGetLargeValues", parameters="Count=100") for bytes_ in allocated]
                self.assertNotEqual(detect(phases(*cases), 5.0), [])
                self.assertEqual(detect(phases(*cases), *limits(catalog, "aggregate-payload")), [])

    def test_catalog_scopes_keep_the_default_limits_for_other_methods(self):
        catalog = load_catalog()
        slower = [launched(case(*interval, method="TypedSetConcurrent50Cache", parameters=""), interval[0], interval[0])
                  for interval in ((100, 98, 102), (110, 108, 112), (100, 98, 102))]
        self.assertEqual([finding["kind"] for finding in detect(phases(*slower), *limits(catalog, "cache-classification"))],
                         ["latency"])
        grown = [case(100, 98, 102, allocated, method="Set10KiB", parameters="") for allocated in (96, 120, 96)]
        self.assertEqual([finding["kind"] for finding in detect(phases(*grown), *limits(catalog, "large-command-serialization"))],
                         ["allocation"])
        grown = [case(100, 98, 102, allocated, method="MGet", parameters="Count=100") for allocated in (5624, 5648, 5624)]
        self.assertEqual([finding["kind"] for finding in detect(phases(*grown), *limits(catalog, "aggregate-payload"))],
                         ["allocation"])

    def test_default_tolerance_still_flags_one_new_object_per_operation(self):
        # The default stays below the smallest 64-bit object (24 B), so one new allocation per call is still caught.
        for a, candidate, b in ((0, 24, 0), (280, 304, 280)):
            with self.subTest(candidate=candidate):
                cases = [case(100, 98, 102, allocated, method="Get64", parameters="") for allocated in (a, candidate, b)]
                self.assertEqual([finding["kind"] for finding in detect(phases(*cases), *limits(load_catalog(), "single-reply-socket"))],
                                 ["allocation"])
                self.assertEqual([finding["kind"] for finding in detect(phases(*cases), 5.0)], ["allocation"])

    def test_default_tolerance_clears_amortized_noise_confirmed_on_an_unrelated_change(self):
        # Gate runs 50538496246 and 50558633952 on one head of a client-cache change, which none of these fixtures reach
        # (A / candidate / B bytes per operation). The last two were confirmed by the repeat at a 0 B default.
        catalog = load_catalog()
        noise = [("connection-contention", "ConcurrentGetPipelines", "", (166, 170, 163)),
                 ("connection-contention", "ConcurrentGetPipelines", "", (160, 173, 162)),
                 ("idle-read-watchdog-values", "GetLargeBytes", "WatchdogEnabled=False", (1048862, 1048876, 1048866)),
                 ("idle-read-watchdog-pipelines", "ConcurrentGetPipelines", "WatchdogEnabled=True", (214, 217, 214)),
                 ("byte-get", "GetBytes", "PayloadLength=1024", (1048, 1049, 1048)),
                 ("command-retry", "TypedLength", "Policy=Disabled", (0, 1, 0)),
                 ("single-reply-socket", "Get64", "", (280, 281, 280))]
        for name, method, parameters, allocated in noise:
            with self.subTest(name=name, allocated=allocated):
                cases = [case(100, 98, 102, bytes_, method=method, parameters=parameters) for bytes_ in allocated]
                self.assertEqual([finding["kind"] for finding in detect(phases(*cases), 5.0, 0)], ["allocation"])
                self.assertEqual(detect(phases(*cases), *limits(catalog, name)), [])

    def test_one_slow_candidate_launch_does_not_raise_a_suspicion_for_a_fastest_launch_method(self):
        launches = frozenset({"Parse"})
        a, b = launched(case(500, 490, 510), 495, 505), launched(case(510, 500, 520), 505, 515)
        one_slow = launched(case(860, 760, 960), 1220, 500)
        self.assertEqual(self.kinds(a, one_slow, b), ["latency"])
        self.assertEqual(detect(phases(a, one_slow, b), 5.0, 0, frozenset(), frozenset(), frozenset(), launches), [])

        all_slow = launched(case(600, 590, 610), 595, 605)
        findings = detect(phases(a, all_slow, b), 5.0, 0, frozenset(), frozenset(), frozenset(), launches)
        self.assertEqual([finding["kind"] for finding in findings], ["latency"])
        self.assertIn("fastest launch +17.82% against the slower baseline's fastest launch", findings[0]["detail"])

    def test_fastest_launch_methods_leave_other_methods_on_the_interval_test(self):
        a, b = launched(case(500, 490, 510), 495, 505), launched(case(510, 500, 520), 505, 515)
        one_slow = launched(case(860, 760, 960), 1220, 500)
        findings = detect(phases(a, one_slow, b), 5.0, 0, frozenset(), frozenset(), frozenset(), frozenset({"Other"}))
        self.assertEqual([finding["kind"] for finding in findings], ["latency"])
        self.assertNotIn("fastest launch", findings[0]["detail"])

    def test_a_fastest_launch_method_without_launch_results_fails(self):
        with self.assertRaisesRegex(ValueError, "no per-launch workload results"):
            detect(phases(case(100, 98, 102), case(110, 108, 112), case(100, 98, 102)), 5.0, 0, frozenset(), frozenset(),
                   frozenset(), frozenset({"Parse"}))

    def test_large_get_slow_processes_on_unchanged_code_are_not_suspected(self):
        # Per-launch means in us from gate run 50464802284: one candidate process ran every iteration at about twice the time.
        catalog = load_catalog()
        cases = [launched(case(mean * 1000, lower * 1000, upper * 1000, method="GetLargeBytes", parameters="WatchdogEnabled=False"),
                          *(launch * 1000 for launch in launch_means))
                 for (mean, lower, upper), launch_means in (((500, 490, 510), (487, 512)), ((862, 770, 954), (1227, 497)),
                                                            ((508, 498, 518), (518, 498)))]
        self.assertEqual(self.kinds(*cases), ["latency"])
        self.assertEqual(detect(phases(*cases), *limits(catalog, "idle-read-watchdog-values")), [])

        # A change that slows every process by about 20% is still suspected.
        regressed = list(cases)
        regressed[1] = launched(case(600000, 590000, 610000, method="GetLargeBytes", parameters="WatchdogEnabled=False"),
                                597000, 603000)
        self.assertEqual([finding["kind"] for finding in detect(phases(*regressed), *limits(catalog, "idle-read-watchdog-values"))],
                         ["latency"])

    def test_allocation_finding_reports_the_limit(self):
        findings = detect(phases(case(100, 98, 102, 346720), case(100, 98, 102, 346962), case(100, 98, 102, 346706)), 5.0, 128)
        self.assertEqual(findings[0]["detail"], "346962 B per operation against 346720 B (A) and 346706 B (B); "
                                                "limit 346862 B (baseline spread 14 B, tolerance 128 B)")

    def test_repeat_confirms_only_the_same_case_and_kind(self):
        latency = {"case": "k", "label": "Parse", "kind": "latency", "detail": ""}
        allocation = dict(latency, kind="allocation")
        confirmed, cleared = confirm({"parser": [latency, allocation], "cache": [latency]},
                                     {"parser": [latency], "cache": [allocation]})
        self.assertEqual(confirmed, [("parser", latency)])
        self.assertEqual(cleared, [("parser", allocation), ("cache", latency)])



def gc_log(*cases):
    """Return a BenchmarkDotNet log with one `// GC:` sample per launch: cases are (display, [(bytes, operations)])."""
    lines = []
    for display, launches in cases:
        lines.append(f"// Benchmark: {display}")
        for number, (size, operations) in enumerate(launches, 1):
            lines += [f"// Launch: {number} / {len(launches)}", "WorkloadResult  1: 4 op, 400 ns, 100 ns/op",
                      f"// GC:  0 0 0 {size} {operations}", ""]
    return "\n".join(lines) + "\n"


def with_launches(value, *per_operation):
    return dict(value, **{LAUNCH_ALLOCATIONS: list(per_operation)})


class LaunchAllocationTests(unittest.TestCase):
    DISPLAY = "Bench.Parse: Job-X(IterationCount=15, LaunchCount=2) [Size=1]"

    def parse(self, text):
        with TemporaryDirectory() as directory:
            log = Path(directory) / "candidate.log"
            log.write_text(text, encoding="utf-8")
            return launch_allocations(log)

    def test_reads_bytes_per_operation_for_every_launch(self):
        other = "Bench.Parse: Job-X(IterationCount=15, LaunchCount=2) [Size=2]"
        self.assertEqual(self.parse(gc_log((self.DISPLAY, [(25120, 1), (23888, 1)]), (other, [(128, 4), (96, 4)]))),
                         {self.DISPLAY: [25120.0, 23888.0], other: [32.0, 24.0]})

    def test_a_case_without_a_sample_for_every_launch_has_no_samples(self):
        text = gc_log((self.DISPLAY, [(25120, 1), (23888, 1)]))
        missing = text.replace("// GC:  0 0 0 23888 1\n", "")
        self.assertEqual(self.parse(missing), {})
        self.assertEqual(self.parse(text.replace("// Launch: 2 / 2", "// Launch: 3 / 2")), {})
        self.assertEqual(self.parse(text.replace("23888 1", "23888 0")), {})
        self.assertEqual(self.parse(text.replace("23888 1", "23888")), {})

    def test_load_cases_attaches_samples_by_display_name(self):
        value = dict(case(100, 98, 102, 23888), DisplayInfo=self.DISPLAY)
        with TemporaryDirectory() as directory:
            root = Path(directory)
            write_artifact(root, "parser", value, value, value, flat=True)
            (root / "candidate.log").write_text(gc_log((self.DISPLAY, [(25120, 1), (23888, 1)])), encoding="utf-8")
            phases = load_cases(root)
        self.assertEqual(phases["candidate"][identity(value)][LAUNCH_ALLOCATIONS], [25120.0, 23888.0])
        self.assertNotIn(LAUNCH_ALLOCATIONS, phases["baseline-a"][identity(value)])

    def kinds(self, a, candidate, b, tolerance=DEFAULT_ALLOCATION_TOLERANCE):
        return [finding["kind"] for finding in detect(phases(a, candidate, b), 5.0, tolerance)]

    def test_one_launch_above_the_baseline_launches_is_not_suspected(self):
        # Performance gate repeat of job-queue: the report kept launch 2 alone, and that launch was
        # 2392 B over the larger baseline report while the launches of the same commit spread by 3080 B.
        a = with_launches(case(100, 98, 102, 20416), 21736, 20416)
        candidate = with_launches(case(100, 98, 102, 23888), 25120, 23888)
        b = with_launches(case(100, 98, 102, 21360), 23496, 21360)
        self.assertEqual(self.kinds(a, candidate, b), [])
        self.assertEqual(self.kinds(*(dict(value, **{LAUNCH_ALLOCATIONS: None}) for value in (a, candidate, b))), ["allocation"])

    def test_every_launch_above_the_limit_is_suspected(self):
        a = with_launches(case(100, 98, 102, 21000), 21000, 21500)
        b = with_launches(case(100, 98, 102, 21200), 21200, 21100)
        candidate = with_launches(case(100, 98, 102, 26000), 22024, 26000)
        self.assertEqual(self.kinds(a, candidate, b), ["allocation"])
        self.assertEqual(self.kinds(a, with_launches(candidate, 22023, 26000), b), [])
        detail = detect(phases(a, candidate, b), 5.0, 23)[0]["detail"]
        self.assertIn("22024.0/26000.0 B per operation", detail)
        self.assertIn("limit 22023.0 B (baseline launch spread 500.0 B, tolerance 23 B)", detail)

    def test_one_new_object_per_operation_is_still_suspected_in_deterministic_code(self):
        base = with_launches(case(100, 98, 102, 32), 32.0000152, 32.0000152)
        self.assertEqual(self.kinds(base, with_launches(case(100, 98, 102, 56), 56.0000152, 56.0000152), base),
                         ["allocation"])
        self.assertEqual(self.kinds(base, with_launches(case(100, 98, 102, 32), 32.0000152, 32.0000152), base), [])

    def test_a_phase_without_samples_uses_the_reported_allocation(self):
        a = with_launches(case(100, 98, 102, 32), 32, 32)
        self.assertEqual(self.kinds(a, with_launches(case(100, 98, 102, 56), 32, 32), case(100, 98, 102, 32)),
                         ["allocation"])


class SecondBaselineTests(unittest.TestCase):
    def decide(self, a, candidate, name="parser", b=None):
        """Run the command on two or three measured phases. Return whether it skipped baseline B, and the loaded phases."""
        with TemporaryDirectory() as directory, mock.patch("builtins.print"):
            root = Path(directory)
            (root / "catalog.json").write_text(json.dumps(SAMPLE), encoding="utf-8")
            for phase, value in (("baseline-a", a), ("candidate", candidate)):
                reports = root / "results" / phase / "results"
                reports.mkdir(parents=True)
                (reports / "Bench-report-full-compressed.json").write_text(json.dumps({"Benchmarks": [value]}), encoding="utf-8")
            self.assertEqual(main(["second-baseline", "--name", name, "--results", str(root),
                                   "--catalog", str(root / "catalog.json")]), 0)
            skipped = (root / SKIPPED_BASELINE).is_file()
            return skipped, load_cases(root) if skipped else None

    def test_a_candidate_that_passes_against_a_skips_b_and_is_not_suspected(self):
        skipped, loaded = self.decide(BASE, launched(case(101, 99, 103), 100, 102))
        self.assertTrue(skipped)
        self.assertEqual(loaded["baseline-b"], loaded["baseline-a"])
        self.assertEqual(detect(loaded, *limits(SAMPLE, "parser")), [])

    def test_a_slower_or_larger_candidate_measures_b(self):
        self.assertFalse(self.decide(BASE, SLOWER)[0])
        self.assertFalse(self.decide(BASE, launched(case(100, 98, 102, 24), 99, 101))[0])

    def test_a_zero_allocation_case_over_its_fixed_budget_measures_b(self):
        def hit(allocated, operations):
            value = case(100, 98, 102, allocated, method="Hit")
            value["Memory"]["TotalOperations"] = operations
            return value

        self.assertTrue(self.decide(hit(0, 32768), hit(1, 8192), "cache")[0])
        self.assertFalse(self.decide(hit(0, 32768), hit(1, 32768), "cache")[0])

    def test_no_baseline_b_can_turn_a_passing_candidate_into_a_suspicion(self):
        scoped = limits(SAMPLE, "parser")
        for mean, allocated in ((90, 0), (100, 200), (110, 400), (150, 1000)):
            for candidate in (launched(case(104, 102, 106, 300), 103, 105), launched(case(99, 97, 101, 210), 98, 100)):
                a = launched(case(100, 98, 102, 280), 99, 101)
                self.assertEqual(detect(phases(a, candidate, a), *scoped), [])
                b = launched(case(mean, mean - 2, mean + 2, allocated), mean - 1, mean + 1)
                self.assertEqual(detect(phases(a, candidate, b), *scoped), [])

    def test_a_missing_baseline_b_without_the_marker_still_fails(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            write_artifact(root, "parser", BASE, BASE, BASE, flat=True)
            for report in (root / "results/baseline-b/results").iterdir():
                report.unlink()
            with self.assertRaisesRegex(ValueError, "no baseline-b results"):
                load_cases(root)


class AssessTests(unittest.TestCase):
    def run_assess(self, root, artifacts, names, flat=False):
        (root / "catalog.json").write_text(json.dumps(SAMPLE), encoding="utf-8")
        for name, values in artifacts.items():
            write_artifact(root / "measurements", MEASURE_PREFIX + name, *values, flat=flat)
        plan = json.dumps(matrix(SAMPLE, names))
        environment = {"GITHUB_OUTPUT": str(root / "output"), "GITHUB_STEP_SUMMARY": str(root / "summary")}
        with mock.patch.dict(os.environ, environment), mock.patch("builtins.print"):
            code = main(["assess", "--catalog", str(root / "catalog.json"), "--matrix", plan,
                         "--results", str(root / "measurements")])
        outputs = dict(line.split("=", 1) for line in (root / "output").read_text().splitlines()) if code == 0 else {}
        return code, outputs

    def test_only_suspected_classes_are_repeated(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            code, outputs = self.run_assess(root, {"parser": (BASE, SLOWER, BASE), "cache": (BASE, BASE, BASE)},
                                            ["parser", "cache"])
            self.assertEqual(code, 0)
            self.assertEqual(outputs["count"], "1")
            repeat = json.loads(outputs["matrix"])["include"]
            self.assertEqual([(item["name"], item["artifact_prefix"]) for item in repeat],
                             [("parser", "performance-repeat-parser")])
            self.assertEqual([finding["kind"] for finding in json.loads(outputs["suspected"])["parser"]], ["latency"])
            self.assertIn("| parser | Parse Size=1 | latency |", (root / "summary").read_text())

    def test_a_single_class_artifact_extracted_without_its_directory_is_read(self):
        with TemporaryDirectory() as directory:
            code, outputs = self.run_assess(Path(directory), {"parser": (BASE, SLOWER, BASE)}, ["parser"], flat=True)
            self.assertEqual((code, outputs["count"]), (0, "1"))

    def test_a_flat_artifact_is_not_attributed_to_one_of_several_classes(self):
        with TemporaryDirectory() as directory:
            code, _ = self.run_assess(Path(directory), {"parser": (BASE, SLOWER, BASE)}, ["parser", "cache"], flat=True)
            self.assertEqual(code, 1)

    def test_no_suspected_regression_repeats_nothing(self):
        with TemporaryDirectory() as directory:
            code, outputs = self.run_assess(Path(directory), {"parser": (BASE, BASE, BASE)}, ["parser"])
            self.assertEqual((code, outputs["count"], json.loads(outputs["suspected"])), (0, "0", {}))

    def test_a_missing_class_artifact_fails(self):
        with TemporaryDirectory() as directory:
            code, _ = self.run_assess(Path(directory), {"parser": (BASE, BASE, BASE)}, ["parser", "cache"])
            self.assertEqual(code, 1)


class VerdictTests(unittest.TestCase):
    def test_passing_and_empty_plans_pass(self):
        self.assertIsNone(judge("success", "success", 3, "success", "skipped", 0))
        self.assertIsNone(judge("success", "skipped", 0, "skipped", "skipped", 0))
        self.assertIsNone(judge("success", "success", 3, "success", "success", 1))

    def test_failures_fail(self):
        self.assertIn("plan job", judge("failure", "skipped", 0, "skipped", "skipped", 0))
        self.assertIn("did not pass", judge("success", "failure", 2, "skipped", "skipped", 0))
        self.assertIn("did not pass", judge("success", "cancelled", 2, "skipped", "skipped", 0))
        self.assertIn("did not pass", judge("success", "skipped", 2, "skipped", "skipped", 0))
        self.assertIn("regression check", judge("success", "success", 2, "failure", "skipped", 0))
        self.assertIn("regression check", judge("success", "success", 2, "skipped", "skipped", 0))
        self.assertIn("repeat measurement", judge("success", "success", 2, "success", "failure", 1))
        self.assertIn("repeat measurement", judge("success", "success", 2, "success", "skipped", 1))

    def test_verdict_command_exit_codes(self):
        with mock.patch("builtins.print") as output:
            self.assertEqual(main(["verdict", "--plan-result", "success", "--compare-result", "skipped", "--count", ""]), 0)
        printed = [str(call.args[0]) for call in output.call_args_list]
        self.assertTrue(any(line.startswith("::notice::") for line in printed), printed)
        with mock.patch("builtins.print"):
            self.assertEqual(main(["verdict", "--plan-result", "success", "--compare-result", "failure", "--count", "4"]), 1)
            self.assertEqual(main(["verdict", "--plan-result", "success", "--compare-result", "success", "--count", "4",
                                   "--assess-result", "success", "--suspected", "{}"]), 0)

    def run_verdict(self, root, repeat, *options):
        (root / "catalog.json").write_text(json.dumps(SAMPLE), encoding="utf-8")
        write_artifact(root / "repeats", REPEAT_PREFIX + "parser", *repeat, flat=True)
        suspected = {"parser": detect(phases(BASE, SLOWER, BASE), 5.0)}
        with mock.patch.dict(os.environ, {"GITHUB_STEP_SUMMARY": str(root / "summary")}), mock.patch("builtins.print"):
            code = main(["verdict", "--plan-result", "success", "--compare-result", "success", "--count", "2",
                         "--assess-result", "success", "--repeat-result", "success",
                         "--suspected", json.dumps(suspected), "--results", str(root / "repeats"),
                         "--catalog", str(root / "catalog.json"), *options])
        return code, (root / "summary").read_text()

    def test_a_confirmed_report_replaces_the_failure(self):
        with TemporaryDirectory() as directory:
            report = Path(directory) / "confirmed.json"
            code, text = self.run_verdict(Path(directory), (BASE, SLOWER, BASE), "--confirmed-report", str(report))
            self.assertEqual(code, 0)
            self.assertIn("1 regressions confirmed", text)
            self.assertEqual([finding["kind"] for finding in json.loads(report.read_text())["parser"]], ["latency"])
        with TemporaryDirectory() as directory:
            report = Path(directory) / "confirmed.json"
            self.assertEqual(self.run_verdict(Path(directory), (BASE, BASE, BASE), "--confirmed-report", str(report))[0], 0)
            self.assertFalse(report.exists())

    def test_a_regression_the_repeat_shows_again_fails(self):
        with TemporaryDirectory() as directory:
            code, text = self.run_verdict(Path(directory), (BASE, SLOWER, BASE))
            self.assertEqual(code, 1)
            self.assertIn("1 regressions confirmed", text)

    def test_a_regression_the_repeat_clears_passes(self):
        with TemporaryDirectory() as directory:
            code, text = self.run_verdict(Path(directory), (BASE, case(101, 99, 103), BASE))
            self.assertEqual(code, 0)
            self.assertIn("1 suspected regressions cleared", text)
            self.assertNotIn("confirmed by", text)

    def test_a_case_suspected_only_in_the_repeat_is_reported_without_failing(self):
        with TemporaryDirectory() as directory:
            allocating = case(100, 98, 102, 24)
            code, text = self.run_verdict(Path(directory), (BASE, allocating, BASE))
            self.assertEqual(code, 0)
            self.assertIn("which the first measurement did not", text)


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

    def test_plan_reads_the_classes_that_earlier_runs_flagged(self):
        job = self.workflow["jobs"]["plan"]
        self.assertEqual(job["permissions"]["actions"], "read")
        runs = [step.get("run", "") for step in job["steps"]]
        collect = next(index for index, run in enumerate(runs) if "EarlierRegressions.py" in run)
        plan = next(index for index, run in enumerate(runs) if "PerformanceGate.py plan" in run)
        self.assertLess(collect, plan)
        self.assertIn("--output earlier-regressions.json", runs[collect])
        self.assertIn("--earlier earlier-regressions.json", runs[plan])

    def test_job_names_match_the_ones_that_earlier_regressions_reads(self):
        jobs = self.workflow["jobs"]
        self.assertEqual(jobs["assess"]["name"], EarlierRegressions.ASSESS_JOB)
        self.assertEqual(jobs["compare"]["name"], "${{ matrix.name }}")
        self.assertEqual(jobs["repeat"]["name"], EarlierRegressions.REPEAT_JOB_PREFIX + "${{ matrix.name }}")
        self.assertEqual(WORKFLOW.name, EarlierRegressions.WORKFLOW)

    def test_repeat_runs_suspected_classes_with_the_same_inputs_and_a_different_code_layout(self):
        jobs = self.workflow["jobs"]
        repeat = dict(jobs["repeat"]["with"])
        self.assertEqual(repeat.pop("runtime-environment"), REPEAT_RUNTIME_ENVIRONMENT)
        self.assertEqual(repeat, jobs["compare"]["with"])
        self.assertNotIn("runtime-environment", jobs["compare"]["with"])
        self.assertIn("runtime-environment", self.compare["on"]["workflow_call"]["inputs"])
        self.assertEqual(jobs["repeat"]["uses"], jobs["compare"]["uses"])
        self.assertIn("needs.assess.outputs.matrix", jobs["repeat"]["strategy"]["matrix"])
        self.assertEqual(set(jobs["verdict"]["needs"]), {"plan", "compare", "assess", "repeat"})

    def test_repeat_padding_setting_matches_the_benchmark_helper_and_reaches_both_sources(self):
        helper = "benchmarks/Respire.Benchmarks/CodeLayoutPadding.cs"
        source = (ROOT / helper).read_text(encoding="utf-8")
        name = re.search(r'VariableName = "([A-Z_]+)"', source).group(1)
        methods = len(re.findall(r"nameof\(Pad\d\)", source))
        settings = dict(setting.split("=", 1) for setting in REPEAT_RUNTIME_ENVIRONMENT.split())
        self.assertIn(name, settings)
        self.assertTrue(1 <= int(settings[name]) <= methods)
        # The helper's table shows counts 2 and 3 move later code by half a cache line on Windows and
        # Linux; other counts keep the original offset within a cache line on at least one system.
        self.assertIn(settings[name], {"2", "3"})
        copy_step = next(step["run"] for step in self.compare["jobs"]["compare"]["steps"]
                         if step.get("name") == "Verify pinned sources and use an identical fixture")
        self.assertIn("'CodeLayoutPadding.cs'", copy_step)

    def test_both_passes_keep_two_launches_for_the_interval_gate(self):
        for name in ("compare", "repeat"):
            with self.subTest(job=name):
                self.assertEqual(self.workflow["jobs"][name]["with"]["interval-gate"], "true")

    def test_artifact_downloads_match_the_matrix_prefixes(self):
        jobs = self.workflow["jobs"]
        patterns = {name: [step["with"]["pattern"] for step in jobs[name]["steps"]
                           if step.get("uses", "").startswith("actions/download-artifact@")]
                    for name in ("assess", "verdict")}
        self.assertEqual(patterns, {"assess": [MEASURE_PREFIX + "*"], "verdict": [REPEAT_PREFIX + "*"]})

    def test_every_matrix_field_reaches_a_benchmark_compare_input(self):
        inputs = self.compare["on"]["workflow_call"]["inputs"]
        passed = self.workflow["jobs"]["compare"]["with"]
        self.assertLessEqual(set(passed), set(inputs))
        fields = set(matrix(load_catalog(), [entry["name"] for entry in load_catalog()["classes"]])["include"][0])
        referenced = {match for value in passed.values() for match in re.findall(r"matrix\.([a-z_]+)", value)}
        self.assertEqual(referenced, fields)
        for key in fields:
            self.assertIn(f"${{{{ matrix.{key} }}}}", passed["gate-class" if key == "name" else key.replace("_", "-")])

    def test_defaults_match_benchmark_compare(self):
        inputs = self.compare["on"]["workflow_call"]["inputs"]
        for key, value in DEFAULTS.items():
            with self.subTest(key=key):
                expected = str(value).lower() if isinstance(value, bool) else value
                self.assertEqual(inputs[key].get("default", ""), expected)


if __name__ == "__main__":
    unittest.main()

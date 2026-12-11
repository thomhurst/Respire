import importlib.util
import unittest
from pathlib import Path

import yaml


ROOT = Path(__file__).resolve().parents[2]


def _load_split_module():
    path = ROOT / ".github/scripts/split_benchmark_cpus.py"
    spec = importlib.util.spec_from_file_location("split_benchmark_cpus", path)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


split_benchmark_cpus = _load_split_module()


class SplitBenchmarkCpusTests(unittest.TestCase):
    def test_splits_four_physical_cores_with_smt_disjointly(self):
        # Typical 8-vCPU / 4-physical-core AMD EPYC VM (ubicloud-standard-8).
        lscpu = "\n".join(
            [
                "# CPU,Core,Socket",
                "0,0,0",
                "1,1,0",
                "2,2,0",
                "3,3,0",
                "4,0,0",
                "5,1,0",
                "6,2,0",
                "7,3,0",
            ]
        )
        server, client = split_benchmark_cpus.split_cpus(lscpu)
        self.assertEqual(server, "0,4")
        self.assertEqual(client, "1,2,3,5,6,7")

    def test_splits_adjacent_smt_siblings(self):
        lscpu = "\n".join(
            [
                "# CPU,Core,Socket",
                "0,0,0",
                "1,0,0",
                "2,1,0",
                "3,1,0",
                "4,2,0",
                "5,2,0",
                "6,3,0",
                "7,3,0",
            ]
        )
        server, client = split_benchmark_cpus.split_cpus(lscpu)
        self.assertEqual(server, "0,1")
        self.assertEqual(client, "2,3,4,5,6,7")

    def test_splits_non_smt_arm_cores(self):
        lscpu = "\n".join(
            [
                "# CPU,Core,Socket",
                "0,0,0",
                "1,1,0",
                "2,2,0",
                "3,3,0",
            ]
        )
        server, client = split_benchmark_cpus.split_cpus(lscpu)
        self.assertEqual(server, "0")
        self.assertEqual(client, "1,2,3")

    def test_distinguishes_matching_core_ids_across_sockets(self):
        lscpu = "\n".join(
            [
                "# CPU,Core,Socket",
                "0,0,0",
                "1,0,1",
                "2,1,0",
                "3,1,1",
            ]
        )
        server, client = split_benchmark_cpus.split_cpus(lscpu)
        self.assertEqual(server, "0")
        self.assertEqual(client, "1,2,3")

    def test_skips_pinning_when_only_one_physical_core_exists(self):
        lscpu = "# CPU,Core,Socket\n0,0,0\n1,0,0\n"
        self.assertEqual(split_benchmark_cpus.split_cpus(lscpu), ("", ""))

    def test_comparison_and_stress_workflows_target_ubicloud_standard_8(self):
        expected_jobs = {
            "benchmark-comparison.yml": ("comparison-benchmarks", "publish-to-docs"),
            "stress-tests.yml": ("stress", "publish-to-docs"),
            "benchmark-valkey-glide.yml": ("glide-comparison", None),
            "benchmark-redis-throughput.yml": ("redis-throughput-benchmarks", None),
        }
        for filename, (measure_job, docs_job) in expected_jobs.items():
            workflow = yaml.load(
                (ROOT / ".github/workflows" / filename).read_text(encoding="utf-8"),
                Loader=yaml.BaseLoader,
            )
            jobs = workflow["jobs"]
            with self.subTest(workflow=filename, job=measure_job):
                self.assertEqual(jobs[measure_job]["runs-on"], "ubicloud-standard-8")
                self.assertIn("timeout-minutes", jobs[measure_job])
                self.assertLessEqual(int(jobs[measure_job]["timeout-minutes"]), 90)
            if docs_job is not None:
                with self.subTest(workflow=filename, job=docs_job):
                    self.assertEqual(jobs[docs_job]["runs-on"], "ubuntu-latest")


if __name__ == "__main__":
    unittest.main()

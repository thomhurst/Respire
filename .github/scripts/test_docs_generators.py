import json
import re
import tempfile
import unittest
from pathlib import Path

import benchmark_docs
import stress_docs


class BenchmarkDocsTests(unittest.TestCase):
    def test_groups_reports_by_framework(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            report = (
                root
                / "comparison-benchmarks-net10.0"
                / "results"
                / "Respire.Benchmarks.Sample-report-github.md"
            )
            report.parent.mkdir(parents=True)
            report.write_text("| Method | Mean |\n|---|---:|\n| Get | 1 ns |", encoding="utf-8")

            document = benchmark_docs.build_document(
                [report], root, "0123456789abcdef", "2026-08-08 12:00 UTC", "https://example.test/run"
            )

        self.assertIn("## net10.0", document)
        self.assertIn("| Get | 1 ns |", document)
        self.assertIn("`0123456789ab`", document)

    def test_reads_framework_from_report_without_artifact_folder(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            report = root / "results" / "Respire.Benchmarks.Sample-report-github.md"
            report.parent.mkdir(parents=True)
            report.write_text(
                "```\n  [Host] : .NET 10.0.3 (10.0.326.7603), X64 RyuJIT\n```\n\n"
                "| Method | Mean |\n|---|---:|\n| Get | 1 ns |",
                encoding="utf-8",
            )

            document = benchmark_docs.build_document(
                [report], root, "0123456789abcdef", "2026-08-08 12:00 UTC", "https://example.test/run"
            )

        self.assertIn("## net10.0", document)
        self.assertNotIn("unknown framework", document)

    def test_adds_visual_comparison_from_latest_framework(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            report = (
                root
                / "comparison-benchmarks-net10.0"
                / "results"
                / "Respire.Benchmarks.CommonOperationsBenchmarks-report-github.md"
            )
            report.parent.mkdir(parents=True)
            report.write_text(
                "| Method | Categories | Mean | Ratio |\n"
                "|---|---|---:|---:|\n"
                "| StackExchange_Get | GET | 1.00 μs | 1.00 |\n"
                "| Respire_Get | GET | 750 ns | 0.75 |",
                encoding="utf-8",
            )

            document = benchmark_docs.build_document(
                [report], root, "abc", "now", "https://example.test/run"
            )

        self.assertIn("import ComparisonBarChart", document)
        self.assertIn("Selected operation time — net10.0", document)
        self.assertIn('format="duration-ns"', document)
        self.assertIn("showRatio", document)
        self.assertIn('"other":1000.0', document)
        self.assertIn('"respire":750.0', document)

    def test_cache_chart_includes_respire_server_read(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            report = (
                root
                / "comparison-benchmarks-net10.0"
                / "results"
                / "Respire.Benchmarks.ClientSideCachingBenchmarks-report-github.md"
            )
            report.parent.mkdir(parents=True)
            report.write_text(
                "| Method | Categories | Mean | Ratio |\n"
                "|---|---|---:|---:|\n"
                "| StackExchange_Get_ServerRead | GET hot | 150 μs | 1.00 |\n"
                "| Respire_Get_ServerRead | GET hot | 145 μs | 0.97 |\n"
                "| Respire_Get_ClientCacheHit | GET hot | 200 ns | 0.001 |",
                encoding="utf-8",
            )

            document = benchmark_docs.build_document(
                [report], root, "abc", "now", "https://example.test/run"
            )

        self.assertIn("with its client cache off", document)
        self.assertIn('respireLabel="Respire cache hit"', document)
        self.assertIn('"respireServer":145000.0', document)

    def test_api_variant_does_not_replace_the_baseline(self) -> None:
        rows = (
            "| Method | Categories | Mean | Ratio |\n"
            "|---|---|---:|---:|\n"
            "| StackExchange_Get | GET | 200 μs | 1.00 |\n"
            "| StackExchange_Get_ValueTaskApi | GET | 400 μs | 2.00 |\n"
            "| Respire_Get | GET | 100 μs | 0.50 |"
        )

        chart_rows = benchmark_docs._chart_rows("CommonOperationsBenchmarks", rows)
        ratios = benchmark_docs._ratios(rows)

        self.assertEqual([{"label": "GET", "other": 200_000.0, "respire": 100_000.0}], chart_rows)
        self.assertEqual({("Respire_Get", "GET"): 0.5}, ratios)

    def test_cache_hit_comparison_chart_groups_by_missing_parameter(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            report = (
                root
                / "comparison-benchmarks-net11.0"
                / "results"
                / "Respire.ComparisonBenchmarks.ClientCacheComparisonBenchmarks-report-github.md"
            )
            report.parent.mkdir(parents=True)
            report.write_text(
                "| Method | Missing | Mean | Ratio |\n"
                "|---|---|---:|---:|\n"
                "| **StackExchange_Get_ClientCacheHit** | **False** | **300 ns** | **1.00** |\n"
                "| Respire_Get_ClientCacheHit | False | 100 ns | 0.33 |\n"
                "| | | | |\n"
                "| **StackExchange_Get_ClientCacheHit** | **True** | **250 ns** | **1.00** |\n"
                "| Respire_Get_ClientCacheHit | True | 90 ns | 0.36 |",
                encoding="utf-8",
            )

            document = benchmark_docs.build_document(
                [report], root, "abc", "now", "https://example.test/run"
            )

        self.assertIn("Client-cache hit time, both clients — net11.0", document)
        self.assertIn('otherLabel="StackExchange.Redis cache hit"', document)
        self.assertIn(
            'data={[{"label":"GET hit","other":300.0,"respire":100.0},'
            '{"label":"GET missing hit","other":250.0,"respire":90.0}]}',
            document,
        )

    def test_multiple_runs_publish_median_ratio(self) -> None:
        run_means = {1: ("100 μs", "110 μs"), 2: ("100 μs", "95 μs"), 3: ("100 μs", "101 μs")}
        cpus = {1: "AMD EPYC 9V74", 2: "AMD EPYC 7763", 3: "AMD EPYC 7763"}
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            reports = []
            for run, (baseline, respire) in run_means.items():
                report = (
                    root
                    / f"comparison-benchmarks-net10.0-round-{run}"
                    / "results"
                    / "Respire.Benchmarks.CommonOperationsBenchmarks-report-github.md"
                )
                report.parent.mkdir(parents=True)
                report.write_text(
                    f"```\nBenchmarkDotNet v0.15.8, Linux\n{cpus[run]} 3.69GHz, 1 CPU\n```\n"
                    "| Method | Categories | Mean | Ratio |\n"
                    "|---|---|---:|---:|\n"
                    f"| StackExchange_Get | GET | {baseline} | 1.00 |\n"
                    f"| Respire_Get | GET | {respire} | 0.00 |",
                    encoding="utf-8",
                )
                reports.append(report)

            document = benchmark_docs.build_document(
                reports, root, "abc", "now", "https://example.test/run"
            )

        self.assertIn("## net10.0", document)
        self.assertNotIn("round", document)
        self.assertIn("Every benchmark ran 3 times", document)
        # Run 3 holds the median ratio (1.01), so the chart uses its real pair.
        self.assertIn('"other":100000.0,"respire":101000.0', document)
        self.assertIn('description="Run 3. Mean time. Shorter bars are faster."', document)
        self.assertIn("| Respire_Get | GET | 1.10 | 0.95 | 1.01 | **1.01** |", document)
        self.assertIn("- Run 1: AMD EPYC 9V74 3.69GHz", document)
        self.assertIn("#### Run 2", document)

    def test_multiple_runs_take_every_bar_from_one_run(self) -> None:
        # Run 1 ran on a slower machine. Per-bar medians would take GET from run 2 and
        # HGET from run 1 and mix absolute durations from two CPUs in one chart.
        run_rows = {
            1: [("GET", "200 ns", "100 ns"), ("HGET", "200 ns", "100 ns")],
            2: [("GET", "100 ns", "40 ns"), ("HGET", "100 ns", "60 ns")],
            3: [("GET", "100 ns", "60 ns"), ("HGET", "100 ns", "40 ns")],
        }
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            reports = []
            for run, rows in run_rows.items():
                report = (
                    root
                    / f"comparison-benchmarks-net11.0-round-{run}"
                    / "results"
                    / "Respire.Benchmarks.CommonOperationsBenchmarks-report-github.md"
                )
                report.parent.mkdir(parents=True)
                table = "".join(
                    f"| StackExchange_{category} | {category} | {baseline} | 1.00 |\n"
                    f"| Respire_{category} | {category} | {respire} | 0.00 |\n"
                    for category, baseline, respire in rows
                )
                report.write_text(
                    "| Method | Categories | Mean | Ratio |\n|---|---|---:|---:|\n" + table,
                    encoding="utf-8",
                )
                reports.append(report)

            document = benchmark_docs.build_document(
                reports, root, "abc", "now", "https://example.test/run"
            )

        # Median ratios are 0.5 for both labels. Run 1 matches them exactly, so both bars
        # come from run 1 rather than GET from run 2 and HGET from run 3.
        self.assertIn(
            'data={[{"label":"GET","other":200.0,"respire":100.0},'
            '{"label":"HGET","other":200.0,"respire":100.0}]}',
            document,
        )
        self.assertIn('description="Run 1. Mean time. Shorter bars are faster."', document)
        self.assertIn("Each chart shows a single run", document)

    def test_parses_round_before_version_suffix(self) -> None:
        root = Path("results")
        report = root / "comparison-benchmarks-net10.0-round-2-seredis-3.4.5" / "r-report-github.md"

        self.assertEqual("net10.0", benchmark_docs._framework_for(report, root))
        self.assertEqual(2, benchmark_docs._round_for(report, root))

    def test_rejects_missing_reports(self) -> None:
        with self.assertRaisesRegex(ValueError, "No BenchmarkDotNet reports"):
            benchmark_docs.build_document([], Path("results"), "abc", "now", "run")


REPOSITORY_ROOT = Path(__file__).resolve().parents[2]
CACHE_REPORT = "Respire.Benchmarks.ClientSideCachingBenchmarks-report-github.md"


def write_cache_report(
    root: Path, artifact: str, hit: str, server: str, other: str, cpu: str = "AMD Ryzen 9 7950X3D 4.19GHz"
) -> Path:
    report = root / artifact / "results" / CACHE_REPORT
    report.parent.mkdir(parents=True)
    report.write_text(
        REPORT_HEADER.format(cpu=cpu)
        + "| Method | Categories | Mean | Ratio |\n"
        "|---|---|---:|---:|\n"
        f"| StackExchange_Get_ServerRead | GET hot | {other} | 1.00 |\n"
        f"| Respire_Get_ServerRead | GET hot | {server} | 0.90 |\n"
        f"| Respire_Get_ClientCacheHit | GET hot | {hit} | 0.001 |\n"
        "| StackExchange_HGet_ServerRead | HGET hot | 90 μs | 1.00 |\n"
        "| Respire_HGet_ServerRead | HGET hot | 80 μs | 0.89 |\n"
        "| Respire_HGet_ClientCacheHit | HGET hot | 300 ns | 0.003 |",
        encoding="utf-8",
    )
    return report


REPORT_HEADER = """```
BenchmarkDotNet v0.16.0, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
{cpu}, 1 CPU, 8 logical and 4 physical cores
```
"""
COMPARISON_ROWS = (
    # Category, StackExchange.Redis mean and allocation, Respire mean and allocation
    ("EXISTS", "20.0 μs", "112 B", "18.0 μs", "-"),
    ("GET", "20.0 μs", "320 B", "17.0 μs", "176 B"),
    ("GET x100 sequential", "20.12 μs", "1,209 B", "18.24 μs", "49 B"),
    ("GET x200 auto-pipelined", "980.0 ns", "469 B", "704.2 ns", "49 B"),
    ("GET x50 concurrent", "1,680.0 ns", "307 B", "1,280.0 ns", "50 B"),
    ("PING", "20.0 μs", "136 B", "18.6 μs", "-"),
    ("SET 13B", "20.0 μs", "112 B", "18.0 μs", "-"),
    ("SET 1KB", "20.0 μs", "112 B", "18.0 μs", "-"),
    ("SET x100 sequential", "20.3 μs", "113 B", "18.9 μs", "1 B"),
)


def write_comparison_reports(artifact: Path, rows=COMPARISON_ROWS, cpu: str = "AMD Ryzen 9 7950X3D 4.19GHz") -> list[Path]:
    """Every report of one run except the client cache ones, and the rig file next to them."""
    results = artifact / "results"
    results.mkdir(parents=True, exist_ok=True)
    header = REPORT_HEADER.format(cpu=cpu)
    common = results / "Respire.Benchmarks.CommonOperationsBenchmarks-report-github.md"
    common.write_text(
        header
        + "| Method | Categories | Mean | Allocated |\n|---|---|---:|---:|\n"
        + "".join(
            f"| StackExchange_Op | {category} | {other} | {other_bytes} |\n"
            f"| Respire_Op | {category} | {respire} | {respire_bytes} |\n"
            f"| StackExchange_Op_ValueTaskApi | {category} | 1 ns | 1 B |\n"
            for category, other, other_bytes, respire, respire_bytes in rows
        ),
        encoding="utf-8",
    )
    pub_sub = results / "Respire.Benchmarks.PubSubComparisonBenchmarks-report-github.md"
    pub_sub.write_text(
        header
        + "| Method | Mean | Allocated |\n|---|---:|---:|\n"
        "| StackExchange_PublishAndConsume | 30.8 μs | 606 B |\n"
        "| Respire_PublishAndConsume | 26.5 μs | 336 B |\n",
        encoding="utf-8",
    )
    (artifact / "rig.txt").write_text(
        "Requested StackExchange.Redis: default\n"
        "Resolved StackExchange.Redis: 4.0.0-rc1\n"
        "Redis image: example.test/redis:8.12\n"
        "Redis server v=8.12.2 sha=00000000:1 malloc=jemalloc-5.3.0 bits=64\n",
        encoding="utf-8",
    )
    return [common, pub_sub]


class BenchmarkHeadlineTests(unittest.TestCase):
    def comparison_headlines(self, **options) -> dict:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            artifact = "comparison-benchmarks-net11.0"
            cache = write_cache_report(root, artifact, "100 ns", "20 μs", "21 μs")
            reports = [cache, *write_comparison_reports(root / artifact, **options)]
            return benchmark_docs.build_headlines(reports, root, "abc", "now")

    def test_reads_every_performance_page_figure(self) -> None:
        headlines = self.comparison_headlines()

        self.assertEqual(
            {
                "environment": {
                    "stackExchangeRedis": "4.0.0-rc1",
                    "redis": "8.12.2",
                    "runner": "8 vCPUs (4 physical cores, AMD Ryzen 9 7950X3D)",
                },
                "pipelinedGet": {
                    "respire": "0.70 μs",
                    "respirePerSecond": "1,420,000",
                    "stackExchange": "0.98 μs",
                    "stackExchangePerSecond": "1,020,000",
                },
                "concurrentGet": {
                    "respire": "1.28 μs",
                    "respirePerSecond": "781,000",
                    "stackExchange": "1.68 μs",
                    "stackExchangePerSecond": "595,000",
                },
                "sequentialGet": {
                    "respire": "18.2 μs",
                    "stackExchange": "20.1 μs",
                    "respireAllocated": "49 B",
                    "stackExchangeAllocated": "1,209 B",
                },
                "sequentialSet": {
                    "respire": "18.9 μs",
                    "stackExchange": "20.3 μs",
                    "respireAllocated": "1 B",
                    "stackExchangeAllocated": "113 B",
                },
                "sequential": {"operations": 7, "difference": "7–15% less time"},
                "zeroAllocation": {
                    "commands": "EXISTS, PING and SET",
                    "stackExchangeAllocated": "112–136 B",
                },
                "pubSub": {
                    "respire": "26.5 μs",
                    "stackExchange": "30.8 μs",
                    "respireAllocated": "336 B",
                    "stackExchangeAllocated": "606 B",
                },
            },
            {
                key: value
                for key, value in headlines.items()
                if key not in {"framework", "runtime", "commit", "generatedAt", "cacheGet"}
            },
        )

    def test_command_is_allocation_free_only_when_every_variant_is(self) -> None:
        rows = [
            (category, other, other_bytes, respire, "24 B" if category == "SET 1KB" else respire_bytes)
            for category, other, other_bytes, respire, respire_bytes in COMPARISON_ROWS
        ]

        self.assertEqual("EXISTS and PING", self.comparison_headlines(rows=rows)["zeroAllocation"]["commands"])

    def test_describes_time_differences_in_either_direction(self) -> None:
        cases = {
            "7–14% less time": [0.93, 0.86, 0.9],
            "10% less time": [0.9, 0.9],
            "between 12% less and 3% more time": [0.88, 1.03],
            "0–5% less time": [0.95, 1.0],
            "2–4% more time": [1.04, 1.02],
        }
        for expected, ratios in cases.items():
            with self.subTest(expected):
                self.assertEqual(expected, benchmark_docs.format_time_difference(ratios))

    def test_reads_cpu_names_without_clock_speeds(self) -> None:
        cases = {
            "AMD EPYC 9V74 3.69GHz": "AMD EPYC 9V74",
            "Intel Xeon Platinum 8370C CPU 2.80GHz (Max: 3.39GHz)": "Intel Xeon Platinum 8370C",
            "Neoverse-N2": "Neoverse-N2",
        }
        for cpu, expected in cases.items():
            with self.subTest(cpu):
                self.assertEqual(
                    f"8 vCPUs (4 physical cores, {expected})",
                    benchmark_docs._runner(REPORT_HEADER.format(cpu=cpu)),
                )

    def test_rejects_results_without_a_quoted_figure(self) -> None:
        for category in ("GET x200 auto-pipelined", "SET x100 sequential"):
            with self.subTest(category), self.assertRaisesRegex(ValueError, f"No '{category}' result"):
                self.comparison_headlines(rows=[row for row in COMPARISON_ROWS if row[0] != category])

    def test_rejects_failed_benchmarks(self) -> None:
        # Category, StackExchange.Redis mean and allocation, Respire mean and allocation
        cases = {
            "Respire_Op": ("SET 10KB", "20.0 μs", "112 B", "NA", "NA"),
            "StackExchange_Op": ("SET 10KB", "NA", "NA", "18.0 μs", "-"),
        }
        for method, failed in cases.items():
            with self.subTest(method), self.assertRaisesRegex(
                ValueError, f"^{method} has no time or allocation result in CommonOperationsBenchmarks"
            ):
                self.comparison_headlines(rows=[*COMPARISON_ROWS, failed])

    def test_rejects_a_category_with_one_client(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            report = Path(directory) / "Respire.Benchmarks.CommonOperationsBenchmarks-report-github.md"
            report.write_text(
                "| Method | Categories | Mean | Allocated |\n|---|---|---:|---:|\n"
                "| StackExchange_Set_10KB | SET 10KB | 20.0 μs | 112 B |\n",
                encoding="utf-8",
            )

            with self.assertRaisesRegex(ValueError, "Only one client has a 'SET 10KB' result"):
                benchmark_docs._measurements(report)

    def test_performance_page_quotes_only_generated_figures(self) -> None:
        headlines = json.loads(
            (REPOSITORY_ROOT / "website/src/data/benchmark-headlines.json").read_text(encoding="utf-8")
        )
        page = (REPOSITORY_ROOT / "website/docs/performance.md").read_text(encoding="utf-8")
        section = page.split("## Results against StackExchange.Redis")[1].split("\n## ")[0]

        references = re.findall(r"\{benchmarks\.([\w.]+)\}", section)
        self.assertTrue(references)
        for reference in references:
            with self.subTest(reference):
                value = headlines
                for key in reference.split("."):
                    value = value[key]
                self.assertIsInstance(value, (str, int))

        prose = re.sub(r"\{benchmarks\.[\w.]+\}", "", section)
        self.assertEqual([], re.findall(r"\d[\d.,]*\s*(?:ns|μs|ms|B|%|vCPUs?)(?!\w)|\b\d+\.\d+", prose))

    def test_formats_durations_for_prose(self) -> None:
        self.assertEqual("93 ns", benchmark_docs.format_duration(92.86))
        self.assertEqual("62.1 μs", benchmark_docs.format_duration(62_089.61))
        self.assertEqual("1.5 ms", benchmark_docs.format_duration(1_500_000))

    def test_rounds_speedups_to_two_significant_figures(self) -> None:
        self.assertEqual("670", benchmark_docs.format_speedup(668.6))
        self.assertEqual("1,200", benchmark_docs.format_speedup(1_234))
        self.assertEqual("95", benchmark_docs.format_speedup(95.4))
        self.assertEqual("9.5", benchmark_docs.format_speedup(9.46))

    def test_takes_get_figures_from_the_latest_framework(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            reports = [
                write_cache_report(root, "comparison-benchmarks-net10.0", "500 ns", "100 μs", "110 μs"),
                write_cache_report(root, "comparison-benchmarks-net11.0", "92.86 ns", "62,089.61 ns", "68.14247 μs"),
                *write_comparison_reports(root / "comparison-benchmarks-net11.0"),
            ]

            headlines = benchmark_docs.build_headlines(reports, root, "0123456789abcdef", "now")

        self.assertEqual("net11.0", headlines["framework"])
        self.assertEqual(".NET 11", headlines["runtime"])
        self.assertEqual("0123456789ab", headlines["commit"])
        cache = headlines["cacheGet"]
        self.assertEqual(92.86, cache["hitNs"])
        self.assertEqual("93 ns", cache["hit"])
        self.assertEqual("62.1 μs", cache["server"])
        self.assertEqual("68.1 μs", cache["stackExchange"])
        self.assertEqual("670", cache["speedup"])

    def test_takes_every_figure_from_the_chart_run(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            reports = [
                write_cache_report(root, "comparison-benchmarks-net11.0-round-1", "100 ns", "50 μs", "60 μs"),
                write_cache_report(root, "comparison-benchmarks-net11.0-round-2", "200 ns", "70 μs", "100 μs"),
                write_cache_report(root, "comparison-benchmarks-net11.0-round-3", "150 ns", "65 μs", "80 μs", "AMD EPYC 7763 2.45GHz"),
            ]
            # The operation chart uses run 1, which ran on another machine than cache run 3.
            for run, cpu in ((1, "AMD EPYC 9V74 3.69GHz"), (2, "AMD EPYC 7763 2.45GHz"), (3, "AMD EPYC 7763 2.45GHz")):
                reports.extend(write_comparison_reports(root / f"comparison-benchmarks-net11.0-round-{run}", cpu=cpu))

            headlines = benchmark_docs.build_headlines(reports, root, "abc", "now")
            document = benchmark_docs.build_document(reports, root, "abc", "now", "run")

        cache = headlines["cacheGet"]
        self.assertIn("Run 3.", document)
        self.assertEqual((150.0, 65_000.0, 80_000.0), (cache["hitNs"], cache["serverNs"], cache["stackExchangeNs"]))
        self.assertEqual(
            "8 vCPUs (4 physical cores, AMD EPYC 9V74) or 8 vCPUs (4 physical cores, AMD EPYC 7763)",
            headlines["environment"]["runner"],
        )

    def test_rejects_results_without_a_cache_get(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            report = root / "comparison-benchmarks-net11.0" / "Respire.Benchmarks.Other-report-github.md"
            report.parent.mkdir(parents=True)
            report.write_text("| Method | Mean |\n|---|---:|\n| Get | 1 ns |", encoding="utf-8")

            with self.assertRaisesRegex(ValueError, "No client-side caching results"):
                benchmark_docs.build_headlines([report], root, "abc", "now")

    def test_replaces_readme_marker_values(self) -> None:
        text = "A hit took **<!-- benchmark:cache-get-hit -->1 ns<!-- /benchmark -->**, roughly <!-- benchmark:cache-get-speedup -->2<!-- /benchmark --> times faster."

        updated = benchmark_docs.apply_readme_values(text, {"cache-get-hit": "93 ns", "cache-get-speedup": "670"})

        self.assertEqual(
            "A hit took **<!-- benchmark:cache-get-hit -->93 ns<!-- /benchmark -->**, roughly <!-- benchmark:cache-get-speedup -->670<!-- /benchmark --> times faster.",
            updated,
        )

    def test_rejects_unknown_or_missing_readme_markers(self) -> None:
        with self.assertRaisesRegex(ValueError, "Unknown benchmark marker 'other'"):
            benchmark_docs.apply_readme_values("<!-- benchmark:other -->1<!-- /benchmark -->", {})
        with self.assertRaisesRegex(ValueError, "no benchmark markers"):
            benchmark_docs.apply_readme_values("No markers here.", {})

    def test_checked_in_readme_matches_checked_in_headlines(self) -> None:
        headlines = json.loads(
            (REPOSITORY_ROOT / "website/src/data/benchmark-headlines.json").read_text(encoding="utf-8")
        )
        readme = (REPOSITORY_ROOT / "README.md").read_text(encoding="utf-8")

        self.assertEqual(readme, benchmark_docs.apply_readme_values(readme, benchmark_docs.readme_values(headlines)))


def stress_result(scenario: str, client: str, started: str, **overrides) -> dict:
    result = {
        "Scenario": scenario,
        "ScenarioDescription": f"{scenario} description",
        "Client": client,
        "Protocol": "RESP3",
        "DurationSeconds": 60,
        "WarmupSeconds": 10,
        "Concurrency": 50,
        "ValueSizeBytes": 1024,
        "StartedAtUtc": started,
        "OperationsPerSecondSamples": [100.4, 200.6],
        "Latency": {"P50Ms": 0.065535, "P99Ms": 0.266239, "P999Ms": 1.5},
        "OperationsPerSecond": 649761.94,
        "CpuMicrosecondsPerOperation": 5.3796,
        "AllocatedBytesPerOperation": 2312.01,
        "Failed": False,
        "Status": "OK",
    }
    return {**result, **overrides}


STRESS_ENVIRONMENT = {
    "Runtime": ".NET 11.0.1",
    "OperatingSystem": "Ubuntu 24.04.5 LTS",
    "CpuModel": "Test CPU",
    "ProcessorCount": 6,
    "RedisVersion": "8.12.2",
    "StackExchangeRedisVersion": "3.5.0",
}


class StressDocsTests(unittest.TestCase):
    def build(self, results: list[dict]) -> dict:
        return stress_docs.build_data(results, STRESS_ENVIRONMENT, "0123456789abcdef", "now")

    def test_pairs_clients_and_keeps_run_order(self) -> None:
        data = self.build(
            [
                stress_result("hash", "Respire", "2026-01-01T00:03:00Z"),
                stress_result("hash", "StackExchange.Redis", "2026-01-01T00:04:00Z"),
                stress_result("ping", "Respire", "2026-01-01T00:02:00Z"),
                stress_result("ping", "StackExchange.Redis", "2026-01-01T00:01:00Z", OperationsPerSecond=10.0),
            ]
        )

        self.assertEqual("0123456789ab", data["commit"])
        self.assertEqual(["PING", "HSET+HGET"], [item["label"] for item in data["scenarios"]])
        self.assertEqual(10, data["scenarios"][0]["other"]["opsPerSecond"])
        self.assertEqual(
            {
                "opsPerSecond": 649762,
                "p50Ns": 65535,
                "p99Ns": 266239,
                "p999Ns": 1500000,
                "cpuNs": 5380,
                "allocatedBytes": 2312,
                "samples": [100, 201],
            },
            data["scenarios"][0]["respire"],
        )

    def test_rejects_results_that_cannot_be_compared(self) -> None:
        respire = stress_result("get", "Respire", "1")
        other = stress_result("get", "StackExchange.Redis", "2")
        cases = {
            "No stress results": [],
            "no result for StackExchange.Redis": [respire],
            "Duplicate result": [respire, respire, other],
            "Unknown client": [{**respire, "Client": "Other"}],
            "get/Respire failed": [{**respire, "Failed": True, "Status": "FAILED"}, other],
            "disagree on Concurrency": [respire, {**other, "Concurrency": 10}],
            "get/Respire has no throughput samples": [{**respire, "OperationsPerSecondSamples": []}, other],
            "get/StackExchange.Redis has no throughput samples": [
                respire,
                {**other, "OperationsPerSecond": 0, "CpuMicrosecondsPerOperation": None},
            ],
            "zero baseline for allocatedBytes": [respire, {**other, "AllocatedBytesPerOperation": 0}],
        }
        for message, results in cases.items():
            with self.subTest(message), self.assertRaisesRegex(ValueError, message):
                self.build(results)

    def test_accepts_an_unknown_redis_version_and_zero_respire_allocation(self) -> None:
        data = stress_docs.build_data(
            [
                stress_result("get", "Respire", "1", AllocatedBytesPerOperation=0),
                stress_result("get", "StackExchange.Redis", "2"),
            ],
            {**STRESS_ENVIRONMENT, "RedisVersion": None},
            "abc",
            "now",
        )

        self.assertEqual("unknown version", data["environment"]["redis"])
        self.assertEqual(0, data["scenarios"][0]["respire"]["allocatedBytes"])

    def test_averages_long_runs_down_to_a_fixed_number_of_samples(self) -> None:
        self.assertEqual([1, 5], stress_docs._downsample([0, 2, 4, 6], limit=2))
        self.assertEqual(60, len(stress_docs._downsample([1.0] * 601)))
        self.assertEqual([], stress_docs._downsample([]))

    def test_loads_one_run_and_renders_valid_json(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            run = Path(directory) / "stress-results-net11.0"
            run.mkdir()
            (run / "run-environment.json").write_text(json.dumps(STRESS_ENVIRONMENT), encoding="utf-8")
            for index, client in enumerate(stress_docs.CLIENTS):
                (run / f"get-{index}.json").write_text(
                    json.dumps(stress_result("get", client, str(index))), encoding="utf-8"
                )

            data = self.build(stress_docs.load_results(Path(directory))[0])

        self.assertEqual(data, json.loads(stress_docs.render(data)))
        self.assertIn('"samples": [100, 201]', stress_docs.render(data))

    def test_rejects_a_missing_run(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(ValueError, "Expected one run-environment.json"):
                stress_docs.load_results(Path(directory))


if __name__ == "__main__":
    unittest.main()

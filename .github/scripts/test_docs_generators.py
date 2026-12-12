import json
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

        self.assertIn("has no built-in server-assisted client cache", document)
        self.assertIn('respireLabel="Respire cache hit"', document)
        self.assertIn('"respireServer":145000.0', document)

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


def write_cache_report(root: Path, artifact: str, hit: str, server: str, other: str) -> Path:
    report = root / artifact / "results" / CACHE_REPORT
    report.parent.mkdir(parents=True)
    report.write_text(
        "| Method | Categories | Mean | Ratio |\n"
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


class BenchmarkHeadlineTests(unittest.TestCase):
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
                write_cache_report(root, "comparison-benchmarks-net11.0-round-3", "150 ns", "65 μs", "80 μs"),
            ]

            headlines = benchmark_docs.build_headlines(reports, root, "abc", "now")
            document = benchmark_docs.build_document(reports, root, "abc", "now", "run")

        cache = headlines["cacheGet"]
        self.assertIn("Run 3.", document)
        self.assertEqual((150.0, 65_000.0, 80_000.0), (cache["hitNs"], cache["serverNs"], cache["stackExchangeNs"]))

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


class StressDocsTests(unittest.TestCase):
    def test_replaces_report_title_with_docs_frontmatter(self) -> None:
        document = stress_docs.build_document(
            "# Raw stress title\n\n## Throughput\n\n| Scenario | Ops/s |",
            "fedcba9876543210",
            "2026-08-08 12:00 UTC",
            "https://example.test/run",
        )

        self.assertIn("title: Stress tests", document)
        self.assertIn("# Stress tests", document)
        self.assertNotIn("# Raw stress title", document)
        self.assertIn("## Throughput", document)

    def test_adds_throughput_chart(self) -> None:
        document = stress_docs.build_document(
            "# Raw stress title\n\n"
            "## Throughput\n\n"
            "| Scenario | StackExchange.Redis ops/s | Respire ops/s | Respire / StackExchange |\n"
            "|---|---:|---:|---:|\n"
            "| get | 100,000 | 150,000 | 1.50x |",
            "abc",
            "now",
            "https://example.test/run",
        )

        self.assertIn("import ComparisonBarChart", document)
        self.assertIn('"other":100000', document)
        self.assertIn('"respire":150000', document)

    def test_rejects_empty_report(self) -> None:
        with self.assertRaisesRegex(ValueError, "Stress report is empty"):
            stress_docs.build_document("", "abc", "now", "run")


if __name__ == "__main__":
    unittest.main()

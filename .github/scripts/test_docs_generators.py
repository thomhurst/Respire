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

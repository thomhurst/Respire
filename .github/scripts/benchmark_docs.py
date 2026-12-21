#!/usr/bin/env python3
"""Generate the published benchmark page from BenchmarkDotNet artifacts."""

from __future__ import annotations

import argparse
from collections import defaultdict
import json
import math
from pathlib import Path
import re
from typing import NamedTuple


ARTIFACT_PREFIX = "comparison-benchmarks-"
REPORT_SUFFIX = "-report-github.md"
CHART_IMPORT = "import ComparisonBarChart from '@site/src/components/ComparisonBarChart';"
CACHE_COMPARISON_NOTE = (
    "StackExchange.Redis values here are ordinary server reads, with its client cache off. "
    "Respire server reads are included for a like-for-like uncached comparison."
)
CACHE_HIT_COMPARISON_NOTE = (
    "Both clients' client-side caches enabled, with RESP3 broadcast tracking: a repeated GET "
    "answered from local memory on each client."
)
CACHE_HIT_LABELS = {"False": "GET hit", "True": "GET missing hit"}
NON_BASELINE_SUFFIXES = ("_ValueTaskApi",)
COMMON_OPERATION_CATEGORIES = {
    "GET",
    "GET x200 auto-pipelined",
    "GET x200 batch",
    "GET x50 concurrent",
    "HGET",
    "HSET",
    "LPUSH+LPOP",
    "SET 1KB",
}
CONCURRENT_CATEGORIES = {"GET x200 auto-pipelined", "GET x200 batch", "GET x50 concurrent"}
ALLOCATION_MULTIPLIERS = {"B": 1, "KB": 1_024, "MB": 1_024 * 1_024}
RIG_FILE = "rig.txt"
DURATION_MULTIPLIERS_NS = {
    "ns": 1,
    "μs": 1_000,
    "us": 1_000,
    "ms": 1_000_000,
    "s": 1_000_000_000,
}


class Measurement(NamedTuple):
    """One benchmark's mean time and allocation per operation for each client."""

    respire_ns: float
    respire_bytes: int
    other_ns: float
    other_bytes: int


ARTIFACT_PATTERN = re.compile(r"^(?P<framework>.+?)(?:-round-(?P<round>\d+))?(?:-seredis-.+)?$")


def _artifact_suffix(report: Path, results_dir: Path) -> str | None:
    for part in report.relative_to(results_dir).parts:
        if part.startswith(ARTIFACT_PREFIX):
            return part.removeprefix(ARTIFACT_PREFIX)
    return None


def _round_for(report: Path, results_dir: Path) -> int:
    suffix = _artifact_suffix(report, results_dir)
    match = ARTIFACT_PATTERN.match(suffix) if suffix else None
    return int(match.group("round")) if match and match.group("round") else 1


def _framework_for(report: Path, results_dir: Path) -> str:
    suffix = _artifact_suffix(report, results_dir)
    if suffix:
        match = ARTIFACT_PATTERN.match(suffix)
        return match.group("framework") if match else suffix
    # download-artifact extracts a lone matching artifact without its folder, so fall back
    # to the runtime BenchmarkDotNet records in the report header.
    runtime = re.search(r"\.NET (\d+\.\d+)", report.read_text(encoding="utf-8"))
    if runtime:
        return f"net{runtime.group(1)}"
    return "unknown framework"


def _report_name(report: Path) -> str:
    name = report.name.removesuffix(REPORT_SUFFIX)
    return name.rsplit(".", maxsplit=1)[-1]


def _cell_text(cell: str) -> str:
    """A table cell's text without the bold markers BenchmarkDotNet puts on the first row of
    each parameter group, for example `**StackExchange_Get_ClientCacheHit**`."""
    text = cell.strip()
    if len(text) > 4 and text.startswith("**") and text.endswith("**"):
        return text[2:-2].strip()
    return text


def _table_rows(markdown: str) -> list[dict[str, str]]:
    lines = markdown.splitlines()
    for index, line in enumerate(lines):
        if not line.strip().startswith("| Method"):
            continue

        headers = [cell.strip() for cell in line.strip().strip("|").split("|")]
        rows: list[dict[str, str]] = []
        for row_line in lines[index + 2 :]:
            if not row_line.strip().startswith("|"):
                break
            cells = [_cell_text(cell) for cell in row_line.strip().strip("|").split("|")]
            if len(cells) == len(headers) and any(cells):
                rows.append(dict(zip(headers, cells)))
        return rows

    return []


def _duration_ns(value: str) -> float | None:
    try:
        number, unit = value.replace(",", "").split()
        return float(number) * DURATION_MULTIPLIERS_NS[unit]
    except (KeyError, ValueError):
        return None


def _group_key(row: dict[str, str]) -> str:
    """The comparison group of a row: its category, or its parameter when it has none."""
    return row.get("Categories") or row.get("Missing", "")


def _is_baseline(method: str) -> bool:
    """Whether a method is the StackExchange.Redis baseline of its group.

    Some groups also measure a StackExchange.Redis API variant (the 4.0 ValueTask API) that
    BenchmarkDotNet compares with the baseline but that is not the baseline itself.
    """
    return method.startswith("StackExchange_") and not method.endswith(NON_BASELINE_SUFFIXES)


def _baselines(rows: list[dict[str, str]]) -> dict[str, float]:
    """The mean of each group's StackExchange.Redis baseline, keyed by group."""
    baselines: dict[str, float] = {}
    for row in rows:
        duration = _duration_ns(row.get("Mean", ""))
        if duration is not None and _is_baseline(row.get("Method", "")):
            baselines.setdefault(_group_key(row), duration)
    return baselines


def _chart_rows(report_name: str, report: str) -> list[dict[str, str | float]]:
    rows = _table_rows(report)
    baselines = _baselines(rows)
    respire_server_reads: dict[str, float] = {}
    for row in rows:
        method = row.get("Method", "")
        duration = _duration_ns(row.get("Mean", ""))
        if duration is None:
            continue
        if method.startswith("Respire_") and method.endswith("_ServerRead"):
            respire_server_reads[_group_key(row)] = duration

    chart_rows: list[dict[str, str | float]] = []
    for row in rows:
        method = row.get("Method", "")
        category = _group_key(row)
        mean = _duration_ns(row.get("Mean", ""))
        baseline = baselines.get(category)
        if not method.startswith("Respire_") or mean is None or baseline is None:
            continue

        respire_server: float | None = None
        if report_name == "ClientSideCachingBenchmarks":
            if not method.endswith("_ClientCacheHit"):
                continue
            respire_server = respire_server_reads.get(category)
            if respire_server is None:
                continue
            label = category
        elif report_name == "CommonOperationsBenchmarks":
            if category not in COMMON_OPERATION_CATEGORIES:
                continue
            label = category
        elif report_name == "ClientCacheComparisonBenchmarks":
            if category not in CACHE_HIT_LABELS:
                continue
            label = CACHE_HIT_LABELS[category]
        else:
            continue

        chart_row: dict[str, str | float] = {
            "label": label,
            "other": baseline,
            "respire": mean,
        }
        if respire_server is not None:
            chart_row["respireServer"] = respire_server
        chart_rows.append(chart_row)
    return chart_rows


def _framework_key(framework: str) -> tuple[int, ...]:
    versions = re.findall(r"\d+", framework)
    return tuple(int(version) for version in versions)


def _median_index(values: list[float]) -> int:
    """Index of the median value; the lower middle value when the count is even."""
    order = sorted(range(len(values)), key=lambda index: values[index])
    return order[(len(order) - 1) // 2]


def _representative_chart_rows(
    report_name: str, runs: list[tuple[int, Path]]
) -> tuple[int, list[dict[str, str | float]]] | None:
    """The run number and chart rows of the run closest to the cross-run median ratios.

    Every bar of a chart comes from that one run. Runs execute on different machines, so
    mixing absolute durations from several runs would compare bars measured on different
    CPUs. The chosen run covers the most labels, then has the smallest total log distance
    between its Respire / StackExchange.Redis ratios and each label's median ratio across
    runs. Ties go to the earliest run.
    """
    per_run = [
        (
            run,
            {row["label"]: row for row in _chart_rows(report_name, path.read_text(encoding="utf-8"))},
        )
        for run, path in runs
    ]
    per_run = [(run, rows) for run, rows in per_run if rows]
    if not per_run:
        return None

    def ratio(row: dict[str, str | float]) -> float:
        return float(row["respire"]) / float(row["other"])

    labels = list(dict.fromkeys(label for _, rows in per_run for label in rows))
    median_ratios: dict[str, float] = {}
    for label in labels:
        ratios = [ratio(rows[label]) for _, rows in per_run if label in rows]
        median_ratios[label] = ratios[_median_index(ratios)]

    def distance(rows: dict[str, dict[str, str | float]]) -> float:
        return sum(abs(math.log(ratio(row) / median_ratios[label])) for label, row in rows.items())

    run, rows = min(per_run, key=lambda item: (-len(item[1]), distance(item[1]), item[0]))
    return run, [rows[label] for label in labels if label in rows]


def _runner_cpu(report: str) -> str | None:
    match = re.search(r"^(?:AMD|Intel|Apple|Ampere|ARM|Neoverse)[^\n,]*", report, re.MULTILINE)
    return match.group(0).strip() if match else None


def _ratios(report: str) -> dict[tuple[str, str], float]:
    rows = _table_rows(report)
    baselines = _baselines(rows)

    ratios: dict[tuple[str, str], float] = {}
    for row in rows:
        method = row.get("Method", "")
        category = _group_key(row)
        mean = _duration_ns(row.get("Mean", ""))
        baseline = baselines.get(category)
        if method.startswith("Respire_") and mean is not None and baseline:
            ratios[(method, category)] = mean / baseline
    return ratios


def _ratio_summary(report_name: str, runs: list[tuple[int, Path]]) -> list[str]:
    per_run = [_ratios(path.read_text(encoding="utf-8")) for _, path in runs]
    keys = list(dict.fromkeys(key for ratios in per_run for key in ratios))
    if not keys:
        return []

    has_categories = any(category for _, category in keys)
    run_headers = [f"Run {run}" for run, _ in runs]
    header = ["Method", *(["Categories"] if has_categories else []), *run_headers, "Median"]
    alignment = ["---"] * (2 if has_categories else 1) + ["---:"] * (len(run_headers) + 1)
    lines = [
        f"### {report_name}",
        "",
        "| " + " | ".join(header) + " |",
        "|" + "|".join(alignment) + "|",
    ]
    for method, category in keys:
        values = [ratios.get((method, category)) for ratios in per_run]
        present = [value for value in values if value is not None]
        median = present[_median_index(present)]
        cells = [method, *([category] if has_categories else [])]
        cells.extend("-" if value is None else f"{value:.2f}" for value in values)
        cells.append(f"**{median:.2f}**")
        lines.append("| " + " | ".join(cells) + " |")
    lines.append("")
    return lines


def _summary_charts(framework: str, by_report: dict[str, list[tuple[int, Path]]]) -> list[str]:
    charts = ["## Visual comparison", ""]
    multiple_runs = any(len(runs) > 1 for runs in by_report.values())
    if multiple_runs:
        charts.extend(
            [
                (
                    "Each chart shows a single run, so all of its bars were measured on one machine. "
                    "It uses the run whose Respire / StackExchange.Redis ratios are closest to the "
                    "median ratios of all runs."
                ),
                "",
            ]
        )
    for report_name in sorted(by_report):
        representative = _representative_chart_rows(report_name, by_report[report_name])
        if representative is None:
            continue

        run, rows = representative

        if report_name == "ClientSideCachingBenchmarks":
            title = f"Client-cache hit time — {framework}"
            description = (
                "StackExchange.Redis and Respire server reads vs Respire client-cache hit. "
                "Shorter bars are faster."
            )
            charts.extend(
                [
                    CACHE_COMPARISON_NOTE,
                    "",
                ]
            )
        elif report_name == "ClientCacheComparisonBenchmarks":
            title = f"Client-cache hit time, both clients — {framework}"
            description = "StackExchange.Redis and Respire client-cache hits. Shorter bars are faster."
            charts.extend(
                [
                    CACHE_HIT_COMPARISON_NOTE,
                    "",
                ]
            )
        else:
            title = f"Selected operation time — {framework}"
            description = "Mean time. Shorter bars are faster."
        if multiple_runs:
            description = f"Run {run}. {description}"
        chart = [
            "<ComparisonBarChart",
            f"  title={json.dumps(title, ensure_ascii=False)}",
            f"  description={json.dumps(description)}",
            '  format="duration-ns"',
        ]
        if report_name == "ClientSideCachingBenchmarks":
            chart.append('  respireLabel="Respire cache hit"')
        elif report_name == "ClientCacheComparisonBenchmarks":
            chart.append('  otherLabel="StackExchange.Redis cache hit"')
            chart.append('  respireLabel="Respire cache hit"')
        chart.extend(
            [
                '  scale="group"',
                "  showRatio",
                f"  data={{{json.dumps(rows, ensure_ascii=False, separators=(',', ':'))}}}",
                "/>",
                "",
            ]
        )
        charts.extend(chart)
    return charts if len(charts) > 2 else []


def _group(reports: list[Path], results_dir: Path) -> dict[str, dict[str, list[tuple[int, Path]]]]:
    grouped: dict[str, dict[str, list[tuple[int, Path]]]] = defaultdict(lambda: defaultdict(list))
    for report in reports:
        framework = _framework_for(report, results_dir)
        grouped[framework][_report_name(report)].append((_round_for(report, results_dir), report))
    for by_report in grouped.values():
        for runs in by_report.values():
            runs.sort()
    return grouped


HEADLINE_CACHE_CATEGORY = "GET hot"
README_MARKER = re.compile(
    r"<!-- benchmark:(?P<key>[a-z-]+) -->(?P<value>.*?)<!-- /benchmark -->"
)


def format_duration(ns: float) -> str:
    """A duration for prose: whole nanoseconds below 1 μs, otherwise one decimal place."""
    if ns < 1_000:
        return f"{round(ns)} ns"
    if ns < 1_000_000:
        return f"{ns / 1_000:.1f} μs"
    return f"{ns / 1_000_000:.1f} ms"


def format_speedup(ratio: float) -> str:
    """A speedup rounded to two significant figures, such as 670 or 1,200."""
    if ratio <= 0:
        raise ValueError("A speedup must be positive.")
    digits = 1 - int(math.floor(math.log10(ratio)))
    rounded = round(ratio, digits)
    return f"{rounded:,.0f}" if rounded >= 10 else f"{rounded:g}"


def format_microseconds(ns: float) -> str:
    """A duration in μs, with two decimals below 10 μs so nearby per-operation times differ."""
    microseconds = ns / 1_000
    return f"{microseconds:.2f} μs" if microseconds < 10 else f"{microseconds:.1f} μs"


def format_throughput(ns_per_operation: float) -> str:
    """Operations per second rounded to three significant figures, such as 1,420,000."""
    per_second = 1_000_000_000 / ns_per_operation
    digits = 2 - int(math.floor(math.log10(per_second)))
    return f"{round(per_second, digits):,.0f}"


def format_time_difference(ratios: list[float]) -> str:
    """Respire's mean time relative to the baseline over several ratios, such as "7–14% less time"."""
    changes = sorted(round((ratio - 1) * 100) for ratio in ratios)
    lowest, highest = changes[0], changes[-1]
    if lowest < 0 < highest:
        return f"between {-lowest}% less and {highest}% more time"
    direction = "less" if lowest < 0 else "more"
    near, far = sorted((abs(lowest), abs(highest)))
    return f"{far}% {direction} time" if near == far else f"{near}–{far}% {direction} time"


def _allocated_bytes(value: str) -> int | None:
    """An Allocated cell in bytes. BenchmarkDotNet prints zero as a dash."""
    if value == "-":
        return 0
    match = re.fullmatch(r"([\d.,]+) (B|KB|MB)", value)
    if not match:
        return None
    return round(float(match.group(1).replace(",", "")) * ALLOCATION_MULTIPLIERS[match.group(2)])


def _join_words(words: list[str]) -> str:
    return words[0] if len(words) == 1 else f"{', '.join(words[:-1])} and {words[-1]}"


def _measurements(report: Path) -> dict[str, Measurement]:
    """Both clients' mean and allocation for each category.

    A failed benchmark has no figures. Leaving its category out would let the text claim more
    than was measured, for example that every SET size allocates nothing, so it is an error.
    """
    baselines: dict[str, tuple[float, int]] = {}
    respire: dict[str, tuple[float, int]] = {}
    for row in _table_rows(report.read_text(encoding="utf-8")):
        method = row.get("Method", "")
        mean = _duration_ns(row.get("Mean", ""))
        allocated = _allocated_bytes(row.get("Allocated", ""))
        is_baseline = _is_baseline(method)
        if not is_baseline and not method.startswith("Respire_"):
            continue
        if mean is None or allocated is None:
            raise ValueError(f"{method} has no time or allocation result in {_report_name(report)}.")
        (baselines if is_baseline else respire)[_group_key(row)] = (mean, allocated)

    unpaired = sorted(baselines.keys() ^ respire.keys())
    if unpaired:
        raise ValueError(f"Only one client has a '{unpaired[0]}' result in {_report_name(report)}.")
    return {
        category: Measurement(*respire[category], *baselines[category]) for category in baselines
    }


def _measurement(measurements: dict[str, Measurement], category: str, report_name: str) -> Measurement:
    if category not in measurements:
        raise ValueError(f"No '{category}' result for both clients in {report_name}.")
    return measurements[category]


def _runner(report: str) -> str:
    match = re.search(
        r"^(?P<cpu>(?:AMD|Intel|Apple|Ampere|ARM|Neoverse)[^\n,]*),"
        r".*?(?P<logical>\d+) logical and (?P<physical>\d+) physical cores?",
        report,
        re.MULTILINE,
    )
    if not match:
        raise ValueError("The benchmark report does not describe its CPU.")
    cpu = re.sub(r"(?: CPU)?(?: @)? \d+(?:\.\d+)?GHz.*", "", match.group("cpu"))
    return f"{match.group('logical')} vCPUs ({match.group('physical')} physical cores, {cpu})"


def _rig_value(rig: str, pattern: str, name: str) -> str:
    match = re.search(pattern, rig, re.MULTILINE)
    if not match:
        raise ValueError(f"{RIG_FILE} does not record the {name} version.")
    return match.group(1)


def _environment(report: Path, cache_report: Path) -> dict[str, str]:
    """Where the quoted runs were measured. Reports sit in results/, next to the rig file."""
    rig = (report.parent.parent / RIG_FILE).read_text(encoding="utf-8")
    # The client-cache chart can use a different run, and so a different machine.
    runners = dict.fromkeys(_runner(path.read_text(encoding="utf-8")) for path in (report, cache_report))
    return {
        "stackExchangeRedis": _rig_value(
            rig, r"^Resolved StackExchange\.Redis: (\S+)", "StackExchange.Redis"
        ),
        "redis": _rig_value(rig, r"^Redis server v=(\S+)", "Redis"),
        "runner": " or ".join(runners),
    }


def _per_operation(measurement: Measurement) -> dict[str, str]:
    return {
        "respire": format_microseconds(measurement.respire_ns),
        "respirePerSecond": format_throughput(measurement.respire_ns),
        "stackExchange": format_microseconds(measurement.other_ns),
        "stackExchangePerSecond": format_throughput(measurement.other_ns),
    }


def _latency_and_allocation(measurement: Measurement) -> dict[str, str]:
    return {
        "respire": format_microseconds(measurement.respire_ns),
        "stackExchange": format_microseconds(measurement.other_ns),
        "respireAllocated": f"{measurement.respire_bytes:,} B",
        "stackExchangeAllocated": f"{measurement.other_bytes:,} B",
    }


def _zero_allocation(measurements: dict[str, Measurement]) -> dict[str, str]:
    """The commands whose every single-command benchmark allocates nothing in Respire."""
    by_command: dict[str, list[Measurement]] = defaultdict(list)
    for category, measurement in measurements.items():
        # Looped benchmarks (GET x100 sequential) spread setup allocation over their operations.
        if not re.search(r" x\d+", category):
            by_command[category.split()[0]].append(measurement)

    zero = {
        command: group
        for command, group in by_command.items()
        if all(measurement.respire_bytes == 0 for measurement in group)
    }
    if not zero:
        raise ValueError("No command is allocation-free, so the text on the Performance page needs an edit.")

    others = [measurement.other_bytes for group in zero.values() for measurement in group]
    low, high = min(others), max(others)
    return {
        "commands": _join_words(sorted(zero)),
        "stackExchangeAllocated": f"{low:,} B" if low == high else f"{low:,}–{high:,} B",
    }


def _comparison_headlines(by_report: dict[str, list[tuple[int, Path]]], cache_run: int) -> dict:
    """The figures the Performance page quotes, all from the run the operation chart uses."""
    common_runs = by_report.get("CommonOperationsBenchmarks", [])
    representative = _representative_chart_rows("CommonOperationsBenchmarks", common_runs)
    if representative is None:
        raise ValueError("No common operation results.")

    run = representative[0]
    common_report = dict(common_runs)[run]
    pub_sub_report = dict(by_report.get("PubSubComparisonBenchmarks", [])).get(run)
    if pub_sub_report is None:
        raise ValueError(f"No pub/sub results for run {run}.")

    common = _measurements(common_report)
    sequential = [
        measurement.respire_ns / measurement.other_ns
        for category, measurement in common.items()
        if category not in CONCURRENT_CATEGORIES
    ]

    def operation(category: str) -> Measurement:
        return _measurement(common, category, "CommonOperationsBenchmarks")

    return {
        "environment": _environment(
            common_report, dict(by_report["ClientSideCachingBenchmarks"])[cache_run]
        ),
        "pipelinedGet": _per_operation(operation("GET x200 auto-pipelined")),
        "concurrentGet": _per_operation(operation("GET x50 concurrent")),
        "sequentialGet": _latency_and_allocation(operation("GET x100 sequential")),
        "sequentialSet": _latency_and_allocation(operation("SET x100 sequential")),
        "sequential": {
            "operations": len(sequential),
            "difference": format_time_difference(sequential),
        },
        "zeroAllocation": _zero_allocation(common),
        "pubSub": _latency_and_allocation(
            _measurement(_measurements(pub_sub_report), "", "PubSubComparisonBenchmarks")
        ),
    }


def build_headlines(reports: list[Path], results_dir: Path, commit: str, generated_at: str) -> dict:
    """The headline figures quoted in the README and on the site.

    Every figure comes from the run its published chart uses, so the prose and the charts
    always agree.
    """
    grouped = _group(reports, results_dir)
    if not grouped:
        raise ValueError(f"No BenchmarkDotNet reports found below {results_dir}")

    framework = max(grouped, key=_framework_key)
    runs = grouped[framework].get("ClientSideCachingBenchmarks")
    representative = _representative_chart_rows("ClientSideCachingBenchmarks", runs) if runs else None
    if representative is None:
        raise ValueError(f"No client-side caching results for {framework}.")

    cache_run, rows = representative
    row = next((row for row in rows if row["label"] == HEADLINE_CACHE_CATEGORY), None)
    if row is None:
        raise ValueError(f"No '{HEADLINE_CACHE_CATEGORY}' client-cache result for {framework}.")

    hit_ns = float(row["respire"])
    server_ns = float(row["respireServer"])
    stack_exchange_ns = float(row["other"])
    runtime = re.fullmatch(r"net(\d+)\.\d+", framework)
    return {
        "framework": framework,
        "runtime": f".NET {runtime.group(1)}" if runtime else framework,
        "commit": commit[:12],
        "generatedAt": generated_at,
        "cacheGet": {
            "hitNs": hit_ns,
            "serverNs": server_ns,
            "stackExchangeNs": stack_exchange_ns,
            "hit": format_duration(hit_ns),
            "server": format_duration(server_ns),
            "stackExchange": format_duration(stack_exchange_ns),
            "speedup": format_speedup(server_ns / hit_ns),
        },
        **_comparison_headlines(grouped[framework], cache_run),
    }


def readme_values(headlines: dict) -> dict[str, str]:
    cache = headlines["cacheGet"]
    return {
        "cache-get-hit": cache["hit"],
        "cache-get-server": cache["server"],
        "cache-get-speedup": cache["speedup"],
    }


def apply_readme_values(text: str, values: dict[str, str]) -> str:
    """Replace the value between each <!-- benchmark:key --> and <!-- /benchmark --> pair."""
    seen: set[str] = set()

    def replace(match: re.Match[str]) -> str:
        key = match.group("key")
        if key not in values:
            raise ValueError(f"Unknown benchmark marker '{key}'.")
        seen.add(key)
        return f"<!-- benchmark:{key} -->{values[key]}<!-- /benchmark -->"

    updated = README_MARKER.sub(replace, text)
    if not seen:
        raise ValueError("The README has no benchmark markers.")
    return updated


def build_document(
    reports: list[Path],
    results_dir: Path,
    commit: str,
    generated_at: str,
    run_url: str,
) -> str:
    if not reports:
        raise ValueError(f"No BenchmarkDotNet reports found below {results_dir}")

    grouped = _group(reports, results_dir)
    run_count = max(len(runs) for by_report in grouped.values() for runs in by_report.values())

    lines = [
        "---",
        "title: Benchmarks",
        "description: Latest automated Respire and StackExchange.Redis benchmark results.",
        "---",
        "",
        CHART_IMPORT,
        "",
        "# Benchmarks",
        "",
        ":::info Automated results",
        (
            f"Generated {generated_at} from commit `{commit[:12]}`. "
            "These results are refreshed weekly."
        ),
        ":::",
        "",
        "StackExchange.Redis is the baseline. A ratio below `1.00` means Respire completed the operation faster.",
        "",
    ]

    if run_count > 1:
        lines.extend(
            [
                (
                    f"Every benchmark ran {run_count} times, each time on a separate machine. "
                    "Both clients in a run share that machine, so each run gives its own ratio. "
                    "Read the median ratio: a single run on a shared machine can move by several percent."
                ),
                "",
            ]
        )

    latest = max(grouped, key=_framework_key)
    lines.extend(_summary_charts(latest, grouped[latest]))

    if run_count > 1:
        lines.extend(["## Ratio across runs", ""])
        first_report = sorted(grouped[latest])[0]
        for run, path in grouped[latest][first_report]:
            cpu = _runner_cpu(path.read_text(encoding="utf-8"))
            lines.append(f"- Run {run}: {cpu or 'unknown CPU'}")
        lines.append("")
        for report_name in sorted(grouped[latest]):
            lines.extend(_ratio_summary(report_name, grouped[latest][report_name]))

    for framework in sorted(grouped):
        lines.extend([f"## {framework}", ""])
        by_report = grouped[framework]
        for report_name in sorted(by_report):
            runs = by_report[report_name]
            if len(by_report) > 1:
                lines.extend([f"### {report_name}", ""])
            for run, path in runs:
                if len(runs) > 1:
                    lines.extend([f"#### Run {run}", ""])
                lines.extend([path.read_text(encoding="utf-8").strip(), ""])

    lines.extend(
        [
            "## Reading the results",
            "",
            "These runs use shared Linux machines and a local Redis container, so expect some variation between runs. Before making an important decision, measure with your own payload sizes, concurrency, Redis deployment, and network.",
            "",
        ]
    )
    return "\n".join(lines)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--results-dir", required=True, type=Path)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--generated-at", required=True)
    parser.add_argument("--run-url", required=True)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument(
        "--headlines-output",
        type=Path,
        help="Write the headline figures the site quotes to this JSON file.",
    )
    parser.add_argument(
        "--readme",
        type=Path,
        help="Update the <!-- benchmark:... --> values in this Markdown file. Needs --headlines-output.",
    )
    args = parser.parse_args()
    if args.readme and not args.headlines_output:
        parser.error("--readme needs --headlines-output")

    reports = list(args.results_dir.rglob(f"*{REPORT_SUFFIX}"))
    document = build_document(
        reports,
        args.results_dir,
        args.commit,
        args.generated_at,
        args.run_url,
    )
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(document, encoding="utf-8", newline="\n")

    if args.headlines_output:
        headlines = build_headlines(reports, args.results_dir, args.commit, args.generated_at)
        args.headlines_output.parent.mkdir(parents=True, exist_ok=True)
        args.headlines_output.write_text(
            json.dumps(headlines, ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n"
        )
        if args.readme:
            readme = args.readme.read_text(encoding="utf-8")
            args.readme.write_text(
                apply_readme_values(readme, readme_values(headlines)), encoding="utf-8", newline="\n"
            )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

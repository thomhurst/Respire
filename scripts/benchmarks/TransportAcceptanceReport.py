"""Combine the parallel transport acceptance group artifacts into one comparison per metric mode.

Each measurement job of benchmark-transport.yml uploads ``transport-acceptance-<group>-<mode>``.
This script requires every group of both modes, checks that they measured the same pinned
revisions and that their timing groups together cover every discovered case exactly once, and
renders the candidate-versus-controls summary that the single-job workflow used to print.
"""

import json
import sys
from pathlib import Path

MODES = ("disabled", "enabled")
TIMING_GROUPS = ("selection", "pipeline", "writes")
GROUPS = TIMING_GROUPS + ("batch-diagnostics",)
PHASES = ("validation-baseline", "validation-candidate", "baseline-a", "candidate", "baseline-b")
CONTROLS = ("baseline-a", "candidate", "baseline-b")
STAGES = ("before-connect", "connected", "after-churn", "after-dispose")


def group_directory(root, group, mode):
    directory = Path(root) / f"transport-acceptance-{group}-{mode}"
    assert directory.is_dir(), f"Missing group artifact: {directory.name}"
    return directory


def full_report(directory, phase):
    reports = list((directory / "results" / phase / "results").glob("*-report-full-compressed.json"))
    assert len(reports) == 1, f"Expected one complete report: {directory.name}, {phase}"
    return json.loads(reports[0].read_text())["Benchmarks"]


def memory_samples(directory, phase):
    return [json.loads(line.split("TRANSPORT_MEMORY ", 1)[1])
            for line in (directory / f"{phase}.log").read_text().splitlines()
            if line.startswith("TRANSPORT_MEMORY ")]


def verify_revisions(root):
    revisions = {}
    for mode in MODES:
        for group in GROUPS:
            directory = group_directory(root, group, mode)
            revision = tuple((directory / f"{source}.commit").read_text().strip()
                             for source in ("baseline", "candidate", "fixture"))
            revisions[(group, mode)] = revision
    assert len(set(revisions.values())) == 1, f"Groups measured different revisions: {revisions}"


def combine_phases(root, mode):
    """Merge each phase's cases across the timing groups and require complete, disjoint coverage."""
    phases = {}
    for phase in PHASES:
        expected = {int((group_directory(root, group, mode) / f"{phase}.case-count").read_text())
                    for group in TIMING_GROUPS}
        assert len(expected) == 1, f"Groups discovered different case counts: {mode}, {phase}, {expected}"
        expected = expected.pop()
        cases = {}
        for group in TIMING_GROUPS:
            for case in full_report(group_directory(root, group, mode), phase):
                key = (case["Method"], case["Parameters"])
                assert key not in cases, f"Case measured by two groups: {mode}, {phase}, {key}"
                cases[key] = dict(case, group=group)
        assert len(cases) == expected, \
            f"Expected {expected} discovered benchmark cases across groups, measured {len(cases)}: {mode}, {phase}"
        phases[phase] = cases
    return phases


def summarize(root, mode):
    phases = {phase: cases for phase, cases in combine_phases(root, mode).items() if phase in CONTROLS}
    assert phases["baseline-a"].keys() == phases["candidate"].keys() == phases["baseline-b"].keys(), \
        f"Controls and candidate measured different cases: {mode}"
    lines = [f"# Transport acceptance comparison (error metrics {mode})", "",
             "## Candidate versus both baseline controls", "",
             "Positive latency deltas mean slower. Throughput is operations per second derived from mean latency. "
             "Each group brackets its baseline, candidate and baseline controls on one runner; control drift shows "
             "runner variation. These are informational measurements.", "",
             "| Group | Case | A latency ns | Candidate latency ns | B latency ns | A ops/s | Candidate ops/s | B ops/s | "
             "Candidate/A | Candidate/B | B/A drift | Allocated B (A/candidate/B) |",
             "| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"]
    for key in sorted(phases["candidate"]):
        cases = [phases[phase][key] for phase in CONTROLS]
        a, candidate, b = [case["Statistics"]["Mean"] for case in cases]
        allocations = "/".join(str(case["Memory"]["BytesAllocatedPerOperation"]) for case in cases)
        lines.append(f"| {cases[1]['group']} | {key[0]} ({key[1]}) | {a:.3f} | {candidate:.3f} | {b:.3f} | "
                     f"{1e9 / a:.2f} | {1e9 / candidate:.2f} | {1e9 / b:.2f} | "
                     f"{100 * (candidate / a - 1):+.2f}% | {100 * (candidate / b - 1):+.2f}% | "
                     f"{100 * (b / a - 1):+.2f}% | {allocations} |")
    lines.extend(["", "## Latency intervals and sample variation", "",
                  "| Phase | Case | N | Mean ns | Standard deviation ns | CV | 99.9% interval ns |",
                  "| --- | --- | ---: | ---: | ---: | ---: | --- |"])
    for phase, cases in phases.items():
        for key, case in sorted(cases.items()):
            stats = case["Statistics"]
            interval = stats["ConfidenceInterval"]
            lines.append(f"| {phase} | {key[0]} ({key[1]}) | {stats['N']} | {stats['Mean']:.3f} | "
                         f"{stats['StandardDeviation']:.3f} | {100 * stats['StandardDeviation'] / stats['Mean']:.2f}% | "
                         f"{interval['Lower']:.3f}/{interval['Upper']:.3f} |")
    lines.extend(["", "## Process CPU by group and phase", "",
                  "CPU time includes the benchmark driver and its child processes. The dry validation phase is omitted.", "",
                  "| Group | Phase | User CPU s | System CPU s | CPU use |",
                  "| --- | --- | ---: | ---: | ---: |"])
    for group in TIMING_GROUPS:
        for phase in CONTROLS:
            user, system, percent = (group_directory(root, group, mode) / f"{phase}.cpu").read_text().split()
            lines.append(f"| {group} | {phase} | {float(user):.2f} | {float(system):.2f} | {percent} |")
    lines.extend(["", "## Retained memory outside timed methods", "",
                  "Full-GC samples cover the whole benchmark process. Caller payloads remain referenced in every stage; "
                  "these are not isolated transport allocations or proof that every byte was reclaimed.", "",
                  "| Group | Phase | Connections | Stage | Samples | Managed bytes min/max | POH bytes min/max | "
                  "POH fragmentation min/max | Working set min/max | Private memory min/max |",
                  "| --- | --- | ---: | --- | ---: | --- | --- | --- | --- | --- |"])
    for group in TIMING_GROUPS:
        for phase in CONTROLS:
            samples = memory_samples(group_directory(root, group, mode), phase)
            for connections in (1, 2):
                for stage in STAGES:
                    selected = [sample for sample in samples
                                if sample["connections"] == connections and sample["stage"] == stage]
                    assert selected, f"Missing retention samples: {group}, {mode}, {phase}, {connections}, {stage}"
                    ranges = [f"{min(sample[field] for sample in selected)}/{max(sample[field] for sample in selected)}"
                              for field in ("managedBytes", "pohBytes", "pohFragmentedBytes",
                                            "workingSetBytes", "privateMemoryBytes")]
                    lines.append(f"| {group} | {phase} | {connections} | {stage} | {len(selected)} | "
                                 + " | ".join(ranges) + " |")
    # Aggregating launches can hide distinct JIT/code-layout regimes. Keep each
    # process visible alongside the aggregate, and retain disassembly for diagnosis.
    lines.extend(["", "## Individual process launches", "",
                  "These are overhead-adjusted result samples, not independent repetitions of the whole experiment.", "",
                  "| Phase | Case | Launch | Mean ns | Min ns | Max ns |",
                  "| --- | --- | ---: | ---: | ---: | ---: |"])
    for phase, cases in phases.items():
        for key, case in sorted(cases.items()):
            launches = {}
            for measurement in case["Measurements"]:
                if measurement["IterationStage"] == "Result" and measurement["IterationMode"] == "Workload":
                    value = measurement["Nanoseconds"] / measurement["Operations"]
                    launches.setdefault(measurement["LaunchIndex"], []).append(value)
            assert launches, f"No per-launch result measurements: {mode}, {phase}, {key}"
            for launch, samples in sorted(launches.items()):
                lines.append(f"| {phase} | {key[0]} ({key[1]}) | {launch} | "
                             f"{sum(samples) / len(samples):.3f} | {min(samples):.3f} | {max(samples):.3f} |")
    return "\n".join(lines) + "\n"


def main(root, output):
    verify_revisions(root)
    output = Path(output)
    output.mkdir(parents=True, exist_ok=True)
    summaries = []
    for mode in MODES:
        summary = summarize(root, mode)
        (output / f"comparison-{mode}.md").write_text(summary)
        summaries.append(summary)
    return "\n".join(summaries)


if __name__ == "__main__":
    sys.stdout.write(main(sys.argv[1], sys.argv[2]))
